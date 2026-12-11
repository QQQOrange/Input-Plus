using System.Windows;
using System.Windows.Threading;
using InputPlus.Core;
using InputPlus.Core.Actions;
using InputPlus.Core.Input;
using InputPlus.Core.Memory;
using InputPlus.Core.Localization;
using InputPlus.Core.Qbar;
using InputPlus.Core.Settings;
using InputPlus.Core.Update;
using InputPlus.Core.Windows;
using InputPlus.UI.Theme;
using InputPlus.UI.Windows;

namespace InputPlus.UI;

/// <summary>
/// 窗口：主窗口/Qbar/数学板/剪贴板历史的创建、显示、贴边与唤醒。
/// </summary>
public sealed partial class AppHost
{
    // ---------------- 窗口 ----------------
    private System.Windows.Interop.HwndSource? _wakeWindow;

    /// <summary>
    /// 建一个**隐藏的顶层窗口**，专门接收"第二次启动本程序"的唤醒消息。
    ///
    /// 为什么需要它：默认启动不显示主窗口（只驻留托盘），这时
    /// `Process.MainWindowHandle` 是 0（它只认可见窗口），于是
    /// <see cref="SingleInstance.ActivateExisting"/> 走"广播消息"那条路 ——
    /// 而早先**没有任何窗口处理这个消息**：用户双击第二次，
    /// 等 6 秒（互斥体超时），然后什么都没有发生。
    ///
    /// 注意不能用 message-only 窗口（HWND_MESSAGE）：广播消息只发给顶层窗口，
    /// 消息窗口收不到。这里建的是普通顶层窗口，只是从来不 Show。
    /// </summary>
    private void EnsureWakeWindow()
    {
        if (_wakeWindow != null) return;
        try
        {
            var p = new System.Windows.Interop.HwndSourceParameters("InputPlus.Wake")
            {
                Width = 0,
                Height = 0,
                WindowStyle = 0,                 // 不要 WS_VISIBLE
                ExtendedWindowStyle = 0x80,      // WS_EX_TOOLWINDOW：不进 Alt+Tab
            };
            _wakeWindow = new System.Windows.Interop.HwndSource(p);
            _wakeWindow.AddHook(OnWakeMessage);

            /* 提权实例的窗口默认会过滤掉低权限进程的 WM_COPYDATA 之外的自定义消息。
             * 普通权限第二次启动时发的是 WmShowWindow，必须显式放行，否则用户
             * 双击 exe 只会看到进程退出、主窗口永远不出来。 */
            Core.Interop.NativeMethods.ChangeWindowMessageFilterEx(
                _wakeWindow.Handle, (uint)SingleInstance.WmShowWindow,
                Core.Interop.NativeMethods.MSGFLT_ALLOW, IntPtr.Zero);

            /* 命名事件比自定义窗口消息可靠：即使主窗口完全隐藏、处于不同完整性级别，
             * 第二个实例也能直接唤醒这个托盘实例。 */
            SingleInstance.StartWakeListener(() => ShowMainWindow());
        }
        catch (Exception ex)
        {
            CoreLog.Warn("创建唤醒窗口失败（再启动一次不会自动打开主窗口）：" + ex.Message);
        }
    }

    private IntPtr OnWakeMessage(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (msg != SingleInstance.WmShowWindow) return IntPtr.Zero;
        handled = true;
        CoreLog.Info("收到「再打开一次」的唤醒消息，显示主窗口");
        ShowMainWindow();
        return IntPtr.Zero;
    }

