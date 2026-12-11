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
/// 「我的页」页签 —— v1.8.12 那一屏的**原样搬家**（竖列表 + 页选择器 + 右键改内容）。
///
/// ## 为什么原样搬而不是跟着重画
///
/// 这一屏是"按页组织横条内容"的唯一入口，用户已经用了一年。v1.8.16 的面板重做
/// 只针对「全部引擎」那一屏（那是新的），把老的这套顺手改一遍等于把两个风险的
/// 后果叠在一起 —— 而 PRD 只要求"加一个页签"，没要求"重做我的页"。
///
/// 唯一的**行为**变化：执行从双击改成**单击**（设计 §7.1，和横条/新面板一致）。
/// 唯一的**结构**变化：分类下拉没有了（新的筛子行位置留给了大类胶囊），
/// 于是这一屏的筛选只剩搜索框 —— 780 条仍然全部可达（红线 5）。
/// </summary>
public partial class BarGridWindow
{
    /// <summary>全部行（动作 + 777 条），只在构造时建一次。</summary>
    private readonly List<BarGridRow> _rows = new();

    /// <summary>当前筛选结果（挂给 <c>ItemList</c> 的就是它）。</summary>
    private readonly List<BarGridRow> _pageView = new();

    /// <summary>
    /// 当前正在编辑的网格页；<c>null</c> = **没建过页**，退回老行为（勾选 = 在横条里）。
    ///
    /// 这里存的是 settings 里那个**实例引用**（不是副本）：网格页开着的时候
    /// 右键加/移条目要立刻写进配置，和 <see cref="BarSettings.Items"/> 的做法一样。
    /// </summary>
    private GridPage? _page;

    /// <summary>这份配置里有没有建过页。页签条、「我的页」那一屏都看它。</summary>
    private bool _hasPages;

    /// <summary>构造期间给 <c>PageBox</c> 赋初值会触发一次 SelectionChanged，用它挡掉。</summary>
    private bool _initializingPages;

    /// <summary>
    /// 初始化页选择器。**没建过页就整块藏起来** —— 老用户不该看到一个
    /// 只有一个选项、又不知道是干什么的下拉框。
    ///
    /// 选哪一页由 <see cref="GridPageResolver.Resolve"/> 决定（按应用绑定 → 默认页），
    /// 但"为什么选了这一页"要在旁边说清楚：用户切到别的窗口再点 ≡ 时，
    /// 页变了而没有任何说明的话，看起来就像"我的设置丢了"。
    /// </summary>
    private void InitPages()
    {
        _hasPages = GridPageResolver.HasPages(Bar);
        if (!_hasPages)
        {
            _page = null;
            PageBar.Visibility = Visibility.Collapsed;
            return;
        }

        string app = BarAppRules.CurrentAppName();

        /* 调用方指定了页（设置页的「预览」）就**只认那一页**：
         * 预览的是"我刚调好的这一页"，被按应用绑定顶掉就成了预览另一个东西。 */
        GridPage? wanted = GridPageResolver.Find(Bar, _launch.Page);
        _page = wanted ?? GridPageResolver.Resolve(Bar, app);

        GridAppRule? rule = wanted == null && app.Length > 0 && Bar.GridPerApp is { Count: > 0 }
            ? AppPattern.Choose(Bar.GridPerApp, r => r.App, BarAppRules.NormalizeApp(app))
            : null;

        var names = new List<string>();
        foreach (GridPage page in Bar.GridPages)
        {
            if (page != null) names.Add(page.Name);
        }

        _initializingPages = true;
        try
        {
            PageBox.ItemsSource = names;
            PageBox.SelectedItem = _page?.Name;
        }
        finally
        {
            _initializingPages = false;
        }

        bool bound = rule != null && _page != null &&
                     string.Equals(rule.Page, _page.Name, StringComparison.OrdinalIgnoreCase);
        PageHint.Text = bound
            ? string.Format(BarStrings.GridPageBoundFormat, rule!.App)
            : (string.Equals(_page?.Name, Bar.GridDefault, StringComparison.OrdinalIgnoreCase)
                ? BarStrings.GridPageIsDefault
                : "");
    }

