using System;
using System.Collections.Generic;
using System.Windows.Threading;
using InputPlus.Core.Input;
using InputPlus.Core.Interop;
using InputPlus.Core.Settings;
using InputPlus.Core.Text;

namespace InputPlus.Core.Bar;

/// <summary>
/// 「划词横条」的总装：什么时候弹、弹在哪儿、点了之后干什么、什么时候收。
///
/// 为什么它不直接引用 <c>AppHost</c>：<c>Core</c> 层不引用 <c>UI</c> 层是这个项目
/// 一直在守的一条线（<c>Core</c> 里不出现 WPF 窗口类型）。这里只要四样东西：
/// 取最新配置、取最新选区、存盘、推送回界面线程。四样都用委托/接口传进来，
/// 于是自检可以拿一个假的配置器把它整条逻辑跑一遍，而不必造一个 AppHost。
///
/// 触发链路（**绝不自己装钩子**）：
///   Raw Input / 低级钩子 → <see cref="KeyboardHook.MouseSeen"/>（纯观察）
///   → 左键抬起 → 40ms 后读 <see cref="SelectionWatcher.LastSelectionWithin"/>
///   → 有新鲜文字就弹。
///
/// 为什么用 MouseSeen 而不是 MouseButtonEvent：后者的返回值就是"吞不吞"，
/// 多播委托只取**最后一个**订阅者的返回值 —— 后订阅它就会静默改掉引擎的判定
/// （见 KeyboardHook.MouseSeen 的注释）。这里要的只是"左键抬起了"这个事实。
/// </summary>
public sealed class BarService : IDisposable
{
    private readonly Func<AppSettings> _settings;
    private readonly Func<SelectionWatcher?> _selection;
    private readonly Action _save;
    private readonly Dispatcher _dispatcher;
    private readonly KeyboardHook _hook;
    private readonly Func<IBarSurface> _surfaceFactory;

    private IBarSurface? _surface;
    private bool _started;

    /// <summary>最近一次左键抬起的时间戳。40ms 后再比对一次：期间又点了一次就放弃这次。</summary>
    private long _upSeq;

    /// <summary>
    /// "准备弹出的第几次"。
    ///
    /// 只服务于 <see cref="BarSettings.ShowDelayMs"/>：延迟期间用户又选了一段新的，
    /// 那一次要作废（否则延迟到时弹出的是上一段的文字）。与 <see cref="_upSeq"/>
    /// 分开计数 —— 那个管"松手那一下还算不算数"，这个管"待显示的那段话还算不算数"，
    /// 一次松手可能因为延迟而产生两个值，混用同一个序号会互相误杀。
    /// </summary>
    private long _showSeq;

    private readonly object _gate = new();
    private string _lastText = "";
    private long _lastShowTick = long.MinValue;

    /// <summary>
    /// "TriggerMode=active 但 ActiveCapture=false"这件事只记一次日志。
    ///
    /// 那个分支在**每次松手**都会走到，不记一次的话，用户开着横条用一天，
    /// 日志里就是几千行同一句警告，真正的问题反而被淹掉。
    /// </summary>
    private bool _warnedActiveMismatch;

    /// <summary>窗口是否可见。**不能**从钩子线程读 <c>Window.IsVisible</c>（跨线程访问 WPF 对象会抛）。</summary>
    private volatile bool _visible;

    /// <summary>
    /// 横条窗口的 HWND。给 <see cref="OnMouseDownAnywhere"/> 用 ——
    /// 那一段跑在钩子线程上，**不能**碰 <c>Window</c> 对象（跨线程访问 WPF 会抛），
    /// 所以只在界面线程把句柄抄一份出来，钩子线程只读这个 <see cref="IntPtr"/>。
    ///
    /// 必须在 <see cref="DoShow"/> 里子窗口<b>建好之后</b>赋值：
    /// <c>EnsureSurface()</c> 那一刻 <see cref="IBarSurface.Handle"/> 还是 <c>Zero</c>
    /// （WPF 窗口的 HWND 要等第一次 Show 才由 <c>HwndSource</c> 建出来）。
    /// 早赋值 → 判定里 `hwnd == Zero` 直接返回 → "点横条外面收起"变成死代码
    /// （这个 bug 不报错、不崩、只是那一条交互静默失效）。
    /// </summary>
    private IntPtr _windowHwnd;

