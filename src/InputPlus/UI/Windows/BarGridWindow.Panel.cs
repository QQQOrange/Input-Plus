using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Threading;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;

using InputPlus.Core;
using InputPlus.Core.Bar;
using InputPlus.Core.Settings;
using InputPlus.UI.Controls;

namespace InputPlus.UI.Windows;

/// <summary>
/// 「更多引擎」面板（正确的那个页签）—— 建源、筛选、切行、图标泵接线、单击执行、右键加入。
///
/// ## 和「我的页」那一屏的关系
///
/// 同一个窗口的两个页签，共用搜索框、二维码、关闭、抓手（见 <c>BarGridWindow.xaml.cs</c>），
/// 身体区两个宿主互换：<c>BlockList</c>（本文件）与 <c>ItemList</c>（<c>BarGridWindow.Pages.cs</c>）。
/// 之所以坚持一个窗口而不是两个窗：搜索框/页签/尺寸记忆只该有一份。
///
/// ## 一屏 780 条为什么不卡
///
/// 唯一的秘密是"一行格子 = 一个 item"。<see cref="ListBox"/> 里挂的是
/// <see cref="PanelRowBlock"/>（195 个纯对象），视觉对象只有可见的十来行 ——
/// <c>VirtualizingStackPanel</c> 是 WPF 里唯一真虚拟化的 panel，而它只按 item 虚拟化。
/// 具体论证见设计 §3.1.3；这里只留结论：**不要**把格子直接铺进 <c>WrapPanel</c>。
///
/// ## 图标为什么是两段式
///
/// <see cref="PanelCell.Icon"/> 一开始全是 <c>null</c>，模板画字母徽标；
/// <see cref="BarIconPump"/> 每 16ms 解 6 张填回来。于是"面板可见"与"图标就绪"
/// 解耦 —— 首屏 ≤200ms 靠的是第一件事，不是第二件。
/// </summary>
public partial class BarGridWindow
{
    /// <summary>面板的两个页签。「我的页」只在 <c>GridPages</c> 非空时存在。</summary>
    private enum PanelTab
    {
        /// <summary>全部引擎（一屏图标平铺，QA 的做法）。</summary>
        All,

        /// <summary>我的页（v1.8.12 的竖列表，保留原样）。</summary>
        Pages,
    }

    // ── 状态 ──

    /// <summary>当前大类；<c>null</c> = 全部。<b>搜索不写它</b>（见设计 §3.5.2）。</summary>
    private BarEngineGroup? _activeGroup;

    /// <summary>当前一行放几颗。由 body 宽算出，窗口变宽时重切行。</summary>
    private int _columns = 1;

    /// <summary>
    /// 这一屏的布局结算（列数 / 格高 / 间距 / 圆角）。**唯一来源**是
    /// <see cref="GridPageLayout.Measure"/> —— 窗口里不许再算第二遍，
    /// 否则"预览 4 列、真弹出来 3 列"这种偏差会永远存在。
    /// </summary>
    private GridPageMetrics _metrics;

    /// <summary>
    /// 独立弹层看的"这一页的清单"：有页就是那一页，没页就退回横条那份
    /// （老用户没建过页，独立弹层至少该显示"我横条上有什么"）。
    /// </summary>
    private IReadOnlyList<string>? LauncherItems => _page != null ? _page.Items : Bar.Items;

    /// <summary>布局参数只对独立弹层生效；从横条打开的那条路保持五字段全 0。</summary>
    private GridPage? LayoutPage => _launch.Standalone ? _page : null;

    /// <summary>重新结算列数 / 格高 / 间距（<see cref="GridPageLayout"/> 是唯一算式）。</summary>
    private void RecalculateMetrics()
    {
        double width = Body.ActualWidth > 0
            ? Body.ActualWidth - BarTokens.Panel.ScrollGutter
            : Width - BarTokens.Panel.Padding * 2 - 2 - BarTokens.Panel.ScrollGutter;

        GridPage? page = LayoutPage;
        _metrics = GridPageLayout.Measure(
            _source.Count,
            width,
            page?.Cols ?? 0,
            page?.Rows ?? 0,
            page?.CellSize ?? 0,
            page?.Gap ?? 0,
            page?.Corner ?? 0);

        _columns = Math.Max(1, _metrics.Columns);
    }

    /// <summary>780 条（3 个动作 + 777），开窗建一次。</summary>
    private readonly List<PanelCell> _source = new();

    /// <summary>名字 → 格子。「最近使用」要复用同一批格子实例，图标与"在横条里"才不分叉。</summary>
    private readonly Dictionary<string, PanelCell> _byName = new(StringComparer.Ordinal);

    /// <summary>当前筛选结果。</summary>
    private readonly List<PanelCell> _view = new();

    /// <summary>列表里挂的块序列（标题 / 行 / 空态）。</summary>
    private List<PanelBlock> _blocks = new();

    /// <summary>
    /// <c>BlockList.ItemsSource</c> 被赋值的累计次数（含赋 <c>null</c>）。
    /// 只给基准的归因用：每次全套重挂都会把容器与格子全拆了重建。
    /// </summary>
    private int _itemsSourceSets;

    /// <summary>四颗胶囊按钮（"全部 / 网页 / 软件 / 快捷键"），与 <see cref="ApplyPillVisuals"/> 配对。</summary>
    private readonly List<(BarEngineGroup? Group, Button Button)> _pills = new();

    /// <summary>分批解码队列。关窗时 Dispose —— 不 Dispose 的话计时器会一直活着。</summary>
    private readonly BarIconPump _pump;

