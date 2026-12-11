using System;
using System.Collections.Generic;
using System.Windows;
using System.Windows.Controls;
using InputPlus.Core.Bar;

namespace InputPlus.UI.Windows;

/// <summary>
/// 自建引擎的编辑窗（P0-6 / T04c）：把"搜索 / 打开网址 / 快捷键"三选一的载荷
/// + 名字/分组/别名/图标/内缩收成一条 <see cref="EngineDef"/>。
///
/// <h3>为什么是模态窗</h3>
/// 它只产出"一条数据"，没有"边改边看横条"的必要 —— 与 <see cref="IconEditorWindow"/>
/// 那种要一边调一边看的场景不同，这里点「确定」才该有结果。
///
/// <h3>Id 不让用户填</h3>
/// 走 <see cref="BarEntries.NewId"/>（形如 <c>c:bing-map</c>）。用户永远看不到这个值，
/// 手填只会撞号或写错前缀，而写错前缀的后果是"横条上那一格消失"——
/// 与 <see cref="GoEntryEditorWindow"/> 同一条理由。
///
/// <h3>校验只做三条，而且都和"点了会怎样"一一对应</h3>
/// · 搜索：地址必须含 <c>%s</c>，否则搜出来的永远是同一个词（不报错的静默错）；
/// · 打开网址：必须过 <see cref="BarGo.LooksLikeUrl"/>（与执行侧同一把尺子）；
/// · 快捷键：键位必须非空（空的条目点了会记一行日志然后什么都不做）。
/// 其余（分组/别名/图标/内缩）都是有默认值的可选项，一律不拦。
/// </summary>
public partial class EngineEditorWindow : Window
{
    /// <summary>新建时生成 id 要用它避重（编辑时原 id 原样带回去）。</summary>
    private readonly BarSettings _bar;

    /// <summary>正在编辑的那条（null = 新建）。</summary>
    private readonly EngineDef? _existing;

    /// <summary>这条的 id：编辑时沿用，新建时现生成一次（关窗前不再变）。</summary>
    private readonly string _id = "";

    /// <summary>当前类型（<c>search</c> / <c>open</c> / <c>hotkey</c>）。</summary>
    private string _kind = "search";

    /// <summary>图标文件名（<c>&lt;数据目录&gt;\qa\icons\</c> 下的文件名，不是路径）。</summary>
    private string _iconFile = "";

    /// <summary>初始化期间 <c>Checked</c> / <c>ValueChanged</c> 会触发，别把那一刻当用户操作。</summary>
    private bool _loading = true;

    /// <summary>用户点「确定」后的结果；取消 / 关窗为 null。</summary>
    public EngineDef? Result { get; private set; }

    /// <param name="bar">用来生成不撞号的 id（<see cref="BarEntries.NewId"/>）。</param>
    /// <param name="existing">要编辑的引擎；null = 新建。</param>
    public EngineEditorWindow(BarSettings bar, EngineDef? existing = null)
    {
        _bar = bar ?? throw new ArgumentNullException(nameof(bar));
        _existing = existing;

        InitializeComponent();

        Theme.WindowChrome.AttachTo(this);

        Title = existing == null ? BarStrings.EngineEditorTitleNew : BarStrings.EngineEditorTitleEdit;
        HeaderText.Text = Title;

        /* 编辑时沿用原 id：改名字/改地址都不该换 id —— 换了之后 Items 里那串 token
         * 就指向不存在的东西，症状是"改了个名字，那一格没了"。 */
        string existingId = (existing?.Id ?? "").Trim();
        _id = existingId.Length > 0 ? existingId : BarEntries.NewId(_bar, existing?.Name);

        _kind = EngineDef.NormalizeKind(existing?.Kind);

        if (existing != null)
        {
            NameBox.Text = existing.Name ?? "";
            CategoryBox.Text = (existing.Category ?? "").Trim();
            AliasBox.Text = string.Join(" ", existing.Alias ?? new List<string>());
            _iconFile = (existing.IconFile ?? "").Trim();

            SearchUrlBox.Text = existing.Url ?? "";
            OpenUrlBox.Text = existing.Url ?? "";
            KeysBox.Text = existing.Keys ?? "";
            PathBox.Text = existing.Path ?? "";

            double inset = double.IsNaN(existing.Inset) || double.IsInfinity(existing.Inset)
                ? 1.0
                : Math.Clamp(existing.Inset, BarIcons.MinInset, 1.0);
            InsetSlider.Value = inset;
        }

        SyncKindRadios();
        _loading = false;

        SyncPanels();
        SyncIconText();
        UpdateInsetText();

        Loaded += (_, _) =>
        {
            /* 焦点落在"最该先填的那一格"：新建时是载荷（地址/键位），编辑时是名字。 */
            if (existing == null) FirstBoxOf(_kind).Focus();
            else NameBox.Focus();
        };
    }

    // ── 类型切换 ──

    private void SyncKindRadios()
    {
        KindSearch.IsChecked = _kind == "search";
        KindOpen.IsChecked = _kind == "open";
        KindHotkey.IsChecked = _kind == "hotkey";
    }

