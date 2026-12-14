using System.Windows;
using System.Windows.Input;
using System.Windows.Threading;
using InputPlus.Core;
using InputPlus.Core.Search;
using InputPlus.UI.Controls;

namespace InputPlus.UI.Windows;

/// <summary>
/// 全局搜索面板（Ctrl+K）。
///
/// 设计取舍：
///   · 只做**导航**，不执行动作 —— 搜索框里回车就"打开程序"太容易误触；
///   · 空查询时列出页面和前几条别名，直接回车就是"打开上次想看的地方"；
///   · 全部键盘可操作：↑↓ 选择、Enter 打开、Esc 关闭。
/// </summary>
public partial class SearchPaletteWindow : Window
{
    private readonly List<GlobalHit> _all;
    private List<GlobalHit> _view = new();

    /* 会话级记忆：再打开时接着上次的搜索词，空查询时把上次打开的结果放最前。
     * 不写进配置 —— 这是"手的记忆"，不是需要同步的设置。 */
    private static string _lastQuery = "";
    private static GlobalHit? _lastPick;

    /// <summary>用户选中的结果；取消则为 null。</summary>
    public GlobalHit? Selected { get; private set; }

    /// <summary>
    /// 失活时要不要自己关掉。
    ///
    /// 常开：这就是用户要的"点别处就退出"。离屏出图时关掉（<see cref="ForRender"/>）——
    /// 出图脚本 `Show()` 之后要 Pump 260ms 再 `Save`，这期间任何一次失活都会把窗口关掉，
    /// 截出来就是一张空白 PNG。
    /// </summary>
    private bool _autoClose = true;

    private SearchPaletteWindow(List<GlobalHit> all)
    {
        InitializeComponent();
        PreviewKeyDown += OnWindowKeyDown;

        _all = all;
        HintText.Text = Loc.T("↑↓ 选择 · Enter 打开 · Esc 关闭");

        /* 分类：第 0 项「全部」= 与加分类之前逐条一致（用户不看分类时零变化）；
         * 其余只列**数据里真有的**种类，顺序按 GlobalSearch.KindOrder。
         * Label 是译文、Tag 是中文原文 —— 拿译文当 Tag 会在英文界面下失配（尤其 Qbar）。 */
        var categories = new List<SearchCategory> { new(Loc.T("全部"), GlobalSearch.AllKinds) };
        foreach (string kind in GlobalSearch.KindsOf(all))
            categories.Add(new SearchCategory(Loc.T(kind), kind));
        QueryField.SetCategories(categories.ToArray());   // 装填期不发事件

        SourceInitialized += (_, _) => Theme.WindowChrome.AttachTo(this);

        /* 点面板以外的地方就退出。
         *
         * 必须挂 `Deactivated`（而不是自己算鼠标坐标）：面板是居中浮层，
         * "外面"包括主窗口、别的程序、任务栏、以及另一个显示器 —— 算坐标永远算不全。
         * `Deactivated` 是 Windows 已经算好的那个答案。
         *
         * 唯一要放过的是"框里的分类下拉正展开"：下拉是独立弹层，少数系统上会让宿主失活，
         * 不放过的话用户一点分类整个面板就没了。 */
        Deactivated += OnPaletteDeactivated;

        Loaded += (_, _) =>
        {
            /* SearchText 的 setter 是"程序化写入"：SearchField 内部用 _syncing 挡住了
             * TextChanged → SearchChanged，所以下面显式 Refresh 一次。
             * 焦点/全选交给 FocusInput（它内部 Focus + Keyboard.Focus + SelectAll）。 */
            QueryField.SearchText = _lastQuery;
            QueryField.FocusInput();
            Refresh(QueryField.SearchText);
        };
    }

    /// <summary>
    /// 出图用：拿一份现成结果直接摆出来（不走 ShowDialog），截完立刻关。
    /// 面板是模态浮层，页面截图里永远没有它，但它现在是"整个软件都搜得到"的入口。
    /// </summary>
    internal static SearchPaletteWindow ForRender(List<GlobalHit> all, string query)
    {
        _lastQuery = query;
        var window = new SearchPaletteWindow(all)
        {
            ShowInTaskbar = false,
            WindowStartupLocation = WindowStartupLocation.Manual,
            Left = 120,
            Top = 90,
        };

        /* 出图期间**不许自己关**：脚本 Show 之后 Pump 260ms 才 Save，
         * 这期间失活一次就截成空白图。 */
        window._autoClose = false;
        return window;
    }

