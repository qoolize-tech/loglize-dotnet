using System.Text.Json.Nodes;

namespace Loglize;

/// <summary>Severity of an event.</summary>
public enum Level { Debug, Info, Warning, Error, Fatal }

internal static class LevelText
{
    public static string Of(Level l) => l switch
    {
        Level.Debug => "debug", Level.Info => "info", Level.Warning => "warning", Level.Error => "error", _ => "fatal",
    };
}

/// <summary>Who was affected.</summary>
public sealed class User
{
    public string? Id { get; set; }
    public string? Email { get; set; }
    public string? Username { get; set; }
    public string? IpAddress { get; set; }
    public Dictionary<string, string> Other { get; } = new();

    internal JsonObject ToJson()
    {
        var o = new JsonObject();
        if (Id is not null) o["id"] = Id;
        if (Email is not null) o["email"] = Email;
        if (Username is not null) o["username"] = Username;
        if (IpAddress is not null) o["ip_address"] = IpAddress;
        foreach (var (k, v) in Other) o[k] = v;
        return o;
    }

    internal User Clone()
    {
        var u = new User { Id = Id, Email = Email, Username = Username, IpAddress = IpAddress };
        foreach (var (k, v) in Other) u.Other[k] = v;
        return u;
    }
}

/// <summary>A step that happened before an event.</summary>
public sealed class Breadcrumb
{
    public string? Message { get; set; }
    public string? Category { get; set; }
    public string? Type { get; set; }
    public Level Level { get; set; } = Level.Info;
    public Dictionary<string, object?> Data { get; } = new();
    public double Timestamp { get; set; } = Json.Now();

    public Breadcrumb() { }

    public Breadcrumb(string message, string? category = null, Level level = Level.Info)
    {
        Message = message; Category = category; Level = level;
    }

    internal JsonObject ToJson()
    {
        var o = new JsonObject { ["timestamp"] = Timestamp, ["level"] = LevelText.Of(Level) };
        if (Message is not null) o["message"] = Message;
        if (Category is not null) o["category"] = Category;
        if (Type is not null) o["type"] = Type;
        if (Data.Count > 0) o["data"] = Json.From(Data);
        return o;
    }
}

/// <summary>An error, message, transaction or feedback (PROTOCOL.md sections 5 and 6), kept as JSON so any field of the
/// protocol can be set.</summary>
public sealed class LoglizeEvent
{
    public JsonObject Payload { get; }

    public LoglizeEvent(JsonObject? payload = null)
    {
        Payload = payload ?? new JsonObject();
        if (Payload["event_id"] is null) Payload["event_id"] = Json.Id(16);
    }

    public string EventId => (string)Payload["event_id"]!;

    public string? Message
    {
        get => Payload["message"]?["formatted"]?.GetValue<string>();
        set => Payload["message"] = value is null ? null : new JsonObject { ["formatted"] = value };
    }

    public string? Level
    {
        get => Payload["level"]?.GetValue<string>();
        set => Payload["level"] = value;
    }

    public string? Transaction
    {
        get => Payload["transaction"]?.GetValue<string>();
        set => Payload["transaction"] = value;
    }

    public bool IsTransaction => Payload["type"]?.GetValue<string>() == "transaction";

    public JsonObject Tags => Obj("tags");
    public JsonObject Contexts => Obj("contexts");
    public JsonObject Extra => Obj("extra");

    /// <summary>Exceptions, the reported one last.</summary>
    public JsonArray? Exceptions => Payload["exception"]?["values"] as JsonArray;

    internal JsonObject Obj(string key)
    {
        if (Payload[key] is JsonObject o) return o;
        var n = new JsonObject();
        Payload[key] = n;
        return n;
    }

    public override string ToString() => Payload.ToJsonString();
}

/// <summary>Holds a reference so `using (LoglizeSdk.PushScope())` can restore the previous scope.</summary>
internal sealed class Disposer(Action dispose) : IDisposable
{
    private Action? _dispose = dispose;
    public void Dispose() => Interlocked.Exchange(ref _dispose, null)?.Invoke();
}
