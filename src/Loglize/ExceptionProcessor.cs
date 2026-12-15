using System.Diagnostics;
using System.Reflection;
using System.Text.Json.Nodes;

namespace Loglize;

/// <summary>Turns .NET exceptions into the protocol's exception chain (the reported exception last, its causes before).</summary>
internal static class ExceptionProcessor
{
    private const int MaxChain = 10;
    private const int ContextLines = 5;
    private static readonly Dictionary<string, string[]> FileCache = new();

    public static JsonArray Build(Exception ex, LoglizeOptions opts, string mechanism, bool handled)
    {
        var list = new List<JsonObject>();
        var seen = new HashSet<Exception>(ReferenceEqualityComparer.Instance);
        void Add(Exception e, string mech, string? source, int? parent)
        {
            if (list.Count >= MaxChain || !seen.Add(e)) return;
            var id = list.Count;
            var m = new JsonObject { ["type"] = mech, ["handled"] = handled, ["exception_id"] = id };
            if (parent is not null) m["parent_id"] = parent;
            if (source is not null) m["source"] = source;
            var isGroup = e is AggregateException;
            if (isGroup) m["is_exception_group"] = true;
            var t = e.GetType();
            var o = new JsonObject
            {
                ["type"] = t.Name,
                ["value"] = Json.Truncate(e.Message),
                ["mechanism"] = m,
            };
            if (t.Namespace is not null) o["module"] = t.Namespace;
            var frames = Frames(new StackTrace(e, true), opts);
            if (frames.Count > 0) o["stacktrace"] = new JsonObject { ["frames"] = frames };
            if (e.Data.Count > 0)
            {
                var data = new JsonObject();
                foreach (System.Collections.DictionaryEntry de in e.Data)
                    if (de.Key is string k) data[k] = Json.From(de.Value);
                m["data"] = data;
            }
            list.Add(o);
            if (e is AggregateException agg)
            {
                for (var i = 0; i < agg.InnerExceptions.Count; i++)
                    Add(agg.InnerExceptions[i], "chained", $"InnerExceptions[{i}]", id);
            }
            else if (e.InnerException is { } inner)
            {
                Add(inner, "chained", "InnerException", id);
            }
        }
        Add(ex, mechanism, null, null);
        list.Reverse();
        return new JsonArray(list.Select(o => (JsonNode?)o).ToArray());
    }

    public static JsonArray Frames(StackTrace st, LoglizeOptions opts)
    {
        var frames = new List<JsonObject>();
        foreach (var f in st.GetFrames())
        {
            var method = f.GetMethod();
            if (method is null) continue;
            var type = method.DeclaringType;
            var module = type?.FullName ?? type?.Name ?? "";
            if (IsSdkType(module)) continue;
            var o = new JsonObject
            {
                ["function"] = FunctionName(method),
                ["module"] = CleanTypeName(module),
                ["in_app"] = InApp(module, opts),
            };
            var file = f.GetFileName();
            var line = f.GetFileLineNumber();
            if (file is not null)
            {
                o["abs_path"] = file;
                o["filename"] = Path.GetFileName(file);
            }
            if (line > 0) o["lineno"] = line;
            var col = f.GetFileColumnNumber();
            if (col > 0) o["colno"] = col;
            if (file is not null && line > 0) AddContext(o, file, line);
            if (file is null && f.GetILOffset() >= 0)
            {
                o["instruction_addr"] = "0x" + f.GetILOffset().ToString("x");
                o["filename"] = method.Module.Name;
            }
            frames.Add(o);
        }
        // StackTrace lists the newest call first; the protocol wants the oldest first.
        frames.Reverse();
        if (frames.Count > 100) frames = frames.Take(50).Concat(frames.Skip(frames.Count - 50)).ToList();
        return new JsonArray(frames.Select(o => (JsonNode?)o).ToArray());
    }

    private static string FunctionName(MethodBase m)
    {
        var name = m.Name;
        var type = m.DeclaringType;
        // async / iterator state machines: Foo+<PayAsync>d__4.MoveNext -> PayAsync
        if (name == "MoveNext" && type is not null && type.Name.StartsWith('<'))
        {
            var end = type.Name.IndexOf('>');
            if (end > 1) return type.Name[1..end];
        }
        if (name.StartsWith('<') && name.IndexOf('>') is var e2 and > 1) return name[1..e2];
        return name;
    }

    private static string CleanTypeName(string module)
    {
        var plus = module.IndexOf("+<", StringComparison.Ordinal);
        return plus > 0 ? module[..plus] : module;
    }

    /// <summary>The SDK's own types: Loglize.X (core) and Loglize.AspNetCore.X; not an app's Loglize.Tests or similar.</summary>
    public static bool IsSdkType(string fullName) =>
        fullName.StartsWith("Loglize.AspNetCore.", StringComparison.Ordinal) ||
        (fullName.StartsWith("Loglize.", StringComparison.Ordinal) && fullName.IndexOf('.', "Loglize.".Length) < 0);

    public static bool InApp(string module, LoglizeOptions opts)
    {
        if (IsSdkType(module)) return false;
        foreach (var p in opts.InAppInclude)
            if (module.StartsWith(p, StringComparison.Ordinal)) return true;
        foreach (var p in opts.InAppExclude)
            if (module.StartsWith(p, StringComparison.Ordinal)) return false;
        return module.Length > 0;
    }

    private static void AddContext(JsonObject o, string file, int line)
    {
        string[]? lines;
        lock (FileCache)
        {
            if (!FileCache.TryGetValue(file, out lines))
            {
                if (FileCache.Count > 500) FileCache.Clear();
                try { lines = File.Exists(file) ? File.ReadAllLines(file) : null; } catch { lines = null; }
                FileCache[file] = lines!;
            }
        }
        if (lines is null || line > lines.Length) return;
        var i = line - 1;
        static string T(string s) => s.Length > 500 ? s[..500] : s;
        o["pre_context"] = new JsonArray(lines.Skip(Math.Max(0, i - ContextLines)).Take(Math.Min(ContextLines, i)).Select(l => (JsonNode?)JsonValue.Create(T(l))).ToArray());
        o["context_line"] = T(lines[i]);
        o["post_context"] = new JsonArray(lines.Skip(i + 1).Take(ContextLines).Select(l => (JsonNode?)JsonValue.Create(T(l))).ToArray());
    }
}
