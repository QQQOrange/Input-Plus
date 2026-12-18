using InputPlus.Core.Macro;
using InputPlus.Core.Settings;
using InputPlus.Core.Windows;
using static InputPlus.Core.Interop.NativeMethods;

namespace InputPlus.Core.Input;

/// <summary>
/// 通用"触发键 + 键盘层"组合键引擎 —— 整个产品的核心。
///
/// 模型（参照键盘驱动）：
///   * 用户可配置多个**触发键**，每个触发键绑定一个**层**；
///   * 短按（按住未超过该键的 HoldMs）→ 执行原键盘功能 / 自定义短按动作；
///   * 长按超过 HoldMs → 进入"层模式"，此时触发键本身不再输出原功能；
///   * 层模式下按任意键 → 查该层的绑定表，命中则执行（并吞键），
///     未命中则放行，让按键正常输入；
///   * 一个层可以有 10 个（默认），层内还支持 LAlt / Win 修饰键，
///     组合键 ID 形如 <c>caps_q</c> / <c>caps_lalt_q</c> / <c>caps_win_1</c>。
///
/// 默认只有一个触发键 = CapsLock 绑第 1 层，行为与上一版完全一致。
///
/// 设计要点：
///   * 钩子回调里不做耗时操作，全部排队到工作线程执行，不会被系统摘钩；
///   * 组合键支持长按自动重复（移动 / 选择光标时手感更顺）；
///   * 状态机可被界面实时暂停 / 恢复。
/// </summary>
public sealed partial class HotkeyEngine : IDisposable, IMacroEngineProbe
{
    private readonly KeyboardHook _hook = new();

    /// <summary>
    /// 底层钩子（手势服务要挂 <see cref="KeyboardHook.GestureButtonEvent"/>）。
    /// 钩子归引擎所有：引擎负责安装/自愈，外部只订阅事件，不负责生命周期。
    /// </summary>
    public KeyboardHook Hook => _hook;
    private readonly ActionQueue _queue;
    private readonly Func<AppSettings> _settings;
    private readonly Func<string, string, bool> _invoke;

    /* ---- 两个线程同时摸的状态：必须用线程安全的容器 ----
     *
     * 键盘钩子跑在**它自己的线程**上（带消息循环），而"长按判定 / 连续重复"
     * 跑在界面线程的计时器上。这两条线程都会读写下面这两个集合：
     *   · 钩子线程：按下时 Add、抬起时 Remove（还决定要不要吞掉这个键）；
     *   · 界面线程：每 20ms 检查"这个键还按着吗"（Contains）。
     *
     * 早先用 HashSet：并发读写可能让内部结构错乱（运气不好会死循环或漏键），
     * 表现就是"偶尔有个键一直不响应"这种极难复现的问题。
     * ConcurrentDictionary 的 Add / TryRemove / ContainsKey 都是原子的，
     * 不需要额外加锁，也不会在钩子回调里制造争用。 */
    private readonly System.Collections.Concurrent.ConcurrentDictionary<int, byte> _swallowedDown = new();
    private readonly System.Collections.Concurrent.ConcurrentDictionary<int, byte> _swallowedUp = new();

    /* ---- 基础改键：不按住触发键也生效的全局重映射 ----
     * 表按内容指纹缓存，避免每次按键都去解析键名。 */
    private RemapTable? _remapTable;
    private string _remapStamp = "";

    /// <summary>
    /// "这次按键来自哪只键盘"。由 AppHost 注入（Raw Input 实现）。
    /// 为空 = 不区分设备，行为与旧版完全一致。
    /// 只在**有设备专属规则的键**上调用，所以普通按键不会多花时间。
    /// </summary>
    public Func<int, bool, string?>? DeviceResolver { get; set; }

    /// <summary>当前按住的"源键 → 目标键"，用于成对松开（否则会粘键）。</summary>

    /* 改键账本 / 双击时间戳都会被**钩子线程**和**界面线程**同时碰
     * （暂停、挂起、钩子重装都会从界面线程调 ResetTriggerState）。
     * 字典没有线程安全保证，一边遍历一边增删会抛"集合已修改"，
     * 而抛出点在钩子回调里 —— 结果可能是某个目标键永远松不开。
     * 一把只在极短临界区内持有的锁，代价远小于这个风险。 */

    /// <summary>叠加层 id，由前台窗口监听写入（钩子线程读，必须 volatile）。</summary>
    private volatile int _appLayerId;

    /// <summary>
    /// 当前前台进程名（小写，含 .exe），由前台监听写入，供片段做按应用限定。
    /// 空串 = 还不知道 → 片段不做限定（fail open）。
    /// </summary>
    public string ForegroundProcess { get; set; } = "";

    /// <summary>
    /// 前台是不是 we 自己（Qbar / 设置页 / 各种自家弹窗）。
    ///
    /// **为什么需要它**：2026-12-03 现场，用户一打开 Qbar 就发现所有按键都到不了引擎
    /// （`[钩子看护] installed=True eventCount=0`：钩子挂在链上、泵也在跑，系统就是不回调）；
    /// 同一时刻 Raw Input 却把按键全收到了。这不是"钩子被摘"，是这条链在自家窗口
    /// 前台时压根不投递 —— 我们没法从用户态让系统恢复投递，只能换一条已经证明能用的通道。
    ///
    /// 判据用进程名而不是窗口句柄：Qbar、设置页、吐司是不同 HWND，但都属于本进程。
    /// 空串（还不知道前台是谁）按"不是自己"处理，保持原有行为。
    /// </summary>
    internal bool OwnWindowInputMode
    {
        get
        {
            string fg = ForegroundProcess;
            if (fg.Length == 0) return false;
            return fg.Equals(SelfProcessName, StringComparison.OrdinalIgnoreCase);
        }
    }

    /// <summary>
    /// 本进程的 exe 文件名（小写，含 .exe）。取不到就用 `inputplus.exe` 兜底。
    ///
    /// 抽成静态属性是因为它有两类调用方：<see cref="OwnWindowInputMode"/>（每个按键判一次）
    /// 和 <see cref="InputPlus.UI.AppHost"/> 的前台回调（判断"前台是我自己"要不要动叠加层）。
    /// 两边必须用同一个名字 —— 各自拼一份的话，"自己"的判据会漂移，
    /// 表现是前半段认得出、后半段认不出。
    /// </summary>
    internal static string SelfProcessName => _ownProcessName ??= OwnProcessName();

    private static string? _ownProcessName;

    private static string OwnProcessName()
    {
        try
        {
            string? path = Environment.ProcessPath;
            if (!string.IsNullOrEmpty(path)) return Path.GetFileName(path).ToLowerInvariant();
        }
        catch (Exception ex) { CoreLog.Swallow(ex, "取本进程名"); }
        return "inputplus.exe";
    }

    /// <summary>
    /// 这个进程名是不是**我们自己**（Qbar / 设置页 / 吐司 / 附加菜单……）。
    ///
    /// 为什么需要它而不直接比 `OwnWindowInputMode`：那个属性读的是"当前前台"，
    /// 而调用方（<see cref="InputPlus.UI.AppHost"/> 的前台回调）手上拿的是**这一次事件带来的**
    /// 进程名，两者在切换的瞬间并不相等。用事件里的那个值判，才不会把
    /// "从自己切到别人"误判成"切到自己"。
    /// </summary>
    internal static bool IsOwnProcess(string? process)
        => !string.IsNullOrEmpty(process)
           && process.Equals(SelfProcessName, StringComparison.OrdinalIgnoreCase);

    /* ---- 双击动作：任意键连按两次触发一个动作 ---- */
    private Dictionary<int, string>? _gestureMap;
    private string _gestureStamp = "";

    /// <summary>每个键上一次按下的时刻（TickCount64），用于判定"连按两次"。</summary>
    private readonly Dictionary<int, long> _gestureLastTick = new();

    /// <summary>已经触发过双击、需要吞掉抬起事件的键。</summary>

    /* ---- 文本片段：累计纯文本输入，命中触发词就展开 ---- */
    /* 这里以前是一个只会追加的 StringBuilder：退格、方向键、任何认不出的键
     * 都只能清空它，于是"打错 → 退格改对"永远匹配不上。
     * 现在换成可回退的缓冲（见 SnippetBuffer）：退格真的删尾巴，
     * 认不出的编辑只标记"不可信"，内容留着等回读校对。 */
    private readonly SnippetBuffer _snippetBuffer = new();

    /// <summary>最近一次收到输入法提交键（VK_PROCESSKEY 0xE5）的时刻。</summary>
    private long _snippetImeTick;

    /// <summary>本 token 边界内"已经回读过控件文本"的代际号（-1 = 还没读过）。</summary>
    private int _mirrorLatchGen = -1;

    /// <summary>
    /// 上一次观察到的焦点控件（hwndFocus，拿不到就用前台窗口）。
    ///
    /// 换了控件就等于换了一段文本：上一个输入框的尾巴绝不能拼到这一框的触发词前面。
    /// 不重置缓冲的话，尾部是上一个框最后打的字母，`;mail` 左边就"挨着一个词"，
    /// 旧匹配器的词边界判据直接否掉 —— 用户看到的就是"第一次打不生效、第二次才行"
    /// （第二次之所以行，是因为中间那个空格把缓冲清空了）。
    ///
    /// ⚠ 但这个句柄**不是**稳定的"正文控件"标识：同一个输入框会被报成不同的句柄
    /// （顶层窗口 / 子控件 / 输入法组字窗口）。所以"要不要清"由
    /// <see cref="ShouldResetSnippetFocus"/> 按"两个句柄是不是同一段正文"来判，
    /// 不再拿句柄相等当唯一判据 —— 见那里的说明。
    /// </summary>
    private IntPtr _snippetFocusHwnd;

    /// <summary>
    /// 上次那个焦点控件所属的**顶层窗口**（和 <see cref="_snippetFocusHwnd"/> 一起记）。
    ///
    /// 为什么要成对记：判断"是不是同一段正文"必须知道两个句柄的归属关系
    /// （`hwndFocus` 有时报子控件、有时报顶层窗口），只存一个句柄比不出来。
    /// </summary>
    private IntPtr _snippetFocusRoot;

    /// <summary>自检用：本次自检里回读控件文本的次数（空配置必须为 0）。</summary>
    internal int TextMirrorReadsForTest { get; private set; }


    /// <summary>自检用：替换时钟，避免依赖真实等待。</summary>
    internal Func<long> ClockForTest { get; set; } = () => Environment.TickCount64;

    /// <summary>
    /// 物理按键状态：钩子看到的每个 down 加入、每个 up 移除（**包括被吞掉的触发键**）。
    ///
    /// 只用来可靠地区分"系统自动重复"和"用户重新按下"。
    /// 旧实现看"两次 down 间隔 &lt; 100ms"，把键盘重复速率调慢
    /// （2~3 次/秒，间隔 300~500ms）的用户会踩到：重复 down 被当成
    /// 重新按下 → <see cref="ResetTriggerState"/> → 重新进层，
    /// 表现就是"层被反复踢掉、停不在目标层"。
    ///
    /// 这张表由钩子线程写、界面线程读，用并发字典保证原子性。
    /// </summary>
    private readonly System.Collections.Concurrent.ConcurrentDictionary<int, byte> _physDown = new();

    // 当前被按住的触发键（同一时刻只认定一个，避免冲突）
    private int _activeTriggerVk = -1;
    private TriggerKey? _activeTrigger;
    private int _activeLayer = -1;
    private bool _triggerHeld;
    /* 由界面线程的计时器写、钩子线程读，必须 volatile：
     * 否则切层那一刻钩子可能仍读到旧值，把这个键按"未进层"放行。 */
    private volatile bool _layerActiveField;    // 已进入层模式（超过 HoldMs）

    /// <summary>
    /// 是否已进入层模式。做成属性是为了在**变化时**重推原生钩子的吞键表 ——
    /// 层一换，该吞的键整个变了（层内绑定全不同）。
    ///
    /// 推表走异步（<see cref="ScheduleSwallowTablePush"/>）：这里的 setter 有可能
    /// 在钩子回调路径上被触发，不能在那儿遍历绑定。
    /// </summary>
    private bool _layerActive
    {
        get => _layerActiveField;
        set
        {
            if (_layerActiveField == value) return;
            _layerActiveField = value;
            ScheduleSwallowTablePush();
        }
    }
    private bool _usedCombo;               // 层内触发过绑定
    private bool _usedOtherKey;            // 层内按过未绑定的键
    private bool _tapHandled;              // 短按动作是否已触发（超时那一刻触发）