    /// <summary>
    /// 额外一个"不算点外面"的窗口句柄（网格页）。
    ///
    /// 为什么需要：点横条右端的 <c>≡</c> 会立刻打开网格窗，网格窗在横条下方，
    /// 用户接着就要点它 —— 但那次点击落在横条矩形之外，
    /// <see cref="OnMouseDownAnywhere"/> 会先把横条收掉，用户看到的是
    /// "点了 ≡，条没了，网格页孤零零地挂在那儿"。把网格窗的矩形也纳入"内部"即可。
    ///
    /// 与 <see cref="_windowHwnd"/> 同样的理由：只在界面线程写，钩子线程只读这个指针。
    /// </summary>
    private IntPtr _extraHwnd;

    /// <summary>同一段文字 800ms 内不重复弹。</summary>
    private const int DedupeMs = 800;

    /// <summary>左键抬起之后等 40ms 再读选区：此刻选区才最终确定，剪贴板序号也才稳。</summary>
    private const int ReadDelayMs = 40;

    /// <summary>选区"新鲜"的时间窗。超过它的一律当没有 —— 否则会拿去搜十分钟前复制的那段。</summary>
    private static readonly TimeSpan FreshWindow = TimeSpan.FromSeconds(3);

    internal BarService(
        Func<AppSettings> settings,
        Func<SelectionWatcher?> selection,
        Action save,
        Dispatcher dispatcher,
        KeyboardHook hook,
        Func<IBarSurface> surfaceFactory,
        Action<BarService>? openGrid = null)
    {
        _settings = settings;
        _selection = selection;
        _save = save;
        _dispatcher = dispatcher;
        _hook = hook;
        _surfaceFactory = surfaceFactory;
        _openGrid = openGrid;
    }

    /// <summary>
    /// 打开网格页（由 <c>AppHost</c> 注入）。为 null 时 <c>≡</c> 只记一行日志 ——
    /// 自检/演示里没有宿主是正常情况，不能因此崩。
    /// </summary>
    private readonly Action<BarService>? _openGrid;

    /// <summary>
    /// 登记"这一屏之外的第二个窗口"（网格页）。传 <see cref="IntPtr.Zero"/> 表示它关掉了。
    /// 必须成对调用 —— 窗口关了不清，那个矩形会一直挡着"点外面收起"
    /// （用户点哪儿都收不起来，只有打字或超时才收）。
    /// </summary>
    internal void SetExtraWindow(IntPtr hwnd) => _extraHwnd = hwnd;

    /// <summary>当前横条带着的那段文字（网格页双击执行时要用同一段）。</summary>
    internal string CurrentText
    {
        get
        {
            try { return _surface?.CurrentText ?? ""; }
            catch (Exception ex) { CoreLog.Swallow(ex, "读横条当前文字"); return ""; }
        }
    }

    /// <summary>网格页开着时把横条"钉"住，关掉再放开（转给表面，见 <see cref="IBarSurface.HoldOpen"/>）。</summary>
    internal void HoldBarOpen(bool hold)
    {
        try { _surface?.HoldOpen(hold); }
        catch (Exception ex) { CoreLog.Swallow(ex, "横条保持显示"); }
    }

    /// <summary>
    /// 横条窗口的 HWND（0 = 还没建出来）。
    ///
    /// 给"更多引擎"面板定位用（<see cref="TryGetSurfaceRect"/>）：面板要贴在横条下方、
    /// 下方放不下就翻到上方，而"横条在屏幕上的哪一块"只有它自己的句柄答得出来。
    /// </summary>
    internal IntPtr SurfaceHandle
    {
        get
        {
            try { return _surface?.Handle ?? IntPtr.Zero; }
            catch (Exception ex) { CoreLog.Swallow(ex, "读横条句柄"); return IntPtr.Zero; }
        }
    }

