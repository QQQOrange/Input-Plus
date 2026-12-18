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
            /* 拐弯保点的前提是「上一段本身是条像样的线」（≥ minSpacing）：
             * 2px 一采样的手抖轨迹上，相邻两段都只有 2px 长，任何一点噪声
             * 都能凑出几十度转角；拿它当拐点会把每个采样点都收成顶点，
             * 屏幕上就是 2px 一个尖角的锯齿。上一段太短时这一下只是线头推进，
             * 交给 Seal 顶掉末点，不进顶点串。 */
            Vec2 previous = _kept[^2];
            Vec2 d1 = last - previous;
            if (d1.Length >= _minSpacing)
            {
                Vec2 d2 = point - last;
                double cos = Vec2.Dot(d1, d2) / (d1.Length * d2.Length + 1e-15);
                cos = Math.Clamp(cos, -1.0, 1.0);
                double turnDegrees = Math.Acos(cos) * 180.0 / Math.PI;
                keep = turnDegrees >= _minTurnDegrees;
            }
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
            bool trustedTurn = d1.Length >= _minSpacing && turnDegrees >= _minTurnDegrees;
            if (Vec2.Distance(last, finalPoint) < _minSpacing && !trustedTurn)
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

        /* 渲染用的顶点串先按手抖幅度自适应低通，再建贝塞尔：
         * 屏幕上的轨迹是给人看的，不必逐点穿过带噪声的原采样点 —— 逐点穿过
         * 就等于把每一下手抖都画成折角。估计出来的抖动很小时（干净直线/直角）
         * 原样返回，不改变任何现有形状；手抖越大抹得越宽，但首尾钉回原处，
         * 线头始终贴住光标。 */
        IReadOnlyList<Vec2> pts = _kept;
        if (n >= 7)
        {
            /* 顶点平均间距是关键分辨：干净的大圆弧/折线按转角门限抽完很稀
             *（30px 一级），插值本身就圆滑，不该再抹；只有手抖把顶点打密到
             * 6~15px 一级时，顶点序列才是噪声锯齿，才需要低通。 */
            double pathLength = 0.0;
            for (int i = 1; i < n; i++) pathLength += Vec2.Distance(_kept[i - 1], _kept[i]);
            double spacing = pathLength / (n - 1);
            if (spacing <= _minSpacing * 3.0)
            {
                double estimate = StrokePreprocessor.EstimateJitter(_kept, 24.0);
                if (estimate >= 0.35)
                {
                    double sigma = Math.Clamp(estimate * 6.0, 5.0, 40.0);
                    IReadOnlyList<Vec2> smoothed = StrokePreprocessor.Smooth(_kept, sigma);
                    var pinned = new Vec2[n];
                    for (int i = 0; i < n; i++) pinned[i] = smoothed[i];
                    pinned[0] = _kept[0];
                    pinned[n - 1] = _kept[n - 1];
                    pts = pinned;
                }
            }
        }

        /* 切线按弦长归一后取相邻两段的加权平均（每点一个切线，长度 ≤ 1）：
         * 旧写法 (p1 - before)/6 在相邻段长短悬殊时（抽稀后的顶点串很常见）
         * 控制臂会超过本段弦长，贝塞尔回头打圈 —— 又是一种锯齿。
         * 加权平均后：直线段控制点正好落在 1/3、2/3，曲线/拐角不超调。 */
        var tangent = new Vec2[n];
        for (int i = 0; i < n; i++)
        {
            if (i == 0)
            {
                tangent[i] = Unit(pts[1] - pts[0]);
            }
            else if (i == n - 1)
            {
                tangent[i] = Unit(pts[n - 1] - pts[n - 2]);
            }
            else
            {
                Vec2 inVec = pts[i] - pts[i - 1];
                Vec2 outVec = pts[i + 1] - pts[i];
                double inLen = inVec.Length, outLen = outVec.Length;
                if (inLen < 1e-9) tangent[i] = Unit(outVec);
                else if (outLen < 1e-9) tangent[i] = Unit(inVec);
                else tangent[i] = (inVec + outVec) / (inLen + outLen);
            }
        }

        var segments = new List<BezierSegment>(n - 1);
        for (int i = 0; i < n - 1; i++)
        {
            Vec2 p0 = pts[i];
            Vec2 p1 = pts[i + 1];
            double chord = Vec2.Distance(p0, p1);
            Vec2 c1 = p0 + tangent[i] * (chord / 3.0);
            Vec2 c2 = p1 - tangent[i + 1] * (chord / 3.0);
            segments.Add(new BezierSegment(p0, c1, c2, p1));
        }
        return segments;
    }

    private static Vec2 Unit(Vec2 v)
    {
        double len = v.Length;
        return len < 1e-9 ? default : v / len;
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
