using System;
using System.Threading;

namespace InputPlus.Core.Input;

/// <summary>
/// 「有弹出物正在独占键鼠」的进程级闸门（目前只有附加菜单用它）。
///
/// ## 为什么必须有它
///
/// 附加菜单最常见的唤出方式是在**层里**按一颗键（例如按住 Caps，再按层里绑的
/// 「附加菜单」）。菜单弹出来时，触发键往往还按着 —— 也就是 <c>_layerActive == true</c>。
/// 而层的语义是「按住触发键 = 键盘鼠标全交给这一层」：
///   · 层里没绑定的键**一律吞掉**（<c>HotkeyEngine.Bindings.cs</c> 的注释写得很清楚）；
///   · 原生模式下这张表还会被推给 iphook，连 C# 都看不到。
///
/// 于是菜单一出来就**点不动、按不动**：星标/行/卡片外全是"点了没反应"，
/// Esc/↑↓/回车/数字键也进不来。用户看到的就是"启用了附加菜单之后键鼠有时失灵"，
/// 而"有时"正好对应"这次是从层里唤出的"。
///
/// 闸门打开期间，引擎把层**暂停**（不是退出）：层内绑定从原生吞键表里摘掉、
/// 引擎自己也不再吞任何键，只继续处理触发键本身的按下/抬起（否则触发键会话
/// 永远收不了尾）。菜单关掉就恢复 —— 用户还按着 Caps 的话，层照常可用。
///
/// ## 规矩
/// · 这里只放**开关和计数**，不碰 WPF、不碰 IO —— 引擎在钩子回调里每键读一次；
/// · 进出必须配对（<see cref="Enter"/>/<see cref="Exit"/>），计数保证嵌套也不会提前放行；
/// · 变化时抬一次 <see cref="Changed"/>，引擎据此重推原生吞键表。
/// </summary>
public static class PopupInputGate
{
    private static int _depth;

    /// <summary>现在有弹出物在独占键鼠。</summary>
    public static bool IsOpen => Volatile.Read(ref _depth) > 0;

    /// <summary>当前嵌套层数（诊断/自检用）。</summary>
    public static int Depth => Volatile.Read(ref _depth);

    /// <summary>开关状态变化（true = 进入独占）。在调用 Enter/Exit 的线程上同步触发。</summary>
    public static event Action<bool>? Changed;

    /// <summary>进入独占。与 <see cref="Exit"/> 成对调用。</summary>
    public static void Enter()
    {
        if (Interlocked.Increment(ref _depth) != 1) return;
        Raise(true);
    }

    /// <summary>退出独占。多减一次不会把计数压成负数。</summary>
    public static void Exit()
    {
        if (Interlocked.Decrement(ref _depth) > 0) return;
        Interlocked.Exchange(ref _depth, 0);
        Raise(false);
    }

    /// <summary>无条件清空（出错兜底 / 退出程序时用）。</summary>
    public static void Reset()
    {
        if (Interlocked.Exchange(ref _depth, 0) == 0) return;
        Raise(false);
    }

    private static void Raise(bool open)
    {
        try { Changed?.Invoke(open); }
        catch (Exception ex) { CoreLog.Swallow(ex, "弹出物独占键鼠：通知引擎"); }
    }
}
