namespace InputPlus.Gestures;

/// <summary>
/// Equal-arc-length resampled stroke with three feature channels per sample:
/// S (cumulative signed turning in units of pi, rotation invariant),
/// Cos and Sin (unit tangent direction).  Sample count is fixed at 64.
/// </summary>
public sealed class ResampledStroke
{
    public const int DefaultSamples = 64;

    private ResampledStroke(int count)
    {
        Count = count;
        Points = new Vec2[count];
        S = new double[count];
        Cos = new double[count];
        Sin = new double[count];
    }

    public int Count { get; }

    public Vec2[] Points { get; }

    public double[] S { get; }

    public double[] Cos { get; }

    public double[] Sin { get; }

    public static ResampledStroke Empty(int count) => new(count);

    public static ResampledStroke FromPoints(Vec2[] points)
    {
        ArgumentNullException.ThrowIfNull(points);
        int n = points.Length;
        var stroke = new ResampledStroke(n);
        if (n == 0) return stroke;
        Array.Copy(points, stroke.Points, n);

        double prevCos = 1.0, prevSin = 0.0;
        for (int i = 0; i < n; i++)
        {
            Vec2 tangent;
            if (n == 1) tangent = new Vec2(1.0, 0.0);
            else if (i == 0) tangent = points[1] - points[0];
            else if (i == n - 1) tangent = points[n - 1] - points[n - 2];
            else tangent = points[i + 1] - points[i - 1];
            Vec2 unit = Vec2.Normalize(tangent, new Vec2(prevCos, prevSin));
            prevCos = unit.X;
            prevSin = unit.Y;
            stroke.Cos[i] = unit.X;
            stroke.Sin[i] = unit.Y;
        }

        double cumulativeTurn = 0.0;
        double prevAngle = Math.Atan2(stroke.Sin[0], stroke.Cos[0]);
        for (int i = 1; i < n; i++)
        {
            double angle = Math.Atan2(stroke.Sin[i], stroke.Cos[i]);
            double delta = angle - prevAngle;
            while (delta > Math.PI) delta -= 2.0 * Math.PI;
            while (delta < -Math.PI) delta += 2.0 * Math.PI;
            cumulativeTurn += delta;
            stroke.S[i] = cumulativeTurn / Math.PI;
            prevAngle = angle;
        }
        // Closed loops return to their starting point: include the turning at the
        // seam between the last and the first tangent so the accumulated signed
        // turning covers the full loop instead of stopping one corner short.
        if (n >= 3 && Vec2.Distance(points[0], points[n - 1]) <= 1e-6)
        {
            double seam = Math.Atan2(stroke.Sin[0], stroke.Cos[0]) - prevAngle;
            while (seam > Math.PI) seam -= 2.0 * Math.PI;
            while (seam < -Math.PI) seam += 2.0 * Math.PI;
            cumulativeTurn += seam;
            stroke.S[n - 1] = cumulativeTurn / Math.PI;
        }
        return stroke;
    }
}
