using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Windows;
using InputPlus.Core.Interop;
using static InputPlus.Core.Interop.NativeMethods;

namespace InputPlus.Core.Windows;

public sealed record WindowInfo(IntPtr Handle, string Title, string ClassName, string ExePath, string ExeName)
{
    public string Display => string.IsNullOrWhiteSpace(Title) ? Loc.F("{0} (无标题)", ExeName) : Title;
}

public enum SnapSide
{
    Left, Right, Top, Bottom,
    TopLeft, TopRight, BottomLeft, BottomRight,
    Center, Maximize, Minimize,
}

/// <summary>窗口操作封装（激活、贴边、置顶、透明、关闭……）。</summary>
public static class WindowService
{
    private static readonly HashSet<string> IgnoredClasses = new(StringComparer.OrdinalIgnoreCase)
    {
        "Progman", "WorkerW", "Shell_TrayWnd", "Shell_SecondaryTrayWnd", "Windows.UI.Core.CoreWindow",
        "ApplicationFrameWindow_", "DV2ControlHost", "MsgrIMEWindowClass", "SysShadow", "Button",
        "Windows.Internal.Shell.TabProxyWindow", "XamlExplorerHostIslandWindow",
    };

    public static IntPtr Foreground => GetForegroundWindow();

    /// <summary>
    /// 取窗口的根（顶层）窗口句柄。
    ///
    /// 前台窗口常是某个程序的子窗口或模态对话框（HWND 与主窗口不同），
    /// 判断“这个程序是否已在前台”时必须归一到根窗口再比，
    /// 否则会误判成“没激活过”。
    /// </summary>
    public static IntPtr RootOf(IntPtr hwnd)
    {
        if (hwnd == IntPtr.Zero) return IntPtr.Zero;
        var root = GetAncestor(hwnd, GA_ROOT);
        return root == IntPtr.Zero ? hwnd : root;
    }

    public static bool Exists(IntPtr hwnd) => hwnd != IntPtr.Zero && IsWindow(hwnd);

    public static WindowInfo? Describe(IntPtr hwnd)
    {
        if (hwnd == IntPtr.Zero || !IsWindow(hwnd)) return null;
        hwnd = GetAncestor(hwnd, GA_ROOT);

        /* 目标窗口没响应时**不要**去取标题：GetWindowText 对别的进程本质是
         * SendMessage(WM_GETTEXT)，会一直等到系统超时（数秒）。
         * 这段代码在按键动作线程 / 窗口枚举里跑，卡一次就是"所有快捷键没反应"。
         * 标题留空即可 —— 调用方拿它做匹配或显示，空串都是安全的。 */
        var title = "";
        if (!NativeMethods.IsHungAppWindow(hwnd))
        {
            var sb = new StringBuilder(512);
            GetWindowText(hwnd, sb, sb.Capacity);
            title = sb.ToString();
        }

        var cls = new StringBuilder(256);
        GetClassName(hwnd, cls, cls.Capacity);
        GetWindowThreadProcessId(hwnd, out var pid);
        var exe = GetProcessPath(pid);
        var exeName = string.IsNullOrEmpty(exe) ? "" : Path.GetFileName(exe);
        return new WindowInfo(hwnd, title, cls.ToString(), exe, exeName);
    }

    public static WindowInfo? ForegroundInfo() => Describe(Foreground);

    /// <summary>取窗口所属进程 ID（供自检使用）。</summary>
    public static void GetWindowThreadProcessIdForTest(IntPtr hwnd, out uint pid) =>
        GetWindowThreadProcessId(hwnd, out pid);

    /// <summary>取窗口类名（用于识别桌面、任务栏等系统壳窗口）。</summary>
    public static string? ClassNameOf(IntPtr hwnd)
    {
        if (hwnd == IntPtr.Zero || !IsWindow(hwnd)) return null;
        var cls = new StringBuilder(256);
        GetClassName(hwnd, cls, cls.Capacity);
        return cls.Length > 0 ? cls.ToString() : null;
    }

    /// <summary>
    /// 取进程可执行文件路径 —— **带 700ms 缓存**。
    ///
    /// 这是一个 `OpenProcess` + `QueryFullProcessImageName` 的跨进程调用，
    /// 而在本程序里它是**热路径**：鼠标手势每次按下、平滑滚动每滚一格、
    /// Qbar 每次重建窗口列表都要问一次。实测在受保护/提权的前台窗口上单次就是几十毫秒，
    /// 而调用点经常在低级钩子回调里 —— 堵住钩子线程就是"点一下卡一下"，
    /// 超过 LowLevelHooksTimeout 还会被系统摘钩。
    ///
    /// 进程的 exe 路径在一场会话里不会变，缓存 700ms 对任何调用方都无感；
    /// 这里做**唯一一层**，别在上层再各写一份（以前 GestureService/Scroll 各有一套
    /// 自己的解析，改一处漏一处）。
    /// </summary>
    private const int ProcessPathTtlMs = 700;
    private const int ProcessPathCacheMax = 512;
    private static readonly System.Collections.Concurrent.ConcurrentDictionary<uint, (string Path, long Until)> ProcessPathCache = new();

    public static string GetProcessPath(uint pid)
    {
        if (pid == 0) return "";
        long now = Environment.TickCount64;
        if (ProcessPathCache.TryGetValue(pid, out var hit) && now < hit.Until) return hit.Path;

        string path = ReadProcessPath(pid);
        if (ProcessPathCache.Count > ProcessPathCacheMax) ProcessPathCache.Clear();
        ProcessPathCache[pid] = (path, now + ProcessPathTtlMs);
        return path;
    }

    private static string ReadProcessPath(uint pid)
    {
        IntPtr h = OpenProcess(PROCESS_QUERY_LIMITED_INFORMATION, false, pid);
        if (h == IntPtr.Zero) return "";
        try
        {
            var sb = new StringBuilder(1024);
            int size = sb.Capacity;
            return QueryFullProcessImageName(h, 0, sb, ref size) ? sb.ToString() : "";
        }
        finally { CloseHandle(h); }
    }

    public static IEnumerable<WindowInfo> EnumerateTopLevel(bool visibleOnly = true)
    {
        var list = new List<WindowInfo>();
        EnumWindows((h, _) =>
        {
            if (visibleOnly && !IsWindowVisible(h)) return true;
            if (GetWindowTextLength(h) == 0) return true;
            var info = Describe(h);
            if (info == null) return true;
            if (IgnoredClasses.Contains(info.ClassName)) return true;
            if (string.Equals(info.ExeName, Core.AppInfo.ExeName, StringComparison.OrdinalIgnoreCase)) return true;
            var ex = GetWindowLong(h, GWL_EXSTYLE);
            if ((ex & WS_EX_TOOLWINDOW) != 0) return true;
            list.Add(info);
            return true;
        }, IntPtr.Zero);
        return list;
    }

    /// <summary>用 Alt+Tab 的排序规则列出可切换窗口。</summary>
    public static List<WindowInfo> ZOrderWindows()
    {
        var list = new List<WindowInfo>();
        foreach (var w in EnumerateTopLevel())
        {
            if (!IsWindowVisible(w.Handle)) continue;
            list.Add(w);
        }
        return list;
    }

    /* ---- 搜索用窗口列表缓存 ----
     *
     * Qbar 每敲一个字符都要拿窗口列表做匹配，而 EnumerateTopLevel 会为每个顶层窗口
     * 做 GetWindowText + OpenProcess + QueryFullProcessImageName。开几十个窗口时，
     * 每次按键就是几十次跨进程查询 —— 打字会明显发涩（界面线程同步执行）。
     *
     * 搜索场景对"几百毫秒前"的窗口列表完全够用，所以这里给一份短 TTL 缓存；
     * 真正要**操作**窗口的路径（激活、绑定、还原、贴边）仍然用 ZOrderWindows() 现取，
     * 语义不变。 */
    private static readonly object SearchCacheGate = new();
    private static List<WindowInfo>? _searchCache;
    private static long _searchCacheAtMs;

    /// <summary>搜索用窗口列表（带缓存，默认 700ms 内复用上一次枚举结果）。</summary>
    public static List<WindowInfo> ZOrderWindowsCached(int ttlMs = DefaultSearchCacheMs)
    {
        long now = Environment.TickCount64;
        lock (SearchCacheGate)
        {
            if (_searchCache != null && SearchCacheFresh(now, _searchCacheAtMs, ttlMs))
                return new List<WindowInfo>(_searchCache);
        }

        var fresh = ZOrderWindows();
        lock (SearchCacheGate)
        {
            _searchCache = fresh;
            _searchCacheAtMs = Environment.TickCount64;
        }
        return new List<WindowInfo>(fresh);
    }

