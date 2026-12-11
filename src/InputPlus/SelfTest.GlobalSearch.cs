using System;
using System.Collections.Generic;
using System.Linq;
using InputPlus.Core.Qbar;
using InputPlus.Core.Search;
using InputPlus.Core.Settings;

namespace InputPlus;

/// <summary>
/// 自检：全局搜索（Ctrl+K）里 Qbar 固定项的说明行。
///
/// <para>
/// 改动的动机是一处"安静的空尾巴"：图片 / 富文本收藏的内容放在 <c>qbar\favorites</c> 里，
/// 条目本身只存文件名，<c>Value</c> 恒为空。说明行原来直接读 <c>Value</c>，
/// 于是渲染成 <c>Qbar · 固定 · </c> —— 用户看到一条**没有任何信息**的结果，
/// 点进去才发现它是张图。这类缺陷不会崩、不会报错，只能靠断言钉住。
/// </para>
///
/// <para>
/// 反向约束同样重要：文本条目占绝大多数，说明行必须**逐字节不变**。
/// 所以这里用 <see cref="Loc.F"/> 拼出完整期望串来断言，而不是用 Contains ——
/// "包含备注"这种写法放过一个多出来的空格。
/// </para>
/// </summary>
public static partial class SelfTest
{
    /// <summary>
    /// 文本条目不变 + 图片条目不再空尾巴 + 关键词补上二级目录。
    /// </summary>
    private static void TestGlobalSearchPinnedDetail()
    {
        var s = new AppSettings();
        s.Qbar.Pinned.Add(new QEntry { Key = "p1", Comment = "项目目录", Value = @"D:\a.txt" });
        s.Qbar.Pinned.Add(new QEntry { Key = "p2", Value = @"D:\a.txt" });
        s.Qbar.Pinned.Add(new QEntry
        {
            Key = "p3",
            Value = "",
            Kind = FavoriteKinds.Image,
            ImageRef = "x.png",
        });
        s.Qbar.Pinned.Add(new QEntry
        {
            Key = "p4",
            Value = "",
            Kind = FavoriteKinds.Image,
            ImageRef = "y.png",
            Comment = "工作照",
            Group = "工作",
            Dir2 = "2024",
        });

        List<GlobalHit> hits = GlobalSearch.Build(s, text => text);
        string prefix = Loc.T("Qbar · 固定");

        GlobalHit? Hit(string key) =>
            hits.FirstOrDefault(h => h.Kind == "Qbar" && h.Title == key);

        GlobalHit? withComment = Hit("p1");
        Check("全局搜索：文本条目（有备注）有结果", withComment != null, "没找到 p1");
        CheckEqual("全局搜索：文本条目（有备注）的说明行与改动前逐字节相同",
            withComment?.Detail, Loc.F("{0} · {1}", prefix, "项目目录"));

        GlobalHit? noComment = Hit("p2");
        Check("全局搜索：文本条目（无备注）有结果", noComment != null, "没找到 p2");
        CheckEqual("全局搜索：文本条目（无备注）退回内容，与改动前逐字节相同",
            noComment?.Detail, Loc.F("{0} · {1}", prefix, @"D:\a.txt"));

        GlobalHit? image = Hit("p3");
        Check("全局搜索：图片收藏有结果", image != null, "没找到 p3");
        Check("全局搜索：图片收藏的说明行写出了「图片」",
            image != null && image.Detail.Contains(Loc.T("图片"), StringComparison.Ordinal),
            image?.Detail ?? "(没有结果)");
        Check("全局搜索：图片收藏的说明行不再以「· 」结尾（不再空尾巴）",
            image != null && !image.Detail.TrimEnd().EndsWith("·", StringComparison.Ordinal),
            image?.Detail ?? "(没有结果)");
        Check("全局搜索：图片收藏的说明行不含数据目录的绝对路径",
            image != null && image.Detail.IndexOf(@":\", StringComparison.Ordinal) < 0,
            image?.Detail ?? "(没有结果)");

        GlobalHit? grouped = Hit("p4");
        Check("全局搜索：分组里的图片收藏有结果", grouped != null, "没找到 p4");
        Check("全局搜索：关键词补上了二级目录（否则目录名搜不到）",
            grouped != null && grouped.Keywords != null &&
            grouped.Keywords.Contains("2024", StringComparison.Ordinal),
            grouped?.Keywords ?? "(空)");
        Check("全局搜索：关键词仍然带着备注",
            grouped != null && grouped.Keywords != null &&
            grouped.Keywords.Contains("工作照", StringComparison.Ordinal),
            grouped?.Keywords ?? "(空)");
    }
}
