using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using InputPlus.Core;
using InputPlus.Core.Actions;
using InputPlus.Core.Bar;
using InputPlus.Core.Settings;
using InputPlus.UI.Windows;

namespace InputPlus;

/// <summary>
/// 自检：网格页独立弹层 + 行列/尺寸可配（T03）。
///
/// <para>
/// 这一组盯的是四件**用户能看见**的事，任何一件错了都不是"内部实现不同"：
/// <list type="number">
///   <item><b>老用户一个像素都不该变</b> —— 五个布局字段全 0 时，算列数走的必须是
///         今天那一行 <c>PanelChunker.ColumnsFor(innerWidth)</c>（连入参都不许多传）；</item>
///   <item><b>10 条 4 列 = 3 行、最后一行 2 格、不留空洞</b> —— 摆歪一格是肉眼可见的；</item>
///   <item><b>网格页能放 <c>c:</c> 和 <c>g:</c></b> —— 否则 T04 做出来的自建引擎/直达
///         上得了横条、上不了网格页，等于白做；</item>
///   <item><b>独立弹层不 acquire 横条抑制位</b> —— 判错的后果是横条永久不收起，
///         而且现场没有任何异常可看。</item>
/// </list>
/// </para>
///
/// 全部离线：不建窗口、不读真实 settings.json、不落盘、不弹窗。
/// </summary>
public static partial class SelfTest
{
    /// <summary>
    /// 验收 ②：五字段全 0 时"格子布局与今天**同一条代码路径**"。
    ///
    /// 这条不是"看起来一样"，是两条硬证据：
    /// <list type="number">
    ///   <item>结算出来的列数**逐值等于** <c>PanelChunker.ColumnsFor(width)</c>；</item>
    ///   <item>真正喂给 <c>ColumnsFor</c> 的两个入参**逐字节等于**那两个令牌常量，
    ///         并且 <c>ColumnsFor(w)</c> 与 <c>ColumnsFor(w, 令牌, 令牌)</c> 同值 ——
    ///         也就是"不传参数"与"传默认值"本来就是同一个调用。</item>
    /// </list>
    /// </summary>
    private static void TestGridPageLayoutClassic()
    {
        double[] widths = { 528, 688, 100, 240, 1200, 0, double.NaN };

        foreach (double width in widths)
        {
            GridPageMetrics m = GridPageLayout.Measure(780, width);

            CheckEqual("布局·全 0：宽 " + Describe(width) + " 的列数与今天一致",
                m.Columns, PanelChunker.ColumnsFor(width));

            Check("布局·全 0：宽 " + Describe(width) + " 的 minCellWidth 逐字节等于令牌",
                SameBits(m.MinCellWidth, BarTokens.Cell.MinWidth),
                m.MinCellWidth.ToString("R"));
            Check("布局·全 0：宽 " + Describe(width) + " 的 gap 逐字节等于令牌",
                SameBits(m.Gap, BarTokens.Cell.Gap),
                m.Gap.ToString("R"));

            Check("布局·全 0：格高就是 32", SameBits(m.CellHeight, BarTokens.Cell.Height),
                m.CellHeight.ToString("R"));
            Check("布局·全 0：行高 = 格高 + 间距（与 BarTokens.Row 同值）",
                SameBits(m.RowHeight, BarTokens.Row.Height), m.RowHeight.ToString("R"));
            CheckEqual("布局·全 0：圆角是 0（交给主题）", m.Corner, 0.0);
            Check("布局·全 0：结算结果被认成「今天的行为」", m.IsClassic, m.ToString());
        }

        /* 最硬的一条：1 参重载 == 3 参重载（默认值就是那两个令牌）。
         * 有了它，"GridPageLayout 传默认值"与"原来不传"在语义上是**同一个调用**，
         * 而不是"我抄对了两个数"。 */
        foreach (double width in new[] { 528.0, 688.0, 100.0, 240.0 })
        {
            CheckEqual("布局·全 0：宽 " + Describe(width) + " 的默认参数就是两个令牌值",
                PanelChunker.ColumnsFor(width),
                PanelChunker.ColumnsFor(width, BarTokens.Cell.MinWidth, BarTokens.Cell.Gap));
        }

        /* 只调格子高 / 间距时，仍然走 ColumnsFor，只是把两个数透过去 ——
         * 不许在 GridPageLayout 里另写一套 floor((w+gap)/(min+gap))。 */
        GridPageMetrics sized = GridPageLayout.Measure(20, 528, cellSize: 48, gap: 10);
        CheckEqual("布局·只改格高：列数等于 ColumnsFor(528, 48, 10)",
            sized.Columns, PanelChunker.ColumnsFor(528, 48, 10));
        CheckEqual("布局·只改格高：格高跟着走", sized.CellHeight, 48.0);
        CheckEqual("布局·只改格高：间距跟着走", sized.Gap, 10.0);
    }

