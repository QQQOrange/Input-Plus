using System;
using System.Collections.Generic;
using System.Threading;
using InputPlus.Core;
using InputPlus.Core.Gestures;
using InputPlus.Core.Input;
using InputPlus.Core.Settings;
using InputPlus.UI;

namespace InputPlus;

/// <summary>
/// 别名（文本片段）2026-12-03 这一批修复的自检：
///
///   · **大小写不敏感**（`;IPDV` 能触发 `;ipdv`）——
///     这是一次**行为变更**，不是修回退：从 4.5.41 初版到 2026-12-03，
///     匹配层一直是完全大小写敏感（`git log -S "OrdinalIgnoreCase"` 在该文件零命中）。
///   · **展开前先看"屏幕上真的有几个字属于触发词"**（DecideDeleteCount）——
///     这是"别名展开了、触发符号还留在屏幕上"的修法。
///   · 手势预判遍历活集合（后台线程改列表时不许抛"集合已修改"）。
///
/// 全部是纯函数 / 纯逻辑用例：不装钩子、不注入按键、不读真实输入框。
/// 单独跑：`InputPlus.exe --selftest --only=Alias` / `--only=GestureCandidates`。
/// </summary>
public static partial class SelfTest
{
    // ---------------- 缺陷 2：大小写不敏感 ----------------

    private static void TestAliasCase()
    {
        var one = new List<Snippet> { new() { Trigger = ";ipdv", Text = "身份证" } };

        /* ① 用户报的那一条：大写字母打不出来。
         *    `;IPDV` / `;IpDv` 都必须命中 `;ipdv`，而且**删除数仍然是 5**
         *    —— 大小写折叠是 1:1 的，屏幕上的字符数没变，删几个也就不能变。 */
        foreach (string typed in new[] { ";ipdv", ";IPDV", ";IpDv", ";iPdV" })
        {
            var m = SnippetMatcher.MatchSpan(one, typed, "");
            Check($"别名大小写：{typed} 命中 ;ipdv", m != null);
            CheckEqual($"别名大小写：{typed} 的删除数仍是 5", m?.ConsumedLength ?? -1, 5);
        }

        /* ② 全角前缀 + 大写：输入法把 `;` 打成 `；` 时也要命中。 */
        var full = SnippetMatcher.MatchSpan(one, "；IPDV", "");
        Check("别名大小写：全角前缀 ；IPDV 命中", full != null);
        CheckEqual("别名大小写：全角前缀的删除数仍是 5", full?.ConsumedLength ?? -1, 5);

        /* ③ 前缀过滤仍按折叠后比较（`；` 与 `;` 等价），不因大小写改造受影响。 */
        Check("别名大小写：前缀过滤看得懂大写触发词",
            SnippetMatcher.StartsWithAnyPrefix(";IPDV", new[] { ";" }));
        Check("别名大小写：前缀过滤看得懂全角前缀",
            SnippetMatcher.StartsWithAnyPrefix("；IPDV", new[] { ";" }));

        /* ④ 大小写两条并存时的取舍：**先取最长，等长取"大小写完全一致"，
         *    再并列取列表靠前**。顺序写死是为了"同一份配置每次给同一个答案"，
         *    否则用户会看到"有时候命中这条、有时候命中那条"。 */
        var duo = new List<Snippet>
        {
            new() { Trigger = ";Mail", Text = "大写" },
            new() { Trigger = ";mail", Text = "小写" },
        };
        CheckEqual("别名并存：;Mail 命中自己（大小写完全一致优先）",
            SnippetMatcher.MatchSpan(duo, ";Mail", "")?.Snippet.Text ?? "", "大写");
        CheckEqual("别名并存：;mail 命中自己（大小写完全一致优先）",
            SnippetMatcher.MatchSpan(duo, ";mail", "")?.Snippet.Text ?? "", "小写");
        CheckEqual("别名并存：;MAIL 没有精确匹配 → 取列表靠前的那条",
            SnippetMatcher.MatchSpan(duo, ";MAIL", "")?.Snippet.Text ?? "", "大写");

        /* ⑤ 列表顺序反过来，答案也必须跟着"靠前"走 —— 证明第 ④ 条不是碰巧。 */
        var duoReversed = new List<Snippet>
        {
            new() { Trigger = ";mail", Text = "小写" },
            new() { Trigger = ";Mail", Text = "大写" },
        };
        CheckEqual("别名并存（反序）：;MAIL → 靠前的 ;mail",
            SnippetMatcher.MatchSpan(duoReversed, ";MAIL", "")?.Snippet.Text ?? "", "小写");
        CheckEqual("别名并存（反序）：;Mail 仍然命中自己",
            SnippetMatcher.MatchSpan(duoReversed, ";Mail", "")?.Snippet.Text ?? "", "大写");

        /* ⑥ 重复匹配必须稳定（同一输入连问 5 次，答案不许变）。 */
        string first = SnippetMatcher.MatchSpan(duo, ";MAIL", "")?.Snippet.Text ?? "";
        bool stable = true;
        for (int i = 0; i < 5; i++)
            if ((SnippetMatcher.MatchSpan(duo, ";MAIL", "")?.Snippet.Text ?? "") != first) stable = false;
        Check("别名大小写：同一条输入重复匹配结果稳定", stable);

        /* ⑦ 词边界与大小写是两条独立的判据：`;ipdv` 写在词中间仍然不命中。 */
        Check("别名大小写：my;ipdv 不命中（词边界仍然生效）",
            SnippetMatcher.MatchSpan(one, "my;ipdv", "") == null);

        /* ⑧ 长度：ASCII 大小写折叠不改变长度（删除数依赖这一条）。 */
        CheckEqual("别名大小写：LowerAscii 不改变长度", SnippetMatcher.LowerAscii(";IPDV").Length, 5);
        CheckEqual("别名大小写：LowerAscii 只动 ASCII", SnippetMatcher.LowerAscii("；ÄBC"), "；Äbc");
    }

    // ---------------- 缺陷 1：展开时删几个字符 ----------------

