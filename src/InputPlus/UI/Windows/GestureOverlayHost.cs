using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Threading;
using InputPlus.Core;
using InputPlus.Core.Gestures;
using InputPlus.Core.Interop;
using Microsoft.Win32;

namespace InputPlus.UI.Windows;

/// <summary>
/// 一块"能画轨迹的表面" —— 生产环境里就是一台显示器对应的
/// <see cref="GestureOverlayWindow"/>；自检里可以换成假的，用来断言"点被分派到了
/// 哪一块屏"（见 <see cref="GestureOverlayHost.SurfaceFactoryForTest"/>）。
///
/// 之所以要有这个接口，是因为 <see cref="GestureOverlayHost"/> 必须能在**不建真窗口**
/// 的前提下被验证：TD-08 的上一轮教训是"判据对但没接线" —— 光把
/// <see cref="GestureOverlayHost.PickMonitor"/> 做成纯函数并且断言它，并不能证明
/// <c>AddPoint</c> 真的把点喂给了正确的那台屏。
/// </summary>
public interface IOverlaySurface
{
    /// <summary>这块表面当前是否显示着。</summary>
    bool IsVisible { get; }

    /// <summary>名称框是否还看得见（淡出中算看得见）。</summary>
    bool IsLabelVisible { get; }

    /// <summary>一次手势开始：清干净上一笔、按配置铺「正在画」的颜色。</summary>
    void Begin(GestureOptions opts, string? button = null);

    /// <summary>收一个轨迹点（**物理像素**，虚拟屏坐标）。</summary>
    void AddPoint(double px, double py);

    /// <summary>让窗口"存在但不打扰"：不激活、不进 Alt+Tab、不抢鼠标。</summary>
    void ShowPassive();

    /// <summary>认出来了：把三支笔换成「已识别」色。</summary>
    void MarkRecognized();

    /// <summary>未识别：把三支笔换成「未识别」色（轨迹本身不动）。</summary>
    void MarkUnrecognized();

    /// <summary>只收起名称框，保留正在画的轨迹。</summary>
    void HideLabelOnly();

    /// <summary>显示手势名称。</summary>
    void ShowLabel(string text, double px, double py, bool keepTrail = false, bool executed = false);

    /// <summary>轨迹变灰 + 写一句话（「未识别」/「手势超时」）。</summary>
    void ShowUnrecognized(double px, double py, string? text = null);

    /// <summary>起始超时：光标尖端一个红色实心圆。</summary>
    void ShowTimeoutDot(double px, double py);

    /// <summary>名称框淡出，返回还需要多少毫秒才彻底看不见（0 = 没有名称框）。</summary>
    int FadeOutLabel(bool immediate = false);

    /// <summary>轨迹立刻消失（不清名称框、不藏窗口）。</summary>
    void ClearTrail();

    /// <summary>清空轨迹 + 名称框 + 红点（窗口可见性不动）。</summary>
    void Clear();

    /// <summary>先把空画布提交上屏，再藏（避免"上一笔闪一下"）。</summary>
    void HideWhenBlank();

    /// <summary>作废还没跑完的"空帧后隐藏"。</summary>
    void CancelPendingHide();

    /// <summary>关掉这块表面（真实窗口 = Window.Close）。</summary>
    void Close();
}

/// <summary>
/// 手势覆盖层的**多显示器宿主**：每台显示器一个 <see cref="GestureOverlayWindow"/>，
/// 每个窗口只画自己那台屏上那一段轨迹。
///
/// ── 为什么必须拆成多个窗口（TD-08）──────────────────────────────────────
/// `app.manifest` 声明的是 PerMonitorV2，语义是"**窗口跟着它所在那台显示器**缩放"。
/// 而修复前只有一个窗口**同时覆盖所有显示器** —— 平台层面不存在"一个窗口两个 DPI"，
/// 于是窗口只拿到其中一台屏的 DPI：
///   · 另一台屏上轨迹的粗细 / 圆角 / 光晕按错误的缩放比画（明显偏细或偏粗）；
///   · 落点圆环与指针有**系统性像素偏移**，屏越大偏得越多；
///   · 用户描述："手势拖影和鼠标不是一条线"（笔记本 150% + 外接 100%）。
///
/// 拆开之后每一台屏各拿到自己的 DPI，坐标换算全部收敛到
/// <see cref="LocalizePoint"/> 这一个算式（自检钉的就是它）。
///
/// ── 一笔手势跨两台屏怎么画 ────────────────────────────────────────────
/// 点按**它自己落在哪台屏**分派（<see cref="PickMonitor"/>），于是：
///   · A 屏的窗口只收到 A 上的点，B 屏的窗口只收到 B 上的点 —— 两条线不会同时出现；
///   · 切换那一拍，把"上一台屏的最后一个点"补给新窗口、把"新窗口这边的第一个点"
///     补回上一台屏的窗口：各补一个点，接缝处那一小段在两边都画得出来，
///     视觉上就是**一条连续线**（窗口会把画在自己外面的部分裁掉）。
///
/// ── 全部操作在界面线程 ───────────────────────────────────────────────
/// WPF 对象绑定创建它的 Dispatcher。钩子线程碰窗口必然抛线程亲和性异常，而那条
/// 异常会被 <c>GestureService.Ui()</c> 吞掉 —— 表现是"手势从此不显示"。
/// 所以 <see cref="GestureOverlayHost()"/> 里保留了原来的那道闸。
/// </summary>
public sealed class GestureOverlayHost
{
    /// <summary>一台显示器：物理像素矩形（虚拟屏坐标）+ 它自己的缩放比 + 画它的窗口。</summary>
    private sealed class Slot
    {
        public Rect Bounds;
        public double Scale;
        public IOverlaySurface Surface = null!;
    }

