using System;
using System.Collections.Generic;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using InputPlus.Core;
using InputPlus.Core.Bar;

namespace InputPlus.UI.Controls;

/// <summary>
/// 引擎勾选列表：3 个「动作」+ 27 类 777 条内置引擎 + 用户自建引擎 + 智能直达，
/// 带摘要行和全选 / 全不选。
///
/// ## 为什么抽成控件
///
/// 它有两个宿主：托盘「划词横条…」打开的独立窗口，和主窗口左侧新增的
/// 「划词搜索」页。同一份列表写两遍，迟早一边加了动作、另一边没加 ——
/// 而这类漏项在界面上看不出来（只是少几行），只在用户把横条清空再全选一遍时才炸：
/// 那三个动作不是数据里的条目，漏掉就永久消失。
///
/// 所以"列表长什么样、勾选怎么算"只有这一份实现，两个宿主只负责给一份初值、
/// 给一份配置（<see cref="Bar"/>）和决定要不要显示「自定义图标…」按钮。
///
/// ## 一条不能省的判定
///
/// <see cref="SelectIn"/> 里的 <c>when box.IsEnabled</c>：灰掉的那些条目程序化改
/// <c>IsChecked</c> 照样会触发 <c>Checked</c> 事件，所以"全选"会把它们一并塞进勾选集合
/// → 落盘 → 横条上多出点了毫无反应的图标。用户点"全选"是最顺手的动作，这个坑必踩。
/// （26 条 hotkey 从 T02 起**真的会按键**，已经不再灰掉；这条判定为将来任何"灰掉"
/// 的条目继续留着。）
///
/// ## 勾选状态按 **token** 记，不按名字
///
/// 自建引擎与直达条目在 <see cref="BarSettings.Items"/> 里是 <c>c:xxx</c> / <c>g:xxx</c>，
/// 而内置条目"名字就是 token"。统一走 <see cref="BarEntries.TokenOf"/> 之后，
/// <see cref="SelectedIds"/> 交出去的那串东西**可以直接写回配置**，
/// 不需要任何一处再把 id 与名字映射回去。
/// </summary>
public sealed class BarEnginePicker : UserControl
{
    /// <summary>当前勾选的 token。用集合而不是遍历 780 个 CheckBox 判断。</summary>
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

    /// <summary>
    /// 点了「＋ 新建引擎…」（自建引擎 P0-6）。
    ///
    /// 宿主开 <c>EngineEditorWindow</c>，把结果写进**自己那份** <see cref="BarSettings"/>：
    /// 活配置（<c>SelectionView</c>）写 <c>CustomEngines</c> + <c>Items</c> 并落盘；
    /// 副本（<c>BarSettingsWindow</c>）只写 <c>_draft</c>，点保存才生效。
    /// 返回新建的那条（取消 = null）；控件负责把它并进勾选集（见 <see cref="AddChecked"/>）。
    /// </summary>
    public event Func<EngineDef?>? AddEngineRequested;

    /// <summary>
    /// 当前横条配置，**只读**用（两件事）：
    /// <list type="number">
    ///   <item>清单的来源（<see cref="BarEntries.VisibleEngines"/> 要它才能列出 c:/g:）；</item>
    ///   <item><see cref="SelectedIds"/> 里"保存前的顺序"（用户摆好的那一排）。</item>
    /// </list>
    ///
    /// <para>
    /// ⚠ 必须在 <see cref="EnsureBuilt"/> **之前**设好：清单是一次性建成的
    /// （780 行 CheckBox 要几百毫秒），之后再换配置不会重建 ——
    /// 新建的条目走 <see cref="AddChecked"/> 直接进勾选集合，不依赖清单里有没有那一行。
    /// </para>
    /// </summary>
    public BarSettings? Bar { get; set; }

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
    /// 用户最近勾/取消勾的那一格，**值是 token**（内置 = 名字、自建 = <c>c:slug</c>、
    /// 直达 = <c>g:xxxx</c>）。图标编辑器默认打开它 ——
    /// 780 个复选框里找一个引擎很费劲，用户刚点过的那一格就是他正在看的那个。
    ///
    /// <para>
    /// 为什么必须是 token 而不是显示名：图标覆盖表 / 内缩表从 T04c 起按
    /// <see cref="BarEngineItem.Key"/> 取键。传名字的话自建引擎换的图标
    /// 会写到一个谁也读不到的表项上，症状是"换了图标一重启又回去"。
    /// </para>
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