    /// <summary>缓存住 <c>BlockList</c> 内部那个 <see cref="ScrollViewer"/>（视觉树查找有成本，别每帧找）。</summary>
    private ScrollViewer? _scroll;

    /// <summary>窗口已关。<see cref="BarIconPump"/> 的回调要靠它及时收手。</summary>
    private bool _disposed;

    // ── 装配 ──

    /// <summary>
    /// 建源 + 建胶囊。**只做这两件事**：筛选与切行由 <see cref="ApplyPanelFilter"/> 负责，
    /// 拆开是因为"换胶囊 / 打字"要走后者，而每次走后者都重建 780 个对象纯属浪费。
    /// </summary>
    private void BuildPanel()
    {
        BuildPanelSource();
        BuildPills();
    }

    /// <summary>
    /// 把 <see cref="BarEntries.VisibleEngines"/> 变成格子。0 次读盘、0 次正则（性能预算 ① ≤5ms）。
    ///
    /// <para>
    /// 源从 <see cref="BarCatalog.Everything"/> 换成 <c>VisibleEngines</c>（T04c）：
    /// 面板是"右键把这一格加进横条"的唯一入口，而自建引擎与直达条目**不在**目录里 ——
    /// 不换源的话用户新建完了，在这里永远找不到它，只能在设置页里勾。
    /// </para>
    /// </summary>
    private void BuildPanelSource()
    {
        _source.Clear();
        _byName.Clear();

        bool hasText = HasText;

        /* 独立弹层（T03）：这一屏画的是**这一页**，不是全部引擎 ——
         * 它就是"网格页"这个功能本身。成员判定按 token（`c:` / `g:`），
         * 与横条、设置页同一个口径（<see cref="BarEntries.TokenOf"/>）。 */
        if (_launch.Standalone)
        {
            IReadOnlyList<string>? members = LauncherItems;
            foreach (BarEngineItem item in BarEntries.Resolve(members, Bar))
            {
                if (BarCatalog.IsSeparator(item)) continue;
                AddCell(item, hasText, members);
            }
            return;
        }

        foreach (BarEngineItem item in BarEntries.VisibleEngines(Bar))
        {
            if (BarCatalog.IsSeparator(item)) continue;
            AddCell(item, hasText, Bar.Items);
        }
    }

    /// <summary>建一颗格子并挂进 <see cref="_source"/>（两条建源路径共用的最后一步）。</summary>
    private void AddCell(BarEngineItem item, bool hasText, IReadOnlyList<string>? members)
    {
        BarEngineGroup group = BarGroups.Of(item);
        /* 判"在不在里面"必须用 **token**（<c>c:slug</c> / <c>g:xxxx</c>），
         * 用显示名的话自建引擎永远是"不在"，右键加进去的是一个中文名 ——
         * 下一次解析找不到它，症状是"我加了，但点上去没反应"。 */
        string token = BarEntries.TokenOf(item);
        var cell = new PanelCell(item, group, ContainsToken(members, token), hasText);
        _source.Add(cell);

        /* 同名条目在数据表里理论上不该有，但真出现了也不能抛 —— 保第一个，
         * 「最近使用」按名字找格子时命中的就是最早那条，行为稳定。 */
        if (!_byName.ContainsKey(cell.Name)) _byName[cell.Name] = cell;
    }

    /// <summary>清单里有没有这个 token（null / 空清单 = 没有）。</summary>
    private static bool ContainsToken(IReadOnlyList<string>? tokens, string token)
    {
        if (tokens == null || token.Length == 0) return false;
        for (int i = 0; i < tokens.Count; i++)
        {
            if (string.Equals(tokens[i], token, StringComparison.Ordinal)) return true;
        }
        return false;
    }

    /// <summary>四颗大类胶囊。<b>动作不是胶囊</b> —— 它是「全部」视图里的一个分组标题（设计 §3.3.3）。</summary>
    private void BuildPills()
    {
        PillHost.Items.Clear();
        _pills.Clear();

        AddPill(null, BarStrings.GroupAll);
        AddPill(BarEngineGroup.Web, BarStrings.GroupWeb);
        AddPill(BarEngineGroup.App, BarStrings.GroupApp);
        AddPill(BarEngineGroup.Hotkey, BarStrings.GroupHotkey);

        ApplyPillVisuals();
    }

    private void AddPill(BarEngineGroup? group, string title)
    {
        var button = new Button
        {
            Content = title,
            Style = (Style)FindResource("Panel.PillButton"),
            Margin = new Thickness(0, 0, BarTokens.Cell.Gap, 0),
        };
        /* 闭包捕获 group（局部变量），不能捕获循环变量 —— 这里每颗都是独立调用。 */
        button.Click += (_, _) => OnPillClick(group);

        PillHost.Items.Add(button);
        _pills.Add((group, button));
    }

    /// <summary>胶囊的选中态。<c>SetResourceReference</c> 而不是取一次写死 —— 面板开着时切主题要跟着变。</summary>
    private void ApplyPillVisuals()
    {
        foreach ((BarEngineGroup? group, Button button) in _pills)
        {
            bool on = group == _activeGroup;
            try
            {
                if (on)
                {
                    button.SetResourceReference(Control.BackgroundProperty, "Brush.AccentSoft");
                    button.SetResourceReference(Control.BorderBrushProperty, "Brush.AccentSoftBorder");
                    button.SetResourceReference(Control.ForegroundProperty, "Brush.Accent");
                }
                else
                {
                    /* ClearValue 让样式里的默认值（透明底 / 透明边 / 次级字色）重新生效。 */
                    button.ClearValue(Control.BackgroundProperty);
                    button.ClearValue(Control.BorderBrushProperty);
                    button.ClearValue(Control.ForegroundProperty);
                }
            }
            catch (Exception ex)
            {
                CoreLog.Swallow(ex, "面板胶囊配色");
            }
        }
    }

