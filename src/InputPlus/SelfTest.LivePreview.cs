using System;
using System.Collections.Generic;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using InputPlus.Core.Gestures;
using InputPlus.UI;

namespace InputPlus;

/// <summary>
/// 自检：录制窗的**实时匹配预览**（v1.9.37）—— 一边画一边说
/// "这一笔现在会认成哪个手势 / 还差多少 / 认不出来"。
///
/// 这一份守四件事，每件都可能悄悄坏掉：
/// <list type="number">
/// <item><b>排名</b>：<see cref="GestureRanking.TopN"/> 按距离升序、按 max 截断、空输入不抛；</item>
/// <item><b>同源</b>：预览的"过了阈值"必须和结算的 <see cref="GestureEngineAdapter.Match"/> 逐点一致 ——
///       否则界面上说"会认成它"、松手却没反应，比不显示还糟；</item>
/// <item><b>并列不拒判</b>：两条候选距离并列（或很近）时不再判"太像，认不出来"——
///       过阈值就选最近的那条、同分保留先出现的，预览说"会认成 A"（2026-12-18 口径）；</item>
/// <item><b>节流与结构</b>：节流器真的挡住了多余的匹配；录制窗里那条预览真的存在、
///       初始是空的、不吃鼠标。</item>
/// </list>
///
/// 这里**不**断言"字长什么样/画在哪个位置"—— 那是 XAML 的事，且自检不启动界面。
/// </summary>
public static partial class SelfTest
{
    /// <summary>一条横着带两个弯的笔画，后面几个用例都拿它当"用户画的那一笔"。</summary>
    private static List<GestureMath.Pt> PreviewStroke() => Pts(
        (0, 0), (60, 0), (120, 10), (180, 60), (240, 120), (300, 120));

    /// <summary>同一条横笔画，做成手势模板。</summary>
    private static MouseGesture PreviewSameGesture() => RecentredGesture(
        (0, 0), (60, 0), (120, 10), (180, 60), (240, 120), (300, 120));

    /// <summary>
    /// 另一条形状（一个三角形）。
    ///
    /// ★ 别再用"抖几像素的版本"当"近似": 引擎前面有抽稀 + Dejitter（按噪声缩放的 RDP）+
    /// 18° 合并，8~12 像素的起伏会被整条抹平，两条形状的距离是**精确的 0** ——
    /// 那样排出来的"第一名"是并列项里随机的一个（`List.Sort` 不稳定），断言会时红时绿。
    /// 差别得大到管线抹不掉。
    /// </summary>
    private static MouseGesture PreviewBentGesture() => RecentredGesture(
        (0, 0), (150, 120), (300, 0));

    /// <summary>竖着的一条（离得很远）。</summary>
    private static MouseGesture PreviewUprightGesture() => RecentredGesture(
        (0, 0), (12, 60), (20, 120), (20, 180), (20, 240), (20, 300));

    // ───────────────────────── ① 排名 ─────────────────────────

    /// <summary>失败时把排名原样打出来，省得再猜一次"到底是谁离得近"。</summary>
    private static string PreviewDescribe(List<RankedGesture> top)
        => top.Count == 0
            ? "（一条都没有）"
            : string.Join(" / ", top.Select(r => $"{r.Gesture.Name}={r.Distance:0.0000}(d/T {r.Ratio:0.00})"));

