using System;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using InputPlus.Core;
using InputPlus.Core.Bar;

namespace InputPlus.UI.Windows;

/// <summary>
/// 智能直达的编辑窗（P0-4）：把"程序 / 网址 / 文件"三选一的目标 + 名字/备注/关键字
/// 收成一条 <see cref="GoEntry"/>。
///
/// <h3>为什么是模态窗（ShowDialog）</h3>
/// 它只产出"一条数据"，没有"边改边看"的必要 —— 与 <see cref="IconEditorWindow"/>
/// 那种"要一边调一边看横条"的场景不同，这里点「确定」才该有结果。
///
/// <h3>为什么校验必须和 BarGo 用同一把尺子</h3>
/// 界面上放行、点下去才说"目标不存在 / 不是网址"，等于让用户用一次失败来发现填错。
/// 所以：网址合法性走 <see cref="BarGo.LooksLikeUrl"/>，探测走 <see cref="BarGo.ProbeOf"/>，
/// 一条判据都没有在这里另写。
///
/// <h3>Id 不让用户填</h3>
/// 走 <see cref="BarEntries.NewGoId"/>（形如 <c>g:1a2b3c4d</c>）。用户永远看不到这个值，
/// 手填只会撞号或写错前缀，而写错前缀的后果是"横条上那一格消失"。
/// </summary>
public partial class GoEntryEditorWindow : Window
{
    /// <summary>新建时生成 id 要用它避重（编辑时原 id 原样带回去）。</summary>
    private readonly BarSettings _bar;

    /// <summary>正在编辑的那条（null = 新建）。</summary>
    private readonly GoEntry? _existing;

    /// <summary>这条的 id：编辑时沿用，新建时现生成一次（关窗前不再变）。</summary>
    private readonly string _id = "";

    /// <summary>当前类型（<c>app</c> / <c>url</c> / <c>file</c>），切换表单时用它承接输入。</summary>
    private string _type = "url";

    /// <summary>初始化期间 <c>Checked</c> 会触发一次，别把那一刻当用户操作。</summary>
    private bool _loading = true;

    /// <summary>用户点「确定」后的结果；取消 / 关窗为 null。</summary>
    public GoEntry? Result { get; private set; }

    /// <param name="bar">用来生成不撞号的 id（<see cref="BarEntries.NewGoId"/>）。</param>
    /// <param name="existing">要编辑的条目；null = 新建。</param>
    public GoEntryEditorWindow(BarSettings bar, GoEntry? existing = null)
    {
        _bar = bar ?? throw new ArgumentNullException(nameof(bar));
        _existing = existing;

        InitializeComponent();

        Theme.WindowChrome.AttachTo(this);

        Title = existing == null ? BarStrings.GoEditorTitleNew : BarStrings.GoEditorTitleEdit;
        HeaderText.Text = Title;

        /* 编辑时沿用原 id（改名字/改目标都不该换 id —— 换了 Items 里那串 token 就指向不存在的东西）；
         * 新建时现生成一个。 */
        string existingId = (existing?.Id ?? "").Trim();
        _id = existingId.Length > 0 ? existingId : BarEntries.NewGoId(_bar);

        _type = GoEntry.NormalizeType(existing?.Type);

        /* 回填。目标按类型分别写进对应的框（不共用一格）：用户切类型再切回来，
         * 原来那份还在，不会被另一格的内容顶掉。 */
        if (existing != null)
        {
            NameBox.Text = existing.Name ?? "";
            NoteBox.Text = existing.Note ?? "";
            KeywordsBox.Text = existing.Keywords ?? "";

            string target = (existing.Target ?? "").Trim();
            switch (_type)
            {
                case "app": AppBox.Text = target; break;
                case "file": FileBox.Text = target; break;
                default: UrlBox.Text = target; break;
            }
        }

        SyncTypeRadios();

        _loading = false;

        SyncPanels();
        UpdateNameHint();
        RefreshProbe();

        Loaded += (_, _) =>
        {
            /* 焦点落在"最该先填的那一格"：新建时是目标，编辑时是名字
             * （改目标的人少，改名字/备注的人多）。 */
            if (existing == null) BoxOf(_type).Focus();
            else NameBox.Focus();
        };
    }

