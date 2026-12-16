using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;

namespace InputPlus.Core.Scripting;

/// <summary>
/// 一段 Lua 脚本。
///
/// 存在设置文件里（<see cref="Settings.AppSettings.Scripts"/>），动作目录里
/// 每个脚本注册成一条「Lua 脚本」分类的动作，绑到按键、手势、宏里都行。
/// 脚本运行在独立线程上，拿到的 <c>ip</c> 表就是软件自己的功能入口
/// （发键、跑动作、开关窗口、读剪贴板、弹提示……），见 <see cref="LuaRunner"/>。
/// </summary>
public sealed class LuaScript
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N")[..8];

    public string Name { get; set; } = "新脚本";

    /// <summary>备注：写清楚这个脚本干什么，列表里显示成第二行。</summary>
    public string Comment { get; set; } = "";

    /// <summary>Lua 源码（Lua 5.2，MoonSharp）。</summary>
    public string Code { get; set; } = "";

    public bool Enabled { get; set; } = true;

    /// <summary>最近一次运行的结果（界面显示用，不参与序列化判断）。</summary>
    public string LastResult { get; set; } = "";

    public LuaScript Clone() => new()
    {
        Id = Id,
        Name = Name,
        Comment = Comment,
        Code = Code,
        Enabled = Enabled,
        LastResult = LastResult
    };

    public string DisplayName =>
        string.IsNullOrWhiteSpace(Name) ? "未命名脚本" : Name.Trim();
}

/// <summary>
/// 一个手势菜单（v1.5.0）。
///
/// 手势 / 按键触发它时，鼠标旁边弹出这一列条目；点哪条就执行哪条的动作。
/// 条目就是普通的（动作 ID + 参数），所以"菜单里放什么"和"按键能做什么"是同一套能力。
/// </summary>
public sealed class GestureMenuDef
{
    public const int MaxItems = 12;

    /// <summary>列数下限：1 = 一列（v1.9.38 之前的唯一形态）。</summary>
    public const int MinColumns = 1;

    /// <summary>
    /// 列数上限 8 —— 照 WGestures 2 的 <c>MenuCommand</c>（`MenuCommand.cs:50`：
    /// <c>Columns.Value = Math.Clamp(columns, 1, 8)</c>）。
    /// 再多的列在鼠标旁边那块地方没有意义，也别跟 1..9 快选抢直觉。
    /// </summary>
    public const int MaxColumns = 8;

    public string Id { get; set; } = Guid.NewGuid().ToString("N")[..8];

    public string Name { get; set; } = "手势菜单";

    /// <summary>菜单标题右边的小字（可空）。</summary>
    public string Hint { get; set; } = "";

    /// <summary>
    /// 排几列（v1.9.38，1..8）。默认 1 = **和以前一模一样**的一列：
    /// 老配置反序列化后拿到 1，界面一个像素都不变（见 <see cref="UseGridLayout"/>）。
    /// </summary>
    public int Columns { get; set; } = MinColumns;

    public List<GestureMenuItem> Items { get; set; } = new();

    /// <summary>不显示顶部的菜单名（附加菜单用：它弹出时什么都不写）。</summary>
    public bool HideTitle { get; set; }

    /// <summary>把列数夹回 1..8。输入处夹一次、读盘处再夹一次（理由见 <see cref="Normalize"/>）。</summary>
    public static int ClampColumns(int columns) => Math.Clamp(columns, MinColumns, MaxColumns);

    /// <summary>
    /// 编辑器输入框里的一串文字 → 合法列数；**解析不出来返回 null**（调用方什么都不做）。
    ///
    /// 抽成纯函数是为了让"输入处钳一次"这条也能被自检断言：窗口的 TextChanged 连线
    /// 在无界面环境里验不了，但"文字 → 列数"这一步可以（`SelfTest.Menu.cs`）。
    /// 顺手吃掉前后空白：用户复制粘贴带空格不该算"无效输入"。
    /// </summary>
    public static int? ParseColumns(string? text)
        => int.TryParse((text ?? "").Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out int n)
            ? ClampColumns(n)
            : null;

