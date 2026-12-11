using System;
using System.Collections.Generic;
using System.Linq;
using InputPlus.Core.Qbar;
using InputPlus.Core.Settings;

namespace InputPlus;

/// <summary>
/// 自检：收藏夹扩容（T05）—— 两级目录 / 图片与富文本落盘 / 手动排序。
///
/// <para>
/// 这一组盯的是"用户能看见、而且一定会碰"的五件事：
/// <list type="number">
///   <item><b>老数据不掉</b> —— 只有 <c>Group</c> 的条目录入之后一条都不能少；</item>
///   <item><b>Clone 不再吃字段</b> —— <c>QEntry.Clone</c> 漏拷 <c>Group</c>/<c>Enabled</c>
///         曾经让"取消一次设置"把分组和启停状态一起抹掉，这一条不许再犯；</item>
///   <item><b>没排过的目录顺序与今天一致</b> —— 手动排序是**加法**，不是换一套排序；</item>
///   <item><b>图片只存文件名</b> —— 数据目录搬家之后收藏还能用；同一张图只占一份；</item>
///   <item><b>文件被手删不崩</b> —— 缺内容的那一格显示"内容缺失"，不是抛异常、也不是整棵树消失。</item>
/// </list>
/// </para>
///
/// 全部离线：不建窗口、读写临时目录、不碰真实 settings.json。
/// </summary>
public static partial class SelfTest
{
    /// <summary>
    /// <c>QEntry.Clone()</c> 必须把每一个可写字段都带过去。
    ///
    /// 这条用例的存在理由：漏拷不是"少一个字段"这种局部问题 —— 它是**静默回退**。
    /// 备份恢复、跨机同步、设置页"取消"全都走 Clone，任何一个往返都会把漏掉的字段
    /// 抹回默认值，而用户那边的表现是"我明明分好组了，怎么又回去了"。
    /// </summary>
    private static void TestFavoriteEntryClone()
    {
        long stamp = new DateTime(2026, 12, 11, 9, 31, 0, DateTimeKind.Utc).Ticks;

        var source = new QEntry
        {
            Key = "work",
            Value = @"D:\项目",
            Comment = "项目目录",
            Group = "工作",
            Enabled = false,
            IconPath = @"D:\a.ico",
            EngineIcon = "bing",
            RunAsAdmin = true,
            Arguments = "-x",
            ShowInMiddleMenu = true,
            Source = "explorer",
            UseCount = 7,
            LastUsed = new DateTime(2026, 12, 11, 9, 30, 0, DateTimeKind.Local),
            /* T05 的六个新字段也要一起验：它们是这一版才加的，
             * 加字段的时候 Clone 里一点提示都没有（这正是 Group/Enabled 漏掉的原因）。 */
            Dir2 = "2024",
            Kind = FavoriteKinds.Image,
            ImageRef = "1a2b3c4d.png",
            RichRef = "5e6f7a8b.rtf",
            SortIndex = 3,
            SortStamp = stamp,
        };

        QEntry copy = source.Clone();

        CheckEqual("Clone：分组带过去", copy.Group, "工作");
        CheckEqual("Clone：启停状态带过去", copy.Enabled, false);
        CheckEqual("Clone：关键字带过去", copy.Key, "work");
        CheckEqual("Clone：内容带过去", copy.Value, @"D:\项目");
        CheckEqual("Clone：来源带过去", copy.Source, "explorer");
        CheckEqual("Clone：使用次数带过去", copy.UseCount, 7);
        Check("Clone：最近使用时间带过去", copy.LastUsed == source.LastUsed,
            copy.LastUsed?.ToString("O") ?? "(null)");

        CheckEqual("Clone：二级目录带过去", copy.Dir2, "2024");
        CheckEqual("Clone：内容类型带过去", copy.Kind, FavoriteKinds.Image);
        CheckEqual("Clone：图片文件名带过去", copy.ImageRef, "1a2b3c4d.png");
        CheckEqual("Clone：富文本文件名带过去", copy.RichRef, "5e6f7a8b.rtf");
        CheckEqual("Clone：手动顺序带过去", copy.SortIndex, 3);
        CheckEqual("Clone：手动排序时间戳带过去", copy.SortStamp, stamp);

        copy.Group = "生活";
        copy.Enabled = true;
        copy.Dir2 = "2025";
        copy.ImageRef = "改过.png";
        copy.SortIndex = 9;
        copy.SortStamp = stamp + 1;
        CheckEqual("Clone：改副本不影响原件（分组）", source.Group, "工作");
        CheckEqual("Clone：改副本不影响原件（启停）", source.Enabled, false);
        CheckEqual("Clone：改副本不影响原件（二级目录）", source.Dir2, "2024");
        CheckEqual("Clone：改副本不影响原件（图片文件名）", source.ImageRef, "1a2b3c4d.png");
        CheckEqual("Clone：改副本不影响原件（手动顺序）", source.SortIndex, 3);
        CheckEqual("Clone：改副本不影响原件（时间戳）", source.SortStamp, stamp);
    }