    private DateTime _triggerDownTime = DateTime.MinValue;

    /// <summary>
    /// 上一次收到触发键 down 的时刻（Environment.TickCount64）。
    ///
    /// 用来区分"系统自动重复"和"用户重新按下" —— 见 OnTriggerDown 里的说明。
    /// 不能用 GetAsyncKeyState：触发键的按下被我们吞掉了，系统层面它从未按下。
    /// </summary>
    private long _lastTriggerDownTick;
    private DateTime _lastTapTime = DateTime.MinValue;
    private bool _hasLastTap;

    /// <summary>
    /// 上一次短按是否已经补发了触发键本身。
    /// doubletap 打开 Qbar 时，第一次 CapsLock 已经把大写状态翻转了；
    /// 双击命中后要再补一次，把状态还原，否则面板一打开就是大写。
    /// </summary>
    private bool _lastTapReplayed;

    private bool _laltDown;

    /// <summary>当前按住的"非修饰键子层键"的键名（空 = 没有）。</summary>
    private bool _lwinDown;
    private bool _rwinDown;
    private bool _ctrlDown;
    private bool _shiftDown;

    private int _lastRepeatVk = -1;
    private DateTime _lastRepeatTime = DateTime.MinValue;

    /* 修饰键单键绑定（caps_lalt = 只看文件夹 这类）的去重记录。
     * 同一个物理动作可能先发具体码 0xA4、再发通用码 0x12，两次都命中同一条绑定，
     * 250ms 内只认第一次，否则按一下会执行两遍。 */
    private string _lastModifierCombo = "";
    private DateTime _lastModifierAt = DateTime.MinValue;



    /// <summary>按住期间的判定周期（毫秒）。长按阈值精度依赖它。</summary>
    private const int HoldTickActiveMs = 20;

    /// <summary>
    /// "按下被吞、抬起还没来"的记账上限。
    ///
    /// 正常情况下每个 up 到达时就会销账，表里只有极少数同时在按的键。
    /// 只有 up 事件真的丢了才会堆积 —— 超过这个数说明账本已经不可信，
    /// 整体清掉比继续记着更安全（否则会把后面无关的 up 也吞掉）。
    /// </summary>
    private const int MaxPendingUps = 64;

    /// <summary>
    /// 空闲时的判定周期（毫秒）。
    ///
    /// 以前固定 20ms 常跑：一个托盘工具 99% 时间没人按键，却在界面线程上
    /// 每秒醒 50 次，白耗电。空闲时降到 4 次/秒就够 —— 那时既没有长按判定
    /// 也没有连续调节，唯一还需要的只是"万一触发键状态卡住"的自愈，
    /// 而那只会在按住期间发生。
    /// </summary>
    private const int HoldTickIdleMs = 250;

    /// <summary>
    /// 连续调节最长持续多少秒。
    ///
    /// 这是"抬起事件丢失"的最后一道保险：钩子没收到 up 时，
    /// 连续调节会一直跑下去。正常人按住不会超过十秒，
    /// 到点强制收手，既不会无限涨，也不会误伤长按。
    /// </summary>
    public const int MaxContinuousSeconds = 10;

    /// <summary>
    /// 音量用的间隔：比亮度疏一点。
    ///
    /// 音量走系统音量键，每一步固定是**系统的**步进（通常 2%），
    /// 45ms 一步就是 44%/秒，按住两秒就到底了，太冲。
    /// 70ms 一步约 28%/秒，和直接按住键盘音量键的手感接近。
    /// </summary>
    public const int VolumeRepeatIntervalMs = 70;

    /* v4.5.4 起不再保留"连续多少轮读到已松开"的计数：
     * 那条自愈逻辑依赖 GetAsyncKeyState，而触发键的按下/抬起都被我们
     * 自己的钩子吞掉了，系统层面它永远是"未按下"，于是按住一停顿就被
     * 误判成抬起。自愈改由 Suspended/Enabled 切换和"下次按下"处理，
     * 这个字段只剩两处赋值、没有任何读取，属于纯遗留，已删除。 */

    /// <summary>
    /// 最近一次真实按键事件的时间。
    ///
    /// 自愈判定要参考它：用户正在连按层内按键时，绝对不能因为
    /// `GetAsyncKeyState` 的一次读数就去复位状态 —— 那会把层直接踢掉，
    /// 表现是"第一次按键有效，第二次变回原生功能"。
    /// </summary>
    private DateTime _lastKeyActivity = DateTime.MinValue;



    private bool _enabled = true;
    private bool _suspended;

    /// <summary>
    /// 上一次判定**吞掉**这个键的原因（放行时为 null）。
    ///
    /// 纯诊断用途：`--probe-key 4` 会把它打出来。用户问"这个键我没配过，凭什么被接管"
    /// 时，光看代码只能猜是哪一层接管的 —— 有了这个字段就能直接说出是哪条规则。
    /// 不要拿它做业务判断（下一个事件就会覆盖）。
    /// </summary>
    public string? LastDecision { get; private set; }

    /// <summary>记下原因并返回 true（吞键）。所有吞键出口都应走这里。</summary>
    private bool SwallowFor(string reason)
    {
        LastDecision = reason;
        return true;
    }

    /// <summary>鼠标事件日志开关（环境变量 CLP_MOUSE_LOG=1 才开）。</summary>
    private static readonly bool MouseLogOn =
        Environment.GetEnvironmentVariable("CLP_MOUSE_LOG") == "1";

    private int _mouseLogLines;

    /// <summary>
    /// 把一次鼠标按键事件写进 %TEMP%\clp-mouse.log（最多 5000 行）。
    ///
    /// 键盘有 --probe-key 可以拿配置静态判定，鼠标串键却常常取决于
    /// "系统到底报了哪个 vk / 我们的注入有没有被驱动抹掉标记" —— 那只能看现场。
    /// </summary>
    internal void LogMouseEvent(int vk, bool down, bool injected, string? decision, string? note = null)
    {
        if (!MouseLogOn) return;
        if (vk is < 0x01 or > 0x0B) return;          // 只记鼠标键（含滚轮左右拨）
        if (_mouseLogLines > 5000) return;
        try
        {
            string path = Path.Combine(Path.GetTempPath(), "clp-mouse.log");
            File.AppendAllText(path,
                $"{DateTime.Now:HH:mm:ss.fff} vk=0x{vk:X2} {(down ? "↓" : "↑")} " +
                $"inj={(injected ? 1 : 0)} {(decision == null ? "放行" : "吞：" + decision)}" +
                (note == null ? "" : " " + note) +
                Environment.NewLine);
            _mouseLogLines++;
        }
        catch { /* 日志失败绝不能影响按键 */ }
    }

    /// <summary>
    /// 是否启用。切到 false（托盘"暂停"）时**必须复位触发键状态**：
    /// 按住触发键的期间被暂停的话，up 事件到不了状态机（OnKeyEvent 早退），
    /// <c>_triggerHeld</c> 会卡 true，恢复后计时器立刻把层激活，
    /// 整个键盘被层逻辑劫持 —— 只能再完整按一次触发键才能解锁。
    /// </summary>
    public bool Enabled
    {
        get => _enabled;
        set
        {
            if (_enabled == value) return;
            _enabled = value;
            ResetTriggerState("Enabled 切换");
        }
    }

    /// <summary>
    /// 挂起（录制宏时置 true，引擎完全放行、只记录不拦截）。
    /// 切换时同样要复位触发键状态，理由同 <see cref="Enabled"/>。
    /// </summary>
    public bool Suspended
    {
        get => _suspended;
        set
        {
            if (_suspended == value) return;
            _suspended = value;
            ResetTriggerState("Suspended 切换");
        }
    }

    /// <summary>
    /// 复位触发键状态机（不补发任何按键）。
    ///
    /// 用于暂停 / 恢复 / 挂起切换、以及钩子自愈重装之后 ——
    /// 这些时刻我们可能错过了触发键的抬起事件，状态若不复位，
    /// 计时器会在下一次 tick 时把一个"幽灵按住"升级成层模式。
    /// </summary>
    private void ResetTriggerState(string reason)
    {
        /* ★ 2026-12-03（v2）：**先撤掉预装吞空格**，而且必须放在下面那个早退之前。
         *
         * 这个方法被"暂停 / 挂起 / 钩子重装 / 钩子失效"这些路径调用，而它的第一段
         * 会在"没有触发键会话"时直接 return —— 预装的状态跟触发键会话毫无关系，
         * 漏在早退后面就等于"暂停了却还留着吞空格的表"，用户按空格毫无反应。 */
        DisarmSnippetSpace("引擎状态复位：" + reason);

        /* 没有触发键会话时也要往下走 —— 只要还有"改键欠账"。
         *
         * 场景：用户按住被改键的 Ctrl（引擎已经把目标键 Alt 按下去了），
         * 这时点托盘「暂停」。早先这里因为"没有触发键/层"直接返回，
         * ReleaseRemappedKeys 不执行，于是 Alt 一直停在被按下的状态 ——
         * 复现后每个按键都会变成 Alt+键，而且在下次按 Ctrl 抬起之前无法解除。 */
        int pendingRemaps;
        lock (_remapGate) pendingRemaps = _remappedDown.Count;
        bool hasModifier = _laltDown || _lwinDown || _rwinDown || _ctrlDown || _shiftDown;
        if (!_triggerHeld && !_layerActive && pendingRemaps == 0 && !hasModifier) return;
        CoreLog.Info($"引擎状态复位（{reason}）：丢弃未完成的触发键会话");
        _triggerHeld = false;
        _layerActive = false;
        _activeTriggerVk = -1;
        _triggerSessionSeq = -1;
        _activeTrigger = null;
        _activeLayer = -1;
        _swallowedDown.Clear();
        if (_swallowedUp.Count > MaxPendingUps) _swallowedUp.Clear();
        _physDown.Clear();
        _laltDown = _lwinDown = _rwinDown = _ctrlDown = _shiftDown = false;
        _lastTriggerDownTick = 0;
        _lastKeyActivity = DateTime.Now;
        LastKeyActivityMs = Environment.TickCount64;
        if (!string.IsNullOrEmpty(_subLayerKeyDown))
        {
            _subLayerKeyDown = "";
            SubLayerChanged?.Invoke("");
        }
        ClearContinuousRepeat();
        ReleaseRemappedKeys();      // 复位时把改键的目标键松开，避免粘键
        lock (_remapGate) _gestureLastTick.Clear();   // 双击判定作废，避免跨会话误触发
    }

    /// <summary>
    /// 用 Raw Input 的物理按键状态核对触发键会话（Wave L-9，2026-12-17）。
    ///
    /// 现场：按住 Caps 在层里按「附加菜单」→ 菜单（本程序窗口）成为前台 →
    /// 提权时低级钩子收不到投递给本进程窗口的输入 → 菜单开着时松开的 Caps
    /// 抬起事件只有 Raw Input 看到；而 FeedFromRaw 当时把它当"钩子已处理过的重复键"
    /// 丢掉了。菜单关掉（闸门恢复层）后 _triggerHeld/_layerActive 仍为 true，
    /// 层把未绑定的鼠标左右键全吞掉 —— 用户看到的是"鼠标按键突然失效"，
    /// 疯狂按 Esc 触发层里的安全阀才恢复。
    ///
    /// 判据（只认 Raw 的真实物理证据，不猜）：
    ///   ① Raw 看到过这颗触发键的物理抬起，且抬起序号晚于本次会话开始时的基线；
    ///   ② 或者会话开始已超过 300ms、Raw 事件序号在动，而这颗键现在物理上没按着
    ///      （覆盖「Raw 的按下/抬起都比钩子先处理、基线已经越过那颗抬起」的极端顺序）。
    /// 只满足"现在没按着"不算数 —— 按下刚发生、Raw 还没到的那几毫秒也长这样，
    /// 拿它当判据会把每次正常长按都误杀（v4.5.4 的 GetAsyncKeyState 自愈就是这么坏的）。
    ///
    /// 返回 true = 确实发现并复位了残留会话。
    /// </summary>
    internal bool ReconcileTriggerWithPhysical(string reason)
    {
        if (!_triggerHeld && !_layerActive) return false;

        var keys = PhysicalKeys;
        if (keys == null) return false;

        int vk = _activeTriggerVk;
        if (vk < 0) return false;

        /* 修饰键触发键（右 Alt 等）的通用码 / 左右码要当同一族看：
         * Raw 报的 VK 与配置里的可能一个走通用码、一个走左右码（同 SameKey 口径）。 */
        long upSeq = 0;
        foreach (int code in FamilyCodes(vk))
        {
            long s = keys.LastUpSequence(code);
            if (s > upSeq) upSeq = s;
        }
        bool downNow = RawDownFamily(keys, vk);
        bool releasedBySeq = _triggerSessionSeq >= 0 && upSeq > _triggerSessionSeq;
        bool probeMoved = _triggerSessionSeq >= 0 && keys.Sequence > _triggerSessionSeq;
        bool goneForAWhile = probeMoved
            && (DateTime.Now - _triggerDownTime).TotalMilliseconds > 300
            && !downNow;
        if (!releasedBySeq && !goneForAWhile) return false;

        CoreLog.Info($"触发键抬起没进引擎（{reason}）：按 Raw Input 的物理状态补账复位" +
                     $"（upSeq={upSeq} 会话基线={_triggerSessionSeq} 现在按着={downNow}）");
        ResetTriggerState(reason);
        return true;
    }

