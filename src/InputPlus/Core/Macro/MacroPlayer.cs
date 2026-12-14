using System.Globalization;
using InputPlus.Core.Input;
using InputPlus.Core.Localization;
using InputPlus.Core.Settings;
using InputPlus.Core.Text;
using InputPlus.Core.Windows;

namespace InputPlus.Core.Macro;

/// <summary>
/// 宏播放器。
///
/// 设计要点（参照键盘驱动的成熟方案）：
///   * **播放跑在专用后台线程**，绝不占用钩子回调 —— 钩子回调有 300ms 超时限制，
///     超时系统会静默移除钩子，整套功能就失效了；
///   * 支持固定延迟 / 随机延迟（每次播放在区间内取）；
///   * 文本输入逐字符发送（KEYEVENTF_UNICODE），不碰剪贴板、能过 IME；
///   * 按下过的键全部记录，**无论正常结束、被取消还是抛异常，都补齐抬起** ——
///     否则 Ctrl / Shift 会粘住不放，用户之后打字全是 Ctrl+字母；
///   * 播放中按 Esc 可取消（由引擎的键盘钩子转发 <see cref="Cancel"/>）。
/// </summary>
public sealed class MacroPlayer : IDisposable, IMacroPlayback
{
    private Thread? _thread;
    private volatile bool _cancelRequested;

    /// <summary>播放结束后的回调（在播放线程上触发；UI 用需自行切线程）。</summary>
    private Action? _callback;

    /// <summary>当前是否正在播放。</summary>
    public bool IsPlaying => _thread is { IsAlive: true };

    /// <summary>当前播放到第几步（0 起；-1 = 未播放）。供界面高亮。</summary>
    public int CurrentStep { get; private set; } = -1;

    /// <summary>请求取消当前播放。</summary>
    public void Cancel()
    {
        if (!IsPlaying) return;
        _cancelRequested = true;
        CoreLog.Info("宏播放已请求取消");
    }

    /// <summary>
    /// 一个宏单次播放最多执行多少步。
    ///
    /// 存在的唯一理由是"无限循环 + 极短循环体"：没有上限时，用户配错一个循环
    /// 就会把 UI 线程之外的一切拖死，而且表现为"程序卡住"，极难归因。
    /// 20 万步对正常宏远远够用（一次播放通常几十步）。
    /// </summary>
    public const int StepBudget = 200_000;

    /// <summary>最近一次播放失败的原因（null = 没有失败）。</summary>
    public string? LastError { get; private set; }

    /// <summary>
    /// 最近一次播放结束时的变量表。
    ///
    /// 只给自检用：变量在播放结束后没有别处能观察，
    /// 而"循环计数到底走到几"正是最容易写错的一环。
    /// </summary>
    internal MacroVars? LastVars { get; private set; }

    /// <summary>
    /// 播放中途失败（`waitFor` 超时且没有重试可兜）。
    ///
    /// 为什么要有这个事件：播放是异步的，`PlayMacro` 早就返回 true 了，
    /// 失败只能事后通知 —— 否则用户看到的是"按了一下，什么都没发生"。
    /// </summary>
    public event Action<string>? Failed;

    /// <summary>
    /// 动作执行器（由 AppHost 注入，转发给 <c>InvokeAction</c>）。
    ///
    /// 为什么用委托而不是直接引用动作目录：MacroPlayer 在 Core 层，
    /// 让它依赖 UI 层的 AppHost 会把整条链路绑死，自检也没法替换。
    /// </summary>
    public Func<string, string, bool>? ActionInvoker { get; set; }

    /// <summary>动作 id → 可读名称（失败提示用）。没注入就退回显示 id。</summary>
    public Func<string, string>? ActionTitle { get; set; }

    /// <summary>
    /// 这个键的「双击动作」id（由 AppHost 注入，转发给引擎的只读访问器）；null = 该键没配双击。
    ///
    /// ★ 1.9.20：为什么播放器要认识双击 —— 注入的键**永远进不了**引擎的双击判定：
    ///   · <c>HotkeyEngine.OnKeyEvent</c> 对 <c>injectLevel &gt;= 0</c> 的事件直接放行、不判定；
    ///   · 钩子被系统停止投递时，注入键改走 Raw 兜底，那条路又把非物理键硬编码成
    ///     <c>injectLevel: 0</c> 再喂一遍，同样过不了闸门。
    /// 于是"宏里录了双击 Caps、回放唤不出 Qbar"是**必然**的，不是配置问题。
    ///
    /// 正确的语义是"录的是手势，回放就执行那个手势对应的动作"：
    /// 播放器自己识别双击，再执行该键配的动作（见 <see cref="TryReplayDoubleTap"/>）。
    /// </summary>
    public Func<int, string?>? DoubleTapActionOf { get; set; }

    /// <summary>
    /// 自检用：可脚本化的毫秒时钟（生产 = <see cref="Environment.TickCount64"/>）。
    ///
    /// 双击判定是"两击的间隔"，没有可替换的时钟就只能靠在测试里真等 ——
    /// 那种断言既慢又会因为机器卡一下就飘（见 <c>TestMacroReplayDoubleTap</c>）。
    /// </summary>
    internal Func<long> ClockMs { get; set; } = () => Environment.TickCount64;