    /// <summary>
    /// 浮条菜单 →「设置」：打开 Qbar 面板页，并直接滚到「文件对话框浮层」这张卡。
    ///
    /// 为什么不是只 <c>ShowMainWindow("qbar")</c>：那一页很长（左边是条目表，右边是编辑+外观），
    /// 浮层设置在最下面 —— 窗口是打开了，可用户盯着浮条看，屏幕上没有任何"设置"的样子，
    /// 看起来就是"点了没反应"。滚到卡片这一步在页面 Loaded 之后做，否则 ScrollViewer
    /// 还没量出高度，BringIntoView 会滚到 0。
    /// </summary>
    private void ShowFileDialogSettings()
    {
        CoreLog.Info("[浮条] 菜单动作：设置（打开文件对话框设置）");
        ShowMainWindow("qbar");
        try
        {
            /* 滚到卡片这一步要等页面**量完**：只是 BeginInvoke(Loaded) 的话，
             * ScrollViewer 的 extent 还是 0，BringIntoView 会滚到顶上 ——
             * 用户看到的就是"窗口开了，但没到设置那一块"。这里在 ApplicationIdle
             * 再滚，并补一次（第一次可能正好赶上页面创建）。 */
            ScrollToFileDialogCard(0);
        }
        catch (Exception ex) { CoreLog.Swallow(ex, "安排滚动到文件对话框设置"); }
    }

    private void ScrollToFileDialogCard(int attempt)
    {
        _dispatcher.BeginInvoke(new Action(() =>
        {
            try
            {
                _main?.ScrollToFileDialogSettings();
                if (attempt < 1) ScrollToFileDialogCard(attempt + 1);
            }
            catch (Exception ex) { CoreLog.Swallow(ex, "滚动到文件对话框设置"); }
        }), System.Windows.Threading.DispatcherPriority.ApplicationIdle);
    }

    public void ShowMainWindow(string? page = null)
    {
        _dispatcher.BeginInvoke(() =>
        {
            /* 浮条（文件对话框搜索栏）先收掉。
             * 前台钩子带 SKIPOWNPROCESS，收不到"本进程窗口变前台"，不主动收就会一直挂着。
             *
             * ★ 2026-11-30：这一句原来在方法最外层（Dispatcher.BeginInvoke 之前）。
             * 而 ShowMainWindow 会被 SingleInstance 的唤醒线程（Core\SingleInstance.cs 里的裸 Thread）
             * 调用 —— 等于后台线程直接去碰 FileDialogBarWindow 的 Visibility / QueryBox / 窗口句柄，
             * 抛的正是事件日志里那个 `InvalidOperationException: 调用线程无法访问此对象`。
             * 当时只是被外面那层 catch 吞成"浮条收不掉"的静默失效；少一层 catch 就是整个进程速死。
             * 归位到 UI 线程：它本来只该在 UI 线程跑。 */
            try { FileDialogBar?.HideForOwnWindow(); }
            catch (Exception ex) { CoreLog.Swallow(ex, "显示主窗口前收起浮条"); }

            if (_main == null)
            {
                _main = new MainWindow(this);
                /* 窗口被真的关掉之后（用户关掉「关闭时最小化到托盘」），
                 * 这个字段必须清空：WPF 的已关闭窗口不能再 Show()，
                 * 否则托盘图标、托盘菜单、「设置」动作从此全部弹
                 * "Cannot set Visibility or call Show after a Window has closed"，
                 * 只有重启进程才能恢复。 */
                _main.Closed += (_, _) => _main = null;
            }
            if (page != null) _main.Navigate(page);
            _main.Show();
            if (_main.WindowState == WindowState.Minimized) _main.WindowState = WindowState.Normal;
            _main.Activate();
            _main.Topmost = true;
            _main.Topmost = false;
            _main.Focus();

            /* 从浮条菜单 / 托盘 / 热键点过来时，本进程不是前台进程，
             * WPF 的 Activate() 常常只是闪一下任务栏就失败 —— 用户看到的就是
             * "点了没反应"。这里补一次带 AttachThreadInput 的前台抢占（见
             * WindowService.Activate），只记日志、不弹任何提示。 */
            try
            {
                var hwndMain = new System.Windows.Interop.WindowInteropHelper(_main).Handle;
                bool ok = hwndMain != IntPtr.Zero && Core.Windows.WindowService.Activate(hwndMain);
                CoreLog.Info($"[主窗口] 显示 {page ?? "(默认页)"}：抢前台={ok}");
            }
            catch (Exception ex) { CoreLog.Swallow(ex, "主窗口抢前台"); }
        });
    }

