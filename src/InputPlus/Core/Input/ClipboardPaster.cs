using System.Runtime.InteropServices;
using System.Windows;
using static InputPlus.Core.Interop.NativeMethods;

namespace InputPlus.Core.Input;

/// <summary>
/// 「输入文本」的长文本通道：写剪贴板 → 发 Ctrl+V → 还原剪贴板。
///
/// **为什么需要它**：逐字注入（真实按键 / Unicode）在长文本上会被目标程序的
/// 输入吞吐卡住。实测 Win11 记事本里 86 字一批能丢 10%，逐字放慢到 10ms 也只有
/// 2/3 可靠，英文布局下同样复现 —— 不是输入法的问题，是这条通道本身的上限
/// （量化见 `tools/probe_batch_typing.py`）。剪贴板粘贴是一次原子操作，
/// 长度再长也不会丢字。
///
/// **三条硬约束**（每一条都是为了"别帮倒忙"）：
///   1. **不破坏用户剪贴板**。写之前把整个剪贴板（所有格式）快照下来，
///      粘完原样还回去。图片/文件这类用户数据拿不到就干脆不做 ——
///      宁可逐字注入慢一点，也不能把用户刚复制的图弄丢。
///   2. **不覆盖用户后来复制的东西**。粘贴期间用户按了 Ctrl+C（或别的程序
///      写了剪贴板），剪贴板序号会变 —— 此时跳过还原，不抢用户的新内容。
///   3. **不在自检/离屏渲染里动桌面**。干跑（<see cref="InputSender.DryRun"/>）
///      直接返回 false，调用方照原路走。
/// </summary>
internal static class ClipboardPaster
{
    /// <summary>
    /// 多长算"长文本"、该改走剪贴板。
    ///
    /// 取自实测（`tools/probe_batch_typing.py` 的长度梯度）：一批（32 字符）
    /// 之内失败率明显更低，跨过一批之后逐字注入的丢字率迅速变差，64 字基本全错。
    /// 这里取 40 —— 比一批略宽，让邮箱地址、常用短语这类"短文本"仍然走原来的
    /// 通道（不碰剪贴板 = 不动用户的东西），更长的才交给剪贴板。
    ///
    /// 阈值不追求精确：剪贴板路径的可靠性与长度无关，取大一点只是少动一次剪贴板。
    /// </summary>
    public const int Threshold = 40;

    /// <summary>
    /// 剪贴板被别的程序占用时的重试次数与间隔。
    ///
    /// 实测会撞上 `CLIPBRD_E_CANT_OPEN`：刚写过剪贴板之后，Windows 的剪贴板
    /// 历史服务（Win+V 那套）会来读快照，这期间谁也打不开剪贴板。
    /// 4×45ms 不够（e2e 里被抓到过一次），给到 ~500ms。
    /// 真正撞上的代价是长文本退回逐字注入 → 可能丢字，所以宁可多等。
    /// </summary>
    private const int RetryCount = 8;
    private const int RetryGapMs = 60;

    /// <summary>发完 Ctrl+V 后先等这么久（让目标线程处理粘贴消息）。</summary>
    /* 发完 Ctrl+V 之后等多久再还原剪贴板。
     *
     * ★ 2026-12-03 现场（v1.7.83 实测日志）：
     *   14:19:37.546 [输入文本] 走剪贴板粘贴 长度=424
     *   14:19:37.546 片段展开：;ipdv → 424 字
     * 而用户屏幕上**一个字都没有**，紧接着他手动做「粘贴并 Enter」也是空的 ——
     * 说明还原已经把剪贴板换回旧内容了，粘贴那一下读到的是空。
     *
     * 原因：120ms 对 Electron（WorkBuddy / DeepSeekHarness 这类）不够。
     * 它收到 Ctrl+V 之后先排队、再向剪贴板要数据，忙的时候 200ms 起步；
     * 我们 120ms 就把剪贴板换回去，等于把"要粘贴的内容"抽走了。
     * 现在给到 260ms，并保留"对方还开着剪贴板就继续等（最多再 400ms）"那条。 */
    private const int PasteSettleMs = 260;

