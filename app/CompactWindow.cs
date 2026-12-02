using System.IO;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Mastermind;

/// <summary>
/// The window a session auto-compacts at, read as Claude Code reads it: the settings files from the highest precedence
/// down, the first holding a matching <c>modelSettings</c> entry or a top-level <c>autoCompactWindow</c> winning, and
/// <c>"auto"</c> or nothing set taking the window the global config caches for the model. A session's own environment
/// override and the model's own context cap are out of sight, so anything unreadable keeps <see cref="Fallback"/>.
/// </summary>
internal static class CompactWindow
{
    public const long Fallback = 1_000_000;
    private const long Minimum = 100_000;
    private static readonly TimeSpan Recheck = TimeSpan.FromSeconds(5);

    private static readonly Dictionary<string, (DateTime CheckedAt, DateTime Stamp, JsonElement? Root)> Files = new(StringComparer.OrdinalIgnoreCase);
    private static readonly object Gate = new();

    private static Action<string> _sink;
    private static readonly Dictionary<string, string> Logged = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Where a card's resolved window is logged — once per model and folder, again only when it moves.</summary>
    public static void Attach(Action<string> sink)
    {
        lock (Gate) _sink = sink;
    }

    /// <summary>The tokens a session of <paramref name="model"/> started in <paramref name="cwd"/> compacts at.</summary>
    public static long For(string model, string cwd)
    {
        var key = SettingsKey(model);
        JsonElement? chosen = null;
        string from = null;
        foreach (var (path, label) in SettingsFiles(cwd))
        {
            if (chosen is null && Read(path) is JsonElement root)
            {
                chosen = PerModel(root, key) ?? Property(root, "autoCompactWindow");
                if (chosen is not null) from = label;
            }
        }
        var (window, source) = (chosen is JsonElement value ? Tokens(value) : null) is long set ? (set, from) : Auto(key);
        Note(model, cwd, window, source);
        return window;
    }

    private static void Note(string model, string cwd, long window, string source)
    {
        Action<string> sink = null;
        var line = $"context · {(string.IsNullOrEmpty(model) ? "no model yet" : model)} in {Paths.Leaf(cwd)} compacts at {window:N0} tokens ({source})";
        lock (Gate)
        {
            var id = (model ?? "") + "|" + (cwd ?? "");
            if (!Logged.TryGetValue(id, out var was) || was != line)
            {
                Logged[id] = line;
                sink = _sink;
            }
        }
        sink?.Invoke(line);
    }

    /// <summary>A model name as a settings key: lower-cased, its <c>[1m]</c> suffix, Vertex <c>@date</c>, Bedrock prefix
    /// and version tail and trailing date dropped — the spellings Claude Code matches to one key.</summary>
    internal static string SettingsKey(string model)
    {
        var m = (model ?? "").Trim().ToLowerInvariant();
        int cut = m.IndexOf('[');
        if (cut >= 0) m = m[..cut];
        int at = m.IndexOf('@');
        if (at >= 0) m = m[..at];
        int bedrock = m.LastIndexOf("anthropic.", StringComparison.Ordinal);
        if (bedrock >= 0) m = m[(bedrock + "anthropic.".Length)..];
        m = Regex.Replace(m, @"-v\d+(:\d+)?$", "");
        return Regex.Replace(m, @"-\d{8}$", "");
    }

    private static IEnumerable<(string Path, string Label)> SettingsFiles(string cwd)
    {
        if (!string.IsNullOrEmpty(cwd))
        {
            yield return (ClaudePaths.SettingsLocal(cwd), "project settings.local.json");
            yield return (ClaudePaths.SettingsShared(cwd), "project settings.json");
        }
        yield return (ClaudePaths.UserSettings, "user settings.json");
    }

    // The window the global config caches for the model; the fallback where it holds none.
    private static (long Window, string Source) Auto(string key)
    {
        long? cached = null;
        if (Read(ClaudePaths.GlobalConfig) is JsonElement root && Property(root, "autoCompactWindowsCache") is JsonElement cache)
            cached = Match(cache, key) is JsonElement value ? Tokens(value) : null;
        return cached is long n ? (n, "the cached auto window") : (Fallback, "no window found, 1M kept");
    }

    // A modelSettings entry naming the model carries its autoCompactWindow; the file's own top level never does.
    private static JsonElement? PerModel(JsonElement root, string key)
    {
        JsonElement? window = null;
        if (Property(root, "modelSettings") is JsonElement models && Match(models, key) is JsonElement entry)
            window = Property(entry, "autoCompactWindow");
        return window;
    }

    // The object's entry for the model: the exact key first, else the first whose settings key matches.
    private static JsonElement? Match(JsonElement map, string key)
    {
        JsonElement? exact = null;
        JsonElement? first = null;
        if (key.Length > 0 && map.ValueKind == JsonValueKind.Object)
        {
            foreach (var entry in map.EnumerateObject())
            {
                if (entry.Name == key) exact ??= entry.Value;
                else if (SettingsKey(entry.Name) == key) first ??= entry.Value;
            }
        }
        return exact ?? first;
    }

    private static JsonElement? Property(JsonElement o, string name) =>
        o.ValueKind == JsonValueKind.Object && o.TryGetProperty(name, out var v) ? v : null;

    private static long? Tokens(JsonElement v) =>
        v.ValueKind == JsonValueKind.Number && v.TryGetInt64(out var n) && n >= Minimum ? n : null;

    // A file's parsed root, re-read only once its write time moves and no more than every few seconds — the global
    // config is large and rewritten often, and the bar asks on the UI thread.
    private static JsonElement? Read(string path)
    {
        lock (Gate)
        {
            var now = DateTime.UtcNow;
            if (!Files.TryGetValue(path, out var held) || now - held.CheckedAt >= Recheck)
            {
                var stamp = File.Exists(path) ? File.GetLastWriteTimeUtc(path) : DateTime.MinValue;
                var root = held.Root;
                if (held.CheckedAt == default || stamp != held.Stamp) root = Parse(path);
                held = (now, stamp, root);
                Files[path] = held;
            }
            return held.Root;
        }
    }

    private static JsonElement? Parse(string path)
    {
        JsonElement? root = null;
        try
        {
            var text = Json.ReadShared(path);
            if (text != null)
            {
                using var doc = JsonDocument.Parse(text, Json.Jsonc);
                root = doc.RootElement.Clone();
            }
        }
        catch (Exception ex) when (ex is IOException or JsonException or UnauthorizedAccessException or System.Text.DecoderFallbackException)
        {
            root = null;
        }
        return root;
    }
}
