using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using InputPlus.Core.Gestures.WG;

namespace InputPlus.Core.Gestures;

/// <summary>
/// 手势识别接入层：把 Keyboard enhance 的 <see cref="MouseGesture"/> 喂进
/// WGestures 2 的笔画引擎（<see cref="WgEngine"/>），替换原来那套
/// FlowMouse 方向串 + 形状距离的双层判定。
///
/// 为什么换：老的判定先看方向串拐了几个弯，再看形状；两笔"看着一样、拐弯数不同"
/// 的手势会互相打架（↑→ 和 ↗→ 在方向串空间只差 22.5°）。WGestures 的引擎把笔画
/// 压成 (累计弧长 s, 方向角 θ) 曲线，用带 ε 的 DP 量两条曲线的差异 —— 用户画快了、
/// 画大了、歪了一点都还是同一条手势，而"拐弯顺序不同"会实打实地拉大距离。
///
/// 模板有两个来源，但**只有一套判定**：有存档轨迹的用
/// <see cref="MouseGesture.Path"/>（录制/导入时存下的归一化轨迹），只有方向串的存量
/// 手势用 <see cref="GesturePattern.Sketch"/> 把方向串画成等长折线当模板。后者也进
/// 这同一套引擎、这同一个阈值 —— 不再有"形状比一遍、方向串再比一遍"的第二条通路。
///
/// 从方向串合成的折线照样比得动：引擎先把一笔按 18° 合并成折线再比
/// (累计弧长 s, 方向角 θ) 曲线，一条 "↑→" 合并后是 3 个点，用户手画同样两个弯的一笔
/// 合并后也是 3~5 个点，两侧落在同一个量纲上，点数比远在引擎 10 倍门限以内。
///
/// 缓存：模板构建（18° 合并压点 + 弧长/角度签名）不便宜，而一次识别要遍历几十条。
/// 用 <see cref="ConditionalWeakTable{TKey,TValue}"/> 挂在手势对象上：不占序列化字段
/// （<see cref="MouseGesture.Clone"/>/<see cref="MouseGesture.CopyFrom"/> 不用管它），
/// 编辑手势时指纹失配就自动重建。
/// </summary>
public static class GestureEngine
{
    /// <summary>模板点数上限（引擎硬约束：参数侧超过 128 点直接判"不可比"）。</summary>
    public const int MaxTemplatePoints = WgStroke.MaxPoints;

    /// <summary>
    /// 轨迹校正开关。默认开：模板和手绘在 <see cref="StrokeOf"/> 里过同一个
    /// <see cref="StrokeCanonicalizer"/>，画歪的竖线会被吸成和模板同一条竖线。
    /// 自检会临时关掉它，用"不校正"的距离做对照。
    /// </summary>
    internal static bool CanonicalizeEnabled = true;

    /// <summary>
    /// 模板指纹：轨迹点数 + 内容哈希 + 方向串 + 起手位置约束。
    /// 轨迹、方向串或起手边/角改了就要重建模板。
    /// （起手约束也算进来：它决定模板是"一步"还是"先到边再一笔"两步，
    /// 漏了它只改约束不重建，会拿旧的一步模板去比两步的路径。）
    /// </summary>
    private readonly record struct Signature(
        int PathCount,
        int PathHash,
        string Pattern,
        int StartEdge,
        int StartCorner);

    private sealed class Template
    {
        public Signature? Sig;
        public WgPath? Built;
    }

    private static readonly ConditionalWeakTable<MouseGesture, Template> Cache =
        new ConditionalWeakTable<MouseGesture, Template>();

    /// <summary>
    /// 存档轨迹的指纹（点数 + 内容哈希 + 方向串 + 起手位置约束）。
    /// </summary>
    private static Signature Fingerprint(MouseGesture g)
    {
        var path = g.Path;
        return new Signature(
            path?.Count ?? 0, HashOf(path),
            g.Pattern ?? "",
            g.StartEdge, g.StartCorner);
    }

    private static int HashOf(List<int>? values)
    {
        int h = 17;
        int n = values?.Count ?? 0;
        for (int i = 0; i < n; i++) h = unchecked(h * 31 + values![i]);
        return h;
    }