    /// <summary>
    /// 只在窗口隐藏 / 最小化之后回收内存。
    ///
    /// 注意：不要对“正在显示”的窗口调用 SetProcessWorkingSetSize ——
    /// WPF 随后会重新访问被换出的渲染页，触发大量缺页中断，
    /// 实测空闲 CPU 会从 0% 涨到 15% 左右，得不偿失。
    /// </summary>
    private void TrimWorkingSetWhenIdle()
    {
        if (_main is { IsVisible: true } && _main.WindowState != WindowState.Minimized) return;
        MemoryTrimmer.Trim();
    }

    public void ShowQbar(string? prefill = null)
    {
        /* 和计算器同一个坑：窗口被**关闭**过之后不能再 Show()，
         * 而 Qbar 的字段没人清空 —— 于是"关掉一次以后 Caps+Q 再也唤不出来"。
         * 现在关掉就把字段清空，并且整段兜住异常：宁可重建一次，也不能什么都不弹。 */
        try
        {
            EnsureQbar().Open(prefill);
        }
        catch (Exception ex)
        {
            CoreLog.Error("Qbar 打开失败（将重建窗口再试一次）", ex);
            _qbar = null;
            try
            {
                EnsureQbar().Open(prefill);
            }
            catch (Exception ex2)
            {
                CoreLog.Error("Qbar 重建后仍然打不开", ex2);
                Notify(Loc.T("Qbar 打不开，详情见日志"));
            }
        }
    }

    /// <summary>
    /// 动作触发：打开 Qbar 并直接挂上文件搜索过滤器（「Qbar 搜索」分类的 qfilter:&lt;Id&gt;）。
    ///
    /// 不复用 ShowQbar 的字符串预填：过滤器要变成 chip 得走面板里的 ApplyFilter
    /// （清输入框、亮 chip、重查），一条 "wd " 预填做不到 —— TryMakeChip 只认引擎表。
    /// </summary>
    public void ShowQbarFileSearch(string? filterId, string? query = null)
    {
        try
        {
            EnsureQbar().OpenFileSearch(filterId, query);
        }
        catch (Exception ex)
        {
            /* 与 ShowQbar 同样的兜底：窗口被关掉过一次就再也 Show() 不了，
             * 宁可重建一次，也不能"按了键什么都不弹"。 */
            CoreLog.Error("Qbar 带过滤器打开失败（将重建窗口再试一次）", ex);
            _qbar = null;
            try
            {
                EnsureQbar().OpenFileSearch(filterId, query);
            }
            catch (Exception ex2)
            {
                CoreLog.Error("Qbar 重建后仍然打不开", ex2);
                Notify(Loc.T("Qbar 打不开，详情见日志"));
            }
        }
    }

    /// <summary>
    /// 动作触发：打开 Qbar 并直接查一个词（「Qbar 搜索」分类的 qdict.lookup）。
    /// 与 <see cref="ShowQbarFileSearch"/> 同一套兜底：窗口被关掉过一次后要能重建。
    /// </summary>
    public void ShowQbarDictionary(string? word = null)
    {
        try
        {
            EnsureQbar().OpenDictionary(word);
        }
        catch (Exception ex)
        {
            CoreLog.Error("Qbar 带词查词打开失败（将重建窗口再试一次）", ex);
            _qbar = null;
            try
            {
                EnsureQbar().OpenDictionary(word);
            }
            catch (Exception ex2)
            {
                CoreLog.Error("Qbar 重建后仍然打不开", ex2);
                Notify(Loc.T("Qbar 打不开，详情见日志"));
            }
        }
    }

