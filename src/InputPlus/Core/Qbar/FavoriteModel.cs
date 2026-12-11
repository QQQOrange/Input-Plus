using System;
using System.Collections.Generic;
using System.Linq;
using InputPlus.Core.Settings;

namespace InputPlus.Core.Qbar;

/// <summary>
/// 一条收藏是"什么东西"（T05）。存在 <see cref="QEntry.Kind"/> 里，值就是这三个串。
///
/// <para>
/// 为什么存字符串而不是 <c>enum</c>：这个字段会跟着 settings.json 走，
/// 手改过的配置、跨版本的备份里都可能出现未知值。字符串 + <see cref="Normalize"/>
/// 能保证"读到不认识的值 → 当文本处理"，而 <c>enum</c> 反序列化遇到未知数会直接抛，
/// 那会让**整份配置读不出来**（不是丢一个字段，是开不了机）。
/// </para>
///
/// <para>
/// <see cref="Text"/> 是默认值，也是**老数据的映射**：老配置里没有 <c>Kind</c> 键 →
/// 反序列化出来是空串 → <see cref="Normalize"/> 折成 <c>text</c> → 走今天那条路。
/// 所以"加类型选择器不许改变老路径"这件事，是这一个函数保证的。
/// </para>
/// </summary>
public static class FavoriteKinds
{
    /// <summary>文本（默认）：<see cref="QEntry.Value"/> 是路径 / 网址 / 程序。</summary>
    public const string Text = "text";

    /// <summary>图片：内容存在 <c>qbar\favorites\</c> 里，<see cref="QEntry.ImageRef"/> 是文件名。</summary>
    public const string Image = "image";

    /// <summary>富文本：原始 RTF 存在同一个目录里，<see cref="QEntry.RichRef"/> 是文件名。</summary>
    public const string Rich = "rich";

    /// <summary>把任意写法折成三个常量之一。空 / 未知 / 大小写不一致都能折。</summary>
    public static string Normalize(string? kind)
    {
        string k = (kind ?? "").Trim();
        if (k.Equals(Image, StringComparison.OrdinalIgnoreCase)) return Image;
        if (k.Equals(Rich, StringComparison.OrdinalIgnoreCase)) return Rich;
        return Text;
    }

    /// <summary>这一条的内容是否存在 qbar 的 blob 目录里（= 目标不是路径/网址）。</summary>
    public static bool IsStored(string? kind) => Normalize(kind) != Text;

    /// <summary>给界面上的下拉/树用的中文名。</summary>
    public static string Label(string? kind) => Normalize(kind) switch
    {
        Image => Loc.T("图片"),
        Rich => Loc.T("富文本"),
        _ => Loc.T("文本"),
    };

    /// <summary>三个下拉项（顺序固定：文本在最前，老路径是默认选项）。</summary>
    public static IReadOnlyList<string> All { get; } = new[] { Text, Image, Rich };
}

/// <summary>二级目录：名字 + 挂在它下面的条目（<b>已经排好序</b>，见 <see cref="FavoriteOrder"/>）。</summary>
public sealed class FavoriteDir
{
    public FavoriteDir(string name) => Name = name;

    /// <summary>目录名（就是 <see cref="QEntry.Dir2"/> 的原文）。</summary>
    public string Name { get; }

    /// <summary>这个目录下的条目。</summary>
    public List<QEntry> Entries { get; } = new();
}

/// <summary>一级分组：名字 + 直接挂在组下的条目 + 二级目录。</summary>
public sealed class FavoriteGroup
{
    public FavoriteGroup(string name) => Name = name;

    /// <summary>组名（就是 <see cref="QEntry.Group"/> 的原文，空组已折成「未分组」）。</summary>
    public string Name { get; }

    /// <summary>直接挂在一级下的条目（<see cref="QEntry.Dir2"/> 为空）。</summary>
    public List<QEntry> Entries { get; } = new();

    /// <summary>二级目录，按首次出现的顺序。</summary>
    public List<FavoriteDir> Dirs { get; } = new();
}

