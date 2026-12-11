using System;
using System.Collections.Generic;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using InputPlus.Core;
using InputPlus.Core.Bar;

namespace InputPlus.UI.Controls;

/// <summary>
/// 引擎勾选列表：3 个「动作」+ 27 类 777 条引擎，带摘要行和全选 / 全不选。
///
/// ## 为什么抽成控件
///
/// 它有两个宿主：托盘「划词横条…」打开的独立窗口，和主窗口左侧新增的
/// 「划词搜索」页。同一份 780 行列表写两遍，迟早一边加了动作、另一边没加 ——
/// 而这类漏项在界面上看不出来（只是少几行），只在用户把横条清空再全选一遍时才炸：
/// 那三个动作不是数据里的条目，漏掉就永久消失。
///
/// 所以"列表长什么样、勾选怎么算"只有这一份实现，两个宿主只负责给一份初值和
/// 决定要不要显示「自定义图标…」按钮。
///
/// ## 一条不能省的判定
///
/// <see cref="SelectIn"/> 里的 <c>when box.IsEnabled</c>：灰掉的那些是 hotkey 类引擎
/// （v1 没有快捷键登记表，点了不执行）。程序化改 <c>IsChecked</c> 照样会触发
/// <c>Checked</c> 事件，所以"全选"会把它们一并塞进勾选集合 → 落盘 → 横条上多出
/// 26 个点了毫无反应的图标。用户点"全选"是最顺手的动作，这个坑必踩。
/// </summary>
public sealed class BarEnginePicker : UserControl
{
    /// <summary>当前勾选的引擎名。用集合而不是遍历 780 个 CheckBox 判断。</summary>
    private readonly HashSet<string> _checked = new(StringComparer.Ordinal);

    private readonly StackPanel _list = new();
    private readonly TextBlock _summary = new();
    private readonly Button _iconEdit;

    private bool _built;

    /// <summary>勾选状态变了（勾/取消勾/全选/全不选）。宿主据此决定要不要落盘。</summary>
    public event Action? Changed;

    /// <summary>点了「自定义图标…」。宿主自己开编辑器 —— 控件不认识 AppHost。</summary>
    public event Action? IconEditRequested;

    /// <summary>
    /// 点了「＋ 添加直达…」。
    ///
    /// 宿主要做三件事并把**已经存进自己那份 <see cref="BarSettings"/>** 的条目返回：
    /// <list type="number">
    ///   <item>开 <c>GoEntryEditorWindow</c> 收一条 <see cref="GoEntry"/>（用户取消就返回 null）；</item>
    ///   <item>把它加进 <c>BarSettings.GoEntries</c>，并把 <c>g:</c> token 追加进 <c>BarSettings.Items</c>；</item>
    ///   <item>返回这条 <see cref="GoEntry"/>。</item>
    /// </list>
    ///
    /// 为什么"追加 token 进勾选集"这一步留在控件里（见 <see cref="AddChecked"/>）：
    /// 两个宿主各写一遍，迟早有一边忘了 —— 那一边的表现是"新建成功了，横条上没有"。
    /// 而"往哪份配置里写、什么时候落盘"两边本来就不同（活配置 vs 草稿），所以那部分必须由宿主做。
    /// </summary>
    public event Func<GoEntry?>? AddGoRequested;

    /// <summary>
    /// 点了某一格的「模型…」（按格多模型 P0-5）。
    ///
    /// 传出去的是**这一格**（<see cref="BarEngineItem.Key"/> 是它在 <c>EntryPeers</c> 里的键），
    /// 宿主管两件事：用当前配置开 <c>EntryPeersWindow</c>；把结果经
    /// <see cref="Core.Bar.BarEntries.SetPeers"/> 写进自己那份配置并落盘。
    /// 控件这边不碰配置 —— 两个宿主一份活配置一份副本，"写哪份"只有宿主知道。
    /// </summary>
    public event Action<BarEngineItem>? PeersRequested;

