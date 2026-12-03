using System;
using System.Collections.Generic;
using System.IO;
using InputPlus.Core.Qbar;

namespace InputPlus;

/// <summary>
/// 自检：收藏的排序与"永远不给出全空表单"两条规则。
///
/// 为什么要单独钉：
///   · 排序错不会崩，只会让用户"每次都要找一下"，属于不跑起来看不出来的退化；
///   · 解析兜底错的时候，用户看到的是**一张什么都填不上的对话框**（12-03 WorkBuddy 现场），
///     而这类"读不到"只可能在某些进程/权限组合下出现，人工回归很难覆盖。
/// </summary>
public static partial class SelfTest
{
    /// <summary>收藏热度：次数为主、最近用过的加成、同分保持原顺序。</summary>
    private static void TestFavoriteHeat()
    {
        string dir = Path.Combine(Path.GetTempPath(), "ip-fav-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            FavoriteUsage.PathOverride = dir;

            /* 三条：A 用 1 次、B 用 3 次、C 从没用过。 */
            FavoriteUsage.Record(@"D:\a.txt");
            for (int i = 0; i < 3; i++) FavoriteUsage.Record(@"D:\b.txt");

            Check("收藏排序：用过的分数高于没用过的",
                FavoriteUsage.Score(@"D:\b.txt") > FavoriteUsage.Score(@"D:\c.txt"));
            Check("收藏排序：次数多的分数更高",
                FavoriteUsage.Score(@"D:\b.txt") > FavoriteUsage.Score(@"D:\a.txt"));

            var items = new List<string> { @"D:\c.txt", @"D:\a.txt", @"D:\b.txt" };
            List<string> ordered = FavoriteUsage.OrderByHeat(items, x => x);
            CheckEqual("收藏排序：最常用的排第一", ordered[0], @"D:\b.txt");

            /* 同分稳定性：三条都没用过时，顺序必须和传入顺序完全一致。 */
            var cold = new List<string> { "z", "m", "a" };
            List<string> coldOrdered = FavoriteUsage.OrderByHeat(cold, x => "none-" + x);
            Check("收藏排序：同分时保持原顺序",
                coldOrdered[0] == "z" && coldOrdered[1] == "m" && coldOrdered[2] == "a");

            /* 大小写/引号归一：同一个路径的不同写法必须累计到同一条。 */
            FavoriteUsage.Record("\"D:\\b.txt\"");
            CheckEqual("收藏排序：路径写法归一后继续累计", FavoriteUsage.Score(@"D:\b.txt") > 30, true);

            FavoriteUsage.Flush();
            Check("收藏排序：热度能落盘", File.Exists(Path.Combine(dir, "favorites-usage.json")));
        }
        finally
        {
            FavoriteUsage.PathOverride = null;
            try { Directory.Delete(dir, recursive: true); } catch { }
        }
    }

    /// <summary>
    /// 解析兜底：读不到 exe / 读不到网址时，也必须给出**非空**的备注与关键字。
    /// 这条对应"点收藏之后对话框一片空白、存进去的条目也没有内容"。
    /// </summary>
    private static void TestFavoriteDraftNeverBlank()
    {
        /* ① 程序：exe 读不到（提权窗口），窗口标题也读不到 → 至少要有占位名。 */
        var appTarget = new FavoriteTarget
        {
            Source = FavoriteSource.Application,
            ExePath = "",
            ProcessName = "workbuddy.exe",
            WindowTitle = "",
        };
        FavoriteDraft appDraft = FavoriteResolver.Resolve(appTarget, Array.Empty<string>());
        Check("收藏兜底：程序读不到 exe 时备注不为空", appDraft.Comment.Trim().Length > 0, appDraft.Comment);
        Check("收藏兜底：程序读不到 exe 时关键字不为空", appDraft.Keyword.Trim().Length > 0, appDraft.Keyword);

        /* ② 网页：地址读不到、标题也读不到 → 用进程名兜底，不能留空表。 */
        var webTarget = new FavoriteTarget
        {
            Source = FavoriteSource.Browser,
            ExePath = @"D:\software\Workbuddy\WorkBuddy.exe",
            ProcessName = "workbuddy.exe",
            WindowTitle = "",
        };
        FavoriteDraft webDraft = FavoriteResolver.Resolve(webTarget, Array.Empty<string>());
        Check("收藏兜底：网页读不到地址时备注不为空", webDraft.Comment.Trim().Length > 0, webDraft.Comment);
        Check("收藏兜底：网页读不到地址时关键字不为空", webDraft.Keyword.Trim().Length > 0, webDraft.Keyword);
    }
}
