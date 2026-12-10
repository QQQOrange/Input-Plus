using System;
using System.Collections.Generic;

using InputPlus.Core;
using InputPlus.Core.Bar;
using InputPlus.UI.Controls;
using InputPlus.UI.Windows;

namespace InputPlus;

/// <summary>
/// 自检：「更多引擎」面板（v1.8.16）的**纯逻辑**那半边。
///
/// 五条用例对应设计 §6.1，全部离线可证、不建窗口、不读盘、不联网：
/// <list type="bullet">
///   <item><see cref="TestBarPanelGroupMap"/>：27 分类 → 四大类的映射与计数（683/68/26/3，23/3/1/27）；</item>
///   <item><see cref="TestBarPanelSearchCoversAll"/>：搜索范围 = 780 条（红线 5「不得靠少显示条目达标」）；</item>
///   <item><see cref="TestBarPanelRecentShared"/>：`BarRecent.For` 是横条右键与面板共用的唯一投影；</item>
///   <item><see cref="TestBarHoldCounter"/>：计数式抑制位的下限与配对；</item>
///   <item><see cref="TestBarPanelChunker"/>：列数算式与切行守恒。</item>
/// </list>
///
/// 真正"弹出来长什么样"由 <c>--bar-grid-shot</c> 那张图负责 —— 自检里建窗口会在
/// 无人值守环境下弹出一块浮层，那是污染而不是验证（与 <c>SelfTest.Bar.cs</c> 同一口径）。
/// </summary>
public static partial class SelfTest
{
    /// <summary>
    /// 行高契约：<c>Row.Height == Cell.Height + Cell.Gap</c>。
    ///
    /// <para>
    /// v1.8.16 第三轮把行容器从 <c>ItemsControl + UniformGrid</c> 换成了
    /// <see cref="InputPlus.UI.Controls.CellRowHost"/>，后者在
    /// <c>MeasureOverride</c> 里**直接返回** <c>BarTokens.Row.Height</c>，
    /// 不再去量四颗格子的实际高。这样虚拟化算偏移时不必实例化行内容 ——
    /// 是"敲第一个字符从 88ms 降到 44ms"的那一半收益。
    /// </para>
    /// <para>
    /// 代价是这条等式从"量出来的结果"变成了"必须成立的约定"：
    /// 谁把 <c>Cell.Height</c> 调大而忘了 <c>Row.Height</c>，格子就会溢出到下一行；
    /// 反过来会多出一条 4px 的缝。两种症状都出现在界面上，**不在编译期**，
    /// 所以这里把它钉成断言。附带钉住"间距不能是负的 / 行高不能小于格高"。
    /// </para>
    /// </summary>
    private static void TestBarPanelRowHeight()
    {
        CheckEqual("格高（Bar.Cell.Height）", (int)BarTokens.Cell.Height, 32);
        CheckEqual("格子间距（Bar.Cell.Gap）", (int)BarTokens.Cell.Gap, 4);
        CheckEqual("行高（Bar.Row.Height）", (int)BarTokens.Row.Height, 36);

        /* 这才是契约本身：用算式比，而不是比两个写死的数 ——
         * 将来允许有人同时调格高与行高，只要等式还成立就不该红。 */
        CheckEqual("行高 == 格高 + 间距", BarTokens.Row.Height,
                   BarTokens.Cell.Height + BarTokens.Cell.Gap);
        Check("行高不低于格高", BarTokens.Row.Height >= BarTokens.Cell.Height,
              "行高 " + BarTokens.Row.Height + " < 格高 " + BarTokens.Cell.Height + "：格子会被裁掉");
        Check("间距非负", BarTokens.Cell.Gap >= 0, "间距 " + BarTokens.Cell.Gap);

        /* 一行的高度也必须能整块装进身体区（否则最后一行的下沿永远被切掉半颗）。
         * 这不是等宽约束，是"不要在常见窗口尺寸下露出一条半行"的最低要求。 */
        Check("身体区至少能放 5 行", BarTokens.Panel.BodyHeight >= BarTokens.Row.Height * 5,
              "身体 " + BarTokens.Panel.BodyHeight + " / 行高 " + BarTokens.Row.Height);
    }