    /// <summary>作废搜索缓存（Qbar 打开时调用，保证第一眼看到的是最新窗口）。</summary>
    public static void InvalidateWindowSearchCache()
    {
        lock (SearchCacheGate)
        {
            _searchCache = null;
            _searchCacheAtMs = 0;
        }
    }

    /// <summary>搜索缓存默认有效期（毫秒）。</summary>
    public const int DefaultSearchCacheMs = 700;

    /// <summary>纯函数：缓存是否仍然新鲜（自检用）。</summary>
    internal static bool SearchCacheFresh(long nowMs, long builtMs, int ttlMs)
        => builtMs != 0 && ttlMs > 0 && nowMs >= builtMs && nowMs - builtMs < ttlMs;

    /// <summary>
    /// 把窗口切到前台。
    ///
    /// 直接 SetForegroundWindow 在 Win11 上经常失败（系统只允许“当前前台进程”
    /// 或“收到过用户输入”的进程抢前台）。这里的做法是：
    ///   1. 先直接试一次；
    ///   2. 失败就把“前台线程”的输入队列临时挂到当前线程上再试，
    ///      这会继承前台线程的“可设置前台”权限，成功率接近 100%；
    ///   3. 无论成功与否都必须 detach，否则两个线程的输入状态会一直纠缠。
    /// </summary>
    public static bool Activate(IntPtr hwnd)
    {
        if (hwnd == IntPtr.Zero || !IsWindow(hwnd)) return false;
        if (IsIconic(hwnd)) ShowWindowAsync(hwnd, SW_RESTORE);
        if (SetForegroundWindow(hwnd)) return true;

        uint fgThread = GetWindowThreadProcessId(GetForegroundWindow(), out _);
        uint curThread = GetCurrentThreadId();
        bool attached = false;
        try
        {
            if (fgThread != 0 && curThread != 0 && fgThread != curThread)
                attached = AttachThreadInput(curThread, fgThread, true);

            if (SetForegroundWindow(hwnd)) return true;

            BringWindowToTop(hwnd);

            /* ★ 只对**最小化**的窗口做 SW_RESTORE；最大化的窗口一个字都别碰。
             *
             * 为什么：`SW_RESTORE` 的语义是"还原成普通窗口"—— 对一个最大化的窗口调用它，
             * 结果就是**取消最大化**。而这里的目的只是"抢前台"，跟窗口大小毫无关系。
             *
             * 2026-11-30 现场（用户连续触发右上角「通知」手势）：
             *   第一次触发时目标窗口就是前台，第 228 行直接 return，一切正常；
             *   第二次触发时焦点已经被通知中心抢走，SetForegroundWindow 失败，
             *   于是掉到这条兜底路径 —— 一句无条件的 SW_RESTORE 就把用户最大化的
             *   窗口打回了普通窗口。用户看到的是"触发通知，窗口自己缩小了"，
             *   而动作本身跟窗口状态没有任何关系。 */
            if (IsIconic(hwnd)) ShowWindowAsync(hwnd, SW_RESTORE);
            return SetForegroundWindow(hwnd);
        }
        catch
        {
            return false;
        }
        finally
        {
            if (attached) AttachThreadInput(curThread, fgThread, false);
        }
    }

    /// <summary>
    /// 强行把窗口抢到前台并拿到键盘焦点 —— 用于"面板弹出后必须能立刻打字"。
    ///
    /// 为什么普通 <c>SetForegroundWindow</c> 不够：
    /// 热键触发时前台还是用户正在用的那个程序，我们并不是前台进程，
    /// Windows 的**前台锁定**（默认 2000ms 内只允许前台进程自己换前台）
    /// 会直接拒绝这次调用。而 <c>Window.Show()</c> / <c>Activate()</c>
    /// 内部就是调它 —— 失败时窗口照样显示（Topmost 还在最上面），
    /// 但键盘焦点仍留在原来的程序里，于是"面板出来了，打字却打在别处"。
    ///
    /// 三步，逐级加强：
    ///   1. <c>SetForegroundWindow</c>（碰运气，前台正好是我们时有效）；
    ///   2. <c>AttachThreadInput</c> 挂到当前前台线程上再抢 —— 这一步能过掉
    ///      大部分限制，因为输入队列共享后被当成同一个线程；
    ///   3. 仍失败则**临时**把前台锁定超时置 0 再抢，然后立刻还原
    ///      （AutoHotkey 的 #WinActivateForce 用的就是这招）。
    ///
    /// 第 3 步会动一个全局系统设置，所以只在最后才用，并且用 finally 还原。
    /// </summary>
    public static bool ForceForeground(IntPtr hwnd, bool allowUnlockTimeout = false)
    {
        if (hwnd == IntPtr.Zero || !IsWindow(hwnd)) return false;
        if (GetForegroundWindow() == hwnd) return true;

        if (IsIconic(hwnd)) ShowWindowAsync(hwnd, SW_RESTORE);

        // ① 直接抢
        if (SetForegroundWindow(hwnd) && GetForegroundWindow() == hwnd) return true;

        // ② 挂到前台线程上再抢
        uint fgThread = GetWindowThreadProcessId(GetForegroundWindow(), out _);
        uint curThread = GetCurrentThreadId();
        bool attached = false;
        try
        {
            if (fgThread != 0 && curThread != 0 && fgThread != curThread)
                attached = AttachThreadInput(curThread, fgThread, true);

            BringWindowToTop(hwnd);
            SetForegroundWindow(hwnd);
            if (GetForegroundWindow() == hwnd)
            {
                SetFocus(hwnd);
                return true;
            }
        }
        catch { }   /* 预期内：探测/重试型，失败即视为无结果 */
        finally
        {
            if (attached) AttachThreadInput(curThread, fgThread, false);
        }

        /* ③ 临时解除前台锁定。
         *
         * 这一步会广播 WM_SETTINGCHANGE 给所有窗口，开销明显，
         * 所以做成**显式开关**：调用方确认前两步反复失败后再打开，
         * 不能每次重试都做一遍。 */
        return allowUnlockTimeout && ForceForegroundUnlocking(hwnd);
    }

    /// <summary>这个窗口此刻是不是系统的前台窗口。</summary>
    public static bool ForegroundIs(IntPtr hwnd) =>
        hwnd != IntPtr.Zero && GetForegroundWindow() == hwnd;

    /// <summary>
    /// "够用就好"的抢前台：**只调一次 SetForegroundWindow，绝不 AttachThreadInput**（v1.7.53）。
    ///
    /// 为什么单独做一条：<see cref="ForceForeground"/> 的第二级会把**我们线程的输入队列**
    /// 和前台程序的挂在一起再抢。前台是 Electron/WPS 这类正忙的程序时，
    /// `AttachThreadInput` 本身就能卡几秒；而那几秒里两边线程共享输入队列，
    /// **键盘和鼠标一起停**——现场就是「在 DeepSeekRuntime 里唤出附加菜单，
    /// 接下来几秒所有按键都没反应」。
    ///
    /// 这条只碰一次 API：成功就拿到键盘焦点（Esc/数字键可用），
    /// 失败就认了（菜单照样能用鼠标点、点外面也照样收），**绝不拿输入队列去换焦点**。
    /// </summary>
    public static bool SetForegroundSimple(IntPtr hwnd)
    {
        if (hwnd == IntPtr.Zero || !IsWindow(hwnd)) return false;
        if (GetForegroundWindow() == hwnd) return true;
        try { if (SetForegroundWindow(hwnd) && GetForegroundWindow() == hwnd) return true; }
        catch { }

        /* 前台锁拒绝时的第二条（v1.7.56）：SwitchToThisWindow。
         *
         * 它就是 Alt+Tab 走的那条系统路径：**不合并输入队列**、不需要 AttachThreadInput，
         * 后台进程也能用。现场「打开文件所在位置」资源管理器是开出来了，但排在
         * DeepSeekRuntime 后面 —— 用户眼里就是"根本没打开"。 */
        try
        {
            SwitchToThisWindow(hwnd, true);
            return GetForegroundWindow() == hwnd;
        }
        catch { return false; }
    }

    [System.Runtime.InteropServices.DllImport("user32.dll")]
    private static extern void SwitchToThisWindow(IntPtr hwnd, bool altTab);

    /// <summary>临时把前台锁定超时置 0 抢焦点，随后还原（最后手段）。</summary>
    private static readonly object ForegroundUnlockGate = new();