    /// <summary>
    /// 横条当前的**屏幕物理像素**矩形。取不到返回 false（不抛）。
    ///
    /// 面板定位与翻转（PRD P1-2）全靠它。为什么不用 <c>_windowHwnd</c>：
    /// 那是"点外面收起"用的缓存值，只在弹条时更新；这里要的是**此刻**的矩形
    /// —— 用户可能刚把横条拖过位置（长按拖拽只改排序，但多屏切换后 DPI 会变）。
    /// </summary>
    internal bool TryGetSurfaceRect(out NativeMethods.RECT rect)
    {
        rect = default;
        try
        {
            IntPtr hwnd = SurfaceHandle;
            if (hwnd == IntPtr.Zero) hwnd = _windowHwnd;
            if (hwnd == IntPtr.Zero) return false;
            return NativeMethods.GetWindowRect(hwnd, out rect);
        }
        catch (Exception ex)
        {
            CoreLog.Swallow(ex, "取横条矩形");
            return false;
        }
    }

    /// <summary>当前是否启用（读配置，不缓存 —— 设置页改完要立刻生效）。</summary>
    public bool Enabled
    {
        get
        {
            try { return _settings().Bar.Enabled; }
            catch (Exception ex) { CoreLog.Swallow(ex, "读取横条开关"); return false; }
        }
    }

    /// <summary>挂上观察回调。重复调用安全。</summary>
    public void Start()
    {
        if (_started) return;
        _started = true;
        _hook.MouseSeen += OnMouseSeen;
        _hook.MouseDownEvent += OnMouseDownAnywhere;
        _hook.KeySeen += OnKeySeen;
        CoreLog.Info("划词横条：观察回调已挂上（" + (Enabled ? "已启用" : "当前关着") + "）");
    }

    /// <summary>摘掉观察回调（重新加载配置 / 退出时）。</summary>
    public void Stop()
    {
        if (!_started) return;
        _started = false;
        try { _hook.MouseSeen -= OnMouseSeen; } catch (Exception ex) { CoreLog.Swallow(ex, "摘除横条鼠标观察"); }
        try { _hook.MouseDownEvent -= OnMouseDownAnywhere; } catch (Exception ex) { CoreLog.Swallow(ex, "摘除横条点外收起"); }
        try { _hook.KeySeen -= OnKeySeen; } catch (Exception ex) { CoreLog.Swallow(ex, "摘除横条键盘观察"); }
        Hide();
    }

    public void Dispose()
    {
        Stop();
        try { _surface?.Shutdown(); } catch (Exception ex) { CoreLog.Swallow(ex, "销毁横条窗口"); }
        _surface = null;
        /* 窗口没了，句柄必须一起清掉：否则"点外收起"会拿一个已经销毁的句柄去 GetWindowRect，
         * 失败时返回 false 会提前 return，虽然不至于崩，但下一次弹出来之前那一段是瞎的。 */
        _windowHwnd = IntPtr.Zero;
    }

    // ── 钩子线程：只允许做"记时间戳 + 排任务" ──

