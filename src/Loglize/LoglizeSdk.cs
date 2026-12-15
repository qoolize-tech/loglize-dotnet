using System.Text.Json.Nodes;

namespace Loglize;

/// <summary>The SDK's entry point.
/// <code>
/// using var _ = LoglizeSdk.Init(o => { o.Dsn = "https://&lt;key&gt;@&lt;ingest-host&gt;/&lt;project&gt;"; o.TracesSampleRate = 0.2; });
/// </code></summary>
public static class LoglizeSdk
{
    public const string SdkName = "loglize.dotnet";
    public const string Version = "0.1.0";

    private static LoglizeClient? _client;
    private static readonly Scope GlobalScope = new();
    private static readonly AsyncLocal<Scope?> Current = new();
    private static int _hooksInstalled;

    /// <summary>Starts the SDK. Dispose the result (or call <see cref="Close"/>) on shutdown to flush.</summary>
    public static IDisposable Init(Action<LoglizeOptions>? configure = null)
    {
        var o = new LoglizeOptions();
        configure?.Invoke(o);
        return Init(o);
    }

    public static IDisposable Init(string dsn) => Init(o => o.Dsn = dsn);

    public static IDisposable Init(LoglizeOptions options)
    {
        var client = new LoglizeClient(options);
        var old = Interlocked.Exchange(ref _client, client);
        old?.Dispose();
        if (client.IsEnabled && options.CaptureUnhandledExceptions && Interlocked.Exchange(ref _hooksInstalled, 1) == 0)
        {
            AppDomain.CurrentDomain.UnhandledException += (_, e) =>
            {
                if (e.ExceptionObject is Exception ex && _client is { } c)
                {
                    c.CaptureException(ex, CurrentScope, "AppDomain.UnhandledException", handled: false);
                    c.Flush(c.Options.ShutdownTimeout);
                }
            };
            TaskScheduler.UnobservedTaskException += (_, e) =>
                _client?.CaptureException(e.Exception, CurrentScope, "UnobservedTaskException", handled: false);
            AppDomain.CurrentDomain.ProcessExit += (_, _) => _client?.Flush(_client.Options.ShutdownTimeout);
        }
        return new Disposer(() => Close());
    }

    /// <summary>The active client (null before Init).</summary>
    public static LoglizeClient? Client => _client;

    public static bool IsEnabled => _client?.IsEnabled == true;

    /// <summary>The scope events are captured with: the request's (or block's) scope, else the global one.</summary>
    public static Scope CurrentScope => Current.Value ?? GlobalScope;

    internal static Scope? CurrentScopeOrNull => CurrentScope;

    /// <summary>Forks the current scope until the result is disposed: what frameworks do per request.</summary>
    public static IDisposable PushScope()
    {
        var previous = Current.Value;
        Current.Value = (previous ?? GlobalScope).Clone();
        return new Disposer(() => Current.Value = previous);
    }

    /// <summary>Runs <paramref name="action"/> with a copy of the current scope.</summary>
    public static void WithScope(Action<Scope> action)
    {
        using (PushScope()) action(CurrentScope);
    }

    public static void ConfigureScope(Action<Scope> action) => action(CurrentScope);

    public static string? CaptureException(Exception exception) => _client?.CaptureException(exception, CurrentScope);

    public static string? CaptureException(Exception exception, Action<Scope> configure)
    {
        string? id = null;
        WithScope(s => { configure(s); id = _client?.CaptureException(exception, s); });
        return id;
    }

    public static string? CaptureMessage(string message, Level level = Level.Info) => _client?.CaptureMessage(message, level, CurrentScope);

    public static string? CaptureEvent(LoglizeEvent e, Hint? hint = null) => _client?.CaptureEvent(e, CurrentScope, hint);

    public static void AddBreadcrumb(Breadcrumb crumb)
    {
        var c = _client;
        if (c is null || !c.IsEnabled) return;
        if (c.Options.BeforeBreadcrumb is { } before && before(crumb) is not { } kept) return;
        CurrentScope.AddBreadcrumb(crumb, c.Options.MaxBreadcrumbs);
    }

    public static void AddBreadcrumb(string message, string? category = null, Level level = Level.Info) =>
        AddBreadcrumb(new Breadcrumb(message, category, level));