    /// <summary>
    /// 验收 ③：<c>Items.Count = 10, Cols = 4</c> → 3 行、最后一行 2 格、**不留空洞**。
    ///
    /// "不留空洞"是逐格核的：把每个 (行, 列) 收进一个集合，
    /// 要求 (a) 没有重复、(b) 第 r 行的格数恰好是 <c>min(列数, 剩余条数)</c>、
    /// (c) 每格的右边界不超出一屏可用宽。
    /// </summary>
    private static void TestGridPageLayoutGrid()
    {
        const double width = 528;
        const int count = 10;

        GridPageMetrics m = GridPageLayout.Measure(count, width, cols: 4);
        CheckEqual("格子：10 条 4 列 → 4 列", m.Columns, 4);
        CheckEqual("格子：10 条 4 列 → 3 行", m.Rows, 3);

        List<GridCellRect> cells = GridPageLayout.Build(m, count);
        CheckEqual("格子：摊出来正好 10 个矩形", cells.Count, count);

        var seen = new HashSet<(int Row, int Col)>();
        foreach (GridCellRect cell in cells)
        {
            Check("格子：(" + cell.Row + "," + cell.Col + ") 没有重复", seen.Add((cell.Row, cell.Col)), cell.ToString());
        }

        /* 逐行的格数：4 / 4 / 2。这一条就是"最后一行 2 格"的机器判据。 */
        for (int row = 0; row < 3; row++)
        {
            int inRow = cells.Count(c => c.Row == row);
            int expect = Math.Min(4, count - row * 4);
            CheckEqual("格子：第 " + row + " 行有 " + expect + " 格", inRow, expect);
        }

        CheckEqual("格子：最后一格落在第 2 行第 1 列", cells[count - 1].Row * 10 + cells[count - 1].Col, 21);

        /* 几何：同一行里第 n 格的左边 = n × (格宽 + 间距)；同一列里上下差 = 格高 + 间距。 */
        double stepX = m.CellWidth + m.Gap;
        double stepY = m.CellHeight + m.Gap;
        Check("格子：第 2 格左边 = 格宽 + 间距", SameBits(cells[1].X, stepX), cells[1].X.ToString("R"));
        Check("格子：第 2 行第 1 格的上边 = 格高 + 间距", SameBits(cells[4].Y, stepY), cells[4].Y.ToString("R"));
        Check("格子：第 2 行第 1 格从最左边起", SameBits(cells[4].X, 0.0), cells[4].X.ToString("R"));

        double right = cells.Max(c => c.Right);
        Check("格子：最右一格不超出一屏可用宽（" + right.ToString("0.##") + " ≤ " + width + "）",
            right <= width + 1e-6, right.ToString("R"));

        /* 按行数反推列数："我要 2 行，每行几颗你自己算"。 */
        GridPageMetrics two = GridPageLayout.Measure(count, width, rows: 2);
        CheckEqual("格子：10 条 2 行 → 5 列", two.Columns, 5);
        CheckEqual("格子：10 条 2 行 → 正好 2 行", two.Rows, 2);

        GridPageMetrics three = GridPageLayout.Measure(count, width, rows: 3);
        CheckEqual("格子：10 条 3 行 → 4 列（向上取整，不是 3 列 4 行）", three.Columns, 4);
        CheckEqual("格子：10 条 3 行 → 正好 3 行", three.Rows, 3);

        /* 列数优先于行数：两个都写的时候按列数走。 */
        GridPageMetrics both = GridPageLayout.Measure(count, width, cols: 2, rows: 9);
        CheckEqual("格子：列数与行数都写时按列数走", both.Columns, 2);
        CheckEqual("格子：10 条 2 列 → 5 行", both.Rows, 5);

        /* 0 条不许炸、也不许造出一行空行（空行会在列表里留一条看不见的高度）。 */
        CheckEqual("格子：0 条 → 0 行", GridPageLayout.Measure(0, width, cols: 4).Rows, 0);
        CheckEqual("格子：0 条 → 0 个矩形", GridPageLayout.Build(0, width, cols: 4).Count, 0);

        /* 上限：手改 json 塞 99 列不该造出"看不清的格子海"。 */
        CheckEqual("格子：列数夹到 12", GridPageLayout.Measure(200, width, cols: 99).Columns, 12);
        CheckEqual("格子：行数请求也夹到 12（列数上限优先，行数按它反推）",
            GridPageLayout.Measure(200, width, rows: 12).Rows, 17);
    }