    /// <summary>
    /// 取（或建）一条手势的识别模板。null 表示这条手势没法参与形状比较
    /// （既没有轨迹、方向串也是空的或通配）。
    /// </summary>
    public static WgPath? TemplateFor(MouseGesture g) => EntryFor(g)?.Built;

    /// <summary>
    /// 手势的起手约束 → <see cref="WgCorner"/>（<see cref="WgCorner.None"/> = 不限）。
    ///
    /// 角优先于边：两个字段同时写了只认角（写入侧本来也不会两个都写）。
    /// </summary>
    internal static WgCorner StartZoneOf(MouseGesture? g)
    {
        if (g == null) return WgCorner.None;
        if (g.StartCorner != 0) return CornerOf(g.StartCorner);
        return g.StartEdge != 0 ? EdgeOf(g.StartEdge) : WgCorner.None;
    }

    /// <summary>
    /// 边角掩码（同 <see cref="Wg2EdgeTrack.Current"/> 的位掩码）→ <see cref="WgCorner"/>。
    /// 0 或认不出的一律 <see cref="WgCorner.None"/>。
    ///
    /// 用常量组合而不是写死 9/3/12/6：掩码值来自 <see cref="Wg2Triggers"/>，
    /// 那边一改这里就不该跟着错。
    /// </summary>
    internal static WgCorner ZoneOfMask(int mask)
    {
        const int top = Wg2Triggers.EdgeTop, right = Wg2Triggers.EdgeRight;
        const int bottom = Wg2Triggers.EdgeBottom, left = Wg2Triggers.EdgeLeft;

        if (mask == (top | left)) return WgCorner.LeftTop;
        if (mask == (top | right)) return WgCorner.RightTop;
        if (mask == (left | bottom)) return WgCorner.LeftBottom;
        if (mask == (right | bottom)) return WgCorner.RightBottom;
        if (mask == top) return WgCorner.TopEdge;
        if (mask == right) return WgCorner.RightEdge;
        if (mask == bottom) return WgCorner.BottomEdge;
        if (mask == left) return WgCorner.LeftEdge;
        return WgCorner.None;
    }

    /// <summary>手势数据里的角编号（1 左上…4 右下）→ <see cref="WgCorner"/>。</summary>
    private static WgCorner CornerOf(int corner) => corner switch
    {
        1 => WgCorner.LeftTop,
        2 => WgCorner.RightTop,
        3 => WgCorner.LeftBottom,
        4 => WgCorner.RightBottom,
        _ => WgCorner.None,
    };

    /// <summary>手势数据里的边编号（1 上 / 2 右 / 3 下 / 4 左）→ <see cref="WgCorner"/>。</summary>
    private static WgCorner EdgeOf(int edge) => edge switch
    {
        1 => WgCorner.TopEdge,
        2 => WgCorner.RightEdge,
        3 => WgCorner.BottomEdge,
        4 => WgCorner.LeftEdge,
        _ => WgCorner.None,
    };

    /// <summary>
    /// 一条手势的几何形状（归一化到 1000 空间的折线），优先级：
    /// ① 存档轨迹（<see cref="MouseGesture.Path"/>）；
    /// ② 方向串合成的等长折线（早期版本、导入时没带点阵的配置）。
    /// 两种形状口径一致 —— 都过了一遍 <see cref="GestureMath.Normalize"/>。
    /// </summary>
    public static List<GestureMath.Pt>? ShapeOf(MouseGesture? g)
    {
        if (g == null) return null;
        if (g.HasPath) return g.Points();
        var sketch = GesturePattern.Sketch(g.Pattern);
        return sketch.Count >= 2 ? sketch : null;
    }

