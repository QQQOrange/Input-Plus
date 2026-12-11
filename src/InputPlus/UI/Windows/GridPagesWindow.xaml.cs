using System;
using System.Collections.Generic;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using InputPlus.Core;
using InputPlus.Core.Bar;
using InputPlus.Core.Settings;

namespace InputPlus.UI.Windows;

/// <summary>
/// 「网格页」管理器：有哪些页、哪页是默认（★）、哪个应用用哪页。
///
/// 为什么单独开一个窗而不是塞进「划词搜索」页：这一屏要同时摆
/// 「页列表 + 四个操作按钮」和「绑定列表 + 三个控件」，塞进设置页会把别的分组
/// 挤成一长条（v1.8.8 之前那次"引擎列表被压到只剩几十像素"就是这么来的）。
///
/// 数据全部改**活配置**（<see cref="BarSettings"/> 实例），每次改完立刻落盘 +
/// 刷新横条。没有副本、没有取消回滚 —— 理由写在 XAML 顶部注释里。
/// </summary>
public partial class GridPagesWindow : Window
{
    private readonly AppHost _host;
    private readonly BarSettings _bar;

    /// <summary>填充列表期间挡掉 <c>SelectionChanged</c>（否则每次重建都会触发一次"选页"）。</summary>
    private bool _filling;

    /// <summary>
    /// 正在把配置里的布局值填进五个数字框。
    ///
    /// 必须挡住"填充"触发的提交：<see cref="TextBox.LostFocus"/> 会在焦点转移时
    /// 无条件触发，填值那一刻光标还没进来 —— 不挡的话，打开窗口选一页就等于
    /// 把那一页的布局重写一遍（值虽然相同，但会多一次落盘 + 一次 RefreshBar，
    /// 用户看到的是"刚打开设置，横条闪了一下"）。
    /// </summary>
    private bool _fillingLayout;

    public GridPagesWindow(AppHost host) : this(host, null)
    {
    }

    /// <param name="displayBar">
    /// 只用于**出图取证**（<c>--grid-pages-shot</c> + <c>INPUTPLUS_GRID_SAMPLE=1</c>）：
    /// 传一份带样例数据的副本，让窗口渲染"有页的样子"而不碰活配置。
    /// 正常打开一律传 <c>null</c>，那时编辑的就是活配置。
    ///
    /// 用副本而不是"改活配置再改回来"：启动时会排一次防抖落盘（1.5 秒），
    /// 出图的 <c>Pump(400)</c> 足够让它把样例数据一起写进 settings.json ——
    /// 第一版就是这么把三页假数据落进沙箱的。
    /// </param>
    public GridPagesWindow(AppHost host, BarSettings? displayBar)
    {
        _host = host ?? throw new ArgumentNullException(nameof(host));
        _bar = displayBar ?? host.Settings.Bar ?? new BarSettings();

        InitializeComponent();

        ReloadPages(null);
        ReloadRules();
    }

    // ── 页 ──

    /// <summary>列表里的一行：默认页前面加 ★（与 Quick Achieve 的标记一致）。</summary>
    private sealed class PageRow
    {
        internal PageRow(string name, bool isDefault)
        {
            Name = name;
            Label = (isDefault ? BarStrings.GridPageDefaultMark + " " : "") + name;
        }

        internal string Name { get; }
        internal string Label { get; }

        public override string ToString() => Label;
    }

    /// <summary>重建页列表；<paramref name="select"/> 为 null 时尽量保持当前选中。</summary>
    private void ReloadPages(string? select)
    {
        string? keep = select ?? SelectedPageName();

        var rows = new List<PageRow>();
        foreach (GridPage page in _bar.GridPages)
        {
            if (page == null) continue;
            rows.Add(new PageRow(page.Name, string.Equals(page.Name, _bar.GridDefault, StringComparison.OrdinalIgnoreCase)));
        }

        _filling = true;
        try
        {
            PageList.ItemsSource = null;
            PageList.ItemsSource = rows;

            if (keep != null)
            {
                foreach (PageRow row in rows)
                {
                    if (string.Equals(row.Name, keep, StringComparison.OrdinalIgnoreCase))
                    {
                        PageList.SelectedItem = row;
                        break;
                    }
                }
            }
            if (PageList.SelectedItem == null && rows.Count > 0) PageList.SelectedIndex = 0;
        }
        finally
        {
            _filling = false;
        }

        PageMessage.Text = rows.Count == 0
            ? BarStrings.GridPagesEmpty
            : string.Format(BarStrings.GridPagesDefaultFormat, _bar.GridDefault);

        /* 绑定那边的页下拉跟着页列表走：删掉一页之后，下拉里不能还留着一个
         * 已经不存在的页名 —— 选中它再点"添加"会造出一条永远命中不了的规则。 */
        ReloadBindPages();
        LoadLayout();
    }

