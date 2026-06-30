namespace StarBuddy.Services;

using System.IO;
using System.Text.Json;
using StarBuddy.Models;

/// <summary>
/// Tracks which contracts the player has accepted. It does NOT hold its own copies
/// of contracts — the <see cref="ContractStore"/> is the single source of truth.
/// This store keeps only the set of accepted contract <see cref="ContractInfo.Id"/>s
/// and resolves them against the store on demand, so a contract's title, reward,
/// objectives, delivery locations and colour are always read from the one canonical
/// record. Provides a grouped-by-location view for the permanent HUD display.
///
/// Persisted (just the Id set) so the accepted list survives across runs; cleared
/// only when the user explicitly clears.
/// </summary>
public class AcceptedContractStore
{
    private readonly ContractStore _store;
    private readonly HashSet<Guid> _acceptedIds = new();

    public AcceptedContractStore(ContractStore store) => _store = store;

    private static readonly string SavePath = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "StarBuddy", "accepted.json");

    public int Count => Accepted().Count();

    /// <summary>The Ids of accepted contracts (used to keep them when the seen pool is cleared).</summary>
    public IReadOnlyCollection<Guid> AcceptedIds => _acceptedIds;

    /// <summary>
    /// Marks a contract (already stored in the <see cref="ContractStore"/>) as
    /// accepted by referencing its stable Id. The caller stores/merges the scanned
    /// contract first, so this never duplicates anything — it just links to it.
    /// </summary>
    public void Accept(ContractInfo contract)
    {
        if (contract.Id == Guid.Empty)
        {
            Logger.Warn($"AcceptedContractStore: refusing to accept unstored contract '{contract.Title}'");
            return;
        }

        if (_acceptedIds.Add(contract.Id))
            Logger.Info($"AcceptedContractStore: accepted '{contract.Title}' id={contract.Id} (total {_acceptedIds.Count})");
    }

    /// <summary>Resolves the accepted Ids to live contracts, dropping any no longer in the store.</summary>
    private IEnumerable<ContractInfo> Accepted()
    {
        foreach (var id in _acceptedIds)
            if (_store.Get(id) is { } c)
                yield return c;
    }

    public void Clear()
    {
        _acceptedIds.Clear();
        try { File.Delete(SavePath); } catch (IOException) { }
        Logger.Info("AcceptedContractStore: cleared");
    }

    /// <summary>Writes the accepted Id set to disk. Called after every accepted-contract grab.</summary>
    public void Save()
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(SavePath)!);
            File.WriteAllText(SavePath, JsonSerializer.Serialize(_acceptedIds.ToList()));
        }
        catch (Exception ex) { Logger.Error(ex); }
    }

    /// <summary>
    /// Reloads the accepted set from disk. Requires the <see cref="ContractStore"/>
    /// to be loaded first. Migrates the legacy format (a list of full ContractInfo
    /// copies) by folding each into the store — linking to the matching seen contract
    /// when there is one — and keeping its Id.
    /// </summary>
    public void Load()
    {
        try
        {
            if (!File.Exists(SavePath)) return;
            var json = File.ReadAllText(SavePath);

            _acceptedIds.Clear();

            // Current format: a flat list of accepted contract Ids.
            if (TryLoadIds(json)) { /* loaded */ }
            else MigrateLegacy(json);

            Logger.Info($"AcceptedContractStore: loaded {_acceptedIds.Count} accepted reference(s) from disk");
        }
        catch (Exception ex) { Logger.Error(ex); }
    }

    private bool TryLoadIds(string json)
    {
        try
        {
            var ids = JsonSerializer.Deserialize<List<Guid>>(json);
            if (ids is null) return false;
            foreach (var id in ids) _acceptedIds.Add(id);
            return true;
        }
        catch (JsonException) { return false; }
    }

    private void MigrateLegacy(string json)
    {
        var contracts = JsonSerializer.Deserialize<List<ContractInfo>>(json);
        if (contracts is null) return;

        foreach (var legacy in contracts)
        {
            // Clear any stale Id so the store dedups by content and assigns a fresh one.
            legacy.Id = Guid.Empty;
            var (stored, _) = _store.StoreOrUpdate(legacy);
            _acceptedIds.Add(stored.Id);
        }
        _store.Save();
        Save();
        Logger.Info($"AcceptedContractStore: migrated {contracts.Count} legacy accepted contract(s)");
    }

    /// <summary>
    /// Returns all accepted objectives grouped by location.
    /// Optionally filtered by a search string that matches location or commodity.
    /// When <paramref name="chainOrder"/> is supplied (the canonical stop names of
    /// the pinned route chain, in visit order), groups are ordered to follow that
    /// sequence — stops on the chain first, in chain order, then everything else
    /// alphabetically. Otherwise groups are ordered alphabetically by location.
    /// Contracts whose Id is in <paramref name="completedIds"/> (marked "Done" on the
    /// route chain) are omitted entirely, so the panel empties as work is finished.
    /// A group is flagged <see cref="LocationGroup.Done"/> (folded to just the location
    /// and its Done toggle) when every contract contributing objectives there has the
    /// stop's canonical name in its <see cref="ContractInfo.DoneLocations"/>. A group is
    /// flagged <see cref="LocationGroup.Collapsed"/> when its canonical name is in
    /// <paramref name="collapsedStops"/> — the UI-only chevron rollup.
    ///
    /// When <paramref name="collectedIds"/> is supplied (a route chain is pinned), each
    /// contract is shown one leg at a time: a contract <em>not</em> in the set lists only
    /// its pickup (Collect) objectives — what still needs fetching — while one that <em>is</em>
    /// (marked "C" / collected on the chain) hides those and lists its delivery (Deliver)
    /// objectives instead. Null disables the filter (every objective shows, the prior
    /// behaviour) — used when no chain is pinned.
    /// </summary>
    public List<LocationGroup> GetGrouped(
        string? filter = null,
        IReadOnlyList<string>? chainOrder = null,
        IReadOnlySet<Guid>? completedIds = null,
        IReadOnlySet<string>? collapsedStops = null,
        IReadOnlySet<Guid>? collectedIds = null)
    {
        // Stable per-contract order so one contract's commodity lines stay grouped
        // together (and keep a consistent slot); the colour itself lives on the contract.
        var order = OrderMap();

        // Flatten to (contract, objective) pairs, keeping which contract each
        // objective belongs to. Contracts marked "Done" on the chain drop out here.
        // We deliberately do NOT merge commodities across contracts — each contract's
        // amounts stay separate and keep its colour.
        var rows = Accepted()
            .Where(c => completedIds is null || !completedIds.Contains(c.Id))
            .SelectMany(c => c.Objectives.Select(o => (Contract: c, Obj: o)))
            .ToList();

        // Collection-phase filter (only when a route chain is pinned, i.e. collectedIds
        // is non-null): show each contract one leg at a time. Until it's marked collected
        // ("C") only its pickup objectives list — where there's still cargo to fetch —
        // after which those drop out and its delivery objectives take their place. This
        // keeps the panel light as you collect, then deliver, rather than printing both
        // legs of every contract at once.
        if (collectedIds is not null)
        {
            rows = rows
                .Where(r => collectedIds.Contains(r.Contract.Id)
                    ? r.Obj.Action == ObjectiveAction.Deliver
                    : r.Obj.Action == ObjectiveAction.Collect)
                .ToList();
        }

        // Apply filter if provided
        if (!string.IsNullOrWhiteSpace(filter))
        {
            rows = rows
                .Where(r => r.Obj.Location.Contains(filter, StringComparison.OrdinalIgnoreCase)
                         || r.Obj.Commodity.Contains(filter, StringComparison.OrdinalIgnoreCase))
                .ToList();
        }

        // Normalize locations: OCR text wrapping can truncate the same location
        // at different points across grabs (e.g. "Sakura Sun Goldenrod Workcenter",
        // "...Workcenter on micro", "...Workcenter on microTech").
        // Map each truncated form to the longest version seen.
        var locationMap = BuildLocationMap(rows.Select(r => r.Obj).ToList());

        var groups = rows
            .GroupBy(r => locationMap.GetValueOrDefault(r.Obj.Location, r.Obj.Location),
                     StringComparer.OrdinalIgnoreCase)
            .Select(g => new LocationGroup
            {
                Location    = g.Key,
                // Folded only when every contract with objectives at this stop has
                // marked it done (matched on the canonical stop name, like the toggle).
                Done = g.Select(r => r.Contract).Distinct()
                        .All(c => c.DoneLocations.Contains(Starmap.ResolveName(g.Key)?.Name ?? g.Key)),
                // Rolled up with the chevron — a UI-only collapse, keyed on the same
                // canonical stop name as the done fold.
                Collapsed = collapsedStops?.Contains(Starmap.ResolveName(g.Key)?.Name ?? g.Key) ?? false,
                // Keep one line per (contract, action, commodity) at this location.
                // Grouping by contract still collapses a single contract's repeated
                // "Collect Aluminum from Port Tressler" pickup objectives (one per
                // delivery leg) into a single line, but two different contracts
                // hauling the same commodity here stay as two separate, individually
                // coloured lines rather than being summed together.
                Commodities = g
                    .Select(r =>
                    {
                        var (done, total) = ParseProgress(r.Obj.Progress);
                        return (ord: order[r.Contract.Id], r.Contract.Color, r.Obj.Action,
                                r.Obj.Commodity, done, total);
                    })
                    .GroupBy(x => (x.ord, x.Action, x.Commodity))
                    .Select(cg => new CommodityLine
                    {
                        Done          = cg.Sum(x => x.done),
                        Total         = cg.Sum(x => x.total),
                        Commodity     = cg.Key.Commodity,
                        Action        = cg.Key.Action.ToString(),
                        Color         = cg.First().Color,
                        ContractOrder = cg.Key.ord,
                    })
                    // Keep each contract's lines together (by colour), collect
                    // before deliver, then commodity name.
                    .OrderBy(c => c.ContractOrder)
                    .ThenBy(c => c.ActionCode)
                    .ThenBy(c => c.Commodity, StringComparer.OrdinalIgnoreCase)
                    .ToList(),
            })
            .ToList();

        return OrderGroups(groups, chainOrder);
    }

    /// <summary>
    /// Toggles the "Done" fold for a stop (its canonical name) across every accepted
    /// contract that has objectives there: if all already have it, removes it from all
    /// (un-fold); otherwise adds it to all (fold). Returns true if any contract changed,
    /// so the caller knows to persist the contract store. Display-only — objectives are
    /// untouched.
    /// </summary>
    public bool ToggleStopDone(string canonicalLocation)
    {
        var contracts = Accepted()
            .Where(c => c.Objectives.Any(o =>
                string.Equals(Starmap.ResolveName(o.Location)?.Name ?? o.Location,
                              canonicalLocation, StringComparison.OrdinalIgnoreCase)))
            .ToList();

        if (contracts.Count == 0) return false;

        bool allDone = contracts.All(c => c.DoneLocations.Contains(canonicalLocation));
        foreach (var c in contracts)
            if (allDone) c.DoneLocations.Remove(canonicalLocation);
            else         c.DoneLocations.Add(canonicalLocation);

        Logger.Info($"AcceptedContractStore: stop '{canonicalLocation}' " +
                    $"{(allDone ? "un-folded" : "folded Done")} on {contracts.Count} contract(s)");
        return true;
    }

    /// <summary>
    /// Returns one cargo box per (contract, commodity) — summing the SCU across all
    /// of that commodity's deliveries, regardless of destination. The planner cares
    /// only about what you're carrying for which contract, not where it drops, so
    /// location is intentionally not part of the box identity. Each box carries its
    /// owning contract's colour and a stable Key. Pure pickups are excluded: only
    /// deliveries become cargo you haul.
    /// </summary>
    public List<CargoBox> GetDeliveryBoxes()
    {
        return Accepted()
            .SelectMany(c => c.DeliverObjectives.Select(o => (Contract: c, Obj: o)))
            .GroupBy(x => (x.Contract.Id, x.Obj.Commodity))
            .Select(g =>
            {
                var first = g.First();
                return new CargoBox
                {
                    Key            = $"{g.Key.Id}|{g.Key.Commodity}",
                    Commodity      = g.Key.Commodity,
                    ContractTitle  = first.Contract.Title,
                    ContractReward = first.Contract.Reward,
                    Scu            = g.Sum(x => ParseProgress(x.Obj.Progress).Total),
                    Color          = first.Contract.Color,
                };
            })
            .OrderBy(b => b.ContractTitle, StringComparer.OrdinalIgnoreCase)
            .ThenBy(b => b.Commodity,      StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    /// <summary>
    /// Assigns each accepted contract a stable order index, used to keep a contract's
    /// commodity lines grouped together. Ordered by title/faction (then Id) so a given
    /// contract keeps its slot across refreshes. The colour itself is the contract's
    /// own <see cref="ContractInfo.Color"/>.
    /// </summary>
    private Dictionary<Guid, int> OrderMap()
    {
        var ordered = Accepted()
            .OrderBy(c => c.Title,   StringComparer.OrdinalIgnoreCase)
            .ThenBy(c => c.Faction, StringComparer.OrdinalIgnoreCase)
            .ThenBy(c => c.Id)
            .ToList();

        var map = new Dictionary<Guid, int>();
        for (int i = 0; i < ordered.Count; i++)
            map[ordered[i].Id] = i;
        return map;
    }

    /// <summary>
    /// Orders location groups. With no chain, plain alphabetical. With a chain,
    /// groups whose location resolves to a stop on the chain come first in the
    /// chain's visit order; any remaining (off-chain) groups follow alphabetically.
    /// Each group's location is resolved through the starmap so the OCR'd accepted
    /// location ("Port Tressler above microTech") matches the chain's canonical
    /// stop name ("Port Tressler").
    /// </summary>
    private static List<LocationGroup> OrderGroups(
        List<LocationGroup> groups, IReadOnlyList<string>? chainOrder)
    {
        if (chainOrder is not { Count: > 0 })
            return groups.OrderBy(g => g.Location, StringComparer.OrdinalIgnoreCase).ToList();

        var rank = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        for (int i = 0; i < chainOrder.Count; i++)
            rank.TryAdd(chainOrder[i], i);

        int RankOf(LocationGroup g)
        {
            var canonical = Starmap.ResolveName(g.Location)?.Name ?? g.Location;
            return rank.TryGetValue(canonical, out int r) ? r : int.MaxValue;
        }

        return groups
            .OrderBy(RankOf)
            .ThenBy(g => g.Location, StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    /// <summary>
    /// Builds a mapping from each location string to its longest known form.
    /// If "A" is a prefix of "B", both map to "B" (or the longest in the chain).
    /// </summary>
    private static Dictionary<string, string> BuildLocationMap(List<ObjectiveInfo> objectives)
    {
        var locations = objectives
            .Select(o => o.Location)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .OrderByDescending(l => l.Length)
            .ToList();

        var map = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

        foreach (var loc in locations)
        {
            if (map.ContainsKey(loc)) continue;

            // This is a candidate canonical (longest first).
            // Find all shorter locations that are a prefix of this one.
            foreach (var other in locations)
            {
                if (map.ContainsKey(other)) continue;
                if (loc.StartsWith(other, StringComparison.OrdinalIgnoreCase))
                    map[other] = loc;
            }

            // Also map itself
            map.TryAdd(loc, loc);
        }

        return map;
    }

    /// <summary>Grand total SCU across all accepted objectives.</summary>
    public int TotalScu => Accepted()
        .SelectMany(c => c.Objectives)
        .Sum(o => ParseProgress(o.Progress).Total);

    /// <summary>Total SCU already delivered/collected across all accepted objectives.</summary>
    public int DoneScu => Accepted()
        .SelectMany(c => c.Objectives)
        .Sum(o => ParseProgress(o.Progress).Done);

    /// <summary>Sum of all accepted contract rewards (total aUEC if all completed).</summary>
    public long TotalReward => Accepted().Sum(c => ParseReward(c.Reward));

    /// <summary>Parses a reward string like "99,500" into 99500.</summary>
    private static long ParseReward(string reward)
    {
        var digits = new string((reward ?? "").Where(char.IsDigit).ToArray());
        return long.TryParse(digits, out long val) ? val : 0;
    }

    /// <summary>Parses "10/200" into (done: 10, total: 200).</summary>
    private static (int Done, int Total) ParseProgress(string progress)
    {
        var parts = progress.Split('/');
        if (parts.Length == 2
            && int.TryParse(parts[0], out int done)
            && int.TryParse(parts[1], out int total))
            return (done, total);
        return (0, 0);
    }
}
