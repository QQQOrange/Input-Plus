using System;
using InputPlus.Core;
using InputPlus.Core.Actions;
using InputPlus.Core.Input;
using InputPlus.Core.Macro;
using InputPlus.Core.Settings;

namespace InputPlus.UI;

/// <summary>
/// 宏动作面板（<see cref="Views.MacrosView"/>）真正需要宿主做的**那几件事**。
///
/// ## 为什么要有这个窄接口（TD-06，v1.9.31）
///
/// 这个面板有两条铁律：
///   ① 写配置的处理器第一行必须 `SelectedStepOrNull()`（`_suppress` 期间返回 null）；
///   ② 切分类**绝不**写 `step.ActionId`。
/// 这两条一旦破，用户看到的是"我只是点开别的分类看了看，步骤里的动作就被换成第一条了"。
/// 按键映射页历史上踩过一次，代价是"看了看就改了配置"。
///
/// 但这两条一直**测不了**：`MacrosView.Initialize(AppHost)` 的参数是宿主正体，
/// 构造它会起钩子、读设置、连 Qbar —— 自检里造不出替身。而在没有宿主时
/// `SelectedStepOrNull()` 恒为 null，所有写配置的处理器都提前 return，断言等于测空气。
///
/// 所以把依赖收窄成这个接口：`AppHost` 实现它（生产行为一个字没变），
/// 自检造一个内存替身就能真的跑"点切分类 → ActionId 不变"这条断言。
///
/// ## 边界
///
/// 只收"编辑一个宏"需要的东西。**不收** Shell / 托盘 / 同步 / 手势 ——
/// 那些是别的页面的宿主能力，混进来就等于把 `AppHost` 换个名字。
/// </summary>
internal interface IMacrosHost
{
    /// <summary>配置（宏列表、固定延迟都从这里取）。</summary>
    AppSettings Settings { get; }

    /// <summary>动作表（分类与功能的唯一来源）。</summary>
    ActionCatalog Actions { get; }

    /// <summary>落盘。</summary>
    void SaveSettings();

    /// <summary>给用户一句提示（提示条 / 状态栏由宿主决定，面板不该知道长什么样）。</summary>
    void Notify(string message);

    /// <summary>动作表变了（加了宏、删了宏）之后重建它。</summary>
    void RebuildActions();

    /// <summary>录制器归宿主所有：页面会被缓存复用，挂在页面上会在切页时丢。</summary>
    MacroRecorder MacroRecorder { get; }

    /// <summary>换一个录制器（或清空）。</summary>
    void SetMacroRecorder(MacroRecorder? recorder);

    /// <summary>
    /// 引擎的**只读体检**能力。这一块只被"钩子体检"面板读，但它必须在接口里：
    /// 不放进来的话 `_host` 就还得是 `AppHost`，自检仍然造不出替身。
    /// </summary>
    IMacroEngineProbe Engine { get; }

    /// <summary>播放能力。播放器归宿主（它要跨页面、跨宏活着）。</summary>
    IMacroPlayback Playback { get; }
}
