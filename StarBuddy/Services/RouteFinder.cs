namespace StarBuddy.Services;

using StarBuddy.Models;

/// <summary>
/// Treats the explored contracts as a graph — locations are nodes, and every
/// contract is an edge linking its pickup location to its delivery location —
/// then finds cargo runs you can fly as one continuous chain.
///
/// The route vocabulary, smallest to largest:
///
/// • <b>Cluster</b> — two or more contracts that form a single-origin haul: the
///   first stop is a pure <i>Collect</i> node (you load here and nowhere else
///   fresh), and every later stop is a <i>Deliver</i> or a <i>Both</i>
///   (deliver-then-reload). Equivalently: exactly one pure-Collect node, visited
///   first. This is what makes a chain physically sensible — cargo flows out from
///   one source and is dropped down the line, never two separate loads converging
///   on a hub.
///
/// • <b>Super cluster</b> — exactly two clusters chained end-to-start: the first
///   Collect stop of the second equals the last Deliver stop of the first, so that
///   shared stop becomes a deliver-and-reload ("Both"). You finish one cluster with
///   an empty hold, then start the next from that same stop.
///
/// • <b>Perfect loop</b> — a super cluster that also closes the circle: the second
///   cluster's last stop is the first cluster's first stop, so the whole run returns
///   to where it began.
///
/// We deliberately do not enumerate every possibility — clusters are grown greedily
/// from each seed, supers are only two deep, and everything is capped. A good set of
/// routes, not an exhaustive one.
/// </summary>
public static class RouteFinder
{
    // Graph-canvas geometry. Kept in sync with the 300×300 canvas in the XAML.
    private const double CanvasSize  = 300;
    private const double NodeRadius  = 11;
    private const double GraphRadius = 116;
    private const double NodeGap     = 2;    // clear space kept between marker edges

    private static readonly StringComparer OIC = StringComparer.OrdinalIgnoreCase;

    private sealed class Edge
    {
        public string A = "", B = "";
        public string Id = "";      // the owning contract's stable ContractInfo.Id
        public string ContractName = "", Reward = "";
        public string Color = "";   // the owning contract's stored HUD colour
        public string Commodity = ""; // commodity hauled on this leg (this delivery)
        // Every commodity the owning contract hauls, across all its objectives — shared by
        // all of the contract's legs. The per-leg Commodity only names this delivery's good,
        // so the contract's full cargo list is carried here for the chain's commodity line.
        public List<string> AllCommodities = new();
        public int    Scu;   // SCU to haul on this leg (the delivery amount)
    }

    /// <summary>A built cluster plus the bits needed to chain it into a super cluster.</summary>
    private sealed class BuiltCluster
    {
        public RouteCluster   Cluster = null!;
        public List<Edge>     Legs    = new();   // the legs this route is made of
        public List<string>   Order   = new();   // stop names in visit order
        public SortedSet<int> Members = new();   // indices of the contracts in it

        public string First => Order.Count > 0 ? Order[0]  : "";
        public string Last  => Order.Count > 0 ? Order[^1] : "";
    }

    private static readonly List<int> NoIndices = new();

    /// <summary>True when every contract in <paramref name="b"/> is already in <paramref name="a"/>.</summary>
    private static bool Subsumes(SortedSet<int> a, SortedSet<int> b) => b.IsSubsetOf(a);

    // Hard cap on how many cluster cards we ever build/show.
    private const int MaxClusters = 200;

    /// <summary>
    /// Finds candidate route clusters, ranked densest-first.
    ///
    /// Enumerating *every* valid subset is exponential — 43 contracts that share
    /// a pickup hub have trillions of connected subsets, which OOMs — so instead
    /// we build a bounded, useful set: one maximal route greedily grown from each
    /// contract (repeatedly adding the neighbour that shares the most stops while
    /// staying acyclic, single-origin, and keeping the route's peak simultaneous load
    /// — cargo dropped en route frees space — within the <paramref name="maxScu"/>
    /// cargo cap), keeping only the two-or-more-contract results. Duplicate routes are
    /// merged. This is at most ~N clusters regardless of how connected the contracts are.
    /// </summary>
    public static List<RouteCluster> FindClusters(IEnumerable<ContractInfo> contracts, int maxScu,
                                                  string? origin = null)
    {
        // Only route contracts we can identify in-game: a name, a reward, and a
        // pickup. A contract missing any of these would otherwise surface as an
        // unfindable stub (e.g. "Senior" with no price), so we drop it here.
        var named = contracts.Where(c => !c.IsEmpty).ToList();
        var list  = named.Where(c => c.IsRouteable).ToList();

        foreach (var c in named.Where(c => !c.IsRouteable))
            Logger.Info($"RouteFinder: skipping unidentifiable contract '{c.Title}' " +
                        $"(reward={(c.RewardValue > 0 ? c.Reward : "—")}, " +
                        $"pickups={c.CollectObjectives.Count(o => !string.IsNullOrWhiteSpace(o.Location))})");

        // One node per contract, holding its legs (pickup→dropoff) and its stops.
        var contractLegs = BuildContractLegs(list);

        // Pass 1 — base clusters (two or more contracts each), ranked, capped.
        var baseBuilt = BuildClusters(contractLegs, maxScu)
            .OrderByDescending(b => b.Cluster.Density)
            .ThenByDescending(b => b.Cluster.ContractCount)
            .ThenByDescending(b => b.Cluster.TotalReward)
            .Take(MaxClusters)
            .ToList();

        // Pass 2 — chain pairs of clusters whose last stop is another's first stop.
        var supers = BuildSuperClusters(baseBuilt);

        // Show everything; surface perfect loops, then super clusters, then plain
        // clusters, and within each tier the routes that finish closest to where they
        // started, then the bigger/richer ones.
        var candidates = supers.Concat(baseBuilt)
            .Select(b => b.Cluster)
            // Final guard: a chain is only valid while cargo stays aboard. If the hold
            // empties at any stop before the last, it's really two or more separate trips
            // glued together at a shared stop — drop it. The single-source cluster build
            // makes this impossible by construction, so it's a safety net; a perfect loop
            // is validated separately (its load profile is cyclic, so this linear walk
            // doesn't apply).
            .Where(c => c.Kind == RouteKind.PerfectLoop || !EmptiesMidRoute(c))
            .ToList();

        // How close each route's last delivery is to its first pickup: a chain that ends
        // near where it began is more flyable — you can repeat it or restock without a
        // long empty haul back — so we rank tighter returns higher. Scored once, up front,
        // into a coarse bucket (relative to the route's own span) so it sorts as a quality
        // tier without a single metre's difference swamping a far richer run.
        var proximity = candidates.ToDictionary(c => c, ReturnProximityBucket);

        var all = candidates
            .OrderByDescending(c => (int)c.Kind)
            .ThenBy(c => proximity[c])
            .ThenByDescending(c => c.ContractCount)
            .ThenByDescending(c => c.TotalReward)
            // Among equally rich routes, prefer the one that keeps the hold fullest over the
            // distance it flies (mean SCU aboard per metre) — a tighter load/distance run is
            // more worth flying than a light one. Sits below reward (never trades money for
            // fullness) and above the coarse graph-density tie-break it largely supersedes.
            .ThenByDescending(c => c.CargoEfficiency)
            .ThenByDescending(c => c.Density)
            .Take(MaxClusters * 2)
            .ToList();

        // "Here" filter: keep only routes that begin at the player's current
        // location. A route's first stop (Layout[0]) is its single Collect origin,
        // so this surfaces exactly the hauls you can start without flying empty
        // somewhere else first. Both names are canonical starmap names, so an
        // ordinal-ignore-case compare (with a resolve pass on the origin for safety)
        // is enough.
        if (!string.IsNullOrWhiteSpace(origin))
        {
            var canon = Starmap.ResolveName(origin)?.Name ?? origin.Trim();
            all = all.Where(c => c.Layout.Count > 0 && OIC.Equals(c.Layout[0].Name, canon)).ToList();
            Logger.Info($"RouteFinder: 'Here' filter on '{canon}' → {all.Count} route(s)");
        }

        for (int i = 0; i < all.Count; i++)
            all[i].Rank = i + 1;

        int loops = all.Count(c => c.Kind == RouteKind.PerfectLoop);
        int sup   = all.Count(c => c.Kind == RouteKind.Super);
        Logger.Info($"RouteFinder: {all.Count} route(s) — {loops} perfect loop(s), {sup} super, " +
                    $"{all.Count - loops - sup} base — from {contractLegs.Count} contracts (max {maxScu} SCU)");
        return all;
    }

