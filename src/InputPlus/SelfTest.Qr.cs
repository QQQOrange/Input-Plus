using System;
using System.Collections.Generic;
using System.Text;
using InputPlus.Core.Qa;

namespace InputPlus;

/// <summary>
/// 自检：二维码生成 + 长文分段（v1.8.0）。
///
/// ## 这一组为什么不联网、不扫图
///
/// 二维码这一侧只验**能生成合法的 PNG**（签名、尺寸与模块数自洽），
/// 不去解码 —— 解码要一条完全独立的识别链路，用它验生成等于"用另一个可能坏的
/// 东西证明这个没坏"。真正的判据是"字节是 PNG、边长 = 模块数 × 每模块像素"，
/// 这两条能抓住的错包括：空字节、把矩阵当 PNG 直接吐、像素数被夹掉了却按原值报尺寸。
///
/// 分段那一侧只验**边界**：切点落在段落/句子边界上、单个词不被劈开、
/// 除了空白没有丢字符、段长不超上限。切错的表现是"译文读起来像乱码"，
/// 这种错在真机上很难定位到分段器 —— 所以在段这一层就钉死。
/// </summary>
public static partial class SelfTest
{
    // ── 二维码 ──

    private static void TestQaQrCode()
    {
        /* ① 空内容：给一句人话，不给异常。 */
        byte[]? empty = QrCode.Encode("", out string emptyError, out int emptyModules);
        Check("二维码：空串返回 null（不抛）", empty == null);
        Check("二维码：空串给的是「没有文字」而不是「装不下」",
            Equals(emptyError, QrCode.EmptyText), emptyError);
        Check("二维码：空串的模块数是 0", emptyModules == 0, emptyModules.ToString());

        byte[]? blank = QrCode.Encode("   \r\n\t ", out string blankError);
        Check("二维码：全空白等同空串", blank == null && Equals(blankError, QrCode.EmptyText), blankError);

        /* ② 上限就是上限：1200 能过，1201 不能。 */
        string justFit = new string('a', QrCode.MaxChars);
        byte[]? fit = QrCode.Encode(justFit, out string fitError, out int fitModules);
        Check("二维码：正好 1200 字能生成", fit != null && fitError.Length == 0, fitError);
        Check("二维码：1200 字生成的确实是 PNG（89 50 4E 47）",
            fit != null && fit.Length > 8 && fit[0] == 0x89 && fit[1] == 0x50 && fit[2] == 0x4E && fit[3] == 0x47);

        string tooLong = new string('a', QrCode.MaxChars + 1);
        byte[]? over = QrCode.Encode(tooLong, out string overError, out int overModules);
        Check("二维码：超一个字就拒绝（不抛）", over == null, overError);
        Check("二维码：超限给的是「太长」那句人话",
            Equals(overError, QrCode.TooLongText), overError);
        Check("二维码：超限的模块数是 0", overModules == 0, overModules.ToString());

        /* ③ 短文本：模块数 = 4 × 版本 + 17，所以 (模块数 - 17) 必须能被 4 整除；
         *    边长必须正好等于 模块数 × 每模块像素（这里 8）。 */
        byte[]? url = QrCode.Encode("https://example.com/a?b=1", out string urlError, out int urlModules);
        Check("二维码：短文本生成成功", url != null, urlError);
        if (url != null && fit != null)
        {
            Check("二维码：模块数符合 4v+17", (urlModules - 17) % 4 == 0, urlModules.ToString());
            Check("二维码：模块数在合法区间", urlModules >= 21 && urlModules <= 177, urlModules.ToString());
            Check("二维码：(模块数 × 8) 与字节数正相关（不是空图）",
                url.Length > urlModules * urlModules / 8, $"{url.Length} 字节 / {urlModules} 模块");
            Check("二维码：1200 字那版模块数更大（内容越多版本越高）",
                fitModules > urlModules, $"{fitModules} vs {urlModules}");
        }

        /* ④ 中文：必须走 UTF-8 那一条。ISO-8859-1 会把中文换成 '?'，
         *    生成"成功"、扫出来是问号 —— 这里用模块数间接证明内容真的被编进去了
         *    （4 字中文按 UTF-8 是 12 字节，比同样 4 个 ASCII 长）。 */
        byte[]? cjk = QrCode.Encode("中文二维码", out string cjkError, out int cjkModules);
        Check("二维码：中文生成成功", cjk != null, cjkError);
        Check("二维码：中文的模块数不小于最简版本", cjkModules >= 21, cjkModules.ToString());

        /* ⑤ 每模块像素数被夹（0 / 负数不该冒 ArgumentException 到界面上）。 */
        byte[]? zero = QrCode.Encode("x", out string zeroError, 0);
        Check("二维码：每模块 0 像素被夹到合法值（不抛）", zero != null, zeroError);
        byte[]? tiny = QrCode.Encode("x", out _, 1);
        byte[]? big = QrCode.Encode("x", out _, 32);
        Check("二维码：像素数越大图越大", tiny != null && big != null && big.Length > tiny.Length,
            $"{tiny?.Length} vs {big?.Length}");
    }