    private static void TestLivePreviewRanking()
    {
        Section("录制窗实时预览：排名（一次建路径、按距离升序取前 N）");

        var opts = GestureOptions.Default;
        double threshold = GestureEngineAdapter.ThresholdOf(opts, false);
        var points = PreviewStroke();

        var same = PreviewSameGesture();
        same.Name = "原样";
        var bent = PreviewBentGesture();
        bent.Name = "三角";
        var upright = PreviewUprightGesture();
        upright.Name = "竖直";
        var bucket = new List<MouseGesture> { upright, bent, same };   // 故意打乱顺序

        /* 进排名的是**已经建好的一笔**：DrawnShape 只建一次，每条候选只做一次 DistanceTo。
         * 这正是 GestureRanking 存在的理由（对 N 条候选各调一次 Distance 会把整条管线跑 N 遍）。 */
        var plain = GestureEngineAdapter.DrawnShape(points);
        Check("实时预览排名：这一笔能建出可比路径", plain != null);

        var top = GestureRanking.TopN(bucket, plain, null, threshold, 3);
        CheckEqual("实时预览排名：三条候选返回三条", top.Count, 3);
        Check("实时预览排名：第一名是画的那条（不是表里的顺序）",
            top.Count == 3 && ReferenceEquals(top[0].Gesture, same), PreviewDescribe(top));
        Check("实时预览排名：距离升序",
            top.Count == 3 && top[0].Distance <= top[1].Distance && top[1].Distance <= top[2].Distance);
        Check("实时预览排名：第二名确实有距离（不是并列第一）",
            top.Count == 3 && top[1].Distance > 0, PreviewDescribe(top));
        Check("实时预览排名：远的那条确实比最近那条远",
            top.Count == 3 && top[0].Distance < top[2].Distance);
        Check("实时预览排名：门槛带在同一刻度上（Ratio = 距离 / 阈值）",
            top.Count == 3 && Math.Abs(top[0].Ratio - top[0].Distance / threshold) < 1e-12);

        var truncated = GestureRanking.TopN(bucket, plain, null, threshold, 2);
        CheckEqual("实时预览排名：max=2 只返回两条", truncated.Count, 2);
        Check("实时预览排名：截断后仍是最近的两条",
            truncated.Count == 2 && ReferenceEquals(truncated[0].Gesture, top[0].Gesture));

        CheckEqual("实时预览排名：空候选返回空",
            GestureRanking.TopN(new List<MouseGesture>(), plain, null, threshold, 3).Count, 0);
        CheckEqual("实时预览排名：候选为 null 返回空（不抛）",
            GestureRanking.TopN(null, plain, null, threshold, 3).Count, 0);
        CheckEqual("实时预览排名：路径为 null 返回空（不抛）",
            GestureRanking.TopN(bucket, null, null, threshold, 3).Count, 0);
        CheckEqual("实时预览排名：max<=0 返回空",
            GestureRanking.TopN(bucket, plain, null, threshold, 0).Count, 0);

        /* 不可比的候选（没形状 / 通配）不许混进排名里当"最近的一条"，
         * 否则界面上会出现"还不太像「某某」"，而那条手势根本没有形状。 */
        var shapeless = new MouseGesture { Id = MouseGesture.NewId(), Name = "没形状", Kind = "stroke" };
        var wildcard = new MouseGesture
        {
            Id = MouseGesture.NewId(),
            Name = "通配",
            Kind = "stroke",
            Pattern = GesturePattern.Wildcard,
        };
        var withJunk = GestureRanking.TopN(
            new List<MouseGesture> { shapeless, wildcard, same }, plain, null, threshold, 3);
        CheckEqual("实时预览排名：没形状 / 通配的候选被丢掉", withJunk.Count, 1);
        Check("实时预览排名：只剩那条能比的", withJunk.Count == 1 && ReferenceEquals(withJunk[0].Gesture, same));
    }

    // ───────────────────────── ② 与结算同源 ─────────────────────────

    private static void TestLivePreviewConsistency()
    {
        Section("录制窗实时预览：结论与结算同源（Match 说了算）");

        var opts = GestureOptions.Default;
        double threshold = GestureEngineAdapter.ThresholdOf(opts, false);
        var points = PreviewStroke();
        var plain = GestureEngineAdapter.DrawnShape(points);

        /* ★ 单候选的桶里不存在并列分支，所以这里
         * "第一名过阈值" 与 "Match 命中" 必须**严格等价**，一个方向都不许漏：
         *   · Match 命中 ⟹ 那条距离 <= 阈值；
         *   · 第一名距离 > 阈值 ⟹ Match 必然返回 null。
         * 这两条合起来就是"预览不会凭空说会认成谁，也不会漏说"。 */
        foreach (var (label, g) in new[]
                 {
                     ("同一条形状", PreviewSameGesture()),
                     ("另一条形状（三角）", PreviewBentGesture()),
                     ("竖着的一条", PreviewUprightGesture()),
                 })
        {
            var bucket = new List<MouseGesture> { g };
            var (hit, _) = GestureEngineAdapter.Match(bucket, points, opts);
            var ranking = GestureRanking.TopN(bucket, plain, null, threshold, 3);
            var verdict = GesturePreview.Decide(hit, ranking, null);

            Check($"{label}：命中 ⟹ 第一名在阈值内", hit == null || ranking[0].WithinThreshold);
            Check($"{label}：第一名在阈值外 ⟹ 未命中", ranking[0].WithinThreshold || hit == null);
            CheckEqual($"{label}：结论类型跟着 Match 走（命中就是 Recognized）",
                verdict.Kind == PreviewVerdictKind.Recognized, hit != null);
            if (hit != null)
                Check($"{label}：说出来的就是 Match 那一条",
                    verdict.Hit != null && ReferenceEquals(verdict.Hit, hit));
        }

        /* 三候选的桶里最近的那条胜出（并列也不再拒判），"命中 ⟹ 第一名在阈值内"仍然必须成立：
         * Match 的 bestDistance 就是排名第一那条的距离（两边都是同一个 DistanceTo）。 */
        var mixed = new List<MouseGesture>
        {
            PreviewSameGesture(), PreviewBentGesture(), PreviewUprightGesture(),
        };
        var (mixedHit, _) = GestureEngineAdapter.Match(mixed, points, opts);
        var mixedRanking = GestureRanking.TopN(mixed, plain, null, threshold, 3);
        var mixedVerdict = GesturePreview.Decide(mixedHit, mixedRanking, null);
        Check("实时预览一致：多候选时命中同样意味着第一名过阈值",
            mixedHit == null || mixedRanking[0].WithinThreshold);
        Check("实时预览一致：命中时预览结论为 Recognized",
            mixedHit == null || mixedVerdict.Kind == PreviewVerdictKind.Recognized);
        Check("实时预览一致：命中那条就是排名第一那条",
            mixedHit == null || ReferenceEquals(mixedVerdict.Hit, mixedHit));
    }

