using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace Loglize;

/// <summary>How a transaction name was chosen.</summary>
public enum TransactionSource { Custom, Url, Route, Task, Component }

/// <summary>Span status names (OpenTelemetry / gRPC).</summary>
public static class SpanStatus
{
    public const string Ok = "ok";
    public const string InternalError = "internal_error";
    public const string NotFound = "not_found";
    public const string Unauthenticated = "unauthenticated";
    public const string PermissionDenied = "permission_denied";
    public const string InvalidArgument = "invalid_argument";
    public const string Unavailable = "unavailable";
    public const string DeadlineExceeded = "deadline_exceeded";
    public const string ResourceExhausted = "resource_exhausted";
    public const string Cancelled = "cancelled";

    public static string FromHttp(int code) => code switch
    {
        < 400 => Ok,
        401 => Unauthenticated,
        403 => PermissionDenied,
        404 => NotFound,
        409 => "already_exists",
        429 => ResourceExhausted,
        499 => Cancelled,
        501 => "unimplemented",
        503 => Unavailable,
        504 => DeadlineExceeded,
        < 500 => InvalidArgument,
        _ => InternalError,
    };
}

internal sealed record PropagationContext(string TraceId, string SpanId, string? ParentSpanId, bool? Sampled, JsonObject? Dsc);

/// <summary>A timed operation. The first span of a trace in this process (the root) is sent as a transaction with its
/// children when it finishes. Dispose finishes it.</summary>
public sealed class Span : IDisposable
{
    private readonly object _lock = new();
    private readonly List<Span> _children = new();
    private readonly LoglizeClient? _client;
    private readonly Scope? _scope;
    private readonly Span? _previous;
    private bool _finished;
    internal JsonObject? Dsc;
    internal readonly Dictionary<string, JsonObject> Measurements = new();

    public string Name { get; set; }
    public string? Operation { get; set; }
    public string TraceId { get; }
    public string SpanId { get; } = Json.Id(8);
    public string? ParentSpanId { get; }
    public bool Sampled { get; }
    public string? Status { get; set; }
    public TransactionSource Source { get; set; }
    public Dictionary<string, object?> Data { get; } = new();
    public Dictionary<string, string> Tags { get; } = new();
    public DateTimeOffset StartTimestamp { get; } = DateTimeOffset.UtcNow;
    public DateTimeOffset? EndTimestamp { get; private set; }
    public Span Root { get; }
    public bool IsTransaction => ReferenceEquals(Root, this);

    // child
    private Span(Span parent, string? operation, string name)
    {
        Root = parent.Root;
        TraceId = parent.TraceId;
        ParentSpanId = parent.SpanId;
        Sampled = parent.Sampled;
        Operation = operation;
        Name = name;
        _client = parent._client;
    }

    // root
    internal Span(LoglizeClient? client, Scope scope, string name, string? operation, PropagationContext? prop,
        TransactionSource source, IDictionary<string, object?>? attributes)
    {
        Root = this;
        Name = name;
        Operation = operation;
        Source = source;
        _client = client;
        _scope = scope;
        if (attributes is not null)
            foreach (var (k, v) in attributes) Data[k] = v;
        TraceId = prop?.TraceId ?? Json.Id(16);
        ParentSpanId = prop?.ParentSpanId;
        double? rate = null;
        if (client is null || !client.TracingEnabled) Sampled = false;
        else if (client.Options.TracesSampler is { } sampler)
        {
            rate = sampler(new SamplingContext(name, operation, prop?.Sampled, Data)) ?? 0;
            Sampled = Random.Shared.NextDouble() < rate;
        }
        else if (prop?.Sampled is { } ps) Sampled = ps;
        else
        {
            rate = client.Options.TracesSampleRate ?? 0;
            Sampled = Random.Shared.NextDouble() < rate;
        }
        if (rate is { } r && r > 0) Data["loglize.sample_rate"] = r;
        Dsc = prop?.Dsc ?? client?.CreateDsc(TraceId, Sampled, rate, name);
        _previous = scope.ActiveSpan;
        scope.ActiveSpan = this;
    }

    /// <summary>Starts a child span.</summary>
    public Span StartChild(string operation, string? description = null) => new(this, operation, description ?? operation);

    public Span SetData(string key, object? value) { lock (_lock) Data[key] = value; return this; }
    public Span SetTag(string key, string value) { lock (_lock) Tags[key] = value; return this; }

    /// <summary>Records the response status code and the matching span status.</summary>
    public Span SetHttpStatus(int code)
    {
        SetData("http.response.status_code", code);
        Status = SpanStatus.FromHttp(code);
        return this;
    }

    /// <summary>Records a measurement on the transaction (e.g. "ttfb", 120, "millisecond").</summary>
    public void SetMeasurement(string name, double value, string unit = "")
    {
        lock (Root._lock) Root.Measurements[name] = new JsonObject { ["value"] = value, ["unit"] = unit };
    }

    /// <summary>W3C traceparent header value.</summary>
    public string ToTraceparent() => $"00-{TraceId}-{SpanId}-{(Sampled ? "01" : "00")}";

    /// <summary>baggage header value carrying the trace's sampling context.</summary>
    public string ToBaggage() => Propagation.ToBaggage(Root.Dsc);

