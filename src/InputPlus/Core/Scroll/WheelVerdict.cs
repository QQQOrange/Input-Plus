using System;

namespace InputPlus.Core.Scroll;

/// <summary>
/// 一格滚轮"该不该接管"，从 <see cref="SmoothScrollService.OnWheel"/> 里抽出来的**纯判定**。
///
/// ## 为什么要抽
///
/// `OnWheel` 里原有 15 条 `return Pass("…")`，散在 150 行里，每条前面都跟着一句
/// `Interlocked.Increment(ref _rejectedXxx)`。这带来两个真实后果：
///
/// 1. **顺序是承重的，但顺序从来没有被断言过。** 注释里写着好几句"必须放在 X 之前"
///    （回声冷却要在绑定判定之前、注入熔断要在吞之前、经典控件要在排队之前…）。
///    这些句子一旦被一次无关的重排打乱，代码照样编译、照样跑，只是在特定场景下
///    变成"滚轮不动"或"键盘锁死"—— 而断言里一条都不会红。
/// 2. **每条分支各记一个计数，计数的归属也是判据。** 比如 `InjectionBlocked` 与
///    `SendingMuted` 共用一个桶（都是"注不进去，所以放行"），而 `ZeroDelta`
///    **不记账**（那不是一次滚动，是驱动报了个空事件，不该污染"为什么没平滑"的统计）。
///    这种归属只存在于散落的 `Interlocked` 里，看代码看不出规律。
///
/// 现在它们是一条**有名字的梯子**：<see cref="EvaluateCheap"/> 覆盖"不需要目标窗口"
/// 的前半段，<see cref="EvaluateTarget"/> 覆盖"需要先解析指针下窗口"的后半段。
/// 这两段的分界是真实的 —— 解析目标要 `OpenProcess`，是异步的、昂贵的，
/// 所以它必须排在所有廉价闸之后（注入的滚轮、整体开关、全局暂停各一票否决）。
///
/// ## 三个返回值
///
/// <see cref="WheelVerdictKind.Continue"/> = 这一格继续往下走（还算像素、排队）；
/// <see cref="WheelVerdictKind.Pass"/> = 放行，钩子要吐回给前台；
/// <see cref="WheelVerdictKind.Take"/> = 接管，钩子吞掉。
///
/// ⚠ 本类**不碰任何状态**：`NotchesLeft` / `EchoDead` 这些原来带副作用的判断，
/// 现在是"调用方把观测值传进来，本类回答走哪条分支，调用方自己处理副作用"。
/// 那两处副作用（递减冷却格数、给冷却装填格数）仍是 `OnWheel` 的职责，
/// 因为它们是**状态机**而不是**判定** —— 混在一起就再也断言不了顺序了。
/// </summary>
internal enum WheelVerdictKind
{
    /// <summary>继续往下走（这一格要平滑）。</summary>
    Continue,

    /// <summary>放行：不接管，原事件照旧给前台。</summary>
    Pass,

    /// <summary>接管：钩子吞掉原事件。</summary>
    Take,
}

/// <summary>走到哪条分支。名字就是日志里那句话的身份，便于对照 <c>--scroll-probe</c> 的输出。</summary>
internal enum WheelBranch
{
    None = 0,
    InjectSelf,
    ZeroDelta,
    Suspended,
    Disabled,
    InjectionBlocked,
    SendingMuted,
    EchoCooldown,
    EchoDead,
    BindingHeld,
    SystemProgram,
    ClassicControl,
    RuleDisabled,
    CtrlOrAlt,
    TouchpadDelta,
    HorizontalOff,
    /// <summary>滚轮自己的注入冷却（v1.9.43）：只停平滑，不动手势熔断。</summary>
    WheelInjectBlocked,
}

/// <summary>诊断计数的桶。<see cref="BucketOf"/> 是唯一的归属真值。</summary>
internal enum WheelCounter
{
    /// <summary>不记账。</summary>
    None = 0,
    Injected,
    Disabled,
    Blocked,
    Binding,
    Rule,
    Touchpad,
}