    // ───────────────────────── ③ 并列不拒判 ─────────────────────────

    /// <summary>
    /// 2026-12-18 口径（与原版一致）：两条候选距离并列或很接近时**不再拒判**——
    /// 过阈值就选最近的那条，同分保留先出现的。旧实现里"两条太像"会把结论吞成 null，
    /// 导致「后退 / backspace」这种只差 5° 的手势手抖几像素就不认。
    /// </summary>
    private static void TestLivePreviewAmbiguity()
    {
        Section("录制窗实时预览：两条并列不再拒判（命中最近/先出现的那条）");

        var opts = GestureOptions.Default;
        double threshold = GestureEngineAdapter.ThresholdOf(opts, false);
        double oldTie = opts.AmbiguityMargin > 0 ? opts.AmbiguityMargin : 0.01;

        /* 造一对"双胞胎"：同一个模板复制两份，它们对任何一笔的距离都**完全相等**。
         * 旧实现在距离 > 旧容差时走 tie 分支返回 null；现在必须命中先出现的那条（甲）。 */
        var twinA = PreviewSameGesture();
        twinA.Name = "双胞胎甲";
        var twinB = twinA.Clone();
        twinB.Id = MouseGesture.NewId();
        twinB.Name = "双胞胎乙";
        var twins = new List<MouseGesture> { twinA, twinB };

        /* 距离要真的超过旧容差（> oldTie）：否则旧实现也不会走 tie 分支，这条就测不到回归。 */
        List<GestureMath.Pt>? probe = null;
        double probeDistance = 0;
        for (int wobble = 1; wobble <= 600 && probe == null; wobble++)
        {
            var candidate = Pts((0, 0), (60, 0), (120, 0), (180, wobble), (240, 120), (300, 120));
            double d = GestureEngineAdapter.Distance(twinA, candidate);
            if (!double.IsNaN(d) && !double.IsPositiveInfinity(d) && d > oldTie && d <= threshold * 0.95)
            {
                probe = candidate;
                probeDistance = d;
            }
        }

        Check("实时预览并列：找到了一个落在 (旧容差, 阈值] 里的笔画", probe != null,
            probe == null ? "扫了 600 个变形都没落进那条缝" : $"距离 {probeDistance:0.0000}");
        if (probe == null) return;

        var plain = GestureEngineAdapter.DrawnShape(probe);
        var ranking = GestureRanking.TopN(twins, plain, null, threshold, 3);
        var (hit, _) = GestureEngineAdapter.Match(twins, probe, opts);
        var verdict = GesturePreview.Decide(hit, ranking, null);
        string text = InputPlus.UI.Windows.GestureRecordWindow.PreviewTextFor(verdict);

        Check("实时预览并列：Match 不再返回 null（过阈值就认）", hit != null, $"距离 {probeDistance:0.0000}");
        Check("实时预览并列：命中距离最近/同分先出现的那条（甲）", ReferenceEquals(hit, twinA),
            hit?.Name ?? "null");
        Check("实时预览并列：排名前两名都在阈值内（两条都是）",
            ranking.Count == 2 && ranking[0].WithinThreshold && ranking[1].WithinThreshold);
        CheckEqual("实时预览并列：结论为 Recognized", verdict.Kind, PreviewVerdictKind.Recognized);
        Check("实时预览并列：结论带的就是命中那条",
            verdict.Hit != null && ReferenceEquals(verdict.Hit, hit));
        Check("实时预览并列：文案说「会认成」", text.Contains("会认成"), text);
        Check("实时预览并列：文案点名甲", text.Contains("双胞胎甲"), text);

        /* 反过来：只留一条时同样命中 —— 证明命中的确是这条形状，而不是靠并列兜出来的。 */
        var single = new List<MouseGesture> { twinA };
        var (singleHit, _) = GestureEngineAdapter.Match(single, probe, opts);
        Check("实时预览并列：单条同样命中（同一条形状）",
            singleHit != null && ReferenceEquals(singleHit, twinA));
    }