    private void OnPageChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_initializingPages) return;

        GridPage? page = GridPageResolver.Find(Bar, PageBox.SelectedItem as string);
        if (page == null) return;

        _page = page;
        RefreshMembership();
        ApplyFilter();

        StatusText.Text = string.Format(BarStrings.GridPageSwitchedFormat, page.Name);

        /* 切换页不改配置（只是"我现在看哪一页"），所以**不落盘** —— 落盘会把
         * "临时看一眼别的页"变成永久的默认页，用户下次开窗就找不回原来那页了。 */
        PageHint.Text = string.Equals(page.Name, Bar.GridDefault, StringComparison.OrdinalIgnoreCase)
            ? BarStrings.GridPageIsDefault
            : "";
    }

    /// <summary>
    /// 一行字说清"页切换器现在是什么状态"，给 <c>--bar-grid-shot</c> 的日志用。
    ///
    /// 为什么要这个：出图只是 PNG，肉眼之外没有证据 —— 而"页条到底显示了没 / 选中的是
    /// 哪一页 / 为什么是这一页"恰恰是这一版最容易写错的三件事。写进日志，复核的人
    /// 不用看图也知道结构对不对。<b>签名保持 v1.8.12 的样子</b>（`DescribePanel` 转调它）。
    /// </summary>
    internal string DescribePages()
    {
        if (!_hasPages) return "页条=隐藏（没建过页，沿用横条那份）";

        int count = PageBox.Items.Count;
        string selected = PageBox.SelectedItem as string ?? "(无)";
        return "页条=显示 / 共 " + count + " 页 / 选中「" + selected + "」/ 说明「" + (PageHint.Text ?? "") + "」"
               + " / 窗口里有 " + _rows.Count + " 行";
    }

    /// <summary>按当前页刷新每一行的"在不在里面"（判 token，见 <see cref="BarGridRow.Token"/>）。</summary>
    private void RefreshMembership()
    {
        List<string>? names = _page?.Items ?? Bar.Items;
        foreach (BarGridRow row in _rows)
        {
            row.InBar = names != null && names.Contains(row.Token);
        }
    }

    private void BuildRows()
    {
        List<string>? names = _page?.Items ?? Bar.Items;
        /* 源换成 VisibleEngines（T04c）：自建引擎与直达条目不在引擎目录里，
         * 不换的话"我的页"里永远加不进用户自己建的格子。 */
        foreach (BarEngineItem item in BarEntries.VisibleEngines(Bar))
        {
            if (BarCatalog.IsSeparator(item)) continue;
            _rows.Add(new BarGridRow(item, names != null && names.Contains(BarEntries.TokenOf(item)), HasText, Bar.UnifyIcons));
        }
    }

    /// <summary>当前是否有文字（决定搜索类能不能执行）。</summary>
    private bool HasText => !string.IsNullOrWhiteSpace(_text);

    /// <summary>
    /// 「我的页」列表的筛选。只剩搜索词一个维度（分类下拉随面板重做去掉，见类注释）；
    /// 匹配口径与「全部引擎」完全一致（同一个 <c>Matches</c> 三段）。
    /// </summary>
    private void ApplyFilter()
    {
        string query = (SearchBox.Text ?? "").Trim();

        _pageView.Clear();
        foreach (BarGridRow row in _rows)
        {
            if (query.Length > 0 && !row.Matches(query)) continue;
            row.RefreshRunnable(HasText);
            _pageView.Add(row);
        }

        ItemList.ItemsSource = null;
        ItemList.ItemsSource = _pageView;

        /* 只有「我的页」这一屏才由这里写状态栏 —— 「全部引擎」那一屏的统计
         * 由 ApplyPanelFilter 写，两边都写会互相盖掉（第一次出现时就是"切页后
         * 底栏统计变成另外一个数字"）。 */
        if (_tab != PanelTab.Pages) return;
        StatusText.Text = BarStrings.GridCountPrefix + _pageView.Count + BarStrings.GridCountSuffix +
                          (query.Length > 0 ? string.Format(BarStrings.GridFilteredFormat, query) : "");
    }

    // ── 控件事件 ──

    /// <summary>右键：加入 / 移出本页（没建页时改横条）。立即落盘（这是配置改动，不是临时状态）。</summary>
    private void OnRowRightClick(object sender, MouseButtonEventArgs e)
    {
        BarGridRow? row = RowAt(e.OriginalSource as DependencyObject);
        if (row == null) return;
        e.Handled = true;
        ToggleRow(row);
    }

    /// <summary>单击：直接执行（v1.8.16 的行为变化，见设计 §7.1）。</summary>
    private void OnRowLeftUp(object sender, MouseButtonEventArgs e)
    {
        BarGridRow? row = RowAt(e.OriginalSource as DependencyObject);
        if (row == null) return;
        e.Handled = true;
        ExecuteRow(row);
    }

    /// <summary>搜索类在没有文字时不允许执行（灰着，点了给一句话）。</summary>
    private void ExecuteRow(BarGridRow row)
    {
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
        RememberPick(row.Name);
        Close();
        _host.Bar?.Hide();
    }

    private void ToggleRow(BarGridRow row)
    {
        try
        {
            /* 页模式改的是**这一页**的内容；没建页时还是老行为（改横条那份）。
             * 两套内容互不影响 —— 用户在「写作」页里加个引擎，横条不该跟着变。 */
            List<string>? items = _page?.Items ?? Bar.Items;
            if (items == null) return;

            bool inPage = _page != null;
            if (items.Contains(row.Token))
            {
                items.Remove(row.Token);
                row.InBar = false;
                StatusText.Text = (inPage ? BarStrings.GridRemoveFromPage : BarStrings.GridRemove) + "：" + row.Name;
            }
            else
            {
                items.Add(row.Token);
                row.InBar = true;
                StatusText.Text = (inPage ? BarStrings.GridAddToPage : BarStrings.GridAdd) + "：" + row.Name;
            }

            /* 只落盘、**不 RefreshBar**：RefreshBar 会把横条 Hide 掉，
             * 而这个窗开着的时候横条必须一直在（否则用户以为自己的操作把条弄没了）。 */
            SettingsStore.RequestSave(_host.Settings);

            /* 面板那一屏的"在横条里"也跟着走一遍：没建页时两屏改的是同一份
             * <see cref="BarSettings.Items"/>，不刷就会出现"这一屏打了点、那一屏还是空白"。 */
            RefreshPanelMembership();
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

        /// <summary>这一格在配置里的身份（内置 = 名字、自建 = <c>c:slug</c>、直达 = <c>g:xxxx</c>）。</summary>
        internal string Token => BarEntries.TokenOf(_item);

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