/// <summary>一格滚轮的输入观测值。全部是布尔/整数，没有方法、没有引用 —— 所以能直接构造。</summary>
internal readonly record struct WheelInput
{
    public int Delta { get; init; }
    public bool Injected { get; init; }
    public bool Horizontal { get; init; }

    public bool Suspended { get; init; }
    public bool Enabled { get; init; }
    public bool InjectionBlocked { get; init; }

    /// <summary>
    /// 滚轮自己的注入冷却（<c>InputSender.WheelInjectionBlocked</c>，v1.9.43）。
    /// 与 <see cref="InjectionBlocked"/> 同族语义（"注不进去所以放行"），但**只作用于滚轮**：
    /// 滚轮注入失败不该让手势整下不接管，可也不能继续吞 —— 吞了注不进去就是"滚了没反应"。
    /// </summary>
    public bool WheelInjectBlocked { get; init; }

    public bool SendingMuted { get; init; }

    /// <summary>回声判死之后还剩几格要放行（&gt;0 = 正在冷却）。</summary>
    public int NotchesLeft { get; init; }

    /// <summary>上一格吞下去之后一直没看到注入回响。</summary>
    public bool EchoDead { get; init; }

    /// <summary>
    /// 触发键绑定是不是正占着这一格。做成委托而不是布尔，是为了**保住顺序**：
    /// 它必须在"注入的滚轮/全局暂停/注入熔断…"之后才被问，而这些闸任一命中时
    /// 这一格根本不该去碰绑定表（那是整机最高频的钩子路径）。
    ///
    /// ★ v1.9.43：参数是滚动方向（+1 / -1）与**是否横向**。以前只有一个方向参数，
    /// 横向事件也拿着自己的符号去问竖向组合名 —— 于是 Caps+Alt+横拨 的绑定在开了
    /// 平滑滚动之后被静默吞掉（横向的组合名是 <c>caps_lalt_wheelLeft/Right</c>）。
    /// </summary>
    public Func<int, bool, bool>? BindingHeld { get; init; }

    // ---- 以下要求先解析目标窗口（EvaluateTarget 用）----
    public bool AppIsSystem { get; init; }
    public bool ClassIsClassic { get; init; }
    public bool RuleDisabled { get; init; }

    public bool CtrlOrAltDown { get; init; }
    public bool ShiftDown { get; init; }
    public bool IgnoreTouchpad { get; init; }
    public bool HorizontalEnabled { get; init; }
    public bool HorizontalShift { get; init; }
}

/// <summary>判定结果。</summary>
internal readonly record struct WheelVerdict(
    WheelVerdictKind Kind,
    WheelBranch Branch,
    string Reason,
    bool FlipHorizontal,
    int Delta)
{
    internal static WheelVerdict Pass(WheelBranch branch, string reason)
        => new(WheelVerdictKind.Pass, branch, reason, false, 0);

    internal static WheelVerdict Continue(bool flip, int delta)
        => new(WheelVerdictKind.Continue, WheelBranch.None, "", flip, delta);

    internal static WheelVerdict Take()
        => new(WheelVerdictKind.Take, WheelBranch.None, "", false, 0);
}

internal static class WheelGate
{
    /// <summary>回声判死之后要放行的格数（与 `SmoothScrollService.EchoCoolOffNotches` 同值）。</summary>
    internal const int EchoCoolOffNotches = 3;

