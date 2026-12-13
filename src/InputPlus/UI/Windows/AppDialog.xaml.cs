using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using InputPlus.Core.Localization;
using InputPlus.UI.Theme;

namespace InputPlus.UI.Windows;

/// <summary>对话框的语气。决定图标、颜色和默认按钮。</summary>
public enum DialogKind
{
    Info,
    Success,
    Warn,
    Question,
    Error,
}

/// <summary>
/// 统一的提示 / 确认对话框，替代系统 MessageBox。
///
/// 全仓原来有 17 处 <c>MessageBox.Show</c>：外壳永远是系统配色，和深色界面是两套观感；
/// 按钮文字也被系统语言决定，和界面里其它按钮的措辞对不上。
/// 这里只换外观与措辞，**语义完全一样**：<see cref="Show"/> 用 ShowDialog 模态，
/// 同样阻塞调用方、同样返回"用户是否确认"，所以调用点可以逐行平移。
///
/// 用法：
/// <code>
/// AppDialog.Info(this, "一项都没勾，没什么可导出的。", "导出配置");
/// if (!AppDialog.Confirm(this, "确定要继续吗？", "明文导出", DialogKind.Warn)) return;
/// </code>
/// </summary>
public partial class AppDialog : Window
{
    private bool _accepted;

    /// <summary>
    /// 用户是不是**真的点了次按钮**（<see cref="CancelButton"/> 的 Click）。
    ///
    /// 为什么不能用 <see cref="_accepted"/> 反推：标题栏 ×、Alt+F4、Esc 关掉对话框时
    /// <c>ShowDialog</c> 正常返回，<c>_accepted</c> 天然还是 false —— 那和"点了次按钮"
    /// 是**同一状态**，分不开。要判断"用户明确选择了次按钮这个动作"，只能记 Click 这个事实。
    /// 见 <see cref="ConfirmSecondary"/>。
    /// </summary>
    private bool _cancelClicked;

    private AppDialog()
    {
        InitializeComponent();

        /* 标题栏跟随主题。
         * 注意：Create() 里那次 Apply 是在 Show 之前调的，那时 HWND 还没建，
         * 等于什么都没做 —— 必须在 SourceInitialized 之后再调一次。 */
        Theme.WindowChrome.AttachTo(this);
    }

    /// <summary>弹一个只有一个按钮的提示，返回时用户已经读过。</summary>
    public static void Info(DependencyObject? owner, string text, string title,
        DialogKind kind = DialogKind.Info, string? okText = null)
    {
        Show(owner, text, title, kind, showCancel: false, okText, null);
    }

    /// <summary>成功类提示（绿勾）。</summary>
    public static void Success(DependencyObject? owner, string text, string title)
        => Info(owner, text, title, DialogKind.Success);

    /// <summary>警告类提示（黄色感叹号），只有一个按钮。</summary>
    public static void Warn(DependencyObject? owner, string text, string title)
        => Info(owner, text, title, DialogKind.Warn);

    /// <summary>错误类提示（红色），只有一个按钮。</summary>
    public static void Error(DependencyObject? owner, string text, string title)
        => Info(owner, text, title, DialogKind.Error);

    /// <summary>
    /// 确认框：返回 true 表示用户点了确定。
    /// 和 <c>MessageBox.Show(...) == MessageBoxResult.OK</c> 完全等价。
    /// </summary>
    public static bool Confirm(DependencyObject? owner, string text, string title,
        DialogKind kind = DialogKind.Question, string? okText = null, string? cancelText = null)
        => Show(owner, text, title, kind, showCancel: true, okText, cancelText);

    /// <summary>危险操作的确认（确定按钮走红色）。</summary>
    public static bool ConfirmDanger(DependencyObject? owner, string text, string title,
        string? okText = null)
        => Show(owner, text, title, DialogKind.Warn, showCancel: true, okText, null);

