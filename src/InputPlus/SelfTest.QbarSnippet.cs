using System;
using System.Collections.Generic;
using InputPlus.Core;
using InputPlus.Core.Input;
using InputPlus.Core.Qbar;
using InputPlus.Core.Settings;

namespace InputPlus;

/// <summary>
/// 「Qbar 弹窗里用别名」这一批（2026-12-03 第三次返工）的自检。
///
/// ## 为什么这次不是"再修一遍引擎"
///
/// 前两次都在修引擎那条链（钩子 → 物理键缓冲 → 回删 → 注入），修到最后发现：
/// 钩子在 Qbar 前台时**根本收不到回调**（`installed=True eventCount=0`，
/// 而同一时刻 Raw Input 把 `;ipdv` 全收到了），兜底又要等 1 秒静默期再"事后补喂" ——
/// 于是那串键晚两三秒才倒进缓冲，展开发生在用户已经接着打别的东西之后。
///
/// 这次的思路换了：Qbar 的输入框是**本进程的 WPF TextBox**，文本就在手上，
/// 就地做一次字符串替换即可。代价是要有两件配套：
///   · <see cref="SnippetScope"/>：告诉引擎"片段展开归我，你别也来一遍"；
///   · <see cref="QbarPhysicalExpand"/>：把匹配规则整条复用 <see cref="SnippetMatcher"/>，
///     不另写一套。
///
/// 这里钉的就是这两件的**边界**，全是纯逻辑 / 引擎级用例：
/// 不装真钩子、不注入真按键、不碰任何窗口。
/// 单独跑：`InputPlus.exe --selftest --only=QbarSnippet`。
/// </summary>
public static partial class SelfTest
{
    /// <summary>
    /// 闸门本身：进出成对、嵌套计数、多还一次不会压负、Reset 兜底。
    ///
    /// 这几条看着琐碎，但每一条错了用户都会看到同一个画面：
    /// **闸门卡在打开状态** —— 关掉 Qbar 之后别处再也不展开别名，
    /// 而用户没有任何办法自己恢复（重启软件才行）。
    /// </summary>
    private static void TestQbarSnippetScopeGate()
    {
        SnippetScope.Reset();
        Check("片段闸门：初始是关的", !SnippetScope.ExpandedByPopup && SnippetScope.Depth == 0);

        SnippetScope.Enter();
        Check("片段闸门：Enter 后打开", SnippetScope.ExpandedByPopup && SnippetScope.Depth == 1);

        SnippetScope.Enter();
        CheckEqual("片段闸门：嵌套计数", SnippetScope.Depth, 2);

        SnippetScope.Exit();
        Check("片段闸门：还留一层时仍然打开", SnippetScope.ExpandedByPopup && SnippetScope.Depth == 1);

        SnippetScope.Exit();
        Check("片段闸门：还完就关", !SnippetScope.ExpandedByPopup && SnippetScope.Depth == 0);

        /* 多还一次：Qbar 的 HideQbar / OnClosed 在同一次关闭里都会调 Exit。
         * 这里必须无害，而且**不能**把计数压成负数 —— 负数的后果是
         * 下一次 Enter 之后 Depth 还是 ≤ 0，闸门看起来"开了"其实没开。 */
        SnippetScope.Exit();
        Check("片段闸门：多还一次不会变负", SnippetScope.Depth == 0 && !SnippetScope.ExpandedByPopup);

        SnippetScope.Enter();
        SnippetScope.Enter();
        SnippetScope.Reset();
        Check("片段闸门：Reset 无条件清零（退出/崩溃兜底）",
            SnippetScope.Depth == 0 && !SnippetScope.ExpandedByPopup);

        /* 事件：只在"真的打开/真的关上"那一次抬，嵌套中间那几次不抬（引擎据此重推表）。 */
        int raised = 0;
        bool last = false;
        Action<bool> probe = open => { raised++; last = open; };
        SnippetScope.Changed += probe;
        try
        {
            SnippetScope.Enter();
            SnippetScope.Enter();
            CheckEqual("片段闸门：嵌套 Enter 只通知一次", raised, 1);
            Check("片段闸门：通知说的是「已打开」", last);

            SnippetScope.Exit();
            CheckEqual("片段闸门：还留一层时不通知", raised, 1);

            SnippetScope.Exit();
            CheckEqual("片段闸门：真正关上才通知", raised, 2);
            Check("片段闸门：通知说的是「已关上」", !last);

            Check("片段闸门：回执在，且已关上", SnippetScope.ExpandedByPopup == false);
        }
        finally
        {
            SnippetScope.Changed -= probe;
            SnippetScope.Reset();
        }
    }

    /// <summary>
    /// 造一条键流痕迹：按顺序敲 <paramref name="typed"/> 的每个字符，
    /// 第 i 颗键按下时屏幕上已有 <paramref name="lens"/>[i] 个字符（省略 = 0,1,2,… = 英文逐字）。
    ///
    /// 键字符**折叠后**入痕（与 `QbarWindow.FeedPhysicalKey` 一致）：一个键一个字符，
    /// 匹配器给的 `ConsumedLength` 才同时是"用掉几颗键"。
    /// `composing` 一次性给全部键：真实场景里"第一颗键在组字"就是整段作废，
    /// 中间几颗键的组字状态只影响诊断、不影响判定。
    /// </summary>
    private static QbarKeyTrace Trace(string typed, IReadOnlyList<int>? lens = null, bool composing = false)
    {
        var t = new QbarKeyTrace();
        for (int i = 0; i < typed.Length; i++)
        {
            int before = lens != null && i < lens.Count ? lens[i] : i;
            t.Push(SnippetMatcher.Fold(typed[i]), before, composing);
        }
        return t;
    }

    /// <summary>立计划（`caret` 省略 = 文本末尾，这是唯一的正常形状）。</summary>
    private static PhysicalPlanAttempt PlanOf(QbarKeyTrace trace, string? text,
        IEnumerable<Snippet>? snippets, HotstringOptions? opt, int? caret = null)
        => QbarPhysicalExpand.Plan(trace, text, caret ?? (text?.Length ?? 0), snippets, opt);

    /// <summary>
    /// 计划为空时给出一个**绝不可能通过**的落盘结论。
    ///
    /// 为什么不能写 `default(PhysicalCommit)`：那个 struct 的 `Outcome` 恰好是 `Ok`（枚举第一项），
    /// 一旦计划是 null，"实际值"就会以 Ok 的身份通过断言 —— 假绿，比不测更糟。
    /// </summary>
    private static readonly PhysicalCommit NoCommit =
        new((PhysicalCommitOutcome)(-1), null, PhysicalCommitReason.None);

    /// <summary>落盘（计划为空 ⇒ <see cref="NoCommit"/>）。</summary>
    private static PhysicalCommit CommitOf(PhysicalPlanAttempt a, string? text, int? caret,
        bool composing = false, bool swallowSpace = true)
        => a.Plan is { } p
            ? QbarPhysicalExpand.Commit(p, text, caret ?? (text?.Length ?? 0), composing, swallowSpace)
            : NoCommit;

