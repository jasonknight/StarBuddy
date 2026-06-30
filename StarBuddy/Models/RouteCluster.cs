namespace StarBuddy.Models;

/// <summary>
/// What kind of route a <see cref="RouteCluster"/> is:
///   • <see cref="Cluster"/>     — a single SCU-capped, single-origin bundle of two
///     or more contracts (the first pass): one Collect stop, then Deliver/Both stops.
///   • <see cref="Super"/>        — exactly two clusters chained end-to-start, so the
///     joining stop becomes a deliver-and-pickup ("Both"). You offload one segment's
///     cargo there before loading the next, so each segment stays within the cargo cap
///     even though the whole trip exceeds it.
///   • <see cref="PerfectLoop"/> — a super cluster that returns to where it began.
/// </summary>
public enum RouteKind { Cluster, Super, PerfectLoop }

/// <summary>
/// A cluster of locations that are tightly interconnected by contracts.
///
/// Think of every location as a node and every contract (which links its pickup
/// and delivery locations) as an edge. A cluster is a dense bundle of nodes —
/// a set of nearby stops you can loop through, knocking out lots of contracts
/// with little wasted travel. The denser the bundle, the better the circuit.
/// </summary>
public class RouteCluster
{
    /// <summary>1-based rank (#1 is the densest bundle found).</summary>
    public int Rank { get; set; }

    /// <summary>Whether this is a plain cluster, a chained super cluster, or a perfect loop.</summary>
    public RouteKind Kind { get; set; } = RouteKind.Cluster;

    /// <summary>True when this chain was produced by <see cref="StarBuddy.Services.ServiceRunPlanner"/>
    /// — a capacity-aware run that services a fixed set of accepted contracts and may visit a
    /// location more than once (split pickups). Drives the "SERVICE RUN" badge and lets the pinned
    /// chain re-plan through the right planner. Serialized so a pinned service run survives a restart.</summary>
    public bool IsServiceRun { get; set; }

    /// <summary>Average edges-per-node — the bundle's connectivity.</summary>
    public double Density { get; set; }

    /// <summary>Total cargo this route hauls (sum of its legs' SCU).</summary>
    public int TotalScu { get; set; }

    /// <summary>Peak simultaneous cargo aboard along the planned visit order — the most
    /// SCU held at any one moment, which is what the ship must physically carry (unlike
    /// <see cref="TotalScu"/>, which sums every leg even though cargo is dropped en route).
    /// <see cref="int.MaxValue"/> marks a remainder that couldn't be sanely ordered.</summary>
    public int PeakScu { get; set; }

    /// <summary>Ship cargo capacity (SCU) this chain was planned against, or 0 when no
    /// capacity check applies. Set when the pinned chain is re-planned in place after a
    /// contract is removed; only then is <see cref="OverCapacity"/> meaningful.</summary>
    public int MaxScu { get; set; }

    /// <summary>True when the planned route's peak load exceeds the ship capacity it was
    /// planned against — it can't be flown as one trip. An in-place re-plan does not drop
    /// contracts to fix this; it surfaces it (the cargo figure shows red) for the user to
    /// decide. False whenever no capacity was recorded (<see cref="MaxScu"/> is 0).</summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public bool OverCapacity => MaxScu > 0 && PeakScu > MaxScu;

    /// <summary>The stops in this bundle, with 2D layout positions.</summary>
    public List<RouteNode> Layout { get; set; } = new();

    /// <summary>The contract links between stops in this bundle (graph edges).</summary>
    public List<RouteEdge> Edges { get; set; } = new();

    /// <summary>Contracts fully contained in this bundle, by name + reward.</summary>
    public List<RouteContract> Contracts { get; set; } = new();

    /// <summary><see cref="Contracts"/> grouped by pickup location, ordered to follow
    /// the chain's visit order (<see cref="Layout"/>); unknown-location contracts fall
    /// to the end. Each group is a location header with its contracts listed beneath,
    /// so multiple contracts sharing a stop sit under one heading on the route chain.</summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public List<RouteContractGroup> ContractsByLocation
    {
        get
        {
            var order = new Dictionary<string, int>();
            for (int i = 0; i < Layout.Count; i++)
                order.TryAdd(Layout[i].Name, i);

            return Contracts
                .GroupBy(c => c.Pickup ?? "")
                .Select(g => new RouteContractGroup { Location = g.Key, Contracts = g.ToList() })
                .OrderBy(g => order.TryGetValue(g.Location, out var i) ? i : int.MaxValue)
                .ToList();
        }
    }