    /// <summary>
    /// Re-plans a single route chain from an explicit set of contracts, keeping <b>every
    /// one of them</b> — no capacity-based dropping, no clustering or super-cluster search.
    /// Used by the pinned chain's in-place "remove a contract": we just re-derive the legs,
    /// run the one cargo-ordering pass (each stop's pickups happen before its deliveries,
    /// and hold space is freed as cargo is dropped), and lay the result out. The returned
    /// cluster records <paramref name="maxScu"/> so the caller can flag cargo overage
    /// (peak load above capacity, <see cref="RouteCluster.OverCapacity"/>) without dropping
    /// anything. Returns null when no routeable contract remains.
    /// </summary>
    public static RouteCluster? BuildChain(IEnumerable<ContractInfo> contracts, int maxScu)
    {
        var list = contracts.Where(c => !c.IsEmpty && c.IsRouteable).ToList();
        if (list.Count == 0) return null;

        var legs = BuildContractLegs(list).SelectMany(l => l).ToList();
        if (legs.Count == 0) return null;

        var cluster = AssembleCluster(legs);
        cluster.MaxScu = maxScu;
        return cluster;
    }

    /// <summary>
    /// The canonical pickup→delivery legs of a single contract, as stop-name pairs, for
    /// callers that need its spatial connections without building a full cluster (the
    /// universe map). Reuses the same location normalisation and leg logic as clustering,
    /// so the stops match the route cards exactly; self-loops and unresolved ("—") ends
    /// are already dropped.
    /// </summary>
    public static List<(string A, string B)> ContractLegs(ContractInfo contract) =>
        BuildContractLegs(new List<ContractInfo> { contract })
            .SelectMany(l => l)
            .Select(e => (e.A, e.B))
            .ToList();

    /// <summary>
    /// Recomputes each stop's per-contract/commodity <see cref="RouteNode.Breakdown"/> for
    /// an <em>existing</em> chain, in place, without touching its geometry or visit order.
    /// Used to heal a chain restored from disk that predates the breakdown feature (its
    /// nodes deserialise with empty breakdowns) so the expandable stop detail lights up
    /// without a full regenerate. Legs are matched onto the current <see cref="RouteCluster.Layout"/>
    /// by stop name; a name appearing more than once (a split pickup on a service run) gets
    /// the same breakdown on each occurrence. No-op when the chain already has breakdown data.
    /// </summary>
    public static void FillBreakdown(RouteCluster cluster, IEnumerable<ContractInfo> contracts)
    {
        if (cluster.Layout.Count == 0) return;
        if (cluster.Layout.Any(n => n.Breakdown.Count > 0)) return;   // already populated

        var list = contracts.Where(c => !c.IsEmpty && c.IsRouteable).ToList();
        var legs = BuildContractLegs(list).SelectMany(l => l).ToList();
        Logger.Info($"FillBreakdown: {list.Count} routeable contract(s) → {legs.Count} leg(s); " +
                    $"stops=[{string.Join(",", cluster.Layout.Select(n => n.Name))}]; " +
                    $"legs=[{string.Join(",", legs.Select(e => $"{e.A}→{e.B}({e.Commodity}:{e.Scu})"))}]");
        if (legs.Count == 0) return;

        // Stop name → every layout index it occupies (duplicates kept for split pickups).
        var byName = new Dictionary<string, List<int>>(OIC);
        for (int i = 0; i < cluster.Layout.Count; i++)
        {
            var name = cluster.Layout[i].Name;
            if (!byName.TryGetValue(name, out var idxs)) byName[name] = idxs = new();
            idxs.Add(i);
        }

        var breakdown = new List<(int, bool, string, string, string, string, int)>();
        foreach (var e in legs)
        {
            if (OIC.Equals(e.A, e.B)) continue;
            if (byName.TryGetValue(e.A, out var ai))
                foreach (var i in ai) breakdown.Add((i, false, e.Id, e.Color, e.ContractName, e.Commodity, e.Scu));
            if (byName.TryGetValue(e.B, out var bi))
                foreach (var i in bi) breakdown.Add((i, true, e.Id, e.Color, e.ContractName, e.Commodity, e.Scu));
        }

        var nodeBreakdowns = NodeBreakdowns(cluster.Layout.Count, breakdown);
        for (int i = 0; i < cluster.Layout.Count; i++)
            cluster.Layout[i].Breakdown = nodeBreakdowns[i];
    }

    /// <summary>
    /// Turns each contract into its list of pickup→dropoff legs (one inner list per
    /// contract), normalising every location to its canonical starmap name. OCR truncates
    /// the same location differently across grabs, so variants are collapsed to their
    /// longest seen form first, then resolved ("Baijini Point above ArcCorp" → "Baijini
    /// Point"). The real station / landing zone is kept as the node rather than folded into
    /// its planet, so stops read as the actual delivery point and intra-planet legs survive.
    /// Contracts that yield no usable leg are dropped.
    /// </summary>
    private static List<List<Edge>> BuildContractLegs(List<ContractInfo> list)
    {
        var locMap = BuildLocationMap(list.SelectMany(c => c.Objectives).Select(o => o.Location));
        string Norm(string? loc)
        {
            var key = (loc ?? "").Trim();
            if (key.Length == 0) return "—";
            var canonical = locMap.GetValueOrDefault(key, key);
            return Starmap.ResolveName(canonical)?.Name ?? canonical;
        }

        var contractLegs = new List<List<Edge>>();
        foreach (var contract in list)
        {
            var name   = string.IsNullOrWhiteSpace(contract.Title) ? "(untitled)" : contract.Title.Trim();
            var id     = contract.Id.ToString();
            var reward = contract.Reward ?? "";
            var color  = contract.Color ?? "";
            // Every commodity the contract hauls — from ALL objectives, not just the delivery
            // legs — so a multi-commodity haul lists them all on the chain even when some
            // appear only in a Collect objective (or an extra delivery failed OCR).
            var allCommodities = contract.Objectives
                .Select(o => o.Commodity?.Trim() ?? "")
                .Where(s => s.Length > 0)
                .Distinct(OIC)
                .ToList();
            var legs   = new List<Edge>();
            foreach (var (a, b, scu, commodity) in LegsFor(contract, Norm))
            {
                if (a == "—" || b == "—" || OIC.Equals(a, b)) continue;
                legs.Add(new Edge { A = a, B = b, Id = id, ContractName = name, Reward = reward,
                                    Color = color, Commodity = commodity, AllCommodities = allCommodities,
                                    Scu = scu });
            }
            if (legs.Count > 0) contractLegs.Add(legs);
        }
        return contractLegs;
    }

