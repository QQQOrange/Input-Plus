using System.Collections.Generic;

namespace InputPlus.Core.Bar;

/// <summary>
/// 划词横条上的一个引擎。
///
/// 字段与 <c>Quick Achieve 源代码/ui/data/engines.json</c> 的
/// <c>categories[].engines[]</c> 一一对应（见 <c>tools/convert-qa-engines.py</c>），
/// 只有 <see cref="Category"/> 是转换时补进去的冗余字段。**不要**为了"看起来更面向对象"
/// 而改名或合并 —— 那 777 条数据是脚本产出的，两边字段名一旦分叉，
/// 下次重转就得手工对轴，而它一天要重转好几次。
/// </summary>
public sealed class BarEngineItem
{
    /// <summary>显示名，也是"最近用过"和 <see cref="BarSettings.Items"/> 里存的那个键。</summary>
    public string Name { get; set; } = "";

    /// <summary>
    /// 目标地址。<see cref="Kind"/> 为 <c>search</c> 时其中含 <c>%s</c> 占位；
    /// <c>open</c> 时是完整网址；<c>hotkey</c> 时为空串（那种条目根本没有网址）。
    /// </summary>
    public string Url { get; set; } = "";

    /// <summary>
    /// <c>search</c>（用选中文字搜）/ <c>open</c>（直接打开）/ <c>hotkey</c>（快捷键动作），
    /// 以及这一版新增的三个"动作"：<c>ocr</c> / <c>translate</c> / <c>imgsearch</c>。
    ///
    /// 用字符串而不是 enum：这份表是脚本从 QA 转出来的，多一个未知 kind 时
    /// 应当"点上去没反应并记一行日志"，而不是让整个 JSON 反序列化直接炸掉。
    /// </summary>
    public string Kind { get; set; } = "search";

    /// <summary>图标文件名（如 <c>百度.webp</c>）。空串 = 这条没有图标，画字母徽标。</summary>
    public string IconFile { get; set; } = "";

    /// <summary>
    /// 图标在按钮里的内缩比例（QA 原字段，0.84 = 图标占 84% 边长）。
    /// 有些图标自带宽白边，不缩一点会显得比别的"大一圈"。
    /// </summary>
    public double Inset { get; set; } = 1.0;

    /// <summary>所属分类标题（"网页" / "AI 工具" …）。设置页按它分组。</summary>
    public string Category { get; set; } = "";

    /// <summary>QA 原始的 iconify 地址。v1 不联网取，只留着免得以后要重转一次表。</summary>
    public string RawIconUrl { get; set; } = "";

    /// <summary>
    /// <see cref="Kind"/> 为 <c>hotkey</c> 时的键位描述（如 <c>win+shift+s</c>）。
    /// v1 没有快捷键登记表，<see cref="BarExecutor"/> 只会记一行日志并返回 false。
    /// </summary>
    public string Hotkey { get; set; } = "";

    /// <summary>别名（拼音 / 英文 / 俗称）。v1 不用，留着免得重转表。</summary>
    public List<string> Alias { get; set; } = new();

    /// <summary>是不是"拿选中文字去搜"这一类。</summary>
    public bool IsSearch => string.Equals(Kind, "search", StringComparison.OrdinalIgnoreCase);

    /// <summary>是不是"直接打开网址"这一类。</summary>
    public bool IsOpen => string.Equals(Kind, "open", StringComparison.OrdinalIgnoreCase);

    /// <summary>是不是"快捷键动作"这一类。</summary>
    public bool IsHotkey => string.Equals(Kind, "hotkey", StringComparison.OrdinalIgnoreCase);

    /// <summary>是不是"识别截图"这个动作（弹框选图 → ipqa_ocr → 结果窗）。</summary>
    public bool IsOcr => string.Equals(Kind, "ocr", StringComparison.OrdinalIgnoreCase);

    /// <summary>是不是"翻译选中文字"这个动作。</summary>
    public bool IsTranslate => string.Equals(Kind, "translate", StringComparison.OrdinalIgnoreCase);

    /// <summary>是不是"以图搜图"这个动作（弹框选图 → ipqa_imgsearch → 浏览器）。</summary>
    public bool IsImgSearch => string.Equals(Kind, "imgsearch", StringComparison.OrdinalIgnoreCase);

    /// <summary>三个"动作"类条目之一（它们没有 <c>Url</c>，靠 <c>Core.Qa</c> 干活）。</summary>
    public bool IsAction => IsOcr || IsTranslate || IsImgSearch;

    /// <summary>
    /// 能不能在当前状态下执行：search 必须有 %s（否则拼出来的 URL 会把文字丢掉），
    /// open 必须有非空 URL。
    ///
    /// <b>三个动作类一律 true</b>：它们没有 <c>Url</c>（也不需要），
    /// 若沿用"看 Url"的旧判据会被界面灰掉 —— 表现为"新加的三个动作全是灰的"，
    /// 而这跟"引擎不可用"长得一模一样，极容易被当成功能没做。
    ///
    /// 这个判断只用于**界面上灰掉**和自检，不能拿来当"数据有问题"的依据 ——
    /// QA 里确实有几条 open 只有名字没有网址（那些是"首页"占位）。
    /// </summary>
    public bool CanRun
        => IsAction
           || (IsSearch ? Url.Contains("%s", StringComparison.Ordinal) : IsOpen && Url.Length > 0);

    /// <summary>首字符（字母徽标用）。取第一个非空白字符，全是空白就是 '#'。</summary>
    public string Initial
    {
        get
        {
            foreach (char c in Name)
            {
                if (!char.IsWhiteSpace(c)) return char.ToUpperInvariant(c).ToString();
            }
            return "#";
        }
    }

    public override string ToString() => Name;
}