    public int  NodeCount     => Layout.Count;
    // Removed-from-route contracts stay listed (struck through) but are out of the route,
    // so the count / reward / cargo tallies ignore them (no-op for a freshly-built route,
    // where nothing is removed).
    public int  ContractCount => Contracts.Count(c => !c.IsRemoved);
    public long TotalReward    => Contracts.Where(c => !c.IsRemoved).Sum(c => c.RewardValue);

    /// <summary>
    /// Mean cargo aboard per metre flown along the planned visit order — a "keep the hold
    /// full" efficiency score. For each leg (consecutive stops in <see cref="Layout"/>) the
    /// load carried is the departing stop's <see cref="RouteNode.LoadAfter"/>; this is the
    /// distance-weighted average of those loads, Σ(LoadAfter·legDist) / Σ(legDist). High when
    /// the route stays full across its long hauls, low when it flies far light. Absolute SCU
    /// (ship-independent — a load <em>factor</em> would just divide every route by the same
    /// capacity, which doesn't change their order), so it ranks routes purely by how well they
    /// use the distance flown. 0 when no leg has known endpoint positions. Derived from the
    /// layout, so not serialised.
    /// </summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public double CargoEfficiency
    {
        get
        {
            double num = 0, den = 0;
            for (int i = 0; i + 1 < Layout.Count; i++)
            {
                if (!StarBuddy.Services.Starmap.TryGetPosition(Layout[i].Name,     out var ax, out var ay) ||
                    !StarBuddy.Services.Starmap.TryGetPosition(Layout[i + 1].Name, out var bx, out var by))
                    continue;
                double dx = ax - bx, dy = ay - by;
                double dist = System.Math.Sqrt(dx * dx + dy * dy);
                num += Layout[i].LoadAfter * dist;
                den += dist;
            }
            return den > 0 ? num / den : 0;
        }
    }

    /// <summary>
    /// Total distance flown along the planned visit order — the sum of straight-line
    /// distances between consecutive stops in <see cref="Layout"/> (same per-system metre
    /// positions <see cref="CargoEfficiency"/> uses). Legs whose endpoints have no known
    /// position are skipped. 0 for a single-stop layout. Derived from the layout, so not
    /// serialised. Drives the Stored-Contracts view's distance sort.
    /// </summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public double TotalDistance
    {
        get
        {
            double total = 0;
            for (int i = 0; i + 1 < Layout.Count; i++)
            {
                if (!StarBuddy.Services.Starmap.TryGetPosition(Layout[i].Name,     out var ax, out var ay) ||
                    !StarBuddy.Services.Starmap.TryGetPosition(Layout[i + 1].Name, out var bx, out var by))
                    continue;
                double dx = ax - bx, dy = ay - by;
                total += System.Math.Sqrt(dx * dx + dy * dy);
            }
            return total;
        }
    }

    public string RankLabel        => $"#{Rank}";
    public string HeaderLabel       => $"{ContractCount} contracts · {NodeCount} stops · {TotalScu:N0} SCU";

    /// <summary>The contracts/stops part of the header, ending with a separator, so the
    /// cargo figure can render as its own (red-when-over-capacity) run beside it.</summary>
    public string SummaryLabel => $"{ContractCount} contracts · {NodeCount} stops · ";

    /// <summary>The total cargo figure shown after <see cref="SummaryLabel"/>; rendered red
    /// when <see cref="OverCapacity"/>.</summary>
    public string CargoLabel => $"{TotalScu:N0} SCU";
    public string DensityLabel      => $"density {Density:0.0}";
    public string TotalRewardLabel  => TotalReward > 0 ? $"${TotalReward:N0}" : "";

    /// <summary>Badge text for the card header; blank for a plain cluster.</summary>
    public string Badge => IsServiceRun ? "SERVICE RUN" : Kind switch
    {
        RouteKind.PerfectLoop => "PERFECT LOOP",
        RouteKind.Super       => "SUPER CLUSTER",
        _                     => "",
    };
}

/// <summary>A node (location) positioned on the cluster's 2D graph canvas.</summary>
public class RouteNode
{
    public int    Index    { get; set; }   // 1-based visit order shown in the circle
    public string Name     { get; set; } = "";
    public int    Degree   { get; set; }   // how many bundle edges touch this stop

