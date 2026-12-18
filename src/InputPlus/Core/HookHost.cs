using InputPlus.Core.Security;
using System;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.IO.Pipes;
using System.Text;
using System.Threading;
using InputPlus.Core.Input;
using InputPlus.Core.Settings;
using InputPlus.Core.Windows;

namespace InputPlus.Core;

/// <summary>
/// 钩子宿主进程（<c>--hookhost &lt;管道名&gt;</c>）。
///
/// 为什么要独立进程：
///   实测同一台机器上，**最小进程**里的低级键盘钩子 6/6 正常、跑几十秒也不掉；
///   而完整程序（带云同步、自动备份、界面渲染）里，钩子会**间歇性收不到任何按键**，
///   句柄还在、线程还活着、状态全正常。
///   根因是低级钩子是**托管回调**：进程里任何一次 GC 停顿（启动期同步/渲染最容易触发）
///   都会让回调线程停住，超过系统限制（默认 300ms）后 Windows 直接摘钩并丢弃输入。
///   这个进程什么都不做，只装钩子，就不会被别的功能拖累。
///
/// 分工：
///   · 这里负责：装钩子、跑 <see cref="HotkeyEngine"/>（决定吞不吞键）、把动作名通过管道发出去；
///   · 主程序负责：执行动作（打开 Qbar、调音量……）、界面、同步、备份。
///
/// 管道协议（每行一条，UTF-8）：
///   <c>ACT\t动作名\t参数</c> —— 请主程序执行一个动作
///   <c>READY</c>              —— 宿主已装好钩子、开始工作
///   <c>BYE</c>                —— 宿主即将退出
/// 主程序 → 宿主：<c>RELOAD</c> 让宿主重新读配置；
///   <c>SNIPSCOPE 1/0</c> 让宿主的引擎**让开/收回**片段展开（Qbar 就地替换，
///   见 <see cref="SnippetScope"/> 的「跨进程」一节）。
/// </summary>
internal static class HookHost
{
    /// <summary>片段闸门的跨进程命令前缀（主程序 → 宿主）。</summary>
    internal const string ScopeCommandPrefix = "SNIPSCOPE";

    /// <summary>闸门"没人认领"的宽限：前台连续这么久不属于本程序，才判它是漏还的。</summary>
    /// <remarks>
    /// 3 秒是刻意放宽的：<c>SNIPSCOPE 1</c> 走管道要多走几十毫秒，而 Qbar 的
    /// 前台切换通知同一时刻才发出来 —— 太紧会在"面板刚弹出"那一瞬误判，
    /// 于是宿主抢在 Qbar 前面展开一次。宁可晚 3 秒兜底，也不要抢跑。
    /// </remarks>
    internal const int OrphanScopeGraceMs = 3000;

    /// <summary>解析 <c>SNIPSCOPE 1/0</c>（纯函数，自检钉住）。true = 弹出层接管。</summary>
    internal static bool ParseScopeCommand(string line)
        => line != null && line.Trim().EndsWith("1", StringComparison.Ordinal);

    /// <summary>
    /// 落实一条闸门命令：进/出闸门 + 收干净现场（纯函数式，自检直接调）。
    ///
    /// <paramref name="engine"/> 可空：中继模式/还没建引擎时只动闸门那一位。
    /// </summary>
    internal static void ApplySnippetScope(bool taken, HotkeyEngine? engine)
    {
        if (!taken) { SnippetScope.Exit(); return; }
        SnippetScope.Enter();
        engine?.YieldSnippetToPopup();
    }

