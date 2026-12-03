using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Threading;
using InputPlus.Core;
using InputPlus.Core.Input;
using InputPlus.Core.Settings;

namespace InputPlus;

/// <summary>
/// 任务 B（别名流式尾部匹配）的自检：可回退缓冲 + 跨度匹配 + 引擎级退化行为。
///
/// 这一组盯的是"打错一个字母，这条别名就废了"：
///   · 缓冲遇到退格/认不出的键只会清空 → 改对了也不认；
///   · 展开时删几个字符是"猜"的 → 缓冲与屏幕一旦错位就会删掉正文。
///
/// 用例按施工单 §6.2 / §6.3 / §6.4 逐条落地。
/// </summary>
public static partial class SelfTest
{
    /// <summary>逐字符喂进缓冲。</summary>
    private static void Feed(SnippetBuffer buffer, string text)
    {
        foreach (char c in text) buffer.Apply(TextEventKind.Insert, c);
    }

    // ---------------- §6.2 缓冲区 ----------------

    private static void TestSnippetBuffer()
    {
        // ① 逐字符 Insert
        var b1 = new SnippetBuffer();
        Feed(b1, ";mail");
        CheckEqual("缓冲：逐字符插入后的内容", b1.Snapshot(), ";mail");
        CheckEqual("缓冲：逐字符插入后的长度", b1.Length, 5);
        Check("缓冲：初始可信", b1.Trusted);

        /* ② 打错一个字母 → 退格 → 改对。
         *
         * 施工单原文写的是 `;maiil` + 退格 + `l`，但那一串多出来的字母不在末尾，
         * 退格删不到它（退格只能删最后一个字符）。这里用同样含义、操作可行的序列：
         * 多打一个 i 之后退一格，再补上正确的字母。 */
        var b2 = new SnippetBuffer();
        Feed(b2, ";maii");
        b2.Apply(TextEventKind.DeleteBack);
        b2.Apply(TextEventKind.Insert, 'l');
        CheckEqual("缓冲：打错→退格→改对之后是正确触发词", b2.Snapshot(), ";mail");
        Check("缓冲：改对之后仍然可信", b2.Trusted);

        // ③ 退到空之后再退格：标不可信，内容保持空（不抛、不越界）
        var b3 = new SnippetBuffer();
        Feed(b3, ";");
        b3.Apply(TextEventKind.DeleteBack);
        CheckEqual("缓冲：退到空", b3.Length, 0);
        Check("缓冲：退到空仍然可信", b3.Trusted);
        b3.Apply(TextEventKind.DeleteBack);
        Check("缓冲：再退一格就标记不可信", !b3.Trusted);
        CheckEqual("缓冲：不可信时内容仍为空", b3.Length, 0);

        // ④ 中间的 DeleteForward：删右侧、插入符不动
        var b4 = new SnippetBuffer();
        Feed(b4, "abc");
        b4.Apply(TextEventKind.CaretHome);
        b4.Apply(TextEventKind.CaretRight);
        b4.Apply(TextEventKind.DeleteForward);
        CheckEqual("缓冲：DeleteForward 删掉插入符右边那个字", b4.Snapshot(), "ac");

        // ⑤ 插入符左移两次再插字：插在中间，代际号增加
        var b5 = new SnippetBuffer();
        Feed(b5, "abc");
        int genBefore = b5.Generation;
        b5.Apply(TextEventKind.CaretLeft);
        b5.Apply(TextEventKind.CaretLeft);
        CheckEqual("缓冲：只移动插入符不改代际号", b5.Generation, genBefore);
        b5.Apply(TextEventKind.Insert, 'x');
        CheckEqual("缓冲：插入符在中间时插在中间", b5.Snapshot(), "axbc");
        Check("缓冲：插入内容后代际号增加", b5.Generation > genBefore);

        // ⑥ Terminator：内容与代际号都不变
        var b6 = new SnippetBuffer();
        Feed(b6, ";mail");
        int gen6 = b6.Generation;
        b6.Apply(TextEventKind.Terminator);
        CheckEqual("缓冲：终止符不改内容", b6.Snapshot(), ";mail");
        CheckEqual("缓冲：终止符不改代际号", b6.Generation, gen6);

        // ⑦ 超长只留尾部（窗口 64）
        var b7 = new SnippetBuffer();
        Feed(b7, new string('a', 70));
        CheckEqual("缓冲：70 个字只留 64", b7.Length, 64);
        CheckEqual("缓冲：留下的是尾部", b7.Snapshot(), new string('a', 64));

        // ⑧ 不可信之后继续插：内容继续累加，可信标记保持 false
        var b8 = new SnippetBuffer();
        Feed(b8, ";ma");
        b8.Apply(TextEventKind.Untrusted);
        b8.Apply(TextEventKind.Insert, 'i');
        b8.Apply(TextEventKind.Insert, 'l');
        CheckEqual("缓冲：不可信之后内容继续累加", b8.Snapshot(), ";mail");
        Check("缓冲：不可信标记不会被插入清掉", !b8.Trusted);

        // ⑨ 用控件真实文本覆盖
        var b9 = new SnippetBuffer();
        Feed(b9, "坏掉的内容");
        b9.Apply(TextEventKind.Untrusted);
        b9.ReplaceWith(";mail", trusted: true);
        CheckEqual("缓冲：回读之后内容就是控件文本", b9.Snapshot(), ";mail");
        Check("缓冲：回读之后恢复可信", b9.Trusted);

        // ⑩ 并发：一个线程写、一个线程读快照
        var b10 = new SnippetBuffer();
        const string alphabet = ";mail";
        var stop = false;
        Exception? boom = null;
        /* 起跑闸：读线程**先跑过一圈**，写线程再开始。
         * 没有它时，写线程可能在被调度前就把 4000 次写完，读循环一次都没进 ——
         * `reads > 0` 偶发为 0（2026-12-03 全量自检被抓到过一次假红）。 */
        using var readerRan = new System.Threading.ManualResetEventSlim(false);
        var writer = new Thread(() =>
        {
            try
            {
                readerRan.Wait(2000);
                for (int i = 0; i < 4000; i++)
                {
                    b10.Apply(TextEventKind.Insert, alphabet[i % alphabet.Length]);
                    if (i % 7 == 0) b10.Apply(TextEventKind.DeleteBack);
                    if (i % 11 == 0) b10.Apply(TextEventKind.Terminator);
                }
            }
            catch (Exception ex) { boom = ex; }
            finally { stop = true; }
        }) { IsBackground = true };
        writer.Start();

        int reads = 0;
        while (!stop)
        {
            string snap = b10.Snapshot();
            reads++;
            if (reads == 1) readerRan.Set();
            if (snap.Length > SnippetMatcher.MaxBuffer) { boom = new Exception("快照超过窗口长度"); break; }
            foreach (char c in snap)
                if (alphabet.IndexOf(c) < 0) { boom = new Exception($"快照里出现了没写进去的字符：{c}"); break; }
        }
        writer.Join(2000);

        Check("缓冲：并发读写不抛异常", boom == null, boom?.Message);
        Check("缓冲：并发期间确实读到了内容", reads > 0, reads.ToString());
    }