    /// <summary>
    /// Builds the candidate clusters: one greedily-grown maximal route per seed
    /// contract, keeping only those of two or more contracts. Deduplicated by member
    /// set. Every emitted cluster is single-origin — exactly one pure-Collect node,
    /// visited first — so it reads as one continuous haul (see <see cref="SourceCount"/>).
    /// </summary>
    private static List<BuiltCluster> BuildClusters(List<List<Edge>> contractLegs, int maxScu)
    {
        int n = contractLegs.Count;

        var locs = contractLegs
            .Select(legs => { var s = new HashSet<string>(OIC); foreach (var e in legs) { s.Add(e.A); s.Add(e.B); } return s; })
            .ToList();
        var scu = contractLegs.Select(legs => legs.Sum(e => e.Scu)).ToList();

        // Contract adjacency: two contracts are chainable if they share a stop.
        var neighbors = new List<List<int>>();
        for (int i = 0; i < n; i++)
        {
            var nb = new List<int>();
            for (int j = 0; j < n; j++)
                if (i != j && locs[i].Overlaps(locs[j])) nb.Add(j);
            neighbors.Add(nb);
        }

        var output = new List<BuiltCluster>();
        var seen   = new HashSet<string>();   // member-set signatures, to dedup

        void Emit(SortedSet<int> members)
        {
            if (members.Count < 2) return;   // a cluster is two or more contracts
            if (!seen.Add(string.Join(",", members))) return;
            var legs = new List<Edge>();
            foreach (var i in members) legs.AddRange(contractLegs[i]);
            var cluster = AssembleCluster(legs);
            output.Add(new BuiltCluster
            {
                Cluster = cluster,
                Legs    = legs,
                Order   = cluster.Layout.Select(nd => nd.Name).ToList(),
                Members = members,
            });
        }

        // A maximal feasible route grown greedily from each seed. A seed can only ever
        // anchor a single-origin cluster, so skip one that is itself multi-origin (a
        // single contract with two distinct pickups) or won't fit the hold — feasibility
        // is the peak simultaneous load along its own pickup→delivery order, not its
        // summed SCU, since a contract that collects and delivers in stages never holds
        // its whole haul at once.
        for (int seed = 0; seed < n; seed++)
        {
            if (SourceCount(contractLegs[seed]) != 1) continue;
            if (PlanRoute(contractLegs[seed]).Peak > maxScu) continue;

            var members    = new SortedSet<int> { seed };
            var memberLocs = new HashSet<string>(locs[seed], OIC);
            var legs       = new List<Edge>(contractLegs[seed]);

            while (true)
            {
                int  best = -1, bestShared = -1;
                long bestReward = -1;
                int  bestScu = int.MaxValue;

                var candidates = new HashSet<int>();
                foreach (var m in members)
                    foreach (var j in neighbors[m])
                        if (!members.Contains(j)) candidates.Add(j);

                foreach (var c in candidates)
                {
                    var trial = new List<Edge>(legs);
                    trial.AddRange(contractLegs[c]);
                    if (!IsAcyclic(trial)) continue;

                    // The chain must stay single-origin: one pure-Collect node, every
                    // other stop a Deliver or Both. Adding a contract that delivers into
                    // the chain from a fresh pickup (a second source) would mean two
                    // separate loads converging on a hub, not one continuous haul — that's
                    // a super cluster's job, not a cluster's.
                    if (SourceCount(trial) != 1) continue;

                    // Adding the contract must keep the *peak* load within the hold.
                    // Because cargo is dropped along the way, the route can carry far
                    // more total SCU than the ship holds, as long as no single moment
                    // exceeds it — so we simulate the merged route, not sum its SCU.
                    var trialPlan = PlanRoute(trial);
                    if (trialPlan.Peak > maxScu) continue;

                    // …and the hold must not empty before the route's last stop. If it
                    // does, the contract we'd add belongs to a *separate* trip (you'd
                    // arrive at its pickup carrying nothing), not a continuation of this
                    // chain — so don't chain it on. See EmptiesMidRoute.
                    if (EmptiesMidRoute(trialPlan)) continue;

                    // Prefer the contract that overlaps the most stops (tightest
                    // route), then higher reward, then less cargo.
                    int  shared = locs[c].Count(memberLocs.Contains);
                    long reward = ParseReward(contractLegs[c][0].Reward);
                    if (shared > bestShared
                        || (shared == bestShared && reward > bestReward)
                        || (shared == bestShared && reward == bestReward && scu[c] < bestScu))
                    {
                        best = c; bestShared = shared; bestReward = reward; bestScu = scu[c];
                    }
                }

                if (best < 0) break;

                members.Add(best);
                legs.AddRange(contractLegs[best]);
                foreach (var l in locs[best]) memberLocs.Add(l);
            }

            Emit(members);
        }

        return output;
    }

    /// <summary>
    /// Chains base clusters end-to-start, exactly two deep. When the last (Deliver)
    /// stop of cluster A is the first (Collect) stop of cluster B, they connect — the
    /// shared stop becomes a deliver-and-pickup ("Both") and you continue into B. A
    /// chain that ends where it began (B's last stop is A's first) is a "Perfect Loop".
    /// A super cluster is never extended past two clusters.
    ///
    /// No capacity check is needed here: each base segment is already peak-feasible,
    /// and a segment's route delivers everything it collected by its last stop, so at
    /// the join the hold is empty before the next segment's first pickup. The chain
    /// never carries two segments' cargo at once, so its peak load is just the max of
    /// the segment peaks — already within the cap.
    /// </summary>
    private static List<BuiltCluster> BuildSuperClusters(List<BuiltCluster> baseBuilt)
    {
        var supers = new List<BuiltCluster>();
        var seen   = new HashSet<string>();
        // Member-sets already captured as a single base cluster — a super that just
        // reproduces one of those adds nothing, so skip it.
        var baseSigs = new HashSet<string>(baseBuilt.Select(b => string.Join(",", b.Members)));

        // Index clusters by their first stop, to find B with First(B) == Last(A).
        var byFirst = new Dictionary<string, List<int>>(OIC);
        for (int i = 0; i < baseBuilt.Count; i++)
        {
            var f = baseBuilt[i].First;
            if (f.Length == 0) continue;
            if (!byFirst.TryGetValue(f, out var l)) byFirst[f] = l = new List<int>();
            l.Add(i);
        }
        List<int> StartingAt(string stop) =>
            byFirst.TryGetValue(stop, out var l) ? l : NoIndices;

        for (int ai = 0; ai < baseBuilt.Count && supers.Count < MaxClusters; ai++)
        {
            var A = baseBuilt[ai];
            if (A.Last.Length == 0) continue;

            foreach (var bi in StartingAt(A.Last))
            {
                if (bi == ai) continue;
                var B = baseBuilt[bi];
                if (Subsumes(A.Members, B.Members) || Subsumes(B.Members, A.Members)) continue;

                var two = TryBuildSuper(new[] { A, B }, seen, baseSigs);
                if (two is not null) supers.Add(two);
                if (supers.Count >= MaxClusters) break;
            }
        }

        return supers;
    }

    /// <summary>
    /// Builds one super cluster from a chain of base clusters, or null if it
    /// duplicates an earlier route or a single base cluster. The legs are appended
    /// into one continuously-numbered route (see <see cref="AssembleSuper"/>),
    /// sharing only the joint stop between consecutive legs. Tagged a perfect loop
    /// when the route ends where it started.
    /// </summary>
    private static BuiltCluster? TryBuildSuper(BuiltCluster[] chain, HashSet<string> seen, HashSet<string> baseSigs)
    {
        var members = new SortedSet<int>();
        foreach (var cl in chain) members.UnionWith(cl.Members);

        // Skip a chain that just reproduces a single base cluster's contract set.
        if (baseSigs.Contains(string.Join(",", members))) return null;

        // Perfect loop: the whole route returns to where it started *and* drops cargo
        // off there. Returning to the start location is not enough — a segment's route
        // can end on a pure pickup (an orphaned collect), so the "return" would have no
        // delivery to close the circuit. A real loop delivers at the stop it comes back
        // to, which makes that stop both the start's pickup and the finish's drop-off —
        // a "Both" (see AssembleSuper, where the close is merged onto stop #1).
        var closeNode = chain[^1].Cluster.Layout.Count > 0 ? chain[^1].Cluster.Layout[^1] : null;
        bool isLoop = OIC.Equals(chain[0].First, chain[^1].Last)
                      && closeNode is { Delivered: > 0 };

        // De-dup: a loop by its (unordered) member set, since A→B and B→A are the
        // same loop; an open chain by its ordered members.
        var sig = isLoop
            ? "loop:"  + string.Join(",", members)
            : "chain:" + string.Join(">", chain.Select(c => string.Join(",", c.Members)));
        if (!seen.Add(sig)) return null;

        var cluster = AssembleSuper(chain, isLoop ? RouteKind.PerfectLoop : RouteKind.Super);
        return new BuiltCluster { Cluster = cluster, Members = members };
    }

