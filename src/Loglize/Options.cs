using System.Text.Json.Nodes;

namespace Loglize;

/// <summary>SDK options. Unset values fall back to LOGLIZE_DSN, LOGLIZE_RELEASE, LOGLIZE_ENVIRONMENT.</summary>
public class LoglizeOptions
{
    /// <summary>https://&lt;key&gt;@&lt;ingest-host&gt;/&lt;project-id&gt;. Without a DSN the SDK stays off.</summary>
    public string? Dsn { get; set; }
    public string? Release { get; set; }
    public string? Environment { get; set; }
    public string? Dist { get; set; }
    public string? ServerName { get; set; }

    /// <summary>Share of errors sent (0..1). Default 1.</summary>
    public double SampleRate { get; set; } = 1.0;
    /// <summary>Share of traces sent (0..1). Null turns tracing off unless <see cref="TracesSampler"/> is set.</summary>
    public double? TracesSampleRate { get; set; }
    /// <summary>Decides the sample rate per trace; overrides <see cref="TracesSampleRate"/>.</summary>
    public Func<SamplingContext, double?>? TracesSampler { get; set; }

    /// <summary>Change an event, or return null to drop it.</summary>
    public Func<LoglizeEvent, Hint, LoglizeEvent?>? BeforeSend { get; set; }
    public Func<LoglizeEvent, Hint, LoglizeEvent?>? BeforeSendTransaction { get; set; }
    public Func<Breadcrumb, Breadcrumb?>? BeforeBreadcrumb { get; set; }
    public Func<LogItem, LogItem?>? BeforeSendLog { get; set; }

    public int MaxBreadcrumbs { get; set; } = 100;
    /// <summary>Send IP addresses, cookies and the signed-in user. Default false.</summary>
    public bool SendDefaultPii { get; set; }
    /// <summary>Attach the call stack to messages.</summary>
    public bool AttachStacktrace { get; set; }
    /// <summary>Structured logs to Loglize Logs (LoglizeSdk.Logger and ILogger). Default false.</summary>
    public bool EnableLogs { get; set; }
    /// <summary>Exception types (full or short names) never reported.</summary>
    public List<string> IgnoreExceptions { get; } = new() { "System.OperationCanceledException", "System.Threading.Tasks.TaskCanceledException" };
    /// <summary>Namespace prefixes that are your code (default: everything outside System., Microsoft., Loglize.).</summary>
    public List<string> InAppInclude { get; } = new();
    public List<string> InAppExclude { get; } = new() { "System.", "Microsoft.", "Loglize.", "Npgsql.", "Grpc.", "Polly." };
    /// <summary>Outgoing requests that get traceparent/baggage. Empty = all.</summary>
    public List<string> TracePropagationTargets { get; } = new();
    /// <summary>Report AppDomain unhandled and unobserved task exceptions. Default true.</summary>
    public bool CaptureUnhandledExceptions { get; set; } = true;
    public bool AutoSessionTracking { get; set; } = true;
    public bool SendClientReports { get; set; } = true;
    public bool Debug { get; set; }
    public TimeSpan ShutdownTimeout { get; set; } = TimeSpan.FromSeconds(2);
    public int QueueSize { get; set; } = 30;
    public TimeSpan FlushInterval { get; set; } = TimeSpan.FromSeconds(5);

    /// <summary>Replaces the HTTP transport (tests).</summary>
    public ITransport? Transport { get; set; }
    /// <summary>The HttpMessageHandler the transport uses (proxies, tests).</summary>
    public HttpMessageHandler? HttpHandler { get; set; }

    internal void ApplyEnvironment()
    {
        Dsn ??= Env("LOGLIZE_DSN");
        Release ??= Env("LOGLIZE_RELEASE") ?? DetectRelease();
        Environment ??= Env("LOGLIZE_ENVIRONMENT") ?? Env("ASPNETCORE_ENVIRONMENT") ?? Env("DOTNET_ENVIRONMENT") ?? "production";
        ServerName ??= System.Environment.MachineName;
        if (TracesSampleRate is null && double.TryParse(Env("LOGLIZE_TRACES_SAMPLE_RATE"), System.Globalization.NumberStyles.Float,
                System.Globalization.CultureInfo.InvariantCulture, out var r))
            TracesSampleRate = r;
        if (Env("LOGLIZE_DEBUG") is "1" or "true") Debug = true;
    }

    private static string? Env(string name)
    {
        var v = System.Environment.GetEnvironmentVariable(name);
        return string.IsNullOrWhiteSpace(v) ? null : v;
    }

