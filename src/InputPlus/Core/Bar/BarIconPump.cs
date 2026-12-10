using System;
using System.Collections.Generic;
using System.Windows.Media.Imaging;
using System.Windows.Threading;

namespace InputPlus.Core.Bar;

/// <summary>
/// 分批图标解码队列。
///
/// ## 为什么需要它
///
/// 面板首屏要摆 ~44 张图，而一张 webp 要走「Rust 解码 → PNG 重编码 → WPF 帧解码」
/// 三步。同步做完 44 张必然冲破 200ms 的首屏红线；而"首屏"是用户点完 <c>≡</c>
/// 之后唯一的体感指标。
///
/// 这里把解码摊到 16ms 一档、每档最多 <see cref="BarTokens.Pump.Batch"/> 张，
/// 期间 UI 线程照常响应。于是两件事解耦了：
/// <b>面板可见</b>（第一帧就有，格子画字母徽标）与 <b>图标就绪</b>（100~200ms 内填满）。
///
/// ## 为什么不开后台线程
///
/// <see cref="BarCatalog.IconFor"/> 里含 <c>RenderTargetBitmap</c> / <c>FormattedText</c>
/// （字母徽标与动作图标），跨线程创建视觉对象是另一类坑（必须 Freeze、
/// 且 Dispatcher 亲和性会让它偶发抛）。而 <see cref="BarCatalog"/> 的图标缓存
/// 已经带锁、命中时零成本 —— 开线程能省的只有几十毫秒，不值得换一类 bug。
///
/// ## 去重
///
/// 同一个 <c>key</c> 重复入队只保留第一次。理由：滚动时同一颗格子会被
/// 反复 <c>RequestVisibleIcons</c> 扫到，不去重就是"同一张图排 20 次队"，
/// 而每次的 <c>done</c> 回调都把同一个 <c>BitmapSource</c> 塞回同一个格子。
/// </summary>
public sealed class BarIconPump : IDisposable
{
    private sealed class Entry
    {
        internal string Key = "";
        internal Func<BitmapSource?>? Load;
        internal Action<BitmapSource?>? Done;
    }

    private readonly Dispatcher _dispatcher;
    private readonly int _batch;
    private readonly int _tickMs;

    private readonly Queue<Entry> _queue = new();
    private readonly HashSet<string> _queued = new(StringComparer.Ordinal);
    private DispatcherTimer? _timer;
    private bool _disposed;

    /// <summary>
    /// 造一个泵。<paramref name="dispatcher"/> 必须与之后触发 <c>done</c> 的线程一致
    /// —— 正常路径就是窗口所在的 UI 线程。
    /// </summary>
    public BarIconPump(Dispatcher dispatcher, int batch = BarTokens.Pump.Batch, int tickMs = BarTokens.Pump.TickMs)
    {
        _dispatcher = dispatcher ?? throw new ArgumentNullException(nameof(dispatcher));
        _batch = batch > 0 ? batch : BarTokens.Pump.Batch;
        _tickMs = tickMs > 0 ? tickMs : BarTokens.Pump.TickMs;
    }

    /// <summary>还有多少张没解（去重之后的数量）。</summary>
    public int Pending => _queue.Count;

    /// <summary>
    /// 入队。<paramref name="load"/> 与 <paramref name="done"/> 都在 UI 线程上跑
    /// （读盘也在 UI 线程 —— 图标都是本地小文件，且已有缓存，不引线程）。
    /// </summary>
    public void Enqueue(string key, Func<BitmapSource?> load, Action<BitmapSource?> done)
    {
        if (_disposed) return;
        if (string.IsNullOrEmpty(key)) return;
        if (load == null) return;
        if (!_queued.Add(key)) return;

        _queue.Enqueue(new Entry { Key = key, Load = load, Done = done });
        EnsureTimer();
    }

    /// <summary>
    /// 清空待办（换筛选 / 关窗时调）。
    ///
    /// 必须清：用户点了「网页」之后，还在队列里的那批"全部视图"的格子已经不在
    /// 列表里了，继续给它们解图是纯浪费 —— 而且回调会把图塞回一个已经脱离
    /// 视觉树的 <c>BarCellTile</c>，那属于"看不见但占着内存"。
    /// </summary>
    public void Clear()
    {
        _queue.Clear();
        _queued.Clear();
        StopTimer();
    }

    /// <summary>
    /// 自检用：立刻排空一批（不依赖计时器）。返回本次真的解了几张。
    ///
    /// <paramref name="max"/> 默认 <see cref="int.MaxValue"/>，也就是"一次排空全部"。
    /// </summary>
    internal int DrainOnceForTest(int max = int.MaxValue)
    {
        int limit = max <= 0 ? 0 : Math.Min(max, _batch);
        return Drain(limit);
    }

    /// <summary>真排空（计时器每一档调它，自检那条路也调它）。</summary>
    private int Drain(int limit)
    {
        if (limit <= 0) return 0;

        int done = 0;
        while (done < limit && _queue.Count > 0)
        {
            Entry entry = _queue.Dequeue();
            _queued.Remove(entry.Key);

            BitmapSource? icon = null;
            try
            {
                icon = entry.Load?.Invoke();
            }
            catch (Exception ex)
            {
                /* 单张图解不出来不该让整队停摆：回调收到 null，
                 * 格子继续画字母徽标（模板本来就支持），日志留一行。 */
                CoreLog.Swallow(ex, "面板图标解码 " + entry.Key);
                icon = null;
            }

            try
            {
                entry.Done?.Invoke(icon);
            }
            catch (Exception ex)
            {
                CoreLog.Swallow(ex, "面板图标回填 " + entry.Key);
            }
            done++;
        }

        if (_queue.Count == 0) StopTimer();
        return done;
    }

    private void EnsureTimer()
    {
        if (_disposed) return;
        if (_timer == null)
        {
            _timer = new DispatcherTimer(DispatcherPriority.Background, _dispatcher)
            {
                Interval = TimeSpan.FromMilliseconds(_tickMs),
            };
            _timer.Tick += (_, _) => Drain(_batch);
        }
        if (!_timer.IsEnabled) _timer.Start();
    }

    private void StopTimer()
    {
        if (_timer != null && _timer.IsEnabled) _timer.Stop();
    }

    /// <summary>停计时器 + 清队列。窗口关掉时必须调，否则计时器会一直活着。</summary>
    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        try { StopTimer(); } catch (Exception ex) { CoreLog.Swallow(ex, "停图标泵计时器"); }
        _queue.Clear();
        _queued.Clear();
        _timer = null;
    }
}
