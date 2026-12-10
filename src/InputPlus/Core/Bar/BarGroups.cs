using System;
using System.Collections.Generic;

namespace InputPlus.Core.Bar;

/// <summary>
/// 「更多引擎」面板的四大类。<see cref="Unknown"/> 只应出现在数据出错时
/// —— 自检会断言它为 0，于是"数据文件被改坏"这件事会先红在自检里，
/// 而不是变成"有几个引擎凭空不见了"。
/// </summary>
public enum BarEngineGroup
{
    /// <summary>网页类（点下去会离开当前程序）。</summary>
    Web,

    /// <summary>本机软件（应用搜索 / 应用直达 / 常用软件）。</summary>
    App,

    /// <summary>快捷键动作。</summary>
    Hotkey,

    /// <summary>三个本地动作（文字识别 / 翻译 / 识图）。不在 777 条之内。</summary>
    Action,

    /// <summary>分类名不在查表里 —— 数据出问题的信号，**不静默塞进网页**。</summary>
    Unknown,
}

/// <summary>
/// 27 个分类 → 四大类的映射，以及四类的计数。
///
/// ## 为什么判定只看分类名，不看 <c>Kind</c>
///
/// 网页类里既有 <c>search</c> 也有 <c>open</c>，软件类里 <c>appsearch</c> 与
/// <c>appopen</c> 也是两回事 —— **只有分类名能唯一决定大类**。
/// 反例备忘：若按 <c>kind</c> 判，407 条 <c>open</c> 会被判成"网页"，
/// 而「应用」那 22 条 <c>appopen</c> 同样是 <c>open</c>，于是它们会跑进网页类，
/// 683 立刻变 705，自检当场红。
///
/// ## 计数是写死的验收口径
///
/// 683 / 68 / 26 与 23 / 3 / 1 是 PRD §4.1 核对过的数字。
/// <c>bar-engines.json</c> 一改，<see cref="Counts"/> 先红 —— 这正是我们要的：
/// 与其在界面上表现为"少了几条"，不如在自检里表现为"数据变了，请复核映射表"。
/// </summary>
public static class BarGroups
{
    /// <summary>
    /// 27 个分类标题 → 大类。**唯一的判定来源**，不要按 <see cref="BarEngineItem.Kind"/> 猜。
    /// 值里没有 <see cref="BarEngineGroup.Unknown"/>：找不到键才走兜底。
    /// </summary>
    public static IReadOnlyDictionary<string, BarEngineGroup> Map { get; } =
        new Dictionary<string, BarEngineGroup>(StringComparer.Ordinal)
        {
            // ── 网页：23 个分类 / 683 条 ──
            ["网页"] = BarEngineGroup.Web,
            ["AI 工具"] = BarEngineGroup.Web,
            ["知识"] = BarEngineGroup.Web,
            ["开发"] = BarEngineGroup.Web,
            ["翻译"] = BarEngineGroup.Web,
            ["地图"] = BarEngineGroup.Web,
            ["图片"] = BarEngineGroup.Web,
            ["音乐"] = BarEngineGroup.Web,
            ["视频"] = BarEngineGroup.Web,
            ["购物"] = BarEngineGroup.Web,
            ["游戏"] = BarEngineGroup.Web,
            ["网盘"] = BarEngineGroup.Web,
            ["学术"] = BarEngineGroup.Web,
            ["社交"] = BarEngineGroup.Web,
            ["新闻"] = BarEngineGroup.Web,
            ["词典"] = BarEngineGroup.Web,
            ["财经"] = BarEngineGroup.Web,
            ["学习"] = BarEngineGroup.Web,
            ["阅读"] = BarEngineGroup.Web,
            ["汽车"] = BarEngineGroup.Web,
            ["生活"] = BarEngineGroup.Web,
            /* 「工具」归网页而不是软件：这 31 条是"在线工具"（时间戳转换、短链、图床…），
             * 点下去是跳浏览器。用户的判断依据是"点下去会不会离开当前程序"，
             * 不是"它是不是工具"。 */
            ["工具"] = BarEngineGroup.Web,
            ["邮箱"] = BarEngineGroup.Web,

            // ── 软件：3 个分类 / 68 条 ──
            /* 「应用」归软件：这里的 kind 是 appsearch / appopen 语义（本机应用搜索 / 直达）。 */
            ["应用"] = BarEngineGroup.App,
            ["软件搜索"] = BarEngineGroup.App,
            ["常用软件"] = BarEngineGroup.App,

            // ── 快捷键：1 个分类 / 26 条 ──
            ["快捷键"] = BarEngineGroup.Hotkey,
        };

