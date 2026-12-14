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
/// Qbar 文件索引的目录删除：路径删除、前缀删除、删不掉的重试队列、以及"没确认落盘"的重放清单。
/// （第二批拆分，从 <c>QbarIndex.cs</c> **两段并一份**：L3771–4201 + L5087–5099 的 P/Invoke）
///
/// <b>谁调我</b>（全部是"调用方已持 <c>WriteGate</c>"的形状 —— 本文件 <c>lock (WriteGate)</c> 计数 = 0）：
///   · <c>QbarIndex.Api.cs</c> 的 <c>ApplyDelete</c> / <c>ApplyDeletePrefixLocked</c> / <c>ApplyUpsertDocs</c> /
///     <c>ApplyAndCommitLocked</c> 调 <c>TryDeletePaths</c> / <c>DrainRetryDeletes</c> / <c>QueueRetryDelete</c> /
///     <c>RetainForReplayLocked</c>；
///   · <c>QbarIndex.Heal.cs</c> 的 <c>ReopenAndReplayLocked</c> 调 <c>ReplayOps</c>（2 处）与
///     <c>ForgetPendingReplayLocked</c>（2 处）；
///   · <c>ForgetPendingReplayLocked</c> 还被 <c>QbarIndex.Lifecycle.cs</c>（Stop）、<c>QbarIndex.Build.cs</c>（Worker）、
///     <c>QbarIndex.Write.cs</c>（CommitLocked）、<c>QbarIndex.State.cs</c>、<c>QbarIndex.TestHooks.cs</c> 各调若干次；
///   · 外部：<c>QbarIndexWatcher.cs</c> 直接用 <c>NormalizePrefix</c> / <c>IsUnderPrefix</c>（这两个是 internal，不许改可见性）。
///
/// <b>我调谁</b>：<c>ReplayOps</c> / <c>RetainForReplayLocked</c> / <c>DrainRetryDeletes</c> 之间的互相调用都在本文件内；
/// <c>TryDeletePrefix</c> 是 <c>NativeDeletePrefix</c> 的唯一调用点（文件尾那个 P/Invoke）。
/// <c>ReplayOps</c> 除 Heal 的 2 处外还有 <c>QbarIndex.TestHooks.cs</c> 1 处调用（自检 seam）。
/// 本文件不调 Write / Heal / Lifecycle 的任何私有方法 —— 依赖是**单向**的（它们调我）。
/// </summary>
internal static partial class QbarIndex
{
    // ─────────────────────────── 目录删除（路径 / 前缀 / 重试 / 重放） ───────────────────────────

    /// <summary>
    /// 唯一的删除出口：删干净回 true，删不掉回 false（原话留在 <see cref="_deleteError"/>）。
    ///
    /// 为什么把"删不掉"做成一个**必须被处理**的返回值，而不是像 1.9.3 那样
    /// `if (&lt; 0) WarnOnce(...)` 就继续：删除失败之后继续 add，append-only 的索引里就是
    /// **同一路径两条** —— 搜索结果两条一模一样、`stats().docs` 虚高、索引体积一路涨，
    /// 而那是**永久**的（没有哪一步会回头把它合掉）。这条风险在 1.9.3 的交付说明里
    /// 只写成了文档待办，用户原话："那这个问题为什么不修呢？一起修啊！"
    ///
    /// 重试 <paramref name="attempts"/> 次是廉价的一半对策：杀软/同步盘的占用是瞬时的，
    /// 同一批里再发一次往往就过了（本机现场 `PermissionDenied` 一秒内自愈）。
    /// 剩下的一半由调用方决定（重放里"不写"、纯删除里"排进重试队列"）。
    /// </summary>
    private static bool TryDeletePaths(IReadOnlyList<string> paths, int attempts = 2)
    {
        if (paths == null || paths.Count == 0) return true;
        int tries = attempts < 1 ? 1 : attempts;
        for (int i = 0; i < tries; i++)
        {
            /* 自检注入：只影响自检进程，生产路径从不写 `_deleteFaultLeft`。
             * 注入也算一次"尝试"—— 这样 `attempts = 2` 的语义（连试两次）不会被注入改写。 */
            if (Volatile.Read(ref _deleteFaultLeft) > 0)
            {
                Interlocked.Decrement(ref _deleteFaultLeft);
                _deleteError = "注入的删除失败（自检）";
                continue;
            }
            if (TantivyApi.DeletePaths(paths) >= 0)
            {
                _deleteError = "";
                return true;
            }
            _deleteError = TantivyApi.LastError;
            if (_deleteError.Length == 0) _deleteError = "ipidx_delete 返回失败但没有原话";
        }
        return false;
    }