    /// <summary>
    /// Assembles a super cluster as one continuous route: each leg's stops appended
    /// in visit order with continuous numbering, sharing only the joint between
    /// consecutive legs (one leg's last stop == the next leg's first). Every other
    /// repeated location stays a distinct numbered stop, and each joint becomes a
    /// deliver-and-pickup ("Both"). So "Everus, Baijini, Seraphim, Port Tressler"
    /// + "Port Tressler, Everus" reads as 1–5: …Port Tressler(4), Everus(5).
    ///
    /// For a perfect loop the final stop returns to stop #1, so it's folded back onto
    /// node 0 (rather than added as a duplicate) — node 0 keeps its start pickup and
    /// gains the returning delivery, becoming a "Both", and the closing leg's edge
    /// points back into it to draw the closed circuit.
    /// </summary>
    private static RouteCluster AssembleSuper(BuiltCluster[] chain, RouteKind kind)
    {
        var names = new List<string>();
        var roles = new List<string>();
        var stats = new List<(int Collected, int Delivered, int LoadBefore)>();
        var maps  = new List<Dictionary<string, int>>();   // per leg: location -> occurrence index

        bool isLoop = kind == RouteKind.PerfectLoop;

        for (int li = 0; li < chain.Length; li++)
        {
            var leg        = chain[li];
            var map        = new Dictionary<string, int>(OIC);
            var nodeByName = leg.Cluster.Layout.ToDictionary(nd => nd.Name, nd => nd, OIC);

            for (int j = 0; j < leg.Order.Count; j++)
            {
                var name = leg.Order[j];
                var nd   = nodeByName[name];

                // The very last stop of a perfect loop returns to stop #1 (the start's
                // pickup). Fold it back onto node 0 instead of adding a duplicate node:
                // keep the start's pickup, add this returning delivery there, so stop #1
                // becomes a "Both" and the closing leg's edge points back into it.
                bool isLoopClose = isLoop && li == chain.Length - 1 && j == leg.Order.Count - 1;

                if (isLoopClose)
                {
                    map[name] = 0;
                    roles[0]  = "Both";
                    var start = stats[0];
                    stats[0]  = (start.Collected, nd.Delivered, nd.LoadBefore);
                }
                else if (maps.Count > 0 && j == 0)
                {
                    // Joint: reuse the previous leg's last stop; it's now deliver+pickup.
                    // Keep that stop's delivery (from the previous leg) and add this leg's
                    // pickup here, so the joint reads as drop-then-load.
                    int jointId    = names.Count - 1;
                    map[name]      = jointId;
                    roles[jointId] = "Both";
                    var prev       = stats[jointId];
                    stats[jointId] = (nd.Collected, prev.Delivered, prev.LoadBefore);
                }
                else
                {
                    map[name] = names.Count;
                    names.Add(name);
                    roles.Add(nd.Role);
                    stats.Add((nd.Collected, nd.Delivered, nd.LoadBefore));
                }
            }
            maps.Add(map);
        }

        // Each leg's directed legs, remapped onto the occurrence indices.
        var edges = new HashSet<(int, int)>();
        for (int i = 0; i < chain.Length; i++)
        {
            var map = maps[i];
            foreach (var e in chain[i].Legs)
            {
                if (OIC.Equals(e.A, e.B)) continue;
                if (map.TryGetValue(e.A, out var a) && map.TryGetValue(e.B, out var b) && a != b)
                    edges.Add((a, b));
            }
        }

        var contracts = ContractsOf(chain.SelectMany(c => c.Legs));

        var legSeen  = new HashSet<string>();
        int totalScu = 0;
        foreach (var leg in chain)
            foreach (var e in leg.Legs)
                if (legSeen.Add($"{e.ContractName}|{e.Reward}|{e.A}|{e.B}|{e.Commodity}"))
                    totalScu += e.Scu;

        // Per-stop contract colours: register each contract at its Collect (A) stop only,
        // remapped through each leg's occurrence map so a location appearing as several
        // distinct numbered stops keeps them separate. The dots then accumulate forward.
        var collected = new List<(int, string, string, string)>();
        var breakdown = new List<(int, bool, string, string, string, string, int)>();
        for (int i = 0; i < chain.Length; i++)
        {
            var map = maps[i];
            foreach (var e in chain[i].Legs)
            {
                if (OIC.Equals(e.A, e.B)) continue;
                if (map.TryGetValue(e.A, out var ia))
                {
                    collected.Add((ia, e.Id, e.Color, e.Reward));
                    breakdown.Add((ia, false, e.Id, e.Color, e.ContractName, e.Commodity, e.Scu));
                }
                if (map.TryGetValue(e.B, out var ib))
                    breakdown.Add((ib, true, e.Id, e.Color, e.ContractName, e.Commodity, e.Scu));
            }
        }
        var nodeColors     = NodeColors(names.Count, collected);
        var nodeBreakdowns = NodeBreakdowns(names.Count, breakdown);

        double density = names.Count > 0 ? (double)edges.Count / names.Count : 0;
        return BuildLayout(names, roles, edges, contracts, totalScu, density, kind, stats, nodeColors, nodeBreakdowns);
    }

    /// <summary>Parses a reward string like "84,000" into 84000.</summary>
    private static long ParseReward(string reward)
    {
        var digits = new string((reward ?? "").Where(char.IsDigit).ToArray());
        return long.TryParse(digits, out var v) ? v : 0;
    }

    /// <summary>True if the legs' pickup→dropoff graph has no directed cycle.</summary>
    private static bool IsAcyclic(List<Edge> legs)
    {
        var adj = new Dictionary<string, List<string>>(OIC);
        foreach (var e in legs)
        {
            if (OIC.Equals(e.A, e.B)) continue;
            if (!adj.TryGetValue(e.A, out var l)) adj[e.A] = l = new List<string>();
            l.Add(e.B);
        }

        var color = new Dictionary<string, int>(OIC); // 0 unseen, 1 in-progress, 2 done

        bool HasCycle(string u)
        {
            color[u] = 1;
            if (adj.TryGetValue(u, out var nexts))
                foreach (var v in nexts)
                {
                    int c = color.GetValueOrDefault(v, 0);
                    if (c == 1) return true;
                    if (c == 0 && HasCycle(v)) return true;
                }
            color[u] = 2;
            return false;
        }

        foreach (var node in adj.Keys)
            if (color.GetValueOrDefault(node, 0) == 0 && HasCycle(node))
                return false;
        return true;
    }

    /// <summary>
    /// How many pure-Collect (source) nodes the legs have: stops that are a pickup
    /// for some leg but never a delivery for any. A valid cluster has exactly one —
    /// the single origin its cargo flows out from — which the route then visits first
    /// (every other stop delivers, so it can't precede the source). Zero means the legs
    /// form a cycle; two or more means independent loads converging, not one haul.
    /// </summary>
    private static int SourceCount(List<Edge> legs)
    {
        var inSet  = new HashSet<string>(OIC);
        var outSet = new HashSet<string>(OIC);
        foreach (var e in legs)
        {
            if (OIC.Equals(e.A, e.B)) continue;
            outSet.Add(e.A); inSet.Add(e.B);
        }
        return outSet.Count(s => !inSet.Contains(s));
    }

