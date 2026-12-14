using System;
using System.Collections.Generic;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using InputPlus.Core.Actions;
using InputPlus.Core.Localization;
using InputPlus.Core.Scripting;

namespace InputPlus.UI.Windows;

/// <summary>
/// 菜单的弹出菜单（v1.5.0；v1.6.7 起支持**任意层级**的横向下钻）。
///
/// ── 为什么是独立 Window，而不是 ContextMenu / Popup ──────────────
/// · ContextMenu 自己管键盘（Esc/方向键/回车都在它手里），做不了"1..9 快选"，
///   也没法让第一条默认带着选中态；
/// · Popup 挂在别的窗口上，宿主窗口一动它就跟着跑，而且没有自己的激活状态，
///   "点别处就收"得靠全局钩子。
/// 独立窗口 + Topmost + Deactivated 关闭 = 和系统右键菜单同一套手感，
/// 并且键盘焦点天然在这个窗口里。
///
/// ── 交互 ────────────────────────────────────────────────────────
/// · 鼠标点动作条目 → 立刻执行并关掉；
/// · 鼠标点**文件夹**（任何一级）→ 在资源管理器里打开它，菜单随即关闭
///   （跳转优先于展开：悬停已经把它展开了也照样跳转）；
/// · 鼠标悬停在文件夹上 → 右侧展开它的直接子文件夹，可以一直往下；
/// · 点行尾的 ▸ 按钮 → 只展开（触屏没有 hover，这是它的下钻入口）；
/// · 1..9（含小键盘）→ 直接执行一级菜单第 n 条；
/// · ↑/↓ 换选中，→ 展开、← 收起、Enter 打开、Tab 在层级间移动、Esc 收起整条链；
/// · Deactivated / 点别处 → 整个菜单关掉（子面板一并销毁）。
///
/// ── 位置 ────────────────────────────────────────────────────────
/// 弹出即钉在光标处，没有标题栏、不可拖动、不可缩放；随后只在"会超出工作区"时
/// 才被夹回来（不夹的话菜单会有半边看不见）。横向放不下时走滚动，见 CascadePanel。
/// </summary>
public partial class GestureMenuWindow : Window
{
    /// <summary>一级卡片里的一行一行。</summary>
    private readonly List<GestureMenuEntry> _entries;

    /// <summary>已经决定过结果：之后的 Deactivated / 重复敲回车都不再改 Selected。</summary>
    private bool _committed;

    /// <summary>第一次排版完成之前收到的 Deactivated 一律忽略（见 <see cref="OnDeactivated"/>）。</summary>
    private bool _ready;

    /// <summary>
    /// 已经在关窗流程里了。
    ///
    /// 为什么必须有：<c>Close()</c> 内部会走一次激活切换 —— WPF 在关闭过程中又收到
    /// <c>WmActivate(WA_INACTIVE)</c>，于是 <see cref="OnDeactivated"/> 再调一次 <c>Close()</c>，
    /// 直接抛 <c>InvalidOperationException: 在窗口关闭期间…</c>，异常冒到界面线程
    /// （日志里的"界面线程异常"）。后果不只是多一条日志：窗口可能在"已关/未关"之间
    /// 卡住，<c>Closed</c> 不再触发，调用方的 <c>_middleMenu</c> 就永远是旧值 ——
    /// **附加菜单此后再也弹不出来**（用户 2026-11-22 报的"中键菜单消失了"）。
    /// </summary>
    private bool _closing;

    /// <summary>这个窗口已经进了关闭流程（调用方据此判断"留在屏上的这一份是残骸"）。</summary>
    internal bool IsClosing => _closing;

    /// <summary>这一份菜单拿到的会话代号（v1.7.55）：只有它能关掉自己的会话。</summary>
    internal int SessionGeneration { get; set; }

    /* ── 按下 / 抬起 的配对（v1.7.39）─────────────────────────────
     *
     * 用户现场：「鼠标移到文件夹上 → 它展开右侧的子文件夹；这时我点这一行想打开它，
     * 结果点开的是别的东西 / 或者干脆只展开了」。根因是**抬起事件认的是光标底下那一行**，
     * 而悬停刚刚在光标右边展开了一张新卡片 —— 按下与抬起落在不同的行上，
     * 执行的就成了"另一个人"。
     *
     * 规矩改成一句话：**按下与抬起必须在同一层、同一行**，否则这一下不算点击。
     * 记录只有三个字段，判定是纯比较，不碰任何 IO。 */
    private int _pressLevel = -1;
    private ListBoxItem? _pressRow;
    private bool _pressOnExpand;

    /// <summary>按下那一刻的屏幕坐标（物理像素），用来判"点"还是"拖"。</summary>
    private InputPlus.Core.Interop.NativeMethods.POINT _pressAt;
    private bool _hasPressAt;

    /// <summary>
    /// 这一下点击已经被谁认下了（tick）。WPF 路由点击和 40ms 轮询点击是两条路，
    /// 同一个物理点击可能两边都看到 —— 谁先到谁执行，另一个看到这个时间戳就闭嘴（v1.7.41）。
    /// </summary>
    private long _lastHandledClickTick;

    /// <summary>
    /// 点击之后窗口必须真的关掉（v1.7.39）。
    ///
    /// 现场：点了「打开文件所在位置」之后整个软件卡住，日志停在 `动作：attachMenu`
    /// 之后再无一行 —— 说明菜单那一步就没走完。窗口如果留在屏上（Topmost、
    /// 还带着鼠标捕获残影），用户看到的就是"卡住了、左右键点哪都没反应"。
    /// 这里是**最后一道保险**：提交之后 1.2 秒窗口还可见，就无条件藏掉。
    /// </summary>
    private System.Windows.Threading.DispatcherTimer? _closeGuard;

    /// <summary>菜单真正上屏的时刻（tick）。刚弹出那 400ms 内不认 Deactivated，见 <see cref="OnDeactivated"/>。</summary>
    private long _shownAt;

    /// <summary>
    /// 自检用：忽略"失去激活就关"。自检进程通常抢不到前台（跑的又是控制台宿主），
    /// 真实窗口一 Show 就可能先收到一条 WA_INACTIVE —— 那会把整条交互链路提前拆掉。
    /// 生产路径永不设置它。
    /// </summary>
    internal bool StayOpenForTest { get; set; }

    /* ── 自己是"用户正在点的窗口"（v1.7.40）─────────────────────────
     *
     * 手势引擎里有一句"指针压在本程序自己的窗口上就放行"（CursorOverOwnWindow）。
     * 它的判据是"本进程 + WS_EX_TOOLWINDOW/WS_EX_NOACTIVATE" —— 前者给 Qbar/OSD/Toast
     * 那些**不激活**的浮层写的。可附加菜单不是那种窗口：它要拿键盘焦点（Esc/数字键），
     * 所以它是一个**普通窗口**（实测 EX=0x80008：LAYERED|TOPMOST，既没有 TOOLWINDOW
     * 也没有 NOACTIVATE）。
     *
     * 后果是致命的：引擎认不出"这是自家菜单"，于是把菜单上的左键当**手势起笔**吞掉，
     * 松手再补发一次点击 —— 菜单窗口从头到尾收不到按下，用户看到的就是
     * **"点了没反应"**，而日志里只剩成对的 `[注入] mouse`。
     * 这里登记"当前开着的菜单窗口"，引擎一问就知道该放行。 */
    private static readonly HashSet<IntPtr> _openMenuHandles = new();
    private static readonly List<GestureMenuWindow> _openMenus = new();
    private static readonly object _openMenuGate = new();