    private static bool ForceForegroundUnlocking(IntPtr hwnd)
    {
        /* 这是进程级/系统级全局设置。两个调用并发时，后一个可能读到前一个
         * 临时写入的 0，最后把 0 永久留下。整段 GET→SET→还原必须串行。 */
        lock (ForegroundUnlockGate)
        {
            uint old = 0;
            bool changed = false;
            try
            {
                if (SystemParametersInfo(SPI_GETFOREGROUNDLOCKTIMEOUT, 0, out old, 0))
                {
                    // SET 的值放在 uiParam，pvParam 必须为 NULL
                    SystemParametersInfo(SPI_SETFOREGROUNDLOCKTIMEOUT, 0, IntPtr.Zero, SPIF_SENDCHANGE);
                    changed = true;
                }

                SetForegroundWindow(hwnd);
                bool ok = GetForegroundWindow() == hwnd;
                if (ok) SetFocus(hwnd);
                return ok;
            }
            catch
            {
                return false;
            }
            finally
            {
                // 无论成败都要还原：这是全局设置，改完不还会影响所有程序
                if (changed)
                {
                    try
                    {
                        SystemParametersInfo(SPI_SETFOREGROUNDLOCKTIMEOUT, old, IntPtr.Zero, SPIF_SENDCHANGE);
                    }
                    catch { }   /* 预期内：探测/重试型，失败即视为无结果 */
                }
            }
        }
    }

    public static void Minimize(IntPtr hwnd) => ShowWindowAsync(hwnd, SW_MINIMIZE);
    public static void Restore(IntPtr hwnd) => ShowWindowAsync(hwnd, SW_RESTORE);

    /// <summary>
    /// 窗口是否处于最小化状态。
    ///
    /// 用于"按键绑定窗口"：用户按一次最小化，再按一次要能还原回来。
    /// 如果直接对最小化窗口调 SetForegroundWindow，Windows 不会帮你还原 ——
    /// 表现就是"按键没反应"。所以必须先判断这个状态再决定是 Restore 还是 Activate。
    /// </summary>
    public static bool IsMinimized(IntPtr hwnd) => IsIconic(hwnd);

    // 窗口激活不再播放任何动画（用户明确要求删掉）。
    // 只保留「弹到前台」与「最小化」两个动作，见 WindowBindingService。

    public static void ToggleMaximize(IntPtr hwnd)
    {
        if (hwnd == IntPtr.Zero) return;
        ShowWindowAsync(hwnd, IsZoomed(hwnd) ? SW_RESTORE : 3 /*SW_MAXIMIZE*/);
    }

    /// <summary>
    /// 只最大化：已经最大化的窗口**保持原样**。
    ///
    /// 和 <see cref="ToggleMaximize"/> 的区别只有一行，但语义完全不同：
    /// 手势"最大化"要的是"把它最大化"，不是"反过来"。误触时前者无副作用，
    /// 后者会把用户正在用的最大化窗口打回普通窗口。
    /// </summary>
    public static void MaximizeOnly(IntPtr hwnd)
    {
        if (hwnd == IntPtr.Zero || IsZoomed(hwnd)) return;
        ShowWindowAsync(hwnd, 3 /*SW_MAXIMIZE*/);
    }

    public static void Close(IntPtr hwnd)
    {
        if (hwnd != IntPtr.Zero) PostMessage(hwnd, 0x0010 /*WM_CLOSE*/, IntPtr.Zero, IntPtr.Zero);
    }

    public static void SetTopmost(IntPtr hwnd, bool topmost)
    {
        SetWindowPos(hwnd, topmost ? HWND_TOPMOST : HWND_NOTOPMOST, 0, 0, 0, 0,
            SWP_NOMOVE | SWP_NOSIZE | SWP_NOACTIVATE);
    }

    public static bool IsTopmost(IntPtr hwnd) => (GetWindowLong(hwnd, GWL_EXSTYLE) & WS_EX_TOPMOST) != 0;

    public static void ToggleTopmost(IntPtr hwnd)
    {
        if (hwnd == IntPtr.Zero) return;
        SetTopmost(hwnd, !IsTopmost(hwnd));
    }

    public static void SendToBottom(IntPtr hwnd)
    {
        SetWindowPos(hwnd, HWND_BOTTOM, 0, 0, 0, 0, SWP_NOMOVE | SWP_NOSIZE | SWP_NOACTIVATE);
    }

    public static void SetOpacity(IntPtr hwnd, byte alpha)
    {
        int ex = GetWindowLong(hwnd, GWL_EXSTYLE);
        SetWindowLong(hwnd, GWL_EXSTYLE, ex | WS_EX_LAYERED);
        SetLayeredWindowAttributes(hwnd, 0, alpha, 0x2 /*LWA_ALPHA*/);
    }

    /// <summary>循环切换窗口透明度档位。</summary>
    public static byte NextOpacity(IntPtr hwnd)
    {
        PruneOpacityCache();
        var current = OpacityOf.GetValueOrDefault(hwnd, (byte)255);
        byte next = current switch
        {
            > 235 => 215,
            > 195 => 175,
            > 155 => 135,
            > 115 => 90,
            _ => 255,
        };
        OpacityOf[hwnd] = next;
        if (next == 255)
        {
            int ex = GetWindowLong(hwnd, GWL_EXSTYLE);
            SetWindowLong(hwnd, GWL_EXSTYLE, ex & ~WS_EX_LAYERED);
        }
        else
        {
            SetOpacity(hwnd, next);
        }
        return next;
    }

    /// <summary>
    /// 本程序会把窗口压到这几档（见 <see cref="NextOpacity"/>）。
    ///
    /// 这不是"好看的档位表"，而是 <c>--reset-opacity</c> 唯一的安全依据：
    /// alpha 正好等于其中之一，才认为"是我们干的"。别的程序自己用 layered 做
    /// 半透明（浏览器、播放器、WPF 弹层）时的 alpha 是任意值，基本不会撞上这四档；
    /// 撞上了也只是把人家恢复成不透明 —— 比把用户真正的窗口留在 35% 灰要轻得多。
    /// </summary>
    private static readonly byte[] OurOpacitySteps = { 215, 175, 135, 90 };

    /// <summary>这个 alpha 是不是本程序压下去的那几档之一。</summary>
    public static bool IsOurOpacityStep(byte alpha) => Array.IndexOf(OurOpacitySteps, alpha) >= 0;

    /// <summary>
    /// 一条"已恢复"的记录（窗口句柄、恢复前是多少、恢复到了多少、进程名、标题）。
    ///
    /// <c>To</c> 是后加的：本程序有**两遍**恢复 —— <see cref="RestoreAllOpacity"/> 里那趟
    /// 认四档 alpha 的 EnumWindows（一律 255），和拖动半透明按盘上账本还原的那遍
    /// （原本就半透明的窗口要还回它自己那一档，可能是 140）。共用一个记录类型时
    /// 只写"From"会让报告里出现"140 → 255"这种假话，所以恢复后的真实值也带上。
    /// 老那趟的输出文字一个字节都没变（215 → 255 还是 215 → 255）。
    /// </summary>
    public readonly record struct OpacityRestore(IntPtr Hwnd, byte From, byte To, string Proc, string Title);