    /// <summary>点胶囊只改 filter：不换页、不重置搜索框、不产生"返回上一级"。</summary>
    private void OnPillClick(BarEngineGroup? group)
    {
        _activeGroup = group;
        ApplyPillVisuals();
        ApplyPanelFilter();
    }

    // ── 筛选 + 切行 ──

    /// <summary>
    /// 按"搜索词 / 大类"重算 <see cref="_view"/>，再切行挂给列表。
    ///
    /// 硬规则（设计 §3.5.2）：<b>有搜索词时忽略大类</b>，跨 780 平铺、不显示分组标题；
    /// 搜索不写 <see cref="_activeGroup"/>，于是清空搜索后天然回到原来的大类，
    /// 不需要任何"复位"代码。
    ///
    /// 分段计时（<see cref="LastTiming"/>）是给 <c>--panel-bench</c> 归因用的：
    /// "敲第一个字符 100ms"到底是花在筛选、切行、还是列表挂源上，只有分段才知道 ——
    /// 三种原因的改法完全不同。计时本身是 5 个 <c>Stopwatch.Elapsed</c> 读值，代价可忽略。
    /// </summary>
    private void ApplyPanelFilter()
    {
        var clock = System.Diagnostics.Stopwatch.StartNew();

        string query = (SearchBox.Text ?? "").Trim();
        bool hasText = HasText;

        _view.Clear();
        foreach (PanelCell cell in _source)
        {
            cell.RefreshRunnable(hasText);
            if (query.Length > 0)
            {
                if (!cell.Matches(query)) continue;
            }
            else if (_activeGroup != null && cell.Group != _activeGroup.Value)
            {
                continue;
            }
            _view.Add(cell);
        }
        double tFilter = clock.Elapsed.TotalMilliseconds;

        _columns = Math.Max(1, _columns);
        BuildBlocks(query);
        double tBuild = clock.Elapsed.TotalMilliseconds;

        UpdatePanelStatus(query);

        BlockList.ItemsSource = null;
        _itemsSourceSets++;
        double tDetach = clock.Elapsed.TotalMilliseconds;

        BlockList.ItemsSource = _blocks;
        _itemsSourceSets++;
        double tAttach = clock.Elapsed.TotalMilliseconds;

        /* 滚动位置归零：换了筛选还停在旧的偏移上，用户会看到"中间那一段"，
         * 而且虚拟化会按新数据重算行高，留着旧偏移必然错位。
         * （ScrollViewer 实例本身在换 ItemsSource 时不会重建，所以 _scroll 缓存留着。） */
        if (_blocks.Count > 0) BlockList.ScrollIntoView(_blocks[0]);
        double tScroll = clock.Elapsed.TotalMilliseconds;

        LastTiming = new FilterTiming(tFilter, tBuild - tFilter,
                                     tDetach - tBuild, tAttach - tDetach,
                                     tScroll - tAttach);

        RequestVisibleIcons();
    }

    /// <summary>上一次 <see cref="ApplyPanelFilter"/> 的分段耗时（毫秒）。只给基准用。</summary>
    internal FilterTiming LastTiming { get; private set; }

    /// <summary>
    /// 一次筛选的逐段耗时。五个字段加起来就是"敲下这个字符"花掉的墙钟时间
    /// （列表挂源之后那次布局重测记在 <see cref="AttachMs"/> 里 —— 它是同步发生的）。
    /// </summary>
    internal readonly struct FilterTiming
    {
        internal FilterTiming(double filter, double build, double detach, double attach, double scroll)
        {
            FilterMs = filter;
            BuildMs = build;
            DetachMs = detach;
            AttachMs = attach;
            ScrollMs = scroll;
        }

        /// <summary>780 条逐条 <c>Matches</c> + 装进 <c>_view</c>。</summary>
        public double FilterMs { get; }

        /// <summary>切行：新建 N 个 <see cref="PanelRowBlock"/>（纯对象）。</summary>
        public double BuildMs { get; }

        /// <summary><c>ItemsSource = null</c>：拆掉全部已建容器与格子。</summary>
        public double DetachMs { get; }

        /// <summary>挂新集合：生成可见容器 + 容器里的格子（最重的一段）。</summary>
        public double AttachMs { get; }

        /// <summary><c>ScrollIntoView</c> 回顶部。</summary>
        public double ScrollMs { get; }

        /// <summary>五段之和。</summary>
        public double TotalMs => FilterMs + BuildMs + DetachMs + AttachMs + ScrollMs;
    }

