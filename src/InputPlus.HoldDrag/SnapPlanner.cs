using System.Globalization;

namespace InputPlus.HoldDrag;

/// <summary>Axis a snap candidate acts on.</summary>
public enum SnapAxis
{
    None = 0,
    Horizontal = 1,
    Vertical = 2,
}

/// <summary>Where a snap candidate comes from.</summary>
public enum SnapSource
{
    None = 0,
    WorkEdge,
    NeighborSide,
    NeighborAlign,
    NeighborInside,
}

/// <summary>
/// One scored snap option on a single axis.  <see cref="Shift"/> is the
/// translation applied to the moving rectangle on that axis; <see cref="Distance"/>
/// is its magnitude; <see cref="Score"/> adds policy penalties (docking gap and
/// cross-axis misalignment) so competing targets can be ranked.
/// </summary>
public readonly record struct SnapCandidate(
    SnapAxis Axis,
    SnapSource Source,
    double Shift,
    double Distance,
    double Score,
    int NeighborIndex,
    double GapPx)
{
    public bool IsSnap => Source != SnapSource.None;
}

/// <summary>Per-axis winning candidates and the combined translation.</summary>
public sealed record SnapPlan(double Dx, double Dy, SnapCandidate X, SnapCandidate Y)
{
    public static SnapPlan None { get; } = new(0.0, 0.0, default, default);

    public bool HasSnap => X.IsSnap || Y.IsSnap;

    public double Distance => X.Distance + Y.Distance;
}

/// <summary>
/// Magnet configuration: thresholds, docking gap (kept free space between the
/// moving window and another window), alignment penalty and on/off switches.
/// </summary>
public sealed record SnapTuning
{
    public double EdgeThresholdPx { get; init; } = 14.0;
    public double NeighborThresholdPx { get; init; } = 16.0;
    public double GapPx { get; init; } = 10.0;
    public double GapWeight { get; init; } = 1.0;
    public double AlignPenaltyPerPx { get; init; } = 0.25;
    public bool SnapToWorkArea { get; init; } = true;
    public bool SnapToNeighbors { get; init; } = true;

    /// <summary>Third snap level: also align to the inner borders of a containing neighbour window.</summary>
    public bool SnapInside { get; init; } = true;

    /// <summary>Screen-edge dock family (maximise / halves / quarters), independent of magnet snapping.</summary>
    public bool AeroZones { get; init; } = true;
    public double AeroEdgeBandPx { get; init; } = 8.0;
    public double AeroCornerBandPx { get; init; } = 48.0;

    public static SnapTuning Default { get; } = new();

    public SnapTuning Normalize() => this with
    {
        EdgeThresholdPx = Clamp(EdgeThresholdPx, 0.0, 512.0, 14.0),
        NeighborThresholdPx = Clamp(NeighborThresholdPx, 0.0, 512.0, 16.0),
        GapPx = Clamp(GapPx, 0.0, 512.0, 10.0),
        GapWeight = Clamp(GapWeight, 0.0, 4.0, 1.0),
        AlignPenaltyPerPx = Clamp(AlignPenaltyPerPx, 0.0, 10.0, 0.25),
        AeroEdgeBandPx = Clamp(AeroEdgeBandPx, 0.0, 64.0, 8.0),
        AeroCornerBandPx = Clamp(AeroCornerBandPx, 0.0, 256.0, 48.0),
    };

    private static double Clamp(double value, double low, double high, double fallback) =>
        double.IsNaN(value) ? fallback : Math.Clamp(value, low, high);
}

