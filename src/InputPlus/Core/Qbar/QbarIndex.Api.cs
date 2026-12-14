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
/// Qbar 文件索引对外的命令入口（第二批拆分，从 <c>QbarIndex.cs</c> L4203–4586 切出）。
/// 12 个成员全是"入口 → 拿 <c>WriteGate</c> → 转 Locked 版"的形状：
/// <c>Flush</c> / <c>Delete</c> / <c>DeletePrefix</c> / <c>Upsert</c> 是 watcher 与设置页叫的那几个，
/// <c>Apply*</c> 是它们的实现，<c>ApplyAndCommitLocked</c> 是整条写路径的尽头
/// （删 stale → add → commit，失败转 <c>ReopenAndReplayLocked</c>，那个在 <c>QbarIndex.Heal.cs</c>）。
///
/// 5 个 <c>lock (WriteGate)</c> 全在本文件内。写路径的 8 个字段（_pendingSinceCommit / _pendingOps / _lazy /
/// _ready / _started / _problem / _commitBlockedUntil / _deleteError）同时也是别份在读写 —— partial 不隔离状态。
/// </summary>
internal static partial class QbarIndex
{
    /// <summary>
    /// 提交。失败时**换一个 writer**、把没落盘的那批重放一遍（见 <see cref="CommitLocked"/>）——
    /// 直接重试同一个 writer 会"返回成功却什么都没写进去"，这是 Windows 上杀软瞬时占住
    /// `.store` 时最容易踩的坑。
    /// </summary>
    internal static bool Flush(bool force)
    {
        lock (WriteGate)
        {
            if (Volatile.Read(ref _pendingSinceCommit) == 0 && !force) return true;
            return CommitLocked();
        }
    }

    /// <summary>删掉路径（watcher 报删除时用）。</summary>
    internal static void Delete(IReadOnlyList<string> paths)
    {
        Touch();
        /* 休眠时不写：watcher 已经停了，这些路径会在下次唤醒的目录快照 diff 里补上。 */
        if (Volatile.Read(ref _lazy) == 1 && Volatile.Read(ref _started) == 0) return;
        ApplyDelete(paths);
    }

    /// <summary>
    /// 删掉一个目录**底下所有**已索引条目（TD-10：改名 / 删目录之后清整棵旧子树）。
    ///
    /// 谁调它：<see cref="QbarIndexWatcher"/> 见到 `FILE_ACTION_REMOVED` /
    /// `FILE_ACTION_RENAMED_OLD_NAME` 时。**目录自己那条记录不在这里删** —— 它不带尾部分隔符，
    /// 不落在前缀区间里（见 <see cref="IsUnderPrefix"/>），由同批次的精确删除负责。
    /// 两条必须成对出现，缺一条就留下一堆指向旧路径的条目。
    ///
    /// 休眠/未启动时直接跳过，与 <see cref="Delete"/> 同一条纪律：那时 watcher 已经停了，
    /// 这些条目会在下一次唤醒的目录快照 diff / 整根重扫里被处理掉。
    /// </summary>
    internal static void DeletePrefix(string dir)
    {
        Touch();
        if (Volatile.Read(ref _lazy) == 1 && Volatile.Read(ref _started) == 0) return;
        ApplyDeletePrefix(dir);
    }

    internal static void Upsert(IReadOnlyList<string> paths)
    {
        Touch();
        if (Volatile.Read(ref _lazy) == 1 && Volatile.Read(ref _started) == 0) return;
        ApplyUpsert(paths);
    }