    /// <summary>把 <see cref="_view"/> 切成一串块。块序列见设计 §3.3.3。</summary>
    private void BuildBlocks(string query)
    {
        var blocks = new List<PanelBlock>();

        /* 独立弹层：**只有格子**，没有「最近使用」、没有分类标题 ——
         * 用户配的是"这一页摆哪几颗"，插一行标题就把他摆的格子挤下去了。 */
        if (_launch.Standalone)
        {
            AddRows(blocks, _view, _columns);
        }
        else if (query.Length > 0)
        {
            /* 搜索：平铺命中项，**不发分组标题**（跨类结果插标题会割裂视线）。 */
            AddRows(blocks, _view, _columns);
        }
        else if (_activeGroup != null)
        {
            AddGroup(blocks, _activeGroup.Value, _columns);
        }
        else
        {
            /* 「全部」：最近使用 → 动作 → 网页 → 软件 → 快捷键。 */
            List<PanelCell> recent = RecentCells();
            if (recent.Count > 0)
            {
                blocks.Add(new PanelTitleBlock(BarStrings.RecentTitle, true));
                AddRows(blocks, recent, _columns);
            }

            AddGroup(blocks, BarEngineGroup.Action, _columns);
            AddGroup(blocks, BarEngineGroup.Web, _columns);
            AddGroup(blocks, BarEngineGroup.App, _columns);
            AddGroup(blocks, BarEngineGroup.Hotkey, _columns);
            /* Unknown 正常是 0（自检盯着）；真出现时不能让它"凭空不见" —— 归到「全部」这个
             * 标题下面，用户至少看得见它，我们也能在自检之外多一处线索。 */
            AddGroup(blocks, BarEngineGroup.Unknown, _columns);
        }

        bool hasRow = false;
        foreach (PanelBlock block in blocks)
        {
            if (block is PanelRowBlock) { hasRow = true; break; }
        }
        /* 0 命中不是空白板子（P0-3）：给两行字的占位。 */
        if (!hasRow) blocks.Add(new PanelEmptyBlock(query));

        _blocks = blocks;
        /* 挂源不在这里做：<see cref="ApplyPanelFilter"/> 要把"拆旧源 / 挂新源"
         * 两段分开计时，所以切行只管切行。 */
    }

    /// <summary>把一类的命中项加成「标题 + 若干行」。</summary>
    private void AddGroup(List<PanelBlock> blocks, BarEngineGroup group, int columns)
    {
        var cells = new List<PanelCell>();
        foreach (PanelCell cell in _view)
        {
            if (cell.Group == group) cells.Add(cell);
        }
        if (cells.Count == 0) return;

        string title = BarGroups.PillTitle(group);
        if (title.Length == 0) title = BarStrings.GroupAll;
        blocks.Add(new PanelTitleBlock(title, false));
        AddRows(blocks, cells, columns);
    }

    /// <summary>纯切行（<see cref="PanelChunker.Chunk{T}"/> 的薄封装，额外记一下行号）。</summary>
    private void AddRows(List<PanelBlock> blocks, IReadOnlyList<PanelCell> cells, int columns)
    {
        int index = 0;
        foreach (IReadOnlyList<PanelCell> row in PanelChunker.Chunk(cells, columns))
        {
            /* 格高 / 间距 / 圆角**跟着行走**：模板绑的是行上的值，
             * 而一格一格的视觉对象是 <see cref="CellRowHost"/> 按这三个数量的。 */
            blocks.Add(new PanelRowBlock(index, row, columns,
                                         _metrics.CellHeight, _metrics.Gap, _metrics.Corner));
            index++;
        }
    }

    /// <summary>「最近使用」那一排：<see cref="BarRecent"/> 是唯一投影（与横条右键共用同一段代码）。</summary>
    private List<PanelCell> RecentCells()
    {
        var cells = new List<PanelCell>();
        foreach (BarEngineItem item in BarRecent.For(Bar))
        {
            if (_byName.TryGetValue(item.Name, out PanelCell? cell)) cells.Add(cell);
        }
        return cells;
    }

    private void UpdatePanelStatus(string query)
    {
        StatusText.Text = string.Format(BarStrings.PanelTotalFormat, _view.Count)
                          + (query.Length > 0 ? string.Format(BarStrings.GridFilteredFormat, query) : "");
        HintText.Text = BarStrings.PanelFootHint;
    }

    /// <summary>列数变了（拖宽/拖窄）只重切行：195 个纯对象，无视觉对象重建。</summary>
    private void Rechunk()
    {
        if (_tab != PanelTab.All) return;
        ApplyPanelFilter();
    }

    /// <summary>按窗口宽算列数。扣掉两侧 padding、1px 描边与滚动条让位宽（设计 §3.1.4）。</summary>
    private int ColumnsForWidth(double width)
        => PanelChunker.ColumnsFor(width - BarTokens.Panel.Padding * 2 - 2 - BarTokens.Panel.ScrollGutter);

    // ── 图标 ──

    /// <summary>
    /// 给"看得见的那些行"排图标。<b>这是内存 ≤30MB 的全部手段</b>：
    /// 不扫全表，只扫当前视口上下各扩一点。
    /// </summary>
    private void RequestVisibleIcons()
    {
        if (_disposed) return;

        _scroll ??= FindScrollViewer(BlockList);
        int first = 0;
        int count = 4;
        if (_scroll != null && _scroll.ViewportHeight > 0)
        {
            /* 标题块比行块矮，所以 offset → 行号的换算只是近似值。
             * 宁可多要两行（多解 8~12 张图），也不要漏 —— 漏了就是"滚过去一格白的"。 */
            first = Math.Max(0, (int)(_scroll.VerticalOffset / BarTokens.Row.Height) - 1);
            count = (int)Math.Ceiling(_scroll.ViewportHeight / BarTokens.Row.Height) + 3;
        }

        /* 上限 16 行（≈64 颗）：视口高得异常（或虚拟化万一没生效）时，
         * 这一条把"一次排 780 张"挡在外面 —— 排队的代价是内存与 CPU，
         * 而用户在屏幕上看得到的永远只有那几行。 */
        if (count > 16) count = 16;

        int end = Math.Min(first + count, _blocks.Count);
        for (int i = first; i < end; i++)
        {
            if (_blocks[i] is not PanelRowBlock row) continue;
            foreach (PanelCell cell in row.Cells) EnqueueIcon(cell);
        }
    }