    // ---------------- §6.3 跨度匹配 ----------------

    private static void TestSnippetSpan()
    {
        // ① 精确命中：删除数等于触发词长度
        var one = new List<Snippet> { new() { Trigger = ";mail", Text = "a@b.com" } };
        var m1 = SnippetMatcher.MatchSpan(one, ";mail", "");
        Check("跨度：;mail 命中", m1 != null);
        CheckEqual("跨度：删除数 == 触发词长度", m1?.ConsumedLength ?? -1, 5);
        Check("跨度：命中的就是那一条", ReferenceEquals(m1?.Snippet, one[0]));

        /* ①b 「触发的符号没被一起删掉」的两个前提，钉在这里：
         *
         *  (a) 触发词**必须**以非字母数字开头（`IsValidTrigger`）。所以符号一定在
         *      触发词里面，ConsumedLength 天然包含它 —— 不需要"额外多删一个符号"；
         *  (b) 那个符号之所以会留下来，是因为回删**从后往前**，前面一两个被输入法/
         *      Chromium 吃掉了。老的自愈只认**后缀**（`mail`/`ail`/`il`），
         *      而残留下来的一定是触发词的**前缀部**（`;`/`;m`/`;ma`），永远对不上。
         *
         * 下面这组就是 b 的判据（2026-12-03 新增的那条补删路径）。
         */
        Check("别名：裸触发词不合法（符号必须在触发词里）",
            !SnippetMatcher.IsValidTrigger("mail"));
        Check("别名：带符号的触发词合法",
            SnippetMatcher.IsValidTrigger(";mail"));

        CheckEqual("残留：尾巴只有符号 → 认出 1 字（;）",
            HotkeyEngine.TrailingTriggerHeadLength(";", ";mail"), 1);
        CheckEqual("残留：前面还有正文 → 仍认出符号",
            HotkeyEngine.TrailingTriggerHeadLength("hello;", ";mail"), 1);
        CheckEqual("残留：符号 + 两个字母 → 认出 3 字（;ma）",
            HotkeyEngine.TrailingTriggerHeadLength("x;ma", ";mail"), 3);
        CheckEqual("残留：整串都在 → 交给后缀那条，这里返回 0",
            HotkeyEngine.TrailingTriggerHeadLength(";mail", ";mail"), 0);
        CheckEqual("残留：没有残留 → 0",
            HotkeyEngine.TrailingTriggerHeadLength("hello", ";mail"), 0);
        CheckEqual("残留：后缀那条仍然按原样认（整串 5 字）",
            HotkeyEngine.TrailingTriggerLength(";mail", ";mail"), 5);

        // ② 最长优先：;m 与 ;mail 并存时命中长的
        var two = new List<Snippet>
        {
            new() { Trigger = ";m", Text = "短" },
            new() { Trigger = ";mail", Text = "长" },
        };
        var m2 = SnippetMatcher.MatchSpan(two, ";mail", "");
        CheckEqual("跨度：最长优先命中 ;mail", m2?.Snippet.Trigger ?? "", ";mail");
        CheckEqual("跨度：最长优先的删除数", m2?.ConsumedLength ?? -1, 5);

        // ③ 词边界：前面紧挨着字母/数字就不算（"my;mail" 是词中间）
        Check("跨度：abc;mail 不命中（词边界）", SnippetMatcher.MatchSpan(one, "abc;mail", "") == null);

        /* ④ 大小写：2026-12-03 起匹配层不敏感（`;IPDV` 能触发 `;ipdv`），
         *    但"同长取精确大小写"这条取舍保证两条并存时各自仍然精确可达。
         *    完整判据见 SelfTest.Alias.cs 的 TestAliasCase。 */
        var cases = new List<Snippet>
        {
            new() { Trigger = ";Mail", Text = "大写" },
            new() { Trigger = ";mail", Text = "小写" },
        };
        CheckEqual("跨度：;Mail 命中自己",
            SnippetMatcher.MatchSpan(cases, ";Mail", "")?.Snippet.Text ?? "", "大写");
        CheckEqual("跨度：;mail 命中自己",
            SnippetMatcher.MatchSpan(cases, ";mail", "")?.Snippet.Text ?? "", "小写");

        // ⑤ 折叠幂等（删除数依赖"折叠不改变长度"）
        foreach (string s in new[] { ";mail", "、mail", "：sig", "中文", "“引用”" })
        {
            string once = SnippetMatcher.Fold(s);
            string twice = SnippetMatcher.Fold(once);
            CheckEqual($"折叠幂等：{s}", twice, once);
            CheckEqual($"折叠不改变长度：{s}", once.Length, s.Length);
        }

        // ⑥ 空缓冲 / null 列表：返回 null，不抛
        Check("跨度：空缓冲返回 null", SnippetMatcher.MatchSpan(one, "", "") == null);
        Check("跨度：null 列表返回 null", SnippetMatcher.MatchSpan(null, ";mail", "") == null);

        // ⑦ 旧 Match 与 MatchSpan 一一对应（R1：匹配语义零变化）
        string[] buffers =
        {
            ";mail", ";m", "abc;mail", " ;mail", "hello ;mail", ";Mail", ";mai", "",
            "你好;mail", "；mail", "（;mail）",
        };
        int mismatches = 0;
        foreach (string buffer in buffers)
        {
            var legacy = SnippetMatcher.Match(cases, buffer, "");
            var span = SnippetMatcher.MatchSpan(cases, buffer, "");
            if (!ReferenceEquals(legacy, span?.Snippet)) mismatches++;
        }
        CheckEqual("跨度：旧 Match 与 MatchSpan 结果逐条一致", mismatches, 0);
    }