/// <summary>
/// Wire adapter for snap tuning; keys are the property names of
/// <see cref="SnapTuning"/>, values are invariant text and are clamped on read.
/// </summary>
public static class SnapOptionsWire
{
    public static Dictionary<string, string> ToWire(SnapTuning tuning)
    {
        ArgumentNullException.ThrowIfNull(tuning);
        SnapTuning t = tuning.Normalize();
        return new Dictionary<string, string>(StringComparer.Ordinal)
        {
            [nameof(SnapTuning.EdgeThresholdPx)] = t.EdgeThresholdPx.ToString("R", CultureInfo.InvariantCulture),
            [nameof(SnapTuning.NeighborThresholdPx)] = t.NeighborThresholdPx.ToString("R", CultureInfo.InvariantCulture),
            [nameof(SnapTuning.GapPx)] = t.GapPx.ToString("R", CultureInfo.InvariantCulture),
            [nameof(SnapTuning.GapWeight)] = t.GapWeight.ToString("R", CultureInfo.InvariantCulture),
            [nameof(SnapTuning.AlignPenaltyPerPx)] = t.AlignPenaltyPerPx.ToString("R", CultureInfo.InvariantCulture),
            [nameof(SnapTuning.SnapToWorkArea)] = t.SnapToWorkArea ? "true" : "false",
            [nameof(SnapTuning.SnapToNeighbors)] = t.SnapToNeighbors ? "true" : "false",
            [nameof(SnapTuning.SnapInside)] = t.SnapInside ? "true" : "false",
            [nameof(SnapTuning.AeroZones)] = t.AeroZones ? "true" : "false",
            [nameof(SnapTuning.AeroEdgeBandPx)] = t.AeroEdgeBandPx.ToString("R", CultureInfo.InvariantCulture),
            [nameof(SnapTuning.AeroCornerBandPx)] = t.AeroCornerBandPx.ToString("R", CultureInfo.InvariantCulture),
        };
    }

    public static SnapTuning FromWire(IReadOnlyDictionary<string, string> values, SnapTuning? baseTuning = null)
    {
        ArgumentNullException.ThrowIfNull(values);
        SnapTuning t = baseTuning ?? SnapTuning.Default;
        if (TryDouble(values, nameof(SnapTuning.EdgeThresholdPx), out double d)) t = t with { EdgeThresholdPx = d };
        if (TryDouble(values, nameof(SnapTuning.NeighborThresholdPx), out d)) t = t with { NeighborThresholdPx = d };
        if (TryDouble(values, nameof(SnapTuning.GapPx), out d)) t = t with { GapPx = d };
        if (TryDouble(values, nameof(SnapTuning.GapWeight), out d)) t = t with { GapWeight = d };
        if (TryDouble(values, nameof(SnapTuning.AlignPenaltyPerPx), out d)) t = t with { AlignPenaltyPerPx = d };
        if (TryBool(values, nameof(SnapTuning.SnapToWorkArea), out bool b)) t = t with { SnapToWorkArea = b };
        if (TryBool(values, nameof(SnapTuning.SnapToNeighbors), out b)) t = t with { SnapToNeighbors = b };
        if (TryBool(values, nameof(SnapTuning.SnapInside), out b)) t = t with { SnapInside = b };
        if (TryBool(values, nameof(SnapTuning.AeroZones), out b)) t = t with { AeroZones = b };
        if (TryDouble(values, nameof(SnapTuning.AeroEdgeBandPx), out d)) t = t with { AeroEdgeBandPx = d };
        if (TryDouble(values, nameof(SnapTuning.AeroCornerBandPx), out d)) t = t with { AeroCornerBandPx = d };
        return t.Normalize();
    }

    private static bool TryDouble(IReadOnlyDictionary<string, string> values, string key, out double value)
    {
        value = 0.0;
        return values.TryGetValue(key, out string? text) &&
               double.TryParse(text.Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out value) &&
               double.IsFinite(value);
    }

    private static bool TryBool(IReadOnlyDictionary<string, string> values, string key, out bool value)
    {
        value = false;
        if (!values.TryGetValue(key, out string? text)) return false;
        string trimmed = text.Trim();
        if (bool.TryParse(trimmed, out value)) return true;
        if (trimmed == "1") { value = true; return true; }
        if (trimmed == "0") { value = false; return true; }
        return false;
    }
}

