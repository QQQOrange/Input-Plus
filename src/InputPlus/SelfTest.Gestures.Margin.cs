using System;
using System.Collections.Generic;
using System.Linq;
using InputPlus.Core.Gestures;
using InputPlus.UI;

namespace InputPlus;

/// <summary>
/// 自检：识别的「余量」——同一条手势重画一次，距离还剩多少。
///
/// 用户的现场是"有时候划出来，但没跟已有的手势对应上"。阈值 0.05 是 旧版手势引擎的常量，
/// 本身没问题；关键在"同一笔重画一次"的距离离阈值有多远：
///   · 画大画小、两段长短比例、起笔过冲都不能改判定（形状判定与尺度无关）；
///   · 画快画慢（采样稀/密、直角被抹成圆角）也不能改判定 ——
///     这一条是现场最可能的差别，必须钉住。
/// </summary>
public static partial class SelfTest
{
    /// <summary>
    /// 造一条「先竖再横」的轨迹。
    /// <paramref name="step"/> 是采样间距（"这次画得多快"），
    /// <paramref name="cornerRadius"/> 是拐角的圆滑半径（快画时手拐不出直角）。
    /// </summary>
    private static List<GestureMath.Pt> ArrowUpRight(
        double x, double y, double vLen, double hLen,
        double skewDeg = 0, double step = 2, double cornerRadius = 0)
    {
        var pts = new List<GestureMath.Pt>();
        double rad = skewDeg * Math.PI / 180.0;
        double dx = Math.Sin(rad), dy = -Math.Cos(rad);

        double r = Math.Max(0, Math.Min(cornerRadius, Math.Min(vLen, hLen) * 0.4));
        double vStraight = vLen - r, hStraight = hLen - r;

        int steps = Math.Max(4, (int)Math.Round(vStraight / step));
        for (int i = 0; i <= steps; i++)
        {
            double t = (double)i / steps;
            pts.Add(new GestureMath.Pt(x + dx * vStraight * t, y + dy * vStraight * t));
        }

        double cx = x + dx * vStraight, cy = y + dy * vStraight;

        // 圆弧过渡：从"竖"转到"横"
        if (r > 0)
        {
            int arc = Math.Max(3, (int)Math.Round(Math.PI / 2 * r / Math.Max(1.0, step)));
            double a0 = Math.Atan2(dy, dx);
            for (int i = 1; i <= arc; i++)
            {
                double a = a0 + (Math.PI / 2) * i / arc;
                pts.Add(new GestureMath.Pt(cx + Math.Cos(a) * r, cy + Math.Sin(a) * r));
            }
        }

        double ax = cx + (r > 0 ? r : 0);
        double ay = cy;

        int steps2 = Math.Max(4, (int)Math.Round(hStraight / step));
        for (int i = 1; i <= steps2; i++)
        {
            double t = (double)i / steps2;
            pts.Add(new GestureMath.Pt(ax + hStraight * t, ay));
        }
        return pts;
    }

