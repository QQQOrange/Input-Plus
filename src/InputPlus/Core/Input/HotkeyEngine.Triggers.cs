using InputPlus.Core.Macro;
using InputPlus.Core.Settings;
using InputPlus.Core.Windows;
using static InputPlus.Core.Interop.NativeMethods;

namespace InputPlus.Core.Input;

/// <summary>
/// 触发键：VK 集合缓存、按下/抬起/长按/轻触判定与短按补发。
/// </summary>
public sealed partial class HotkeyEngine
{
    /* DEBUG-SNIP：`CLP_SNIPDBG=1` 时把片段判定的每一步写进日志。
     * 只在排查"别名为什么不展开"时打开，平时零开销（一次静态读）。
     *
     * 2026-12-03 排查期间这里曾临时改成"默认打开 + 500 行预算"（现场查不出来，
     * 只能先把每一步都抓下来）。根因定位完（钩子静默 + 兜底延迟补喂 + 前台进程名
     * 取不到自己）之后回到环境变量门控 —— 默认开着的诊断在用户机器上是噪声，
     * 而且每次按键都要多拼一行字符串。
     *
     * 2026-12-04 修复：v1.7.88→96 期间这里被写成了
     * `private static bool SnippetDebugOn => Environment.GetEnvironmentVariable(...)`，
     * 每次访问都读一次环境变量（进 Win32 GetEnvironmentVariableW + 字典锁 + 字符串分配），
     * 与上面「一次静态读」的注释自相矛盾。改回静态读；调试时改环境变量需重启进程，
     * 与同项目另外三个开关（CLP_QBTEXT / CLP_SCROLL_TRACE / HOLDRAG_PROBE）一致。 */
    private static readonly bool _snippetDebug =
        Environment.GetEnvironmentVariable("CLP_SNIPDBG") == "1";

    /// <summary>片段判定诊断是否打开（一次静态读的结果，不每键查环境变量）。</summary>
    private static bool SnippetDebugOn => _snippetDebug;

    private string SnippetModsText()
        => (_ctrlDown ? "C" : "-") + (_shiftDown ? "S" : "-")
           + (_laltDown ? "A" : "-") + (_lwinDown || _rwinDown ? "W" : "-");

    /// <summary>
    /// 触发键的虚拟键码集合（缓存）。
    ///
    /// <see cref="IsTrigger"/> 在**每一个按键**的钩子回调里都要跑一次。
    /// 原实现每次都遍历 Triggers 并对每个 Key 做一次
    /// `KeyName.VkOf()`（字符串 → 字典查找），也就是每次按键都做
    /// 1~N 次字符串比较 + 字典查找 —— 纯浪费，而钩子回调对延迟极其敏感
    /// （超过 LowLevelHooksTimeout 会被系统静默摘钩）。
    ///
    /// 失效判据用**内容指纹**而不是"列表实例 + 条数"：
    /// 用户在界面上改触发键的 Key 时列表实例和条数都不变，
    /// 只看那两项会导致"改了触发键不生效"。指纹里带上每个键名和启用状态。
    /// </summary>
    private List<TriggerMatch>? _triggerMatchCache;

    /// <summary>触发键列表的比对快照：只看 (Enabled, Key 引用)。Key 是不可变 string ⇒ 引用相同内容必相同；引用变了就是换了配置，必须重建。</summary>
    private readonly record struct TriggerSnap(bool Enabled, string? Key);
    private TriggerSnap[] _triggerSnap = Array.Empty<TriggerSnap>();

    /// <summary>F09 接线探针：IsTrigger 被求值的次数（自检用来钉"一次按键事件只算一次"）。</summary>
    private int _triggerEvals;
    internal int TriggerEvalCountForTest => Volatile.Read(ref _triggerEvals);
    internal bool IsTriggerForTest(AppSettings s, int vk) => IsTrigger(s, vk);
    /// <summary>返回缓存 List 的引用（TriggerMatch 是私有类型，这里用 object 暴露给自检做同一性判断）。</summary>
    internal object TriggerMatchListForTest(AppSettings s) => TriggerMatchList(s);

    /// <summary>F09：不分配地判断"配置是否没变"。逐项比，拼串与 LINQ 都去掉。</summary>
    private bool TriggerSnapMatches(List<TriggerKey> list)
    {
        var snap = _triggerSnap;
        if (snap.Length != list.Count) return false;
        for (int i = 0; i < snap.Length; i++)
        {
            var t = list[i];
            if (snap[i].Enabled != t.Enabled || !ReferenceEquals(snap[i].Key, t.Key)) return false;
        }
        return true;
    }

    /// <summary>
    /// 一个触发键的匹配条件。
    ///
    /// 触发键**只允许单一按键**：一个物理键按下即进层。
    /// 组合键（Ctrl+K 之类）不能当触发键 —— 那会和"层内修饰键子层"
    /// 语义冲突：同样是 Ctrl+K，到底算触发还是算子层绑定？
    ///
    /// 组合键保留给**层内绑定**（进层后按住 Ctrl 再按 K），
    /// 两套机制职责清晰。
    /// </summary>
    private readonly record struct TriggerMatch(int Vk)
    {
        /// <summary>
        /// 用 <see cref="SameKey"/> 而不是直接比大小：
        /// 有些驱动发通用修饰码（0x12），有些发左右专用码（0xA5），
        /// 触发键配置里写的又是其中一种 —— 只比大小会"配置对了却按不出来"。
        /// </summary>
        public bool Matches(int vk) => SameKey(Vk, vk);
    }

    private List<TriggerMatch> TriggerMatchList(AppSettings s)
    {
        var list = s.Triggers;
        if (_triggerMatchCache != null && TriggerSnapMatches(list))
            return _triggerMatchCache;

        /* 重建（配置变了）才分配：数组 + List。之后每次按键只是逐项比较 + for 循环。 */
        var snap = new TriggerSnap[list.Count];
        var matches = new List<TriggerMatch>(list.Count);
        for (int i = 0; i < list.Count; i++)
        {
            var t = list[i];
            snap[i] = new TriggerSnap(t.Enabled, t.Key);
            if (!t.Enabled) continue;
            if (ParseTrigger(t.Key) is { } m) matches.Add(m);
        }
        _triggerMatchCache = matches;
        _triggerSnap = snap;
        return matches;
    }

    /// <summary>
    /// 把触发键字符串解析成匹配条件。
    ///
    /// **只接受单一按键**：如果配置里写了组合键（如 <c>caps_ctrl_k</c>），
    /// 这里会取出主键 K 并当作单键触发 —— 这样老配置不会彻底失效，
    /// 但也明确表达"组合触发已不再支持"。
    /// </summary>
    /// <summary>
    /// 诊断用：把外部配置里的键名解析结果描述出来（--dump-triggers）。
    /// 返回人类可读的结论，顺便回答"这个触发键会不会匹配 Tab(0x09)"。
    /// </summary>
    internal static string DescribeTriggerForDiag(string? key)
    {
        var m = ParseTrigger(key);
        if (m == null) return "解析失败（键名认不出来，永远不会触发）";
        return m.Value.Matches(0x09) ? "解析成功，且匹配 Tab(0x09)" : "解析成功";
    }

    private static TriggerMatch? ParseTrigger(string? key)
    {
        if (string.IsNullOrWhiteSpace(key)) return null;

        // 组合键 ID 形式：取主键，忽略修饰部分
        var parsed = KeyName.ParseCombo(key);
        if (parsed != null)
        {
            var (_, k) = parsed.Value;
            if (KeyName.VkOf(k) is int vk && vk != 0) return new TriggerMatch(vk);
        }

        if (KeyName.VkOf(key) is int single && single != 0)
            return new TriggerMatch(single);

        return null;
    }

    /// <summary>
    /// 同步修饰键的按下/抬起状态。
    ///
    /// 必须对**左右两个键码和通用码**都认：有些键盘/驱动只发 0x11/0x10/0x12，
    /// 完全不发 LControl/RControl 这些具体码。
    /// </summary>
    private void UpdateModifierState(int vk, bool down)
    {
        /* ★ 2026-12-03：**触发键本身不是组合键的一部分**。
         *
         * 用户把右 Alt / 右 Ctrl / 右 Win 配成触发键时，这个键的按下/抬起
         * 只表示"进层 / 退层"，绝不表示"层里正按着一个修饰键"。早先这里只靠
         * `OnTriggerDown` / `OnTriggerUp` 末尾的 `ClearModifierFlag` 兜，
         * 那是一条**顺序依赖**的兜底：只要有一次事件走到这里把 `_laltDown`
         * 置成 true、而后面那段兜底没跑到（自动重复早退、抬起阈值补判、
         * 重新按下复位……），脏值就留在了原地。
         *
         * 留在原地的后果是整层失效：层里按 W 会被拼成 `caps_lalt_w`，
         * 而用户绑的是 `caps_w` —— 查不到绑定，C# 返回"吞掉"，可原生钩子
         * 模式下返回值被丢弃（KeyboardHook.StartNativePump），于是这个字符
         * 还漏给了前台：**功能不执行、屏幕上却多出一个字母**。
         *
         * 现在改成在这里就拦住：触发键自己的修饰位一律**清成 false**，
         * 不写 true。用 SameKey 而不是 `==`，是因为同一个物理键可能以
         * 专用码（0xA5）或通用码（0x12）到来（见 SameKey 的说明）。 */
        if (_triggerHeld && IsModifierKey(vk) && SameKey(vk, _activeTriggerVk))
        {
            ClearModifierFlag(vk);
            return;
        }

        switch (vk)
        {
            case VK.LControl or VK.RControl or 0x11:
                _ctrlDown = down;
                break;
            case VK.LShift or VK.RShift or 0x10:
                _shiftDown = down;
                break;
            case VK.LMenu or VK.RMenu or 0x12:
                _laltDown = down;
                break;
            case VK.LWin:
                _lwinDown = down;
                break;
            case VK.RWin:
                _rwinDown = down;
                break;
            default:
                return;      // 不是修饰键，什么都不做
        }

        /* 这里**不能**从 _swallowedUp 里删。
         *
         * 层内按下 Ctrl/Shift/Alt 时，OnKeyDownInLayer 会把它记进 _swallowedUp，
         * 抬起必须由 OnKeyUpInLayer 原子地取走并吞掉；本方法在按键处理链的最前面
         * 执行，先删掉的话 OnKeyUpInLayer 查不到 → 前台收到一个"从没按下过的抬起"，
         * 游戏 / 远程桌面会判定输入异常。 */
    }

    /// <summary>
    /// 把某个键对应的修饰键标记清零（不管它当前是什么状态）。
    ///
    /// 专供"触发键本身就是修饰键"的场景：右 Alt 按住期间的自动重复
    /// 不能把自己算成"按住的 Alt"，否则层内绑定全部查不到。
    /// </summary>
    private void ClearModifierFlag(int vk)
    {
        switch (vk)
        {
            case VK.LControl or VK.RControl or 0x11:
                _ctrlDown = false;
                break;
            case VK.LShift or VK.RShift or 0x10:
                _shiftDown = false;
                break;
            case VK.LMenu or VK.RMenu or 0x12:
                _laltDown = false;
                break;
            case VK.LWin:
                _lwinDown = false;
                break;
            case VK.RWin:
                _rwinDown = false;
                break;
        }
    }