    /// <summary>
    /// 作废当前 Qbar 窗口（切「面板材质」后调用）。
    ///
    /// 分层 / 非分层是**建 HWND 时定死**的（WPF 的 AllowsTransparency 运行期改不了），
    /// 而默认主题要求非分层（系统亚克力）、液态磨砂要求分层（底板要真透）。
    /// 所以切主题只能"关掉重建"，下次唤出就是新材质。
    /// </summary>
    public void InvalidateQbarWindow()
    {
        QbarWindow? w = _qbar;
        if (w == null) return;
        /* 顺序讲究：先收起（它会顺带把液态磨砂的玻璃层藏掉），再关窗。
         * 关失败**不能**把字段清掉 —— 清了就等于丢了一个还活着的窗口，
         * 它带着自己的玻璃层继续留在屏幕上，用户看到的就是"两个 Qbar 叠在一起"
         * （2026-11-30 现场）。 */
        try { w.HideQbar(); } catch (Exception ex) { CoreLog.Swallow(ex, "作废 Qbar 前先收起"); }
        try
        {
            w.Close();
            _qbar = null;
        }
        catch (Exception ex)
        {
            CoreLog.Warn("作废 Qbar 窗口失败（保留引用，避免留下孤儿窗口）：" + ex.Message);
        }
    }

    /// <summary>
    /// 设置页改了「液态磨砂」参数时调一下：正开着的 Qbar 立刻按新参数重画。
    ///
    /// 窗口没开着就什么都不做 —— 下次唤起时 <c>EnsureGlass</c> 会重新读一遍设置，
    /// 所以"改了设置 → 唤起 Qbar"这条路本来也生效；这里补的是"Qbar 正开着"那条。
    /// </summary>
    public void RefreshQbarGlass() => _qbar?.RefreshGlassAppearance();

    /// <summary>懒建 Qbar 窗口；关掉之后字段会被清空，下次自动重建。</summary>
    private QbarWindow EnsureQbar()
    {
        if (_qbar != null) return _qbar;
        /* 「液态磨砂」主题必须建成分层窗口（WPF AllowsTransparency），默认主题必须不是 ——
         * 两者的窗口属性互斥，所以在这里按当前主题决定，切换主题时窗口会被重建。 */
        _qbar = new QbarWindow(this, Settings.Qbar.IsLiquid);
        _qbar.Closed += (_, _) =>
        {
            CoreLog.Info("Qbar：窗口已关闭，下次重新创建");
            _qbar = null;
        };
        return _qbar;
    }

    /// <summary>
    /// 把动作带的引擎关键字转成 Qbar 的预填文本。
    ///
    /// 面板本身就是"关键字 + 空格 + 内容"的语法（bd 关键词 = 百度搜），
    /// 所以预填成 "bd " 让用户直接接着打字即可，不必新增一套输入协议。
    /// </summary>
    private string? EnginePrefill(string? engineKey)
    {
        if (string.IsNullOrWhiteSpace(engineKey)) return null;
        string key = engineKey.Trim();
        // 只为真实存在的引擎生成预填，别把乱码塞进输入框
        return Settings.Search.Any(x => x.Key.Equals(key, StringComparison.OrdinalIgnoreCase)
                                        && !x.Key.Equals("default", StringComparison.OrdinalIgnoreCase))
            ? key + " "
            : null;
    }

    public void ShowMathBoard()
    {
        /* 窗口被用户关掉（Esc / 标题栏 ×）之后不能再复用：Show() 一个已关闭的
         * 窗口会抛异常。而 `IsLoaded` 在关闭之后**仍然是 true**（WPF 不复位它），
         * 拿它当"还能用吗"的判据等于永远判"能用" ——
         * 实际表现是：计算器按 Esc 关掉一次，之后 Caps+F2 再也打不开，
         * 只会弹一个"出错了：…"。
         * 正确做法是让 Closed 把字段清空，下次自然新建。 */
        if (_math == null)
        {
            _math = new MathBoardWindow();
            _math.Closed += (_, _) => _math = null;
        }
        _math.Show();
        _math.Activate();
    }

    /// <summary>划词横条设置页（托盘「划词横条…」）。关掉就清引用，下次重建。</summary>
    public void ShowBarSettings()
    {
        try
        {
            var win = new BarSettingsWindow(this);
            win.Closed += (_, _) => RefreshBar();
            /* 不用 Owner：横条设置是"另一个入口点"而不是主窗口的子对话框，
             * 挂上 Owner 会让它跟着主窗口最小化一起消失。 */
            win.Show();
            win.Activate();
        }
        catch (Exception ex)
        {
            CoreLog.Error("打开划词横条设置失败", ex);
            Notify(Loc.T("划词横条设置打不开，详情见日志"));
        }
    }