    /// <summary>The stop name shown on the route chain's stop list, suffixed with " LD"
    /// when it's a known cargo loading dock (dockable freighter berth, not a freight-elevator
    /// pad) — mirroring the Active Contract panel's <see cref="LocationGroup.LocationLabel"/>.</summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public string NameLabel =>
        StarBuddy.Services.Starmap.HasLoadingDock(Name) ? $"{Name} LD" : Name;

    /// <summary>"Collect" (pickup only), "Deliver" (dropoff only), or "Both".</summary>
    public string Role     { get; set; } = "Both";

    /// <summary>SCU picked up at this stop (summed across all commodities/contracts).</summary>
    public int Collected { get; set; }

    /// <summary>SCU dropped at this stop (summed across all commodities/contracts).</summary>
    public int Delivered { get; set; }

    /// <summary>Cargo aboard on arrival, before delivering here — the "previously
    /// collected and still carried" amount a delivery is drawn from.</summary>
    public int LoadBefore { get; set; }

    /// <summary>Cargo aboard after leaving this stop (delivered, then collected).</summary>
    public int LoadAfter => LoadBefore - Delivered + Collected;

    /// <summary>
    /// The SCU figures shown after the role word on the route chain's stop list, the
    /// same shape for every role: "˄&lt;loaded&gt;/˅&lt;dropped&gt;/&lt;aboard&gt;" — how much
    /// was picked up here, how much was delivered here (even 0), and the running cargo
    /// total carried away. e.g. a pure pickup reads "˄100/˅0/100".
    /// </summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public string ScuLabel => $"˄{Collected}/˅{Delivered}/{LoadAfter}";

    /// <summary>Per-contract, per-commodity breakdown of what is picked up and/or dropped
    /// at this stop — the indented detail revealed when the user clicks the stop's SCU
    /// figure. One line per (contract, commodity); a commodity both collected and
    /// delivered here folds into a single "Both" line. Built by the planners and
    /// persisted with the chain.</summary>
    public List<StopBreakdownLine> Breakdown { get; set; } = new();

    /// <summary>Contract <see cref="ContractInfo.Id"/>s (as strings) marked Done on the pinned
    /// chain. Their breakdown lines are folded out of <see cref="VisibleBreakdown"/> so a
    /// finished contract stops taking vertical space under each stop. Set when the chain is
    /// (re)bound or a Done toggle flips; not persisted (re-derived from the contract flags).</summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public HashSet<string> CompletedContractIds { get; set; } = new();

    /// <summary>The <see cref="Breakdown"/> lines actually shown under the stop — the same
    /// list, minus any line whose contract is in <see cref="CompletedContractIds"/>. Returns
    /// the underlying list unchanged when nothing's completed (the common case).</summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public List<StopBreakdownLine> VisibleBreakdown =>
        CompletedContractIds.Count == 0
            ? Breakdown
            : Breakdown.Where(b => !CompletedContractIds.Contains(b.ContractId)).ToList();

    /// <summary>True when there's anything to reveal under this stop — drives whether the
    /// SCU figure shows its expand caret / acts as a toggle. Reflects what's actually
    /// visible, so a stop whose only lines are completed contracts stops being expandable.</summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public bool HasBreakdown => VisibleBreakdown.Count > 0;

    /// <summary>The vivid colours (#AARRGGBB) of every contract that touches this stop —
    /// picks up or delivers here — ordered richest contract first, deduplicated. Drives
    /// the coloured dots shown beside the stop so you can see at a glance which contracts
    /// are involved at it. Matches the colours in the card's contract list.</summary>
    public List<string> ContractColors { get; set; } = new();

    /// <summary>The <see cref="ContractColors"/> as frozen brushes for binding the dots.</summary>
    private List<System.Windows.Media.Brush>? _contractBrushes;
    [System.Text.Json.Serialization.JsonIgnore]
    public List<System.Windows.Media.Brush> ContractBrushes
    {
        get
        {
            if (_contractBrushes is null)
            {
                var conv = new System.Windows.Media.BrushConverter();
                _contractBrushes = ContractColors.Select(c =>
                {
                    var b = (System.Windows.Media.SolidColorBrush)conv.ConvertFromString(c)!;
                    b.Freeze();
                    return (System.Windows.Media.Brush)b;
                }).ToList();
            }
            return _contractBrushes;
        }
    }

