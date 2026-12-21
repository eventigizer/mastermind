namespace Mastermind;

/// <summary>
/// The user's per-card prefs — a <c>{card key: prefs}</c> map at <see cref="ClaudePaths.CardsJson"/>: the card a
/// dragged card sits right after, and the glow colour picked from its menu. The key is
/// <see cref="SessionStore.CardKey"/> — the session id, a placeholder's project key. A pref survives a restart and goes
/// when its session ends; a card never dragged keeps the default order. Mirrors <see cref="AutoAllowStore"/>:
/// cached map, atomic save, an unreadable file read as empty.
/// </summary>
internal static class CardStore
{
    /// <summary>One card's prefs. A null field is unset, and a card with none set leaves the file.</summary>
    internal sealed class Prefs
    {
        public string? After { get; set; }  // the card key it sits right after, Top for the head
        public string? Glow { get; set; }   // a CardPalette name
    }

    /// <summary>The anchor of a card dragged to the head of the list.</summary>
    public const string Top = "";

    private static readonly object _lock = new();
    private static Dictionary<string, Prefs> _map;

    private static Dictionary<string, Prefs> Map() =>
        _map ??= Json.Load<Dictionary<string, Prefs>>(ClaudePaths.CardsJson) ?? new Dictionary<string, Prefs>();

    /// <summary>The card key this card sits right after (<see cref="Top"/> for the head), or null when the user never
    /// dragged it.</summary>
    public static string? After(string key) => Read(key, p => p.After);

    /// <summary>The card's glow — a palette name — or null when it has none.</summary>
    public static string? Glow(string key) => Read(key, p => p.Glow);

    /// <summary>Set one card's glow; null takes it off.</summary>
    public static void SetGlow(string key, string? glow)
    {
        lock (_lock)
        {
            var map = Map();
            if (!string.IsNullOrEmpty(key))
            {
                Entry(map, key).Glow = glow;
                Save(map);
            }
        }
    }

    // One card's pref, read under the lock; the default when the card has none.
    private static T Read<T>(string key, Func<Prefs, T> pick)
    {
        lock (_lock) return !string.IsNullOrEmpty(key) && Map().TryGetValue(key, out var p) ? pick(p) : default;
    }

    // The card's prefs, made when it has none yet.
    private static Prefs Entry(Dictionary<string, Prefs> map, string key)
    {
        if (!map.TryGetValue(key, out var p)) map[key] = p = new Prefs();
        return p;
    }

    /// <summary>Hang each card on its anchor, in one save — a drop moves one card and may re-hang its neighbours.</summary>
    public static void Anchor(IReadOnlyDictionary<string, string> anchors)
    {
        lock (_lock)
        {
            var map = Map();
            foreach (var (key, after) in anchors) Entry(map, key).After = after;
            Save(map);
        }
    }

    /// <summary>Hang the cards that sat right after <paramref name="key"/> on <paramref name="heir"/> — that card is
    /// leaving the list, and they keep their place.</summary>
    public static void Rehang(string key, string heir)
    {
        lock (_lock)
        {
            var map = Map();
            var hung = map.Values.Where(p => p.After == key).ToList();
            foreach (var p in hung) p.After = heir;
            if (hung.Count > 0) Save(map);
        }
    }

    /// <summary>Drop one card's prefs — its session ended.</summary>
    public static void Remove(string key)
    {
        lock (_lock)
        {
            var map = Map();
            if (!string.IsNullOrEmpty(key) && map.Remove(key)) Save(map);
        }
    }

    /// <summary>Drop every anchor — the tray's Reset card order; a glow stays.</summary>
    public static void ClearOrder()
    {
        lock (_lock)
        {
            var map = Map();
            foreach (var p in map.Values) p.After = null;
            Save(map);
        }
    }

    /// <summary>Keep only the listed cards' prefs — the first scan's cards, so a session that ended while the app was
    /// down loses its place.</summary>
    public static void Prune(IEnumerable<string> keys)
    {
        var keep = new HashSet<string>(keys, StringComparer.Ordinal);
        lock (_lock)
        {
            var map = Map();
            var gone = map.Keys.Where(k => !keep.Contains(k)).ToList();
            foreach (var k in gone) map.Remove(k);
            if (gone.Count > 0) Save(map);
        }
    }

    // The file holds only what the user set: a card left with no pref leaves it.
    private static void Save(Dictionary<string, Prefs> map)
    {
        foreach (var k in map.Where(kv => kv.Value.After == null && kv.Value.Glow == null).Select(kv => kv.Key).ToList())
            map.Remove(k);
        Json.SaveAtomic(ClaudePaths.CardsJson, map);
    }
}