    private readonly List<Slot> _slots = new();

    /// <summary>
    /// 与 <see cref="_slots"/> 同序的矩形表，专给 <see cref="PickMonitor"/> 用。
    ///
    /// 必须缓存：<see cref="AddPoint"/> 是 8ms 一拍的，每拍都 new 一个 List
    /// （+ 几张 Rect）等于每秒一百多次小对象分配 —— 轨迹越画越长时这些分配
    /// 会挤在界面线程上，正是"画得越长越卡"的那类开销。
    /// </summary>
    private readonly List<Rect> _bounds = new();

    /// <summary>
    /// 自检用：给了它就不再建真窗口（见 <see cref="ForTest(IOverlaySurface)"/>）。
    /// 生产路径永远为 null。
    /// </summary>
    internal Func<Rect, double, IOverlaySurface>? SurfaceFactoryForTest;

    /// <summary>显示器列表与窗口都由调用方给（自检）：不查系统、不订阅系统事件、不重建。</summary>
    private readonly bool _injected;

    private bool _closing;          // 正在成批关窗：窗口的 Closed 不当成"用户关掉了覆盖层"
    private bool _closed;
    private bool _rebuildPending;   // 画的过程中不能重建：欠着，下一笔起手时补
    private bool _hasTrail;         // 这一笔已经有点了
    private long _lastRebuildAt;

    /* 上一个点的位置与它落在哪台屏 —— 跨屏接缝要各补一个点，见类型注释。 */
    private double _prevX;
    private double _prevY;
    private int _prevIndex = -1;

    /// <summary>所有窗口加起来是否还有任何一个可见。</summary>
    public bool AnyVisible
    {
        get
        {
            for (int i = 0; i < _slots.Count; i++)
            {
                try { if (_slots[i].Surface.IsVisible) return true; }
                catch (Exception) { /* 窗口已经关了：当作不可见 */ }
            }
            return false;
        }
    }

    /// <summary>所有窗口加起来是否还有名称框看得见。</summary>
    public bool IsLabelVisible
    {
        get
        {
            for (int i = 0; i < _slots.Count; i++)
            {
                try { if (_slots[i].Surface.IsLabelVisible) return true; }
                catch (Exception) { /* 同上 */ }
            }
            return false;
        }
    }

    /// <summary>任意一台屏的显示/隐藏（<see cref="GestureService"/> 用它维持空闲倒计时）。</summary>
    public event EventHandler? VisibilityChanged;

    /// <summary>
    /// 整套覆盖层已经关掉了（第一次关窗时触发，只触发一次）。
    ///
    /// <see cref="GestureService"/> 靠它把字段置空 —— 少了这一步，下一次起手会拿到
    /// 一组已销毁的窗口（Show 抛 ObjectDisposedException，而它会被 Ui() 吞掉，
    /// 表现是"手势从此不显示"）。
    /// </summary>
    public event EventHandler? Closed;

    /// <summary>自检用：建了几块表面（= 认了几台显示器）。</summary>
    internal int SurfaceCount => _slots.Count;

    /// <summary>自检用：第 <paramref name="index"/> 块表面。</summary>
    internal IOverlaySurface? SurfaceAt(int index)
        => index >= 0 && index < _slots.Count ? _slots[index].Surface : null;

    /// <summary>
    /// 生产入口：枚举真实显示器，为每台建一个覆盖窗口。
    /// **必须在界面线程调用**（见类型注释）。
    /// </summary>
    public GestureOverlayHost()
    {
        AssertUiThread();

        var monitors = ProbeMonitors();
        BuildSlots(monitors);
        SubscribeSystemEvents();
    }

