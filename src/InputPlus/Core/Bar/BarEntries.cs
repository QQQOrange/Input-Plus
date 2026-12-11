using System;
using System.Collections.Generic;

namespace InputPlus.Core.Bar;

/// <summary>
/// 横条内容的**唯一解析出口**：把 <see cref="BarSettings.Items"/> 里那串"稳定 token"
/// 合成成渲染/执行用的 <see cref="BarEngineItem"/>。
///
/// <h3>为什么 <see cref="BarSettings.Items"/> 仍然是 <c>List&lt;string&gt;</c></h3>
/// 改成 <c>List&lt;BarEntry&gt;</c> + 多态 JsonConverter 会带来两件坏事：
/// ① JSON 形状变了 —— 用户的横条布局会在一次无关保存里被重写
/// （<c>docs/DATA-LOSS-POSTMORTEM-2026-11-17.md</c> 那一课）；
/// ② 12 处消费点必须同时改，中间态一定编译不过。
/// 所以存储层保持"一格内容 = 一个键"，只是给键加了**语法**。
///
/// <h3>token 语法（唯一契约）</h3>
/// <list type="table">
/// <item><term><c>文字识别</c> / <c>百度</c></term><description>内置引擎（<c>bar-engines.json</c> 的 name，或三个动作名）。旧数据 100% 落这一档，行为逐字节不变。</description></item>
/// <item><term><c>|</c></term><description>分隔线（<see cref="BarCatalog.SeparatorName"/> 的既有哨兵）。</description></item>
/// <item><term><c>c:&lt;slug&gt;</c></term><description>自定义引擎，指向 <see cref="BarSettings.CustomEngines"/> 的 <see cref="EngineDef.Id"/>。</description></item>
/// <item><term><c>g:&lt;id&gt;</c></term><description>智能直达，指向 <see cref="BarSettings.GoEntries"/> 的 <see cref="GoEntry.Id"/>。</description></item>
/// <item><term><c>h:&lt;名字&gt;</c></term><description>分组标题：**本次只留语法位，不实现**（见设计 §6）。</description></item>
/// <item><term>其它</term><description>未知 token：<see cref="Resolve"/> 跳过 + 记一次日志，**不抛**，也**不从 <see cref="BarSettings.Items"/> 里删**。</description></item>
/// </list>
///
/// <h3>前缀只能小写</h3>
/// <c>C:</c> 在 Windows 里是盘符，允许大小写混用会让"这是不是路径"永远判不准。
/// 只有 <see cref="Normalize(IEnumerable{string}?)"/> 在**形体确实是 id** 时
/// 才把前缀/主体折成小写（见 <see cref="LowerIdLike"/>），其它一个字都不动。
///
/// <h3>本类独占 c: / g: 的解析权</h3>
/// 其它模块**不许**自己 <c>split</c> 这些前缀 —— 一旦有第二处解析，
/// 两处对"畸形 token"的宽容度必然分叉，症状是"设置页看得见、横条上没有"。
///
/// <h3>P1 待办（本次刻意不做）</h3>
/// 「最近用过」（<see cref="BarSettings.Recent"/>）**仍然只认引擎名**：
/// 自定义引擎与直达条目<b>不会</b>进最近列表。要改成存 id 得同时换掉
/// 「设置页最近使用」那份既有序列表的语义，属于 P1，这次不碰。
/// </summary>
public static class BarEntries
{
    /// <summary>自定义引擎的前缀。<b>小写</b>，见类注释。</summary>
    public const string CustomPrefix = "c:";

    /// <summary>智能直达的前缀。小写。</summary>
    public const string GoPrefix = "g:";

    /// <summary>分组标题的前缀（只留语法位，不实现）。</summary>
    public const string HeaderPrefix = "h:";

    /// <summary>
    /// 结构 token 的判定：<c>|</c>、<c>c:</c>、<c>g:</c>。
    ///
    /// <para>
    /// <b>用途只有一个</b>：<see cref="BarCatalog.MergeKeepingSeparators"/> 的"不许丢"名单。
    /// 设置页保存走的是"遍历引擎目录、按勾选筛"，而 <c>c:</c>/<c>g:</c>/<c>|</c>
    /// 三者<b>都不在那份目录里</b> —— 不保护的话，用户改一次透明度，
    /// 自定义引擎和直达条目就会集体消失，而且日志里一个字都没有。
    /// </para>
    ///
    /// <para>
    /// <c>h:</c> **不算**结构 token：它本次没有实现，用户不可能写出合法的一条，
    /// 把它列进来反而会让一段没人认识的字面量永远粘在横条上。
    /// </para>
    /// </summary>
    public static bool IsStructural(string? token)
    {
        string t = (token ?? "").Trim();
        if (t.Length == 0) return false;
        if (string.Equals(t, BarCatalog.SeparatorName, StringComparison.Ordinal)) return true;
        return t.StartsWith(CustomPrefix, StringComparison.Ordinal)
               || t.StartsWith(GoPrefix, StringComparison.Ordinal);
    }