    /// <summary>
    /// 按**物理键流**判别名触发：匹配规则一个字都不另写（<see cref="QbarPhysicalExpand.Plan"/>）。
    ///
    /// 这一组是"用户在搜索框里打字突然被替换成别的东西"的最后一道防线：
    /// 匹配规则必须和引擎逐字一致（全角折叠、大小写不敏感、最长优先、前缀表、词边界、
    /// `ExpandOnSpace`、`AllowedIn`），触发条件必须**窄**。
    ///
    /// ★ 2026-12-13：判据从"屏幕上的文本"换成"用户敲下的**键**"。用例一条没删，
    /// 但**输入的形状**全变了：每条用例造一条键流痕迹（<see cref="Trace"/>），
    /// 快照按"英文逐字"给（第 i 颗键按下时屏幕上有 i 个字符）。
    /// 于是"文本尾部带空格才展开"这件事在用例里消失了 —— 现在**空格那颗键本身**就是触发。
    ///
    /// ⚠ 旧 `:108` 那条 `";ipdv "`（尾部带空格的文本）的期望**反转为"不展开"**：
    /// 键流看不见粘贴，而"粘贴也展开"这条路径是 2026-12-13 有意删掉的行为
    /// （见 `docs/opt-qbar-ime-2.md` 5.2 与 CHANGELOG 的「行为变更」）。用例本身**不许删**。
    /// </summary>
    private static void TestQbarSnippetInlineExpand()
    {
        var one = new List<Snippet> { new() { Trigger = ";ipdv", Text = "身份证号码" } };
        var opt = new HotstringOptions { Prefixes = new List<string> { ";" }, ExpandOnSpace = true };

        /* ============================================================
         * ★ 用例 0：**现场序列回放**（整个改动里最重要的一条，放在最前面）
         * ============================================================
         *
         * 这一段不是设计者想出来的：2026-12-12/13 用户在 Win11 28000 + 微软拼音（ChsIME）上，
         * 用独立探针（`D:/tmp/imeprobe`，真实 VK 注入）录下来的原始序列 ——
         * 敲 `；ipdv` 五下键，屏幕上落 `；IP地址`；五颗键全在组字，文本从头到尾只有 `；`。
         *
         * 它是唯一一条"来自真机"的规格，也是将来任何**文本校验**复活的现场证词。
         * 只要有人把"删掉的那一段折叠后必须等于触发词"加回落盘判据，这里会立刻变红，
         * 而测试名会把**为什么红**直接写在报告里。
         * 那不是风格问题：它会把本条 bug 的 case 直接判死（初版就是这么死的）。 */
        var live = new QbarKeyTrace();
        live.Push(';', 0, composingAtKey: false);   /* [PreviewKeyDown] imeKey=Oem1 composing=False */
        live.Push('i', 1, composingAtKey: false);   /* 以下四颗键全在组字，文本一直只有 `；` */
        live.Push('p', 1, composingAtKey: false);
        live.Push('d', 1, composingAtKey: false);
        live.Push('v', 1, composingAtKey: false);

        const string onScreen = "\uFF1BIP\u5730\u5740";   /* `；IP地址`，5 个字符 */
        CheckEqual("现场序列(2026-12-12 微软拼音)：屏幕上是 5 个字符", onScreen.Length, 5);
        Check("现场序列：折叠后**不等于**触发词（所以任何文本相等校验都是错的）",
            SnippetMatcher.Fold(onScreen) != SnippetMatcher.Fold(";ipdv"),
            $"折叠后屏幕=[{SnippetMatcher.Fold(onScreen)}]");

        var livePlan = PlanOf(live, "\uFF1B", one, opt);
        CheckEqual("现场序列：命中 ;ipdv", livePlan.Plan?.Trigger ?? "<null>", ";ipdv");
        CheckEqual("现场序列：屏幕起点 = 0（触发词首键按下时屏幕上没有字）",
            livePlan.Plan?.StartLen ?? -1, 0);
        CheckEqual("现场序列：吃掉 5 颗键", livePlan.Plan?.KeyCount ?? -1, 5);
        CheckEqual("现场序列：当时的前缀是空串", livePlan.Plan?.Prefix ?? "<null>", "");

        var liveCommit = CommitOf(livePlan, onScreen, null, composing: false, swallowSpace: true);
        Check("现场序列：落盘", liveCommit.Outcome == PhysicalCommitOutcome.Ok,
            liveCommit.Reason.ToString());
        CheckEqual("现场序列：跨度 = 5（删掉 `；IP地址` 五个字）", onScreen.Length - 0, 5);
        CheckEqual("现场序列：结果就是片段正文", liveCommit.Target ?? "<null>", "身份证号码");

        /* 同一份计划的**组字中**那一格：文本还在输入法里 ⇒ 只许 Waiting。
         * 与上面那条是同一枚硬币的两面 —— 少了这一条，下一次就会有人把组成门的 `composing` 去掉。 */
        var liveWaiting = CommitOf(livePlan, "\uFF1B", null, composing: true, swallowSpace: true);
        Check("现场序列：组字中 ⇒ Waiting（不打字、也不丢待办）",
            liveWaiting.Outcome == PhysicalCommitOutcome.Waiting, liveWaiting.Reason.ToString());
        CheckEqual("现场序列：组字中不许动文本", liveWaiting.Target ?? "<null>", "<null>");

        /* ① 现场序列的"英文逐字"对照：同一串键、屏幕上落的是半角 —— 结论必须一样。
         *    这一条钉住"判据只看键，不看屏幕上落成什么样"。 */
        var hit = PlanOf(Trace(";ipdv"), ";ipdv", one, opt);
        Check("按键流判据：;ipdv + 空格命中", hit.Plan != null, hit.Reason.ToString());
        CheckEqual("按键流判据：吃掉 5 颗键", hit.Plan?.KeyCount ?? -1, 5);
        CheckEqual("按键流判据：屏幕起点 = 0", hit.Plan?.StartLen ?? -1, 0);
        CheckEqual("按键流判据：替换成正文（分隔空格不留下）",
            CommitOf(hit, ";ipdv", null, swallowSpace: true).Target ?? "", "身份证号码");
        CheckEqual("按键流判据：交出命中那条（要记使用次数）",
            hit.Plan?.Snippet.Text ?? "", "身份证号码");

        /* ①b ★ 粘贴带分隔符的触发词**不再就地展开**（2026-12-13 向引擎对齐，键流看不见粘贴）。
         *
         * 这条用例以前断言"能展开"（文本判据下 `text[^1]` 是空格就展开）。
         * 改造后键流是空的（Ctrl+V 不产键）⇒ `NoKeys` ⇒ 不展开。
         * **保留这条用例而不是删掉**：删掉等于下一次没人知道这是**有意**的行为变更，
         * 而"某天有人发现它不 work 就顺手补回来"正是这类回归的唯一入口。
         * 语义上与记事本一致：那里粘贴 `;ipdv ` 也从来不会展开（引擎只认按键）。 */
        var pasted = PlanOf(new QbarKeyTrace(), ";ipdv ", one, opt);
        Check("粘贴带分隔符的触发词不再就地展开（2026-12-13 向引擎对齐，键流看不见粘贴）",
            pasted.Plan == null && pasted.Reason == PhysicalExpandReason.NoKeys,
            pasted.Reason.ToString());

        /* ② 三种"根本没东西可判"的形状：它们必须是**不同的名字**（真机日志靠它分开）。 */
        CheckEqual("按键流判据：空文本不判", PlanOf(new QbarKeyTrace(), "", one, opt).Reason,
            PhysicalExpandReason.EmptyText);
        CheckEqual("按键流判据：没有键不判", PlanOf(new QbarKeyTrace(), ";ipdv", one, opt).Reason,
            PhysicalExpandReason.NoKeys);
        CheckEqual("按键流判据：没有别名配置不判",
            PlanOf(Trace(";ipdv"), ";ipdv", new List<Snippet>(), opt).Reason,
            PhysicalExpandReason.NoSnippets);
        CheckEqual("按键流判据：配置对象为 null 也当没有别名",
            PlanOf(Trace(";ipdv"), ";ipdv", null, opt).Reason,
            PhysicalExpandReason.NoSnippets);

        /* ③ 全角前缀 + 大写：走的是匹配器那套折叠 + 大小写不敏感（键流折一遍、触发词折一遍）。 */
        var wide = PlanOf(Trace("\uFF1BIPDV"), "\uFF1BIPDV", one, opt);
        Check("按键流判据：全角前缀 ；IPDV 也命中", wide.Plan != null, wide.Reason.ToString());
        CheckEqual("按键流判据：全角前缀的替换结果",
            CommitOf(wide, "\uFF1BIPDV", null, swallowSpace: true).Target ?? "", "身份证号码");

        /* ④ 词边界：`my;ipdv` 是在一个词中间，不是用户想展开的地方。
         *    这一条是"误触不可逆"那条底线的具体体现，别为了"多命中"放宽它。
         *    判据完全来自 SnippetMatcher（键流里触发词左边那颗键是不是字母/数字）。 */
        CheckEqual("按键流判据：词中间不展开（my;ipdv）",
            PlanOf(Trace("my;ipdv"), "my;ipdv", one, opt).Reason, PhysicalExpandReason.NoMatch);
        var wordStart = PlanOf(Trace("my ;ipdv"), "my ;ipdv", one, opt);
        CheckEqual("按键流判据：前面有空格就是词首，起点 = 3", wordStart.Plan?.StartLen ?? -1, 3);
        CheckEqual("按键流判据：词首的替换结果",
            CommitOf(wordStart, "my ;ipdv", null, swallowSpace: true).Target ?? "", "my 身份证号码");

        /* ⑤ 最长优先：同时配了 ;m 和 ;mail 时，打完 ;mail 必须命中更具体的那条。 */
        var duo = new List<Snippet>
        {
            new() { Trigger = ";m", Text = "短" },
            new() { Trigger = ";mail", Text = "长" },
        };
        CheckEqual("按键流判据：最长优先（;mail 命中长的那条）",
            CommitOf(PlanOf(Trace(";mail"), ";mail", duo, opt), ";mail", null).Target ?? "", "长");
        CheckEqual("按键流判据：短的那条照样可用",
            CommitOf(PlanOf(Trace(";m"), ";m", duo, opt), ";m", null).Target ?? "", "短");

        /* ⑥ 前缀过滤与引擎 ② 一致：不在前缀表里的触发词连候选都不算。 */
        var other = new List<Snippet> { new() { Trigger = "/sig", Text = "签名" } };
        CheckEqual("按键流判据：不在前缀表里的触发词不展开",
            PlanOf(Trace("/sig"), "/sig", other, opt).Reason, PhysicalExpandReason.PrefixFilteredOut);
        CheckEqual("按键流判据：前缀表放宽之后就能展开",
            CommitOf(PlanOf(Trace("/sig"), "/sig", other,
                new HotstringOptions { Prefixes = new List<string> { ";", "/" } }), "/sig", null).Target ?? "",
            "签名");

        /* ⑦ ExpandOnSpace 关掉 → 不展开。与引擎同一套语义：那条配置的意思是
         *    "空格不参与别名"，不该在 Qbar 里被偷偷改写。 */
        CheckEqual("按键流判据：ExpandOnSpace=false 时不在空格上展开",
            PlanOf(Trace(";ipdv"), ";ipdv", one,
                new HotstringOptions { Prefixes = new List<string> { ";" }, ExpandOnSpace = false }).Reason,
            PhysicalExpandReason.ExpandOnSpaceOff);

        /* ⑧ SwallowSpace=false：用户要的是"保留那个空格"，那就把它留在正文后面。 */
        CheckEqual("按键流判据：SwallowSpace=false 时保留分隔空格",
            CommitOf(hit, ";ipdv", null, swallowSpace: false).Target ?? "", "身份证号码 ");

        /* ⑨ "只在某程序里展开"的限制**不拦 Qbar**（AllowedIn 传 null = fail open）。
         *    理由见 QbarPhysicalExpand.Plan 的注释：面板自己就是前台，
         *    拿 inputplus.exe 去比用户的 code.exe 只会让面板里一条都用不了；
         *    真正的按程序限定由引擎在目标程序里负责（粘贴不经过片段判定）。 */
        var scoped = new List<Snippet>
        {
            new() { Trigger = ";ipdv", Text = "身份证号码", Apps = "code.exe" },
        };
        Check("按键流判据：Apps 限定的条目在面板里也放行（fail open）",
            PlanOf(Trace(";ipdv"), ";ipdv", scoped, opt).Plan != null);

        /* ⑩ 幂等：展开**成功之后痕迹被清空**，所以再按一次空格判的是空键流 ⇒ 不动。
         *    （判据里"结果与原文相同就不写"那一格仍在 Commit 里，见 TestQbarPhysicalCommit。） */
        var afterExpand = PlanOf(new QbarKeyTrace(), "身份证号码", one, opt);
        Check("按键流判据：展开之后痕迹清空，再按空格不会二次展开",
            afterExpand.Plan == null && afterExpand.Reason == PhysicalExpandReason.NoKeys,
            afterExpand.Reason.ToString());

        /* ⑪ 正文为空 = "把这个触发词删掉"，与引擎那条链一致（那里也是发 0 个字符），
         *    所以**要展开**，结果就是空串 —— 不是"不展开"。 */
        var empty = new List<Snippet> { new() { Trigger = ";none", Text = "" } };
        var emptyPlan = PlanOf(Trace(";none"), ";none", empty, opt);
        Check("按键流判据：正文为空时仍然消费掉触发词", emptyPlan.Plan != null);
        CheckEqual("按键流判据：正文为空的展开结果就是空串",
            CommitOf(emptyPlan, ";none", null).Target ?? "<null>", "");

        /* ⑫ 停用的条目不算候选（引擎那边同样由 MatchSpan 里的 Enabled 判）。 */
        var off = new List<Snippet> { new() { Trigger = ";ipdv", Text = "身份证号码", Enabled = false } };
        CheckEqual("按键流判据：停用的条目不展开",
            PlanOf(Trace(";ipdv"), ";ipdv", off, opt).Reason, PhysicalExpandReason.NoMatch);

        /* ⑬ 分隔符判定：只认折叠后是空格的字符，回车/Tab 一律不算 ——
         *    那两个键在 Qbar 里是"执行选中项"和"补全"，不该顺手改搜索框的文字。 */
        Check("按键流判据：半角空格是分隔符", QbarPhysicalExpand.IsSeparator(' '));
        Check("按键流判据：全角空格是分隔符", QbarPhysicalExpand.IsSeparator('\u3000'));
        Check("按键流判据：回车不是分隔符", !QbarPhysicalExpand.IsSeparator('\r'));
        Check("按键流判据：Tab 不是分隔符", !QbarPhysicalExpand.IsSeparator('\t'));

        /* ⑭ 长文本：键流只留最近 64 颗（与引擎的窗口同一个上限），前面的正文一个字符都不许动。
         *    这一条同时钉住"痕迹从头部截断之后，倒数第 k 颗的快照仍然对得上"。
         *
         *    ⚠ 前面那段刻意用**空格**收尾（`... xxxxxxxxx ;ipdv`）：
         *    如果紧挨着 `;` 的是一个字母，词边界判据会（正确地）拒绝命中。 */
        string longTyped = new string('x', 200) + " ;ipdv";
        string longText = longTyped;
        var longPlan = PlanOf(Trace(longTyped), longText, one, opt);
        CheckEqual("按键流判据：超长文本按尾部匹配（起点 = 200 个 x + 一个空格）",
            longPlan.Plan?.StartLen ?? -1, 201);
        CheckEqual("按键流判据：超长文本的替换结果",
            CommitOf(longPlan, longText, null).Target ?? "", new string('x', 200) + " 身份证号码");
        CheckEqual("按键流判据：超长文本的记账仍是 5 颗键", longPlan.Plan?.KeyCount ?? -1, 5);

        /* ⑮ 反过来把这条规则钉死：紧挨着字母的触发词**不展开**（哪怕键流再长）。 */
        CheckEqual("按键流判据：紧挨着字母（xxxx;ipdv）不展开",
            PlanOf(Trace(new string('x', 200) + ";ipdv"), new string('x', 200) + ";ipdv", one, opt).Reason,
            PhysicalExpandReason.NoMatch);

        /* ⑯ 同一串键，屏幕上落成半角还是被输入法改写成全角汉字 —— 起点与键数必须一模一样。
         *    这是"判据源换成键"之后唯一需要证明的一致性（旧版这里比的是两条**入口**的一致性，
         *    现在只有一条入口，于是改成比"两种屏幕形态"的一致性）。 */
        string halfScreen = ";ipdv";
        string wideScreen = "\uFF1BIP\u5730\u5740";
        var halfPlan = PlanOf(Trace(";ipdv"), halfScreen, one, opt);
        var widePlan = PlanOf(Trace(";ipdv"), wideScreen, one, opt);
        CheckEqual("按键流判据：半角/全角两种屏幕形态给同一个起点",
            halfPlan.Plan?.StartLen ?? -1, widePlan.Plan?.StartLen ?? -2);
        CheckEqual("按键流判据：半角/全角两种屏幕形态给同一个键数",
            halfPlan.Plan?.KeyCount ?? -1, widePlan.Plan?.KeyCount ?? -2);
        CheckEqual("按键流判据：两种形态的落盘结果一致",
            CommitOf(widePlan, wideScreen, null).Target ?? "<null>",
            CommitOf(halfPlan, halfScreen, null).Target ?? "<null>");

        /* ⑰ ★ 起点是**测量值**，不是"当前长度 − 键数"这种换算值。
         *
         *    造法：五颗键（`;ipdv`）全在组字，屏幕上一直是 `；`（快照 0,1,1,1,1），
         *    IME 落定后屏幕上是 `；IP地址X` —— **同一段里比键数多出一个字**
         *    （输入法把候选/联想一并吐出来、或者落定后又被谁抢写了一个字符，真机上都见过）。
         *
         *    换算值 `6 − 5 = 1` 会把替换起点算到 `；` 后面，正文前面就多留一个 `；`；
         *    测量值（触发词首键按下时屏幕上 0 个字）给 0，整段删干净。
         *
         *    ⚠ 这一格是 2026-12-13 的变红实验**补出来的**：实验前全表所有用例的
         *    "测量值"与"换算值"恰好相等（英文逐字输入 1 键 1 字），换回换算值一条都不红 ——
         *    那说明当时的断言集根本钉不住"测出来的"这件事，不是证明换算值是对的。 */
        var extraTrace = Trace(";ipdv", new[] { 0, 1, 1, 1, 1 });
        const string extraScreen = "\uFF1BIP\u5730\u5740X";
        var extraPlan = PlanOf(extraTrace, extraScreen, one, opt);
        CheckEqual("按键流判据：起点是测量值（同一段里多吐一个字也不挪起点）",
            extraPlan.Plan?.StartLen ?? -1, 0);
        CheckEqual("按键流判据：多吐出来的那个字跟着触发词一起被删掉",
            CommitOf(extraPlan, extraScreen, null).Target ?? "<null>", "身份证号码");
    }

