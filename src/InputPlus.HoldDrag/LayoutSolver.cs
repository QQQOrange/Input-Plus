namespace InputPlus.HoldDrag;

/// <summary>
/// Pure geometry solvers for window translation, snapping and resizing.
/// No Win32 calls, no state.
/// </summary>
public static class LayoutSolver
{
    /// <summary>
    /// Translation that pulls the window towards the screen anchors weighted by
    /// the cursor's sticky zone weights: each role (low edge, centre, high edge)
    /// aligns the matching window anchor with the matching work-area anchor and
    /// the blended result keeps the motion continuous across zone borders.  Per
    /// axis there are three anchor pairings; combined across axes all nine cells
    /// (low/mid/high x low/mid/high) are reachable.
    /// </summary>
    public static PointD SnapDelta(Rect window, Rect workArea, PointD cursor, DragTuning tuning)
    {
        ArgumentNullException.ThrowIfNull(tuning);
        EdgeWeights weights = EdgeWeights.FromPoint(workArea, cursor);
        return WeightedDelta(window, workArea, weights);
    }

    public static PointD WeightedDelta(Rect window, Rect workArea, EdgeWeights weights)
    {
        double dx = AxisDelta(
            window.Left, window.CenterX, window.Right,
            workArea.Left, workArea.CenterX, workArea.Right,
            weights.LowX, weights.MidX, weights.HighX);
        double dy = AxisDelta(
            window.Top, window.CenterY, window.Bottom,
            workArea.Top, workArea.CenterY, workArea.Bottom,
            weights.LowY, weights.MidY, weights.HighY);
        return new PointD(dx, dy);
    }

    private static double AxisDelta(
        double wLow, double wMid, double wHigh,
        double sLow, double sMid, double sHigh,
        double wl, double wm, double wh)
    {
        return wl * (sLow - wLow) + wm * (sMid - wMid) + wh * (sHigh - wHigh);
    }

    /// <summary>Apply weighted snapping to a proposed window rectangle.</summary>
    public static Rect Snap(Rect proposed, Rect workArea, PointD cursor, DragTuning tuning)
    {
        PointD delta = SnapDelta(proposed, workArea, cursor, tuning);
        return proposed.Translate(delta.X, delta.Y);
    }

    /// <summary>Apply a cursor delta to the chosen resize edges, honouring minimum size.</summary>
    public static Rect Resize(Rect original, ResizeEdges edges, PointD delta, int minWidth, int minHeight)
    {
        double left = original.Left;
        double top = original.Top;
        double right = original.Right;
        double bottom = original.Bottom;

        if ((edges & ResizeEdges.Left) != 0)
        {
            left = Math.Min(left + delta.X, right - minWidth);
        }
        if ((edges & ResizeEdges.Right) != 0)
        {
            right = Math.Max(right + delta.X, left + minWidth);
        }
        if ((edges & ResizeEdges.Top) != 0)
        {
            top = Math.Min(top + delta.Y, bottom - minHeight);
        }
        if ((edges & ResizeEdges.Bottom) != 0)
        {
            bottom = Math.Max(bottom + delta.Y, top + minHeight);
        }
        return Rect.FromEdges(left, top, right, bottom);
    }

    /// <summary>Translate a rectangle by a pointer delta.</summary>
    public static Rect Move(Rect original, PointD dragDelta) => original.Translate(dragDelta.X, dragDelta.Y);
}

/// <summary>
/// Edge magnet helper: keeps a dragged or resized rectangle inside the work
/// area and pulls edges that land within the magnet distance flush to the
/// work-area border.
/// </summary>
public static partial class SnapSolver
{
    public static Rect Contain(Rect rect, Rect workArea, double magnetPx = 0.0)
    {
        double magnet = Math.Max(0.0, magnetPx);
        double x = rect.X;
        double y = rect.Y;
        double width = Math.Min(rect.Width, workArea.Width);
        double height = Math.Min(rect.Height, workArea.Height);

        if (x < workArea.Left) x = workArea.Left;
        if (x + width > workArea.Right) x = workArea.Right - width;
        if (y < workArea.Top) y = workArea.Top;
        if (y + height > workArea.Bottom) y = workArea.Bottom - height;

        if (magnet > 0.0)
        {
            double leftGap = Math.Abs(x - workArea.Left);
            double rightGap = Math.Abs((x + width) - workArea.Right);
            if (leftGap <= magnet) x = workArea.Left;
            if (rightGap <= magnet) x = workArea.Right - width;
            double topGap = Math.Abs(y - workArea.Top);
            double bottomGap = Math.Abs((y + height) - workArea.Bottom);
            if (topGap <= magnet) y = workArea.Top;
            if (bottomGap <= magnet) y = workArea.Bottom - height;
        }
        return new Rect(x, y, width, height);
    }
}
