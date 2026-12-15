using System.Collections.Concurrent;
using System.Runtime.InteropServices;
using System.Text.Json.Nodes;

namespace Loglize;

/// <summary>Builds events and hands them to the transport. Most apps use <see cref="LoglizeSdk"/> instead.</summary>
public sealed class LoglizeClient : IDisposable
{
    public LoglizeOptions Options { get; }
    public Dsn? Dsn { get; }
    internal readonly ITransport? Transport;
    private readonly ConcurrentDictionary<(string Reason, string Category), int> _dropped = new();
    private readonly object _buf = new();
    private List<JsonObject> _logs = new();
    private List<JsonObject> _metrics = new();
    private Dictionary<string, int> _sessions = new();
    private DateTimeOffset? _sessionsStarted;
    private readonly Timer? _timer;
    private bool _disposed;

    public LoglizeClient(LoglizeOptions options)
    {
        Options = options;
        options.ApplyEnvironment();
        SdkLog.Enabled = options.Debug;
        if (string.IsNullOrWhiteSpace(options.Dsn))
        {
            SdkLog.Log("no DSN: the SDK is disabled");
            return;
        }
        Dsn = Dsn.Parse(options.Dsn);
        Transport = options.Transport ?? new HttpTransport(Dsn, options, RecordLost);
        _timer = new Timer(_ => FlushBuffers(), null, options.FlushInterval, options.FlushInterval);
    }

    public bool IsEnabled => Transport is not null && !_disposed;

    internal bool TracingEnabled => Options.TracesSampleRate is not null || Options.TracesSampler is not null;

    internal void RecordLost(string reason, string category, int quantity)
    {
        if (category == "internal") return;
        _dropped.AddOrUpdate((reason, category), quantity, (_, v) => v + quantity);
    }

    internal JsonObject CreateDsc(string traceId, bool? sampled, double? rate, string? transaction)
    {
        var o = new JsonObject { ["trace_id"] = traceId };
        if (Dsn is not null) o["public_key"] = Dsn.PublicKey;
        if (Options.Release is not null) o["release"] = Options.Release;
        if (Options.Environment is not null) o["environment"] = Options.Environment;
        if (rate is not null) o["sample_rate"] = rate.Value.ToString(System.Globalization.CultureInfo.InvariantCulture);
        if (sampled is not null) o["sampled"] = sampled.Value ? "true" : "false";
        if (transaction is not null) o["transaction"] = transaction;
        return o;
    }

    public string? CaptureException(Exception ex, Scope? scope, string mechanism = "generic", bool handled = true)
    {
        if (!IsEnabled || !Dedupe.TryMark(ex)) return null;
        var e = new LoglizeEvent { Level = handled || mechanism != "AppDomain.UnhandledException" ? "error" : "fatal" };
        e.Payload["exception"] = new JsonObject { ["values"] = ExceptionProcessor.Build(ex, Options, mechanism, handled) };
        return CaptureEvent(e, scope, new Hint { OriginalException = ex });
    }

    public string? CaptureMessage(string message, Level level, Scope? scope)
    {
        if (!IsEnabled) return null;
        var e = new LoglizeEvent { Message = message, Level = LevelText.Of(level) };
        if (Options.AttachStacktrace)
        {
            var frames = ExceptionProcessor.Frames(new System.Diagnostics.StackTrace(1, true), Options);
            if (frames.Count > 0)
                e.Payload["threads"] = new JsonObject { ["values"] = new JsonArray(new JsonObject { ["current"] = true, ["stacktrace"] = new JsonObject { ["frames"] = frames } }) };
        }
        return CaptureEvent(e, scope, new Hint(), explicitLevel: true);
    }

    private bool Ignored(Hint hint)
    {
        if (hint.OriginalException is not { } ex) return false;
        var t = ex.GetType();
        foreach (var rule in Options.IgnoreExceptions)
            if (t.FullName == rule || t.Name == rule) return true;
        return false;
    }

    public string? CaptureEvent(LoglizeEvent e, Scope? scope = null, Hint? hint = null) => CaptureEvent(e, scope, hint ?? new Hint(), false);

