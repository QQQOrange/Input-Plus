using System.Runtime.InteropServices;
using InputPlus.Core.Interop;

namespace InputPlus.Core.App;

/// <summary>
/// 注入（替用户按键 / 移动鼠标）走哪条路。
///
/// 为什么需要这个选择：低级键盘/鼠标钩子与 UIPI 的方向性完全相反 ——
///   * **钩子**看得到"同级或更低完整性"进程的输入：提升进程装的钩子能看到
///     普通程序（浏览器、explorer）的按键，普通进程的钩子看不到提升程序窗口的输入；
///   * **SendInput** 被 UIPI 拦的是"低 → 高"：普通进程往提升窗口送键会被拒
///     （ERROR_ACCESS_DENIED = 5），提升进程往普通窗口送键是允许的。
///
/// 钩子放在提升的**主进程**（只有它看得见提升窗口的输入），注入也从主进程
/// 直接 SendInput —— 高 → 低本来就允许，不必再借一个"通常同样提升的"中继宿主。
/// <see cref="InjectionRoute.HookHost"/> 只保留给历史/诊断路径（可回退），
/// 实际走哪条以 <see cref="ResolveRoute"/> 的判据为准。
/// </summary>
internal enum InjectionRoute
{
    /// <summary>在本进程里直接 SendInput（普通权限下的默认路径）。</summary>
    InProcess,

    /// <summary>下沉给 --hookhost 子进程（普通权限）去 SendInput。</summary>
    HookHost,
}

/// <summary>钩子由谁装（与"注入走哪条路"是两件事）。</summary>
internal enum HookOwner
{
    /// <summary>本进程装钩子（提权时的常态，也是回退态）。</summary>
    InProcess,

    /// <summary>交给 --hookhost 子进程装（仅普通权限且确实交接成功）。</summary>
    Host,
}

/// <summary>一次注入为什么注定失败。</summary>
internal enum InjectionBarrier
{
    /// <summary>没有已知障碍。</summary>
    None,

    /// <summary>目标窗口属于提升进程，而我们是普通权限 —— UIPI 必然拦掉。</summary>
    ReceiverElevated,
}

/// <summary>
/// 提权状态的**纯判定**中心。
///
/// 这里不启动任何进程、不碰界面，所以可以被自检直接驱动
/// （自检里不会真的去拉起一个提升进程 —— 那会弹 UAC，把无人值守的
/// --selftest 卡死）。真正启动进程的地方见 <see cref="HookHostLauncher"/>。
/// </summary>
internal static class ElevationState
{
    private const int TokenElevationClass = 20;   // TOKEN_INFORMATION_CLASS.TokenElevation
    private const int TokenQuery = 0x0008;        // TOKEN_QUERY
    private const int ProbeTtlMs = 250;

    private static bool? _cachedElevated;

    /// <summary>当前进程是否提升（缓存 —— 进程令牌在生命周期内不会变）。</summary>
    internal static bool Elevated => _cachedElevated ??= ElevationHelper.IsElevated;

    /// <summary>仅供自检：清掉缓存与探测缓存。</summary>
    internal static void ResetCacheForTest()
    {
        _cachedElevated = null;
        _probeHwnd = IntPtr.Zero;
        _probeAtMs = 0;
        _probeResult = false;
    }

    /// <summary>仅供自检：直接指定"当前是否提升"，不读真实令牌。</summary>
    internal static void ForceElevatedForTest(bool? elevated) => _cachedElevated = elevated;

    /// <summary>
    /// 历史路由规则（保留给回退/诊断）：提升 ⇒ HookHost，未提升 ⇒ 本进程直接发。
    /// 现网默认由 <see cref="ResolveRoute"/> 压过它 —— 宿主同级或没就绪时一律本进程发。
    /// 写成纯函数是为了能被自检钉住（见 SelfTest.Elevation）。
    /// </summary>
    internal static InjectionRoute RouteFor(bool elevated)
        => elevated ? InjectionRoute.HookHost : InjectionRoute.InProcess;

    /// <summary>当前进程的注入路由（不考虑目标窗口）。</summary>
    internal static InjectionRoute Route => RouteFor(Elevated);