    private void OnKindChanged(object sender, RoutedEventArgs e)
    {
        if (_loading) return;

        string next = SelectedKind();
        if (next == _kind) return;

        /* 切换类型时把已经敲进去的地址带过去。
         * 为什么值得带：用户先点了「搜索」敲了半截地址，才发现该用「打开网址」——
         * 那串字不该凭空消失（哪怕它不合法，用户还能接着改）。
         * 只在"目标那格还空着"时带，不覆盖已有的内容。 */
        string carried = _kind == "open" ? OpenUrlBox.Text.Trim() : SearchUrlBox.Text.Trim();
        _kind = next;

        SyncPanels();

        if (carried.Length > 0)
        {
            if (_kind == "open" && OpenUrlBox.Text.Trim().Length == 0) OpenUrlBox.Text = carried;
            if (_kind == "search" && SearchUrlBox.Text.Trim().Length == 0) SearchUrlBox.Text = carried;
        }
    }

    private string SelectedKind()
        => KindOpen.IsChecked == true ? "open"
         : KindHotkey.IsChecked == true ? "hotkey"
         : "search";

    private void SyncPanels()
    {
        SearchPanel.Visibility = _kind == "search" ? Visibility.Visible : Visibility.Collapsed;
        OpenPanel.Visibility = _kind == "open" ? Visibility.Visible : Visibility.Collapsed;
        HotkeyPanel.Visibility = _kind == "hotkey" ? Visibility.Visible : Visibility.Collapsed;
    }

    private TextBox FirstBoxOf(string kind) => kind switch
    {
        "open" => OpenUrlBox,
        "hotkey" => KeysBox,
        _ => SearchUrlBox,
    };

    // ── 选程序 / 选图标 ──

    private void OnBrowseApp(object sender, RoutedEventArgs e)
    {
        var dialog = new Microsoft.Win32.OpenFileDialog
        {
            Title = BarStrings.EnginePath,
            Filter = "程序 (*.exe;*.lnk;*.bat;*.cmd)|*.exe;*.lnk;*.bat;*.cmd|所有文件|*.*",
            CheckFileExists = true,
        };
        if (dialog.ShowDialog(this) != true) return;
        PathBox.Text = dialog.FileName;
    }

    /// <summary>
    /// 选图标：解码 → 拷进 <c>&lt;数据目录&gt;\qa\icons\</c> → 只记住**文件名**。
    ///
    /// 为什么只记文件名：数据目录搬家之后绝对路径会失效，而文件名不会
    /// （与 <see cref="BarSettings.IconOverrides"/> 同一条理由，见 <see cref="EngineDef.IconFile"/>）。
    /// </summary>
    private void OnBrowseIcon(object sender, RoutedEventArgs e)
    {
        var dialog = new Microsoft.Win32.OpenFileDialog
        {
            Title = BarStrings.EngineIconBrowse,
            Filter = "图片 (*.png;*.jpg;*.jpeg;*.webp;*.svg;*.bmp)|*.png;*.jpg;*.jpeg;*.webp;*.svg;*.bmp|所有文件|*.*",
            CheckFileExists = true,
        };
        if (dialog.ShowDialog(this) != true) return;

        /* 用**引擎名**当文件主干，重名会覆盖：可接受，理由同 BarIcons.SaveFileName。
         * 名字还没填时用 Url/键位兜底，再不行 BarIcons 会落到 "custom"。 */
        string stem = NameBox.Text.Trim();
        if (stem.Length == 0) stem = FallbackName();

        if (!BarIcons.ImportIconFile(dialog.FileName, stem, out string fileName, out string error))
        {
            ShowError(BarStrings.EngineIconFailed + error);
            return;
        }

        _iconFile = fileName;
        SyncIconText();
        HideError();
    }

    private void OnClearIcon(object sender, RoutedEventArgs e)
    {
        _iconFile = "";
        SyncIconText();
    }

    private void SyncIconText()
    {
        if (IconFileText == null) return;
        IconFileText.Text = _iconFile.Length > 0 ? _iconFile : BarStrings.EngineIconNone;
        if (IconClearButton != null) IconClearButton.IsEnabled = _iconFile.Length > 0;
    }

    // ── 内缩 ──

