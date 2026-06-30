namespace StarBuddy.Models;

using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Linq;
using System.Text.RegularExpressions;
using System.Windows;
using System.Windows.Media;
using StarBuddy.Services;

/// <summary>
/// The "universe" (spatial) view of every stored contract: each contract's pickup and
/// delivery stops laid out at their real star-map positions, with the legs (lines) and
/// the stop rings drawn in the contract's own colour. Overlapping contracts that share
/// a destination stack as concentric rings; hovering either the map geometry or the
/// right-hand list raises that contract's layer to the top (see
/// <see cref="UniverseContract.IsHighlighted"/>).
///
/// Coordinates are metres from each system's star (the origin). Star Citizen positions
/// are <em>per system</em>, so multiple systems would all pile onto the origin — to avoid
/// that, each system present gets its own vertical band on the canvas, scaled to fit.
/// Contracts are intra-system in practice, so a contract's legs stay inside one band.
///
/// The logical canvas size (<see cref="CanvasW"/>×<see cref="CanvasH"/>) is hard-coded to
/// match the Viewbox host in <c>OverlayWindow.xaml</c> — keep the two in sync.
/// </summary>
public sealed class UniverseMap
{
    /// <summary>Logical canvas the layout is computed into; a Viewbox scales it to fit.</summary>
    public const double CanvasW   = 1100;
    public const double CanvasH   = 760;
    private const double NodeBase = 13;   // base ring diameter for a stop
    private const double RingStep = 5;    // extra diameter per extra contract sharing a stop
    private const double Pad      = 52;   // inset from the band edges
    private const double LabelPad = 16;   // extra bottom inset so labels don't clip

    public List<UniverseContract> Contracts { get; init; } = new();
    public List<UniverseLabel>    Labels    { get; init; } = new();

