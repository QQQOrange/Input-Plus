namespace InputPlus.Gestures;

/// <summary>
/// Input conditioning pipeline for a raw pointer stroke:
/// decimate (minimum sample spacing) -&gt; adaptive residual de-jitter -&gt;
/// extent-scaled Ramer-Douglas-Peucker -&gt; centre/scale canonicalisation -&gt;
/// equal-arc-length resampling into the three channels (S, Cos, Sin).
/// Every stage is stateless and deterministic.
/// </summary>
public static class StrokePreprocessor
{
    public const double DefaultSampleStep = 32.0;
    public const double RdpFloor = 0.75;
    public const double RdpExtentFactor = 0.004;
    public const double DirectionMergeDegrees = 18.0;
    public const int MaxTemplatePoints = 128;

    public static IReadOnlyList<Vec2> Decimate(IReadOnlyList<Vec2> raw, double minStep = DefaultSampleStep)
    {
        ArgumentNullException.ThrowIfNull(raw);
        if (raw.Count <= 1) return raw.ToArray();
        double stepSquared = minStep * minStep;
        var kept = new List<Vec2> { raw[0] };
        for (int i = 1; i < raw.Count; i++)
        {
            Vec2 p = raw[i];
            if ((p - kept[^1]).LengthSquared >= stepSquared) kept.Add(p);
        }
        Vec2 last = raw[^1];
        if ((last - kept[^1]).LengthSquared > 1e-12) kept.Add(last);
        return kept;
    }

    /// <summary>
    /// Removes small vertical jitter without flattening corners.  For each
    /// interior point the vertical residual against the neighbour chord is
    /// measured; a three-point residual median is computed; only points whose
    /// residual magnitude stays under twice the stroke's median residual are
    /// corrected towards that median.  End points and X coordinates are fixed.
    /// </summary>
    public static IReadOnlyList<Vec2> Dejitter(IReadOnlyList<Vec2> points)
    {
        ArgumentNullException.ThrowIfNull(points);
        int n = points.Count;
        if (n < 3) return points.ToArray();

        var normalX = new double[n];
        var normalY = new double[n];
        var residual = new double[n];
        for (int i = 1; i < n - 1; i++)
        {
            Vec2 a = points[i - 1];
            Vec2 b = points[i + 1];
            Vec2 chord = b - a;
            double len = chord.Length;
            if (len < 1e-9)
            {
                normalX[i] = 0.0;
                normalY[i] = 0.0;
                residual[i] = 0.0;
                continue;
            }
            // Unit normal perpendicular to the neighbour chord; residual is the
            // signed distance of the point from that chord.
            normalX[i] = -chord.Y / len;
            normalY[i] = chord.X / len;
            residual[i] = Vec2.Cross(chord, points[i] - a) / len;
        }

        double[] magnitudes = new double[n - 2];
        for (int i = 0; i < magnitudes.Length; i++) magnitudes[i] = Math.Abs(residual[i + 1]);
        Array.Sort(magnitudes);
        double medianMagnitude = magnitudes[magnitudes.Length / 2];
        double threshold = Math.Max(2.0, 2.0 * medianMagnitude);

        var result = new Vec2[n];
        result[0] = points[0];
        result[n - 1] = points[n - 1];
        for (int i = 1; i < n - 1; i++)
        {
            if (Math.Abs(residual[i]) > threshold || (normalX[i] == 0.0 && normalY[i] == 0.0))
            {
                result[i] = points[i];
                continue;
            }
            // Within the jitter band: a three-point binomial average along the
            // stroke removes alternating noise; points beyond the band (corners
            // and deliberate curvature) are copied untouched above.
            Vec2 before = i - 1 == 0 ? points[i] : points[i - 1];
            Vec2 after = i + 1 == n - 1 ? points[i] : points[i + 1];
            result[i] = (before + points[i] * 2.0 + after) * 0.25;
        }
        return result;
    }