/// <summary>
/// 把一堆 <see cref="QEntry"/> 摆成「一级组 → 二级目录 → 条目」（T05）。
///
/// <para>
/// 纯函数、不碰 WPF：设置页的树、将来的弹层、以及自检读的是**同一个结构**，
/// 于是"设置页里有这一条、弹层里没有"这种事不会靠肉眼发现。
/// </para>
///
/// <para>
/// <b>老数据兼容是硬约束</b>（这条决定了整个函数的形状）：
/// <list type="bullet">
///   <item>只有 <c>Group</c> 的条目 → 显示成一级组下的一条，一条都不许掉；</item>
///   <item><c>Group</c> 为空 → 归到 <see cref="DefaultGroup"/>（"未分组"）。
///         这**不是**新建了一个分组，只是把"空"渲染成一个看得见的名字 ——
///         树上总得有个地方挂，而空白节点用户点不着；</item>
///   <item><c>Dir2</c> 非空但 <c>Group</c> 为空 → **不把二级提升成一级**。
///         用户把条目拖进某个目录之后，如果那个目录突然出现在树根上，
///         他的感受是"我拖进去的东西跑出来了"。所以二级永远只在某一级之下存在，
///         没有一级时它跟着条目一起落到「未分组」。</item>
/// </list>
/// </para>
/// </summary>
public static class FavoriteGroups
{
    /// <summary>没有分组的条目挂在这里。用常量而不是空串：树上的节点必须有个可点的名字。</summary>
    public const string DefaultGroup = "未分组";

    /// <summary>条目所属的一级组名（空 → <see cref="DefaultGroup"/>）。</summary>
    public static string GroupOf(QEntry? entry)
    {
        string g = (entry?.Group ?? "").Trim();
        return g.Length == 0 ? DefaultGroup : g;
    }

    /// <summary>条目所属的二级目录名（空 = 直接挂在一级下）。</summary>
    public static string DirOf(QEntry? entry) => (entry?.Dir2 ?? "").Trim();

    /// <summary>分桶用的键：一级 + 二级。<b>只用于等值比较</b>，不解析。</summary>
    public static string BucketKey(QEntry? entry)
        => GroupOf(entry) + "\u0000" + DirOf(entry);

    /// <summary>
    /// 建树。<paramref name="keep"/> 是过滤（null = 全留）。
    ///
    /// 顺序：组按"该组第一条出现的先后"，组内先摆直接挂的条目、再摆二级目录
    /// （目录按第一条出现的先后）。**桶内的顺序由 <see cref="FavoriteOrder"/> 决定**，
    /// 这里只负责结构。
    /// </summary>
    public static List<FavoriteGroup> Build(IEnumerable<QEntry>? entries, Func<QEntry, bool>? keep = null)
    {
        var groups = new List<FavoriteGroup>();
        if (entries == null) return groups;

        var groupIndex = new Dictionary<string, FavoriteGroup>(StringComparer.OrdinalIgnoreCase);
        var dirIndex = new Dictionary<string, FavoriteDir>(StringComparer.OrdinalIgnoreCase);

        /* 分两趟：先把每个桶的成员收齐（桶内排序要看到全桶），再按首次出现顺序摊开。
         * 一趟做不到：手动排序过的桶里，第一条出现的位置不代表它的排序位置。 */
        var buckets = new Dictionary<string, List<QEntry>>(StringComparer.OrdinalIgnoreCase);
        var bucketOrder = new List<string>();

        foreach (QEntry entry in entries)
        {
            if (entry == null) continue;
            if (keep != null && !keep(entry)) continue;

            string key = BucketKey(entry);
            if (!buckets.TryGetValue(key, out List<QEntry>? bucket))
            {
                bucket = new List<QEntry>();
                buckets[key] = bucket;
                bucketOrder.Add(key);
            }
            bucket.Add(entry);
        }

        foreach (string key in bucketOrder)
        {
            List<QEntry> bucket = FavoriteOrder.ArrangeWithinBucket(buckets[key]);
            if (bucket.Count == 0) continue;

            QEntry first = bucket[0];
            string groupName = GroupOf(first);
            string dirName = DirOf(first);

            if (!groupIndex.TryGetValue(groupName, out FavoriteGroup? group))
            {
                group = new FavoriteGroup(groupName);
                groupIndex[groupName] = group;
                groups.Add(group);
            }

            if (dirName.Length == 0)
            {
                group.Entries.AddRange(bucket);
                continue;
            }

            string dirKey = groupName + "\u0000" + dirName;
            if (!dirIndex.TryGetValue(dirKey, out FavoriteDir? dir))
            {
                dir = new FavoriteDir(dirName);
                dirIndex[dirKey] = dir;
                group.Dirs.Add(dir);
            }
            dir.Entries.AddRange(bucket);
        }

        return groups;
    }