    /// <summary>
    /// **唯一**的写入入口：给定一批路径 → 去重 → 收集文档 → 在**同一次** <see cref="WriteGate"/>
    /// 里先按 `pathid` 删旧条目、再 add 新文档。
    ///
    /// 为什么 delete 与 add 必须同锁：它们分成两次 `lock` 的时候，watcher 线程与校准线程
    /// 可以正好插在中间 —— 结果是"删了又加、加完又被删"，索引里留下一条幽灵或者干脆少一条。
    /// tantivy 是 append-only：同一路径 add 两次就是**两条文档**（搜索结果里出现两条一样的、
    /// `stats().files` 虚高、索引体积一路涨），所以"先删后加"不是优化，是正确性。
    ///
    /// 为什么必须去重：`ReadDirectoryChangesW` 对一次写操作会同时报 ADDED 与 MODIFIED；
    /// 目录被整棵搬入时 <see cref="QbarIndexWatcher"/> 补出来的子树也会与批次里已有的条目重叠。
    /// 同一路径在批次里出现两次 → 两次 delete + 两次 add → 两条同路径文档。
    /// 去重用 <see cref="StringComparer.OrdinalIgnoreCase"/>：Windows 路径不分大小写。
    ///
    /// 返回写入条数（0 = 没有一条是有效路径）。
    /// </summary>
    private static int ApplyUpsert(IReadOnlyList<string> paths)
    {
        if (paths == null || paths.Count == 0) return 0;

        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var docs = new List<IndexDoc>(paths.Count);
        var stale = new List<string>(paths.Count);
        foreach (string path in paths)
        {
            if (string.IsNullOrEmpty(path)) continue;
            if (!seen.Add(path)) continue;
            try
            {
                bool isDir = Directory.Exists(path);
                var info = new FileInfo(path);
                if (!isDir && !info.Exists) continue;
                if (isDir && QbarRoots.Skip(Path.GetFileName(path))) continue;
                long size = isDir ? 0 : info.Length;
                int day = isDir ? 0 : QbarSyntaxValues.ToDay(info.LastWriteTime);
                stale.Add(path);
                docs.Add(MakeDoc(path, isDir, size, day, 0));
            }
            catch (Exception ex) { CoreLog.Swallow(ex, "增量写入索引"); }
        }
        if (docs.Count == 0) return 0;

        bool ok;
        lock (WriteGate) { ok = ApplyAndCommitLocked(docs, stale); }
        if (!ok)
        {
            _problem = "增量写入失败：" + TantivyApi.LastError;
            CoreLog.WarnOnce("索引增量写入失败", _problem);
            /* 提交失败、重开也失败时，writer 已经被 Close() 掉了（CurrentDir 变空）。
             * 这时 _ready 仍是 1：Describe()/--index-status 照旧报"N 个文件、建索引于 …"一切正常，
             * 而之后每一批写入都会失败、每次搜索都回"索引未打开" —— 用户看到的是
             * "搜索突然什么都搜不到，但状态页说索引好好的"。把 ready 清掉，让状态说实话，
             * 也让下一次启动走 OpenIndexWithRecovery 的自愈分支。 */
            if (TantivyApi.CurrentDir.Length == 0)
                Interlocked.Exchange(ref _ready, 0);
            return 0;
        }
        /* 这里**不再**刷新 builtAt / 计数：这一批可能还没提交（ApplyAndCommitLocked
         * 只在攒够时才提交），统计要在真正 commit 之后才准。刷新挪进了 CommitLocked。 */
        /* 正文索引跟着文件名索引的增量走：同一个文件变了，两边都要更新。
         * 放这里而不是 watcher 里，是因为校准 / 整根重扫 / 快照 diff 也走这条入口，
         * 只在 watcher 挂一次会漏掉"停机期间改过的文件"。 */
        ContentIndex.NotifyChanged(stale);
        return docs.Count;
    }

    /// <summary>**唯一**的删除入口：去重后在一次 <see cref="WriteGate"/> 里删完并提交。</summary>
    private static int ApplyDelete(IReadOnlyList<string> paths)
    {
        if (paths == null || paths.Count == 0) return 0;

        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var unique = new List<string>(paths.Count);
        foreach (string path in paths)
        {
            if (string.IsNullOrEmpty(path)) continue;
            if (!seen.Add(path)) continue;
            unique.Add(path);
        }
        if (unique.Count == 0) return 0;

        bool ok;
        lock (WriteGate) { ok = ApplyAndCommitLocked(new List<IndexDoc>(0), unique); }
        if (!ok)
        {
            _problem = "删除索引条目失败：" + TantivyApi.LastError;
            CoreLog.WarnOnce("索引删除失败", _problem);
            return 0;
        }
        ContentIndex.NotifyDeleted(unique);
        return unique.Count;
    }

