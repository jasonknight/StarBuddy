using System.IO;
using System.Text.Json;
using System.Windows;
using System.Windows.Forms;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media.Animation;
using System.Windows.Media.Imaging;
using StarBuddy.Helpers;
using StarBuddy.Models;
using StarBuddy.Services;
using WpfPoint = System.Windows.Point;

namespace StarBuddy;

public partial class OverlayWindow : Window
{
    private readonly OcrEngine              _ocr      = new();
    private readonly ContractStore          _store    = new();
    private readonly AcceptedContractStore  _accepted;
    private readonly CargoPlanStore         _cargoPlan = new();
    private readonly CurrentLocationStore   _location  = new();

    private WpfPoint            _dragStart;
    private double              _panelLeft, _panelTop;
    private CancellationTokenSource? _reportTimer;
    private ScreenState         _currentState = ScreenState.Idle;

    public OverlayWindow()
    {
        Logger.Info("OverlayWindow constructor");
        InitializeComponent();

        // The accepted list references contracts in the seen store (single source
        // of truth), so it needs the store and must be loaded after it.
        _accepted = new AcceptedContractStore(_store);

        // Restore contracts saved from previous sessions so we don't re-parse.
        _store.Load();
        _accepted.Load();
        _cargoPlan.Load();       // restore cargo box placements (if any)
        _location.Load();        // restore the last-known current location (if any)
        LoadChain();             // restore the pinned route chain (if any)
        LoadRoutes();            // restore the last generated route set (if any)
        RefreshActiveContracts();
        UpdateLocationLabel();

        // Default cargo capacity selection.
        SelectShip(RailenBtn);

        // Parse-debug output is off by default.
        UpdateDebugButton();
    }

    protected override void OnSourceInitialized(EventArgs e)
    {
        base.OnSourceInitialized(e);

        var screen = Screen.PrimaryScreen!;
        Left   = screen.Bounds.Left;
        Top    = screen.Bounds.Top;
        Width  = screen.Bounds.Width;
        Height = screen.Bounds.Height;
        Logger.Info($"Overlay sized to monitor: {screen.Bounds}");

        var hwnd    = new WindowInteropHelper(this).Handle;
        int exStyle = Win32.GetWindowLong(hwnd, Win32.GWL_EXSTYLE);
        // WS_EX_TRANSPARENT is NOT set here — WPF's AllowsTransparency
        // already makes the transparent background click-through, while
        // the opaque HudPanel naturally captures mouse events (drag, buttons, filter).
        exStyle |= Win32.WS_EX_LAYERED
                |  Win32.WS_EX_TOOLWINDOW | Win32.WS_EX_NOACTIVATE;
        Win32.SetWindowLong(hwnd, Win32.GWL_EXSTYLE, exStyle);
        Logger.Info($"Overlay window style set. hwnd=0x{hwnd:X}");
    }

    public void SetClickThrough(bool enable)
    {
        var hwnd    = new WindowInteropHelper(this).Handle;
        int exStyle = Win32.GetWindowLong(hwnd, Win32.GWL_EXSTYLE);
        if (enable) exStyle |=  Win32.WS_EX_TRANSPARENT;
        else        exStyle &= ~Win32.WS_EX_TRANSPARENT;
        Win32.SetWindowLong(hwnd, Win32.GWL_EXSTYLE, exStyle);
    }

    // ── Drag ──────────────────────────────────────────────────────────────

    private void HudPanel_MouseDown(object sender, System.Windows.Input.MouseButtonEventArgs e)
    {
        _dragStart = e.GetPosition(this);
        _panelLeft = HudPanel.Margin.Left;
        _panelTop  = HudPanel.Margin.Top;
        MouseMove         += OnDragMove;
        MouseLeftButtonUp += OnDragEnd;
        CaptureMouse();
    }

    private void OnDragMove(object sender, System.Windows.Input.MouseEventArgs e)
    {
        var pos   = e.GetPosition(this);
        var delta = pos - _dragStart;
        HudPanel.Margin = new Thickness(
            Math.Max(0, _panelLeft + delta.X),
            Math.Max(0, _panelTop  + delta.Y),
            0,
            0);
    }

    private void OnDragEnd(object sender, System.Windows.Input.MouseButtonEventArgs e)
    {
        Logger.Info($"HUD panel dropped — margin={HudPanel.Margin}");
        MouseMove         -= OnDragMove;
        MouseLeftButtonUp -= OnDragEnd;
        ReleaseMouseCapture();

        if (_cargoOpen) ReanchorCargoPlanner();   // keep the planner glued to the HUD
    }

    // ── Roll-up toggles (whole panel + individual sections) ────────────────
    //
    // Convention: arrow shows the action — ▲ = roll up (section is open),
    // ▼ = roll down (section is collapsed). Each toggle just flips the
    // visibility of the section body; the header (and the drag strip for the
    // whole panel) stays put so it can still be moved around.

    private bool _rolledUp;
    private void Rollup_Click(object sender, RoutedEventArgs e)
        => _rolledUp = ToggleSection(RollupBtn, BodyPanel, _rolledUp);

    // ── Parse-debug toggle ─────────────────────────────────────────────────
    // When on, a grab shows the parsed-contract panel (the "parse debug"
    // report). When off, contracts are still stored and the Accepted panel
    // still updates — only the transient parse report is suppressed.

    private bool _debugEnabled;

    private void DebugToggle_Click(object sender, RoutedEventArgs e)
    {
        _debugEnabled = !_debugEnabled;
        UpdateDebugButton();
        if (!_debugEnabled) HideContractReport();   // pull down any visible report
        Logger.Info($"Parse-debug output {(_debugEnabled ? "ON" : "OFF")}");
    }

    private void UpdateDebugButton()
    {
        DebugBtn.Style   = (Style)FindResource(_debugEnabled ? "HudButtonGo" : "HudToggle");
        DebugBtn.ToolTip = _debugEnabled
            ? "Parse-debug ON · click to hide parse output"
            : "Parse-debug OFF · click to show parse output";
    }

    // ── Global font/size scale ─────────────────────────────────────────────
    // A LayoutTransform on HudPanel scales text AND layout together, so bumping
    // the scale grows the whole HUD (fonts, padding, fixed widths, the graph).

    private double _fontScale = 1.0;

    private void FontInc_Click(object sender, RoutedEventArgs e) => SetFontScale(_fontScale + 0.1);
    private void FontDec_Click(object sender, RoutedEventArgs e) => SetFontScale(_fontScale - 0.1);

    private void SetFontScale(double scale)
    {
        _fontScale = Math.Clamp(scale, 0.7, 2.5);
        HudScale.ScaleX = HudScale.ScaleY = _fontScale;
        Logger.Info($"HUD scale → {_fontScale:0.0}×");
    }

    private bool _chainRolled;
    private void ChainToggle_Click(object sender, RoutedEventArgs e)
        => _chainRolled = ToggleSection(ChainToggleBtn, ChainContent, _chainRolled);

    private bool _contractRolled;
    private void ContractToggle_Click(object sender, RoutedEventArgs e)
        => _contractRolled = ToggleSection(ContractToggleBtn, ContractBody, _contractRolled);

    // The pinned chain's three subpanels roll up independently (the graph starts rolled
    // up; stops and contracts start open). ResetChainSections re-applies these defaults
    // whenever a new chain is pinned.
    private bool _chainGraphRolled = true;
    private void ChainGraphToggle_Click(object sender, RoutedEventArgs e)
        => _chainGraphRolled = ToggleSection(ChainGraphToggleBtn, ChainGraphHost, _chainGraphRolled);

    private bool _chainStopsRolled;
    private void ChainStopsToggle_Click(object sender, RoutedEventArgs e)
        => _chainStopsRolled = ToggleSection(ChainStopsToggleBtn, ChainStopsHost, _chainStopsRolled);

    private bool _chainContractsRolled;
    private void ChainContractsToggle_Click(object sender, RoutedEventArgs e)
        => _chainContractsRolled = ToggleSection(ChainContractsToggleBtn, ChainContractsHost, _chainContractsRolled);

    /// <summary>Resets the chain subpanels to their defaults (graph rolled up, the rest open).</summary>
    private void ResetChainSections()
    {
        _chainGraphRolled     = SetSection(ChainGraphToggleBtn,     ChainGraphHost,     collapsed: true);
        _chainStopsRolled     = SetSection(ChainStopsToggleBtn,     ChainStopsHost,     collapsed: false);
        _chainContractsRolled = SetSection(ChainContractsToggleBtn, ChainContractsHost, collapsed: false);
    }

    /// <summary>Flips a section's body visibility and updates its chevron; returns the new collapsed state.</summary>
    private static bool ToggleSection(System.Windows.Controls.Button btn, UIElement body, bool collapsed)
        => SetSection(btn, body, !collapsed);

    /// <summary>Sets a section's body visibility and chevron to an explicit state; returns it.</summary>
    private static bool SetSection(System.Windows.Controls.Button btn, UIElement body, bool collapsed)
    {
        body.Visibility = collapsed ? Visibility.Collapsed : Visibility.Visible;
        btn.Content     = collapsed ? "▼" : "▲";
        btn.ToolTip     = collapsed ? "Roll down" : "Roll up";
        return collapsed;
    }

    // ── Screenshot + OCR ──────────────────────────────────────────────────

    private void GrabBtn_Click(object sender, RoutedEventArgs e) => TakeScreenshot();
    private void BrowseLink_Click(object sender, RoutedEventArgs e) => App.ShowBrowser();
    private void CloseApp_Click(object sender, RoutedEventArgs e) => App.QuitApp();

    // ── Route finder ──────────────────────────────────────────────────────

    private bool _routesVisible;

    // The last generated set of routes — the cached result of the most recent Regen,
    // persisted across sessions. Routes are NEVER recomputed automatically; opening the
    // overlay just shows this cache, and only Regen replaces it. See RouteGeneration.
    private RouteGeneration? _routeCache;

    private void FindRoutesBtn_Click(object sender, RoutedEventArgs e)
    {
        // Toggle: if the overlay is up, the button reads "Hide Routes".
        if (_routesVisible) { HideRoutes(); return; }
        ShowRoutes();
    }

    /// <summary>
    /// Simulates one delivery run servicing every accepted ("active") contract for the
    /// selected ship — splitting oversized pickups across revisits — and pins it as the
    /// route chain. Separate from the Route Finder (see <see cref="ServiceRunPlanner"/>);
    /// it never recomputes the cached cluster set.
    /// </summary>
    private void ServiceActiveBtn_Click(object sender, RoutedEventArgs e)
    {
        var active = _accepted.AcceptedIds
            .Select(id => _store.Get(id))
            .OfType<ContractInfo>()
            .ToList();

        if (active.Count == 0)
        {
            SetStatus("⚠ no accepted contracts — grab the Accepted tab (Ctrl+Shift+G) first");
            return;
        }

        var run = ServiceRunPlanner.Plan(active, _maxScu, _location.Current);
        if (run is null)
        {
            SetStatus("⚠ no routeable accepted contracts to service");
            return;
        }

        SetCurrentChain(run);
        SetStatus($"★ service run: {run.ContractCount} contracts · {run.NodeCount} stops · {run.TotalScu:N0} SCU");
    }

    /// <summary>
    /// Opens the route overlay and shows the last generated set. This never recomputes —
    /// it just renders the cache. Routes change only when the user clicks Regen (see
    /// <see cref="RegenRoutes"/>), so a generation stays put as a record you can return to.
    /// </summary>
    private void ShowRoutes()
    {
        if (_contractsVisible) HideContracts();
        RouteOverlay.Visibility = Visibility.Visible;
        FindRoutesBtn.Content   = "Hide";
        _routesVisible          = true;
        RenderRoutes();
    }