    private void OnMouseSeen(int vk, bool down, bool injected)
    {
        if (vk != 0x01 || down || injected) return;      // 只认"真人按下的左键抬起"

        BarSettings bar;
        try { bar = _settings().Bar; }
        catch { return; }                                 /* 钩子线程上吞掉一切异常 */

        if (!bar.Enabled) return;

        string mode = bar.TriggerMode ?? "";
        if (string.Equals(mode, "hotkey", StringComparison.OrdinalIgnoreCase)) return;
        if (string.Equals(mode, "ctrl", StringComparison.OrdinalIgnoreCase) && !CtrlDown()) return;

        /* 主动取词要**两个条件同时成立**：TriggerMode=active 且 ActiveCapture=true。
         * 只改了一个（手改 json、老配置、或者以后有人把开关单独摆到界面上）时
         * 按被动路径走 —— 但必须留一行日志，静默降级是最难排查的那种失效：
         * 用户说"我选了主动取词，它从来不取"，而日志里一个字都没有。 */
        bool active = string.Equals(mode, "active", StringComparison.OrdinalIgnoreCase);
        if (active && !bar.ActiveCapture)
        {
            if (!_warnedActiveMismatch)
            {
                _warnedActiveMismatch = true;
                CoreLog.Warn("[横条] TriggerMode=active 但 ActiveCapture=false，这轮改走被动通道（只认用户自己复制的文字）");
            }
            active = false;
        }

        long seq = Interlocked.Increment(ref _upSeq);

        /* 40ms 的等待必须在后台线程：钩子回调里只要 block 超过系统的 300ms 限制，
         * 整条低级钩子会被静默摘掉（表现是"鼠标突然不好使"）。 */
        _ = Task.Run(async () =>
        {
            try
            {
                if (active)
                {
                    /* 主动通道**自己带 40ms settle**（TryCapture 的第一步，见
                     * SelectionCapture 类注释），这里不再多等一次 ——
                     * 两处都等就是"松手到弹条"多花 40ms，而这个功能唯一的
                     * 体验指标就是"弹得多快"。 */
                    string? captured = SelectionCapture.TryCapture();
                    if (Interlocked.Read(ref _upSeq) != seq) return;

                    /* ★ 只取到**非空**文字时才弹（除非用户显式关掉「没取到文字就不弹」）。
                     * 关掉主动取词的用户最烦的是"我什么都没选，它闪了一下"；
                     * 而关掉 NeedsText 的人要的正是"这一条能点识图/文字识别"。 */
                    if (captured == null && bar.NeedsText) return;

                    /* 让被动观察者也知道这段文字（右键"最近用过"、二次弹出时
                     * 的 LastSelection 都靠它）。NoteCapture 刻意**不触发**
                     * Captured 事件 —— 触发了就是一次松手弹两条。 */
                    _selection()?.NoteCapture(captured ?? "");
                    ShowText(captured ?? "");
                    return;
                }

                await Task.Delay(ReadDelayMs).ConfigureAwait(false);
                /* 期间用户又点了一下：这次抬起已经过期，交给新那次去处理。 */
                if (Interlocked.Read(ref _upSeq) != seq) return;
                TryShowFromSelection();
            }
            catch (Exception ex) { CoreLog.Swallow(ex, "横条取词"); }
        });
    }

    /// <summary>用户点了屏幕任何地方 —— 如果点在横条（或网格页）外面就收起。</summary>
    private void OnMouseDownAnywhere(int x, int y, int msg)
    {
        if (!_visible) return;
        try
        {
            IntPtr hwnd = _windowHwnd;
            if (hwnd == IntPtr.Zero || !NativeMethods.GetWindowRect(hwnd, out NativeMethods.RECT rc)) return;

            /* 窗口本身是 WS_EX_NOACTIVATE，点它的时候**不会**产生激活/失焦事件，
             * 所以"点外面收起"只能靠全局鼠标观察兜底（和 Qbar 那段是同一个理由）。
             * 注意矩形比窗口本身外扩 2px：贴着圆角那一下常常差一个像素，
             * 判在"外面"会让横条在执行点击之前就消失。 */
            if (x >= rc.Left - 2 && x <= rc.Right + 2 && y >= rc.Top - 2 && y <= rc.Bottom + 2) return;

            /* 网格页同理：它是横条叫出来的，在横条下方，点它不能算"点外面"。 */
            IntPtr extra = _extraHwnd;
            if (extra != IntPtr.Zero && NativeMethods.GetWindowRect(extra, out NativeMethods.RECT ex))
            {
                if (x >= ex.Left - 2 && x <= ex.Right + 2 && y >= ex.Top - 2 && y <= ex.Bottom + 2) return;
            }

            _dispatcher.BeginInvoke(new Action(Hide), DispatcherPriority.Normal);
        }
        catch (Exception ex) { CoreLog.Swallow(ex, "横条点外收起"); }
    }

    /// <summary>用户又开始打字 → 收起（横条挡着他要输入的地方了）。</summary>
    private void OnKeySeen(int vk, bool down, bool injected)
    {
        if (!_visible || !down || injected) return;
        if (IsModifierOrLock(vk)) return;       // 只按 Shift/Ctrl 不算"打字"
        _dispatcher.BeginInvoke(new Action(Hide), DispatcherPriority.Normal);
    }

