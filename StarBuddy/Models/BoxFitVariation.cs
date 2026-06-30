namespace StarBuddy.Models;

/// <summary>
/// One row of the commodity SCU box breakdown: the fewest-box exact fill of a
/// required amount when boxes are capped at <see cref="MaxSize"/> (and every
/// smaller power-of-two size down to 1 is available). Used as the ItemsSource for
/// the box-fit list in the commodity breakdown slide-out.
/// </summary>
public class BoxFitVariation
{
    /// <summary>Largest box size allowed in this variation (32, 16, 8, 4, 2 or 1).</summary>
    public int MaxSize { get; set; }

    /// <summary>The split as "3×32 + 1×4", largest box first (— when nothing to pack).</summary>
    public string SplitLabel { get; set; } = "";

    /// <summary>Total number of boxes in this split.</summary>
    public int BoxCount { get; set; }

    /// <summary>Left-column label for the cap, e.g. "≤32".</summary>
    public string MaxLabel => $"≤{MaxSize}";

    /// <summary>Box-count caption, correctly pluralized.</summary>
    public string CountLabel => $"{BoxCount} box{(BoxCount == 1 ? "" : "es")}";
}
