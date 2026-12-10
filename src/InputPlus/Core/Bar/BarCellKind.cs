namespace InputPlus.Core.Bar;

/// <summary>
/// 面板格子右上角那颗角标的种类 —— 「这是个什么引擎」。
///
/// ## 为什么要有这个枚举（v1.8.16 第二轮，QA 指出）
///
/// 最早这里是三处裸字符串：<c>PanelCell.BadgeKind</c> 存 <c>"search"</c>，
/// <c>BarCellTile</c> 用 <c>GetProperty("BadgeKind")</c> 反射读，XAML 的
/// <c>DataTrigger</c> 再按字符串比一次。三处都是"字面量协议"：
///
///   · 把 <c>BadgeKind</c> 改名 → 反射读不到 → 静默返回空串 → 所有角标退成「搜」色，
///     编译 0 错误、自检 0 失败，只有人眼看深色主题才发现「开」和「键」变灰了；
///   · 把 <c>"hotkey"</c> 拼成 <c>"hotKey"</c> → 同上。
///
/// 改成枚举之后，改名 / 拼错都是**编译错误**。XAML 那边仍然需要一个字符串条件
/// （<c>DataTrigger</c> 比不了枚举），但那个字符串现在由 <see cref="BarCellKinds.Code"/>
/// 单点产出，不再是散落的字面量。
/// </summary>
public enum BarCellKind
{
    /// <summary>没有角标（三个内置动作：纠错 / 翻译 / 摘要）。</summary>
    None = 0,

    /// <summary>「搜」—— 走搜索引擎的引擎。</summary>
    Search,

    /// <summary>「开」—— 打开本机软件。</summary>
    Open,

    /// <summary>「键」—— 一条快捷键。</summary>
    Hotkey,
}

/// <summary>
/// 格子数据源的最小契约。
///
/// <see cref="InputPlus.UI.Controls.BarCellTile"/> 的 <c>Cell</c> 属性声明成
/// <see cref="object"/>（它属于 UI.Controls，不该反向引用 UI.Windows 里的面板模型）。
/// 但只要对方实现了这个接口，取 kind 就是强类型的 —— 不需要反射，也就没有
/// "改名后静默退化"这条路。
/// </summary>
public interface IBarCellModel
{
    /// <summary>这颗格子该画哪种角标。</summary>
    BarCellKind Kind { get; }
}

/// <summary><see cref="BarCellKind"/> 的三张映射表（越界一律回落到「搜」那一档的安全值）。</summary>
public static class BarCellKinds
{
    /// <summary>XAML <c>DataTrigger</c> 比得过的机器可读取值；<see cref="BarCellKind.None"/> 为空串。</summary>
    public const string CodeSearch = "search";

    /// <summary>「开」的机器可读取值。</summary>
    public const string CodeOpen = "open";

    /// <summary>「键」的机器可读取值。</summary>
    public const string CodeHotkey = "hotkey";

    /// <summary>
    /// 枚举 → 机器可读字符串（给 XAML 的 DataTrigger 用）。
    ///
    /// <see cref="BarCellKind.None"/> 返回空串而不是 <c>"none"</c>：模板里
    /// <c>&lt;DataTrigger Binding="{Binding BadgeKind}" Value=""&gt;</c> 才是「不画角标」。
    /// </summary>
    /// <param name="kind">角标种类。</param>
    /// <returns><c>search</c> / <c>open</c> / <c>hotkey</c> / 空串。</returns>
    public static string Code(BarCellKind kind)
    {
        return kind switch
        {
            BarCellKind.Search => CodeSearch,
            BarCellKind.Open => CodeOpen,
            BarCellKind.Hotkey => CodeHotkey,
            _ => "",
        };
    }

    /// <summary>
    /// 枚举 → 前景色资源键（<see cref="BarTokens.Keys"/> 里的那三个）。
    ///
    /// 三种色必须两两不同 —— 那是 P0-5 的可机械验证口径，见 <c>SelfTest.BarPanel.cs</c>。
    /// </summary>
    /// <param name="kind">角标种类。</param>
    /// <returns>资源键名。</returns>
    public static string ForegroundKey(BarCellKind kind)
    {
        return kind switch
        {
            BarCellKind.Open => BarTokens.Keys.KindOpenFg,
            BarCellKind.Hotkey => BarTokens.Keys.KindHotkeyFg,
            _ => BarTokens.Keys.KindSearchFg,
        };
    }

    /// <summary>
    /// 枚举 → 背景色资源键。XAML 的三种 <c>DataTrigger</c> 直接引用同一个键名，
    /// 这里保留一份是为了让"前后景成对"这件事在 C# 侧也能被断言（防止只改一半）。
    /// </summary>
    /// <param name="kind">角标种类。</param>
    /// <returns>资源键名。</returns>
    public static string BackgroundKey(BarCellKind kind)
    {
        return kind switch
        {
            BarCellKind.Open => BarTokens.Keys.KindOpenBg,
            BarCellKind.Hotkey => BarTokens.Keys.KindHotkeyBg,
            _ => BarTokens.Keys.KindSearchBg,
        };
    }
}
