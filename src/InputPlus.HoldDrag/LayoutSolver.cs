namespace InputPlus.HoldDrag;

/// <summary>
/// Pure geometry solvers for window translation and resizing.  No Win32 calls,
/// no state.  Snapping lives in <see cref="SnapSolver"/> and is strictly
/// threshold based: the window only moves when it actually enters a magnet
/// zone, and otherwise follows the pointer one-to-one.
/// </summary>
public static class LayoutSolver
{
    /// <summary>
    /// Apply a cursor delta to the chosen resize edges, honouring minimum size.
    /// When both opposite edges of an axis are selected (centre-band four-way
    /// expansion), the axis grows/shrinks symmetrically around the original
    /// centre by <c>2 * delta</c>; dragging right/down enlarges rather than
    /// translating the window.
    /// </summary>
    public static Rect Resize(Rect original, ResizeEdges edges, PointD delta, int minWidth, int minHeight)
    {
        double left = original.Left;
        double top = original.Top;
        double right = original.Right;
        double bottom = original.Bottom;

        bool resizeLeft = (edges & ResizeEdges.Left) != 0;
        bool resizeRight = (edges & ResizeEdges.Right) != 0;
        if (resizeLeft && resizeRight)
        {
            double centerX = (original.Left + original.Right) * 0.5;
            double width = Math.Max(minWidth, original.Width + 2.0 * delta.X);
            left = centerX - width * 0.5;
            right = centerX + width * 0.5;
        }
        else if (resizeLeft)
        {
            left = Math.Min(original.Left + delta.X, original.Right - minWidth);
        }
        else if (resizeRight)
        {
            right = Math.Max(original.Right + delta.X, original.Left + minWidth);
        }

        bool resizeTop = (edges & ResizeEdges.Top) != 0;
        bool resizeBottom = (edges & ResizeEdges.Bottom) != 0;
        if (resizeTop && resizeBottom)
        {
            double centerY = (original.Top + original.Bottom) * 0.5;
            double height = Math.Max(minHeight, original.Height + 2.0 * delta.Y);
            top = centerY - height * 0.5;
            bottom = centerY + height * 0.5;
        }
        else if (resizeTop)
        {
            top = Math.Min(original.Top + delta.Y, original.Bottom - minHeight);
        }
        else if (resizeBottom)
        {
            bottom = Math.Max(original.Bottom + delta.Y, original.Top + minHeight);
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
