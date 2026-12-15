using System.Net;
using System.Text;
using System.Text.Json.Nodes;
using Loglize;
using Loglize.AspNetCore;

[assembly: Xunit.CollectionBehavior(DisableTestParallelization = true)]

namespace Loglize.Tests;

/// <summary>Collects envelopes in memory.</summary>
public sealed class MemoryTransport : ITransport
{
    public readonly List<Envelope> Envelopes = new();

    public void Send(Envelope envelope) { lock (Envelopes) Envelopes.Add(envelope); }
    public Task<bool> FlushAsync(TimeSpan timeout) => Task.FromResult(true);
    public void Dispose() { }

    public List<JsonObject> Items(string type)
    {
        lock (Envelopes)
            return Envelopes.SelectMany(e => e.Items).Where(i => i.Type == type).Select(i => (JsonObject)i.Json!).ToList();
    }
}

/// <summary>Stands in for the ingest at the HTTP level.</summary>
public sealed class FakeIngestHandler : HttpMessageHandler
{
    public readonly List<(HttpRequestMessage Request, byte[] Body)> Requests = new();
    public HttpStatusCode Status = HttpStatusCode.OK;
    public Dictionary<string, string> Headers = new();

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
    {
        var body = await request.Content!.ReadAsByteArrayAsync(ct);
        if (request.Content.Headers.ContentEncoding.Contains("gzip"))
        {
            using var gz = new System.IO.Compression.GZipStream(new MemoryStream(body), System.IO.Compression.CompressionMode.Decompress);
            using var ms = new MemoryStream();
            await gz.CopyToAsync(ms, ct);
            body = ms.ToArray();
        }
        lock (Requests) Requests.Add((request, body));
        var resp = new HttpResponseMessage(Status) { Content = new StringContent("{}") };
        foreach (var (k, v) in Headers) resp.Headers.TryAddWithoutValidation(k, v);
        return resp;
    }

    public static (JsonObject Header, List<(JsonObject Head, JsonNode? Payload)> Items) Parse(byte[] raw)
    {
        var text = Encoding.UTF8.GetString(raw);
        var lines = text.Split('\n');
        var head = (JsonObject)JsonNode.Parse(lines[0])!;
        var items = new List<(JsonObject, JsonNode?)>();
        for (var i = 1; i + 1 < lines.Length; i += 2)
        {
            if (lines[i].Length == 0) break;
            items.Add(((JsonObject)JsonNode.Parse(lines[i])!, JsonNode.Parse(lines[i + 1])));
        }
        return (head, items);
    }
}

public abstract class SdkTest : IDisposable
{
    protected readonly MemoryTransport Transport = new();

    protected void Start(Action<LoglizeOptions>? configure = null)
    {
        LoglizeLifetime.ResetForTests();
        LoglizeSdk.ResetForTests();
        LoglizeSdk.Init(o =>
        {
            o.Dsn = "https://testkey@ingest.example.com/42";
            o.Release = "test@1.0.0";
            o.Environment = "test";
            o.Transport = Transport;
            o.CaptureUnhandledExceptions = false;
            configure?.Invoke(o);
        });
    }

    protected List<JsonObject> Flushed(string type)
    {
        LoglizeSdk.Flush();
        return Transport.Items(type);
    }

    public void Dispose()
    {
        LoglizeLifetime.ResetForTests();
        LoglizeSdk.ResetForTests();
    }
}