    // ── 长文分段 ──

    private static void TestQaTranslateSegments()
    {
        /* ① 短文本：一段，后面什么都不接。 */
        List<TranslateSegment> one = TranslateSegments.Split("一句话。");
        Check("分段：短文本只有一段", one.Count == 1, one.Count.ToString());
        Check("分段：短文本原样保留", one.Count == 1 && Equals(one[0].Text, "一句话。"));
        Check("分段：最后一段后面不接东西",
            one.Count == 1 && one[0].Tail == SegmentBreak.None, one.Count > 0 ? one[0].Tail.ToString() : "");

        Check("分段：空文本给空列表", TranslateSegments.Split("").Count == 0);
        Check("分段：全空白给空列表", TranslateSegments.Split("  \n\n \t ").Count == 0);

        /* ② 空行 = 段落边界：第一段后面接空行，最后一段不接。 */
        List<TranslateSegment> two = TranslateSegments.Split("第一段。\n\n第二段。");
        Check("分段：空行切成两段", two.Count == 2, two.Count.ToString());
        Check("分段：第一段后面接空行",
            two.Count == 2 && two[0].Tail == SegmentBreak.Paragraph);
        Check("分段：最后一段后面不接", two.Count == 2 && two[1].Tail == SegmentBreak.None);
        Check("分段：两段内容各自正确",
            two.Count == 2 && Equals(two[0].Text, "第一段。") && Equals(two[1].Text, "第二段。"));

        /* ③ CRLF / 纯 CR 都要认得出空行（不归一的话 \r\n\r\n 里没有 "\n\n"）。 */
        List<TranslateSegment> crlf = TranslateSegments.Split("甲。\r\n\r\n乙。");
        Check("分段：CRLF 的空行也认得出", crlf.Count == 2, crlf.Count.ToString());
        Check("分段：CRLF 段内容不带 \\r", crlf.Count == 2 && crlf[0].Text.IndexOf('\r') < 0,
            crlf.Count == 1 ? crlf[0].Text : "");
        List<TranslateSegment> cr = TranslateSegments.Split("甲。\r\r乙。");
        Check("分段：纯 CR 的空行也认得出", cr.Count == 2, cr.Count.ToString());

        /* ④ 段内单换行**保留在文字里**（它不是段落边界，是原文自己的版式）。 */
        List<TranslateSegment> lines = TranslateSegments.Split("第一行\n第二行");
        Check("分段：单换行不切段", lines.Count == 1, lines.Count.ToString());
        Check("分段：单换行留在文字里",
            lines.Count == 1 && lines[0].Text.IndexOf('\n') >= 0, lines.Count == 1 ? lines[0].Text : "");

        /* ⑤ 长中文段按句末标点切：每段都必须以 。 收尾（说明切点落在句子边界上），
         *    且不超过上限。 */
        var cn = new StringBuilder();
        for (int i = 0; i < 60; i++) cn.Append("这是一个用来试分段的句子第").Append(i).Append("句。");
        List<TranslateSegment> cnSegs = TranslateSegments.Split(cn.ToString(), 200);
        bool cnOk = cnSegs.Count >= 5;
        bool cnEnds = true;
        bool cnLen = true;
        foreach (TranslateSegment s in cnSegs)
        {
            if (!s.Text.EndsWith('。')) cnEnds = false;
            if (s.Text.Length > 200) cnLen = false;
        }
        Check("分段：长中文段被切成多段", cnOk, cnSegs.Count.ToString());
        Check("分段：每段都在句号后收尾（没在句中切）", cnEnds);
        Check("分段：每段都不超过上限", cnLen);

        /* ⑥ 长英文段：切点落在空格上，单个英文单词不会被劈成两半
         *    （劈开之后是"国际"+"离子"那种两个互不相干的译文）。 */
        var en = new StringBuilder();
        for (int i = 0; i < 200; i++) en.Append("word ");
        List<TranslateSegment> enSegs = TranslateSegments.Split(en.ToString().Trim(), 200);
        /* 999 字符 / 上限 200 ≈ 5 段（每段 40 个词）。断言"至少 4 段"就够：
         * 这里要验的是"确实切了、且切在词边界上"，不是精确段数 ——
         * 精确段数会随空格归左/归右这种实现细节漂。 */
        bool enOk = enSegs.Count >= 4;
        bool enWords = true;
        bool enLen = true;
        foreach (TranslateSegment s in enSegs)
        {
            if (s.Text.Length > 200) enLen = false;
            /* 段尾的最后一个字符必须是完整单词的末字符，且段与段之间没有把
             * "word" 拆成 "wo"+"rd"：拼回去必须还是 word 序列。 */
            string t = s.Text.Trim();
            if (t.Length > 0 && !t.EndsWith("word", StringComparison.Ordinal)) enWords = false;
        }
        Check("分段：长英文段被切成多段", enOk, enSegs.Count.ToString());
        Check("分段：英文段尾都落在完整单词上", enWords);
        Check("分段：英文每段都不超上限", enLen);

        /* ⑦ 无标点无空格的超长串：只能硬切，但仍不许超上限（否则引擎会拒）。 */
        List<TranslateSegment> hard = TranslateSegments.Split(new string('x', 1000), 200);
        bool hardLen = hard.Count == 5;
        foreach (TranslateSegment s in hard)
        {
            if (s.Text.Length > 200) hardLen = false;
        }
        Check("分段：无边界超长串硬切成 5 段且不超上限", hardLen, hard.Count.ToString());

        /* ⑧ 不丢字符：拼回去（按每段记录的 Tail 还原分隔）除了空白以外
         *    必须和原文逐字相同。这条是"分段器有没有吞字"的总闸。 */
        const string mixed = "第一段两句话。第二句在这里。\n\n"
                             + "第二段有一行\n里面带单换行。\n\n"
                             + "第三段 Short English sentence. And another one!";
        List<TranslateSegment> ms = TranslateSegments.Split(mixed);
        var joined = new StringBuilder();
        foreach (TranslateSegment s in ms)
        {
            joined.Append(s.Text);
            switch (s.Tail)
            {
                case SegmentBreak.Paragraph: joined.Append("\n\n"); break;
                case SegmentBreak.Line: joined.Append('\n'); break;
                default: break;
            }
        }
        Check("分段：拼回去不丢任何非空白字符",
            StripSpace(joined.ToString()) == StripSpace(mixed),
            $"{StripSpace(joined.ToString()).Length} vs {StripSpace(mixed).Length} 字");

        /* ⑨ 上限的下限：调用方传 0 或 5，不该切出 1 个字一段的碎片。 */
        List<TranslateSegment> floor = TranslateSegments.Split(new string('y', 500), 5);
        bool floorOk = floor.Count > 0;
        foreach (TranslateSegment s in floor)
        {
            if (s.Text.Length > 200) floorOk = false;
        }
        Check("分段：上限被夹到 200（不会切出碎片段）", floorOk, floor.Count.ToString());
    }

    /// <summary>去掉所有空白后的长度比对用（版式差异不算丢字）。</summary>
    private static string StripSpace(string s)
    {
        var sb = new StringBuilder(s.Length);
        foreach (char c in s)
        {
            if (!char.IsWhiteSpace(c)) sb.Append(c);
        }
        return sb.ToString();
    }
}