            /* ★ 列表第一行是「＋ 添加直达…」「＋ 新建引擎…」，排在三个动作之前。
             *
             * 为什么不放在头部那排按钮里：头部已经有摘要 + 自定义图标 + 全选 + 全不选，
             * 再塞两个就挤成一行看不懂的小按钮（而这一页在窄窗口下还是可缩的）。
             * 更重要的是它们属于"往清单里加一格"，跟下面那一整片勾选框是一件事 ——
             * 放在清单顶上，用户扫到第一行就知道"这里能加东西"。
             *
             * 代价：清单滚下去之后它会被滚走。加条目是低频动作，用户回到顶部才做，
             * 可以接受；而把它做成吸顶行要另加一层 DockPanel + 分隔线，不值得。 */
            _list.Children.Add(BuildAddRow());

            /* ★ 清单的来源只有一处：<see cref="BarEntries.VisibleEngines"/>。
             *
             * 它 = 三个动作 + 27 类 777 条内置（目录顺序）+ 自建引擎 + 智能直达。
             * 以前这里自己拼"Actions + Categories"，于是 c:/g: **根本不在清单里** ——
             * 用户建完了也看不到、勾不上、取消不掉（取消之后还会被 merge 补回来）。
             *
             * 分组仍按 <see cref="BarEngineItem.Category"/> 走（内置条目的 Category 是转换时
             * 补进去的，动作那三条是「动作」），自建/直达按 <see cref="BarEntries.SourceOf"/>
             * 各归一组。分组顺序 = 首次出现的顺序 = 目录顺序，用户看到的那一排没变。 */
            var order = new List<string>();
            var buckets = new Dictionary<string, List<BarEngineItem>>(StringComparer.Ordinal);

            foreach (BarEngineItem item in BarEntries.VisibleEngines(Bar))
            {
                string title = GroupTitleOf(item);
                if (!buckets.TryGetValue(title, out List<BarEngineItem>? bucket))
                {
                    bucket = new List<BarEngineItem>();
                    buckets[title] = bucket;
                    order.Add(title);
                }
                bucket.Add(item);
            }

            foreach (string title in order)
            {
                List<BarEngineItem> items = buckets[title];
                if (items.Count == 0) continue;
                AddGroup(title + "（" + items.Count + "）", items);
            }