    /// <summary>
    /// 前缀删除的入口层：归一化 → 在同一次 <see cref="WriteGate"/> 里删完（**不一定**当场提交，
    /// 判据与 <see cref="ApplyDelete"/> 一样交给 <see cref="ShouldCommit"/>）。
    ///
    /// 返回 1 = 这条前缀被接受、0 = 归一化拒了它 / 删除失败（原话已经进 <see cref="_problem"/> 与日志）。
    /// 为什么返回值这么粗：前缀删除删掉多少条在 commit 之前根本不可知（见 Rust 侧注释），
    /// 编一个数字出来只会让上层错以为它有精确的条数。
    /// </summary>
    private static int ApplyDeletePrefix(string dir)
    {
        string? prefix = NormalizePrefix(dir);
        if (prefix == null) return 0;

        bool ok;
        lock (WriteGate) { ok = ApplyDeletePrefixLocked(prefix); }
        if (!ok)
        {
            _problem = "按目录前缀删除失败：" + _deleteError;
            CoreLog.WarnOnce("索引按目录前缀删除失败", _problem);
            return 0;
        }
        /* 正文索引这一侧**不动**：它按路径精确删除（ContentIndex.NotifyDeleted 的队列形状），
         * 没有前缀删除能力。这是本轮修完之后仍然存在的残留缺口，已写进交付说明 ——
         * 不在这里假装通知它一条"前缀"（那会被当成一个文件路径，什么也删不掉）。 */
        return 1;
    }

    /// <summary>
    /// 在**已经持有** <see cref="WriteGate"/> 的前提下删掉一棵旧子树。
    ///
    /// 顺序与 <see cref="ApplyAndCommitLocked"/> 严格一致，三处都必须一样：
    ///   1. 熔断期内直接放弃（这一段跑在写线程上，撞同一堵墙只会烧 CPU）；
    ///   2. 先看索引还在不在（`EnsureOpenLocked`），watcher 的批次是最容易碰上
    ///      "上一轮写坏、索引停在未打开"的那条路；
    ///   3. **两个重试账都排在这次删除之前**（它们都是删除，没有依赖后面 add 的东西）。
    ///
    /// 失败时的处置与纯删除一样（不是 upsert 那种"不写"）：排进前缀重试队列 + 记写故障。
    /// 理由同 <see cref="QueueRetryDelete"/>：这里没有 add 要保护，"不写"什么都保护不了，
    /// 而留着不删的后果正是 TD-10 那个症状（整棵幽灵子树）。
    /// </summary>
    private static bool ApplyDeletePrefixLocked(string prefix)
    {
        if (Environment.TickCount64 < Volatile.Read(ref _commitBlockedUntil)) return false;

        EnsureOpenLocked("按目录前缀删除前");

        /* ★ tantivy 的 opstamp 语义：`delete_query` 只吃它**之前**的 add。
         * 两个重试账里都是删除，把它们排在这里不会误伤谁；
         * 而排到本次写入之后就会被这一批新加的文档吃掉。 */
        DrainRetryDeletes();
        DrainRetryPrefixes();

        if (!TryDeletePrefix(prefix))
        {
            NoteWriteFault($"按目录前缀删除失败（{_deleteError}）：{prefix} 下的旧条目还在索引里，已排进重试队列");
            QueueRetryPrefix(prefix);
            return false;
        }

        /* 留底：重开重放时这条前缀删除必须跟着重放。不留的话，一次 commit 失败换 writer
         * 就会把这次清理整份丢掉 —— 旧子树在索引里复活，而账上一切正常。 */
        RetainPrefixForReplayLocked(prefix);

        int pending = Interlocked.Add(ref _pendingSinceCommit, 1);
        /* ★ v1.9.40：判 false 只是"现在不提交" —— 交给定时器到点再来，别让这一条
         * 等到下一次无关的 watcher 事件。 */
        if (!ShouldCommit(pending, incremental: true)) { ArmCommitTimer(); return true; }
        return CommitLocked();
    }

