using System;
using System.Collections.Generic;
using InputPlus.UI;

namespace InputPlus.Core.Gestures;

/// <summary>
/// 一条候选对某一笔的排名结果：手势 + 原始形状距离 + 当时的识别阈值。
///
/// <see cref="Ratio"/> = 距离 / 阈值，**与结算同一个刻度**（<see cref="GestureEngineAdapter.Match"/>
/// 里 <c>Score = bestDistance / threshold</c>，1.0 = 刚好卡在阈上）。
/// 界面上**不许**把它显示成"相似度 92%"：92% 听上去很像，实际含义是"刚好还差一点才认得出"，
/// 那是这套项目一直在清的那类"代码在说谎"。要显示结论，就走 <see cref="GesturePreview.Decide"/>。
/// </summary>
internal readonly record struct RankedGesture(MouseGesture Gesture, double Distance, double Threshold)
{
    /// <summary>距离相对阈值：≤1 = 过阈值（会命中），&gt;1 = 不够近。</summary>
    public double Ratio => Threshold > 1e-6 ? Distance / Threshold : double.PositiveInfinity;

    /// <summary>这一条是否过了阈值（与结算判据同一个不等式）。</summary>
    public bool WithinThreshold => Ratio <= 1.0;
}

/// <summary>
/// 录制窗实时预览的"纯排名"：给定**已经建好的一笔**和一组候选，按形状距离升序取前 N 名。
///
/// ★ 为什么要一个专门的类：<see cref="GestureEngineAdapter.Distance"/> 每次调用都会把整条盘点集
/// 重新走一遍形状加工（抽稀 + 去抖 + 轨迹校正 + 归一化 + 重采样），
/// 对着 N 条候选循环调它 = O(N × 整条管线)。录制窗要在鼠标移动里跑这个，不能接受。
/// 所以这里的入参是**已经建好的形状**（<see cref="GestureEngineAdapter.DrawnShape"/> 建一次），
/// 每条候选只做一次 <see cref="GestureShape.DistanceTo"/>（模板侧走缓存）。
///
/// 本类的逐条判据**逐字照抄** <see cref="GestureEngineAdapter.Match"/> 的候选循环（跳过 null / 通配 /
/// 无模板 / 不可比），这样"预览的排名"和"结算的结论"读到的是同一批距离，
/// 自检里那条一致性断言（TopN 过阈值 ⟺ Match 命中）才有意义。
/// </summary>
internal static class GestureRanking
{
    /// <summary>
    /// 按距离升序取前 <paramref name="max"/> 名。
    /// </summary>
    /// <param name="bucket">候选集（与 <see cref="GestureEngineAdapter.Match"/> 传同一份）。</param>
    /// <param name="plain">用户这一笔的普通形状（<see cref="GestureEngineAdapter.DrawnShape"/>）。</param>
    /// <param name="started">
    /// 满足起手约束（从某个边/角起手）时这一笔的形状；录制窗没有边角概念，传 <c>null</c> ——
    /// 带起手约束的手势因此不可比（与结算一致）。
    /// </param>
    /// <param name="threshold">识别阈值（<see cref="GestureEngineAdapter.ThresholdOf"/>，immediate=false 那一档）。</param>
    /// <param name="max">最多返回几条。</param>
    public static List<RankedGesture> TopN(
        IReadOnlyList<MouseGesture>? bucket,
        GestureShape? plain,
        GestureShape? started,
        double threshold,
        int max)
    {
        var result = new List<RankedGesture>();
        if (bucket == null || max <= 0) return result;
        if (plain == null && started == null) return result;

        foreach (var g in bucket)
        {
            /* 与 Match 的循环同口径：通配不参与形状比较，模板为空/不可比的跳过。 */
            if (g == null || g.IsWildcard) continue;

            var tpl = GestureEngineAdapter.TemplateFor(g);
            if (tpl == null) continue;

            /* 带起手约束的手势只有拿到"已满足起手"的那一版形状才可比；录制窗 started 恒为 null，
             * 所以它们在这里一律不可比 —— 和 Match 在 startZone=None 时的行为一致。 */
            var drawn = g.HasStartConstraint ? started : plain;
            if (drawn == null) continue;

            double d = tpl.DistanceTo(drawn);
            if (double.IsNaN(d) || double.IsPositiveInfinity(d)) continue;

            result.Add(new RankedGesture(g, d, threshold));
        }

        /* 升序；并列时保持稳定次序（List.Sort 不稳定，但每个元素都带距离，
         * 调用方只读距离与是否过阈值，不依赖并列项之间的先后）。 */
        result.Sort((a, b) => a.Distance.CompareTo(b.Distance));
        if (result.Count > max) result.RemoveRange(max, result.Count - max);
        return result;
    }

