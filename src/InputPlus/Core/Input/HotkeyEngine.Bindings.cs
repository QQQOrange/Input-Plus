using InputPlus.Core.Macro;
using InputPlus.Core.Settings;
using InputPlus.Core.Windows;
using static InputPlus.Core.Interop.NativeMethods;

namespace InputPlus.Core.Input;

/// <summary>
/// 片段观察与展开、层内按键处理、层绑定表、滚轮与释放。
/// </summary>
public sealed partial class HotkeyEngine
{
    /// <summary>等长候选时的等待窗口。</summary>
    public const int SnippetWaitMs = 120;

    private SnippetMatch? _snippetPending;
    private DateTime _snippetPendingAt;

    /// <summary>挂起那一刻的缓冲代际号：变了就说明用户又动了手，这次展开作废。</summary>
    private int _snippetPendingGen;

    /// <summary>挂起那一刻输入法是不是在组字（决定展开时要不要先取消组字）。</summary>
    private bool _snippetPendingComposing;

    /// <summary>挂起那一刻输入法组字串的长度（= 被吞掉、还没上屏的字母数）。</summary>
    private int _snippetPendingCompositionChars;

    /// <summary>
    /// 定时器每 tick 调一次：等待窗口过了、而且缓冲没再变（说明用户没继续打），
    /// 就把刚才挂起的那条片段展开。
    /// </summary>
    internal void FlushPendingSnippet()
    {
        var pending = _snippetPending;
        if (pending == null) return;
        if ((DateTime.Now - _snippetPendingAt).TotalMilliseconds < SnippetWaitMs) return;

        _snippetPending = null;

        /* 缓冲变了 = 用户在继续打（或换了键），交给后面新的匹配。
         *
         * 这里以前是"把缓冲读出来、跟挂起时的字符串比一遍"。改成比代际号：
         * 一个整数就够，不必为了比较再拷一次字符串（钩子线程和这里会抢同一份内容）。 */
        if (_snippetBuffer.Generation != _snippetPendingGen) return;
        ExpandSnippet(pending.Value, _snippetPendingComposing, _snippetPendingCompositionChars);
    }

    /// <summary>
    /// 补删"触发词残留"。
    ///
    /// 为什么需要：组字期间的 Backspace 会被输入法拿去删拼音，屏幕上那几个字一个都没少；
    /// 而我们的 deleteCount 是按"应该删几个"算的，不是按"实际删掉几个"。所以删完必须
    /// 用控件文本核对一次 —— 尾巴上还剩几个字就补删几个。
    ///
    /// 安全边界：
    ///   · 只在尾巴**以触发词的后缀结尾**时才删，且至少 2 个字（单字太容易误伤正文）；
    ///   · 每轮重新读一次，读不到就停；
    ///   · 最多 4 轮，宁可留一点残字也不无限退格。
    ///
    /// ★ 2026-12-03（第三次返工，主理人要求）：**单次回读不能当证据**。
    ///
    /// 这一段的上界是"另外再删一整条触发词长度"，所以它的判据一旦读错，后果不是
    /// "多删 1 个字"，而是**多删一整段正文字**（比这次用户报的症状严重一个量级）。
    ///
    /// 而 `WM_GETTEXT` 在目标程序还没消化我们刚注入的那批按键时，返回的是**旧文本** ——
    /// 典型现场：Electron / 远端桌面 / UI 正忙，主删的 5 个 Backspace 还在队列里，
    /// 70ms 后回读拿到的仍是 `；ipdv`，于是 `keep=5` 再删 5 个，用户正文被吃掉一截。
    ///
    /// 现在改成（三条，缺一不可）：
    ///   ① **稳定双读**：首等 120ms 后连续读两次（间隔 40ms），**两次完全一致**才允许动手；
    ///      不一致说明画面还在变（= 那批退格正在生效 / 目标还没处理完）→ 这一轮不删，等下一轮。
    ///   ② **后缀**取两次读里**较短**的那次算出来的值（防止"一次读到 5、另一次读到 2"按 5 删）。
    ///   ③ **前缀部（符号残留）一次只删 1 个**：那是用户报"符号还留在屏幕上"的场景，
    ///      慢一点无所谓（最多 4 轮 → 4 个字符），错一次就是删正文。
    /// </summary>
    private void RemoveSnippetLeftover(Snippet hit)
    {
        string foldedTrigger = SnippetMatcher.Fold(hit.Trigger ?? "");
        if (foldedTrigger.Length < 2) return;

        /* 补删的**总预算**：一次展开里最多再删"触发词长度"个字符。
         *
         * 为什么必须有上限：这个方法是"删除没生效"之后的自愈，每一轮都按
         * "尾巴看起来还像触发词"来删，四轮加起来理论上能删二十来个字。
         * 而它依据的是回读文本 —— 万一某个程序返回的正文本身就以 `;` 结尾，
         * 没有上限就会一路吃进用户正文。
         *
         * 硬约束（改这段代码之前先读这一句）：
         *   **任何时候都不能多删用户已输入的正文。**
         *   宁可少删一个字符让人看见，也不能删掉正文。 */
        int budget = foldedTrigger.Length;

        for (int round = 0; round < MaxLeftoverRounds && budget > 0; round++)
        {
            /* 首轮多等一点：主删那批 Backspace 要时间落地，而**读早了就是读旧文本**。
             * 之后每轮只需让上一轮补删的结果落地。 */
            SleepMs(round == 0 ? LeftoverFirstWaitMs : LeftoverRoundPauseMs);
            try
            {
                StableRead read = TryReadStableTail(out string tail, out string shorter);

                /* 读不到（自绘控件 / 权限更高的窗口）：停，不要再猜。 */
                if (read == StableRead.Unreadable) return;

                /* 两次读不一致 = 画面还在变，这一轮**不删**，等下一轮稳定了再说。
                 * 这里必须是 continue 而不是 return：残留确实存在时（只是正在变化）
                 * 下一轮还能救回来；而按不一致的读数删，就是删正文。 */
                if (read == StableRead.Unstable) continue;

                /* 后缀：以**两次读里较短的那次**为准（保守方向）。
                 * `shorter` 在稳定双读成立时与 `tail` 相同，这里保留是为了
                 * "哪天稳定性判据被放宽，删的数也不会跟着变大"。 */
                string foldedTail = SnippetMatcher.Fold(SnippetMatcher.Trim(tail));
                int keep = TrailingTriggerLength(foldedTail, foldedTrigger);
                int keepShort = TrailingTriggerLength(SnippetMatcher.Fold(SnippetMatcher.Trim(shorter)), foldedTrigger);
                keep = Math.Min(keep, keepShort);

                /* 至少 3 个字才补删（触发词本身更短时按它的长度）：
                 * 2 个字的巧合太多 —— 前一截正文正好以 "ym" 结尾不该被当成残留。 */
                int minKeep = Math.Min(foldedTrigger.Length, 3);
                if (keep >= minKeep && keep <= budget)
                {
                    InputSender.TapAll(0x08, keep);
                    SnippetDeletesForTest += keep;
                    budget -= keep;
                    SleepMs(LeftoverRoundPauseMs);
                    CoreLog.Info($"[片段] 触发词残留 {keep} 字（后缀，稳定双读），补删一轮（{hit.Trigger}）");
                    continue;
                }

                /* ★ 2026-12-03：**前缀部残留在开头**。
                 *
                 * `;mail` 只删掉了 `mail` 时，屏幕上留下的是 `;`，而上面那条只认后缀，
                 * 永远发现不了 —— 用户看到的就是"别名展开了，但触发符号还在前面"。
                 * 这里单独补一条：尾巴以触发词**开头**那一段结尾，就把它删掉。
                 *
                 * 只在这些前提下动手，避免误删用户正文：
                 *   · 命中前缀长度 ≥1 且 < 触发词长度（整串交给后缀那条）；
                 *   · 触发词以非字母数字开头（IsValidTrigger 的硬要求），
                 *     所以"残留的头"一定以一个符号开头，不吃掉正文里的字母；
                 *   · 尾巴不是窗口标题（Chromium 系读回来的是标题，那种不是正文）。
                 *
                 * ★ 第三次返工：**一次只删 1 个**。这条路径的判据（"尾巴以触发词开头那段结尾"）
                 * 是最弱的，而 `head` 可以一次是 3、4；一次删多个，判据错一次就吃掉正文。
                 * 慢一点（最多 4 轮 → 4 个符号）换"绝不越删"。 */
                int head = TrailingTriggerHeadLength(foldedTail, foldedTrigger);
                if (head >= 1 && head <= budget)
                {
                    /* `head <= budget` 这条**不能删**：它保证"这一轮要不是真有必要，
                     * 也不会因为预算只剩一点就顺手删一个"。等价于"总删除量不超过预算"。
                     * （`peelOne` 恒 1，所以预算消耗比 `head` 更保守。） */
                    const int peelOne = 1;
                    InputSender.TapAll(0x08, peelOne);
                    SnippetDeletesForTest += peelOne;
                    budget -= peelOne;
                    SleepMs(LeftoverRoundPauseMs);
                    CoreLog.Info($"[片段] 触发词残留 {head} 字（前缀部，符号没删掉），" +
                                 $"本轮只删 {peelOne} 字，补删一轮（{hit.Trigger}）");
                    continue;
                }
                return;
            }
            catch (Exception ex)
            {
                CoreLog.Swallow(ex, "补删触发词残留");
                return;
            }
        }

        /* 四轮之后还在 = 这个程序的输入法不听劝。默认**不写盘**（用户输入是隐私，
         * 现场也不是每次都值得留）；只有显式开了追踪才写一行，且只写长度与残留判定，
         * 不写正文。见 TraceSnippetExpand 的说明。 */
        if (!SnippetTraceOn) return;
        try
        {
            if (TryReadTail(SnippetMatcher.MaxBuffer, out string last))
            {
                int residual = TrailingTriggerLength(SnippetMatcher.Fold(SnippetMatcher.Trim(last)), foldedTrigger);
                SnippetTrace($"补删四轮仍有残留：触发词={hit.Trigger} 尾巴长={last.Length} 残留={residual} " +
                             $"前台={ForegroundProcess ?? "-"}");
            }
        }
        catch { /* 诊断写不出去不影响输入 */ }
    }