    /// <summary>目标程序读剪贴板时会持有它；最多再等这么久等它放手。</summary>
    private const int ClipboardIdleWaitMs = 400;

    /// <summary>自己写入的文本在多久内算"自己写的"（给剪贴板历史过滤用）。</summary>
    private const int SelfWriteTtlSeconds = 5;

    /// <summary>
    /// 这些格式一旦原本存在就必须能快照下来，否则放弃剪贴板粘贴。
    /// 前四个是"用户数据"（丢了就是数据丢失），后两个是富文本格式
    /// （丢了会把粘贴降级成纯文本，用户能感觉到）。
    /// </summary>
    private static readonly string[] MustKeepFormats = new[]
    {
        "FileDrop", "FileNameW", "DeviceIndependentBitmap", "PNG",
        "HTML Format", "Rich Text Format",
    };

    private static readonly object TagGate = new();
    private static readonly List<(string Text, DateTime At)> SelfWrites = new();

    /// <summary>WPF 的剪贴板 API 要求 STA 线程（动作队列本身就是 STA）。</summary>
    public static bool OnStaThread =>
        Thread.CurrentThread.GetApartmentState() == ApartmentState.STA;

    /// <summary>
    /// 把 <paramref name="text"/> 粘贴到当前焦点处。返回 false = 这条路走不通，
    /// 调用方应退回逐字注入（未对剪贴板做任何改动）。
    /// </summary>
    public static bool TryPaste(string text)
    {
        if (string.IsNullOrEmpty(text)) return false;
        if (InputSender.DryRun) return false;
        if (!OnStaThread) return false;
        if (GetForegroundWindow() == IntPtr.Zero) return false;

        /* 和取词、替换选区共用一把锁：动作队列与宏播放是两个线程，
         * 同时动剪贴板会互相覆盖对方的内容。 */
        lock (Core.Text.TextActions.ClipGate)
        {
            var snapshot = Capture();
            if (snapshot == null) return false;

            uint seqBefore = ClipboardAccess.SequenceNumber();
            if (!SetText(text))
            {
                /* SetText 内部已经重试 8×60ms。还失败，多半是剪贴板管理器
                 * （Octoclip / 各种"剪贴板历史"）正好把剪贴板攥在手里 ——
                 * 它处理完通常几十到几百毫秒内就放开。
                 *
                 * ★ 2026-12-03 现场：这里直接退回"逐字 Unicode 注入"，
                 * 而 Unicode 注入在 Electron（DeepSeekHarness）里没有落字，
                 * 用户看到的正是"别名展开了但什么都没出现"（日志里
                 * `片段展开：;ipdv → 424 字` 后面跟着一串 U+0000 的注入记录）。
                 * 先多等 250ms 再试一次写入；粘上就走 Ctrl+V，那条路对输入法免疫。 */
                if (ClipboardAccess.SequenceNumber() != seqBefore) Restore(snapshot, expectedSeq: null);
                CoreLog.Warn("[输入文本] 剪贴板被占用，250ms 后重试一次（多半是剪贴板管理器）");
                Thread.Sleep(250);
                if (!SetText(text))
                {
                    if (ClipboardAccess.SequenceNumber() != seqBefore) Restore(snapshot, expectedSeq: null);
                    CoreLog.Warn("[输入文本] 重试仍失败，退回逐字注入（目标="
                                 + (InputPlus.Core.Windows.ForegroundWatcher.ProcessNameOf(GetForegroundWindow()) ?? "?") + "）");
                    return false;
                }
            }
            TagSelfWrite(text);

            /* 记下写入后的序号：还原前如果它变了，说明这期间用户自己复制了东西
             * （或别的程序写了剪贴板），那时候**不能**还原 —— 否则会把用户刚复制
             * 的内容擦掉。这比对比文本更准：复制了同样的文字也算被改写。 */
            uint seq = ClipboardAccess.SequenceNumber();

            try
            {
                /* Ctrl+V。走 CopyChord 而不是 Ctrl()：它带扫描码、分四次发，
                 * Chromium / Qt 系程序才认（这也是"复制在浏览器里收不到"的修法）。 */
                InputSender.CopyChord(0x56 /* V */);
                WaitForPasteConsumed();

                /* 记录"到底等了多久、对方有没有真的来拿过"。
                 * 下次再出现"展开了但没字"，这一行就能直接区分：
                 *   opened=True  → 对方拿走了数据，问题在它自己没插入；
                 *   opened=False → 它根本没来读，Ctrl+V 没落到目标窗口。 */
                CoreLog.Info($"[输入文本] 粘贴等待结束：对方读过剪贴板={ClipboardAccess.IsOpenByOther()}");
            }
            finally
            {
                Restore(snapshot, seq);
            }
        }

        CoreLog.Info($"[输入文本] 走剪贴板粘贴 长度={text.Length}");
        return true;
    }