    /// <summary>
    /// 把所有"被本程序压暗过的"窗口恢复成 100% 不透明，并把 WS_EX_LAYERED 摘掉。
    ///
    /// 为什么需要它：`winTransparent` 作用的是**当时的前台窗口**（`Target =&gt; Foreground`），
    /// 用户误触发之后既不知道该去哪个窗口把档位按回来，窗口一关连进程内的
    /// <see cref="OpacityOf"/> 都跟着丢了。这里反过来从窗口自身的分层属性判定，
    /// 不依赖任何进程内缓存 —— 重启过、窗口换过、档位正在第二档，都能救回来。
    ///
    /// 判据只有一条：alpha 命中 <see cref="OurOpacitySteps"/>。看到 layered 就动是绝对不行的。
    /// </summary>
    public static List<OpacityRestore> RestoreAllOpacity()
    {
        var done = new List<OpacityRestore>();
        try
        {
            /* ---- 第一遍：按「拖动半透明」的盘上账本还原（AltSnap 的 MoveTrans）----
             *
             * 必须先于下面那趟 EnumWindows。原因很硬：EnumWindows 的判据是
             * IsOurOpacityStep(alpha)，只认 215/175/135/90 四档；而拖动半透明的 alpha
             * 是 1..254 任意值（MoveTrans），**永远不会命中那四档**。
             * 没有这一遍，v1.9.27 那种「窗口永久半透明」会原样复现，
             * 而且更难查 —— 用户根本没按过 winTransparent，怎么也想不通是谁改的。
             *
             * MoveTrans 绝对不能加进 OurOpacitySteps：那会让下面那趟也去动这些窗口，
             * 两遍互相打。账本（drag-opacity.ledger）是这件事的唯一权威，
             * 里面有原始 alpha 和写入时的 pid（防 HWND 被别的进程复用）。
             *
             * 一旦第一遍把 alpha 改回原值，第二遍看到的就是「不是我们那四档」，自然跳过。 */
            done.AddRange(InputPlus.Modules.HoldDrag.DragOpacityLedger.RestoreAll());

            /* 参数名不能写 `_`：EnumWindows 的 lambda 第二个参数就叫 `_`（nint），
             * `out _` 会被绑到那个变量上，编译期报"无法从 out nint 转换"。 */
            EnumWindows((hwnd, param) =>
            {
                try
                {
                    if ((GetWindowLong(hwnd, GWL_EXSTYLE) & WS_EX_LAYERED) == 0) return true;
                    if (!GetLayeredWindowAttributes(hwnd, out uint colorKey, out byte alpha, out uint flags))
                        return true;
                    _ = colorKey;
                    if ((flags & 0x2 /*LWA_ALPHA*/) == 0) return true;
                    if (!IsOurOpacityStep(alpha)) return true;

                    /* 顺序：先把 alpha 拉回 255，再摘 layered。
                     * 反过来的话，`SetLayeredWindowAttributes` 作用在一个已经不带
                     * WS_EX_LAYERED 的窗口上会直接失败，留下的窗口虽然不透明，
                     * 但重绘路径和"从没被改过"的窗口不一样（远程桌面 / 录屏会变慢）。 */
                    SetLayeredWindowAttributes(hwnd, 0, 255, 0x2 /*LWA_ALPHA*/);
                    int ex = GetWindowLong(hwnd, GWL_EXSTYLE);
                    SetWindowLong(hwnd, GWL_EXSTYLE, ex & ~WS_EX_LAYERED);
                    OpacityOf.Remove(hwnd);

                    var title = new StringBuilder(512);
                    GetWindowText(hwnd, title, title.Capacity);
                    done.Add(new OpacityRestore(hwnd, alpha, 255,
                        ForegroundWatcher.ProcessNameOf(hwnd), title.ToString()));
                }
                catch { /* 单个窗口失败不能中断整轮：剩下的还得救 */ }
                return true;
            }, IntPtr.Zero);
        }
        catch (Exception ex)
        {
            CoreLog.Warn("恢复窗口透明度失败：" + ex.Message);
        }
        return done;
    }

    /// <summary>
    /// 清理已关闭窗口的透明度记录。
    /// 窗口句柄会被系统复用，字典如果只增不减，长期运行会一直涨；
    /// 这里把已经不存在的句柄清掉，同时也避免复用句柄带来的档位错乱。
    /// </summary>
    private static void PruneOpacityCache()
    {
        if (OpacityOf.Count < 32) return;
        foreach (var h in OpacityOf.Keys.Where(k => !IsWindow(k)).ToList())
            OpacityOf.Remove(h);
    }

    private static readonly Dictionary<IntPtr, byte> OpacityOf = new();

    public static RECT GetRect(IntPtr hwnd)
    {
        GetWindowRect(hwnd, out var r);
        return r;
    }

    public static RECT WorkArea(IntPtr hwnd)
    {
        var mon = MonitorFromWindow(hwnd == IntPtr.Zero ? Foreground : hwnd, MONITOR_DEFAULTTONEAREST);
        var mi = new MONITORINFO { cbSize = Marshal.SizeOf<MONITORINFO>() };
        if (GetMonitorInfo(mon, ref mi)) return mi.rcWork;
        return new RECT { Left = 0, Top = 0, Right = GetSystemMetrics(0), Bottom = GetSystemMetrics(1) };
    }

    /// <summary>把窗口贴到屏幕的指定位置（对齐 Win11 的贴边行为）。</summary>
    public static void Snap(IntPtr hwnd, SnapSide side)
    {
        if (hwnd == IntPtr.Zero) return;
        if (IsIconic(hwnd)) ShowWindowAsync(hwnd, SW_RESTORE);
        var wa = WorkArea(hwnd);
        int w = wa.Width, h = wa.Height;
        int halfW = w / 2, halfH = h / 2;
        (int x, int y, int cx, int cy) = side switch
        {
            SnapSide.Left => (wa.Left, wa.Top, halfW, h),
            SnapSide.Right => (wa.Left + halfW, wa.Top, w - halfW, h),
            SnapSide.Top => (wa.Left, wa.Top, w, halfH),
            SnapSide.Bottom => (wa.Left, wa.Top + halfH, w, h - halfH),
            SnapSide.TopLeft => (wa.Left, wa.Top, halfW, halfH),
            SnapSide.TopRight => (wa.Left + halfW, wa.Top, w - halfW, halfH),
            SnapSide.BottomLeft => (wa.Left, wa.Top + halfH, halfW, h - halfH),
            SnapSide.BottomRight => (wa.Left + halfW, wa.Top + halfH, w - halfW, h - halfH),
            SnapSide.Center => (wa.Left + (w - Math.Min(w, 1200)) / 2, wa.Top + (h - Math.Min(h, 820)) / 2, Math.Min(w, 1200), Math.Min(h, 820)),
            _ => (wa.Left, wa.Top, w, h),
        };
        if (IsZoomed(hwnd)) ShowWindowAsync(hwnd, SW_RESTORE);
        SetWindowPos(hwnd, IntPtr.Zero, x, y, cx, cy, SWP_NOZORDER | SWP_NOACTIVATE);
    }

    /// <summary>把窗口居中（保持原大小）。</summary>
    public static void Center(IntPtr hwnd)
    {
        if (hwnd == IntPtr.Zero) return;
        var wa = WorkArea(hwnd);
        var r = GetRect(hwnd);
        int cx = Math.Min(r.Width, wa.Width), cy = Math.Min(r.Height, wa.Height);
        int x = wa.Left + (wa.Width - cx) / 2;
        int y = wa.Top + (wa.Height - cy) / 2;
        if (IsZoomed(hwnd)) ShowWindowAsync(hwnd, SW_RESTORE);
        SetWindowPos(hwnd, IntPtr.Zero, x, y, cx, cy, SWP_NOZORDER | SWP_NOACTIVATE);
    }

    /// <summary>激活屏幕某个方向的下一个窗口（Caps+LAlt+F/S/D/E 那种）。</summary>
    public static bool ActivateDirectional(string dir)
    {
        var fg = ForegroundInfo();
        if (fg == null) return false;
        var fgRect = GetRect(fg.Handle);
        int fgCx = (fgRect.Left + fgRect.Right) / 2;
        int fgCy = (fgRect.Top + fgRect.Bottom) / 2;
        var candidates = new List<(WindowInfo W, double Score)>();
        foreach (var w in ZOrderWindows())
        {
            if (w.Handle == fg.Handle) continue;
            var r = GetRect(w.Handle);
            int cx = (r.Left + r.Right) / 2, cy = (r.Top + r.Bottom) / 2;
            int dx = cx - fgCx, dy = cy - fgCy;
            bool match = dir switch
            {
                "l" => dx < 0 && Math.Abs(dx) > Math.Abs(dy) * 0.6,
                "r" => dx > 0 && Math.Abs(dx) > Math.Abs(dy) * 0.6,
                "u" => dy < 0 && Math.Abs(dy) > Math.Abs(dx) * 0.6,
                "d" => dy > 0 && Math.Abs(dy) > Math.Abs(dx) * 0.6,
                _ => true,
            };
            if (!match) continue;
            double dist = Math.Sqrt((double)dx * dx + (double)dy * dy);
            candidates.Add((w, dist));
        }
        if (candidates.Count == 0) return false;
        var target = candidates.OrderBy(c => c.Score).First().W;
        return Activate(target.Handle);
    }

    /// <summary>在当前窗口的同一程序窗口之间循环切换。</summary>
    public static bool CycleSameApp(bool backward)
    {
        var fg = ForegroundInfo();
        if (fg == null) return false;
        var same = ZOrderWindows()
            .Where(w => string.Equals(w.ExeName, fg.ExeName, StringComparison.OrdinalIgnoreCase))
            .ToList();
        if (same.Count <= 1) return false;
        int idx = same.FindIndex(w => w.Handle == fg.Handle);
        if (idx < 0) idx = 0;
        int next = backward ? (idx - 1 + same.Count) % same.Count : (idx + 1) % same.Count;
        return Activate(same[next].Handle);
    }

    // ================= 打开文件夹并把窗口带到前台 =================

    /// <summary>资源管理器主窗口的类名。</summary>
    private const string ExplorerWindowClass = "CabinetWClass";

    /// <summary>AllowSetForegroundWindow 的 "any process" 特殊值。</summary>
    private const uint ASFW_ANY = 0xFFFFFFFF;