    private void EnqueueIcon(PanelCell cell)
    {
        if (cell.IconRequested) return;
        cell.IconRequested = true;

        /* 已经有解好的图（横条/上一次开窗留下的）就直接给，别排一次队再等 16ms。 */
        if (BarCatalog.TryGetCachedIcon(cell.Item, (int)BarTokens.Cell.Icon, out BitmapSource? cached))
        {
            cell.SetIcon(cached);
            return;
        }

        string key = cell.Name + "\u0000panel|" + (int)BarTokens.Cell.Icon;
        _pump.Enqueue(
            key,
            () => BarCatalog.IconFor(cell.Item, (int)BarTokens.Cell.Icon),
            icon =>
            {
                /* 窗口关了就别往一个已经脱离视觉树的格子里塞图（那是"看不见但占着内存"）。 */
                if (_disposed) return;
                cell.SetIcon(icon);
            });
    }

    /// <summary>视觉树里找 <see cref="ScrollViewer"/>。<c>ListBox</c> 的模板是运行时展开的，
    /// 构造期拿不到，只能在第一次要用的那一刻找。</summary>
    private static ScrollViewer? FindScrollViewer(DependencyObject? root)
    {
        if (root == null) return null;
        if (root is ScrollViewer viewer) return viewer;

        int count = 0;
        try { count = VisualTreeHelper.GetChildrenCount(root); }
        catch (Exception ex) { CoreLog.Swallow(ex, "面板找滚动区"); return null; }

        for (int i = 0; i < count; i++)
        {
            ScrollViewer? found = FindScrollViewer(VisualTreeHelper.GetChild(root, i));
            if (found != null) return found;
        }
        return null;
    }

    // ── 命中 ──

    /// <summary>从被点到的视觉往上找那颗格子。角标是 <c>IsHitTestVisible=False</c>，
    /// 所以点角标也会落到格子本体上（P0-5 的硬要求）。</summary>
    private static PanelCell? CellAt(DependencyObject? source)
    {
        DependencyObject? node = source;
        int guard = 0;
        while (node != null && guard++ < 64)
        {
            if (node is BarCellTile tile && tile.Cell is PanelCell cell) return cell;
            node = node is Visual ? VisualTreeHelper.GetParent(node) : LogicalTreeHelper.GetParent(node);
        }
        return null;
    }

    private void OnBlockLeftUp(object sender, MouseButtonEventArgs e)
    {
        PanelCell? cell = CellAt(e.OriginalSource as DependencyObject);
        if (cell == null) return;
        e.Handled = true;
        RunCell(cell);
    }

    private void OnBlockRightDown(object sender, MouseButtonEventArgs e)
    {
        PanelCell? cell = CellAt(e.OriginalSource as DependencyObject);
        if (cell == null) return;
        e.Handled = true;
        ToggleCell(cell);
    }

    /// <summary>单击执行（与横条一致；旧网格页是双击，见设计 §7.1）。</summary>
    private void RunCell(PanelCell cell)
    {
        if (!cell.Runnable)
        {
            StatusText.Text = BarStrings.GridNeedText;
            return;
        }

        bool ok = BarExecutor.Execute(cell.Item, _text);
        StatusText.Text = ok
            ? BarStrings.GridRanPrefix + cell.Name
            : string.Format(BarStrings.GridRunFailedFormat, cell.Name);
        if (!ok) return;

        RememberPick(cell.Name);
        Close();
        _host.Bar?.Hide();
    }

    /// <summary>右键加入 / 移出横条。立即落盘（这是配置改动，不是临时状态）。</summary>
    private void ToggleCell(PanelCell cell)
    {
        try
        {
            /* 改哪一份清单：独立弹层改的是**这一页**（它画的就是这一页），
             * 从横条打开的那一屏改的是横条。两套内容互不影响 ——
             * 在网格页里移掉一颗，横条不该跟着变。 */
            List<string>? items = _launch.Standalone ? _page?.Items : Bar.Items;
            if (items == null) return;

            /* 加减的都是 **token**（内置 = 名字、自建 = c:slug、直达 = g:xxxx）。
             * 显示名只用在状态栏那一行 —— 它给用户看，不写进配置。 */
            if (items.Contains(cell.Token))
            {
                items.Remove(cell.Token);
                cell.InBar = false;
                StatusText.Text = BarStrings.GridRemove + "：" + cell.Name;
            }
            else
            {
                items.Add(cell.Token);
                cell.InBar = true;
                StatusText.Text = BarStrings.GridAdd + "：" + cell.Name;
            }

            /* 只落盘、**不 RefreshBar**：RefreshBar 会把横条 Hide 掉，
             * 而面板开着的时候横条必须一直在。 */
            SettingsStore.RequestSave(_host.Settings);
            RefreshPanelMembership();
            RefreshMembership();
        }
        catch (Exception ex)
        {
            CoreLog.Error("面板改横条条目失败", ex);
            StatusText.Text = BarStrings.GridCannotChange;
        }
    }

    /// <summary>
    /// 面板的"在不在里面"：横条那一屏看 <see cref="BarSettings.Items"/>，
    /// 独立弹层看**这一页**（页签那份由 Pages partial 管）。
    /// </summary>
    private void RefreshPanelMembership()
    {
        IReadOnlyList<string>? items = _launch.Standalone ? LauncherItems : Bar.Items;
        foreach (PanelCell cell in _source)
        {
            cell.InBar = ContainsToken(items, cell.Token);
        }
    }

    // ── 搜索框 ──

