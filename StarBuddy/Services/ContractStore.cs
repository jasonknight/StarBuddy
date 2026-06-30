namespace StarBuddy.Services;

using System.IO;
using System.Text.Json;
using StarBuddy.Models;

/// <summary>
/// The single source of truth for every contract the app knows about.
///
/// Each contract is stored exactly once, keyed by a stable <see cref="ContractInfo.Id"/>,
/// and carries everything about it — title, faction, reward, objectives, delivery
/// locations and its HUD <see cref="ContractInfo.Color"/>. Other stores never copy
/// a contract; they reference it by Id (see <see cref="AcceptedContractStore"/>).
///
/// New scans are deduplicated here: a re-grab of a contract already held (recognised
/// by its content hash, or by a fuzzy match that tolerates OCR variance such as a
/// location truncated differently across grabs) is merged into the existing record
/// rather than added as a near-duplicate. The merge keeps the contract's stable Id
/// and colour, so references stay valid and the colour never changes.
///
/// Persisted to disk so contracts survive across runs; cleared only when the user
/// explicitly clears. Also tracks the last-seen category so it can be filled in when
/// the category header scrolls off-screen.
/// </summary>
public class ContractStore
{
    // The contracts, keyed by their stable Id (the single source of truth).
    private readonly Dictionary<Guid, ContractInfo> _byId = new();

    // Content hash → stable Id, so a re-grab with identical content is recognised
    // instantly (the fuzzy fallback handles content that drifted via OCR variance).
    private readonly Dictionary<Guid, Guid> _contentIndex = new();

    private string _lastSeenCategory = "";