    /// <summary>Renders the cached generation into the overlay. Pure display — no clustering.</summary>
    private void RenderRoutes()
    {
        var gen      = _routeCache;
        var clusters = gen?.Clusters ?? new List<RouteCluster>();

        RouteBusyPanel.Visibility = Visibility.Collapsed;
        RouteList.ItemsSource     = clusters;
        RouteList.Visibility      = clusters.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
        RouteCountText.Text       = DescribeGeneration(gen);
        RouteEmptyText.Text       = gen is null
            ? "No routes generated yet — pick your ship and filters, then click ⟳ Regen."
            : gen.HereNoLoc
                ? "No current location yet — open the in-game MAPS screen and grab it (Ctrl+Shift+G), then ⟳ Regen."
                : "No routes in the last generation — grab more contract screens, then ⟳ Regen.";
        RouteEmptyText.Visibility = clusters.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    /// <summary>The route-count line describing a generation (its size, inputs, and time).</summary>
    private static string DescribeGeneration(RouteGeneration? gen)
    {
        if (gen is null) return "· not generated yet";
        return $"· {gen.Clusters.Count} cluster(s) · ≤{gen.MaxScu:N0} SCU · {gen.ContractCount} contracts" +
               (gen.Origin is not null ? $" · from {gen.Origin}" : "") +
               (gen.HereNoLoc ? " · from here (no location set)" : "") +
               (gen.DockOnly ? " · docks only" : "") +
               $" · generated {gen.GeneratedAt:HH:mm}";
    }

    private void RegenBtn_Click(object sender, RoutedEventArgs e) => RegenRoutes();

    // Bumped on every Regen so a slower background cluster job whose result is now stale
    // (a newer Regen started, or routes were hidden) drops its result.
    private int _routeGen;

    /// <summary>
    /// Recomputes the routes from the current contracts, ship and filters, replaces the
    /// cached generation, and persists it. This is the <b>only</b> path that runs the
    /// clustering — by design, nothing recomputes on its own (see <see cref="RouteGeneration"/>).
    /// </summary>
    private async void RegenRoutes()
    {
        int gen = ++_routeGen;

        if (_contractsVisible) HideContracts();

        // Show the overlay with a busy indicator straight away so the click
        // registers immediately, then cluster off the UI thread.
        RouteOverlay.Visibility   = Visibility.Visible;
        FindRoutesBtn.Content     = "Hide";
        _routesVisible            = true;
        RouteBusyPanel.Visibility = Visibility.Visible;
        RouteEmptyText.Visibility = Visibility.Collapsed;
        RouteList.Visibility      = Visibility.Collapsed;
        RouteCountText.Text       = "· finding…";

        // Snapshot inputs so the background job doesn't touch live state.
        var contracts     = _store.All.ToList();
        int maxScu        = _maxScu;
        int contractCount = _store.Count;

        // "From here only" restricts to routes starting at the current location.
        var origin     = _hereOnly ? _location.Current : null;
        bool hereNoLoc = _hereOnly && string.IsNullOrWhiteSpace(origin);
        bool dockOnly  = _dockOnly;

        // Cluster the explored contracts (locations = nodes, contracts = edges),
        // capped at the selected ship's cargo capacity, densest bundles first. With
        // an origin set, only routes starting there are kept; with the filter on but
        // no known location, there's nothing to anchor to, so show none.
        var clusters = hereNoLoc
            ? new List<RouteCluster>()
            : await Task.Run(() => RouteFinder.FindClusters(contracts, maxScu, origin));

        // A newer Regen (or a Hide) superseded this one — drop the stale result.
        if (gen != _routeGen || !_routesVisible) return;

        // Optional filter: keep only routes where *every* stop has a loading dock,
        // so the whole circuit is haulable by a freighter (no freight-elevator-only
        // landing zones in the chain).
        if (dockOnly)
            clusters = clusters.Where(c => c.Layout.All(n => Starmap.HasLoadingDock(n.Name))).ToList();

        // Bake the generation and persist it, then render from the cache so the live
        // view and the saved record are guaranteed identical.
        _routeCache = new RouteGeneration
        {
            Clusters      = clusters,
            MaxScu        = maxScu,
            Origin        = origin,
            HereNoLoc     = hereNoLoc,
            DockOnly      = dockOnly,
            ContractCount = contractCount,
            GeneratedAt   = DateTime.Now,
        };
        SaveRoutes();
        RenderRoutes();

        Logger.Info($"RouteFinder: regenerated {clusters.Count} cluster(s) from {contractCount} contracts (max {maxScu} SCU)");
    }

    // ── Ship cargo capacity presets ───────────────────────────────────────

    private int    _maxScu      = 640;       // default: Railen
    private string _selectedShip = "Railen"; // names the per-ship stowage backdrop

    private void ShipBtn_Click(object sender, RoutedEventArgs e)
    {
        // Just select the ship — the new capacity applies on the next Regen, never
        // automatically (the user chooses when routes are recomputed).
        if (sender is System.Windows.Controls.Button btn) SelectShip(btn);
    }

    // ── Loading-dock filter ───────────────────────────────────────────────

    // When set, ShowRoutes keeps only clusters whose every stop has a loading dock.
    private bool _dockOnly;

    private void DockFilterBtn_Click(object sender, RoutedEventArgs e)
    {
        // Toggle only — applies on the next Regen, not immediately.
        _dockOnly = !_dockOnly;
        DockFilterBtn.Style = (Style)FindResource(_dockOnly ? "HudButtonGo" : "HudButton");
    }

    // ── "From here only" filter ───────────────────────────────────────────

    // When set, ShowRoutes keeps only routes that start at the current location.
    private bool _hereOnly;

    private void HereFilterBtn_Click(object sender, RoutedEventArgs e)
    {
        _hereOnly = !_hereOnly;
        HereFilterBtn.Style = (Style)FindResource(_hereOnly ? "HudButtonGo" : "HudButton");
        if (_hereOnly && string.IsNullOrWhiteSpace(_location.Current))
            SetStatus("⚠ no current location — grab the in-game map (Ctrl+Shift+G) to set it");
        // Toggle only — applies on the next Regen, not immediately.
    }

    /// <summary>Sets the capacity from a ship button, highlighting the active one.</summary>
    private void SelectShip(System.Windows.Controls.Button selected)
    {
        if (selected.Tag is string tag && int.TryParse(tag, out int scu))
            _maxScu = scu;
        _selectedShip = selected.Content?.ToString() ?? _selectedShip;

        foreach (var child in ShipButtons.Children)
            if (child is System.Windows.Controls.Button b)
                b.Style = (Style)FindResource(b == selected ? "HudButtonGo" : "HudButton");

        ShipCapacityText.Text = $"{selected.Content} · {_maxScu:N0} SCU";

        // One backdrop per ship — when the planner is open, switch to the newly
        // selected ship's saved stowage background.
        if (_cargoOpen) LoadStowageBackground();
    }

    private void CloseRoutes_Click(object sender, RoutedEventArgs e) => HideRoutes();

    private void HideRoutes()
    {
        RouteOverlay.Visibility   = Visibility.Collapsed;
        RouteBusyPanel.Visibility = Visibility.Collapsed;
        FindRoutesBtn.Content     = "Find";
        _routesVisible            = false;
    }

    // ── Stored-contracts browser ──────────────────────────────────────────
    //
    // A full-screen overlay listing every stored contract as its own card, using
    // the same visuals as a route-cluster card (each contract is wrapped in a
    // single-contract RouteCluster via RouteFinder.BuildChain). Pure display: it
    // never clusters or pins. A sort dropdown reorders the cards from a base list
    // built fresh each time the overlay opens.

    private bool _contractsVisible;

    // The single-contract cluster cards for the currently open browser, in store
    // order — the "base list" that the sort dropdown reorders without rebuilding.
    private List<RouteCluster> _contractCards = new();

    /// <summary>One entry in the sort dropdown: a label, the numeric key it sorts by,
    /// and whether ascending. Each metric appears twice (asc + desc).</summary>
    private sealed class ContractSortOption
    {
        public string Label { get; init; } = "";
        public Func<RouteCluster, double> Key { get; init; } = _ => 0;
        public bool Ascending { get; init; } = true;
    }

    private static readonly List<ContractSortOption> ContractSorts = new()
    {
        new() { Label = "Distance ↑ (shortest)", Key = c => c.TotalDistance, Ascending = true  },
        new() { Label = "Distance ↓ (longest)",  Key = c => c.TotalDistance, Ascending = false },
        new() { Label = "Stops ↑ (fewest)",      Key = c => c.NodeCount,     Ascending = true  },
        new() { Label = "Stops ↓ (most)",        Key = c => c.NodeCount,     Ascending = false },
        new() { Label = "Cargo ↑ (least SCU)",   Key = c => c.TotalScu,      Ascending = true  },
        new() { Label = "Cargo ↓ (most SCU)",    Key = c => c.TotalScu,      Ascending = false },
    };

    private void ViewContractsBtn_Click(object sender, RoutedEventArgs e)
    {
        if (_contractsVisible) { HideContracts(); return; }
        ShowContracts();
    }

    /// <summary>
    /// Opens the stored-contracts overlay, building one single-contract cluster card per
    /// stored contract (skipping non-routeable ones BuildChain can't lay out) and sorting
    /// by the current dropdown selection.
    /// </summary>
    private void ShowContracts()
    {
        // Don't let both full-screen overlays stack.
        if (_routesVisible) HideRoutes();

        // Populate the dropdown once; default to the first option (Distance ascending).
        if (ContractSortCombo.ItemsSource is null)
        {
            ContractSortCombo.ItemsSource   = ContractSorts;
            ContractSortCombo.SelectedIndex = 0;
        }

        // Build the base list fresh: each contract becomes its own single-contract cluster
        // so it renders with the route-card visuals (header, graph, stops, contract list).
        _contractCards = _store.All
            .Select(c => RouteFinder.BuildChain(new[] { c }, _maxScu))
            .OfType<RouteCluster>()
            .ToList();

        ContractsOverlay.Visibility = Visibility.Visible;
        ViewContractsBtn.Content    = "Hide";
        _contractsVisible           = true;
        ApplyContractsMode();
    }

    // List ⇄ Universe (spatial) view toggle. The map is built lazily when that mode is shown.
    private bool _universeMode;

    // The contracts currently on the universe map/list — the shared instances both views
    // bind to, so a hover can highlight one and dim the rest across both.
    private List<UniverseContract> _universeContracts = new();

    // The map's stop labels — hidden down to just the hovered contract's stops on hover.
    private List<UniverseLabel> _universeLabels = new();

    private void ViewToggleBtn_Click(object sender, RoutedEventArgs e)
    {
        _universeMode = !_universeMode;
        ApplyContractsMode();
    }

    /// <summary>Shows the active view (cards or universe) and hides the other, building
    /// whichever one is now on screen.</summary>
    private void ApplyContractsMode()
    {
        bool uni = _universeMode;
        ContractsCardsScroller.Visibility = uni ? Visibility.Collapsed : Visibility.Visible;
        ContractsUniversePanel.Visibility = uni ? Visibility.Visible    : Visibility.Collapsed;
        ContractSortPanel.Visibility      = uni ? Visibility.Collapsed  : Visibility.Visible;
        ViewToggleBtn.Content             = uni ? "☰ List" : "🌌 Universe";

        if (uni) BuildUniverse();
        else     RenderContracts();
    }

    /// <summary>Builds the spatial map + contract list from the current store and binds them.</summary>
    private void BuildUniverse()
    {
        var map = UniverseMap.Build(_store.All);
        _universeContracts = map.Contracts;
        _universeLabels    = map.Labels;

        UniverseLabels.ItemsSource = map.Labels;
        UniverseLayers.ItemsSource = map.Contracts;
        UniverseList.ItemsSource   = map.Contracts;

        ContractsCountText.Text       = $"· {map.Contracts.Count} contract(s) on the map";
        ContractsEmptyText.Visibility = map.Contracts.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        ContractsEmptyText.Text       = "No mappable contracts — grab some contract screens with resolvable locations first.";
    }

    // ── Universe map zoom/fit ─────────────────────────────────────────────
    //
    // The 1100×760 logical world Grid is placed top-left in the viewport Border and
    // positioned by a Scale+Translate transform: ResetMapView fits it to the Border,
    // ContractsMap_Wheel zooms it toward the cursor. The Border clips the overflow.

    // Scale at which the whole map just fits the viewport — the minimum zoom.
    private double _mapFitScale = 1;

    private void ContractsMap_SizeChanged(object sender, SizeChangedEventArgs e) => ResetMapView();

    /// <summary>Centres the map and scales it so the whole 1100×760 world fits the viewport.</summary>
    private void ResetMapView()
    {
        double vw = ContractsMapViewport.ActualWidth, vh = ContractsMapViewport.ActualHeight;
        if (vw <= 0 || vh <= 0) return;

        const double pad = 12;
        double s = Math.Min((vw - pad * 2) / UniverseMap.CanvasW, (vh - pad * 2) / UniverseMap.CanvasH);
        if (s <= 0 || double.IsInfinity(s) || double.IsNaN(s)) s = 1;

        _mapFitScale       = s;
        MapScale.ScaleX    = MapScale.ScaleY = s;
        MapTranslate.X     = (vw - UniverseMap.CanvasW * s) / 2;
        MapTranslate.Y     = (vh - UniverseMap.CanvasH * s) / 2;
    }

    /// <summary>Mouse wheel zooms the map about the cursor, clamped to [fit, fit×8].</summary>
    private void ContractsMap_Wheel(object sender, System.Windows.Input.MouseWheelEventArgs e)
    {
        if (_mapFitScale <= 0) return;

        double cur    = MapScale.ScaleX;
        double target = cur * (e.Delta > 0 ? 1.15 : 1 / 1.15);
        target        = Math.Max(_mapFitScale, Math.Min(_mapFitScale * 8, target));

        // Keep the world point under the cursor fixed: t' = m − (m − t)·(target/cur).
        double f = target / cur;
        var m = e.GetPosition(ContractsMapViewport);
        MapTranslate.X = m.X - (m.X - MapTranslate.X) * f;
        MapTranslate.Y = m.Y - (m.Y - MapTranslate.Y) * f;
        MapScale.ScaleX = MapScale.ScaleY = target;

        e.Handled = true;
    }

    // Right-button drag pans the map (left button stays free for hover/highlight).
    private bool _mapPanning;
    private System.Windows.Point _mapPanStart;
    private double _mapPanOrigX, _mapPanOrigY;

    private void ContractsMap_RightDown(object sender, System.Windows.Input.MouseButtonEventArgs e)
    {
        _mapPanning   = true;
        _mapPanStart  = e.GetPosition(ContractsMapViewport);
        _mapPanOrigX  = MapTranslate.X;
        _mapPanOrigY  = MapTranslate.Y;
        ContractsMapViewport.CaptureMouse();
        ContractsMapViewport.Cursor = System.Windows.Input.Cursors.SizeAll;
        e.Handled = true;
    }

    private void ContractsMap_MouseMove(object sender, System.Windows.Input.MouseEventArgs e)
    {
        if (!_mapPanning) return;
        var p = e.GetPosition(ContractsMapViewport);
        MapTranslate.X = _mapPanOrigX + (p.X - _mapPanStart.X);
        MapTranslate.Y = _mapPanOrigY + (p.Y - _mapPanStart.Y);
    }

    private void ContractsMap_RightUp(object sender, System.Windows.Input.MouseButtonEventArgs e)
    {
        if (!_mapPanning) return;
        _mapPanning = false;
        ContractsMapViewport.ReleaseMouseCapture();
        ContractsMapViewport.Cursor = null;
        e.Handled = true;
    }

    /// <summary>Hover (from the map layer or a list row) → highlight the hovered contract
    /// and dim every other one, in both views (shared flags).</summary>
    private void UniverseLayer_MouseEnter(object sender, System.Windows.Input.MouseEventArgs e)
    {
        if (sender is not FrameworkElement fe || fe.DataContext is not UniverseContract hovered) return;
        foreach (var c in _universeContracts)
        {
            c.IsHighlighted = c == hovered;
            c.IsDimmed      = c != hovered;
        }

        // Show only the hovered contract's stop labels (matched on short name, so a shared
        // Lagrange code stays visible), hiding the rest so text doesn't overlap.
        var stops = new HashSet<string>(
            hovered.Nodes.Select(n => UniverseMap.ShortName(n.Name)), StringComparer.OrdinalIgnoreCase);
        foreach (var lbl in _universeLabels) lbl.IsVisible = stops.Contains(lbl.Text);
    }

    private void UniverseLayer_MouseLeave(object sender, System.Windows.Input.MouseEventArgs e)
    {
        foreach (var c in _universeContracts)
        {
            c.IsHighlighted = false;
            c.IsDimmed      = false;
        }
        foreach (var lbl in _universeLabels) lbl.IsVisible = true;
    }

    /// <summary>Sorts the base card list by the selected option and shows it. No rebuild.</summary>
    private void RenderContracts()
    {
        var opt = ContractSortCombo.SelectedItem as ContractSortOption ?? ContractSorts[0];

        var sorted = (opt.Ascending
            ? _contractCards.OrderBy(opt.Key)
            : _contractCards.OrderByDescending(opt.Key)).ToList();

        // Re-rank in display order so the card badges read #1, #2, … top-to-bottom.
        for (int i = 0; i < sorted.Count; i++) sorted[i].Rank = i + 1;

        ContractsList.ItemsSource     = sorted;
        ContractsList.Visibility      = sorted.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
        ContractsCountText.Text       = $"· {sorted.Count} contract(s)";
        ContractsEmptyText.Visibility = sorted.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    private void ContractSort_Changed(object sender, System.Windows.Controls.SelectionChangedEventArgs e)
    {
        // Re-sort from the base list and redisplay. Ignored until the overlay is open
        // (the initial ItemsSource assignment fires this before the cards exist) and in
        // universe mode (sorting applies to the card list only).
        if (_contractsVisible && !_universeMode) RenderContracts();
    }

    private void CloseContracts_Click(object sender, RoutedEventArgs e) => HideContracts();

    private void HideContracts()
    {
        ContractsOverlay.Visibility = Visibility.Collapsed;
        ViewContractsBtn.Content    = "View";
        _contractsVisible           = false;
    }

    // ── Help overlay ──────────────────────────────────────────────────────
    //
    // The user manual lives in the embedded, hand-editable Resources/help.md.
    // It's rendered once (lazily) into HelpContent by a tiny Markdown subset
    // renderer — headings, paragraphs, bullets, and inline **bold** / `code`.

    private bool _helpRendered;

    private void Help_Click(object sender, RoutedEventArgs e)
    {
        if (HelpOverlay.Visibility == Visibility.Visible) { HelpOverlay.Visibility = Visibility.Collapsed; return; }
        if (!_helpRendered) { RenderHelp(); _helpRendered = true; }
        HelpOverlay.Visibility = Visibility.Visible;
    }

    private void CloseHelp_Click(object sender, RoutedEventArgs e)
        => HelpOverlay.Visibility = Visibility.Collapsed;

    private static readonly System.Windows.Media.FontFamily HelpFont = new("Consolas");

    /// <summary>Loads help.md and lays it out as styled TextBlocks in HelpContent.</summary>
    private void RenderHelp()
    {
        HelpContent.Children.Clear();

        string md;
        using (var stream = typeof(OverlayWindow).Assembly
                   .GetManifestResourceStream("StarBuddy.Resources.help.md"))
        {
            if (stream is null) { Logger.Warn("Help: embedded help.md not found"); return; }
            using var reader = new StreamReader(stream);
            md = reader.ReadToEnd();
        }

        // Buffer consecutive non-blank prose lines so a soft-wrapped paragraph
        // renders as one flowing block rather than breaking at the source wrap.
        var para = new List<string>();
        void FlushPara()
        {
            if (para.Count == 0) return;
            HelpContent.Children.Add(MakeBlock(string.Join(" ", para), 11.5, "#FFCBD8E8",
                                               FontWeights.Normal, new Thickness(0, 0, 0, 8)));
            para.Clear();
        }

        foreach (var raw in md.Replace("\r\n", "\n").Split('\n'))
        {
            string line = raw.TrimEnd();

            if (line.Length == 0)                       { FlushPara(); }
            else if (line.StartsWith("### "))           { FlushPara(); HelpContent.Children.Add(MakeBlock(line[4..], 12.5, "#FFEEF2FA", FontWeights.Bold, new Thickness(0, 6, 0, 4))); }
            else if (line.StartsWith("## "))            { FlushPara(); HelpContent.Children.Add(MakeBlock(line[3..], 14,   "#FF44FF88", FontWeights.Bold, new Thickness(0, 12, 0, 5))); }
            else if (line.StartsWith("# "))             { FlushPara(); HelpContent.Children.Add(MakeBlock(line[2..], 18,   "#FF4A90D9", FontWeights.Bold, new Thickness(0, 0, 0, 8))); }
            else if (line.StartsWith("- ") || line.StartsWith("* "))
            {
                FlushPara();
                var tb = MakeBlock("•  " + line[2..], 11.5, "#FFCBD8E8", FontWeights.Normal, new Thickness(12, 1, 0, 3));
                HelpContent.Children.Add(tb);
            }
            else                                        { para.Add(line.Trim()); }
        }
        FlushPara();

        // Version + build stamp, tucked just under the title so testers can tell
        // builds apart. Built from assembly metadata at runtime (Helpers/BuildInfo).
        string stamp = $"Version {Helpers.BuildInfo.Version}";
        if (Helpers.BuildInfo.BuildTimeLocal is { } built)
            stamp += $"   ·   Built {built:yyyy-MM-dd HH:mm}";
        var stampBlock = MakeBlock(stamp, 10, "#FF7E8AA0", FontWeights.Normal, new Thickness(0, -4, 0, 10));
        HelpContent.Children.Insert(Math.Min(1, HelpContent.Children.Count), stampBlock);
    }

    /// <summary>A wrapping TextBlock whose text may contain **bold** / `code` spans.</summary>
    private System.Windows.Controls.TextBlock MakeBlock(
        string text, double size, string hex, FontWeight weight, Thickness margin)
    {
        var tb = new System.Windows.Controls.TextBlock
        {
            FontFamily   = HelpFont,
            FontSize     = size,
            FontWeight   = weight,
            Foreground   = HelpBrush(hex),
            TextWrapping = TextWrapping.Wrap,
            Margin       = margin,
        };
        AddInlines(tb, text, hex);
        return tb;
    }

    /// <summary>Appends Runs to <paramref name="tb"/>, honouring **bold** and `code` spans.</summary>
    private static void AddInlines(System.Windows.Controls.TextBlock tb, string text, string baseHex)
    {
        int i = 0;
        while (i < text.Length)
        {
            if (i + 1 < text.Length && text[i] == '*' && text[i + 1] == '*')
            {
                int end = text.IndexOf("**", i + 2, StringComparison.Ordinal);
                if (end < 0) { AppendRun(tb, text[i..], baseHex, false); break; }
                AppendRun(tb, text[(i + 2)..end], "#FFFFFFFF", true);
                i = end + 2;
            }
            else if (text[i] == '`')
            {
                int end = text.IndexOf('`', i + 1);
                if (end < 0) { AppendRun(tb, text[i..], baseHex, false); break; }
                AppendRun(tb, text[(i + 1)..end], "#FF66E0CC", false);
                i = end + 1;
            }
            else
            {
                int starAt = text.IndexOf("**", i, StringComparison.Ordinal);
                int tickAt = text.IndexOf('`', i);
                int next   = MinDelim(starAt, tickAt, text.Length);
                AppendRun(tb, text[i..next], baseHex, false);
                i = next;
            }
        }
    }

    private static int MinDelim(int a, int b, int fallback)
    {
        if (a < 0) a = fallback;
        if (b < 0) b = fallback;
        return Math.Min(a, b);
    }

    private static void AppendRun(System.Windows.Controls.TextBlock tb, string text, string hex, bool bold)
        => tb.Inlines.Add(new System.Windows.Documents.Run(text)
        {
            Foreground = HelpBrush(hex),
            FontWeight = bold ? FontWeights.Bold : FontWeights.Normal,
        });

    private static System.Windows.Media.Brush HelpBrush(string hex)
        => (System.Windows.Media.Brush)new System.Windows.Media.BrushConverter().ConvertFromString(hex)!;

    // ── Pinned route chain ────────────────────────────────────────────────

    private RouteCluster? _currentChain;

    /// <summary>Clicking a cluster card pins it as the current chain on the HUD.</summary>
    private void RouteCard_Click(object sender, System.Windows.Input.MouseButtonEventArgs e)
    {
        if (sender is FrameworkElement { DataContext: RouteCluster cluster })
        {
            SetCurrentChain(cluster);
            HideRoutes();   // drop back to the game with the chain pinned
        }
    }

    /// <summary>Pins (or with null, removes) the chain shown above the contract panel.</summary>
    private void SetCurrentChain(RouteCluster? cluster)
    {
        _currentChain          = cluster;
        RefreshChainCompletion();   // seed each stop's completed-contract set before binding
        ChainPanel.DataContext = cluster;
        ChainPanel.Visibility  = cluster is not null ? Visibility.Visible : Visibility.Collapsed;
        ResetChainSections();   // graph rolled up, stops + contracts open

        // Pre-tick contracts already in the accepted store (auto check-off).
        SyncChainAccepted();

        // Persist so the pinned chain survives a restart.
        SaveChain();

        // Re-order the accepted locations to follow (or stop following) this chain.
        RefreshActiveContracts();

        Logger.Info(cluster is not null
            ? $"Pinned route chain {cluster.RankLabel} · {cluster.ContractCount} contracts"
            : "Cleared pinned route chain");
    }

    private void ClearChain_Click(object sender, RoutedEventArgs e) => SetCurrentChain(null);

    // ── Per-contract chain toggles (Done / accepted) ──────────────────────
    //
    // e.Handled stops the click from bubbling to ChainContent's tap-to-show-map
    // handler (and the HUD drag) — though WPF buttons already mark the mouse-down
    // handled, this is belt-and-braces.

    /// <summary>Toggles a chain contract's "Done" flag; hides it from the accepted panel and
    /// folds its commodity lines out of the stop breakdowns (so a finished contract stops
    /// taking vertical space under each stop).</summary>
    private void ContractDone_Click(object sender, RoutedEventArgs e)
    {
        e.Handled = true;
        if (sender is FrameworkElement { DataContext: RouteContract rc })
        {
            rc.IsComplete = !rc.IsComplete;

            // Re-derive each stop's completed-contract set, then rebind so the stop list
            // drops (or restores) this contract's breakdown lines.
            RefreshChainCompletion();
            ChainPanel.DataContext = null;
            ChainPanel.DataContext = _currentChain;

            SaveChain();
            RefreshActiveContracts();
            Logger.Info($"Chain contract '{rc.Name}' marked {(rc.IsComplete ? "DONE" : "not done")}");
        }
    }

    /// <summary>Pushes the set of Done (completed) contract Ids onto every stop in the pinned
    /// chain, so each stop folds those contracts' commodity lines out of its breakdown
    /// (<see cref="RouteNode.VisibleBreakdown"/>). Call before (re)binding the chain panel —
    /// the stop list re-reads the sets on bind.</summary>
    private void RefreshChainCompletion()
    {
        if (_currentChain is null) return;
        var completed = new HashSet<string>(
            _currentChain.Contracts.Where(c => c.IsComplete).Select(c => c.ContractId),
            StringComparer.OrdinalIgnoreCase);
        foreach (var node in _currentChain.Layout)
            node.CompletedContractIds = completed;
    }

    /// <summary>Toggles a chain contract's "collected" (C) flag, then refreshes the
    /// accepted panel so it switches that contract from its pickup leg to its delivery
    /// leg (or back).</summary>
    private void ContractCollected_Click(object sender, RoutedEventArgs e)
    {
        e.Handled = true;
        if (sender is FrameworkElement { DataContext: RouteContract rc })
        {
            rc.IsCollected = !rc.IsCollected;
            SaveChain();
            RefreshActiveContracts();
            Logger.Info($"Chain contract '{rc.Name}' marked {(rc.IsCollected ? "COLLECTED" : "not collected")}");
        }
    }

    /// <summary>Toggles a chain contract's "accepted" tick (manual check-off).</summary>
    private void ContractAccepted_Click(object sender, RoutedEventArgs e)
    {
        e.Handled = true;
        if (sender is FrameworkElement { DataContext: RouteContract rc })
        {
            rc.IsAccepted = !rc.IsAccepted;
            SaveChain();
        }
    }

    /// <summary>
    /// Opens the edit form for the clicked route-chain contract, resolved to its
    /// canonical <see cref="ContractStore"/> record. On save the edits are written back
    /// to that one instance (keeping its Id/colour), the store is re-indexed and saved,
    /// then the chain is re-planned in place so the corrected name/cargo/stops show
    /// immediately — and the accepted panel (which reads the store live) refreshes too.
    /// </summary>
    private void ContractEdit_Click(object sender, RoutedEventArgs e)
    {
        e.Handled = true;
        if (sender is not FrameworkElement { DataContext: RouteContract rc }) return;
        if (!Guid.TryParse(rc.ContractId, out var id) || _store.Get(id) is not { } contract)
        {
            Logger.Warn($"Edit: no stored contract for chain entry '{rc.Name}' (id={rc.ContractId})");
            return;
        }

        var dlg = new ContractEditWindow(contract) { Owner = this };
        if (dlg.ShowDialog() != true) return;

        _store.NotifyEdited(contract);   // content may have changed → re-index the hash
        _store.Save();
        Logger.Info($"Edited contract '{contract.Title}' id={contract.Id}");

        // Re-plan refreshes the chain's RouteContract copies (name/reward/commodities/
        // stops) from the now-corrected store records, then saves + refreshes accepted.
        ReplanChain();
    }

    /// <summary>Toggles a chain contract's "removed from route" flag, then re-plans the
    /// pinned chain without it (or with it restored). The contract stays listed, struck
    /// through, so the user can see what was dropped and bring it back.</summary>
    private void ContractRemove_Click(object sender, RoutedEventArgs e)
    {
        e.Handled = true;
        if (sender is FrameworkElement { DataContext: RouteContract rc })
        {
            rc.IsRemoved = !rc.IsRemoved;
            ReplanChain();
            Logger.Info($"Chain contract '{rc.Name}' {(rc.IsRemoved ? "removed from" : "restored to")} route");
        }
    }

    /// <summary>
    /// Re-plans the pinned chain from its non-removed contracts: re-derives the graph,
    /// stops and cargo ordering (pickups before their deliveries) for what's left, keeping
    /// every remaining contract — no capacity-based dropping. Removed contracts stay listed
    /// (struck through) so they can be restored. If the remainder can't fit the selected
    /// ship in one trip, nothing is dropped; the cargo figure just shows red
    /// (<see cref="RouteCluster.OverCapacity"/>).
    /// </summary>
    private void ReplanChain()
    {
        if (_currentChain is null) return;

        // The contracts still in the route, resolved to their canonical store records.
        var active = _currentChain.Contracts
            .Where(rc => !rc.IsRemoved)
            .Select(rc => Guid.TryParse(rc.ContractId, out var id) ? _store.Get(id) : null)
            .OfType<ContractInfo>()
            .ToList();

        // A service run re-plans through its own (split-aware) planner; a route-finder
        // chain through BuildChain. Branching here keeps the two features independent.
        var replanned = _currentChain.IsServiceRun
            ? ServiceRunPlanner.Plan(active, _maxScu, _location.Current)
            : RouteFinder.BuildChain(active, _maxScu);

        // Preserve the service-run flag onto the re-planned cluster so a later remove
        // keeps using the right planner (and the badge stays).
        if (replanned is not null) replanned.IsServiceRun = _currentChain.IsServiceRun;

        // The list shown stays complete: re-planned (active) contracts carry their toggles
        // forward, then the removed ones are appended struck-through and out of the graph.
        var displayed = new List<RouteContract>();
        if (replanned is not null)
            foreach (var nc in replanned.Contracts)
            {
                var old = _currentChain.Contracts.FirstOrDefault(o =>
                    string.Equals(o.ContractId, nc.ContractId, StringComparison.OrdinalIgnoreCase));
                if (old is not null) { nc.IsAccepted = old.IsAccepted; nc.IsComplete = old.IsComplete; nc.IsCollected = old.IsCollected; }
                displayed.Add(nc);
            }
        displayed.AddRange(_currentChain.Contracts.Where(o => o.IsRemoved));

        // Adopt the new graph/stops/cargo (or an empty cluster if nothing's left active),
        // keeping the reconciled contract list and the chain's rank.
        var target = replanned ?? new RouteCluster { MaxScu = _maxScu, IsServiceRun = _currentChain.IsServiceRun };
        target.Rank      = _currentChain.Rank;
        target.Contracts = displayed;
        _currentChain    = target;

        // Seed each new stop's completed-contract set (a re-plan rebuilds the Layout) so Done
        // contracts stay folded out of the stop breakdowns.
        RefreshChainCompletion();

        // Re-bind so the graph, stops and header refresh (DataContext is the cluster; its
        // list-typed members don't notify on their own).
        ChainPanel.DataContext = null;
        ChainPanel.DataContext = _currentChain;

        SyncChainAccepted();
        SaveChain();
        RefreshActiveContracts();
    }

    // ── Contract grab viewer ──────────────────────────────────────────────
    // The full-screen panel opened from a route-chain contract's picture icon: the
    // saved screen grab the contract was parsed from, plus a table of the parsed
    // store values, so the user can verify it read correctly (handy when the game
    // drops a contract that's still in our store).

    /// <summary>Opens the grab viewer for the clicked route-chain contract.</summary>
    private void ContractGrab_Click(object sender, RoutedEventArgs e)
    {
        e.Handled = true;
        if (sender is FrameworkElement { DataContext: RouteContract rc })
            ShowGrabViewer(rc);
    }

    private void CloseGrabViewer_Click(object sender, RoutedEventArgs e)
        => GrabViewerOverlay.Visibility = Visibility.Collapsed;

    /// <summary>Populates and shows the grab viewer for a route-chain contract.</summary>
    private void ShowGrabViewer(RouteContract rc)
    {
        ContractInfo? info = Guid.TryParse(rc.ContractId, out var id) ? _store.Get(id) : null;

        GrabViewerTitle.Text = info is not null && !string.IsNullOrWhiteSpace(info.Title)
            ? info.Title : rc.Name;

        // Saved grab image (loaded fully so the file isn't locked, cache bypassed so a
        // re-grab's newer image shows).
        var imgPath = ScreenshotService.ContractGrabPath(id);
        if (id != Guid.Empty && File.Exists(imgPath))
        {
            try
            {
                var bmp = new BitmapImage();
                bmp.BeginInit();
                bmp.CacheOption   = BitmapCacheOption.OnLoad;
                bmp.CreateOptions = BitmapCreateOptions.IgnoreImageCache;
                bmp.UriSource     = new Uri(imgPath);
                bmp.EndInit();
                bmp.Freeze();
                GrabViewerImage.Source     = bmp;
                GrabViewerImage.Visibility = Visibility.Visible;
                GrabViewerNoImage.Visibility = Visibility.Collapsed;
            }
            catch (Exception ex)
            {
                Logger.Error(ex);
                GrabViewerImage.Source       = null;
                GrabViewerImage.Visibility   = Visibility.Collapsed;
                GrabViewerNoImage.Visibility = Visibility.Visible;
            }
        }
        else
        {
            GrabViewerImage.Source       = null;
            GrabViewerImage.Visibility   = Visibility.Collapsed;
            GrabViewerNoImage.Visibility = Visibility.Visible;
        }

        BuildGrabTable(info);
        GrabViewerOverlay.Visibility = Visibility.Visible;
    }

    /// <summary>Builds the parsed-values table for the grab viewer from the canonical
    /// stored contract: summary lines, then one row per objective.</summary>
    private void BuildGrabTable(ContractInfo? info)
    {
        GrabViewerTable.Children.Clear();

        if (info is null)
        {
            GrabViewerTable.Children.Add(MakeBlock(
                "This contract is no longer in the store.",
                12, "#FFFFAAAA", FontWeights.Normal, new Thickness(0)));
            return;
        }

        void Summary(string label, string value)
        {
            if (string.IsNullOrWhiteSpace(value)) return;
            var g = new System.Windows.Controls.Grid { Margin = new Thickness(0, 0, 0, 2) };
            g.ColumnDefinitions.Add(new System.Windows.Controls.ColumnDefinition
                { Width = new GridLength(90) });
            g.ColumnDefinitions.Add(new System.Windows.Controls.ColumnDefinition
                { Width = new GridLength(1, GridUnitType.Star) });
            var l = MakeBlock(label, 11, "#FF8899AA", FontWeights.Bold, new Thickness(0));
            var v = MakeBlock(value, 11, "#FFEEEEFF", FontWeights.Normal, new Thickness(0));
            System.Windows.Controls.Grid.SetColumn(v, 1);
            g.Children.Add(l);
            g.Children.Add(v);
            GrabViewerTable.Children.Add(g);
        }

        Summary("Faction",  info.Faction);
        Summary("Reward",   info.RewardValue > 0 ? $"${info.RewardValue:N0}" : info.Reward);
        Summary("Category", info.Category);
        Summary("Expires",  info.ExpiresIn);

        // Objectives table
        GrabViewerTable.Children.Add(MakeBlock(
            "OBJECTIVES", 10, "#FF44FF88", FontWeights.Bold, new Thickness(0, 8, 0, 4)));

        // Columns: Action(auto) | Commodity(2*) | Location(3*) | Amount(auto)
        var table = new System.Windows.Controls.Grid();
        table.ColumnDefinitions.Add(new System.Windows.Controls.ColumnDefinition { Width = GridLength.Auto });
        table.ColumnDefinitions.Add(new System.Windows.Controls.ColumnDefinition { Width = new GridLength(2, GridUnitType.Star) });
        table.ColumnDefinitions.Add(new System.Windows.Controls.ColumnDefinition { Width = new GridLength(3, GridUnitType.Star) });
        table.ColumnDefinitions.Add(new System.Windows.Controls.ColumnDefinition { Width = GridLength.Auto });

        void Row(int r, string action, string commodity, string location, string amount, string hex, FontWeight weight)
        {
            void Cell(int col, string text)
            {
                var tb = MakeBlock(text, 11, hex, weight, new Thickness(0, 2, 14, 2));
                tb.TextWrapping = TextWrapping.Wrap;
                System.Windows.Controls.Grid.SetRow(tb, r);
                System.Windows.Controls.Grid.SetColumn(tb, col);
                table.Children.Add(tb);
            }
            Cell(0, action);
            Cell(1, commodity);
            Cell(2, location);
            Cell(3, amount);
        }

        table.RowDefinitions.Add(new System.Windows.Controls.RowDefinition());
        Row(0, "Action", "Commodity", "Location", "Amount", "#FF8899AA", FontWeights.Bold);

        int rowIdx = 1;
        foreach (var o in info.Objectives)
        {
            table.RowDefinitions.Add(new System.Windows.Controls.RowDefinition());
            string amount = string.IsNullOrWhiteSpace(o.Progress)
                ? "" : $"{o.Progress}{(string.IsNullOrWhiteSpace(o.Unit) ? "" : " " + o.Unit)}";
            Row(rowIdx, o.Action.ToString(), o.Commodity, o.Location, amount, "#FFDCE8F7", FontWeights.Normal);
            rowIdx++;
        }

        GrabViewerTable.Children.Add(table);
    }

    /// <summary>
    /// Ticks the "accepted" flag on any chain contract that's already in the accepted
    /// store. Only ever sets the flag on (never off), so a manual un-check that the
    /// contract is genuinely accepted is the one case it re-asserts.
    /// </summary>
    private void SyncChainAccepted()
    {
        if (_currentChain is null) return;
        var acceptedIds = new HashSet<string>(
            _accepted.AcceptedIds.Select(i => i.ToString()),
            StringComparer.OrdinalIgnoreCase);
        foreach (var rc in _currentChain.Contracts)
            if (acceptedIds.Contains(rc.ContractId)) rc.IsAccepted = true;
    }

    /// <summary>Ticks the chain contract matching a freshly-accepted contract Id.</summary>
    private void MarkChainAccepted(Guid id)
    {
        if (_currentChain is null) return;
        var idStr = id.ToString();
        bool changed = false;
        foreach (var rc in _currentChain.Contracts)
            if (string.Equals(rc.ContractId, idStr, StringComparison.OrdinalIgnoreCase) && !rc.IsAccepted)
            {
                rc.IsAccepted = true;
                changed = true;
            }
        if (changed) SaveChain();
    }

    // ── Pinned chain persistence ──────────────────────────────────────────

    private static readonly string ChainPath = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "StarBuddy", "chain.json");

    /// <summary>Writes the pinned chain to disk, or removes the file when cleared.</summary>
    private void SaveChain()
    {
        try
        {
            if (_currentChain is null)
            {
                File.Delete(ChainPath);
                return;
            }
            Directory.CreateDirectory(Path.GetDirectoryName(ChainPath)!);
            File.WriteAllText(ChainPath, JsonSerializer.Serialize(_currentChain));
        }
        catch (Exception ex) { Logger.Error(ex); }
    }

    /// <summary>Restores a previously pinned chain (no-op if none was saved).</summary>
    private void LoadChain()
    {
        try
        {
            if (!File.Exists(ChainPath)) return;
            var cluster = JsonSerializer.Deserialize<RouteCluster>(File.ReadAllText(ChainPath));
            if (cluster is null) return;

            // The chain serialised a snapshot of each contract's colour, name and
            // reward. Re-resolve them from the live store by stable Id so the chain
            // matches the accepted list even if the store moved on — most importantly
            // so a contract pinned before its reward was read (e.g. grabbed first on
            // the Accepted tab, which shows no price) stops displaying as a nameless
            // "Senior" stub once the offer has since been grabbed with its reward.
            // Contracts no longer in the store keep their saved snapshot as a fallback.
            foreach (var rc in cluster.Contracts)
                if (Guid.TryParse(rc.ContractId, out var id) && _store.Get(id) is { } c)
                {
                    rc.Color = c.Color;
                    if (!string.IsNullOrWhiteSpace(c.Title))  rc.Name   = c.Title;
                    if (c.RewardValue > 0)                    rc.Reward = c.Reward;
                }

            // A chain pinned before the stop-breakdown feature deserialises with empty
            // per-stop breakdowns. Heal them from the live store so the expandable detail
            // works without forcing a Regen.
            HealBreakdown(cluster, "LoadChain");

            SetCurrentChain(cluster);
        }
        catch (Exception ex) { Logger.Error(ex); }
    }

    /// <summary>
    /// Recomputes a restored cluster's per-stop breakdown from the live store, in place,
    /// so the expandable stop detail works for a chain/route saved before the feature
    /// existed (or whose precomputed breakdown is empty). Resolves each contract by stable
    /// Id, then — for contracts cleared and re-grabbed since (fresh Id) — by content match,
    /// and logs the resolution tally so a still-empty breakdown can be diagnosed.
    /// </summary>
    private void HealBreakdown(RouteCluster cluster, string who)
    {
        var pool = _store.All.ToList();
        var used = new HashSet<Guid>();
        int byId = 0, byContent = 0, unresolved = 0;
        var resolved = new List<ContractInfo>();
        foreach (var rc in cluster.Contracts)
        {
            ContractInfo? hit = null;
            if (Guid.TryParse(rc.ContractId, out var id) && _store.Get(id) is { } byid)
            { hit = byid; byId++; }
            else if (ResolveChainContractByContent(rc, pool, used) is { } byc)
            { hit = byc; byContent++; }
            else unresolved++;

            if (hit is not null) { used.Add(hit.Id); resolved.Add(hit); }
        }

        RouteFinder.FillBreakdown(cluster, resolved);
        Logger.Info($"{who}: {cluster.Contracts.Count} contract(s) resolved " +
                    $"{byId} by Id / {byContent} by content / {unresolved} unresolved; " +
                    $"breakdown lines per stop = [{string.Join(",", cluster.Layout.Select(n => n.Breakdown.Count))}]");
    }

    /// <summary>
    /// Finds the store contract that matches a pinned chain's <see cref="RouteContract"/>
    /// by content rather than Id — used when the chain references a contract whose Id has
    /// since changed (cleared and re-grabbed). Matches on title + canonical pickup +
    /// commodity set, skipping records already claimed by an earlier chain entry. Returns
    /// null when nothing matches.
    /// </summary>
    private static ContractInfo? ResolveChainContractByContent(
        RouteContract rc, IReadOnlyList<ContractInfo> pool, IReadOnlySet<Guid> used)
    {
        string Canon(string? loc) => Starmap.ResolveName(loc ?? "")?.Name ?? (loc ?? "").Trim();
        string CommoditySig(IEnumerable<string> cs) =>
            string.Join("|", cs.Where(s => !string.IsNullOrWhiteSpace(s))
                               .Select(s => s.Trim())
                               .Distinct(StringComparer.OrdinalIgnoreCase)
                               .OrderBy(s => s, StringComparer.OrdinalIgnoreCase));

        var wantPickup     = rc.Pickup?.Trim() ?? "";
        var wantCommodities = CommoditySig(rc.Commodities);

        return pool.FirstOrDefault(c =>
            !used.Contains(c.Id)
            && string.Equals(c.Title?.Trim(), rc.Name?.Trim(), StringComparison.OrdinalIgnoreCase)
            && c.CollectObjectives.Any(o => string.Equals(Canon(o.Location), wantPickup,
                                                          StringComparison.OrdinalIgnoreCase))
            && CommoditySig(c.Objectives.Select(o => o.Commodity)) == wantCommodities);
    }

    // ── Generated-routes cache persistence ────────────────────────────────
    //
    // The last Regen's output is saved so it survives a restart — you come back to the
    // same routes you generated, unchanged, instead of an empty Route Finder. Caching is
    // deliberate (see RouteGeneration): nothing here recomputes routes, it only stores and
    // restores what Regen produced.

    private static readonly string RoutesPath = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "StarBuddy", "routes.json");

