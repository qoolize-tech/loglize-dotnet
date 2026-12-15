using System.Net;
using System.Text.Json.Nodes;
using Loglize.AspNetCore;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Xunit;

namespace Loglize.Tests;

public class AspNetCoreTests : SdkTest
{
    private static async Task<WebApplication> App(MemoryTransport transport, Action<WebApplication> map, bool exceptionHandler = false)
    {
        LoglizeLifetime.ResetForTests();
        LoglizeSdk.ResetForTests();
        var builder = WebApplication.CreateBuilder(new WebApplicationOptions { EnvironmentName = "Production" });
        builder.WebHost.UseTestServer();
        builder.WebHost.UseLoglize(o =>
        {
            o.Dsn = "https://testkey@ingest.example.com/42";
            o.Release = "api@1";
            o.TracesSampleRate = 1.0;
            o.EnableLogs = true;
            o.Transport = transport;
            o.CaptureUnhandledExceptions = false;
        });
        builder.Services.AddHttpClient("stock").ConfigurePrimaryHttpMessageHandler(() => new StubHandler());
        var app = builder.Build();
        if (exceptionHandler) app.UseExceptionHandler(e => e.Run(ctx => { ctx.Response.StatusCode = 500; return Task.CompletedTask; }));
        map(app);
        await app.StartAsync();
        return app;
    }

    private sealed class StubHandler : HttpMessageHandler
    {
        public static HttpRequestMessage? Last;

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Last = request;
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.ServiceUnavailable));
        }
    }

    [Fact]
    public async Task Requests_become_transactions_named_by_route()
    {
        const string tid = "4bf92f3577b34da6a3ce929d0e0e4736", sid = "00f067aa0ba902b7";
        await using var app = await App(Transport, a =>
        {
            a.MapGet("/orders/{id}", async (int id, IHttpClientFactory f, ILogger<AspNetCoreTests> log) =>
            {
                log.LogInformation("Loading order {OrderId}", id);
                await f.CreateClient("stock").GetAsync("https://stock.example/v1/items?x=1");
                return Results.Ok(new { id });
            });
            a.MapGet("/boom", () => { throw new InvalidOperationException("view failed"); });
        });
        var client = app.GetTestClient();
        var req = new HttpRequestMessage(HttpMethod.Get, "/orders/7");
        req.Headers.Add("traceparent", $"00-{tid}-{sid}-01");
        req.Headers.Add("Authorization", "Bearer secret");
        Assert.Equal(HttpStatusCode.OK, (await client.SendAsync(req)).StatusCode);
        await Assert.ThrowsAnyAsync<Exception>(() => client.GetAsync("/boom"));
        await client.GetAsync("/healthz");
        LoglizeSdk.CaptureMessage("outside");
        await LoglizeSdk.FlushAsync();

        var txs = Transport.Items("transaction").ToDictionary(t => (string)t["transaction"]!);
        Assert.Equal(new[] { "GET /boom", "GET /orders/{id}" }, txs.Keys.Order().ToArray());
        var tx = txs["GET /orders/{id}"];
        Assert.Equal(tid, (string)tx["contexts"]!["trace"]!["trace_id"]!);
        Assert.Equal(sid, (string)tx["contexts"]!["trace"]!["parent_span_id"]!);
        Assert.Equal("route", (string)tx["transaction_info"]!["source"]!);
        Assert.Equal(200, (int)tx["contexts"]!["trace"]!["data"]!["http.response.status_code"]!);
        Assert.DoesNotContain("Bearer", tx["request"]!["headers"]!.ToJsonString());
        var span = (JsonObject)Assert.Single((JsonArray)tx["spans"]!)!;
        Assert.Equal("http.client", (string)span["op"]!);
        Assert.Equal("unavailable", (string)span["status"]!);
        Assert.Equal($"00-{tid}-{span["span_id"]}-01", StubHandler.Last!.Headers.GetValues("traceparent").Single());
        Assert.Equal("internal_error", (string)txs["GET /boom"]["contexts"]!["trace"]!["status"]!);

        var events = Transport.Items("event");
        var boom = Assert.Single(events, e => e["exception"] is not null);
        Assert.Equal("view failed", (string)boom["exception"]!["values"]![0]!["value"]!);
        Assert.False((bool)boom["exception"]!["values"]![0]!["mechanism"]!["handled"]!);
        Assert.Equal("GET /boom", (string)boom["transaction"]!);
        var outside = Assert.Single(events, e => e["message"] is not null);
        Assert.Null(outside["request"]);

        var logs = Transport.Items("log").SelectMany(c => ((JsonArray)c["items"]!).Select(i => (JsonObject)i!)).ToList();
        var line = Assert.Single(logs, l => (string)l["body"]! == "Loading order 7");
        Assert.Equal("Loading order {OrderId}", (string)line["attributes"]!["loglize.message.template"]!["value"]!);
        Assert.Equal(tid, (string)line["trace_id"]!);
    }

    [Fact]
    public async Task Exceptions_handled_by_UseExceptionHandler_are_reported()
    {
        await using var app = await App(Transport, a => a.MapGet("/fail", () => { throw new ApplicationException("handled by the app"); }), exceptionHandler: true);
        var resp = await app.GetTestClient().GetAsync("/fail");
        Assert.Equal(HttpStatusCode.InternalServerError, resp.StatusCode);
        await LoglizeSdk.FlushAsync();
        var ev = Assert.Single(Transport.Items("event"));
        Assert.Equal("handled by the app", (string)ev["exception"]!["values"]![0]!["value"]!);
        var tx = Assert.Single(Transport.Items("transaction"));
        Assert.Equal("internal_error", (string)tx["contexts"]!["trace"]!["status"]!);
    }
}
