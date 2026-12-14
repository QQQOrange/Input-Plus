using System;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Net;
using System.Net.Http;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Threading;
using InputPlus.Core.Icons;
using InputPlus.Core.Qbar;
using InputPlus.Core.Qbar.Content;
using InputPlus.Core.Qbar.Search;
using InputPlus.Core.Settings;
using InputPlus.Core.Suggestions;
using InputPlus.UI.Controls;
using InputPlus.UI.Windows;

namespace InputPlus.UI.Views;

public partial class QbarSettingsView : UserControl
{
    private AppHost? _host;
    private string _tab = "search";
    private QEntry? _editing;
    private bool _suppress;

    private readonly DispatcherTimer _titleTimer;
    private int _titleToken;

    /* 文件搜索的页内目录：(卡片, 目录按钮)。点按钮滚到卡片，滚动时反过来点亮按钮。 */
    private readonly List<(FrameworkElement Card, Button Chip)> _toc = new();
    private bool _tocSyncing;

    /* 文件索引是后台建的，界面上追进度用；只在这一页活着的时候跑，建完就停。 */
    private DispatcherTimer? _indexTimer;

    /* 正文索引重建的进度：用户点「重建正文索引」才起表，收尾即停。
     * 和 _indexTimer 分开是必要的 —— 两套索引互不相干（重建一个不动另一个），
     * 共用一块表会互相 Stop 掉对方的进度。 */
    private DispatcherTimer? _contentProgressTimer;

    /* RequestRebuild 从"点了按钮"到"真的开始抽"中间还有一段阻塞动作
     * （等抽取线程退出最多 3 秒 + 删旧目录最多 3 × 300ms），这段时间 Building 仍是 false。
     * 没有这个标志的话，第一次 500ms 就会误判"已停"并把结论写错。 */
    private bool _contentRebuildPending;
    private long _contentRebuildRequestTick;

    /// <summary>等 RequestRebuild 真正把构建线程拉起来的最长时间（毫秒）。</summary>
    private const int ContentRebuildPendingWaitMs = 12_000;

    private static readonly HttpClient TitleHttp = new() { Timeout = TimeSpan.FromSeconds(4) };

    static QbarSettingsView()
    {
        try
        {
            TitleHttp.DefaultRequestHeaders.UserAgent.ParseAdd(
                "Mozilla/5.0 (Windows NT 10.0; Win64; x64) InputPlus/1.0");
        }
        catch { }
    }

    private static readonly string[] Palette =
    {
        "#2B6CF6", "#6C4CF6", "#22C1E8", "#1F9D62", "#D9822B", "#E5484D", "#111827", "#8A93A6",
    };

    public QbarSettingsView()
    {
        InitializeComponent();
        BuildFileToc();

        /* 分类 = 只搜哪一列。列头是「关键字 / 内容 / 备注」三列，这里给「关键字 / 备注」
         * 两个精确列 + 一个「全部」；「内容」（网址 / 命令那一列）不单列成分类 ——
         * 它长得像路径，用户想按它找时通常直接粘贴一段，在「全部」里就能命中。
         *
         * 默认停在「全部」，用的仍是 QEntry.Matches（自检验的就是它）：
         * 这一页的常用姿势是"记不住关键字就按中文备注找"，默认收窄成只搜关键字
         * 等于把这个用法删掉。 */
        FilterSearch.SetCategories(
            new SearchCategory(Loc.T("全部"), "all"),
            new SearchCategory(Loc.T("关键字"), "key"),
            new SearchCategory(Loc.T("内容"), "value"),
            new SearchCategory(Loc.T("备注"), "comment"));

        _titleTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(700) };
        _titleTimer.Tick += async (_, _) =>
        {
            _titleTimer.Stop();
            await FillWebTitleAsync();
        };