    /// <summary>树上一共几条（自检用："一条都不掉"的判据）。</summary>
    public static int CountEntries(IEnumerable<FavoriteGroup> groups)
    {
        int n = 0;
        foreach (FavoriteGroup group in groups)
        {
            n += group.Entries.Count;
            foreach (FavoriteDir dir in group.Dirs) n += dir.Entries.Count;
        }
        return n;
    }
}

/// <summary>
/// 收藏顺序（T05）：<b>手动排序是加法，不是换一套排序</b>。
///
/// <para>
/// 今天的顺序有两条，各管一摊：
/// <list type="bullet">
///   <item>设置页 = 集合的物理顺序（新收藏插到最前）；</item>
///   <item>附加菜单 = <see cref="FavoriteUsage.OrderByHeat"/>（次数为主、时效加成，同分按物理序）。</item>
/// </list>
/// 硬约束是"**从没手动排过的目录，顺序必须与今天完全一致**"。所以这里不去改
/// <see cref="FavoriteUsage"/>，而是叠在它上面：
/// <list type="bullet">
///   <item>桶里一条 <see cref="QEntry.SortStamp"/> 都没有 → 原样返回 / 原样交给热度排序；</item>
///   <item>桶里排过 → 用 <see cref="QEntry.SortIndex"/>，热度**不插队**。</item>
/// </list>
/// 判据放在"桶"（一级+二级）而不是全局：用户可能只想固定"工作"那一组的顺序，
/// 而别的组继续按常用度浮动 —— 全局一刀切会让他觉得"我排了一个组，别的组也不动了"。
/// </para>
/// </summary>
public static class FavoriteOrder
{
    /// <summary>这个桶被手动排过吗（任何一条带时间戳就算）。</summary>
    public static bool IsManual(IEnumerable<QEntry>? bucket)
    {
        if (bucket == null) return false;
        foreach (QEntry entry in bucket)
        {
            if (entry != null && entry.SortStamp > 0) return true;
        }
        return false;
    }

    /// <summary>
    /// 桶内顺序：排过就按 <see cref="QEntry.SortIndex"/>，没排过就保持传入顺序。
    ///
    /// <c>SortIndex == 0</c> 是"还没排到它"（新加进这个桶的条目），一律排在后面，
    /// 内部仍按传入顺序 —— 否则新收藏会因为"默认 0 最小"而跳到第一位。
    /// </summary>
    public static List<QEntry> ArrangeWithinBucket(IEnumerable<QEntry>? bucket)
    {
        var list = (bucket ?? Array.Empty<QEntry>()).Where(x => x != null).ToList();
        if (list.Count <= 1 || !IsManual(list)) return list;

        var indexed = new List<(QEntry Entry, int Index, int Order)>(list.Count);
        for (int i = 0; i < list.Count; i++)
        {
            int order = list[i].SortIndex;
            indexed.Add((list[i], i, order > 0 ? order : int.MaxValue));
        }
        indexed.Sort((a, b) =>
        {
            int byOrder = a.Order.CompareTo(b.Order);
            return byOrder != 0 ? byOrder : a.Index.CompareTo(b.Index);
        });
        return indexed.Select(x => x.Entry).ToList();
    }

    /// <summary>
    /// 附加菜单那一屏的顺序：手动排过的桶按 <see cref="QEntry.SortIndex"/> 站好，
    /// 其余照旧走热度。
    ///
    /// <b>一条都没排过时必须与今天逐字节相同</b> —— 所以那条分支直接返回
    /// <c>FavoriteUsage.OrderByHeat(items, targetOf)</c>，不经过任何中间处理。
    /// </summary>
    public static List<QEntry> ArrangeForMenu(IEnumerable<QEntry>? items, Func<QEntry, string?> targetOf)
    {
        var list = (items ?? Array.Empty<QEntry>()).Where(x => x != null).ToList();
        if (list.Count <= 1) return list;

        var manualBuckets = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var byBucket in list.GroupBy(FavoriteGroups.BucketKey, StringComparer.OrdinalIgnoreCase))
        {
            if (IsManual(byBucket)) manualBuckets.Add(byBucket.Key);
        }

