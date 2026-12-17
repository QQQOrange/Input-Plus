using InputPlus.Core.Macro;
using InputPlus.Core.Settings;
using InputPlus.Core.Windows;
using static InputPlus.Core.Interop.NativeMethods;

namespace InputPlus.Core.Input;

/// <summary>
/// 钩子回调与按键分发：捕获模式、注入忽略、异常兜底，再转给触发键/层处理。拆分自 HotkeyEngine.cs（同属一个 partial 类，行为不变）。
/// </summary>
public sealed partial class HotkeyEngine
{
    /// <summary>
    /// 钩子回调。返回值 = 是否吞掉该按键。
    /// 这里只做状态判断与入队，绝不做耗时操作（否则系统会摘钩）。
    ///
    /// 触发键的吞键策略（标准 tap-hold，与 QMK / kanata 一致）：
    ///   * 按下瞬间**吞掉**，不让原功能立刻发出（此时还不知是短按还是长按）；
    ///   * 若在阈值内松开 = **短按** → 用 SendInput 补发一次真实的按下+抬起，
    ///     原功能（切换大小写等）正常生效；
    ///   * 若超过阈值 = **长按** → 进入层模式，原功能永不发出。
    ///
    /// ⚠ 早先的实现是"按下放行、超阈值再补发 up"，看似更简单，但有致命问题：
    ///    按下时 CapsLock 已经被系统处理（大写已切换），而补发 up 又无法撤销
    ///    那次切换 —— 结果是"长按进层时大小写被莫名切了一下"，
    ///    而且系统认为 CapsLock 一直按着（因为真实 up 被吞了）。
    ///    现在的做法从根上避免了这两个问题。
    /// </summary>




    /// <summary>
    /// 对外入口：包一层鼠标事件日志，方便现场判断"按下侧键时系统到底报了哪个键"。
    ///
    /// 只在设置环境变量 <c>CLP_MOUSE_LOG=1</c> 时写 <c>%TEMP%\clp-mouse.log</c>，
    /// 平时零开销、零文件。排查"侧键改中键却触发了中键的宏"这类串键问题时，
    /// 让用户开这个变量按两下，日志会写明 vk、方向、是否注入、以及被哪条规则吞掉。
    /// </summary>
    /// <param name="injectLevel">
    /// 注入层级（&lt; 0 = 物理键；0..254 = 本程序注入；<see cref="InputSender.LevelSelfTest"/> = 自检探针）。
    /// </param>
    /// <param name="nativeFlags">
    /// 原生层给的事件标志。bit31（<c>0x8000_0000</c>）= **这一条在原生层已经被吞键表吞掉**
    /// （iphook 的 <c>FLAG_SWALLOWED</c>）。托管钩子那条路恒为 0。
    /// 见 <see cref="KeyboardHook.KeyEvent"/> 的说明。
    /// </param>
    /// <param name="packetId">
    /// ★ 1.9.20：这颗**物理事件**的全链路唯一编号（Raw Input 分发点分配）。
    /// 只透传给录制器做精确去重；0 = 这条路拿不到编号（真低级钩子）。
    /// </param>
    /// <param name="macroSource">
    /// ★ 1.9.20：这颗事件顺着哪条传输来的，只给录制器用
    /// （<see cref="MacroKeySource.RawFallback"/> = Raw 兜底喂进来的）。
    /// </param>
    private bool OnKeyEvent(int vk, bool down, int injectLevel, uint nativeFlags = 0,
                            long packetId = 0,
                            MacroKeySource macroSource = MacroKeySource.Hook)
    {
        /* 自检探针（LevelSelfTest）走单独一条路：只放行，不销账、不进层、不动状态表。
         *
         * 2026-12-01 引入注入深度语义后，探针带专属 level（dwExtraInfo 标记），
         * 钩子认出来直接放行；否则它会被当成用户按键走完整套判定 ——
         * 而 60 秒一轮的自检会让 InjectedPending 账本反复被写脏。 */
        if (injectLevel == InputSender.LevelSelfTest) return false;

        bool injected = injectLevel >= 0;

        /* ★ K4（2026-12-03）：注入深度分级透传。
         *
         * 允许"某个注入深度之上的注入事件也能触发热键"，
         * 用来做"宏里再触发一条热键"而不会自激。本项目以前只有 0（普通注入）
         * 和 255（自检探针）两档，中间是空的 —— 于是宏里发出去的键永远触发不了热键。
         *
         * 这里补上中间档：`InputSender.AcceptInjectedLevel`（默认 0 = 关闭，行为不变）
         * 设成 N 之后，level ≥ N 且 ≥1 的注入事件**参与热键判定**。
         * 一条硬限制：这类事件**永不吞**（返回 false）—— 吞掉自己注入的键
         * 等于把 SendInput 那条路掐断，前台会收到半截输入。原生的吞键表也一律
         * 放行注入事件（`should_swallow` 里 `level >= 0 → false`），两边一致。
         */
        bool syntheticPhysical = injected
            && injectLevel >= 1
            && injectLevel >= InputSender.AcceptInjectedLevel
            && InputSender.AcceptInjectedLevel > 0;

        /* 「别人注入的」——LLKHF_INJECTED 置位，但没有我们的标记。
         *
         * 判定上它和物理键**故意**没有区别：触摸键盘、屏幕键盘、远程桌面、
         * 各种自动化工具注入的键，用户都期望它们能触发热键。所以这里只做标注，
         * 不改变任何行为 —— 但出事时必须能一眼看出"这颗不是人的手按的"。
         *
         * 2026-12-14 现场（"没按 F4 却触发了窗口透明"）就分不清这一条：
         * 源码里自己写着 Razer/罗技那套常驻软件会复制事件、抹掉 dwExtraInfo，
         * 而键盘这条路**没有**鼠标那种"注入回声副本"兜底。 */
        _foreignInjectThisEvent = injectLevel < 0 && (nativeFlags & NativeFlagInjected) != 0;
        try
        {
            bool swallowed = OnKeyEventCore(vk, down, injected && !syntheticPhysical,
                                            SwallowedByNativeFlag(nativeFlags),
                                            packetId, macroSource);
            LogMouseEvent(vk, down, injected, swallowed ? LastDecision : null, _echoNote);
            return injected ? false : swallowed;
        }
        finally
        {
            /* 一颗事件一条命：绝不能把"上一颗是外部注入"的标注带到下一颗上。 */
            _foreignInjectThisEvent = false;
        }
    }