    private static bool IsModifierOrLock(int vk) => vk switch
    {
        0x10 or 0x11 or 0x12 => true,   // Shift / Ctrl / Alt
        0x14 or 0x90 or 0x91 => true,   // CapsLock / NumLock / ScrollLock
        0x5B or 0x5C => true,           // 左右 Win
        0xA0 or 0xA1 or 0xA2 or 0xA3 or 0xA4 or 0xA5 => true,  // 左右 Shift/Ctrl/Alt
        _ => false,
    };

    private static bool CtrlDown()
    {
        try { return (NativeMethods.GetAsyncKeyState(0x11) & 0x8000) != 0; }
        catch { return false; }
    }

    private void TryShowFromSelection()
    {
        SelectionWatcher? watcher = _selection();
        string? text = watcher?.LastSelectionWithin(FreshWindow);

        /* 没取到文字时弹不弹，同样归 <c>NeedsText</c> 管。这条以前是硬编码
         * `text == null` 就直接 return —— 与主动通道各自写一套判断，
         * 于是"关掉没取到文字就不弹"只在一条通道上生效，另一条照旧静默不弹。 */
        bool needsText = true;
        try { needsText = _settings().Bar.NeedsText; } catch { }
        if (text == null && needsText) return;

        ShowText(text ?? "");
    }

    /// <summary>
    /// 拿一段文字弹横条（两条通道共用）：裁长度、去重、取锚点、按配置延迟。
    ///
    /// 抽出来是因为主动通道与被动通道**必须**用同一套去重与长度裁剪 ——
    /// 两条各写一遍，迟早一条限 2000 字、另一条不限，用户贴一篇长文进搜索框
    /// 会被站点拒绝，而换一种触发方式就好了，这比"两边都错"更难查。
    /// </summary>
    private void ShowText(string text)
    {
        text = text.Trim();

        /* 空文字能不能弹，由 <c>NeedsText</c> 说了算（Quick Achieve 那档"没取到文字
         * 就不弹"）。关掉它是有实际用途的：自绘界面（游戏、部分 Electron 应用）取不到
         * 选区，但用户仍想拿这条去点「识图 / 文字识别」—— 那就需要一条空着但能点的横条。
         * 开着时空条一律不弹：拖滚动条、拖画布、拖图片不该冒出一条什么都没有的浮条。 */
        bool needsText = true;
        try { needsText = _settings().Bar.NeedsText; } catch { /* 读不到就按默认（要文字） */ }
        if (text.Length == 0 && needsText) return;

        /* 极长的选区（整篇文章）会让搜索 URL 长到被站点拒绝，
         * 也会让日志/剪贴板不成样子。2000 字符足够覆盖"一段话"的场景。 */
        if (text.Length > 2000) text = text[..2000];

        long now = Environment.TickCount64;
        lock (_gate)
        {
            if (string.Equals(text, _lastText, StringComparison.Ordinal) && now - _lastShowTick < DedupeMs)
                return;
            _lastText = text;
            _lastShowTick = now;
        }

        if (!NativeMethods.GetCursorPos(out NativeMethods.POINT pt))
        {
            pt = new NativeMethods.POINT(0, 0);
        }

        /* 出现延迟：松手之后等一会儿再弹。
         * 存在的理由是"快速拖选时横条挡手"—— 不是弹得慢，是弹得太急。
         * 延迟期间用户又选了一段新的，这一次就该作废（_showSeq 递增），
         * 否则屏幕上弹出来的是上一段的文字，而用户已经在看下一段了。 */
        int delay = 0;
        try { delay = _settings().Bar.ShowDelayMs; } catch { }
        delay = Math.Clamp(delay, 0, 1500);

        if (delay <= 0)
        {
            ShowAt(text, pt);
            return;
        }

        long mySeq = Interlocked.Increment(ref _showSeq);
        _dispatcher.BeginInvoke(new Action(async () =>
        {
            try
            {
                await Task.Delay(delay).ConfigureAwait(true);
                if (Interlocked.Read(ref _showSeq) != mySeq) return;   // 期间又选了一段，这次作废
                DoShow(text, pt);
            }
            catch (Exception ex) { CoreLog.Swallow(ex, "横条出现延迟"); }
        }), DispatcherPriority.Normal);
    }