    /// <summary>
    /// 播放时的固定延迟（毫秒，0 = 用每一步录下来的 <c>DelayMs</c>）。
    ///
    /// 录制时勾选固定延迟会把间隔直接写进步骤，但用户经常是**录完之后**
    /// 才在宏页面勾上“固定延迟”，这时旧步骤里仍是录制时的真实间隔。
    /// 播放阶段再读一次设置，才能让这个开关对已有宏也生效。
    /// </summary>
    public Func<int>? FixedDelayProvider { get; set; }

    /// <summary>自检用：替换条件求值，避免依赖真实的前台窗口/剪贴板。</summary>
    internal static Func<Core.Settings.MacroStep, MacroContext, bool>? ConditionForTest { get; set; }

    /// <summary>
    /// 自检用：替换取值步骤（Kind = <c>capture</c>）的"取值"动作；null = 用真实实现。
    ///
    /// 为什么抽成委托：取值来源里有剪贴板、选区、剪贴板历史 ——
    /// 真读就要真复制、真等 Ctrl+C（<c>SelectionWatcher</c> 有 180ms + 1s 的等待窗口），
    /// 那种断言既慢又会因为机器上别人动了剪贴板而飘。脚本化一个返回值，
    /// 就能把"取值 → 写变量 → 后续条件判断"整条链路测干净。
    /// </summary>
    internal Func<Core.Settings.MacroStep, string?>? CaptureProvider { get; set; }

    /// <summary>
    /// 剪贴板历史（第 N 条取值，见 <c>capture</c> 的 <c>history</c> 来源）。
    ///
    /// 历史存在 <c>Actions.ClipboardService</c>（Core）里，但播放器拿不到它 ——
    /// 由宿主接线；没接线时 history 一律取到空串（不是失败：
    /// "历史还没攒到东西"与"用户关了历史"对宏都是同一个结果）。
    /// </summary>
    public Func<IReadOnlyList<string>>? ClipboardHistorySource { get; set; }

    /// <summary>
    /// 选区监听器（取值步骤的 <c>selection</c> 来源用它读"最近一次 Ctrl+C"）。
    ///
    /// 由宿主接线（它有且只有一个 <c>SelectionWatcher</c>；播放器自己 new 一个
    /// 既收不到键、也不该多装一份状态）。没接线时退回主动取词，行为仍可用。
    /// </summary>
    public SelectionWatcher? SelectionWatcher { get; set; }



    /// <summary>
    /// 播放一个宏（兼容旧调用：忽略结果）。
    /// 需要知道"有没有播起来"时用 <see cref="TryPlay"/>。
    /// </summary>
    public void Play(Core.Settings.Macro macro, int? repeatOverride = null,
        Action? onCompleted = null)
        => TryPlay(macro, repeatOverride, onCompleted);