    /// <summary>自检入口：显示器列表与窗口都由调用方给。<b>不</b>查系统、不订阅事件。</summary>
    internal GestureOverlayHost(
        IReadOnlyList<(Rect Bounds, double Scale)> monitors,
        Func<Rect, double, IOverlaySurface>? surfaceFactory)
    {
        _injected = true;
        SurfaceFactoryForTest = surfaceFactory;
        BuildSlots(monitors);
    }

    // ───────────────────── 构造期：显示器枚举 ─────────────────────

    /// <summary>
    /// 枚举系统里所有显示器，给出**物理像素**矩形与该屏的缩放比。
    ///
    /// 矩形取 <c>GetMonitorInfo.rcMonitor</c>（整屏，不是工作区：轨迹要能画到任务栏
    /// 和屏幕边缘上，与修复前"铺满整个虚拟屏幕"的口径一致）。
    /// 缩放取 <c>GetDpiForMonitor(MDT_EFFECTIVE_DPI)</c>：问的是**这块屏**，
    /// 而不是"窗口现在在哪块屏" —— 窗口还没建出来的时候后者根本答不上来。
    /// </summary>
    private static List<(Rect Bounds, double Scale)> ProbeMonitors()
    {
        var list = new List<(Rect Bounds, double Scale)>();
        /* 委托必须先落成局部变量再传：中文注释在下面，这里只强调生命周期 ——
         * 回调是**同步执行**的（EnumDisplayMonitors 返回时已经全部调完），
         * 但 GC 不认这条约定，所以后面还有 GC.KeepAlive(proc)。 */
        MonitorEnumProc proc = (IntPtr monitor, IntPtr hdc, IntPtr rect, IntPtr data) =>
        {
            /* 单台屏读失败不能中断枚举：return true = 继续下一台。 */
            try
            {
                var mi = new NativeMethods.MONITORINFO
                {
                    cbSize = Marshal.SizeOf<NativeMethods.MONITORINFO>(),
                };
                if (NativeMethods.GetMonitorInfo(monitor, ref mi))
                {
                    var rc = mi.rcMonitor;
                    if (rc.Width > 0 && rc.Height > 0)
                    {
                        list.Add((new Rect(rc.Left, rc.Top, rc.Width, rc.Height), ScaleOf(monitor)));
                    }
                }
            }
            catch (Exception ex) { CoreLog.Swallow(ex, "读显示器信息"); }
            return true;
        };

        try
        {
            EnumDisplayMonitors(IntPtr.Zero, IntPtr.Zero, proc, IntPtr.Zero);
            GC.KeepAlive(proc);
        }
        catch (Exception ex) { CoreLog.Swallow(ex, "枚举显示器"); }

        if (list.Count > 0) return list;

        /* 枚举失败（极少见：系统接口异常 / 权限受限）。兜底不是"放弃" —— 
         * 退化成**一台**覆盖窗口，等价于修复之前的行为：轨迹画得可能不准，
         * 但绝不能让"一笔手势一个像素都不显示"。 */
        try
        {
            IntPtr primary = NativeMethods.MonitorFromPoint(
                new NativeMethods.POINT(0, 0), NativeMethods.MONITOR_DEFAULTTONEAREST);
            var mi = new NativeMethods.MONITORINFO
            {
                cbSize = Marshal.SizeOf<NativeMethods.MONITORINFO>(),
            };
            if (primary != IntPtr.Zero && NativeMethods.GetMonitorInfo(primary, ref mi))
            {
                var rc = mi.rcMonitor;
                if (rc.Width > 0 && rc.Height > 0)
                {
                    list.Add((new Rect(rc.Left, rc.Top, rc.Width, rc.Height), ScaleOf(primary)));
                    return list;
                }
            }
        }
        catch (Exception ex) { CoreLog.Swallow(ex, "读主显示器信息"); }

        list.Add((new Rect(
            SystemParameters.VirtualScreenLeft, SystemParameters.VirtualScreenTop,
            Math.Max(1, SystemParameters.VirtualScreenWidth),
            Math.Max(1, SystemParameters.VirtualScreenHeight)), 1.0));
        return list;
    }

    /// <summary>某台显示器的缩放比（拿不到就按 1.0 —— 宁可小一点，别把轨迹放大到看不见）。</summary>
    private static double ScaleOf(IntPtr monitor)
    {
        try
        {
            if (NativeMethods.GetDpiForMonitor(monitor, NativeMethods.MDT_EFFECTIVE_DPI,
                                               out uint dx, out _) == 0 && dx > 0)
                return dx / 96.0;
        }
        catch (Exception) { /* 老系统没有 Shcore：按 1.0 */ }
        return 1.0;
    }

