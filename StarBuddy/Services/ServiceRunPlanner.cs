namespace StarBuddy.Services;

using StarBuddy.Models;

/// <summary>
/// Plans one concrete delivery run that services a fixed set of contracts (the
/// player's <i>accepted</i> contracts), for a given ship capacity — the inverse of
/// <see cref="RouteFinder"/>, which discovers good clusters from the explored pool.
///
/// This is a deliberately <b>separate, self-contained</b> feature: it shares no planning
/// code with <see cref="RouteFinder"/> (only the read-only <see cref="Starmap"/> service
/// and the <see cref="RouteCluster"/> display model), so changes here can never regress
/// the Route Finder and vice-versa. The small pure helpers it needs (leg derivation,
/// OCR-location normalisation, distance, graph layout) are duplicated locally on purpose,
/// mirroring how <c>BuildLocationMap</c> is already duplicated across the codebase.
///
/// Cargo management — the point of the feature — allows a location to be visited more
/// than once. When a pickup holds more cargo than the hold can take, it loads what fits
/// and keeps delivering; once the hold has dropped to at most half the ship's capacity
/// (at least half freed), it <b>backtracks</b> to that pickup to load the rest. The
/// simulation only ever loads what fits, so the run never exceeds capacity by construction.
/// </summary>
public static class ServiceRunPlanner
{
    // Graph-canvas geometry. Kept in sync with the 300×300 canvas in OverlayWindow.xaml
    // (the same constants RouteFinder uses — the chain panel draws both).
    private const double CanvasSize  = 300;
    private const double NodeRadius  = 11;
    private const double GraphRadius = 116;
    private const double NodeGap     = 2;

    private static readonly StringComparer OIC = StringComparer.OrdinalIgnoreCase;

    /// <summary>A single contract delivery leg (pickup → drop-off) and its running cargo state.</summary>
    private sealed class Leg
    {
        public string A = "", B = "";          // collect, deliver (canonical stop names)
        public string Id = "", ContractName = "", Reward = "", Color = "", Commodity = "";
        public int    Scu;                      // total cargo to haul on this leg
        public int    Remaining;                // still to load at A (starts = Scu)
        public int    Loaded;                   // aboard right now, headed to B
    }

    /// <summary>One arrival at a stop, in visit order — the unit a <see cref="RouteNode"/> is built from.</summary>
    private sealed class Visit
    {
        public string Name = "";
        public int    Collected, Delivered, LoadBefore;
        public string Role = "Both";
        public List<string> Colors = new();    // carried-contract colours, richest first
        public List<StopBreakdownLine> Breakdown = new();  // per-contract/commodity detail
    }

    /// <summary>
    /// Plans the run, or null when no accepted contract is routeable. Every routeable
    /// contract is kept (no capacity-based dropping); oversized pickups are split across
    /// revisits instead. When <paramref name="start"/> is given and is one of the run's
    /// pickup locations, the run is forced to begin there (see <see cref="Simulate"/>);
    /// otherwise it's ignored and the planner chooses the start as usual.
    /// </summary>
    public static RouteCluster? Plan(IEnumerable<ContractInfo> contracts, int maxScu, string? start = null)
    {
        var named = contracts.Where(c => !c.IsEmpty).ToList();
        var list  = named.Where(c => c.IsRouteable).ToList();

        foreach (var c in named.Where(c => !c.IsRouteable))
            Logger.Info($"ServiceRun: skipping unidentifiable contract '{c.Title}' " +
                        $"(missing {string.Join("/", c.MissingIdentifiers)})");

        var legs = BuildLegs(list);
        if (legs.Count == 0) return null;
        if (maxScu <= 0) maxScu = 1;   // guard against a 0-capacity divide/lock

        // Resolve the requested start to a canonical stop name so it matches leg
        // endpoints (which are already canonicalised in BuildLegs).
        var startStop = string.IsNullOrWhiteSpace(start) ? null
                      : Starmap.ResolveName(start)?.Name ?? start.Trim();

        var visits = Simulate(legs, maxScu, startStop, out int peak);

        var cluster = Assemble(visits, legs, maxScu, peak);
        Logger.Info($"ServiceRun: planned {visits.Count} stop(s) for {list.Count} contract(s) " +
                    $"({cluster.TotalScu:N0} SCU total, peak {peak} of {maxScu})");
        return cluster;
    }

    // ── Leg derivation ────────────────────────────────────────────────────

