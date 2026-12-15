# Loglize SDK for .NET

Errors, tracing, structured logs, metrics and cron monitors for .NET apps, sent to
[Loglize](https://loglize.qonnecthub.com).

| Package | For |
|---|---|
| `Loglize` | Any .NET 8+ app: console, worker, desktop |
| `Loglize.AspNetCore` | ASP.NET Core: requests, `ILogger`, `HttpClient` |

## ASP.NET Core

```bash
dotnet add package Loglize.AspNetCore
```

```csharp
// Program.cs
builder.WebHost.UseLoglize(o =>
{
    o.Dsn = "https://<key>@<ingest-host>/<project-id>";   // or LOGLIZE_DSN, or "Loglize:Dsn" in appsettings.json
    o.Environment = builder.Environment.EnvironmentName;
    o.TracesSampleRate = 0.2;                             // 20% of requests traced; leave unset to turn tracing off
    o.EnableLogs = true;                                  // ILogger records to Loglize Logs
});
```

Each request runs in its own scope, continues the caller's trace from the W3C `traceparent` header and becomes a
transaction named by its route (`GET /orders/{id}`). Unhandled exceptions are reported, including those that
`UseExceptionHandler` turns into an error page. `ILogger` errors become events, information becomes breadcrumbs.
Clients from `IHttpClientFactory` get a span per request and the trace headers.

## Any .NET app

```bash
dotnet add package Loglize
```

```csharp
using Loglize;

using var _ = LoglizeSdk.Init(o =>
{
    o.Dsn = "https://<key>@<ingest-host>/<project-id>";
    o.Release = "billing-worker@1.4.2";                  // or LOGLIZE_RELEASE
});

try { Charge(order); }
catch (Exception ex) { LoglizeSdk.CaptureException(ex); }

LoglizeSdk.CaptureMessage("Stock sync skipped", Level.Warning);
```

Unhandled and unobserved task exceptions are reported automatically.

Context that travels with every event:

```csharp
LoglizeSdk.SetUser(new User { Id = user.Id });
LoglizeSdk.SetTag("tenant", "acme");
LoglizeSdk.AddBreadcrumb("Coupon applied", "cart");
LoglizeSdk.WithScope(s => { s.SetTag("job", "import"); LoglizeSdk.CaptureMessage("Import finished"); });
```

## Tracing

```csharp
using var tx = LoglizeSdk.StartTransaction("nightly import", "task");
using (var span = LoglizeSdk.StartSpan("db.query", "SELECT orders")) { ... }
```

## Logs and metrics

```csharp
LoglizeSdk.Logger.Info("Order {0} paid", order.Id);
LoglizeSdk.Metrics.Count("checkout.completed");
LoglizeSdk.Metrics.Distribution("checkout.duration", 182, "millisecond");
```

## Cron monitors

```csharp
await LoglizeSdk.WithMonitorAsync("nightly-billing", BillAsync, MonitorConfig.Cron("0 3 * * *"));
```

Loglize alerts when a run fails, runs too long, or does not start on time.

## Options

| Option | Default | |
|---|---|---|
| `SampleRate` | `1` | Share of errors sent |
| `TracesSampleRate` / `TracesSampler` | off | Share of traces sent, or a function deciding per trace |
| `BeforeSend`, `BeforeSendTransaction`, `BeforeBreadcrumb`, `BeforeSendLog` | — | Change or drop (return `null`) |
| `SendDefaultPii` | `false` | Send IP addresses, cookies and the signed-in user |
| `IgnoreExceptions` | cancellations | Exception types never reported |
| `InAppInclude` / `InAppExclude` | not `System.`/`Microsoft.` | Namespaces that are (not) your code |
| `MaxBreadcrumbs` | `100` | |
| `Debug` | `false` | The SDK's own log lines on stderr |

.NET 8 or newer.

## License

MIT
