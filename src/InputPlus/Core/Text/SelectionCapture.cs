using System.Diagnostics;
using InputPlus.Core.Input;

namespace InputPlus.Core.Text;

/// <summary>
/// 主动取词：**我们自己**发一次 Ctrl+C，把当前选区拿下来。
///
/// ## 它与「被动监听」的分工
///
/// <see cref="SelectionWatcher"/> 是旁观者：用户按 Ctrl+C，我们顺手记下 ——
/// 完全不碰剪贴板，也不会往别的程序里塞按键。代价是用户必须先复制一次。
///
/// 这里是参与者：用户选中文字、松手，我们就替他按一次 Ctrl+C。体验好得多，
/// 但**每一次松手都会在用户当时那个程序里塞进一次合成的 Ctrl+C** ——
/// 所以默认关闭（<see cref="Bar.BarSettings.ActiveCapture"/> = false），
/// 打开时设置页要明说这件事。
///
/// ## 流程（顺序不能换，每一步都有现场依据）
///
/// ```text
/// ① 记下原剪贴板（有没有文本 + 文本 + 序号）
/// ② 等 40ms            ← "有时候取不到"的头号原因，见下
/// ③ 发 Ctrl+C（四条分开发，全带 InjectionTag）
/// ④ 每 25ms 看一次剪贴板序号，最多等 600ms
/// ⑤ 序号变了 → 读文本 → **把原剪贴板还回去**（读完才还）
/// ⑥ 没变 → 退第二通道：往焦点窗口 SendMessageTimeout(WM_COPY)，再等一轮
/// ⑦ 都没成 → 返回 null，并在 <see cref="LastChannel"/> 说清是哪条失败
/// ```
///
/// ### 为什么必须等 40ms
///
/// 浏览器富文本区（Gmail / 飞书文档）、Electron 应用、Office、IDE 把"提交选区"
/// 丢进**自己的消息队列**异步做。松手那一下立刻发 Ctrl+C，复制到的往往是
/// **上一次**的选区（或者干脆什么都没复制到）—— 现象就是"有时候取不到"，
/// 而且越是重型的编辑器越容易复现。
///
/// ### 为什么要把剪贴板还回去
///
/// 用户只是选中一段字想搜一下，剪贴板被换成那段字是"说不出哪里不对但很烦"的体验
/// （他刚复制的东西没了）。还回去必须在**读完之后**：`SetText` 会再推一次序号，
/// 早还的话我们等不到"复制生效"那一刻。
///
/// 只还原**文本**形态：原来剪贴板里是图片/文件列表时不动它（那种情况再往下做
/// 就是一份完整的剪贴板快照，而这是"每次松手都跑一遍"的热路径，不值）。
///
/// ## 三条护栏（少一条都出事）
///
/// 一、<see cref="Suppressed"/> —— 我们发的 Ctrl+C 会被 <see cref="SelectionWatcher"/>
///     看见。不抑制 = 一次松手弹两次条（第二次还是我们模拟的那次）。
/// 二、**不装任何钩子**。触发点复用 <c>KeyboardHook.MouseSeen</c> 里那个
///     "左键抬起且非注入"的观察回调（由 <c>BarService</c> 调进来）。
///     绝不碰 <c>SetMouseHookWanted</c> —— 那个布尔不是引用计数，一碰就把长按拖拽顶掉。
/// 三、**只在真的拿到非空文字时才弹条**（由调用方判 <c>null</c>），
///     否则关掉主动取词的用户会被一种"什么都没发生却闪了一下"的条烦死。
///
/// ## 日志只记通道与耗时，**绝不记文字**
///
/// 截屏里可能是身份证号、聊天记录、合同条款。`CoreLog` 会落盘、会被导出、
/// 会被贴进 issue —— 一个字都不许进。
/// </summary>
internal static class SelectionCapture
{
    /// <summary>松手之后等多久再发 Ctrl+C（毫秒）。40 是实测值，见类注释"为什么必须等 40ms"。</summary>
    public const int DefaultSettleMs = 40;

    /// <summary>轮询剪贴板序号的间隔（毫秒）。25ms 下一轮取词最多读 24 次，开销可忽略。</summary>
    public const int DefaultPollMs = 25;

    /// <summary>每条通道最多等多久（毫秒）。600 覆盖了实测最慢的 Electron 写剪贴板。</summary>
    public const int DefaultWaitMs = 600;

    /// <summary>WM_COPY 那条通道的单窗口超时（毫秒）。与 <c>IsForegroundHigherIntegrity</c> 同一量级。</summary>
    private const int WmCopyTimeoutMs = 200;

    private const uint WM_COPY = 0x0301;
    private const int VK_C = 0x43;

