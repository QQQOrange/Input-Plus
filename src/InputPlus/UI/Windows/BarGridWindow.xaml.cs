using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media.Imaging;
using InputPlus.Core;
using InputPlus.Core.Bar;
using InputPlus.Core.Settings;

namespace InputPlus.UI.Windows;

/// <summary>
/// 网格页：横条右端 <c>≡</c> 点开的"全部引擎"窗。
///
/// 与横条的三条差别（都是刻意的）：
///   · 它是**普通激活窗口** —— 用户可以在这里选中文字、滚轮、Tab 切焦点；
///     横条那边正相反（NOACTIVATE，绝不抢焦点）。
///   · 它**不自动收起**，也没有 3 秒计时；横条在它开着的时候保持显示（见
///     <see cref="IBarSurface.HoldOpen"/> 与 <c>BarService</c> 的窗口白名单）。
///   · 它改的是**配置**（右键加入/移出横条），横条改的是**顺序**。
///
/// 性能上只有一个原则：**别一次建 780 个视觉对象**。这里用带虚拟化的
/// <see cref="ListBox"/>（<c>VirtualizingStackPanel</c> + Recycling），
/// 一屏只实例化十几行；图标是"行第一次被真正摆出来时"才解码（见
/// <see cref="BarGridRow.Icon"/>），所以打开窗口不会再出现 300ms 的卡顿。
/// </summary>
public partial class BarGridWindow : Window
{
    private readonly AppHost _host;
    private readonly string _text;

    /// <summary>全部行（动作 + 777 条），只在构造时建一次。</summary>
    private readonly List<BarGridRow> _rows = new();

    /// <summary>当前筛选结果（挂给 ListBox 的就是它）。</summary>
    private readonly List<BarGridRow> _view = new();

    /// <summary>分类下拉的项："全部" + 27 类 + 动作。</summary>
    private readonly List<string> _categories = new();

    public BarGridWindow(AppHost host, string text)
    {
        _host = host ?? throw new ArgumentNullException(nameof(host));
        _text = text ?? "";

        InitializeComponent();

        Title = BarStrings.GridTitle;
        CloseButton.Content = BarStrings.Close;
        HintText.Text = BarStrings.GridSearchHint;

        BuildRows();
        BuildCategories();
        ApplyFilter();
        RefreshQrButton();

        /* 开着的时候横条不许自动收起 —— 它是这个窗的"来处"，
         * 一消失用户就会觉得这个窗是凭空冒出来的。 */
        _host.Bar?.HoldBarOpen(true);
        Closed += (_, _) =>
        {
            _host.Bar?.SetExtraWindow(IntPtr.Zero);
            _host.Bar?.HoldBarOpen(false);
        };
    }

    private BarSettings Bar => _host.Settings.Bar;

    // ── 数据 ──

    private void BuildRows()
    {
        foreach (BarEngineItem item in BarCatalog.Everything)
        {
            _rows.Add(new BarGridRow(item, Bar.Items.Contains(item.Name), HasText, Bar.UnifyIcons));
        }
        StatusText.Text = BarStrings.GridCountPrefix + _rows.Count + BarStrings.GridCountSuffix;
    }

    private void BuildCategories()
    {
        _categories.Clear();
        _categories.Add(BarStrings.GridAllCategories);

        /* 动作排第一：它们没有分类表里的位置（不在 BarCatalog.Categories 里），
         * 但用户最常用的就是这三条 —— 藏起来等于让人以为它们没了。 */
        if (BarCatalog.Actions.Count > 0) _categories.Add(BarStrings.ActionsGroup);

        foreach (BarCategory cat in BarCatalog.Categories)
        {
            if (cat.Items.Count == 0) continue;
            _categories.Add(cat.Title);
        }

        CategoryBox.ItemsSource = _categories;
        CategoryBox.SelectedIndex = 0;
    }

    /// <summary>当前是否有文字（决定搜索类能不能执行）。</summary>
    private bool HasText => !string.IsNullOrWhiteSpace(_text);

