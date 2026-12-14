using System;
using System.Collections.Generic;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Shapes;

namespace InputPlus.UI.Controls;

/// <summary>
/// 搜索框的「密度」：同一个控件在两种排版里各有一套尺寸。
///
/// 为什么不直接用一个 <c>bool Compact</c>：密度将来只会多不会少（紧凑表格、
/// 工具栏里的一行、弹窗里的一行……），枚举加一个成员不会动到已有调用点；
/// 布尔一改成枚举，所有 <c>Compact="True"</c> 都得跟着改。
/// </summary>
public enum SearchFieldDensity
{
    /// <summary>页面里的标准密度：外框 34 高，字号跟 <c>Size.Text</c>（13.5）。</summary>
    Normal = 0,

    /// <summary>
    /// 密集体：外框 40 高、字号 15。尺寸取自 Qbar「文件搜索」浮窗那一行 ——
    /// 它是 1120×720 的独立窗口，行高与页面不是同一套比例，34 高的框放在那里会显得扁。
    /// </summary>
    Compact = 1,
}

/// <summary>
/// 搜索框的「配色源」。
///
/// 为什么配色也要做成开关：文件对话框上方的覆盖条整块坐在
/// <c>Brush.OverlayCard</c> 上，用页面色（<c>Brush.Surface</c> + <c>Brush.TextPrimary</c>）
/// 画出来会是一块"从别的窗口掉进来"的亮块 —— 深色主题下尤其明显。
/// 覆盖层自己有 <c>Brush.Overlay*</c> 一整套，所以只换配色源、不换控件。
/// </summary>
public enum SearchFieldPalette
{
    /// <summary>页面色：<c>Brush.Surface</c> / <c>Brush.TextPrimary</c> / <c>Brush.Accent</c> …</summary>
    Page = 0,

    /// <summary>覆盖层色：<c>Brush.OverlayCardAlt</c> / <c>Brush.OverlayText</c> / <c>Brush.OverlayAccent</c> …</summary>
    Overlay = 1,
}

/// <summary>
/// 搜索框里的一个「分类」：用户先选它，再输关键词，就只搜这一列。
/// </summary>
public sealed class SearchCategory
{
    public SearchCategory(string label, string tag)
    {
        Label = label;
        Tag = tag;
    }

    /// <summary>下拉里显示的文字（已本地化）。</summary>
    public string Label { get; }

    /// <summary>给宿主页面认的稳定标识，别拿显示文字当条件。</summary>
    public string Tag { get; }

    public override string ToString() => Label;
}

/// <summary>
/// 全软件统一的搜索框（放大镜 / 清空 / 分类下拉都在框里面）。
///
/// 宿主页面只需要做三件事：设 <see cref="Placeholder"/>、按需
/// <see cref="SetCategories"/>、在 <see cref="SearchChanged"/> /
/// <see cref="CategoryChanged"/> 里重算过滤结果 —— 过滤规则本身留在页面里，
/// 因为每一页"搜哪些列"是业务知识（别名搜关键字/正文/备注，按键映射搜
/// 功能名/分类/已绑定的键），控件不该知道。
///
/// 另外两个"场合"开关（<see cref="DensityProperty"/> / <see cref="PaletteProperty"/>）
/// 也在这里：它们**不是**让页面自己重画，而是把同一份实现换一套尺寸/色源。
/// 以前这两件事是"所以这两个页面不能统一"的理由，现在理由没了。
/// </summary>
public partial class SearchField : UserControl
{
    /// <summary>每次键入（或清空）都发一次；宿主据此重跑过滤。</summary>
    public event RoutedEventHandler? SearchChanged;

    /// <summary>分类换了。宿主应把已有输入重新过滤一遍（不是清空）。</summary>
    public event RoutedEventHandler? CategoryChanged;

    /// <summary>用户按了回车。多数页面不需要（边打边筛），留给"跳转第一个结果"这种用法。</summary>
    public event RoutedEventHandler? SearchSubmitted;