    /// <summary>
    /// 引擎级：闸门打开期间**一个片段判定都不做**，关上之后立刻恢复。
    ///
    /// 这一条是"两条路打架"的正面证据。用户能看到的两种坏结果都在这里被挡住：
    ///   · 闸门没生效 → Qbar 里展开两次（第二次把第一次的正文当触发词删）；
    ///   · 闸门关不掉 → 关掉面板之后在记事本里再也不展开（而用户毫无办法）。
    /// </summary>
    private static void TestQbarSnippetEngineYield()
    {
        SnippetScope.Reset();
        try
        {
            var s = DefaultSettings.Create();
            foreach (var t in s.Triggers) t.Enabled = false;
            s.Global.Snippets.Clear();
            s.Hotstring.Prefix = ";";
            s.Hotstring.ExpandOnSpace = true;
            s.Hotstring.RestoreImeAfterExpand = false;
            s.Global.Snippets.Add(new Snippet { Trigger = ";mail", Text = "a@b.com" });

            using var q = new ActionQueue();
            using var e = new HotkeyEngine(q, () => s, (_, _) => true);
            e.EditableForTest = () => true;

            var captured = new List<Action>();
            e.QueueForTest = a => { lock (captured) captured.Add(a); return true; };

            /* ① 闸门打开（= Qbar 弹出）：打完 `;mail` + 空格，引擎必须一声不响。 */
            SnippetScope.Enter();
            foreach (int vk in new[] { 0xBA, 'M', 'A', 'I', 'L', 0x20 })
            {
                e.SimulateKey(vk, true);
                e.SimulateKey(vk, false);
            }
            DoEvents(60);

            CheckEqual("引擎让出片段：接管期间不展开", e.SnippetMatchesForTest, 0);
            CheckEqual("引擎让出片段：接管期间不排展开动作", captured.Count, 0);
            CheckEqual("引擎让出片段：接管期间不删任何字符", e.SnippetDeletesForTest, 0);
            CheckEqual("引擎让出片段：接管期间也不读控件文本（零开销）", e.TextMirrorReadsForTest, 0);
            CheckEqual("引擎让出片段：缓冲被清空（退出面板后不会拿旧尾巴去匹配）",
                e.SnippetBufferForTest.Length, 0);
            Check("引擎让出片段：接管期间不会预装吞空格",
                !e.SnippetSpaceArmedForTest && e.SnippetSpaceExtraVkForTest < 0);

            /* ② 闸门关上（= 面板收起）：同样一串键必须照常展开 —— 引擎那条链没被误伤。 */
            SnippetScope.Exit();
            foreach (int vk in new[] { 0xBA, 'M', 'A', 'I', 'L', 0x20 })
            {
                e.SimulateKey(vk, true);
                e.SimulateKey(vk, false);
            }
            WaitUntil(() => captured.Count >= 1);

            CheckEqual("引擎让出片段：交回之后照常排展开动作", captured.Count, 1);
            lock (captured)
            {
                if (captured.Count > 0) captured[0]();
            }
            Check("引擎让出片段：交回之后真的走到展开这一步", e.SnippetMatchesForTest >= 1,
                e.SnippetMatchesForTest.ToString());
        }
        finally
        {
            /* 无论上面哪一条断言失败（或中途抛异常），闸门都必须归零 ——
             * 留着它开着，后面几千条用例全部会受牵连，而报错会指向不相干的地方。 */
            SnippetScope.Reset();
        }
    }


