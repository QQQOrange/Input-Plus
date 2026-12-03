using System;
using System.IO;
using System.Windows.Threading;
using InputPlus.Core.Caching;
using InputPlus.Core.Memory;
using InputPlus.Core.Qbar;

namespace InputPlus;

/// <summary>
/// 自检：内存回收相关的三块"可脱离界面验证"的逻辑。
///
/// 为什么单独一组：
///   2026-12-03 这轮内存优化把"什么时候关窗口"从"永久预热"改成了
///   "空闲关闭 + 按需重建"。这类逻辑一旦写错，表现是**功能静默消失**
///   （覆盖层关掉后再也画不出来、浮层关掉后再也不出现），而单靠手动点几下
///   很难覆盖到"关掉之后再用一次"这条路径。所以把三个纯逻辑点钉进自检：
///     · <see cref="IdleReclaimer"/>：计时/撤销/静默失效；
///     · <see cref="LruCache{TKey,TValue}"/>：淘汰顺序与"缓存 null 也算命中"；
///     · <see cref="IndexHousekeeping"/>：删副本的判据（这条写宽了会删用户数据）。
/// </summary>
public static partial class SelfTest
{
    /// <summary>
    /// 空闲关闭调度器：Arm → 到点执行 → 自动撤销；Cancel / CancelAll 能拦住执行。
    ///
    /// 这里真的等一次 1 秒（<see cref="IdleReclaimer"/> 的最小延迟）并泵消息，
    /// 因为"定时器绑错 Dispatcher"的 bug 只有真的让它跑一拍才暴露
    /// （绑到钩子线程时定时器永远不响，状态查询却全是 true）。
    /// </summary>
    private static void TestIdleReclaimer()
    {
        Dispatcher dispatcher = Dispatcher.CurrentDispatcher;
        var reclaimer = new IdleReclaimer(dispatcher);

        int fired = 0;
        reclaimer.Arm("t", TimeSpan.FromMilliseconds(50), () => fired++);
        Check("空闲关闭：Arm 之后处于计时中", reclaimer.IsArmed("t"));

        /* 50ms 会被下限抬到 1 秒（见 MinimumDelay），所以给 2.5 秒预算。 */
        Check("空闲关闭：到点真的执行（定时器绑在当前 Dispatcher）",
            WaitUntil(() => fired == 1, 2500), $"fired={fired}");
        Check("空闲关闭：执行后自动摘掉，不会重复触发", !reclaimer.IsArmed("t"));

        /* 再等一小会儿，确认没有第二次触发（重复 Arm 时最常见的就是"走了两遍"）。 */
        DoEvents(300);
        CheckEqual("空闲关闭：只执行一次", fired, 1);

        /* Cancel：登记后立刻撤销，到点也不能执行。 */
        int cancelled = 0;
        reclaimer.Arm("c", TimeSpan.FromMilliseconds(50), () => cancelled++);
        reclaimer.Cancel("c");
        Check("空闲关闭：Cancel 之后不再计时", !reclaimer.IsArmed("c"));
        DoEvents(1300);
        CheckEqual("空闲关闭：Cancel 之后即使到点也不执行", cancelled, 0);

        /* 同一个 key 重复 Arm：只保留最后一次（重置计时），不能变成两个定时器。 */
        int twice = 0;
        reclaimer.Arm("same", TimeSpan.FromMilliseconds(50), () => twice += 10);
        reclaimer.Arm("same", TimeSpan.FromMilliseconds(50), () => twice += 1);
        Check("空闲关闭：同 key 重复 Arm 只保留一个", reclaimer.IsArmed("same"));
        Check("空闲关闭：重复 Arm 执行的是最后一次登记的动作",
            WaitUntil(() => twice != 0, 2500) && twice == 1, $"twice={twice}");

        /* CancelAll：服务 Dispose 时用，必须把所有 key 一起摘掉。 */
        reclaimer.Arm("a", TimeSpan.FromMilliseconds(50), () => { });
        reclaimer.Arm("b", TimeSpan.FromMilliseconds(50), () => { });
        reclaimer.CancelAll();
        Check("空闲关闭：CancelAll 之后一个都不剩",
            !reclaimer.IsArmed("a") && !reclaimer.IsArmed("b"));
    }