    // ─────────── 自愈补删的可测缝（自检用；生产路径全是默认实现） ───────────

    /// <summary>首轮等待：主删那批 Backspace 落地所需的时间。**读早了就是读旧文本**。</summary>
    internal const int LeftoverFirstWaitMs = 120;

    /// <summary>稳定双读的间隔：两次读之间的等待，用来分辨"画面还在变"和"真残留"。</summary>
    internal const int LeftoverStableGapMs = 40;

    /// <summary>每轮补删之后的停顿（让这一轮删掉的结果落地，再读下一次）。</summary>
    internal const int LeftoverRoundPauseMs = 25;

    /// <summary>最多补删几轮（每轮最多 1 个前缀部字符 / 一整条后缀）。</summary>
    internal const int MaxLeftoverRounds = 4;

    /// <summary>稳定双读的结果。</summary>
    private enum StableRead
    {
        /// <summary>两次读一致，可以当证据用。</summary>
        Ok,

        /// <summary>读不到（自绘控件 / 权限更高的窗口）—— 停。</summary>
        Unreadable,

        /// <summary>两次读不一致 = 画面还在变 —— 这一轮不删。</summary>
        Unstable,
    }

    /// <summary>
    /// 自检用：替换"回读控件尾巴"。返回 null = 当作读不到。
    /// 不设时走真实的 <see cref="TextMirror.TryReadTail"/>。
    /// </summary>
    internal Func<string?>? ReadTailForTest { get; set; }

    /// <summary>自检用：替换 `Thread.Sleep`（补删一轮要 120+40+25ms，自检不能真等）。</summary>
    internal Action<int>? SleepForTest { get; set; }

    /// <summary>回读出口：走缝或走真实镜像。</summary>
    private bool TryReadTail(int max, out string tail)
    {
        var probe = ReadTailForTest;
        if (probe == null) return TextMirror.TryReadTail(max, out tail);

        string? value = probe();
        tail = value ?? "";
        return value != null;
    }

    private void SleepMs(int ms)
    {
        if (ms <= 0) return;
        var probe = SleepForTest;
        if (probe != null) { probe(ms); return; }
        System.Threading.Thread.Sleep(ms);
    }

    /// <summary>
    /// 连续读两次，**两次一致**才返回 <see cref="StableRead.Ok"/>。
    ///
    /// 单次回读不能当证据：`WM_GETTEXT` 在目标还没消化我们注入的按键时返回的是旧文本。
    /// 这条判据保护的是"自愈补删"那一整条触发词长度的预算 —— 读错一次就是删一段正文。
    /// </summary>
    private StableRead TryReadStableTail(out string tail, out string shorter)
    {
        tail = "";
        shorter = "";

        if (!TryReadTail(SnippetMatcher.MaxBuffer, out string first)) return StableRead.Unreadable;
        SleepMs(LeftoverStableGapMs);
        if (!TryReadTail(SnippetMatcher.MaxBuffer, out string second)) return StableRead.Unreadable;

        /* 两次不一致：画面还在变（那批退格正在生效，或目标还没处理完）。
         * 取较短的交给调用方，是为了让"万一有人放宽这里的判据"也不会按大的那个删。 */
        shorter = first.Length <= second.Length ? first : second;
        if (!string.Equals(first, second, StringComparison.Ordinal)) return StableRead.Unstable;

        tail = first;
        return StableRead.Ok;
    }

    /// <summary>仅供自检：单独跑一次"补删残留"（配合 <see cref="ReadTailForTest"/> / <see cref="SleepForTest"/>）。</summary>
    internal void RemoveSnippetLeftoverForTest(Snippet hit) => RemoveSnippetLeftover(hit);

    /// <summary>换行符（只取"最后一行"用，见 ExpandSnippet 里的观察逻辑）。</summary>
    private static readonly char[] s_lineBreaks = { '\r', '\n' };

    /// <summary>
    /// 这个进程里，`KeyEvent` 回调返回的"吞键"到底算不算数。
    ///
    /// **原生钩子（iphook）模式下不算** —— 这是 2026-12-03 定位到的硬事实：
    ///   · 托管泵（`KeyboardHook.HookCallback`）会读返回值：
    ///     `swallow = KeyEvent?.Invoke(...)` → `if (swallow) return new IntPtr(1)`；
    ///   · 原生泵（`KeyboardHook.StartNativePump`）**丢弃**返回值：
    ///     `KeyEvent?.Invoke((int)e.Vk, down, e.Level);` —— 注释原文就是
    ///     「返回值忽略：吞键在原生层按表执行，这里只做判定与状态更新。」
    ///     而那张表由 `PushSwallowTableToNative()` 按**绑定键/层**构建，
    ///     **里面没有 VK_SPACE**（别名展开的空格不在任何绑定表里）。
    ///   · 钩子交给独立宿主进程时同样不算（`HookDelegatedToHost`）——
    ///     宿主只能执行它自己那张表。
    ///
    /// 于是别名这一条的后果是：命中后 `ObserveSnippet` 返回 `true`
    /// （`SwallowFor` 永远 `return true`），可原生模式下没人执行它，
    /// 空格照样送到前台 → 屏幕上 `;ipdv␣` 是 **6 个字符**，
    /// 而展开仍按触发词长度删 5 → 正好剩下 `;`。
    /// **"关键词被删了、触发符号留下"就是这条。** v1.7.68 之前走托管泵，所以是回退。
    /// </summary>
    private bool SwallowWorks => !HookNativeMode && !HookDelegatedToHost;

    /// <summary>自检用：替换"吞键是否生效"（null = 按真实钩子状态）。</summary>
    internal bool? SwallowEffectiveForTest { get; set; }

    /// <summary>这一台进程里吞键到底算不算数（见 <see cref="SwallowWorks"/>）。</summary>
    internal bool SwallowEffective => SwallowEffectiveForTest ?? SwallowWorks;

    /* ★ 2026-12-03（第二次返工）：这里原来有两个函数 —— `PlannedDeletes` 与
     * `ResolveSpaceReachedTarget` —— 它们只为了解决"原生钩子模式下那个触发空格会不会落屏"。
     *
     * 那一版的做法是"猜"：原生模式（返回值被丢弃、静态表里没有 VK_SPACE）就认定
     * 空格**必然**上屏，于是回删数 +1。用户实测**多删了一个字符** ——
     * 中文输入法常把那个空格拿去提交组字，根本没落屏，屏幕上只有 5 个字却删了 6 个。
     *
     * 现在这条路整个不存在：引擎在缓冲区命中触发词时把 VK_SPACE **预装进原生吞键表**，
     * 让那颗空格根本不落屏（见 HotkeyEngine.SpaceArm.cs），删除数于是不需要任何补偿，
     * 恒等于 DecideDeleteCount 的结果、上界恒为 `consumedLength`。
     *
     * 两个函数连同 "+1" 一起删掉了，**不要装回来**：留着它就是留一条能把 +1 装回去的路。
     * 屏幕级别的验收（记事本 + 中文输入法，正文前不许少字、屏幕上不许留触发符号）
     * 现在由 SelfTest.Alias 的 arming 用例组兜住。 */

    /// <summary>
    /// 展开始终要回答的问题：**屏幕上到底删几个字符**（纯函数，自检逐条钉住）。
    ///
    /// 三条输入，优先级从硬到软：
    ///   · <paramref name="consumedLength"/>：计划值 = 触发词长度。读不到控件文本时**只能**用它
    ///     （历史行为：不能因为某个程序不响应 WM_GETTEXT 就不展开）；
    ///   · <paramref name="observedOnScreen"/>：尾巴上真的看得见的触发词字符数
    ///     （见 <see cref="SnippetMatcher.ObservedTailLength"/>）；
    ///   · <paramref name="mirrorReadable"/>：这次回读是不是真的读到了正文
    ///     （窗口标题已经在 TextMirror 的出口拦掉了）。
    ///
    /// 规则：
    ///   ① 读不到 → 按计划删（与改造前逐字一致）；
    ///   ② 读到了、但尾巴不以触发词的任何前缀结尾（observed = 0）→ **也按计划删**。
    ///      这一格故意保守：WM_GETTEXT 在控制台/富文本里可能返回整屏/整篇文本，
    ///      "尾巴不是触发词"并不等于"触发词不在屏幕上"；按 0 删会让别名彻底不展开；
    ///   ③ 读到了且 observed > 0 → 只删 **observed** 个字。
    ///      这就是"触发符号留在屏幕上"的修法：字母被输入法吃掉一半时（屏幕上是 `；ip`），
    ///      计划值 5 会把 `；ip` 连同前面 3 个正文一起删掉，只删 2 个才是对的；
    ///      反过来，屏幕上只剩一个 `；` 时只删 1 个，符号不会留下。
    ///
    /// 硬约束：返回值**永远不大于** consumedLength —— 任何时候都不多删用户正文。
    /// （2026-12-03 之前这里还有一层 `PlannedDeletes` 会给"漏到前台的触发空格" +1，
    ///   那个 +1 已经整条删除：空格现在由原生吞键表预装吞掉，见 HotkeyEngine.SpaceArm.cs。）
    /// </summary>
    internal static int DecideDeleteCount(int observedOnScreen, int consumedLength, bool mirrorReadable)
    {
        int planned = Math.Max(0, consumedLength);     // 0 = 一个都不删（宁可少删）
        if (planned == 0) return 0;
        if (!mirrorReadable) return planned;
        if (observedOnScreen <= 0) return planned;
        return Math.Min(observedOnScreen, planned);
    }