    /// <summary>取（或建）一条手势的模板条目（含"是不是闭环"这类附带信息）。</summary>
    private static Template? EntryFor(MouseGesture g)
    {
        if (g == null) return null;

        var sig = Fingerprint(g);

        var tpl = Cache.GetValue(g, _ => new Template());
        if (tpl.Sig is { } old && old.Equals(sig)) return tpl;

        var shape = ShapeOf(g);
        WgStroke? stroke = shape == null ? null : StrokeOf(shape);

        WgPath? built = null;
        if (stroke != null && stroke.Count >= 2 && stroke.Count <= MaxTemplatePoints)
        {
            /* ★ v1.7.116：带起手约束的手势，模板是**两步**（先到边/角，再画这一笔）。
             *
             * 识别侧构造"用户画的路径"时也会在同样的条件下先加一个角步
             * （见 GestureService.PickStroke 的 startMask），两边同构才比得起来。
             * 不加这一步的话，带约束的手势会被当成普通单笔 —— 形状一撞就分不开。 */
            var zone = StartZoneOf(g);
            built = zone == WgCorner.None
                ? WgPath.FromStroke(stroke)
                : new WgPath().Add(new WgCornerStep(zone)).Add(new WgStrokeStep(stroke));
        }

        tpl.Sig = sig;
        tpl.Built = built;

        return tpl;
    }

    /// <summary>这条手势有没有可比的几何模板（存过轨迹，或者有方向串能合出折线）。</summary>
    public static bool CanMatch(MouseGesture? g) => g != null && TemplateFor(g) != null;

    /// <summary>
    /// 把一条鼠标轨迹变成引擎的笔画。
    ///
    /// 两件事，缺一不可：
    /// 1. 先把抖动吃掉（见 <see cref="Simplify"/>）。钩子每 2px 记一个点，
    ///    而手感抖动就在 1~2px 这个量级上 —— 不处理的话每一小段的方向都
    ///    翻来覆去，18° 合并几乎一个点都吃不掉，一条 400px 的手势能压出
    ///    两百多个折点，直接撞上引擎"参数侧 &gt; 128 点不可比"的硬门限，
    ///    于是一律判未识别。这是真实的手势"时灵时不灵"的根子。
    /// 2. 再走 18° 合并（<see cref="WgStroke.FromNormalized"/>）。
    /// </summary>
    public static WgStroke? DrawnStroke(IReadOnlyList<GestureMath.Pt> points)
    {
        if (points == null || points.Count < 3) return null;
        return StrokeOf(points, CollectStepPx);
    }

    /// <summary>
    /// 上游的采点门槛：**32 设备像素**（`A/D.cs:357`，`A_f8 = 1024`，判据
    /// <c>DistanceSquared &gt;= 1024</c>）。也就是说用户画 300px 的一条手势，
    /// 引擎只看到 10 个点。
    ///
    /// 我们是从钩子环按 **2px** 灌点的，比上游密 16 倍。不先按这个步长抽稀，
    /// ±3px 的白噪声在 2px 步长上就是 56° 的方向噪声 —— 18° 合并吃不掉，
    /// 一条直线会被打散成 9~20 个折点，然后撞上 `10 倍点数比` 那道闸（+∞）。
    /// v1.7.105 的 `Dejitter` 只是"按估出来的抖动幅度补一遍抽稀"，抖动一白就估不准；
    /// 这一版直接补上上游真正的机制：**按固定步长记点**。
    /// </summary>
    internal const double CollectStepPx = 32.0;

    /// <summary>
    /// 按固定步长抽稀（上游采点阶段的等效实现）：从上一个保留点算起，
    /// 走够 <paramref name="step"/> 像素才记一个新点。首尾两点一定保留 ——
    /// 收笔那一点丢了，短手势的终点就被截掉一截。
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

