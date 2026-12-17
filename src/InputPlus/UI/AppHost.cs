using System.Windows;
using System.Windows.Threading;
using InputPlus.Core;
using InputPlus.Core.Actions;
using InputPlus.Core.Input;
using InputPlus.Core.Localization;
using InputPlus.Core.Qbar;
using InputPlus.Core.Settings;
using InputPlus.Core.Update;
using InputPlus.Core.Windows;
using InputPlus.UI.Theme;
using InputPlus.UI.Windows;

namespace InputPlus.UI;

/// <summary>
/// 应用装配中心：把核心引擎、动作目录、托盘、各个窗口串起来。
/// 界面层只通过这里访问功能，方便日后扩展或替换 UI。
/// </summary>
public sealed partial class AppHost : IDisposable, IMacrosHost
{
    private readonly Dispatcher _dispatcher;
    private readonly ActionQueue _queue = new();
    private readonly ClipboardWatcher _clipboard;
    private readonly HookWatchdog _watchdog;
    private string _lastClipboardText = "";
    private TrayIcon? _tray;
    private MainWindow? _main;
    private QbarWindow? _qbar;
    private Core.Text.SelectionWatcher? _selectionWatcher;
    private MathBoardWindow? _math;
    private ClipboardHistoryWindow? _clipHistory;
    private LuaScriptsWindow? _luaScripts;
    private GestureMenusWindow? _gestureMenus;
    private bool _disposed;

    /// <summary>
    /// 按住拖拽专用的键盘钩子（只装键盘的托管实例）。
    /// 手势共用那条是 mouse-only 的，`KeyEvent` 永远不会触发；这里单独起一条真正装
    /// WH_KEYBOARD_LL 的实例，触发键的按下/抬起与吞键都由它送进 <see cref="HoldDrag"/>。
    /// </summary>
    private Core.Input.KeyboardHook? _holdDragKeyHook;

    public AppSettings Settings { get; set; }
    public HotkeyEngine Engine { get; }
    public ActionCatalog Actions { get; private set; }
    public ActionContext Context { get; }
    public ClipboardService Clipboard { get; }
    public WindowBindingService Bindings { get; }
    public QbarService Qbar { get; }

    /// <summary>文件对话框浮层：任意程序弹出"打开/保存"对话框时贴在下沿的搜索栏。</summary>
    public Core.FileDialog.FileDialogBarService FileDialogBar { get; }

    /// <summary>搜索前建议：Qbar 空态的那一组"最近文件/文件夹/应用"。</summary>
    public Core.Suggestions.SuggestionsService? Suggestions { get; }

    /// <summary>鼠标手势：钩子里接管起始键、识别笔画、执行动作。</summary>
    public GestureService Gestures { get; }

    /// <summary>平滑滚动：接管滚轮、按缓动曲线分帧注入小 delta。</summary>
    public Core.Scroll.ScrollPump Scroll { get; }

    /// <summary>按住拖拽：长按触发键拖动 / 调整窗口（引擎来自 HoldDrag）。</summary>
    public Core.HoldDrag.HoldDragService HoldDrag { get; }
    public bool Enabled => Engine.Enabled;
    public bool HookAlive => Engine.IsHookAlive;

    /// <summary>正在退出（关闭窗口不再拦截到托盘）。</summary>
    public bool Exiting { get; private set; }

    public event Action? SettingsChanged;
    public event Action<bool>? EnabledChanged;
    public event Action<bool>? CapsHeldChanged;

