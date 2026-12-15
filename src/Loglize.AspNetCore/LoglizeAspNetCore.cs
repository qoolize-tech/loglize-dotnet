using System.Diagnostics;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Http;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Loglize.AspNetCore;

/// <summary>Options for ASP.NET Core; also read from the "Loglize" configuration section.</summary>
public class LoglizeAspNetCoreOptions : LoglizeOptions
{
    /// <summary>Paths not traced (health checks).</summary>
    public List<string> IgnorePaths { get; } = new() { "/health", "/healthz", "/ready", "/readyz", "/livez", "/metrics", "/favicon.ico" };
    /// <summary>ILogger records at or above this level become events. Default Error.</summary>
    public LogLevel MinimumEventLevel { get; set; } = LogLevel.Error;
    /// <summary>ILogger records at or above this level become breadcrumbs. Default Information.</summary>
    public LogLevel MinimumBreadcrumbLevel { get; set; } = LogLevel.Information;
    /// <summary>ILogger records at or above this level go to Loglize Logs (with EnableLogs). Default Information.</summary>
    public LogLevel MinimumLogLevel { get; set; } = LogLevel.Information;
}

public static class LoglizeWebHostBuilderExtensions
{
    /// <summary>Adds Loglize: <c>builder.WebHost.UseLoglize(o =&gt; o.Dsn = "...")</c>.</summary>
    public static IWebHostBuilder UseLoglize(this IWebHostBuilder builder, Action<LoglizeAspNetCoreOptions>? configure = null) =>
        builder.ConfigureServices((ctx, services) =>
        {
            services.AddLoglize(o =>
            {
                ctx.Configuration.GetSection("Loglize").Bind(o);
                o.Environment ??= ctx.HostingEnvironment.EnvironmentName;
                configure?.Invoke(o);
            });
        });

    /// <summary>Adds Loglize with a DSN.</summary>
    public static IWebHostBuilder UseLoglize(this IWebHostBuilder builder, string dsn) => builder.UseLoglize(o => o.Dsn = dsn);
}

public static class LoglizeServiceCollectionExtensions
{
    /// <summary>Registers Loglize: the SDK starts with the app and flushes when it stops.</summary>
    public static IServiceCollection AddLoglize(this IServiceCollection services, Action<LoglizeAspNetCoreOptions>? configure = null)
    {
        if (configure is not null) services.Configure(configure);
        else services.AddOptions<LoglizeAspNetCoreOptions>();
        services.TryAddEnumerable(ServiceDescriptor.Transient<IStartupFilter, LoglizeStartupFilter>());
        services.TryAddEnumerable(ServiceDescriptor.Singleton<ILoggerProvider, LoglizeLoggerProvider>());
        services.TryAddEnumerable(ServiceDescriptor.Singleton<IHttpMessageHandlerBuilderFilter, LoglizeHttpHandlerFilter>());
        services.TryAddEnumerable(ServiceDescriptor.Singleton<IHostedService, LoglizeLifetime>());
        return services;
    }
}

internal sealed class LoglizeStartupFilter(IOptions<LoglizeAspNetCoreOptions> options) : IStartupFilter
{
    public Action<IApplicationBuilder> Configure(Action<IApplicationBuilder> next) => app =>
    {
        LoglizeLifetime.EnsureStarted(options.Value);
        app.UseMiddleware<LoglizeMiddleware>();
        next(app);
    };
}

/// <summary>Starts the SDK with the app (if the startup filter has not) and flushes it on shutdown.</summary>
internal sealed class LoglizeLifetime(IOptions<LoglizeAspNetCoreOptions> options) : IHostedService
{
    private static int _started;
    private static IDisposable? _sdk;
    private static IDisposable? _diagnostics;

    internal static void EnsureStarted(LoglizeAspNetCoreOptions o)
    {
        if (Interlocked.Exchange(ref _started, 1) == 1) return;
        _sdk = LoglizeSdk.Init(o);
        _diagnostics = DiagnosticListener.AllListeners.Subscribe(new AspNetCoreDiagnostics());
    }

    public Task StartAsync(CancellationToken cancellationToken)
    {
        EnsureStarted(options.Value);
        return Task.CompletedTask;
    }

    public async Task StopAsync(CancellationToken cancellationToken)
    {
        await LoglizeSdk.FlushAsync(options.Value.ShutdownTimeout).ConfigureAwait(false);
    }

