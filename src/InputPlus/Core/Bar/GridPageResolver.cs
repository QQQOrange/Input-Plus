using System;
using System.Collections.Generic;

namespace InputPlus.Core.Bar;

/// <summary>
/// 网格页的取值链：当前前台 exe → 命中哪条绑定 → 该显示哪一页。
///
/// 和 <see cref="BarAppRules"/> 一样是**纯函数**（唯一一次 Win32 查询在
/// <see cref="BarAppRules.CurrentAppName"/>），所以"命中 / 未命中 / 通配 / 兜底"
/// 全都能离线验。真正调用它的地方只有开网格页那一下。
///
/// 没有页的时候返回 <c>null</c>，调用方据此退回**旧行为**（勾选 = 在横条里）：
/// 老用户没建过页，开网格页看到的应当还是原来那一份，不能突然全空。
/// </summary>
internal static class GridPageResolver
{
    /// <summary>有没有建过页。false = 网格页沿用横条那份内容（旧行为）。</summary>
    internal static bool HasPages(BarSettings? bar) => bar?.GridPages is { Count: > 0 };

    /// <summary>按名字找页（忽略大小写、忽略首尾空白）。找不到返回 <c>null</c>。</summary>
    internal static GridPage? Find(BarSettings? bar, string? name)
    {
        if (bar?.GridPages == null || bar.GridPages.Count == 0) return null;

        string want = (name ?? "").Trim();
        if (want.Length == 0) return null;

        foreach (GridPage page in bar.GridPages)
        {
            if (page == null) continue;
            if (string.Equals((page.Name ?? "").Trim(), want, StringComparison.OrdinalIgnoreCase))
            {
                return page;
            }
        }
        return null;
    }

    /// <summary>
    /// 默认页（设置页里标 ★ 的那一页）。
    ///
    /// <see cref="BarSettings.GridDefault"/> 写着但那一页已经被删掉时，
    /// 退回**第一页**而不是返回 null —— 返回 null 会让网格页突然变成"没建页"的旧行为，
    /// 用户看到的是"我的页全都不见了"，比"默认页换了一页"严重得多。
    /// </summary>
    internal static GridPage? DefaultPage(BarSettings? bar)
    {
        if (bar?.GridPages == null || bar.GridPages.Count == 0) return null;

        return Find(bar, bar.GridDefault) ?? bar.GridPages[0];
    }

    /// <summary>
    /// 这一屏该用哪一页：
    ///   ① 命中绑定且那一页还在 → 用绑定那一页；
    ///   ② 否则 → 默认页（★）；
    ///   ③ 一页都没有 → <c>null</c>（调用方退回横条那份内容）。
    ///
    /// 绑定指向的页被删掉时**不报错也不崩**，直接落回默认页 —— 和横条那边
    /// "规则的 Items 被清空 → 弹默认列表"是同一个待遇。
    /// </summary>
    internal static GridPage? Resolve(BarSettings? bar, string? app)
    {
        if (!HasPages(bar)) return null;

        if (bar!.GridPerApp != null && bar.GridPerApp.Count > 0)
        {
            GridAppRule? rule = AppPattern.Choose(bar.GridPerApp, r => r.App, BarAppRules.NormalizeApp(app));
            if (rule != null)
            {
                GridPage? hit = Find(bar, rule.Page);
                if (hit != null) return hit;
            }
        }

        return DefaultPage(bar);
    }

    /// <summary>
    /// 同上，但直接给出"这一页有哪些引擎名"，省得调用方到处判空。
    /// <paramref name="page"/> 是命中的页（没有页时为 <c>null</c>）。
    /// </summary>
    internal static IReadOnlyList<string> ItemsFor(BarSettings? bar, string? app, out GridPage? page)
    {
        page = Resolve(bar, app);
        return page?.Items ?? (IReadOnlyList<string>)Array.Empty<string>();
    }

    /// <summary>
    /// 页名是否已经存在（新建 / 重命名时用来挡重名）。<paramref name="except"/> 用于重命名：
    /// 排除自己那一页，否则"名字没改就点确定"会被自己挡住。
    /// </summary>
    internal static bool NameTaken(BarSettings? bar, string? name, string? except = null)
    {
        if (bar?.GridPages == null) return false;

        string want = (name ?? "").Trim();
        if (want.Length == 0) return false;
        string skip = (except ?? "").Trim();

        foreach (GridPage page in bar.GridPages)
        {
            if (page == null) continue;
            string n = (page.Name ?? "").Trim();
            if (n.Length == 0) continue;
            if (skip.Length > 0 && string.Equals(n, skip, StringComparison.OrdinalIgnoreCase)) continue;
            if (string.Equals(n, want, StringComparison.OrdinalIgnoreCase)) return true;
        }
        return false;
    }
}