    /// <summary>
    /// 在资源管理器里打开文件夹，并保证**它出现在最前面**。
    ///
    /// 为什么需要专门做这件事：
    ///   按下直达链接的键时，前台是别的程序；我们用 ShellExecute 拉起 explorer 后，
    ///   Windows 的前台锁定（ForegroundLockTimeout）会把新窗口压在任务栏闪烁 ——
    ///   用户看到的就是"文件夹在后台打开了"，还得自己去点任务栏。
    ///
    /// 做法分两步：
    ///   1. 启动前 <c>AllowSetForegroundWindow(ASFW_ANY)</c>，
    ///      把"可以抢前台"的许可交给接下来启动的进程（这一步最有效，
    ///      很多情况下 explorer 自己就正确置前了）；
    ///   2. 启动后异步等窗口出现，再用 <see cref="ForceForeground"/> 兜底
    ///      （它会挂前台线程输入队列，必要时临时解除前台锁定）。
    ///
    /// 异步的原因：explorer 冷启动可能要几百毫秒，**不能**在动作队列线程上等 ——
    /// 那会把后面的按键动作全堵住（按住连发时体感就是"卡住"）。
    /// </summary>
    public static void OpenFolderInForeground(string path)
    {
        // 记下"打开之前"已有哪些资源管理器窗口，用来识别新出现的那个
        var before = SnapshotExplorerWindows();

        AllowSetForegroundWindow(ASFW_ANY);
        // 统一入口：目录本身不带工作目录（见 ExternalLaunch 里的"反面清单"）
        Process.Start(ExternalLaunch.ForTarget(path));

        string leaf = LeafNameOf(path);
        Task.Run(() => WaitAndActivateFolder(before, leaf));
    }

    // ================= 打开文件所在位置（v1.5.1） =================

    /// <summary>「打开文件所在位置」干了什么 —— 调用方据此决定提示哪一句。</summary>
    /// <param name="Launched">至少一条通道成功把请求交给 shell 了。</param>
    /// <param name="Reachable">目标位置可访问（false 时后面几个字段都没意义）。</param>
    /// <param name="WentUp">原文件已经不在了，打开的是上溯出来的上级目录。</param>
    /// <param name="Folder">实际打开的目录。</param>
    /// <param name="Channel">走通的那条通道名（日志与排查用）。</param>
    /// <param name="Why">失败原因。</param>
    public readonly record struct RevealOutcome(
        bool Launched, bool Reachable, bool WentUp, string Folder, string Channel, string Why);

    /// <summary>
    /// 在资源管理器里定位一个文件（或只打开它的父目录），并把它带到最前面。
    ///
    /// 与 <see cref="OpenFolderInForeground"/> 的分工：那个是"打开一个文件夹"，
    /// 这个是"打开这个文件所在的位置，并（默认）选中它"。两者共用同一套
    /// <c>AllowSetForegroundWindow</c> + <see cref="WaitAndActivateFolder"/>，
    /// 不另起一套启动逻辑。
    ///
    /// **绝不**把文件路径交给 <c>Process.Start(路径)</c> / ShellExecute：
    /// 那会**执行**这个文件（双击效果），而不是打开文件夹。
    /// 提权之后这条禁令更重 —— 那等于"用管理员身份打开这个文档"。
    ///
    /// 通道顺序按身份走（见 <see cref="RevealStrategy"/>）：未提权先 in-proc 选中，
    /// 提权先借 shell 之手（medium IL），逐条失败才退到下一条。
    ///
    /// 这个方法是**同步**的（in-proc 那条最多等 3 秒），调用方负责放到后台线程，
    /// 并在 5 秒没返回时给"网络位置无响应"的提示。
    /// </summary>
    /// <summary>
    /// 「打开位置」的单飞闸。
    ///
    /// 为什么必须有：这条路径里有一步是**不可取消**的 shell COM 调用
    /// （`SHOpenFolderAndSelectItems` / `SHParseDisplayName`）。调用方 3 秒后会放弃，
    /// 但那条 STA 线程还卡在 shell 里出不来 —— 每点一次就多一条。连点几次之后
    /// 系统里攒着一堆阻塞在 COM 里的线程，资源被吃掉，表现就是"鼠标点不动、
    /// 过很久才缓过来"（2026-11-30 现场：附加菜单「打开文件位置」连点）。
    /// 这里只放行一次，后来的直接返回提示，不再往 shell 里塞新请求。
    ///
    /// ★ v1.7.40：闸门改成**带过期的租约**。老实现是一个 <c>int</c>，
    /// 只有 <c>finally</c> 能清 —— 而这条链里偏偏有"永远不返回"的 shell 调用。
    /// 一旦撞上，这个标记就永远是 1：之后每次点「打开文件位置」都只得到
    /// "上一次还没结束"，功能**整个会话**都不再工作（用户说的"根本不生效"）。
    /// 租约到期（默认 20 秒）自动放行，最坏情况是"这次又卡住一次"，不会砖化会话。
    /// </summary>
    private static long _revealLeaseUntilTicks;

    /// <summary>租约时长：超过它还没回来，就允许下一次尝试（不再无限期挡住）。</summary>
    private const int RevealLeaseMs = 20_000;

    public static RevealOutcome RevealInForeground(string path, bool openFolderOnly)
    {
        long now = Environment.TickCount64;
        long until = Interlocked.Read(ref _revealLeaseUntilTicks);
        if (until != 0 && now < until)
            return new RevealOutcome(false, false, true, "", "", "上一次「打开位置」还没结束");

        /* 0 = 没有租约。<c>TickCount64</c> 是可回绕的毫秒数，0 恰好只在启动那一拍出现，
         * 这里用"到期时间 + 1"当占位，躲开那个边界。 */
        Interlocked.Exchange(ref _revealLeaseUntilTicks, now + RevealLeaseMs + 1);
        try { return RevealInForegroundCore(path, openFolderOnly); }
        finally { Interlocked.Exchange(ref _revealLeaseUntilTicks, 0); }
    }