    internal static void ResetForTests()
    {
        _diagnostics?.Dispose();
        _sdk?.Dispose();
        _diagnostics = null;
        _sdk = null;
        _started = 0;
    }
}

/// <summary>One transaction and scope per request; unhandled exceptions reported (mechanism handled=false).</summary>
internal sealed class LoglizeMiddleware(RequestDelegate next, IOptions<LoglizeAspNetCoreOptions> options)
{
    internal const string ScopeKey = "loglize.scope";

    public async Task InvokeAsync(HttpContext ctx)
    {
        var client = LoglizeSdk.Client;
        if (client is null || !client.IsEnabled)
        {
            await next(ctx);
            return;
        }
        var o = options.Value;
        using var _ = LoglizeSdk.PushScope();
        var scope = LoglizeSdk.CurrentScope;
        scope.ActiveSpan = null;
        var req = ctx.Request;
        scope.SetRequest(RequestJson(ctx, client.Options.SendDefaultPii));
        LoglizeSdk.ContinueTrace(req.Headers["traceparent"].ToString(), req.Headers["baggage"].ToString());
        LoglizeSdk.StartRequestSession();
        if (client.Options.SendDefaultPii && ctx.Connection.RemoteIpAddress is { } ip)
            scope.User = new User { IpAddress = ip.ToString() };
        ctx.Items[ScopeKey] = scope;

        var path = req.Path.HasValue ? req.Path.Value! : "/";
        Span? tx = null;
        if (!o.IgnorePaths.Contains(path, StringComparer.OrdinalIgnoreCase))
        {
            tx = new Span(client, scope, $"{req.Method} {path}", "http.server", scope.Propagation, TransactionSource.Url,
                new Dictionary<string, object?> { ["http.request.method"] = req.Method, ["url.path"] = path, ["loglize.origin"] = "aspnetcore" });
        }
        scope.TransactionName = $"{req.Method} {path}";
        var failed = false;
        try
        {
            await next(ctx);
        }
        catch (Exception ex)
        {
            failed = true;
            NameFromEndpoint(ctx, scope, tx);
            AttachUser(ctx, scope, client);
            tx?.SetData("exception.type", ex.GetType().FullName);
            client.CaptureException(ex, scope, "aspnetcore", handled: false);
            throw;
        }
        finally
        {
            NameFromEndpoint(ctx, scope, tx);
            var status = failed && !ctx.Response.HasStarted ? 500 : ctx.Response.StatusCode;
            if (tx is not null)
            {
                tx.SetHttpStatus(status);
                tx.Finish();
            }
            LoglizeSdk.EndRequestSession(status >= 500);
        }
    }

    internal static void NameFromEndpoint(HttpContext ctx, Scope scope, Span? tx)
    {
        if (ctx.GetEndpoint() is RouteEndpoint re && re.RoutePattern.RawText is { } raw)
        {
            var route = raw.StartsWith('/') ? raw : "/" + raw;
            var name = $"{ctx.Request.Method} {route}";
            scope.TransactionName = name;
            if (tx is not null)
            {
                tx.Name = name;
                tx.Source = TransactionSource.Route;
                tx.SetData("http.route", route);
            }
        }
    }

    internal static void AttachUser(HttpContext ctx, Scope scope, LoglizeClient client)
    {
        if (!client.Options.SendDefaultPii || ctx.User?.Identity is not { IsAuthenticated: true } id) return;
        var u = scope.User ?? new User();
        u.Username ??= id.Name;
        u.Id ??= ctx.User.FindFirst("sub")?.Value ?? ctx.User.FindFirst(System.Security.Claims.ClaimTypes.NameIdentifier)?.Value;
        u.Email ??= ctx.User.FindFirst(System.Security.Claims.ClaimTypes.Email)?.Value;
        scope.User = u;
    }

    private static JsonObject RequestJson(HttpContext ctx, bool pii)
    {
        var r = ctx.Request;
        var headers = new JsonObject();
        foreach (var h in r.Headers) headers[h.Key] = h.Value.ToString();
        var o = new JsonObject
        {
            ["method"] = r.Method,
            ["url"] = $"{r.Scheme}://{r.Host}{r.PathBase}{r.Path}",
            ["headers"] = headers,
        };
        if (r.QueryString.HasValue) o["query_string"] = r.QueryString.Value!.TrimStart('?');
        if (pii)
        {
            if (r.Headers.Cookie.Count > 0) o["cookies"] = r.Headers.Cookie.ToString();
            if (ctx.Connection.RemoteIpAddress is { } ip) o["env"] = new JsonObject { ["REMOTE_ADDR"] = ip.ToString() };
        }
        return o;
    }
}

