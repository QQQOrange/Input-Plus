using System.Text;

namespace InputPlus.Gestures;

/// <summary>Thresholds shared by the structural fallback matchers (D1 / D2).</summary>
public sealed record FallbackTuning
{
    public double Threshold { get; init; } = 0.25;
    public double ImmediateThreshold { get; init; } = 0.15;
    public double TieMarginRatio { get; init; } = 0.20;
    public double MinTieGap { get; init; } = 0.02;
    public double TurnDeadbandRadians { get; init; } = 0.15;
    public double SegmentCutRadians { get; init; } = 0.35;
    public int MinSegmentSamples { get; init; } = 4;

    public static FallbackTuning Default { get; } = new();
}

internal static class FallbackVerdict
{
    public static bool Resolve(
        GestureTemplate? best,
        double bestDistance,
        double runnerUp,
        bool immediate,
        FallbackTuning tuning,
        out GestureMatch match)
    {
        double threshold = immediate ? tuning.ImmediateThreshold : tuning.Threshold;
        if (best is null || bestDistance > threshold)
        {
            match = new GestureMatch(false, false, null, null, bestDistance, runnerUp);
            return false;
        }
        double gap = runnerUp - bestDistance;
        double requiredGap = Math.Max(tuning.TieMarginRatio * bestDistance, tuning.MinTieGap);
        if (gap < requiredGap)
        {
            match = new GestureMatch(false, true, null, null, bestDistance, runnerUp);
            return false;
        }
        match = new GestureMatch(true, false, best, best.Action, bestDistance, runnerUp);
        return true;
    }
}

/// <summary>
/// Fallback D1: reduces a stroke to a run-length compressed turn-symbol string
/// (<c>L</c> left, <c>R</c> right, <c>S</c> straight) and scores candidates by
/// longest-common-subsequence similarity.  The measure is rotation invariant,
/// has no alignment table and no continuous point cost, so it lives in a
/// different metric family from the primary DTW path; it is only intended to
/// take over when the primary path fails validation or exceeds the confusion
/// budget.
/// </summary>
public sealed class TurnSequenceMatcher
{
    private readonly GestureTemplate[] _templates;
    private readonly FallbackTuning _tuning;

    public TurnSequenceMatcher(IReadOnlyList<GestureTemplate> templates, FallbackTuning? tuning = null)
    {
        ArgumentNullException.ThrowIfNull(templates);
        _tuning = tuning ?? FallbackTuning.Default;
        if (_tuning.TurnDeadbandRadians < 0.0 || _tuning.TurnDeadbandRadians >= Math.PI)
        {
            throw new ArgumentOutOfRangeException(nameof(tuning));
        }
        if (_tuning.Threshold <= 0.0 || _tuning.Threshold > 1.0 || _tuning.ImmediateThreshold <= 0.0 || _tuning.ImmediateThreshold > 1.0)
        {
            throw new ArgumentOutOfRangeException(nameof(tuning));
        }
        _templates = new GestureTemplate[templates.Count];
        for (int i = 0; i < templates.Count; i++)
        {
            _templates[i] = templates[i] ?? throw new ArgumentException($"template at {i} is null", nameof(templates));
        }
    }

    public FallbackTuning Tuning => _tuning;

    public int Count => _templates.Length;

    /// <summary>Run-length compressed turn symbols of <paramref name="stroke"/>.</summary>
    public static string SequenceOf(ResampledStroke stroke, double deadbandRadians = 0.15)
    {
        ArgumentNullException.ThrowIfNull(stroke);
        if (stroke.Count == 0) return string.Empty;
        var builder = new StringBuilder(stroke.Count);
        char last = '\0';
        for (int i = 1; i < stroke.Count; i++)
        {
            double cross = stroke.Cos[i - 1] * stroke.Sin[i] - stroke.Sin[i - 1] * stroke.Cos[i];
            double dot = stroke.Cos[i - 1] * stroke.Cos[i] + stroke.Sin[i - 1] * stroke.Sin[i];
            double delta = Math.Atan2(cross, dot);
            char symbol = delta > deadbandRadians ? 'L' : delta < -deadbandRadians ? 'R' : 'S';
            if (symbol != last)
            {
                builder.Append(symbol);
                last = symbol;
            }
        }
        return builder.ToString();
    }

    public static int LongestCommonSubsequence(string a, string b)
    {
        ArgumentNullException.ThrowIfNull(a);
        ArgumentNullException.ThrowIfNull(b);
        if (a.Length == 0 || b.Length == 0) return 0;
        var previous = new int[b.Length + 1];
        var current = new int[b.Length + 1];
        for (int i = 1; i <= a.Length; i++)
        {
            char ca = a[i - 1];
            for (int j = 1; j <= b.Length; j++)
            {
                current[j] = ca == b[j - 1] ? previous[j - 1] + 1 : Math.Max(previous[j], current[j - 1]);
            }
            (previous, current) = (current, previous);
        }
        return previous[b.Length];
    }