    private void RegisterOwnWindow()
    {
        try
        {
            IntPtr h = new WindowInteropHelper(this).Handle;
            if (h == IntPtr.Zero) return;
            lock (_openMenuGate)
            {
                _openMenuHandles.Add(h);
                if (!_openMenus.Contains(this)) _openMenus.Add(this);
            }
        }
        catch (Exception ex) { InputPlus.Core.CoreLog.Swallow(ex, "附加菜单：登记自家窗口"); }
    }

    /* 键鼠闸门（PopupInputGate）：由调用方在 Show() 之前 TakeInputExclusive 打开，
     * 关窗/强藏时这里归还 —— **必须配对**（漏还一次，层就永远暂停）。 */
    private bool _gateHeld;

    /// <summary>
    /// 接管键鼠（附加菜单专属）。必须在 <c>Show()</c> **之前**调：
    /// 附加菜单多半是在层里唤出的（按住 Caps → 按层里的「附加菜单」），
    /// 触发键这时还按着 → 层仍激活 → 层里"没绑定的键一律吞"会把菜单上的
    /// 每一次点击、每一个键都吃掉（星标点不动、点外面不关、Esc/数字键没反应）。
    /// 闸门一开，引擎把层暂停，键鼠原样放行；窗口关掉时自动归还。
    /// </summary>
    internal void TakeInputExclusive() => HoldPopupGate();

    private void HoldPopupGate()
    {
        if (_gateHeld) return;
        _gateHeld = true;
        try { InputPlus.Core.Input.PopupInputGate.Enter(); }
        catch (Exception ex) { InputPlus.Core.CoreLog.Swallow(ex, "附加菜单：接管键鼠"); }
    }

    private void ReleasePopupGate()
    {
        if (!_gateHeld) return;
        _gateHeld = false;
        try { InputPlus.Core.Input.PopupInputGate.Exit(); }
        catch (Exception ex) { InputPlus.Core.CoreLog.Swallow(ex, "附加菜单：归还键鼠"); }
    }

    private void UnregisterOwnWindow()
    {
        try
        {
            IntPtr h = new WindowInteropHelper(this).Handle;
            lock (_openMenuGate)
            {
                _openMenuHandles.Remove(h);
                _openMenus.Remove(this);
            }
        }
        catch { /* 窗口没了，句柄本来就取不到 */ }

        /* 窗口没了 = 菜单不再需要独占键鼠。放在 finally 之外也要执行，
         * 所以不写在上面那个 try 里（句柄取不到时照样要还）。 */
        ReleasePopupGate();
    }

    /// <summary>这个顶层窗口是不是我们此刻开着的附加菜单（手势引擎据此放行鼠标）。</summary>
    internal static bool IsOurMenuWindow(IntPtr hwnd)
    {
        if (hwnd == IntPtr.Zero) return false;
        lock (_openMenuGate) return _openMenuHandles.Contains(hwnd);
    }

    /// <summary>当前开着的那份菜单（诊断 / 自检用；生产路径不读）。</summary>
    internal static bool TryGetOpenMenu(out GestureMenuWindow? win)
    {
        lock (_openMenuGate)
        {
            foreach (GestureMenuWindow candidate in _openMenus)
            {
                if (candidate.IsVisible) { win = candidate; return true; }
            }
        }
        win = null;
        return false;
    }

    /// <summary>这次弹菜单时抓到的"用户在看什么"；null = 不显示收藏星标（手势菜单）。</summary>
    private readonly Core.Qbar.FavoriteTarget? _favorite;

    /// <param name="menu">要弹出的菜单。</param>
    /// <param name="actionTitleOf">动作 id → 中文标题；条目自己没写 Title 时用它兜底。</param>
    /// <param name="favorite">
    /// 可选中键菜单的上下文快照。非 null 时右上角出现收藏星标，
    /// 点它就把"当前网页 / 当前文件夹 / 当前程序"变成一条 Qbar 固定项。
    /// </param>
    public GestureMenuWindow(GestureMenuDef menu, Func<string, string?> actionTitleOf,
        Core.Qbar.FavoriteTarget? favorite = null)
    {
        ArgumentNullException.ThrowIfNull(menu);
        ArgumentNullException.ThrowIfNull(actionTitleOf);

        InitializeComponent();

        _favorite = favorite;
        if (favorite != null)
        {
            FavoriteButton.Visibility = Visibility.Visible;
            FavoriteButton.ToolTip = Loc.T("收藏当前位置到 Qbar");
        }

        /* 附加菜单弹出时**什么标题都不写**（用户要求）：整块标题行连同下面那条分隔线一起收掉。 */
        MenuTitleText.Text = menu.DisplayName;
        TitleRow.Visibility = menu.HideTitle ? Visibility.Collapsed : Visibility.Visible;
        TitleDivider.Visibility = menu.HideTitle ? Visibility.Collapsed : Visibility.Visible;

        /* 没有标题时，这条 HeaderRow 里只剩右上角那颗星标。
         * 它原来还带着 4 DIP 的外边距和 24 DIP 的按钮高度，于是菜单最上面
         * 白白多出一条 ~34 DIP 的空白带（比一行还高，用户 2026-11-23 报的
         * "收藏按钮上面有非常大的空隙"）。这里把外边距收掉，星标 18×18，
         * 顶部只留卡片自己的 4 DIP 内边距 —— 星标紧贴右上角，菜单也短一截。 */
        if (menu.HideTitle) HeaderRow.Margin = new Thickness(0);

        string hint = (menu.Hint ?? "").Trim();
        MenuHintText.Text = hint;
        MenuHintText.Visibility = !menu.HideTitle && hint.Length > 0 ? Visibility.Visible : Visibility.Collapsed;

        // 最多 12 条：再多的部分根本按不到，直接截断
        int count = Math.Min(menu.Items.Count, GestureMenuDef.MaxItems);
        _entries = new List<GestureMenuEntry>(count);
        for (int i = 0; i < count; i++)
        {
            GestureMenuItem item = menu.Items[i];
            _entries.Add(new GestureMenuEntry(item, i, ResolveTitle(item, actionTitleOf)));
        }

        ItemList.ItemsSource = _entries;

        /* 列数（v1.9.38）：Columns >= 2 才把一级列表换成网格排。
         *
         * ★ 只换 ItemsPanel，**不换控件**：容器还是 ListBoxItem，所以悬停 / 按下 /
         * 选中、方向键上下、1..9 快选、二级展开全都照旧 —— 真正的差别只有"一行摆几个"。
         * Columns == 1 时这一行整个不执行，ItemsPanel 一个字节都不动，
         * 老用户升级后看到的仍然是原来那一列（硬约束，自检里有一条结构断言盯它）。
         *
         * UniformGrid 是**行优先**（左→右、再下一行），恰好等于 1..9 的编号顺序；
         * 换成列优先的话按 5 会跳到别处 —— 这正是"看着对、其实错位"的那一类坑。 */
        if (GestureMenuDef.UseGridLayout(menu.Columns))
            ApplyGridPanel(GestureMenuDef.ColumnsFor(menu.Columns, _entries.Count));

        bool empty = _entries.Count == 0;
        ItemList.Visibility = empty ? Visibility.Collapsed : Visibility.Visible;
        EmptyText.Visibility = empty ? Visibility.Visible : Visibility.Collapsed;

        // 一级卡片进面板；顺手给每一行标上层级、把"是不是文件夹"的探测排到后台。
        SetupBaseLevel();

        Deactivated += OnDeactivated;

        /* 星标的兜底出口（v1.7.74）：只要抬起落在星标矩形里就提交，
         * 不依赖 ButtonBase 的"按下必须到达按钮"这个前提。见 CommitFavorite 的注释。 */
        PreviewMouseLeftButtonUp += OnWindowPreviewLeftUp;

        // 先把 HWND 建出来：没有它就没有 PresentationSource，
        // 也就拿不到"物理像素 → DIP"的换算矩阵（和 QbarWindow 一个做法）。
        new WindowInteropHelper(this).EnsureHandle();

        /* ★ 窗口一建出来就登记成"自家菜单"（v1.7.49）。
         *
         * 以前这一步在 OnLoaded 里做，而 Show() 到 Loaded 之间是有窗口期的：
         * 那段里 CursorOverOwnWindow() 认不出这是自家窗口，点在菜单上的第一下
         * 会被当成手势起笔吞掉（再补发一次合成点击）—— 用户体感就是"第一下点了没反应"。
         * 窗口越重（样式/图标/DPI 换算）这个窗口期越长。 */
        RegisterOwnWindow();
        Closed += (_, _) =>
        {
            UnregisterOwnWindow();
            /* 不管从哪条路关的（SafeClose / 直接 Close / 外部 Dismiss），
             * 窗口一没，会话就必须落闸 —— 否则钩子会按一份已经不存在的几何继续判。 */
            MenuSession.Close(SessionGeneration);
        };

        // 先摆一次（这时还没排版，只知道光标在哪，估个位置），
        // Loaded 里拿到真实尺寸后再精确夹一次。
        PlaceAtCursor();
    }