    /// <summary>当前这颗事件是不是"别人注入的"（只用于诊断日志，不参与判定）。</summary>
    private bool _foreignInjectThisEvent;

    /// <summary>本次事件被判定成"注入回声"时的日志备注（只在诊断日志里用）。</summary>
    private string? _echoNote;

    /// <summary>
    /// 刚看到带标记的注入回声之后，多久之内的同键鼠标事件按“副本”处理。
    ///
    /// 第三方鼠标工具复制事件、抹标记再重发的间隔实测只有个位数毫秒；留 300ms
    /// 是给它们排队/被调度延迟的余量。只作用于鼠标键：键盘注入后用户马上再按
    /// 同一个键（打字、连按）并不罕见，窗口开大了会吞真按键。
    /// </summary>
    private const int MouseEchoCopyMs = 300;

    /// <summary>
    /// 原生层给的「这一条已经被吞键表吞掉」标志（iphook 的 <c>FLAG_SWALLOWED</c>）。
    ///
    /// ★ 2026-12-04（BUG-04）：这是**事实**，不是推断。原生层的吞/放决定发生在钩子回调里
    /// （Rust 线程），C# 的判定发生在泵线程上，两者之间隔着环形队列 —— 只有把这一位
    /// 带过来，判定侧才可能知道"刚才那颗空格到底有没有被吞"。
    /// </summary>
    internal const uint NativeFlagSwallowed = 0x8000_0000u;

    /// <summary>
    /// LLKHF_INJECTED：这一条是**注入**的（可能是我们，也可能是别的程序 / 驱动）。
    ///
    /// 与 <see cref="NativeFlagSwallowed"/> 共用同一个 flags 字段，两位互不冲突
    /// （原生层只额外占 bit31，低 8 位是 KBDLLHOOKSTRUCT 自己的）。
    /// 只用于诊断标注和"是不是外部注入"的判断，**不参与吞键决策**。
    /// </summary>
    internal const uint NativeFlagInjected = 0x10u;

    /// <summary>事件标志里那一位是不是"已被原生吞掉"（纯函数，自检钉住）。</summary>
    internal static bool SwallowedByNativeFlag(uint nativeFlags)
        => (nativeFlags & NativeFlagSwallowed) != 0;