    // ── 类型切换 ──

    private void SyncTypeRadios()
    {
        TypeApp.IsChecked = _type == "app";
        TypeUrl.IsChecked = _type == "url";
        TypeFile.IsChecked = _type == "file";
    }

    private void OnTypeChanged(object sender, RoutedEventArgs e)
    {
        if (_loading) return;

        string next = SelectedType();
        if (next == _type) return;

        /* 切换类型时把已经敲进去的目标带过去。
         * 为什么会有人这么用：先点了「网址」才发现该填路径 —— 手一滑切到「文件」，
         * 敲进去的那串字不该凭空消失（哪怕它不是合法路径，用户还能接着改）。 */
        string carried = BoxOf(_type).Text.Trim();
        _type = next;

        SyncPanels();

        TextBox box = BoxOf(_type);
        if (carried.Length > 0 && box.Text.Trim().Length == 0) box.Text = carried;

        UpdateNameHint();
        RefreshProbe();
    }

    private string SelectedType()
        => TypeApp.IsChecked == true ? "app" : TypeFile.IsChecked == true ? "file" : "url";

    private TextBox BoxOf(string type) => type switch
    {
        "app" => AppBox,
        "file" => FileBox,
        _ => UrlBox,
    };

    private void SyncPanels()
    {
        AppPanel.Visibility = _type == "app" ? Visibility.Visible : Visibility.Collapsed;
        UrlPanel.Visibility = _type == "url" ? Visibility.Visible : Visibility.Collapsed;
        FilePanel.Visibility = _type == "file" ? Visibility.Visible : Visibility.Collapsed;
    }

    // ── 选目标 ──

    private void OnBrowseApp(object sender, RoutedEventArgs e)
    {
        var dialog = new Microsoft.Win32.OpenFileDialog
        {
            Title = BarStrings.GoEditorTitleNew,
            Filter = "程序 (*.exe;*.lnk;*.bat;*.cmd)|*.exe;*.lnk;*.bat;*.cmd|所有文件|*.*",
            CheckFileExists = true,
        };
        if (dialog.ShowDialog(this) != true) return;
        AppBox.Text = dialog.FileName;
        AfterTargetChanged();
    }

    private void OnBrowseFile(object sender, RoutedEventArgs e)
    {
        var dialog = new Microsoft.Win32.OpenFileDialog
        {
            Title = BarStrings.GoBrowseFile,
            Filter = "所有文件|*.*",
            CheckFileExists = true,
        };
        if (dialog.ShowDialog(this) != true) return;
        FileBox.Text = dialog.FileName;
        AfterTargetChanged();
    }

    /// <summary>
    /// 选文件夹。
    ///
    /// 用 WinForms 的 <c>FolderBrowserDialog</c> 而不是 <c>Microsoft.Win32.OpenFolderDialog</c>：
    /// 后者是 .NET 8 才有的，而本程序还有 Win7 线的用户（仓内 KeysView / QbarSettingsView
    /// 的文件夹选择也都是 WinForms 那一个，保持一致比"用新 API"重要）。
    /// </summary>
    private void OnBrowseFolder(object sender, RoutedEventArgs e)
    {
        using var dialog = new System.Windows.Forms.FolderBrowserDialog
        {
            Description = BarStrings.GoBrowseFolder,
            ShowNewFolderButton = false,
        };
        if (dialog.ShowDialog() != System.Windows.Forms.DialogResult.OK) return;
        FileBox.Text = dialog.SelectedPath;
        AfterTargetChanged();
    }

    // ── 名字 / 探测 ──

    private void OnTargetTextChanged(object sender, TextChangedEventArgs e)
    {
        if (_loading) return;
        AfterTargetChanged();
    }

    private void AfterTargetChanged()
    {
        UpdateNameHint();
        RefreshProbe();
    }