    /// <summary>
    /// 把一条形状（手绘轨迹或手势模板）加工成引擎要的那一笔：
    /// 轨迹校正 → 平滑 → 按尺度丢抖动 → 归一化 → 18° 合并。
    ///
    /// **两侧必须走同一条路**：模板也是人手画下来存着的，里面同样带着手抖。
    /// 只平滑手绘那一侧，就会变成"干净直线 vs 抖动的模板"，距离反而更大 ——
    /// 这个坑真的踩过：平滑上线后，直线手势全好了，而带手抖模板的
    /// 「最大化」从 3/3 掉到 0/3。校正是同一个道理，而且要求更硬：
    /// 模板和手绘必须过**同一个函数**（见 <see cref="StrokeCanonicalizer"/>）。
    /// </summary>
    private static WgStroke? StrokeOf(IReadOnlyList<GestureMath.Pt> shape, double collectStep = 0)
    {
        double extent = GestureMath.Extent(shape);
        if (extent < 1) return null;                              // 没动过的轨迹不是一笔

        /* ★ 先按上游的 32px 步长记点（v1.7.118）。只有手绘那一侧走这一步：
         * 模板本来就是"按同样步长录下来的"，再抽一次只会把折点抹掉。
         * 坐标也是两套 —— 手绘是设备像素，模板是 0~1000 的归一化空间，
         * 拿 32 去套模板等于按"整笔的 3%"抽稀，会改掉既有手势的形状。 */
        if (collectStep > 0) shape = Decimate(shape, collectStep);

        /* ★ 先按「抖动有多大」去一遍抖（v1.7.105）。
         *
         * 这是"手势画出来却对不上"的主因，而且是**对照上游才发现漏了前提**：
         *
         * WG2 采点门槛是 **32 像素**（`A/D.cs:357` `A_f8 = 1024`，
         * 判据 `DistanceSquared >= 1024`）。也就是说用户画 300px 的一条手势，
         * 引擎只看到 10 个点，±6px 的手抖在 32px 的步长上只造成约 10° 的方向噪声，
         * 18° 合并直接吃掉 —— 所以 WG2 里 `>128 点` / `10 倍点数比` 那两道上限
         * 根本碰不到。
         *
         * InputPlus 从钩子环里按 **2px** 灌点（比上游密 16 倍），却原样搬来了
         * 那两道上限和 18° 合并。实测（自检 TestGestureMargin）：
         *     ±0px 抖动 → 手绘 5 折点，距离 0.016，命中
         *     ±4px     → 手绘 23 折点，距离 0.093，超阈值
         *     ±6px     → 手绘 107 折点，10 倍点数比判「不可比」→ 偏差 1.000
         * 表现就是"手稳就中、手稍微一抖就完全不中"，中间没有过渡。
         *
         * 修法：进引擎之前，先按**估出来的抖动幅度**抽稀一遍。容差不是写死的像素，
         * 是从轨迹自己身上量的（三点垂直偏差的中位数）—— 干净的轨迹容差≈0，
         * 所以"同一个形状画大画小"这件事一点没被影响（自检钉着这一条）。 */
        shape = Dejitter(shape);

        /* 轨迹校正放在这里，是因为模板（EntryFor）和手绘（DrawnStroke）都从这条路走 ——
         * 一个入口，只校正一次，不会双重校正；缓存指纹仍按原始 Path 算，不受影响。
         * 守门不通过时 Canonicalize 原样返回，所以这一步对识别是"只赚不赔"。 */
        if (CanonicalizeEnabled) shape = StrokeCanonicalizer.Canonicalize(shape);

        /* 照抄 WG2：这里**不重采样、不平滑**。
         *
         * WG2 的识别输入就是「`A/D.cs` 那个 32 设备像素门槛采样出来的点」直接过
         * 18° 合并（A/P.cs 的 A(Vec2)），中间没有任何等距化或滑动平均。
         * InputPlus 以前多做了 Resample + Smooth 两件事，删掉是为了让"你画什么"
         * 和"模板是什么"严格同源 —— 平滑会把直角磨圆、重采样会把短手势的折点摊平，
         * 两边一起偏之后阈值就没法对着 WG2 校准了。
         *
         * 注意：上面那次 Dejitter 不是"平滑"，它是把**上游采点阶段本来就抹掉的
         * 抖动**补回来 —— 上游在采集时抹，我们在入引擎前抹，位置不同，等价。 */
        var norm = GestureMath.Normalize(shape);

        /* 容差跟整笔尺度走（归一化后最长边 1000）：4 个单位 ≈ 千分之四屏宽。 */
        double epsilon = Math.Max(0.75, GestureMath.Extent(norm) * 0.004);
        var stroke = Build(norm, epsilon);

        /* 兜底：WG2 在 A/P.cs:307 是"模板 >128 点直接不可比"，没有重压这一步。
         * 这里留着它只是不想让长手势一律判死（Dejitter 之后一般碰不到）；
         * 它只调 RDP 容差，不引入任何平滑。 */
        for (int guard = 0; stroke != null && stroke.Count > MaxTemplatePoints && guard < 8; guard++)
        {
            epsilon *= 1.7;
            stroke = Build(norm, epsilon);
        }

        return stroke == null || stroke.Count < 2 ? null : stroke;
    }