public static partial class SnapSolver
{
    /// <summary>
    /// Enumerate work-area edge candidates and neighbour candidates (side dock
    /// with a kept gap, or edge alignment for roughly stacked windows), score
    /// them per axis and return the winning plan.
    /// </summary>
    public static SnapPlan Plan(Rect moving, IReadOnlyList<Rect>? neighbors, Rect workArea, SnapTuning? tuning = null)
    {
        SnapTuning t = (tuning ?? SnapTuning.Default).Normalize();
        var xs = new List<SnapCandidate>();
        var ys = new List<SnapCandidate>();

        if (t.SnapToWorkArea && t.EdgeThresholdPx > 0.0)
        {
            Offer(xs, SnapAxis.Horizontal, SnapSource.WorkEdge, workArea.Left - moving.Left, t.EdgeThresholdPx, -1, 0.0, t.GapWeight, 0.0);
            Offer(xs, SnapAxis.Horizontal, SnapSource.WorkEdge, workArea.Right - moving.Right, t.EdgeThresholdPx, -1, 0.0, t.GapWeight, 0.0);
            Offer(ys, SnapAxis.Vertical, SnapSource.WorkEdge, workArea.Top - moving.Top, t.EdgeThresholdPx, -1, 0.0, t.GapWeight, 0.0);
            Offer(ys, SnapAxis.Vertical, SnapSource.WorkEdge, workArea.Bottom - moving.Bottom, t.EdgeThresholdPx, -1, 0.0, t.GapWeight, 0.0);
        }

        if (t.SnapToNeighbors && neighbors is not null && t.NeighborThresholdPx > 0.0)
        {
            for (int i = 0; i < neighbors.Count; i++)
            {
                Rect n = neighbors[i];
                double overlapX = Math.Min(moving.Right, n.Right) - Math.Max(moving.Left, n.Left);
                double overlapY = Math.Min(moving.Bottom, n.Bottom) - Math.Max(moving.Top, n.Top);
                double gapX = Separation(moving.Left, moving.Right, n.Left, n.Right);
                double gapY = Separation(moving.Top, moving.Bottom, n.Top, n.Bottom);

                if (overlapY > 0.0)
                {
                    // Horizontal neighbours: dock beside with the kept gap.
                    Offer(xs, SnapAxis.Horizontal, SnapSource.NeighborSide, n.Right + t.GapPx - moving.Left, t.NeighborThresholdPx, i, t.GapPx, t.GapWeight, 0.0);
                    Offer(xs, SnapAxis.Horizontal, SnapSource.NeighborSide, n.Left - t.GapPx - moving.Right, t.NeighborThresholdPx, i, t.GapPx, t.GapWeight, 0.0);
                }
                else if (gapY <= t.EdgeThresholdPx)
                {
                    // Vertically separated but within reach: align X anchors.
                    double penalty = t.AlignPenaltyPerPx * Math.Max(0.0, gapY);
                    Offer(xs, SnapAxis.Horizontal, SnapSource.NeighborAlign, n.Left - moving.Left, t.NeighborThresholdPx, i, 0.0, t.GapWeight, penalty);
                    Offer(xs, SnapAxis.Horizontal, SnapSource.NeighborAlign, n.Right - moving.Right, t.NeighborThresholdPx, i, 0.0, t.GapWeight, penalty);
                    Offer(xs, SnapAxis.Horizontal, SnapSource.NeighborAlign, n.CenterX - moving.CenterX, t.NeighborThresholdPx, i, 0.0, t.GapWeight, penalty);
                }

                if (t.SnapInside && overlapY > 0.0
                    && moving.Top >= n.Top - 0.5 && moving.Bottom <= n.Bottom + 0.5)
                {
                    // Third level: the moving window is inside the neighbour's
                    // vertical span, so its own borders can dock to the
                    // neighbour's inner left/right borders.
                    Offer(xs, SnapAxis.Horizontal, SnapSource.NeighborInside, n.Left - moving.Left, t.NeighborThresholdPx, i, 0.0, t.GapWeight, 0.0);
                    Offer(xs, SnapAxis.Horizontal, SnapSource.NeighborInside, n.Right - moving.Right, t.NeighborThresholdPx, i, 0.0, t.GapWeight, 0.0);
                }

                if (overlapX > 0.0)
                {
                    Offer(ys, SnapAxis.Vertical, SnapSource.NeighborSide, n.Bottom + t.GapPx - moving.Top, t.NeighborThresholdPx, i, t.GapPx, t.GapWeight, 0.0);
                    Offer(ys, SnapAxis.Vertical, SnapSource.NeighborSide, n.Top - t.GapPx - moving.Bottom, t.NeighborThresholdPx, i, t.GapPx, t.GapWeight, 0.0);
                }
                else if (gapX <= t.EdgeThresholdPx)
                {
                    double penalty = t.AlignPenaltyPerPx * Math.Max(0.0, gapX);
                    Offer(ys, SnapAxis.Vertical, SnapSource.NeighborAlign, n.Top - moving.Top, t.NeighborThresholdPx, i, 0.0, t.GapWeight, penalty);
                    Offer(ys, SnapAxis.Vertical, SnapSource.NeighborAlign, n.Bottom - moving.Bottom, t.NeighborThresholdPx, i, 0.0, t.GapWeight, penalty);
                    Offer(ys, SnapAxis.Vertical, SnapSource.NeighborAlign, n.CenterY - moving.CenterY, t.NeighborThresholdPx, i, 0.0, t.GapWeight, penalty);
                }

                if (t.SnapInside && overlapX > 0.0
                    && moving.Left >= n.Left - 0.5 && moving.Right <= n.Right + 0.5)
                {
                    Offer(ys, SnapAxis.Vertical, SnapSource.NeighborInside, n.Top - moving.Top, t.NeighborThresholdPx, i, 0.0, t.GapWeight, 0.0);
                    Offer(ys, SnapAxis.Vertical, SnapSource.NeighborInside, n.Bottom - moving.Bottom, t.NeighborThresholdPx, i, 0.0, t.GapWeight, 0.0);
                }
            }
        }

        SnapCandidate bestX = Choose(xs, SnapAxis.Horizontal);
        SnapCandidate bestY = Choose(ys, SnapAxis.Vertical);
        return new SnapPlan(bestX.IsSnap ? bestX.Shift : 0.0, bestY.IsSnap ? bestY.Shift : 0.0, bestX, bestY);
    }