    /// <summary>
    /// Builds the spatial layout from the given contracts. Each contract's objective
    /// locations are resolved to real star-map points; contracts with no resolvable stop
    /// are skipped. Stops are positioned per-system and shared stops stack as concentric
    /// rings (richest contract innermost). Returns an empty map when nothing resolves.
    /// </summary>
    public static UniverseMap Build(IEnumerable<ContractInfo> contracts)
    {
        var oic = StringComparer.OrdinalIgnoreCase;

        // Resolve each contract's distinct stops (canonical map points), each stop's role
        // (does the contract Collect, Deliver, or Both here?), and its legs.
        var prepared = new List<(ContractInfo C, List<Starmap.Location> Stops,
                                 Dictionary<string, (bool Col, bool Del)> Roles,
                                 List<(string A, string B)> Legs)>();
        foreach (var c in contracts)
        {
            if (c.IsEmpty) continue;
            var stops = new List<Starmap.Location>();
            var seen  = new HashSet<string>(oic);
            var roles = new Dictionary<string, (bool Col, bool Del)>(oic);
            foreach (var o in c.Objectives)
            {
                var loc = Starmap.ResolveName(o.Location);
                if (loc is null) continue;
                if (seen.Add(loc.Name)) stops.Add(loc);
                var cur = roles.TryGetValue(loc.Name, out var v) ? v : (Col: false, Del: false);
                if (o.Action == ObjectiveAction.Collect) cur.Col = true; else cur.Del = true;
                roles[loc.Name] = cur;
            }
            if (stops.Count == 0) continue;
            prepared.Add((c, stops, roles, RouteFinder.ContractLegs(c)));
        }
        if (prepared.Count == 0) return new UniverseMap();

        // Every distinct stop, grouped by system into canvas bands.
        var allStops = prepared.SelectMany(p => p.Stops)
            .GroupBy(s => s.Name, oic)
            .Select(g => g.First())
            .ToList();
        var systems = allStops.Select(s => s.System).Distinct().OrderBy(s => s).ToList();

        // stop name → its canvas centre.
        var pos    = new Dictionary<string, (double X, double Y)>(oic);
        var labels = new List<UniverseLabel>();
        double colW = CanvasW / systems.Count;
        for (int i = 0; i < systems.Count; i++)
        {
            var pts  = allStops.Where(s => oic.Equals(s.System, systems[i])).ToList();
            double minX = pts.Min(s => s.X), maxX = pts.Max(s => s.X);
            double minY = pts.Min(s => s.Y), maxY = pts.Max(s => s.Y);
            double rx = i * colW + Pad, ry = Pad;
            double rw = colW - 2 * Pad, rh = CanvasH - 2 * Pad - LabelPad;

            foreach (var s in pts)
            {
                // Normalise into the band; centre a degenerate (single-point) axis. Flip Y
                // so "up" in space reads as up on screen.
                double nx = maxX > minX ? (s.X - minX) / (maxX - minX) : 0.5;
                double ny = maxY > minY ? (s.Y - minY) / (maxY - minY) : 0.5;
                double cx = rx + nx * rw;
                double cy = ry + (1 - ny) * rh;
                pos[s.Name] = (cx, cy);
                labels.Add(new UniverseLabel { Left = cx, Top = cy, Text = ShortName(s.Name) });
            }
        }

        // Build a layer per contract, richest first so the most valuable haul's ring sits
        // innermost (smallest) where stops are shared.
        var occ    = new Dictionary<string, int>(oic);   // per-stop stacking index
        var result = new List<UniverseContract>();
        foreach (var (c, stops, roles, legs) in prepared.OrderByDescending(p => p.C.RewardValue))
        {
            var brush = MakeBrush(c.Color);
            var uc = new UniverseContract
            {
                ContractId  = c.Id.ToString(),
                Name        = string.IsNullOrWhiteSpace(c.Title) ? "(untitled)" : c.Title.Trim(),
                RewardValue = c.RewardValue,
                Scu         = c.DeliverObjectives.Sum(o => o.TotalAmount),
                Commodities = c.Objectives.Select(o => (o.Commodity ?? "").Trim())
                                          .Where(s => s.Length > 0).Distinct(oic).ToList(),
                Stroke      = brush,
            };

            foreach (var s in stops)
            {
                if (!pos.TryGetValue(s.Name, out var p)) continue;
                int k = occ.TryGetValue(s.Name, out var v) ? v : 0;
                occ[s.Name] = k + 1;
                double d = NodeBase + k * RingStep;
                var rr = roles.TryGetValue(s.Name, out var rv) ? rv : (Col: true, Del: false);
                string role = rr.Col && rr.Del ? "Both" : rr.Del ? "Deliver" : "Collect";
                uc.Nodes.Add(new UniverseNode
                {
                    Name = s.Name, Diameter = d, Left = p.X - d / 2, Top = p.Y - d / 2,
                    Stroke = brush, Role = role,
                    RoleBrush = RoleBrushFor(role), RoleFill = RoleFillFor(role),
                });
            }
            foreach (var (a, b) in legs)
                if (pos.TryGetValue(a, out var pa) && pos.TryGetValue(b, out var pb))
                    uc.Segments.Add(new UniverseSegment { X1 = pa.X, Y1 = pa.Y, X2 = pb.X, Y2 = pb.Y, Stroke = brush });

            if (uc.Nodes.Count > 0 || uc.Segments.Count > 0) result.Add(uc);
        }

        // Distinct labels (one per stop, even when many contracts share it).
        var seenLbl = new HashSet<string>(oic);
        var distinctLabels = labels.Where(l => seenLbl.Add(l.Text)).ToList();

        // Spread overlapping labels radially around their points so the default
        // (nothing-hovered) view doesn't pile text on text.
        PlaceLabels(distinctLabels);

        return new UniverseMap { Contracts = result, Labels = distinctLabels };
    }

    // Candidate directions to fan a label out around its point, priority order: to the
    // right and slightly up first (the natural reading spot), then around the compass.
    private static readonly (double Dx, double Dy)[] LabelDirs =
    {
        ( 1, -0.55), ( 1, 0), ( 1, 0.55),
        ( 0, -1),            ( 0, 1),
        (-1, -0.55), (-1, 0), (-1, 0.55),
    };
    private static readonly double[] LabelRadii = { 14, 26, 40, 56, 74 };