    /// <summary>
    /// 27 个分类 → 四大类。数字是 PRD §4.1 核对过的**验收口径**：
    /// 683 / 68 / 26 与 23 / 3 / 1，合计 777 与 27。
    ///
    /// 这条一旦红，最可能的原因是 `bar-engines.json` 被重转过、
    /// 而 <see cref="BarGroups.Map"/> 没跟着复核 —— 那正是我们要的：
    /// 与其在界面上表现为"少了几条"，不如在自检里表现为"数据变了，请复核映射表"。
    /// </summary>
    private static void TestBarPanelGroupMap()
    {
        (int web, int app, int hotkey, int action, int unknown) = BarGroups.Counts();

        CheckEqual("面板网页类条数", web, 683);
        CheckEqual("面板软件类条数", app, 68);
        CheckEqual("面板快捷键条数", hotkey, 26);
        CheckEqual("面板动作条数", action, 3);

        /* Unknown 只应出现在数据出错时。它是 0 的时候界面上"什么都没有缺"是**可证**的；
         * 一旦变成 1，就会有一条引擎只在「全部」视图里以一个奇怪的分组出现 ——
         * 用户根本不会想到去数那个分组。 */
        CheckEqual("面板未知类条数", unknown, 0);

        CheckEqual("四类合计（含动作）", web + app + hotkey + action, 780);
        CheckEqual("777 条合计（不含动作）", web + app + hotkey, 777);

        (int catWeb, int catApp, int catHotkey) = BarGroups.CategoryCounts();
        CheckEqual("网页分类数", catWeb, 23);
        CheckEqual("软件分类数", catApp, 3);
        CheckEqual("快捷键分类数", catHotkey, 1);
        CheckEqual("分类合计", catWeb + catApp + catHotkey, 27);

        CheckEqual("大类的映射表条目数", BarGroups.Map.Count, 27);

        /* 每个真实分类标题都必须在表里 —— 漏一个的症状是"这个分类下的引擎
         * 全部跑进 Unknown，从而只在「全部」里出现"，而界面上完全看不出少了谁。 */
        int missing = 0;
        foreach (BarCategory category in BarCatalog.Categories)
        {
            if (!BarGroups.Map.ContainsKey(category.Title)) missing++;
        }
        CheckEqual("每个分类标题都有大类", missing, 0);

        /* 每一类的分类标题数必须与 CategoryCounts 对上：两个方法共用同一条判据
         * （跳过空分类），一旦分叉就会出现"胶囊上说 23 类，点进去只能数出 22 个标题"。 */
        CheckEqual("网页的分类标题数", BarGroups.CategoryTitles(BarEngineGroup.Web).Count, catWeb);
        CheckEqual("软件的分类标题数", BarGroups.CategoryTitles(BarEngineGroup.App).Count, catApp);
        CheckEqual("快捷键的分类标题数", BarGroups.CategoryTitles(BarEngineGroup.Hotkey).Count, catHotkey);
    }

    /// <summary>
    /// 搜索范围必须覆盖 <see cref="BarCatalog.Everything"/> 全部 780 条：
    /// 每条拿它自己的名字当 query，至少命中它自己。
    ///
    /// 为什么这条重要：面板是"平铺 + 搜索"，一旦某类条目搜不到，用户就再也
    /// 见不到它 —— 而"没显示"和"不存在"在他眼里是同一件事（PRD 红线 5）。
    /// 三个动作（文字识别 / 翻译 / 识图）不在 777 条里，所以单独再断一次。
    /// </summary>
    private static void TestBarPanelSearchCoversAll()
    {
        int total = 0;
        int missed = 0;
        foreach (BarEngineItem item in BarCatalog.Everything)
        {
            total++;
            var cell = new PanelCell(item, BarGroups.Of(item), false, true);
            if (!cell.Matches(item.Name)) missed++;
        }

        CheckEqual("面板可达的引擎条数", total, 780);
        CheckEqual("每条引擎都能搜到自己", missed, 0);

        int actions = 0;
        int actionsFound = 0;
        foreach (BarEngineItem item in BarCatalog.Actions)
        {
            actions++;
            var cell = new PanelCell(item, BarGroups.Of(item), false, true);
            if (cell.Matches(item.Name)) actionsFound++;
        }
        Check("面板里确实有动作类", actions > 0, actions.ToString());
        CheckEqual("动作三条也在搜索范围", actionsFound, actions);
    }

