using static InputPlus.Core.Interop.NativeMethods;

namespace InputPlus.Core.Input;

/// <summary>
/// Qbar 两个「输入法」开关的执行口：**读**输入法的中/英态，以及**只按一下 Shift**。
///
/// ## 为什么需要它（2026-12-01）
///
/// 用户报「面板打开时切到英文输入」「认出引擎后切回中文」两个勾选项都失效。
/// 日志证明 Qbar 确实在那一刻发了 `[注入#3] shift↓ shift↑`，代码路径是通的 ——
/// 问题在于**按得对不对、有没有人告诉它按没按上**：
///
///   · 面板刚 Show 出来那一刻常常**还不是前台窗口**，那一按落到用户刚才在用的
///     程序上：人家的输入法被切了，面板自己还是中文 —— 而旧代码按完就把
///     "已完成"记死了，之后再也不会重试（`_imeShiftedEnglish` 一次性标记）。
///   · 输入法切换是**异步**的，按完立刻读还是老值，旧代码根本不读。
///
/// 所以这里只做两件不会搞坏东西的事：
///   1. <see cref="Read"/>：纯读。IMM32 的 conversion status 在本机能忠实反映
///      "字母会不会被拼成候选"（实测：中文 0x1 / 英文 0x0，与打出来的字一致）。
///      读不到（TSF 输入法没有 IMM 上下文）就返回 <see cref="State.Unknown"/>，
///      调用方按"按一次就收手"处理，绝不瞎连按。
///   2. <see cref="TapShift"/>：就是按一下 Shift —— 输入法自己的中/英切换键，
///      搜索框/搜狗/微软拼音默认都认。**不换布局、不改转换模式**，
///      与 Core/Input/ImeGuard.cs 定下的边界一致。
///
/// 顺带一条：`ImmSetConversionStatus` 实测对搜狗**返回成功但毫无效果**
/// （写 0 之后照样拼出候选），所以这里不碰它 —— 那条路是假的。
/// </summary>
internal static class ImeSwitch
{
    /// <summary>Shift 的虚拟键码。</summary>
    private const int VkShift = 0x10;

    /// <summary>IMM32 的「母语输入态」位：置位 = 中文这类会拼候选的状态。</summary>
    private const uint ImeCmodeNative = 0x0001;

    /// <summary>输入法此刻的中/英态。</summary>
    internal enum State
    {
        /// <summary>读不到：句柄无效，或者这个窗口用的是没有 IMM 上下文的 TSF 输入法。</summary>
        Unknown,
        /// <summary>母语态：字母会被拼成候选（中文/日文/韩文）。</summary>
        Chinese,
        /// <summary>字母直出（英文/半角）。</summary>
        English,
    }

    /// <summary>
    /// 读这个窗口当前的输入法态。**只读**，不激活布局、不改转换模式。
    ///
    /// 传的句柄要是**输入框所在的顶层窗口**（WPF 里就是 HwndSource 的 hwnd），
    /// 鼠标 / 别的进程的窗口读出来都是 Unknown，别拿它当"全局输入法状态"。
    /// </summary>
    internal static State Read(IntPtr hwnd)
    {
        if (hwnd == IntPtr.Zero) return State.Unknown;

        IntPtr imc = IntPtr.Zero;
        try
        {
            imc = ImmGetContext(hwnd);
            if (imc == IntPtr.Zero) return State.Unknown;      // TSF 输入法：没有 IMM 上下文
            if (!ImmGetConversionStatus(imc, out uint conversion, out _)) return State.Unknown;
            return (conversion & ImeCmodeNative) != 0 ? State.Chinese : State.English;
        }
        catch
        {
            return State.Unknown;
        }
        finally
        {
            if (imc != IntPtr.Zero)
            {
                try { ImmReleaseContext(hwnd, imc); } catch { /* 释放失败不影响判定 */ }
            }
        }
    }

    /// <summary>
    /// 按一下 Shift（按下 + 抬起），切给**当前前台窗口**的输入法。
    ///
    /// 调用方必须先确认面板自己是前台（<see cref="InputPlus.Core.Windows.WindowService.ForegroundIs"/>），
    /// 否则这一按会切到别人身上 —— 那正是 v1.7.60~62 失效的现场。
    /// 返回 false 表示注入通道明确失败（启动静默期 / SendInput 被挡）。
    /// </summary>
    internal static bool TapShift()
    {
        try
        {
            if (InputSender.SendingMuted)
            {
                /* 启动头两秒不许注入（AppHost 的物理保险）。这时候按了也发不出去，
                 * 直接说清楚，别让调用方以为"按过了、失败的是输入法"。
                 * 节流：静默期内连按几次 Shift 会连刷十几条，这里只留第一条。 */
                CoreLog.WarnOnce("输入法切换被静默期拦住", "[Qbar] 输入法：启动静默期里不注入 Shift，这一次跳过");
                return false;
            }
            InputSender.Tap(VkShift);
            return true;
        }
        catch (Exception ex)
        {
            /* 以前这里是光秃秃的 catch：现场只看到「注入=False」，
             * 却不知道为什么 —— 注入链路的异常必须留证据。 */
            CoreLog.Warn("[Qbar] 输入法：按 Shift 失败 —— " + ex.GetType().Name + "：" + ex.Message);
            return false;
        }
    }

    /// <summary>日志用的一行描述。</summary>
    internal static string Describe(State state) => state switch
    {
        State.Chinese => "中文",
        State.English => "英文",
        _ => "读不到",
    };
}
