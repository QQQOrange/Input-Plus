using System;
using System.Threading;

namespace InputPlus.Core.Input;

/// <summary>
/// "第几代载体线程"的账本 —— 每个 backend 实例一份，**不再跨拓扑共享**。
///
/// ## 为什么需要它
///
/// `Stop()` 的 `Join(3000)` 超时之后 `Start()` 照样会拉起下一条线程（不能"等不到就
/// 放弃安装"，那等于把钩子彻底弄没），于是"旧线程还在跑、新线程已经装好"是真实状态。
/// 旧线程收尾时无条件写 `_running = false; _threadId = 0;` 等于**把新一代直接打死**：
/// 新线程的循环立刻退出、看门狗从此空转、`EnsureNativePump` 还报"已重建"，
/// 而句柄非零、界面全绿、一个键都收不到，只能重启进程。
///
/// 判据本身只有一条（<see cref="KeyboardHook.ShouldClearLifecycle"/>）：
/// 退出者只有在**自己仍是当前代**时才有资格清生命周期字段。
/// 这个类把"加号 / 判代 / 清账"三步收在一处，于是
///   ① 三条 backend 用的是同一个判据（不会各写一套极性）；
///   ② 自检能**真的**跑两代出来断言"旧代收尾不影响新代"，
///      而不是只喂两个数字给一个纯函数（纯函数测不出"谁在写"）。
///
/// 注意：代次跟着 backend 实例走，所以"上一次拓扑的线程"根本不是同一个账本 ——
/// 它连写都写不到新一代身上。这是比代次闸更彻底的一层隔离。
/// </summary>
internal sealed class HookRunGeneration
{
    private int _gen;

    /// <summary>当前代次（0 = 还没起过任何载体）。</summary>
    internal int Current => Volatile.Read(ref _gen);

    /// <summary>
    /// 拉起一代新的，返回它的代次。
    ///
    /// **必须先加再起线程** —— 反过来的话旧线程可能在"新一代已经加过"之前就把状态清掉。
    /// </summary>
    internal int Next() => Interlocked.Increment(ref _gen);

    /// <summary>这条线程/这个泵还是不是当前这一代。</summary>
    internal bool IsCurrent(int gen) => Volatile.Read(ref _gen) == gen;

    /// <summary>
    /// 收尾专用：只有**当前代**才执行 <paramref name="clearLifecycle"/>，返回是否执行了。
    ///
    /// 旧代返回 false 且**一个字都不写** —— 这就是"旧代收尾不影响新代"的可执行定义。
    /// </summary>
    internal bool ClearIfCurrent(int gen, Action clearLifecycle)
    {
        if (!KeyboardHook.ShouldClearLifecycle(gen, Volatile.Read(ref _gen))) return false;
        clearLifecycle();
        return true;
    }
}
