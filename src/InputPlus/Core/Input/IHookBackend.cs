using System;
using System.Threading;
using InputPlus.Core.Interop;
using static InputPlus.Core.Interop.NativeMethods;

namespace InputPlus.Core.Input;

/// <summary>
/// 一条**键盘钩子拓扑**的生命周期所有者。
///
/// ## 为什么要有它（这条技术债的根因）
///
/// <see cref="KeyboardHook"/> 一个类里跑三种互斥的钩子拓扑：
///   ① 原生 `iphook.dll`（Rust 低级键盘钩子，默认路径）；
///   ② 托管专用线程（自己 `SetWindowsHookEx` + 消息泵）；
///   ③ `CLP_HOOK_UI_THREAD` 界面线程实验路（钩子装在 WPF 界面线程上）。
///
/// 三种拓扑原先共用 `_running` / `_threadId` / `_hook` 四个字段。后果不是"代码难看"，
/// 而是**任何一处新写的 `_running = ...` 都可能跨拓扑生效**：旧拓扑的收尾线程把
/// 新一代的 `_running` 清掉，新钩子句柄还在、界面全绿、一个键都收不到，只能重启。
/// 上一轮给"线程代次""泵代次"各加了一道闸（<c>ShouldClearLifecycle</c> / <c>_pumpGen</c>），
/// 那是对症的**止血**；根因是字段共享。这里把"跑起来的那一份状态"整体搬进独立对象：
/// 每个 backend 实例**只拥有自己那份** <c>Running</c> / <c>Tid</c> / <c>Hook</c> / <c>Carrier</c>，
/// 于是"旧代打死新代"在结构上不再可能 —— 旧代写的是它自己那个对象的字段。
///
/// ⚠ 代次闸**不删**，与 backend 拆分共存：它管"同一条 backend 内两代线程"，
/// backend 管"两条拓扑之间"。两层都要有。
///
/// ## 分工
///
/// * backend 只负责：装/卸、线程/泵、代次、以及**它自己那份**生命周期字段；
/// * <see cref="KeyboardHook"/> 负责：选一个 backend、转发对外语义
///   （`Start` / `Stop` / `Rearm` / 看门狗 / `Ping`）以及**鼠标钩子**
///   （鼠标钩子永远由 C# 装，不属于 backend）。
///
/// 鼠标钩子句柄仍然归 <see cref="KeyboardHook"/>（`_mouseHook`）——
/// 装它的**线程**在 backend 里，但句柄本身、`MouseSelfProbe`、`MouseCallbackCore` 的
/// `CallNextHookEx(_mouseHook, …)` 全在宿主，所以 backend 只通过
/// <see cref="IHookBackendHost.InstallMouseHook"/> 这类入口间接碰它。
/// </summary>
internal interface IHookBackend
{
    /// <summary>装钩子（含起线程 / 起泵）。返回 false = 这条路走不通，调用方换下一套拓扑。</summary>
    bool Install();

    /// <summary>卸钩子（含停线程 / 停泵 / 释放原生引用）。幂等。</summary>
    void Uninstall();

    /// <summary>
    /// 句柄在 **且** 这份拓扑的执行体还在。
    ///
    /// 原生那条的执行体是泵线程（<see cref="NativeBackend.PumpAlive"/>）；
    /// 托管/界面那条是"装钩子的线程还活着"。
    ///
    /// ⚠ `KeyboardHook.IsRunning` / `HookInstalled` 的**既有语义不含泵**
    /// （1.9.18 立过这条：泵只由 `Ping` 判），所以那两个属性走
    /// <see cref="HandleInstalled"/> 而不是这里。把两者混起来会让"泵死了"
    /// 从 `Ping` 的独家判据扩散到所有诊断输出，改坏别处的判断。
    /// </summary>
    bool IsAlive { get; }

    /// <summary>装钩子的那条线程；0 = 没有（原生模式是鼠标钩子线程，见实现）。</summary>
    uint ThreadId { get; }