    /// <summary>
    /// 录制某一颗鼠标键的手势时，该拿哪些手势来比。
    ///
    /// 只留**形状能比、按键对得上、将来真的会参与单笔识别**的那些：
    ///   · 启用（结算侧 <c>GestureService.Query.cs</c> 的 <c>Candidates</c> 也跳过 <c>!Enabled</c>）；
    ///   · 不带组合键（第二颗键这时还没按下，组合手势不可能命中）；
    ///   · <c>Kind=="stroke"</c> 且不是多步（画一步只可能命中单笔手势，多步走 PickSteps）；
    ///   · 全局（录制出来的手势作用域此刻还没定，先按全局比；程序专属的手势不参与）；
    ///   · 起始键 == 这一笔按下的那颗键（<see cref="GestureButtons.ToVk"/>）；
    ///   · 几何上真能比（<see cref="GestureEngineAdapter.CanMatch"/>，空轨迹/合成不出来的排除）。
    ///
    /// 纯函数、不碰任何手势的可变状态（不调 <c>EnsurePattern</c>：那会就地改 Pattern）。
    /// </summary>
    public static List<MouseGesture> CandidatesForStroke(IEnumerable<MouseGesture>? gestures, int vk)
    {
        var list = new List<MouseGesture>();
        if (gestures == null || vk == 0) return list;

        foreach (var g in gestures)
        {
            if (g == null || !g.Enabled || g.IsWildcard) continue;
            if (!string.IsNullOrEmpty(g.Chord)) continue;
            if (g.Kind != "stroke" || g.HasSteps) continue;
            if (!string.IsNullOrEmpty(g.AppPath)) continue;
            if (GestureButtons.ToVk(g.Button) != vk) continue;
            if (!GestureEngineAdapter.CanMatch(g)) continue;
            list.Add(g);
        }
        return list;
    }

    /// <summary>
    /// 同一批候选里的**通配**手势（没有形状，任何轨迹都算命中）。
    ///
    /// 为什么单列：通配在结算里是最后一步兜底（<c>GestureService.Query.cs</c> 的
    /// <c>PickStroke</c>：四轮形状比完全落空后，<c>wild[0]</c> 直接算命中、分数 0）。
    /// 所以只要它存在，"这一笔认不出来"就是假话 —— 预览必须把它单独带出来，
    /// 而它没有形状，进不了 <see cref="TopN"/> 的排名（也就不能跟别人比距离）。
    ///
    /// 其余过滤条件与 <see cref="CandidatesForStroke"/> 逐条相同（同一颗键、全局、启用、无组合键），
    /// 只把 <see cref="MouseGesture.IsWildcard"/> 反过来 —— 两处口径必须一起改，不然预览会
    /// 一边说"会认成通配"、结算一边根本不看它。
    /// </summary>
    public static MouseGesture? WildcardForStroke(IEnumerable<MouseGesture>? gestures, int vk)
    {
        if (gestures == null || vk == 0) return null;

        foreach (var g in gestures)
        {
            if (g == null || !g.Enabled || !g.IsWildcard) continue;
            if (!string.IsNullOrEmpty(g.Chord)) continue;
            if (g.Kind != "stroke" || g.HasSteps) continue;
            if (!string.IsNullOrEmpty(g.AppPath)) continue;
            if (GestureButtons.ToVk(g.Button) != vk) continue;
            return g;      // 结算也是取第一条（wild[0]）
        }
        return null;
    }
}