    /// <summary>
    /// 这个键码是不是修饰键（左右专用码与通用码都算）。
    ///
    /// 与 <see cref="ClearModifierFlag"/> / <see cref="UpdateModifierState"/> 的
    /// switch 分支保持**同一套分支**：三处只要有一处漏了左右或通用码，
    /// "触发键是修饰键"这条路径就会半截生效，排查起来极难。
    /// </summary>
    private static bool IsModifierKey(int vk) => vk switch
    {
        VK.LControl or VK.RControl or 0x11 => true,
        VK.LShift or VK.RShift or 0x10 => true,
        VK.LMenu or VK.RMenu or 0x12 => true,
        VK.LWin or VK.RWin => true,
        _ => false,
    };

    /// <summary>
    /// 这个键码属于哪个修饰位（不是修饰键返回 <see cref="KeyModifiers.None"/>）。
    ///
    /// 只给"原生吞键表"用：触发键是修饰键时要把它那一位并进层内绑定的掩码，
    /// 否则 iphook 在"Alt 按着"这一态下根本不会吞那个键（见
    /// <see cref="SwallowMaskForCombo"/>）。左右专用码与通用码都要认 ——
    /// 触发键配的是 `ralt`、某些驱动却只发 0x12。
    /// </summary>
    private static KeyModifiers KeyModifierOfVk(int vk) => vk switch
    {
        VK.LControl or VK.RControl or 0x11 => KeyModifiers.Ctrl,
        VK.LShift or VK.RShift or 0x10 => KeyModifiers.Shift,
        VK.LMenu or VK.RMenu or 0x12 => KeyModifiers.Alt,
        VK.LWin or VK.RWin => KeyModifiers.Win,
        _ => KeyModifiers.None,
    };

    /// <summary>
    /// 两个键码是否指同一个物理键。
    ///
    /// 修饰键有三种写法：左右专用码（0xA4 / 0xA5）、通用码（0x12）。
    /// 不同键盘 / 驱动 / 远程桌面会话发的并不一致 ——
    /// 触发键配的是 "ralt"（0xA5），某些环境却只发 0x12，
    /// 或者按下发专用码、抬发送通用码。
    ///
    /// 只做**同一修饰键内部**的等价：左 Alt 和右 Alt 仍然互不相等，
    /// 用户想分别绑两个键的需求不受影响。
    /// </summary>
    private static bool SameKey(int a, int b) => a == b || (a, b) switch
    {
        (0x12, 0xA4) or (0xA4, 0x12) => true,       // Alt   ↔ 左 Alt
        (0x12, 0xA5) or (0xA5, 0x12) => true,       // Alt   ↔ 右 Alt
        (0x11, 0xA2) or (0xA2, 0x11) => true,       // Ctrl  ↔ 左 Ctrl
        (0x11, 0xA3) or (0xA3, 0x11) => true,       // Ctrl  ↔ 右 Ctrl
        (0x10, 0xA0) or (0xA0, 0x10) => true,       // Shift ↔ 左 Shift
        (0x10, 0xA1) or (0xA1, 0x10) => true,       // Shift ↔ 右 Shift
        _ => false,
    };





    private bool IsTrigger(AppSettings s, int vk)
    {
        _triggerEvals++;                       // F09 接线探针（只钩子线程/自检单线程写，不 Interlocked）
        var matches = TriggerMatchList(s);
        for (int i = 0; i < matches.Count; i++)
            if (matches[i].Matches(vk)) return true;
        return false;
    }

    /// <summary>找出这个 VK 对应的触发键配置（组合键也认）。</summary>
    private static TriggerKey? FindTrigger(AppSettings s, int vk)
        => s.Triggers.FirstOrDefault(t =>
            t.Enabled && ParseTrigger(t.Key) is { } m && m.Matches(vk));

    private void OnTriggerDown(AppSettings s, int vk, bool wasPhysicallyDown)
    {
        /* 自动重复：按住触发键时系统会反复发 down。
         *
         * 这里必须先把这个键的修饰键状态清掉 —— 触发键若是右 Alt / 右 Ctrl，
         * 重复的 down 会把 `_laltDown` 又置成 true（上面虽然拦了一道，
         * 但状态可能被其它路径写脏，这里再兜一次底），
         * 层内绑定就会被拼成 caps_lalt_xxx 而永远查不到。
         *
         * ⚠ 但"按住"这个判断本身可能是假的：上一次的抬起事件如果丢了，
         * `_triggerHeld` 会卡在 true，于是**这一次真实的按下被当成自动重复
         * 直接吞掉** —— 用户感受到的就是"触发键偶尔按一下没反应"。
         * 所以先拿物理状态核对：这个键现在其实没被按住 → 按全新按下处理。 */
        long nowTick = Environment.TickCount64;

        if (_triggerHeld)
        {
            /* 区分"系统自动重复"和"用户重新按下"。
             *
             * 主判据改为**物理按下状态**：钩子已经看到过这个键的 down、
             * 还没看到 up（wasPhysicallyDown == true），那它就是按住不放
             * 产生的重复 down，与键盘重复速率无关。
             *
             * 旧实现只看"两次 down 间隔 < 100ms"：Windows 的首次重复延迟
             * 默认 250~500ms 且可调，用户把重复速率调慢后，第二次起的 down
             * 全部落在 100ms 之外，被误判成"重新按下"→ 复位 → 重新进层，
             * 表现就是"层反复被踢掉、停不在目标层"。
             *
             * 兜底：极少数环境里 up 事件会丢，物理状态还残留；但 100ms 内
             * 不可能有人真的"松开再按下"，这种情况仍按重复处理。 */
            bool isAutoRepeat = wasPhysicallyDown
                                || (_lastTriggerDownTick != 0
                                    && nowTick - _lastTriggerDownTick < 100);

            if (isAutoRepeat)
            {
                _lastTriggerDownTick = nowTick;
                ClearModifierFlag(vk);
                return;      // 真的自动重复
            }

            CoreLog.Info($"触发键 0x{_activeTriggerVk:X2} 重新按下（上次会话没有正常结束），复位后重新开始");
            ResetTriggerState("触发键重新按下");
        }

        _lastTriggerDownTick = nowTick;

        /* ⚠ 先确定是哪个触发键，**再**清零修饰键状态。
         *
         * 组合键触发（Ctrl+Shift+K）依赖"当前按住哪些修饰键"来判断，
         * 一旦先清零就永远匹配不上 —— 组合触发键会彻底失效。 */
        var trigger = FindTrigger(s, vk);

        _triggerHeld = true;
        _triggerDownTime = DateTime.Now;
        RequestFastHoldTick();
        _usedCombo = false;
        _usedOtherKey = false;
        _tapHandled = false;

        /* 只清**自己**的修饰键标记，不能把五个全清。
         *
         * 早先这里是 `_laltDown = _lwinDown = ... = false` ——
         * 用户先按住 Shift 再按触发键时，Shift 明明还按着，
         * 却被这一行抹掉了，层内的 caps_shift_xxx 绑定全部查不到。
         * 而 Shift 的 down 早就放行给了系统，用户以为自己在按 Shift。 */
        ClearModifierFlag(vk);

        _swallowedDown.Clear();          // 上一次会话的"重复判定"作废
        /* _swallowedUp 不能整体清：它是"按下被吞、抬起还没来"的欠账。
         * 清掉之后，这些键的 up 会漏给前台（见 OnKeyEvent 第 3 步）。
         * 只在异常堆积（up 真的丢了）时兜底。 */
        if (_swallowedUp.Count > MaxPendingUps) _swallowedUp.Clear();

        _activeTriggerVk = vk;
        _activeTrigger = trigger;
        _activeLayer = trigger?.LayerId ?? 1;
        /* Wave L-9：记下本次会话开始时 Raw 物理事件的序号基线。
         * Raw 之后看到这颗键的抬起（抬起序号 > 基线）而钩子没送到抬起时，
         * ReconcileTriggerWithPhysical 就靠它把残留会话复位。 */
        _triggerSessionSeq = PhysicalKeys?.Sequence ?? -1;

        // 自检模式：立刻进层，不等真实时间流逝
        if (EnterLayerImmediatelyForTest && !SimulateShortPressForTest)
            OnHoldThresholdReached();
        else
            _layerActive = false;

        TriggerHeldChanged?.Invoke(true);
    }

