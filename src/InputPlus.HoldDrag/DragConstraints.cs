namespace InputPlus.HoldDrag;

/// <summary>Keyboard modifiers that alter an active drag step.</summary>
[Flags]
public enum DragModifiers
{
    None = 0,
    Control = 1,
    Shift = 2,
    Alt = 4,
    /// <summary>Space held during a drag: temporarily disables all snapping and dock zones.</summary>
    Space = 8,
}

/// <summary>
/// Pure constraint helpers.  Control clamps the pointer into the origin
/// monitor's full bounds (not just the work area, so dragging under a taskbar
/// stays possible); Shift locks the drag delta to its dominant axis (ties
/// belong to the horizontal axis) and selects the fine wheel-zoom step; Space
/// suspends snapping for the current drag.
/// </summary>
public static class DragConstraints
{
    public static PointD ClampToBounds(Rect bounds, PointD point) =>
        new(Math.Clamp(point.X, bounds.Left, bounds.Right), Math.Clamp(point.Y, bounds.Top, bounds.Bottom));

    public static PointD ClampToWorkArea(Rect workArea, PointD point) => ClampToBounds(workArea, point);

    public static PointD LockAxis(PointD delta) =>
        Math.Abs(delta.X) >= Math.Abs(delta.Y) ? new PointD(delta.X, 0.0) : new PointD(0.0, delta.Y);

    public static bool ClampsCursor(DragModifiers modifiers) => (modifiers & DragModifiers.Control) != 0;

    public static bool LocksAxis(DragModifiers modifiers) => (modifiers & DragModifiers.Shift) != 0;

    /// <summary>Shift selects the fine wheel-zoom step.</summary>
    public static bool FineZoom(DragModifiers modifiers) => (modifiers & DragModifiers.Shift) != 0;

    /// <summary>Space temporarily suspends snapping and dock zones for the active drag.</summary>
    public static bool SuppressesSnap(DragModifiers modifiers) => (modifiers & DragModifiers.Space) != 0;

    /// <summary>
    /// Constrain a raw pointer sample relative to the gesture anchor: clamp to
    /// the origin monitor bounds first (Control), then lock the delta to one
    /// axis (Shift) while keeping the anchor attached to the pointer.
    /// </summary>
    public static PointD Constrain(PointD cursor, PointD anchor, DragModifiers modifiers, Rect clampBounds)
    {
        PointD p = ClampsCursor(modifiers) ? ClampToBounds(clampBounds, cursor) : cursor;
        if (LocksAxis(modifiers))
        {
            p = anchor + LockAxis(p - anchor);
        }
        return p;
    }
}