    /// <summary>Translate the rectangle according to a previously computed plan.</summary>
    public static Rect Apply(Rect moving, SnapPlan plan)
    {
        ArgumentNullException.ThrowIfNull(plan);
        return moving.Translate(plan.Dx, plan.Dy);
    }

    /// <summary>Plan and apply in one call.</summary>
    public static Rect Apply(Rect moving, IReadOnlyList<Rect>? neighbors, Rect workArea, SnapTuning? tuning = null)
    {
        SnapPlan plan = Plan(moving, neighbors, workArea, tuning);
        return moving.Translate(plan.Dx, plan.Dy);
    }

    /// <summary>
    /// Threshold-only magnet for resizing: snaps the edge actually being dragged
    /// (left/right/top/bottom) flush to the matching work-area border when it is
    /// within <see cref="SnapTuning.EdgeThresholdPx"/>.  The opposite edge never
    /// moves and the minimum size wins over a snap.  With snapping disabled or a
    /// zero threshold the rectangle is returned unchanged.
    /// </summary>
    public static Rect SnapResize(
        Rect rect,
        ResizeEdges edges,
        Rect workArea,
        double minWidth,
        double minHeight,
        SnapTuning? tuning = null,
        IReadOnlyList<Rect>? neighbors = null)
    {
        SnapTuning t = (tuning ?? SnapTuning.Default).Normalize();
        if ((!t.SnapToWorkArea || t.EdgeThresholdPx <= 0.0) && !t.SnapToNeighbors) return rect;
        // Scale factor: a zero threshold disables only the work-area border magnet.
        double workEdge = t.SnapToWorkArea ? t.EdgeThresholdPx : 0.0;
        IReadOnlyList<Rect>? edgeNeighbors = t.SnapToNeighbors ? neighbors : null;
        double left = rect.Left;
        double top = rect.Top;
        double right = rect.Right;
        double bottom = rect.Bottom;

        bool resizeLeft = (edges & ResizeEdges.Left) != 0;
        bool resizeRight = (edges & ResizeEdges.Right) != 0;
        // Centre-band four-way resize moves both opposite edges symmetrically:
        // pulling only one of them to a work-area border would break the
        // centre-out geometry, so that axis does not snap at all.
        if (resizeLeft && !resizeRight)
        {
            if (workEdge > 0.0 && Math.Abs(rect.Left - workArea.Left) <= workEdge
                && rect.Right - workArea.Left >= minWidth)
            {
                left = workArea.Left;
            }
            else if (TryNeighborEdge(edgeNeighbors, rect.Left, rect.Top, rect.Bottom, vertical: false, t.NeighborThresholdPx, out double target)
                     && rect.Right - target >= minWidth)
            {
                left = target;
            }
        }
        else if (resizeRight && !resizeLeft)
        {
            if (workEdge > 0.0 && Math.Abs(rect.Right - workArea.Right) <= workEdge
                && workArea.Right - rect.Left >= minWidth)
            {
                right = workArea.Right;
            }
            else if (TryNeighborEdge(edgeNeighbors, rect.Right, rect.Top, rect.Bottom, vertical: false, t.NeighborThresholdPx, out double target)
                     && target - rect.Left >= minWidth)
            {
                right = target;
            }
        }

        bool resizeTop = (edges & ResizeEdges.Top) != 0;
        bool resizeBottom = (edges & ResizeEdges.Bottom) != 0;
        if (resizeTop && !resizeBottom)
        {
            if (workEdge > 0.0 && Math.Abs(rect.Top - workArea.Top) <= workEdge
                && rect.Bottom - workArea.Top >= minHeight)
            {
                top = workArea.Top;
            }
            else if (TryNeighborEdge(edgeNeighbors, rect.Top, rect.Left, rect.Right, vertical: true, t.NeighborThresholdPx, out double target)
                     && rect.Bottom - target >= minHeight)
            {
                top = target;
            }
        }
        else if (resizeBottom && !resizeTop)
        {
            if (workEdge > 0.0 && Math.Abs(rect.Bottom - workArea.Bottom) <= workEdge
                && workArea.Bottom - rect.Top >= minHeight)
            {
                bottom = workArea.Bottom;
            }
            else if (TryNeighborEdge(edgeNeighbors, rect.Bottom, rect.Left, rect.Right, vertical: true, t.NeighborThresholdPx, out double target)
                     && target - rect.Top >= minHeight)
            {
                bottom = target;
            }
        }

        return Rect.FromEdges(left, top, right, bottom);
    }

