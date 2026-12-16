namespace InputPlus.Gestures;

/// <summary>One cubic Bezier segment of an approximated trail.</summary>
public readonly record struct BezierSegment(Vec2 P0, Vec2 C1, Vec2 C2, Vec2 P3)
{
    public Vec2 Evaluate(double t)
    {
        double u = 1.0 - t;
        double b0 = u * u * u;
        double b1 = 3.0 * u * u * t;
        double b2 = 3.0 * u * t * t;
        double b3 = t * t * t;
        return new Vec2(
            b0 * P0.X + b1 * C1.X + b2 * C2.X + b3 * P3.X,
            b0 * P0.Y + b1 * C1.Y + b2 * C2.Y + b3 * P3.Y);
    }
}

/// <summary>
/// Trail approximation for the on-screen gesture ink.  Raw pointer points are
/// thinned adaptively (spacing alone decides retention, with a curvature guard)
/// and converted to cubic Bezier spans using a Catmull-Rom style tangent
/// construction, so the rendered curve stays within a few percent of the raw
/// polyline while emitting far fewer vertices.
/// </summary>
public sealed class GestureTrailBuilder
{
    private readonly double _minSpacing;
    private readonly double _minTurnDegrees;
    private readonly List<Vec2> _kept = new();

    public GestureTrailBuilder(double minSpacing = 6.0, double minTurnDegrees = 12.0)
    {
        _minSpacing = minSpacing;
        _minTurnDegrees = minTurnDegrees;
    }

    public IReadOnlyList<Vec2> Points => _kept;

    public int RawCount { get; private set; }

    public void Reset()
    {
        _kept.Clear();
        RawCount = 0;
    }

    public void Add(Vec2 point)
    {
        RawCount++;
        if (_kept.Count == 0)
        {
            _kept.Add(point);
            return;
        }
        Vec2 last = _kept[^1];
        double distance = Vec2.Distance(point, last);
        if (distance < 1e-9) return;
        bool keep = distance >= _minSpacing;
        if (!keep && _kept.Count >= 2)
        {
            Vec2 previous = _kept[^2];
            Vec2 d1 = last - previous;
            Vec2 d2 = point - last;
            double cos = Vec2.Dot(d1, d2) / (d1.Length * d2.Length + 1e-15);
            cos = Math.Clamp(cos, -1.0, 1.0);
            double turnDegrees = Math.Acos(cos) * 180.0 / Math.PI;
            keep = turnDegrees >= _minTurnDegrees;
        }
        if (keep) _kept.Add(point);
    }

    /// <summary>Force the final pointer position into the trail as the last point.</summary>
    public void Seal(Vec2 finalPoint)
    {
        if (_kept.Count == 0)
        {
            _kept.Add(finalPoint);
            return;
        }
        Vec2 last = _kept[^1];
        if (Vec2.Distance(last, finalPoint) < 1e-9) return;
        if (_kept.Count >= 2)
        {
            Vec2 previous = _kept[^2];
            Vec2 d1 = last - previous;
            Vec2 d2 = finalPoint - last;
            double cos = Math.Clamp(Vec2.Dot(d1, d2) / (d1.Length * d2.Length + 1e-15), -1.0, 1.0);
            double turnDegrees = Math.Acos(cos) * 180.0 / Math.PI;
            if (Vec2.Distance(last, finalPoint) < _minSpacing && turnDegrees < _minTurnDegrees)
            {
                _kept[^1] = finalPoint;
                return;
            }
        }
        _kept.Add(finalPoint);
    }

    public IReadOnlyList<BezierSegment> BuildBezier()
    {
        int n = _kept.Count;
        if (n < 2) return Array.Empty<BezierSegment>();
        var segments = new List<BezierSegment>(n - 1);
        for (int i = 0; i < n - 1; i++)
        {
            Vec2 p0 = _kept[i];
            Vec2 p1 = _kept[i + 1];
            Vec2 before = i == 0 ? p0 : _kept[i - 1];
            Vec2 after = i + 2 < n ? _kept[i + 2] : p1;
            Vec2 c1 = p0 + (p1 - before) * (1.0 / 6.0);
            Vec2 c2 = p1 - (after - p0) * (1.0 / 6.0);
            segments.Add(new BezierSegment(p0, c1, c2, p1));
        }
        return segments;
    }
}

public static class TrailGeometry
{
    /// <summary>Uniformly sample the Bezier chain into a polyline.</summary>
    public static IReadOnlyList<Vec2> SamplePolyline(IReadOnlyList<BezierSegment> segments, int perSegment = 12)
    {
        ArgumentNullException.ThrowIfNull(segments);
        if (segments.Count == 0) return Array.Empty<Vec2>();
        var points = new List<Vec2>((segments.Count * perSegment) + 1);
        for (int s = 0; s < segments.Count; s++)
        {
            int steps = perSegment;
            int start = s == 0 ? 0 : 1;
            for (int k = start; k <= steps; k++)
            {
                points.Add(segments[s].Evaluate(k / (double)steps));
            }
        }
        return points;
    }

    /// <summary>Maximum deviation of a sampled approximation from a reference polyline.</summary>
    public static double MaxDeviation(IReadOnlyList<Vec2> reference, IReadOnlyList<Vec2> approximation)
    {
        ArgumentNullException.ThrowIfNull(reference);
        ArgumentNullException.ThrowIfNull(approximation);
        double worst = 0.0;
        foreach (Vec2 p in approximation)
        {
            double nearest = double.PositiveInfinity;
            for (int i = 0; i < reference.Count - 1; i++)
            {
                double d = DistanceToSegment(p, reference[i], reference[i + 1]);
                if (d < nearest) nearest = d;
            }
            if (reference.Count == 1) nearest = Vec2.Distance(p, reference[0]);
            if (nearest > worst) worst = nearest;
        }
        return worst;
    }

    private static double DistanceToSegment(Vec2 p, Vec2 a, Vec2 b)
    {
        Vec2 ab = b - a;
        double lenSq = ab.LengthSquared;
        if (lenSq < 1e-18) return Vec2.Distance(p, a);
        double t = Math.Clamp(Vec2.Dot(p - a, ab) / lenSq, 0.0, 1.0);
        return Vec2.Distance(p, a + ab * t);
    }
}