    /// <summary>
    /// 横条右端 <c>≡</c> 打开的网格页。
    ///
    /// 三件事缺一不可（顺序也不能反）：
    ///   ① <c>Show()</c> 之后 HWND 才存在 —— <c>WindowInteropHelper.Handle</c> 在 Show 之前是 0；
    ///   ② 把句柄交给 <see cref="Core.Bar.BarService.SetExtraWindow"/>，否则点网格页会被
    ///      "点横条外面就收起"这条规则当场收掉横条；
    ///   ③ 关窗由网格页自己清白名单并放开自动收起（见 <c>BarGridWindow</c> 的 Closed）。
    /// </summary>
    internal void ShowBarGrid(Core.Bar.BarService service)
    {
        try
        {
            var win = new Windows.BarGridWindow(this, service.CurrentText);
            win.Show();
            win.Activate();
            service.SetExtraWindow(new System.Windows.Interop.WindowInteropHelper(win).Handle);
            CoreLog.Info("横条网格页已打开");
        }
        catch (Exception ex)
        {
            CoreLog.Error("打开横条网格页失败", ex);
            service.HoldBarOpen(false);
            Notify(Loc.T("全部引擎打不开，详情见日志"));
        }
    }

    /// <summary>
    /// 独立弹出网格页（动作 <c>gridPage</c>）：**不经过横条、也不要求横条在屏上**。
    ///
    /// 与 <see cref="ShowBarGrid"/> 的三点差别，每一点都对应一条曾经卡死它的耦合：
    /// <list type="number">
    ///   <item>不传 <c>BarService</c> —— 没有横条就没有"当前那段文字"，用空串；</item>
    ///   <item>不登记 extra window —— 横条没开着，就没有"点横条外面收起"这回事；</item>
    ///   <item>窗口自己不 acquire 抑制位（见 <c>BarGridWindow</c> 的构造末尾）——
    ///         横条没开的时候 acquire 一次，计数会永久停在 1，横条再也不收起。</item>
    /// </list>
    /// 定位由窗口自己决定（贴鼠标），见 <c>BarGridWindow.PlaceWindow</c>。
    /// </summary>
    public void ShowGridPage()
    {
        try
        {
            var win = new Windows.BarGridWindow(this, "", null, Windows.GridLaunch.AtCursor);
            win.Show();
            win.Activate();
            CoreLog.Info("网格页（独立）已打开：" + win.DescribePanel());
        }
        catch (Exception ex)
        {
            CoreLog.Error("打开网格页失败", ex);
            Notify(Loc.T("网格页打不开，详情见日志"));
        }
    }

    /// <summary>
    /// 设置页的「预览」：打开同一扇窗，但**只认指定的那一页**。
    ///
    /// 为什么复用这扇窗而不是另做一个预览控件：预览要回答的是"真弹出来长什么样"，
    /// 另画一遍就等于有了第二套渲染路径 —— 两边迟早不一样，而那时候用户看到的是
    /// "预览里是 4 列，弹出来是 3 列"。
    /// </summary>
    /// <param name="page">要看的那一页；null / 空 = 走正常的取值链。</param>
    internal void ShowGridPagePreview(string? page)
    {
        try
        {
            var win = new Windows.BarGridWindow(this, "", null, Windows.GridLaunch.ForPage(page));
            win.Show();
            win.Activate();
        }
        catch (Exception ex)
        {
            CoreLog.Error("预览网格页失败", ex);
            Notify(Loc.T("预览打不开，详情见日志"));
        }
    }

    /// <summary>
    /// 设置改完之后让横条立刻反映出来：关掉就在隐藏；开着但正在显示的话，
    /// 图标尺寸/透明度已经变了，继续显示旧的只会让用户以为没保存。
    /// </summary>
    public void RefreshBar()
    {
        try
        {
            Bar?.Hide();
            Core.Bar.BarCatalog.ClearIconCache();
            Settings.Bar.EnsureDefaults();
        }
        catch (Exception ex) { CoreLog.Swallow(ex, "刷新划词横条"); }
    }

