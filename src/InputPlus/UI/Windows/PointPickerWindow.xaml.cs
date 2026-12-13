using System.Windows;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Threading;
using InputPlus.Core;
using InputPlus.Core.Macro;
using static InputPlus.Core.Interop.NativeMethods;

namespace InputPlus.UI.Windows;

/// <summary>
/// 「记录鼠标位置」的取点窗口：一个跟着光标走的十字准星。
///
/// <para><b>为什么是"小窗跟随"而不是"铺满桌面的一张画布"</b></para>
///
/// 铺满整张虚拟桌面的做法在多显示器不同缩放时会错位：WPF 的坐标是 DIP，
/// 一张横跨 100% + 150% 两块屏的窗口只有一个统一缩放，画在 (x,y) 的准星
/// 落到物理屏幕上就偏了几十像素 —— 而用户要的正是"准星底下那一个像素"。
/// 小窗（300×170）永远只在一块屏上，缩放唯一，中心点就是光标；
/// 位置用 <c>SetWindowPos</c> 按**物理像素**摆，完全不经过 WPF 的屏幕坐标换算。
///
/// <para><b>为什么它必须吃点击、必须能拿键盘</b></para>
///
/// 左键就是"就点这里"的确认键 —— 若做成点击穿透，这一下会点开下面那个程序里的东西，
/// 用户会以为记录动作把目标程序点了。方向键微调与 Enter/Esc 又要键盘，
/// 所以它是普通可激活窗口（与手势轨迹层相反，那里两条都必须排除）。
///
/// <para><b>坐标怎么记</b></para>
///
/// 记的是**确认那一刻**的光标物理坐标（虚拟桌面坐标，副屏在主屏左边时为负），
/// 连同当场读到的桌面几何一起写进步骤（见 <c>MacroPoint.Record</c>）。
/// 几何是给"以后换了分辨率 / 插拔了副屏"用的换算依据，平时不参与运算。
/// </summary>
public partial class PointPickerWindow : Window
{
    /// <summary>轮询间隔。16ms ≈ 一帧：手感上是"准星贴着光标"，又不会把界面线程占满。</summary>
    private const int PollMs = 15;

    private readonly DispatcherTimer _timer;
    private IntPtr _hwnd;

    /// <summary>准星当前的落点（物理像素，虚拟桌面坐标）。这就是最终要记下来的东西。</summary>
    private int _x, _y;

    /// <summary>上一帧的光标位置：用来区分"手在动"和"刚用方向键微调过"。</summary>
    private int _prevX, _prevY;
    private bool _hasPrev;

    private ScreenGeometry _geometry;

    /// <summary>用户是否按了确认（否则是取消 / 直接关掉）。</summary>
    public bool Confirmed { get; private set; }

    public int PickedX => _x;
    public int PickedY => _y;

    /// <summary>确认那一刻的虚拟桌面几何。</summary>
    public ScreenGeometry Geometry => _geometry;

    public PointPickerWindow()
    {
        InitializeComponent();

        _geometry = MacroPoint.Current();

        SourceInitialized += OnSourceInitialized;
        Loaded += OnLoaded;
        Closed += OnClosed;
        PreviewKeyDown += OnPreviewKeyDown;
        PreviewMouseDown += OnPreviewMouseDown;

        _timer = new DispatcherTimer(DispatcherPriority.Input)
        {
            Interval = TimeSpan.FromMilliseconds(PollMs),
        };
        _timer.Tick += (_, _) => Follow();
    }

    /// <summary>
    /// 打开取点窗口，等用户确认。返回 true 时 <paramref name="x"/>/<paramref name="y"/>
    /// 是屏幕物理坐标，<paramref name="geometry"/> 是确认那一刻的桌面几何。
    ///
    /// 任何异常都当"用户没取成"处理：这一步配不出来顶多是宏里少一步，
    /// 绝不该让整个宏页面跟着崩。
    /// </summary>
    public static bool TryPick(Window? owner, out int x, out int y, out ScreenGeometry geometry)
    {
        x = 0;
        y = 0;
        geometry = default;

        try
        {
            var win = new PointPickerWindow();
            if (owner is { IsLoaded: true }) win.Owner = owner;

            win.ShowDialog();

            if (!win.Confirmed) return false;
            x = win.PickedX;
            y = win.PickedY;
            geometry = win.Geometry;
            return true;
        }
        catch (Exception ex)
        {
            CoreLog.Warn("记录鼠标位置失败：" + ex.Message);
            return false;
        }
    }

    private void OnSourceInitialized(object? sender, EventArgs e)
    {
        _hwnd = new WindowInteropHelper(this).Handle;

        /* 第一帧就要摆到位：窗口默认在 (0,0) 弹一下再跳过去，
         * 用户会看到准星从左上角"飞"到光标 —— 那不是跟随，是故障观感。 */
        Follow();
    }

