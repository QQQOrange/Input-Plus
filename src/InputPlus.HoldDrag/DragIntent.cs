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

    public static DragTuning Default { get; } = new();

    /// <summary>Resize hot-zone fraction computed as CenterFraction / SidesFraction (24/255).</summary>
    public double ResizeZoneRatio => CenterFraction / (double)Math.Max(1, SidesFraction);

    /// <summary>Internal name for the drag-time alpha carried by <see cref="MoveTrans"/>.</summary>
    public int AlphaDuringDrag => Math.Clamp(MoveTrans, 0, Translucency.OpaqueAlpha);

    /// <summary>Translucency policy; 255 in <see cref="MoveTrans"/> means "leave opacity alone".</summary>
    public Translucency Translucency => Translucency.FromAlpha(MoveTrans);

    public DragTuning Normalize()
    {
        int policy = ResizeCenter switch
        {
            <= 0 => 0,
            1 => 1,
            2 => 1,
            _ => 3,
        };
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
        if (t.ResizeCenter == 0) return DragIntent.Move(t.ResizeBothAxes);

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

        if (edges == ResizeEdges.None) return DragIntent.Move(t.ResizeBothAxes);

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

    /// <summary>Integer diagonal criterion dy*w &lt;= h*dx (ties belong to horizontal).</summary>
    public static bool IsHorizontalDominant(long dx, long dy, long width, long height)
    {
        return dy * width <= height * dx;
    }
}
