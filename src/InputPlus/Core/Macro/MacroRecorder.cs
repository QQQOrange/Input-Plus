using System.Diagnostics;
using InputPlus.Core.Input;
using InputPlus.Core.Settings;

namespace InputPlus.Core.Macro;

/// <summary>
/// 宏录制器。
///
/// 录制期间**照常透传按键**（不吞键，不影响用户正常操作），
/// 只把每次事件连同高精度时间戳记下来；
/// 停止时把相邻事件的时间差转成"延迟步骤"，得到可编辑的宏。
///
/// 两个关键取舍：
///  1. 修饰键**不压平成组合键**。Ctrl+C 录成
///     KeyDown(Ctrl) / Delay / KeyDown(C) / … / KeyUp(C) / KeyUp(Ctrl)，
///     这样用户事后可以单独改某一边的时长。压平成"组合键"就改不动了。
///  2. 时间戳用 Stopwatch（QueryPerformanceCounter），
///     不用 DateTime.Now —— 后者只有 15ms 分辨率，录出来的节奏全是乱的。
/// </summary>
public sealed class MacroRecorder
{
    private readonly object _gate = new();
    private readonly List<KeyLog> _events = new();
    private readonly Stopwatch _clock = new();
    private bool _recording;

    /// <summary>
    /// 最近若干**已记录**的事件（来源无关的去重账），只保留很短一截。
    ///
    /// ★ 1.9.19：这本账以前叫 `_hookRecent`，**只有钩子侧往里写**，也只有
    /// <see cref="RecordRaw"/> 拿它去查 —— 于是 `Record` 从设计上就从不做去重。
    /// 现场（2026-12-13 16:07:48 那次录制）里同一个键在同一毫秒被记了两遍：
    /// <code>
    /// 16:07:49.352 [INFO] 宏录制（Raw Input 补录）：vk=0x14 down=True
    /// 16:07:49.352 [INFO] 宏录制：vk=0x14 down=True
    /// </code>
    /// 用户只按了 <c>5 2 1 5 2 1</c>，录出来却是 <c>55 22 11 55 22 11</c>。
    ///
    /// 根因是<b>两条投喂路径互相不知道对方记过什么</b>：
    ///   ① `AppHost` 的 `_deviceTracker.KeyObserved` → <see cref="RecordRaw"/>（Raw 直录）；
    ///   ② `HotkeyEngine.OnKeyEventCore` → <see cref="Record"/>。而 ② 的上游**既可能是真低级钩子，
    ///      也可能是 `FeedFromRaw` 喂进来的 Raw 键** —— 录制宏时前台就是本程序（宏页面），
    ///      `HotkeyEngine` 的 `RawFallbackActive` 兜底恒定生效，于是同一颗物理按键：
    ///      Raw 直录一次 + 引擎（Raw 兜底）再录一次 = 两遍。
    ///
    /// 结论：<b>`Record` 的"来源"不可信，去重只能按**物理按键**做</b>，
    /// 所以这本账现在由两个入口**共同读写**（见 <see cref="IsDuplicateKey"/>）。
    /// </summary>
    private readonly List<(int Vk, bool Down, long Tick)> _recent = new();

    /// <summary>去重账最多保留多少条（80ms 的窗口，这么长足够盖住任何抖动）。</summary>
    private const int RecentCapacity = 64;

    /// <summary>两路来源重合时的判定窗口（毫秒）。</summary>
    public const int DedupWindowMs = 80;

    /// <summary>本次录制里来自键盘钩子的事件数。</summary>
    public int HookEventCount { get; private set; }

    /// <summary>本次录制里由 Raw Input 补录的事件数（钩子没看到的那部分）。</summary>
    public int RawEventCount { get; private set; }

    /// <summary>
    /// 本次录制里被滤掉的自检探针数（诊断用）。
    ///
    /// 正常情况下它应当等于"录制期间跑过的探针轮数"：探针是我们自己敲的 F24，
    /// 一次都不该进宏。录制结束后这条数字会写进"宏录制完成"那行日志。
    /// </summary>
    public int SelfTestDroppedCount => Volatile.Read(ref _selfTestDropped);