    public BarEnginePicker()
    {
        var dock = new DockPanel();

        var header = new Grid { Margin = new Thickness(10, 8, 10, 6) };
        header.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        header.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        header.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        header.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        _summary.FontSize = 12;
        _summary.VerticalAlignment = VerticalAlignment.Center;
        _summary.Foreground = Res("Brush.TextSecondary", Color.FromRgb(0x5B, 0x61, 0x6B));
        header.Children.Add(_summary);

        /* 图标编辑器的入口放在引擎区，不放在底部按钮行：它改的是"引擎长什么样"，
         * 跟引擎勾选是同一件事，混进底部那行（清空最近 / 迁移 / 取消 / 保存）
         * 会被当成整页操作。 */
        _iconEdit = new Button
        {
            Content = BarStrings.IconEdit,
            Padding = new Thickness(8, 2, 8, 2),
            Margin = new Thickness(0, 0, 6, 0),
            ToolTip = BarStrings.IconEditorHint,
        };
        _iconEdit.Click += (_, _) => IconEditRequested?.Invoke();
        Grid.SetColumn(_iconEdit, 1);
        header.Children.Add(_iconEdit);

        var selectAll = new Button
        {
            Content = BarStrings.SelectAll,
            Padding = new Thickness(8, 2, 8, 2),
            Margin = new Thickness(0, 0, 6, 0),
        };
        selectAll.Click += (_, _) => SetAll(true);
        Grid.SetColumn(selectAll, 2);
        header.Children.Add(selectAll);

        var selectNone = new Button
        {
            Content = BarStrings.SelectNone,
            Padding = new Thickness(8, 2, 8, 2),
        };
        selectNone.Click += (_, _) => SetAll(false);
        Grid.SetColumn(selectNone, 3);
        header.Children.Add(selectNone);

        DockPanel.SetDock(header, Dock.Top);
        dock.Children.Add(header);

        dock.Children.Add(new ScrollViewer
        {
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
            Padding = new Thickness(4, 0, 8, 8),
            Content = _list,
        });

        Content = dock;
        RefreshSummary();
    }

    /// <summary>要不要显示「自定义图标…」。独立窗口显示，页面里也显示（两处都能改）。</summary>
    public bool ShowIconEdit
    {
        get => _iconEdit.Visibility == Visibility.Visible;
        set => _iconEdit.Visibility = value ? Visibility.Visible : Visibility.Collapsed;
    }

    /// <summary>
    /// 用户最近勾/取消勾的那个引擎。图标编辑器默认打开它 ——
    /// 780 个复选框里找一个引擎很费劲，用户刚点过的那一格就是他正在看的那个。
    /// </summary>
    public string LastTouched { get; private set; } = "";

    public int SelectedCount => _checked.Count;

    /// <summary>
    /// 建列表（一次性开销，几百毫秒）。可以反复调用，第二次起直接返回。
    ///
    /// 两个宿主都希望"窗口/页面立刻出现，列表旋即填满"，所以它们把这一步排在
    /// 空闲优先级的那一轮 —— 由宿主的 Dispatcher 决定，控件本身不偷偷排。
    /// </summary>
    public void EnsureBuilt()
    {
        if (_built) return;
        _built = true;

        try
        {
            _list.Children.Clear();

            /* ★ 列表第一行是「＋ 添加直达…」，排在三个动作之前。
             *
             * 为什么不放在头部那排按钮里：头部已经有摘要 + 自定义图标 + 全选 + 全不选，
             * 再塞一个就挤成一行看不懂的小按钮（而这一页在窄窗口下还是可缩的）。
             * 更重要的是它属于"往清单里加一格"，跟它下面那一整片勾选框是一件事 ——
             * 放在清单顶上，用户扫到第一行就知道"这里能加东西"。
             *
             * 代价：清单滚下去之后它会被滚走。加条目是低频动作，用户回到顶部才做，
             * 可以接受；而把它做成吸顶行要另加一层 DockPanel + 分隔线，不值得。 */
            _list.Children.Add(BuildAddRow());

            /* ★ 先摆三个"动作"（文字识别 / 翻译 / 识图），再摆 27 类 777 条引擎。
             *
             * 动作**不在** <c>BarCatalog.All</c> 里（那是脚本转出来的 777 条数据，
             * 塞人工条目进去会让"数据到底转对没转对"再也测不出来），
             * 但用户在设置页必须能勾到它们 —— 所以这里遍历的是
             * <see cref="BarCatalog.Everything"/> 的同一条信息源：Actions + All。 */
            AddGroup(BarStrings.ActionsGroup + "（" + BarCatalog.Actions.Count + "）", BarCatalog.Actions);

            foreach (BarCategory cat in BarCatalog.Categories)
            {
                if (cat.Items.Count == 0) continue;
                AddGroup(cat.Title + "（" + cat.Items.Count + "）", cat.Items);
            }

            RefreshSummary();
        }
        catch (Exception ex)
        {
            CoreLog.Error("构建引擎勾选列表失败", ex);
        }
    }

