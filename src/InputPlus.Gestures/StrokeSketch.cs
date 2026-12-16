using System.Globalization;

namespace InputPlus.Gestures;

/// <summary>
/// Compact 32-bit geometric sketch of one 64-sample stroke.  Layout:
/// bits 0..7 horizontal-dominant 8-sector occupancy mask, bits 8..15
/// vertical-dominant 8-sector occupancy mask, bits 16..19 start tangent
/// (16 sectors), bits 20..23 end tangent (16 sectors), bits 24..27 turn
/// sample count (saturating at 15), bits 28..31 bounding-box aspect bin
/// (0..15).
/// </summary>
public readonly record struct SketchCode(uint Bits)
{
    public byte HorizontalMask => (byte)(Bits & 0xFFu);

    public byte VerticalMask => (byte)((Bits >> 8) & 0xFFu);

    /// <summary>Union of both direction masks; each set bit has at least one sample.</summary>
    public byte DirectionSupport => (byte)(HorizontalMask | VerticalMask);

    public int StartSector => (int)((Bits >> 16) & 0xFu);

    public int EndSector => (int)((Bits >> 20) & 0xFu);

    public int TurnCount => (int)((Bits >> 24) & 0xFu);

    public int AspectBin => (int)((Bits >> 28) & 0xFu);

    public static SketchCode FromParts(int horizontalMask, int verticalMask, int startSector, int endSector, int turnCount, int aspectBin)
    {
        uint bits = (uint)(horizontalMask & 0xFF)
                    | ((uint)(verticalMask & 0xFF) << 8)
                    | ((uint)(startSector & 0xF) << 16)
                    | ((uint)(endSector & 0xF) << 20)
                    | ((uint)(turnCount & 0xF) << 24)
                    | ((uint)(aspectBin & 0xF) << 28);
        return new SketchCode(bits);
    }
}

/// <summary>
/// Derivation of <see cref="SketchCode"/> values from a 64-sample stroke.
/// Only direction information feeds the provable lower bound; the turn and
/// aspect bins are descriptive fields (see <see cref="SketchLowerBound"/>).
/// </summary>
public static class StrokeSketch
{
    public const int SampleCount = ResampledStroke.DefaultSamples;
    public const int DirectionSectors = 8;
    public const int EndpointSectors = 16;
    public const double TurnThresholdDegrees = 25.0;
    public const int MaxTurnCount = 15;
    public const int MaxAspectBin = 15;
    public const double MinExtent = 1e-9;

    /// <summary>
    /// Quantises one tangent angle to 8 sectors of 45 degrees, covering
    /// [-pi, pi) with index 0 at -pi and index 7 at +3pi/4.
    /// </summary>
    public static int Sector8(double angleRadians)
    {
        double step = Math.PI / 4.0;
        int bin = (int)Math.Floor((angleRadians + Math.PI) / step);
        return Math.Clamp(bin, 0, DirectionSectors - 1);
    }

    /// <summary>Quantises one tangent angle to 16 sectors of 22.5 degrees.</summary>
    public static int Sector16(double angleRadians)
    {
        double step = Math.PI / 8.0;
        int bin = (int)Math.Floor((angleRadians + Math.PI) / step);
        return Math.Clamp(bin, 0, EndpointSectors - 1);
    }

    /// <summary>Cyclic distance between two sector indices in [0, bins/2].</summary>
    public static int CircularDistance(int a, int b, int bins)
    {
        if (bins <= 0) throw new ArgumentOutOfRangeException(nameof(bins));
        int diff = Math.Abs(a - b) % bins;
        return Math.Min(diff, bins - diff);
    }

    /// <summary>
    /// Derives the sketch of a 64-sample stroke.  Strokes with any other
    /// sample count are rejected because the bound denominators assume the
    /// fixed 64-sample representation.
    /// </summary>
    public static SketchCode Derive(ResampledStroke stroke)
    {
        ArgumentNullException.ThrowIfNull(stroke);
        if (stroke.Count != SampleCount)
        {
            throw new ArgumentException($"sketch requires exactly {SampleCount} samples, got {stroke.Count}", nameof(stroke));
        }

        int horizontalMask = 0;
        int verticalMask = 0;
        for (int i = 0; i < SampleCount; i++)
        {
            double cos = stroke.Cos[i];
            double sin = stroke.Sin[i];
            double angle = Math.Atan2(sin, cos);
            int sector = Sector8(angle);
            if (Math.Abs(cos) >= Math.Abs(sin)) horizontalMask |= 1 << sector;
            else verticalMask |= 1 << sector;
        }

        int start = Sector16(Math.Atan2(stroke.Sin[0], stroke.Cos[0]));
        int end = Sector16(Math.Atan2(stroke.Sin[SampleCount - 1], stroke.Cos[SampleCount - 1]));

        int turns = 0;
        for (int i = 1; i < SampleCount; i++)
        {
            // S is cumulative turning in units of pi, so degrees = |dS| * 180.
            double deltaDegrees = Math.Abs(stroke.S[i] - stroke.S[i - 1]) * 180.0;
            if (deltaDegrees > TurnThresholdDegrees)
            {
                turns++;
                if (turns >= MaxTurnCount)
                {
                    turns = MaxTurnCount;
                    break;
                }
            }
        }

        int aspect = AspectBinOf(Bounds.Of(stroke.Points));
        return SketchCode.FromParts(horizontalMask, verticalMask, start, end, turns, aspect);
    }

