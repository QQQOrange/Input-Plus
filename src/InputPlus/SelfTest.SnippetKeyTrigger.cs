using System;
using System.Collections.Generic;
using System.Linq;
using InputPlus.Core.Input;
using InputPlus.Core.Qbar;
using InputPlus.Core.Settings;

namespace InputPlus;

public static partial class SelfTest
{
    /// <summary>
    /// 按**物理键流**判别名触发（<see cref="SnippetKeyTrigger"/>）的边界。
    ///
    /// ## 这一组要钉的是什么
    ///
    /// 2026-12-13 的探针实测（独立 WPF 宿主、真实 VK 注入、微软拼音自己组字）：
    /// 用户敲 `；ipdv` 五下键，屏幕上落的是 `；IP地址`。于是"拿文本判"永远比不上，
    /// "拿物理键判"必中 —— 这就是 qbar 与引擎行为不一致的全部原因。
    ///
    /// 换成键流之后唯一的新算法问题就一个：**屏幕字符数 ≠ 键数**。
    /// 所以这一组只钉两件事：
    ///   · 命中长度是**键数**（不是字符数）；
    ///   · 替换起点取"按下触发词第一个键那一刻的文本长度快照"（不是"当前长度 − 键数"）。
    /// 第二条错了的表现不是"不展开"，而是**删进用户正文**，比不展开严重得多
    /// —— 所以下面同时留了一条"英文模式逐字退化"的对照用例。
    ///
    /// 判定规则本身（前缀 / 词边界 / 最长优先 / 大小写）不在这里钉：那套全在
    /// <see cref="SnippetMatcher"/> 里，本模块一个字都没另写。
    /// 单独跑：`InputPlus.exe --selftest --only=SnippetKeyTrigger`。
    /// </summary>
    private static void TestSnippetKeyTrigger()
    {
        /* 键流与快照必须同长；`Folded` 走 SnippetMatcher.Fold(char) —— 和调用方约定一致
         * （一个键一个字符，`；` 与 `;` 折成同一个）。 */
        static (List<char> Keys, List<int> Lenses) Stream(string typed, params int[] lenses)
            => (typed.Select(c => SnippetMatcher.Fold(c)).ToList(), lenses.ToList());

        var ipdv = new List<Snippet> { new() { Trigger = ";ipdv", Text = "身份证号码" } };
        var opt = new HotstringOptions { Prefixes = new List<string> { ";" } };

        /* ① 英文模式（半角直接上屏）：一个键一个字，快照恰好是"当前长度 − 键数"，
         *    所以这里 `ScreenStart` 和旧算法同值 —— **新判据不许改变既有行为**。
         *    前面带一段正文，才能顺带证明起点是按快照取的、不是从 0 起的。 */
        const string english = "hello ;ipdv";
        var (k1, l1) = Stream(";ipdv", 6, 7, 8, 9, 10);
        KeySnippetMatch? m1 = SnippetKeyTrigger.TryMatchByKeys(k1, l1, english, ipdv, opt);
        Check("键流：英文逐字（hello ;ipdv）→ 命中", m1 != null);
        CheckEqual("键流：英文逐字 → KeyLength = 5 键", m1?.KeyLength ?? -1, 5);
        CheckEqual("键流：英文逐字 → ScreenStart 指向那个分号", m1?.ScreenStart ?? -1, 6);
        CheckEqual("键流：英文逐字 → 命中的是 ;ipdv",
            m1?.Snippet.Trigger ?? "<null>", ";ipdv");

        /* ② 中文输入法（2026-12-13 现场的形状）：5 个键只落成 3 个字（`；地址`）。
         *    快照全是"那个键按下时屏幕上已有几个字"：`;` 时是 0，后面四个键时都是 1
         *    （`；` 已经上屏了，字母还在输入法里）。
         *
         *    正确的 ScreenStart = 0（触发词从屏幕第一个字符开始）；
         *    而"当前长度 − 键数" = 3 − 5 = **负数** —— 引擎现在那种算法在这里必然错位。
         *    这是整组里最要紧的一格：它证明"删几个字符"只能由屏幕回答。 */
        const string ime = "；地址";
        var (k2, l2) = Stream("；ipdv", 0, 1, 1, 1, 1);
        KeySnippetMatch? m2 = SnippetKeyTrigger.TryMatchByKeys(k2, l2, ime, ipdv, opt);
        Check("键流：5 键落成 3 字（；地址）→ 命中", m2 != null);
        CheckEqual("键流：5 键落成 3 字 → KeyLength 仍是 5 键（不是 3 个字）",
            m2?.KeyLength ?? -1, 5);
        CheckEqual("键流：5 键落成 3 字 → ScreenStart = 首个键的快照 0",
            m2?.ScreenStart ?? -1, 0);
        Check("键流：5 键落成 3 字时「当前长度 − 键数」是负数（旧算法的错法）",
            ime.Length - 5 < 0);

        /* ③ 键流不够长：只打了 `;ipd`。绝不能"部分命中就展开" —— 那会把用户的半截
         *    触发词换成正文，接着打的 `v` 就落到正文后面去了。 */
        var (k3, l3) = Stream(";ipd", 0, 1, 2, 3);
        Check("键流：键流不足（;ipd）→ 不命中",
            SnippetKeyTrigger.TryMatchByKeys(k3, l3, ";ipd", ipdv, opt) == null);

        /* ④ 快照越界：调用方记错了（或文本被撤销/粘贴改过）。
         *    这时任何推算都是猜，必须整体放弃 —— 猜错就是删进用户正文。 */
        var (k4, l4) = Stream(";ipdv", 7, 8, 9, 10, 11);
        Check("键流：快照大于当前文本长度 → 放弃",
            SnippetKeyTrigger.TryMatchByKeys(k4, l4, ";ipdv", ipdv, opt) == null);

        /* ⑤ 词边界：`x;ipdv` 是在一个词中间，不是用户想打片段的地方。
         *    这一条**不是**本模块新加的规则，是 MatchSpan 里既有的那条，
         *    这里钉的是"键流走的是同一套规则"（而不是另写一个宽松版）。 */
        var (k5, l5) = Stream("x;ipdv", 0, 1, 2, 3, 4, 5);
        Check("键流：前一个键是字母（x;ipdv）→ 不命中（同一套词边界）",
            SnippetKeyTrigger.TryMatchByKeys(k5, l5, "x;ipdv", ipdv, opt) == null);

        /* ⑥ 前缀过滤：`/sig` 不在配置的前缀表（`;`）里，连候选都不算。 */
        var sig = new List<Snippet> { new() { Trigger = "/sig", Text = "签名" } };
        var (k6, l6) = Stream("/sig", 0, 1, 2, 3);
        Check("键流：前缀不在前缀表里（/sig 配 ;）→ 不命中",
            SnippetKeyTrigger.TryMatchByKeys(k6, l6, "/sig", sig, opt) == null);

        /* ⑦ 空缓冲 / 两个列表不同长 / 参数为 null：一律放弃。 */
        Check("键流：空缓冲 → 不命中",
            SnippetKeyTrigger.TryMatchByKeys(new List<char>(), new List<int>(), "", ipdv, opt) == null);
        var (k7, _) = Stream(";ipdv", 0, 1, 2, 3, 4);
        Check("键流：键流与快照不同长 → 放弃",
            SnippetKeyTrigger.TryMatchByKeys(k7, new List<int> { 0, 1, 2, 3 }, ";ipdv", ipdv, opt) == null);
        Check("键流：snippets 为 null → 不命中",
            SnippetKeyTrigger.TryMatchByKeys(k7, new List<int> { 0, 1, 2, 3, 4 }, ";ipdv", null, opt) == null);
        Check("键流：keys 为 null → 不命中",
            SnippetKeyTrigger.TryMatchByKeys(null, new List<int> { 0 }, ";ipdv", ipdv, opt) == null);

        /* ⑧ `ExpandOnSpace` 关着：一条都不展开（与 SnippetInlineExpand 同一语义）。 */
        var off = new HotstringOptions { Prefixes = new List<string> { ";" }, ExpandOnSpace = false };
        Check("键流：ExpandOnSpace 关 → 不命中",
            SnippetKeyTrigger.TryMatchByKeys(k1, l1, english, ipdv, off) == null);

        /* ⑨ 替换结果与原文逐字相同：不写控件（免得白动 Undo 栈和光标）。
         *    正文为空是**正常展开**（"把这个触发词删掉"），不是这一格。 */
        var same = new List<Snippet> { new() { Trigger = ";x", Text = ";x" } };
        var (k8, l8) = Stream(";x", 0, 1);
        Check("键流：替换结果与原文相同 → 不命中",
            SnippetKeyTrigger.TryMatchByKeys(k8, l8, ";x", same, opt) == null);

        /* ⑩ 超过 MaxBuffer 的键流：两个列表**一起截尾巴**，下标才能对上。
         *    这里用 70 个短横线当填充（`-` 不是词字符，不会触发词边界那条），
         *    触发词留在最末 —— 起点必须是第 70 个键的快照，不是"从头数第 5 个"。 */
        string filler = new string('-', 70);
        string longText = filler + ";ipdv";
        var keysLong = (filler + ";ipdv").Select(c => SnippetMatcher.Fold(c)).ToList();
        /* 快照取"按下第 i 个键时屏幕上已经有 i 个字"（每个键正好加一个字），
         * 于是第 70 个键（那个 `;`）的快照是 70，正好等于 `;` 在 longText 里的下标。 */
        var lensLong = Enumerable.Range(0, keysLong.Count).ToList();
        KeySnippetMatch? m3 = SnippetKeyTrigger.TryMatchByKeys(keysLong, lensLong, longText, ipdv, opt);
        CheckEqual("键流：超过 MaxBuffer 时只比尾巴 → KeyLength = 5", m3?.KeyLength ?? -1, 5);
        CheckEqual("键流：超过 MaxBuffer 时快照下标跟着一起截 → ScreenStart = 70",
            m3?.ScreenStart ?? -1, 70);

        /* ⑪ 分隔符：`CanSeparator` = "是分隔符" 且 "用户没关按空格展开"。
         *    两件事必须同时成立 —— 分开写的话按键那边很容易漏掉第二条。 */
        CheckEqual("分隔符：半角空格 → 可以", SnippetKeyTrigger.CanSeparator(' ', opt), true);
        CheckEqual("分隔符：全角空格 U+3000 → 可以（折完是空格）",
            SnippetKeyTrigger.CanSeparator('　', opt), true);
        CheckEqual("分隔符：回车不算（qbar 里是执行选中项）",
            SnippetKeyTrigger.CanSeparator('\r', opt), false);
        CheckEqual("分隔符：字母不算", SnippetKeyTrigger.CanSeparator('i', opt), false);
        CheckEqual("分隔符：ExpandOnSpace 关 → 半角空格也不可以",
            SnippetKeyTrigger.CanSeparator(' ', off), false);
        CheckEqual("分隔符：opt 为 null 按默认值（空格展开开着）",
            SnippetKeyTrigger.CanSeparator(' ', null), true);
    }
}