    /// <summary>
    /// 清洗一串 token：<b>只做形状上的规整</b>，不判断"能不能解析"。
    ///
    /// 规则：丢 null、<c>Trim()</c>、丢空串、把"形体确实是 id"的前缀折成小写
    /// （<see cref="LowerIdLike"/>）。**不去重**、**不删未知 token**、顺序原样。
    ///
    /// <para>
    /// 为什么不去重：<c>["百度","百度","必应"]</c> 是<b>合法布局</b>（用户就想要两个百度，
    /// 分属两组），去重会让他的横条少一格 —— 那是丢数据，不是修 bug。
    /// <see cref="Resolve"/> 会老老实实产出两个条目。
    /// </para>
    ///
    /// <para>
    /// 为什么不删未知 token：它可能只是"用户复制了一份还没带表的配置"，
    /// 表恢复之后它能复活；删掉就再也回不来了。<see cref="Resolve"/> 跳过即可。
    /// </para>
    /// </summary>
    public static List<string> Normalize(IEnumerable<string>? tokens)
    {
        var result = new List<string>();
        if (tokens == null) return result;

        foreach (string? token in tokens)
        {
            if (token == null) continue;
            string trimmed = token.Trim();
            if (trimmed.Length == 0) continue;
            result.Add(LowerIdLike(trimmed));
        }
        return result;
    }

    /// <summary>
    /// 迁移 + 清洗整个 <see cref="BarSettings"/> 分区。<b>幂等</b>、不抛、不读盘、
    /// 不依赖 <see cref="BarCatalog"/> 是否加载成功。
    ///
    /// 由 <see cref="BarSettings.EnsureDefaults"/> 的**最后一行**调用。
    ///
    /// <para>
    /// 对旧配置（<see cref="BarSettings.Items"/> 全是引擎名）这是一次<b>恒等映射</b>
    /// + 打一个版本戳：元素数、顺序、<c>|</c> 的位置都不变。老用户横条观感不变
    /// 不是"我们努力让它不变"，而是"这段代码不动它"。
    /// </para>
    ///
    /// <para>
    /// 它**不**给空列表灌默认值 —— 那是 <see cref="BarSettings.EnsureDefaults"/>
    /// 既有的行为，两边都灌会灌出两份。
    /// </para>
    /// </summary>
    public static void Normalize(BarSettings? bar)
    {
        if (bar == null) return;

        /* ① token 列表：只规整形状（见 Normalize(IEnumerable) 的注释）。 */
        bar.Items = Normalize(bar.Items);

        /* ② 三张表的 null 兜底。手改 json 写成 "CustomEngines": null 是可能的，
         *    而字段初始化器在反序列化时**不生效**（属性被显式赋 null）。 */
        bar.CustomEngines ??= new List<EngineDef>();
        bar.GoEntries ??= new List<GoEntry>();
        bar.EntryPeers ??= new Dictionary<string, List<string>>(StringComparer.Ordinal);

        CleanEngines(bar);
        CleanGoEntries(bar);
        CleanPeers(bar);

        /* ③ 版本戳：0/缺失 = 未迁移。它**不抬** AppSettings.SchemaVersion ——
         *    那一个是"旧 exe 能不能安全回写"的总开关，为一个分区抬它会让用户
         *    回滚版本时整份配置变成只读（BarSettings.TriggerModeMigrated 的既有结论）。 */
        bar.EntriesVersion = 1;
    }

    /// <summary>
    /// 单个 token → 可渲染条目。查不到返回 <c>null</c> 并**记一次日志**（同一条只记一次，
    /// 免得每次弹横条都刷一行）。
    /// </summary>
    /// <param name="token">一个 token（<see cref="Normalize(BarSettings?)"/> 之后的形态最好，但畸形也能吃）。</param>
    /// <param name="bar">当前横条配置（取 <see cref="BarSettings.CustomEngines"/> / <see cref="BarSettings.GoEntries"/>）。</param>
    /// <param name="builtin">
    /// 内置引擎表。传 <c>null</c> 时退回 <see cref="BarCatalog.Find"/>（含三个动作与分隔线）。
    /// 自检传一份小表进来，就能在不依赖 777 条数据的前提下钉住解析规则。
    /// </param>
    public static BarEngineItem? ResolveOne(string? token, BarSettings? bar,
                                            IReadOnlyList<BarEngineItem>? builtin)
    {
        string t = (token ?? "").Trim();
        if (t.Length == 0) return null;

        /* 分隔线排最前：它的名字是单个 `|`，不可能与任何引擎重名，
         * 而且它**必须在**内置表加载失败时也能解析 —— 用户摆好的分组线
         * 不该被一个数据文件的问题连坐（BarCatalog.Find 里同一条理由）。 */
        if (BarCatalog.IsSeparatorName(t)) return BarCatalog.Separator;

        if (!IsStructural(t))
        {
            BarEngineItem? hit = FindBuiltin(t, builtin);
            if (hit != null) return WithPeers(hit, bar);
            WarnOnce(t, "内置引擎表里没有这一条");
            return null;
        }

        if (t.StartsWith(CustomPrefix, StringComparison.Ordinal))
        {
            EngineDef? def = FindEngine(bar, t);
            if (def == null)
            {
                WarnOnce(t, "CustomEngines 里没有这个 id（token 留在 Items 里，表恢复后可复活）");
                return null;
            }
            return FromEngine(def, bar);
        }

        if (t.StartsWith(GoPrefix, StringComparison.Ordinal))
        {
            GoEntry? go = FindGo(bar, t);
            if (go == null)
            {
                WarnOnce(t, "GoEntries 里没有这个 id（token 留在 Items 里，表恢复后可复活）");
                return null;
            }
            return FromGo(go, bar);
        }

        /* 只剩 h:（本次未实现）。记一行说明，不抛。 */
        WarnOnce(t, "分组标题 h: 本次未实现");
        return null;
    }