    private static int AspectBinOf(Bounds box)
    {
        double width = box.Width;
        double height = box.Height;
        double major = Math.Max(width, height);
        double minor = Math.Min(width, height);
        if (major <= MinExtent) return 0;
        if (minor <= MinExtent) return MaxAspectBin;
        double ratio = major / minor;
        int bin = (int)Math.Floor(ratio);
        return Math.Clamp(bin, 1, MaxAspectBin);
    }
}

/// <summary>Computes a proven lower bound on the distance between two sketches.</summary>
public interface ISketchLowerBound
{
    float Bound(in SketchCode a, in SketchCode b);
}

/// <summary>Computes the full alignment distance between two 64-sample strokes.</summary>
public interface IStrokeAligner
{
    float Distance(in ResampledStroke a, in ResampledStroke b, in AlignTuning tuning);
}

/// <summary>
/// Proven lower bound on the weighted DTW distance of
/// <see cref="DtwMatcher.Distance(ResampledStroke, ResampledStroke, AlignTuning)"/>.
/// Optional facility: enable only when an exhaustive p99 baseline shows the
/// full scan exceeds its time budget (at present no baseline triggers it).
///
/// Proof sketch (all constants explicit):
///   * DTW cost per matched pair is (1 - cos dTheta) + 0.10 * min(|dS|, 1),
///     plus non-negative step penalties, averaged over n = 64.  Every sample
///     of either stroke appears in at least one path cell, and the path
///     always contains the endpoint cells (0,0) and (n-1,n-1).  The
///     Sakoe-Chiba band only removes paths, so any unconstrained lower bound
///     also bounds the constrained distance.
///   * For |dTheta| &lt;= pi: 1 - cos(dTheta) = 2 sin^2(dTheta/2)
///     &gt;= 2 (dTheta/pi)^2 = 2 dTheta^2 / pi^2.
///   * Endpoints use 16 sectors of pi/8.  Two sectors whose cyclic index
///     distance is d have angular separation at least max(0, d-1) * pi/8,
///     hence each forced endpoint pair costs at least (d-1)^2 / 32.
///   * Direction occupancy uses 8 sectors of pi/4.  Two sectors at cyclic
///     distance d have angular separation at least max(0, d-1) * pi/4, so
///     one sample costs at least max(0, d-1)^2 / 8.  Every set bit in a
///     support has at least one sample; its partner must lie in a set sector
///     of the other support, so the minimum over target sectors bounds each
///     sample and the sum over the source support divided by 64 bounds the
///     average for that direction.  Both directions are valid bounds.
///   * The endpoint bound, the A-to-B support bound and the B-to-A support
///     bound all bound the same average direction cost; the result takes the
///     largest of the three (they are not added, which would double count).
///   * The turn-count and aspect-ratio fields carry coefficient 0.0.  Both
///     are coarse quantisations whose bin can cross on arbitrarily small
///     direction changes (thin shapes for the aspect bin, threshold-near
///     turns for the count), so no positive universal constant exists; the
///     constructed counterexamples in the test suite exhibit such pairs.
/// </summary>
public sealed class SketchLowerBound : ISketchLowerBound
{
    /// <summary>Quadratic cosine constant 2/pi^2, equal at |dTheta| = pi.</summary>
    public const double CosineQuadraticConstant = 2.0 / (Math.PI * Math.PI);

    public const double DirectionSectorStepRadians = Math.PI / 4.0;

    public const double EndpointSectorStepRadians = Math.PI / 8.0;

    /// <summary>Per-pair cost constant for 8-sector direction separation: 2/pi^2 * (pi/4)^2 = 1/8.</summary>
    public const double DirectionPenaltyScale = 1.0 / 8.0;

    /// <summary>Per-pair cost constant for 16-sector endpoint separation: 2/pi^2 * (pi/8)^2 = 1/32.</summary>
    public const double EndpointPenaltyScale = 1.0 / 32.0;

    /// <summary>Explicit coefficient of the turn-count difference (zero by construction).</summary>
    public const double TurnCountWeight = 0.0;

    /// <summary>Explicit coefficient of the aspect-bin difference (zero by construction).</summary>
    public const double AspectBinWeight = 0.0;

    public static SketchLowerBound Default { get; } = new();

    public float Bound(in SketchCode a, in SketchCode b)
    {
        double endpoint = EndpointBound(a, b);
        double histogram = HistogramBound(a, b);
        double structural = (TurnCountWeight * Math.Abs(a.TurnCount - b.TurnCount))
                            + (AspectBinWeight * Math.Abs(a.AspectBin - b.AspectBin));
        double result = Math.Max(endpoint, histogram) + structural;
        return (float)result;
    }

