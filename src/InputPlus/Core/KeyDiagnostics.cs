using InputPlus.Core.Security;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using InputPlus.Core.Input;
using static InputPlus.Core.Interop.NativeMethods;

namespace InputPlus.Core;

/// <summary>
/// 按键诊断：检查本机环境是否允许Input Plus正常工作。
///
/// 用 `InputPlus.exe --diag` 运行，会输出一份人类可读的报告，
/// 说明：钩子能否安装、前台会话状态、以及最可能的失败原因与解决办法。
/// </summary>
public static class KeyDiagnostics
{
    private const int WH_KEYBOARD_LL = 13;
    private const int WM_KEYDOWN = 0x0100;
    private const int WM_SYSKEYDOWN = 0x0104;
    private const int WM_KEYUP = 0x0101;
    private const int WM_SYSKEYUP = 0x0105;

    private delegate IntPtr HookProc(int nCode, IntPtr wParam, IntPtr lParam);

    [StructLayout(LayoutKind.Sequential)]
    private struct KBDLLHOOKSTRUCT
    {
        public uint vkCode;
        public uint scanCode;
        public uint flags;
        public uint time;
        public IntPtr dwExtraInfo;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct POINT { public int X; public int Y; }

    [StructLayout(LayoutKind.Sequential)]
    private struct MSG
    {
        public IntPtr hwnd;
        public uint message;
        public IntPtr wParam;
        public IntPtr lParam;
        public uint time;
        public POINT pt;
    }

    [DllImport("user32.dll", SetLastError = true)]
    private static extern IntPtr SetWindowsHookEx(int idHook, HookProc lpfn, IntPtr hMod, uint dwThreadId);

    [DllImport("user32.dll")]
    private static extern bool PeekMessage(out MSG msg, IntPtr hWnd, uint min, uint max, uint remove);

    private static int _observed;

    /// <summary>
    /// 只数自检键（F24）的那一份。
    ///
    /// 2026-12-01 实测报出 `自发按键收到：18 / 6 个` —— 因为 <see cref="_observed"/>
    /// 把用户手按的、别的程序注入的任何按键都算了进来。数字一超标，
    /// 就分不清是"钩子把注入事件收到好几遍"还是"这段时间刚好有人在打字"。
    /// 自动阶段的判据只能是 F24，手工阶段才数全部。
    /// </summary>
    private static int _observedSelfTest;

    /* 回调耗时统计（2026-12-01）。
     *
     * 为什么诊断器要量这个：Windows 的低级钩子回调有预算 —— 超过
     * LowLevelHooksTimeout（默认 300ms）系统就**静默把这个钩子摘掉**，
     * 句柄还非零，没有任何 API 能查出来。
     *
     * 而 .NET 的钩子回调跑在托管代码里，一次 Gen2 GC / JIT 抖动就可能吃掉几十上百毫秒。
     * 这份数据是"要不要把钩子下沉到 native（C++）"的唯一依据：
     *   · 最长回调稳定在个位数 ms → .NET 钩子完全够用，别折腾
     *   · 最长回调接近或超过 100ms → 有被摘的风险，native 钩子才值得做 */
    private static long _maxCallbackTicks;
    private static long _sumCallbackTicks;
    private static int _callbackCount;

    private static HookProc? _proc;

    private static IntPtr Probe(int nCode, IntPtr wParam, IntPtr lParam)
    {
        long t0 = Stopwatch.GetTimestamp();
        try
        {
            if (nCode >= 0)
            {
                int msg = (int)wParam;
                if (msg is WM_KEYDOWN or WM_SYSKEYDOWN or WM_KEYUP or WM_SYSKEYUP)
                {
                    _observed++;
                    var kb = Marshal.PtrToStructure<KBDLLHOOKSTRUCT>(lParam);
                    if (kb.vkCode == 0x87) _observedSelfTest++;   // F24
                }
            }
            return CallNextHookEx(IntPtr.Zero, nCode, wParam, lParam);
        }
        finally
        {
            long dt = Stopwatch.GetTimestamp() - t0;
            if (dt > Interlocked.Read(ref _maxCallbackTicks))
                Interlocked.Exchange(ref _maxCallbackTicks, dt);
            Interlocked.Add(ref _sumCallbackTicks, dt);
            Interlocked.Increment(ref _callbackCount);
        }
    }

