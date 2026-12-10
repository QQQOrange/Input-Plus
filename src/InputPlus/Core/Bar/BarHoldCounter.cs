using System.Threading;

namespace InputPlus.Core.Bar;

/// <summary>
/// 计数式"钉住"（pin / hold）信号：横条在面板开着期间不许自动收起。
///
/// ## 为什么不是 bool
///
/// v1.8.15 用的是 <c>bool _holdOpen</c>，而持有者其实**已经有两个**：
/// <list type="bullet">
///   <item><see cref="BarService.OnGridRequested"/> 开窗前 acquire 一次；</item>
///   <item><see cref="BarGridWindow"/> 自己构造时也 acquire 一次（它才是真正知道
///         "我什么时候关"的那一方）；</item>
/// </list>
/// 而释放只有窗口 <c>Closed</c> 一次。bool 语义下"先放手的人把后放手的也放掉了"，
/// 今天没炸纯粹是因为多 acquire 一次在 bool 下看不出来 —— 一旦有一天真的出现
/// "两处各 release 一次"，先 release 的那次就把横条提前放走了。
///
/// ## 语义
///
/// <list type="bullet">
///   <item><see cref="Acquire"/>：计数 +1，返回新值；</item>
///   <item><see cref="Release"/>：计数 −1，**下限 0**（多余的 Release 无害）；</item>
///   <item><see cref="IsHeld"/>：计数 &gt; 0，回到 0 才恢复自动收起；</item>
///   <item><see cref="Reset"/>：强制归零（窗口被强杀 / 撑不住时的兜底）。</item>
/// </list>
///
/// 纯逻辑、无 WPF 依赖，所以自检可以直接把它 Acquire/Release 到负数区间去验。
/// 计数用 <see cref="Interlocked"/> 维护：正常路径全在 UI 线程，
/// 但"关窗"可能发生在别的线程（<c>Closed</c> 事件由谁派发不由我们决定），
/// 一次 <c>int</c> 上的竞态就够产生"横条永远收不起来"这种极难复现的 bug。
/// </summary>
public sealed class BarHoldCounter
{
    private int _count;

    /// <summary>当前持有者数量。永远不会小于 0。</summary>
    public int Count => Volatile.Read(ref _count);

    /// <summary>现在是不是被钉住了（&gt; 0 即钉住）。</summary>
    public bool IsHeld => Count > 0;

    /// <summary>登记一个持有者。返回登记之后的计数。</summary>
    public int Acquire()
    {
        int value = Interlocked.Increment(ref _count);
        /* 理论上不会走到 0 以下（Increment 只会往上），但计数器被 Reset 与 Acquire
         * 交错时可能是负数起点 —— 夹一次，读出来的 Count 就永远是可信的。 */
        if (value < 0)
        {
            Interlocked.Exchange(ref _count, 0);
            return 0;
        }
        return value;
    }

    /// <summary>
    /// 释放一个持有者。返回释放之后的计数。
    /// **下限 0**：多余的 Release 不该把计数推到负数（否则后面那次 Acquire
    /// 只能把它拉回 0，<see cref="IsHeld"/> 依然是 false，横条会提前被放走）。
    /// </summary>
    public int Release()
    {
        while (true)
        {
            int current = Volatile.Read(ref _count);
            if (current <= 0)
            {
                /* 已经归零：直接把它钉在 0（顺手修掉可能存在的负值），
                 * 但不做减法 —— 负数计数是最难查的那种状态。 */
                Interlocked.CompareExchange(ref _count, 0, current);
                return 0;
            }

            if (Interlocked.CompareExchange(ref _count, current - 1, current) == current)
            {
                return current - 1;
            }
            /* 被别人改过：重试。持有者最多两三个，实际上一次就成功。 */
        }
    }

    /// <summary>强制归零。窗口被强杀、或宿主退出时用，避免"下场打开就收不起来"。</summary>
    public void Reset() => Interlocked.Exchange(ref _count, 0);
}