    private static void TestAliasDeletePlan()
    {
        /* ① "尾巴上看得见的触发词有几个字"：这是 decide 的唯一事实来源。 */
        CheckEqual("可见长度：整串 ;ipdv", SnippetMatcher.ObservedTailLength("abc;ipdv", ";ipdv"), 5);
        CheckEqual("可见长度：只剩触发符号 ;", SnippetMatcher.ObservedTailLength("abc;", ";ipdv"), 1);
        CheckEqual("可见长度：只剩 ;ip", SnippetMatcher.ObservedTailLength("abc;ip", ";ipdv"), 3);
        CheckEqual("可见长度：大写残留也认得出", SnippetMatcher.ObservedTailLength("abc;IPd", ";ipdv"), 4);
        CheckEqual("可见长度：尾巴没有触发词", SnippetMatcher.ObservedTailLength("abc", ";ipdv"), 0);
        CheckEqual("可见长度：空尾巴", SnippetMatcher.ObservedTailLength("", ";ipdv"), 0);
        CheckEqual("可见长度：空触发词", SnippetMatcher.ObservedTailLength("abc", ""), 0);

        /* ② 删除数决策表（纯函数）。
         *
         * 现场（%TEMP%\clp-snippet-last.txt，2026-12-03）里每一行都是「删除=5」，
         * 而屏幕上的触发符号还在 —— 因为那个 5 是**计划值**，从来没跟屏幕核对过。
         * 这一组就是"核对"这一步的判据。 */
        CheckEqual("删除数：读不到控件文本 → 按计划 5（历史行为）",
            HotkeyEngine.DecideDeleteCount(0, 5, mirrorReadable: false), 5);
        CheckEqual("删除数：读到了但认不出触发词 → 仍按计划 5（控制台返回整屏文本那一格）",
            HotkeyEngine.DecideDeleteCount(0, 5, mirrorReadable: true), 5);
        CheckEqual("删除数：屏幕上只剩一个触发符号 ; → 只删 1（**这是缺陷 1 的核心**）",
            HotkeyEngine.DecideDeleteCount(1, 5, mirrorReadable: true), 1);
        CheckEqual("删除数：屏幕上只剩 ;ip → 删 3",
            HotkeyEngine.DecideDeleteCount(3, 5, mirrorReadable: true), 3);
        CheckEqual("删除数：整串都在 → 删 5",
            HotkeyEngine.DecideDeleteCount(5, 5, mirrorReadable: true), 5);
        CheckEqual("删除数：观察值不可能超过计划值（绝不多删正文）",
            HotkeyEngine.DecideDeleteCount(9, 5, mirrorReadable: true), 5);
        CheckEqual("删除数：计划值为 0 → 一个都不删",
            HotkeyEngine.DecideDeleteCount(0, 0, mirrorReadable: false), 0);

        /* ③ 补删用的两个判定（大小写不敏感之后仍逐条成立）。 */
        CheckEqual("补删：尾巴只有符号 → 认出 1 字", HotkeyEngine.TrailingTriggerHeadLength(";", ";ipdv"), 1);
        CheckEqual("补删：符号 + 两字母 → 认出 3 字", HotkeyEngine.TrailingTriggerHeadLength("x;ip", ";ipdv"), 3);
        CheckEqual("补删：大写残留认得出", HotkeyEngine.TrailingTriggerHeadLength("x;IP", ";ipdv"), 3);
        CheckEqual("补删：整串都在 → 交给后缀那条，这里返回 0",
            HotkeyEngine.TrailingTriggerHeadLength(";ipdv", ";ipdv"), 0);
        CheckEqual("补删：后缀那条认整串", HotkeyEngine.TrailingTriggerLength(";ipdv", ";ipdv"), 5);
        CheckEqual("补删：单个字符不算后缀残留（避免正文以 ; 结尾时误删）",
            HotkeyEngine.TrailingTriggerLength("x;", ";ipdv"), 0);

        /* ③-b ★ 2026-12-04（BUG-11 回归）：**前后缀必须能分开**。
         *
         * v1.7.96 把 `TrailingTriggerLength` 的实现换成了 `ObservedTailLength`（前缀判据），
         * 两条互补路径塌成了一条：最弱的前缀判据被接到「一次删 keep 个」那条路上
         * （绕过 `peelOne` 保护），而后缀残留（只删掉了头部，屏幕留着 `pdv`）两条路径
         * 都返回 0 → **永久不补删**。
         *
         * 现有两条用例（整串 / 单字符）恰好落在前后缀**重合**区，抓不到这个反转，
         * 所以必须补下面这三条 —— 它们在 v1.7.96 上分别得 3 / 0 / 0。 */
        CheckEqual("补删：后缀那条**不认**前缀残留（否则最弱判据会一次删 3 个，绕过 peelOne）",
            HotkeyEngine.TrailingTriggerLength("x;ip", ";ipdv"), 0);
        CheckEqual("补删：后缀那条**认得出**后缀残留（否则屏幕永久留着 pdv）",
            HotkeyEngine.TrailingTriggerLength("xpdv", ";ipdv"), 3);
        CheckEqual("补删：后缀残留大小写不敏感（回退到旧实现时最容易漏这条）",
            HotkeyEngine.TrailingTriggerLength("xPDV", ";ipdv"), 3);
        CheckEqual("补删：后缀残留 2 个字也认（;ipdv 的 dv）",
            HotkeyEngine.TrailingTriggerLength("xdv", ";ipdv"), 2);
        CheckEqual("补删：空尾巴", HotkeyEngine.TrailingTriggerLength("", ";ipdv"), 0);
        CheckEqual("补删：空触发词", HotkeyEngine.TrailingTriggerLength("xpdv", ""), 0);

        /* ④ 真实触发词钉住：用户那 14 条全是 5 字符、带 `;` 前缀。 */
        var real = new List<Snippet> { new() { Trigger = ";ipdv", Text = "正文" } };
        var hit = SnippetMatcher.MatchSpan(real, ";IPDV", "");
        CheckEqual("真实触发词：;IPDV 命中 ;ipdv 且删 5 字", hit?.ConsumedLength ?? -1, 5);

        /* ④-b ★ QA 静态预检提的洞：删除上界的承诺是"永远不大于 consumedLength"，
         * 而 `ConsumedLength >= 1` 曾经是**外部假设**（`IsValidTrigger` 拒绝空串 +
         * 匹配器对空触发词 continue）。这里把那条假设本身也钉住：
         *   · 命中时 `ConsumedLength` 必须 ≥ 1；
         *   · 万一它真的是 0（将来有人改坏了），上界函数**也不许**删出 1 个字来。 */
        Check("触发词长度：命中时 ConsumedLength 恒 ≥ 1（上界函数据此才敢用 consumed）",
            (hit?.ConsumedLength ?? 0) >= 1, (hit?.ConsumedLength ?? -1).ToString());
        CheckEqual("删除上界：consumed=0 时一个字都不许删（不再靠 Max(1,·) 兜）",
            HotkeyEngine.CapComposingDeletes(5, 0), 0);
        CheckEqual("删除上界：consumed=0 且计划也是 0 → 仍是 0",
            HotkeyEngine.CapComposingDeletes(0, 0), 0);

        /* ⑤ ★ 2026-12-03（第二次返工）：**这里再没有 consumed + 1**。
         *
         * 上一版有个 `PlannedDeletes`，会在"原生钩子模式下那个触发空格漏到前台"时 +1。
         * 用户实测**多删了一个字符**：中文输入法把那个空格拿去提交组字，
         * 屏幕上是 5 个字却删了 6 个。现在空格由原生吞键表预装吞掉
         * （见 HotkeyEngine.SpaceArm.cs），删除数上界恒为 consumedLength。
         *
         * 下面三格钉住"上界不会偷偷松开"：
         *   · 看得见 5 个字、触发词 5 字  → 5（不是 6）；
         *   · 看得见 9 个字（不可能）    → 夹到 5；
         *   · 组字路径算出来 6 / 13       → 夹到 5（`MaxDeletesOverConsumed` 已改成 0）。 */
        CheckEqual("删除上界：看得见 5 个字 → 删 5（不再有 +1）",
            HotkeyEngine.DecideDeleteCount(5, 5, mirrorReadable: true), 5);
        CheckEqual("删除上界：观察值超了也只删 5（绝不多删正文）",
            HotkeyEngine.DecideDeleteCount(9, 5, mirrorReadable: true), 5);
        CheckEqual("删除上界：组字路径算出 6 被夹回 5",
            HotkeyEngine.CapComposingDeletes(6, 5), 5);
        CheckEqual("删除上界：组字路径算出 13 被夹回 5",
            HotkeyEngine.CapComposingDeletes(13, 5), 5);
        CheckEqual("删除上界：组字路径只删前缀 1 个字时不受影响",
            HotkeyEngine.CapComposingDeletes(1, 5), 1);
        CheckEqual("删除上界：上界常量就是 0（改这个数之前先读它的注释）",
            HotkeyEngine.MaxDeletesOverConsumed, 0);

        /* ⑥ 并表：预装的那一位必须**并进**绑定键表，而不是替换它。 */
        {
            var masks = new Dictionary<int, int> { [0x14] = 0xFFFF };   // CapsLock
            HotkeyEngine.MergeSwallowExtra(masks, 0x20);
            Check("并表：空格以 0xFFFF（任何修饰键状态都吞）并入",
                masks.TryGetValue(0x20, out int m) && m == 0xFFFF, masks.TryGetValue(0x20, out int m2) ? m2.ToString("X4") : "缺失");
            Check("并表：绑定键一位都没动", masks.TryGetValue(0x14, out int cap) && cap == 0xFFFF);
        }
        {
            /* 已经绑了空格（用户把空格绑进层里）→ 掩码要**按位或**，不能覆盖成别的。 */
            var masks = new Dictionary<int, int> { [0x20] = 0x0001 };
            HotkeyEngine.MergeSwallowExtra(masks, 0x20);
            CheckEqual("并表：已有空格的掩码被按位或成全吞", masks[0x20], 0xFFFF);
        }
        {
            /* disarm 走的就是这一格：-1 不动表，差分推表随后会把 0x20 清零。 */
            var masks = new Dictionary<int, int>();
            HotkeyEngine.MergeSwallowExtra(masks, -1);
            Check("撤装：-1 不往表里加任何东西", masks.Count == 0, masks.Count.ToString());
        }
        {
            var masks = new Dictionary<int, int> { [0x20] = 0xFFFF };
            HotkeyEngine.MergeSwallowExtra(masks, 999);      // 非法 vk
            CheckEqual("撤装：非法 vk 不动表", masks.Count, 1);
        }

        /* ⑦ 撞名判据与匹配层共用同一个键（SnippetMatcher.SameTrigger）。 */
        Check("判重：;mail 与 ;Mail 是同一条", SnippetMatcher.SameTrigger(";mail", ";Mail"));
        Check("判重：；mail 与 ;mail 是同一条（全角折叠）", SnippetMatcher.SameTrigger("；mail", ";mail"));
        Check("判重：;mail 与 ;mail2 不是同一条", !SnippetMatcher.SameTrigger(";mail", ";mail2"));
        Check("判重：判重键不影响显示用原文", SnippetMatcher.TriggerKey(";Mail") == ";mail");
    }