    /// <summary>
    /// 整条列表 → 渲染用条目。<b>保持顺序、不去重</b>，未知/悬空 token 跳过并记日志，绝不抛。
    ///
    /// 与 <see cref="BarCatalog.Resolve"/> 的关系：那条是"只认引擎名"的旧出口，
    /// 本次不解散它（12 处消费点里的旧路径行为逐字节不变）；
    /// 新增功能的调用点走这一条。
    /// </summary>
    public static List<BarEngineItem> Resolve(IEnumerable<string>? tokens, BarSettings? bar)
    {
        return Resolve(tokens, bar, null);
    }

    /// <summary>
    /// 同 <see cref="Resolve(IEnumerable{string}?, BarSettings?)"/>，但可以指定内置表（自检用）。
    /// </summary>
    public static List<BarEngineItem> Resolve(IEnumerable<string>? tokens, BarSettings? bar,
                                              IReadOnlyList<BarEngineItem>? builtin)
    {
        var result = new List<BarEngineItem>();
        if (tokens == null) return result;

        foreach (string? token in tokens)
        {
            BarEngineItem? item = ResolveOne(token, bar, builtin);
            if (item != null) result.Add(item);
        }
        return result;
    }

    /// <summary>
    /// 从 <see cref="BarSettings.Items"/> 直接解析（绝大多数调用点要这一条）。
    /// </summary>
    public static List<BarEngineItem> ResolveFromSettings(BarSettings? bar, bool includeRecent = false)
    {
        if (bar == null) return new List<BarEngineItem>();

        /* includeRecent：把「最近用过」也接到横条最前面。它只认**引擎名**
         * （见类注释里的 P1 待办），所以这里仍然走旧的 BarCatalog.Resolve，
         * 自定义引擎/直达条目不会出现在最近列表里。 */
        var items = new List<BarEngineItem>();
        if (includeRecent && bar.Recent != null)
        {
            foreach (string name in bar.Recent)
            {
                if (string.IsNullOrWhiteSpace(name)) continue;
                BarEngineItem? hit = BarCatalog.Find(name);
                if (hit != null && !BarCatalog.IsSeparator(hit)) items.Add(hit);
            }
        }
        items.AddRange(Resolve(bar.Items, bar));
        return items;
    }

    /// <summary>按 id 找自定义引擎；找不到返回 <c>null</c>（不抛）。</summary>
    public static EngineDef? FindEngine(BarSettings? bar, string? id)
    {
        string key = (id ?? "").Trim();
        if (key.Length == 0 || bar?.CustomEngines == null) return null;

        foreach (EngineDef def in bar.CustomEngines)
        {
            if (def == null) continue;
            if (string.Equals(def.Id, key, StringComparison.Ordinal)) return def;
        }
        return null;
    }

    /// <summary>按 id 找直达条目；找不到返回 <c>null</c>（不抛）。</summary>
    public static GoEntry? FindGo(BarSettings? bar, string? id)
    {
        string key = (id ?? "").Trim();
        if (key.Length == 0 || bar?.GoEntries == null) return null;

        foreach (GoEntry go in bar.GoEntries)
        {
            if (go == null) continue;
            if (string.Equals(go.Id, key, StringComparison.Ordinal)) return go;
        }
        return null;
    }

    /// <summary>
    /// 这一格的按格多模型（OCR peers）。<b>空表 = 用全局</b> <c>QaSettings.OcrPeers</c> ——
    /// "空 = 用全局"由**键不存在**表达，不靠空列表（否则"我特意清空"和"我从没设过"
    /// 会长得一样，设置页没法区分）。
    /// </summary>
    public static List<string> PeersFor(BarSettings? bar, string? id)
    {
        var result = new List<string>();
        if (bar?.EntryPeers == null || string.IsNullOrEmpty(id)) return result;

        if (!bar.EntryPeers.TryGetValue(id!, out List<string>? peers) || peers == null) return result;
        foreach (string peer in peers)
        {
            if (string.IsNullOrWhiteSpace(peer)) continue;
            result.Add(peer.Trim());
        }
        return result;
    }