    private string? CaptureEvent(LoglizeEvent e, Scope? scope, Hint hint, bool explicitLevel)
    {
        if (!IsEnabled || Ignored(hint)) return null;
        if (Options.SampleRate < 1 && Random.Shared.NextDouble() >= Options.SampleRate)
        {
            RecordLost("sample_rate", "error", 1);
            return null;
        }
        var prepared = Prepare(e, scope, explicitLevel);
        if (prepared is null)
        {
            RecordLost("event_processor", "error", 1);
            return null;
        }
        if (Options.BeforeSend is { } before)
        {
            try { prepared = before(prepared, hint); }
            catch (Exception ex) { SdkLog.Log("BeforeSend threw: " + ex.Message); }
            if (prepared is null)
            {
                RecordLost("before_send", "error", 1);
                return null;
            }
        }
        JsonObject? trace = null;
        if (scope?.ActiveSpan is { } span) trace = span.Root.Dsc;
        else if (scope?.Propagation is { } p) trace = p.Dsc ?? CreateDsc(p.TraceId, null, null, null);
        Transport!.Send(Envelope.Create(prepared.EventId, trace, new EnvelopeItem("event", prepared.Payload)));
        scope?.Session?.Mark(prepared);
        return prepared.EventId;
    }

    internal LoglizeEvent? Prepare(LoglizeEvent e, Scope? scope, bool explicitLevel = false)
    {
        var p = e.Payload;
        p["timestamp"] ??= Json.Now();
        p["platform"] = "csharp";
        if (p["release"] is null && Options.Release is not null) p["release"] = Options.Release;
        if (p["environment"] is null && Options.Environment is not null) p["environment"] = Options.Environment;
        if (p["dist"] is null && Options.Dist is not null) p["dist"] = Options.Dist;
        if (p["server_name"] is null && Options.ServerName is not null) p["server_name"] = Options.ServerName;
        var ctx = e.Contexts;
        ctx["runtime"] ??= new JsonObject { ["name"] = ".NET", ["version"] = System.Environment.Version.ToString(), ["raw_description"] = RuntimeInformation.FrameworkDescription };
        ctx["os"] ??= new JsonObject { ["name"] = RuntimeInformation.OSDescription };
        if (!e.IsTransaction && ctx["trace"] is null && scope is not null)
        {
            if (scope.ActiveSpan is { } span)
            {
                ctx["trace"] = span.TraceContext(false);
                p["transaction"] ??= span.Root.Name;
            }
            else if (scope.Propagation is { } prop)
            {
                var t = new JsonObject { ["trace_id"] = prop.TraceId, ["span_id"] = prop.SpanId };
                if (prop.ParentSpanId is not null) t["parent_span_id"] = prop.ParentSpanId;
                ctx["trace"] = t;
            }
        }
        if (!e.IsTransaction && !explicitLevel && scope?.LevelValue is { } lvl) p["level"] = LevelText.Of(lvl);
        if (!e.IsTransaction && explicitLevel && scope?.LevelValue is { } lvl2 && p["level"]?.GetValue<string>() == "info")
            p["level"] = LevelText.Of(lvl2);
        if (scope is not null)
        {
            var applied = scope.Apply(e, Options.MaxBreadcrumbs);
            if (applied is null) return null;
            e = applied;
            p = e.Payload;
        }
        p["sdk"] = new JsonObject
        {
            ["name"] = LoglizeSdk.SdkName, ["version"] = LoglizeSdk.Version,
            ["packages"] = new JsonArray(new JsonObject { ["name"] = "nuget:Loglize", ["version"] = LoglizeSdk.Version }),
        };
        if (!Options.SendDefaultPii) StripPii(p);
        return e;
    }

    private static readonly HashSet<string> SensitiveHeaders = new(StringComparer.OrdinalIgnoreCase)
    {
        "Authorization", "Cookie", "Set-Cookie", "X-Api-Key", "X-Loglize-Auth", "Proxy-Authorization", "X-Forwarded-For", "X-Real-IP",
    };

    private static void StripPii(JsonObject p)
    {
        if (p["request"] is JsonObject req)
        {
            if (req["headers"] is JsonObject h)
                foreach (var k in h.Select(kv => kv.Key).ToList())
                    if (SensitiveHeaders.Contains(k)) h.Remove(k);
            req.Remove("cookies");
            (req["env"] as JsonObject)?.Remove("REMOTE_ADDR");
        }
        if (p["user"] is JsonObject u && u["ip_address"]?.ToString() == "{{auto}}") u.Remove("ip_address");
    }