    /// <summary>用户点中的那条；Esc / 点别处收起来时为 null。</summary>
    public GestureMenuItem? Selected { get; private set; }

    /* ── 列数（v1.9.38）────────────────────────────────────────────── */

    /// <summary>真正生效的网格列数；0 = 没换排布（仍是原来那一列 ListBox）。</summary>
    internal int GridColumnsApplied { get; private set; }

    /// <summary>自检用：一级条目，顺序就是数字键 1..9 的顺序（第 4 项 ← 按 4）。</summary>
    internal IReadOnlyList<GestureMenuEntry> EntriesForTest => _entries;

    /// <summary>
    /// 把一级列表的排布换成 N 列网格。
    ///
    /// `ItemsPanelTemplate` 不是 FrameworkElement，没有可绑定的钩子，
    /// 只能用 <see cref="FrameworkElementFactory"/> 现搭一个 —— 这也正是 WPF 给
    /// "代码里定排布"留的那条路。`Rows` 保持 0：行数让 UniformGrid 按列数自己算，
    /// 3 列 5 项就是 3+2，不会出现空列把第 4 项挤到别处。
    /// </summary>
    private void ApplyGridPanel(int columns)
    {
        var factory = new FrameworkElementFactory(typeof(UniformGrid));
        factory.SetValue(UniformGrid.ColumnsProperty, columns);
        factory.SetValue(UniformGrid.RowsProperty, 0);
        ItemList.ItemsPanel = new ItemsPanelTemplate(factory);
        GridColumnsApplied = columns;
    }

    /* ── 诊断计数（v1.7.41）──────────────────────────────────────────
     * 「点了没反应」只有两种：WPF 压根没收到鼠标消息，或者收到了但判定/执行错了。
     * 这两个计数把两种情形分开 —— `--menu-diag` 和附加菜单交互自检都看它们。
     * 生产路径里没人读，纯记账。 */
    internal int DiagDownCount { get; private set; }
    internal int DiagUpCount { get; private set; }
    internal int DiagActivateCount { get; private set; }

    /// <summary>
    /// 用户点的是右上角的收藏星标（此时 <see cref="Selected"/> 为 null）。
    ///
    /// 为什么不在这里直接弹收藏对话框：那个对话框要读地址栏/目录，属于"收藏"这条链路的
    /// 事；菜单窗只管"用户点了什么"，执行留给 <see cref="GestureService"/> —— 和条目
    /// 选中后交给 <c>InvokeAction</c> 是同一个分工。
    /// </summary>
    public bool FavoriteRequested { get; private set; }

    /// <summary>
    /// 用户点了一个文件夹：菜单**自己**把资源管理器打开了（路径归一化、明确报错都在窗里做），
    /// 调用方不要再走一遍 <c>openFile</c> 动作 —— 否则会开两个窗口。
    /// </summary>
    public bool FolderOpenRequested { get; private set; }

    /// <summary>弹菜单时抓到的上下文快照（没有星标时为 null）。</summary>
    public Core.Qbar.FavoriteTarget? Favorite => _favorite;

    /// <summary>
    /// 旧签名（v1.5.1 那版）：只有"有没有文件"这一维。
    /// 新代码请用 <see cref="MarkForegroundTarget"/> —— 它还知道"前台是不是一个真程序"，
    /// 决定的是「打开文件所在位置」在认不出文件时还亮不亮（v1.7.9）。
    /// </summary>
    public void MarkForegroundFile(string fileName, bool favorited, bool hasFile)
        => MarkForegroundTarget(fileName, favorited, hasFile, actionable: hasFile, processName: "");

    /// <summary>
    /// 预热 / 点击后识别回来了：把"当前文件叫什么 / 是不是已经在收藏里 / 这个程序能不能定位"
    /// 补到顶部入口上。
    ///
    /// <paramref name="actionable"/> 是 v1.7.9 新增的那一维：**前台是个真程序**就够了 ——
    /// 认不出文件时「打开文件所在位置」会退一步打开这个程序自己的 exe 目录，
    /// 所以这一条不再要求 hasFile。第二行小字要说清楚点下去会打开什么：
    /// 有文件写文件名，没文件写「weixin.exe 所在文件夹」，桌面/资源管理器才写"没有打开文件"。
    /// </summary>
    public void MarkForegroundTarget(string fileName, bool favorited, bool hasFile, bool actionable, string processName)
    {
        string proc = (processName ?? "").Trim();
        string programNote = proc.Length > 0
            ? Loc.F("{0} 所在文件夹", proc)
            : Loc.T("这个程序所在文件夹");

        foreach (GestureMenuEntry entry in _entries)
        {
            string action = entry.Item.Action ?? "";
            if (string.Equals(action, "favoriteForegroundFile", StringComparison.OrdinalIgnoreCase))
            {
                /* 收藏那一路**必须有文件**：收藏一个"程序目录"没有意义。 */
                entry.UpdateFavoriteGlyph(favorited);
                entry.SetEnabled(hasFile);
                entry.UpdateNote(hasFile
                    ? (favorited ? Loc.T("已在收藏中") : fileName)
                    : Loc.T("前台没有打开文件"));
            }
            else if (string.Equals(action, "revealForegroundFile", StringComparison.OrdinalIgnoreCase))
            {
                entry.SetEnabled(actionable);
                entry.UpdateNote(!actionable
                    ? Loc.T("前台没有打开文件")
                    : (hasFile && fileName.Length > 0 ? fileName : programNote));
            }
        }
    }