    /// <summary>
    /// 播放一个宏。返回 false 表示没播（空宏 / 已在播放 / 流程控制配对错误）。
    /// </summary>
    /// <param name="macro">要播放的宏。</param>
    /// <param name="repeatOverride">覆盖宏自身的重复次数（null = 用宏设置）。</param>
    /// <param name="onCompleted">播放结束（正常 / 取消 / 异常皆算）后的回调。</param>
    public bool TryPlay(Core.Settings.Macro macro, int? repeatOverride = null,
        Action? onCompleted = null)
    {
        LastError = null;

        if (macro == null || macro.Steps.Count == 0)
        {
            LastError = Loc.T("工作流里还没有步骤");
            return false;
        }
        if (IsPlaying)
        {
            CoreLog.Info("宏播放请求被忽略：已有宏在播放");
            LastError = Loc.T("已有工作流在播放");
            return false;
        }

        // 复制一份，避免播放时用户在界面上改步骤导致索引错乱
        var snapshot = macro.Clone();

        /* 子宏在**这一拍**就展开成平铺步骤（见 MacroCalls 的说明）：
         * 执行仍是单线程顺序，配对表在展开之后重算 —— 子宏里带 if/loop 也能正确配对。
         * 展开失败（不存在 / 循环引用 / 太深）就直接不播：播到一半才发现，
         * 用户看到的是"做了一半的工作流"，比不播更难收拾。 */
        if (MacroCalls.HasCall(snapshot.Steps))
        {
            if (!MacroCalls.TryExpand(Core.Settings.Macro.Catalog?.Invoke(), snapshot,
                    out var expanded, out string? expandError))
            {
                LastError = expandError ?? Loc.T("工作流里的子工作流调用无法展开");
                CoreLog.Error($"宏「{snapshot.Name}」无法播放：{LastError}");
                return false;
            }
            snapshot.Steps = expanded;
        }

        var flow = MacroFlow.Compile(snapshot.Steps);

        /* 配对错误就**不播**：半播出去的按键（已经按下 Ctrl 但没抬起）比不播更糟。
         * 把原因留在 LastError 上，由调用方决定怎么提示。 */
        if (!flow.Ok)
        {
            LastError = flow.Error ?? Loc.T("工作流的流程控制配对有误");
            CoreLog.Error($"宏「{snapshot.Name}」无法播放：{LastError}");
            return false;
        }

        int repeat = repeatOverride ?? (snapshot.Repeat <= 0 ? int.MaxValue : snapshot.Repeat);

        _cancelRequested = false;
        _callback = onCompleted;
        CurrentStep = -1;
        InputSender.ResetInjectError();

        _thread = new Thread(() =>
        {
            /* held 必须在 try **之外**声明：
             * 早先放在 try 里，播放中途抛异常时 catch 直接跳过收尾，
             * 已按下未抬起的修饰键就永远粘住了。 */
            var held = new HashSet<int>();
            bool abort = false;
            string? failReason = null;
            var retries = new Dictionary<int, int>();   // retry 下标 → 已尝试次数

            /* ---- ★ 1.9.20：双击手势的记账（**这一场播放**的局部状态）----
             *
             * 两个字典都建在 try 之外的播放线程里，等价于"每场播放开始时清空"：
             * 上一场留下的"第一击"如果跨场配对，用户连按两下播放热键、
             * 恰好播的是同一个宏，就会被当成宏内部的双击（多执行一次动作）。
             *
             *   · downAtMs     —— 本场每个键的按下时刻，keyUp 时算按住时长用；
             *   · tapTrackers  —— 每个键一个双击判定器（上一击的时刻）。
             *
             * 两个字典每**轮**还会 `Clear()` 一次（见下面轮循环开头）：
             * 只按场清的话，Repeat&gt;1 的宏"末尾一刀、开篇一刀"会被跨轮配成双击。
             */
            var downAtMs = new Dictionary<int, long>();
            var tapTrackers = new Dictionary<int, DoubleTapTracker>();

            /* 变量表在**整次播放**里共享，但每轮（Repeat 的第 N 遍）开头清空：
             * 上一遍循环计数留在里面，下一遍第一轮就会看到 10 而不是 1。 */
            var vars = new MacroVars();

            try
            {
                for (int round = 0; round < repeat; round++)
                {
                    CurrentStep = -1;
                    vars.Clear();

                    /* ★ 双击记账按**轮**清空（2026-12-15 补）。
                     *
                     * 一开始只按"场"清：宏里"末尾一下 Caps、开头一下 Caps"、
                     * 轮间隔又很短（120ms 的空循环）时，第 2 轮第一击会和上一轮
                     * 最后一击配对 → 平白多开一次面板。用户的意思是"宏里写了几次
                     * 两连击就执行几次"，跨轮配对不在其中。
                     *
                     * 清在这里而不是每轮重建字典：Clear 不分配，而且循环里多一层
                     * 分配在长宏 / 大 Repeat 下没意义。 */
                    downAtMs.Clear();
                    tapTrackers.Clear();

                    /* 程序计数器：没有流程控制标记的宏，走的还是"逐条往下"的老路径，
                     * 只是把 foreach 换成了 pc 自增 —— 行为完全一致。
                     * 有标记时靠 flow 的配对表跳转。 */
                    var loops = new Dictionary<int, int>();     // loop 下标 → 已执行轮数
                    int pc = 0;
                    int budget = StepBudget;

                    while (pc < snapshot.Steps.Count)
                    {
                        if (_cancelRequested) break;

                        if (--budget <= 0)
                        {
                            CoreLog.Warn($"宏「{snapshot.Name}」执行步数超过上限（{StepBudget}），已中止");
                            break;
                        }

                        CurrentStep = pc;
                        var step = snapshot.Steps[pc];

                        switch (step.Kind)
                        {
                            case "keyDown":
                            {
                                int vk = KeyName.VkOf(step.Key) ?? 0;
                                if (vk != 0)
                                {
                                    /* UIPI 下 SendInput 有时返回成功但按键被丢掉，
                                     * 先探一下前台是不是更高完整性，避免"宏像播了却没效果"。 */
                                    if (InputSender.IsForegroundHigherIntegrity())
                                    {
                                        abort = true;
                                        failReason = UipiMessage;
                                        break;
                                    }
                                    InputSender.KeyDown(vk);
                                    if (InputSender.LastInjectError == 5)
                                    {
                                        abort = true;
                                        failReason = UipiMessage;
                                        break;
                                    }
                                    held.Add(vk);

                                    /* 记下这一击的起点：抬起时用它算"按住多久"，
                                     * 超过 MaxTapHoldMs 的长按不算一次可计数的短按。 */
                                    downAtMs[vk] = ClockMs();
                                }
                                break;
                            }
                            case "keyUp":
                            {
                                int vk = KeyName.VkOf(step.Key) ?? 0;
                                if (vk != 0)
                                {
                                    InputSender.KeyUp(vk);
                                    if (InputSender.LastInjectError == 5)
                                    {
                                        abort = true;
                                        failReason = UipiMessage;
                                        break;
                                    }
                                    held.Remove(vk);

                                    /* 抬起的这一刻是"一次短按"的终点 —— 双击判定放在这里，
                                     * 因为只有到抬起才知道它到底是短按还是长按。 */
                                    TryReplayDoubleTap(vk, downAtMs, tapTrackers);
                                }
                                break;
                            }

                            case "text":
                                // 文本里可以写 `{i}`：循环计数、setVar 写入的值都在这里展开
                                if (InputSender.IsForegroundHigherIntegrity())
                                {
                                    abort = true;
                                    failReason = UipiMessage;
                                    break;
                                }
                                SendText(vars.Expand(step.Text));
                                break;

                            /* 写一个变量。值本身也展开，所以 `setVar n = {i}` 这类
                             * "把当前轮次存起来"的写法能直接用。 */
                            case "setVar":
                                if (!vars.TrySet(step.VarName, vars.Expand(step.VarValue)))
                                    CoreLog.Warn($"宏里的变量名无效，已跳过：{step.VarName}");
                                break;

                            /* 把环境里的一个值取进变量。
                             *
                             * 这是"宏 → 工作流"的分界线：后面的 if 有东西可判、call 有东西可传，
                             * 全靠这一步先把剪贴板 / 选区 / 前台窗口这些外部状态搬进变量表。
                             *
                             * 失败要**停下来**（不像 setVar 那样静默跳过）：变量名写错或来源不认识时，
                             * 后面所有 `{名字}` 都会原样打出去，用户只看到一串花括号，
                             * 完全不知道是第几步坏了 —— 而这恰恰是配置错误里最常见的一种。 */
                            case "capture":
                            {
                                if (!TryCapture(step, vars, out string? why))
                                {
                                    abort = true;
                                    failReason = why;
                                    break;
                                }
                                break;
                            }

                            case "delay":
                                Wait(PlaybackDelay(step.DelayMs));
                                break;

                            case "delayRandom":
                            {
                                int lo = Math.Min(step.MinMs, step.MaxMs);
                                int hi = Math.Max(step.MinMs, step.MaxMs);
                                Wait(Random.Shared.Next(lo, hi + 1));
                                break;
                            }

                            /* ---- 流程控制 ----
                             * 每次求值都重新读一次外部状态（前台窗口/剪贴板），
                             * 而不是整段宏共用一份快照：循环里等待窗口变化是正当用法。 */
                            case "if":
                            {
                                bool hit = EvaluateCondition(step, vars);
                                if (!hit)
                                {
                                    pc = flow.SkipTo(pc);
                                    continue;
                                }
                                break;
                            }

                            case "else":
                                // 走到这里说明 then 分支正常走完了 → 跳过 else 分支
                                pc = flow.AfterElse(pc);
                                continue;

                            case "endIf":
                                break;

                            /* 等待条件成立：轮询到成立或超时。
                             * 超时是宏里**唯一会失败**的一步 —— 重试块只兜它。 */
                            case "waitFor":
                            {
                                if (!WaitForCondition(step, vars))
                                {
                                    if (_cancelRequested) { abort = true; break; }

                                    int target = ResolveRetry(flow, snapshot.Steps, retries, pc);
                                    if (target < 0)
                                    {
                                        abort = true;
                                        failReason = Loc.F("「{0}」等待超时（{1} ms）",
                                            MacroCondition.Describe(step.Cond, step.CondValue, step.Not),
                                            step.TimeoutMs);
                                        break;
                                    }

                                    pc = target;
                                    continue;
                                }
                                break;
                            }

                            /* 执行一个内置动作：把 124 个动作变成宏里的一步。
                             * 动作返回 false 也算失败，同样交给重试块 ——
                             * 否则"打开窗口没成功"这类情况在宏里就被静默吞掉了。 */
                            case "action":
                            {
                                if (!RunActionStep(step, vars))
                                {
                                    if (_cancelRequested) { abort = true; break; }

                                    int target = ResolveRetry(flow, snapshot.Steps, retries, pc);
                                    if (target < 0)
                                    {
                                        abort = true;
                                        string name = ActionTitle?.Invoke(step.ActionId) ?? step.ActionId;
                                        failReason = Loc.F("动作「{0}」没有完成", name);
                                        break;
                                    }

                                    pc = target;
                                    continue;
                                }
                                break;
                            }

                            /* ---- 鼠标位置（记录下来的点）----
                             *
                             * 目标点是"记录那一刻的屏幕坐标"，播放时先搬到现在的桌面上
                             * （见 MacroPoint.Replay），所以换了分辨率、插拔了副屏也不会点偏。
                             *
                             * 落点失败要**算失败**并交给重试块：注入被 UIPI 拦住、
                             * 桌面几何取不到、禁用了鼠标输入，这些都是"这一步没做到"，
                             * 静默跳过会让后面的步骤点在一堆错误的位置上。
                             * 用户能做的处置正是给这一步套一个重试块。 */
                            case "pointClick":
                            case "pointMove":
                            {
                                if (!RunPointStep(step, out string? why))
                                {
                                    if (_cancelRequested) { abort = true; break; }

                                    int target = ResolveRetry(flow, snapshot.Steps, retries, pc);
                                    if (target < 0)
                                    {
                                        abort = true;
                                        failReason = why;
                                        break;
                                    }

                                    pc = target;
                                    continue;
                                }
                                break;
                            }

                            case "retry":
                                retries[pc] = 1;      // 第 1 次尝试
                                break;
                            case "endRetry":
                            {
                                // 正常走完：清掉计数，免得下次进这个块还带着旧账
                                int r = flow.RetryOf(pc);
                                if (r >= 0) retries.Remove(r);
                                break;
                            }

                            case "loop":
                                loops[pc] = 1;
                                PublishLoopIndex(vars, snapshot.Steps[pc], 1);
                                break;

                            case "endLoop":
                            {
                                int loopAt = flow.LoopOf(pc);
                                if (loopAt >= 0)
                                {
                                    int total = snapshot.Steps[loopAt].Count;
                                    loops.TryGetValue(loopAt, out int done);

                                    if (flow.ShouldRepeat(loopAt, done, total))
                                    {
                                        loops[loopAt] = done + 1;
                                        // 循环计数变量要跟着走，否则循环体里读到的永远是 1
                                        PublishLoopIndex(vars, snapshot.Steps[loopAt], done + 1);
                                        pc = loopAt + 1;
                                        continue;
                                    }
                                    loops.Remove(loopAt);
                                }
                                break;
                            }
                        }

                        if (abort) break;

                        pc++;
                    }

                    if (_cancelRequested || abort) break;

                    // 循环之间留一点间隔，避免"无限循环"把 CPU 吃满
                    if (round + 1 < repeat) Wait(120);
                }
            }
            catch (Exception ex)
            {
                CoreLog.Warn("宏播放出错：" + ex.Message);
            }
            finally
            {
                // 收尾必须在 finally：正常 / 取消 / 异常三条路都要补齐抬起
                foreach (var vk in held)
                {
                    try { InputSender.KeyUp(vk); } catch { }   /* 预期内：探测/重试型，失败即视为无结果 */
                }
                held.Clear();

                CurrentStep = -1;
                LastVars = vars;

                if (abort && failReason != null)
                {
                    LastError = failReason;
                    CoreLog.Warn($"宏「{snapshot.Name}」中止：{failReason}");
                    try { Failed?.Invoke(failReason); }
                    catch (Exception ex) { CoreLog.Swallow(ex, "宏失败通知"); }
                }

                try { _callback?.Invoke(); }
                catch (Exception ex) { CoreLog.Swallow(ex, "宏播放结束回调"); }
            }
        })
        {
            IsBackground = true,
            Name = "macro-player",
        };
        _thread.SetApartmentState(ApartmentState.STA);
        _thread.Start();
        return true;
    }

