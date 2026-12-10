using System.Collections.Generic;
using System.Text.Json;

namespace InputPlus.Core.Bar;

/// <summary>
/// 划词横条的配置。挂在 <see cref="AppSettings.Bar"/> 上随 settings.json 一起存。
///
/// ⚠ 加字段**不需要**改 <c>SettingsStore.CopyInto</c>：那里是
/// <c>target.Bar = copy.Bar;</c>，整个分区经过一次 JSON 往返 —— 新字段自动跟随，
/// 备份恢复不会静默丢它。（这一条以前写的是"必须逐字段补一行"，实际代码不是那样；
/// 照旧说法去改的人会去找一份并不存在的字段清单。）
/// 但**新加集合字段**必须同时改 <see cref="Clone"/> 里那条手写兜底路径 ——
/// 那是 JSON 往返失败时的退路，漏了就是"取消回滚不干净"。
/// </summary>
public sealed class BarSettings
{
    /// <summary>总开关。默认**关**：它是会抢占鼠标左键抬起的东西，不该给没要的人开。</summary>
    public bool Enabled { get; set; } = false;

    /// <summary>
    /// 触发方式：
    ///   · <c>select</c> — 选中文字（复制过）之后，任意左键抬起都可能弹；
    ///   · <c>ctrl</c>   — 只有按住 Ctrl 时的左键抬起才弹（误触最少）；
    ///   · <c>active</c> — **主动取词**：松手就由我们模拟一次 Ctrl+C，拿到文字才弹；
    ///   · <c>hotkey</c> — 只认热键，鼠标一律不弹（留给下一包接热键）。
    /// </summary>
    public string TriggerMode { get; set; } = "select";

    /// <summary>
    /// 允许"主动取词"：松手之后由**我们**发一次合成的 Ctrl+C 把选区拿下来。
    ///
    /// 默认 <c>false</c>，而且不是保守 —— 打开它意味着**用户在任何一个程序里
    /// 松开鼠标左键，我们都会往那个程序里塞一次 Ctrl+C**。所以在用户明确
    /// 从触发方式里选「主动取词」之前，这个开关必须关着。
    ///
    /// 生效条件是它**和** <see cref="TriggerMode"/> == <c>active</c> 同时成立；
    /// 两者不一致（老配置、手改 json、只改了一个）时按被动路径走，并记一行日志
    /// 说明为什么没走主动通道 —— 静默降级是最难排查的那种失效。
    /// </summary>
    public bool ActiveCapture { get; set; } = false;

    /// <summary>
    /// 进横条的引擎名（**按显示名存**，不是索引）。
    /// 默认空 —— 真正填默认值的是 <see cref="EnsureDefaults"/>，
    /// 因为字段初始化器里不能去读 <see cref="BarCatalog"/>（可能还没加载、也可能加载失败）。
    /// </summary>
    public List<string> Items { get; set; } = new();

    /// <summary>
    /// 按应用绑定：某条规则命中当前前台 exe 时，横条只摆它那份列表。
    /// 未命中（或前台名取不到）时用 <see cref="Items"/>。
    /// </summary>
    public List<BarAppRule> PerApp { get; set; } = new();

    /// <summary>
    /// 按住多久不动算"要拖拽"（毫秒）。
    ///
    /// 400 是实测值：短于 250 时正常点击的手指停留就会被判成拖拽
    /// （用户点一下，结果排了个序，还把这次点击吞掉了）；
    /// 长于 900 时用户会以为"这个条不能拖"而放弃。
    /// </summary>
    public int LongPressMs { get; set; } = 400;

    /// <summary>图标边长（DIP）。28 是"手指点得到、七个一排又不挤"的实测值。</summary>
    public int IconSize { get; set; } = 28;

    /// <summary>底板不透明度（百分比）。92 留一点桌面透出来，纯不透明会像一块黑补丁。</summary>
    public int Alpha { get; set; } = 92;

    /// <summary>
    /// 锚点用鼠标位置（true）还是选区矩形（false）。
    ///
    /// ⚠ v1 **只有鼠标锚点**：<see cref="Text.SelectionWatcher"/> 只暴露文字，
    /// 拿不到选区的矩形，所以 false 也只能退回鼠标。设置页里刻意**没有**这个开关 ——
    /// 摆一个勾了也不生效的复选框，比摆一个"暂未接"的灰按钮更糟（前者是静默撒谎）。
    /// 字段留着是为了配置形状不再变一次，v2 补上选区矩形后直接接。
    /// </summary>
    public bool AnchorAtMouse { get; set; } = false;

    /// <summary>"最近用过"最多留几条。</summary>
    public int RecentMax { get; set; } = 6;

    /// <summary>"最近用过"的引擎名，最新的在最前面。</summary>
    public List<string> Recent { get; set; } = new();

    /// <summary>悬停时弹不弹小提示。</summary>
    public bool ShowTooltip { get; set; } = true;

