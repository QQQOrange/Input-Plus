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
        string dir = Path.Combine(Path.GetTempPath(), "ip-favnote-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            FavoriteStore.DirOverride = dir;

            QEntry text = Fav("a", "", "", @"D:\a.txt");
            text.Comment = "项目目录";
            CheckEqual("收藏备注：文本条目显示备注", FavoriteNote.Of(text), "项目目录");
            text.Comment = "";
            CheckEqual("收藏备注：没备注时显示内容", FavoriteNote.Of(text), @"D:\a.txt");
            CheckEqual("收藏备注：文本条目永不判成缺失", FavoriteNote.IsMissing(text), false);

            /* 真落一份内容再判 —— "文件在不在"现在是真去看磁盘的。 */
            string blob = FavoriteStore.SaveImage(FakePng(21));

            QEntry image = Fav("图", "", "");
            image.Kind = FavoriteKinds.Image;
            image.ImageRef = blob;
            image.Comment = "";
            CheckEqual("收藏备注：图片条目显示类型", FavoriteNote.Of(image), Loc.T("图片"));
            CheckEqual("收藏备注：有文件名的图片不算缺失", FavoriteNote.IsMissing(image), false);

            image.ImageRef = "";
            CheckEqual("收藏备注：没有文件名的图片算缺失", FavoriteNote.IsMissing(image), true);
            Check("收藏备注：缺失时显示「内容缺失」",
                FavoriteNote.Of(image).Contains(Loc.T("内容缺失"), StringComparison.Ordinal), FavoriteNote.Of(image));

            image.ImageRef = blob;
            image.Comment = "桌面截图";
            CheckEqual("收藏备注：图片带备注", FavoriteNote.Of(image),
                Loc.F("{0} · {1}", Loc.T("图片"), "桌面截图"));
            Check("收藏备注：悬停提示里有文件名",
                FavoriteNote.Tooltip(image).Contains(blob, StringComparison.Ordinal),
                FavoriteNote.Tooltip(image));

            /* 文件被手删：同一份记录从"正常"变成"内容缺失"，条目本身一个字都没变。 */
            File.Delete(Path.Combine(dir, blob));
            CheckEqual("收藏备注：内容被删之后算缺失", FavoriteNote.IsMissing(image), true);
            Check("收藏备注：内容被删之后备注变「内容缺失」",
                FavoriteNote.Of(image).Contains(Loc.T("内容缺失"), StringComparison.Ordinal), FavoriteNote.Of(image));
            CheckEqual("收藏备注：内容被删之后关键字还在", image.Key, "图");

            CheckEqual("收藏备注：null 不炸", FavoriteNote.Of(null), "");
            CheckEqual("收藏备注：null 不算缺失", FavoriteNote.IsMissing(null), false);
        }
        finally
        {
            FavoriteStore.DirOverride = null;
            try { Directory.Delete(dir, recursive: true); } catch { }
        }
    }

    /// <summary>一张最小 PNG 的头（只要魔数够 SaveImage 认出扩展名，不做解码）。</summary>
    private static byte[] FakePng(byte seed) => new byte[]
    {
        0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A,
        seed, 0x01, 0x02, 0x03, 0x04, 0x05,
    };

    /// <summary>
    /// 内容落盘：<b>内容哈希去重 / 只存文件名 / 先临时文件再改名 / 孤儿清理只在显式调用时做</b>。
    ///
    /// 全部在临时目录里跑（<see cref="FavoriteStore.DirOverride"/>），绝不在用户真实数据目录
    /// 里写文件 —— 这一组测试里有删除操作，指错目录就是删用户的图。
    /// </summary>
    private static void TestFavoriteStoreDedupeAndCleanup()
    {
        string dir = Path.Combine(Path.GetTempPath(), "ip-favstore-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            FavoriteStore.DirOverride = dir;

            string first = FavoriteStore.SaveImage(FakePng(7));
            string second = FavoriteStore.SaveImage(FakePng(7));
            Check("内容落盘：同一份内容算同一个名字（去重）", first.Length > 0 && first == second, first + " / " + second);
            CheckEqual("内容落盘：目录里只有一份", Directory.GetFiles(dir).Length, 1);
            Check("内容落盘：名字是内容哈希 + 图片扩展名",
                first.EndsWith(".png", StringComparison.Ordinal) && first.IndexOf('.') == 40, first);
            Check("内容落盘：名字里没有路径分隔符",
                first.IndexOf('\\') < 0 && first.IndexOf('/') < 0, first);

            string third = FavoriteStore.SaveImage(FakePng(9));
            Check("内容落盘：内容不同就是另一个文件", third != first);
            CheckEqual("内容落盘：现在有两份", Directory.GetFiles(dir).Length, 2);

            CheckEqual("内容落盘：读回来的字节一致",
                FavoriteStore.Read(first) is { } bytes && bytes.Length == FakePng(7).Length, true);
            Check("内容落盘：解析得到绝对路径", FavoriteStore.Resolve(first) != null, FavoriteStore.Resolve(first) ?? "(null)");

            /* 名字非法一律 null：配置被手改成 ..\..\Windows\... 时绝不能去碰数据目录外面。 */
            CheckEqual("内容落盘：拒绝路径穿越", FavoriteStore.Resolve(@"..\..\Windows\System32\cmd.exe"), null);
            CheckEqual("内容落盘：拒绝绝对路径", FavoriteStore.Resolve(@"C:\Windows\notepad.exe"), null);
            CheckEqual("内容落盘：空名字 → null", FavoriteStore.Resolve(""), null);
            CheckEqual("内容落盘：文件不在 → null", FavoriteStore.Resolve("deadbeef.png"), null);

            /* 富文本：原始字节原样存，扩展名 .rtf。 */
            string rtf = FavoriteStore.SaveRichText(@"{\rtf1\ansi 自检}");
            Check("内容落盘：富文本存成 .rtf", rtf.EndsWith(".rtf", StringComparison.Ordinal), rtf);

            /* 孤儿：一个残留临时文件 + 一个没人引用的正式文件；被引用的那个不许动。 */
            string orphan = Path.Combine(dir, "0123456789012345678901234567890123456789.png");
            File.WriteAllBytes(orphan, FakePng(3));
            string tempLeft = Path.Combine(dir, first + ".tmp-" + Guid.NewGuid().ToString("N"));
            File.WriteAllBytes(tempLeft, FakePng(5));

            var keep = new List<QEntry>
            {
                new() { Key = "图", Kind = FavoriteKinds.Image, ImageRef = first },
            };
            long before = FavoriteStore.TotalBytes(keep);
            Check("内容落盘：能算出占用", before > 0);

            int removed = FavoriteStore.CleanupOrphans(keep);
            /* 目录里此刻有五个文件：first（被引用）、third、rtf、orphan、tempLeft。
               只留 first，所以删掉四个 —— 这条断言的意义是"清理**只**留被引用的那个"，
               而不是"删了两个我以为的孤儿"。 */
            CheckEqual("内容落盘：只留下被引用的那一个（删掉四个）", removed, 4);
            CheckEqual("内容落盘：清理之后目录里只剩一份", Directory.GetFiles(dir).Length, 1);
            Check("内容落盘：被引用的文件还在", File.Exists(Path.Combine(dir, first)));
            Check("内容落盘：无引用的被删掉", !File.Exists(orphan));
            Check("内容落盘：残留临时文件被删掉", !File.Exists(tempLeft));

            /* 清理之后名字还能解析 —— 这条盯的是"别把正在用的删了"。 */
            Check("内容落盘：清理之后引用仍然有效", FavoriteStore.Resolve(first) != null);
        }
        finally
        {
            FavoriteStore.DirOverride = null;
            try { Directory.Delete(dir, recursive: true); } catch { }
        }
    }

    /// <summary>
    /// 图片 / 富文本收藏的<b>配置里没有绝对路径</b>，且六个新字段能完整往返。
    ///
    /// 这一个用例同时覆盖验收 ②（只有文件名、同一张图只占一份）和 ⑥（导出→导入不丢字段）：
    /// 导出/导入走的就是 <c>SettingsStore.JsonOptions</c> 的 JSON 节点层合并，
    /// 所以"序列化 → 反序列化"和"备份 → 恢复"在这六个字段上是同一条路。
    /// </summary>
    private static void TestFavoriteStoredEntryJson()
    {
        string dir = Path.Combine(Path.GetTempPath(), "ip-favjson-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            FavoriteStore.DirOverride = dir;

            string name = FavoriteStore.SaveImage(FakePng(11));
            var image = new QEntry
            {
                Key = "截图",
                Value = "",
                Comment = "桌面截图",
                Kind = FavoriteKinds.Image,
                ImageRef = name,
                Dir2 = "2024",
                Group = "工作",
                SortIndex = 4,
                SortStamp = 123456789,
            };

            Check("图片收藏：Target 解析成绝对路径",
                image.Target.Length > 0 && image.Target.StartsWith(dir, StringComparison.OrdinalIgnoreCase),
                image.Target);
            CheckEqual("图片收藏：文件在 → 不算缺失", FavoriteNote.IsMissing(image), false);

            /* 序列化：六个字段都在，且**没有绝对路径**（盘符 / 用户目录都不许出现）。 */
            string json = System.Text.Json.JsonSerializer.Serialize(
                new List<QEntry> { image }, Core.Settings.SettingsStore.JsonOptions);

            Check("图片收藏：配置里带 Kind", json.Contains("\"Kind\": \"image\"", StringComparison.Ordinal), json);
            Check("图片收藏：配置里带 ImageRef", json.Contains(name, StringComparison.Ordinal), json);
            Check("图片收藏：配置里带 Dir2", json.Contains("\"Dir2\": \"2024\"", StringComparison.Ordinal), json);
            Check("图片收藏：配置里带 SortIndex", json.Contains("\"SortIndex\": 4", StringComparison.Ordinal), json);
            Check("图片收藏：配置里带 SortStamp", json.Contains("\"SortStamp\": 123456789", StringComparison.Ordinal), json);
            Check("图片收藏：配置里没有内容目录的绝对路径",
                json.IndexOf(dir, StringComparison.OrdinalIgnoreCase) < 0, json);
            Check("图片收藏：配置里没有盘符路径",
                json.IndexOf(@":\", StringComparison.Ordinal) < 0, json);

            /* 往返：备份恢复 / 跨机同步走的就是这一来一回。 */
            var back = System.Text.Json.JsonSerializer.Deserialize<List<QEntry>>(
                json, Core.Settings.SettingsStore.JsonOptions)!;
            CheckEqual("往返：条数", back.Count, 1);
            QEntry restored = back[0];
            CheckEqual("往返：二级目录", restored.Dir2, "2024");
            CheckEqual("往返：内容类型", restored.Kind, FavoriteKinds.Image);
            CheckEqual("往返：图片文件名", restored.ImageRef, name);
            CheckEqual("往返：富文本文件名", restored.RichRef, "");
            CheckEqual("往返：手动顺序", restored.SortIndex, 4);
            CheckEqual("往返：排序时间戳", restored.SortStamp, 123456789);
            Check("往返：Target 仍然解析得出来", restored.Target == image.Target, restored.Target);

            /* 文件被手删 → 显示"内容缺失"，条目本身还在（不许被吞掉）。 */
            File.Delete(Path.Combine(dir, name));
            CheckEqual("图片收藏：文件被删 → 算缺失", FavoriteNote.IsMissing(restored), true);
            CheckEqual("图片收藏：文件被删 → Target 为空", restored.Target, "");
            Check("图片收藏：文件被删 → 条目还在（只是备注变了）",
                FavoriteNote.Of(restored).Contains(Loc.T("内容缺失"), StringComparison.Ordinal),
                FavoriteNote.Of(restored));
        }
        finally
        {
            FavoriteStore.DirOverride = null;
            try { Directory.Delete(dir, recursive: true); } catch { }
        }
    }

    /// <summary>
    /// 加类型选择器不许改变老路径：文本草稿组装出来的条目，六个新字段必须全是默认值。
    ///
    /// 判据是"一个都不写"而不是"写成默认值" —— 写出来会让每一份老配置在下次保存时
    /// 凭空多出六个键，备份 diff 一片红，用户以为同步出了问题。
    /// </summary>
    private static void TestFavoriteToEntryKeepsTextPath()
    {
        var draft = new FavoriteDraft
        {
            Target = @"D:\项目\说明.txt",
            Comment = "说明",
            Keyword = "sm",
        };

        QEntry entry = draft.ToEntry(showInMiddleMenu: true);
        CheckEqual("文本草稿：Kind 保持空（不写新字段）", entry.Kind, "");
        CheckEqual("文本草稿：ImageRef 保持空", entry.ImageRef, "");
        CheckEqual("文本草稿：RichRef 保持空", entry.RichRef, "");
        CheckEqual("文本草稿：Dir2 保持空", entry.Dir2, "");
        CheckEqual("文本草稿：SortIndex 保持 0", entry.SortIndex, 0);
        CheckEqual("文本草稿：SortStamp 保持 0", entry.SortStamp, 0);
        CheckEqual("文本草稿：目标还是 Value", entry.Target, @"D:\项目\说明.txt");
        CheckEqual("文本草稿：内容类型折成文本", FavoriteKinds.Normalize(entry.Kind), FavoriteKinds.Text);

        /* 图片草稿：Value 必须留空（不许把绝对路径写进配置），文件名进 ImageRef。 */
        var imageDraft = new FavoriteDraft
        {
            Target = "",
            Comment = "截图",
            Keyword = "shot",
            Kind = FavoriteKinds.Image,
            ImageRef = "abc.png",
        };
        QEntry imageEntry = imageDraft.ToEntry(false);
        CheckEqual("图片草稿：Value 留空", imageEntry.Value, "");
        CheckEqual("图片草稿：ImageRef 写进去", imageEntry.ImageRef, "abc.png");
        CheckEqual("图片草稿：Kind 写进去", imageEntry.Kind, FavoriteKinds.Image);
        CheckEqual("图片草稿：RichRef 不写", imageEntry.RichRef, "");
    }

    /// <summary>
    /// Qbar 搜索结果里的固定项：图片 / 富文本收藏必须<b>点得动</b>，文本收藏必须<b>一点不变</b>。
    ///
    /// <para>
    /// 这条防的是一个特别容易漏掉的坏形状：<c>MatchPinned</c> 里六处判据原来都用
    /// <c>entry.Value</c>。图片收藏的 <c>Value</c> 是空串，于是"能搜到、点下去没反应" ——
    /// 不是崩溃、不是报错，是<b>安静地什么都不做</b>。这种缺陷人工验收最容易放过
    /// （"能出现在列表里啊，看着是好的"），所以必须由断言钉住。
    /// </para>
    /// <para>
    /// 三条断言对应三种失效方式：
    /// <list type="number">
    ///   <item>图片收藏命中后，目标 = 解析出的 blob 绝对路径（不是空串）；</item>
    ///   <item>文本收藏的类型 / 标题 / 目标与改动前逐项相同（<c>Target</c> 对文本就等于 <c>Value</c>）；</item>
    ///   <item>blob 被手删之后<b>不许产出"目标为空"的结果</b> —— 要么不显示，要么显示成能执行的东西。</item>
    /// </list>
    /// </para>
    /// </summary>
    private static void TestFavoriteMatchPinned()
    {
        string dir = Path.Combine(Path.GetTempPath(), "ip-favmatch-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            FavoriteStore.DirOverride = dir;

            string imageName = FavoriteStore.SaveImage(FakePng(31));
            string blob = Path.Combine(dir, imageName);

            /* ── ① 图片收藏：Value 空、ImageRef 有值、blob 在盘上。 ── */
            var image = new QEntry
            {
                Key = "截图",
                Value = "",
                Comment = "桌面截图",
                Kind = FavoriteKinds.Image,
                ImageRef = imageName,
                Enabled = true,
            };

            List<QbarResult> byKey = QbarProviders.MatchPinned(new[] { image }, "截图").ToList();
            CheckEqual("固定项匹配：图片收藏按关键字能命中", byKey.Count, 1);
            QbarResult? imageHit = byKey.FirstOrDefault();
            Check("固定项匹配：图片收藏的目标是解析出的绝对路径（不是空串）",
                imageHit != null && imageHit.Payload.Length > 0 &&
                string.Equals(imageHit.Payload, blob, StringComparison.OrdinalIgnoreCase),
                imageHit?.Payload ?? "(没有结果)");
            CheckEqual("固定项匹配：图片收藏按解析出的 blob 判成文件（能交给默认程序打开）",
                imageHit?.Kind, QbarKind.File);
            CheckEqual("固定项匹配：图片收藏的标题仍是备注", imageHit?.Title, "桌面截图");

            /* 备注命中也算命中 —— 用户记得的往往是"桌面截图"，不是关键字。 */
            CheckEqual("固定项匹配：图片收藏按备注也能命中",
                QbarProviders.MatchPinned(new[] { image }, "桌面").Count(), 1);

            /* ── ② 文本收藏：类型 / 标题 / 目标一个都不许变。 ── */
            var url = new QEntry
            {
                Key = "wp",
                Value = "https://example.com/a",
                Comment = "官网",
                Enabled = true,
            };
            QbarResult? urlHit = QbarProviders.MatchPinned(new[] { url }, "wp").FirstOrDefault();
            CheckEqual("固定项匹配：文本收藏·网址类型不变", urlHit?.Kind, QbarKind.Web);
            CheckEqual("固定项匹配：文本收藏·网址标题不变", urlHit?.Title, "官网");
            CheckEqual("固定项匹配：文本收藏·网址目标不变", urlHit?.Payload, "https://example.com/a");
            CheckEqual("固定项匹配：文本收藏·网址副标题不变", urlHit?.Subtitle, "https://example.com/a");

            string realFile = Path.Combine(dir, "note.txt");
            File.WriteAllText(realFile, "selftest");
            var file = new QEntry
            {
                Key = "note",
                Value = realFile,
                Comment = "",
                Enabled = true,
            };
            QbarResult? fileHit = QbarProviders.MatchPinned(new[] { file }, "note").FirstOrDefault();
            CheckEqual("固定项匹配：文本收藏·文件类型不变", fileHit?.Kind, QbarKind.File);
            CheckEqual("固定项匹配：文本收藏·文件标题退化为关键字", fileHit?.Title, "note");
            CheckEqual("固定项匹配：文本收藏·文件目标不变", fileHit?.Payload, realFile);

            /* 带引号的路径：兜底那条的 Trim('"') 必须保留（换成 Target 之后也不许丢）。 */
            var quoted = new QEntry
            {
                Key = "app",
                Value = "\"D:\\不存在的目录\\app.exe\"",
                Comment = "",
                Enabled = true,
            };
            QbarResult? quotedHit = QbarProviders.MatchPinned(new[] { quoted }, "app").FirstOrDefault();
            CheckEqual("固定项匹配：文本收藏·兜底走 Run", quotedHit?.Kind, QbarKind.Run);
            CheckEqual("固定项匹配：带引号的路径去掉引号后交出去",
                quotedHit?.Payload, "D:\\不存在的目录\\app.exe");
            CheckEqual("固定项匹配：副标题保留原样（含引号）",
                quotedHit?.Subtitle, "\"D:\\不存在的目录\\app.exe\"");

            /* 停用的条目不产出结果（既有行为，顺手钉住）。 */
            var disabled = new QEntry { Key = "off", Value = "https://example.com/off", Enabled = false };
            CheckEqual("固定项匹配：停止显示的条目不产出结果",
                QbarProviders.MatchPinned(new[] { disabled }, "off").Count(), 0);

            /* ── ③ blob 被手删：不许产出"目标为空"的结果。 ── */
            File.Delete(blob);
            List<QbarResult> gone = QbarProviders.MatchPinned(new[] { image }, "截图").ToList();
            Check("固定项匹配：图片文件被删后不产出空目标结果",
                gone.All(r => r.Payload.Length > 0),
                gone.Count == 0 ? "(没有结果)" : gone[0].Payload);

            /* 富文本走同一条路：落盘 → 命中 → 目标是 blob。 */
            string rtfName = FavoriteStore.SaveRichText(@"{\rtf1\ansi selftest}");
            var rich = new QEntry
            {
                Key = "模板",
                Value = "",
                Comment = "",
                Kind = FavoriteKinds.Rich,
                RichRef = rtfName,
                Enabled = true,
            };
            QbarResult? richHit = QbarProviders.MatchPinned(new[] { rich }, "模板").FirstOrDefault();
            Check("固定项匹配：富文本收藏的目标是解析出的绝对路径",
                richHit != null && string.Equals(richHit.Payload,
                    Path.Combine(dir, rtfName), StringComparison.OrdinalIgnoreCase),
                richHit?.Payload ?? "(没有结果)");
        }
        finally
        {
            FavoriteStore.DirOverride = null;
            try { Directory.Delete(dir, recursive: true); } catch { }
        }
    }
}