    private void OnSearchChanged(object sender, TextChangedEventArgs e)
    {
        if (!_panelReady) return;

        ApplyPanelFilter();
        ApplyFilter();

        /* 搜索框里的字也是二维码的来源之一（没有选中文字时），所以它的
         * 可点状态跟着搜索框一起变（见 OnQr 的来源选择）。 */
        RefreshQrButton();
    }

    /// <summary>
    /// 聚焦反馈走描边，**不走宽度动画**。
    ///
    /// 设计 §3.4 写的是「MinWidth 140，聚焦时 Width→180」。但本窗口的搜索框在
    /// <c>*</c> 列里（占满剩余宽 ≈470），任何固定 Width 都会把它**缩窄**成一小块，
    /// 反而破坏"一行四颗格子"的横向节奏。于是保留同样意图的聚焦反馈：描边变强调色。
    /// </summary>
    private void OnSearchGotFocus(object sender, KeyboardFocusChangedEventArgs e)
    {
        try { SearchBox.SetResourceReference(Control.BorderBrushProperty, "Brush.Accent"); }
        catch (Exception ex) { CoreLog.Swallow(ex, "面板搜索框聚焦"); }
    }

    private void OnSearchLostFocus(object sender, KeyboardFocusChangedEventArgs e)
    {
        try
        {
            /* ClearValue 让样式里的默认描边回来，而不是写死一个颜色。 */
            SearchBox.ClearValue(Control.BorderBrushProperty);
        }
        catch (Exception ex) { CoreLog.Swallow(ex, "面板搜索框失焦"); }
    }

    // ── 取证 ──

    /// <summary>
    /// 基准专用：切大类（走真实的 <see cref="OnPillClick"/> 路径，不是另写一条捷径）。
    ///
    /// 为什么要有这个口子而不是让基准直接改 <c>_activeGroup</c>：直接改字段只测到了
    /// "赋值有多快"，而用户感觉到的延迟里 95% 是<b>筛选 + 重切行 + 重新建容器</b>。
    /// 走真路径，量到的才是用户的手指感觉到的那一下。
    /// </summary>
    /// <param name="group">要切到的大类；<c>null</c> = 全部。</param>
    internal void BenchSelectGroup(BarEngineGroup? group) => OnPillClick(group);

    /// <summary>
    /// 基准专用：往搜索框里打字（走真实的 <c>TextChanged → ApplyPanelFilter</c> 路径）。
    ///
    /// 同样不绕过事件：<see cref="OnSearchChanged"/> 里有 <c>_panelReady</c> 闸门和
    /// 二维码按钮刷新，那两件事也是每敲一个字符真会发生的成本。
    /// </summary>
    /// <param name="query">要写进搜索框的字。</param>
    internal void BenchSetQuery(string query) => SearchBox.Text = query ?? "";

    /// <summary>基准专用：还有多少张图标没解（用来等"图标填满"再量内存）。</summary>
    internal int BenchPendingIcons => _pump.Pending;

    /// <summary>基准专用：当前命中条数（用来断言"性能不是靠少显示条目换的"）。</summary>
    internal int BenchViewCount => _view.Count;

    /// <summary>
    /// 基准专用：<c>BlockList.ItemsSource</c> 被整体替换了几次（含赋 <c>null</c>）。
    ///
    /// 一次筛选正常应该是 2（null + 新集合）；如果这个数字随筛选次数线性涨，
    /// 就说明每次都把整张列表拆了重建 —— 那是"敲第一个字符 135ms"的头号嫌疑。
    /// </summary>
    internal int BenchItemsSourceSets => _itemsSourceSets;

    /// <summary>
    /// 一行字说清面板此刻的状态，给 <c>--bar-grid-shot</c> 的日志用。
    ///
    /// 为什么需要：出图只是一张 PNG，肉眼之外没有证据 —— 而"页签是不是这个 /
    /// 大类高亮在哪一颗 / 命中几条 / 切了几列"恰恰是最容易写错又最难看出来的四件事。
    /// </summary>
    internal string DescribePanel()
    {
        string tab = _tab == PanelTab.Pages ? BarStrings.PanelTabPages : BarStrings.PanelTabAll;
        string group = _activeGroup == null ? BarStrings.GroupAll : BarGroups.PillTitle(_activeGroup.Value);
        if (group.Length == 0) group = BarStrings.GroupAll;
        string query = (SearchBox.Text ?? "").Trim();

        /* 「我的页」页签下这半段数字全是"面板没参与"的 0 —— 它们不是故障，
         * 只是没跑。写清楚，免得复核的人拿"命中 0"去查一个不存在的 bug。 */
        if (_tab == PanelTab.Pages)
        {
            return "页签=" + tab
                   + " / 面板未参与本页签（下面这半段的 0 是「没跑」，不是「没找到」）"
                   + " / 已建容器 " + RealizedContainers()
                   + " / " + DescribePages();
        }

        return "页签=" + tab
               + (_launch.Standalone ? " / 独立弹层" : "")
               + " / 大类=" + group
               + (query.Length > 0 ? " / 搜索「" + query + "」" : "")
               + " / 命中 " + _view.Count
               + " / 块 " + _blocks.Count
               + " / 已建容器 " + RealizedContainers()
               + " / 视口 " + ViewportInfo()
               + " / 列 " + _columns
               + " / 格 " + Math.Round(_metrics.CellWidth) + "×" + Math.Round(_metrics.CellHeight)
               + " 间距 " + _metrics.Gap + " 圆角 " + _metrics.Corner
               + " / 图标待解 " + _pump.Pending
               + " / " + DescribePages();
    }