    /// <summary>
    /// 验收 ⑤ 的底座：<see cref="GridPage.Clone"/> 必须带上五个新字段，
    /// 老配置（五个键全缺）读出来必须是 0，手改坏的值得被夹住。
    /// </summary>
    private static void TestGridPageClone()
    {
        var page = new GridPage
        {
            Name = "写作",
            Items = { "百度" },
            Cols = 4,
            Rows = 2,
            CellSize = 48,
            Gap = 10,
            Corner = 8,
        };

        GridPage copy = page.Clone();
        CheckEqual("深拷贝：Cols 带过去", copy.Cols, 4);
        CheckEqual("深拷贝：Rows 带过去", copy.Rows, 2);
        CheckEqual("深拷贝：CellSize 带过去", copy.CellSize, 48);
        CheckEqual("深拷贝：Gap 带过去", copy.Gap, 10);
        CheckEqual("深拷贝：Corner 带过去", copy.Corner, 8);
        CheckEqual("深拷贝：Items 是**新实例**", ReferenceEquals(copy.Items, page.Items), false);

        copy.Cols = 6;
        copy.Items.Add("Google");
        CheckEqual("深拷贝：改副本不影响原件的 Cols", page.Cols, 4);
        CheckEqual("深拷贝：改副本不影响原件的 Items", page.Items.Count, 1);

        /* 清洗：负数 / 超界夹进合法区间，0 保持 0（= 今天的行为）。 */
        var dirty = new GridPage { Name = "坏页", Cols = 999, Rows = -3, CellSize = 9999, Gap = -1, Corner = 999 };
        dirty.SanitizeLayout();
        CheckEqual("清洗：列数夹到 12", dirty.Cols, 12);
        CheckEqual("清洗：负行数变 0（不是 1）", dirty.Rows, 0);
        CheckEqual("清洗：格高夹到 120", dirty.CellSize, 120);
        CheckEqual("清洗：负间距变 0", dirty.Gap, 0);
        CheckEqual("清洗：圆角夹到 32", dirty.Corner, 32);

        var clean = new GridPage { Name = "干净页" };
        clean.SanitizeLayout();
        Check("清洗：五个 0 原样保留（老配置的映射是恒等）",
            clean.Cols == 0 && clean.Rows == 0 && clean.CellSize == 0 && clean.Gap == 0 && clean.Corner == 0,
            clean.Cols + "/" + clean.Rows + "/" + clean.CellSize + "/" + clean.Gap + "/" + clean.Corner);

        /* 老配置：**五个键根本不存在**。反序列化之后必须是全 0，且布局与今天一致。 */
        const string oldJson =
            "{\"GridPages\":[{\"Name\":\"老页\",\"Items\":[\"百度\",\"Google\"]}],\"GridDefault\":\"老页\"}";
        BarSettings? old = JsonSerializer.Deserialize<BarSettings>(oldJson, SettingsStore.JsonOptions);
        Check("老配置：反序列化成功", old != null, "(null)");
        if (old == null) return;

        old.EnsureDefaults();
        GridPage? legacy = GridPageResolver.Find(old, "老页");
        Check("老配置：页还在", legacy != null, "(没找到)");
        if (legacy == null) return;

        Check("老配置：五个布局字段全是 0",
            legacy.Cols == 0 && legacy.Rows == 0 && legacy.CellSize == 0 && legacy.Gap == 0 && legacy.Corner == 0,
            legacy.Cols + "/" + legacy.Rows + "/" + legacy.CellSize + "/" + legacy.Gap + "/" + legacy.Corner);
        CheckEqual("老配置：条目没被洗掉", legacy.Items.Count, 2);

        GridPageMetrics legacyMetrics = GridPageLayout.Measure(legacy.Items.Count, 528, legacy.Cols, legacy.Rows,
                                                               legacy.CellSize, legacy.Gap, legacy.Corner);
        CheckEqual("老配置：布局与今天同一条路（列数）", legacyMetrics.Columns, PanelChunker.ColumnsFor(528));
        Check("老配置：布局与今天同一条路（结算被认成 classic）", legacyMetrics.IsClassic, legacyMetrics.ToString());

        /* 整份配置的深拷贝（设置页"取消"走 JSON 往返）：五个字段必须活着回来。 */
        var bar = new BarSettings();
        bar.GridPages.Add(new GridPage { Name = "写作", Cols = 3, Rows = 2, CellSize = 40, Gap = 6, Corner = 4 });
        bar.GridDefault = "写作";
        BarSettings snapshot = bar.Clone();
        GridPage? cloned = GridPageResolver.Find(snapshot, "写作");
        Check("整份深拷贝：页还在", cloned != null, "(没找到)");
        if (cloned != null)
        {
            Check("整份深拷贝：五个布局字段都在",
                cloned.Cols == 3 && cloned.Rows == 2 && cloned.CellSize == 40
                && cloned.Gap == 6 && cloned.Corner == 4,
                cloned.Cols + "/" + cloned.Rows + "/" + cloned.CellSize + "/" + cloned.Gap + "/" + cloned.Corner);
        }
    }