    private void OnTriggerUp(AppSettings s, int vk)
    {
        /* 先清掉自己的修饰键标记：触发键是修饰键时（右 Alt / 右 Ctrl），
         * 抬起绝不能被当成"释放了一个层内修饰键"。 */
        ClearModifierFlag(vk);

        // 允许"按下 0xA5、抬起 0x12"这种混发（见 SameKey）
        if (!_triggerHeld || !SameKey(vk, _activeTriggerVk)) return;

        /* ---- 松手前补做最后一次长按判定 ----
         *
         * 长按判定有两路：钩子在每个按键事件上比对时间戳（主判据）、
         * 界面线程每 20ms 轮询（纯按住时的兜底）。但"按住之后一个键都不按"
         * 的时候只有计时器在跑，界面一忙它就晚到 —— 于是明明按满了阈值，
         * 松手这一刻 _layerActive 仍是 false，被当成短按补发一次原键
         * （用户看到"切完层松手，焦点又跳一下"）。
         *
         * 在清掉 _triggerHeld **之前**补判一次：按满阈值就一定算长按，
         * 该吞的键一个都不会漏出去；也不会出现"长按了却什么都没发生"。
         */
        int holdLimit = _activeTrigger?.HoldMs ?? 200;
        if (!_layerActive &&
            (DateTime.Now - _triggerDownTime).TotalMilliseconds >= holdLimit)
        {
            OnHoldThresholdReached();      // 置 _layerActive / _tapHandled
        }

        _triggerHeld = false;

        var trigger = _activeTrigger;

        /* 这一按算不算"干净短按"。
         *
         * 判据就是"有没有真的进层"：进过层（_layerActive）或已按长按处理过
         * （_tapHandled）就绝不补发；只有从头到尾没进层，才把原键补发出去。
         *
         * 于是"短按发 Tab、长按一个 Tab 都不发"是**同一条判定**推出来的结果，
         * 不需要再额外拿时长去猜 —— 时长只用来决定"进不进层"。 */
        bool cleanTap = !_usedCombo && !_usedOtherKey && !_layerActive;

        // 未进层的干净抬起 = 短按
        if (cleanTap && !_tapHandled && trigger != null)
        {
            /* 短按：**补发一次真实的按下+抬起**，让原功能生效。
             *
             * 因为整个按住过程都被我们吞掉了（见 OnKeyEvent 的注释），
             * 系统完全没收到这个键，所以这里必须自己补一次。
             *
             * 特殊处理「短按动作」：若用户把短按行为改成了别的动作
             * （比如改成 Esc、打开 Qbar），那就执行那个动作，不补发原键；
             * 若短按行为是"切换大小写"（默认），补发真实 CapsLock 即可 ——
             * 效果完全一致，但系统的大写状态是真实翻转的，
             * 不像自己合成按键那样可能与实际状态脱节。
             */
            string tapAction = trigger.TapAction ?? "";

            /* 双击判定必须在"补发原键"之前。
             *
             * 早先的写法把双击判定放在补发分支里面，导致默认配置
             * （TapAction = toggleCapsLock，会走补发原键那条路）时
             * **永远进不到双击分支** —— 双击打开 Qbar 因此失效。 */
            bool doubleTap = !string.IsNullOrEmpty(trigger.DoubleTapAction)
                             && _hasLastTap
                             && (DateTime.Now - _lastTapTime).TotalMilliseconds < DoubleTapWindowMs
                             && (DateTime.Now - _triggerDownTime).TotalMilliseconds < DoubleTapWindowMs;

            if (doubleTap)
            {
                /* 第一次短按如果补发过 CapsLock，真实的大写状态已经被翻转了一次。
                 * 双击动作（典型是打开 Qbar）执行前先补一次，把状态还原；
                 * 否则用户双击唤出面板时，输入法/键盘已经处于大写。 */
                bool undoFirstTapCaps = _lastTapReplayed && vk == 0x14;
                _hasLastTap = false;            // 双击只算一次，避免三连击继续触发
                _lastTapReplayed = false;
                string dt = trigger.DoubleTapAction;
                if (undoFirstTapCaps)
                {
                    _queue.Post(() =>
                    {
                        InputSender.Tap(0x14);
                        RunTapAction(dt);
                    });
                }
                else
                {
                    _queue.Post(() => RunTapAction(dt));
                }
            }
            else
            {
                _lastTapTime = DateTime.Now;
                _hasLastTap = true;
                _lastTapReplayed = false;

                /* 短按行为的判定。
                 *
                 * 新增 "keepKey" = **保留按键原功能**（显式选项）。
                 * 以前只有 toggleCapsLock / 空 / doNothing 才走补发原键那条路，
                 * 用户把 F5、问号这类键设成触发键时，短按就不知道该干嘛了
                 * （默认值还是 toggleCapsLock，跟那些键完全不搭）。
                 * 现在「触发键与层」页可以直接选"按键原功能"，
                 * 语义明确：短按 = 当这个键没被改造过一样用。 */
                if (tapAction is "toggleCapsLock" or "" or "doNothing" or "keepKey")
                {
                    _lastTapReplayed = true;

                    /* 补发原键：对 CapsLock 是翻转大写，对 F5 是打开刷新，
                     * 对问号是正常输入 "?" —— 系统状态是真实产生的。 */
                    int vkToSend = vk;
                    _queue.Post(() =>
                    {
                        /* 只挡"层已经生效"这一种情况 —— 那是唯一会让原键
                         * 从层里漏出去的时刻。
                         *
                         * 不能挡 _triggerHeld：用户快速连按两下时，第二次按下
                         * 会把第一次的补发一起吞掉，表现为"按了没反应"。
                         * 补发属于**已经结束的那一次**按键，与新的按住无关。 */
                        if (_layerActive)
                        {
                            _lastTapReplayed = false;
                            return;
                        }
                        TapReplayCountForTest++;
                        InputSender.Tap(vkToSend);
                    });
                }
                else
                {
                    string ta = tapAction;
                    _queue.Post(() => RunTapAction(ta));
                }
            }
        }

        _layerActive = false;
        _activeTriggerVk = -1;
        _triggerSessionSeq = -1;
        _activeTrigger = null;
        _activeLayer = -1;
        /* 只清"重复判定"表。欠着的抬起继续留在 _swallowedUp 里，
         * 等它自己的 up 到达时由 OnKeyEvent 第 3 步吞掉 ——
         * 否则"先松触发键、后松层内键"就会漏一个孤儿 keyup 给前台。 */
        _swallowedDown.Clear();
        if (_swallowedUp.Count > MaxPendingUps) _swallowedUp.Clear();
        /* 子层状态跟着触发键一起退出：否则松开触发键后 ActiveSubLayer
         * 还停在 "tab"，界面会显示一个不存在的子层。 */
        if (!string.IsNullOrEmpty(_subLayerKeyDown))
        {
            _subLayerKeyDown = "";
            SubLayerChanged?.Invoke("");
        }
        ClearContinuousRepeat();      // 层都没了，连续调节当然要停
        TriggerHeldChanged?.Invoke(false);
    }

    /// <summary>
    /// 长按判定：由 UI 线程的计时器调用（钩子回调里不能做定时）。
    /// 超过阈值就进入层模式，并触发一次短按动作（因为用户没松手，
    /// 不会再有机会走"抬起时短按"分支）。
    /// </summary>
    private void OnHoldThresholdReached()
    {
        if (!_triggerHeld || _layerActive) return;
        _layerActive = true;
        _tapHandled = true;      // 已经算长按，抬起时不再补发原功能

        /* ⚠ 这里**不能**执行短按动作。
         *
         * 早先的实现除了切层，还顺手跑了一次 TapAction（切换大小写）——
         * 结果就是"每次长按进层，大写状态都被莫名翻一次"。
         * 长按的语义就是"这个键变成功能键前缀"，它本身什么都不该做。 */
    }

    /// <summary>执行短按动作。统一走动作表，便于在按键映射界面里改。</summary>
    private void RunTapAction(string action)
    {
        try
        {
            if (!string.IsNullOrEmpty(action) && action != "doNothing")
                LogAction(action, "");
            _invoke(action, "");
        }
        catch (Exception ex) { CoreLog.Error("短按动作失败", ex); }
    }

    /// <summary>层模式下按下某个键。返回 true 表示吞掉。</summary>
    /// <summary>
    /// 叠加层：前台命中"按应用启用"的规则时，先查这一层有没有绑定。
    ///
    /// 与触发键的层的**根本区别**：这里不接管未绑定的键。
    /// 触发层的语义是"键盘交给这一层"，而叠加层是"在原有键盘上多几个快捷键"——
    /// 否则在 IDE 里打字会被整片吞掉。
    /// </summary>
    private bool TryRunAppLayerBinding(AppSettings s, int vk)
    {
        int layer = _appLayerId;
        if (layer <= 0) return false;

        // 系统自动重复：已经执行过，吞掉但不再触发
        if (_swallowedDown.ContainsKey(vk)) return true;

        string? keyName = KeyName.NameOf(vk);
        if (keyName == null) return false;

        var mods = KeyModifiers.None;
        if (_laltDown) mods |= KeyModifiers.Alt;
        if (_lwinDown || _rwinDown) mods |= KeyModifiers.Win;
        if (_ctrlDown) mods |= KeyModifiers.Ctrl;
        if (_shiftDown) mods |= KeyModifiers.Shift;

        var binding = FindInLayer(s, layer, KeyName.BuildComboEx(mods, keyName));
        if (binding == null || !binding.IsBound) return false;   // 没绑 → 直通

        string action = binding.Action;
        string arg = binding.Arg;

        _swallowedDown.TryAdd(vk, 0);
        _swallowedUp.TryAdd(vk, 0);

        _queue.Post(() =>
        {
            try
            {
                _invoke(action, arg);
                ActionTriggered?.Invoke(action);
            }
            catch (Exception ex) { CoreLog.Error($"动作 {action} 执行失败", ex); }
        });
        return true;
    }



