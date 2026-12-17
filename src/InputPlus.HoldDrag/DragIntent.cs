namespace InputPlus.HoldDrag;

/// <summary>Window resize edges as a bit mask.</summary>
[Flags]
public enum ResizeEdges
{
    None = 0,
    Left = 1,
    Top = 2,
    Right = 4,
    Bottom = 8,
}

public enum DragMode
{
    None = 0,
    Move = 1,
    Resize = 2,
}

/// <summary>Resolved intent for one drag step.</summary>
public sealed record DragIntent
{
    public DragMode Mode { get; init; } = DragMode.None;

    public ResizeEdges Edges { get; init; } = ResizeEdges.None;

    public bool ResizeBothAxes { get; init; }

    public bool AdoptedAxis { get; init; }

    public bool DiagonalPolicyApplied { get; init; }

    public bool ResizesHorizontally => (Edges & (ResizeEdges.Left | ResizeEdges.Right)) != 0;

    public bool ResizesVertically => (Edges & (ResizeEdges.Top | ResizeEdges.Bottom)) != 0;

    public static DragIntent None { get; } = new();

    public static DragIntent Move(bool resizeBothAxes = true) =>
        new() { Mode = DragMode.Move, ResizeBothAxes = resizeBothAxes };

    public static DragIntent Resize(ResizeEdges edges, bool resizeBothAxes, bool adoptedAxis = false, bool diagonalPolicyApplied = false) =>
        new()
        {
            Mode = DragMode.Resize,
            Edges = edges,
            ResizeBothAxes = resizeBothAxes,
            AdoptedAxis = adoptedAxis,
            DiagonalPolicyApplied = diagonalPolicyApplied,
        };
}

/// <summary>
/// Hold-drag tuning.  The first seven members keep the historical numeric
/// defaults of the feature surface; the remainder are the new design's explicit
/// policy knobs (hold delay, resize policy, adoption threshold, minimum size).
/// </summary>
public sealed record DragTuning
{
    public int CenterFraction { get; init; } = 24;
    public int SidesFraction { get; init; } = 255;
    public int MoveTrans { get; init; } = 255;
    public int MoveRate { get; init; } = 2;
    public int ResizeRate { get; init; } = 5;
    public int ResizeCenter { get; init; } = 1;
    public bool ResizeBothAxes { get; init; } = true;
    public int ResizeAxesThreshold { get; init; } = 60;
    public int HoldDelayMs { get; init; } = 150;
    public int MinWindowWidth { get; init; } = 120;
    public int MinWindowHeight { get; init; } = 90;

    /// <summary>Fine wheel-zoom step (percent per notch) used while Shift is held.</summary>
    public int ResizeFineRate { get; init; } = 2;

    /// <summary>0 = off, 1 = re-maximise on the target monitor while dragging a maximised window, 2 = also restore after one second.</summary>
    public int AutoRemaximize { get; init; } = 1;

    /// <summary>Bring the dragged window to the foreground when the drag begins.</summary>
    public bool AutoFocus { get; init; }

    /// <summary>Optional pause (ms) after each committed geometry frame; 0 disables throttling.</summary>
    public int RefreshDelayMs { get; init; }

    public static DragTuning Default { get; } = new();

    /// <summary>Resize hot-zone fraction computed as CenterFraction / SidesFraction (24/255).</summary>
    public double ResizeZoneRatio => CenterFraction / (double)Math.Max(1, SidesFraction);

    /// <summary>Internal name for the drag-time alpha carried by <see cref="MoveTrans"/>.</summary>
    public int AlphaDuringDrag => Math.Clamp(MoveTrans, 0, Translucency.OpaqueAlpha);

    /// <summary>Translucency policy; 255 in <see cref="MoveTrans"/> means "leave opacity alone".</summary>
    public Translucency Translucency => Translucency.FromAlpha(MoveTrans);