    private static RevealOutcome RevealInForegroundCore(string path, bool openFolderOnly)
    {
        RevealTarget target;
        try
        {
            /* ★ 路径探测加**硬超时**。
             *
             * `RevealPath.Plan` 里是一串同步的 File.Exists / Directory.Exists /
             * GetFileAttributes —— 在本地盘上是微秒级，但目标落在**网络位置 / 掉线的
             * 映射盘 / 睡眠中的移动硬盘**时，每一个调用都可能卡住十几秒（SMB 超时）。
             *
             * 2026-11-30 现场：附加菜单点「打开文件位置」之后整整 11 秒没有任何日志，
             * 紧接着就是「键盘钩子已经 10 秒没收到任何按键」—— 低级钩子回调一旦被
             * 拖过系统阈值（默认 300ms）就会被静默摘掉，用户看到的是"鼠标左右键失灵"。
             * 调用方当时把整段放进了 Task.Run，但 Task.Run 只保证"不占 UI 线程"，
             * 挡不住这种同步 IO 把一条线程连同钩子状态一起拖死。
             *
             * 1.5 秒足够覆盖任何健康的本地路径；超时就直接判"不可达"，
             * 绝不为了打开一个文件夹把输入系统搭进去。 */
            var plan = Task.Run(() => RevealPath.Plan(path, openFolderOnly));
            if (!plan.Wait(1500))
                return new RevealOutcome(false, false, true, "", "", "解析路径超时（网络位置或睡眠中的磁盘？）");
            target = plan.Result;
        }
        catch (Exception ex)
        {
            CoreLog.Swallow(ex, "打开位置：解析路径");
            return new RevealOutcome(false, false, false, "", "", ex.Message);
        }

        if (!target.Reachable)
            return new RevealOutcome(false, false, true, "", "", "文件与它的上级目录都不可达");

        var before = SnapshotExplorerWindows();
        string argumentLine = RevealPath.ExplorerArguments(target);
        string inProcPath = target.Select ? target.Path : target.Folder;

        AllowSetForegroundWindow(ASFW_ANY);

        bool elevated = InputPlus.Core.App.ElevationState.Elevated;
        string lastWhy = "";
        foreach (RevealChannel channel in RevealStrategy.Plan(elevated))
        {
            /* 「只开目录」**不能**走 in-proc 选中 —— v1.7.10 修的现场：
             *
             * SHOpenFolderAndSelectItems 的语义是"在**父目录**里把这个项选中"。
             * 给它一个**目录**的 pidl（"只开目录"模式、以及"打开程序所在文件夹"那条退路
             * 都是这种情况），它就会打开**上一级**并把目录选中：
             * 实测 D:\software\Kelivo → 资源管理器开的是 D:\software。
             * 用户点"打开 exe 所在文件夹"，看到的是爷爷目录，当然说逻辑有问题。
             *
             * 目录这条路交给下面两条：explorer.exe "<目录>" 打的就是目录本身
             * （且提权时仍走"借 shell 之手"，不继承令牌）。规则本身在
             * <see cref="RevealStrategy.ShouldTry"/> 里，自检能直接断言。 */
            if (!RevealStrategy.ShouldTry(channel, target.Select))
            {
                lastWhy = "只开目录：跳过 in-proc 选中（那个 API 会打开上级）";
                continue;
            }

            bool ok;
            switch (channel)
            {
                case RevealChannel.InProcSelect:
                    ok = TryInProcReveal(inProcPath, out string whyInProc);
                    if (!ok) lastWhy = "in-proc 选中失败：" + whyInProc;
                    break;

                case RevealChannel.ShellLaunch:
                    ok = InputPlus.Core.App.HookHostLauncher.TryStartMediumRaw("explorer.exe", argumentLine, out string whyShell);
                    if (!ok) lastWhy = "借 shell 之手失败：" + whyShell;
                    break;

                default:
                    ok = TryStartExplorerDirect(argumentLine, out string whyDirect);
                    if (!ok) lastWhy = "直接启动 explorer 失败：" + whyDirect;
                    break;
            }

            if (!ok) continue;

            /* ★ v1.7.58：**"调用返回成功"不等于"窗口真的开了"**。
             *
             * 现场：提权时走 `Shell.Application` / 中继，`TryStartMediumRaw` 只要把命令
             * 写进管道就返回 true；中继那头没执行、或者 explorer 在提权上下文里被系统
             * 直接丢掉，都表现为"结果=OK，但一个窗口都没有"。
             * 这里等 1.2 秒看有没有**新的**资源管理器窗口；没有就判这条通道失败，
             * 继续下一条（下一条是直接起 explorer —— 提权下窗口会带高完整性，但至少看得见）。 */
            string expectLeaf = RevealPath.LeafOf(target.Select ? target.Path : target.Folder);
            bool appeared = WaitForNewExplorerWindow(before, expectLeaf, 1200);
            if (!appeared)
            {
                lastWhy = "通道返回成功，但 1.2 秒内没有出现新的资源管理器窗口";
                CoreLog.Warn($"[打开位置] {RevealStrategy.Name(channel)} 返回成功但没窗口，换下一条");
                continue;
            }

            /* 置前这件事不再做轮询（v1.7.57 删掉了，它就是冻结源）；窗口开出来就够了。 */
            CoreLog.Info("[打开位置] 已发出：" + argumentLine);

            CoreLog.Info($"[打开位置] 通道 {RevealStrategy.Name(channel)}（提权={(elevated ? "是" : "否")}）" +
                         $"目录={target.Folder} 选中={(target.Select ? target.Path : "否")}" +
                         (target.WentUp ? "（文件已不在，已上溯）" : ""));
            return new RevealOutcome(true, true, target.WentUp, target.Folder, RevealStrategy.Name(channel), "");
        }

        CoreLog.Warn($"[打开位置] 三条通道全部失败：{lastWhy}");
        return new RevealOutcome(false, true, target.WentUp, target.Folder, "", lastWhy);
    }

    /// <summary>当前有几扇资源管理器窗口（不抛异常）。</summary>
    internal static int ExplorerWindowCount()
    {
        try { return SnapshotExplorerWindows().Count; }
        catch { return 0; }
    }

    /// <summary>等窗口数超过 <paramref name="baseline"/>（最多 <paramref name="timeoutMs"/> 毫秒）。</summary>
    internal static bool WaitExplorerWindowCountAbove(int baseline, int timeoutMs)
    {
        long until = Environment.TickCount64 + Math.Max(0, timeoutMs);
        while (true)
        {
            if (ExplorerWindowCount() > baseline) return true;
            if (Environment.TickCount64 >= until) return false;
            try { System.Threading.Thread.Sleep(60); } catch { return false; }
        }
    }

    /// <summary>等一个新出现的资源管理器窗口（最多 <paramref name="timeoutMs"/> 毫秒）。</summary>
    private static bool WaitForNewExplorerWindow(HashSet<IntPtr> before, string leaf, int timeoutMs)
    {
        long until = Environment.TickCount64 + Math.Max(0, timeoutMs);
        while (true)
        {
            try
            {
                foreach (IntPtr h in SnapshotExplorerWindows())
                    if (!before.Contains(h)) return true;
            }
            catch { }

            if (Environment.TickCount64 >= until) return false;
            try { System.Threading.Thread.Sleep(60); } catch { return false; }
        }
    }

    /// <summary>
    /// in-proc 调 <c>SHOpenFolderAndSelectItems</c>：复用已打开的同名文件夹窗口 + 自带选中。
    ///
    /// 为什么要一条**专用 STA 线程**：这个 API 走 shell 的 COM 对象，调用线程必须是 STA；
    /// 而调用我们的线程通常是线程池线程（MTA）。在线程池线程上
    /// <c>CoInitializeEx(APARTMENTTHREADED)</c> 一旦撞上"已经初始化成 MTA"就再也改不回来
    /// （RPC_E_CHANGED_MODE），而且那是共享线程，改它的 apartment 属于污染全局状态。
    /// 自己起一条线程、调完就退，最干净。3 秒还不返回就判失败，交给下一条通道。
    /// </summary>
    private static bool TryInProcReveal(string path, out string why)
    {
        why = "";
        if (string.IsNullOrWhiteSpace(path)) { why = "路径为空"; return false; }

        int hr = -1;
        string detail = "";
        var thread = new Thread(() =>
        {
            int init = CoInitializeEx(IntPtr.Zero, COINIT_APARTMENTTHREADED);
            bool owned = init >= 0;
            IntPtr pidl = IntPtr.Zero;
            try
            {
                if (init < 0 && init != unchecked((int)0x80010106)) { detail = $"CoInitializeEx 0x{init:X8}"; return; }

                hr = SHParseDisplayName(path, IntPtr.Zero, out pidl, 0, out _);
                if (hr != 0 || pidl == IntPtr.Zero) { detail = $"SHParseDisplayName 0x{hr:X8}"; hr = hr == 0 ? -1 : hr; return; }

                hr = SHOpenFolderAndSelectItems(pidl, 0, null, 0);
                if (hr != 0) detail = $"SHOpenFolderAndSelectItems 0x{hr:X8}";
            }
            catch (Exception ex) { detail = ex.Message; hr = -1; }
            finally
            {
                if (pidl != IntPtr.Zero) { try { ILFree(pidl); } catch { } }
                if (owned) { try { CoUninitialize(); } catch { } }
            }
        })
        {
            IsBackground = true,
            Name = "InputPlus-Reveal",
        };
        thread.SetApartmentState(ApartmentState.STA);

        try { thread.Start(); }
        catch (Exception ex) { why = ex.Message; return false; }

        if (!thread.Join(3000)) { why = "3 秒内没返回（shell 忙碌或网络位置无响应）"; return false; }
        if (hr != 0) { why = detail.Length > 0 ? detail : $"0x{hr:X8}"; return false; }
        return true;
    }

    /// <summary>最后一条通道：自己启动 explorer.exe。提权时会继承提升令牌（见 RevealStrategy）。</summary>
    private static bool TryStartExplorerDirect(string argumentLine, out string why)
    {
        why = "";
        if (argumentLine.Length == 0) { why = "参数为空"; return false; }
        try
        {
            Process.Start(new ProcessStartInfo("explorer.exe", argumentLine) { UseShellExecute = true });
            return true;
        }
        catch (Exception ex) { why = ex.Message; return false; }
    }

    /// <summary>文件夹名（用于在"复用已有窗口"时按标题认人）。</summary>
    internal static string LeafNameOf(string path)
    {
        try
        {
            string p = path.TrimEnd('\\', '/');
            string leaf = Path.GetFileName(p);
            // 盘符根目录（C:\）的 GetFileName 是空串，用盘符代替
            return leaf.Length > 0 ? leaf : p.TrimEnd(':');
        }
        catch { return ""; }
    }

    private static HashSet<IntPtr> SnapshotExplorerWindows()
    {
        var set = new HashSet<IntPtr>();
        EnumWindows((h, _) =>
        {
            if (IsWindowVisible(h) && ClassNameOf(h) == ExplorerWindowClass) set.Add(h);
            return true;
        }, IntPtr.Zero);
        return set;
    }