    /// <summary>
    /// 设置某一格的 peers（<b>空 / null = 删掉这个键</b>，回到"用全局"）。
    ///
    /// 为什么"清空"必须落成"删键"而不是留一个空列表：T01 定的语义是
    /// **键不存在 = 用全局**，空列表在数据里还能被解析成"这一格一家都不要"，
    /// 那是一种没有任何界面对应的死状态。所以写入这一侧就把这条规矩钉死，
    /// 免得每个调用点各判一次（漏一个就会在配置里留一堆 `"key": []`）。
    /// </summary>
    /// <returns>真的改了配置返回 true（调用方据此决定要不要落盘）。</returns>
    public static bool SetPeers(BarSettings? bar, string? key, IReadOnlyList<string>? peers)
    {
        if (bar == null) return false;
        bar.EntryPeers ??= new Dictionary<string, List<string>>(StringComparer.Ordinal);

        string k = (key ?? "").Trim();
        if (k.Length == 0) return false;

        var clean = new List<string>();
        if (peers != null)
        {
            foreach (string? peer in peers)
            {
                if (string.IsNullOrWhiteSpace(peer)) continue;
                string id = peer.Trim();
                /* 去重（忽略大小写）：同一个引擎勾两次只该跑一次，
                 * 而结果窗是按 id 建状态条的 —— 两条同 id 会画出一格覆盖一格。 */
                if (clean.Exists(x => string.Equals(x, id, StringComparison.OrdinalIgnoreCase))) continue;
                clean.Add(id);
            }
        }

        if (clean.Count == 0) return bar.EntryPeers.Remove(k);

        if (bar.EntryPeers.TryGetValue(k, out List<string>? old) && old != null && SamePeers(old, clean))
        {
            return false;   // 没变：不制造一次无意义的落盘
        }

        bar.EntryPeers[k] = clean;
        return true;
    }

    private static bool SamePeers(List<string> a, List<string> b)
    {
        if (a.Count != b.Count) return false;
        for (int i = 0; i < a.Count; i++)
        {
            if (!string.Equals(a[i], b[i], StringComparison.Ordinal)) return false;
        }
        return true;
    }

    /// <summary>
    /// 给内置条目挂上"这一格的 OCR 多模型"（<see cref="BarSettings.EntryPeers"/> 按
    /// <see cref="BarEngineItem.Key"/> 取，内置条目 Key == Name）。
    ///
    /// <para>
    /// 为什么必须复制一份而不是直接在内置条目上写 <c>Peers</c>：内置表是**共享单例**
    /// （<see cref="BarCatalog.Everything"/> 里的那批对象），在它身上写会让"这一格"
    /// 的选择泄漏到所有同名格，而且配置改回去之后**不会**还原（对象还在内存里）。
    /// </para>
    ///
    /// <para>
    /// 没配 peers 时**原样返回同一个实例**：780 条绝大多数都没配，
    /// 每次弹横条都多分配 780 个对象不值。
    /// </para>
    /// </summary>
    private static BarEngineItem WithPeers(BarEngineItem item, BarSettings? bar)
    {
        List<string> peers = PeersFor(bar, item.Key);
        if (peers.Count == 0) return item;

        BarEngineItem copy = new()
        {
            Name = item.Name,
            Url = item.Url,
            Kind = item.Kind,
            IconFile = item.IconFile,
            Inset = item.Inset,
            Category = item.Category,
            RawIconUrl = item.RawIconUrl,
            Hotkey = item.Hotkey,
            Alias = new List<string>(item.Alias),
            Id = item.Id,
            Source = item.Source,
            AppPath = item.AppPath,
            Go = item.Go,
            Peers = peers,
        };
        return copy;
    }

    /// <summary>
    /// 「清单里能出现什么」的**唯一来源**：内置目录（<see cref="BarCatalog.Everything"/>，
    /// 顺序照旧）+ 自建引擎 + 智能直达。
    ///
    /// <para>
    /// 为什么要这条：设置页那张勾选清单原来是"只遍历目录"，而自建引擎/直达条目
    /// **都不在目录里**。症状有两个，都很难自查：
    /// ① 勾选框根本不出现 → 用户以为自己没建成功；
    /// ② 出现了但勾不上/取消不掉 → 因为勾选状态按 <c>item.Name</c> 记，而它们在
    ///    <see cref="BarSettings.Items"/> 里是 <c>c:xxx</c> / <c>g:xxx</c>。
    /// </para>
    ///
    /// <para>
    /// 顺序：内置保持目录顺序（用户熟悉的那个顺序），自建与直达排在**后面**
    /// （它们是用户自己加的，接在末尾比插进 27 个分类中间好找）。
    /// <see cref="BarEngineItem.Source"/> 在这里被标对：内置留空、自建 <c>custom</c>、
    /// 直达 <c>go</c>（前两者由 <see cref="FromEngine"/> / <see cref="FromGo"/> 保证）。
    /// </para>
    /// </summary>
    /// <param name="bar">当前横条配置；null = 只有内置目录（自检/无配置时）。</param>
    public static List<BarEngineItem> VisibleEngines(BarSettings? bar)
    {
        var result = new List<BarEngineItem>(BarCatalog.Everything.Count + 8);

        foreach (BarEngineItem item in BarCatalog.Everything)
        {
            /* 已经挂在这一格上的 peers 也要带上：清单里那一行既用来勾选，
             * 也可能被图标编辑器之类的地方拿去渲染（见 WithPeers 的注释）。 */
            result.Add(WithPeers(item, bar));
        }

        if (bar?.CustomEngines != null)
        {
            foreach (EngineDef def in bar.CustomEngines)
            {
                if (def == null) continue;
                if ((def.Id ?? "").Trim().Length == 0) continue;   // 无 id 的脏数据跳过：它没有 token
                result.Add(FromEngine(def, bar));
            }
        }

        if (bar?.GoEntries != null)
        {
            foreach (GoEntry go in bar.GoEntries)
            {
                if (go == null) continue;
                if ((go.Id ?? "").Trim().Length == 0) continue;
                result.Add(FromGo(go, bar));
            }
        }

        return result;
    }

