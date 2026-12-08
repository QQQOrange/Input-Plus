using System.Runtime.InteropServices;
using InputPlus.Core;
using InputPlus.Core.FileDialog;
using InputPlus.Core.Input;

namespace InputPlus.Core.FileDialog;

/// <summary>
/// 抢键盘的阶梯（见 FILE-DIALOG-BAR.md 6.4）。
///
/// 背景：本程序不是前台进程，Windows 默认拒绝后台进程 SetForegroundWindow。
/// 四级降级分别是：直接抢 → AttachThreadInput 后抢 → 模拟一次 Alt 解锁前台限制后抢
/// → 临时低级键盘钩子把字符重定向进浮层。全部失败就放弃本次显示，只写日志。
///
/// **判据是"焦点在不在我这里"，不是"我是不是前台窗口"**（1.7.108）。
/// 这两件事会分家：浮层是对话框的 owned window 时，SetForegroundWindow 往往只把激活
/// 带到 owner 链上，`GetForegroundWindow()` 返回浮层，键盘焦点却仍留在对话框线程的
/// 输入队列里 —— 用户看到的就是"前台明明是这个搜索栏，打出来的字全进了下面的文件名框"。
/// 所以每一级都要把三件事一起做（前台窗口 / 线程激活窗口 / 输入队列焦点），
/// 再复核**两个条件**：前台窗口属于本线程 + 本线程的 `hwndFocus` 是浮层。
/// 两个都成立，键才会真的落在这里；少任何一个都是"看起来成功、字进了对话框"。
/// </summary>
internal static class DialogFocusLadder
{
    internal enum Result
    {
        Foreground = 1,
        AttachThreadInput = 2,
        AltTap = 3,
        NeedsKeyboardHook = 4,
        Failed = 5,
    }

    /// <summary>尝试让浮层拿到键盘。返回 <see cref="Result.NeedsKeyboardHook"/> 时由调用方决定装不装钩子。</summary>
    public static Result TryTakeKeyboard(nint barHwnd, out string detail)
    {
        detail = "";
        if (barHwnd == 0)
        {
            detail = "浮层句柄为空";
            return Result.Failed;
        }

        DialogNative.ShowWindow(barHwnd, DialogNative.SW_SHOWNOACTIVATE);

        /* ① 直接抢前台 + 设焦点。 */
        if (TryForegroundAndFocus(barHwnd, out detail))
            return Result.Foreground;

        /* ② 附到当前前台线程再抢：这是 Windows 文档里"跨进程把焦点交过去"的标准做法。
         *    只 SetForegroundWindow 不 attach 的话，焦点会继续留在原线程的队列里。 */
        nint foreground = DialogNative.GetForegroundWindow();
        uint foregroundThread = foreground != 0
            ? DialogNative.GetWindowThreadProcessId(foreground, out _)
            : 0;
        uint selfThread = DialogNative.GetCurrentThreadId();
        bool attached = false;
        try
        {
            if (foregroundThread != 0 && foregroundThread != selfThread)
                attached = DialogNative.AttachThreadInput(foregroundThread, selfThread, true);

            if (TryForegroundAndFocus(barHwnd, out detail))
            {
                detail = attached
                    ? "AttachThreadInput + SetForegroundWindow + SetFocus（焦点已复核）"
                    : "AttachThreadInput 失败后仍拿到前台与焦点";
                return Result.AttachThreadInput;
            }
        }
        catch (Exception ex)
        {
            /* 这一级里的 P/Invoke 出任何问题（入口点解析失败、attach 被拒）都只许降级，
             * 不许把异常扔给调用方 —— 调用方一炸，整条浮层就不显示了，
             * 用户看到的是"这功能有时候有、有时候没有"，而真正的原因留在日志里。 */
            CoreLog.Swallow(ex, "焦点阶梯第 2 级（AttachThreadInput）");
            detail = "第 2 级异常：" + ex.GetType().Name;
        }
        finally
        {
            if (attached)
            {
                try { DialogNative.AttachThreadInput(foregroundThread, selfThread, false); }
                catch (Exception ex) { CoreLog.Swallow(ex, "焦点阶梯 detach 输入队列"); }
            }
        }

        /* 模拟一次 Alt 按下抬起：系统看到"用户刚操作过键盘"，会临时放开前台限制。
         * 这是 Listary 同款做法，不改任何系统设置。 */
        try
        {
            InputSender.Tap(VK.Menu);
            Thread.Sleep(30);
            if (TryForegroundAndFocus(barHwnd, out detail))
            {
                detail = "模拟 Alt 后 SetForegroundWindow + SetFocus（焦点已复核）";
                return Result.AltTap;
            }
        }
        catch (Exception ex)
        {
            CoreLog.Swallow(ex, "模拟 Alt 抢前台");
        }

        /* 到这一步把"我们看到了什么"写清楚：前台是谁、焦点在哪个窗口。
         * 排查"字进了文件名框"这类问题时，这两行是唯一能自证的信息。 */
        nint fgNow = DialogNative.GetForegroundWindow();
        nint focusNow = DialogNative.FocusOfThread(selfThread);
        detail = $"三级都没拿到焦点（前台 0x{fgNow:X} class={DialogNative.ClassOf(fgNow)}，"
                 + $"本线程焦点 0x{focusNow:X}，前台线程 {foregroundThread}）";
        return Result.NeedsKeyboardHook;
    }