    /// <summary>
    /// 用 Raw Input 的物理按键状态核对残留的修饰键标记（Wave L-9）。
    ///
    /// 只在「输入可能被自家窗口挡住」的边界调用（弹出物关闭、前台离开自家窗口），
    /// 不在每个按键上调用 —— 普通打字时钩子与 Raw 的到达顺序有几毫秒差，
    /// 每键都拿 Raw 状态覆盖会把刚按下的 Shift 误清掉。
    /// </summary>
    internal bool ReconcileModifiersWithPhysical(string reason)
    {
        bool any = false;
        any |= ClearModifierIfPhysicallyUp(ref _ctrlDown, VK.LControl, "Ctrl", reason);
        any |= ClearModifierIfPhysicallyUp(ref _shiftDown, VK.LShift, "Shift", reason);
        any |= ClearModifierIfPhysicallyUp(ref _laltDown, VK.LMenu, "Alt", reason);
        any |= ClearModifierIfPhysicallyUp(ref _lwinDown, VK.LWin, "Win", reason);
        any |= ClearModifierIfPhysicallyUp(ref _rwinDown, VK.RWin, "Win", reason);
        return any;
    }

    private static bool RawDownFamily(IPhysicalKeyState keys, int vk)
    {
        foreach (int code in FamilyCodes(vk))
            if (keys.IsDown(code)) return true;
        return false;
    }

    private bool ClearModifierIfPhysicallyUp(ref bool flag, int familyVk, string name, string reason)
    {
        if (!flag) return false;
        var keys = PhysicalKeys;
        if (keys == null) return false;
        if (RawDownFamily(keys, familyVk)) return false;

        flag = false;
        /* 顺手把这颗修饰键「欠着的抬起」销账：否则层内组 combo 时
         * SyncModifierFlagsWithPhysical 会因为它还在 _swallowedUp 里而跳过纠偏。 */
        foreach (int code in FamilyCodes(familyVk))
        {
            _swallowedDown.TryRemove(code, out _);
            _swallowedUp.TryRemove(code, out _);
        }
        CoreLog.Info($"修饰键抬起没进引擎（{reason}）：按 Raw Input 清除残留的 {name} 修饰状态");
        return true;
    }

    /// <summary>两条输入通道的「自家窗口」合并判据（纯函数，自检直接喂）。</summary>
    internal static bool EffectiveOwnWindowInput(bool cachedOwn, bool elevated, bool foregroundSelfNow)
        => cachedOwn || (elevated && foregroundSelfNow);

    /// <summary>
    /// 此刻前台窗口是否属于本进程 —— 直接问系统，不依赖前台监听回调的异步更新。
    ///
    /// 为什么不能只信 <see cref="OwnWindowInputMode"/>：它读的 ForegroundProcess 由
    /// WinEvent 回调更新，而回调投递到界面线程、与 Raw Input 的 WM_INPUT 同队排队；
    /// 菜单刚 Show 出来那一下，按键的 Raw 事件完全可能先于前台事件被处理 ——
    /// 那一瞬间 cached 还是旧程序的进程名，导致"自家窗口"通道没生效、触发键抬起被丢。
    /// </summary>
    private static bool ForegroundIsSelfNow()
    {
        try
        {
            IntPtr h = GetForegroundWindow();
            if (h == IntPtr.Zero) return false;
            GetWindowThreadProcessId(h, out uint pid);
            return pid != 0 && pid == (uint)Environment.ProcessId;
        }
        catch { return false; }
    }

    /// <summary>
    /// 钩子被重装之后的复位（订阅 <see cref="KeyboardHook.Rearmed"/>，跑在钩子线程上）。
    ///
    /// 只做两件事，都很窄：
    ///   1) 清 <c>_physDown</c> —— 旧钩子摘掉前按下、没抬起的键，在新钩子里不该还"按着"；
    ///   2) 让 <see cref="ResetTriggerState"/> 收拾触发键会话。
    ///
    /// 第 1 步必须自己做：<see cref="ResetTriggerState"/> 在没有活动会话时会直接早退
    /// （`!_triggerHeld && !_layerActive && 没有挂起的改键 && 没有修饰键` → return），
    /// 而"没有活动会话 + 表里有残留"恰好就是重装后最需要清理的那种情况。
    /// </summary>
    private void OnHookRearmed()
    {
        try
        {
            _physDown.Clear();
            ResetTriggerState("钩子重装");
        }
        catch (Exception ex) { CoreLog.Swallow(ex, "钩子重装后复位"); }
    }

    /// <summary>是否正处于某个触发键的按住状态。</summary>
    public bool IsTriggerHeld => _triggerHeld || _remoteTriggerHeld;

    /// <summary>
    /// 钩子已经吞不住键了（被系统摘掉 / 装不上）。
    ///
    /// 这时**不能再演"层"**：按键本来就漏给前台了，我们还切层的话，
    /// 用户按 Tab 会一边跳焦点一边被当成"按住触发键"，松开后层还卡着。
    /// 置位期间引擎对触发键完全不介入，按键全部原样放行。
    /// </summary>
    public volatile bool SwallowUnavailable;

    /// <summary>外部强制丢弃当前触发键会话（钩子失效、恢复后调用）。</summary>
    public void ResetForRecovery(string reason) => ResetTriggerState(reason);

    /// <summary>
    /// 弹出型交互（收藏对话框）接管键鼠：把触发键会话**整个清掉**，而不是暂停。
    ///
    /// 为什么必须"清掉"而不是像菜单那样"暂停再恢复"：
    ///   附加菜单可以按住触发键继续用（层是它的正常语义），而收藏是一个**模态对话框** ——
    ///   它拿到的是独立焦点，用户在里面的每一次点击/输入都属于对话框，不属于层。
    ///   如果这时层还挂着，它会把"没绑定的键一律吞掉"这条规则继续施加到鼠标左键上：
    ///   表现为点了星标之后**左右键几秒内没反应**（直到用户松开触发键、或层被 30 秒
    ///   空闲看门狗踢掉）。这条链路的入口见 GestureService.OnMiddleMenuClosed 的收藏分支。
    ///
    /// 调用时机：对话框**打开之前**。清掉之后如果用户仍按着触发键，再按一次会重新进层，
    /// 不影响原有习惯。
    /// </summary>
    public void ExitLayerForPopup(string reason) => ResetTriggerState(reason);

    /* ---- 宿主模式的显示镜像 ----
     *
     * 钩子在宿主进程里时，本进程看不到按键，界面（测试页）会一片空白。
     * 宿主把这些状态回传过来，这里只做**显示**，绝不参与热键决策
     * （否则等于两个进程都在处理按键）。 */

    /// <summary>
    /// 捕获模式：正在录「要发送的键」或「绑定哪个键」时置 true。
    ///
    /// 这时**任何键都不许吞** —— 否则用户想录 Caps/Tab 这类触发键时，
    /// 键在宿主那儿就被吞掉了，捕获窗永远等不到它。按键仍然照常上报（KeySeen）。
    /// 进入/退出捕获都会复位状态，避免录制期间漏掉的 up 让修饰键或触发键卡住。
    /// </summary>
    public bool CaptureMode
    {
        get => _captureMode;
        set
        {
            if (_captureMode == value) return;
            _captureMode = value;
            ResetTriggerState(value ? "进入录键模式" : "退出录键模式");
        }
    }
    private bool _captureMode;

    /// <summary>宿主回传的按键累计数（宿主模式下用它判断钩子健康度）。</summary>
    public long RemoteKeyCount => Interlocked.Read(ref _remoteKeyCount);







    /// <summary>当前激活的层（未激活时为 -1）。</summary>
    public int ActiveLayer => _layerActive ? _activeLayer : _remoteLayer;

    /// <summary>
    /// 当前按住的非修饰键子层键（空 = 没有子层）。
    ///
    /// 以前这个状态只写在私有字段 <c>_subLayerKeyDown</c> 里，界面 / OSD
    /// 完全看不到"已经切到 Tab 子层"，用户感受就是"层没切换"。
    /// 现在对外开放，并配合 <see cref="SubLayerChanged"/> 通知。
    /// </summary>


    /// <summary>最近一次执行的动作签名 + 时间，用于去重（防"两个钩子各执行一次"）。</summary>
    private readonly Dictionary<string, DateTime> _lastActionAt = new();

    private bool IsDuplicateAction(string action, string arg)
    {
        string key = action + "\u0000" + arg;
        lock (_lastActionAt)
        {
            if (_lastActionAt.TryGetValue(key, out var at) &&
                (DateTime.Now - at).TotalMilliseconds < 150)
            {
                return true;
            }

            _lastActionAt[key] = DateTime.Now;

            if (_lastActionAt.Count > 64)
            {
                var stale = new List<string>();
                foreach (var (k, v) in _lastActionAt)
                    if ((DateTime.Now - v).TotalSeconds > 5) stale.Add(k);
                foreach (string k in stale) _lastActionAt.Remove(k);
            }

            return false;
        }
    }

    /// <summary>
    /// 「按应用自动启用」的叠加层 id（0 = 没有）。
    ///
    /// 由外部（前台窗口监听）设置；只做一件事：在基础状态下，
    /// 如果某个组合在叠加层里绑过，就执行它并吞掉按键；没绑过则原样放行。
    /// </summary>
    public int AppLayerId
    {
        get => _appLayerId;
        set => _appLayerId = value;
    }

    /// <summary>进入 / 离开子层时触发；参数是子层键名，离开时是空串。</summary>
    public event Action<string>? SubLayerChanged;

    /// <summary>当前激活的触发键名（未激活时为 null）。</summary>
    public string? ActiveTriggerKey => _triggerHeld ? _activeTrigger?.Key : _remoteTriggerKey;

    /// <summary>需要通知界面的提示（动作名称）。</summary>
    public event Action<string>? ActionTriggered;

    /// <summary>状态变化（按住/松开触发键）。</summary>
    public event Action<bool>? TriggerHeldChanged;

    /// <summary>
    /// 每一个**真实**按键事件：(虚拟键码, 是否按下, 当时激活的层 -1 = 未进层)。
    ///
    /// 专供「测试」页：用户想确认"我按的键到底有没有被收到""切层成不成功"。
    /// 注入的按键不抛（否则测试页会被自己的动作刷屏）。
    /// </summary>
    public event Action? SnippetUsed;

    /// <summary>
    /// 弹出层（Qbar）要**在自己的输入框里就地展开**片段：引擎这条链让开。
    ///
    /// 与 <see cref="SnippetScope.Enter"/> 配对使用：闸门负责"之后的每个按键都不再判片段"，
    /// 本方法负责"进入那一刻的现场收尾"，缺一不可：
    ///   · 缓冲里可能还留着进面板之前打的半截触发词，不清掉的话退出面板后
    ///     第一次按空格会拿它去匹配（表现是"在记事本里莫名其妙展开了一次"）；
    ///   · 排着队的展开要作废，否则它会在面板弹出后的几十毫秒里执行，
    ///     往 Qbar 的搜索框里发退格 —— 用户看到的是"刚打开面板，框里的字自己没了"；
    ///   · **原生层的预装吞空格必须现在就撤**。这一条最要命：`_snippetSpaceArmed`
    ///     一旦还在，用户在 Qbar 里按的那颗空格会被 iphook 在原生层直接吃掉，
    ///     连 TextBox 都收不到 —— 就地展开靠 TextChanged，永远等不到它。
    ///     （`SetSwallowExtraVk` 是同步写表，所以撤了就是真的撤了。）
    /// </summary>
    public void YieldSnippetToPopup()
    {
        try
        {
            _snippetBuffer.Reset();
            _snippetPending = null;
            DisarmSnippetSpace("片段展开交给 Qbar 就地替换");
        }
        catch (Exception ex) { CoreLog.Swallow(ex, "让出片段展开"); }
    }