    /// <summary>
    /// 在鼠标位置弹出菜单，返回用户点中的条目（关掉没选就是 null）。
    /// </summary>
    /// <param name="menu">要弹出的菜单。</param>
    /// <param name="actionTitleOf">动作 id → 中文标题，给没写 Title 的条目兜底。</param>
    /// <param name="owner">可选宿主窗口，有就跟着它走（模态）。</param>
    /// <param name="favorite">可选：中键菜单的上下文快照（有它才显示收藏星标）。</param>
    public static GestureMenuItem? Pick(GestureMenuDef menu, Func<string, string?> actionTitleOf,
        Window? owner = null, Core.Qbar.FavoriteTarget? favorite = null)
    {
        var window = new GestureMenuWindow(menu, actionTitleOf, favorite);
        if (owner != null) window.Owner = owner;
        window.ShowDialog();
        return window.Selected;
    }

    // ── 定位 ────────────────────────────────────────────────────────

    /// <summary>物理像素 → 本窗口当前所在显示器 DPI 下的 DIP。</summary>
    private Matrix DeviceToDip()
    {
        if (PresentationSource.FromVisual(this) == null) return Matrix.Identity;
        /* 直接用 DPI 缩放拼矩阵：CompositionTarget.TransformFromDevice 在不同
         * WPF 版本里既能是 MatrixTransform 也见过直接给 Matrix，写死哪一个都可能编不过。 */
        DpiScale dpi = VisualTreeHelper.GetDpi(this);
        if (dpi.DpiScaleX <= 0 || dpi.DpiScaleY <= 0) return Matrix.Identity;
        return new Matrix(1 / dpi.DpiScaleX, 0, 0, 1 / dpi.DpiScaleY, 0, 0);
    }

    // ── 事件 ────────────────────────────────────────────────────────

    private void OnLoaded(object sender, RoutedEventArgs e)
    {
        // 这时 ActualWidth/Height 才是真尺寸：混 DPI 下按真实尺寸夹一次才准
        PlaceAtCursor();
        _ready = true;
        _shownAt = Environment.TickCount64;

        /* 悬停要等光标真的动过才武装（v1.7.48）：菜单就在光标处弹出，
         * 光标天生压在一行上，不挡这一拍就会"什么都没动、右边自己炸开一张卡片"。 */
        _hoverArmed = false;
        if (InputPlus.Core.Interop.NativeMethods.GetCursorPos(out InputPlus.Core.Interop.NativeMethods.POINT openAt))
            _openCursor = openAt;

        // 第一条默认选中：回车就能执行，用户不动鼠标也走得通
        if (_entries.Count > 0)
        {
            ItemList.SelectedIndex = 0;
            ItemList.ScrollIntoView(_entries[0]);
        }

        ItemList.Focus();
        Keyboard.Focus(ItemList);

        // 悬停判定走轮询（见 EvaluateHover）：窗口会因为"多了一级"而整体挪位，
        // 靠 MouseEnter/Leave 记账在挪位那一拍必然算错。
        StartHoverPump();

        /* 自己算"用户正在点的窗口"：手势引擎要据此把菜单上的点击原样放行
         * （否则左键会被当成手势起笔吞掉，菜单永远收不到点击）。
         * v1.7.49 起这一步挪到构造函数里了（见 EnsureHandle 之后），这里只补几何。 */
        PublishHitSnapshot();

        /* 明文诊断（%TEMP%\inputplus-menu.log）：出问题时一眼看出窗口有没有真的
         * 上屏、有没有拿到激活、几条。少了这一行，加密日志里只剩"已弹出"一句。 */
        Core.Windows.MenuTrace.Write($"show: 条数={_entries.Count} IsActive={IsActive} " +
                                     $"at={Left:0},{Top:0} {ActualWidth:0}x{ActualHeight:0} 悬停={_hoverEnabled}");
    }

    private void OnDeactivated(object? sender, EventArgs e)
    {
        // 点别处就收（和系统菜单一致）。
        // 刚弹出来的那一瞬间可能先收到一次 Deactivated（激活还没走完），
        // 那时关掉就成了"菜单一闪就没"，所以等排版完才认。
        if (StayOpenForTest) return;
        if (!_ready || _committed || _closing) return;

        /* 再给 400ms 的宽限：Show() 之后那一次激活切换（无论 ForceForeground 成没成）
         * 都可能先送来一条 WA_INACTIVE；用户真去点别处不可能这么快。
         * 少了这一条，前台抢不到时菜单会"闪一下就没了"，和没弹一样。 */
        if (Environment.TickCount64 - _shownAt < 400) return;
        SafeClose();
    }

    /// <summary>
    /// 关窗，但**绝不重入、绝不把异常漏到界面线程**。
    ///
    /// WPF 的 <c>Close()</c> 会在内部触发激活切换，Deactivated 里再调一次就是
    /// "在窗口关闭期间 Close()" 的 <see cref="InvalidOperationException"/>。
    /// 三条关窗路径（失去激活 / Esc / 选中条目）全部走这里。
    /// </summary>
    private void SafeClose()
    {
        if (_closing) return;
        _closing = true;
        /* 会话先落闸：钩子线程下一拍就不再把这颗键当成"菜单的"，
         * 免得窗口已经进关闭流程、外面还按旧几何吞点击。 */
        /* 代号为 0 说明这份窗口没拿到会话（构造/Show 之前就出错）：
         * 此时**不能**调 Close(0) —— 那是强制收，会把下一份刚开好的菜单会话一起收掉，
         * 于是新菜单还在屏上、会话却已关闭，钩子不再 fail-open，星标点不动、鼠标像死了。 */
        if (SessionGeneration > 0) MenuSession.Close(SessionGeneration);
        /* 键鼠闸门也先还：Close() 万一卡住，Closed 不会来，层就会一直停着。 */
        ReleasePopupGate();
        try { StopHoverPump(); } catch { /* 窗口都没了 */ }
        try { Close(); }
        catch (InvalidOperationException) { /* 已经在关闭流程里：WPF 自己收尾 */ }
        catch (Exception ex) { InputPlus.Core.CoreLog.Swallow(ex, "附加菜单：关闭窗口"); }

        /* 关完还留在屏上 = 这一份是残骸：Topmost 的窗口盖在那儿，
         * 用户点哪里都点不到真正的东西（现场"左右键失效"）。藏掉，别留着挡道。 */
        try
        {
            if (IsVisible)
            {
                InputPlus.Core.CoreLog.Warn("[附加菜单] Close() 之后窗口仍然可见，强制隐藏");
                Hide();
            }
        }
        catch (Exception ex) { InputPlus.Core.CoreLog.Swallow(ex, "附加菜单：强制隐藏"); }
    }

    /// <summary>
    /// 不管现在处于什么状态，把它从屏幕上弄走（残骸清理用）。
    /// 不改 <see cref="Selected"/> / <see cref="DialogResult"/>，只做"别挡着用户"。
    /// </summary>
    internal void ForceDismiss()
    {
        /* 代号为 0 = 这份窗口没拿到会话（异常路径）；此时用强制收，别把会话留在"开着"。 */
        if (SessionGeneration > 0) MenuSession.Close(SessionGeneration);
        else MenuSession.Close();
        ReleasePopupGate();
        try { StopHoverPump(); } catch { }
        _closing = true;
        try { if (IsVisible) Hide(); } catch (Exception ex) { InputPlus.Core.CoreLog.Swallow(ex, "附加菜单：强制藏窗"); }
    }