    public static void SetUser(User? user) => CurrentScope.User = user;
    public static void SetTag(string key, string value) => CurrentScope.SetTag(key, value);
    public static void SetExtra(string key, object? value) => CurrentScope.SetExtra(key, value);
    public static void SetContext(string key, Dictionary<string, object?>? value) => CurrentScope.SetContext(key, value);

    // tracing -----------------------------------------------------------------------------------------------

    /// <summary>The active span of the current scope.</summary>
    public static Span? ActiveSpan => CurrentScope.ActiveSpan;

    /// <summary>Starts a transaction (a root span) on the current scope; dispose or Finish it.</summary>
    public static Span StartTransaction(string name, string? operation = null, IDictionary<string, object?>? attributes = null) =>
        new(_client, CurrentScope, name, operation, CurrentScope.Propagation, TransactionSource.Custom, attributes);

    /// <summary>Starts a child of the active span, or a transaction when there is none.</summary>
    public static Span StartSpan(string operation, string? description = null)
    {
        var parent = ActiveSpan;
        return parent is not null ? parent.StartChild(operation, description) : StartTransaction(description ?? operation, operation);
    }

    /// <summary>Continues an incoming trace (W3C traceparent and baggage) on the current scope.</summary>
    public static void ContinueTrace(string? traceparent, string? baggage) =>
        CurrentScope.Propagation = Propagation.Continue(traceparent, baggage);

    /// <summary>Headers to send with an outgoing request: traceparent and baggage.</summary>
    public static IReadOnlyDictionary<string, string> GetTraceHeaders()
    {
        var d = new Dictionary<string, string>();
        var scope = CurrentScope;
        if (scope.ActiveSpan is { } span)
        {
            d["traceparent"] = span.ToTraceparent();
            if (span.ToBaggage() is { Length: > 0 } b) d["baggage"] = b;
        }
        else if (scope.Propagation is { } p)
        {
            d["traceparent"] = $"00-{p.TraceId}-{p.SpanId}-{(p.Sampled == true ? "01" : "00")}";
            var dsc = p.Dsc ?? _client?.CreateDsc(p.TraceId, null, null, null);
            if (Propagation.ToBaggage(dsc) is { Length: > 0 } b) d["baggage"] = b;
        }
        return d;
    }

    // logs, metrics, monitors, feedback ------------------------------------------------------------------------

    /// <summary>Structured logs to Loglize Logs (needs EnableLogs): LoglizeSdk.Logger.Info("Order {0} paid", 42).</summary>
    public static LoglizeLogger Logger { get; } = new();

    /// <summary>Application metrics: LoglizeSdk.Metrics.Count("checkout.completed").</summary>
    public static LoglizeMetrics Metrics { get; } = new();

    public static string? CaptureCheckIn(string monitorSlug, CheckInStatus status, string? checkInId = null, TimeSpan? duration = null,
        MonitorConfig? config = null) => _client?.CaptureCheckIn(monitorSlug, status, checkInId, duration, config);

    /// <summary>Runs a scheduled job and reports in_progress, then ok or error.</summary>
    public static async Task WithMonitorAsync(string monitorSlug, Func<Task> job, MonitorConfig? config = null)
    {
        var id = CaptureCheckIn(monitorSlug, CheckInStatus.InProgress, config: config);
        var start = System.Diagnostics.Stopwatch.StartNew();
        try
        {
            await job().ConfigureAwait(false);
            CaptureCheckIn(monitorSlug, CheckInStatus.Ok, id, start.Elapsed, config);
        }
        catch
        {
            CaptureCheckIn(monitorSlug, CheckInStatus.Error, id, start.Elapsed, config);
            throw;
        }
    }

    public static void WithMonitor(string monitorSlug, Action job, MonitorConfig? config = null) =>
        WithMonitorAsync(monitorSlug, () => { job(); return Task.CompletedTask; }, config).GetAwaiter().GetResult();

    /// <summary>Sends user feedback, optionally linked to an event.</summary>
    public static string? CaptureFeedback(string message, string? name = null, string? email = null, string? associatedEventId = null, string? url = null)
    {
        var fb = new JsonObject { ["message"] = message };
        if (name is not null) fb["name"] = name;
        if (email is not null) fb["contact_email"] = email;
        if (url is not null) fb["url"] = url;
        if (associatedEventId is not null) fb["associated_event_id"] = associatedEventId;
        return _client?.CaptureFeedback(fb, CurrentScope);
    }

