using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using InputPlus.Core.Gestures;
using InputPlus.Gestures;

namespace InputPlus.UI;

/// <summary>
/// 手势识别的宿主适配层：把 <see cref="MouseGesture"/> 的模板与手绘轨迹准备成
/// <see cref="ResampledStroke"/>，交给 <see cref="InputPlus.Gestures"/> 的
/// <see cref="DtwMatcher"/> 打分。
///
/// 保留的宿主语义：
    ///   · 阈值读 <see cref="GestureOptions.AcceptThreshold"/> / <see cref="GestureOptions.EarlyAcceptThreshold"/>；
    ///   · 歧义容差读 <see cref="GestureOptions.AmbiguityMargin"/>（绝对值：两条距离差在容差内不猜）；
///   · 带起手约束的手势（<see cref="MouseGesture.HasStartConstraint"/>）只在这一笔
///     真的从它要求的边/角起手时才参与比较（旧实现用"两步路径"表达同一件事）。
/// </summary>
internal static class GestureEngineAdapter
{
    /// <summary>模板/手绘的采样步长门限（<see cref="StrokePreprocessor.DefaultSampleStep"/>）。</summary>
    public const int MaxTemplatePoints = StrokePreprocessor.MaxTemplatePoints;

    /// <summary>距离上限（超过它一律按"不可比"看）。</summary>
    public const double MaxDistance = 0.2;

    /// <summary>轨迹校正开关（默认开；自检可临时关掉做对照）。</summary>
    internal static bool CanonicalizeEnabled = true;

    /// <summary>模板指纹：轨迹点数 + 内容哈希 + 方向串 + 起手约束。</summary>
    private readonly record struct Signature(int PathCount, int PathHash, string Pattern, int StartEdge, int StartCorner);

    private sealed class TemplateEntry
    {
        public Signature? Sig;
        public GestureShape? Shape;
    }

    private static readonly ConditionalWeakTable<MouseGesture, TemplateEntry> Cache = new();

    private static Signature Fingerprint(MouseGesture g)
    {
        var path = g.Path;
        return new Signature(path?.Count ?? 0, HashOf(path), g.Pattern ?? "", g.StartEdge, g.StartCorner);
    }

    private static int HashOf(List<int>? values)
    {
        int h = 17;
        int n = values?.Count ?? 0;
        for (int i = 0; i < n; i++) h = unchecked(h * 31 + values![i]);
        return h;
    }

    /// <summary>取（或建）一条手势的识别模板；null = 没有可比几何。</summary>
    public static GestureShape? TemplateFor(MouseGesture g) => EntryFor(g)?.Shape;

    private static TemplateEntry? EntryFor(MouseGesture? g)
    {
        if (g == null) return null;

        Signature sig = Fingerprint(g);
        TemplateEntry entry = Cache.GetValue(g, _ => new TemplateEntry());
        if (entry.Sig is { } old && old.Equals(sig)) return entry;

        entry.Shape = BuildShape(ShapeOf(g));
        entry.Sig = sig;
        return entry;
    }

    /// <summary>一条手势的几何形状（归一化折线）：存档轨迹优先，其次方向串合成。</summary>
    public static List<GestureMath.Pt>? ShapeOf(MouseGesture? g)
    {
        if (g == null) return null;
        if (g.HasPath) return g.Points();
        var sketch = GesturePattern.Sketch(g.Pattern);
        return sketch.Count >= 2 ? sketch : null;
    }

    /// <summary>起手约束（角优先于边）。</summary>
    internal static GestureAnchor StartZoneOf(MouseGesture? g)
    {
        if (g == null) return GestureAnchor.None;
        if (g.StartCorner != 0) return CornerOf(g.StartCorner);
        return g.StartEdge != 0 ? EdgeOf(g.StartEdge) : GestureAnchor.None;
    }