    /// <summary>
    /// 把删不掉的路径排进重试队列（下一次写入前**在 add 之前**再删一遍）。
    /// <b>调用方必须持有 <see cref="WriteGate"/>。</b>
    ///
    /// 只用于**纯删除**：upsert 里那条删除绝对不能排队 —— 排队意味着"以后把它删掉"，
    /// 而 upsert 的 add 已经放弃了，删掉旧条目之后这个路径就**一条都不剩**（文档消失），
    /// 那比留着旧版本糟得多。
    /// </summary>
    private static void QueueRetryDelete(IReadOnlyList<string> paths)
    {
        int added = 0;
        foreach (string path in paths)
        {
            if (string.IsNullOrEmpty(path)) continue;
            if (_retryDeletes.Contains(path)) continue;                  // 已经在队列里，不重复记
            if (_retryDeletes.Count >= RetryDeleteMax)
            {
                Interlocked.Increment(ref _staleOverflow);
                continue;
            }
            if (_retryDeletes.Add(path)) added++;
        }
        if (added > 0) Interlocked.Add(ref _staleQueued, added);
    }

    /// <summary>
    /// 重试队列：把上一次删不掉的路径再删一遍。成功就清账，失败就原样留着。
    /// <b>调用方必须持有 <see cref="WriteGate"/>，且必须排在本次写入的任何 add 之前。</b>
    ///
    /// "排在 add 之前"是 tantivy 的语义要求（`delete_term` 只吃它之前的 add）。
    /// 一次只试一遍：这一段在写热路径上，不能为了几条幽灵条目把每批写入都拖成两倍。
    ///
    /// ## 为什么"删掉了就立刻清账"，而不是等提交成功再清
    ///
    /// 两个坏处都真实存在，只能选轻的那个：
    ///   · 现在这样（删除**被 writer 接收**就清）：万一接下来那次提交失败，
    ///     这条删除可能没落盘，幽灵再活一轮、账上却是 0。它最坏只是"多一条搜得到
    ///     的旧条目"，而且下一次真正的 upsert / 重扫 / 重建都会再清一遍；
    ///   · 留在队列里等下一次：队列会在**每次**写入前重发同一批删除，而一条
    ///     迟到的 `delete_term` 会把它之后 add 进去的同路径文档一起删掉 ——
    ///     那是**文档消失**，比幽灵重得多。
    /// 所以清账宁可早、不可晚；没清干净的部分交给 `Close()`（它内部会 commit）与重扫。
    /// </summary>
    private static void DrainRetryDeletes()
    {
        if (_retryDeletes.Count == 0) return;
        var paths = new List<string>(_retryDeletes);
        if (!TryDeletePaths(paths, attempts: 1)) return;      // 还是删不掉：账不清零，下次再来
        _retryDeletes.Clear();
        Volatile.Write(ref _staleQueued, 0);
    }

    // ─────────────────── 按目录前缀删除（TD-10）───────────────────
    //
    // 缺陷现场：把一个文件夹改名（或者删掉一个非空目录）之后，`ReadDirectoryChangesW` 只报
    // **目录那一条**记录。旧代码想用"在旧路径上枚举子树"把它补齐 —— 而旧路径那时已经不存在了，
    // 枚举恒为空。结果：目录自己那条记录被删掉，底下**所有文件**的记录留在索引里、
    // 路径还是旧的 —— 用户搜得到这些文件，点开是"文件不存在"，直到 6 小时校准或整根重扫。
    //
    // 现在换一条不需要磁盘的路：`pathid` 是 raw 文本字段、值就是**小写全路径**
    // （src/ipidx/src/lib.rs:1215），所以"整棵子树"在词条字典上就是一个字典序区间，
    // Rust 侧 `ipidx_delete_prefix` 一次 `RangeQuery` 删干净。

