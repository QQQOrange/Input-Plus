using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Text.Json;
using System.Threading;
using InputPlus.Core.Qbar.Content;
using InputPlus.Core.Qbar.Search;

namespace InputPlus.Core.Qbar;

/// <summary>
/// Qbar 文件索引的落盘状态（第一批拆分，从 <c>QbarIndex.cs</c> L5891–6040 切出，
/// 对应源文件 banner「落盘状态」）。
///
/// 一组的原因：index.json 的读写、根集合比较、两种 <c>TryClearIndex</c>（全清 / 按根清）、
/// 旧快照清理 —— 全是"落盘状态这一件事"，共用 <c>IndexState</c> / <c>StateJson</c> / <c>LegacyDir</c>。
///
/// 切口止于源文件 6040：紧跟其后的 <c>// ─── P/Invoke ───</c> 与 <c>NativeDeletePrefix</c>
/// **故意没跟进来**（它唯一的调用点 <c>TryDeletePrefix</c> 属下一批的 Delete 段），
/// 所以那两样还在主文件里，等做 Delete 段时一起搬去 <c>QbarIndex.Delete.cs</c>。
/// </summary>
internal static partial class QbarIndex
{
    // ─────────────────────────── 落盘状态 ───────────────────────────

    private sealed class IndexState
    {
        public int Version { get; set; }
        public bool Done { get; set; }
        public string[] Roots { get; set; } = Array.Empty<string>();
        public List<string> Completed { get; set; } = new();
        public DateTime StartedAt { get; set; }
        public DateTime FinishedAt { get; set; }
        public string Generation { get; set; } = "";

        /// <summary>
        /// v1.9.41：这份 state.json 声称"上一次建完"是什么时候；不知道就返回 <c>default</c>。
        ///
        /// ## 为什么要有它
        ///
        /// 沿用的那条路以前只用 <c>DateTime.Now</c> 记账，于是"上周建好的索引"在每次重启后
        /// 都显示「建索引于 &lt;今天这次开机时间&gt;」—— 那一行在撒谎，而且骗的是用户唯一
        /// 会主动来看的那一栏。盘上其实写着上次建完的时刻，只是从来没人读。
        ///
        /// ## 取值顺序
        ///
        /// 1. <see cref="FinishedAt"/> 非 default → 用它。它是"建完那一刻"，只有
        ///    `Done=true` 那一轮才会写（见 <c>QbarIndex.Build.cs</c> 的收尾 WriteState）。
        /// 2. 否则 <see cref="StartedAt"/> 非 default → 用它。老版本的 state.json 可能没有
        ///    FinishedAt 字段（反序列化后就是 default），这时能拿到的最好信息是
        ///    **上次开始建的时刻**，不是"建完"（可能扫到一半就退出了）；宁可给出这个
        ///    近似值，也好过编一个"现在"出来。
        /// 3. 两个都是 default → 返回 default（= 不知道，界面据此写「未知」）。
        ///
        /// ## 时钟异常防御
        ///
        /// 用户改过系统时间 / 换了时区之后，盘上的时刻可能"在未来"。那种值摆在界面上
        /// 是纯粹的假话（"建索引于 明天"），所以钳到 <see cref="DateTime.Now"/>。
        ///
        /// 纯函数：只看这个对象的两个字段，不碰盘、不碰时钟以外的任何进程状态。
        /// </summary>
        internal DateTime BuiltAtOrZero()
        {
            DateTime stamp = FinishedAt != default ? FinishedAt
                           : StartedAt != default ? StartedAt
                           : default;
            if (stamp == default) return default;
            DateTime now = DateTime.Now;
            return stamp > now ? now : stamp;
        }
    }

    private static readonly JsonSerializerOptions StateJson = new() { WriteIndented = true };

    private static IndexState? ReadState()
    {
        try
        {
            if (!File.Exists(StatePath)) return null;
            return JsonSerializer.Deserialize<IndexState>(File.ReadAllText(StatePath), StateJson);
        }
        catch (Exception ex)
        {
            CoreLog.Swallow(ex, "读取索引状态");
            return null;
        }
    }

    private static void WriteState(IndexState state)
    {
        try
        {
            Directory.CreateDirectory(IndexDir);
            string temp = StatePath + ".tmp";
            File.WriteAllText(temp, JsonSerializer.Serialize(state, StateJson));
            if (File.Exists(StatePath)) File.Delete(StatePath);
            File.Move(temp, StatePath);
        }
        catch (Exception ex) { CoreLog.Swallow(ex, "写出索引状态"); }
    }

    private static bool SameRoots(string[] a, string[] b)
    {
        if (a.Length != b.Length) return false;
        for (int i = 0; i < a.Length; i++)
        {
            if (!string.Equals(a[i], b[i], StringComparison.OrdinalIgnoreCase)) return false;
        }
        return true;
    }

    private static bool TryClearIndex() => TryClearIndex(IndexDir);