/// <summary>Exceptions that UseExceptionHandler or the developer exception page handle never reach the middleware;
/// ASP.NET Core reports them as diagnostic events.</summary>
internal sealed class AspNetCoreDiagnostics : IObserver<DiagnosticListener>, IObserver<KeyValuePair<string, object?>>
{
    private const string Handled = "Microsoft.AspNetCore.Diagnostics.HandledException";
    private const string Unhandled = "Microsoft.AspNetCore.Diagnostics.UnhandledException";

    public void OnNext(DiagnosticListener listener)
    {
        if (listener.Name == "Microsoft.AspNetCore")
            listener.Subscribe(this, name => name is Handled or Unhandled);
    }

    public void OnNext(KeyValuePair<string, object?> evt)
    {
        if (evt.Key is not (Handled or Unhandled) || evt.Value is null) return;
        var t = evt.Value.GetType();
        var ex = t.GetProperty("exception")?.GetValue(evt.Value) as Exception;
        var ctx = t.GetProperty("httpContext")?.GetValue(evt.Value) as HttpContext;
        var client = LoglizeSdk.Client;
        if (ex is null || client is null) return;
        var scope = ctx?.Items[LoglizeMiddleware.ScopeKey] as Scope ?? LoglizeSdk.CurrentScope;
        if (ctx is not null)
        {
            LoglizeMiddleware.NameFromEndpoint(ctx, scope, scope.ActiveSpan?.Root);
            LoglizeMiddleware.AttachUser(ctx, scope, client);
        }
        scope.ActiveSpan?.Root.SetData("exception.type", ex.GetType().FullName);
        client.CaptureException(ex, scope, "aspnetcore", handled: false);
    }

    public void OnCompleted() { }
    public void OnError(Exception error) { }
}

/// <summary>ILogger: records become events, breadcrumbs, and (with EnableLogs) Loglize Logs.</summary>
internal sealed class LoglizeLoggerProvider(IOptions<LoglizeAspNetCoreOptions> options) : ILoggerProvider
{
    public ILogger CreateLogger(string categoryName) => new LoglizeILogger(categoryName, options.Value);
    public void Dispose() { }
}

internal sealed class LoglizeILogger(string category, LoglizeAspNetCoreOptions o) : ILogger
{
    private readonly bool _ignored = category.StartsWith("Loglize", StringComparison.Ordinal) ||
                                     category.StartsWith("System.Net.Http.HttpClient.Loglize", StringComparison.Ordinal);

    public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

    public bool IsEnabled(LogLevel level) => !_ignored && level != LogLevel.None &&
        (level >= o.MinimumBreadcrumbLevel || level >= o.MinimumEventLevel || (o.EnableLogs && level >= o.MinimumLogLevel));

