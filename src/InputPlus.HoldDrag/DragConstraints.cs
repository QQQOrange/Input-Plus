namespace InputPlus.HoldDrag;

/// <summary>Keyboard modifiers that alter an active drag step.</summary>
[Flags]
public enum DragModifiers
{
    None = 0,
    Control = 1,
    Shift = 2,
    Alt = 4,
}

/// <summary>
/// Pure constraint helpers: Control clamps the pointer into the work area of
/// the monitor under it; Shift locks the drag delta to its dominant axis
/// (ties belong to the horizontal axis, consistent with the diagonal policy).
/// </summary>
public static class DragConstraints
{
    public static PointD ClampToWorkArea(Rect workArea, PointD point) =>
        new(Math.Clamp(point.X, workArea.Left, workArea.Right), Math.Clamp(point.Y, workArea.Top, workArea.Bottom));

    public static PointD LockAxis(PointD delta) =>
        Math.Abs(delta.X) >= Math.Abs(delta.Y) ? new PointD(delta.X, 0.0) : new PointD(0.0, delta.Y);

    public static bool ClampsCursor(DragModifiers modifiers) => (modifiers & DragModifiers.Control) != 0;

    public static bool LocksAxis(DragModifiers modifiers) => (modifiers & DragModifiers.Shift) != 0;

    /// <summary>
    /// Constrain a raw pointer sample relative to the gesture anchor: clamp to
    /// the work area first (Control), then lock the delta to one axis (Shift)
    /// while keeping the anchor attached to the pointer.
    /// </summary>
    public static PointD Constrain(PointD cursor, PointD anchor, DragModifiers modifiers, Rect workArea)
    {
        PointD p = ClampsCursor(modifiers) ? ClampToWorkArea(workArea, cursor) : cursor;
        if (LocksAxis(modifiers))
        {
            p = anchor + LockAxis(p - anchor);
        }
        return p;
    }
}