    /// <summary>打开面板并等用户选择；取消返回 null。</summary>
    public static GlobalHit? Pick(Window? owner, List<GlobalHit> all)
    {
        var window = new SearchPaletteWindow(all) { Owner = owner };

        /* 以前是 `ShowDialog()`。改成 `Show()` + 嵌套消息泵，原因是**模态会禁用主窗口**：
         * 用户点主窗口的任何地方都不产生"失活"，于是"点别处就退出"这条要求根本没法实现
         * （点了只会"没反应"，面板还立在那儿）。非模态之后主窗口照常收鼠标，
         * 面板随即失活 → <see cref="OnPaletteDeactivated"/> 关掉自己 —— 用户看到的正是他要的效果。
         *
         * 等结果的方式仍然是"压一层 Dispatcher 帧"（`ShowDialog` 内部做的就是这件事），
         * 所以调用方 `MainWindow.OpenSearchPalette` 拿返回值的写法一个字都不用改。 */
        window.Show();
        var frame = new DispatcherFrame();
        window.Closed += (_, _) => frame.Continue = false;

        try
        {
            Dispatcher.PushFrame(frame);
        }
        finally
        {
            /* 兜底：帧退出时窗口若还立着（Close 被谁拦了），这里补一刀，避免留下孤儿窗口。 */
            if (window.IsVisible) window.Close();
        }

        return window.Selected;
    }

    private void Refresh(string query)
    {
        /* 分类先筛、再打分、最后取前 40 —— 所以"分类"限定的是范围，
         * 不是"全局结果里再挑"。空查询时分类同样生效（选了「别名」第一屏就是别名）。 */
        _view = GlobalSearch.Query(_all, query, QueryField.SelectedTag ?? GlobalSearch.AllKinds);

        /* 空查询时把"上次打开的那条"提到最前 —— 常见动作是来回看同一处。 */
        if (query.Length == 0 && _lastPick != null)
        {
            int index = _view.FindIndex(h => h.Kind == _lastPick.Kind && h.Title == _lastPick.Title);
            if (index > 0)
            {
                var hit = _view[index];
                _view.RemoveAt(index);
                _view.Insert(0, hit);
            }
        }

        ResultList.ItemsSource = _view;

        if (_view.Count > 0) ResultList.SelectedIndex = 0;

        HintText.Text = _view.Count == 0
            ? Loc.T("没有匹配的结果：换个词试试，或者直接打开对应的页面找。")
            : Loc.F("↑↓ 选择 · Enter 打开 · Esc 关闭 · 命中 {0} 条", _view.Count);
    }

    private void OnQueryChanged(object sender, RoutedEventArgs e) => Refresh(QueryField.SearchText);

    /// <summary>✕ 按钮：与 Esc 同一个出口（都只是 `Close()`，取消 = `Selected` 保持 null）。</summary>
    private void OnCloseClick(object sender, RoutedEventArgs e) => Close();

    /// <summary>
    /// 面板失活了（用户点了主窗口 / 别的程序 / 任务栏 / 另一块屏）→ 自己退出去。
    ///
    /// 三个放过条件写在 <see cref="CloseIfStillInactive"/> 里。这里**延后**到这一次
    /// 输入事件处理完再看，不能当场判：分类下拉是"失活之后才真正展开"的弹层，
    /// 立刻就关会把"用户点分类"误判成"用户点走了"——那是最容易被抱怨的坏毛病。
    /// </summary>
    private void OnPaletteDeactivated(object? sender, EventArgs e)
    {
        if (!_autoClose) return;
        Dispatcher.BeginInvoke(new Action(CloseIfStillInactive), DispatcherPriority.Input);
    }

    /// <summary>延后复查：真的走开了才关。三条放过条件，每条都对应一种"被误判成走了"。</summary>
    private void CloseIfStillInactive()
    {
        if (!_autoClose) return;                   // 出图模式
        if (!IsVisible) return;                    // 已经在关了
        if (IsActive) return;                      // 又回来了（下拉把焦点还给我们、或者用户点回了面板）
        if (QueryField.IsCategoryDropDownOpen) return;   // 用户刚点开分类下拉

        Close();
    }

    private void OnWindowKeyDown(object sender, KeyEventArgs e)
    {
        switch (e.Key)
        {
            case Key.Escape:
                /* 框里有字、焦点也在框里 → 第一次 Esc 交给控件自己清字
                 * （SearchField 的 PreviewKeyDown 会 Clear 并 Handled），再按一次才关窗。
                 * 这里直接 return、**不设 Handled**：隧道还得继续往下走到那个 TextBox。
                 * 判据是"框里有字 **且** 焦点在框里"两条同时成立 —— 只判其中一条，
                 * 焦点在列表上却因为框里有字而不关窗，Esc 就成了死键。 */
                if (QueryField.SearchText.Length > 0 && QueryField.IsKeyboardFocusWithin) return;

                Close();
                e.Handled = true;
                break;

            case Key.Enter:
                Accept();
                e.Handled = true;
                break;

            case Key.Down:
                Move(1);
                e.Handled = true;
                break;

            case Key.Up:
                Move(-1);
                e.Handled = true;
                break;
        }
    }

    private void Move(int step)
    {
        if (_view.Count == 0) return;

        int index = ResultList.SelectedIndex + step;
        if (index < 0) index = _view.Count - 1;
        if (index >= _view.Count) index = 0;

        ResultList.SelectedIndex = index;
        ResultList.ScrollIntoView(ResultList.SelectedItem);
    }

    private void Accept()
    {
        if (ResultList.SelectedItem is not GlobalHit hit) return;

        Selected = hit;
        _lastQuery = QueryField.SearchText;
        _lastPick = hit;
        Close();
    }

    private void OnResultDoubleClick(object sender, MouseButtonEventArgs e) => Accept();
}