    private int _selfTestDropped;

    /// <summary>
    /// 本次录制里被**去重**跳过的重复投喂数（诊断用）。
    ///
    /// ★ 1.9.19：现场那次"每个键记两遍"修好之后，这个数字就是修复生效的证据 ——
    /// 它应该稳定在"大约等于事件数"的量级（每个键被两路各投一次，第二路被跳过），
    /// 而不再是「宏里凭空多出一倍步骤」。写成 0 才可疑：说明兜底/钩子只剩一路在投，
    /// 或者去重没走到。<see cref="Stop"/> 那行日志会把它报出来。
    /// </summary>
    public int DedupSkippedCount => Volatile.Read(ref _dedupSkipped);

    private int _dedupSkipped;

    /// <summary>探针滤除的日志只写一次（探针会一轮一轮来，刷屏没意义）。</summary>
    private bool _selfTestFilterLogged;

    /// <summary>两次按键之间小于这个毫秒数就不生成延迟步骤（抖动滤除）。</summary>
    public const int MinDelayMs = 15;

    /// <summary>录到一个按键。<see cref="Vk"/> 是虚拟键码，<see cref="Down"/> 按下还是抬起，
    /// <see cref="Ms"/> 是距录制开始的毫秒。</summary>
    public readonly record struct KeyLog(int Vk, bool Down, long Ms);

    /// <summary>
    /// 每录到一个按键就触发一次 —— **在键盘钩子线程上同步触发**。
    ///
    /// 订阅方必须立刻返回（界面侧只做 <c>Dispatcher.BeginInvoke</c>），
    /// 否则会拖慢钩子回调；钩子回调超过 ~300ms 系统会静默把钩子摘掉。
    /// </summary>
    public event Action<int, bool, long>? Recorded;

    /// <summary>是否正在录制。</summary>
    public bool IsRecording
    {
        get { lock (_gate) { return _recording; } }
    }

    /// <summary>已录制的事件数（界面显示用）。</summary>
    public int EventCount
    {
        get { lock (_gate) { return _events.Count; } }
    }

    /// <summary>已录制的毫秒数。停止后保留最终值（界面要用它显示总时长）。</summary>
    public long ElapsedMs
    {
        get { lock (_gate) { return _clock.ElapsedMilliseconds; } }
    }

    /// <summary>已录事件的一份快照（页面被重建 / 重新进入时用来还原实时列表）。</summary>
    public IReadOnlyList<KeyLog> Snapshot()
    {
        lock (_gate) { return _events.ToArray(); }
    }

    public void Start()
    {
        lock (_gate)
        {
            _events.Clear();
            _recent.Clear();
            _clock.Restart();
            _recording = true;
            HookEventCount = 0;
            RawEventCount = 0;
            Interlocked.Exchange(ref _selfTestDropped, 0);
            Interlocked.Exchange(ref _dedupSkipped, 0);
            _selfTestFilterLogged = false;
        }
    }

    /// <summary>
    /// 这条事件是不是程序自己的自检探针（应当**完全**看不见：不录、不计数、不抛事件）。
    ///
    /// 钩子那条路按 <see cref="InputSender.LevelSelfTest"/> 认得出来，Raw Input 那条路认不出
    /// （它拿不到 dwExtraInfo）—— 而钩子静默时 Raw Input 恰恰是唯一来源。
    /// 现场（2026-12-14）：用户只按了 Caps，宏里却多出一颗 F24，就是这么进来的。
    ///
    /// 这是纵深防御的第二层：Raw Input 分发点在进录制器**之前**已经挡了一次
    /// （AppHost 的 `_deviceTracker.KeyObserved`），这里再挡一次，免得将来
    /// 换个入口喂事件时又漏过去。
    ///
    /// 日志留给调用方在**锁外**打（`out wantLog`）：这个方法的调用方是钩子线程，
    /// 而它已经在 `_gate` 里了 —— 回调里做 IO 一旦超过 300ms，系统会把钩子摘掉，
    /// 那正是这个项目一直在打的那类事故。
    /// </summary>
    private bool DropSelfTest(int vk, out bool wantLog)
    {
        wantLog = false;
        if (!InputSender.IsSelfTestEcho(vk)) return false;

        Interlocked.Increment(ref _selfTestDropped);
        if (_selfTestFilterLogged) return true;
        _selfTestFilterLogged = true;
        wantLog = true;
        return true;
    }