    /// <summary>
    /// 记一次"别名被用了"（使用次数 + 防抖保存）。
    ///
    /// 抽成公开方法是为了让 Qbar 的就地展开和引擎的注入展开**共用同一份记账**：
    /// 「哪些别名设了却从来没用过」这张表要能反映真实使用情况，
    /// 而 Qbar 里的展开同样是一次真实使用。两条路各写一份的话，
    /// 迟早会出现"在 Qbar 里用了一百次，列表里还写着从未使用"。
    /// </summary>
    public void NoteSnippetUsed(Snippet hit)
    {
        if (hit == null) return;
        try
        {
            hit.UseCount++;
            hit.LastUsed = DateTime.Now;
            SnippetUsed?.Invoke();
        }
        catch (Exception ex) { CoreLog.Swallow(ex, "记录别名使用次数"); }
    }

    /// <summary>
    /// 按键拦截器（可选）。返回 true = "这个键我处理了，别再往下走"。
    ///
    /// 用途：Qbar 面板没拿到键盘焦点时也要能用 Esc 关掉 —— 面板显示期间挂上，
    /// 隐藏时摘掉。回调在钩子线程，只能做判断 + 派发，不能碰界面。
    /// </summary>
    public Func<int, bool>? KeyInterceptor { get; set; }

    /// <summary>最近一次收到物理按键的时刻（Environment.TickCount64 毫秒）。</summary>
    public long LastKeyActivityMs { get; private set; } = Environment.TickCount64;

    /// <summary>引擎认为当前按住的键数（含修饰键）。</summary>
    public int PhysicallyDownCount => _physDown.Count;

    /// <summary>这个键现在是不是**用户真的按着**（不含我们注入的）。</summary>
    public bool IsPhysicallyDown(int vk) => _physDown.ContainsKey(vk);

    public event Action<int, bool, int>? KeySeen;

    /// <summary>兼容旧名称：按住/松开 CapsLock。</summary>
    public event Action<bool>? CapsHeldChanged
    {
        add => TriggerHeldChanged += value;
        remove => TriggerHeldChanged -= value;
    }

    /// <summary>CapsLock 大写锁定当前是否开启。</summary>
    public static bool CapsLockOn => (GetKeyState(VK.CapsLock) & 1) != 0;

    /// <summary>切换 CapsLock 大写锁定状态。</summary>
    public static void ToggleCapsLock() => InputSender.Tap(0x14);

    public HotkeyEngine(ActionQueue queue, Func<AppSettings> settings, Func<string, string, bool> invoke)
    {
        _queue = queue;
        _settings = settings;
        _invoke = invoke;
        /* ★ 1.9.20：这里用 lambda 而不是方法组。
         * `OnKeyEvent` 多了两个**可选**尾参（packetId / macroSource），而 C# 的方法组
         * 转换不看可选参数 —— 直接 `+= OnKeyEvent` 会因为"参数个数对不上"编译失败。
         * lambda 显式只接钩子契约里的 4 个参数，其余走默认值（钩子这条路本来也拿不到编号）。 */
        _hook.KeyEvent += (vk, down, injectLevel, nativeFlags)
            => OnKeyEvent(vk, down, injectLevel, nativeFlags);
        _hook.Rearmed += OnHookRearmed;
        _hook.MouseButtonEvent += OnMouseButton;
        _hook.WheelEvent += OnWheel;
        /* 回调异常时的兜底决策：处于层语义就吞掉，别把按键漏给前台。
         * 见 KeyboardHook.SwallowOnError 的注释。 */
        _hook.SwallowOnError = ShouldSwallowOnError;
        /* 附加菜单这类弹出物要独占键鼠时会开/关闸门：层要暂停，
         * 原生吞键表也得按新状态重推（见 PopupInputGate 的注释）。 */
        PopupInputGate.Changed += OnPopupGateChanged;
    }

    /// <summary>弹出物（附加菜单）开关了键鼠独占：层内绑定要从原生吞键表里摘掉/放回去。</summary>
    private void OnPopupGateChanged(bool open)
    {
        try
        {
            CoreLog.Info($"[输入] 弹出物独占键鼠：{(open ? "开（层暂停，键鼠放行）" : "关（层恢复）")}");
            if (!open)
            {
                /* ★ Wave L-9：菜单开着的时候前台是我们自己的窗口，触发键的抬起
                 * 低级钩子收不到（只有 Raw 看得见）；菜单关掉的这一刻先用 Raw 对账，
                 * 该结束的会话当场结束 —— 否则层带着残留的"按着"恢复，鼠标左右键全被吞。
                 * 顺手清掉菜单期间松开的修饰键（同样走了闸门放行、没进层里的抬起处理）。 */
                try { ReconcileTriggerWithPhysical("弹出物关闭后对账"); }
                catch (Exception ex) { CoreLog.Swallow(ex, "弹出物关闭：核对触发键"); }
                try { ReconcileModifiersWithPhysical("弹出物关闭后对账"); }
                catch (Exception ex) { CoreLog.Swallow(ex, "弹出物关闭：核对修饰键"); }
            }
            ScheduleSwallowTablePush();
            /* 闸门打开的一瞬间，把"欠着的抬起"清掉是不对的 —— 那些键的按下真的被吞过。
             * 但连续量动作（按住音量+）要停：那是由计时器驱动的，用户已经不在按它了。 */
            if (open) ClearContinuousRepeat();
        }
        catch (Exception ex) { CoreLog.Swallow(ex, "弹出物独占键鼠：重推吞键表"); }
    }

    /// <summary>
    /// 弹出物独占键鼠期间，这个键要不要**原样放行**（不吞、不进层）。
    ///
    /// 纯函数，只回答这一件事，自检直接喂：
    ///   · 闸门没开 → 不放行（照旧）：
    ///   · 触发键   → 不放行：它的按下/抬起必须照常处理，否则 `_triggerHeld`
    ///                永远为真、层下不来，菜单关掉之后整台机器的键继续被吞；
    ///   · 其它键   → 放行：菜单要鼠标点击与 Esc/↑↓/回车/数字键。
    /// </summary>
    internal static bool PopupPassthroughApplies(bool gateOpen, bool isTrigger)
        => gateOpen && !isTrigger;

    /// <param name="installHook">
    /// 是否由本进程安装键盘钩子。为 false 时只起计时器 —— 钩子由
    /// <see cref="HookHost"/> 那个最小进程负责（见它的注释：完整进程里
    /// GC 停顿会把钩子回调拖过 300ms，系统直接摘钩）。
    /// </param>
    public void Start(bool installHook = true)
    {
        if (installHook)
        {
            _hook.Start();

            /* 原生模式：启动时**先推一次**吞键表。此刻没进过层，表里只有触发键。
             * 不推的话连 CapsLock / Tab / 右 Alt 都不会被吞 —— 层内绑定更无从谈起。
             * 这里直接同步调，不走 _queue：启动阶段不在钩子线程上，而且队列可能还没转起来。 */
            if (_hook.NativeMode)
            {
                try { PushSwallowTableToNative(); }
                catch (Exception ex) { CoreLog.Swallow(ex, "启动时推吞键表"); }
            }
        }
        StartHoldTimer();

        if (!installHook)
        {
            CoreLog.Info("键盘钩子由独立宿主进程负责（本进程不再装钩子）");
            MarkHookAlive();
            return;
        }


        /* 日志必须**如实**：以前这里无条件写"键盘钩子已启动"，
         * 而 Start() 里 SetWindowsHookEx 失败时只会多一条 ERROR，
         * 之后整条日志看起来一切正常 —— 用户报"按键全都不灵 / 宏录制没反应"，
         * 从日志里根本看不出钩子其实没装上。 */
        if (IsHookAlive)
        {
            CoreLog.Info("键盘钩子已启动");
        }
        else
        {
            CoreLog.Error("⚠ 键盘钩子没有启动成功：所有组合键与宏录制都不会收到按键。" +
                          "运行 InputPlus.exe --diag 查看原因。");
        }

        MarkHookAlive();
    }

    /// <summary>
    /// 供宿主进程调用：驱动一次「长按阈值判定」。
    ///
    /// 主程序里这活由 DispatcherTimer 干，但宿主进程**没有 WPF 消息循环**，
    /// 那个计时器根本不会滴答 —— 结果是「按住触发键不放、不按别的键」永远进不了层
    /// （按别的键能进，因为那条路在钩子回调里）。所以宿主用普通计时器每秒调它 50 次。
    /// </summary>
    public void TickHold()
    {
        CheckHoldThreshold();
        FlushPendingSnippet();
    }

    /// <summary>
    /// 启动长按判定计时器。
    ///
    /// 钩子回调里不能做定时，所以阈值判定放在界面线程的计时器上：
    /// 每 20ms 检查一次"当前触发的键是否已按住超过阈值"，超过就切到层模式。
    ///
    /// 单独抽出来是为了让自检能**只启计时器、不装钩子**地验证真实长按路径
    /// （之前的自检用 EnterLayerImmediatelyForTest 直接跳过了计时器，
    ///  等于这条最关键的链路从来没被测过）。
    /// </summary>
    public void StartHoldTimer()
    {
        if (_holdTimer != null) return;
        _holdTimer = new System.Windows.Threading.DispatcherTimer(
            System.Windows.Threading.DispatcherPriority.Background)
        {
            Interval = TimeSpan.FromMilliseconds(HoldTickIdleMs),
        };
        /* 同一个计时器顺带处理"等待更长的触发词"：FlushPendingSnippet 没有挂起项时
         * 立刻返回，开销可以忽略。 */
        _holdTimer.Tick += (_, _) =>
        {
            CheckHoldThreshold();
            FlushPendingSnippet();
        };
        _holdTimer.Start();
    }

    /// <summary>
    /// 要求计时器切到"活跃周期"（20ms）。
    ///
    /// 调用点可能在钩子线程上，而 DispatcherTimer 只能在界面线程改 ——
    /// 所以这里用 Send 优先级投递，下一轮立刻生效（比长按阈值 200ms 快得多）。
    /// </summary>
    private void RequestFastHoldTick()
    {
        var timer = _holdTimer;
        if (timer == null) return;

        if (timer.Dispatcher.CheckAccess())
        {
            ApplyFastHoldTick();
            return;
        }

        try
        {
            timer.Dispatcher.BeginInvoke(System.Windows.Threading.DispatcherPriority.Send,
                new Action(ApplyFastHoldTick));
        }
        catch
        {
            // 退出过程中 Dispatcher 可能已关闭：忽略即可，反正要退了
        }
    }

    private void ApplyFastHoldTick()
    {
        var timer = _holdTimer;
        if (timer == null) return;
        if (timer.Interval != TimeSpan.FromMilliseconds(HoldTickActiveMs))
            timer.Interval = TimeSpan.FromMilliseconds(HoldTickActiveMs);
        if (!timer.IsEnabled) timer.Start();
    }