    /// <summary>
    /// 这条 token 指向的条目**定义还在不在**（自建引擎 / 直达条目）。
    ///
    /// 用途只有一个：<see cref="BarCatalog.MergeKeepingSeparators"/> 判"该不该补回来"。
    /// <list type="bullet">
    ///   <item>返回 <c>true</c>（定义还在、用户却没勾）→ 这是**取消勾选**，不许补回来；</item>
    ///   <item>返回 <c>false</c>（定义没了）→ token 是**悬空**的，仍然补回来 ——
    ///         这是 T01 定下的"表恢复后可复活"（手改 json 删掉定义、之后又加回去，
    ///         用户摆好的格子不该在这中间被悄悄清掉）。</item>
    /// </list>
    /// 分隔线与内置名字一律 <c>false</c>（它们的"定义"不在这两张表里，
    /// 而分隔线必须永远保住 —— 见 <see cref="IsStructural"/>）。
    /// </summary>
    public static bool IsDefined(BarSettings? bar, string? token)
    {
        string t = (token ?? "").Trim();
        if (t.Length == 0 || bar == null) return false;
        if (t.StartsWith(CustomPrefix, StringComparison.Ordinal)) return FindEngine(bar, t) != null;
        if (t.StartsWith(GoPrefix, StringComparison.Ordinal)) return FindGo(bar, t) != null;
        return false;
    }

    /// <summary>
    /// 这条 token 的来源：<c>builtin</c> / <c>custom</c> / <c>go</c> / <c>sep</c> / <c>""</c>（未知）。
    ///
    /// 只按**语法**判断，不查表 —— 用来给日志/设置页分类，判"能不能用"要走
    /// <see cref="ResolveOne"/>。做成纯语法判定是为了让它在表还没加载时也有答案。
    /// </summary>
    public static string SourceOf(string? token)
    {
        string t = (token ?? "").Trim();
        if (t.Length == 0) return "";
        if (string.Equals(t, BarCatalog.SeparatorName, StringComparison.Ordinal)) return "sep";
        if (t.StartsWith(CustomPrefix, StringComparison.Ordinal)) return "custom";
        if (t.StartsWith(GoPrefix, StringComparison.Ordinal)) return "go";
        return "builtin";
    }

    /// <summary>
    /// 一个已解析条目对应的**token**（写回 <see cref="BarSettings.Items"/> 用）。
    ///
    /// 规则只有一条：有 <see cref="BarEngineItem.Id"/> 用 Id（<c>c:</c> / <c>g:</c>），
    /// 否则用 <see cref="BarEngineItem.Name"/>（内置引擎、动作、分隔线 <c>|</c>）。
    /// 也就是 <see cref="BarEngineItem.Key"/> —— 这不是巧合：Key 本来就是
    /// "这一格在配置里的身份"，而 token 是它的存储形态。
    ///
    /// 为什么必须有这一条：横条拖动排序原来是拿 <see cref="BarEngineItem.Name"/> 拼列表
    /// 再写回 <c>Items</c> 的。自定义引擎与直达条目的 Name **不是**它们存下去的形态，
    /// 于是"拖一下顺序"会把 <c>c:xxx</c> 变成中文名 —— 下一次解析就找不到那条引擎，
    /// 表现为"拖完顺序，自建引擎变灰/消失"，和 T01 修的「改一次透明度集体消失」是同类。
    ///
    /// 重名不是问题：<see cref="BarEngineItem.Key"/> 只用来**按位置**重建同一串 token
    /// （拖动只改顺序、不改内容），两个同名的内置条目互换位置本来就等于没变。
    /// </summary>
    public static string TokenOf(BarEngineItem? item)
    {
        if (item == null) return "";
        if (!string.IsNullOrEmpty(item.Id)) return item.Id;
        return item.Name ?? "";
    }

    /// <summary>
    /// 给新建的自定义引擎生成一个稳定 id（<c>c:&lt;slug&gt;</c>，全仓唯一）。
    ///
    /// 重名不是问题（唯一性由 id 保证），所以 slug 相同就加 <c>-2</c> / <c>-3</c>。
    /// 中文名 slug 会变成空，此时退回一个固定字母 <c>e</c>（engine），再加序号 ——
    /// **不**用随机数：同一个名字在同一个配置里必须每次算出一致的候选，
    /// 否则"删了重建"会得到一条和旧 token 对不上的 id。
    /// </summary>
    public static string NewId(BarSettings? bar, string? name)
    {
        string slug = Slug(name);
        if (slug.Length == 0) slug = "e";

        string baseId = CustomPrefix + slug;
        var used = new HashSet<string>(StringComparer.Ordinal);
        if (bar?.CustomEngines != null)
        {
            foreach (EngineDef def in bar.CustomEngines)
            {
                if (def == null) continue;
                string id = (def.Id ?? "").Trim();
                if (id.Length > 0) used.Add(id);
            }
        }

        if (!used.Contains(baseId)) return baseId;
        for (int n = 2; n < 10000; n++)
        {
            string candidate = baseId + "-" + n.ToString(System.Globalization.CultureInfo.InvariantCulture);
            if (!used.Contains(candidate)) return candidate;
        }
        return baseId + "-" + StableHex(baseId);
    }