    public AppHost(AppSettings settings, Dispatcher dispatcher)
    {
        Settings = settings;
        _dispatcher = dispatcher;

        /* 两套浮层外观各自连线：手势名称框（鼠标手势 → 手势设置）与右下角提示条
         * （设置 → 外观 → 提示条）。挂的是取值器而不是那份对象 ——
         * 「重新加载配置」会把 Settings 整体换掉（和下面 Bindings 那段是同一个理由）。 */
        Core.Settings.GestureLabelStyles.Attach(() => Settings?.GestureLabel);
        Core.Settings.ToastStyles.Attach(() => Settings?.Toasts);

        /* 设置序列化必须回到界面线程做（对象图只在这条线程被修改）。
         * Core 层不引用 WPF，所以由这里把 marshal 注入进去。 */
        SettingsStore.Marshal = action =>
        {
            if (_dispatcher.CheckAccess()) action();
            else _dispatcher.BeginInvoke(action, System.Windows.Threading.DispatcherPriority.Background);
        };

        /* 同步服务的设置读取走委托，保证恢复配置后拿到的是最新引用。
         * 第二个参数是"界面线程序列化快照"：备份与指纹会遍历整个对象图，
         * 必须避开用户正在编辑的集合。 */
        Sync = new Core.Sync.SyncService(() => Settings, SettingsJsonSnapshot);

        Clipboard = new ClipboardService
        {
            Enabled = true,
            ClipboardFeatureOn = settings.Global.AllowClipboard,
        };
        Clipboard.Notified += Notify;

        // 用委托而不是直接传 settings：重新加载配置会整体替换 Settings 对象，
// 抓着旧引用会导致"界面显示新绑定、实际按旧配置切窗口"。
        Bindings = new WindowBindingService();
        Bindings.Notified += Notify;

        var mouse = new MouseService
        {
            Speed = settings.Global.MouseSpeed,
            Step = settings.Global.MouseMoveStep,
        };

        Context = new ActionContext
        {
            Settings = () => Settings,
            Clipboard = Clipboard,
            Windows = new WindowActions(),
            WindowBindings = Bindings,
            Mouse = mouse,
            Notify = Notify,
        };
        Actions = ActionCatalog.Create(Context);

        Qbar = new QbarService(() => Settings, () => Clipboard.History, () => Actions.Items);

        /* 文件对话框浮层：只在这一层建一次，SettingsChanged 时按开关重挂。
         * 它在 headless（自检/渲染/诊断）模式下不启动 —— 那些模式没有真实桌面，
         * 装全局监听会让自检互相干扰。 */
        FileDialogBar = new Core.FileDialog.FileDialogBarService(
            () => Settings, Application.Current?.Dispatcher ?? _dispatcher)
        {
            PersistSettings = SaveSettings,
            OpenSettings = ShowFileDialogSettings,
        };

        /* 搜索前建议：采集在它自己的后台线程里跑，这里只负责建实例 + 把
         * "隐藏/还原要落盘"这件事接回主进程的保存出口（配置写失败要能回滚）。 */
        Suggestions = new Core.Suggestions.SuggestionsService(() => Settings)
        {
            SettingsPersist = SaveSettings,
        };
        Suggestions.Notified += (message, _) => Notify(message);
        SettingsChanged += () =>
        {
            try { Suggestions?.Apply(); } catch (Exception ex) { CoreLog.Swallow(ex, "应用搜索前建议设置"); }
        };

        /* 后台预热「常用网址」的 favicon：图标下载好之后会落到磁盘缓存，
         * 进设置页时第一帧就是真图标，不会先画首字母再闪一下。
         * 只排队、不等结果，启动速度不受影响。 */
        try
        {
            var webUrls = new System.Collections.Generic.List<string>();
            foreach (var entry in settings.Web)
                if (!string.IsNullOrWhiteSpace(entry.Value)) webUrls.Add(entry.Value);
            Core.Icons.IconCache.WarmWebIcons(webUrls);
        }
        catch (Exception ex) { CoreLog.Swallow(ex, "预热网页图标"); }

        Engine = new HotkeyEngine(_queue, () => Settings, InvokeAction);
        // 让引擎知道宏播放器：播放中按 Esc 需要能取消
        Engine.MacroPlayer = Context.MacroPlayer;

        /* 手势挂在引擎自己的钩子上：订阅是幂等的，钩子还没安装也没关系，
         * 安装之后事件自然就来了。 */
        Gestures = new GestureService(this);
        Gestures.Attach();

        /* 平滑滚动复用同一条鼠标钩子：手势先挑（按住起始键滚轮是一条手势），
         * 没吞掉才轮到它。WheelBindingHeld 让它在吞之前先问引擎一句
         * "这个滚轮是不是用户的显式绑定"。 */
        Scroll = new Core.Scroll.ScrollPump(() => Settings)
        {
            WheelBindingHeld = (direction, horizontal) => Engine.HasWheelBinding(direction, horizontal),
            /* 回声校验：吞掉滚轮后必须看到"自己注入的那一格"从钩子回来，否则退化成原生滚动。
             * 这里接的是钩子自己的注入计数 —— 只有它知道事件到底有没有进队列
             * （SendInput 返回成功、宿主没接住、安全软件过滤，这些都只有钩子看得见）。 */
            InjectedEcho = () => Gestures.Hook?.InjectedWheelEventCount ?? -1,
        };
        Scroll.Attach(Gestures.Hook);
        /* 订阅只在 Attach 那一刻做一次：如果手势自己的钩子这时还没建起来
         * （Attach() 里创建失败就是 null），之后除非用户恰好改一次设置，
         * 平滑滚动**整场会话**都收不到滚轮 —— 表现就是"开了平滑，一点效果都没有"。
         * 这里用一次性重试把订阅补上，补不上就写日志（别再静默）。 */
        RetryScrollAttach(0);
        SettingsChanged += () =>
        {
            try
            {
                Scroll.ApplySettings();
                /* 钩子可能在启动阶段短暂装不上（别的鼠标钩子先占、桌面切换等），
                 * 设置一变就自愈一次；Attach 是幂等的（同一个 hook 直接返回）。 */
                Gestures.EnsureMouseHook();
                Scroll.Attach(Gestures.Hook);
            }
            catch (Exception ex) { CoreLog.Swallow(ex, "应用平滑滚动设置"); }
        };
        SettingsChanged += () =>
        {
            try { FileDialogBar.Apply(); } catch (Exception ex) { CoreLog.Swallow(ex, "应用文件对话框浮层设置"); }
        };

        /* 按住拖拽：鼠标侧挂在手势共用那条钩子上；触发键另走一条**只装键盘**的专用钩子
         * （手势那条是 mouse-only，只装 WH_MOUSE_LL，KeyEvent 永远不触发，hook-host 模式下
         * 键盘钩子又还在宿主进程里 —— 挂上去触发键永远到不了适配层）。开关在「按住拖拽」页，
         * 开关关着时连键盘钩子都不起，只有打开后才建一条。配置存在设置里，所以它也随备份/同步/导入导出走。
         * 设成关的时候这里什么都不做 —— 出厂是关的：它的触发键默认是长按 Enter，
         * 默认就接管会让人以为键盘坏了。 */
        HoldDrag = new Core.HoldDrag.HoldDragService(
            () => Settings,
            settings => { try { SettingsStore.RequestSave(settings); } catch { } });
        EnsureHoldDragKeyHook();
        HoldDrag.Attach(Gestures.Hook, _holdDragKeyHook);
        SettingsChanged += () =>
        {
            try
            {
                EnsureHoldDragKeyHook();
                HoldDrag.Attach(Gestures.Hook, _holdDragKeyHook);
                HoldDrag.ApplySettings();
            }
            catch (Exception ex) { CoreLog.Swallow(ex, "应用按住拖拽设置"); }
        };
        try { HoldDrag.ApplySettings(); } catch (Exception ex) { CoreLog.Swallow(ex, "启动按住拖拽"); }

        /* 宏播放是异步的：`PlayMacro` 早就返回了，失败只能事后弹。
         * 复用动作失败那条出口（同一个 Toast、同一个 ✗ 前缀），
         * 否则用户看到的是"按了快捷键，一点动静都没有"。 */
        Context.MacroPlayer.Failed += reason =>
            NotifyTranslated(UiText.FailLine(UiText.FailedAt(Loc.T("运行工作流"), reason, DateTime.Now)));

        /* 宏里的「执行动作」步骤：转发到同一个 InvokeAction，
         * 于是失败通知、使用统计、按应用层这些既有语义全部自动生效。 */
        Context.MacroPlayer.ActionInvoker = (id, arg) => InvokeAction(id, arg);
        Context.MacroPlayer.ActionTitle = id => ActionCatalog.TitleOf(id) ?? id;
        /* 固定延迟在播放阶段再读一次：用户可以在录完之后才勾上，
         * 只靠录制时写入步骤的话，已有宏仍然按旧间隔播放。 */
        Context.MacroPlayer.FixedDelayProvider = () => Settings.Global.MacroFixedDelayMs;
        /* ★ 1.9.20：宏里录的是"手势"，回放就执行那个手势的动作。
         * 注入的键永远进不了引擎的双击判定（OnKeyEvent 对 injectLevel >= 0 直接放行；
         * 钩子停摆时 Raw 兜底还把注入键硬编码成 0），所以这一问由播放器自己发起。 */
        Context.MacroPlayer.DoubleTapActionOf = vk => Engine.DoubleTapActionOf(vk);


        /* 按设备区分改键：Raw Input 只用来回答"这次按键来自哪只键盘"。
         * 注册失败不影响任何其它功能（DeviceResolver 保持为空 = 不区分设备）。 */
        _deviceTracker = new KeyboardDeviceTracker();
        if (_deviceTracker.Start())
        {
            /* Wave L-9：把 Raw 物理按键状态交给引擎（触发键会话对账 / 弹出物关闭对账）。
             * Raw 是设备级事件，不受低级钩子吞键、UIPI 盲区、钩子被摘影响。 */
            Engine.PhysicalKeys = new TrackerPhysicalKeyState(_deviceTracker);
            Engine.DeviceResolver = (vk, down) => _deviceTracker?.ResolveDevice(vk, down);
                /* 按住拖拽也按设备区分（v1.6.0）：最多等 60ms 就把这一问放过去，
                 * 免得在键盘钩子里卡太久 —— 判不出来时内核按"所有键盘"处理。 */
                HoldDrag.DeviceResolver = vk => _deviceTracker?.ResolveDevice(vk, true, 60);

            /* 按住拖拽的触发键还要 Raw 这一路：低级键盘钩子看不到"投递给自家窗口"的按键
             * （现场日志：前台是 inputplus.exe 期间 Raw 收到 70 颗、钩子 0 颗），触发键的
             * 抬起只有 Raw 看得见；没这一路 _triggerDown 会一直停在"按着"，松开触发键后
             * 左右键照样拖窗口 / 改大小（2026-12-17 反馈）。带设备标识，名单直接按真实设备判。 */
            _deviceTracker.RawKeyResolved += (vk, down, physical, device) =>
            {
                if (Core.Input.InputSender.IsSelfTestEcho(vk)) return;
                HoldDrag.NotifyRawKey(vk, down, physical, device);
            };

            /* 宏录制的第二路来源：远程桌面 / 向日葵这类工具的按键可能进不了低级钩子，
             * 但 Raw Input 看得到。去重在录制器里做（同一个物理按键两路都会到）。 */
            _deviceTracker.KeyObserved += (vk, down, physical) =>
            {
                /* ★ 1.9.18：自检探针（程序自己敲的 F24）**不是用户按键**，在这个入口一次挡干净。
                 *
                 * 这条路拿不到 `dwExtraInfo`，认不出 `InputSender.LevelSelfTest` 标记 ——
                 * 于是探针会以"用户按键"的身份流进四个消费者：
                 *   ① 宏录制补录 → 用户没按 F24，宏里却多出一颗（2026-12-14 反馈）；
                 *   ② 按键捕获（`KeyCaptureSink`）→ **会写进用户配置**：用户点「按下要发送的键」
                 *      时正好赶上 60 秒一轮的探针，F24 就被当成他按的键存下来；
                 *   ③ 选区监听 → 把探针记成一次按键；
                 *   ④ `_rawKeyCount`（钩子健康判据）→ 探针自己每轮灌 2 颗进去，
                 *      让"Raw Input 有、钩子没有"更容易成立，等于用探针自证钩子坏了。
                 * 在入口拦掉，这四处一起干净，不用各写一遍。
                 * 宏录制器里还留了第二层过滤（纵深防御），见 MacroRecorder.DropSelfTest。 */
                if (Core.Input.InputSender.IsSelfTestEcho(vk)) return;

                /* ★ 1.9.20：给这颗**物理事件**分配全链路唯一编号。
                 *
                 * 放在探针过滤**之后**：探针不是用户按键，不该占号（占了号也不会有
                 * 第二条传输来配对，纯属浪费，还会让日志里的 pkt 数字看起来跳号）。
                 *
                 * 这个号是全链路唯一的「物理事件身份」，下面三处都带同一个值：
                 *   ① 宏录制 Raw 直录（`RecordRaw`）；
                 *   ② 补喂名单（`RawReplayPolicy.PendingKey.Seq`）；
                 *   ③ 引擎 Raw 兜底（`FeedFromRaw`）→ 录制器的 `Record`。
                 * 有了它，录制器判"这两条投喂是不是同一颗键"就不再靠 80ms 时间窗猜 ——
                 * 同一个号就是同一颗，两路相差 1 分钟也只有一颗。
                 * 顺带把「补喂重放」这条入口也钉住了：补喂带的是原来的号，
                 * 已被 Raw 直录记过的那一颗不会因为"重放"再记一遍。 */
                long pkt = Interlocked.Increment(ref _rawPacketSeq);

                /* 看护统计**所有**按键：远程会话里每个键都是注入的，如果只看物理键，
                 * 钩子在那类环境下死了也永远不会被重装 —— 表现就是"热键全靠兜底、
                 * 按键还吞不掉"。误报风险由"一场会话最多重装两次"兜住。 */
                Interlocked.Increment(ref _rawKeyCount);
                if (physical) Interlocked.Increment(ref _rawPhysicalCount);

                /* ★ 2026-12-14：再记一颗「前台是自家窗口时收到的」。
                 *
                 * 为什么必须在这里记、而不是让看护自己去猜：这一格（前台 = `inputplus.exe`）
                 * 的按键**按设计**进不了低级钩子 —— 提权运行时钩子在 medium IL 的 `--hookhost`
                 * 子进程里，而 UIPI 不会把高完整性级别窗口的输入送进低 IL 进程的钩子
                 * （见 `Core/Input/HookTrafficAttribution.cs` 顶部那份现场日志）。
                 * 于是"Raw 有 N 颗、钩子 0 颗"在自家窗口前台时是正常状态，
                 * 而流量看护与探针拿未扣除的 Raw 增量去比对，就把整个 11:13:32~11:13:59
                 * 的打字判成了"钩子被系统摘掉"：`rearms` 从 128 涨到 364，反复空窗重装。
                 *
                 * 采样点选**这里**（Raw 回调入口、物理按键计数旁边）：
                 *   · 这是 Raw 事件**到达那一刻**的归属判定，用的就是引擎同一个判据
                 *     （`OwnWindowInputMode`，比进程名，空串按"不是自己"处理）；
                 *   · 不放在 Raw 回调之外的任何地方，是为了保证"rawΔ 与 ownΔ 同源、同一批键" ——
                 *     两个计数器分开采样的话，前台切换的瞬间会让 ownΔ 比 rawΔ 还大
                 *     （归因那边已经把它钳成 0，但少一次这种账总是更好）。 */
                if (Engine.OwnWindowInputMode) Interlocked.Increment(ref _rawOwnWindowCount);

                if (Engine.MacroRecorder is { IsRecording: true } rec) rec.RecordRaw(vk, down, pkt);

                /* 选区监听也靠这条路：不再让 SelectionWatcher 自己装第二个低级钩子
                 * （那条钩子会把整条输入链拖住，见 SelectionWatcher.Start 的注释）。 */
                _selectionWatcher?.NotifyKey(vk, down);

                /* 正在等用户按键的窗口（自定义按键捕获）也接这条路：
                 * 它原来只靠临时装的低级钩子，而钩子被系统摘掉时一个键都收不到 ——
                 * 表现就是「点开『按下要发送的键』按什么都没反应」。Raw Input 不受影响。
                 *
                 * ★ 1.9.20：带上 physical。注入键（`hDevice` 为 NULL）与探针 F24
                 * 在出口就被挡掉，不再靠窗口里 40ms 的 (vk, 方向) 去重 ——
                 * 那只能合并"同一颗键投递了三次"，挡不住"另一颗键"：
                 * 现场 `ctrl+alt+z` 被顶成 `ctrl+alt+5`，就是另一条自检脚本 SendInput
                 * 敲出来的 5 经这里灌进去的（跟 1.9.18「凭空多出 F24」是同一个洞）。 */
                KeyCaptureSink.Push(vk, down, physical);

                /* 兜底：钩子长时间收不到按键时（远程桌面 / 注入输入），
                 * 由 Raw Input 把按键喂给引擎，否则所有热键一起失灵。
                 * 钩子正常工作时这条路自动关闭（见 ShouldUseRawFallback）。
                 *
                 * ⚠ 判据是「钩子**不在本进程**」，不是「宿主已就绪」。
                 * 提权模式下宿主只是注入中继（不装钩子），钩子留在本进程，
                 * `_hookHostReady` 却是 true —— 旧判据会把兜底整条关掉，
                 * 钩子一被摘就"引擎一个键都收不到"（Qbar 里别名完全没反应）。
                 *
                 * 同时把"钩子计数没动期间看到的按键"记下来：万一钩子真的静默了，
                 * 流量看护会把这串键补喂给引擎（见 CheckHookTraffic）。 */
                if (!Engine.HookDelegatedToHost)
                {
                    lock (_rawSilentGate)
                    {
                        long hookCount = Engine.KeyEventCount;
                        if (hookCount != _rawSilentHookCount)
                        {
                            /* 钩子在这期间动过：这些键已经进过引擎，不能补喂。 */
                            _rawSilentHookCount = hookCount;
                            _rawSilentKeys.Clear();
                        }
                        /* ★ 2026-12-04（BUG-01）：**注入键不进补喂名单**。
                         *
                         * `SendInput` 注入的键盘事件**会**产生 `WM_INPUT`，且
                         * `RAWINPUTHEADER.hDevice` 为 NULL → `physical == false`。
                         * 补喂是"重放历史"，把我们自己注入的键（展开别名时那一长串字符
                         * 与退格）重放一遍，等于自己吃自己的输出：片段缓冲里会出现我们
                         * 的正文、正文里含触发词时下一颗空格会**再展开一次**（自激）。
                         *
                         * `physical` 是全链路唯一能区分「我们/别的程序注入」与「用户真按」
                         * 的信号（见 KeyboardDeviceTracker.KeyObserved）。
                         * 远程桌面不受影响：它的键 `hDevice` 指向 `ROOT\RDP_*` 虚拟设备，
                         * `DeviceKeyOf` 能解析出标识 → `physical == true`。 */
                        if (physical && _rawSilentKeys.Count < 128)
                        {
                            /* ★ 1.9.20：补喂名单带**同一个**物理事件编号（pkt），
                             * 不再自己另发一个序号 —— 补喂是"同一颗键的第三次投喂"，
                             * 必须能被录制器认出来是同一颗，否则"钩子静默后补喂"
                             * 会把 Raw 直录已经记过的那一颗再记一遍。
                             * 单调性不变（pkt 同样单调递增），`_rawReplayedThroughSeq`
                             * 的比较语义一个字都不用改。 */
                            _rawSilentKeys.Add(new RawReplayPolicy.PendingKey(
                                vk, down, pkt, Environment.TickCount64));
                        }
                    }
                    Engine.FeedFromRaw(vk, down, physical, pkt);
                }
            };
            StartHookTrafficWatch();
            StartHookProbe();

            /* 诊断：完整启动完成后再跑捕获窗自检。 */
            if (Core.CaptureSelfTest.Requested)
            {
                Core.CaptureSelfTest.Requested = false;
                _dispatcher.BeginInvoke(new Action(Core.CaptureSelfTest.RunInApp));
            }
        }
        else
        {
            Engine.PhysicalKeys = null;
            _deviceTracker.Dispose();
        }

        /* 锁屏 / 睡眠唤醒 / 会话切换期间低级键盘钩子不在链上：触发键的抬起没人收，
         * 回来不能还停在"按住"（否则松开触发键后左右键照样拖窗口 / 改大小）。
         * 与 K3 的修饰键复位同一个理由。 */
        Core.Input.InputSafety.SessionBecameActive += reason =>
        {
            try { HoldDrag.ReleaseTrigger(reason); }
            catch (Exception ex) { CoreLog.Swallow(ex, "会话恢复后复位按住拖拽触发键"); }
        };

        /* 按应用自动启用层：监听前台窗口，命中规则就把对应层设为叠加层。
         * 只记进程名（隐私），命中失败不影响任何既有功能。 */
        _foreground = new ForegroundWatcher();
        _foreground.Changed += OnForegroundChanged;
        if (!_foreground.Start())
        {
            _foreground.Dispose();
            _foreground = null;
        }
        Engine.CapsHeldChanged += held => _dispatcher.BeginInvoke(() => CapsHeldChanged?.Invoke(held));
        // 反馈模式：每次组合键触发都在屏幕上闪一下动作名，
        // 便于确认“按键到底有没有被识别”。
        //
        // 这里**不再**套一层 BeginInvoke：ToastWindow 内部会自己调度到界面线程，
        // 并且只保留最新一条。外面再套一层的话，连按时会排出一长串回调，
        // 每个都去改同一条窗口 —— 等于把"覆盖"退化成"排队覆盖"，
        // 界面线程忙时看起来就是提示慢半拍。
        Engine.ActionTriggered += action =>
        {
            if (!Settings.Global.ShowActionFeedback) return;
            string title = Actions.Get(action)?.Title ?? action;
            ToastWindow.Show(title, "feedback");
        };

        WireEvents();

        // 剪贴板：用 AddClipboardFormatListener 的消息驱动，取代上游 900ms 轮询
        _clipboard = new ClipboardWatcher(OnClipboardChanged);
        _watchdog = new HookWatchdog(Engine, _dispatcher, message => Notify(message));
    }