    internal static GestureAnchor ZoneOfMask(int mask)
    {
        const int top = TriggerKeys.EdgeTop, right = TriggerKeys.EdgeRight;
        const int bottom = TriggerKeys.EdgeBottom, left = TriggerKeys.EdgeLeft;

        if (mask == (top | left)) return GestureAnchor.LeftTop;
        if (mask == (top | right)) return GestureAnchor.RightTop;
        if (mask == (left | bottom)) return GestureAnchor.LeftBottom;
        if (mask == (right | bottom)) return GestureAnchor.RightBottom;
        if (mask == top) return GestureAnchor.TopEdge;
        if (mask == right) return GestureAnchor.RightEdge;
        if (mask == bottom) return GestureAnchor.BottomEdge;
        if (mask == left) return GestureAnchor.LeftEdge;
        return GestureAnchor.None;
    }

    private static GestureAnchor CornerOf(int corner) => corner switch
    {
        1 => GestureAnchor.LeftTop,
        2 => GestureAnchor.RightTop,
        3 => GestureAnchor.LeftBottom,
        4 => GestureAnchor.RightBottom,
        _ => GestureAnchor.None,
    };

    private static GestureAnchor EdgeOf(int edge) => edge switch
    {
        1 => GestureAnchor.TopEdge,
        2 => GestureAnchor.RightEdge,
        3 => GestureAnchor.BottomEdge,
        4 => GestureAnchor.LeftEdge,
        _ => GestureAnchor.None,
    };

    /// <summary>这条手势在这一笔的起手位置上是否可比。</summary>
    private static bool StartMet(MouseGesture g, GestureAnchor startZone)
    {
        if (!g.HasStartConstraint) return true;
        GestureAnchor want = StartZoneOf(g);
        return want != GestureAnchor.None && want == startZone;
    }

    /// <summary>这条手势有没有可比的几何模板。</summary>
    public static bool CanMatch(MouseGesture? g) => g != null && TemplateFor(g) != null;

    /// <summary>把一条折线加工成引擎的笔画（校正 → 抽稀/去抖/合并 → 归一化 → 重采样）。</summary>
    private static GestureShape? BuildShape(IReadOnlyList<GestureMath.Pt>? shape)
    {
        // 2 点也是一笔：单段直线手势（↓）的合成轨迹只有「起点 + 终点」。
        if (shape == null || shape.Count < 2) return null;

        IReadOnlyList<GestureMath.Pt> work = shape;
        if (CanonicalizeEnabled) work = StrokeCanonicalizer.Canonicalize(work);

        var raw = new Vec2[work.Count];
        for (int i = 0; i < work.Count; i++) raw[i] = new Vec2(work[i].X, work[i].Y);
        if (Bounds.Of(raw).Extent < 1.0) return null;          // 没动过的轨迹不是一笔

        ResampledStroke stroke = StrokePreprocessor.Prepare(raw, ResampledStroke.DefaultSamples);
        return new GestureShape(stroke, work.Count);
    }

    /// <summary>手绘轨迹 → 可比形状（<c>null</c> = 点太少或没动过）。</summary>
    public static GestureShape? DrawnShape(IReadOnlyList<GestureMath.Pt>? points)
    {
        if (points == null || points.Count < 3) return null;
        return BuildShape(points);
    }

    /// <summary>一条手势对一条轨迹的形状距离；+∞ = 不可比。</summary>
    public static double Distance(
        MouseGesture g, IReadOnlyList<GestureMath.Pt> points, GestureAnchor startZone = GestureAnchor.None)
    {
        GestureShape? tpl = TemplateFor(g);
        if (tpl == null) return double.PositiveInfinity;
        if (!StartMet(g, startZone)) return double.PositiveInfinity;

        GestureShape? drawn = DrawnShape(points);
        if (drawn == null) return double.PositiveInfinity;
        return tpl.DistanceTo(drawn);
    }

    /// <summary>
    /// 一条手势对一个**已经建好**的手绘形状的距离。
    ///
    /// 手绘形状的构造（校正 → 抽稀 → 归一化 → 重采样）是整条管线里最贵的一步；
    /// 同一笔对多条候选打分时只需要建一次，之后每条候选只做一次模板缓存查找 + DTW。
    /// 以前 <c>MatchWithScope</c> 对着候选循环调 <see cref="Distance"/>，每条候选
    /// 都把整条手绘轨迹重新走一遍 —— 候选 50 条、轨迹 800 点就是 50 次整管线，
    /// 松手结算被拖长到几百毫秒。这里把"建形状"和"比形状"拆开。
    /// </summary>
    internal static double DistanceToDrawn(
        MouseGesture g, GestureShape? drawn, GestureAnchor startZone = GestureAnchor.None)
    {
        if (drawn == null) return double.PositiveInfinity;
        GestureShape? tpl = TemplateFor(g);
        if (tpl == null) return double.PositiveInfinity;
        if (!StartMet(g, startZone)) return double.PositiveInfinity;
        return tpl.DistanceTo(drawn);
    }