    // ---------------- 原生钩子下"预装吞空格"：不再猜那颗空格上不上屏 ----------------

    /// <summary>
    /// 引擎级回归：`;ipdv` + 空格在**两种钩子模式**下都必须"正文一个字不少"。
    ///
    /// 背景（2026-12-03 第二次返工）：上一版给原生模式加了 `consumed + 1` ——
    /// 假设那颗触发空格必然上屏。用户实测**多删一个字符**：中文输入法把那个空格
    /// 拿去提交组字了，根本没落屏，屏幕上是 5 个字却删了 6 个。
    ///
    /// 现在的机制（<c>HotkeyEngine.SpaceArm.cs</c>）：
    ///   · 缓冲区尾巴命中触发词 → 把 VK_SPACE 预装进原生吞键表 → 空格**不落屏**；
    ///   · 命中就展开，删除数 = consumedLength（5），一个不多；
    ///   · 不命中 / 处理不了 → 外框把那一颗空格**补发**回去（恰好一次）。
    ///
    /// ⚠ 这一组证明的是"状态机 + 请求序列"，**不是端到端画面**：自检全程 `DryRun`，
    /// 一个退格/空格都不会真的发到前台。屏幕级验收仍然必须人工做
    /// （记事本 + 中文输入法，`;ipdv` 与 `；ipdv` 各 3 次，见 docs/fix-alias-v2-2026-12-03.md）。
    /// </summary>
    private static void TestAliasSpaceSwallow()
    {
        var engines = new List<HotkeyEngine>();
        var queues = new List<ActionQueue>();
        var maskWrites = new List<(int Vk, int Mask)>();
        var taps = new List<(int Vk, int Times)>();

        /* 两个探针，缺一不可：
         *   · `SwallowMaskWriterForTest` 拦在"写原生吞键表"之前 —— 证明 arm/disarm
         *     **真的改了那张表**，而不只是改了一个状态位；
         *   · `TapAllForTest` 拦在"真的 SendInput"之前 —— 证明补发**恰好一次**。
         *
         * 为什么不能用 `DryRun` 当判据：干跑下 `SendCount` 直接返回成功，
         * 任何依赖"真的发包"的分支都是恒绿的（上一轮 QA 抓到的假绿就是这个）。 */
        NativeHook.SwallowMaskWriterForTest = (vk, mask) => maskWrites.Add((vk, mask));
        InputSender.TapAllForTest = (vk, times) =>
        {
            taps.Add((vk, times));
            return times;                 // 默认"全都发出去了"
        };

        try
        {
            /* 造一台引擎。`native` = 这台进程里"吞键由原生表执行"（用户那台机器的形状）：
             * 两个缝必须同时打开，否则 arming 那一整段在自检里一行都走不到。 */
            HotkeyEngine Make(bool native, Func<AppSettings> settings, out List<Action> queued)
            {
                var q = new ActionQueue();
                var e = new HotkeyEngine(q, settings, (_, _) => true)
                {
                    EditableForTest = () => true,
                };
                if (native)
                {
                    e.SwallowEffectiveForTest = false;   // 返回值被丢弃
                    e.NativeModeForTest = true;          // 有一张原生表可写
                }
                var captured = new List<Action>();
                e.QueueForTest = a => { lock (captured) captured.Add(a); return true; };
                queued = captured;
                engines.Add(e);
                queues.Add(q);
                return e;
            }

            static AppSettings SnippetSettings()
            {
                var s = DefaultSettings.Create();
                foreach (var t in s.Triggers) t.Enabled = false;
                s.Global.Snippets.Clear();
                s.Hotstring.Prefix = ";";
                s.Hotstring.ExpandOnSpace = true;
                s.Hotstring.VerifyWithControlText = false;
                s.Global.Snippets.Add(new Snippet { Trigger = ";ipdv", Text = "身份证" });
                return s;
            }

            /* `;` = 0xBA；字母键的虚拟码是**大写** ASCII（'I' = 0x49）。 */
            static void TypeTrigger(HotkeyEngine e)
            {
                foreach (int vk in new[] { 0xBA, 'I', 'P', 'D', 'V' })
                {
                    e.SimulateKey(vk, true);
                    e.SimulateKey(vk, false);
                }
            }

            /* ★ 2026-12-04（BUG-04）：判据已经换成原生给的事实（FLAG_SWALLOWED），
             * 所以"这颗空格在原生层被吞了"必须由自检显式喂进去 ——
             * 以前是拿 `_snippetSpaceArmed` 去猜的。 */
            static void PressSpace(HotkeyEngine e)
            {
                e.SimulateKey(0x20, true);
                e.SimulateKey(0x20, false);
            }

            /// <summary>按一颗**在原生层已经被吞键表吞掉**的空格。</summary>
            static void PressSpaceSwallowedByNative(HotkeyEngine e)
            {
                e.SimulateKey(0x20, true, HotkeyEngine.NativeFlagSwallowed);
                e.SimulateKey(0x20, false, HotkeyEngine.NativeFlagSwallowed);
            }

            static void Flush(List<Action> queued)
            {
                lock (queued)
                {
                    foreach (var work in queued) work();
                    queued.Clear();
                }
            }

            /* ---- ① 托管钩子（返回值真的会执行）：删 5，从不预装 ---- */
            {
                var s = SnippetSettings();
                var e = Make(false, () => s, out var queued);
                int before = e.SnippetDeletesForTest;

                TypeTrigger(e);
                Check("托管模式：打完触发词**不**预装（空格本来就吞得掉）",
                    !e.SnippetSpaceArmedForTest && e.SnippetSpaceExtraVkForTest == -1,
                    $"armed={e.SnippetSpaceArmedForTest} extra={e.SnippetSpaceExtraVkForTest}");

                PressSpace(e);
                Flush(queued);
                CheckEqual("托管模式：删除数 == consumed（5）", e.SnippetDeletesForTest - before, 5);
                CheckEqual("托管模式：从不需要补发空格", taps.Count(t => t.Vk == 0x20), 0);
            }

            /* ---- ② 原生钩子（返回值被丢弃）：靠预装吞住空格，删除数仍然是 5 ---- */
            {
                maskWrites.Clear();
                taps.Clear();
                var s = SnippetSettings();
                var e = Make(true, () => s, out var queued);
                int before = e.SnippetDeletesForTest;

                TypeTrigger(e);
                Check("原生模式：打完 ;ipdv 就预装了下一颗空格",
                    e.SnippetSpaceArmedForTest && e.SnippetSpaceExtraVkForTest == 0x20,
                    $"armed={e.SnippetSpaceArmedForTest} extra=0x{e.SnippetSpaceExtraVkForTest:X2}");
                Check("原生模式：预装**同步**写进了原生表（0x20 → 0xFFFF），没有排队等界面线程",
                    maskWrites.Any(w => w.Vk == 0x20 && w.Mask == 0xFFFF),
                    string.Join(",", maskWrites.Select(w => $"0x{w.Vk:X2}:0x{w.Mask:X4}")));

                PressSpaceSwallowedByNative(e);
                Flush(queued);

                /* 这一格就是用户报的那条：以前是 6（多删一个正文字），现在是 5。 */
                CheckEqual("原生模式：删除数 == consumed（5，**不是 6**）",
                    e.SnippetDeletesForTest - before, 5);
                CheckEqual("原生模式：命中后不补发空格（补了屏幕上就会多一个空格）",
                    taps.Count(t => t.Vk == 0x20), 0);
                Check("原生模式：命中后立刻撤掉预装",
                    !e.SnippetSpaceArmedForTest && e.SnippetSpaceExtraVkForTest == -1,
                    $"armed={e.SnippetSpaceArmedForTest} extra={e.SnippetSpaceExtraVkForTest}");
                Check("原生模式：撤装把 0x20 的掩码写回 0（表恢复成只有绑定键）",
                    maskWrites.Any(w => w.Vk == 0x20 && w.Mask == 0),
                    string.Join(",", maskWrites.Select(w => $"0x{w.Vk:X2}:0x{w.Mask:X4}")));
            }

            /* ---- ③ armed 但不命中：**恰好补发一颗**空格，并且撤装 ---- */
            {
                maskWrites.Clear();
                taps.Clear();
                var s = SnippetSettings();
                AppSettings current = s;
                var e = Make(true, () => current, out var queued);

                TypeTrigger(e);
                Check("补发：命中后确实 armed 了", e.SnippetSpaceArmedForTest);

                /* 构造"armed 之后缓冲区不再命中"的现场：设置被换掉（重载）。
                 * 这是真实可能发生的（用户在设置页删掉/改了这条别名），
                 * 也是唯一能稳定复现"空格已经被吞、但这次没东西可展开"的路径。 */
                var reloaded = SnippetSettings();
                reloaded.Global.Snippets.Clear();
                current = reloaded;

                /* ★ 2026-12-04（BUG-04）：这一颗空格**在原生层已经被吞了** ——
                 * 判据现在只认这个事实（FLAG_SWALLOWED），不再靠 armed 去猜。 */
                PressSpaceSwallowedByNative(e);
                Flush(queued);

                int spaceTaps = taps.Count(t => t.Vk == 0x20);
                CheckEqual("补发：**恰好**补 1 颗空格（不是 0 也不是 2）", spaceTaps, 1);
                CheckEqual("补发：补的是 1 次点击（不是连发）",
                    taps.Where(t => t.Vk == 0x20).Select(t => t.Times).DefaultIfEmpty(0).Max(), 1);
                Check("补发：补完立刻撤装（下一颗空格不再归我）",
                    !e.SnippetSpaceArmedForTest && e.SnippetSpaceExtraVkForTest == -1,
                    $"armed={e.SnippetSpaceArmedForTest} extra={e.SnippetSpaceExtraVkForTest}");
                CheckEqual("补发：没命中就一个字符都不删", e.SnippetDeletesForTest, 0);
            }

            /* ---- ④ 带修饰键 / 按了别的键 → 立刻撤装（否则 Ctrl+Space 会被吃掉） ---- */
            {
                maskWrites.Clear();
                taps.Clear();
                var s = SnippetSettings();
                var e = Make(true, () => s, out var queued);

                TypeTrigger(e);
                Check("撤装：打字期间 armed", e.SnippetSpaceArmedForTest);

                /* Ctrl 按下 = "带修饰键的键"来临的前兆。它本身也是"非空格键"，
                 * 两条判据都会撤装 —— 这里钉住结果：armed 必须没了。 */
                e.SimulateKey(0x11, true);           // VK_CONTROL
                Check("撤装：按下 Ctrl 后不再 armed",
                    !e.SnippetSpaceArmedForTest && e.SnippetSpaceExtraVkForTest == -1,
                    $"armed={e.SnippetSpaceArmedForTest} extra={e.SnippetSpaceExtraVkForTest}");
                Check("撤装：Ctrl 按下时把 0x20 的掩码写回 0",
                    maskWrites.Any(w => w.Vk == 0x20 && w.Mask == 0),
                    string.Join(",", maskWrites.Select(w => $"0x{w.Vk:X2}:0x{w.Mask:X4}")));

                /* Ctrl+Space 因此不会被吞（原生表里 0x20 已经清零）——
                 * 这一下如果还 armed，输入法切换/窗口菜单就全废了。 */
                taps.Clear();
                PressSpace(e);
                Flush(queued);
                CheckEqual("撤装：之后按空格不预装、也不补发", taps.Count(t => t.Vk == 0x20), 0);
            }

            /* ---- ⑤ 看门狗：armed 超过 2 秒无条件撤掉（宁可漏一次展开） ---- */
            {
                var s = SnippetSettings();
                long now = 10_000_000;
                var e = Make(true, () => s, out _);
                e.ClockForTest = () => now;

                TypeTrigger(e);
                Check("看门狗：打字后 armed", e.SnippetSpaceArmedForTest);

                now += HotkeyEngine.SnippetSpaceArmTtlMs - 1;
                e.CheckHoldThresholdForTest();
                Check("看门狗：还没到期时**不许**撤（1.999s）", e.SnippetSpaceArmedForTest);

                now += 1;                             // 正好 2000ms
                e.CheckHoldThresholdForTest();
                Check("看门狗：到期就撤（2000ms）",
                    !e.SnippetSpaceArmedForTest && e.SnippetSpaceExtraVkForTest == -1,
                    $"armed={e.SnippetSpaceArmedForTest} extra={e.SnippetSpaceExtraVkForTest}");
            }

            /* ---- ⑥ 换输入框 → 撤装；那一颗空格仍要补发（它已经被吞了） ---- */
            {
                taps.Clear();
                var s = SnippetSettings();
                var e = Make(true, () => s, out var queued);

                /* 先固定"当前焦点"为 A 框，再打字。 */
                e.FocusProbeForTest = () => ((IntPtr)0x1001, (IntPtr)0x1001);
                TypeTrigger(e);
                Check("换焦点：打字后 armed", e.SnippetSpaceArmedForTest);

                /* 焦点换到 B 框：下一次判定会清缓冲 + 撤预装（disarm 清单第 ④ 条）。
                 * 但那颗空格**在 C# 看到事件之前**就已经被原生表吞掉了 ——
                 * 所以仍然必须补发，用户不能因为"点了下鼠标"就打不出空格。 */
                e.FocusProbeForTest = () => ((IntPtr)0x2002, (IntPtr)0x2002);
                PressSpaceSwallowedByNative(e);
                Flush(queued);

                CheckEqual("换焦点：恰好补 1 颗空格（被吞的那颗要还回去）",
                    taps.Count(t => t.Vk == 0x20), 1);
                Check("换焦点：撤装", !e.SnippetSpaceArmedForTest, e.SnippetSpaceArmedForTest.ToString());
                CheckEqual("换焦点：没有命中就不删字", e.SnippetDeletesForTest, 0);
            }

            /* ---- ⑦ 暂停 / 退出 → 撤装（这两个是"空格最容易失灵"的时刻） ---- */
            {
                var s = SnippetSettings();
                var e = Make(true, () => s, out _);

                TypeTrigger(e);
                Check("暂停：打字后 armed", e.SnippetSpaceArmedForTest);
                e.Enabled = false;                    // 托盘"暂停"
                Check("暂停：置 Enabled=false 立刻撤装",
                    !e.SnippetSpaceArmedForTest && e.SnippetSpaceExtraVkForTest == -1,
                    $"armed={e.SnippetSpaceArmedForTest} extra={e.SnippetSpaceExtraVkForTest}");

                e.Enabled = true;
                /* 缓冲里还留着上一次打的那串触发词（`Enabled` 切换只复位触发键会话，
                 * 不动片段缓冲）。直接再打一遍会拼成 `;ipdv;ipdv`，词边界判据会
                 * **正确地**拒绝命中 —— 所以先退格把这 5 个字擦掉。 */
                for (int i = 0; i < 5; i++)
                {
                    e.SimulateKey(0x08, true);
                    e.SimulateKey(0x08, false);
                }
                TypeTrigger(e);
                Check("退出：重新打字后又 armed", e.SnippetSpaceArmedForTest);
                e.Dispose();
                Check("退出：Dispose 撤装（宿主/托盘重启的窗口里不能留着吞空格）",
                    !e.SnippetSpaceArmedForTest && e.SnippetSpaceExtraVkForTest == -1,
                    $"armed={e.SnippetSpaceArmedForTest} extra={e.SnippetSpaceExtraVkForTest}");
            }

            /* ---- ⑧ 设置重载（显式通知）→ 立刻撤装 ---- */
            {
                var s = SnippetSettings();
                var e = Make(true, () => s, out _);
                TypeTrigger(e);
                Check("设置重载：打字后 armed", e.SnippetSpaceArmedForTest);
                e.NotifySettingsReloaded();
                Check("设置重载：通知后立刻撤装",
                    !e.SnippetSpaceArmedForTest && e.SnippetSpaceExtraVkForTest == -1,
                    $"armed={e.SnippetSpaceArmedForTest} extra={e.SnippetSpaceExtraVkForTest}");
            }

            /* ---- ⑨ 退格把触发词删掉一个字母 → 必须立刻撤装 ----
             *
             * 这一格覆盖 `RefreshSnippetSpaceArming` 的**退格调用点**（`Triggers.cs:820/826`）。
             * 漏了它的表现：打完 `;ipdv` 已经 armed，用户退格改成 `;ipd`（不再命中任何触发词），
             * 那颗空格却仍然被表吞掉 —— 展开不了、也没人补发，用户打不出空格。 */
            {
                maskWrites.Clear();
                taps.Clear();
                var s = SnippetSettings();
                var e = Make(true, () => s, out _);

                TypeTrigger(e);
                Check("退格撤装：打字后 armed", e.SnippetSpaceArmedForTest);

                e.SimulateKey(0x08, true);           // 退格 → 缓冲变成 ;ipd
                e.SimulateKey(0x08, false);

                Check("退格撤装：缓冲区不再命中 → 立刻撤装",
                    !e.SnippetSpaceArmedForTest && e.SnippetSpaceExtraVkForTest == -1,
                    $"armed={e.SnippetSpaceArmedForTest} extra={e.SnippetSpaceExtraVkForTest}");
                Check("退格撤装：把 0x20 的掩码写回 0",
                    maskWrites.Any(w => w.Vk == 0x20 && w.Mask == 0),
                    string.Join(",", maskWrites.Select(w => $"0x{w.Vk:X2}:0x{w.Mask:X4}")));
                CheckEqual("退格撤装：这一格不补发空格（那颗空格根本没被吞）",
                    taps.Count(t => t.Vk == 0x20), 0);
            }

            /* ---- ⑩ 别名被禁用 / 被清空 → 不再预装（列表现算的守门） ----
             *
             * 覆盖两条"配置变了"的路：
             *   a) 触发词还在列表里但 `Enabled=false`（匹配层会跳过它）；
             *   b) 整个列表被清空（`ObserveSnippet` 的 ① 早退，那里也要 disarm）。 */
            {
                var s = SnippetSettings();
                s.Global.Snippets[0].Enabled = false;      // a) 禁用
                var e = Make(true, () => s, out _);
                TypeTrigger(e);
                Check("禁用别名：不预装（命中的前提是 Enabled）",
                    !e.SnippetSpaceArmedForTest && e.SnippetSpaceExtraVkForTest == -1,
                    $"armed={e.SnippetSpaceArmedForTest} extra={e.SnippetSpaceExtraVkForTest}");
            }
            {
                var s = SnippetSettings();
                var e = Make(true, () => s, out _);
                TypeTrigger(e);
                Check("清空别名：打字时 armed", e.SnippetSpaceArmedForTest);

                s.Global.Snippets.Clear();                 // b) 用户把别名全删了
                e.SimulateKey('X', true);                  // 下一个键走 ① 早退
                e.SimulateKey('X', false);

                Check("清空别名：下一次按键就撤装（① 早退那条路也要 disarm）",
                    !e.SnippetSpaceArmedForTest && e.SnippetSpaceExtraVkForTest == -1,
                    $"armed={e.SnippetSpaceArmedForTest} extra={e.SnippetSpaceExtraVkForTest}");
            }

            /* ---- ⑪ ★ 2026-12-04（BUG-04）：判据必须是原生给的**事实**，不是 armed 的推断 ----
             *
             * 这两条在 v1.7.96 上分别会红 / 绿，正好是 BUG-04 的两个方向：
             *   a) 原生说吞了（bit31=1），但 C# 侧此刻已经 disarm（看门狗到期 / 换焦点 /
             *      设置重载 / 钩子重装 都会 disarm）→ **仍然必须补发**。
             *      v1.7.96 用 `_snippetSpaceArmed` 当判据 → 判成"没吞" → 空格永久丢失。
             *   b) 原生说**没**吞（bit31=0），但 C# 侧还 armed → **绝不能补发**
             *      （补了屏幕上就多一个空格）。
             *      v1.7.96 判成"吞了" → 引擎没认领时多补一颗空格。 */
            {
                // a) 原生说吞了、但此刻已经 disarm → 仍要补发
                taps.Clear();
                var s = SnippetSettings();
                AppSettings current = s;
                var e = Make(true, () => current, out var queued);

                TypeTrigger(e);
                Check("判据 a：打字后 armed（前置条件）", e.SnippetSpaceArmedForTest);

                /* 先让引擎**不可能认领**这一颗空格：设置被换掉、别名清空
                 * （与 ③ 同一条真实路径 —— 用户在设置页把这条别名删了）。
                 *
                 * ⚠ 这一步不能省：只看门狗 disarm **不清缓冲**，缓冲里还留着 `;ipdv`，
                 * 引擎会照常命中并展开 —— 那本来就是对的（空格被吞了、展开用掉了它），
                 * 补发反而会多一个空格。于是"引擎没认领"这个前提根本不成立，
                 * 断言就成了一条恒绿的假绿。 */
                var reloaded = SnippetSettings();
                reloaded.Global.Snippets.Clear();
                current = reloaded;

                /* 模拟"泵滞后期间发生了一次 disarm"：看门狗到期就是最常见的那一种。
                 * 时钟拨到 0 → `SnippetSpaceArmExpired` 的 `nowMs < armedAtMs` 那一格 → 立即到期。 */
                e.ClockForTest = () => 0;
                e.CheckHoldThresholdForTest();          // 看门狗立即到期 → disarm
                Check("判据 a：此刻已经 disarm（判据不能靠它）",
                    !e.SnippetSpaceArmedForTest,
                    $"armed={e.SnippetSpaceArmedForTest}");

                PressSpaceSwallowedByNative(e);
                Flush(queued);
                CheckEqual("判据 a：原生说吞了 → 即使已 disarm 也必须补发（v1.7.96 上是 0）",
                    taps.Count(t => t.Vk == 0x20), 1);
            }
            {
                // b) 原生说没吞、但此刻还 armed → 绝不能补发
                taps.Clear();
                var s = SnippetSettings();
                AppSettings current = s;
                var e = Make(true, () => current, out var queued);

                TypeTrigger(e);
                Check("判据 b：打字后 armed（前置条件）", e.SnippetSpaceArmedForTest);

                /* 引擎**不可能认领**这一颗空格（别名被清空，走 ObserveSnippet 的 ① 早退），
                 * 而 armed 还没撤 —— 原生表里的 0x20 已经被别的路径清零了，这一颗根本没被吞。
                 *
                 * ⚠ 必须复用**同一台**引擎换设置：另起一台用清空后的设置去打字，
                 * 它从头到尾都不会 armed（没有可命中的触发词），前置条件永远不成立。 */
                var reloaded = SnippetSettings();
                reloaded.Global.Snippets.Clear();
                current = reloaded;
                Check("判据 b：armed 确实还在（判据不能靠它）",
                    e.SnippetSpaceArmedForTest,
                    $"armed={e.SnippetSpaceArmedForTest}");

                /* 直接喂"原生说没吞"的那一颗：不带 bit31。 */
                PressSpace(e);
                Flush(queued);
                CheckEqual("判据 b：原生说没吞 → 绝不补发（补了屏幕上就多一个空格）",
                    taps.Count(t => t.Vk == 0x20), 0);
            }

            /* ⑫ 纯函数：FLAG_SWALLOWED 那一位的读法。 */
            Check("判据：bit31 置位 = 原生已吞",
                HotkeyEngine.SwallowedByNativeFlag(0x8000_0000u));
            Check("判据：bit31 未置位 = 没吞",
                !HotkeyEngine.SwallowedByNativeFlag(0u));
            Check("判据：别的位不影响（0x0000_0001 不是吞键位）",
                !HotkeyEngine.SwallowedByNativeFlag(0x0000_0001u));
            Check("判据：bit31 混在别的位里也认得出",
                HotkeyEngine.SwallowedByNativeFlag(0x8000_0001u));
        }
        finally
        {
            NativeHook.SwallowMaskWriterForTest = null;
            InputSender.TapAllForTest = null;
            foreach (var e in engines) { try { e.Dispose(); } catch { } }
            foreach (var q in queues) { try { q.Dispose(); } catch { } }
        }
    }

