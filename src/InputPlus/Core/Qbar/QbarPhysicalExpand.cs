using System;
using System.Collections.Generic;
using System.Linq;
using InputPlus.Core.Input;
using InputPlus.Core.Settings;

namespace InputPlus.Core.Qbar;

/// <summary>
/// 一次"按键流判别名"**为什么**没成（或成了）—— <see cref="QbarPhysicalExpand.Plan"/> 的答案。
///
/// ## 名字为什么是这几个
///
/// 2026-12-13 的上一版（文本判据，`SnippetInlineExpand.InlineExpandReason`）已经在真机日志里
/// 用过 <c>NoSnippets</c> / <c>PrefixFilteredOut</c> / <c>ExpandOnSpaceOff</c> / <c>NoMatch</c> /
/// <c>SameText</c> 这五个名字。**它们一字不改地搬过来**：日志检索的口径是这轮返工里
/// 唯一不能失效的东西（下一轮还得靠同一句 grep 取证）。
///
/// 两个名字消失了，两个名字诞生了，都是判据源换掉之后的必然结果：
///   · <c>NoSeparator</c> 消失 —— 现在**只在空格那颗键上判定**，"没有分隔符"不可能成为
///     一次失败的原因（没有空格就没有这次判定，压根不会走到这里）；
///   · <c>EmptyInput</c> → <see cref="EmptyText"/>，<c>BadConsumed</c> → <see cref="BadSnapshot"/>
///     （后者现在管的是"快照/键数不自洽"，比原来只盯 <c>ConsumedLength</c> 宽一格）。
///
/// ⚠ 这个枚举**不参与判定**：它只是给每一个出口贴名字。想放宽/收紧展开条件的人请别从这里下手 ——
/// 判定规则全部来自 <see cref="SnippetMatcher.MatchSpan"/> 与下面的位置判据。
/// </summary>
public enum PhysicalExpandReason
{
    /// <summary>判出了要展开（<see cref="PhysicalPlanAttempt.Plan"/> 非 null 的唯一一格）。</summary>
    Ok = 0,

    /// <summary>键流里一颗键都没有：用户还没打任何字符（或者刚清过痕迹）。</summary>
    NoKeys = 1,

    /// <summary>控件里没有文本：屏幕上没有任何可替换的段。</summary>
    EmptyText = 2,

    /// <summary>一条片段都没配（或者配置对象是 null = 没读出来）。</summary>
    NoSnippets = 3,

    /// <summary>前缀过滤之后一条候选都不剩：触发词不在前缀表里，连候选都不算。</summary>
    PrefixFilteredOut = 4,

    /// <summary>用户把「按空格展开」关了（<see cref="HotstringOptions.ExpandOnSpace"/>）。</summary>
    ExpandOnSpaceOff = 5,

    /// <summary>交给 <see cref="SnippetMatcher.MatchSpan"/> 之后没命中（词边界 / 长度 / 停用 / 后缀不符）。</summary>
    NoMatch = 6,

    /// <summary>光标不在文本末尾：替换区间"从起点到末尾"没有意义（用户在中间插字）。</summary>
    CaretNotAtEnd = 7,

    /// <summary>
    /// 触发词的**第一颗键**按下时输入法正在组字。
    ///
    /// 这一格必须整体放弃，不能"等它落定再说"：那颗键之前屏幕上的字属于**上一段**输入，
    /// 我们手上那条快照描述的位置本身就不确定 —— 猜它等于删进用户正文。
    /// </summary>
    ComposingAtFirstKey = 8,

    /// <summary>
    /// 键数 / 快照与屏幕长度不自洽（<c>k</c> 越界、快照为负、快照大于当前长度）。
    ///
    /// 正常配置走不到：真出现了说明匹配器的记账长度与这里的下标口径不一致，
    /// 或者调用方漏记了一次快照。宁可这次不展开，也不能按错的下标切字符串。
    /// </summary>
    BadSnapshot = 9,

    /// <summary>
    /// 键流里触发词左边**一颗键都没有**（用户是粘贴进来的文本），而屏幕上前一个字符
    /// 是字母/数字 —— 那是"在词中间"，与引擎的 <see cref="SnippetMatcher.MatchSpan"/> 词边界同一套规则。
    ///
    /// 为什么需要它：`MatchSpan` 判的是"键流里触发词左边那颗物理键"，键流为空时它
    /// 结构上什么都看不见。这一格不是第二道闸，是给它**喂它缺的那份输入**（屏幕上前一个字符）。
    /// </summary>
    WordBoundaryInText = 10,
}

