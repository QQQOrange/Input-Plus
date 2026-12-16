namespace InputPlus.HoldDrag;

/// <summary>
/// Sizing reply values handed to the host adapter as the message wParam for a
/// live-resize query.  Numeric values are the public operating-system contract
/// (edge, then corner order); the incubator itself never sends a message.
/// </summary>
public enum SizingEdge
{
    Left = 1,
    Right = 2,
    Top = 3,
    TopLeft = 4,
    TopRight = 5,
    Bottom = 6,
    BottomLeft = 7,
    BottomRight = 8,
}

/// <summary>Character cell size of a grid-quantized window, in pixels.</summary>
public readonly record struct CellMetrics(int CellWidth, int CellHeight)
{
    public bool IsValid => CellWidth > 0 && CellHeight > 0;

    public (int Columns, int Rows) CellsIn(Rect rect) =>
        IsValid
            ? ((int)Math.Round(rect.Width / CellWidth, MidpointRounding.AwayFromZero),
               (int)Math.Round(rect.Height / CellHeight, MidpointRounding.AwayFromZero))
            : (0, 0);
}

/// <summary>
/// Pure logic for grid-rebound windows (terminals, console hosts): derives the
/// sizing reply from sticky zone weights instead of a lookup table, and snaps
/// the resulting rectangle onto whole character cells while keeping the
/// anchored edges fixed.
/// </summary>
public static class ConsoleGridRebound
{
    public const double DominanceThreshold = 0.5;

    /// <summary>
    /// Derive the sizing reply from per-axis anchor weights: on each axis the
    /// low or high role must be the largest weight and exceed the dominance
    /// threshold; otherwise the axis stays centred.  A fully centred grid still
    /// replies with the bottom-right corner.
    /// </summary>
    public static SizingEdge FromWeights(EdgeWeights weights, double dominanceThreshold = DominanceThreshold)
    {
        int x = EdgeRole(weights.LowX, weights.MidX, weights.HighX, dominanceThreshold);
        int y = EdgeRole(weights.LowY, weights.MidY, weights.HighY, dominanceThreshold);
        return (x, y) switch
        {
            (-1, -1) => SizingEdge.TopLeft,
            (-1, 0) => SizingEdge.Left,
            (-1, 1) => SizingEdge.BottomLeft,
            (0, -1) => SizingEdge.Top,
            (0, 1) => SizingEdge.Bottom,
            (1, -1) => SizingEdge.TopRight,
            (1, 0) => SizingEdge.Right,
            _ => SizingEdge.BottomRight,
        };
    }

    public static SizingEdge FromEdges(ResizeEdges edges)
    {
        bool left = (edges & ResizeEdges.Left) != 0;
        bool right = (edges & ResizeEdges.Right) != 0;
        bool top = (edges & ResizeEdges.Top) != 0;
        bool bottom = (edges & ResizeEdges.Bottom) != 0;
        int x = left && !right ? -1 : right && !left ? 1 : 0;
        int y = top && !bottom ? -1 : bottom && !top ? 1 : 0;
        return FromWeights(new EdgeWeights(
            x < 0 ? 1.0 : 0.0, x == 0 ? 1.0 : 0.0, x > 0 ? 1.0 : 0.0,
            y < 0 ? 1.0 : 0.0, y == 0 ? 1.0 : 0.0, y > 0 ? 1.0 : 0.0));
    }

    public static int WParamOf(SizingEdge edge) => (int)edge;

    public static SizingEdge FromWParam(int value) =>
        value is >= 1 and <= 8 ? (SizingEdge)value : SizingEdge.BottomRight;

    /// <summary>
    /// Snap the moving axes of <paramref name="proposed"/> to whole cells of
    /// <paramref name="cells"/>.  Anchored edges keep their position from
    /// <paramref name="original"/>; each resized axis keeps at least one cell
    /// and rounds to the nearest cell count.
    /// </summary>
    public static Rect Rebound(Rect original, Rect proposed, ResizeEdges edges, CellMetrics cells)
    {
        if (!cells.IsValid) return proposed;
        double left = original.Left;
        double top = original.Top;
        double right = original.Right;
        double bottom = original.Bottom;

        if ((edges & (ResizeEdges.Left | ResizeEdges.Right)) != 0)
        {
            double width = SnapSpan(proposed.Width, cells.CellWidth);
            if ((edges & ResizeEdges.Left) != 0) left = right - width;
            else right = left + width;
        }
        if ((edges & (ResizeEdges.Top | ResizeEdges.Bottom)) != 0)
        {
            double height = SnapSpan(proposed.Height, cells.CellHeight);
            if ((edges & ResizeEdges.Top) != 0) top = bottom - height;
            else bottom = top + height;
        }
        return Rect.FromEdges(left, top, right, bottom);
    }

    private static double SnapSpan(double span, int cell)
    {
        double snapped = Math.Round(span / cell, MidpointRounding.AwayFromZero) * cell;
        return snapped < cell ? cell : snapped;
    }

    private static int EdgeRole(double low, double mid, double high, double threshold)
    {
        if (low >= mid && low >= high) return low > threshold ? -1 : 0;
        if (high >= low && high >= mid) return high > threshold ? 1 : 0;
        return 0;
    }
}
