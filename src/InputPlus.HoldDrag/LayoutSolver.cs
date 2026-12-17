namespace InputPlus.HoldDrag;

/// <summary>
/// Pure geometry solvers for window translation and resizing.  No Win32 calls,
/// no state.  Snapping lives in <see cref="SnapSolver"/> and is strictly
/// threshold based: the window only moves when it actually enters a magnet
/// zone, and otherwise follows the pointer one-to-one.
/// </summary>
public static class LayoutSolver
{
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