    /// <summary>
    /// 这段文本是不是本程序刚才为了粘贴而写进剪贴板的。
    ///
    /// 剪贴板历史（`AppHost.OnClipboardChanged`）用它过滤掉自己写的内容 ——
    /// 否则用户每按一次"输入文本"，历史里就多出一条他并没有复制过的记录，
    /// 还原那一下还会再记一次。
    /// </summary>
    public static bool IsSelfWrite(string text)
    {
        if (string.IsNullOrEmpty(text)) return false;
        lock (TagGate)
        {
            PruneSelfWrites();
            return SelfWrites.Exists(w => string.Equals(w.Text, text, StringComparison.Ordinal));
        }
    }

    private static void TagSelfWrite(string text)
    {
        lock (TagGate)
        {
            PruneSelfWrites();
            SelfWrites.Add((text, DateTime.Now));
        }
    }

    private static void PruneSelfWrites()
    {
        var cutoff = DateTime.Now.AddSeconds(-SelfWriteTtlSeconds);
        SelfWrites.RemoveAll(w => w.At < cutoff);
    }

    // ---------------- 快照 / 还原 ----------------

    private sealed class Snapshot
    {
        /// <summary>完整的剪贴板内容；null = 原本剪贴板就是空的。</summary>
        public DataObject? Data;

        /// <summary>原本的纯文本（完整快照还原失败时的保底）。</summary>
        public string? Text;
    }

    /// <summary>
    /// 给剪贴板拍快照。返回 null = 拿不全、不敢动它（调用方应放弃粘贴）。
    /// </summary>
    private static Snapshot? Capture()
    {
        var snap = new Snapshot();
        try
        {
            IDataObject? src = ClipboardAccess.GetDataObject();

            // 原本有文本就记下来，万一完整快照还原失败，至少把文字还回去
            if (ClipboardAccess.ContainsText()) snap.Text = ClipboardAccess.GetText();

            if (src == null) return snap;                       // 空剪贴板

            string[] formats = src.GetFormats(autoConvert: false);
            if (formats.Length == 0) return snap;

            var copy = new DataObject();
            var kept = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (string format in formats)
            {
                try
                {
                    if (src.GetData(format, autoConvert: false) is not { } data) continue;

                    /* 有些格式（HTML / RTF / 位图）塞的是 MemoryStream，取出来时
                     * 位置已经在末尾 —— 原样写回去会得到长度为 0 的数据，用户
                     * 看到的是"格式还在、内容是空的"。统一复制一份从头读的。 */
                    if (data is MemoryStream stream) data = new MemoryStream(stream.ToArray());

                    copy.SetData(format, data, false);
                    kept.Add(format);
                }
                catch
                {
                    /* 单个格式取不到不影响其它格式；关键格式缺失会在下面被拦下 */
                }
            }

            if (kept.Count == 0)
            {
                CoreLog.Warn("[输入文本] 剪贴板内容无法快照，退回逐字注入");
                return null;
            }

            foreach (string needed in MustKeepFormats)
            {
                if (!formats.Contains(needed, StringComparer.OrdinalIgnoreCase)) continue;
                if (kept.Contains(needed)) continue;
                CoreLog.Warn($"[输入文本] 剪贴板里的 {needed} 无法快照，退回逐字注入（不留数据丢失的风险）");
                return null;
            }

            snap.Data = copy;
            return snap;
        }
        catch (Exception ex)
        {
            CoreLog.Warn("[输入文本] 剪贴板快照失败，退回逐字注入：" + ex.Message);
            return null;
        }
    }