    /// <summary>
    /// 把一条前缀删除记进留底清单。<b>调用方必须持有 <see cref="WriteGate"/>。</b>
    ///
    /// 预算口径与 <see cref="RetainForReplayLocked"/> 同一套（<see cref="ReplayBudgetExceeded"/>）：
    /// 超预算就如实记一笔写故障，不硬塞。**不记"丢条"**：前缀删除没留底最坏的后果是
    /// "旧子树还在索引里"（方向是"多"），不是"少了一条文档" —— 记进丢条会让
    /// `盘上 + 丢条 <= 计划` 这条恒等式与 `Done` 一起说谎。
    /// </summary>
    private static void RetainPrefixForReplayLocked(string prefix)
    {
        int retained = 0;
        foreach (PendingWrite op in _pendingOps) retained += op.Count;
        if (ReplayBudgetExceeded(retained, 1))
        {
            NoteWriteFault($"索引重放缓冲已满（{retained:N0}/{PendingDocsMax:N0}）："
                           + $"前缀删除「{prefix}」没留底，重开重放时这条清理会丢（旧子树可能还在索引里）");
            CoreLog.WarnOnce("索引重放缓冲已满",
                $"重放缓冲已满（{retained:N0}/{PendingDocsMax:N0} 条），前缀删除不再留底："
                + "若这一批走上重开重放，旧子树可能留在索引里，等下一次校准 / 重扫清理");
            return;
        }
        _pendingOps.Add(new PendingWrite
        {
            IsPrefixDelete = true,
            Prefixes = new List<string> { prefix },
        });
    }

    /// <summary>
    /// 已经有文档在手（不必再 stat 一遍）时的幂等写入：按路径删旧条目 + 加新文档 + 提交。
    /// 整根重扫走这条；全量重建不走（索引目录刚清空，删是白费）。
    /// </summary>
    private static void ApplyUpsertDocs(List<IndexDoc> docs, bool jsonLegacy = false)
    {
        if (docs.Count == 0) return;
        var stale = new List<string>(docs.Count);
        foreach (IndexDoc doc in docs) stale.Add(doc.Path);

        bool ok;
        lock (WriteGate) { ok = ApplyAndCommitLocked(docs, stale, jsonLegacy); }

        /* **先清空，再判成败** —— 顺序不能反。
         *
         * 以前 `docs.Clear()` 写在 `if (!ok) return;` 之后，于是写入失败时这一批
         * 就留在列表里不清：调用方 `ScanRoot` 继续往同一个 batch 里塞，下一次
         * `batch.Count >= BuildBatchDocs` 又调进来、又失败、又不清 …… 批次越滚越大。
         * 计数路径上表现不出来（每次只多 2 万条），但一旦进入"commit 连续失败 →
         * 熔断 5 分钟"的状态，这 5 分钟里每一批都失败、每一批都不清，
         * 列表跟着目录树一起长 —— 2026-11-25 那次工作集冲到 5 GB 就是这么来的。
         *
         * 清空的语义是对的：失败时这批文档本来就已经丢了（`_problem` 记了原因），
         * 留着它们不会让数据回来，只会让内存跟着目录树涨。 */
        docs.Clear();

        if (!ok)
        {
            _problem = "重扫写入失败：" + TantivyApi.LastError;
            CoreLog.WarnOnce("索引重扫写入失败", _problem);
            return;
        }
        ContentIndex.NotifyChanged(stale);
    }