/// <summary>
/// 一次"按键流判别名"的完整计划：命中哪条、要替换哪一段、凭什么说这段是我们的。
///
/// 用 <c>readonly record struct</c> 的理由同当时的 <c>InlineSnippetResult</c>
/// （那个类型已随文本判据一起删除，这里只留名字）：
/// 这是按空格那一刻在栈上过一下的小值；而且它会被**挂起来等文本落定**
/// （见 `QbarWindow._pendingKeyExpand`），值语义能保证挂着的那个副本不会被谁改掉。
/// </summary>
/// <param name="Snippet">命中的片段（落盘时拿它记使用次数）。</param>
/// <param name="Trigger">命中的触发词原文（日志用）。</param>
/// <param name="Payload">片段正文（落盘时替换进去的那一份）。</param>
/// <param name="KeyCount">吃掉了几颗键（= <c>MatchSpan</c> 的 <c>ConsumedLength</c>）。</param>
/// <param name="StartLen">屏幕上替换起点的下标 —— **测出来的**（倒数第 KeyCount 颗键的快照）。</param>
/// <param name="Prefix">
/// <c>text[..StartLen]</c>，**存下来的原始字符串**。落盘前用它证明"起点之前没被人动过" ——
/// 注意这里存的是原文，不是折叠值：起点之前那一段是用户的正文，逐字比对才有意义。
/// </param>
public readonly record struct PhysicalPlan(
    Snippet Snippet,
    string Trigger,
    string Payload,
    int KeyCount,
    int StartLen,
    string Prefix);

/// <summary>计划 + 原因（二者恒有且只有一个"有值"），见 <see cref="PhysicalExpandReason"/>。</summary>
public readonly record struct PhysicalPlanAttempt(PhysicalPlan? Plan, PhysicalExpandReason Reason);

/// <summary>落盘的三种结局：改了 / 还不能判 / 不可能成立了。</summary>
public enum PhysicalCommitOutcome
{
    /// <summary>落盘（<see cref="PhysicalCommit.Target"/> 是新的整段文本）。</summary>
    Ok = 0,

    /// <summary>还不能判（组字没结束 / 字还没吐到屏幕上）。**保留待办**，下次再问。</summary>
    Waiting = 1,

    /// <summary>不可能成立了（屏幕变了 / 光标跑了 / 跨度离谱）。**立刻丢弃待办**。</summary>
    Rejected = 2,
}

/// <summary><see cref="PhysicalCommitOutcome.Waiting"/> / <see cref="PhysicalCommitOutcome.Rejected"/> 的具体原因。</summary>
public enum PhysicalCommitReason
{
    /// <summary>落盘成功（只有 <see cref="PhysicalCommitOutcome.Ok"/> 用这一格）。</summary>
    None = 0,

    /// <summary>连文本都还没读到（`Input.Text` 是 null）：纯粹再等等。</summary>
    NotYet = 1,

    /// <summary>输入法还在组字：**事实未定**，既不是成功也不是失败（见 <see cref="QbarPhysicalExpand.Commit"/>）。</summary>
    Composing = 2,

    /// <summary>起点之后一个字符都没有：字还没吐出来，等下一轮。</summary>
    NothingOnScreen = 3,

    /// <summary>文本比起点还短：屏幕变短了，那条计划描述的位置已经不存在。</summary>
    TextShrank = 4,

    /// <summary>起点之前那一段被改过（前缀不再是计划里存下的原文）。</summary>
    PrefixChanged = 5,

    /// <summary>光标不在末尾：替换区间会被别处的插入打断。</summary>
    CaretNotAtEnd = 6,

    /// <summary>跨度超过"每颗键最多吐两个字"的手工上限：结构上不可能还是那几颗键的产物。</summary>
    SpanTooLong = 7,

    /// <summary>替换结果与现有文本逐字相同：不写控件（免得白动 Undo 栈和光标）。</summary>
    SameText = 8,
}

/// <summary>落盘结论：目标文本（只有 <see cref="PhysicalCommitOutcome.Ok"/> 非 null）+ 原因。</summary>
/// <param name="Outcome">改了 / 等 / 弃。</param>
/// <param name="Target">新的整段文本；非 <see cref="PhysicalCommitOutcome.Ok"/> 时**一律 null**。</param>
/// <param name="Reason">为什么是这个结局。</param>
public readonly record struct PhysicalCommit(
    PhysicalCommitOutcome Outcome, string? Target, PhysicalCommitReason Reason);