    /// <summary>
    /// Greedy radial label placement. Each label's <see cref="UniverseLabel.Left"/>/<c>Top</c>
    /// arrive as its point centre; this rewrites them to a box position that avoids the boxes
    /// already placed, trying increasing radii and the compass directions in
    /// <see cref="LabelDirs"/>. Falls back to the least-overlapping slot when every candidate
    /// collides. Box sizes are estimated from the text (Consolas ~6.8px/char).
    /// </summary>
    private static void PlaceLabels(List<UniverseLabel> labels)
    {
        var placed = new List<Rect>();
        foreach (var l in labels)
        {
            double px = l.Left, py = l.Top;                 // the stop centre
            double w = l.Text.Length * 6.8 + 10, h = 16;

            Rect best = new(px + 8, py - 8, w, h);
            double bestPen = double.MaxValue;
            bool found = false;

            foreach (var r in LabelRadii)
            {
                foreach (var (dx, dy) in LabelDirs)
                {
                    double len = System.Math.Sqrt(dx * dx + dy * dy);
                    double cx  = px + dx / len * (r + w / 2);   // push the box clear of the point
                    double cy  = py + dy / len * (r + h / 2);
                    var rect   = new Rect(cx - w / 2, cy - h / 2, w, h);

                    double pen = 0;
                    foreach (var p in placed)
                    {
                        var ix = Rect.Intersect(rect, p);
                        if (!ix.IsEmpty) pen += ix.Width * ix.Height;
                    }
                    if (pen <= 0) { best = rect; found = true; break; }
                    if (pen < bestPen) { bestPen = pen; best = rect; }
                }
                if (found) break;
            }

            placed.Add(best);
            l.Left = best.X;
            l.Top  = best.Y;
        }
    }

    // A Lagrange-point name leads with a code ("ARC-L1", "MIC-L2"); on the map that code
    // alone identifies the stop, so the rest of the canonical name is dropped.
    private static readonly Regex LagrangeCode = new(@"^[A-Z]{3}-[A-Z0-9]{2}", RegexOptions.Compiled);

    /// <summary>The map-display form of a stop name: just the Lagrange code when the name is
    /// code-prefixed ("ARC-L1 Wide Forest Station" → "ARC-L1"), otherwise the name unchanged.</summary>
    public static string ShortName(string? name)
    {
        var m = LagrangeCode.Match(name ?? "");
        return m.Success ? m.Value : (name ?? "");
    }

    // Role palette for the stop rings on hover — vivid Collect/Deliver/Both, matching the
    // blue/gold/green roles used on the route graph.
    private static readonly Brush CollectBrush = MakeBrush("#FF4AA3FF");   // blue
    private static readonly Brush DeliverBrush = MakeBrush("#FFFFC24A");   // gold
    private static readonly Brush BothBrush    = MakeBrush("#FF44FF88");   // green

    // Semi-transparent fills so the ring centres take the role colour on hover while
    // still letting an overlapping ring show through.
    private static readonly Brush CollectFill = MakeBrush("#994AA3FF");
    private static readonly Brush DeliverFill = MakeBrush("#99FFC24A");
    private static readonly Brush BothFill     = MakeBrush("#9944FF88");

    private static Brush RoleBrushFor(string role) =>
        role switch { "Both" => BothBrush, "Deliver" => DeliverBrush, _ => CollectBrush };

    private static Brush RoleFillFor(string role) =>
        role switch { "Both" => BothFill, "Deliver" => DeliverFill, _ => CollectFill };

    private static Brush MakeBrush(string? hex)
    {
        try
        {
            var b = (SolidColorBrush)new BrushConverter()
                .ConvertFromString(string.IsNullOrWhiteSpace(hex) ? "#FFEEEEFF" : hex)!;
            b.Freeze();
            return b;
        }
        catch
        {
            var b = new SolidColorBrush(Color.FromRgb(0xEE, 0xEE, 0xFF));
            b.Freeze();
            return b;
        }
    }
}

