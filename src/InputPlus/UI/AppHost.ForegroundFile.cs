using System;
using System.Threading.Tasks;
using System.Windows;
using InputPlus.Core;
using InputPlus.Core.Interop;
using InputPlus.Core.Localization;
using InputPlus.Core.Settings;
using InputPlus.Core.Windows;

namespace InputPlus.UI;

/// <summary>
/// 附加菜单顶部的两个入口（v1.5.1）：**收藏当前文件** 与 **打开文件所在位置**。
///
/// 分工：
///   · 识别与"打开"都在后台（<see cref="ForegroundFiles"/> / <see cref="WindowService"/>）；
///   · 只有落库、弹对话框、提示这些必须碰界面的事切回界面线程；
///   · Core 那边（ActionContext）只发"用户点了"这一个信号，不留任何界面依赖。
///
/// 为什么失败时**不静默**：用户明明白白点了一下按钮。什么都不发生的话，
/// 他会以为是功能坏了；所以识别失败一律给一句人话，并给出下一步
/// （收藏 → 手动选文件；打开位置 → 打开这个程序所在的目录）。
///
/// ── v1.7.39：界面线程一步都不许占 ─────────────────────────────
///
/// 现场（2026-11-30）：附加菜单里点「打开文件所在位置」之后，`app.log` 停在
/// `动作：attachMenu` 一行，`%TEMP%\inputplus-favorite.log` 连 `reveal:` 都没写出来 ——
/// 也就是说**决定还没做出来就卡住了**，紧接着整个软件不响应、鼠标左右键点哪都没反应。
///
/// 老代码在这条路径上有两件不该在界面线程上做的事：
///   ① `AnchorCanHoldFile()`：取进程名要 `OpenProcess` + `QueryFullProcessImageName`；
///   ② `ForegroundFiles.GetOrRefreshAsync()`：要抢一把和"后台扫描"共用的锁，
///      而扫描那半边在锁里做 `File.Exists`（网络盘掉线 = 十几秒起）。
/// 任何一件慢下来，卡的都不是"这一个按钮"，而是整个界面线程 —— 菜单窗口画不出来、
/// 也收不掉，用户看到的当然就是"卡住了、鼠标也没反应"。
///
/// 现在这里只有两件事在界面线程上做：**抄下锚点句柄**（无锁）+ **派一个后台任务**。
/// 其余（进程名、类名、扫描、路径探测、启动资源管理器）全在后台线程，
/// 界面线程再也不会被这条链路拖住。
/// </summary>
public sealed partial class AppHost
{
    /// <summary>
    /// 「收藏当前文件」：识别 → 落库 → 提示。
    ///
    /// 连续点两下只会跑一次识别（<see cref="ForegroundFiles.GetOrRefreshAsync(IntPtr,int,System.Threading.CancellationToken)"/> 里
    /// 800ms 缓存 + 单飞），第二下直接命中同一份结果。
    /// </summary>
    public void BeginFavoriteForegroundFile()
    {
        /* 锚点在**调用线程**上抄走就够（无锁读），进程名/类名这类跨进程查询
         * 全部留给后台 —— 见类注释里的 2026-11-30 现场。 */
        IntPtr anchor;
        int anchorPid;
        try { ForegroundFiles.TryGetAnchor(out anchor, out anchorPid); }
        catch (Exception ex)
        {
            CoreLog.Swallow(ex, "收藏当前文件：取锚点");
            Notify(Loc.T("这里没有正在打开的文件"));
            return;
        }

        if (anchor == IntPtr.Zero)
        {
            Notify(Loc.T("这里没有正在打开的文件"));
            return;
        }

        _ = Task.Run(() => FavoriteForegroundFileCore(anchor, anchorPid));
    }