    // ───────────────────────── ④ 候选过滤 ─────────────────────────

    private static void TestLivePreviewCandidates()
    {
        Section("录制窗实时预览：候选只留这一颗键会真的参与单笔识别的");

        var right = PreviewSameGesture();          // Button 默认 right
        CheckEqual("候选过滤：同一颗键的全局单笔留下",
            GestureRanking.CandidatesForStroke(new[] { right }, 0x02).Count, 1);
        CheckEqual("候选过滤：别的键不算",
            GestureRanking.CandidatesForStroke(new[] { right }, 0x04).Count, 0);

        var disabled = PreviewSameGesture();
        disabled.Enabled = false;
        CheckEqual("候选过滤：停用的不算",
            GestureRanking.CandidatesForStroke(new[] { disabled }, 0x02).Count, 0);

        var chorded = PreviewSameGesture();
        chorded.Chord = "left";
        CheckEqual("候选过滤：带组合键的不算（第二颗键还没按下）",
            GestureRanking.CandidatesForStroke(new[] { chorded }, 0x02).Count, 0);

        var scoped = PreviewSameGesture();
        scoped.AppPath = @"C:\Windows\notepad.exe";
        CheckEqual("候选过滤：程序专属的不算（录制出来的作用域还没定）",
            GestureRanking.CandidatesForStroke(new[] { scoped }, 0x02).Count, 0);

        var corner = PreviewSameGesture();
        corner.Kind = "corner";
        CheckEqual("候选过滤：边角触发的不算",
            GestureRanking.CandidatesForStroke(new[] { corner }, 0x02).Count, 0);

        /* 通配没有形状，进不了排名 —— 但它**会**接住这一笔（结算最后一步兜底），
         * 所以单列一个出口，界面上才不至于说"没有相似的手势"。 */
        var wildcard = new MouseGesture
        {
            Id = MouseGesture.NewId(),
            Name = "通配",
            Kind = "stroke",
            Pattern = GesturePattern.Wildcard,
        };
        CheckEqual("候选过滤：通配不进排名",
            GestureRanking.CandidatesForStroke(new[] { wildcard }, 0x02).Count, 0);
        Check("候选过滤：通配另走一个出口（结算的兜底那一步）",
            ReferenceEquals(GestureRanking.WildcardForStroke(new[] { wildcard }, 0x02), wildcard));
        Check("候选过滤：别的键的通配也不算",
            GestureRanking.WildcardForStroke(new[] { wildcard }, 0x04) == null);
    }

    // ───────────────────────── ⑤ 通配兜底 ─────────────────────────

    private static void TestLivePreviewWildcard()
    {
        Section("录制窗实时预览：有通配时不许说「没有相似的手势」");

        var opts = GestureOptions.Default;
        double threshold = GestureEngineAdapter.ThresholdOf(opts, false);
        var points = PreviewStroke();
        var upright = PreviewUprightGesture();
        var wildcard = new MouseGesture
        {
            Id = MouseGesture.NewId(),
            Name = "通配",
            Kind = "stroke",
            Pattern = GesturePattern.Wildcard,
        };

        var plain = GestureEngineAdapter.DrawnShape(points);
        var ranking = GestureRanking.TopN(new List<MouseGesture> { upright }, plain, null, threshold, 3);
        var (hit, _) = GestureEngineAdapter.Match(new List<MouseGesture> { upright }, points, opts);

        var without = GesturePreview.Decide(hit, ranking, null);
        var with = GesturePreview.Decide(hit, ranking, wildcard);

        Check("实时预览通配：没有通配时按形状说（不会冒出一句会认成谁）",
            without.Kind != PreviewVerdictKind.Wildcard && without.Hit == null);
        CheckEqual("实时预览通配：有通配时结论变成 Wildcard", with.Kind, PreviewVerdictKind.Wildcard);
        Check("实时预览通配：Wildcard 结论带的就是那条通配",
            with.Wildcard != null && ReferenceEquals(with.Wildcard, wildcard));
        string text = InputPlus.UI.Windows.GestureRecordWindow.PreviewTextFor(with);
        Check("实时预览通配：文案会说会认成它", text.Contains("会认成"), text);
        Check("实时预览通配：文案里点名是通配", text.Contains("通配"), text);
    }