    /// <summary>
    /// 外部判据（钩子里的几何判定 / 前台巡检）说"该收了" → 走正常关窗这条完整路径。
    ///
    /// 为什么不是 ForceDismiss：那条路只 Hide，不触发 <c>Closed</c>，
    /// <c>_middleMenu</c> 就一直是旧值（下一次弹菜单会先撞上"上一份残骸"分支）。
    /// 这里必须走 Close()，让 Closed 把会话状态清干净。
    ///
    /// 只能从界面线程调（调用方用 Ui() 派过来）。
    /// </summary>
    internal void DismissFromOutside() => SafeClose();

    /// <summary>
    /// 把键盘焦点落到列表上（Esc / 1..9 / ↑↓ 全靠它）。
    ///
    /// 为什么单独拎出来：抢前台现在是异步的（v1.7.50），窗口 Show 的时候可能还不是前台，
    /// 那一刻 <see cref="Keyboard.Focus"/> 是空转；等后台线程真抢到了，必须由界面线程
    /// 再补一次 —— 跨线程调 SetFocus 是不生效的。
    /// </summary>
    internal void FocusItemsForInput()
    {
        try
        {
            if (!IsVisible || _closing) return;
            ItemList.Focus();
            Keyboard.Focus(ItemList);
        }
        catch (Exception ex) { InputPlus.Core.CoreLog.Swallow(ex, "附加菜单：补键盘焦点"); }
    }

    /// <summary>
    /// 提交之后起一份"保险"：1.2 秒还看得见就无条件藏掉。
    ///
    /// 为什么不用 Close() 而是 Hide()：走到了保险这一步，说明正常关窗这条路已经不可信
    /// （可能正卡在 shell / COM 里）。此时**把窗口从屏幕上弄走**才是用户要的，
    /// 销毁留给 GC 与 Closed 流程，绝不再去碰一次可能卡住的 Close()。
    /// </summary>
    private void ArmCloseGuard()
    {
        if (_closeGuard != null) return;
        var timer = new System.Windows.Threading.DispatcherTimer(
            TimeSpan.FromMilliseconds(1200), System.Windows.Threading.DispatcherPriority.Send, (_, _) =>
            {
                try { _closeGuard?.Stop(); } catch { }
                _closeGuard = null;
                if (!IsVisible) return;
                InputPlus.Core.CoreLog.Warn("[附加菜单] 提交后 1.2 秒窗口仍在屏上 → 强制隐藏（正常关窗这条路没走完）");
                ForceDismiss();
            }, Dispatcher);
        _closeGuard = timer;
        timer.Start();
    }

    // ── 点击 ────────────────────────────────────────────────────────

    /// <summary>
    /// 记下"这一下按在哪一行"（v1.7.39）。
    ///
    /// 只记状态、不改变任何行为（不 Handled、不选中）。**松手时以它为准**：
    /// 悬停展开会在光标右边新开一张卡片，用户手一动，抬起就落在新卡片上 ——
    /// 只看抬起那一刻的位置，执行的就会是"另一个人"。
    /// </summary>
    private void OnEntryMouseDown(object sender, MouseButtonEventArgs e)
    {
        DiagDownCount++;
        _pressLevel = -1;
        _pressRow = null;
        _pressOnExpand = false;
        _pressAt = default;
        _hasPressAt = false;

        if (sender is not ListBox list) return;
        _pressLevel = LevelOf(list)?.Index ?? -1;
        _pressRow = RowOf(list, e.OriginalSource);
        _pressOnExpand = IsExpandButton(e.OriginalSource);
        Core.Windows.MenuTrace.Write($"down: WPF 收到（第 {_pressLevel + 1} 级）");

        /* 按下的**屏幕坐标**也要记：松手时拿它算位移，判断这一下是"点"还是"拖"。 */
        try
        {
            if (InputPlus.Core.Interop.NativeMethods.GetCursorPos(out InputPlus.Core.Interop.NativeMethods.POINT p))
            {
                _pressAt = p;
                _hasPressAt = true;
            }
        }
        catch { /* 取不到坐标：只影响"拖"的判定，不影响点击 */ }
    }