    /// <summary>
    /// 喂一个真实按键给录制器（由引擎回调调用，必须极快）。
    ///
    /// ★ 1.9.19：这里**也要去重**。以前只有 <see cref="RecordRaw"/> 查重，
    /// 而 `Record` 的上游既可能是真低级钩子、也可能是 `FeedFromRaw` 喂进来的
    /// Raw 键（自家窗口在前台时 `RawFallbackActive` 恒生效）—— 于是同一颗物理按键
    /// 被 Raw 直录一次、再被这里录一次（现场日志里那对同一毫秒的同名事件）。
    /// 因为这条路的"来源"根本不可信，去重只能按物理按键判定，见 <see cref="IsDuplicateKey"/>。
    /// </summary>
    public void Record(int vk, bool down)
    {
        long ms = 0;
        int count = 0;
        int skipped = 0;
        bool filtered;
        bool logFiltered;
        bool duplicate = false;
        lock (_gate)
        {
            if (!_recording) return;

            filtered = DropSelfTest(vk, out logFiltered);
            if (!filtered)
            {
                long now = Environment.TickCount64;
                if (IsDuplicateKey(_recent, vk, down, now, DedupWindowMs))
                {
                    /* 同一颗物理按键已经由另一条路径记过了：
                     * 不写 _events、不计数、不抛 Recorded —— 现场那"两遍"就是这么来的。 */
                    duplicate = true;
                    skipped = ++_dedupSkipped;
                }
                else
                {
                    ms = _clock.ElapsedMilliseconds;
                    _events.Add(new KeyLog(vk, down, ms));
                    count = _events.Count;
                    HookEventCount++;
                    Remember(vk, down, now);
                }
            }
        }

        if (filtered)
        {
            // 探针：不录、不计数、不抛 Recorded（日志每场录制只写第一条）
            if (logFiltered) LogSelfTestFiltered(vk, down);
            return;
        }

        if (duplicate)
        {
            // 只在最初几条打日志：这条路每颗键都会被走一遍，刷屏没意义
            if (skipped <= 3) LogDedupSkipped("引擎交付", vk, down);
            return;
        }

        if (count <= 3)
            CoreLog.Info($"宏录制：vk=0x{vk:X2} down={down}");

        // 事件在锁外抛：订阅方可能要抢别的锁，锁里回调容易互相等死
        try { Recorded?.Invoke(vk, down, ms); }
        catch (Exception ex) { CoreLog.Warn("宏录制事件回调出错：" + ex.Message); }
    }

    /// <summary>探针被滤掉的第一条日志（锁外调用）。</summary>
    private static void LogSelfTestFiltered(int vk, bool down)
        => CoreLog.Info($"宏录制：滤掉自检探针 vk=0x{vk:X2} down={down}" +
                        "（程序自己敲的 F24，不是用户按键）");

    /// <summary>去重跳过的日志（锁外调用）。</summary>
    private static void LogDedupSkipped(string source, int vk, bool down)
        => CoreLog.Info($"宏录制：{source} 的这颗键已被另一条路径记过，跳过 vk=0x{vk:X2} down={down}" +
                        $"（{DedupWindowMs}ms 内同方向、且之后没有同键反向事件 = 同一颗物理按键）");

    /// <summary>把一条**真的记下来**的事件写进去重账（必须在 <see cref="_gate"/> 内调用）。</summary>
    private void Remember(int vk, bool down, long tick)
    {
        _recent.Add((vk, down, tick));
        if (_recent.Count > RecentCapacity) _recent.RemoveRange(0, _recent.Count - RecentCapacity);
    }