    // ── 界面线程 ──

    /// <summary>对外：在 <paramref name="anchor"/>（物理像素）附近弹出，带着这段文字。</summary>
    public void ShowAt(string text, NativeMethods.POINT anchor)
    {
        if (_dispatcher.CheckAccess()) DoShow(text, anchor);
        else _dispatcher.BeginInvoke(new Action(() => DoShow(text, anchor)), DispatcherPriority.Normal);
    }

    /// <summary>对外：收起。</summary>
    public void Hide()
    {
        if (_dispatcher.CheckAccess()) DoHide();
        else _dispatcher.BeginInvoke(new Action(DoHide), DispatcherPriority.Normal);
    }

    /// <summary>
    /// 「只认热键」那一档被按下时走这一条（由 <see cref="BarHotkeyService"/> 调）。
    ///
    /// 取一次词，然后走**与"松手弹出"完全同一条**显示路径（<see cref="ShowText"/>：
    /// 长度裁剪、同文去重、出现延迟、<see cref="BarSettings.NeedsText"/> 判空全在里面）。
    /// 为什么不另写一套：去重与裁剪在两处各写一遍，迟早一条限 2000 字、另一条不限 ——
    /// 那正是"换个触发方式就好了"这种最难查的怪现象的来源。
    ///
    /// 为什么整个取词必须离开调用线程：<c>WM_HOTKEY</c> 在界面线程上投递，
    /// 而 <see cref="SelectionCapture.TryCapture"/> 要跑 STA 线程再等 settle，
    /// 在界面线程上同步等就是一次可感知的卡顿 —— 热键唯一的体验指标就是"按下去就有反应"。
    /// 这与 <see cref="OnMouseSeen"/> 里"40ms 等待必须放到后台线程"是同一条纪律。
    /// </summary>
    public void TriggerFromHotkey()
    {
        BarSettings bar;
        try { bar = _settings().Bar; } catch { return; }
        if (!bar.Enabled) return;

        _ = Task.Run(() =>
        {
            try
            {
                /* 主动通道自带 40ms settle（见 SelectionCapture 的类注释），这里不再多等。 */
                string? captured = SelectionCapture.TryCapture();

                /* 热键是**用户明确按下**的，所以"没取到文字"这一档同样归 NeedsText 管：
                 * 关掉它的人要的正是"按一下弹一条空条"，可以拿它点识图 / 文字识别。 */
                if (captured == null && bar.NeedsText)
                {
                    CoreLog.Info("[横条] 热键：没取到文字，按「没取到文字就不弹」跳过");
                    return;
                }

                /* 先让被动观察者也知道这段文字（右键"最近用过"、二次弹出时读的 LastSelection
                 * 都靠它）。NoteCapture 刻意**不触发** Captured 事件 —— 触发了就是一次按两下。 */
                _selection()?.NoteCapture(captured ?? "");
                ShowText(captured ?? "");
            }
            catch (Exception ex) { CoreLog.Swallow(ex, "横条热键取词"); }
        });
    }