    /// <summary>Dice-style distance over the two turn sequences, in [0, 1].</summary>
    public double Distance(ResampledStroke a, ResampledStroke b)
    {
        ArgumentNullException.ThrowIfNull(a);
        ArgumentNullException.ThrowIfNull(b);
        return DistanceOfSequences(
            SequenceOf(a, _tuning.TurnDeadbandRadians),
            SequenceOf(b, _tuning.TurnDeadbandRadians));
    }

    public bool TryMatch(ResampledStroke query, bool immediate, out GestureMatch match)
    {
        ArgumentNullException.ThrowIfNull(query);
        if (query.Count == 0 || _templates.Length == 0)
        {
            match = new GestureMatch(false, false, null, null, double.PositiveInfinity, double.PositiveInfinity);
            return false;
        }
        string querySequence = SequenceOf(query, _tuning.TurnDeadbandRadians);
        GestureTemplate? best = null;
        double bestDistance = double.PositiveInfinity;
        double runnerUp = double.PositiveInfinity;
        for (int i = 0; i < _templates.Length; i++)
        {
            double distance = DistanceOfSequences(querySequence, SequenceOf(_templates[i].Stroke, _tuning.TurnDeadbandRadians));
            if (distance < bestDistance)
            {
                runnerUp = bestDistance;
                bestDistance = distance;
                best = _templates[i];
            }
            else if (distance < runnerUp)
            {
                runnerUp = distance;
            }
        }
        return FallbackVerdict.Resolve(best, bestDistance, runnerUp, immediate, _tuning, out match);
    }

    private static double DistanceOfSequences(string a, string b)
    {
        if (a.Length == 0 && b.Length == 0) return 0.0;
        if (a.Length == 0 || b.Length == 0) return 1.0;
        int lcs = LongestCommonSubsequence(a, b);
        return 1.0 - 2.0 * lcs / (a.Length + b.Length);
    }
}

/// <summary>Weighted component distances of the segment-feature matcher.</summary>
public sealed record SegmentDistanceBreakdown(
    double SegmentCount,
    double Endpoint,
    double StartDirection,
    double EndDirection,
    double DirectionHistogram,
    double SegmentRatios,
    double SegmentDirections,
    double SegmentTurns)
{
    public double Total =>
        0.15 * SegmentCount
        + 0.05 * Endpoint
        + 0.10 * StartDirection
        + 0.10 * EndDirection
        + 0.15 * DirectionHistogram
        + 0.15 * SegmentRatios
        + 0.15 * SegmentDirections
        + 0.15 * SegmentTurns;
}

/// <summary>
/// Fallback D2: splits a stroke at sharp turns and compares order-preserving
/// summaries (segment count, arc-length ratios, per-segment mean direction and
/// signed turn, endpoint displacement ratio, start/end tangent, direction
/// histogram).  No point-by-point alignment takes place; every component of the
/// returned breakdown is readable on its own.
/// </summary>
public sealed class SegmentFeatureMatcher
{
    private readonly GestureTemplate[] _templates;
    private readonly FallbackTuning _tuning;

    public SegmentFeatureMatcher(IReadOnlyList<GestureTemplate> templates, FallbackTuning? tuning = null)
    {
        ArgumentNullException.ThrowIfNull(templates);
        _tuning = tuning ?? FallbackTuning.Default;
        if (_tuning.SegmentCutRadians <= 0.0 || _tuning.SegmentCutRadians >= Math.PI)
        {
            throw new ArgumentOutOfRangeException(nameof(tuning));
        }
        if (_tuning.MinSegmentSamples < 1)
        {
            throw new ArgumentOutOfRangeException(nameof(tuning));
        }
        if (_tuning.Threshold <= 0.0 || _tuning.Threshold > 1.0 || _tuning.ImmediateThreshold <= 0.0 || _tuning.ImmediateThreshold > 1.0)
        {
            throw new ArgumentOutOfRangeException(nameof(tuning));
        }
        _templates = new GestureTemplate[templates.Count];
        for (int i = 0; i < templates.Count; i++)
        {
            _templates[i] = templates[i] ?? throw new ArgumentException($"template at {i} is null", nameof(templates));
        }
    }

    public FallbackTuning Tuning => _tuning;

    public int Count => _templates.Length;

    public SegmentDistanceBreakdown Explain(ResampledStroke query, ResampledStroke candidate)
    {
        ArgumentNullException.ThrowIfNull(query);
        ArgumentNullException.ThrowIfNull(candidate);
        SegmentProfile a = BuildProfile(query);
        SegmentProfile b = BuildProfile(candidate);
        return Compare(a, b);
    }