    /// <summary>
    /// 等资源管理器窗口出现并把它拉到前台；最多等 <paramref name="timeoutMs"/>。
    ///
    /// 两种情况都要覆盖：
    ///   · <b>新窗口</b>：打开前没有的 CabinetWClass 句柄出现了 → 就是它；
    ///   · <b>复用已有窗口</b>：explorer 把现成的窗口导航到新路径（不开新窗），
    ///     此时按标题里的文件夹名认人 —— 认不出就**不动**，
    ///     宁可没置前，也不要切到不相干的窗口上。
    ///
    /// ── ★ v1.7.40：这曾经是一台**抢前台的绞肉机** ──────────────────
    ///
    /// 现场（用户原话）：「点了『打开文件位置』之后，**鼠标就失灵，一段时间后才好**」。
    ///
    /// 老实现是 `while (3 秒内) { 每 70ms 试一次; 每 4 轮 ForceForeground(allowUnlockTimeout: true) }`：
    ///   · 3 秒里最多 40 多轮，每轮都 `EnumWindows` + 逐个跨进程 `GetWindowText` 再 `SetForegroundWindow`；
    ///   · 每第 4 轮还会**临时把全局的「前台锁定超时」改成 0**，然后广播
    ///     `WM_SETTINGCHANGE` 给桌面上每一个窗口（`ForceForegroundUnlocking`）；
    ///   · 于是这几秒里桌面一直在被改名/被广播/被换前台 —— 用户这时候点任何东西，
    ///     焦点都在动，点击落到刚被换走/换来的窗口上，看起来就是**鼠标死了**。
    ///
    /// 现在：**只试 3 次**，间隔递增（120 / 240 / 480ms，总共不到 1 秒），
    /// 一次都不碰全局设置；而且**用户手正按着鼠标键时干脆不抢** ——
    /// 他要的是点东西，不是让我们的资源管理器窗口蹦到前面来。
    /// 置前失败只记一行日志：Explorer 自己起来已经把结果给用户了。
    /// </summary>
    private static void WaitAndActivateFolder(HashSet<IntPtr> before, string leaf, int timeoutMs = 3000)
    {
        int[] delays = { 120, 240, 480 };
        int tries = 0;
        bool warnedNewWindow = false;
        long deadline = Environment.TickCount64 + timeoutMs;

        foreach (int delay in delays)
        {
            if (Environment.TickCount64 >= deadline) break;
            Thread.Sleep(delay);

            /* 用户正在点东西（任意鼠标键按着）：这一拍**绝不**换前台。
             * 换前台会把他的点击从"他要点的那个窗口"上挪走 —— 手感上就是鼠标失灵。 */
            if (IsAnyMouseButtonDown()) return;

            tries++;

            foreach (var h in SnapshotExplorerWindows())
            {
                if (before.Contains(h)) continue;
                if (SetForegroundSimple(h))      // v1.7.54：只调一次，绝不 AttachThreadInput
                {
                    CoreLog.Info($"[打开文件夹] 新窗口已置前（0x{h.ToInt64():X}，第 {tries} 次尝试）");
                    return;
                }
                if (!warnedNewWindow)
                {
                    warnedNewWindow = true;
                    CoreLog.Info($"[打开文件夹] 新窗口已出现，正在尝试置前（0x{h.ToInt64():X}）");
                }
            }

            if (leaf.Length > 0)
            {
                foreach (var w in EnumerateTopLevel())
                {
                    if (!string.Equals(w.ClassName, ExplorerWindowClass, StringComparison.OrdinalIgnoreCase))
                        continue;
                    if (!w.Title.Contains(leaf, StringComparison.OrdinalIgnoreCase)) continue;
                    if (SetForegroundSimple(w.Handle))
                    {
                        CoreLog.Info($"[打开文件夹] 复用窗口已置前：{w.Title}（第 {tries} 次尝试）");
                        return;
                    }
                }
            }
        }

        var titles = EnumerateTopLevel()
            .Where(w => string.Equals(w.ClassName, ExplorerWindowClass, StringComparison.OrdinalIgnoreCase))
            .Select(w => w.Title)
            .ToList();

        CoreLog.Warn($"[打开文件夹] 没能置前（试了 {tries} 次；" +
                     $"现有资源管理器窗口：{(titles.Count == 0 ? "无" : string.Join(" | ", titles))}）");
    }

    /// <summary>
    /// 任意鼠标键此刻是不是按着（左/右/中）。
    ///
    /// 用在"抢前台"这种会动焦点地方：用户手按着键的时候换前台，
    /// 他这一下点击就落到别的窗口上了。
    /// </summary>
    private static bool IsAnyMouseButtonDown()
    {
        static bool Down(int vk)
            => (InputPlus.Core.Interop.NativeMethods.GetAsyncKeyState(vk) & 0x8000) != 0;
        try { return Down(0x01) || Down(0x02) || Down(0x04); } catch { return false; }
    }

    // ================= 打开网址 / 文件，并把目标窗口带到前台 =================

    /// <summary>
    /// 打开的东西属于哪一类 —— 决定用什么办法认出"该置前哪个窗口"。
    /// </summary>
    public enum ShellTargetKind
    {
        /// <summary>网址：目标程序大概率是默认浏览器。</summary>
        Url,
        /// <summary>文件：目标程序由文件关联决定（Word / 播放器 / …）。</summary>
        File,
    }

    /// <summary>
    /// 用 shell 打开网址或文件，并保证它出现在**最前面**。
    ///
    /// 为什么需要：按下直达链接的键时前台是别的程序，Windows 的前台锁定
    /// 会把新窗口压在任务栏闪烁 —— 用户看到的就是"浏览器/文档在后台打开了"。
    ///
    /// 三步（与 <see cref="OpenFolderInForeground"/> 同一套思路）：
    ///   1. 启动前 <c>AllowSetForegroundWindow(ASFW_ANY)</c>，
    ///      把"可以抢前台"的许可交给接下来启动的进程 ——
    ///      大多数情况下浏览器/Office 自己就会正确置前；
    ///   2. 启动后异步等**新窗口**出现（按目标 exe 认人），再
    ///      <see cref="ForceForeground"/> 兜底；
    ///   3. 浏览器把网址开成**已有窗口里的新标签**时不会出现新窗口 ——
    ///      这时退一步，把目标程序最上层的那个窗口拉到前台。
    ///
    /// 为什么要先解析"目标 exe"：只有知道该看哪个程序，才能在"新窗口"
    /// 与"复用的旧窗口"之间做判断，也不会误把别的程序的弹窗拉到前台。
    ///
    /// 异步的原因同文件夹：shell 启动 + 窗口创建要几百毫秒，
    /// 在动作队列线程上等会把后面的按键动作全堵住。
    /// </summary>
    public static void LaunchInForeground(string target, ShellTargetKind kind)
    {
        string expectedExe = kind == ShellTargetKind.Url ? DefaultBrowserExe() : AssociatedExe(target);
        string expectedName = expectedExe.Length > 0 ? Path.GetFileName(expectedExe) : "";

        var before = SnapshotAppWindows();

        AllowSetForegroundWindow(ASFW_ANY);
        /* 工作目录必须是**这个文件自己的目录**，不是我们的。
         * 以前这里光把路径交给 shell，子进程就继承了 InputPlus 的当前目录；
         * 那些"按当前目录找 config.json / 写 data"的程序于是把家安在了我们的安装目录里
         * （wb2api 事故：键启动读不到自己的配置，双击却正常，差别只在这里）。
         * 统一走 ExternalLaunch 之后，这条规则全仓库只剩一份。 */
        Process.Start(ExternalLaunch.ForTarget(target));

        if (expectedExe.Length == 0)
            CoreLog.Warn($"[打开{KindName(kind)}] 没能解析出目标程序，改用\"任何新窗口\"判断：{target}");
        else
            CoreLog.Info($"[打开{KindName(kind)}] 目标程序 {expectedName}：{target}");

        Task.Run(() => WaitAndActivateApp(before, expectedName, kind));
    }

    private static string KindName(ShellTargetKind kind)
        => kind == ShellTargetKind.Url ? "网址" : "文件";

    /// <summary>当前所有"正经的可切换窗口"的句柄（不含本程序 / 工具窗 / 桌面壳）。</summary>
    private static HashSet<IntPtr> SnapshotAppWindows()
    {
        var set = new HashSet<IntPtr>();
        foreach (var w in EnumerateTopLevel()) set.Add(w.Handle);
        return set;
    }