    private void DoShow(string text, NativeMethods.POINT anchor)
    {
        try
        {
            BarSettings bar = _settings().Bar;
            bar.EnsureDefaults();

            /* ★ 按应用绑定必须在**弹出前**判一次（不是渲染时判）：
             * 渲染时判的话，用户切了窗口横条内容不会跟着变 —— 一条浮在屏幕上的东西
             * 和它声称指向的那个应用对不上，比不弹更迷惑。 */
            string app = BarAppRules.CurrentAppName();
            IReadOnlyList<string> names = BarAppRules.ItemsFor(bar, app, out bool suppressed);
            if (suppressed)
            {
                CoreLog.Info($"划词横条：{app} 在「按应用」里被设为停用，这一屏不弹");
                return;
            }

            /* v1.9.0（T02d）：换到 <see cref="BarEntries.Resolve"/> —— 它认得
             * <c>c:</c>（自定义引擎）/ <c>g:</c>（智能直达）/ <c>|</c>，
             * 对纯引擎名的行为与旧出口 <c>BarCatalog.Resolve</c> 逐字节相同
             * （内部仍走 <c>BarCatalog.Find</c>），未知 token 跳过 + 记一次日志。
             *
             * 为什么不用 <c>ResolveFromSettings(bar)</c>：那一条忽略「按应用」规则，
             * 而这里刚取到的 <c>names</c> 可能正是某条规则的那份列表 ——
             * 换成它会让"按应用"的用户横条内容全部退回默认列表（静默的功能退化）。 */
            List<BarEngineItem> items = BarEntries.Resolve(names, bar);
            if (items.Count == 0)
            {
                /* 一个引擎都没有时不弹：弹一块"这里什么都没有"的板子比不弹更糟。 */
                CoreLog.Info("划词横条：配置里没有任何可用引擎，不弹");
                return;
            }

            IBarSurface win = EnsureSurface();
            win.ShowBar(text, anchor, items, bar);
            _visible = win.IsVisible;

            /* ShowBar 返回之后 HWND 才存在（OnSourceInitialized 里建的），
             * 抄一份给钩子线程用。写的是指针宽度的对齐字段，x64 上单次写是原子的；
             * 钩子线程读到的要么是 Zero（还没赋值），要么是完整句柄，不会读到半个。 */
            _windowHwnd = win.Handle;

            /* 这一行是"横条真的画出来了"的唯一证据（--bar-demo 也靠它）。
             * 宽高取 ActualWidth/Height —— ShowBar 里已经 UpdateLayout 过，
             * 所以这两个值此刻是真实布局结果，不是 NaN/0。
             * cells= 是视觉格子数（= engines + 右端那个 ≡），自检/验收按它核"≡ 没占名额"。 */
            CoreLog.Info($"bar shown w={win.ActualWidth:0} h={win.ActualHeight:0} " +
                         $"engines={items.Count} cells={BarLayout.CellCount(items.Count)} " +
                         $"app={(app.Length == 0 ? "(未取到)" : app)} " +
                         $"anchor=({anchor.X},{anchor.Y}) text={text.Length}字");
        }
        catch (Exception ex)
        {
            CoreLog.Error("弹出划词横条失败", ex);
        }
    }

    private void DoHide()
    {
        try
        {
            _visible = false;
            _surface?.HideBar();
        }
        catch (Exception ex)
        {
            CoreLog.Swallow(ex, "收起划词横条");
        }
    }

    /// <summary>
    /// 懒建表面。**只建一次**，之后一直复用 —— 关过的 WPF 窗口不能再 Show
    /// （Qbar 那边为此专门写过重建兜底，这里干脆不关，只 Hide）。
    /// </summary>
    private IBarSurface EnsureSurface()
    {
        if (_surface != null) return _surface;

        IBarSurface surface = _surfaceFactory();
        surface.PickedMany += OnPickedMany;
        surface.GridRequested += OnGridRequested;
        surface.Reordered += OnReordered;
        _surface = surface;
        return surface;
    }

    /// <summary>
    /// 用户拖完顺序了：写进配置并落盘。
    ///
    /// 这里是**唯一**允许改 <see cref="BarSettings.Items"/> 顺序的地方（设置页除外）：
    /// 窗口只管算"拖成了什么样"，落盘走 <c>_save</c>（防抖队列），
    /// 于是"拖完关掉程序"不会丢顺序。
    /// </summary>
    private void OnReordered(IReadOnlyList<string> names)
    {
        try
        {
            BarSettings bar = _settings().Bar;
            bar.Items = new List<string>(names ?? Array.Empty<string>());
            _save();
        }
        catch (Exception ex)
        {
            CoreLog.Error("保存横条新顺序失败", ex);
        }
    }