    /// <summary>
    /// 索引目录里还有没有**索引本体**（段文件或 meta.json）。
    ///
    /// 为什么不看整个目录空不空：`state.json` / `dirstamps.json` 也住在同一个目录里，
    /// 它们在"清空索引"之后本来就该继续存在（前者马上要被重写，后者是快照）。
    /// 判据只认 tantivy 的产物 —— 少认一个都等于把"没清干净"当成"清干净了"。
    /// </summary>
    internal static bool HasIndexArtifacts(string dir)
    {
        try
        {
            if (!Directory.Exists(dir)) return false;
            if (File.Exists(Path.Combine(dir, "meta.json"))) return true;
            foreach (string file in Directory.EnumerateFiles(dir))
            {
                string ext = Path.GetExtension(file);
                if (ext.Equals(".store", StringComparison.OrdinalIgnoreCase)
                    || ext.Equals(".idx", StringComparison.OrdinalIgnoreCase)
                    || ext.Equals(".term", StringComparison.OrdinalIgnoreCase)
                    || ext.Equals(".pos", StringComparison.OrdinalIgnoreCase)
                    || ext.Equals(".fast", StringComparison.OrdinalIgnoreCase)
                    || ext.Equals(".fieldnorm", StringComparison.OrdinalIgnoreCase))
                    return true;
            }
        }
        catch (Exception ex)
        {
            /* 连枚举都失败（目录被拒访问）→ 当成"没清干净"。这里不能乐观：
             * 乐观的后果是在一份读不清的目录上继续重建。 */
            CoreLog.Swallow(ex, "检查索引残留");
            return true;
        }
        return false;
    }

    /// <summary>
    /// 清空索引目录（删掉所有段文件与子目录）。
    ///
    /// ★ G-04：**删段文件必须持 <see cref="WriteGate"/>**（v1.7.97）。
    ///
    /// 以前这里裸删，而同一时刻可能有别的线程正持着 WriteGate 提交：
    ///   · watcher 线程 —— <c>QbarIndexWatcher.Watcher.Stop()</c> 只 <c>Join(500)</c>，
    ///     超时后线程**可能还在跑** <c>Flush()</c> → <c>OnWatcherBatch</c> → 提交；
    ///   · 后台整根重扫（<see cref="MarkDirtyAndRescan"/>）—— 它在**线程池**上跑并
    ///     <c>Flush(force:true)</c>，StopAll 根本等不到它。
    /// 提交与删除并发会留下一份"meta 仍引用已删段文件"的半删目录，下一个进程打开直接
    /// <c>FileDoesNotExist("*.term")</c>。持锁之后删除与所有写入/提交严格串行。
    ///
    /// 调用方都**没有**已经持有 WriteGate（Worker :618 与 OpenIndexWithRecovery），
    /// 所以这里直接加锁不会重入。
    /// </summary>
    /// ★ 2026-12-11（真机故障注入）：这段以前是"尽力而为且静默" —— 逐个 `File.Delete`、
    /// 每个都 `catch { }`、最后**不检查到底删掉了没有**。于是"一次提交失败之后用户点
    /// 「重建索引」"会安静地失败：段文件删不掉（映射没释放 / 杀软捏着），重建落在一份
    /// 半删目录上跑完，实测产出 **4,802 条**（同一台机器正常是 171,352 条）的索引，
    /// 并且照常写 `Done=true`、状态页写"索引已就绪"。
    ///
    /// 清空是"重建"的前提。前提不成立就必须让这一轮**失败**，而不是产出一份假索引 ——
    /// 所以这里改成返回"确实清干净了没有"，调用方据此决定要不要往下走。
    /// </summary>
    private static bool TryClearIndex(string dir)
    {
        lock (WriteGate)
        {
            try
            {
                /* ★ 2026-12-12：目录都要清空了，留底清单一起放掉。否则重建过程中一旦
                 * 触发自愈，上一份索引里没提交的文档会被重放进新索引 —— 那些路径可能
                 * 根本不在本次扫描的根里，重扫永远补不掉它们（真正的幽灵条目）。 */
                ForgetPendingReplayLocked();
                if (!Directory.Exists(dir)) { Directory.CreateDirectory(dir); return true; }
                foreach (string file in Directory.EnumerateFiles(dir))
                {
                    try { File.Delete(file); } catch (Exception ex) { CoreLog.Swallow(ex, "删除索引文件"); }
                }
                foreach (string sub in Directory.EnumerateDirectories(dir))
                {
                    try { Directory.Delete(sub, true); } catch (Exception ex) { CoreLog.Swallow(ex, "删除索引子目录"); }
                }
                return !HasIndexArtifacts(dir);
            }
            catch (Exception ex) { CoreLog.Swallow(ex, "清空索引目录"); return false; }
        }
    }

    /// <summary>老的 names.bin / dirs.bin 快照挪走：迁移完成后它没有任何用途，留着只会误导。</summary>
    private static void DeleteLegacySnapshot()
    {
        try
        {
            if (!Directory.Exists(LegacyDir)) return;
            Directory.Delete(LegacyDir, true);
            CoreLog.Info("已删除旧的内存快照目录：" + LegacyDir);
        }
        catch (Exception ex) { CoreLog.Swallow(ex, "删除旧索引快照"); }
    }
}