    /// <summary>返回 0 表示环境正常，非 0 表示发现问题。</summary>
    public static int Run(int listenSeconds = 8)
    {
        /* 每次跑都从干净的统计开始（钩子回调耗时的三个计数器）。 */
        Interlocked.Exchange(ref _maxCallbackTicks, 0);
        Interlocked.Exchange(ref _sumCallbackTicks, 0);
        Interlocked.Exchange(ref _callbackCount, 0);

        var sb = new StringBuilder();
        sb.AppendLine("Input Plus 按键诊断报告");
        sb.AppendLine("======================");
        sb.AppendLine($"时间        : {DateTime.Now:yyyy-MM-dd HH:mm:ss}");
        sb.AppendLine($"管理员权限  : {(ElevationHelper.IsElevated ? "是" : "否")}");
        sb.AppendLine($"进程架构    : {RuntimeInformation.ProcessArchitecture} / " +
                      $"{(Environment.Is64BitProcess ? "64 位" : "32 位")}");
        sb.AppendLine($"系统        : {Environment.OSVersion.VersionString}");
        sb.AppendLine($"数据目录    : {AppPaths.DataDir}");
        sb.AppendLine();

        int problems = 0;

        // 1) 前台窗口与会话
        var fg = GetForegroundWindow();
        GetWindowThreadProcessId(fg, out uint fgPid);
        sb.AppendLine("【前台窗口】");
        sb.AppendLine($"  句柄      : 0x{fg.ToInt64():X}");
        sb.AppendLine($"  进程 ID   : {fgPid}");
        if (fg == IntPtr.Zero)
        {
            sb.AppendLine("  ⚠ 取不到前台窗口：可能运行在无桌面的会话中（服务/任务计划），按键无法被接收。");
            problems++;
        }
        sb.AppendLine();

        // 2) 钩子能否安装
        sb.AppendLine("【键盘钩子】");
        _proc = Probe;
        var hook = SetWindowsHookEx(WH_KEYBOARD_LL, _proc, GetModuleHandle(null), 0);
        if (hook == IntPtr.Zero)
        {
            int err = Marshal.GetLastWin32Error();
            sb.AppendLine($"  ✗ 安装失败（错误码 {err}）");
            sb.AppendLine("    常见原因：安全软件/杀毒软件拦截了全局钩子，或系统策略禁止。");
            problems++;
        }
        else
        {
            sb.AppendLine("  ✓ 安装成功");
        }
        sb.AppendLine();

        /* 3) 实测：先自己发一个无害按键（F24），确认"钩子 → 回调"这条链路通。
         *
         * 以前这里只有"请在 8 秒内随便敲几个键"。问题是：用户去倒了杯水、
         * 或者根本没看懂要按 —— 结果也是 0 个事件，报告就直接下结论
         * "全局键盘钩子收不到任何按键，请检查安全软件"。
         * 那是**冤枉**安全软件的假警报，比不给结论更糟。
         *
         * 现在分两步：
         *   ① 自测注入（F24，没有任何程序会响应它）—— 能收到就说明链路是通的；
         *   ② 自测失败才真的等用户按键 —— 这种情况多半是 SendInput 被 UIPI/安全软件
         *      挡了，人工按键仍可能正常，值得再给一次机会。 */
        if (hook != IntPtr.Zero)
        {
            sb.AppendLine("【实测】正在自动验证钩子链路…");
            WriteAndFlush(sb.ToString());
            sb = new StringBuilder();

            /* ── 这里必须分成两问，揉成一个就会误报 ──────────────────────────
             *
             * 2026-12-01 现场：这台机器的 SendInput 在内核层被丢掉（火绒的输入防护），
             * 旧版直接把结果报成"自发按键收到 0 / 6 个"，读起来像钩子废了。
             * 实际上钩子好得很 —— 同一套钩子对**手工**按键照样收得到。
             * 误报一次，用户就照着"钩子坏了"的方向去折腾，方向全错。
             *
             * 于是：
             *   第一问 = 注入到底发出去没有（TapUntagged 的返回值直接回答）
             *            · SendInput 返回 0 → 注入被挡，**钩子坏没坏不能据此下结论**
             *   第二问 = 注入进去了，钩子有没有回声（才有资格怀疑钩子）
             *
             * 用 TapUntagged 而不是 Tap：后者带 dwExtraInfo=CLP! 标记，会被本程序的钩子
             * 认成"自己发的"而放行 —— 拿它测等于自己骗自己。 */
            int before = _observed;
            int beforeSelfTest = _observedSelfTest;
            int echoBefore = InputSender.PendingEchoTotal;
            /* `--diag` 在 CliFlags.DryRunFlags 里（诊断模式一律不许真的发按键），
             * 但这一项**必须**真的注入 —— 否则测的就是"DoWork 被跳过"这件事本身。
             * 所以只在这一小段临时关掉干跑，发完立刻恢复。 */
            bool dry = InputSender.DryRun;
            int injected = 0;                 // 真正发出去的次数（每次 = 按下 + 抬起 2 个事件）
            int injectErr = 0;
            InputSender.DryRun = false;
            try
            {
                for (int i = 0; i < 3; i++)
                {
                    if (InputSender.TapUntagged(0x87 /*F24*/)) { injected++; continue; }
                    injectErr = InputSender.LastInjectError;
                    break;                    // 发不出去就别再撞同一个墙
                }
            }
            catch (Exception ex) { CoreLog.Warn("诊断：自发按键失败 " + ex.Message); }
            finally { InputSender.DryRun = dry; }
            PumpFor(800);

            int autoSeen = _observedSelfTest - beforeSelfTest;
            int expected = injected * 2;
            int echoAfter = InputSender.PendingEchoTotal;

            /* 注入通道自己的状态单独报一句 —— 它跟"钩子好不好"是两件事，
             * 但决定了改键动作 / 取词 / 宏这段时间到底能不能用。
             * 2026-12-01：旧版什么都没报，于是"启动静默期把自检注入吞了"
             * 这件事完全不可见，只能被误读成"钩子收不到"。 */
            sb.AppendLine($"  注入状态：{(InputSender.InjectionBlocked
                ? "熔断中（补发连续没回声，改键动作暂时不生效，到点会自动重试）"
                : InputSender.SendingMuted
                    ? "启动静默期（本次启动后的一小段时间内不注入）"
                    : "正常")}");

            /* 自检探针带的是 LevelSelfTest，钩子认出来直接放行、连销账都不走 ——
             * 所以账本条数不该因为跑了一轮自检而变化。变了就说明 level 语义没生效。 */
            sb.AppendLine($"  待回声账本：{echoBefore} → {echoAfter} 条" +
                          (echoAfter <= echoBefore
                              ? "（探针没有污染账本）"
                              : "  ⚠ 探针污染了账本：level 语义没生效"));

            if (injected == 0)
            {
                /* 一个都没发出去：这是注入通道的问题，跟钩子无关。 */
                sb.AppendLine($"  ⚠ SendInput 发不出去（错误码 {injectErr}）：注入通道被环境挡住了。");
                sb.AppendLine("    钩子本身怎么样，这一步**测不出来** —— 下面改用你手工按键来判。");
                sb.AppendLine("    常见原因：安全软件的输入防护、前台是管理员窗口（UIPI 拒绝）、远程桌面/虚拟机。");
            }
            else if (autoSeen == 0)
            {
                sb.AppendLine($"  自发按键收到：0 / {expected} 个（注入成功发出 {injected} 次）");
                sb.AppendLine("  ✗ 注入进去了但钩子收不到：钩子链上有人先把注入事件吃了，或者钩子已经不在链上。");
            }
            else
            {
                sb.AppendLine($"  自发按键收到：{autoSeen} / {expected} 个");
                sb.AppendLine("  ✓ 钩子链路正常（钩子装得上、注入能回声）。");
            }

            /* 注入不可用、或注入进去了却零回声 —— 两种都再用手工按键复核一次。
             * 手工按键是唯一完全不经过注入通道的判据。 */
            if (injected == 0 || autoSeen == 0)
            {
                sb.AppendLine($"  …改为等你手工按（{listenSeconds} 秒内敲几下，建议敲 CapsLock）");
                WriteAndFlush(sb.ToString());
                sb = new StringBuilder();

                int manualBefore = _observed;
                PumpFor(listenSeconds * 1000);
                int manualSeen = _observed - manualBefore;
                sb.AppendLine($"  手工按键收到：{manualSeen} 个");

                if (manualSeen == 0)
                {
                    sb.AppendLine("  ✗ 手工按键也收不到 —— 全局键盘钩子被挡住了（或这 8 秒里确实没按键）。");
                    sb.AppendLine("    请检查：");
                    sb.AppendLine("      1. 是否有安全软件（火绒、360、卡巴斯基等）拦截了键盘钩子；");
                    sb.AppendLine("      2. 是否用了“筛选键/粘滞键”等辅助功能；");
                    sb.AppendLine("      3. 是否在远程桌面/虚拟机里运行（需在物理桌面运行）；");
                    sb.AppendLine("      4. 键盘是否被其他改键软件独占（如 PowerToys Keyboard Manager、某些游戏外设驱动）。");
                    problems++;
                }
                else
                {
                    sb.AppendLine("  ✓ 手工按键能收到：钩子本身正常，只是程序化的按键注入被挡了。");
                    sb.AppendLine("    这会影响「输入一段文字 / 发送按键 / 改键动作」这类功能，但不影响你手敲组合键。");
                    /* 注入被挡**不算问题项**：钩子是好的，退出码不该跟着变非 0。
                     * 旧版在"自发 0/6"这条路上直接 problems++，脚本/自检于是把
                     * "这台机器注不进去"当成"环境坏了"，把钩子也一并冤枉进去。 */
                }
            }
            UnhookWindowsHookEx(hook);
        }

