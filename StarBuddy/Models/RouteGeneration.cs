namespace StarBuddy.Models;

/// <summary>
/// One generated set of routes — the cached result of a single "Regen" run, plus the
/// inputs it was produced from. This is what the Route Finder shows.
///
/// Route generation is deliberately <b>manual and sticky</b>: clustering only ever runs
/// when the user clicks Regen, and the result is held here (and persisted across
/// sessions) until the next Regen replaces it. Opening the overlay, toggling a filter, or
/// changing the ship never recomputes — those just set the inputs the <i>next</i> Regen
/// will use. Keeping a generation frozen means it doubles as a record of what you last
/// planned, which you can come back to without it silently changing under you.
/// </summary>
public class RouteGeneration
{
    /// <summary>The routes produced, ranked and dock-filtered exactly as shown.</summary>
    public List<RouteCluster> Clusters { get; set; } = new();

    /// <summary>Ship cargo cap used for this generation.</summary>
    public int MaxScu { get; set; }

    /// <summary>"From here only" origin, or null when the filter was off.</summary>
    public string? Origin { get; set; }

    /// <summary>"From here only" was on but no current location was known (no anchor).</summary>
    public bool HereNoLoc { get; set; }

    /// <summary>"Loading Docks only" filter was applied.</summary>
    public bool DockOnly { get; set; }

    /// <summary>How many contracts were in the store when this was generated.</summary>
    public int ContractCount { get; set; }

    /// <summary>When this set was generated (shown so old generations are recognisable).</summary>
    public DateTime GeneratedAt { get; set; }
}
