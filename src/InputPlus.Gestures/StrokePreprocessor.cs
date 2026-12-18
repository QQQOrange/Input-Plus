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

    /// <summary>统一坐标系的长边：模板 <c>Path</c> 的 0~1000 归一化尺度。</summary>
    public const double ConditioningExtent = 1000.0;

    /// <summary>统一后的等弧长点距（= 长边的 0.4%，与 500px 手绘 ~2px 采点同密度）。</summary>
    public const double ConditioningDensityStep = 4.0;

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
    /// 沿弧长做高斯低通（半径 sigma，和点集同单位）。前后两侧走同一个核：
    /// 手抖是逐点白噪声，等弧长重采样时会被放大成方向噪声（±8px 在 240px 的
    /// 手势上就是 ±3.3% 长边）；按固定弧长窗口先压掉，拐角两侧一起被抹圆，
    /// 形状比较不受影响，只有噪声被削掉。首尾点固定在原位。
    /// </summary>
    public static IReadOnlyList<Vec2> Smooth(IReadOnlyList<Vec2> points, double sigma)
    {
        ArgumentNullException.ThrowIfNull(points);
        int n = points.Count;
        if (n < 3 || !(sigma > 1e-9)) return points.ToArray();

        double spacing = 0.0;
        for (int i = 1; i < n; i++) spacing += Vec2.Distance(points[i - 1], points[i]);
        spacing /= (n - 1);
        if (spacing < 1e-9) return points.ToArray();

        int radius = Math.Max(1, (int)Math.Round(2.5 * sigma / spacing));
        var weights = new double[radius + 1];
        double sumW = 0.0;
        for (int k = 0; k <= radius; k++)
        {
            double x = k * spacing / sigma;
            weights[k] = Math.Exp(-0.5 * x * x);
            sumW += k == 0 ? weights[k] : 2.0 * weights[k];
        }

        var result = new Vec2[n];
        for (int i = 0; i < n; i++)
        {
            double sx = 0.0, sy = 0.0, sw = 0.0;
            for (int k = -radius; k <= radius; k++)
            {
                int idx = i + k;
                // 端点按镜面延伸取邻点：不把端点钉在噪声原处，首尾切线也连续
                if (idx < 0) idx = -idx;
                else if (idx >= n) idx = 2 * n - 2 - idx;
                idx = Math.Clamp(idx, 0, n - 1);
                double w = weights[Math.Abs(k)];
                sx += points[idx].X * w;
                sy += points[idx].Y * w;
                sw += w;
            }
            result[i] = new Vec2(sx / sw, sy / sw);
        }
        return result;
    }

    /// <summary>
    /// 手抖幅度估计：在等弧长密点上，每个采样点相对「左右各前进约 span 弦长」的
    /// 邻点弦的垂直距离，取中位数（拐角只占少数点，中位数稳健）。
    /// 窗口按**欧氏弦长**而不是点数/弧长取：手抖会把轨迹折成锯齿、弧长虚增 2~3 倍，
    /// 按点数取的窗口会全部落在同一小段锯齿里，残差恒接近 0、估不出噪声。
    /// </summary>
    public static double EstimateJitter(IReadOnlyList<Vec2> points, double span = 100.0)
    {
        ArgumentNullException.ThrowIfNull(points);
        int n = points.Count;
        if (n < 7) return 0.0;
        double extent = Bounds.Of(points).Extent;
        double reach = Math.Max(span, 0.08 * extent);
        int stride = Math.Max(1, n / 192);
        var residuals = new List<double>(n / stride + 1);
        for (int i = stride; i < n - stride; i += stride)
        {
            int left = i - 1;
            while (left > 0 && Vec2.Distance(points[i], points[left - 1]) < reach) left--;
            int right = i + 1;
            while (right < n - 1 && Vec2.Distance(points[i], points[right + 1]) < reach) right++;
            if (left <= 0 && Vec2.Distance(points[i], points[left]) < reach * 0.5) continue;
            if (right >= n - 1 && Vec2.Distance(points[i], points[right]) < reach * 0.5) continue;
            Vec2 chord = points[right] - points[left];
            double len = chord.Length;
            if (len < 1e-9) continue;
            residuals.Add(Math.Abs(Vec2.Cross(chord, points[i] - points[left]) / len));
        }
        if (residuals.Count == 0) return 0.0;
        residuals.Sort();
        return residuals[residuals.Count / 2];
    }

    /// <summary>按估计出的手抖幅度自适应选平滑宽度（干净形状几乎不动，越抖抹得越宽）。</summary>
    public static IReadOnlyList<Vec2> SmoothAdaptive(IReadOnlyList<Vec2> points, double minSigma = 4.0, double maxSigma = 72.0, double gain = 3.5)
    {
        double jitter = EstimateJitter(points);
        double sigma = Math.Clamp(gain * jitter, minSigma, maxSigma);
        return Smooth(points, sigma);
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
    /// Legacy diagnostic compressor (fixed-pixel decimation / de-jitter / direction
    /// merge / point cap / extent-scaled RDP). Not on the recognition path any more:
    /// the template coordinate space (0..1000) and hand-drawn pixels have different
    /// absolute units, so thinning must run after scale/density normalisation in
    /// <c>GestureEngineAdapter.BuildShape</c>. Kept for probes and old callers.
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

    /// <summary>
    /// 把任意单位的原始轨迹（模板 0~1000、手绘设备像素、测试里的合成折线）放进同一把尺：
    /// 等比缩放到长边 <see cref="ConditioningExtent"/> → 按 <see cref="ConditioningDensityStep"/>
    /// 等弧长加密 → <see cref="SmoothAdaptive"/> 手抖低通 → 交给 <see cref="Prepare"/>。
    /// 缺了「同尺 + 加密 + 低通」这三步，同一形状的稀疏模板与密采样手绘会落在不同的点密度和
    /// 噪声水平上，绝对单位阈值与逐点 DTW 对齐都会错位（±6px 手抖在 8px 步长上就是 ~45° 方向噪声）。
    /// </summary>
    public static ResampledStroke Condition(
        IReadOnlyList<Vec2> raw,
        int sampleCount = ResampledStroke.DefaultSamples)
    {
        ArgumentNullException.ThrowIfNull(raw);
        if (raw.Count < 3) return Prepare(raw, sampleCount);
        double minX = raw[0].X, maxX = raw[0].X, minY = raw[0].Y, maxY = raw[0].Y;
        for (int i = 1; i < raw.Count; i++)
        {
            Vec2 p = raw[i];
            if (p.X < minX) minX = p.X;
            if (p.X > maxX) maxX = p.X;
            if (p.Y < minY) minY = p.Y;
            if (p.Y > maxY) maxY = p.Y;
        }
        double extent = Math.Max(maxX - minX, maxY - minY);
        if (!(extent > 1e-9)) return Prepare(raw, sampleCount);
        double k = ConditioningExtent / extent;
        double cx = (minX + maxX) * 0.5, cy = (minY + maxY) * 0.5;
        var scaled = new Vec2[raw.Count];
        for (int i = 0; i < raw.Count; i++)
        {
            scaled[i] = new Vec2((raw[i].X - cx) * k, (raw[i].Y - cy) * k);
        }
        IReadOnlyList<Vec2> dense = Densify(scaled, ConditioningDensityStep);
        IReadOnlyList<Vec2> smoothed = SmoothAdaptive(dense);
        return Prepare(smoothed, sampleCount);
    }

    /// <summary>等弧长加密（保留首尾，段内线性插值），点距不超过 spacing。</summary>
    private static IReadOnlyList<Vec2> Densify(IReadOnlyList<Vec2> points, double spacing)
    {
        if (points.Count < 2) return points.ToArray();
        double total = 0.0;
        for (int i = 1; i < points.Count; i++) total += Vec2.Distance(points[i - 1], points[i]);
        if (total < 1e-9) return points.ToArray();
        int count = Math.Max(2, (int)Math.Ceiling(total / spacing) + 1);
        var list = new Vec2[count];
        int segment = 0;
        double acc = 0.0;
        double segLen = Vec2.Distance(points[0], points[1]);
        for (int k = 0; k < count; k++)
        {
            double target = total * k / (count - 1);
            while (segment < points.Count - 2 && acc + segLen < target)
            {
                acc += segLen;
                segment++;
                segLen = Vec2.Distance(points[segment], points[segment + 1]);
            }
            double t = segLen < 1e-12 ? 0.0 : Math.Clamp((target - acc) / segLen, 0.0, 1.0);
            list[k] = Vec2.Lerp(points[segment], points[segment + 1], t);
        }
        return list;
    }

    /// <summary>
    /// Recognition preprocessing shared by templates and drawn strokes:
    /// one de-jitter pass, translate/scale to the unit bounding box, equal
    /// arc-length resampling. Absolute-unit thinning (decimation, direction
    /// merge, RDP) is intentionally excluded — both sides are already mapped
    /// to the same 0..1000 extent and density by the adapter.
    /// </summary>
    public static ResampledStroke Prepare(
        IReadOnlyList<Vec2> raw,
        int sampleCount = ResampledStroke.DefaultSamples,
        int maxPoints = MaxTemplatePoints)
    {
        IReadOnlyList<Vec2> cleaned = Dejitter(raw);
        IReadOnlyList<Vec2> canonical = Canonicalize(cleaned, out _);
        return Resample(canonical, sampleCount);
    }
}