    /// <summary>Writes the cached generation to disk (no-op cleanup of the file if empty).</summary>
    private void SaveRoutes()
    {
        try
        {
            if (_routeCache is null) { File.Delete(RoutesPath); return; }
            Directory.CreateDirectory(Path.GetDirectoryName(RoutesPath)!);
            File.WriteAllText(RoutesPath, JsonSerializer.Serialize(_routeCache));
        }
        catch (Exception ex) { Logger.Error(ex); }
    }

    /// <summary>Restores the last generated route set (no-op if none was saved).</summary>
    private void LoadRoutes()
    {
        try
        {
            if (!File.Exists(RoutesPath)) return;
            _routeCache = JsonSerializer.Deserialize<RouteGeneration>(File.ReadAllText(RoutesPath));
            if (_routeCache is not null)
            {
                Logger.Info($"RouteFinder: restored {_routeCache.Clusters.Count} cached cluster(s) " +
                            $"generated {_routeCache.GeneratedAt:g}");
                // Heal route cards saved before the stop-breakdown feature so their stops
                // expand too, without forcing a Regen.
                foreach (var c in _routeCache.Clusters) HealBreakdown(c, "LoadRoutes");
            }
        }
        catch (Exception ex) { Logger.Error(ex); }
    }

    public void TakeScreenshot()
    {
        // With the cargo planner open, a grab is repurposed: capture the in-game
        // hold and use it as the planner backdrop instead of parsing a contract.
        // The overlay hides for 10s first so there's time to frame the hold view
        // and let the in-game lighting fully render.
        if (_cargoOpen) { CaptureStowageBackground(); return; }

        Logger.Info("TakeScreenshot — hiding overlay");
        Visibility = Visibility.Hidden;

        Dispatcher.InvokeAsync(async () =>
        {
            await Task.Delay(80); // wait for overlay to hide before capture
            try
            {
                var path = ScreenshotService.Capture();
                Logger.Info($"Screenshot saved: {path}");

                Visibility      = Visibility.Visible;
                StatusText.Text = "Reading screen…";

                var ocrResult = await _ocr.RecognizeAsync(path);
                var state     = ContractReader.DetectState(ocrResult, path);
                UpdateState(state);

                // A MAPS-screen grab isn't a contract — it's the location breadcrumb.
                // Read it, resolve it to a canonical name, remember it, and bail.
                if (state == ScreenState.MapLocation)
                {
                    UpdateCurrentLocation(ContractReader.TryParseCurrentLocation(ocrResult));
                    return;
                }

                var contract  = state == ScreenState.ContractExploration
                              || state == ScreenState.AcceptedContracts
                    ? ContractReader.TryParse(ocrResult)
                    : null;

                // Parse health: a contract we can't fully identify (Name / Reward /
                // Pickup) flashes red instead of green.
                bool parseOk = true;

                if (contract is not null)
                {
                    // A time-like "name" is OCR jitter — the time-remaining value drifted
                    // into the title column — not a real title. Blank it so the edit form
                    // (below) starts with a clean Name field instead of a stray duration.
                    if (ContractReader.LooksLikeTime(contract.Title))
                        contract.Title = "";

                    // Couldn't fully identify it (Name / Reward / Pickup missing)? Flash
                    // red, then open the edit form pre-filled with what *did* parse so the
                    // user can fill in the rest, rather than re-grabbing blind. Cancelling
                    // discards the half-read grab — we don't persist an unidentifiable
                    // record (and a poorer re-grab of a known contract leaves it intact).
                    // Exploration/accepted only; the in-chain check just flashes.
                    if (!contract.IsRouteable)
                    {
                        Logger.Warn($"ContractReader: parse incomplete (missing " +
                                    $"{string.Join(", ", contract.MissingIdentifiers)}) — prompting to complete");
                        ShowFlash(false);

                        var dlg = new ContractEditWindow(contract) { Owner = this };
                        if (dlg.ShowDialog() != true)
                        {
                            SetStatus("parse cancelled — not stored");
                            return;
                        }
                    }

                    // Everything lands in the seen store (the single source of truth);
                    // a re-grab merges into the existing record rather than duplicating.
                    var (stored, wasKnown) = _store.StoreOrUpdate(contract);
                    _store.Save();
                    RefreshStoreCounts();

                    // Keep a copy of this grab keyed by the contract's stable Id, so the
                    // route chain's grab viewer can show how it was parsed even after the
                    // game drops the contract.
                    ScreenshotService.SaveContractGrab(stored.Id, path);

                    parseOk = stored.IsRouteable;
                    if (!parseOk)
                        Logger.Warn($"ContractReader: '{stored.Title}' still missing " +
                                    $"{string.Join(", ", stored.MissingIdentifiers)} after edit — flagging parse failure");

                    // The parsed-contract panel is debug output — only surfaced
                    // when the Debug toggle is on.
                    if (_debugEnabled) ShowContract(stored, wasKnown);
                    else if (!parseOk) SetStatus($"⚠ couldn't read: {string.Join(", ", stored.MissingIdentifiers)}");
                    else               SetStatus(wasKnown ? "seen before · stored" : "contract stored");

                    if (state == ScreenState.AcceptedContracts)
                    {
                        // Just reference the stored contract — no second copy.
                        _accepted.Accept(stored);
                        _accepted.Save();
                        MarkChainAccepted(stored.Id);   // auto-tick it on the pinned chain
                        RefreshActiveContracts();
                    }
                }
                else
                    SetStatus("No contract screen detected");

                ShowFlash(parseOk);
            }
            catch (Exception ex)
            {
                Logger.Error(ex);
                Visibility      = Visibility.Visible;
                StatusText.Text = "Error — see log";
            }
        });
    }