/// <summary>
/// One contract as a map layer (its lines + stop rings) and a right-hand list row. The
/// same instance backs both views, so <see cref="IsHighlighted"/> — set by hovering either
/// — lights up the map (glow + float to top) and the list row together.
/// </summary>
public sealed class UniverseContract : INotifyPropertyChanged
{
    public string ContractId { get; init; } = "";
    public string Name       { get; init; } = "";
    public long   RewardValue { get; init; }
    public int    Scu        { get; init; }
    public List<string> Commodities { get; init; } = new();

    /// <summary>The contract's colour, shared by every line and ring it owns.</summary>
    public Brush Stroke { get; init; } = Brushes.White;

    public List<UniverseNode>    Nodes    { get; } = new();
    public List<UniverseSegment> Segments { get; } = new();

    private bool _isHighlighted;
    /// <summary>True while the contract is hovered in either view. Drives the map layer's
    /// glow + z-order and the list row's highlight.</summary>
    public bool IsHighlighted
    {
        get => _isHighlighted;
        set { if (_isHighlighted != value) { _isHighlighted = value; OnChanged(nameof(IsHighlighted)); } }
    }

    private bool _isDimmed;
    /// <summary>True while some <em>other</em> contract is hovered — this one fades back so
    /// the focused contract stands out. Set on every contract except the hovered one.</summary>
    public bool IsDimmed
    {
        get => _isDimmed;
        set { if (_isDimmed != value) { _isDimmed = value; OnChanged(nameof(IsDimmed)); } }
    }

    /// <summary>"400 SCU   $337,750" — cargo + reward, parts dropped when unknown.</summary>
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

    /// <summary>"Alumin, Tungst, Quanta" — each commodity clipped to six chars.</summary>
    public string CommoditiesLabel =>
        string.Join(", ", Commodities.Select(c => c.Length <= 6 ? c : c[..6]));

    /// <summary>"Port Tressler, Everus Harbor, Baijini Point" — the contract's stops
    /// (full canonical names), in objective order, as a comma-separated list.</summary>
    public string LocationsLabel =>
        string.Join(", ", Nodes.Select(n => UniverseMap.ShortName(n.Name)).Distinct());

    public event PropertyChangedEventHandler? PropertyChanged;
    private void OnChanged(string n) => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(n));
}

/// <summary>A stop ring on the map (one per contract touching the stop).</summary>
public sealed class UniverseNode
{
    public string Name     { get; init; } = "";
    public double Left     { get; init; }
    public double Top      { get; init; }
    public double Diameter { get; init; }

    /// <summary>The owning contract's colour — the ring's normal stroke.</summary>
    public Brush Stroke { get; init; } = Brushes.White;

    /// <summary>"Collect", "Deliver", or "Both" for this contract at this stop.</summary>
    public string Role { get; init; } = "Collect";

    /// <summary>The role colour the ring's outline switches to while its contract is hovered.</summary>
    public Brush RoleBrush { get; init; } = Brushes.White;

    /// <summary>The semi-transparent role colour the ring's centre fills with on hover.</summary>
    public Brush RoleFill { get; init; } = Brushes.Transparent;
}

/// <summary>A pickup→delivery line on the map, in canvas coordinates.</summary>
public sealed class UniverseSegment
{
    public double X1 { get; init; }
    public double Y1 { get; init; }
    public double X2 { get; init; }
    public double Y2 { get; init; }
    public Brush  Stroke { get; init; } = Brushes.White;
}

/// <summary>
/// A location label. Built at the stop's canvas centre, then nudged to a non-overlapping
/// box position by <see cref="UniverseMap"/>'s placement pass. <see cref="IsVisible"/> is
/// toggled on hover so only the focused contract's stop labels show (no overlapping text).
/// </summary>
public sealed class UniverseLabel : System.ComponentModel.INotifyPropertyChanged
{
    public double Left { get; set; }
    public double Top  { get; set; }
    public string Text { get; init; } = "";

    private bool _isVisible = true;
    public bool IsVisible
    {
        get => _isVisible;
        set { if (_isVisible != value) { _isVisible = value; OnChanged(nameof(IsVisible)); } }
    }

    public event System.ComponentModel.PropertyChangedEventHandler? PropertyChanged;
    private void OnChanged(string n) =>
        PropertyChanged?.Invoke(this, new System.ComponentModel.PropertyChangedEventArgs(n));
}