    /// <summary>收藏那条链的后台主体。所有会碰盘/碰别人进程的事都在这里。</summary>
    private void FavoriteForegroundFileCore(IntPtr anchor, int anchorPid)
    {
        /* 桌面 / 资源管理器 / 任务栏：这不是"某个程序打开了文件"。
         * 星标那条路不受影响（它收藏的是文件夹/桌面本身），这里只挡"收藏当前文件"。 */
        if (!CanHoldFile(anchor))
        {
            FavoriteTrace.Write($"favorite: 拒绝（锚点不是可能开着文件的窗口）anchor=0x{anchor.ToInt64():X}");
            _ = _dispatcher.BeginInvoke(new Action(() => Notify(Loc.T("这里没有正在打开的文件"))));
            return;
        }

        Task<ForegroundFileResult> pending;
        try { pending = ForegroundFiles.GetOrRefreshAsync(anchor, anchorPid); }
        catch (Exception ex)
        {
            CoreLog.Error("收藏当前文件：无法发起识别", ex);
            _ = _dispatcher.BeginInvoke(new Action(() => Notify(Loc.T("没找到它打开的文件，请手动选一个"))));
            return;
        }

        _ = Task.Run(async () =>
        {
            ForegroundFileResult result;
            try
            {
                result = await pending.ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                CoreLog.Error("收藏当前文件：识别失败", ex);
                _ = _dispatcher.BeginInvoke(new Action(() => Notify(Loc.T("没找到它打开的文件，请手动选一个"))));
                return;
            }

            if (result.File is { } file)
            {
                _ = _dispatcher.BeginInvoke(new Action(() =>
                {
                    try { FavoriteForegroundFile(file); }
                    catch (Exception ex)
                    {
                        CoreLog.Error("收藏当前文件：落库失败", ex);
                        NotifyTranslated(UiText.FailLine(UiText.FailedAt(Loc.T("收藏当前文件"), ex.Message, DateTime.Now)));
                    }
                }));
                return;
            }

            /* 识别不到：先给一句人话，紧接着**直接弹文件对话框**。
             * 不做"再点一次试试"这种空提示 —— 用户已经点过一次了。 */
            _ = _dispatcher.BeginInvoke(new Action(() =>
            {
                try
                {
                    Notify(Loc.T("没找到它打开的文件，请手动选一个"));
                    PickFileAndFavorite();
                }
                catch (Exception ex)
                {
                    CoreLog.Error("收藏当前文件：手动选择失败", ex);
                    NotifyTranslated(UiText.FailLine(UiText.FailedAt(Loc.T("收藏当前文件"), ex.Message, DateTime.Now)));
                }
            }));
        });
    }

    /// <summary>
    /// 「打开文件所在位置」：识别 → 资源管理器里打开父目录并选中（设置里可改成只开目录）。
    ///
    /// 5 秒没返回就给「网络位置无响应」—— 网络路径离线时 explorer 会同步阻塞几秒，
    /// 那几秒里界面绝不能跟着停。
    ///
    /// **v1.7.9 起有第二层**：认不出文件（微信、Electron、浏览器这类程序手里根本没有
    /// 用户文件的句柄）时，退一步打开**这个程序自己的 exe 所在文件夹** ——
    /// 用户点的是"我在看的这个东西在哪儿"，那就至少把他带到这个程序跟前。
    /// 只在"确实没认出文件"时才会走到这一层，认出来了还是原来的行为（选中那个文件）。
    /// </summary>
    public void BeginRevealForegroundFile()
    {
        /* ★ 这个函数跑在**界面线程**上（菜单点击 → InvokeAction → 动作）。
         * 所以它只做三件事：抄锚点、记一行 trace、派后台任务。
         * 任何"可能要等"的东西都不许出现在这三步里。 */
        IntPtr anchor;
        int anchorPid;
        bool anchored;
        try
        {
            anchored = ForegroundFiles.TryGetAnchor(out anchor, out anchorPid);
            if (!anchored) anchor = NativeMethods.GetForegroundWindow();
        }
        catch (Exception ex)
        {
            CoreLog.Swallow(ex, "打开位置：取锚点");
            anchor = IntPtr.Zero;
            anchorPid = 0;
        }

        if (anchor == IntPtr.Zero)
        {
            Notify(Loc.T("这里没有正在打开的文件"));
            return;
        }

        bool folderOnly = FileLocationMode.IsOpenFolderOnly(Settings.OpenFileLocationMode);

        /* 界面线程上只留这一条排队日志（CoreLog 是入队，不碰磁盘）。 */
        CoreLog.Info($"[打开位置] 点击：锚点=0x{anchor.ToInt64():X} 只开目录={folderOnly}");

        _ = Task.Run(() => RevealForegroundCore(anchor, anchorPid, folderOnly));
    }