    /// <summary>
    /// **图标覆盖表**：引擎名 → 图标**文件名**（不是路径）。
    ///
    /// 为什么只存文件名：路径会随"数据目录搬家"失效（便携版换盘、云同步目录改名），
    /// 而所有自定义图标都固定落在 <c>&lt;数据目录&gt;\qa\icons\</c> 一处 ——
    /// 存名字就永远找得到。
    ///
    /// 值是用户可选的东西（编辑器里"浏览"一个 png），所以进路径之前**必须**
    /// 过 <see cref="BarIcons.SanitizeFileName"/>：引擎名和文件名都是用户可控字符串，
    /// 直接拼路径就是一条路径穿越。
    /// </summary>
    public Dictionary<string, string> IconOverrides { get; set; } = new(StringComparer.Ordinal);

    /// <summary>
    /// **图标内缩表**：引擎名 → 内缩比例（0.6~1.0，含义与 <see cref="BarEngineItem.Inset"/> 一致）。
    ///
    /// 为什么单独一张表而不是改 <see cref="BarEngineItem.Inset"/>：那份 777 条数据是脚本
    /// 从 Quick Achieve 转出来的（<c>Assets/bar-engines.json</c>），运行时改它等于
    /// "用户点了一次滑块，数据文件里的原值被内存里的值顶掉" —— 下次重新转表时
    /// 谁也说不清哪个是原值。用户改过的值只存在于 settings.json，读的时候叠在数据之上。
    /// </summary>
    public Dictionary<string, double> IconInsets { get; set; } = new(StringComparer.Ordinal);

    /// <summary>
    /// 把空配置补成"可用的默认值"。**只补不覆盖**：
    /// 用户如果故意把横条清空（一个引擎都不想要），这个函数不该又把 7 个塞回去 ——
    /// 所以只在"从来没设过"（Items 为 null）时才填。
    /// </summary>
    public void EnsureDefaults()
    {
        Items ??= new List<string>();
        Recent ??= new List<string>();
        PerApp ??= new List<BarAppRule>();

        /* 按应用规则：App 统一规整成小写 exe 名、Items 补空、**丢不掉 App 的规则**
         * （App 是空的规则永远匹配不上，留着只会让设置页列出一行空白，
         * 用户既删不掉也点不着，最后只能去手改 settings.json）。 */
        for (int i = PerApp.Count - 1; i >= 0; i--)
        {
            BarAppRule? rule = PerApp[i];
            if (rule == null) { PerApp.RemoveAt(i); continue; }

            rule.App = BarAppRules.NormalizeApp(rule.App);
            rule.Items ??= new List<string>();
            if (rule.App.Length == 0) PerApp.RemoveAt(i);
        }

        if (Items.Count == 0)
        {
            /* 3 个动作 + QA 的 7 个引擎 = 10 个（见 BarCatalog.DefaultItems 的注释）。
             * 老用户不会受影响：Bar 这个分区本身就是这一版才加的，
             * 任何有 Bar 配置的人都已经有一份非空的 Items。 */
            foreach (string name in BarCatalog.DefaultItems) Items.Add(name);
        }

        /* 边界值兜底：手改 settings.json 写成 0 或 99999 时不要让界面直接炸。
         * 图标 16~64、透明度 30~100、最近 1~20、长按 250~900 —— 都是肉眼可用的范围。 */
        IconSize = System.Math.Clamp(IconSize <= 0 ? 28 : IconSize, 16, 64);
        Alpha = System.Math.Clamp(Alpha <= 0 ? 92 : Alpha, 30, 100);
        RecentMax = System.Math.Clamp(RecentMax <= 0 ? 6 : RecentMax, 1, 20);
        LongPressMs = System.Math.Clamp(LongPressMs <= 0 ? 400 : LongPressMs, 250, 900);

        if (TriggerMode is not ("select" or "ctrl" or "active" or "hotkey")) TriggerMode = "select";

        /* 图标覆盖表：手改 settings.json 能塞进任意字符串，而它最终会被
         * 拼成 `<数据目录>\qa\icons\<文件名>` 去读 —— 键或值里带 `..\` 就是路径穿越。
         * 所以**读的时候**也过一遍 sanitize（写的时候也过，两道闸）。
         * 清掉东西时才换新实例，避免每次 EnsureDefaults 都造一个字典。 */
        IconOverrides ??= new Dictionary<string, string>(System.StringComparer.Ordinal);
        var clean = new Dictionary<string, string>(System.StringComparer.Ordinal);
        foreach (System.Collections.Generic.KeyValuePair<string, string> kv in IconOverrides)
        {
            string name = (kv.Key ?? "").Trim();
            if (name.Length == 0) continue;
            /* 空值 = 这一条没有可用图标：丢掉，别让 SanitizeFileName 的
             * "空结果回退 custom.png" 把它变成指向别人的文件。 */
            if (string.IsNullOrWhiteSpace(kv.Value)) continue;
            clean[name] = BarIcons.SanitizeFileName(kv.Value);
        }
        if (clean.Count != IconOverrides.Count) IconOverrides = clean;

        /* 内缩表：手改 json 能塞进 0 / 99 / NaN 这类值。这里**夹**而不是丢 ——
         * 用户可能只是拖滑块时被手改坏了，留一个能用的值比整条消失好。 */
        IconInsets ??= new Dictionary<string, double>(System.StringComparer.Ordinal);
        var cleanInsets = new Dictionary<string, double>(System.StringComparer.Ordinal);
        foreach (System.Collections.Generic.KeyValuePair<string, double> kv in IconInsets)
        {
            string name = (kv.Key ?? "").Trim();
            if (name.Length == 0) continue;
            if (double.IsNaN(kv.Value) || double.IsInfinity(kv.Value)) continue;
            cleanInsets[name] = System.Math.Clamp(kv.Value, BarIcons.MinInset, 1.0);
        }
        if (cleanInsets.Count != IconInsets.Count) IconInsets = cleanInsets;
    }