    /// <summary>
    /// 名字留空时会自动取什么 —— 写在输入框下面，用户不用猜。
    /// 取不出任何字（目标也空）时给的是"名字必填"，因为那种条目存下去是空白键帽。
    /// </summary>
    private void UpdateNameHint()
    {
        string target = BoxOf(_type).Text.Trim();
        string fallback = GoEntry.FallbackName(_type, target);
        NameHintText.Text = fallback.Length > 0
            ? "留空就用「" + fallback + "」"
            : BarStrings.GoNameRequired;
    }

    private void OnProbe(object sender, RoutedEventArgs e) => RefreshProbe();

    /// <summary>把当前的观测结论写出来（<see cref="BarStrings.GoProbeTip"/> 说了它不影响执行）。</summary>
    private void RefreshProbe()
    {
        string probe = BarGo.ProbeOf(_type, BoxOf(_type).Text);
        ProbeText.Text = probe switch
        {
            "ok" => BarStrings.GoProbeOk,
            "missing" => BarStrings.GoProbeMissing,
            _ => BarStrings.GoProbeNone,
        };
        ProbeText.Foreground = Res(probe == "missing" ? "Brush.Danger" : "Brush.TextTertiary",
            probe == "missing" ? Color.FromRgb(0xC0, 0x39, 0x2B) : Color.FromRgb(0x8A, 0x90, 0x9A));
    }

    // ── 确定 / 取消 ──

    private void OnOk(object sender, RoutedEventArgs e)
    {
        string target = BoxOf(_type).Text.Trim();

        /* 网址没写协议就补 https://：用户敲 www.bing.com 是常识写法，
         * 拒绝它只会让人反复试。补完还要过 LooksLikeUrl —— 补了也看不懂才算错。 */
        if (_type == "url" && target.Length > 0 && target.IndexOf("://", StringComparison.Ordinal) < 0)
        {
            target = "https://" + target;
            UrlBox.Text = target;   // 让用户看见最终写进去的是什么
        }

        if (target.Length == 0)
        {
            ShowError(BarStrings.GoTargetRequired);
            BoxOf(_type).Focus();
            return;
        }

        if (_type == "url" && !BarGo.LooksLikeUrl(target))
        {
            ShowError(BarStrings.GoUrlInvalid);
            UrlBox.Focus();
            UrlBox.SelectAll();
            return;
        }

        string name = NameBox.Text.Trim();
        if (name.Length == 0) name = GoEntry.FallbackName(_type, target);
        if (name.Length == 0)
        {
            ShowError(BarStrings.GoNameRequired);
            NameBox.Focus();
            return;
        }

        Result = new GoEntry
        {
            Id = _id,
            Type = _type,
            Target = target,
            Name = name,
            Note = NoteBox.Text.Trim(),
            Keywords = KeywordsBox.Text.Trim(),

            /* 图标不在这个窗里改（IconEditorWindow 的活），编辑时原样带回去 ——
             * 不然改一次名字就把人家设好的图标清掉了。 */
            IconFile = _existing?.IconFile ?? "",

            /* 保存这一刻现场探一次：这是"我上次看到的状态"，执行时还会再判（观测不是判据）。 */
            Probe = BarGo.ProbeOf(_type, target),
        };

        DialogResult = true;
        Close();
    }

    private void OnCancel(object sender, RoutedEventArgs e)
    {
        Result = null;
        // DialogResult 由按钮的 IsCancel 设；这里只关窗（再设一次会抛 InvalidOperationException）
        Close();
    }

    private void ShowError(string message)
    {
        ErrorText.Text = message;
        ErrorText.Visibility = Visibility.Visible;
    }

    /// <summary>取主题画刷；自检 / 无资源环境退回给定颜色（同 <c>BarEnginePicker.Res</c>）。</summary>
    private Brush Res(string key, Color fallback)
    {
        try { if (TryFindResource(key) is Brush b) return b; }
        catch (Exception ex) { CoreLog.Swallow(ex, "取主题画刷 " + key); }
        var solid = new SolidColorBrush(fallback);
        solid.Freeze();
        return solid;
    }
}
