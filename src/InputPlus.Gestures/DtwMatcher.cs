namespace InputPlus.Gestures;

/// <summary>Recognition thresholds and alignment regularisers.</summary>
public sealed record AlignTuning
{
    public double Threshold { get; init; } = 0.05;
    public double TieMarginRatio { get; init; } = 0.20;
    public double ImmediateThreshold { get; init; } = 0.035;
    public double ImmediateTieFloor { get; init; } = 0.02;
    public double BandWidth { get; init; } = 0.10;
    public double StepPenalty { get; init; } = 0.06;

    public static AlignTuning Default { get; } = new();
}

public sealed record GestureTemplate(string Id, string Action, ResampledStroke Stroke)
{
    public static GestureTemplate FromRaw(string id, string action, IEnumerable<Vec2> rawPoints, int maxPoints = StrokePreprocessor.MaxTemplatePoints)
    {
        ArgumentNullException.ThrowIfNull(rawPoints);
        return new GestureTemplate(id, action, StrokePreprocessor.Condition(rawPoints.ToArray(), ResampledStroke.DefaultSamples));
    }
}

public sealed record GestureMatch(
    bool Accepted,
    bool Ambiguous,
    GestureTemplate? Template,
    string? Action,
    double Distance,
    double RunnerUpDistance);

/// <summary>
/// Weighted dynamic-time-warping matcher between two equal-length three-channel
/// strokes.  The alignment is constrained to a Sakoe-Chiba band around the
/// diagonal and pays a small penalty for horizontal/vertical steps, so identical
/// strokes score exactly zero while direction order (which is what distinguishes
/// gestures such as close vs sleep) is preserved.  Every template is evaluated;
/// no approximate index is used, which keeps the accepted path trivially
/// identical to the exhaustive path.
/// </summary>
public sealed class DtwMatcher
{
    private const double TurnWeight = 0.10;

    /// <summary>
    /// 距离刻度对齐：方向项 <c>1 - cos Δ</c> 在小角度下约等于 <c>Δ²/2</c>，
    /// 乘 <c>4/π²</c> 后就是「以 π 为单位的角度差的平方」<c>(Δ/π)²</c> 的两倍 ——
    /// 与阈值 0.05 的原版口径同一把尺（均匀歪 25° 约 0.039 仍认，歪 30° 约 0.056 不认）。
    /// 不乘这一步，阈值 0.05 实际只容得下 18° 的整笔旋转，手稍歪一点就超阈。
    /// </summary>
    private const double DirectionScale = 4.0 / (Math.PI * Math.PI);

    private readonly IReadOnlyList<GestureTemplate> _templates;
    private readonly AlignTuning _tuning;
    private double[] _prev;
    private double[] _curr;

    public DtwMatcher(IReadOnlyList<GestureTemplate> templates, AlignTuning? tuning = null)
    {
        ArgumentNullException.ThrowIfNull(templates);
        _templates = templates;
        _tuning = tuning ?? AlignTuning.Default;
        if (_tuning.BandWidth <= 0.0 || _tuning.BandWidth >= 1.0) throw new ArgumentOutOfRangeException(nameof(tuning));
        if (_tuning.StepPenalty < 0.0) throw new ArgumentOutOfRangeException(nameof(tuning));
        _prev = new double[ResampledStroke.DefaultSamples + 1];
        _curr = new double[ResampledStroke.DefaultSamples + 1];
    }

    public AlignTuning Tuning => _tuning;

    public bool TryMatch(ResampledStroke query, bool immediate, out GestureMatch match)
    {
        ArgumentNullException.ThrowIfNull(query);
        if (query.Count == 0 || _templates.Count == 0)
        {
            match = new GestureMatch(false, false, null, null, double.PositiveInfinity, double.PositiveInfinity);
            return false;
        }

        GestureTemplate? best = null;
        double bestDistance = double.PositiveInfinity;
        double runnerUp = double.PositiveInfinity;
        foreach (GestureTemplate template in _templates)
        {
            double distance = Distance(query, template.Stroke, _tuning);
            if (distance < bestDistance)
            {
                runnerUp = bestDistance;
                bestDistance = distance;
                best = template;
            }
            else if (distance < runnerUp)
            {
                runnerUp = distance;
            }
        }

        double threshold = immediate ? _tuning.ImmediateThreshold : _tuning.Threshold;
        if (best is null || bestDistance > threshold)
        {
            match = new GestureMatch(false, false, null, null, bestDistance, runnerUp);
            return false;
        }
        double gap = runnerUp - bestDistance;
        double requiredGap = immediate
            ? Math.Max(_tuning.TieMarginRatio * bestDistance, _tuning.ImmediateTieFloor)
            : Math.Max(_tuning.TieMarginRatio * bestDistance, 1e-6);
        if (gap < requiredGap)
        {
            match = new GestureMatch(false, true, null, null, bestDistance, runnerUp);
            return false;
        }
        match = new GestureMatch(true, false, best, best.Action, bestDistance, runnerUp);
        return true;
    }