    /// <summary>阈值检查（活跃期每 20ms / 空闲期每 250ms 调一次；自检也可直接调）。</summary>
    private void CheckHoldThreshold()
    {
        /* ★ 2026-12-03（v2）：预装吞空格看门狗。
         *
         * 放在**最前面**：后面每一个分支都可能提前 return（层复位、没有触发键……），
         * 而这一条必须无条件执行 —— 它的语义是"宁可漏一次展开，也不能让用户打不出空格"。
         * 计时器来源：界面线程 20/250ms 的 DispatcherTimer，或宿主进程 20ms 的普通计时器
         * （见 HookHost），两条路都会进到这里。 */
        CheckSnippetSpaceWatchdog();

        // 连续量重复与触发键无关，先跑它
        CheckContinuousRepeat();

        /* ---- 层卡住看门狗 ----
         *
         * 万一松手事件丢了（钩子被摘、切桌面、另一个程序抢焦点），层会一直挂着。
         * 而层里的语义是"没绑定的键也吞掉"，用户感受到的就是**整个键盘失灵**，
         * 只能退出程序。这里兜底：长时间完全没有按键活动就把触发键会话清掉。
         *
         * 3 分钟是刻意选的：正常人不会按住触发键空等 3 分钟，
         * 中途思考、读屏幕都不会触发（一有按键就顺延）。 */

        // 没有任何"按住"迹象时退回空闲周期，避免空转耗电
        RelaxHoldTickIfIdle();

        if ((_triggerHeld || _layerActive) &&
            (DateTime.Now - _lastKeyActivity).TotalSeconds > 30)
        {
            CoreLog.Warn("层已经 30 秒没有任何按键活动，判定为抬起事件丢失，自动复位");
            ResetTriggerState("层长时间无操作");
            return;
        }

        if (!_triggerHeld) return;

        /* ---- 这里**不再**用 GetAsyncKeyState 判断"触发键还按着没有" ----
         *
         * v4.5.4 删掉了原来每 20ms 一次的"自愈"，因为它从根上就是错的：
         * 触发键的按下和抬起都被我们自己的钩子吞掉了（不吞的话 CapsLock
         * 会切换大小写、右 Alt 会激活菜单栏），所以**系统层面这个键
         * 从来没有被按下过** —— GetAsyncKeyState 对它读出来永远是"未按下"。
         *
         * 于是只要用户按住触发键、中途停顿超过 1 秒没按别的键，就会被判成
         * "抬起事件丢失"，层被踢掉。用户那边的体感是：
         * 按住触发键 → 触发一个功能 → 停下来看一眼 → 再按第二个键 →
         * 第二个键变回了原生功能（字母又变成了字母，而不是层里的绑定）。
         *
         * 真正需要自愈的场合（钩子被系统静默摘掉、UAC / 会话切换）另有
         * 更可靠的信号，不需要猜物理状态：
         *   · Suspended / Enabled 切换会显式 ResetTriggerState；
         *   · 用户下一次按触发键时，OnTriggerDown 用"两次 down 的间隔"
         *     区分"系统自动重复"和"重新按下"，后者会复位旧会话。
         *
         * 代价：万一抬起事件真的丢了，层会一直挂着，直到用户再按一次触发键。
         * 这期间层内**没有绑定**的键是放行的（照常输入），只有绑了功能的
         * 键会执行功能 —— 用户很容易察觉，按一下触发键就恢复。
         * 相比之下，"按住好好的层突然消失、所有绑定一次性失效"要糟得多。
         */
        if (_layerActive) return;

        /* 触发键配置读不到（按住期间被用户禁用 / 列表被重建）时，
         * 用默认阈值继续，而不是把这次按下丢掉 —— 用户不会知道
         * "因为你在按的时候改了设置，所以这次不算"。 */
        int holdMs = _activeTrigger?.HoldMs ?? 200;
        if ((DateTime.Now - _triggerDownTime).TotalMilliseconds >= holdMs)
            OnHoldThresholdReached();
    }

    /// <summary>
    /// 没有任何"正在按住"的迹象时，把计时器退回空闲周期（4 次/秒）。
    /// 由 <see cref="CheckHoldThreshold"/> 的自愈分支与抬起处理调用。
    /// </summary>
    private void RelaxHoldTickIfIdle()
    {
        var timer = _holdTimer;
        if (timer == null) return;
        if (_triggerHeld) return;
        lock (_repeatGate)
        {
            if (_repeats.Count > 0) return;
        }
        if (timer.Interval != TimeSpan.FromMilliseconds(HoldTickIdleMs))
            timer.Interval = TimeSpan.FromMilliseconds(HoldTickIdleMs);
    }

    /// <summary>
    /// 物理按键状态查询（可注入，供自检模拟）。
    ///
    /// 不注入时读真实的 <c>GetAsyncKeyState</c>；但**钩子没跑**时一律返回
    /// true（"当作按着"），这样自检里的 SimulateKey 不会被物理状态校验误伤。
    /// </summary>
    internal Func<int, bool>? PhysicalDownProbe { get; set; }

    /// <summary>
    /// Raw Input 维护的物理按键状态（Wave L-9）。
    ///
    /// 与 <see cref="PhysicalDownProbe"/> 的区别：那个默认读 GetAsyncKeyState ——
    /// 触发键/层内修饰键的按下被我们自己的钩子吞掉了，系统层面那颗键"从未按下"，
    /// 异步状态读出来永远是 false（v4.5.4 因此不敢拿它自愈）。
    /// Raw Input 是设备级事件，不受吞键影响：它既看得见按着，也看得见抬起，
    /// 还带序号能把「抬起发生在本次触发键会话开始之后」钉死。
    /// 为空（Raw 注册失败 / 自检未注入）时所有对账逻辑一律跳过，行为与旧版一致。
    /// </summary>
    internal IPhysicalKeyState? PhysicalKeys { get; set; }

    /// <summary>
    /// 本次触发键会话开始时 Raw 物理事件的序号（-1 = 没有会话/没有 Raw 探针）。
    /// 用 <see cref="IPhysicalKeyState.LastUpSequence"/> 与它比较就能知道
    /// 这颗触发键在本次会话开始之后是否真的被松开过。
    /// </summary>
    private long _triggerSessionSeq = -1;

    private bool PhysicalChecksActive => PhysicalDownProbe != null || _hook.IsRunning;



    /// <summary>松开某个键 → 只停它自己的连续调节。</summary>
    private void StopContinuousRepeat(int vk)
    {
        lock (_repeatGate) _repeats.Remove(vk);
    }



    /// <summary>
    /// 是否"按住应该连续变化"的动作（音量 / 亮度）。
    ///
    /// 这类动作重复执行的语义是**线性累加**（一直加下去），
    /// 和"移动光标"那种重复不一样 —— 后者只是按住连发。
    /// </summary>
    /// <summary>这类动作按住时的步进间隔（毫秒）。</summary>
    public static int RepeatIntervalFor(string action) => action switch
    {
        "volumeUp" or "volumeDown" => VolumeRepeatIntervalMs,
        _ => RepeatIntervalMs,
    };

    public static bool IsContinuous(string action) => action switch
    {
        "volumeUp" or "volumeDown" or "brightnessUp" or "brightnessDown" => true,
        _ => false,
    };

    private bool PhysDown(int vk)
    {
        if (PhysicalDownProbe != null) return PhysicalDownProbe(vk);
        if (!_hook.IsRunning) return true;      // 自检：没有真实硬件，不做校验
        return (GetAsyncKeyState(vk) & 0x8000) != 0;
    }

    /// <summary>同一个物理键的所有可能编码（左右专用码 + 通用码）。</summary>
    private static int[] FamilyCodes(int vk) => vk switch
    {
        VK.LControl or VK.RControl or 0x11 => new[] { 0xA2, 0xA3, 0x11 },
        VK.LShift or VK.RShift or 0x10 => new[] { 0xA0, 0xA1, 0x10 },
        VK.LMenu or VK.RMenu or 0x12 => new[] { 0xA4, 0xA5, 0x12 },
        _ => new[] { vk },
    };

    /// <summary>这个键（含同族编码）此刻是否被物理按住。</summary>
    private bool PhysDownFamily(int vk)
    {
        foreach (int code in FamilyCodes(vk))
            if (PhysDown(code)) return true;
        return false;
    }

    /// <summary>两个键码是否属于同一个修饰键家族（左/右/通用都算）。</summary>
    private static bool SameFamily(int a, int b)
    {
        if (a == -1 || b == -1) return false;
        return FamilyCodes(a).Intersect(FamilyCodes(b)).Any();
    }

    /// <summary>
    /// 用物理状态校正修饰键标记 —— **只校正没被我们吞掉的那些**。
    ///
    /// 校正本身是需要的：`_ctrlDown` 这类标记只要漏掉一次抬起（钩子重装、
    /// 切桌面、另一个程序抢焦点导致 up 被吞），就会**一直**是 true，
    /// 之后层内每个键都被拼成 `caps_ctrl_xxx`，用户绑的 `caps_q` 永远查不到。
    ///
    /// ⚠ 但**层内按下的修饰键一个都不能用物理状态校正**，这是 v4.5.5 修的
    /// 真实 bug（用户报"按下修饰键之后不能正确触发相关功能"）：
    ///
    ///   为了让 Ctrl/Shift/Alt/Win 不在系统里弹出 Alt 菜单、开始菜单，
    ///   层内按下它们时钩子会把事件**吞掉**。系统层面这些键从未被按下，
    ///   `GetAsyncKeyState` 读出来永远是 false。旧实现每次按键都无条件
    ///   按物理状态覆盖 —— 于是"Ctrl 按下（记为 true）→ 按 Q 前先校正
    ///   （被抹成 false）→ 查 caps_q"，Ctrl 子层整层失效，
    ///   Alt+滚轮同理。自检里因为探测函数被人为设成"按着"才没暴露。
    ///
    /// 现在的分工：
    ///   · 我们自己吞过的修饰键（在 <c>_swallowedUp</c> 里）→ 只信按键事件流；
    ///   · 没吞过的（进层**之前**就按着的）→ 物理状态可信，可以纠偏。
    ///
    /// ⚠ 触发键本身若是修饰键（右 Alt 当触发键），物理上它当然是按着的，
    /// 但绝不能算进 combo，否则又回到 caps_lalt_q 的老问题。
    /// </summary>
    private void SyncModifierFlagsWithPhysical()
    {
        if (!PhysicalChecksActive) return;

        int skip = _triggerHeld ? _activeTriggerVk : -1;

        /* 右 Alt 在不少键盘上是 **AltGr**：按下时系统会同时合成 Ctrl+Alt。
         * 触发键是它的时候，物理读到的那个 Ctrl 不能算进 combo ——
         * 否则层里每个键都被拼成 caps_ctrl_xxx，用户绑的 caps_up 永远查不到，
         * 表现就是"进层了，但层里的键全变成原生功能"。
         *
         * ★ 2026-12-03：AltGr 合成的那个 Ctrl **必须被显式清掉**，不能只是
         * "跳过更新"。跳过等于把它早先被 `UpdateModifierState` 置上的 true
         * 原样留着 —— 那正是"右 Alt 当触发键、层里按 W 打出 caps_ctrl_w"
         * 这条现场的另一半（见下面 SyncModifierFlag 的说明）。 */
        bool altGr = SameFamily(skip, VK.RMenu)
                     && PhysDownFamily(VK.RMenu)
                     && PhysDownFamily(VK.LControl);

        /* ★ 2026-12-03：触发键家族从"跳过更新"改成"**显式置 false**"。
         *
         * 旧写法是 `if (!SameFamily(skip, VK.LMenu) …) _laltDown = …` ——
         * 对"触发键本身就是 Alt"只做了"这次不更新"。而 `UpdateModifierState`
         * 在**本函数之前**已经把 `_laltDown` 置成 true 了（RAlt 的 down 事件
         * 当然会先把 Alt 记为按下），于是没人清它：
         *   · 层内每次按键都被拼成 `caps_lalt_xxx`；
         *   · 用户绑的是 `caps_xxx` → 查不到 → 走"层内未绑定 = 吞掉"分支；
         *   · 而原生钩子模式下 C# 的 `return true` 被丢弃
         *     （KeyboardHook.StartNativePump），吞键完全靠推给 iphook 的那张表，
         *     表里这条 vk 的掩码是"无修饰键时吞"→ 与"Alt 按着"不匹配 → 不吞。
         *   ⇒ 功能不执行，字符还漏给前台。CapsLock 层不犯，因为 CapsLock
         *     不在那 16 位掩码里 —— 所以只有"修饰键当触发键"的层坏。
         *
         * 顺序很重要：**先看"被我们吞着的修饰键"**（层内按下 Ctrl/Shift/Alt，
         * 系统层面它们从未按下，物理读数不可信），再看触发键家族。
         * 反过来的话，触发键是 ralt 时层内按下的 LAlt 会被误清。 */
        SyncModifierFlag(VK.LControl, ref _ctrlDown, self: SameFamily(skip, VK.LControl) || altGr);
        SyncModifierFlag(VK.LShift, ref _shiftDown, self: SameFamily(skip, VK.LShift));
        SyncModifierFlag(VK.LMenu, ref _laltDown, self: SameFamily(skip, VK.LMenu));
        SyncModifierFlag(VK.LWin, ref _lwinDown, self: SameFamily(skip, VK.LWin));
        SyncModifierFlag(VK.RWin, ref _rwinDown, self: SameFamily(skip, VK.RWin));
    }

    /// <summary>
    /// 校正一个修饰位（纯规则，没有计时/IO）。
    ///
    /// 三条优先级，从硬到软：
    ///   ① 这个键家族**正被我们吞着**（层内按下的修饰键）→ 只信事件流，不碰；
    ///   ② 它就是**触发键自己的家族**（<paramref name="self"/>）→ 显式置 false；
    ///   ③ 其余 → 物理状态可信，照实校正。
    ///
    /// ① 必须排在 ② 前面：触发键是 ralt 时，层内按下的 LAlt 同属 Alt 家族，
    /// 但它是**真的**按着（只是被我们吞掉了，物理读数不可信），不能清掉 ——
    /// 否则层里的 `caps_lalt_xxx` 绑定一条都命中不了。
    /// </summary>
    private void SyncModifierFlag(int family, ref bool flag, bool self)
    {
        if (SwallowedInFamily(family)) return;
        flag = !self && PhysDownFamily(family);
    }

