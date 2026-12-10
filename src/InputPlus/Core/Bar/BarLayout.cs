using System;

namespace InputPlus.Core.Bar;

/// <summary>
/// 横条的"格子账"：视觉上一共几个格子。
///
/// 为什么单独一个类、而不是在窗口里写 <c>_items.Count + 1</c>：
/// 右端那个 <c>≡</c> 按钮**不占 <see cref="BarSettings.Items"/> 的名额**
/// （它不在配置里、勾不到、也无法被拖走），但视觉上又确实是一个格子。
/// 自检要能离线断言"10 个引擎 → 11 个格子"，所以这个加法必须是可调用的函数，
/// 而不是散在窗口里的一句话 —— 散着写的话，哪天有人把 ≡ 塞进 Items 也测不出来。
/// </summary>
internal static class BarLayout
{
    /// <summary>
    /// 固定钉在右端的非配置格子数。v1 只有一个 <c>≡</c>；
    /// 以后要加"更多"按钮时改这里，自检的数字会跟着一起变（这是故意的）。
    /// </summary>
    internal const int TrailingCells = 1;

    /// <summary>视觉格子数 = 配置条目数 + 尾部固定格。</summary>
    internal static int CellCount(int itemCount) => Math.Max(0, itemCount) + TrailingCells;
}
