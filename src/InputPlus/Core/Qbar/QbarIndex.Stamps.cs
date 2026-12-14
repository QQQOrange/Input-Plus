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
/// Qbar 文件索引里「目录快照」那一段（第一批拆分，从 <c>QbarIndex.cs</c> L5086–5437 切出，
/// 对应源文件 banner「目录快照（覆盖"程序没运行期间"的增删）」）。
///
/// 一组的原因：快照文件的读、写、校准，加两个只在这里用的嵌套类型
/// （<c>DirStampFile</c> / <c>DirStamp</c>）。<c>CalibrateFromStamps</c> 两个重载占本节一半，
/// 而它读的每个字段（<c>_stampSink</c> / <c>_stampStatus</c> / <c>StampJson</c>）都只在本节出现 ——
/// 这是本次三份 QbarIndex 切口里唯一"切出去不留半截状态"的一份。
///
/// <c>InjectStampForTest</c> 留在本节而不进 TestHooks：它 90% 的体是"写快照文件"，
/// 只有可见性是测试原因；挪走会让本节的写入路径缺一块。
/// </summary>
internal static partial class QbarIndex
{
    // ─────────────────────────── 目录快照（覆盖"程序没运行期间"的增删） ───────────────────────────

    /// <summary>
    /// 快照条数上限。超了按"层数浅优先 + 最近 mtime 优先"截断。
    ///
    /// 为什么要有上限：这是"每个目录一行"的字典，几百 GB 的盘上目录数量没有上界；
    /// 而它只是启动时的一次 diff，不是索引本体 —— 让它无界增长就是把内存交给用户的磁盘布局。
    /// 截断是**有损**的（被截掉的目录这次比不到），所以截断事实必须能被 --index-status 看到。
    /// </summary>
    private const int MaxDirStamps = 200000;

    /// <summary>一次快照 diff 最多展开多少个目录（新出现的目录会继续往下走一层）。</summary>
    private const int MaxStampDiffDirs = 20000;

    private static System.Collections.Concurrent.ConcurrentDictionary<string, DirStamp>? _stampSink;

    private static volatile string _stampStatus = "（本次进程还没有读到快照）";

    /// <summary>快照条数与截断情况的一句话（--index-status 用）。</summary>
    internal static string StampStatus => _stampStatus;

    /// <summary>快照文件路径：跟索引目录放一起（独立文件，避免打断 state.json 的半写）。</summary>
    private static string StampsPathFor(string dir) => Path.Combine(dir, "dirstamps.json");

    private static long DirMtimeTicks(string dir)
    {
        try { return Directory.GetLastWriteTimeUtc(dir).Ticks; }
        catch { return 0; }
    }

    /// <summary>一次系统调用同时拿到"在不在"与 mtime（启动 diff 的 5 万次探测走这条）。</summary>
    private static bool ProbeDir(string dir, out long mtime)
    {
        mtime = 0;
        try
        {
            var info = new DirectoryInfo(dir);
            if (!info.Exists) return false;
            mtime = info.LastWriteTimeUtc.Ticks;
            return true;
        }
        catch { return false; }
    }

    /// <summary>扫描时顺手记一条快照（只有 children &gt; 0 的目录才记）。</summary>
    private static void NoteStamp(string dir, long mtime, int children)
    {
        System.Collections.Concurrent.ConcurrentDictionary<string, DirStamp>? sink = _stampSink;
        if (sink == null || children <= 0) return;
        sink[dir] = new DirStamp { Mtime = mtime, Children = children };
    }

    private static void EnsureStampSink()
        => Interlocked.CompareExchange(ref _stampSink, new(StringComparer.OrdinalIgnoreCase), null);

    private static void DropStampSink() => Volatile.Write(ref _stampSink, null);

