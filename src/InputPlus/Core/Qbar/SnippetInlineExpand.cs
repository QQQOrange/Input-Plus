using System;
using System.Collections.Generic;
using System.Linq;
using InputPlus.Core.Input;
using InputPlus.Core.Settings;

namespace InputPlus.Core.Qbar;

/// <summary>
/// 一次「就地展开」的结果：换好的整段文本 + 要替换的那一段位置 + 命中的那条片段。
///
/// 用 <c>readonly record struct</c> 而不是 class：这是"文本变了"的一瞬间在栈上过一下的小值，
/// 调用方（Qbar 的 TextChanged）拿到就立刻用掉，不该顺手产生垃圾。
/// </summary>
/// <param name="Text">替换之后的整段文本（已经包含"触发词 + 分隔符 → 正文"这一步）。</param>
/// <param name="Snippet">命中的片段（调用方要拿它记使用次数）。</param>
/// <param name="Trigger">命中的触发词原文（日志用）。</param>
/// <param name="TriggerLength">屏幕上属于触发词的字符数（= 切片用掉的长度）。</param>
public readonly record struct InlineSnippetResult(
    string Text, Snippet Snippet, string Trigger, int TriggerLength);

/// <summary>
/// 一次就地展开**为什么**没成（或成了）—— <see cref="SnippetInlineExpand.TryApplyDetailed"/> 的答案。
///
/// 为什么需要这个类型：`TryApply` 只有一个 `null`，却把**八种**完全不同的失败原因压成同一个字。
/// 用户报"面板里用全角符号打别名不展开"时，`CLP_QBTEXT=1` 只写下一行 `命中=否` ——
/// 于是「没有分隔符」（输入法把空格拿去提交组字 / 我们的判据没认出来，与
/// <see cref="SnippetInlineExpand.TryApply"/> 的判定无关）和「匹配不上」
/// （前缀表 / 词边界 / 停用 / ExpandOnSpace 关）在日志里长得一模一样。
/// 前两轮修复都因为分不开这一点停在猜上。给每一个 `null` 出口起个名字，
/// 是唯一能让**下一次真机日志**说话的办法。
///
/// ⚠ 这个枚举**不参与判定**：同一个输入下，<see cref="Ok"/> 当且仅当
/// <c>TryApply</c> 返回非 null，其余成员一律对应它的某一个 `null` 出口。
/// 它只是"给同一批出口贴名字"，不是新规则 —— 想放宽/收紧展开条件的人请别从这里下手。
/// </summary>
public enum InlineExpandReason
{
    /// <summary>展开成功（<see cref="InlineExpandAttempt.Result"/> 非 null 的唯一一格）。</summary>
    Ok = 0,

    /// <summary>
    /// 文本是空串 / null：连"尾巴"都没有，压根没走到分隔符判定。
    ///
    /// 和 <see cref="NoSeparator"/> 分开记：Qbar 那边遇到空输入会先自己早退（`WindowEmptyText`），
    /// 所以这一格出现就说明判定被**别的**调用方拿着空文本调了 —— 那种事只有一种成因，值得单独一个名字。
    /// </summary>
    EmptyInput = 1,

    /// <summary>
    /// 尾部没有分隔符，且调用方也没在等分隔符（<c>separatorPending == false</c>）。
    ///
    /// 这一格是"用户还没按空格"和"按了但那个信号丢了"的**分水岭**：
    /// 前者正常，后者就是 2026-12-03 那次 bug 的形状（输入法把空格拿去提交组字）。
    /// </summary>
    NoSeparator = 2,

    /// <summary>用户把「按空格展开」关了（<see cref="HotstringOptions.ExpandOnSpace"/> = false）。</summary>
    ExpandOnSpaceOff = 3,

    /// <summary>一条片段都没配（或者配置对象是 null = 没读出来）。</summary>
    NoSnippets = 4,

    /// <summary>前缀过滤之后一条候选都不剩：触发词不在前缀表里，连候选都不算。</summary>
    PrefixFilteredOut = 5,

    /// <summary>交给 <see cref="SnippetMatcher.MatchSpan"/> 之后没命中（词边界 / 长度 / 停用 / 后缀不符）。</summary>
    NoMatch = 6,

    /// <summary>
    /// 命中了但 `ConsumedLength` 不自洽（≤0 或大于探针长度）。
    ///
    /// 正常配置走不到：它是"匹配器给的记账长度"和"这里的切片下标"口径不一致时的哨兵。
    /// 真出现了说明匹配规则被改过（那时宁可这次不展开，也不能按错的下标切字符串）。
    /// </summary>
    BadConsumed = 7,