    private void ApplyFilter()
    {
        string cat = CategoryBox.SelectedItem as string ?? BarStrings.GridAllCategories;
        string q = (SearchBox.Text ?? "").Trim();

        _view.Clear();
        foreach (BarGridRow row in _rows)
        {
            if (!string.Equals(cat, BarStrings.GridAllCategories, StringComparison.Ordinal))
            {
                if (string.Equals(cat, BarStrings.ActionsGroup, StringComparison.Ordinal))
                {
                    if (!row.Item.IsAction) continue;
                }
                else if (!string.Equals(row.Item.Category, cat, StringComparison.Ordinal))
                {
                    continue;
                }
            }

            if (q.Length > 0 && !row.Matches(q)) continue;

            row.RefreshRunnable(HasText);
            _view.Add(row);
        }

        ItemList.ItemsSource = null;
        ItemList.ItemsSource = _view;

        StatusText.Text = BarStrings.GridCountPrefix + _view.Count + BarStrings.GridCountSuffix +
                          (q.Length > 0 ? string.Format(BarStrings.GridFilteredFormat, q) : "");
    }

    // ── 控件事件 ──

    private void OnCategoryChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!IsLoaded && _rows.Count == 0) return;    /* 构造期间 SelectedIndex=0 会先触发一次 */
        ApplyFilter();
    }

    private void OnSearchChanged(object sender, TextChangedEventArgs e)
    {
        ApplyFilter();
        /* 搜索框里的字也是二维码的来源之一（没有选中文字时），所以它的
         * 可点状态跟着搜索框一起变（见 <see cref="OnQr"/> 的来源选择）。 */
        RefreshQrButton();
    }

    private void OnClose(object sender, RoutedEventArgs e) => Close();

    /// <summary>
    /// 二维码的来源文字：**优先用进来时带的选中文字**，没有选中时退到搜索框里的字。
    ///
    /// 为什么不是只看搜索框：这个窗里的搜索框是"筛引擎"用的，用户打开它的时候
    /// 脑子里想的是"我刚选的那段字"，不是"我刚才敲的过滤词"。
    /// 为什么也不只看选中文字：横条没选中文字时也能进这个窗（<c>≡</c> 就在条上），
    /// 那时用户手里唯一的文字就是搜索框里打的字 —— 两个来源都给，按钮才不会有
    /// "明明有字却是灰的"那种哑状态。
    /// </summary>
    private string QrSource => HasText ? _text.Trim() : (SearchBox.Text ?? "").Trim();

    private void RefreshQrButton() => QrButton.IsEnabled = QrSource.Length > 0;

    private void OnQr(object sender, RoutedEventArgs e)
    {
        try
        {
            string source = QrSource;
            if (source.Length == 0)
            {
                StatusText.Text = InputPlus.Core.Qa.QrCode.EmptyText;
                return;
            }

            /* 非模态 Show()：网格页开着的时候横条必须一直在（见类注释的第三条差别），
             * Owner 指过来只是为了跟着这个窗居中、并且被它压住。 */
            var win = new QrWindow(source) { Owner = this };
            win.Show();
        }
        catch (Exception ex)
        {
            CoreLog.Error("打开二维码窗失败", ex);
            StatusText.Text = "打开二维码窗失败：" + ex.Message;
        }
    }

    /// <summary>右键：加入 / 移出横条。立即落盘（这是配置改动，不是临时状态）。</summary>
    private void OnRowRightClick(object sender, MouseButtonEventArgs e)
    {
        BarGridRow? row = RowAt(e.OriginalSource as DependencyObject);
        if (row == null) return;
        e.Handled = true;
        ToggleRow(row);
    }

    /// <summary>双击：直接执行。搜索类在没有文字时不允许（灰着，点了给一句话）。</summary>
    private void OnRowDoubleClick(object sender, MouseButtonEventArgs e)
    {
        BarGridRow? row = RowAt(e.OriginalSource as DependencyObject);
        if (row == null) return;
        e.Handled = true;

        if (!row.Runnable)
        {
            StatusText.Text = BarStrings.GridNeedText;
            return;
        }

        bool ok = BarExecutor.Execute(row.Item, _text);
        StatusText.Text = ok
            ? BarStrings.GridRanPrefix + row.Name
            : string.Format(BarStrings.GridRunFailedFormat, row.Name);
        if (!ok) return;

        /* 执行完就收起：用户要到别处去了，留着这个窗挡在中间没有意义。 */
        Close();
        _host.Bar?.Hide();
    }

    private void ToggleRow(BarGridRow row)
    {
        try
        {
            List<string> items = Bar.Items;
            if (items.Contains(row.Name))
            {
                items.Remove(row.Name);
                row.InBar = false;
                StatusText.Text = BarStrings.GridRemove + "：" + row.Name;
            }
            else
            {
                items.Add(row.Name);
                row.InBar = true;
                StatusText.Text = BarStrings.GridAdd + "：" + row.Name;
            }

            /* 只落盘、**不 RefreshBar**：RefreshBar 会把横条 Hide 掉，
             * 而这个窗开着的时候横条必须一直在（否则用户以为自己的操作把条弄没了）。 */
            SettingsStore.RequestSave(_host.Settings);
        }
        catch (Exception ex)
        {
            CoreLog.Error("网格页改横条条目失败", ex);
            StatusText.Text = BarStrings.GridCannotChange;
        }
    }

    /// <summary>从被点到的那块视觉里找出它属于哪一行。</summary>
    private BarGridRow? RowAt(DependencyObject? source)
    {
        if (source == null) return null;
        try
        {
            var container = ItemsControl.ContainerFromElement(ItemList, source) as ListBoxItem;
            return container?.DataContext as BarGridRow;
        }
        catch (Exception ex)
        {
            CoreLog.Swallow(ex, "网格页命中行");
            return null;
        }
    }

    // ── 行 ──

    /// <summary>
    /// 一行。图标是**懒加载**的：<c>ListBox</c> 虚拟化之后只有真正被摆出来
    /// 的那十几行会读 <see cref="Icon"/>，于是解开 780 个图标这件事被摊到了滚动上，
    /// 打开窗口的那一下不再卡 300ms。
    /// </summary>
    internal sealed class BarGridRow : INotifyPropertyChanged
    {
        private readonly BarEngineItem _item;
        private BitmapSource? _icon;
        private bool _inBar;
        private bool _runnable = true;

        internal BarGridRow(BarEngineItem item, bool inBar, bool hasText, bool unify)
        {
            _item = item;
            _inBar = inBar;
            Unify = unify;
            RefreshRunnable(hasText);
        }

        /// <summary>「统一图标大小」的取值（窗口打开那一刻的快照，见 <see cref="LoadIcon"/>）。</summary>
        internal bool Unify { get; }

        internal BarEngineItem Item => _item;

        public string Name => _item.Name;

        /// <summary>副标题：分类 + 需要文字时的提示。灰着的时候用户要知道"为什么点不动"。</summary>
        public string Subtitle
        {
            get
            {
                string s = _item.IsAction ? BarStrings.ActionsGroup : _item.Category;
                if (!_runnable) s += " · " + BarStrings.GridNeedText;
                return s;
            }
        }

        /// <summary>40px 图标（第一次被真正显示时才解码）。</summary>
        public BitmapSource? Icon => _icon ??= LoadIcon();

        /// <summary>
        /// 网格页也要跟着「统一图标大小」走：同一份图标在横条上裁了透明边、
        /// 在网格页不裁，两个地方会差得很明显（网格页格子更大，更显小）。
        /// </summary>
        private BitmapSource? LoadIcon()
        {
            BitmapSource? icon = BarCatalog.IconFor(_item, 40);
            return Unify ? BarIcons.ContentCropped(icon) : icon;
        }

        /// <summary>在不在横条里。改它会联动右侧那个小圆点。</summary>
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

        /// <summary>右侧标记（在横条里就亮一个圆点）。</summary>
        public string InBarMark => _inBar ? "●" : "";

        /// <summary>现在能不能执行（搜索类要有文字）。</summary>
        internal bool Runnable => _runnable;

        /// <summary>不能执行时整体压暗 —— 比"点了没反应"清楚。</summary>
        public double RowOpacity => _runnable ? 1.0 : 0.45;

        internal void RefreshRunnable(bool hasText)
        {
            bool can = _item.CanRun && (!_item.IsSearch || hasText);
            if (can == _runnable) return;
            _runnable = can;
            Raise(nameof(RowOpacity));
            Raise(nameof(Subtitle));
            Raise(nameof(Runnable));
        }

        /// <summary>名字或别名包含这个子串就算命中（拼音没做，名字里含中文就够了）。</summary>
        internal bool Matches(string query)
        {
            if (query.Length == 0) return true;
            if (_item.Name.Contains(query, StringComparison.OrdinalIgnoreCase)) return true;

            foreach (string alias in _item.Alias)
            {
                if (alias != null && alias.Contains(query, StringComparison.OrdinalIgnoreCase)) return true;
            }
            return _item.Category.Contains(query, StringComparison.OrdinalIgnoreCase);
        }

        public event PropertyChangedEventHandler? PropertyChanged;

        private void Raise(string name) => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
    }
}