    /// <summary>
    /// 分支 → 记哪个桶。
    ///
    /// **归属是判据，不是随手写的**：
    /// · <see cref="WheelBranch.ZeroDelta"/> 不记账 —— 驱动报了个空事件，不是一次滚动，
    ///   记进去会让"为什么没平滑"的统计被噪声淹没；
    /// · <see cref="WheelBranch.InjectionBlocked"/> 与 <see cref="WheelBranch.SendingMuted"/>
    ///   同桶 —— 两者都是"注不进去所以放行"，用户侧的处置完全相同（看熔断/等静默期结束）；
    ///   v1.9.43 的 <see cref="WheelBranch.WheelInjectBlocked"/> 也是这一族：只作用于滚轮的
    ///   注入冷却，用户看到的是同一件事（不平滑、原样滚）；
    /// · <see cref="WheelBranch.EchoCooldown"/> 与 <see cref="WheelBranch.EchoDead"/>
    ///   同桶 —— 都属"看不见回响"，只是一个在冷却中、一个是刚判死。
    /// </summary>
    internal static WheelCounter BucketOf(WheelBranch b) => b switch
    {
        WheelBranch.InjectSelf => WheelCounter.Injected,
        WheelBranch.Disabled => WheelCounter.Disabled,
        WheelBranch.InjectionBlocked or WheelBranch.SendingMuted
            or WheelBranch.WheelInjectBlocked
            or WheelBranch.EchoCooldown or WheelBranch.EchoDead => WheelCounter.Blocked,
        WheelBranch.BindingHeld or WheelBranch.CtrlOrAlt => WheelCounter.Binding,
        WheelBranch.SystemProgram or WheelBranch.ClassicControl
            or WheelBranch.RuleDisabled => WheelCounter.Rule,
        WheelBranch.TouchpadDelta => WheelCounter.Touchpad,
        _ => WheelCounter.None,
    };

    /// <summary>
    /// 第 0 段：**连设置都不用读**的两条闸。
    ///
    /// 为什么单独一段，而不是并进 <see cref="EvaluateCheap"/>：
    /// 这两条是整机最高频的路径 —— 自己注入的滚轮每一帧都回来一次（60~165 次/秒），
    /// 驱动报的空事件也不少。以前的 `OnWheel` 里它们排在 `_settings()` **之前**，
    /// 那是有意识的排序；把它们并进"需要设置"的那段，等于让每一次自回响都多读一次设置。
    ///
    /// 这是把"顺序是承重的"从注释变成代码的三段分之一：哪一段需要什么输入，
    /// 由函数的输入类型直接说出来，重排会编译不过，而不是靠人记住注释。
    /// </summary>
    internal static WheelVerdict EvaluatePre(in WheelInput x)
    {
        if (x.Injected) return WheelVerdict.Pass(WheelBranch.InjectSelf, "自己注入的，放行");
        if (x.Delta == 0) return WheelVerdict.Pass(WheelBranch.ZeroDelta, "");
        return WheelVerdict.Continue(false, x.Delta);
    }

    /// <summary>
    /// 前半段：需要设置、但**不需要目标窗口**的廉价闸。
    ///
    /// **顺序是承重的**，从上到下依次是：
    /// 1. 全局暂停 / 开关关着；
    /// 2. **注不进去**（熔断、静默期、滚轮自己的冷却）—— 必须在"吞"之前，否则吞掉却注不进去 = 滚轮不动；
    /// 3. 回声冷却 / 回声判死 —— 必须在绑定判定之前，理由同上：吞了不滚比不平滑严重；
    /// 4. 触发键绑定占着。
    /// </summary>
    internal static WheelVerdict EvaluateCheap(in WheelInput x)
    {
        if (x.Suspended) return WheelVerdict.Pass(WheelBranch.Suspended, "全局暂停");
        if (!x.Enabled) return WheelVerdict.Pass(WheelBranch.Disabled, "平滑滚动关着");

        if (x.InjectionBlocked) return WheelVerdict.Pass(WheelBranch.InjectionBlocked, "注入熔断中");
        if (x.SendingMuted) return WheelVerdict.Pass(WheelBranch.SendingMuted, "启动静默期");

        /* ★ v1.9.43：滚轮自己的注入冷却。和全局熔断**同一语义**（吞了注不进去 = 滚轮不动），
         * 只是只作用于滚轮 —— 所以排在全局那两条之后、回声之前：回声冷却意味着"下一格照样吞"，
         * 而"吞了不滚"比"不平滑"严重，必须先放行。 */
        if (x.WheelInjectBlocked) return WheelVerdict.Pass(WheelBranch.WheelInjectBlocked, "滚轮注入冷却中");

        if (x.NotchesLeft > 0) return WheelVerdict.Pass(WheelBranch.EchoCooldown, "回声冷却中");
        if (x.EchoDead) return WheelVerdict.Pass(WheelBranch.EchoDead, "上一格没回响");

        if (x.BindingHeld is { } held && held(x.Delta > 0 ? 1 : -1, x.Horizontal))
            return WheelVerdict.Pass(WheelBranch.BindingHeld, "触发键绑定占着");

        return WheelVerdict.Continue(false, x.Delta);
    }