    public void Log<TState>(LogLevel level, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
    {
        var client = LoglizeSdk.Client;
        if (client is null || !client.IsEnabled || !IsEnabled(level)) return;
        var message = formatter(state, exception);
        var attrs = new Dictionary<string, object?> { ["logger.name"] = category };
        string? template = null;
        if (state is IReadOnlyList<KeyValuePair<string, object?>> kvs)
        {
            foreach (var kv in kvs)
            {
                if (kv.Key == "{OriginalFormat}") template = kv.Value as string;
                else attrs[kv.Key] = kv.Value;
            }
        }
        if (eventId.Id != 0) attrs["event.id"] = eventId.Id;
        var scope = LoglizeSdk.CurrentScope;

        if (level >= o.MinimumEventLevel)
        {
            var lvl = level >= LogLevel.Critical ? Level.Fatal : Level.Error;
            if (exception is not null)
            {
                LoglizeSdk.WithScope(s =>
                {
                    s.Level = lvl;
                    foreach (var (k, v) in attrs) s.SetExtra(k, v);
                    if (message.Length > 0) s.SetExtra("log.message", message);
                    client.CaptureException(exception, s, "ILogger", handled: true);
                });
            }
            else
            {
                var e = new LoglizeEvent { Message = message, Level = lvl == Level.Fatal ? "fatal" : "error" };
                e.Payload["logger"] = category;
                if (template is not null) e.Payload["logentry"] = new JsonObject { ["message"] = template, ["formatted"] = message };
                foreach (var (k, v) in attrs) e.Extra[k] = Json.From(v);
                client.CaptureEvent(e, scope);
            }
        }
        else if (level >= o.MinimumBreadcrumbLevel)
        {
            var crumb = new Breadcrumb(message, category, level >= LogLevel.Warning ? Level.Warning : Level.Info) { Type = "log" };
            foreach (var (k, v) in attrs) if (k != "logger.name") crumb.Data[k] = v?.ToString();
            LoglizeSdk.AddBreadcrumb(crumb);
        }

        if (client.Options.EnableLogs && level >= o.MinimumLogLevel)
        {
            if (template is not null) attrs["loglize.message.template"] = template;
            var lv = level switch
            {
                LogLevel.Trace => "trace", LogLevel.Debug => "debug", LogLevel.Information => "info",
                LogLevel.Warning => "warn", LogLevel.Error => "error", _ => "fatal",
            };
            client.CaptureLog(lv, message, attrs, scope);
        }
    }
}

/// <summary>Adds the tracing handler to every IHttpClientFactory client.</summary>
internal sealed class LoglizeHttpHandlerFilter : IHttpMessageHandlerBuilderFilter
{
    public Action<HttpMessageHandlerBuilder> Configure(Action<HttpMessageHandlerBuilder> next) => builder =>
    {
        next(builder);
        builder.AdditionalHandlers.Insert(0, new LoglizeHttpMessageHandler());
    };
}

/// <summary>Outgoing requests: a span under the active one, a breadcrumb, and the traceparent / baggage headers.
/// Use it directly with <c>new HttpClient(new LoglizeHttpMessageHandler(new HttpClientHandler()))</c>.</summary>
public sealed class LoglizeHttpMessageHandler : DelegatingHandler
{
    public LoglizeHttpMessageHandler() { }

    public LoglizeHttpMessageHandler(HttpMessageHandler inner) : base(inner) { }

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        var client = LoglizeSdk.Client;
        if (client is null || !client.IsEnabled || request.Headers.Contains("X-Loglize-Sdk-Request"))
            return await base.SendAsync(request, cancellationToken).ConfigureAwait(false);
        var url = request.RequestUri is { } u ? u.GetLeftPart(UriPartial.Path) : "";
        var method = request.Method.Method;
        Span? span = null;
        if (LoglizeSdk.ActiveSpan is { } parent)
        {
            span = parent.StartChild("http.client", $"{method} {url}");
            span.SetData("http.request.method", method).SetData("url.full", url).SetData("server.address", request.RequestUri?.Host);
        }
        if (Propagate(client, url))
        {
            var headers = LoglizeSdk.GetTraceHeaders();
            request.Headers.Remove("traceparent");
            request.Headers.TryAddWithoutValidation("traceparent", span?.ToTraceparent() ?? headers.GetValueOrDefault("traceparent"));
            if (headers.TryGetValue("baggage", out var bag) && !request.Headers.Contains("baggage"))
                request.Headers.TryAddWithoutValidation("baggage", bag);
        }
        var crumb = new Breadcrumb { Type = "http", Category = "http" };
        crumb.Data["method"] = method;
        crumb.Data["url"] = url;
        try
        {
            var resp = await base.SendAsync(request, cancellationToken).ConfigureAwait(false);
            var code = (int)resp.StatusCode;
            span?.SetHttpStatus(code);
            crumb.Data["status_code"] = code;
            if (code >= 400) crumb.Level = Level.Warning;
            return resp;
        }
        catch (Exception ex)
        {
            span?.SetData("exception.type", ex.GetType().FullName);
            if (span is not null) span.Status = ex is OperationCanceledException ? SpanStatus.Cancelled : SpanStatus.InternalError;
            crumb.Level = Level.Error;
            throw;
        }
        finally
        {
            span?.Finish();
            LoglizeSdk.AddBreadcrumb(crumb);
        }
    }

    private static bool Propagate(LoglizeClient client, string url)
    {
        var targets = client.Options.TracePropagationTargets;
        if (targets.Count == 0) return true;
        foreach (var t in targets)
        {
            if (url.Contains(t, StringComparison.OrdinalIgnoreCase)) return true;
            try { if (System.Text.RegularExpressions.Regex.IsMatch(url, t)) return true; } catch (ArgumentException) { }
        }
        return false;
    }
}