    /// <summary>
    /// 文本片段：把这次按键折算成**文本事件**喂给缓冲，命中就展开。
    ///
    /// 与旧实现的三处关键差别（都是为了"打错 → 退格改对 → 仍然能触发"）：
    ///   · 退格/删除让缓冲**回退**，不再清空；
    ///   · 方向键只移动插入符，不清缓冲；
    ///   · 认不出、或不被前台收到的编辑只把缓冲标成"不可信"，内容留着，
    ///     等下一次 token 边界回读控件真实文本来重新对齐。
    ///
    /// 保守的那条底线没变：被引擎吞掉的键（触发键/手势/替换层/改键/层内）
    /// 仍然不参与拼接 —— 只是从"清空"改成了"标记不可信"。
    /// </summary>
    /// <param name="spaceSwallowedByTable">
    /// **这一颗空格在 C# 看到它之前**就已经被原生吞键表吞掉了（见 HotkeyEngine.SpaceArm.cs）。
    ///
    /// 为什么必须由调用方传进来、不能在这里读 <c>_snippetSpaceArmed</c>：
    /// 原生泵拿到的事件是**已经发生完**的（Rust 侧先查表吞/放，再入队给 C#），
    /// 而这个函数里会做一些可能 disarm 的事（换焦点会清缓冲并撤掉预装）。
    /// 用"此刻的 armed"去判"刚才那一下吞没吞"，正好会在换窗口那一次判错，
    /// 于是那颗空格被吞掉却没人补发 —— 用户打不出空格。
    /// </param>
    /// <returns>true = 这次按键已被片段展开消费，调用方应吞掉它。</returns>
    private bool ObserveSnippet(AppSettings s, int vk, bool spaceSwallowedByTable)
    {
        /* ⓿ 弹出层正在自己展开（Qbar 的就地替换，见 <see cref="SnippetScope"/>）：
         * 引擎这条链**整条让开**。
         *
         * 这一格必须在所有判断之前 —— 包括"有没有配别名"那一段。原因有两条：
         *   ① 用户一条别名都没配时也要能走到这里：Qbar 打开期间我们照样要把
         *      可能残留的预装吞空格撤掉、把缓冲清干净，否则关了面板之后
         *      第一次按空格还在替一条早就不该管的触发词挨刀；
         *   ② 它只关"片段"这一件事。触发键、层、改键、手势在本函数之外，
         *      一个都不受影响 —— 用户在 Qbar 里照样能用全套快捷键。
         *
         * 为什么每次按键都 disarm 而不只在进入接管态时做一次：armed 是"下一颗空格归我"，
         * 而 Qbar 里用户随时可能按空格。这里多做一次幂等调用（本来就已撤掉时直接返回），
         * 换来"绝不可能出现'空格被原生层吞掉却没进 TextBox'"—— 那会让就地展开彻底失效，
         * 因为 TextChanged 永远等不到那颗空格。 */
        if (SnippetScope.ExpandedByPopup)
        {
            _snippetBuffer.Reset();
            DisarmSnippetSpace("片段展开由弹出层接管（Qbar 就地替换）");
            return false;
        }

        /* ① 一条别名都没配：立刻返回。
         *
         * 这一段在**每个按键**上都会跑，是"打字不涩"的前提：
         * 不读控件文本、不分配、不问设备。 */
        var all = s.Global.Snippets;
        if (all == null || all.Count == 0)
        {
            _snippetBuffer.Reset();
            DisarmSnippetSpace("没有任何别名配置");
            return false;
        }

        /* ② 前缀过滤。前缀可以配好几个（`;` `/` `、` 都行），比较时全角/半角等价
         * —— 触发词按屏上字符写，缓冲区按物理键记，折叠之后才对得上。 */
        var opt = s.Hotstring ?? new HotstringOptions();
        var prefixes = opt.EffectivePrefixes;
        var list = prefixes.Count == 0
            ? all
            : all.Where(x => SnippetMatcher.StartsWithAnyPrefix(x.Trigger, prefixes)).ToList();

        if (list.Count == 0)
        {
            _snippetBuffer.Reset();
            DisarmSnippetSpace("没有符合前缀的别名");
            return false;
        }

        /* 换控件就把缓冲清干净：上一个输入框的尾巴不能拼到这一框的触发词前面。
         * 见 _snippetFocusHwnd 的说明 —— 这也是"第一次打不生效"的另一半原因。 */
        NoteSnippetFocus();

        /* 记下"输入法刚提交过"的时刻，供下面的组字判定用。 */
        if (vk == 0xE5) _snippetImeTick = Environment.TickCount64;

        if (SnippetDebugOn)
        {
            /* pid + scope 两个字段是 2026-12-11 加的：钩子在宿主进程里时
             * 同一条日志会由**两个进程**写进同一个 app.log，不给 pid 就分不清
             * "是谁展开的"；而 scope 直接说明那一刻闸门是开是关 ——
             * 现场排查"贴了两遍"全靠这两个字段指向。
             * （`pid` 取一次就够：Environment.ProcessId 是缓存的。） */
            CoreLog.Info($"[片段DBG] pid={Environment.ProcessId} vk=0x{vk:X2} mods={SnippetModsText()} " +
                         $"buf=[{_snippetBuffer.Snapshot()}] trusted={_snippetBuffer.Trusted} " +
                         $"cand={list.Count} fg={ForegroundProcess ?? "-"} composing={ImeHasCompositionString()} " +
                         $"scope={(SnippetScope.ExpandedByPopup ? 1 : 0)}");
        }

        /* ③ 输入法组字保护（新增）。
         *
         * 组字状态下的退格删的是**拼音**，屏幕上少掉的是一个字母、而不是一个汉字，
         * 把它当成"删掉屏幕上的一个字"会让缓冲和屏幕立刻错位（甚至删掉触发词的一部分）。
         * 这种情况退格原样交给输入法，缓冲只标记不可信，等提交后再回读对齐。 */
        if (vk is 0x08 or 0x2E && IsImeComposing(vk))
        {
            _snippetBuffer.MarkUntrusted();
            DisarmSnippetSpace("组字中的编辑键（缓冲已不可信）");
            return false;
        }

        /* 回读之前的物理缓冲快照。
         *
         * 中文输入法把字母收进组字串时，控件里只有前缀那一个字（`；`），
         * 而 ④ 的回读是"权威"的、会把缓冲冲成 `；` —— 之后 ⑤ 自然匹配不到任何触发词。
         * 这份快照是"用户确实打了 ;lsdv"的唯一证据，命中时按"被输入法吞了"处理。 */
        string physicalBeforeMirror = vk == 0x20 ? _snippetBuffer.Snapshot() : "";

        /* ---- ④ 镜像回读（权威判据） ----
         *
         * 输入法组字对键盘钩子是隐形的：钩子只看得到物理键（拼音字母），
         * 「中文」这两个字要等输入法提交才落进编辑框。所以配置里存在非 ASCII
         * 触发词时，在"文字已经落进控件"的那几个键上（空格 / 回车 / 输入法提交
         * 0xE5）把焦点控件的尾巴读回来，用真实文本匹配。
         *
         * 现在这条路径放宽到四种情况（见 ShouldReadMirror）：缓冲不可信、
         * 刚被清空过、有中文触发词、以及「用控件文本校验」开着且缓冲非空。
         * 放宽的意义是**纠错**：缓冲到底对不对，只有控件里的字说了算。
         *
         * 读不到（自绘控件、权限更高的窗口）就维持原状，走原来的精确匹配 ——
         * 不能因为某个程序不响应 WM_GETTEXT 就把打字卡住。 */
        bool mirrorReplacedBuffer = false;
        if (vk is 0x20 or 0x0D or 0xE5 && ShouldReadMirror(list, opt))
        {
            /* 每个 token 边界最多读一次：同一个缓冲状态重复读只是白等 40ms 超时。 */
            int genBefore = _snippetBuffer.Generation;
            if (_mirrorLatchGen != genBefore)
            {
                _mirrorLatchGen = genBefore;
                TextMirrorReadsForTest++;
                if (TextMirror.TryReadTail(SnippetMatcher.MaxBuffer, out string mirror) && mirror.Length > 0)
                {
                    string prior = _snippetBuffer.Snapshot();
                    ApplyMirror(list, SnippetMatcher.Trim(mirror));
                    /* 这次回读**真的换了缓冲内容**吗？
                     *
                     * ⑥（回车 / 输入法提交）要用这一位：TSF 程序里 IMM32 拿不到组字串，
                     * 老判据会以为"这不是组字提交"而把缓冲清掉 —— 可上一行刚刚
                     * 从控件里读到了**被提交的那串字**，清了就等于把唯一正确的证据扔掉。
                     * 用"内容变了"而不是"读到东西了"当证据：读到同一段文本说明
                     * 控件里本来就是这个，不能证明刚才那颗回车提交了什么。 */
                    mirrorReplacedBuffer = !string.Equals(prior, _snippetBuffer.Snapshot(), StringComparison.Ordinal);
                    /* 回读是**权威**的：缓冲被换成控件里的真实文本之后，
                     * "下一颗空格要不要预装吞掉"必须按新内容重算 —— 否则会出现
                     * "arm 是按旧缓冲装的、展开判定却按新缓冲命中"的错位。 */
                    RefreshSnippetSpaceArming(s, list, opt);
                }
            }
        }

        /* ⑤ 空格触发：打完触发词**再按空格**才替换（默认）。 */
        if (opt.ExpandOnSpace && vk == 0x20)
        {
            /* ★ 2026-12-03（v2）：这一颗空格**已经**被原生吞键表处置过了（见 SpaceArm）。
             * 下面所有分支都要回答同一个问题："既然它没落屏，我该展开、还是把它还回去"。 */
            bool spaceSwallowed = spaceSwallowedByTable;

            var ready = SnippetMatcher.MatchSpan(list, _snippetBuffer.Snapshot(), ForegroundProcess);
            if (SnippetDebugOn)
            {
                CoreLog.Info($"[片段DBG] 空格判定：buf=[{_snippetBuffer.Snapshot()}] trusted={_snippetBuffer.Trusted} " +
                             $"命中={(ready == null ? "null" : ready.Value.Snippet.Trigger)} " +
                             $"删除数={(ready == null ? -1 : ready.Value.ConsumedLength)} armed={spaceSwallowed}");
            }
            bool fromImeComposition = false;
            if (ready == null && physicalBeforeMirror.Length > 0)
            {
                /* 回读把缓冲冲掉了：再拿回读之前的物理缓冲判一次。
                 * 命中就说明"字母确实打了、但没落进控件"= 被输入法吃进组字串。 */
                ready = SnippetMatcher.MatchSpan(list, physicalBeforeMirror, ForegroundProcess);
                if (ready != null)
                {
                    fromImeComposition = true;
                    if (SnippetDebugOn)
                        CoreLog.Info($"[片段DBG] 回读冲掉了缓冲，用回读前的物理缓冲命中 {ready.Value.Snippet.Trigger}");
                }
            }

            if (ready == null)
            {
                /* ★ 2026-12-03（v2）：armed 却没用上，那颗空格**必须还回去**。
                 *
                 * 具体补发在 `OnKeyEventCore` 的外框里做（"返回 false ⇒ 没认领 ⇒ 补一颗"），
                 * 不在这里做 —— 补发点只允许有一个，散在各处就一定会漏掉某条早退路径，
                 * 而漏掉的表现是"空格失灵"。这里只负责把预装撤掉。 */
                DisarmSnippetSpace("预装后按了空格，但缓冲区没有命中");

                /* 空格是硬边界：这句话到此为止，下一个 token 从零开始。
                 * 以前这里只是清空，现在同样是清空 —— 但清空之后
                 * 下次判定会先回读控件文本，所以"屏幕上有、缓冲里没有"也不会漏。 */
                _snippetBuffer.Reset();
                return false;               // 没命中 → 空格照常输入（外框会补发）
            }

            /* ★ 2026-11-30：纯 ASCII 触发词的"退路"放在下面 give-up 分支里（不在这里提前劫持）。
             *
             * 为什么要退路：用户报「通过全角符号、在输入法里输入符号、然后按空格触发别名」
             * 这个功能没了。查 git：v1.5.8.1 的空格分支只有三行（命中就回删+打内容，没有组字判定）；
             * v1.6 加了组字判定，其中一个"组字处理不了就放弃"的出口是**唯一一个
             * 命中了却什么都不做**的分支 —— 中文输入法下最常见，用户看到的就是"功能没了"。
             *
             * ⚠ 但也不能像 v1.7.33 那样把所有 ASCII 触发词**整体**绕回老路（现场 2026-11-30 13:04：
             * 记事本里打 `；ipdv` + 空格，老路发 5 个退格全被输入法吃掉（删的是拼音），
             * 屏幕上那个全角 `；` 还在，展开的内容反而落进了组字串 —— 前=[；] 后=[；]，正文一个字都没上）。
             * 所以：**能取消组字就走精确路径**（取消组字 + 只回删前缀），
             * 只有在"连组字都处理不了"时才退回老路。
             */

            /* 输入法正在组字（中文/拼音模式）：触发词的字母还在输入法里，
             * 屏幕上只有前缀那一个字。交给展开逻辑"取消组字、只删 1 个字"，
             * 否则会按触发词长度去删正文，看起来就是"别名坏了"。
             *
             * 判据要**认得出这条触发词**：只要"有组字串"就算组字，会把用户正在打的
             * 别的拼音一起取消掉。所以看组字串里是不是正在拼这个触发词的字母。 */
            string composition = ImeCompositionText();
            bool composing = fromImeComposition
                             || CompositionCarriesTrigger(composition, ready.Value.Snippet)
                             || SnippetLooksSwallowedByIme(ready.Value.Snippet);

            /* ★ 2026-12-03（v2）：命中但**没有预装**（armed 缺失），在原生模式下意味着
             * 那颗空格已经落到前台了。这不是常态 —— arm 与这里的判定用的是同一个判据
             * （`SnippetMatcher.MatchSpan`），而且 arm 在每个字符/退格/回读之后都会重算。
             * 可能是：设置刚被重载、预装下发失败、或者命中来自回读文本而物理缓冲没命中。
             *
             * 这时**照旧展开**（用户要的是内容），但删除数仍然只到 consumedLength ——
             * 屏幕末尾可能留下一个空格。留一条 Warn 让现场可查，
             * 绝不为了抹掉那个空格去多删一个字符（那正是上一版的错）。 */
            if (!spaceSwallowed && !SwallowEffective)
            {
                CoreLog.Warn($"[片段] 命中 {ready.Value.Snippet.Trigger} 但空格没有预装（原生模式）—— " +
                             $"这次展开后可能留下一个空格；删除数仍按 consumed={ready.Value.ConsumedLength}（不多删正文）");
            }

            /* 预装的使命到此结束：命中就展开，下一颗空格重新从零判断。 */
            DisarmSnippetSpace("预装后按了空格且命中，交给展开");

            if (composing && !CanHandleImeComposition())
            {
                /* 读不到控件文本、也没有 IMM 上下文：精确路径（取消组字 + 只回删前缀）
                 * 走不了，也**绝不能**退回去发 Esc —— 微信 / QQ 用 Esc 关当前对话窗口。
                 *
                 * 这时候看触发词的形状决定退路（v1.7.33 只在这里退，不提前劫持）：
                 *   · 纯 ASCII 触发词（`;mail` / `；mail`）：退回 v1.5.8.1 的
                 *     "按触发词长度回删 + 打内容"。键盘字符一个退格吃一个，
                 *     删够长度之后屏幕上是干净的 —— 比"什么都不做"强；
                 *   · 含汉字：屏幕上几个字和敲了几个键对不上，删多少都是猜的，
                 *     保持原来的放弃（不吞空格，让输入法照常提交）。 */
                TraceSnippetGiveUp(ready.Value.Snippet, composition);

                if (SnippetMatcher.IsAsciiOnly(ready.Value.Snippet.Trigger))
                {
                    if (SnippetDebugOn)
                        CoreLog.Info($"[片段DBG] 组字处理不了 + ASCII 触发词（{ready.Value.Snippet.Trigger}）" +
                                     $"→ 退回 v1.5.8.1：回删 {ready.Value.ConsumedLength} 再打内容");
                    _snippetBuffer.Reset();
                    ExpandSnippet(ready.Value, spaceSwallowedByTable: spaceSwallowed);   // composing=false，与 v1.5.8.1 一致
                    return true;                      // 吞掉这次空格（原生模式下由预装表执行）
                }

                if (SnippetDebugOn)
                    CoreLog.Info($"[片段DBG] 组字且无可用手段（{ForegroundProcess ?? "-"}）→ 放弃展开");
                _snippetBuffer.Reset();

                /* 放弃展开 = 这一颗空格我们不要了：返回 false，外框会把它补发给前台
                 * （输入法因此仍能收到那一下提交，用户的组字串不会挂在半空）。 */
                return false;
            }

            if (SnippetDebugOn && composing)
                CoreLog.Info($"[片段DBG] 空格命中且组字串=[{composition}] → 取消组字（IMM32）后展开");
            ExpandSnippet(ready.Value, composing, composition.Length, spaceSwallowedByTable: spaceSwallowed);
            return true;                    // 通知调用方把这次空格吞掉
        }

        /* ⑥ 其它终止符（回车 / 输入法提交）：只标一个 token 边界，不写缓冲。
         *
         * 这里**不展开** —— 改造前的结论就是"只有可打印字符和（空格模式下的）
         * 空格会触发"，保持不变。挂起中的展开会因为没有新字符而由计时器收尾，
         * 或者因为这里复位了缓冲而作废（两种结果都与改造前一致）。
         *
         * ★ 2026-11-24：组字中的回车**不再清空缓冲**。
         *
         * 中文输入法下打 `;mail`：物理键全都进了缓冲（`;mail`），但屏幕上什么都
         * 没有 —— 那几个字符还在输入法的组字串里。按回车把它们提交上屏之后，
         * 屏幕上才**第一次**真的出现 `;mail`。
         * 以前这里无条件 `Reset()`：缓冲一空，用户接着按空格时
         * `SnippetMatcher.MatchSpan` 拿到的是空串，永远命中不了 ——
         * 用户报的"输入法里打完按回车，再按空格也应该能触发别名"就是这条。
         *
         * 判据是"此刻还有没有组字串"：钩子先于输入法拿到按键，所以提交组字的
         * 那一下回车仍能读到组字串；普通换行时读不到，照旧清空。
         * 缓冲里的内容和上屏后的文本是同一个（全角/半角由 SnippetMatcher.Fold
         * 归一），所以展开时按触发词长度回删也对得上。
         *
         * ★ 2026-12-04（T5-3）：判据从"只看 IMM 组字串"扩成三条，见
         * <see cref="SnippetBufferSurvivesTerminator"/>。原判据在 TSF 程序里恒为
         * "没在组字"（`ImmGetContext` 拿不到上下文 → 空串），于是「输入法里打完
         * 触发词 → 回车提交 → 按空格」这条最常见的操作**每次都在这里丢掉缓冲**：
         * ④ 刚从控件里读到的、被提交上屏的触发词被这一行 Reset 掉，之后空格
         * 拿空串去匹配，永远不展开。用户报的「全角触发符 + 输入法打 ipdv 不展开」
         * 有一半就落在这一格。 */
        if (vk is 0x20 or 0x0D or 0xE5)
        {
            _snippetBuffer.Apply(TextEventKind.Terminator);

            bool imeCommit = SnippetBufferSurvivesTerminator(vk, ImeCompositionText().Length, mirrorReplacedBuffer);
            if (!imeCommit) _snippetBuffer.Reset();
            else if (SnippetDebugOn)
                CoreLog.Info("[片段DBG] 组字中的回车 = 提交上屏，保留缓冲（之后按空格仍可展开）");

            return false;
        }

        /* ⑦ 编辑键：删就真的删，移就只移 —— 都不清空缓冲。 */
        if (vk == 0x08)
        {
            _snippetBuffer.Apply(TextEventKind.DeleteBack);
            /* 退格会改变尾部 → "下一颗空格要不要预装吞掉"必须跟着变（见 SpaceArm）。 */
            RefreshSnippetSpaceArming(s, list, opt);
            return false;
        }
        if (vk == 0x2E)
        {
            _snippetBuffer.Apply(TextEventKind.DeleteForward);
            RefreshSnippetSpaceArming(s, list, opt);
            return false;
        }

        switch (vk)
        {
            case 0x25: _snippetBuffer.Apply(TextEventKind.CaretLeft); return false;
            case 0x27: _snippetBuffer.Apply(TextEventKind.CaretRight); return false;
            case 0x24: _snippetBuffer.Apply(TextEventKind.CaretHome); return false;
            case 0x23: _snippetBuffer.Apply(TextEventKind.CaretEnd); return false;
        }

        /* ⑧ 可打印字符。 */
        char? ch = AsciiCharOf(vk, _shiftDown);
        if (ch == null)
        {
            /* 认不出的键（Esc / Tab / 上下方向键 / 功能键 / 非 US 布局字符）：
             * 缓冲可能已经对不上屏幕，但**不清空** —— 下次 token 边界回读校对。
             * 这一条正是"删到空、再退格、再打对"能命中的原因。 */
            _snippetBuffer.MarkUntrusted();
            return false;
        }

        _snippetBuffer.Apply(TextEventKind.Insert, ch.Value);

        /* ★ 2026-12-03（v2）：每打进一个可打印字符就重算"下一颗空格要不要预装吞掉"。
         *
         * 这是新机制的核心：不再猜"那颗空格上不上屏"，而是让它在原生层**根本不落屏**
         * （见 HotkeyEngine.SpaceArm.cs）。命中的那一刻就是 arm 的时刻 ——
         * 用户在 `;ipdv` 之后按空格，那一下在 C# 看到事件之前就已经被吞了。 */
        RefreshSnippetSpaceArming(s, list, opt);

        /* ⚠ 这里**不碰**用户的输入语言。
         *
         * 曾经在这里"前缀一出现就把输入语言切到英文"，想让后面的字母老老实实落进控件
         * （中文输入法会把它们收进组字串）。代价是软件替用户换了输入法 ——
         * 用户的原话是「input plus 不应该能够自己换输入法」。
         * 组字那条路本来就有解：展开时先取消组字、只回删前缀那一个字
         * （见 ExpandSnippet 的 composing 分支），不需要动布局。 */

        /* 空格触发模式：命中先攒着，等空格；不在这里展开。 */
        if (opt.ExpandOnSpace) return false;

        var typed = _snippetBuffer.Snapshot();
        var hit = SnippetMatcher.MatchSpan(list, typed, ForegroundProcess);
        if (hit == null) return false;

        /* 有更长的候选（例如配了 ;m 和 ;mail，现在命中 ;m）就先别展开：
         * 等 120ms，用户接着打 'a' 就说明他要的是 ;mail。
         * 没有更长的候选时立刻展开 —— 常规场景保持"打完就变"的手感。 */
        if (SnippetMatcher.HasLongerCandidate(list, typed, ForegroundProcess))
        {
            _snippetPending = hit;
            _snippetPendingAt = DateTime.Now;
            _snippetPendingGen = _snippetBuffer.Generation;
            string pendingComposition = ImeCompositionText();
            _snippetPendingComposing = CompositionCarriesTrigger(pendingComposition, hit.Value.Snippet);
            _snippetPendingCompositionChars = pendingComposition.Length;
            return false;
        }

        string compositionNow = ImeCompositionText();
        ExpandSnippet(hit.Value, CompositionCarriesTrigger(compositionNow, hit.Value.Snippet), compositionNow.Length);
        return false;
    }

