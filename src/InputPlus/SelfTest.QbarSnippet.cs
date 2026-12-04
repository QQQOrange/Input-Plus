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
///   · <see cref="SnippetInlineExpand"/>：把匹配规则整条复用 <see cref="SnippetMatcher"/>，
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
    /// 就地展开的纯函数规则（<see cref="SnippetInlineExpand.TryApply"/>）。
    ///
    /// 这一组是"用户在搜索框里打字突然被替换成别的东西"的最后一道防线：
    /// 匹配规则必须和引擎逐字一致，触发条件必须**窄**（尾部分隔符 + 词边界 + 前缀）。
    /// </summary>
    private static void TestQbarSnippetInlineExpand()
    {
        var one = new List<Snippet> { new() { Trigger = ";ipdv", Text = "身份证号码" } };
        var opt = new HotstringOptions { Prefixes = new List<string> { ";" }, ExpandOnSpace = true };

        /* ① 用户报的那一条：`;ipdv` + 空格 → 正文，分隔符**一起**被替换掉。 */
        var hit = SnippetInlineExpand.TryApply(";ipdv ", one, opt);
        Check("Qbar 就地展开：;ipdv + 空格命中", hit != null);
        CheckEqual("Qbar 就地展开：替换成正文（分隔空格不留下）", hit?.Text ?? "", "身份证号码");
        CheckEqual("Qbar 就地展开：长度记账 = 触发词长度", hit?.TriggerLength ?? -1, 5);
        CheckEqual("Qbar 就地展开：交出命中那条（要记使用次数）", hit?.Snippet.Text ?? "", "身份证号码");

        /* ② 没有分隔符就不展开：`;ipdv` 打到一半（还差一个字母）绝不能动。 */
        Check("Qbar 就地展开：没有分隔符不展开",
            SnippetInlineExpand.TryApply(";ipdv", one, opt) == null);
        Check("Qbar 就地展开：空文本不展开", SnippetInlineExpand.TryApply("", one, opt) == null);
        Check("Qbar 就地展开：null 不展开", SnippetInlineExpand.TryApply(null, one, opt) == null);
        Check("Qbar 就地展开：没有别名配置不展开",
            SnippetInlineExpand.TryApply(";ipdv ", new List<Snippet>(), opt) == null);

        /* ③ 全角空格（U+3000）也是"按了空格"：中文输入法下打出来的就是它。 */
        CheckEqual("Qbar 就地展开：全角空格也算分隔符",
            SnippetInlineExpand.TryApply(";ipdv　", one, opt)?.Text ?? "", "身份证号码");

        /* ④ 全角前缀 + 大写：走的是匹配器那套折叠 + 大小写不敏感，不是自己新写的规则。 */
        CheckEqual("Qbar 就地展开：全角前缀 ；IPDV 也命中",
            SnippetInlineExpand.TryApply("；IPDV ", one, opt)?.Text ?? "", "身份证号码");

        /* ⑤ 词边界：`my;ipdv ` 是在一个词中间，不是用户想展开的地方。
         *    这一条是"误触不可逆"那条底线的具体体现，别为了"多命中"放宽它。 */
        Check("Qbar 就地展开：词中间不展开（my;ipdv ）",
            SnippetInlineExpand.TryApply("my;ipdv ", one, opt) == null);
        CheckEqual("Qbar 就地展开：前面有空格就是词首，照常展开",
            SnippetInlineExpand.TryApply("my ;ipdv ", one, opt)?.Text ?? "", "my 身份证号码");

        /* ⑥ 最长优先：同时配了 ;m 和 ;mail 时，打完 ;mail + 空格必须命中更具体的那条。 */
        var duo = new List<Snippet>
        {
            new() { Trigger = ";m", Text = "短" },
            new() { Trigger = ";mail", Text = "长" },
        };
        CheckEqual("Qbar 就地展开：最长优先（;mail 命中长的那条）",
            SnippetInlineExpand.TryApply(";mail ", duo, opt)?.Text ?? "", "长");
        CheckEqual("Qbar 就地展开：短的那条照样可用",
            SnippetInlineExpand.TryApply(";m ", duo, opt)?.Text ?? "", "短");

        /* ⑦ 前缀过滤与引擎 ② 一致：不在前缀表里的触发词连候选都不算。 */
        var other = new List<Snippet> { new() { Trigger = "/sig", Text = "签名" } };
        Check("Qbar 就地展开：不在前缀表里的触发词不展开",
            SnippetInlineExpand.TryApply("/sig ", other, opt) == null);
        CheckEqual("Qbar 就地展开：前缀表放宽之后就能展开",
            SnippetInlineExpand.TryApply("/sig ", other,
                new HotstringOptions { Prefixes = new List<string> { ";", "/" } })?.Text ?? "", "签名");

        /* ⑧ ExpandOnSpace 关掉 → 不展开。与引擎同一套语义：那条配置的意思是
         *    "空格不参与别名"，不该在 Qbar 里被偷偷改写。 */
        Check("Qbar 就地展开：ExpandOnSpace=false 时不在空格上展开",
            SnippetInlineExpand.TryApply(";ipdv ",
                one, new HotstringOptions { Prefixes = new List<string> { ";" }, ExpandOnSpace = false }) == null);

        /* ⑨ SwallowSpace=false：用户要的是"保留那个空格"，那就把它留在正文后面。 */
        CheckEqual("Qbar 就地展开：SwallowSpace=false 时保留分隔空格",
            SnippetInlineExpand.TryApply(";ipdv ",
                one, new HotstringOptions
                {
                    Prefixes = new List<string> { ";" }, ExpandOnSpace = true, SwallowSpace = false,
                })?.Text ?? "", "身份证号码 ");

        /* ⑩ "只在某程序里展开"的限制**不拦 Qbar**（AllowedIn 传 null = fail open）。
         *    理由见 SnippetInlineExpand.TryApply 的注释：面板自己就是前台，
         *    拿 inputplus.exe 去比用户的 code.exe 只会让面板里一条都用不了；
         *    真正的按程序限定由引擎在目标程序里负责（粘贴不经过片段判定）。 */
        var scoped = new List<Snippet>
        {
            new() { Trigger = ";ipdv", Text = "身份证号码", Apps = "code.exe" },
        };
        Check("Qbar 就地展开：Apps 限定的条目在面板里也放行（fail open）",
            SnippetInlineExpand.TryApply(";ipdv ", scoped, opt) != null);

        /* ⑪ 幂等：展开结果再喂一次必须**不动**（否则每次 TextChanged 都会改一次文本）。 */
        string once = SnippetInlineExpand.TryApply(";ipdv ", one, opt)?.Text ?? "";
        Check("Qbar 就地展开：对展开结果再判一次不会二次展开",
            SnippetInlineExpand.TryApply(once, one, opt) == null);

        /* ⑫ 正文为空 = "把这个触发词删掉"，与引擎那条链一致（那里也是发 0 个字符），
         *    所以**要展开**，结果就是空串 —— 不是"不展开"。 */
        var empty = new List<Snippet> { new() { Trigger = ";none", Text = "" } };
        var emptyHit = SnippetInlineExpand.TryApply(";none ", empty, opt);
        Check("Qbar 就地展开：正文为空时仍然消费掉触发词", emptyHit != null);
        CheckEqual("Qbar 就地展开：正文为空的展开结果就是空串", emptyHit?.Text ?? "<null>", "");

        /* ⑬ 停用的条目不算候选（引擎那边同样由 MatchSpan 里的 Enabled 判）。 */
        var off = new List<Snippet> { new() { Trigger = ";ipdv", Text = "身份证号码", Enabled = false } };
        Check("Qbar 就地展开：停用的条目不展开",
            SnippetInlineExpand.TryApply(";ipdv ", off, opt) == null);

        /* ⑭ 分隔符判定：只认折叠后是空格的字符，回车/Tab 一律不算 ——
         *    那两个键在 Qbar 里是"执行选中项"和"补全"，不该顺手改搜索框的文字。 */
        Check("Qbar 就地展开：半角空格是分隔符", SnippetInlineExpand.IsSeparator(' '));
        Check("Qbar 就地展开：全角空格是分隔符", SnippetInlineExpand.IsSeparator('　'));
        Check("Qbar 就地展开：回车不是分隔符", !SnippetInlineExpand.IsSeparator('\r'));
        Check("Qbar 就地展开：Tab 不是分隔符", !SnippetInlineExpand.IsSeparator('\t'));

        /* ⑮ 长文本：只按尾部 64 字匹配，前面的正文一个字符都不许动。
         *    搜索框里可能有上万字，这条同时钉住"切片下标没算错"。
         *
         *    ⚠ 前面那段刻意用**空格**收尾（`... xxxxxxxxx ;ipdv `）：
         *    如果紧挨着 `;` 的是一个字母，词边界判据会（正确地）拒绝命中 ——
         *    `xxxx;ipdv` 是在一个词中间，不是用户想展开的地方。
         *    这是引擎与这里**共用**的规则，也正是"这条用例第一次写错"的原因。 */
        string longText = new string('x', 200) + " ;ipdv ";
        var longHit = SnippetInlineExpand.TryApply(longText, one, opt);
        CheckEqual("Qbar 就地展开：超长文本按尾部匹配",
            longHit?.Text ?? "", new string('x', 200) + " 身份证号码");
        CheckEqual("Qbar 就地展开：超长文本的记账长度仍是 5", longHit?.TriggerLength ?? -1, 5);

        /* ⑯ 反过来把这条规则钉死：紧挨着字母的触发词**不展开**（哪怕文本再长）。 */
        Check("Qbar 就地展开：紧挨着字母（xxxx;ipdv）不展开",
            SnippetInlineExpand.TryApply(new string('x', 200) + ";ipdv ", one, opt) == null);

        /* ⑰ 分隔符**还没落进控件**那一路（`separatorPending: true`）。
         *    这一格是现场逼出来的：Qbar 里那颗空格会被输入法拿去提交组字，
         *    TextBox 里从头到尾没有出现过空格（实测文本 `；ipdv` → 下一轮的 `；ipdv；`）。
         *    所以除了"尾部已带分隔符"，还必须能按"用户刚按过分隔符"的口径判一次。 */
        var pending = SnippetInlineExpand.TryApply("；ipdv", one, opt, separatorPending: true);
        Check("Qbar 就地展开：等分隔符时按当前文本判（；ipdv）", pending != null);
        CheckEqual("Qbar 就地展开：等分隔符也换成正文（不留空格）", pending?.Text ?? "", "身份证号码");
        Check("Qbar 就地展开：**没在等**分隔符时，同样的文本不展开（不能凭空触发）",
            SnippetInlineExpand.TryApply("；ipdv", one, opt) == null);
        Check("Qbar 就地展开：等分隔符时打了一半（；ipd）也不展开",
            SnippetInlineExpand.TryApply("；ipd", one, opt, separatorPending: true) == null);
        CheckEqual("Qbar 就地展开：等分隔符 + SwallowSpace=false 要自己补上那颗空格",
            SnippetInlineExpand.TryApply("；ipdv", one,
                new HotstringOptions
                {
                    Prefixes = new List<string> { ";" }, ExpandOnSpace = true, SwallowSpace = false,
                }, separatorPending: true)?.Text ?? "", "身份证号码 ");

        /* ⑱ 两条入口对"同一个输入"必须给出**同一个答案**（否则用户在面板里和记事本里
         *    会得到两种行为，而这种不一致最难排查）。 */
        CheckEqual("Qbar 就地展开：带分隔符与等分隔符两条路结果一致",
            SnippetInlineExpand.TryApply(";ipdv ", one, opt)?.Text ?? "<null>",
            SnippetInlineExpand.TryApply(";ipdv", one, opt, separatorPending: true)?.Text ?? "<null>");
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
    /// 「全角触发符 + 输入法」这条路的两个判据（T6）。
    ///
    /// 用户报的：Qbar 里用全角触发符（`；`）配合中文输入法打 `ipdv`，别名不展开。
    ///
    /// 根因不是匹配规则（匹配器折叠得好好的），而是**"用户按没按过空格"这个信号丢了**：
    /// 中文输入法把分隔空格拿去提交组字，它从来不落进控件；而原本代表这件事的
    /// `_snippetSeparatorAtMs` 只有在 `PreviewKeyDown` 里认出 `Key.Space` /
    /// `ImeProcessed + ImeProcessedKey==Space` 时才会记上。TSF 输入法在组字状态下
    /// 派发的事件里这两样都不可靠 —— 时间戳压根没记上，两条入口于是同时哑掉。
    ///
    /// 修法：改用「组字结束 = 一次提交」这个不依赖按键事件的信号，并把时间窗判据
    /// 抽成纯函数 <c>QbarWindow.TimestampFresh</c>。这里钉的就是这个纯函数 ——
    /// 它的三个边界（没记录 / 时钟回拨 / 恰好等于窗口）全都在真实输入时序里出现过。
    /// </summary>
    private static void TestQbarSnippetImeSeparator()
    {
        /* ① 纯函数的那三个边界。 */
        Check("时间窗：没有记录（0）一律不算新鲜",
            !UI.Windows.QbarWindow.TimestampFresh(0, 1_000_000, 600));
        Check("时间窗：时钟回拨（age < 0）不算新鲜 —— 宁可这次不展开",
            !UI.Windows.QbarWindow.TimestampFresh(2_000, 1_000, 600));
        Check("时间窗：恰好等于窗口算新鲜",
            UI.Windows.QbarWindow.TimestampFresh(1_000, 1_600, 600));
        Check("时间窗：超出窗口 1ms 就不算新鲜",
            !UI.Windows.QbarWindow.TimestampFresh(1_000, 1_601, 600));

        /* ② 窗口值本身也是判据：组字提交窗必须比"未组字"的 800ms 短 ——
         *    它盖的是"提交 → 文本落进控件"这段个位数毫秒的延迟，开长了会让
         *    "刚打完一句中文、紧接着敲了一条触发词"在没有空格的情况下被展开。 */
        Check("组字提交窗：600ms（够文本落定，又不至于咬到下一次输入）",
            UI.Windows.QbarWindow.SnippetImeCommitWindowMs == 600,
            UI.Windows.QbarWindow.SnippetImeCommitWindowMs + "ms");
        Check("组字提交窗：比未组字的 800ms 更窄",
            UI.Windows.QbarWindow.SnippetImeCommitWindowMs < 800);

        /* ③ 匹配这一半是好的（别把根因赖到折叠上）：全角触发词 + 全角输入，
         *    只要"分隔符待定"为真就必须展开。之前配的是半角 `;ipdv` 那条。 */
        var one = new List<Snippet> { new() { Trigger = "；ipdv", Text = "身份证号码" } };
        var opt = new HotstringOptions { ExpandOnSpace = true, Prefix = "；" };
        CheckEqual("全角触发词 + 组字提交：展开",
            SnippetInlineExpand.TryApply("；ipdv", one, opt, separatorPending: true)?.Text ?? "<null>",
            "身份证号码");

        /* ④ 全角/半角混用也得过（触发词写 `；`、输入法送 `;`，或者反过来）。 */
        CheckEqual("全角触发词 + 半角输入：折叠加后仍展开",
            SnippetInlineExpand.TryApply(";ipdv", one, opt, separatorPending: true)?.Text ?? "<null>",
            "身份证号码");
        var half = new List<Snippet> { new() { Trigger = ";ipdv", Text = "身份证号码" } };
        CheckEqual("半角触发词 + 全角输入：折叠加后仍展开",
            SnippetInlineExpand.TryApply("；ipdv", half, opt, separatorPending: true)?.Text ?? "<null>",
            "身份证号码");

        /* ⑤ 反方向护栏：没有"分隔符待定"时**绝不**展开。
         *    否则组字一提交、字母刚落屏就整段被替换 —— 用户再想接着打 `ipdvx` 就没机会了。
         *    这条正是把 `separatorPending` 一路传成 true 会踩的坑，必须钉住。 */
        CheckEqual("没有分隔符待定：不展开（组字提交本身不算分隔符）",
            SnippetInlineExpand.TryApply("；ipdv", one, opt)?.Text ?? "<null>",
            "<null>");
    }
}
