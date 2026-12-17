using System.Windows;
using System.Windows.Threading;
using InputPlus.Core;
using InputPlus.Core.Localization;
using InputPlus.Core.Settings;
using InputPlus.Core.Update;
using InputPlus.UI;
using InputPlus.UI.Theme;

namespace InputPlus;

public partial class App : Application
{
    public static AppHost Host { get; private set; } = null!;

    /// <summary>最低支持的系统 build：Windows 10 1809（17763）。</summary>
    internal const int MinOsBuild = 17763;

    /// <summary>
    /// 系统版本够不够。不够就弹一句人话然后退出（返回 false）。
    ///
    /// 为什么不用 csproj 的 SupportedOSPlatformVersion：见 OnStartup 里的长注释 ——
    /// 那个属性会把 25.7 MB 的 WinRT 投影拖进单文件包，而本程序一个 WinRT 类型都没用。
    /// 这里也不引 <c>Loc</c>：这一步发生在设置与语言包加载之前，查表可能还没就绪。
    /// </summary>
    internal static bool EnsureSupportedOs()
    {
        try
        {
            int build = Environment.OSVersion.Version.Build;
            if (build >= MinOsBuild) return true;

            string text = "Input Plus 需要 Windows 10 版本 1809（内部版本 17763）或更高。"
                          + Environment.NewLine + Environment.NewLine
                          + "当前系统：" + Environment.OSVersion.VersionString
                          + "（内部版本 " + build + "）"
                          + Environment.NewLine + Environment.NewLine
                          + "Input Plus requires Windows 10 version 1809 (build 17763) or later."
                          + Environment.NewLine
                          + "Current: " + Environment.OSVersion.VersionString + " (build " + build + ")";
            MessageBox.Show(text, "Input Plus", MessageBoxButton.OK, MessageBoxImage.Error);
            /* Shutdown 是实例方法：这里在静态方法里，取当前 Application 实例。 */
            Current?.Shutdown(2);
            return false;
        }
        catch (Exception ex)
        {
            /* 取版本号失败不该挡住启动：真有系统级问题，后面任何一步都会更早暴露。 */
            CoreLog.Swallow(ex, "检查系统版本");
            return true;
        }
    }

    /// <summary>
    /// 系统正在关机 / 注销（<c>WM_QUERYENDSESSION</c>）。
    ///
    /// 只做"很快"的三件事，绝不跑退出同步 —— Windows 给的时间很短，
    /// 拖住了反而会被强杀（那才是真的没退出干净）。见 <see cref="OnStartup"/> 里的说明。
    /// </summary>
    private static void OnAppSessionEnding(object? sender, SessionEndingCancelEventArgs e)
    {
        try
        {
            CoreLog.Info($"[退出] 系统会话结束（{e.ReasonSessionEnding}）：落盘设置、标记正常退出");
            try { SettingsStore.FlushPending(); } catch { }
            try { Core.Health.CrashGuard.MarkCleanExit(Core.AppPaths.DataDir); } catch { }
            try { CoreLog.Flush(); } catch { }
        }
        catch { /* 关机路径上任何异常都不该冒出来 */ }
    }