    /// <summary>
    /// 抑制标志：true 期间 <see cref="SelectionWatcher.NotifyKey"/> 直接返回。
    ///
    /// 一次取词的整个窗口（最多 40 + 600 + 200 + 600 ms）里都持有它 ——
    /// 代价是这段时间用户自己按的 Ctrl+C 不会被被动通道捕获（那段文字仍然在剪贴板里，
    /// 只是不会自动弹条）。这个取舍是有意的：横条闪两下比"偶尔漏一次自动弹"糟得多。
    ///
    /// 用 <c>volatile</c> 而不是锁：写的一方是取词线程，读的一方是**钩子线程**，
    /// 而钩子回调里绝对不能等锁（等锁超过 300ms 系统就把整条低级钩子摘了）。
    /// </summary>
    private static volatile bool _suppressed;

    /// <summary>当前是否处于"主动取词中"（被动通道要据此静默）。</summary>
    internal static bool Suppressed
    {
        get => _suppressed;
        set => _suppressed = value;
    }

    /// <summary>
    /// 还没有试过一次取词时的通道占位。设置页用它判"该显示占位还是显示结果"——
    /// 判断要**比字符串**，所以它必须是一个常量，不能在两处各写一遍中文字面量。
    /// </summary>
    public const string NoAttempt = "还没试过";

    /// <summary>
    /// 上一次取词走的哪条通道：<c>SendInput</c> / <c>WM_COPY</c> / <c>都没成</c>。
    /// 设置页那一行灰字显示的就是它（"上一次：SendInput，63 ms"）。
    /// </summary>
    internal static string LastChannel { get; private set; } = NoAttempt;

    /// <summary>上一次取词一共花了多少毫秒。</summary>
    internal static int LastElapsedMs { get; private set; }

    /// <summary>
    /// 试一次主动取词。拿到非空文字时返回它，否则返回 null（**不抛**）。
    /// </summary>
    /// <param name="settleMs">松手之后等多久再发 Ctrl+C。</param>
    /// <param name="pollMs">轮询剪贴板序号的间隔。</param>
    /// <param name="waitMs">每条通道最多等多久。</param>
    internal static string? TryCapture(
        int settleMs = DefaultSettleMs,
        int pollMs = DefaultPollMs,
        int waitMs = DefaultWaitMs)
    {
        /* 参数兜底：pollMs = 0 会变成忙等（一个核跑满），settleMs < 0 会让
         * Thread.Sleep 抛异常。调用方（含自检）允许传任意值。 */
        if (settleMs < 0) settleMs = 0;
        if (pollMs < 1) pollMs = 1;
        if (waitMs < 1) waitMs = 1;

        var sw = Stopwatch.StartNew();
        string? captured = null;

        /* 剪贴板是 OLE 组件：在 MTA 线程上读会抛。取词的调用方是后台线程池线程
         * （BarService 的 Task.Run），所以整段流程搬到一个自己建的 STA 线程里跑。 */
        RunSta(() => captured = CaptureOnSta(settleMs, pollMs, waitMs));

        LastElapsedMs = (int)sw.ElapsedMilliseconds;

        try
        {
            if (captured is { Length: > 0 })
                CoreLog.Info($"[主动取词] 通道={LastChannel} 耗时={LastElapsedMs}ms 字数={captured.Length}");
            else
                CoreLog.Info($"[主动取词] 没取到（通道={LastChannel}，耗时={LastElapsedMs}ms）");
        }
        catch (Exception ex) { CoreLog.Swallow(ex, "主动取词：写日志"); }

        return captured;
    }

    // ── 主流程（跑在 STA 线程上） ──

    private static string? CaptureOnSta(int settleMs, int pollMs, int waitMs)
    {
        // ① 原剪贴板
        bool hadText = false;
        string original = "";
        try
        {
            hadText = ClipboardAccess.ContainsText();
            if (hadText) original = ClipboardAccess.GetText() ?? "";
        }
        catch (Exception ex) { CoreLog.Swallow(ex, "主动取词：记下原剪贴板"); }

        uint before = SequenceSafe();

        // ② 等目标程序把"提交选区"落定（见类注释）
        if (settleMs > 0) Thread.Sleep(settleMs);

        /* 抑制从"我们要发键"这一刻开始，一直持有到读完 ——
         * 我们发的 Ctrl+C 落地后，被动通道可能还要过几毫秒才看到，
         * 提前放开就等于给它留了一个缝。 */
        _suppressed = true;
        try
        {
            // ③ 第一通道：SendInput
            bool sent = false;
            try { sent = InputSender.SendChord(VK.Control, VK_C); }
            catch (Exception ex) { CoreLog.Swallow(ex, "主动取词：发 Ctrl+C"); }

            if (sent)
            {
                // ④ ⑤ 等序号变 → 读文本 → 还原（在 ReadAndRestore 里）
                string? text = WaitForChange(before, pollMs, waitMs);
                if (text != null)
                {
                    LastChannel = "SendInput";
                    return ReadAndRestore(text, hadText, original);
                }
            }
            else
            {
                /* 发不出去 = 前台是提权窗口（UIPI 拒绝）。这不是异常，
                 * 而是"这台机器上这条通道不可用"，直接退第二通道。 */
                CoreLog.Warn($"[主动取词] SendInput 被挡（错误 {InputSender.LastInjectError}），改走 WM_COPY");
            }

            // ⑥ 第二通道：窗口消息
            uint beforeCopy = SequenceSafe();
            int posted = WindowMessageCopier.SendCopySync(WmCopyTimeoutMs);
            if (posted > 0)
            {
                string? text = WaitForChange(beforeCopy, pollMs, waitMs);
                if (text != null)
                {
                    LastChannel = "WM_COPY";
                    return ReadAndRestore(text, hadText, original);
                }
            }

            // ⑦ 都没成
            LastChannel = "都没成";
            return null;
        }
        finally
        {
            _suppressed = false;
        }
    }