    /// <summary>
    /// 「闸门跨进程」这一格（2026-12-11，第五次返工的真正根因）。
    ///
    /// ## 前四轮为什么都没修到
    ///
    /// 前四轮（v1.7.88 / v1.7.99 / v1.7.100 / 1.9.0 基线）都在修**主进程**这一侧：
    /// 空格键事件、时间窗、组字提交、就地展开的匹配规则。可用户的形状是
    /// **非管理员**运行 —— 那种情况下钩子在 `--hookhost` 宿主进程里
    /// （见 `AppHost.StartHookHost` 的 `wantRelay = elevated`），
    /// 而 <see cref="SnippetScope"/> 是进程内静态量，Qbar 的 `Enter()` 宿主看不见。
    ///
    /// 1.9.0 真实二进制的沙箱日志（`--qbar --text=` + SendInput 打 `;zzqd`）：
    /// <code>
    /// 13:31:55.820 [片段] 预装吞空格：缓冲区命中 ;zzqd，下一颗空格在原生层吞掉
    /// 13:31:56.229 [片段DBG] 开始展开 ;zzqd：删除=5 内容=10 字 前台=inputplus.exe
    /// 13:31:56.239 [注入#1] backspace↓ ×5
    /// 13:31:56.555 [Qbar文本] 文本=[SANDBOX-OK] 待分隔符=1 … 命中=否
    /// </code>
    /// 宿主把搜索框里的字删了、正文也注入了，Qbar 的就地替换**每次都扑空**；
    /// 再打一轮就变成 `SANDBOX-OKSANDBOX-OK`（正文贴两遍）。
    ///
    /// ## 这里钉什么
    ///
    /// 管道协议那一头的**三个动作**，以及那个不能靠管道的兜底：
    ///   · 字面量/解析往返（拼错 = 命令发出去、宿主不认识）；
    ///   · 宿主收到接管后自己的闸门打开，并**真的撤掉原生表里预装的空格**；
    ///   · 收到交回后闸门关上、引擎照常展开（不能把宿主那边的别名彻底弄哑）；
    ///   · 闸门"漏还"的纯函数判据（一条丢掉的 `SNIPSCOPE 0` 会让别名永久不展开）。
    /// </summary>
    private static void TestQbarSnippetHostScopeBridge()
    {
        /* ① 协议往返。两头拼字面量的地方只有 AppHost.SnippetScopeCommand 和
         *    HookHost.ParseScopeCommand 两处；它们对不上时的症状极其隐蔽：
         *    宿主只会打一行"中继模式：忽略控制命令"，闸门压根没动。 */
        CheckEqual("宿主闸门：接管命令字面量",
            UI.AppHost.SnippetScopeCommand(true), "SNIPSCOPE 1");
        CheckEqual("宿主闸门：交回命令字面量",
            UI.AppHost.SnippetScopeCommand(false), "SNIPSCOPE 0");
        Check("宿主闸门：命令带同一个前缀",
            UI.AppHost.SnippetScopeCommand(true).StartsWith(Core.HookHost.ScopeCommandPrefix, StringComparison.Ordinal)
            && UI.AppHost.SnippetScopeCommand(false).StartsWith(Core.HookHost.ScopeCommandPrefix, StringComparison.Ordinal));
        Check("宿主闸门：宿主认得出接管", Core.HookHost.ParseScopeCommand("SNIPSCOPE 1"));
        Check("宿主闸门：宿主认得出交回", !Core.HookHost.ParseScopeCommand("SNIPSCOPE 0"));
        /* 没有数字（老版本拼法/截断）按"交回"处理 —— 宁可多放行一次，
         * 也不要让闸门永久卡在打开状态（那会让别名在**所有程序**里都不再展开）。 */
        Check("宿主闸门：缺数字按交回处理（宁可多放行）",
            !Core.HookHost.ParseScopeCommand("SNIPSCOPE"));

        SnippetScope.Reset();
        try
        {
            /* ② 闸门本体：宿主进程里收到的也是同一套 Enter/Exit。
             *    engine 传 null 是对的 —— 中继模式/引擎没建好时只动这一位。 */
            Core.HookHost.ApplySnippetScope(taken: true, engine: null);
            Check("宿主闸门：收到接管 → 宿主自己的闸门打开", SnippetScope.ExpandedByPopup);

            Core.HookHost.ApplySnippetScope(taken: false, engine: null);
            Check("宿主闸门：收到交回 → 关上", !SnippetScope.ExpandedByPopup && SnippetScope.Depth == 0);

            Core.HookHost.ApplySnippetScope(taken: false, engine: null);
            Check("宿主闸门：重复交回不会把计数压负（否则下次 Enter 后仍然 ≠ 1）",
                SnippetScope.Depth == 0);

            /* ③ 光设闸门不够：预装进原生吞键表的那颗空格必须**当场**撤掉。
             *    不撤的话那颗空格被 iphook 在原生层吃掉，Qbar 的 TextBox 连
             *    TextChanged 都等不到 —— 就地展开永远等不到分隔符。 */
            var writes = new List<(int Vk, int Mask)>();
            NativeHook.SwallowMaskWriterForTest = (vk, mask) => writes.Add((vk, mask));

            var s = DefaultSettings.Create();
            foreach (var t in s.Triggers) t.Enabled = false;
            s.Global.Snippets.Clear();
            s.Hotstring.Prefix = ";";
            s.Hotstring.ExpandOnSpace = true;
            s.Hotstring.VerifyWithControlText = false;
            s.Global.Snippets.Add(new Snippet { Trigger = ";ipdv", Text = "身份证" });

            using var q = new ActionQueue();
            using var e = new HotkeyEngine(q, () => s, (_, _) => true)
            {
                EditableForTest = () => true,
                NativeModeForTest = true,          // 有一张原生表可写（用户那台机器的形状）
                SwallowEffectiveForTest = false,   // 返回值被丢弃 → 必须预装
            };
            var queued = new List<Action>();
            e.QueueForTest = a => { lock (queued) queued.Add(a); return true; };

            static void TypeTrigger(HotkeyEngine eng)
            {
                foreach (int vk in new[] { 0xBA, 'I', 'P', 'D', 'V' })
                {
                    eng.SimulateKey(vk, true);
                    eng.SimulateKey(vk, false);
                }
            }

            TypeTrigger(e);
            Check("宿主闸门：宿主引擎先 armed 了（前置条件，否则下面几条是假绿）",
                e.SnippetSpaceArmedForTest && e.SnippetSpaceExtraVkForTest == 0x20,
                $"armed={e.SnippetSpaceArmedForTest} extra=0x{e.SnippetSpaceExtraVkForTest:X2}");

            Core.HookHost.ApplySnippetScope(taken: true, engine: e);
            Check("宿主闸门：接管时撤掉预装（那颗空格必须能落进 TextBox）",
                !e.SnippetSpaceArmedForTest && e.SnippetSpaceExtraVkForTest < 0,
                $"armed={e.SnippetSpaceArmedForTest} extra={e.SnippetSpaceExtraVkForTest}");
            Check("宿主闸门：撤装是真的写回了原生表（0x20 → 0），不是只改状态位",
                writes.Any(w => w.Vk == 0x20 && w.Mask == 0),
                string.Join(",", writes.Select(w => $"0x{w.Vk:X2}:0x{w.Mask:X4}")));
            CheckEqual("宿主闸门：接管时清空缓冲（面板收起后不会拿旧尾巴去匹配）",
                e.SnippetBufferForTest.Length, 0);

            /* 接管期间：宿主引擎一个字符都不许碰（这就是"贴两遍"的那一半）。 */
            int matchesBefore = e.SnippetMatchesForTest;
            int deletesBefore = e.SnippetDeletesForTest;
            TypeTrigger(e);
            e.SimulateKey(0x20, true);
            e.SimulateKey(0x20, false);
            DoEvents(60);
            CheckEqual("宿主闸门：接管期间宿主引擎一次都不匹配",
                e.SnippetMatchesForTest, matchesBefore);
            CheckEqual("宿主闸门：接管期间宿主引擎一个字符都不删",
                e.SnippetDeletesForTest, deletesBefore);
            Check("宿主闸门：接管期间也不会重新预装吞空格",
                !e.SnippetSpaceArmedForTest && e.SnippetSpaceExtraVkForTest < 0);

            /* ④ 交回之后必须**照常**能展开 —— 别把宿主的别名弄哑了。
             *    这半格同样重要：闸门卡住的表现是"关掉 Qbar 之后哪儿都不展开别名"。 */
            Core.HookHost.ApplySnippetScope(taken: false, engine: e);
            Check("宿主闸门：交回后闸门关上", !SnippetScope.ExpandedByPopup);

            TypeTrigger(e);
            e.SimulateKey(0x20, true);
            e.SimulateKey(0x20, false);
            WaitUntil(() => { lock (queued) return queued.Count >= 1; });
            lock (queued)
            {
                foreach (var work in queued) work();
                queued.Clear();
            }
            CheckEqual("宿主闸门：交回后宿主引擎照常展开（删 5 个字符）",
                e.SnippetDeletesForTest - deletesBefore, 5);
        }
        finally
        {
            NativeHook.SwallowMaskWriterForTest = null;
            SnippetScope.Reset();
        }

        /* ⑤ 「闸门漏还」的纯函数判据（<see cref="Core.HookHost.OrphanScopeExpired"/>）。
         *
         * 为什么必须有不依赖管道的兜底：`SNIPSCOPE 0` 是**状态**而不是心跳，
         * 丢了就再也不会重发。卡在打开状态的后果是"关掉 Qbar 之后在记事本里
         * 也不展开别名"，而用户没有任何办法自己恢复（只能重启软件）。
         * 判据刻意只看一个与管道无关的事实：Qbar 只有在它是前台窗口时才有意义。 */
        const int grace = Core.HookHost.OrphanScopeGraceMs;
        Check("闸门兜底：闸门没开 → 永远不判",
            !Core.HookHost.OrphanScopeExpired(false, false, 1_000, 1_000 + grace, grace));
        Check("闸门兜底：前台还是本程序 → 不判（面板正开着，这是正常状态）",
            !Core.HookHost.OrphanScopeExpired(true, true, 1_000, 1_000 + grace * 10, grace));
        Check("闸门兜底：还没开始计时（0）→ 不判",
            !Core.HookHost.OrphanScopeExpired(true, false, 0, 9_999_999, grace));
        Check("闸门兜底：差 1ms 到宽限 → 不判（必须晚于 Qbar 的前台切换通知）",
            !Core.HookHost.OrphanScopeExpired(true, false, 1_000, 1_000 + grace - 1, grace));
        Check("闸门兜底：正好到宽限 → 收回",
            Core.HookHost.OrphanScopeExpired(true, false, 1_000, 1_000 + grace, grace));
        Check("闸门兜底：宽限默认 3 秒（够管道往返，又不至于让用户等太久）",
            grace == 3000, grace.ToString());

        /* ⑥ 闸门命令"不许丢"（<see cref="UI.AppHost.TryFlushScopeState"/>）。
         *
         * 上面 ⑤ 是兜底，这一格是**主路的正确性**：`SNIPSCOPE` 走的那条命令队列
         * 在上限 32 条时会直接拒收（CAPTURE / SWALLOW 挤满时就会）。闸门命令是
         * **状态**不是事件，丢一条 `1` 是正文被贴两遍，丢一条 `0` 是"关掉 Qbar 之后
         * 哪儿都不再展开别名"直到重启。所以它必须"只留最新一条 + 推不出去就留着重试"。
         *
         * 这三个断言就是那三条语义，任何一条被改回"丢了就算了"，这里都会红。 */
        int noPending = -1;
        int calls = 0;
        Check("闸门命令：没有待发状态 → 什么都不发",
            UI.AppHost.TryFlushScopeState(ref noPending, _ => { calls++; return true; })
            && calls == 0 && noPending == -1);

        int pendingTake = 1;
        string? sent = null;
        Check("闸门命令：推成功后清槽（不然会每 3 秒重发同一条）",
            UI.AppHost.TryFlushScopeState(ref pendingTake, c => { sent = c; return true; })
            && pendingTake == -1 && sent == "SNIPSCOPE 1",
            $"pending={pendingTake} sent={sent}");

        int pendingBack = 0;
        Check("闸门命令：推失败时槽里的值原样留着（这就是「不许丢」那条）",
            !UI.AppHost.TryFlushScopeState(ref pendingBack, _ => false) && pendingBack == 0,
            $"pending={pendingBack}");
    }