    /// <summary>
    /// 深拷贝：设置页"取消"要靠它回滚（所有编辑都改副本，点保存才写回活对象）。
    ///
    /// 走 JSON 往返而不是 <c>MemberwiseClone</c>：后者是**浅**拷贝，
    /// <see cref="Items"/> / <see cref="Recent"/> / <see cref="PerApp"/> 三个列表
    /// 和 <see cref="IconOverrides"/> 这个字典
    /// 会与原件指向同一个实例 —— 于是"取消"等于没取消
    /// （用户点了取消，配置已经被改了）。JSON 往返天然造出全新的集合，
    /// 也和 <c>SettingsStore.CopyInto</c> 用的是同一套 <see cref="JsonSerializerOptions"/>
    /// （同一个地方改了序列化规则，两边一起跟着变）。
    ///
    /// 不调 <see cref="EnsureDefaults"/>：用户可能就是想在副本里把横条清空，
    /// 这里补默认值会把他的改动吞掉。边界值留给"保存"那一步。
    /// </summary>
    public BarSettings Clone()
    {
        try
        {
            string json = JsonSerializer.Serialize(this, Core.Settings.SettingsStore.JsonOptions);
            BarSettings? copy = JsonSerializer.Deserialize<BarSettings>(json, Core.Settings.SettingsStore.JsonOptions);
            if (copy != null)
            {
                /* 反序列化的对象里三个列表都是新实例，但 null 仍可能出现（手写的 json 里 "Items": null）。 */
                copy.Items ??= new List<string>();
                copy.Recent ??= new List<string>();
                copy.PerApp ??= new List<BarAppRule>();
                return copy;
            }
        }
        catch (System.Exception ex)
        {
            /* 序列化失败不致命：兜底走手写拷贝，绝不把"取消"变成崩溃。 */
            CoreLog.Swallow(ex, "深拷贝横条配置");
        }

        var manual = new BarSettings
        {
            Enabled = Enabled,
            TriggerMode = TriggerMode,
            Items = new List<string>(Items ?? new List<string>()),
            Recent = new List<string>(Recent ?? new List<string>()),
            PerApp = new List<BarAppRule>(),
            IconSize = IconSize,
            Alpha = Alpha,
            AnchorAtMouse = AnchorAtMouse,
            RecentMax = RecentMax,
            ShowTooltip = ShowTooltip,
            LongPressMs = LongPressMs,
            ActiveCapture = ActiveCapture,
            /* 字典也必须**深拷**：浅拷会让"取消"之后编辑器里改过的覆盖表
             * 还留在活对象上（和三个 List 是同一个坑）。 */
            IconOverrides = new Dictionary<string, string>(System.StringComparer.Ordinal),
            IconInsets = new Dictionary<string, double>(System.StringComparer.Ordinal),
        };
        if (IconOverrides != null)
        {
            foreach (System.Collections.Generic.KeyValuePair<string, string> kv in IconOverrides)
            {
                manual.IconOverrides[kv.Key] = kv.Value;
            }
        }
        if (IconInsets != null)
        {
            foreach (System.Collections.Generic.KeyValuePair<string, double> kv in IconInsets)
            {
                manual.IconInsets[kv.Key] = kv.Value;
            }
        }
        if (PerApp != null)
        {
            foreach (BarAppRule rule in PerApp)
            {
                if (rule != null) manual.PerApp.Add(rule.Clone());
            }
        }
        return manual;
    }

    /// <summary>
    /// 记一次使用：去重 + 置顶 + 截断到 <see cref="RecentMax"/>。
    /// 返回 true 表示真的变了（调用方据此决定要不要落盘）。
    /// </summary>
    public bool RememberRecent(string? name)
    {
        if (string.IsNullOrEmpty(name)) return false;
        Recent ??= new List<string>();

        int existing = Recent.IndexOf(name);
        if (existing == 0) return false;          // 已经是最新的，不用重排
        if (existing > 0) Recent.RemoveAt(existing);
        Recent.Insert(0, name);

        int max = System.Math.Clamp(RecentMax <= 0 ? 6 : RecentMax, 1, 20);
        bool trimmed = false;
        while (Recent.Count > max)
        {
            Recent.RemoveAt(Recent.Count - 1);
            trimmed = true;
        }
        return existing != 0 || trimmed;
    }
}