    /// <summary>
    /// 验收 ④ 的数据侧：网格页里能放一条 <c>c:</c> 和一条 <c>g:</c>，
    /// 解析出来是**能执行的那两种条目**（search / goto），并且存盘读回来还在。
    ///
    /// 这一条是 T04 与 T03 的接缝：自建引擎与直达能上横条（T04），
    /// 但网格页的成员判定原来是 <c>names.Contains(item.Name)</c> —— 拿显示名比 token，
    /// 永远不相等。不改成按 token 比，用户在网格页里永远加不进自己建的格子。
    /// </summary>
    private static void TestGridPageTokens()
    {
        var bar = new BarSettings();
        bar.CustomEngines.Add(new EngineDef
        {
            Id = "c:gridsearch",
            Name = "网格搜索",
            Kind = "search",
            Url = "https://e.com/?q=%s",
            Category = "自定义",
        });
        bar.GoEntries.Add(new GoEntry
        {
            Id = "g:abc12345",
            Type = "url",
            Target = "https://e.com/",
            Name = "示例站点",
        });
        bar.GridPages.Add(new GridPage
        {
            Name = "混合",
            Items = { "百度", "c:gridsearch", "g:abc12345" },
        });
        bar.GridDefault = "混合";
        bar.EnsureDefaults();

        GridPage? page = GridPageResolver.Find(bar, "混合");
        Check("网格页：页还在", page != null, "(没找到)");
        if (page == null) return;

        CheckEqual("网格页：三条 token 一条没丢", page.Items.Count, 3);

        List<BarEngineItem> items = BarEntries.Resolve(page.Items, bar);
        CheckEqual("网格页：三条都解析得出来", items.Count, 3);
        if (items.Count < 3) return;

        CheckEqual("网格页：自建那条的 Kind 是 search", items[1].Kind, "search");
        Check("网格页：自建那条能执行（不是灰的）", items[1].CanRun, items[1].Name);
        CheckEqual("网格页：自建那条的 token 就是它的 Id", BarEntries.TokenOf(items[1]), "c:gridsearch");

        CheckEqual("网格页：直达那条的 Kind 是 goto", items[2].Kind, "goto");
        Check("网格页：直达那条能执行", items[2].CanRun, items[2].Name);
        CheckEqual("网格页：直达那条的 token 就是它的 Id", BarEntries.TokenOf(items[2]), "g:abc12345");

        /* 成员判定：**按 token 比**。这一条直接钉住"用显示名比永远不相等"那个 bug。 */
        Check("网格页：按 token 判成员命中自建那条", page.Items.Contains(BarEntries.TokenOf(items[1])));
        Check("网格页：按显示名判成员**不会**命中自建那条（说明必须按 token）",
            !page.Items.Contains(items[1].Name), items[1].Name);

        /* 存盘 → 读回来：token 原样保留，仍解析得出三条。 */
        string json = JsonSerializer.Serialize(bar, SettingsStore.JsonOptions);
        BarSettings? back = JsonSerializer.Deserialize<BarSettings>(json, SettingsStore.JsonOptions);
        Check("网格页：存盘后读回来成功", back != null, "(null)");
        if (back == null) return;

        back.EnsureDefaults();
        GridPage? reloaded = GridPageResolver.Find(back, "混合");
        Check("网格页：读回来页还在", reloaded != null, "(没找到)");
        if (reloaded == null) return;

        CheckEqual("网格页：读回来 token 顺序一个字没变",
            string.Join("|", reloaded.Items), "百度|c:gridsearch|g:abc12345");
        CheckEqual("网格页：读回来仍解析成 3 条", BarEntries.Resolve(reloaded.Items, back).Count, 3);

        /* 悬空 token 不许让整页炸掉：解析时跳过、保留在配置里（老配置兼容面）。 */
        reloaded.Items.Add("c:已经删掉的引擎");
        CheckEqual("网格页：悬空 token 被跳过而不是抛", BarEntries.Resolve(reloaded.Items, back).Count, 3);
        CheckEqual("网格页：悬空 token 仍留在配置里", reloaded.Items.Count, 4);
    }