    private void BuildSlots(IReadOnlyList<(Rect Bounds, double Scale)> monitors)
    {
        for (int i = 0; i < monitors.Count; i++)
        {
            Rect bounds = monitors[i].Bounds;
            double scale = monitors[i].Scale;
            if (bounds.Width <= 0.5 || bounds.Height <= 0.5) continue;   // 空矩形：不是一块能画的屏
            if (scale <= 0.1 || scale > 8) scale = 1.0;                  // 离谱的缩放比当作没拿到

            IOverlaySurface surface;
            try
            {
                surface = SurfaceFactoryForTest != null
                    ? SurfaceFactoryForTest(bounds, scale)
                    : new GestureOverlayWindow(bounds, scale);
            }
            catch (Exception ex)
            {
                /* 一台屏建不出来不该毁掉整笔手势：跳过它，别的屏照画。 */
                CoreLog.Swallow(ex, "创建手势覆盖窗口");
                continue;
            }

            var slot = new Slot { Bounds = bounds, Scale = scale, Surface = surface };
            Attach(slot);
            _slots.Add(slot);
            _bounds.Add(bounds);
        }
    }

    /// <summary>挂上"窗口被关掉"/"显示隐藏"两个信号（只有真窗口才有）。</summary>
    private void Attach(Slot slot)
    {
        if (slot.Surface is not GestureOverlayWindow window) return;
        try
        {
            window.Closed += OnSurfaceClosed;
            window.IsVisibleChanged += OnSurfaceVisibilityChanged;
            window.DpiChanged += OnSurfaceDpiChanged;
        }
        catch (Exception ex) { CoreLog.Swallow(ex, "挂覆盖窗口事件"); }
    }

    private void Detach(Slot slot)
    {
        if (slot.Surface is not GestureOverlayWindow window) return;
        try
        {
            window.Closed -= OnSurfaceClosed;
            window.IsVisibleChanged -= OnSurfaceVisibilityChanged;
            window.DpiChanged -= OnSurfaceDpiChanged;
        }
        catch (Exception ex) { CoreLog.Swallow(ex, "摘覆盖窗口事件"); }
    }

    // ───────────────────── 纯函数（自检直接钉这两条） ─────────────────────

    /// <summary>
    /// 点落在第几台显示器上（拿不到返回 -1）。
    ///
    /// 判据是**半边开区间** <c>[Left, Right) × [Top, Bottom)</c>：
    /// <list type="bullet">
    /// <item>两块屏的**接缝**（左屏 Right == 右屏 Left）只归右边/下面那一台 ——
    ///      接缝上永远有且只有一个答案，不会"两台都说是我"；同理上屏 Bottom ==
    ///      下屏 Top 的横缝归下屏。</item>
    /// <item>点在虚拟桌面**外面**（负数、或超出最右/最下沿）返回 -1，调用方会
    ///      跳过这一个点而不是抛异常。</item>
    /// <item>两台屏的矩形重叠（克隆模式 / 用户用显卡驱动摆出来的怪布局）时取
    ///      列表里靠前的那台 —— 枚举顺序由系统给，稳定可复现。</item>
    /// <item><paramref name="monitors"/> 为 null 或空表时同样返回 -1。</item>
    /// </list>
    /// </summary>
    internal static int PickMonitor(IReadOnlyList<Rect> monitors, double px, double py)
    {
        if (monitors == null) return -1;
        for (int i = 0; i < monitors.Count; i++)
        {
            Rect r = monitors[i];
            if (r.Width <= 0.5 || r.Height <= 0.5) continue;
            if (px >= r.Left && px < r.Right && py >= r.Top && py < r.Bottom) return i;
        }
        return -1;
    }

    /// <summary>
    /// 物理像素 → **这一台屏自己的窗口**里的局部坐标（DIP）。
    ///
    /// 这就是混合 DPI 的正确性所在：同一个物理点 <c>(1925, 500)</c>，
    ///   · 在左屏（0..1920 @150%）窗口里根本没有意义；
    ///   · 在右屏（1920..3840 @100%）窗口里是 <c>(5, 500)</c> ——
    ///     **除以 1.0 并减掉右屏自己的原点**，不是除以 1.5、也不是减虚拟屏原点。
    ///
    /// 算式先减原点再除缩放（<c>(px - Left) / scale</c>）：与
    /// <c>px / scale - Left / scale</c> 在数学上等价，但少一次乘除，
    /// 也避免了"原点被缩放比放大后再除回去"的两轮浮点误差。
    /// </summary>
    internal static (double X, double Y) LocalizePoint(
        Rect monitor, double dpiScale, double px, double py)
    {
        double scale = dpiScale > 0.1 ? dpiScale : 1.0;
        return ((px - monitor.Left) / scale, (py - monitor.Top) / scale);
    }