    /// <summary>
    /// 估一条轨迹的抖动幅度：相邻三点「中间点到底边连线」垂直距离的中位数。
    ///
    /// 用中位数不用最大值：一个真实的拐角会产生一个很大的偏差，最大值会被它带飞，
    /// 而抖动是**到处都是**的小偏差，中位数量的就是它。
    /// 三点共线（干净采样）时是 0，所以干净的轨迹不会被这一道动到。
    /// </summary>
    internal static double NoiseScale(IReadOnlyList<GestureMath.Pt> points)
    {
        int n = points?.Count ?? 0;
        if (n < 5) return 0;

        var devs = new List<double>(n);
        for (int i = 1; i < n - 1; i++)
        {
            double ax = points![i - 1].X, ay = points[i - 1].Y;
            double dx = points[i + 1].X - ax, dy = points[i + 1].Y - ay;
            double len2 = dx * dx + dy * dy;
            double px = points[i].X - ax, py = points[i].Y - ay;
            if (len2 <= 1e-12)
            {
                devs.Add(Math.Sqrt(px * px + py * py));
                continue;
            }
            double t = (px * dx + py * dy) / len2;
            if (t < 0) t = 0;
            else if (t > 1) t = 1;
            double ex = px - dx * t, ey = py - dy * t;
            devs.Add(Math.Sqrt(ex * ex + ey * ey));
        }

        if (devs.Count == 0) return 0;
        devs.Sort();
        return devs[devs.Count / 2];
    }

    /// <summary>
    /// 按自身抖动幅度抽稀（在**原始坐标**里做，容差是像素，因为抖动就是像素级的）。
    ///
    /// 容差 = 抖动幅度 × 3，并夹到 [2, 长边 × 6%]：
    ///   · 下限 2px：干净轨迹基本不动（守住"画大画小都一样"）；
    ///   · 上限 6%：再抖的轨迹也不许把真实形状磨掉。
    /// 顺带把「滤波器的尺度跟采样密度对齐」这件事写死在这里 —— 上游用 32px 采点
    /// 达到的效果，我们在这一步等效达成。
    /// </summary>
    private static List<GestureMath.Pt> Dejitter(IReadOnlyList<GestureMath.Pt> points)
    {
        int n = points?.Count ?? 0;
        if (n < 5) return points as List<GestureMath.Pt> ?? new List<GestureMath.Pt>(points ?? Array.Empty<GestureMath.Pt>());

        double noise = NoiseScale(points!);
        if (noise <= 0) return points as List<GestureMath.Pt> ?? new List<GestureMath.Pt>(points!);

        double extent = GestureMath.Extent(points!);
        double epsilon = Math.Clamp(noise * 3.0, 2.0, extent * 0.06);
        if (epsilon <= 0.01) return points as List<GestureMath.Pt> ?? new List<GestureMath.Pt>(points!);

        var thin = Simplify(points!, epsilon);
        return thin.Count >= 2 ? thin : new List<GestureMath.Pt>(points!);
    }

    private static WgStroke? Build(IReadOnlyList<GestureMath.Pt> points, double epsilon)
    {
        var thin = Simplify(points, epsilon);
        if (thin.Count < 2) return null;
        return WgStroke.FromNormalized(GestureMath.Normalize(thin));
    }