    // ---------------- 预装吞空格的纯函数（状态机逐条钉住） ----------------

    /// <summary>
    /// arming 的三个纯函数：**何时装 / 何时算过期 / 怎么并表**。
    ///
    /// 拆成纯函数是为了能被自检逐格跑完：这三个判据一旦错，症状全是
    /// "用户打不出空格"或者"展开后多一个空格"，而两种都不会在日志里自己喊出来。
    /// </summary>
    private static void TestSnippetSpaceArmRules()
    {
        /* ① 三种条件缺一不可（8 格全跑，不抽查）。 */
        foreach (bool matched in new[] { true, false })
        {
            foreach (bool onSpace in new[] { true, false })
            {
                foreach (bool swallow in new[] { true, false })
                {
                    bool expect = matched && onSpace && !swallow;
                    bool actual = HotkeyEngine.ShouldArmSnippetSpace(matched, onSpace, swallow);
                    Check($"预装判据：命中={matched} 空格展开={onSpace} 吞键生效={swallow} → {expect}",
                        actual == expect, $"期望 {expect}，实际 {actual}");
                }
            }
        }

        /* ② 托管模式（吞键生效）**永远不预装** —— 那会让同一颗空格被吞两次。 */
        Check("预装判据：托管模式下即便命中也不预装",
            !HotkeyEngine.ShouldArmSnippetSpace(true, true, swallowEffective: true));
        /* ③ 关掉「按空格展开」时，空格与别名无关，一个都不该吞。 */
        Check("预装判据：关掉空格展开就不预装",
            !HotkeyEngine.ShouldArmSnippetSpace(true, expandOnSpace: false, swallowEffective: false));

        /* ④ 看门狗边界（含时钟回拨）。 */
        Check("看门狗：未 armed 时永远不算到期",
            !HotkeyEngine.SnippetSpaceArmExpired(false, 0, long.MaxValue));
        Check("看门狗：0ms 不算到期",
            !HotkeyEngine.SnippetSpaceArmExpired(true, 1000, 1000));
        Check("看门狗：1999ms 不算到期",
            !HotkeyEngine.SnippetSpaceArmExpired(true, 1000, 1000 + HotkeyEngine.SnippetSpaceArmTtlMs - 1));
        Check("看门狗：正好 2000ms 到期",
            HotkeyEngine.SnippetSpaceArmExpired(true, 1000, 1000 + HotkeyEngine.SnippetSpaceArmTtlMs));
        Check("看门狗：超过 2000ms 到期",
            HotkeyEngine.SnippetSpaceArmExpired(true, 1000, 1000 + HotkeyEngine.SnippetSpaceArmTtlMs + 500));
        Check("看门狗：时钟回拨（now < armedAt）也按到期处理 —— 宁可漏一次展开",
            HotkeyEngine.SnippetSpaceArmExpired(true, 5000, 100));
    }