    // ───────────────────────── ⑥ 节流 ─────────────────────────

    private static void TestLivePreviewThrottle()
    {
        Section("录制窗实时预览：节流（≥3 个新点且 ≥20ms）");

        CheckEqual("节流常量：刷新间隔 20ms", LivePreviewThrottle.IntervalMs, 20);
        CheckEqual("节流常量：至少 3 个新点", LivePreviewThrottle.MinNewPoints, 3);

        /* ① 点不够：从 1 个点起算，落第 2、3 个点时都不该跑匹配。 */
        var gate = new LivePreviewThrottle();
        gate.ResetTo(1);
        bool atTwo = gate.ShouldRun(2, 1000);
        bool atThree = gate.ShouldRun(3, 1000);
        Check("节流：只多 2 个点不放行", !atTwo && !atThree, $"{atTwo} / {atThree}");
        CheckEqual("节流：点不够时一次都没跑", gate.Runs, 0);

        /* ② 新一笔的第一拍：点数够了就放行 —— ResetTo 把时刻清成 0，
         * 所以"距上次满 20ms"这一条对第一拍恒成立（用户想看的是重画后的第一眼）。 */
        bool atFour = gate.ShouldRun(4, 1000);
        Check("节流：新一笔第一拍点数够了就放行", atFour);
        CheckEqual("节流：放行后计数 +1", gate.Runs, 1);

        /* ③ 之后两条闸门同时生效：点数不够、或者时间不够，都不放行。 */
        Check("节流：刚刷过、只多 2 个点不放行", !gate.ShouldRun(6, 1010));
        Check("节流：点数够了（+3）但只过了 19ms 不放行", !gate.ShouldRun(7, 1019));
        CheckEqual("节流：被挡住的这两次没有计数", gate.Runs, 1);
        Check("节流：两个条件都满足才放行", gate.ShouldRun(7, 1020));
        CheckEqual("节流：第二次放行后计数 +2", gate.Runs, 2);
        Check("节流：放行的同一时刻再来一次会被挡住", !gate.ShouldRun(20, 1020));

        /* ④ 一整条快笔：200 个点、每点 5ms（共 1 秒），匹配次数必须被
         * "每秒最多 ~50 次"钉住 —— 这正是不节流会掉帧的那笔账。 */
        var stream = new LivePreviewThrottle();
        stream.ResetTo(0);
        long now = 1000;
        int runs = 0;
        for (int point = 1; point <= 200; point++)
        {
            now += 5;
            if (stream.ShouldRun(point, now)) runs++;
        }
        int cap = (int)((now - 1000) / LivePreviewThrottle.IntervalMs) + 1;
        Check("节流：200 点 / 1 秒内最多跑 50 次上下", runs <= cap, $"{runs} 次（上限 {cap}）");
        Check("节流：也不是一次都不跑（该刷新的还是刷新了）", runs >= 20, $"{runs} 次");
        CheckEqual("节流：计数与 Runs 一致", stream.Runs, runs);
    }

    // ───────────────────────── ⑦ 录制窗结构 ─────────────────────────

    private static void TestLivePreviewWindow()
    {
        Section("录制窗实时预览：界面上真有这一条、初始空着、不吃鼠标");

        try
        {
            /* 不带候选（离屏渲染 / 单独开窗时就是这样）：窗口照建，预览恒空。 */
            var window = new InputPlus.UI.Windows.GestureRecordWindow();
            try
            {
                var badge = window.FindName("PreviewBadge") as Border;
                var text = window.FindName("PreviewText") as TextBlock;
                Check("录制窗预览：XAML 里有 PreviewBadge / PreviewText", badge != null && text != null);
                if (badge != null && text != null)
                {
                    CheckEqual("录制窗预览：初始是空的", text.Text, "");
                    CheckEqual("录制窗预览：初始不显示", badge.Visibility, Visibility.Collapsed);
                    CheckEqual("录制窗预览：不吃鼠标（IsHitTestVisible=False）",
                        badge.IsHitTestVisible, false);
                    CheckEqual("录制窗预览：字号 12（和角标同一档）", text.FontSize, 12.0);
                    Check("录制窗预览：在画板那一格里（有父容器）", badge.Parent != null,
                        badge.Parent?.GetType().Name);
                }
            }
            finally
            {
                try { window.Close(); } catch { }
            }
        }
        catch (Exception ex)
        {
            Check("录制窗预览：能构造录制窗并读到 XAML", false, ex.GetType().Name + ": " + ex.Message);
        }
    }
}