    /// <summary>
    /// 抢前台 **并且** 把键盘焦点真的设到浮层上。两步都成立才算成功。
    ///
    /// 为什么必须 SetFocus：`SetForegroundWindow` 只改"谁是前台窗口"，
    /// 键盘焦点属于**线程输入队列**里的某个窗口。前台换过来了、焦点没跟过来，
    /// 结果就是"浮层是前台，字却打在对话框里"（用户 2026-12-08 第二次报的现象）。
    /// </summary>
    private static bool TryForegroundAndFocus(nint barHwnd, out string why)
    {
        why = "";
        try
        {
            DialogNative.SetForegroundWindow(barHwnd);
            /* 三个一起做才算"把键盘拿过来"：
             *   前台窗口（全局） / 激活窗口（本线程） / 焦点窗口（输入队列）。
             * 只做第一个就是用户看到的现象：浮层是前台，字打在对话框里。 */
            DialogNative.SetActiveWindow(barHwnd);
            DialogNative.SetFocus(barHwnd);

            for (int i = 0; i < 8; i++)
            {
                if (FocusIsOurs(barHwnd))
                {
                    why = "SetForegroundWindow + SetActiveWindow + SetFocus（焦点已复核）";
                    return true;
                }
                Thread.Sleep(10);
                DialogNative.SetFocus(barHwnd);
            }
        }
        catch (Exception ex)
        {
            CoreLog.Swallow(ex, "SetForegroundWindow/SetFocus");
        }
        return false;
    }

    /// <summary>浮层（或它的子窗口）现在是否真的持有键盘焦点。</summary>
    internal static bool FocusIsOurs(nint barHwnd)
    {
        if (barHwnd == 0) return false;
        uint tid = DialogNative.GetCurrentThreadId();

        /* **两个条件缺一不可**：
         *   ① 前台窗口属于本线程 —— 决定"键盘被送进哪个输入队列"；
         *   ② 本队列的 hwndFocus 是浮层 —— 决定"队列里谁收键"。
         *
         * 只查 ② 会重犯同一个错：`SetFocus` 只改**本队列**，队列本身不在前台时
         * hwndFocus 明明是我们、键盘却全归前台线程 —— 又是一个"假成功"。
         * 这正是用户报的现象，所以判据必须两头都成立。 */
        nint fg = DialogNative.GetForegroundWindow();
        if (fg == 0) return false;
        if (DialogNative.GetWindowThreadProcessId(fg, out _) != tid) return false;

        nint focus = DialogNative.FocusOfThread(tid);
        if (focus == 0) return false;
        if (focus == barHwnd) return true;
        /* HwndSource 有时会把焦点交给自己的子窗口；只要根祖先还是浮层就算。
         * 反过来（焦点在对话框里）根祖先会是对话框，这条不会误判。 */
        return DialogNative.GetAncestor(focus, 2 /* GA_ROOT */) == barHwnd;
    }
}
