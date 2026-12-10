using System;
using System.Collections.Generic;
using System.Text;

namespace InputPlus.Core.Qa;

/// <summary>一个分段后面该接什么（决定译文怎么接起来）。</summary>
internal enum SegmentBreak
{
    /// <summary>什么都不接：同一段话被拆成两句，接起来应当连续。</summary>
    None = 0,

    /// <summary>一个换行：原文这里是一行结束（同一段里的软换行）。</summary>
    Line = 1,

    /// <summary>空行：原文这里是段落边界。</summary>
    Paragraph = 2,
}

/// <summary>一段待翻译的文字 + 它后面该接的分隔。</summary>
internal readonly struct TranslateSegment
{
    internal TranslateSegment(string text, SegmentBreak tail)
    {
        Text = text;
        Tail = tail;
    }

    /// <summary>要发给引擎的文字（不含分隔符）。</summary>
    internal string Text { get; }

    /// <summary>这段后面接什么。</summary>
    internal SegmentBreak Tail { get; }
}

/// <summary>
/// 长文分段（v1.8.0）。`ipqa_translate` 是**阻塞**的、一次全段返回，
/// 没有 SSE / 增量回调，所以「进度」只能靠"把长文切成几段、逐段请求"来伪造 ——
/// 但这**不是**假进度：每段是真的翻完了才往下走，用户看到的「第 3/7 段」对应的是
/// 真的有 7 次请求。
///
/// ## 切点规则（顺序写死，别改）
///
/// 1. **空行切段**：`\n\n` 是段落边界，最安全的切点（作者自己划的语义边界）；
/// 2. 单段仍超过 <see cref="DefaultMaxChars"/> → 按**句末标点**再切（`。！？` 与
///    后面跟空白/结尾的 `. ! ?`，以及单换行）；
/// 3. 仍超长 → 硬切。硬切时**先往回找一个空格**（英文是按空格断词的），
///    找不到才在 <see cref="DefaultMaxChars"/> 处切。
///
/// ## 为什么"不要在词中间切"
///
/// 把 `international` 切成 `internat` + `ional` 发给引擎，会得到两个互不相干的译文
/// （"国际"+"离子"），拼起来是乱码 —— 而且**看起来像引擎翻错了**，
/// 排查时会被引到"换一家引擎试试"这条完全错误的路上。
/// 中文没有空格，句末标点就是唯一的自然边界，所以 `。！？` 全部算数。
///
/// ## 为什么单独记 <see cref="SegmentBreak"/>
///
/// 如果只返回一组字符串，接起来的时候只能二选一：都加空行（句子之间被撑开，
/// 不像原文）或都不加（段落全糊成一坨）。记录"这段后面原来是什么"才能还原版式。
/// </summary>
internal static class TranslateSegments
{
    /// <summary>单段上限。1800 字在任何一家引擎的单次限额内（Rust 侧上限 20000）。</summary>
    internal const int DefaultMaxChars = 1800;

    /// <summary>硬切时往回找空格的最大回溯距离（英文单词没有这么长）。</summary>
    private const int HardCutLookback = 40;

    /// <summary>
    /// 把 <paramref name="text"/> 切成若干段。
    /// 空白文本返回空列表（调用方据此报"没有要翻译的文字"）。
    /// </summary>
    internal static List<TranslateSegment> Split(string? text, int maxChars = DefaultMaxChars)
    {
        var segments = new List<TranslateSegment>();
        string body = Normalize(text);
        if (body.Trim().Length == 0) return segments;

        /* 下限 200：再小就不是"分段"而是"逐句请求"，一次长文会打出几百个 HTTP 请求
         * （既慢又容易被引擎按频率拦）。这个下限只防调用方传 0/负数，
         * 窗口永远传默认值。 */
        int max = Math.Max(200, maxChars);

        int pos = 0;
        int len = body.Length;
        while (pos < len)
        {
            /* 跳过段落之间的空行 */
            while (pos < len && body[pos] == '\n') pos++;
            if (pos >= len) break;

            /* 找一个段落：直到出现连续两个换行（= 空行）为止。
             * 段落内部的单个换行**保留**在块里，交给 Emit 决定怎么处理。 */
            int end = pos;
            while (end < len)
            {
                if (body[end] == '\n' && end + 1 < len && body[end + 1] == '\n') break;
                end++;
            }

            string block = body.Substring(pos, end - pos).TrimEnd('\n');
            int first = segments.Count;
            EmitBlock(segments, block, max);

            /* 这一块是"一个段落"：它最后一段后面接空行。
             * 只有真的产出了段才改（空块什么都不加）。 */
            if (segments.Count > first)
            {
                int last = segments.Count - 1;
                segments[last] = new TranslateSegment(segments[last].Text, SegmentBreak.Paragraph);
            }

            pos = end;
        }

        /* 最后一段后面什么都不用接 —— 留着 Paragraph 会让译文末尾多两个空行，
         * 用户复制出去时会觉得"这段后面为什么有空白"。 */
        if (segments.Count > 0)
        {
            int last = segments.Count - 1;
            segments[last] = new TranslateSegment(segments[last].Text, SegmentBreak.None);
        }

        return segments;
    }