    public DragTuning Normalize()
    {
        int policy = ResizeCenter is >= 0 and <= 3 ? ResizeCenter : 1;
        return this with
        {
            CenterFraction = Math.Clamp(CenterFraction, 0, 512),
            SidesFraction = Math.Clamp(SidesFraction, 1, 1024),
            MoveTrans = Math.Clamp(MoveTrans, 0, 255),
            MoveRate = Math.Clamp(MoveRate, 1, 32),
            ResizeRate = Math.Clamp(ResizeRate, 1, 32),
            ResizeCenter = policy,
            ResizeAxesThreshold = Math.Clamp(ResizeAxesThreshold, 0, 4000),
            HoldDelayMs = Math.Clamp(HoldDelayMs, 0, 2000),
            MinWindowWidth = Math.Clamp(MinWindowWidth, 1, 4000),
            MinWindowHeight = Math.Clamp(MinWindowHeight, 1, 4000),
            ResizeFineRate = Math.Clamp(ResizeFineRate, 1, 32),
            AutoRemaximize = Math.Clamp(AutoRemaximize, 0, 2),
            RefreshDelayMs = Math.Clamp(RefreshDelayMs, 0, 255),
        };
    }
}

/// <summary>
/// Pure decision layer: given the window rectangle at gesture start, the current
/// pointer and the pointer delta, decide between moving and resizing (and which
/// edges).  Geometry uses double precision; the diagonal tie test is kept in
/// integer arithmetic exactly as specified.
/// </summary>
public static class DragIntentClassifier
{
    public static DragIntent Classify(Rect window, PointD cursor, PointD dragDelta, DragTuning tuning)
    {
        ArgumentNullException.ThrowIfNull(tuning);
        DragTuning t = tuning.Normalize();

        if (!window.Contains(cursor.X, cursor.Y)) return DragIntent.Move(t.ResizeBothAxes);

        double ratio = t.ResizeZoneRatio;
        double zoneX = window.Width * ratio;
        double zoneY = window.Height * ratio;

        double dLeft = cursor.X - window.Left;
        double dRight = window.Right - cursor.X;
        double dTop = cursor.Y - window.Top;
        double dBottom = window.Bottom - cursor.Y;

        ResizeEdges edges = ResizeEdges.None;
        if (dLeft <= zoneX && dLeft <= dRight) edges |= ResizeEdges.Left;
        if (dRight <= zoneX && dRight < dLeft) edges |= ResizeEdges.Right;
        if (dTop <= zoneY && dTop <= dBottom) edges |= ResizeEdges.Top;
        if (dBottom <= zoneY && dBottom < dTop) edges |= ResizeEdges.Bottom;

        if (edges == ResizeEdges.None)
        {
            // No edge band was hit: generic classification is a move.  The
            // centre-band resize policies only apply when the session's action
            // is pinned to resize (see <see cref="ClassifyWithForce"/>).
            return DragIntent.Move(t.ResizeBothAxes);
        }

        bool horizontal = (edges & (ResizeEdges.Left | ResizeEdges.Right)) != 0;
        bool vertical = (edges & (ResizeEdges.Top | ResizeEdges.Bottom)) != 0;

        if (t.ResizeCenter == 3 && horizontal && vertical)
        {
            // Cold-path diagonal policy: integer comparison dy*w <= h*dx decides
            // which single axis describes the drag; the other edge is dropped.
            long adx = (long)Math.Round(Math.Abs(dragDelta.X));
            long ady = (long)Math.Round(Math.Abs(dragDelta.Y));
            long w = (long)Math.Round(window.Width);
            long h = (long)Math.Round(window.Height);
            bool horizontalDominant = IsHorizontalDominant(adx, ady, w, h);
            if (horizontalDominant)
            {
                edges &= ResizeEdges.Left | ResizeEdges.Right;
                return DragIntent.Resize(edges, t.ResizeBothAxes, adoptedAxis: false, diagonalPolicyApplied: true);
            }
            edges &= ResizeEdges.Top | ResizeEdges.Bottom;
            return DragIntent.Resize(edges, t.ResizeBothAxes, adoptedAxis: true, diagonalPolicyApplied: true);
        }

        bool adopted = false;
        if (t.ResizeBothAxes)
        {
            double adxAbs = Math.Abs(dragDelta.X);
            double adyAbs = Math.Abs(dragDelta.Y);
            if (horizontal && !vertical && adyAbs > t.ResizeAxesThreshold)
            {
                edges |= dragDelta.Y >= 0 ? ResizeEdges.Bottom : ResizeEdges.Top;
                adopted = true;
            }
            else if (vertical && !horizontal && adxAbs > t.ResizeAxesThreshold)
            {
                edges |= dragDelta.X >= 0 ? ResizeEdges.Right : ResizeEdges.Left;
                adopted = true;
            }
        }
        return DragIntent.Resize(edges, t.ResizeBothAxes, adopted, diagonalPolicyApplied: false);
    }