    /// <summary>
    /// 执行宏里的一个动作步骤。返回 false = 没完成（会被重试块接手）。
    ///
    /// 三种"不算失败"的情况要区分清楚，否则宏会因为无关原因中止：
    ///   · 没注入执行器（自检、或命令面板等不该跑动作的场合）→ 记日志跳过；
    ///   · 动作 id 为空（用户刚插入还没选）→ 记日志跳过；
    ///   · 动作抛异常 → **算失败**（这是真的执行出错，和返回 false 同类）。
    /// </summary>
    /// <summary>
    /// SendInput 被 UIPI 拒绝时的提示。前台窗口以管理员运行时，普通权限的
    /// 本程序发不过去；这不是宏内容的问题，必须让用户知道该提权。
    /// </summary>
    private static string UipiMessage => Loc.T(
        "目标窗口以管理员身份运行，按键被系统拦截。请右键以管理员身份运行 InputPlus，或在设置里开启“以管理员身份运行”。");

    private bool RunActionStep(Core.Settings.MacroStep step, MacroVars vars)
    {
        var invoke = ActionInvoker;

        if (invoke == null || string.IsNullOrWhiteSpace(step.ActionId))
        {
            CoreLog.Warn("宏里的动作步骤被跳过：没有执行器或动作 id 为空");
            return true;
        }

        try
        {
            /* 参数也展开：`https://example.com/p/{i}` 这种"循环里逐个打开"
             * 是变量的主要用途之一，不展开等于参数里写了占位符也没用。 */
            return invoke(step.ActionId, vars.Expand(step.ActionArg ?? ""));
        }
        catch (Exception ex)
        {
            CoreLog.Warn($"宏执行动作 {step.ActionId} 出错：{ex.Message}");
            return false;
        }
    }

