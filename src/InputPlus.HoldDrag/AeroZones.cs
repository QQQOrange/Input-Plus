namespace InputPlus.HoldDrag;

/// <summary>Screen-edge dock regions a dragged window can be magnetised into.</summary>
public enum AeroDockZone
{
    None = 0,
    Maximize,
    LeftHalf,
    RightHalf,
    TopHalf,
    BottomHalf,
    TopLeftQuarter,
    TopRightQuarter,
    BottomLeftQuarter,
    BottomRightQuarter,
}

/// <summary>
/// Pure screen-edge dock zone geometry.  Cursor positions within the edge or
/// corner bands of the monitor bounds map to a dock zone; each zone maps to a
/// work-area rectangle.  No Win32, no state: the drag controller asks for a
/// zone on every move and falls back to ordinary pointer tracking when the
/// pointer leaves every band, which naturally restores the original size.
/// </summary>
public static class AeroZones
{
    /// <summary>Zone at the pointer position, or <see cref="AeroDockZone.None"/> outside all bands.</summary>
    public static AeroDockZone Classify(PointD cursor, Rect monitorBounds, SnapTuning? tuning = null)
    {
        SnapTuning t = (tuning ?? SnapTuning.Default).Normalize();
        if (!t.AeroZones || t.AeroEdgeBandPx <= 0.0) return AeroDockZone.None;
        double edge = t.AeroEdgeBandPx;
        double corner = Math.Max(edge, t.AeroCornerBandPx);

        bool nearLeft = cursor.X - monitorBounds.Left <= edge;
        bool nearRight = monitorBounds.Right - cursor.X <= edge;
        bool nearTop = cursor.Y - monitorBounds.Top <= edge;
        bool nearBottom = monitorBounds.Bottom - cursor.Y <= edge;

        bool cornerLeft = cursor.X - monitorBounds.Left <= corner;
        bool cornerRight = monitorBounds.Right - cursor.X <= corner;
        bool cornerTop = cursor.Y - monitorBounds.Top <= corner;
        bool cornerBottom = monitorBounds.Bottom - cursor.Y <= corner;

        bool inCornerX = cornerLeft || cornerRight;
        bool inCornerY = cornerTop || cornerBottom;

        // Corners win over plain edges: a pointer in the top-left corner band is
        // a quarter dock even though it also sits on the left and top edges.
        if (inCornerX && inCornerY)
        {
            if (cornerLeft && cornerTop) return AeroDockZone.TopLeftQuarter;
            if (cornerRight && cornerTop) return AeroDockZone.TopRightQuarter;
            if (cornerLeft && cornerBottom) return AeroDockZone.BottomLeftQuarter;
            return AeroDockZone.BottomRightQuarter;
        }
        // A top-edge hit outside the corner band maximises; side and bottom
        // edges give the corresponding half.
        if (nearLeft) return AeroDockZone.LeftHalf;
        if (nearRight) return AeroDockZone.RightHalf;
        if (nearTop) return AeroDockZone.Maximize;
        if (nearBottom) return AeroDockZone.BottomHalf;
        return AeroDockZone.None;
    }

    /// <summary>Work-area rectangle for a dock zone; <see cref="AeroDockZone.None"/> yields <paramref name="workArea"/>.</summary>
    public static Rect TargetRect(AeroDockZone zone, Rect workArea)
    {
        double halfWidth = Math.Floor(workArea.Width * 0.5);
        double halfHeight = Math.Floor(workArea.Height * 0.5);
        double rightHalfWidth = workArea.Width - halfWidth;
        double bottomHalfHeight = workArea.Height - halfHeight;
        return zone switch
        {
            AeroDockZone.Maximize => workArea,
            AeroDockZone.LeftHalf => Rect.FromEdges(workArea.Left, workArea.Top, workArea.Left + halfWidth, workArea.Bottom),
            AeroDockZone.RightHalf => Rect.FromEdges(workArea.Left + halfWidth, workArea.Top, workArea.Right, workArea.Bottom),
            AeroDockZone.TopHalf => Rect.FromEdges(workArea.Left, workArea.Top, workArea.Right, workArea.Top + halfHeight),
            AeroDockZone.BottomHalf => Rect.FromEdges(workArea.Left, workArea.Top + halfHeight, workArea.Right, workArea.Bottom),
            AeroDockZone.TopLeftQuarter => Rect.FromEdges(workArea.Left, workArea.Top, workArea.Left + halfWidth, workArea.Top + halfHeight),
            AeroDockZone.TopRightQuarter => Rect.FromEdges(workArea.Left + halfWidth, workArea.Top, workArea.Left + halfWidth + rightHalfWidth, workArea.Top + halfHeight),
            AeroDockZone.BottomLeftQuarter => Rect.FromEdges(workArea.Left, workArea.Top + halfHeight, workArea.Left + halfWidth, workArea.Top + halfHeight + bottomHalfHeight),
            AeroDockZone.BottomRightQuarter => Rect.FromEdges(workArea.Left + halfWidth, workArea.Top + halfHeight, workArea.Left + halfWidth + rightHalfWidth, workArea.Top + halfHeight + bottomHalfHeight),
            _ => workArea,
        };
    }

    /// <summary>
    /// Pointer-position dock used by the double-click gesture: the window
    /// rectangle is split into a 3 x 3 grid and the cell under the pointer
    /// names the dock target.  The centre cell returns null (no change), so
    /// double-clicking a side/corner tile docks that half or quarter.
    /// </summary>
    public static AeroDockZone DockByPosition(Rect window, PointD point)
    {
        if (window.Width <= 0.0 || window.Height <= 0.0) return AeroDockZone.None;
        if (!window.Contains(point.X, point.Y)) return AeroDockZone.None;
        double ux = (point.X - window.Left) / window.Width;
        double uy = (point.Y - window.Top) / window.Height;
        int col = ux < 1.0 / 3.0 ? 0 : (ux > 2.0 / 3.0 ? 2 : 1);
        int row = uy < 1.0 / 3.0 ? 0 : (uy > 2.0 / 3.0 ? 2 : 1);
        return (col, row) switch
        {
            (0, 0) => AeroDockZone.TopLeftQuarter,
            (1, 0) => AeroDockZone.TopHalf,
            (2, 0) => AeroDockZone.TopRightQuarter,
            (0, 1) => AeroDockZone.LeftHalf,
            (2, 1) => AeroDockZone.RightHalf,
            (0, 2) => AeroDockZone.BottomLeftQuarter,
            (1, 2) => AeroDockZone.BottomHalf,
            (2, 2) => AeroDockZone.BottomRightQuarter,
            _ => AeroDockZone.None,
        };
    }
}