    /// <summary>
    /// 一条属于哪一类。
    ///
    /// 动作按 <see cref="BarEngineItem.IsAction"/> 先判 —— 它们的
    /// <see cref="BarEngineItem.Category"/> 是「动作」，而「动作」**刻意不在
    /// <see cref="Map"/> 里**：它不是一个真实分类（<c>BarCatalog.Categories</c> 里没有它），
    /// 混进查表会让"Map.Count == 27"这条断言失效。
    /// </summary>
    public static BarEngineGroup Of(BarEngineItem? item)
    {
        if (item == null) return BarEngineGroup.Unknown;
        if (item.IsAction) return BarEngineGroup.Action;
        if (BarCatalog.IsSeparator(item)) return BarEngineGroup.Unknown;
        return Map.TryGetValue(item.Category ?? "", out BarEngineGroup group)
            ? group
            : BarEngineGroup.Unknown;
    }

    /// <summary>
    /// 胶囊 / 分类标题上的文字。走 <see cref="BarStrings"/>，便于将来本地化。
    /// <see cref="BarEngineGroup.Unknown"/> 返回空串（不该有它的胶囊）。
    /// </summary>
    public static string PillTitle(BarEngineGroup group) => group switch
    {
        BarEngineGroup.Web => BarStrings.GroupWeb,
        BarEngineGroup.App => BarStrings.GroupApp,
        BarEngineGroup.Hotkey => BarStrings.GroupHotkey,
        BarEngineGroup.Action => BarStrings.GroupAction,
        _ => "",
    };

    /// <summary>
    /// 某一类下有哪些分类标题（按 <see cref="BarCatalog.Categories"/> 的原顺序）。
    ///
    /// 用途是自检与"点网页之后剩 23 个分类"这条验收；界面上的分组标题也是照这个顺序排的，
    /// 所以**不能**改成按字母序 —— 用户认的是他习惯的那个先后。
    /// </summary>
    public static IReadOnlyList<string> CategoryTitles(BarEngineGroup group)
    {
        var titles = new List<string>();
        foreach (BarCategory category in BarCatalog.Categories)
        {
            /* 空分类不发标题（PRD P1-4 的原话），判据与 <see cref="CategoryCounts"/> 一致 ——
             * 两处判据一旦分叉，"分类数 23" 和界面上能数出来的标题数就对不上。 */
            if (category.Items.Count == 0) continue;
            if (!Map.TryGetValue(category.Title, out BarEngineGroup mapped)) continue;
            if (mapped != group) continue;
            titles.Add(category.Title);
        }
        return titles;
    }

    /// <summary>
    /// 条目计数：(网页, 软件, 快捷键, 动作, 未知)。自检断 683 / 68 / 26 / 3 / 0。
    ///
    /// 数的是 <see cref="BarCatalog.Everything"/>（= 3 个动作 + 777 条），
    /// 因为面板可达的就是那 780 条 —— 用 <see cref="BarCatalog.All"/> 数的话
    /// 动作那三格永远对不上。
    /// </summary>
    public static (int Web, int App, int Hotkey, int Action, int Unknown) Counts()
    {
        int web = 0, app = 0, hotkey = 0, action = 0, unknown = 0;
        foreach (BarEngineItem item in BarCatalog.Everything)
        {
            switch (Of(item))
            {
                case BarEngineGroup.Web: web++; break;
                case BarEngineGroup.App: app++; break;
                case BarEngineGroup.Hotkey: hotkey++; break;
                case BarEngineGroup.Action: action++; break;
                default: unknown++; break;
            }
        }
        return (web, app, hotkey, action, unknown);
    }

    /// <summary>
    /// 分类计数：(网页, 软件, 快捷键)。自检断 23 / 3 / 1。
    ///
    /// 数的是 <see cref="BarCatalog.Categories"/> 里**真的有条目**的分类
    /// （空分类不该发胶囊 —— PRD P1-4 的原话），所以这里和
    /// <see cref="CategoryTitles"/> 用的是同一条判据。
    /// </summary>
    public static (int Web, int App, int Hotkey) CategoryCounts()
    {
        int web = 0, app = 0, hotkey = 0;
        foreach (BarCategory category in BarCatalog.Categories)
        {
            if (category.Items.Count == 0) continue;
            if (!Map.TryGetValue(category.Title, out BarEngineGroup mapped)) continue;
            switch (mapped)
            {
                case BarEngineGroup.Web: web++; break;
                case BarEngineGroup.App: app++; break;
                case BarEngineGroup.Hotkey: hotkey++; break;
            }
        }
        return (web, app, hotkey);
    }
}