    /// <summary>
    /// <c>BlockList</c> 里真正建出来的 <see cref="ListBoxItem"/> 数。
    ///
    /// 这个数字是虚拟化**是否真的生效**的唯一证据：块有 200 个，而它应该只有十几个。
    /// 一旦它跳到 200，说明"一屏 780 条不卡"的前提没了，而界面看起来完全正常 ——
    /// 这种退化只能靠数字发现。
    /// </summary>
    internal int RealizedContainers() => CountContainers(BlockList);

    /// <summary>视口高 / 内容高。<c>视口 &lt; 内容</c> 才说明滚动条在干活（虚拟化才可能生效）。</summary>
    internal string ViewportInfo()
    {
        try
        {
            ScrollViewer? viewer = _scroll ?? FindScrollViewer(BlockList);
            if (viewer == null) return "无";
            return Math.Round(viewer.ViewportHeight) + "/" + Math.Round(viewer.ExtentHeight)
                   + " 高 " + Math.Round(BlockList.ActualHeight);
        }
        catch (Exception ex)
        {
            CoreLog.Swallow(ex, "面板视口");
            return "?";
        }
    }

    private static int CountContainers(DependencyObject? root)
    {
        if (root == null) return 0;

        int count = 0;
        int children = 0;
        try { children = VisualTreeHelper.GetChildrenCount(root); }
        catch (Exception ex) { CoreLog.Swallow(ex, "面板数容器"); return 0; }

        for (int i = 0; i < children; i++)
        {
            DependencyObject child = VisualTreeHelper.GetChild(root, i);
            if (child is ListBoxItem) count++;
            count += CountContainers(child);
        }
        return count;
    }
}

// ── UI 模型（N7/N8 的数据源）──

/// <summary>
/// 一颗格子。<see cref="Icon"/> 为 <c>null</c> 时模板画字母徽标 ——
/// "先出格子、后出图"靠的就是这个 <c>null</c> 而不是"等图标齐了再建格子"。
/// </summary>
internal sealed class PanelCell : INotifyPropertyChanged, IBarCellModel
{
    private readonly BarEngineItem _item;
    private BitmapSource? _icon;
    private bool _inBar;
    private bool _runnable = true;

    internal PanelCell(BarEngineItem item, BarEngineGroup group, bool inBar, bool hasText)
    {
        _item = item;
        Group = group;
        _inBar = inBar;
        Kind = KindOf(item);
        Badge = BadgeText(Kind);
        RefreshRunnable(hasText);
    }

    internal BarEngineItem Item => _item;

    /// <summary>大类（胶囊筛选用；判定见 <see cref="BarGroups.Of"/>）。</summary>
    internal BarEngineGroup Group { get; }

    public string Name => _item.Name;

    /// <summary>
    /// 这一格在配置里的身份（<see cref="BarEntries.TokenOf"/>）：内置 = 名字、
    /// 自建 = <c>c:slug</c>、直达 = <c>g:xxxx</c>。"在不在横条里"与右键加减都按它判 ——
    /// 按显示名判的话，自建引擎永远显示"不在"，加进去的又是一个中文名。
    /// </summary>
    internal string Token => BarEntries.TokenOf(_item);

    /// <summary>字母徽标用的首字。</summary>
    public string Initial => _item.Initial;

    /// <summary>角标文字（"搜" / "开" / "键" / 空串 = 无角标）。</summary>
    public string Badge { get; }

    /// <summary>角标种类（强类型）。<see cref="IBarCellModel"/> 的唯一成员 —— 改名会编译报错。</summary>
    public BarCellKind Kind { get; }

    /// <summary>角标种类的**机器可读**取值：<c>search</c> / <c>open</c> / <c>hotkey</c> / 空串。
    /// 模板的 <c>DataTrigger</c> 认这个（它比不了枚举），值由 <see cref="BarCellKinds.Code"/> 单点产出。</summary>
    public string BadgeKind => BarCellKinds.Code(Kind);

    public BitmapSource? Icon => _icon;

    /// <summary>图标到位了没。<c>false</c> 时画字母徽标。</summary>
    public bool HasIcon => _icon != null;

    internal bool Runnable => _runnable;

    /// <summary>不能执行时整体压暗 —— 比"点了没反应"清楚。</summary>
    public double Opacity => _runnable ? 1.0 : 0.45;

    /// <summary>在不在横条里。改它会联动右上角那个小圆点。</summary>
    public bool InBar
    {
        get => _inBar;
        set
        {
            if (_inBar == value) return;
            _inBar = value;
            Raise(nameof(InBar));
            Raise(nameof(InBarMark));
        }
    }

    /// <summary>「已在横条」标记。</summary>
    public string InBarMark => _inBar ? "●" : "";

    /// <summary>这颗格子已经排过队（或已经命中缓存），别重复排。</summary>
    internal bool IconRequested { get; set; }

    /// <summary>图标解好了（泵回调）。</summary>
    internal void SetIcon(BitmapSource? icon)
    {
        if (ReferenceEquals(_icon, icon)) return;
        _icon = icon;
        Raise(nameof(Icon));
        Raise(nameof(HasIcon));
    }

    /// <summary>现在能不能执行（搜索类要有选中文字）。</summary>
    internal void RefreshRunnable(bool hasText)
    {
        bool can = _item.CanRun && (!_item.IsSearch || hasText);
        if (can == _runnable) return;
        _runnable = can;
        Raise(nameof(Runnable));
        Raise(nameof(Opacity));
    }

