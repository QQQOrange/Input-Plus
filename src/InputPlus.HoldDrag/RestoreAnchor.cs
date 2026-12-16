namespace InputPlus.HoldDrag;

/// <summary>
/// Remembered normal geometry of a window plus how it was displayed when the
/// gesture started.  Used to restore maximized or minimized windows to their
/// normal size while keeping the grab point proportional.
/// </summary>
public readonly record struct RestoreEntry(Rect Original, bool Maximized, bool Minimized, long Tick)
{
    public static RestoreEntry Normal(Rect original, long tick = 0) => new(original, false, false, tick);
}

/// <summary>
/// Proportional restore anchor.  The grab point is expressed as a ratio inside
/// the bounds the user actually sees (maximized or minimized frame); the normal
/// rectangle is then positioned so the same ratio of the restored window sits
/// under that grab point, and the drag delta is added afterwards.
/// </summary>
public static class RestoreAnchor
{
    public static Rect Restore(Rect currentBounds, Rect normalBounds, PointD grabPoint, PointD dragDelta = default)
    {
        // A pointer outside the visible frame belongs to the nearest frame point.
        var grab = new PointD(
            Math.Clamp(grabPoint.X, currentBounds.Left, currentBounds.Right),
            Math.Clamp(grabPoint.Y, currentBounds.Top, currentBounds.Bottom));
        PointD ratio = RatioIn(currentBounds, grab);
        double width = Math.Max(0.0, normalBounds.Width);
        double height = Math.Max(0.0, normalBounds.Height);
        double left = grab.X - ratio.X * width;
        double top = grab.Y - ratio.Y * height;
        var restored = new Rect(left, top, width, height);
        return restored.Translate(dragDelta.X, dragDelta.Y);
    }

    /// <summary>Cursor position as a clamped ratio of the supplied bounds.</summary>
    public static PointD RatioIn(Rect bounds, PointD point) =>
        new(Relative(point.X, bounds.Left, bounds.Right), Relative(point.Y, bounds.Top, bounds.Bottom));

    private static double Relative(double value, double low, double high)
    {
        double span = high - low;
        if (span <= 0.0 || double.IsNaN(span)) return 0.5;
        return Math.Clamp((value - low) / span, 0.0, 1.0);
    }
}