    /// <summary>
    /// 验收 ①（能验的那一半）：独立弹层的三条判据 + 动作注册。
    ///
    /// 窗口本身要 <c>AppHost</c> 才能构造（自检里没有），所以这里验的是
    /// **窗口据以决策的那三个值**，而不是"窗口真的开出来了"：
    /// <list type="number">
    ///   <item><see cref="GridLaunch.FromBar"/> 才 hold 横条；</item>
    ///   <item><see cref="GridLaunch.AtCursor"/> 不 hold（判错的后果是横条永久钉住）；</item>
    ///   <item><see cref="GridLaunch.ForPage"/> 记住要看哪一页（预览靠它）；</item>
    ///   <item><c>gridPage</c> 动作注册了，而且按下时真的发出"打开网格页"的请求。</item>
    /// </list>
    /// </summary>
    private static void TestGridPageLaunch()
    {
        Check("独立弹层：从横条打开时 hold 横条", GridLaunch.FromBar.HoldsBar, "false");
        Check("独立弹层：从动作打开时**不** hold 横条", !GridLaunch.AtCursor.HoldsBar, "true");
        Check("独立弹层：从横条打开不是 standalone", !GridLaunch.FromBar.Standalone, "true");
        Check("独立弹层：从动作打开是 standalone", GridLaunch.AtCursor.Standalone, "false");

        GridLaunch preview = GridLaunch.ForPage("写作");
        CheckEqual("独立弹层：预览记住要看哪一页", preview.Page ?? "", "写作");
        Check("独立弹层：预览也是 standalone（贴鼠标、不碰横条）", preview.Standalone, "false");
        CheckEqual("独立弹层：预览没指定页时是空", GridLaunch.ForPage(null).Page ?? "", "");

        /* 动作注册：用户能在「按键映射」里找到它，而且它走的是既有动作注册表
         * （不是又一颗跟 Caps 状态机抢的全局钩子）。 */
        var settings = DefaultSettings.Create();
        var ctx = new ActionContext
        {
            Settings = () => settings,
            Clipboard = new ClipboardService(),
            Windows = new WindowActions(),
            WindowBindings = new WindowBindingService(),
            Mouse = new MouseService(),
            Notify = _ => { },
        };

        int fired = 0;
        ctx.ShowGridPageRequested += () => fired++;

        ActionCatalog cat = ActionCatalog.Create(ctx);
        ActionInfo? info = cat.Get("gridPage");
        Check("动作：gridPage 注册了", info != null, "(没找到)");
        Check("动作：gridPage 不是隐藏项（用户选得到）", info == null || !info.Hidden, "hidden");
        Check("动作：gridPage 有中文标题", info != null && info.Title.Length > 0, info?.Title ?? "");
        CheckEqual("动作：gridPage 的分类与 qbar 同一类", info?.Category ?? "", "基础");

        Check("动作：Invoke(gridPage) 返回成功", cat.Invoke("gridPage", ""));
        CheckEqual("动作：Invoke(gridPage) 真的发出了打开请求", fired, 1);
    }

    /// <summary>两个 double 的**二进制**是否完全一致（"逐字节相同"的判据）。</summary>
    private static bool SameBits(double a, double b)
        => BitConverter.DoubleToInt64Bits(a) == BitConverter.DoubleToInt64Bits(b);

    /// <summary>把宽度写成日志里看得懂的样子（NaN 要单独说，不然是 "NaN" 四个字母）。</summary>
    private static string Describe(double width)
        => double.IsNaN(width) ? "NaN" : width.ToString("0.##");
}