    private static void TestGestureMargin()
    {
        var opts = GestureOptions.Default;
        double threshold = opts.AcceptThreshold;

        /* 模板照录制口径存：竖 240、横 240、2px 采样、直角，归一化到 0~1000。 */
        var tpl = RecentredGesture(
            ArrowUpRight(0, 0, 240, 240).Select(p => (p.X, p.Y)).ToArray());

        // ── ① 尺度：同一个相对形状画 80px / 200px / 600px ──
        double dSmall = GestureEngineAdapter.Distance(tpl, ArrowUpRight(0, 0, 80, 80, 8));
        double dMid = GestureEngineAdapter.Distance(tpl, ArrowUpRight(0, 0, 200, 200, 8));
        double dLarge = GestureEngineAdapter.Distance(tpl, ArrowUpRight(0, 0, 600, 600, 8));
        Log.AppendLine($"  [数值] 尺度：80px={dSmall:0.00000} 200px={dMid:0.00000} 600px={dLarge:0.00000}");
        Check("手势距离与画多大无关（尺度不变）",
            Math.Abs(dSmall - dLarge) <= 0.004,
            $"80px={dSmall:0.0000} 200px={dMid:0.0000} 600px={dLarge:0.0000}");

        // ── ② 采样密度：同一形状，2px / 8px / 25px / 50px 一个点 ──
        double d2 = GestureEngineAdapter.Distance(tpl, ArrowUpRight(0, 0, 240, 240, 8, step: 2));
        double d8 = GestureEngineAdapter.Distance(tpl, ArrowUpRight(0, 0, 240, 240, 8, step: 8));
        double d25 = GestureEngineAdapter.Distance(tpl, ArrowUpRight(0, 0, 240, 240, 8, step: 25));
        double d50 = GestureEngineAdapter.Distance(tpl, ArrowUpRight(0, 0, 240, 240, 8, step: 50));
        Log.AppendLine($"  [数值] 采样间距：2px={d2:0.00000} 8px={d8:0.00000} 25px={d25:0.00000} 50px={d50:0.00000}");
        Check("快画（采样稀到 25px 一个点）仍然认得",
            d25 < threshold,
            $"25px 间距距离={d25:0.0000}（阈值 {threshold}）");

        // ── ③ 拐角圆滑：快画时直角被抹成半径 30 / 60 的圆弧 ──
        double dRound30 = GestureEngineAdapter.Distance(tpl, ArrowUpRight(0, 0, 240, 240, 8, step: 8, cornerRadius: 30));
        double dRound60 = GestureEngineAdapter.Distance(tpl, ArrowUpRight(0, 0, 240, 240, 8, step: 8, cornerRadius: 60));
        Log.AppendLine($"  [数值] 拐角圆角：r30={dRound30:0.00000} r60={dRound60:0.00000}");
        Check("拐角被抹成 30px 圆弧仍然认得",
            dRound30 < threshold,
            $"距离={dRound30:0.0000}（阈值 {threshold}）");

        // ── ④ 两段长短比例变化 ──
        /* 新引擎按「形状」比（等比缩放到同一尺度，但不把比例拉平）：1:1 的拐角与 3:1 的拐角
         * 是两条不同的形状 —— 距离有限（可比），但超阈不认。旧引擎按方向串比，段长怎么变都认；
         * 这是换引擎后已知的口径变化（实施报告 §10）。 */
        double dUnequal = GestureEngineAdapter.Distance(tpl, ArrowUpRight(0, 0, 300, 90, 8));
        Log.AppendLine($"  [数值] 段长 3:1 ={dUnequal:0.00000}");
        Check("两段长短比例 3:1：仍可比（有限距离），但超阈不认",
            !double.IsInfinity(dUnequal) && dUnequal > threshold && dUnequal < GestureEngineAdapter.MaxDistance,
            $"距离={dUnequal:0.0000}（阈值 {threshold}）");

        // ── ⑤ 起笔过冲（先往下甩一点再往上） ──
        var overshoot = new List<GestureMath.Pt> { new(0, 40) };
        overshoot.AddRange(ArrowUpRight(0, 0, 240, 240, 8));
        double dOver = GestureEngineAdapter.Distance(tpl, overshoot);
        Log.AppendLine($"  [数值] 起笔过冲 40px ={dOver:0.00000}");
        Check("起笔过冲一点点仍认得", dOver < threshold, $"距离={dOver:0.0000}");

        // ── ⑥ 只有方向串的老手势：模板是等长折线，实际画的两段不等长 ──
        /* 旧引擎按方向串比（段长无关）；新引擎按形状比：竖 320 横 96（≈3.3:1）与等长折线
         * 差得远，距离超阈 —— 已知口径变化；按等长比例画仍然命中。 */
        var sketch = new MouseGesture
        {
            Id = MouseGesture.NewId(), Name = "↑→", Kind = "stroke", Pattern = "↑→",
        };
        var drawnSkewed = ArrowUpRight(0, 0, 320, 96, 6);
        double dSketch = GestureEngineAdapter.Distance(sketch, drawnSkewed);
        Log.AppendLine($"  [数值] 方向串↑→（等长折线）vs 竖320横96 ={dSketch:0.00000}");
        Check("只有方向串的手势：段长悬殊（≈3.3:1）时仍可比但超阈",
            !double.IsInfinity(dSketch) && dSketch > threshold,
            $"距离={dSketch:0.0000}（阈值 {threshold}）");
        double dSketchEven = GestureEngineAdapter.Distance(sketch, ArrowUpRight(0, 0, 240, 240, 8));
        Check("只有方向串的手势：按等长比例画仍然认得", dSketchEven < threshold,
            $"距离={dSketchEven:0.0000}（阈值 {threshold}）");

        /* ── ⑦ 手抖余量：这条是 v1.7.105 的核心回归 ────────────────────────
         *
         * 现场（"%TEMP%\inputplus-gesture.log" + iplog 里一串「偏差 1.000」）的机制：
         * 识别引擎的采点门槛是 32 像素，一条 300px 的手势
         * 在引擎里只有 10 个点，±6px 手抖在 32px 步长上只是 ~10° 方向噪声，
         * 18° 合并直接吃掉。InputPlus 按 2px 采点，却仍沿用了 `>128 点` / `10 倍点数比`
         * 那两道上限 —— 于是手抖 4px 就超阈值、6px 直接判「不可比」。
         *
         * 修法见 GestureEngineAdapter.Dejitter。这里逐档钉住：**手抖多少都还得认得出**。 */
        var rnd = new Random(20261208);
        var jitterRows = new List<string>();
        double jitterWorst = 0;
        foreach (double jitter in new[] { 0.0, 2.0, 4.0, 6.0, 8.0 })
        {
            var raw = ArrowUpRight(0, 0, 240, 240, 10, step: 3, cornerRadius: 20);
            var noisy = raw.Select(p => new GestureMath.Pt(
                p.X + (rnd.NextDouble() - 0.5) * 2 * jitter,
                p.Y + (rnd.NextDouble() - 0.5) * 2 * jitter)).ToList();

            var fixedUp = StrokeCanonicalizer.Canonicalize(noisy);
            bool applied = !SameShape(noisy, fixedUp);
            double dist = GestureEngineAdapter.Distance(tpl, noisy);
            int drawnPts = GestureEngineAdapter.DrawnShape(noisy)?.SourcePoints ?? 0;
            jitterWorst = Math.Max(jitterWorst, dist);
            jitterRows.Add($"±{jitter:0}px→{dist:0.000}({drawnPts}折点,校正{(applied ? "生效" : "放弃")})");
        }
        Log.AppendLine("  [数值] 手抖余量：" + string.Join(" ", jitterRows));
        Check("手抖 ±8px 仍然认得（修前是「不可比」判 +∞）",
            jitterWorst < threshold,
            $"最差 {jitterWorst:0.0000}（阈值 {threshold}）；{string.Join(" ", jitterRows)}");

        /* ── ⑧ 未命中必须能读懂 ────────────────────────────────────────────
         * 原来只有一句「偏差 1.000」，分不出"形状差一点"和"根本没比"。
         * GestureEngineAdapter.Explain 是给日志用的，这里钉住它会说出最近的那条 + 数值。 */
        var explained = GestureEngineAdapter.Explain(new[] { tpl },
            Pts((0, 0), (0, 240), (240, 0)), opts);   // 竖着下去再往回右：形状完全不同
        Log.AppendLine($"  [数值] 未命中说明：{explained}");
        Check("未命中的说明里带上了最接近的手势和距离",
            explained.Contains("距离") && explained.Contains("阈值"),
            explained);

        // ── ⑨ 校正放弃时的余量 ──
        var worst = ArrowUpRight(0, 0, 240, 240, 10, step: 3, cornerRadius: 20);
        double worstDist = GestureEngineAdapter.Distance(tpl, worst);
        Log.AppendLine($"  [数值] 校正放弃（10° 歪 + 20px 圆角）：{worstDist:0.00000}");
        Check("校正放弃时（10° 歪 + 20px 圆角）距离仍在阈值内",
            worstDist < threshold,
            $"距离={worstDist:0.0000}（阈值 {threshold}）");

        /* ── ⑩ 稀疏模板（Path 0~1000 只有 3~5 个点）vs 2px 密采样手绘 ────────
         * 现场「划了和已设置的手势匹配不上」的主因：模板是 0~1000 归一化坐标的
         * 3~9 点折线，手绘是设备像素的几百个点，旧管线拿同一套绝对单位阈值
         * 各自抽稀/切段，同一形状压出不同拓扑，DTW 逐点对不齐。
         * 这里钉住：归一化到同一尺度 + 等弧长加密后，稀疏模板与密采样手绘能比。 */
        var sparseCorner = PathGesture(0, 0, 0, -1000, 1000, -1000);
        var denseCorner = new List<GestureMath.Pt>();
        for (int i = 0; i <= 120; i++) denseCorner.Add(new GestureMath.Pt(0, -i * 2));
        for (int i = 1; i <= 120; i++) denseCorner.Add(new GestureMath.Pt(i * 2, -240));
        double dSparseCorner = GestureEngineAdapter.Distance(sparseCorner, denseCorner);
        Log.AppendLine($"  [数值] 稀疏 3 点折线模板 vs 2px 密采样：{dSparseCorner:0.00000}");
        Check("稀疏模板与密采样手绘同形状：仍能命中",
            dSparseCorner < threshold,
            $"距离={dSparseCorner:0.0000}（阈值 {threshold}）");

        /* ── ⑪ 折返手势：→← / 上下来回（180° 调头，S 通道 ±π 符号） ──────── */
        var horizontalRetrace = PathGesture(0, 0, 1000, 0, 0, 0);
        var retraceRnd = new Random(512);
        var drawnRetrace = new List<GestureMath.Pt>();
        for (int i = 0; i <= 120; i++) drawnRetrace.Add(new GestureMath.Pt(i * 2, (retraceRnd.NextDouble() - 0.5) * 4));
        for (int i = 119; i >= 0; i--) drawnRetrace.Add(new GestureMath.Pt(i * 2, (retraceRnd.NextDouble() - 0.5) * 4));
        double dRetrace = GestureEngineAdapter.Distance(horizontalRetrace, drawnRetrace);
        Log.AppendLine($"  [数值] 左右折返（180° 调头）= {dRetrace:0.00000}");
        Check("180° 调头折返手势仍认得（S 通道按模 2 圆距离比）",
            dRetrace < threshold,
            $"距离={dRetrace:0.0000}（阈值 {threshold}）");

        /* ── ⑫ 直线手势不被硬吸附（识别路径无校正）：后退（6°）与 backspace（0.5°）必须分得开 ───── */
        var backParent = PathGesture(0, 0, -1000, 106);
        backParent.Name = "后退";
        var backspace = PathGesture(0, 0, -1000, 8);
        backspace.Name = "backspace";
        var drawnFlatLeft = new List<GestureMath.Pt>();
        for (int i = 0; i <= 150; i++)
        {
            double x = -2.0 * i;
            drawnFlatLeft.Add(new GestureMath.Pt(x, -x * (8.0 / 1000.0)));
        }
        double dBackspace = GestureEngineAdapter.Distance(backspace, drawnFlatLeft);
        double dBackParent = GestureEngineAdapter.Distance(backParent, drawnFlatLeft);
        Log.AppendLine($"  [数值] 直线方向：backspace={dBackspace:0.00000} 后退={dBackParent:0.00000}");
        Check("直线手势方向分得开：平左比 6° 斜左更近（新刻度下 6° ≈ 0.0019）",
            dBackspace < threshold && dBackParent > dBackspace + 0.0015,
            $"backspace={dBackspace:0.0000} 后退={dBackParent:0.0000}");
        var straightHit = GestureEngineAdapter.Match(
            new[] { backParent, backspace }, drawnFlatLeft, opts).Hit;
        Check("直线手势命中 backspace 而不是后退",
            ReferenceEquals(straightHit, backspace),
            straightHit?.Name ?? "null");

        /* ⑫b 手抖 ±3px 回归（2026-12-18）：旧实现里两条只差 6° 的候选距离差落在歧义容差内，
         * 手稍抖就整条判 null（"太像，认不出来"）；现在过阈值就选最近的那条，必须命中 backspace。 */
        var jitterRnd = new Random(20261218);
        var jittered = drawnFlatLeft.Select(p => new GestureMath.Pt(
            p.X + (jitterRnd.NextDouble() - 0.5) * 6,
            p.Y + (jitterRnd.NextDouble() - 0.5) * 6)).ToList();
        var jitterHit = GestureEngineAdapter.Match(new[] { backParent, backspace }, jittered, opts).Hit;
        double dJitSpace = GestureEngineAdapter.Distance(backspace, jittered);
        double dJitParent = GestureEngineAdapter.Distance(backParent, jittered);
        Check("±3px 手抖下 后退/backspace 不判歧义且命中最近的那条（backspace）",
            ReferenceEquals(jitterHit, backspace) && dJitSpace < dJitParent,
            $"命中 {jitterHit?.Name ?? "null"}（backspace={dJitSpace:0.0000} 后退={dJitParent:0.0000}）");
    }