    /// <summary>回填勾选（宿主读配置之后调）。列表还没建也能调，建的时候按集合勾上。</summary>
    public void SetChecked(IEnumerable<string> names)
    {
        _checked.Clear();
        foreach (string name in names) _checked.Add(name);

        if (!_built) { RefreshSummary(); return; }

        foreach (UIElement child in _list.Children) SyncIn(child);
        RefreshSummary();
    }

    /// <summary>
    /// 把一条 token 并进勾选集合（新建直达之后调，见 <see cref="AddGoRequested"/>）。
    ///
    /// 为什么"并进集合"就够：<see cref="SelectedNames"/> 只认目录里的名字，而
    /// <c>g:</c> token 是结构 token（<see cref="BarEntries.IsStructural"/>），
    /// 保存时由 <see cref="BarCatalog.MergeKeepingSeparators"/> 从保存前的清单里保住，
    /// 不需要在这里再发明一条"直达也算勾选"的规则。
    ///
    /// 已知边界：清单里没有对应的勾选框，所以「全不选」清不掉它 —— 那是 T04c
    /// （<c>SelectedIds()</c> + 清单里给出直达分组）的活，这里只保证"新建完就勾上、不会被下一次保存丢掉"。
    /// </summary>
    public void AddChecked(string token)
    {
        string t = (token ?? "").Trim();
        if (t.Length == 0) return;

        bool added = _checked.Add(t);
        RefreshSummary();
        if (added) Changed?.Invoke();   // 没新增就不用再让宿主存一遍
    }

    /// <summary>
    /// 按勾选状态算出条目清单。
    ///
    /// 顺序按**目录顺序**（HashSet 无序，所以用 <see cref="BarCatalog.Everything"/> 筛一遍）：
    /// 用户看到的那一排就是存下去的那一排，不会出现"设完重开顺序变了"。
    /// ★ 必须遍历 Everything 而不是 All：三个动作不在 All 里，只走 All 的话
    /// **每次保存都会静默丢掉它们**。
    ///
    /// ★ 必须去重：内嵌的 <c>bar-engines.json</c> 里有 9 行是**同名同 URL 的重复**
    /// （知乎、微博、Twitter、StackOverflow…在多个分类里各列一条 —— Quick Achieve
    /// 原数据就是这么写的，删掉任何一条都等于改人家的数据）。勾选状态按名字记，
    /// 所以三条「知乎」永远同进同出；不过滤的话 <c>Items</c> 里会存进三条一样的名字，
    /// 横条上就真的画出三个一模一样的图标。
    /// </summary>
    public List<string> SelectedNames()
    {
        var items = new List<string>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (BarEngineItem item in BarCatalog.Everything)
        {
            if (!_checked.Contains(item.Name)) continue;
            if (!seen.Add(item.Name)) continue;
            items.Add(item.Name);
        }
        return items;
    }