    /// <summary>
    /// 目录前缀的归一化：**去空白 → 分隔符统一成 '\' → 去掉尾部所有 '\' → 补回恰好一个 '\' → 小写**。
    /// 纯函数，自检逐格钉住（<c>D:\a</c> / <c>D:\a\</c> / <c>D:\a\\</c> / 大小写混写 / 空串）。
    ///
    /// 为什么必须补尾部分隔符：`pathid` 存的是完整路径，`d:\a` 既是目录 `a` 自己那条记录，
    /// 又是 `d:\ab\...` 的字面前缀。不补分隔符，改 `D:\a` 的名会把 `D:\ab\` 整棵树一起删掉。
    ///
    /// 返回 null = 这条输入**不该**做前缀删除：
    ///   · 空串 / 只有分隔符 —— 空前缀在词条字典上等于"整个索引"，一次误传就是清库；
    ///   · 盘根（<c>D:</c> 归一化之后就是它）—— 一次能删掉几十万条，而 watcher 永远报不出
    ///     盘根本身（根目录的变更不在自己的监视范围里）。真要整盘清，那是整根重扫的场景。
    /// Rust 侧 `prefix_key` 有同一道闸（判据是同一份，不是"两边各写一个"）。
    /// </summary>
    internal static string? NormalizePrefix(string? dir)
    {
        if (string.IsNullOrWhiteSpace(dir)) return null;
        string p = dir.Trim().Replace('/', '\\').TrimEnd('\\');
        if (p.Length == 0) return null;
        if (p.Length == 2 && p[1] == ':' && char.IsLetter(p[0])) return null;   // 盘根
        return p.ToLowerInvariant() + "\\";
    }

    /// <summary>
    /// 归一化前缀的**紧**上界（Rust 侧 `RangeQuery` 的 <c>Bound::Excluded</c>）。纯函数，自检钉格。
    ///
    /// 为什么是"最后一个字符 +1"而不是拼一个 <c>'\u{10FFFF}'</c>：归一化保证了前缀以
    /// <c>'\'</c>(U+005C) 结尾，+1 就是 <c>']'</c>(U+005D)，这个上界**紧得不能再紧** ——
    /// 以 prefix 开头的字符串一定 `<` 它，不以 prefix 开头的字符串一定 `>=` 它。
    /// 拼 U+10FFFF 的写法会对"名字里真的含 U+10FFFF"的路径漏删，而紧上界不依赖这个假设。
    ///
    /// C# 这一份**不参与生产写入**（生产只把前缀交给 Rust，上界在 Rust 里算）。
    /// 留在这里是因为它是这条删除的判据本身，必须在自检里逐格可见、可断 ——
    /// 两边写错任何一格都会表现成"改名之后旧文件搜得到"或"隔壁目录整棵消失"。
    /// </summary>
    internal static string PrefixUpperBound(string prefix)
    {
        if (string.IsNullOrEmpty(prefix)) return "";
        char last = prefix[prefix.Length - 1];
        /* 走不到（归一化保证结尾是 '\'）：留着是为了"万一将来有人放宽归一化"也不抛异常、
         * 也不返回一个比 lower 还小的上界（那会把区间变成空的，删除静默失效）。 */
        if (char.IsSurrogate(last) || last == char.MaxValue) return prefix + '\uFFFF';
        return prefix.Substring(0, prefix.Length - 1) + (char)(last + 1);
    }

