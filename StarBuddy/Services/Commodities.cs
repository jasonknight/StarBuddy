namespace StarBuddy.Services;

using System.Reflection;
using System.Text;
using System.Text.Json;

/// <summary>
/// The canonical Star Citizen cargo-commodity name list, generated from the
/// scunpacked item dump by <c>tools/build_commodities.py</c> and embedded as
/// <c>StarBuddy.Resources.commodities.json</c> (so releases ship no loose files).
///
/// The one job callers care about is <see cref="Resolve"/>: turn an OCR'd commodity
/// string — "Ouartz", where the OCR misread the leading Q as an O — into the real
/// commodity it names ("Quartz"). This matters because a commodity that reads two
/// different ways across grabs both splits a contract's objective set and makes the
/// store treat a re-grab as a new contract (see <see cref="ContractStore"/>), so
/// canonicalising at parse time keeps every grab of one contract identical.
///
/// Matching mirrors <see cref="Starmap.ResolveName"/> but is whole-string (a commodity
/// is the name, not a "&lt;place&gt; above &lt;parent&gt;" phrase): compact to lowercase
/// alphanumerics, take an exact match, else the closest fuzzy (Levenshtein) match above
/// <see cref="FuzzyThreshold"/>. Returns the cleaned original when nothing is confident,
/// so an unknown commodity passes through unchanged rather than snapping to a wrong name.
/// </summary>
public static class Commodities
{
    private const string ResourceName = "StarBuddy.Resources.commodities.json";

    // Below this normalized-Levenshtein similarity we treat a fuzzy guess as "no
    // match" and keep the original text rather than risk a wrong commodity. Looser
    // than Starmap's 0.84 because commodity names are short, so a single OCR slip
    // costs proportionally more: "Ouartz" vs "Quartz" is one edit in six letters =
    // 0.833, which a stricter bar would reject. The only distinct commodities that
    // sit within this band differ just by a size digit or "(Raw)" suffix (or are
    // letter-swap pairs like Laranite/Taranite), and a correctly-read name always
    // takes the exact-match path first, so the looser bar only ever helps misreads.
    private const double FuzzyThreshold = 0.80;

    private sealed class Indexed
    {
        public string Name    = "";   // canonical display name, e.g. "Quartz"
        public string Compact = "";   // name, lowercased, non-alphanumerics removed
    }

    private static readonly object _gate = new();
    private static bool _loaded;
    private static List<Indexed> _index = [];
    // compacted name -> canonical name (first wins; real commodities are unique)
    private static Dictionary<string, string> _byCompact = new();

    // ── Public API ────────────────────────────────────────────────────────────

    /// <summary>
    /// Best-effort canonicalisation of an OCR'd commodity string to a known commodity
    /// name. Returns the input trimmed (never null/empty-changed) when nothing matches
    /// confidently, so an unrecognised commodity is preserved as-is.
    /// </summary>
    public static string Resolve(string? raw)
    {
        var text = (raw ?? "").Trim();
        EnsureLoaded();
        if (_index.Count == 0) return text;

        var input = Compact(text);
        if (input.Length == 0) return text;

        // Exact match on the compacted form (handles spacing/case/OCR punctuation).
        if (_byCompact.TryGetValue(input, out var exact)) return exact;

        // Fuzzy — closest whole-string match, to repair OCR letter swaps.
        string? best = null;
        double bestScore = 0;
        foreach (var ix in _index)
        {
            double score = Similarity(input, ix.Compact);
            if (score > bestScore)
            {
                bestScore = score;
                best = ix.Name;
            }
        }
        return best is not null && bestScore >= FuzzyThreshold ? best : text;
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

    private static IReadOnlyList<string> LoadEmbedded()
    {
        try
        {
            using var stream = typeof(Commodities).Assembly.GetManifestResourceStream(ResourceName);
            if (stream is null)
            {
                Logger.Warn($"Commodities: embedded resource '{ResourceName}' not found");
                return [];
            }
            var list = JsonSerializer.Deserialize<List<string>>(stream) ?? [];
            Logger.Info($"Commodities: loaded {list.Count} names");
            return list;
        }
        catch (Exception ex)
        {
            Logger.Error(ex);
            return [];
        }
    }

    /// <summary>Replaces the commodity set and rebuilds the lookup indexes. Used by load + tests.</summary>
    internal static void SetData(IReadOnlyList<string> names)
    {
        var index = new List<Indexed>(names.Count);
        var byCompact = new Dictionary<string, string>();

        foreach (var name in names)
        {
            var compact = Compact(name);
            if (compact.Length == 0) continue;   // skip nameless rows
            index.Add(new Indexed { Name = name, Compact = compact });
            byCompact.TryAdd(compact, name);
        }

        _index = index;
        _byCompact = byCompact;
        _loaded = true;
    }

    // ── Text helpers ──────────────────────────────────────────────────────────

    /// <summary>Lowercases and drops every non-alphanumeric character, so spacing and
    /// OCR punctuation quirks collapse to one comparable key.</summary>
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