    /// <summary>
    /// 等目标窗口出现并置前；最多等 <paramref name="timeoutMs"/>。
    ///
    /// 新窗口优先：有的程序（浏览器新窗口、Word 新文档）会新建窗口，
    /// 有的（浏览器新标签）只是复用已有窗口 —— 两种都要覆盖。
    /// 复用窗口只在等了约 1 秒后才尝试，避免"先激活旧窗口、新窗口
    /// 稍后出现又抢一次"的闪烁。
    /// </summary>
    private static void WaitAndActivateApp(HashSet<IntPtr> before, string expectedName,
        ShellTargetKind kind, int timeoutMs = 3500)
    {
        long deadline = Environment.TickCount64 + timeoutMs;
        int tries = 0;
        bool loggedNew = false;
        string kindName = KindName(kind);

        while (Environment.TickCount64 < deadline)
        {
            tries++;
            // 临时解除前台锁定代价高（全局广播），每 4 轮才用一次
            bool hard = tries % 4 == 0;

            var windows = EnumerateTopLevel().ToList();

            /* ① 新出现的窗口。
             *
             * expectedName 为空（解析不出关联程序）时接受任何新窗口 ——
             * 否则就等于直接放弃置前。 */
            foreach (var w in windows)
            {
                if (before.Contains(w.Handle)) continue;
                if (expectedName.Length > 0 && !SameExeName(w.ExeName, expectedName)) continue;

                if (!loggedNew)
                {
                    loggedNew = true;
                    CoreLog.Info($"[打开{kindName}] 新窗口出现：{w.Display}（{w.ExeName}）");
                }
                if (SetForegroundSimple(w.Handle))
                {
                    CoreLog.Info($"[打开{kindName}] 新窗口已置前（{w.Display}，第 {tries} 次尝试）");
                    return;
                }
            }

            /* ② 复用已有窗口：浏览器把网址开成当前窗口的新标签时走这里。
             *
             * EnumerateTopLevel 按 Z 序（最上层在前）返回，取第一个匹配的即可 ——
             * 浏览器总是把新标签开在"最近活动的那个窗口"里，也就是 Z 序最前的。 */
            if (expectedName.Length > 0 && tries >= 8)
            {
                foreach (var w in windows)
                {
                    if (!SameExeName(w.ExeName, expectedName)) continue;
                    if (SetForegroundSimple(w.Handle))
                    {
                        CoreLog.Info($"[打开{kindName}] 复用窗口已置前：{w.Display}（第 {tries} 次尝试）");
                        return;
                    }
                    break;   // 只看最上层的那个，别把后台窗口挨个翻上来
                }
            }

            Thread.Sleep(110);
        }

        CoreLog.Warn($"[打开{kindName}] 没能置前（{timeoutMs}ms 内试了 {tries} 次，目标程序 " +
                     $"{(expectedName.Length == 0 ? "(未知)" : expectedName)}）");
    }

    /// <summary>
    /// 校验并规范化 <c>AssocQueryString</c> 的返回值。
    ///
    /// 它偶尔会返回**命令模板**而不是程序路径（最典型的是 .exe / .lnk 的 "%1"，
    /// 或者 `"C:\Program Files\…\app.exe" "%1"` 这种带引号还带参数的写法）。
    /// 拿这种字符串去做"窗口属于哪个程序"的匹配永远不成立，
    /// 结果就是白等 3.5 秒、什么也不激活。所以这里只接受"看起来是 exe 路径"的结果。
    /// </summary>
    internal static string NormalizeAssocExe(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return "";
        string s = raw.Trim();

        // 带引号：只取引号里的那一段
        if (s.StartsWith('"'))
        {
            int end = s.IndexOf('"', 1);
            if (end <= 1) return "";
            s = s[1..end].Trim();
        }
        else
        {
            // 不带引号但后面跟了参数：以 .exe 为界截断
            int exe = s.IndexOf(".exe", StringComparison.OrdinalIgnoreCase);
            if (exe > 0 && exe + 4 < s.Length) s = s[..(exe + 4)].Trim();
        }

        if (!s.EndsWith(".exe", StringComparison.OrdinalIgnoreCase)) return "";
        return s;
    }

    /// <summary>两个 exe 文件名是否指同一个程序（忽略路径与大小写）。</summary>
    internal static bool SameExeName(string a, string b)
        => a.Length > 0 && b.Length > 0
           && string.Equals(Path.GetFileName(a), Path.GetFileName(b), StringComparison.OrdinalIgnoreCase);

    /// <summary>默认浏览器的可执行文件路径；解析不出来返回空串。</summary>
    internal static string DefaultBrowserExe()
    {
        try
        {
            foreach (string scheme in new[] { "https", "http" })
            {
                using var choice = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(
                    $@"Software\Microsoft\Windows\Shell\Associations\UrlAssociations\{scheme}\UserChoice");
                if (choice?.GetValue("ProgId") is not string progId || progId.Length == 0) continue;

                using var cmdKey = Microsoft.Win32.Registry.ClassesRoot
                    .OpenSubKey(progId + @"\shell\open\command");
                if (cmdKey?.GetValue(null) is not string command) continue;

                string exe = ParseExeFromShellCommand(command);
                if (exe.Length > 0) return exe;
            }
        }
        catch (Exception e)
        {
            CoreLog.Warn("读取默认浏览器失败：" + e.Message);
        }
        return "";
    }

    /// <summary>
    /// 从 shell 的 open 命令里取出 exe 路径。
    ///
    /// 三种真实写法都要认：
    ///   "C:\Program Files\…\chrome.exe" -- "%1"     ← 带引号（最常见）
    ///   C:\Program Files\…\browser.exe %1           ← 不带引号但路径有空格
    ///   %ProgramFiles%\…\msedge.exe --single-argument %1
    ///
    /// 不带引号时不能按空格切（路径本身可能有空格），以 <c>.exe</c> 为界更稳。
    /// 抽成纯函数是为了让自检直接断言，不必去读这台机器的注册表。
    /// </summary>
    internal static string ParseExeFromShellCommand(string? command)
    {
        if (string.IsNullOrWhiteSpace(command)) return "";
        string s = Environment.ExpandEnvironmentVariables(command.Trim());

        if (s.StartsWith('"'))
        {
            int end = s.IndexOf('"', 1);
            return end > 1 ? s[1..end].Trim() : "";
        }

        int exe = s.IndexOf(".exe", StringComparison.OrdinalIgnoreCase);
        if (exe <= 0) return "";
        return s[..(exe + 4)].Trim();
    }

    /// <summary>
    /// 文件关联的程序路径（双击这个文件时系统会用谁打开）。
    ///
    /// 用 <c>AssocQueryString(ASSOCSTR_EXECUTABLE)</c> 而不是自己翻注册表：
    /// UserChoice、AppX、Compatibility Assistant 的映射都由它统一处理。
    /// 优先按扩展名查（.docx），查不到再按整条路径查（有些程序按文件注册）。
    /// </summary>
    internal static string AssociatedExe(string path)
    {
        /* 直接打开的就是一个 .exe（"直达文件"里绑程序可执行文件很常见）：
         * 关联查询对 .exe 返回的是 `"%1"` 这种**命令模板**，不是程序路径。
         * 拿去当"要等的窗口属于哪个程序"永远匹配不上 —— 实测日志里就是
         * `目标程序 %1` → 轮询 3.5 秒、29 次全落空 → "没能置前"。
         * 这种情况根本不用查：要等的程序就是它自己。 */
        if (Path.GetExtension(path).Equals(".exe", StringComparison.OrdinalIgnoreCase))
            return path;

        foreach (string assoc in new[] { Path.GetExtension(path), path })
        {
            if (string.IsNullOrWhiteSpace(assoc)) continue;
            try
            {
                // S_OK 才算拿到结果；S_FALSE 表示缓冲区不够，len 会被写成所需长度，放大重试一次。
                uint len = 1024;
                var sb = new StringBuilder((int)len);
                uint hr = AssocQueryString(0 /*ASSOCF_NONE*/, ASSOCSTR_EXECUTABLE, assoc, null, sb, ref len);
                if (hr == 1 /*S_FALSE*/ && len > sb.Capacity)
                {
                    sb = new StringBuilder((int)len);
                    hr = AssocQueryString(0 /*ASSOCF_NONE*/, ASSOCSTR_EXECUTABLE, assoc, null, sb, ref len);
                }

                if (hr == 0)
                {
                    string exe = NormalizeAssocExe(Environment.ExpandEnvironmentVariables(sb.ToString()));
                    if (exe.Length > 0) return exe;
                }
            }
            catch (Exception e)
            {
                CoreLog.Warn($"查询文件关联失败（{assoc}）：" + e.Message);
            }
        }
        return "";
    }

    private const uint ASSOCSTR_EXECUTABLE = 2;

    // 必须显式点名 AssocQueryStringW：Shlwapi 里没有无后缀的 AssocQueryString，
    // 之前写了 ExactSpelling = true 就按裸名去导出表找，运行时直接 "Unable to find an entry point"。
}
