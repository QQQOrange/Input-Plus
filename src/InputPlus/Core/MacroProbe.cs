using System;
using InputPlus.Core.Input;
using InputPlus.Core.Macro;
using InputPlus.Core.Settings;

namespace InputPlus.Core;

/// <summary>
/// 引擎体检 + 播放的**读**接口（<see cref="HotkeyEngine"/> 实现）。
///
/// ## 为什么放在 Core 而不是 UI
///
/// 这两个接口是 `HotkeyEngine` / `MacroPlayer` 要**实现**的，而它们是 Core 里的类。
/// 放在 `InputPlus.UI` 会让 Core 反过来依赖 UI（分层倒挂，而且以后把 Core 抽成
/// 独立程序集就编不过）。所以：**能力契约放 Core，宿主契约（`IMacrosHost`）放 UI**。
///
/// 成员签名刻意与 `HotkeyEngine` 上已有的公开成员逐个对齐 —— 这样
/// `MacrosView` 里那一批 `_host.Engine.Xxx` 一个字符都不用改，
/// 而自检替身只要返回常量就能让整页构造起来。
/// </summary>
public interface IMacroEngineProbe
{
    /// <summary>钩子还活着（句柄在 + 收到键）。</summary>
    bool IsHookAlive { get; }

    /// <summary>累计收到的按键事件数。</summary>
    long KeyEventCount { get; }

    /// <summary>原生泵跳了几拍。</summary>
    long HookPumpBeats { get; }

    /// <summary>原生泵还在。</summary>
    bool HookPumpAlive { get; }

    /// <summary>原生模式下收到的按键数。</summary>
    long HookNativeEventCount { get; }

    /// <summary>引擎是否启用。</summary>
    bool Enabled { get; }

    /// <summary>当前走的是不是原生钩子。</summary>
    bool HookNativeMode { get; }

    /// <summary>泵停了的话，给用户看的一句话。</summary>
    string HookPumpStalledText { get; }

    /// <summary>引擎自己挂着的录制器（面板用它判断"录制器到底挂上去没有"）。</summary>
    MacroRecorder? MacroRecorder { get; }

    /// <summary>重启钩子。</summary>
    void RestartHook();

    /// <summary>ping 一次钩子（超时算没活）。</summary>
    bool PingHook(int timeoutMs);

    /// <summary>确保泵在跑；返回是否新建了。</summary>
    bool EnsureHookPump(string why);
}

/// <summary>
/// 宏播放的**窄**接口（<see cref="MacroPlayer"/> 实现）。
///
/// 只暴露面板真正用的三样：能不能播、播失败的原因、叫停。
/// 播放进度 / 当前步骤那些属于播放器自己的 UI，面板不看。
/// </summary>
public interface IMacroPlayback
{
    /// <summary>上一次播放失败的原因（成功后清空）。</summary>
    string? LastError { get; }

    /// <summary>播放一个宏；播不了返回 false 并写 <see cref="LastError"/>。</summary>
    bool TryPlay(Settings.Macro macro, int? repeatOverride, Action? onCompleted);

    /// <summary>正在播。</summary>
    bool IsPlaying { get; }

    /// <summary>播到第几步（-1 = 还没开始）。面板靠它高亮当前步骤。</summary>
    int CurrentStep { get; }

    /// <summary>叫停正在播的宏（切换/删除宏、离开页面时用）。</summary>
    void Cancel();
}