    /// <summary>
    /// Nearest neighbour border on the resizing axis whose distance to
    /// <paramref name="edgePos"/> is within <paramref name="threshold"/> and
    /// whose perpendicular span overlaps the window.  Both borders of each
    /// neighbour are candidates; the closest one wins.
    /// </summary>
    private static bool TryNeighborEdge(
        IReadOnlyList<Rect>? neighbors,
        double edgePos,
        double spanLow,
        double spanHigh,
        bool vertical,
        double threshold,
        out double target)
    {
        target = 0.0;
        if (neighbors is null || neighbors.Count == 0 || threshold <= 0.0) return false;
        double best = double.PositiveInfinity;
        bool found = false;
        for (int i = 0; i < neighbors.Count; i++)
        {
            Rect n = neighbors[i];
            double overlap = vertical
                ? Math.Min(spanHigh, n.Right) - Math.Max(spanLow, n.Left)
                : Math.Min(spanHigh, n.Bottom) - Math.Max(spanLow, n.Top);
            if (overlap <= 0.0) continue;
            double low = vertical ? n.Top : n.Left;
            double high = vertical ? n.Bottom : n.Right;
            double dLow = Math.Abs(edgePos - low);
            if (dLow <= threshold && dLow < best)
            {
                best = dLow;
                target = low;
                found = true;
            }
            double dHigh = Math.Abs(edgePos - high);
            if (dHigh <= threshold && dHigh < best)
            {
                best = dHigh;
                target = high;
                found = true;
            }
        }
        return found;
    }

    private static void Offer(
        List<SnapCandidate> list,
        SnapAxis axis,
        SnapSource source,
        double shift,
        double threshold,
        int neighborIndex,
        double gapPx,
        double gapWeight,
        double extraPenalty)
    {
        if (double.IsNaN(shift) || double.IsInfinity(shift)) return;
        double distance = Math.Abs(shift);
        if (distance > threshold) return;
        double score = distance + gapWeight * gapPx + extraPenalty;
        list.Add(new SnapCandidate(axis, source, shift, distance, score, neighborIndex, gapPx));
    }

    private static SnapCandidate Choose(List<SnapCandidate> candidates, SnapAxis axis)
    {
        if (candidates.Count == 0) return new SnapCandidate(axis, SnapSource.None, 0.0, 0.0, 0.0, -1, 0.0);
        SnapCandidate best = candidates[0];
        for (int i = 1; i < candidates.Count; i++)
        {
            SnapCandidate c = candidates[i];
            if (IsBetter(c, best)) best = c;
        }
        return best;
    }

    private static bool IsBetter(in SnapCandidate candidate, in SnapCandidate current)
    {
        const double eps = 1e-9;
        if (candidate.Score < current.Score - eps) return true;
        if (candidate.Score > current.Score + eps) return false;
        if (candidate.Distance < current.Distance - eps) return true;
        if (candidate.Distance > current.Distance + eps) return false;
        if (candidate.Source != current.Source) return candidate.Source < current.Source;
        return candidate.NeighborIndex < current.NeighborIndex;
    }

    private static double Separation(double aLow, double aHigh, double bLow, double bHigh)
    {
        if (aHigh < bLow) return bLow - aHigh;
        if (bHigh < aLow) return aLow - bHigh;
        return 0.0;
    }
}