        /* 页面是按需创建、可被整体丢弃重建的（切语言、Caps+F5 重新加载、恢复默认设置）。
         * 定时器是**长**生命周期的：不停表就等于每重建一次页面多一个孤儿定时器，
         * 它们还会继续改那棵已经没人看的可视树。和 BackupView 的退订是同一个坑。 */
        Unloaded += (_, _) => StopContentProgressWatch();
    }

    /// <summary>
    /// 渲染/自检用：按 Tag 切标签。
    /// 「文件搜」页平时是折叠的，不做这一步，回归截图里永远看不到它 ——
    /// 排坏了也没人发现。
    /// </summary>
    internal void SelectTabForRender(string tag)
    {
        foreach (object item in Tabs.Items)
        {
            if (item is TabItem t && (t.Tag as string) == tag)
            {
                Tabs.SelectedItem = t;
                break;
            }
        }
        UpdateLayout();
    }

    /// <summary>渲染用：把「文件搜」面板滚到指定比例（0=顶 1=底），回归要看到下半部分。</summary>
    internal void ScrollFilesToForRender(double ratio)
    {
        FileScroll.UpdateLayout();
        FileScroll.ScrollToVerticalOffset(FileScroll.ScrollableHeight * ratio);
        FileScroll.UpdateLayout();
    }

    /// <summary>渲染用：直接滚到某张卡（按目录索引 0..4），方便逐卡截图核对。</summary>
    internal void ScrollFilesToCardForRender(int index)
    {
        if (index < 0 || index >= _toc.Count) return;
        ScrollToCard(_toc[index].Card);
        UpdateLayout();
    }

    /// <summary>
    /// 渲染用：选中条目表里的第 N 行（0 起），用来拍"选中态"到底长什么样。
    /// 选中样式是非交互的、只能靠眼睛看的东西：换个圆角/换个底色，截图是唯一证据。
    /// </summary>
    internal void SelectEntryForRender(int index)
    {
        if (EntryGrid == null) return;
        if (index < 0 || index >= EntryGrid.Items.Count) return;
        EntryGrid.SelectedIndex = index;
        if (EntryGrid.SelectedItem != null)
            EntryGrid.ScrollIntoView(EntryGrid.SelectedItem);
        UpdateLayout();
    }

    /// <summary>渲染用：把右栏滚到底，「文件搜索」那张卡在下面。</summary>
    internal void ScrollRightToEndForRender()
    {
        RightScroll.UpdateLayout();
        RightScroll.ScrollToEnd();
    }

    public void Initialize(AppHost host)
    {
        _host = host;
        BuildSwatches();
        /* 列宽拖动把手只挂一次：Initialize 会随页面切换反复调用，
           同一个事件挂两遍会让每次拖动都排两条保存。 */
        if (!_widthHookInstalled)
        {
            _widthHookInstalled = true;
            EntryGrid.AddHandler(
                System.Windows.Controls.Primitives.Thumb.DragCompletedEvent,
                new System.Windows.Controls.Primitives.DragCompletedEventHandler(OnColumnGripperDragCompleted),
                handledEventsToo: true);
        }
        Tabs.SelectedIndex = 0;
        _tab = "search";        // 重新进设置页一律从「搜索指令」开始，别停在上次的标签
        /* 顶部说明卡的右边距 = **主题里滚动条的宽度**（7 DIP）。
           右栏是一个常驻滚动条的 ScrollViewer，卡片因此比整栏窄一条滚动条；
           说明卡跟着让出同样的宽度，两张卡的右边缘才落在同一条竖线上。
           以前这里用的是 SystemParameters.VerticalScrollBarWidth（系统默认 17），
           滚动条收窄到 7 之后就多让了 10 DIP —— 用户截图里那条空带就是这么来的。 */
        if (IntroCard != null)
            IntroCard.Margin = new Thickness(0, 0, ThemeMetrics.ScrollBarWidth, 14);
        ApplyEntryColumnWidths();   // 用户拖过的列宽先摆回去，再灌数据
        Refresh();
    }

    private void BuildSwatches()
    {
        ColorSwatches.Items.Clear();
        foreach (var color in Palette)
        {
            var btn = new Button
            {
                Width = 30,
                Height = 30,
                Margin = new Thickness(0, 0, 7, 7),
                Background = (Brush)new BrushConverter().ConvertFromString(color)!,
                BorderThickness = new Thickness(2),
                BorderBrush = Brushes.Transparent,
                Cursor = System.Windows.Input.Cursors.Hand,
                Tag = color,
                ToolTip = color,
            };
            btn.Template = (ControlTemplate)FindResource("SwatchTemplate");
            btn.Click += (_, _) =>
            {
                if (_host == null) return;
                _host.Settings.Qbar.AccentColor = color;
                _host.SaveSettings();
                MarkSelectedSwatch();
            };
            ColorSwatches.Items.Add(btn);
        }
    }

    private void MarkSelectedSwatch()
    {
        if (_host == null) return;
        string current = _host.Settings.Qbar.AccentColor;
        foreach (Button b in ColorSwatches.Items)
        {
            bool sel = string.Equals(b.Tag as string, current, StringComparison.OrdinalIgnoreCase);
            b.BorderBrush = sel ? (Brush)FindResource("Brush.TextPrimary") : Brushes.Transparent;
        }
    }

    public void Refresh()
    {
        if (_host == null) return;
        _suppress = true;
        ListCountSlider.Value = _host.Settings.Qbar.ListCount;
        RecentCountSlider.Value = _host.Settings.Qbar.RecentCount;
        UpdateRecentCountLabel();
        /* 面板不透明度 / 背景模糊两个滑杆已删除（2026-11-30）。
         * 原因：这两档在真机上怎么拖都看不出区别 —— 观感由系统亚克力那层决定，
         * 而它在 Win11 26H1 上已退化成"填一块实心浅色"，WPF 那层薄雾叠上去
         * 肉眼分不出来。参数改成固定值，见 QbarOptions.FixedPanelOpacity /
         * FixedBlurStrength；界面不再摆"调了也没用"的旋钮。 */
        /* 面板材质：默认 / 液态磨砂（原生 D3D11 玻璃层）。 */
        bool liquid = _host.Settings.Qbar.IsLiquid;
        MaterialLiquid.IsChecked = liquid;
        MaterialDefault.IsChecked = !liquid;
        RefreshLiquidPanel();
        /* 这 10 个滑杆显示的是「自定义」档存的参数（预设档下整块隐去，值照旧保留，
         * 下次切进自定义就从这里接上）。 */
        PushLiquidCustomToSliders(_host.Settings.Qbar);
        /* 饱和度 / 亮度两项已经并进"材质档位"（由预设决定），界面不再单独给滑杆 ——
         * 它们不是"调一点就好看"的东西，摆出来只会让人以为没生效。 */
        SelectLiquidPreset(_host.Settings.Qbar.LiquidPreset);
        UpdateLiquidLabels();
        FontSizeSlider.Value = _host.Settings.Qbar.TextFontSize;
        UpdateFontPreview();
        ShowIconsBox.IsChecked = _host.Settings.Qbar.ShowIcons;
        ImeOnOpenBox.IsChecked = _host.Settings.Qbar.SwitchToEnglishOnOpen;
        ImeBackBox.IsChecked = _host.Settings.Qbar.SwitchBackOnEngine;
        UpdatePositionLabel();

        /* 联想参数也是“控件跟随设置”，不是反过来：
           设置文件里可能被手改成超范围的值，这里顺手夹到界面允许的区间，
           免得滑杆位置和真实请求参数对不上。 */
        SuggestEnabledBox.IsChecked = _host.Settings.Qbar.SuggestEnabled;
        SelectSuggestEngine(_host.Settings.Qbar.SuggestEngine);
        LoadSuggestCustom();
        SuggestMaxSlider.Value = Math.Clamp(_host.Settings.Qbar.SuggestMax, 1, 10);
        SuggestTimeoutSlider.Value = Math.Clamp(_host.Settings.Qbar.SuggestTimeoutMs, 200, 5000);
        SuggestCacheSlider.Value = Math.Clamp(_host.Settings.Qbar.SuggestCacheMinutes, 0, 1440);
        UpdateSuggestLabels();
        RefreshFileDialogBar();
        RefreshSuggestions();

        /* 语义层开关：控件跟随设置，越界值夹回界面允许的区间（设置文件可能被手改）。 */
        QbarSearchOptions sem = _host.Settings.Qbar.Search;
        SemanticRulesBox.IsChecked = sem.RulesEnabled;
        // 后端固定为进程内索引（见 QbarSearchOptions.Backend），这一页只显示只读说明，没有开关。
        if (SemanticBackendNote != null) SemanticBackendNote.Visibility = Visibility.Visible;
        SemanticBuiltinRulesBox.IsChecked = sem.BuiltinRulesEnabled;
        SemanticPinyinBox.IsChecked = sem.PinyinEnabled;
        SemanticFacetsBox.IsChecked = sem.FacetsEnabled;
        SemanticHistoryBox.IsChecked = sem.HistoryEnabled;
        SemanticDebugBox.IsChecked = sem.DebugPanel;
        SemanticWindowSlider.Value = Math.Clamp(sem.MaxCandidates, 200, 20000);
        SemanticDebounceSlider.Value = Math.Clamp(sem.DebounceMs, 0, 200);
        UpdateSemanticLabels();
        _suppress = false;
        MarkSelectedSwatch();
        ShowFilesTab(_tab == "files" || _tab == "middle");
        LoadEntries();
        RefreshFilterList(rebindEditor: true);
        RefreshRuleList(rebindEditor: true);
        RefreshIndexStatus();
        RefreshContentCard();
    }

    private List<QEntry> CurrentList() => _tab switch
    {
        "run" => _host!.Settings.Run,
        "web" => _host!.Settings.Web,
        "pinned" => _host!.Settings.Qbar.Pinned,
        _ => _host!.Settings.Search,
    };

    private void LoadEntries()
    {
        if (_host == null) return;
        // 「文件搜」标签没有条目列表：左边那块整块让给了过滤器/优先级编辑器。
        if (_tab == "files") return;
        _editing = null;
        _suppress = true;
        EntryGrid.ItemsSource = null;

        // 过滤：按关键字 / 备注 / 内容模糊匹配，大小写不敏感。
        // 这样内置 300 多个引擎也能很快找到想要的那个。
        // 匹配规则抽在 QEntry.Matches 里，自检能直接验；分类下拉选具体列时走 MatchesEntry。
        string filter = FilterSearch?.SearchText?.Trim() ?? "";
        var all = CurrentList().ToList();
        /* 默认搜索引擎原来是列表里单独的一行（备注"默认搜索"）。现在那行不再出现，
         * 改成正牌必应行上的「默认」徽标 —— 同一个引擎没必要占两行。
         * 这个 Key 必须在过滤掉之前取出来。 */
        string defaultEngineKey = "";
        QEntry? defaultEngineRow = null;
        if (_tab == "search")
        {
            defaultEngineRow = all.FirstOrDefault(x =>
                string.Equals((x.Comment ?? "").Trim(), "默认搜索", StringComparison.Ordinal));
            defaultEngineKey = (defaultEngineRow?.Key ?? "").Trim();
            if (defaultEngineKey.Length > 0)
                all = all.Where(x => !string.Equals((x.Comment ?? "").Trim(), "默认搜索", StringComparison.Ordinal)).ToList();

            /* 必应相关条目换成"默认引擎那一行"的图标：同一个引擎两种图标只会让人以为是两家。
             * 只改内存里的显示副本，不动用户的设置文件。 */
            if (defaultEngineRow != null && !string.IsNullOrWhiteSpace(defaultEngineRow.EngineIcon))
            {
                string host = HostOf(defaultEngineRow.Value);
                foreach (var e in all)
                {
                    if (ReferenceEquals(e, defaultEngineRow)) continue;
                    if (host.Length > 0 && string.Equals(HostOf(e.Value), host, StringComparison.OrdinalIgnoreCase))
                        e.EngineIcon = defaultEngineRow.EngineIcon;
                }
            }
        }
        int total = all.Count;
        var items = all
            .Where(e => MatchesEntry(e, filter, FilterSearch?.SelectedTag))
            .Select(e => new EntryVm(e, _tab != "run", _tab is "pinned" or "run" or "web",
                defaultEngineKey.Length > 0 && string.Equals(e.Key, defaultEngineKey, StringComparison.Ordinal)))
            .ToList();
        EntryGrid.ItemsSource = items;
        _entryItems = items;
        /* 数据换了 → 显示顺序已经回到原始顺序，列头的排序箭头也要跟着灭掉，
           否则箭头还指着"按备注降序"，底下却是原顺序。 */
        ResetEntrySortState();

        /* 搜索联想的参数卡只在「搜索指令」这一页出现：联想是"选定搜索引擎之后打关键词"
           才有的事，其余三页（启动程序/常用网址/固定项）里它一个控件都用不上。 */
        if (SuggestCard != null)
            SuggestCard.Visibility = _tab == "search" ? Visibility.Visible : Visibility.Collapsed;

        /* 固定项里填的是网址、备注还空着：后台把网页标题抓回来当备注。
           和「直达链接」页填完网址自动预填备注是同一条逻辑，这里补上同样的行为。 */
        if (_tab == "pinned") FillPinnedWebTitles(items);
        /* 「附加菜单」这一列只在"能加进附加菜单"的三页出现（固定项 / 启动程序 / 常用网址）；
         * 搜索指令那一页连列头都不该有。DataGridColumn 不是 FrameworkElement，x:Name 拿不到字段，
         * 所以按下标取（第 4 列）。 */
        bool canPin = _tab is "pinned" or "run" or "web";
        if (EntryGrid.Columns.Count > 3)
            EntryGrid.Columns[3].Visibility = canPin ? Visibility.Visible : Visibility.Collapsed;
        if (items.Count > 0) EntryGrid.SelectedIndex = 0;
        _suppress = false;
        if (items.Count > 0) BindEditor(items[0].Entry);
        else ClearEditor();

        if (FilterCount != null)
        {
            FilterCount.Text = filter.Length > 0
                ? Loc.F("匹配 {0} / {1}", items.Count, total)
                : Loc.F("共 {0} 项", total);
        }

        ValueHelp.Text = _tab switch
        {
            "search" => Loc.T("用 {q} 代表关键词。可以填网址，例如 https://www.bing.com/search?q={q}；也可以填程序路径并在“参数”里写 -w {q}，直接调用欧路词典这类本地查词程序。"),
            "run" => Loc.T("填程序路径或命令，例如 C:\\Windows\\notepad.exe 或 notepad.exe；参数写在下方“参数”里，{q} 代表 Qbar 中输入的内容。"),
            "web" => Loc.T("填完整网址，例如 https://github.com。"),
            "pinned" => Loc.T("填文件、文件夹、网址或程序路径，例如 D:\\\\项目 或 C:\\\\Windows\\\\notepad.exe；输入名称就能在 Qbar 里直接打开。"),
            _ => "",
        };
        ValueLabel.Text = _tab switch
        {
            "search" => Loc.T("搜索链接"),
            "run" => Loc.T("程序路径"),
            "web" => Loc.T("网址"),
            "pinned" => Loc.T("目标路径 / 网址"),
            _ => Loc.T("内容"),
        };
        EntryHint.Text = _tab switch
        {
            "search" => Loc.T("Qbar 里输入「关键字 内容」即可用对应引擎搜索"),
            "run" => Loc.T("Qbar 里输入关键字回车即可启动"),
            "web" => Loc.T("Qbar 里输入关键字回车即可打开"),
            "pinned" => Loc.T("Qbar 空面板会优先列出固定项，也可以直接搜索名称"),
            _ => "",
        };
    }

    /// <summary>
    /// 固定项里"值是网址、备注还空着"的条目，后台补上网页标题当备注。
    ///
    /// 写回 QEntry.Comment 并落盘：下次进页面不用再联网，附加菜单里那一行也会显示网页名
    /// 而不是光秃秃的关键字。WebTitleFetcher.FetchCached 自带会话缓存，
    /// 切标签、敲过滤词来回刷不会重复请求。
    ///
    /// 只处理**备注为空**的：用户自己写过的备注一个字都不动。
    /// </summary>
    private void FillPinnedWebTitles(IReadOnlyList<EntryVm> items)
    {
        foreach (var vm in items.ToList())
        {
            var entry = vm.Entry;
            string url = (entry.Value ?? "").Trim();
            if (!IsWebUrl(url)) continue;
            if (!string.IsNullOrWhiteSpace(entry.Comment)) continue;

            Task.Run(() => Core.Actions.WebTitleFetcher.FetchCached(url))
                .ContinueWith(t =>
                {
                    string? title = t.IsCompletedSuccessfully ? t.Result : null;
                    if (string.IsNullOrWhiteSpace(title)) return;
                    Dispatcher.BeginInvoke(new Action(() =>
                    {
                        /* 等待期间用户可能自己写了备注：那就保留他的。 */
                        if (!string.IsNullOrWhiteSpace(entry.Comment)) return;
                        entry.Comment = title!.Trim();
                        vm.RaiseCommentChanged();
                        _host?.SaveSettings();
                    }));
                });
        }
    }

    /// <summary>把某条记录回填到右侧编辑框。</summary>
    private void BindEditor(QEntry entry)
    {
        _editing = entry;
        _suppress = true;
        KeyBox.Text = entry.Key;
        ValueBox.Text = entry.Value;
        CommentBox.Text = entry.Comment;
        IconBox.Text = entry.IconPath;
        ArgumentsBox.Text = entry.Arguments;
        AdminBox.IsChecked = entry.RunAsAdmin;
        ArgumentsRow.Visibility = _tab == "web" ? Visibility.Collapsed : Visibility.Visible;
        EditTitle.Text = string.IsNullOrEmpty(entry.Key) ? Loc.T("新条目") : Loc.F("正在编辑：{0}", entry.Key);
        _suppress = false;
        UpdateIconPreview(entry);
    }

    /// <summary>图标预览：有图标显示图标，没有就显示首字（和 Qbar 里的表现一致）。</summary>
    private void UpdateIconPreview(QEntry entry)
    {
        /* 先看内存，再看磁盘上的 favicon 缓存。
           只看 ForEntry 的话，网址永远拿不到图标（它的图标是下载的），
           每次点开条目都要先闪一下首字、等下载回来才换成真图标。 */
        var icon = IconCache.ForEntry(entry);
        if (icon == null) icon = IconCache.GetWebIcon(entry.Value);

        /* 真的没有缓存才去下载：这一条只会在第一次见到这个网址时走到。
         * 用户此时可能已经切到别的条目，所以回调里要再核对一次。 */
        if (icon == null && _tab == "web" && IsWebUrl(entry.Value))
        {
            IconCache.LoadWebIconAsync(entry.Value, image =>
            {
                if (image == null) return;
                Dispatcher.BeginInvoke(() =>
                {
                    if (!ReferenceEquals(_editing, entry)) return;
                    IconPreview.Source = image;
                    IconPreview.Visibility = Visibility.Visible;
                    IconFallback.Visibility = Visibility.Collapsed;
                });
            });
        }

        if (icon != null)
        {
            IconPreview.Source = icon;
            IconPreview.Visibility = Visibility.Visible;
            IconFallback.Visibility = Visibility.Collapsed;
        }
        else
        {
            IconPreview.Source = null;
            IconPreview.Visibility = Visibility.Collapsed;
            IconFallback.Visibility = Visibility.Visible;
            IconFallback.Text = IconCache.Initial(entry.DisplayName);
            IconFallback.Foreground = new SolidColorBrush(IconCache.ColorFor(entry.DisplayName));
        }
    }

    private void OnPickIcon(object sender, RoutedEventArgs e)
    {
        if (_host == null || _editing == null) return;
        var dlg = new Microsoft.Win32.OpenFileDialog
        {
            Title = Loc.T("选择图标（图片或程序）"),
            Filter = Loc.T("图标或程序|*.png;*.ico;*.jpg;*.jpeg;*.exe;*.dll|所有文件|*.*"),
        };
        if (dlg.ShowDialog() != true) return;
        IconBox.Text = dlg.FileName;
        _editing.IconPath = dlg.FileName;
        _host.SaveSettings();
        UpdateIconPreview(_editing);
        EntryGrid.Items.Refresh();
    }

    private void ClearEditor()
    {
        _editing = null;
        _suppress = true;
        KeyBox.Text = "";
        ValueBox.Text = "";
        CommentBox.Text = "";
        IconBox.Text = "";
        ArgumentsBox.Text = "";
        AdminBox.IsChecked = false;
        ArgumentsRow.Visibility = _tab == "web" ? Visibility.Collapsed : Visibility.Visible;
        EditTitle.Text = Loc.T("（选择左边的条目，或点新增）");
        _suppress = false;
        IconPreview.Source = null;
        IconPreview.Visibility = Visibility.Collapsed;
        IconFallback.Visibility = Visibility.Visible;
        IconFallback.Text = "?";
        IconFallback.Foreground = (Brush)FindResource("Brush.TextTertiary");
    }

    /// <summary>
    /// 关键词 / 分类变了，重算当前标签的列表。
    /// 分类换了也会走到这里 —— 统一搜索框在 CategoryChanged 之后紧跟着再发一次
    /// SearchChanged，所以不需要单独接 CategoryChanged。
    /// </summary>
    private void OnFilterChanged(object sender, RoutedEventArgs e) => LoadEntries();

    /// <summary>
    /// 当前分类下这条记录是否命中。
    ///
    /// 判定收在 <see cref="QEntry.MatchesColumn"/> 里（纯函数、自检能直接验）：
    /// 「全部」= 关键字 ∪ 备注 ∪ 内容，行为一个字没变；
    /// 选了具体列就只认那一列 —— 选了「备注」却因为关键字里凑巧有同一个词留下整行，
    /// 比不给分类更让人迷惑。
    /// 「内容」额外把换行/制表折起来比，多行正文里的相邻两行也搜得到。
    /// </summary>
    private static bool MatchesEntry(QEntry entry, string filter, string? tag)
        => QEntry.MatchesColumn(entry, filter, tag);

    private void OnTabChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_host == null || !IsLoaded) return;
        if (Tabs.SelectedItem is TabItem item && item.Tag is string tag)
        {
            _tab = tag;
            bool files = tag == "files";
            bool middle = tag == "middle";
            ShowFilesTab(files || middle);
            if (middle)
            {
                SyncMiddleMenu();
                return;
            }
            if (files)
            {
                /* 进这一页就把两套列表和索引状态刷新一次：
                   用户来这一页就是为了看「现在到底是哪条规则/哪个过滤器在起作用」。 */
                RefreshFilterList(rebindEditor: true);
                RefreshRuleList(rebindEditor: true);
                RefreshCommandList(rebindEditor: true);
                RefreshIndexStatus();
                return;
            }
            LoadEntries();
        }
    }

    /// <summary>
    /// 点列头排序。**四页（搜索指令 / 启动程序 / 常用网址 / 固定项）同一套规则**：
    /// 第一次点升序、第二次降序、第三次又升序 —— 永远在这两态之间翻，
    /// 不会出现"第三次点变成不排序"（DataGrid 默认就是那样）。
    ///
    /// 「附加菜单」那一列以前是两态特例（置顶 ↔ 原序），现在也走这条统一规则：
    /// 同一张表里两套行为，用户点哪一列都得先猜，猜错就以为坏了。
    ///
    /// 为什么自己接 Click 而不是用 <c>DataGrid.Sorting</c>：
    /// DataGrid 的排序是把 SortDescription 挂到 ItemsSource 的 CollectionView 上，
    /// 而我们每次刷新都会换 ItemsSource —— 换完它再排一遍，两套比较器打架，
    /// 屏幕上的顺序和列头箭头就对不上。现在 SortDirection 只负责画箭头。
    /// </summary>
    private bool SortFromEntryHeader(object? source, string via)
    {
        if (_host == null) return false;

        var header = FindEntryHeader(source);
        if (header == null)
        {
            /* 鼠标被上一次点击的捕获占住时，OriginalSource 不是列头 —— 按坐标补一次命中测试。 */
            header = FindEntryHeader(EntryGrid.InputHitTest(Mouse.GetPosition(EntryGrid)) as DependencyObject);
        }

        if (header?.Column == null) return false;
        string path = header.Column.SortMemberPath ?? "";
        if (path.Length == 0) return false;

        /* 同列再点 → 翻方向；换列 → 从升序开始。状态自己记，
         * 因为换 ItemsSource 会把 DataGrid 的 SortDirection 清掉。 */
        _entrySortDir = string.Equals(path, _entrySortPath, StringComparison.Ordinal)
                        && _entrySortDir == ListSortDirection.Ascending
            ? ListSortDirection.Descending
            : ListSortDirection.Ascending;
        _entrySortPath = path;

        ApplyEntrySort(path, _entrySortDir);
        SetEntrySortArrow(path, _entrySortDir);

        /* 列头在 mouse-down 时捕获鼠标，我们同一拍换了 ItemsSource —— 它可能收不到
         * mouse-up，捕获一直挂着，下一次点击就被吃掉。排完主动放开。 */
        if (Mouse.Captured is DependencyObject cap && EntryGrid.IsAncestorOf(cap)) Mouse.Capture(null);

        EntrySortTrace($"{via} {path} {_entrySortDir} → {string.Join(",", (_entryItems ?? new List<EntryVm>()).Take(4).Select(x => x.Key))}");
        return true;
    }

    /// <summary>从任意元素往上找列头。</summary>
    private static DataGridColumnHeader? FindEntryHeader(object? source)
    {
        if (source is not DependencyObject src) return null;
        var header = src as DataGridColumnHeader;
        while (header == null)
        {
            src = VisualTreeHelper.GetParent(src);
            if (src == null) return null;
            header = src as DataGridColumnHeader;
        }
        return header;
    }

    /// <summary>
    /// 把 ▲/▼ 画到对应列头上。
    ///
    /// 不用 DataGrid 自带的排序箭头：`CanUserSortColumns=False` 之后模板里那枚箭头不画，
    /// 于是"点了排序但没有任何指示"。这里直接把箭头写进列头文字，一定看得见。
    /// </summary>
    private void SetEntrySortArrow(string path, ListSortDirection dir)
    {
        foreach (var col in EntryGrid.Columns)
        {
            string key = col.SortMemberPath ?? "";
            if (key.Length == 0) continue;

            if (!_entryHeaderLabels.TryGetValue(key, out string? label))
            {
                label = col.Header as string ?? "";
                _entryHeaderLabels[key] = label;
            }

            bool active = string.Equals(key, path, StringComparison.Ordinal);
            col.Header = active
                ? label + (dir == ListSortDirection.Ascending ? "  ▲" : "  ▼")
                : label;
            col.SortDirection = active ? dir : null;
        }
    }

    /// <summary>列头原始文字（加箭头之前那份）。</summary>
    private readonly Dictionary<string, string> _entryHeaderLabels = new();

    /* 列头排序状态自己记：DataGrid 的 SortDirection 在 ItemsSource 换掉时会被清，
     * 拿它当状态会永远"第一次点击"（升/降翻不过来）。 */
    private string _entrySortPath = "";
    private ListSortDirection _entrySortDir = ListSortDirection.Ascending;

    /// <summary>排序现场（明文，最长 64KB）：和别名页共用同一个排查口径。</summary>
    private static void EntrySortTrace(string line)
    {
        try
        {
            string path = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "clp-alias-sort.txt");
            System.IO.File.AppendAllText(path,
                DateTime.Now.ToString("HH:mm:ss") + " qbar " + line + Environment.NewLine,
                System.Text.Encoding.UTF8);
        }
        catch { /* 诊断写不出去不影响排序 */ }
    }

    /// <summary>当前排序列（没排就是空串）。</summary>
    private string ActiveEntrySortColumn() => _entrySortPath;

    private ListSortDirection ActiveEntrySortDirection() => _entrySortDir;

    /// <summary>
    /// 按某一列重排。每次从 <see cref="_entryItems"/>（过滤后的原始顺序）重算，
    /// 不在上一次排好的结果上再排 —— 否则两列值相同的行会保留上一次的次序，
    /// 看着像"越点越乱"。
    /// </summary>
    private void ApplyEntrySort(string path, ListSortDirection dir)
    {
        var list = (_entryItems ?? new List<EntryVm>()).ToList();
        Comparison<EntryVm> cmp = path switch
        {
            "Key" => (a, b) => string.Compare(a.Key, b.Key, StringComparison.CurrentCultureIgnoreCase),
            "Value" => (a, b) => string.Compare(a.Value, b.Value, StringComparison.CurrentCultureIgnoreCase),
            "Comment" => (a, b) => string.Compare(a.Comment, b.Comment, StringComparison.CurrentCultureIgnoreCase),
            "ShowInMiddleMenu" => (a, b) => a.ShowInMiddleMenu.CompareTo(b.ShowInMiddleMenu),
            _ => (a, b) => 0,
        };
        if (dir == ListSortDirection.Descending)
        {
            var forward = cmp;
            cmp = (a, b) => forward(b, a);
        }
        list.Sort(cmp);
        BindEntryView(list);
    }

    /// <summary>
    /// 换一份显示顺序，并保住当前选中的那一条 —— 换 ItemsSource 会把选中清掉，
    /// 不清回来右侧编辑框会跟着跳走。
    /// </summary>
    private void BindEntryView(IReadOnlyList<EntryVm> items)
    {
        var keep = EntryGrid.SelectedItem as EntryVm;
        _suppress = true;
        EntryGrid.ItemsSource = items;
        _suppress = false;

        /* 换 ItemsSource 会把列头的 SortDirection 清掉 —— 箭头重画，别让状态凭空消失。 */
        if (_entrySortPath.Length > 0) SetEntrySortArrow(_entrySortPath, _entrySortDir);

        if (keep != null && items.Contains(keep)) EntryGrid.SelectedItem = keep;
        else if (items.Count > 0) EntryGrid.SelectedIndex = 0;

        TrySelectPendingPinned(items);
    }

    /// <summary>
    /// 「收藏当前文件」之后把光标定位到那一条（v1.5.1）。
    ///
    /// 只在**固定项**那一页消费这个待办：别的标签（搜索 / 程序 / 网址）也会走
    /// <see cref="BindEntryView"/>，在那里取走等于把请求丢了。
    /// 用户也可能把设置页关着 —— 待办留在宿主里，下次进这一页依然有效。
    /// </summary>
    private void TrySelectPendingPinned(IReadOnlyList<EntryVm> items)
    {
        if (_host == null || items.Count == 0) return;
        if (Tabs.SelectedItem is not TabItem { Tag: string tag } || !string.Equals(tag, "pinned", StringComparison.Ordinal))
            return;

        string? key = _host.TakePendingPinnedKey();
        if (string.IsNullOrWhiteSpace(key)) return;

        EntryVm? hit = items.FirstOrDefault(x =>
            string.Equals(x.Entry.Key, key, StringComparison.OrdinalIgnoreCase));
        if (hit == null) return;

        EntryGrid.SelectedItem = hit;
        EntryGrid.ScrollIntoView(hit);
    }

    /// <summary>四列的排序箭头一起清掉（只动显示，列头文字还原）。</summary>
    private void ClearEntrySortArrows()
    {
        foreach (var col in EntryGrid.Columns)
        {
            col.SortDirection = null;
            string key = col.SortMemberPath ?? "";
            if (key.Length > 0 && _entryHeaderLabels.TryGetValue(key, out string? label))
                col.Header = label;
        }
    }

    /// <summary>换数据/换标签时彻底放弃列头排序：箭头灭掉，状态也归零。</summary>
    private void ResetEntrySortState()
    {
        _entrySortPath = "";
        _entrySortDir = ListSortDirection.Ascending;
        ClearEntrySortArrows();
    }

    private void OnEntrySelected(object sender, SelectionChangedEventArgs e)
    {
        if (_suppress) return;
        if (EntryGrid.SelectedItem is not EntryVm vm) return;
        BindEditor(vm.Entry);
    }

    // ─────────────────── 列表列头：排序与列宽 ───────────────────

    /// <summary>当前标签过滤后的**原始顺序**。排序、置顶都从这份重算，不在排好的结果上再排。</summary>
    private List<EntryVm>? _entryItems;

    /* ── 列宽记忆 ─────────────────────────────────────────────
       用户把「备注」拖宽过一次，下次进这一页又变回原样，等于每次都在跟它对打。
       这里把四列宽度存进设置（Qbar.EntryColumnWidths），下次进页面照原样摆回去。

       两个细节：
       · DataGrid 没有"拖完了"的事件，ColumnWidthChanged 是一像素一次，
         所以攒到 600ms 没有新变化才落盘 —— 拖动过程里不写设置；
       · 星号宽度（默认的「内容」列）记 0：它要跟着面板伸缩，
         真记成像素就把它钉死了，窗口一放大右边就空一截。 */

    private System.Windows.Threading.DispatcherTimer? _widthSaveTimer;
    private bool _applyingColumnWidths;
    private bool _widthHookInstalled;

    /// <summary>
    /// 列宽拖动结束 → 记一笔。
    ///
    /// 为什么挂在 Thumb.DragCompleted 上：WPF 的 DataGrid **没有** ColumnWidthChanged 事件
    /// （那是 WinUI Toolkit 才有的），列宽变化的唯一可靠信号是"表头上的拖动把手拖完了"。
    /// handledEventsToo=true 是必须的 —— 把手自己会把事件标成已处理，不接冒泡就永远收不到。
    /// </summary>
    private void OnColumnGripperDragCompleted(object sender,
        System.Windows.Controls.Primitives.DragCompletedEventArgs e)
    {
        if (_host == null || _applyingColumnWidths) return;
        if (e.OriginalSource is not System.Windows.Controls.Primitives.Thumb thumb) return;
        if (thumb.TemplatedParent is not System.Windows.Controls.Primitives.DataGridColumnHeader) return;
        if (_widthSaveTimer == null)
        {
            _widthSaveTimer = new System.Windows.Threading.DispatcherTimer
            {
                Interval = TimeSpan.FromMilliseconds(600),
            };
            _widthSaveTimer.Tick += (_, _) =>
            {
                _widthSaveTimer!.Stop();
                PersistEntryColumnWidths();
            };
        }
        _widthSaveTimer.Stop();
        _widthSaveTimer.Start();
    }

    private void PersistEntryColumnWidths()
    {
        if (_host == null || EntryGrid.Columns.Count < 4) return;
        var widths = new List<double>(4);
        foreach (var col in EntryGrid.Columns)
        {
            widths.Add(col.Width.IsStar
                ? 0
                : Math.Round(col.ActualWidth, 1));
        }
        _host.Settings.Qbar.EntryColumnWidths = widths;
        _host.SaveSettings();
    }

    /// <summary>把设置里记的列宽摆回去。0 = 保持默认（自适应列继续自适应）。</summary>
    private void ApplyEntryColumnWidths()
    {
        if (EntryGrid == null || EntryGrid.Columns.Count < 4) return;
        var saved = _host?.Settings.Qbar.EntryColumnWidths;
        if (saved == null || saved.Count < 4) return;
        _applyingColumnWidths = true;
        try
        {
            for (int i = 0; i < 4 && i < EntryGrid.Columns.Count; i++)
            {
                double w = saved[i];
                if (w <= 0) continue;
                /* 设置文件可能被手改成 3 像素这种，夹一下 —— 夹完还拖得回来。 */
                if (w < 40) w = 40;
                EntryGrid.Columns[i].Width = new System.Windows.Controls.DataGridLength(w);
            }
        }
        finally { _applyingColumnWidths = false; }
    }

    /* ─────────────────── 固定项：长按拖动排序 ───────────────────
       固定项的顺序就是**附加菜单里的顺序**（MiddleMenuPolicy 按列表顺序取固定项），
       所以在这里拖一下，中键菜单跟着变，不用再单独排一次。

       起手式照抄「鼠标手势」页（GesturesView）：按住 400ms，或者按住后纵向挪过 8px，
       就认定"要拖"而不是"要看"；松手落位。区别是这里落位后还会回弹一下。 */

    private const int DragHoldMs = 400;
    private const double DragStartDy = 8;

    private System.Windows.Threading.DispatcherTimer? _dragHoldTimer;
    private Point _dragOrigin;
    private EntryVm? _dragVm;
    private bool _dragActive;
    private DragChipAdorner? _dragAdorner;
    private int _dropIndex = -1;

    /// <summary>能不能拖：只有「固定项」页、没有过滤词、也没有按列头排序时，行序 == 列表序。</summary>
    private bool CanDragEntries =>
        _tab == "pinned" && (FilterSearch?.SearchText?.Trim().Length ?? 0) == 0;

    private void OnEntryRowPressDown(object sender, System.Windows.Input.MouseButtonEventArgs e)
    {
        /* 列头按下 = 排序（放在最前面：拖拽那套的守卫会提前 return）。 */
        if (SortFromEntryHeader(e.OriginalSource, "down")) return;

        if (!CanDragEntries) return;
        var source = e.OriginalSource as DependencyObject;
        /* 勾选框、滚动条、列头拖动把手都不是"抓这一行"：点它们照旧走原来的功能。 */
        if (FindAncestor<System.Windows.Controls.Primitives.ButtonBase>(source) != null) return;
        if (FindAncestor<System.Windows.Controls.Primitives.ScrollBar>(source) != null) return;

        var row = ItemsControl.ContainerFromElement(EntryGrid, source) as DataGridRow;
        if (row?.Item is not EntryVm vm) return;

        _dragVm = vm;
        _dragOrigin = e.GetPosition(EntryGrid);
        _dragActive = false;
        _dropIndex = EntryGrid.Items.IndexOf(vm);

        if (_dragHoldTimer == null)
        {
            _dragHoldTimer = new System.Windows.Threading.DispatcherTimer
            {
                Interval = TimeSpan.FromMilliseconds(DragHoldMs),
            };
            _dragHoldTimer.Tick += (_, _) =>
            {
                _dragHoldTimer!.Stop();
                if (_dragVm != null && !_dragActive) StartRowDrag();
            };
        }
        _dragHoldTimer.Stop();
        _dragHoldTimer.Start();
    }

    private void OnEntryRowMouseMove(object sender, System.Windows.Input.MouseEventArgs e)
    {
        if (_dragVm == null) return;
        if (e.LeftButton != System.Windows.Input.MouseButtonState.Pressed)
        {
            EndRowDrag(commit: false);
            return;
        }

        var p = e.GetPosition(EntryGrid);
        if (!_dragActive)
        {
            /* 按住就在往上/下挪 = 想拖，不用等那 400ms 到点。 */
            if (Math.Abs(p.Y - _dragOrigin.Y) < DragStartDy) return;
            _dragHoldTimer?.Stop();
            StartRowDrag();
            if (!_dragActive) return;
        }

        _dragAdorner?.MoveTo(DragChipAdorner.CursorIn(EntryGrid));
        UpdateDropTarget(p);
    }

    private void OnEntryRowMouseUp(object sender, System.Windows.Input.MouseButtonEventArgs e)
        => EndRowDrag(commit: true);

    private void OnEntryLostCapture(object sender, System.Windows.Input.MouseEventArgs e)
    {
        /* 捕获丢了（切窗口、被别的控件抢走）：这次拖动作废，别落位到一半。
           但抬手把捕获"让给表格"这一下也会冒泡到这里（行先捕获、我们再 CaptureMouse），
           此时表格自己还握着捕获，不能当成真的丢了 —— 否则刚拎起来就被收掉。 */
        if (EntryGrid.IsMouseCaptured) return;
        if (_dragActive) EndRowDrag(commit: false);
        _dragHoldTimer?.Stop();
        _dragVm = null;
    }

    private void StartRowDrag()
    {
        if (_dragVm == null) return;
        _dragActive = true;
        EntryGrid.CaptureMouse();
        EntryGrid.Cursor = System.Windows.Input.Cursors.SizeAll;
        _dragAdorner = DragChipAdorner.Show(EntryGrid, _dragVm.Comment, DragChipAdorner.CursorIn(EntryGrid));
        LiftRow(_dragVm, lifting: true);
    }

    /// <summary>按指针的纵向位置找最近的一行，作为落点。</summary>
    private void UpdateDropTarget(Point p)
    {
        int best = _dropIndex;
        double bestDist = double.MaxValue;
        for (int i = 0; i < EntryGrid.Items.Count; i++)
        {
            if (EntryGrid.ItemContainerGenerator.ContainerFromIndex(i) is not DataGridRow row) continue;
            if (!row.IsVisible) continue;
            Point top;
            try { top = row.TranslatePoint(new Point(0, 0), EntryGrid); }
            catch { continue; }
            double center = top.Y + row.ActualHeight / 2;
            double d = Math.Abs(p.Y - center);
            if (d < bestDist) { bestDist = d; best = i; }
        }
        if (best >= 0) _dropIndex = best;
    }

    private void EndRowDrag(bool commit)
    {
        _dragHoldTimer?.Stop();
        bool wasActive = _dragActive;
        var vm = _dragVm;
        int to = _dropIndex;
        _dragActive = false;
        _dragVm = null;
        if (EntryGrid.IsMouseCaptured) EntryGrid.ReleaseMouseCapture();
        EntryGrid.Cursor = null;
        _dragAdorner?.Remove();
        _dragAdorner = null;
        if (wasActive && vm != null) LiftRow(vm, lifting: false);
        if (!wasActive || !commit || vm == null || _host == null) return;

        var list = _host.Settings.Qbar.Pinned;
        var entry = vm.Entry;
        int from = list.IndexOf(entry);
        if (from < 0 || to < 0 || to == from) return;

        list.RemoveAt(from);
        int insert = Math.Clamp(to, 0, list.Count);
        if (insert > from) insert--;      // 先删后插，索引要跟着挪一格
        list.Insert(insert, entry);

        /* 固定项的顺序 = 附加菜单的顺序：存盘即可，菜单下次弹出就按新顺序。
           面板里则把这一行"落"下去，别让它凭空跳一格。 */
        _host.SaveSettings();
        if (_entryItems != null)
        {
            var ordered = _entryItems
                .OrderBy(x => list.IndexOf(x.Entry))
                .ThenBy(x => _entryItems.IndexOf(x))
                .ToList();
            _entryItems = ordered;
        }
        BindEntryView(_entryItems ?? new List<EntryVm>());
        EntryGrid.UpdateLayout();
        SettleRow(vm);
    }

    /// <summary>拖起来的那一行抬高一点、淡一点；松手还原。140ms，够看出"拿起来了"。</summary>
    private void LiftRow(EntryVm vm, bool lifting)
    {
        if (EntryGrid.ItemContainerGenerator.ContainerFromItem(vm) is not DataGridRow row) return;
        var scale = row.RenderTransform as ScaleTransform;
        if (scale == null)
        {
            scale = new ScaleTransform(1, 1);
            row.RenderTransformOrigin = new Point(0.5, 0.5);
            row.RenderTransform = scale;
        }
        var ease = new CubicEase { EasingMode = EasingMode.EaseOut };
        double target = lifting ? 1.03 : 1.0;
        scale.BeginAnimation(ScaleTransform.ScaleXProperty,
            new DoubleAnimation(target, TimeSpan.FromMilliseconds(140)) { EasingFunction = ease });
        scale.BeginAnimation(ScaleTransform.ScaleYProperty,
            new DoubleAnimation(target, TimeSpan.FromMilliseconds(140)) { EasingFunction = ease });
        row.BeginAnimation(OpacityProperty,
            new DoubleAnimation(lifting ? 0.72 : 1.0, TimeSpan.FromMilliseconds(140)) { EasingFunction = ease });
    }

    /// <summary>落位：从落点上方 10px 滑进来 + 淡入，220ms 缓出。</summary>
    private void SettleRow(EntryVm vm)
    {
        if (EntryGrid.ItemContainerGenerator.ContainerFromItem(vm) is not DataGridRow row) return;
        var slide = new TranslateTransform(0, 10);
        row.RenderTransform = slide;
        var ease = new CubicEase { EasingMode = EasingMode.EaseOut };
        slide.BeginAnimation(TranslateTransform.YProperty,
            new DoubleAnimation(0, TimeSpan.FromMilliseconds(220)) { EasingFunction = ease });
        row.BeginAnimation(OpacityProperty,
            new DoubleAnimation(1.0, TimeSpan.FromMilliseconds(220)) { EasingFunction = ease });
    }



    /// <summary>取网址的 host（用来判断"是不是同一个搜索引擎"）。不是网址就返回空串。</summary>
    private static string HostOf(string? value)
    {
        string v = (value ?? "").Trim();
        if (v.Length == 0) return "";
        try
        {
            if (Uri.TryCreate(v, UriKind.Absolute, out var uri)) return uri.Host;
        }
        catch { }
        return "";
    }

    // ─────────────────── 附加菜单（v1.3.18） ───────────────────

    /// <summary>
    /// 把附加菜单那一页的控件灌成当前配置。只读配置，不触发保存。
    ///
    /// 这一页原来在「鼠标手势 → 手势设置」里，v1.3.17 搬到 Qbar 面板；
    /// v1.3.18 起内容也从"三个开关"扩成"鼠标唤出 / 键盘唤出 / 例外程序 / 全屏"。
    /// </summary>
    private void SyncMiddleMenu()
    {
        if (_host == null) return;
        var s = _host.Settings;
        _suppress = true;
        try
        {
            MiddleMenuEnabledBox.IsChecked = s.MiddleClickMenuEnabled;

            /* 鼠标键：设置里存的是 middle / x1 / x2，界面上是三个勾选框。
             * 一个都不勾 = 鼠标这一路关掉（代码里空列表就是"没有触发键"）。 */
            var buttons = s.MiddleMenuMouseButtons ?? new List<string>();
            MouseMiddleBox.IsChecked = buttons.Any(b => string.Equals(b, "middle", StringComparison.OrdinalIgnoreCase));
            MouseX1Box.IsChecked = buttons.Any(b => string.Equals(b, "x1", StringComparison.OrdinalIgnoreCase));
            MouseX2Box.IsChecked = buttons.Any(b => string.Equals(b, "x2", StringComparison.OrdinalIgnoreCase));

            string hotkey = (s.MiddleMenuHotkey ?? "").Trim();
            MiddleHotkeyBox.Text = hotkey.Length > 0 ? hotkey : Loc.T("未设置");
            if (TryFindResource(hotkey.Length > 0 ? "Brush.TextPrimary" : "Brush.TextTertiary") is Brush hb)
                MiddleHotkeyBox.Foreground = hb;

            /* 权限边界提示（v1.7.9）：只在普通权限下出现 —— 已经是管理员就没这回事了。
             * 这一块解释的就是"微信里按唤出键只打开开始菜单"那个现象，别再让用户自己去猜。 */
            AttachElevationHint.Visibility = Core.ElevationHelper.IsElevated
                ? Visibility.Collapsed
                : Visibility.Visible;

            /* 全屏开关和手势页共用一个字段：这里改，手势页那边立刻是同一个值。 */
            AttachFullscreenBox.IsChecked = s.GestureOptions.DisableInFullscreen;

            /* 「打开文件所在位置」的行为（v1.5.1）：存字符串，按 Tag 找回对应项。
             * 脏值（手改配置写进来的怪词）由 FileLocationMode.Normalize 收敛成默认。 */
            string mode = FileLocationMode.Normalize(s.OpenFileLocationMode);
            foreach (object item in RevealModeBox.Items)
            {
                if (item is ComboBoxItem { Tag: string tag } && tag == mode)
                {
                    RevealModeBox.SelectedItem = item;
                    break;
                }
            }


            RefreshExceptionList();
            UpdateMiddleMenuAvailability();
        }
        finally { _suppress = false; }
    }

    /// <summary>总开关关着时，下面几组都变灰 —— 免得用户以为"勾了却没反应"。</summary>
    private void UpdateMiddleMenuAvailability()
    {
        bool on = MiddleMenuEnabledBox.IsChecked == true;
        MouseMiddleBox.IsEnabled = on;
        MouseX1Box.IsEnabled = on;
        MouseX2Box.IsEnabled = on;
        MiddleHotkeyBox.IsEnabled = on;
        AttachFullscreenBox.IsEnabled = on;
        RevealModeBox.IsEnabled = on;
        ExceptionList.IsEnabled = on;
    }

    private void OnMiddleMenuToggleChanged(object sender, RoutedEventArgs e)
    {
        if (_suppress || _host == null) return;
        _host.Settings.MiddleClickMenuEnabled = MiddleMenuEnabledBox.IsChecked == true;
        UpdateMiddleMenuAvailability();
        _host.SaveSettings();
    }

    /// <summary>中键 / 侧键 1 / 侧键 2 三个勾选框共用：整表重建再落盘。</summary>
    private void OnMouseButtonChanged(object sender, RoutedEventArgs e)
    {
        if (_suppress || _host == null) return;
        var buttons = new List<string>();
        if (MouseMiddleBox.IsChecked == true) buttons.Add("middle");
        if (MouseX1Box.IsChecked == true) buttons.Add("x1");
        if (MouseX2Box.IsChecked == true) buttons.Add("x2");
        _host.Settings.MiddleMenuMouseButtons = buttons;
        _host.SaveSettings();
    }

    /// <summary>键盘唤出：录制一个组合键（和手势总开关那颗用同一个捕获窗）。</summary>
    private void OnCaptureAttachHotkey(object sender, RoutedEventArgs e)
    {
        if (_host == null) return;
        KeyCaptureWindow.Capture(result =>
        {
            if (string.IsNullOrWhiteSpace(result.Combo)) return;
            _host.Settings.MiddleMenuHotkey = result.Combo;
            _host.SaveSettings();                 // 触发 SettingsChanged → 重新注册热键
            MiddleHotkeyBox.Text = result.Combo;
            if (TryFindResource("Brush.TextPrimary") is Brush brush) MiddleHotkeyBox.Foreground = brush;
            _host.Notify(Loc.F("附加菜单唤出键已设为 {0}", result.Combo));
        }, title: Loc.T("按下附加菜单的唤出组合键"));
    }

    private void OnClearAttachHotkey(object sender, RoutedEventArgs e)
    {
        if (_host == null) return;
        _host.Settings.MiddleMenuHotkey = "";
        _host.SaveSettings();
        MiddleHotkeyBox.Text = Loc.T("未设置");
        if (TryFindResource("Brush.TextTertiary") is Brush brush) MiddleHotkeyBox.Foreground = brush;
    }

    /// <summary>
    /// 「以管理员身份重启」（v1.7.9）：用户反馈"微信里按 Win 只打开开始菜单"的那条路。
    ///
    /// 这件事**只能**靠提权解决：低级键盘钩子看得见的是"同级或更低完整性级别"的输入，
    /// 微信 4.x 默认以管理员身份运行，普通权限的钩子连它的按键都收不到 ——
    /// 于是那一下被系统当成单独的 Win 键，开始菜单就开了。
    ///
    /// 和「常规」页那个开关是同一份设置（<c>Global.RunAsAdmin</c>），也走同一条重启链路；
    /// 这里只是把它挪到用户真正会踩到的地方，省得他自己去翻设置。
    /// 管理员模式下若钩子反而收不到按键，**程序自己不会重启**（自愈式重启已停用，
    /// 见 AppHost.RestartSelfForHookRecovery 的说明）：热键改走 Raw Input 兜底，
    /// 要退回普通权限由用户在这里或设置页点「以普通权限重启」。
    /// </summary>
    private void OnElevateForAttachMenu(object sender, RoutedEventArgs e)
    {
        if (_host == null) return;

        if (Core.ElevationHelper.IsElevated)
        {
            _host.Notify(Loc.T("已经是管理员权限了"));
            return;
        }

        bool ok = AppDialog.Confirm(Window.GetWindow(this),
            Loc.T("会以管理员身份重新启动 InputPlus（弹一次 UAC 授权）。\n\n") +
            Loc.T("这样做之后：微信这类以管理员运行的程序里也能唤出附加菜单；\n") +
            Loc.T("取词会自动改用普通权限代理执行，其余功能不受影响。\n\n") +
            Loc.T("如果管理员模式下键盘反而不灵，热键会改走 Raw Input 兜底；要退回普通权限，\n") +
            Loc.T("请在这里或设置页点「以普通权限重启」（本版本不会自行重启）。\n\n现在就重启吗？"),
            Loc.T("以管理员身份重启"), DialogKind.Warn, okText: Loc.T("现在重启"));
        if (!ok) return;

        _host.Settings.Global.RunAsAdmin = true;
        _host.SaveSettings();

        /* 自启载体要跟着换：管理员模式用计划任务，登录时才不会再弹 UAC。
         * 失败了也不影响本次提权重启（Sync 内部会退回注册表并记日志）。 */
        StartupManager.Sync(_host.Settings.Global.StartWithWindows, true);

        if (Core.ElevationHelper.RelaunchElevated(Environment.GetCommandLineArgs().Skip(1).ToArray(), out string? err))
        {
            _host.ExitApp(restart: false);
            return;
        }

        AppDialog.Warn(Window.GetWindow(this),
            Loc.T("提权失败：") + (err ?? Loc.T("未知原因")) + Loc.T("\n\n（多半是在 UAC 对话框里点了「否」）"),
            Loc.T("没能以管理员身份重启"));
    }

    /// <summary>
    /// 「打开文件所在位置」要干什么（v1.5.1）：选中文件 / 只开文件夹。
    /// 即时生效 —— 下一次点那两颗按钮就按新设置走，不需要重启。
    /// </summary>
    private void OnRevealModeChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_suppress || _host == null) return;
        string mode = (RevealModeBox.SelectedItem as ComboBoxItem)?.Tag as string ?? FileLocationMode.SelectFile;
        _host.Settings.OpenFileLocationMode = FileLocationMode.Normalize(mode);
        _host.SaveSettings();
    }

    /// <summary>全屏不接管：直接写手势那一份设置，两处永远同一个值。</summary>
    private void OnAttachFullscreenChanged(object sender, RoutedEventArgs e)
    {
        if (_suppress || _host == null) return;
        _host.Settings.GestureOptions.DisableInFullscreen = AttachFullscreenBox.IsChecked == true;
        _host.SaveSettings();
    }

    private void OnAddExceptionFile(object sender, RoutedEventArgs e)
    {
        if (_host == null) return;
        var dlg = new Microsoft.Win32.OpenFileDialog
        {
            Title = Loc.T("选择要加入例外的程序"),
            Filter = "程序 (*.exe)|*.exe|所有文件 (*.*)|*.*",
            CheckFileExists = true,
        };
        if (dlg.ShowDialog() != true) return;
        AddException(dlg.FileName);
    }

    /// <summary>「点选窗口」：用仓库现成的窗口选择器，选完按进程号反查 exe 路径。</summary>
    private void OnAddExceptionWindow(object sender, RoutedEventArgs e)
    {
        if (_host == null) return;
        var picker = new InputPlus.UI.Windows.WindowPickerWindow();
        var owner = Window.GetWindow(this);
        if (owner != null) picker.Owner = owner;
        picker.ShowDialog();
        nint hwnd = picker.PickedWindow;
        if (hwnd == 0) return;

        InputPlus.Core.Windows.WindowService.GetWindowThreadProcessIdForTest(hwnd, out uint pid);
        string path = pid == 0 ? "" : InputPlus.Core.Windows.WindowService.GetProcessPath(pid);
        if (string.IsNullOrWhiteSpace(path))
        {
            _host.Notify(Loc.T("读不到这个窗口对应的程序路径"));
            return;
        }
        AddException(path);
    }

    private void AddException(string path)
    {
        if (_host == null || string.IsNullOrWhiteSpace(path)) return;
        var list = _host.Settings.MiddleMenuExceptions ??= new List<string>();
        if (!list.Any(x => string.Equals(x, path, StringComparison.OrdinalIgnoreCase)))
            list.Add(path);
        _host.SaveSettings();
        RefreshExceptionList();
    }

    private void OnRemoveException(object sender, RoutedEventArgs e)
    {
        if (_host == null || ExceptionList.SelectedItem is not AttachExceptionRow row) return;
        _host.Settings.MiddleMenuExceptions?.RemoveAll(x =>
            string.Equals(x, row.FullPath, StringComparison.OrdinalIgnoreCase));
        _host.SaveSettings();
        RefreshExceptionList();
    }

    private void RefreshExceptionList()
    {
        if (_host == null) return;
        var rows = new List<AttachExceptionRow>();
        foreach (var path in _host.Settings.MiddleMenuExceptions ?? new List<string>())
        {
            if (string.IsNullOrWhiteSpace(path)) continue;
            rows.Add(new AttachExceptionRow
            {
                FullPath = path,
                Name = System.IO.Path.GetFileName(path),
                Detail = path,
            });
        }
        ExceptionList.ItemsSource = rows;
    }
    /// <summary>固定项行尾那个「中键」勾选框：改的是条目自己的 ShowInMiddleMenu。</summary>
    private void OnEntryMiddleMenuClick(object sender, RoutedEventArgs e)
    {
        if (_suppress || _host == null) return;
        if (sender is not CheckBox box || box.DataContext is not EntryVm vm) return;
        vm.Entry.ShowInMiddleMenu = box.IsChecked == true;
        _host.SaveSettings();
    }


    private void OnAddClick(object sender, RoutedEventArgs e)
    {
        if (_host == null) return;
        var entry = new QEntry { Key = "new", Comment = "" };
        CurrentList().Add(entry);
        _host.SaveSettings();
        _suppress = true;
        EntryGrid.ItemsSource = null;
        var items = CurrentList().Select(x => new EntryVm(x, _tab != "run", _tab=="pinned")).ToList();
        EntryGrid.ItemsSource = items;
        EntryGrid.SelectedIndex = items.Count - 1;
        _suppress = false;
        BindEditor(entry);
        KeyBox.Focus();
        KeyBox.SelectAll();
    }

    private void OnDeleteClick(object sender, RoutedEventArgs e)
    {
        if (_host == null || EntryGrid.SelectedItem is not EntryVm vm) return;
        if (vm.Entry.Key == "default")
        {
            _host.Notify(Loc.T("默认搜索不能删除，只能修改"));
            return;
        }
        CurrentList().Remove(vm.Entry);
        _host.SaveSettings();
        LoadEntries();
        _host.Notify(Loc.T("已删除"));
    }

    private void OnFieldChanged(object sender, TextChangedEventArgs e)
    {
        if (_host == null || _suppress || _editing == null) return;
        _editing.Key = KeyBox.Text.Trim();
        _editing.Value = ValueBox.Text.Trim();
        _editing.Comment = CommentBox.Text.Trim();
        _editing.IconPath = IconBox.Text.Trim();
        _editing.Arguments = ArgumentsBox.Text.Trim();
        _editing.RunAsAdmin = AdminBox.IsChecked == true;
        _host.SaveSettings();
        // 同步刷新左侧列表的显示（保持当前选择与编辑焦点）
        EntryGrid.Items.Refresh();
        UpdateIconPreview(_editing);

        /* 新建网址：用户往往只粘贴链接，不想再手动写标题。
         * 停手 700ms 后抓一次网页 <title>，只填空备注，绝不覆盖用户已写的备注。 */
        if (_tab == "web" && string.IsNullOrWhiteSpace(_editing.Comment))
        {
            _titleToken++;
            _titleTimer.Stop();
            _titleTimer.Start();
        }
    }

    private static bool IsWebUrl(string? value) =>
        Uri.TryCreate(value, UriKind.Absolute, out var uri)
        && (uri.Scheme == Uri.UriSchemeHttp || uri.Scheme == Uri.UriSchemeHttps);

    private async Task FillWebTitleAsync()
    {
        if (_host == null || _tab != "web" || _editing == null) return;
        var entry = _editing;
        string url = entry.Value?.Trim() ?? "";
        if (!IsWebUrl(url) || !string.IsNullOrWhiteSpace(entry.Comment)) return;

        int token = ++_titleToken;
        string? title = null;
        try
        {
            string html = await TitleHttp.GetStringAsync(url).ConfigureAwait(false);
            var match = Regex.Match(html, @"<title[^>]*>(.*?)</title>",
                RegexOptions.IgnoreCase | RegexOptions.Singleline);
            if (match.Success) title = WebUtility.HtmlDecode(match.Groups[1].Value).Trim();
        }
        catch { }

        if (string.IsNullOrWhiteSpace(title))
        {
            try { title = new Uri(url).Host; } catch { title = null; }
        }
        if (string.IsNullOrWhiteSpace(title)) return;

        await Dispatcher.InvokeAsync(() =>
        {
            // 用户可能已经切走，或自己补了备注；两种情况下都不覆盖。
            if (token != _titleToken || !ReferenceEquals(_editing, entry)
                || !string.IsNullOrWhiteSpace(entry.Comment)) return;
            entry.Comment = title!;
            _suppress = true;
            CommentBox.Text = title!;
            _suppress = false;
            _host.SaveSettings();
            EntryGrid.Items.Refresh();
        });
    }

    private void OnFlagsChanged(object sender, RoutedEventArgs e)
    {
        if (_host == null || _suppress || _editing == null) return;
        _editing.RunAsAdmin = AdminBox.IsChecked == true;
        _editing.Arguments = ArgumentsBox.Text.Trim();
        _host.SaveSettings();
    }

    /// <summary>
    /// 「面板材质」切换：默认 / 液态磨砂。
    ///
    /// 为什么切完要作废窗口：WPF 的 <c>AllowsTransparency</c>（分层窗口）在建 HWND 之前就得定，
    /// 运行期改不了；而液态磨砂必须分层、默认主题必须不分层（系统亚克力要求非分层）。
    /// 所以这里只写设置，然后把现有 Qbar 窗口关掉 —— 下次唤出时 AppHost 按新主题重建。
    /// </summary>
    private void OnMaterialChanged(object sender, RoutedEventArgs e)
    {
        /* 可见性跟开关走，和"要不要写设置"是两件事：
         * 先刷界面（哪怕当前是初始化、不该写设置），再决定写不写。 */
        RefreshLiquidPanel();
        if (_host == null || _suppress) return;
        string want = MaterialLiquid.IsChecked == true ? "liquid" : "default";
        if (string.Equals(_host.Settings.Qbar.Material, want, StringComparison.OrdinalIgnoreCase)) return;
        _host.Settings.Qbar.Material = want;
        _host.SaveSettings();
        _host.InvalidateQbarWindow();
    }

    /// <summary>
    /// 液态专属参数区跟着"面板材质"开关显示 / 隐藏。
    ///
    /// 为什么必须隐藏：这一整块（档位、不透明度、染色、磨砂、折射、色散、边缘光、
    /// 自适应、投影、透镜）对"默认"材质**完全无效** —— 默认主题走 WPF 面板 + 系统亚克力，
    /// 压根不读这些值。摆在上面只会让人以为"调了没反应"。
    /// 2026-11-30 现场：用户选着"默认"，拖了半天液态滑杆，得出的结论是"参数坏了"。
    /// </summary>
    private void RefreshLiquidPanel()
    {
        if (LiquidPanel == null) return;
        LiquidPanel.Visibility = MaterialLiquid.IsChecked == true
            ? Visibility.Visible
            : Visibility.Collapsed;
        RefreshLiquidTunePanel();
    }

    /// <summary>
    /// 具体参数滑杆区（不透明度 / 模糊 / 磨砂 / 染色 / 折射 / 色散 / 边缘高光 /
    /// 自适应 / 投影 / 透镜）只在「自定义」档显示。
    ///
    /// 为什么必须隐去（v1.9.45）：预设档渲染只读档位表里的整行参数，这 10 个滑杆
    /// **一个都不参与**。以前它们常驻在档位下面，用户换了薄/常规/厚却发现还是下面
    /// 那排滑杆在决定外观 —— 现在"参数由谁决定"和"谁能调"同进同出：
    /// 选预设 = 看到档位说明；点「自定义」才展开这排滑杆。
    /// </summary>
    private void RefreshLiquidTunePanel()
    {
        if (LiquidTunePanel == null || LiquidPresetCustom == null) return;
        LiquidTunePanel.Visibility = LiquidPresetCustom.IsChecked == true
            ? Visibility.Visible
            : Visibility.Collapsed;
    }

    /// <summary>把设置里存的「自定义」滑杆值刷到 10 个滑杆上（期间不触发写回）。</summary>
    private void PushLiquidCustomToSliders(QbarOptions q)
    {
        bool prev = _suppress;
        _suppress = true;
        try
        {
            LiquidOpacitySlider.Value = Math.Clamp(q.LiquidOpacity, 20, 100);
            LiquidBlurSlider.Value = Math.Clamp(q.LiquidBlur * 100.0, 30, 300);
            LiquidFrostSlider.Value = Math.Clamp(q.LiquidFrost, 0, 100);
            LiquidTintSlider.Value = Math.Clamp(q.LiquidTint, 0, 100);
            LiquidRefractionSlider.Value = Math.Clamp(q.LiquidRefraction, 0, 100);
            LiquidChromaSlider.Value = Math.Clamp(q.LiquidChroma, 0, 100);
            LiquidRimSlider.Value = Math.Clamp(q.LiquidRim, 0, 100);
            LiquidAdaptSlider.Value = Math.Clamp(q.LiquidAdapt, 0, 100);
            LiquidShadowSlider.Value = Math.Clamp(q.LiquidShadow, 0, 100);
            LiquidLensSlider.Value = Math.Clamp(q.LiquidLens, 0, 100);
        }
        finally { _suppress = prev; }
    }

    /// <summary>当前是否「自定义」档：只有它才允许液态滑杆写回设置。</summary>
    private bool LiquidCustomActive =>
        _host != null && Core.Glass.LiquidPresets.IsCustom(_host.Settings.Qbar.LiquidPreset);

    /// <summary>这 10 个滑杆属于「自定义」档参数（预设档下隐藏且不生效）。</summary>
    private bool IsLiquidSlider(Slider s) =>
        ReferenceEquals(s, LiquidOpacitySlider) ||
        ReferenceEquals(s, LiquidBlurSlider) ||
        ReferenceEquals(s, LiquidFrostSlider) ||
        ReferenceEquals(s, LiquidTintSlider) ||
        ReferenceEquals(s, LiquidRefractionSlider) ||
        ReferenceEquals(s, LiquidChromaSlider) ||
        ReferenceEquals(s, LiquidRimSlider) ||
        ReferenceEquals(s, LiquidAdaptSlider) ||
        ReferenceEquals(s, LiquidShadowSlider) ||
        ReferenceEquals(s, LiquidLensSlider);

    private void OnAppearanceChanged(object sender, RoutedEventArgs e)
    {
        if (_host == null || _suppress) return;

        /* 液态那 10 个滑杆只在「自定义」档可写：预设档它们不参与渲染（也整块隐藏），
         * 任何残留事件都不许把滑杆位置写进自定义存档、更不许把设置改写回别的值。 */
        if (sender is Slider liquidSlider && IsLiquidSlider(liquidSlider) && !LiquidCustomActive) return;

        /* ★ 只写"动的那一个控件"自己那一项。
         *
         * 这个处理器在 XAML 里挂了 5 个滑杆 + 3 个勾选框（见「面板材质」那一块）。
         * 以前它每次都把**全部**外观字段从控件读一遍写回设置 —— 于是任何一个控件
         * 动一下，其余控件"此刻滑杆停在哪"就被当成用户意图覆盖进设置。
         * 2026-11-30 现场：13:47 的备份里「背景模糊」还是 50，14:04 用户打开设置页
         * 之后落盘的那份变成 0（「面板不透明度」同时被写成 0.3 = 滑杆下界），
         * Qbar 面板立刻从磨砂变成不透明底 —— 用户以为"磨砂效果被改没了"，
         * 其实是另一次控件事件把滑杆位置写进了设置。
         *
         * 现在按 sender 分流：谁动写谁，没动的字段一个字都不碰。 */
        switch (sender)
        {
            case Slider s when ReferenceEquals(s, ListCountSlider):
                _host.Settings.Qbar.ListCount = (int)s.Value;
                break;

            case Slider s when ReferenceEquals(s, RecentCountSlider):
                _host.Settings.Qbar.RecentCount = (int)s.Value;
                UpdateRecentCountLabel();
                break;

            case Slider s when ReferenceEquals(s, LiquidBlurSlider):
                _host.Settings.Qbar.LiquidBlur = Math.Clamp(s.Value / 100.0, 0.3, 3.0);
                UpdateLiquidLabels();
                break;

            case Slider s when ReferenceEquals(s, LiquidTintSlider):
                _host.Settings.Qbar.LiquidTint = (int)Math.Round(s.Value);
                UpdateLiquidLabels();
                break;

            case Slider s when ReferenceEquals(s, LiquidRimSlider):
                _host.Settings.Qbar.LiquidRim = (int)Math.Round(s.Value);
                UpdateLiquidLabels();
                break;

            /* ---- 2026-11-30 补的透明度 / 光学 / 色彩组 ---- */
            case Slider s when ReferenceEquals(s, LiquidOpacitySlider):
                _host.Settings.Qbar.LiquidOpacity = (int)Math.Round(s.Value);
                UpdateLiquidLabels();
                break;

            case Slider s when ReferenceEquals(s, LiquidFrostSlider):
                _host.Settings.Qbar.LiquidFrost = (int)Math.Round(s.Value);
                break;

            case Slider s when ReferenceEquals(s, LiquidRefractionSlider):
                _host.Settings.Qbar.LiquidRefraction = (int)Math.Round(s.Value);
                break;

            case Slider s when ReferenceEquals(s, LiquidChromaSlider):
                _host.Settings.Qbar.LiquidChroma = (int)Math.Round(s.Value);
                break;

            case Slider s when ReferenceEquals(s, LiquidAdaptSlider):
                _host.Settings.Qbar.LiquidAdapt = (int)Math.Round(s.Value);
                break;

            case Slider s when ReferenceEquals(s, LiquidShadowSlider):
                _host.Settings.Qbar.LiquidShadow = (int)Math.Round(s.Value);
                break;

            case Slider s when ReferenceEquals(s, LiquidLensSlider):
                _host.Settings.Qbar.LiquidLens = (int)Math.Round(s.Value);
                break;

            case Slider s when ReferenceEquals(s, FontSizeSlider):
                _host.Settings.Qbar.TextFontSize = s.Value;
                UpdateFontPreview();
                break;

            case CheckBox c when ReferenceEquals(c, ShowIconsBox):
                _host.Settings.Qbar.ShowIcons = c.IsChecked == true;
                break;

            case CheckBox c when ReferenceEquals(c, ImeOnOpenBox):
                _host.Settings.Qbar.SwitchToEnglishOnOpen = c.IsChecked == true;
                break;

            case CheckBox c when ReferenceEquals(c, ImeBackBox):
                _host.Settings.Qbar.SwitchBackOnEngine = c.IsChecked == true;
                break;

            default:
                /* 认不出是谁：宁可什么都不写，也不要把一堆滑杆位置当成用户意图存下去。 */
                return;
        }

        _host.SaveSettings();
        /* 正开着的 Qbar 立刻按新参数重画（以前只有"下次唤起"才读到新值，
         * 拖动时画面一动不动 —— 用户直接判成"参数坏了"）。 */
        _host.RefreshQbarGlass();
    }

    /// <summary>加载界面期间为 true：这时 RadioButton 的 Checked 也会触发，别让它回头去写设置。</summary>
    private bool _loadingLiquidPreset;

    /// <summary>
    /// 把「材质档位」的单选按钮设成当前值。**不触发** <see cref="ApplyLiquidPreset"/>：
    /// 加载界面只是"显示当前设置"，不该回头去写设置（那会把用户已经调好的自定义值冲掉）。
    /// </summary>
    private void SelectLiquidPreset(string? key)
    {
        _loadingLiquidPreset = true;
        try
        {
            switch (Core.Glass.LiquidPresets.NormalizeKey(key))
            {
                case "thin": LiquidPresetThin.IsChecked = true; break;
                case "thick": LiquidPresetThick.IsChecked = true; break;
                case Core.Glass.LiquidPresets.CustomKey: LiquidPresetCustom.IsChecked = true; break;
                default: LiquidPresetRegular.IsChecked = true; break;
            }
            UpdateLiquidPresetNote();
            RefreshLiquidTunePanel();
        }
        finally { _loadingLiquidPreset = false; }
    }

    /// <summary>当前界面选中的档位 key（"thin" / "regular" / "thick" / "custom"）。</summary>
    private string CurrentLiquidPresetKey()
    {
        if (LiquidPresetCustom.IsChecked == true) return Core.Glass.LiquidPresets.CustomKey;
        if (LiquidPresetThin.IsChecked == true) return "thin";
        if (LiquidPresetThick.IsChecked == true) return "thick";
        return Core.Glass.LiquidPresets.DefaultKey;
    }

    /// <summary>
    /// 当前档位的一句话性格说明。
    ///
    /// 每个预设档都写明它的关键默认值 —— 换档前就能看出薄 / 常规 / 厚差在哪
    /// （v1.9.45 起三档是完整的三套参数，不再共用下面那排滑杆）。
    /// </summary>
    private void UpdateLiquidPresetNote()
    {
        if (LiquidPresetNote == null) return;
        if (LiquidPresetCustom.IsChecked == true)
        {
            LiquidPresetNote.Text = Loc.T("自定义：下面 10 条参数都可以单独调，改完立刻生效并自动保存。");
            return;
        }
        LiquidPresetNote.Text = LiquidPresetThin.IsChecked == true
            ? Loc.T("薄雾玻璃：染色 30%、磨砂 28%、折射 20%、边缘光 35%，投影最轻（13%，半径 28 / 偏移 9），饱和度 165%。")
            : LiquidPresetThick.IsChecked == true
                ? Loc.T("厚玻璃：染色 52%、磨砂 58%、折射 33%、边缘光 46%，内阴影/描边/投影都最重（30%，半径 52 / 偏移 20）。")
                : Loc.T("常规（清透液态，参考默认）：不染色、不加霜面，靠 50% 折射与 83% 边缘光撑出玻璃厚度，投影最重（100%，半径 46 / 偏移 16）。");
    }

    private void OnLiquidPresetChanged(object sender, RoutedEventArgs e)
    {
        if (_loadingLiquidPreset || _host == null) return;
        ApplyLiquidPreset(CurrentLiquidPresetKey());
    }

    /// <summary>
    /// 换档（v1.9.45 起）：
    ///   · 薄 / 常规 / 厚 = **整档默认参数**，直接记档位 key，不去动 q.Liquid*（那是自定义档的家）；
    ///   · 自定义 = 只开滑杆。从某预设档切进来时先把该档的完整参数抄进滑杆作为起点
    ///     （画面不跳），并记下 LiquidCustomBase 供非滑杆项跟随；已经是自定义就保留用户值。
    /// 之后刷新滑杆区可见性、说明文字、落盘并让正开着的 Qbar 立刻重画。
    /// </summary>
    private void ApplyLiquidPreset(string key)
    {
        /* 同文件其它每个入口都先判 _host（视图可能在宿主挂上之前就被 XAML 触发一次），
         * 这两处漏了 —— CS8602 就是"没人在前面拦过"。补上，语义是"宿主还没就绪就不刷"。 */
        if (_host == null) return;
        QbarOptions q = _host.Settings.Qbar;
        key = Core.Glass.LiquidPresets.NormalizeKey(key);
        if (Core.Glass.LiquidPresets.IsCustom(key))
        {
            if (!Core.Glass.LiquidPresets.IsCustom(q.LiquidPreset))
            {
                Core.Glass.LiquidPresets.SeedCustomFrom(q, q.LiquidPreset);
                PushLiquidCustomToSliders(q);
            }
            q.LiquidPreset = Core.Glass.LiquidPresets.CustomKey;
        }
        else
        {
            q.LiquidPreset = key;
        }
        RefreshLiquidTunePanel();
        UpdateLiquidLabels();
        UpdateLiquidPresetNote();
        _host.SaveSettings();
        _host.RefreshQbarGlass();
    }

    /// <summary>液态磨砂参数的实时读数。</summary>
    private void UpdateLiquidLabels()
    {
        if (LiquidBlurValue == null) return;
        LiquidBlurValue.Text = Loc.F("当前 {0:P0}", LiquidBlurSlider.Value / 100.0);
        LiquidTintValue.Text = Loc.F("当前 {0}%（雾的厚度）", (int)Math.Round(LiquidTintSlider.Value));
        if (LiquidOpacityValue != null)
            LiquidOpacityValue.Text = Loc.F("当前 {0}%（越低越透）", (int)Math.Round(LiquidOpacitySlider.Value));
    }

    /// <summary>
    /// 「最近打开」条数的实时读数。
    ///
    /// 拖到 0 时必须明确写"不显示" —— 否则用户只会看到滑杆贴最左，
    /// 以为是"少了一条"，还在找为什么面板里没有最近项。
    /// </summary>
    private void UpdateRecentCountLabel()
    {
        if (RecentCountValue == null) return;
        int count = (int)RecentCountSlider.Value;
        RecentCountValue.Text = count <= 0 ? Loc.T("不显示") : Loc.F("显示 {0} 条", count);
    }



    /// <summary>字号预览：让用户直接看到调大字号后的实际效果。</summary>
    private void UpdateFontPreview()
    {
        if (FontPreview == null) return;
        double size = FontSizeSlider.Value;
        FontPreview.FontSize = size;
        // 高度按真实字形高度算，和 Qbar 输入框保持一致的行为
        FontPreview.MinHeight = Core.Text.TextMetrics.MeasureHeight(size, Loc.T("预览 Preview 文字测试 qgp"));
    }

    /* ── 搜索联想 ─────────────────────────────────────────────
       这里的写法和上面的外观卡完全一致：控件事件直接改 _host.Settings.Qbar，
       再交给 AppHost 去防抖落盘。没有额外的 ViewModel，也就不存在“界面改了
       但设置没存”的两份真相。 */

    /// <summary>启用开关和三个滑杆共用：值都直接映射到 QbarOptions 的对应字段。</summary>
    private void OnSuggestOptionsChanged(object sender, RoutedEventArgs e)
    {
        if (_host == null || _suppress) return;
        QbarOptions q = _host.Settings.Qbar;
        q.SuggestEnabled = SuggestEnabledBox.IsChecked == true;
        q.SuggestMax = (int)Math.Round(SuggestMaxSlider.Value);
        q.SuggestTimeoutMs = (int)Math.Round(SuggestTimeoutSlider.Value);
        q.SuggestCacheMinutes = (int)Math.Round(SuggestCacheSlider.Value);
        UpdateSuggestLabels();
        _host.SaveSettings();
    }

    /// <summary>
    /// 联想引擎下拉。
    ///
    /// 存的是 "auto"/"baidu"/"google"/"bing" 这种稳定字符串，不是界面索引：
    /// 以后往下拉里插一项，老配置也不会突然指向另一个引擎。
    /// </summary>
    private void OnSuggestEngineChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_host == null || _suppress) return;
        string raw = (SuggestEngineBox.SelectedItem as ComboBoxItem)?.Tag as string ?? SuggestionEngines.Auto;
        _host.Settings.Qbar.SuggestEngine = SuggestionEngines.Normalize(raw);
        UpdateSuggestCustomVisibility();
        _host.SaveSettings();
    }

    /* ── 语义层 ─────────────────────────────────────────────
       开关的写法和上面两张卡一致：控件事件直接改 QbarOptions.Search，再交给 AppHost 防抖落盘。
       过滤器 / 优先级规则 / 命令的逐条编辑界面留到后续版本，这里先保证"能不能用、窗口多大、
       要不要看调试面板"三个最影响排障的点可调。 */

    private void OnSemanticOptionsChanged(object sender, RoutedEventArgs e)
    {
        if (_host == null || _suppress) return;
        QbarSearchOptions s = _host.Settings.Qbar.Search;
        s.RulesEnabled = SemanticRulesBox.IsChecked == true;
        s.Backend = Core.Qbar.Search.QbarFileBackend.Tantivy;   // 后端固定：界面上没有"换一条路"的入口

        s.BuiltinRulesEnabled = SemanticBuiltinRulesBox.IsChecked == true;
        s.PinyinEnabled = SemanticPinyinBox.IsChecked == true;
        s.FacetsEnabled = SemanticFacetsBox.IsChecked == true;
        s.HistoryEnabled = SemanticHistoryBox.IsChecked == true;
        s.DebugPanel = SemanticDebugBox.IsChecked == true;
        s.MaxCandidates = (int)Math.Round(SemanticWindowSlider.Value);
        s.DebounceMs = (int)Math.Round(SemanticDebounceSlider.Value);
        UpdateSemanticLabels();
        _host.SaveSettings();
    }

    private void UpdateSemanticLabels()
    {
        if (SemanticWindowValue == null) return;
        SemanticWindowValue.Text = ((int)Math.Round(SemanticWindowSlider.Value)) + " 条";
        SemanticDebounceValue.Text = ((int)Math.Round(SemanticDebounceSlider.Value)) + " ms";
    }

    private void OnRefreshPinyin(object sender, RoutedEventArgs e)
    {
        QbarPinyinIndex.Invalidate();
        QbarPinyinIndex.Start();
        _host?.Notify(Loc.T("拼音索引正在后台重建"));
    }

    private void OnShowSemanticInfo(object sender, RoutedEventArgs e)
    {
        if (_host == null) return;
        QbarOptions q = _host.Settings.Qbar;
        var sb = new System.Text.StringBuilder();
        sb.AppendLine(Loc.T("过滤器（输入关键字按空格就生效，也认 doc: 这种老写法）"));
        foreach (QbarFilter filter in QbarFilterCatalog.Create(q.Filters).All)
            sb.AppendLine("  " + filter.Keyword + ":  " + filter.Name);
        sb.AppendLine();
        sb.AppendLine(Loc.T("命令（首词命中即执行）"));
        foreach (QbarCommand command in QbarCommandStore.Effective(q.Commands))
            sb.AppendLine("  " + command.Keyword + "  " + command.Title);
        sb.AppendLine();
        sb.AppendLine(Loc.F("优先级规则：生效 {0} 条（内置包{1}）",
            QbarPriorityResolver.Create(q.Search.RulesEnabled, q.Search.BuiltinRulesEnabled, q.Priority).Count,
            q.Search.BuiltinRulesEnabled ? Loc.T("已启用") : Loc.T("已关闭")));
        foreach (QbarPriorityRule rule in q.Priority)
            sb.AppendLine("  " + rule.Level + "  " + (rule.FolderPath ?? "") + "  " + (rule.NameRegex ?? ""));
        AppDialog.Info(this, sb.ToString(), Loc.T("Qbar 语义层"));
    }

    /// <summary>下拉框回显：认不出的值统一落到“跟随当前搜索引擎”。</summary>
    private void SelectSuggestEngine(string? configured)
    {
        if (SuggestEngineBox == null) return;
        /* 按 Tag 选中，不按索引：v1.7.87 往下拉里插了四项，索引会整体后移，
         * 按索引写等于每加一个引擎就要改一次这里（漏改就会指到别人身上）。 */
        string engine = SuggestionEngines.Normalize(configured);
        bool matched = false;
        foreach (object item in SuggestEngineBox.Items)
        {
            if (item is not ComboBoxItem row) continue;
            if (!string.Equals(row.Tag as string, engine, StringComparison.OrdinalIgnoreCase)) continue;
            SuggestEngineBox.SelectedItem = row;
            matched = true;
            break;
        }
        if (!matched) SuggestEngineBox.SelectedIndex = 0;
        UpdateSuggestCustomVisibility();
    }

    /// <summary>
    /// 自定义联想面板的显隐 + 回显（v1.7.86）。
    ///
    /// 只在选中「自定义接口」时出现：这一组字段对内置引擎没有任何意义，
    /// 常驻显示会让"跟随当前引擎"的用户以为自己漏配了什么。
    /// </summary>
    private void LoadSuggestCustom()
    {
        if (SuggestCustomUrlBox == null) return;
        if (_host == null) return;                 // 同上：宿主未就绪，不碰设置
        _suppress = true;
        try
        {
            QbarOptions q = _host.Settings.Qbar;
            SuggestCustomUrlBox.Text = q.SuggestCustomUrl ?? "";
            SuggestCustomRefererBox.Text = q.SuggestCustomReferer ?? "";
            SuggestCustomCookieBox.Text = q.SuggestCustomCookie ?? "";
            SuggestCustomPathBox.Text = q.SuggestCustomJsonPath ?? "";
        }
        finally { _suppress = false; }

        UpdateSuggestCustomVisibility();
    }

    private void UpdateSuggestCustomVisibility()
    {
        if (SuggestCustomPanel == null) return;
        string engine = (SuggestEngineBox?.SelectedItem as ComboBoxItem)?.Tag as string ?? SuggestionEngines.Auto;
        SuggestCustomPanel.Visibility = SuggestionEngines.Normalize(engine) == SuggestionEngines.Custom
            ? Visibility.Visible
            : Visibility.Collapsed;
    }

    /// <summary>
    /// 预设：一键把"地址 + Referer + 空路径"填进四个框（v1.7.87）。
    ///
    /// 为什么要有：自定义那四个框对普通用户就是一张白纸，绝大多数人不知道
    /// 该填什么、填了也不知道对不对。给四条现成的，等于把"能用的起点"直接摊开；
    /// 填进去之后仍然可以改（比如换 Referer、补 JSON 路径）。
    /// </summary>
    private void OnSuggestCustomPreset(object sender, SelectionChangedEventArgs e)
    {
        if (_host == null || _suppress) return;
        string tag = (SuggestCustomPreset?.SelectedItem as ComboBoxItem)?.Tag as string ?? "";
        (string Url, string Referer) preset = tag switch
        {
            "bilibili" => ("https://s.search.bilibili.com/main/suggest?term={q}", "https://www.bilibili.com"),
            "taobao" => ("https://suggest.taobao.com/sug?code=utf-8&q={q}", "https://www.taobao.com/"),
            "wikipedia" => ("https://zh.wikipedia.org/w/api.php?action=opensearch&format=json&limit=8&search={q}", ""),
            "youtube" => ("https://suggestqueries.google.com/complete/search?client=firefox&ds=yt&q={q}", ""),
            _ => ("", ""),
        };
        if (preset.Url.Length == 0) return;

        _suppress = true;
        try
        {
            SuggestCustomUrlBox.Text = preset.Url;
            SuggestCustomRefererBox.Text = preset.Referer;
            SuggestCustomPathBox.Text = "";
        }
        finally { _suppress = false; }

        OnSuggestCustomChanged(SuggestCustomUrlBox, null!);
        SuggestCustomStatus.Text = Loc.T("已填入预设，点「测试」验证一下。");
    }

    /// <summary>自定义联想的四个字段：改一个字就落盘（和这一页其它控件同一套写法）。</summary>
    private void OnSuggestCustomChanged(object sender, TextChangedEventArgs e)
    {
        if (_host == null || _suppress) return;
        QbarOptions q = _host.Settings.Qbar;
        q.SuggestCustomUrl = SuggestCustomUrlBox.Text?.Trim() ?? "";
        q.SuggestCustomReferer = SuggestCustomRefererBox.Text?.Trim() ?? "";
        q.SuggestCustomCookie = SuggestCustomCookieBox.Text?.Trim() ?? "";
        q.SuggestCustomJsonPath = SuggestCustomPathBox.Text?.Trim() ?? "";
        _host.SaveSettings();
    }

    /// <summary>
    /// 「测试」：拿当前输入真跑一次，把结果写在按钮右边。
    ///
    /// 为什么必须有这个按钮：联想接口的失败全是静默的（返回空），
    /// 没有它用户只会看到"选了自定义、打字没反应"，然后来问"是不是坏了"。
    /// </summary>
    private async void OnSuggestCustomTest(object sender, RoutedEventArgs e)
    {
        if (_host == null) return;

        string keyword = "天气";
        string url = SuggestCustomUrlBox.Text?.Trim() ?? "";
        if (!CustomSuggestionProvider.IsUsableTemplate(url))
        {
            SuggestCustomStatus.Text = Loc.T("模板不可用：必须是 http/https，并且包含 {q}");
            return;
        }

        SuggestCustomStatus.Text = Loc.T("正在测试…");
        try
        {
            var cfg = new SuggestEngineConfig
            {
                Engine = SuggestionEngines.Custom,
                Max = 5,
                CustomUrl = url,
                CustomReferer = SuggestCustomRefererBox.Text?.Trim() ?? "",
                CustomCookie = SuggestCustomCookieBox.Text?.Trim() ?? "",
                CustomJsonPath = SuggestCustomPathBox.Text?.Trim() ?? "",
            };

            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(8));
            (bool ok, int count, string first, long ms) =
                await SuggestionEngines.ProbeAsync(cfg, keyword, cts.Token);

            SuggestCustomStatus.Text = ok
                ? Loc.F("成功：{0} 条 / {1}ms / 首条「{2}」", count, ms, first)
                : Loc.F("没取到词（{0}ms）。接口不通、需要登录/签名，或模板参数不对。", ms);
        }
        catch (Exception ex)
        {
            SuggestCustomStatus.Text = Loc.T("测试失败：") + ex.Message;
        }
    }

    /// <summary>
    /// 滑杆读数。
    ///
    /// 0 分钟必须明确写“不缓存”：否则用户看到 0 只会以为坏了，
    /// 或者以为“0 分钟”等于默认值。
    /// </summary>
    private void UpdateSuggestLabels()
    {
        if (SuggestMaxValue == null || SuggestTimeoutValue == null || SuggestCacheValue == null) return;
        SuggestMaxValue.Text = Loc.F("显示 {0} 条", (int)Math.Round(SuggestMaxSlider.Value));
        SuggestTimeoutValue.Text = Loc.F("{0} 毫秒", (int)Math.Round(SuggestTimeoutSlider.Value));
        int minutes = (int)Math.Round(SuggestCacheSlider.Value);
        SuggestCacheValue.Text = minutes <= 0 ? Loc.T("不缓存") : Loc.F("{0} 分钟", minutes);
    }

    /// <summary>
    /// 外观恢复默认：**只重置外观字段**。
    ///
    /// 以前这里整块 `_host.Settings.Qbar = new QbarOptions()` —— 顺手把过滤器、
    /// 优先级规则、命令、固定项目、语义层开关全清了。用户点「恢复默认外观」
    /// 只是想调回颜色字号，结果文件搜索的整套配置没了。
    /// </summary>
    private void OnResetAppearance(object sender, RoutedEventArgs e)
    {
        if (_host == null) return;
        QbarOptions q = _host.Settings.Qbar;
        QbarOptions def = new();

        q.PanelColor = def.PanelColor;
        q.PanelOpacity = def.PanelOpacity;
        q.BlurStrength = def.BlurStrength;
        q.Width = def.Width;
        q.TextFontSize = def.TextFontSize;
        q.ListCount = def.ListCount;
        q.LineHeight = def.LineHeight;
        q.AccentColor = def.AccentColor;
        q.ShowIcons = def.ShowIcons;
        q.RecentCount = def.RecentCount;
        q.SwitchToEnglishOnOpen = def.SwitchToEnglishOnOpen;
        q.SwitchBackOnEngine = def.SwitchBackOnEngine;

        _host.SaveSettings();
        Refresh();
        _host.Notify(Loc.T("Qbar 外观已恢复默认"));
    }

    /// <summary>面板位置恢复默认：清掉"拖动过"的标记，下次唤出回到上方居中。</summary>
    private void OnResetPosition(object sender, RoutedEventArgs e)
    {
        if (_host == null) return;
        QbarOptions q = _host.Settings.Qbar;
        q.CustomPosition = false;
        q.PositionX = 0.5;
        q.PositionY = 0.3;
        _host.SaveSettings();
        UpdatePositionLabel();
        _host.Notify(Loc.T("Qbar 位置已恢复默认"));
    }

    /// <summary>位置状态文案：默认摆位 vs 用户自己拖过的位置。</summary>
    private void UpdatePositionLabel()
    {
        if (PositionValue == null || _host == null) return;
        QbarOptions q = _host.Settings.Qbar;
        PositionValue.Text = q.CustomPosition
            ? Loc.F("已自定义（水平 {0}% · 垂直 {1}%）",
                Math.Round(q.PositionX * 100), Math.Round(q.PositionY * 100))
            : Loc.T("默认（工作区上方居中）");
    }

    /// <summary>
    /// 文件搜索的状态行 —— 报的是进程内 tantivy 索引的状态。
    ///
    /// 语义层把检索整块交给了进程内索引（单一后端，没有第二条路），所以这一页唯一
    /// 有意义的"索引状态"就是：原生库能不能加载、索引建到哪一步、建好之后有多少文件。
    /// 没就绪时每 900ms 刷一次，就绪后立刻停表 —— 让一个定时器长期空转是最没必要的开销。
    /// ★ v1.9.40：就绪但还有**待提交**的文档时不许停表 —— 否则「待提交 N 条 · 最多再等 S 秒」
    /// 会定格在那一刻不再刷新（pending 最长只活 60 秒，900ms 一拍等得起）。
    /// </summary>
    private void RefreshIndexStatus()
    {
        if (IndexState == null) return;

        ApplyIndexStatus();
        /* 「建完了」要三样一起看：`Ready` 只是"索引里有文档"，
         * 重建过程中它可能还是 1（v1.7.13，见 QbarIndex.IsRebuildDone 的注释）。
         * ★ v1.9.40：再加上 PendingCommits == 0 —— 还有没落盘的文档就要继续刷。 */
        if (QbarIndex.Ready && !QbarIndex.Building && !QbarIndex.Starting
            && QbarIndex.PendingCommits == 0) { _indexTimer?.Stop(); return; }

        /* 没就绪就顺手把索引拉起来（后台线程、内部有并发保护）。
         * 用户打开这一页多半就是"文件搜索不出东西"，让他点第二次才动是多余的。 */
        QbarIndex.Start();

        if (_indexTimer == null)
        {
            _indexTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(900) };
            _indexTimer.Tick += OnIndexTimerTick;
        }
        if (!_indexTimer.IsEnabled) _indexTimer.Start();
    }

    private void OnIndexTimerTick(object? sender, EventArgs e)
    {
        ApplyIndexStatus();
        /* ★ v1.9.40：与 RefreshIndexStatus 同一条停表条件：还有待提交就接着刷（见那处注释）。 */
        if (QbarIndex.Ready && !QbarIndex.Building && !QbarIndex.Starting
            && QbarIndex.PendingCommits == 0) _indexTimer?.Stop();
    }

    /// <summary>
    /// 三种状态：索引可用 / 正在建立 / 原生库加载不了。
    /// 都只是"暂时搜不到文件"，别画成红色故障；每种状态都给一句下一步怎么办。
    /// </summary>
    private void ApplyIndexStatus()
    {
        if (IndexState == null) return;

        ApplyIndexRebuildBar();
        IndexInfo.Text = Loc.T("索引目录：") + QbarIndex.IndexDir;

        /* ★ 2026-12-13：这一轮写入的**结论**（自愈 vs 真的亏了），来源是纯函数
         * `QbarIndex.DescribeWriteFault`（`--selftest` 与命令行报告用的是同一条）。
         *
         * 为什么这一页必须跟着改：以前这一页只看 `Ready` —— 就绪就画绿点、
         * 写"可用"，一个字都不提"这一轮中途坏过 26 次"（`Problem` 会被后来成功的
         * 提交清空，`WriteFaultNote` 从来没被这一页读过）。于是同一个进程里：
         * 命令行说"写入异常 … 失败"，设置页说"可用"，两句都对用户说了一遍，
         * 而他不知道该信哪个。
         *
         * 更要紧的是反方向：真的丢条时（`DroppedDocs > 0`）也可能"就绪"，
         * 这一页照样画绿点 —— 2026-12-11 那次 58% 文档静默丢失，用户就是这么
         * 一直以为没事的。所以这里分开两件事：
         *   · 自愈且没丢条 → 只念自愈，**页面上不出现"失败"字样**；
         *   · 真的丢条 / 没建成 → 红点 + 结论行**排在最前面**，绝不因为这次改动被藏起来。 */
        bool realLoss = QbarIndex.WriteFaultIsRealLoss(QbarIndex.DroppedDocs, QbarIndex.CurrentPhase);
        string verdict = QbarIndex.DescribeWriteFault(
            QbarIndex.DroppedDocs, QbarIndex.ReplayedBackDocs, QbarIndex.HealCount,
            QbarIndex.CurrentPhase, QbarIndex.WriteFaultNote, QbarIndex.LastHealText);

        if (!TantivyApi.IsAvailable)
        {
            IndexState.Text = Loc.T("索引原生库没能加载");
            IndexDetail.Text = TantivyApi.StatusText
                               + "\n" + Loc.T("ipidx.dll 随程序发布，正常情况下就在程序目录里。这里报错时点「刷新状态」重试一次；仍然不行说明文件被杀软隔离或位数不对（只支持 x64）。");
            IndexDot.Fill = (Brush)FindResource("Brush.Warning");
            SetStartButton(Loc.T("重建索引"), true);
            return;
        }

        if (QbarIndex.Building || !QbarIndex.Ready)
        {
            /* v1.9.10：两句都改成**按状态机取词**。原来这里写死 `Loc.T("正在建立索引")`，
             * 而英文包里根本没有这条 —— 英文界面上它就是一句中文。 */
            IndexState.Text = QbarIndex.Building
                ? Loc.T("正在建立索引")
                : QbarIndex.StatusText;
            /* 进度要看得见（v1.7.13）：重建时这几个数字在动，用户才知道按钮真的干活了。 */
            string progress = QbarIndex.Building && (QbarIndex.ScannedFiles > 0 || QbarIndex.ScannedDirs > 0)
                ? "\n" + Loc.F("已扫 {0} 个文件 / {1} 个目录…",
                    QbarIndex.ScannedFiles.ToString("N0"), QbarIndex.ScannedDirs.ToString("N0"))
                : "";
            IndexDetail.Text = QbarIndex.StatusText
                               + (QbarIndex.Problem.Length > 0 ? "\n" + QbarIndex.Problem : "")
                               + progress
                               + "\n" + Loc.T("第一次建索引要扫一遍常用目录，几十万文件通常一两分钟；建好之后增量在后台维护，不用再等。")
                               + AppendVerdictText(verdict);
            IndexDetail.ToolTip = QbarIndex.WriteFaultNote.Length > 0 ? QbarIndex.WriteFaultNote : null;
            IndexDot.Fill = (Brush)FindResource("Brush.Warning");
            SetStartButton(Loc.T("正在建立…"), false);
            return;
        }

        IndexState.Text = Loc.T("可用");
        /* ★ v1.9.41：`BuiltAt` 为 MinValue（这一轮还没建完/没打开过索引）是"不知道"，
         * 不是"公元 1 年"—— 以前这里会原样格式化出 `0001-01-01 00:00:00`。 */
        string builtAtText = QbarIndex.BuiltAt == DateTime.MinValue
            ? Loc.T("未知")
            : QbarIndex.BuiltAt.ToString("yyyy-MM-dd HH:mm:ss");
        string stateLine = Loc.F("{0} 个文件 · {1} 个文件夹 · {2} MB · 建索引于 {3}",
                QbarIndex.FileCount, QbarIndex.DirCount,
                (QbarIndex.IndexBytes / 1024.0 / 1024.0).ToString("0.0"),
                builtAtText)
            + "\n" + Loc.T("实时监视：") + QbarIndex.WatcherStatus;
        /* ★ v1.9.40：有待提交的文档就把条数和最多还要等几秒写出来（纯函数，自检钉住）。
         * 没有待提交时 DescribePendingCommit 返回空串，这一行逐字不变。
         * 为什么必须写：这道时间闸出过"状态全绿 + 刚建的文件搜不到"的 bug ——
         * 状态卡只报「可用 · 实时监视」等于撒谎，pending 与剩余等待摆出来才说实话。 */
        string pendingCommitText = QbarIndex.DescribePendingCommit(QbarIndex.PendingCommits, QbarIndex.MsSinceCommit);
        if (pendingCommitText.Length > 0) stateLine += "\n" + pendingCommitText;
        /* 真的亏了就把结论**顶到第一行**：这一页是用户唯一会主动来看的地方，
         * 埋在计数和"实时监视"后面等于没说。自愈过的轮次排在后面 —— 它是背景信息。 */
        IndexDetail.Text = realLoss ? verdict + "\n" + stateLine : stateLine + AppendVerdictText(verdict);
        IndexDetail.ToolTip = realLoss && QbarIndex.WriteFaultNote.Length > 0 ? QbarIndex.WriteFaultNote : null;
        IndexDot.Fill = (Brush)FindResource(realLoss ? "Brush.Danger" : "Brush.Success");
        SetStartButton(Loc.T("重建索引"), true);
    }

    /// <summary>
    /// 把 `DescribeWriteFault` 的结论接到一段文案后面（空串就什么都不加）。
    ///
    /// 它本身是中文（和 <see cref="QbarIndex.Problem"/> 一样是**数据**不是文案），
    /// 所以不走 `Loc.T` —— 失败原话、路径、条数这些内容本来就不该被翻译；
    /// 英文界面里它跟在译文后面，读者看到的是"一句英文 + 一段原始现场"。
    /// </summary>
    private static string AppendVerdictText(string verdict)
        => verdict.Length == 0 ? "" : "\n" + verdict;

    /// <summary>
    /// 「重建索引」的进度条 + 状态行。
    ///
    /// 为什么不画百分比：<c>QbarIndex</c> 里**没有**百分比字段（它只报"已扫多少个文件/目录"，
    /// 而总共有多少根本不知道 —— 那正是扫描阶段）。所以这里的条形图一律是不确定的动画。
    /// 宁可不给百分比，也不自己造一个假的：一个永远卡在 37% 的条比没有更让人着急。
    ///
    /// 撞上限（文件 250,000 / 目录 200,000）必须**显眼**说出来：
    /// 那意味着这一轮只索引了一部分，搜索结果会缺东西 —— 不说的话，
    /// 用户看到的只是一个"每年都在变小的数字"。
    /// 判据复用 QbarIndex 自己的 <see cref="QbarIndex.ScanCapped"/>，不另造状态字段。
    /// </summary>
    private void ApplyIndexRebuildBar()
    {
        if (IndexRebuildBar == null || IndexRebuildStatus == null) return;

        /* 三个判据缺一不可，第三个是 2026-12-12 现场故障补上的：
         *
         * <c>RequestRebuildCore</c> 先 <c>SetPhase(QbarPhase.Rebuilding)</c> 再起线程，
         * 而 <c>_starting</c> 要等新线程跑到 <c>Worker</c> 第一行才置 1 ——
         * 这中间有个窗口，`Building || Starting` 两盏灯都是 0。
         * 以前那个窗口里进度条不出现（点下去什么都没发生），
         * 而线程一旦在打开索引那一步失败（撞锁 -6 → OpenFailed → 提前 return 放掉 _starting），
         * 条子就再也起不来了 —— 用户看到的是"按钮文字闪一下，然后提示索引打开失败"。
         *
         * 加上 Rebuilding 之后，进度条从**点击那一拍**就出现，一路覆盖到状态机真的给出结论。 */
        bool building = QbarIndex.Building || QbarIndex.Starting
                        || QbarIndex.CurrentPhase == QbarIndex.QbarPhase.Rebuilding;
        if (building)
        {
            IndexRebuildBar.Visibility = Visibility.Visible;
            IndexRebuildBar.IsIndeterminate = true;
            IndexRebuildStatus.Visibility = Visibility.Visible;
            IndexRebuildStatus.Text = QbarIndex.StatusText
                + (QbarIndex.ScannedFiles > 0 || QbarIndex.ScannedDirs > 0
                    ? "\n" + Loc.F("已扫 {0} 个文件 / {1} 个目录…",
                        QbarIndex.ScannedFiles.ToString("N0"), QbarIndex.ScannedDirs.ToString("N0"))
                    : "");
            return;
        }

        IndexRebuildBar.Visibility = Visibility.Collapsed;
        IndexRebuildBar.IsIndeterminate = false;

        /* 不在建了：这一轮已经收尾，把**结论**留在屏幕上（toast 几秒就没了，
         * 用户回头看到的应该还是同一句实话）。 */
        var lines = new List<string>();
        if (QbarIndex.ScanCapped)
            lines.Add(Loc.T("已达上限：本轮只索引了一部分文件，剩余目录被截断，搜索结果会不全。"));
        /* 没就绪时 Problem 已经写在上面那条 IndexDetail 里了，这里不再重复一遍
         * （同一张卡里同一句话出现两次，看着像界面坏了）；就绪而 Problem 非空
         * （例如撞了配额）才是这里唯一能说的地方。 */
        if (QbarIndex.Ready && QbarIndex.Problem.Length > 0)
            lines.Add(QbarIndex.Problem);
        /* ★ 2026-12-13：这一轮**真的亏了**（丢过条 / 状态不可搜）时，结论也要留在这条
         * 状态行上 —— toast 几秒就没了，用户回头看到的应该还是同一句实话。
         * 自愈且没丢条的轮次**不**放这儿：那是背景信息，不是"你现在要做点什么"。 */
        if (QbarIndex.Ready && QbarIndex.WriteFaultIsRealLoss(QbarIndex.DroppedDocs, QbarIndex.CurrentPhase))
        {
            string verdict = QbarIndex.DescribeWriteFault(
                QbarIndex.DroppedDocs, QbarIndex.ReplayedBackDocs, QbarIndex.HealCount,
                QbarIndex.CurrentPhase, QbarIndex.WriteFaultNote, QbarIndex.LastHealText);
            if (verdict.Length > 0) lines.Add(verdict);
        }

        IndexRebuildStatus.Text = string.Join("\n", lines);
        IndexRebuildStatus.Visibility = lines.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    /// <summary>按钮文案跟着状态变：正在建的时候按下去只会把两趟扫描叠在一起。</summary>
    private void SetStartButton(string text, bool enabled)
    {
        if (RebuildIndexButton == null) return;
        RebuildIndexButton.Content = text;
        RebuildIndexButton.IsEnabled = enabled;
        RebuildIndexButton.ToolTip = enabled
            ? Loc.T("丢掉现有索引重扫一遍（索引就在本程序里，不装任何外部软件）。")
            : Loc.T("索引正在建立，建完会自动变成可点。");
    }

    /// <summary>
    /// 「刷新状态」：立刻把状态行重画一遍，并**说一句话**（v1.7.13）。
    ///
    /// 以前它只调 applyIndexStatus() —— 状态没变的时候屏幕上什么都不动，
    /// 用户点下去的唯一感受就是"这个按钮没实现"。现在至少给一句带数字的回执，
    /// 顺便把"正在建"的进度也念出来。
    /// </summary>
    private void OnRefreshIndex(object sender, RoutedEventArgs e)
    {
        RefreshIndexStatus();
        _host?.Notify(IndexSummaryLine());
    }

    /// <summary>一句话说清现在的索引状态（刷新回执、重建完成回执都用它）。</summary>
    private static string IndexSummaryLine()
    {
        if (!TantivyApi.IsAvailable) return Loc.T("索引原生库没能加载（ipidx.dll 不在或被杀软隔离）");

        if (QbarIndex.Building || QbarIndex.Starting)
        {
            return Loc.F("正在建立索引：已扫 {0} 个文件 / {1} 个目录",
                QbarIndex.ScannedFiles.ToString("N0"), QbarIndex.ScannedDirs.ToString("N0"));
        }

        if (!QbarIndex.Ready)
        {
            return QbarIndex.Problem.Length > 0
                ? QbarIndex.Problem
                : Loc.T("索引还没建立：打开这一页会自动开始建");
        }

        return Loc.F("索引可用：{0} 个文件 / {1} 个目录 · 建索引于 {2}",
            QbarIndex.FileCount.ToString("N0"), QbarIndex.DirCount.ToString("N0"),
            QbarIndex.BuiltAt.ToString("yyyy-MM-dd HH:mm:ss"))
            /* ★ 2026-12-13：`就绪` 不等于 `这一轮没亏`。丢过条时回执不能只说"可用" ——
             * 用户点「刷新状态」得到的下一句话就是他对这次索引质量的认知。
             * 自愈过的轮次不追加（回执再长就没人读了，那件事在卡片正文里）。 */
            + (QbarIndex.WriteFaultIsRealLoss(QbarIndex.DroppedDocs, QbarIndex.CurrentPhase)
                ? " · " + QbarIndex.DescribeWriteFault(QbarIndex.DroppedDocs, QbarIndex.ReplayedBackDocs,
                    QbarIndex.HealCount, QbarIndex.CurrentPhase, QbarIndex.WriteFaultNote, QbarIndex.LastHealText)
                : "");
    }

    // ─────────────────────────── 正文索引 ───────────────────────────

    /// <summary>正文索引那张卡：控件跟随设置，状态行跟随后台服务。</summary>
    private void RefreshContentCard()
    {
        if (_host == null) return;
        QbarContentOptions opt = _host.Settings.Qbar.Content ??= new QbarContentOptions();

        _suppress = true;
        ContentEnabledBox.IsChecked = opt.Enabled;
        ContentExtBox.Text = opt.Extensions ?? "";
        ContentMaxMbBox.Text = Math.Max(1, opt.MaxFileBytes / 1024 / 1024).ToString();
        ContentPdfPagesBox.Text = Math.Max(1, opt.MaxPdfPages).ToString();
        _suppress = false;

        /* v1.9.10：这句原来是 Core 里的中文串，现在按 CurrentPhase + 计数在 UI 侧拼，
         * 英文界面才不会出现"Content index: 1.4 万 条"。 */
        ContentState.Text = ContentPhaseText.Describe();
        ContentRootList.ItemsSource = new List<string>(opt.Roots ?? new List<string>());
        ContentInfo.Text = Loc.T("索引目录：") + ContentIndex.IndexDir
                           + "\n" + Loc.T("当前实际范围：") + (ContentIndex.Roots.Count == 0
                               ? Loc.T("（还没开始建）")
                               : string.Join(" ；", ContentIndex.Roots))
                           + "\n" + Loc.T("改扩展名 / 上限 / 范围后需要点「重建正文索引」才生效；关掉开关后立刻退回只按文件名搜索。");
    }

    private void OnContentAddFolder(object sender, RoutedEventArgs e)
    {
        if (_host == null) return;
        using var dlg = new System.Windows.Forms.FolderBrowserDialog
        {
            Description = Loc.T("选择要索引正文的文件夹"),
            UseDescriptionForTitle = true,
            ShowNewFolderButton = false,
        };
        if (dlg.ShowDialog() != System.Windows.Forms.DialogResult.OK) return;
        AddContentRoot(dlg.SelectedPath);
    }

    private void OnContentAddDrive(object sender, RoutedEventArgs e)
    {
        if (_host == null || sender is not Button btn) return;
        var menu = new ContextMenu();
        foreach (System.IO.DriveInfo drive in System.IO.DriveInfo.GetDrives())
        {
            try
            {
                if (!drive.IsReady) continue;
                if (drive.DriveType != System.IO.DriveType.Fixed && drive.DriveType != System.IO.DriveType.Removable) continue;
                string root = drive.RootDirectory.FullName;
                string label = (drive.VolumeLabel ?? "").Trim();
                var item = new MenuItem { Header = label.Length > 0 ? root + "  " + label : root };
                item.Click += (_, _) => AddContentRoot(root);
                menu.Items.Add(item);
            }
            catch { /* 盘刚好被拔掉 / 没就绪 */ }
        }
        if (menu.Items.Count == 0)
        {
            _host.Notify(Loc.T("没有可添加的磁盘"));
            return;
        }
        menu.PlacementTarget = btn;
        menu.Placement = System.Windows.Controls.Primitives.PlacementMode.Bottom;
        menu.IsOpen = true;
    }

    private void OnContentRemoveRoot(object sender, RoutedEventArgs e)
    {
        if (_host == null) return;
        if (ContentRootList.SelectedItem is not string root) return;

        var roots = new List<string>(_host.Settings.Qbar.Content?.Roots ?? new List<string>());
        roots.RemoveAll(x => string.Equals(x, root, StringComparison.OrdinalIgnoreCase));
        ApplyContentRoots(roots);
    }

    private void AddContentRoot(string path)
    {
        if (_host == null || string.IsNullOrWhiteSpace(path)) return;
        var roots = new List<string>(_host.Settings.Qbar.Content?.Roots ?? new List<string>());
        if (roots.Any(x => string.Equals(x, path, StringComparison.OrdinalIgnoreCase))) return;
        roots.Add(path);
        ApplyContentRoots(roots);

        /* 整块盘要单独提醒：目录项可能是几百万条，首次抽取会跑很久。
         * 不拦着用户选 —— 只把代价说清楚，并告诉他进度在右下角、可以随时关。 */
        bool isDrive = path.Length <= 3 && path.EndsWith(":\\", StringComparison.Ordinal);
        if (isDrive)
        {
            _host.Notify(Loc.T("已添加整块磁盘：首次抽取可能要几十分钟，进度在右下角，可随时关掉开关或改成具体文件夹。"));
        }
    }

    private void ApplyContentRoots(List<string> roots)
    {
        if (_host == null) return;
        QbarContentOptions opt = _host.Settings.Qbar.Content ??= new QbarContentOptions();
        opt.Roots = roots;
        _host.SaveSettings();
        RefreshContentCard();
        _host.Notify(Loc.T("生效范围已改：点「重建正文索引」后按新范围重抽。"));
    }

    private void OnContentRefresh(object sender, RoutedEventArgs e) => RefreshContentCard();

    private void OnContentEnabledChanged(object sender, RoutedEventArgs e)
    {
        if (_host == null || _suppress) return;
        QbarContentOptions opt = _host.Settings.Qbar.Content ??= new QbarContentOptions();
        opt.Enabled = ContentEnabledBox.IsChecked == true;
        _host.SaveSettings();

        if (opt.Enabled)
        {
            ContentIndex.Start();
            _host.Notify(Loc.T("已启用正文索引：第一次会在后台建立，建好之前按文件名搜索不受影响。"));
        }
        else
        {
            ContentIndex.Stop();
            _host.Notify(Loc.T("已关闭正文索引：现在只按文件名搜索（索引文件留在磁盘上，重新打开即用）。"));
        }
        RefreshContentCard();
    }

    private void OnContentOptionsChanged(object sender, RoutedEventArgs e)
    {
        if (_host == null || _suppress) return;
        QbarContentOptions opt = _host.Settings.Qbar.Content ??= new QbarContentOptions();

        opt.Extensions = (ContentExtBox.Text ?? "").Trim();
        if (int.TryParse(ContentMaxMbBox.Text, out int mb)) opt.MaxFileBytes = Math.Clamp(mb, 1, 512) * 1024 * 1024;
        if (int.TryParse(ContentPdfPagesBox.Text, out int pages)) opt.MaxPdfPages = Math.Clamp(pages, 1, 2000);
        _host.SaveSettings();
        RefreshContentCard();
    }

    private void OnContentRebuild(object sender, RoutedEventArgs e)
    {
        /* ★ 这里以前还有一句 `Notify("正文索引已在后台重建：…")` —— 已删掉。
         *
         * 它是在**还没开始抽**之前就宣布成功的：RequestRebuild 一旦在删旧目录那一步失败
         * （用户现场就是这样），屏幕上那句"已在后台重建"就是假话，而真正的失败原因
         * 只进了日志。用户被骗了一整轮，还以为是自己没等够。
         * 现在改成：点了就先起表，进度与最终结论全部由 ApplyContentProgress 按
         * ContentIndex 的**真实状态**写出来（失败原因原样显示，不许只留日志）。 */
        RefreshContentCard();
        StartContentProgressWatch();
        Task.Run(() => ContentIndex.RequestRebuild());
    }

    /// <summary>
    /// 起表盯正文索引重建的进度（500ms 一次，直到这一轮收尾）。
    ///
    /// 为什么是轮询而不是订阅 <c>ContentIndex.ProgressChanged</c>：
    /// 那个事件是从**后台线程**发的，每个订阅点都得自己往 Dispatcher 上跳一次；
    /// 而这一页只需要"活着的时候每 500ms 看一眼"，轮询既不需要管线程，
    /// 也不会在页面被丢弃后留一个仍持有它的委托。
    /// </summary>
    private void StartContentProgressWatch()
    {
        _contentRebuildPending = true;
        _contentRebuildRequestTick = Environment.TickCount64;

        if (_contentProgressTimer == null)
        {
            _contentProgressTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(500) };
            _contentProgressTimer.Tick += OnContentProgressTick;
        }
        if (!_contentProgressTimer.IsEnabled) _contentProgressTimer.Start();

        // 立刻画一次：别让用户先盯着一个空的 500ms
        OnContentProgressTick(null, EventArgs.Empty);
    }

    /// <summary>
    /// 停表。这一轮收尾、页面被丢弃（<c>Unloaded</c>）、窗口关闭都要走到这里 ——
    /// 漏一条就是"界面关了它还在改控件"的孤儿定时器。
    /// </summary>
    private void StopContentProgressWatch()
    {
        _contentRebuildPending = false;
        _contentProgressTimer?.Stop();
    }

    private void OnContentProgressTick(object? sender, EventArgs e)
    {
        try
        {
            ApplyContentProgress();
        }
        catch (Exception ex)
        {
            /* 定时器 Tick 里抛出去的异常会打断 Dispatcher 的计时链路；
             * 更糟的是每 500ms 抛一次、把 app.log 刷成这个异常。
             * 兜住并停表 —— 进度条不刷新，远好过整页不可用。 */
            InputPlus.Core.CoreLog.Swallow(ex, "刷新正文索引进度");
            StopContentProgressWatch();
        }
    }

    /// <summary>
    /// 把 ContentIndex 的真实状态画到进度条与状态行上。**必须在 Dispatcher 上调用**
    /// （它直接改控件，而那些状态字段是后台抽取线程写的）。
    ///
    /// 三种结局都要说出来，一句都不许省：
    ///   · 还在抽 → 有百分比就画百分比，没有就画不确定动画；
    ///   · 抽完了 → "已重建：N 条"；
    ///   · 停了但没就绪 → <see cref="ContentIndex.Problem"/> 原样显示（失败原因不许只留日志）。
    /// </summary>
    private void ApplyContentProgress()
    {
        if (ContentRebuildBar == null) return;

        if (ContentIndex.Building)
        {
            _contentRebuildPending = false;
            int percent = ContentIndex.Progress;
            ContentRebuildBar.Visibility = Visibility.Visible;
            ContentRebuildStatus.Visibility = Visibility.Visible;

            if (percent >= 0)
            {
                ContentRebuildBar.IsIndeterminate = false;
                ContentRebuildBar.Value = Math.Min(100, percent);
                ContentRebuildStatus.Text = ContentPhaseText.Progress(
                    ContentIndex.CurrentPhase, percent, ContentIndex.Docs);
            }
            else
            {
                /* Progress = -1 就是"不知道百分比"（扫描阶段按目录项走，算不出比例）。
                 * 这时候画一个确定进度的条等于撒谎 —— 切成不确定动画。 */
                ContentRebuildBar.IsIndeterminate = true;
                ContentRebuildStatus.Text = ContentPhaseText.Progress(
                    ContentIndex.CurrentPhase, -1, ContentIndex.Docs);
            }
            return;
        }

        if (_contentRebuildPending)
        {
            /* RequestRebuild 还没把构建线程拉起来（见字段注释）。
             * 但若它已经写下 Problem（旧目录删不掉），那就是**真结论**，立刻收尾；
             * 否则最多再等 12 秒 —— 等不到就按"没起来"如实说。 */
            if (ContentIndex.Problem.Length == 0
                && Environment.TickCount64 - _contentRebuildRequestTick < ContentRebuildPendingWaitMs)
                return;
        }

        StopContentProgressWatch();
        ContentRebuildBar.Visibility = Visibility.Collapsed;
        ContentRebuildBar.IsIndeterminate = false;
        ContentRebuildStatus.Visibility = Visibility.Visible;

        string problem = ContentIndex.Problem;
        if (problem.Length > 0)
        {
            /* 原样显示：这句话里带着"哪个目录删不掉、下一步怎么办"。 */
            ContentRebuildStatus.Text = problem;
            _host?.Notify(problem);
        }
        else if (ContentIndex.Ready)
        {
            string text = Loc.F("正文索引已重建：{0} 条", ContentIndex.FormatCount(ContentIndex.Docs));
            ContentRebuildStatus.Text = text;
            _host?.Notify(text);
        }
        else
        {
            string text = Loc.F("重建已停止但未就绪：{0}",
                                ContentPhaseText.Short(ContentIndex.CurrentPhase));
            ContentRebuildStatus.Text = text;
            _host?.Notify(text);
        }
        RefreshContentCard();
    }

    private void OnContentClear(object sender, RoutedEventArgs e)
    {
        Task.Run(() =>
        {
            bool ok = ContentIndex.ClearAll();
            Dispatcher.BeginInvoke(new Action(() =>
            {
                RefreshContentCard();
                _host?.Notify(ok ? Loc.T("正文索引已清空") : Loc.T("清空正文索引失败，详情见日志"));
            }));
        });
    }


    /// <summary>
    /// 「重建索引」：清空索引目录重扫。索引在本进程里，所以这件事不需要启动任何外部程序，
    /// 也不需要用户去别处点一下再回来。
    ///
    /// v1.7.13 修：以前这里等的是 <c>QbarIndex.Ready</c> —— 那只是"索引里有文档"这个
    /// **缓存事实**，重建期间任何一次打开/统计都能把它重新置 1。于是"点了重建"几百毫秒后
    /// 就弹一句「文件索引已就绪：N 个文件」，而实际上重建才刚刚开始（或者根本没开始）。
    /// 现在按 **generation** 对账（<see cref="QbarIndex.IsRebuildDone"/>），
    /// 并且把"正在建、已扫多少"实时写进状态行，按钮自己也变成"正在重建…"。
    /// </summary>
    private void OnRebuildIndex(object sender, RoutedEventArgs e)
    {
        _host?.Notify(Loc.T("正在重建文件索引…（会重扫所有索引目录，几十秒到几分钟）"));
        SetStartButton(Loc.T("正在重建…"), false);
        RefreshIndexStatus();       // 顺手把 900ms 的表拨起来，状态行跟着进度走

        Task.Run(() =>
        {
            long requestedAt = Environment.TickCount64;
            int generation = QbarIndex.RequestRebuild();
            var watch = System.Diagnostics.Stopwatch.StartNew();
            long lastUiAt = 0;

            /* 判据是"这一代建完了"，不是 Ready（见上面注释）。
             * 上限 10 分钟：13 万目录实测 40 秒上下，机械盘/网络盘会到几分钟。 */
            while (watch.ElapsedMilliseconds < RebuildWaitMs
                   && QbarIndex.RebuildStillRunning(generation, Environment.TickCount64, requestedAt))
            {
                if (watch.ElapsedMilliseconds - lastUiAt >= 900)
                {
                    lastUiAt = watch.ElapsedMilliseconds;
                    Dispatcher.BeginInvoke(new Action(() =>
                    {
                        try { ApplyIndexStatus(); } catch (Exception ex) { InputPlus.Core.CoreLog.Swallow(ex, "重建索引：刷状态行"); }
                    }));
                }
                System.Threading.Thread.Sleep(250);
            }

            bool done = QbarIndex.IsRebuildDone(generation);
            Dispatcher.BeginInvoke(new Action(() =>
            {
                /* ★ 失败原因必须落到**状态行**上（v1.7.99）。
                 *
                 * 以前这里只 Notify 一句话：toast 两秒就消失，用户回头看到的还是
                 * "索引还没建立"，真正的原因（磁盘权限 / 被占 / 配额）只在日志里 —— 等于没说。
                 * 现在先把状态行画一遍（ApplyIndexStatus 内部会驱动 IndexRebuildBar /
                 * IndexRebuildStatus），再把 Problem 原样贴上去。 */
                RefreshIndexStatus();
                if (!done && QbarIndex.Problem.Length > 0 && IndexRebuildStatus != null)
                {
                    /* **追加**而不是覆盖：上面那行可能已经写了"已达上限，本轮被截断"，
                     * 覆盖掉就把它弄丢了。已经在里面的话不重复加。 */
                    IndexRebuildStatus.Visibility = Visibility.Visible;
                    string text = IndexRebuildStatus.Text ?? "";
                    if (!text.Contains(QbarIndex.Problem, StringComparison.Ordinal))
                    {
                        IndexRebuildStatus.Text = text.Length > 0
                            ? text + "\n" + QbarIndex.Problem
                            : QbarIndex.Problem;
                    }
                }
                _host?.Notify(done
                    ? Loc.F("文件索引已重建：{0} 个文件 / {1} 个目录", QbarIndex.FileCount.ToString("N0"), QbarIndex.DirCount.ToString("N0"))
                    : (QbarIndex.Problem.Length > 0
                        ? QbarIndex.Problem
                        : (QbarIndex.Building
                            ? Loc.T("索引还在建，这一页会自动更新；建完之前搜索只覆盖已经入库的部分。")
                            : Loc.T("索引没能建起来，详情见日志。"))));
            }));
        });
    }

    /// <summary>「重建索引」最多等多久（毫秒）。</summary>
    internal const int RebuildWaitMs = 10 * 60 * 1000;

    /* ── 文件搜：过滤器与优先级 ─────────────────────────────
       这两张列表和左边的条目列表用的是两套数据（Qbar.Filters / Qbar.Priority），
       但编辑手感刻意保持一致：控件改动直接写回设置，没有「保存」按钮。
       唯一的例外是优先级正则 —— 编译不过就不落盘。存进去一条编译不过的正则，
       求解器只会当它不存在，用户却以为规则生效了，那种静默最难查。 */

    private QbarFilter? _filterEditing;
    private bool _filterSuppress;
    private QbarPriorityRule? _ruleEditing;
    private bool _ruleSuppress;

    /// <summary>
    /// 切"整页"版式时的显隐：文件搜索与附加菜单都是整页 —— 右边那栏整块让位、左边占满两列。
    ///
    /// 为什么必须同时做这两件事：只把面板显示出来、不收右栏也不撑列宽，
    /// 整页就会挤在左半栏里，右边还杵着一个条目编辑框 —— 看起来像"一个弹窗浮在设置页中间"。
    /// </summary>
    private void ShowFilesTab(bool full)
    {
        bool files = _tab == "files";
        bool middle = _tab == "middle";
        FileSearchPanel.Visibility = files ? Visibility.Visible : Visibility.Collapsed;
        MiddleMenuPanel.Visibility = middle ? Visibility.Visible : Visibility.Collapsed;
        if (files) SyncTocToScroll();

        Visibility entryUi = full ? Visibility.Collapsed : Visibility.Visible;
        EntriesFilter.Visibility = entryUi;
        /* 收的是外面那层圆角底（EntryGridHost），不是表格本身：
           表格背景是透明的，只藏表格会留下一个空的圆角灰块。 */
        EntryGridHost.Visibility = entryUi;
        EntriesActions.Visibility = entryUi;
        RightScroll.Visibility = full ? Visibility.Collapsed : Visibility.Visible;
        Grid.SetColumnSpan(EntriesCard, full ? 2 : 1);
    }

    /* ── 文件搜索的页内目录 ─────────────────────────────────────────────
       顶上一排水平按钮，点哪个滚到哪张卡。为什么要做：这一页五张卡连起来
       要滚三屏多，用户从「优先级」滚到「命令」时没有任何位置感；而且
       「哪张卡管什么」在长滚动里最容易忘。目录固定不滚走，滚动时反过来
       点亮当前卡 —— 这就是「目录」和「锚点」的区别。 */

    private void BuildFileToc()
    {
        if (FileToc == null || FileToc.Children.Count > 0) return;
        AddTocChip(Loc.T("索引与后端"), CardBackend);
        AddTocChip(Loc.T("正文索引"), CardContent);
        AddTocChip(Loc.T("过滤器"), CardFilters);
        AddTocChip(Loc.T("优先级"), CardPriority);
        AddTocChip(Loc.T("文件对话框浮层"), FileDialogBarCard);
        AddTocChip(Loc.T("命令"), CardCommands);
        AddTocChip(Loc.T("语法与调试"), CardSyntax);
        AddTocChip(Loc.T("搜索前建议"), CardSuggestions);
    }

    private void AddTocChip(string text, FrameworkElement card)
    {
        var chip = new Button
        {
            Content = text,
            Style = ResStyle("Button.Ghost"),
            Padding = new Thickness(11, 4, 11, 4),
            Margin = new Thickness(0, 0, 4, 0),
            FontSize = 12.5,
            Focusable = false,
            Tag = card,
        };
        chip.Click += (_, _) => ScrollToCard(card);
        FileToc.Children.Add(chip);
        _toc.Add((card, chip));
    }

    /// <summary>滚到某张卡（卡片顶部对齐目录下方）。</summary>
    private void ScrollToCard(FrameworkElement card)
    {
        try
        {
            FileScroll.UpdateLayout();
            double y = card.TransformToAncestor(FileScrollContent).Transform(new Point(0, 0)).Y;
            FileScroll.ScrollToVerticalOffset(Math.Max(0, y - 4));
            SetActiveChip(card);
        }
        catch (InvalidOperationException)
        {
            // 卡片还没进可视树（标签页刚切过来），下一次 ScrollChanged 会补上。
        }
    }

    private void OnFileScrollChanged(object sender, ScrollChangedEventArgs e)
    {
        if (Math.Abs(e.VerticalChange) < 0.01 && e.ExtentHeightChange == 0) return;
        SyncTocToScroll();
    }

    /// <summary>按当前滚动位置点亮「最上面那张还露着的卡」。</summary>
    private void SyncTocToScroll()
    {
        if (_toc.Count == 0 || _tocSyncing) return;
        try
        {
            double top = FileScroll.VerticalOffset + 12;
            FrameworkElement? active = _toc[0].Card;
            foreach ((FrameworkElement card, _) in _toc)
            {
                double y = card.TransformToAncestor(FileScrollContent).Transform(new Point(0, 0)).Y;
                if (y <= top) active = card;
            }
            SetActiveChip(active);
        }
        catch (InvalidOperationException) { }
    }

    private void SetActiveChip(FrameworkElement? card)
    {
        _tocSyncing = true;
        foreach ((FrameworkElement c, Button chip) in _toc)
        {
            if (ReferenceEquals(c, card))
            {
                chip.SetResourceReference(Control.BackgroundProperty, "Brush.Selected");
                chip.SetResourceReference(Control.ForegroundProperty, "Brush.TextPrimary");
            }
            else
            {
                chip.ClearValue(Control.BackgroundProperty);
                chip.ClearValue(Control.ForegroundProperty);
            }
        }
        _tocSyncing = false;
    }

    /* 过滤器列表分两段：内置 6 条（永远在）+ 用户自定义。
       内置项可以覆盖、可以停用、可以改扩展名，但不给删 —— 删掉 doc: 这种
       肌肉记忆比不支持更难受，所以「删除」对内置项等于「恢复出厂」。 */

    private void RefreshFilterList(bool rebindEditor)
    {
        if (_host == null) return;
        QbarOptions q = _host.Settings.Qbar;
        var overridden = new HashSet<string>(q.Filters.Select(f => f.Id ?? ""), StringComparer.OrdinalIgnoreCase);
        string keep = _filterEditing?.Id ?? "";

        _filterSuppress = true;
        FilterRows.Children.Clear();

        List<QbarFilter> all = QbarFilterCatalog.Create(q.Filters).All.Select(f => f.Clone()).ToList();
        List<QbarFilter> builtins = all.Where(IsBuiltinFilter).ToList();
        List<QbarFilter> custom = all.Where(f => !IsBuiltinFilter(f)).ToList();

        AddGroupHeader(FilterRows, Loc.T("文件类型"));
        foreach (QbarFilter f in builtins)
        {
            FilterRows.Children.Add(BuildFilterRow(f, true, overridden.Contains(f.Id),
                string.Equals(f.Id, keep, StringComparison.OrdinalIgnoreCase)));
        }

        AddGroupHeader(FilterRows, Loc.T("自定义过滤器"));
        if (custom.Count == 0)
            FilterRows.Children.Add(BuildHintRow(Loc.T("还没有自定义过滤器：点右边「新增」，给它一个关键字和一张扩展名表。")));
        foreach (QbarFilter f in custom)
        {
            FilterRows.Children.Add(BuildFilterRow(f, false, false,
                string.Equals(f.Id, keep, StringComparison.OrdinalIgnoreCase)));
        }
        _filterSuppress = false;

        if (!rebindEditor) return;
        QbarFilter? pick = all.FirstOrDefault(f => string.Equals(f.Id, keep, StringComparison.OrdinalIgnoreCase))
                           ?? all.FirstOrDefault();
        if (pick != null) BindFilter(pick, IsBuiltinFilter(pick));
        else ClearFilterEditor();
    }

    private static bool IsBuiltinFilter(QbarFilter f) =>
        (f.Id ?? "").StartsWith("builtin.", StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// 一行一个过滤器：名称 / 关键字 chip / 扩展名 / 搜索范围 / 开关。
    /// 开关直接落盘（和左边条目列表一样没有「保存」按钮），选中行才回填下面的编辑区。
    /// </summary>
    private Border BuildFilterRow(QbarFilter f, bool builtin, bool overridden, bool selected)
    {
        var grid = new Grid { Margin = new Thickness(12, 0, 8, 0) };
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(170) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(86) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(112) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        var name = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        name.Children.Add(new TextBlock
        {
            Text = FilterGlyph(f.Keyword),
            FontFamily = new FontFamily("Segoe Fluent Icons, Segoe MDL2 Assets"),
            FontSize = 13,
            Margin = new Thickness(0, 0, 8, 0),
            VerticalAlignment = VerticalAlignment.Center,
            Foreground = Res("Brush.TextSecondary"),
        });
        TextBlock title = new()
        {
            Text = string.IsNullOrWhiteSpace(f.Name) ? f.Keyword : f.Name,
            VerticalAlignment = VerticalAlignment.Center,
            TextTrimming = TextTrimming.CharacterEllipsis,
            MaxWidth = 128,
            Opacity = f.Enabled ? 1 : 0.45,
            // 代码自建的 TextBlock 不会继承窗口的 Foreground 以外的任何一套配色，
            // 而默认前景色是黑的 —— 深色主题下"视频/图片"这些名字就成了黑底黑字。
            Foreground = Res("Brush.TextPrimary"),
        };
        name.Children.Add(title);
        if (builtin && overridden) name.ToolTip = Loc.T("这条内置过滤器被改过：「恢复内置」可以还原。");
        Grid.SetColumn(name, 0);
        grid.Children.Add(name);

        var chip = new Border
        {
            Background = Res("Brush.AccentSoft"),
            BorderBrush = Res("Brush.AccentSoftBorder"),
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(InputPlus.UI.ThemeMetrics.RadiusTiny),
            Padding = new Thickness(6, 1, 6, 1),
            HorizontalAlignment = HorizontalAlignment.Left,
            VerticalAlignment = VerticalAlignment.Center,
            Opacity = f.Enabled ? 1 : 0.5,
        };
        /* 只显示关键字本身。以前拼了个尾冒号（"wj:"），用户改完关键字看到的就是
         * "wj:" —— 冒号是输入时用的分隔符，不是关键字的一部分，摆在这里纯属误导。 */
        chip.Child = new TextBlock { Text = f.Keyword, FontSize = 11.5, Foreground = Res("Brush.Accent") };
        Grid.SetColumn(chip, 1);
        grid.Children.Add(chip);

        /* 目录过滤器和 file: 都没扩展名：直接写人话，别让「（未设置）」看着像配错了。 */
        string kinds = !string.IsNullOrWhiteSpace(f.Extensions)
            ? f.Extensions.Replace(';', ' ').Trim()
            : f.SearchForFolders
                ? (f.SearchForFiles ? Loc.T("文件与目录") : Loc.T("目录"))
                : Loc.T("所有文件");
        var typeText = new TextBlock
        {
            Text = kinds,
            Margin = new Thickness(0, 0, 10, 0),
            VerticalAlignment = VerticalAlignment.Center,
            TextTrimming = TextTrimming.CharacterEllipsis,
            Style = ResStyle("Text.Tertiary"),
        };
        Grid.SetColumn(typeText, 2);
        grid.Children.Add(typeText);

        string scope = string.IsNullOrWhiteSpace(f.SearchInFolders) ? Loc.T("全部位置") : f.SearchInFolders;
        var scopeText = new TextBlock
        {
            Text = scope,
            VerticalAlignment = VerticalAlignment.Center,
            TextTrimming = TextTrimming.CharacterEllipsis,
            ToolTip = scope,
            Style = ResStyle("Text.Tertiary"),
        };
        Grid.SetColumn(scopeText, 3);
        grid.Children.Add(scopeText);

        var toggle = new CheckBox
        {
            Style = TryFindResource("ToggleSwitch") as Style,
            IsChecked = f.Enabled,
            VerticalAlignment = VerticalAlignment.Center,
            HorizontalAlignment = HorizontalAlignment.Right,
            ToolTip = Loc.T("启用 / 停用这条过滤器"),
        };
        toggle.Click += (_, e) =>
        {
            e.Handled = true;
            f.Enabled = toggle.IsChecked == true;
            UpsertFilter(f);
            RefreshFilterList(rebindEditor: false);
            _host?.Notify(f.Enabled ? Loc.F("已启用 {0}", f.Keyword) : Loc.F("已停用 {0}", f.Keyword));
        };
        Grid.SetColumn(toggle, 4);
        grid.Children.Add(toggle);

        var row = new Border
        {
            Height = 44,
            CornerRadius = new CornerRadius(InputPlus.UI.ThemeMetrics.RadiusSmall),
            Child = grid,
            Background = Brushes.Transparent,
            Cursor = System.Windows.Input.Cursors.Hand,
        };
        if (selected) row.SetResourceReference(Border.BackgroundProperty, "Brush.Selected");
        row.MouseEnter += (_, _) => { if (!selected) row.SetResourceReference(Border.BackgroundProperty, "Brush.Hover"); };
        row.MouseLeave += (_, _) => { if (!selected) row.Background = Brushes.Transparent; };
        row.MouseLeftButtonUp += (_, e) =>
        {
            e.Handled = true;
            if (InsideToggle(e.OriginalSource)) return;
            OnFilterRowClick(f, builtin);
        };
        return row;
    }

    private void OnFilterRowClick(QbarFilter f, bool builtin)
    {
        if (_host == null) return;
        QbarFilter live = _host.Settings.Qbar.Filters
            .FirstOrDefault(x => string.Equals(x.Id, f.Id, StringComparison.OrdinalIgnoreCase))?.Clone() ?? f;
        BindFilter(live, builtin);
        RefreshFilterList(rebindEditor: false);
    }

    private static string FilterGlyph(string? keyword) => (keyword ?? "").ToLowerInvariant() switch
    {
        "doc" => "\uE8A5",
        "pic" => "\uEB9F",
        "video" => "\uE714",
        "audio" => "\uE8D6",
        "folder" => "\uE8B7",
        "file" => "\uE7C3",
        _ => "\uE71C",
    };

    private void AddGroupHeader(Panel host, string text)
    {
        host.Children.Add(new TextBlock
        {
            Text = text,
            FontSize = 12,
            FontWeight = FontWeights.SemiBold,
            Margin = new Thickness(13, 12, 12, 5),
            Foreground = Res("Brush.TextSecondary"),
        });
    }

    private TextBlock BuildHintRow(string text) => new()
    {
        Text = text,
        Margin = new Thickness(13, 4, 12, 12),
        TextWrapping = TextWrapping.Wrap,
        Style = ResStyle("Text.Tertiary"),
    };

    /// <summary>开关内部也会冒泡到行的 MouseLeftButtonUp，靠它把「点开关」和「选中行」分开。</summary>
    private static bool InsideToggle(object? source)
    {
        var d = source as DependencyObject;
        while (d != null)
        {
            if (d is CheckBox) return true;
            d = VisualTreeHelper.GetParent(d);
        }
        return false;
    }

    private Brush Res(string key) => TryFindResource(key) as Brush ?? Brushes.Transparent;

    private Style? ResStyle(string key) => TryFindResource(key) as Style;

    private void BindFilter(QbarFilter filter, bool builtin)
    {
        _filterEditing = filter;
        _filterSuppress = true;
        FilterNameBox.Text = filter.Name;
        FilterKeywordBox.Text = filter.Keyword;
        FilterExtBox.Text = filter.Extensions;
        FilterExtraBox.Text = filter.ExtraQuery;
        FilterFolderBox.Text = filter.SearchInFolders;
        FilterDateBox.Text = filter.DateModifiedRange;
        FilterEnabledBox.IsChecked = filter.Enabled;
        FilterFilesBox.IsChecked = filter.SearchForFiles;
        FilterFoldersBox.IsChecked = filter.SearchForFolders;
        _filterSuppress = false;
        FilterHint.Text = builtin
            ? Loc.T("内置过滤器：扩展名表和关键字都能改，点「恢复内置」还原。")
            : Loc.T("自定义过滤器：关键字就是输入框里要打的那几个字母，建议只用字母数字。");
    }

    private void ClearFilterEditor()
    {
        _filterEditing = null;
        _filterSuppress = true;
        FilterNameBox.Text = "";
        FilterKeywordBox.Text = "";
        FilterExtBox.Text = "";
        FilterExtraBox.Text = "";
        FilterFolderBox.Text = "";
        FilterDateBox.Text = "";
        FilterEnabledBox.IsChecked = false;
        FilterFilesBox.IsChecked = true;
        FilterFoldersBox.IsChecked = false;
        _filterSuppress = false;
        FilterHint.Text = Loc.T("点「新增」建一个自己的过滤器。");
    }

    /// <summary>关键字归一：去掉冒号、空白和全角字符，剩下的必须能当「关键字:」用。</summary>
    private static string NormalizeKeyword(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return "";
        var sb = new System.Text.StringBuilder(8);
        foreach (char c in text.Trim())
        {
            char ch = c;
            if (ch == '\uFF1A') ch = ':';          // 全角冒号
            if (ch == ':' || char.IsWhiteSpace(ch)) continue;
            sb.Append(ch);
        }
        return sb.ToString();
    }

    private void OnFilterFieldChanged(object sender, TextChangedEventArgs e)
    {
        if (_host == null || _filterSuppress || _filterEditing == null) return;

        string keyword = NormalizeKeyword(FilterKeywordBox.Text);
        if (keyword.Length == 0)
        {
            FilterHint.Text = Loc.T("关键字不能为空：它决定输入「关键字:」时能不能命中这条过滤器。");
            return;
        }
        if (!Regex.IsMatch(keyword, "^[0-9A-Za-z_\u4e00-\u9fff-]+$"))
        {
            FilterHint.Text = Loc.T("关键字只能用字母、数字、下划线、短横线或汉字，不能带空格和冒号。");
            return;
        }

        QbarFilter f = _filterEditing;

        /* 关键字是索引键，两条过滤器撞同一个词时后写的会顶掉前一条 —— 界面上看是
         * "改了也没变"。撞了就当场说清楚，别等用户发现 doc 变成了别的类型。 */
        QbarFilter? clash = QbarFilterCatalog.Create(_host.Settings.Qbar.Filters).All.FirstOrDefault(x =>
            !string.Equals(x.Id, f.Id, StringComparison.OrdinalIgnoreCase)
            && string.Equals(x.Keyword, keyword, StringComparison.OrdinalIgnoreCase));
        if (clash != null)
        {
            FilterHint.Text = Loc.F("关键字「{0}」已经被「{1}」占了，换一个。", keyword,
                string.IsNullOrEmpty(clash.Name) ? clash.Keyword : clash.Name);
            return;
        }

        f.Keyword = keyword;
        f.Name = FilterNameBox.Text.Trim();
        f.Extensions = NormalizeExtensions(FilterExtBox.Text);
        f.ExtraQuery = FilterExtraBox.Text.Trim();
        f.SearchInFolders = FilterFolderBox.Text.Trim();
        f.DateModifiedRange = FilterDateBox.Text.Trim();
        UpsertFilter(f);

        /* 列表只换个样子，不回填编辑器：一回填光标就跳到行首，边打边跳没法用。 */
        RefreshFilterList(rebindEditor: false);
        FilterHint.Text = Loc.F("已保存：输入「{0}」再加冒号就带上这条过滤器。", keyword);
    }

    private void OnFilterFlagChanged(object sender, RoutedEventArgs e)
    {
        if (_host == null || _filterSuppress || _filterEditing == null) return;
        QbarFilter f = _filterEditing;
        f.Enabled = FilterEnabledBox.IsChecked == true;
        f.SearchForFiles = FilterFilesBox.IsChecked == true;
        f.SearchForFolders = FilterFoldersBox.IsChecked == true;
        UpsertFilter(f);
        RefreshFilterList(rebindEditor: false);
    }

    /// <summary>扩展名表归一：去掉点、转小写、分号串（和存储格式一致，改完立刻能看）。</summary>
    private static string NormalizeExtensions(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return "";
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var list = new List<string>();
        foreach (string part in text.Split(new[] { ';', ',', ' ', '\t', '\r', '\n', '；', '，' },
                                           StringSplitOptions.RemoveEmptyEntries))
        {
            string ext = part.Trim().TrimStart('*', '.').ToLowerInvariant();
            if (ext.Length == 0 || !seen.Add(ext)) continue;
            list.Add(ext);
        }
        return string.Join(';', list);
    }

    private void UpsertFilter(QbarFilter filter)
    {
        if (_host == null) return;
        List<QbarFilter> list = _host.Settings.Qbar.Filters;
        if (string.IsNullOrEmpty(filter.Id))
            filter.Id = "user." + Guid.NewGuid().ToString("N")[..8];

        QbarFilter copy = filter.Clone();
        int at = list.FindIndex(x => string.Equals(x.Id, copy.Id, StringComparison.OrdinalIgnoreCase));
        if (at >= 0) list[at] = copy; else list.Add(copy);
        _host.SaveSettings();
    }

    private void OnFilterAdd(object sender, RoutedEventArgs e)
    {
        if (_host == null) return;
        QbarOptions q = _host.Settings.Qbar;
        var used = new HashSet<string>(QbarFilterCatalog.Create(q.Filters).All.Select(f => f.Keyword),
                                       StringComparer.OrdinalIgnoreCase);
        int n = 1;
        while (used.Contains("f" + n)) n++;

        var filter = new QbarFilter
        {
            Id = "user." + Guid.NewGuid().ToString("N")[..8],
            Name = Loc.T("新过滤器"),
            Keyword = "f" + n,
            Enabled = true,
            SearchForFiles = true,
        };
        q.Filters.Add(filter);
        _host.SaveSettings();
        _filterEditing = filter.Clone();
        RefreshFilterList(rebindEditor: true);
        FilterNameBox.Focus();
        FilterNameBox.SelectAll();
    }

    private void OnFilterDelete(object sender, RoutedEventArgs e)
    {
        if (_host == null || _filterEditing == null) return;
        QbarOptions q = _host.Settings.Qbar;
        QbarFilter f = _filterEditing;
        bool builtin = f.Id.StartsWith("builtin.", StringComparison.OrdinalIgnoreCase);
        int removed = q.Filters.RemoveAll(x => string.Equals(x.Id, f.Id, StringComparison.OrdinalIgnoreCase));

        if (builtin)
        {
            _host.SaveSettings();
            _filterEditing = null;
            RefreshFilterList(rebindEditor: true);
            _host.Notify(removed > 0 ? Loc.T("已恢复这条内置过滤器的出厂值") : Loc.T("内置过滤器不能删除：可以停用，或者「恢复内置」"));
            return;
        }

        _host.SaveSettings();
        _filterEditing = null;
        RefreshFilterList(rebindEditor: true);
        _host.Notify(Loc.T("过滤器已删除"));
    }

    private void OnFilterResetBuiltin(object sender, RoutedEventArgs e)
    {
        if (_host == null) return;
        int removed = _host.Settings.Qbar.Filters
            .RemoveAll(x => (x.Id ?? "").StartsWith("builtin.", StringComparison.OrdinalIgnoreCase));
        _host.SaveSettings();
        _filterEditing = null;
        RefreshFilterList(rebindEditor: true);
        _host.Notify(removed > 0 ? Loc.F("已恢复 {0} 个内置过滤器", removed) : Loc.T("内置过滤器本来就是出厂值"));
    }

    /* 优先级规则：内置规则包照抄 Listary 的默认表（高/正常/低/排除），可以逐条停用，
       但出厂表本身不改 —— 改了它等于改默认搜索行为，跟「回归保护」冲突。
       停用只记 key，不动 QbarSearchOptions 里的语义。 */

    private void RefreshRuleList(bool rebindEditor)
    {
        if (_host == null) return;
        QbarOptions q = _host.Settings.Qbar;
        List<QbarPriorityRule> rules = q.Priority;
        string keep = _ruleEditing?.Id ?? "";

        _ruleSuppress = true;
        RuleRows.Children.Clear();

        AddGroupHeader(RuleRows, Loc.T("高优先"));
        if (!AddUserRules(rules, "high", keep))
            RuleRows.Children.Add(BuildHintRow(Loc.T("还没有高优先规则：加一条，让重要目录里的文件排到最前。")));

        AddGroupHeader(RuleRows, Loc.T("正常"));
        AddBuiltinRules(QbarPriorityLevel.Normal);
        AddUserRules(rules, "normal", keep);

        AddGroupHeader(RuleRows, Loc.T("低优先"));
        RuleRows.Children.Add(BuildHideLowRow(q));
        AddBuiltinRules(QbarPriorityLevel.Low);
        AddUserRules(rules, "low", keep);

        AddGroupHeader(RuleRows, Loc.T("从搜索结果中排除"));
        bool any = AddUserRules(rules, "ignored", keep);
        any |= AddUserRules(rules, "dontindex", keep);
        if (!any)
            RuleRows.Children.Add(BuildHintRow(Loc.T("没有排除任何文件夹：点上方「排除文件夹」挑一个目录，它就不会再出现在结果里。")));
        _ruleSuppress = false;

        int builtinCount = QbarPriorityResolver.Create(true, q.Search.BuiltinRulesEnabled, null,
                                                       q.Search.DisabledBuiltins).Count;
        RuleHint.Text = q.Search.RulesEnabled
            ? Loc.F("内置规则包 {0} 条（系统目录、临时文件靠后放），你自己 {1} 条。改完立刻生效，不用重建索引。",
                    builtinCount, rules.Count)
            : Loc.T("优先级规则现在整体关闭（「语法与调试」里的重排开关没勾），这些规则都不会生效。");

        if (!rebindEditor) return;
        QbarPriorityRule? pick = rules.FirstOrDefault(r => string.Equals(r.Id, keep, StringComparison.OrdinalIgnoreCase))
                                 ?? rules.FirstOrDefault();
        if (pick != null) BindRule(pick);
        else ClearRuleEditor();
    }

    private bool AddUserRules(List<QbarPriorityRule> rules, string level, string keep)
    {
        bool any = false;
        foreach (QbarPriorityRule r in rules.Where(r =>
                     string.Equals(string.IsNullOrWhiteSpace(r.Level) ? "low" : r.Level.ToLowerInvariant(),
                                   level, StringComparison.OrdinalIgnoreCase)))
        {
            any = true;
            string text = !string.IsNullOrWhiteSpace(r.FolderPath) ? r.FolderPath : r.NameRegex;
            string sub = !string.IsNullOrWhiteSpace(r.FolderPath) && !string.IsNullOrWhiteSpace(r.NameRegex)
                ? Loc.F("文件名正则 {0}", r.NameRegex)
                : (string.IsNullOrWhiteSpace(r.FolderPath) ? Loc.T("任意目录") : "");
            RuleRows.Children.Add(BuildRuleRow(
                string.IsNullOrWhiteSpace(r.FolderPath) ? "\uE71C" : "\uE8B7", text, sub, r.Enabled,
                on =>
                {
                    r.Enabled = on;
                    SaveRuleFlag(r);
                },
                () => OnRuleRowClick(r),
                string.Equals(r.Id, keep, StringComparison.OrdinalIgnoreCase)));
        }
        return any;
    }

    /// <summary>内置规则包逐条开关：只记「哪些被关掉」，出厂表本身不改（改了等于改默认行为）。</summary>
    private void AddBuiltinRules(QbarPriorityLevel level)
    {
        if (_host == null) return;
        QbarOptions q = _host.Settings.Qbar;
        List<string> disabled = q.Search.DisabledBuiltins ??= new List<string>();
        bool master = q.Search.BuiltinRulesEnabled;
        foreach (var b in QbarPriorityResolver.BuiltinRows().Where(b => b.Level == level))
        {
            string text = QbarPriorityResolver.ExpandEnvironment(b.Text);
            if (text.Length == 0) text = b.Text;
            bool on = master && !disabled.Contains(b.Key, StringComparer.OrdinalIgnoreCase);
            RuleRows.Children.Add(BuildRuleRow(
                b.IsRegex ? "\uE71C" : "\uE8B7", text, b.IsRegex ? Loc.T("文件名正则") : "", on,
                v =>
                {
                    disabled.RemoveAll(k => string.Equals(k, b.Key, StringComparison.OrdinalIgnoreCase));
                    if (!v) disabled.Add(b.Key);
                    q.Search.DisabledBuiltins = disabled;
                    _host.SaveSettings();
                    RefreshRuleList(rebindEditor: false);
                    _host.Notify(v ? Loc.T("这条内置规则已启用") : Loc.T("这条内置规则已停用"));
                },
                null, false));
        }
    }

    private Border BuildHideLowRow(QbarOptions q) => BuildRuleRow(
        "\uE71C", Loc.T("默认不展示系统及隐藏文件的搜索结果"), "", q.Search.HideLowResults,
        v =>
        {
            q.Search.HideLowResults = v;
            _host?.SaveSettings();
            RefreshRuleList(rebindEditor: false);
            _host?.Notify(v ? Loc.T("低优先结果已隐藏（底部会提示隐藏条数）") : Loc.T("低优先结果恢复显示，只靠后排序"));
        },
        null, false);

    private Border BuildRuleRow(string glyph, string title, string subtitle, bool on,
                                Action<bool> onToggle, Action? onSelect, bool selected)
    {
        var grid = new Grid { Margin = new Thickness(12, 0, 8, 0) };
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(26) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        var icon = new TextBlock
        {
            Text = glyph,
            FontFamily = new FontFamily("Segoe Fluent Icons, Segoe MDL2 Assets"),
            FontSize = 13,
            VerticalAlignment = VerticalAlignment.Center,
            Foreground = Res("Brush.TextSecondary"),
        };
        Grid.SetColumn(icon, 0);
        grid.Children.Add(icon);

        var text = new StackPanel { VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 10, 0) };
        text.Children.Add(new TextBlock
        {
            Text = title,
            TextTrimming = TextTrimming.CharacterEllipsis,
            Opacity = on ? 1 : 0.5,
            ToolTip = title,
        });
        if (!string.IsNullOrEmpty(subtitle))
            text.Children.Add(new TextBlock
            {
                Text = subtitle,
                FontSize = 11,
                TextTrimming = TextTrimming.CharacterEllipsis,
                Style = ResStyle("Text.Tertiary"),
            });
        Grid.SetColumn(text, 1);
        grid.Children.Add(text);

        var toggle = new CheckBox
        {
            Style = TryFindResource("ToggleSwitch") as Style,
            IsChecked = on,
            VerticalAlignment = VerticalAlignment.Center,
            HorizontalAlignment = HorizontalAlignment.Right,
        };
        toggle.Click += (_, e) =>
        {
            e.Handled = true;
            onToggle(toggle.IsChecked == true);
        };
        Grid.SetColumn(toggle, 2);
        grid.Children.Add(toggle);

        var row = new Border
        {
            Height = string.IsNullOrEmpty(subtitle) ? 42 : 50,
            CornerRadius = new CornerRadius(InputPlus.UI.ThemeMetrics.RadiusSmall),
            Child = grid,
            Background = Brushes.Transparent,
            Cursor = onSelect != null ? System.Windows.Input.Cursors.Hand : System.Windows.Input.Cursors.Arrow,
        };
        if (selected) row.SetResourceReference(Border.BackgroundProperty, "Brush.Selected");
        row.MouseEnter += (_, _) => { if (!selected) row.SetResourceReference(Border.BackgroundProperty, "Brush.Hover"); };
        row.MouseLeave += (_, _) => { if (!selected) row.Background = Brushes.Transparent; };
        row.MouseLeftButtonUp += (_, e) =>
        {
            if (InsideToggle(e.OriginalSource)) return;
            if (onSelect == null) return;
            e.Handled = true;
            onSelect();
        };
        return row;
    }

    private void OnRuleRowClick(QbarPriorityRule rule)
    {
        if (_host == null) return;
        QbarPriorityRule live = _host.Settings.Qbar.Priority
            .FirstOrDefault(x => string.Equals(x.Id, rule.Id, StringComparison.OrdinalIgnoreCase))?.Clone() ?? rule;
        BindRule(live);
        RefreshRuleList(rebindEditor: false);
    }

    private void SaveRuleFlag(QbarPriorityRule rule)
    {
        if (_host == null) return;
        List<QbarPriorityRule> list = _host.Settings.Qbar.Priority;
        int at = list.FindIndex(x => string.Equals(x.Id, rule.Id, StringComparison.OrdinalIgnoreCase));
        if (at >= 0) list[at] = rule.Clone();
        _host.SaveSettings();
        RefreshRuleList(rebindEditor: false);
    }

    /// <summary>「排除文件夹」是 dontindex 档的快捷入口：建好规则直接把光标放到目录框。</summary>
    private void OnRuleExcludeFolder(object sender, RoutedEventArgs e)
    {
        if (_host == null) return;
        var rule = new QbarPriorityRule
        {
            Id = "rule." + Guid.NewGuid().ToString("N")[..8],
            Level = "dontindex",
            Enabled = true,
        };
        _host.Settings.Qbar.Priority.Add(rule);
        _host.SaveSettings();
        _ruleEditing = rule.Clone();
        RefreshRuleList(rebindEditor: true);
        RuleHint.Text = Loc.T("正在新建一条「完全排除」规则：点右下的「选…」挑目录，它会从结果里彻底消失。");
        RuleFolderBox.Focus();
    }

    private void BindRule(QbarPriorityRule rule)
    {
        _ruleEditing = rule;
        _ruleSuppress = true;
        RuleFolderBox.Text = rule.FolderPath;
        RuleRegexBox.Text = rule.NameRegex;
        RuleNoteBox.Text = rule.Note;
        RuleEnabledBox.IsChecked = rule.Enabled;
        int at = Array.IndexOf(LevelOrder, string.IsNullOrWhiteSpace(rule.Level) ? "low" : rule.Level.ToLowerInvariant());
        RuleLevelBox.SelectedIndex = at >= 0 ? at : 2;
        _ruleSuppress = false;
    }

    private void ClearRuleEditor()
    {
        _ruleEditing = null;
        _ruleSuppress = true;
        RuleFolderBox.Text = "";
        RuleRegexBox.Text = "";
        RuleNoteBox.Text = "";
        RuleEnabledBox.IsChecked = false;
        RuleLevelBox.SelectedIndex = 2;
        _ruleSuppress = false;
    }

    private static readonly string[] LevelOrder = { "high", "normal", "low", "ignored", "dontindex" };

    private static string LevelKey(ComboBox box)
    {
        int at = box.SelectedIndex;
        return at >= 0 && at < LevelOrder.Length ? LevelOrder[at] : "low";
    }

    private void OnRuleFieldChanged(object sender, TextChangedEventArgs e) => PersistRule();

    private void OnRuleLevelChanged(object sender, SelectionChangedEventArgs e) => PersistRule();

    private void OnRuleFlagChanged(object sender, RoutedEventArgs e) => PersistRule();

    /// <summary>
    /// 正则先编译一次再落盘：编译不过就停在编辑器里并写明原因，
    /// 绝不能出现「看着存上了、其实求解器一直跳过它」。
    /// </summary>
    private void PersistRule()
    {
        if (_host == null || _ruleSuppress || _ruleEditing == null) return;

        string folder = RuleFolderBox.Text.Trim();
        string pattern = RuleRegexBox.Text.Trim();
        if (pattern.Length > 0)
        {
            try { _ = new Regex(pattern); }
            catch (ArgumentException ex)
            {
                RuleHint.Text = Loc.F("正则无效，没有保存：{0}", ex.Message);
                return;
            }
        }
        if (folder.Length == 0 && pattern.Length == 0)
        {
            RuleHint.Text = Loc.T("目录和正则至少要填一个：两个都空等于「所有文件」，会把整个结果集压下去。");
            return;
        }

        QbarPriorityRule rule = _ruleEditing;
        rule.FolderPath = folder;
        rule.NameRegex = pattern;
        rule.Note = RuleNoteBox.Text.Trim();
        rule.Level = LevelKey(RuleLevelBox);
        rule.Enabled = RuleEnabledBox.IsChecked == true;

        List<QbarPriorityRule> list = _host.Settings.Qbar.Priority;
        if (string.IsNullOrEmpty(rule.Id)) rule.Id = "rule." + Guid.NewGuid().ToString("N")[..8];
        QbarPriorityRule copy = rule.Clone();
        int at = list.FindIndex(x => string.Equals(x.Id, copy.Id, StringComparison.OrdinalIgnoreCase));
        if (at >= 0) list[at] = copy; else list.Add(copy);
        _host.SaveSettings();

        RefreshRuleList(rebindEditor: false);
        RuleHint.Text = Loc.T("已保存，下一次输入就按新规则排序（不需要重建索引）。");
    }

    private void OnRuleAdd(object sender, RoutedEventArgs e)
    {
        if (_host == null) return;
        var rule = new QbarPriorityRule
        {
            Id = "rule." + Guid.NewGuid().ToString("N")[..8],
            Level = "low",
            Enabled = true,
        };
        _host.Settings.Qbar.Priority.Add(rule);
        _host.SaveSettings();
        _ruleEditing = rule.Clone();
        RefreshRuleList(rebindEditor: true);
        RuleFolderBox.Focus();
    }

    private void OnRuleDelete(object sender, RoutedEventArgs e)
    {
        if (_host == null || _ruleEditing == null) return;
        int removed = _host.Settings.Qbar.Priority
            .RemoveAll(x => string.Equals(x.Id, _ruleEditing.Id, StringComparison.OrdinalIgnoreCase));
        _host.SaveSettings();
        _ruleEditing = null;
        RefreshRuleList(rebindEditor: true);
        _host.Notify(removed > 0 ? Loc.T("规则已删除") : Loc.T("这条规则还没有保存过"));
    }

    private void OnRulePickFolder(object sender, RoutedEventArgs e)
    {
        if (_host == null) return;
        // 用 WinForms 的 FolderBrowserDialog：Win7 线（net7.0-windows）没有 .NET 8 的 OpenFolderDialog。
        using var dlg = new System.Windows.Forms.FolderBrowserDialog
        {
            Description = Loc.T("选择要应用这条规则的文件夹"),
            ShowNewFolderButton = false,
            UseDescriptionForTitle = true,
        };
        if (System.IO.Directory.Exists(RuleFolderBox.Text.Trim()))
            dlg.SelectedPath = RuleFolderBox.Text.Trim();
        if (dlg.ShowDialog() != System.Windows.Forms.DialogResult.OK) return;
        if (string.IsNullOrWhiteSpace(dlg.SelectedPath)) return;
        RuleFolderBox.Text = dlg.SelectedPath;   // TextChanged 负责落盘
    }

    /* ── 命令 ─────────────────────────────────────────────────────────────
       命令表和过滤器表不一样：关键字只能有一条生效（用户同名覆盖内置）。
       所以列表里只列「最终生效的那条」，内置命令只读，想改就新增一条同关键字的
       命令把它盖掉 —— 这比给内置项开个编辑器副本要少一大截状态。 */

    private QbarCommand? _commandEditing;
    private bool _commandSuppress;

    private void RefreshCommandList(bool rebindEditor)
    {
        if (_host == null || CommandRows == null) return;

        List<QbarCommand> table = QbarCommandStore.Effective(_host.Settings.Qbar.Commands);
        var builtinIds = new HashSet<string>(QbarCommandStore.Builtins().Select(c => c.Id),
                                             StringComparer.OrdinalIgnoreCase);

        CommandRows.Children.Clear();
        AddGroupHeader(CommandRows, Loc.T("内置命令"));
        foreach (QbarCommand c in table.Where(c => builtinIds.Contains(c.Id)))
        {
            bool selected = _commandEditing != null &&
                            string.Equals(_commandEditing.Id, c.Id, StringComparison.OrdinalIgnoreCase);
            CommandRows.Children.Add(BuildCommandRow(c, selected, true));
        }

        AddGroupHeader(CommandRows, Loc.T("自己的命令"));
        int userCount = 0;
        foreach (QbarCommand c in table.Where(c => !builtinIds.Contains(c.Id)))
        {
            userCount++;
            bool selected = _commandEditing != null &&
                            string.Equals(_commandEditing.Id, c.Id, StringComparison.OrdinalIgnoreCase);
            CommandRows.Children.Add(BuildCommandRow(c, selected, false));
        }
        if (userCount == 0)
            CommandRows.Children.Add(BuildHintRow(Loc.T("还没有自己的命令：点「+ 新增命令」，例如把 ol 指向自己的词典程序。")));

        if (rebindEditor && _commandEditing != null) BindCommand(_commandEditing);
    }

    private Border BuildCommandRow(QbarCommand command, bool selected, bool builtin)
    {
        var grid = new Grid { Margin = new Thickness(12, 0, 10, 0) };
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(26) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        var icon = new TextBlock
        {
            /* ol 可能落到网页词典，所以用地球图标；E8D2 的字形在 13px 下糊成一团，
               看着像图标没加载。 */
            Text = builtin && command.Id == QbarCommandStore.BuiltinDictId ? "\uE774" : "\uE756",
            FontFamily = new FontFamily("Segoe Fluent Icons, Segoe MDL2 Assets"),
            FontSize = 13,
            VerticalAlignment = VerticalAlignment.Center,
            Foreground = Res("Brush.TextSecondary"),
        };
        Grid.SetColumn(icon, 0);
        grid.Children.Add(icon);

        string keyword = (command.Keyword ?? "").Trim();
        string program = (command.Path ?? "").Trim();
        string subtitle = program.Length > 0 ? program : Loc.T("Qbar 内置动作");
        if (!string.IsNullOrEmpty(command.Parameter)) subtitle += " " + command.Parameter;

        var text = new StackPanel { VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 10, 0) };
        var head = new StackPanel { Orientation = Orientation.Horizontal };
        head.Children.Add(new TextBlock
        {
            Text = keyword,
            FontFamily = new FontFamily("Consolas, Microsoft YaHei UI"),
            Foreground = Res("Brush.Accent"),
            Margin = new Thickness(0, 0, 8, 0),
            VerticalAlignment = VerticalAlignment.Center,
        });
        head.Children.Add(new TextBlock
        {
            Text = string.IsNullOrWhiteSpace(command.Title) ? Loc.T("（没有标题）") : command.Title,
            TextTrimming = TextTrimming.CharacterEllipsis,
            VerticalAlignment = VerticalAlignment.Center,
            ToolTip = command.Title,
        });
        text.Children.Add(head);
        text.Children.Add(new TextBlock
        {
            Text = subtitle,
            FontSize = 11,
            TextTrimming = TextTrimming.CharacterEllipsis,
            Style = ResStyle("Text.Tertiary"),
        });
        Grid.SetColumn(text, 1);
        grid.Children.Add(text);

        var badge = new TextBlock
        {
            Text = builtin ? Loc.T("内置") : Loc.T("自定义"),
            FontSize = 11,
            VerticalAlignment = VerticalAlignment.Center,
            Style = ResStyle("Text.Tertiary"),
        };
        Grid.SetColumn(badge, 2);
        grid.Children.Add(badge);

        /* 「中键」勾选框：勾上的命令会出现在中键菜单的「命令」二级菜单里。
         * 放在行尾（徽标右边），和固定项那一列的语义、位置保持一致。 */
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        var middle = new CheckBox
        {
            Content = Loc.T("附加菜单"),
            IsChecked = command.ShowInMiddleMenu,
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(10, 0, 4, 0),
            FontSize = 12,
            ToolTip = Loc.T("勾上后这条命令会出现在附加菜单的「命令」二级菜单里。"),
        };
        middle.Click += (_, e) =>
        {
            e.Handled = true;   // 别再触发整行的"打开这条命令"
            OnCommandMiddleMenuToggle(command, middle.IsChecked == true);
        };
        Grid.SetColumn(middle, 3);
        grid.Children.Add(middle);

        var row = new Border
        {
            Height = 50,
            CornerRadius = new CornerRadius(InputPlus.UI.ThemeMetrics.RadiusSmall),
            Child = grid,
            Background = Brushes.Transparent,
            Cursor = System.Windows.Input.Cursors.Hand,
        };
        if (selected) row.SetResourceReference(Border.BackgroundProperty, "Brush.Selected");
        row.MouseEnter += (_, _) => { if (!selected) row.SetResourceReference(Border.BackgroundProperty, "Brush.Hover"); };
        row.MouseLeave += (_, _) => { if (!selected) row.Background = Brushes.Transparent; };
        row.MouseLeftButtonUp += (_, e) =>
        {
            e.Handled = true;
            OnCommandRowClick(command, builtin);
        };
        return row;
    }

    /// <summary>
    /// 命令行尾的「中键」勾选框。
    ///
    /// 内置命令在设置里没有实体条目（它们来自 QbarCommandStore.Builtins），
    /// 所以第一次勾选时按它的 Id 落一份覆盖副本 —— Effective() 本来就是按 Id 合并的，
    /// 副本一旦存在就以副本为准。副作用是这条命令会从「内置」组挪到「自己的命令」组，
    /// 这正是本程序里"改过内置项"的既有表现，不另造例外。
    /// </summary>
    private void OnCommandMiddleMenuToggle(QbarCommand command, bool on)
    {
        if (_host == null) return;
        var list = _host.Settings.Qbar.Commands;
        QbarCommand? live = list.FirstOrDefault(c =>
            string.Equals(c.Id, command.Id, StringComparison.OrdinalIgnoreCase));
        if (live == null)
        {
            live = command.Clone();
            list.Add(live);
        }
        live.ShowInMiddleMenu = on;
        _host.SaveSettings();
        RefreshCommandList(rebindEditor: false);
    }

    private void OnCommandRowClick(QbarCommand command, bool builtin)
    {
        if (_host == null) return;
        QbarCommand live = _host.Settings.Qbar.Commands
            .FirstOrDefault(x => string.Equals(x.Id, command.Id, StringComparison.OrdinalIgnoreCase))?.Clone()
            ?? command.Clone();

        /* 老配置里 ol 的参数是空的（出厂值 1.7.3 才写进去）。列表行显示的是 Effective()
         * 补过默认值的那份，点进去却绑原始设置 —— 参数框空着，用户以为查词没配参数。
         * 这里补一遍，点开就能看到 -w "{query}"。 */
        QbarCommandStore.EnsureDefaults(live);
        BindCommand(live);
        SetCommandEditorEnabled(true);
        /* 内部动作（新建文件 / 复制路径 / 刷新索引 …）以前把「程序 / 参数 / 工作目录」
           整片禁掉了，用户反馈"内置命令不能编辑"。现在一律可填：
           填了程序就改成启动那个程序，留空才走软件自己的实现 —— 两种都成立。 */
        bool internalAction = QbarCommandStore.IsInternalAction(command.Id);
        SetCommandProgramEnabled(true);
        CommandHint.Text = internalAction
            ? Loc.T("内置动作默认由软件自己完成。在「程序」里填一个可执行文件，就会改成启动它（参数、工作目录照常生效）；ol 填成欧路词典就用欧路查。")
            : builtin
                ? Loc.T("内置命令也能改：换程序、换参数、换关键字都行，改完立刻生效；点「恢复默认」退回出厂值。")
                : Loc.T("改完立刻生效；下次在 Qbar 里打「关键字 空格 参数」就是这条命令。");

        /* 查词这条命令最容易"以为没实现"：装到了非默认目录，程序里没填路径，
           软件就悄悄回落到网页词典。把检测结果写在提示行上，省得用户猜。 */
        if (string.Equals(command.Id, QbarCommandStore.BuiltinDictId, StringComparison.OrdinalIgnoreCase)
            && string.IsNullOrWhiteSpace(live.Path))
        {
            string? eudic = EudicLocator.Find();
            CommandHint.Text += eudic != null
                ? "\n已检测到欧路词典：" + eudic + "（留空就用它）"
                : "\n没检测到欧路词典。装好后重新打开设置即可自动识别，或者在这里直接选它的 exe。";
        }
        RefreshCommandList(rebindEditor: false);
    }

    private void BindCommand(QbarCommand command)
    {
        _commandEditing = command;
        _commandSuppress = true;
        CommandKeywordBox.Text = command.Keyword;
        CommandTitleBox.Text = command.Title;
        CommandPathBox.Text = command.Path;
        CommandArgsBox.Text = command.Parameter;
        CommandWorkDirBox.Text = command.WorkingDirectory;
        CommandAdminBox.IsChecked = command.RunAsAdmin;
        CommandSilentBox.IsChecked = command.Silent;
        _commandSuppress = false;
    }

    private void ClearCommandEditor()
    {
        _commandEditing = null;
        _commandSuppress = true;
        CommandKeywordBox.Text = "";
        CommandTitleBox.Text = "";
        CommandPathBox.Text = "";
        CommandArgsBox.Text = "";
        CommandWorkDirBox.Text = "";
        CommandAdminBox.IsChecked = false;
        CommandSilentBox.IsChecked = false;
        _commandSuppress = false;
        SetCommandEditorEnabled(true);
        CommandHint.Text = Loc.T("点「+ 新增命令」建一条自己的命令。");
    }

    /// <summary>程序/参数/工作目录/提权/静默这几项——内部动作没有它们。</summary>
    private void SetCommandProgramEnabled(bool on)
    {
        CommandPathBox.IsEnabled = on;
        CommandArgsBox.IsEnabled = on;
        CommandWorkDirBox.IsEnabled = on;
        CommandAdminBox.IsEnabled = on;
        CommandSilentBox.IsEnabled = on;
        if (CommandPicker != null) CommandPicker.IsEnabled = on;
    }

    private void SetCommandEditorEnabled(bool on)
    {
        CommandKeywordBox.IsEnabled = on;
        CommandTitleBox.IsEnabled = on;
        CommandPathBox.IsEnabled = on;
        CommandArgsBox.IsEnabled = on;
        CommandWorkDirBox.IsEnabled = on;
        CommandAdminBox.IsEnabled = on;
        CommandSilentBox.IsEnabled = on;
        if (CommandPicker != null) CommandPicker.IsEnabled = on;
    }

    private void OnCommandFieldChanged(object sender, TextChangedEventArgs e) => PersistCommand();

    private void OnCommandFlagChanged(object sender, RoutedEventArgs e) => PersistCommand();

    private void PersistCommand()
    {
        if (_host == null || _commandSuppress || _commandEditing == null) return;

        string keyword = (CommandKeywordBox.Text ?? "").Trim().TrimEnd(':');
        if (keyword.Length == 0)
        {
            CommandHint.Text = Loc.T("关键字不能为空：它决定在 Qbar 里打什么能触发这条命令。");
            return;
        }
        if (!Regex.IsMatch(keyword, "^[0-9A-Za-z_\u4e00-\u9fff-]+$"))
        {
            CommandHint.Text = Loc.T("关键字只能用字母、数字、下划线、短横线或汉字，不能带空格和冒号。");
            return;
        }

        /* 关键字是触发词，重复就意味着"有一条命令永远打不到"。
           同 id 自己不算冲突（改标题、改参数时关键字没变）。 */
        QbarCommand? clash = QbarCommandStore.Effective(_host.Settings.Qbar.Commands)
            .FirstOrDefault(c => string.Equals((c.Keyword ?? "").Trim(), keyword, StringComparison.OrdinalIgnoreCase)
                                 && !string.Equals(c.Id, _commandEditing.Id, StringComparison.OrdinalIgnoreCase));
        if (clash != null)
        {
            CommandHint.Text = Loc.F("关键字「{0}」已经被「{1}」占了，换一个。", keyword,
                                     string.IsNullOrWhiteSpace(clash.Title) ? clash.Keyword : clash.Title);
            return;
        }

        QbarCommand command = _commandEditing;
        command.Keyword = keyword;
        command.Title = (CommandTitleBox.Text ?? "").Trim();
        command.Path = (CommandPathBox.Text ?? "").Trim();
        command.Parameter = (CommandArgsBox.Text ?? "").Trim();
        command.WorkingDirectory = (CommandWorkDirBox.Text ?? "").Trim();
        command.RunAsAdmin = CommandAdminBox.IsChecked == true;
        command.Silent = CommandSilentBox.IsChecked == true;
        if (command.Id.Length == 0) command.Id = "cmd." + Guid.NewGuid().ToString("N")[..8];

        List<QbarCommand> list = _host.Settings.Qbar.Commands;
        QbarCommand copy = command.Clone();
        int at = list.FindIndex(x => string.Equals(x.Id, copy.Id, StringComparison.OrdinalIgnoreCase));

        /* 内置命令改回出厂值 = 不存这份副本：设置文件里少一条垃圾，
           而且「恢复默认」和「手动改回去」落到的状态完全一样。 */
        if (QbarCommandStore.SameAsDefault(copy))
        {
            if (at >= 0) list.RemoveAt(at);
        }
        else if (at >= 0) list[at] = copy;
        else list.Add(copy);
        _host.SaveSettings();

        RefreshCommandList(rebindEditor: false);
        CommandHint.Text = QbarCommandStore.IsBuiltin(copy.Id)
            ? Loc.F("已保存：内置命令已按你的改动覆盖，输入「{0}」生效；点「恢复默认」退回出厂值。", keyword)
            : Loc.F("已保存：在 Qbar 里输入「{0} 参数」执行。", keyword);
    }

    private void OnCommandAdd(object sender, RoutedEventArgs e)
    {
        if (_host == null) return;
        List<QbarCommand> list = _host.Settings.Qbar.Commands;
        var used = new HashSet<string>(QbarCommandStore.Effective(list).Select(c => (c.Keyword ?? "").Trim()),
                                       StringComparer.OrdinalIgnoreCase);
        int n = 1;
        while (used.Contains("my" + n)) n++;

        var command = new QbarCommand
        {
            Id = "cmd." + Guid.NewGuid().ToString("N")[..8],
            Keyword = "my" + n,
            Title = Loc.T("新命令"),
        };
        list.Add(command);
        _host.SaveSettings();
        _commandEditing = command.Clone();
        SetCommandEditorEnabled(true);
        RefreshCommandList(rebindEditor: false);
        BindCommand(_commandEditing);
        CommandKeywordBox.Focus();
        CommandKeywordBox.SelectAll();
    }

    private void OnCommandDelete(object sender, RoutedEventArgs e)
    {
        if (_host == null || _commandEditing == null) return;
        bool builtin = QbarCommandStore.Builtins()
            .Any(c => string.Equals(c.Id, _commandEditing.Id, StringComparison.OrdinalIgnoreCase));
        if (builtin)
        {
            // 内置命令不能"删"（它出厂就有），但可以把你改过的那份丢掉 = 恢复默认。
            int dropped = _host.Settings.Qbar.Commands
                .RemoveAll(x => string.Equals(x.Id, _commandEditing.Id, StringComparison.OrdinalIgnoreCase));
            _host.SaveSettings();
            BindCommand(QbarCommandStore.Default(_commandEditing.Id)!.Clone());
            SetCommandProgramEnabled(true);
            RefreshCommandList(rebindEditor: false);
            _host.Notify(dropped > 0 ? Loc.T("已恢复出厂设置") : Loc.T("这一条本来就是出厂设置"));
            return;
        }
        int removed = _host.Settings.Qbar.Commands
            .RemoveAll(x => string.Equals(x.Id, _commandEditing.Id, StringComparison.OrdinalIgnoreCase));
        _host.SaveSettings();
        ClearCommandEditor();
        RefreshCommandList(rebindEditor: false);
        _host.Notify(removed > 0 ? Loc.T("命令已删除") : Loc.T("这条命令还没有保存过"));
    }

    private void OnCommandPickPath(object sender, RoutedEventArgs e)
    {
        if (_host == null || _commandEditing == null) return;
        var dlg = new Microsoft.Win32.OpenFileDialog
        {
            Title = Loc.T("选择要执行的程序"),
            Filter = Loc.T("程序|*.exe;*.bat;*.cmd;*.lnk|所有文件|*.*"),
        };
        if (dlg.ShowDialog() != true) return;
        CommandPathBox.Text = dlg.FileName;   // TextChanged 负责落盘
    }

    /// <summary>
    /// 「点选窗口」：直接在屏幕上点目标窗口，反查它的 exe 填进「程序」。
    /// 和按应用/窗口绑定共用 <see cref="WindowPickerWindow"/> —— 选程序这件事
    /// 全软件只有一种交互，别为命令单独造一个。
    /// </summary>
    private void OnCommandPickWindow(object sender, RoutedEventArgs e)
    {
        if (_host == null || _commandEditing == null) return;

        var picker = new WindowPickerWindow();
        if (Window.GetWindow(this) is { } owner) picker.Owner = owner;
        picker.ShowDialog();

        IntPtr handle = picker.PickedWindow;
        if (handle == IntPtr.Zero) return;                  // Esc

        Core.Windows.WindowInfo? info = Core.Windows.WindowService.Describe(handle);
        string path = info?.ExePath ?? "";
        if (path.Length == 0)
        {
            CommandHint.Text = Loc.T("取不到这个窗口的程序路径（可能是提权窗口或系统窗口），改用「选择程序…」。");
            return;
        }
        CommandPathBox.Text = path;                         // TextChanged 负责落盘
        CommandHint.Text = Loc.F("已填入「{0}」。", System.IO.Path.GetFileName(path));
    }

    /// <summary>「恢复默认」：丢掉内置命令的用户副本。</summary>
    private void OnCommandRevert(object sender, RoutedEventArgs e)
    {
        if (_host == null || _commandEditing == null) return;
        if (!QbarCommandStore.IsBuiltin(_commandEditing.Id))
        {
            CommandHint.Text = Loc.T("只有内置命令有「出厂值」；自己加的命令直接删掉就行。");
            return;
        }
        int dropped = _host.Settings.Qbar.Commands
            .RemoveAll(x => string.Equals(x.Id, _commandEditing.Id, StringComparison.OrdinalIgnoreCase));
        _host.SaveSettings();
        BindCommand(QbarCommandStore.Default(_commandEditing.Id)!.Clone());
        SetCommandEditorEnabled(true);
        SetCommandProgramEnabled(true);
        RefreshCommandList(rebindEditor: false);
        CommandHint.Text = dropped > 0
            ? Loc.T("已恢复出厂值。")
            : Loc.T("这一条本来就是出厂值，没有改动可撤。");
    }


    /* ── 文件对话框浮层 ─────────────────────────────────────────
       控件事件直接改 Settings.FileDialogBar，再交给 AppHost 防抖落盘 + 广播
       SettingsChanged；FileDialogBarService.Apply() 收到广播后按新配置重挂监听。
       这里刻意不做“预览”，因为浮层真实行为发生在别人的对话框上，设置页里
       造不出那个上下文，假预览反而误导。 */

    private void OnFileDialogBarChanged(object sender, RoutedEventArgs e)
    {
        if (_host == null || _suppress) return;
        FileDialogBarOptions o = _host.Settings.FileDialogBar;
        o.Enabled = FdEnabledBox.IsChecked == true;
        o.ShowOnAppear = FdShowOnAppearBox.IsChecked == true;
        o.TakeKeyboardOnShow = FdTakeKeyboardBox.IsChecked == true;
        o.ShowOnHotkey = FdShowOnHotkeyBox.IsChecked == true;
        o.UiaBackfill = FdUiaBox.IsChecked == true;
        o.MaxResults = (int)Math.Round(FdMaxSlider.Value);
        o.RowLimit = (int)Math.Round(FdRowSlider.Value);
        o.BarHeight = (int)Math.Round(FdHeightSlider.Value);
        o.PollFallbackMs = (int)Math.Round(FdPollSlider.Value);
        o.FollowMetrics = FdFollowMetricsBox.IsChecked == true;
        UpdateFileDialogLabels();
        _host.SaveSettings();
    }

    /// <summary>
    /// 热键：先本地校验再落盘。
    ///
    /// 校验用的是注册热键那条代码的同一份解析器（<see cref="Core.FileDialog.FileDialogBarService.TryValidateHotkey"/>），
    /// 不是另写一套正则 —— 否则“设置页说能用、真正注册时解析失败”会变成两个真相。
    /// </summary>
    private void OnFileDialogApplyHotkey(object sender, RoutedEventArgs e)
    {
        if (_host == null || _suppress) return;
        string text = (FdHotkeyBox.Text ?? "").Trim();
        if (text.Length == 0)
        {
            _host.Settings.FileDialogBar.Hotkey = "";
            FdHotkeyHint.Text = Loc.T("清空后不再用热键唤出浮层（仍可按“对话框一出现就浮出”）。");
            _host.SaveSettings();
            return;
        }

        if (!Core.FileDialog.FileDialogBarService.TryValidateHotkey(text, out string detail))
        {
            FdHotkeyHint.Text = Loc.T("这个写法认不出来：需要一到三个修饰键 + 一个主键，例如 Ctrl+Alt+F。");
            return;
        }

        _host.Settings.FileDialogBar.Hotkey = detail;
        FdHotkeyHint.Text = Loc.F("已设为 {0}；若被别的程序占用，日志里会有记录。", detail);
        _host.SaveSettings();
    }

    private void OnFileDialogTypeChanged(object sender, RoutedEventArgs e)
    {
        if (_host == null || _suppress) return;
        /* 键名用 DialogTypeKeys，不写字面量：判定侧用的是同一份常量，
         * 改名字时编译器会一起报错，不会出现“设置写了但判定读不到”。 */
        var types = _host.Settings.FileDialogBar.Types;
        types[Core.FileDialog.DialogTypeKeys.FileDialog] = FdTypeFileBox.IsChecked == true;
        types[Core.FileDialog.DialogTypeKeys.FolderDialog] = FdTypeFolderBox.IsChecked == true;
        types[Core.FileDialog.DialogTypeKeys.ExplorerWindow] = FdTypeExplorerBox.IsChecked == true;
        _host.SaveSettings();
    }

    private void OnFileDialogAddProcess(object sender, RoutedEventArgs e)
    {
        if (_host == null || _suppress) return;
        string name = (FdProcessBox.Text ?? "").Trim();
        if (name.Length == 0) return;
        // 只收文件名：用户可能顺手粘了一整条路径进来。
        try { name = System.IO.Path.GetFileName(name); } catch { }
        if (name.Length == 0) return;
        List<string> list = _host.Settings.FileDialogBar.DisabledProcesses;
        if (list.Any(x => string.Equals(x, name, StringComparison.OrdinalIgnoreCase)))
        {
            _host.Notify(Loc.F("「{0}」已经在列表里了", name));
            return;
        }
        list.Add(name);
        FdProcessBox.Text = "";
        RefreshFileDialogProcessList();
        _host.SaveSettings();
    }

    private void OnFileDialogRemoveProcess(object sender, RoutedEventArgs e)
    {
        if (_host == null || _suppress) return;
        if (FdProcessList.SelectedItem is not string name) return;
        _host.Settings.FileDialogBar.DisabledProcesses.RemoveAll(
            x => string.Equals(x, name, StringComparison.OrdinalIgnoreCase));
        RefreshFileDialogProcessList();
        _host.SaveSettings();
    }

    private void RefreshFileDialogProcessList()
    {
        if (_host == null) return;
        // 每次换一份 List：设置里的集合是普通 List<string>，没有变更通知。
        FdProcessList.ItemsSource = null;
        var processes = _host.Settings.FileDialogBar.DisabledProcesses.ToList();
        FdProcessList.ItemsSource = processes;
        /* 一条都没有的时候只留空态提示，别让那块圆角底色孤零零地杵在那儿。 */
        if (FdProcessEmpty != null)
            FdProcessEmpty.Visibility = processes.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    /// <summary>
    /// 把「文件对话框浮层」这张卡滚进可视区（浮条菜单 →「设置」）。
    /// 这张卡是「文件搜索」标签里的一张独立卡片，所以先切标签再滚到它。
    /// </summary>
    internal void ScrollToFileDialogBar()
    {
        try
        {
            /* 这张卡现在在「文件搜索」标签里（自己的卡，不再挤在右栏最下面）：
             * 先切到那个标签，再滚到卡片。 */
            if (Tabs != null && Tabs.SelectedIndex != 1) Tabs.SelectedIndex = 1;
            ShowFilesTab(true);
            FileScroll.UpdateLayout();

            double y = 0;
            try
            {
                y = FileDialogBarCard.TransformToAncestor(FileScrollContent)
                    .Transform(new Point(0, 0)).Y;
            }
            catch { }
            FileScroll.ScrollToVerticalOffset(Math.Max(0, y - 8));
            FileDialogBarCard.BringIntoView();
            Core.CoreLog.Info($"[浮条] 文件搜索页滚动到文件对话框卡：offset={FileScroll.VerticalOffset:0}（卡 y={y:0}）");
        }
        catch (Exception ex) { Core.CoreLog.Swallow(ex, "滚动到文件对话框浮层卡"); }
    }

    /// <summary>出图用：切到「文件搜索」标签并滚到「文件对话框浮层」卡。</summary>
    internal void ScrollToFileDialogBarForRender() => ScrollToFileDialogBar();

    /// <summary>控件跟随设置：设置文件可能被手改，越界值在这里夹回界面区间。</summary>
    private void RefreshFileDialogBar()
    {
        if (_host == null) return;
        FileDialogBarOptions o = _host.Settings.FileDialogBar;
        FdEnabledBox.IsChecked = o.Enabled;
        FdShowOnAppearBox.IsChecked = o.ShowOnAppear;
        FdTakeKeyboardBox.IsChecked = o.TakeKeyboardOnShow;
        FdShowOnHotkeyBox.IsChecked = o.ShowOnHotkey;
        FdUiaBox.IsChecked = o.UiaBackfill;
        FdHotkeyBox.Text = o.Hotkey ?? "";
        FdTypeFileBox.IsChecked = !o.Types.TryGetValue(Core.FileDialog.DialogTypeKeys.FileDialog, out bool f) || f;
        FdTypeFolderBox.IsChecked = !o.Types.TryGetValue(Core.FileDialog.DialogTypeKeys.FolderDialog, out bool d) || d;
        FdTypeExplorerBox.IsChecked = o.Types.TryGetValue(Core.FileDialog.DialogTypeKeys.ExplorerWindow, out bool x) && x;
        FdRowSlider.Value = Math.Clamp(o.RowLimit, 1, 9);
        FdMaxSlider.Value = Math.Clamp(o.MaxResults, 20, 500);
        FdHeightSlider.Value = Math.Clamp(o.BarHeight, 40, 48);
        FdPollSlider.Value = Math.Clamp(o.PollFallbackMs, 0, 2000);
        FdFollowMetricsBox.IsChecked = o.FollowMetrics;
        RefreshFileDialogProcessList();
        UpdateFileDialogLabels();
    }

    private void UpdateFileDialogLabels()
    {
        if (FdMaxValue == null) return;
        FdRowValue.Text = Loc.F("{0} 条", (int)Math.Round(FdRowSlider.Value));
        FdMaxValue.Text = Loc.F("{0} 条", (int)Math.Round(FdMaxSlider.Value));
        FdHeightValue.Text = Loc.F("{0} px", (int)Math.Round(FdHeightSlider.Value));
        int poll = (int)Math.Round(FdPollSlider.Value);
        FdPollValue.Text = poll <= 0 ? Loc.T("关闭") : Loc.F("{0} ms", poll);
    }

    /* ── 搜索前建议 ─────────────────────────────────────────────
       同一套写法：控件事件改 Settings.Suggestions → _host.SaveSettings()，
       SuggestionsService.Apply() 收到 SettingsChanged 后重建来源并请求重采。
       注意这里**不做**“把建议列表塞回设置页”这种预览：建议项的排序依赖
       真实文件时间与来源权重，设置页里造不出来。 */

    private static readonly string[] AllSuggestionSourceIds =
    {
        "downloads", "desktop", "wechat", "wecom", "feishu", "windows-recent", "dialog-history", "app-history",
    };

    private static int SuggestionWeight(string id) => id switch
    {
        "downloads" => 70, "desktop" => 65, "wechat" => 80, "wecom" => 75,
        "feishu" => 75, "windows-recent" => 90, "dialog-history" => 100, _ => 110,
    };

    /// <summary>来源表的行集合。拖拽排序直接改这个集合的顺序，UI 自动跟着动。</summary>
    private readonly ObservableCollection<SuggestionSourceRow> _suggestionRows = new();

    private void EnsureSuggestionRows()
    {
        if (_suggestionRows.Count > 0) return;
        foreach (string id in SuggestionsOptions.DefaultSourceOrder)
        {
            _suggestionRows.Add(new SuggestionSourceRow
            {
                Id = id,
                Label = SuggestionLabel(id),
                Weight = SuggestionWeight(id).ToString(),
                Status = Loc.T("尚未采集"),
                Enabled = true,
            });
        }
        SgSourceList.ItemsSource = _suggestionRows;
    }

    private void OnSuggestionsChanged(object sender, RoutedEventArgs e)
    {
        if (_host == null || _suppress) return;
        SuggestionsOptions o = _host.Settings.Suggestions;
        o.Show = SgShowBox.IsChecked == true;
        o.ShowCount = (int)Math.Round(SgCountSlider.Value);
        o.MaxCandidates = (int)Math.Round(SgMaxSlider.Value);
        UpdateSuggestionLabels();
        _host.SaveSettings();
    }

    private void OnSuggestionsBudgetChanged(object sender, RoutedEventArgs e)
    {
        if (_host == null || _suppress) return;
        _host.Settings.Suggestions.CollectBudgetMs = (int)Math.Round(SgBudgetSlider.Value);
        UpdateSuggestionLabels();
        _host.SaveSettings();
    }

    /// <summary>立即重新采集：不清缓存、不重建服务，只把采集线程叫醒一次。</summary>
    private void OnSuggestionsRefresh(object sender, RoutedEventArgs e)
    {
        if (_host == null) return;
        var service = _host.Suggestions;
        if (service == null)
        {
            _host.Notify(Loc.T("建议服务未启动（诊断模式下不启用）"));
            return;
        }

        service.RequestRefresh(0);
        SgStatsText.Text = Loc.T("正在重新采集…");
        _host.Notify(Loc.T("已开始重新采集建议"));

        // 采集在后台线程，1.2 秒后把统计刷新一次（不阻塞界面）
        var timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(1200) };
        timer.Tick += (_, _) =>
        {
            timer.Stop();
            RefreshSuggestionStats();
        };
        timer.Start();
    }

    private void OnSuggestionSourceToggle(object sender, RoutedEventArgs e)
    {
        if (_host == null || _suppress) return;

        /* Sources 的语义是"空 = 全部启用"，所以这里只记"用户关掉了谁"：
         * 全勾时 DisabledSources 为空，以后新增的第九个来源会自然跟着启用。
         * 反过来，如果存"勾了哪几个"，旧配置就会把新来源冻在关闭状态。 */
        if (sender is CheckBox { Tag: string id } box && _suggestionRows.FirstOrDefault(r => r.Id == id) is { } row)
            row.Enabled = box.IsChecked == true;

        _host.Settings.Suggestions.DisabledSources =
            _suggestionRows.Where(r => !r.Enabled).Select(r => r.Id).ToList();
        _host.Settings.Suggestions.Sources = new List<string>();
        _host.SaveSettings();
        RefreshSuggestionStats();
    }

    private void OnSuggestionsApplyFilters(object sender, RoutedEventArgs e)
    {
        if (_host == null || _suppress) return;
        SuggestionsOptions o = _host.Settings.Suggestions;

        o.FileTypeFilter = SplitExtensions(SgFilterBox.Text);
        o.Exclusions.FileExtensions = SplitExtensions(SgExtBox.Text);
        // 都清空也不是“什么都不要”：扩展名黑名单空了就退回默认的三项，
        // 否则 tmp/bak/log 会突然挤满建议列表。
        if (o.Exclusions.FileExtensions.Count == 0)
            o.Exclusions.FileExtensions = new List<string> { "tmp", "bak", "log" };

        SgFilterBox.Text = string.Join(";", o.FileTypeFilter);
        SgExtBox.Text = string.Join(";", o.Exclusions.FileExtensions);
        _host.SaveSettings();
        RefreshSuggestionStats();
        _host.Notify(Loc.T("建议过滤已更新"));
    }

    private static List<string> SplitExtensions(string? text)
        => (text ?? "").Split(new[] { ';', ',', ' ', '，', '；' }, StringSplitOptions.RemoveEmptyEntries)
            .Select(x => x.Trim().TrimStart('.').ToLowerInvariant())
            .Where(x => x.Length > 0)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();

    private void OnSuggestionsApplyHotkey(object sender, RoutedEventArgs e)
    {
        if (_host == null || _suppress) return;
        string text = (SgHotkeyBox.Text ?? "").Trim();
        if (text.Length == 0)
        {
            _host.Settings.Suggestions.HideFileHotkey = "";
            SgHotkeyBox.Text = "";
            _host.SaveSettings();
            _host.Notify(Loc.T("已关闭建议隐藏热键（右键菜单仍可隐藏）"));
            return;
        }

        var parsed = Core.HotkeyCombo.Parse(text);
        if (parsed == null)
        {
            _host.Notify(Loc.T("热键写法认不出来：需要修饰键 + 主键，例如 Ctrl+Alt+H"));
            return;
        }

        string normalized = Core.HotkeyCombo.Normalize(text);
        _host.Settings.Suggestions.HideFileHotkey = normalized;
        SgHotkeyBox.Text = normalized;
        _host.SaveSettings();
        _host.Notify(Loc.F("建议隐藏热键已设为 {0}", normalized));
    }

    private void OnSuggestionsUnhide(object sender, RoutedEventArgs e)
    {
        if (_host == null || _suppress) return;
        var service = _host.Suggestions;
        if (service == null || SgHiddenList.SelectedIndex < 0) return;
        int index = SgHiddenList.SelectedIndex;
        if (index >= _hiddenRows.Count) return;

        HiddenRow row = _hiddenRows[index];
        if (!service.Unhide(row.Path, row.IsFolder, out string error))
        {
            _host.Notify(Loc.T("还原失败：") + error);
            return;
        }
        _host.Notify(Loc.T("已还原，刷新 Qbar 后会出现"));
        RefreshSuggestionStats();
    }

    private void OnSuggestionsUnhideAll(object sender, RoutedEventArgs e)
    {
        if (_host == null || _suppress) return;
        var service = _host.Suggestions;
        if (service == null) return;

        int restored = 0;
        string lastError = "";
        foreach (string path in service.HiddenFiles().ToList())
        {
            if (service.Unhide(path, false, out string error)) restored++;
            else lastError = error;
        }
        foreach (string path in service.HiddenFolders().ToList())
        {
            if (service.Unhide(path, true, out string error)) restored++;
            else lastError = error;
        }

        _host.Notify(restored > 0
            ? Loc.F("已还原 {0} 条被隐藏的建议", restored)
            : Loc.T("没有可还原的建议项") + (lastError.Length > 0 ? "：" + lastError : ""));
        RefreshSuggestionStats();
    }

    private sealed record HiddenRow(string Display, string Path, bool IsFolder);

    private readonly List<HiddenRow> _hiddenRows = new();

    /// <summary>来源 id 的界面名字（来源表和顺序都用它）。</summary>
    private static string SuggestionLabel(string id) => id switch
    {
        "downloads" => Loc.T("下载文件夹"),
        "desktop" => Loc.T("桌面"),
        "wechat" => Loc.T("微信接收的文件"),
        "wecom" => Loc.T("企业微信接收的文件"),
        "feishu" => Loc.T("飞书文件"),
        "windows-recent" => Loc.T("Windows 最近使用"),
        "dialog-history" => Loc.T("文件对话框历史"),
        "app-history" => Loc.T("应用内历史"),
        _ => id,
    };

    /// <summary>来源表的一行。拖拽排序改的是集合顺序，不碰任何单独的顺序窗口。</summary>
    public sealed class SuggestionSourceRow : System.ComponentModel.INotifyPropertyChanged
    {
        public string Id { get; init; } = "";
        public string Label { get; init; } = "";
        public string Weight { get; init; } = "";

        private bool _enabled = true;
        public bool Enabled
        {
            get => _enabled;
            set
            {
                if (_enabled == value) return;
                _enabled = value;
                PropertyChanged?.Invoke(this, new System.ComponentModel.PropertyChangedEventArgs(nameof(Enabled)));
            }
        }

        private string _status = "";
        public string Status
        {
            get => _status;
            set
            {
                if (string.Equals(_status, value, StringComparison.Ordinal)) return;
                _status = value;
                PropertyChanged?.Invoke(this, new System.ComponentModel.PropertyChangedEventArgs(nameof(Status)));
            }
        }

        public event System.ComponentModel.PropertyChangedEventHandler? PropertyChanged;
    }

    private Point _sourceDragStart;
    private int _sourceDragIndex = -1;

    /// <summary>鼠标落点对应的来源行下标（0 起）；点不到行返回 -1。</summary>
    private int SourceRowIndexAt(Point point)
    {
        if (SgSourceList == null) return -1;
        var hit = SgSourceList.InputHitTest(point) as DependencyObject;
        while (hit != null && !ReferenceEquals(hit, SgSourceList))
        {
            if (hit is ContentPresenter presenter)
            {
                int index = SgSourceList.ItemContainerGenerator.IndexFromContainer(presenter);
                if (index >= 0) return index;
            }
            hit = ParentOf(hit);
        }
        return -1;
    }

    /// <summary>
    /// 安全地往上找父级：TextBlock 里的 Run 是 ContentElement，直接
    /// VisualTreeHelper.GetParent 会抛"Run 不是 Visual"（Qbar 就栽在这），
    /// 拖拽时 OriginalSource 恰好经常是 Run。ContentElement 走逻辑树。
    /// </summary>
    private static DependencyObject? ParentOf(DependencyObject d)
    {
        try
        {
            if (d is Visual || d is System.Windows.Media.Media3D.Visual3D)
                return VisualTreeHelper.GetParent(d);
        }
        catch (InvalidOperationException) { }
        if (d is FrameworkContentElement fce) return fce.Parent;
        if (d is FrameworkElement fe) return fe.Parent;
        return null;
    }

    private static T? FindAncestor<T>(DependencyObject? source) where T : DependencyObject
    {
        for (DependencyObject? d = source; d != null; d = ParentOf(d))
            if (d is T typed) return typed;
        return null;
    }

    private void OnSuggestionSourceMouseDown(object sender, MouseButtonEventArgs e)
    {
        // 复选框区域留给勾选，不参与拖动；行里其它任何位置都是拖拽手柄。
        if (FindAncestor<CheckBox>(e.OriginalSource as DependencyObject) != null) return;
        int index = SourceRowIndexAt(e.GetPosition(SgSourceList));
        if (index < 0) return;
        _sourceDragIndex = index;
        _sourceDragStart = e.GetPosition(SgSourceList);
    }

    private void OnSuggestionSourceMouseMove(object sender, MouseEventArgs e)
    {
        if (e.LeftButton != MouseButtonState.Pressed || _sourceDragIndex < 0) return;
        Point now = e.GetPosition(SgSourceList);
        if (Math.Abs(now.X - _sourceDragStart.X) < 6 && Math.Abs(now.Y - _sourceDragStart.Y) < 6) return;

        var data = new DataObject("InputPlusSuggestionSource", _sourceDragIndex);
        DragDrop.DoDragDrop(SgSourceList, data, DragDropEffects.Move);
        _sourceDragIndex = -1;
    }

    private void OnSuggestionSourceDragOver(object sender, DragEventArgs e)
    {
        e.Effects = e.Data.GetDataPresent("InputPlusSuggestionSource") ? DragDropEffects.Move : DragDropEffects.None;
        e.Handled = true;
    }

    private void OnSuggestionSourceDrop(object sender, DragEventArgs e)
    {
        _sourceDragIndex = -1;
        if (_host == null || !e.Data.GetDataPresent("InputPlusSuggestionSource")) return;
        if (e.Data.GetData("InputPlusSuggestionSource") is not int from) return;

        int to = SourceRowIndexAt(e.GetPosition(SgSourceList));
        if (to < 0 || from < 0 || from >= _suggestionRows.Count || to >= _suggestionRows.Count || from == to) return;

        _suggestionRows.Move(from, to);
        _host.Settings.Suggestions.SourceOrder = _suggestionRows.Select(r => r.Id).ToList();
        _host.SaveSettings();
        _host.Notify(Loc.T("来源顺序已更新，Qbar 空态会按新顺序展示"));
        e.Handled = true;
    }

    /// <summary>控件跟随设置 + 已隐藏列表 + 上次采集统计。</summary>
    private void RefreshSuggestions()
    {
        if (_host == null) return;
        SuggestionsOptions o = _host.Settings.Suggestions;

        SgShowBox.IsChecked = o.Show;
        EnsureSuggestionRows();

        /* 顺序以设置里的 SourceOrder 为准（空 = 出厂顺序）；这里把集合挪成同一顺序，
         * 拖拽后的下一次 Refresh 也走同一条路，不会出现两套顺序。 */
        var order = o.ResolveSourceOrder();
        for (int i = 0; i < order.Count; i++)
        {
            SuggestionSourceRow? row = _suggestionRows.FirstOrDefault(r => r.Id == order[i]);
            if (row == null) continue;
            int current = _suggestionRows.IndexOf(row);
            if (current != i) _suggestionRows.Move(current, i);
        }
        foreach (SuggestionSourceRow row in _suggestionRows) row.Enabled = o.IsSourceEnabled(row.Id);

        SgFilterBox.Text = string.Join(";", o.FileTypeFilter);
        SgExtBox.Text = string.Join(";", o.Exclusions.FileExtensions);
        SgHotkeyBox.Text = o.HideFileHotkey ?? "";
        SgCountSlider.Value = Math.Clamp(o.ShowCount, 0, 50);
        SgMaxSlider.Value = Math.Clamp(o.MaxCandidates, 200, 5000);
        SgBudgetSlider.Value = Math.Clamp(o.CollectBudgetMs, 200, 5000);
        UpdateSuggestionLabels();
        RefreshSuggestionStats();

        /* 首屏还没采完时，状态表会全是「尚未采集」。等后台线程收工再补一次，
         * 用户停在设置页就能看到每个来源的真实条数，不用退出再进。 */
        if (_host.Suggestions is { IsWarm: false })
        {
            var timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(1500) };
            timer.Tick += (_, _) =>
            {
                timer.Stop();
                RefreshSuggestionStats();
            };
            timer.Start();
        }
    }

    private void UpdateSuggestionLabels()
    {
        if (SgCountValue == null) return;
        SgCountValue.Text = Loc.F("{0} 条", (int)Math.Round(SgCountSlider.Value));
        SgMaxValue.Text = Loc.F("{0} 条", (int)Math.Round(SgMaxSlider.Value));
        if (SgBudgetValue != null) SgBudgetValue.Text = Loc.F("{0} ms", (int)Math.Round(SgBudgetSlider.Value));
    }

    /// <summary>每个来源的"上次采集"格子：条数 / 失败原因 / 未启用 / 尚未采集。</summary>
    private void RefreshSuggestionSourceStates(RecSnapshot snapshot)
    {
        foreach (SuggestionSourceRow row in _suggestionRows)
        {
            if (!row.Enabled)
            {
                row.Status = Loc.T("已关闭");
                continue;
            }
            if (snapshot.CollectedAt == DateTime.MinValue)
            {
                row.Status = Loc.T("尚未采集");
                continue;
            }
            if (snapshot.Failures.TryGetValue(row.Id, out string? failure) && !string.IsNullOrEmpty(failure))
            {
                row.Status = Loc.F("失败：{0}", failure.Length > 40 ? failure[..40] + "…" : failure);
                continue;
            }

            snapshot.SourceCounts.TryGetValue(row.Id, out int count);
            row.Status = count > 0 ? Loc.F("收录 {0} 条", count) : Loc.T("没有数据");
        }
    }

    private void RefreshSuggestionStats()
    {
        if (SgStatsText == null) return;

        var service = _host?.Suggestions;
        if (service == null)
        {
            SgStatsText.Text = Loc.T("建议服务未启动（诊断模式下不启用）。");
            return;
        }

        /* 已隐藏列表：文件在前、文件夹在后，均按路径排序，避免每次刷新顺序乱跳。 */
        _hiddenRows.Clear();
        foreach (string path in service.HiddenFiles().OrderBy(x => x, StringComparer.OrdinalIgnoreCase))
            _hiddenRows.Add(new HiddenRow(Loc.F("文件  {0}", path), path, false));
        foreach (string path in service.HiddenFolders().OrderBy(x => x, StringComparer.OrdinalIgnoreCase))
            _hiddenRows.Add(new HiddenRow(Loc.F("文件夹  {0}", path), path, true));
        SgHiddenList.ItemsSource = null;
        SgHiddenList.ItemsSource = _hiddenRows.Select(r => r.Display).ToList();

        /* 一条都没隐藏时不要把 96px 的空框摆在那里 —— 看着像"列表加载失败"。
           空提示代替它，有内容再把列表放回来。 */
        bool hasHidden = _hiddenRows.Count > 0;
        if (SgHiddenEmpty != null)
            SgHiddenEmpty.Visibility = hasHidden ? Visibility.Collapsed : Visibility.Visible;
        if (SgHiddenList != null)
            SgHiddenList.Visibility = hasHidden ? Visibility.Visible : Visibility.Collapsed;

        var snapshot = service.Snapshot;
        RefreshSuggestionSourceStates(snapshot);
        if (snapshot.CollectedAt == DateTime.MinValue)
        {
            SgStatsText.Text = Loc.T("还没采集完：建议会在后台线程里补上，Qbar 这边不会等它。");
            return;
        }

        SgStatsText.Text = Loc.F("上次采集：展示 {0} 条 / 原始 {1} 条，用时 {2} ms。来源明细见上表；某个来源失败只影响它自己。",
            snapshot.Items.Count, snapshot.RawCount, snapshot.CollectMs);
    }

    private void OnTryClick(object sender, RoutedEventArgs e) => _host?.ShowQbar();

    private sealed class EntryVm : System.ComponentModel.INotifyPropertyChanged
    {
        public EntryVm(QEntry entry, bool loadIcon, bool pinned = false, bool isDefaultEngine = false)
        {
            Entry = entry;
            /* 「显示在附加菜单」只对固定项有意义：别的标签里没有附加菜单这一说，
             * 显示出来只会让人以为勾了会把搜索引擎塞进菜单。 */
            MiddleMenuVisibility = pinned ? Visibility.Visible : Visibility.Collapsed;
            DefaultBadgeVisibility = isDefaultEngine ? Visibility.Visible : Visibility.Collapsed;

            /* 网站/搜索引擎显示品牌图标；启动程序列表不预取图标——
             * 程序图标只在 Qbar 搜到 exe/lnk 时按需提取，
             * 避免打开设置页时逐个读 90 多个 exe 拖慢界面。 */
            if (loadIcon)
            {
                try
                {
                    Icon = IconCache.ForEntry(entry);

                    /* 网址条目：先同步问一次磁盘 favicon 缓存。
                     * 有就直接作为第一帧显示 —— 之前这里只有异步回调，
                     * 于是每次进「常用网址」都先画首字、再闪成真图标。 */
                    if (Icon == null) Icon = IconCache.GetWebIcon(entry.Value);
                }
                catch { Icon = null; }
            }
            else
            {
                /* 启动程序列表：先显示首字母，图标在后台解析完再替换。
                 * 这样既有“本地有图标就用图标”的效果，又不会卡住设置页。 */
                Task.Run(() =>
                {
                    ImageSource? image = null;
                    try { image = IconCache.ForEntry(entry); } catch { }
                    if (image == null) return;
                    Application.Current?.Dispatcher.BeginInvoke(() => ApplyIcon(image));
                });
            }

            LetterBrush = new SolidColorBrush(ColorFor(entry.Key));
            Initial = string.IsNullOrWhiteSpace(entry.Key) ? "?"
                : entry.Key[..1].ToUpperInvariant();

            if (Icon == null && (entry.Value.StartsWith("http://", StringComparison.OrdinalIgnoreCase)
                                 || entry.Value.StartsWith("https://", StringComparison.OrdinalIgnoreCase)))
            {
                /* 固定项里的网址要"一定"去拿 favicon：这一列就是用户自己挑出来的几条，
                 * 不能让上次的失败记录（.miss，30 分钟）把它连图标一起按住 ——
                 * 用户看到的就是"有时候有图标、有时候只有个首字"。 */
                IconCache.LoadWebIconAsync(entry.Value,
                    image => Application.Current?.Dispatcher.BeginInvoke(() => ApplyIcon(image)),
                    force: pinned);
            }
        }

        private void ApplyIcon(ImageSource? image)
        {
            if (image == null) return;
            Icon = image;
            PropertyChanged?.Invoke(this, new System.ComponentModel.PropertyChangedEventArgs(nameof(Icon)));
            PropertyChanged?.Invoke(this, new System.ComponentModel.PropertyChangedEventArgs(nameof(HasIconVisibility)));
            PropertyChanged?.Invoke(this, new System.ComponentModel.PropertyChangedEventArgs(nameof(NoIconVisibility)));
        }

        public event System.ComponentModel.PropertyChangedEventHandler? PropertyChanged;

        public QEntry Entry { get; }

        /// <summary>这一条会不会出现在中键菜单里（只有固定项能勾）。</summary>
        public bool ShowInMiddleMenu => Entry.ShowInMiddleMenu;

        /// <summary>勾选框的可见性：只有「固定项」标签里才显示。</summary>
        public System.Windows.Visibility MiddleMenuVisibility { get; }

        /// <summary>「默认」徽标的可见性：默认搜索引擎那一行（通常是必应）才有。</summary>
        public System.Windows.Visibility DefaultBadgeVisibility { get; }
        public string Key => Entry.Key;
        public string Value => Entry.Value;
        public string Comment => Entry.DisplayName;   // 默认引擎那条的备注要跟着语言走

        /// <summary>
        /// 备注被后台补成网页标题之后，通知这一格重画。
        /// 备注是"计算属性"（Comment 空时退回关键字），所以只能靠外面喊一声。
        /// </summary>
        internal void RaiseCommentChanged() => PropertyChanged?.Invoke(
            this, new System.ComponentModel.PropertyChangedEventArgs(nameof(Comment)));

        /// <summary>图标（可能为 null）。</summary>
        public System.Windows.Media.ImageSource? Icon { get; private set; }

        /// <summary>没有图标时显示的首字母。</summary>
        public string Initial { get; }

        /// <summary>首字母色块的背景色（按关键字取稳定颜色）。</summary>
        public System.Windows.Media.Brush LetterBrush { get; }

        /// <summary>有图标时显示图片；没有图标时隐藏，避免和首字母色块叠在一起。</summary>
        public System.Windows.Visibility HasIconVisibility =>
            Icon == null ? System.Windows.Visibility.Collapsed : System.Windows.Visibility.Visible;

        /// <summary>有图标时隐藏色块。</summary>
        public System.Windows.Visibility NoIconVisibility =>
            Icon == null ? System.Windows.Visibility.Visible : System.Windows.Visibility.Collapsed;

        private static Color ColorFor(string text)
        {
            // 稳定配色：同一关键字永远同一个颜色，不随列表顺序变
            unchecked
            {
                int h = 17;
                foreach (char c in text) h = h * 31 + c;
                var palette = new[]
                {
                    Color.FromRgb(0x2B, 0x6C, 0xF6), Color.FromRgb(0x7C, 0x5C, 0xE0),
                    Color.FromRgb(0x1F, 0xA8, 0x9C), Color.FromRgb(0x2E, 0xA0, 0x4F),
                    Color.FromRgb(0xD9, 0x8A, 0x1F), Color.FromRgb(0xD4, 0x4A, 0x5B),
                };
                return palette[Math.Abs(h) % palette.Length];
            }
        }
    }
}
/// <summary>例外程序列表里的一行。单独一个公开属性类型是给 WPF 绑定用的（匿名类型绑不上）。</summary>
public sealed class AttachExceptionRow
{
    public string FullPath { get; set; } = "";
    public string Name { get; set; } = "";
    public string Detail { get; set; } = "";
}