    /// <summary>
    /// Builds a plain cluster from a set of legs: one node per location, in the
    /// peak-minimising visit order from <see cref="PlanRoute"/>.
    /// </summary>
    private static RouteCluster AssembleCluster(List<Edge> legs)
    {
        var kept  = new HashSet<(string Src, string Dst)>(PairComparer);
        var nodes = new HashSet<string>(OIC);
        foreach (var e in legs)
        {
            if (OIC.Equals(e.A, e.B)) continue;
            kept.Add((e.A, e.B));
            nodes.Add(e.A); nodes.Add(e.B);
        }

        // Visit order + per-stop roles come from the route plan, which interleaves
        // deliveries with pickups so cargo is dropped as soon as its destination is
        // reached (keeping the in-hold load — and the layout's numbering — honest).
        var plan    = PlanRoute(legs);
        var ordered = plan.Order;

        // PlanRoute leaves stops unplaced only when the remainder can't be sanely ordered
        // (a directed cycle — e.g. a contract removed from a perfect loop leaves a loop
        // with no single source). Keep every stop visible by appending the unplaced ones so
        // the graph still renders; the infeasible peak (recorded below) flags the route red.
        if (ordered.Count < nodes.Count)
        {
            var placed = new HashSet<string>(ordered, OIC);
            foreach (var loc in nodes) if (placed.Add(loc)) ordered.Add(loc);
        }

        var index   = new Dictionary<string, int>(OIC);
        for (int i = 0; i < ordered.Count; i++) index[ordered[i]] = i;

        var roles = ordered.Select(n => plan.Roles.GetValueOrDefault(n, "Both")).ToList();
        var stats = ordered.Select(n => plan.Stats.GetValueOrDefault(n)).ToList();
        var edges = new HashSet<(int, int)>();
        foreach (var (src, dst) in kept)
            if (index.TryGetValue(src, out var a) && index.TryGetValue(dst, out var b))
                edges.Add((a, b));

        // Per-stop contract colours: register each contract at its Collect (A) stop only,
        // so the dots accumulate forward as cargo is picked up (see NodeColors).
        var collected = new List<(int, string, string, string)>();
        var breakdown = new List<(int, bool, string, string, string, string, int)>();
        foreach (var e in legs)
        {
            if (OIC.Equals(e.A, e.B)) continue;
            if (index.TryGetValue(e.A, out var ia))
            {
                collected.Add((ia, e.Id, e.Color, e.Reward));
                breakdown.Add((ia, false, e.Id, e.Color, e.ContractName, e.Commodity, e.Scu));
            }
            if (index.TryGetValue(e.B, out var ib))
                breakdown.Add((ib, true, e.Id, e.Color, e.ContractName, e.Commodity, e.Scu));
        }
        var nodeColors     = NodeColors(ordered.Count, collected);
        var nodeBreakdowns = NodeBreakdowns(ordered.Count, breakdown);

        double density = nodes.Count > 0 ? (double)kept.Count / nodes.Count : 0;
        var built = BuildLayout(ordered, roles, edges, ContractsOf(legs), legs.Sum(e => e.Scu),
                                density, RouteKind.Cluster, stats, nodeColors, nodeBreakdowns);
        built.PeakScu = plan.Peak;   // the most cargo held at once — checked against capacity
        return built;
    }

    /// <summary>
    /// Distinct contracts across the given legs, richest first, each carrying its own
    /// stored HUD colour so a contract reads the same colour here as in the accepted
    /// list and cargo planner.
    ///
    /// Grouped by the stable <see cref="ContractInfo.Id"/> — *not* by name + reward —
    /// because Star Citizen reuses generic titles ("Senior Rank - Medium Cargo Haul")
    /// and rewards collide, so two genuinely different contracts can share both. Keying
    /// on the Id keeps each as its own coloured entry that matches its accepted line,
    /// instead of collapsing distinct contracts under one arbitrary colour.
    /// </summary>
    private static List<RouteContract> ContractsOf(IEnumerable<Edge> legs)
    {
        return legs
            .GroupBy(e => e.Id.Length > 0 ? e.Id : $"{e.ContractName}|{e.Reward}")
            .Select(g => new RouteContract
            {
                ContractId = g.First().Id,
                Name       = g.First().ContractName,
                Reward     = g.First().Reward,
                // The leg's A end is the Collect/pickup stop; take the first real one.
                Pickup = g.Select(e => e.A).FirstOrDefault(a => !OIC.Equals(a, "—")) ?? "",
                Color  = g.Select(e => e.Color).FirstOrDefault(c => !string.IsNullOrEmpty(c))
                         ?? "#FFEEEEFF",
                // Every commodity the contract hauls (carried on each leg from the full
                // objective set), with the per-leg delivery commodities as a fallback —
                // raw source for the compact cargo line shown under the name.
                Commodities = g.SelectMany(e => e.AllCommodities)
                               .Concat(g.Select(e => e.Commodity))
                               .Where(s => !string.IsNullOrWhiteSpace(s))
                               .Distinct(OIC).ToList(),
                Deliveries  = g.Select(e => e.B)
                               .Where(b => !string.IsNullOrWhiteSpace(b) && !OIC.Equals(b, "—"))
                               .Distinct(OIC).ToList(),
                // Total cargo for this contract = sum of its delivery-leg amounts.
                Scu = g.Sum(e => e.Scu),
            })
            .OrderByDescending(c => c.RewardValue)
            .ToList();
    }

    /// <summary>
    /// The per-stop contract colours for the coloured dots: a running checklist of the
    /// cargo you'd be carrying. Walking the stops in visit order (node index order), a
    /// contract is added to the carried set at its pickup stop — a Collect or Both node,
    /// supplied here as a (node index, contract) entry keyed on the leg's <em>Collect</em>
    /// end — and then shown at that stop and every stop after it. Nothing is removed, so
    /// each stop's dots are every contract collected at or before it. A pure delivery
    /// stop adds nothing of its own. Contracts are deduplicated by stable Id and the
    /// returned colours are ordered richest contract first, matching the card's list.
    /// </summary>
    private static List<List<string>> NodeColors(
        int n, IEnumerable<(int Node, string Id, string Color, string Reward)> collected)
    {
        // Contracts picked up at each stop (a contract is collected at its pickup node).
        var pickedAt = new List<Dictionary<string, (string Color, long Reward)>>(n);
        for (int i = 0; i < n; i++) pickedAt.Add(new Dictionary<string, (string, long)>());

        foreach (var (node, id, color, reward) in collected)
        {
            if (node < 0 || node >= n || string.IsNullOrEmpty(color)) continue;
            var key = id.Length > 0 ? id : color;
            pickedAt[node][key] = (color, ParseReward(reward));
        }

        // Accumulate forward through the visit order so each stop carries everything
        // picked up so far.
        var result  = new List<List<string>>(n);
        var carried = new Dictionary<string, (string Color, long Reward)>();
        for (int i = 0; i < n; i++)
        {
            foreach (var kv in pickedAt[i]) carried[kv.Key] = kv.Value;
            result.Add(carried.Values.OrderByDescending(v => v.Reward).Select(v => v.Color).ToList());
        }
        return result;
    }