    /// <summary>
    /// 识别阈值：立即执行更严一档（<see cref="GestureOptions.EarlyAcceptThreshold"/>）。
    /// 配置坏值退回引擎默认（<see cref="AlignTuning.Threshold"/>）。
    /// </summary>
    public static double ThresholdOf(GestureOptions? opts, bool immediate)
    {
        double threshold = opts == null
            ? AlignTuning.Default.Threshold
            : immediate ? opts.EarlyAcceptThreshold : opts.AcceptThreshold;
        if (!(threshold > 0.0001) || threshold > MaxDistance)
            threshold = AlignTuning.Default.Threshold;
        return threshold;
    }

    /// <summary>在候选桶里挑最像的一条（阈值 + 歧义双判据）。</summary>
    public static (MouseGesture? Hit, double Score) Match(
        IReadOnlyList<MouseGesture> bucket,
        IReadOnlyList<GestureMath.Pt> points,
        GestureOptions opts,
        bool immediate = false,
        GestureAnchor startZone = GestureAnchor.None)
        => MatchDrawn(bucket, DrawnShape(points), opts, immediate, startZone);

    /// <summary>
    /// 与 <see cref="Match"/> 同一套判据，入参是**已经建好**的手绘形状
    /// （分层匹配一次建形状、多个桶共用，不必每桶重走整条管线）。
    /// </summary>
    internal static (MouseGesture? Hit, double Score) MatchDrawn(
        IReadOnlyList<MouseGesture> bucket,
        GestureShape? drawn,
        GestureOptions opts,
        bool immediate = false,
        GestureAnchor startZone = GestureAnchor.None)
    {
        if (bucket == null || bucket.Count == 0) return (null, 1);

        double threshold = ThresholdOf(opts, immediate);
        double tie = opts.AmbiguityMargin > 0 ? opts.AmbiguityMargin : 0.01;
        if (immediate) tie = Math.Max(tie, 0.02);

        if (drawn == null) return (null, 1);

        MouseGesture? best = null;
        double bestDistance = double.MaxValue;
        double secondDistance = double.MaxValue;

        foreach (var g in bucket)
        {
            if (g == null || g.IsWildcard) continue;
            GestureShape? tpl = TemplateFor(g);
            if (tpl == null) continue;
            if (!StartMet(g, startZone)) continue;

            double d = tpl.DistanceTo(drawn);
            if (double.IsNaN(d) || double.IsPositiveInfinity(d)) continue;

            if (d < bestDistance)
            {
                secondDistance = bestDistance;
                bestDistance = d;
                best = g;
            }
            else if (d < secondDistance)
            {
                secondDistance = d;
            }
        }

        if (best == null) return (null, 1);

        double score = bestDistance >= threshold ? 1 : bestDistance / threshold;
        if (bestDistance > threshold) return (null, 1);

        if (bestDistance > tie && secondDistance - bestDistance <= tie)
            return (null, score);

        return (best, score);
    }

    /// <summary>未命中时说清「差多少」——只给日志用，不参与判定。</summary>
    public static string Explain(
        IReadOnlyList<MouseGesture> bucket, IReadOnlyList<GestureMath.Pt> points, GestureOptions opts,
        GestureShape? prebuilt = null)
    {
        if (bucket == null || bucket.Count == 0) return "没有候选手势";
        double threshold = ThresholdOf(opts, false);

        GestureShape? drawn = prebuilt ?? DrawnShape(points);
        if (drawn == null) return "手绘点不足 3 个（画得太短）";

        MouseGesture? nearest = null;
        double nearestDistance = double.MaxValue;
        int comparable = 0;

        foreach (var g in bucket)
        {
            if (g == null || g.IsWildcard) continue;
            if (g.HasStartConstraint) continue;          // 没有起手信息：不可比
            GestureShape? tpl = TemplateFor(g);
            if (tpl == null) continue;

            double d = tpl.DistanceTo(drawn);
            if (double.IsNaN(d) || double.IsPositiveInfinity(d)) continue;
            comparable++;
            if (d < nearestDistance)
            {
                nearest = g;
                nearestDistance = d;
            }
        }

        if (comparable == 0 || nearest == null) return "没有一条可比：模板为空或形状不可比";
        if (nearestDistance >= threshold)
            return $"最接近的是 {nearest.Title("")}，距离 {nearestDistance:0.000}（阈值 {threshold:0.000}，超了 {nearestDistance - threshold:0.000}）";
        return $"最接近的是 {nearest.Title("")}，距离 {nearestDistance:0.000}（被歧义判掉）";
    }

