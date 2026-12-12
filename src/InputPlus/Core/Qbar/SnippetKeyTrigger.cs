using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using InputPlus.Core.Input;
using InputPlus.Core.Settings;

namespace InputPlus.Core.Qbar;

/// <summary>
/// 一次"按**物理键**"命中的结果：哪条片段、用掉几个**键**、屏幕上从第几个字符开始替换。
///
/// 为什么"起点"要单独给一个字段：屏幕上的字符数和键数**不是一个数**。
/// 2026-12-13 的探针实测（独立 WPF 宿主、真实 VK 注入、微软拼音自己组字）里，
/// 用户敲 `；ipdv` 五下键，屏幕上落的是 `；IP地址` —— 五个键、五个字（巧合），
/// 换成 `nihao` 就是五个键、两个字。所以"删几个字符"不能由触发词长度推，
/// 只能由"按下这一键那一刻屏幕上已经有几个字"回答（见 <see cref="SnippetKeyTrigger.TryMatchByKeys"/>）。
///
/// 用 <c>readonly record struct</c> 的理由同 <see cref="InlineSnippetResult"/>：
/// 这是按键那一刻在栈上过一下的小值，调用方（窗口）拿到就立刻用掉。
/// </summary>
/// <param name="Snippet">命中的片段（调用方要拿它记使用次数）。</param>
/// <param name="KeyLength">命中用掉几个**键**（= 折叠后触发词的长度，折叠是 1:1）。</param>
/// <param name="ScreenStart">屏幕上属于触发词的第一个字符的下标（从 0 起，取自键流快照）。</param>
public readonly record struct KeySnippetMatch(Snippet Snippet, int KeyLength, int ScreenStart);

/// <summary>
/// 用**物理键流**判别名触发（而不是用屏幕上那段文本）。
///
/// ## 为什么必须换成键流
///
/// 2026-12-13 的探针证据（`PreviewKeyDown` + `TextInputUpdate` + `TextChanged` 三路同时记）：
/// <code>
/// [PreviewKeyDown] key=ImeProcessed(155) imeKey=Space(18) composing=True
/// [TextInputUpdate] compLen=4 comp=[U+0049 U+0050 U+5730 U+5740]   ← I P 地 址
/// [TextChanged]     len=5 composing=False tail=[U+FF1B U+0049 U+0050 U+5730 U+5740]
/// </code>
/// 用户敲 `；ipdv`，屏幕上落的是 `；IP地址`。于是：
///   · 拿**文本**判（Qbar 现在这条路）永远比不上 `;ipdv`，中文输入法下必然不展开；
///   · 拿**物理键**判（引擎那条路）必中 —— 键流就是用户真正敲的那五下。
/// 两边不一致的全部原因就在这一条上，跟"时序、跨时、提交证据"都无关。
///
/// ## 屏幕字符数 ≠ 键数：只让屏幕自己回答
///
/// 中文输入法下一个键可能产出 0、1、2 个字，也可能把好几个键合成一个字
/// （`nihao` → `你好`）。任何"触发词长度 = 要删的字符数"的推法都会在真机上错位，
/// 而错位的表现是**删进用户正文**（比不展开严重得多）。
///
/// 所以这里并行记两样东西，由同一批按键产出、长度恒等：
///   · 键字符（**已经折叠过**，一个键一个字符）；
///   · 按下这一键的那一刻，`Input.Text.Length` 是多少（快照）。
/// 命中用前者（<see cref="SnippetMatcher"/> 那一套规则一个字都不另写），
/// "从哪儿开始替换"用后者 —— 屏幕上真正有几个字，只有屏幕自己知道，
/// 不需要任何输入法映射表，换输入法也不会翻。
///
/// 英文（半角直接上屏）模式下每个键正好一个字符，快照恰好等于 `当前长度 - 键数`，
/// 于是**逐字退化成现状行为** —— 这正是想要的：新判据只在旧判据算错的地方有所不同。
///
/// ## 四条不成立就整体放弃（绝不猜）
///
/// 快照越界（&lt; 0 或 &gt; 当前文本长度）、键流与快照不同长、替换后与原文逐字相同、
/// `ExpandOnSpace` 关着 —— 任意一条成立就当"这次不展开"。
/// 宁可少展开一次（用户再按一次空格就行），也不能按错的下标改用户正文。
///
/// ## 替换范围（写给接线的人）
///
/// 本模块只回答"从第几个字符开始"，替换范围是 <c>[ScreenStart, 文本末尾)</c> ——
/// 与 <see cref="SnippetInlineExpand"/> 的口径一致（那里替换的也是"尾巴上那一段"）。
/// 输入法的字符可能晚于最后一个键落屏，所以"屏幕上这段到哪儿结束"在这里无法知道，
/// 也不该猜；接线时若担心"最后一次按键之后文本又被别人追加过"，由窗口在动手前复核尾巴。
/// </summary>
public static class SnippetKeyTrigger
{
    /// <summary>
    /// 这一次按键是不是"可以拿来展开的分隔符"。
    ///
    /// 两件事一起答，是因为它们必须**同时**成立才有意义：
    ///   · 这个字符是不是分隔符 —— 复用 <see cref="SnippetInlineExpand.IsSeparator"/>
    ///     （全角空格 U+3000 折完也是空格，和匹配层同一套口径）；
    ///   · 用户有没有把「按空格展开」关掉 —— 与
    ///     <see cref="SnippetInlineExpand"/> 里那条判据**同一语义**（关掉就一条路都不展开）。
    ///
    /// 分开写会让调用方在按键处漏掉第二条：那种错法的表现是"设置里关了按空格展开，
    /// 面板里照样展开"，用户没法自己解释。
    /// </summary>
    /// <param name="key">按下这一键折出来的字符（一个键一个字符）。</param>
    /// <param name="opt">别名全局设置；null 按默认值（= 空格展开、吞掉那个空格）。</param>
    public static bool CanSeparator(char key, HotstringOptions? opt)
        => SnippetInlineExpand.IsSeparator(key) && (opt ?? new HotstringOptions()).ExpandOnSpace;