    /// <summary>
    /// 把回读到的控件文本落到缓冲上。
    ///
    /// **两种用途，语气完全不同**：
    ///   · 缓冲已经不可信 / 是空的 / 配置里有钩子打不出来的触发词（汉字、假名）
    ///     → 这次读到的就是**权威**，直接覆盖（中文别名只能走这条路，改造前就是这样）；
    ///   · 缓冲可信且非空 → 这次读到的只是**校验**：必须和我们记的尾巴对得上才采纳。
    ///
    /// 为什么校验要"对得上"才采纳：控件的 WM_GETTEXT 并不总是我们以为的那个文本框。
    /// 控制台、终端、部分自绘/富文本控件返回的是一大段与输入行无关的文本 ——
    /// 无条件采纳会把一份**本来是对的**缓冲冲掉，结果是"改造前能展开的别名突然不展开了"。
    /// 对不上就当这次没读到，维持改造前的行为（失败即降级）。
    /// </summary>
    private void ApplyMirror(List<Snippet> list, string mirror)
    {
        /* 窗口标题已经被 TextMirror.TryReadTail 在出口拦掉了（读回标题 = 读不到），
         * 所以走到这里的 mirror 一定是正文。 */

        /* 什么时候"读到的就是真理"：
         *   · 缓冲是空的 —— 没有别的可依据；
         *   · 配置里有**钩子打不出来**的触发词（汉字/假名，见 HasNonAsciiTrigger）——
         *     中文/日文别名只可能出现在控件文本里，拼音字母和屏幕上的汉字根本不是
         *     同一串，只能无条件采纳（改造前就是这样）。
         *
         * ★ 2026-12-04（T5-3）：这一条以前按"原文里有 &gt;0x7F 的字符"判，于是
         * `；ipdv`（全角前缀 + 纯 ASCII 字母）也被算成权威 —— 而中文输入法组字期间
         * 屏幕上只有那个 `；`，字母还在组字串里，物理缓冲一被覆盖就再也匹配不上。
         * 半角 `;ipdv` 走的是下面的后缀校验（`；` 不以 `;ipdv` 结尾 → 校验失败 →
         * 保留物理缓冲），所以只有全角前缀坏。现在两边都按"折叠后"判，行为一致。
         *
         * **注意这里故意不再把"缓冲不可信"算作权威**：以前只要 Trusted=false 就直接覆盖，
         * 而 WM_GETTEXT 在很多程序里返回的根本不是输入行（控制台整屏、Electron 的
         * 顶层窗口、某些自绘控件）—— 一份"不可信但正确"的物理缓冲会被冲成一段无关文本，
         * 于是同一个别名**第一次打不出来、第二次才成功**（第二次 Trusted 已被上一步修好）。
         * 不可信但非空时改走下面的后缀校验：读回来的确实以刚打的字结尾才采纳。 */
        bool authoritative = _snippetBuffer.Length == 0 || HasNonAsciiTrigger(list);
        if (authoritative)
        {
            _snippetBuffer.ReplaceWith(mirror, trusted: true);
            return;
        }

        string typed = _snippetBuffer.Snapshot();
        if (SnippetMatcher.Fold(mirror).EndsWith(SnippetMatcher.Fold(typed), StringComparison.Ordinal))
            _snippetBuffer.ReplaceWith(mirror, trusted: true);
    }