    /// <summary>把这一轮扫出来的快照（截断后）落到 dirstamps.json。</summary>
    private static void WriteDirStamps(string[] roots)
    {
        try
        {
            System.Collections.Concurrent.ConcurrentDictionary<string, DirStamp>? sink = _stampSink;
            if (sink == null) return;

            string dir = string.IsNullOrEmpty(TantivyApi.CurrentDir) ? IndexDir : TantivyApi.CurrentDir;
            Directory.CreateDirectory(dir);

            /* 截断规则：层数浅优先（浅层的目录更容易被用户直接看到），同层按 mtime 新到旧。 */
            var all = new List<KeyValuePair<string, DirStamp>>(sink);
            all.Sort((a, b) =>
            {
                int byDepth = QbarNameScore.DepthOf(a.Key).CompareTo(QbarNameScore.DepthOf(b.Key));
                if (byDepth != 0) return byDepth;
                return b.Value.Mtime.CompareTo(a.Value.Mtime);
            });
            int keep = Math.Min(MaxDirStamps, all.Count);
            int dropped = all.Count - keep;
            var file = new DirStampFile { Version = 1, Roots = roots, Truncated = dropped };
            for (int i = 0; i < keep; i++) file.Dirs[all[i].Key] = all[i].Value;

            string text = JsonSerializer.Serialize(file, StampJson);
            string temp = StampsPathFor(dir) + ".tmp";
            File.WriteAllText(temp, text);
            string target = StampsPathFor(dir);
            if (File.Exists(target)) File.Delete(target);
            File.Move(temp, target);

            _stampStatus = keep.ToString("N0") + " 个目录" + (dropped > 0 ? "（快照已截断 " + dropped.ToString("N0") + " 个目录）" : "");
        }
        catch (Exception ex)
        {
            CoreLog.Swallow(ex, "写出目录快照");
            _stampStatus = "写出失败：" + ex.Message;
        }
    }

    private static DirStampFile? ReadDirStamps()
    {
        try
        {
            string dir = string.IsNullOrEmpty(TantivyApi.CurrentDir) ? IndexDir : TantivyApi.CurrentDir;
            string path = StampsPathFor(dir);
            if (!File.Exists(path)) return null;
            var file = JsonSerializer.Deserialize<DirStampFile>(File.ReadAllText(path), StampJson);
            if (file == null) return null;
            return file;
        }
        catch (Exception ex)
        {
            CoreLog.Swallow(ex, "读取目录快照");
            return null;
        }
    }

    /// <summary>
    /// 启动时与快照对一遍：**只补"程序没运行期间"发生的变化**。
    ///
    /// 做法是"目录 mtime + 条目数"的 diff，不做 USN Journal（那要卷句柄和提权，P2 明确不做）：
    ///   · mtime 或 children 变了 → 只重扫该目录**一层**，产出 upsert 批次走 <see cref="ApplyUpsert"/>；
    ///   · 快照里记着、磁盘上已经没有的目录 → **该根整体重扫**。按前缀删除需要的路径范围查询
    ///     在 `pathid`(raw) 上做不了，硬做等于引入第二套删除逻辑；
    ///   · 磁盘上新出现的目录 → 该目录一层 upsert + 记进快照（下次启动自然会比到更深一层）。
    ///
    /// 返回补进去的路径条数。
    /// </summary>
    internal static int CalibrateFromStamps(CancellationToken token)
        => CalibrateFromStamps(token, Volatile.Read(ref _generation));