    // ---------------- 鼠标位置步骤（pointClick / pointMove） ----------------

    /// <summary>
    /// 执行一步"回到记下来的那个位置"。
    ///
    /// 成功返回 true；失败时 <paramref name="why"/> 是给用户看的原因。
    /// 三个会失败的点都在这里收口：UIPI 拦注入、桌面几何取不到、注入条数没落地。
    ///
    /// 双击不是新键，就是同一个左键点两下（系统靠时间间隔认双击）：
    /// 两次之间留 <see cref="MacroPoint.DoubleGapMs"/>，短于系统的双击间隔，
    /// 也短到不会被当成"两次独立操作"。
    /// </summary>
    private bool RunPointStep(Core.Settings.MacroStep step, out string? why)
    {
        why = null;

        /* 目标点按"记录时的桌面 → 现在的桌面"搬一次。几何没变时是原样返回，
         * 不引入任何浮点误差（见 MacroPoint.Remap）。 */
        var now = MacroPoint.Current();
        var (x, y) = MacroPoint.Resolve(step, now);

        if (x != step.X || y != step.Y)
        {
            /* 搬过了就记一笔：用户换过分辨率之后如果发现"点偏了"，
             * 这条日志能立刻分清是"我们搬错了"还是"窗口本来就不在那儿"。 */
            CoreLog.Info($"[宏] 落点按桌面变化换算：({step.X}, {step.Y}) → ({x}, {y})");
        }

        if (step.Kind == MacroPoint.KindMove)
        {
            if (!InputSender.MoveToScreen(x, y))
            {
                why = Loc.F("没法把光标移到 ({0}, {1})：系统没有报告桌面尺寸", x, y);
                return false;
            }
            return true;
        }

        /* 点击要打给目标窗口，它可能以管理员身份运行 —— 那 SendInput 会被 UIPI 拒。
         * 与按键步骤用同一个判定和同一句提示，用户不需要学两套说法。 */
        if (InputSender.IsForegroundHigherIntegrity())
        {
            why = UipiMessage;
            return false;
        }

        bool ok;
        if (step.PointAction == MacroPoint.ActionDouble)
        {
            ok = InputSender.ClickAtScreen(x, y, 0x01, MacroPoint.ClickHoldMs);
            if (ok)
            {
                Wait(MacroPoint.DoubleGapMs);
                ok = InputSender.ClickAtScreen(x, y, 0x01, MacroPoint.ClickHoldMs);
            }
        }
        else
        {
            ok = InputSender.ClickAtScreen(x, y, MacroPoint.MouseVkOf(step.PointAction),
                MacroPoint.ClickHoldMs);
        }

        if (!ok)
        {
            why = InputSender.LastInjectError == 5
                ? UipiMessage
                : Loc.F("在 ({0}, {1}) 上的点击没有落到系统里", x, y);
            return false;
        }
        return true;
    }

