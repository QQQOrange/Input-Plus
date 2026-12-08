using System;
using System.Collections.Generic;
using InputPlus.Core.Qbar;
using InputPlus.Core.Qbar.Search;
using InputPlus.Core.Settings;
using InputPlus.Core.Suggestions;

namespace InputPlus.Core.FileDialog;

/// <summary>
/// 一次搜索的产物：条目 + **一句为什么**。
///
/// 为什么不是一个 <c>IReadOnlyList</c>：这个浮层的失败模式几乎全是"空列表"，
/// 而空列表没有原因就没法排障 —— 索引还没打开、索引答了"真没有"、被优先级规则藏了、
/// 被范围过滤掉了，四种情况在界面上长得一模一样。上一版把原因丢在这里，
/// 浮层只能写"没有匹配的结果"，用户看到的就是"这个搜索框根本没接上"。
/// </summary>
/// <param name="Items">可以直接回车的结果（受 limit 与 Scope 约束）。</param>
/// <param name="Note">非空 = 必须让人看见的一句话（索引没就绪 / 搜索出错 / 全被规则藏了）。</param>
/// <param name="IndexPending">true = 索引正在打开或建立，等它就绪后重查一次会有结果。</param>
internal readonly record struct DialogSearchResult(
    IReadOnlyList<DialogSelection> Items, string Note, bool IndexPending)
{
    public static DialogSearchResult Empty(string note, bool pending)
        => new(Array.Empty<DialogSelection>(), note, pending);

    public int Count => Items?.Count ?? 0;
}

/// <summary>
/// 搜索层：把浮层的关键词转成一批 <see cref="DialogSelection"/>。
///
/// 复用 qbar 的文件搜索内核（进程内 tantivy 索引），
/// **不新起进程、不新建索引、不读外部索引文件** —— 只调
/// <see cref="QbarSearchEngine.Run"/> 这一个入口，索引归属与降级由它自己管。
///
/// 空查询时给"最近在此类对话框里选过的项"（Recorder 里已有），
/// 这样用户一唤出浮层就能直接回车。
/// </summary>
internal sealed class DialogSearchProvider
{
    private readonly Func<AppSettings> _settings;
    private QbarQueryContext? _context;

    internal DialogSearchProvider(Func<AppSettings> settings)
    {
        _settings = settings ?? throw new ArgumentNullException(nameof(settings));
    }

    /// <summary>设置变了（换引擎、改过滤规则）就丢掉缓存的上下文，下次查询重建。</summary>
    internal void Invalidate() => _context = null;

    /// <summary>自检用：真正去唤醒索引的次数（证明"只有有人搜的时候才打开"这句话没长毛）。</summary>
    internal int WakeCount { get; private set; }

    /// <summary>
    /// 查一次。返回条数不超过 <paramref name="limit"/>。
    /// 任何异常都降级成空列表：浮层里"没结果"比"整个功能挂掉"好 —— 但要带上原因。
    /// </summary>
    internal DialogSearchResult Search(DialogSearchQuery query, int limit)
    {
        if (limit <= 0) limit = 20;

        try
        {
            if (query.IsEmpty)
                return new DialogSearchResult(EmptyQuery(query.Scope, Math.Min(limit, 20)), "", false);

            var settings = _settings();
            var context = _context ??= QbarSearchEngine.FromSettings(settings);

            /* ── 漏掉的那一步（v1.7.106）─────────────────────────────
             *
             * 索引是**按需打开**的：启动只 `Arm()`（不上膛也不开库，状态是
             * 「索引按需加载」），真正打开要有人调 `Start()`。全仓只有 qbar 主窗口
             * （QbarWindow / QbarProviders.MatchFiles）和设置页会调 —— 浮层这条路没调。
             *
             * 后果不是"慢"，是**恒假**：本进程没人 Start 过，`QbarIndex.Ready` 就一直是
             * false，`QbarTantivyBackend.TryRun` 老老实实返回 false + "索引未就绪"，
             * 查询干净地给出 0 条。用户看到的现象就是"在这条浮层里输入什么都说没有"，
             * 而 qbar 主窗口搜同样的词一切正常 —— 因为那边替他把索引打开了。
             *
             * Start() 幂等、不阻塞（后台打开 + 建/校验），所以放在这里是安全的：
             * 第一次按键把索引叫醒，剩下的交给 <see cref="FileDialogBarService"/> 的那次重查。 */
            QbarIndex.Start();
            WakeCount++;

            /* 多取一些再按 Scope 过滤：只搜文件夹时前 N 条可能全是文件，
             * 取 limit 条会把结果列表白白清空。上限 600 与引擎内部窗口一致。 */
            int window = Math.Clamp(limit * 3, 60, 600);
            QbarSearchOutcome outcome = QbarSearchEngine.Run(context, query.Keyword, window);

            var list = new List<DialogSelection>(Math.Min(window, limit));
            foreach (var hit in outcome.Hits)
            {
                if (query.Scope == DialogScope.Files && hit.IsDir) continue;
                if (query.Scope == DialogScope.Folders && !hit.IsDir) continue;

                string name = string.IsNullOrEmpty(hit.Name) ? hit.Path : hit.Name;
                list.Add(new DialogSelection(hit.Path, hit.IsDir, name));
                if (list.Count >= limit) break;
            }

            if (list.Count > 0) return new DialogSearchResult(list, "", false);

            return Explain(query, outcome);
        }
        catch (Exception ex)
        {
            CoreLog.Warn("[文件对话框] 搜索失败，本次按无结果处理：" + ex.Message);
            return DialogSearchResult.Empty("搜索出错：" + ex.Message, false);
        }
    }