    /// <summary>
    /// 按键判定的**外框**：只负责一件事 —— "预装的空格被吞掉了，引擎到底认不认领它"。
    ///
    /// 原生钩子的顺序是：Rust 侧**先查表决定吞/放**，再把事件入队给 C# 的泵。
    /// 所以等我们开始判定时，那颗空格**已经**被吞掉（或者已经放行）了，改不了。
    /// 于是"不许让用户打不出空格"这条底线只能落在这里，用一个统一的口子兜：
    ///
    ///   · 引擎返回 true（层/改键/片段…… 谁认领都算）→ 这颗空格有人负责，不补；
    ///   · 引擎返回 false（放行）→ 前台根本没收到它（原生表吃了），**必须补发一颗**；
    ///   · 判定中途抛异常 → 按"没认领"处理，也补一颗（宁可多一个空格，不能少一个）。
    ///
    /// 为什么必须只有**这一个**补发点：补发散落在各个 return 分支里，就一定会有人漏；
    /// 而漏掉的那一条表现是"空格失灵"。集中在这里之后，`ObserveSnippet` 里
    /// 那些"放弃展开"的分支连想都不用想 —— 它们 return false，外框自动把空格还回去。
    /// </summary>
    /// <param name="swallowedByNative">
    /// 原生层给的事实：这一条已经被吞键表吞掉（见 <see cref="SwallowedByNativeFlag"/>）。
    /// </param>
    /// <param name="packetId">★ 1.9.20：物理事件编号（只给录制器用，见 <see cref="OnKeyEvent"/>）。</param>
    /// <param name="macroSource">★ 1.9.20：这颗事件的传输来源（只给录制器用）。</param>
    private bool OnKeyEventCore(int vk, bool down, bool injected, bool swallowedByNative = false,
                                long packetId = 0,
                                MacroKeySource macroSource = MacroKeySource.Hook)
    {
        /* ★ 2026-12-04（BUG-04）：判据换成原生给的事实，不再用 `_snippetSpaceArmed` 去猜。
         *
         * `_snippetSpaceArmed` 的语义是"我们**希望**下一颗空格被吞"，与"这一颗**实际**
         * 被吞了吗"是两件事 —— 两者之间隔着环形队列与泵滞后（泵线程在 KeyEvent?.Invoke
         * 里跑整套引擎判定，一次别名展开可以滞后数百毫秒），期间任何一次 disarm
         * （看门狗到期 / 按下非空格键 / 设置重载 / 钩子重装 / Qbar 接管）都会让推断失效，
         * 表现是「用户按了空格，屏幕上什么都没有」——既没展开也没补发。
         *
         * `_snippetSpaceArmed` 保留原用途（决定**要不要**预装、RefreshSnippetSpaceArming），
         * 不再兼职"刚才那颗吞没吞"的判据。 */
        bool spaceSwallowedByTable = down && vk == VkSpace && swallowedByNative;

        /* 看门狗在这里再看一眼：界面线程被卡住时 DispatcherTimer 不会滴答
         * （宿主进程的 Timer 也可能被调度挤开），而"下一颗空格"可能正好落在这段时间里。
         * 只看不补：如果这颗按键本身就是空格，它已经被原生表处置完了，
         * 上面那个 `spaceSwallowedByTable` 才是判据，这里只负责把状态清干净。 */
        CheckSnippetSpaceWatchdog();

        bool swallowed = false;
        try
        {
            swallowed = OnKeyEventCoreInner(vk, down, injected, spaceSwallowedByTable,
                                            packetId, macroSource);
        }
        finally
        {
            if (spaceSwallowedByTable && !swallowed)
            {
                ReinjectSnippetSpace("预装的空格被原生表吞掉，但引擎没有认领它");
            }
        }
        return swallowed;
    }