    private static string? DetectRelease()
    {
        foreach (var n in new[] { "GIT_COMMIT", "GITHUB_SHA", "CI_COMMIT_SHA", "SOURCE_VERSION" })
            if (Env(n) is { } v) return v;
        var asm = System.Reflection.Assembly.GetEntryAssembly();
        var info = asm?.GetCustomAttributes(typeof(System.Reflection.AssemblyInformationalVersionAttribute), false)
            .OfType<System.Reflection.AssemblyInformationalVersionAttribute>().FirstOrDefault()?.InformationalVersion;
        var name = asm?.GetName().Name;
        return info is null || name is null ? null : name + "@" + info;
    }
}

/// <summary>What <see cref="LoglizeOptions.TracesSampler"/> decides on.</summary>
public sealed record SamplingContext(string Name, string? Operation, bool? ParentSampled, IReadOnlyDictionary<string, object?> Attributes);

/// <summary>Extra information about an event for BeforeSend.</summary>
public sealed class Hint
{
    public Exception? OriginalException { get; init; }
    public object? Context { get; init; }
}

/// <summary>Parsed DSN (PROTOCOL.md section 1).</summary>
public sealed class Dsn
{
    public string Scheme { get; }
    public string PublicKey { get; }
    public string Host { get; }
    public string Path { get; }
    public string ProjectId { get; }

    private Dsn(string scheme, string key, string host, string path, string project)
    {
        Scheme = scheme; PublicKey = key; Host = host; Path = path; ProjectId = project;
    }

    public static Dsn Parse(string raw)
    {
        if (!Uri.TryCreate(raw.Trim(), UriKind.Absolute, out var u) || (u.Scheme != "https" && u.Scheme != "http"))
            throw new ArgumentException("Loglize: DSN must start with https:// or http://");
        if (string.IsNullOrEmpty(u.UserInfo))
            throw new ArgumentException("Loglize: DSN has no key (https://<key>@host/<project>)");
        var segments = u.AbsolutePath.Trim('/');
        if (segments.Length == 0)
            throw new ArgumentException("Loglize: DSN has no project id");
        var i = segments.LastIndexOf('/');
        var prefix = i >= 0 ? "/" + segments[..i] : "";
        var project = i >= 0 ? segments[(i + 1)..] : segments;
        var host = u.IsDefaultPort ? u.Host : u.Host + ":" + u.Port;
        return new Dsn(u.Scheme, u.UserInfo.Split(':')[0], host, prefix, project);
    }

    public Uri EnvelopeUri => new($"{Scheme}://{Host}{Path}/api/{ProjectId}/envelope/");

    public string AuthHeader => $"Loglize key={PublicKey}, version=1, client={LoglizeSdk.SdkName}/{LoglizeSdk.Version}";

    public override string ToString() => $"{Scheme}://{PublicKey}@{Host}{Path}/{ProjectId}";
}

internal static class Json
{
    public static JsonNode? From(object? v) => v switch
    {
        null => null,
        JsonNode n => n.DeepClone(),
        string s => JsonValue.Create(s),
        bool b => JsonValue.Create(b),
        int i => JsonValue.Create(i),
        long l => JsonValue.Create(l),
        double d => double.IsFinite(d) ? JsonValue.Create(d) : JsonValue.Create(d.ToString(System.Globalization.CultureInfo.InvariantCulture)),
        float f => From((double)f),
        decimal m => JsonValue.Create(m),
        short sh => JsonValue.Create(sh),
        byte by => JsonValue.Create(by),
        uint ui => JsonValue.Create(ui),
        ulong ul => JsonValue.Create(ul),
        DateTime dt => JsonValue.Create(dt.ToUniversalTime().ToString("o")),
        DateTimeOffset dto => JsonValue.Create(dto.ToUniversalTime().ToString("o")),
        Guid g => JsonValue.Create(g.ToString()),
        Enum e => JsonValue.Create(e.ToString()),
        IDictionary<string, string> sd => new JsonObject(sd.Select(kv => KeyValuePair.Create(kv.Key, (JsonNode?)JsonValue.Create(kv.Value)))),
        IDictionary<string, object?> od => new JsonObject(od.Select(kv => KeyValuePair.Create(kv.Key, From(kv.Value)))),
        System.Collections.IEnumerable en => new JsonArray(en.Cast<object?>().Take(200).Select(From).ToArray()),
        _ => JsonValue.Create(Truncate(v.ToString() ?? "")),
    };

    public static string Truncate(string s, int max = 8192) => s.Length <= max ? s : s[..max] + "...";

    public static double Now() => DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() / 1000.0;

    public static double Seconds(DateTimeOffset t) => t.ToUnixTimeMilliseconds() / 1000.0;

    public static string Id(int bytes)
    {
        Span<byte> b = stackalloc byte[bytes];
        System.Security.Cryptography.RandomNumberGenerator.Fill(b);
        return Convert.ToHexString(b).ToLowerInvariant();
    }
}