    /// <summary>
    /// 「闸门是漏还的」判据（纯函数，自检钉住）。
    ///
    /// 管道是**状态传递**，不是心跳：<c>SNIPSCOPE 0</c> 一旦丢了，宿主就会永远
    /// 让开片段 —— 用户看到的是"关掉 Qbar 之后哪儿都不展开别名"，而且只能重启。
    /// 兜底判据不能再依赖管道，得依赖一个**与管道无关的事实**：
    /// Qbar 只在它是前台窗口时才算数，所以闸门开着、前台却早就不是本程序，
    /// 那条闸门一定是没人认领的。
    /// </summary>
    /// <param name="missSinceMs">"开始不属于本程序"的时刻；0 = 还没开始算。</param>
    internal static bool OrphanScopeExpired(bool scopeHeld, bool foregroundIsOwn,
                                           long missSinceMs, long nowMs, int graceMs)
        => scopeHeld && !foregroundIsOwn && missSinceMs != 0 && nowMs - missSinceMs >= graceMs;

    /// <summary>跨进程"可观察状态"命令前缀（主程序 → 宿主）。</summary>
    internal const string StateCommandPrefix = "STATE";

    /// <summary>
    /// 宿主侧五项状态的一次快照（<c>STATE a b c d e</c>，每个是 0/1）。
    ///
    /// 为什么要它：CAPTURE/ENABLED/SUSPEND/SWALLOW/SNIPSCOPE 以前都是**一次性命令**，
    /// 管道断一次（宿主重启、写入被拒）就永久失联 —— 用户看到的是"关掉面板后哪儿都不展开"
    /// 或者"托盘暂停之后宿主照样吞键"。状态走"最新值槽 + 重连/周期补发"，
    /// 以可观察事实为准，而不是赌某一条命令一定送到。
    /// </summary>
    internal readonly record struct HostStateSnapshot(
        bool Capture, bool Enabled, bool Suspended, bool Swallow, bool Scope);

    /// <summary>把快照序列化成线格式（纯函数，自检钉住往返无损）。</summary>
    internal static string ToHostStateWire(HostStateSnapshot s)
        => string.Format(CultureInfo.InvariantCulture,
            "{0} {1} {2} {3} {4} {5}", StateCommandPrefix,
            s.Capture ? 1 : 0, s.Enabled ? 1 : 0, s.Suspended ? 1 : 0,
            s.Swallow ? 1 : 0, s.Scope ? 1 : 0);

    /// <summary>
    /// 解析 <c>STATE a b c d e</c>（纯函数，自检钉住）。格式不对一律返回 null —— 
    /// 老宿主不认识这一行会忽略，新宿主收到坏行也不能把状态改成半个。
    /// </summary>
    internal static HostStateSnapshot? ParseHostState(string? line)
    {
        if (string.IsNullOrWhiteSpace(line)) return null;
        string[] parts = line.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length != 6) return null;
        if (!string.Equals(parts[0], StateCommandPrefix, StringComparison.Ordinal)) return null;