/// <summary>
/// 用**物理键流**判别名触发 + 落盘（2026-12-13，第七轮返工的正面修法）。
///
/// ## 一句话
///
/// 引擎按**键**判，Qbar 原本按**文本**判；输入法让"文本"不再是"键"的函数
/// （`;ipdv` → `；IP地址`），所以同一个 <see cref="SnippetMatcher.MatchSpan"/> 在两条路上
/// 必然给出不同答案。修法不是给文本判据补时间窗，而是**让 Qbar 也用键判**。
///
/// ## 两个函数，两种时刻
///
/// · <see cref="Plan"/> —— 空格按下的那一刻。**只判定，绝不改文本**。它给出"要替换 [StartLen, 现在) "
///   这份计划，以及凭什么说那段是我们的（<see cref="PhysicalPlan.Prefix"/> + 快照）。
/// · <see cref="Commit"/> —— 文本真的变了之后（或者变了 N 次之后）。它只回答"这份计划现在还成立吗、
///   替换出来的整段文本是什么"。**三个调用点（空格 / 每次文本变化 / 组字结束）共用它**，
///   所以"正文贴两遍"在结构上不可能：落盘即丢待办，谁先满足谁落盘。
///
/// ## 替换范围：测出来的，不是算出来的
///
/// 起点 = 触发词**第一颗键**按下那一刻的屏幕长度（<see cref="QbarKeyTrace.LengthBeforeFromEnd"/>），
/// 终点 = 落盘那一刻的 <c>text.Length</c>。**不用 `Trigger.Length`、不用 `Fold(trigger).Length`、
/// 不做任何"按键数 ↔ 字符数"的换算。** 这是本次唯一的安全论证：
/// 那一段只可能是"这几颗键吐出来的东西"，我们不解释它、不校验它，只按测量的位置删掉它。
///
/// ## ⚠ 永远不要加"删掉的那一段必须等于触发词"
///
/// `Fold("；IP地址")` = `;IP地址` ≠ `;ipdv`。输入法把字母改写成汉字之后，屏幕字符与触发词
/// **在折叠意义上也永远不可能相等** —— 把它当安全门，等于把"文本判据"换个位置装回去，
/// 会把这次要修的那个 case 直接判死。`--selftest` 里 `现场序列` 那组断言就是为这条立的。
/// </summary>
public static class QbarPhysicalExpand
{
    /// <summary>
    /// 这个字符算不算"分隔符"（= 用户按了空格）。
    ///
    /// **按折叠加判**：全角空格（U+3000）在中文输入法下就是"按了空格"，
    /// <see cref="SnippetMatcher.Fold(char)"/> 之后同样是半角 —— 和匹配器处理全角标点是同一套口径。
    /// 只认空格，不认回车/Tab：那两个在 Qbar 里是"执行选中项"和"补全"的按键，
    /// 不该顺手把搜索框的文字改掉。
    /// </summary>
    public static bool IsSeparator(char c) => SnippetMatcher.Fold(c) == ' ';

