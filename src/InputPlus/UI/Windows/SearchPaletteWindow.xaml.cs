using System.Windows;
using System.Windows.Input;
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
        return new SearchPaletteWindow(all)
        {
            ShowInTaskbar = false,
            WindowStartupLocation = WindowStartupLocation.Manual,
            Left = 120,
            Top = 90,
        };
    }

    /// <summary>打开面板并等用户选择；取消返回 null。</summary>
    public static GlobalHit? Pick(Window? owner, List<GlobalHit> all)
    {
        var window = new SearchPaletteWindow(all) { Owner = owner };
        window.ShowDialog();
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

    private void OnWindowKeyDown(object sender, KeyEventArgs e)
    {
        switch (e.Key)
        {
            case Key.Escape:
                /* 框里有字、焦点也在框里 → 第一次 Esc 交给控件自己清字
                 * （SearchField 的 PreviewKeyDown 会 Clear 并 Handled），再按一次才关窗。
                 * 这里直接 return、**不设 Handled**：隧道还得继续往下走到那个 TextBox。
                 * 写法抄 ActionPickerWindow 的同款守卫。 */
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
