using System;

namespace InputPlus.UI.Windows;

/// <summary>
/// 网格页这一次是**怎么被打开的** —— 三个开关决定三件不同的事。
///
/// ## 为什么要有这个类型
///
/// 网格页原来只有一个来处（横条右端那颗 <c>≡</c>），于是"是不是从横条打开的"
/// 这件事被写死在代码里：一定 acquire 抑制位、一定贴横条、一定先看默认页。
/// 现在它多了一个来处（动作 <c>gridPage</c>，可以绑到任意按键），三件事就都必须
/// 分开判 —— 判错的后果是显性的：横条被永久钉住、窗口停在 NaN 上、或者
/// 用户明明指定了页却看到另一页。
///
/// 用一个小对象而不是三个 <c>bool</c> 参数：调用点写
/// <c>new BarGridWindow(host, "", null, GridLaunch.AtCursor)</c> 时，
/// 读的人不用去数第几个参数是什么意思。
/// </summary>
internal sealed class GridLaunch
{
    private GridLaunch(bool standalone, string? page)
    {
        Standalone = standalone;
        Page = page;
    }

    /// <summary>
    /// 从横条打开（<c>≡</c>）。
    /// <b>只有这一种</b>会 acquire 横条的抑制位、贴横条定位。
    /// </summary>
    internal static GridLaunch FromBar { get; } = new(false, null);

    /// <summary>独立打开（动作 / 快捷键）：贴鼠标、不碰横条。</summary>
    internal static GridLaunch AtCursor { get; } = new(true, null);

    /// <summary>独立打开并先看指定的一页（设置页的「预览」走这条）。</summary>
    internal static GridLaunch ForPage(string? page) => new(true, page);

    /// <summary>
    /// 是不是独立弹层。true = 不 acquire 横条抑制位、定位贴鼠标、
    /// 默认落在「格子」那一屏（而不是「我的页」竖列表）。
    /// </summary>
    internal bool Standalone { get; }

    /// <summary>指定先看哪一页（空 / null = 走按应用绑定 → 默认页那条链）。</summary>
    internal string? Page { get; }

    /// <summary>
    /// 要不要 acquire 横条的抑制位（<c>BarGridWindow</c> 构造末尾据它决定）。
    ///
    /// 单独做成一个属性而不是在窗口里写 <c>if (!_launch.Standalone)</c>：
    /// 这样"哪一档会 hold"是一个能被自检断言的**值**，而不是一段读代码才知道的分支。
    /// </summary>
    internal bool HoldsBar => !Standalone;
}