    /// <summary>
    /// 别名展开的现场记录（**只记判定，不记正文**）。
    ///
    /// 两个出口：
    ///   · CoreLog（加密日志、后台线程泵）：永远写一行摘要 —— 出问题时先看日志，
    ///     这里已经有"计划删几个 / 实际发出去几个 / 组字判定 / 尾巴有多长"；
    ///   · %TEMP%\clp-snippet-last.txt：**只有** INPUTPLUS_TRACE_SNIPPET=1 时才写，
    ///     给"用户说没删掉、但又不能远程连过去"的现场用。
    ///
    /// 为什么不写正文：这份文件是明文的，而 `前=[…]` 里就是用户刚刚打的字
    /// （聊天内容、密码框旁边的一句话……）。长度 + "有没有触发词"足够定位问题，
    /// 不需要原文。写文件也挪到后台任务：这段代码在动作队列（界面线程）上，
    /// 同步 File.Exists + FileInfo.Length + AppendAllText 会拖慢用户的下一次按键。
    /// </summary>
    private void TraceSnippetExpand(Snippet hit, int observed, int planned, int inserted,
                                    bool composing, bool mirrorReadable, string mirrorBefore,
                                    bool spaceSwallowedByTable, bool trailingSpaceSeen)
    {
        int beforeLen = mirrorReadable ? mirrorBefore.Length : 0;
        int residual = mirrorReadable
            ? SnippetMatcher.ObservedTailLength(SnippetMatcher.Fold(mirrorBefore), SnippetMatcher.Fold(hit.Trigger ?? ""))
            : -1;

        /* 只记判定，不记正文。`空吞` = 这一颗空格在原生层被预装吞掉了；
         * `尾空格` = 回读到的尾巴上还带着一个空格（不是本轮吞掉的那颗，是更早的输入）——
         * 两者都是排查"多删/少删一个字符"时唯一需要的信息。 */
        CoreLog.Info($"[片段] 展开={hit.Trigger} 可见={observed} 计划删={planned} 实发={inserted} " +
                     $"空吞={(spaceSwallowedByTable ? "是" : "否")} 尾空格={(trailingSpaceSeen ? "是" : "否")} " +
                     $"组字={composing} 镜像={(mirrorReadable ? "可读" : "不可读")} " +
                     $"前长={beforeLen} 残留={residual} 吞键={(SwallowEffective ? "生效" : "被丢弃")} IME={ImeNativeMode()}");

        if (!SnippetTraceOn) return;
        SnippetTrace($"{DateTime.Now:HH:mm:ss} 展开={hit.Trigger} 可见={observed} 计划删={planned} 实发={inserted} " +
                     $"空吞={(spaceSwallowedByTable ? "是" : "否")} 尾空格={(trailingSpaceSeen ? "是" : "否")} " +
                     $"组字={composing} 镜像={(mirrorReadable ? "可读" : "不可读")} " +
                     $"前长={beforeLen} 残留={residual} 吞键={(SwallowEffective ? "生效" : "被丢弃")} " +
                     $"IME={ImeNativeMode()} 前台={ForegroundProcess ?? "-"}");
    }

    /// <summary>是否显式要求留明文现场（`INPUTPLUS_TRACE_SNIPPET=1`）。</summary>
    private static readonly bool SnippetTraceOn = ReadSnippetTraceFlag();

    private static bool ReadSnippetTraceFlag()
    {
        try { return Environment.GetEnvironmentVariable("INPUTPLUS_TRACE_SNIPPET") == "1"; }
        catch { return false; }
    }

