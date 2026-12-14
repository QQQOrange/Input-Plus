using InputPlus.Core;
using InputPlus.Core.Input;

namespace InputPlus.UI;

/// <summary>
/// <see cref="AppHost"/> 对 <see cref="IMacrosHost"/> 的接线（TD-06，v1.9.31）。
///
/// 两件事需要显式实现，其余八个成员靠隐式匹配就够了：
///   · <c>Engine</c> —— 宿主上的类型是 <see cref="HotkeyEngine"/>，接口上要的是
///     <see cref="IMacroEngineProbe"/>。**C# 的接口属性没有协变**，所以
///     `HotkeyEngine Engine` 不会自动满足 `IMacroEngineProbe Engine`，
///     必须显式转一次（一次装箱都没有，就是引用转换）。
///   · <c>Playback</c> —— 播放器住在 `Context.MacroPlayer` 里，宿主本身没这个成员名。
///
/// 生产行为一个字没变：这两个属性只是换个类型指针指过去。
/// </summary>
public sealed partial class AppHost
{
    IMacroEngineProbe IMacrosHost.Engine => Engine;

    IMacroPlayback IMacrosHost.Playback => Context.MacroPlayer;
}