    private static readonly string SavePath = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "StarBuddy", "contracts.json");

    private sealed class Snapshot
    {
        public string             LastSeenCategory { get; set; } = "";
        public List<ContractInfo> Contracts        { get; set; } = new();
    }

    public int Count => _byId.Count;

    /// <summary>Every contract known (used by the route finder).</summary>
    public IReadOnlyCollection<ContractInfo> All => _byId.Values;

    /// <summary>
    /// Stores a newly scanned contract, or merges it into the matching one already
    /// held. Returns the canonical stored contract (the single instance other code
    /// should reference) and whether it was already known.
    /// </summary>
    public (ContractInfo Contract, bool WasKnown) StoreOrUpdate(ContractInfo scanned)
    {
        // Track last-seen category for future fills
        if (!string.IsNullOrEmpty(scanned.Category))
            _lastSeenCategory = scanned.Category;

        var existing = FindExisting(scanned);

        // Fill missing category from the matched version first, then from last-seen
        if (string.IsNullOrEmpty(scanned.Category))
        {
            if (existing is not null && !string.IsNullOrEmpty(existing.Category))
                scanned.Category = existing.Category;
            else if (!string.IsNullOrEmpty(_lastSeenCategory))
                scanned.Category = _lastSeenCategory;
        }

        if (existing is not null)
        {
            // Merge into the held record, preserving its stable Id and colour so
            // every reference (and the colour shown everywhere) stays valid.
            var merged = Merge(existing, scanned);
            merged.Id            = existing.Id;
            merged.Color         = existing.Color;
            merged.DoneLocations = existing.DoneLocations;  // keep the user's stop folds
            Reindex(existing, merged);

            Logger.Info($"ContractStore: updated contract '{merged.Title}' id={merged.Id}  " +
                        $"(store has {_byId.Count} total)");
            return (merged, true);
        }

        scanned.Id    = Guid.NewGuid();
        scanned.Color = NextColor();
        _byId[scanned.Id]                 = scanned;
        _contentIndex[scanned.ContentId]  = scanned.Id;

        Logger.Info($"ContractStore: new contract '{scanned.Title}' id={scanned.Id} " +
                    $"colour={scanned.Color}  (store has {_byId.Count} total)");
        return (scanned, false);
    }

    /// <summary>
    /// Finds the contract already held that is the same as <paramref name="scanned"/>:
    /// first by exact content hash, then by a fuzzy match tolerating OCR variance.
    /// </summary>
    private ContractInfo? FindExisting(ContractInfo scanned)
    {
        if (_contentIndex.TryGetValue(scanned.ContentId, out var id) &&
            _byId.TryGetValue(id, out var byContent))
            return byContent;

        return _byId.Values.FirstOrDefault(c => IsSameContract(c, scanned));
    }

    /// <summary>Replaces a held contract with its merged form and refreshes the content index.</summary>
    private void Reindex(ContractInfo old, ContractInfo merged)
    {
        // Drop every content key that pointed at this Id (its content may have changed),
        // then re-point the merged content at the same stable Id.
        var stale = _contentIndex.Where(kv => kv.Value == old.Id).Select(kv => kv.Key).ToList();
        foreach (var k in stale) _contentIndex.Remove(k);

        _byId[merged.Id]                 = merged;
        _contentIndex[merged.ContentId]  = merged.Id;
    }

    /// <summary>
    /// Picks the colour for a brand-new contract: the first colour no held contract is
    /// currently wearing, so two distinct contracts never share one (the old modulo-N
    /// cursor collided once the store passed the palette size — and these "Senior Rank"
    /// haul contracts all share a title, so the colour is the only thing telling them
    /// apart). Past the curated palette it draws on generated, evenly-spread hues (see
    /// <see cref="ColorAt"/>). Assigned once at store time and never changed afterwards.
    /// </summary>
    private string NextColor()
    {
        var used = new HashSet<string>(
            _byId.Values.Select(c => c.Color).Where(s => !string.IsNullOrEmpty(s)));
        return FirstUnusedColor(used);
    }

    /// <summary>
    /// Ensures every held contract has a colour and no two distinct contracts share
    /// one, while disturbing as little as possible: contracts are visited oldest-first
    /// and the first holder of each colour keeps it — only a later duplicate (or a
    /// blank) is moved onto the next free colour. A no-op once colours are distinct, so
    /// it heals stores saved by the old colliding cursor without churning colours after.
    /// </summary>
    private void ResolveColorCollisions()
    {
        var used = new HashSet<string>();
        foreach (var c in _byId.Values.OrderBy(c => c.DetectedAt))
        {
            if (!string.IsNullOrEmpty(c.Color) && used.Add(c.Color))
                continue;                        // first holder of a real colour — keep it
            c.Color = FirstUnusedColor(used);    // blank or a duplicate — re-home it
            used.Add(c.Color);
        }
    }

    /// <summary>The lowest-indexed <see cref="ColorAt"/> colour not in <paramref name="used"/>.</summary>
    private static string FirstUnusedColor(IReadOnlySet<string> used)
    {
        for (int i = 0; ; i++)
        {
            var hex = ColorAt(i);
            if (!used.Contains(hex)) return hex;
        }
    }

    public bool Contains(Guid id) => _byId.ContainsKey(id);

    public ContractInfo? Get(Guid id) => _byId.TryGetValue(id, out var c) ? c : null;

    /// <summary>
    /// Re-indexes a held contract after the user edited its content in place (the edit
    /// form). The contract keeps its stable <see cref="ContractInfo.Id"/> and colour, so
    /// every reference stays valid; only its <see cref="ContractInfo.ContentId"/> may have
    /// changed (Title/Faction/objectives feed the hash), so stale content-hash keys for
    /// this Id are dropped and the current hash re-pointed. No-op for an unknown Id.
    /// Caller persists with <see cref="Save"/>.
    /// </summary>
    public void NotifyEdited(ContractInfo edited)
    {
        if (!_byId.ContainsKey(edited.Id)) return;
        Reindex(edited, edited);
        Logger.Info($"ContractStore: edited contract '{edited.Title}' id={edited.Id}");
    }

    /// <summary>Forgets every contract and the last-seen category, and removes the saved file.</summary>
    public void Clear()
    {
        _byId.Clear();
        _contentIndex.Clear();
        _lastSeenCategory = "";
        try { File.Delete(SavePath); } catch (IOException) { }
        Logger.Info("ContractStore: cleared");
    }

    /// <summary>
    /// Removes every contract whose Id is not in <paramref name="keep"/>. Used to clear
    /// the seen pool while preserving contracts still referenced elsewhere (e.g. the
    /// accepted list). The colour cursor is left untouched so the survivors keep theirs.
    /// </summary>
    public void RemoveAllExcept(IReadOnlyCollection<Guid> keep)
    {
        var keepSet = keep as ISet<Guid> ?? new HashSet<Guid>(keep);
        foreach (var id in _byId.Keys.Where(id => !keepSet.Contains(id)).ToList())
            _byId.Remove(id);

        var staleContent = _contentIndex.Where(kv => !_byId.ContainsKey(kv.Value))
                                        .Select(kv => kv.Key).ToList();
        foreach (var k in staleContent) _contentIndex.Remove(k);

        Logger.Info($"ContractStore: pruned to {_byId.Count} kept contract(s)");
    }

    /// <summary>Writes the store to disk. Called after every grab.</summary>
    public void Save()
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(SavePath)!);
            var snapshot = new Snapshot
            {
                LastSeenCategory = _lastSeenCategory,
                Contracts        = _byId.Values.ToList(),
            };
            File.WriteAllText(SavePath, JsonSerializer.Serialize(snapshot));
        }
        catch (Exception ex) { Logger.Error(ex); }
    }

    /// <summary>Reloads the store from disk (no-op if nothing was saved).</summary>
    public void Load()
    {
        try
        {
            if (!File.Exists(SavePath)) return;
            var snapshot = JsonSerializer.Deserialize<Snapshot>(File.ReadAllText(SavePath));
            if (snapshot is null) return;

            _lastSeenCategory = snapshot.LastSeenCategory ?? "";
            _byId.Clear();
            _contentIndex.Clear();

            foreach (var contract in snapshot.Contracts)
            {
                // Heal records saved before Id existed (or a stray duplicate Id).
                if (contract.Id == Guid.Empty || _byId.ContainsKey(contract.Id))
                    contract.Id = Guid.NewGuid();

                _byId[contract.Id]                = contract;
                _contentIndex[contract.ContentId] = contract.Id;
            }

            // Fill any blank colours and break up colour collisions left by the old
            // modulo cursor, so distinct same-title contracts read as distinct.
            ResolveColorCollisions();

            Logger.Info($"ContractStore: loaded {_byId.Count} contract(s) from disk");
        }
        catch (Exception ex) { Logger.Error(ex); }
    }

    // ── DEDUPLICATION / MERGE ─────────────────────────────────────────────
    // Beyond the exact content hash, two captures are the "same contract" when
    // faction (and title, if both were read) match and their objectives pair up
    // one-to-one with the same action + commodity, compatible quantity, and
    // prefix-compatible locations. Requiring compatible locations and amounts is what
    // distinguishes a re-grab of one contract (a location OCR'd/truncated differently)
    // from two genuinely different contracts that share commodities but go to different
    // places or carry different quantities.

    private static bool IsSameContract(ContractInfo a, ContractInfo b)
    {
        if (!NormEq(a.Faction, b.Faction)) return false;

        if (!string.IsNullOrWhiteSpace(a.Title)
            && !string.IsNullOrWhiteSpace(b.Title)
            && !NormEq(a.Title, b.Title)) return false;

        if (a.Objectives.Count != b.Objectives.Count) return false;

        // Pair each objective in A with a distinct compatible objective in B.
        var remaining = new List<ObjectiveInfo>(b.Objectives);
        foreach (var oa in a.Objectives)
        {
            int idx = remaining.FindIndex(ob => ObjectivesMatch(oa, ob));
            if (idx < 0) return false;
            remaining.RemoveAt(idx);
        }
        return true;
    }

    private static bool ObjectivesMatch(ObjectiveInfo a, ObjectiveInfo b) =>
        a.Action == b.Action
        && NormEq(a.Commodity, b.Commodity)
        && AmountsCompatible(a.TotalAmount, b.TotalAmount)
        && LocationsCompatible(a.Location, b.Location);

    // Two objective quantities are "compatible" unless both were read and disagree.
    // An unread total (0) never rejects a match — so a re-grab that missed a quantity
    // still merges (the same forgiving stance LocationsCompatible takes on a blank
    // location) — but two contracts whose totals were both read and differ are kept
    // apart, since same-commodity, same-location hauls of different sizes are distinct.
    private static bool AmountsCompatible(int a, int b) =>
        a == 0 || b == 0 || a == b;

    private static bool LocationsCompatible(string a, string b)
    {
        // Compare on an alphanumeric-only, lower-cased form (the same normalisation
        // Starmap.ResolveName uses) so a name that resolved on one grab but not the
        // other still matches — e.g. "CRU L4" vs "CRU-L4 Shallow Fields Station"
        // (space/hyphen + truncation), which a raw prefix check would reject.
        a = NormLoc(a);
        b = NormLoc(b);
        if (a.Length == 0 || b.Length == 0) return true;
        return a.StartsWith(b, StringComparison.Ordinal)
            || b.StartsWith(a, StringComparison.Ordinal);
    }

    private static string NormLoc(string s) =>
        new string((s ?? "").Where(char.IsLetterOrDigit)
                            .Select(char.ToLowerInvariant).ToArray());

    /// <summary>
    /// Combines a re-grabbed contract into the one already held: keeps the most
    /// complete (longest) location/commodity text and the newest progress/expiry.
    /// </summary>
    private static ContractInfo Merge(ContractInfo existing, ContractInfo incoming)
    {
        var merged = new ContractInfo
        {
            Title      = Longer(existing.Title, incoming.Title),
            Category   = Prefer(incoming.Category, existing.Category),
            Faction    = Prefer(incoming.Faction, existing.Faction),
            Reward     = Prefer(incoming.Reward, existing.Reward),
            ExpiresIn  = Prefer(incoming.ExpiresIn, existing.ExpiresIn),
            DetectedAt = DateTime.Now,
        };

        var remaining = new List<ObjectiveInfo>(existing.Objectives);
        foreach (var inc in incoming.Objectives)
        {
            int idx = remaining.FindIndex(ex => ObjectivesMatch(ex, inc));
            ObjectiveInfo? ex = idx >= 0 ? remaining[idx] : null;
            if (idx >= 0) remaining.RemoveAt(idx);

            merged.Objectives.Add(new ObjectiveInfo
            {
                Action    = inc.Action,
                Commodity = Longer(inc.Commodity, ex?.Commodity ?? ""),
                Unit      = Prefer(inc.Unit, ex?.Unit ?? ""),
                Location  = Longer(inc.Location, ex?.Location ?? ""),
                Progress  = Prefer(inc.Progress, ex?.Progress ?? ""),
            });
        }

        // Carry over any existing objectives that weren't matched (shouldn't normally
        // happen since counts are equal, but keep data rather than drop).
        merged.Objectives.AddRange(remaining);
        return merged;
    }

    private static bool NormEq(string a, string b) =>
        string.Equals((a ?? "").Trim(), (b ?? "").Trim(), StringComparison.OrdinalIgnoreCase);

    /// <summary>Returns the first value unless it's blank, in which case the fallback.</summary>
    private static string Prefer(string preferred, string fallback) =>
        string.IsNullOrWhiteSpace(preferred) ? fallback : preferred;

    /// <summary>Returns the longer of two strings (more complete OCR text).</summary>
    private static string Longer(string a, string b) =>
        (a ?? "").Length >= (b ?? "").Length ? (a ?? "") : (b ?? "");

    // ── COLOUR PALETTE ────────────────────────────────────────────────────
    // Vivid, mutually distinct colours for contract colour-coding (on the dark HUD).
    // Public so the route chain / accepted list / cargo boxes share the same set;
    // a contract's actual colour is assigned once (see NextColor) and stored on it.
    public static readonly string[] ContractPalette =
    {
        "#FFFF5C5C", // red
        "#FFFFA63D", // orange
        "#FFFFE03D", // yellow
        "#FF9CFF3D", // lime
        "#FF3DFF7A", // green
        "#FF3DFFD6", // teal
        "#FF3DC8FF", // sky
        "#FF6E8CFF", // blue
        "#FFB46EFF", // purple
        "#FFFF6EE0", // magenta
        "#FFFF6EA0", // pink
        "#FFC8FF5C", // chartreuse
    };

    /// <summary>
    /// The colour at logical index <paramref name="index"/>: the curated
    /// <see cref="ContractPalette"/> for the first dozen, then generated, evenly-spread
    /// vivid hues beyond it (hue stepped by the golden angle, with the value alternating
    /// for extra tonal separation). This keeps the recognisable curated colours for the
    /// common case while still handing every contract a distinct colour when many
    /// same-title contracts are held — far past the palette's size.
    /// </summary>
    private static string ColorAt(int index)
    {
        if (index < ContractPalette.Length) return ContractPalette[index];

        int i      = index - ContractPalette.Length;
        // Golden-angle spread, offset off 0° so the first generated hues don't echo the
        // curated reds/oranges; value alternates for extra tonal separation.
        double hue = (40 + i * 137.508) % 360.0;
        double val = i % 2 == 0 ? 1.00 : 0.80;
        return HsvToArgbHex(hue, 0.60, val);
    }

    /// <summary>Converts an HSV colour to an opaque "#FFRRGGBB" string.</summary>
    private static string HsvToArgbHex(double h, double s, double v)
    {
        h = ((h % 360) + 360) % 360;
        double c = v * s;
        double x = c * (1 - Math.Abs((h / 60.0) % 2 - 1));
        double m = v - c;
        (double r, double g, double b) = (int)(h / 60) switch
        {
            0 => (c, x, 0.0),
            1 => (x, c, 0.0),
            2 => (0.0, c, x),
            3 => (0.0, x, c),
            4 => (x, 0.0, c),
            _ => (c, 0.0, x),
        };
        byte R = (byte)Math.Round((r + m) * 255);
        byte G = (byte)Math.Round((g + m) * 255);
        byte B = (byte)Math.Round((b + m) * 255);
        return $"#FF{R:X2}{G:X2}{B:X2}";
    }
}