    /// <summary>「打开位置」的后台主体：识别 → 决策 → 交给 <see cref="WindowService"/>。</summary>
    private void RevealForegroundCore(IntPtr anchor, int anchorPid, bool folderOnly)
    {
        if (!CanHoldFile(anchor))
        {
            FavoriteTrace.Write($"reveal: 拒绝（锚点不是可能开着文件的窗口）anchor=0x{anchor.ToInt64():X} " +
                                $"proc={ForegroundWatcher.ProcessNameOf(anchor)} class={WindowService.ClassNameOf(anchor)}");
            _ = _dispatcher.BeginInvoke(new Action(() => Notify(Loc.T("这里没有正在打开的文件"))));
            return;
        }

        string anchorProc = ForegroundWatcher.ProcessNameOf(anchor);

        Task<ForegroundFileResult> pending;
        try { pending = ForegroundFiles.GetOrRefreshAsync(anchor, anchorPid); }
        catch (Exception ex)
        {
            CoreLog.Error("打开位置：无法发起识别", ex);
            pending = Task.FromResult(ForegroundFileResult.Fail(ForegroundFileOutcome.NoCandidate, ex.Message));
        }

        _ = Task.Run(async () =>
        {
            ForegroundFileResult result;
            try
            {
                /* 识别本身有预算（ForegroundFileProbe 内部 ~1s）。这里再加一道硬上限：
                 * 识别再怎么卡，也不能让"点了没反应"变成"点了等一分钟"。 */
                Task finishedScan = await Task.WhenAny(pending, Task.Delay(2500)).ConfigureAwait(false);
                if (!ReferenceEquals(finishedScan, pending))
                {
                    FavoriteTrace.Write("reveal: 识别超时（2.5 秒），按没认出文件处理");
                    result = ForegroundFileResult.Fail(ForegroundFileOutcome.Timeout, "识别超时");
                }
                else
                {
                    result = await pending.ConfigureAwait(false);
                }
            }
            catch (Exception ex)
            {
                CoreLog.Error("打开位置：识别失败", ex);
                result = ForegroundFileResult.Fail(ForegroundFileOutcome.NoCandidate, ex.Message);
            }

            string target;
            bool targetFolderOnly;
            bool fellBack = false;

            /* 决策本身是纯函数（Core/Windows/RevealFallback.cs）：认出文件 → 定位文件；
             * 没认出 → 退一步打开这个程序自己的 exe 目录；桌面/资源管理器 → 什么都不做。
             * 放在这里只是为了拿得到 anchorProc / anchorPid 这几个现场事实。 */
            RevealFallbackPlan plan = RevealFallbackPlan.Decide(result, anchorPid, anchorProc, folderOnly);
            switch (plan.Kind)
            {
                case RevealFallbackKind.None:
                    FavoriteTrace.Write($"reveal: 不给结论（{plan.Why}）→ 只提示");
                    _ = _dispatcher.BeginInvoke(new Action(() => Notify(Loc.T("这里没有正在打开的文件"))));
                    return;

                case RevealFallbackKind.HostExe:
                    target = plan.Path;
                    /* 给的是**exe**：folderOnly 必须 false —— 那样资源管理器才会把 exe 选中。
                     * v1.7.9 一开始给的是目录，窗口开出来谁也没选中，用户说"只做了一半"。 */
                    targetFolderOnly = plan.FolderOnly;
                    fellBack = true;
                    FavoriteTrace.Write($"reveal: {plan.Why} → {plan.Path}");
                    break;

                default:
                    target = plan.Path;
                    targetFolderOnly = plan.FolderOnly;
                    FavoriteTrace.Write($"reveal: {plan.Why} → {plan.Path}");
                    break;
            }

            Task<WindowService.RevealOutcome> reveal = Task.Run(
                () => WindowService.RevealInForeground(target, targetFolderOnly));

            Task finished = await Task.WhenAny(reveal, Task.Delay(5000)).ConfigureAwait(false);
            if (!ReferenceEquals(finished, reveal))
            {
                _ = _dispatcher.BeginInvoke(new Action(() =>
                    Notify(Loc.T("网络位置无响应，稍后再试"))));
                CoreLog.Warn($"[打开位置] 5 秒没返回：{target}");
                return;
            }

            WindowService.RevealOutcome outcome;
            try { outcome = await reveal.ConfigureAwait(false); }
            catch (Exception ex)
            {
                CoreLog.Error("打开位置：失败", ex);
                _ = _dispatcher.BeginInvoke(new Action(() =>
                    NotifyTranslated(UiText.FailLine(UiText.FailedAt(Loc.T("打开文件所在位置"), ex.Message, DateTime.Now)))));
                return;
            }

            /* 成功的常规情形**不弹提示**：资源管理器已经跳到用户面前了，那就是反馈。
             * 只有"退了一步"和"彻底不行"才需要说话。 */
            if (!outcome.Launched)
            {
                _ = _dispatcher.BeginInvoke(new Action(() =>
                {
                    Notify(outcome.Reachable
                        ? Loc.T("没能在资源管理器里定位它，可以直接打开上级目录")
                        : Loc.T("所在位置无法访问"));
                    if (outcome.Reachable && outcome.Folder.Length > 0)
                    {
                        Task.Run(() => WindowService.RevealInForeground(outcome.Folder, openFolderOnly: true));
                    }
                }));
                return;
            }

            if (!fellBack && result.File is { FromCache: true })
            {
                _ = _dispatcher.BeginInvoke(new Action(() =>
                    Notify(Loc.T("这是 WPS 云文档的本地缓存副本，原文件不在本机"))));
            }

            FavoriteTrace.Write($"reveal: 通道={outcome.Channel} 结果={(outcome.Launched ? "OK" : "失败 " + outcome.Why)} " +
                                $"目录={outcome.Folder} 上溯={outcome.WentUp} 退路={fellBack}");

            if (outcome.WentUp)
            {
                _ = _dispatcher.BeginInvoke(new Action(() =>
                    Notify(Loc.T("文件已不在了，已打开上级目录"))));
            }
        });
    }