        /* 回调耗时：决定"要不要把钩子下沉到 native"的唯一依据，见字段那段注释。 */
        if (_callbackCount > 0)
        {
            double maxMs = _maxCallbackTicks * 1000.0 / Stopwatch.Frequency;
            double avgMs = _sumCallbackTicks * 1000.0 / Stopwatch.Frequency / _callbackCount;
            sb.AppendLine();
            sb.AppendLine("【钩子回调耗时】");
            sb.AppendLine($"  样本 {_callbackCount} 次，最长 {maxMs:F2} ms，平均 {avgMs:F3} ms");
            sb.AppendLine("  （Windows 低级钩子回调超过 LowLevelHooksTimeout 默认 300ms 就会被系统静默摘掉；");
            sb.AppendLine("    .NET 的钩子跑在托管代码上，GC 停顿会直接反映在这个数字里。）");
            if (maxMs >= 100)
                sb.AppendLine("  ⚠ 最长回调已经接近危险线：这台机器上值得考虑把钩子下沉到 native。");
            else if (maxMs >= 30)
                sb.AppendLine("  · 有毛刺，但离 300ms 还远，暂时不必换 native 钩子。");
            else
                sb.AppendLine("  ✓ 回调很快：.NET 钩子在这台机器上没有超时风险。");
        }