    /// <param name="spaceSwallowedByTable">
    /// 这一颗空格进来之前是否已经被原生吞键表预装吞掉（见 <see cref="ArmSnippetSpace"/>）。
    /// 只用于诊断日志；"要不要补发"由外框按返回值判，不看这个参数。
    /// </param>
    /// <param name="packetId">★ 1.9.20：物理事件编号（→ <see cref="MacroRecorder.Record"/>）。</param>
    /// <param name="macroSource">★ 1.9.20：这颗事件的传输来源（→ <see cref="MacroRecorder.Record"/>）。</param>
    private bool OnKeyEventCoreInner(int vk, bool down, bool injected, bool spaceSwallowedByTable,
                                     long packetId = 0,
                                     MacroKeySource macroSource = MacroKeySource.Hook)
    {
        /* 每次判定先清空"上次为什么吞"，探针（--probe-key）读的就是它。
         * 只有吞键才写，放行留空。 */
        LastDecision = null;
        _echoNote = null;

        /* ---- ★ disarm 清单第 ① 条：按下任何**非空格**键就撤掉预装 ----
         *
         * armed 的语义是"下一颗空格归我"。用户一旦按了别的键，下一颗空格是不是还跟着
         * 那条触发词就说不准了（可能就是空格、也可能先打别的）。
         * 这条放在所有分支之前：暂停、捕获模式、钩子不可用、注入熔断…… 每一条早退
         * 都不能带走一颗被吞掉的空格。
         *
         * 只认**非注入**事件：我们自己注入的字符（改键目标键、展开正文）不该来回折腾这张表。 */
        if (down && !injected && vk != VkSpace)
        {
            DisarmSnippetSpace("按下了非空格键");
        }

        /* 系统音量条是 Explorer 自己画的，拦不到窗口；只要看到用户按了
         * 音量键，就记下“音量条刚出现”，亮度 OSD 会据此上移避让。 */
        if (!injected && down && vk is 0xAD or 0xAE or 0xAF)
            InputPlus.Core.Windows.VolumeOsdClock.Notify();

        /* 捕获模式：只上报、不吞键。 */
        if (CaptureMode)
        {
            if (!injected && KeySeen != null) { try { KeySeen(vk, down, ActiveLayer); } catch { } }
            return false;
        }

        if (injected)
        {
            /* 自己注入的键回来了（标记还在）：先销掉"待回声"那一笔，
             * 再按老规矩放行。销账这一步不能省 —— 否则下一次真正的按键
             * 会被当成还没回来的回声。 */
            InputSender.MarkInjectedEcho(vk);
            if (!AcceptInjectedForTest) return false;
        }

        /* 注入标记丢了也要认出来。
         *
         * 有些鼠标驱动 / 中间层（Razer、罗技那套常驻软件）会把 SendInput 带的
         * dwExtraInfo 抹掉，于是我们自己刚注入的那个键（例如"侧键→中键"发出的
         * 中键）回到钩子时既没有标记、也不在 30ms 之外 —— 引擎把它当成用户真的
         * 按了中键，又跑一遍规则，表现就是"按侧键触发了绑在中键上的宏"。
         *
         * 早先只用一个 30ms 的时间窗兜底，遇到"驱动抹标记 + 界面线程忙"就会漏：
         * 事件排队超过 30ms 才回到钩子，时间窗已经过期。现在换成配对记账
         * （见 InputSender.NoteInjected / ConsumeInjectedEcho）：注入时记一笔，
         * 回来时销一笔，只要账上还有就认，不再依赖两个事件挨得有多近。 */
        if (!injected && InputSender.ConsumeInjectedEcho(vk))
        {
            _echoNote = "注入回声";
            return false;
        }

        /* 回声的**副本**：带标记的那一份回来时已经把账销掉了，紧接着系统里又冒出
         * 一颗同键、无标记的事件。现场日志（CLP_MOUSE_LOG=1）长这样：
         *
         *   0x06 ↓ 吞：原键替换层         ← 真按侧键
         *   0x04 ↓ inj=1 放行             ← 我们发的（侧键→中键）
         *   0x04 ↑ inj=1 放行
         *   0x04 ↓ inj=0 吞：原键替换层   ← 副本，账已空，被当成真按键
         *
         * 副本来自 WGestures / 厂商驱动 / 滚轮增强这类常驻工具：它们把 SendInput 的
         * 事件复制一份、抹掉 dwExtraInfo 再发出来。账已经销了，配对认不出它，只能靠
         * "刚见过这个键的注入回声"这个短窗兜住 —— 否则中键上的宏会跟着跑一遍，
         * 用户看到的就是"侧键触发中键，又触发宏"的连环。
         *
         * 只对鼠标键开这个窗：键盘注入后用户真按同一个键的间隔可以很短（打字），
         * 鼠标不会。 */
        if (!injected && vk is >= 0x01 and <= 0x06
            && InputSender.WasEchoSeenRecently(vk, MouseEchoCopyMs))
        {
            /* 这一颗是副本，系统还没见过它 —— 吞掉，别让前台收到第二颗中键；
             * 我们原来那一颗（带标记的）已经放行过了。 */
            LastDecision = "注入回声副本";
            return true;
        }

        _lastKeyActivity = DateTime.Now;

        /* 先取"本次事件到来之前这个键是否已经处于按下状态"，再把本次事件
         * 写进物理状态表。顺序不能反 —— 先写后读的话，本次 down 永远
         * 显示"已按下"，就再也分不出首次按下和自动重复了。
         *
         * 钩子对**所有**按键（含被吞掉的触发键/层内键）都会回调到
         * OnKeyEvent，所以这张表是可靠的物理按下视图；
         * 也正因为如此，<see cref="OnTriggerDown"/> 可以不再依赖
         * "两次 down 间隔"这种会被键盘重复速率影响的猜测。 */
        bool wasPhysicallyDown = _physDown.ContainsKey(vk);
        if (down) _physDown[vk] = 0;
        else _physDown.TryRemove(vk, out _);

        /* 测试页专用：把真实按键抛出去。
         *
         * 放在最前面（暂停判断、触发键判断之前）——
         * 用户要排查"按了没反应"时，第一条要确认的就是
         * "钩子到底收到这个键没有"。放后面的话，
         * 暂停状态或提前 return 的按键就看不见了。
         *
         * 界面异常绝不能影响键盘钩子，所以吞掉所有异常。 */
        if (!injected && KeySeen != null)
        {
            try { KeySeen(vk, down, ActiveLayer); } catch { }   /* 预期内：探测/重试型，失败即视为无结果 */
        }

        /* 外部拦截器（Qbar 的 Esc 等）：在物理状态记账、上报之后调用，
         * 这样界面的"按键测试"仍然看得到这个键。 */
        if (KeyInterceptor is { } interceptor)
        {
            try { if (interceptor(vk)) return SwallowFor("外部拦截器（Qbar 等）"); }
            catch (Exception ex) { CoreLog.Swallow(ex, "按键拦截器"); }
        }

        // 录制中：照常放行（不影响用户正常操作），只记录事件
        /* ★ 1.9.20：把物理事件编号与传输来源一起交给录制器。
         * 录制器据此做两步去重：带编号的走精确身份（同一颗键的两条传输只记一颗，
         * 与相差多久无关）；不带编号的（真钩子）退回时间窗，且**同源不折叠**
         * —— 长按自动重复因此恢复成 1.9.18 之前的行为。 */
        MacroRecorder?.Record(vk, down, packetId, macroSource);

        /* ---- 0. 宏播放中按 Esc = 取消 ----
         *
         * 必须放在 Enabled/Suspended 判断**之前**：无限循环的宏唯一的退出
         * 通道就是这个，引擎一旦被暂停，Esc 再也转发不到 Cancel，
         * 用户只能杀进程 —— 而进程被杀时播放线程不执行 finally，
         * 已按下的修饰键会粘住。
         *
         * 不吞掉 Esc，让它照常传给前台程序（用户可能确实想按 Esc）。 */
        if (down && vk == VK.Escape && MacroPlayer?.IsPlaying == true)
        {
            MacroPlayer.Cancel();
        }

        if (!Enabled || Suspended) return false;                // 暂停状态

        var settings = _settings();

        /* F09：同一事件只算一次触发键判定。下面 0.1（弹出物独占）与 §1（触发键分支）
         * 两处原来各调一次 IsTrigger → 每次都重走 TriggerMatchList（旧实现还要重拼一次
         * StringBuilder）。IsTrigger 是纯查询，两次结果必相同，合并无行为差异。 */
        bool isTriggerKey = IsTrigger(settings, vk);

        /* ---- 0.1 弹出物独占键鼠（附加菜单）：层暂停，但**只放行、不吞** ----
         *
         * 从层里唤出附加菜单时，触发键通常还按着（Caps+某键 = 层里绑的「附加菜单」），
         * 也就是 `_layerActive == true`。层的语义是"按住触发键 = 键盘鼠标全交给这一层"：
         * 层里没绑定的键一律吞掉（原生模式下连 iphook 的吞键表里都有）。
         * 于是菜单一弹出来就**点不动、按不动** —— 星标/行/卡片外全是"点了没反应"，
         * Esc/↑↓/回车/数字键也进不来；用户看到的就是"启用了附加菜单之后键鼠有时失灵"，
         * 而"有时"正好对应"这次是从层里唤出的"。
         *
         * 这里把闸门打开期间的**非触发键**全部原样放行（返回 false）：
         *   · 菜单拿得到鼠标点击与 Esc/方向键/数字键；
         *   · 层内绑定一张都不执行（这本来就是"菜单接管了交互"的语义）。
         *
         * 触发键例外：它的按下/抬起必须照常处理 —— 否则 `_triggerHeld` 会永远为真，
         * 菜单关掉之后层还"按着"，整台机器的键继续被吞，比原问题更糟。
         * 只用一个 IsTrigger 判断而不是"当前会话的触发键"，是为了让新的触发键按下
         * 也走正常路径（否则它会漏给系统，把 CapsLock 真切一下）。 */
        if (PopupPassthroughApplies(PopupInputGate.IsOpen, isTriggerKey))
        {
            LastDecision = "弹出物独占键鼠";
            /* 菜单开着期间键鼠**全部放行**，可原生吞键表那边并不会因为菜单开了就
             * 放过空格（预装是独立的一位）。不撤掉的话，用户在菜单里按空格会被吞掉
             * 而没人补发 —— 菜单里空格是很常用的确认/翻页键。 */
            DisarmSnippetSpace("弹出物独占键鼠");

            /* ★ Wave L-9：闸门开着不等于"什么都不记"。
             *
             * 修饰键的按下/抬起必须照常记进状态表，并且把这颗键「欠着的抬起」销账。
             * 否则菜单开着时松开的 Win/Shift（抬起走 0.1 这条早退）永远留在
             * `_lwinDown = true` 上 —— 菜单关掉后层里的组合键全被拼成 `caps_lwin_xxx`；
             * 而先前在层里被吞过按下的键，抬起也会一直挂在 _swallowedUp 账上，
             * 让 SyncModifierFlagsWithPhysical 以为它还"被吞着"，连物理纠偏都跳过。
             * 注意触发键本身不会进这个分支（PopupPassthroughApplies 对触发键恒 false）。 */
            UpdateModifierState(vk, down);
            if (!down)
            {
                _swallowedDown.TryRemove(vk, out _);
                _swallowedUp.TryRemove(vk, out _);
            }
            return false;
        }

        /* ---- 0.2 钩子吞不住键：完全不介入 ----
         *
         * 这是"Tab 一直往后跳 + 松开后层卡住"的兜底：
         * 钩子一旦被系统摘掉，我们根本挡不住按键，就不该再假装能挡。
         * 把残留的触发键会话清掉，之后所有按键原样放行 —— 用户的键盘
         * 至少是"正常键盘"，而不是"随便按一下就触发层里功能"的坏键盘。 */
        if (SwallowUnavailable)
        {
            if (_triggerHeld || _layerActive) ResetTriggerState("钩子不可用");
            DisarmSnippetSpace("钩子已经吞不住键");
            return false;
        }

        /* ---- 0.3 注入熔断：键盘这一层也必须 fail-open ----
         *
         * 2026-12-01 现场（用户报"电脑按键失灵"）：注入侧一旦熔断 ——
         * SendInput 在内核层被安全软件 / 输入过滤驱动丢掉，补发连续 3 次回不到钩子
         * （见 InputSender.MarkInjectionBlocked）—— GestureService 和
         * ScrollPump 都会整下不接管（它们各自查 InjectionBlocked），
         * **只有键盘这一层没查**。
         *
         * 后果比鼠标严重得多：CapsLock / Tab / 右 Alt 被配成触发键之后，按下照样被吞，
         * 而层内绑定（149 条）全靠 SendInput 才发得出去。于是键被吞了、动作发不出，
         * 用户看到的就是"整个键盘失灵"——不是某个键坏了，是吞了不给新功能。
         *
         * 鼠标那边 fail-open 是对的，键盘必须一样：注入不可用时不接管，把原键还给前台。
         * 只清触发键会话、不碰 Enabled —— 熔断是限时的（15s 起、封顶 5 分钟），
         * 到点恢复后下一次按键就能正常进层。 */
        if (InputSender.InjectionBlocked)
        {
            if (_triggerHeld || _layerActive) ResetTriggerState("注入熔断");
            /* ★ 熔断期间**绝不能**继续预装吞空格：那时候补发不出去（SendInput 被丢），
             * "不命中就补一颗"这条安全底线失效 —— armed 一旦留下就是真·空格失灵。 */
            DisarmSnippetSpace("注入熔断（补发不出去）");
            return false;
        }

        /* ---- 0.4 这次事件来自哪只设备？这台设备归本软件管吗？----
         *
         * 用户在「设备与范围」里可以取消勾选某只键盘/鼠标，意思是
         * "别管这台设备"。那就必须在**所有规则之前**放行：触发键、层、
         * 改键、片段、宏录制统统不碰它 —— 这跟"把它的规则删掉"不是一回事，
         * 删规则会让继承下来的全局规则重新生效。
         *
         * 只有"有规则的键"才会真去问设备（最多十几毫秒），
         * 见 HotkeyEngine.Device.cs 的红线说明。 */
        string? device = ResolveDeviceFor(settings, vk, down);
        if (!IsDeviceActive(settings, device)) return false;

        /* ---- 0.5 在判定触发键之前，先记录修饰键的按下状态 ----
         *
         * 组合触发键（Ctrl+Shift+K）需要知道"此刻按住了哪些修饰键"。
         * 之前 `_ctrlDown` 等字段只在**进层之后**（OnKeyDownInLayer）才维护，
         * 于是触发前按住 Ctrl 时状态仍是 false，组合触发键永远匹配不上。
         *
         * 这里在**每个按键事件**上同步修饰键状态，
         * 保证判定触发键时读到的是最新状态。
         * 抬起时也要清，否则松开 Ctrl 后状态会残留。
         *
         * ⚠ **触发键自己绝不能算"按住的修饰键"**。
         *
         * 把「右 Alt」设成触发键时，按住期间 Windows 会不断发来处理自动重复的
         * down 事件（长按 500ms 后开始，每 30~50ms 一次）。如果照样记进
         * `_laltDown`，层内每次按键都会被拼成 `caps_lalt_q` —— 而用户绑的是
         * `caps_q`，于是查不到绑定、按键原样放行。
         * 表现就是"右 Alt 当触发键，层里的绑定全都不生效，按键还是原功能"，
         * 而且**按住时间越长越必然出现**（自动重复一定已经开始了）。
         *
         * 同理，Ctrl / Shift / Win 做触发键时也会踩到这条。 */
        if (!(_triggerHeld && vk == _activeTriggerVk))
            UpdateModifierState(vk, down);

        /* ---- 0.9 阈值即时判定：不依赖界面线程的计时器 ----
         *
         * 长按判定原本只由界面线程的 DispatcherTimer 驱动，而它是
         * Background 优先级：界面一忙就顺延，200ms 的阈值实际可能
         * 300~400ms 才生效。这段"已按住、还没进层"的窗口是漏洞来源 ——
         * 子层键会漏给前台（Tab 连续跳焦点），松手还会被判成短按。
         *
         * 钩子每收到一个按键就先自己比一次时间戳：只要用户还在动键盘，
         * 切层就发生在下一个事件上，与界面线程调度无关。
         * 计时器仍然保留 —— 它负责"按住之后一个键都不按"的纯等待场景。 */
        if (down && _triggerHeld && !_layerActive)
        {
            int holdNow = _activeTrigger?.HoldMs ?? 200;
            if ((DateTime.Now - _triggerDownTime).TotalMilliseconds >= holdNow)
                OnHoldThresholdReached();
        }

        // ---- 1. 这个键是不是触发键？ ----
        /* ⚠ 片段缓冲区**不能**在这里无条件清空。
         *
         * 这一行原来是 `_snippetBuffer.Clear()`，写在"每个按键"上 ——
         * 而 ObserveSnippet 只追加当前这一个字符，于是缓冲区永远只有 1 个字，
         * `EndsWith(触发词)` 只可能匹配单字符触发词。
         * 用户配的 `;mail` / `;log` 这类长度大于 1 的片段**永远不展开**，
         * 而这个功能看起来"装好了"（配置界面、自检的纯函数都正常）。
         *
         * 现在只在"这个键被引擎吃掉"的地方做**记账**：把缓冲标记为不可信
         * （下一次 token 边界会回读控件真实文本校对），内容不再清空 ——
         * 被吞掉的键本来就不该参与拼接，但屏幕上的字不会因为我们吞了键而消失。 */
        if (isTriggerKey)
        {
            /* 标记不可信，而不是清空：这个键被我们吞了、前台没收到，
             * 但屏幕上的字（以及用户接下来可能按的退格）仍然成立。
             * 清空会把"打完触发键再改错字"的路彻底堵死。 */
            _snippetBuffer.MarkUntrusted();
            /* 预装同理必须撤：触发键的按下/抬起走的是完全另一条路，
             * 下一颗空格绝不会再由片段逻辑接手。极端情形下触发键本身**就是**空格
             * （用户可以这么配），那就更不能让预装表替我们吞它。 */
            DisarmSnippetSpace("这个键被配成了触发键");
            // 按下和抬起都吞掉：短按的原功能由 OnTriggerUp 里补发，
            // 长按则彻底不发出。这样不会污染系统的按键状态。
            if (down) OnTriggerDown(settings, vk, wasPhysicallyDown);
            else OnTriggerUp(settings, vk);
            return SwallowFor("这个键被配成了触发键");
        }

        // ---- 2. 触发键按住中，但还没到长按阈值 ----
        if (_triggerHeld && !_layerActive)
        {
            /* 按住触发键期间又按了别的键 → **立刻进层**，不等阈值。
             *
             * 为什么必须这样：如果非要等满 200ms 才进层，
             * 那用户每次想按组合键（Caps+Q、Caps+Ctrl+K）都得先"等一下"，
             * 手感非常别扭 —— 组合键会显得"时灵时不灵"。
             *
             * 判据也很自然：又按了别的键，说明用户明确是想用组合键，
             * 而不是单纯点一下触发键。纯点一下（没碰别的键）仍然走短按，
             * 保留切换大小写这类原功能。
             *
             * 这是 QMK / kanata 里 tap-hold 的标准做法（hold-on-other-key-press）。 */
            if (down)
            {
                /* 子层键即使没开 HoldOnOtherKey 也要立刻进层。
                 *
                 * 否则在"触发键已按下、还没到长按阈值"这段窗口里，子层键会
                 * 走到下面第 3 步被放行 —— 按住就触发它的原生功能
                 * （最典型的就是 Tab 连续跳焦点），而层始终进不去。
                 * 用户关掉 HoldOnOtherKey 本意是"组合键要等一等"，
                 * 不是"子层键漏给前台"。 */
                string? pressedName = KeyName.NameOf(vk);
                bool isSubLayerKey = pressedName != null && IsSubLayerKey(settings, pressedName);

                if (_activeTrigger?.HoldOnOtherKey == true || isSubLayerKey)
                {
                    _layerActive = true;
                    _tapHandled = true;      // 已经不算"干净短按"了
                    /* ★ 2026-12-14：把**进层的那一颗键**的 vk / 键名一起写进日志。
                     *
                     * 原来这一行只有"按了其它键"，于是现场出现
                     *   `触发键 capslock 期间按了其它键，立即进入第 1 层`
                     *   `动作：winTransparent`
                     * 时（用户的原话是"我根本没按 F4"），日志里没有任何一个
                     * 能对上号的东西 —— 是 F4 真的来了，还是别的键被拼成了
                     * caps_f4，全得靠猜。vk + 键名一写，这一行就能定案。 */
                    CoreLog.Info($"触发键 {_activeTrigger?.Key} 期间按了" +
                                 $"{(isSubLayerKey ? "子层键" : "其它键")}" +
                                 $"（vk=0x{vk:X2} {pressedName}" +
                                 $"{(_foreignInjectThisEvent ? " 外部注入" : "")}），立即进入第 {_activeLayer} 层");
                }
            }
        }

        // ---- 3. 不在层模式：放行，但先把"欠着的抬起"结清 ----
        if (!_triggerHeld || !_layerActive)
        {
            /* 下面每个 `return true` 都是"这个键被引擎吃掉了"，
             * 都要顺手把片段缓冲标成不可信（被吞掉的键没进前台，缓冲不再与屏幕同步）。
             * 只是**标记**，不再清空 —— 见文档开头 R2 那条注释。 */

            /* 组合键：命中就把这个键扣住等第二个键，超时再放行。 */
            /* 双击动作：只对配置过的键生效，单击完全保持原样。 */
            if (down && TryRunDoubleTapGesture(settings, vk, wasPhysicallyDown))
            {
                _snippetBuffer.MarkUntrusted();
                return SwallowFor("双击手势");
            }
            if (!down && _gestureSwallowUp.Remove(vk)) { _snippetBuffer.MarkUntrusted(); return SwallowFor("双击手势（第二次抬起）"); }

            /* 按应用的叠加层：只接管**绑过**的组合，未绑定的键原样放行。 */
            if (down && TryRunAppLayerBinding(settings, vk))
            {
                _snippetBuffer.MarkUntrusted();
                return SwallowFor("按应用叠加层里有这个组合");
            }

            /* 原键替换层：不需要触发键，按下就直接执行绑定的功能。
             * 放在基础改键之前 —— 用户既配了替换层又配了改键时，
             * 替换层是更具体的意图（"这个键 = 这个功能"）。 */
            if (TryApplyReplacement(settings, vk, down, device)) { _snippetBuffer.MarkUntrusted(); return SwallowFor("原键替换层绑过这个键"); }

            /* 基础改键：只要不在层里就生效。
             * 放在"放行"之前 —— 命中就吞掉原键并改成目标键。 */
            if (TryApplyRemap(settings, vk, down, device)) { _snippetBuffer.MarkUntrusted(); return SwallowFor("基础改键（含设备专属改键）命中"); }

            /* 按下被我们吞过、抬起还没结账的键，这里必须补吞。
             *
             * 典型路径：用户先松开触发键、再松开层内键（Tab）。
             * OnTriggerUp 已经把层状态清掉，于是这个 up 落到这里 ——
             * 直接放行的话，前台会收到一个"从未按下过的抬起"。
             * 记事本这类程序无感，但游戏 / 远程桌面 / WebView2 会判定
             * 输入异常，个别实现甚至认为该键一直按着、反复自重复。
             *
             * ⚠ 这里的 `_swallowedDown` 也**必须**一起清：
             * 它是"这个键的按下被吞过"的账本，同时被「按应用叠加层」
             * 拿来当自动重复的判据（`ContainsKey` 就当作重复 → 直接吞掉）。
             * 只在抬起时清 `_swallowedUp`，账本会永远留着这个键 ——
             * 表现是：按应用叠加层里绑的快捷键**只生效一次**，
             * 第二次按下被静默吃掉、动作不执行，抬起还漏给前台。 */
            if (!down)
            {
                _swallowedDown.TryRemove(vk, out _);
                if (_swallowedUp.TryRemove(vk, out _)) { _snippetBuffer.MarkUntrusted(); return SwallowFor("补吞抬起（按下被吞过）"); }
                return false;
            }

            /* 文本片段：只有"真的会打出去"的键才计入缓冲区。
             * 带 Ctrl/Alt/Win 的是命令，不是输入 —— 缓冲不再可信（不清空）。 */
            if (_ctrlDown || _laltDown || _lwinDown || _rwinDown)
            {
                _snippetBuffer.MarkUntrusted();

                /* ★ 2026-12-03（v2）：disarm 清单第 ② 条 —— **带修饰键的键一律撤掉预装**。
                 *
                 * 这一条不是第 ① 条的重复：修饰键的按下会走第 ① 条（非空格键），
                 * 但**空格本身也可以被修饰**（Ctrl+Space / Alt+Space / Win+Space 都有系统语义：
                 * 输入法切换、窗口菜单、输入法选择）。这类空格根本不进片段判定，
                 * 却会被预装表吞掉 —— 那三个系统功能就全废了。所以只要看到
                 * "带修饰键的键"，就先撤掉预装，宁可这次别名不展开。 */
                DisarmSnippetSpace("带修饰键的键（不参与片段判定）");

                if (SnippetDebugOn)
                    CoreLog.Info($"[片段DBG] vk=0x{vk:X2} 带修饰键 mods={SnippetModsText()}，跳过片段观察");
            }
            else if (ObserveSnippet(settings, vk, spaceSwallowedByTable))
            {
                /* 空格触发了片段展开：这个空格不能送到前台 ——
                 * 否则前台会多出一个空格，而 ExpandSnippet 按触发词长度回删，
                 * 会把空格连同触发词的最后一个字母一起删掉，留下残字。
                 * 记进 _swallowedUp，抬起也一并吞掉。
                 *
                 * ★ 2026-12-03：只有**吞键真的算数**时才记这一笔。
                 *
                 * 原生钩子（iphook）模式下 `KeyEvent` 的返回值被丢弃
                 * （见 KeyboardHook.StartNativePump），键已经在 Rust 侧按静态表
                 * 放行给前台了 —— 这里再返回 true 只是自我安慰。此时还往
                 * `_swallowedUp` 记一笔，就会让**抬起**被误判成"补吞"，
                 * 台账里多出一条永远结不掉的账（下一次空格抬起的语义也被牵连）。
                 *
                 * 原生模式下这颗空格由**预装吞键表**真正吞掉（见 HotkeyEngine.SpaceArm.cs），
                 * 不再是"漏给前台、再靠多删一个字符补回来"。 */
                if (SwallowEffective) _swallowedUp.TryAdd(vk, 0);
                return SwallowFor("别名展开，这个字符被吞掉");
            }

            return false;
        }

        // ---- 4. 层模式内的按键 ----
        /* 这一页明确关掉鼠标键改动时，鼠标事件直接放行：
         * 不查绑定、不执行、也不吞。键盘绑定照常。 */
        if (IsMouseVk(vk) && !DeviceProfiles.MouseKeysEnabled(settings, _activeLayer, device))
            return false;

        /* 层内按键一律被接管：缓冲不再可信，但**不清空** ——
         * 层里做完动作回到普通输入时，屏幕上那几个字还在。 */
        _snippetBuffer.MarkUntrusted();
        /* 层模式同理：按键走的是层内绑定/整键吞掉那条路，片段逻辑根本不会被调用，
         * 预装留着就是"有一颗空格会被吞掉却没人管"（层里空格也可能有绑定）。 */
        DisarmSnippetSpace("进入层模式，按键交给层处理");
        if (!down ? OnKeyUpInLayer(vk, device) : OnKeyDownInLayer(vk, wasPhysicallyDown, device))
            return SwallowFor("层模式内（触发键按住中）");
        return false;
    }
}
