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

    /// <summary>深拷贝（设置页"取消"要靠它回滚，绝不能共享同一个 List 实例）。</summary>
    public GridPage Clone() => new()
    {
        Name = Name,
        Items = new List<string>(Items ?? new List<string>()),
    };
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