    // ---------------- 自愈补删：**单次回读不能当证据** ----------------

    /// <summary>
    /// `RemoveSnippetLeftover` 的"稳定双读"（主理人第 3 轮要求）。
    ///
    /// 为什么这条比 arming 那条更危险：arming 猜错最多多/少一个空格，
    /// 而自愈补删的预算是一**整条触发词长度**，判据读错一次就是**删掉一段用户正文**。
    ///
    /// 现场链路（改造前真实存在）：
    ///   `；ipdv` + 空格 → 主删 5 下发出 → 目标程序还没消化（Electron / 远端 / UI 忙）
    ///   → 70ms 后回读**仍是 `；ipdv`** → `keep=5` → 再删 5 个 → 用户正文被吃掉一截。
    ///
    /// 现在的判据：首等 120ms + 连续读两次（间隔 40ms），**两次一致才允许动手**；
    /// 后缀取两次里较短的那次；前缀部（符号残留）一次只删 1 个。
    ///
    /// ⚠ 这里全部走 <see cref="HotkeyEngine.ReadTailForTest"/> / <c>SleepForTest</c> /
    /// `InputSender.TapAllForTest` 三个缝，**不依赖 DryRun 的成功返回值** ——
    /// 干跑下 `SendCount` 直接返回"全发成功"，靠它断言等于什么都没测。
    /// </summary>
    private static void TestSnippetLeftoverHeal()
    {
        var hit = new Snippet { Trigger = ";ipdv", Text = "身份证" };

        /* 造一台引擎：镜子读到的内容按 script 依次出队（null = 当作读不到），
         * Sleep 记账但不真睡，Backspace 走 TapAllForTest 记账。 */
        static HotkeyEngine Make(List<string?> script, List<int> sleeps, List<int> taps)
        {
            var e = new HotkeyEngine(new ActionQueue(), () => DefaultSettings.Create(), (_, _) => true);
            int index = 0;

            e.ReadTailForTest = () =>
            {
                lock (script)
                {
                    if (index >= script.Count) return "";        // 脚本用尽 → 稳定的空画面
                    return script[index++];
                }
            };
            e.SleepForTest = ms => { lock (sleeps) sleeps.Add(ms); };

            InputSender.TapAllForTest = (vk, times) =>
            {
                lock (taps) taps.Add(times);
                return times;
            };
            return e;
        }

        var engines = new List<HotkeyEngine>();
        try
        {
            /* ① 陈旧读 → 新鲜读：两次不一致 → **一个字都不许删**。
             *    第 0 轮读到 `;ipdv`（旧画面）与 `;`（新画面）→ 不一致 → 跳过；
             *    第 1 轮读到空 → 没有残留 → 收工。 */
            {
                var sleeps = new List<int>();
                var taps = new List<int>();
                var e = Make(new List<string?> { ";ipdv", ";" }, sleeps, taps);
                engines.Add(e);

                int before = e.SnippetDeletesForTest;
                e.RemoveSnippetLeftoverForTest(hit);
                CheckEqual("自愈补删：陈旧读 + 新鲜读不一致 → 不删（这一格就是'多删一整段'的入口）",
                    e.SnippetDeletesForTest - before, 0);
                CheckEqual("自愈补删：这一格连一次 Backspace 都不许发", taps.Count, 0);
            }

            /* ② 两次读一致（画面稳定下来之后确实还残留）→ 该删还得删，
             *    否则就退回到"屏幕上留着 ;ipdv"。 */
            {
                var sleeps = new List<int>();
                var taps = new List<int>();
                var e = Make(new List<string?> { ";ipdv", ";ipdv" }, sleeps, taps);
                engines.Add(e);

                int before = e.SnippetDeletesForTest;
                e.RemoveSnippetLeftoverForTest(hit);
                CheckEqual("自愈补删：稳定双读确认整条残留 → 补删 5 字（自愈没有被削弱）",
                    e.SnippetDeletesForTest - before, 5);
                CheckEqual("自愈补删：后缀一次删完（只发一次 TapAll）", taps.Count, 1);
                CheckEqual("自愈补删：首轮等的是 120ms（不是 70ms —— 读早了就是读旧文本）",
                    sleeps.Count > 0 ? sleeps[0] : -1, HotkeyEngine.LeftoverFirstWaitMs);
                CheckEqual("自愈补删：两次读之间隔 40ms",
                    sleeps.Count > 1 ? sleeps[1] : -1, HotkeyEngine.LeftoverStableGapMs);
            }

            /* ③ 两次读到**不同长度**的残留（5 与 3）→ 不一致 → 不删。
             *    这条钉住"防止一次读到 5、另一次读到 2 时按 5 删"。 */
            {
                var sleeps = new List<int>();
                var taps = new List<int>();
                var e = Make(new List<string?> { ";ipdv", ";ip" }, sleeps, taps);
                engines.Add(e);

                int before = e.SnippetDeletesForTest;
                e.RemoveSnippetLeftoverForTest(hit);
                CheckEqual("自愈补删：两次读长度不同（5 vs 3）→ 不删", e.SnippetDeletesForTest - before, 0);
                CheckEqual("自愈补删：长度不一致时一次 Backspace 都不发", taps.Count, 0);
            }

            /* ④ 前缀部（符号残留）：**每轮只删 1 个**，4 轮上限 4 个。
             *
             * 为什么用 `x;i` 而不是 `;`：`;` 那条本来 head 就是 1，测不出差别。
             * `x;i` 让 head=2（后缀那条因为 minKeep=3 不会接管），改造前会一次删 2 个 ——
             * 而它的判据（"尾巴以触发词开头那段结尾"）是最弱的一条，错一次就吃正文。 */
            {
                var sleeps = new List<int>();
                var taps = new List<int>();
                var e = Make(Enumerable.Repeat<string?>("x;i", 16).ToList(), sleeps, taps);
                engines.Add(e);

                int before = e.SnippetDeletesForTest;
                e.RemoveSnippetLeftoverForTest(hit);
                int deleted = e.SnippetDeletesForTest - before;

                CheckEqual("自愈补删：前缀部 4 轮 × 1 个 = 最多删 4 个（不再一次删 2 个）", deleted, 4);
                Check("自愈补删：前缀部每次 TapAll 都只删 1 个",
                    taps.Count > 0 && taps.All(t => t == 1), string.Join(",", taps));
                CheckEqual("自愈补删：轮数上限就是 4", HotkeyEngine.MaxLeftoverRounds, 4);
            }

            /* ⑤ 读不到（自绘控件 / 权限更高的窗口）→ 立刻停，不猜、不重试。 */
            {
                var sleeps = new List<int>();
                var taps = new List<int>();
                var e = Make(new List<string?> { null, null, null, null }, sleeps, taps);
                engines.Add(e);

                int before = e.SnippetDeletesForTest;
                e.RemoveSnippetLeftoverForTest(hit);
                CheckEqual("自愈补删：回读读不到 → 一个都不删、也不重试",
                    e.SnippetDeletesForTest - before, 0);
                CheckEqual("自愈补删：读不到时只等了首轮那一次", sleeps.Count, 1);
            }

            /* ⑥ 触发词太短（< 2 字）时整段跳过 —— 防止单字符触发词在正文里乱删。 */
            {
                var sleeps = new List<int>();
                var taps = new List<int>();
                var e = Make(Enumerable.Repeat<string?>(";", 8).ToList(), sleeps, taps);
                engines.Add(e);

                int before = e.SnippetDeletesForTest;
                e.RemoveSnippetLeftoverForTest(new Snippet { Trigger = ";", Text = "x" });
                CheckEqual("自愈补删：触发词长度 < 2 直接跳过（不读不删）",
                    e.SnippetDeletesForTest - before, 0);
                CheckEqual("自愈补删：跳过时一次回读都不做", sleeps.Count, 0);
            }

            /* ⑦ ★ 2026-12-04（BUG-11 回归）：**有状态 probe** —— probe 必须随删除变短。
             *
             * ⚠ 为什么不能用恒定 probe：恒定尾巴下 `MaxLeftoverRounds=4` 会一直喂同一个字符串，
             *   正确实现与错误实现的**删除总量收敛到同一个数**（都是 3），断言总量测不出差别。
             *   真正要钉的是「**后缀残留认不认得出**」与「**前缀残留是不是每轮只删 1 个**」。
             *
             * ⚠ 为什么不能用「整条触发词」当后缀残留：`;ipdv` 整串**既是前缀也是后缀**
             *   （落在两条判据的重合区），v1.7.96 的前缀实现照样返回 5 —— 断言恒绿。
             *   必须用**只在后缀、不在前缀**的残留，也就是审计里那条真实复现：
             *   「别名内容末尾写成触发词后缀（`……见pdv`）→ 屏幕永久留着 `pdv`」。
             *
             * ⑦-a 后缀残留（屏幕留着 `pdv`）：
             *      v1.7.96 两条路径都返回 0 → **永久残留**；修好后走 keep 分支一次删完。 */
            {
                const string tail = "用户正文见pdv";        // 3 个字符的**纯**后缀残留
                var sleeps = new List<int>();
                var taps = new List<int>();
                var e = Make(new List<string?>(), sleeps, taps);
                engines.Add(e);

                e.ReadTailForTest = () =>
                {
                    int cut = Math.Min(e.SnippetDeletesForTest, tail.Length);
                    return tail[..^cut];
                };

                int before = e.SnippetDeletesForTest;
                e.RemoveSnippetLeftoverForTest(hit);
                int deleted = e.SnippetDeletesForTest - before;

                CheckEqual("自愈补删：纯后缀残留 3 字必须被删干净（v1.7.96 上是 0 = 永久残留）", deleted, 3);
                CheckEqual("自愈补删：纯后缀残留删完后正文一个字符都不许少", tail[..^deleted], "用户正文见");
                CheckEqual("自愈补删：纯后缀残留走 keep 分支一次删完（只发一次 TapAll）", taps.Count, 1);
            }

            /* ⑦-a' 整条残留（前后缀**重合区**）：两种实现都必须删 5。
             * 这一格不区分实现，钉的是"回归修复没有把最常见的那条现场弄坏"。 */
            {
                const string tail = "用户正文;ipdv";
                var sleeps = new List<int>();
                var taps = new List<int>();
                var e = Make(new List<string?>(), sleeps, taps);
                engines.Add(e);

                e.ReadTailForTest = () =>
                {
                    int cut = Math.Min(e.SnippetDeletesForTest, tail.Length);
                    return tail[..^cut];
                };

                int before = e.SnippetDeletesForTest;
                e.RemoveSnippetLeftoverForTest(hit);
                int deleted = e.SnippetDeletesForTest - before;

                CheckEqual("自愈补删：整条残留 5 字照旧删干净（重合区，两种实现都必须过）", deleted, 5);
                CheckEqual("自愈补删：整条残留删完后正文一个字符都不许少", tail[..^deleted], "用户正文");
                CheckEqual("自愈补删：整条残留走 keep 分支一次删完", taps.Count, 1);
            }

            /* ⑦-b 前缀残留（屏幕留着 `;ip`）：必须**每轮只删 1 个**（peelOne 保护）。
             *      v1.7.96 上前缀判据被接到 keep 分支 → 第 0 轮一次删 3 个（taps = { 3 }）。 */
            {
                const string tail = "用户正文;ip";           // 3 个字符的前缀残留
                var sleeps = new List<int>();
                var taps = new List<int>();
                var perTapDeletes = new List<int>();
                var e = Make(new List<string?>(), sleeps, taps);
                engines.Add(e);

                int before = e.SnippetDeletesForTest;

                e.ReadTailForTest = () =>
                {
                    int cut = Math.Min(e.SnippetDeletesForTest, tail.Length);
                    return tail[..^cut];
                };
                InputSender.TapAllForTest = (vk, times) =>
                {
                    lock (taps) taps.Add(times);
                    lock (perTapDeletes) perTapDeletes.Add(e.SnippetDeletesForTest - before);
                    return times;
                };

                e.RemoveSnippetLeftoverForTest(hit);
                int deleted = e.SnippetDeletesForTest - before;

                CheckEqual("自愈补删：前缀残留总量 3（每轮 1 个 × 3 轮）", deleted, 3);
                CheckEqual("自愈补删：前缀残留删完后正文一个字符都不许少", tail[..^deleted], "用户正文");
                Check("自愈补删：前缀残留每次 TapAll 都只删 1 个（v1.7.96 上是 { 3 }）",
                    taps.Count == 3 && taps.All(t => t == 1), string.Join(",", taps));
                CheckEqual("自愈补删：前缀残留每轮删之前累计量依次是 0 / 1 / 2",
                    string.Join(",", perTapDeletes), "0,1,2");
            }
        }
        finally
        {
            InputSender.TapAllForTest = null;
            foreach (var e in engines) { try { e.Dispose(); } catch { } }
        }
    }