    /// <summary>
    /// Ctrl+Shift+C — grabs the contract currently on screen and reports, by flash colour,
    /// whether it's part of the pinned route chain:
    ///   • <b>green</b>  — it's a contract in the current route chain;
    ///   • <b>red</b>    — it's a known contract, but not in the chain (or no chain pinned);
    ///   • <b>yellow</b> — it wasn't in the store, so it's added now (and so can't be in the chain).
    /// A quick "should I accept this?" check while browsing offers, without opening anything.
    /// </summary>
    public void CheckContractAgainstChain()
    {
        if (_cargoOpen) return;   // the cargo planner repurposes grabs; ignore the check there

        Logger.Info("CheckContractAgainstChain — hiding overlay");
        Visibility = Visibility.Hidden;

        Dispatcher.InvokeAsync(async () =>
        {
            await Task.Delay(80); // wait for overlay to hide before capture
            try
            {
                var path = ScreenshotService.Capture();
                Visibility      = Visibility.Visible;
                StatusText.Text = "Checking contract…";

                var ocrResult = await _ocr.RecognizeAsync(path);
                var state     = ContractReader.DetectState(ocrResult, path);
                UpdateState(state);

                var contract = state == ScreenState.ContractExploration
                            || state == ScreenState.AcceptedContracts
                    ? ContractReader.TryParse(ocrResult)
                    : null;

                // No contract screen, or a name too corrupt to identify — nothing to check.
                if (contract is null
                    || string.IsNullOrWhiteSpace(contract.Title)
                    || ContractReader.LooksLikeTime(contract.Title))
                {
                    SetStatus("⚠ couldn't read a contract — re-grab");
                    ShowFlash(false);
                    return;
                }

                // Resolve against the single source of truth: a re-grab merges into the
                // held record (wasKnown), a genuinely new contract is added (yellow).
                var (stored, wasKnown) = _store.StoreOrUpdate(contract);
                _store.Save();
                RefreshStoreCounts();
                ScreenshotService.SaveContractGrab(stored.Id, path);

                if (!wasKnown)
                {
                    SetStatus($"new contract added: {stored.Title}");
                    Flash(WarnFlashBrush);   // yellow — wasn't in the store
                    return;
                }

                // Known contract — is it part of the active (non-removed) route chain?
                var idStr = stored.Id.ToString();
                bool inChain = _currentChain is not null && _currentChain.Contracts.Any(rc =>
                    !rc.IsRemoved &&
                    string.Equals(rc.ContractId, idStr, StringComparison.OrdinalIgnoreCase));

                SetStatus(inChain ? $"✓ in route chain: {stored.Title}"
                                  : $"✗ not in route chain: {stored.Title}");
                Flash(inChain ? OkFlashBrush : ErrFlashBrush);   // green / red
            }
            catch (Exception ex)
            {
                Logger.Error(ex);
                Visibility      = Visibility.Visible;
                StatusText.Text = "Error — see log";
            }
        });
    }

