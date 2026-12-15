using System.Text.Json.Nodes;

namespace Loglize;

/// <summary>Data merged into every event: tags, user, contexts, breadcrumbs, the active span.</summary>
public sealed class Scope
{
    private readonly object _lock = new();
    internal readonly Dictionary<string, string> Tags = new();
    internal readonly Dictionary<string, object?> Extra = new();
    internal readonly Dictionary<string, Dictionary<string, object?>> Contexts = new();
    internal readonly List<Breadcrumb> Breadcrumbs = new();
    internal readonly List<Func<LoglizeEvent, LoglizeEvent?>> Processors = new();
    internal User? UserValue;
    internal Level? LevelValue;
    internal string[]? FingerprintValue;
    internal string? TransactionName;
    internal JsonObject? Request;
    internal Span? ActiveSpan;
    internal PropagationContext? Propagation;
    internal RequestSession? Session;

    public void SetTag(string key, string value) { lock (_lock) Tags[key] = value; }
    public void RemoveTag(string key) { lock (_lock) Tags.Remove(key); }
    public void SetExtra(string key, object? value) { lock (_lock) Extra[key] = value; }
    public void SetContext(string key, Dictionary<string, object?>? value)
    {
        lock (_lock)
        {
            if (value is null) Contexts.Remove(key);
            else Contexts[key] = value;
        }
    }
    public User? User { get => UserValue; set { lock (_lock) UserValue = value; } }
    public Level? Level { get => LevelValue; set { lock (_lock) LevelValue = value; } }
    public string[]? Fingerprint { get => FingerprintValue; set { lock (_lock) FingerprintValue = value; } }
    public Span? Span => ActiveSpan;

    /// <summary>Names the transaction of events from this scope, and renames the active request transaction.</summary>
    public string? Transaction
    {
        get => TransactionName;
        set
        {
            lock (_lock) TransactionName = value;
            var root = ActiveSpan?.Root;
            if (value is not null && root is not null && root.Source != TransactionSource.Custom)
            {
                root.Name = value;
                root.Source = TransactionSource.Route;
            }
        }
    }

    public void SetRequest(JsonObject? request) { lock (_lock) Request = request; }

    public void AddBreadcrumb(Breadcrumb crumb, int max = 100)
    {
        if (max <= 0) return;
        lock (_lock)
        {
            Breadcrumbs.Add(crumb);
            if (Breadcrumbs.Count > max) Breadcrumbs.RemoveRange(0, Breadcrumbs.Count - max);
        }
    }

    public void ClearBreadcrumbs() { lock (_lock) Breadcrumbs.Clear(); }

    public void AddEventProcessor(Func<LoglizeEvent, LoglizeEvent?> processor) { lock (_lock) Processors.Add(processor); }

    public Scope Clone()
    {
        lock (_lock)
        {
            var s = new Scope();
            foreach (var (k, v) in Tags) s.Tags[k] = v;
            foreach (var (k, v) in Extra) s.Extra[k] = v;
            foreach (var (k, v) in Contexts) s.Contexts[k] = new Dictionary<string, object?>(v);
            s.Breadcrumbs.AddRange(Breadcrumbs);
            s.Processors.AddRange(Processors);
            s.UserValue = UserValue?.Clone();
            s.LevelValue = LevelValue;
            s.FingerprintValue = FingerprintValue;
            s.TransactionName = TransactionName;
            s.Request = Request?.DeepClone() as JsonObject;
            s.ActiveSpan = ActiveSpan;
            s.Propagation = Propagation;
            s.Session = Session;
            return s;
        }
    }

    /// <summary>Copies scope data into the event; the event's own values win.</summary>
    internal LoglizeEvent? Apply(LoglizeEvent e, int maxBreadcrumbs)
    {
        lock (_lock)
        {
            var p = e.Payload;
            if (Tags.Count > 0)
            {
                var tags = e.Tags;
                foreach (var (k, v) in Tags)
                    if (tags[k] is null) tags[k] = v;
            }
            if (Extra.Count > 0)
            {
                var extra = e.Extra;
                foreach (var (k, v) in Extra)
                    if (extra[k] is null) extra[k] = Json.From(v);
            }
            if (Contexts.Count > 0)
            {
                var ctx = e.Contexts;
                foreach (var (k, v) in Contexts)
                    if (ctx[k] is null) ctx[k] = Json.From(v);
            }
            if (p["user"] is null && UserValue is not null) p["user"] = UserValue.ToJson();
            if (p["fingerprint"] is null && FingerprintValue is not null)
                p["fingerprint"] = new JsonArray(FingerprintValue.Select(f => (JsonNode?)JsonValue.Create(f)).ToArray());
            if (!e.IsTransaction && p["transaction"] is null && TransactionName is not null) p["transaction"] = TransactionName;
            if (p["request"] is null && Request is not null) p["request"] = Request.DeepClone();
            if (!e.IsTransaction && Breadcrumbs.Count > 0)
            {
                var crumbs = Breadcrumbs.Skip(Math.Max(0, Breadcrumbs.Count - maxBreadcrumbs)).Select(b => (JsonNode?)b.ToJson()).ToArray();
                p["breadcrumbs"] = new JsonObject { ["values"] = new JsonArray(crumbs) };
            }
            var processors = Processors.ToArray();
            foreach (var fn in processors)
            {
                var next = fn(e);
                if (next is null) return null;
                e = next;
            }
            return e;
        }
    }
}