    /// <summary>Lower bound from the forced start and end tangent pairs.</summary>
    public static double EndpointBound(in SketchCode a, in SketchCode b)
    {
        int startDistance = StrokeSketch.CircularDistance(a.StartSector, b.StartSector, StrokeSketch.EndpointSectors);
        int endDistance = StrokeSketch.CircularDistance(a.EndSector, b.EndSector, StrokeSketch.EndpointSectors);
        double startCost = EndpointPenaltyScale * Excess(startDistance);
        double endCost = EndpointPenaltyScale * Excess(endDistance);
        return (startCost + endCost) / StrokeSketch.SampleCount;
    }

    /// <summary>Lower bound from the two direction occupancy supports.</summary>
    public static double HistogramBound(in SketchCode a, in SketchCode b)
    {
        double oneWay = SupportBound(a.DirectionSupport, b.DirectionSupport);
        double otherWay = SupportBound(b.DirectionSupport, a.DirectionSupport);
        return Math.Max(oneWay, otherWay);
    }

    private static double SupportBound(int sourceSupport, int targetSupport)
    {
        if (sourceSupport == 0 || targetSupport == 0) return 0.0;
        double total = 0.0;
        for (int s = 0; s < StrokeSketch.DirectionSectors; s++)
        {
            if ((sourceSupport & (1 << s)) == 0) continue;
            int bestExcessSquared = int.MaxValue;
            for (int t = 0; t < StrokeSketch.DirectionSectors; t++)
            {
                if ((targetSupport & (1 << t)) == 0) continue;
                int distance = StrokeSketch.CircularDistance(s, t, StrokeSketch.DirectionSectors);
                int excess = Math.Max(0, distance - 1);
                int squared = excess * excess;
                if (squared < bestExcessSquared) bestExcessSquared = squared;
            }
            total += DirectionPenaltyScale * bestExcessSquared;
        }
        return total / StrokeSketch.SampleCount;
    }

    private static double Excess(int sectorDistance)
    {
        double excess = Math.Max(0, sectorDistance - 1);
        return excess * excess;
    }
}

/// <summary>Full DTW alignment behind <see cref="IStrokeAligner"/>.</summary>
public sealed class DtwStrokeAligner : IStrokeAligner
{
    private readonly DtwMatcher _matcher = new(Array.Empty<GestureTemplate>());

    public float Distance(in ResampledStroke a, in ResampledStroke b, in AlignTuning tuning)
        => (float)_matcher.Distance(a, b, tuning);
}

/// <summary>Result of a pruned best-template scan.</summary>
public readonly record struct SketchSearchResult(int BestIndex, float BestDistance, int Evaluated, int Pruned);

/// <summary>
/// Optional lower-bound prefilter for a best-template scan.  A candidate is
/// skipped only when its bound is at least the best distance seen so far;
/// because every bound is a proven lower bound, a skipped candidate can never
/// be strictly better than the current best.  Ties and runner-up margins are
/// not preserved by skipping, so the exact matcher remains the reference for
/// ambiguity verdicts.
/// </summary>
public static class SketchPruner
{
    /// <summary>Prunes exactly when the lower bound is not below the current best.</summary>
    public static bool ShouldPrune(double lowerBound, double bestDistance)
        => lowerBound >= bestDistance;

    public static SketchSearchResult FindBest(
        IReadOnlyList<SketchCode> candidateSketches,
        IReadOnlyList<ResampledStroke> candidateStrokes,
        in SketchCode querySketch,
        in ResampledStroke query,
        IStrokeAligner aligner,
        AlignTuning? tuning = null,
        ISketchLowerBound? lowerBound = null,
        bool enablePruning = true)
    {
        ArgumentNullException.ThrowIfNull(candidateSketches);
        ArgumentNullException.ThrowIfNull(candidateStrokes);
        ArgumentNullException.ThrowIfNull(aligner);
        if (candidateSketches.Count != candidateStrokes.Count)
        {
            throw new ArgumentException("sketch and stroke lists must have equal counts");
        }

        AlignTuning effectiveTuning = tuning ?? AlignTuning.Default;
        ISketchLowerBound bound = lowerBound ?? SketchLowerBound.Default;
        float bestDistance = float.PositiveInfinity;
        int bestIndex = -1;
        int evaluated = 0;
        int pruned = 0;

        for (int i = 0; i < candidateStrokes.Count; i++)
        {
            if (enablePruning && bestIndex >= 0)
            {
                float lower = bound.Bound(querySketch, candidateSketches[i]);
                if (ShouldPrune(lower, bestDistance))
                {
                    pruned++;
                    continue;
                }
            }

            ResampledStroke candidate = candidateStrokes[i];
            float distance = aligner.Distance(query, candidate, effectiveTuning);
            evaluated++;
            if (distance < bestDistance)
            {
                bestDistance = distance;
                bestIndex = i;
            }
        }
        return new SketchSearchResult(bestIndex, bestDistance, evaluated, pruned);
    }
}