    /// <summary>
    /// <paramref name="path"/> 是不是在 <paramref name="prefix"/> 这棵子树**里面**（不含目录自己那条记录）。
    /// <b><paramref name="prefix"/> 必须是 <see cref="NormalizePrefix"/> 的结果。</b>
    ///
    /// "不含自己"是刻意的：`d:\a` 这条目录记录不带尾部分隔符，它不落在 `d:\a\` 这个区间里 ——
    /// 所以删一个目录时**必须"精确删 + 前缀删"两条都发**，缺一条就留下一条指向旧路径的目录记录。
    /// </summary>
    internal static bool IsUnderPrefix(string path, string prefix)
        => path.Length > prefix.Length && path.StartsWith(prefix, StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// 按目录前缀删整棵旧子树（唯一出口）。删干净回 true，删不掉回 false（原话留在 <see cref="_deleteError"/>）。
    ///
    /// 与 <see cref="TryDeletePaths"/> 同一套纪律：注入也算一次尝试、失败重试
    /// <paramref name="attempts"/> 次、失败原话进 <see cref="_deleteError"/>。
    /// 为什么也必须"重试 + 必须被处理"：删不掉的前缀背后是**整棵**幽灵子树，
    /// 那不是"少一条"，而是用户改完名之后搜出来一堆打不开的文件（TD-10 的症状本身）。
    /// </summary>
    private static bool TryDeletePrefix(string prefix, int attempts = 2)
    {
        if (string.IsNullOrEmpty(prefix)) return true;
        int tries = attempts < 1 ? 1 : attempts;
        byte[] json = System.Text.Encoding.UTF8.GetBytes(JsonSerializer.Serialize(new[] { prefix }));
        for (int i = 0; i < tries; i++)
        {
            /* 自检注入：与 TryDeletePaths 共用同一个计数器（见 _deleteFaultLeft 的注释）。 */
            if (Volatile.Read(ref _deleteFaultLeft) > 0)
            {
                Interlocked.Decrement(ref _deleteFaultLeft);
                _deleteError = "注入的删除失败（自检）";
                continue;
            }
            /* 边界情况要挡住：dll 还没跟着换（旧构建里没有 `ipidx_delete_prefix`）时
             * P/Invoke 会抛 `EntryPointNotFoundException`。那不能让监视线程带着异常走掉，
             * 也不能假装删成功 —— 记成删除失败，走重试账与日志（下一次换上新 dll 就好了）。 */
            try
            {
                if (NativeDeletePrefix(json, (nuint)json.Length) >= 0)
                {
                    _deleteError = "";
                    return true;
                }
                _deleteError = TantivyApi.LastError;
            }
            catch (Exception ex)
            {
                _deleteError = "ipidx_delete_prefix 调用失败：" + ex.Message;
                CoreLog.WarnOnce("索引前缀删除不可用", _deleteError);
            }
            if (_deleteError.Length == 0) _deleteError = "ipidx_delete_prefix 返回失败但没有原话";
        }
        return false;
    }

    /// <summary>
    /// 把删不掉的目录前缀排进重试队列（下一次写入前**在 add 之前**再删一遍）。
    /// <b>调用方必须持有 <see cref="WriteGate"/>。</b>
    ///
    /// "排在 add 之前"在这里比精确删除更硬：一条迟到的前缀删除会把这期间**新增**到该目录下的
    /// 文档一起吃掉（`delete_query` 只吃它之前的 add）。所以清账纪律与
    /// <see cref="DrainRetryDeletes"/> 完全一致：**被 writer 接收就立刻清账**，宁可早、不可晚。
    /// </summary>
    private static void QueueRetryPrefix(string prefix)
    {
        if (string.IsNullOrEmpty(prefix)) return;
        if (_retryPrefixes.Contains(prefix)) return;
        /* 队列必须有上界（与 _retryDeletes 同一条理由：系统性失败时不能跟着次数一直长）。
         * 溢出的那一条不排队 —— 它有日志与写故障行，剩下的交给 6 小时校准 / 整根重扫。 */
        if (_retryPrefixes.Count >= RetryDeleteMax) return;
        _retryPrefixes.Add(prefix);
    }

    /// <summary>
    /// 前缀重试队列：把上一次删不掉的前缀再删一遍。成功就清账，失败就原样留着。
    /// <b>调用方必须持有 <see cref="WriteGate"/>，且必须排在本次写入的任何 add 之前。</b>
    /// 一次只试一遍（理由同 <see cref="DrainRetryDeletes"/>：这一段在写热路径上）。
    /// </summary>
    private static void DrainRetryPrefixes()
    {
        if (_retryPrefixes.Count == 0) return;
        var prefixes = new List<string>(_retryPrefixes);
        var still = new List<string>(prefixes.Count);
        foreach (string prefix in prefixes)
            if (!TryDeletePrefix(prefix, attempts: 1)) still.Add(prefix);
        /* 只把还删不掉的留下：这一轮删成功的必须清账，否则它们会在**每一次**写入前重发一遍，
         * 而迟到的前缀删除会吃掉那时候才新增进来的文件（见 QueueRetryPrefix）。 */
        _retryPrefixes.Clear();
        foreach (string prefix in still) _retryPrefixes.Add(prefix);
    }

    /// <summary>
    /// 按原顺序把一批写操作重放到**当前** writer 上。任一步失败就停（后面的顺序已经不可信）。
    ///
    /// 每个 add 之前都先按路径删一遍：这一步让重放**幂等**。没有它，重放就有了一个
    /// 无法回避的两难 —— `Close()` 里的 `writer.commit()` 可能已经把待提交的文档落盘，
    /// 整份重放就写重（append-only，搜索里两条一样的）；不整份重放又会在
    /// "Close 也没救回来"时丢一整批。先删后加两头都对：真落过盘的被删掉再补一次，
    /// 没落盘的删不到东西、照常加进去。这与 upsert 的"先删后加"是同一个道理
    /// （见 <see cref="ApplyUpsert"/>：那不是优化，是正确性）。
    ///
    /// ## ★ 1.9.4：那个"删除失败不算致命"的说法是**错的**，已删掉
    ///
    /// 1.9.3 这里写的是"删除失败不算致命：最多多出一条同路径的旧条目"，
    /// 然后 `WarnOnce` 一句就照加。两件事都不成立：
    ///   · "最多多出一条"里那个"多"是**永久**的 —— append-only，没有任何一步会合掉它；
    ///   · 它不是"一条旧条目"那么无害：同一路径两条意味着每次搜索都看到重复项，
    ///     而且**没有任何一本账**记录这件事（`--index-status` 全绿、`Done=true`）。
    ///
    /// 现在删不掉就**不 add**，本次尝试立刻失败（<paramref name="stop"/> 带回原话）。
    /// 为什么选"少"而不是"多"：
    ///   · "少"这一侧**有账** —— 调用方走失败分支，按 `atRisk - landed` 的实测差值记丢条
    ///     （见 <see cref="ReopenAndReplayLocked"/>），恒等式 `盘上 + 丢条 <= 计划` 照样成立；
    ///   · "少"这一侧**有修** —— `droppedDocs > 0` ⇒ `Done=false` ⇒ 下次启动重扫；
    ///   · "多"那一侧两个都没有：账上是干净的，盘上是脏的，而且永远不会自己好。
    ///
    /// 单条 delete op 删不掉则**不中断**整份清单（后面没有 add 依赖它，中断只会让
    /// 后面的文档也无谓地丢）：排进重试队列 + 记进"可能残留"那本账。
    ///
    /// ## ★ QA 2026-12-12（第三轮）：短收不是成功
    ///
    /// `AddDocsBinary` / `AddDocs` 返回的是**接收条数**。旧写法只判 `&lt; 0`：
    /// 磁盘被持续捏住时它短收（`0 &lt;= got &lt; docs.Count`），这里却继续写后面的 op、
    /// 照样 `return true`，调用方于是宣布"重放成功" —— QA 现场两次"重放 400 条成功"，
    /// 盘上只多 201 / 2 条，那 199 / 398 条连账都没有。
    ///
    /// 所以现在通过 <paramref name="plannedAdds"/> / <paramref name="acceptedAdds"/>
    /// 把"计划 / 实际接收"如实回报给调用方**去记账**。
    /// **故意不在这里记丢条**：`return false` 之后调用方会走失败分支，那里用
    /// "盘上实测差值"（`atRisk - landed`）把同一批算了一遍；两处都记就双计，
    /// `盘上 + 丢条 <= 计划` 立刻破。
    /// `got &lt; 0` 仍然立刻 `return false`（它之后那个 op 的顺序已经不可信）。
    /// </summary>
    /// <param name="ops">留底清单的快照（按发生顺序）。</param>
    /// <param name="jsonLegacy">true = 走 JSON 入口（`ipidx_add_docs`），只有夹具构建用得到。</param>
    /// <param name="plannedAdds">这次真正提交给 writer 的 add 条数。</param>
    /// <param name="acceptedAdds">writer 实际接收的 add 条数（短收时小于 <paramref name="plannedAdds"/>）。</param>
    /// <param name="stop">没走完时的原话（进了 <c>trace</c>，最终落进日志与 `_writeFault`）。</param>
    private static bool ReplayOps(List<PendingWrite> ops, bool jsonLegacy,
                                  out int plannedAdds, out int acceptedAdds, out string stop)
    {
        plannedAdds = 0;
        acceptedAdds = 0;
        stop = "";
        /* 上一次删不掉的旧条目先补删 —— 必须排在整个清单之前（见 DrainRetryDeletes）。 */
        DrainRetryDeletes();
        /* TD-10：前缀重试账同样排在清单之前（见 DrainRetryPrefixes / QueueRetryPrefix）。 */
        DrainRetryPrefixes();

        /* 这份清单里所有 add 的路径。删不掉时**这些路径不许进重试队列** ——
         * 队列只删不加（见 QueueRetryDelete）：upsert 批次里 delete 与 add 是同一批路径，
         * 排队等于"过一会儿把它们删掉、但没人再加回来"，那个文件就从索引里彻底消失，
         * 比留着旧版本糟得多。它们由"整份重放"和失败分支的实测差值兜着。 */
        HashSet<string>? addPaths = null;
        foreach (PendingWrite op in ops)
        {
            if (op.IsDelete) continue;
            addPaths ??= new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (IndexDoc doc in op.Docs) addPaths.Add(doc.Path);
        }

        foreach (PendingWrite op in ops)
        {
            if (op.Count == 0) continue;
            if (op.IsPrefixDelete)
            {
                /* 前缀删除的重放：同样是"删不掉方向为多"。后面没有 add 依赖它（这些前缀
                 * 底下的文档这一批本来就不该出现），所以不中断清单，排进前缀重试账。 */
                foreach (string prefix in op.Prefixes)
                {
                    if (TryDeletePrefix(prefix)) continue;
                    QueueRetryPrefix(prefix);
                    NoteWriteFault($"重放前缀删除失败（{_deleteError}）：{prefix} 下的旧条目还在索引里，"
                                   + "已排进重试队列（这些路径可能仍搜得到）");
                    CoreLog.WarnOnce("索引重放前缀删除失败",
                        "重放前缀删除失败：" + _deleteError + "，下一次写入前再删一遍");
                }
                continue;
            }
            if (op.IsDelete)
            {
                /* 删不掉 = 这条旧条目还在索引里（方向是"多"，不是"少"）。
                 * 后面没有 add 依赖它，所以不中断清单；能排队的排队，让下一次写入前再删。 */
                if (!TryDeletePaths(op.Paths))
                {
                    var toRetry = new List<string>(op.Paths.Count);
                    foreach (string path in op.Paths)
                        if (addPaths == null || !addPaths.Contains(path)) toRetry.Add(path);

                    if (toRetry.Count > 0) QueueRetryDelete(toRetry);
                    NoteWriteFault(toRetry.Count > 0
                        ? $"重放删除失败（{_deleteError}）：{toRetry.Count:N0} 条旧条目还在索引里，"
                          + "已排进重试队列（这几个路径可能仍搜得到）"
                        : $"重放删除失败（{_deleteError}）：{op.Paths.Count:N0} 条旧条目还在索引里，"
                          + "清单里还要 add 回来，不排队（由整份重放兜着）");
                    CoreLog.WarnOnce("索引重放删除失败",
                        "重放删除失败：" + _deleteError + "，下一次写入前再删一遍");
                }
                continue;
            }

            List<IndexDoc> docs = op.Docs;

            var paths = new List<string>(docs.Count);
            foreach (IndexDoc doc in docs) paths.Add(doc.Path);

            /* ★ 1.9.4：删不掉就**不许 add**（理由见方法头那段）。 */
            if (!TryDeletePaths(paths))
            {
                stop = $"第{op.Count}条 add 前的删除失败（{_deleteError}）：宁可不写也不写重 ";
                return false;
            }

            int got = AddBatch(docs, jsonLegacy);
            if (got < 0) return false;

            /* 先记账再判短收：短收的这批**顺序没坏**（writer 收了前 got 条），
             * 所以不中断，继续写后面的 op —— 中断只会让后面的文档也无谓地丢。 */
            plannedAdds += docs.Count;
            acceptedAdds += Math.Min(got, docs.Count);
        }
        return true;
    }

    /// <summary>
    /// 把一批刚交给 writer 的写操作记进留底清单（commit 成功后才清）。
    /// <b>调用方必须持有 <see cref="WriteGate"/>。</b>
    ///
    /// 超预算时**这一批直接放弃留底**并如实记账，而不是继续攒：一旦要重开，它就注定
    /// 回不来。宁可现在就把它记成"丢条"（收尾会因此拒绝写 Done=true、下次启动重扫），
    /// 也不能等到重放时才发现少了一截却没账。内存上限的取值依据见 <see cref="PendingDocsMax"/>。
    /// </summary>
    /// <param name="acceptedAdds">
    /// 这一批里 `AddDocsBinary` 实际接收了多少条（`n &lt; 0` 时调用方根本不会走到这里）。
    /// **整批都要留底**：重开那一步的 `Close()` 可能把待提交的文档落盘、也可能没落，
    /// 只有重开之后数一遍才知道它们落没落盘。
    /// 这个数只用来记"有多少条压根没进过 writer"（<see cref="PendingWrite.NotAccepted"/>），
    /// 供 commit 一次就成时补记丢条。传 &lt; 0 = 全部都被接收。
    /// </param>
    private static void RetainForReplayLocked(List<IndexDoc>? adds, List<string>? deletes, int acceptedAdds = -1)
    {
        int retained = 0;
        foreach (PendingWrite op in _pendingOps) retained += op.Count;
        int incoming = (adds?.Count ?? 0) + (deletes?.Count ?? 0);
        if (incoming == 0) return;

        if (ReplayBudgetExceeded(retained, incoming))
        {
            /* ★ QA ③（2026-12-12）：这一批的 add **已经进了 writer**（调用方是在 add 成功之后
             * 才来留底的），能不能落盘取决于**下一次提交**，所以此刻还不能记丢条 ——
             * 记早了会和"提交成功"重复命中同一批文档（盘上有、丢条也有），
             * 恒等式 `盘上 + 丢条 <= 计划` 立刻破掉。
             * 先挂在 `_provisionalAdds` 上，由两个结算点收口：
             *   · 提交成功 → 放掉（确实落盘了）；
             *   · 重开重放 → 按实测差值结算（见 ReopenAndReplayLocked 的失败分支）。
             * delete 不并进这本账：删除没落盘的后果是"盘上留着一条旧条目"，不是少一条文档。 */
            int unstaged = adds?.Count ?? 0;
            if (unstaged > 0) Interlocked.Add(ref _provisionalAdds, unstaged);
            NoteWriteFault($"索引重放缓冲已满（{retained:N0}/{PendingDocsMax:N0}）："
                           + $"这一批 {unstaged:N0} 条没留底，能否落盘看下一次提交"
                           + (deletes != null && deletes.Count > 0
                               ? $"，另有 {deletes.Count:N0} 条删除同样没留底" : ""));
            CoreLog.WarnOnce("索引重放缓冲已满",
                $"重放缓冲已满（{retained:N0}/{PendingDocsMax:N0} 条），新批次不再留底："
                + $"{unstaged:N0} 条 add 先挂起，等下一次提交确认是否真的落盘");
            return;
        }

        if (deletes != null && deletes.Count > 0)
        {
            /* 删除必须排在它对应的 add 之前 —— 这就是 upsert 的原语义，
             * 也是 `delete_term` 的 opstamp 语义要求（只吃它之前 add 进去的文档）。 */
            _pendingOps.Add(new PendingWrite { IsDelete = true, Paths = new List<string>(deletes) });
        }
        if (adds != null && adds.Count > 0)
        {
            int notAccepted = acceptedAdds < 0 ? 0 : Math.Max(0, adds.Count - acceptedAdds);
            _pendingOps.Add(new PendingWrite
            {
                Docs = new List<IndexDoc>(adds),
                NotAccepted = notAccepted,
            });
        }
    }

    /// <summary>放掉留底清单。<b>调用方必须持有 <see cref="WriteGate"/>。</b></summary>
    private static void ForgetPendingReplayLocked() => _pendingOps.Clear();

    // ─────────────────────────── P/Invoke ───────────────────────────

    /// <summary>
    /// `ipidx_delete_prefix` 的原始导入（TD-10）。
    ///
    /// 为什么这条导入在这里，而不是在 `TantivyApi`（那一层的规矩是所有 FFI 都在它一个文件里）：
    /// 它只有**这一个**调用点（<see cref="TryDeletePrefix"/>），参数形状也与 `DeletePaths`
    /// 不同（一组**目录前缀**，不是一组路径）。放这里，读到前缀删除的人在同一屏里就能看到
    /// ABI 边界在哪；`TantivyApi` 那边也就不用为一个方法开一个新形状。
    /// </summary>
    [System.Runtime.InteropServices.DllImport("ipidx", EntryPoint = "ipidx_delete_prefix",
        CallingConvention = System.Runtime.InteropServices.CallingConvention.Cdecl)]
    private static extern long NativeDeletePrefix(byte[] json, nuint len);
}
