using System;
using System.Collections.Generic;

namespace InputPlus.Core.Bar;

/// <summary>
/// 一个「网格页」：一个名字 + 这一页上摆哪些引擎。
///
/// 与 <see cref="BarSettings.Items"/> 是**两套独立内容**（Quick Achieve 也是两套：
/// 横条读 <c>bar_list</c>、网格页读 <c>grid_pages</c>）。用户在设置里把某一页配成
/// 常用工具、把横条配成"划词时最常用的四个"，两边互不影响 —— 混成一份的话，
/// 改横条就等于改网格，反过来也一样。
///
/// 名字是**主键**：按应用绑定（<see cref="GridAppRule.Page"/>）和默认页
/// （<see cref="BarSettings.GridDefault"/>）都按名字指。用名字而不是下标，
/// 是因为下标会在"删掉中间一页"时让后面所有绑定整体错位一格 —— 那种错用户
/// 只会看到"突然换了页"，找不出原因。
/// </summary>
public sealed class GridPage
{
    /// <summary>页名。空名的页在 <see cref="BarSettings.EnsureDefaults"/> 里会被丢掉。</summary>
    public string Name { get; set; } = "";

    /// <summary>这一页摆的引擎名（与 <see cref="BarSettings.Items"/> 同一个命名空间）。</summary>
    public List<string> Items { get; set; } = new();

    /* ── 布局（T03）────────────────────────────────────────────────────────
     *
     * 五个字段的**唯一约定**：0 = 用今天的行为（<see cref="PanelChunker"/> 那套
     * "按面板宽度算列数、格子高 32、间距 4、圆角跟主题"）。
     *
     * 为什么 0 当哨兵而不是 nullable：老配置（这个版本之前的 settings.json）
     * 里这五个键根本不存在，反序列化出来就是 0 —— 于是"没设过"与"设成默认"
     * 天然是同一条路，不需要任何迁移代码，也不会在保存时多写五个键
     * （`int` 的 0 会写出去，但读回来仍是 0，语义不变）。
     */

    /// <summary>
    /// 每行几格。<c>&gt; 0</c> → 按列数切行（<see cref="PanelChunker.Chunk{T}"/>）；
    /// <c>0</c> → 交给 <see cref="GridPageLayout"/> 按宽度算。
    /// </summary>
    public int Cols { get; set; }

    /// <summary>
    /// 要几行。<b>只在 <see cref="Cols"/> 为 0 时生效</b> —— 语义是"我要 2 行，
    /// 每行几格你自己算"（<c>ceil(条数 / 行数)</c>）。
    /// 两者都写的时候按 <see cref="Cols"/> 走，因为"一行几颗"是更硬的约束：
    /// 行数可以由它推出来，反过来推不出唯一的列数。
    /// </summary>
    public int Rows { get; set; }

    /// <summary>
    /// 格子高（DIP）。同时映射到 <see cref="PanelChunker.ColumnsFor"/> 的
    /// <c>minCellWidth</c> —— 格子越高，一屏能放下的列数越少，两个数不能各算一套。
    /// </summary>
    public int CellSize { get; set; }

    /// <summary>格子之间的间距（横竖同值）。映射到 <c>ColumnsFor</c> 的 <c>gap</c>。</summary>
    public int Gap { get; set; }

    /// <summary>格子圆角半径。<c>0</c> = 跟主题里的 <c>Radius.Cell</c>。</summary>
    public int Corner { get; set; }

    /// <summary>
    /// 深拷贝（设置页"取消"要靠它回滚，绝不能共享同一个 List 实例）。
    ///
    /// ⚠ <b>新加字段必须同步加到这里</b>：<see cref="BarSettings.Clone"/> 的兜底路径
    /// （JSON 往返失败时）逐页调它，漏一个的症状是"点一次取消，刚调好的行列全回去了"。
    /// </summary>
    public GridPage Clone() => new()
    {
        Name = Name,
        Items = new List<string>(Items ?? new List<string>()),
        Cols = Cols,
        Rows = Rows,
        CellSize = CellSize,
        Gap = Gap,
        Corner = Corner,
    };

    /// <summary>
    /// 把五个布局字段夹进合法区间。<b>幂等、不抛</b>，由
    /// <see cref="BarSettings.EnsureDefaults"/> 逐页调用。
    ///
    /// 只夹非 0：0 是"没设过"这个语义本身，把它夹成 32 就等于替用户做了决定，
    /// 还会写进他的配置文件（与 <see cref="BarSettings.PanelWidth"/> 同一条纪律）。
    /// </summary>
    internal void SanitizeLayout()
    {
        Cols = Cols <= 0 ? 0 : System.Math.Clamp(Cols, 1, GridPageLayout.MaxColumns);
        Rows = Rows <= 0 ? 0 : System.Math.Clamp(Rows, 1, GridPageLayout.MaxRows);
        /* 格子高 20 是"图标 20 刚好贴着"的下限；120 再大就一屏只剩一颗。
         * 手改 json 塞 int.MaxValue 进来会让窗口布局算出 NaN 宽度。 */
        CellSize = CellSize <= 0 ? 0 : System.Math.Clamp(CellSize, 20, 120);
        Gap = Gap <= 0 ? 0 : System.Math.Clamp(Gap, 1, 24);
        Corner = Corner <= 0 ? 0 : System.Math.Clamp(Corner, 1, 32);
    }
}

/// <summary>
/// 「哪个应用用哪一页」的一条绑定。
///
/// 与 <see cref="BarAppRule"/> 的区别：横条那边命中的是**一份列表**，
/// 网格页这边命中的是**一页的名字**。规则本身（通配、优先级、大小写）走同一套
/// <see cref="AppPattern"/>。
/// </summary>
public sealed class GridAppRule
{
    /// <summary>
    /// 小写 exe 名或含 <c>*</c> 的通配串，例如 <c>chrome.exe</c> / <c>*chrome*</c>。
    /// 空串 = 这条规则无效（加载时会被丢掉）。
    /// </summary>
    public string App { get; set; } = "";

    /// <summary>命中的页名。指向不存在的页时这条规则会被丢掉（见 EnsureDefaults）。</summary>
    public string Page { get; set; } = "";

    /// <summary>深拷贝。</summary>
    public GridAppRule Clone() => new()
    {
        App = App,
        Page = Page,
    };
}