    /// <summary>展开结果与原文逐字相同：不写控件（免得白动 Undo 栈和光标）。</summary>
    SameText = 8,
}

/// <summary>
/// 一次就地展开判定的**完整**答案：结果 + 原因。
///
/// 用 `readonly record struct` 的理由同 <see cref="InlineSnippetResult"/>：这是 TextChanged
/// 一瞬之间在栈上过一下的小值；而且**失败**是常态（绝大多数文本变化都不该展开），
/// 给它单独一个返回值形状比在 QbarWindow 里各写一份"猜原因"的 if 链可靠得多。
/// </summary>
/// <param name="Result">成功时的展开结果；失败时 null（与 <c>TryApply</c> 的返回值逐字同值）。</param>
/// <param name="Reason">为什么成了 / 为什么没成（见 <see cref="InlineExpandReason"/>）。</param>
public readonly record struct InlineExpandAttempt(InlineSnippetResult? Result, InlineExpandReason Reason);

/// <summary>
/// Qbar 搜索框里的**就地**别名展开：把「触发词 + 分隔符」换成片段正文。
///
/// ## 为什么在 Qbar 里另做一条路
///
/// Qbar 的输入框是本进程的 WPF `TextBox` —— 文本就在手上，展开就是一次字符串手术。
/// 而引擎那条链走的是"全局钩子 → 物理键缓冲 → 回删 → 剪贴板/Unicode 注入"：
/// 它要猜"屏幕上现在有什么""删几个字符""输入法有没有把字母留在组字串里"，
/// 而这三件事在 Qbar 里**全都不必猜**。
///
/// 用户报的那次现场（2026-12-03）更直接：低级键盘钩子在 Qbar 前台时整条不投递
/// （`installed=True eventCount=0`，同一时刻 Raw Input 却把 `;ipdv` 全收到了），
/// 兜底要等 1 秒静默期再把**过期的**键流补喂进缓冲 —— 于是展开发生在用户
/// 已经接着打别的东西之后。用户的原话是「不能在 Qbar 弹窗里面使用别名」。
///
/// ## 两条必须守住的规矩
///
/// 1. **匹配规则一个字都不许另写**。全部转给 <see cref="SnippetMatcher.MatchSpan"/>：
///    全角折叠、大小写不敏感、最长优先、词边界，一条不落地继承。另写一套的结果是
///    "同一个触发词在 Qbar 里能触发、在记事本里不能"，用户既理解不了也没法自查。
/// 2. **纯函数**（无 UI、无 IO、无静态状态）。它被 Qbar 的 TextChanged 直接调用，
///    也被 `--selftest` 逐条钉住 —— 这条规则写错的代价是"用户在搜索框里打字，
///    突然被替换成一段别的东西"，比不展开严重得多。
/// </summary>
public static class SnippetInlineExpand
{
    /// <summary>
    /// 这个字符算不算"分隔符"（= 用户按了空格）。
    ///
    /// **按折叠加判**：全角空格（U+3000）在中文输入法下就是"按了空格"，
    /// <see cref="SnippetMatcher.Fold(char)"/> 之后同样是半角 —— 和匹配器处理
    /// 全角标点是同一套口径。只认空格，不认回车/Tab：那两个在 Qbar 里是
    /// "执行选中项"和"补全"的按键，不该顺手把搜索框的文字改掉。
    /// </summary>
    public static bool IsSeparator(char c) => SnippetMatcher.Fold(c) == ' ';

