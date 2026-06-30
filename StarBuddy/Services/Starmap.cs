namespace StarBuddy.Services;

using System.Reflection;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

/// <summary>
/// The canonical Star Citizen location list, generated from the scunpacked
/// starmap by <c>tools/build_starmap.py</c> and embedded as
/// <c>StarBuddy.Resources.starmap.json</c> (so releases ship no loose files).
///
/// The one job callers care about is <see cref="ResolveName"/>: turn a noisy
/// OCR'd location string — "Everus Har- bor above Hurston" — into the real place
/// it names ("Everus Harbor").
///
/// Matching strategy: strip every non-alphanumeric character (so a name the OCR
/// wrapped mid-word with a space or hyphen rejoins — "Port Tressler" / "Port
/// Tress-ler" / "Port Tress ler" all become "porttressler") and anchor at the
/// START of the text. A SC location reads "&lt;place&gt; above/on &lt;parent&gt;", so
/// anchoring at the start returns the place and never the trailing parent — which
/// also keeps a child whose parent's name is *longer* (Area18 → not ArcCorp).
///
/// One exception is handled up front: the old "&lt;place&gt; &lt;facility&gt; at &lt;parent&gt;"
/// phrasing some contracts use for Lagrange stations ("High Course Station at
/// Hurston's L5 Lagrange point"). There the descriptive name is the *suffix* of the
/// canonical name ("HUR-L5 High Course Station") — the code prefix is never shown —
/// so it's resolved by a suffix match, which also means the OCR-prone Lagrange code
/// ("L5"/"LS") is never read. See <see cref="ResolveDescriptive"/>.
/// </summary>
public static class Starmap
{
    /// <summary>One navigable location: a hub, station, outpost, planet, etc.</summary>
    public sealed class Location
    {
        public string  Name   { get; init; } = "";
        public string? Parent { get; init; }            // parent body's name, e.g. "microTech"
        public string  System { get; init; } = "";      // "stanton" | "pyro" | "nyx"
        public double  X      { get; init; }             // metres from the system star (origin)
        public double  Y      { get; init; }
        public double  Z      { get; init; }
        public bool    Qt     { get; init; }             // ValidQuantumTravelDestination
        public string? Nav    { get; init; }             // NavIcon: Station, Planet, Outpost…
        public string? Cls    { get; init; }             // Classification: Manmade, Planet…
        public bool    Dock   { get; init; }             // has a "Loading Dock" cargo amenity

        public override string ToString() => Name;
    }

    private const string ResourceName = "StarBuddy.Resources.starmap.json";

    // Below this normalized-Levenshtein similarity we treat a fuzzy guess as "no
    // match" and keep the original text rather than risk a wrong location.
    private const double FuzzyThreshold = 0.84;

    // Hard aliases for names no structural rule can derive: an abbreviation
    // ("NB Int." → New Babbage) or a spaceport that resolves to the *parent* landing
    // zone it serves, not itself ("Teasa Spaceport in Lorville" → Lorville). Keys and
    // values are compacted (lowercase, alphanumerics only); a key is matched as a
    // start-anchored prefix of the compacted text.
    private static readonly (string Alias, string Canonical)[] Aliases =
    [
        ("nbint",          "newbabbage"),
        ("teasaspaceport", "lorville"),
    ];

    // Parent-only mis-parses: when the OCR drops the orbital station's own name and
    // keeps only "above <planet>" ("above Hurston"), resolve to that planet's main
    // cargo station — the place a contract above the planet actually means. Same
    // compacted start-anchored prefix match as Aliases; checked right after them, and
    // only fires when the text *begins* with "above <planet>" (the station name lost),
    // never on a full "<station> above <planet>" string (which starts with the station).
    // "abovecrusad" (not "…crusader") so it still matches if OCR clips the trailing "r".
    private static readonly (string Alias, string Canonical)[] ParentStationFallbacks =
    [
        ("abovehurston",   "everusharbor"),
        ("abovecrusad",    "seraphimstation"),
        ("abovemicrotech", "porttressler"),
        ("abovearccorp",   "baijinipoint"),
    ];

    private static readonly JsonSerializerOptions JsonOpts =
        new() { PropertyNameCaseInsensitive = true };

    // ── Loaded state (built once on first use, or injected by tests) ──────────