    /// <summary>用户按了 Esc 且框里没有字 —— 宿主可以借此收起弹出层。</summary>
    public event RoutedEventHandler? SearchCancelled;

    // ---- 尺寸常量：改了这里就等于改了"密集体"的定义，两处宿主一起跟着变 ----

    /// <summary>标准密度的外框高度。与 XAML 里 <c>Shell.MinHeight="34"</c> 是同一个数。</summary>
    private const double NormalShellMinHeight = 34;

    /// <summary>密集体的外框高度（对齐 Qbar 文件搜索浮窗那一行的 40）。</summary>
    private const double CompactShellMinHeight = 40;

    /// <summary>密集体的字号（对齐 Qbar 文件搜索浮窗那一行的 15）。</summary>
    private const double CompactFontSize = 15;

    /// <summary>取不到 <c>Size.Text</c> 资源时的退路；数值与 Theme/Controls.xaml 一致。</summary>
    private const double FallbackNormalFontSize = 13.5;

    /// <summary>当前配色源下的常态描边资源键，由 <see cref="ApplyPalette"/> 设定。</summary>
    private string _borderKey = "Brush.BorderStrong";

    /// <summary>当前配色源下的悬停/聚焦描边资源键。</summary>
    private string _borderActiveKey = "Brush.Accent";

    private bool _syncing;

    /// <summary>装填分类/程序化改选中时，暂时不发 SearchChanged / CategoryChanged。</summary>
    private bool _suppressEvents;

    public SearchField()
    {
        InitializeComponent();
        /* 两件事都必须在这里跑一次：XAML 里的 MinHeight="34" 只是设计期默认，
         * 真正的值由 Density 决定；描边则在 XAML 里**故意没写**（见 SearchField.xaml
         * 的注释），不跑这一步整个框会没有边框。 */
        ApplyPalette();
        ApplyDensity();
    }

    // ---------- 依赖属性 ----------

    public static readonly DependencyProperty PlaceholderProperty = DependencyProperty.Register(
        nameof(Placeholder), typeof(string), typeof(SearchField),
        new PropertyMetadata("", OnPlaceholderChanged));

    /// <summary>输入框为空时显示在框里的灰字。</summary>
    public string Placeholder
    {
        get => (string)GetValue(PlaceholderProperty);
        set => SetValue(PlaceholderProperty, value);
    }

    public static readonly DependencyProperty SearchTextProperty = DependencyProperty.Register(
        nameof(SearchText), typeof(string), typeof(SearchField),
        new FrameworkPropertyMetadata("", FrameworkPropertyMetadataOptions.BindsTwoWayByDefault,
            OnSearchTextPropertyChanged));

    /// <summary>框里的文字。代码里可以读它来判断"有没有在筛选"。</summary>
    public string SearchText
    {
        get => (string)GetValue(SearchTextProperty);
        set => SetValue(SearchTextProperty, value ?? "");
    }

    /* 下面两个用 RegisterAttached 而不是 Register：
     *
     * 它们描述的是"这一处搜索框所处的场合"，属于宿主的外壳信息，不是搜索框自己的
     * 内容。附加属性的写法让宿主既能写在自己身上（<c>&lt;controls:SearchField
     * Density="Compact"&gt;</c>），也能从外层 Style / Trigger 统一指定
     * （<c>&lt;Setter Property="controls:SearchField.Palette" Value="Overlay"/&gt;</c>
     * 写在 Window 的样式里），后者用普通 DP 写不出来。
     * 同时保留同名 CLR 包装，代码里读起来仍是 <c>field.Density</c>。
     */
    public static readonly DependencyProperty DensityProperty =
        DependencyProperty.RegisterAttached(
            "Density", typeof(SearchFieldDensity), typeof(SearchField),
            new PropertyMetadata(SearchFieldDensity.Normal, OnDensityChanged));

    /// <summary>设搜索框的密度（标准 / 密集体）。设到非 SearchField 上无效果。</summary>
    public static void SetDensity(DependencyObject element, SearchFieldDensity value)
        => element.SetValue(DensityProperty, value);