    // ---------------- §6.4 引擎级 ----------------

    private static void TestSnippetStreamEngine()
    {
        /* ⓪ 组字路径的回删数（纯函数）：这里错一个数，删掉的就是用户的正文。
         *
         * 现场记录（%TEMP%\clp-snippet-last.txt，2026-11-23）长这样：
         *   17:49:57 展开=;ipdv 删除=1 组字=True    ← 只删了前缀，ipdv 原样留着
         *   18:54:26 展开=;ipdv 删除=5 组字=False   ← 正常
         * 前一种来自老逻辑"组字串现在是空的 = 我们取消成功"。可它还有另一种解释：
         * **输入法已经把字母提交进控件了**（空格那一下最常见）—— 那时屏幕上
         * 确实有 `ipdv`，只删 1 个字就是用户说的「第一次输入失败」。 */
        CheckEqual("组字回删：亲手取消了组字 → 只删前缀",
            HotkeyEngine.DecideComposingDeletes(
                cancelledComposition: true, compositionGone: true, committedChars: 0,
                compositionChars: 4, consumedLength: 5, prefixChars: 1), 1);

        CheckEqual("组字回删：组字串自己消失（输入法已提交）→ 按触发词长度删",
            HotkeyEngine.DecideComposingDeletes(
                cancelledComposition: false, compositionGone: true, committedChars: 0,
                compositionChars: 4, consumedLength: 5, prefixChars: 1), 5);

        CheckEqual("组字回删：量到提交出来的字数 → 前缀 + 提交数",
            HotkeyEngine.DecideComposingDeletes(
                cancelledComposition: false, compositionGone: true, committedChars: 4,
                compositionChars: 4, consumedLength: 5, prefixChars: 1), 5);

        CheckEqual("组字回删：取消不掉、提交也量不到 → 前缀 + 组字串长度",
            HotkeyEngine.DecideComposingDeletes(
                cancelledComposition: false, compositionGone: false, committedChars: 0,
                compositionChars: 2, consumedLength: 5, prefixChars: 1), 3);

        CheckEqual("组字回删：连组字串都读不到 → 按触发词长度删",
            HotkeyEngine.DecideComposingDeletes(
                cancelledComposition: false, compositionGone: false, committedChars: 0,
                compositionChars: 0, consumedLength: 5, prefixChars: 1), 5);

        CheckEqual("组字回删：双符号前缀单独算",
            HotkeyEngine.DecideComposingDeletes(
                cancelledComposition: true, compositionGone: true, committedChars: 0,
                compositionChars: 2, consumedLength: 5, prefixChars: 2), 2);

        /* ★ 2026-12-03（QA 回归发现）：`committedChars` 来自**整段控件文本**的长度差，
         * 前台自己改了文本（回显 / 状态栏 / 自动补全）就能是十几 ——
         * `DecideComposingDeletes` 是"按事实算"，**本身不设上界**（语义不变，QA 的探针口径）；
         * 上界由调用方的 `CapComposingDeletes` 兜，两层分开写才看得清谁在兜谁。
         *
         * ★ 2026-12-03（第二次返工）：上界从 `consumed + 1` 收紧到 **`consumed`**。
         * 那个 +1 原本是留给"漏到前台的触发空格"的，而那颗空格现在是**预装吞掉**的
         * （见 HotkeyEngine.SpaceArm.cs），没有任何东西可以为多删一个字符辩护。
         * `committed` 里若混进了"催提交"那颗空格的字符，宁可少删一个、留一个空格。 */
        CheckEqual("组字回删：纯函数本身照实算（committed=12 → 13）",
            HotkeyEngine.DecideComposingDeletes(
                cancelledComposition: false, compositionGone: true, committedChars: 12,
                compositionChars: 4, consumedLength: 5, prefixChars: 1), 13);
        CheckEqual("组字回删：调用方上界把 13 截到 consumed = 5（不再有 +1）",
            HotkeyEngine.CapComposingDeletes(13, 5), 5);
        CheckEqual("组字回删：正常提交数不受上界影响（5）",
            HotkeyEngine.CapComposingDeletes(5, 5), 5);
        CheckEqual("组字回删：取消组字只删前缀（1）不会被上界夹坏",
            HotkeyEngine.CapComposingDeletes(1, 5), 1);
        CheckEqual("组字回删：上界就是触发词长度 + MaxDeletesOverConsumed",
            HotkeyEngine.CapComposingDeletes(int.MaxValue, 5), 5 + HotkeyEngine.MaxDeletesOverConsumed);

        /* ① 没有别名时：一个按键都不该去读控件文本（R4 的"零开销"）。
         *    用引擎自己的计数器观察 —— 空配置下连探针都不该走。 */
        {
            var s = DefaultSettings.Create();
            foreach (var t in s.Triggers) t.Enabled = false;
            s.Global.Snippets.Clear();

            var q = new ActionQueue();
            var e = new HotkeyEngine(q, () => s, (_, _) => true);

            foreach (int vk in new[] { 0xBA, 'M', 'A', 'I', 'L', 0x20, 0x0D, 0x08 })
            {
                e.SimulateKey(vk, true);
                e.SimulateKey(vk, false);
            }
            DoEvents(60);

            CheckEqual("引擎：空配置不读控件文本", e.TextMirrorReadsForTest, 0);
            CheckEqual("引擎：空配置不展开", e.SnippetMatchesForTest, 0);
            e.Dispose();
            q.Dispose();
        }

        /* ② 展开排队期间缓冲变了 → 这次展开作废。
         *
         * 用 QueueForTest 把投递接管下来，"已排队、未执行"这段窗口才能被可靠地构造出来
         * （真实队列是另一个线程，赌它晚几十微秒才跑等于让用例随机失败）。 */
        {
            var s = DefaultSettings.Create();
            foreach (var t in s.Triggers) t.Enabled = false;
            s.Global.Snippets.Clear();
            s.Hotstring.Prefix = ";";
            s.Hotstring.ExpandOnSpace = false;
            s.Hotstring.RestoreImeAfterExpand = false;
            s.Global.Snippets.Add(new Snippet { Trigger = ";mail", Text = "a@b.com" });

            var q = new ActionQueue();
            var e = new HotkeyEngine(q, () => s, (_, _) => true);
            e.EditableForTest = () => true;

            var captured = new List<Action>();
            e.QueueForTest = a => { lock (captured) captured.Add(a); return true; };

            foreach (int vk in new[] { 0xBA, 'M', 'A', 'I', 'L' })
            {
                e.SimulateKey(vk, true);
                e.SimulateKey(vk, false);
            }

            CheckEqual("引擎：逐键模式下命中就当场上交展开动作", captured.Count, 1);

            /* 用户在这几毫秒里又打了一个字：屏幕上已经不是触发词了。 */
            e.SnippetBufferForTest.Apply(TextEventKind.Insert, 'x');
            if (captured.Count > 0) captured[0]();

            CheckEqual("引擎：缓冲变了就放弃展开（不计数）", e.SnippetMatchesForTest, 0);
            CheckEqual("引擎：缓冲变了就不删字符", e.SnippetDeletesForTest, 0);

            e.Dispose();
            q.Dispose();
        }

        /* ③ 焦点不可编辑 → 放弃展开、一个字符都不删。
         *    这里走真实队列（不再接管），验证"判断发生在队列里"这条路径。 */
        {
            var s = DefaultSettings.Create();
            foreach (var t in s.Triggers) t.Enabled = false;
            s.Global.Snippets.Clear();
            s.Hotstring.Prefix = ";";
            s.Hotstring.ExpandOnSpace = false;
            s.Hotstring.RestoreImeAfterExpand = false;
            s.Global.Snippets.Add(new Snippet { Trigger = ";mail", Text = "a@b.com" });

            var q = new ActionQueue();
            var e = new HotkeyEngine(q, () => s, (_, _) => true);
            e.EditableForTest = () => false;      // 焦点在按钮/只读框上

            foreach (int vk in new[] { 0xBA, 'M', 'A', 'I', 'L' })
            {
                e.SimulateKey(vk, true);
                e.SimulateKey(vk, false);
            }

            WaitUntil(() => e.SnippetMatchesForTest >= 1);
            Check("引擎：不可编辑目标也会走到展开这一步", e.SnippetMatchesForTest >= 1,
                e.SnippetMatchesForTest.ToString());
            CheckEqual("引擎：不可编辑目标一个字符都不删", e.SnippetDeletesForTest, 0);

            e.Dispose();
            q.Dispose();
        }

        /* ④ 退格之后仍然能命中（本次改造的目的本身）。
         *    逐键模式：`;maii` → 退格 → `l`，应当当场展开。 */
        {
            var s = DefaultSettings.Create();
            foreach (var t in s.Triggers) t.Enabled = false;
            s.Global.Snippets.Clear();
            s.Hotstring.Prefix = ";";
            s.Hotstring.ExpandOnSpace = false;
            s.Hotstring.RestoreImeAfterExpand = false;
            s.Global.Snippets.Add(new Snippet { Trigger = ";mail", Text = "a@b.com" });

            var q = new ActionQueue();
            var e = new HotkeyEngine(q, () => s, (_, _) => true);
            e.EditableForTest = () => false;      // 只验证"命中"，不真的敲键盘

            foreach (int vk in new[] { 0xBA, 'M', 'A', 'I', 'I' })
            {
                e.SimulateKey(vk, true);
                e.SimulateKey(vk, false);
            }
            DoEvents(60);
            CheckEqual("引擎：打错（;maii）不展开", e.SnippetMatchesForTest, 0);

            e.SimulateKey(0x08, true);            // 退格
            e.SimulateKey(0x08, false);
            e.SimulateKey(0x4C, true);            // 字母 L
            e.SimulateKey(0x4C, false);

            WaitUntil(() => e.SnippetMatchesForTest >= 1);
            Check("引擎：退格改对之后能命中", e.SnippetMatchesForTest >= 1,
                e.SnippetMatchesForTest.ToString());

            e.Dispose();
            q.Dispose();
        }

        /* ⑤ 空格触发模式：删除数必须是触发词长度（R3），不是缓冲长度。 */
        {
            var s = DefaultSettings.Create();
            foreach (var t in s.Triggers) t.Enabled = false;
            s.Global.Snippets.Clear();
            s.Hotstring.Prefix = ";";
            s.Hotstring.ExpandOnSpace = true;
            s.Hotstring.RestoreImeAfterExpand = false;
            s.Global.Snippets.Add(new Snippet { Trigger = ";mail", Text = "a@b.com" });

            var q = new ActionQueue();
            var e = new HotkeyEngine(q, () => s, (_, _) => true);

            var captured = new List<Action>();
            e.QueueForTest = a => { lock (captured) captured.Add(a); return true; };
            e.EditableForTest = () => true;

            foreach (int vk in new[] { 0xBA, 'M', 'A', 'I', 'L' })
            {
                e.SimulateKey(vk, true);
                e.SimulateKey(vk, false);
            }
            e.SimulateKey(0x20, true);
            e.SimulateKey(0x20, false);

            CheckEqual("引擎：空格命中后交了 1 个展开动作", captured.Count, 1);
            if (captured.Count > 0) captured[0]();
            Check("引擎：空格命中后删了字符", e.SnippetDeletesForTest == 5,
                e.SnippetDeletesForTest.ToString());

            e.Dispose();
            q.Dispose();
        }

        /* ⑥ 用户报的「一个别名第一次输入失败、第二次才成功」（2026-11-23）。
         *
         * 这里钉**状态机**这一侧：同一串按键连打两遍，两遍都必须当场命中，
         * 第一遍不许留下任何"下一次才生效"的东西（残留缓冲、回读锁、
         * 挂起中的展开都会造成这种表现）。
         *
         * 另一半原因在输入法那边：软件曾偷偷把前台窗口的输入语言切到英文，
         * 而切换是**异步**的 —— 第一遍打字时它落在中途，触发词的字母一半进了
         * 组字串、一半进了控件，展开时怎么删都错；第二遍布局已经是英文，
         * 看起来就"正常了"。那条路已整条删掉（由 TestImeGuard 的反射用例钉住）。 */
        {
            var s = DefaultSettings.Create();
            foreach (var t in s.Triggers) t.Enabled = false;
            s.Global.Snippets.Clear();
            s.Hotstring.Prefix = ";";
            s.Hotstring.ExpandOnSpace = true;
            s.Hotstring.RestoreImeAfterExpand = false;
            s.Global.Snippets.Add(new Snippet { Trigger = ";mail", Text = "a@b.com" });

            var q = new ActionQueue();
            var e = new HotkeyEngine(q, () => s, (_, _) => true);
            e.EditableForTest = () => true;

            var captured = new List<Action>();
            e.QueueForTest = a => { lock (captured) captured.Add(a); return true; };

            /* 打一遍 `;mail` + 空格，把排队的展开真跑一次（干跑：不往系统里打字），
             * 返回 (本次命中数, 本次回删数)。 */
            (int Hits, int Deletes) TypeOnce()
            {
                int hitsBefore = e.SnippetMatchesForTest;
                int deletesBefore = e.SnippetDeletesForTest;

                int postedBefore;
                lock (captured) postedBefore = captured.Count;

                foreach (int vk in new[] { 0xBA, 'M', 'A', 'I', 'L' })
                {
                    e.SimulateKey(vk, true);
                    e.SimulateKey(vk, false);
                }
                e.SimulateKey(0x20, true);              // 空格 = 触发
                e.SimulateKey(0x20, false);

                Action? work = null;
                lock (captured) { if (captured.Count > postedBefore) work = captured[postedBefore]; }
                work?.Invoke();

                return (e.SnippetMatchesForTest - hitsBefore, e.SnippetDeletesForTest - deletesBefore);
            }

            var first = TypeOnce();
            CheckEqual("引擎：别名第一次输入就命中（不是第二次才成功）", first.Hits, 1);
            CheckEqual("引擎：第一次命中按触发词长度回删", first.Deletes, 5);

            var second = TypeOnce();
            CheckEqual("引擎：同一别名紧接着第二次输入也命中", second.Hits, 1);
            CheckEqual("引擎：第二次命中同样按触发词长度回删", second.Deletes, 5);

            e.Dispose();
            q.Dispose();
        }

        /* ⑦ 缓冲刚被标成"不可信"（换了焦点 / 上一步有键被引擎吞掉）时，
         * 第一次输入也要命中。这一路会强制回读控件文本，而回读可能把一份
         * 正确的缓冲冲成别的样子 —— 兜底是"回读之前的物理缓冲"（见 ObserveSnippet ④⑤）。 */
        {
            var s = DefaultSettings.Create();
            foreach (var t in s.Triggers) t.Enabled = false;
            s.Global.Snippets.Clear();
            s.Hotstring.Prefix = ";";
            s.Hotstring.ExpandOnSpace = true;
            s.Hotstring.RestoreImeAfterExpand = false;
            s.Global.Snippets.Add(new Snippet { Trigger = ";mail", Text = "a@b.com" });

            var q = new ActionQueue();
            var e = new HotkeyEngine(q, () => s, (_, _) => true);
            e.EditableForTest = () => true;

            /* 展开动作走真实队列时是**异步**执行的（SnippetMatchesForTest 在队列里才加）。
             * 把它抓下来当场干跑，才能断言"这一次就命中"，而不是断言"过一会儿命中"。 */
            var captured = new List<Action>();
            e.QueueForTest = a => { lock (captured) captured.Add(a); return true; };

            e.SnippetBufferForTest.MarkUntrusted();     // "屏幕状态未知"

            int hitsBefore = e.SnippetMatchesForTest;
            foreach (int vk in new[] { 0xBA, 'M', 'A', 'I', 'L' })
            {
                e.SimulateKey(vk, true);
                e.SimulateKey(vk, false);
            }
            e.SimulateKey(0x20, true);
            lock (captured) { foreach (var work in captured) work(); }
            CheckEqual("引擎：缓冲不可信时第一次输入也命中",
                e.SnippetMatchesForTest - hitsBefore, 1);
            e.SimulateKey(0x20, false);

            e.Dispose();
            q.Dispose();
        }

        /* ⑧ 换输入框：上一个框的尾巴不能拼到这一框的触发词前面。
         *
         * 现场：用户点了另一个输入框，直接打 `;mail` —— 缓冲尾部还是上一个框最后打的
         * 几个字母，匹配器看到"字母 + ;mail"，按词边界判据（"my;mail" 不算词首）
         * 拒绝匹配，于是第一次不展开；用户接着按的空格把缓冲清空了，第二遍才成功。
         * 正确做法是**换控件就清缓冲**（见 HotkeyEngine.NoteSnippetFocus）。 */
        {
            var s = DefaultSettings.Create();
            foreach (var t in s.Triggers) t.Enabled = false;
            s.Global.Snippets.Clear();
            s.Hotstring.Prefix = ";";
            s.Hotstring.ExpandOnSpace = true;
            s.Hotstring.RestoreImeAfterExpand = false;
            s.Global.Snippets.Add(new Snippet { Trigger = ";mail", Text = "a@b.com" });

            var q = new ActionQueue();
            var e = new HotkeyEngine(q, () => s, (_, _) => true);
            e.EditableForTest = () => true;

            var captured = new List<Action>();
            e.QueueForTest = a => { lock (captured) captured.Add(a); return true; };

            /* 先在"旧输入框"里打三个字母 —— 它们只属于那个框。 */
            foreach (int vk in new[] { 'A', 'B', 'C' })
            {
                e.SimulateKey(vk, true);
                e.SimulateKey(vk, false);
            }

            /* 用户点到另一个输入框：把记录的焦点改成一个不存在的句柄，
             * 下一次按键就会被判定成"换控件了"。 */
            e.SnippetFocusForTest = new IntPtr(1);

            int hitsBefore = e.SnippetMatchesForTest;
            int deletesBefore = e.SnippetDeletesForTest;
            foreach (int vk in new[] { 0xBA, 'M', 'A', 'I', 'L' })
            {
                e.SimulateKey(vk, true);
                e.SimulateKey(vk, false);
            }
            e.SimulateKey(0x20, true);
            lock (captured) { foreach (var work in captured) work(); }

            CheckEqual("引擎：换输入框后第一次打别名就命中",
                e.SnippetMatchesForTest - hitsBefore, 1);
            CheckEqual("引擎：换输入框后只删触发词（上一个框的字没被删）",
                e.SnippetDeletesForTest - deletesBefore, 5);
            e.SimulateKey(0x20, false);

            e.Dispose();
            q.Dispose();
        }

        /* ⑨ 「换输入框」的判定表（纯函数）：什么时候该清缓冲、什么时候不能清。
         *
         * 用户报的是「别名替换当前有时候会触发不了」。这一组钉住它最隐蔽的一条路：
         * hwndFocus 同一个输入框会被报成三个不同的句柄 ——
         *   · Chromium / Electron 报的是顶层窗口，记事本报的是子控件；
         *   · 输入法组字期间会短暂指到输入法的 UI 窗口；
         *   · GetGUIThreadInfo 偶发失败时下面退回顶层窗口。
         * 以前"句柄不一样就 Reset()"，于是打到一半缓冲被清、触发词少半截，
         * 空格到达时匹配不上。 */
        {
            var edit = new IntPtr(0x1001);
            var edit2 = new IntPtr(0x1002);
            var form = new IntPtr(0x1000);
            var otherForm = new IntPtr(0x2000);

            Check("焦点：启动后第一笔没有「上一个控件」，不清缓冲",
                !HotkeyEngine.ShouldResetSnippetFocus(IntPtr.Zero, IntPtr.Zero, edit, form));
            Check("焦点：同一个控件不清缓冲",
                !HotkeyEngine.ShouldResetSnippetFocus(edit, form, edit, form));
            Check("焦点：观测退回自己的顶层窗口不清（Chromium 一直如此、查询失败时偶发如此）",
                !HotkeyEngine.ShouldResetSnippetFocus(edit, form, form, form));
            Check("焦点：上一次只拿到顶层窗口、这次拿到子控件也不清",
                !HotkeyEngine.ShouldResetSnippetFocus(form, form, edit, form));
            Check("焦点：同一窗口下换成另一个子控件要清（真的换了输入框）",
                HotkeyEngine.ShouldResetSnippetFocus(edit, form, edit2, form));
            Check("焦点：换成别的窗口要清",
                HotkeyEngine.ShouldResetSnippetFocus(edit, form, otherForm, otherForm));
            Check("焦点：看不出来（Zero）不清、也不猜",
                !HotkeyEngine.ShouldResetSnippetFocus(edit, form, IntPtr.Zero, IntPtr.Zero));

            Check("焦点：输入法组字窗口不算正文控件",
                HotkeyEngine.IsImeWindowClass("IME")
                && HotkeyEngine.IsImeWindowClass("MSCTFIME UI")
                && HotkeyEngine.IsImeWindowClass("Default IME"));
            Check("焦点：普通控件不认成输入法窗口",
                !HotkeyEngine.IsImeWindowClass("Edit")
                && !HotkeyEngine.IsImeWindowClass("Chrome_RenderWidgetHostHWND")
                && !HotkeyEngine.IsImeWindowClass("")
                && !HotkeyEngine.IsImeWindowClass(null));
        }

        /* ⑩ 打到一半、焦点探针退回顶层窗口 → 触发词不能丢。
         *
         * 这是「同一条别名有时候打得出来、有时候打不出来」的时序复现（纯逻辑，不依赖真人）：
         * `;mail` 打到第四个键时，这一次查询只拿到顶层窗口（或焦点被输入法组字窗口抢走一瞬），
         * 旧实现把这次观测当成"换了输入框"，直接 Reset() 掉缓冲 ——
         * 后面那个 `l` 和空格就再也拼不出触发词，屏幕上只剩 `l`，用户看到"没反应"。
         * 修好之后这次观测必须被认成"还是同一段正文"，整串键一次命中。 */
        {
            var s = DefaultSettings.Create();
            foreach (var t in s.Triggers) t.Enabled = false;
            s.Global.Snippets.Clear();
            s.Hotstring.Prefix = ";";
            s.Hotstring.ExpandOnSpace = true;
            /* 只盯焦点这一条线：关掉"用控件文本校验"，测试进程里没有真输入框可读，
             * 开着会让这条用例的结果取决于自检窗口的标题。 */
            s.Hotstring.VerifyWithControlText = false;
            s.Hotstring.RestoreImeAfterExpand = false;
            s.Global.Snippets.Add(new Snippet { Trigger = ";mail", Text = "a@b.com" });

            var q = new ActionQueue();
            var e = new HotkeyEngine(q, () => s, (_, _) => true);
            e.EditableForTest = () => true;

            var captured = new List<Action>();
            e.QueueForTest = a => { lock (captured) captured.Add(a); return true; };

            var edit = new IntPtr(0x1001);
            var form = new IntPtr(0x1000);
            (IntPtr Focus, IntPtr Root) observation = (edit, form);
            e.FocusProbeForTest = () => observation;

            foreach (int vk in new[] { 0xBA, 'M', 'A', 'I' })
            {
                e.SimulateKey(vk, true);
                e.SimulateKey(vk, false);
            }
            CheckEqual("焦点抖动：前四个键之后缓冲里是半截触发词",
                e.SnippetBufferForTest.Snapshot(), ";mai");

            /* 这一次查询只拿到了顶层窗口 —— 还是同一个正文控件。 */
            observation = (form, form);

            e.SimulateKey('L', true);
            e.SimulateKey('L', false);
            CheckEqual("焦点抖动：观测退回顶层窗口之后缓冲没被清",
                e.SnippetBufferForTest.Snapshot(), ";mail");

            int hitsBefore = e.SnippetMatchesForTest;
            int deletesBefore = e.SnippetDeletesForTest;
            e.SimulateKey(0x20, true);
            e.SimulateKey(0x20, false);
            lock (captured) { foreach (var work in captured) work(); }

            CheckEqual("焦点抖动：同一串键这一次照样展开",
                e.SnippetMatchesForTest - hitsBefore, 1);
            CheckEqual("焦点抖动：回删数仍然是触发词长度",
                e.SnippetDeletesForTest - deletesBefore, 5);

            e.Dispose();
            q.Dispose();
        }
    }
}
