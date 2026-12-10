using System;
using System.Collections.Generic;

namespace InputPlus.Core.Bar;

/// <summary>
/// 「最近使用」的**唯一投影**：把 <see cref="BarSettings.Recent"/> 那份名字列表
/// 变成一串可显示的 <see cref="BarEngineItem"/>。
///
/// ## 为什么必须抽成方法，而不是两处各写一遍循环
///
/// PRD P0-4 要求"面板最上面那一栏的顺序与横条右键**完全一致**，且用的是同一份数据"。
/// 两份循环即使今天写得一字不差，下次改一处（比如"要不要跳过分隔线"）就会分叉，
/// 而分叉的表象是"面板里第一个是百度，右键里第一个是 Google" —— 用户看不出是谁错了，
/// 只知道这东西不可信。共用同一个方法之后，"同一份"是结构性成立的，不靠约定。
///
/// ## 三条投影规则
///
/// <list type="number">
///   <item><b>保序</b>：<c>Recent</c> 里最新的在最前面，投影后顺序不变；</item>
///   <item><b>跳过解析不到的</b>：配置里可能留着已经被删掉的引擎名（数据表换过一版
///         就会这样）。跳过而不是抛 —— 一条坏名字不该让整栏消失；</item>
///   <item><b>跳过分隔线</b>：<c>|</c> 是横条上的布局成员，不是引擎，
///         放进"最近使用"就是个点不动的空格子。</item>
/// </list>
/// </summary>
public static class BarRecent
{
    /// <summary>
    /// 把 <see cref="BarSettings.Recent"/> 投影成可显示的条目：保持顺序、
    /// 跳过解析不到的名字与分隔线、截断到 <paramref name="max"/> 条。
    ///
    /// 横条右键与面板「最近使用」**必须**都调这一个方法
    /// （见 <c>SelectionBarWindow.ShowRecent</c> 与 <c>BarGridWindow.BuildSource</c>）。
    /// </summary>
    /// <param name="bar">
    /// 配置对象。为 <c>null</c> 时返回空列表（自检 / 演示里没有配置是正常情况，不抛）。
    /// </param>
    /// <param name="max">
    /// 最多几条。<c>0</c> = 用 <see cref="BarSettings.RecentMax"/>（并夹到 1~20）。
    /// </param>
    public static List<BarEngineItem> For(BarSettings? bar, int max = 0)
    {
        var result = new List<BarEngineItem>();
        if (bar?.Recent == null) return result;

        /* 上限的两个来源必须走同一条夹取：RecentMax 允许被手改 settings.json 写坏
         * （0 / 99999），夹取只在 EnsureDefaults 里做过一次，这里再兜一次 ——
         * 面板可能在 EnsureDefaults 之前就被打开（出图取证那条路）。 */
        int limit = max > 0 ? max : Math.Clamp(bar.RecentMax <= 0 ? 6 : bar.RecentMax, 1, 20);
        if (limit <= 0) return result;

        foreach (string name in bar.Recent)
        {
            if (result.Count >= limit) break;
            if (string.IsNullOrEmpty(name)) continue;
            if (BarCatalog.IsSeparatorName(name)) continue;

            BarEngineItem? item = BarCatalog.Find(name);
            if (item == null) continue;
            if (BarCatalog.IsSeparator(item)) continue;

            result.Add(item);
        }
        return result;
    }
}