            RefreshSummary();
        }
        catch (Exception ex)
        {
            CoreLog.Error("构建引擎勾选列表失败", ex);
        }
    }

    /// <summary>
    /// 一条条目归到哪一组。判来源用 <see cref="BarEntries.SourceOf"/>（纯语法判定），
    /// 内置条目退回它自己的 <see cref="BarEngineItem.Category"/>。
    /// </summary>
    private static string GroupTitleOf(BarEngineItem item)
    {
        string source = BarEntries.SourceOf(BarEntries.TokenOf(item));
        if (source == "custom") return BarStrings.CustomGroup;
        if (source == "go") return BarStrings.GoGroup;

        string category = (item.Category ?? "").Trim();
        return category.Length > 0 ? category : BarStrings.MiscGroup;
    }

    /// <summary>
    /// 回填勾选（宿主读配置之后调，**传 <see cref="BarSettings.Items"/> 原样**）。
    /// 列表还没建也能调，建的时候按集合勾上。
    ///
    /// 参数是 token 而不是"引擎名"：<c>c:xxx</c> / <c>g:xxx</c> 也在里面，
    /// 而 <c>|</c>（分隔线）与各种脏 token 也在里面 —— 它们没有勾选框，
    /// 于是既不显示也点不动，但会原样留在集合里、被 <see cref="SelectedIds"/>
    /// 的第一遍原样带回去（这正是"保存一次不该动横条"的前提）。
    /// </summary>
    public void SetChecked(IEnumerable<string> tokens)
    {
        _checked.Clear();
        foreach (string token in tokens) _checked.Add(token);

        if (!_built) { RefreshSummary(); return; }

        foreach (UIElement child in _list.Children) SyncIn(child);
        RefreshSummary();
    }

    /// <summary>
    /// 把一条 token 并进勾选集合（新建直达 / 新建引擎之后调，
    /// 见 <see cref="AddGoRequested"/> 与 <see cref="AddEngineRequested"/>）。
    ///
    /// 为什么"并进集合"就够：<see cref="SelectedIds"/> 会把它写回配置，
    /// 宿主那边负责"把它加进哪份 <see cref="BarSettings"/>、什么时候落盘"。
    ///
    /// 已知边界：清单里**没有**对应的勾选框（清单是一次性建成的），
    /// 所以「全不选」清不掉它 —— 那一格要重启设置页才会出现在清单里。
    /// 这是有意的取舍：为了"新建完立刻能在清单里看到"而重建 780 行 CheckBox
    /// （几百毫秒的白屏）不值得，而新建完的条目在横条上是立刻可见的。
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
    /// 按勾选状态算出条目清单。<b>只认内置条目</b>（名字即 token）。
    ///
    /// 顺序按**目录顺序**（HashSet 无序，所以用 <see cref="BarCatalog.Everything"/> 筛一遍）。
    /// ★ 必须遍历 Everything 而不是 All：三个动作不在 All 里，只走 All 的话
    /// **每次保存都会静默丢掉它们**。
    ///
    /// ★ 必须去重：内嵌的 <c>bar-engines.json</c> 里有 9 行是**同名同 URL 的重复**
    /// （知乎、微博、Twitter、StackOverflow…在多个分类里各列一条 —— Quick Achieve
    /// 原数据就是这么写的，删掉任何一条都等于改人家的数据）。勾选状态按 token 记，
    /// 所以三条「知乎」永远同进同出；不过滤的话 <c>Items</c> 里会存进三条一样的名字，
    /// 横条上就真的画出三个一模一样的图标。
    ///
    /// <para>
    /// ⚠ <b>它不返回 <c>c:</c> / <c>g:</c></b>：自建引擎与直达条目不在
    /// <see cref="BarCatalog.Everything"/> 里，按名字筛永远筛不到。
    /// "保存横条"这条路径必须用 <see cref="SelectedIds"/>；本方法只留给
    /// 「按应用规则」那几处（那份列表本来就是引擎名，语义不同）。
    /// </para>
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
    /// 按勾选状态算出 **token 清单**（可以直接写回 <see cref="BarSettings.Items"/>）。
    ///
    /// <para>
    /// 与 <see cref="SelectedNames"/> 的唯一区别：这条会带上 <c>c:</c> / <c>g:</c>。
    /// 不换的话自建引擎与直达条目在设置页里"永远勾不上，也永远取消不掉"——
    /// 取消之后还会被 <see cref="BarCatalog.MergeKeepingSeparators"/> 当悬空 token 补回来。
    /// </para>
    ///
    /// <para>
    /// <b>顺序不是目录顺序，而是"保存前清单的顺序"</b>，这一点很关键：
    /// 旧实现每次保存都把内置条目重排成目录顺序，于是用户把「百度」拖到第二个位置、
    /// 改一次透明度之后它又跳回去了（分隔线的锚点还在原处，看起来像"顺序自己变了"）。
    /// 现在 ① 先按 <see cref="BarSettings.Items"/> 走一遍（勾着的原样留下，分隔线的位置、
    /// 用户摆的先后、合法的重复条目全都保住），② 再把"勾了但清单里还没有"的按目录顺序
    /// 追加到末尾 —— 新勾的东西落在最后，与旧行为一致。
    /// </para>
    /// </summary>
    public List<string> SelectedIds()
    {
        var items = new List<string>();
        var emitted = new HashSet<string>(StringComparer.Ordinal);

        /* ① 保存前的顺序。注意这里**不判重复**：`["百度","百度"]` 是合法布局
         * （用户就想要两个百度分属两组），去重会让他的横条少一格。 */
        if (Bar?.Items != null)
        {
            foreach (string? raw in Bar.Items)
            {
                string token = (raw ?? "").Trim();
                if (token.Length == 0) continue;
                if (!_checked.Contains(token)) continue;   // 用户取消了勾选
                emitted.Add(token);
                items.Add(token);
            }
        }

        /* ② 勾了但清单里还没有的（新勾的内置引擎、刚建的自建引擎/直达）。 */
        foreach (BarEngineItem item in BarEntries.VisibleEngines(Bar))
        {
            string token = BarEntries.TokenOf(item);
            if (token.Length == 0) continue;
            if (!_checked.Contains(token)) continue;
            if (emitted.Contains(token)) continue;
            emitted.Add(token);
            items.Add(token);
        }
        return items;
    }

    /// <summary>
    /// 摘要的两个数字：**当前清单里**勾了几个 / 一共几个（都按 token 去重）。
    ///
    /// 为什么分母不能是常量：清单从 T04c 起包含自建引擎与直达条目，
    /// 用户加一条分母就该 +1。旧实现把它算成 <c>static readonly</c> 的
    /// <c>DistinctCount</c>（780 行去重后的 771）—— 换源之后那个数字直接说错话。
    ///
    /// 为什么分子也要筛一遍：<c>_checked</c> 里装着 <see cref="BarSettings.Items"/>
    /// 的**全部** token，包括分隔线 <c>|</c>、已删掉定义的自建引擎、
    /// 手改 json 写坏的名字。那些都不是清单里的一行，算进分子会得到 "772 / 771"。
    /// </summary>
    private (int Checked, int Total) SummaryCounts()
    {
        var tokens = new HashSet<string>(StringComparer.Ordinal);
        foreach (BarEngineItem item in BarEntries.VisibleEngines(Bar))
        {
            string token = BarEntries.TokenOf(item);
            if (token.Length > 0) tokens.Add(token);
        }

        int checkedCount = 0;
        foreach (string token in _checked)
        {
            if (tokens.Contains(token)) checkedCount++;
        }
        return (checkedCount, tokens.Count);
    }

    public void SetAll(bool on)
    {
        foreach (UIElement child in _list.Children) SelectIn(child, on);
        RefreshSummary();
        Changed?.Invoke();
    }

    public void RefreshSummary()
    {
        (int checkedCount, int total) = SummaryCounts();
        _summary.Text = BarStrings.SummaryPrefix + checkedCount + " / " +
                        total + " 个（其中前 " +
                        BarCatalog.Actions.Count + " 个是动作）";
    }

    /// <summary>
    /// 清单第一行的两个入口：「＋ 添加直达…」「＋ 新建引擎…」。
    ///
    /// 宿主没接线时**灰着**而不是藏起来：藏起来会让两个宿主看起来不一样（一个能加、一个不能），
    /// 而"灰着 + 没有提示"是自检里裸控件的正常状态。两个宿主都在构造函数里接线，
    /// 而列表是延后到空闲那一轮才建的，所以接线一定早于这里读那两个事件。
    ///
    /// 返回的是一个横排容器（不再是单个 Button）：两个入口并排，语义上属于同一行
    /// "往清单里加一格"，分成两行会把下面三个动作顶得更远。
    /// </summary>
    private UIElement BuildAddRow()
    {
        var row = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(6, 2, 6, 2) };

        var addGo = new Button
        {
            Content = BarStrings.GoAdd,
            Margin = new Thickness(0, 0, 6, 0),
            Padding = new Thickness(10, 3, 10, 3),
            FontSize = 12,
            IsEnabled = AddGoRequested != null,
            ToolTip = BarStrings.GoEditorHint,
        };
        addGo.Click += (_, _) =>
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
        row.Children.Add(addGo);

        var addEngine = new Button
        {
            Content = BarStrings.EngineAdd,
            Padding = new Thickness(10, 3, 10, 3),
            FontSize = 12,
            IsEnabled = AddEngineRequested != null,
            ToolTip = BarStrings.EngineAddTip,
        };
        addEngine.Click += (_, _) =>
        {
            try
            {
                EngineDef? def = AddEngineRequested?.Invoke();
                if (def == null || def.Id.Length == 0) return;
                AddChecked(def.Id);
            }
            catch (Exception ex)
            {
                CoreLog.Error("新建引擎失败", ex);
            }
        };
        row.Children.Add(addEngine);

        return row;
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
        /* 一条条目的身份是 **token**（内置 = 名字，自建 = c:slug，直达 = g:xxxx）。
         * Tag 用它，勾选集合也用它 —— 这样"清单里勾的"和"写回 Items 的"
         * 是同一个字符串，不需要任何一处再做 id↔名字 的映射。 */
        string token = BarEntries.TokenOf(item);
        if (token.Length == 0) token = item.Name;

        var box = new CheckBox
        {
            Content = item.Name,
            FontSize = 12,
            Margin = new Thickness(0, 2, 14, 2),
            Tag = token,
            IsChecked = _checked.Contains(token),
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
        else if (item.IsGo)
        {
            /* 直达条目点下去是**启动一个外部东西**（程序/文件夹/网址）——
             * 与"打开一个网页"不是一回事，提示里说清楚目标是什么。 */
            box.ToolTip = string.Format(BarStrings.GoCheckedTipFormat, item.Name);
        }

        box.Checked += (_, _) =>
        {
            /* LastTouched 传的是 token 而不是显示名：图标编辑器的覆盖表/内缩表
             * 从 T04c 起按 item.Key 取键（内置 Key == Name，老数据一字不变），
             * 而自建引擎的 Key 是 c:slug —— 传名字会让它"换了图标一重启又回去"。 */
            LastTouched = token;
            _checked.Add(token);
            RefreshSummary();
            Changed?.Invoke();
        };
        box.Unchecked += (_, _) =>
        {
            LastTouched = token;
            _checked.Remove(token);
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
            /* Tag 是 token（见 BuildCheck）：内置条目 token == 名字，所以
             * 旧配置（Items 里全是名字）回填的结果逐字不变。 */
            case CheckBox box when box.Tag is string token:
                box.IsChecked = _checked.Contains(token);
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