    /// <summary>读搜索框的密度；没设过就是 <see cref="SearchFieldDensity.Normal"/>。</summary>
    public static SearchFieldDensity GetDensity(DependencyObject element)
        => (SearchFieldDensity)element.GetValue(DensityProperty);

    /// <summary>这一处搜索框的密度（附加属性的 CLR 包装，等价于 <c>GetDensity(this)</c>）。</summary>
    public SearchFieldDensity Density
    {
        get => GetDensity(this);
        set => SetDensity(this, value);
    }

    public static readonly DependencyProperty PaletteProperty =
        DependencyProperty.RegisterAttached(
            "Palette", typeof(SearchFieldPalette), typeof(SearchField),
            new PropertyMetadata(SearchFieldPalette.Page, OnPaletteChanged));

    /// <summary>设搜索框的配色源（页面色 / 覆盖层色）。设到非 SearchField 上无效果。</summary>
    public static void SetPalette(DependencyObject element, SearchFieldPalette value)
        => element.SetValue(PaletteProperty, value);

    /// <summary>读搜索框的配色源；没设过就是 <see cref="SearchFieldPalette.Page"/>。</summary>
    public static SearchFieldPalette GetPalette(DependencyObject element)
        => (SearchFieldPalette)element.GetValue(PaletteProperty);

    /// <summary>这一处搜索框的配色源（附加属性的 CLR 包装）。</summary>
    public SearchFieldPalette Palette
    {
        get => GetPalette(this);
        set => SetPalette(this, value);
    }