    /// <summary>
    /// Classification with a session-level pinned mode.  A <see cref="DragMode.Move"/>
    /// pin always moves.  A <see cref="DragMode.Resize"/> pin that lands in the
    /// centre band resolves the four-step <see cref="DragTuning.ResizeCenter"/>
    /// policy: 0 fixed bottom-right, 1 four-way expansion, 2 turns into a move,
    /// 3 the single nearest side (single axis).  A pin that starts outside the
    /// window still resizes (four-way, or nearest side for policy 3).
    /// </summary>
    public static DragIntent ClassifyWithForce(Rect window, PointD cursor, PointD dragDelta, DragTuning tuning, DragMode forced)
    {
        ArgumentNullException.ThrowIfNull(tuning);
        DragTuning t = tuning.Normalize();
        if (forced == DragMode.Move) return DragIntent.Move(t.ResizeBothAxes);
        DragIntent classified = Classify(window, cursor, dragDelta, t);
        if (forced != DragMode.Resize) return classified;
        if (classified.Mode == DragMode.Resize) return classified;
        if (window.Contains(cursor.X, cursor.Y))
        {
            return t.ResizeCenter switch
            {
                0 => DragIntent.Resize(ResizeEdges.Right | ResizeEdges.Bottom, t.ResizeBothAxes),
                2 => classified,
                3 => DragIntent.Resize(
                    NearestSide(cursor.X - window.Left, window.Right - cursor.X, cursor.Y - window.Top, window.Bottom - cursor.Y),
                    t.ResizeBothAxes),
                _ => DragIntent.Resize(
                    ResizeEdges.Left | ResizeEdges.Top | ResizeEdges.Right | ResizeEdges.Bottom, t.ResizeBothAxes),
            };
        }
        if (t.ResizeCenter == 3)
        {
            return DragIntent.Resize(
                NearestSide(Math.Abs(cursor.X - window.Left), Math.Abs(window.Right - cursor.X), Math.Abs(cursor.Y - window.Top), Math.Abs(window.Bottom - cursor.Y)),
                t.ResizeBothAxes);
        }
        return DragIntent.Resize(
            ResizeEdges.Left | ResizeEdges.Top | ResizeEdges.Right | ResizeEdges.Bottom, t.ResizeBothAxes);
    }

    /// <summary>Single side closest to the pointer; ties prefer left, then right, then top, then bottom.</summary>
    public static ResizeEdges NearestSide(double dLeft, double dRight, double dTop, double dBottom)
    {
        if (dLeft <= dRight && dLeft <= dTop && dLeft <= dBottom) return ResizeEdges.Left;
        if (dRight <= dTop && dRight <= dBottom) return ResizeEdges.Right;
        return dTop <= dBottom ? ResizeEdges.Top : ResizeEdges.Bottom;
    }

    /// <summary>Integer diagonal criterion dy*w &lt;= h*dx (ties belong to horizontal).</summary>
    public static bool IsHorizontalDominant(long dx, long dy, long width, long height)
    {
        return dy * width <= height * dx;
    }
}