    // ───────────────────── 轨迹 ─────────────────────

    /// <summary>
    /// 一次手势开始：**所有**窗口一起进入"正在画"状态（颜色 / 配置 / 分键色都要一致），
    /// 顺便把欠着的重建补掉（显示器变了但那一刻正在画，见 <see cref="PostRebuild"/>）。
    /// </summary>
    public void Begin(GestureOptions opts, string? button = null)
    {
        ApplyPendingRebuild();
        _hasTrail = false;
        _prevIndex = -1;
        for (int i = 0; i < _slots.Count; i++)
        {
            try { _slots[i].Surface.Begin(opts, button); }
            catch (Exception ex) { CoreLog.Swallow(ex, "覆盖层起手"); }
        }
    }

    /// <summary>
    /// 收一个轨迹点（物理像素），按**点自己落在哪台屏**分派给那一个窗口 ——
    /// 一笔手势从 A 屏划到 B 屏时，两个窗口各画自己那半截（不会看到两条线）。
    ///
    /// 跨屏那一拍要多喂两个点，缺一个就会在接缝处留一段空白：
    ///   · 新窗口先收下**上一台屏的最后一个点**（它自己的线从这个点开始长进屏内）；
    ///   · 上一台屏的窗口再收下**这个新点**（它那半截的线头一直顶到接缝）。
    /// 两个窗口都只多收一个点，画在自己外面的部分会被窗口边界裁掉。
    /// </summary>
    public void AddPoint(double px, double py)
    {
        _hasTrail = true;

        int index = PickMonitor(_bounds, px, py);
        if (index >= 0 && index < _slots.Count)
        {
            if (_prevIndex >= 0 && _prevIndex < _slots.Count && _prevIndex != index)
            {
                /* 顺序不能反：新窗口必须**先**收上一台屏的那个点，再收当前点 ——
                 * 反过来的话它画的是一条从屏内往外走的线，接缝那头会缺一截。 */
                SafeAddPoint(index, _prevX, _prevY);   // 接缝：新窗口补上一台屏的最后一个点
                SafeAddPoint(_prevIndex, px, py);      // 接缝：上一台屏的线头顶到接缝
            }
            SafeAddPoint(index, px, py);
        }

        /* 点在虚拟桌面外（-1）：这一笔先停在这儿，不喂给任何窗口；
         * 上一个点的位置照留 —— 指针回到屏内时接缝那一段还能补上。 */
        _prevX = px;
        _prevY = py;
        _prevIndex = index;
    }

    private void SafeAddPoint(int index, double px, double py)
    {
        try { _slots[index].Surface.AddPoint(px, py); }
        catch (Exception ex) { CoreLog.Swallow(ex, "覆盖层收点"); }
    }

    /// <summary>所有窗口一起清轨迹（手柄结束那一拍）。</summary>
    public void ClearTrail()
    {
        _hasTrail = false;
        _prevIndex = -1;
        ForEach("清轨迹", surface => surface.ClearTrail());
    }

    /// <summary>所有窗口一起清空（含名称框与红点）。</summary>
    public void Clear()
    {
        _hasTrail = false;
        _prevIndex = -1;
        ForEach("清空覆盖层", surface => surface.Clear());
    }

    // ───────────────────── 显示 / 颜色 / 收尾 ─────────────────────

    /// <summary>所有窗口一起"存在但不打扰"地显示出来。</summary>
    public void ShowPassive() => ForEach("显示覆盖层", surface => surface.ShowPassive());

    /// <summary>所有窗口一起换成「已识别」色 —— 颜色是整条轨迹的属性，不是某一台屏的。</summary>
    public void MarkRecognized() => ForEach("覆盖层换识别色", surface => surface.MarkRecognized());

    /// <summary>所有窗口一起换成「未识别」色。</summary>
    public void MarkUnrecognized() => ForEach("覆盖层换未识别色", surface => surface.MarkUnrecognized());

    /// <summary>所有窗口一起收起名称框（轨迹保留）。</summary>
    public void HideLabelOnly() => ForEach("收起手势名称", surface => surface.HideLabelOnly());

    /// <summary>所有窗口一起"先提交空画布再藏"。</summary>
    public void HideWhenBlank() => ForEach("收起覆盖层", surface => surface.HideWhenBlank());

    /// <summary>所有窗口一起作废"空帧后隐藏"。</summary>
    public void CancelPendingHide() => ForEach("作废待隐藏", surface => surface.CancelPendingHide());