    private void OnLoaded(object sender, RoutedEventArgs e)
    {
        try
        {
            Activate();
            Focus();
        }
        catch (Exception ex)
        {
            CoreLog.Swallow(ex, "取点窗口取焦点");
        }

        _timer.Start();
    }

    private void OnClosed(object? sender, EventArgs e)
    {
        try { _timer.Stop(); } catch (Exception) { }
    }

    /// <summary>
    /// 每一帧把准星摆到该在的位置。
    ///
    /// 两个输入源，优先级写死：
    ///   · 光标自己动了（手在移）→ 准星立刻跟到光标；
    ///   · 光标没动（刚按了方向键）→ 保持微调后的那个点。
    ///
    /// 反过来做（永远以光标为准）的话，方向键按一下就被下一帧抹掉了 ——
    /// 而"1 像素级微调"正是这个功能存在的理由：光标停在按钮边上差两个像素时，
    /// 手是移不准的，方向键才准。
    /// </summary>
    private void Follow()
    {
        try
        {
            if (GetCursorPos(out POINT pt))
            {
                if (!_hasPrev || pt.X != _prevX || pt.Y != _prevY)
                {
                    _x = pt.X;
                    _y = pt.Y;
                    _hasPrev = true;
                    _prevX = pt.X;
                    _prevY = pt.Y;
                }
            }

            ClampToDesktop();
            Place();
            CoordText.Text = $"{_x}, {_y}";
        }
        catch (Exception ex)
        {
            CoreLog.Swallow(ex, "取点窗口跟随");
        }
    }

    /// <summary>把落点钳进当前虚拟桌面。取点期间用户可能正好在拔副屏 / 改分辨率。</summary>
    private void ClampToDesktop()
    {
        _geometry = MacroPoint.Current();
        if (!_geometry.IsValid) return;

        _x = Math.Clamp(_x, _geometry.X, _geometry.X + _geometry.W - 1);
        _y = Math.Clamp(_y, _geometry.Y, _geometry.Y + _geometry.H - 1);
    }

    /// <summary>
    /// 把窗口摆到"中心 = 落点"。
    ///
    /// 只挪不改尺寸（SWP_NOSIZE）：宽高交给 WPF 按它自己的 DPI 决定，
    /// 我们每帧把 <c>GetWindowRect</c> 读回来当"当前物理宽高"用。
    /// 这样跨到另一台不同缩放的显示器时，WPF 自己重排尺寸，下一帧我们就跟上了 ——
    /// 反过来由我们去 SetWindowPos 指定宽高，会和布局互相改、抖成一片。
    /// </summary>
    private void Place()
    {
        if (_hwnd == IntPtr.Zero) return;
        if (!GetWindowRect(_hwnd, out RECT r)) return;

        int w = r.Right - r.Left;
        int h = r.Bottom - r.Top;
        if (w <= 0 || h <= 0) return;

        SetWindowPos(_hwnd, HWND_TOPMOST, _x - w / 2, _y - h / 2, 0, 0,
            SWP_NOSIZE | SWP_NOACTIVATE | SWP_NOSENDCHANGING);
    }

    private void Nudge(int dx, int dy)
    {
        _x += dx;
        _y += dy;
        ClampToDesktop();
        Place();
        CoordText.Text = $"{_x}, {_y}";
    }

    private void OnPreviewKeyDown(object sender, KeyEventArgs e)
    {
        /* Shift 按 10 像素：光标在 4K 上本来就走得动 1 像素，
         * 但真要挪半屏时按 100 下方向键没人受得了。 */
        int step = (Keyboard.Modifiers & ModifierKeys.Shift) != 0 ? 10 : 1;

        switch (e.Key)
        {
            case Key.Left: Nudge(-step, 0); break;
            case Key.Right: Nudge(step, 0); break;
            case Key.Up: Nudge(0, -step); break;
            case Key.Down: Nudge(0, step); break;
            case Key.Enter: Confirm(); break;
            case Key.Escape: Cancel(); break;
            default: return;
        }

        e.Handled = true;
    }

    private void OnPreviewMouseDown(object sender, MouseButtonEventArgs e)
    {
        if (e.ChangedButton == MouseButton.Left) Confirm();
        else if (e.ChangedButton == MouseButton.Right) Cancel();
        else return;

        e.Handled = true;
    }

    private void Confirm()
    {
        /* 几何要在**关窗之前**读：关掉之后窗口没了，虽然读桌面几何不依赖窗口，
         * 但语义上"这一刻用户看到的就是这个桌面"，写在同一处不容易忘。 */
        _geometry = MacroPoint.Current();
        Confirmed = true;
        Close();
    }

    private void Cancel()
    {
        Confirmed = false;
        Close();
    }
}