    /// <summary>Ends the span; ending the root sends the transaction.</summary>
    public void Finish(string? status = null)
    {
        lock (_lock)
        {
            if (_finished) return;
            _finished = true;
            EndTimestamp = DateTimeOffset.UtcNow;
            if (status is not null) Status = status;
            Status ??= SpanStatus.Ok;
        }
        if (IsTransaction)
        {
            if (_scope is not null && ReferenceEquals(_scope.ActiveSpan, this)) _scope.ActiveSpan = _previous;
            if (Sampled) _client?.CaptureTransaction(this);
            return;
        }
        if (!Sampled) return;
        lock (Root._lock)
        {
            if (!Root._finished && Root._children.Count < 1000) Root._children.Add(this);
        }
    }

    /// <summary>Ends the span with internal_error and the exception's message.</summary>
    public void Finish(Exception ex)
    {
        SetData("exception.type", ex.GetType().FullName);
        Finish(SpanStatus.InternalError);
    }

    public void Dispose() => Finish();

    internal Span[] Children() { lock (_lock) return _children.ToArray(); }

    internal JsonObject TraceContext(bool withData)
    {
        lock (_lock)
        {
            var o = new JsonObject { ["trace_id"] = TraceId, ["span_id"] = SpanId };
            if (ParentSpanId is not null) o["parent_span_id"] = ParentSpanId;
            if (Operation is not null) o["op"] = Operation;
            if (withData)
            {
                if (Status is not null) o["status"] = Status;
                if (Data.Count > 0) o["data"] = Json.From(Data);
            }
            return o;
        }
    }

    internal JsonObject ToJson()
    {
        lock (_lock)
        {
            var o = new JsonObject
            {
                ["trace_id"] = TraceId, ["span_id"] = SpanId, ["description"] = Name,
                ["start_timestamp"] = Json.Seconds(StartTimestamp),
                ["timestamp"] = Json.Seconds(EndTimestamp ?? DateTimeOffset.UtcNow),
            };
            if (ParentSpanId is not null) o["parent_span_id"] = ParentSpanId;
            if (Operation is not null) o["op"] = Operation;
            if (Status is not null) o["status"] = Status;
            if (Data.Count > 0) o["data"] = Json.From(Data);
            if (Tags.Count > 0) o["tags"] = Json.From(Tags);
            return o;
        }
    }
}

/// <summary>W3C traceparent and baggage (PROTOCOL.md section 9).</summary>
public static class Propagation
{
    private static readonly Regex TraceparentRe = new(@"^\s*([0-9a-f]{2})-([0-9a-f]{32})-([0-9a-f]{16})-([0-9a-f]{2})\s*$", RegexOptions.Compiled);

    public static bool TryParseTraceparent(string? value, out string traceId, out string spanId, out bool sampled)
    {
        traceId = spanId = ""; sampled = false;
        if (value is null) return false;
        var m = TraceparentRe.Match(value.ToLowerInvariant());
        if (!m.Success || m.Groups[1].Value == "ff" || m.Groups[2].Value == new string('0', 32) || m.Groups[3].Value == new string('0', 16))
            return false;
        traceId = m.Groups[2].Value;
        spanId = m.Groups[3].Value;
        sampled = (Convert.ToInt32(m.Groups[4].Value, 16) & 1) == 1;
        return true;
    }

    public static Dictionary<string, string> ParseBaggage(string? value)
    {
        var d = new Dictionary<string, string>();
        foreach (var part in (value ?? "").Split(','))
        {
            var eq = part.IndexOf('=');
            if (eq <= 0) continue;
            var k = part[..eq].Trim();
            if (!k.StartsWith("loglize-", StringComparison.Ordinal)) continue;
            var v = part[(eq + 1)..];
            var semi = v.IndexOf(';');
            if (semi >= 0) v = v[..semi];
            d[k["loglize-".Length..]] = Uri.UnescapeDataString(v.Trim());
        }
        return d;
    }

    internal static string ToBaggage(JsonObject? dsc)
    {
        if (dsc is null) return "";
        return string.Join(",", dsc.Where(kv => kv.Value is not null)
            .Select(kv => "loglize-" + kv.Key + "=" + Uri.EscapeDataString(kv.Value!.ToString())));
    }

    /// <summary>The rule every Loglize SDK shares: flag 01 means sampled; flag 00 means "not sampled" only when baggage
    /// carries loglize-sampled=false, otherwise this service decides.</summary>
    internal static PropagationContext Continue(string? traceparent, string? baggage)
    {
        if (!TryParseTraceparent(traceparent, out var tid, out var parent, out var flag))
            return new PropagationContext(Json.Id(16), Json.Id(8), null, null, null);
        var dsc = ParseBaggage(baggage);
        bool? sampled = flag ? true : dsc.TryGetValue("sampled", out var s) && s == "false" ? false : null;
        JsonObject? dscJson = null;
        if (dsc.Count > 0)
        {
            dscJson = new JsonObject();
            foreach (var (k, v) in dsc) dscJson[k] = v;
        }
        return new PropagationContext(tid, Json.Id(8), parent, sampled, dscJson);
    }
}