    /// <summary>
    /// Direction-merge stage: consecutive samples whose bearing from the last
    /// kept anchor stays within the merge angle (default 18 degrees) collapse
    /// into the anchor; a sample is kept as soon as it turns at least that far,
    /// and kept coordinates snap to the integer pixel grid.
    /// </summary>
    public static IReadOnlyList<Vec2> MergeDirections(
        IReadOnlyList<Vec2> points,
        double angleDegrees = DirectionMergeDegrees,
        double grid = 1.0)
    {
        ArgumentNullException.ThrowIfNull(points);
        if (points.Count == 0) return Array.Empty<Vec2>();
        if (points.Count <= 2) return RoundAll(points, grid);
        double cosLimit = Math.Cos(angleDegrees * Math.PI / 180.0);
        var kept = new List<Vec2> { Snap(points[0], grid) };
        Vec2 previous = points[0];
        Vec2 runDirection = default;
        bool hasRun = false;
        for (int i = 1; i < points.Count; i++)
        {
            Vec2 segment = points[i] - previous;
            double length = segment.Length;
            if (length < 1e-9) continue;
            Vec2 unit = segment / length;
            if (!hasRun)
            {
                runDirection = unit;
                hasRun = true;
                previous = points[i];
                continue;
            }
            if (Vec2.Dot(unit, runDirection) >= cosLimit)
            {
                // Bearing stays within the merge angle: extend the current run.
                previous = points[i];
                continue;
            }
            // Bearing turned by at least the merge angle at `previous`: it is a corner.
            kept.Add(Snap(previous, grid));
            runDirection = unit;
            previous = points[i];
        }
        Vec2 last = Snap(points[^1], grid);
        if (Vec2.Distance(last, kept[^1]) > 1e-9) kept.Add(last);
        return kept;
    }

    private static Vec2 Snap(Vec2 p, double grid)
    {
        if (grid <= 0.0) return p;
        return new Vec2(
            Math.Round(p.X / grid, MidpointRounding.AwayFromZero) * grid,
            Math.Round(p.Y / grid, MidpointRounding.AwayFromZero) * grid);
    }

    private static IReadOnlyList<Vec2> RoundAll(IReadOnlyList<Vec2> points, double grid)
    {
        var result = new Vec2[points.Count];
        for (int i = 0; i < points.Count; i++) result[i] = Snap(points[i], grid);
        return result;
    }

    /// <summary>Uniformly subsample to at most maxPoints vertices, keeping both endpoints.</summary>
    public static IReadOnlyList<Vec2> LimitCount(IReadOnlyList<Vec2> points, int maxPoints)
    {
        ArgumentNullException.ThrowIfNull(points);
        if (maxPoints < 2) throw new ArgumentOutOfRangeException(nameof(maxPoints));
        int n = points.Count;
        if (n <= maxPoints) return points.ToArray();
        var result = new Vec2[maxPoints];
        for (int i = 0; i < maxPoints; i++)
        {
            double position = i * (n - 1.0) / (maxPoints - 1);
            int low = (int)Math.Floor(position);
            int high = Math.Min(n - 1, low + 1);
            result[i] = Vec2.Lerp(points[low], points[high], position - low);
        }
        return result;
    }

    public static double RdpEpsilon(IReadOnlyList<Vec2> points)
    {
        double extent = Bounds.Of(points).Extent;
        return Math.Max(RdpFloor, extent * RdpExtentFactor);
    }

    public static IReadOnlyList<Vec2> Simplify(IReadOnlyList<Vec2> points, double epsilon)
    {
        ArgumentNullException.ThrowIfNull(points);
        if (points.Count < 3) return points.ToArray();
        bool[] keep = new bool[points.Count];
        keep[0] = true;
        keep[^1] = true;
        var stack = new Stack<(int First, int Last)>();
        stack.Push((0, points.Count - 1));
        while (stack.Count > 0)
        {
            (int first, int last) = stack.Pop();
            if (last <= first + 1) continue;
            double maxDistance = -1.0;
            int index = -1;
            Vec2 a = points[first];
            Vec2 b = points[last];
            for (int i = first + 1; i < last; i++)
            {
                double d = PointToSegmentDistance(points[i], a, b);
                if (d > maxDistance)
                {
                    maxDistance = d;
                    index = i;
                }
            }
            if (maxDistance > epsilon && index > first)
            {
                keep[index] = true;
                stack.Push((first, index));
                stack.Push((index, last));
            }
        }
        var kept = new List<Vec2>();
        for (int i = 0; i < points.Count; i++)
        {
            if (keep[i]) kept.Add(points[i]);
        }
        return kept;
    }