    /// <summary>缓冲空了多久之后就值得回读一次控件文本（毫秒）。</summary>
    private const int MirrorStaleMs = 1500;

    /// <summary>
    /// B5：这次 token 边界该不该回读控件里的真实文本。
    ///
    /// 四条任选其一（顺序即优先级，都是"能读到就一定比猜准"的情形）：
    ///   ① 缓冲已经不可信（发生过建模不了的编辑）；
    ///   ② 缓冲是空的、但刚刚有过编辑（用户可能整段删了重打）；
    ///   ③ 候选里有非 ASCII 触发词 —— 中文别名只能靠控件文本，
    ///      这是改造前就有的行为，必须保留；
    ///   ④ 「用控件文本校验」开着且缓冲非空（新设置，默认开）。
    /// </summary>
    private bool ShouldReadMirror(List<Snippet> list, HotstringOptions opt)
    {
        if (!_snippetBuffer.Trusted) return true;

        if (_snippetBuffer.Length == 0
            && Environment.TickCount64 - _snippetBuffer.LastChangeTick <= MirrorStaleMs) return true;

        if (HasNonAsciiTrigger(list)) return true;

        if (opt.VerifyWithControlText && _snippetBuffer.Length > 0) return true;

        return false;
    }

    /// <summary>现在是不是"输入法正在组字"（B3③ 的判定顺序）。</summary>
    private bool IsImeComposing(int vk)
    {
        if (vk == 0xE5) return true;                  // 这次按键本身就是输入法提交键

        if (ImeHasCompositionString()) return true;    // 输入上下文里确实有组字串

        return Environment.TickCount64 - _snippetImeTick <= 300;   // 刚提交过，退格很可能还在改拼音
    }

    /* 【已删除】_aliasImeHwnd / _aliasImePrevLayout / MaybeSwitchToEnglishForAlias /
     * RestoreAliasImeIfNeeded / RestoreAliasImeAfterExpand。
     *
     * 它们做的事是：别名前缀一出现就把**前台程序的输入语言**切到英文（美国），
     * 展开完或普通空格再切回去。用户的评价是「这是个很严重的 bug」——
     * 软件不该替人换输入法。切换还是异步的，落在打字中途会把输入法打断，
     * 触发词的字母一半进了组字串、一半进了控件，"第一次输入不触发"就是这么来的。
     *
     * 现在这条路整条不存在：组字由 ExpandSnippet 的 composing 分支处理
     * （取消组字 + 只回删前缀），文字注入走 Unicode/剪贴板，都不碰布局。 */

    /// <summary>
    /// 焦点控件变了就把片段缓冲清空（换输入框 = 换一段文本）。
    ///
    /// 为什么必须清：缓冲里记的是"屏幕上这一串字符的尾巴"，它只对**同一个控件**有效。
    /// 用户点了另一个输入框再打别名，尾巴却还是上一个框的最后几个字母 ——
    /// 匹配器看到"字母 + ;mail"，以前会以"不在词边界"为由拒绝，
    /// 于是第一次不展开；用户按下空格（失败）后缓冲被清空，第二遍才成功。
    ///
    /// 拿不到焦点（受保护进程 / 正在切桌面）时**不猜**：保持原样，
    /// 让回读与匹配照旧工作 —— 误清空只损失一次展开，误拼接会连累下一框。
    ///
    /// ★ 2026-11-29：判据从"句柄不同就清"改成"**真的换了一段正文**才清"。
    ///
    /// 为什么改（用户：「别名替换当前有时候会触发不了」）：
    /// hwndFocus **不是**稳定的"正文控件"标识 —— 同一个输入框在不同时刻会被报成
    /// 三个不同的句柄：
    ///   ① Chromium / Electron 系（浏览器正文、微信、各种套壳客户端）里 hwndFocus
    ///      报的本来就是**顶层窗口**（TextMirror.TryReadTail 上面那段注释记的是同一件事），
    ///      而记事本这类原生编辑框报的是子控件；
    ///   ② 输入法组字期间焦点会短暂落到输入法的 UI 窗口（IME / MSCTFIME UI）；
    ///   ③ GetGUIThreadInfo 偶发失败、或 hwndFocus 为 0 时，下面退回顶层窗口。
    /// 以前这三个都算"换了输入框"，于是**一句话打到一半缓冲被清**：触发词只剩后半截，
    /// 空格到达时 `MatchSpan` 匹配不上 —— 用户看到的就是"同一条别名有时候打得出来、
    /// 有时候打不出来"。而且因为没展开，%TEMP%\clp-snippet-last.txt 里一个字都不会留
    /// （那份明文现场只在展开成功后才写），现场只剩"用户说它不灵"。
    ///
    /// 现在只有"不同的顶层窗口"或"同一个窗口下两个不同的子控件"才算换了正文，
    /// 详见 <see cref="ShouldResetSnippetFocus"/>。
    /// </summary>
    private void NoteSnippetFocus()
    {
        IntPtr focus;
        IntPtr root;

        var probe = FocusProbeForTest;
        if (probe != null) (focus, root) = probe();
        else
        {
            focus = ForegroundFocusHandle();
            /* 顶层窗口借 WindowService.RootOf：它已经把"句柄失效就原样返回、
             * 自己就是顶层就返回自己"这两种情况处理掉了，别在这儿再写一份。 */
            root = WindowService.RootOf(focus);
        }

        if (focus == IntPtr.Zero) return;        // 看不出来：保持原样，别猜
        if (IsImeWindow(focus)) return;          // 输入法的组字/候选窗口不属于任何一段正文

        if (ShouldResetSnippetFocus(_snippetFocusHwnd, _snippetFocusRoot, focus, root))
        {
            if (SnippetDebugOn)
                CoreLog.Info($"[片段DBG] 换输入框 {_snippetFocusHwnd}(顶层 {_snippetFocusRoot}) " +
                             $"→ {focus}(顶层 {root})，清空片段缓冲");
            _snippetBuffer.Reset();

            /* ★ 2026-12-03（v2）：换控件 = 换了一段正文，刚预装的那颗空格不该再替旧缓冲挨刀。
             * 漏了这一条的表现：在 A 框打完 `;ipdv`、点到 B 框、按空格 → 空格被原生层吞掉、
             * 而缓冲区已经清空 ⇒ 不命中 ⇒ 走"补发"那条路（能救回来，但多一次注入；
             * 更糟的是如果补发也失败，用户在 B 框里就打不出空格了）。 */
            DisarmSnippetSpace("换输入框");
        }

        _snippetFocusHwnd = focus;
        _snippetFocusRoot = root;
    }

    /// <summary>
    /// 这一次观测到的焦点，算不算"换了一段正文"（纯函数，自检逐条钉住）。
    ///
    /// 判据只有"两个句柄是不是同一段正文"：
    ///   · 句柄相同 → 没换；
    ///   · 这一次退回**上一个控件的顶层窗口**（或者上一次拿到的只是顶层窗口）→
    ///     还是那一段正文，只是这次查询没拿到子控件 —— ①③ 两种噪声都在这里被吃掉；
    ///   · 其余（不同的顶层窗口、同一窗口下两个不同的子控件）→ 真的换了。
    ///
    /// 为什么"上一次只有顶层窗口"这一格**故意不重置**：那时我们并不知道上一次那个
    /// 顶层窗口里是哪个子控件，无从判断是不是换了。宁可少清一次（最多多拼上一个框的
    /// 尾巴，而词边界判据还会拦一道），也不要让"打一半别名消失"变成常态 ——
    /// 前者只影响一次展开，后者是用户每天都会撞上的"有时候不灵"。
    /// </summary>
    internal static bool ShouldResetSnippetFocus(
        IntPtr previous, IntPtr previousRoot, IntPtr observed, IntPtr observedRoot)
    {
        if (previous == IntPtr.Zero) return false;      // 启动后的第一笔：没有"上一个控件"
        if (observed == IntPtr.Zero) return false;      // 看不出来就别猜
        if (previous == observed) return false;         // 同一个控件
        if (observed == previousRoot) return false;     // 退回顶层窗口（同一段正文）
        if (previous == observedRoot) return false;     // 上一次只拿到了顶层窗口
        return true;
    }

    /// <summary>
    /// 这个句柄是不是**输入法的窗口**（组字串 / 候选框那一套），而不是正文控件。
    ///
    /// 中文输入法组字时，GetGUIThreadInfo 报的 hwndFocus 会短暂指到它们身上。
    /// 把它们当成"换了输入框"，缓冲就会在**触发词打到一半**时被清掉 ——
    /// 这是中文别名和英文别名都会"偶发不触发"的最隐蔽一条路。
    /// 它们不属于任何一段正文，这次观测直接忽略即可（下一笔通常就恢复正常了）。
    /// </summary>
    private static bool IsImeWindow(IntPtr hwnd)
    {
        if (hwnd == IntPtr.Zero) return false;
        try
        {
            var sb = new System.Text.StringBuilder(32);
            if (GetClassName(hwnd, sb, sb.Capacity) <= 0) return false;
            return IsImeWindowClass(sb.ToString());
        }
        catch { return false; }        /* 预期内：拿不到类名就按"这是正文控件"处理 */
    }

