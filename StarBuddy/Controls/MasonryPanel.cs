namespace StarBuddy.Controls;

using System.Windows;
using System.Windows.Controls;

/// <summary>
/// A fixed-column "masonry" panel: lays children out in <see cref="Columns"/> equal-width
/// columns, but lets each column flow vertically on its own. Every child is dropped into
/// whichever column is currently shortest, so short cards don't inherit a tall neighbour's
/// height the way <see cref="UniformGrid"/> or <see cref="WrapPanel"/> rows do — the result
/// is horizontally justified but vertically packed with no wasted gaps.
/// </summary>
public class MasonryPanel : Panel
{
    public static readonly DependencyProperty ColumnsProperty =
        DependencyProperty.Register(nameof(Columns), typeof(int), typeof(MasonryPanel),
            new FrameworkPropertyMetadata(2, FrameworkPropertyMetadataOptions.AffectsMeasure | FrameworkPropertyMetadataOptions.AffectsArrange));

    /// <summary>Number of equal-width columns (minimum 1).</summary>
    public int Columns
    {
        get => (int)GetValue(ColumnsProperty);
        set => SetValue(ColumnsProperty, value);
    }

    private int ColCount => System.Math.Max(1, Columns);

    /// <summary>Index of the shortest column, given the running per-column heights.</summary>
    private static int Shortest(double[] heights)
    {
        int best = 0;
        for (int i = 1; i < heights.Length; i++)
            if (heights[i] < heights[best]) best = i;
        return best;
    }

    protected override Size MeasureOverride(Size availableSize)
    {
        int cols = ColCount;
        double colWidth = double.IsInfinity(availableSize.Width) ? availableSize.Width : availableSize.Width / cols;
        var heights = new double[cols];

        foreach (UIElement child in InternalChildren)
        {
            child.Measure(new Size(colWidth, double.PositiveInfinity));
            heights[Shortest(heights)] += child.DesiredSize.Height;
        }

        double maxH = 0;
        foreach (var h in heights) maxH = System.Math.Max(maxH, h);
        double width = double.IsInfinity(availableSize.Width) ? 0 : availableSize.Width;
        return new Size(width, maxH);
    }

    protected override Size ArrangeOverride(Size finalSize)
    {
        int cols = ColCount;
        double colWidth = finalSize.Width / cols;
        var heights = new double[cols];

        foreach (UIElement child in InternalChildren)
        {
            int col = Shortest(heights);
            child.Arrange(new Rect(col * colWidth, heights[col], colWidth, child.DesiredSize.Height));
            heights[col] += child.DesiredSize.Height;
        }

        return finalSize;
    }
}