    /// <summary>
    /// 「最近使用」的唯一投影：横条右键与面板那一栏必须调同一个方法，于是
    /// "顺序一致 / 跳过坏名字 / 截断到 RecentMax" 三件事只剩一份实现。
    ///
    /// 断言按**行为**写（不是按"有没有 ReferenceEquals"），因为"同一实例"在
    /// 单元测试里造不出来 —— 能造出来的是"同一份输入得到同一串输出"，而那正是
    /// 用户能看到的差别。
    /// </summary>
    private static void TestBarPanelRecentShared()
    {
        Check("没有配置时最近使用为空", BarRecent.For(null).Count == 0);

        if (BarCatalog.All.Count < 2)
        {
            Check("目录里至少两条引擎（最近使用用例的前提）", false, BarCatalog.All.Count.ToString());
            return;
        }

        string first = BarCatalog.All[0].Name;
        string second = BarCatalog.All[1].Name;

        var bar = new BarSettings
        {
            /* 第三条是**不存在的名字**、第四条是**分隔线**：两者都必须被跳过而不是抛。
             * 配置里留着已经删掉的引擎名是真实会发生的（数据表换过一版就会这样）。 */
            Recent = new List<string> { first, second, "这个名字肯定不存在·自检", BarCatalog.SeparatorName },
            RecentMax = 6,
        };

        List<BarEngineItem> list = BarRecent.For(bar);
        CheckEqual("最近使用跳过坏名字与分隔线", list.Count, 2);
        Check("最近使用保持配置里的顺序", list.Count == 2 && list[0].Name == first && list[1].Name == second,
              string.Join(" / ", list.ConvertAll(i => i.Name)));

        /* 两次投影必须一模一样 —— 这就是"横条右键与面板是同一份数据"的可测形式。 */
        List<BarEngineItem> again = BarRecent.For(bar);
        bool same = again.Count == list.Count;
        for (int i = 0; same && i < list.Count; i++) same = again[i].Name == list[i].Name;
        Check("两次投影顺序完全一致", same);

        bar.RecentMax = 1;
        CheckEqual("RecentMax 截断生效", BarRecent.For(bar).Count, 1);

        /* 手改过的 RecentMax（0 或负数）不能被当成"上限 0 条"。 */
        bar.RecentMax = 0;
        Check("RecentMax 写坏时退回默认而不是清空", BarRecent.For(bar).Count > 0);
    }

    /// <summary>
    /// 计数式抑制位：两次 acquire 一次 release 仍然 held，多 release 不越界。
    ///
    /// 这一条护的是"横条永不收起"与"横条不该收起时收起了"两种现场都极难复现的 bug
    /// （设计 §3.7：bool 语义下四处调用互相踩，今天没炸纯粹因为 bool 幂等）。
    /// </summary>
    private static void TestBarHoldCounter()
    {
        var hold = new BarHoldCounter();
        Check("初始不 held", !hold.IsHeld && hold.Count == 0);

        hold.Acquire();
        hold.Acquire();
        Check("两次 acquire 后是 held", hold.IsHeld && hold.Count == 2, hold.Count.ToString());

        hold.Release();
        Check("释放一次仍然 held", hold.IsHeld && hold.Count == 1, hold.Count.ToString());

        hold.Release();
        Check("再释放回到不 held", !hold.IsHeld && hold.Count == 0, hold.Count.ToString());

        /* 多余的 release 必须夹在 0：负数会让下一次 acquire 后 still 0（= 永远不 held）。 */
        hold.Release();
        Check("多余释放不越界", hold.Count == 0 && !hold.IsHeld, hold.Count.ToString());

        hold.Acquire();
        Check("清零之后还能再 acquire", hold.IsHeld && hold.Count == 1, hold.Count.ToString());
    }