    /// <summary>
    /// Raw Input 补录：只有**这颗物理按键还没被记过**时才计入。
    ///
    /// 为什么需要：远程桌面 / 向日葵这类工具的按键可能走驱动、注入等路径，
    /// 低级键盘钩子收不到（日志里"宏录制开始"之后一片空白就是这么来的），
    /// 但 Raw Input 仍然能收到。两路都会到的情况靠时间窗去重。
    ///
    /// ★ 1.9.19：去重账改成来源无关（<see cref="_recent"/> 由两个入口共同读写），
    /// 判定交给 <see cref="IsDuplicateKey"/> —— 以前只查 `_hookRecent`，
    /// 而钩子不投递时那本账是空的，等于没去重。
    /// </summary>
    /// <returns>真的记下来了吗</returns>
    public bool RecordRaw(int vk, bool down)
    {
        long ms = 0;
        int count = 0;
        int skipped = 0;
        bool filtered;
        bool logFiltered;
        bool duplicate = false;
        lock (_gate)
        {
            if (!_recording) return false;

            /* ★ 1.9.18：探针在 Raw Input 这条路上认不出标记，全靠这本账挡。 */
            filtered = DropSelfTest(vk, out logFiltered);
            if (!filtered)
            {
                long now = Environment.TickCount64;
                if (IsDuplicateKey(_recent, vk, down, now, DedupWindowMs))
                {
                    duplicate = true;
                    skipped = ++_dedupSkipped;
                }
                else
                {
                    ms = _clock.ElapsedMilliseconds;
                    _events.Add(new KeyLog(vk, down, ms));
                    count = _events.Count;
                    RawEventCount++;
                    Remember(vk, down, now);
                }
            }
        }

        if (filtered)
        {
            if (logFiltered) LogSelfTestFiltered(vk, down);
            return false;
        }

        if (duplicate)
        {
            if (skipped <= 3) LogDedupSkipped("Raw Input 直录", vk, down);
            return false;
        }

        if (count <= 3)
            CoreLog.Info($"宏录制（Raw Input 补录）：vk=0x{vk:X2} down={down}");

        try { Recorded?.Invoke(vk, down, ms); }
        catch (Exception ex) { CoreLog.Warn("宏录制事件回调出错：" + ex.Message); }
        return true;
    }

    /// <summary>
    /// 这条投喂是不是**同一颗物理按键的重复投递**（两条路径各来一遍）。
    ///
    /// 纯函数、不碰状态：自检可以直接断言真值表，不用造真实按键。
    ///
    /// 判定规则（★ 1.9.19，来源无关）：
    ///  1. 从**最新**往回找第一条"同 vk、同方向、落在 <paramref name="windowMs"/> 窗内"的记录，当作锚点；
    ///     找不到 → 不是重复。
    ///  2. 锚点**之后**只要出现过**同 vk 的反方向**事件（例如 down 之后出现过 up），
    ///     就说明中间隔着一次完整的按下/抬起 —— 这是**新的一次按键**，必须记。
    ///  3. 锚点之后没有反向事件 → 是同一颗按键被两路各投了一次 → 判为重复，跳过。
    ///
    /// 为什么不能"同 vk + 同方向 + 窗内就算重复"：真连按会被误杀。
    /// `l l`、`00` 这类双击的 down 间隔实测可以只有 40~70ms，全落在 80ms 窗内 ——
    /// 第 2 条就是为它们留的活口（第二颗 down 之前已经出现过第一颗的 up）。
    ///
    /// 为什么锚点取**最新**那条而不是任意一条：三路重叠时账上会有多条同向记录
    /// （down、up、down，再来一份 down 的副本）。取最新那条才对得上"上一颗是谁"；
    /// 取最早那条会看到它后面的 up，把真正的副本误判成新按键。
    /// </summary>
    internal static bool IsDuplicateKey(
        IReadOnlyList<(int Vk, bool Down, long Tick)> recent, int vk, bool down, long now, int windowMs)
    {
        int anchor = -1;
        for (int i = recent.Count - 1; i >= 0; i--)
        {
            var e = recent[i];
            if (e.Vk != vk || e.Down != down) continue;
            long delta = now - e.Tick;
            if (delta > windowMs || delta < -windowMs) continue;
            anchor = i;
            break;
        }
        if (anchor < 0) return false;

        for (int i = anchor + 1; i < recent.Count; i++)
        {
            var e = recent[i];
            if (e.Vk == vk && e.Down != down) return false;
        }
        return true;
    }