    private string? SelectedPageName()
        => PageList.SelectedItem is PageRow row ? row.Name : null;

    private void OnPageSelected(object sender, SelectionChangedEventArgs e)
    {
        if (_filling) return;

        string? name = SelectedPageName();
        if (name == null) return;

        /* 把选中的页名填进输入框：重命名是"改这个框再点重命名"，
         * 比"点重命名之后弹一个输入框"少一步，也不会出现两个输入框
         * （用户不知道该改哪个）—— 主窗口里改热键名用的是同一套做法。 */
        NameBox.Text = name;
        LoadLayout();
    }

    // ── 布局（T03）──

    /// <summary>
    /// 把当前页的五个布局字段填进数字框。没有选中页时清空并禁用 ——
    /// 留着上一页的数字会让人以为"改的是这一页"。
    /// </summary>
    private void LoadLayout()
    {
        GridPage? page = GridPageResolver.Find(_bar, SelectedPageName());

        _fillingLayout = true;
        try
        {
            ColsBox.Text = Text(page?.Cols);
            RowsBox.Text = Text(page?.Rows);
            CellSizeBox.Text = Text(page?.CellSize);
            GapBox.Text = Text(page?.Gap);
            CornerBox.Text = Text(page?.Corner);

            bool enabled = page != null;
            ColsBox.IsEnabled = enabled;
            RowsBox.IsEnabled = enabled;
            CellSizeBox.IsEnabled = enabled;
            GapBox.IsEnabled = enabled;
            CornerBox.IsEnabled = enabled;
            PreviewButton.IsEnabled = enabled;
        }
        finally
        {
            _fillingLayout = false;
        }

        LayoutMessage.Text = page == null
            ? BarStrings.GridPagesNoSelection
            : string.Format(BarStrings.GridLayoutCurrentFormat, page.Name);
    }

    /// <summary>0 显示成空串：让"没设过"看起来就是没设过，而不是一个 0 要用户去猜。</summary>
    private static string Text(int? value)
        => value is > 0 ? value.Value.ToString() : "";

    /// <summary>空串 / 0 / 非法 → 0（= 今天的行为）。负数按 0。</summary>
    private static int Parse(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return 0;
        return int.TryParse(text.Trim(), out int value) && value > 0 ? value : 0;
    }

    private void OnLayoutLostFocus(object sender, RoutedEventArgs e) => CommitLayout();

