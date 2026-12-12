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

        /* ⑥ 什么才算"输入法真的提交了组字"（T6 那道时间窗的**前置条件**）。
         *
         * ★ 2026-12-11：这一格原来是缺的 —— 代码把 `OnCompositionEnd` 当成"输入法提交"，
         * 可 WPF 对**普通键盘输入**也派发同一个 PreviewTextInput 事件。于是"提交"
         * 退化成"刚敲了一个字"，每个字符都刷新 600ms 窗口，别名刚打完触发词就展开、
         * 用户按的那颗空格还多出来一个。现在由纯函数把这件事定死。
         *
         * ★ 2026-12-12：这里用**两参数重载**（= 1.9.1 那两格，不含新的"输入法按键"证据），
         * 是为了把"没有第三证据时判据会退化成什么样"钉成标本；
         * 第三证据本身在 TestQbarSnippetComposition 里逐格钉。 */
        Check("算不算组字提交：有组字内容 + 单字 → 算（中文输入法选一个字）",
            UI.Windows.QbarWindow.IsRealImeCommit(hadComposition: true, committedLength: 1));
        Check("算不算组字提交：无组字内容 + 多字 → 算（一次按键送不出两个字）",
            UI.Windows.QbarWindow.IsRealImeCommit(hadComposition: false, committedLength: 2));
        Check("算不算组字提交：无组字内容 + 单字 → **不算**（这就是普通打字）",
            !UI.Windows.QbarWindow.IsRealImeCommit(hadComposition: false, committedLength: 1));
        Check("算不算组字提交：什么都没送出来 → 不算（空事件不能当分隔符）",
            !UI.Windows.QbarWindow.IsRealImeCommit(hadComposition: false, committedLength: 0));

        /* ⑥-b 两参数重载 == 三参数传 `imeKeyWhileComposing:false`（等价性钉死，
         *     将来谁把重载"顺手"改成别的语义，这里立刻红）。 */
        foreach (bool had in new[] { false, true })
        {
            foreach (int len in new[] { 0, 1, 2, 5 })
            {
                CheckEqual($"两参数重载等价于第三证据为假（组字过={had} 长度={len}）",
                    UI.Windows.QbarWindow.IsRealImeCommit(had, len),
                    UI.Windows.QbarWindow.IsRealImeCommit(had, len, imeKeyWhileComposing: false));
            }
        }
    }

    /// <summary>
    /// 「全角触发符 + 输入法」真正的病灶（2026-12-12，第六轮）：**提交那一刻的三条证据**，
    /// 以及"提交时不许在 Preview 里改文本、文本落定后必须还能补判"这条语义。
    ///
    /// ## 这次和第五轮（<see cref="TestQbarSnippetImeSeparator"/>）不是同一件事
    ///
    /// 第五轮修的是"闸门没跨进程"和"普通打字被当成提交"。这一轮用户报的现场更窄：
    /// **只在 Qbar 弹窗里**、**只在用输入法把 `;` 打成 `；` 再打 `ipdv` 时**不展开；
    /// 半角/英文逐字输入是好的（部署版日志里有 `[Qbar] 片段展开：;ipdv → 390 字`）。
    ///
    /// 而 `hadComposition || committedLength >= 2` 这两条证据，在某些 IME 提交时会**同时落空**：
    /// 组字串从来没通过 `Update` 报过（只发 Start/End），字符在组字期间就进了控件、
    /// 提交事件本身是空的。于是 `realCommit=false` ⇒ 不刷新 600ms 窗口、不判展开；
    /// 而提交前后 `Input.Text` 没变，`TextChanged` 也可能不再触发 ⇒ 一次都不展开。
    ///
    /// 补进来的第三条证据是「**组字态 + 最近按下的键带 `Key.ImeProcessed` 标记**」：
    /// 中文输入法下所有键（含那颗被拿去提交组字的空格）都是这个形状，
    /// 而英文逐字输入是普通键值 —— **普通打字伪造不了**。
    /// （为什么不拿"Start 过就算"当证据：WPF 对普通键盘输入也会派发 Start；
    /// 为什么不拿"跨了多久"当证据：那是用时钟猜行为，换一台机器就可能翻。）
    /// </summary>
    private static void TestQbarSnippetComposition()
    {
        /* ① 用户现场那一格：只发 Start/End 的 IME 提交时 `hadComposition=false`、
         *    送出的文本是**空的**（字符早在组字期间就进了控件）、但按下的键带
         *    `Key.ImeProcessed` 标记。这必须算提交。
         *
         *    ⚠ 这一条就是"能真的红"的那一格：退回旧判据
         *    （`hadComposition || committedLength >= 2`）它立刻变成 false。 */
        Check("组字提交：输入法按键 + 提交文本为空 → 算提交（本次 bug 的那一格）",
            UI.Windows.QbarWindow.IsRealImeCommit(
                hadComposition: false, committedLength: 0, imeKeyWhileComposing: true),
            "输入法键=1/送0字");
        Check("组字提交：同样形状但送出 1 个字（字符逐字落屏的 IME）→ 也算提交",
            UI.Windows.QbarWindow.IsRealImeCommit(
                hadComposition: false, committedLength: 1, imeKeyWhileComposing: true));

        /* ② 对照：同一格用**旧判据**必须得到 false —— 这就是本次"新增了证据"的
         *    可执行证明（不是注释里的说法）。 */
        Check("组字提交：同一格用旧两格判据是 false（证明第三证据是真增量）",
            !UI.Windows.QbarWindow.IsRealImeCommit(hadComposition: false, committedLength: 0));

        /* ③ 反方向护栏（v1.9.1 那条回归的原样护栏）：普通打字逐字输入
         *    （普通键值、没有输入法按键证据、单字符提交）⇒ **绝不算提交**。
         *    算错了的后果是"触发词刚打完就自己展开 + 用户按的空格多出来一个"。 */
        Check("组字提交：普通按键 + 单字符 → **不算**（普通打字）",
            !UI.Windows.QbarWindow.IsRealImeCommit(
                hadComposition: false, committedLength: 1, imeKeyWhileComposing: false));
        Check("组字提交：普通按键 + 什么都没送出来 → 不算（空事件不能当分隔符）",
            !UI.Windows.QbarWindow.IsRealImeCommit(
                hadComposition: false, committedLength: 0, imeKeyWhileComposing: false));

        /* ④ 「输入法按键证据」这半格的记账规则（<see cref="UI.Windows.QbarWindow.ImeKeyEvidenceAfter"/>）。
         *    **清 0 的那一半最要紧**：只记不清的后果是"刚提交完中文、紧接着切英文逐字敲
         *    `;ipdv`"会捡到那条过期证据，触发词刚打完就展开。 */
        CheckEqual("输入法按键证据：ImeProcessed 按键 → 记「刚刚」",
            UI.Windows.QbarWindow.ImeKeyEvidenceAfter(isImeProcessed: true, nowMs: 7_000), 7_000);
        CheckEqual("输入法按键证据：普通按键 → **清 0**（过期证据不许跨到下一次输入）",
            UI.Windows.QbarWindow.ImeKeyEvidenceAfter(isImeProcessed: false, nowMs: 7_000), 0);
        Check("输入法按键证据：清 0 之后一律不算新鲜（TimestampFresh 的口径不变）",
            !UI.Windows.QbarWindow.TimestampFresh(
                atMs: UI.Windows.QbarWindow.ImeKeyEvidenceAfter(isImeProcessed: false, nowMs: 7_000),
                nowMs: 7_000, windowMs: UI.Windows.QbarWindow.SnippetImeKeyWindowMs));

        /* ⑤ 证据窗：2 秒，理由是"组字提交实测能拖到 2 秒之后"（见 _snippetSeparatorViaIme）。
         *    窗口内算、超出 1ms 不算 —— 复用既有的 TimestampFresh，没另造时间体系。 */
        int keyWindow = UI.Windows.QbarWindow.SnippetImeKeyWindowMs;
        Check("输入法按键证据窗：2000ms（盖住「提交拖到 2 秒后」那种颠倒）",
            keyWindow == 2000, keyWindow + "ms");
        Check("输入法按键证据窗：恰好 2000ms 算新鲜",
            UI.Windows.QbarWindow.TimestampFresh(1_000, 1_000 + keyWindow, keyWindow));
        Check("输入法按键证据窗：超出 1ms 不算（不能靠一条很旧的按键猜提交）",
            !UI.Windows.QbarWindow.TimestampFresh(1_000, 1_001 + keyWindow, keyWindow));

        /* ⑥ 补判窗口复用同一个常量与同一个纯函数（**不许另造一套时间判据**）。 */
        Check("补判窗口：与提交窗是同一个 600ms",
            UI.Windows.QbarWindow.SnippetImeCommitWindowMs == 600,
            UI.Windows.QbarWindow.SnippetImeCommitWindowMs + "ms");
        Check("补判窗口：600ms 内（含边界）才补判",
            UI.Windows.QbarWindow.TimestampFresh(
                atMs: 10_000, nowMs: 10_000 + UI.Windows.QbarWindow.SnippetImeCommitWindowMs,
                windowMs: UI.Windows.QbarWindow.SnippetImeCommitWindowMs));
        Check("补判窗口：超出 1ms 就不补判（文本早就落定了，晚到的一定是误触）",
            !UI.Windows.QbarWindow.TimestampFresh(
                atMs: 10_000,
                nowMs: 10_001 + UI.Windows.QbarWindow.SnippetImeCommitWindowMs,
                windowMs: UI.Windows.QbarWindow.SnippetImeCommitWindowMs));

        /* ⑦ 判据 + 匹配的整条语义链（纯函数组合，不碰窗口）：
         *    真提交那一刻 → 按"分隔符待定"判尾部 → 必须展开。
         *    用户的触发词是**半角** `;ipdv`，屏幕上落的是**全角** `；ipdv`（输入法把 `;` 变 `；`）。 */
        var one = new List<Snippet> { new() { Trigger = ";ipdv", Text = "身份证号码" } };
        var opt = new HotstringOptions { Prefixes = new List<string> { ";" }, ExpandOnSpace = true };
        bool real = UI.Windows.QbarWindow.IsRealImeCommit(
            hadComposition: false, committedLength: 0, imeKeyWhileComposing: true);
        CheckEqual("组字提交 + 半角触发词/全角输入：展开",
            real ? SnippetInlineExpand.TryApply("；ipdv", one, opt, separatorPending: true)?.Text ?? "<null>"
                 : "<不属于提交>",
            "身份证号码");

        /* ⑧ 反方向护栏①：**没在提交**时同样的文本绝不展开（这是"没按空格不展开"那条红线）。 */
        bool plain = UI.Windows.QbarWindow.IsRealImeCommit(
            hadComposition: false, committedLength: 1, imeKeyWhileComposing: false);
        CheckEqual("普通打字 + 逐字输入：绝不按「待分隔符」展开",
            (plain ? "判成提交了" : "不展开"),
            "不展开");

        /* ⑨ 反方向护栏②：逐字输入全过程（`；` → `；i` → … → `；ipdv`）每一步都不许展开。
         *    这一格把"某一步突然命中"钉死：只要判据把普通打字算成提交，
         *    第 5 步 `；ipdv` 就会被当场替换掉。 */
        string typed = "";
        int expandedSteps = 0;
        foreach (char c in "；ipdv")
        {
            typed += c;
            bool stepReal = UI.Windows.QbarWindow.IsRealImeCommit(
                hadComposition: false, committedLength: 1, imeKeyWhileComposing: false);
            if (SnippetInlineExpand.TryApply(typed, one, opt, separatorPending: stepReal) != null)
            {
                expandedSteps++;
            }
        }
        CheckEqual("普通打字逐字输入：5 步里一步都不展开", expandedSteps, 0);

        /* ⑩ 反方向护栏③：真提交也不许绕过 `ExpandOnSpace=false` ——
         *    那条配置的意思是"空格不参与别名"，面板里不能偷偷改写它。 */
        Check("真提交 + ExpandOnSpace=false：仍然不展开",
            SnippetInlineExpand.TryApply("；ipdv", one,
                new HotstringOptions { Prefixes = new List<string> { ";" }, ExpandOnSpace = false },
                separatorPending: true) == null);

        /* ⑪ 幂等（"正文贴两遍"是这次最严重的可能回归）：同一次提交最多展开一次。
         *    展开结果再按"分隔符待定"判一次必须**不动**。 */
        string body = SnippetInlineExpand.TryApply("；ipdv", one, opt, separatorPending: true)?.Text ?? "";
        CheckEqual("组字提交：展开结果再判一次不会二次展开", body, "身份证号码");
        Check("组字提交：补判对已经展开的正文不命中",
            SnippetInlineExpand.TryApply(body, one, opt, separatorPending: true) == null);

        /* ⑫ Esc 取消组字不算提交（<see cref="UI.Windows.QbarWindow.IsImeCommitCancelled"/> /
         *    <see cref="UI.Windows.QbarWindow.ShouldTreatAsImeCommit"/>）。
         *
         *    为什么必须有这一格：取消时三条证据**全是伪证** —— 输入法照样 Start 过、
         *    可能发过 Update、Esc 自己也带 `Key.ImeProcessed` 标记。判成提交的后果是
         *    "按 Esc 反而把上一段输入的尾巴展开了"（取消时文本一字未动）。
         *
         *    第一格是这次新加的"能真的红"：拿掉取消层（直接调 IsRealImeCommit）
         *    它立刻变 true。第二格是反方向护栏：不能写成"永远不算提交"。 */
        long cancelledAt = 30_000;
        Check("Esc 取消组字：输入法提交形状 + 刚按过 Esc → **不算提交**",
            !UI.Windows.QbarWindow.ShouldTreatAsImeCommit(
                cancelAtMs: cancelledAt, nowMs: cancelledAt + 100,
                hadComposition: false, committedLength: 0, imeKeyWhileComposing: true),
            "Esc + 输入法键 + 空提交");
        Check("Esc 取消组字：同形状但**没按过 Esc** → 仍然算提交（护栏：取消层不是「永远 false」）",
            UI.Windows.QbarWindow.ShouldTreatAsImeCommit(
                cancelAtMs: 0, nowMs: cancelledAt,
                hadComposition: false, committedLength: 0, imeKeyWhileComposing: true));
        Check("Esc 取消组字：三条证据分别都被取消层否掉（含 ②送 2 个字、①发过 Update）",
            !UI.Windows.QbarWindow.ShouldTreatAsImeCommit(
                cancelAtMs: cancelledAt, nowMs: cancelledAt + 100,
                hadComposition: true, committedLength: 2, imeKeyWhileComposing: true));
        Check("Esc 取消组字：普通打字 + Esc 也仍然不算（双保险，方向一致）",
            !UI.Windows.QbarWindow.ShouldTreatAsImeCommit(
                cancelAtMs: cancelledAt, nowMs: cancelledAt + 100,
                hadComposition: false, committedLength: 1, imeKeyWhileComposing: false));

        /* 窗口边界：取消证据只在 600ms（= 提交窗，复用同一个常量）内有效。
         * 恰好 600ms 算取消；超出 1ms 就交回原判据（否则用户按 Esc 收起面板后
         * 600ms 以上再唤出打触发词，会被那条旧证据挡住展开）。 */
        int commitWindow = UI.Windows.QbarWindow.SnippetImeCommitWindowMs;
        Check("Esc 取消证据：恰好 600ms 仍算取消",
            UI.Windows.QbarWindow.IsImeCommitCancelled(1_000, 1_000 + commitWindow));
        Check("Esc 取消证据：超出 1ms 就不再算取消（过期证据不许跨到下一次输入）",
            !UI.Windows.QbarWindow.IsImeCommitCancelled(1_000, 1_001 + commitWindow));
        Check("Esc 取消证据：没按过（0）一律不算取消",
            !UI.Windows.QbarWindow.IsImeCommitCancelled(0, 5_000));
        CheckEqual("Esc 取消证据窗：与提交窗是同一个 600ms",
            commitWindow, 600);

        /* 等价性：**没按过 Esc** 时新判据必须和旧判据逐个相同 ——
         * 取消层是纯减法，不许顺手改掉"正常提交"的结论。 */
        int realEquiv = 0;
        foreach (bool had in new[] { false, true })
        {
            foreach (int len in new[] { 0, 1, 2 })
            {
                foreach (bool imeKey in new[] { false, true })
                {
                    if (UI.Windows.QbarWindow.ShouldTreatAsImeCommit(
                            cancelAtMs: 0, nowMs: 9_999, had, len, imeKey)
                        == UI.Windows.QbarWindow.IsRealImeCommit(had, len, imeKey))
                    {
                        realEquiv++;
                    }
                }
            }
        }
        CheckEqual("Esc 取消层：没按过 Esc 时结论与 IsRealImeCommit 完全一致（12 格）",
            realEquiv, 12);

        /* 语义链：取消之后不许走到"展开"。这一格把判据和匹配串起来 ——
         * 只要取消层失效，`；ipdv` 就会被就地替换成「身份证号码」。 */
        bool cancelledStep = UI.Windows.QbarWindow.ShouldTreatAsImeCommit(
            cancelAtMs: 40_000, nowMs: 40_050,
            hadComposition: false, committedLength: 0, imeKeyWhileComposing: true);
        CheckEqual("Esc 取消组字：尾部就算是一条完整合法触发词也不展开",
            cancelledStep
                ? SnippetInlineExpand.TryApply("；ipdv", one, opt, separatorPending: true)?.Text ?? "<null>"
                : "不展开",
            "不展开");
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
    /// 「**为什么**没展开」—— <see cref="SnippetInlineExpand.TryApplyDetailed"/> 的原因码
    /// （2026-12-13，第七轮返工的**可观测性**部分）。
    ///
    /// ## 这一组为什么不测"展开得对不对"
    ///
    /// 展开的判定规则由上面几组（<see cref="TestQbarSnippetInlineExpand"/> 等）逐格钉住，
    /// 这里**一条规则都不碰**。它钉的是另一件事：每一个 `null` 出口都贴着自己的名字。
    ///
    /// 用户报的 bug（面板里全角 `；` + 中文输入法打 `ipdv` 不展开；记事本里正常、
    /// 切英文输入法在面板里也正常）已经修了两轮都没修掉。查不下去不是缺聪明，是**缺证据**：
    /// `CLP_QBTEXT=1` 只写一行 `命中=否`，把六种完全不同的失败原因压成同一个字。
    /// 名字一旦串了（比如把"前缀过滤掉"写成"没命中"），下一次真机日志就还是噪声。
    ///
    /// ⚠ `BadConsumed` 这一格**没有**断言：它要求"匹配器给的记账长度和探针长度不自洽"，
    /// 正常配置走不到（真正的防线在 `--selftest` 的匹配器用例里，那边钉的是"命中就一定有长度"）。
    /// 这一格是切片前的哨兵，宁可不展开也不能按错的下标切字符串。
    /// </summary>
    private static void TestQbarSnippetExpandReason()
    {
        var one = new List<Snippet> { new() { Trigger = ";ipdv", Text = "身份证号码" } };
        var opt = new HotstringOptions { Prefixes = new List<string> { ";" }, ExpandOnSpace = true };

        /* ① 成功那一格：`Ok` 是"Result 非 null"的**唯一**取值，且 Result 与旧 API 逐字同值
         *    （`TryApply` 现在就是 `TryApplyDetailed(...).Result` 的一行包装）。 */
        var ok = SnippetInlineExpand.TryApplyDetailed(";ipdv ", one, opt);
        CheckEqual("原因码：尾部空格命中 → Ok", ok.Reason, InlineExpandReason.Ok);
        CheckEqual("原因码：尾部空格命中 → 交出的正文", ok.Result?.Text ?? "<null>", "身份证号码");
        CheckEqual("原因码：Ok 的 Result 与 TryApply 同值",
            ok.Result, SnippetInlineExpand.TryApply(";ipdv ", one, opt));

        /* ② 现场那条路（分隔符还没落进控件）：同样必须 `Ok`，不是"没分隔符"。 */
        var pending = SnippetInlineExpand.TryApplyDetailed("；ipdv", one, opt, separatorPending: true);
        CheckEqual("原因码：等分隔符且尾部命中 → Ok", pending.Reason, InlineExpandReason.Ok);
        CheckEqual("原因码：等分隔符的展开结果", pending.Result?.Text ?? "<null>", "身份证号码");

        /* ③ 这条是整组里最要紧的一格：**没分隔符**（也没在等）必须和"匹配不上"分开。
         *    这两种在真机上意味着完全不同的下一步（前者查按键/输入法，后者查前缀/词边界）。 */
        CheckEqual("原因码：没有分隔符也不在等 → NoSeparator",
            SnippetInlineExpand.TryApplyDetailed(";ipdv", one, opt).Reason,
            InlineExpandReason.NoSeparator);
        Check("原因码：NoSeparator 时确实不展开",
            SnippetInlineExpand.TryApplyDetailed(";ipdv", one, opt).Result == null);

        /* ④ 前缀过滤：触发词不在前缀表里，连候选都不算（`/sig` 配的是 `;` 前缀）。 */
        var other = new List<Snippet> { new() { Trigger = "/sig", Text = "签名" } };
        CheckEqual("原因码：前缀过滤后一条不剩 → PrefixFilteredOut",
            SnippetInlineExpand.TryApplyDetailed("/sig ", other, opt).Reason,
            InlineExpandReason.PrefixFilteredOut);

        /* ⑤ 配置关掉了「按空格展开」：这一格特别值得单独记 ——
         *    用户改动过设置时会看到"面板里不展开"，而日志如果只说"没命中"，
         *    下一个人会去查匹配器（查一天也不会想到是设置）。 */
        CheckEqual("原因码：ExpandOnSpace=false → ExpandOnSpaceOff",
            SnippetInlineExpand.TryApplyDetailed(";ipdv ", one,
                new HotstringOptions { Prefixes = new List<string> { ";" }, ExpandOnSpace = false }).Reason,
            InlineExpandReason.ExpandOnSpaceOff);

        /* ⑥ 结果与原文逐字相同：不写控件（免得白动 Undo 栈和光标）。
         *    造法是"正文里自带尾部空格"，于是展开结果 == 原文。 */
        var same = new List<Snippet> { new() { Trigger = ";x", Text = ";x " } };
        CheckEqual("原因码：展开结果与原文相同 → SameText",
            SnippetInlineExpand.TryApplyDetailed(";x ", same, opt).Reason,
            InlineExpandReason.SameText);

        /* ⑦ 没有候选的两种形状：空列表和 null 配置。
         *    它们都叫 `NoSnippets`（= 没有候选），靠日志里既有的 `条目=` 分辨到底是哪一种。 */
        CheckEqual("原因码：一条别名都没配 → NoSnippets",
            SnippetInlineExpand.TryApplyDetailed(";ipdv ", new List<Snippet>(), opt).Reason,
            InlineExpandReason.NoSnippets);
        CheckEqual("原因码：配置对象为 null → NoSnippets",
            SnippetInlineExpand.TryApplyDetailed(";ipdv ", null, opt).Reason,
            InlineExpandReason.NoSnippets);

        /* ⑧ 空文本：和 `NoSeparator` 分开记 —— 这一格说明判定被"空文本"调过，
         *    只有一种成因（Qbar 那边会先自己早退，正常走不到这里）。 */
        CheckEqual("原因码：空文本 → EmptyInput",
            SnippetInlineExpand.TryApplyDetailed("", one, opt).Reason,
            InlineExpandReason.EmptyInput);
        CheckEqual("原因码：null 文本 → EmptyInput",
            SnippetInlineExpand.TryApplyDetailed(null, one, opt).Reason,
            InlineExpandReason.EmptyInput);

        /* ⑨ 总不变量：`Ok` ⟺ `Result != null`。这一条管的是**整张表**，
         *    将来谁往枚举里加成员或改某个出口却忘了给名字，这里会红。 */
        int consistent = 0;
        var cases = new (string? Text, List<Snippet>? Snippets, HotstringOptions? Opt, bool Pending)[]
        {
            (";ipdv ", one, opt, false),
            (";ipdv", one, opt, true),
            (";ipdv", one, opt, false),
            ("/sig ", other, opt, false),
            (";ipdv ", one, new HotstringOptions { Prefixes = new List<string> { ";" }, ExpandOnSpace = false }, false),
            (";x ", same, opt, false),
            (";ipdv ", new List<Snippet>(), opt, false),
            ("", one, opt, false),
            (null, one, opt, false),
        };
        foreach (var c in cases)
        {
            var attempt = SnippetInlineExpand.TryApplyDetailed(c.Text, c.Snippets, c.Opt, c.Pending);
            if ((attempt.Reason == InlineExpandReason.Ok) == (attempt.Result != null))
            {
                consistent++;
            }
        }
        CheckEqual("原因码：Ok ⟺ Result 非 null（9 格全一致）", consistent, cases.Length);

        /* ⑩ 一行包装的等价性：新旧两个 API 在**所有**分支上给出同一个答案
         *    （`TryApply` 改写成包装时最容易犯的错是漏传 `separatorPending`）。 */
        int sameAnswer = 0;
        foreach (var c in cases)
        {
            if (Equals(
                    SnippetInlineExpand.TryApply(c.Text, c.Snippets, c.Opt, c.Pending),
                    SnippetInlineExpand.TryApplyDetailed(c.Text, c.Snippets, c.Opt, c.Pending).Result))
            {
                sameAnswer++;
            }
        }
        CheckEqual("原因码：TryApply == TryApplyDetailed().Result（9 格）", sameAnswer, cases.Length);

        /* ⑪ 码位打印（`CLP_QBTEXT=2` 那份事件流全靠它）。
         *    全角 `；` = U+FF1B、半角 `;` = U+003B —— 这两行日志在纸上几乎看不出区别，
         *    而它们走的是完全不同的判据。这一格钉住"打出来的是码位、不是字符本身"。 */
        CheckEqual("码位：null → 空串", UI.Windows.QbarWindow.CodePoints(null, 8), "");
        CheckEqual("码位：空串 → 空串", UI.Windows.QbarWindow.CodePoints("", 8), "");
        CheckEqual("码位：全角分号按 U+FF1B 打（不是 U+003B）",
            UI.Windows.QbarWindow.CodePoints("；ipdv", 8), "U+FF1B U+0069 U+0070 U+0064 U+0076");
        CheckEqual("码位：半角分号按 U+003B 打",
            UI.Windows.QbarWindow.CodePoints(";ipdv", 8), "U+003B U+0069 U+0070 U+0064 U+0076");
        CheckEqual("码位：只取尾部（tail=2 时前面被截掉）",
            UI.Windows.QbarWindow.CodePoints("；ipdv", 2), "U+0064 U+0076");
        CheckEqual("码位：文本比 tail 短时全给",
            UI.Windows.QbarWindow.CodePoints("ab", 8), "U+0061 U+0062");
        CheckEqual("码位：tail ≤ 0 → 空串（不许把整段文本倒进日志）",
            UI.Windows.QbarWindow.CodePoints("abcd", 0), "");

        /* ⑫ `CLP_QBTEXT` 的档位。抽成纯函数就是为了这一格：
         *    "2 被当成 1"完全看不出来（日志照样有，只是少了整条事件流）。 */
        CheckEqual("开关档位：\"2\" → 2（全量事件流）", UI.Windows.QbarWindow.ParseQbarTextDebug("2"), 2);
        CheckEqual("开关档位：\"1\" → 1（原来那一档）", UI.Windows.QbarWindow.ParseQbarTextDebug("1"), 1);
        CheckEqual("开关档位：未设置 → 0", UI.Windows.QbarWindow.ParseQbarTextDebug(null), 0);
        CheckEqual("开关档位：\"0\" → 0", UI.Windows.QbarWindow.ParseQbarTextDebug("0"), 0);
        CheckEqual("开关档位：乱填的值 → 0（手写错的开关不该放大日志量）",
            UI.Windows.QbarWindow.ParseQbarTextDebug("true"), 0);
    }
}