    // Circle centre, and the top-left used to place the node marker on the Canvas.
    public double CenterX     { get; set; }
    public double CenterY     { get; set; }
    public double MarkerLeft  { get; set; }
    public double MarkerTop   { get; set; }
    public double Diameter    { get; set; }
}

/// <summary>
/// One line of a stop's expandable breakdown: a single contract's commodity at that
/// stop, with what's collected and/or delivered there. Built by the route planners
/// (<see cref="StarBuddy.Services.RouteFinder"/> / <see cref="StarBuddy.Services.ServiceRunPlanner"/>)
/// and shown indented under the stop when the user clicks its SCU figure.
/// </summary>
public class StopBreakdownLine : IScuLine
{
    /// <summary>Owning contract's stable <see cref="ContractInfo.Id"/> (as a string), so a
    /// stop's breakdown line can be hidden once that contract is marked Done on the pinned
    /// chain (see <see cref="RouteNode.CompletedContractIds"/>). Persisted with the chain.</summary>
    public string ContractId { get; set; } = "";

    /// <summary>Owning contract's vivid colour (#AARRGGBB), matching its chain/accepted line.</summary>
    public string Color { get; set; } = "#FFCCDDEE";

    /// <summary>Owning contract's short label (first word of its name) so the user can tie
    /// the line back to a contract in the list.</summary>
    public string Contract { get; set; } = "";

    /// <summary>The commodity picked up and/or dropped here for this contract.</summary>
    public string Commodity { get; set; } = "";

    /// <summary>"Collect", "Deliver", or "Both" — what happens to this commodity at this stop.</summary>
    public string Action { get; set; } = "";

    /// <summary>SCU loaded here for this commodity (0 when none / unread).</summary>
    public int CollectScu { get; set; }

    /// <summary>SCU dropped here for this commodity (0 when none / unread).</summary>
    public int DeliverScu { get; set; }

    /// <summary>SCU figure the box-breakdown calculator divides for this line — the larger
    /// of what's collected or delivered here (they coincide for a plain collect/deliver;
    /// for a "Both" the two can differ, and the bigger drives the box count).</summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public int Total => System.Math.Max(CollectScu, DeliverScu);

    /// <summary>The SCU figure for this line, shaped to the action: "˄&lt;loaded&gt;" for a
    /// collect, "˅&lt;dropped&gt;" for a deliver, both for a "Both". Blank when the amount
    /// wasn't read.</summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public string ScuLabel => Action switch
    {
        "Both"    => $"˄{CollectScu} ˅{DeliverScu}",
        "Deliver" => DeliverScu > 0 ? $"˅{DeliverScu}" : "",
        _         => CollectScu > 0 ? $"˄{CollectScu}" : "",
    };

    /// <summary>Lower-case verb shown before the commodity ("collect" / "deliver" / "both").</summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public string Verb => Action.ToLowerInvariant();

    /// <summary>The bare SCU figure shown after the verb in the stop breakdown ("322"),
    /// no ˄/˅ arrow — the verb already says collect/deliver, so the arrow is redundant.
    /// Blank when the amount wasn't read.</summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public string AmountLabel => Total > 0 ? $"{Total}" : "";

    /// <summary>The contract's colour as a frozen brush for binding.</summary>
    private System.Windows.Media.Brush? _brush;
    [System.Text.Json.Serialization.JsonIgnore]
    public System.Windows.Media.Brush ColorBrush
    {
        get
        {
            if (_brush is null)
            {
                _brush = (System.Windows.Media.SolidColorBrush)
                    new System.Windows.Media.BrushConverter().ConvertFromString(Color)!;
                _brush.Freeze();
            }
            return _brush;
        }
    }
}

/// <summary>A graph edge between two stops, in canvas coordinates (node centres).</summary>
public class RouteEdge
{
    public double X1 { get; set; }
    public double Y1 { get; set; }
    public double X2 { get; set; }
    public double Y2 { get; set; }
}

/// <summary>
/// A pickup location plus the contracts collected there — the grouping shown on the
/// route chain, where the location is a plain header and its contracts are listed
/// (colour-coded) beneath it.
/// </summary>
public class RouteContractGroup
{
    /// <summary>The pickup location these contracts share (may be empty if unknown).</summary>
    public string Location { get; set; } = "";