    /// <summary>
    /// 键流痕迹本身（<see cref="QbarKeyTrace"/>）：三条记录同长、快了从头部截断、越界一律 -1。
    ///
    /// 这一组钉的都是"错了就删错位置"的东西：快照与键错位一格、越界返回 0（会被当成"从头替换"）、
    /// 容量截断时两列表只截了一个 —— 每一条的后果都是**删进用户正文**，不可逆。
    /// </summary>
    private static void TestQbarPhysicalTrace()
    {
        var t = new QbarKeyTrace();
        CheckEqual("键流痕迹：一开始是空的", t.Count, 0);
        CheckEqual("键流痕迹：空了也读得出空串", t.Text(), "");
        CheckEqual("键流痕迹：空表取倒数第 1 颗 → -1（不是 0）", t.LengthBeforeFromEnd(1), -1);
        CheckEqual("键流痕迹：空表的组字标记 → false（不抛）", t.ComposingAtFromEnd(1), false);

        int g0 = t.Generation;
        t.Push('a', 0, false);
        CheckEqual("键流痕迹：Push 一颗之后 Count=1", t.Count, 1);
        CheckEqual("键流痕迹：Generation 随 Push +1", t.Generation, g0 + 1);
        CheckEqual("键流痕迹：键串就是那一个字符", t.Text(), "a");
        CheckEqual("键流痕迹：倒数第 1 颗的快照", t.LengthBeforeFromEnd(1), 0);

        t.Push('b', 7, false);
        CheckEqual("键流痕迹：倒数第 1 颗 = 最后一颗的快照", t.LengthBeforeFromEnd(1), 7);
        CheckEqual("键流痕迹：倒数第 2 颗", t.LengthBeforeFromEnd(2), 0);
        CheckEqual("键流痕迹：越界（k > Count）→ -1", t.LengthBeforeFromEnd(3), -1);
        CheckEqual("键流痕迹：k=0 也 → -1（倒数第 0 颗没有意义）", t.LengthBeforeFromEnd(0), -1);
        CheckEqual("键流痕迹：k 为负 → -1", t.LengthBeforeFromEnd(-2), -1);

        /* 组字标记与键一一对应：这是"第一个键就在组字 ⇒ 整体放弃"那条判据的唯一来源。 */
        var c = new QbarKeyTrace();
        c.Push(';', 0, false);
        c.Push('i', 1, true);
        Check("键流痕迹：倒数第 1 颗在组字", c.ComposingAtFromEnd(1));
        Check("键流痕迹：倒数第 2 颗不在组字", !c.ComposingAtFromEnd(2));
        Check("键流痕迹：组字标记越界 → false", !c.ComposingAtFromEnd(9));

        t.PopBack();
        CheckEqual("键流痕迹：PopBack 弹掉最后一颗", t.Count, 1);
        CheckEqual("键流痕迹：PopBack 之后键串跟着短", t.Text(), "a");
        int g1 = t.Generation;
        t.PopBack();
        t.PopBack();
        CheckEqual("键流痕迹：空表上再弹不会变成负数", t.Count, 0);
        Check("键流痕迹：空表上弹也推进 Generation（它是动过的记号，不是长度的记号）",
            t.Generation > g1);

        t.Clear();
        CheckEqual("键流痕迹：Clear 之后空", t.Count, 0);
        CheckEqual("键流痕迹：Clear 之后文本也空", t.Text(), "");

        /* 容量：与引擎的缓冲窗口同一个上限（SnippetMatcher.MaxBuffer）。
         * 满了从**头部**丢：匹配器只看得见尾巴，"倒数第 k 颗"的答案不受影响。 */
        var big = new QbarKeyTrace();
        for (int i = 0; i < SnippetMatcher.MaxBuffer + 11; i++)
        {
            big.Push((char)('a' + i % 26), i, false);
        }
        CheckEqual("键流痕迹：容量就是 MaxBuffer", big.Count, SnippetMatcher.MaxBuffer);
        CheckEqual("键流痕迹：满了留最近那一颗（快照跟着一起留）",
            big.LengthBeforeFromEnd(1), SnippetMatcher.MaxBuffer + 10);
        CheckEqual("键流痕迹：最早的 11 颗被丢掉（快照一起丢，不能只截一个列表）",
            big.LengthBeforeFromEnd(SnippetMatcher.MaxBuffer), 11);
    }