    /// <summary>
    /// 次按钮才是危险动作的确认框：返回 true 表示用户**真的点了次按钮**。
    ///
    /// 用在"要不要中断一件正在干的事"这种问法上：主按钮是安全的那个（继续干），
    /// 次按钮是破坏性的那个（中断它）。
    ///
    /// ## 关闭 = 什么都没确认 = false
    ///
    /// 点标题栏 ×、Alt+F4、按 Esc，<c>ShowDialog</c> 都正常返回。这些动作
    /// **都不等于"用户选择了次按钮"** —— 一个没做选择的人，对"要不要中断
    /// 正在重建的索引"这种问题，只能按最保守的答案处理：别中断。
    /// 所以这里判的是"有没有真的点过次按钮"（<see cref="_cancelClicked"/>），
    /// 而不是"确认框是不是被确认了"（<see cref="_accepted"/> 在 × 关闭时也是 false，
    /// 反推会把 × 变成"放行" —— v1.9.8 就是这么埋下一个坑的）。
    ///
    /// ## Esc 归主按钮
    ///
    /// <c>escChoosesOk: true</c> 把 <c>IsCancel</c> 从次按钮挪到主按钮：
    /// Esc 和回车都落在同一个安全答案上，误触方向永远是"别中断"。
    /// </summary>
    public static bool ConfirmSecondary(DependencyObject? owner, string text, string title,
        DialogKind kind = DialogKind.Question, string? okText = null, string? cancelText = null,
        bool cancelIsDanger = true)
    {
        var app = Application.Current;
        if (app == null)
        {
            // 没有 WPF 应用（自检 / 命令行路径）：没法问人，按"没确认次按钮"处理
            Core.CoreLog.Warn($"无界面环境，跳过确认框「{title}」：{text}");
            return false;
        }

        if (!app.Dispatcher.CheckAccess())
        {
            bool result = false;
            app.Dispatcher.Invoke(() => result = ConfirmSecondary(
                owner, text, title, kind, okText, cancelText, cancelIsDanger));
            return result;
        }

        var dlg = Build(owner, text, title, kind, showCancel: true, okText, cancelText,
            dangerCancel: cancelIsDanger, escChoosesOk: true);
        dlg.ShowDialog();
        return dlg._cancelClicked;
    }

    /// <summary>真正的实现。返回用户是否点了确定。</summary>
    public static bool Show(DependencyObject? owner, string text, string title,
        DialogKind kind, bool showCancel, string? okText, string? cancelText,
        bool dangerCancel = false, bool escChoosesOk = false)
    {
        var app = Application.Current;
        if (app == null)
        {
            // 没有 WPF 应用（自检 / 命令行路径）：不做交互，按"用户没确认"处理
            Core.CoreLog.Warn($"无界面环境，跳过对话框「{title}」：{text}");
            return false;
        }

        // 非界面线程调用（后台任务想弹窗）：转交给界面线程，避免跨线程崩溃
        if (!app.Dispatcher.CheckAccess())
        {
            bool result = false;
            app.Dispatcher.Invoke(() =>
                result = Show(owner, text, title, kind, showCancel, okText, cancelText,
                    dangerCancel, escChoosesOk));
            return result;
        }

        var dlg = Build(owner, text, title, kind, showCancel, okText, cancelText,
            dangerCancel, escChoosesOk);
        dlg.ShowDialog();
        return dlg._accepted;
    }

    /// <summary>
    /// 造一个和真实对话框**完全一样**的实例，但不显示。
    ///
    /// 只给 <c>--render</c> 用：ShowDialog 是模态阻塞的，出图流程会卡在那里；
    /// 拿到实例后由调用方自己摆位置、Show、RenderTargetBitmap、Close。
    /// 位置必须让调用方设成屏幕外（见 RenderTools），否则出图时会在桌面上弹窗。
    /// </summary>
    internal static AppDialog CreateForRender(DependencyObject? owner, string text, string title,
        DialogKind kind, bool showCancel, string? okText, string? cancelText,
        bool dangerCancel = false, bool escChoosesOk = false)
        => Build(owner, text, title, kind, showCancel, okText, cancelText,
            dangerCancel, escChoosesOk);

    /// <summary>建对话框（不显示）：定位、语气、主题外壳都在这里定。</summary>
    private static AppDialog Build(DependencyObject? owner, string text, string title,
        DialogKind kind, bool showCancel, string? okText, string? cancelText,
        bool dangerCancel = false, bool escChoosesOk = false)
    {
        var dlg = new AppDialog
        {
            Title = title,
        };

        var win = ResolveOwner(owner);
        if (win != null && win.IsVisible)
        {
            dlg.Owner = win;
            dlg.WindowStartupLocation = WindowStartupLocation.CenterOwner;
        }
        else
        {
            dlg.WindowStartupLocation = WindowStartupLocation.CenterScreen;
        }

        dlg.ApplyKind(kind, text, title, showCancel, okText, cancelText, dangerCancel, escChoosesOk);

        try
        {
            WindowChrome.Apply(dlg, IsDark(), WindowChrome.BackdropType.None);
        }
        catch
        {
            // 云母/圆角只是观感，失败不影响功能
        }

        return dlg;
    }