    /// <summary>这些窗口类都是输入法的 UI 窗口（纯函数，自检钉住）。</summary>
    internal static bool IsImeWindowClass(string? className)
    {
        if (string.IsNullOrEmpty(className)) return false;

        /* IMM32 的组字窗口叫 "IME"，TSF（微软拼音 / 搜狗 / QQ 拼音）的叫
         * "MSCTFIME UI"；老程序里还会看到 "Default IME"（每个线程一个的占位窗口）。
         * 只认这三个：别的类名一律当正文控件，免得把真正的输入框也忽略掉。 */
        return className.Equals("IME", StringComparison.OrdinalIgnoreCase)
            || className.Equals("MSCTFIME UI", StringComparison.OrdinalIgnoreCase)
            || className.Equals("Default IME", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>前台线程的焦点控件；拿不到就退回前台窗口本身，都没有返回 Zero。</summary>
    private static IntPtr ForegroundFocusHandle()
    {
        try
        {
            IntPtr fg = GetForegroundWindow();
            if (fg == IntPtr.Zero) return IntPtr.Zero;

            uint tid = GetWindowThreadProcessId(fg, out _);
            if (tid == 0) return fg;

            var info = new GUITHREADINFO
            {
                cbSize = System.Runtime.InteropServices.Marshal.SizeOf<GUITHREADINFO>(),
            };
            if (GetGUIThreadInfo(tid, ref info) && info.hwndFocus != IntPtr.Zero) return info.hwndFocus;
            return fg;
        }
        catch
        {
            return IntPtr.Zero;
        }
    }

    /// <summary>问 IMM32：前台窗口的输入上下文里有没有组字串。</summary>
    private static bool ImeHasCompositionString()
    {
        IntPtr fg = IntPtr.Zero;
        IntPtr focus = IntPtr.Zero;
        try
        {
            fg = GetForegroundWindow();
            if (fg == IntPtr.Zero) return false;

            /* 组字属于**有焦点的那个子控件**，不属于顶层窗口。
             * 以前只看 GetForegroundWindow()：WinForms/WPF/编辑器里的文本框
             * 全都拿不到上下文（顶层窗口没有 IMM 上下文），于是"正在组字"
             * 永远判成 false —— 中文模式下别名 / 退格保护全都不生效。 */
            uint tid = GetWindowThreadProcessId(fg, out _);
            if (tid != 0)
            {
                var info = new GUITHREADINFO
                {
                    cbSize = System.Runtime.InteropServices.Marshal.SizeOf<GUITHREADINFO>(),
                };
                if (GetGUIThreadInfo(tid, ref info)) focus = info.hwndFocus;
            }

            return CompositionPending(focus) || CompositionPending(fg);
        }
        catch
        {
            /* 预期内：探针，拿不到就按"没在组字"处理（退格照旧记进缓冲）。 */
            return false;
        }
    }

    /// <summary>
    /// 取前台焦点控件（拿不到就顶层窗口）当前的输入法组字串。
    /// 空 = 没在组字 / 这个窗口不提供 IMM 上下文（TSF-only）。
    /// </summary>
    private static string ImeCompositionText()
    {
        IntPtr fg = IntPtr.Zero;
        IntPtr focus = IntPtr.Zero;
        try
        {
            fg = GetForegroundWindow();
            if (fg == IntPtr.Zero) return "";

            uint tid = GetWindowThreadProcessId(fg, out _);
            if (tid != 0)
            {
                var info = new GUITHREADINFO
                {
                    cbSize = System.Runtime.InteropServices.Marshal.SizeOf<GUITHREADINFO>(),
                };
                if (GetGUIThreadInfo(tid, ref info)) focus = info.hwndFocus;
            }

            string text = CompositionTextOn(focus);
            if (text.Length == 0 && focus != fg) text = CompositionTextOn(fg);
            return text;
        }
        catch { return ""; }
    }

    /// <summary>这个窗口的组字串（没有就空串）。</summary>
    private static string CompositionTextOn(IntPtr hwnd)
    {
        if (hwnd == IntPtr.Zero) return "";

        IntPtr imc = IntPtr.Zero;
        try
        {
            imc = ImmGetContext(hwnd);
            if (imc == IntPtr.Zero) return "";         // TSF-only 窗口拿不到上下文

            int bytes = ImmGetCompositionStringW(imc, GcsCompStr, null, 0);
            if (bytes <= 0) return "";

            /* 组字串是天量小数据，但上限得有：一个坏掉的输入法不能让这里申请 2 GB。 */
            if (bytes > 2048) bytes = 2048;
            var buf = new byte[bytes];
            int got = ImmGetCompositionStringW(imc, GcsCompStr, buf, bytes);
            if (got <= 0) return "";
            return System.Text.Encoding.Unicode.GetString(buf, 0, Math.Min(got, bytes));
        }
        catch { return ""; }
        finally
        {
            if (imc != IntPtr.Zero)
            {
                try { ImmReleaseContext(hwnd, imc); } catch { /* 释放失败不影响判定 */ }
            }
        }
    }

    /// <summary>IME_CMODE_NATIVE：输入法处于中文（本地语言）模式。</summary>
    private const uint CmodeNative = 0x0001;

    /// <summary>
    /// 前台焦点的输入法是不是在**中文模式**（1 = 是、0 = 英数模式、-1 = 读不到）。
    ///
    /// 只用于**诊断**，不参与任何判定 —— 这一点很重要，别拿它去决定"删几个"：
    ///   · 它能回答一个我们至今只能靠猜的问题：`组字=False` 的那一次展开，
    ///     屏幕上到底是 `;ipdv`（字母上屏了），还是只有 `；` + 输入法里的拼音。
    ///     后者意味着那 5 下退格被输入法当成"删拼音"吃掉了，
    ///     触发符号留在屏幕上 —— 与"少发了一次退格"在日志里长得一模一样。
    ///   · 但它**不是**"有组字串"的证据：搜狗等输入法的中/英切换是输入法内部的，
    ///     处在中文模式时字母照样可能直接上屏。拿它当判定依据会删错。
    ///
    /// 为什么读得到：Chromium / TSF 程序里 `ImmGetCompositionString(GCS_COMPSTR)`
    /// 是空的（组字串不在输入上下文里），但**转换模式**在同一个上下文里始终可读。
    /// </summary>
    private static int ImeNativeMode()
    {
        IntPtr fg = IntPtr.Zero;
        IntPtr focus = IntPtr.Zero;
        try
        {
            fg = GetForegroundWindow();
            if (fg == IntPtr.Zero) return -1;

            uint tid = GetWindowThreadProcessId(fg, out _);
            if (tid != 0)
            {
                var info = new GUITHREADINFO
                {
                    cbSize = System.Runtime.InteropServices.Marshal.SizeOf<GUITHREADINFO>(),
                };
                if (GetGUIThreadInfo(tid, ref info)) focus = info.hwndFocus;
            }

            int onFocus = NativeModeOn(focus);
            if (onFocus >= 0) return onFocus;
            return focus != fg ? NativeModeOn(fg) : -1;
        }
        catch { return -1; }
    }

    private static int NativeModeOn(IntPtr hwnd)
    {
        if (hwnd == IntPtr.Zero) return -1;

        IntPtr imc = IntPtr.Zero;
        try
        {
            imc = ImmGetContext(hwnd);
            if (imc == IntPtr.Zero) return -1;
            if (!ImmGetConversionStatus(imc, out uint conversion, out _)) return -1;
            return (conversion & CmodeNative) != 0 ? 1 : 0;
        }
        catch { return -1; }
        finally
        {
            if (imc != IntPtr.Zero)
            {
                try { ImmReleaseContext(hwnd, imc); } catch { /* 释放失败不影响判定 */ }
            }
        }
    }

    /// <summary>
    /// 组字串里是不是正在拼这条触发词 —— 也就是"触发词的字母还没上屏"。
    ///
    /// 触发词带前缀（`;lsdv`），而输入法只拿走了字母（`lsdv`，前缀那一个字符
    /// 已经上屏成 `；`），所以看的是"触发词以组字串结尾"，或者组字串本身包含整条触发词。
    /// 认不出就当没在拼它：多取消一次会把用户正在打的别的拼音吞掉。
    /// </summary>
    private static bool CompositionCarriesTrigger(string composition, Snippet hit)
    {
        /* 大小写不敏感（2026-12-03）：`;IPDV` 打出来时组字串里是 `ipdv`，
         * 而旧写法按 Ordinal 比，`;IPDV`.EndsWith("ipdv") 是 false ——
         * 于是"字母还在输入法里"这件事认不出来，展开时按 5 个字符去删，
         * 删掉的是拼音，屏幕上的触发符号留了下来。 */
        string f = SnippetMatcher.LowerAscii(SnippetMatcher.Fold(SnippetMatcher.Trim(composition)));
        string t = SnippetMatcher.LowerAscii(SnippetMatcher.Fold(hit.Trigger ?? ""));
        if (f.Length == 0 || t.Length == 0) return false;
        return t.EndsWith(f, StringComparison.Ordinal) || f.Contains(t);
    }

    /// <summary>
    /// 能不能用 IMM32 取消组字：焦点控件（或顶层窗口）有输入上下文就行。
    /// 返回 false 的窗口（纯 TSF 程序）只能"不展开"，因为替代手段只有发 Esc。
    /// </summary>
    private static bool CanCancelImeComposition()
    {
        IntPtr fg = IntPtr.Zero;
        IntPtr focus = IntPtr.Zero;
        try
        {
            fg = GetForegroundWindow();
            if (fg == IntPtr.Zero) return false;

            uint tid = GetWindowThreadProcessId(fg, out _);
            if (tid != 0)
            {
                var info = new GUITHREADINFO
                {
                    cbSize = System.Runtime.InteropServices.Marshal.SizeOf<GUITHREADINFO>(),
                };
                if (GetGUIThreadInfo(tid, ref info)) focus = info.hwndFocus;
            }

            return HasImeContext(focus) || HasImeContext(fg);
        }
        catch { return false; }
    }

    private static bool HasImeContext(IntPtr hwnd)
    {
        if (hwnd == IntPtr.Zero) return false;
        IntPtr imc = IntPtr.Zero;
        try
        {
            imc = ImmGetContext(hwnd);
            return imc != IntPtr.Zero;
        }
        catch { return false; }
        finally
        {
            if (imc != IntPtr.Zero)
            {
                try { ImmReleaseContext(hwnd, imc); } catch { /* 同上 */ }
            }
        }
    }

    /// <summary>
    /// 取消输入法组字：只走 <c>ImmNotifyIME(NI_COMPOSITIONSTR, CPS_CANCEL)</c>，
    /// **不向前台发任何按键**。
    ///
    /// 为什么不能用 Esc：Esc 是应用自己的快捷键 —— 微信 / QQ 的对话窗口、
    /// 不少编辑器的弹层都用它关闭。替用户按 Esc 的后果就是"打个别名，
    /// 聊天窗口直接没了"（v1.5.8.2 现场事故，2026-11-23）。
    ///
    /// 返回 true = 现在确实没有组字串了；
    /// false = 这个窗口没有输入上下文，或不是 IMM 输入法。
    ///
    /// <paramref name="hadComposition"/>：我们**亲手取消掉**了一个非空组字串。
    /// 光看"现在的组字串是空的"分不清两种情况，而它们的删除数完全不同：
    ///   · 取消成功 → 那几个字母从没上过屏，屏幕上只剩前缀 → 只回删前缀；
    ///   · 取消时本来就没有组字串 → 字母是**输入法已经提交**到控件里的 →
    ///     屏幕上确实有 `ipdv`，必须按触发词长度回删。
    /// 以前一律当成前一种，于是"提交"那一次只删掉 1 个字、`ipdv` 留在原地 ——
    /// 用户报的「第一次输入失败了」正是这个画面。
    /// </summary>
    private static bool CancelImeComposition(out bool hadComposition)
    {
        hadComposition = false;
        IntPtr fg = IntPtr.Zero;
        IntPtr focus = IntPtr.Zero;
        try
        {
            fg = GetForegroundWindow();
            if (fg == IntPtr.Zero) return false;

            uint tid = GetWindowThreadProcessId(fg, out _);
            if (tid != 0)
            {
                var info = new GUITHREADINFO
                {
                    cbSize = System.Runtime.InteropServices.Marshal.SizeOf<GUITHREADINFO>(),
                };
                if (GetGUIThreadInfo(tid, ref info)) focus = info.hwndFocus;
            }

            if (CancelCompositionOn(focus, ref hadComposition)) return true;
            if (focus != fg && CancelCompositionOn(fg, ref hadComposition)) return true;
            return false;
        }
        catch { return false; }
    }

    /// <summary>在一个窗口的输入上下文里取消组字。</summary>
    private static bool CancelCompositionOn(IntPtr hwnd, ref bool hadComposition)
    {
        if (hwnd == IntPtr.Zero) return false;

        IntPtr imc = IntPtr.Zero;
        try
        {
            imc = ImmGetContext(hwnd);
            if (imc == IntPtr.Zero) return false;

            /* 已经没有组字串 = 这个窗口没什么可取消的。
             * 注意**不能**记成"取消成功"：字母可能已经被输入法提交到控件里了
             * （见 CancelImeComposition 的说明）。 */
            if (ImmGetCompositionStringW(imc, GcsCompStr, null, 0) <= 0) return true;

            hadComposition = true;
            return ImmNotifyIME(imc, NiCompositionStr, CpsCancel, 0);
        }
        catch { return false; }
        finally
        {
            if (imc != IntPtr.Zero)
            {
                try { ImmReleaseContext(hwnd, imc); } catch { /* 同上 */ }
            }
        }
    }

    /// <summary>这个窗口的输入上下文里有没有组字串。</summary>
    private static bool CompositionPending(IntPtr hwnd)
    {
        if (hwnd == IntPtr.Zero) return false;

        IntPtr imc = IntPtr.Zero;
        try
        {
            imc = ImmGetContext(hwnd);
            if (imc == IntPtr.Zero) return false;      // TSF-only 窗口拿不到上下文
            return ImmGetCompositionStringW(imc, GcsCompStr, null, 0) > 0;
        }
        catch { return false; }
        finally
        {
            if (imc != IntPtr.Zero)
            {
                try { ImmReleaseContext(hwnd, imc); } catch { /* 释放失败不影响判定 */ }
            }
        }
    }

    /// <summary>
    /// TSF 程序（浏览器 / Electron / 新版记事本）拿不到 IMM 上下文，
    /// 只能从**屏幕上的字**反推：控件尾巴里看不到触发词、却只剩前缀那一个字，
    /// 说明字母被输入法收进了组字串。
    /// </summary>
    private bool SnippetLooksSwallowedByIme(Snippet hit)
    {
        try
        {
            if (!TextMirror.TryReadTail(SnippetMatcher.MaxBuffer, out string tail) || tail.Length == 0)
                return false;

            /* 标题栏文字不是"屏幕上的正文"（`TryReadTail` 已经拦掉了），
             * 拿它判"触发词没上屏"会把一次正常的展开误判成组字。 */
            return LooksSwallowedByIme(tail, hit.Trigger);
        }
        catch { return false; }
    }

    /// <summary>
    /// 判据本体：屏幕末尾只剩前缀那一个字 → 触发词的字母被输入法收进了组字串。
    ///
    /// 抽成**纯函数**是为了能被自检钉住 —— 原来它长在方法体里，要先有一个真实
    /// 焦点控件、再把输入法调到组字态才能验，于是从来没有人验过它。
    /// 2026-12-04（T5-3）的现场就是「组字串里带着触发词字母 + 屏幕末尾是全角前缀」，
    /// 这一格以前没有任何用例覆盖。
    ///
    /// 两边都走 <see cref="SnippetMatcher.Fold"/>：前缀按屏上字符写（`；`），
    /// 屏幕文本也是输入法造的（`；`），折叠之后才能比。折叠是 1:1 的，长度不变。
    /// </summary>
    internal static bool LooksSwallowedByIme(string? screenTail, string? trigger)
    {
        string t = trigger ?? "";
        if (t.Length == 0) return false;

        string foldedTail = SnippetMatcher.Fold(SnippetMatcher.Trim(screenTail ?? ""));
        if (foldedTail.Length == 0) return false;

        string foldedTrigger = SnippetMatcher.Fold(t);
        if (foldedTrigger.Length == 0) return false;

        /* 触发词整条就在屏幕上 → 没被吞，不许当成组字。 */
        if (foldedTail.EndsWith(foldedTrigger, StringComparison.Ordinal)) return false;

        /* 屏幕上只剩前缀那一个字（`；` / `;` / `、` …）→ 字母确实没落进控件。 */
        return foldedTail.EndsWith(SnippetMatcher.Fold(t.Substring(0, 1)), StringComparison.Ordinal);
    }

    /// <summary>IMM32：GCS_COMPSTR（"取组字串"）。</summary>
    private const int GcsCompStr = 0x0008;

    /* NativeMethods 里没有这一个，而白名单不允许动那个文件 ——
     * 就地声明在 partial 类里，效果完全一样。 */
    [System.Runtime.InteropServices.DllImport("imm32.dll")]
    private static extern int ImmGetCompositionStringW(IntPtr hIMC, int dwIndex, byte[]? lpBuf, int dwBufLen);

    /* 取消组字：这是**唯一**正确的做法。
     * 以前这里是 InputSender.Tap(0x1B)（替用户按 Esc），结果微信里一展开别名就把
     * 对话窗口关了 —— Esc 是应用自己的快捷键，不能借来清输入法。 */
    [System.Runtime.InteropServices.DllImport("imm32.dll")]
    [return: System.Runtime.InteropServices.MarshalAs(System.Runtime.InteropServices.UnmanagedType.Bool)]
    private static extern bool ImmNotifyIME(IntPtr hIMC, uint dwAction, uint dwIndex, uint dwValue);

    /// <summary>ImmNotifyIME 的动作：对组字串做点什么。</summary>
    private const uint NiCompositionStr = 0x0015;

    /// <summary>ImmNotifyIME 的参数：取消组字。</summary>
    private const uint CpsCancel = 0x0004;


    /// <summary>
    /// 「命中了、却没展开」这条出口的**明文现场**。
    ///
    /// 这是整条别名链路里**唯一一个"触发词确实对上了、动作却没发生"**的分支：
    /// 组字正在继续、而既读不到控件文本、也没有 IMM 上下文可以取消组字。
    /// 用户报「别名功能没了」时十有八九落在这里，可主日志是加密的、`CLP_SNIPDBG`
    /// 又要重启程序才生效 —— 于是每次都只能靠猜。
    ///
    /// 所以这条**无条件**写一行明文（只在放弃时写，一次几十字节，不会长）。
    /// 现场要看的就三样：命中哪条、组字串是什么、前台是谁。
    /// </summary>
    private void TraceSnippetGiveUp(Snippet hit, string composition)
    {
        try
        {
            string path = System.IO.Path.Combine(System.IO.Path.GetTempPath(),
                "inputplus-snippet-giveup.log");
            try
            {
                var fi = new System.IO.FileInfo(path);
                if (fi.Exists && fi.Length > 64 * 1024) System.IO.File.Delete(path);
            }
            catch { }

            System.IO.File.AppendAllText(path,
                $"{DateTime.Now:HH:mm:ss} 命中但放弃={hit.Trigger}" +
                $" 组字串=[{composition}]" +
                $" 可读控件文本={CanReadControlText()}" +
                $" 前台={ForegroundProcess ?? "-"}" +
                Environment.NewLine,
                System.Text.Encoding.UTF8);
        }
        catch { /* 写不出就算了：诊断不能影响打字 */ }
    }

    /// <summary>这一秒能不能从控件读回尾巴（和 <see cref="CanHandleImeComposition()"/> 同一判据，
    /// 单独包一层只是为了让上面那行明文说清楚"为什么放弃"）。</summary>
    private static bool CanReadControlText()
    {
        try
        {
            return TextMirror.TryReadTail(SnippetMatcher.MaxBuffer, out string tail)
                   && tail.Length > 0;
        }
        catch { return false; }
    }

    /// <summary>
    /// 这批候选里有没有**钩子根本打不出来**的触发词（汉字 / 假名）。
    ///
    /// ★ 2026-12-04（T5-3）：判据从"原文里有没有 &gt;0x7F 的字符"改成
    /// "**折叠之后**还有没有非 ASCII 字符"。这一条就是全角触发符坏掉的分水岭。
    ///
    /// 以前按原文判，`；ipdv` 里的 `；`(U+FF1B) &gt; 0x7F 于是整条候选被算成
    /// "只能从控件文本匹配"，接着 <see cref="ApplyMirror"/> 走**权威分支**：
    /// 把物理缓冲无条件替换成屏幕文本。可中文输入法组字期间屏幕上**只有**那个
    /// 全角前缀（`；`），字母还在组字串里 —— 物理缓冲是"用户确实打了 ipdv"的
    /// 唯一证据，被这一冲就没了。
    ///
    /// 而半角 `;ipdv` 走的是后缀校验分支：屏幕文本 `；` 并不以 `;ipdv` 结尾，
    /// 校验不过就**保留**物理缓冲，于是照样命中。同一件事、只因为前缀是全角还是
    /// 半角，两条完全不同的结局 —— 用户看到的就是"全角触发符打不出来别名"。
    ///
    /// 为什么按折叠后判才对：钩子记的是**物理键**，`；` 按的就是 `;` 那颗键，
    /// 折叠后是纯 ASCII，钩子完全打得出来，根本不需要控件文本来补。
    /// 真正需要权威回读的只有汉字/假名（缓冲区里永远是拼音字母，和屏幕上的字对不上）。
    /// </summary>
    internal static bool HasNonAsciiTrigger(List<Snippet> list)
    {
        for (int i = 0; i < list.Count; i++)
        {
            string trigger = list[i].Trigger ?? "";
            if (trigger.Length == 0) continue;
            /* IsAsciiOnly 内部就是 Fold 之后逐字符看 ≤ 0x7F —— 和匹配层同一套折叠，
             * 不另写一份（两套归一化迟早漂移成"过滤说行、匹配说不行"）。 */
            if (!SnippetMatcher.IsAsciiOnly(trigger)) return true;
        }
        return false;
    }

    /// <summary>
    /// 这一下终止符（空格 / 回车 / 输入法提交键）之后，片段缓冲要不要留着。
    ///
    /// 留下 = 用户还能接着按空格展开；清空 = 这句话到此为止，下一个 token 从零开始。
    ///
    /// 三条判据（纯函数，自检逐格钉住）：
    ///   · <c>0xE5</c>（VK_PROCESSKEY）：这颗键**归输入法处置**，说明组字还在继续或刚提交。
    ///     清掉缓冲等于把用户刚打的字母抹了 —— 这正是"输入法里打不出别名"的一半。
    ///   · 回车 + 组字串非空：提交组字上屏（IMM 程序，老判据，保留）。
    ///   · 回车 + ④ 刚把缓冲换成了控件里的新文本：TSF 程序（浏览器 / Electron /
    ///     新版记事本）永远是"没有组字串"，但控件里的字已经变了 —— 那就是提交上屏的
    ///     证据。老判据在这里恒为 false，于是把刚读到的正确文本 Reset 掉。
    ///
    /// 普通换行（既没组字串、回读也没换内容）照旧清空：`;ipdv` + 回车 + 空格
    /// 必须**不**展开，否则"打完别名想换行"会误触发一次替换。
    /// </summary>
    internal static bool SnippetBufferSurvivesTerminator(int vk, int compositionChars, bool mirrorReplacedBuffer)
    {
        if (vk == 0xE5) return true;
        if (vk != 0x0D) return false;
        return compositionChars > 0 || mirrorReplacedBuffer;
    }

}