    internal void CaptureTransaction(Span root)
    {
        if (!IsEnabled) return;
        var children = root.Children();
        var e = new LoglizeEvent();
        var p = e.Payload;
        p["type"] = "transaction";
        p["transaction"] = root.Name;
        p["transaction_info"] = new JsonObject { ["source"] = root.Source.ToString().ToLowerInvariant() };
        p["start_timestamp"] = Json.Seconds(root.StartTimestamp);
        p["timestamp"] = Json.Seconds(root.EndTimestamp ?? DateTimeOffset.UtcNow);
        e.Contexts["trace"] = root.TraceContext(true);
        p["spans"] = new JsonArray(children.Select(c => (JsonNode?)c.ToJson()).ToArray());
        if (root.Tags.Count > 0) p["tags"] = Json.From(root.Tags);
        if (root.Measurements.Count > 0)
        {
            var m = new JsonObject();
            foreach (var (k, v) in root.Measurements) m[k] = v.DeepClone();
            p["measurements"] = m;
        }
        var scope = LoglizeSdk.CurrentScopeOrNull;
        var prepared = Prepare(e, scope);
        if (prepared is null) return;
        if (Options.BeforeSendTransaction is { } before)
        {
            prepared = before(prepared, new Hint());
            if (prepared is null)
            {
                RecordLost("before_send", "transaction", 1);
                RecordLost("before_send", "span", children.Length + 1);
                return;
            }
        }
        Transport!.Send(Envelope.Create(prepared.EventId, root.Dsc, new EnvelopeItem("transaction", prepared.Payload)));
    }

    // logs, metrics, check-ins, feedback ----------------------------------------------------------------------

    internal Dictionary<string, object?> BaseAttributes()
    {
        var a = new Dictionary<string, object?> { ["loglize.sdk.name"] = LoglizeSdk.SdkName, ["loglize.sdk.version"] = LoglizeSdk.Version };
        if (Options.Release is not null) a["loglize.release"] = Options.Release;
        if (Options.Environment is not null) a["loglize.environment"] = Options.Environment;
        if (Options.ServerName is not null) a["server.address"] = Options.ServerName;
        return a;
    }

    internal static JsonObject Typed(IDictionary<string, object?> attrs)
    {
        var o = new JsonObject();
        foreach (var (k, v) in attrs)
        {
            o[k] = v switch
            {
                bool b => new JsonObject { ["value"] = b, ["type"] = "boolean" },
                int or long or short or byte or uint or ulong => new JsonObject { ["value"] = Convert.ToInt64(v), ["type"] = "integer" },
                double or float or decimal => new JsonObject { ["value"] = Convert.ToDouble(v), ["type"] = "double" },
                null => new JsonObject { ["value"] = "", ["type"] = "string" },
                _ => new JsonObject { ["value"] = Json.Truncate(v.ToString() ?? ""), ["type"] = "string" },
            };
        }
        return o;
    }

    internal void CaptureLog(string level, string body, IDictionary<string, object?>? attributes, Scope? scope)
    {
        if (!IsEnabled || !Options.EnableLogs) return;
        var all = BaseAttributes();
        if (attributes is not null)
            foreach (var (k, v) in attributes) all[k] = v;
        var item = new LogItem(level, body, all);
        if (scope?.ActiveSpan is { } span) { item.TraceId = span.TraceId; item.SpanId = span.SpanId; }
        else if (scope?.Propagation is { } p) item.TraceId = p.TraceId;
        if (Options.BeforeSendLog is { } before)
        {
            item = before(item)!;
            if (item is null) { RecordLost("before_send", "log_item", 1); return; }
        }
        bool full;
        lock (_buf) { _logs.Add(item.ToJson()); full = _logs.Count >= 100; }
        if (full) FlushBuffers();
    }

    internal void CaptureMetric(string type, string name, double value, string? unit, IDictionary<string, object?>? attributes, Scope? scope)
    {
        if (!IsEnabled) return;
        var all = new Dictionary<string, object?>();
        if (Options.Release is not null) all["loglize.release"] = Options.Release;
        if (Options.Environment is not null) all["loglize.environment"] = Options.Environment;
        if (attributes is not null)
            foreach (var (k, v) in attributes) all[k] = v;
        var o = new JsonObject
        {
            ["timestamp"] = Json.Now(), ["name"] = name, ["type"] = type, ["value"] = value, ["unit"] = unit ?? "none",
            ["attributes"] = Typed(all),
        };
        if (scope?.ActiveSpan is { } span) { o["trace_id"] = span.TraceId; o["span_id"] = span.SpanId; }
        bool full;
        lock (_buf) { _metrics.Add(o); full = _metrics.Count >= 100; }
        if (full) FlushBuffers();
    }