    /// <summary>
    /// 列数算式与切行守恒。三个实测值来自设计 §3.1.4（528 → 4、688 → 5），
    /// 780 条切 4 列正好 195 行（设计 §3.3.3 的行数）。
    /// </summary>
    private static void TestBarPanelChunker()
    {
        CheckEqual("528 宽 → 4 列", PanelChunker.ColumnsFor(528), 4);
        CheckEqual("688 宽 → 5 列", PanelChunker.ColumnsFor(688), 5);
        CheckEqual("100 宽 → 1 列（不退化成 0）", PanelChunker.ColumnsFor(100), 1);

        var items = new List<int>(780);
        for (int i = 0; i < 780; i++) items.Add(i);

        List<IReadOnlyList<int>> rows = PanelChunker.Chunk(items, 4);
        CheckEqual("780 条切 4 列 = 195 行", rows.Count, 195);
        CheckEqual("最后一行也是满的 4 项", rows[rows.Count - 1].Count, 4);

        int sum = 0;
        int widest = 0;
        foreach (IReadOnlyList<int> row in rows)
        {
            sum += row.Count;
            if (row.Count > widest) widest = row.Count;
        }
        CheckEqual("切行总数守恒", sum, 780);
        CheckEqual("没有一行超过列数", widest, 4);

        /* 空输入不能返回"一个空行"：那会在列表里留下一条看不见的高度，
         * 表现是"面板底部永远多出一点空白"。 */
        CheckEqual("空输入切出 0 行", PanelChunker.Chunk(new List<int>(), 4).Count, 0);
    }

    /// <summary>
    /// 面板尺寸记忆（<see cref="BarSettings.PanelWidth"/> / <see cref="BarSettings.PanelHeight"/>）。
    ///
    /// 这对字段在 v1.8.16 之前是**零覆盖**：1119 条断言里一条都没有。
    /// 它们的三条语义各自都会出错，而错法全部是"编译过、界面上看起来正常"：
    /// <list type="bullet">
    ///   <item><b>默认 0 = 没设过</b>：写成 <c>= 560</c> 之后，老用户第一次因为
    ///     别的原因存盘，配置文件里就凭空多出一行 <c>"panelWidth": 560</c> ——
    ///     "我从没拖过面板"这件事被永久固化，将来改默认宽度带不动这批人。</item>
    ///   <item><b>只夹非 0</b>：<c>EnsureDefaults</c> 里若写成
    ///     <c>Clamp(PanelWidth &lt;= 0 ? 560 : PanelWidth, ...)</c>，就等于替用户
    ///     做了决定 —— 而且立刻写进他的 settings.json。</item>
    ///   <item><b>Clone 带上两个字段</b>：这条兜底路径只在 JSON 往返失败时走，
    ///     漏一行的症状是"拖过面板、点一次取消，尺寸回退了"，极难归因。</item>
    /// </list>
    /// </summary>
    private static void TestBarPanelSizeMemory()
    {
        var fresh = new BarSettings();
        CheckEqual("面板宽默认 0（= 没设过）", fresh.PanelWidth, 0);
        CheckEqual("面板高默认 0（= 没设过）", fresh.PanelHeight, 0);

        /* EnsureDefaults 是"启动时必跑"的那一步。它跑完 0 必须还是 0 ——
         * 这一步把它改成 560 就等于每次启动都把默认值写进用户的脸。 */
        fresh.EnsureDefaults();
        CheckEqual("EnsureDefaults 之后仍然是 0（没设过就还是没设过）", fresh.PanelWidth, 0);
        CheckEqual("EnsureDefaults 之后高仍然是 0", fresh.PanelHeight, 0);

        int minW = (int)BarTokens.Panel.MinWidth;
        int minH = (int)BarTokens.Panel.MinHeight;

        /* 非 0 才夹：下界取 BarTokens 的 MinWidth/MinHeight，上界 4000。
         * 上界存在的理由是手改 json 塞 int.MaxValue 会让窗口创建抛"尺寸超出范围"。 */
        var tooSmall = new BarSettings { PanelWidth = 10, PanelHeight = 10 };
        tooSmall.EnsureDefaults();
        CheckEqual("面板宽小于下限被夹到 MinWidth", tooSmall.PanelWidth, minW);
        CheckEqual("面板高小于下限被夹到 MinHeight", tooSmall.PanelHeight, minH);

        var tooBig = new BarSettings { PanelWidth = 99999, PanelHeight = 99999 };
        tooBig.EnsureDefaults();
        CheckEqual("面板宽极大值被夹到 4000", tooBig.PanelWidth, 4000);
        CheckEqual("面板高极大值被夹到 4000", tooBig.PanelHeight, 4000);

        /* 合法值一个都不能动 —— 用户拖出来的尺寸就是他想要的尺寸。 */
        var good = new BarSettings { PanelWidth = 733, PanelHeight = 611 };
        good.EnsureDefaults();
        CheckEqual("合法宽度原样保留", good.PanelWidth, 733);
        CheckEqual("合法高度原样保留", good.PanelHeight, 611);

        /* Clone 走 JSON 往返；这两条断言护的是"序列化规则改了/字段名改了"，
         * 以及手写兜底路径漏字段。 */
        BarSettings copy = good.Clone();
        CheckEqual("Clone 带上面板宽", copy.PanelWidth, 733);
        CheckEqual("Clone 带上面板高", copy.PanelHeight, 611);
        Check("Clone 之后改副本不影响原件", Mutate(copy) && good.PanelWidth == 733);

        /* 负数是坏值（手改 json），不是"没设过"；夹到下限而不是回 0。 */
        var negative = new BarSettings { PanelWidth = -5, PanelHeight = -5 };
        negative.EnsureDefaults();
        CheckEqual("负数宽度夹到下限", negative.PanelWidth, minW);
        CheckEqual("负数高度夹到下限", negative.PanelHeight, minH);
    }