    private static double PointToSegmentDistance(Vec2 p, Vec2 a, Vec2 b)
    {
        Vec2 ab = b - a;
        double lenSq = ab.LengthSquared;
        if (lenSq < 1e-18) return Vec2.Distance(p, a);
        double t = Math.Clamp(Vec2.Dot(p - a, ab) / lenSq, 0.0, 1.0);
        return Vec2.Distance(p, a + ab * t);
    }

    /// <summary>Translates to the bounding-box centre and scales by the larger extent.</summary>
    public static IReadOnlyList<Vec2> Canonicalize(IReadOnlyList<Vec2> points, out double extent)
    {
        ArgumentNullException.ThrowIfNull(points);
        Bounds bounds = Bounds.Of(points);
        extent = bounds.Extent;
        if (extent < 1e-9) return points.Select(_ => Vec2.Zero).ToArray();
        Vec2 center = bounds.Center;
        var result = new Vec2[points.Count];
        for (int i = 0; i < points.Count; i++)
        {
            result[i] = new Vec2((points[i].X - center.X) / extent, (points[i].Y - center.Y) / extent);
        }
        return result;
    }

    /// <summary>Equal arc-length resampling and channel extraction.</summary>
    public static ResampledStroke Resample(IReadOnlyList<Vec2> canonical, int sampleCount = ResampledStroke.DefaultSamples)
    {
        ArgumentNullException.ThrowIfNull(canonical);
        if (sampleCount < 2) throw new ArgumentOutOfRangeException(nameof(sampleCount));
        if (canonical.Count == 0) return ResampledStroke.Empty(sampleCount);

        var cumulative = new double[canonical.Count];
        for (int i = 1; i < canonical.Count; i++)
        {
            cumulative[i] = cumulative[i - 1] + Vec2.Distance(canonical[i - 1], canonical[i]);
        }
        double total = cumulative[^1];
        var points = new Vec2[sampleCount];
        if (total < 1e-12)
        {
            for (int i = 0; i < sampleCount; i++) points[i] = canonical[0];
        }
        else
        {
            int segment = 0;
            for (int i = 0; i < sampleCount; i++)
            {
                double target = total * i / (sampleCount - 1);
                while (segment < canonical.Count - 2 && cumulative[segment + 1] < target) segment++;
                double segStart = cumulative[segment];
                double segEnd = cumulative[segment + 1];
                double t = segEnd - segStart < 1e-15 ? 0.0 : (target - segStart) / (segEnd - segStart);
                points[i] = Vec2.Lerp(canonical[segment], canonical[segment + 1], Math.Clamp(t, 0.0, 1.0));
            }
        }
        return ResampledStroke.FromPoints(points);
    }

    /// <summary>
    /// Compressed polyline used before canonicalisation: 32 px decimation,
    /// de-jitter, 18 degree direction merge with integer snapping, the template
    /// point cap (128 by default) and extent-scaled RDP simplification.
    /// </summary>
    public static IReadOnlyList<Vec2> Compress(
        IReadOnlyList<Vec2> raw,
        int maxPoints = MaxTemplatePoints,
        double sampleStep = DefaultSampleStep,
        double mergeDegrees = DirectionMergeDegrees)
    {
        IReadOnlyList<Vec2> decimated = Decimate(raw, sampleStep);
        IReadOnlyList<Vec2> cleaned = Dejitter(decimated);
        IReadOnlyList<Vec2> merged = MergeDirections(cleaned, mergeDegrees, 1.0);
        IReadOnlyList<Vec2> limited = LimitCount(merged, maxPoints);
        return Simplify(limited, RdpEpsilon(limited));
    }

    /// <summary>Full preprocessing pipeline used for recognition queries and templates.</summary>
    public static ResampledStroke Prepare(
        IReadOnlyList<Vec2> raw,
        int sampleCount = ResampledStroke.DefaultSamples,
        int maxPoints = MaxTemplatePoints)
    {
        IReadOnlyList<Vec2> simplified = Compress(raw, maxPoints);
        IReadOnlyList<Vec2> canonical = Canonicalize(simplified, out _);
        return Resample(canonical, sampleCount);
    }
}
