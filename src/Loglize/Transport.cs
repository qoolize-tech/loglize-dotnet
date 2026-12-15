using System.IO.Compression;
using System.Net;
using System.Text;
using System.Text.Json.Nodes;
using System.Threading.Channels;

namespace Loglize;

/// <summary>One envelope item.</summary>
public sealed class EnvelopeItem
{
    public string Type { get; }
    public JsonObject Headers { get; } = new();
    public JsonNode? Json { get; }
    public byte[]? Bytes { get; }

    public EnvelopeItem(string type, JsonNode? json) { Type = type; Json = json; }
    public EnvelopeItem(string type, byte[] bytes) { Type = type; Bytes = bytes; }

    internal string Category => Type switch
    {
        "event" => "error", "transaction" => "transaction", "span" => "span", "log" => "log_item",
        "trace_metric" => "metric", "attachment" => "attachment", "session" or "sessions" => "session",
        "check_in" => "monitor", "feedback" => "feedback", "client_report" => "internal", _ => "default",
    };
}

/// <summary>An envelope (PROTOCOL.md section 4).</summary>
public sealed class Envelope
{
    public JsonObject Header { get; }
    public List<EnvelopeItem> Items { get; }

    public Envelope(JsonObject header, IEnumerable<EnvelopeItem> items) { Header = header; Items = items.ToList(); }

    internal static Envelope Create(string? eventId, JsonObject? trace, params EnvelopeItem[] items)
    {
        var h = new JsonObject
        {
            ["sent_at"] = DateTimeOffset.UtcNow.ToString("yyyy-MM-ddTHH:mm:ss.fffZ"),
            ["sdk"] = new JsonObject { ["name"] = LoglizeSdk.SdkName, ["version"] = LoglizeSdk.Version },
        };
        if (eventId is not null) h["event_id"] = eventId;
        if (trace is not null) h["trace"] = trace.DeepClone();
        return new Envelope(h, items);
    }

    public byte[] Serialize()
    {
        using var ms = new MemoryStream();
        void Line(byte[] b) { ms.Write(b); ms.WriteByte((byte)'\n'); }
        Line(Encoding.UTF8.GetBytes(Header.ToJsonString()));
        foreach (var it in Items)
        {
            var body = it.Bytes ?? Encoding.UTF8.GetBytes(it.Json?.ToJsonString() ?? "{}");
            var head = (JsonObject)it.Headers.DeepClone();
            head["type"] = it.Type;
            head["length"] = body.Length;
            Line(Encoding.UTF8.GetBytes(head.ToJsonString()));
            Line(body);
        }
        return ms.ToArray();
    }
}

/// <summary>Sends envelopes. The default one queues them and sends from a background task.</summary>
public interface ITransport
{
    void Send(Envelope envelope);
    Task<bool> FlushAsync(TimeSpan timeout);
    void Dispose();
}

internal sealed class RateLimits
{
    private readonly Dictionary<string, DateTimeOffset> _until = new();

    public bool IsLimited(string category)
    {
        lock (_until)
        {
            var now = DateTimeOffset.UtcNow;
            return (_until.TryGetValue(category, out var u) && u > now) || (_until.TryGetValue("all", out var a) && a > now);
        }
    }

    public void Update(int status, string? header, string? retryAfter)
    {
        lock (_until)
        {
            var now = DateTimeOffset.UtcNow;
            if (!string.IsNullOrEmpty(header))
            {
                foreach (var entry in header.Split(','))
                {
                    var f = entry.Trim().Split(':');
                    if (!double.TryParse(f[0], System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var secs)) continue;
                    var until = now.AddSeconds(secs);
                    var cats = f.Length > 1 && f[1].Length > 0 ? f[1].Split(';') : new[] { "all" };
                    foreach (var c in cats)
                        if (!_until.TryGetValue(c, out var cur) || cur < until) _until[c] = until;
                }
                return;
            }
            if (status is 429 or 503)
            {
                var secs = double.TryParse(retryAfter, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var s) ? s : 60;
                _until["all"] = now.AddSeconds(secs);
            }
        }
    }
}

internal sealed class HttpTransport : ITransport
{
    /// <summary>Marks the transport's own requests so HttpClient instrumentation skips them.</summary>
    internal const string SdkHeader = "X-Loglize-Sdk-Request";

    private readonly Dsn _dsn;
    private readonly HttpClient _http;
    private readonly Channel<Envelope> _queue;
    private readonly Action<string, string, int> _onDrop;
    private readonly RateLimits _limits = new();
    private readonly CancellationTokenSource _stop = new();
    private int _pending;
    private bool _gzip = true;
    private bool _warnedAuth;