    /// <summary>
    /// Builds each stop's expandable breakdown from the legs touching it: one
    /// <see cref="StopBreakdownLine"/> per (contract, commodity), summing the SCU
    /// collected (the leg's A end) and delivered (its B end) there. A commodity that
    /// is both loaded and dropped at the same stop folds into a single "Both" line.
    /// Unlike <see cref="NodeColors"/> this does <em>not</em> accumulate forward — it's
    /// strictly what you do <em>at</em> the stop.
    /// </summary>
    private static List<List<StopBreakdownLine>> NodeBreakdowns(
        int n, IEnumerable<(int Node, bool Deliver, string Id, string Color, string Name, string Commodity, int Scu)> entries)
    {
        var perNode = new List<Dictionary<(string Key, string Commodity), (string Id, string Color, string Name, int Col, int Del)>>(n);
        for (int i = 0; i < n; i++) perNode.Add(new());

        foreach (var (node, deliver, id, color, name, commodity, scu) in entries)
        {
            if (node < 0 || node >= n) continue;
            var key = (id.Length > 0 ? id : color, commodity);
            perNode[node].TryGetValue(key, out var cur);
            if (string.IsNullOrEmpty(cur.Id))    cur.Id    = id;
            if (string.IsNullOrEmpty(cur.Color)) cur.Color = color;
            if (string.IsNullOrEmpty(cur.Name))  cur.Name  = FirstWord(name);
            if (deliver) cur.Del += scu; else cur.Col += scu;
            perNode[node][key] = cur;
        }

        var result = new List<List<StopBreakdownLine>>(n);
        for (int i = 0; i < n; i++)
            result.Add(perNode[i]
                .Select(kv => new StopBreakdownLine
                {
                    ContractId = kv.Value.Id,
                    Color      = kv.Value.Color,
                    Contract   = kv.Value.Name,
                    Commodity  = kv.Key.Commodity,
                    CollectScu = kv.Value.Col,
                    DeliverScu = kv.Value.Del,
                    Action     = kv.Value.Col > 0 && kv.Value.Del > 0 ? "Both"
                               : kv.Value.Del > 0 ? "Deliver" : "Collect",
                })
                .OrderBy(l => l.Contract, OIC)
                .ThenBy(l => l.Commodity, OIC)
                .ToList());
        return result;
    }

    /// <summary>First space-delimited word of a contract name (enough to find it in the list).</summary>
    private static string FirstWord(string name)
    {
        var t  = (name ?? "").Trim();
        int sp = t.IndexOf(' ');
        return sp > 0 ? t[..sp] : t;
    }

    /// <summary>
    /// Lays out an indexed list of stops (by name) plus directed index-pair edges:
    /// distance-weighted positions (real metres from the system star, scaled so the
    /// farthest reaches the graph radius; unknowns fall back to an even circle),
    /// overlap separation, 1-based node markers, and edge lines.
    /// </summary>
    private static RouteCluster BuildLayout(
        List<string> names,
        List<string> roles,
        HashSet<(int A, int B)> edges,
        List<RouteContract> contracts,
        int totalScu,
        double density,
        RouteKind kind,
        List<(int Collected, int Delivered, int LoadBefore)> stats,
        List<List<string>> nodeColors,
        List<List<StopBreakdownLine>> nodeBreakdowns)
    {
        int n = names.Count;
        double cx = CanvasSize / 2, cy = CanvasSize / 2;

        double maxOffset = 0;
        var off = new (double X, double Y)?[n];
        for (int i = 0; i < n; i++)
            if (Starmap.TryGetPosition(names[i], out var ox, out var oy))
            {
                off[i] = (ox, oy);
                maxOffset = Math.Max(maxOffset, Math.Sqrt(ox * ox + oy * oy));
            }
        double scale = maxOffset > 0 ? GraphRadius / maxOffset : 0;

        var pos = new (double X, double Y)[n];
        for (int i = 0; i < n; i++)
        {
            if (off[i] is { } o)
                pos[i] = (cx + o.X * scale, cy + o.Y * scale);
            else
            {
                double ang = -Math.PI / 2 + 2 * Math.PI * i / Math.Max(1, n);
                pos[i] = (cx + GraphRadius * Math.Cos(ang), cy + GraphRadius * Math.Sin(ang));
            }
        }

        // Same-body stops share almost identical coordinates; nudge overlaps apart.
        Separate(pos);

        var layout = new List<RouteNode>(n);
        for (int i = 0; i < n; i++)
        {
            var (x, y) = pos[i];
            int deg = edges.Count(e => e.A == i || e.B == i);
            var (collected, delivered, loadBefore) = i < stats.Count ? stats[i] : default;
            layout.Add(new RouteNode
            {
                Index      = i + 1,
                Name       = names[i],
                Role       = roles[i],
                Degree     = deg,
                Collected  = collected,
                Delivered  = delivered,
                LoadBefore = loadBefore,
                ContractColors = i < nodeColors.Count ? nodeColors[i] : new(),
                Breakdown  = i < nodeBreakdowns.Count ? nodeBreakdowns[i] : new(),
                CenterX    = x,
                CenterY    = y,
                MarkerLeft = x - NodeRadius,
                MarkerTop  = y - NodeRadius,
                Diameter   = NodeRadius * 2,
            });
        }

        var edgeVis = edges.Select(e => new RouteEdge
        {
            X1 = pos[e.A].X, Y1 = pos[e.A].Y,
            X2 = pos[e.B].X, Y2 = pos[e.B].Y,
        }).ToList();

        return new RouteCluster
        {
            Kind      = kind,
            Density   = density,
            TotalScu  = totalScu,
            Layout    = layout,
            Edges     = edgeVis,
            Contracts = contracts,
        };
    }

    /// <summary>
    /// Removes marker overlap by iterative pairwise relaxation: any two nodes
    /// closer than a marker-diameter (plus <see cref="NodeGap"/>) are pushed
    /// directly apart, half each, repeated until none overlap or we hit the
    /// iteration cap. Positions stay clamped inside the canvas, so the result is
    /// snug but never off-screen. Keeps each node as close to its true bearing as
    /// the no-overlap constraint allows.
    /// </summary>
    private static void Separate((double X, double Y)[] pos)
    {
        int n = pos.Length;
        if (n < 2) return;

        const double minDist = NodeRadius * 2 + NodeGap;
        const double golden  = 2.399963229852;   // spread coincident nodes deterministically

        // Break exact coincidences first so the push direction is well-defined.
        for (int i = 0; i < n; i++)
            pos[i] = (pos[i].X + Math.Cos(i * golden) * 0.01,
                      pos[i].Y + Math.Sin(i * golden) * 0.01);

        // Relax: push every overlapping pair directly apart, half each. No clamping
        // here, so a dense pile fully unstacks instead of jamming against an edge.
        for (int iter = 0; iter < 300; iter++)
        {
            bool moved = false;
            for (int i = 0; i < n; i++)
                for (int j = i + 1; j < n; j++)
                {
                    double dx = pos[j].X - pos[i].X;
                    double dy = pos[j].Y - pos[i].Y;
                    double dist = Math.Sqrt(dx * dx + dy * dy);
                    if (dist >= minDist || dist < 1e-9) continue;

                    double push = (minDist - dist) / 2;
                    double ux = dx / dist, uy = dy / dist;
                    pos[i] = (pos[i].X - ux * push, pos[i].Y - uy * push);
                    pos[j] = (pos[j].X + ux * push, pos[j].Y + uy * push);
                    moved = true;
                }
            if (!moved) break;
        }

        // Fit back onto the canvas. A whole-layout translation preserves every gap,
        // so we only slide the bounding box in when it overhangs an edge; the final
        // clamp is a safety net for the (unrealistic) case of a layout wider than
        // the canvas, which would otherwise have nowhere to go.
        double lo = NodeRadius, hi = CanvasSize - NodeRadius;
        double minX = double.MaxValue, minY = double.MaxValue;
        double maxX = double.MinValue, maxY = double.MinValue;
        foreach (var (x, y) in pos)
        {
            minX = Math.Min(minX, x); maxX = Math.Max(maxX, x);
            minY = Math.Min(minY, y); maxY = Math.Max(maxY, y);
        }

        double sx = OverhangShift(minX, maxX, lo, hi);
        double sy = OverhangShift(minY, maxY, lo, hi);
        for (int i = 0; i < n; i++)
            pos[i] = (Math.Clamp(pos[i].X + sx, lo, hi), Math.Clamp(pos[i].Y + sy, lo, hi));
    }

