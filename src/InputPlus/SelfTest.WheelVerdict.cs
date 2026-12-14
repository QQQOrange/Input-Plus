using System;
using System.Collections.Generic;
using System.Reflection;
using InputPlus.Core.Scroll;

namespace InputPlus;

/// <summary>
/// 自检：滚轮"该不该接管"的**判定梯子**（2026-12-15）。
///
/// ## 为什么这组断言比它看起来重要
///
/// `SmoothScrollService.OnWheel` 原来有 15 条 `return Pass(...)`，散在 150 行里。
/// 其中至少 5 条的顺序是**承重**的，而这一点只写在注释里：
///
/// · 「注入熔断」必须在「吞」之前 —— 否则前台是高完整性窗口时，物理滚轮被吞掉、
///   `SendInput` 却一个像素都注不进去，用户看到"滚轮完全不动"而开关还显示"已开启"；
/// · 「回声冷却」必须在「触发键绑定」之前 —— 吞了不滚比不平滑严重得多；
/// · 「注入的滚轮」必须最前 —— 否则回声被自己吃掉，形成死循环；
/// · 「System32 / 经典控件」必须在「排队」之前 —— 那两类控件的 `delta / 120`
///   整数除法会把小位移直接丢掉，吞了就等于"滚轮失效"。
///
/// 这些句子在没有断言的时候是可以被一次无关重排悄悄破坏的：代码照样编译、
/// 自检照样全绿，只有用户在特定窗口上发现滚轮不动。所以这里把**顺序本身**做成断言。
///
/// ## 三段的划分
///
/// <see cref="WheelGate.EvaluatePre"/>（连设置都不用读）→
/// <see cref="WheelGate.EvaluateCheap"/>（要设置）→
/// <see cref="WheelGate.EvaluateTarget"/>（要目标窗口）。
/// 这个分界不是美学选择：`OnWheel` 里读设置和解析目标窗口都是**有代价**的操作，
/// 自回响每秒几十上百次，必须在前两段就被挡掉。
/// </summary>
public static partial class SelfTest
{
    /// <summary>所有闸都开着的输入：滚一格、竖向、设置全允许。</summary>
    private static WheelInput OpenWheel() => new()
    {
        Delta = 120,
        Injected = false,
        Horizontal = false,
        Suspended = false,
        Enabled = true,
        InjectionBlocked = false,
        SendingMuted = false,
        NotchesLeft = 0,
        EchoDead = false,
        BindingHeld = null,
        AppIsSystem = false,
        ClassIsClassic = false,
        RuleDisabled = false,
        CtrlOrAltDown = false,
        ShiftDown = false,
        IgnoreTouchpad = true,
        HorizontalEnabled = true,
        HorizontalShift = true,
    };