    /// <summary>
    /// 补订用的单次定时器。**必须挂在字段上**（2026-12-04）。
    ///
    /// 以前它是方法里的局部变量 + 一句 `GC.KeepAlive(timer)`：那句只保证"到这一行为止还活着"，
    /// 方法一返回就没根了 —— `System.Threading.Timer` 不被运行时钉住，GC 一收就 Dispose，
    /// 回调永远不来。表现正是"平滑滚动整场会话没反应"，而且只在**偶发**的一次 GC 后出现，
    /// 极难复现。挂到字段上，下一次排期时把上一个停掉即可。
    /// </summary>
    private System.Threading.Timer? _scrollAttachTimer;

    /// <summary>
    /// 按住拖拽的触发键钩子（只装键盘的托管实例）：开关打开且还没建时才起一条。
    ///
    /// 为什么必须单独一条：手势共用那条是 `Start(mouseOnly: true)` 起的，只装 WH_MOUSE_LL，
    /// `KeyEvent` 永远不会触发；hook-host 模式下键盘钩子又装在宿主进程里，主进程的引擎钩子
    /// 没装；即便本进程装的是原生 iphook，它的回调也忽略 C# `KeyEvent` 的吞键返回值。
    /// 只有这条自己装的键盘钩子能让「触发键按下/抬起 + 吞键 + 设备范围过滤」在两种权限拓扑下
    /// 走同一套语义。开关关着时不起，避免给不用该功能的用户常驻多一条钩子。
    /// </summary>
    private void EnsureHoldDragKeyHook()
    {
        if (_holdDragKeyHook is not null) return;
        try
        {
            if (Settings?.HoldDragEnabled != true) return;
            var hook = new Core.Input.KeyboardHook();
            hook.Start(mouseOnly: false, keyboardOnly: true);
            _holdDragKeyHook = hook;
            CoreLog.Info($"[按住拖拽] 触发键键盘钩子已启动（{hook.BackendName}，installed={hook.HookInstalled}）");
        }
        catch (Exception ex) { CoreLog.Swallow(ex, "启动按住拖拽键盘钩子"); }
    }