    /// <summary>
    /// 摘要的分母：**按名字去重**之后的条目数。
    ///
    /// 用行数（Everything.Count = 780）当下分母会得到"748 / 780"这种读不懂的数 ——
    /// 分子是唯一名字，分母是行数，差的 9 个是重名行。两侧口径必须一致。
    /// </summary>
    private static readonly int DistinctCount = CountDistinct();

    private static int CountDistinct()
    {
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (BarEngineItem item in BarCatalog.Everything) seen.Add(item.Name);
        return seen.Count;
    }

    public void SetAll(bool on)
    {
        foreach (UIElement child in _list.Children) SelectIn(child, on);
        RefreshSummary();
        Changed?.Invoke();
    }

    public void RefreshSummary()
    {
        /* 分母用 Everything（3 动作 + 777 引擎）。用 All.Count 的话，勾满全选时
         * 界面会显示 "已勾选 780 / 777"，一眼就知道分母错了。 */
        _summary.Text = BarStrings.SummaryPrefix + _checked.Count + " / " +
                        DistinctCount + " 个（其中前 " +
                        BarCatalog.Actions.Count + " 个是动作）";
    }

    /// <summary>
    /// 清单第一行的「＋ 添加直达…」。
    ///
    /// 宿主没接线时**灰着**而不是藏起来：藏起来会让两个宿主看起来不一样（一个能加、一个不能），
    /// 而"灰着 + 没有提示"是自检里裸控件的正常状态。两个宿主都在构造函数里接线，
    /// 而列表是延后到空闲那一轮才建的，所以接线一定早于这里读 <see cref="AddGoRequested"/>。
    /// </summary>
    private Button BuildAddRow()
    {
        var add = new Button
        {
            Content = BarStrings.GoAdd,
            HorizontalAlignment = HorizontalAlignment.Left,
            Margin = new Thickness(6, 2, 6, 2),
            Padding = new Thickness(10, 3, 10, 3),
            FontSize = 12,
            IsEnabled = AddGoRequested != null,
            ToolTip = BarStrings.GoEditorHint,
        };

        add.Click += (_, _) =>
        {
            try
            {
                GoEntry? go = AddGoRequested?.Invoke();
                if (go == null) return;             // 用户取消

                /* token 追加进勾选集放这里，不交给宿主 —— 两个宿主各写一遍就会有一边忘。
                 * 宿主那边负责的是"把它写进哪份 BarSettings、什么时候落盘"。 */
                AddChecked(go.Id);
            }
            catch (Exception ex)
            {
                CoreLog.Error("添加直达失败", ex);
            }
        };

        return add;
    }

    /// <summary>一个分类标题 + 它的勾选框（WrapPanel 横着铺，扫一眼就能找到）。</summary>
    private void AddGroup(string title, IReadOnlyList<BarEngineItem> items)
    {
        _list.Children.Add(new TextBlock
        {
            Text = title,
            FontSize = 12,
            FontWeight = FontWeights.SemiBold,
            Margin = new Thickness(6, 10, 6, 4),
            Foreground = Res("Brush.TextTertiary", Color.FromRgb(0x8A, 0x90, 0x9A)),
        });

        var wrap = new WrapPanel { Margin = new Thickness(6, 0, 6, 4) };
        foreach (BarEngineItem item in items) wrap.Children.Add(BuildCheck(item));
        _list.Children.Add(wrap);
    }