    /// <summary>
    /// 名称框**只摆到点所在那台屏**的窗口里（一块屏上不该出现两个名字）。
    /// 其余窗口只按 <paramref name="keepTrail"/> 的语义处理轨迹并收起自己的名称框 ——
    /// 否则"轨迹留在 A 屏、名字出现在 B 屏"时 A 屏会留下一条本该清掉的线。
    /// </summary>
    public void ShowLabel(string text, double px, double py, bool keepTrail = false, bool executed = false)
    {
        int target = PickMonitor(_bounds, px, py);
        for (int i = 0; i < _slots.Count; i++)
        {
            IOverlaySurface surface = _slots[i].Surface;
            try
            {
                if (i == target)
                {
                    surface.ShowLabel(text, px, py, keepTrail, executed);
                    continue;
                }
                surface.HideLabelOnly();
                if (!keepTrail) surface.ClearTrail();
            }
            catch (Exception ex) { CoreLog.Swallow(ex, "显示手势名称"); }
        }
    }

    /// <summary>「未识别 / 手势超时」：所有窗口一起变灰，文字只出现在点所在那台屏。</summary>
    public void ShowUnrecognized(double px, double py, string? text = null)
    {
        int target = PickMonitor(_bounds, px, py);
        for (int i = 0; i < _slots.Count; i++)
        {
            IOverlaySurface surface = _slots[i].Surface;
            try
            {
                if (i == target)
                {
                    surface.ShowUnrecognized(px, py, text);
                    continue;
                }
                surface.MarkUnrecognized();
                surface.HideLabelOnly();
            }
            catch (Exception ex) { CoreLog.Swallow(ex, "覆盖层未识别"); }
        }
    }

    /// <summary>起始超时红点：只画在指针所在那台屏（别处一起收轨迹、收名称框）。</summary>
    public void ShowTimeoutDot(double px, double py)
    {
        int target = PickMonitor(_bounds, px, py);
        for (int i = 0; i < _slots.Count; i++)
        {
            IOverlaySurface surface = _slots[i].Surface;
            try
            {
                if (i == target)
                {
                    surface.ShowTimeoutDot(px, py);
                    continue;
                }
                surface.HideLabelOnly();
                surface.ClearTrail();
            }
            catch (Exception ex) { CoreLog.Swallow(ex, "覆盖层红点"); }
        }
    }

    /// <summary>
    /// 名称框淡出：所有窗口一起排期，返回**最长**的那一段 —— 调用方按它设定时器，
    /// 早收就会把还在淡出的那一台屏截断（它自己的 <c>FadeOutLabel</c> 已经算过
    /// 「停 100/250ms + 淡 1/250ms + 30ms 余量」）。
    /// </summary>
    public int FadeOutLabel(bool immediate = false)
    {
        int longest = 0;
        for (int i = 0; i < _slots.Count; i++)
        {
            try
            {
                int ms = _slots[i].Surface.FadeOutLabel(immediate);
                if (ms > longest) longest = ms;
            }
            catch (Exception ex) { CoreLog.Swallow(ex, "覆盖层淡出"); }
        }
        return longest;
    }

    /// <summary>关掉所有窗口（关闭过程中窗口自己的 Closed 不算"用户关掉覆盖层"）。</summary>
    public void Close()
    {
        if (_closed) return;
        _closed = true;
        _closing = true;
        try
        {
            for (int i = 0; i < _slots.Count; i++)
            {
                Detach(_slots[i]);
                try { _slots[i].Surface.Close(); }
                catch (Exception ex) { CoreLog.Swallow(ex, "关闭手势覆盖层"); }
            }
            _slots.Clear();
            _bounds.Clear();
        }
        finally { _closing = false; }

        UnsubscribeSystemEvents();
        try { Closed?.Invoke(this, EventArgs.Empty); }
        catch (Exception ex) { CoreLog.Swallow(ex, "覆盖层关闭回调"); }
    }

    // ───────────────────── 显示器/DPI 变化后的重建 ─────────────────────

    private void SubscribeSystemEvents()
    {
        try
        {
            SystemEvents.DisplaySettingsChanged += OnDisplaySettingsChanged;
            /* 缩放比改了（设置里拖"缩放"滑块）不一定发 DisplaySettingsChanged，
             * 但一定发 UserPreferenceChanged(Display)。两条都挂，重建是幂等的。 */
            SystemEvents.UserPreferenceChanged += OnUserPreferenceChanged;
        }
        catch (Exception ex)
        {
            /* 没有消息泵（命令行自检 / 服务态）时订阅会抛：不影响功能，
             * 只是"改完分辨率要等下一笔手势"时窗口尺寸可能还是旧的。 */
            CoreLog.Swallow(ex, "订阅显示器变更");
        }
    }