    /// <summary>
    /// 后半段：解析出目标窗口之后才能做的闸。
    ///
    /// 顺序同样是承重的：
    /// 1. `%System32%` 下的程序（记事本/控制台都是经典控件，注入会被 `delta/120` 丢掉）；
    /// 2. 经典控件（第三方程序里的 EDIT/ListBox 同理）；
    /// 3. 程序例外里显式禁用；
    /// 4. Ctrl / Alt 按住（缩放/切层，上游也放行）；
    /// 5. 触摸板细碎报点（按**单格** delta 判，不是 `< 120` 一把抓）；
    /// 6. Shift+滚轮 → 横向（要**取反**方向；Windows 惯例是"上滚 = 往左"）；
    /// 7. 横向关着。
    /// </summary>
    internal static WheelVerdict EvaluateTarget(in WheelInput x)
    {
        if (x.AppIsSystem) return WheelVerdict.Pass(WheelBranch.SystemProgram, "System32 程序");
        if (x.ClassIsClassic) return WheelVerdict.Pass(WheelBranch.ClassicControl, "经典控件");
        if (x.RuleDisabled) return WheelVerdict.Pass(WheelBranch.RuleDisabled, "程序例外禁用");

        if (!x.Horizontal && x.CtrlOrAltDown)
            return WheelVerdict.Pass(WheelBranch.CtrlOrAlt, "Ctrl/Alt 按住");

        bool flip = false;
        int delta = x.Delta;

        if (!x.Horizontal)
        {
            if (x.IgnoreTouchpad && !LooksLikeNotchDelta(delta))
                return WheelVerdict.Pass(WheelBranch.TouchpadDelta, "不像滚一格");

            if (x.HorizontalShift && x.HorizontalEnabled && x.ShiftDown)
            {
                flip = true;
                delta = -delta;
            }
        }

        if (x.Horizontal && !x.HorizontalEnabled)
            return WheelVerdict.Pass(WheelBranch.HorizontalOff, "横向滚轮关着");

        return WheelVerdict.Continue(flip, delta);
    }

    /// <summary>
    /// 这一格的 delta 像不像"滚一格"：只认 120 / 100 的**整数倍**，且不小于 50。
    ///
    /// 纯函数，从 `SmoothScrollService.LooksLikeNotchDelta` 搬过来（那边保留转发，
    /// 免得 `SelfTest.Scroll` 里的既有断言全部失效）。三条边界都是踩出来的：
    /// · `|delta| &lt; 50`（0x32）= 真正的触摸板细碎报点，放行；
    /// · 60 / 30 这类半格 delta 来自部分驱动和虚拟机，也放行；
    /// · 上一版写的是 `< 120`（注释还写着 40），于是**100 一格**的鼠标
    ///   （远程桌面、虚拟机、部分罗技驱动）整只被当触摸板放走 —— 平滑看起来"没效果"。
    /// </summary>
    internal static bool LooksLikeNotchDelta(int delta)
    {
        int mag = Math.Abs(delta);
        if (mag < 50) return false;
        return mag % 120 == 0 || mag % 100 == 0;
    }
}
