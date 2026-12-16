namespace InputPlus.Gestures;

/// <summary>Two dimensional point/vector in pixel or normalised coordinates.</summary>
public readonly record struct Vec2(double X, double Y)
{
    public static Vec2 Zero => new(0.0, 0.0);

    public double LengthSquared => X * X + Y * Y;

    public double Length => Math.Sqrt(LengthSquared);

    public static Vec2 operator +(Vec2 a, Vec2 b) => new(a.X + b.X, a.Y + b.Y);

    public static Vec2 operator -(Vec2 a, Vec2 b) => new(a.X - b.X, a.Y - b.Y);

    public static Vec2 operator *(Vec2 a, double k) => new(a.X * k, a.Y * k);

    public static Vec2 operator /(Vec2 a, double k) => new(a.X / k, a.Y / k);

    public static double Dot(Vec2 a, Vec2 b) => a.X * b.X + a.Y * b.Y;

    public static double Cross(Vec2 a, Vec2 b) => a.X * b.Y - a.Y * b.X;

    public static double Distance(Vec2 a, Vec2 b) => (a - b).Length;

    public static Vec2 Lerp(Vec2 a, Vec2 b, double t) => new(a.X + (b.X - a.X) * t, a.Y + (b.Y - a.Y) * t);

    /// <summary>Unit vector, or <paramref name="fallback"/> when the vector is degenerate.</summary>
    public static Vec2 Normalize(Vec2 v, Vec2 fallback)
    {
        double len = v.Length;
        return len < 1e-12 ? fallback : new Vec2(v.X / len, v.Y / len);
    }
}

/// <summary>Axis aligned bounds helper.</summary>
public readonly record struct Bounds(double MinX, double MinY, double MaxX, double MaxY)
{
    public double Width => MaxX - MinX;

    public double Height => MaxY - MinY;

    public double Extent => Math.Max(Width, Height);

    public Vec2 Center => new((MinX + MaxX) * 0.5, (MinY + MaxY) * 0.5);

    public static Bounds Of(IReadOnlyList<Vec2> points)
    {
        ArgumentNullException.ThrowIfNull(points);
        if (points.Count == 0) return new Bounds(0, 0, 0, 0);
        double minX = points[0].X, maxX = points[0].X, minY = points[0].Y, maxY = points[0].Y;
        for (int i = 1; i < points.Count; i++)
        {
            Vec2 p = points[i];
            if (p.X < minX) minX = p.X;
            if (p.X > maxX) maxX = p.X;
            if (p.Y < minY) minY = p.Y;
            if (p.Y > maxY) maxY = p.Y;
        }
        return new Bounds(minX, minY, maxX, maxY);
    }
}
