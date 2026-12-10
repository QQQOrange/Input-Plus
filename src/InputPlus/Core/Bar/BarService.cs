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

            List<BarEngineItem> items = BarCatalog.Resolve(names);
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
    /// 用户点了 <c>≡</c>：开网格页，并让横条**保持显示**（它是网格页的"来处"）。
    ///
    /// 三件事的顺序不能反：
    ///   ① 先 <see cref="IBarSurface.HoldOpen"/> —— 否则 3 秒自动收起会在网格页刚打开时把横条抽走；
    ///   ② 再叫宿主开窗（宿主负责把新窗口的 HWND 交回 <see cref="SetExtraWindow"/>）；
    ///   ③ 打开失败就恢复自动收起，别让横条永久钉在屏幕上。
    /// </summary>
    private void OnGridRequested()
    {
        try
        {
            _surface?.HoldOpen(true);
            Action<BarService>? open = _openGrid;
            if (open == null)
            {
                CoreLog.Warn("横条：点了「≡」，但当前没有界面宿主（自检/演示模式），不打开网格页");
                _surface?.HoldOpen(false);
                return;
            }
            open(this);
        }
        catch (Exception ex)
        {
            CoreLog.Error("打开横条网格页失败", ex);
            try { _surface?.HoldOpen(false); } catch { /* 已经收不回来的情况不再处理 */ }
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
                _surface?.HoldOpen(false);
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
            /* 无论成败都收起：用户已经点过了，一条挡在那里的浮条只会让人再点一次。 */
            try { _surface?.HoldOpen(false); } catch { /* 收起路径上不再关心 */ }
            DoHide();
        }
    }
}