    /// <summary>
    /// 这个修饰键（含左右/通用码）是不是**正被我们吞着**。
    ///
    /// <c>_swallowedUp</c> 里存的是"按下被吞掉、还没等到抬起"的键码。
    /// 这类键在系统看来根本没按下，物理状态不可信 —— 见上面的说明。
    /// </summary>
    private bool SwallowedInFamily(int vk)
    {
        foreach (int code in FamilyCodes(vk))
            if (_swallowedUp.ContainsKey(code)) return true;
        return false;
    }

    /// <summary>
    /// 仅供自检：查询某个修饰键当前被记为"按住"（Ctrl/Shift/Alt/Win）。
    /// </summary>
    internal bool ModifierHeldForTest(KeyModifiers which) => which switch    {
        KeyModifiers.Ctrl => _ctrlDown,
        KeyModifiers.Shift => _shiftDown,
        KeyModifiers.Alt => _laltDown,
        KeyModifiers.Win => _lwinDown || _rwinDown,
        _ => false,
    };

    /// <summary>仅供自检：手动跑一次阈值检查，不依赖计时器。</summary>
    public void CheckHoldThresholdForTest() => CheckHoldThreshold();

    /// <summary>
    /// 仅供自检：已经命中的文本片段数（命中后不一定真的注入文字 ——
    /// 焦点不可编辑、或者排队期间用户又打了字时会跳过，所以这里只统计
    /// "真的走到展开那一步"这件事）。
    /// </summary>
    internal int SnippetMatchesForTest { get; private set; }

    /// <summary>仅供自检：真正按出去的 Backspace 次数（用来证明"没删正文"）。</summary>
    internal int SnippetDeletesForTest { get; private set; }

    /// <summary>仅供自检：直接看/改片段缓冲，模拟"排队期间用户又打了字"。</summary>
    internal SnippetBuffer SnippetBufferForTest => _snippetBuffer;

    /// <summary>
    /// 仅供自检：伪造"上一次的焦点控件"，用来构造"用户换了一个输入框"这个场景。
    ///
    /// 真实焦点句柄只有在真机上才有意义（自检进程里焦点一直在同一个窗口上），
    /// 所以只能把记录值改成一个**不存在的句柄**，下一次按键就会判定"换控件了"
    /// —— 这正是 <see cref="NoteSnippetFocus"/> 要处理的那条路。
    /// </summary>
    internal IntPtr SnippetFocusForTest
    {
        get => _snippetFocusHwnd;
        set
        {
            _snippetFocusHwnd = value;
            /* 伪造的句柄没有归属关系可查：把顶层窗口一起清掉，
             * 下一次观测就按"上一个控件不在了"处理（与改造前等价）。 */
            _snippetFocusRoot = IntPtr.Zero;
        }
    }

    /// <summary>
    /// 仅供自检：替换"这一次看到的焦点控件"（连同它所属的顶层窗口）。
    ///
    /// 真实实现要问 GetGUIThreadInfo，而自检进程里的焦点一直在同一个窗口上，
    /// 没法构造出"打到一半、这一次只拿到顶层窗口"这个时序 ——
    /// 那正是 <see cref="NoteSnippetFocus"/> 要处理的那条路（见
    /// <see cref="ShouldResetSnippetFocus"/> 的说明）。
    /// 不设的时候行为与改造前完全一样（就是 <see cref="ForegroundFocusHandle"/>）。
    /// </summary>
    internal Func<(IntPtr Focus, IntPtr Root)>? FocusProbeForTest { get; set; }

    /// <summary>
    /// 仅供自检：替换"焦点能否接受文字"的判定。
    ///
    /// UIA 在没有交互桌面的环境里取不到东西，默认实现只能"按允许处理" ——
    /// 自检要能构造"焦点在按钮上"这个确切场景，就得能替掉它。
    /// 不设的时候行为与改造前完全一样（就是 <see cref="Text.EditableTarget.AllowsTextInput"/>）。
    /// </summary>
    internal Func<bool> EditableForTest { get; set; } = Text.EditableTarget.AllowsTextInput;

    /// <summary>
    /// 仅供自检：接管动作队列的投递，把"已排队、未执行"这段窗口留出来。
    /// 不设时正常投给 <c>_queue</c>。
    /// </summary>
    internal Func<Action, bool>? QueueForTest { get; set; }

    /// <summary>仅供自检：当前还有几个改键目标键处于"按下未松"的记账里。</summary>
    internal int PendingRemapsForTest
    {
        get { lock (_remapGate) return _remappedDown.Count; }
    }

    /// <summary>
    /// 仅供自检：把"最后一次按键活动"往前拨，用来复现
    /// "按住触发键、触发一个功能后停下来看了几秒"这个场景。
    ///
    /// 这个场景正是 v4.5.4 修的 bug：原来的自愈逻辑会在这时误判
    /// "抬起事件丢失"并把层踢掉，用户再按任何键就都变回原生功能了。
    /// </summary>
    public void SimulateIdleForTest(int milliseconds)
        => _lastKeyActivity = DateTime.Now.AddMilliseconds(-milliseconds);

    private System.Windows.Threading.DispatcherTimer? _holdTimer;

    public bool IsHookAlive => HookDelegatedToHost || _hook.IsRunning;

    /* ================= Raw Input 兜底 =================
     *
     * 低级钩子并不是万能的：远程桌面 / 向日葵 / ToDesk 的按键是注入事件，
     * 排在别的钩子后面时会被吞掉，于是**所有热键一起失灵**（用户看到的是
     * "Caps+Q 唤不出 Qbar"）。Raw Input 不受这个影响。
     *
     * 触发条件刻意收得很紧：只有钩子**连续 5 秒**一个事件都没收到、而 Raw Input
     * 还在报按键时，才把 Raw Input 当输入源喂给引擎；钩子一恢复就立刻交还，
     * 因此正常使用不会走这条路，也就不会出现"一个键触发两次"。
     */

    /// <summary>钩子静默多久后启用兜底（毫秒）。</summary>
    public const int RawFallbackQuietMs = 10000;

    /// <summary>
    /// "钩子漏键"要连续持续这么久才算数（毫秒）。
    ///
    /// 为什么不是"漏几个"：钩子和 Raw Input 是两条线程，Raw Input 往往先到；
    /// 泵线程 2ms 一拍，被调度挤一下就会晚几毫秒 —— 按"个数"判会把这种正常抖动
    /// 判成"钩子被摘"，进而弹提示 + 切 Raw Input（2026-12-02 17:24:30 现场）。
    /// 按"持续时间"判：真被摘掉的钩子永远不动，1 秒足够把它和抖动分开。
    /// </summary>
    public const int MissedGraceMs = 1000;

    private long _lastHookSample;
    private long _hookSeenAtMs;
    private long _rawFedCount;

    /// <summary>
    /// 兜底已启用、而且**吞不掉**按键时的通知（只抛一次）。
    ///
    /// 界面用它提示"热键能用，但按键还会传给当前程序"，
    /// 否则用户看到的是"长按 Tab 一边切层一边狂跳焦点"，比不生效更迷惑。
    /// </summary>
    public event Action? RawFallbackDegraded;

    /// <summary>现在是不是靠 Raw Input 在喂热键（诊断用）。</summary>
    public bool RawFallbackActive { get; private set; }

    /// <summary>连续漏掉的按键数（钩子没看到、Raw Input 看到了）。只用于日志。</summary>
    private int _missedStreak;

    /// <summary>
    /// 第一次"Raw Input 有键、钩子计数没动"的时刻（TickCount64）。0 = 没有漏。
    ///
    /// ★ 为什么需要它（2026-12-02 17:24:30 现场）：钩子和 Raw Input 是**两条线程**。
    /// 钩子回调把事件塞进无锁环，泵线程每 2ms 才把它取出来并 `++` 计数；
    /// 而 Raw Input 的事件直接进界面线程。用户隔一会儿回来敲第一串键时，
    /// 完全可能 3 个 Raw Input 事件都在泵 drain 之前到达 ——
    /// 旧判据"连漏 3 个"当场成立，于是弹「键盘钩子 10 秒没收到按键」并切 Raw Input，
    /// 而 18ms 后计数就追上来了（日志里能看到"已尝试重装→键盘钩子恢复"）。
    ///
    /// 所以判据从"漏了几个"改成"**连续漏了多久**"：泵线程再怎么被挤，
    /// 也不会连续 1 秒都拿不到一次调度；真被摘掉的钩子则是永远不动。
    /// </summary>
    private long _missedSinceMs;

    /// <summary>兜底一共喂了多少个按键（诊断用）。</summary>
    public long RawFallbackCount => Interlocked.Read(ref _rawFedCount);

    /// <summary>引擎启动时记一下"钩子刚才是活的"，避免一开始就误判。</summary>
    internal void MarkHookAlive() => _hookSeenAtMs = Environment.TickCount64;

    /// <summary>自检用：直接指定"上次看到钩子事件"的时刻。</summary>
    internal void SeedHookSeenAtForTest(long ms) => _hookSeenAtMs = ms;

    /// <summary>
    /// Raw Input 这一路收到按键时的入口。
    ///
    /// 纯决策部分抽成 <see cref="ShouldUseRawFallback"/>，便于自检。
    /// </summary>
    /// <param name="packetId">
    /// ★ 1.9.20：这颗**物理事件**的全链路唯一编号（`AppHost` 的 Raw Input 分发点分配）。
    /// 一路透传给 <c>MacroRecorder.Record</c> 做精确去重，0 表示调用方没有编号。
    /// </param>
    /// <returns>真的喂给引擎了吗</returns>
    public bool FeedFromRaw(int vk, bool down, long packetId = 0)
        => FeedFromRaw(vk, down, _hook.KeyEventCount, Environment.TickCount64, true, packetId);

    /// <summary>
    /// Raw Input 来的一颗键。<paramref name="physical"/> = 不是我们/别的程序注入的
    /// （由 Raw Input 的 `KeyObserved` 判定）。
    ///
    /// 自家窗口那条通道只认物理键：我们展开别名时会注入一长串字符与退格，
    /// 那些事件会**回到** Raw Input —— 混进片段缓冲就等于自己吃自己的输出。
    /// </summary>
    /// <param name="packetId">★ 1.9.20：这颗物理事件的唯一编号（见上面那个重载）。</param>
    public bool FeedFromRaw(int vk, bool down, bool physical, long packetId = 0)
        => FeedFromRaw(vk, down, _hook.KeyEventCount, Environment.TickCount64, physical, packetId);