    /// <summary>
    /// 把手势钩子补订到平滑滚动上（见构造处的说明）。
    /// 每秒试一次，最多 10 次；成功就停，失败留一行日志。
    /// </summary>
    private void RetryScrollAttach(int attempt)
    {
        try
        {
            /* ★ 2026-12-04：判据从「`Hook` 非 null」改成「**鼠标钩子真的装着**」。
             *
             * G5 之后 `Hook` 有两个层次：对象在 ≠ 表装着。`MouseHookInstalled` 才是
             * "滚轮事件真的会喂进来"的判据 —— 全仓只有一处 `ScrollWheelEvent?.Invoke`，
             * 就在进程内那条 WH_MOUSE_LL 的泵里（钩子宿主只接管键盘，见 HookHost）。
             *
             * 只看"对象非 null"的后果：`Gestures.Attach()` 里 `Start(mouseOnly:true)`
             * 装失败（别的鼠标钩子先占、桌面临时不可用）时对象照样存在，这里就判"补上了"、
             * 订死在一只没有事件的钩子上；而 `Scroll.Installed` 随即为 true，
             * 设置页显示"已接上"，用户那边一格都没平滑过，日志里一个字都没有。
             * 现在"没装上"和"还是 null"一样算没准备好，并且顺手让它重装一次。 */
            if (Gestures.Hook is { MouseHookInstalled: true } hook)
            {
                Scroll.Attach(hook);
                HoldDrag?.Attach(hook, _holdDragKeyHook);
                if (attempt > 0)
                    CoreLog.Info($"平滑滚动：第 {attempt} 次重试把订阅补上了（之前钩子没建起来/没装上）");
                StopScrollAttachTimer();
                return;
            }
            if (attempt >= 10)
            {
                CoreLog.Warn("平滑滚动：手势鼠标钩子 10 秒内都没装上，本次会话不会平滑（滚轮按原样交给系统）");
                StopScrollAttachTimer();
                return;
            }
            /* 没装上就再装一次：`EnsureMouseHook` 只在自己装的钩子 `MouseHookInstalled == false`
             * 时才 Restart（幂等，不会去动引擎那颗），正好是这里要的。 */
            Gestures.EnsureMouseHook();
        }
        catch (Exception ex) { CoreLog.Swallow(ex, "补订平滑滚动"); }

        StopScrollAttachTimer();
        _scrollAttachTimer = new System.Threading.Timer(_ =>
        {
            try { _dispatcher.BeginInvoke(() => RetryScrollAttach(attempt + 1)); } catch { }
        }, null, 1000, System.Threading.Timeout.Infinite);
    }

    /// <summary>停掉上一次排的补订（幂等；没排过就什么都不做）。</summary>
    private void StopScrollAttachTimer()
    {
        System.Threading.Timer? timer = _scrollAttachTimer;
        _scrollAttachTimer = null;
        if (timer == null) return;
        try { timer.Dispose(); } catch (Exception ex) { CoreLog.Swallow(ex, "停补订定时器"); }
    }

    private void WireEvents()
    {
        // 注意：这里必须用 lambda 包一层（原因见下）。
        // 而且要把引擎关键字传下去：qbar:<引擎> 动作绑定到按键后，
        // 按下去弹出的 Qbar 要**默认用那个引擎**搜索。
        /* 兜底接管后按键吞不掉：提示一次，避免用户以为"长按 Tab 一边切层一边跳焦点"是 bug。 */
        /* 别名展开时记一次使用次数：只请求防抖保存，不打断当前输入。 */
        Engine.SnippetUsed += () =>
        {
            try { SettingsStore.RequestSave(Settings); } catch { }
        };

        Engine.RawFallbackDegraded += () => _dispatcher.BeginInvoke(new Action(NotifyRawFallbackDeferred));

        Context.QbarRequested += engineKey =>
            _dispatcher.BeginInvoke(() => ShowQbar(EnginePrefill(engineKey)));
        /* 带过滤器的打开请求（「Qbar 搜索」分类的 qfilter:<Id>）：
         * 面板要挂 chip，不能靠 EnginePrefill 那条字符串协议。 */
        Context.QbarFileSearchRequested += (filterId, query) =>
            _dispatcher.BeginInvoke(() => ShowQbarFileSearch(filterId, query));
        /* 带词的查词请求（「Qbar 搜索」分类的 qdict.lookup）：同样不走字符串预填 ——
         * 面板要把 ol 变成 chip，后面的输入才会被当成"要查的词"而不是文件名。 */
        Context.QbarDictionaryRequested += word =>
            _dispatcher.BeginInvoke(() => ShowQbarDictionary(word));
        Context.MathBoardRequested += () => _dispatcher.BeginInvoke(() => ShowMathBoard());
        Context.SettingsRequested += () => _dispatcher.BeginInvoke(() => ShowMainWindow());
        Context.HelpRequested += () => _dispatcher.BeginInvoke(() => ShowMainWindow("help"));
        Context.ClipboardHistoryRequested += () => _dispatcher.BeginInvoke(() => ShowClipboardHistory());
        Context.ReloadRequested += () => _dispatcher.BeginInvoke(() => ReloadAll());
        /* 「退出软件」动作（默认 Caps+Backspace）：和托盘 → 退出走同一条收尾路径。
         * 重建索引期间要先确认一句 —— 否则用户按一下快捷键就把这一轮扫盘掐了，
         * 而且（旧版）屏幕上还有一句"已在后台重建"在骗他。 */
        Context.QuitRequested += () => _dispatcher.BeginInvoke(new Action(() =>
        {
            if (!ExitGuard.ConfirmExitWhileIndexing()) return;
            ExitApp();
        }));
        Context.ToggleEnabledRequested += () => _dispatcher.BeginInvoke(() => ToggleEnabled());
        Context.ScreenshotRequested += () => _dispatcher.BeginInvoke(() => Context.Screenshot());
        Context.MacrosRequested += () => _dispatcher.BeginInvoke(() => ShowMainWindow("macros"));
        Context.LuaScriptsRequested += () => _dispatcher.BeginInvoke(() => ShowLuaScripts());
        Context.GestureMenusRequested += () => _dispatcher.BeginInvoke(() => ShowGestureMenus());
        /* 动作「附加菜单」（基础分类）：和键盘唤出同一条路径，位置在鼠标处。 */
        Context.AttachMenuRequested += () => _dispatcher.BeginInvoke(() => Gestures.OpenAttachMenuFromAction());
        Context.GestureMenuRequested += id => _dispatcher.BeginInvoke(() => ShowGestureMenu(id));

        /* v1.5.1：附加菜单顶部的两个入口。识别要读别的进程、收藏要写设置，
         * 都属于"宿主才知道怎么办"的事；ActionContext 只把"用户点了"传出来。 */
        Context.FavoriteForegroundFileRequested += () => BeginFavoriteForegroundFile();
        Context.RevealForegroundFileRequested += () => BeginRevealForegroundFile();
    }