    /// <summary>
    /// 钩子归谁装（纯判据，自检逐格钉住）。
    ///
    /// 提权时**永远**在本进程：只有提升的钩子看得见提升窗口的输入，
    /// 而经 ShellExecute 拉起的宿主通常仍然提升 —— 交给它没有收益，
    /// 还会让热键整体失灵（宿主并不装钩子）。
    /// 未提权时只有"宿主已 READY 且引擎真的交出去了"才算宿主持有。
    /// </summary>
    internal static HookOwner HookOwnerFor(bool elevated, bool hostReady, bool hookDelegated)
        => elevated || !hostReady || !hookDelegated ? HookOwner.InProcess : HookOwner.Host;

    /// <summary>
    /// 结合目标窗口与宿主可用性算出实际走哪条路。
    ///
    /// 三个例外必须压过 <see cref="RouteFor"/>：
    ///   1) **目标窗口是提升的**：普通权限的宿主必然被 UIPI 拦掉（低 → 高），
    ///      而提升的我们直接送是高 → 高，是允许的 —— 只能本进程发；
    ///   2) **宿主没就绪**：没处下沉，退回本进程；
    ///   3) **宿主和我们同一完整性级别**（宿主也报"提升"）：下沉既没有 UIPI 收益
    ///      （高 → 低本来就允许），又平白多一条"管道堵住就全丢"的失败路径 ——
    ///      **必须**本进程直接发。
    ///
    /// 第 3 条是 2026-11-30 的现场修出来的：管理员模式下宿主经 ShellExecute 拉起来
    /// 也是提升的，日志里那句「⚠ 宿主也是提升的」就是这种形态；而那条控制管道
    /// 一旦卡住（宿主没在收、或者连接抖动期间），下沉命令全部堆在无界队列里，
    /// <c>TryForward</c> 照样返回成功 —— 于是**手势动作、别名回删、平滑滚动全部静默失效**，
    /// 唯独绕过 <c>Send</c> 的 <see cref="Core.Input.InputSender.CopyChord"/> 还好用
    /// （现场表现：别名只粘贴、不回删触发词）。
    /// </summary>
    internal static InjectionRoute ResolveRoute(bool selfElevated, bool receiverElevated, bool hookHostLive,
                                                bool hookHostElevated = false)
    {
        if (receiverElevated) return InjectionRoute.InProcess;
        if (!hookHostLive) return InjectionRoute.InProcess;
        if (selfElevated && hookHostElevated) return InjectionRoute.InProcess;
        return RouteFor(selfElevated);
    }

    /// <summary>这次注入注定被拦吗（普通进程 → 提升窗口 = 拦）。</summary>
    internal static InjectionBarrier BarrierFor(bool selfElevated, bool receiverElevated)
        => receiverElevated && !selfElevated ? InjectionBarrier.ReceiverElevated : InjectionBarrier.None;

    internal static string RouteName(InjectionRoute route)
        => route == InjectionRoute.HookHost ? "HookHost" : "InProcess";

    internal static string BarrierText(InjectionBarrier barrier)
    {
        switch (barrier)
        {
            case InjectionBarrier.ReceiverElevated:
                return Loc.T("目标窗口以管理员身份运行，而 InputPlus 当前是普通权限：系统会拦下这次按键。"
                             + "请把目标程序改成普通权限运行，或在设置里开启「以管理员身份运行」后重启 InputPlus。");
            default:
                return "";
        }
    }

    /* ---------------- 前台窗口的完整性级别（廉价探测） ----------------
     *
     * 不用 InputSender.IsForegroundHigherIntegrity()：它发一次
     * SendMessageTimeout(80ms) 探路，放进"每次按键都要走"的注入出口会把
     * 键盘拖出可感知的延迟。这里改成"查进程令牌"，三四个系统调用、几十微秒，
     * 再按 (hwnd, 250ms) 缓存一次 —— 人手速度下等于没有开销。 */

    private static IntPtr _probeHwnd;
    private static long _probeAtMs;
    private static bool _probeResult;