    // ── 拆分所需的显式出口 ────────────────────────────────────────────────
    // 下面几项都不是新能力，只是把散在 KeyboardHook 里的既有语义搬到"知道答案的那一侧"。

    /// <summary>拓扑名（日志/自检用）。</summary>
    string Name { get; }

    /// <summary>"意愿"标志：`Start` 已经生效、`Stop` 还没叫停。等价于拆分前的 `_running`。</summary>
    bool IsStarted { get; }

    /// <summary>
    /// 只问句柄：`KeyboardHook.IsRunning` / `HookInstalled` 的既有语义靠它
    /// （原生模式下它们读 `NativeHook.IsActive`，C# 模式下读键盘钩子句柄）。
    /// </summary>
    bool HandleInstalled { get; }

    /// <summary>键盘钩子句柄（原生模式恒 0）。`HookCallback` 的 `CallNextHookEx` 要用。</summary>
    IntPtr HookHandle { get; }

    /// <summary>这条 backend 的载体线程（"新一代等旧一代退干净"、`ThreadState` 用）。</summary>
    Thread? CarrierThread { get; }

    /// <summary>把重装请求投给**装钩子的那条线程**（必须同线程重装，否则装出没有泵的空壳）。</summary>
    bool PostRearm();

    /// <summary>就地重装（**先装新的再卸旧的**，没有全放行空窗）。必须在载体线程上调用。</summary>
    void Rearm();
}

/// <summary>
/// backend 需要宿主（<see cref="KeyboardHook"/>）代劳的那几件事。
///
/// 为什么不让 backend 直接调：鼠标钩子的**句柄与回调**都归宿主（`_mouseProc` / `_mouseHook`），
/// `Rearmed` 事件与按键计数也在宿主。backend 只描述"要在当前线程上装/卸鼠标钩子"，
/// 具体怎么写那个字段由宿主决定 —— 这样 `_mouseHook` 的归属一个字都没变。
/// </summary>
internal interface IHookBackendHost
{
    /// <summary>键盘低级钩子回调（必须由宿主持有引用，否则会被 GC 回收导致回调随机失灵）。</summary>
    NativeMethods.HookProc KeyboardProc { get; }

    /// <summary>`CLP_NO_MOUSE_HOOK=1` 等开关是否压制了鼠标钩子。</summary>
    bool MouseHookSuppressed { get; }

    /// <summary>鼠标钩子句柄此刻是否非零。</summary>
    bool MouseHookInstalled { get; }

    /// <summary>在**调用线程**上装鼠标钩子，写回宿主的 `_mouseHook`，返回句柄（0 = 没装）。</summary>
    IntPtr InstallMouseHook();

    /// <summary>先装新的鼠标钩子、再卸旧的（无空窗），返回新句柄（0 = 没装成）。</summary>
    IntPtr ReinstallMouseHook();

    /// <summary>卸掉指定鼠标钩子句柄；若它仍是宿主的当前句柄则一并清空。</summary>
    void UninstallMouseHook(IntPtr hook);

    /// <summary>重装之后通知上层把按键状态表清一遍（<see cref="KeyboardHook.Rearmed"/>）。</summary>
    void RaiseRearmed();

    /// <summary>应答一次 <c>WM_APP_PING</c> 探活。</summary>
    void AckPing();

    /// <summary>
    /// 原生泵取到一条事件时的交付口：计数、trace、回调打点、`KeyEvent`、`KeySeen`
    /// 全在宿主里（它们共用同一个 `_keyEvents` 与 `_callbackStartedTick`）。
    /// </summary>
    void DeliverNativeEvent(NativeHook.HookEvent e);

    /// <summary>记一次钩子安装/重装失败（`LastErrorTime` + 中文错误日志）。</summary>
    void MarkHookError(string what, int win32Error);

    /// <summary>宿主累计交付给引擎的原生按键数（泵重建日志要对账）。</summary>
    long DeliveredKeyCount { get; }
}