    /// <summary>采点步长（设备像素）：与旧引擎的 <c>CollectStepPx</c> 口径一致，只用于诊断/自检。</summary>
    internal const double CollectStepPx = 32.0;

    /// <summary>
    /// 按固定步长抽稀（旧版实现采点阶段的等效实现）：从上一个保留点算起，
    /// 走够 <paramref name="step"/> 像素才记一个新点。首尾两点一定保留。
    /// 纯函数，自检直接喂值。
    /// </summary>
    internal static List<GestureMath.Pt> Decimate(IReadOnlyList<GestureMath.Pt> points, double step)
    {
        int n = points?.Count ?? 0;
        var all = new List<GestureMath.Pt>(n);
        if (n == 0) return all;
        if (n < 3 || !(step > 0))
        {
            for (int i = 0; i < n; i++) all.Add(points![i]);
            return all;
        }

        double step2 = step * step;
        all.Add(points![0]);
        for (int i = 1; i < n - 1; i++)
        {
            var p = points[i];
            var last = all[all.Count - 1];
            double dx = p.X - last.X, dy = p.Y - last.Y;
            if (dx * dx + dy * dy >= step2) all.Add(p);
        }

        var end = points[n - 1];
        var prev = all[all.Count - 1];
        double ex = end.X - prev.X, ey = end.Y - prev.Y;
        if (ex * ex + ey * ey > 1e-12) all.Add(end);
        return all;
    }

    /// <summary>Ramer–Douglas–Peucker 抽稀（宿主形状校正用，委托 <see cref="StrokePreprocessor.Simplify"/>）。</summary>
    public static List<GestureMath.Pt> Simplify(IReadOnlyList<GestureMath.Pt> points, double epsilon)
    {
        int n = points?.Count ?? 0;
        if (n < 3 || !(epsilon > 0)) return points == null ? new List<GestureMath.Pt>() : new List<GestureMath.Pt>(points);

        var vec = new Vec2[n];
        for (int i = 0; i < n; i++) vec[i] = new Vec2(points![i].X, points[i].Y);
        IReadOnlyList<Vec2> thin = StrokePreprocessor.Simplify(vec, epsilon);
        var result = new List<GestureMath.Pt>(thin.Count);
        for (int i = 0; i < thin.Count; i++) result.Add(new GestureMath.Pt(thin[i].X, thin[i].Y));
        return result;
    }
}

/// <summary>
/// 边/角悬停状态机：把指针位置喂给 <see cref="CornerEdgeTracker"/>，
/// 对外仍沿用宿主熟悉的「边角位掩码」口径（上 1 / 右 2 / 下 4 / 左 8，角 = 两位）。
/// </summary>
internal sealed class EdgeZone
{
    public const double EnterPx = 6.0;
    public const double LeaveCornerPx = 20.0;

    private CornerEdgeTracker? _tracker;
    private (double Left, double Top, double Right, double Bottom) _rect;
    private long _clockUs;

    /// <summary>当前所在的边/角掩码（0 = 都不在）。</summary>
    public int Current { get; private set; }

    /// <summary>最近一次采样到最近一条边的距离（像素）。</summary>
    public double LastDistance { get; private set; }