    /// <summary>
    /// 用户点了 <c>≡</c>：叫宿主开「更多引擎」面板。
    ///
    /// ⚠ v1.8.16 起这里**不再 acquire/release 抑制位**（<see cref="IBarSurface.HoldOpen"/>）。
    ///
    /// 为什么改了：抑制位从 bool 换成了 <see cref="BarHoldCounter"/>（计数），
    /// 而持有者原本就有两个 —— 这里一次、<see cref="BarGridWindow"/> 自己的 ctor 一次
    /// —— 但释放只有窗口 <c>Closed</c> 一次。bool 下多 acquire 一次看不出来，
    /// 计数下就变成"永久漏 1"：横条再也收不回去。
    /// 于是 acquire/release 收敛到**窗口实例那一对**（ctor acquire、Closed release，
    /// 另有一个一次性守卫防 Show() 抛异常）。安全性依据：
    /// <c>OnGridRequested → _openGrid → new BarGridWindow(...)</c> 是**同一个
    /// dispatcher 帧内的同步调用链**，<c>_autoHideTimer</c> 不可能在中间 tick。
    ///
    /// <see cref="AppHost.Windows.ShowBarGrid"/> 的 catch 里那句 <c>HoldBarOpen(false)</c>
    /// 保留（防 Show() 抛异常时漏释放）；<see cref="BarHoldCounter"/> 的下限是 0，
    /// 多余的那一次 release 无害。
    /// </summary>
    private void OnGridRequested()
    {
        try
        {
            Action<BarService>? open = _openGrid;
            if (open == null)
            {
                /* 没有界面宿主（自检 / 演示模式）：什么都没 acquire，于是也不需要释放。 */
                CoreLog.Warn("横条：点了「≡」，但当前没有界面宿主（自检/演示模式），不打开面板");
                return;
            }
            open(this);
        }
        catch (Exception ex)
        {
            CoreLog.Error("打开横条面板失败", ex);
        }
    }

    /// <summary>
    /// 一批点击（1 个或 Shift 多选的 N 个）。
    ///
    /// 执行策略本身在 <see cref="BarMultiSelect.Run"/> 里（纯逻辑、可自检）；
    /// 这里只做三件只有服务知道的事：用当前文字、记"最近用过"、收起。
    /// </summary>
    private void OnPickedMany(IReadOnlyList<BarEngineItem> plan)
    {
        try
        {
            string text = _surface?.CurrentText ?? "";
            BarBatchResult result = BarMultiSelect.Run(plan, text, BarExecutor.Execute);

            if (result.Rejected)
            {
                /* 窗口那边已经拦过一次（选中第 9 个时就不让选了），这里是第二道闸：
                 * 配置里被外面改过的选中集合、以后加的程序化调用都可能绕过界面。 */
                CoreLog.Warn("横条：一次要执行 " + result.Attempted + " 个，超过上限，整批拒绝");
                return;
            }

            /* 成功才记"最近用过"：失败也记的话，用户下次右键第一个看到的就是
             * 那个点了没反应的东西。多选时记的是**每一个成功的**，顺序即执行顺序。 */
            if (result.SuccessNames.Count > 0)
            {
                try
                {
                    bool changed = false;
                    foreach (string name in result.SuccessNames)
                    {
                        if (_settings().Bar.RememberRecent(name)) changed = true;
                    }
                    if (changed) _save();
                }
                catch (Exception ex) { CoreLog.Swallow(ex, "记录横条最近用过"); }
            }

            if (result.Error.Length > 0)
                CoreLog.Info("横条：批量执行 " + result.Succeeded + "/" + result.Attempted + " 成功 —— " + result.Error);
        }
        catch (Exception ex)
        {
            CoreLog.Error("横条执行引擎失败", ex);
        }
        finally
        {
            /* 无论成败都收起：用户已经点过了，一条挡在那里的浮条只会让人再点一次。
             *
             * **不要**在这里补一句 `_surface.HoldOpen(false)`（v1.8.16 第二轮删掉的）：
             * 抑制位现在是计数式的（BarHoldCounter），"更多引擎"面板开着的时候自己
             * acquire 了一份。横条这边多 release 一次会把计数拽到 0，面板被误关 ——
             * 而释放自己那份是 acquire 方（BarGridWindow）的责任，不是这里。
             * 收起横条本身走 DoHide()，跟抑制位的持有者无关。 */
            DoHide();
        }
    }
}