    /// <summary>把副本的尺寸改掉，用来证深拷贝（返回 true 表示确实改成了）。</summary>
    private static bool Mutate(BarSettings copy)
    {
        copy.PanelWidth = 1;
        copy.PanelHeight = 1;
        return copy.PanelWidth == 1;
    }

    /// <summary>
    /// 角标三色映射（P0-5 的可机械验证口径）。
    ///
    /// ## 为什么要在自检里再断一次"编译期已经保证"的事
    ///
    /// v1.8.16 第一版是靠 <c>GetProperty("BadgeKind")</c> 反射读的：把属性改名，
    /// 反射拿到 <c>null</c> → 静默退成空串 → 三种角标全部落到「搜」那一档的灰蓝色，
    /// 而编译 0 错误、自检 0 失败。现在取值改走 <see cref="IBarCellModel"/>（改名 =
    /// 编译错误），但**另外两件事仍然只有运行期能证**：
    ///
    ///   · 三个资源键真的**互不相同**（复制粘贴时把 KindOpenFg 写成 KindSearchFg，
    ///     编译完全过得去，肉眼在浅色主题下也几乎看不出）；
    ///   · 枚举 → 中文角标 / 机器可读码 / 资源键这三张表**没有串行**。
    /// </summary>
    private static void TestBarPanelCellKind()
    {
        string fs = BarCellKinds.ForegroundKey(BarCellKind.Search);
        string fo = BarCellKinds.ForegroundKey(BarCellKind.Open);
        string fh = BarCellKinds.ForegroundKey(BarCellKind.Hotkey);

        CheckEqual("搜的前景色键", fs, BarTokens.Keys.KindSearchFg);
        CheckEqual("开的前景色键", fo, BarTokens.Keys.KindOpenFg);
        CheckEqual("键的前景色键", fh, BarTokens.Keys.KindHotkeyFg);

        Check("三种前景色键两两不同", fs != fo && fo != fh && fs != fh, fs + " / " + fo + " / " + fh);

        string bs = BarCellKinds.BackgroundKey(BarCellKind.Search);
        string bo = BarCellKinds.BackgroundKey(BarCellKind.Open);
        string bh = BarCellKinds.BackgroundKey(BarCellKind.Hotkey);

        CheckEqual("搜的背景色键", bs, BarTokens.Keys.KindSearchBg);
        CheckEqual("开的背景色键", bo, BarTokens.Keys.KindOpenBg);
        CheckEqual("键的背景色键", bh, BarTokens.Keys.KindHotkeyBg);
        Check("三种背景色键两两不同", bs != bo && bo != bh && bs != bh, bs + " / " + bo + " / " + bh);

        /* 前景与背景必须成对指向同一种 kind：写反了的症状是"文字和底一样色"，
         * 在深色主题下直接看不见字。 */
        Check("前景 / 背景成对（搜）", fs.Replace("Fg", "Bg") == bs, fs + " vs " + bs);
        Check("前景 / 背景成对（开）", fo.Replace("Fg", "Bg") == bo, fo + " vs " + bo);
        Check("前景 / 背景成对（键）", fh.Replace("Fg", "Bg") == bh, fh + " vs " + bh);

        CheckEqual("Code(搜)", BarCellKinds.Code(BarCellKind.Search), "search");
        CheckEqual("Code(开)", BarCellKinds.Code(BarCellKind.Open), "open");
        CheckEqual("Code(键)", BarCellKinds.Code(BarCellKind.Hotkey), "hotkey");

        /* None 必须是**空串**而不是 "none"：模板里的 DataTrigger 拿 Value="" 判"没角标"，
         * 返回 "none" 会让三颗内置动作也画出一颗空角标底。 */
        CheckEqual("Code(无角标) 为空串", BarCellKinds.Code(BarCellKind.None), "");

        /* 越界值（将来加了新枚举成员又忘了补表）也必须是安全值，不是抛异常。 */
        var unknown = (BarCellKind)999;
        CheckEqual("未知 kind 回落搜前景", BarCellKinds.ForegroundKey(unknown), BarTokens.Keys.KindSearchFg);
        CheckEqual("未知 kind 回落空码", BarCellKinds.Code(unknown), "");

        /* ── 数据这一侧：三条真实引擎各自落到正确的 kind ── */
        Check("三种引擎的数据侧映射", CheckKindMapping(out string problem), problem);
    }