    /// <summary>
    /// 松手：**以按下那一刻的那一行为准**（v1.7.39，判定见 MenuClickPolicy）。
    ///
    /// 不拿"抬起时命中的行"当执行对象 —— 那是现场那个 bug 的来源：
    /// 悬停刚展开的子卡片盖在光标上，抬起命中的是它，点开的却是"另一个人"。
    /// 只保留一条否决：按下到松手之间明显拖动过（&gt; 8px）就不算点击。
    /// </summary>
    private void OnEntryClick(object sender, MouseButtonEventArgs e)
    {
        DiagUpCount++;
        long wpfTick = Environment.TickCount64;
        if (wpfTick - Interlocked.Read(ref _lastHandledClickTick) < 400)
        {
            /* 40ms 轮询那条路已经先认下这一下了（它看到的是系统键状态，
             * 比消息队列早）。同一个物理点击不能执行两次。 */
            ClearPress();
            e.Handled = true;
            return;
        }
        ListBoxItem? pressed = _pressRow;
        int pressLevel = _pressLevel;
        bool onArrow = _pressOnExpand;
        bool hasPressAt = _hasPressAt;
        int dx = 0, dy = 0;
        if (hasPressAt)
        {
            try
            {
                if (InputPlus.Core.Interop.NativeMethods.GetCursorPos(out InputPlus.Core.Interop.NativeMethods.POINT up))
                {
                    dx = up.X - _pressAt.X;
                    dy = up.Y - _pressAt.Y;
                }
                else hasPressAt = false;
            }
            catch { hasPressAt = false; }
        }
        ClearPress();

        GestureMenuEntry? entry = pressed?.DataContext as GestureMenuEntry;
        MenuLevel? level = entry != null ? _levels.Find(l => l.Index == pressLevel) : null;
        bool click = true;

        if (entry != null && level != null)
        {
            /* ★ 只有**真的量到位移**才判"这是拖，不是点"（v1.7.40）。
             *
             * 以前这里是 `ShouldActivate(hasPressAt, dx, dy)`，而没有坐标就等于
             * **一票否决** —— 取不到坐标的场合是真实存在的（按下那一刻前台还在别的
             * 程序 / UIPI 挡了 GetCursorPos / 会话切走），代价是"点了完全没反应"，
             * 日志还骗人地写成"移动了 0,0px"。
             * 拿不到坐标 = 没有证据说明他在拖 → 按点击处理。 */
            click = !hasPressAt || Core.Gestures.MenuClickPolicy.ShouldActivate(true, dx, dy);
        }
        else
        {
            /* ★ 兜底：没有按下记录就用**抬起那一刻**命中的那一行（老代码的行为）。
             *
             * 为什么必须有这一条：按下记录依赖 `PreviewMouseLeftButtonDown` 真的送到
             * 我们手上 —— 窗口刚被激活的第一下、或者别处把按下吃掉时，它是空的。
             * 上一版在这里直接 `return`，结果就是"点了没反应"，而悬停轮询紧接着
             * 补一记展开，用户看到的是"点了它却把二级目录展开了"。
             * 少判一次"拖"顶多多执行一行；"点了没反应"则是整个功能不可用。 */
            if (sender is ListBox list)
            {
                level = LevelOf(list);
                if (RowOf(list, e.OriginalSource) is { } row && row.DataContext is GestureMenuEntry fallback)
                {
                    entry = fallback;
                    pressed = row;
                    onArrow = IsExpandButton(e.OriginalSource);
                    InputPlus.Core.CoreLog.Info($"[附加菜单] 没有按下记录，按抬起位置兜底：{entry.Title}");
                }
            }
        }

        e.Handled = true;

        /* ★ 几何兜底（v1.7.41）：事件源不在任何一行上，但光标**明明压在某一行**上。
         *
         * 现场（2026-11-30 20:50 实测）：这一下按在行中心，`e.OriginalSource` 却是
         * ScrollViewer —— 因为窗口在这一下之前刚被"补上文件名"的预热撑大/挪过位，
         * 光标落在卡片的投影留白上。事件路由认的是元素，用户认的是眼睛看到的行。
         * 按光标位置再命中一次，两种判据取其一即可。 */
        if (entry == null || level == null)
        {
            try
            {
                if (InputPlus.Core.Interop.NativeMethods.GetCursorPos(out InputPlus.Core.Interop.NativeMethods.POINT at))
                {
                    MenuLevel? geo = LevelContaining(at);
                    if (geo != null && TryEntryAt(geo, at, out ListBoxItem? geoRow, out GestureMenuEntry? geoEntry) &&
                        geoEntry != null && geoRow != null)
                    {
                        entry = geoEntry;
                        level = geo;
                        pressed = geoRow;
                        onArrow = IsOverExpandButton(geoRow, at);
                        Core.Windows.MenuTrace.Write($"click: 事件源没命中行，按光标几何兜底 →「{geoEntry.Title}」");
                    }
                }
            }
            catch (Exception ex) { InputPlus.Core.CoreLog.Swallow(ex, "附加菜单：几何兜底"); }
        }

        if (entry == null || level == null)
        {
            /* ★ 点卡片空白 = 关菜单（v1.7.49）。
             *
             * 以前这里直接 return：用户点在大卡片的空白处（或投影边上）时，
             * 菜单既没有反应、也不会消失 —— 而卡片越大，"空白"就越大。
             * 80 条子目录时卡片能有 87% 屏高，等于整屏"点了没反应"。
             *
             * 唯一例外是滚动条：那里是"我要滚"，不是"我要关"。 */
            bool onScrollBar = IsInsideScrollBar(e.OriginalSource);
            InputPlus.Core.CoreLog.Info($"[附加菜单] 点击没命中任何一行（空白{(onScrollBar ? " / 滚动条" : "")}）");
            Core.Windows.MenuTrace.Write(
                $"click: 没命中任何一行（空白{(onScrollBar ? "/滚动条" : "")}）→ {(onScrollBar ? "不动" : "收菜单")}");
            if (!onScrollBar) SafeClose();
            return;
        }

        Core.Windows.MenuTrace.Write($"click: 行=「{entry.Title}」 第{level.Index + 1}级 kind={entry.Kind} " +
                                     $"按下记录={(_pressRow != null ? "有" : "无")} 坐标={(hasPressAt ? $"{dx},{dy}" : "缺")} " +
                                     $"箭头={onArrow} 判为点击={click}");

        if (!click)
        {
            /* 拖了一下：不执行任何东西。只在"按住移动"时出现，用户没瞄准，
             * 替他猜反而更糟。 */
            InputPlus.Core.CoreLog.Info($"[附加菜单] 按下后移动了 {dx},{dy}px（超过 {Core.Gestures.MenuClickPolicy.MaxSlopPx}px）→ 不当作点击");
            return;
        }
        /* 点在箭头按钮上：只展开，不跳转。
         * 触屏没有 hover，这是它唯一的下钻入口（用户需求 F 的"由箭头专门负责展开"）。
         * 必须在 Preview 里吃掉：让 Button 自己收 Click 的话，
         * 同一拍 ListBox 的 PreviewMouseLeftButtonUp 会先把它当成"点行"。 */
        Interlocked.Exchange(ref _lastHandledClickTick, wpfTick);
        if (onArrow)
        {
            InputPlus.Core.CoreLog.Info($"[附加菜单] 点击箭头：只展开「{entry.Title}」（第 {level.Index + 1} 级）");
            OpenChildLevel(level, entry, focusChild: true);
            return;
        }

        Activate(level, entry);
    }

    private void ClearPress()
    {
        _pressLevel = -1;
        _pressRow = null;
        _pressOnExpand = false;
        _hasPressAt = false;
    }

    /// <summary>点在右上角的星标：关掉菜单，把"这次要收藏什么"交回给调用方。</summary>
    private void OnFavoriteClick(object sender, RoutedEventArgs e)
    {
        e.Handled = true;
        CommitFavorite();
    }

    /// <summary>
    /// 星标提交（**唯一出口**）：Button.Click 与窗口级兜底都走这里。
    ///
    /// ★ 2026-12-03：星标"点了完全没反应"，而同一份菜单里的行是好的。
    /// 行那条路走的是 <c>ListBox.PreviewMouseLeftButtonUp</c>（只要抬起就能干活），
    /// 星标走的是 <c>Button.Click</c> —— 它要求**按下那一下**真的到过按钮上
    /// （ButtonBase 靠按下时的鼠标捕获决定要不要触发 Click）。
    /// 现场日志里抬起到了、按下没到，于是行能点、星标永远点不动。
    ///
    /// 兜底放在窗口级 PreviewMouseLeftButtonUp：只要抬起落在星标矩形里就提交，
    /// 不再依赖 ButtonBase 的捕获状态。_committed 是幂等的，两条路不会各执行一次。
    /// </summary>
    private void CommitFavorite()
    {
        if (_committed || _favorite == null) return;

        _committed = true;
        Selected = null;
        FavoriteRequested = true;
        Core.Windows.MenuTrace.Write("star: 提交收藏 → 关菜单，交给宿主弹收藏对话框");

        ArmCloseGuard();

        try { DialogResult = true; }
        catch (InvalidOperationException) { SafeClose(); }
    }

    /// <summary>
    /// 星标兜底：窗口级抬起。判据 = "指针确实在星标上"。
    ///
    /// 为什么不用 <c>Button.Click</c>：见 <see cref="CommitFavorite"/> 的注释。
    /// 这里用 IsMouseOver + 几何两种判据取或 —— 悬停在本进程窗口里是可靠的
    /// （鼠标移动事件照常到达），几何判据再兜一层 4 DIP 的抖动容差。
    /// </summary>
    private void OnWindowPreviewLeftUp(object sender, MouseButtonEventArgs e)
    {
        if (e.ChangedButton != MouseButton.Left) return;
        if (_committed || _closing || _favorite == null) return;
        if (FavoriteButton.Visibility != Visibility.Visible) return;

        bool over;
        try
        {
            over = FavoriteButton.IsMouseOver || IsOverFavoriteButton(e.GetPosition(this));
        }
        catch (Exception ex)
        {
            InputPlus.Core.CoreLog.Swallow(ex, "附加菜单：星标命中判定");
            over = false;
        }

        Core.Windows.MenuTrace.Write($"star: window-up over={over} committed={_committed} closing={_closing}");
        if (!over) return;

        e.Handled = true;
        CommitFavorite();
    }

    private bool IsOverFavoriteButton(Point windowPoint)
    {
        Point origin = FavoriteButton.TranslatePoint(new Point(0, 0), this);
        if (double.IsNaN(origin.X) || double.IsNaN(origin.Y)) return false;
        if (FavoriteButton.ActualWidth <= 0 || FavoriteButton.ActualHeight <= 0) return false;

        var rect = new Rect(origin, new Size(FavoriteButton.ActualWidth, FavoriteButton.ActualHeight));
        rect.Inflate(4, 4);      // 18×18 很小，给手指/鼠标一两像素的容差
        return rect.Contains(windowPoint);
    }