    private void OnInsetChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (_loading) return;
        UpdateInsetText();
    }

    private void UpdateInsetText()
    {
        if (InsetText == null || InsetSlider == null) return;
        InsetText.Text = Math.Round(InsetSlider.Value * 100).ToString(System.Globalization.CultureInfo.InvariantCulture) + "%";
    }

    // ── 确定 / 取消 ──

    private void OnOk(object sender, RoutedEventArgs e)
    {
        /* 先把协议补齐再校验：用户敲 www.bing.com 是常识写法，
         * 拒绝它只会让人反复试 —— 与 GoEntryEditorWindow 同一口径。 */
        string url = _kind == "open" ? OpenUrlBox.Text.Trim() : SearchUrlBox.Text.Trim();
        if (url.Length > 0 && url.IndexOf("://", StringComparison.Ordinal) < 0)
        {
            url = "https://" + url;
            if (_kind == "open") OpenUrlBox.Text = url; else SearchUrlBox.Text = url;
        }

        if (_kind == "search")
        {
            if (url.Length == 0)
            {
                ShowError(BarStrings.EngineUrlRequired);
                SearchUrlBox.Focus();
                return;
            }
            /* %s 是搜索引擎唯一的约定：没有它，选中文字根本没有落点，
             * 点一百次都是同一个页面 —— 而且失败是静默的。 */
            if (url.IndexOf("%s", StringComparison.Ordinal) < 0)
            {
                ShowError(BarStrings.EngineUrlNeedsPlaceholder);
                SearchUrlBox.Focus();
                SearchUrlBox.SelectAll();
                return;
            }
        }
        else if (_kind == "open")
        {
            if (url.Length == 0)
            {
                ShowError(BarStrings.EngineUrlRequired);
                OpenUrlBox.Focus();
                return;
            }
            /* 与执行侧同一把尺子（BarGo.LooksLikeUrl）：界面上放行、点下去才说
             * "打不开"，等于让用户用一次失败来发现填错。 */
            if (!BarGo.LooksLikeUrl(url))
            {
                ShowError(BarStrings.EngineUrlInvalid);
                OpenUrlBox.Focus();
                OpenUrlBox.SelectAll();
                return;
            }
        }
        else
        {
            if (KeysBox.Text.Trim().Length == 0)
            {
                ShowError(BarStrings.EngineKeysRequired);
                KeysBox.Focus();
                return;
            }
        }

        string name = NameBox.Text.Trim();
        if (name.Length == 0) name = FallbackName();
        if (name.Length == 0)
        {
            ShowError(BarStrings.EngineNameRequired);
            NameBox.Focus();
            return;
        }

        string category = CategoryBox.Text.Trim();
        if (category.Length == 0) category = "自定义";

        Result = new EngineDef
        {
            Id = _id,
            Name = name,
            Kind = _kind,

            /* 三种类型各留各的载荷，**不用的那些清空**：
             * 一条 hotkey 引擎带着上一条 search 的 Url，会让设置页/导出里出现
             * 对不上的数据，排查时永远说不清哪个字段才是真的。 */
            Url = _kind == "hotkey" ? "" : url,
            Keys = _kind == "hotkey" ? KeysBox.Text.Trim() : "",
            Path = _kind == "hotkey" ? PathBox.Text.Trim() : "",

            IconFile = _iconFile,
            Inset = Math.Clamp(InsetSlider.Value, BarIcons.MinInset, 1.0),
            Category = category,
            Alias = ParseAlias(AliasBox.Text),

            /* 从零建的一律 custom；编辑时保留原来源（"抄一条内置再改"那条要能被认出来）。 */
            Source = _existing?.Source is { Length: > 0 } src ? src : "custom",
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

    /// <summary>
    /// 名字留空时的兜底：搜索/打开取地址、快捷键取键位。
    /// 都取不到才返回空串（调用方据此拦下 —— 那是键帽上一个字都没有的一格）。
    /// </summary>
    private string FallbackName()
    {
        if (_kind == "hotkey") return KeysBox.Text.Trim();

        string url = (_kind == "open" ? OpenUrlBox.Text : SearchUrlBox.Text).Trim();
        if (url.Length == 0) return "";

        /* 取一个"人看得懂"的短名：去协议、去 www、取主机名的最后两段之前那一段。
         * 拿整条 URL 当名字会得到 "https://www.bing.com/search?q=%s"，
         * 键帽上只会显示前几个字（"https://..."），等于没有名字。 */
        string bare = url;
        int scheme = bare.IndexOf("://", StringComparison.Ordinal);
        if (scheme >= 0) bare = bare.Substring(scheme + 3);
        int slash = bare.IndexOf('/');
        if (slash >= 0) bare = bare.Substring(0, slash);
        if (bare.StartsWith("www.", StringComparison.OrdinalIgnoreCase)) bare = bare.Substring(4);

        int dot = bare.IndexOf('.');
        if (dot > 0) bare = bare.Substring(0, dot);
        return bare.Length > 0 ? bare : url;
    }

    /// <summary>别名按空格 / 逗号 / 分号 / 顿号拆开，去空去重（顺序保留）。</summary>
    private static List<string> ParseAlias(string? raw)
    {
        var result = new List<string>();
        if (string.IsNullOrWhiteSpace(raw)) return result;

        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (string part in raw!.Split(new[] { ' ', ',', '，', ';', '；', '、', '\t' },
                                           StringSplitOptions.RemoveEmptyEntries))
        {
            string alias = part.Trim();
            if (alias.Length == 0) continue;
            if (!seen.Add(alias)) continue;
            result.Add(alias);
        }
        return result;
    }

    private void ShowError(string message)
    {
        ErrorText.Text = message;
        ErrorText.Visibility = Visibility.Visible;
    }

    private void HideError()
    {
        if (ErrorText == null) return;
        ErrorText.Visibility = Visibility.Collapsed;
    }
}