    private sealed class Indexed
    {
        public Location Loc     = null!;
        public string   Compact = "";   // name, lowercased, non-alphanumerics removed
    }

    private static readonly object _gate = new();
    private static bool _loaded;
    private static IReadOnlyList<Location> _all = [];
    private static List<Indexed> _index = [];
    // compacted name -> the location (first wins; real places are unique)
    private static Dictionary<string, Location> _byName = new();

    public static IReadOnlyList<Location> All { get { EnsureLoaded(); return _all; } }

    // ── Public API ────────────────────────────────────────────────────────────

    /// <summary>
    /// Best-effort resolution of an OCR'd location string to a known location.
    /// Returns null when nothing matches confidently (caller should keep its
    /// original text). Matching is anchored at the start of the text, so a
    /// "&lt;place&gt; above &lt;parent&gt;" string resolves to the place, not the parent.
    /// </summary>
    public static Location? ResolveName(string? raw)
    {
        EnsureLoaded();
        if (_index.Count == 0) return null;

        var text  = raw ?? "";
        var input = Compact(text);
        if (input.Length == 0) return null;

        // Aliases: hard overrides for names no normal rule resolves (see Aliases).
        // Matched first, as a start-anchored prefix of the compacted text.
        foreach (var (alias, canonical) in Aliases)
            if (input.StartsWith(alias, StringComparison.Ordinal)
                && _byName.TryGetValue(canonical, out var aliased))
                return aliased;

        // Parent-only mis-parse fallback: "above <planet>" → the planet's main station.
        foreach (var (alias, canonical) in ParentStationFallbacks)
            if (input.StartsWith(alias, StringComparison.Ordinal)
                && _byName.TryGetValue(canonical, out var station))
                return station;

        // Tier 0: the old "<place> <facility> at/above/on <parent>…" phrasing. Some
        // contracts name a Lagrange station by description ("High Course Station at
        // Hurston's L5 Lagrange point") rather than its canonical code-prefixed name
        // ("HUR-L5 High Course Station"). The descriptive "<place> <facility>" is the
        // *suffix* of the canonical name — the "HUR-L5" code is the unseen prefix the
        // contract never shows — so a suffix match resolves it. Matching the suffix
        // also means we never read the Lagrange code, which sidesteps OCR garbling it
        // ("L5" → "LS"). Tried first because the pattern is specific (a facility word
        // followed by a preposition); the canonical name itself never matches it (no
        // preposition follows its facility word), so real names still fall to Tier 1.
        var descriptive = ResolveDescriptive(text);
        if (descriptive is not null) return descriptive;

        // Tier 1: the longest known name the text *starts with*. Compacting rejoins
        // an OCR-wrapped name; anchoring at the start ignores trailing filler like
        // "above Hurston" (the parent never sits at position 0).
        Location? best = null;
        int bestLen = 0;
        foreach (var ix in _index)
            if (ix.Compact.Length > bestLen &&
                input.StartsWith(ix.Compact, StringComparison.Ordinal))
            {
                best = ix.Loc;
                bestLen = ix.Compact.Length;
            }
        if (best is not null) return best;

        // Tier 1b: a bare Lagrange-point code on its own ("ARC-L2", OCR'd "ARC L2" →
        // "arcl2"). The starmap has no bare-code row — only the point's Station and
        // Clinic ("ARC-L2 Lively Pathway Station/Clinic") — so a 5-char code is far too
        // short to clear Tier 2's coverage ratio and would otherwise stay unresolved.
        // Resolve it to the point's Station (cargo contracts deliver to stations, not
        // clinics), falling back to the shortest matching row. Fires only when the whole
        // input *is* the code, so it never changes a fuller name's resolution.
        if (LagrangeCodePattern.IsMatch(input))
        {
            Location? station = null, anyMatch = null;
            int stationLen = int.MaxValue, anyLen = int.MaxValue;
            foreach (var ix in _index)
                if (ix.Compact.StartsWith(input, StringComparison.Ordinal))
                {
                    if (ix.Compact.EndsWith("station", StringComparison.Ordinal)
                        && ix.Compact.Length < stationLen) { station = ix.Loc; stationLen = ix.Compact.Length; }
                    if (ix.Compact.Length < anyLen) { anyMatch = ix.Loc; anyLen = ix.Compact.Length; }
                }
            if (station is not null) return station;
            if (anyMatch is not null) return anyMatch;
        }

        // Tier 2: truncation — the text is a substantial prefix of a known name
        // ("everusharb" → "everusharbor"). Pick the closest-length (best-covered) name.
        if (input.Length >= 4)
        {
            int bestNameLen = int.MaxValue;
            foreach (var ix in _index)
            {
                var n = ix.Compact;
                if (n.Length > input.Length && n.Length < bestNameLen
                    && n.StartsWith(input, StringComparison.Ordinal)
                    && (double)input.Length / n.Length >= 0.5)
                {
                    best = ix.Loc;
                    bestNameLen = n.Length;
                }
            }
            if (best is not null) return best;
        }

        // Tier 3: fuzzy, still anchored at the start — handles OCR letter swaps.
        return FuzzyResolve(input);
    }