    /// <summary>How far to slide a 1-D span so it sits inside [lo,hi]; 0 if it already does.</summary>
    private static double OverhangShift(double min, double max, double lo, double hi) =>
        min < lo ? lo - min : max > hi ? hi - max : 0;

    /// <summary>A cluster's visit order, per-stop roles, and the peak cargo load it implies.</summary>
    private sealed class RoutePlan
    {
        public List<string>              Order = new();
        public Dictionary<string, string> Roles = new(OIC);
        public int                       Peak;   // max simultaneous SCU held along Order

        /// <summary>Per-stop SCU figures: collected here, delivered here, and the load
        /// carried on arrival (before delivering). Keyed by stop name.</summary>
        public Dictionary<string, (int Collected, int Delivered, int LoadBefore)> Stats = new(OIC);
    }

    /// <summary>
    /// Plans a cluster's route: the order to visit its stops and the peak
    /// simultaneous cargo load along that order.
    ///
    /// Each leg's cargo is loaded at its Collect stop and unloaded at its Deliver
    /// stop; at every stop we deliver before collecting. Capacity is a *running*
    /// quantity — a delivery frees space the next pickup can reuse — so the route can
    /// haul far more total SCU than the ship holds as long as no single moment
    /// exceeds it. <see cref="Peak"/> is that worst moment, and the caller compares
    /// it (not the summed SCU) against the ship's capacity.
    ///
    /// The walk is greedy and deliver-biased: among the stops that are *reachable*
    /// (every leg delivering there has had its pickup visited) it picks the one with
    /// the smallest load change — deliveries, which free space, sort ahead of pickups —
    /// breaking ties by nearest real distance then name. Reachability pins the lone
    /// source first (it has no incoming legs) and forbids loading at a Both stop before
    /// the chain reaches it, so the order is always a valid Collect → Deliver/Both walk;
    /// on an acyclic graph it never deadlocks before every stop is visited.
    /// </summary>
    private static RoutePlan PlanRoute(List<Edge> legs)
    {
        // Directed legs with SCU summed per (collect, deliver) pair.
        var weight = new Dictionary<(string A, string B), int>(PairComparer);
        var nodes  = new HashSet<string>(OIC);
        var inSet  = new HashSet<string>(OIC);
        var outSet = new HashSet<string>(OIC);
        foreach (var e in legs)
        {
            if (OIC.Equals(e.A, e.B)) continue;
            var key = (e.A, e.B);
            weight[key] = weight.GetValueOrDefault(key) + Math.Max(0, e.Scu);
            nodes.Add(e.A);  nodes.Add(e.B);
            outSet.Add(e.A); inSet.Add(e.B);
        }

        var collectAmt = new Dictionary<string, int>(OIC);
        foreach (var (key, w) in weight)
            collectAmt[key.A] = collectAmt.GetValueOrDefault(key.A) + w;

        // Each stop's pickup origins — the Collect ends of legs that deliver here.
        var inNeighbors = new Dictionary<string, HashSet<string>>(OIC);
        foreach (var key in weight.Keys)
        {
            if (!inNeighbors.TryGetValue(key.B, out var set))
                inNeighbors[key.B] = set = new HashSet<string>(OIC);
            set.Add(key.A);
        }

        var visited   = new HashSet<string>(OIC);
        var delivered = new HashSet<(string, string)>(PairComparer);
        var order     = new List<string>(nodes.Count);
        var plan_Stats = new Dictionary<string, (int, int, int)>(OIC);
        int load = 0, peak = 0;
        string? current = null;

        // A stop is only reachable once every leg delivering there has had its pickup
        // visited (you can't drop cargo you haven't loaded), which on a single-source
        // acyclic graph forces the source first and keeps the walk a valid
        // Collect → Deliver/Both order.
        bool Ready(string s) =>
            !inNeighbors.TryGetValue(s, out var ins) || ins.All(visited.Contains);

        // SCU deliverable at a stop right now: legs ending there whose pickup is done.
        int DeliverNow(string s)
        {
            int sum = 0;
            foreach (var (key, w) in weight)
                if (OIC.Equals(key.B, s) && visited.Contains(key.A) && !delivered.Contains(key))
                    sum += w;
            return sum;
        }

        while (visited.Count < nodes.Count)
        {
            string? pick = null;
            int     pickDelta = int.MaxValue;
            double  pickDist  = double.MaxValue;

            foreach (var s in nodes)
            {
                if (visited.Contains(s)) continue;
                // Not reachable until every leg delivering here has had its pickup visited
                // — this is what pins the lone source first and keeps the order a valid
                // Collect → Deliver/Both walk rather than loading at a Both stop early.
                if (!Ready(s)) continue;
                int deliver = DeliverNow(s);
                int collect = collectAmt.GetValueOrDefault(s);

                int    delta = collect - deliver;      // load change if visited now
                double dist  = Distance(current, s);
                if (delta < pickDelta
                    || (delta == pickDelta && dist < pickDist)
                    || (delta == pickDelta && dist == pickDist && (pick is null || OIC.Compare(s, pick) < 0)))
                {
                    pick = s; pickDelta = delta; pickDist = dist;
                }
            }

            if (pick is null) { peak = int.MaxValue; break; }   // no valid move (cyclic) → infeasible

            // Visit: deliver everything aboard for here, then collect what starts here.
            int loadBefore    = load;
            int deliveredHere = 0;
            foreach (var key in weight.Keys)
                if (OIC.Equals(key.B, pick) && visited.Contains(key.A) && delivered.Add(key))
                {
                    load          -= weight[key];
                    deliveredHere += weight[key];
                }
            int collectedHere = collectAmt.GetValueOrDefault(pick);
            load += collectedHere;
            peak  = Math.Max(peak, load);
            plan_Stats[pick] = (collectedHere, deliveredHere, loadBefore);

            visited.Add(pick);
            order.Add(pick);
            current = pick;
        }

        string RoleOf(string n) =>
            inSet.Contains(n) && outSet.Contains(n) ? "Both"
            : inSet.Contains(n)                     ? "Deliver"
            : outSet.Contains(n)                    ? "Collect"
            : "Both";

        var roles = new Dictionary<string, string>(OIC);
        foreach (var s in order) roles[s] = RoleOf(s);

        return new RoutePlan { Order = order, Roles = roles, Peak = peak, Stats = plan_Stats };
    }

    /// <summary>
    /// True if a route empties its cargo hold at a stop *before* its last — meaning it
    /// isn't one continuous chain but two or more independent trips glued together at a
    /// shared stop. A run of stops is only a real chain while cargo stays aboard: the
    /// moment the hold hits zero the trip is finished, so the next stop (where you'd
    /// arrive carrying nothing) can't be part of the same chain. The hold emptying at
    /// the *final* stop is the normal, correct end of a route, so only an interior zero
    /// counts.
    /// </summary>
    private static bool EmptiesMidRoute(IReadOnlyList<(int Collected, int Delivered)> visits)
    {
        int load = 0;
        for (int i = 0; i < visits.Count; i++)
        {
            load += visits[i].Collected - visits[i].Delivered;
            if (load <= 0 && i < visits.Count - 1) return true;
        }
        return false;
    }

    private static bool EmptiesMidRoute(RoutePlan plan) =>
        EmptiesMidRoute(plan.Order
            .Select(n => { var s = plan.Stats.GetValueOrDefault(n); return (s.Item1, s.Item2); })
            .ToList());

    private static bool EmptiesMidRoute(RouteCluster cluster) =>
        EmptiesMidRoute(cluster.Layout.Select(nd => (nd.Collected, nd.Delivered)).ToList());

    // How many buckets the return distance is quantized into: 0 = the route finishes
    // right back at its start, ProximityBuckets = it ends a whole trip-length away.
    private const int ProximityBuckets = 4;