    /// <summary>
    /// 按"离直线多远"来丢点（Ramer–Douglas–Peucker）。
    /// 比按角度丢点稳：手抖是高频小幅垂直于笔迹方向的摆动，RDP 只看偏差，
    /// 而 18° 合并看的是方向，两者互补 —— 顺序上必须先 RDP 再合并。
    /// </summary>
    internal static List<GestureMath.Pt> Simplify(IReadOnlyList<GestureMath.Pt> points, double epsilon)
    {
        int n = points.Count;
        if (n < 3 || !(epsilon > 0)) return new List<GestureMath.Pt>(points);

        var keep = new bool[n];
        keep[0] = true;
        keep[n - 1] = true;

        var stack = new Stack<(int First, int Last)>();
        stack.Push((0, n - 1));
        while (stack.Count > 0)
        {
            var (first, last) = stack.Pop();
            if (last <= first + 1) continue;

            double ax = points[first].X, ay = points[first].Y;
            double bx = points[last].X, by = points[last].Y;
            double dx = bx - ax, dy = by - ay;
            double len2 = dx * dx + dy * dy;

            double worst = -1;
            int worstAt = -1;
            for (int i = first + 1; i < last; i++)
            {
                double px = points[i].X - ax, py = points[i].Y - ay;
                double deviation;
                if (len2 <= 1e-12)
                {
                    deviation = Math.Sqrt(px * px + py * py);
                }
                else
                {
                    double t = (px * dx + py * dy) / len2;
                    if (t < 0) t = 0;
                    else if (t > 1) t = 1;
                    double ex = px - dx * t, ey = py - dy * t;
                    deviation = Math.Sqrt(ex * ex + ey * ey);
                }

                if (deviation > worst)
                {
                    worst = deviation;
                    worstAt = i;
                }
            }

            if (worstAt < 0 || worst <= epsilon) continue;
            keep[worstAt] = true;
            stack.Push((first, worstAt));
            stack.Push((worstAt, last));
        }

        var result = new List<GestureMath.Pt>(n);
        for (int i = 0; i < n; i++)
            if (keep[i]) result.Add(points[i]);
        return result;
    }

    /// <summary>同 <see cref="DrawnStroke"/>，包成可比的路径（单段笔画）。</summary>
    public static WgPath? DrawnPath(IReadOnlyList<GestureMath.Pt> points)
    {
        var stroke = DrawnStroke(points);
        return stroke == null ? null : WgPath.FromStroke(stroke);
    }

    /// <summary>
    /// "这一笔是从某个边/角起手的" → **两步**路径（先把指针甩到那儿，再画这一笔）。
    ///
    /// 和 <see cref="EntryFor"/> 里带起手约束的模板一一对应：模板两步、用户两步，
    /// 步数相等才比得起来。传 <see cref="WgCorner.None"/> 就退回普通单步路径 ——
    /// 那种情况下带约束的模板是两步、这边一步，距离自然是 +∞（也就是"不在边上画就不算"）。
    /// </summary>
    public static WgPath? DrawnWithStart(WgCorner zone, IReadOnlyList<GestureMath.Pt> points)
    {
        if (zone == WgCorner.None) return DrawnPath(points);
        var stroke = DrawnStroke(points);
        return stroke == null
            ? null
            : new WgPath().Add(new WgCornerStep(zone)).Add(new WgStrokeStep(stroke));
    }

    /// <summary>
    /// 一条手势对一条轨迹的原始形状距离；+∞ = 不可比（点数差太远、压成 1 点等）。
    ///
    /// <paramref name="startZone"/> 是这一笔的起手边/角（<see cref="WgCorner.None"/> = 不在任何边上）。
    /// 带起手约束的手势只跟"两步路径"比，所以不在边上起手时它整条都是 +∞。
    /// </summary>
    public static double Distance(
        MouseGesture g, IReadOnlyList<GestureMath.Pt> points, WgCorner startZone = WgCorner.None)
    {
        var tpl = TemplateFor(g);
        if (tpl == null) return double.PositiveInfinity;

        var drawn = g is { HasStartConstraint: true }
            ? DrawnWithStart(startZone, points)
            : DrawnPath(points);
        if (drawn == null) return double.PositiveInfinity;

        /* 方向要照抄引擎：模板是 receiver、手绘是参数 ——
         * 128 点上限卡在参数侧（见 WgStroke.DistanceTo）。 */
        return tpl.DistanceTo(drawn);
    }

    /// <summary>
    /// 识别阈值：立即执行用更严的一档（<see cref="GestureOptions.WgImmediateThreshold"/>）。
    /// 设置文件被手改坏了也别把识别彻底关死：退回引擎默认值。
    /// </summary>
    public static double ThresholdOf(GestureOptions? opts, bool immediate)
    {
        double threshold = opts == null
            ? WgEngine.DefaultThreshold
            : immediate ? opts.WgImmediateThreshold : opts.WgThreshold;
        if (!(threshold > 0.0001) || threshold > WgEngine.MaxDistance)
            threshold = WgEngine.DefaultThreshold;
        return threshold;
    }

