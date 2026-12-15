using System.Net;
using System.Text.Json.Nodes;
using Xunit;

namespace Loglize.Tests;

public class CoreTests : SdkTest
{
    [Fact]
    public void Dsn_parses()
    {
        var d = Dsn.Parse("https://abc@ingest.example.com/42");
        Assert.Equal("https://ingest.example.com/api/42/envelope/", d.EnvelopeUri.ToString());
        Assert.StartsWith("Loglize key=abc, version=1, client=loglize.dotnet/", d.AuthHeader);
        Assert.Equal("http://h:8080/sub/api/7/envelope/", Dsn.Parse("http://k@h:8080/sub/7").EnvelopeUri.ToString());
        foreach (var bad in new[] { "ftp://k@h/1", "https://h/1", "https://k@h/" })
            Assert.Throws<ArgumentException>(() => Dsn.Parse(bad));
    }

    [Fact]
    public void No_dsn_is_a_noop()
    {
        LoglizeSdk.ResetForTests();
        Environment.SetEnvironmentVariable("LOGLIZE_DSN", null);
        LoglizeSdk.Init(o => o.CaptureUnhandledExceptions = false);
        Assert.False(LoglizeSdk.IsEnabled);
        Assert.Null(LoglizeSdk.CaptureMessage("x"));
    }

    private static void Inner() => throw new KeyNotFoundException("missing");

    private static void Outer()
    {
        try { Inner(); }
        catch (KeyNotFoundException e) { throw new InvalidOperationException("order 42 invalid", e); }
    }

    [Fact]
    public void Exception_with_inner_chain()
    {
        Start();
        string? id = null;
        try { Outer(); }
        catch (Exception e) { id = LoglizeSdk.CaptureException(e); }
        var ev = Assert.Single(Flushed("event"));
        Assert.Equal(id, (string)ev["event_id"]!);
        Assert.Equal("error", (string)ev["level"]!);
        Assert.Equal("csharp", (string)ev["platform"]!);
        Assert.Equal("test@1.0.0", (string)ev["release"]!);
        var values = (JsonArray)ev["exception"]!["values"]!;
        Assert.Equal(new[] { "KeyNotFoundException", "InvalidOperationException" }, values.Select(v => (string)v!["type"]!).ToArray());
        Assert.Equal("InnerException", (string)values[0]!["mechanism"]!["source"]!);
        var frames = (JsonArray)values[1]!["stacktrace"]!["frames"]!;
        var last = frames[^1]!;
        Assert.Equal("Outer", (string)last["function"]!);
        Assert.True((bool)last["in_app"]!);
        Assert.Equal("loglize.dotnet", (string)ev["sdk"]!["name"]!);
    }

    [Fact]
    public void Same_exception_is_reported_once()
    {
        Start();
        var ex = new InvalidOperationException("once");
        LoglizeSdk.CaptureException(ex);
        LoglizeSdk.CaptureException(ex);
        Assert.Single(Flushed("event"));
    }

    [Fact]
    public void Aggregate_exception_is_a_group()
    {
        Start();
        LoglizeSdk.CaptureException(new AggregateException(new IOException("disk"), new TimeoutException("slow")));
        var values = (JsonArray)Assert.Single(Flushed("event"))["exception"]!["values"]!;
        Assert.Equal(3, values.Count);
        Assert.True((bool)values[^1]!["mechanism"]!["is_exception_group"]!);
    }

    [Fact]
    public void Scopes_and_breadcrumbs()
    {
        Start();
        LoglizeSdk.SetUser(new User { Id = "u_1" });
        LoglizeSdk.SetTag("tenant", "acme");
        LoglizeSdk.AddBreadcrumb("select 1", "db");
        LoglizeSdk.WithScope(s =>
        {
            s.SetTag("tenant", "inner");
            s.Level = Level.Warning;
            LoglizeSdk.CaptureMessage("inside");
        });
        LoglizeSdk.CaptureMessage("outside");
        var events = Flushed("event").ToDictionary(e => (string)e["message"]!["formatted"]!);
        Assert.Equal("inner", (string)events["inside"]["tags"]!["tenant"]!);
        Assert.Equal("warning", (string)events["inside"]["level"]!);
        Assert.Equal("acme", (string)events["outside"]["tags"]!["tenant"]!);
        Assert.Equal("info", (string)events["outside"]["level"]!);
        Assert.Equal("u_1", (string)events["outside"]["user"]!["id"]!);
        Assert.Equal("select 1", (string)events["outside"]["breadcrumbs"]!["values"]![0]!["message"]!);
    }

    [Fact]
    public void BeforeSend_sample_rate_and_ignore()
    {
        Start(o =>
        {
            o.BeforeSend = (e, _) => e.Message?.Contains("drop") == true ? null : e;
            o.IgnoreExceptions.Add(nameof(TimeoutException));
        });
        LoglizeSdk.CaptureMessage("drop me");
        LoglizeSdk.CaptureMessage("keep me");
        LoglizeSdk.CaptureException(new TimeoutException("x"));
        var events = Flushed("event");
        Assert.Equal("keep me", (string)Assert.Single(events)["message"]!["formatted"]!);
        var reports = Transport.Items("client_report");
        Assert.Contains(reports, r => r.ToJsonString().Contains("before_send"));
    }

    [Fact]
    public void Pii_is_not_sent_by_default()
    {
        Start();
        var e = new LoglizeEvent { Message = "x" };
        e.Payload["request"] = new JsonObject
        {
            ["url"] = "https://a/b",
            ["headers"] = new JsonObject { ["Authorization"] = "Bearer s", ["Accept"] = "*/*" },
            ["cookies"] = "c=1",
        };
        LoglizeSdk.CaptureEvent(e);
        var ev = Assert.Single(Flushed("event"));
        Assert.Equal("{\"Accept\":\"*/*\"}", ev["request"]!["headers"]!.ToJsonString());
        Assert.Null(ev["request"]!["cookies"]);
    }

    [Fact]
    public async Task Http_transport_auth_gzip_and_rate_limits()
    {
        LoglizeSdk.ResetForTests();
        var ingest = new FakeIngestHandler
        {
            Status = (HttpStatusCode)429,
            Headers = { ["X-Loglize-Rate-Limits"] = "60:error:project:quota" },
        };
        LoglizeSdk.Init(o =>
        {
            o.Dsn = "https://testkey@ingest.example.com/42";
            o.HttpHandler = ingest;
            o.CaptureUnhandledExceptions = false;
        });
        LoglizeSdk.CaptureMessage(new string('x', 5000));
        Assert.True(await LoglizeSdk.FlushAsync(TimeSpan.FromSeconds(5)));
        LoglizeSdk.CaptureMessage("limited");
        Assert.True(await LoglizeSdk.FlushAsync(TimeSpan.FromSeconds(5)));
        var (req, body) = ingest.Requests[0];
        Assert.Equal("https://ingest.example.com/api/42/envelope/", req.RequestUri!.ToString());
        Assert.StartsWith("Loglize key=testkey, version=1, client=loglize.dotnet/", req.Headers.GetValues("X-Loglize-Auth").Single());
        Assert.Contains("gzip", req.Content!.Headers.ContentEncoding);
        var parsed = FakeIngestHandler.Parse(body);
        Assert.Equal("event", (string)parsed.Items[0].Head["type"]!);
        var events = ingest.Requests.Select(r => FakeIngestHandler.Parse(r.Body)).SelectMany(p => p.Items).Where(i => (string)i.Head["type"]! == "event").ToList();
        Assert.Single(events); // the second was not sent while limited
    }
}