    /// <summary>回车等于"这一格改完了"（不然要先去点别的控件才落盘，很像没生效）。</summary>
    private void OnLayoutKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.Enter) return;
        e.Handled = true;
        CommitLayout();
    }

    /// <summary>
    /// 把五个数字框写回当前页。
    ///
    /// ## 为什么是 LostFocus / 回车，而不是 <c>ValueChanged</c>
    ///
    /// 这个窗口保存走**活配置**（<see cref="Persist"/> → <c>SettingsStore.RequestSave</c>，
    /// 没有 <c>_draft</c>、没有取消回滚）。数字框如果每敲一个字符就写一次，
    /// 用户输 "12" 的过程中会先落一次 "1" —— 防抖只能把磁盘写合并，配置本身
    /// 已经被改过两次了（预览跟着闪两次）。
    ///
    /// 所以这里只在"这一格编辑结束"（失焦 / 回车）时提交一次。
    /// 整个窗口改成 <c>_draft</c> 是另一件事（那要把页/绑定/默认页三块一起改），
    /// 本包不做。
    /// </summary>
    private void CommitLayout()
    {
        if (_fillingLayout) return;

        GridPage? page = GridPageResolver.Find(_bar, SelectedPageName());
        if (page == null) return;

        int cols = Parse(ColsBox.Text);
        int rows = Parse(RowsBox.Text);
        int cell = Parse(CellSizeBox.Text);
        int gap = Parse(GapBox.Text);
        int corner = Parse(CornerBox.Text);

        if (page.Cols == cols && page.Rows == rows && page.CellSize == cell
            && page.Gap == gap && page.Corner == corner)
        {
            return;
        }

        page.Cols = cols;
        page.Rows = rows;
        page.CellSize = cell;
        page.Gap = gap;
        page.Corner = corner;

        /* 夹一次再回填：用户填 99 列时输入框要当场变成 12，而不是"存了 99，
         * 预览却是 12" —— 那种不一致只能靠肉眼发现。 */
        page.SanitizeLayout();

        _fillingLayout = true;
        try
        {
            ColsBox.Text = Text(page.Cols);
            RowsBox.Text = Text(page.Rows);
            CellSizeBox.Text = Text(page.CellSize);
            GapBox.Text = Text(page.Gap);
            CornerBox.Text = Text(page.Corner);
        }
        finally
        {
            _fillingLayout = false;
        }

        Persist();
        LayoutMessage.Text = string.Format(BarStrings.GridLayoutSavedFormat, page.Name);
    }

    /// <summary>
    /// 「预览」：先提交（不然预览的是上一次的值），再开**同一扇网格页**。
    /// 不另画一遍 —— 理由见 <c>AppHost.ShowGridPagePreview</c> 的注释。
    /// </summary>
    private void OnPreview(object sender, RoutedEventArgs e)
    {
        CommitLayout();

        GridPage? page = GridPageResolver.Find(_bar, SelectedPageName());
        if (page == null) { LayoutMessage.Text = BarStrings.GridPagesNoSelection; return; }

        _host.ShowGridPagePreview(page.Name);
    }

    private void OnAddPage(object sender, RoutedEventArgs e)
    {
        string name = (NameBox.Text ?? "").Trim();
        if (name.Length == 0) { PageMessage.Text = BarStrings.GridPagesNeedName; return; }
        if (GridPageResolver.NameTaken(_bar, name)) { PageMessage.Text = BarStrings.GridPagesNameTaken; return; }

        _bar.GridPages.Add(new GridPage { Name = name });

        /* 第一页自动当默认页：否则"新建完一页，网格页还是旧行为"，
         * 用户会以为新建没生效（网格页要看 GridDefault 有没有值）。 */
        if (string.IsNullOrWhiteSpace(_bar.GridDefault)) _bar.GridDefault = name;

        Persist();
        ReloadPages(name);
        PageMessage.Text = string.Format(BarStrings.GridPagesAddedFormat, name);
    }

    private void OnRenamePage(object sender, RoutedEventArgs e)
    {
        GridPage? page = GridPageResolver.Find(_bar, SelectedPageName());
        if (page == null) { PageMessage.Text = BarStrings.GridPagesNoSelection; return; }

        string name = (NameBox.Text ?? "").Trim();
        if (name.Length == 0) { PageMessage.Text = BarStrings.GridPagesNeedName; return; }
        if (GridPageResolver.NameTaken(_bar, name, page.Name)) { PageMessage.Text = BarStrings.GridPagesNameTaken; return; }

        string old = page.Name;
        if (string.Equals(old, name, StringComparison.Ordinal)) return;

        page.Name = name;

        /* 页名是主键：默认页与按应用绑定都按名字指，改名必须一起搬，
         * 否则"改个名字"等于把默认页和所有绑定都悄悄取消了。 */
        if (string.Equals(_bar.GridDefault, old, StringComparison.OrdinalIgnoreCase)) _bar.GridDefault = name;
        foreach (GridAppRule rule in _bar.GridPerApp)
        {
            if (rule == null) continue;
            if (string.Equals((rule.Page ?? "").Trim(), old, StringComparison.OrdinalIgnoreCase)) rule.Page = name;
        }

        Persist();
        ReloadPages(name);
        ReloadRules();
        PageMessage.Text = string.Format(BarStrings.GridPagesRenamedFormat, name);
    }

    private void OnDeletePage(object sender, RoutedEventArgs e)
    {
        GridPage? page = GridPageResolver.Find(_bar, SelectedPageName());
        if (page == null) { PageMessage.Text = BarStrings.GridPagesNoSelection; return; }

        string name = page.Name;
        _bar.GridPages.Remove(page);

        /* 默认页被删 → 落到剩下的第一页（没有页就清空，网格页退回旧行为）。
         * 指向它的绑定也一起删掉：留着的话下次加载会被 EnsureDefaults 丢掉，
         * 但界面上会先出现一行"→ 已经不存在的页"。 */
        if (string.Equals(_bar.GridDefault, name, StringComparison.OrdinalIgnoreCase))
        {
            _bar.GridDefault = _bar.GridPages.Count > 0 ? _bar.GridPages[0].Name : "";
        }
        for (int i = _bar.GridPerApp.Count - 1; i >= 0; i--)
        {
            GridAppRule? rule = _bar.GridPerApp[i];
            if (rule == null) { _bar.GridPerApp.RemoveAt(i); continue; }
            if (string.Equals((rule.Page ?? "").Trim(), name, StringComparison.OrdinalIgnoreCase)) _bar.GridPerApp.RemoveAt(i);
        }

        Persist();
        ReloadPages(null);
        ReloadRules();
        PageMessage.Text = string.Format(BarStrings.GridPagesDeletedFormat, name);
    }

    private void OnSetDefaultPage(object sender, RoutedEventArgs e)
    {
        GridPage? page = GridPageResolver.Find(_bar, SelectedPageName());
        if (page == null) { PageMessage.Text = BarStrings.GridPagesNoSelection; return; }

        _bar.GridDefault = page.Name;
        Persist();
        ReloadPages(page.Name);
        PageMessage.Text = string.Format(BarStrings.GridPagesDefaultSetFormat, page.Name);
    }

    // ── 按应用选页 ──

    private void ReloadBindPages()
    {
        var names = new List<string>();
        string? keep = BindPageBox.SelectedItem as string;
        foreach (GridPage page in _bar.GridPages)
        {
            if (page != null) names.Add(page.Name);
        }

        BindPageBox.ItemsSource = null;
        BindPageBox.ItemsSource = names;

        int index = -1;
        if (keep != null)
        {
            for (int i = 0; i < names.Count; i++)
            {
                if (string.Equals(names[i], keep, StringComparison.OrdinalIgnoreCase)) { index = i; break; }
            }
        }
        if (index < 0) index = names.Count > 0 ? 0 : -1;
        BindPageBox.SelectedIndex = index;
    }

    /// <summary>重建绑定列表。显示成 <c>chrome.exe → 写作</c>（与 Quick Achieve 的写法一致）。</summary>
    private void ReloadRules()
    {
        var lines = new List<string>();
        foreach (GridAppRule rule in _bar.GridPerApp)
        {
            if (rule == null) continue;
            lines.Add(string.Format(BarStrings.GridPagesAppBoundFormat, rule.App, rule.Page));
        }

        _filling = true;
        try
        {
            RuleList.ItemsSource = null;
            RuleList.ItemsSource = lines;
        }
        finally
        {
            _filling = false;
        }

        if (lines.Count == 0) RuleMessage.Text = BarStrings.GridPagesAppEmpty;
    }

    private void OnBindApp(object sender, RoutedEventArgs e)
    {
        string app = BarAppRules.NormalizeApp(AppBox.Text);
        if (app.Length == 0) { RuleMessage.Text = BarStrings.GridPagesAppNeedApp; return; }

        string? page = BindPageBox.SelectedItem as string;
        if (string.IsNullOrWhiteSpace(page)) { RuleMessage.Text = BarStrings.GridPagesNoSelection; return; }

        /* 同一个应用只留一条：用户"又添加一次"的本意是改绑到另一页，
         * 不是造两条互相抢的规则（两条都命中时按"先配的优先"，
         * 于是看起来像"我改了却没生效"）。 */
        GridAppRule? existing = null;
        foreach (GridAppRule rule in _bar.GridPerApp)
        {
            if (rule == null) continue;
            if (string.Equals((rule.App ?? "").Trim(), app, StringComparison.OrdinalIgnoreCase)) { existing = rule; break; }
        }

        if (existing != null) existing.Page = page!;
        else _bar.GridPerApp.Add(new GridAppRule { App = app, Page = page! });

        Persist();
        ReloadRules();
        RuleMessage.Text = string.Format(BarStrings.GridPagesAppBoundFormat, app, page);
    }

    private void OnUnbindApp(object sender, RoutedEventArgs e)
    {
        int index = RuleList.SelectedIndex;
        if (index < 0 || index >= _bar.GridPerApp.Count) { RuleMessage.Text = BarStrings.GridPagesNoSelection; return; }

        _bar.GridPerApp.RemoveAt(index);
        Persist();
        ReloadRules();
    }

    // ── 落盘 ──

    private void Persist()
    {
        try
        {
            SettingsStore.RequestSave(_host.Settings);
            _host.RefreshBar();
        }
        catch (Exception ex)
        {
            CoreLog.Error("保存网格页配置失败", ex);
        }
    }

    private void OnClose(object sender, RoutedEventArgs e) => Close();

    /// <summary>一行字说清"这一屏填进去了什么"，给 <c>--grid-pages-shot</c> 的日志用。</summary>
    internal string Describe()
    {
        int pages = PageList.Items.Count;
        int rules = RuleList.Items.Count;
        string first = PageList.Items.Count > 0 && PageList.Items[0] is PageRow row ? row.Label : "(无)";

        GridPage? page = GridPageResolver.Find(_bar, SelectedPageName());
        string layout = page == null
            ? "布局=(没选页)"
            : "布局=列" + page.Cols + " 行" + page.Rows + " 格高" + page.CellSize
              + " 间距" + page.Gap + " 圆角" + page.Corner
              + "（0 = 跟今天一样）";

        return "页=" + pages + " 条（首行「" + first + "」）/ 绑定=" + rules + " 条"
               + " / 默认「" + (_bar.GridDefault ?? "") + "」 / " + layout;
    }
}