    /// <summary>
    /// 名字 / 别名 / 分类 三段包含匹配 —— 与旧网格页 <c>BarGridRow.Matches</c> **完全同口径**。
    /// 不加拼音、不加 fuzzy（设计 §3.5.1）。
    /// </summary>
        internal bool Matches(string query)
        {
            if (query.Length == 0) return true;
            if ((_item.Name ?? "").Contains(query, StringComparison.OrdinalIgnoreCase)) return true;

            /* Alias / Category 都可能是 JSON 里的 null（数据表手改过就会这样），
             * 一条坏数据不该让整个面板搜不动。 */
            if (_item.Alias != null)
            {
                foreach (string alias in _item.Alias)
                {
                    if (alias != null && alias.Contains(query, StringComparison.OrdinalIgnoreCase)) return true;
                }
            }
            return (_item.Category ?? "").Contains(query, StringComparison.OrdinalIgnoreCase);
        }

    /// <summary>三种引擎 → <see cref="BarCellKind"/>；三个内置动作落到 <see cref="BarCellKind.None"/>。</summary>
    private static BarCellKind KindOf(BarEngineItem item)
    {
        if (item.IsSearch) return BarCellKind.Search;
        if (item.IsOpen) return BarCellKind.Open;
        if (item.IsHotkey) return BarCellKind.Hotkey;
        return BarCellKind.None;
    }

    /// <summary>角标中文（"搜" / "开" / "键" / 空串）。由 <see cref="Kind"/> 单点决定，不再各自判一遍。</summary>
    private static string BadgeText(BarCellKind kind)
    {
        return kind switch
        {
            BarCellKind.Search => BarStrings.BadgeSearch,
            BarCellKind.Open => BarStrings.BadgeOpen,
            BarCellKind.Hotkey => BarStrings.BadgeHotkey,
            _ => "",
        };
    }

    public event PropertyChangedEventHandler? PropertyChanged;

    private void Raise(string name) => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
}

/// <summary>列表里挂的一个"块"。三种实现见下面三个类。</summary>
internal abstract class PanelBlock
{
}

/// <summary>分组标题（分类名 / 「动作」 / 「最近使用」）。</summary>
internal sealed class PanelTitleBlock : PanelBlock
{
    internal PanelTitleBlock(string text, bool accent)
    {
        Text = text ?? "";
        Accent = accent;
    }

    public string Text { get; }

    /// <summary>是不是「最近使用」那一块（配色更强调）。模板暂未分支，留给下一轮。</summary>
    public bool Accent { get; }
}

/// <summary>一行格子。列数一起带着，<c>UniformGrid</c> 靠它排。</summary>
internal sealed class PanelRowBlock : PanelBlock
{
    /// <summary>
    /// 进程内一共 new 了多少个行对象。**只给基准用**。
    ///
    /// 行对象本身是纯 C# 对象（4 个引用 + 两个 int），new 它几乎不花钱；
    /// 但它是 <c>ItemsSource</c> 里的一员 —— 新建多少个，就意味着列表那边要
    /// 生成多少个容器。所以"行对象数 vs 可见行数"是判断"是否全量重建"的第一手证据。
    /// </summary>
    private static int _created;

    /// <summary>从上次 <see cref="ResetCreated"/> 起新建的行对象数。</summary>
    internal static int Created => Volatile.Read(ref _created);

    /// <summary>把计数归零（基准每次测量前调一次）。</summary>
    internal static void ResetCreated() => Volatile.Write(ref _created, 0);

    internal PanelRowBlock(int index, IReadOnlyList<PanelCell> cells, int columns)
        : this(index, cells, columns, 0, 0, 0)
    {
    }

    internal PanelRowBlock(int index, IReadOnlyList<PanelCell> cells, int columns,
                           double cellHeight, double cellGap, double cellCorner)
    {
        Interlocked.Increment(ref _created);
        Index = index;
        Cells = cells ?? Array.Empty<PanelCell>();
        ColumnCount = columns > 0 ? columns : 1;
        CellHeight = cellHeight > 0 ? cellHeight : 0;
        CellGap = cellGap > 0 ? cellGap : 0;
        CellCorner = cellCorner > 0 ? cellCorner : 0;
    }

    /// <summary>行号（从 0 起，只用于排查问题与将来的键盘导航）。</summary>
    public int Index { get; }

    public IReadOnlyList<PanelCell> Cells { get; }

    /// <summary>这一行分几列。窗口拖宽之后同一批数据会重切成不同的列数。</summary>
    public int ColumnCount { get; }

    /// <summary>格高；<c>0</c> = <see cref="BarTokens.Cell.Height"/>（模板那边按 0 判默认）。</summary>
    public double CellHeight { get; }

    /// <summary>格子间距；<c>0</c> = <see cref="BarTokens.Cell.Gap"/>。</summary>
    public double CellGap { get; }

    /// <summary>圆角；<c>0</c> = 主题的 <c>Radius.Cell</c>。</summary>
    public double CellCorner { get; }
}

/// <summary>0 命中占位。两行字：找的是什么 + 下一步怎么办。</summary>
internal sealed class PanelEmptyBlock : PanelBlock
{
    internal PanelEmptyBlock(string query)
    {
        Query = query ?? "";
        /* 有词才说"没找到「词」"；没词而空（理论上只有数据出问题才会）就只留提示那行。 */
        Title = Query.Length > 0 ? string.Format(BarStrings.PanelEmptyFormat, Query) : "";
        Hint = BarStrings.PanelEmptyHint;
    }

    public string Query { get; }

    public string Title { get; }

    public string Hint { get; }
}