    /// <summary>The contracts collected at <see cref="Location"/>.</summary>
    public List<RouteContract> Contracts { get; set; } = new();

    /// <summary>Header text for the group; falls back to a placeholder when unknown,
    /// and suffixed with " LD" when the stop is a known cargo loading dock (a
    /// dockable freighter berth, not a freight-elevator-only pad).</summary>
    public string LocationLabel =>
        string.IsNullOrWhiteSpace(Location) ? "Unknown location"
        : StarBuddy.Services.Starmap.HasLoadingDock(Location) ? $"{Location} LD"
        : Location;
}

/// <summary>
/// One contract in a bundle, shown as "name + reward" (e.g.
/// "Senior Rank - Medium Cargo Haul 337,750") so the user can find it in the
/// in-game contract list.
///
/// Carries three user-toggled flags shown on the pinned route chain:
/// <see cref="IsAccepted"/> (a visual tick, auto-set when the contract is grabbed
/// on the Accepted tab), <see cref="IsCollected"/> (the green "C" toggle, which
/// switches the accepted HUD panel from showing the contract's pickup leg to its
/// delivery leg) and <see cref="IsComplete"/> (the "Done" toggle, which hides the
/// contract's commodity/location lines from the accepted HUD panel altogether).
/// All are persisted with the chain and raise <see cref="PropertyChanged"/> so
/// their toggle visuals update live.
/// </summary>
public class RouteContract : System.ComponentModel.INotifyPropertyChanged
{
    /// <summary>The owning contract's stable <see cref="ContractInfo.Id"/> (as a string),
    /// so a pinned chain can re-resolve its colour from the live store on load.</summary>
    public string ContractId { get; set; } = "";

    public string Name   { get; set; } = "";
    public string Reward { get; set; } = "";

    private bool _isComplete;
    /// <summary>The "Done" toggle. When set, this contract's commodity/location
    /// lines are hidden from the accepted HUD panel (mark a hauled contract finished
    /// without clearing it). Toggleable so an accidental mark can be undone.</summary>
    public bool IsComplete
    {
        get => _isComplete;
        set { if (_isComplete != value) { _isComplete = value; OnChanged(nameof(IsComplete)); } }
    }

    private bool _isAccepted;
    /// <summary>Visual "checked off" tick. Auto-set true when the contract is grabbed
    /// on the Accepted tab; also user-toggleable for manual checking off.</summary>
    public bool IsAccepted
    {
        get => _isAccepted;
        set { if (_isAccepted != value) { _isAccepted = value; OnChanged(nameof(IsAccepted)); } }
    }

    private bool _isCollected;
    /// <summary>The green "C" (Collected) toggle on the route chain. It drives which
    /// leg of the contract the accepted ("Active") panel shows: while false, only the
    /// contract's pickup (Collect) objectives are listed — where there's still cargo to
    /// fetch; once true, those are hidden and its delivery (Deliver) objectives show
    /// instead. Lets the panel stay light as you collect then deliver. Persisted with
    /// the chain and raises <see cref="PropertyChanged"/> so the toggle visual updates live.</summary>
    public bool IsCollected
    {
        get => _isCollected;
        set { if (_isCollected != value) { _isCollected = value; OnChanged(nameof(IsCollected)); } }
    }

    private bool _isRemoved;
    /// <summary>Removed-from-route toggle. When set, the contract is struck through on the
    /// pinned chain and excluded from the re-planned graph/stops/cargo — but stays listed,
    /// so the user can see what was dropped and restore it. Persisted with the chain.</summary>
    public bool IsRemoved
    {
        get => _isRemoved;
        set { if (_isRemoved != value) { _isRemoved = value; OnChanged(nameof(IsRemoved)); } }
    }

    public event System.ComponentModel.PropertyChangedEventHandler? PropertyChanged;
    private void OnChanged(string name) =>
        PropertyChanged?.Invoke(this, new System.ComponentModel.PropertyChangedEventArgs(name));

    /// <summary>First pickup (Collect) location for this contract — lets the user
    /// confirm which real contract a cluster grouped, beyond just name + reward.</summary>
    public string Pickup { get; set; } = "";

    /// <summary>Commodities this contract hauls, deduped in leg order. Raw source for
    /// <see cref="CommoditiesLabel"/>; stored (not derived from the live store) so a
    /// persisted chain keeps showing them after a restart.</summary>
    public List<string> Commodities { get; set; } = new();