    /// <summary>
    /// 锚点窗口是不是"可能开着文件"的那类窗口（v1.5.4）。
    ///
    /// 桌面 / 资源管理器 / 任务栏一律不算 —— 菜单条目那边已经置灰了，
    /// 这里是**第二道门**：动作也可能来自热键、旧菜单引用、或锚点被换掉的情况。
    /// 之前缺这道门，桌面上点中键 → 菜单用了上一个程序（欧路词典）的类名 →
    /// 条目是亮的 → 点下去扫别人、扫不到 → 弹出"选择要定位的文件"，
    /// 默认目录还是那个程序的安装目录。用户看到的完全是莫名其妙的一幕。
    ///
    /// ★ 只许在**后台线程**上调用（v1.7.39）：里面要取进程名（OpenProcess）与类名。
    /// </summary>
    private static bool CanHoldFile(IntPtr hwnd)
    {
        if (hwnd == IntPtr.Zero) return false;

        string proc = ForegroundWatcher.ProcessNameOf(hwnd);
        string cls = WindowService.ClassNameOf(hwnd) ?? "";
        return ForegroundFileProbe.CanActOnForegroundFile(proc, cls);
    }

    /// <summary>
    /// 手动选择文件时的初始目录（v1.5.4）。
    ///
    /// 不设的话对话框会用 shell 记的"上一次目录" —— 真机上第一次弹出来的默认位置是
    /// `D:\software\eudic`（另一个程序的安装目录），用户完全不知道那是什么。
    /// 这里固定在"上次挑过的地方 → 桌面"，把未知状态挤掉。
    /// </summary>
    private static string PickStartDirectory()
    {
        if (!string.IsNullOrWhiteSpace(_lastPickDir) && Directory.Exists(_lastPickDir)) return _lastPickDir;
        try
        {
            string desktop = Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory);
            if (desktop.Length > 0 && Directory.Exists(desktop)) return desktop;
        }
        catch { }
        return "";
    }

    private static string _lastPickDir = "";
    /// <summary>
    /// 手动选择文件兜底（复用系统文件对话框，不新建窗口）。
    /// 选出来的文件当作"来自 manual"，其余流程与自动识别完全一样。
    /// </summary>
    private void PickFileAndFavorite()
    {
        var dialog = new Microsoft.Win32.OpenFileDialog
        {
            Title = Loc.T("选择要收藏的文件"),
            CheckFileExists = true,
            Multiselect = false,
            Filter = Loc.T("所有文件") + "|*.*",
            InitialDirectory = PickStartDirectory(),
            RestoreDirectory = true,
        };

        Window? owner = Application.Current?.MainWindow;
        bool? ok = owner != null && owner.IsVisible ? dialog.ShowDialog(owner) : dialog.ShowDialog();
        if (ok != true || string.IsNullOrWhiteSpace(dialog.FileName)) return;

        try { _lastPickDir = Path.GetDirectoryName(dialog.FileName) ?? ""; } catch { }
        FavoriteForegroundFile(new ForegroundFile(dialog.FileName, "manual", IntPtr.Zero, 0, DateTime.Now));
    }
}