    public double Distance(ResampledStroke query, ResampledStroke candidate) => Explain(query, candidate).Total;

    public bool TryMatch(ResampledStroke query, bool immediate, out GestureMatch match)
    {
        ArgumentNullException.ThrowIfNull(query);
        if (query.Count == 0 || _templates.Length == 0)
        {
            match = new GestureMatch(false, false, null, null, double.PositiveInfinity, double.PositiveInfinity);
            return false;
        }
        SegmentProfile queryProfile = BuildProfile(query);
        GestureTemplate? best = null;
        double bestDistance = double.PositiveInfinity;
        double runnerUp = double.PositiveInfinity;
        for (int i = 0; i < _templates.Length; i++)
        {
            double distance = Compare(queryProfile, BuildProfile(_templates[i].Stroke)).Total;
            if (distance < bestDistance)
            {
                runnerUp = bestDistance;
                bestDistance = distance;
                best = _templates[i];
            }
            else if (distance < runnerUp)
            {
                runnerUp = distance;
            }
        }
        return FallbackVerdict.Resolve(best, bestDistance, runnerUp, immediate, _tuning, out match);
    }

    private static readonly double[] ProbePositions = { 0.0, 0.25, 0.5, 0.75, 1.0 };
    private static readonly double[] CdfPositions = { 0.25, 0.5, 0.75 };

    private sealed class SegmentProfile
    {
        public int SegmentCount;
        public double EndpointRatio;
        public double StartCos, StartSin, EndCos, EndSin;
        public double[] Histogram = new double[8];
        public double[] Ratios = Array.Empty<double>();
        public double[] MeanCos = Array.Empty<double>();
        public double[] MeanSin = Array.Empty<double>();
        public double[] Turns = Array.Empty<double>();
    }

    private SegmentProfile BuildProfile(ResampledStroke stroke)
    {
        int n = stroke.Count;
        var profile = new SegmentProfile();
        if (n == 0) return profile;

        double[] steps = new double[Math.Max(0, n - 1)];
        double total = 0.0;
        for (int i = 0; i + 1 < n; i++)
        {
            double len = Vec2.Distance(stroke.Points[i], stroke.Points[i + 1]);
            steps[i] = len;
            total += len;
        }
        bool uniform = total < 1e-9;

        double[] weights = new double[n];
        double weightSum = 0.0;
        for (int i = 0; i < n; i++)
        {
            double w = uniform ? 1.0 : (i < n - 1 ? steps[i] : (n > 1 ? steps[n - 2] : 1.0));
            weights[i] = w;
            weightSum += w;
        }
        if (weightSum <= 0.0) weightSum = 1.0;
        for (int i = 0; i < n; i++)
        {
            double angle = Math.Atan2(stroke.Sin[i], stroke.Cos[i]);
            double u = (angle + Math.PI) / (2.0 * Math.PI);
            int bin = (int)Math.Floor(u * 8.0);
            if (bin < 0) bin = 0;
            if (bin > 7) bin = 7;
            profile.Histogram[bin] += weights[i] / weightSum;
        }

        if (n >= 2 && !uniform)
        {
            profile.EndpointRatio = Math.Clamp(Vec2.Distance(stroke.Points[0], stroke.Points[n - 1]) / total, 0.0, 1.0);
        }
        profile.StartCos = stroke.Cos[0];
        profile.StartSin = stroke.Sin[0];
        profile.EndCos = stroke.Cos[n - 1];
        profile.EndSin = stroke.Sin[n - 1];

        var boundaries = new List<int> { 0 };
        int start = 0;
        for (int i = 1; i < n; i++)
        {
            double cross = stroke.Cos[i - 1] * stroke.Sin[i] - stroke.Sin[i - 1] * stroke.Cos[i];
            double dot = stroke.Cos[i - 1] * stroke.Cos[i] + stroke.Sin[i - 1] * stroke.Sin[i];
            double delta = Math.Atan2(cross, dot);
            if (Math.Abs(delta) >= _tuning.SegmentCutRadians
                && i - start >= _tuning.MinSegmentSamples
                && i < n - 1)
            {
                boundaries.Add(i);
                start = i;
            }
        }
        if (boundaries.Count == 1 || boundaries[^1] != n - 1) boundaries.Add(n - 1);

        int count = boundaries.Count - 1;
        if (count < 1) count = 1;
        profile.SegmentCount = count;
        profile.Ratios = new double[count];
        profile.MeanCos = new double[count];
        profile.MeanSin = new double[count];
        profile.Turns = new double[count];
        for (int s = 0; s < count; s++)
        {
            int from = boundaries[s];
            int to = boundaries[s + 1];
            double length = 0.0;
            for (int i = from; i < to; i++) length += steps[i];
            profile.Ratios[s] = uniform ? (to - from + 1) / (double)n : length / total;

            double mx = 0.0, my = 0.0;
            for (int i = from; i <= to; i++)
            {
                mx += stroke.Cos[i];
                my += stroke.Sin[i];
            }
            double norm = Math.Sqrt(mx * mx + my * my);
            if (norm < 1e-9)
            {
                profile.MeanCos[s] = stroke.Cos[from];
                profile.MeanSin[s] = stroke.Sin[from];
            }
            else
            {
                profile.MeanCos[s] = mx / norm;
                profile.MeanSin[s] = my / norm;
            }
            profile.Turns[s] = stroke.S[to] - stroke.S[from];
        }
        return profile;
    }