    /// <summary>用指针位置更新状态；返回 true = 状态变了。</summary>
    public bool Update(double left, double top, double right, double bottom, double x, double y)
    {
        var rect = (left, top, right, bottom);
        if (_tracker == null || !_rect.Equals(rect))
        {
            _tracker = new CornerEdgeTracker(new Bounds(left, top, right, bottom), ZoneContract.Default);
            _rect = rect;
            _clockUs = 0;
            Current = 0;
        }

        _clockUs += 1000;   // 每拍至少 1ms，保证时间戳单调
        ZoneReading reading = _tracker.Move(new Vec2(x, y), _clockUs);
        int mask = MaskOf(reading);
        bool changed = mask != Current;
        Current = mask;
        LastDistance = NearestEdge(left, top, right, bottom, x, y);
        return changed;
    }

    public void Reset()
    {
        _tracker = null;
        Current = 0;
        LastDistance = 0;
        _clockUs = 0;
    }

    private static double NearestEdge(double left, double top, double right, double bottom, double x, double y)
        => Math.Min(
            Math.Min(Math.Abs(y - top), Math.Abs(bottom - y)),
            Math.Min(Math.Abs(right - x), Math.Abs(x - left)));

    private static int MaskOf(ZoneReading reading)
    {
        if (reading.State == ZoneState.InCorner) return TriggerCatalog.PositionMask(reading.Corner);
        if (reading.State == ZoneState.InEdge) return TriggerCatalog.PositionMask(reading.Edge);
        return 0;
    }

    /// <summary>一个点落在哪个边/角上（无状态，纯函数）：主方向 6px 内算到；垂直方向也 6px 内是角。</summary>
    public static int ZoneOf(double left, double top, double right, double bottom, double x, double y)
    {
        double dTop = Math.Abs(y - top);
        double dBottom = Math.Abs(bottom - y);
        double dRight = Math.Abs(right - x);
        double dLeft = Math.Abs(x - left);

        if (dTop <= EnterPx) return Enter(dLeft, dRight, TriggerKeys.EdgeLeft, TriggerKeys.EdgeRight, TriggerKeys.EdgeTop);
        if (dBottom <= EnterPx) return Enter(dLeft, dRight, TriggerKeys.EdgeLeft, TriggerKeys.EdgeRight, TriggerKeys.EdgeBottom);
        if (dRight <= EnterPx) return Enter(dTop, dBottom, TriggerKeys.EdgeTop, TriggerKeys.EdgeBottom, TriggerKeys.EdgeRight);
        if (dLeft <= EnterPx) return Enter(dTop, dBottom, TriggerKeys.EdgeTop, TriggerKeys.EdgeBottom, TriggerKeys.EdgeLeft);
        return 0;
    }

    private static int Enter(double sideA, double sideB, int edgeA, int edgeB, int main)
    {
        if (sideA <= EnterPx) return main | edgeA;
        if (sideB <= EnterPx) return main | edgeB;
        return main;
    }

    public static bool IsCorner(int mask) => MaskCorner(mask) != 0;

    public static bool IsEdge(int mask) => mask is TriggerKeys.EdgeTop or TriggerKeys.EdgeRight
        or TriggerKeys.EdgeBottom or TriggerKeys.EdgeLeft;

    /// <summary>角掩码 → 角编号（1 左上 / 2 右上 / 3 左下 / 4 右下 / 0 不是角）。</summary>
    public static int MaskCorner(int mask) => mask switch
    {
        9 => 1,
        3 => 2,
        12 => 3,
        6 => 4,
        _ => 0,
    };

    /// <summary>边掩码 → 边编号（1 上 / 2 右 / 3 下 / 4 左 / 0 不是边）。</summary>
    public static int MaskEdge(int mask) => mask switch
    {
        TriggerKeys.EdgeTop => 1,
        TriggerKeys.EdgeRight => 2,
        TriggerKeys.EdgeBottom => 3,
        TriggerKeys.EdgeLeft => 4,
        _ => 0,
    };

    /// <summary>边编号（1 上 / 2 右 / 3 下 / 4 左）→ 掩码位（不要求纯边）。</summary>
    public static int MaskOfEdge(int edge) => edge switch
    {
        1 => TriggerKeys.EdgeTop,
        2 => TriggerKeys.EdgeRight,
        3 => TriggerKeys.EdgeBottom,
        4 => TriggerKeys.EdgeLeft,
        _ => 0,
    };
}