    /// <summary>
    /// 空格按下的那一刻：判这一次该不该展开、展开哪一条、替换哪一段。**绝不改文本**。
    ///
    /// 步骤顺序是有理由的，别重排：
    ///   1. 先排掉"根本没东西可判"的三格（空文本 / 没有键 / 用户关了按空格展开）——
    ///      它们最便宜，而且是真机上最常见的那几种"没反应"；
    ///   2. 再排掉"位置没有意义"的一格（光标不在末尾）；
    ///   3. 然后才是候选与匹配（匹配器那一套，一条不另写）；
    ///   4. 最后把"位置"落成数字：键数 → 快照 → 组字标记 → 词边界。
    /// </summary>
    /// <param name="trace">键流痕迹（见 <see cref="QbarKeyTrace"/>）。null 或空 ⇒ <see cref="PhysicalExpandReason.NoKeys"/>。</param>
    /// <param name="text">控件里的完整文本。</param>
    /// <param name="caretIndex">光标位置（必须等于 <c>text.Length</c>，否则替换区间没意义）。</param>
    /// <param name="snippets">全部片段（还没做前缀过滤，这里会做）。</param>
    /// <param name="opt">别名全局设置；null 按默认值（= 空格展开、吞掉那个空格）。</param>
    public static PhysicalPlanAttempt Plan(
        QbarKeyTrace? trace, string? text, int caretIndex,
        IEnumerable<Snippet>? snippets, HotstringOptions? opt)
    {
        if (string.IsNullOrEmpty(text))
        {
            return new PhysicalPlanAttempt(null, PhysicalExpandReason.EmptyText);
        }
        if (trace == null || trace.Count == 0)
        {
            return new PhysicalPlanAttempt(null, PhysicalExpandReason.NoKeys);
        }

        var options = opt ?? new HotstringOptions();

        /* 用户把「按空格展开」关掉了：**与引擎同一套语义**，这里也不展开。
         * 那条配置的意思是"空格不参与别名"，我们不该在 Qbar 里偷偷改写它 ——
         * 否则同一个用户在记事本里得到的行为和在面板里不一样，更难理解。 */
        if (!options.ExpandOnSpace)
        {
            return new PhysicalPlanAttempt(null, PhysicalExpandReason.ExpandOnSpaceOff);
        }

        /* 光标不在末尾：替换区间是 [StartLen, 末尾)，光标在中间时那个"末尾"随时会被别处的插入挪走。
         * 这一格只判一次（现在），落盘时 <see cref="Commit"/> 还会再判一次 —— 两次都不能省：
         * 前者省掉等于立计划时就在猜，后者省掉等于"立完计划光标跑了还照删"。 */
        if (caretIndex != text!.Length)
        {
            return new PhysicalPlanAttempt(null, PhysicalExpandReason.CaretNotAtEnd);
        }

        if (snippets == null)
        {
            return new PhysicalPlanAttempt(null, PhysicalExpandReason.NoSnippets);
        }
        var all = snippets as IList<Snippet> ?? snippets.ToList();
        if (all.Count == 0)
        {
            return new PhysicalPlanAttempt(null, PhysicalExpandReason.NoSnippets);
        }

        /* 前缀过滤与引擎 `ObserveSnippet` 的 ② 逐字一致：前缀可以配好几个
         * （`;` `/` `、` 都行），不在前缀表里的条目连候选都不算。 */
        var prefixes = options.EffectivePrefixes;
        List<Snippet> list = prefixes.Count == 0
            ? all.ToList()
            : all.Where(x => SnippetMatcher.StartsWithAnyPrefix(x.Trigger, prefixes)).ToList();
        if (list.Count == 0)
        {
            return new PhysicalPlanAttempt(null, PhysicalExpandReason.PrefixFilteredOut);
        }

        /* 匹配**完全**交给 SnippetMatcher：全角折叠、大小写不敏感、最长优先、
         * 词边界、Enabled、AllowedIn 一条不落地继承。另写一套的下场是
         * "同一个触发词在面板里能触发、在记事本里不能"。
         *
         * AllowedIn 的 process 传 **null = fail open**：Qbar 自己就是前台，
         * 拿 inputplus.exe 去比用户写的 `code.exe` 只会一条都不匹配。
         * 真正的按程序限定仍由引擎在目标程序里负责（粘贴不经过片段判定）。 */
        string keys = trace.Text();
        SnippetMatch? hit = SnippetMatcher.MatchSpan(list, keys, null);
        if (hit == null)
        {
            return new PhysicalPlanAttempt(null, PhysicalExpandReason.NoMatch);
        }

        Snippet snippet = hit.Value.Snippet;
        string trigger = snippet.Trigger ?? "";

        /* `ConsumedLength` 是折叠后触发词的长度；键流里一个键一个字符，
         * 所以它同时就是"用掉几颗键"。越界说明匹配器与这里的口径不自洽（哨兵）。 */
        int keyCount = hit.Value.ConsumedLength;
        if (keyCount <= 0 || keyCount > trace.Count)
        {
            return new PhysicalPlanAttempt(null, PhysicalExpandReason.BadSnapshot);
        }

        /* 替换起点 = 触发词第一颗键按下那一刻屏幕上的长度。**测出来的**。
         * 越界只有两种成因：调用方记错了快照，或文本被别的路径改过（撤销/粘贴/程序回填）。
         * 两种都不能猜 —— 猜错就是删进用户正文。 */
        int startLen = trace.LengthBeforeFromEnd(keyCount);
        if (startLen < 0 || startLen > text.Length)
        {
            return new PhysicalPlanAttempt(null, PhysicalExpandReason.BadSnapshot);
        }

        /* 触发词第一颗键按下时输入法正在组字 ⇒ 那颗键之前屏幕上的字属于上一段输入，
         * 快照描述的位置本身不确定。整体放弃（这一格**不是**失败日志里的常客：
         * 中文输入法下用户打的是 `；ipdv` 整串，第一颗 `;` 通常不在组字里）。 */
        if (trace.ComposingAtFromEnd(keyCount))
        {
            return new PhysicalPlanAttempt(null, PhysicalExpandReason.ComposingAtFirstKey);
        }

        /* 词边界补一格（见 <see cref="PhysicalExpandReason.WordBoundaryInText"/>）：
         * `MatchSpan` 只看键流里"触发词左边那颗物理键"，而键流为空（用户粘贴进来的文本）
         * 时它结构上什么都看不见。这里补上它缺的那份输入 —— 屏幕上前一个字符。
         *
         * `start` 就是 MatchSpan 内部算的那个下标：折叠是 1:1，所以它可以由两边的长度差得到。
         * start == 0 才需要补：start > 0 时匹配器自己已经判过词边界了。 */
        int start = SnippetMatcher.Fold(keys).Length - SnippetMatcher.Fold(trigger).Length;
        if (start == 0 && startLen > 0
            && SnippetMatcher.IsWordChar(SnippetMatcher.Fold(text[startLen - 1])))
        {
            return new PhysicalPlanAttempt(null, PhysicalExpandReason.WordBoundaryInText);
        }

        var plan = new PhysicalPlan(
            snippet,
            trigger,
            snippet.Text ?? "",
            keyCount,
            startLen,
            text.Substring(0, startLen));
        return new PhysicalPlanAttempt(plan, PhysicalExpandReason.Ok);
    }