    /// <summary>
    /// Turns each contract into its distinct Collect → Deliver legs, normalising every
    /// location to its canonical starmap name (OCR-truncated variants collapsed to their
    /// longest seen form, then resolved). Mirrors <see cref="RouteFinder"/>'s leg build.
    /// </summary>
    private static List<Leg> BuildLegs(List<ContractInfo> list)
    {
        var locMap = BuildLocationMap(list.SelectMany(c => c.Objectives).Select(o => o.Location));
        string Norm(string? loc)
        {
            var key = (loc ?? "").Trim();
            if (key.Length == 0) return "—";
            var canonical = locMap.GetValueOrDefault(key, key);
            return Starmap.ResolveName(canonical)?.Name ?? canonical;
        }

        var legs = new List<Leg>();
        foreach (var contract in list)
        {
            var name   = string.IsNullOrWhiteSpace(contract.Title) ? "(untitled)" : contract.Title.Trim();
            var id     = contract.Id.ToString();
            var reward = contract.Reward ?? "";
            var color  = contract.Color ?? "";
            foreach (var (a, b, scu, commodity) in LegsFor(contract, Norm))
            {
                if (a == "—" || b == "—" || OIC.Equals(a, b)) continue;
                legs.Add(new Leg
                {
                    A = a, B = b, Id = id, ContractName = name, Reward = reward,
                    Color = color, Commodity = commodity, Scu = Math.Max(0, scu), Remaining = Math.Max(0, scu),
                });
            }
        }
        return legs;
    }

    /// <summary>
    /// Derives a contract's distinct Collect → Deliver legs, each with the SCU to haul and
    /// its commodity. The leg shape follows the objective counts within a commodity: more
    /// pickups than drop-offs is a <i>consolidation</i> (N pickups feed one delivery), so
    /// each pickup is its own leg carrying its own amount; otherwise a <i>distribution</i>
    /// (one pickup serves N drop-offs), a leg per delivery carrying the delivery amount.
    /// A delivery whose commodity didn't line up falls back to the contract's sole pickup.
    /// (Local copy of RouteFinder's LegsFor — kept independent on purpose; fix both together.)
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

        // Dedup by (collect, deliver, commodity); endpoints are canonical, so an ordinal key
        // is enough.
        var seen = new HashSet<(string, string, string)>();

        // Pickups with no delivery (OCR missed it, or a pure fetch): surface each pickup as a
        // dangling Collect node so the stop still shows.
        if (delivers.Count == 0)
        {
            foreach (var cl in collectLocs)
                if (seen.Add((cl, "—", ""))) yield return (cl, "—", 0, "");
            yield break;
        }

        // Collapse a side's objectives to distinct canonical locations, summing repeats.
        List<(string Loc, int Scu)> Grouped(IEnumerable<ObjectiveInfo> objs) =>
            objs.GroupBy(o => norm(o.Location), OIC)
                .Where(g => g.Key != "—")
                .Select(g => (Loc: g.Key, Scu: g.Sum(o => ParseScu(o.Progress))))
                .ToList();

        string Com(ObjectiveInfo o) => (o.Commodity ?? "").Trim();

        var collectsByCom = collects.GroupBy(Com, OIC).ToDictionary(g => g.Key, Grouped, OIC);

