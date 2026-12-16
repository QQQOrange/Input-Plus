namespace InputPlus.HoldDrag;

/// <summary>Axis-aligned rectangle in virtual-screen pixels (Y grows downward).</summary>
public readonly record struct Rect(double X, double Y, double Width, double Height)
{
    public double Left => X;

    public double Top => Y;

    public double Right => X + Width;

    public double Bottom => Y + Height;

    public double CenterX => X + Width * 0.5;

    public double CenterY => Y + Height * 0.5;

    public static Rect FromEdges(double left, double top, double right, double bottom) =>
        new(left, top, Math.Max(0.0, right - left), Math.Max(0.0, bottom - top));

    public Rect Translate(double dx, double dy) => new(X + dx, Y + dy, Width, Height);

    public bool Contains(double px, double py) => px >= Left && px <= Right && py >= Top && py <= Bottom;
}

public readonly record struct PointD(double X, double Y)
{
    public static PointD Zero => new(0.0, 0.0);

    public static PointD operator +(PointD a, PointD b) => new(a.X + b.X, a.Y + b.Y);

    public static PointD operator -(PointD a, PointD b) => new(a.X - b.X, a.Y - b.Y);

    public double Length => Math.Sqrt(X * X + Y * Y);
}

/// <summary>One monitor as captured in a desktop snapshot.</summary>
public sealed record MonitorInfo(Rect Bounds, Rect WorkArea, int Dpi)
{
    public bool Contains(PointD p) => Bounds.Contains(p.X, p.Y);

    public double DistanceSquared(PointD p)
    {
        double dx = 0.0, dy = 0.0;
        if (p.X < Bounds.Left) dx = Bounds.Left - p.X;
        else if (p.X > Bounds.Right) dx = p.X - Bounds.Right;
        if (p.Y < Bounds.Top) dy = Bounds.Top - p.Y;
        else if (p.Y > Bounds.Bottom) dy = p.Y - Bounds.Bottom;
        return dx * dx + dy * dy;
    }
}

/// <summary>
/// Immutable per-monitor desktop snapshot with change notification.  Every
/// monitor carries its own bounds, work area and DPI so snapping never assumes
/// a single primary monitor or a uniform scale factor.
/// </summary>
public sealed class DesktopSnapshot
{
    private IReadOnlyList<MonitorInfo> _monitors;

    public DesktopSnapshot(IEnumerable<MonitorInfo> monitors)
    {
        ArgumentNullException.ThrowIfNull(monitors);
        _monitors = monitors.ToArray();
        if (_monitors.Count == 0) throw new ArgumentException("at least one monitor is required", nameof(monitors));
    }

    public event Action<DesktopSnapshot>? MonitorsChanged;

    public IReadOnlyList<MonitorInfo> Monitors => _monitors;

    public MonitorInfo Primary => _monitors[0];

    /// <summary>Monitor containing the point, else the nearest monitor by bounds.</summary>
    public MonitorInfo MonitorAt(PointD point)
    {
        MonitorInfo? best = null;
        double bestDistance = double.PositiveInfinity;
        foreach (MonitorInfo monitor in _monitors)
        {
            if (monitor.Contains(point)) return monitor;
            double d = monitor.DistanceSquared(point);
            if (d < bestDistance)
            {
                bestDistance = d;
                best = monitor;
            }
        }
        return best!;
    }

    public Rect WorkAreaAt(PointD point) => MonitorAt(point).WorkArea;

    /// <summary>Replace the monitor list; raises MonitorsChanged only on real change.</summary>
    public bool Update(IEnumerable<MonitorInfo> monitors)
    {
        ArgumentNullException.ThrowIfNull(monitors);
        MonitorInfo[] next = monitors.ToArray();
        if (next.Length == 0) throw new ArgumentException("at least one monitor is required", nameof(monitors));
        if (next.Length == _monitors.Count)
        {
            bool same = true;
            for (int i = 0; i < next.Length; i++)
            {
                if (next[i] != _monitors[i])
                {
                    same = false;
                    break;
                }
            }
            if (same) return false;
        }
        _monitors = next;
        MonitorsChanged?.Invoke(this);
        return true;
    }
}

/// <summary>
/// Six cursor-position weights describing how strongly the pointer is attached
/// to each anchor of its axis: Low (left/top edge), Mid (centre), High
/// (right/bottom edge).  Each axis triple is non-negative and sums to one for
/// every cursor position.  In the middle of each half, an edge weight and the
/// centre weight are positive at the same time, so edge-band x centre-band
/// combinations that a single exclusive scalar could not express are all
/// reachable.
/// </summary>
public readonly record struct EdgeWeights(
    double LowX,
    double MidX,
    double HighX,
    double LowY,
    double MidY,
    double HighY)
{
    public double AxisXSum => LowX + MidX + HighX;

    public double AxisYSum => LowY + MidY + HighY;

    public bool IsNormalized =>
        LowX >= -1e-12 && MidX >= -1e-12 && HighX >= -1e-12 &&
        LowY >= -1e-12 && MidY >= -1e-12 && HighY >= -1e-12 &&
        Math.Abs(AxisXSum - 1.0) <= 1e-9 && Math.Abs(AxisYSum - 1.0) <= 1e-9;

    public bool IsXLow => LowX > 0.0;

    public bool IsXMid => MidX > 0.0;

    public bool IsXHigh => HighX > 0.0;

    public bool IsYLow => LowY > 0.0;

    public bool IsYMid => MidY > 0.0;

    public bool IsYHigh => HighY > 0.0;

    /// <summary>Weights for a point measured against a reference rectangle.</summary>
    public static EdgeWeights FromPoint(Rect reference, PointD point)
    {
        double ux = reference.Width <= 0.0 ? 0.5 : (point.X - reference.Left) / reference.Width;
        double uy = reference.Height <= 0.0 ? 0.5 : (point.Y - reference.Top) / reference.Height;
        (double lx, double mx, double hx) = Triple(ux);
        (double ly, double my, double hy) = Triple(uy);
        return new EdgeWeights(lx, mx, hx, ly, my, hy);
    }

    /// <summary>
    /// Anchor emphasis weights on the unit interval.  Towards the midpoint the
    /// centre anchor dominates quadratically (mid = 1 - t^2); towards either
    /// end the matching edge anchor takes over (edge = t^2).  Weights are always
    /// non-negative and sum to one; away from both ends the edge and centre
    /// weights are simultaneously positive, which creates a sticky pull towards
    /// centre alignment while keeping the motion continuous.
    /// </summary>
    public static (double Low, double Mid, double High) Triple(double u)
    {
        if (double.IsNaN(u)) u = 0.5;
        u = Math.Clamp(u, 0.0, 1.0);
        if (u <= 0.5)
        {
            double t = 1.0 - 2.0 * u;
            double low = t * t;
            return (low, 1.0 - low, 0.0);
        }
        double s = 2.0 * u - 1.0;
        double high = s * s;
        return (0.0, 1.0 - high, high);
    }
}
