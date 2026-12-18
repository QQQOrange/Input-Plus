using System;
using System.IO;

namespace InputPlus.Core.Qbar;

/// <summary>
/// 索引目录的"卫生打扫"：清理历史遗留的索引副本。
///
/// 为什么需要：
///   索引在重建/试验过程中会留下同前缀的兄弟目录（现场见过
///   <c>file-index-tantivy.dirty-20261125</c> / <c>.loop-</c> / <c>.storm-</c> / <c>.storm2-</c>，
///   合计 1.09 GB）。程序**从不读取**它们，但它们会：
///     · 让"数据目录 1.7 GB"看起来像是我们的内存/磁盘占用；
///     · 被用户或排查脚本误当成"当前索引"，对着旧数据量半天；
///     · 让备份/同步白白多传几百 MB。
///
/// 为什么不每次启动都删干净：
///   删除是不可逆的。如果有人正在做索引实验（手工把当前目录改名成
///   <c>.dirty-xxx</c> 再重建），刚改完就删等于把他的现场毁了。
///   所以只删**超过 <see cref="MinimumAge"/> 没被动过**的副本 —— 既有明确的
///   "这是垃圾"的证据（一周没人碰），又不会打断正在进行的操作。
///
/// 与上游的关系：
///   目录布局来自 tantivy（<c>MmapDirectory</c>）本身，删除规则不涉及索引格式，
///   也不需要 tantivy 参与；本类只做文件系统层面的判断。
/// </summary>
internal static class IndexHousekeeping
{
    /// <summary>文件索引的目录名（与 <c>QbarIndex</c> 使用的活动目录一致）。</summary>
    internal const string FileIndexName = "file-index-tantivy";

    /// <summary>正文索引的目录名（与 <c>ContentIndex</c> 使用的活动目录一致）。</summary>
    internal const string ContentIndexName = "file-content-tantivy";

    /// <summary>多久没被写过才算"遗留垃圾"。一周：跨得过索引重建、也跨得过周末的排查。</summary>
    internal static readonly TimeSpan MinimumAge = TimeSpan.FromDays(7);

    /// <summary>
    /// 判断一个目录名是不是"活动索引的历史副本"，且已经老到可以删。
    ///
    /// 规则（窄到只可能命中我们自己造出来的目录）：
    ///   1. 必须以 <c>活动目录名 + "."</c> 开头 —— <c>file-index-tantivy</c> 本身不算，
    ///      <c>file-index-tantivy2</c> 也不算，只有 <c>file-index-tantivy.xxx</c> 才可能；
    ///   2. 最后写入时间距今 ≥ <see cref="MinimumAge"/>。
    ///
    /// 抽成纯函数是为了能被自检直接钉住（见 SelfTest 的 <c>TestIndexHousekeeping</c>）：
    /// 这条规则一旦写宽，就会删用户的活数据，必须有测试挡着。
    /// </summary>
    internal static bool ShouldDelete(string directoryName, string activeName,
                                      DateTime lastWriteUtc, DateTime nowUtc)
    {
        if (string.IsNullOrEmpty(directoryName) || string.IsNullOrEmpty(activeName)) return false;
        if (!directoryName.StartsWith(activeName + ".", StringComparison.OrdinalIgnoreCase)) return false;
        return nowUtc - lastWriteUtc >= MinimumAge;
    }

    /// <summary>
    /// 扫描数据目录，删掉两份索引的历史副本。
    ///
    /// 只删目录、只删命 <see cref="ShouldDelete"/> 的；任何一步失败（占用/无权限）
    /// 都只记日志继续 —— 这是打扫，不是功能前提，绝不能因为它挡住启动。
    /// </summary>
    /// <returns>(删掉的目录数, 释放的字节数)。</returns>
    internal static (int Directories, long Bytes) CleanupStaleCopies(string? dataDir)
    {
        if (string.IsNullOrWhiteSpace(dataDir) || !Directory.Exists(dataDir)) return (0, 0);

        int removed = 0;
        long bytes = 0;
        foreach (string active in new[] { FileIndexName, ContentIndexName })
        {
            string[] candidates;
            try
            {
                candidates = Directory.GetDirectories(dataDir, active + ".*", SearchOption.TopDirectoryOnly);
            }
            catch (Exception ex)
            {
                CoreLog.Swallow(ex, "枚举索引历史副本");
                continue;
            }

            foreach (string dir in candidates)
            {
                try
                {
                    string name = Path.GetFileName(dir);
                    if (!ShouldDelete(name, active, Directory.GetLastWriteTimeUtc(dir), DateTime.UtcNow)) continue;

                    long size = DirectorySize(dir);
                    Directory.Delete(dir, recursive: true);
                    removed++;
                    bytes += size;
                    CoreLog.Info($"[索引] 已清理历史副本 {name}（{size / 1048576.0:0.#} MB）");
                }
                catch (Exception ex)
                {
                    /* 正被别的进程占着（例如另一个调试实例）就跳过，下次启动再试。 */
                    CoreLog.Swallow(ex, "清理索引历史副本：" + Path.GetFileName(dir));
                }
            }
        }

        if (removed > 0)
            CoreLog.Info($"[索引] 历史副本清理完成：{removed} 个目录，释放 {bytes / 1048576.0:0.#} MB");

        return (removed, bytes);
    }

    /// <summary>递归统计目录大小（KB 级误差可忽略，只用于日志）。</summary>
    private static long DirectorySize(string dir)
    {
        long total = 0;
        try
        {
            foreach (string file in Directory.EnumerateFiles(dir, "*", SearchOption.AllDirectories))
            {
                try { total += new FileInfo(file).Length; } catch { /* 被占用/已删除 */ }
            }
        }
        catch { /* 枚举到一半没权限：按已统计的部分算 */ }
        return total;
    }
}