    /// <summary>
    /// 拿到文字之后：**先读的已经在手上**，这里只负责把原剪贴板还回去。
    ///
    /// 顺序不能反：先 <c>SetText(原文)</c> 再读，读到的是原文；
    /// 而序号已经被还原动作推过一次，后面的轮询就再也等不到"复制生效"了。
    /// </summary>
    private static string ReadAndRestore(string text, bool hadText, string original)
    {
        if (hadText)
        {
            try { ClipboardAccess.SetText(original); }
            catch (Exception ex) { CoreLog.Swallow(ex, "主动取词：还原剪贴板"); }
        }
        /* 本来就没文本（剪贴板是图片 / 文件 / 空的）：不动它。
         * 说明一下这么做会留下什么：现在剪贴板里是刚复制的那段文字 ——
         * 我们没有原文可还，而"清空剪贴板"比留着更让人意外。 */
        return text;
    }

    /// <summary>
    /// 轮询剪贴板序号直到它变化。返回读到非空文本，超时返回 null。
    ///
    /// 序号变了但读不到文字（目标程序往剪贴板里写了图片，或者写了个空串）时
    /// **换基准继续等** —— 那不是"这次复制成功"，后面可能还有真正的文本写进来。
    /// </summary>
    private static string? WaitForChange(uint before, int pollMs, int waitMs)
    {
        long deadline = Environment.TickCount64 + waitMs;
        while (true)
        {
            uint now = SequenceSafe();
            if (now != before)
            {
                string text = ReadTextSafe();
                if (!string.IsNullOrWhiteSpace(text)) return text;
                before = now;
            }
            if (Environment.TickCount64 >= deadline) return null;
            Thread.Sleep(pollMs);
        }
    }

    private static string ReadTextSafe()
    {
        try { return ClipboardAccess.ContainsText() ? ClipboardAccess.GetText() ?? "" : ""; }
        catch (Exception ex) { CoreLog.Swallow(ex, "主动取词：读剪贴板"); return ""; }
    }

    private static uint SequenceSafe()
    {
        try { return ClipboardAccess.SequenceNumber(); }
        catch (Exception ex) { CoreLog.Swallow(ex, "主动取词：读剪贴板序号"); return 0; }
    }

    /// <summary>
    /// 在一段**自己建的 STA 线程**上跑剪贴板相关动作（OLE 要求单线程公寓）。
    ///
    /// 为什么不用 <c>ThreadPool</c> + <c>SetApartmentState</c>：线程池线程的公寓
    /// 在建好之后不能改，改了抛 <c>InvalidOperationException</c>。
    /// </summary>
    private static void RunSta(Action action)
    {
        Exception? error = null;
        var thread = new Thread(() =>
        {
            try { action(); }
            catch (Exception ex) { error = ex; }
        })
        {
            IsBackground = true,
            Name = "主动取词",
        };
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();

        /* 3 秒上限：正常一次最多 40 + 600 + 200 + 600 ≈ 1.5 秒。
         * 超时就不等了 —— 线程是后台线程，进程退出不会被它拖住，
         * 而卡在界面上等意味着横条永远弹不出来。 */
        if (!thread.Join(TimeSpan.FromSeconds(3)))
        {
            CoreLog.Warn("[主动取词] STA 线程超过 3 秒没结束，这次放弃");
            return;
        }
        if (error != null) CoreLog.Warn("[主动取词] STA 线程异常：" + error.Message);
    }

    /// <summary>自检用：把"上一次的通道/耗时"重置，避免用例之间互相看见对方的结果。</summary>
    internal static void ResetLastForTest()
    {
        LastChannel = NoAttempt;
        LastElapsedMs = 0;
        _suppressed = false;
    }
}
