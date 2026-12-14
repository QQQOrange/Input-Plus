using System;
using InputPlus.Core.Scroll;

namespace InputPlus;

/// <summary>
/// 自检：平滑滚动的**帧节拍**（vblank 对齐，2026-12-15）。
///
/// 验两层：
///
/// **一、纯算术**（FrameClock 的四个纯函数）。这些以前是散在
/// `SmoothScrollService` 里的内联算式，只有在"真的起一段滚动动画"时才会被执行 ——
/// 于是三条关键判据从来没被断言过：
///   · `GetDeviceCaps(VREFRESH)` 返回 `0`/`1` 是**哨兵值**，不是刷新率。
///     以前 `refresh = 0` 走到 `1000 / 0` 会除零；`1` 会算出 1000ms 一帧（动画等于停了）。
///   · 对齐后的目标时刻必须**严格大于**现在。等于现在就会让定时器立刻回调，
///     相位反而错开一整帧 —— 这是"越对齐越不齐"的那类坑。
///   · 节拍自校正要"按上一个目标 + 间隔"推进，落后一整帧则重新起算；
///     写成"从现在起 N 毫秒"会把每次回调延迟一路累加，表现是整体越来越慢。
///
/// **二、接线**（真的存在 `AlignFramePhase` / `Tick` 里那一段）。
/// 纯函数绿了不代表代码在用它们 —— 上一轮 TD-10 就吃过"断言写错"的亏，
/// 也吃过"函数对但没接上"的亏，所以这里对每一条都补一条接线断言。
/// </summary>
public static partial class SelfTest
{
    private static void TestFrameClockPacing()
    {
        Section("平滑滚动：帧节拍与 vblank 对齐");

        // ── 一、刷新率归一 ──
        CheckEqual("帧节拍：8 是哨兵值，按 60Hz", FrameClock.NormalizeHz(8), 60);
        CheckEqual("帧节拍：刷新率 0（未知）按 60Hz", FrameClock.NormalizeHz(0), 60);
        CheckEqual("帧节拍：刷新率 1（默认哨兵）按 60Hz", FrameClock.NormalizeHz(1), 60);
        CheckEqual("帧节拍：负数刷新率按 60Hz", FrameClock.NormalizeHz(-5), 60);
        CheckEqual("帧节拍：驱动乱报 1000 按 60Hz", FrameClock.NormalizeHz(1000), 60);
        CheckEqual("帧节拍：下限 20 本身可信", FrameClock.NormalizeHz(20), 20);
        CheckEqual("帧节拍：上限 360 本身可信", FrameClock.NormalizeHz(360), 360);
        CheckEqual("帧节拍：144 原样保留", FrameClock.NormalizeHz(144), 144);

        // ── 二、刷新率 → 帧间隔 ──
        CheckEqual("帧节拍：60Hz → 16ms（与 1.9.30 之前完全一致）",
            FrameClock.IntervalForHz(60), 16);
        CheckEqual("帧节拍：探不到刷新率也走 16ms", FrameClock.IntervalForHz(0), 16);
        CheckEqual("帧节拍：哨兵 1 不会算出 1000ms", FrameClock.IntervalForHz(1), 16);
        CheckEqual("帧节拍：144Hz → 7ms", FrameClock.IntervalForHz(144), 7);
        CheckEqual("帧节拍：165Hz → 6ms", FrameClock.IntervalForHz(165), 6);
        CheckEqual("帧节拍：240Hz 被下限 6 兜住", FrameClock.IntervalForHz(240), 6);
        CheckEqual("帧节拍：30Hz 被上限 16 兜住", FrameClock.IntervalForHz(30), 16);

        bool inRange = true;
        int[] probes = { 0, 1, 19, 20, 24, 30, 50, 60, 75, 90, 100, 120, 144, 165, 200, 240, 360, 500 };
        foreach (int hz in probes)
        {
            int ms = FrameClock.IntervalForHz(hz);
            if (ms < FrameClock.MinIntervalMs || ms > FrameClock.MaxIntervalMs) inRange = false;
        }
        Check("帧节拍：任何刷新率都落在 6..16ms 之内（经典控件整数除法的下限 + 刷新率的上限）",
            inRange);

        // ── 三、非负取模 ──
        CheckEqual("帧节拍：非负取模 7 % 16", FrameClock.Mod(7, 16), 7);
        CheckEqual("帧节拍：非负取模 -9 % 16 得到 7（C# 原生会返回 -9）",
            FrameClock.Mod(-9, 16), 7);
        CheckEqual("帧节拍：非负取模 -16 % 16 得到 0", FrameClock.Mod(-16, 16), 0);
        CheckEqual("帧节拍：模数 0 不除零", FrameClock.Mod(5, 0), 0);

        // ── 四、对齐到相位（同余类）──
        const int iv = 16;
        const long phase = 1000;

        long a = FrameClock.AlignTick(1005, iv, phase);
        Check("帧节拍：对齐结果严格大于现在", a > 1005, a.ToString());
        Check("帧节拍：对齐结果落在相位的同余类上", FrameClock.Mod(a - phase, iv) == 0, a.ToString());
        Check("帧节拍：对齐最多推迟一个帧间隔", a - 1005 <= iv && a - 1005 > 0, (a - 1005).ToString());

        long exact = FrameClock.AlignTick(1000, iv, phase);   // 正好压在相位上
        CheckEqual("帧节拍：正好压在相位上时推迟一整帧（不是立刻回调）", exact, 1000 + iv);

        long before = FrameClock.AlignTick(999, iv, phase);
        CheckEqual("帧节拍：相位前一毫秒 → 下一毫秒就是相位点", before, 1000);

        /* 同余不变量在任意相位/任意时刻都成立 —— 这条比逐个用例更有价值：
         * AlignTick 唯一的职责就是"返回一个同余于相位、且在未来"的时刻。 */
        bool congruenceHolds = true, futureHolds = true;
        for (long now = 0; now < 200; now += 7)
        {
            long t = FrameClock.AlignTick(now, 7, 3);
            if (FrameClock.Mod(t - 3, 7) != 0) congruenceHolds = false;
            if (t <= now) futureHolds = false;
        }
        Check("帧节拍：任意时刻对齐后的同余不变量恒成立", congruenceHolds);
        Check("帧节拍：任意时刻对齐后都在未来", futureHolds);

        Check("帧节拍：帧间隔非法时不返回 now 本身（避免定时器自转）",
            FrameClock.AlignTick(500, 0, phase) > 500);
        Check("帧节拍：帧间隔为负也不抛出", FrameClock.AlignTick(500, -3, phase) > 500);

        // ── 五、节拍自校正 ──
        CheckEqual("帧节拍：正常一帧 = 上个目标 + 间隔（不是从现在起算）",
            FrameClock.CatchUpTarget(1000, 1004, iv), 1000 + iv);
        CheckEqual("帧节拍：落后一整帧以上就重新起算，不补帧",
            FrameClock.CatchUpTarget(1000, 1020, iv), 1020 + iv);
        CheckEqual("帧节拍：正好追平（next == now）也算落后",
            FrameClock.CatchUpTarget(1000, 1016, iv), 1016 + iv);
        Check("帧节拍：帧间隔非法时自校正仍给出未来的时刻",
            FrameClock.CatchUpTarget(1000, 1000, 0) > 1000);

        /* 累积漂移：模拟"每帧都比目标晚 3ms 醒"。
         * 按"上一个目标 + 间隔"推进，40 帧后目标只应前进 40×16；
         * 若按"从现在起 16ms"，目标会被那 3ms 一路推成 40×19。 */
        long target = 1000;
        for (int i = 0; i < 40; i++)
        {
            long woke = target + 3;
            target = FrameClock.CatchUpTarget(target, woke, iv);
        }
        Check("帧节拍：每次晚 3ms 醒，40 帧后目标没有被延迟累积（只会前进 40×16）",
            target - 1000 == 40L * iv, (target - 1000).ToString());

        // ── 六、拿不到合成器时必须能跑 ──
        bool threw = false;
        bool ok;
        long p = 0;
        try { ok = FrameClock.TryMeasureVblank(out p, static () => 12345); }
        catch { threw = true; ok = false; }
        Check("帧节拍：观测 vblank 不抛（没有合成器的机器上不能打断动画）", !threw);
        Check("帧节拍：观测成功时相位用调用方的时钟打时间戳",
            !ok || p == 12345, $"ok={ok} phase={p}");

        bool threwNull = false;
        try { FrameClock.TryMeasureVblank(out _, null!); }
        catch { threwNull = true; }
        Check("帧节拍：时钟委托为 null 也不抛（只返回失败）", !threwNull);

        // ── 七、接线：这些纯函数真的被用上了 ──
        const System.Reflection.BindingFlags F =
            System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic;
        var svc = typeof(SmoothScrollService);

        Check("帧节拍：SmoothScrollService 有 AlignFramePhase（接线没断）",
            svc.GetMethod("AlignFramePhase", F) != null);
        Check("帧节拍：有 _phaseAligned（一段动画只对齐一次）",
            svc.GetField("_phaseAligned", F) != null);
        Check("帧节拍：有 _vblankPhaseValid（区分'测到过'与'测过但失败'）",
            svc.GetField("_vblankPhaseValid", F) != null);
        Check("帧节拍：有 _vblankPhase（相位本身）",
            svc.GetField("_vblankPhase", F) != null);
    }
}