    /// <summary>
    /// 同上，但显式带上"这一轮"的 generation。
    ///
    /// ★ G-04：整根重扫（<see cref="MarkDirtyAndRescan"/>）必须知道自己属于哪一轮（v1.7.97）。
    /// 生产路径由 <see cref="Worker"/> 的后台 diff 传入它自己那一轮的 generation；
    /// 自检那个不带 generation 的重载取当前值（自检里 generation 不会变）。
    /// </summary>
    internal static int CalibrateFromStamps(CancellationToken token, int generation)
    {
        int changed = 0;
        var watch = Stopwatch.StartNew();
        int scanned = 0;
        try
        {
            /* ★ R2-01（v1.7.98）：进来先判一次代次。
             * 这个方法会被 Worker 那个 fire-and-forget 的 Task.Run 调用（先睡 60 秒再跑），
             * 睡醒的时候这一轮**很可能已经换主了**。以前这里完全没有判据，
             * 于是旧那一轮会对着新一轮的索引做 17 万目录的 diff + upsert。 */
            if (IsRoundStale(token, generation)) return 0;

            DirStampFile? file = ReadDirStamps();
            if (file == null || file.Dirs.Count == 0)
            {
                _stampStatus = "（没有快照，跳过启动 diff）";
                return 0;
            }

            string[] roots = file.Roots.Length > 0 ? file.Roots : _roots;
            _stampStatus = file.Dirs.Count.ToString("N0") + " 个目录"
                           + (file.Truncated > 0 ? "（快照已截断 " + file.Truncated.ToString("N0") + " 个目录）" : "");

            /* diff 过程中会补新条目，也可能要截断：一律先灌进同一个 sink，
             * 最后统一走 WriteDirStamps（截断规则与落盘只有一份实现）。 */
            DropStampSink();
            EnsureStampSink();
            System.Collections.Concurrent.ConcurrentDictionary<string, DirStamp> sink = _stampSink!;
            foreach (KeyValuePair<string, DirStamp> pair in file.Dirs) sink[pair.Key] = pair.Value;

            /* ① 一次遍历同时算出"哪些目录没了"与"哪些目录变了"。
             *
             * 为什么要合成一次：这是启动路径上唯一的 O(快照条数) 扫描，每条只做**一次**
             * 系统调用（`DirectoryInfo` 的 Exists 与 LastWriteTimeUtc 共用同一次 FindFirstFile），
             * 4 路并行。分开两次遍历 + 两条 syscall 的版本实测慢一倍以上。
             *
             * 判定只用 **mtime**：NTFS 上增删一个子项一定会更新父目录的 mtime，
             * 所以它是"这一层可能变了"的充分信号。快照里还存着 children 计数，
             * 但**不拿它做逐目录比对** —— 那意味着对 5 万个没变的目录各做一次
             * `GetFileSystemEntries`，实测每次启动多花 7 秒，只为了兜住一个
             * NTFS 上不会发生的场景（改内容不改父目录 mtime 是"文件内容"的问题，
             * 那种情况本来也不影响"能不能搜到"，见 TANTIVY-MIGRATION 的已知限制）。 */
            var missingDirs = new System.Collections.Concurrent.ConcurrentBag<string>();
            var changedDirs = new System.Collections.Concurrent.ConcurrentBag<string>();
            ParallelOptions opts = new()
            {
                MaxDegreeOfParallelism = 4,
                CancellationToken = token,
            };
            try
            {
                Parallel.ForEach(file.Dirs, opts, pair =>
                {
                    /* ★ R2-01（v1.7.98）：`opts.CancellationToken` 只挡"新迭代启动"，
                     * 已经在跑的 lambda 会跑完 —— 与 NEW-01 里 Worker 那条
                     * `Parallel.ForEach` 完全是同一个坑。17 万个目录、4 路并行，
                     * 足够把一次换主整个吞掉。 */
                    if (IsRoundStale(token, generation)) return;

                    /* 自己的数据目录**整个不参与 diff**。
                     *
                     * 这是那条自激回路的最后一环：`InputPlus Data` 下面是
                     * app.log（每秒都在追加）、keys、settings.json、
                     * 以及 `file-index-tantivy\*`（每次 commit 都重写段 +
                     * 连 dirstamps.json 自己也写在这里）。它们每变一次，
                     * 父目录 mtime 就变一次 —— 于是每次启动的 diff 都判定
                     * "这个目录变了" → 重扫 → 写索引 → mtime 又变 → 下次再扫。
                     *
                     * 实测（2026-11-25）：进程稳定吃满 4 个核、段数在 54~198
                     * 之间反复震荡、`Done=true` 之后 CPU 还在涨；`CLP_NO_INDEX=1`
                     * 起同一个 exe，40 秒只烧 4 秒 CPU —— 差值全在索引这一侧。
                     *
                     * 扫目录那一侧（`ScanRoot`）的目录分支和文件分支都已有这道闸，
                     * 唯独 diff 这一侧的遍历漏了，三处不对称才是 bug 的根。 */
                    if (QbarRoots.IsOwnData(pair.Key)) return;
                    if (!ProbeDir(pair.Key, out long mtime)) { missingDirs.Add(pair.Key); return; }
                    if (mtime != pair.Value.Mtime) changedDirs.Add(pair.Key);
                });
            }
            catch (OperationCanceledException) { }

            /* ② 一个根整个没了，它下面的逐目录 diff 全都没有意义 → 该根整体重扫。
             *
             * ★ v1.7.75 修：以前是"只要这个根下面有**任何**一个目录不在，
             * 就把整根标成重扫"。而 17 万个目录的快照里，临时目录、卸载的虚拟盘、
             * 云占位目录随时会少几个 —— 于是**每次启动**都判定 C:\ 与 D:\ 整根重扫：
             * 双双全盘扫一遍（40 秒、峰值 537MB、几个核），用户看到的"一开机就卡、
             * 内存几百兆"有一半来自这里。
             * 现在只有**根本身**不存在才算"整根没了"；某个子目录消失是日常，
             * 交给 6 小时校准慢慢收。 */
            var rescanRoots = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (string gone in missingDirs)
            {
                string root = RootOf(gone, roots);
                if (root.Length == 0) continue;
                if (!string.Equals(gone.TrimEnd('\\'), root.TrimEnd('\\'), StringComparison.OrdinalIgnoreCase))
                    continue;
                rescanRoots.Add(root);
            }

            /* ③ 变化目录 → 一层 upsert。新出现的子目录继续走一层（"递归点"）。 */
            var work = new Stack<string>();
            foreach (string dir in changedDirs)
            {
                if (rescanRoots.Count > 0 && rescanRoots.Contains(RootOf(dir, roots))) continue;
                work.Push(dir);
            }

            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            int expanded = 0;
            while (work.Count > 0 && expanded < MaxStampDiffDirs)
            {
                if (IsRoundStale(token, generation)) break;
                string dir = work.Pop();
                if (!seen.Add(dir)) continue;
                expanded++;
                scanned++;

                List<FileSystemInfo>? children = EnumerateInfos(dir);
                if (children == null) continue;
                NoteStamp(dir, DirMtimeTicks(dir), children.Count);

                var paths = new List<string>(children.Count);
                foreach (FileSystemInfo entry in children)
                {
                    bool isDir;
                    try { isDir = (entry.Attributes & FileAttributes.Directory) != 0; }
                    catch { continue; }
                    if (isDir && QbarRoots.Skip(entry.Name)) continue;
                    paths.Add(entry.FullName);
                    /* 盘上新增的目录：记下它的 mtime / 条数，并且**这一轮也往下走一层** ——
                     * 用户刚拷进来一个文件夹，里面的文件这一轮就该能搜到，而不是等下一次启动。 */
                    if (isDir && !file.Dirs.ContainsKey(entry.FullName))
                    {
                        NoteStamp(entry.FullName, DirMtimeTicks(entry.FullName), CountChildren(entry.FullName));
                        work.Push(entry.FullName);
                    }
                }
                if (paths.Count > 0) changed += ApplyUpsert(paths);
            }

            /* ③ 没了整根的：整棵重扫（不在这里同步扫，交给后台，别把启动卡住）。 */
            foreach (string root in rescanRoots)
            {
                CoreLog.Warn("快照里的目录已不存在，整根重扫：" + root);
                MarkDirtyAndRescan(root, token, generation);
                changed++;
            }

            /* ★ R2-01（v1.7.98）：这一刀是这条链上最后一处缺口。
             * WriteDirStamps 会把整份目录快照落盘 —— 上面那些 break 只管"别再往下扫"，
             * 管不到这里已经攒下的结果。过期就不落盘，但 sink 仍然必须放掉。 */
            if (IsRoundStale(token, generation))
            {
                DropStampSink();
                return changed;
            }
            if (expanded > 0 || rescanRoots.Count > 0) WriteDirStamps(roots);
            DropStampSink();
            watch.Stop();
            _stampStatus = _stampStatus + " · 本次 diff " + watch.ElapsedMilliseconds + " ms / 重扫 "
                           + scanned + " 个目录 / 补入 " + changed + " 条";
        }
        catch (Exception ex)
        {
            CoreLog.Swallow(ex, "启动快照 diff");
        }
        return changed;
    }