    /// <summary>CRLF / CR 统一成 LF（分段按 '\n' 判，别的写法会让"空行"认不出来）。</summary>
    private static string Normalize(string? text)
    {
        string s = text ?? "";
        if (s.Length == 0) return s;
        var sb = new StringBuilder(s.Length);
        for (int i = 0; i < s.Length; i++)
        {
            char c = s[i];
            if (c == '\r')
            {
                /* \r\n 只留一个 \n */
                if (i + 1 < s.Length && s[i + 1] == '\n') continue;
                sb.Append('\n');
                continue;
            }
            sb.Append(c);
        }
        return sb.ToString();
    }

    /// <summary>把一个段落切成不超过 <paramref name="max"/> 的若干段。</summary>
    private static void EmitBlock(List<TranslateSegment> segments, string block, int max)
    {
        int at = 0;
        while (at < block.Length)
        {
            int remain = block.Length - at;
            if (remain <= max)
            {
                segments.Add(new TranslateSegment(block.Substring(at), SegmentBreak.None));
                return;
            }

            int cut = FindSentenceCut(block, at, at + max);
            if (cut <= at) cut = HardCut(block, at, at + max);

            char boundary = block[cut - 1];
            SegmentBreak tail = boundary == '\n' ? SegmentBreak.Line : SegmentBreak.None;
            segments.Add(new TranslateSegment(block.Substring(at, cut - at).TrimEnd('\n'), tail));
            at = cut;
        }
    }

    /// <summary>
    /// 在 <c>[at, limit)</c> 里找**最后一个**句子边界，返回切点（边界字符归左段）。
    /// 找不到返回 <paramref name="at"/>（调用方据此退回硬切）。
    /// </summary>
    private static int FindSentenceCut(string s, int at, int limit)
    {
        if (limit > s.Length) limit = s.Length;

        /* 从后往前找：切得越靠后段数越少、请求越少，同时尽量不留下
         * 只有一两个字的碎片段（那种段翻出来常常是空字符串）。 */
        int floor = at + Math.Max(1, (limit - at) / 4);

        int fallback = at;
        for (int i = limit - 1; i >= at; i--)
        {
            char c = s[i];
            /* 注意：逗号（，,）**不算**切点 —— 切在逗号上，前后半句会被翻成
             * 两个语气不衔接的句子（"因为下雨，" / "所以我没去。"），
             * 单独看每一句都"翻对了"，连起来读却不像人话。 */
            bool isCut =
                c == '\n'                                            /* 单换行：句/行边界 */
                || c == '\u3002' || c == '\uFF01' || c == '\uFF1F';    /* 。！？ */
            if (!isCut && (c == '.' || c == '!' || c == '?'))
            {
                /* 半角句末标点要**后面跟空白或到结尾**才算句子边界：
                 * 否则 "3.14" / "a.m." / "1.2.3" 会被切开，
                 * 而那种切法翻出来是"3" + "14"两个数字，看着像引擎坏了。 */
                char next = i + 1 < s.Length ? s[i + 1] : ' ';
                isCut = i + 1 >= s.Length || char.IsWhiteSpace(next);
            }

            if (!isCut) continue;
            int cut = i + 1;
            if (cut >= limit) cut = limit;        /* 边界正好在 limit 上 */
            if (cut > floor) return cut;
            if (cut > at && fallback == at) fallback = cut;
        }
        return fallback;
    }

    /// <summary>
    /// 硬切（没有句子边界可用时）。先往回找空格：英文是按空格断词的，
    /// 在第 N 个字符处直接切会把一个单词劈成两半。
    /// </summary>
    private static int HardCut(string s, int at, int limit)
    {
        if (limit > s.Length) limit = s.Length;
        int from = Math.Max(at + 1, limit - HardCutLookback);
        for (int i = limit - 1; i >= from; i--)
        {
            if (char.IsWhiteSpace(s[i])) return i + 1;   /* 空格归左段，右段不以空白开头 */
        }
        return limit;
    }
}