    // ── Overlay update ────────────────────────────────────────────────────

    private void UpdateState(ScreenState state)
    {
        _currentState = state;
        Logger.Info($"Screen state: {state}");

        switch (state)
        {
            case ScreenState.ContractExploration:
                StateText.Text         = "Contract Exploration";
                StateIndicator.Text    = "●";
                StateIndicator.Foreground = new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromRgb(0x44, 0xFF, 0x88));
                StateText.Foreground     = new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromRgb(0x44, 0xFF, 0x88));
                break;

            case ScreenState.AcceptedContracts:
                StateText.Text         = "Accepted Contracts";
                StateIndicator.Text    = "●";
                StateIndicator.Foreground = new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromRgb(0xFF, 0xE0, 0x66));
                StateText.Foreground     = new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromRgb(0xFF, 0xE0, 0x66));
                break;

            case ScreenState.MapLocation:
                StateText.Text         = "Star Map";
                StateIndicator.Text    = "●";
                StateIndicator.Foreground = new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromRgb(0x66, 0xE0, 0xCC));
                StateText.Foreground     = new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromRgb(0x66, 0xE0, 0xCC));
                break;

            default: // Idle
                StateText.Text         = "Idle";
                StateIndicator.Text    = "●";
                StateIndicator.Foreground = new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromRgb(0x55, 0x66, 0x77));
                StateText.Foreground     = new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromRgb(0x55, 0x66, 0x77));
                break;
        }
    }

    /// <summary>
    /// Resolves a raw breadcrumb location to a canonical starmap name, stores it as
    /// the current location, and reflects it on the HUD. A blank/unresolvable read
    /// leaves the previous location untouched and flashes red.
    /// </summary>
    private void UpdateCurrentLocation(string? raw)
    {
        var resolved = Starmap.ResolveName(raw)?.Name ?? raw?.Trim();
        if (string.IsNullOrWhiteSpace(resolved))
        {
            SetStatus("⚠ couldn't read current location — re-grab the map");
            ShowFlash(false);
            return;
        }

        _location.Set(resolved);
        UpdateLocationLabel();
        SetStatus($"📍 location · {resolved}");
        Logger.Info($"Current location set to '{resolved}'");
        ShowFlash(true);
    }

    /// <summary>Shows (or hides) the current-location line on the HUD.</summary>
    private void UpdateLocationLabel()
    {
        if (LocationText is null) return;   // can run mid-init before the element exists
        var cur = _location.Current;
        LocationText.Text       = string.IsNullOrWhiteSpace(cur) ? "" : $"📍 {cur}";
        LocationText.Visibility = string.IsNullOrWhiteSpace(cur)
            ? Visibility.Collapsed
            : Visibility.Visible;
    }

    private void ShowContract(ContractInfo c, bool wasKnown)
    {
        Logger.Info($"Showing contract: {c.Title}  ID={c.Id}  known={wasKnown}");

        ContextLabel.Text = "· contract explorer";
        CategoryText.Text = string.IsNullOrEmpty(c.Category) ? "(unknown category)" : c.Category;
        TitleText.Text    = string.IsNullOrWhiteSpace(c.Title) ? "(no name)" : c.Title;

        // Always surface the reward; a missing one reads red so the failure is obvious.
        bool hasReward     = c.RewardValue > 0;
        RewardText.Text       = hasReward ? $"${c.RewardValue:N0}" : "no reward";
        RewardText.Foreground = hasReward ? RewardOkBrush : ParseFailBrush;

        // List any identifiers that failed to parse (Name / Reward / Pickup).
        var missing = c.MissingIdentifiers;
        ParseWarningText.Text       = missing.Count > 0
            ? $"⚠ couldn't read: {string.Join(", ", missing)} — can't find this in-game"
            : "";
        ParseWarningText.Visibility = missing.Count > 0 ? Visibility.Visible : Visibility.Collapsed;

        FactionText.Text  = c.Faction;
        ExpiryText.Text   = string.IsNullOrEmpty(c.ExpiresIn) ? "" : $"expires {c.ExpiresIn}";
        SeenBeforeText.Text       = wasKnown ? $"seen before · {_store.Count} in memory" : "";
        SeenBeforeText.Visibility = wasKnown ? Visibility.Visible : Visibility.Collapsed;

        ObjectivesList.ItemsSource = c.Objectives;
        ContractPanel.Visibility   = Visibility.Visible;

        StartReportTimer(wasKnown);
    }

    // The parse-debug report stays up this long unless dismissed first.
    private const int ReportSeconds = 120;

    private void StartReportTimer(bool wasKnown)
    {
        // Cancel any previous timer (e.g. user grabbed again before it elapsed)
        _reportTimer?.Cancel();
        _reportTimer = new CancellationTokenSource();
        var token = _reportTimer.Token;

        var prefix = wasKnown ? "seen before · " : "";
        SetStatus($"{prefix}parse debug · dismiss or auto-hides in {ReportSeconds}s");

        Task.Run(async () =>
        {
            // Count down visually: update status each second
            for (int remaining = ReportSeconds; remaining > 0; remaining--)
            {
                if (token.IsCancellationRequested) return;
                await Task.Delay(1000, token).ContinueWith(_ => { }); // swallow cancel
                if (token.IsCancellationRequested) return;

                int r = remaining - 1;
                Dispatcher.Invoke(() =>
                {
                    if (r > 0)
                        SetStatus($"{prefix}parse debug · dismiss or auto-hides in {r}s");
                });
            }

            Dispatcher.Invoke(HideContractReport);
        }, token);
    }

    private void DismissContract_Click(object sender, RoutedEventArgs e) => HideContractReport();

    /// <summary>Cancels the auto-hide timer and pulls down the parse-debug report.</summary>
    private void HideContractReport()
    {
        _reportTimer?.Cancel();
        ContractPanel.Visibility = Visibility.Collapsed;
        ContextLabel.Text        = "";
        SetStatus("Ctrl+Shift+G to grab screen");
    }

    // ── Active contracts (cargo planner + store counts) ──────────────────
    //
    // The Active/Accepted contracts list panel was removed; its info now lives
    // in the pinned route chain. The accepted store itself stays the source of
    // truth, so this still refreshes the two views that derive from it: the
    // cargo stowage planner and the store-record counts.

    private void RefreshActiveContracts()
    {
        RefreshCargoPlanner();
        RefreshStoreCounts();
    }

    // ── Commodity SCU breakdown (slide-out) ──────────────────────────────
    //
    // Clicking a commodity name in the pinned route chain slides out a small
    // panel showing that commodity's required SCU divided by the standard cargo
    // box sizes (4 / 8 / 16 / 32). Purely informational; toggles closed on a
    // second click of the same commodity, on its ✕, on a HUD drag, or whenever
    // the chain is rebuilt.

    private bool           _breakdownOpen;
    private IScuLine?      _breakdownLine;            // identity for the toggle-off check
    private const double   BreakdownWidth = 208;      // content (186 + 20 margin) + border

    private void Commodity_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not FrameworkElement { DataContext: IScuLine line } anchor) return;

        // Second click on the same commodity closes it.
        if (_breakdownOpen && ReferenceEquals(_breakdownLine, line))
        {
            CloseCommodityBreakdown();
            return;
        }

        _breakdownLine = line;
        int total = line.Total;

        CommodityBreakdownTitle.Text = line.Commodity;
        CommodityBreakdownSub.Text   = total > 0 ? $"{total} SCU required" : "no quantity read";
        Div4Text.Text  = FormatQuotient(total, 4);
        Div8Text.Text  = FormatQuotient(total, 8);
        Div16Text.Text = FormatQuotient(total, 16);
        Div32Text.Text = FormatQuotient(total, 32);

        BoxFitList.ItemsSource = total > 0 ? BoxFitVariations(total) : null;

        PositionCommodityBreakdown(anchor);

        if (_breakdownOpen)
        {
            // Already open for another commodity — just snap to the new content/spot.
            CommodityBreakdown.BeginAnimation(WidthProperty, null);
            CommodityBreakdown.Width = BreakdownWidth;
        }
        else
        {
            _breakdownOpen = true;
            CommodityBreakdown.Visibility = Visibility.Visible;
            CommodityBreakdown.BeginAnimation(WidthProperty,
                new DoubleAnimation(0, BreakdownWidth, new Duration(TimeSpan.FromMilliseconds(160))));
        }
    }

    // Cargo box sizes, largest first. They're consecutive powers of two, so a
    // greedy largest-first fill yields the fewest boxes that sum *exactly* to the
    // total (each size divides the next, making greedy optimal, and the 1-SCU box
    // mops up any remainder — there's never leftover).
    private static readonly int[] BoxSizes = { 32, 16, 8, 4, 2, 1 };

    /// <summary>The minimal-count exact split of <paramref name="total"/> SCU using
    /// only the box sizes in <paramref name="sizes"/> (largest first, each a power of
    /// two down to 1 so greedy is optimal), as (size, count) pairs.</summary>
    private static List<(int Size, int Count)> BestBoxSplit(int total, int[] sizes)
    {
        var result = new List<(int, int)>();
        int remaining = Math.Max(0, total);
        foreach (int size in sizes)
        {
            int count = remaining / size;
            if (count > 0)
            {
                result.Add((size, count));
                remaining -= count * size;
            }
        }
        return result;
    }

    /// <summary>The ladder of best-fit splits: full set {32..1}, then dropping the
    /// largest size each step ({16..1}, {8..1}, …) down to {1}. Each is the fewest-box
    /// exact fill under that cap, so the box count grows as the cap shrinks.</summary>
    private static List<BoxFitVariation> BoxFitVariations(int total)
    {
        var list = new List<BoxFitVariation>();
        for (int start = 0; start < BoxSizes.Length; start++)
        {
            var allowed = BoxSizes[start..];          // drop the largest each step
            var split   = BestBoxSplit(total, allowed);
            list.Add(new BoxFitVariation
            {
                MaxSize    = allowed[0],
                SplitLabel = split.Count > 0
                    ? string.Join(", ", split.Select(p => $"{p.Size} x {p.Count}"))
                    : "—",
                BoxCount   = split.Sum(p => p.Count),
            });
        }
        return list;
    }

    /// <summary>Required SCU ÷ a box size: whole number when it divides evenly,
    /// otherwise a 2-decimal quotient. A dash when no quantity was read.</summary>
    private static string FormatQuotient(int total, int divisor)
    {
        if (total <= 0) return "—";
        double q = total / (double)divisor;
        return total % divisor == 0 ? q.ToString("0") : q.ToString("0.##");
    }

    /// <summary>Anchors the breakdown flush to the right of the HUD, level with the
    /// clicked commodity row, clamped to stay on-screen.</summary>
    private void PositionCommodityBreakdown(FrameworkElement anchor)
    {
        var hudBR = HudPanel.TransformToVisual(this)
            .Transform(new WpfPoint(HudPanel.ActualWidth, 0));
        var rowTL = anchor.TransformToVisual(this).Transform(new WpfPoint(0, 0));

        double left = hudBR.X + 6;
        double top  = Math.Max(0, Math.Min(rowTL.Y - 4, ActualHeight - 360));

        CommodityBreakdown.Margin = new Thickness(left, top, 0, 0);
    }

    // ── Drag the breakdown panel by its header ──
    private WpfPoint _breakdownDragStart;
    private double   _breakdownLeft, _breakdownTop;

    private void CommodityBreakdown_MouseDown(object sender, System.Windows.Input.MouseButtonEventArgs e)
    {
        _breakdownDragStart = e.GetPosition(this);
        _breakdownLeft = CommodityBreakdown.Margin.Left;
        _breakdownTop  = CommodityBreakdown.Margin.Top;
        MouseMove         += OnBreakdownDragMove;
        MouseLeftButtonUp += OnBreakdownDragEnd;
        CaptureMouse();
        e.Handled = true;   // don't let the click bubble to the HUD/window
    }

    private void OnBreakdownDragMove(object sender, System.Windows.Input.MouseEventArgs e)
    {
        var delta = e.GetPosition(this) - _breakdownDragStart;
        CommodityBreakdown.Margin = new Thickness(
            Math.Max(0, _breakdownLeft + delta.X),
            Math.Max(0, _breakdownTop  + delta.Y),
            0, 0);
    }

    private void OnBreakdownDragEnd(object sender, System.Windows.Input.MouseButtonEventArgs e)
    {
        MouseMove         -= OnBreakdownDragMove;
        MouseLeftButtonUp -= OnBreakdownDragEnd;
        ReleaseMouseCapture();
    }

    private void CloseCommodityBreakdown_Click(object sender, RoutedEventArgs e)
        => CloseCommodityBreakdown();

    private void CloseCommodityBreakdown()
    {
        if (!_breakdownOpen) return;
        _breakdownOpen = false;
        _breakdownLine = null;
        var anim = new DoubleAnimation(CommodityBreakdown.ActualWidth, 0,
            new Duration(TimeSpan.FromMilliseconds(140)));
        anim.Completed += (_, _) => { if (!_breakdownOpen) CommodityBreakdown.Visibility = Visibility.Collapsed; };
        CommodityBreakdown.BeginAnimation(WidthProperty, anim);
    }

    /// <summary>Updates the always-visible record counts for both stores.</summary>
    private void RefreshStoreCounts()
    {
        if (StoreCountsText is null) return;   // can run mid-init before the element exists
        StoreCountsText.Text = $"Seen: {_store.Count}  ·  Accepted: {_accepted.Count}";
    }

    /// <summary>
    /// Wipes the seen-contracts pool (the route-finder source) but keeps contracts
    /// the player has accepted, since the accepted list now references them in the
    /// single store rather than holding its own copies.
    /// </summary>
    private void ClearStored_Click(object sender, RoutedEventArgs e)
    {
        _store.RemoveAllExcept(_accepted.AcceptedIds);
        _store.Save();
        SeenBeforeText.Text = "";
        SetCurrentChain(null);   // a pinned chain is built from the seen pool, now stale
        RefreshActiveContracts();  // also refreshes store counts
    }

    /// <summary>Wipes the accepted-contracts store (the permanent HUD list).</summary>
    private void ClearActive_Click(object sender, RoutedEventArgs e)
    {
        _accepted.Clear();
        _cargoPlan.Clear();   // stowage layout is keyed to accepted contracts
        RefreshActiveContracts();
    }

    /// <summary>Wipes both stores and any pinned chain.</summary>
    private void ClearAll_Click(object sender, RoutedEventArgs e)
    {
        _store.Clear();
        _accepted.Clear();
        _cargoPlan.Clear();
        SeenBeforeText.Text = "";
        SetCurrentChain(null);
        RefreshActiveContracts();
    }

    // ── Cargo stowage planner ─────────────────────────────────────────────
    //
    // A slide-out panel anchored to the Accepted section. One colour-coded box
    // per delivery sits in a palette band at the top; drag a box down into the
    // layout to record where you stowed that cargo. Boxes are all on one Canvas
    // (uniform drag handling); a box counts as "placed" once it's below the band.

    private bool          _cargoOpen;
    private double        _cargoTargetWidth;
    private double        _paletteBottom = 60;  // Y below which a box is "placed"

    // One template box per delivery sits in the palette band (never "placed");
    // clicking one drops a placed clone into the hold layout. Both kinds live in
    // this one collection so a single drag/canvas handles them uniformly.
    private readonly System.Collections.ObjectModel.ObservableCollection<CargoBox> _cargoBoxes = new();

    /// <summary>Rebuilds the palette templates + placed clones from accepted deliveries.</summary>
    private void RefreshCargoPlanner()
    {
        if (CargoBoxes is null) return;   // can run mid-init before the element exists

        if (CargoBoxes.ItemsSource != _cargoBoxes) CargoBoxes.ItemsSource = _cargoBoxes;

        var templates = _accepted.GetDeliveryBoxes();   // one per commodity/contract/dest
        var clones    = _cargoPlan.Materialize(templates);

        _cargoBoxes.Clear();
        foreach (var t in templates) _cargoBoxes.Add(t);
        foreach (var c in clones)    _cargoBoxes.Add(c);

        FlowPalette();
        SizeDeleteZone();
    }

    /// <summary>
    /// Lays the template boxes out in a row (wrapping) inside the palette band, then
    /// sizes the band — and the "placed" threshold — to fit the rows used.
    /// </summary>
    private void FlowPalette()
    {
        double avail = (_cargoTargetWidth > 0 ? _cargoTargetWidth : 320) - 28;
        const double gap = 8;

        double x = gap, y = gap, rowH = 0, bottom = 44 + 2 * gap;
        foreach (var b in _cargoBoxes.Where(b => !b.Placed))
        {
            if (x + b.BoxWidth > avail && x > gap) { x = gap; y += rowH + gap; rowH = 0; }
            b.X   = x;
            b.Y   = y;
            x    += b.BoxWidth + gap;
            rowH  = Math.Max(rowH, b.BoxHeight);
            bottom = y + rowH + gap;
        }

        _paletteBottom = bottom;
        if (PaletteBand is not null) PaletteBand.Height = bottom;
    }

    /// <summary>Sizes the delete drop zone to at least twice the biggest box.</summary>
    private void SizeDeleteZone()
    {
        if (DeleteZone is null) return;
        double maxW = _cargoBoxes.Count > 0 ? _cargoBoxes.Max(b => b.BoxWidth) : 60;
        double maxH = _cargoBoxes.Count > 0 ? _cargoBoxes.Max(b => b.BoxHeight) : 44;
        DeleteZone.Width  = maxW * 2;
        DeleteZone.Height = maxH * 2;
    }

    private void CargoPlanner_Click(object sender, RoutedEventArgs e)
    {
        if (_cargoOpen) { CloseCargoPlanner(); return; }
        OpenCargoPlanner();
    }

    private void OpenCargoPlanner()
    {
        _cargoOpen = true;
        CargoPlanner.Visibility = Visibility.Visible;
        PositionCargoPlanner();
        RefreshCargoPlanner();
        LoadStowageBackground();
        AnimateCargoWidth(0, _cargoTargetWidth);
        Logger.Info($"Cargo planner opened ({_cargoBoxes.Count} boxes)");
    }

    private void CloseCargoPlanner()
    {
        _cargoOpen = false;
        AnimateCargoWidth(CargoPlanner.ActualWidth, 0,
            () => CargoPlanner.Visibility = Visibility.Collapsed);
    }

    /// <summary>Re-positions an already-open planner after the HUD moves.</summary>
    private void ReanchorCargoPlanner()
    {
        PositionCargoPlanner();
        CargoPlanner.BeginAnimation(WidthProperty, null);  // drop any held animation
        CargoPlanner.Width = _cargoTargetWidth;
        FlowPalette();
    }

    /// <summary>
    /// Anchors the planner flush against the HUD, vertically aligned with the
    /// Accepted section, extending toward whichever side has more room and
    /// stopping 5% short of that screen edge.
    /// </summary>
    private void PositionCargoPlanner()
    {
        var hudTL = HudPanel.TransformToVisual(this).Transform(new WpfPoint(0, 0));
        var hudBR = HudPanel.TransformToVisual(this)
            .Transform(new WpfPoint(HudPanel.ActualWidth, HudPanel.ActualHeight));

        double winW      = ActualWidth;
        double inset     = winW * 0.05;
        double roomRight = winW - hudBR.X;
        double roomLeft  = hudTL.X;

        // Vertically span the whole HUD panel.
        double top    = hudTL.Y;
        double height = Math.Max(180, hudBR.Y - hudTL.Y);

        double left, width;
        if (roomRight >= roomLeft)
        {
            left  = hudBR.X;
            width = Math.Max(180, roomRight - inset);
        }
        else
        {
            left  = inset;
            width = Math.Max(180, hudTL.X - inset);
        }

        CargoPlanner.HorizontalAlignment = System.Windows.HorizontalAlignment.Left;
        CargoPlanner.VerticalAlignment   = System.Windows.VerticalAlignment.Top;
        CargoPlanner.Margin = new Thickness(left, top, 0, 0);
        CargoPlanner.Height = height;
        _cargoTargetWidth   = width;
    }

    private void AnimateCargoWidth(double from, double to, Action? done = null)
    {
        var anim = new DoubleAnimation(from, to, new Duration(TimeSpan.FromMilliseconds(180)));
        if (done is not null) anim.Completed += (_, _) => done();
        CargoPlanner.BeginAnimation(WidthProperty, anim);
    }

    private void ClearCargoLayout_Click(object sender, RoutedEventArgs e)
    {
        // Clears the box placements only — the captured backdrop is left alone.
        _cargoPlan.Clear();
        RefreshCargoPlanner();
    }

    private void ClearStowageBg_Click(object sender, RoutedEventArgs e)
    {
        StowageBackground.Source     = null;
        StowageBackground.Visibility = Visibility.Collapsed;
        try { File.Delete(ScreenshotService.StowagePath(_selectedShip)); } catch (IOException) { }
        Logger.Info($"Stowage background cleared for {_selectedShip}");
    }

    // ── Stowage capture ────────────────────────────────────────────────────
    //
    // The "Capture" button (and Ctrl+Shift+G while the planner is open) hides the
    // whole overlay — app and planner — so it's out of frame, waits 4 seconds for
    // the user to frame the in-game cargo hold and let lighting render (10s), then snaps the screen into the
    // selected ship's backdrop and reappears showing it. No OCR/parse.

    private const int StowageCountdownSeconds = 10;
    private bool _stowageCapturing;

    private void StowageCapture_Click(object sender, RoutedEventArgs e) => CaptureStowageBackground();

    /// <summary>
    /// Hides the overlay (app + planner), waits 4s so the user can frame the in-game
    /// hold, captures the screen into the selected ship's stowage backdrop, then
    /// restores the overlay showing the new background.
    /// </summary>
    private void CaptureStowageBackground()
    {
        if (_stowageCapturing) return;
        _stowageCapturing = true;

        Logger.Info($"Stowage capture — hiding overlay, {StowageCountdownSeconds}s before grab ({_selectedShip})");
        Visibility = Visibility.Hidden;

        Dispatcher.InvokeAsync(async () =>
        {
            try
            {
                await Task.Delay(StowageCountdownSeconds * 1000);
                ScreenshotService.CaptureStowage(_selectedShip);
                Visibility = Visibility.Visible;
                LoadStowageBackground();
                SetStatus($"Stowage background captured for {_selectedShip}");
                ShowFlash(true);
            }
            catch (Exception ex)
            {
                Logger.Error(ex);
                Visibility = Visibility.Visible;
                StatusText.Text = "Error — see log";
            }
            finally
            {
                _stowageCapturing = false;
            }
        });
    }

    /// <summary>Loads the selected ship's saved stowage screenshot (if any) into the planner backdrop.</summary>
    private void LoadStowageBackground()
    {
        var path = ScreenshotService.StowagePath(_selectedShip);
        if (!File.Exists(path))
        {
            StowageBackground.Source     = null;
            StowageBackground.Visibility = Visibility.Collapsed;
            return;
        }

        // Cache on load so the file isn't locked (re-grab/clear overwrites it).
        var bmp = new System.Windows.Media.Imaging.BitmapImage();
        bmp.BeginInit();
        bmp.CacheOption  = System.Windows.Media.Imaging.BitmapCacheOption.OnLoad;
        bmp.CreateOptions = System.Windows.Media.Imaging.BitmapCreateOptions.IgnoreImageCache;
        bmp.UriSource    = new Uri(path);
        bmp.EndInit();

        StowageBackground.Source     = bmp;
        StowageBackground.Visibility = Visibility.Visible;
    }

    // ── Box drag/drop ──────────────────────────────────────────────────────

    private CargoBox? _dragBox;
    private WpfPoint  _boxDragStart;
    private double    _boxStartX, _boxStartY;

    private void CargoBox_MouseDown(object sender, System.Windows.Input.MouseButtonEventArgs e)
    {
        if (sender is not FrameworkElement fe || fe.DataContext is not CargoBox box) return;

        if (box.Placed)
        {
            // An existing clone in the hold layout — drag it to reposition.
            _dragBox = box;
        }
        else
        {
            // A palette template — drop a fresh clone and drag that; the template
            // stays put so the user can make as many copies as they need.
            var clone = new CargoBox
            {
                Key            = box.Key,
                Commodity      = box.Commodity,
                ContractTitle  = box.ContractTitle,
                ContractReward = box.ContractReward,
                Scu            = box.Scu,
                Color          = box.Color,
                X              = box.X,
                Y              = box.Y,
                Angle          = box.Angle,
            };
            _cargoBoxes.Add(clone);
            _dragBox = clone;
        }

        _boxDragStart = e.GetPosition(CargoArea);
        _boxStartX    = _dragBox.X;
        _boxStartY    = _dragBox.Y;

        fe.CaptureMouse();
        fe.MouseMove         += CargoBox_MouseMove;
        fe.MouseLeftButtonUp += CargoBox_MouseUp;
        e.Handled = true;
    }

    // Right-click rotates the box footprint 90°. Toggles 0↔90, so a second
    // click brings it back. Works mid-drag (the box holds mouse capture) or on
    // a box sitting at rest. The center-anchored RotateTransform keeps the box
    // pinned in place as it spins.
    private void CargoBox_RotateClick(object sender, System.Windows.Input.MouseButtonEventArgs e)
    {
        var box = _dragBox
                  ?? (sender as FrameworkElement)?.DataContext as CargoBox;
        if (box is null) return;

        box.Angle = box.Angle == 0 ? 90 : 0;
        _cargoPlan.SaveLayout(_cargoBoxes);
        e.Handled = true;
    }

    private void CargoBox_MouseMove(object sender, System.Windows.Input.MouseEventArgs e)
    {
        if (_dragBox is null) return;
        var delta = e.GetPosition(CargoArea) - _boxDragStart;
        _dragBox.X = Math.Max(0, _boxStartX + delta.X);
        _dragBox.Y = Math.Max(0, _boxStartY + delta.Y);
    }

    private void CargoBox_MouseUp(object sender, System.Windows.Input.MouseButtonEventArgs e)
    {
        if (sender is FrameworkElement fe)
        {
            fe.MouseMove         -= CargoBox_MouseMove;
            fe.MouseLeftButtonUp -= CargoBox_MouseUp;
            fe.ReleaseMouseCapture();
        }

        if (_dragBox is not null)
        {
            var  pos      = e.GetPosition(CargoArea);
            bool inBin    = PointInDeleteZone(pos);
            bool inLayout = _dragBox.Y >= _paletteBottom && !inBin;

            if (inLayout)
                _dragBox.Placed = true;        // stowed in the hold layout
            else
                _cargoBoxes.Remove(_dragBox);  // binned, or never left the palette band

            // Serialize the full layout (placed clones only) on every drop.
            _cargoPlan.SaveLayout(_cargoBoxes);
            _dragBox = null;
        }

        e.Handled = true;
    }

    /// <summary>True if a CargoArea-space point falls inside the delete drop zone.</summary>
    private bool PointInDeleteZone(WpfPoint posInCargoArea)
    {
        if (DeleteZone is null || DeleteZone.ActualWidth <= 0) return false;
        var tl = DeleteZone.TransformToVisual(CargoArea).Transform(new WpfPoint(0, 0));
        return posInCargoArea.X >= tl.X && posInCargoArea.X <= tl.X + DeleteZone.ActualWidth
            && posInCargoArea.Y >= tl.Y && posInCargoArea.Y <= tl.Y + DeleteZone.ActualHeight;
    }

    private void SetStatus(string text)
    {
        StatusText.Text = text;
        Logger.Info($"Status: {text}");
    }

    // Flash overlay colours: green on a clean grab, red when an identifier failed
    // to parse. Reused brushes for the debug panel's reward field, too.
    private static readonly System.Windows.Media.Brush OkFlashBrush   = Frozen("#FF44FF88");
    private static readonly System.Windows.Media.Brush ErrFlashBrush  = Frozen("#FFFF4444");
    private static readonly System.Windows.Media.Brush WarnFlashBrush = Frozen("#FFFFE03D"); // yellow
    private static readonly System.Windows.Media.Brush RewardOkBrush = Frozen("#FFFFE066");
    private static readonly System.Windows.Media.Brush ParseFailBrush = Frozen("#FFFF5C5C");

    private static System.Windows.Media.Brush Frozen(string hex)
    {
        var b = (System.Windows.Media.SolidColorBrush)
            new System.Windows.Media.BrushConverter().ConvertFromString(hex)!;
        b.Freeze();
        return b;
    }

    /// <summary>Pulses the screen-edge flash: green when <paramref name="ok"/>, red otherwise.</summary>
    private void ShowFlash(bool ok = true) => Flash(ok ? OkFlashBrush : ErrFlashBrush);

    /// <summary>Pulses the full-screen edge flash in the given colour.</summary>
    private void Flash(System.Windows.Media.Brush brush)
    {
        FlashBorder.Background = brush;

        var anim = new DoubleAnimationUsingKeyFrames();
        anim.KeyFrames.Add(new DiscreteDoubleKeyFrame(0.25, KeyTime.FromTimeSpan(TimeSpan.Zero)));
        anim.KeyFrames.Add(new LinearDoubleKeyFrame(0,    KeyTime.FromTimeSpan(TimeSpan.FromMilliseconds(600))));
        FlashBorder.BeginAnimation(OpacityProperty, anim);
    }
}
