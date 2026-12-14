using System;
using InputPlus.Core.Interop;

namespace InputPlus.Core.Scroll;

/// <summary>
/// 平滑滚动的**帧节拍**：把"每隔 16 毫秒醒一次"变成"每一帧落在屏幕刷新的同一条边界上"。
///
/// ## 以前为什么只是"看起来还行"
///
/// `SmoothScrollService` 以前是这么算帧的：起手时 `_nextFrameTick = now + interval`，
/// 之后每帧 `_nextFrameTick += interval`（这本身是对的 —— 它就是防累积漂移）。
/// 问题在**起点**：`now` 是"用户滚了第一格"的那一刻，和显示器的垂直同步毫无关系。
/// 于是这一整段动画的每一帧都落在 vblank 之后的某个随机相位上：
///
/// - 相位偏早：注入的滚轮到达时，目标程序这一帧已经画完了 → 要等下一帧 → 整体慢半拍；
/// - 相位偏晚：这一帧刚渲染完就被注入 → 立即触发一次新的布局 → 视觉上是"顿一下"。
///
/// 60Hz 上这两件事都不是灾难（16ms 里总有一半能踩上），所以这个毛病一直被描述成
/// "高刷屏上不够丝滑"而不是"坏了"。144Hz 上帧窗只有 7ms，相位错误的命中率掉到一半以下，
/// 台阶感就浮出来了 —— 这才是"高刷屏反而更不平滑"的真正机制，
/// 而不是"帧切得不够细"（那件事上一轮已经用 <see cref="IntervalForHz"/> 处理过了）。
///
/// ## 现在怎么做
///
/// 起手时**问一次**合成器"下一次 vblank 在哪"（`DwmFlush` 阻塞到它发生），
/// 记下这个时刻，之后所有帧的目标时刻都按它取同余 —— 相位就锁住了。
///
/// ⚠ **只在起手时问一次**，不是每帧都 `DwmFlush`。每帧都问的代价是
/// 定时器回调里阻塞一整个帧间隔：等于把节拍交给合成器，一旦 DWM 卡一下，
/// 整段动画跟着卡，而且定时器线程被占住会影响别的回调。
/// 起手问一次 + 纯算术对齐，拿到同样的相位，代价是一次 <see cref="WaitVblank"/>。
///
/// ⚠ 拿不到相位时（远程桌面、DWM 被关、`dwmapi.dll` 加载失败）**必须照旧跑**。
/// 所以这里每个入口都是"拿不到就返回一个诚实的 false"，由调用方退回自由跑。
/// 平滑滚动宁可相位错，也不能因为没有合成器就整个停掉。
///
/// 所有算术都是**纯函数**，自检直接喂假时刻断言，不需要真的等 vblank。
/// </summary>
internal static class FrameClock
{
    /// <summary>上限 16ms ≈ 60Hz。再慢就会丢经典控件的 `delta / 120` 整数除法（见 IntervalForHz）。</summary>
    internal const int MaxIntervalMs = 16;

    /// <summary>下限 6ms ≈ 165Hz。再快既超出刷新率、又把每帧位移压到会被丢掉的量级。</summary>
    internal const int MinIntervalMs = 6;

    /// <summary>探不到刷新率时的假定值。</summary>
    internal const int DefaultHz = 60;

    /// <summary>合法刷新率的下限。低于它（0 = 未知、1 = 默认）一律按 <see cref="DefaultHz"/>。</summary>
    internal const int MinPlausibleHz = 20;

    /// <summary>合法刷新率的上限。驱动乱报（如 1000）时按 <see cref="DefaultHz"/>。</summary>
    internal const int MaxPlausibleHz = 360;

    /// <summary>
    /// `GetDeviceCaps(VREFRESH)` 的结果归一成可信刷新率。
    ///
    /// 纯函数。两个必须挡掉的区间：`0` 和 `1` 是 GDI 的"未知/默认"哨兵值 ——
    /// 直接拿去做 `1000 / hz` 会除零，而 `1` 会算出 1000ms 一帧（动画等于停了）。
    /// </summary>
    internal static int NormalizeHz(int hz)
        => hz is >= MinPlausibleHz and <= MaxPlausibleHz ? hz : DefaultHz;