    /// <summary>
    /// A coarse 0..<see cref="ProximityBuckets"/> score for how close a route's last
    /// delivery sits to its first pickup — 0 means it finishes right back where it
    /// started, the top bucket means it ends a whole trip-length away. Measured as the
    /// start↔end distance relative to the route's own span (its widest stop separation),
    /// so the score is comparable across systems and route sizes. A perfect loop returns
    /// to its origin by construction, so it always scores 0; an unplaceable end scores
    /// worst. Lower is better, so the ranking sorts on it ascending.
    /// </summary>
    private static int ReturnProximityBucket(RouteCluster c)
    {
        if (c.Kind == RouteKind.PerfectLoop) return 0;

        var stops = c.Layout;
        if (stops.Count < 2) return 0;

        double ret = Distance(stops[0].Name, stops[^1].Name);
        if (ret >= double.MaxValue) return ProximityBuckets;   // ends can't be placed → worst

        double span = 0;
        for (int i = 0; i < stops.Count; i++)
            for (int j = i + 1; j < stops.Count; j++)
            {
                double d = Distance(stops[i].Name, stops[j].Name);
                if (d < double.MaxValue) span = Math.Max(span, d);
            }
        if (span <= 0) return ProximityBuckets;

        double ratio = Math.Clamp(ret / span, 0, 1);
        return (int)Math.Round(ratio * ProximityBuckets);
    }

    /// <summary>Straight-line distance between two stops, or +∞ if either position is unknown.</summary>
    private static double Distance(string? a, string? b)
    {
        if (a is not null && b is not null
            && Starmap.TryGetPosition(a, out var ax, out var ay)
            && Starmap.TryGetPosition(b, out var bx, out var by))
        {
            double dx = ax - bx, dy = ay - by;
            return Math.Sqrt(dx * dx + dy * dy);
        }
        return double.MaxValue;
    }

    private static readonly IEqualityComparer<(string, string)> PairComparer = new OrdinalIgnorePair();

    private sealed class OrdinalIgnorePair : IEqualityComparer<(string, string)>
    {
        public bool Equals((string, string) a, (string, string) b) =>
            OIC.Equals(a.Item1, b.Item1) && OIC.Equals(a.Item2, b.Item2);
        public int GetHashCode((string, string) t) =>
            HashCode.Combine(t.Item1.ToUpperInvariant(), t.Item2.ToUpperInvariant());
    }

    /// <summary>
    /// Derives a contract's distinct Collect → Deliver legs, each with the SCU to
    /// haul (the delivery amount). Each delivery is paired with the collect for
    /// the same commodity, falling back to the sole collect location, or "—" when
    /// ambiguous.
    /// </summary>
    private static IEnumerable<(string Collect, string Deliver, int Scu, string Commodity)> LegsFor(
        ContractInfo contract, Func<string?, string> norm)
    {
        var collects = contract.Objectives.Where(o => o.Action == ObjectiveAction.Collect).ToList();
        var delivers = contract.Objectives.Where(o => o.Action == ObjectiveAction.Deliver).ToList();

        var collectLocs = collects
            .Select(o => norm(o.Location))
            .Where(s => s != "—")
            .Distinct(OIC)
            .ToList();

        // Dedup by (collect, deliver, commodity): two delivers of the SAME commodity
        // over the same pickup→dropoff are one leg, but two different commodities sharing
        // that pickup→dropoff are distinct legs and must both survive — otherwise a
        // multi-commodity haul collapses to a single commodity in the stop breakdown.
        // Endpoints are canonical (norm'd), so an ordinal key is enough.
        var seen = new HashSet<(string, string, string)>();

        // Pickups with no delivery (OCR missed it, or a pure fetch): surface each pickup as a
        // dangling Collect node so the stop still shows.
        if (delivers.Count == 0)
        {
            foreach (var cl in collectLocs)
                if (seen.Add((cl, "—", ""))) yield return (cl, "—", 0, "");
            yield break;
        }

        // Collapse a side's objectives to distinct canonical locations, summing the SCU of
        // any that repeat at one place.
        List<(string Loc, int Scu)> Grouped(IEnumerable<ObjectiveInfo> objs) =>
            objs.GroupBy(o => norm(o.Location), OIC)
                .Where(g => g.Key != "—")
                .Select(g => (Loc: g.Key, Scu: g.Sum(o => ParseScu(o.Progress))))
                .ToList();

        string Com(ObjectiveInfo o) => (o.Commodity ?? "").Trim();

        // Pickups grouped by commodity (then location), so a multi-commodity haul pairs
        // like with like.
        var collectsByCom = collects.GroupBy(Com, OIC).ToDictionary(g => g.Key, Grouped, OIC);

        // One commodity's deliveries at a time. The leg shape follows the counts:
        //   • more pickups than drop-offs → a *consolidation* (N pickups feed one delivery),
        //     so every pickup is its own leg carrying its own amount;
        //   • otherwise a *distribution* (one pickup serves N drop-offs), a leg per delivery
        //     carrying the delivery's amount.
        // The old code only ever walked the deliveries, so a consolidation kept just the
        // first pickup and silently dropped the rest (3 pickups → 1 delivery showed 1 stop).
        foreach (var dGroup in delivers.GroupBy(Com, OIC))
        {
            var commodity = dGroup.Key;
            var ds = Grouped(dGroup);
            if (ds.Count == 0) continue;

            var cs = collectsByCom.GetValueOrDefault(commodity) ?? new List<(string Loc, int Scu)>();
            // Commodity didn't line up (OCR variance) but there's a single unambiguous
            // pickup: use it, carrying the delivered total.
            if (cs.Count == 0 && collectLocs.Count == 1)
                cs = new List<(string Loc, int Scu)> { (collectLocs[0], ds.Sum(d => d.Scu)) };

            if (cs.Count == 0)
            {
                // No nameable pickup — keep the delivery as a deliver-only node so it shows.
                foreach (var d in ds)
                    if (seen.Add(("—", d.Loc, commodity))) yield return ("—", d.Loc, d.Scu, commodity);
                continue;
            }

            if (cs.Count >= ds.Count)
                for (int i = 0; i < cs.Count; i++)
                {
                    var dLoc = ds[i % ds.Count].Loc;
                    if (seen.Add((cs[i].Loc, dLoc, commodity)))
                        yield return (cs[i].Loc, dLoc, cs[i].Scu, commodity);
                }
            else
                for (int j = 0; j < ds.Count; j++)
                {
                    var cLoc = cs[j % cs.Count].Loc;
                    if (seen.Add((cLoc, ds[j].Loc, commodity)))
                        yield return (cLoc, ds[j].Loc, ds[j].Scu, commodity);
                }
        }
    }

    /// <summary>Parses the total from a progress string like "0/63" → 63.</summary>
    private static int ParseScu(string progress)
    {
        var parts = (progress ?? "").Split('/');
        return parts.Length == 2 && int.TryParse(parts[1], out var total) ? total : 0;
    }

    /// <summary>
    /// Maps each location to its longest known form so OCR-truncated variants of
    /// one place collapse together. Mirrors AcceptedContractStore's normalization.
    /// </summary>
    private static Dictionary<string, string> BuildLocationMap(IEnumerable<string> raw)
    {
        var locations = raw
            .Select(l => (l ?? "").Trim())
            .Where(l => l.Length > 0)
            .Distinct(OIC)
            .OrderByDescending(l => l.Length)
            .ToList();

        var map = new Dictionary<string, string>(OIC);
        foreach (var loc in locations)
        {
            if (map.ContainsKey(loc)) continue;
            foreach (var other in locations)
            {
                if (map.ContainsKey(other)) continue;
                if (loc.StartsWith(other, StringComparison.OrdinalIgnoreCase))
                    map[other] = loc;
            }
            map.TryAdd(loc, loc);
        }
        return map;
    }
}