    /// <summary>宏录制器（长驻 AppHost，页面重建也不会丢）。</summary>
    public Core.Macro.MacroRecorder MacroRecorder { get; } = new();

    /// <summary>
    /// 设置/清除引擎上的录制器，并同步宿主的 Suspended 状态。
    /// 只改主进程会让宿主继续执行热键，录制时按 Caps+Q 仍会弹面板。
    /// </summary>
    public void SetMacroRecorder(Core.Macro.MacroRecorder? recorder)
    {
        Engine.MacroRecorder = recorder;
        if (_hookHostReady)
            SendHookHostCommand(recorder != null ? "SUSPEND 1" : "SUSPEND 0");

        /* ★ 1.9.18：录制期间探针会被跳过（`ProbeHookOnce` 里改成 15~30 秒一轮、
         * 既不注入也不重装）。录制一结束就把节奏复位，别让"跳过"的副作用
         * 留到录制之后 —— 常态是 60 秒一轮。
         * 顺手把连续失败计数清零：录制这段窗口本来就没在判断，之前攒的失败次数
         * 不该让录制刚结束就背上 30/60 秒的退避。 */
        if (recorder == null)
        {
            _probeFailures = 0;
            _probeSkipLogged = false;
            SetProbeInterval(TimeSpan.FromSeconds(60));

            /* ★ 1.9.18（R1）：录制期间被挂起的钩子重装，在这里补做。
             *
             * 录制时 `CheckHookTraffic` 只 `_reinstallPending = true` 而不动手 ——
             * 重装会空一次钩子链、`ResetTriggerState("钩子重装")` 还会打断正在录的键序。
             * 录制一结束就没有理由再拖：这一步做完，`hooks` 才算真的兑现了
             * CHANGELOG 里那句"录制期间不探针、不重装（结束后补做）"。
             *
             * 顺序：先复位探针节奏（上面三行），再补重装 —— 反过来会让刚装好的钩子
             * 立刻被 30/60 秒的退避节奏罩住，用户等不到验证。 */
            if (_reinstallPending)
            {
                /* 标志位**在这里（界面线程）同步清掉**：清除动作不能跟着后台跑 ——
                 * 后台线程还没被调度时，流量巡检又判一次"钩子漏键"就会重复挂起。 */
                _reinstallPending = false;
                _reinstallDeferredLogged = false;

                /* ★ 1.9.18（R-new-4）：真正动手的部分丢到后台。
                 *
                 * 这个文件在 `CheckHookTraffic` 那里就是**因为**"`RestartHook` 最坏 3 秒"
                 * 才把巡检挪到后台的（走到"钩子线程已死 → `Stop(); Sleep(80); Start()`"
                 * 时那段等待在内），补做没理由例外：界面线程在这里卡住，用户点了
                 * "停止录制"之后窗口就没反应了。
                 * 后台里用到的三个入口巡检本来就在后台调（`CoreLog.Info` /
                 * `SendHookHostCommand` / `Engine.RestartHook`），不需要额外加锁。 */
                _ = Task.Run(() =>
                {
                    CoreLog.Info("录制结束，补做挂起的钩子重装（录制期间判定钩子漏掉了物理按键）");
                    try
                    {
                        /* 分支必须和 `CheckHookTraffic` 里一致：`Engine.RestartHook()` 在
                         * 钩子已交给宿主时是**空操作**（那里专门 `if (HookDelegatedToHost) return`
                         * —— 否则会装出第二个钩子，"按一下打开两个程序"）。 */
                        if (HostOwnsHook) SendHookHostCommand("REHOOK");
                        else Engine.RestartHook();

                        /* ★ 1.9.18（R-new-1）：补做也是一次**真正发生的重装**，两道刹车
                         * 必须一起记账，否则：
                         *   · `RawReplayPolicy.ShouldRestartHook`（30 秒限频）对新装上的钩子
                         *     不生效 —— 补做完 3~6 秒后流量巡检若仍判"钩子漏键"会立刻再装一次，
                         *     正是这个限频要防的"连着重装 = 每分钟固定漏几次"；
                         *   · `_hookHeals` 永不自增 → "一场会话最多两次"对"边录边坏"的用户失效
                         *     （录 10 次就重装 10 次）。
                         * 这两句刻意放在真正动手**之后**：try 里失败（抛异常）不该被记成一次成功。
                         * 巡检那条路的 `HostOwnsHook` 分支本来就不更新 `_lastHookRestartMs`，
                         * 这里是新增的补做路径，不改那条既有行为。 */
                        _lastHookRestartMs = Environment.TickCount64;
                        _hookHeals++;
                    }
                    catch (Exception ex) { CoreLog.Swallow(ex, "补做挂起的钩子重装"); }
                });
            }
        }
    }

    /// <summary>
    /// 开启 / 关闭宏录制。
    /// 开启后引擎会把所有真实按键透传给录制器（不影响正常输入）。
    /// </summary>
    [Obsolete("请直接使用 MacroRecorder 属性")]
    public void EnableMacroRecording(Core.Macro.MacroRecorder recorder)
    {
        Engine.MacroRecorder = recorder;
    }

    /// <summary>
    /// 让「按键映射」页切到指定层（从层管理页跳转时用）。
    /// 页面尚未创建时会记住目标层，等页面初始化时再应用。
    /// </summary>
    public void SelectKeysLayer(int layerId)
    {
        _pendingKeysLayer = layerId;
        // 按键映射页已经创建过就直接切；否则等它 Initialize 时再应用
        if (Windows.MainWindow.Instance?.GetPage("keys") is Views.KeysView kv)
            kv.SelectLayerById(layerId);
    }

    /// <summary>
    /// 待应用的按键映射层。0 = 没有待处理项。
    ///
    /// 用 0 当"无"的哨兵而不是 1：层 ID 从 1 开始，
    /// 早先用 1 当默认值导致"跳转到第 1 层"这个请求被当成空操作吞掉，
    /// 用户从层管理页点第 1 层的"编辑按键"时不会切层。
    /// </summary>
    private int _pendingKeysLayer;

    /// <summary>把 AppHost 记住的目标层应用到 KeysView（页面刚创建时调用）。</summary>
    public void ApplyPendingKeysLayer(Views.KeysView view)
    {
        if (_pendingKeysLayer <= 0) return;
        view.SelectLayerById(_pendingKeysLayer);
        _pendingKeysLayer = 0;
    }