    /// <summary>
    /// F01：启动时的设置解析 —— 提权判定与正式加载**共用同一份** AppSettings（原来 Load 两遍）。
    /// 异常语义与旧代码一致：Load 抛异常 → 记日志、按普通权限继续（再尝试一次正式 Load）；
    /// 提权判定抛异常 → 记日志、按普通权限继续。
    /// </summary>
    internal static (AppSettings? Settings, bool Relaunched) ResolveStartupSettings(
        Func<AppSettings> load, Func<AppSettings, bool> decideRelaunch)
    {
        AppSettings? first = null;
        try { first = load(); }
        catch (Exception ex) { CoreLog.Error("提权重启失败，将按普通权限继续", ex); }

        bool relaunched = false;
        if (first != null)
        {
            try { relaunched = decideRelaunch(first); }
            catch (Exception ex) { CoreLog.Error("提权重启失败，将按普通权限继续", ex); }
        }

        if (relaunched) return (first, true);
        /* first == null（Load 抛过异常）时在 try 外再 Load 一次 —— 与旧代码第二遍 Load 的
         * 位置/异常语义一致：再抛就让它冒出去。 */
        return (first ?? load(), false);
    }

    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);

        /* ---- 最低系统版本：Windows 10 1809（build 17763）----
         *
         * 为什么在这里检查而不是 csproj 的 `SupportedOSPlatformVersion`：那个属性要求
         * TargetPlatformVersion ≥ 它，而 TargetPlatformVersion 一旦写成 10.0.xxxx，
         * SDK 就会引用 25.7 MB 的 WinRT 托管投影（`Microsoft.Windows.SDK.NET.dll`），
         * 而本程序一个 WinRT 类型都没用 —— 包的体积会从 12.7 MiB 变成 37.7 MiB。
         * 所以约束挪到运行期：启动时说清楚"系统太旧"，而不是让用户在崩溃里猜。
         *
         * 1809 是选出来的下限：`DWMWA_USE_IMMERSIVE_DARK_MODE`（属性 20）从 1809 起才有，
         * 清单里的 PerMonitorV2 需要 1703+，而 1607/1703/1803 早已全部停止支持。 */
        if (!EnsureSupportedOs()) return;

        /* ---- 关机 / 注销 = 正常结束，不是崩溃 ----
         *
         * 现场（2026-12-08 开机日志）：每次开机都多出一对噪声 ——
         *   「上次没有正常退出（标记时间 …）」
         *   「已保存崩溃现场：crash-context-….log」
         * 而真相是上一次是**关机**走的：Windows 结束会话时不会等我们走完
         * `OnExit` 里那 8 秒的退出同步，进程被直接收掉，标记也就留在了盘上。
         * 后果不只是日志难看 —— 真出问题时要翻的那份"崩溃现场"里躺着的是关机记录，
         * 会把排查方向带偏。
         *
         * 这里只做三件很快的事（不跑同步、不动界面）：把防抖中的设置落盘、
         * 删掉崩溃标记、把日志刷出去。剩下的交给系统。
         */
        SessionEnding += OnAppSessionEnding;

        /* ---- 软件渲染逃生口 ----
         *
         * 极少数显卡驱动/远程桌面会话里，WPF 的硬件合成会让整窗只剩背景色（全黑），
         * 而同一台机器上简单的 WPF 窗口却正常。这种时候用 `--software` 启动
         * （或设环境变量 CLP_SOFTWARE_RENDER=1）强制走软件渲染，界面立刻恢复。 */
        if (Array.Exists(e.Args, a => a.Equals("--software", StringComparison.OrdinalIgnoreCase))
            || Environment.GetEnvironmentVariable("CLP_SOFTWARE_RENDER") == "1")
        {
            System.Windows.Media.RenderOptions.ProcessRenderMode =
                System.Windows.Interop.RenderMode.SoftwareOnly;
        }

        /* ---- 取词代理：一次性、普通权限 ----
         *
         * 必须在**单实例检查与提权逻辑之前**处理：
         *   · 它不该抢主实例，也不该被主实例"激活"；
         *   · 它本来就是为了"以普通权限运行"，绝不能自我提权。
         * 干完活立刻退出，不建托盘、不建窗口。 */
        string? pickPipe = Core.Text.SelectionProxy.ParseHelperArg(e.Args);
        if (pickPipe != null)
        {
            int pickCode = Core.Text.SelectionProxy.RunHelper(pickPipe);
            Environment.Exit(pickCode);
            return;
        }

        /* ---- 取词助手：常驻、提权 ----
         *
         * 这是 SelectionProxy 的镜像：本程序普通权限、前台程序是管理员时，
         * 由这个 runas 起来的助手替我们读选区（低权限读不了高权限，反过来可以）。
         * 同样必须赶在单实例检查与提权逻辑之前 —— 否则助手会被"已有实例在运行"劝退。
         * 助手常驻，直到主进程关闭管道（读到 EOF）才退出。 */
        if (Core.Text.SelectionElevated.TryRunServer(e.Args, out int highCode))
        {
            Environment.Exit(highCode);
            return;
        }

        /* 诊断：`--pick-test <结果文件>` 走一遍完整链路（拉起代理 → 收结果），
         * 用来验证"管理员模式取词"这条支路是否真的通。 */
        int pickTestIdx = Array.FindIndex(e.Args,
            a => a.Equals("--pick-test", StringComparison.OrdinalIgnoreCase));
        if (pickTestIdx >= 0)
        {
            string outFile = pickTestIdx + 1 < e.Args.Length ? e.Args[pickTestIdx + 1] : "";
            var sw = System.Diagnostics.Stopwatch.StartNew();
            string picked = Core.Text.SelectionProxy.TryGetSelectedText(2500);
            sw.Stop();
            try
            {
                if (outFile.Length > 0)
                    System.IO.File.WriteAllText(outFile,
                        $"elapsedMs={sw.ElapsedMilliseconds}\nlength={picked.Length}\ntext={picked}",
                        System.Text.Encoding.UTF8);
            }
            catch { }
            Environment.Exit(string.IsNullOrEmpty(picked) ? 2 : 0);
            return;
        }

        /* 诊断：`--selection-test <结果文件>` —— 直接在**本进程**跑一遍取词链路
         * （UIA → WM_COPY → SendInput Ctrl+C → 线程注入），和"直接搜索"按下去
         * 走的是同一个方法。用来判断"取不到选中文字"到底卡在哪一环：
         * 结果文件里会写明耗时、长度、内容。不弹窗、不打开浏览器、不进托盘。 */
        int capIdx = Array.FindIndex(e.Args,
            a => a.Equals("--selection-test", StringComparison.OrdinalIgnoreCase));
        if (capIdx >= 0)
        {
            string outFile = capIdx + 1 < e.Args.Length ? e.Args[capIdx + 1] : "";
            var capSw = System.Diagnostics.Stopwatch.StartNew();
            string captured = "";
            string capErr = "";
            try
            {
                captured = Core.Text.TextActions.GetSelectedText();
            }
            catch (Exception ex)
            {
                capErr = ex.GetType().Name + ": " + ex.Message;
            }
            capSw.Stop();
            try
            {
                if (outFile.Length > 0)
                    System.IO.File.WriteAllText(outFile,
                        $"elapsedMs={capSw.ElapsedMilliseconds}\nlength={captured.Length}\ntext={captured}\nerror={capErr}",
                        System.Text.Encoding.UTF8);
            }
            catch { }
            Environment.Exit(string.IsNullOrEmpty(captured) ? 2 : 0);
            return;
        }

        /* `--help`：打印用法后退出。
         *
         * 放在单实例与启动密码之前 —— 那两道门都可能让"看帮助"这件事被拦住
         * （主程序开着时会被单实例判掉、设了启动密码会要求先输密码）。 */
        /* ---- 换密钥的断点续做：必须在**读设置之前** ----
         *
         * `vault.json` 与 `settings.json` 是两个文件，改密码/开关加密时必然有中间态：
         * 中途断电或强杀，重启后"新密钥打不开旧密文、旧密钥已被覆盖"，配置就永久丢了。
         * 上次操作前把旧状态写进了 vault.pending.json，这里据它判断是收尾还是回滚。
         * 没有 pending 时只是一次 File.Exists，开销可以忽略。 */
        try
        {
            var recovery = Core.Settings.VaultRecovery.Recover();
            if (recovery != Core.Settings.VaultRecovery.Outcome.None &&
                recovery != Core.Settings.VaultRecovery.Outcome.Failed)
            {
                CoreLog.Info("[加密] 未完成的密钥切换已收尾：" + recovery);
            }
        }
        catch (Exception ex)
        {
            CoreLog.Warn("[加密] 启动时检查未完成的密钥切换失败：" + ex.Message);
        }

        /* `--dump-triggers`：把**解密后的**触发键/层配置打印出来（排查"触发键没生效"用）。
         * 用户配置是加密的，光看 settings.json 看不出配了什么。 */
        if (Core.CliFlags.Has(e.Args, "--dump-triggers"))
        {
            var sb = new System.Text.StringBuilder();
            try
            {
                var s = Core.Settings.SettingsStore.Load();
                sb.AppendLine("=== 触发键 ===");
                sb.AppendLine($"条数: {s.Triggers.Count}");
                foreach (var t in s.Triggers)
                {
                    sb.AppendLine($"  Key=[{t.Key}] Enabled={t.Enabled} LayerId={t.LayerId} HoldMs={t.HoldMs} " +
                                  $"解析={Core.Input.HotkeyEngine.DescribeTriggerForDiag(t.Key)}");
                }
                sb.AppendLine();
                sb.AppendLine("=== 层 ===");
                foreach (var l in s.Layers)
                    sb.AppendLine($"  层 {l.Id}：{l.Name}，绑定 {l.Keys.Count} 条");
                sb.AppendLine();
                sb.AppendLine($"热键方案: {s.Global.HotkeyScheme}");
                sb.AppendLine($"Tab 是否被当作触发键: " +
                              $"{s.Triggers.Any(t => t.Enabled && Core.Input.HotkeyEngine.DescribeTriggerForDiag(t.Key).Contains("匹配 Tab"))}");
            }
            catch (Exception ex) { sb.AppendLine("读取配置失败：" + ex.Message); }

            Core.CliOutput.Report("Input Plus · 触发键配置", "triggers.txt", sb.ToString());
            Environment.Exit(0);
            return;
        }

        /* `--hookhost <管道名>`：最小钩子宿主进程（见 HookHost 的注释）。
         * 必须在任何 WPF 初始化之前处理：这个进程不建界面、不做同步，只装钩子。 */
        if (Core.CliFlags.Has(e.Args, "--hookhost"))
        {
            var rest = e.Args.SkipWhile(a => !a.Equals("--hookhost", StringComparison.OrdinalIgnoreCase))
                            .Skip(1).ToArray();
            var pipeArg = rest.Length > 0 ? rest[0] : "";
            int parentPid = rest.Length > 1 && int.TryParse(rest[1], out int pid) ? pid : 0;
            /* --relay：主程序是管理员，钩子留在主进程，这里只当注入的执行端。 */
            bool relayOnly = rest.Skip(2).Any(a => a.Equals("--relay", StringComparison.OrdinalIgnoreCase));
            if (string.IsNullOrWhiteSpace(pipeArg))
            {
                CoreLog.Error("--hookhost 缺少管道名参数");
                Environment.Exit(2);
                return;
            }
            try { Environment.Exit(Core.HookHost.Run(pipeArg, parentPid, relayOnly)); }
            catch (Exception ex) { CoreLog.Error("钩子宿主异常退出", ex); Environment.Exit(3); }
            return;
        }

        /* `--dump-bindings`：把每一层的按键绑定原样打印出来（排查"录键没成功却被记住"）。 */
        if (Core.CliFlags.Has(e.Args, "--dump-bindings"))
        {
            Core.BindingDump.Run();
            Environment.Exit(0);
            return;
        }

        /* `--reset-opacity`：把被「窗口透明度切换」压暗过的窗口恢复成不透明。
         *
         * 那个动作作用的是**当时的前台窗口**，误触发之后用户不知道该去哪个窗口
         * 把档位按回来（循环档位按过头又会变暗），窗口一关更是没有任何线索。
         * 这里按窗口自身的分层属性反推，不看进程内缓存。 */
        if (Core.CliFlags.Has(e.Args, "--reset-opacity"))
        {
            Environment.Exit(Core.OpacityReset.Run(e.Args));
            return;
        }

        /* `--devices`：打印 Raw Input 看到的键盘/鼠标与它们的物理父设备（排查"设备列表里怎么这么多"）。 */
        if (Core.CliFlags.Has(e.Args, "--devices"))
        {
            Environment.Exit(Core.DeviceDump.Run());
            return;
        }

        /* `--probe-key <键>`：拿当前配置跑一遍判定，直接说"这个键会不会被吞、被哪条规则吞"。 */
        if (Core.CliFlags.Has(e.Args, "--probe-key"))
        {
            Environment.Exit(Core.KeyProbe.Run(e.Args));
            return;
        }

        /* `--shell-probe`：前台是不是开始菜单/搜索这类 shell 浮层，能不能收起来。 */
        if (Core.CliFlags.Has(e.Args, "--shell-probe"))
            Environment.Exit(Core.Windows.ShellProbe.Run(e.Args));

        /* `--gesture-probe`：说清一条手势为什么认不出来（距离、歧义、超阈）。 */
        if (Core.CliFlags.Has(e.Args, "--gesture-probe"))
        {
            Environment.Exit(Core.Gestures.GestureProbe.Run(e.Args));
            return;
        }

        /* `--gesture-import <文件>`：把手势表整表换成旧版手势配置（.wg28bw 或 gestures.json）。 */
        if (Core.CliFlags.Has(e.Args, "--gesture-import"))
        {
            Environment.Exit(Core.Gestures.GestureImport.Run(e.Args));
            return;
        }

        /* `--gesture-prefs <路径>`：只搬外观/时序偏好，手势一条都不动（可 --dry 演练）。 */
        if (Core.CliFlags.Has(e.Args, "--gesture-prefs"))
        {
            Environment.Exit(Core.Gestures.GesturePrefsCli.Run(e.Args));
            return;
        }

        /* `--dump-snippets`：只读地打印别名清单（当前配置或指定副本），排查"别名不见了"。 */
        if (Core.CliFlags.Has(e.Args, "--dump-snippets"))
        {
            Environment.Exit(Core.SnippetDump.Run(e.Args));
            return;
        }

        /* `--search`：命令行跑一次 Qbar 的本地文件搜索（走内置索引，不依赖任何外部软件）。 */
        if (Core.CliFlags.Has(e.Args, "--search"))
        {
            Environment.Exit(Core.NativeSearchCli.Run(e.Args));
            return;
        }

        /* `--dump-macros`：只读打印宏步骤，排查"宏播放没效果"。 */
        /* --index-status：只看文件索引的状态、规模、watcher 与查询延迟。 */
        if (Core.CliFlags.Has(e.Args, "--index-status"))
        {
            Environment.Exit(Core.QbarSearchCli.RunIndexStatus(e.Args));
            return;
        }

        /* --content-status / --content-build / --content-query：正文索引的三个命令行入口。
         * 后台抽取失败是"看得见的静默"（搜索没结果，但程序一切正常），必须有一个
         * 不依赖 GUI 的说法。 */
        if (Core.CliFlags.Has(e.Args, "--content-status"))
        {
            Environment.Exit(Core.Qbar.ContentCli.RunStatus());
            return;
        }
        if (Core.CliFlags.Has(e.Args, "--content-build"))
        {
            Environment.Exit(Core.Qbar.ContentCli.RunBuild(Core.CliFlags.Has(e.Args, "--rebuild")));
            return;
        }
        if (Core.CliFlags.Has(e.Args, "--content-query"))
        {
            Environment.Exit(Core.Qbar.ContentCli.RunQuery(Core.CliFlags.ValueOf(e.Args, "--content-query") ?? ""));
            return;
        }
        if (Core.CliFlags.Has(e.Args, "--content-extract"))
        {
            Environment.Exit(Core.Qbar.ContentCli.RunExtract(Core.CliFlags.ValueOf(e.Args, "--content-extract") ?? ""));
            return;
        }

        /* --settings-dump：只读打印"程序实际读到了什么设置"（过滤器/命令/规则/加密状态）。 */
        if (Core.CliFlags.Has(e.Args, "--settings-dump"))
        {
            Environment.Exit(Core.QbarSettingsDump.Run(e.Args));
            return;
        }

        /* --qbar-command：只解析命令（不执行），排「敲了关键字没反应」。 */
        if (Core.CliFlags.Has(e.Args, "--qbar-command"))
        {
            Environment.Exit(Core.QbarSearchCli.RunCommand(e.Args));
            return;
        }

        /* --qbar-query / --qbar-bench：语义层的查询调试与基准（翻译各层 + 耗时 + 旧入口比对）。 */
        if (Core.CliFlags.Has(e.Args, "--qbar-query"))
        {
            Environment.Exit(Core.QbarSearchCli.RunQuery(e.Args));
            return;
        }
        if (Core.CliFlags.Has(e.Args, "--qbar-bench"))
        {
            Environment.Exit(Core.QbarSearchCli.RunBench(e.Args));
            return;
        }

        /* --dict 词：只跑查词链路（词典接口 + 解析），不开 Qbar，便于排查"查不到词"。 */
        if (Core.CliFlags.Has(e.Args, "--dict"))
        {
            Environment.Exit(Core.QbarSearchCli.RunDictionary(e.Args));
            return;
        }

        if (Core.CliFlags.Has(e.Args, "--dump-macros"))
        {
            Environment.Exit(Core.MacroDump.Run(e.Args));
            return;
        }

        /* `--audit-qbar`：检查搜索/程序/网址三张表的关键字是否重复。 */
        if (Core.CliFlags.Has(e.Args, "--audit-qbar"))
        {
            Environment.Exit(Core.QbarKeyAudit.Run(e.Args));
            return;
        }

        /* `--dump-settings-json`：本地排查用，把解密后的配置写成 JSON。 */
        if (Core.CliFlags.Has(e.Args, "--dump-settings-json"))
        {
            Environment.Exit(Core.SettingsJsonDump.Run(e.Args));
            return;
        }

        /* `--capture-test`：打开自定义按键捕获窗并自检三路输入来源（诊断"按什么都没反应"）。 */
        if (Core.CliFlags.Has(e.Args, "--capture-test"))
        {
            /* 不能提前退出：捕获窗要复现的是"完整程序 + 宿主模式"下的输入链路，
             * 所以让它照常启动（引擎、Raw Input、钩子宿主都就位），启动完成后再自检。 */
            Core.CaptureSelfTest.Requested = true;
        }

        /* `--hooktest`：只装钩子、自己敲两下数回调。
         * 排查"钩子句柄在、却一个事件都收不到"时用它 —— 这条路径不包含任何界面。 */
        if (Core.CliFlags.Has(e.Args, "--hooktest"))
        {
            Environment.Exit(Core.HookSelfTest.Run());
            return;
        }

        /* `--point-probe`：真机验收「鼠标落点」。
         * 自检里的坐标断言全拦在注入之前，只能证明"打算落到哪"；
         * 系统到底有没有把光标放到那个像素上，只有发出去再读回来才知道。 */
        if (Core.CliFlags.Has(e.Args, "--point-probe"))
        {
            Environment.Exit(Core.PointProbe.Run(e.Args));
            return;
        }

        /* 只读检查：当前配置里有哪些改键规则。 */
        if (Core.CliFlags.Has(e.Args, "--check-remaps"))
        {
            Environment.Exit(Core.RemapCheck.Run());
            return;
        }

        /* 把加密日志导出成明文（用户反馈问题用）。 */
        if (Core.CliFlags.Has(e.Args, "--export-log"))
        {
            Environment.Exit(Core.LogExport.Run(e.Args));
            return;
        }

        /* --holddrag-config：打印「按住拖拽」的运行期真实配置，并演算九宫格选边。
         * 选边只看 CenterFraction / ResizeCenter 两个值，而它们在设置界面里没有暴露 ——
         * 「右键缩放只能单轴」这类问题必须先把用户手上那组值打出来才谈得上修。 */
        if (Core.CliFlags.Has(e.Args, "--holddrag-config"))
        {
            Environment.Exit(Core.HoldDrag.HoldDragConfigCli.Run(e.Args));
            return;
        }

        /* --drag-sim：纯层拖拽回放（合成桌面 + 真实 DragController，不碰窗口、不发输入） */
        if (Core.CliFlags.Has(e.Args, "--drag-sim"))
        {
            Environment.Exit(Core.HoldDrag.DragSimCli.Run(e.Args));
            return;
        }

        if (Core.CliFlags.Has(e.Args, "--help") || Core.CliFlags.Has(e.Args, "-h"))
        {
            Core.CliFlags.PrintUsage();
            Environment.Exit(0);
            return;
        }

        DispatcherUnhandledException += OnUnhandled;
        AppDomain.CurrentDomain.UnhandledException += (_, args) =>
        {
            CoreLog.Error("未处理异常", args.ExceptionObject as Exception);
            /* ★ v1.9.45：CLR 马上就要结束进程 —— 这一份必须是**明文、同步、一次写成**的，
             * 否则下次启动只剩 running.flag 一句"上次没有正常退出"，什么原因都没有。
             * 日志走的是加密追加，进程被杀在半路就丢了；这里不依赖日志。 */
            try
            {
                Core.Health.CrashGuard.SaveFatal(
                    Core.AppPaths.DataDir, args.ExceptionObject as Exception,
                    args.IsTerminating ? "AppDomain.UnhandledException（CLR 即将结束进程）"
                                       : "AppDomain.UnhandledException（未终止）");
            }
            catch { /* 崩溃处理本身不许再抛 */ }
        };

        bool isSelfTest = e.Args.Any(a => a.Equals("--selftest", StringComparison.OrdinalIgnoreCase));
        bool isDiag = e.Args.Any(a => a.Equals("--diag", StringComparison.OrdinalIgnoreCase));
        bool isHwTest = e.Args.Any(a => a.Equals("--hwtest", StringComparison.OrdinalIgnoreCase));

        // 文件对话框探测：只枚举窗口、打印判型结果，不起 WPF、不驻留、不弹窗。
        if (e.Args.Any(a => a.Equals("--filedialog-e2e", StringComparison.OrdinalIgnoreCase)))
        {
            Environment.Exit(Core.FileDialog.DialogE2E.Run());
            return;
        }

        /* 搜索前建议探针：真机采集一遍、写报告就退出。
         * 必须在 WPF/单实例之前 —— 它只借采集线程，不需要窗口，也不该被
         * "已有实例在运行"拦住。 */
        if (e.Args.Any(a => a.Equals("--scroll-probe", StringComparison.OrdinalIgnoreCase)))
        {
            Environment.Exit(Core.Scroll.ScrollProbeCli.Run());
            return;
        }

        if (e.Args.Any(a => a.Equals("--suggestions-probe", StringComparison.OrdinalIgnoreCase)))
        {
            Environment.Exit(Core.Suggestions.SuggestionsProbeCli.Run());
            return;
        }
        if (e.Args.Any(a => a.Equals("--foreground-file", StringComparison.OrdinalIgnoreCase)))
        {
            Environment.Exit(Core.ForegroundFileCli.Run(e.Args));
            return;
        }
        int officeRecentIndex = Array.FindIndex(e.Args,
            a => a.Equals("--office-recent", StringComparison.OrdinalIgnoreCase));
        if (officeRecentIndex >= 0)
        {
            Environment.Exit(Core.ForegroundFileCli.RunOfficeRecent(
                officeRecentIndex + 1 < e.Args.Length ? e.Args[officeRecentIndex + 1] : ""));
            return;
        }
        int revealFileIndex = Array.FindIndex(e.Args,
            a => a.Equals("--reveal-file", StringComparison.OrdinalIgnoreCase));
        if (revealFileIndex >= 0 && revealFileIndex + 1 < e.Args.Length)
        {
            Environment.Exit(Core.RevealFileCli.Run(e.Args[revealFileIndex + 1]));
            return;
        }

        /* 崩溃现场导出（v1.9.45）：把数据目录里的 crash-* 解出来打印 + 落到 %TEMP%。
         * 必须放在单实例/WPF 之前 —— 崩溃后用户常常先看到"已在运行"再想不起来该跑什么。 */
        if (Core.CliFlags.Has(e.Args, "--crash-report"))
        {
            Environment.Exit(Core.Health.CrashReportCli.Run(e.Args));
            return;
        }

        if (e.Args.Any(a => a.Equals("--dialogprobe", StringComparison.OrdinalIgnoreCase)))
        {
            Environment.Exit(Core.FileDialog.DialogProbeCli.Run());
            return;
        }

        /* --dialog-search 「词」：只跑浮层那条搜索链路（不建浮层、不开对话框），
         * 看清"索引开没开、这次为什么 0 条"。排「文件对话框里搜不到」的第一条命令。 */
        if (Core.CliFlags.Has(e.Args, "--dialog-search"))
        {
            Environment.Exit(Core.FileDialog.DialogSearchCli.Run(e.Args));
            return;
        }

        /* 测试类模式一律"干跑"：只走逻辑，不真的往系统里发按键。
         *
         * 这些流程会经过「输入文本」「播放宏」「复制」这些真实动作 ——
         * 一旦真发出去，就等于往用户当时的前台窗口里打字。
         * 曾经在 `--selftest` 里漏过一次：屏幕上突然刷出两千个 a，
         * 最后还跟了一句 hi（宏播放测试干的）。
         *
         * 放在最前面，任何模式分支之前，避免以后新加开关又忘。 */
        if (CliFlags.NeedsDryRun(e.Args))
        {
            Core.Input.InputSender.DryRun = true;
            CoreLog.Info("测试模式：注入干跑（不会真的发送按键）");
        }

        // 诊断模式：不走 WPF 的消息循环，直接跑完用 Environment.Exit 硬退出。
        // 用 Shutdown() 依赖消息循环正常运转，一旦中途抛异常就会永远等下去
        // （之前 %TEMP% 不可写时就出现过命令行挂死）。