    /// <summary>
    /// 在一桶候选里挑最像的一条。分数按阈值归一化（1.0 = 刚好卡在阈上，0 = 一模一样），
    /// 界面上那句"偏差 0.0xx"读的就是它。方向串打分（0.30 编辑距离）已在 v5.13 删掉，
    /// 这里没有第二个刻度需要对齐。
    /// </summary>
    /// <param name="immediate">
    /// true = 画到一半就执行：阈值再收紧一档、对"两条都像"零容忍（猜错就是误触发）。
    /// </param>
    /// <param name="startZone">
    /// 这一笔的起手边/角。带起手约束的手势（<see cref="MouseGesture.HasStartConstraint"/>）
    /// 只跟"两步路径"比；不在任何边角上起手时它们一律不可比。
    /// </param>
    public static (MouseGesture? Hit, double Score) Match(
        IReadOnlyList<MouseGesture> bucket,
        IReadOnlyList<GestureMath.Pt> points,
        GestureOptions opts,
        bool immediate = false,
        WgCorner startZone = WgCorner.None)
    {
        if (bucket == null || bucket.Count == 0) return (null, 1);

        double threshold = ThresholdOf(opts, immediate);
        double tie = opts.WgTieMargin > 0 ? opts.WgTieMargin : 0.01;
        if (immediate) tie = Math.Max(tie, 0.02);

        /* 两条"用户画的路径"：普通单步、以及"从边角起手"的两步。
         * 每条手势按自己的约束去挑对应的那一条 —— 步数不等就是 +∞，
         * 引擎没有"部分匹配"这回事。没从边角起手时两步那条根本不构造。 */
        var plain = DrawnPath(points);
        var started = startZone == WgCorner.None ? null : DrawnWithStart(startZone, points);
        if (plain == null && started == null) return (null, 1);


        MouseGesture? best = null;
        double bestDistance = double.MaxValue;
        double secondDistance = double.MaxValue;

        foreach (var g in bucket)
        {
            if (g == null || g.IsWildcard) continue;    // 通配由调用方单独兜底
            var entry = EntryFor(g);
            var tpl = entry?.Built;
            if (tpl == null) continue;

            var drawn = g.HasStartConstraint ? started : plain;
            if (drawn == null) continue;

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

        /* 歧义：两条候选的差距在容差内，说明这一笔本来就悬在中间 —— 不猜。
         * 但距离小到容差以内（几乎一模一样）时不必再看次佳，那就是它。 */
        if (bestDistance > tie && secondDistance - bestDistance <= tie)
            return (null, score);

        return (best, score);
    }

    /// <summary>
    /// 未命中时说清「差多少、差在哪」—— 只给日志用，不参与判定。
    ///
    /// 为什么需要：<see cref="Match"/> 把所有失败都折成 <c>(null, 1)</c>，
    /// 日志里就只有一句「手势未命中（偏差 1.000）」。这一句读不出任何信息 ——
    /// 是"形状差了 0.06"，还是"折点数差 40 倍根本没比"，处置办法完全不同。
    /// 用户报"画出来没对上"时，靠这一行就能直接分开两类原因。
    ///
    /// 代价：只在未命中那一笔上多跑一遍候选（命中路径完全不经过它）。
    ///
    /// ★ F3（2026-12-10）：手绘路径只构造**一次**（以前在 foreach 里，每条候选都要
    /// 重跑一遍 Decimate + Dejitter + RDP + 归一化），并支持**两步**模板 ——
    /// 带起手约束的手势（角落/贴边）第一步是 <see cref="WgCornerStep"/>，
    /// 以前这里一律拿单步笔画去比，于是它们在日志里永远显示
    /// "没有一条可比：…… 模板不是单笔"，而排查正是靠这一行。
    /// 路径仍然与 <see cref="Match"/> 一致（`plain` / `started` 两条），**只影响措辞**，
    /// 不参与任何命中判定。
    /// </summary>
    /// <param name="startZone">
    /// 这一笔的起手边/角，与 <see cref="Match"/> 同一个入参（调用方用
    /// <see cref="ZoneOfMask"/> 从起手掩码解出来）。默认 <see cref="WgCorner.None"/> =
    /// 不在任何边角上起手 —— 那时带约束的手势一步都对不上，说明会明说这一点。
    /// </param>
    public static string Explain(
        IReadOnlyList<MouseGesture> bucket, IReadOnlyList<GestureMath.Pt> points, GestureOptions opts,
        WgCorner startZone = WgCorner.None)
    {
        if (bucket == null || bucket.Count == 0) return "没有候选手势";
        double threshold = ThresholdOf(opts, false);

        MouseGesture? nearest = null;
        double nearestDistance = double.MaxValue;
        string nearestReject = "";
        int comparable = 0;

        /* 两条"用户画的路径"，与 Match 逐字一致的构造方式（见那里的注释）。
         * 循环外只做一次：这条路径在未命中时才走，但以前是 N 倍预处理。 */
        var plain = DrawnPath(points);
        var started = startZone == WgCorner.None ? null : DrawnWithStart(startZone, points);

        foreach (var g in bucket)
        {
            if (g == null || g.IsWildcard) continue;
            var tpl = EntryFor(g)?.Built;
            if (tpl == null)
            {
                if (nearest == null) nearestReject = "模板为空（这条手势没有可比形状）";
                nearest ??= g;
                continue;
            }

            /* 每条候选按自己的约束挑对应的那条：两步模板只能跟两步路径比，
             * 步数不等就是 +∞（引擎没有"部分匹配"）。 */
            var drawn = g.HasStartConstraint ? started : plain;
            if (drawn == null)
            {
                nearestReject = g.HasStartConstraint
                    ? (startZone == WgCorner.None
                        ? "这一笔不是从边角起手，而这条手势要求从边角起手"
                        : "手绘折点不足 2 个（画得太短）")
                    : "手绘折点不足 2 个（画得太短）";
                nearest ??= g;
                continue;
            }

            double d = tpl.DistanceTo(drawn);
            if (double.IsNaN(d) || double.IsPositiveInfinity(d))
            {
                if (nearest == null || nearestDistance == double.MaxValue)
                {
                    nearest = g;
                    string why = RejectWhy(tpl, drawn);
                    nearestReject = why.Length > 0 ? why : "距离为无穷";
                }
                continue;
            }

            comparable++;
            if (d < nearestDistance)
            {
                nearest = g;
                nearestDistance = d;
                nearestReject = "";
            }
        }

        double score = nearestDistance >= threshold || double.IsPositiveInfinity(nearestDistance)
            ? 1
            : nearestDistance / threshold;
        if (nearest == null) return "没有候选手势";
        if (comparable == 0)
            return $"没有一条可比：{nearest.Title("")} —— {nearestReject}";
        if (score >= 1)
            return $"最接近的是 {nearest.Title("")}，距离 {nearestDistance:0.000}（阈值 {threshold:0.000}，超了 {nearestDistance - threshold:0.000}）";
        return $"最接近的是 {nearest.Title("")}，距离 {nearestDistance:0.000}（被歧义判掉）";
    }

    /// <summary>
    /// "这两个路径为什么不可比" —— 只给日志用（<see cref="Explain"/> 内部）。
    ///
    /// 单笔对单笔时逐字复用 <see cref="WgStrokeStep.RejectReason"/>：日志里的措辞
    /// 与改造前保持一致，用户拿旧日志对照时不会多出一种说法。新增的只有
    /// "步数不等"与"起手边角不一致"两类（两步模板以前根本比不到这一步）。
    /// </summary>
    private static string RejectWhy(WgPath tpl, WgPath drawn)
    {
        if (tpl.Steps.Count != drawn.Steps.Count)
            return $"步数不等（模板 {tpl.Steps.Count} 步，手绘 {drawn.Steps.Count} 步）";

        for (int i = 0; i < tpl.Steps.Count; i++)
        {
            if (tpl.Steps[i] is WgStrokeStep a && drawn.Steps[i] is WgStrokeStep b)
            {
                string why = a.Stroke.RejectReason(b.Stroke);
                if (why.Length > 0) return why;
                continue;   // 这一对笔画本身可比：不可比只可能出在别的步上
            }
            /* 非笔画步（角落/边步骤）：距离只有 0 与 +∞ 两种，+∞ 就是"起手的位置不对"。 */
            if (double.IsPositiveInfinity(tpl.Steps[i].DistanceTo(drawn.Steps[i])))
                return $"起手的边角不一致（第 {i + 1} 步对不上）";
        }
        return "";
    }

}