    /// <summary>
    /// 文本变了之后落盘：这份计划现在还成立吗？成立的话，替换出来的整段文本是什么？
    ///
    /// ## 四个位置类前置条件（全部是"位置/状态"，没有一条看删除段的内容）
    ///
    /// · <see cref="PhysicalCommitReason.Composing"/> —— 组字还没结束，屏幕上的字没到齐；
    /// · <see cref="PhysicalCommitReason.PrefixChanged"/> —— 起点之前没被动过；
    /// · <see cref="PhysicalCommitReason.TextShrank"/> —— 屏幕没变短；
    /// · <see cref="PhysicalCommitReason.CaretNotAtEnd"/> —— 光标没被移走。
    /// 再加上"跨度合理"（<see cref="PhysicalCommitReason.SpanTooLong"/>），范围就被锁死了。
    ///
    /// ## 🔒 硬规则：组字中只许 <see cref="PhysicalCommitOutcome.Waiting"/>
    ///
    /// <paramref name="composing"/> 是**状态查询**（"输入法此刻还在组字吗"，由 WPF 自己的
    /// Start/Update/End 维护），不是"这次 End 算不算真提交"的推断 —— 与作废的
    /// `IsRealImeCommit` 不是一回事：它不设时间窗、不组合证据、不做减法。
    /// 组字中意味着"事实还没定"，**永远不许**判成 <see cref="PhysicalCommitOutcome.Rejected"/>，
    /// 更不许判成 <see cref="PhysicalCommitOutcome.Ok"/>：分段提交的输入法会先落 `；I`、
    /// 再落 `P地址`，在这里放行就会把展开做在 `；I` 上，正文后面拖一串 `P地址`。
    ///
    /// ## 为什么 `span == 0` 是"等"不是"拒"
    ///
    /// 中文输入法下完全可能整条触发词都还在组字串里、屏幕上一个字都没有，
    /// 那时提交还没到。<see cref="PhysicalCommitOutcome.Waiting"/> 从不改文本，
    /// 所以"多等"没有任何代价；而判成 Rejected 会把这一次机会彻底丢掉。
    /// </summary>
    /// <param name="plan">空格那一刻立下的计划（<see cref="Plan"/> 给的）。</param>
    /// <param name="text">控件里现在的完整文本。</param>
    /// <param name="caretIndex">光标现在的位置。</param>
    /// <param name="composing">调用那一刻 <c>_imeComposing</c> 的值。</param>
    /// <param name="swallowSpace">
    /// true = 替换时**连那颗分隔空格一起**吃掉（= `HotstringOptions.SwallowSpace` 打开，默认值）；
    /// false = 把空格留在正文后面（用户关掉了"吞空格"，与引擎那条链一致）。
    ///
    /// ⚠ 参数名与规格里的 `keepSpace` 相反，这是**故意的**：规格正文的伪代码写 `keepSpace ? " " : ""`，
    /// 而它自己的用例（现场序列、#2、#16）要求"吞掉时空格不出现"。三处用例一致、伪代码一处相反 ——
    /// 按用例收敛，并且把名字改成不会读反的那个方向。接线处因此不再需要 `!`。
    /// </param>
    public static PhysicalCommit Commit(
        PhysicalPlan plan, string? text, int caretIndex, bool composing, bool swallowSpace)
    {
        if (text == null)
        {
            return new PhysicalCommit(PhysicalCommitOutcome.Waiting, null, PhysicalCommitReason.NotYet);
        }

        /* 🔒 组字中 ⇒ 只有 Waiting。理由见方法头。 */
        if (composing)
        {
            return new PhysicalCommit(PhysicalCommitOutcome.Waiting, null, PhysicalCommitReason.Composing);
        }

        /* 先判"屏幕被清短了"（span < 0），**再**判前缀 —— 顺序反过来这一格永远到不了。
         *
         * 理由是一条构造不变式：`Plan` 里 `Prefix = text[..StartLen]`，前缀长度恒等于起点。
         * 所以文本一旦短于起点，`StartsWith(Prefix)` 必然先失败，"屏幕变短"这个真相会被
         * 伪装成"前缀被改过"。两者处置相同（Rejected），但日志里的原因必须说对 ——
         * 说错了，下一个人就会去查"谁改了前缀"，而真正发生的是"屏幕被清短"。 */
        int span = text.Length - plan.StartLen;
        if (span < 0)
        {
            return new PhysicalCommit(PhysicalCommitOutcome.Rejected, null, PhysicalCommitReason.TextShrank);
        }

        /* 起点之前那一段必须还是当初那一份原文（逐字比对，不折叠）：
         * 变了说明用户在触发词前面插/删过东西，我们那条快照描述的位置已经不可信。 */
        if (!text.StartsWith(plan.Prefix, StringComparison.Ordinal))
        {
            return new PhysicalCommit(PhysicalCommitOutcome.Rejected, null, PhysicalCommitReason.PrefixChanged);
        }

        /* 起点之后一个字符都没有 ⇒ **等**，不是拒（理由见方法头）。
         * 它只有在前缀对得上时才有意义，所以留在前缀判之后。 */
        if (span == 0)
        {
            return new PhysicalCommit(PhysicalCommitOutcome.Waiting, null, PhysicalCommitReason.NothingOnScreen);
        }

        /* 上限是**只做减法**的手工值：一枚键最多吐两个字符（全角/汉字）的经验值 × 2，再留 1 位余量。
         * 它只可能拒绝、不可能放行 —— 取宽了的最坏后果是"该拒绝时没拒绝"（分段提交那一格），
         * 而不是"正常路径被拦住"。撞上了按真机日志再调，**不许**改成"默认放行"。 */
        if (span > plan.KeyCount * 2 + 1)
        {
            return new PhysicalCommit(PhysicalCommitOutcome.Rejected, null, PhysicalCommitReason.SpanTooLong);
        }

        if (caretIndex != text.Length)
        {
            return new PhysicalCommit(PhysicalCommitOutcome.Rejected, null, PhysicalCommitReason.CaretNotAtEnd);
        }

        /* 替换 = 前缀 + 正文 +（需要时）那颗空格。
         *
         * ★ 这里**不做**任何对 `text[StartLen..]` 的内容校验。那一段是谁写进去的、
         * 写成汉字还是拉丁字母、中间有没有多一个标点 —— 我们本来就不该知道，也不许去猜。
         * 唯一被保证的事情是：删除的起点是"触发词第一颗键按下那一刻"的屏幕位置，
         * 终点是现在，所以删除的范围一定落在"这几颗键吐出来的东西"上。 */
        string target = text.Substring(0, plan.StartLen) + plan.Payload + (swallowSpace ? "" : " ");

        if (string.Equals(target, text, StringComparison.Ordinal))
        {
            return new PhysicalCommit(PhysicalCommitOutcome.Rejected, null, PhysicalCommitReason.SameText);
        }

        return new PhysicalCommit(PhysicalCommitOutcome.Ok, target, PhysicalCommitReason.None);
    }
}