    /// <summary>
    /// 试着就地展开一次 —— **整个就地展开只有这一条判定**。
    ///
    /// Qbar 那边有两个入口（`PreviewKeyDown` 拦空格 / `TextChanged`＋组字提交），
    /// 但它们手上掌握的只是"分隔符有没有落进控件"这一点差别，判定与替换必须完全一致。
    /// 所以两个入口都调到这里，靠 <paramref name="separatorPending"/> 表达差别 ——
    /// 不是为了省代码，而是因为分成两个公开方法之后，早晚会有人在其中一个里
    /// 补一条规则而忘了另一个（那时表现是"某种打字方式下不展开"，极难查）。
    ///
    /// ⚠ 反过来说：**只挂 `TextChanged` 是不够的** —— 输入法会把那颗空格拿去提交组字，
    /// 它从来不会作为字符落进控件（实测见 `separatorPending` 的说明）。
    ///
    /// @return null = 不该展开（没有分隔符也没在等分隔符 / 没有命中 / 结果与原文相同）；
    ///         否则给出换好的整段文本。
    ///
    /// ★ 2026-12-13：想同时拿到**"为什么"**（排查"面板里别名不展开"要的那一份证据），
    /// 用 <see cref="TryApplyDetailed"/> —— 本方法就是它的**一行包装**，两者不可能给出不同结论。
    /// </summary>
    /// <param name="text">输入框里的完整文本。</param>
    /// <param name="snippets">全部片段（还没做前缀过滤，这里会做）。</param>
    /// <param name="opt">别名全局设置；null 按默认值（= 空格展开、吞掉那个空格）。</param>
    /// <param name="separatorPending">
    /// true = 分隔符还**没有**落进控件（用户刚按下空格 / 输入法正准备提交组字）。
    ///
    /// 现场证据（2026-12-03，`CLP_QBTEXT=1`）：Qbar 里那颗空格**到不了 TextBox** ——
    /// 文本从 `；ipdv` 直接跳到下一轮的 `；ipdv；`，中间那颗空格一个字符都没落进来
    /// （中文输入法把它拿去提交组字了）。只在"尾部已有空格"时判定的写法，
    /// 在真机上永远等不到那个条件。
    /// </param>
    public static InlineSnippetResult? TryApply(
        string? text, IEnumerable<Snippet>? snippets, HotstringOptions? opt,
        bool separatorPending = false)
        => TryApplyDetailed(text, snippets, opt, separatorPending).Result;

    /// <summary>
    /// 与 <see cref="TryApply"/> **同一次判定**，但把"为什么"也交出来
    /// （见 <see cref="InlineExpandReason"/>；`CLP_QBTEXT=1` 的 `原因=` 就是它的名字）。
    ///
    /// 为什么不是让调用方自己看返回值猜原因：`null` 有**八种**来法，
    /// 而"猜"的那份代码长在 QbarWindow 里 —— 它看不见前缀表、看不见 `ExpandOnSpace`、
    /// 也看不见 `ConsumedLength`，猜出来的原因必然是错的（前两轮日志里的 `命中=否`
    /// 混着八种情况，就是这么来的）。
    ///
    /// 判定与手术一个字都没有另写：`TryApply` 已经改成这个方法的**一行包装**，
    /// 两条 API 只可能给出同一个结论（`--selftest` 逐格钉住这一点）。
    /// </summary>
    /// <param name="text">输入框里的完整文本。</param>
    /// <param name="snippets">全部片段（还没做前缀过滤，这里会做）。</param>
    /// <param name="opt">别名全局设置；null 按默认值（= 空格展开、吞掉那个空格）。</param>
    /// <param name="separatorPending">true = 分隔符还**没有**落进控件（见 <see cref="TryApply"/>）。</param>
    public static InlineExpandAttempt TryApplyDetailed(
        string? text, IEnumerable<Snippet>? snippets, HotstringOptions? opt,
        bool separatorPending = false)
    {
        if (string.IsNullOrEmpty(text))
        {
            return new InlineExpandAttempt(null, InlineExpandReason.EmptyInput);
        }

        if (snippets == null)
        {
            /* 配置没读出来 —— 语义上"也没有任何候选"，和空列表共用 `NoSnippets`。
             * 真机上要分清是哪一种很容易：日志里那行的 `条目=-1` 就是"配置是 null"，
             * `条目=0` 才是"用户一条都没配"。 */
            return new InlineExpandAttempt(null, InlineExpandReason.NoSnippets);
        }

        /* 优先按"分隔符已经在文本里"解释：那条路的语义最严格（真的是用户打的空格）。 */
        if (text!.Length >= 2 && IsSeparator(text[text.Length - 1]))
        {
            return TryMatchDetailed(text.Substring(0, text.Length - 1), text, snippets, opt);
        }

        return separatorPending
            ? TryMatchDetailed(text, text, snippets, opt)
            : new InlineExpandAttempt(null, InlineExpandReason.NoSeparator);
    }