    /// <summary>前台窗口是否属于提升进程（带 250ms 缓存）。</summary>
    internal static bool ForegroundIsElevated()
    {
        IntPtr hwnd;
        try { hwnd = NativeMethods.GetForegroundWindow(); }
        catch { return false; }
        if (hwnd == IntPtr.Zero) return false;

        long now = Environment.TickCount64;
        if (hwnd == _probeHwnd && now - _probeAtMs < ProbeTtlMs) return _probeResult;

        bool result = IsWindowElevated(hwnd);
        _probeHwnd = hwnd;
        _probeResult = result;
        _probeAtMs = now;
        return result;
    }

    /// <summary>
    /// 前台窗口是不是"**我们管不到**的那种程序"：提升进程，或者受保护到连令牌都读不出。
    ///
    /// 与 <see cref="IsWindowElevated"/> 的分工：那个只管注入决策，拿不到信息时按"没提升"
    /// 处理（宁可按普通注入，也不要凭空报错）；这里只管**给用户一句解释**，
    /// 所以"读不到"本身也算证据。
    ///
    /// 为什么需要这一条：微信 4.x 的主进程 <c>Weixin.exe</c> 实测就是这样 ——
    /// <c>OpenProcess(PROCESS_QUERY_LIMITED_INFORMATION)</c> 能过，
    /// <c>OpenProcessToken</c> 回**错误 5**，于是 <see cref="IsWindowElevated"/> 会说"没提升"，
    /// 而它的窗口明明在更高完整性级别上（旁证：同名的子进程反而读得到，且它们的令牌
    /// elev=1 / elevType=Full=2）。
    /// </summary>
    internal static bool ForegroundLooksUnmanageable()
    {
        IntPtr hwnd;
        try { hwnd = NativeMethods.GetForegroundWindow(); }
        catch { return false; }
        if (hwnd == IntPtr.Zero) return false;
        if (Elevated) return false;                 // 自己已经是管理员：管得到，不需要提示
        if (IsWindowElevated(hwnd)) return true;

        // 令牌读不出来（错误 5 / 进程打不开）—— 多半也是更高完整性级别。
        IntPtr process = IntPtr.Zero;
        IntPtr token = IntPtr.Zero;
        try
        {
            if (NativeMethods.GetWindowThreadProcessId(hwnd, out uint pid) == 0 || pid == 0) return false;
            process = NativeMethods.OpenProcess(NativeMethods.PROCESS_QUERY_LIMITED_INFORMATION, false, pid);
            if (process == IntPtr.Zero) return true;      // 连进程都打不开
            if (NativeMethods.OpenProcessToken(process, TokenQuery, out token) && token != IntPtr.Zero) return false;
            return true;                                  // 打不开令牌
        }
        catch { return false; }
        finally
        {
            if (token != IntPtr.Zero) { try { NativeMethods.CloseHandle(token); } catch { } }
            if (process != IntPtr.Zero) { try { NativeMethods.CloseHandle(process); } catch { } }
        }
    }

    /// <summary>某个窗口的进程是否提升。拿不到信息时按"没有提升"处理（宁可照常注入，也不要凭空报错）。</summary>
    internal static bool IsWindowElevated(IntPtr hwnd)
    {
        if (hwnd == IntPtr.Zero) return false;

        IntPtr process = IntPtr.Zero;
        IntPtr token = IntPtr.Zero;
        try
        {
            if (NativeMethods.GetWindowThreadProcessId(hwnd, out uint pid) == 0 || pid == 0) return false;

            process = NativeMethods.OpenProcess(NativeMethods.PROCESS_QUERY_LIMITED_INFORMATION, false, pid);
            if (process == IntPtr.Zero) return false;

            if (!NativeMethods.OpenProcessToken(process, TokenQuery, out token) || token == IntPtr.Zero) return false;

            if (!GetTokenInformation(token, TokenElevationClass, out uint isElevated, sizeof(uint), out _)) return false;
            return isElevated != 0;
        }
        catch
        {
            return false;
        }
        finally
        {
            if (token != IntPtr.Zero) { try { NativeMethods.CloseHandle(token); } catch { } }
            if (process != IntPtr.Zero) { try { NativeMethods.CloseHandle(process); } catch { } }
        }
    }

    [DllImport("advapi32.dll", SetLastError = true)]
    private static extern bool GetTokenInformation(IntPtr token, int infoClass, out uint buffer, int length, out int returned);
}