    /// <summary>自检用：星标中心（窗口坐标）。</summary>
    internal Point FavoriteButtonCenterForTest()
    {
        Point origin = FavoriteButton.TranslatePoint(new Point(0, 0), this);
        return new Point(origin.X + FavoriteButton.ActualWidth / 2,
                         origin.Y + FavoriteButton.ActualHeight / 2);
    }

    /// <summary>
    /// 自检用：把"窗口级抬起"按窗口坐标喂进去（不造真实鼠标事件）。
    /// 走的是和 <see cref="OnWindowPreviewLeftUp"/> 完全相同的判定与提交路径。
    /// </summary>
    internal bool SimulateWindowLeftUpForTest(Point windowPoint)
    {
        if (_committed || _closing || _favorite == null) return false;
        if (FavoriteButton.Visibility != Visibility.Visible) return false;
        if (!IsOverFavoriteButton(windowPoint)) return false;

        CommitFavorite();
        return true;
    }

    /// <summary>
    /// 悬停事件只留个空壳：真正的悬停判定在 <see cref="EvaluateHover"/> 里按 40ms 轮询。
    ///
    /// 为什么不用 MouseEnter/Leave 记账：菜单每多一级就会整体挪位（右边放不下要往左让），
    /// 那一拍鼠标相对卡片的位置已经变了，Enter/Leave 的顺序完全不可靠 ——
    /// 靠它收合会出现"斜着移过去就把子菜单关了"或"鼠标回来了还关着"。
    /// </summary>
    private void OnRowMouseEnter(object sender, MouseEventArgs e) { }

    private void OnRowMouseLeave(object sender, MouseEventArgs e) { }

    // ── 键盘 ────────────────────────────────────────────────────────

    private void OnPreviewKeyDown(object sender, KeyEventArgs e)
    {
        switch (e.Key)
        {
            case Key.Escape:
                e.Handled = true;
                /* 用户要求：Esc 收起**整条展开链**（不是一层一层收）。
                 * 链已经收完了再按一次才关菜单。 */
                if (LevelCount > 1) { CloseLevelsAbove(0, moveFocus: true); return; }
                SafeClose();
                return;

            case Key.Enter:
                e.Handled = true;
                ActivateFocused();
                return;

            case Key.Right:
                e.Handled = true;
                ExpandFocused();
                return;

            case Key.Left:
                e.Handled = true;
                if (LevelCount > 1) CloseLevelsAbove(LevelCount - 2, moveFocus: true);
                return;

            case Key.Up:
                e.Handled = true;
                MoveSelection(-1);
                return;

            case Key.Down:
                e.Handled = true;
                MoveSelection(1);
                return;

            case Key.Tab:
                e.Handled = true;
                MoveLevelFocus(Keyboard.Modifiers.HasFlag(ModifierKeys.Shift) ? -1 : 1);
                return;
        }

        int digit = DigitOf(e.Key);
        if (digit > 0 && digit <= _entries.Count)
        {
            e.Handled = true;
            Activate(_levels[0], _entries[digit - 1]);
        }
    }

    /// <summary>1..9 与小键盘 1..9；别的键返回 0。</summary>
    private static int DigitOf(Key key)
    {
        // Key 里 D0..D9、NumPad0..NumPad9 各自连续，按整数比较比写 18 个 case 清楚
        int code = (int)key;
        if (code >= (int)Key.D1 && code <= (int)Key.D9) return code - (int)Key.D0;
        if (code >= (int)Key.NumPad1 && code <= (int)Key.NumPad9) return code - (int)Key.NumPad0;
        return 0;
    }

    // ── 执行 ────────────────────────────────────────────────────────

    /// <summary>
    /// 回车 / 点击 / 数字键的公共出口。一行到底干什么，全看这一行**是什么**。
    ///
    /// ── 两条路互不吞并（v1.7.39，用户明确要求）──────────────────
    ///   · 悬停 → **只**展开它的下一级（预览）；
    ///   · 点击 → 只要这一行指向一个目录（一级、二级、任意级），**一律在资源管理器打开**；
    ///     其它行就是执行它自己的动作。
    /// 顺序是"先判目录、再判父项"：以前父项判断排在前面，一个既能展开又指向目录的行
    /// 会被当成纯父项，点了只展开 —— 现场那句"点了文件夹它把二级目录展开了"就是这个。
    /// </summary>
    private void Activate(MenuLevel level, GestureMenuEntry entry)
    {
        if (_committed) return;
        DiagActivateCount++;

        string? folder = EntryFolderPath(entry);
        InputPlus.Core.CoreLog.Info($"[附加菜单] 激活行：{entry.Title} · kind={entry.Kind} · " +
                                    $"目录={(folder ?? "无")} · action={entry.Item.Action} · 第 {level.Index + 1} 级");
        Core.Windows.MenuTrace.Write($"activate: 「{entry.Title}」 kind={entry.Kind} " +
                                     $"folder={folder ?? "无"} action={entry.Item.Action} " +
                                     $"enabled={entry.Item.Enabled}");

        switch (entry.Kind)
        {
            case GestureMenuEntry.EntryKind.Loading:
            case GestureMenuEntry.EntryKind.Note:
                return;

            case GestureMenuEntry.EntryKind.Error:
                if (entry.RetryTarget != null) StartFolderLoad(entry.RetryTarget, fresh: true);
                return;
        }

        /* 文件夹：**跳转优先于展开**（用户需求 B）。
         * 悬停已经把它展开了也不影响 —— 点行就是打开资源管理器。
         * 判据同时看 FolderPath 与"这一行本身是不是 openFile + 真目录"，
         * 所以后台探测还没跑完的那几百毫秒里点下去也是打开，而不是展开。 */
        if (folder is { Length: > 0 })
        {
            entry.FolderPath ??= folder;
            _ = JumpToFolderAsync(entry);
            return;
        }

        /* 纯父项（「历史记录」「命令」这种没有动作、只用来下钻的）：点了只展开。 */
        if (entry.Kind == GestureMenuEntry.EntryKind.Parent)
        {
            OpenChildLevel(level, entry, focusChild: true);
            return;
        }

        /* 没有动作的父项（历史记录/命令里万一出现）：点了只展开，不执行。 */
        if (entry.Children.Count > 0 && string.IsNullOrWhiteSpace(entry.Item.Action))
        {
            OpenChildLevel(level, entry, focusChild: true);
            return;
        }

        /* 置灰的条目不能执行：键盘回车与 1..9 快选都能把它选中，
         * 而这两颗入口在前台没有文件时按下去什么也做不了 ——
         * 执行等于给用户一个"按了没反应"。 */
        if (!entry.Item.Enabled) return;

        _committed = true;
        Selected = entry.Item;

        /* 提交之后窗口必须走掉（见 ArmCloseGuard 的注释）。
         * 先上保险，再尝试正常关窗 —— 顺序不能反。 */
        ArmCloseGuard();

        // ShowDialog 打开时用 DialogResult 收场（调用方拿得到 true）；
        // 非模态打开时设 DialogResult 会抛，只能直接关。
        try
        {
            DialogResult = true;
        }
        catch (InvalidOperationException)
        {
            SafeClose();
        }
    }