    /// <summary>
    /// 刷新率 → 帧间隔（毫秒，clamp 到 <see cref="MinIntervalMs"/>..<see cref="MaxIntervalMs"/>）。
    ///
    /// 纯函数。clamp 的两端都有物理理由，不是随手写的：
    /// · 上限 16：Windows 的经典控件（EDIT / ListBox / 老 listview）把滚轮量做
    ///   `delta / 120` 的**整数除法**，一帧推不到 120 就被丢掉 —— 帧切太细等于滚不动；
    /// · 下限 6：6ms 已是 165Hz，再快就超出显示器能呈现的帧数，纯属空转。
    /// </summary>
    internal static int IntervalForHz(int hz)
    {
        int ms = (int)Math.Round(1000.0 / NormalizeHz(hz));
        return Math.Clamp(ms, MinIntervalMs, MaxIntervalMs);
    }

    /// <summary>
    /// 非负取模（C# 的 `%` 对负数返回负值，这里不能用）。
    /// </summary>
    internal static long Mod(long a, long m)
    {
        if (m <= 0) return 0;
        long r = a % m;
        return r < 0 ? r + m : r;
    }

    /// <summary>
    /// 把"下一帧应该在哪"对齐到 vblank 的同余类上：返回值满足
    /// `(返回值 - phase) % interval == 0` 且**严格大于** <paramref name="nowMs"/>。
    ///
    /// 纯函数。<paramref name="phaseMs"/> 是**任意一次**观测到的 vblank 时刻
    /// （绝对值本身没有意义，只有它模 interval 的余数有意义）。
    ///
    /// 三个退化情形都必须给出"能跑"的结果，不能返回 now 本身：
    /// interval ≤ 0 → now + 1（避免调用方 `Change(0)` 把定时器变成自转）；
    /// 算出来正好等于 now → 推迟一整帧（否则第一次回调立刻触发，相位反而错开）。
    /// </summary>
    internal static long AlignTick(long nowMs, int intervalMs, long phaseMs)
    {
        if (intervalMs <= 0) return nowMs + 1;
        long delta = intervalMs - Mod(nowMs - phaseMs, intervalMs);
        if (delta <= 0) delta += intervalMs;
        return nowMs + delta;
    }

    /// <summary>
    /// 节拍自校正：下一帧排在上一个**目标**时刻 + 一个间隔，而不是"从现在起 N 毫秒"。
    ///
    /// 纯函数。后者（从现在起算）会把每次回调的延迟一路累加 —— 定时器只会晚不会早，
    /// 于是整段动画越来越慢、帧间距忽长忽短，表现正是"看着在动但就是不丝滑"。
    /// 落后超过一整帧时不再补帧（连发只会让画面更抖），重新从现在对齐。
    /// </summary>
    internal static long CatchUpTarget(long lastTargetMs, long nowMs, int intervalMs)
    {
        if (intervalMs <= 0) return nowMs + 1;
        long next = lastTargetMs + intervalMs;
        return next <= nowMs ? nowMs + intervalMs : next;
    }

    /// <summary>
    /// 等下一次 vblank，返回"它发生的时刻"（毫秒，同一个时钟基准）。
    ///
    /// 调用方传进来的 <paramref name="clock"/> 用来打时间戳 —— 不用 `Stopwatch` 自带的，
    /// 是因为节拍要用和 `ScrollClock.NowMs` **同一个基准**，两套基准混用会把相位算错。
    ///
    /// 失败（合成器不在、远程桌面、dll 缺失）返回 false —— 调用方必须能照旧跑。
    /// 这是本类唯一的非纯入口，所以**它不参与自检的算术断言**，只做"不会抛"的断言。
    /// </summary>
    internal static bool TryMeasureVblank(out long phaseMs, Func<long> clock)
    {
        phaseMs = 0;
        try
        {
            if (NativeMethods.DwmFlush() != 0) return false;
            phaseMs = clock();
            return true;
        }
        catch
        {
            /* dwmapi.dll 在 Server Core / 精简系统上可能整个不存在（DllNotFound）。
             * 抛出去会打断整段动画的起手 —— 那等于"没有合成器的机器上平滑滚动失效"，
             * 而合成器只管相位，不该管生死。 */
            return false;
        }
    }
}
