using System;
using System.Collections.Generic;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Media.Imaging;
using System.Windows.Shapes;
using System.Windows.Threading;
using InputPlus.Core;
using InputPlus.Core.Bar;
using InputPlus.Core.Glass;
using InputPlus.Core.Icons;
using InputPlus.Core.Interop;

namespace InputPlus.UI.Windows;

/// <summary>
/// 「划词横条」窗口：一行引擎图标，点一下就拿着刚才选中的文字去执行。
///
/// 三条硬约束，每一处实现都在为它们让路：
///   一、**绝不能抢前台焦点**。用户正选中文字在复制/粘贴，横条一弹就把焦点抢走，
///       后续的 Ctrl+V 会打到横条上而不是他原来的窗口。所以窗口是
///       <c>WS_EX_NOACTIVATE | WS_EX_TOOLWINDOW | WS_EX_TOPMOST</c>，
///       并且 <c>ShowActivated=false</c>（见 <see cref="OnSourceInitialized"/>）。
///   二、**只 Hide 不 Close**。关过的 WPF 窗口不能再 Show —— Qbar 那边为此专门写过
///       兜底重建（见 AppHost.ShowQbar 的注释）。这里一开始就不关，代价只是常驻一个隐藏窗口。
///   三、**窗口本身不认识引擎逻辑**。它只负责"把给定的条目画出来、把点击报上去"，
///       执行与收起策略全在 <see cref="BarService"/>。这样 <c>--bar-demo</c> 可以
///       用同一个窗口演一遍，而不必伪造一个完整的 AppHost。
///
/// v1.8 起它还会自己处理三件纯交互的事（都不落盘、不执行）：
///   ① 长按 400ms 拖动排序 —— 判定在 <see cref="BarDrag"/>，这里只管计时与补间；
///   ② Shift 点选 + 松手后整批执行 —— 状态在 <see cref="BarSelection"/>；
///   ③ 右端 <c>≡</c> 打开网格页 —— 只发事件，开窗是宿主的活。
/// </summary>
public partial class SelectionBarWindow : Window, IBarSurface
{
    /// <summary>点了某个引擎，或"执行 Shift 选中的这一批"。由宿主决定执行与收起。</summary>
    public event Action<IReadOnlyList<BarEngineItem>>? PickedMany;

    /// <summary>用户点了右端 <c>≡</c>：请宿主打开网格页。</summary>
    public event Action? GridRequested;

    /// <summary>用户拖完了顺序（新的名字列表，按显示顺序）。</summary>
    public event Action<IReadOnlyList<string>>? Reordered;

    private readonly DispatcherTimer _hoverTimer;
    private readonly DispatcherTimer _autoHideTimer;
    private readonly DispatcherTimer _glassTimer;

    /// <summary>长按计时器。<c>DispatcherTimer</c> 而不是 <c>Task.Delay</c>：
    /// 它跑在界面线程上，Tick 来的那一刻窗口状态（是否已松手、鼠标在哪儿）都是准的；
    /// <c>Task.Delay</c> 回来时窗口可能已经收起、甚至已经被 Hide 过一轮了。</summary>
    private readonly DispatcherTimer _pressTimer;

    /// <summary>提示条自动关闭（2 秒）。拖拽中的提示不走它（那个要一直挂到松手）。</summary>
    private readonly DispatcherTimer _hintTimer;

    private BarEngineItem? _hoverItem;
    private BarSettings _settings = new();
    private IReadOnlyList<BarEngineItem> _items = Array.Empty<BarEngineItem>();
    private string _text = "";
    private IntPtr _hwnd = IntPtr.Zero;
    private IntPtr _glass = IntPtr.Zero;
    private bool _glassOk;
    private bool _glassWarned;

    /// <summary>上一次下发给磨砂层的着色。渐隐时它要跟着变，但只在真变了才下发 ——
    /// 每帧都 SetParams 等于每秒 30 次重建合成参数。</summary>
    private uint _glassTintApplied;

    /// <summary>视觉上的一排格子（顺序 == <see cref="_items"/> 的顺序）。</summary>
    private readonly List<BarCell> _cells = new();

    /// <summary>一个格子的宽（含左右空隙）。拖拽的位移全按它算。</summary>
    private double _cellW = 38;

    /// <summary>
    /// 每一格的左边缘相对 <c>ItemsHost</c> 的偏移，以及它自己的宽度。
    ///
    /// 为什么不能再用 <c>i * _cellW</c>：v1.8.15 起列表里可以有**分隔线**
    /// （Quick Achieve 的 <c>|</c>），它只占 7px 而不是一整格。
    /// 一旦格子不等宽，"第几格"和"第几个像素"就不再是同一个乘以常数的关系 ——
    /// 拖动落点、让位补间、边缘高亮三处都要按这两张表算，否则
    /// 用户把分隔线拖过之后，松手会落到隔壁那一格。
    /// </summary>
    private readonly List<double> _slotLeft = new();
    private readonly List<double> _slotWidth = new();

    /// <summary>分隔线占的宽度（1px 线 + 两侧各 3px 呼吸位）。</summary>
    private const double SepWidth = 7;

    /// <summary>图标格的圆角（底板圆角 − 2）。<see cref="BarSettings.Corner"/> 变了才重算。</summary>
    private int _gridCorner = 8;

    /// <summary>
    /// 这次弹出的时刻，用来算「渐隐延迟」。
    ///
    /// 为什么不用计时器：延迟到了之后要判"指针还在不在条上"，
    /// 而那个判定本来就是 200ms 一次的巡检（<see cref="CheckPointerAway"/>）。
    /// 再挂一个 Delay 计时器只会多一处状态、多一点关不干净的机会。
    /// </summary>
    private DateTime _shownAt = DateTime.UtcNow;

    /// <summary>按下的那一条（松手时若没进入拖拽，就是它被执行/被 Shift 选中）。</summary>
    private BarEngineItem? _pressItem;
    private int _pressIndex = -1;
    private Point _pressStart;

    /// <summary>长按计时器还可以开火吗。鼠标一动超过 4px 就置 false（手抖不算长按）。</summary>
    private bool _pressArmed;

    /// <summary>是否已进入拖拽（松手时这一下必须被吞掉，不能再执行）。</summary>
    private bool _dragging;

    /// <summary>拖拽中，被拖那一条当前落在第几格。</summary>
    private int _dragSlot;

    /// <summary>Shift 选中集合（收起时清空）。</summary>
    private readonly BarSelection _selection = new();

    /// <summary>
    /// 网格页/面板开着的时候横条不许自动收（见 <see cref="HoldOpen"/>）。
    ///
    /// v1.8.16 起是**计数式**的：持有者有两个（面板窗口自己、以及
    /// <c>AppHost.Windows.ShowBarGrid</c> 的异常兜底），而释放只有窗口 <c>Closed</c> 一处。
    /// 用 <c>bool</c> 的话"多 acquire 一次"看不出来 —— 一旦将来有人多 acquire 一次
    /// 又漏掉一次 release，横条就会永远不收起，而现场没有任何异常可看。
    /// </summary>
    private readonly BarHoldCounter _hold = new();

    /// <summary>
    /// "指针离横条多远"的巡检（200ms 一次）。
    ///
    /// 为什么不用 <c>MouseLeave</c>：横条是 <c>WS_EX_NOACTIVATE</c> 且
    /// <c>AllowsTransparency</c>，指针从它边上掠过时 MouseEnter/Leave 会成对猛闪，
    /// 每闪一次就要么提前收起、要么续命一次，两个方向都会错。而"距离"是个
    /// 连续量，200ms 采一次既不抖也不需要事件。
    /// </summary>
    private readonly DispatcherTimer _awayTimer;

    /// <summary>
    /// 自动收起计时器的时长来源（秒），0 = 不收起。
    ///
    /// ⚠ v1.8.8 之前这里是写死的 <c>AutoHideMs = 3000</c>，而且**只在弹出时启动一次**、
    /// 途中任何鼠标动作都不会重置 —— 用户把指针移到某个引擎上准备点，3 秒一到条就没了。
    /// 那是"横条好像闪了一下就消失"的直接原因，和设置里开着还是关着无关。
    /// </summary>
    private const int IdleDefaultsSecs = 5;

    /// <summary>悬停多久弹小提示。160ms 是"移过去就出来"与"划过不闪"的折中。</summary>
    private const int HoverDelayMs = 160;

    /// <summary>补间时长。120ms：短到"顺手"，长到能看清谁让位给了谁。</summary>
    private const int DragAnimMs = 120;

    public SelectionBarWindow()
    {
        InitializeComponent();

        _hoverTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(HoverDelayMs) };
        _hoverTimer.Tick += (_, _) => { _hoverTimer.Stop(); ShowTip(); };