    // ---------------- 优化项：手势预判遍历活集合 ----------------

    /// <summary>
    /// 后台线程改手势列表 + 循环调 <see cref="GestureService.PickStroke"/>，不许抛
    /// "Collection was modified"。
    ///
    /// 现场形状：用户在设置页里加/删/拖一条手势（界面线程），同时按鼠标右键起一笔
    /// （钩子线程 → 预判）。预判里抛异常不会弹窗，这一笔手势直接断掉 ——
    /// 用户看到的是"某个手势偶尔不生效"，而且只在开着设置页的时候复现。
    ///
    /// 修法是 <c>Candidates</c> 遍历前先 <c>ToArray()</c> 取快照。这条用例在修之前
    /// 会稳定抛 <c>InvalidOperationException</c>（List 的版本号检查）。
    /// </summary>
    private static void TestGestureCandidatesSnapshot()
    {
        var settings = DefaultSettings.Create();
        var opts = settings.GestureOptions;

        /* 一笔方形轨迹：点数足够让识别引擎正常工作，不依赖真实的鼠标采样。 */
        var points = new List<GestureMath.Pt>
        {
            new(0, 0), new(25, 0), new(50, 0), new(75, 0), new(100, 0),
            new(100, 25), new(100, 50), new(100, 75), new(100, 100),
        };

        int thrown = 0;
        Exception? firstThrow = null;
        bool stop = false;

        /* 写侧封顶：列表长度在 1..<see cref="GestureListCap"/> 之间摆动。
         *
         * 这条用例压的是"读侧遍历活集合不抛异常"，与列表有多长无关。原先写侧是
         * 不封顶的随机游走（一半加、一半删），只要主线程每一轮变慢，写线程就有更多
         * 时间把列表堆高，堆高又让主线程更慢 —— 正反馈。旧引擎每条候选只比一次方向串，
         * 主线程再慢也追得上；换成形状引擎（<see cref="GestureEngineAdapter"/>）后
         * 每条候选都要做一次 64×64 的 DTW 对齐，一旦列表滚到上万条就再也收不回来。
         * 真实用户的手势是十几到几十条，封顶到这里既不失真，也让这条用例保持在秒级。 */
        const int GestureListCap = 48;

        var writer = new Thread(() =>
        {
            var rnd = new Random(20261203);
            while (!Volatile.Read(ref stop))
            {
                try
                {
                    if (rnd.Next(2) == 0)
                    {
                        if (settings.Gestures.Count >= GestureListCap) continue;
                        settings.Gestures.Add(new MouseGesture
                        {
                            Id = "selftest-" + rnd.Next(1000),
                            Button = GestureButtons.Right,
                            Kind = "stroke",
                            Pattern = "→",
                        });
                    }
                    else if (settings.Gestures.Count > 1)
                    {
                        settings.Gestures.RemoveAt(settings.Gestures.Count - 1);
                    }
                }
                catch { /* 写侧抛异常不算问题，这条用例只盯读侧 */ }
            }
        })
        { IsBackground = true };

        writer.Start();
        try
        {
            for (int i = 0; i < 4000; i++)
            {
                try { GestureService.PickStroke(settings, 0x02, "", points, opts); }
                catch (Exception ex)
                {
                    thrown++;
                    firstThrow ??= ex;
                }
            }
        }
        finally
        {
            Volatile.Write(ref stop, true);
            writer.Join(2000);
        }

        Check("手势预判：边改手势列表边预判不抛「集合已修改」", thrown == 0,
            thrown == 0 ? null : $"{thrown} 次；首个：{firstThrow?.GetType().Name}: {firstThrow?.Message} @ {firstThrow?.StackTrace?.Split('\n').FirstOrDefault()}");
    }
}