    /// <summary>把一行现场追加到 %TEMP%（后台线程，超过 256KB 先删）。</summary>
    private static void SnippetTrace(string line)
    {
        try
        {
            string path = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "clp-snippet-last.txt");
            System.Threading.Tasks.Task.Run(() =>
            {
                try
                {
                    if (System.IO.File.Exists(path) && new System.IO.FileInfo(path).Length > 256 * 1024)
                        System.IO.File.Delete(path);
                    System.IO.File.AppendAllText(path, line + Environment.NewLine, System.Text.Encoding.UTF8);
                }
                catch { /* 诊断写不出去不影响输入 */ }
            });
        }
        catch { /* 同上 */ }
    }


    /// <summary>
    /// 尾巴以触发词的**后 k 个字符**结尾（0 = 没残留）。折叠 + ASCII 小写之后比较
    /// （大小写不敏感，与匹配层同一套规则）。
    ///
    /// 只认 ≥2 个字：1 个字符的巧合太多（正文以 `;` 结尾不该被当成残留）；
    /// 1 个字的残留走 <see cref="TrailingTriggerHeadLength"/> 那条（它是"前缀部"）。
    ///
    /// ★ 2026-12-04 修复（BUG-11）：v1.7.96 把这里改成了
    /// `SnippetMatcher.ObservedTailLength(...)`，而那个函数是**前缀**判据
    /// （`trigger[..k]`），与本函数的「后缀」语义相反。后果有两条：
    ///   ① 与 <see cref="TrailingTriggerHeadLength"/> 的判据**完全重叠** —— 最弱的
    ///      前缀判据被接到了「一次删 keep 个」那条路上，绕过了同一次返工为 head 分支
    ///      加的 `peelOne = 1` 保护（粒度与可中断性的回归）；
    ///   ② **后缀残留不再被识别** —— 屏幕上留着 `pdv`（只删掉了头部）时两条路径都
    ///      返回 0 → 永久不补删。这是正在发生的用户可见功能回归。
    ///
    /// 硬约束（改这段之前先读）：
    ///   · **绝不能改 <see cref="SnippetMatcher.ObservedTailLength"/> 本身** ——
    ///     它在 trace 诊断与 `observedOnScreen`（展开前「屏幕上看得见几个触发词字符」）
    ///     两处前缀语义是**对的**（触发词从左往右打，留下的必然是前缀）。
    ///   · **必须保留 <see cref="SnippetMatcher.LowerAscii"/>** —— 旧 `bfbd9f7` 版本
    ///     只有 `Fold`，而自检里有依赖大小写不敏感的用例（`"xPDV"` 必须认得出）。
    /// </summary>
    internal static int TrailingTriggerLength(string foldedTail, string foldedTrigger)
    {
        string tail = SnippetMatcher.LowerAscii(foldedTail);
        string trigger = SnippetMatcher.LowerAscii(foldedTrigger);
        if (tail.Length == 0 || trigger.Length == 0) return 0;

        int max = Math.Min(tail.Length, trigger.Length);
        for (int k = max; k >= 2; k--)
        {
            if (tail.EndsWith(trigger[^k..], StringComparison.Ordinal)) return k;
        }
        return 0;
    }

    /// <summary>
    /// 尾巴以触发词的**开头**那一段结尾（0 = 没有）。折叠后的比较。
    ///
    /// ★ 2026-12-03：这是"别名不会把触发的符号一起删掉"的修法。
    ///
    /// 回删是**从后往前**一个 Backspace 一个字符，而输入法/Chromium 系控件在极短
    /// 间隔里会吃掉其中一两个（代码里为此把间隔放到 20ms，但仍不能保证）。
    /// 结果就是：`;mail` 只删掉了 `mail`，屏幕上留着最前面那个 `;`。
    ///
    /// 老的自愈只认**后缀**（`mail` / `ail` / `il` / `l`），而残留下来的一定是
    /// 触发词的**前缀部**（`;` / `;m` / `;ma`）—— 永远对不上，所以补删从来不触发，
    /// 那个符号就这么留在正文前面了。
    ///
    /// 只匹配"真前缀"且长度 < 触发词长度：整串都在的情况交给
    /// <see cref="TrailingTriggerLength"/>（后缀那条），避免重复计数。
    /// </summary>
    internal static int TrailingTriggerHeadLength(string foldedTail, string foldedTrigger)
    {
        string trigger = SnippetMatcher.Fold(foldedTrigger);
        if (trigger.Length == 0) return 0;

        int observed = SnippetMatcher.ObservedTailLength(foldedTail, trigger);
        if (observed <= 0) return 0;
        /* 整串都在 → 交给后缀那条（<see cref="TrailingTriggerLength"/>），避免重复计数。 */
        if (observed >= trigger.Length) return 0;
        return observed;
    }
    /// <summary>
    /// 让输入法把当前组字串**提交**掉，再用控件文本的差值算出它提交了几个字符。
    ///
    /// 为什么这是通用的路：组字内容在 TSF 程序里拿不到（ImmGetContext 返回的上下文
    /// 没有 GCS_COMPSTR），但"按一下空格 → 输入法把候选落到控件里"对所有 IME 都成立。
    /// 提交之后控件里多了几个字，就删几个字 —— 不猜触发词长度，也不碰 Esc。
    ///
    /// 返回 false = 读不到控件文本（自绘控件 / 权限更高的窗口），调用方退回 IMM32。
    /// </summary>
    private bool TryCommitImeComposition(out int committedChars)
    {
        committedChars = 0;
        try
        {
            if (!TextMirror.TryReadTail(SnippetMatcher.MaxBuffer, out string before, out int beforeLen)) return false;

            /* 窗口标题那一类读不回来的情况已经由 TextMirror.TryReadTail 的出口统一拦掉
             * （见那边"读回标题 = 读不到"的注释），这里不用再判一次。 */

            /* 注入一个空格：它带本程序的注入标记，自己的钩子会直接放行（不吞、不展开），
             * 对前台来说和用户按了一下空格完全一样 —— 输入法据此提交组字串。 */
            InputSender.Tap(0x20);
            System.Threading.Thread.Sleep(70);

            if (!TextMirror.TryReadTail(SnippetMatcher.MaxBuffer, out string after, out int afterLen)) return false;

            /* 用**整段长度**求差，不用尾巴长度：控件里超过 64 字时尾巴永远是 64 字，
             * 差值恒为 0（第一版踩过）。长度来自 WM_GETTEXTLENGTH，同一批消息里就有。 */
            int delta = afterLen - beforeLen;
            if (delta <= 0) return false;      // 没量到（或文本变短）：这次读数不可信

            /* 组字还在 = 输入法没吃这一下（或它把空格当成了分隔符）。
             * 此时"提交几个字"无从判断，交给调用方走 IMM32 / 放弃。 */
            if (ImeCompositionText().Length > 0) return false;

            _ = after;
            committedChars = delta;
            return true;
        }
        catch { return false; }
    }

    /// <summary>
    /// 这个窗口能不能安全处理"输入法组字"：要么读得到控件文本（提交后算差值），
    /// 要么有 IMM 上下文（能直接取消）。两条都没有时，空格不该被吞掉 ——
    /// 吞了也展开不了，用户只会觉得"空格没反应"。
    /// </summary>
    private static bool CanHandleImeComposition()
        => TextMirror.TryReadTail(SnippetMatcher.MaxBuffer, out string tail) && tail.Length > 0
           || CanCancelImeComposition();

    /// <summary>
    /// 真正执行展开（删触发词 + 打内容）。
    ///
    /// <paramref name="composing"/>：这一瞬间输入法是不是正在组字。
    /// 中文（拼音）模式下触发词的字母被输入法吃进组字串，屏幕上只剩前缀那一个字
    /// （`；`）—— 此时按"触发词长度"回删会删掉正文、还会把拼音留在输入法里。
    /// <paramref name="compositionChars"/>：组字串里有几个字符（0 = 读不到）。
    /// <paramref name="spaceSwallowedByTable"/>：**这一颗触发的空格**是不是已经在原生层
    /// 被预装吞掉了（见 HotkeyEngine.SpaceArm.cs）。它只影响日志与一处告警，
    /// **绝不参与删除数**：删除数恒等于"屏幕上真的属于触发词的那几个字"。
    /// </summary>
    private void ExpandSnippet(SnippetMatch match, bool composing = false, int compositionChars = 0,
                               bool spaceSwallowedByTable = false)
    {
        var hit = match.Snippet;

        /* 复位**之后**立刻取代际号：这是"展开这一瞬间的屏幕状态"。
         * 排队执行时如果已经不是这个号，说明用户在这几毫秒里又打了字，
         * 那这一次展开就作废 —— 宁可少展开一次，也不能去删用户刚打的正文。
         *
         * 比的是**内容代际号**（ContentGeneration），不是总代际号：
         * 空格自己的抬起事件会把缓冲标成不可信，那只是记账、屏幕上没变一个字，
         * 不该把刚排好的这次展开冲掉。 */
        _snippetBuffer.Reset();
        int expected = _snippetBuffer.ContentGeneration;
        _snippetPending = null;

        /* 使用统计：只在内存里加，落盘交给调用方（AppHost 的防抖保存）。
         * 走公开方法是为了和 Qbar 的就地展开共用同一份记账 —— 两条路各写一份的话，
         * 迟早出现"在 Qbar 里用了一百次，列表里还写着从未使用"。 */
        NoteSnippetUsed(hit);

        /* 删几个字符由**命中的触发词**决定，不由缓冲长度决定：
         *   · 精确匹配时 ConsumedLength == Trigger.Length，删除数与改造前逐字一致；
         *   · 缓冲不可信、回读又失败时也走这个数（失败模式矩阵的要求）。 */
        int deleteCount = match.ConsumedLength;
        string text = hit.Text ?? "";

        /* 触发词已经打进前台了，所以要先删掉再输入。
         * 投递到动作队列：钩子里做 IO/发送会拖慢每一次按键。 */
        PostForTest(() =>
        {
            try
            {
                /* ★ 2026-12-03（v2）：代际号变了 = 排队期间用户又打了字，这次展开作废。
                 * 但**那颗空格已经被吞掉了** —— 不补的话用户会少一个空格（Invariant #2：
                 * armed 吞掉的空间必须还回去）。宁可这个空格晚一点、位置差一点，
                 * 也不能让"空格失灵"变成偶发现象。 */
                if (_snippetBuffer.ContentGeneration != expected)
                {
                    if (spaceSwallowedByTable) ReinjectSnippetSpace("排队期间又打了字，展开作废");
                    return;
                }

                /* 计数紧跟"代际号没变"这一句：被作废的展开不算命中，
                 * 否则自检里"缓冲变了就不展开"这条用例观察不到区别。 */
                SnippetMatchesForTest++;

                if (SnippetDebugOn)
                {
                    CoreLog.Info($"[片段DBG] 开始展开 {hit.Trigger}：删除={deleteCount} 内容={text.Length} 字 " +
                                 $"可编辑={EditableForTest()} 前台={ForegroundProcess ?? "-"}");
                }

                /* 焦点不在可编辑控件上就放弃展开：
                 * 否则 Backspace 会去删别的东西、内容会打到别处。
                 * 判断放在队列里（STA），不能放钩子里。
                 *
                 * ★ 2026-12-03（v2）：放弃时必须**把预装吞掉的那颗空格还回去**。
                 * 这一格的真实形状：用户焦点停在一个按钮上，打完 `;ipdv` 按空格 ——
                 * 空格被预装表吞掉，而这里发现"不可编辑"于是什么都不做，
                 * 用户看到的是"空格没反应"（连按钮都没被空格按下）。
                 * 补发之后行为与改造前一致：空格照常落到前台。 */
                if (!EditableForTest())
                {
                    if (spaceSwallowedByTable) ReinjectSnippetSpace("焦点不可编辑，放弃展开");
                    return;
                }

                /* 回删之前的控件文本快照。两个用途：
                 *   ① 诊断；
                 *   ② **观察屏幕上到底有几个字属于这条触发词** —— 见 DecideDeleteCount。
                 * 读不到不影响展开（此时退化成按触发词长度删，与改造前逐字一致）。
                 *
                 * TextMirror 现在会把"读回来的其实是窗口标题"当作读不到，
                 * 所以 mirrorReadable == true 就等于"这段尾巴是真正的正文"。 */
                bool mirrorReadable = TextMirror.TryReadTail(SnippetMatcher.MaxBuffer, out string mirrorBefore);

                /* 干跑（自检 / 诊断）下不做这层观察：那时一个键都不会真的发出去，
                 * "该删几个"只是记账 —— 用计划值才能让用例稳定复现，
                 * 也免得自检窗口自己的标题或控制台内容混进判定。 */
                bool observeTail = !InputSender.DryRun;

                /* 尾巴上"看得见的触发词"有几个字符：只看**最后一行**。
                 *
                 * 为什么只取最后一行：控制台 / 富文本控件返回的可能是整屏或整篇文本，
                 * 前面的行跟这次输入无关；而用户正在打的那一段永远在最后一行。
                 * 不切行的话，一段别处的文字结尾碰巧像触发词就会把删除数带偏。 */
                int observedOnScreen = 0;
                bool trailingSpaceAfterTrigger = false;
                if (mirrorReadable)
                {
                    string tail = mirrorBefore;
                    int nl = tail.LastIndexOfAny(s_lineBreaks);
                    if (nl >= 0) tail = tail[(nl + 1)..];

                    /* 末尾的空格要**先摘掉再数触发词**。
                     *
                     * ★ 2026-12-03（v2）：这颗空格**不是**本轮按下的那一颗 ——
                     * 那一颗已经被原生吞键表预装吞掉了（见 HotkeyEngine.SpaceArm.cs），
                     * 根本不会出现在控件里。这里摘掉的只可能是**更早**输入留下的空格
                     * （用户先打了个空格、又接着打了 `;ipdv`），不摘的话尾巴永远
                     * "不以触发词结尾"，observed 会退化成 0。
                     *
                     * 它**只影响观察**，不影响删除数：删除数的上界永远是 consumedLength。 */
                    trailingSpaceAfterTrigger = tail.Length > 0 && char.IsWhiteSpace(tail[^1]);
                    if (trailingSpaceAfterTrigger) tail = tail.TrimEnd();

                    observedOnScreen = SnippetMatcher.ObservedTailLength(
                        SnippetMatcher.Fold(tail), SnippetMatcher.Fold(hit.Trigger ?? ""));
                }

                /* 输入法正在组字：屏幕上只有前缀那一个字，触发词的字母还在输入法里。
                 * 具体走哪条路见下面 composing 分支（顺序在 2026-11-23 改过：
                 * 先 IMM 取消，再"提交 + 量差值"，最后按触发词长度兜底）。
                 * 为什么绝不发 Esc：微信 / QQ 用 Esc 关当前对话窗口（v1.5.8.2 事故）。 */
                if (composing)
                {
                    /* 分支顺序按"能不能算准"排，不按"哪条看着更聪明"排：
                     *   ① 组字串读得到 → 那几个字母**从没上过屏**（组字串就是还没落进控件的字），
                     *      取消组字之后屏幕上只剩前缀，回删前缀那 1 个字就干净。最准，也不发按键；
                     *   ② 读不到组字串、但控件文本读得到 → 让输入法提交，再用整段长度差算它吐了几个字；
                     *   ③ 都不可测 → 按触发词长度回删（v1.5.8.2 的老行为，至少不会只删 1 个字）。
                     *
                     * 为什么不再"先提交再量"：Chromium / Electron 里 WM_GETTEXT 拿到的是**窗口标题**，
                     * 前后差值恒为 0，旧实现据此只回删 1 个字 —— 屏幕上的 `;ipdv` 原样留着，
                     * 用户看到的就是"关键字没删、只删了空格"（2026-11-23 现场）。
                     *
                     * ⚠ 判"取消成功"必须同时看两件事：我们**亲手取消掉了一个非空组字串**，
                     * 而且现在组字串是空的。只看后者会把"输入法已经把字母提交进控件"
                     * 也当成"取消成功"，于是只删掉前缀、`ipdv` 留在屏幕上 ——
                     * 那句「一个别名我第一次输入是失败的，第二次才顺利触发」就是这么来的。 */
                    bool compositionGone = false;
                    bool cancelledComposition = false;
                    int committed = 0;

                    if (compositionChars > 0)
                    {
                        cancelledComposition = CancelImeComposition(out bool hadComposition) && hadComposition;
                        compositionGone = ImeCompositionText().Length == 0;
                        if (compositionGone) System.Threading.Thread.Sleep(45);
                    }

                    /* 组字串已经没了、我们也没取消掉什么 → 字母是输入法**提交**掉的
                     * （空格那一下最常见）。它已经在控件里了，这时再去"补一个空格催提交"
                     * 只会往正文里多打一个空格，所以只在组字串还在时才试提交。 */
                    if (!compositionGone && TryCommitImeComposition(out int n) && n > 0)
                    {
                        committed = n;
                        compositionGone = true;
                    }

                    int composingPlanned = DecideComposingDeletes(
                        cancelledComposition, compositionGone, committed,
                        compositionChars, match.ConsumedLength, PrefixChars(match));

                    /* 硬上界：`committed` 是**整段控件文本**的长度差，可能把无关增长算进来
                     * （见 CapComposingDeletes 的说明）。截断必须留痕 —— 否则以后有人看到
                     * "删了 6 个"会以为算法算错了，其实是安全阀在兜底。 */
                    deleteCount = CapComposingDeletes(composingPlanned, match.ConsumedLength);
                    if (deleteCount != composingPlanned)
                    {
                        CoreLog.Warn($"[片段] 组字回删被截断：计划 {composingPlanned} → {deleteCount}" +
                                     $"（提交={committed} 前缀={PrefixChars(match)} 触发词长度={match.ConsumedLength}）");
                    }

                    CoreLog.Info($"[片段] 输入法组字（{hit.Trigger}）：取消={cancelledComposition} " +
                                 $"组字已消失={compositionGone} 提交={committed} 字，回删 {deleteCount}");
                }

                /* 组字路径已经自己算好了数（DecideComposingDeletes）；其余情况按
                 * "屏幕上真的看得见几个字"决定删几个 —— 见 DecideDeleteCount。
                 *
                 * ★ 2026-12-03（第二次返工）：这里**再也没有 +1**。
                 * 那个"触发空格也算一个字符"的补偿是猜的（中文输入法常把空格拿去提交组字、
                 * 根本不落屏），已在用户机上复现为"多删一个字符"。现在那颗空格
                 * 由原生吞键表预装吞掉（HotkeyEngine.SpaceArm.cs），不落屏就不用删。 */
                if (!composing)
                    deleteCount = DecideDeleteCount(observedOnScreen, match.ConsumedLength,
                                                    mirrorReadable && observeTail);

                /* 兜底自检：**任何路径都不许多删**。这里的断言不是为了"修"，是为了
                 * 让以后谁敢在组字分支里加一格补偿时立刻在日志里暴露出来 ——
                 * 多删一个字符是数据损坏，少删一个只是留下一个空格。 */
                int maxAllowed = Math.Max(0, match.ConsumedLength);
                if (deleteCount > maxAllowed)
                {
                    CoreLog.Warn($"[片段] 回删数被安全阀截断：{deleteCount} → {maxAllowed}" +
                                 $"（组字={composing}，绝不多删用户正文）");
                    deleteCount = maxAllowed;
                }

                /* ★ 2026-12-03：回删改成**一次 SendInput 发完**。
                 *
                 * 老写法是"敲一下退格 → 睡 20ms"重复 N 次，两个问题：
                 *   · 中途任何一次静默失败（UIPI / 注入熔断 / 目标吞键）都查不出来：
                 *     循环里没有返回值，日志照写"删除=5"；
                 *   · 100ms 全在动作队列（界面线程）上睡，用户随后敲的键要排队；
                 *     而且这 100ms 里用户自己的按键可以插进我们第 3、第 4 个退格之间。
                 * 批量发出去之后：顺序由系统输入队列保证，返回值告诉我们真的进去了几下
                 * （见 InputSender.TapAll / SendCount）。 */
                int inserted = InputSender.TapAll(0x08, deleteCount);   // Backspace

                /* ★ 2026-12-03（QA 回归发现）：**少删不能静默**。
                 *
                 * `SendInput` 只把事件插进队列，条数少于计划说明这一批没全进
                 * （UIPI / 注入熔断 / 队列满）。以前这里只把数字写进日志 ——
                 * 能读到正文的窗口还有 RemoveSnippetLeftover 兜底，
                 * 读不到正文的（Chromium/Electron）就是**永久残留**。
                 * 现在补发一次差额（**只补一次**，不在发不出去的地方死循环），
                 * 补完仍然不够就 Warn 一条，让日志里能直接看出来。 */
                if (inserted < deleteCount)
                {
                    int missing = deleteCount - inserted;
                    int retried = InputSender.TapAll(0x08, missing);
                    inserted += retried;
                    if (inserted < deleteCount)
                    {
                        CoreLog.Warn($"[片段] 退格没发全：计划 {deleteCount}、实际 {inserted}（补发 {missing} 只成功 {retried}）");
                    }
                }

                /* 记账按**真的发出去了几下**（补发成功的那部分不重复计）。 */
                SnippetDeletesForTest += inserted;

                /* 只要**一次**等待：让前台把这一批退格消化完，再补删 / 打正文。
                 * 老代码 20ms × N 合计 100ms，这里 30ms 就够，界面线程少卡 70ms。 */
                if (deleteCount > 0) System.Threading.Thread.Sleep(30);

                /* 回删之后**再核对一遍**：中文输入法在组字期间会把 Backspace 吃掉
                 * （那是"删拼音"），于是触发词原样留在屏幕上 —— 用户看到的是
                 * `;asym` 还在、正文接在后面。这里读一次控件文本，只要尾巴上还残留
                 * 触发词（后缀或**前缀部**）就补删，总额有上限。 */
                RemoveSnippetLeftover(hit);

                /* 现场记录：日志里**只记判定与长度，不记正文**。
                 *
                 * 以前这里无条件把 `前=[…] 后=[…]` 的整段正文写进 %TEMP% 的明文文件，
                 * 而且是在展开路径上同步做 File.Exists + FileInfo.Length + AppendAllText ——
                 * 每次展开都写一次盘，用户输入的全部内容以明文躺在临时目录里。
                 * 现在：① 默认不写文件，只有显式设了 INPUTPLUS_TRACE_SNIPPET=1 才写；
                 *      ② 即使写也只写长度和"尾巴里有没有触发词"，不再写正文；
                 *      ③ 写文件走后台任务，不占动作队列。 */
                TraceSnippetExpand(hit, observedOnScreen, deleteCount, inserted,
                                   composing, mirrorReadable, mirrorBefore,
                                   spaceSwallowedByTable: spaceSwallowedByTable,
                                   trailingSpaceSeen: trailingSpaceAfterTrigger);

                /* 组字路径下**必须**走 Unicode 注入：短 ASCII 正文默认是"真实按键逐字敲"，
                 * 而那些按键会先被输入法拿走变成拼音 —— 屏幕上什么都不出现，
                 * 用户看到的就是"窗口不关了，但别名也没展开"（v1.5.8.2 的第二种表现）。
                 * Unicode 注入不经过键盘布局与输入法，中文/英文都能直接落字。 */
                InputSender.Text(text, composing ? InputSender.TextMode.Unicode : InputSender.TextMode.Auto);

                /* 展开后**不主动改输入法状态** —— 连"替用户按一下 Shift"也不做。
                 *
                 * 这里原来有两层：① 把"前缀阶段偷偷切走的输入语言"切回来；
                 * ② 用户显式勾选「展开后自动按一下 Shift」时补一下 Shift。
                 * ① 已经整条删掉（见 HotkeyEngine.Triggers.cs 里的说明）；② 也删掉了 ——
                 * 用户的原话是「input plus 不应该能够自己换输入法」，而按 Shift 就是换
                 * 中/英模式，勾选框只是把"软件替你换"写在了明面上，结果一样：
                 * 打完别名，用户的中文输入法自己变成了英文。
                 *
                 * 设置项 RestoreImeAfterExpand 保留字段只为读旧配置不报错，不再有任何执行路径。 */

                CoreLog.Info($"片段展开：{hit.Trigger} → {text.Length} 字，删除 {inserted}/{deleteCount} 字");

            }
            catch (Exception ex) { CoreLog.Warn("片段展开失败：" + ex.Message); }
        });
    }

    /// <summary>
    /// 触发词里"前缀"占几个字：`;ipdv` → 1，多符号前缀 `;;x` → 2。
    ///
    /// 组字路径下要单独删前缀（字母已经被输入法取消掉了），所以这个数不能写死 1。
    /// </summary>
    private int PrefixChars(SnippetMatch match)
    {
        try
        {
            int consumed = Math.Max(1, match.ConsumedLength);
            var prefixes = _settings().Hotstring?.EffectivePrefixes;
            if (prefixes == null || prefixes.Count == 0) return 1;

            string key = SnippetPrefixOps.StripAny(match.Snippet.Trigger, prefixes);
            return Math.Clamp(consumed - SnippetMatcher.Fold(key).Length, 1, 4);
        }
        catch { return 1; }
    }

    /// <summary>
    /// 组字路径下到底该回删几个字符（纯函数，自检逐条钉住）。
    ///
    /// 这个数决定"删掉的是触发词、还是用户的正文"，所以只按**观察到的事实**算：
    ///   · <paramref name="cancelledComposition"/>：我们亲手取消掉了一个**非空**组字串
    ///     → 那几个字母从没上过屏，屏幕上只剩前缀那一个字；
    ///   · <paramref name="compositionGone"/>：现在组字串是空的；
    ///   · <paramref name="committedChars"/>：让输入法提交之后它吐了几个字。
    ///
    /// 最容易写错的是"组字串没了、但我们没取消"：那不是"字母被取消了"，而是
    /// **输入法已经把它提交进了控件**（屏幕上确实有 `ipdv`）。以前这里一律按
    /// "取消成功"处理、只删前缀，用户看到的就是「第一次输入失败」。
    /// </summary>
    internal static int DecideComposingDeletes(
        bool cancelledComposition, bool compositionGone, int committedChars,
        int compositionChars, int consumedLength, int prefixChars)
    {
        int prefix = Math.Max(1, prefixChars);
        int consumed = Math.Max(1, consumedLength);

        if (cancelledComposition && compositionGone) return prefix;      // 字母真的被取消掉了
        if (compositionGone && committedChars > 0) return prefix + committedChars;
        if (compositionGone) return consumed;                            // 提交掉了：字母已经在屏幕上
        if (compositionChars > 0) return prefix + Math.Min(compositionChars, consumed);
        return consumed;
    }

    /// <summary>
    /// 一次展开**最多**允许比触发词长度多删几个字符。
    ///
    /// ★ 2026-12-03（第二次返工）：**0**。上一版是 1，理由是"那个漏出去的触发空格"——
    /// 而那个空格现在是**预装吞掉**的（见 HotkeyEngine.SpaceArm.cs），不落屏，
    /// 所以没有任何东西可以为多删一个字符辩护。
    ///
    /// 这条上界存在的意义正是"挡住算错的补偿"：组字路径的 <c>committedChars</c>
    /// 来自"整段控件文本的长度差"（`afterLen - beforeLen`），统计的是**整个控件**；
    /// 而且"让输入法提交"那一下补发的空格本身也可能被算进差值。
    /// 富文本 / 整篇可读的控件里这个差值能是十几 —— 一旦没人夹，就会删进用户正文。
    ///
    /// 多删一个字符是**数据损坏**，少删一个只是屏幕上留一个空格：两个方向不对称，
    /// 所以这里只允许"少"，不允许"多"。真机上出现"组字后多删"的现场，
    /// 请去看 CapComposingDeletes 的截断日志，而不是把这里改回 1。
    /// </summary>
    internal const int MaxDeletesOverConsumed = 0;

    /// <summary>
    /// 给组字路径的计划值套硬上界（纯函数，自检钉住）。
    ///
    /// 注意：<see cref="DecideComposingDeletes"/> 本身**不改**——它的语义是"按观察到的事实算"，
    /// 上界是"调用方对安全的兜底"，两件事分开写才看得清谁在兜谁。
    /// 截断只在"算出来比触发词还多"时发生；"取消组字后只删前缀 1 个字"那一格本来就小于上界，
    /// 夹不到它。
    ///
    /// ★ 2026-12-03（第二次返工）：上界从 `consumed + 1` 收紧到 **`consumed`**。
    /// 被夹掉的那一格是 `prefix + committedChars`：`committedChars` 是"整段控件文本的长度差"，
    /// 而"催输入法提交"那一下补发的空格**本身也可能被算进差值**。以前用 +1 放它过去，
    /// 屏幕上就少了一个正文字。现在宁可留着那个空格（用户再删一下就好）。
    ///
    /// ★ 2026-12-03（QA 静态预检）：`Math.Max(1, …)` 改成 `Math.Max(0, …)`。
    /// 原来的 `Max(1, …)` 靠"`ConsumedLength` 恒 ≥ 1"这个**外部假设**成立
    /// （`IsValidTrigger` 拒绝空串 + 匹配器对空触发词 continue）——
    /// 而这条函数的文档承诺是"返回值永远不大于 consumedLength"。两者不等价：
    /// 万一将来 `ConsumedLength` 能为 0，`Max(1,0)` 会让它**删掉 1 个正文字**。
    /// 现在上界按字面成立，不再依赖任何上游假设（自检里 `CapComposingDeletes(5, 0) == 0` 钉住）。
    /// </summary>
    internal static int CapComposingDeletes(int planned, int consumedLength)
        => Math.Min(planned, Math.Max(0, consumedLength) + MaxDeletesOverConsumed);

    /// <summary>动作队列投递：自检可以接管，用来在"已排队、未执行"这段窗口里插一脚。</summary>
    private void PostForTest(Action action)
    {
        var hook = QueueForTest;
        if (hook != null) { hook(action); return; }
        _queue.Post(action);
    }

    /// <summary>
    /// 虚拟键 → 字符（US 布局）。认不出返回 null。
    ///
    /// 不走 ToUnicodeEx：那个 API 会改变死键状态，可能干扰输入法。
    /// 这里只认最基本的 ASCII，认不出就让缓冲区断开 —— 安全优先。
    ///
    /// ★ 2026-12-13：`private` → `internal`。它是"VK → 字符"的**唯一** US 布局表，
    /// Qbar 的按键流判据（`QbarWindow.FeedPhysicalKey`）必须复用它。
    /// **禁止**在别处另写一份映射：另一份的下场是"同一个键在面板里和在记事本里产出不同字符"，
    /// 于是同一串键在两条路上判出不同结论 —— 而那正是这一轮要消灭的那种不一致。
    /// 函数体一个字都没有改。
    /// </summary>
    internal static char? AsciiCharOf(int vk, bool shift)
    {
        if (vk >= 0x41 && vk <= 0x5A) return (char)((shift ? 'A' : 'a') + (vk - 0x41));
        if (vk >= 0x30 && vk <= 0x39)
        {
            if (!shift) return (char)vk;
            const string shiftedDigits = ")!@#$%^&*(";
            return shiftedDigits[vk - 0x30];
        }

        return vk switch
        {
            0x20 => ' ',
            0xBA => shift ? ':' : ';',
            0xBB => shift ? '+' : '=',
            0xBC => shift ? '<' : ',',
            0xBD => shift ? '_' : '-',
            0xBE => shift ? '>' : '.',
            0xBF => shift ? '?' : '/',
            0xC0 => shift ? '~' : '`',
            0xDB => shift ? '{' : '[',
            0xDC => shift ? '|' : '\\',
            0xDD => shift ? '}' : ']',
            0xDE => shift ? '"' : '\'',
            _ => null,
        };
    }

    /// <summary>
    /// 仅供自检：最近一次层内按键**实际拿去查绑定**的 combo ID
    /// （`caps_w` / `caps_ctrl_k` / `caps_tab_q` …）。
    ///
    /// 存在的理由见赋值处的说明：它区分的是"拼错了修饰位"和"绑定根本不在这层"，
    /// 而这两种原因在外部表现上完全一样。只读，不参与任何判定。
    /// </summary>
    internal string? LastLayerComboForTest { get; private set; }

    private bool OnKeyDownInLayer(int vk, bool wasPhysicallyDown, string? device = null)
    {
        /* 「欠着的抬起」只在**本次按下的第一次**记账。
         *
         * 系统自动重复的 down 不能重复记账：用户可能先按住 Down 不放，
         * 再按住触发键进层 —— 这时 Down 的原始 down 早就放给前台了，
         * 若在层内把它的每个重复 down 都记成"按下被吞过"，
         * 松手时那次 up 就会被补吞，前台只收到 down、收不到 up
         * （游戏 / 远程桌面会一直认为这个键按着）。
         * wasPhysicallyDown 正是"这不可能是第一次按下"的判据。 */
        void OweUp(int code)
        {
            if (!wasPhysicallyDown) _swallowedUp.TryAdd(code, 0);
        }

        /* 修饰键单键绑定：caps_lalt = 只看文件夹 这类。
         *
         * 修饰键在本函数开头只"记状态 + 吞掉"就返回，压根走不到下面的 combo 查找，
         * 于是 combo 里只有修饰键的绑定永远命中不了 —— 用户按 Caps+LAlt，
         * 面板什么都不会弹（他就说成"这个功能没实现"）。
         *
         * 这里在记录状态之后补一次查找：用"其余修饰键 + 本键名"拼 combo。
         * 一个修饰键可能以具体码（0xA4 LAlt）或通用码（0x12 Alt）到来，
         * 两种名字都试一遍，谁绑了算谁。 */
        void TryModifierBinding(KeyModifiers exclude, params string[] names)
        {
            KeyModifiers others = KeyModifiers.None;
            if (_ctrlDown) others |= KeyModifiers.Ctrl;
            if (_shiftDown) others |= KeyModifiers.Shift;
            if (_laltDown) others |= KeyModifiers.Alt;
            if (_lwinDown || _rwinDown) others |= KeyModifiers.Win;
            others &= ~exclude;      // 它自己不算"别的修饰键"

            var settings = _settings();
            foreach (string name in names)
            {
                if (string.IsNullOrEmpty(name)) continue;
                string id = KeyName.BuildComboEx(others, name);
                KeyBinding? hit = FindInLayer(settings, _activeLayer, id, device);
                if (hit == null || !hit.IsBound) continue;

                // 具体码与通用码打的是同一条绑定：只执行一次
                if (string.Equals(id, _lastModifierCombo, StringComparison.OrdinalIgnoreCase) &&
                    (DateTime.Now - _lastModifierAt).TotalMilliseconds < 250) return;
                _lastModifierCombo = id;
                _lastModifierAt = DateTime.Now;

                ExecuteBinding(hit, vk, oweUp: !wasPhysicallyDown);
                return;
            }
        }

        /* 修饰键：记录状态并吞掉（否则会触发系统级 Alt / Win 菜单）。
         *
         * ⚠ 左右与通用码都要认。早先只认 LControl/LShift/LMenu：
         *   · 按**右** Ctrl 组合会去查无修饰的 caps_k，绑了就错误执行；
         *   · 部分键盘/驱动只发 0x11/0x10/0x12 这三个通用码，
         *     完全没有分支处理，组合键永远拼不出来。 */
        if (vk is VK.LMenu or VK.RMenu or 0x12)
        {
            _laltDown = true;
            OweUp(vk);
            TryModifierBinding(KeyModifiers.Alt, KeyName.NameOf(vk) ?? "", "alt", "lalt", "ralt");
            return true;
        }
        if (vk is VK.LWin or VK.RWin)
        {
            if (vk == VK.LWin) _lwinDown = true; else _rwinDown = true;
            OweUp(vk);
            TryModifierBinding(KeyModifiers.Win, KeyName.NameOf(vk) ?? "");
            return true;
        }
        if (vk is VK.LControl or VK.RControl or 0x11)
        {
            _ctrlDown = true;
            OweUp(vk);
            TryModifierBinding(KeyModifiers.Ctrl, KeyName.NameOf(vk) ?? "", "ctrl", "lctrl", "rctrl");
            return true;
        }
        if (vk is VK.LShift or VK.RShift or 0x10)
        {
            _shiftDown = true;
            OweUp(vk);
            TryModifierBinding(KeyModifiers.Shift, KeyName.NameOf(vk) ?? "", "shift", "lshift", "rshift");
            return true;
        }

        /* ---- 安全阀：Esc 永远退出层 ----
         *
         * 层里"没绑定的键也吞掉"，一旦状态卡住，用户会觉得整个键盘失灵，
         * 只能退出程序。给一个一定能按到的出口：Esc。
         * 吞掉它（不发给前台），避免 Esc 在游戏/对话框里触发别的行为。 */
        if (vk == VK.Escape)
        {
            CoreLog.Info("层里按了 Esc：退出层");
            ResetTriggerState("按 Esc 退出层");
            return true;
        }

        string? keyName = KeyName.NameOf(vk);

        /* 不认识的键（键名表里没有）→ 同样吞掉。
         *
         * 用户的要求是"按住触发键时，按的任何键都是层的按键；层里没绑定
         * 就等于空操作"。以前这里放行，结果是按了个没收录的键会漏到前台，
         * 和"层完全接管键盘"的预期不符。 */
        if (keyName == null)
        {
            _usedOtherKey = true;
            _swallowedDown.TryAdd(vk, 0);
            OweUp(vk);
            return true;
        }

        /* 用物理状态校正一遍修饰键标记再拼 combo。
         * 漏掉一次修饰键抬起事件就会让整层的组合键永久错位
         * （全部拼成 caps_ctrl_xxx），这里是唯一的纠偏机会。 */
        SyncModifierFlagsWithPhysical();

        var settings = _settings();

        /* ---- 子层键：可以是任意物理键（Tab / CapsLock / F13…） ----
         *
         * 早期的"层内修饰键"只认 Ctrl/Shift/Alt/Win 四个修饰键；
         * 现在子层键允许任意键，所以要先检查这个键是不是当前层配置的子层键。
         *
         * 命中就**吞掉并记住**，接下来的按键会带上这个前缀去查绑定
         * （例如 Tab 子层 + Q → caps_tab_q）。 */
        /* 已按住的子层键的**系统自动重复**：直接吞掉。
         *
         * 不能让它落进下面的 combo 查找 —— 那会把重复 down 拼成
         * caps_tab_tab 这种不存在的组合键；万一用户真的绑了这个 ID，
         * 按住子层键就会反复触发它。 */
        if (!string.IsNullOrEmpty(_subLayerKeyDown) &&
            string.Equals(keyName, _subLayerKeyDown, StringComparison.OrdinalIgnoreCase))
        {
            _swallowedDown.TryAdd(vk, 0);
            OweUp(vk);
            return true;
        }

        if (string.IsNullOrEmpty(_subLayerKeyDown) && IsSubLayerKey(settings, keyName))
        {
            _subLayerKeyDown = keyName;
            _swallowedDown.TryAdd(vk, 0);   // 记下 down：抬起时成对清理、重复时能被识别
            OweUp(vk);
            SubLayerChanged?.Invoke(keyName);
            return true;
        }

        var mods = KeyModifiers.None;
        if (_laltDown) mods |= KeyModifiers.Alt;
        if (_lwinDown || _rwinDown) mods |= KeyModifiers.Win;
        if (_ctrlDown) mods |= KeyModifiers.Ctrl;
        if (_shiftDown) mods |= KeyModifiers.Shift;

        /* 有非修饰键子层按住时，只查"子层前缀 + 键"的绑定。
         *
         * **不再回退**到普通查法 —— 这一条和触发层保持同一套语义：
         * 按住子层键 = 键盘交给这个子层，子层里没绑就是空操作。
         * 以前会在子层查不到时退回 caps_q，于是"子层里没绑的键"
         * 会去执行基础层的功能，用户看到的就是"子层根本没生效"。
         *
         * ⚠ 修饰键子层（ctrl / ctrl_shift）本来就在 combo 里带上修饰前缀，
         * 走的是下面的 comboId，不受这条影响。 */
        string comboId = KeyName.BuildComboEx(mods, keyName);

        /* 真正拿去查表的那一个 id（带子层前缀时和 comboId 不同）。
         * 单独留一个变量：下面的自检缝与诊断日志写的都是**查表的那个字符串**，
         * 而不是"按到的键拼出来的字符串" —— 前者才是能对上配置的那一个。 */
        string lookupId = string.IsNullOrEmpty(_subLayerKeyDown)
            ? comboId
            : ComboForSubLayer(_subLayerKeyDown, mods, keyName);

        /* 仅供自检：记下"这一颗键到底按哪个 combo 去查了"。
         *
         * 用户报「右 Alt 当触发键、层里按 W 什么都没发生，反而打出了 w」时，
         * 唯一能分辨的判据就是这里拼出来的字符串是 `caps_w` 还是
         * `caps_lalt_w` —— 外面看两个现象一模一样（都是"没执行 + 漏了字符"）。
         * 没有这个缝，自检只能断言"动作执行了没"，一旦出现回归还要靠人肉猜。 */
        LastLayerComboForTest = lookupId;

        KeyBinding? binding = FindInLayer(settings, _activeLayer, lookupId, device);

        if (binding == null || !binding.IsBound)
        {
            /* 层内没有绑定的键 → **吞掉**，恢复成"按了什么都不发生"。
             *
             * v4.5.4 按用户要求改了语义：按住触发键 = 键盘完全交给这一层。
             *   · 绑了功能 → 执行功能；
             *   · 没绑    → 空操作（既不执行功能，也不恢复原生输入）。
             *
             * 以前这里是 return false（放行），于是"按住触发键按个没绑的键"
             * 会打出原字符 —— 用户的原话是"只会恢复成按键原有的功能"，
             * 他认为这是错的：层的语义应该是接管，而不是"没绑就漏过去"。
             *
             * up 事件也要一起吞：只吞 down 会让前台程序收到"没有按下过
             * 的抬起"，个别程序（游戏、远程桌面）会因此判定输入异常。 */
            _usedOtherKey = true;
            _swallowedDown.TryAdd(vk, 0);
            OweUp(vk);
            return true;
        }

        /* ---- 诊断：这一条功能是被**哪个 combo / 哪颗键**点着的 ----
         *
         * 为什么必须有这一行：`AppHost.InvokeAction` 的 `动作：winTransparent`
         * 只说了"执行了什么"，没说"拿哪个组合键查到的"。用户报
         * 「我根本没按 F4，窗口却变透明了」时，能分辨
         *   · 真的按到了 F4（vk=0x73），还是
         *   · 别的键被拼成了 caps_f4（修饰键状态脏、子层前缀残留……）
         * 的信息**只有**这里拼出来的字符串和 vk。
         *
         * 2026-12-14 现场就是卡在这一步：日志里只有
         *   `触发键 capslock 期间按了其它键，立即进入第 1 层`
         *   `动作：winTransparent`
         * 两条连在一起，看不出那颗键的 vk 是多少，只能靠猜。
         *
         * 只在**真的命中绑定**时写（层里没绑的键是常态、不进日志），
         * 用户平时几乎看不到，出事时是一条就能定案的证据。 */
        CoreLog.Info($"[层] 第 {_activeLayer} 层 {lookupId} → {binding.Action}" +
                     $"（vk=0x{vk:X2} {keyName}{(wasPhysicallyDown ? " 自动重复" : "")}" +
                     $"{(_foreignInjectThisEvent ? " 外部注入" : "")}" +
                     $"{(string.IsNullOrEmpty(_subLayerKeyDown) ? "" : $" 子层={_subLayerKeyDown}")}）");

        return ExecuteBinding(binding, vk, oweUp: !wasPhysicallyDown);
    }

    /// <summary>
    /// 执行一条绑定：动作节流、吞键记账、连续量动作登记，然后返回 true（吞掉这个键）。
    ///
    /// 抽出来是因为「原键替换层」要走**完全一样**的执行路径 —— 层里能做的
    /// （可重复动作、连续量、150ms 去重）替换层里也能做，用户不该感到两套语义。
    /// 唯一的前提是调用方已经决定"这个键归这条绑定管"。
    /// </summary>
    private bool ExecuteBinding(KeyBinding binding, int vk, bool oweUp)
    {
        var settings = _settings();

        string action = binding.Action;
        string arg = binding.Arg;

        bool canRepeat = settings.Global.RepeatWhenHeld && IsRepeatable(action);
        bool isRepeat = _swallowedDown.ContainsKey(vk);
        if (isRepeat)
        {
            /* 连续量动作由引擎自己的计时器驱动，系统的自动重复一律吞掉。
             * 两套节奏叠在一起会变成"按住后突然加速"，而且速率随
             * 用户的键盘设置变化，完全不可控。 */
            if (IsContinuous(action)) return true;
            if (!canRepeat) return true;
            if (vk == _lastRepeatVk && (DateTime.Now - _lastRepeatTime).TotalMilliseconds < 28) return true;
            _lastRepeatTime = DateTime.Now;
        }

        _lastRepeatVk = vk;
        _swallowedDown.TryAdd(vk, 0);
        /* 「欠着的抬起」只在**本次按下的第一次**记账（见 OnKeyDownInLayer 里的同名逻辑）：
         * 系统自动重复的 down 不能重复记账，否则松手时补吞一个前台从没收到过的 up。 */
        if (oweUp) _swallowedUp.TryAdd(vk, 0);
        _usedCombo = true;

        /* 同一个动作在 150ms 内重复请求 → 丢弃。
         *
         * 防御的是"同一时刻有两个钩子/两套引擎"这类事故：一个按键被两边各执行一次，
         * 用户看到的就是"按一下冒出来两个 QQ"。
         * 连续量动作（音量/亮度）和可重复动作（方向键）不参与去重，它们本来就是高频的。 */
        if (!IsContinuous(action) && !IsRepeatable(action) && IsDuplicateAction(action, arg))
        {
            CoreLog.Info($"动作去重：{action}（150ms 内重复请求，已忽略）");
            return true;
        }

        _queue.Post(() =>
        {
            try
            {
                _invoke(action, arg);
                ActionTriggered?.Invoke(action);
            }
            catch (Exception ex) { CoreLog.Error($"动作 {action} 执行失败", ex); }
        });

        /* 连续量动作：记下这一笔，之后由计时器按固定节奏一直执行，
         * 直到**这个键**松开。用户看到的就是"按住音量键，音量一条线地涨"。
         *
         * 每个键各存一份，而不是共用一个槽位：按住亮度+ 的时候再按音量+，
         * 两个键都应该继续各自生效（旧实现里后者会把前者顶掉，
         * 松开其中一个就把另一条也停了）。 */
        if (IsContinuous(action))
        {
            var state = new RepeatState
            {
                Action = action,
                /* 连续重复明确传 1：动作自己就知道"这一步要细调"。
                 *
                 * 以前靠"距上次调用的时间差"去猜是不是连发，结果调度一抖
                 * 就会猜错 —— 长按中途突然跳一大格，看起来一格一格地顿。 */
                Arg = "1",
                StartedAt = DateTime.Now,
                NextAt = DateTime.Now.AddMilliseconds(RepeatDelayMs),
            };
            lock (_repeatGate) _repeats[vk] = state;
        }

        return true;
    }

    /// <summary>层模式下松开某个键。返回 true 表示吞掉。</summary>
    private bool OnKeyUpInLayer(int vk, string? device = null)
    {
        bool swallow = _swallowedUp.TryRemove(vk, out _);
        _swallowedDown.TryRemove(vk, out _);

        // 松开就停：只停这个键，其它还按着的连续键照旧
        StopContinuousRepeat(vk);

        /* 非修饰键的子层键松开 → 清掉前缀状态。
         *
         * 不清的话，用户按了 Tab 子层再松开，之后按任何键都会被拼成
         * caps_tab_xxx，看起来就是"Tab 子层粘住了"。 */
        if (!string.IsNullOrEmpty(_subLayerKeyDown) &&
            string.Equals(KeyName.NameOf(vk), _subLayerKeyDown, StringComparison.OrdinalIgnoreCase))
        {
            _subLayerKeyDown = "";
            SubLayerChanged?.Invoke("");
        }

        /* ⚠ 左右修饰键和通用码都要清。
         *
         * 早先只写 LControl/LShift/LMenu —— 用户按**右** Ctrl 组合后松手，
         * _ctrlDown 还是 true，之后按任何键都会被拼成 Ctrl 组合键
         * （caps_ctrl_q 之类），看起来就是"组合键时灵时不灵"。
         * 很多人习惯用右手小指按右 Ctrl，这条路径并不罕见。 */
        if (vk is VK.LMenu or VK.RMenu or 0x12) _laltDown = false;
        if (vk is VK.LWin or VK.RWin) { _lwinDown = false; _rwinDown = false; }
        if (vk is VK.LControl or VK.RControl or 0x11) _ctrlDown = false;
        if (vk is VK.LShift or VK.RShift or 0x10) _shiftDown = false;

        return swallow;
    }



    /// <summary>
    /// 把"执行了什么动作"记进日志。
    ///
    /// 用户报"启动后莫名打出一个字母"时，日志里能直接看到是不是某个动作被触发；
    /// 干跑（自检/渲染）不记，免得刷屏。
    /// </summary>
    private static void LogAction(string action, string arg)
    {
        if (InputSender.DryRun) return;
        try
        {
            CoreLog.Info(arg.Length == 0 ? $"[动作] {action}" : $"[动作] {action} {arg}");
        }
        catch { }
    }

    private Dictionary<string, KeyBinding>? LayerBindingMap(AppSettings s, int layerId)
    {
        var layer = s.Layers.FirstOrDefault(l => l.Id == layerId);
        List<KeyBinding>? keys = layer?.Keys;
        if (keys == null || keys.Count == 0)
            keys = layerId == 1 ? s.Keys : null;      // 老设置没有层结构时，Keys 即第 1 层
        if (keys == null) return null;

        int version = s.Global?.BindingsVersion ?? 0;

        if (_layerMapCache.TryGetValue(layerId, out var cached)
            && ReferenceEquals(cached.Src, keys)
            && cached.Map.Count == keys.Count
            && cached.Version == version)
            return cached.Map;

        var map = new Dictionary<string, KeyBinding>(keys.Count, StringComparer.OrdinalIgnoreCase);
        foreach (var k in keys)
        {
            if (string.IsNullOrEmpty(k.Combo)) continue;
            map[k.Combo] = k;      // 重复时保留最后一条，与 SettingsStore.Normalize 的行为一致
        }

        _layerMapCache[layerId] = (map, keys, version);
        return map;
    }

    private void OnWheel(int direction, bool shift, bool ctrl)
    {
        if (!_triggerHeld || !_layerActive || !Enabled || Suspended) return;

        // 滚轮事件不走 OnKeyEvent，修饰键状态同样要用物理状态校正
        SyncModifierFlagsWithPhysical();
        if (!_laltDown) return;
        var settings = _settings();
        string combo = direction > 0 ? "caps_lalt_wheelUp" : "caps_lalt_wheelDown";
        var binding = FindInLayer(settings, _activeLayer, combo);
        if (binding == null || !binding.IsBound) return;
        _usedCombo = true;
        _queue.Post(() => _invoke(binding.Action, binding.Arg));
    }

    /// <summary>
    /// 这个方向/轴向的滚轮现在是不是被触发键绑定占着（只读判断，不执行动作）。
    ///
    /// 平滑滚动在吞滚轮之前必须问一句：一旦它把真滚轮吞掉，注入回来的事件带着
    /// 注入标记，<see cref="OnWheel"/> 再也收不到 —— 用户会觉得"Caps+Alt+滚轮
    /// 在开了平滑滚动之后就失灵了"。判断条件与 <see cref="OnWheel"/> 一字不差。
    ///
    /// ★ v1.9.43：<paramref name="horizontal"/> 以前根本没参与，于是横向事件拿着自己的
    /// 符号去问**竖向**的组合名，Caps+Alt+横拨 的绑定被平滑静默吞掉。横向的组合名
    /// 来自另一条投递路：<c>KeyboardHook.cs:1255-1263</c> 把 <c>WM_MOUSEHWHEEL</c> 拆成
    /// 按下+抬起两条送进 <c>MouseButtonEvent</c>（VK = <c>wheelRight</c>/<c>wheelLeft</c>），
    /// 再经 <c>KeyName.BuildComboEx(Alt, "wheelLeft|Right")</c> 拼成
    /// <c>caps_lalt_wheelLeft</c> / <c>caps_lalt_wheelRight</c> —— 两边必须同源。
    /// </summary>
    public bool HasWheelBinding(int direction, bool horizontal = false)
    {
        if (!_triggerHeld || !_layerActive || !Enabled || Suspended) return false;

        SyncModifierFlagsWithPhysical();
        if (!_laltDown) return false;
        var settings = _settings();
        string combo = horizontal
            ? (direction > 0 ? "caps_lalt_wheelRight" : "caps_lalt_wheelLeft")
            : (direction > 0 ? "caps_lalt_wheelUp" : "caps_lalt_wheelDown");
        var binding = FindInLayer(settings, _activeLayer, combo);
        return binding is { IsBound: true };
    }

    /// <summary>
    /// 该动作是否适合长按自动重复。
    /// </summary>
    public static bool IsRepeatable(string action) => action switch
    {
        "moveLeft" or "moveRight" or "moveUp" or "moveDown" => true,
        "moveWordLeft" or "moveWordRight" => true,
        "pageUp" or "pageDown" or "pageMoveLineUp" or "pageMoveLineDown" => true,
        "selectLeft" or "selectRight" or "selectUp" or "selectDown" => true,
        "selectWordLeft" or "selectWordRight" => true,
        "backspace" or "delete" or "deleteWord" or "forwardDeleteWord" => true,
        "mouseLeft" or "mouseRight" or "mouseUp" or "mouseDown" => true,
        "wheelUp" or "wheelDown" => true,
        _ => false,
    };

    public void Dispose()
    {
        /* ★ 2026-12-03（v2）：退出前先把"预装吞空格"撤掉。
         * 进程要退了，钩子马上消失；但宿主/托盘重启的窗口里，原生库可能还活着
         * （`NativeHook` 是静态的）—— 留着那一位就是"退出后空格失灵"。
         * 放在最前面：后面的 ReleaseRemappedKeys 可能抛，不能让顺序决定这张表的命运。 */
        try { DisarmSnippetSpace("引擎退出"); } catch (Exception ex) { CoreLog.Swallow(ex, "退出时撤掉预装吞空格"); }

        /* 先松改键目标键，再卸钩子 —— 顺序反了就没机会补发了（钩子没了，
         * 但系统里那个目标键还按着）。 */
        try { ReleaseRemappedKeys(); } catch (Exception ex) { CoreLog.Swallow(ex, "退出时松开改键目标键"); }

        /* 静态闸门的事件必须退订：自检会造很多短命引擎，
         * 不退订就会攒下一串死引擎，每次开关菜单都白跑一遍。 */
        try { PopupInputGate.Changed -= OnPopupGateChanged; } catch { }

        if (_holdTimer != null)
        {
            _holdTimer.Stop();
            _holdTimer = null;
        }
        _hook.Dispose();
        _physDown.Clear();
    }
}
