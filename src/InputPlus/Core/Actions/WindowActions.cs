using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using InputPlus.Core.Input;
using InputPlus.Core.Settings;
using InputPlus.Core.Text;
using InputPlus.Core.Windows;
using static InputPlus.Core.Interop.NativeMethods;

namespace InputPlus.Core.Actions;

public sealed class WindowActions
{
    private IntPtr Target => WindowService.Foreground;

    public bool ToggleTopmost()
    {
        WindowService.ToggleTopmost(Target);
        return true;
    }

    public bool CycleOpacity()
    {
        byte a = WindowService.NextOpacity(Target);
        return true;
    }

    public bool Minimize() { WindowService.Minimize(Target); return true; }
    public bool ToggleMaximize() { WindowService.ToggleMaximize(Target); return true; }

    /// <summary>
    /// 只最大化，**已经是最大化就什么都不做**（幂等）。
    ///
    /// 为什么要和 <see cref="ToggleMaximize"/> 分开：切换语义在"误触"时是灾难。
    /// 2026-11-30 现场：用户的手势表里有 WGestures 导入的「↗ 最大化」，
    /// 而右上角起手画任何带点上斜的笔画都容易被认成 ↗ —— 于是他只是想画别的手势，
    /// 已经最大化的窗口就被"切换"回普通窗口了。他要的动作是"把它最大化"，
    /// 已经最大化时正确的结果是**不动**，而不是反向。
    /// </summary>
    public bool Maximize() { WindowService.MaximizeOnly(Target); return true; }

    public bool Close() { WindowService.Close(Target); return true; }
    public bool Center() { WindowService.Center(Target); return true; }
    public bool Snap(SnapSide side) { WindowService.Snap(Target, side); return true; }
    public bool SendToBottom() { WindowService.SendToBottom(Target); return true; }
    public bool CycleSameApp(bool backward) => WindowService.CycleSameApp(backward);
    public bool ActivateDirectional(string dir) => WindowService.ActivateDirectional(dir);
}