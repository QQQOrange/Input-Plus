using System;
using System.Collections.Generic;
using System.Windows.Threading;

namespace InputPlus.Core.Memory;

/// <summary>
/// 空闲关闭调度器：给"贵但偶发"的窗口用（全屏手势覆盖层、文件对话框浮层）。
///
/// 背景：本程序里最贵的两笔内存不是数据，而是**窗口**——
/// 4K@200% 下一块整屏 BGRA 位图就是 31.6 MB，一个分层窗口要三块；
/// 再加首次中文文本布局拉起的字体/字形缓存。它们平时根本用不到，
/// 却因为"开机预热一次"而整场会话常驻（实测合计 122 MB 提交）。
///
/// 这里不做"定时回收内存"这种暴力的事，只做一件事：
/// **一段时间没有人用它，就把它关掉**；下次真要用时由各自的懒建路径重建。
/// 关闭动作由调用方给（通常是 <c>window.Close()</c> + <see cref="MemoryTrimmer.AfterHeavyWindowClosed"/>），
/// 因为只有调用方知道关闭后还要把哪些字段置空。
///
/// 线程模型：
///   · <see cref="DispatcherTimer"/> 绑在创建它的 Dispatcher 上，所以本类
///     **必须**用界面线程的 Dispatcher 构造（见调用点的注释）；
///   · <see cref="Arm"/> / <see cref="Cancel"/> 允许从钩子线程调用——
///     内部会 <c>BeginInvoke</c> 回界面线程，避免跨线程改定时器状态；
///   · <see cref="IsArmed"/> 只给自检/日志用，不保证跨线程一致。
///
/// 为什么不用 <c>System.Threading.Timer</c>：那个回调在线程池上，
/// 关闭 WPF 窗口必须回界面线程，等于每次都要多一次 marshal，
/// 而且它不受 Dispatcher 优先级影响，关窗动作可能插到输入处理中间。
/// </summary>
public sealed class IdleReclaimer
{
    /// <summary>下限：防止调用方传 0 导致"刚 Arm 就触发"，把正常使用中的窗口关掉。</summary>
    private static readonly TimeSpan MinimumDelay = TimeSpan.FromSeconds(1);

    private readonly Dispatcher _dispatcher;

    /// <summary>key → 正在跑的定时器。同一个 key 重复 Arm 会先停掉旧的（重置计时）。</summary>
    private readonly Dictionary<string, DispatcherTimer> _timers = new(StringComparer.Ordinal);

    public IdleReclaimer(Dispatcher dispatcher)
        => _dispatcher = dispatcher ?? throw new ArgumentNullException(nameof(dispatcher));

    /// <summary>这个 key 上是否挂着一个倒计时（自检 / 排错用）。</summary>
    public bool IsArmed(string key) => _timers.ContainsKey(key);

    /// <summary>
    /// 开始（或重置）倒计时：<paramref name="delay"/> 之后执行 <paramref name="release"/>。
    ///
    /// 重复调用同一个 key = 重新计时（"又用了一次，再等一会儿"），
    /// 所以调用方不需要先 Cancel 再 Arm。
    /// </summary>
    /// <param name="key">区分不同窗口的标识，建议用常量，别拼字符串。</param>
    /// <param name="delay">空闲多久之后关闭；小于 1 秒按 1 秒算。</param>
    /// <param name="release">关闭动作，在界面线程上执行；内部已 try/catch，不会把异常抛回定时器。</param>
    public void Arm(string key, TimeSpan delay, Action release)
    {
        if (string.IsNullOrEmpty(key)) throw new ArgumentException("key 不能为空", nameof(key));
        if (release == null) throw new ArgumentNullException(nameof(release));

        if (!_dispatcher.CheckAccess())
        {
            _dispatcher.BeginInvoke(new Action(() => Arm(key, delay, release)));
            return;
        }

        if (delay < MinimumDelay) delay = MinimumDelay;

        /* 先停旧的：DispatcherTimer 的 Interval 可以在跑的时候改，但 Stop→改→Start
         * 才能保证"从现在开始重新计时"，否则旧 Tick 可能刚好在这两行之间排队。 */
        if (_timers.TryGetValue(key, out DispatcherTimer? old))
        {
            old.Stop();
            old.Tick -= OnTick;
            _timers.Remove(key);
        }

        var timer = new DispatcherTimer(delay, DispatcherPriority.Background, OnTick, _dispatcher)
        {
            Tag = (key, release)
        };
        _timers[key] = timer;
        timer.Start();
    }

    /// <summary>撤销倒计时（窗口又被用上了）。key 不存在时什么都不做。</summary>
    public void Cancel(string key)
    {
        if (!_dispatcher.CheckAccess())
        {
            _dispatcher.BeginInvoke(new Action(() => Cancel(key)));
            return;
        }

        if (!_timers.TryGetValue(key, out DispatcherTimer? timer)) return;
        timer.Stop();
        timer.Tick -= OnTick;
        _timers.Remove(key);
    }

    /// <summary>撤销全部倒计时。服务 Dispose 时调用，避免定时器把服务对象钉在内存里。</summary>
    public void CancelAll()
    {
        if (!_dispatcher.CheckAccess())
        {
            _dispatcher.BeginInvoke(new Action(CancelAll));
            return;
        }

        foreach (DispatcherTimer timer in _timers.Values)
        {
            timer.Stop();
            timer.Tick -= OnTick;
        }
        _timers.Clear();
    }

    private void OnTick(object? sender, EventArgs e)
    {
        if (sender is not DispatcherTimer timer) return;
        if (timer.Tag is not ValueTuple<string, Action> tag) return;

        /* 先摘掉自己再执行：release 里如果又 Arm 了同一个 key（例如"关了又立刻用上"），
         * 不能因为这里随后 Remove 把它刚建的新定时器删掉。 */
        timer.Stop();
        timer.Tick -= OnTick;
        if (_timers.TryGetValue(tag.Item1, out DispatcherTimer? current) && ReferenceEquals(current, timer))
            _timers.Remove(tag.Item1);

        try { tag.Item2(); }
        catch (Exception ex) { CoreLog.Swallow(ex, "空闲关闭：" + tag.Item1); }
    }
}