    private static void OnPlaceholderChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is SearchField field) field.PlaceholderText.Text = (string)(e.NewValue ?? "");
    }

    private static void OnSearchTextPropertyChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        var field = (SearchField)d;
        if (field._syncing) return;
        string text = (string)(e.NewValue ?? "");
        if (field.SearchInput.Text == text) return;
        field._syncing = true;
        try
        {
            field.SearchInput.Text = text;
            field.RefreshChrome();
        }
        finally { field._syncing = false; }
    }

    private static void OnDensityChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        /* XAML 里写在宿主上的属性是在**宿主**的 InitializeComponent 期间设进来的，
         * 那时本控件的 Shell 已经建好；但附加属性可以被任何人任何时刻设，
         * 所以这里仍要防一手"还没建完"。 */
        if (d is SearchField field && field.Shell != null) field.ApplyDensity();
    }

    private static void OnPaletteChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is SearchField field && field.Shell != null) field.ApplyPalette();
    }

    // ---------- 密度 / 配色（真的改视觉，不是只存个值） ----------

    /// <summary>
    /// 把 <see cref="DensityProperty"/> 落到真实尺寸上。
    ///
    /// 改的是外框的 <see cref="FrameworkElement.MinHeight"/> 与输入框的
    /// <see cref="Control.FontSize"/> —— 这两处是"看起来是密集体还是页面"的全部差别，
    /// 其它（内边距、放大镜、清空叉）按比例本来就合适，不必跟着改。
    /// </summary>
    private void ApplyDensity()
    {
        bool compact = GetDensity(this) == SearchFieldDensity.Compact;

        Shell.MinHeight = compact ? CompactShellMinHeight : NormalShellMinHeight;
        SearchInput.FontSize = compact ? CompactFontSize : NormalFontSize();
    }

    /// <summary>标准密度的字号：优先读主题里的 <c>Size.Text</c>，主题没加载时用常量退路。</summary>
    private double NormalFontSize()
        => TryFindResource("Size.Text") is double size ? size : FallbackNormalFontSize;

    /// <summary>
    /// 把 <see cref="PaletteProperty"/> 落到真实色源上。
    ///
    /// 全部走 <see cref="FrameworkElement.SetResourceReference"/>（动态资源引用），
    /// 而不是直接把 <c>Brush</c> 赋上去：主题（深/浅）是可以在运行期切的，
    /// 直接赋 Brush 会留下一个旧主题的画刷，切完主题这个框就成了唯一没变的那个。
    /// </summary>
    private void ApplyPalette()
    {
        bool overlay = GetPalette(this) == SearchFieldPalette.Overlay;

        Shell.SetResourceReference(Border.BackgroundProperty,
            overlay ? "Brush.OverlayCardAlt" : "Brush.Surface");

        SearchInput.SetResourceReference(Control.ForegroundProperty,
            overlay ? "Brush.OverlayText" : "Brush.TextPrimary");
        SearchInput.SetResourceReference(TextBoxBase.CaretBrushProperty,
            overlay ? "Brush.OverlayText" : "Brush.Accent");
        SearchInput.SetResourceReference(TextBoxBase.SelectionBrushProperty,
            overlay ? "Brush.OverlayAccent" : "Brush.Accent");

        SearchGlyph.SetResourceReference(TextBlock.ForegroundProperty,
            overlay ? "Brush.OverlayTextSecondary" : "Brush.TextTertiary");
        PlaceholderText.SetResourceReference(TextBlock.ForegroundProperty,
            overlay ? "Brush.OverlayTextTertiary" : "Brush.TextTertiary");
        ClearButton.SetResourceReference(Control.ForegroundProperty,
            overlay ? "Brush.OverlayTextTertiary" : "Brush.TextTertiary");
        CategorySeparator.SetResourceReference(Shape.FillProperty,
            overlay ? "Brush.OverlayBorder" : "Brush.Border");
        CategoryBox.SetResourceReference(Control.ForegroundProperty,
            overlay ? "Brush.OverlayTextSecondary" : "Brush.TextSecondary");

        _borderKey = overlay ? "Brush.OverlayBorder" : "Brush.BorderStrong";
        _borderActiveKey = overlay ? "Brush.OverlayAccent" : "Brush.Accent";
        RefreshShellChrome();
    }

    /// <summary>
    /// 按"现在悬停/聚焦没有"给外框选一条描边。
    ///
    /// 悬停与聚焦是同一个观感：用户看到的是"这一整条被激活了"。
    /// 两种状态只要有一个成立就取高亮色，都不成立才回常态色。
    /// </summary>
    private void RefreshShellChrome()
    {
        bool hot = Shell.IsMouseOver || SearchInput.IsKeyboardFocusWithin;
        Shell.SetResourceReference(Border.BorderBrushProperty, hot ? _borderActiveKey : _borderKey);
    }

    private void OnShellMouseEnter(object sender, MouseEventArgs e) => RefreshShellChrome();

    private void OnShellMouseLeave(object sender, MouseEventArgs e) => RefreshShellChrome();

    private void OnInputFocusChanged(object sender, KeyboardFocusChangedEventArgs e) => RefreshShellChrome();

    // ---------- 公开操作 ----------

    /// <summary>
    /// 设定分类。传 0 项 = 这一页没有分类（下拉与竖线一起收掉）；传 1 项也收掉
    /// （只有一个选项的下拉是纯粹的噪声）。
    ///
    /// 装填期间**不发事件**：宿主页面通常在构造函数里调它，那一刻 _host 还没赋值，
    /// 一进来就触发一次过滤只会让每个页面都要写 `_host == null` 守卫，
    /// 而且用户还没开始搜就先筛了一遍，纯属噪声。
    /// </summary>
    public void SetCategories(params SearchCategory[] categories)
    {
        bool was = _suppressEvents;
        _suppressEvents = true;
        try
        {
            CategoryBox.Items.Clear();
            foreach (var category in categories ?? Array.Empty<SearchCategory>())
                CategoryBox.Items.Add(category);

            bool show = CategoryBox.Items.Count > 1;
            CategoryBox.Visibility = show ? Visibility.Visible : Visibility.Collapsed;
            CategorySeparator.Visibility = show ? Visibility.Visible : Visibility.Collapsed;
            /* 只有一个分类时下拉收掉，但仍然要选中它 —— 页面照样靠 SelectedTag
             * 决定"只搜哪一列"，不选就等于没有分类，过滤逻辑会退回"全列搜"。 */
            if (CategoryBox.Items.Count > 0 && CategoryBox.SelectedIndex < 0)
                CategoryBox.SelectedIndex = 0;
        }
        finally { _suppressEvents = was; }
    }

    /// <summary>当前选中的分类标识；没有分类时返回 null。</summary>
    public string? SelectedTag => (CategoryBox.SelectedItem as SearchCategory)?.Tag;

    /// <summary>
    /// 框里那个分类下拉是不是正展开着。
    ///
    /// 用途只有一个：宿主窗口在 <c>Deactivated</c> 里决定"要不要关自己"时，
    /// 得排除"用户刚点开分类下拉"这一下 —— 下拉是独立弹层，某些系统上会让宿主失活，
    /// 不排除的话用户点分类就把整个面板关掉了。
    /// </summary>
    public bool IsCategoryDropDownOpen => CategoryBox.IsDropDownOpen;

    /// <summary>
    /// 框里那个真正的 TextBox。
    ///
    /// 给需要拿它当锚点的页面用（例如按键映射的结果弹层要按输入框的插入符定位）。
    /// 不要拿它去改文字 —— 文字请走 <see cref="SearchText"/>，否则会绕开
    /// 依赖属性与 <see cref="SearchChanged"/> 的同步。
    /// </summary>
    public TextBox InputBox => SearchInput;

    /// <summary>按标识选分类；找不到就保持原样。</summary>
    public void SelectCategory(string? tag)
    {
        if (tag == null) return;
        foreach (var item in CategoryBox.Items.OfType<SearchCategory>())
        {
            if (string.Equals(item.Tag, tag, StringComparison.Ordinal))
            {
                CategoryBox.SelectedItem = item;
                return;
            }
        }
    }

    /// <summary>把焦点放进输入框并全选（Ctrl+F 之类的地方用得上）。</summary>
    public void FocusInput()
    {
        SearchInput.Focus();
        Keyboard.Focus(SearchInput);
        SearchInput.SelectAll();
    }

    /// <summary>清空输入（不发 CategoryChanged）。</summary>
    public void ClearSearch()
    {
        if (SearchInput.Text.Length == 0) return;
        SearchInput.Clear();   // 会走 OnInputTextChanged → SearchChanged
    }

    // ---------- 内部 ----------

    private void OnInputTextChanged(object sender, TextChangedEventArgs e)
    {
        if (_syncing) return;
        _syncing = true;
        try
        {
            SetCurrentValue(SearchTextProperty, SearchInput.Text ?? "");
            RefreshChrome();
        }
        finally { _syncing = false; }

        SearchChanged?.Invoke(this, new RoutedEventArgs());
    }

    /// <summary>清空按钮 / 占位文字的显隐：纯外观，跟着文字走。</summary>
    private void RefreshChrome()
    {
        ClearButton.Visibility = string.IsNullOrEmpty(SearchInput.Text)
            ? Visibility.Collapsed
            : Visibility.Visible;
    }

    private void OnClearClick(object sender, RoutedEventArgs e)
    {
        SearchInput.Clear();
        FocusInput();
    }

    private void OnInputKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Escape)
        {
            if (SearchInput.Text.Length > 0)
            {
                SearchInput.Clear();
                e.Handled = true;
                return;
            }
            SearchCancelled?.Invoke(this, new RoutedEventArgs());
            return;
        }

        if (e.Key == Key.Enter)
        {
            SearchSubmitted?.Invoke(this, new RoutedEventArgs());
            // 不设 Handled：调用方可能还想自己处理（比如跳转后继续留给 DataGrid）
        }
    }

    private void OnCategorySelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!ReferenceEquals(e.OriginalSource, CategoryBox)) return;
        if (_suppressEvents) return;
        CategoryChanged?.Invoke(this, new RoutedEventArgs());
        // 换了分类就等于重新定义了"搜什么"，把已有文字再过滤一遍；
        // 这一下对用户是"结果立刻变了"，但输入框里的字不动。
        SearchChanged?.Invoke(this, new RoutedEventArgs());
    }
}