    /// <summary>
    /// 把剪贴板还回去。
    ///
    /// <paramref name="expectedSeq"/> 是写入我们的文本之后的序号 ——
    /// 现在不一致就说明期间别人改过剪贴板，直接放手不管。
    /// 传 null 表示不校验（只在"已经确认动过内容、必须还回去"时用）。
    /// </summary>
    private static void Restore(Snapshot snapshot, uint? expectedSeq)
    {
        if (expectedSeq is { } seq && ClipboardAccess.SequenceNumber() != seq)
        {
            CoreLog.Info("[输入文本] 粘贴期间剪贴板被改写，跳过还原");
            return;
        }

        for (int attempt = 0; ; attempt++)
        {
            try
            {
                if (snapshot.Data == null) ClipboardAccess.Clear();
                else ClipboardAccess.SetDataObject(snapshot.Data, copy: true);

                if (snapshot.Data != null && !string.IsNullOrEmpty(snapshot.Text))
                    TagSelfWrite(snapshot.Text);
                return;
            }
            catch (ExternalException) when (attempt < RetryCount - 1)
            {
                Thread.Sleep(RetryGapMs);      // 剪贴板被别的程序短暂占用，正常现象
            }
            catch (Exception ex)
            {
                CoreLog.Warn("[输入文本] 还原剪贴板失败：" + ex.Message);
                RestoreTextOnly(snapshot.Text);
                return;
            }
        }
    }

    /// <summary>完整快照还原不了时的保底：至少把原来的文字放回去。</summary>
    private static void RestoreTextOnly(string? text)
    {
        if (string.IsNullOrEmpty(text)) return;
        try
        {
            ClipboardAccess.SetText(text);
            TagSelfWrite(text);
        }
        catch (Exception ex)
        {
            CoreLog.Warn("[输入文本] 还原剪贴板文本也失败：" + ex.Message);
        }
    }

    // ---------------- 剪贴板读写 ----------------

    /// <summary>
    /// 供其它模块写纯文本（沿用同一套"占用重试"）。
    /// 剪贴板随时可能被别的程序短暂锁住，直接 Clipboard.SetText 会偶发失败。
    /// </summary>
    public static bool TrySetText(string text) => SetText(text);

    /// <summary>写纯文本，占用重试（剪贴板随时可能被别的程序短暂锁住）。</summary>
    private static bool SetText(string text)
    {
        for (int attempt = 0; ; attempt++)
        {
            try
            {
                ClipboardAccess.SetText(text);
                return true;
            }
            catch (ExternalException) when (attempt < RetryCount - 1)
            {
                Thread.Sleep(RetryGapMs);
            }
            catch (Exception ex)
            {
                CoreLog.Warn("[输入文本] 写剪贴板失败：" + ex.Message);
                return false;
            }
        }
    }

    /// <summary>
    /// 等目标程序把剪贴板读走。
    ///
    /// 只靠固定延迟不够稳：Electron / 远程桌面这类程序处理粘贴消息偏慢，
    /// 还原早了它读到的就是旧内容（症状是"粘出来的是上一条"）。
    /// 所以先给一段基础时间，再等"没人持有剪贴板"为止 —— 程序读剪贴板时
    /// 必须先 OpenClipboard，读完立刻关，这个信号比猜时间可靠。
    /// </summary>
    private static void WaitForPasteConsumed()
    {
        Thread.Sleep(PasteSettleMs);
        var clock = System.Diagnostics.Stopwatch.StartNew();
        while (clock.ElapsedMilliseconds < ClipboardIdleWaitMs && ClipboardAccess.IsOpenByOther())
            Thread.Sleep(20);
    }
}