    public void Start()
    {
        /* 启动就先清理"空壳动作"（选了『自定义按键』『输入文本』等分类，
         * 但参数一个都没填的绑定）。
         *
         * ⚠ 这一句以前只挂在 ReloadAll()（托盘「重新加载配置」）里，
         * 而启动根本不走 ReloadAll —— 于是用户那条 caps_2→customKey 空壳记录
         * 在我加了清理逻辑之后**依然**每次重启都还在。必须在启动路径上也调一次。 */
        /* 先看上次有没有正常退出。
         * 崩溃 / 被任务管理器结束后，用户看到的只是"热键好像不管用了"，
         * 而日志里到底有没有线索全靠运气 —— 这个标记能直接告诉他"上次是异常退出"。 */
        /* 诊断模式（--selftest / --render / --dump-bindings …）都是跑完就 Environment.Exit，
         * 它们写下的标记没人去清 —— 那样下次正常启动就会虚假地提示"上次没有正常退出"。
         * 所以诊断模式下不参与这套标记。 */
        /* 老版本留下的明文数据（usage.json / 日志 / 绑定快照）在启动时统一加密，
         * 幂等：已经是密文的文件直接跳过。 */
        Core.Security.LocalDataProtection.MigrateAll();

        bool unclean = !Core.CliFlags.IsDiagnostic(Environment.GetCommandLineArgs().Skip(1))
                       && Core.Health.CrashGuard.MarkRunning(AppPaths.DataDir);

        /* 上一次没正常退出：把上一轮日志的尾巴另存一份，方便直接发给开发者。 */
        /* 启动体检：如果配置里有"把修饰键本身换掉"的改键（Ctrl→Alt 这类），
         * 用户很容易根本没意识到 —— 表现是"Ctrl+C 变成 Alt+C""快捷键全不对"。
         * 只在第一次问，选"保留"就不再打扰。 */
        if (unclean) Core.Health.CrashGuard.SaveContext(AppPaths.DataDir, CoreLog.LogPath);

        ResetIncompleteCustomKeys();
        if (ClearStaleNotes(Settings) > 0) SettingsStore.RequestSave(Settings);

        /* 合并重复手势（同签名 + 形状 ≤2%），保留使用次数最多的那条。
         *
         * "设置就绪"就在这里：比它更早（构造函数里）界面还没起来、提示弹不出去；
         * 比它更晚（GestureService 的 ApplicationIdle 初始化）就得等一个空闲轮，
         * 而那一轮之前用户可能已经画了一笔、撞上"命中列表靠前那条"的老问题。
         *
         * 只在真删了东西时保存 + 弹一条提示；没有重复项时这一步什么都不做
         * （见 MergeDuplicateGestures）。 */
        MergeDuplicateGestures("启动");

        /* 前缀符号改成"只认一个"之后，老配置（;mail 之类）要自动迁就一下。 */
        if (InferSnippetPrefix(Settings) is char inferred)
        {
            /* 绑定内容变了：让引擎的层绑定缓存失效（它按 List 实例 + 条数判断，
         * "恢复默认"是清空后原地重填，可能沿用旧缓存）。 */
        Settings.Global.BindingsVersion++;

        SettingsStore.RequestSave(Settings);
            CoreLog.Info($"文本片段：按已有触发词把前缀符号设为「{inferred}」");
        }

        /* 先起"钩子宿主"：它是个最小进程（不建界面、不做同步），装钩子的可靠性
         * 远高于本进程 —— 完整进程的 GC 停顿会把钩子回调拖过系统的 300ms 限制，
         * 导致钩子被静默摘掉（实测根因）。拿不到 READY 就退回自己装钩子。 */
        /* 宿主进程通过环境变量继承"是否追踪按键"（--trace 只设了主进程的开关，
         * 而钩子在宿主里）。 */
        if (Environment.GetCommandLineArgs().Any(a => a.Equals("--trace", StringComparison.OrdinalIgnoreCase)))
            Environment.SetEnvironmentVariable("CLP_TRACE", "1");

        bool hookHostReady = StartHookHost();

        /* 启动头两秒不许注入：这是"启动后莫名打出一个字母"的物理保险。
         * 钩子探针走 TapUntagged（直连 SendInput），不受影响。 */
        Core.Input.InputSender.QuietUntil = DateTime.Now.AddSeconds(2);

        Engine.Start(installHook: !hookHostReady);
        if (Settings.Global.ShowTrayIcon) CreateTray();

        /* 正文索引进度：右下角常驻一条，建完换完成提示（见 IndexProgressToast）。 */
        try { Core.Qbar.Content.ContentIndex.ProgressChanged += OnContentIndexProgress; }
        catch (Exception ex) { CoreLog.Swallow(ex, "订阅正文索引进度"); }

        /* 文件对话框浮层：装 WinEvent 监听 + 热键。诊断模式（--selftest/--render…）
         * 一律不装 —— 它们没有真实桌面，装了只会和自检互相干扰。 */
        if (!Core.CliFlags.IsDiagnostic(Environment.GetCommandLineArgs().Skip(1)))
        {
            try { FileDialogBar.Start(); }
            catch (Exception ex) { CoreLog.Swallow(ex, "启动文件对话框浮层"); }

            /* ★ 2026-12-03：**不再开机预热文件对话框浮层**（v1.7.82）。
             *
             * 预热（建窗 → Show → UpdateLayout → Hide）能让第一个对话框的浮条
             * 少等 30–50 ms，但它会把"本进程第一次中文字体/字形布局"这件事
             * 提前到开机时付掉：实测提交 +54 MB、专用工作集 +37 MB，而多数用户
             * 可能一整天都不打开一次文件对话框。
             *
             * 现在由 FileDialogBarService 按需建窗（首次对话框出现时），
             * 并在收起 2 分钟后自动关窗回收（见该服务的 BarIdleTimeout）。
             * 功能与外观不变，只是把成本从"开机预付"改成"用到才付、不用就还"。 */

            /* 建议采集同样是"后台线程 + 懒加载"：Start() 立刻返回，
             * 首屏靠缓存，第一次真采集在后台跑完再发 Changed。 */
            try { Suggestions?.Start(); }
            catch (Exception ex) { CoreLog.Swallow(ex, "启动搜索前建议"); }
        }

        /* 启动善后：上一次如果被强杀/崩溃，系统里可能还留着"按下去没抬起来"的
         * 修饰键或鼠标键（表现是 Win 粘住、点击变成多选、鼠标像一直按着）。
         * 等钩子系统就绪后再补发抬起 —— 太早会和我们自己的注入撞在一起。 */
        /* 渲染/自检/诊断这些无人值守的模式不启用巡检：
         * 它们会在没有真实按键的情况下长时间空转，补发抬起反而会
         * 和截图用的布局泵互相卡住（实测 --render 会卡在 keys 页）。 */
        bool headless = Environment.GetCommandLineArgs().Any(a => a is
            "--render" or "--render-diag" or "--selftest" or "--diag" or "--osd" or "--hooktest");

        var healTimer = new System.Windows.Threading.DispatcherTimer { Interval = TimeSpan.FromSeconds(2) };
        healTimer.Tick += (_, _) =>
        {
            healTimer.Stop();
            try
            {
                if (Core.Input.InputSender.InjectCount > 0)
                    CoreLog.Warn($"[注入] 启动 2 秒内共注入 {Core.Input.InputSender.InjectCount} 次，最后一次：{Core.Input.InputSender.LastInjectSummary}");

                string held = Core.Input.InputSafety.DescribeHeld();
                Core.Input.InputSafety.ReleaseAll();
                if (held.Length > 0) CoreLog.Warn($"启动善后：补发抬起 {held}");

                /* G5（2026-12-03）：引擎的鼠标钩子这会儿已经装好了 ——
                 * 把手势服务自建的那条换掉（本机模式下两条 WH_MOUSE_LL 是重复的）。
                 * 切换成功要把平滑滚动重新挂到新钩子上，否则它还订阅着已销毁的那条。 */
                if (Gestures.TryShareEngineMouseHook())
                {
                    Scroll.Attach(Gestures.Hook);
                }
            }
            catch (Exception ex) { CoreLog.Swallow(ex, "启动善后"); }
        };
        if (!headless) healTimer.Start();

        /* K3：锁屏 / 切换用户 / 睡眠唤醒之后复位修饰键。
         * 那段时间钩子不在链上，"Ctrl 按着"这一位没人清 —— 回来就是"Ctrl 粘住"。 */
        if (!headless)
        {
            try { Core.Input.InputSafety.InstallSessionWatch(); }
            catch (Exception ex) { CoreLog.Swallow(ex, "安装会话事件监听"); }
        }

        /* 管理员模式：把"走哪条注入路线"写进日志，并且**只提示一次**边界在哪里。
         * 提示标记落在数据目录（elevation-hint.txt），所以要换回普通权限之前
         * 只会看到这一次 —— 不能每次开机都唠叨一遍。 */
        try
        {
            bool elevatedNow = Core.App.ElevationState.Elevated;
            if (elevatedNow)
            {
                CoreLog.Warn("[权限] 以管理员身份运行；注入路线："
                             + Core.App.ElevationState.RouteName(Core.App.ElevationState.Route)
                             + (hookHostReady ? "（钩子委托给宿主进程）" : "（钩子在本进程）"));
            }

            if (!headless && Core.App.ElevationNotice.ConsumeOnce(elevatedNow))
            {
                CoreLog.Warn("[权限] " + Core.App.ElevationNotice.Text);
                Notify(Core.App.ElevationNotice.Text);
            }
        }
        catch (Exception ex) { CoreLog.Swallow(ex, "管理员模式提示"); }

        /* 粘键巡检：20 秒没有任何按键、但系统仍认为修饰键/鼠标键按着 → 补发抬起。 */
        var stuckWatch = new System.Windows.Threading.DispatcherTimer { Interval = TimeSpan.FromSeconds(5) };
        stuckWatch.Tick += (_, _) =>
        {
            long last = Engine.LastKeyActivityMs;

            /* 放到后台线程：补发抬起要进 user32，绝不能占着界面线程。 */
            _ = System.Threading.Tasks.Task.Run(() =>
            {
                try
                {
                    /* 先看改键账本：源键早就松开、目标键还按着 → 立刻松开。
                     * 这一步和下面的粘键巡检互补：改键的抬起丢失时，
                     * 系统里"按着"的其实是目标键（比如 Alt），而不是用户按的源键。 */
                    Engine.ReleaseStaleRemaps();

                    /* 修饰键账本兜底：只在我们没有正在播宏的时候做 ——
                     * 宏可以合法地按住修饰键很久。 */
                    if (Engine.MacroPlayer?.IsPlaying != true)
                        Core.Input.InputSender.ReleaseStaleModifiers();

                    Core.Input.InputSafety.HealIfStuck(last, out _);
                }
                catch (Exception ex) { CoreLog.Swallow(ex, "粘键巡检"); }
            });
        };
        if (!headless) stuckWatch.Start();

        /* 快速纠偏：只在"刚刚注入过"的 3 秒窗口里工作。
         *
         * 判据：系统认为某个修饰键按着，但引擎**没收到过它的真实按下**
         * → 那它只可能是我们注入的组合键漏了抬起。
         * 立刻补发抬起，而不是等 20 秒巡检 —— 用户对"Ctrl 卡住"的体感是即时的。 */
        var leakWatch = new System.Windows.Threading.DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
        leakWatch.Tick += (_, _) =>
        {
            try
            {
                if ((DateTime.Now - Core.Input.InputSender.LastInjectAt).TotalSeconds > 3) return;

                foreach (int vk in Core.Input.InputSafety.WatchedModifiers)
                {
                    if (!Core.Input.InputSafety.IsDown(vk)) continue;

                    /* 只松"我们自己按下、却没抬起"的键。
                     * 用户自己按住的 Ctrl/Alt 不能被误判 —— 那会把正在进行
                     * 的 Ctrl+C 直接打断（手势工具复制失败的典型原因）。 */
                    if (!Core.Input.InputSender.ShouldAutoRelease(vk, Engine.IsPhysicallyDown(vk))) continue;

                    Core.Input.InputSafety.ReleaseKey(vk);
                    CoreLog.Warn($"[注入] 发现漏抬起的修饰键 {Core.Input.KeyName.NameOf(vk)}，已补发抬起");
                }
            }
            catch (Exception ex) { CoreLog.Swallow(ex, "修饰键纠偏"); }
        };
        if (!headless) leakWatch.Start();

        /* 上次异常退出：等托盘/OSD 就绪后再提示一句。
         * 不放进启动关键路径（通知失败也不影响功能），也只在真的异常时出现。 */
        /* 启动 60 秒后回收一次工作集：这时启动期的临时对象都已释放，
         * 回收才有意义（刚启动就收会把还要用的页面也赶出去）。 */
        var trimTimer = new System.Windows.Threading.DispatcherTimer { Interval = TimeSpan.FromSeconds(60) };
        trimTimer.Tick += (_, _) =>
        {
            trimTimer.Stop();

            /* 只在"用户看不见界面"时回收：窗口开着的时候做压缩式 GC 会让输入卡一下，
             * 省下来的那几十 MB 不值得拿手感去换。 */
            if (_main is { IsVisible: true } && _main.WindowState != WindowState.Minimized) return;
            TrimWorkingSet();
        };
        trimTimer.Start();

        if (unclean)
        {
            var tip = new System.Windows.Threading.DispatcherTimer { Interval = TimeSpan.FromSeconds(3) };
            tip.Tick += (_, _) =>
            {
                tip.Stop();
                Notify(Loc.T("上次没有正常退出。如果热键或剪贴板异常，去「测试」页看诊断。"));
            };
            tip.Start();
        }
        _clipboard.Start();
        _watchdog.Start();
        EnsureWakeWindow();

        /* 「选中即捕获」：监听用户的 Ctrl+C。
         *
         * 这是**主力取词通道**。主动取词（UIA / WM_COPY / SendInput）
         * 在 Electron / Chromium 上全部不可靠 —— 实测确认：
         * Edge 拒绝 UIA 访问、Chromium 过滤合成输入。
         * 但用户**真实按下**的 Ctrl+C 谁都拦不住，
         * 我们只要在旁边看着剪贴板序号变化就能拿到选区。 */
        try
        {
            _selectionWatcher ??= new Core.Text.SelectionWatcher();
            Context.SelectionWatcher = _selectionWatcher;

            /* ★ 1.9.21：把宿主**这唯一一个** SelectionWatcher 交给宏播放器。
             *
             * 宏里的 `capture`（取值步骤）与 `selection` 条件都要读「用户最近选中的文字」。
             * 播放器自己 new 一个是不行的：它会在播放线程里再装一套钩子/监听，
             * 而 SelectionWatcher 顶部那条实测结论写得很清楚 —— 第二个低级钩子会把整条输入链拖住。
             * 未接线时播放器的兜底是「主动取词」（UIA / WM_COPY / SendInput 探查），
             * 在 Chromium / Electron 系里基本拿不到字（Edge 拒绝 UIA、Chromium 过滤合成输入），
             * 于是 capture=selection 会静默空着 —— 功能看起来"能用"，实际永远取不到值。
             *
             * 剪贴板历史同理：播放器不持有 ClipboardService（那个类自己会装剪贴板监听），
             * 只接一个"按需读"的函数，读的是宿主那份已经跑着的实例。 */
            Context.MacroPlayer.SelectionWatcher = _selectionWatcher;
            Context.MacroPlayer.ClipboardHistorySource = () => Clipboard.History;

            if (Environment.GetEnvironmentVariable("CLP_NO_SELECTION") != "1") _selectionWatcher.Start();
        }
        catch (Exception ex) { CoreLog.Warn("选区监听启动失败：" + ex.Message); }

        ApplyStartupSetting();

        /* 预热亮度横条：把窗口和 HWND 提前建好。
         *
         * 冷启动时 new Window() + 建 HWND 要 50~120ms，第一次按亮度键
         * 会明显慢半拍（横条比手慢）。这里放到界面线程空闲时做，
         * 开机那一下的热路径不受影响。 */
        _dispatcher.BeginInvoke(
            System.Windows.Threading.DispatcherPriority.ApplicationIdle,
            new Action(() => UI.Windows.OsdWindow.Warmup()));

        /* 顺便把亮度通道也探一次（WMI / DDC 探测要几百毫秒）。
         *
         * 不预热的话，"本次启动后第一次按亮度键"会先卡在探测上，
         * 横条要等半秒才出来。放到后台线程做，开机那一下完全无感。 */
        Task.Run(() =>
        {
            try { Core.Windows.BrightnessService.IsSupported(); }
            catch (Exception ex) { CoreLog.Warn("亮度通道预热失败：" + ex.Message); }
        });

        /* 音频接口必须在**动作队列这条 STA 线程**上建。
         *
         * COM 指针是 apartment 绑定的，让界面线程（设置页要显示"系统步进"）
         * 抢先创建的话，动作队列之后就在跨线程用别人的指针 —— 未定义行为。
         * 这里开机就在队列上问一次，把归属线程和步进缓存定下来，
         * 顺便让第一次按音量键少一次建枚举器的开销。 */
        _queue.Post(() =>
        {
            try { Core.Windows.VolumeService.StepPercent(); }
            catch (Exception ex) { CoreLog.Warn("音频接口预热失败：" + ex.Message); }
        });

        CoreLog.Info($"{AppInfo.ProductName} 已启动（管理员：{ElevationHelper.IsElevated}）");
        /* ★ Wave L-10（2026-12-17）：启动时把"跑的是哪份 exe"写进日志（路径/写入时间/大小/版本）。
         * 以后翻日志就能一眼确认这次复测用的是不是刚换进去的那份二进制，
         * 不用再靠进程启动时间去猜（16:23 现场就是这么才确认旧实例没退）。 */
        try
        {
            CoreLog.Info($"[构建] {BuildIdentity.Describe(BuildIdentity.CaptureOwn())} PID={Environment.ProcessId}");
        }
        catch (Exception ex) { CoreLog.Swallow(ex, "记录构建标识"); }

        /* 设置文件读不出来时，用户看到的是"所有配置都没了"。
         * 日志里有 ERROR，但他不会去看 —— 必须主动说一句，
         * 而且要说清"原文件已另存"，否则他只会以为被删了。 */
        if (SettingsStore.LoadFailure is { } loadFailure)
            Notify(loadFailure);
    }