    /// <summary>Delivery (drop-off) locations for this contract, deduped in visit order.
    /// Raw source for <see cref="DeliveriesLabel"/>.</summary>
    public List<string> Deliveries { get; set; } = new();

    /// <summary>Total cargo this contract hauls, in SCU — the sum of its delivery
    /// (leg) amounts. Shown in <see cref="StatsLabel"/> beneath the name, with the reward.</summary>
    public int Scu { get; set; }

    /// <summary>This contract's vivid colour, as an #AARRGGBB hex string.</summary>
    public string Color { get; set; } = "#FFEEEEFF";

    /// <summary>Numeric reward parsed from the OCR'd string (e.g. "337,750" → 337750).</summary>
    public long RewardValue
    {
        get
        {
            var digits = new string((Reward ?? "").Where(char.IsDigit).ToArray());
            return long.TryParse(digits, out var v) ? v : 0;
        }
    }

    /// <summary>"400 SCU   $337,750" — the contract's total cargo and reward, shown on its
    /// own line beneath the (now full, possibly long) name. The name shares its row with the
    /// grab/edit buttons, so there isn't space to keep these on it. Each part drops out when
    /// unknown, so the line is blank (and hidden) when neither cargo nor reward is known.</summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public string StatsLabel
    {
        get
        {
            var parts = new List<string>();
            if (Scu > 0)         parts.Add($"{Scu} SCU");
            if (RewardValue > 0) parts.Add($"${RewardValue:N0}");
            return string.Join("   ", parts);
        }
    }

    /// <summary>"Alumin, Tungst, Quanta, Corund" — every commodity, each clipped to its
    /// first six letters, comma-separated. A glance at the cargo under the contract name.
    /// Blank (and hidden) when no commodity was parsed.</summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public string CommoditiesLabel =>
        string.Join(", ", Commodities.Distinct(System.StringComparer.OrdinalIgnoreCase)
                                     .Select(c => Clip(c, 6)));

    /// <summary>"Everus, Port T, Seraph, Baijin" — every delivery location's first word clipped
    /// to six chars, comma-separated. Blank (and hidden) when no delivery was parsed.</summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public string DeliveriesLabel =>
        string.Join(", ", Deliveries.Select(d => Clip(FirstWordOf(d), 6))
                                    .Distinct(System.StringComparer.OrdinalIgnoreCase));

    /// <summary>The first space-delimited word of <paramref name="s"/>.</summary>
    private static string FirstWordOf(string s)
    {
        var t  = (s ?? "").Trim();
        int sp = t.IndexOf(' ');
        return sp > 0 ? t[..sp] : t;
    }

    /// <summary>The first <paramref name="n"/> characters of <paramref name="s"/> (trimmed).</summary>
    private static string Clip(string s, int n)
    {
        s = (s ?? "").Trim();
        return s.Length <= n ? s : s[..n];
    }

    /// <summary>"↳ from Seraphim Station" — the indented pickup line under the
    /// identifier; blank (and hidden) when no pickup is known.</summary>
    public string PickupLabel =>
        string.IsNullOrWhiteSpace(Pickup) ? "" : $"↳ from {Pickup}";

    /// <summary>"Name  337,750" — the identifier the user reads off the contract list.</summary>
    public string Label => RewardValue > 0 ? $"{Name}  ${RewardValue:N0}" : Name;

    /// <summary>True when a reference screen grab was saved for this contract (keyed by
    /// <see cref="ContractId"/>), so the route chain can offer its "view grab" icon.
    /// Re-checked on each access since a grab can be added by a later re-grab.</summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public bool HasGrab =>
        System.Guid.TryParse(ContractId, out var id)
        && StarBuddy.Services.ScreenshotService.HasContractGrab(id);

    /// <summary>The contract's colour as a frozen brush for binding.</summary>
    private System.Windows.Media.Brush? _brush;
    [System.Text.Json.Serialization.JsonIgnore]
    public System.Windows.Media.Brush ColorBrush
    {
        get
        {
            if (_brush is null)
            {
                _brush = (System.Windows.Media.SolidColorBrush)
                    new System.Windows.Media.BrushConverter().ConvertFromString(Color)!;
                _brush.Freeze();
            }
            return _brush;
        }
    }
}