    /// <summary>
    /// The X/Y of a known location (metres from its system star, which is at the
    /// origin). Returns false when the name isn't in the starmap.
    /// </summary>
    public static bool TryGetPosition(string? name, out double x, out double y)
    {
        EnsureLoaded();
        if (!string.IsNullOrWhiteSpace(name) && _byName.TryGetValue(Compact(name), out var loc))
        {
            x = loc.X; y = loc.Y;
            return true;
        }
        x = y = 0;
        return false;
    }

    /// <summary>
    /// True when the named location has a cargo loading dock (the "Commodity Trading
    /// - Loading Dock" amenity) — a place you can dock a freighter and load/unload,
    /// as opposed to a freight-elevator-only landing zone. Unknown names are false.
    /// </summary>
    public static bool HasLoadingDock(string? name)
    {
        EnsureLoaded();
        return !string.IsNullOrWhiteSpace(name)
            && _byName.TryGetValue(Compact(name), out var loc)
            && loc.Dock;
    }

    // ── Descriptive "<place> <facility> at <parent>" phrasing ──────────────────

    // Captures the descriptive name ("High Course Station") from the old-style
    // phrasing "<place> <facility> <preposition> <parent>…". The facility word is
    // part of the canonical name's suffix, so it stays in the capture. Lazy ".+?"
    // stops at the first facility-word/preposition pair so the parent clause is left
    // out. A canonical name ("HUR-L5 High Course Station") has no preposition after
    // its facility word, so it never matches here and falls through to Tier 1.
    // A bare Lagrange-point code, compacted: a 2–4 letter system/body code, then "l",
    // then a digit, and nothing else ("arcl2", "crul1", "hurl5"). Anchored both ends so
    // only a code *on its own* matches — a fuller "ARC-L2 Lively…" never does. See the
    // Tier 1b block in ResolveName.
    private static readonly Regex LagrangeCodePattern = new(
        @"^[a-z]{2,4}l\d$",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);

    private static readonly Regex DescriptivePattern = new(
        @"^(.+?\b(?:Station|Clinic|Outpost|Depot))\s+(?:at|above|on|near|orbiting)\b",
        RegexOptions.IgnoreCase | RegexOptions.Compiled | RegexOptions.CultureInvariant);

    /// <summary>
    /// Resolves the descriptive Lagrange-station phrasing by matching the captured
    /// "&lt;place&gt; &lt;facility&gt;" against the *suffix* of a canonical name (the unseen
    /// code prefix, e.g. "HUR-L5", makes up the difference). Returns null when the
    /// text isn't that phrasing or nothing ends with it, so callers fall through to
    /// the start-anchored tiers.
    /// </summary>
    private static Location? ResolveDescriptive(string text)
    {
        var m = DescriptivePattern.Match(text);
        if (!m.Success) return null;

        var desc = Compact(m.Groups[1].Value);
        // Require a substantial descriptor so a bare "Station"/"Depot" can't
        // suffix-match a swathe of the map.
        if (desc.Length < 8) return null;

        // The canonical name must carry a code prefix *and* end with the descriptor
        // (length strictly greater rules out an exact name, which Tier 1 already
        // handles). Prefer the shortest such name — the least unseen prefix, hence the
        // tightest match.
        Location? best = null;
        int bestLen = int.MaxValue;
        foreach (var ix in _index)
            if (ix.Compact.Length > desc.Length
                && ix.Compact.Length < bestLen
                && ix.Compact.EndsWith(desc, StringComparison.Ordinal))
            {
                best = ix.Loc;
                bestLen = ix.Compact.Length;
            }
        return best;
    }