    private void UnsubscribeSystemEvents()
    {
        if (_injected) return;
        try
        {
            SystemEvents.DisplaySettingsChanged -= OnDisplaySettingsChanged;
            SystemEvents.UserPreferenceChanged -= OnUserPreferenceChanged;
        }
        catch (Exception ex) { CoreLog.Swallow(ex, "退订显示器变更"); }
    }

    private void OnDisplaySettingsChanged(object? sender, EventArgs e) => PostRebuild("显示器变更");

    private void OnUserPreferenceChanged(object? sender, UserPreferenceChangedEventArgs e)
    {
        if (e.Category != UserPreferenceCategory.General &&
            e.Category != UserPreferenceCategory.VisualStyle &&
            e.Category != UserPreferenceCategory.Desktop) return;
        PostRebuild("显示器设置变更");
    }

    /// <summary>
    /// 窗口自己报"DPI 变了"：**只有和档位里记的缩放对不上才重建**。
    ///
    /// 这一条是防死循环的关键：窗口第一次显示时，如果它落在与系统 DPI 不同的屏上，
    /// WPF 会立刻发一次 DpiChanged（WM_DPICHANGED），那一拍的 NewDpi 正是我们摆它
    /// 去的缩放 —— 当成"缩放变了"就会无限重建。
    /// </summary>
    private void OnSurfaceDpiChanged(object sender, DpiChangedEventArgs e)
    {
        if (_closing || _closed) return;
        if (sender is not GestureOverlayWindow window) return;

        Slot? slot = null;
        for (int i = 0; i < _slots.Count; i++)
        {
            if (ReferenceEquals(_slots[i].Surface, window)) { slot = _slots[i]; break; }
        }
        if (slot == null) return;

        if (Math.Abs(e.NewDpi.DpiScaleX - slot.Scale) < 0.01) return;
        PostRebuild("显示器缩放变化");
    }

    private void OnSurfaceClosed(object? sender, EventArgs e)
    {
        if (_closing || _closed) return;
        /* 有一块表面自己关了（空闲关闭 / 异常收尾）：整套一起收 —— 一组窗口
         * 只关一半会留下"有些屏还在画、有些屏黑的"，比全关更难解释。
         * Close() 会再触发一次 Closed，用 _closed 挡住这一层递归。 */
        _closed = true;
        _closing = true;
        try
        {
            for (int i = 0; i < _slots.Count; i++)
            {
                if (ReferenceEquals(_slots[i].Surface, sender)) continue;
                Detach(_slots[i]);
                try { _slots[i].Surface.Close(); } catch (Exception ex) { CoreLog.Swallow(ex, "关闭手势覆盖层"); }
            }
            _slots.Clear();
            _bounds.Clear();
        }
        catch (Exception ex) { CoreLog.Swallow(ex, "关闭手势覆盖层"); }
        finally { _closing = false; }

        UnsubscribeSystemEvents();
        try { Closed?.Invoke(this, EventArgs.Empty); }
        catch (Exception ex) { CoreLog.Swallow(ex, "覆盖层关闭回调"); }
    }

    /// <summary>任意一台屏显示/隐藏 → 交给 <see cref="GestureService"/> 维持空闲倒计时。</summary>
    private void OnSurfaceVisibilityChanged(object sender, DependencyPropertyChangedEventArgs e)
    {
        if (_closing || _closed) return;
        try { VisibilityChanged?.Invoke(this, EventArgs.Empty); }
        catch (Exception ex) { CoreLog.Swallow(ex, "覆盖层可见性回调"); }
    }

    /// <summary>
    /// 显示器拓扑/缩放变化后的重建排期。**正在画的时候不重建** ——
    /// 重建会把窗口连同轨迹一起换掉，一条画到一半的线会当场消失。
    /// 那种情况下记一笔欠账，下一笔起手时补（见 <see cref="Begin"/>）。
    /// </summary>
    private void PostRebuild(string why)
    {
        if (_injected || _closed) return;

        void Act()
        {
            if (_closed) return;
            if (_hasTrail) { _rebuildPending = true; return; }
            Rebuild(why);
        }

        try
        {
            var app = Application.Current;
            if (app == null || app.Dispatcher.CheckAccess()) { Act(); return; }
            app.Dispatcher.BeginInvoke(new Action(Act), DispatcherPriority.Background);
        }
        catch (Exception ex) { CoreLog.Swallow(ex, why); }
    }

    private void ApplyPendingRebuild()
    {
        if (!_rebuildPending) return;
        _rebuildPending = false;
        Rebuild("起手补重建");
    }