    /// <summary>
    /// 0 条时给一句人话。顺序就是排查顺序：索引没答上来 → 被规则藏了 → 被范围筛掉了 → 真没有。
    /// </summary>
    private static DialogSearchResult Explain(DialogSearchQuery query, QbarSearchOutcome outcome)
    {
        /* ① 索引没答上来。Ready 为假时一律这么说 —— 哪怕 TryRun 自称成功，
         *    它的成功也可能是"沿用了一份空索引"。 */
        if (!QbarIndex.Ready)
        {
            string why = QbarIndex.Problem.Length > 0 ? QbarIndex.Problem : QbarIndex.Status;

            /* 能不能等：原生库缺失 / 显式禁用 / 自检进程这三种，重查一百次也是同一句话，
             * 那就别挂定时器，直接把原因摆出来（含"去哪里看"）。
             * 其余（按需唤醒、正在建立、正在核对快照）都是"再等一下就有"，值得重查。 */
            bool pending = !QbarIndex.CannotStart && QbarIndex.Problem.Length == 0;

            string note = pending
                ? "正在打开文件索引（首次搜索要等它一下），马上重查"
                : "文件索引不可用：" + why + "（设置 → 搜索 →「索引与后端」）";
            return DialogSearchResult.Empty(note, pending);
        }

        /* ② 索引在，但这一次它没答上来（查询报错 / 正文索引被关 / 沿用了一份空索引）。
         *    必须单独说一句 —— 否则 `content:报表` 在正文索引关闭时会被写成"没有这个文件"，
         *    用户会去怀疑自己记错了文件名。 */
        if (string.Equals(outcome.Backend, "off", StringComparison.Ordinal))
        {
            string detail = outcome.BackendDetail.Length > 0 ? "：" + outcome.BackendDetail : "";
            return DialogSearchResult.Empty("索引这次没答上来" + detail, false);
        }

        /* ③ 索引答了有，但全被优先级规则挡住了 —— 静默吞掉是最招骂的行为。 */
        if (outcome.HiddenCount > 0)
        {
            return DialogSearchResult.Empty(
                $"没有匹配的结果（{outcome.HiddenCount} 条被优先级规则隐藏，见 设置 → 搜索 → 优先级）", false);
        }

        /* ④ 索引有命中，但范围把它们全筛掉了：Ctrl+Tab 切一下就有了，得说清楚。 */
        if (outcome.Hits.Count > 0)
        {
            string scope = query.Scope == DialogScope.Folders ? "文件夹" : "文件";
            return DialogSearchResult.Empty(
                $"没有匹配的{scope}（换 Ctrl+Tab 切到{DialogSearchQuery.ScopeLabel(DialogScope.All)}试试）", false);
        }

        /* ⑤ 索引确实没有这个文件。给出下一步，而不是让用户对着空白怀疑自己。 */
        return DialogSearchResult.Empty("没有匹配的结果 · 试试更短的关键词", false);
    }

    /// <summary>
    /// 空查询：先给"在这个对话框里选过的"，不够再用「搜索前建议」的最近文件补。
    /// 用户一打开另存为就能看到一排能直接回车的项，而不是空白列表。
    /// </summary>
    private static IReadOnlyList<DialogSelection> EmptyQuery(DialogScope scope, int limit)
    {
        var list = new List<DialogSelection>(limit);
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        void Add(DialogSelection item)
        {
            if (list.Count >= limit) return;
            if (scope == DialogScope.Files && item.IsFolder) return;
            if (scope == DialogScope.Folders && !item.IsFolder) return;
            if (!seen.Add(item.Path)) return;
            list.Add(item);
        }

        foreach (var item in DialogRecorder.RecentSelections(limit)) Add(item);

        if (list.Count < limit)
        {
            try
            {
                var recent = SuggestionsService.Current?.FirstScreen(Math.Min(limit * 2, 40));
                if (recent != null)
                {
                    foreach (var rec in recent)
                    {
                        if (rec.ItemType == RecItemType.App) continue;
                        Add(new DialogSelection(rec.Path, rec.ItemType == RecItemType.Folder, rec.DisplayName, "suggestions"));
                        if (list.Count >= limit) break;
                    }
                }
            }
            catch (Exception ex)
            {
                CoreLog.Warn("[文件对话框] 用最近文件补空查询失败：" + ex.Message);
            }
        }

        return list;
    }

    /// <summary>只给自检用：确认上下文能按当前设置建起来。</summary>
    internal bool HasContext => _context != null;
}