    /// <summary>
    /// 这一份菜单该不该按**网格**排。
    ///
    /// 判据只有一条：列数 &gt; 1。列数 = 1（含被夹回来的 0/负数）时**仍然走原来那一列
    /// ListBox** —— 升级后老用户看到的界面必须一个像素都不变，这是硬约束，
    /// 所以"要不要换排布"必须是一个能单独断言的纯函数，而不是散在渲染代码里的 if。
    /// </summary>
    public static bool UseGridLayout(int columns) => ClampColumns(columns) > 1;

    /// <summary>
    /// 真的排几列：不超过条目数（照 WGestures 2 的
    /// <c>items.Columns = Math.Min(val, list.Count)</c>，`MenuCommandWindow.xaml.cs:138`）。
    /// 3 列 5 项 = 2 行（3+2），不会出现"第 4 项自己占满一行右边空两格"的错位观感。
    /// </summary>
    public static int ColumnsFor(int columns, int itemCount)
    {
        if (itemCount <= 0) return MinColumns;
        return Math.Min(ClampColumns(columns), itemCount);
    }

    /// <summary>
    /// 把 <see cref="Columns"/> 拉回合法区间。
    ///
    /// ★ 为什么"输入处已经夹过了"这里还要再来一次：`Columns` 是这一版新加的字段，
    /// 老配置文件里根本没有它 —— 反序列化后是 0，而 0 不是合法列数；
    /// 手改过配置、或者从新版回退到老版再回来，也都不经过输入框。
    /// 两份钳位的道理同 `HoldDragJson` 里的 `SnapGap`：**入口会漏，读盘这一处才是兜底**。
    /// </summary>
    public void Normalize() => Columns = ClampColumns(Columns);

    public GestureMenuDef Clone() => new()
    {
        Id = Id,
        Name = Name,
        Hint = Hint,
        Columns = ClampColumns(Columns),
        HideTitle = HideTitle,
        Items = Items.Select(i => i.Clone()).ToList()
    };

    public string DisplayName =>
        string.IsNullOrWhiteSpace(Name) ? "未命名菜单" : Name.Trim();
}

/// <summary>手势菜单里的一条。</summary>
public sealed class GestureMenuItem
{
    public string Title { get; set; } = "";

    /// <summary>条目左侧的图标字形（Segoe MDL2 Assets 的字符，可空）。</summary>
    public string Glyph { get; set; } = "";

    /// <summary>
    /// 第二行小字（备注）。网址条目用它显示抓回来的网页标题；
    /// 空串时菜单里不占那一行，行高和以前一样。
    /// </summary>
    public string Note { get; set; } = "";

    /// <summary>
    /// 真实图标来源：磁盘路径（文件 / 文件夹 / 程序），或网址（取 favicon）。
    /// 为空时菜单回落到 <see cref="Glyph"/>，再回落到 1..9 的序号。
    /// </summary>
    public string IconPath { get; set; } = "";

    public string Action { get; set; } = "";

    public string Arg { get; set; } = "";

    /// <summary>
    /// 这一条现在能不能点（v1.5.1）。
    ///
    /// 只给**程序现拼的**菜单用：附加菜单顶部那两条「收藏当前文件 / 打开文件所在位置」
    /// 在前台是资源管理器、桌面、任务栏时要置灰 —— 那不是"某个程序打开了文件"。
    /// 用户自己配的菜单条目一律是 true（老菜单从设置里读进来也是 true，行为不变）。
    /// </summary>
    public bool Enabled { get; set; } = true;

    /// <summary>
    /// 非空 = 这一条是**二级菜单的父项**：鼠标悬停自动展开，自己不带动作。
    /// （中键菜单目前只有「历史记录」和「命令」两组走二级。）
    /// </summary>
    public List<GestureMenuItem> Children { get; set; } = new();

    public GestureMenuItem Clone() => new()
    {
        Title = Title,
        Glyph = Glyph,
        Note = Note,
        IconPath = IconPath,
        Action = Action,
        Arg = Arg,
        Enabled = Enabled,
        Children = Children.Select(c => c.Clone()).ToList()
    };
}