    /// <param name="packetId">
    /// ★ 1.9.20：物理事件编号。非 0 时录制器走**精确去重**（同一颗键的另一条传输
    /// 带着同一个号，与两条传输相差多久无关）；同时把来源标成
    /// <see cref="MacroKeySource.RawFallback"/> —— 这是"引擎自己知道
    /// 这次是谁喂的"，AppHost 不需要知道那个枚举。
    /// </param>
    internal bool FeedFromRaw(int vk, bool down, long hookCount, long nowMs,
                              bool physical = true, long packetId = 0)
    {
        /* ★ Wave L-9：前台是不是自家窗口 —— 缓存值（前台监听）或此刻直接问系统。
         *
         * 只看缓存不够：前台监听的 WinEvent 回调投递到界面线程，与 Raw Input 的
         * WM_INPUT 同队排队；菜单刚 Show 出来那一下，按键的 Raw 事件完全可能先到，
         * 那一瞬 ForegroundProcess 还是上一个程序 → 自家窗口通道没生效。
         * 提权时投递给本进程窗口的输入进不了低级钩子（UIPI），这一格判定错了
         * 就等于把按键丢进黑洞（2026-12-17：菜单开着时松开的触发键抬起被丢，
         * 菜单关掉后层残留、鼠标左右键全被吞）。 */
        bool ownWindow = EffectiveOwnWindowInput(OwnWindowInputMode,
            ElevationHelper.IsElevated, ForegroundIsSelfNow());

        /* 自家窗口那一路只吃物理键（见 FeedFromRaw(vk,down,physical) 的说明）。
         * 别的路径保持原样：远程桌面里"每个键都是注入的"，那一路不能按物理键过滤。 */
        if (ownWindow && !physical) return false;

        /* ---- 宿主模式：本进程**一个键都不许喂** ----
         *
         * 钩子、吞键判定、层状态全在宿主进程里，动作由宿主通过管道转发过来。
         * 本进程只负责"执行动作"和"显示状态"。
         *
         * 这里以前没有拦截，后果是必然的：宿主模式下本进程自己的钩子计数恒为 0，
         * 于是 `_missedStreak` 一路累加、10 秒后 `ShouldUseRawFallback` 必然成立
         * —— 本进程开始用 Raw Input 喂自己的引擎，并且顺手 `RestartHook()` 又装了
         * **第二个低级钩子**。此时同一次按键会走两条独立的链：
         *   · 宿主：按键 → 宿主的层状态 → 转发动作 → 本进程执行；
         *   · 本进程：Raw Input → 本进程的层状态（另一份，且已被 ApplyRemote* 
         *     和这条自己的输入流搅乱）→ 直接执行动作。
         * 两份层状态一旦不同步，同一个键就会解析成**两个不同的绑定** ——
         * 用户看到的正是"按 Tab+T，QQ 和 WorkBuddy 一起打开"。
         *
         * 所以宿主模式下必须先退出，重装钩子的事交给 REHOOK 命令。 */
        if (HookDelegatedToHost) return false;

        /* ★ Wave L-9：这颗 Raw 事件是不是「当前按住触发键的物理抬起」。
         *
         * 是的话它必须走正常按键通道交给 OnTriggerUp：短按补发原键 / 双击判定 /
         * 修饰键清账 / TriggerHeldChanged 通知都挂在那条路上，不能在对账里被
         * ResetTriggerState 抢先复位（那样 OnTriggerUp 的 `!_triggerHeld` 早退，
         * 自家窗口前台期间的短按会丢掉 CapsLock 补发）。
         *
         * 所以这颗抬起：
         *   · 不做下面那种"先对账复位"；
         *   · 不受 hookJustMoved / 静默期门槛丢弃（哪怕钩子刚因为另一颗键动过计数，
         *     比如唤起附加菜单的 Win 按下 —— 15:40:03 现场就是这里把它丢了）。 */
        bool activeTriggerUp = physical && !down && _triggerHeld && SameKey(vk, _activeTriggerVk);

        /* ★ Wave L-9：其余物理键进来时，先用 Raw 的物理状态对账触发键。
         *
         * Raw 是设备级事件：不管钩子收没收到、这颗键是不是被钩子吞了、前台是不是自家窗口，
         * 它都看得见触发键的物理抬起。所以只要 Raw 看到过抬起（序号晚于本次会话开始时的基线），
         * 引擎就不能再停在"按住"上 —— 哪怕这颗键本身等下会被下面某个门槛丢掉。
         * 这一步放在最前面，现场那条 15:40:03 的丢抬起链路（钩子刚处理过 Win 按下 →
         * hookJustMoved 把随后的 Caps 抬起当重复丢掉）就从根上不成立了。
         * 触发键自己的抬起除外（见上）：交给 OnTriggerUp 走完整收尾。 */
        if (physical && !activeTriggerUp)
        {
            try { ReconcileTriggerWithPhysical("Raw Input 对账"); }
            catch (Exception ex) { CoreLog.Swallow(ex, "Raw Input：核对触发键"); }
        }

        /* 先数「钩子漏掉了几个键」：偶尔漏一个键是正常的（钩子被摘的那一刻、
         * 注入事件被上游钩子吃掉一次），连续漏掉 3 个才说明它真的不在链上了。
         * 以前单个键就接管，启动期一次误判就会把热键切到「吞不掉」的模式。 */
        /* 先看这一拍钩子计数有没有动：动了就清账；没动就记下"从什么时候开始漏"。 */
        if (hookCount == _lastHookSample)
        {
            Interlocked.Increment(ref _missedStreak);
            if (_missedSinceMs == 0) _missedSinceMs = nowMs;
        }
        else
        {
            _missedStreak = 0;
            _missedSinceMs = 0;
        }

        bool usable = ShouldUseRawFallback(hookCount, _lastHookSample, _hookSeenAtMs, nowMs,
                                           out bool hookJustMoved);

        /* 「钩子又动了」必须**最先**处理：
         * ShouldUseRawFallback 在 hookJustMoved 时返回 false，若沿用下面的
         * 早退分支，这段恢复逻辑永远走不到 —— RawFallbackActive 一直为 true、
         * 静默锚点也停在旧时间，钩子恢复后可能两边同时喂键。 */
        if (hookJustMoved)
        {
            /* ★ Wave L-9：前台是自家窗口时，钩子计数动过只能说明它处理了**之前**那颗键
             * （比如唤起菜单的 Caps+Win 里的 Win 按下），绝不代表眼前这颗 Raw 键也进过引擎。
             * 旧写法在这里一律当成"钩子已经处理过的重复键"丢掉并返回 —— 菜单开着时
             * 松开的触发键抬起恰好落在这条分支上，于是 _triggerHeld/_layerActive 永久残留，
             * 菜单关掉后层把未绑定的鼠标左右键全吞掉（用户只能疯狂按 Esc 退出层）。
             * 自家窗口通道不交还、不丢弃：对齐采样后继续往下把这颗键喂给引擎。 */
            if (!ownWindow && !activeTriggerUp)
            {
                _hookSeenAtMs = nowMs;
                _lastHookSample = hookCount;
                _missedStreak = 0;
                _missedSinceMs = 0;
                if (RawFallbackActive)
                {
                    CoreLog.Info("键盘钩子恢复，热键交还给它");
                    RawFallbackActive = false;
                    KeyboardHook.TraceNote($"raw-fallback OFF: 钩子恢复，hookCount={hookCount}");
                }
                return false;
            }
            if (activeTriggerUp && !ownWindow)
            {
                CoreLog.Info("触发键抬起没进钩子：Raw Input 补喂给 OnTriggerUp（不丢弃）");
            }
            _hookSeenAtMs = nowMs;
            _lastHookSample = hookCount;
            _missedStreak = 0;
            _missedSinceMs = 0;
        }

        /* ★ 自家窗口在前台：钩子可能一个键都收不到（Qbar 现场，2026-12-03）。
         *
         * 现场数据：`[钩子看护] installed=True eventCount=0` —— 钩子挂在链上、
         * 泵心跳也在跑，系统就是不回调；同一时刻 Raw Input 把 `;ipdv` 全收到了。
         * 这不是"被摘"，我们也没法让系统恢复投递，所以这里**不等 10 秒静默期**，
         * 直接把这条已经证明能用的通道接上，否则用户一开 Qbar 就等于把键盘交给空气。
         *
         * 不会重复喂：钩子真在工作时，下一颗键会让 `hookCount` 动 → 上面那段
         * `hookJustMoved` 立刻把兜底关掉并丢弃这颗 raw 键，两边只留一条。 */
        if (ownWindow && !RawFallbackActive)
        {
            RawFallbackActive = true;
            CoreLog.Warn($"[钩子] 自家窗口在前台（{(OwnWindowInputMode ? ForegroundProcess : SelfProcessName)}）" +
                         "而钩子没有计数：改由 Raw Input 驱动");
        }

        /* 「漏了多久」而不是「漏了几个」（2026-12-02 修）：泵线程 2ms 一拍，
         * Raw Input 直接进界面线程 —— 用户隔一会儿回来的第一串键很容易跑到泵前面，
         * 旧判据"连漏 3 个"当场成立，弹「键盘钩子 10 秒没收到按键」。
         * 真被摘掉的钩子是**永远**不动，多等这 1 秒不损失什么。 */
        long missedFor = _missedSinceMs == 0 ? 0 : nowMs - _missedSinceMs;
        /* 自家窗口那一格不看静默期：钩子在那里的表现不是"慢半拍"而是"彻底没有"，
         * 等那 1 秒毫无意义（用户已经开始打字了）。 */
        if ((!usable || missedFor < MissedGraceMs) && !ownWindow && !activeTriggerUp)
        {
            _lastHookSample = hookCount;
            return false;
        }

        _lastHookSample = hookCount;

        if (!RawFallbackActive)
        {
            RawFallbackActive = true;
            CoreLog.Warn($"键盘钩子已经 {RawFallbackQuietMs / 1000} 秒没收到任何按键，改由 Raw Input 触发热键" +
                         "（远程桌面 / 注入输入时是正常的）");
            /* 明文留痕：用户看到"改用 Raw Input"提示的这一刻，把当时的数字写下来 ——
             * 加密日志里翻不到，而这几个数就能分出"真被摘"还是"判据误伤"。 */
            KeyboardHook.TraceNote(
                $"raw-fallback ON: hookCount={hookCount} lastSample={_lastHookSample} " +
                $"missed={_missedStreak} missedForMs={nowMs - _missedSinceMs} quietMs={nowMs - _hookSeenAtMs} " +
                $"native={HookNativeMode} installed={HookInstalled}");

            /* 光靠 Raw Input 只能"触发"，**吞不掉**按键 —— 用户按住触发键时，
             * 前台会继续收到这个键（长按 Tab 就一直跳焦点）。
             * 所以这里先把钩子重装一次：装回来了就恢复"能吞"，吞不掉才降级。 */
            try
            {
                RestartHook();
                CoreLog.Info("已尝试重装键盘钩子（恢复后会自动接管，不用重启程序）");
            }
            catch (Exception ex) { CoreLog.Warn("重装键盘钩子失败：" + ex.Message); }

            RawFallbackDegraded?.Invoke();
        }

        Interlocked.Increment(ref _rawFedCount);
        /* ★ 2026-12-04（BUG-01）：兜底通道同样要分清注入与物理。
         * 钩子静默期间我们自己注入的键（展开别名时那一长串字符与退格）也会回到
         * Raw Input —— 按物理键处理就是自己吃自己的输出：片段缓冲里出现我们的正文，
         * 正文里含触发词时下一颗空格会再展开一次（自激）；注入的 Ctrl/Shift/Alt 还会
         * 被 `UpdateModifierState` 记成「用户按着」，之后每个键都被拼成 `caps_ctrl_xxx`。
         *
         * 注入键一律放行、不参与判定（与 OnKeyEvent 对 injectLevel >= 0 的处理一致）。
         * 远程桌面不受影响：它的键 `hDevice` 指向 `ROOT\RDP_*` 虚拟设备 → physical == true。 */
        /* ★ 1.9.20：把物理事件编号与来源一起透传下去。
         *
         * 来源**在这里**判定，不麻烦 AppHost：这条路的调用方有带编号的（AppHost 的
         * Raw Input 分发点、补喂通道），也有不带的（自检 / 旧调用点）——
         * 带编号的就是 Raw 兜底那条传输（`RawFallback`），不带编号的按钩子对待。
         * 分不清来源，录制器就没法区分"同一颗键的两条传输"（要折叠）和
         * "同一条传输的自动重复"（必须原样保留）。 */
        OnKeyEvent(vk, down, injectLevel: physical ? -1 : 0,
                   packetId: packetId,
                   macroSource: packetId != 0
                       ? MacroKeySource.RawFallback
                       : MacroKeySource.Hook);
        return true;
    }

    /// <summary>
    /// 该不该用 Raw Input 兜底（纯函数）。
    ///
    /// 两条判据：
    ///   ① 钩子的事件计数这期间**一动没动**；
    ///   ② 距上次看到钩子事件已经超过 <see cref="RawFallbackQuietMs"/>。
    /// </summary>
    internal static bool ShouldUseRawFallback(
        long hookCount, long lastSample, long hookSeenAtMs, long nowMs, out bool hookJustMoved)
    {
        hookJustMoved = hookCount != lastSample;
        if (hookJustMoved) return false;
        if (hookSeenAtMs == 0) return false;
        return nowMs - hookSeenAtMs >= RawFallbackQuietMs;
    }

    /// <summary>
    /// 停掉本进程的钩子，把输入交给宿主进程（宿主崩溃后重启接管时用）。
    ///
    /// 与 <see cref="RestartHook"/> 的区别：这里**不**再安装钩子，而是先把
    /// <see cref="HookDelegatedToHost"/> 置真再停，避免任何一侧顺手又装回去。
    /// 调用方负责：宿主没起来时把它置回 false 并 <see cref="RestartHook"/>。
    /// </summary>
    public void DetachHookForHost()
    {
        try { ReleaseRemappedKeys(); } catch (Exception ex) { CoreLog.Swallow(ex, "切换宿主前松开改键"); }
        try { ResetTriggerState("切换钩子宿主"); } catch (Exception ex) { CoreLog.Swallow(ex, "切换宿主前复位状态"); }

        HookDelegatedToHost = true;
        try { _hook.Stop(); } catch (Exception ex) { CoreLog.Swallow(ex, "停用本进程钩子"); }
    }