    // ---------------- 取值步骤（capture） ----------------

    /// <summary>
    /// 取值来源 id（与 <c>MacroStep.Source</c> 一一对应；界面下拉也读这一份，
    /// 免得"能存进 JSON"和"播放器认识"两份清单各自漂）。
    /// </summary>
    public static readonly string[] CaptureSources =
    {
        "clipboard", "selection", "history",
        "windowTitle", "process", "path",
        "date", "time", "now",
    };

    /// <summary>
    /// 执行一个取值步骤：按 <c>Source</c> 取值 → 写进 <c>VarName</c>。
    ///
    /// 返回 false 表示**宏配错了**（变量名非法 / 来源不认识），<paramref name="why"/>
    /// 是给用户看的原因；读不到内容（剪贴板空、没有选区、路径识别不出）**不算失败**，
    /// 写空串继续 —— "用户这会儿没选中东西"是常见情况，靠后面的 if 判空处理。
    /// </summary>
    private bool TryCapture(Core.Settings.MacroStep step, MacroVars vars, out string? why)
    {
        why = null;

        if (!MacroVars.IsValidName(step.VarName))
        {
            why = Loc.F("「取值」步骤的变量名「{0}」不能用（不能为空、不能含空格或花括号）",
                step.VarName ?? "");
            return false;
        }

        string source = (step.Source ?? "").Trim();
        if (source.Length == 0)
        {
            why = Loc.T("「取值」步骤还没选来源");
            return false;
        }
        if (!IsCaptureSource(source))
        {
            why = Loc.F("「取值」步骤的来源「{0}」不认识", source);
            return false;
        }

        string? raw;
        try
        {
            var provider = CaptureProvider;
            raw = provider != null ? provider(step) : CaptureReal(step, source.ToLowerInvariant());
        }
        catch (Exception ex)
        {
            /* 环境问题（剪贴板被别的程序锁住、目标进程刚好退出）：
             * 记一条日志、按空串继续。播放线程上抛出去会让整条宏中止，
             * 而用户真正想做的是"取不到就跳过"。 */
            CoreLog.Warn($"[宏] 取值步骤读取「{source}」失败：{ex.Message}");
            raw = "";
        }

        string value = raw ?? "";

        /* 截断要自己来（而不是交给 MacroVars.TrySet 静默截）：
         * 抄进来的是整篇文档时，用户看到的只是"变量内容不对"，
         * 日志里留下一句才解释得清。 */
        if (value.Length > MacroVars.MaxValueLength)
        {
            CoreLog.Warn($"[宏] 取值「{source}」的内容超过 {MacroVars.MaxValueLength} 字，已截断");
            value = value[..MacroVars.MaxValueLength];
        }

        if (!vars.TrySet(step.VarName, value))
        {
            why = Loc.F("「取值」步骤的变量名「{0}」不能用", step.VarName ?? "");
            return false;
        }
        return true;
    }

    private static bool IsCaptureSource(string source)
    {
        foreach (string id in CaptureSources)
        {
            if (string.Equals(id, source, StringComparison.OrdinalIgnoreCase)) return true;
        }
        return false;
    }