    /// <summary>两条轨迹是不是同一个东西（校正放弃时会原样返回）。</summary>
    private static bool SameShape(IReadOnlyList<GestureMath.Pt> a, IReadOnlyList<GestureMath.Pt> b)
    {
        if (a.Count != b.Count) return false;
        for (int i = 0; i < a.Count; i++)
        {
            if (Math.Abs(a[i].X - b[i].X) > 1e-9 || Math.Abs(a[i].Y - b[i].Y) > 1e-9) return false;
        }
        return true;
    }

    /// <summary>
    /// 采点步长 32px（v1.7.118）。
    ///
    /// 识别路径按 32 设备像素抽一点，
    /// 早先按 2px 灌点时仍沿用 `10 倍点数比` 闸 —— ±3px 白噪声在 2px 步长上
    /// 是 56° 的方向噪声，18° 合并吃不掉，一条直线被打散成 9~20 个折点。
    ///
    /// v1.7.105 的 Dejitter 是"按估出来的抖动幅度抽稀"，抖动一白就估不准；
    /// 这一版补的是**按固定步长记点**。这里把步长本身钉住。
    /// </summary>
    private static void TestCollectStep()
    {
        Section("手势采点步长（32px）");

        CheckEqual("采点步长就是 32 设备像素", GestureEngineAdapter.CollectStepPx, 32.0);

        /* ① 纯几何：200px 直线、2px 一个点（101 个），按 32px 抽完应该只剩 7 个上下。 */
        var line = new List<GestureMath.Pt>();
        for (int x = 0; x <= 200; x += 2) line.Add(new GestureMath.Pt(x, 0));
        var thin = GestureEngineAdapter.Decimate(line, GestureEngineAdapter.CollectStepPx);
        Check("抽稀：101 点 → 7 点左右", thin.Count is >= 6 and <= 9, thin.Count.ToString());
        Check("抽稀：首点保留", Math.Abs(thin[0].X) < 1e-9, thin[0].X.ToString("0.#"));
        Check("抽稀：尾点保留（收笔那一点不能丢）",
            Math.Abs(thin[^1].X - 200) < 1e-9, thin[^1].X.ToString("0.#"));

        double minStep = double.MaxValue;
        for (int i = 1; i < thin.Count; i++)
            minStep = Math.Min(minStep, Math.Abs(thin[i].X - thin[i - 1].X));
        Check("抽稀：相邻保留点间距 ≥ 32px（尾点除外）",
            minStep >= GestureEngineAdapter.CollectStepPx - 1e-9, minStep.ToString("0.#"));

        /* ② 退化输入不许改点数、不许抛。 */
        CheckEqual("抽稀：步长 0 = 原样返回", GestureEngineAdapter.Decimate(line, 0).Count, line.Count);
        CheckEqual("抽稀：少于 3 点原样返回",
            GestureEngineAdapter.Decimate(new List<GestureMath.Pt> { new(0, 0), new(1, 1) }, 32).Count, 2);
        CheckEqual("抽稀：空输入不抛", GestureEngineAdapter.Decimate(new List<GestureMath.Pt>(), 32).Count, 0);

        /* ③ 端到端：一条直线 + ±3px 白噪声，进引擎后必须还是一两条折线。
         *
         * 修前（v1.7.117）probe 的实测是「手绘折点 9，距离 0.126 超阈」，
         * 用户看到的就是"手抖一点就不认"。 */
        var tpl = new MouseGesture { Id = MouseGesture.NewId(), Name = "↗", Kind = "stroke", Pattern = "↗" };
        var clean = new List<GestureMath.Pt>();
        for (int i = 0; i <= 150; i++) clean.Add(new GestureMath.Pt(i * 2, i * 2));
        tpl.Path = GestureMath.ToFlat(GestureMath.Normalize(clean));

        var rnd = new Random(20261208);
        var noisy = clean.Select(p => new GestureMath.Pt(
            p.X + (rnd.NextDouble() * 2 - 1) * 3,
            p.Y + (rnd.NextDouble() * 2 - 1) * 3)).ToList();

        var drawnShape = GestureEngineAdapter.DrawnShape(noisy);
        int folds = drawnShape?.SourcePoints ?? 0;
        double dist = GestureEngineAdapter.Distance(tpl, noisy);
        Log.AppendLine($"  [数值] ±3px 白噪声：手绘 {folds} 折点，距离 {dist:0.00000}");
        Check("白噪声 ±3px：能建出可比形状（修前是「不可比」判 +∞）", drawnShape != null && folds >= 2, folds.ToString());
        Check("白噪声 ±3px：距离仍在阈值内（修前 0.126 超阈）", dist < 0.05, dist.ToString("0.0000"));

        /* ④ 干净轨迹不能被抽稀改变判定：同一形状画大画小，距离都要接近 0。 */
        var big = clean.Select(p => new GestureMath.Pt(p.X * 1.6, p.Y * 1.6)).ToList();
        Check("画大 60% 仍然命中（抽稀不引入尺度敏感）",
            GestureEngineAdapter.Distance(tpl, big) < 0.05, GestureEngineAdapter.Distance(tpl, big).ToString("0.0000"));
    }
}