        // One commodity's deliveries at a time. Walking the deliveries alone (the old code)
        // kept only the first pickup of a consolidation and dropped the rest, so a
        // "3 pickups → 1 delivery" haul showed a single pickup stop.
        foreach (var dGroup in delivers.GroupBy(Com, OIC))
        {
            var commodity = dGroup.Key;
            var ds = Grouped(dGroup);
            if (ds.Count == 0) continue;

            var cs = collectsByCom.GetValueOrDefault(commodity) ?? new List<(string Loc, int Scu)>();
            if (cs.Count == 0 && collectLocs.Count == 1)
                cs = new List<(string Loc, int Scu)> { (collectLocs[0], ds.Sum(d => d.Scu)) };

            if (cs.Count == 0)
            {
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

    // ── The capacity-aware split simulation ───────────────────────────────

    /// <summary>
    /// Walks a feasible service run, allowing revisits to split oversized pickups. At each
    /// stop it delivers everything aboard for there, then loads as much as fits; it travels
    /// deliver-first (frees space), nearest next. A partially-collected pickup is only
    /// returned to once the hold has dropped to ≤50% capacity (the user's rule). Cargo-less
    /// legs (an unread amount) and any unvisited endpoints are appended so every contract's
    /// stops still show.
    ///
    /// When <paramref name="start"/> names one of the cargo pickups, the first stop is
    /// pinned to it (the player is already there, so the run begins where they stand);
    /// otherwise the start is chosen by the usual deliver-first/nearest rule.
    /// </summary>
    private static List<Visit> Simulate(List<Leg> legs, int maxScu, string? start, out int peak)
    {
        var cargo = legs.Where(l => l.Scu > 0).ToList();
        var locs  = legs.SelectMany(l => new[] { l.A, l.B }).Distinct(OIC).ToList();

        // Only force the start when it's an actual pickup in this run; otherwise the
        // player's location is irrelevant to where the cargo walk must begin.
        var forcedStart = start is not null && cargo.Any(l => OIC.Equals(l.A, start)) ? start : null;

        var visits  = new List<Visit>();
        var started = new HashSet<string>(OIC);   // sources we've already loaded something from
        var carried = new Dictionary<string, (string Color, long Reward)>();  // accumulated, richest-first
        int load = 0;
        peak = 0;
        string? current = null;

        int DeliverableAt(string l) => cargo.Where(g => OIC.Equals(g.B, l) && g.Loaded > 0).Sum(g => g.Loaded);
        int RemainingAt (string l) => cargo.Where(g => OIC.Equals(g.A, l) && g.Remaining > 0).Sum(g => g.Remaining);

        int guard = cargo.Sum(l => l.Scu / maxScu + 2) + locs.Count + 16;   // generous upper bound on stops

        while (cargo.Any(l => l.Remaining > 0 || l.Loaded > 0) && guard-- > 0)
        {
            string? pick = null;
            int     pickCat = int.MaxValue;
            double  pickDist = double.MaxValue;

            foreach (var l in locs)
            {
                int deliverable = DeliverableAt(l);
                int remaining   = RemainingAt(l);
                bool isReturn   = started.Contains(l) && remaining > 0;
                bool canCollect = remaining > 0 && load < maxScu
                                  && (!isReturn || load <= maxScu / 2);   // 50% gate on returns only
                if (deliverable == 0 && !canCollect) continue;            // nothing to do here

                int    cat  = deliverable > 0 ? 0 : 1;                    // deliver-biased

                // Pin the very first stop to the player's current location when it's a
                // pickup here: rank it ahead of every other candidate so the run starts
                // where they stand. Only the opening stop is forced; the rest follow the
                // normal deliver-first/nearest order.
                if (forcedStart is not null && visits.Count == 0 && canCollect && OIC.Equals(l, forcedStart))
                    cat = -1;

                double dist = Distance(current, l);
                if (cat < pickCat
                    || (cat == pickCat && dist < pickDist)
                    || (cat == pickCat && dist == pickDist && (pick is null || OIC.Compare(l, pick) < 0)))
                {
                    pick = l; pickCat = cat; pickDist = dist;
                }
            }

            if (pick is null) break;   // nothing eligible — surface what we have

            int loadBefore = load, deliveredHere = 0, collectedHere = 0;
            var bd = new Dictionary<(string Key, string Commodity), (string Id, string Color, string Name, int Col, int Del)>();
            foreach (var g in cargo.Where(g => OIC.Equals(g.B, pick) && g.Loaded > 0))
            {
                deliveredHere += g.Loaded; AddBreakdown(bd, g, deliver: true, g.Loaded); load -= g.Loaded; g.Loaded = 0;
            }
            foreach (var g in cargo.Where(g => OIC.Equals(g.A, pick) && g.Remaining > 0))
            {
                int space = maxScu - load;
                if (space <= 0) break;
                int take = Math.Min(g.Remaining, space);
                if (take <= 0) continue;
                g.Loaded += take; g.Remaining -= take; load += take; collectedHere += take;
                AddBreakdown(bd, g, deliver: false, take);
                started.Add(pick);
                if (!string.IsNullOrEmpty(g.Color))
                    carried[g.Id.Length > 0 ? g.Id : g.Color] = (g.Color, ParseReward(g.Reward));
            }

            if (deliveredHere == 0 && collectedHere == 0) break;   // no progress (shouldn't happen) — stop
            peak = Math.Max(peak, load);
            visits.Add(new Visit
            {
                Name = pick, Collected = collectedHere, Delivered = deliveredHere, LoadBefore = loadBefore,
                Role = collectedHere > 0 && deliveredHere > 0 ? "Both"
                     : collectedHere > 0 ? "Collect" : "Deliver",
                Colors = carried.Values.OrderByDescending(v => v.Reward).Select(v => v.Color).ToList(),
                Breakdown = BuildBreakdown(bd),
            });
            current = pick;
        }

        AppendUnvisited(legs, visits, carried);
        return visits;
    }

    /// <summary>
    /// Appends informational stops for any leg endpoint the cargo walk never reached —
    /// legs with an unread amount (0 SCU), or a contract whose location wasn't otherwise
    /// touched — so every accepted contract's pickup/drop still appears on the itinerary.
    /// </summary>
    private static void AppendUnvisited(List<Leg> legs, List<Visit> visits,
                                        Dictionary<string, (string Color, long Reward)> carried)
    {
        var visited = new HashSet<string>(visits.Select(v => v.Name), OIC);
        void Add(string name, string role, Leg leg)
        {
            if (string.IsNullOrEmpty(name) || name == "—" || !visited.Add(name)) return;
            if (!string.IsNullOrEmpty(leg.Color))
                carried[leg.Id.Length > 0 ? leg.Id : leg.Color] = (leg.Color, ParseReward(leg.Reward));
            visits.Add(new Visit
            {
                Name = name, Role = role,
                Colors = carried.Values.OrderByDescending(v => v.Reward).Select(v => v.Color).ToList(),
            });
        }

        foreach (var leg in legs)
        {
            Add(leg.A, "Collect", leg);
            Add(leg.B, "Deliver", leg);
        }
    }

    // ── Assembly into a RouteCluster the chain panel can render ────────────

    private static RouteCluster Assemble(List<Visit> visits, List<Leg> legs, int maxScu, int peak)
    {
        var edges = new HashSet<(int, int)>();
        for (int i = 0; i < visits.Count - 1; i++) edges.Add((i, i + 1));   // the actual travel path

        int totalScu = legs.Sum(l => l.Scu);
        double density = visits.Count > 0 ? (double)edges.Count / visits.Count : 0;

        var cluster = BuildLayout(visits, edges, totalScu, density);
        cluster.Kind         = RouteKind.Cluster;
        cluster.IsServiceRun = true;
        cluster.MaxScu       = maxScu;
        cluster.PeakScu      = peak;
        cluster.Contracts    = ContractsOf(legs);
        return cluster;
    }

    /// <summary>
    /// Distinct contracts across the legs, richest first, grouped by stable Id (so the
    /// game's reused generic titles don't collapse two different contracts). Mirrors
    /// RouteFinder's ContractsOf.
    /// </summary>
    private static List<RouteContract> ContractsOf(List<Leg> legs)
    {
        return legs
            .GroupBy(e => e.Id.Length > 0 ? e.Id : $"{e.ContractName}|{e.Reward}")
            .Select(g => new RouteContract
            {
                ContractId  = g.First().Id,
                Name        = g.First().ContractName,
                Reward      = g.First().Reward,
                Pickup      = g.Select(e => e.A).FirstOrDefault(a => !OIC.Equals(a, "—")) ?? "",
                Color       = g.Select(e => e.Color).FirstOrDefault(c => !string.IsNullOrEmpty(c)) ?? "#FFEEEEFF",
                Commodities = g.Select(e => e.Commodity).Where(s => !string.IsNullOrWhiteSpace(s)).Distinct(OIC).ToList(),
                Deliveries  = g.Select(e => e.B).Where(b => !string.IsNullOrWhiteSpace(b) && !OIC.Equals(b, "—")).Distinct(OIC).ToList(),
                Scu         = g.Sum(e => e.Scu),
            })
            .OrderByDescending(c => c.RewardValue)
            .ToList();
    }

    /// <summary>
    /// Lays out the ordered visits (distance-weighted positions, overlap separation,
    /// 1-based markers, edge lines) into a RouteCluster. A duplicated-location revisit
    /// shares the same star position, so <see cref="Separate"/> nudges the two markers
    /// apart. Local copy of RouteFinder's layout math.
    /// </summary>
    private static RouteCluster BuildLayout(List<Visit> visits, HashSet<(int A, int B)> edges,
                                            int totalScu, double density)
    {
        int n = visits.Count;
        double cx = CanvasSize / 2, cy = CanvasSize / 2;

        double maxOffset = 0;
        var off = new (double X, double Y)?[n];
        for (int i = 0; i < n; i++)
            if (Starmap.TryGetPosition(visits[i].Name, out var ox, out var oy))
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
        Separate(pos);

        var layout = new List<RouteNode>(n);
        for (int i = 0; i < n; i++)
        {
            var (x, y) = pos[i];
            var v = visits[i];
            layout.Add(new RouteNode
            {
                Index          = i + 1,
                Name           = v.Name,
                Role           = v.Role,
                Degree         = edges.Count(e => e.A == i || e.B == i),
                Collected      = v.Collected,
                Delivered      = v.Delivered,
                LoadBefore     = v.LoadBefore,
                ContractColors = v.Colors,
                Breakdown      = v.Breakdown,
                CenterX        = x,
                CenterY        = y,
                MarkerLeft     = x - NodeRadius,
                MarkerTop      = y - NodeRadius,
                Diameter       = NodeRadius * 2,
            });
        }

        var edgeVis = edges.Select(e => new RouteEdge
        {
            X1 = pos[e.A].X, Y1 = pos[e.A].Y,
            X2 = pos[e.B].X, Y2 = pos[e.B].Y,
        }).ToList();

        return new RouteCluster { Density = density, TotalScu = totalScu, Layout = layout, Edges = edgeVis };
    }

    /// <summary>Pushes overlapping markers apart by iterative pairwise relaxation, then
    /// slides the whole layout back inside the canvas. Local copy of RouteFinder.Separate.</summary>
    private static void Separate((double X, double Y)[] pos)
    {
        int n = pos.Length;
        if (n < 2) return;

        const double minDist = NodeRadius * 2 + NodeGap;
        const double golden  = 2.399963229852;

        for (int i = 0; i < n; i++)
            pos[i] = (pos[i].X + Math.Cos(i * golden) * 0.01,
                      pos[i].Y + Math.Sin(i * golden) * 0.01);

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

    private static double OverhangShift(double min, double max, double lo, double hi) =>
        min < lo ? lo - min : max > hi ? hi - max : 0;

    // ── Per-stop breakdown accumulation ───────────────────────────────────

    /// <summary>Folds one load/drop of a leg into the stop's per-(contract, commodity)
    /// breakdown tally — summing the collected or delivered SCU.</summary>
    private static void AddBreakdown(
        Dictionary<(string Key, string Commodity), (string Id, string Color, string Name, int Col, int Del)> bd,
        Leg g, bool deliver, int scu)
    {
        var key = (g.Id.Length > 0 ? g.Id : g.Color, g.Commodity ?? "");
        bd.TryGetValue(key, out var cur);
        if (string.IsNullOrEmpty(cur.Id))    cur.Id    = g.Id;
        if (string.IsNullOrEmpty(cur.Color)) cur.Color = g.Color;
        if (string.IsNullOrEmpty(cur.Name))  cur.Name  = FirstWord(g.ContractName);
        if (deliver) cur.Del += scu; else cur.Col += scu;
        bd[key] = cur;
    }

    /// <summary>Turns the accumulated tally into ordered breakdown lines (a commodity both
    /// loaded and dropped here folds into a single "Both" line).</summary>
    private static List<StopBreakdownLine> BuildBreakdown(
        Dictionary<(string Key, string Commodity), (string Id, string Color, string Name, int Col, int Del)> bd) =>
        bd.Select(kv => new StopBreakdownLine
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
        .ToList();

    /// <summary>First space-delimited word of a contract name.</summary>
    private static string FirstWord(string name)
    {
        var t  = (name ?? "").Trim();
        int sp = t.IndexOf(' ');
        return sp > 0 ? t[..sp] : t;
    }

    // ── Small pure helpers (local copies) ─────────────────────────────────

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

    /// <summary>Parses the total from a progress string like "0/63" → 63.</summary>
    private static int ParseScu(string progress)
    {
        var parts = (progress ?? "").Split('/');
        return parts.Length == 2 && int.TryParse(parts[1], out var total) ? total : 0;
    }

    /// <summary>Parses a reward string like "84,000" into 84000.</summary>
    private static long ParseReward(string reward)
    {
        var digits = new string((reward ?? "").Where(char.IsDigit).ToArray());
        return long.TryParse(digits, out var v) ? v : 0;
    }

    /// <summary>Maps each location to its longest known form so OCR-truncated variants of
    /// one place collapse together. Mirrors RouteFinder/AcceptedContractStore.</summary>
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