        _autoHideTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(IdleDefaultsSecs) };
        /* Tick 里要再判一次"指针还在不在条上"：计时器起跑之后指针可能刚好移过来了，
         * 而那一刻没人会替我们 Stop 它（MouseEnter 不可靠，理由见 _awayTimer）。 */
        _autoHideTimer.Tick += (_, _) =>
        {
            _autoHideTimer.Stop();
            if (IsPointerInside()) { RestartAutoHide(); return; }
            HideBar();
        };

        _awayTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(200) };
        /* 同一个巡检管两件事：渐隐（要不要淡下去）与移远收起。
         * 两件事的判据都是"指针此刻在不在条上"，分成两个计时器只会让它们不同步。 */
        _awayTimer.Tick += (_, _) => { UpdateDim(); CheckPointerAway(); };

        /* 磨砂层是"外部画面 → 原生合成 → 贴到本窗口"的一条独立管线，
         * 它不会自己跟着 WPF 重绘，必须按帧推一轮。33ms ≈ 30fps，
         * 静态横条不需要更高；高了只是白烧 GPU。 */
        _glassTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(33) };
        _glassTimer.Tick += (_, _) => PumpGlass();

        _pressTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(400) };
        _pressTimer.Tick += (_, _) => OnLongPressTick();

        _hintTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(2000) };
        _hintTimer.Tick += (_, _) => { _hintTimer.Stop(); if (!_dragging) HideHint(); };

        /* 点窗口空白处也要能收起（图标没铺满时边缘有 padding）。 */
        MouseRightButtonUp += (_, e) => { e.Handled = true; ShowRecent(); };
        PreviewKeyDown += (_, e) =>
        {
            if (e.Key != Key.Escape) return;
            e.Handled = true;
            /* 拖拽中按 Esc = **取消这次排序**并回到原顺序（我们只在松手时落盘，
             * 所以"还原"就是把这些位移动画清零）。没在拖拽才收起整条。 */
            if (_dragging) { CancelDrag(); return; }
            HideBar();
        };

        /* 拖拽与点击都在窗口这一层收口（Preview，隧道路由）。
         * 为什么不在每个格子上收 MouseLeftButtonUp：拖拽时鼠标早就离开原格子了，
         * 事件会落到别的格子上，于是"从第 1 个拖到第 5 个松手"会被第 5 个格子
         * 当成"点了我" —— 用户排个序，结果开了一串网页。 */
        PreviewMouseMove += OnWindowMouseMove;
        PreviewMouseLeftButtonUp += OnWindowLeftUp;
        LostMouseCapture += (_, _) => { _pressTimer.Stop(); _pressArmed = false; };

        /* ≡ 固定格：悬停高亮 + 点开网格页。 */
        GridCell.MouseEnter += (_, _) =>
        {
            if (_dragging) return;
            GridCell.Background = ResBrush("Brush.OverlayRowHover", Color.FromArgb(0x33, 0xFF, 0xFF, 0xFF));
            ShowHint(BarStrings.GridTip);
        };
        GridCell.MouseLeave += (_, _) =>
        {
            GridCell.Background = Brushes.Transparent;
            if (!_dragging) HideHint();
        };
        GridCell.MouseLeftButtonUp += (_, e) =>
        {
            e.Handled = true;
            GridRequested?.Invoke();
        };

        /* 窗口是 NOACTIVATE 的，正常不会走到这里；留着只为兜底（例如它被人为激活）。 */
        /* 横条是 WS_EX_NOACTIVATE，正常情况根本不会被 Deactivate；这条留着是为了
         * 万一被别的程序抢了激活态时"重新起跑收起计时"，而不是无条件启动一个
         * 固定时长的计时器（那会把用户设的"不自动收起"覆盖掉）。 */
        Deactivated += (_, _) => RestartAutoHide();
    }

    /// <summary>当前承载的条目（自检 / 演示用）。</summary>
    public IReadOnlyList<BarEngineItem> CurrentItems => _items;

    /// <summary>当前持有的文字（点搜索类引擎时用）。</summary>
    public string CurrentText => _text;

    /// <summary>GetWindowRect 用的句柄。0 = 还没建出来。</summary>
    public IntPtr Handle => _hwnd;

    /// <summary>视觉格子数（引擎数 + 右端那个 ≡）。验收按它核"≡ 没占 Items 名额"。</summary>
    public int VisualCellCount => _cells.Count + BarLayout.TrailingCells;

    /// <summary>当前 Shift 选中了几个（演示/自检用）。</summary>
    public int SelectionCount => _selection.Count;

    /// <summary>一个格子的宽（含左右空隙）。<c>--bar-shot</c> 拿它当"排版有没有顶歪"的基准值。</summary>
    internal double CellWidth => _cellW;

    /// <summary>
    /// 每个视觉格子在 <see cref="Root"/> 坐标系里的中心点，从左到右；**最后一个是右端 ≡**。
    ///
    /// 为什么放在窗口里、而不是让 <c>--bar-shot</c> 自己遍历视觉树：格子类型
    /// <c>BarCell</c> 是私有的，外面遍历只能靠"猜哪个 Border 是图标格"—— 一旦
    /// 以后多包一层 StackPanel，猜法就全错。这里给的是布局的同一份数据源，
    /// 取样点永远跟真实排版同步。
    ///
    /// 没排过版（还没 Show 过、宽高为 0）的格子返回 <see cref="double.NaN"/>：
    /// 调用方据此跳过取样，而不是把 (0,0) 当成"左上角有一格"。
    /// </summary>
    internal IReadOnlyList<Point> CellCentersForShot()
    {
        Root.UpdateLayout();
        var centers = new List<Point>(_cells.Count + BarLayout.TrailingCells);
        foreach (BarCell cell in _cells) centers.Add(CenterOf(cell.Cell));
        centers.Add(CenterOf(GridCell));
        return centers;

        Point CenterOf(FrameworkElement element)
        {
            if (element == null) return new Point(double.NaN, double.NaN);
            double w = element.ActualWidth;
            double h = element.ActualHeight;
            if (w <= 0 || h <= 0) return new Point(double.NaN, double.NaN);
            return element.TranslatePoint(new Point(w / 2, h / 2), Root);
        }
    }

    /// <summary>
    /// 仅给 <c>--bar-shot</c> 用：把第 <paramref name="index"/> 格切成"选中"。
    ///
    /// 为什么要这个口子：验收里有一条是"选中描边**不能**把排版顶歪"。这条只能靠
    /// "选中前后量一遍格心"来证 —— 目测 441×52 是看不出一格偏了 2px 的。
    /// 走的是与 Shift 点选完全相同的 <see cref="BarSelection.Toggle"/> +
    /// <see cref="ApplySelectionVisuals"/>，不是另写一条"画个环"的假路径。
    /// </summary>
    /// <returns>真的种上了才返回 true（已被上限拒掉时返回 false）。</returns>
    internal bool SelectForShot(int index)
    {
        if (index < 0 || index >= _cells.Count) return false;
        if (!_selection.Toggle(_cells[index].Item.Name)) return false;
        ApplySelectionVisuals();
        UpdateLayout();
        return true;
    }

    // ── 弹 / 收 ──
    /// <summary>
    /// 在 <paramref name="anchor"/>（**屏幕物理像素**，即 GetCursorPos 的坐标系）附近弹出。
    /// </summary>
    public void ShowBar(
        string text,
        NativeMethods.POINT anchor,
        IReadOnlyList<BarEngineItem> items,
        BarSettings settings)
    {
        _text = text ?? "";
        _items = items ?? Array.Empty<BarEngineItem>();
        _settings = settings ?? new BarSettings();
        _settings.EnsureDefaults();

        /* 每次弹出都是"新的一次使用"：Shift 选中与拖拽残留一律清掉。
         * 不清的话，用户上次选了 5 个没执行就点了别处，下次弹出仍是那 5 个亮着，
         * 他随手一点就同时开了 5 个 —— 他会认为这个条"自己乱开东西"。 */
        _selection.Clear();
        ResetDragState();

        ApplyLook();
        RebuildItems();

        if (!IsVisible)
        {
            /* 先用系统 DPI 粗算一次位置再 Show：直接 Show() 会先在默认位置闪一帧，
             * 对于"跟着鼠标弹出来"的东西，那一帧的位置跳变非常刺眼。 */
            PlaceWindow(anchor, systemDpiOnly: true);
            Show();
        }

        UpdateLayout();
        /* 有了 HWND 之后 DPI 才是这个监视器的真实值（多屏 DPI 不同），
         * 所以布局算完再定位一次。 */
        PlaceWindow(anchor, systemDpiOnly: false);

        StartGlass();
        PumpGlass();
        _glassTimer.Start();
        _awayTimer.Start();
        RestartAutoHide();

        /* 浮现：默认淡入 140ms，关掉「界面动画」就是瞬间出现。
         * ★ 必须把 _shownAt 记在这里而不是构造里：渐隐延迟是从**这一次弹出**算的，
         *   横条一天弹五十次，构造只发生一次 —— 用构造时刻算，第二次起延迟永远是"已经过了"。 */
        _shownAt = DateTime.UtcNow;
        BeginOpacity(1.0, _settings.Animations ? 0.0 : double.NaN);
        /* 与淡入同时跑：往上浮 4px + 涨 3%（Quick Achieve 的 qs-bar-in）。
         * 两个动画作用在不同属性上（Opacity / RenderTransform），互不覆盖。 */
        BeginEnter();
    }

    /// <summary>
    /// 把 <see cref="SelectionBarWindow.Root"/> 的不透明度动到 <paramref name="target"/>。
    ///
    /// <paramref name="from"/> 只在需要"从某处起步"时给（浮现淡入），平时传 NaN。
    /// 动画结束用 <c>HoldEnd</c> 把值钉在目标上 —— 用 <c>Stop</c> 会**弹回原值**，
    /// 那正好是"淡出之后又忽然全亮"的来源。
    /// </summary>
    private void BeginOpacity(double target, double from)
    {
        try
        {
            Root.BeginAnimation(OpacityProperty, null);

            if (!double.IsNaN(from)) Root.Opacity = from;
            if (Math.Abs(Root.Opacity - target) < 0.005 && double.IsNaN(from))
            {
                Root.Opacity = target;
                return;
            }

            double ms = _settings.Animations ? 160 : 0;
            if (ms <= 0) { Root.Opacity = target; return; }

            var anim = new DoubleAnimation(target, TimeSpan.FromMilliseconds(ms))
            {
                FillBehavior = FillBehavior.HoldEnd,
                EasingFunction = new QuadraticEase { EasingMode = EasingMode.EaseOut },
            };
            Root.BeginAnimation(OpacityProperty, anim);
        }
        catch (Exception ex) { CoreLog.Swallow(ex, "横条透明度过渡"); }
    }

    /// <summary>
    /// 入场：从 <c>translateY(4) scale(.97)</c> 收到 <c>0 / 1</c>，180ms。
    ///
    /// Quick Achieve 的 <c>qs-bar-in</c> 就是这一条。以前这里只有一层淡入
    /// （<see cref="BeginOpacity"/>），横条是"原地变亮"；QA 是"往上浮 4px 的同时涨 3%"，
    /// 观感差别很大 —— 后者像是在鼠标边上"长出来"，前者像一块牌子被点亮。
    ///
    /// 位移**不用**改窗口的 Top：窗口每次弹出都要重新定位（<see cref="PlaceWindow"/>），
    /// 两者打架会互相覆盖。所以走 RenderTransform，只影响绘制、不参与布局，
    /// 也不会把"点外收起"（读窗口矩形）算歪。
    ///
    /// 结束用 <c>HoldEnd</c> + 手动写回 <c>1</c>：动画停在 FillBehavior 上时
    /// 属性值是只读的，下次 <c>BeginAnimation(..., null)</c> 会弹回原位 ——
    /// 真正兜底的是"每次都从 1 重新开始"，见下面那两行。
    /// </summary>
    private void BeginEnter()
    {
        try
        {
            RootScale.BeginAnimation(ScaleTransform.ScaleXProperty, null);
            RootScale.BeginAnimation(ScaleTransform.ScaleYProperty, null);
            RootSlide.BeginAnimation(TranslateTransform.YProperty, null);

            if (!_settings.Animations)
            {
                RootScale.ScaleX = RootScale.ScaleY = 1;
                RootSlide.Y = 0;
                return;
            }

            /* 起点必须在动画**之前**写死：窗口隐藏期间 WPF 不会跑动画，
             * 上次 HoldEnd 留下的末值（1 / 0）会让这一次"从头也不动"。 */
            RootScale.ScaleX = RootScale.ScaleY = 0.97;
            RootSlide.Y = 4;

            var ms = TimeSpan.FromMilliseconds(180);
            var ease = new CubicEase { EasingMode = EasingMode.EaseOut };

            RootScale.BeginAnimation(ScaleTransform.ScaleXProperty,
                new DoubleAnimation(1, ms) { EasingFunction = ease, FillBehavior = FillBehavior.HoldEnd });
            RootScale.BeginAnimation(ScaleTransform.ScaleYProperty,
                new DoubleAnimation(1, ms) { EasingFunction = ease, FillBehavior = FillBehavior.HoldEnd });
            RootSlide.BeginAnimation(TranslateTransform.YProperty,
                new DoubleAnimation(0, ms) { EasingFunction = ease, FillBehavior = FillBehavior.HoldEnd });
        }
        catch (Exception ex) { CoreLog.Swallow(ex, "横条入场动画"); }
    }

    /// <summary>
    /// 「悬停前透明度」+「渐隐延迟」的落地。
    ///
    /// 三条规则，全部只依赖"鼠标在不在条上"，所以不需要任何额外事件：
    ///   · 指针在条上 → 永远全不透明（这是"我要点它"的时刻，淡着等于难按）；
    ///   · 指针不在、且弹出后已过 <see cref="BarSettings.DimDelayMs"/> → 淡到 DimAlpha；
    ///   · DimAlpha = 100 → 这套行为整个关掉，一个像素都不动。
    /// 由 200ms 的巡检驱动（和"鼠标移远就收起"同一个计时器，见 CheckPointerAway）。
    /// </summary>
    private void UpdateDim()
    {
        try
        {
            if (!IsVisible) return;

            /* 面板/网格页开着时不渐隐：那一刻指针在面板上，不在横条上，200ms 巡检
             * 会把横条按 DimAlpha 淡下去 —— 用户会以为"点开面板把横条点没了"。 */
            if (_hold.IsHeld) return;

            double target = 1.0;
            int dim = Math.Clamp(_settings.DimAlpha, 10, 100);
            if (dim < 100 && !IsPointerInside())
            {
                double elapsed = (DateTime.UtcNow - _shownAt).TotalMilliseconds;
                if (elapsed >= Math.Max(0, _settings.DimDelayMs)) target = dim / 100.0;
            }

            if (Math.Abs(Root.Opacity - target) < 0.01) return;
            BeginOpacity(target, double.NaN);
        }
        catch (Exception ex) { CoreLog.Swallow(ex, "横条渐隐"); }
    }

    /// <summary>收起（不销毁，下次还能再 Show）。</summary>
    public void HideBar()
    {
        try
        {
            _hoverTimer.Stop();
            _autoHideTimer.Stop();
            _awayTimer.Stop();
            _glassTimer.Stop();
            _pressTimer.Stop();
            _hintTimer.Stop();
            TipPopup.IsOpen = false;
            RecentPopup.IsOpen = false;

            /* 收起 = 这一轮结束：Shift 选中清空、拖拽还原。
             * 见 ShowBar 里的同一段注释 —— 这条不清，下次弹出就是"上次的选择还在"。 */
            _selection.Clear();
            ResetDragState();
            ApplySelectionVisuals();

            if (_glassOk && _glass != IntPtr.Zero) LiquidGlass.SetVisible(_glass, false);

            /* 收起时把透明度归位：下一次弹出要从"全实"起步。
             * 不复位的话，渐隐过一次的条下次出现时是从 45% 淡上来的（或者干脆不淡），
             * 而这跟用户设的「渐隐延迟」毫无关系 —— 看着就像延迟失效了。 */
            Root.BeginAnimation(OpacityProperty, null);
            Root.Opacity = 1.0;

            base.Hide();
        }
        catch (Exception ex)
        {
            CoreLog.Swallow(ex, "收起划词横条");
        }
    }

    /// <summary>真销毁（程序退出时调）。</summary>
    public void Shutdown()
    {
        try
        {
            _glassTimer.Stop();
            if (_glass != IntPtr.Zero)
            {
                try { LiquidGlass.SetVisible(_glass, false); } catch { /* 退出路径上不再关心 */ }
                LiquidGlass.Destroy(_glass);
                _glass = IntPtr.Zero;
                _glassOk = false;
            }
            Close();
        }
        catch (Exception ex)
        {
            CoreLog.Swallow(ex, "销毁划词横条");
        }
    }

    /// <summary>
    /// 暂停/恢复自动收起。网格页打开期间横条要留在屏幕上（它是网格页的来处），
    /// 恢复时**重新开始**计时 —— 直接 <c>Start()</c> 一个"停了两秒"的计时器，
    /// 它的剩余时间仍按原来的算，会立刻把条收掉。
    /// </summary>
    public void HoldOpen(bool hold)
    {
        if (hold) _hold.Acquire();
        else _hold.Release();

        /* 计时器只认"现在还 held 吗"，不认"这一次是 acquire 还是 release" ——
         * 两个持有者各来一次时，第一次 release 之后条还不能自己收回去。 */
        if (_hold.IsHeld) _autoHideTimer.Stop();
        else RestartAutoHide();
    }

    // ── 外观 ──

    private void ApplyLook()
    {
        int alphaPercent = Math.Clamp(_settings.Alpha, 30, 100);
        byte alpha = (byte)Math.Round(alphaPercent / 100.0 * 255);
        /* 底板：**跟主题走**。
         *
         * 这里以前写死 `#1E1F22`（近黑），而格子里文字用的是 `Brush.OverlayText`
         * —— 浅色主题下那是 `#161A23`，于是"近黑的字压近黑的底"，
         * 划词横条在浅色主题下等于一块看不见内容的黑板。
         * 这不是配色偏好问题，是"弹出来了但读不出是什么"的可用性缺陷。
         *
         * 现在和 Qbar 同一个口径：深色主题近黑、浅色主题近白，
         * 具体不透明度仍由用户那根「不透明度」滑块决定。 */
        bool dark = Theme.ThemeManager.IsDark;
        Color baseFill = dark ? Color.FromRgb(0x1C, 0x1F, 0x27) : Color.FromRgb(0xFF, 0xFF, 0xFF);
        Root.Background = new SolidColorBrush(Color.FromArgb(alpha, baseFill.R, baseFill.G, baseFill.B));
        /* 描边同理：浅色主题下原来那条 `#33FFFFFF` 白描边根本看不见。 */
        Root.BorderBrush = ResBrush("Brush.OverlayBorder", Color.FromArgb(0x1F, 0, 0, 0));
        /* 圆角与内边距都是**用户可调**的（v1.8.8）。
         *
         * v1.8.15 起改成 **Quick Achieve 的同心圆角几何**：
         *   横条外框圆角 = 图标圆角 + 内边距
         * 推导见 QA 的 bar.css：设内边距 p、外框圆角 R，则格子圆角 r = R - p，
         * 反过来"外框 = 格子 + 内边距"才是同心的。以前这里是
         * `Root.CornerRadius = corner` 配 `格子 = corner - 2` —— 方向正好相反：
         * 内边距 6px 时外框 10、格子 8，两条弧差 2px，看着是"各转各的"。
         * 现在内边距 6px → 外框 16、格子 10，弧线平行。
         *
         * 内边距上还有一个 QA 的细节：横向比纵向多 2px（`pad / pad+2`）。
         * 横条两端没有图标，多留一点呼吸位；上下则由图标高度顶住。
         * 单个 CornerRadius 只能给一个值，所以取纵向那个算同心（QA 也是这么做的）。 */
        int corner = Math.Clamp(_settings.Corner, 0, 18);
        int pad = Math.Clamp(_settings.Padding, 0, 12);
        Root.CornerRadius = new CornerRadius(corner + pad);
        Root.Padding = new Thickness(pad + 2, pad, pad + 2, pad);
        _gridCorner = corner;
        GridCell.CornerRadius = new CornerRadius(_gridCorner);

        /* ≡ 与分隔线的尺寸跟着图标走：用户把图标拉到 64 时，
         * 一个 28px 的 ≡ 会被挤成一条缝里的符号，看着像坏了。 */
        int size = Math.Clamp(_settings.IconSize, 16, 64);
        /* 格子宽 = 图标 + 间隙（QA 的 `gap: 3px`）。
         * ★ 这里**不能**另加 margin 去做间距：`_cellW` 同时是拖动排序的步长
         *   （见下面 OnDragMove 里的 BarDrag.TargetIndex(local.X, _cellW, ...)），
         *   格子一旦带外边距，命中的槽位就会往右偏一格。把间隙折进格子宽度，
         *   "格子连续无缝"这个前提就还成立，几何算法一行都不用改。 */
        _cellW = size + 3;
        GridCell.Width = _cellW;
        GridCell.Height = _cellW;
        GridGlyphText.FontSize = Math.Max(12, size * 0.62);
        GridSep.Height = size;
        /* 分隔线两侧的呼吸位也跟着收：QA 那根 `.sep` 是靠父级 gap 撑开的，
         * 这里没有 gap，只能自己给 margin。 */
        GridSep.Margin = new Thickness(Math.Max(2, size / 8), 2, Math.Max(2, size / 8), 2);
    }

    private void RebuildItems()
    {
        ItemsHost.Children.Clear();
        _cells.Clear();
        _slotLeft.Clear();
        _slotWidth.Clear();

        int size = Math.Clamp(_settings.IconSize, 16, 64);

        /* 每加一格就记下它的左边缘与宽度：拖动落点、让位补间都按这两张表算
         * （列表里可能有 7px 的分隔线，格宽不再统一）。 */
        double cursor = 0;
        foreach (BarEngineItem item in _items)
        {
            BarCell cell = BuildEngineCell(item, size);
            _cells.Add(cell);
            ItemsHost.Children.Add(cell.Cell);
            _slotLeft.Add(cursor);
            _slotWidth.Add(cell.Cell.Width);
            cursor += cell.Cell.Width;
        }

        if (_items.Count == 0)
        {
            var empty = new TextBlock
            {
                Text = Loc.T(BarStrings.Empty),
                FontSize = 12,
                Margin = new Thickness(4, 4, 4, 4),
                Foreground = ResBrush("Brush.OverlayTextSecondary", Color.FromRgb(0x9A, 0xA0, 0xAA)),
            };
            ItemsHost.Children.Add(empty);
        }

        ApplySelectionVisuals();
    }

    /// <summary>一个引擎单元格：图标 + 悬停底色 + 选中环 + 点击。用 Border 而不是 Button ——
    /// Button 带着一整套默认模板（边框、焦点虚线框、按下的位移动画），全部要覆盖掉。</summary>
    private BarCell BuildEngineCell(BarEngineItem item, int size)
    {
        /* 分隔线走另一条路：它不是"图标 + 悬停底色 + 选中环"，只是一根竖线。
         * 但**仍然是一个格子** —— 能长按拖动、能被拖出去，和引擎格子同一套交互，
         * 这正是 Quick Achieve 的结构（QA 的 `.sep` 也是 `.engines` 的成员）。 */
        if (BarCatalog.IsSeparator(item)) return BuildSeparatorCell(item, size);

        var cell = new Border
        {
            /* 宽高都用 `_cellW`（= 图标 + 3px 间隙，见 ApplyLook）。
             * 以前这里写 size+10，与 ApplyLook 的 _cellW 是两个各自维护的数字 ——
             * 改一处漏一处的直接后果是"拖动排序时命中槽位偏一格"。 */
            Width = _cellW,
            Height = _cellW,
            /* 圆角 = 用户滑块值本身（`Corner` 现在指**图标圆角**）。
             * 横条外框是 `Corner + Padding`，两者同心 —— 见 ApplyLook 里的推导。 */
            CornerRadius = new CornerRadius(_gridCorner),
            Background = Brushes.Transparent,
            SnapsToDevicePixels = true,
        };

        /* 选中环与圆点是**叠在图标上面**的两层，不参与布局：
         * 放进一个 Grid 里，Grid 的尺寸由外面的 Border 固定住，
         * 所以"选中"前后图标位置一个像素都不动（验收里就有一条"描边没把排版顶歪"）。 */
        var stack = new Grid();
        /* 悬停上浮用这一层（见 BarCell.Lift 的注释）。放在 stack 上而不是 cell 上：
         * cell 的 RenderTransform 已经被拖动排序占着。 */
        var lift = new TranslateTransform();
        stack.RenderTransform = lift;

        BitmapSource? icon = BarCatalog.IconFor(item, size);
        if (icon != null)
        {
            /* 统一图标大小：裁掉透明边，让"看得见的那块"一样大。
             * 见 BarIcons.ContentCropped 的注释 —— 399 个图标画布一样大但主体占比不同，
             * 不裁的话一排图标会高高低低。 */
            if (_settings.UnifyIcons) icon = BarIcons.ContentCropped(icon);

            /* 内缩走 BarCatalog.InsetFor：用户可以在图标编辑器里单独调某一格的
             * 内缩（存 settings.json），数据文件里的 Inset 只是默认值。 */
            double inset = BarCatalog.InsetFor(item);
            stack.Children.Add(new Image
            {
                Source = icon,
                Width = Math.Max(8, size * inset),
                Height = Math.Max(8, size * inset),
                Stretch = Stretch.Uniform,
                SnapsToDevicePixels = true,
            });
        }
        else
        {
            stack.Children.Add(new TextBlock
            {
                Text = item.Initial,
                FontSize = size * 0.5,
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center,
                Foreground = ResBrush("Brush.OverlayText", Colors.White),
            });
        }

        var ring = new Border
        {
            BorderThickness = new Thickness(2),
            CornerRadius = new CornerRadius(_gridCorner),
            BorderBrush = AccentBrush(),
            Visibility = Visibility.Collapsed,
            IsHitTestVisible = false,
        };
        stack.Children.Add(ring);

        var dot = new Ellipse
        {
            Width = 6,
            Height = 6,
            Fill = AccentBrush(),
            HorizontalAlignment = HorizontalAlignment.Right,
            VerticalAlignment = VerticalAlignment.Top,
            Margin = new Thickness(0, 1, 1, 0),
            Visibility = Visibility.Collapsed,
            IsHitTestVisible = false,
        };
        stack.Children.Add(dot);

        cell.Child = stack;

        /* 拖动用 TranslateTransform 平移，**不重建视觉树**：
         * 每帧清空再填一遍 ItemsHost 会闪、会丢鼠标捕获，777 条那种量级更撑不住。
         * 平移的量由 UpdateDragVisuals 统一给（120ms 补间）。 */
        var move = new TranslateTransform();
        cell.RenderTransform = move;

        var visuals = new BarCell
        {
            Item = item,
            Cell = cell,
            Ring = ring,
            Dot = dot,
            Move = move,
            Lift = lift,
        };

        cell.MouseEnter += (_, _) =>
        {
            if (_dragging) return;
            _hoverItem = item;
            cell.Background = ResBrush("Brush.OverlayRowHover", Color.FromArgb(0x33, 0xFF, 0xFF, 0xFF));
            SetLift(visuals, -1.0);
            if (_settings.ShowTooltip) _hoverTimer.Start();
        };
        cell.MouseLeave += (_, _) =>
        {
            if (_dragging) return;
            _hoverTimer.Stop();
            cell.Background = Brushes.Transparent;
            SetLift(visuals, 0.0);
            if (ReferenceEquals(_hoverItem, item))
            {
                _hoverItem = null;
                TipPopup.IsOpen = false;
            }
        };
        cell.MouseLeftButtonDown += (_, e) => BeginPress(visuals, e);

        return visuals;
    }

    /// <summary>
    /// 把某一格的内容层抬到 <paramref name="y"/>（悬停 -1、离开 0）。
    ///
    /// 开「界面动画」时走 130ms 缓出，与 Quick Achieve 的
    /// <c>transition: transform .13s</c> 同一个节奏；关掉就瞬间到位。
    /// </summary>
    private void SetLift(BarCell cell, double y)
    {
        try
        {
            cell.Lift.BeginAnimation(TranslateTransform.YProperty, null);
            if (!_settings.Animations)
            {
                cell.Lift.Y = y;
                return;
            }

            cell.Lift.BeginAnimation(TranslateTransform.YProperty, new DoubleAnimation(
                y, TimeSpan.FromMilliseconds(130))
            {
                EasingFunction = new QuadraticEase { EasingMode = EasingMode.EaseOut },
                FillBehavior = FillBehavior.HoldEnd,
            });
        }
        catch (Exception ex) { CoreLog.Swallow(ex, "横条悬停上浮"); }
    }

    /// <summary>
    /// 一个分隔线格子：7px 宽，里面一根居中的竖线（Quick Achieve 的
    /// <c>.sep { width:1px; height:18px; margin:0 2px }</c>）。
    ///
    /// 高度按 <c>iconSize * 0.64</c> 走，28px 图标下正好 18px —— 与 QA 同一个数，
    /// 也是"线比图标矮一截"的观感来源：等高会显得那根线是另一根图标。
    ///
    /// 它**没有**悬停底色和选中环：线本身太窄，套一圈底色像是一块污点。
    /// QA 也没有（`.sep` 不参与 `.ico:hover`）。
    /// Ring / Dot 仍然给两个 Collapsed 的空对象 —— <see cref="ApplySelectionVisuals"/>
    /// 会无条件写它们的 Visibility，返回 null 会在那里炸掉。
    /// </summary>
    private BarCell BuildSeparatorCell(BarEngineItem item, int size)
    {
        var line = new Border
        {
            Width = 1,
            Height = Math.Max(10, size * 0.64),
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
            Background = ResBrush("Brush.OverlayBorder", Color.FromArgb(0x33, 0, 0, 0)),
            IsHitTestVisible = false,
            SnapsToDevicePixels = true,
        };

        var cell = new Border
        {
            Width = SepWidth,
            Height = _cellW,
            Background = Brushes.Transparent,
            SnapsToDevicePixels = true,
        };
        cell.Child = line;

        var move = new TranslateTransform();
        cell.RenderTransform = move;

        var visuals = new BarCell
        {
            Item = item,
            Cell = cell,
            /* 环与点都不会显示（见上面的说明），但不能是 null。 */
            Ring = new Border { Visibility = Visibility.Collapsed, IsHitTestVisible = false },
            Dot = new Ellipse { Visibility = Visibility.Collapsed, IsHitTestVisible = false },
            Move = move,
            Lift = new TranslateTransform(),
        };

        /* 只挂按下（长按 → 拖动排序），不挂悬停/点击：
         * 它不需要提示条，也不需要"点一下执行"。 */
        cell.MouseLeftButtonDown += (_, e) => BeginPress(visuals, e);

        return visuals;
    }

    /// <summary>一格的全部视觉零件（拖动要一起移动，选中要单独显隐）。</summary>
    private sealed class BarCell
    {
        internal BarEngineItem Item = null!;
        internal Border Cell = null!;
        internal Border Ring = null!;
        internal Ellipse Dot = null!;
        internal TranslateTransform Move = null!;

        /// <summary>
        /// 悬停时把图标整体抬起 1px 的变换（Quick Achieve 的 <c>.ico:hover</c>
        /// 就是 <c>translateY(-1px)</c>）。
        ///
        /// 为什么单独一层、不复用 <see cref="Move"/>：那一个是**拖动排序**的步进量，
        /// 拖动过程中每帧都在被 <c>UpdateDragVisuals</c> 写；悬停和拖动虽然互斥，
        /// 但两条动画挂在同一个属性上，一旦有一个漏停就会互相覆盖，
        /// 表现是"拖完序之后有个图标永远偏着一格"。
        /// 挂在格子的**内容层**（stack）上，两者互不相干。
        /// </summary>
        internal TranslateTransform Lift = null!;
    }

    // ── 按下 / 长按 / 拖动 / 松手 ──

    private void BeginPress(BarCell cell, MouseButtonEventArgs e)
    {
        e.Handled = true;
        if (_dragging) return;

        _pressItem = cell.Item;
        _pressIndex = _cells.IndexOf(cell);
        _pressStart = e.GetPosition(this);
        _pressArmed = true;

        /* 门槛从配置来（250~900），这里再夹一次：手改 settings.json 写 0 时
         * DispatcherTimer 的 Interval 为 0 会变成"每个消息循环都开火"。 */
        _pressTimer.Interval = TimeSpan.FromMilliseconds(Math.Clamp(_settings.LongPressMs, 250, 900));
        _pressTimer.Stop();
        _pressTimer.Start();

        /* 捕获鼠标：拖到窗口外面（甚至拖出屏幕）时才收得到 MouseMove/MouseUp。
         * NOACTIVATE 窗口不激活也能捕获，这正是我们要的。 */
        try { CaptureMouse(); } catch (Exception ex) { CoreLog.Swallow(ex, "横条捕获鼠标"); }
    }

    private void OnLongPressTick()
    {
        _pressTimer.Stop();
        if (!_pressArmed || _pressItem == null) return;
        if (!IsMouseCaptured) return;      /* 已经松手了（LostMouseCapture 之后 Tick 可能还在队列里） */

        _dragging = true;
        _dragSlot = _pressIndex;
        ApplySelectionVisuals();           /* 拖拽期间把选中环藏起来，别和拖动混在一起 */
        ShowHint(BarStrings.DropHint, autoCloseMs: 0);
        UpdateDragVisuals();
        CoreLog.Info("横条：进入拖动排序（" + _pressItem.Name + "）");
    }

    /// <summary>鼠标移动：没到长按时只做"手抖取消"，到了就换算落点。</summary>
    private void OnWindowMouseMove(object sender, MouseEventArgs e)
    {
        if (_pressItem == null && !_dragging) return;

        Point p = e.GetPosition(this);

        if (!_dragging)
        {
            /* ★ 这条不做，正常点击会有一半概率变成拖拽：人手按下去到抬起来
             * 中间总会挪一两个像素，而计时器照样会到 400ms。 */
            if (BarDrag.MovedTooFar(p.X - _pressStart.X, p.Y - _pressStart.Y))
            {
                _pressArmed = false;
                _pressTimer.Stop();
            }
            return;
        }

        Point local = e.GetPosition(ItemsHost);
        int slot = SlotAt(local.X);
        if (slot != _dragSlot)
        {
            _dragSlot = slot;
            UpdateDragVisuals();
        }
        SetEdgeHighlight(BarDrag.AtEdge(_dragSlot, _cells.Count));
        e.Handled = true;
    }

    private void OnWindowLeftUp(object sender, MouseButtonEventArgs e)
    {
        _pressTimer.Stop();
        _pressArmed = false;
        try { ReleaseMouseCapture(); } catch (Exception ex) { CoreLog.Swallow(ex, "横条释放鼠标"); }

        if (_dragging)
        {
            /* ★ 拖拽结束必须**吞掉**这一次抬起：不吞，用户"排个序"
             * 就会顺带执行他在松手位置下面的那个引擎（常常是一串网页）。 */
            e.Handled = true;
            CommitDrag();
            return;
        }

        BarEngineItem? item = _pressItem;
        _pressItem = null;
        _pressIndex = -1;
        if (item == null) return;

        e.Handled = true;
        HandleClick(item);
    }

    /// <summary>
    /// 按鼠标 X 重排：只改每个格子的 <see cref="TranslateTransform"/> 与 ZIndex，
    /// **不动视觉树**。被拖的那条跟着指针走，其余按"让位"规则整体错开一格。
    /// </summary>
    private void UpdateDragVisuals()
    {
        for (int i = 0; i < _cells.Count; i++)
        {
            BarCell cell = _cells[i];
            int slot = SlotOf(i);
            /* 位移按**实际槽位左边缘**算，不再是 `(slot - i) * _cellW`：
             * 列表里可能有分隔线（7px）这种窄格，格宽不再统一，
             * 乘以常数会让被拖的格子落到"少几个像素"的位置上，
             * 松手后的顺序和眼睛看到的对不上。 */
            double target = SlotLeft(slot) - SlotLeft(i);

            if (cell.Move.X.Equals(target)) continue;

            var anim = new DoubleAnimation(target, TimeSpan.FromMilliseconds(DragAnimMs))
            {
                EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut },
                FillBehavior = FillBehavior.HoldEnd,
            };
            cell.Move.BeginAnimation(TranslateTransform.XProperty, anim);

            /* 被拖的那条压在最上面，否则拖过谁就被谁盖住一半。 */
            Panel.SetZIndex(cell.Cell, i == _pressIndex ? 100 : i);
        }
    }

    /// <summary>
    /// 第 <paramref name="slot"/> 格的左边缘（越界时夹到两端）。
    ///
    /// 拖动补间只用它做减法：<c>SlotLeft(slot) - SlotLeft(i)</c> 就是第 i 格
    /// 应该被平移多少。等宽时它等价于 <c>(slot - i) * _cellW</c>，
    /// 一旦列表里有分隔线（7px）就必须按真实偏移算。
    /// </summary>
    private double SlotLeft(int slot)
    {
        if (_slotLeft.Count == 0) return 0;
        if (slot <= 0) return _slotLeft[0];
        if (slot >= _slotLeft.Count) return BarTotalWidth();
        return _slotLeft[slot];
    }

    /// <summary>整排格子的总宽（= 最后一格的右边缘）。</summary>
    private double BarTotalWidth()
    {
        if (_slotLeft.Count == 0) return 0;
        int last = _slotLeft.Count - 1;
        return _slotLeft[last] + _slotWidth[last];
    }

    /// <summary>
    /// 鼠标 X（相对 <c>ItemsHost</c>）应该落到第几格 —— 取**最近格子中心**。
    ///
    /// 这是 <see cref="BarDrag.TargetIndex"/> 的"不等宽"版本：那个函数按
    /// <c>x / cellWidth</c> 取整，前提是所有格子同宽。分隔线只有 7px，
    /// 用除法算出来的槽位会整体右偏，用户拖过第一根线之后就开始落错位置。
    /// 阈值仍然是"走过两个格子的正中间才换位"（最近中心），手感与之前一致。
    /// 格子数量很少（横条最多摆十几个），线性扫一遍的开销可以忽略。
    /// </summary>
    private int SlotAt(double x)
    {
        int n = _slotLeft.Count;
        if (n <= 1) return 0;

        int best = 0;
        double bestDist = double.MaxValue;
        for (int i = 0; i < n; i++)
        {
            double center = _slotLeft[i] + _slotWidth[i] / 2;
            double d = Math.Abs(x - center);
            if (d < bestDist)
            {
                bestDist = d;
                best = i;
            }
        }
        return best;
    }

    /// <summary>视觉第 <paramref name="visualIndex"/> 格现在应该落在第几格（考虑让位）。</summary>
    private int SlotOf(int visualIndex)    {
        if (!_dragging) return visualIndex;
        if (visualIndex == _pressIndex) return _dragSlot;

        if (_dragSlot < _pressIndex && visualIndex >= _dragSlot && visualIndex < _pressIndex) return visualIndex + 1;
        if (_dragSlot > _pressIndex && visualIndex > _pressIndex && visualIndex <= _dragSlot) return visualIndex - 1;
        return visualIndex;
    }

    /// <summary>拖到最左/最右时亮一下边框，表示"松手就放到这里"。</summary>
    private void SetEdgeHighlight(bool on)
    {
        Root.BorderBrush = on
            ? AccentBrush()
            : ResBrush("Brush.OverlayBorder", Color.FromArgb(0x33, 0xFF, 0xFF, 0xFF));
        /* 只换画刷，**不动 BorderThickness 也不动 Alpha**：
         * 改厚度会让整条在拖动中"跳一下"（布局变了），而横条最怕的就是抖。 */
    }

    private void CommitDrag()
    {
        int from = _pressIndex;
        int to = _dragSlot;
        _dragging = false;
        _pressItem = null;
        _pressIndex = -1;
        SetEdgeHighlight(false);
        HideHint();

        if (from < 0 || from >= _items.Count)
        {
            ResetDragState();
            return;
        }

        /* 用 TokenOf 而不是 Item.Name 拼列表：Item.Name 是**给人看的中文名**，
         * 一旦拿它写回 Items，用户自建的 c:xxx / 内置的 g:<id> 就会被替换成名字，
         * 下次 Resolve 找不到同名引擎 → "拖一次顺序，自建引擎就消失了"。
         * 这和 T01 修掉的"改一次透明度集体消失"是同一类问题：写回时丢掉了身份信息。 */
        var names = new List<string>(_items.Count);
        foreach (BarCell c in _cells) names.Add(BarEntries.TokenOf(c.Item));

        List<string> next = BarDrag.Move(names, from, to);
        ResetDragState();

        if (from == to)
        {
            /* 原地放下：什么都不用做（RebuildItems 会把 transform 清零）。 */
            RebuildItems();
            return;
        }

        /* 先更新自己手里的配置对象（下一轮拖拽要按新顺序算 from/to），
         * 再报给宿主落盘 —— 窗口不碰 SettingsStore。 */
        _settings.Items = new List<string>(next);
        _items = BarEntries.Resolve(next, _settings);
        RebuildItems();
        Reordered?.Invoke(next);
        CoreLog.Info($"横条：拖动排序 {from}→{to}，新顺序 {string.Join(" / ", next)}");
    }

    private void CancelDrag()
    {
        CoreLog.Info("横条：Esc 取消拖动排序，顺序保持不变");
        _dragging = false;
        _pressItem = null;
        _pressIndex = -1;
        SetEdgeHighlight(false);
        HideHint();
        ResetDragState();
        ApplySelectionVisuals();
    }

    /// <summary>把所有位移动画清零，选中环按当前选中集合恢复。</summary>
    private void ResetDragState()
    {
        _dragging = false;
        _pressArmed = false;
        _dragSlot = 0;
        _pressTimer.Stop();

        for (int i = 0; i < _cells.Count; i++)
        {
            BarCell cell = _cells[i];
            cell.Move.BeginAnimation(TranslateTransform.XProperty, null);
            cell.Move.X = 0;
            Panel.SetZIndex(cell.Cell, i);
        }
    }

    // ── 点击 / Shift 多选 ──

    /// <summary>
    /// 这一下点击要做什么：Shift 时切换选中（不执行），否则执行"选中的那一批"。
    ///
    /// Shift 用 <c>GetAsyncKeyState</c> **在点击那一刻取**，不缓存：
    /// 缓存在按键事件里会在"横条从不激活、收不到键盘事件"的情况下永远是 false。
    /// </summary>
    private void HandleClick(BarEngineItem item)
    {
        try
        {
            /* 分隔线不是可执行条目：点它什么都不该发生（它只负责分组）。
             * 必须在这里拦住，而不是等 BarExecutor 那层 —— 否则按 Shift 点一下
             * 就会把它算进"本轮并行"里，然后执行时多出一次失败调用。
             * 拖动排序不走这里（那条路是 CommitDrag），所以拖动不受影响。 */
            if (BarCatalog.IsSeparator(item)) return;

            if (ShiftDown())
            {
                if (!_selection.Toggle(item.Name))
                {
                    /* 上限 8：**不让选第 9 个**，而不是选了再拒绝执行 ——
                     * 用户看得见"选不上了"，比"点了执行却什么都没发生"清楚。 */
                    ShowHint(BarStrings.TooMany);
                    return;
                }
                ApplySelectionVisuals();
                if (_selection.Count > 0) ShowHint(BarStrings.MultiHint);
                else HideHint();
                RestartAutoHide();
                CoreLog.Info("横条：Shift 选中 " + _selection.Count + " 个");
                return;
            }

            List<BarEngineItem> plan = BarMultiSelect.Plan(_selection.Names, item);
            PickedMany?.Invoke(plan);
        }
        catch (Exception ex)
        {
            CoreLog.Error("横条点击处理异常：" + item.Name, ex);
        }
    }

    private static bool ShiftDown()
    {
        try { return (NativeMethods.GetAsyncKeyState(0x10) & 0x8000) != 0; }
        catch { return false; }
    }

    /// <summary>把选中状态画出来（环 + 圆点）。</summary>
    private void ApplySelectionVisuals()
    {
        foreach (BarCell cell in _cells)
        {
            bool on = _selection.Contains(cell.Item.Name);
            System.Windows.Visibility v = on ? System.Windows.Visibility.Visible : System.Windows.Visibility.Collapsed;
            cell.Ring.Visibility = v;
            cell.Dot.Visibility = v;
        }
    }

    private void RestartAutoHide()
    {
        _autoHideTimer.Stop();
        if (_hold.IsHeld) return;

        /* 0 是**合法的"别自动收"**，不是"没配置" —— 所以不能写成 `<= 0 ? 默认值 : 原值`。
         * 用户把滑块拉到 0 是明确表达"我要它一直挂着，我自己点掉"。 */
        int secs = _settings.IdleHideSecs;
        if (secs <= 0) return;

        _autoHideTimer.Interval = TimeSpan.FromSeconds(secs);
        _autoHideTimer.Start();
    }

    /// <summary>
    /// 指针此刻是不是"在横条这一带"（含 4px 宽容 + 不依赖 MouseEnter 事件）。
    ///
    /// 两重判定：<see cref="UIElement.IsMouseOver"/> 负责"在窗口内"，
    /// 矩形外扩负责"贴着边缘那一下"（圆角会让最后 1~2px 判到外面）。
    /// </summary>
    private bool IsPointerInside()
    {
        try
        {
            if (IsMouseOver) return true;
            if (_hwnd == IntPtr.Zero) return false;
            if (!NativeMethods.GetCursorPos(out NativeMethods.POINT pt)) return false;
            if (!NativeMethods.GetWindowRect(_hwnd, out NativeMethods.RECT rc)) return false;
            return pt.X >= rc.Left - 4 && pt.X <= rc.Right + 4
                && pt.Y >= rc.Top - 4 && pt.Y <= rc.Bottom + 4;
        }
        catch { return false; }
    }

    /// <summary>
    /// 指针离横条太远就收起 —— "我不需要这条了"的代理信号。
    ///
    /// 阈值来自 <see cref="BarSettings.AwayHidePx"/>，0 = 不启用这一条。
    /// 只算**到矩形的距离**（不在范围内时取最近边的垂距），不是到中心的距离：
    /// 横条是长条形，用中心距会让"在条正下方 30px"这种明明很靠近的位置被判成很远。
    /// </summary>
    private void CheckPointerAway()
    {
        try
        {
            if (!IsVisible || _hold.IsHeld || _dragging) return;

            int px = _settings.AwayHidePx;
            if (px <= 0) return;

            if (IsPointerInside()) return;
            if (_hwnd == IntPtr.Zero) return;
            if (!NativeMethods.GetCursorPos(out NativeMethods.POINT pt)) return;
            if (!NativeMethods.GetWindowRect(_hwnd, out NativeMethods.RECT rc)) return;

            double dx = pt.X < rc.Left ? rc.Left - pt.X : (pt.X > rc.Right ? pt.X - rc.Right : 0);
            double dy = pt.Y < rc.Top ? rc.Top - pt.Y : (pt.Y > rc.Bottom ? pt.Y - rc.Bottom : 0);
            double dist = Math.Sqrt(dx * dx + dy * dy);
            if (dist > px) HideBar();
        }
        catch (Exception ex) { CoreLog.Swallow(ex, "横条指针巡检"); }
    }

    // ── 提示条 ──

    /// <summary>在横条下方显示一行提示。<paramref name="autoCloseMs"/> = 0 表示不自动关（拖拽用）。</summary>
    private void ShowHint(string text, int autoCloseMs = 2000)
    {
        if (string.IsNullOrEmpty(text)) { HideHint(); return; }
        TipText.Text = Loc.T(text);
        TipPopup.HorizontalOffset = 0;
        TipPopup.IsOpen = true;

        _hintTimer.Stop();
        if (autoCloseMs > 0)
        {
            _hintTimer.Interval = TimeSpan.FromMilliseconds(autoCloseMs);
            _hintTimer.Start();
        }
    }

    private void HideHint()
    {
        _hintTimer.Stop();
        TipPopup.IsOpen = false;
    }

    private void ShowTip()
    {
        if (_hoverItem == null) return;
        string tip = _hoverItem.Name;
        if (_hoverItem.IsHotkey && _hoverItem.Hotkey.Length > 0)
            tip += "  (" + _hoverItem.Hotkey + ")";
        else if (_hoverItem.Category.Length > 0)
            tip += "  · " + _hoverItem.Category;

        TipText.Text = tip.Length > 40 ? tip[..39] + "…" : tip;
        TipPopup.HorizontalOffset = 0;
        TipPopup.IsOpen = true;
    }

    private void ShowRecent()
    {
        RecentHost.Children.Clear();

        /* 与面板「最近使用」栏**共用同一段投影**（`BarRecent.For`）：跳过分隔线、
         * 跳过已删引擎名、截到 RecentMax。两处各写一遍的话，下次改一处就分叉，
         * 而分叉的表象是"面板里第一个是百度，右键里第一个是 Google" —— 用户
         * 看不出谁错了，只知道这东西不可信（PRD P0-4 的"同一份数据"）。 */
        var items = BarRecent.For(_settings);

        if (items.Count == 0)
        {
            RecentHost.Children.Add(new TextBlock
            {
                Text = Loc.T(BarStrings.NoRecent),
                FontSize = 12,
                Margin = new Thickness(8, 4, 8, 4),
                Foreground = ResBrush("Brush.OverlayTextSecondary", Color.FromRgb(0x9A, 0xA0, 0xAA)),
            });
        }
        else
        {
            foreach (BarEngineItem item in items)
            {
                var row = new Border
                {
                    CornerRadius = new CornerRadius(6),
                    Padding = new Thickness(8, 5, 8, 5),
                    Background = Brushes.Transparent,
                    Child = new TextBlock
                    {
                        Text = item.Name,
                        FontSize = 12,
                        Foreground = ResBrush("Brush.OverlayText", Colors.White),
                    },
                };
                row.MouseEnter += (_, _) =>
                    row.Background = ResBrush("Brush.OverlayRowHover", Color.FromArgb(0x33, 0xFF, 0xFF, 0xFF));
                row.MouseLeave += (_, _) => row.Background = Brushes.Transparent;
                row.MouseLeftButtonUp += (_, e) =>
                {
                    e.Handled = true;
                    RecentPopup.IsOpen = false;
                    PickedMany?.Invoke(new List<BarEngineItem> { item });
                };
                RecentHost.Children.Add(row);
            }
        }

        RecentPopup.IsOpen = true;
        /* 右键也是"用户在做决定"，不该被 3 秒自动收起打断。 */
        RestartAutoHide();
    }

    /// <summary>取主题画刷，取不到就用兜底色（自检/离屏渲染时主题资源可能还没加载）。</summary>
    private Brush ResBrush(string key, Color fallback)
    {
        try
        {
            if (TryFindResource(key) is Brush b) return b;
        }
        catch (Exception ex) { CoreLog.Swallow(ex, "取主题画刷 " + key); }
        var solid = new SolidColorBrush(fallback);
        solid.Freeze();
        return solid;
    }

    /// <summary>强调色（选中环 / 圆点 / 拖动到边缘时的边框）。</summary>
    private Brush AccentBrush() => ResBrush("Brush.Accent", Color.FromRgb(0x4C, 0x8B, 0xF5));

    // ── 定位 ──

    /// <summary>
    /// 把窗口放到锚点附近：默认在下方、放不下翻到上方、左右越界夹回屏幕内。
    /// 锚点是**物理像素**（GetCursorPos 的坐标系），WPF 的 Left/Top 是 DIP，必须换算。
    /// </summary>
    private void PlaceWindow(NativeMethods.POINT anchor, bool systemDpiOnly)
    {
        try
        {
            double scale = systemDpiOnly ? ShellIcons.SystemDpiScale() : CurrentDpiScale();
            if (scale <= 0 || double.IsNaN(scale)) scale = 1.0;

            double ax = anchor.X / scale;
            double ay = anchor.Y / scale;

            double w = ActualWidth > 0 ? ActualWidth : Math.Max(80, Width);
            double h = ActualHeight > 0 ? ActualHeight : Math.Max(30, Height);

            /* 锚点旁边留一点空隙，别贴住鼠标 —— 贴着的话第一下点击常常落在
             * 光标正下方那一格里（用户本想点别处，结果误触了第一个引擎）。 */
            const double Gap = 14;

            /* 弹出方向（v1.8.8）：默认鼠标下方，用户也可以让它固定在鼠标上方。
             * 无论选哪一边，**放不下时都会翻到另一边** —— 一个按设置画在屏幕外的
             * 横条，比"没按设置画"更糟。 */
            bool wantAbove = string.Equals(_settings.Position, "above", StringComparison.Ordinal);
            double left = ax - w / 2;
            double top = wantAbove ? ay - h - Gap : ay + Gap;

            double vLeft = SystemParameters.VirtualScreenLeft;
            double vTop = SystemParameters.VirtualScreenTop;
            double vRight = vLeft + SystemParameters.VirtualScreenWidth;
            double vBottom = vTop + SystemParameters.VirtualScreenHeight;

            if (top + h > vBottom - 4)
            {
                // 下方放不下（任务栏/屏幕底）：翻到鼠标上方，再留一点空隙
                top = ay - h - Gap;
            }
            else if (top < vTop + 4)
            {
                // 上方放不下（屏幕顶/最大化窗口的标题栏）：翻到鼠标下方
                top = ay + Gap;
            }

            left = Math.Clamp(left, vLeft + 4, Math.Max(vLeft + 4, vRight - w - 4));
            top = Math.Clamp(top, vTop + 4, Math.Max(vTop + 4, vBottom - h - 4));

            Left = left;
            Top = top;
        }
        catch (Exception ex)
        {
            CoreLog.Swallow(ex, "定位划词横条");
        }
    }

    private double CurrentDpiScale()
    {
        try
        {
            if (PresentationSource.FromVisual(this) != null) return VisualTreeHelper.GetDpi(this).DpiScaleX;
        }
        catch (Exception ex) { CoreLog.Swallow(ex, "取横条 DPI"); }
        return ShellIcons.SystemDpiScale();
    }

    // ── 磨砂层 ──

    private void StartGlass()
    {
        if (_glassOk) return;
        try
        {
            if (_hwnd == IntPtr.Zero || !LiquidGlass.Available)
            {
                if (!_glassWarned)
                {
                    _glassWarned = true;
                    CoreLog.Info("划词横条：磨砂层不可用（ipglass.dll 缺失或入口点不匹配），退化为半透明底板");
                }
                return;
            }

            IntPtr g = LiquidGlass.Create();
            if (g == IntPtr.Zero)
            {
                _glassWarned = true;
                CoreLog.Warn("划词横条：磨砂层创建失败：" + LiquidGlass.LastError(IntPtr.Zero));
                return;
            }

            /* AttachQbar 名字里带 qbar，但它只做一件事：记下"这个合成器贴到哪个 HWND"，
             * 对任何分层窗口都通用（见 ipglass 的 attach 实现）。 */
            LiquidGlass.AttachQbar(g, _hwnd);
            /* 第 5 个参数是磨砂层的圆角，必须与底板同一个值 ——
             * 差一两个像素时玻璃的弧会露出底板直角，看着像一层没对齐的膜。 */
            LiquidGlass.SetParams(g, TintArgb(), 0.62f, 0.30f, Math.Clamp(_settings.Corner, 0, 18));
            _glassTintApplied = TintArgb();
            LiquidGlass.SetVisible(g, true);
            _glass = g;
            _glassOk = true;
            CoreLog.Info("划词横条：磨砂层已挂上");
        }
        catch (Exception ex)
        {
            CoreLog.Swallow(ex, "准备横条磨砂层");
        }
    }

    /// <summary>磨砂层的着色。用 0xAARRGGBB —— 与底板同一个色相，但更淡。</summary>
    private uint TintArgb()
    {
        /* 玻璃染色：基色跟主题走，alpha 跟着设置走但压低一档
         * （磨砂层自己也会暗一点，两层叠起来才不至于发黑）。
         *
         * 浅色主题必须用**白雾**：以前不管主题都是 0x1E1F22 深灰，
         * 叠在白色底板上就是一层灰膜，字看着发脏。Qbar 那边早就这么分了
         * （见 ResolveGlassLook 的浅色/深色两支），这里是补上同一件事。 */
        uint baseRgb = Theme.ThemeManager.IsDark ? 0x1E1F22u : 0xFFFFFFu;
        int a = Math.Clamp((int)(_settings.Alpha * 0.7), 20, 90);

        /* ★ 乘上当前的可见度：磨砂层是**原生合成器贴上去的**，不在这棵 WPF 视觉树里，
         * 所以 Root.Opacity 对它一点作用都没有。不跟着淡的话「悬停前透明度」调成
         * 45% 时，图标淡了、底下那块磨砂玻璃仍然实打实 —— 看起来像一层糊在中间的脏膜。 */
        double vis = Math.Clamp(Root?.Opacity ?? 1.0, 0.10, 1.0);
        a = Math.Clamp((int)(a * vis), 8, 90);
        return (uint)((a << 24) | baseRgb);
    }

    private void PumpGlass()
    {
        if (!_glassOk || _glass == IntPtr.Zero) return;
        try
        {
            double scale = CurrentDpiScale();
            if (scale <= 0 || double.IsNaN(scale)) scale = 1.0;

            int x = (int)Math.Round(Left * scale);
            int y = (int)Math.Round(Top * scale);
            int w = (int)Math.Round(ActualWidth * scale);
            int h = (int)Math.Round(ActualHeight * scale);
            if (w < 1 || h < 1) return;

            LiquidGlass.SetRect(_glass, x, y, w, h);

            /* 渐隐/回亮都发生在这条 200ms 巡检里，磨砂层要在下一帧就跟上
             * （见 TintArgb 里那句"玻璃不吃 WPF 的 Opacity"）。 */
            uint tint = TintArgb();
            if (tint != _glassTintApplied)
            {
                LiquidGlass.SetParams(_glass, tint, 0.62f, 0.30f, Math.Clamp(_settings.Corner, 0, 18));
                _glassTintApplied = tint;
            }

            LiquidGlass.SetVisible(_glass, true);
            LiquidGlass.Render(_glass);
        }
        catch (Exception ex)
        {
            CoreLog.Swallow(ex, "渲染横条磨砂层");
        }
    }

    // ── Win32 窗口样式 ──

    protected override void OnSourceInitialized(EventArgs e)
    {
        base.OnSourceInitialized(e);

        /* 分层窗口要透明背景，否则 WPF 会给整块填充一层黑底（和 Qbar 同一个坑）。 */
        if (PresentationSource.FromVisual(this) is HwndSource src)
        {
            src.CompositionTarget.BackgroundColor = Colors.Transparent;
        }

        _hwnd = new WindowInteropHelper(this).Handle;
        if (_hwnd == IntPtr.Zero) return;

        /* 三个扩展样式缺一不可：
         *   TOOLWINDOW  不在任务栏/Alt+Tab 里出现（它不是"一个窗口"，是浮条）；
         *   NOACTIVATE  **点了也不激活**，焦点永远留在用户原来那个窗口；
         *   TOPMOST     压在一切都上面（包括任务栏）。
         *
         * 这里用 GetWindowLong/SetWindowLong 而不是 WPF 的 Topmost 属性：
         * Topmost 只管置顶，另外两个它管不到，而 NOACTIVATE 是"不抢焦点"的唯一手段。 */
        int exStyle = NativeMethods.GetWindowLong(_hwnd, NativeMethods.GWL_EXSTYLE);
        exStyle |= NativeMethods.WS_EX_TOOLWINDOW
                   | NativeMethods.WS_EX_NOACTIVATE
                   | NativeMethods.WS_EX_TOPMOST;
        NativeMethods.SetWindowLong(_hwnd, NativeMethods.GWL_EXSTYLE, exStyle);

        CoreLog.Info($"划词横条窗口已建：hwnd=0x{_hwnd.ToInt64():X} exStyle=0x{exStyle:X}");
    }
}