    private void Rebuild(string why)
    {
        if (_injected || _closed) return;

        /* 500ms 内的重复重建直接吞掉：一次分辨率切换会连发好几个事件
         * （DisplaySettingsChanged + 每台屏各自的 DpiChanged），重建一次就够了。 */
        long now = Environment.TickCount64;
        if (now - _lastRebuildAt < 500) return;
        _lastRebuildAt = now;

        bool wasVisible = AnyVisible;
        CoreLog.Info($"[手势] 重建覆盖层（{why}）：{_slots.Count} 台屏 → 重新枚举");

        /* 老窗口的 Closed **不是**"用户关掉了覆盖层"：这一段必须挡住，
         * 否则重建的第一台窗口一关就把整只 host 判死（字段被置空、后面全乱）。 */
        _closing = true;
        try
        {
            for (int i = 0; i < _slots.Count; i++)
            {
                Detach(_slots[i]);
                try { _slots[i].Surface.Close(); } catch (Exception ex) { CoreLog.Swallow(ex, "重建：关旧窗口"); }
            }
            _slots.Clear();
            _bounds.Clear();
        }
        catch (Exception ex) { CoreLog.Swallow(ex, "重建：关旧窗口"); }
        finally { _closing = false; }

        _hasTrail = false;
        _prevIndex = -1;
        try { BuildSlots(ProbeMonitors()); }
        catch (Exception ex) { CoreLog.Swallow(ex, "重建：建新窗口"); }

        /* 重建前是可见的（比如名称框还挂着）就重新显示一遍，否则空闲倒计时会
         * 因为"没有任何窗口可见"而提前把覆盖层收掉 —— 用户会看到名字凭空消失。 */
        if (wasVisible) ShowPassive();
    }

    // ───────────────────── 小工具 ─────────────────────

    /// <summary>
    /// 逐块表面执行一个动作，**单块失败不影响其余屏**：一块屏的窗口正在关闭时抛出的
    /// 异常如果冒出去，调用方（<see cref="GestureService"/>）那条路径就断了，
    /// 结果是"某一笔手势的收尾被吞掉、轨迹赖在屏幕上"。
    /// </summary>
    private void ForEach(string what, Action<IOverlaySurface> action)
    {
        for (int i = 0; i < _slots.Count; i++)
        {
            try { action(_slots[i].Surface); }
            catch (Exception ex) { CoreLog.Swallow(ex, what); }
        }
    }

    private static void AssertUiThread()
    {
        /* 只能在界面线程上建：WPF 对象绑定在创建它的 Dispatcher 上。从钩子线程
         * new 出来的窗口之后每次 Show() 都会抛线程亲和性异常。这里留一道闸，
         * 越界就记日志并放弃这一次（调用方是 Ui() 包着的，异常会被记成一条日志）。 */
        if (Application.Current is { } app && !app.Dispatcher.CheckAccess())
        {
            CoreLog.Warn("[手势] 覆盖层被非界面线程创建，已忽略（轨迹这一笔不会显示）");
            throw new InvalidOperationException("GestureOverlayHost 必须在界面线程创建");
        }
    }

    /// <summary>
    /// 自检用：把**一个**已经建好的表面包成"单屏"host（矩形铺满虚拟桌面）。
    ///
    /// 用在那些"直接喂一个真覆盖层、断言颜色变没变"的老用例上 ——
    /// 它们关心的不是多屏分派，只需要 host 这一层转发。
    /// </summary>
    internal static GestureOverlayHost ForTest(IOverlaySurface surface)
    {
        var rect = new Rect(
            SystemParameters.VirtualScreenLeft, SystemParameters.VirtualScreenTop,
            Math.Max(1, SystemParameters.VirtualScreenWidth),
            Math.Max(1, SystemParameters.VirtualScreenHeight));
        return new GestureOverlayHost(
            new[] { (Bounds: rect, Scale: 1.0) }, (_, _) => surface);
    }

    /// <summary>
    /// 自检用：显示器列表与"每台屏给哪块表面"都由调用方给 —— 一行真实显示器都不查。
    ///
    /// 用来钉**接线**：断言 <see cref="AddPoint"/> 真的把点喂给了"点所在那台屏"的窗口。
    /// 只断言 <see cref="PickMonitor"/> 是不够的（TD-08 的前车之鉴：判据对、没接线）。
    /// </summary>
    internal static GestureOverlayHost ForTest(
        IReadOnlyList<(Rect Bounds, double Scale)> monitors,
        Func<Rect, double, IOverlaySurface> surfaceFactory)
        => new(monitors, surfaceFactory);

    // ───────────────────── Win32 ─────────────────────

    private delegate bool MonitorEnumProc(IntPtr hMonitor, IntPtr hdc, IntPtr rect, IntPtr data);

    [DllImport("user32.dll")]
    private static extern bool EnumDisplayMonitors(IntPtr hdc, IntPtr clip, MonitorEnumProc proc, IntPtr data);
}