    /// <summary>真实取值。<paramref name="source"/> 已规范成小写。</summary>
    private string CaptureReal(Core.Settings.MacroStep step, string source)
    {
        switch (source)
        {
            case "clipboard":
                return ReadClipboardText();

            case "selection":
                return ReadSelection();

            case "history":
            {
                /* 第 1 条 = 最近一条。越界给空串而不是报错：
                 * 用户写"取第 3 条"时历史里可能只有 2 条，这属于正常时序，不是配置错。 */
                var history = ClipboardHistorySource;
                if (history == null) return "";

                var list = history();
                int n = step.Count;
                if (list == null || n < 1 || n > list.Count) return "";
                return list[n - 1] ?? "";
            }

            case "windowtitle":
                return ForegroundWatcher.TitleOf(ForegroundWatcher.ForegroundWindow());

            case "process":
                return ForegroundWatcher.ProcessNameOf(ForegroundWatcher.ForegroundWindow());

            case "path":
                return ForegroundPath();

            /* 时间三类分开写而不是一个 "datetime" 加格式串：
             * 格式串要进 JSON 就得多一个字段，而用户要的永远只是这三种之一。 */
            case "date":
                return DateTime.Now.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
            case "time":
                return DateTime.Now.ToString("HH:mm:ss", CultureInfo.InvariantCulture);
            case "now":
                return DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture);

            default:
                return "";
        }
    }

    /// <summary>
    /// 读剪贴板文本。
    ///
    /// 必须是 STA：WPF 的 <c>Clipboard</c> 是 OLE 组件，MTA 线程上直接抛。
    /// 播放线程本来就是 STA（见 <see cref="TryPlay"/>），这里再判一次是防以后有人换线程。
    /// </summary>
    private static string ReadClipboardText()
    {
        try
        {
            if (Thread.CurrentThread.GetApartmentState() != ApartmentState.STA) return "";
            return ClipboardAccess.ContainsText() ? ClipboardAccess.GetText() ?? "" : "";
        }
        catch (Exception ex)
        {
            CoreLog.Warn("[宏] 读取剪贴板失败：" + ex.Message);
            return "";
        }
    }

    /// <summary>
    /// 最近一次 Ctrl+C 捕获的选区；没有就主动问一次前台窗口。
    ///
    /// 先查"用户真的复制过"的那份：<see cref="SelectionProxy.TryGetSelectedText"/>
    /// 在 Chromium 系里可能花几百毫秒还拿不到（见 SelectionWatcher 顶部的实测结论）。
    /// 两份都空 → 空串，**不是失败**。
    /// </summary>
    private string ReadSelection()
    {
        try
        {
            string? recent = SelectionWatcher?.LastSelectionWithin(TimeSpan.FromMinutes(5));
            if (!string.IsNullOrWhiteSpace(recent)) return recent;
        }
        catch (Exception ex)
        {
            CoreLog.Swallow(ex, "宏读取最近选区");
        }

        try { return SelectionProxy.TryGetSelectedText() ?? ""; }
        catch (Exception ex)
        {
            CoreLog.Swallow(ex, "宏主动取词");
            return "";
        }
    }

    /// <summary>
    /// 前台程序当前打开的文件路径。
    ///
    /// 先吃缓存（800ms 内有效），没有再**限时**扫一次：完整的识别要遍历对方句柄表，
    /// 浏览器那种几千个句柄的进程能扫满 800ms —— 播放线程上不能这么等。
    /// </summary>
    private static string ForegroundPath()
    {
        try
        {
            var cached = ForegroundFiles.Cached;
            if (cached != null) return cached.Path ?? "";

            IntPtr hwnd = ForegroundWatcher.ForegroundWindow();
            if (hwnd == IntPtr.Zero) return "";

            var result = ForegroundFileProbe.Scan(hwnd, budgetMs: 250);
            return result.File?.Path ?? "";
        }
        catch (Exception ex)
        {
            CoreLog.Swallow(ex, "宏读取前台文件路径");
            return "";
        }
    }

    /// <summary>
    /// 回放时识别「双击触发键」：这一击（down→up）与上一击构成双击 → **直接执行**
    /// 该键配置的双击动作，不再指望注入的键能触发引擎的热键判定。
    ///
    /// 为什么不靠注入键自己触发（★ 1.9.20 的现场就卡在这里）：
    /// <c>HotkeyEngine.OnKeyEvent</c> 对注入事件一律只放行、不判定；钩子停摆时
    /// Raw 兜底还会把注入键硬编码成 <c>injectLevel: 0</c>，就更不可能进了。
    ///
    /// 三条判据，缺一不可：
    ///   ① 该键**配了**双击动作 —— 否则任何键连按两下都能触发，等于乱放炮；
    ///   ② 这一击是**短按**（按住 ≤ <see cref="MacroGestureReplay.MaxTapHoldMs"/>）——
    ///      长按是另一套语义，不能当成"双击的第二击"；
    ///   ③ 两次击的间隔 ≤ <see cref="MacroGestureReplay.DoubleTapWindowMs"/>。
    ///
    /// 判据③由 <see cref="DoubleTapTracker"/> 负责：它把"第一次"留在账上，
    /// 第二击配对成功即消费掉（三击不会算两次）。
    ///
    /// 长按**不需要**额外清账：一次长按本身就要花掉 &gt; MaxTapHoldMs 的时间，
    /// 而窗口与上限同为 420ms，等它结束时账上那一击必然已经过期。
    /// </summary>
    private void TryReplayDoubleTap(int vk, Dictionary<int, long> downAtMs,
                                    Dictionary<int, DoubleTapTracker> tapTrackers)
    {
        var actionOf = DoubleTapActionOf;
        if (actionOf == null) return;               // 没接线（自检 / 不该跑动作的场合）

        string? action;
        try { action = actionOf(vk); }
        catch (Exception ex) { CoreLog.Swallow(ex, "查询双击动作"); return; }
        if (string.IsNullOrWhiteSpace(action)) return;

        /* 按下时刻没记到（宏以 keyUp 开头，或那一下 keyDown 被 UIPI 挡掉了）：
         * 不知道按了多久，就不该猜它是不是短按。 */
        if (!downAtMs.TryGetValue(vk, out long downAt)) return;

        long now = ClockMs();
        if (now - downAt > MacroGestureReplay.MaxTapHoldMs) return;   // 长按：不计入短按

        /* ⚠ 结构体必须"取 → 调 → 存回"：字典索引器返回的是副本，
         * 直接 `tapTrackers[vk].OnTap(..)` 改的是副本，账本永远停在初态。 */
        tapTrackers.TryGetValue(vk, out var tracker);
        bool second = tracker.OnTap(now);
        tapTrackers[vk] = tracker;

        if (!second) return;

        var invoke = ActionInvoker;
        string name = KeyName.NameOrGenerated(vk);

        if (invoke == null)
        {
            CoreLog.Warn($"[宏] 回放识别到双击触发键 {name}，但没有动作执行器，已跳过动作 {action}");
            return;
        }

        CoreLog.Info($"[宏] 回放识别到双击触发键 {name}：直接执行动作 {action}"
                     + "（不依赖注入键能否触发热键）");

        /* 这里**绝不**再补发按键：这两击已经由上面的 keyDown / keyUp 原样注入了，
         * 双击只是"顺带执行一个动作"。再注一遍等于把用户录的宏改了内容。
         *
         * 线程：动作在本播放线程上执行，与宏里「执行动作」步骤（RunActionStep）同一条路
         * 同一个入口（AppHost.InvokeAction），动作自己负责要不要切界面线程 ——
         * 换一条线程反而会让"同一个动作两种时序"，那才是新的坑。 */
        try
        {
            if (!invoke(action, ""))
                CoreLog.Warn($"[宏] 双击动作 {action} 没有完成（原因见动作日志）");
        }
        catch (Exception ex)
        {
            CoreLog.Warn($"宏执行双击动作 {action} 出错：{ex.Message}");
        }
    }

    /// <summary>
    /// 把"当前是第几轮"写进循环计数变量。
    /// 循环步骤没填变量名时用默认名 <c>i</c>，让 `{i}` 开箱可用。
    /// </summary>
    private static void PublishLoopIndex(MacroVars vars, Core.Settings.MacroStep loop, int round)
    {
        string name = string.IsNullOrWhiteSpace(loop.VarName)
            ? MacroVars.DefaultLoopVar
            : loop.VarName;

        vars.Set(name, round.ToString(System.Globalization.CultureInfo.InvariantCulture));
    }

    /// <summary>条件求值。自检可替换（<see cref="ConditionForTest"/>），生产走真实状态。</summary>
    private static bool EvaluateCondition(Core.Settings.MacroStep step, MacroVars vars)
    {
        var ctx = MacroContext.Capture();
        var hook = ConditionForTest;
        return hook != null ? hook(step, ctx) : MacroCondition.Evaluate(step, ctx, vars);
    }

    /// <summary>
    /// 轮询等待条件成立。返回 false = 超时或被取消。
    ///
    /// 间隔固定 100ms：比这更密没有意义（前台切换本身就有延迟），
    /// 比这更疏会让"等窗口出现"平均慢半拍才能继续。
    /// </summary>
    private bool WaitForCondition(Core.Settings.MacroStep step, MacroVars vars)
    {
        int timeout = Math.Clamp(step.TimeoutMs, 0, 600_000);
        var clock = System.Diagnostics.Stopwatch.StartNew();

        while (true)
        {
            if (_cancelRequested) return false;

            // 先判一次再判超时：timeout = 0 时也允许"此刻已经成立"直接通过
            if (EvaluateCondition(step, vars)) return true;

            if (clock.ElapsedMilliseconds >= timeout) return false;

            Wait(100);
        }
    }

    /// <summary>
    /// 某一步失败时，找该由哪个重试块接手。返回重跑起点（块内第一条），-1 = 没人兜。
    ///
    /// 内层用尽后交给外层：这样"内层重试 3 次、外层再整体重试 2 次"能表达出来。
    /// 重入外层时必须**清掉内层的计数**，否则内层一进块就是"已用尽"状态。
    /// </summary>
    private static int ResolveRetry(MacroFlow flow, IReadOnlyList<Core.Settings.MacroStep> steps,
        Dictionary<int, int> used, int atIndex)
    {
        int r = flow.RetryOf(atIndex);
        while (r >= 0)
        {
            int total = steps[r].Count <= 0 ? 1 : steps[r].Count;
            used.TryGetValue(r, out int tried);

            if (tried < total)
            {
                used[r] = tried + 1;

                foreach (int inner in used.Keys.Where(k => k > r).ToList())
                    used.Remove(inner);

                CoreLog.Info($"宏重试：第 {r + 1} 步的重试块第 {tried} 次失败，开始第 {tried + 1} 次尝试");
                return r + 1;
            }

            r = flow.ParentRetry(r);
        }
        return -1;
    }

    /// <summary>
    /// 这一步实际等多久：固定延迟开启时覆盖步骤里录下的值。
    /// 夹在 20~5000ms，和录制页面的输入范围保持一致。
    /// </summary>
    private int PlaybackDelay(int recorded)
    {
        int fixedMs = 0;
        try { fixedMs = FixedDelayProvider?.Invoke() ?? 0; }
        catch { /* 读设置失败就退回录制的间隔 */ }
        return fixedMs > 0 ? Math.Clamp(fixedMs, 20, 5000) : recorded;
    }

    /// <summary>等待一段时间，期间可被取消。</summary>
    private void Wait(int ms)
    {
        if (ms <= 0) return;
        int slept = 0;
        const int slice = 20;
        while (slept < ms && !_cancelRequested)
        {
            int step = Math.Min(slice, ms - slept);
            Thread.Sleep(step);
            slept += step;
        }
    }

    /// <summary>
    /// 逐字符发送文本。
    ///
    /// 为什么不走剪贴板粘贴：
    ///   1. 会覆盖用户剪贴板内容；
    ///   2. 很多程序（尤其游戏 / 远程桌面 / 只响应 WM_CHAR 的自研控件）不认粘贴；
    ///   3. 逐字符才能过 IME，中文也能正常输入。
    /// </summary>
    private static void SendText(string text)
    {
        if (string.IsNullOrEmpty(text)) return;
        InputSender.Text(text);
    }

    public void Dispose()
    {
        _cancelRequested = true;
    }
}