#if NO_DIAGNOSTICS
        // 精简发布（-p:IncludeDiagnostics=false）：自检没编进来，给出明确提示
        if (isSelfTest)
        {
            CoreLog.Warn("这个版本不含自检（精简发布）。完整版可从 Releases 下载。");
            Environment.Exit(3);
            return;
        }
#else
        if (isSelfTest)
        {
            int code;
            try
            {
                /* 子集过滤：`--selftest --only=Qbar` 只跑用例方法名含该片段的项。
                 * 全量行为不受影响（不带 --only 时过滤串为空）。
                 *
                 * `--real-clipboard` 是显式 opt-in：默认自检跑内存剪贴板后端，
                 * 只有要验 Win32 剪贴板本身时才让它动真剪贴板。 */
                SelfTest.Configure(
                    CliFlags.ValueOf(e.Args, "--only"),
                    e.Args.Any(a => a.Equals("--real-clipboard", StringComparison.OrdinalIgnoreCase)));
                code = SelfTest.Run();
            }
            catch (Exception ex)
            {
                CoreLog.Error("自检异常", ex);
                code = 2;
            }
            Environment.Exit(code);
            return;
        }
#endif

        /* 诊断：打开一个文件夹并报告它有没有到前台。
         *
         * 用法：InputPlus.exe --reveal "D:\某个文件夹"
         *
         * 为什么要这个入口：用户在后台按了直达文件夹，窗口却压在任务栏 ——
         * 这类问题只能"真的开一次、看前台是谁"才能确认。
         * 有了它就不必去注入按键（那会误触正在用的实例的绑定）。
         * 结果同时写到 reveal.txt，方便在没有控制台时查看。 */
        int revealIndex = Array.FindIndex(e.Args,
            a => a.Equals("--reveal", StringComparison.OrdinalIgnoreCase));
        if (revealIndex >= 0 && revealIndex + 1 < e.Args.Length)
        {
            string target = e.Args[revealIndex + 1];
            var lines = new List<string>();

            try
            {
                var beforeFg = Core.Windows.WindowService.ForegroundInfo();
                lines.Add($"打开前的前台：{beforeFg?.Title} [{beforeFg?.ClassName}] {beforeFg?.ExeName}");

                bool isUrl = target.StartsWith("http://", StringComparison.OrdinalIgnoreCase)
                             || target.StartsWith("https://", StringComparison.OrdinalIgnoreCase);
                bool isFolder = !isUrl && Directory.Exists(target);
                bool isFile = !isUrl && !isFolder && File.Exists(target);
                lines.Add($"目标：{target}（网址={isUrl} 文件夹={isFolder} 文件={isFile}）");

                if (!isUrl && !isFolder && !isFile)
                {
                    lines.Add("结论：目标不存在，无法测试");
                }
                else
                {
                    /* 预期程序：
                     *   网址 → 默认浏览器（注册表 UserChoice）
                     *   文件夹 → explorer
                     *   文件 → 文件关联（AssocQueryString） */
                    string expectExe = isUrl
                        ? Core.Windows.WindowService.DefaultBrowserExe()
                        : isFolder ? "explorer.exe"
                        : Core.Windows.WindowService.AssociatedExe(target);
                    string expectName = expectExe.Length > 0 ? Path.GetFileName(expectExe) : "";
                    lines.Add($"预期程序：{(expectName.Length > 0 ? expectName : "(没能解析)")}");

                    if (isUrl)
                        Core.Windows.WindowService.LaunchInForeground(
                            target, Core.Windows.WindowService.ShellTargetKind.Url);
                    else if (isFolder)
                        Core.Windows.WindowService.OpenFolderInForeground(target);
                    else
                        Core.Windows.WindowService.LaunchInForeground(
                            target, Core.Windows.WindowService.ShellTargetKind.File);

                    Thread.Sleep(3200);       // 等 shell 启动 + 置前重试

                    var fg = Core.Windows.WindowService.ForegroundInfo();
                    lines.Add($"打开后的前台：{fg?.Title} [{fg?.ClassName}] {fg?.ExeName}");

                    bool onTop = fg != null &&
                        (isFolder
                            ? string.Equals(fg.ClassName, "CabinetWClass", StringComparison.OrdinalIgnoreCase)
                            : expectName.Length > 0 &&
                              Core.Windows.WindowService.SameExeName(fg.ExeName, expectName));
                    lines.Add(onTop
                        ? $"结论：{(isFolder ? "资源管理器" : expectName)} 已在前台 ✓"
                        : "结论：前台不是目标窗口 ✗");
                }
            }
            catch (Exception ex)
            {
                lines.Add("异常：" + ex);
            }

            foreach (string line in lines) Console.WriteLine(line);
            try
            {
                File.WriteAllText(Path.Combine(AppPaths.DataDir, "reveal.txt"),
                    string.Join(Environment.NewLine, lines));
            }
            catch { /* 预期内：探测/重试型，失败即视为无结果 */ }

            Environment.Exit(0);
            return;
        }

        /* 诊断：只显示一次亮度横条，停几秒后退出。
         *
         * 用法：InputPlus.exe --osd 45
         *
         * 为什么需要它：横条的位置只能"真的显示出来再量"。
         * 用户报"比系统音量条高一截"时，铺一块纯黑全屏窗体再跑这个，
         * 截图量卡片边缘，就能和系统那条逐像素对齐（见 tools/measure_osd_dark.py）。
         * 顺带也验证 Place() 走的物理像素 + DPI 那条路径。 */
        int osdIndex = Array.FindIndex(e.Args,
            a => a.Equals("--osd", StringComparison.OrdinalIgnoreCase));
        if (osdIndex >= 0)
        {
            int percent = int.TryParse(e.Args.ElementAtOrDefault(osdIndex + 1), out int pv)
                ? Math.Clamp(pv, 0, 100) : 50;

            /* --osd-hold <毫秒>：横条停留多久（默认 1.9 秒，和系统一致）。
             *
             * 只给测试用：验证"永远在最上层"时，要在横条还亮着的时候
             * 把另一个 topmost 窗口压上去、截图、再等它自己抢回来。
             * 1.9 秒不够做这几步（见 tools/test_osd_topmost.py）。 */
            int holdIndex = Array.FindIndex(e.Args,
                a => a.Equals("--osd-hold", StringComparison.OrdinalIgnoreCase));
            if (holdIndex >= 0 &&
                int.TryParse(e.Args.ElementAtOrDefault(holdIndex + 1), out int holdMs))
                UI.Windows.OsdWindow.HoldOverrideMs = Math.Clamp(holdMs, 500, 60000);

            ShutdownMode = ShutdownMode.OnExplicitShutdown;
            UI.Windows.OsdWindow.Show(percent);

            int lifeMs = Math.Max(3000, UI.Windows.OsdWindow.HoldOverrideMs + 1200);
            var closeTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(lifeMs) };
            closeTimer.Tick += (_, _) =>
            {
                closeTimer.Stop();
                Shutdown();
            };
            closeTimer.Start();
            return;
        }

        /* 硬件自检：真的调一次音量与亮度再还原。
         * 用来区分"代码没生效"和"这台设备不支持" —— 用户报
         * 音量/亮度按键没反应时，让他跑这个看输出。 */
        if (isHwTest)
        {
            int code;
            try
            {
                code = Core.Windows.HardwareProbe.Run();
            }
            catch (Exception ex)
            {
                CoreLog.Error("硬件自检异常", ex);
                code = 2;
            }
            Environment.Exit(code);
            return;
        }

        if (isDiag)
        {
            int code;
            try
            {
                code = Core.KeyDiagnostics.Run();
            }
            catch (Exception ex)
            {
                CoreLog.Error("诊断异常", ex);
                code = 2;
            }
            Environment.Exit(code);
            return;
        }

        // WebDAV 真实往返测试：--webdav-test <地址> [用户名] [密码]
        // 用来在本地起一个 stub 服务器后，端到端验证上传/下载/比时间这条链路。
        int wdIndex = Array.FindIndex(e.Args,
            a => a.Equals("--webdav-test", StringComparison.OrdinalIgnoreCase));
        if (wdIndex >= 0)
        {
            int code;
            try
            {
                code = Core.Sync.WebDavSelfTest.Run(
                    e.Args.ElementAtOrDefault(wdIndex + 1) ?? "",
                    e.Args.ElementAtOrDefault(wdIndex + 2) ?? "",
                    e.Args.ElementAtOrDefault(wdIndex + 3) ?? "");
            }
            catch (Exception ex)
            {
                CoreLog.Error("WebDAV 测试异常", ex);
                code = 2;
            }
            Environment.Exit(code);
            return;
        }

        // 批量把 SVG 图标渲染成 PNG（构建期工具：把外部图标库转成本程序可用的位图）
        int svgIndex = Array.FindIndex(e.Args, a => a.Equals("--svg2png", StringComparison.OrdinalIgnoreCase));
        if (svgIndex >= 0 && svgIndex + 2 < e.Args.Length)
        {
            int code;
            try
            {
                code = Core.Icons.SvgBatch.Convert(e.Args[svgIndex + 1], e.Args[svgIndex + 2], 64);
            }
            catch (Exception ex)
            {
                CoreLog.Error("SVG 批量转换异常", ex);
                code = 2;
            }
            Environment.Exit(code);
            return;
        }

        // 无控制台时 Console.WriteLine 会抛 IOException（"can't open file for write"），
        // 这里统一兜住，避免诊断命令打出无意义的噪声。
        Console.SetOut(TextWriter.Null);
        Console.SetError(TextWriter.Null);

        // ---- 单实例：提权实例同样必须持有锁 ----
        //
        // 顺序：先判定"是否已有实例"，再决定要不要提权重启。
        // 反过来会出现竞态：旧进程发起 runas 后立即退出，新进程同时启动，
        // 旧进程还没释放互斥体 → 新进程误判"已有实例"而退出 → 两个进程都没了。
        //
        // 注意：提权实例_也_必须获取互斥体。
        // 否则它不持锁，之后再启动一个普通实例就能成功拿到锁并又拉起一个提权实例，
        // 结果是同一时间跑着好几个实例。
        /* 诊断 / 测试类开关不参与单实例互斥。
         *
         * 典型场景：用户（或发版脚本）在软件常驻托盘时跑一次
         * `InputPlus.exe --render docs\screenshots` ——
         * 原先会在这里被判成"已有实例"，唤醒主窗口后以 0 退出，
         * **一张图都不出**，而且没有任何提示。这类入口本来就是
         * "跑完即退"的一次性进程，与常驻实例不冲突。 */
        if (CliFlags.IsDiagnostic(e.Args))
        {
            CoreLog.Info("诊断模式：跳过单实例检查");
        }
        else if (AppPaths.DataDirIsRedirected)
        {
            /* 数据目录被重定向（INPUTPLUS_DATA / --selftest）时也不参与单实例。
             *
             * 这类进程的配置是另一份副本，和常驻实例没有共享状态；如果还去抢
             * 同一个互斥体，它会走 "唤醒已有实例并退出" 这条分支 —— 既没有
             * 做任何迁移/写盘，又顺手把用户的托盘窗口弹出来。发版核对
             * （复制数据目录 → 跑一次新版本 → 导配置看迁移结果）就是这样被
             * 卡住的：新版本一启动就退出了，配置里什么都没变。 */
            CoreLog.Info("数据目录已重定向（" + AppPaths.DataDir + "）：跳过单实例检查");
        }
        else if (!SingleInstance.TryAcquire(out bool running, HandoverWaitMs(e.Args)))
        {
            /* 开机自启（--tray）撞上已有实例时**绝不许唤醒窗口**。
             *
             * 2026-12-03 现场：用户机器上同时留着计划任务和一条老名字的 Run 键，
             * 登录时两个实例一起起来；后到的那个走这里调 ActivateExisting()，
             * 结果是"开机自启总是自动把主窗口弹出来"——而他点的是开机启动，不是打开软件。
             * 用户手动双击启动时才应该把已有实例叫到前台，那是他的明确意图。 */
            bool quiet = e.Args.Any(a => a.Equals("--tray", StringComparison.OrdinalIgnoreCase));
            CoreLog.Info(quiet
                ? "已有实例在运行；本次是静默自启（--tray），不唤醒窗口，直接退出"
                : "已有实例在运行，唤醒它并退出");

            /* ★ Wave L-10（2026-12-17）：换了 exe 但旧实例还在跑时，不能只会静默唤醒。
             * 现场：16:09 换入的新版被 15:21 启动的旧进程整个吞掉（16:23:04 只留下一句
             * "已有实例在运行，唤醒它并退出"），用户实际复测的仍是旧代码。
             * 判据：当前 exe 的写入时间晚于运行中进程的启动时间 → 正在跑的不是这份 exe。
             * 除了写进日志，手动启动时还要弹窗明确告诉用户"先从托盘退出旧实例再重新启动"。 */
            bool stale = false;
            string? staleNotice = null;
            try
            {
                var own = BuildIdentity.CaptureOwn();
                var existing = SingleInstance.FindRunningInstance();
                if (existing != null)
                {
                    CoreLog.Info($"[单实例] 本次启动的程序：{BuildIdentity.Describe(own)}；" +
                                 $"运行中的实例：PID {existing.Pid} 启动于 {BuildIdentity.FormatLocal(existing.StartedAtUtc)}" +
                                 $"{(string.IsNullOrEmpty(existing.ExePath) ? "" : " " + existing.ExePath)}");
                    if (own.WrittenAtUtc != DateTime.MinValue
                        && BuildIdentity.IsOwnExeNewerThanRunning(own.WrittenAtUtc, existing.StartedAtUtc))
                    {
                        stale = true;
                        staleNotice = BuildIdentity.BuildStaleNotice(
                            own.WrittenAtUtc, existing.StartedAtUtc, existing.Pid, existing.ExePath);
                        CoreLog.Warn($"[单实例] 检测到旧实例：当前 exe 写入于 {BuildIdentity.FormatLocal(own.WrittenAtUtc)}，" +
                                     $"晚于运行中实例的启动时间 {BuildIdentity.FormatLocal(existing.StartedAtUtc)}" +
                                     "（旧进程不会加载新代码）→ 已提示用户退出旧实例后重新启动");
                    }
                }
            }
            catch (Exception ex) { CoreLog.Swallow(ex, "单实例：核对运行中实例是否旧版"); }

            if (!quiet)
            {
                if (stale && staleNotice != null)
                {
                    try { MessageBox.Show(staleNotice, "Input Plus", MessageBoxButton.OK, MessageBoxImage.Warning); }
                    catch (Exception ex) { CoreLog.Swallow(ex, "单实例：提示旧实例仍在运行"); }
                }
                SingleInstance.ActivateExisting();
            }
            Environment.Exit(0);
            return;
        }

        /* 是否提权，**看用户设置**，不再无条件自动提权。
         *
         * ⚠ 之前这里是无条件 `TryRelaunchElevated`，等于强制所有用户都以
         * 管理员身份运行。副作用是**取词功能全废**：
         * 管理员进程向普通权限的浏览器 / 编辑器注入输入会被 UIPI 拦掉，
         * 跨进程 UIA 查询也被拒 —— 用户在任何程序里都取不到选区。
         *
         * 现在只有用户明确在「设置」里勾了"以管理员身份运行"才提权。
         * 默认普通权限运行，取词、窗口绑定等全都正常；
         * 确实需要操作提权窗口时再手动开。 */
        /* F04：更新健康校验（pending 标记）—— 必须在任何设置读取、任何界面之前做。
         *
         * 换岗前（ApplyAndRestart）在 exe 旁边写下 <exe>.update-pending（StartAttempted=false）。
         * 此后每次启动按标记决定（见 DecidePending）：
         *   · FirstLaunch —— 刚换岗后的**第一次**启动 → 放行（绝不回滚）；同时把 StartAttempted=true 写回标记；
         *   · Rollback    —— 当前就是标记里的目标版本、且上次启动没到成功点就退出了 → 自动回滚并拉起旧版；
         *   · GiveUp      —— 已经回滚过一次仍起不来 → 不再回滚（防回环），交成功点收尾；
         *   · Confirm     —— 当前版本不是标记里的目标版本（已回滚到的旧版 / 用户手装了别的版本）
         *                    → 不动文件，交成功点删标记并提示"更新未成功，已回滚到 X"。
         * 自检/诊断模式不走这里（--selftest 在前面已 return；--dump-triggers 同理）。 */
        UpdateService.UpdatePending? rolledBackFrom = null;
        try
        {
            var (pendingAction, pendingMark) = UpdateService.CheckPendingAtStartup();
            if (pendingAction == UpdateService.UpdatePendingAction.Rollback && pendingMark != null)
            {
                CoreLog.Warn($"检测到上次更新到 {pendingMark.ToVersion} 未成功启动：自动回滚到 {pendingMark.FromVersion}");
                if (UpdateService.TryRollbackAndRestart(pendingMark))
                {
                    try { Core.Health.CrashGuard.MarkCleanExit(Core.AppPaths.DataDir); } catch { }
                    Environment.Exit(0);
                    return;
                }
                CoreLog.Error("更新回滚未能执行，继续以当前版本启动");
            }
            else if (pendingAction == UpdateService.UpdatePendingAction.FirstLaunch && pendingMark != null)
            {
                /* QA 第 2 轮：刚换岗后的第一次启动 —— **只放行、不回滚**，也不设 rolledBackFrom
                 * （提示"已回滚"由真正的回滚路径取 Confirm 分支时弹）。标记已在
                 * CheckPendingAtStartup 里写成 StartAttempted=true：这次若到不了成功点就退出，
                 * 下次启动就是 Rollback。
                 *
                 * 已知边界（既定取舍，"未到成功点即视为失败"）：带启动密码的机器上，首次更新启动
                 * 停在密码门（取消 / 输错退出），或走 `--render` / `--macro-e2e` 等早退路径没到成功点
                 * 就退出 → 下次以同一版本启动会被判 Rollback 回滚到旧版（用户需再更新一次）。
                 * 宁可偶发多回滚一次，也不要让真正起不来的新版本永远占着程序名。 */
                CoreLog.Info($"已更新到 {pendingMark.ToVersion}（来自 {pendingMark.FromVersion}）：首次启动，等待健康确认");
            }
            else if (pendingAction == UpdateService.UpdatePendingAction.GiveUp && pendingMark != null)
            {
                CoreLog.Error($"更新回滚已尝试过一次仍未成功（目标 {pendingMark.ToVersion}）：不再重复回滚，请手动重新安装");
            }
            else if (pendingAction == UpdateService.UpdatePendingAction.Confirm && pendingMark != null)
            {
                rolledBackFrom = pendingMark;   // 成功点弹"上次更新未成功，已回滚到 X"
            }
        }
        catch (Exception ex) { CoreLog.Error("更新回滚检查失败（继续正常启动）", ex); }

        /* 本地数据加密：先解锁再读设置。
         *
         * 日常路径走 Windows DPAPI 缓存的密钥，**不会**弹密码框；
         * 只有缓存失效（换机器 / 换账户 / 删了 vault.cache）才问一次。
         * 用户选择不解锁时 SettingsStore 进入只读保护，
         * 不会用空白配置覆盖掉那份还等着解锁的数据。 */
        EnsureVaultUnlocked();

        /* F01：提权判定与正式加载共用同一份 AppSettings（原来这里 Load 两遍）。
         * `startupArgs` 先捕获：ResolveStartupSettings 的委托里拿不到 e。 */
        var startupArgs = e.Args;
        var (resolved, relaunched) = ResolveStartupSettings(SettingsStore.Load, s =>
        {
            /* CLP_SKIP_ELEVATE=1：本次运行**不提权**。
             *
             * 用途：管理员模式下键盘钩子装不上时（实测该环境下钩子收不到任何按键），
             * 程序会带着这个变量用普通权限重启自己 —— 普通权限下钩子是正常的。 */
            bool skipElevate = Environment.GetEnvironmentVariable("CLP_SKIP_ELEVATE") == "1";
            if (s.Global.RunAsAdmin && skipElevate)
            {
                CoreLog.Warn("设置了 CLP_SKIP_ELEVATE=1：本次以普通权限运行（管理员模式下钩子收不到按键时用来自救）");
                return false;
            }
            if (s.Global.RunAsAdmin)
                return ElevationHelper.TryRelaunchElevated(startupArgs);
            CoreLog.Info("以普通权限运行（设置里未开启管理员模式）");
            return false;
        });
        if (relaunched)
        {
            CoreLog.Info("已拉起提权实例，当前进程退出");
            SingleInstance.Release();   // 让提权实例能顺利接管
            Environment.Exit(0);
            return;
        }

        /* ResolveStartupSettings 只会在首读异常时再调一次 load()（声明为非空），
         * 这里用 ! 收口 —— 与旧代码 `var settings = SettingsStore.Load();` 拿到的是同一份。 */
        var settings = resolved!;

        /* 老动作换成正式动作（openUrl → webPage、六个键码重复项 → key:XX）。
         *
         * 必须在**任何界面读设置之前**做完：晚一步，手势页/按键页就会先读到
         * 一条"界面上已经选不出来"的动作，下拉只能显示旧名字（以前是
         * 「（旧功能，建议换掉）」），用户点一次保存就把动作和参数一起丢了。
         * 换的是 id，参数原样带走，执行路径不变 —— 用户看不到任何差别。 */
        if (Core.Actions.LegacyActionMigration.Apply(settings) > 0) SettingsStore.RequestSave(settings);

        /* 老用户迁移：已经设过备份密码、但本地数据还是明文 → 立刻加密。
         *
         * 升级前"备份密码"只管云端备份文件，本地 settings.json 一直是明文 JSON。
         * 用户既然设过密码，就说明他期望"这些数据是加密的" ——
         * 这里补上这一步，不需要他再跑一遍设置页去重新输入。
         * 密码为空（用户主动关掉加密）时不启用，保持明文。 */
        MigrateVaultIfPasswordSet(settings);

        ThemeManager.Apply(ThemeManager.Parse(settings.Global.Theme));

        /* 界面字体：必须紧跟在主题后面、**任何窗口创建之前**。
         * ThemeManager.Apply 会重刷一次字体（主题字典里带着 Font.Ui 的初始值），
         * 但那时 FontManager 还是出厂状态；这里才把用户选的那套字读进来。
         *
         * 为什么不能等到 Host.Start() 之后：托盘菜单在 Host 构造里就建好了，
         * 它按当时的字体做一次测量，晚一步就会先按微软雅黑画出来。 */
        FontManager.Apply(settings.Global.UiFont, settings.Global.UiFontMono);

        /* 界面语言：**必须在这里**（主题之后、密码门之前）——
         * 密码窗、主窗口、托盘菜单都要用当前语言，晚一步就会先闪一下中文。
         * 之后用户在设置里切换时走 Loc.Apply，不需要重启。
         * 本地化内核在独立程序集里，日志出口需要在这里接一次（接不上就静默，
         * 语言包坏了最差也只是显示中文原文，不该影响功能）。 */
        Loc.ErrorSink = CoreLog.Error;
        Loc.Initialize(settings.Global.Language);

        /* ---- 启动密码门：密码不对，软件就不启动 ----
         *
         * 位置是刻意的：在提权重启、数据解锁、主题应用之后，
         * 建 Host（钩子 / 托盘 / 主窗口）之前 —— 校验不过就到此为止，
         * 键盘钩子都不会装，更不会出现"界面拦下来了、热键还能用"的半开状态。
         *
         * 校验真相在数据目录的 startup.json（见 StartupPassword），
         * 与备份密码完全独立：那一个管数据加密，这一个只卡启动。
         * 忘记密码的退路 = 删掉 startup.json（其他设置不受影响）。 */
        if (!StartupPassword.ShouldSkip(e.Args) && StartupPassword.IsSet())
        {
            StartupPassword.MirrorTo(settings.Security);   // 镜像与文件对齐（用户可能手动删过）

            if (!AskStartupPassword(settings))
            {
                CoreLog.Info("启动密码校验未通过 —— 本次启动终止");
                try { CoreLog.Flush(); } catch { }
                SingleInstance.Release();
                Environment.Exit(0);
                return;
            }
            CoreLog.Info("启动密码校验通过");
        }
        else if (!StartupPassword.ShouldSkip(e.Args) && settings.Security.StartupPasswordEnabled)
        {
            /* 设置里记着"已开启启动密码"，但 startup.json 已经不在 / 读不出来了。
             *
             * 这时门其实没关上 —— 用户以为有锁，实际没有。必须留一条明确的日志，
             * 并把设置里的镜像对齐到真实状态（否则设置页会一直显示"已开启"）。 */
            CoreLog.Warn("设置里记着启动密码，但 startup.json 不存在或无法读取 —— 本次启动没有密码门。"
                         + "到「设置 → 启动密码」重新设一次即可恢复。");
            StartupPassword.MirrorTo(settings.Security);
        }

        /* 临时诊断：附加菜单到底有没有画到屏幕上（见 UI/MenuPaintDiag.cs）。
         *
         * ★ 必须在 `Host.Start()` **之前**分流。理由（2026-11-30 实测）：Host.Start()
         * 会拉起钩子宿主、抢注册热键、跟已在跑的实例打交道 —— 诊断进程一起来就把
         * 用户正在用的那份程序的主窗口叫到前台，两边抢前台，于是自己的窗口拿不到激活，
         * 第一下点击被系统拿去"激活窗口"，测出来全是假红。
         * 这边只建一个菜单窗，不碰宿主、不碰钩子。 */
        if (e.Args.Any(a => a.Equals("--menu-diag", StringComparison.OrdinalIgnoreCase) ||
                            a.StartsWith("--menu-diag=", StringComparison.OrdinalIgnoreCase)))
        {
            Dispatcher.BeginInvoke(new Action(UI.MenuPaintDiag.Start),
                DispatcherPriority.ApplicationIdle);
            return;
        }

        /* ---- `--macro-e2e <毫秒>`：真机端到端验证「宏录制」 ----
         *
         * 为什么需要它：宏录制这条链（低级键盘钩子 → HotkeyEngine → MacroRecorder）
         * 以前只有**单元级**断言 —— 给定一串事件能生成 12 步，证明不了真实的
         * `SendInput` 敲出来的 6 颗键（5 2 1 5 2 1）真的**每一下都进了录制器**。
         * 去重把两颗折成一颗、Raw 兜底漏投、钩子静默，这些都只在真机上才现形。
         *
         * 两条硬约束（这也是它和 --selftest 分开的原因）：
         *   ① 它必须**跟着正常启动跑**（钩子、Raw Input、兜底拓扑都照真实来），
         *      只多了一段"录一次宏然后退出"的尾巴，正常启动路径一行都不变；
         *   ② 它会把录到的宏写进 settings.json —— **只允许在重定向的数据目录里跑**。
         *      落在用户真实配置上就是污染（同 `--render` 的教训，见下面
         *      RenderUsesUserDataDir）。非重定向一律拒绝，退出码 3。
         *
         * `--selftest` 走的是更早的分支（那里 `Environment.Exit`），永远到不了这里。 */
        int macroE2EMs = Core.CliFlags.MacroE2EWindowMs(e.Args);

        /* `--macro-e2e=4000` 这种写法是**静默失效**的（精确比较 -> 既不是诊断开关，
         * 也不进下面那个分支）：会被当成一次普通启动，脚本最后只能等到超时。
         * 这种坑必须喊出来，别让人对着"退出码 0 但什么都没录"猜。 */
        if (macroE2EMs == 0 && Core.CliFlags.MacroE2EUsedEqualsForm(e.Args))
        {
            CoreLog.Warn("--macro-e2e 的值不能写成 `--macro-e2e=4000`：带等号时它不会被识别成" +
                         "诊断开关（单实例 / 钩子宿主 / 启动密码门都会回到常态，拓扑不是被验的那条）。" +
                         "请写成 `--macro-e2e 4000`。本次按普通启动处理，不录制。");
        }

        if (macroE2EMs > 0 && !AppPaths.DataDirIsRedirected)
        {
            string refusal =
                "── 宏录制 e2e 已拒绝 ──" + Environment.NewLine +
                "--macro-e2e 会把录到的宏写进 settings.json，落在真实数据目录上就是污染，" + Environment.NewLine +
                "所以只在数据目录被重定向时（INPUTPLUS_DATA）才允许执行（退出码 3）。" + Environment.NewLine +
                "    set INPUTPLUS_DATA=%TEMP%\\InputPlus-e2e" + Environment.NewLine +
                "    InputPlus.exe --tray --macro-e2e 4000" + Environment.NewLine +
                "当前数据目录：" + AppPaths.DataDir;

            /* 三个出口，和 `--render` 被拒绝时保持一致：控制台 / 明文提示文件 / 日志。
             * 不弹 MessageBox —— 这是脚本入口，模态框会把流水线挂死。 */
            try { Console.Out.WriteLine(refusal); } catch (Exception) { }
            try
            {
                string hint = Path.Combine(AppPaths.DataDir, "logs", "macro-e2e-refused.txt");
                string? hintDir = Path.GetDirectoryName(hint);
                if (!string.IsNullOrEmpty(hintDir)) Directory.CreateDirectory(hintDir);
                File.WriteAllText(hint, refusal, System.Text.Encoding.UTF8);
            }
            catch (Exception) { /* 写不了提示文件不影响"拒绝"这个结论 */ }

            CoreLog.Warn("宏录制 e2e 被拒绝：数据目录是用户的真实目录（" + AppPaths.DataDir +
                         "），请设置 INPUTPLUS_DATA 指向隔离目录");
            try { CoreLog.Flush(); } catch (Exception) { }
            Environment.Exit(3);
            return;
        }

        Host = new AppHost(settings, Dispatcher);

        /* --trace 必须**在 Host.Start() 之前**打开。
         *
         * 钩子选的是原生还是托管、鼠标钩子线程的 tid、第一次吞键表下发了什么 ——
         * 全发生在 Start() 里。以前这里是 Start() 之后才开追踪，那几行因此永远
         * 写不进明文 trace；排查"按键没反应 / 鼠标失灵"时最先要看的就是它们。 */
        if (e.Args.Any(a => a.Equals("--trace", StringComparison.OrdinalIgnoreCase)))
        {
            Host.EnableKeyTrace();
        }

        Host.Start();

        /* `--macro-e2e` 的**唯一**启动点：等宿主 / 钩子 / Raw Input 都就位之后再开录
         * （见 RunMacroE2E）。排在 ApplicationIdle，让启动那一串同步工作先跑完 ——
         * 录制窗口一旦开始就在倒计时，脚本要在这段时间里把 6 颗键敲完。
         * 注意这里是**完整正常启动之后的尾巴**，不带这个开关时一行都不执行。 */
        if (macroE2EMs > 0)
        {
            int e2eWindowMs = macroE2EMs;
            Dispatcher.BeginInvoke(new Action(() => RunMacroE2E(e2eWindowMs)),
                DispatcherPriority.ApplicationIdle);
            return;
        }

        /* 实机验收：点附加菜单外面必须收（见 UI/MenuPaintDiag.StartLive）。
         * 必须在 Host.Start() 之后 —— 它要走真实路径 InvokeAction("attachMenu")。 */
        if (e.Args.Any(a => a.Equals("--menu-live-test", StringComparison.OrdinalIgnoreCase)))
        {
            Dispatcher.BeginInvoke(new Action(UI.MenuPaintDiag.StartLive),
                DispatcherPriority.ApplicationIdle);
            return;
        }

        /* 临时诊断：量手势覆盖层的上屏延迟（见 UI/GestureOverlayDiag.cs）。 */
        if (e.Args.Any(a => a.Equals("--gesture-overlay-diag", StringComparison.OrdinalIgnoreCase)))
        {
            var diagHost = Host;
            Dispatcher.BeginInvoke(new Action(() => UI.GestureOverlayDiag.Start(diagHost)),
                DispatcherPriority.ApplicationIdle);
            return;
        }

        /* 文件搜索的索引在这里就叫起来：Start 幂等，真正的扫盘跑在 BelowNormal
         * 后台线程上，不挡启动那几百毫秒。Qbar 第一次搜文件时也会调一次。
         * 失败（数据目录不可写之类）只记一条警告 —— 文件搜索缺席，别的功能照常。 */
        /* 索引层没有界面依赖：缺 ipidx.dll 这种"用户看不见但功能全没了"的情况，
         * 由这里把既有的 Toast 出口挂进去，让它能弹一条一次性提示。 */
        Core.Qbar.QbarIndex.NotifySink ??= Host.Notify;
        /* ★ v1.7.75：开机只"上膛"，**不打开索引**。
         * 索引（两份 ipidx + 写缓冲 + mmap）是常驻内存的大头，而用户开机后
         * 未必马上搜文件 —— 第一次搜索时由 Start()/Search() 按需打开，空闲 15 分钟释放。 */
        try { Core.Qbar.QbarIndex.Arm(); }
        catch (Exception ex) { CoreLog.Warn("文件索引启动失败：" + ex.Message); }

        // 离屏渲染（文档 / 回归用），渲染完直接退出