    private void ApplyKind(DialogKind kind, string text, string title,
        bool showCancel, string? okText, string? cancelText,
        bool dangerCancel = false, bool escChoosesOk = false)
    {
        /* 对话框是**显示出口**，翻译就放在这里 —— 全仓 60 多处调用点照旧写中文，
         * 不用每处再包一层 Loc.T。查不到译文时原样返回，所以拼出来的句子
         * （"没能打开网址：xxx"）最坏情况也就是保持中文，不会露出 key。 */
        TitleText.Text = Loc.T(title);
        BodyText.Text = Loc.T(text);

        (string glyph, string brushKey, string ok) = kind switch
        {
            DialogKind.Success => ("\uE73E", "Brush.Success", "知道了"),
            DialogKind.Warn => ("\uE7BA", "Brush.Warning", "知道了"),
            DialogKind.Question => ("\uE9CE", "Brush.Accent", "确定"),
            DialogKind.Error => ("\uEA39", "Brush.Danger", "知道了"),
            _ => ("\uE946", "Brush.Accent", "知道了"),
        };

        IconText.Text = glyph;
        if (TryBrush(brushKey) is { } brush) IconText.Foreground = brush;

        OkButton.Content = okText ?? Loc.T(ok);
        CancelButton.Content = cancelText ?? Loc.T("取消");
        CancelButton.Visibility = showCancel ? Visibility.Visible : Visibility.Collapsed;

        // 危险类操作把确定按钮改成红色，和界面里的删除按钮一致
        if (kind == DialogKind.Warn && showCancel && TryStyle("Button.Danger") is { } danger)
            OkButton.Style = danger;

        /* 次按钮才是危险动作（v1.9.9，「重建索引期间退出」那种问法）。
         *
         * 和上面那条**互相独立**：那条是"确定按钮危险"，这条是"次按钮危险"。
         * 一条 kind==Warn 的判断里塞两个意思，就会出现"要么都不红、要么都红"。
         * 红在哪颗按钮上，取决于**这个动作破坏的是什么**，不取决于语气图标。 */
        if (dangerCancel && TryStyle("Button.Danger") is { } dangerCancelStyle)
            CancelButton.Style = dangerCancelStyle;

        /* Esc / Alt+方向键那一支归主按钮（v1.9.9）。
         *
         * XAML 里 CancelButton 是 IsCancel="True"：默认按 Esc ＝ 点次按钮。
         * 对"要不要中断正在跑的一轮索引"这种问法，Esc 必须落在安全答案上 ——
         * 而安全答案恰好是主按钮「继续重建」。
         * OkButton.IsDefault 保持 true 不动：回车也落在同一颗按钮上。 */
        if (escChoosesOk)
        {
            CancelButton.IsCancel = false;
            OkButton.IsCancel = true;
        }
    }

    private static Brush? TryBrush(string key)
        => Application.Current?.TryFindResource(key) as Brush;

    private static Style? TryStyle(string key)
        => Application.Current?.TryFindResource(key) as Style;

    /// <summary>
    /// 现在该不该按深色画这个对话框。
    ///
    /// ★ 2026-12-13：这行以前是 <c>Current == Mode.Dark</c>，把
    /// 「跟随系统 + 系统暗色」判成白天 —— 而 <see cref="ThemeManager.IsDarkNow"/> 的
    /// 文档里已经明写"任何该不该按深色画的地方都必须问这一行，不许直接写
    /// Current == Mode.Dark"。这里是漏改的那一处。
    ///
    /// 影响面：`WindowChrome.Apply(dlg, IsDark(), …)` 决定标题栏与那几颗窗口按钮的
    /// 前景色。判错方向时，**暗色系统上整个对话框的标题栏按钮几乎看不见**
    /// （浅色字画在浅色标题栏上），而全项目有六十多个地方弹 AppDialog。
    /// </summary>
    private static bool IsDark()
        => ThemeManager.IsDarkNow;

    /// <summary>把"任意元素"解析成可当 Owner 的窗口。</summary>
    private static Window? ResolveOwner(DependencyObject? owner) => owner switch
    {
        null => Application.Current?.MainWindow is { IsVisible: true } mw ? mw : null,
        Window w => w,
        FrameworkElement fe => Window.GetWindow(fe),
        _ => Application.Current?.MainWindow,
    };

    private void OnOk(object sender, RoutedEventArgs e)
    {
        _accepted = true;
        Close();
    }

    private void OnCancel(object sender, RoutedEventArgs e)
    {
        /* 先记"真的点过次按钮"，再关。
         * 顺序不影响结果（Close 之后同一线程还能改字段），但先记更清楚：
         * 这个字段的全部意义就是区分"点过"和"被 × / Esc 关掉"。 */
        _cancelClicked = true;
        _accepted = false;
        Close();
    }
}