    /// <summary>
    /// `Plan` 的每一个出口都贴着自己的名字（<see cref="PhysicalExpandReason"/>）。
    ///
    /// 为什么这件事值得单独一组：用户报的 bug（面板里全角 `；` + 中文输入法打 `ipdv` 不展开；
    /// 记事本里正常、切英文输入法在面板里也正常）修了三轮。查不下去不是缺聪明，是**缺证据**：
    /// 旧日志只有一行 `命中=否`，把六种完全不同的失败原因压成同一个字。
    ///
    /// ⚠ 这一组**不测匹配规则**（那是 <see cref="TestQbarSnippetInlineExpand"/> 的活），
    /// 它只测"给定输入，出口的名字对不对"。名字一旦串了，下一次真机日志就还是噪声。
    /// </summary>
    private static void TestQbarPhysicalPlan()
    {
        var one = new List<Snippet> { new() { Trigger = ";ipdv", Text = "身份证号码" } };
        var opt = new HotstringOptions { Prefixes = new List<string> { ";" }, ExpandOnSpace = true };

        /* ① 成功那一格：`Ok` ⟺ 计划非 null（这条管整张表）。 */
        var ok = PlanOf(Trace(";ipdv"), ";ipdv", one, opt);
        CheckEqual("计划原因码：命中 → Ok", ok.Reason, PhysicalExpandReason.Ok);
        Check("计划原因码：Ok 时一定有计划", ok.Plan != null);
        CheckEqual("计划原因码：计划里的前缀就是起点之前那一段原文", ok.Plan?.Prefix ?? "<null>", "");

        /* ② 顺序也有意义：光标不在末尾时**不该**先去数候选（那一格最贵、也最没意义）。 */
        CheckEqual("计划原因码：光标不在末尾 → CaretNotAtEnd",
            PlanOf(Trace(";ipdv"), ";ipdv", one, opt, caret: 3).Reason,
            PhysicalExpandReason.CaretNotAtEnd);

        /* ③ 用户把「按空格展开」关掉了。这一格在真机上最容易被误判成"匹配不到"：
         *    日志如果只说 NoMatch，下一个人会去查匹配器（查一天也想不到是设置）。 */
        CheckEqual("计划原因码：ExpandOnSpace=false → ExpandOnSpaceOff",
            PlanOf(Trace(";ipdv"), ";ipdv", one,
                new HotstringOptions { Prefixes = new List<string> { ";" }, ExpandOnSpace = false }).Reason,
            PhysicalExpandReason.ExpandOnSpaceOff);

        /* ④ 前缀过滤之后一条候选都不剩（`/sig` 配的是 `;` 前缀）。 */
        var other = new List<Snippet> { new() { Trigger = "/sig", Text = "签名" } };
        CheckEqual("计划原因码：前缀过滤后一条不剩 → PrefixFilteredOut",
            PlanOf(Trace("/sig"), "/sig", other, opt).Reason,
            PhysicalExpandReason.PrefixFilteredOut);

        /* ⑤ 词边界（键流里触发词左边那颗键是字母）→ NoMatch，与引擎逐字一致。 */
        CheckEqual("计划原因码：触发词左边是字母 → NoMatch",
            PlanOf(Trace("hello;ipdv"), "hello;ipdv", one, opt).Reason,
            PhysicalExpandReason.NoMatch);

        /* ⑥ 屏幕上有"不是这几颗键打出来的"前缀（粘贴 / 程序回填 / 键痕被容量截断）：
         *    键流里只有 `;ipdv`，于是 MatchSpan 结构上看不见"触发词左边有什么"。
         *    这一格给匹配器补它缺的那份输入（屏幕上前一个字符）：`foo` + `；ipdv` 不该展开。
         *
         *    造法要点：快照必须**不是** 0 —— 触发词首键按下时屏幕上已经有 `foo`（3 个字），
         *    这样 `start`（键流里的位置）= 0 而 `startLen`（屏幕上的位置）= 3，
         *    补判那一格才成立。快照给 0 的话屏幕上根本没有起点之前那一段，无从判词边界。 */
        CheckEqual("计划原因码：粘贴的 foo 后面接触发词 → WordBoundaryInText",
            PlanOf(Trace(";ipdv", new[] { 3, 4, 4, 4, 4 }), "foo\uFF1Bipdv", one, opt).Reason,
            PhysicalExpandReason.WordBoundaryInText);

        /* ⑦ 第一个键按下时输入法在组字 → 那一段不属于我们，整体放弃。 */
        CheckEqual("计划原因码：第一颗键就在组字 → ComposingAtFirstKey",
            PlanOf(Trace(";ipdv", composing: true), ";ipdv", one, opt).Reason,
            PhysicalExpandReason.ComposingAtFirstKey);

        /* ⑧ 快照越界（比当前文本还长）→ BadSnapshot。快照只可能偏大不可能偏小，
         *    偏大的方向不会删多，但一样不能猜 —— 整体放弃。 */
        CheckEqual("计划原因码：快照比屏幕还长 → BadSnapshot",
            PlanOf(Trace(";ipdv", new[] { 99, 1, 1, 1, 1 }), "\uFF1B", one, opt).Reason,
            PhysicalExpandReason.BadSnapshot);
    }