    /// <summary>重装钩子（自愈用）。</summary>
    public void RestartHook()
    {
        /* 宿主模式下钩子**不在本进程**：在这里 Restart 只会装出第二个钩子，
         * 于是同一按键被两个引擎各执行一次（历史上"按一下打开两个程序"的事故）。
         * 要在宿主里重装，主程序发 REHOOK 命令给宿主。 */
        if (HookDelegatedToHost) return;

        /* 重装前先松开所有改键目标键：旧钩子如果漏收了抬起，
         * 账本里的目标键会永远按着 —— 重装之后更没人去松它。 */
        try { ReleaseRemappedKeys(); } catch (Exception ex) { CoreLog.Swallow(ex, "重装钩子前松开改键"); }

        /* 状态复位：旧钩子可能漏收了修饰键的抬起，账本里会一直留着"按着"。
         * 不复位的话，重装之后第一次组合键就会被拼成多余的前缀。 */
        try { ResetTriggerState("钩子重装"); } catch (Exception ex) { CoreLog.Swallow(ex, "重装钩子前复位状态"); }

        _hook.Restart();

        /* ⚠ 这里**不能**刷新「钩子活着」的时间锚。
         *
         * 重装成功只代表 SetWindowsHookEx 返回了句柄，不代表它真的会回调。
         * 一旦刷新，兜底的"静默超过 10 秒"判据就要从此刻重新计满 10 秒，
         * 而这段时间里热键是彻底不响应的 —— 等于把兜底自己废掉。
         * 连漏计数也**不清**：清了以后紧跟着的每个键都要重新攒 3 次，
         * 用户会看到"重装之后头两个键又丢了"。 */
        RawFallbackActive = RawFallbackActive;
    }

    /// <summary>
    /// 钩子线程还活着吗。
    ///
    /// 句柄在、<see cref="IsHookAlive"/> 为 true，并不等于真的还在收键 ——
    /// 被系统摘钩或线程卡死时两者都还是 true。录制前 / 诊断时用它探一下。
    /// </summary>
    public bool PingHook(int timeoutMs = 400) => _hook.Ping(timeoutMs);

    /// <summary>钩子回调的最长耗时（毫秒），长期超过 100ms 就要查是谁卡住了。</summary>
    public double HookMaxCallbackMs => _hook.MaxCallbackCostMs;

    /// <summary>钩子句柄是否非零（诊断用）。</summary>
    public bool HookInstalled => _hook.HookInstalled;

    /// <summary>键盘钩子当前是否由 iphook.dll（原生）接管。诊断/日志用。</summary>
    public bool HookNativeMode => _hook.NativeMode;

    /// <summary>
    /// 原生模式下**消费端**（泵线程）还活着吗。
    ///
    /// ★ 2026-12-14：`IsHookAlive` / `HookInstalled` / `PingHook` 全都只看
    /// "钩子挂在链上""线程有响应"，泵线程死了它们照样全绿 —— 现场那句
    /// "钩子=正常，钩子响应=正常"就是假绿。这条是新加的**真实**判据，
    /// 只给新日志与探针用，`IsHookAlive` 的既有语义一个字都不动（别处还在用）。
    /// </summary>
    public bool HookPumpAlive => _hook.NativePumpAlive;

    /// <summary>泵线程累计心跳（每轮泵循环 +1）。探针用它做差判断"泵还在动吗"。</summary>
    public long HookPumpBeats => _hook.NativePumpBeats;

    /// <summary>泵心跳停了多少毫秒（0 = 在动 / 非原生模式，-1 = 还没跑过第一轮）。</summary>
    public long HookPumpStalledMs => _hook.NativePumpStalledMs;

    /// <summary>
    /// 泵心跳停滞时间的**可读**版本（日志用）。
    ///
    /// 为什么单独来一个：`HookPumpStalledMs` 用 -1 表示"还没跑过第一轮"，
    /// 直接写进日志就是"心跳停在 -1ms 前"这种鬼话 —— 排查时最容易把人带偏。
    /// </summary>
    public string HookPumpStalledText =>
        HookPumpStalledMs < 0 ? "从未跑过" : $"{HookPumpStalledMs}ms";

    /// <summary>
    /// 原生钩子**自己**收到的事件累计数（C# 模式下恒 0）。
    /// 和 <see cref="KeyEventCount"/> 做差就是「钩子在不在 / 泵在不在」的分水岭。
    /// </summary>
    public long HookNativeEventCount => _hook.NativeEventCount;

    /// <summary>
    /// 泵线程死了就重建（只重建泵，不重装钩子）。返回 true = 这次真的重建了。
    /// </summary>
    public bool EnsureHookPump(string why) => _hook.EnsureNativePump(why);

    /// <summary>
    /// 强制重建泵（PumpStalled 的受控修法）：先绑 ring 新消费代次，再起新泵。
    /// 只有设置里的 ForcePumpRebuild 打开时探针才会调它，默认路径完全不碰。
    /// </summary>
    public bool ForceRebuildHookPump(string why) => _hook.ForceRebuildNativePump(why);

    /// <summary>本进程当前有没有在装钩子（宿主模式下为 false）。</summary>
    public bool HookOwned => _hook.IsRunning;

    /// <summary>
    /// 钩子是否由独立宿主进程负责。
    ///
    /// 为 true 时：<see cref="IsHookAlive"/> 一律报"正常"，
    /// 各处的看门狗/自愈逻辑都不会再去装第二个钩子（两个钩子会互相打架）。
    /// </summary>
    public bool HookDelegatedToHost { get; set; }

    /// <summary>钩子线程状态（诊断用）。</summary>
    public string HookThreadState => _hook.ThreadState;

    /// <summary>钩子回调是不是正卡着（毫秒，0 = 没卡）。</summary>
    public long HookCallbackStuckMs => _hook.CallbackStuckMs;

    /// <summary>卡住时正在处理的键（诊断用）。</summary>
    public int HookStuckVk => _hook.StuckVk;

    /// <summary>
    /// 钩子自检：自己敲一个不带标记的 F24，看钩子收不收得到。
    /// false = 钩子已经不在链上了（或线程卡死），应当重装。
    /// </summary>
    public bool? ProbeHook(int timeoutMs = 400) => _hook.SelfProbe(timeoutMs);

    /// <summary>
    /// 全局鼠标按键事件透传（屏幕物理坐标 + 鼠标消息）。
    /// Qbar 面板打开期间订阅，实现"点面板外面就收起" ——
    /// 任务栏不换前台、Deactivated 不触发，只能靠这个兜底。
    /// 回调运行在钩子线程：只做判断，别碰界面。
    /// </summary>
    public event Action<int, int, int>? MouseDownEvent
    {
        add => _hook.MouseDownEvent += value;
        remove => _hook.MouseDownEvent -= value;
    }

    /// <summary>诊断：让钩子把收到的按键写进日志。</summary>
    public void EnableKeyTrace() => _hook.TraceKeys = true;

    /// <summary>诊断：钩子累计收到的按键数。</summary>
    public long KeyEventCount => _hook.KeyEventCount;

    /// <summary>
    /// 挂起 / 恢复的真正入口之一：宏录制器被设置时自动挂起，
    /// 被清空（null）时自动恢复。录制期间层逻辑完全不拦截按键 ——
    /// 否则用户按 Caps+X 想录"打开 Qbar"，屏幕上却真弹出了 Qbar，
    /// 录到的原始键序与回放时的行为对不上。
    /// </summary>
    public MacroRecorder? MacroRecorder
    {
        get => _recorder;
        set
        {
            _recorder = value;
            // 挂起/恢复走属性 setter，复用状态复位逻辑
            Suspended = value != null;
        }
    }

    private MacroRecorder? _recorder;

    /// <summary>
    /// 宏播放器。引擎用它做两件事：播放中按 Esc 取消、以及判断"当前是否在播放宏"。
    /// 由 AppHost 在启动时接上。
    /// </summary>
    public MacroPlayer? MacroPlayer { get; set; }

    /// <summary>
    /// 直接喂一个按键给状态机（不经过真实钩子），用于自检。
    /// </summary>
    /// <param name="nativeFlags">
    /// 原生层给的事件标志，语义与 <see cref="KeyboardHook.KeyEvent"/> 的第四个参数一致
    /// （bit31 = 这一条在原生层已经被吞键表吞掉）。默认 0 = 托管钩子那条路。
    /// ★ 2026-12-04（BUG-04）：自检必须能喂这一位 —— 「预装吞空格的补发判据」
    /// 现在只认这个事实，不再用 <c>_snippetSpaceArmed</c> 去猜。
    /// </param>
    public bool SimulateKey(int vk, bool down, uint nativeFlags = 0)
        => OnKeyEvent(vk, down, injectLevel: -1, nativeFlags);

    /// <summary>仅供自检：走真实的鼠标按键入口（含 Wave L-9 的触发键对账）。</summary>
    internal bool SimulateMouseButtonForTest(int vk, bool down)
        => OnMouseButton(vk, down, injected: false);

    /// <summary>
    /// 仅供自检 / 探针：把注入的按键也当作真实按键处理。
    ///
    /// 正常运行时必须保持 false —— 否则自己发出的合成按键会被自己再次拦截，
    /// 形成自我触发。测试无法产生真实硬件按键，只能靠合成，故测试时打开。
    /// </summary>
    public bool AcceptInjectedForTest { get; set; }

    /// <summary>
    /// 仅供自检：跳过长按阈值，触发键一按下就立即进入层模式。
    ///
    /// 真实运行靠 <see cref="_holdTimer"/> 在阈值到点时切层；
    /// 自检没有真实时间流逝，无法等 200ms，所以用这个开关直接进层。
    /// </summary>
    public bool EnterLayerImmediatelyForTest { get; set; }

    /// <summary>
    /// 仅供自检：模拟一次"短按"（不进入层模式）。
    ///
    /// <see cref="EnterLayerImmediatelyForTest"/> 会让每次按下都进层，
    /// 那样就没法测短按 / 双击路径了。自检在需要测短按时打开这个开关，
    /// 让本次按下按"未超时"处理。
    /// </summary>
    public bool SimulateShortPressForTest { get; set; }

    /// <summary>
    /// 迄今为止"补发原键（短按回放）"执行过多少次。仅供自检观察：
    /// 长按绝不该产生补发，否则就是"松手后又跳一次焦点"。
    /// </summary>
    public int TapReplayCountForTest { get; private set; }

    /// <summary>
    /// 钩子回调抛异常时的兜底决策（fail-closed）。
    ///
    /// 语义必须与正常路径一致，否则会凭空造出"层里按什么都没反应"：
    ///   · 层已激活   → 这个键本来就归本层接管 → 吞；
    ///   · 触发键按住 → 只吞触发键自己（其余键还没进层，放行不影响日常输入）；
    ///   · 其余情况   → 放行，与异常发生前的行为保持一致。
    /// </summary>
    private int _errorStreak;
    private long _lastErrorAtMs;

    internal bool ShouldSwallowOnError(int vk)
    {
        CountEngineError();

        if (!Enabled) return false;
        if (_layerActive) return true;
        if (!_triggerHeld) return false;
        try { return IsTrigger(_settings(), vk); }
        catch { return true; }   // 连判定都抛了：按触发键处理，宁可吞掉
    }

    /// <summary>
    /// 统计回调异常；短时间内连续多次 → 状态机可能已经不一致，做一次恢复。
    ///
    /// 为什么必须做：异常多半发生在"按下被吞、状态只更新了一半"的时候；
    /// 接着后续按键就会带着错误的修饰键前缀、或者层永远退不出去。
    /// 恢复动作走后台线程：钩子线程里只计数，不做输入操作。
    /// </summary>
    private void CountEngineError()
    {
        long now = Environment.TickCount64;

        /* 超过 10 秒清零：偶发的单次异常不需要恢复。 */
        if (now - _lastErrorAtMs > 10_000) _errorStreak = 0;
        _lastErrorAtMs = now;

        if (++_errorStreak < 3) return;
        _errorStreak = 0;

        CoreLog.Warn("按键回调连续异常 3 次，执行一次状态恢复（松开改键目标键与修饰键，复位层）");

        _ = System.Threading.Tasks.Task.Run(() =>
        {
            try
            {
                ResetTriggerState("回调连续异常");
                ReleaseRemappedKeys();
                InputSender.ReleaseTrackedModifiers();
                InputSafety.ReleaseAll();
            }
            catch (Exception ex) { CoreLog.Swallow(ex, "异常后恢复"); }
        });
    }
}
