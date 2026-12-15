using System.Text.Json.Nodes;
using Xunit;

namespace Loglize.Tests;

public class FeatureTests : SdkTest
{
    [Fact]
    public void Transaction_with_children_and_trace_on_events()
    {
        Start(o => o.TracesSampleRate = 1.0);
        Span root;
        using (root = LoglizeSdk.StartTransaction("nightly import", "task"))
        {
            using (var child = LoglizeSdk.StartSpan("db.query", "SELECT orders")) child.SetData("db.system", "postgresql");
            var failed = root.StartChild("http.client", "POST /charge");
            failed.SetHttpStatus(503);
            failed.Finish();
            LoglizeSdk.CaptureMessage("inside");
        }
        var tx = Assert.Single(Flushed("transaction"));
        Assert.Equal("nightly import", (string)tx["transaction"]!);
        Assert.Equal("ok", (string)tx["contexts"]!["trace"]!["status"]!);
        Assert.Equal(1.0, (double)tx["contexts"]!["trace"]!["data"]!["loglize.sample_rate"]!);
        var spans = (JsonArray)tx["spans"]!;
        Assert.Equal(2, spans.Count);
        Assert.Equal(root.SpanId, (string)spans[0]!["parent_span_id"]!);
        Assert.Equal("unavailable", (string)spans[1]!["status"]!);
        var ev = Assert.Single(Transport.Items("event"));
        Assert.Equal(root.TraceId, (string)ev["contexts"]!["trace"]!["trace_id"]!);
        var header = Transport.Envelopes.First(e => e.Items[0].Type == "transaction").Header;
        Assert.Equal("testkey", (string)header["trace"]!["public_key"]!);
        Assert.Equal("true", (string)header["trace"]!["sampled"]!);
        Assert.Null(LoglizeSdk.ActiveSpan);
    }

    [Fact]
    public void Unsampled_sends_nothing_but_propagates()
    {
        Start();
        var s = LoglizeSdk.StartTransaction("job");
        Assert.EndsWith("-00", s.ToTraceparent());
        Assert.Contains("loglize-sampled=false", s.ToBaggage());
        s.Finish();
        Assert.Empty(Flushed("transaction"));
    }

    [Fact]
    public void Propagation_rule()
    {
        const string tid = "4bf92f3577b34da6a3ce929d0e0e4736", sid = "00f067aa0ba902b7";
        Start(o => o.TracesSampleRate = 0.0000001);
        LoglizeSdk.ContinueTrace($"00-{tid}-{sid}-01", null);
        var a = LoglizeSdk.StartTransaction("a");
        Assert.True(a.Sampled);
        Assert.Equal(tid, a.TraceId);
        Assert.Equal(sid, a.ParentSpanId);
        a.Finish();
        LoglizeSdk.ContinueTrace($"00-{tid}-{sid}-00", "loglize-sampled=false,other=1");
        var b = LoglizeSdk.StartTransaction("b");
        Assert.False(b.Sampled);
        b.Finish();
        Start(o => o.TracesSampleRate = 1.0);
        LoglizeSdk.ContinueTrace($"00-{tid}-{sid}-00", null);
        var c = LoglizeSdk.StartTransaction("c");
        Assert.True(c.Sampled); // flag 00 alone: this service decides
        c.Finish();
        Assert.False(Propagation.TryParseTraceparent("garbage", out _, out _, out _));
    }

    [Fact]
    public void Logs_and_metrics()
    {
        Start(o => { o.EnableLogs = true; o.TracesSampleRate = 1.0; });
        using (var tx = LoglizeSdk.StartTransaction("job"))
        {
            LoglizeSdk.Logger.Info("Order {0} paid", 42);
            LoglizeSdk.Logger.Write("error", "provider timeout", new Dictionary<string, object?> { ["provider"] = "stripe", ["retry"] = true });
        }
        LoglizeSdk.Metrics.Count("checkout.completed", 2, new Dictionary<string, object?> { ["plan"] = "team" });
        LoglizeSdk.Metrics.Distribution("checkout.duration", 182, "millisecond");
        var logs = Flushed("log").SelectMany(c => ((JsonArray)c["items"]!).Select(i => (JsonObject)i!)).ToList();
        Assert.Equal(2, logs.Count);
        Assert.Equal("Order 42 paid", (string)logs[0]["body"]!);
        Assert.Equal("Order {0} paid", (string)logs[0]["attributes"]!["loglize.message.template"]!["value"]!);
        Assert.Equal("boolean", (string)logs[1]["attributes"]!["retry"]!["type"]!);
        Assert.NotNull(logs[0]["trace_id"]);
        var metrics = Transport.Items("trace_metric").SelectMany(c => ((JsonArray)c["items"]!).Select(i => (JsonObject)i!))
            .Select(m => $"{m["name"]}/{m["type"]}/{m["value"]}/{m["unit"]}").ToArray();
        Assert.Equal(new[] { "checkout.completed/counter/2/none", "checkout.duration/distribution/182/millisecond" }, metrics);
    }

    [Fact]
    public void Logs_off_by_default()
    {
        Start();
        LoglizeSdk.Logger.Info("nope");
        Assert.Empty(Flushed("log"));
    }

    [Fact]
    public async Task Monitors()
    {
        Start();
        await LoglizeSdk.WithMonitorAsync("nightly", () => Task.CompletedTask, MonitorConfig.Cron("0 3 * * *"));
        await Assert.ThrowsAsync<InvalidOperationException>(() => LoglizeSdk.WithMonitorAsync("sync", () => throw new InvalidOperationException("x")));
        var checks = Flushed("check_in");
        Assert.Equal(new[] { "nightly/in_progress", "nightly/ok", "sync/in_progress", "sync/error" },
            checks.Select(c => $"{c["monitor_slug"]}/{c["status"]}").ToArray());
        Assert.Equal((string)checks[0]["check_in_id"]!, (string)checks[1]["check_in_id"]!);
        Assert.Equal("0 3 * * *", (string)checks[1]["monitor_config"]!["schedule"]!["value"]!);
    }

    [Fact]
    public void Feedback()
    {
        Start();
        var id = LoglizeSdk.CaptureMessage("broke");
        LoglizeSdk.CaptureFeedback("Checkout froze", email: "a@b.example", associatedEventId: id);
        var fb = Assert.Single(Flushed("feedback"));
        Assert.Equal(id, (string)fb["contexts"]!["feedback"]!["associated_event_id"]!);
    }
}