        /* 没有手动桶：与今天完全同一条路（同一个调用、同一份入参顺序）。 */
        if (manualBuckets.Count == 0) return FavoriteUsage.OrderByHeat(list, targetOf);

        List<QEntry> heat = FavoriteUsage.OrderByHeat(list, targetOf);

        /* 手动桶：把它们从热度序里抽出来，按 SortIndex 站好，再放回**它原本最靠前那个位置**。
         * 放回原位置而不是放最前/最后：用户排的是"桶内顺序"，不该顺带把整个桶挪到顶上。 */
        var result = new List<QEntry>(heat.Count);
        var placed = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (QEntry entry in heat)
        {
            string key = FavoriteGroups.BucketKey(entry);
            if (!manualBuckets.Contains(key))
            {
                result.Add(entry);
                continue;
            }
            if (!placed.Add(key)) continue;          // 这个桶已经整块放过了

            List<QEntry> bucket = ArrangeWithinBucket(list.Where(x =>
                string.Equals(FavoriteGroups.BucketKey(x), key, StringComparison.OrdinalIgnoreCase)));
            result.AddRange(bucket);
        }

        return result;
    }

    /// <summary>
    /// 把一条移进某个（一级, 二级）桶，并给它一个新的位置（<paramref name="before"/> 之前）。
    ///
    /// <para>
    /// 这个函数**直接改传入的对象**（<see cref="QEntry.Group"/> / <c>Dir2</c> /
    /// <c>SortIndex</c> / <c>SortStamp"/>），因为它服务于"拖一下就生效"这条交互 ——
    /// 用户在树上松开手的那一刻，配置就该是新样子。返回重新排好的桶，给界面刷新用。
    /// </para>
    ///
    /// <para>
    /// 为什么整桶重新编号（1..n）而不是只改一条：<c>SortIndex</c> 一旦有空洞或重号，
    /// 下一次插入就没有确定的落点，"拖到 A 和 B 中间"会随机落在上面或下面。
    /// 整桶编号是 O(n)，而一个桶通常只有几条。
    /// </para>
    /// </summary>
    /// <param name="all">全部固定项（要给"桶里还有谁"用）。</param>
    /// <param name="entry">被拖的那一条。</param>
    /// <param name="group">目标一级组名（空 = 未分组）。</param>
    /// <param name="dir2">目标二级目录名（空 = 直接挂在一级下）。</param>
    /// <param name="before">放在这一条前面；null = 放到桶尾。</param>
    public static List<QEntry> Move(IList<QEntry> all, QEntry entry, string? group, string? dir2, QEntry? before)
    {
        if (all == null || entry == null) return new List<QEntry>();

        string g = (group ?? "").Trim();
        string d = (dir2 ?? "").Trim();

        string oldKey = FavoriteGroups.BucketKey(entry);
        entry.Group = g;
        entry.Dir2 = d;
        string key = FavoriteGroups.BucketKey(entry);

        /* 源桶跟着重编号，但**只在它本来就是手动桶的时候**。
         *
         * 重编号的理由：不重排的话源桶里会留下 2、3 这样的空洞，而"插到 A 和 B 中间"
         * 靠的是重排之后的下标 —— 空洞不影响正确性，但会让 SortIndex 越来越不像"第几个"，
         * 排查时没人看得懂。
         *
         * 只在手动桶上做的理由（这条更重要）：给一个从没手动排过的桶写 SortStamp，
         * 等于把整桶钉死 —— 用户只是把一条拖去别的组，剩下那些本该继续按常用度浮动。
         */
        if (!string.Equals(oldKey, key, StringComparison.OrdinalIgnoreCase))
        {
            List<QEntry> rest = ArrangeWithinBucket(all.Where(x =>
                x != null && string.Equals(FavoriteGroups.BucketKey(x), oldKey, StringComparison.OrdinalIgnoreCase)));
            if (rest.Count > 1 && IsManual(rest)) Renumber(rest);
        }

        /* 目标桶现有成员（包含 entry 自己），按"用户眼下看到的样子"排好。 */
        var bucket = ArrangeWithinBucket(all.Where(x =>
            x != null && string.Equals(FavoriteGroups.BucketKey(x), key, StringComparison.OrdinalIgnoreCase)));

        bucket.Remove(entry);
        int at = before == null ? -1 : bucket.IndexOf(before);
        if (at < 0) bucket.Add(entry);
        else bucket.Insert(at, entry);

        Renumber(bucket);
        return bucket;
    }

    /// <summary>整桶重编号 1..n，并写同一个时间戳（"这个桶被排过"的判据）。</summary>
    private static void Renumber(IList<QEntry> bucket)
    {
        if (bucket == null) return;
        long stamp = DateTime.UtcNow.Ticks;
        for (int i = 0; i < bucket.Count; i++)
        {
            bucket[i].SortIndex = i + 1;
            bucket[i].SortStamp = stamp;
        }
    }

    /// <summary>手动排过之后把整桶清回"没排过"（右键菜单「恢复按常用排序」）。</summary>
    public static void ClearManual(IEnumerable<QEntry>? bucket)
    {
        if (bucket == null) return;
        foreach (QEntry entry in bucket)
        {
            if (entry == null) continue;
            entry.SortIndex = 0;
            entry.SortStamp = 0;
        }
    }
}