    /// <summary>
    /// `Commit` 的每一个出口（<see cref="PhysicalCommitReason"/>）以及"三种结局"的语义。
    ///
    /// 最重要的一条是 #5 那一格：**组字中只许 `Waiting`**。组字中意味着"事实还没定"，
    /// 不是"失败"：分段提交的输入法会先落 `；I` 再落 `P地址`，在这里放行就会把展开做在
    /// `；I` 上，正文后面拖一串 `P地址`（可见垃圾）。
    ///
    /// ⚠ `Waiting` 与 `Rejected` 的区别是**待办的去留**：`Waiting` 保留（下次再问），
    /// `Rejected` 立刻丢弃。两者都返回 `Target == null`，都不许改文本。
    /// </summary>
    private static void TestQbarPhysicalCommit()
    {
        var one = new List<Snippet> { new() { Trigger = ";ipdv", Text = "身份证号码" } };
        var opt = new HotstringOptions { Prefixes = new List<string> { ";" }, ExpandOnSpace = true };
        var plan = PlanOf(Trace(";ipdv", new[] { 0, 1, 1, 1, 1 }), "\uFF1B", one, opt).Plan!.Value;

        /* ① 现场那一格：删 5 个字，结果是正文。 */
        var okCommit = QbarPhysicalExpand.Commit(
            plan, "\uFF1BIP\u5730\u5740", 5, composing: false, swallowSpace: true);
        Check("落盘：现场序列 → Ok", okCommit.Outcome == PhysicalCommitOutcome.Ok,
            okCommit.Reason.ToString());
        CheckEqual("落盘：结果就是正文", okCommit.Target ?? "<null>", "身份证号码");

        /* ②#5 ★ 组字中：只许 Waiting(Composing)，绝不许 Ok / Rejected。
         *    这一格红了的含义很具体：分段提交的输入法会在 `；I` 上展开，尾巴上再落 `P地址`。 */
        var composing = QbarPhysicalExpand.Commit(
            plan, "\uFF1B", 1, composing: true, swallowSpace: true);
        CheckEqual("落盘：组字中 → Waiting(Composing)", composing.Outcome, PhysicalCommitOutcome.Waiting);
        CheckEqual("落盘：组字中的原因", composing.Reason, PhysicalCommitReason.Composing);
        CheckEqual("落盘：组字中不许动文本", composing.Target ?? "<null>", "<null>");

        /* ③ 组字中即使屏幕上已经是一整段可替换的文本，也必须 Waiting。
         *    这一条钉的是"组字状态优先于一切"，不是"没东西可删就等"。 */
        var composingFull = QbarPhysicalExpand.Commit(
            plan, "\uFF1BIP\u5730\u5740", 5, composing: true, swallowSpace: true);
        CheckEqual("落盘：组字中即使文本已到齐也只许 Waiting",
            composingFull.Outcome, PhysicalCommitOutcome.Waiting);

        /* ④ 文本变短（比起点还短）→ Rejected(TextShrank)。
         *     `span = 现在长度 − 起点`，所以这一格**必须**给一个起点 > 0 的计划：
         *     起点 3（触发词首键按下时屏幕上已有 `；I`）、前缀 `；I`、而现在只剩 `；I`
         *     ⇒ 文本仍然以前缀开头（先过了前缀那道闸）但短于起点 1 个字 ⇒ 位置整体左移。 */
        var shrunkPlan = new PhysicalPlan(one[0], ";ipdv", "身份证号码", 5, 3, 8, "\uFF1BI", 0);
        var shrunk = QbarPhysicalExpand.Commit(
            shrunkPlan, "\uFF1BI", 2, composing: false, swallowSpace: true);
        CheckEqual("落盘：文本比起点还短 → TextShrank", shrunk.Reason, PhysicalCommitReason.TextShrank);
        CheckEqual("落盘：TextShrank 是 Rejected", shrunk.Outcome, PhysicalCommitOutcome.Rejected);

        /* ⑤ 起点之前那一段被改过 → Rejected(PrefixChanged)。
         *    造法：计划的前缀是 `；I`（起点 2），而现在的文本第 2 个字符已经变了。 */
        var shifted = new PhysicalPlan(
            one[0], ";ipdv", "身份证号码", 5, 2, 3, "\uFF1BI", 0);
        var changed = QbarPhysicalExpand.Commit(
            shifted, "\uFF1BXY", 3, composing: false, swallowSpace: true);
        CheckEqual("落盘：起点之前被改过 → PrefixChanged", changed.Reason, PhysicalCommitReason.PrefixChanged);

        /* ⑥ 起点之后一个字都没有 → **Waiting(NothingOnScreen)**，不是 Rejected。
         *    中文输入法下整条触发词都还在组字串里、屏幕上一个字都没有，这时提交还没到；
         *    判成 Rejected 会把这一次机会彻底丢掉。
         *
         *    造法同 ④：`span = 现在长度 − 起点`，所以起点必须 > 0 才可能出现"起点之后没字"。
         *    起点 1（触发词首键按下时屏幕上已有 `；`）、而现在屏幕上还是只有 `；` ⇒ span == 0。 */
        var noScreenPlan = new PhysicalPlan(one[0], ";ipdv", "身份证号码", 5, 1, 5, "\uFF1B", 0);
        var nothing = QbarPhysicalExpand.Commit(
            noScreenPlan, "\uFF1B", 1, composing: false, swallowSpace: true);
        CheckEqual("落盘：起点之后没有字 → Waiting(NothingOnScreen)",
            nothing.Outcome, PhysicalCommitOutcome.Waiting);
        CheckEqual("落盘：NothingOnScreen 的原因", nothing.Reason, PhysicalCommitReason.NothingOnScreen);

        /* ⑦ 跨度超过"每颗键最多吐两个字"的手工上限 → Rejected(SpanTooLong)。
         *    上限是**只做减法**的：它只可能拒绝、不可能放行。 */
        var shortPlan = new PhysicalPlan(one[0], ";ipdv", "身份证号码", 2, 0, 6, "", 0);
        var tooLong = QbarPhysicalExpand.Commit(
            shortPlan, "abcdef", 6, composing: false, swallowSpace: true);
        CheckEqual("落盘：跨度超过 键数×2+1 → SpanTooLong", tooLong.Reason, PhysicalCommitReason.SpanTooLong);

        /* ⑧ 光标不在末尾 → Rejected(CaretNotAtEnd)。 */
        var caret = QbarPhysicalExpand.Commit(
            plan, "\uFF1BIP\u5730\u5740", 3, composing: false, swallowSpace: true);
        CheckEqual("落盘：光标不在末尾 → CaretNotAtEnd", caret.Reason, PhysicalCommitReason.CaretNotAtEnd);

        /* ⑨ 连文本都读不到 → Waiting(NotYet)（纯粹再等等，不是失败）。 */
        var notYet = QbarPhysicalExpand.Commit(plan, null, 0, composing: false, swallowSpace: true);
        CheckEqual("落盘：文本是 null → Waiting(NotYet)", notYet.Outcome, PhysicalCommitOutcome.Waiting);
        CheckEqual("落盘：NotYet 的原因", notYet.Reason, PhysicalCommitReason.NotYet);

        /* ⑩ 替换结果与原文逐字相同 → Rejected(SameText)：不写控件（免得白动 Undo 栈和光标）。
         *    造法：正文里自带尾部 `;x`，于是 `;x` + 空格 → `;x` 与原文一毛一样。 */
        var sameOne = new List<Snippet> { new() { Trigger = ";x", Text = ";x" } };
        var samePlan = PlanOf(Trace(";x"), ";x", sameOne, opt).Plan!.Value;
        var sameCommit = QbarPhysicalExpand.Commit(
            samePlan, ";x", 2, composing: false, swallowSpace: true);
        CheckEqual("落盘：结果与原文相同 → SameText", sameCommit.Reason, PhysicalCommitReason.SameText);

        /* ⑪ SwallowSpace：关掉时那颗空格要留在正文后面（与引擎那条链一致）。 */
        var keep = QbarPhysicalExpand.Commit(
            plan, "\uFF1BIP\u5730\u5740", 5, composing: false, swallowSpace: false);
        Check("落盘：不吞空格时结果以空格结尾",
            keep.Target != null && keep.Target.EndsWith(" ", StringComparison.Ordinal),
            keep.Target ?? "<null>");
    }