    /// <summary>
    /// 给新建的直达条目生成一个稳定 id（<c>g:&lt;8 位十六进制&gt;</c>，全仓唯一）。
    ///
    /// 与 <see cref="NewId"/> 分开：引擎 id 要可读（用户在 json 里认得出"这条是百度地图"），
    /// 直达 id 只需要唯一（用户永远看不到它）。T04 的新建流程直接调这一条，
    /// **不要**另发明一套编码。
    /// </summary>
    public static string NewGoId(BarSettings? bar)
    {
        var used = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (bar?.GoEntries != null)
        {
            foreach (GoEntry go in bar.GoEntries)
            {
                if (go == null) continue;
                string id = (go.Id ?? "").Trim();
                if (id.Length > 0) used.Add(id);
            }
        }

        for (int attempt = 0; attempt < 64; attempt++)
        {
            string id = GoPrefix + Guid.NewGuid().ToString("N").Substring(0, 8);
            if (!used.Contains(id)) return id;
        }
        /* 64 次都撞上的概率是天文数字，但兜底不能是"返回一个可能重复的" ——
         * 撞了 id 会让两格内容指向同一条，那种症状极难查。 */
        return GoPrefix + Guid.NewGuid().ToString("N").Substring(0, 16);
    }

    // ── 合成：把强类型定义变成渲染/执行用的条目 ──

    /// <summary>
    /// 把一条 <see cref="EngineDef"/> 合成 <see cref="BarEngineItem"/>。
    ///
    /// <b>不会失败</b>：Url 缺 <c>%s</c> 之类的问题不在这里拦 —— 与
    /// <see cref="BarEngineItem.CanRun"/> 的口径一致（"灰着但可见"，不静默改用户数据）。
    /// </summary>
    private static BarEngineItem FromEngine(EngineDef def, BarSettings? bar)
    {
        string kind = EngineDef.NormalizeKind(def.Kind);

        return new BarEngineItem
        {
            /* Name 必非空：CleanEngines 保证过；这里再兜一次是因为本方法也可能
             * 被"反序列化后还没 EnsureDefaults"的配置调到。 */
            Name = def.Name.Length > 0 ? def.Name : def.Id,
            Kind = kind,
            Url = string.Equals(kind, "hotkey", StringComparison.Ordinal) ? "" : def.Url,
            IconFile = def.IconFile,
            Inset = double.IsNaN(def.Inset) || double.IsInfinity(def.Inset)
                ? 1.0
                : Math.Clamp(def.Inset, BarIcons.MinInset, 1.0),
            Category = def.Category.Length > 0 ? def.Category : "自定义",
            Hotkey = string.Equals(kind, "hotkey", StringComparison.Ordinal) ? def.Keys : "",
            AppPath = string.Equals(kind, "hotkey", StringComparison.Ordinal) ? def.Path : "",
            Id = def.Id,
            Source = "custom",
            Peers = PeersFor(bar, def.Id),
        };
    }

    /// <summary>
    /// 把一条 <see cref="GoEntry"/> 合成 <see cref="BarEngineItem"/>（<c>Kind = "goto"</c>）。
    ///
    /// <c>Url</c> 只在 <c>type=url</c> 时填：那是执行侧"万一 goto 分支没接上"的天然退路
    /// （<see cref="BarExecutor"/> 的 open 分支能直接打开它），而 app/file 的 Target
    /// 绝不能塞进 Url —— 那会把一个路径当网址打开。
    /// </summary>
    private static BarEngineItem FromGo(GoEntry go, BarSettings? bar)
    {
        string name = go.Name.Length > 0 ? go.Name : GoEntry.FallbackName(go.Type, go.Target);

        return new BarEngineItem
        {
            Name = name,
            Kind = "goto",
            Url = string.Equals(go.Type, "url", StringComparison.Ordinal) ? go.Target : "",
            IconFile = go.IconFile,
            Category = "直达",
            Id = go.Id,
            Source = "go",
            Go = go,
            Peers = PeersFor(bar, go.Id),
        };
    }

    // ── 内置表查找 ──

    private static BarEngineItem? FindBuiltin(string token, IReadOnlyList<BarEngineItem>? builtin)
    {
        if (builtin == null)
        {
            /* 没给表 → 走既有目录（含三个动作、分隔线、777 条）。 */
            return BarCatalog.Find(token);
        }

        foreach (BarEngineItem item in builtin)
        {
            if (item == null) continue;
            /* 同名取**第一个**：777 条目录里确实有重名（不同分类下的"首页"变体），
             * 与 BarCatalog 的 byName.TryAdd 同一口径。 */
            if (string.Equals(item.Name, token, StringComparison.Ordinal)) return item;
        }
        return null;
    }

    // ── 清洗三张表 ──

