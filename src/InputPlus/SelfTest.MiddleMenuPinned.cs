using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using InputPlus.Core.Gestures;
using InputPlus.Core.Qbar;
using InputPlus.Core.Scripting;
using InputPlus.Core.Settings;

namespace InputPlus;

/// <summary>
/// 自检：附加菜单（中键菜单）里的固定项按用户的两级目录分层。
///
/// <para>
/// 这一组盯的是三件互相牵制的事，少钉一条就会互相踩：
/// <list type="number">
///   <item><b>默认分组的条目一条都不能动</b> —— 老配置里根本没有"组"这一维，
///         这些用户在菜单里必须看不出任何变化（位置最前、顺序还是原来那一次热度序）；</item>
///   <item><b>有组名的条目变成一个二级菜单父项</b> —— 树里建的两级目录在菜单里要看得见，
///         但父项只占一格，子项不许占顶层格；</item>
///   <item><b>组内顺序是用户的手排顺序</b> —— 组内不再套一次热度排序。</item>
/// </list>
/// </para>
///
/// 全部离线：只喂 <see cref="AppSettings"/>，不建窗口、不弹菜单。
/// </summary>
public static partial class SelfTest
{
    /// <summary>造一条勾了「附加菜单」的收藏（自检专用，路径一律是假路径）。</summary>
    private static QEntry Pin(string value, string group = "", string dir2 = "",
        int sortIndex = 0, long sortStamp = 0) => new()
    {
        Key = Path.GetFileNameWithoutExtension(value),
        Value = value,
        Group = group,
        Dir2 = dir2,
        ShowInMiddleMenu = true,
        SortIndex = sortIndex,
        SortStamp = sortStamp,
    };

    /// <summary>
    /// 三条默认分组 + 两条「工作」：顶层 = 3 条平铺 + 1 个父项，父项下 2 条，一条不少。
    ///
    /// 判据写成"顶层条目数"和"父项子项数"两个独立数字，是因为这里的失效方式有两种，
    /// 而且互相掩盖：只数总条目数，分组把子项吞掉时数量仍然对得上（少 2 多 2 恰好抵消）；
    /// 只看父项，平铺的那三条被顺手折进默认组也看不出来。
    /// </summary>
    private static void TestMiddleMenuPinnedGroups()
    {
        var s = new AppSettings { MiddleClickMenuEnabled = true };
        s.Qbar.Pinned.Add(Pin(@"D:\自检\a.txt"));
        s.Qbar.Pinned.Add(Pin(@"D:\自检\b.txt"));
        s.Qbar.Pinned.Add(Pin(@"D:\自检\c.txt"));
        s.Qbar.Pinned.Add(Pin(@"D:\自检\d.txt", group: "工作"));
        s.Qbar.Pinned.Add(Pin(@"D:\自检\e.txt", group: "工作"));

        GestureMenuDef def = MiddleMenuPolicy.Build(s);

        /* 这一份设置里没有历史记录、没有命令，所以顶层 = 固定项 + 「打开设置」。 */
        CheckEqual("中键菜单分组：顶层只有固定项和打开设置", def.Items.Count, 5);
        CheckEqual("中键菜单分组：默认分组的三条仍然是平铺的三条",
            def.Items.Count(i => i.Action == "openFile"), 3);
        CheckEqual("中键菜单分组：默认分组的三条顺序就是设置里的顺序",
            string.Join(",", def.Items.Where(i => i.Action == "openFile").Select(i => i.Arg)),
            @"D:\自检\a.txt,D:\自检\b.txt,D:\自检\c.txt");

        GestureMenuItem? work = def.Items.FirstOrDefault(i => i.Title == "工作");
        Check("中键菜单分组：有组名的条目变成一个父项", work != null, "没找到「工作」");
        CheckEqual("中键菜单分组：父项自己不带动作", work?.Action, "");
        CheckEqual("中键菜单分组：父项用文件夹字形", work?.Glyph, "\uE8B7");
        CheckEqual("中键菜单分组：父项下是该组的全部条目", work?.Children.Count, 2);

        /* 一条不少：5 条收藏的内容目标都还能在菜单里找到（3 平铺 + 2 子项）。 */
        var seen = def.Items.Where(i => i.Action == "openFile").Select(i => i.Arg)
            .Concat(work?.Children.Select(c => c.Arg) ?? Enumerable.Empty<string>())
            .ToList();
        CheckEqual("中键菜单分组：五条收藏一条不少", seen.Count, 5);
        Check("中键菜单分组：五条收藏的目标都对得上",
            new[] { "a", "b", "c", "d", "e" }.All(x =>
                seen.Any(arg => arg.EndsWith(x + ".txt", StringComparison.OrdinalIgnoreCase))),
            string.Join(",", seen));

        Check("中键菜单分组：最后一条仍然是打开设置",
            def.Items.Count > 0 && def.Items[^1].Action == "openSettings",
            def.Items.Count == 0 ? "空" : def.Items[^1].Action);

        /* 父项不占子项的格：把默认分组塞满到上限附近，组仍然在、子项仍然齐。 */
        var full = new AppSettings { MiddleClickMenuEnabled = true };
        for (int i = 0; i < 7; i++) full.Qbar.Pinned.Add(Pin(@"D:\自检\f" + i + ".txt"));
        full.Qbar.Pinned.Add(Pin(@"D:\自检\g1.txt", group: "资料"));
        full.Qbar.Pinned.Add(Pin(@"D:\自检\g2.txt", group: "资料"));
        GestureMenuDef fullDef = MiddleMenuPolicy.Build(full);
        Check("中键菜单分组：顶层塞满时「打开设置」不会被挤掉",
            fullDef.Items.Any(i => i.Action == "openSettings"));
        Check("中键菜单分组：顶层塞满时组父项和它的子项都还在",
            fullDef.Items.Any(i => i.Title == "资料" && i.Children.Count == 2));
        Check("中键菜单分组：顶层条目数不超过上限",
            fullDef.Items.Count <= GestureMenuDef.MaxItems, fullDef.Items.Count.ToString());
    }