    public HttpTransport(Dsn dsn, LoglizeOptions opts, Action<string, string, int> onDrop)
    {
        _dsn = dsn;
        _onDrop = onDrop;
        _http = new HttpClient(opts.HttpHandler ?? new SocketsHttpHandler { PooledConnectionLifetime = TimeSpan.FromMinutes(5) }, disposeHandler: opts.HttpHandler is null)
        {
            Timeout = TimeSpan.FromSeconds(10),
        };
        _queue = Channel.CreateBounded<Envelope>(new BoundedChannelOptions(Math.Max(1, opts.QueueSize)) { FullMode = BoundedChannelFullMode.Wait, SingleReader = true });
        _ = Task.Run(RunAsync);
    }

    public void Send(Envelope envelope)
    {
        envelope.Items.RemoveAll(it =>
        {
            if (!_limits.IsLimited(it.Category)) return false;
            _onDrop("ratelimit_backoff", it.Category, 1);
            return true;
        });
        if (envelope.Items.Count == 0) return;
        Interlocked.Increment(ref _pending);
        if (!_queue.Writer.TryWrite(envelope))
        {
            Interlocked.Decrement(ref _pending);
            foreach (var it in envelope.Items) _onDrop("queue_overflow", it.Category, 1);
        }
    }

    private async Task RunAsync()
    {
        try
        {
            await foreach (var env in _queue.Reader.ReadAllAsync(_stop.Token).ConfigureAwait(false))
            {
                try { await SendNowAsync(env).ConfigureAwait(false); }
                catch (Exception e) { SdkLog.Log("send failed: " + e.Message); }
                finally { Interlocked.Decrement(ref _pending); }
            }
        }
        catch (OperationCanceledException) { }
    }

    private async Task SendNowAsync(Envelope env)
    {
        var body = env.Serialize();
        HttpContent content;
        var gzip = _gzip && body.Length > 1024;
        if (gzip)
        {
            using var ms = new MemoryStream();
            using (var gz = new GZipStream(ms, CompressionLevel.Fastest, leaveOpen: true)) gz.Write(body);
            content = new ByteArrayContent(ms.ToArray());
            content.Headers.ContentEncoding.Add("gzip");
        }
        else content = new ByteArrayContent(body);
        content.Headers.TryAddWithoutValidation("Content-Type", "application/x-loglize-envelope");
        using var req = new HttpRequestMessage(HttpMethod.Post, _dsn.EnvelopeUri) { Content = content };
        req.Headers.TryAddWithoutValidation("X-Loglize-Auth", _dsn.AuthHeader);
        req.Headers.TryAddWithoutValidation("User-Agent", $"{LoglizeSdk.SdkName}/{LoglizeSdk.Version}");
        req.Headers.TryAddWithoutValidation(SdkHeader, "1");
        HttpResponseMessage resp;
        try { resp = await _http.SendAsync(req).ConfigureAwait(false); }
        catch (Exception e)
        {
            SdkLog.Log("network error: " + e.Message);
            foreach (var it in env.Items) _onDrop("network_error", it.Category, 1);
            return;
        }
        using (resp)
        {
            var status = (int)resp.StatusCode;
            var limits = resp.Headers.TryGetValues("X-Loglize-Rate-Limits", out var lv) ? string.Join(",", lv) : null;
            var retry = resp.Headers.RetryAfter?.Delta?.TotalSeconds.ToString(System.Globalization.CultureInfo.InvariantCulture);
            if (limits is not null || status is 429 or 503) _limits.Update(status, limits, retry);
            if (status is >= 200 and < 300)
            {
                SdkLog.Log($"sent envelope ({env.Items.Count} items)");
                return;
            }
            if (status == 415 && _gzip)
            {
                _gzip = false;
                await SendNowAsync(env).ConfigureAwait(false);
                return;
            }
            var error = resp.Headers.TryGetValues("X-Loglize-Error", out var ev) ? string.Join(" ", ev) : "";
            if (status is 401 or 403 && !_warnedAuth)
            {
                _warnedAuth = true;
                SdkLog.Warn($"ingest rejected the key ({status}): {error}. Check LOGLIZE_DSN.");
            }
            var reason = status == 429 ? "ratelimit_backoff" : "send_error";
            foreach (var it in env.Items) _onDrop(reason, it.Category, 1);
        }
    }

    public async Task<bool> FlushAsync(TimeSpan timeout)
    {
        var deadline = DateTime.UtcNow + timeout;
        while (Volatile.Read(ref _pending) > 0)
        {
            if (DateTime.UtcNow >= deadline) return false;
            await Task.Delay(10).ConfigureAwait(false);
        }
        return true;
    }

    public void Dispose()
    {
        _queue.Writer.TryComplete();
        _stop.Cancel();
        _http.Dispose();
    }
}

internal static class SdkLog
{
    public static bool Enabled;

    public static void Log(string message)
    {
        if (Enabled) Console.Error.WriteLine("[loglize] " + message);
    }

    public static void Warn(string message) => Console.Error.WriteLine("[loglize] " + message);
}