    /// <summary>
    /// 这一行指向的目录（没有就是 null）。
    ///
    /// 三条来源，按可信度排：
    ///   ① <see cref="GestureMenuEntry.FolderPath"/> —— 后台探测 / 子级枚举已经确认过的；
    ///   ② <c>Kind == Folder</c> —— 枚举出来的子文件夹，路径就在 Arg 上；
    ///   ③ 其它（含还没探测完的 openFile）：返回 null，交给动作去开 ——
    ///      `openFile` 对文件和目录都认，绝不在这里猜"它是不是目录"。
    ///
    /// 只做字符串处理，**不碰磁盘**：这个函数跑在点击回调里（界面线程）。
    /// </summary>
    internal static string? EntryFolderPath(GestureMenuEntry entry)    {
        if (entry.FolderPath is { Length: > 0 } known) return known;

        if (entry.Kind != GestureMenuEntry.EntryKind.Folder) return null;

        string arg = (entry.Item.Arg ?? "").Trim();
        if (arg.Length == 0) return null;
        return FolderOpen.Normalize(arg);
    }

    /// <summary>自检入口：判据本体就是 <see cref="EntryFolderPath"/>，不另写一份。</summary>
    internal static string? EntryFolderPathForTest(GestureMenuEntry entry) => EntryFolderPath(entry);

    /// <summary>
    /// 用户点了一个目录、但资源管理器没能打开（给宿主弹提示用；菜单可能已经关了）。
    /// </summary>
    public event Action<string>? FolderOpenFailed;

    /// <summary>
    /// 点目录 → 在资源管理器里打开，成功才关菜单。
    ///
    /// 为什么**异步**：网络路径的 <c>Directory.Exists</c> 能阻塞好几秒，
    /// 放在 UI 线程上就是"点了以后整个菜单卡死"。这里在后台线程判定 + 启动，
    /// 期间把那一行置灰（<c>SetBusy</c>）防重复点击；失败就恢复并写一行红字，
    /// 菜单不关 —— 用户能立刻看到原因、也能再点一次。
    ///
    /// ★ v1.7.40：**加一道硬时限**。这条链在"提权 + 借 shell 之手"
    /// （Shell.Application / SHOpenFolderAndSelectItems）时可能**永远不返回**：
    /// 那两个 shell 调用本身不可取消。老代码一直等它，于是菜单挂在屏上、
    /// 那一行一直转圈、资源管理器一个都没开 —— 用户看到的就是"点了卡死/没反应"。
    /// 现在 700ms 还没回来就**先把菜单关掉**，启动留在后台跑完；
    /// 真失败再补一条提示，绝不让用户对着一个不动的菜单干等。
    /// </summary>
    private async System.Threading.Tasks.Task JumpToFolderAsync(GestureMenuEntry entry)
    {
        if (_committed || entry.FolderPath is not { Length: > 0 } folder) return;

        InputPlus.Core.CoreLog.Info($"[附加菜单] 打开文件夹：{folder}（第 {entry.Level + 1} 级）");
        entry.SetBusy(true);
        entry.ClearFailure();

        System.Threading.Tasks.Task<FolderOpen.LaunchResult> launch =
            System.Threading.Tasks.Task.Run(() => FolderOpen.TryLaunch(folder));

        /* 等它，但**最多 700ms**。限时到了不算失败：启动在后台继续，
         * 只是菜单不再等它（用户要的是"文件夹开出来"，不是"看它转圈"）。 */
        System.Threading.Tasks.Task first = await System.Threading.Tasks.Task.WhenAny(
            launch, System.Threading.Tasks.Task.Delay(700));

        if (!ReferenceEquals(first, launch))
        {
            InputPlus.Core.CoreLog.Warn($"[附加菜单] 打开文件夹超过 700ms 没返回，先把菜单收掉：{folder}");
            CloseAfterFolderAccepted();
            _ = launch.ContinueWith(t =>
            {
                if (t.IsCompletedSuccessfully && t.Result.Ok) return;
                string why = t.IsCompletedSuccessfully ? t.Result.Error : (t.Exception?.GetBaseException().Message ?? "未知错误");
                InputPlus.Core.CoreLog.Warn($"[附加菜单] 后台打开文件夹失败：{folder} — {why}");
                try { FolderOpenFailed?.Invoke(why); } catch { }
            }, System.Threading.Tasks.TaskScheduler.Default);
            return;
        }

        FolderOpen.LaunchResult result;
        try
        {
            result = await launch;
        }
        catch (Exception ex)
        {
            result = FolderOpen.LaunchResult.Fail(folder, ex.Message);
        }

        if (_closing || _committed) return;

        if (!result.Ok)
        {
            entry.SetBusy(false);
            entry.ShowFailure(result.Error);
            InputPlus.Core.CoreLog.Warn($"[附加菜单] 打开文件夹失败：{result.Error}");
            try { FolderOpenFailed?.Invoke(result.Error); } catch { }
            return;
        }

        InputPlus.Core.CoreLog.Info($"[附加菜单] 打开文件夹：已交给资源管理器 {result.Target}");
        CloseAfterFolderAccepted();
    }

    /// <summary>目录已经交出去了：关菜单（不再等任何后台活儿）。</summary>
    private void CloseAfterFolderAccepted()
    {
        _committed = true;
        FolderOpenRequested = true;
        Selected = null;
        ArmCloseGuard();
        try { DialogResult = true; }
        catch (InvalidOperationException) { SafeClose(); }
        catch (Exception ex) { InputPlus.Core.CoreLog.Swallow(ex, "附加菜单：关窗（目录已打开）"); SafeClose(); }
    }

    // ── 行/卡片查找的小工具 ─────────────────────────────────────────

    /// <summary>
    /// 从命中的元素往上找出它所属的那一行。
    /// 不用 VisualTreeHelper 手写循环：命中的可能是 Run（不是 Visual），
    /// <c>ItemsControl.ContainerFromElement</c> 两种情况都认。
    /// </summary>
    private static ListBoxItem? RowOf(ListBox list, object? source)
        => source is DependencyObject element
            ? ItemsControl.ContainerFromElement(list, element) as ListBoxItem
            : null;

    /// <summary>命中的元素是不是滚动条（拖它=要滚，不是要关菜单）。</summary>
    private static bool IsInsideScrollBar(object? source)
    {
        var node = source as DependencyObject;
        int guard = 0;
        while (node != null && guard++ < 16)
        {
            if (node is System.Windows.Controls.Primitives.ScrollBar) return true;
            node = node is Visual or System.Windows.Media.Media3D.Visual3D
                ? VisualTreeHelper.GetParent(node)
                : LogicalTreeHelper.GetParent(node);
        }
        return false;
    }

    /// <summary>命中的元素是不是行尾那颗展开箭头。</summary>
    private static bool IsExpandButton(object? source)
    {
        var node = source as DependencyObject;
        int guard = 0;
        while (node != null && guard++ < 12)
        {
            if (node is Button button && Equals(button.Tag, "expand")) return true;
            node = node is Visual or System.Windows.Media.Media3D.Visual3D
                ? VisualTreeHelper.GetParent(node)
                : LogicalTreeHelper.GetParent(node);
        }
        return false;
    }

    /// <summary>条目上显示的文字：写了 Title 就用它，否则用动作标题兜底。</summary>
    private static string ResolveTitle(GestureMenuItem item, Func<string, string?> actionTitleOf)
    {
        if (!string.IsNullOrWhiteSpace(item.Title)) return item.Title.Trim();

        if (!string.IsNullOrWhiteSpace(item.Action))
        {
            string? fromAction = actionTitleOf(item.Action);
            if (!string.IsNullOrWhiteSpace(fromAction)) return fromAction!.Trim();
        }

        return Loc.T("（还没选动作）");
    }
}