    /// <summary>Lua 脚本管理（v1.5.0）：写脚本、试跑、看输出。</summary>
    public void ShowLuaScripts()    {
        if (_luaScripts == null)
        {
            _luaScripts = new LuaScriptsWindow(this);
            _luaScripts.Closed += (_, _) => _luaScripts = null;
        }
        _luaScripts.Show();
        _luaScripts.Activate();
    }

    /// <summary>手势菜单管理（v1.5.0）：一个菜单里放最多 12 条动作。</summary>
    public void ShowGestureMenus()
    {
        if (_gestureMenus == null)
        {
            _gestureMenus = new GestureMenusWindow(this);
            _gestureMenus.Closed += (_, _) => _gestureMenus = null;
        }
        _gestureMenus.Show();
        _gestureMenus.Activate();
    }

    /// <summary>
    /// 在鼠标旁边弹出手势菜单，选完就执行选中的那条动作。
    ///
    /// 菜单本身是 Core.Scripting.GestureMenuDef（跟设置一起存），
    /// 这里只负责"弹窗 → 拿到条目 → 走正常的 InvokeAction"。
    /// 所以菜单里的动作和绑键的动作是同一套、同一条执行路径。
    /// </summary>
    public void ShowGestureMenu(string menuId)
    {
        var menu = Settings.GestureMenus.FirstOrDefault(m => m.Id == menuId);
        if (menu == null)
        {
            Notify(Loc.T("这个手势菜单已经不在了，去菜单管理里看一眼"));
            return;
        }
        if (menu.Items.Count == 0)
        {
            Notify(Loc.T("这个手势菜单还是空的，先去菜单管理里加几条"));
            return;
        }

        var picked = GestureMenuWindow.Pick(menu, Core.Actions.ActionCatalog.TitleOf);
        if (picked == null) return;
        InvokeAction(picked.Action, picked.Arg);
    }

    public void ShowClipboardHistory()
    {
        if (_clipHistory == null)
        {
            _clipHistory = new ClipboardHistoryWindow(this);
            _clipHistory.Closed += (_, _) => _clipHistory = null;
        }
        _clipHistory.RefreshItems();
        _clipHistory.Show();
        _clipHistory.Activate();
    }

    public void ShowOnboarding()
    {
        var w = new OnboardingWindow(this);
        w.ShowDialog();
    }

    /// <summary>启动时发现新版本：弹窗询问是否下载（由“自动更新”开关控制）。</summary>
    public void ShowUpdatePrompt(UpdateInfo info)
    {
        _dispatcher.BeginInvoke(() =>
        {
            try
            {
                var w = new UpdatePromptWindow(this, info);
                w.ShowDialog();
            }
            catch (Exception ex)
            {
                CoreLog.Error("显示更新提示失败", ex);
            }
        });
    }

    /// <summary>启动后延迟检查更新，避免和界面初始化抢资源。</summary>
    public void ScheduleUpdateCheck()
    {
        if (!Settings.Global.AutoUpdate) return;
        var timer = new DispatcherTimer(DispatcherPriority.ApplicationIdle)
        {
            Interval = TimeSpan.FromSeconds(6),
        };
        timer.Tick += async (_, _) =>
        {
            timer.Stop();
            try
            {
                var service = new UpdateService();
                var result = await service.CheckAsync(Settings.Global.GitHubToken);
                Settings.Global.LastUpdateCheck = DateTime.Now;
                SaveSettings();
                if (!result.Success || !result.IsNewer || result.Update == null) return;
                if (result.Update.Version == Settings.Global.SkippedVersion) return;
                ShowUpdatePrompt(result.Update);
            }
            catch (Exception ex)
            {
                CoreLog.Warn("自动检查更新失败：" + ex.Message);
            }
        };
        timer.Start();
    }

    /// <summary>供离屏渲染使用：创建主窗口但不走“显示并置前”的流程。</summary>
    public MainWindow CreateMainWindow() => new(this);

}