        sb.AppendLine();
        sb.AppendLine("【原生钩子 iphook.dll】");
        var (nativeOk, nativeDetail) = NativeHook.ProbeLoadable();
        sb.AppendLine($"  {(nativeOk ? "✓" : "⚠")} {nativeDetail}");
        if (nativeOk)
        {
            /* 2026-12-02：这条说明以前写着"要设 CLP_NATIVE_HOOK=1 才启用"，与代码相反 ——
             * 原生钩子早就默认开了，那个变量是用来**关掉**它的排查开关。 */
            sb.AppendLine("    常驻实例默认就用它接管键盘钩子（原生回调 0.3µs，不受 GC 停顿影响）。");
            sb.AppendLine("    排查时可设环境变量 CLP_NATIVE_HOOK=0 退回 C# 钩子（鼠标钩子同时回到");
            sb.AppendLine("    独立线程，可以用来判断某个卡顿是不是原生层带来的）。");
            sb.AppendLine("    `--hooktest` 会打印原生层的真实统计（事件/吞键/回调最长/丢弃/重装次数）。");
        }
        else
        {
            sb.AppendLine("    缺它不影响使用：会原样沿用 C# 那套钩子。");
        }

        sb.AppendLine();
        sb.AppendLine("【CapsLock 状态】");
        sb.AppendLine($"  当前是否开启: {((GetAsyncKeyState(0x14) & 1) != 0 ? "是" : "否")}");
        sb.AppendLine();
        sb.AppendLine("【结论】");
        sb.AppendLine(problems == 0
            ? "  环境正常。若组合键仍无反应，请在“设置 → 显示按键反馈”打开开关后再试："
              + "屏幕角落出现功能名就说明按键被识别了。"
            : $"  发现 {problems} 项问题，请按上面的提示处理。");

        WriteAndFlush(sb.ToString());
        return problems;
    }

    /// <summary>
    /// 泵消息若干毫秒，让低级钩子回调有机会执行。
    ///
    /// 低级键盘钩子挂在**装钩子的线程**的消息队列上：不取消息就永远收不到事件。
    /// 这也是"自动化实测"能成立的前提。
    /// </summary>
    private static void PumpFor(int milliseconds)
    {
        var end = DateTime.Now.AddMilliseconds(milliseconds);
        while (DateTime.Now < end)
        {
            if (!PeekMessage(out _, IntPtr.Zero, 0, 0, 1)) Thread.Sleep(5);
        }
    }

    private static void WriteAndFlush(string text)
    {
        try { Console.Write(text); Console.Out.Flush(); } catch { }   /* 预期内：清理动作，失败无副作用 */
        try
        {
            SecureFile.AppendBlock(Path.Combine(AppPaths.DataDir, "diagnose.log"), text);
        }
        catch { }   /* 预期内：探测/重试型，失败即视为无结果 */
    }
}