    /// <summary>设备追踪是否可用（Raw Input 注册成功）。界面据此提示"按设备改键不可用"。</summary>
    public bool DeviceTrackingAvailable => _deviceTracker?.IsRunning == true;

    /// <summary>前台变化：更新引擎的叠加层。</summary>
    private void OnForegroundChanged(string process)
    {
        /* 片段要按应用限定，必须每换一次前台就更新 ——
         * 所以放在下面的"层没变就返回"之前。 */
        string prev = Engine.ForegroundProcess;
        Engine.ForegroundProcess = process;

        /* ★ Wave L-9：前台从自家窗口（附加菜单 / Qbar / 设置页）切回别的程序时，
         * 用 Raw 物理状态对账一次。自家窗口在前台的那段时间提权时的低级钩子收不到
         * 投递给本进程窗口的输入，松开的触发键 / 修饰键只有 Raw 看得见 ——
         * 不核对的话层会带着"还按着"恢复，鼠标左右键全被吞（直到 Esc 或看门狗）。 */
        if (HotkeyEngine.IsOwnProcess(prev) && !HotkeyEngine.IsOwnProcess(process))
        {
            try { Engine.ReconcileTriggerWithPhysical("前台离开自家窗口"); }
            catch (Exception ex) { CoreLog.Swallow(ex, "前台切换：核对触发键"); }
            try { Engine.ReconcileModifiersWithPhysical("前台离开自家窗口"); }
            catch (Exception ex) { CoreLog.Swallow(ex, "前台切换：核对修饰键"); }
        }

        /* ★ 2026-12-03：前台换成**我们自己的窗口**（Qbar / 设置页 / 吐司 / 附加菜单）时，
         * 只更新 ForegroundProcess，**不动叠加层**。
         *
         * 为什么需要这一格：`ForegroundWatcher` 原来带着 `WINEVENT_SKIPOWNPROCESS`，
         * 本进程窗口成为前台时根本不通知（于是 `OwnWindowInputMode` 恒为 false，
         * 那条"自家窗口时改走 Raw Input"的兜底通道是死代码）。去掉那个标志后，
         * 打开 Qbar 会真的收到一条 `inputplus.exe` 的前台变更。
         *
         * 如果照旧往下走，后果是两个用户能直接看到的毛病：
         *   · 用户在 IDE（配了叠加层 3）里唤起 Qbar，`AppLayerRules.Match("inputplus.exe")`
         *     必然不命中 → `AppLayerId` 被清成 0 → 弹一次「已回到基础层」，
         *     关掉面板又弹一次「已切到第 3 层」。一次打字两个吐司，纯噪声；
         *   · 更要命的是叠加层状态被反复重置，用户"按住 Caps 再唤出面板"时
         *     手里的层和在 IDE 里不一样了。
         *
         * 所以"自己在前台"只表示**焦点被面板拿走了**，不代表用户换了工作程序 ——
         * 叠加层保持原样（也就是保持它在此前那个程序里的状态），面板关掉后
         * 前台回到那个程序时也不会再触发一次无谓的切换。 */
        if (HotkeyEngine.IsOwnProcess(process))
        {
            return;
        }

        int layer = AppLayerRules.Match(Settings.Global.AppLayers, process);
        if (layer == Engine.AppLayerId) return;

        Engine.AppLayerId = layer;

        /* 切层要有明确反馈：用户按下的键突然变成另一套功能，
         * 没有提示会以为是键盘坏了。 */
        if (layer > 0)
        {
            var layerName = Settings.Layers.FirstOrDefault(l => l.Id == layer)?.Name;
            Notify($"已切到 {LayerName.Display(layer, layerName)}");
        }
        else
        {
            Notify("已回到基础层");
        }

        CoreLog.Info(layer > 0
            ? $"按应用启用叠加层：{process} → 第 {layer} 层（只接管该层绑过的组合）"
            : $"离开按应用叠加层：{process}");
    }

