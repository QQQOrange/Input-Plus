using System;
using System.Collections.Generic;

namespace InputPlus.Core.Bar;

/// <summary>
/// 用户自建的引擎定义（P0-6 的<b>数据</b>那一半；录入界面留给 T04c）。
///
/// <para>
/// <b>只存自定义</b>：内置引擎在 <c>Assets/bar-engines.json</c> 里（只读，一个字节都不改），
/// 由 <see cref="BarCatalog"/> 加载。这里落盘的是"用户自己加的那几条" ——
/// 两者在运行时由 <see cref="BarEntries.Resolve"/> 合成同一个
/// <see cref="BarEngineItem"/>，于是渲染/执行管线一行都不用改。
/// </para>
///
/// <para>
/// <b>为什么要独立于 <see cref="BarEngineItem"/></b>：那份 777 条是脚本从 Quick Achieve
/// 转出来的表，字段名一旦分叉，下次重转就要手工对轴（<see cref="BarEngineItem"/>
/// 顶部注释写过这条纪律）。用户可写的东西必须有自己的类型、自己的默认值、
/// 自己的清洗函数（<see cref="BarEntries.Normalize(BarSettings?)"/>），
/// 才不会把"用户改过的值"和"数据文件里的原值"混成一份。
/// </para>
///
/// <para>
/// <b>唯一性由 <see cref="Id"/> 保证，不靠 <see cref="Name"/></b>：显示名允许重名
/// （用户完全可以有两个"搜索"分指百度和必应），但 <see cref="BarSettings.Items"/>
/// 里存的是 id，所以重名不会让布局变成"两格指向同一条"。
/// </para>
/// </summary>
public sealed class EngineDef
{
    /// <summary>
    /// 稳定 id，形如 <c>c:baidu-map</c>（前缀由 <see cref="BarEntries"/> 补，见
    /// <see cref="BarEntries.NewId"/>）。**一经生成永不变**（改名字/改地址都不改 id），
    /// 否则用户横条上那一格会在下一次保存里消失。
    /// </summary>
    public string Id { get; set; } = "";

    /// <summary>显示名（键帽和悬停提示上的字）。允许重名。</summary>
    public string Name { get; set; } = "";

    /// <summary>
    /// <c>search</c>（拿选中文字去搜）/ <c>open</c>（直接打开）/ <c>hotkey</c>（发一串键）。
    /// 与 <see cref="BarEngineItem.Kind"/> 是<b>同一套词</b> —— 合成时原样搬过去，
    /// 执行侧不需要第二套分派。
    /// </summary>
    public string Kind { get; set; } = "search";

    /// <summary><c>search</c> 必含 <c>%s</c>；<c>open</c> 是完整地址；<c>hotkey</c> 为空。</summary>
    public string Url { get; set; } = "";

    /// <summary>
    /// <c>hotkey</c>：键位文本，如 <c>ctrl+shift+k</c>。写法与
    /// <c>Core/Actions/CustomKeyRunner</c> 的规范一致（T02 的
    /// <c>BarHotkeyCatalog</c> 负责规整与发送；本次只搬运，不执行）。
    /// </summary>
    public string Keys { get; set; } = "";

    /// <summary>
    /// <c>hotkey</c>：先把这个程序拉起来再发键（空 = 直接发给当前前台窗口）。
    ///
    /// 为什么需要它：一批 QA 快捷键（如"重开标签页"）只在某个程序里才有意义，
    /// 用户希望点一下 = 拉起来 + 发键。合成时搬到
    /// <see cref="BarEngineItem.AppPath"/>。
    /// </summary>
    public string Path { get; set; } = "";

    /// <summary>
    /// <c>&lt;数据目录&gt;\qa\icons\</c> 下的<b>文件名</b>（不是路径）。
    /// 空 = 画字母徽标。只存文件名与 <see cref="BarSettings.IconOverrides"/> 同一个理由：
    /// 数据目录搬家之后路径会失效，文件名不会。
    /// </summary>
    public string IconFile { get; set; } = "";

    /// <summary>图标内缩（0.6~1.0），语义同 <see cref="BarEngineItem.Inset"/>。</summary>
    public double Inset { get; set; } = 1.0;

    /// <summary>设置页分组标题。默认「自定义」。</summary>
    public string Category { get; set; } = "自定义";

    /// <summary>别名（Qbar / 搜索面板用）。</summary>
    public List<string> Alias { get; set; } = new();

    /// <summary>
    /// 来源：<c>custom</c>（用户自建，默认）/ <c>builtin</c>（从内置复制改出来的）。
    ///
    /// 为什么留这一个字段：设置页"自定义"分组里要能区分"我抄了一个百度再改了地址"
    /// 和"我从零建的"，否则用户看到两条同名条目完全无法判断哪条是原版。
    /// 它<b>不参与</b>任何解析路径 —— <see cref="BarEntries.ResolveOne"/> 只认
    /// <see cref="Id"/>，两种来源的条目在横条上完全等价。
    /// </summary>
    public string Source { get; set; } = "custom";

    /// <summary>
    /// 深拷贝。设置页"取消"回滚靠它（副本里的编辑绝不能漏回活对象），
    /// 也和 <see cref="BarSettings.Clone"/> 那条手写兜底路径配套 ——
    /// 本仓已经因为 <see cref="BarSettings.GridPages"/> 漏拷出过事故。
    /// </summary>
    public EngineDef Clone() => new()
    {
        Id = Id ?? "",
        Name = Name ?? "",
        Kind = Kind ?? "search",
        Url = Url ?? "",
        Keys = Keys ?? "",
        Path = Path ?? "",
        IconFile = IconFile ?? "",
        Inset = Inset,
        Category = Category ?? "",
        /* 列表必须 new：共享同一个实例的话"取消"等于没取消。 */
        Alias = new List<string>(Alias ?? new List<string>()),
        Source = Source ?? "custom",
    };

    public override string ToString() => Name;

    /// <summary>Kind 是否属于 {search, open, hotkey}（大小写敏感，与数据文件一致）。</summary>
    internal static bool IsKnownKind(string? kind)
        => kind is "search" or "open" or "hotkey";

    /// <summary>Kind 归一：不认识的一律当 <c>search</c>（与 <see cref="BarEngineItem.Kind"/> 的容错口径一致）。</summary>
    internal static string NormalizeKind(string? kind)
        => IsKnownKind(kind) ? kind! : "search";

    /// <summary>合法的 id 形状：<c>c:</c> 或 <c>g:</c> 前缀 + 只含 <c>[a-z0-9-]</c>。</summary>
    internal static bool IsWellFormedId(string? id)
    {
        if (string.IsNullOrEmpty(id) || id.Length < 3) return false;
        if (!id.StartsWith("c:", StringComparison.Ordinal) &&
            !id.StartsWith("g:", StringComparison.Ordinal)) return false;

        for (int i = 2; i < id.Length; i++)
        {
            char c = id[i];
            bool ok = (c >= 'a' && c <= 'z') || (c >= '0' && c <= '9') || c == '-';
            if (!ok) return false;
        }
        return true;
    }
}