    /// <summary>
    /// **不改文本的三条**：`Waiting` 与 `Rejected` 的任何一格都必须返回 `Target == null`。
    ///
    /// 这一组看着像重复，其实是唯一能挡住"屏幕上先出现半段正文"的自动化证据：
    /// 一旦有人在非 `Ok` 的分支里塞了一个"顺手也把前缀写好"的返回值，
    /// 用户看到的是**正文被贴了一半**，而那种状态没法撤销（Undo 栈里是我们写的文本）。
    /// </summary>
    private static void TestQbarPhysicalTextUnchanged()
    {
        var one = new List<Snippet> { new() { Trigger = ";ipdv", Text = "身份证号码" } };
        var opt = new HotstringOptions { Prefixes = new List<string> { ";" }, ExpandOnSpace = true };
        var plan = PlanOf(Trace(";ipdv", new[] { 0, 1, 1, 1, 1 }), "\uFF1B", one, opt).Plan!.Value;

        var cases = new (string Name, PhysicalCommit R)[]
        {
            ("组字中", QbarPhysicalExpand.Commit(plan, "\uFF1BIP\u5730\u5740", 5, true, true)),
            ("文本是 null", QbarPhysicalExpand.Commit(plan, null, 0, false, true)),
            /* 下面两格的起点必须 > 0：`span = 现在长度 − 起点`，起点是 0 时 span 不可能为 0 或负数。 */
            ("起点之后没字", QbarPhysicalExpand.Commit(
                new PhysicalPlan(one[0], ";ipdv", "身份证号码", 5, 1, 5, "\uFF1B", 0),
                "\uFF1B", 1, false, true)),
            ("文本变短", QbarPhysicalExpand.Commit(
                new PhysicalPlan(one[0], ";ipdv", "身份证号码", 5, 3, 8, "\uFF1BI", 0),
                "\uFF1BI", 2, false, true)),
            ("前缀被改", QbarPhysicalExpand.Commit(
                new PhysicalPlan(one[0], ";ipdv", "身份证号码", 5, 2, 3, "\uFF1BI", 0),
                "\uFF1BXY", 3, false, true)),
            ("跨度离谱", QbarPhysicalExpand.Commit(
                new PhysicalPlan(one[0], ";ipdv", "身份证号码", 2, 0, 6, "", 0), "abcdef", 6, false, true)),
            ("光标跑了", QbarPhysicalExpand.Commit(plan, "\uFF1BIP\u5730\u5740", 3, false, true)),
        };

        int clean = 0;
        foreach (var c in cases)
        {
            if (c.R.Outcome != PhysicalCommitOutcome.Ok && c.R.Target == null)
            {
                clean++;
            }
            else
            {
                CoreLog.Info($"[自检] 非 Ok 却改了文本：{c.Name} outcome={c.R.Outcome} target={c.R.Target}");
            }
        }
        CheckEqual("不改文本：非 Ok 的每一格都返回 Target == null", clean, cases.Length);
    }

    /// <summary>
    /// `CLP_QBTEXT` 的两件日志工具：码位打印与档位解析（2026-12-13 的证据基础设施，
    /// 这一轮只**使用**它们，定义一个字都没改）。
    ///
    /// 码位那一组不是洁癖：全角 `；`（U+FF1B）和半角 `;`（U+003B）在日志里几乎看不出区别，
    /// 而它们走的是完全不同的判据 —— 前几轮"看到全角却当成半角"的误判就是这么产生的。
    ///
    /// 档位那一组钉的是"2 被当成 1"这种**完全看不出来**的错法：日志照样有，
    /// 只是少了整条事件流 —— 而那正是要补的那份证据（和"全是绿的假数据"同一类事故）。
    /// </summary>
    private static void TestQbarTextLogHelpers()
    {
        CheckEqual("码位：null → 空串", UI.Windows.QbarWindow.CodePoints(null, 8), "");
        CheckEqual("码位：空串 → 空串", UI.Windows.QbarWindow.CodePoints("", 8), "");
        CheckEqual("码位：全角分号按 U+FF1B 打（不是 U+003B）",
            UI.Windows.QbarWindow.CodePoints("\uFF1Bipdv", 8),
            "U+FF1B U+0069 U+0070 U+0064 U+0076");
        CheckEqual("码位：半角分号按 U+003B 打",
            UI.Windows.QbarWindow.CodePoints(";ipdv", 8),
            "U+003B U+0069 U+0070 U+0064 U+0076");
        CheckEqual("码位：只取尾部（tail=2 时前面被截掉）",
            UI.Windows.QbarWindow.CodePoints("\uFF1Bipdv", 2), "U+0064 U+0076");
        CheckEqual("码位：文本比 tail 短时全给",
            UI.Windows.QbarWindow.CodePoints("ab", 8), "U+0061 U+0062");
        CheckEqual("码位：tail ≤ 0 → 空串（不许把整段文本倒进日志）",
            UI.Windows.QbarWindow.CodePoints("abcd", 0), "");

        CheckEqual("开关档位：\"2\" → 2（全量事件流）", UI.Windows.QbarWindow.ParseQbarTextDebug("2"), 2);
        CheckEqual("开关档位：\"1\" → 1（原来那一档）", UI.Windows.QbarWindow.ParseQbarTextDebug("1"), 1);
        CheckEqual("开关档位：未设置 → 0", UI.Windows.QbarWindow.ParseQbarTextDebug(null), 0);
        CheckEqual("开关档位：\"0\" → 0", UI.Windows.QbarWindow.ParseQbarTextDebug("0"), 0);
        CheckEqual("开关档位：乱填的值 → 0（手写错的开关不该放大日志量）",
            UI.Windows.QbarWindow.ParseQbarTextDebug("true"), 0);
    }
}