    /// <summary>
    /// 拿目录里真实的三种引擎验证 kind 映射（不是造假对象）。
    ///
    /// 返回 false 时 <paramref name="problem"/> 写明是哪一条不对 ——
    /// 只说"映射错了"等于没说，复核的人还得自己再跑一遍。
    /// </summary>
    /// <param name="problem">不对的那一条（对的时候是空串）。</param>
    /// <returns>全部正确时为 true。</returns>
    private static bool CheckKindMapping(out string problem)
    {
        problem = "";
        BarEngineItem? search = null;
        BarEngineItem? open = null;
        BarEngineItem? hotkey = null;
        BarEngineItem? action = null;

        foreach (BarEngineItem item in BarCatalog.Everything)
        {
            if (search == null && item.IsSearch) search = item;
            if (open == null && item.IsOpen) open = item;
            if (hotkey == null && item.IsHotkey) hotkey = item;
        }
        foreach (BarEngineItem item in BarCatalog.Actions)
        {
            if (!item.IsSearch && !item.IsOpen && !item.IsHotkey) { action = item; break; }
        }

        if (search == null || open == null || hotkey == null)
        {
            problem = "目录里缺某一类引擎（搜/开/键）";
            return false;
        }

        var cellSearch = new PanelCell(search, BarGroups.Of(search), false, true);
        var cellOpen = new PanelCell(open, BarGroups.Of(open), false, true);
        var cellHotkey = new PanelCell(hotkey, BarGroups.Of(hotkey), false, true);

        /* 编译期就成立、运行期再确认一次的那一条：PanelCell 走的是接口不是反射。 */
        Check("PanelCell 实现了 IBarCellModel（无反射读 kind）", cellSearch is IBarCellModel);

        if (cellSearch.Kind != BarCellKind.Search || cellOpen.Kind != BarCellKind.Open ||
            cellHotkey.Kind != BarCellKind.Hotkey)
        {
            problem = "Kind 映射不对：" + cellSearch.Kind + " / " + cellOpen.Kind + " / " + cellHotkey.Kind;
            return false;
        }

        /* 机器可读码是 XAML DataTrigger 唯一认的东西，必须与 Kind 同源。 */
        if (cellSearch.BadgeKind != "search" || cellOpen.BadgeKind != "open" || cellHotkey.BadgeKind != "hotkey")
        {
            problem = "BadgeKind 与 Kind 不同源：" + cellSearch.BadgeKind + " / " + cellOpen.BadgeKind + " / " + cellHotkey.BadgeKind;
            return false;
        }

        /* 中文角标：三种必须互不相同（都写成"搜"的话，用户分不出开和键）。 */
        if (cellSearch.Badge == cellOpen.Badge || cellOpen.Badge == cellHotkey.Badge ||
            cellSearch.Badge == cellHotkey.Badge)
        {
            problem = "三种中文角标有重复：" + cellSearch.Badge + " / " + cellOpen.Badge + " / " + cellHotkey.Badge;
            return false;
        }

        /* 三个内置动作不该有角标。 */
        if (action != null)
        {
            var cellAction = new PanelCell(action, BarGroups.Of(action), false, true);
            if (cellAction.Kind != BarCellKind.None || cellAction.Badge.Length != 0)
            {
                problem = "内置动作不该有角标：" + cellAction.Kind + " / " + cellAction.Badge;
                return false;
            }
        }

        return true;
    }