    /// <summary>path 属于哪个根（最长前缀匹配）；找不到返回空串。</summary>
    private static string RootOf(string path, string[] roots)
    {
        string best = "";
        foreach (string root in roots)
        {
            if (!QbarRoots.IsSameOrUnder(path, root)) continue;
            if (root.Length > best.Length) best = root;
        }
        return best;
    }

    private static int CountChildren(string dir)
    {
        try { return Directory.GetFileSystemEntries(dir).Length; }
        catch { return -1; }
    }

    private sealed class DirStampFile
    {
        public int Version { get; set; } = 1;
        public string[] Roots { get; set; } = Array.Empty<string>();
        public int Truncated { get; set; }
        public Dictionary<string, DirStamp> Dirs { get; set; } = new(StringComparer.OrdinalIgnoreCase);
    }

    private sealed class DirStamp
    {
        public long Mtime { get; set; }
        public int Children { get; set; }
    }

    private static readonly JsonSerializerOptions StampJson = new() { WriteIndented = false };

    /// <summary>自检专用：往当前索引目录的快照里塞一条"磁盘上并不存在"的目录。</summary>
    internal static void InjectStampForTest(string dir)
    {
        DirStampFile file = ReadDirStamps() ?? new DirStampFile();
        if (file.Roots.Length == 0) file.Roots = _roots;
        file.Dirs[dir] = new DirStamp { Mtime = 1, Children = 1 };
        string baseDir = string.IsNullOrEmpty(TantivyApi.CurrentDir) ? IndexDir : TantivyApi.CurrentDir;
        Directory.CreateDirectory(baseDir);
        File.WriteAllText(StampsPathFor(baseDir), JsonSerializer.Serialize(file, StampJson));
    }
}