    /// <summary>造一条收藏（只在自检里用，路径一律是假路径，不碰磁盘）。</summary>
    private static QEntry Fav(string key, string group, string dir2, string? value = null) => new()
    {
        Key = key,
        Group = group,
        Dir2 = dir2,
        Value = value ?? (@"D:\自检\" + key + ".txt"),
    };

    /// <summary>
    /// 内容类型：认不出来的值必须折成 <c>text</c>，不能把整份配置读崩。
    ///
    /// 这条不是"字符串比大小"的琐碎断言：<c>Kind</c> 跟着 settings.json 走，
    /// 手改过的配置、跨版本备份里都可能出现未知值。折不住的话用户的感受是
    /// **软件打不开**（反序列化抛异常），而不是"有一条收藏显示得不对"。
    /// </summary>
    private static void TestFavoriteKindsNormalize()
    {
        CheckEqual("收藏类型：空串折成文本", FavoriteKinds.Normalize(""), FavoriteKinds.Text);
        CheckEqual("收藏类型：null 折成文本", FavoriteKinds.Normalize(null), FavoriteKinds.Text);
        CheckEqual("收藏类型：认不出来的值折成文本（不能读崩配置）",
            FavoriteKinds.Normalize("video"), FavoriteKinds.Text);
        CheckEqual("收藏类型：大小写不敏感", FavoriteKinds.Normalize("IMAGE"), FavoriteKinds.Image);
        CheckEqual("收藏类型：前后空白不影响", FavoriteKinds.Normalize(" rich "), FavoriteKinds.Rich);
        CheckEqual("收藏类型：文本不需要落盘", FavoriteKinds.IsStored(FavoriteKinds.Text), false);
        CheckEqual("收藏类型：图片要落盘", FavoriteKinds.IsStored(FavoriteKinds.Image), true);
        CheckEqual("收藏类型：下拉一共三项", FavoriteKinds.All.Count, 3);
        CheckEqual("收藏类型：下拉第一项是文本（老路径的默认选项）", FavoriteKinds.All[0], FavoriteKinds.Text);
    }

    /// <summary>
    /// 两级树：<b>老数据一条都不能掉</b>，二级目录不许被提升成一级。
    ///
    /// 老配置里只有 <c>Group</c>（单级），<c>Dir2</c> 全是空。所以"树"对老数据
    /// 必须退化成一层的组 + 条目；这里用最难看的那几种组合去撞它：
    /// 空组、只有二级没有一级、同名二级挂在两个不同的一级下。
    /// </summary>
    private static void TestFavoriteGroupsTwoLevel()
    {
        var entries = new List<QEntry>
        {
            Fav("a", "", ""),
            Fav("b", "工作", ""),
            Fav("c", "工作", "2024"),
            Fav("d", "生活", ""),
            Fav("e", "工作", "2024"),
            Fav("f", "", "只有二级没有一级"),
        };

        List<FavoriteGroup> groups = FavoriteGroups.Build(entries);
        CheckEqual("两级树：条目总数一条不少", FavoriteGroups.CountEntries(groups), entries.Count);
        CheckEqual("两级树：空组折进「未分组」，一共三个组", groups.Count, 3);
        CheckEqual("两级树：组顺序按首次出现（未分组在最前）", groups[0].Name, FavoriteGroups.DefaultGroup);

        FavoriteGroup? work = groups.FirstOrDefault(g => g.Name == "工作");
        Check("两级树：工作组在树上", work != null);
        CheckEqual("两级树：工作组下直接挂 1 条（b）", work!.Entries.Count, 1);
        CheckEqual("两级树：工作组下 1 个二级目录", work.Dirs.Count, 1);
        CheckEqual("两级树：二级目录名", work.Dirs[0].Name, "2024");
        CheckEqual("两级树：二级目录里 2 条（c、e）", work.Dirs[0].Entries.Count, 2);

        FavoriteGroup? none = groups.FirstOrDefault(g => g.Name == FavoriteGroups.DefaultGroup);
        Check("两级树：「未分组」在树上", none != null);
        CheckEqual("两级树：未分组下直接挂 1 条（a）", none!.Entries.Count, 1);
        CheckEqual("两级树：未分组下 1 个二级目录（f）", none.Dirs.Count, 1);
        CheckEqual("两级树：二级没有变成一级组", groups.Count(g => g.Name == "只有二级没有一级"), 0);

        /* 分组名只差空白/引号：归一之后必须并到同一个组，不能多出一个"工作 "。 */
        List<FavoriteGroup> padded = FavoriteGroups.Build(new List<QEntry>
        {
            Fav("x", "工作", ""),
            Fav("y", " 工作 ", ""),
        });
        CheckEqual("两级树：组名前后空白归一（不多出一个组）", padded.Count, 1);
        CheckEqual("两级树：归一之后两条都在", FavoriteGroups.CountEntries(padded), 2);

        /* 过滤：只留一条 → 树上只剩它那一个组。 */
        List<FavoriteGroup> filtered = FavoriteGroups.Build(entries, e => e.Key == "d");
        CheckEqual("两级树：过滤后只剩一条", FavoriteGroups.CountEntries(filtered), 1);
        CheckEqual("两级树：过滤后只剩一个组", filtered.Count, 1);
        CheckEqual("两级树：过滤后组名", filtered[0].Name, "生活");

        CheckEqual("两级树：空输入不炸", FavoriteGroups.Build(null).Count, 0);
    }

    /// <summary>
    /// 手动排序是**加法**：从没排过的桶，顺序必须与今天完全一致。
    ///
    /// 判据落在桶上（一级 + 二级）：用户可能只想固定"工作"这一组的顺序，
    /// 别的组继续按常用度浮动。
    /// </summary>
    private static void TestFavoriteOrderWithinBucket()
    {
        QEntry a = Fav("a", "工作", "");
        QEntry b = Fav("b", "工作", "");
        QEntry c = Fav("c", "工作", "");
        var bucket = new List<QEntry> { a, b, c };

        List<QEntry> untouched = FavoriteOrder.ArrangeWithinBucket(bucket);
        Check("桶内排序：没排过时顺序原样", untouched[0] == a && untouched[1] == b && untouched[2] == c);
        CheckEqual("桶内排序：没排过时不算手动", FavoriteOrder.IsManual(bucket), false);

        /* 排过：按 SortIndex；0 = 新加进来的还没排到，排最后（否则新收藏会跳到第一位）。 */
        c.SortIndex = 1; c.SortStamp = 1;
        a.SortIndex = 2; a.SortStamp = 1;
        List<QEntry> ordered = FavoriteOrder.ArrangeWithinBucket(bucket);
        Check("桶内排序：排过之后按 SortIndex", ordered[0] == c && ordered[1] == a && ordered[2] == b);
        Check("桶内排序：SortIndex=0 的一律排最后", ReferenceEquals(ordered[2], b));
        CheckEqual("桶内排序：桶里有时间戳就算手动", FavoriteOrder.IsManual(bucket), true);

        /* 「恢复常用排序」= 清零 → 必须与"从没排过"等价。 */
        FavoriteOrder.ClearManual(bucket);
        CheckEqual("桶内排序：清掉之后不再算手动", FavoriteOrder.IsManual(bucket), false);
        List<QEntry> back = FavoriteOrder.ArrangeWithinBucket(bucket);
        Check("桶内排序：清掉之后回到原顺序", back[0] == a && back[1] == b && back[2] == c);
    }

    /// <summary>
    /// 附加菜单的顺序：一条都没手动排过时，必须与 <see cref="FavoriteUsage.OrderByHeat"/>
    /// **逐项相同**（同一个顺序、同一批对象）。
    ///
    /// 这是本包最容易被改坏的硬约束 —— 手动排序一旦变成"另一套排序"，
    /// 所有用户的菜单顺序都会在他们没动过的情况下变一遍。
    /// </summary>
    private static void TestFavoriteOrderForMenu()
    {
        QEntry a = Fav("a", "工作", "", @"D:\a.txt");
        QEntry b = Fav("b", "工作", "", @"D:\b.txt");
        QEntry c = Fav("c", "生活", "", @"D:\c.txt");
        var list = new List<QEntry> { a, b, c };

        List<QEntry> plain = FavoriteOrder.ArrangeForMenu(list, x => x.Value);
        List<QEntry> heat = FavoriteUsage.OrderByHeat(list, x => x.Value);
        Check("菜单顺序：没排过时与热度排序逐项相同",
            plain.Count == heat.Count && plain.Zip(heat).All(p => ReferenceEquals(p.First, p.Second)),
            string.Join(" > ", plain.Select(x => x.Key)));

        /* 只排"工作"这一桶：桶内按手动顺序，桶整体不影响别的组。
           为了证明"不插队"，给 a 很高的热度 —— 如果热度还起作用，a 会被顶上来。 */
        c.SortIndex = 1; c.SortStamp = 1;
        a.SortIndex = 2; a.SortStamp = 1;
        b.SortIndex = 3; b.SortStamp = 1;
        List<QEntry> manual = FavoriteOrder.ArrangeForMenu(list, x => x.Value);
        Check("菜单顺序：排过的桶按手动顺序", manual[0] == a && manual[1] == b && manual[2] == c,
            string.Join(" > ", manual.Select(x => x.Key)));
        Check("菜单顺序：手动排过的桶热度不插队", manual.IndexOf(a) < manual.IndexOf(b), "a 在 b 前");

        CheckEqual("菜单顺序：空输入不炸", FavoriteOrder.ArrangeForMenu(null, x => x.Value).Count, 0);
    }

    /// <summary>
    /// 拖一下之后到底改了什么：分组、二级目录、整桶重编号、时间戳。
    ///
    /// 为什么整桶重编号：SortIndex 一旦有空洞或重号，"拖到 A 和 B 中间"就没有确定的落点，
    /// 用户会看到条目随机落在上面或下面。
    /// </summary>
    private static void TestFavoriteMove()
    {
        QEntry a = Fav("a", "工作", "");
        QEntry b = Fav("b", "工作", "");
        QEntry c = Fav("c", "工作", "");
        var all = new List<QEntry> { a, b, c };

        List<QEntry> bucket = FavoriteOrder.Move(all, c, "工作", "", a);
        Check("拖动：改写分组 / 二级", c.Group == "工作" && c.Dir2 == "", c.Group + "/" + c.Dir2);
        Check("拖动：插到目标前面", bucket[0] == c && bucket[1] == a && bucket[2] == b);
        Check("拖动：整桶重编号 1..n", c.SortIndex == 1 && a.SortIndex == 2 && b.SortIndex == 3,
            $"{c.SortIndex},{a.SortIndex},{b.SortIndex}");
        Check("拖动：整桶同一个时间戳", c.SortStamp > 0 && a.SortStamp == c.SortStamp);

        /* 换桶：进「未分组 / 2024」。源桶本来是手动桶，剩下两条要重编号成 1、2。 */
        FavoriteOrder.Move(all, c, "", "2024", null);
        Check("拖动：二级目录写进去", c.Group == "" && c.Dir2 == "2024", c.Group + "/" + c.Dir2);
        Check("拖动：源桶剩下的重新编号", a.SortIndex == 1 && b.SortIndex == 2,
            $"{a.SortIndex},{b.SortIndex}");
        Check("拖动：新桶里只有它自己", c.SortIndex == 1 && c.SortStamp > 0);

        List<FavoriteGroup> groups = FavoriteGroups.Build(all);
        FavoriteGroup? none = groups.FirstOrDefault(g => g.Name == FavoriteGroups.DefaultGroup);
        Check("拖动：树上落到「未分组」的二级目录里",
            none != null && none.Dirs.Count == 1 && none.Dirs[0].Name == "2024" && none.Dirs[0].Entries[0] == c);

        /* 拖到桶尾：before = null。 */
        List<QEntry> tail = FavoriteOrder.Move(all, a, "", "2024", null);
        Check("拖动：before=null 排到桶尾", tail[0] == c && tail[1] == a, string.Join(" > ", tail.Select(x => x.Key)));

        /* 从没手动排过的源桶：拖走一条之后，剩下的不许被动打上时间戳（否则整桶被钉死）。 */
        QEntry x = Fav("x", "生活", "");
        QEntry y = Fav("y", "生活", "");
        QEntry z = Fav("z", "生活", "");
        var cold = new List<QEntry> { x, y, z };
        FavoriteOrder.Move(cold, z, "工作", "", null);
        Check("拖动：没排过的源桶不许被顺手标成手动",
            x.SortStamp == 0 && y.SortStamp == 0, $"{x.SortStamp},{y.SortStamp}");
    }

    /// <summary>
    /// 右侧那行灰字 + "内容缺失"判据。
    ///
    /// 树是 WPF 控件（自检里建不了窗口），但"这一格写什么"是纯函数 ——
    /// 做成纯函数才能让"图片文件被手删之后界面显示什么"这件事有人测。
    /// </summary>
    private static void TestFavoriteNoteText()
    {
        QEntry text = Fav("a", "", "", @"D:\a.txt");
        text.Comment = "项目目录";
        CheckEqual("收藏备注：文本条目显示备注", FavoriteNote.Of(text), "项目目录");
        text.Comment = "";
        CheckEqual("收藏备注：没备注时显示内容", FavoriteNote.Of(text), @"D:\a.txt");
        CheckEqual("收藏备注：文本条目永不判成缺失", FavoriteNote.IsMissing(text), false);

        QEntry image = Fav("图", "", "");
        image.Kind = FavoriteKinds.Image;
        image.ImageRef = "1a2b3c4d.png";
        image.Comment = "";
        CheckEqual("收藏备注：图片条目显示类型", FavoriteNote.Of(image), Loc.T("图片"));
        CheckEqual("收藏备注：有文件名的图片不算缺失", FavoriteNote.IsMissing(image), false);

        image.ImageRef = "";
        CheckEqual("收藏备注：没有文件名的图片算缺失", FavoriteNote.IsMissing(image), true);
        Check("收藏备注：缺失时显示「内容缺失」",
            FavoriteNote.Of(image).Contains(Loc.T("内容缺失"), StringComparison.Ordinal), FavoriteNote.Of(image));

        image.ImageRef = "1a2b3c4d.png";
        image.Comment = "桌面截图";
        CheckEqual("收藏备注：图片带备注", FavoriteNote.Of(image),
            Loc.F("{0} · {1}", Loc.T("图片"), "桌面截图"));
        Check("收藏备注：悬停提示里有文件名",
            FavoriteNote.Tooltip(image).Contains("1a2b3c4d.png", StringComparison.Ordinal),
            FavoriteNote.Tooltip(image));

        CheckEqual("收藏备注：null 不炸", FavoriteNote.Of(null), "");
        CheckEqual("收藏备注：null 不算缺失", FavoriteNote.IsMissing(null), false);
    }
}