    /// <summary>设置里改了规则后立刻重算，不用等下次切窗口。</summary>
    public void RefreshAppLayer() => _foreground?.Refresh();

    private void ApplyStartupSetting()
    {
        /* ★ 2026-12-03：数据目录被重定向（`INPUTPLUS_DATA` / `--selftest`）时**一行都不许动**。
         *
         * 自启项是**跟着 exe 路径**走的：`StartupManager.NeedsRepair` 看到任务指向的不是
         * 当前这个 exe 就重建，而"当前这个 exe"在一台机器上完全可能是
         * `...\bin\Release\...\InputPlus.exe` 或某个沙箱里的副本。
         *
         * 现场（2026-12-03，我自己踩的）：拿沙箱副本跑一次 e2e，用户的
         * `InputPlus` 计划任务就被改指向测试 exe —— 之后开机自启起的是构建产物，
         * 一旦那份 bin 被清理，用户的开机自启就变成一个指不到文件的死任务。
         * 这类"测试顺便改了用户系统状态"的副作用最难查（日志里只有一行
         * 「开机自启：使用计划任务」，看起来完全正常）。
         *
         * 判据用 `DataDirIsRedirected`：它同时覆盖 `--selftest` 的一次性目录和
         * `INPUTPLUS_DATA` 指定的沙箱，而用户正常使用（含便携版）两者都不成立。
         * 注意连 `MigrateLegacyValue()` 也要跳过 —— 它写的是 HKCU\...\Run，
         * 同样属于"用户系统状态"。 */
        if (AppPaths.DataDirIsRedirected)
        {
            CoreLog.Info("开机自启：数据目录被重定向（沙箱/自检），本次不读取也不改写自启项");
            return;
        }

        /* 先清理改名前的旧自启项。
         *
         * 软件从 CapsLock+ 改名后，老用户的机器上可能还留着一条指向
         * InputPlus.exe 的自启项 —— 那个文件已经不存在了，开机会弹错误。
         * 这一步必须在"判断是否需要同步自启"之前做。 */
        StartupManager.MigrateLegacyValue();

        /* 自启有两种载体：注册表（普通权限）与计划任务（管理员模式，登录静默提权）。
         * 由"是否管理员模式"决定，两者互斥。
         *
         * 只在**不一致**时才同步：避免每次启动都重建计划任务；
         * 但 exe 被挪过位置也算不一致（任务里记的是绝对路径）。 */
        if (StartupManager.NeedsRepair(Settings.Global.StartWithWindows, Settings.Global.RunAsAdmin))
            StartupManager.Sync(Settings.Global.StartWithWindows, Settings.Global.RunAsAdmin);
    }

}