    /// <summary>
    /// 停止录制并生成宏。生成后未知键名的步骤用 <c>vk0x??</c> 形式保存，
    /// <see cref="KeyName.VkOf"/> 支持回解析，播放时不会丢步。
    /// </summary>
    /// <param name="name">宏名称</param>
    /// <param name="fixedDelayMs">
    /// 大于 0 时，**所有**间隔都写成这个固定值（用户要的是"节奏稳定"，不是"真实节奏"）。
    /// 0 = 按录到的真实间隔。
    /// </param>
    public Core.Settings.Macro Stop(string name, int fixedDelayMs = 0)
    {
        lock (_gate)
        {
            _recording = false;
            _clock.Stop();
            var sw = _clock.ElapsedMilliseconds;
            var events = _events.ToList();

            var macro = new Core.Settings.Macro { Name = name };

            // 第一个事件之前可能等了很久（用户在想），不留这段
            foreach (var (e, i) in events.Select((e, i) => (e, i)))
            {
                if (i > 0)
                {
                    if (fixedDelayMs > 0)
                    {
                        /* 固定延迟：每个按键之间都插一个同样的等待。
                         * 不在这里滤掉"太小"的间隔 —— 用户要的就是均匀节奏。 */
                        macro.Steps.Add(new MacroStep { Kind = "delay", DelayMs = fixedDelayMs });
                    }
                    else
                    {
                        int gap = (int)(e.Ms - events[i - 1].Ms);
                        if (gap >= MinDelayMs)
                        {
                            macro.Steps.Add(new MacroStep { Kind = "delay", DelayMs = gap });
                        }
                    }
                }

                macro.Steps.Add(new MacroStep
                {
                    Kind = e.Down ? "keyDown" : "keyUp",
                    Key = KeyName.NameOf(e.Vk) ?? $"vk0x{e.Vk:X2}",
                });
            }

            // 收尾补一个延迟，避免循环播放时按键贴在一起
            if (macro.Steps.Count > 0)
            {
                macro.Steps.Add(new MacroStep
                {
                    Kind = "delay",
                    DelayMs = fixedDelayMs > 0 ? fixedDelayMs : 100,
                });
            }

            CoreLog.Info($"宏录制完成：{events.Count} 个事件，时长 {sw}ms" +
                         (fixedDelayMs > 0 ? $"，固定延迟 {fixedDelayMs}ms" : "") + "，" +
                         Loc.F("生成 {0} 步", macro.Steps.Count) +
                         /* 滤掉过探针就报出来：这条数字是"宏里不该有 F24"的现场证据，
                          * 下一次同类反馈可以直接从这里确认修复生效。 */
                         (SelfTestDroppedCount > 0 ? $"，滤掉 {SelfTestDroppedCount} 个自检探针" : "") +
                         /* ★ 1.9.19：跳过多少重复投喂也要报出来 —— 它是"每个键记两遍"修好之后的
                          * 正向证据（钩子 + Raw 兜底两路都在投，第二路全被跳过）。
                          * 这一格是 0 反而要怀疑：说明只剩一路在投，或者去重没走到。 */
                         (DedupSkippedCount > 0 ? $"，跳过 {DedupSkippedCount} 次重复投喂" : ""));
            return macro;
        }
    }

    /// <summary>取消录制（不生成宏）。</summary>
    public void Abort()
    {
        lock (_gate)
        {
            _recording = false;
            _clock.Stop();
            _events.Clear();
        }
    }
}