    /// <summary>
    /// 资源键穷举：凡是 <c>{StaticResource}</c> / <c>{DynamicResource}</c> 引用到的键，
    /// 必须在某个 XAML 的 <c>x:Key</c> 里定义过。
    ///
    /// ## 这条断言是为什么加上的
    ///
    /// v1.8.16 第二轮里 <c>SnippetRecoverWindow.xaml:30</c> 写了一个
    /// <c>{DynamicResource Brush.SurfaceSoft}</c>，而全项目**没有**这个键 ——
    /// 编译 0 错误、自检 0 失败、窗口能开，只是那块底是透明的。
    /// <c>{DynamicResource}</c> 的设计就是"找不到不报错、等解析时再算"，
    /// 所以它是最容易漏的一类死键。
    ///
    /// 同时把 <see cref="BarTokens.Keys"/> 里的 19 个常量逐个对一遍：
    /// C# 侧的键名是**字符串**，重命名资源时编译器不会提醒任何人。
    ///
    /// ## 为什么要读源码而不是读 BAML
    ///
    /// 运行期拿不到"引用了哪些键"（DynamicResource 是延迟解析的懒表达式），
    /// 编译产物里也读不出可用的引用清单。源码扫描是唯一能做到"穷举"的手段，
    /// 因此也是唯一能在 CI 里挡住第二处 <c>Brush.SurfaceSoft</c> 的手段。
    /// 源码不在（安装目录里跑）时按设计跳过，并在报告里留痕。
    /// </summary>
    private static void TestBarPanelResourceKeys()
    {
        string? root = FindRepoRoot();
        if (root == null)
        {
            Skip("资源键穷举", "没找到源码树（安装目录里跑自检时正常跳过）");
            return;
        }

        string srcDir = System.IO.Path.Combine(root, "src", "InputPlus");
        string[] files;
        try
        {
            files = System.IO.Directory.GetFiles(srcDir, "*.xaml", System.IO.SearchOption.AllDirectories);
        }
        catch (Exception ex)
        {
            CoreLog.Swallow(ex, "资源键穷举：列 XAML");
            Skip("资源键穷举", "XAML 目录读不到：" + ex.Message);
            return;
        }

        var defined = new HashSet<string>(StringComparer.Ordinal);
        var refs = new List<(string File, int Line, string Key)>();
        var cleaned = new Dictionary<string, string[]>(StringComparer.Ordinal);
        int scanned = 0;

        foreach (string full in files)
        {
            if (full.Contains(@"\bin\") || full.Contains(@"\obj\")) continue;
            string[] lines = StripXmlComments(full);
            cleaned[full] = lines;
            scanned++;

            for (int i = 0; i < lines.Length; i++)
            {
                foreach (System.Text.RegularExpressions.Match m in KeyDef.Matches(lines[i]))
                {
                    defined.Add(m.Groups[1].Value);
                }
            }
        }

        foreach (KeyValuePair<string, string[]> kv in cleaned)
        {
            for (int i = 0; i < kv.Value.Length; i++)
            {
                foreach (System.Text.RegularExpressions.Match m in KeyRef.Matches(kv.Value[i]))
                {
                    refs.Add((kv.Key, i + 1, m.Groups[1].Value));
                }
            }
        }

        Check("扫到了 XAML 文件", scanned > 0, scanned + " 个");
        Check("定义了资源键", defined.Count > 0, defined.Count + " 个");
        Check("有资源引用（否则这条断言等于没跑）", refs.Count > 0, refs.Count + " 处");

        var dangling = new List<string>();
        foreach ((string file, int line, string key) in refs)
        {
            if (!defined.Contains(key))
            {
                string rel = file.Substring(root.Length).TrimStart('\\').Replace('\\', '/');
                dangling.Add(rel + ":" + line + " → " + key);
            }
        }
        Check("没有悬空的资源键", dangling.Count == 0,
              dangling.Count == 0 ? null : string.Join(" | ", dangling.GetRange(0, Math.Min(6, dangling.Count))));

        /* C# 侧那 19 个键名常量：它们是字符串，重命名资源不会有人提醒。
         * 逐个对一遍，缺一个就在这里红。 */
        var missing = new List<string>();
        var keyFields = typeof(BarTokens.Keys).GetFields(
            System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Static);
        int constCount = 0;
        foreach (System.Reflection.FieldInfo f in keyFields)
        {
            if (!f.IsLiteral) continue;
            if (f.GetRawConstantValue() is not string name) continue;
            constCount++;
            if (!defined.Contains(name)) missing.Add(f.Name + " = " + name);
        }

        Check("BarTokens.Keys 有常量（反射读到了）", constCount > 0, constCount + " 个");
        Check("BarTokens.Keys 每个常量都有 x:Key 定义", missing.Count == 0,
              missing.Count == 0 ? null : string.Join(" | ", missing));
    }

    /// <summary><c>x:Key="..."</c> 的定义。</summary>
    private static readonly System.Text.RegularExpressions.Regex KeyDef =
        new(@"x:Key\s*=\s*""([^""]+)""", System.Text.RegularExpressions.RegexOptions.Compiled);

    /// <summary><c>{StaticResource X}</c> / <c>{DynamicResource X}</c> 的引用（只认键名，不认 <c>ResourceKey=</c> 那种长写法）。</summary>
    private static readonly System.Text.RegularExpressions.Regex KeyRef =
        new(@"\{(?:Static|Dynamic)Resource\s+([A-Za-z0-9._]+)\s*\}", System.Text.RegularExpressions.RegexOptions.Compiled);

    /// <summary>
    /// 把 <c>&lt;!-- ... --&gt;</c> 整段替换成等长空格（保留行号）。
    ///
    /// 不能删：注释里就写着"别这么写 <c>FontSize="数字"</c>"这样的反例，
    /// 也会写到 `{DynamicResource}` 的名字；删行会让报出来的行号和编辑器对不上。
    /// </summary>
    private static string[] StripXmlComments(string full)
    {
        string text;
        try { text = System.IO.File.ReadAllText(full); }
        catch (Exception ex)
        {
            CoreLog.Swallow(ex, "资源键穷举：读 " + full);
            return Array.Empty<string>();
        }

        var sb = new System.Text.StringBuilder(text);
        int i = 0;
        while (i + 3 < sb.Length)
        {
            if (sb[i] == '<' && sb[i + 1] == '!' && sb[i + 2] == '-' && sb[i + 3] == '-')
            {
                sb[i] = ' '; sb[i + 1] = ' '; sb[i + 2] = ' '; sb[i + 3] = ' ';
                i += 4;
                while (i + 2 < sb.Length)
                {
                    if (sb[i] == '-' && sb[i + 1] == '-' && sb[i + 2] == '>')
                    {
                        sb[i] = ' '; sb[i + 1] = ' '; sb[i + 2] = ' ';
                        i += 3;
                        break;
                    }
                    if (sb[i] != '\r' && sb[i] != '\n') sb[i] = ' ';
                    i++;
                }
                continue;
            }
            i++;
        }
        return sb.ToString().Split(new[] { "\r\n", "\n" }, StringSplitOptions.None);
    }

    /// <summary>
    /// 从 exe 所在目录往上找仓库根（认 <c>src\InputPlus\InputPlus.csproj</c>）。
    ///
    /// 只走 8 层：<c>src\InputPlus\bin\Debug\net10.0-windows\</c> 到根是 5 层，
    /// 留点余量；再往上找就不是这个项目了。
    /// </summary>
    private static string? FindRepoRoot()
    {
        try
        {
            string? dir = AppContext.BaseDirectory;
            for (int depth = 0; depth < 8 && !string.IsNullOrEmpty(dir); depth++)
            {
                string probe = System.IO.Path.Combine(dir, "src", "InputPlus", "InputPlus.csproj");
                if (System.IO.File.Exists(probe)) return dir;
                dir = System.IO.Path.GetDirectoryName(dir?.TrimEnd('\\', '/'));
            }
        }
        catch (Exception ex)
        {
            CoreLog.Swallow(ex, "资源键穷举：找仓库根");
        }
        return null;
    }
}