    /// <summary>
    /// 在键流尾巴上找一条可展开的片段；没有则返回 null（= 这次按键不该触发任何替换）。
    ///
    /// 判定本身**完全转给** <see cref="SnippetMatcher.MatchSpan"/>：前缀表、词边界、
    /// 最长优先、大小写不敏感、`Enabled`/`Apps` 那几条一条不落地继承 ——
    /// 另写一套的结果是"同一个触发词在面板里能触发、在记事本里不能"（或者反过来），
    /// 用户既理解不了也没法自查。
    ///
    /// ⚠ 传进来的 <paramref name="keys"/> 必须**已经折叠过**（<see cref="SnippetMatcher.Fold(char)"/>）：
    /// 一个键占一个字符，`KeyLength` 才等于"用户真的按了几下"。
    /// 调用方再折一遍也无害（折叠是幂等的），但千万别拿着原文（`；`）进来 ——
    /// 那样会在 <see cref="SnippetMatcher.MaxBuffer"/> 的截断边界上与触发词错位。
    /// </summary>
    /// <param name="keys">按键折出来的字符，最后一次按键在最末。</param>
    /// <param name="textLens">
    /// 与 <paramref name="keys"/> **同长**的快照：按下第 i 个键的那一刻 `Input.Text.Length`
    /// （= 那个键的字符还没落屏时的长度）。
    /// </param>
    /// <param name="text">控件里当前的完整文本（用当前长度做越界校验，并判"结果是否等于原文"）。</param>
    /// <param name="snippets">全部片段（还没做前缀过滤，这里会做）。</param>
    /// <param name="opt">别名全局设置；null 按默认值。</param>
    public static KeySnippetMatch? TryMatchByKeys(
        IReadOnlyList<char>? keys, IReadOnlyList<int>? textLens, string? text,
        IEnumerable<Snippet>? snippets, HotstringOptions? opt)
    {
        if (keys == null || textLens == null || snippets == null)
        {
            return null;
        }
        /* 两个列表必须同长：这是"快照属于哪一个键"的唯一依据。
         * 不同长（调用方漏记了一次）时任何推算都是在猜，直接放弃。 */
        if (keys.Count == 0 || keys.Count != textLens.Count)
        {
            return null;
        }

        var options = opt ?? new HotstringOptions();
        /* 与 SnippetInlineExpand 的 TryMatch 同一语义：用户关了「按空格展开」就一条都不展开。 */
        if (!options.ExpandOnSpace)
        {
            return null;
        }

        var all = snippets as IList<Snippet> ?? snippets.ToList();
        if (all.Count == 0)
        {
            return null;
        }

        /* 前缀过滤与引擎 `ObserveSnippet` 的 ②、SnippetInlineExpand 的那一段逐字一致：
         * 不在前缀表里的条目连候选都不算。 */
        var prefixes = options.EffectivePrefixes;
        List<Snippet> list = prefixes.Count == 0
            ? all.ToList()
            : all.Where(x => SnippetMatcher.StartsWithAnyPrefix(x.Trigger, prefixes)).ToList();
        if (list.Count == 0)
        {
            return null;
        }

        /* 只把最后 MaxBuffer 个键交给匹配器（和引擎的缓冲窗口同一个上限）。
         * 两个列表一起截尾巴，下标才对得上 —— 这是唯一一处"两边必须同步"的地方。 */
        int take = Math.Min(keys.Count, SnippetMatcher.MaxBuffer);
        int from = keys.Count - take;
        var sb = new StringBuilder(take);
        for (int i = from; i < keys.Count; i++)
        {
            sb.Append(keys[i]);
        }

        SnippetMatch? hit = SnippetMatcher.MatchSpan(list, sb.ToString(), null);
        if (hit == null)
        {
            return null;
        }

        /* `ConsumedLength` 是折叠后触发词的长度；键流里一个键一个字符，所以它同时就是
         * "用掉几个键"。≤0 / 越界说明匹配器与这里的口径不自洽（哨兵，同 InlineExpandReason.BadConsumed）：
         * 宁可这次不展开，也不能按错的下标切字符串。 */
        int keyLength = hit.Value.ConsumedLength;
        if (keyLength <= 0 || keyLength > take)
        {
            return null;
        }

        int bufferStart = take - keyLength;         // 触发词在这段键流里的起点
        int screenNow = text?.Length ?? 0;
        int screenStart = textLens[from + bufferStart];

        /* 快照必须落在屏幕上真实存在的范围内。越界只有两种成因：
         * 调用方记错了快照，或者文本被别的路径改过（撤销/粘贴/程序回填）。
         * 两种都不能猜 —— 猜错就是删进用户正文。 */
        if (screenStart < 0 || screenStart > screenNow)
        {
            return null;
        }

        /* 替换结果与原文逐字相同：不写控件（免得白动 Undo 栈和光标）。
         * 注意正文为空是**正常展开**（语义是"把这个触发词删掉"），不是这一格。 */
        string expanded = (text ?? "").Substring(0, screenStart)
                          + (hit.Value.Snippet.Text ?? "");
        if (string.Equals(expanded, text, StringComparison.Ordinal))
        {
            return null;
        }

        return new KeySnippetMatch(hit.Value.Snippet, keyLength, screenStart);
    }
}