    private UIElement BuildCheck(BarEngineItem item)
    {
        var box = new CheckBox
        {
            Content = item.Name,
            FontSize = 12,
            Margin = new Thickness(0, 2, 14, 2),
            Tag = item.Name,
            IsChecked = _checked.Contains(item.Name),
            Foreground = Res("Brush.TextPrimary", Colors.Black),
            VerticalContentAlignment = VerticalAlignment.Center,
        };

        /* hotkey 类（26 条）现在**真的会按键**（<c>HotkeyActions</c>），所以不再灰掉。
         * 上一版把 IsEnabled 设成 false 是因为"没有快捷键登记表，点了没反应" ——
         * 那个理由现在不成立了，继续灰着只会让用户永远选不到本来能用的格子。
         *
         * 但提示必须留着：这是唯一一组会往**用户当前窗口**发键盘的引擎，
         * 和"打开一个网页"完全不是一个量级的副作用。 */
        if (item.IsHotkey && !string.IsNullOrWhiteSpace(item.Hotkey))
        {
            /* 用规范化写法（Win+Shift+S）而不是数据里的原文（win+shift+s）：
             * 提示里要显示的是"你键盘上那三个键"，大小写是给人看的。 */
            string combo = HotkeyCombo.Normalize(item.Hotkey);
            box.ToolTip = string.Format(BarStrings.HotkeyTipFormat,
                combo.Length > 0 ? combo : item.Hotkey);
        }

        box.Checked += (_, _) =>
        {
            LastTouched = item.Name;
            _checked.Add(item.Name);
            RefreshSummary();
            Changed?.Invoke();
        };
        box.Unchecked += (_, _) =>
        {
            LastTouched = item.Name;
            _checked.Remove(item.Name);
            RefreshSummary();
            Changed?.Invoke();
        };

        /* 识别类格子多一个「模型…」：这一格并行跑哪几家，跟着**格子**走而不是跟着全局走。
         *
         * 为什么只给识别类加：其余引擎要么打开网址、要么按键，都没有"跑哪几家"这回事；
         * 给 780 条每条都挂一个按钮会把这个 WrapPanel 撑成一行行按钮墙（这一片是横着铺的，
         * 每个控件多 40px，可见条目数会掉一半）。
         *
         * 为什么按钮在勾选框**右边**、同一个 StackPanel 里：`SelectIn` / `SyncIn` 都会递归
         * 进 Panel，所以"全选"和回填仍然找得到里面那个 CheckBox —— 换成一个 Grid 或
         * 平级塞进 WrapPanel 就得同步改那两处的遍历，漏一处就是"全选漏掉识别"。 */
        if (!item.IsOcr) return box;

        var row = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        row.Children.Add(box);

        var peers = new Button
        {
            Content = BarStrings.PeersCell,
            FontSize = 11,
            Padding = new Thickness(6, 0, 6, 0),
            Margin = new Thickness(0, 0, 10, 0),
            VerticalAlignment = VerticalAlignment.Center,
            ToolTip = string.Format(BarStrings.PeersCellTip, item.Name),
            IsEnabled = PeersRequested != null,
        };
        peers.Click += (_, _) =>
        {
            try
            {
                PeersRequested?.Invoke(item);
            }
            catch (Exception ex)
            {
                CoreLog.Error("打开按格多模型设置失败", ex);
            }
        };
        row.Children.Add(peers);

        return row;
    }

    /// <summary>回填时把集合状态刷到已有的勾选框上（不触发 Changed）。</summary>
    private void SyncIn(UIElement element)
    {
        switch (element)
        {
            case CheckBox box when box.Tag is string name:
                box.IsChecked = _checked.Contains(name);
                break;
            case Panel panel:
                foreach (UIElement child in panel.Children) SyncIn(child);
                break;
        }
    }

    /// <summary>递归把一类容器里的 CheckBox 全勾/全不勾（分类是"标题 + WrapPanel"两层）。</summary>
    private static void SelectIn(UIElement element, bool on)
    {
        switch (element)
        {
            /* `when box.IsEnabled` 不能省，原因见类注释（全选会把灰掉的 hotkey 引擎塞进去）。 */
            case CheckBox box when box.IsEnabled:
                box.IsChecked = on;
                break;
            case Panel panel:
                foreach (UIElement child in panel.Children) SelectIn(child, on);
                break;
        }
    }

    private Brush Res(string key, Color fallback)
    {
        try { if (TryFindResource(key) is Brush b) return b; }
        catch (Exception ex) { CoreLog.Swallow(ex, "取主题画刷 " + key); }
        var solid = new SolidColorBrush(fallback);
        solid.Freeze();
        return solid;
    }
}