    /// <summary>
    /// 两条路共用的判定 + 字符串手术（每个出口都带着自己的原因，见 <see cref="InlineExpandReason"/>）。
    /// </summary>
    /// <param name="probe">要交给匹配器的那段文本（已去掉分隔符）。</param>
    /// <param name="whole">控件里的完整文本（只用于"结果是否与原文相同"那一格）。</param>
    private static InlineExpandAttempt TryMatchDetailed(
        string probe, string whole, IEnumerable<Snippet> snippets, HotstringOptions? opt)
    {
        var options = opt ?? new HotstringOptions();

        /* 用户把「按空格展开」关掉了：**与引擎同一套语义**，这里也不展开。
         * 那条配置的意思是"空格不参与别名"，我们不该在 Qbar 里偷偷改写它 ——
         * 否则同一个用户在记事本里得到的行为和在面板里不一样，更难理解。 */
        if (!options.ExpandOnSpace)
        {
            return new InlineExpandAttempt(null, InlineExpandReason.ExpandOnSpaceOff);
        }

        var all = snippets as IList<Snippet> ?? snippets.ToList();
        if (all.Count == 0)
        {
            return new InlineExpandAttempt(null, InlineExpandReason.NoSnippets);
        }

        /* 前缀过滤与引擎 `ObserveSnippet` 的 ② 逐字一致：前缀可以配好几个
         * （`;` `/` `、` 都行），不在前缀表里的条目连候选都不算。 */
        var prefixes = options.EffectivePrefixes;
        List<Snippet> list = prefixes.Count == 0
            ? all.ToList()
            : all.Where(x => SnippetMatcher.StartsWithAnyPrefix(x.Trigger, prefixes)).ToList();
        if (list.Count == 0)
        {
            return new InlineExpandAttempt(null, InlineExpandReason.PrefixFilteredOut);
        }

        /* 只把最后 64 个字符交给匹配器（和引擎的缓冲窗口同一个上限）：
         * 搜索框里可能有上万字，整段折一遍纯属浪费。 */
        string tail = SnippetMatcher.Trim(probe);

        /* AllowedIn 的 process 传 **null = fail open**。
         *
         * 为什么不按"当前前台进程"过滤：Qbar 自己就是前台，进程名是 inputplus.exe，
         * 拿它去比用户写的 `code.exe` 只会一条都不匹配 —— 用户在面板里一条别名都用不了。
         * null 走的正是匹配器里既有的"拿不到前台就放行"那条语义。
         *
         * 那"只在某程序里展开"的限制会不会被绕过？不会（也不会造成误伤）：
         * 面板里展开出来的内容要先回车粘贴，才会落到目标程序；而**粘贴不经过片段判定**。
         * 用户真的想按程序区分，依然由引擎那条链在目标程序里负责。 */
        SnippetMatch? hit = SnippetMatcher.MatchSpan(list, tail, null);
        if (hit == null)
        {
            return new InlineExpandAttempt(null, InlineExpandReason.NoMatch);
        }

        Snippet snippet = hit.Value.Snippet;
        string trigger = snippet.Trigger ?? "";

        /* 折叠是 1:1 的（<see cref="SnippetMatcher.Fold(char)"/>），所以
         * `ConsumedLength` 恒等于屏幕上真实属于触发词的那几个字符 ——
         * 直接用下标切片就是对的，不需要像引擎那样去猜"输入法有没有把字母
         * 留在组字串里"（组字串根本没进过这里：TextChanged 只在文字落进控件之后才发）。 */
        int consumed = hit.Value.ConsumedLength;
        if (consumed <= 0 || consumed > probe.Length)
        {
            return new InlineExpandAttempt(null, InlineExpandReason.BadConsumed);
        }

        int start = probe.Length - consumed;
        string replacement = snippet.Text ?? "";

        /* SwallowSpace：默认"替换掉那个空格"。关掉它的人要的是"保留那个空格"，
         * 那就把分隔符留在正文后面（和引擎那条链的行为一致）。
         * 两条入口都要补这一颗 —— 走 PreviewKeyDown 那条路时，那颗空格是被**我们**
         * 挡下来的，不补的话它永远不会出现。 */
        string expanded = probe.Substring(0, start) + replacement
                          + (options.SwallowSpace ? "" : " ");

        /* 展开结果和原文一模一样：什么都不做，免得白写一次 Text（会动 Undo 栈和光标）。
         *
         * 这一格在实际配置里几乎走不到 —— 触发词至少一个字符，替换掉「触发词 + 空格」
         * 必然让文本变短或变长。留着它只是因为"改写控件文本"这件事必须能证明
         * "不是无谓的改动"，将来要放宽触发词形状时才不会突然开始抖。
         *
         * **注意**：正文为空（`Text = ""`）是**正常展开**，不是这一格 ——
         * 它的语义是"把这个触发词删掉"，和引擎那条链一致（那里也是发 0 个字符）。 */
        if (string.Equals(expanded, whole, StringComparison.Ordinal))
        {
            return new InlineExpandAttempt(null, InlineExpandReason.SameText);
        }

        return new InlineExpandAttempt(
            new InlineSnippetResult(expanded, snippet, trigger, consumed),
            InlineExpandReason.Ok);
    }
}