        bool[] bits = new bool[5];
        for (int i = 0; i < bits.Length; i++)
        {
            if (parts[i + 1].Length != 1) return null;
            char c = parts[i + 1][0];
            if (c != '0' && c != '1') return null;
            bits[i] = c == '1';
        }
        return new HostStateSnapshot(bits[0], bits[1], bits[2], bits[3], bits[4]);
    }

    /// <summary>
    /// 幂等落实一份状态快照：<paramref name="engine"/> 可空（中继/没引擎时只动闸门那一位）。
    ///
    /// 五项都是"赋值"不是"翻转"，连发两次与发一次等价 —— 这是"重连补发不怕重复"的前提。
    /// Swallow 的语义与 <c>SWALLOW</c> 命令的 on 一致：true = 钩子还能吞键。
    /// </summary>
    internal static void ApplyHostState(HostStateSnapshot s, HotkeyEngine? engine)
    {
        if (engine != null)
        {
            engine.CaptureMode = s.Capture;
            engine.Enabled = s.Enabled;
            engine.Suspended = s.Suspended;
            engine.SwallowUnavailable = !s.Swallow;
        }
        // 闸门是深度计数（Enter 可嵌套）：已接管时不再 Enter，保证"连发两次"真正幂等。
        if (s.Scope)
        {
            if (!SnippetScope.ExpandedByPopup) ApplySnippetScope(true, engine);
        }
        else
        {
            ApplySnippetScope(false, engine);
        }
    }

    /// <param name="relayOnly">
    /// 中继模式：不装钩子，只执行主程序发来的 <c>INJECT</c> 命令（见
    /// <see cref="App.InjectionBridge"/>）。主程序是管理员时用它 —— 钩子留在
    /// 提升的主进程里（只有它看得见提升窗口的输入），注入交给普通权限的宿主。
    /// </param>
    public static int Run(string pipeName, int parentPid = 0, bool relayOnly = false)
    {
        var log = new StringBuilder();
        void Trace(string s) { log.AppendLine($"{DateTime.Now:HH:mm:ss.fff} {s}"); }

        NamedPipeClientStream? pipe = null;
        StreamWriter? writer = null;

        try
        {
            // 1) 连上主程序的管道（主程序可能刚起，最多等 5 秒）
            pipe = new NamedPipeClientStream(".", pipeName, PipeDirection.Out);
            pipe.Connect(5000);
            writer = new StreamWriter(pipe, new UTF8Encoding(false)) { AutoFlush = true };
            Trace("管道已连接");
        }
        catch (Exception ex)
        {
            // 连不上就不干活：主程序会退回"自己装钩子"
            Trace("连接主程序失败：" + ex.Message);
            TryWriteReport(log);
            return 2;
        }

        var settings = SettingsStore.Load();
        var queue = new ActionQueue("HookHost.Actions");
        HotkeyEngine? engine = null;

        /* 管道写入不仅来自 writerThread，READY/HOOKFAIL/BYE 也在主线程写。
         * StreamWriter 不是线程安全的，所有写入统一过这把锁，避免启动握手被拼坏。 */
        object writeGate = new();
        void SendLine(string line)
        {
            lock (writeGate)
            {
                try { writer?.WriteLine(line); } catch { }
            }
        }

        /* ---- 管道写入：绝不阻塞钩子回调 ----
         *
         * ⚠ 这是"Tab 一直往后跳、层卡住不回"的真正根因（用户日志里
         * "键盘钩子漏掉了 132 个物理按键……正在重装" 就是它）：
         *
         * 以前每次按键都在**低层钩子回调里**直接 WriteLine。命名管道缓冲区
         * 满了（主程序在忙：渲染页面、同步、GC……）时这次写会阻塞，
         * 钩子回调一旦超过系统的 LowLevelHooksTimeout(~300ms)，
         * Windows 就会**静默把钩子摘掉**且不通知我们：
         *   · 之后所有按键都不再被吞 —— 按住 Tab 就是系统自己连发 Tab（焦点一直跳）；
         *   · up 事件也收不到 —— 引擎以为触发键还按着，层就"卡住"了。
         *
         * 现在改成：回调里只把消息塞进队列（O(1)，永不阻塞），
         * 由单独线程慢慢写；队列满时**只丢显示用的 KEY/TRIG**，动作不丢。
         */
        /* 显示消息（KEY/TRIG/LAYER）走有界队列，满了就丢 —— 少几条流水无所谓；
         * 动作消息（ACT）必须**一条都不丢**：那是用户按下的热键，丢了就是"按了没反应"。
         *
         * 早先两者共用一个 512 的有界队列，注释写着"动作不丢"，代码却在
         * TryAdd 失败后直接 return（droppableWhenFull=false 时），
         * 主程序一卡顿（渲染页面/同步/GC）队列满，热键就被静默吞掉。 */
        var outQueue = new System.Collections.Concurrent.BlockingCollection<string>(
            new System.Collections.Concurrent.ConcurrentQueue<string>(), 512);

        var actQueue = new System.Collections.Concurrent.BlockingCollection<string>(
            new System.Collections.Concurrent.ConcurrentQueue<string>());

        void Enqueue(string line, bool droppableWhenFull)
        {
            if (droppableWhenFull)
            {
                /* 队列满一般是因为主程序卡住了。显示消息不排队、不等待，直接丢。 */
                outQueue.TryAdd(line);
                return;
            }

            /* 动作消息：无界队列，绝不丢。 */
            actQueue.Add(line);
        }

        void Forward(string action, string arg)
        {
            /* 参数里可能有换行/制表符（typeText 支持多行模板）。协议按行传输，
             * 直接拼接会把参数截断；统一 Base64 后主进程再解码。 */
            string payload = Convert.ToBase64String(Encoding.UTF8.GetBytes(arg ?? ""));
            Enqueue($"ACT\t{action}\t{payload}", droppableWhenFull: false);
        }

        var writerThread = new Thread(() =>
        {
            try
            {
                while (true)
                {
                    /* 动作优先：先把 ACT 全部发出去，再发显示消息。
                     * 两者都空时阻塞 50ms，避免忙等。 */
                    if (actQueue.TryTake(out string? act))
                    {
                        SendLine(act);
                        continue;
                    }

                    if (outQueue.TryTake(out string? shown, 50))
                    {
                        SendLine(shown);
                    }
                }
            }
            catch { }
        })
        { IsBackground = true, Name = "HookHost.Writer" };
        writerThread.Start();

        engine = new HotkeyEngine(queue, () => settings, (action, arg) => { Forward(action, arg); return true; });

        /* 钩子在宿主里，但“按应用启用的层”和“只在某程序展开的片段”仍需要
         * 当前前台进程。主进程的 ForegroundWatcher 管不到宿主引擎，
         * 这里单独听一份；只取进程名，符合隐私约定。 */
        using var foreground = new ForegroundWatcher();
        void ApplyForeground(string process)
        {
            engine!.ForegroundProcess = process;
            engine.AppLayerId = AppLayerRules.Match(settings.Global.AppLayers, process);
        }
        foreground.Changed += ApplyForeground;
        if (foreground.Start()) ApplyForeground(foreground.Current);

        /* 诊断：`--trace` 只设了主进程的开关，而钩子在宿主里 ——
         * 不把开关传过来，用户开 --trace 也看不到任何"钩子收到"的日志。
         * 主程序通过环境变量传（子进程天然继承）。 */
        if (Environment.GetEnvironmentVariable("CLP_TRACE") == "1")
        {
            engine.EnableKeyTrace();
            CoreLog.Info("钩子宿主：已开启按键追踪（CLP_TRACE=1）");
        }

        /* 把按键 / 触发键状态回传给主程序：「测试」页靠它显示实时流水与当前层。
         * 这里只做显示，吞键决策全在宿主这边。 */
        engine.KeySeen += (vk, down, _)
            => Enqueue($"KEY\t{vk}\t{(down ? 1 : 0)}", droppableWhenFull: true);

        engine.TriggerHeldChanged += held
            => Enqueue($"TRIG\t{(held ? 1 : 0)}\t{engine.ActiveLayer}\t{engine.ActiveTriggerKey ?? ""}",
                       droppableWhenFull: true);

        /* 控制通道（主程序 → 宿主）：CAPTURE 1/0 —— 录键期间宿主必须停止吞键，
         * 否则用户想录 Caps/Tab 这类触发键会永远录不到。
         *
         * ★ 2026-12-11：这条线程**以前只 new 出来、从来没 Start**。
         * 于是整条控制通道在钩子模式下是死的，而且死得毫无痕迹（不报错、不写日志）：
         *   · `CAPTURE 1` 到不了 ⇒ 录键期间宿主继续吞键，用户录不到 Caps/Tab；
         *   · `ENABLED 0`（托盘暂停）到不了 ⇒ 暂停之后宿主照样吞键、照样触发；
         *   · `SUSPEND`、`SWALLOW` 同理；
         *   · `REHOOK` 到不了 ⇒ 日志里写着"让宿主重装钩子"，宿主什么都没做，
         *     用户那边一直是漏键，最后只能靠"杀掉宿主、本进程接管"那条兜底。
         * 现场证据：主程序侧 `[DBG闸门] 请求 taken=True delegated=True` 之后，
         * 管子这一头连"已连上"都没有 —— 客户端根本没人在 Connect。 */
        var ctlThread = new Thread(() =>
        {
            while (true)
            {
                try
                {
                    using var cmd = new NamedPipeClientStream(".", pipeName + "-cmd", PipeDirection.In);
                    cmd.Connect(2000);
                    using var reader2 = new StreamReader(cmd, Encoding.UTF8);
                    string? cmdLine;
                    while ((cmdLine = reader2.ReadLine()) != null)
                    {
                        /* 中继模式只认 INJECT。
                         *
                         * 钩子不在这个进程里（它在提升的主进程那边，只有那个钩子
                         * 看得见提升窗口的输入），这里只负责把主程序算好的按键交给
                         * SendInput。CAPTURE / ENABLED / SUSPEND 的对象是本地 engine，
                         * 而 REHOOK 会真的去 SetWindowsHookEx —— 一旦装上，同一个按键
                         * 就会被两个钩子各处理一次（重复触发、双击）。直接忽略。 */
                        if (relayOnly
                            && !cmdLine.StartsWith(App.InjectionBridge.Prefix, StringComparison.Ordinal))
                        {
                            Trace("中继模式：忽略控制命令 " + cmdLine);
                            continue;
                        }

                        if (cmdLine.StartsWith("CAPTURE", StringComparison.Ordinal))
                        {
                            engine!.CaptureMode = cmdLine.EndsWith("1", StringComparison.Ordinal);
                        }
                        else if (cmdLine.StartsWith("SWALLOW", StringComparison.Ordinal))
                        {
                            /* 主程序判定"钩子已经吞不住键"：宿主立刻停止演层，
                             * 按键全部原样放行，并把残留的触发键会话清掉。
                             * 这样用户的键盘至少是正常的（Tab 就是 Tab）。 */
                            bool on = cmdLine.Trim().EndsWith("1", StringComparison.Ordinal);
                            engine!.SwallowUnavailable = !on;
                            if (!on) engine.ResetForRecovery("主程序判定钩子失效");
                            CoreLog.Info($"钩子宿主：吞键{(on ? "恢复" : "暂停")}（SWALLOW {(on ? 1 : 0)}）");
                        }
                        else if (cmdLine.StartsWith("REHOOK", StringComparison.Ordinal))
                        {
                            /* 主程序发现"物理按键漏了"时让宿主重装。
                             * 以前主程序自己 RestartHook() —— 可钩子根本不在它那儿，
                             * 于是日志里一直重装、用户那边一直没恢复。 */
                            try { engine!.RestartHook(); } catch { }
                            CoreLog.Info("钩子宿主：收到 REHOOK，已重装键盘钩子");
                        }
                        else if (cmdLine.StartsWith("ENABLED", StringComparison.Ordinal))
                        {
                            bool on = cmdLine.Trim().EndsWith("1", StringComparison.Ordinal);
                            engine!.Enabled = on;
                            CoreLog.Info($"钩子宿主：引擎{(on ? "启用" : "暂停")}（ENABLED {(on ? 1 : 0)}）");
                        }
                        else if (cmdLine.StartsWith("SUSPEND", StringComparison.Ordinal))
                        {
                            bool on = cmdLine.Trim().EndsWith("1", StringComparison.Ordinal);
                            engine!.Suspended = on;
                            CoreLog.Info($"钩子宿主：引擎{(on ? "挂起（录制中）" : "恢复")}（SUSPEND {(on ? 1 : 0)}）");
                        }
                        else if (cmdLine.StartsWith(StateCommandPrefix + " ", StringComparison.Ordinal))
                        {
                            /* 五项状态一起落：这是"可观察事实为准"的补发通道。
                             * 老宿主没有 STATE 分支会自然忽略（协议兼容），
                             * 每次都是幂等赋值，重连补发/3s 周期补发都不会产生副作用。 */
                            var snapshot = ParseHostState(cmdLine);
                            if (snapshot.HasValue)
                            {
                                ApplyHostState(snapshot.Value, engine);
                                CoreLog.Info($"钩子宿主：应用状态快照 "
                                    + $"CAPTURE={(snapshot.Value.Capture ? 1 : 0)} "
                                    + $"ENABLED={(snapshot.Value.Enabled ? 1 : 0)} "
                                    + $"SUSPEND={(snapshot.Value.Suspended ? 1 : 0)} "
                                    + $"SWALLOW={(snapshot.Value.Swallow ? 1 : 0)} "
                                    + $"SCOPE={(snapshot.Value.Scope ? 1 : 0)}");
                            }
                            else Trace("忽略格式不对的 STATE 行：" + cmdLine);
                        }
                        else if (cmdLine.StartsWith(ScopeCommandPrefix, StringComparison.Ordinal))
                        {
                            /* ★ 2026-12-11：片段闸门的**跨进程**那一半。
                             *
                             * 钩子在这个进程里时，「Qbar 就地展开、引擎让开」这句话
                             * 只有这里能让它成真：<see cref="SnippetScope"/> 是进程内静态量，
                             * 主进程那份 Qbar 的 Enter 宿主看不见。
                             *
                             * 不让开的后果不是"少展开一次"，是**两条路同时展开**：
                             * 宿主按物理键回删 5 个字符 + 注入正文，Qbar 同时也在做就地替换，
                             * 用户看到正文被贴两遍（`SANDBOX-OKSANDBOX-OK`），而 Qbar 那侧的
                             * 命中日志全程是"否"—— 因为文本已经被宿主换掉了。
                             *
                             * 注意必须连 <see cref="HotkeyEngine.YieldSnippetToPopup"/> 一起做：
                             * 光设闸门只挡"之后"的按键，挡不住**已经预装进原生吞键表**的那颗空格
                             * （`SetSwallowExtraVk` 是写进 iphook 的表里的），
                             * 那颗空格会被原生层吃掉、连 TextBox 都收不到。 */
                            bool taken = ParseScopeCommand(cmdLine);
                            ApplySnippetScope(taken, engine);
                            CoreLog.Info($"钩子宿主：片段展开{(taken ? "交给弹出层（本进程让开）" : "收回本进程")}"
                                          + $"（{ScopeCommandPrefix} {(taken ? 1 : 0)}）");
                        }
                        else if (cmdLine.StartsWith(App.InjectionBridge.Prefix, StringComparison.Ordinal))
                        {
                            /* 主程序是管理员：它算出来的按键由我们代发。
                             * 我们和被测程序同样在 medium IL，UIPI 不会拦。 */
                            int applied = App.InjectionBridge.ApplyFromWire(cmdLine);
                            if (applied == 0)
                                CoreLog.Warn("钩子宿主：INJECT 命令没有可执行的输入（格式无法识别）");
                        }
                    }
                }
                catch { Thread.Sleep(500); }
            }
        }) { IsBackground = true, Name = "HookHost.Ctl" };
        ctlThread.Start();

        /* 配置改动靠**文件修改时间**发现：主程序每次保存都会重写 settings.json，
         * 这里每秒看一眼有没有变，变了就重读。比再开一条控制管道简单也更稳。 */
        DateTime settingsStamp = SafeStamp();
        long lastReloadLog = 0;
        int lastLayer = -1;

        /// 闸门"前台已不是本程序"的起始时刻（0 = 还没开始算），见 <see cref="OrphanScopeExpired"/>。
        long orphanScopeSince = 0;

        /* ⚠ 重读要节流。
         *
         * 主程序保存设置是 400ms 防抖 —— 用户在参数框里打字时，就是每 400ms
         * 重写一次 settings.json。而 SettingsStore.Load() 是**完整**的解密 +
         * JSON 反序列化 + Normalize + 内置引擎迁移，全量跑一遍要几十毫秒。
         * 以前这里是"一有变化就重读"，等于打字期间宿主每秒跑两三次全量加载，
         * 白烧 CPU 和磁盘读，还会和主进程抢 IO。
         *
         * 700ms 只会让"改了设置立刻生效"晚一点点（用户感知不到），
         * 但把连续保存合并成一次重读。 */
        long lastReloadAt = Environment.TickCount64;
        const int ReloadMinIntervalMs = 700;

        Timer? holdTimer = null;

        if (relayOnly)
        {
            /* 中继模式：钩子**不在这里**（它在提升的主进程里，只有那个钩子
             * 看得见提升窗口的输入），本进程只负责把主程序发来的注入事件
             * 交给 SendInput —— 我们跑在普通权限，所以这些键对浏览器、
             * 编辑器之类的普通程序完全合法。
             *
             * 握手先说清自己的身份：HELLO <是否提升> <pid>。主程序据此判断
             * 中继是否真的落在了 medium IL，以及要不要把 Kill 的目标接上。 */
            SendLine($"HELLO	{(ElevationHelper.IsElevated ? 1 : 0)}	{Environment.ProcessId}");
            SendLine("READY");
            Trace("中继模式：不装钩子，等待主程序的 INJECT 命令");
            CoreLog.Info($"钩子宿主：中继模式已就绪（PID={Environment.ProcessId}，"
                         + $"{(ElevationHelper.IsElevated ? "提升" : "普通权限")}）");
        }
        else
        {
            engine.Start();

            /* 宿主没有 WPF 消息循环，引擎里的 DispatcherTimer 不会跑 ——
             * 必须自己驱动长按判定，否则「按住触发键不放」永远进不了层。 */
            holdTimer = new Timer(_ =>
            {
                try { engine.TickHold(); } catch { }
            }, null, 20, 20);

            /* 只有钩子真的装上才发 READY。早先把 READY 固定发在主程序会据此
             * 认定宿主已接管，HOOKFAIL 随后到达也来不及回退，热键会整体静默失效。 */
            if (!engine.IsHookAlive)
            {
                SendLine("HOOKFAIL");
                Trace("钩子未生效，已通知主程序并退出");
                CoreLog.Warn("钩子宿主：SetWindowsHookEx 失败，主程序将改用自身钩子");
                engine.Dispose();
                queue.Dispose();
                TryWriteReport(log);
                return 3;
            }

            SendLine("READY");
            Trace("引擎已启动，钩子正常");
        }

        // 2) 主循环：配置文件变了就重读
        while (true)
        {
            Thread.Sleep(100);

            var stamp = SafeStamp();
            /* 中继模式既不装钩子也不吞键，配置对它没有意义 —— 每 700ms 跑一次
             * 完整解密+反序列化纯属白烧 IO，直接跳过。 */
            if (!relayOnly && stamp != settingsStamp && stamp != default
                && Environment.TickCount64 - lastReloadAt >= ReloadMinIntervalMs)
            {
                settingsStamp = stamp;
                lastReloadAt = Environment.TickCount64;
                try
                {
                    settings = SettingsStore.Load();
                    ApplyForeground(foreground.Current);

                    /* ★ 2026-12-03（v2）：配置换了就必须撤掉"预装吞空格"。
                     * 触发词表可能整条被删掉/改掉，而那张原生吞键表里还留着
                     * "吞 VK_SPACE"—— 下一颗空格会被吞掉、而新的配置根本不知道怎么处理它。
                     * 引擎里还有一层对象比对兜底，但那是"下一次按键才生效"，这里立刻生效。 */
                    engine.NotifySettingsReloaded();

                    Trace("已重读配置");
                    if (Environment.TickCount64 - lastReloadLog > 5000)
                    {
                        lastReloadLog = Environment.TickCount64;
                        CoreLog.Info("钩子宿主：已重读配置（设置文件有更新）");
                    }
                }
                catch { /* 配置读不了就继续用旧的 */ }
            }

            // 层变化：每秒比对一次，变了就回传（界面靠它显示"当前层"）
            /* 中继模式必须跳过：它没有钩子，engine.ActiveLayer 恒为 0，
             * 回传一条 LAYER 0 会被主程序当成"当前层=0"，把用户刚切的层顶掉。 */
            if (!relayOnly)
            {
                int layerNow = engine.ActiveLayer;
                if (layerNow != lastLayer)
                {
                    lastLayer = layerNow;
                    Enqueue($"LAYER\t{layerNow}", droppableWhenFull: true);
                }
            }

            /* ★ 闸门漏还的兜底（2026-12-11，与 SNIPSCOPE 命令配套）。
             *
             * 正常情况下 Qbar 收起会发 SNIPSCOPE 0。但这条命令是**状态**而不是心跳：
             * 管道一时断了、面板被异常路径拆掉、主进程的发布点漏掉一处 ——
             * 都会让宿主永远认为"弹出层还在展开"，于是**任何程序里都不再展开别名**，
             * 而且用户没有任何办法自救（只能重启）。
             *
             * 兜底判据刻意不依赖管道，只看一个与它无关的事实：
             * Qbar 只有在它是前台窗口时才有意义。所以闸门开着、前台却连续
             * 3 秒不是本程序 —— 这条闸门一定是没人认领的，收回即可。
             * 收回是幂等的（SnippetScope.Reset 无条件清零）。 */
            if (!relayOnly && SnippetScope.ExpandedByPopup)
            {
                bool own = HotkeyEngine.IsOwnProcess(foreground.Current);
                if (own) orphanScopeSince = 0;
                else if (orphanScopeSince == 0) orphanScopeSince = Environment.TickCount64;
                else if (OrphanScopeExpired(true, own, orphanScopeSince,
                                            Environment.TickCount64, OrphanScopeGraceMs))
                {
                    orphanScopeSince = 0;
                    ApplySnippetScope(taken: false, engine);
                    CoreLog.Warn("钩子宿主：片段闸门无人认领（前台已不是本程序且超时），已自动收回");
                }
            }

            /* 主程序没了就自尽，避免留孤儿进程占着钩子。
             *
             * 不能只看 pipe.IsConnected —— NamedPipeClientStream 的这个属性
             * 在对方被杀掉之后仍会返回 true（实测），于是宿主会一直活着、
             * 和下一次启动的主程序抢同一个键盘钩子。改成直接看父进程是否还在。 */
            if (parentPid > 0)
            {
                try
                {
                    if (Process.GetProcessById(parentPid).HasExited) break;
                }
                catch { break; }        // 进程不存在 = 已退出
            }
        }

        SendLine("BYE");
        try { holdTimer?.Dispose(); } catch { }
        engine.Dispose();
        queue.Dispose();
        TryWriteReport(log);
        return 0;
    }

    /// <summary>设置文件的最后修改时间（读不到就返回 default）。</summary>
    private static DateTime SafeStamp()
    {
        try
        {
            string path = AppPaths.SettingsFile;
            return File.Exists(path) ? File.GetLastWriteTimeUtc(path) : default;
        }
        catch { return default; }
    }

    /// <summary>把宿主的运行情况写一份到 logs\hookhost.log，便于事后排查。</summary>
    private static void TryWriteReport(StringBuilder log)
    {
        try
        {
            string path = Path.Combine(AppPaths.DataDir, "logs", "hookhost.log");
            string? dir = Path.GetDirectoryName(path);
            if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
            SecureFile.AppendLine(path, log.ToString());
        }
        catch { }
    }
}