    private static void CleanEngines(BarSettings bar)
    {
        var clean = new List<EngineDef>(bar.CustomEngines.Count);
        var seen = new HashSet<string>(StringComparer.Ordinal);

        foreach (EngineDef? raw in bar.CustomEngines)
        {
            if (raw == null) continue;

            /* Id 是 Items 的唯一引用点：空 id 的条目永远不可能被用到，
             * 留着只会在设置页长出一行删不掉的死条目。 */
            raw.Id = NormalizeEngineId(raw.Id);
            if (raw.Id.Length == 0) continue;

            /* 重复 id 只留**第一个** —— 与 Items"不去重"是两件事：
             * 两个条目抢同一个 id，"这一格指向谁"就没有唯一答案。 */
            if (!seen.Add(raw.Id)) continue;

            raw.Name = (raw.Name ?? "").Trim();
            if (raw.Name.Length == 0) raw.Name = raw.Id;

            raw.Kind = EngineDef.NormalizeKind(raw.Kind);
            raw.Url = (raw.Url ?? "").Trim();
            raw.Keys = (raw.Keys ?? "").Trim();
            raw.Path = (raw.Path ?? "").Trim();
            raw.IconFile = (raw.IconFile ?? "").Trim();

            /* 内缩：夹而不是丢（用户可能只是拖滑块时被手改坏了，
             * 留一个能用的值比整条消失好）。 */
            raw.Inset = double.IsNaN(raw.Inset) || double.IsInfinity(raw.Inset)
                ? 1.0
                : Math.Clamp(raw.Inset, BarIcons.MinInset, 1.0);

            raw.Category = (raw.Category ?? "").Trim();
            if (raw.Category.Length == 0) raw.Category = "自定义";

            raw.Alias = CleanList(raw.Alias);

            raw.Source = string.Equals(raw.Source, "builtin", StringComparison.Ordinal) ? "builtin" : "custom";

            clean.Add(raw);
        }

        bar.CustomEngines = clean;
    }

    private static void CleanGoEntries(BarSettings bar)
    {
        var clean = new List<GoEntry>(bar.GoEntries.Count);
        var seen = new HashSet<string>(StringComparer.Ordinal);

        foreach (GoEntry? raw in bar.GoEntries)
        {
            if (raw == null) continue;

            raw.Id = NormalizeGoId(raw.Id);
            if (raw.Id.Length == 0) continue;
            if (!seen.Add(raw.Id)) continue;

            raw.Type = GoEntry.NormalizeType(raw.Type);
            raw.Target = (raw.Target ?? "").Trim();
            /* Target 空的直达条目点了什么都做不了 —— 留着就是"点了没反应且无日志"。
             * 这是本次唯一主动丢条目的一处（引擎/直达表，不是 Items）。 */
            if (raw.Target.Length == 0) continue;

            raw.Name = (raw.Name ?? "").Trim();
            if (raw.Name.Length == 0) raw.Name = GoEntry.FallbackName(raw.Type, raw.Target);
            if (raw.Name.Length == 0) continue;

            raw.Note = (raw.Note ?? "").Trim();
            raw.IconFile = (raw.IconFile ?? "").Trim();
            raw.Keywords = (raw.Keywords ?? "").Trim();
            raw.Probe = GoEntry.NormalizeProbe((raw.Probe ?? "").Trim());

            clean.Add(raw);
        }

        bar.GoEntries = clean;
    }

    private static void CleanPeers(BarSettings bar)
    {
        /* 清理游离键（"每删一格就积一条"的无限增长）。
         *
         * ⚠ 设计文档 N8 的字面写法是"键不在当前 Items 里 → 丢"。这里**刻意放宽**
         * 到"Items ∪ 每应用规则 ∪ 每个网格页"：只按 Items 剪的话，
         * 一个只在网格页/只在某应用横条上出现的条目，它的 peers 会在一次保存里
         * 被静默清空 —— 那正是本仓最敏感的那类数据丢失。
         * 放宽是 Safe 的：它只决定"保留哪些键"，不决定"读到哪些键"。 */
        var referenced = new HashSet<string>(StringComparer.Ordinal);
        if (bar.Items != null) foreach (string token in bar.Items) if (!string.IsNullOrWhiteSpace(token)) referenced.Add(token.Trim());
        if (bar.PerApp != null)
        {
            foreach (BarAppRule rule in bar.PerApp)
            {
                if (rule?.Items == null) continue;
                foreach (string token in rule.Items) if (!string.IsNullOrWhiteSpace(token)) referenced.Add(token.Trim());
            }
        }
        if (bar.GridPages != null)
        {
            foreach (GridPage page in bar.GridPages)
            {
                if (page?.Items == null) continue;
                foreach (string token in page.Items) if (!string.IsNullOrWhiteSpace(token)) referenced.Add(token.Trim());
            }
        }

        var clean = new Dictionary<string, List<string>>(StringComparer.Ordinal);
        foreach (KeyValuePair<string, List<string>> kv in bar.EntryPeers)
        {
            string key = (kv.Key ?? "").Trim();
            if (key.Length == 0 || !referenced.Contains(key)) continue;

            List<string> peers = CleanList(kv.Value);
            /* 空值 = "用全局"，由**键不存在**表达（见 PeersFor 的注释）。 */
            if (peers.Count == 0) continue;

            clean[key] = peers;
        }

        bar.EntryPeers = clean;
    }