    /// <summary>
    /// 在**已经持有** <see cref="WriteGate"/> 的前提下：删旧条目 → 加新文档 →
    /// **攒够才**提交（判据见 <see cref="ShouldCommit"/>）。
    ///
    /// 为什么 commit 必须留在锁里：commit 一旦失败，writer 里待提交的文档就已经被取走了
    /// （D62）。如果锁只包到 add，另一个线程的 commit 会把**我的**这一批一起取走 ——
    /// 它成功了、我这边却什么都没提交上，于是"两个线程各写 200 条"最后只有 200 条。
    /// 把提交收进锁里，这一批的"删 + 加 + 提交"才是原子的。
    ///
    /// 为什么可以不再每批提交：见方法体里那段（上游 commit = 关 channel + join 全部
    /// worker + 重开；删除是 opstamp 语义，同批内 d2 能正确吃掉 a1）。
    ///
    /// commit 失败时把这一批重新 add 一遍再提交一次：还持有原始文档的正是这一层，
    /// 重试的责任在这里（Rust 层重试只会提交出一个空索引）。
    /// </summary>
    /// <param name="jsonLegacy">
    /// true = 走 JSON 入口（ipidx_add_docs）。只有夹具构建用它：
    /// 那条 ABI 必须留着且被真实用到，否则它坏了没人知道。
    /// </param>
    private static bool ApplyAndCommitLocked(List<IndexDoc> docs, List<string> stale, bool jsonLegacy = false)
    {
        /* 熔断期内直接丢批次：这一段在写线程上，不能让它一直烧 CPU 去撞同一堵墙。 */
        if (Environment.TickCount64 < Volatile.Read(ref _commitBlockedUntil)) return false;

        /* ★ QA ①（2026-12-12）：进写之前先看索引还在不在（同 FlushBatch）。
         * watcher 的增量批次是最容易碰上"上一轮写坏、索引停在未打开"的那条路：
         * 它每 1.5 秒就来一次，不补开的话用户改个文件名永远搜不到。 */
        EnsureOpenLocked("增量写入前");

        /* ★ 1.9.4：上一次删不掉的旧条目先补删。必须排在下面所有 add 之前 ——
         * tantivy 的 `delete_term` 只吃它之前的 add，排到后面会把这一批刚加的一起删掉。 */
        DrainRetryDeletes();
        /* ★ TD-10：前缀删除的重试账同理，而且更硬 —— 一条迟到的前缀删除会吃掉这期间
         * 新增到该目录下的**所有**文档（见 QueueRetryPrefix）。位置一样：所有 add 之前。 */
        DrainRetryPrefixes();

        if (stale.Count > 0 && !TryDeletePaths(stale))
        {
            /* ★ 1.9.4：删不掉旧条目就**不许 add**。
             *
             * 1.9.3 这里写的是"删不掉最多是同一路径两条，写不进去才是没有 —— 留痕后继续"。
             * 前半句说反了主次：`add` 出去的那一条会和旧条目**永久**并存（append-only，
             * 没有任何一步会回头合掉），用户看到"每个文件都出现两遍"，而账上全绿；
             * 而"这一批没写进去"是有账（`_problem` → `--index-status` 退出码 1）、
             * 也有下一次的（watcher 再报一次 / 校准 / 重扫都会重走这里，那时删除通常已经能过）。
             *
             * 纯删除（`docs` 为空）走另一条路：没有 add 要保护，"不写"保护不了什么，
             * 该做的是**排进重试队列**，见 QueueRetryDelete 里那句"为什么 upsert 不能排队"。 */
            NoteWriteFault(docs.Count == 0
                ? $"删除索引条目失败（{_deleteError}）：{stale.Count:N0} 条旧条目还在索引里，已排进重试队列"
                : $"删除旧索引条目失败（{_deleteError}）：这一批 {docs.Count:N0} 条没写"
                  + "（写下去就会和旧条目同时存在、搜出两条），下一次写入再试");
            CoreLog.WarnOnce("删除旧索引条目失败",
                "删除旧索引条目失败：" + _deleteError + (docs.Count == 0 ? "，已排进重试队列" : "，这一批不写"));
            if (docs.Count == 0) QueueRetryDelete(stale);
            return false;
        }
        int added = 0;
        if (docs.Count > 0)
        {
            added = AddBatch(docs, jsonLegacy);
            if (added < 0) return false;
        }
        /* ★ 2026-12-12：留底。"删旧 + 加新"都已经进了 writer，但还没落盘 —— commit
         * 一旦失败，writer 会被整个换掉（见 ReopenAndReplayLocked），没留底就等于把
         * 这一批静默扔掉。delete 排在前、add 排在后，与 upsert 的原语义一致。
         *
         * ★ QA ③：整批都留（`added` 条也已接收），`added` 只用来记"有多少条没进过
         * writer"。为什么不能只留尾巴：重开那一步的 `Close()` 内部会 `writer.commit()`
         * （src/ipidx/src/lib.rs:1144），它可能把这一批真的落了盘、也可能没落 ——
         * 只留尾巴等于赌"它一定落了盘"，赌输一次就是整批消失。重放侧改成
         * "先按路径删一遍再 add"（幂等），所以留整批不会写重。 */
        RetainForReplayLocked(docs, stale, added);

        /* ── 攒着，不再每批提交 ────────────────────────────────────────
         *
         * 上游的 `commit` 不是"刷一下缓冲区"：它是
         * `prepare_commit` → 关掉文档 channel → **join 全部索引 worker**
         * → 再逐个 `add_indexing_worker()` 重开（index_writer.rs:620-651），
         * 然后才落 meta。watcher 每 1500 ms 出一批，改造前每批一次 commit
         * = 每 1.5 秒把整组 worker 拆了重建一遍，反过来又保证不了"批内原子"。
         *
         * 现在 delete_term / add_document 只入队，提交节流统一交给
         * `ShouldCommit`（CommitBatchDocs / CommitIntervalMs / MinDocsForTimedCommit
         * 三个常量，和扫描路径共用同一套）。
         *
         * 放宽到"攒够再提"仍然是对的，因为 tantivy 的删除是 opstamp 语义：
         * `delete_term` 只影响它**之前**的 add（index_writer.rs:686-700）。
         * 同一路径在一个窗口里 upsert 两次 → d1,a1,d2,a2，d2 会吃掉同批里的 a1，
         * 最后只剩 a2；结果和"每批一提交"完全一致。 */
        int pending = Interlocked.Add(ref _pendingSinceCommit, Math.Max(added, 0) + stale.Count);
        /* ★ v1.9.40：同一处：判 false 只是延后提交，由到点定时器兑现（见 ArmCommitTimer）。 */
        if (!ShouldCommit(pending, incremental: true)) { ArmCommitTimer(); return true; }

        /* ★ 2026-12-12：提交与自愈都收进 CommitLocked 了。
         *
         * 以前这里自己写了一段"失败 → 关掉 → 重开 → 重放这一批"的循环，而扫描批次路径
         * （CommitLocked 的唯一另一个调用方）**没有**对应的逻辑 —— 同一次故障，增量路径
         * 能自愈、扫描路径整轮作废。现在两条路走同一份实现：换 writer、按原顺序重放
         * 留底清单、成功才返回 true（失败计数只在"一次就成"时清零，熔断照旧）。 */
        if (CommitLocked(jsonLegacy)) return true;

        /* 走到这里 = 自愈也没救回来（CommitLocked 里已经重开重放最多三次）。留痕就够了：
         *   · 熔断期内 → 这批本来也写不进去；
         *   · writer 已换新但重放失败 → 条数已在 ReopenAndReplayLocked 里如实记过；
         *   · 从没打开过索引 → 没东西可重放。
         * 这里**不许**再补一笔丢条：重复记账会让"自愈成功"的一轮被判成"丢过条"。 */
        return false;
    }

    /// <summary>一批文档写进去：默认二进制，夹具构建要 JSON 时传 true。</summary>
    private static int AddBatch(List<IndexDoc> docs, bool jsonLegacy)
        => jsonLegacy ? TantivyApi.AddDocs(docs) : TantivyApi.AddDocsBinary(docs);
}