    internal string? CaptureCheckIn(string slug, CheckInStatus status, string? id, TimeSpan? duration, MonitorConfig? config)
    {
        if (!IsEnabled) return null;
        id ??= Json.Id(16);
        var o = new JsonObject
        {
            ["check_in_id"] = id, ["monitor_slug"] = slug,
            ["status"] = status switch { CheckInStatus.InProgress => "in_progress", CheckInStatus.Ok => "ok", _ => "error" },
        };
        if (duration is { } d) o["duration"] = d.TotalSeconds;
        if (Options.Environment is not null) o["environment"] = Options.Environment;
        if (Options.Release is not null) o["release"] = Options.Release;
        if (config is not null) o["monitor_config"] = config.ToJson();
        Transport!.Send(Envelope.Create(null, null, new EnvelopeItem("check_in", o)));
        return id;
    }

    internal string? CaptureFeedback(JsonObject feedback, Scope? scope)
    {
        if (!IsEnabled) return null;
        var e = new LoglizeEvent();
        e.Payload["type"] = "feedback";
        e.Payload["level"] = "info";
        e.Contexts["feedback"] = feedback;
        var prepared = Prepare(e, scope);
        if (prepared is null) return null;
        Transport!.Send(Envelope.Create(prepared.EventId, null, new EnvelopeItem("feedback", prepared.Payload)));
        return prepared.EventId;
    }

    internal void EndSession(RequestSession session, bool serverError)
    {
        var status = session.Finish(serverError);
        if (status is null || !IsEnabled) return;
        lock (_buf)
        {
            _sessionsStarted ??= DateTimeOffset.UtcNow;
            _sessions[status] = _sessions.GetValueOrDefault(status) + 1;
        }
    }

    internal void FlushBuffers()
    {
        if (!IsEnabled) return;
        List<JsonObject> logs, metrics;
        Dictionary<string, int> sessions;
        DateTimeOffset? started;
        lock (_buf)
        {
            logs = _logs; _logs = new List<JsonObject>();
            metrics = _metrics; _metrics = new List<JsonObject>();
            sessions = _sessions; _sessions = new Dictionary<string, int>();
            started = _sessionsStarted; _sessionsStarted = null;
        }
        if (logs.Count > 0)
        {
            var it = new EnvelopeItem("log", new JsonObject { ["items"] = new JsonArray(logs.Select(l => (JsonNode?)l).ToArray()) });
            it.Headers["item_count"] = logs.Count;
            it.Headers["content_type"] = "application/json";
            Transport!.Send(Envelope.Create(null, null, it));
        }
        if (metrics.Count > 0)
        {
            var it = new EnvelopeItem("trace_metric", new JsonObject { ["items"] = new JsonArray(metrics.Select(l => (JsonNode?)l).ToArray()) });
            it.Headers["item_count"] = metrics.Count;
            it.Headers["content_type"] = "application/json";
            Transport!.Send(Envelope.Create(null, null, it));
        }
        if (sessions.Count > 0 && Options.Release is not null)
        {
            var t = started ?? DateTimeOffset.UtcNow;
            var agg = new JsonObject { ["started"] = new DateTimeOffset(t.Year, t.Month, t.Day, t.Hour, t.Minute, 0, TimeSpan.Zero).ToString("yyyy-MM-ddTHH:mm:ssZ") };
            foreach (var (k, v) in sessions) agg[k] = v;
            Transport!.Send(Envelope.Create(null, null, new EnvelopeItem("sessions", new JsonObject
            {
                ["aggregates"] = new JsonArray(agg),
                ["attrs"] = new JsonObject { ["release"] = Options.Release, ["environment"] = Options.Environment },
            })));
        }
        if (Options.SendClientReports && !_dropped.IsEmpty)
        {
            var list = new JsonArray();
            foreach (var key in _dropped.Keys.ToList())
                if (_dropped.TryRemove(key, out var n))
                    list.Add(new JsonObject { ["reason"] = key.Reason, ["category"] = key.Category, ["quantity"] = n });
            if (list.Count > 0)
                Transport!.Send(Envelope.Create(null, null, new EnvelopeItem("client_report", new JsonObject { ["timestamp"] = Json.Now(), ["discarded_events"] = list })));
        }
    }