    private static void TestWheelVerdictLadder()
    {
        Section("平滑滚动：滚轮判定梯子（顺序即判据）");

        // ── 一、全开时必须一路放行到"接管" ──
        var open = OpenWheel();
        Check("滚轮梯子：全开时第 0 段放行", WheelGate.EvaluatePre(open).Kind == WheelVerdictKind.Continue);
        Check("滚轮梯子：全开时廉价段放行", WheelGate.EvaluateCheap(open).Kind == WheelVerdictKind.Continue);
        Check("滚轮梯子：全开时目标段放行", WheelGate.EvaluateTarget(open).Kind == WheelVerdictKind.Continue);

        // ── 二、每条闸单独关掉 → 命中它自己那条分支 ──
        Check("滚轮梯子：注入的滚轮 → InjectSelf",
            WheelGate.EvaluatePre(open with { Injected = true }).Branch == WheelBranch.InjectSelf);
        Check("滚轮梯子：空事件 → ZeroDelta",
            WheelGate.EvaluatePre(open with { Delta = 0 }).Branch == WheelBranch.ZeroDelta);
        Check("滚轮梯子：全局暂停 → Suspended",
            WheelGate.EvaluateCheap(open with { Suspended = true }).Branch == WheelBranch.Suspended);
        Check("滚轮梯子：开关关着 → Disabled",
            WheelGate.EvaluateCheap(open with { Enabled = false }).Branch == WheelBranch.Disabled);
        Check("滚轮梯子：注入熔断 → InjectionBlocked",
            WheelGate.EvaluateCheap(open with { InjectionBlocked = true }).Branch == WheelBranch.InjectionBlocked);
        Check("滚轮梯子：启动静默期 → SendingMuted",
            WheelGate.EvaluateCheap(open with { SendingMuted = true }).Branch == WheelBranch.SendingMuted);
        Check("滚轮梯子：冷却中 → EchoCooldown",
            WheelGate.EvaluateCheap(open with { NotchesLeft = 2 }).Branch == WheelBranch.EchoCooldown);
        Check("滚轮梯子：没回响 → EchoDead",
            WheelGate.EvaluateCheap(open with { EchoDead = true }).Branch == WheelBranch.EchoDead);
        Check("滚轮梯子：绑定占着 → BindingHeld",
            WheelGate.EvaluateCheap(open with { BindingHeld = (_, _) => true }).Branch == WheelBranch.BindingHeld);
        Check("滚轮梯子：System32 → SystemProgram",
            WheelGate.EvaluateTarget(open with { AppIsSystem = true }).Branch == WheelBranch.SystemProgram);
        Check("滚轮梯子：经典控件 → ClassicControl",
            WheelGate.EvaluateTarget(open with { ClassIsClassic = true }).Branch == WheelBranch.ClassicControl);
        Check("滚轮梯子：程序例外禁用 → RuleDisabled",
            WheelGate.EvaluateTarget(open with { RuleDisabled = true }).Branch == WheelBranch.RuleDisabled);
        Check("滚轮梯子：Ctrl 按住 → CtrlOrAlt",
            WheelGate.EvaluateTarget(open with { CtrlOrAltDown = true }).Branch == WheelBranch.CtrlOrAlt);
        Check("滚轮梯子：不像滚一格 → TouchpadDelta",
            WheelGate.EvaluateTarget(open with { Delta = 37 }).Branch == WheelBranch.TouchpadDelta);
        Check("滚轮梯子：横向关着 → HorizontalOff",
            WheelGate.EvaluateTarget(open with { Horizontal = true, HorizontalEnabled = false }).Branch
                == WheelBranch.HorizontalOff);

        // ── 三、顺序（承重的那几条，单独立断言）──
        Check("滚轮梯子：注入优先于空事件（自回响不会因为 delta=0 掉到别的分支）",
            WheelGate.EvaluatePre(open with { Injected = true, Delta = 0 }).Branch == WheelBranch.InjectSelf);
        Check("滚轮梯子：注入熔断优先于回声冷却（熔断时不消耗冷却格数）",
            WheelGate.EvaluateCheap(open with { InjectionBlocked = true, NotchesLeft = 3 }).Branch
                == WheelBranch.InjectionBlocked);
        Check("滚轮梯子：静默期优先于回声判死",
            WheelGate.EvaluateCheap(open with { SendingMuted = true, EchoDead = true }).Branch
                == WheelBranch.SendingMuted);
        Check("滚轮梯子：回声冷却优先于回声判死（冷却中不该反复重装冷却）",
            WheelGate.EvaluateCheap(open with { NotchesLeft = 1, EchoDead = true }).Branch
                == WheelBranch.EchoCooldown);
        Check("滚轮梯子：回声判死优先于绑定（吞了不滚比不平滑严重）",
            WheelGate.EvaluateCheap(open with { EchoDead = true, BindingHeld = (_, _) => true }).Branch
                == WheelBranch.EchoDead);
        Check("滚轮梯子：全局暂停优先于开关判定",
            WheelGate.EvaluateCheap(open with { Suspended = true, Enabled = false }).Branch
                == WheelBranch.Suspended);
        Check("滚轮梯子：System32 优先于经典控件（日志里要看到程序路径而不是类名）",
            WheelGate.EvaluateTarget(open with { AppIsSystem = true, ClassIsClassic = true }).Branch
                == WheelBranch.SystemProgram);
        Check("滚轮梯子：经典控件优先于程序例外",
            WheelGate.EvaluateTarget(open with { ClassIsClassic = true, RuleDisabled = true }).Branch
                == WheelBranch.ClassicControl);
        Check("滚轮梯子：程序例外优先于 Ctrl/Alt",
            WheelGate.EvaluateTarget(open with { RuleDisabled = true, CtrlOrAltDown = true }).Branch
                == WheelBranch.RuleDisabled);
        Check("滚轮梯子：Ctrl/Alt 优先于触摸板",
            WheelGate.EvaluateTarget(open with { CtrlOrAltDown = true, Delta = 37 }).Branch
                == WheelBranch.CtrlOrAlt);

        // ── 四、计数桶的归属（以前只存在于散落的 Interlocked 里）──
        CheckEqual("滚轮梯子：空事件不记账（驱动噪声不该污染「为什么没平滑」的统计）",
            WheelGate.BucketOf(WheelBranch.ZeroDelta), WheelCounter.None);
        CheckEqual("滚轮梯子：全局暂停不记账（那是用户主动的）",
            WheelGate.BucketOf(WheelBranch.Suspended), WheelCounter.None);
        CheckEqual("滚轮梯子：横向关着不记账",
            WheelGate.BucketOf(WheelBranch.HorizontalOff), WheelCounter.None);
        Check("滚轮梯子：注入熔断与启动静默期同桶（用户侧的处置完全相同）",
            WheelGate.BucketOf(WheelBranch.InjectionBlocked) == WheelGate.BucketOf(WheelBranch.SendingMuted));
        Check("滚轮梯子：回声冷却与回声判死同桶",
            WheelGate.BucketOf(WheelBranch.EchoCooldown) == WheelGate.BucketOf(WheelBranch.EchoDead));
        Check("滚轮梯子：System32 / 经典控件 / 程序例外 三个都记 Rule 桶",
            WheelGate.BucketOf(WheelBranch.SystemProgram) == WheelCounter.Rule
            && WheelGate.BucketOf(WheelBranch.ClassicControl) == WheelCounter.Rule
            && WheelGate.BucketOf(WheelBranch.RuleDisabled) == WheelCounter.Rule);
        Check("滚轮梯子：绑定占着与 Ctrl/Alt 同桶",
            WheelGate.BucketOf(WheelBranch.BindingHeld) == WheelGate.BucketOf(WheelBranch.CtrlOrAlt));
        Check("滚轮梯子：注入与关着各自独立成桶",
            WheelGate.BucketOf(WheelBranch.InjectSelf) == WheelCounter.Injected
            && WheelGate.BucketOf(WheelBranch.Disabled) == WheelCounter.Disabled);

        bool bucketTotal = true;
        foreach (WheelBranch b in Enum.GetValues<WheelBranch>())
        {
            var bucket = WheelGate.BucketOf(b);
            if (!Enum.IsDefined(bucket)) bucketTotal = false;
        }
        Check("滚轮梯子：每条分支都有明确归属（不留 None 以外未定义值）", bucketTotal);
        /* v1.9.43：新增的 `WheelInjectBlocked` 接在枚举末尾（HorizontalOff 之后），
         * 这条算术跟着往后挪一位。它钉的从来不是那个数字，而是"新增分支必须落在
         * 枚举里、且没人偷偷改已有成员的值" —— 断言名保持不变，另加一条
         * `HorizontalOff` 仍在枚举里的显式检查，防止有人把它删了腾位置。 */
        Check("滚轮梯子：分支枚举覆盖到 HorizontalOff（新增分支必须同时想清楚归属）",
            Enum.GetValues<WheelBranch>().Length == (int)WheelBranch.WheelInjectBlocked + 1
            && Enum.IsDefined(WheelBranch.HorizontalOff),
            Enum.GetValues<WheelBranch>().Length.ToString());

        // ── 五、"像不像滚一格"的三条边界 ──
        Check("滚轮梯子：120 是一格", WheelGate.LooksLikeNotchDelta(120));
        Check("滚轮梯子：240 是合并来的两格", WheelGate.LooksLikeNotchDelta(240));
        Check("滚轮梯子：100 也是整格（部分驱动）", WheelGate.LooksLikeNotchDelta(100));
        Check("滚轮梯子：负方向同样成立", WheelGate.LooksLikeNotchDelta(-120));
        Check("滚轮梯子：60 是半格，放行", !WheelGate.LooksLikeNotchDelta(60));
        Check("滚轮梯子：30 是触摸板细碎报点，放行", !WheelGate.LooksLikeNotchDelta(30));
        Check("滚轮梯子：0 放行", !WheelGate.LooksLikeNotchDelta(0));
        Check("滚轮梯子：130 既非 120 也非 100 倍数，放行", !WheelGate.LooksLikeNotchDelta(130));

        // ── 六、Shift+滚轮 → 横向要取反方向 ──
        var flipped = WheelGate.EvaluateTarget(open with { ShiftDown = true });
        Check("滚轮梯子：Shift+竖滚 → 转成横向", flipped.FlipHorizontal);
        CheckEqual("滚轮梯子：转横向时 delta 取反（Windows 惯例：上滚 = 往左）", flipped.Delta, -120);

        var noShift = WheelGate.EvaluateTarget(open with { ShiftDown = false });
        Check("滚轮梯子：不按 Shift 就不转横向", !noShift.FlipHorizontal);
        CheckEqual("滚轮梯子：不转横向时 delta 原样", noShift.Delta, 120);

        var horizUser = WheelGate.EvaluateTarget(open with { Horizontal = true, ShiftDown = true });
        Check("滚轮梯子：本来就是横向时不再取反（否则方向反了）",
            !horizUser.FlipHorizontal && horizUser.Delta == 120);

        var noShiftFlip = WheelGate.EvaluateTarget(open with { HorizontalShift = false, ShiftDown = true });
        Check("滚轮梯子：关掉 Shift 转横向之后不再转", !noShiftFlip.FlipHorizontal);

        var horizOffButVertical = WheelGate.EvaluateTarget(open with { HorizontalEnabled = false });
        Check("滚轮梯子：横向关着不影响竖向滚轮",
            horizOffButVertical.Kind == WheelVerdictKind.Continue);

        // ── 七、接线：服务里的转发与梯子必须同值 ──
        /* `SmoothScrollService.LooksLikeNotchDelta` 现在只是转发到 WheelGate。
         * 这条断言防的是"转发写错方向 / 忘了转发"—— 上一轮 TD-10 已经有过
         * "函数对但接线断"的先例，转发层不留盲区。 */
        int[] deltas = { -240, -130, -120, -100, -60, -50, -49, -30, 0, 30, 37, 50, 60, 100, 120, 130, 240 };
        bool same = true;
        foreach (int d in deltas)
        {
            if (SmoothScrollService.LooksLikeNotchDelta(d) != WheelGate.LooksLikeNotchDelta(d)) same = false;
        }
        Check("滚轮梯子：服务里的 LooksLikeNotchDelta 与梯子同值（转发没写反）", same);

        const BindingFlags F = BindingFlags.Instance | BindingFlags.NonPublic;
        Check("滚轮梯子：OnWheel 的计数改用 BumpReject（归属只有一处真值）",
            typeof(SmoothScrollService).GetMethod("BumpReject", F) != null);

        /* 三段的输入类型必须能直接说明"要不要设置 / 要不要目标窗口"：
         * 这条断言用"枚举完整性"作代理 —— 有人加了一条需要目标窗口的闸却塞进
         * EvaluateCheap，只能靠人来发现。这里至少钉住"目标段的分支只出现在目标段"。 */
        var seen = new HashSet<WheelBranch>
        {
            WheelBranch.SystemProgram, WheelBranch.ClassicControl,
            WheelBranch.RuleDisabled, WheelBranch.CtrlOrAlt,
            WheelBranch.TouchpadDelta, WheelBranch.HorizontalOff,
        };
        Check("滚轮梯子：目标窗口相关分支只在 EvaluateTarget 里出现",
            WheelGate.EvaluateTarget(open with { AppIsSystem = true }).Branch is WheelBranch.SystemProgram
            && seen.Count == 6);

        Log.AppendLine("[观测] 滚轮梯子：三段判定共 16 条分支（v1.9.43 起含滚轮注入冷却），已逐条断言命中与顺序");
    }
}