/// <summary>
/// 一条收藏在树上 / 列表右侧那行灰字该写什么（T05）。
///
/// <para>
/// 单独拎出来的理由是<b>自检要能验</b>：树是 WPF 控件，自检里建不了窗口，
/// 但"这一格该显示什么"是纯字符串函数 —— 把它做成纯函数，
/// "内容缺失"这种用户一定看得见的状态才有人测。
/// </para>
/// </summary>
public static class FavoriteNote
{
    /// <summary>右侧那行说明：文本条目 = 备注 / 内容；图片和富文本 = 类型 + 备注。</summary>
    public static string Of(QEntry? entry)
    {
        if (entry == null) return "";
        string kind = FavoriteKinds.Normalize(entry.Kind);
        string comment = (entry.Comment ?? "").Trim();

        if (!FavoriteKinds.IsStored(kind))
            return comment.Length > 0 ? comment : (entry.Value ?? "");

        string label = FavoriteKinds.Label(kind);
        if (IsMissing(entry)) return Loc.F("{0} · 内容缺失", label);
        return comment.Length > 0 ? Loc.F("{0} · {1}", label, comment) : label;
    }

    /// <summary>悬停提示：条目的"关键字 + 内容"，让用户不用点开就知道指向哪里。</summary>
    public static string Tooltip(QEntry? entry)
    {
        if (entry == null) return "";
        string key = (entry.Key ?? "").Trim();
        string value = (entry.Value ?? "").Trim();
        if (value.Length == 0) return key;

        string kind = FavoriteKinds.Normalize(entry.Kind);
        if (!FavoriteKinds.IsStored(kind)) return key + "\n" + value;

        /* 图片 / 富文本：Value 里没有路径（内容是 blob，条目只存文件名），
           把文件名写出来，用户排查"这条指向哪个文件"时不用去翻设置文件。 */
        string file = kind == FavoriteKinds.Image ? (entry.ImageRef ?? "") : (entry.RichRef ?? "");
        return key + "\n" + Loc.F("{0}：{1}", FavoriteKinds.Label(kind), file);
    }

    /// <summary>
    /// 内容是否缺失 —— 图片 / 富文本的 blob 文件名是空的（记录本身坏了）。
    ///
    /// <para>
    /// 判据是"这个条目的内容**应该在磁盘上**，但没有名字可用"。
    /// 文本条目永远不缺失（它指向的是用户自己的路径，那个路径存不存在不归我们管 ——
    /// 一个网络盘拔了不该让固定项变成"内容缺失"）。
    /// </para>
    ///
    /// <para>
    /// <b>文件被手删这一半在下一步接</b>：等 <c>FavoriteStore</c>（落盘/寻址）
    /// 落地之后，这里换成"名字非空但文件不在"。现在先只判名字 ——
    /// 判据放在这个函数里，界面（<c>FavoriteTree</c>）只读 <c>Missing</c> 这个布尔，
    /// 所以补上文件检查时界面一行都不用改。
    /// </para>
    /// </summary>
    public static bool IsMissing(QEntry? entry)
    {
        if (entry == null) return false;
        string kind = FavoriteKinds.Normalize(entry.Kind);
        if (!FavoriteKinds.IsStored(kind)) return false;

        string name = kind == FavoriteKinds.Image ? (entry.ImageRef ?? "") : (entry.RichRef ?? "");
        return name.Trim().Length == 0;
    }
}