    /// <summary>
    /// 一个手动桶都没有时，默认分组的顺序必须与 <see cref="FavoriteUsage.OrderByHeat"/> 逐项相同。
    ///
    /// 判据是"同一个调用的输出"，不是"看起来一样"：这里故意先给第三条记 5 次热度，
    /// 让热度序（c 在最前）与设置里的原始顺序（a,b,c）**不同**——
    /// 如果哪天有人把 <see cref="FavoriteOrder.ArrangeForMenu"/> 换成别的排序、
    /// 或者分组代码顺手重排一遍，这条会立刻红；顺序碰巧一致时那种断言是测不出来的。
    /// </summary>
    private static void TestMiddleMenuPinnedHeatOrder()
    {
        string dir = Path.Combine(Path.GetTempPath(), "ip-menupin-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            FavoriteUsage.PathOverride = dir;

            var s = new AppSettings { MiddleClickMenuEnabled = true };
            s.Qbar.Pinned.Add(Pin(@"D:\自检\a.txt"));
            s.Qbar.Pinned.Add(Pin(@"D:\自检\b.txt"));
            s.Qbar.Pinned.Add(Pin(@"D:\自检\c.txt"));
            for (int i = 0; i < 5; i++) FavoriteUsage.Record(@"D:\自检\c.txt");

            /* 同一个调用、同一份入参顺序 —— 这就是"没排过时顺序不变"的结构性证据。 */
            List<QEntry> expected = FavoriteUsage.OrderByHeat(
                s.Qbar.Pinned.Where(p => p.ShowInMiddleMenu), p => p.Value);
            CheckEqual("中键菜单顺序：热度最高的那条确实不是原始顺序里的第一条",
                expected[0].Value, @"D:\自检\c.txt");

            GestureMenuDef def = MiddleMenuPolicy.Build(s);
            List<string> actual = def.Items
                .Where(i => i.Action == "openFile")
                .Select(i => i.Arg)
                .ToList();

            CheckEqual("中键菜单顺序：顶层顺序与 OrderByHeat 逐项相同",
                string.Join("|", actual), string.Join("|", expected.Select(p => p.Value)));
        }
        finally
        {
            FavoriteUsage.PathOverride = null;
            try { Directory.Delete(dir, recursive: true); } catch { }
        }
    }

    /// <summary>
    /// 组内顺序 = 用户的手排顺序（<c>SortIndex</c> 小的在前），热度不插队；<c>Dir2</c> 写进备注。
    ///
    /// 组内如果又套一次热度排序，用户拖出来的顺序会在"用了一次别的条目"之后被打乱 ——
    /// 那正是 T05 明确要避免的"最近常用插队"。
    /// </summary>
    private static void TestMiddleMenuPinnedGroupOrder()
    {
        long stamp = new DateTime(2026, 12, 11, 12, 0, 0, DateTimeKind.Utc).Ticks;

        var s = new AppSettings { MiddleClickMenuEnabled = true };
        /* 手排顺序是"第二条在前"，而它在设置里的物理位置在后 —— 两者不同才能测出来。 */
        QEntry second = Pin(@"D:\自检\后.txt", group: "工作", sortIndex: 2, sortStamp: stamp);
        QEntry first = Pin(@"D:\自检\前.txt", group: "工作", sortIndex: 1, sortStamp: stamp);
        s.Qbar.Pinned.Add(second);
        s.Qbar.Pinned.Add(first);
        s.Qbar.Pinned.Add(Pin(@"D:\自检\带目录.txt", group: "工作", dir2: "2024",
            sortIndex: 3, sortStamp: stamp));

        GestureMenuDef def = MiddleMenuPolicy.Build(s);
        GestureMenuItem? work = def.Items.FirstOrDefault(i => i.Title == "工作");
        CheckEqual("中键菜单组内顺序：三条都在组里", work?.Children.Count, 3);
        if (work is { Children.Count: 3 })
        {
            CheckEqual("中键菜单组内顺序：SortIndex 小的在前（1 那条）",
                work.Children[0].Arg, @"D:\自检\前.txt");
            CheckEqual("中键菜单组内顺序：SortIndex 大的在后（2 那条）",
                work.Children[1].Arg, @"D:\自检\后.txt");
            CheckEqual("中键菜单组内顺序：二级目录写进子项备注（不新开第三层菜单）",
                work.Children[2].Note, "2024");
            CheckEqual("中键菜单组内顺序：没有二级目录的子项备注为空",
                work.Children[0].Note, "");
            Check("中键菜单组内顺序：组内没有第三层菜单",
                work.Children.All(c => c.Children.Count == 0));
        }

        /* 反证：把同一份数据当"没排过"看（清掉手排标记），顺序必须回到热度序 ——
         * 说明上面那三条的顺序确实来自 SortIndex，而不是碰巧。 */
        foreach (QEntry e in s.Qbar.Pinned) { e.SortIndex = 0; e.SortStamp = 0; }
        GestureMenuDef plain = MiddleMenuPolicy.Build(s);
        GestureMenuItem? plainWork = plain.Items.FirstOrDefault(i => i.Title == "工作");
        CheckEqual("中键菜单组内顺序：清掉手排标记后回到设置里的原始顺序（后.txt 在前）",
            plainWork?.Children.FirstOrDefault()?.Arg, @"D:\自检\后.txt");
    }
}