    /// <summary>去空 / Trim / 忽略大小写去重（顺序保留第一次出现）。</summary>
    private static List<string> CleanList(List<string>? values)
    {
        var result = new List<string>();
        if (values == null) return result;

        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (string? value in values)
        {
            if (string.IsNullOrWhiteSpace(value)) continue;
            string trimmed = value.Trim();
            if (!seen.Add(trimmed)) continue;
            result.Add(trimmed);
        }
        return result;
    }

    // ── id 规整 ──

    /// <summary>引擎 id 规整成 <c>c:&lt;slug&gt;</c>。全空返回空串（调用方据此丢条目）。</summary>
    private static string NormalizeEngineId(string? id)
    {
        string body = StripIdPrefix((id ?? "").Trim());
        if (body.Length == 0) return "";

        string slug = Slug(body);
        /* slug 为空说明主体全是中文等非 ASCII 字符。这里**不丢条目**，
         * 退到一个由原文算出的固定 hex：id 必须跨进程稳定（"表恢复后 token 复活"
         * 全靠它），随机值会让同一个配置每次启动算出不同的 id。 */
        if (slug.Length == 0) slug = "x" + StableHex(body);
        return CustomPrefix + slug;
    }

    /// <summary>直达 id 规整成 <c>g:&lt;slug&gt;</c>。全空返回空串。</summary>
    private static string NormalizeGoId(string? id)
    {
        string body = StripIdPrefix((id ?? "").Trim());
        if (body.Length == 0) return "";

        string slug = Slug(body);
        if (slug.Length == 0) slug = StableHex(body);
        return GoPrefix + slug;
    }

    private static string StripIdPrefix(string id)
    {
        if (id.StartsWith(CustomPrefix, StringComparison.Ordinal) ||
            id.StartsWith(GoPrefix, StringComparison.Ordinal))
        {
            return id.Substring(2).Trim();
        }
        return id;
    }

    /// <summary>
    /// 名字 → 只含 <c>[a-z0-9-]</c> 的 slug。非法字符折叠成一个 <c>-</c>，
    /// 首尾的 <c>-</c> 去掉。全非法时返回空串（调用方决定兜底）。
    /// </summary>
    private static string Slug(string? name)
    {
        string source = (name ?? "").Trim();
        if (source.Length == 0) return "";

        var sb = new System.Text.StringBuilder(source.Length);
        bool lastDash = true;   // 开头不许出 '-'
        foreach (char raw in source)
        {
            char c = char.ToLowerInvariant(raw);
            bool ok = (c >= 'a' && c <= 'z') || (c >= '0' && c <= '9');
            if (ok)
            {
                sb.Append(c);
                lastDash = false;
            }
            else if (!lastDash)
            {
                sb.Append('-');
                lastDash = true;
            }
        }

        string slug = sb.ToString();
        return slug.Trim('-');
    }

    /// <summary>跨进程稳定的 8 位 hex（FNV-1a）。只用来给"没法 slug"的 id 兜底。</summary>
    private static string StableHex(string? text)
    {
        string source = text ?? "";
        uint hash = 2166136261;
        foreach (char c in source)
        {
            hash ^= c;
            hash *= 16777619;
        }
        return hash.ToString("x8", System.Globalization.CultureInfo.InvariantCulture);
    }

    /// <summary>
    /// 前缀折小写，但**只在形体确实是 id 时**。
    ///
    /// <para>
    /// 为什么不能无条件小写：<c>C:\Windows\System32</c> 这种 token 一旦被折成
    /// <c>c:\Windows\System32</c>，未来任何"猜一下这是不是路径"的代码都会误判。
    /// 判据是"<c>c:</c> / <c>g:</c> 后面全是 <c>[A-Za-z0-9-]</c>" —— 带冒号反斜杠的
    /// 盘符路径天然不满足，于是它一个字都不动。
    /// </para>
    /// </summary>
    private static string LowerIdLike(string token)
    {
        if (token.Length < 3 || token[1] != ':') return token;

        char head = token[0];
        if (head != 'c' && head != 'C' && head != 'g' && head != 'G') return token;

        string body = token.Substring(2);
        for (int i = 0; i < body.Length; i++)
        {
            char c = body[i];
            bool ok = (c >= 'a' && c <= 'z') || (c >= 'A' && c <= 'Z')
                      || (c >= '0' && c <= '9') || c == '-';
            if (!ok) return token;   // 形体不像 id → 原样返回
        }

        return char.ToLowerInvariant(head) + ":" + body.ToLowerInvariant();
    }

    // ── 日志节流 ──

    private static readonly object WarnGate = new();
    private static readonly HashSet<string> WarnedTokens = new(StringComparer.Ordinal);

    /// <summary>
    /// 一条未知 token 只记**一次**日志。
    ///
    /// 为什么需要节流：<see cref="Resolve"/> 在每次弹横条时都会跑一遍，
    /// 一条手改坏了的 token 会变成"每弹一次刷一行" —— 日志被它填满之后，
    /// 真正有用的那几行就找不着了（本仓的日志上限是按行数截的）。
    /// 同一进程内只留第一行，并注明这是节流后的唯一一条。
    /// </summary>
    private static void WarnOnce(string token, string reason)
    {
        lock (WarnGate)
        {
            if (!WarnedTokens.Add(token)) return;
        }
        CoreLog.Warn($"横条条目解析跳过：{token} —— {reason}");
    }
}