#if NO_DIAGNOSTICS
        int renderIndex = -1;
#else
        /* `--render-diag` 单独写也要能出图（= `--render` + 诊断）。
         *
         * 早先它只作为"附加开关"存在：单写 `--render-diag` 时 renderIndex 是 -1，
         * 程序会当成普通启动 —— 于是它变成一个**常驻托盘实例**、什么都不输出，
         * 在脚本里看起来就是"渲染卡住了/没反应"。 */
        int renderIndex = Array.FindIndex(e.Args, a =>
            a.Equals("--render", StringComparison.OrdinalIgnoreCase) ||
            a.Equals("--render-diag", StringComparison.OrdinalIgnoreCase));
#endif
        if (renderIndex >= 0)
        {
#if !NO_DIAGNOSTICS
            /* ★ v1.9.13：**`--render` 不许落在用户的真实数据目录上**。
             *
             * 为什么必须硬挡而不是"注意一下"：`--render` 走的是完整正常启动路径 ——
             * 读配置、Normalize、必要时把 `settings.json.bak` 重写一遍，再退出。
             * 2026-12-12 我用已安装的二进制出图时忘了设 INPUTPLUS_DATA，就真的把
             * 用户数据目录里的 `settings.json.bak` 重写了一次（settings.json 本身没变，
             * 但那是运气，不是设计）。出图是**工具行为**，工具误伤用户数据不该靠自觉。
             *
             * 判据用**解析后的绝对路径比较**，不是字符串比对：INPUTPLUS_DATA 写相对路径、
             * 大小写不同、末尾多一个 `\`，字符串比对都会漏；Path.GetFullPath +
             * TrimEndingDirectorySeparator 之后才是同一个东西。
             * 另外"根本没设 INPUTPLUS_DATA"也一律拒绝（那是默认落到 exe 旁边，
             * 或者软件目录不可写时回落到 %LocalAppData%，两种都是用户真实数据）。 */
            static bool RenderUsesUserDataDir()
            {
                string real;
                try
                {
                    real = Path.TrimEndingDirectorySeparator(Path.GetFullPath(AppPaths.DataDir));
                }
                catch (Exception)
                {
                    return true;   /* 路径都解析不了：按最坏情况处理，宁可拒绝出图 */
                }

                string? exeDir = Path.GetDirectoryName(Environment.ProcessPath ?? "");
                if (!string.IsNullOrEmpty(exeDir))
                {
                    try
                    {
                        string beside = Path.TrimEndingDirectorySeparator(
                            Path.GetFullPath(Path.Combine(exeDir, AppPaths.DataFolderName)));
                        if (string.Equals(real, beside, StringComparison.OrdinalIgnoreCase)) return true;
                    }
                    catch (Exception) { /* 下面那条 DataDirIsRedirected 兜住 */ }
                }

                /* 没被 INPUTPLUS_DATA / --selftest 重定向 = 用的就是用户那一份。 */
                return !AppPaths.DataDirIsRedirected;
            }

            if (RenderUsesUserDataDir())
            {
                string message =
                    "── 离屏渲染已拒绝 ──" + Environment.NewLine +
                    "--render 会走完整启动路径（读配置、必要时重写 settings.json.bak），" + Environment.NewLine +
                    "落在真实数据目录上会改动用户数据，所以这里直接退出（EXIT=2）。" + Environment.NewLine +
                    "请先指一个隔离目录再跑：" + Environment.NewLine +
                    "    set INPUTPLUS_DATA=%TEMP%\\InputPlus-render" + Environment.NewLine +
                    "    InputPlus.exe --render <输出目录>" + Environment.NewLine +
                    "当前数据目录：" + AppPaths.DataDir;

                /* 「打印提示」要三种场景都看得见，所以给三个出口：
                 *   ① 控制台（从 cmd / bash 启动时）—— WinExe 不一定挂着控制台，
                 *      而且控制台编码未必对，所以它只是"顺带"；
                 *   ② 数据目录 logs\render-refused.txt —— 明文，最可靠的一份；
                 *      （CoreLog 那份是加密的，用户在记事本里 grep 不到中文）
                 *   ③ 日志一条 Warn —— 给排查的人留时间线。
                 * 不弹 MessageBox：`--render` 是脚本入口，弹一个模态框会把流水线挂死。 */
                try { Console.Out.WriteLine(message); } catch (Exception) { }

                try
                {
                    string hintPath = CliOutput.ReportPath("render-refused.txt");
                    string? dir = Path.GetDirectoryName(hintPath);
                    if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
                    File.WriteAllText(hintPath, message + Environment.NewLine + "提示文件：" + hintPath);
                }
                catch (Exception) { /* 写不了就只剩日志，不影响"拒绝"这个结论 */ }

                CoreLog.Warn("离屏渲染被拒绝：数据目录是用户的真实目录（" + AppPaths.DataDir +
                             "），请设置 INPUTPLUS_DATA 指向隔离目录");
                Environment.Exit(2);
                return;
            }

            // --render-diag 额外输出输入框布局诊断，用于排查文字被裁切
            RenderTools.DiagnosticsRequested =
                e.Args.Any(a => a.Equals("--render-diag", StringComparison.OrdinalIgnoreCase));
            string outDir = renderIndex + 1 < e.Args.Length
                            && !e.Args[renderIndex + 1].StartsWith("--", StringComparison.Ordinal)
                ? e.Args[renderIndex + 1]
                : Path.Combine(AppPaths.DataDir, "render");
            int renderCode;
            try
            {
                renderCode = RenderTools.Run(Host, outDir);
            }
            catch (Exception ex)
            {
                CoreLog.Error("离屏渲染异常", ex);
                renderCode = 2;
            }
            Environment.Exit(renderCode);
#else
            Environment.Exit(3);
#endif
            return;
        }

        bool startHidden = e.Args.Any(a => a.Equals("--tray", StringComparison.OrdinalIgnoreCase));
        string? page = ParsePageArg(e.Args);
        bool justUpdated = e.Args.Any(a => a.Equals("--updated", StringComparison.OrdinalIgnoreCase));

        // 诊断：--trace 会把钩子收到的每个按键写进日志，用于排查“按键没反应”
        if (e.Args.Any(a => a.Equals("--trace", StringComparison.OrdinalIgnoreCase)))
        {
            Host.EnableKeyTrace();
            CoreLog.Info("已开启按键追踪（--trace）");
        }

        // 清理上次更新留下的 .old-*.exe
        UpdateService.CleanupLeftovers();

        if (e.Args.Any(a => a.Equals("--qbar", StringComparison.OrdinalIgnoreCase)))
        {
            Host.ShowQbar(e.Args.FirstOrDefault(x => x.StartsWith("--text="))?["--text=".Length..]);
        }
        else if (page != null)
        {
            Host.ShowMainWindow(page);
        }
        else if (!startHidden && (settings.Global.OpenWindowOnStartup || !settings.Global.OnboardingDone))
        {
            Host.ShowMainWindow();
        }
        else if (!settings.Global.ShowTrayIcon)
        {
            Host.ShowMainWindow();
        }

        if (justUpdated)
        {
            // “已更新到 x.x.x”只在用户没关掉提示时才弹。
            // 开机自启场景下每次更新都弹一次通知很烦，所以把它做成可选项。
            if (settings.Global.ShowUpdateToast)
                Host.Notify(Loc.F("已更新到 {0}", UpdateService.CurrentVersion));
            else
                CoreLog.Info($"已更新到 {UpdateService.CurrentVersion}（提示已在设置中关闭）");
        }

        /* F04：启动成功点 —— Host 已 Start、主窗已按分支显示之后。
         *
         * 有 pending 标记才动作：删标记 + 清掉 .old-* / .bad-* / .new（回滚的唯一源，所以只能
         * 到这里才删）。没有标记时这一步什么都不做（常态）。
         * rolledBackFrom != null = 这是"自动回滚之后重新起来的那一版" → 如实告诉用户
         * "上次更新未成功，已回滚到 X"，别让他以为更新成功了。 */
        try
        {
            bool confirmed = UpdateService.ConfirmHealthyStart();
            if (confirmed && rolledBackFrom != null)
            {
                if (settings.Global.ShowUpdateToast)
                    Host.Notify(Loc.F("上次更新未成功，已回滚到 {0}", UpdateService.CurrentVersion));
                else
                    CoreLog.Info($"上次更新未成功，已回滚到 {UpdateService.CurrentVersion}（提示已在设置中关闭）");
            }
        }
        catch (Exception ex) { CoreLog.Swallow(ex, "更新健康确认"); }

        // 自动更新：延迟几秒再检查，避免和首屏抢资源
        Host.ScheduleUpdateCheck();

        // 启动同步：延后 4 秒，等界面和钩子都就绪再联网。
        // 同步本身在后台线程跑，不阻塞界面。
        Host.ScheduleStartupSync();

        // 自动备份：与"启动/退出同步"独立，两个开关可以同时开着互不干扰。
        Host.RestartAutoBackupTimer();
    }

    /// <summary>
    /// `--macro-e2e &lt;毫秒&gt;` 的执行体：在**已经正常启动**的程序里录一次宏，
    /// 把结果写进设置并退出。由 <see cref="OnStartup"/> 在 `Host.Start()` 之后调度。
    ///
    /// 为什么要"跟着正常启动跑"而不是像 `--selftest` 那样自建一套：
    /// 这条链要证明的是**真实输入链**（钩子 → 引擎 → 录制器，外加 Raw Input 兜底），
    /// 自建环境下钩子/兜底的拓扑和用户机器上不是同一个东西，测出来不算证据。
    ///
    /// 时序（与 `tools/e2e_macro_record.py` 的约定，改这里必须同步改那边）：
    /// <list type="number">
    ///   <item>写 `logs\macro-e2e.txt` 的一行 `start`，脚本轮询到这个标记才开始敲键
    ///         —— 用固定 sleep 等"录制真的开始了"在同机器上迟早会飘；</item>
    ///   <item>等 <paramref name="windowMs"/>（`await Task.Delay`，不挡界面线程 ——
    ///         挡了钩子回调就进不来，等于自己把被测链路掐断）；</item>
    ///   <item>停止录制 → 把宏写进 `Settings.Macros`（同名先删再加，连跑三次不会叠成三条）→ 立刻落盘；</item>
    ///   <item>写 `done evt=.. down=.. up=..` 与日志行 `[macro-e2e] 完成 evt=.. down=.. up=..`，
    ///         然后 `Environment.Exit(0)`。</item>
    /// </list>
    ///
    /// ★ 两个坑：
    ///   · `Environment.Exit` **不会**走 `OnExit`，所以设置和日志必须在这里自己刷；
    ///   · `AppHost.SaveSettings()` 是 400ms 防抖 + 后台写线程，只调它不调
    ///     `FlushSettings()`，进程退出时那条宏**还没落盘**，脚本读 settings.json 会扑空。
    ///
    /// 为什么结果要另写一份明文 txt：`logs\app.log` 是密文（CLP2: 记录），
    /// 外部脚本读不了。这份明文只含计数（不含任何用户内容），是脚本唯一的读取面；
    /// 日志那两行仍然照写，供人排查。
    /// </summary>
    /// <param name="windowMs">录制窗口（毫秒），由 <see cref="Core.CliFlags.MacroE2EWindowMs"/> 解析。</param>
    private static async void RunMacroE2E(int windowMs)
    {
        const string MarkerName = "macro-e2e.txt";
        const string MacroName = "e2e-macro";

        var host = Host;
        string marker = Path.Combine(AppPaths.DataDir, "logs", MarkerName);

        /* 明文标记文件：脚本靠它判"录制真的开始了"和"结果是多少"。
         * 写失败只 Warn，不影响录制本身（脚本那边会按超时处理）。 */
        void Mark(string line)
        {
            try
            {
                string? dir = Path.GetDirectoryName(marker);
                if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
                File.AppendAllText(marker, line + Environment.NewLine,
                    new System.Text.UTF8Encoding(false));
            }
            catch (Exception ex) { CoreLog.Warn("写 " + MarkerName + " 失败：" + ex.Message); }
        }

        try
        {
            try { File.Delete(marker); } catch (Exception) { /* 上一轮的文件删不掉就覆盖写，不影响判定 */ }

            var rec = new Core.Macro.MacroRecorder();

            /* 顺序按 AppHost/MacrosView 的真实用法来：先把录制器挂到引擎
             * （`Engine.MacroRecorder`），再 Start —— 反了的话这几毫秒里到达的
             * 按键会因为 `IsRecording == false` 被 `Record` 直接丢掉。 */
            host.SetMacroRecorder(rec);
            rec.Start();

            Mark($"start window={windowMs}");
            CoreLog.Info($"[macro-e2e] 开始录制，窗口 {windowMs}ms");

            await Task.Delay(windowMs);

            /* 先摘录制器再 Stop：Stop 只做"生成宏"，摘挂到引擎这一步由宿主负责
             * （它还要顺带把钩子宿主的 SUSPEND 复位、补做挂起的重装）。 */
            host.SetMacroRecorder(null);
            var macro = rec.Stop(MacroName);

            int down = macro.Steps.Count(s => s.Kind == "keyDown");
            int up = macro.Steps.Count(s => s.Kind == "keyUp");
            int evt = rec.EventCount;   // == down + up（录制器只产这两种事件）

            /* 同名先删再加：`--repeat 3` 连跑三次时，每一次都是**新**的隔离目录，
             * 但同一个人手动跑两次同一个目录时不该在列表里堆出三条同名宏。 */
            host.Settings.Macros.RemoveAll(m =>
                string.Equals(m.Name, MacroName, StringComparison.Ordinal));
            host.Settings.Macros.Add(macro);

            host.SaveSettings();
            host.FlushSettings();   // 防抖 + 后台写线程：退出前必须刷，否则宏没落盘

            Mark($"done evt={evt} down={down} up={up}" +
                 $" hook={rec.HookEventCount} raw={rec.RawEventCount}" +
                 $" dedup={rec.DedupSkippedCount} probe={rec.SelfTestDroppedCount}");
            CoreLog.Info($"[macro-e2e] 完成 evt={evt} down={down} up={up}");
            CoreLog.Info($"[macro-e2e] 分类 hook={rec.HookEventCount} raw={rec.RawEventCount}" +
                         $" dedup={rec.DedupSkippedCount} probe={rec.SelfTestDroppedCount}");
            try { CoreLog.Flush(); } catch (Exception) { /* 刷不出去也不该挡退出 */ }

            Environment.Exit(0);
        }
        catch (Exception ex)
        {
            CoreLog.Error("[macro-e2e] 执行失败", ex);
            Mark("error " + ex.GetType().Name + ": " + ex.Message);
            try { CoreLog.Flush(); } catch (Exception) { }
            Environment.Exit(4);
        }
    }

    /// <summary>
    /// 弹启动密码窗，返回用户是否给出了正确密码。
    ///
    /// 打不开窗口时返回 false（不许进）：宁可这次进不去，
    /// 也不能把"弹窗失败"当成"没有密码"悄悄放行。
    /// </summary>
    private static bool AskStartupPassword(AppSettings settings)
    {
        try
        {
            var dlg = new UI.Windows.StartupPasswordWindow(
                p => Core.Settings.StartupPassword.Verify(p),
                "启动密码",
                "这个软件已设置启动密码，请输入密码进入主界面。\n\n" +
                "启动密码与备份密码相互独立：这一个只决定谁能打开本软件，" +
                "改了它也不会影响备份与数据加密。",
                "进入", "退出");
            dlg.ShowDialog();
            return dlg.Passed;
        }
        catch (Exception ex)
        {
            CoreLog.Error("启动密码窗口打开失败", ex);
            return false;
        }
    }

    /// <summary>支持 --page=keys 这样的参数，直接打开某个页面（也方便做截图验收）。</summary>
    private static string? ParsePageArg(string[] args)
    {
        foreach (var a in args)
        {
            if (a.StartsWith("--page=", StringComparison.OrdinalIgnoreCase))
                return a["--page=".Length..].Trim().ToLowerInvariant();
        }
        return null;
    }

    /// <summary>
    /// 已经设过备份密码、但本地还没加密 → 自动迁移成密文。
    ///
    /// 只做一次：迁移后 vault.json 存在，<see cref="DataVault.IsEnabled"/> 为 true，
    /// 后续启动直接跳过。
    /// </summary>
    private static void MigrateVaultIfPasswordSet(AppSettings settings)
    {
        try
        {
            if (DataVault.IsEnabled) return;

            string pass = settings.Sync.BackupPassword ?? "";
            if (string.IsNullOrWhiteSpace(pass)) return;

            DataVault.Enable(pass);
            /* 写不进去就把密钥退回去：Enable 已经换了 vault.json，
             * 此时磁盘上还是旧密文 —— 不回滚等于两个密码都打不开。 */
            if (!SettingsStore.Save(settings))
            {
                DataVault.RollbackKeyChange();
                CoreLog.Error("[加密] 自动加密时设置写盘失败，已回滚到明文（下次启动会再试）");
                return;
            }
            DataVault.CommitKeyChange();
            CoreLog.Info("[加密] 检测到已有备份密码，已自动把本地数据转为密文");
        }
        catch (Exception ex)
        {
            CoreLog.Error("自动启用本地加密失败", ex);
        }
    }

    /// <summary>
    /// 确保加密的本地数据已解锁（只在启用加密时有意义）。
    ///
    /// 顺序：DPAPI 缓存 → 密码输入框 → 放弃（只读保护）。
    /// 自检模式不走弹窗，否则跑 `--selftest` 会卡在对话框上。
    /// </summary>
    private static void EnsureVaultUnlocked()
    {
        if (!DataVault.IsEnabled || DataVault.IsUnlocked) return;

        // 日常路径：Windows 凭据缓存的密钥，不用输密码
        if (DataVault.TryUnlockCached()) return;

        if (Environment.GetCommandLineArgs()
            .Any(a => a.Equals("--selftest", StringComparison.OrdinalIgnoreCase)))
        {
            CoreLog.Warn("自检模式：跳过密码输入，设置以默认值运行");
            return;
        }

        try
        {
            var dlg = new UI.Windows.PasswordPromptWindow();
            if (dlg.ShowDialog() == true) return;
            CoreLog.Warn("用户未解锁本地数据 —— 进入只读保护，不会覆盖原文件");
        }
        catch (Exception ex)
        {
            CoreLog.Error("解锁窗口打开失败", ex);
        }
    }

    private void OnUnhandled(object? sender, DispatcherUnhandledExceptionEventArgs e)
    {
        CoreLog.Error("界面线程异常", e.Exception);
        e.Handled = true;
        Host?.Notify("出错了：" + e.Exception.Message);
    }

    /// <summary>
    /// 单实例互斥体要等多久才判定"真的已有实例在跑"。
    ///
    /// **为什么需要一个"交接预算"**：本程序的自动重启（钩子自愈 / 切换提权）是
    /// "旧进程拉起新进程 → 旧进程退出"。旧进程的退出链上挂着网盘同步、Rust 索引、
    /// UIA/COM 收尾，实测要 4~7 秒；而新进程几乎是同一步就启动、立刻去抢单实例互斥体。
    /// 用默认的 1.2 秒去等，必然判成"已有实例在运行"→ 新进程自己退掉，
    /// 紧接着旧进程也退完 —— **两个都没了**，用户看到的就是"软件莫名其妙自己关了"
    /// （2026-11-30 14:05 现场：新进程 14:05:17 退出，旧进程 14:05:21 才退完）。
    ///
    /// 判据不能只看 `--elevated`：借用 explorer 降权启动时 **explorer 不转发参数**
    /// （它会把多出来的参数当第二个路径去打开），所以新进程命令行里什么都没有。
    /// 真正可靠的证据是"交接标记"：旧进程拉起新进程之前一定会写
    /// `restart-medium.once`，这个文件就是"我是被交接出来的"的凭据。
    /// 普通双击启动时它不存在（或早已过期），所以不会白等 20 秒。
    ///
    /// ★ 2026-11-30：这里**删掉了 `hook-self-restart.txt` 那条判据**。
    /// 那个标记由"钩子自愈自动重启"写入，而那条重启路径已经整体停用
    /// （见 AppHost.RestartSelfForHookRecovery）。留着它的唯一效果是：
    /// 数据目录里只要还躺着一份 1 分钟内的旧文件，用户下一次**正常双击**
    /// 就会被判成"交接出来的"，在单实例互斥体上空等 20 秒 ——
    /// 表现是"双击图标没反应，过半天才出来"。
    /// </summary>
    private static int HandoverWaitMs(string[] args)
    {
        const int Normal = 1200;
        const int Handover = 20000;

        if (args.Any(a => a.Equals("--elevated", StringComparison.OrdinalIgnoreCase)
                          || a.Equals("--updated", StringComparison.OrdinalIgnoreCase)))
            return Handover;

        try
        {
            string marker = Core.ElevationHelper.MediumRestartMarkerPath;
            if (System.IO.File.Exists(marker)
                && DateTime.Now - System.IO.File.GetLastWriteTime(marker) < TimeSpan.FromMinutes(2))
                return Handover;
        }
        catch { /* 读不到标记就按普通启动处理，最多多等 1.2 秒 */ }

        return Normal;
    }

    protected override void OnExit(ExitEventArgs e)
    {
        /* 阶段日志：退出卡死时（2026-11-26 的现场：托盘点了退出，进程挂成
         * 无窗口 / 0 CPU / 单线程等待），光看 crash-context 是猜不出停在哪一段的。
         * 这些行是给下一次排查用的证据，不是噪声。 */
        CoreLog.Info("[退出] OnExit 进入");

        // 退出同步必须放在 Dispose 之前：那之后钩子和设置都拆了。
        // SyncOnExit 内部有 8 秒硬上限，网盘不通也不会卡住关软件。
        try
        {
            var r = Host?.RunExitSync();
            if (r is { Ok: false })
                CoreLog.Warn("退出同步未完成：" + r.Message);
        }
        catch (Exception ex) { CoreLog.Warn("退出同步异常：" + ex.Message); }
        CoreLog.Info("[退出] 同步阶段完成");

        /* 退出前补发所有抬起：绝不给系统留下"按着的键/鼠标键"。
         * 放在 Dispose 之前 —— Dispose 会把钩子和引擎一起拆掉。 */
        try { InputPlus.Core.Input.InputSafety.ReleaseAll(); } catch { }
        CoreLog.Info("[退出] 按键抬起已补发");

        /* "片段展开由 Qbar 接管"那道闸门也要复位：它是一个进程级静态计数，
         * 万一某次关闭路径漏了 Exit（异常、窗口被渲染线程拆掉），
         * 退出前不归零的话，下一次启动虽然是从零开始，但**同一次会话里**
         * 重开窗口会叠到 2 层、Hide 只退一层 —— 闸门就永远关不上了。 */
        try { InputPlus.Core.Input.SnippetScope.Reset(); } catch { }

        /* 索引线程是后台线程，让它自己收尾更干净：把已经扫到的部分落盘，
         * 下次启动就不用从头来。给不了时间也无所谓 —— 下次自己重建。 */
        try { Core.Qbar.QbarIndex.Stop(); } catch { }
        CoreLog.Info("[退出] 索引已停");

        try { Host?.Dispose(); } catch { }   /* 预期内：清理动作，失败无副作用 */
        CoreLog.Info("[退出] AppHost 已 Dispose");

        /* 收尾：把防抖中的设置落盘、把日志缓冲刷出去。
         * 顺序放在 Dispose 之后 —— Dispose 里可能还会写日志。 */
        try { SettingsStore.FlushPending(); } catch (Exception ex) { CoreLog.Warn("退出前保存设置失败：" + ex.Message); }
        /* 标记"这次是正常退出" —— 必须放在**最后**：
         * 退出同步最多可能卡 8 秒，用户在这期间强制结束进程的话，
         * 那就是一次异常退出，不该被提前写下的"正常"标记掩盖。 */
        try { Core.Health.CrashGuard.MarkCleanExit(Core.AppPaths.DataDir); } catch { }
        CoreLog.Info("[退出] 设置已落盘、干净退出标记已写");

        try { CoreLog.Flush(); CoreLog.Shutdown(); } catch { }   /* 预期内：清理动作，失败无副作用 */

        /* 以前这里裸调：它一抛，OnExit 剩下的部分（含 base.OnExit）全都不执行，
         * 进程就停在一个半拆状态。释放失败没什么后果 —— 进程马上就没了，
         * 系统会回收命名对象。 */
        try { SingleInstance.Release(); } catch (Exception ex) { CoreLog.Warn("[退出] 释放单实例失败：" + ex.Message); }

        base.OnExit(e);
    }
}

