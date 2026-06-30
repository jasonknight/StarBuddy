namespace StarBuddy.Models;

using StarBuddy.Services;

/// <summary>
/// A group of commodities that need to be delivered to / collected from a single location.
/// Used as the ItemsSource for the accepted contracts panel.
/// </summary>
public class LocationGroup
{
    public string              Location    { get; set; } = "";
    public List<CommodityLine> Commodities { get; set; } = new();

    /// <summary>The location name, suffixed with " LD" when it's a known cargo
    /// loading dock (dockable freighter berth) rather than a freight-elevator pad.</summary>
    public string LocationLabel =>
        Starmap.HasLoadingDock(Location) ? $"{Location} LD" : Location;

    /// <summary>Sum of all Total values for this location.</summary>
    public int TotalScu => Commodities.Sum(c => c.Total);

    /// <summary>Sum of all Done values for this location.</summary>
    public int DoneScu => Commodities.Sum(c => c.Total > 0 ? c.Done : 0);

    /// <summary>
    /// Progress label for the location header (blank if nothing here has a
    /// known quantity — e.g. a pure collect/pickup location).
    /// </summary>
    public string ScuLabel => TotalScu > 0 ? $"{DoneScu}/{TotalScu}" : "";

    /// <summary>
    /// When true the user has marked this whole stop "Done" on the HUD: only the
    /// location name and the Done toggle stay visible, the commodity lines (and SCU
    /// total) collapse to keep the often-long panel tidy. Re-toggling restores it
    /// (the contracts are untouched — this is a display-only fold). Set by the
    /// store at render time from the set of done stops tracked in OverlayWindow.
    /// </summary>
    public bool Done { get; set; }

    /// <summary>Stable identity for the done set — the canonical stop name so the
    /// fold survives OCR location truncation differing between grabs.</summary>
    public string DoneKey => Starmap.ResolveName(Location)?.Name ?? Location;

    /// <summary>
    /// When true the user has rolled this stop up with its ▲/▼ chevron — a purely
    /// visual collapse that hides the commodity lines (but keeps the location and SCU
    /// total) to shorten a long panel. Independent of <see cref="Done"/>: it carries no
    /// "finished" meaning and isn't persisted. Set at render time from the collapsed-stop
    /// set tracked in OverlayWindow, keyed (like the done fold) on <see cref="DoneKey"/>.
    /// </summary>
    public bool Collapsed { get; set; }

    /// <summary>Collapses the SCU total and commodity lines when the stop is Done.</summary>
    public System.Windows.Visibility CommoditiesVisibility =>
        Done ? System.Windows.Visibility.Collapsed : System.Windows.Visibility.Visible;

    /// <summary>Visibility of the commodity lines: hidden when the stop is either folded
    /// Done or rolled up with the chevron. The location name, SCU total and chevron stay.</summary>
    public System.Windows.Visibility BodyVisibility =>
        Done || Collapsed ? System.Windows.Visibility.Collapsed : System.Windows.Visibility.Visible;

    /// <summary>Chevron glyph for the collapse toggle: ▼ when rolled up, ▲ when open.</summary>
    public string CollapseGlyph => Collapsed ? "▼" : "▲";
}

/// <summary>A commodity row that can drive the SCU box-breakdown calculator: it has a
/// commodity name and a total SCU figure to divide into boxes. Implemented by both the
/// accepted-panel <see cref="CommodityLine"/> and the route-chain
/// <see cref="StopBreakdownLine"/>, so the same <c>Commodity_Click</c> handler serves both.</summary>
public interface IScuLine
{
    string Commodity { get; }
    int    Total     { get; }
}

public class CommodityLine : IScuLine
{
    public int    Done      { get; set; }  // current progress (numerator)
    public int    Total     { get; set; }  // total needed (denominator)
    public string Commodity { get; set; } = "";
    public string Action    { get; set; } = ""; // "Deliver" or "Collect"

    /// <summary>Owning contract's vivid colour, as an #AARRGGBB hex string.</summary>
    public string Color { get; set; } = "#FFCCDDEE";

    /// <summary>Stable per-contract order index, used to keep one contract's lines together.</summary>
    public int ContractOrder { get; set; }

    /// <summary>Single-letter action marker: "D" deliver, "C" collect.</summary>
    public string ActionCode =>
        Action.Equals("Deliver", StringComparison.OrdinalIgnoreCase) ? "D" : "C";

    /// <summary>Progress "done/total", or blank when there's no known quantity.</summary>
    public string Progress => Total > 0 ? $"{Done}/{Total}" : "";

    /// <summary>The contract's colour as a frozen brush for binding the commodity name.</summary>
    private System.Windows.Media.Brush? _brush;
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
