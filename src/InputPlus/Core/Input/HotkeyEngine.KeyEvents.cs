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
    private bool OnKeyEvent(int vk, bool down, int injectLevel)
    {
        /* 自检探针（LevelSelfTest）走单独一条路：只放行，不销账、不进层、不动状态表。
         *
         * 2026-12-01 借 AHK 的 SendLevel 语义加的。以前探针是"完全裸奔"
         * （dwExtraInfo = 0），钩子认不出来，于是它会被当成用户按键走完整套判定 ——
         * 而 60 秒一轮的自检会让 InjectedPending 账本反复被写脏。
         * 现在带专属 level，认出来直接放行。 */
        if (injectLevel == InputSender.LevelSelfTest) return false;

        bool injected = injectLevel >= 0;
        bool swallowed = OnKeyEventCore(vk, down, injected);
        LogMouseEvent(vk, down, injected, swallowed ? LastDecision : null, _echoNote);
        return swallowed;
    }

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

    private bool OnKeyEventCore(int vk, bool down, bool injected)

    {
        /* 每次判定先清空"上次为什么吞"，探针（--probe-key）读的就是它。
         * 只有吞键才写，放行留空。 */
        LastDecision = null;
        _echoNote = null;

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
        MacroRecorder?.Record(vk, down);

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

        /* ---- 0.2 钩子吞不住键：完全不介入 ----
         *
         * 这是"Tab 一直往后跳 + 松开后层卡住"的兜底：
         * 钩子一旦被系统摘掉，我们根本挡不住按键，就不该再假装能挡。
         * 把残留的触发键会话清掉，之后所有按键原样放行 —— 用户的键盘
         * 至少是"正常键盘"，而不是"随便按一下就触发层里功能"的坏键盘。 */
        if (SwallowUnavailable)
        {
            if (_triggerHeld || _layerActive) ResetTriggerState("钩子不可用");
            return false;
        }

        /* ---- 0.3 注入熔断：键盘这一层也必须 fail-open ----
         *
         * 2026-12-01 现场（用户报"电脑按键失灵"）：注入侧一旦熔断 ——
         * SendInput 在内核层被安全软件 / 输入过滤驱动丢掉，补发连续 3 次回不到钩子
         * （见 InputSender.MarkInjectionBlocked）—— GestureService 和
         * SmoothScrollService 都会整下不接管（它们各自查 InjectionBlocked），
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
        if (IsTrigger(settings, vk))
        {
            /* 标记不可信，而不是清空：这个键被我们吞了、前台没收到，
             * 但屏幕上的字（以及用户接下来可能按的退格）仍然成立。
             * 清空会把"打完触发键再改错字"的路彻底堵死。 */
            _snippetBuffer.MarkUntrusted();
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
                    CoreLog.Info($"触发键 {_activeTrigger?.Key} 期间按了" +
                                 $"{(isSubLayerKey ? "子层键" : "其它键")}，立即进入第 {_activeLayer} 层");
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
                if (SnippetDebugOn)
                    CoreLog.Info($"[片段DBG] vk=0x{vk:X2} 带修饰键 mods={SnippetModsText()}，跳过片段观察");
            }
            else if (ObserveSnippet(settings, vk))
            {
                /* 空格触发了片段展开：这个空格不能送到前台 ——
                 * 否则前台会多出一个空格，而 ExpandSnippet 按触发词长度回删，
                 * 会把空格连同触发词的最后一个字母一起删掉，留下残字。
                 * 记进 _swallowedUp，抬起也一并吞掉。 */
                _swallowedUp.TryAdd(vk, 0);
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
        if (!down ? OnKeyUpInLayer(vk, device) : OnKeyDownInLayer(vk, wasPhysicallyDown, device))
            return SwallowFor("层模式内（触发键按住中）");
        return false;
    }
}