    // request sessions (frameworks) ---------------------------------------------------------------------------

    internal static void StartRequestSession()
    {
        if (_client is { IsEnabled: true } c && c.Options.AutoSessionTracking) CurrentScope.Session = new RequestSession();
    }

    internal static void EndRequestSession(bool serverError)
    {
        if (CurrentScope.Session is { } s) _client?.EndSession(s, serverError);
    }

    public static Task<bool> FlushAsync(TimeSpan? timeout = null) =>
        _client?.FlushAsync(timeout ?? _client.Options.ShutdownTimeout) ?? Task.FromResult(true);

    public static bool Flush(TimeSpan? timeout = null) => FlushAsync(timeout).GetAwaiter().GetResult();

    /// <summary>Flushes and stops the SDK.</summary>
    public static void Close()
    {
        var c = Interlocked.Exchange(ref _client, null);
        c?.Dispose();
    }

    internal static void ResetForTests()
    {
        Close();
        Current.Value = null;
        lock (GlobalScope)
        {
            GlobalScope.Tags.Clear();
            GlobalScope.Extra.Clear();
            GlobalScope.Contexts.Clear();
            GlobalScope.ClearBreadcrumbs();
            GlobalScope.UserValue = null;
            GlobalScope.LevelValue = null;
            GlobalScope.TransactionName = null;
            GlobalScope.Request = null;
            GlobalScope.ActiveSpan = null;
            GlobalScope.Propagation = null;
            GlobalScope.Session = null;
        }
    }
}

/// <summary>Structured logger for Loglize Logs. Format strings use string.Format placeholders ({0}).</summary>
public sealed class LoglizeLogger
{
    internal LoglizeLogger() { }

    private static void Log(string level, string template, object?[] args, IDictionary<string, object?>? attributes)
    {
        var c = LoglizeSdk.Client;
        if (c is null) return;
        var attrs = attributes is null ? new Dictionary<string, object?>() : new Dictionary<string, object?>(attributes);
        var body = template;
        if (args.Length > 0)
        {
            try { body = string.Format(System.Globalization.CultureInfo.InvariantCulture, template, args); } catch (FormatException) { }
            attrs["loglize.message.template"] = template;
            for (var i = 0; i < args.Length; i++) attrs[$"loglize.message.parameter.{i}"] = args[i];
        }
        c.CaptureLog(level, body, attrs, LoglizeSdk.CurrentScope);
    }

    public void Trace(string template, params object?[] args) => Log("trace", template, args, null);
    public void Debug(string template, params object?[] args) => Log("debug", template, args, null);
    public void Info(string template, params object?[] args) => Log("info", template, args, null);
    public void Warning(string template, params object?[] args) => Log("warn", template, args, null);
    public void Error(string template, params object?[] args) => Log("error", template, args, null);
    public void Fatal(string template, params object?[] args) => Log("fatal", template, args, null);

    /// <summary>A line with attributes: Logger.Log(LogLevel.Info, "order paid", new() { ["order.id"] = 42 }).</summary>
    public void Write(string level, string message, IDictionary<string, object?> attributes) => Log(level, message, Array.Empty<object?>(), attributes);
}

/// <summary>Application metrics.</summary>
public sealed class LoglizeMetrics
{
    internal LoglizeMetrics() { }

    public void Count(string name, double value = 1, IDictionary<string, object?>? attributes = null) =>
        LoglizeSdk.Client?.CaptureMetric("counter", name, value, null, attributes, LoglizeSdk.CurrentScope);

    public void Gauge(string name, double value, string? unit = null, IDictionary<string, object?>? attributes = null) =>
        LoglizeSdk.Client?.CaptureMetric("gauge", name, value, unit, attributes, LoglizeSdk.CurrentScope);

    public void Distribution(string name, double value, string? unit = null, IDictionary<string, object?>? attributes = null) =>
        LoglizeSdk.Client?.CaptureMetric("distribution", name, value, unit, attributes, LoglizeSdk.CurrentScope);
}