    /// <summary>
    /// LRU 缓存：容量硬上限、命中提升、淘汰顺序、同键更新、null 值可缓存。
    ///
    /// 这些行为直接决定"图标缓存会不会整屏闪一下"（见 LruCache 类注释），
    /// 所以淘汰顺序要用断言钉死，而不是"看着没崩就行"。
    /// </summary>
    private static void TestLruCache()
    {
        var cache = new LruCache<string, int>(3, StringComparer.OrdinalIgnoreCase);
        cache.Set("a", 1);
        cache.Set("b", 2);
        cache.Set("c", 3);
        CheckEqual("LRU：容量内不淘汰", cache.Count, 3);

        /* 大小写不敏感：同一个键的不同写法必须命中同一条（图标 key 是规范化路径）。 */
        bool hitA = cache.TryGet("A", out int valueA);
        Check("LRU：大小写不敏感命中", hitA && valueA == 1, $"hit={hitA} value={valueA}");

        /* 命中会把 a 提到最前，此时最久未用的是 b —— 写入 d 应该淘汰 b。 */
        cache.Set("d", 4);
        Check("LRU：超容量淘汰最久未用的那条", !cache.TryGet("b", out _));
        Check("LRU：刚写入的条目一定还在", cache.TryGet("d", out int valueD) && valueD == 4);
        CheckEqual("LRU：容量是硬上限", cache.Count, 3);
        Check("LRU：刚命中的条目不会被顺手淘汰", cache.TryGet("a", out _));

        /* 同键更新：不能新增条目，也不能把容量撑破。 */
        cache.Set("a", 11);
        Check("LRU：同键更新值", cache.TryGet("a", out int updated) && updated == 11);
        CheckEqual("LRU：同键更新不涨条目数", cache.Count, 3);

        /* null 也要能缓存：图标"查过但没有"如果记不住，就会反复去问 Shell。 */
        var nullCache = new LruCache<string, string?>(1);
        nullCache.Set("x", null);
        bool nullHit = nullCache.TryGet("x", out string? nullValue);
        Check("LRU：缓存 null 值也算命中", nullHit && nullValue == null);

        /* 容量 1 的极端情形：连续写入只保留最后一个。 */
        nullCache.Set("y", "v");
        Check("LRU：容量 1 时淘汰旧键", !nullCache.TryGet("x", out _));
        CheckEqual("LRU：容量 1 时条目数恒为 1", nullCache.Count, 1);
    }

    /// <summary>
    /// 索引历史副本的清理判据 + 一次真实的目录清理。
    ///
    /// 这条规则写宽了会删用户的活数据（数据目录里放着唯一的索引），
    /// 所以既测纯判据，也在临时目录里真跑一遍删除，确认"活动目录、未到期的副本"都不动。
    /// </summary>
    private static void TestIndexHousekeeping()
    {
        DateTime now = DateTime.UtcNow;

        Check("索引清理：活动目录本身永不删",
            !IndexHousekeeping.ShouldDelete("file-index-tantivy", "file-index-tantivy",
                now.AddDays(-30), now));
        Check("索引清理：只是前缀相同（没有点）不删",
            !IndexHousekeeping.ShouldDelete("file-index-tantivy2", "file-index-tantivy",
                now.AddDays(-30), now));
        Check("索引清理：一周前的副本要删",
            IndexHousekeeping.ShouldDelete("file-index-tantivy.dirty-20261125", "file-index-tantivy",
                now.AddDays(-8), now));
        Check("索引清理：一天前的副本先留着（可能还在用）",
            !IndexHousekeeping.ShouldDelete("file-index-tantivy.loop-20261202", "file-index-tantivy",
                now.AddDays(-1), now));
        Check("索引清理：另一份索引的副本不被误删",
            !IndexHousekeeping.ShouldDelete("file-content-tantivy.storm", "file-index-tantivy",
                now.AddDays(-30), now));
        Check("索引清理：大小写不同也算同一个前缀",
            IndexHousekeeping.ShouldDelete("FILE-INDEX-TANTIVY.DIRTY", "file-index-tantivy",
                now.AddDays(-8), now));

        /* 真跑一遍：临时目录里造"活动目录 + 老副本 + 新副本"，只该删老副本。 */
        string root = Path.Combine(Path.GetTempPath(), "ip-idx-gc-" + Guid.NewGuid().ToString("N"));
        try
        {
            string active = Path.Combine(root, IndexHousekeeping.FileIndexName);
            string oldCopy = Path.Combine(root, IndexHousekeeping.FileIndexName + ".dirty-old");
            string newCopy = Path.Combine(root, IndexHousekeeping.FileIndexName + ".loop-new");
            Directory.CreateDirectory(active);
            Directory.CreateDirectory(oldCopy);
            Directory.CreateDirectory(newCopy);
            File.WriteAllText(Path.Combine(active, "meta.json"), "{}");
            File.WriteAllBytes(Path.Combine(oldCopy, "seg.bin"), new byte[4096]);
            File.WriteAllBytes(Path.Combine(newCopy, "seg.bin"), new byte[1024]);

            /* 目录的"最后写入时间"要显式设：Linux 上创建目录不会因为写文件而更新 mtime，
             * 而这个判据完全依赖它。 */
            Directory.SetLastWriteTimeUtc(oldCopy, now.AddDays(-30));
            Directory.SetLastWriteTimeUtc(newCopy, now.AddHours(-2));

            (int dirs, long bytes) = IndexHousekeeping.CleanupStaleCopies(root);
            CheckEqual("索引清理：只删了那一个老副本", dirs, 1);
            Check("索引清理：老副本已消失", !Directory.Exists(oldCopy));
            Check("索引清理：活动目录还在", Directory.Exists(active));
            Check("索引清理：未到期的新副本还在", Directory.Exists(newCopy));
            Check("索引清理：统计到的字节数等于副本大小", bytes == 4096, $"bytes={bytes}");
        }
        catch (Exception ex)
        {
            Check("索引清理：临时目录用例执行失败", false, ex.Message);
        }
        finally
        {
            try { if (Directory.Exists(root)) Directory.Delete(root, recursive: true); } catch { }
        }
    }
}
