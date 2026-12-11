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

    /* ── 以下是 v1.9.0 数据模型层（T01）新增的字段与计算属性 ──
     * **一个既有字段都没改名、没改类型**：这份类型既是 bar-engines.json 的反序列化
     * 目标，也是 12 处消费点的入参，动它就是动那条"每步都能编译"的纪律。 */

    /// <summary>
    /// 稳定 id。空 = 用 <see cref="Name"/>（内置条目**永远**为空，于是旧配置、
    /// 旧图标表、旧"最近用过"三张按名字索引的表完全不用迁移）。
    /// 自定义引擎是 <c>c:slug</c>，直达是 <c>g:xxxx</c>，两者都由
    /// <see cref="BarEntries"/> 填。
    /// </summary>
    public string Id { get; set; } = "";

    /// <summary>
    /// 来源：<c>""</c> = 内置（含三个动作与分隔线）/ <c>custom</c> = 自定义引擎 /
    /// <c>go</c> = 智能直达。
    ///
    /// **运行期算出来的，不落盘** —— 它只描述"这一条是从哪张表合成的"，
    /// 而落盘的永远是 <see cref="BarSettings.Items"/> 里那个 token。
    /// </summary>
    public string Source { get; set; } = "";

    /// <summary>是不是用户自建的引擎（<see cref="Source"/> == <c>custom</c>）。</summary>
    public bool IsCustom => string.Equals(Source, "custom", StringComparison.Ordinal);

    /// <summary>
    /// 这一格要并行跑哪几家 OCR 引擎（按格多模型 P0-5 的载荷）。
    /// <b>空 = 用全局</b> <c>QaSettings.OcrPeers</c> —— 见 <see cref="BarEntries.PeersFor"/>。
    ///
    /// 填充点有三处：自定义引擎 / 直达条目（<see cref="BarEntries"/> 里合成时挂上），
    /// 以及**内置动作**（<c>ResolveOne</c> 走 <c>WithPeers</c> —— 内置表是共享单例，
    /// 只能复制一份再挂）。消费点只有 <see cref="BarExecutor"/> 的 OCR 那一路，
    /// 它把这份原样交给宿主，回落全局在 <c>QaActionHost</c> 里做。
    /// </summary>
    public List<string> Peers { get; set; } = new();

    /// <summary>
    /// <see cref="Kind"/> == <c>goto</c> 时的载荷（智能直达 P0-4）。
    /// 为 null = 不是直达条目。执行分派留给 T04a 的 <c>BarGo</c>。
    /// </summary>
    public GoEntry? Go { get; set; }

    /// <summary>是不是智能直达条目（<see cref="Kind"/> == <c>goto</c>）。</summary>
    public bool IsGo => string.Equals(Kind, "goto", StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// <see cref="IsGo"/> 的同义名，取的是设计文档 §1.2 里的写法。
    /// 保留两个名字只是为了让 T04 的代码按设计文档写也能编过 ——
    /// 语义完全一致，判据只有 <see cref="Kind"/> 一处。
    /// </summary>
    public bool IsGoto => IsGo;

    /// <summary>
    /// <c>hotkey</c> 类条目：先把这个程序拉起来再发键（空 = 直接发给当前前台窗口）。
    /// 自定义引擎 <see cref="EngineDef.Path"/> 的落点；内置 26 条全部为空。
    /// 本次只搬数据，发送路径留给 T02 的 <c>BarHotkeyCatalog</c>。
    /// </summary>
    public string AppPath { get; set; } = "";

    /// <summary>
    /// 图标覆盖表 / 内缩表 / 图标缓存用的键：有 <see cref="Id"/> 用 Id，没有用 Name。
    ///
    /// 内置条目 Id 为空 → 键就是 Name，与既有三张表**逐字兼容**；
    /// 自定义条目用 <c>c:slug</c>，与任何引擎名天然不撞。
    ///
    /// <para>
    /// 判空走 <see cref="string.IsNullOrEmpty"/> 而不是 <c>Id.Length &gt; 0</c>：
    /// 手改过的 json 里出现 <c>"Id": null</c> 时属性会是 null（字段初始化器在反序列化时
    /// 不生效），而这条属性在"建横条"那一路上每条都要问一次 —— 一条 null 就会把整屏打掉。
    /// <see cref="BarCatalog.CacheKeyFor"/> 里对 IconFile / Name 做同样的兜底，同一个理由。
    /// </para>
    /// </summary>
    public string Key => !string.IsNullOrEmpty(Id) ? Id : (Name ?? "");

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
    /// <b>智能直达（<see cref="IsGo"/>）也一律 true</b>：同理 ——
    /// 它是 <c>Kind = goto</c>，既不是 search 也不是 open，沿用旧判据会算出 false，
    /// 于是用户新建的那一格在面板里是灰的、点不动，看起来像"功能没做"。
    /// 目标是否真的存在**不在这里判**（执行时现场判断，见 <see cref="GoEntry.Probe"/>
    /// 的注释：过期的 missing 是错的）。
    ///
    /// 这个判断只用于**界面上灰掉**和自检，不能拿来当"数据有问题"的依据 ——
    /// QA 里确实有几条 open 只有名字没有网址（那些是"首页"占位）。
    /// </summary>
    public bool CanRun
        => IsAction
           || IsGo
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