    // ── Fuzzy fallback ────────────────────────────────────────────────────────

    private static Location? FuzzyResolve(string input)
    {
        Location? best = null;
        double bestScore = 0;
        foreach (var ix in _index)
        {
            var n = ix.Compact;
            if (n.Length == 0) continue;

            // Compare the name against the equal-length leading slice of the text,
            // so matching stays anchored at the start and the trailing parent
            // (whose letters aren't at position 0) can never win.
            var head = input.Length >= n.Length ? input[..n.Length] : input;
            double score = Similarity(head, n);
            if (score > bestScore)
            {
                bestScore = score;
                best = ix.Loc;
            }
        }
        return best is not null && bestScore >= FuzzyThreshold ? best : null;
    }

    // ── Loading / indexing ────────────────────────────────────────────────────

    private static void EnsureLoaded()
    {
        if (_loaded) return;
        lock (_gate)
        {
            if (_loaded) return;
            SetData(LoadEmbedded());
        }
    }

    private static IReadOnlyList<Location> LoadEmbedded()
    {
        try
        {
            using var stream = typeof(Starmap).Assembly.GetManifestResourceStream(ResourceName);
            if (stream is null)
            {
                Logger.Warn($"Starmap: embedded resource '{ResourceName}' not found");
                return [];
            }
            var list = JsonSerializer.Deserialize<List<Location>>(stream, JsonOpts) ?? [];
            Logger.Info($"Starmap: loaded {list.Count} locations");
            return list;
        }
        catch (Exception ex)
        {
            Logger.Error(ex);
            return [];
        }
    }

    /// <summary>Replaces the location set and rebuilds the lookup indexes. Used by load + tests.</summary>
    internal static void SetData(IReadOnlyList<Location> locations)
    {
        var index = new List<Indexed>(locations.Count);
        var byName = new Dictionary<string, Location>();

        foreach (var loc in locations)
        {
            var compact = Compact(loc.Name);
            if (compact.Length == 0) continue;   // skip nameless rows
            index.Add(new Indexed { Loc = loc, Compact = compact });
            // First entry of a given name wins (real places are unique; junk dups aren't).
            byName.TryAdd(compact, loc);
        }

        // Longest names first so Tier 1's "longest prefix wins" can early-exit less,
        // and so byName prefers the canonical entry.
        index.Sort((a, b) => b.Compact.Length.CompareTo(a.Compact.Length));

        _all = locations;
        _index = index;
        _byName = byName;
        _loaded = true;
    }

    // ── Text helpers ──────────────────────────────────────────────────────────

    /// <summary>Lowercases and drops every non-alphanumeric character, so spacing
    /// and OCR wrapping quirks ("CRU-L1" / "CRU L1" / "Everus Har bor") collapse to
    /// one comparable key ("crul1", "everusharbor").</summary>
    private static string Compact(string s)
    {
        var sb = new StringBuilder(s.Length);
        foreach (var ch in s)
            if (char.IsLetterOrDigit(ch)) sb.Append(char.ToLowerInvariant(ch));
        return sb.ToString();
    }

    /// <summary>1 − (edit distance / longer length); 1.0 is identical, 0.0 is fully different.</summary>
    private static double Similarity(string a, string b)
    {
        if (a.Length == 0 && b.Length == 0) return 1;
        int max = Math.Max(a.Length, b.Length);
        if (max == 0) return 1;
        return 1.0 - (double)Levenshtein(a, b) / max;
    }

    private static int Levenshtein(string a, string b)
    {
        var prev = new int[b.Length + 1];
        var cur  = new int[b.Length + 1];
        for (int j = 0; j <= b.Length; j++) prev[j] = j;

        for (int i = 1; i <= a.Length; i++)
        {
            cur[0] = i;
            for (int j = 1; j <= b.Length; j++)
            {
                int cost = a[i - 1] == b[j - 1] ? 0 : 1;
                cur[j] = Math.Min(Math.Min(prev[j] + 1, cur[j - 1] + 1), prev[j - 1] + cost);
            }
            (prev, cur) = (cur, prev);
        }
        return prev[b.Length];
    }
}