    public double Distance(ResampledStroke a, ResampledStroke b, AlignTuning? tuning = null)
        => DistanceCore(a, b, tuning ?? _tuning, double.PositiveInfinity);

    /// <summary>
    /// Exact distance when it is strictly below <paramref name="limitDistance"/>,
    /// otherwise <see cref="double.PositiveInfinity"/>.  Row minima of the DTW
    /// table are non-decreasing (every transition adds a non-negative cost), so
    /// once a whole row stays at or above the limit no completion can come in
    /// below it and the remaining cells are skipped.
    /// </summary>
    public double DistanceLimited(ResampledStroke a, ResampledStroke b, AlignTuning? tuning, double limitDistance)
    {
        if (double.IsNaN(limitDistance) || limitDistance < 0.0)
        {
            throw new ArgumentOutOfRangeException(nameof(limitDistance));
        }
        return DistanceCore(a, b, tuning ?? _tuning, limitDistance);
    }

    private double DistanceCore(ResampledStroke a, ResampledStroke b, AlignTuning t, double limitDistance)
    {
        int n = a.Count;
        if (b.Count != n || n == 0) return double.PositiveInfinity;
        double threshold = double.IsPositiveInfinity(limitDistance) ? double.PositiveInfinity : limitDistance * n / DirectionScale;
        int band = Math.Max(2, (int)Math.Ceiling(t.BandWidth * n));
        double penalty = t.StepPenalty;
        const double Inf = double.PositiveInfinity;

        for (int j = 0; j <= n; j++)
        {
            _prev[j] = Inf;
        }
        _prev[0] = 0.0;
        for (int i = 1; i <= n; i++)
        {
            for (int j = 0; j <= n; j++) _curr[j] = Inf;
            int lo = Math.Max(1, i - band);
            int hi = Math.Min(n, i + band);
            double rowMin = Inf;
            for (int j = lo; j <= hi; j++)
            {
                double cost = SampleCost(a, b, i - 1, j - 1);
                double bestPrev = _prev[j - 1];
                double vertical = _prev[j] + penalty;
                double horizontal = _curr[j - 1] + penalty;
                if (vertical < bestPrev) bestPrev = vertical;
                if (horizontal < bestPrev) bestPrev = horizontal;
                double cell = bestPrev + cost;
                _curr[j] = cell;
                if (cell < rowMin) rowMin = cell;
            }
            if (rowMin >= threshold) return Inf;
            (_prev, _curr) = (_curr, _prev);
        }
        double total = _prev[n];
        double distance = total / n * DirectionScale;
        return distance < limitDistance ? distance : Inf;
    }

    private static double SampleCost(ResampledStroke a, ResampledStroke b, int i, int j)
    {
        double dot = a.Cos[i] * b.Cos[j] + a.Sin[i] * b.Sin[j];
        double direction = 1.0 - Math.Clamp(dot, -1.0, 1.0);
        return direction + TurnWeight * TurnDistance(a.S[i], b.S[j]);
    }

    /// <summary>
    /// S 通道是累计转角（单位 π），物理上转满 2π 就回到同一朝向，所以两条笔画的
    /// S 之差要按「模 2」取圆距离：差 2（2π）等价于 0。180° 调头在真值里是 +π，
    /// 但逐点 Atan2 的符号会被手抖翻成 -π —— 不取模的话折返手势（→← 删除 / 上下来回）
    /// 整段 S 差 2π，距离直接顶满阈值。
    /// </summary>
    private static double TurnDistance(double sa, double sb)
    {
        double d = Math.Abs(sa - sb) % 2.0;
        if (d > 1.0) d = 2.0 - d;
        return Math.Min(d, 1.0);
    }
}