    private static SegmentDistanceBreakdown Compare(SegmentProfile a, SegmentProfile b)
    {
        if (a.SegmentCount == 0 && b.SegmentCount == 0)
        {
            return new SegmentDistanceBreakdown(0.0, 0.0, 0.0, 0.0, 0.0, 0.0, 0.0, 0.0);
        }
        double countDistance = Math.Abs(a.SegmentCount - b.SegmentCount) / (double)Math.Max(Math.Max(a.SegmentCount, b.SegmentCount), 1);
        double endpoint = Math.Clamp(Math.Abs(a.EndpointRatio - b.EndpointRatio), 0.0, 1.0);
        double startDirection = DirectionDistance(a.StartCos, a.StartSin, b.StartCos, b.StartSin);
        double endDirection = DirectionDistance(a.EndCos, a.EndSin, b.EndCos, b.EndSin);

        double histogram = 0.0;
        for (int bin = 0; bin < 8; bin++) histogram += Math.Abs(a.Histogram[bin] - b.Histogram[bin]);
        histogram = Math.Clamp(histogram * 0.5, 0.0, 1.0);

        double ratios = 0.0;
        foreach (double t in CdfPositions)
        {
            ratios += Math.Abs(InterpolateCdf(a.Ratios, t) - InterpolateCdf(b.Ratios, t));
        }
        ratios = Math.Clamp(ratios / CdfPositions.Length, 0.0, 1.0);

        double directions = 0.0;
        double turns = 0.0;
        foreach (double t in ProbePositions)
        {
            double qx = Interpolate(a.MeanCos, t), qy = Interpolate(a.MeanSin, t);
            double tx = Interpolate(b.MeanCos, t), ty = Interpolate(b.MeanSin, t);
            double qNorm = Math.Sqrt(qx * qx + qy * qy);
            double tNorm = Math.Sqrt(tx * tx + ty * ty);
            if (qNorm > 1e-9) { qx /= qNorm; qy /= qNorm; }
            if (tNorm > 1e-9) { tx /= tNorm; ty /= tNorm; }
            directions += DirectionDistance(qx, qy, tx, ty);
            turns += Math.Clamp(Math.Abs(Interpolate(a.Turns, t) - Interpolate(b.Turns, t)) * 0.5, 0.0, 1.0);
        }
        directions = Math.Clamp(directions / ProbePositions.Length, 0.0, 1.0);
        turns = Math.Clamp(turns / ProbePositions.Length, 0.0, 1.0);

        return new SegmentDistanceBreakdown(
            countDistance,
            endpoint,
            startDirection,
            endDirection,
            histogram,
            ratios,
            directions,
            turns);
    }

    private static double DirectionDistance(double ax, double ay, double bx, double by)
    {
        double dot = Math.Clamp(ax * bx + ay * by, -1.0, 1.0);
        return (1.0 - dot) * 0.5;
    }

    private static double Interpolate(double[] values, double t)
    {
        if (values.Length == 0) return 0.0;
        if (values.Length == 1) return values[0];
        double pos = Math.Clamp(t, 0.0, 1.0) * (values.Length - 1);
        int low = (int)Math.Floor(pos);
        int high = Math.Min(low + 1, values.Length - 1);
        double frac = pos - low;
        return values[low] + (values[high] - values[low]) * frac;
    }

    private static double InterpolateCdf(double[] ratios, double t)
    {
        if (ratios.Length == 0) return 0.0;
        var cdf = new double[ratios.Length];
        double running = 0.0;
        for (int i = 0; i < ratios.Length; i++)
        {
            running += ratios[i];
            cdf[i] = running;
        }
        if (cdf[^1] > 1e-9)
        {
            for (int i = 0; i < cdf.Length; i++) cdf[i] /= cdf[^1];
        }
        return Interpolate(cdf, t);
    }
}