    public async Task<bool> FlushAsync(TimeSpan timeout)
    {
        if (!IsEnabled) return true;
        FlushBuffers();
        return await Transport!.FlushAsync(timeout).ConfigureAwait(false);
    }

    public bool Flush(TimeSpan timeout) => FlushAsync(timeout).GetAwaiter().GetResult();

    public void Dispose()
    {
        if (_disposed || Transport is null) return;
        Flush(Options.ShutdownTimeout);
        _disposed = true;
        _timer?.Dispose();
        Transport.Dispose();
    }
}

/// <summary>Reports each exception object once (it may be seen by middleware, a logger and a diagnostic event).</summary>
internal static class Dedupe
{
    private static readonly System.Runtime.CompilerServices.ConditionalWeakTable<Exception, object> Seen = new();

    public static bool TryMark(Exception ex) => Seen.TryAdd(ex, true);

    public static bool IsMarked(Exception ex) => Seen.TryGetValue(ex, out _);
}

/// <summary>One structured log line (PROTOCOL.md section 7).</summary>
public sealed class LogItem
{
    public string Level { get; set; }
    public string Body { get; set; }
    public Dictionary<string, object?> Attributes { get; }
    public double Timestamp { get; set; } = Json.Now();
    public string? TraceId { get; set; }
    public string? SpanId { get; set; }

    public LogItem(string level, string body, Dictionary<string, object?> attributes)
    {
        Level = level; Body = body; Attributes = attributes;
    }

    internal JsonObject ToJson()
    {
        var o = new JsonObject { ["timestamp"] = Timestamp, ["level"] = Level, ["body"] = Body, ["attributes"] = LoglizeClient.Typed(Attributes) };
        if (TraceId is not null) o["trace_id"] = TraceId;
        if (SpanId is not null) o["span_id"] = SpanId;
        return o;
    }
}

/// <summary>A request counted for release health (crash-free rate).</summary>
internal sealed class RequestSession
{
    private int _state; // 0 ok, 1 errored, 2 crashed
    private int _done;

    public void Mark(LoglizeEvent e)
    {
        var crashed = e.Exceptions?.Any(x => x?["mechanism"]?["handled"]?.GetValue<bool>() == false) == true;
        if (crashed) Interlocked.Exchange(ref _state, 2);
        else if (e.Level is "error" or "fatal") Interlocked.CompareExchange(ref _state, 1, 0);
    }

    public string? Finish(bool serverError)
    {
        if (Interlocked.Exchange(ref _done, 1) == 1) return null;
        return _state switch { 2 => "crashed", 1 => "errored", _ => serverError ? "errored" : "exited" };
    }
}

public enum CheckInStatus { InProgress, Ok, Error }

/// <summary>Creates or updates a cron monitor with its schedule.</summary>
public sealed class MonitorConfig
{
    public string? Crontab { get; set; }
    public int? IntervalValue { get; set; }
    public string? IntervalUnit { get; set; }
    public int? CheckInMarginMinutes { get; set; }
    public int? MaxRuntimeMinutes { get; set; }
    public string? Timezone { get; set; }

    public static MonitorConfig Cron(string expression) => new() { Crontab = expression };
    public static MonitorConfig Interval(int value, string unit) => new() { IntervalValue = value, IntervalUnit = unit };

    internal JsonObject ToJson()
    {
        var o = new JsonObject
        {
            ["schedule"] = Crontab is not null
                ? new JsonObject { ["type"] = "crontab", ["value"] = Crontab }
                : new JsonObject { ["type"] = "interval", ["value"] = IntervalValue, ["unit"] = IntervalUnit },
        };
        if (CheckInMarginMinutes is not null) o["checkin_margin"] = CheckInMarginMinutes;
        if (MaxRuntimeMinutes is not null) o["max_runtime"] = MaxRuntimeMinutes;
        if (Timezone is not null) o["timezone"] = Timezone;
        return o;
    }
}
