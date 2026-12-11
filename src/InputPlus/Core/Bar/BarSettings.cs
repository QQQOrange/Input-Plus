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
    /// <summary>
    /// 总开关。默认**开**。
    ///
    /// ⚠ 这一条在 v1.8.8 之前是 `false`，注释写的理由是"它会抢占鼠标左键抬起，
    /// 不该给没要的人开"。那个理由站得住，**结论站不住**：
    /// 整个划词搜索是这一版的主打功能，装上之后用户选一段字、松手、什么都不会发生，
    /// 而唯一的线索是设置页右上角一个默认关着的小开关 —— 用户不会去那里找，
    /// 他会直接判断"这功能根本没做"。实测反馈就是这么来的。
    ///
    /// 现在的取舍：**默认开**。不想要的人到设置页关一次即可（那是主动动作，
    /// 关掉之后他的世界一切照旧）；而想要的人第一次松手就能看见横条，
    /// 不需要先发现那个开关。默认值的方向应该偏"让功能被看见"。
    /// </summary>
    public bool Enabled { get; set; } = true;

    /// <summary>
    /// 触发方式：
    ///   · <c>select</c> — 选中文字（**先复制过**）之后，任意左键抬起都可能弹；
    ///   · <c>ctrl</c>   — 只有按住 Ctrl 时的左键抬起才弹（误触最少）；
    ///   · <c>active</c> — **主动取词**：松手就由我们模拟一次 Ctrl+C，拿到文字才弹；
    ///   · <c>hotkey</c> — 只认热键，鼠标一律不弹（留给下一包接热键）。
    ///
    /// 默认 <c>active</c>。这与 <see cref="ActiveCapture"/> 的默认值是一对，
    /// 两者必须同时成立才走主动通道（见那边的注释）。选 <c>active</c> 而不是
    /// <c>select</c> 的唯一理由：**<c>select</c> 需要用户先按一次 Ctrl+C**，
    /// 而"选中即弹"才是用户对这个功能的心理预期（也是 Quick Achieve 的行为）。
    /// 默认给 <c>select</c> 等于"装了、开了、还是没反应"。
    /// </summary>
    public string TriggerMode { get; set; } = "active";

    /// <summary>
    /// 允许"主动取词"：松手之后由**我们**发一次合成的 Ctrl+C 把选区拿下来。
    ///
    /// 打开它意味着**用户在任何一个程序里松开鼠标左键，我们都会往那个程序里塞一次
    /// Ctrl+C** —— 这是真实副作用，设置页常显的灰字就是在讲这件事。
    ///
    /// ⚠ v1.8.8 之前默认 `false`，理由是"用户明确选「主动取词」之前必须关着"。
    /// 但设置页的「主动取词」那一档**就是**用户的明确选择，而 <see cref="TriggerMode"/>
    /// 默认也跟着是 <c>active</c> —— 两个默认值保持一致，才不会出现
    /// "触发方式写着松手即弹、实际按被动走"这种自相矛盾的出厂状态。
    /// 不想要副作用的人：把触发方式改成「复制过再点」或直接关掉总开关。
    ///
    /// 生效条件是它**和** <see cref="TriggerMode"/> == <c>active</c> 同时成立；
    /// 两者不一致（老配置、手改 json、只改了一个）时按被动路径走，并记一行日志
    /// 说明为什么没走主动通道 —— 静默降级是最难排查的那种失效。
    /// </summary>
    public bool ActiveCapture { get; set; } = true;

    /// <summary>
    /// 出厂热键。写成常量而不是散落的字面量：<see cref="EnsureDefaults"/> 的回落、
    /// 设置页的提示、自检的断言三处都要引用**同一个值**。
    ///
    /// 为什么是 Ctrl+Alt+Q：① 三个键、不至于误触；② 不是任何 Windows 系统键
    /// （Win+X 系列全被占了）；③ 本程序其它默认热键（文件对话框浮层、建议隐藏）
    /// 都没有用这一组 —— 同一个进程里两条 RegisterHotKey 注册同一个组合，
    /// 后注册的那条会直接失败（1409）。
    /// </summary>
    public const string DefaultHotkey = "ctrl+alt+q";

    /// <summary>
    /// <see cref="TriggerMode"/> == <c>hotkey</c> 时，按哪个组合键弹横条。
    ///
    /// 语法与其它全局热键完全一致（<c>HotkeyCombo</c> 那份解析器）：
    /// <c>ctrl+alt+q</c>、<c>Ctrl+Shift+F13</c>、<c>win+.</c>（符号别名见
    /// <see cref="Input.KeyName.VkOf"/> 的注释）。
    ///
    /// <b>解析不出来时由 <see cref="EnsureDefaults"/> 回落到出厂值，而不是清空</b> ——
    /// 清空等于"这一档永远弹不出来，而且注册侧连一条失败日志都没有"，
    /// 用户会以为设好了。空串与"手改 json 写坏"在行为上不该有区别，
    /// 它们都只有一种合理归宿：回到出厂值。
    /// </summary>
    public string Hotkey { get; set; } = DefaultHotkey;

    /// <summary>
    /// 已经做过「老配置 select → active」的一次性升级（v1.8.15）。
    ///
    /// 为什么需要这个标记：v1.8.7 以及更早的出厂值是
    /// <c>Enabled=false</c> + <c>TriggerMode=select</c> + <c>ActiveCapture=false</c>，
    /// 而**已经存在的 settings.json 不会被新版本的默认值改写**。
    /// 老用户升级上来，配置里躺的还是那个组合，实际含义是
    /// 「先自己按一次 Ctrl+C，再点左键才弹」—— 用户不会这么用，
    /// 他的结论只能是"这功能根本没做"，而设置页上看起来一切正常。
    ///
    /// 不用全局 <see cref="AppSettings.SchemaVersion"/> 的原因：那个数字是
    /// "旧 exe 能不能安全回写"的开关，为了一个浮层默认值把它抬上去，
    /// 会让用户回滚版本时整份配置变成只读，代价远大于收益。
    ///
    /// 迁移只覆盖 **select 且故意关掉主动取词** 这一对：
    /// select 压根不看 <see cref="ActiveCapture"/>，关着它没有任何作用，
    /// 只可能是历史遗留。用户明确选了 select 又**打开**主动取词的一律不动。
    /// </summary>
    public bool TriggerModeMigrated { get; set; } = false;

    /// <summary>
    /// 横条上的格子，**按稳定 token 存**（不是索引、也不只是引擎名）。
    ///
    /// token 语法见 <see cref="BarEntries"/> 的类注释，一句话版：
    ///   · <c>百度</c> / <c>文字识别</c> —— 内置引擎 / 动作（旧配置的唯一形态）；
    ///   · <c>|</c> —— 分隔线（<see cref="BarCatalog.SeparatorName"/>）；
    ///   · <c>c:slug</c> —— 自定义引擎，指向 <see cref="CustomEngines"/>；
    ///   · <c>g:xxxx</c> —— 智能直达，指向 <see cref="GoEntries"/>。
    ///
    /// <b>类型保持 <c>List&lt;string&gt;</c> 是刻意的</b>：改成 <c>List&lt;BarEntry&gt;</c>
    /// 会让 12 处消费点同时改（中间态编译不过），且 JSON 形状一变，
    /// 用户的布局就会在一次无关保存里被重写。理由全文见
    /// <see cref="BarEntries"/> 的类注释。
    ///
    /// 默认空 —— 真正填默认值的是 <see cref="EnsureDefaults"/>，
    /// 因为字段初始化器里不能去读 <see cref="BarCatalog"/>（可能还没加载、也可能加载失败）。
    /// </summary>
    public List<string> Items { get; set; } = new();

    /// <summary>
    /// 用户自建的引擎（P0-6 的数据那一半）。<b>只存自定义</b>：
    /// 内置 777 条在 <c>Assets/bar-engines.json</c> 里，只读、不落盘。
    ///
    /// 归属关系由 <see cref="Items"/> 里的 <c>c:slug</c> 表达 ——
    /// 这张表里有一条、但 Items 里没有它的 token，意味着"建过但没放进横条"，
    /// **不是**数据损坏（用户随时可以在设置页勾上）。
    /// </summary>
    public List<EngineDef> CustomEngines { get; set; } = new();

    /// <summary>
    /// 智能直达条目（P0-4 的数据那一半）。归属关系同 <see cref="CustomEngines"/>：
    /// Items 里的 <c>g:xxxx</c> 指向这里的 <see cref="GoEntry.Id"/>。
    /// </summary>
    public List<GoEntry> GoEntries { get; set; } = new();

    /// <summary>
    /// **按格多模型**（P0-5）：条目 id → 这一格要并行跑哪几家 OCR。
    ///
    /// <b>键不存在 = 用全局</b> <c>QaSettings.OcrPeers</c> —— 这条语义由"键不存在"表达，
    /// 不靠空列表：否则"我特意清空"和"我从没设过"长得一样，设置页没法区分。
    ///
    /// 键既可能是引擎名（内置条目）也可能是 <c>c:</c>/<c>g:</c> id（自定义/直达），
    /// 因为内置条目的 id **就是**名字（见 <see cref="BarEngineItem.Key"/>）。
    /// 清理时会剪掉"当前配置里已经不存在的键"（<see cref="BarEntries.Normalize(BarSettings?)"/>），
    /// 否则每删一格就积一条，永远只增不减。
    /// </summary>
    public Dictionary<string, List<string>> EntryPeers { get; set; } = new(StringComparer.Ordinal);

    /// <summary>
    /// 数据模型层的**分区级**迁移标记：<c>0</c>/缺失 = 未迁移，<c>1</c> = 已迁移。
    ///
    /// 为什么不用 <see cref="AppSettings.SchemaVersion"/>：那一个是"旧 exe 能不能安全
    /// 回写"的总开关，为一个分区抬它会让用户回滚版本时整份配置变成只读 ——
    /// 这与 <see cref="TriggerModeMigrated"/> 用的是同一条纪律（分区自己的标记）。
    ///
    /// 目前<b>没有任何分支读它</b>：本次迁移是恒等映射（旧配置逐元素不变），
    /// 留着是为了 T02~T05 若要"只对老配置跑一次改写"时有地方打戳。
    /// </summary>
    public int EntriesVersion { get; set; } = 0;

    /// <summary>
    /// 按应用绑定：某条规则命中当前前台 exe 时，横条只摆它那份列表。
    /// 未命中（或前台名取不到）时用 <see cref="Items"/>。
    /// </summary>
    public List<BarAppRule> PerApp { get; set; } = new();

    /// <summary>
    /// **网格页**：每一页自己一份内容（与 <see cref="Items"/> 两套真值，互不影响）。
    ///
    /// 空列表 = 没建过页，网格页沿用横条那份内容并沿用"勾选 = 在横条里"的老行为。
    /// 一旦建了页（哪怕只有一页），网格页改成"勾选 = 在这一页里"，
    /// 并且顶部多出一个页选择器 —— 老用户不改就完全看不到变化。
    /// </summary>
    public List<GridPage> GridPages { get; set; } = new();

    /// <summary>
    /// 默认页（设置页里标 ★ 的那一页）的**名字**。
    ///
    /// 指向不存在的页时由 <see cref="EnsureDefaults"/> 改写成第一页：
    /// 留着失效名字的后果是"删掉默认页之后整个网格变成空板子"，
    /// 用户完全无法从界面上看出发生了什么。
    /// </summary>
    public string GridDefault { get; set; } = "";

    /// <summary>
    /// 网格页的按应用绑定：命中哪条规则就用它指的那一页。
    /// 未命中（或前台名取不到）时用 <see cref="GridDefault"/>。
    /// 与 <see cref="PerApp"/> 是**两套独立配置**，改一边不影响另一边。
    /// </summary>
    public List<GridAppRule> GridPerApp { get; set; } = new();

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

    /* ── 收起策略（v1.8.8，对齐 Quick Achieve）──
     *
     * 此前横条是**固定 3 秒**后自己消失（SelectionBarWindow 里写死的常量），
     * 不管用户正把鼠标移过去、也不管指针还在不在旁边。那 3 秒对"选完字还在
     * 想点哪个引擎"来说太短，对"一闪而过没看清"来说又太快 —— 用户对横条的
     * 全部印象就是"好像闪了一下"，然后判断这功能没做。
     *
     * 现在改成 Quick Achieve 那套三条规则，分别由三个字段控制：
     *   · IdleHideSecs — 这么久**没有任何操作**才收（指针动、点击、按键都会重置）；
     *   · AwayHidePx   — 指针离横条超过这么远就收（"我不需要这条了"的代理信号）；
     *   · 悬停期间**永不收起**（不落配置，是设计）。
     * 两个都填 0 就是不自动收，只能点外面 / Esc / 再选一次新的。 */

    /// <summary>无操作自动收起（秒）。0 = 不收起。默认 5：够看清一排十几个图标再决定。</summary>
    public int IdleHideSecs { get; set; } = 5;

    /// <summary>
    /// 鼠标离横条超过这个距离就收起（像素）。0 = 不收起。默认 400。
    ///
    /// 为什么是"距离"而不是"离开窗口"：横条本身很小，指针从它边上 20px 掠过
    /// 就被判成"离开了"会让它频繁闪；而指针移动到半屏之外则明确说明用户放弃了。
    /// </summary>
    public int AwayHidePx { get; set; } = 400;

    /// <summary>
    /// 出现延迟（毫秒）：松手之后等这么久才弹。0 = 立刻。
    ///
    /// 为什么需要：快速拖选时第一位是"还在拖就被弹条挡住"，而不是"弹得太慢"。
    /// 调大到 200~300 能避开大部分拖拽动作的尾巴。
    /// </summary>
    public int ShowDelayMs { get; set; } = 0;

    /* ── 外观细项（v1.8.8 第二轮，对齐 Quick Achieve「横条外观」那一卡）──
     *
     * Quick Achieve 的横条外观有 9 项，这里此前只有 3 项（图标大小 / 不透明度 / 长按）。
     * 缺的那几项不是"锦上添花"：内边距决定横条是"贴着一层皮"还是"松一口气"，
     * 悬停前透明度决定它在不看你的时候会不会抢视线 —— 两个都是**一眼能看出差别**的量。
     *
     * 默认值一律取"等于旧行为"，除了动画：
     *   · Padding=6、Corner=10  —— 就是 XAML 里写死的那两个数；
     *   · DimAlpha=100          —— 100% = 这套淡出行为整个关掉（旧行为）；
     *   · Position="below"      —— 旧行为是鼠标下方；
     *   · Animations=true       —— 新增的浮现淡入，宁可给顺滑的那一侧。
     * 这样升级上来的老用户看到的是同一根横条，不会因为一次更新就"变了个样"。
     */

    /// <summary>横条内边距（DIP）。0 = 图标贴着底板边。默认 6。</summary>
    public int Padding { get; set; } = 6;

    /// <summary>
    /// 圆角（DIP）。默认 10。
    ///
    /// ⚠ 以前圆角是**跟着图标大小算**的（<c>max(6, IconSize/3)</c>），
    /// 用户没法单独调 —— 想调圆角只能连图标一起缩小。现在两者分开：
    /// 图标管大小、圆角管形状。默认 10 与 28px 图标下算出来的 9.33 差不到 1px，
    /// 老用户看不出变化。
    /// </summary>
    public int Corner { get; set; } = 10;

    /// <summary>
    /// 悬停前透明度（百分比）。100 = 关掉这套淡出行为（默认）。
    ///
    /// 为什么要有它：横条是**抢视线**的东西 —— 它出现在用户正在读的那段文字旁边。
    /// 一个永远全不透明的条会一直吸走注意力；调到 45% 之后它只在被看的时候才亮起来。
    /// 这一项和 <see cref="Alpha"/> 是两个量：Alpha 是"底板多浓"，这个是"整条多淡"。
    /// </summary>
    public int DimAlpha { get; set; } = 100;

    /// <summary>
    /// 渐隐延迟（毫秒）：弹出后先保持不透明，过这么久才淡到 <see cref="DimAlpha"/>。
    /// 0 = 立即淡。默认 1500。
    ///
    /// 必须存在：刚弹出来那一下正是用户要看清"有哪些引擎"的时候，
    /// 立刻淡下去等于在最需要看清的时刻把对比度抽掉。
    /// </summary>
    public int DimDelayMs { get; set; } = 1500;

    /// <summary>
    /// 界面动画：横条浮现时淡入。默认开。
    ///
    /// 关掉之后是**瞬间出现**（不是"透明但占着位置"）—— 后者是没实现的半成品外观，
    /// 用户会以为程序卡了。
    /// </summary>
    public bool Animations { get; set; } = true;

    /// <summary>
    /// 浮层阴影：给横条、面板、右键菜单加一层柔和投影，让浮层更立体；关闭则完全无影。
    /// **默认 false**（Quick Achieve 出厂也是 false）。
    ///
    /// 它是一颗**总开关**，不是强度：玻璃面真正的强度仍由外观页那根「投影」滑杆管
    /// （<c>QbarSettings.LiquidShadow</c>）。两者分工和「界面动画」一样 ——
    /// 开关回答"要不要有"，滑杆回答"有多重"。
    ///
    /// 为什么值得单独一颗开关：投影是**唯一一种会漏到面板外的像素**。关掉之后
    /// 浮层的边界就是硬边，用户能明确说"我不要那圈灰"。反过来，出厂给的
    /// <c>LiquidShadow = 8</c> 换算成着色器强度只有 0.048，肉眼几乎看不到 ——
    /// 所以"默认关"不会让任何人觉得今天的样子变了。
    /// </summary>
    public bool Shadow { get; set; } = false;

    /// <summary>
    /// 相对鼠标的弹出方向：<c>below</c>（默认，鼠标下方）/ <c>above</c>（鼠标上方）。
    ///
    /// 为什么只给这两个：这一版拿不到选区的**矩形**（只有文字，见
    /// <see cref="AnchorAtMouse"/> 的注释），所以"贴文字上方/下方"无法实现；
    /// 能承诺的只有"贴着鼠标的上边还是下边"。放不下时两边都会自动翻。
    /// </summary>
    public string Position { get; set; } = "below";

    /* ── 「更多引擎」面板的尺寸记忆（v1.8.16，PRD P1-1）──
     *
     * ⚠ 这一对字段用的是 **0 = 没设过**，而不是"出厂 560×532"。
     *
     * 理由是本项目一个已知坑：`settings.json` 一旦已经存在，**新加的字段不会
     * 被回写默认值**（JSON 里没有这个键，反序列化出来就是字段初始化器的值）。
     * 如果这里写成 `= 560`，老用户第一次因为别的原因触发保存，文件里就会突然
     * 冒出 `"panelWidth": 560` —— 看起来无害，但它把"我从没拖过面板"这件事
     * 永久固化了，将来我们改默认宽度也带不动这批用户。
     *
     * 所以：默认 0 = "没设过"，读取侧 `w <= 0 ? BarTokens.Panel.DefaultWidth : w`
     * 现算默认值；<see cref="EnsureDefaults"/> **只在非 0 时**夹取，绝不把默认值写回去。
     */

    /// <summary>
    /// 面板宽（DIP）。0 = 没设过 → 用 <see cref="BarTokens.Panel.DefaultWidth"/>。
    /// **不写回默认值**（见上面那段注释）。
    /// </summary>
    public int PanelWidth { get; set; } = 0;

    /// <summary>
    /// 面板高（DIP）。0 = 没设过 → 用 <see cref="BarTokens.Panel.DefaultHeight"/>。
    /// </summary>
    public int PanelHeight { get; set; } = 0;

    /* ── 右下角「已使用：功能 · 软件」提示（v1.9.0，对齐 Quick Achieve 的
     *    s-notifyFeature / s-notifySeconds）──
     *
     * 为什么需要它：横条上的三个动作（识别 / 翻译 / 识图）**都是异步的**，
     * 点下去之后要么弹一个框选，要么弹一个结果窗 —— 但用户点的时候眼睛还在那段文字上，
     * 经常没注意到右下角已经开了一个窗。Quick Achieve 用一条"已使用：文字识别 · chrome"
     * 解决的就是这个"点了到底有没有反应"。这里照搬它，出厂也照搬它（QA 出厂是 true）。
     *
     * 为什么不提示"弹横条 / 开网格页"：那两件事本身就有视觉反馈（条子出来了），
     * 再提示一次等于把每次划词都变成一次打扰。QA 在 v2.6.8 也做了同样的收窄。
     */

    /// <summary>右下角提示当前用了哪项功能。默认开（与 Quick Achieve 出厂一致）。</summary>
    public bool NotifyFeature { get; set; } = true;

    /// <summary>
    /// **统一图标大小**：按图标看得见的那块统一，而不是按整张画布。默认开。
    ///
    /// 为什么需要：399 个图标画布一样大，但主体占比各不相同（见
    /// <see cref="BarIcons.ContentCropped"/>）。关掉就按原图等比缩放，
    /// 留白多的那些会显得偏小 —— Quick Achieve 把这一档留给用户，这里照做。
    /// </summary>
    public bool UnifyIcons { get; set; } = true;

    /// <summary>
    /// 提示停留秒数。1~15，默认 3。
    ///
    /// 为什么与普通提示条（1.8 秒）分开：这一条常常要在"框选截图"期间一直看得见 ——
    /// 3 秒是"够读完但不碍事"的折中。用户嫌烦就调小或直接关掉上面那个开关。
    /// </summary>
    public int NotifySeconds { get; set; } = 3;

    /// <summary>
    /// 没取到文字就不弹。默认 true。
    ///
    /// 关掉的意义（Quick Achieve 也有这一档）：自绘界面（游戏、部分 Electron 应用）
    /// 取不到选区文字，但用户仍想用它点「识图 / 文字识别」—— 那时候要的是一条
    /// 空着但能点的横条。开着时拖滚动条、拖画布都不会冒空条。
    /// </summary>
    public bool NeedsText { get; set; } = true;

    /// <summary>
    /// 框选后可调整 / 换用途。**默认 false**（Quick Achieve 出厂也是 false）。
    ///
    /// 关着（默认）：框完**立刻**执行你点进来的那个功能 —— 识别就是识别、识图就是识图，
    /// 不弹动作条、不出现手柄、也不问你第二遍。
    ///
    /// 打开：松手后停在选区上 —— 四角/四边出拖角手柄可以微调，旁边浮出动作条可以
    /// 临时换成识别 / 翻译 / 识图 / 复制图片，双击或回车才执行。
    ///
    /// 为什么默认关（Quick Achieve v2.23.3 的原话）：用户点「文字识别」就是只要
    /// 文本识别，不要识图、不要翻译；入口本身已经表达了用途，框完再摆一排
    /// "你要哪个"属于多此一问。
    /// </summary>
    public bool RegionAdjust { get; set; } = false;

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

        /* 数据模型层（T01）的三张新表。手改 settings.json 写成
         * "CustomEngines": null 是完全可能的 —— 反序列化时属性被显式赋 null，
         * 字段初始化器不生效。三者在 BarEntries.Normalize 里还会再兜一次
         * （那条路可能被直接调用，不经过本函数）。 */
        CustomEngines ??= new List<EngineDef>();
        GoEntries ??= new List<GoEntry>();
        EntryPeers ??= new Dictionary<string, List<string>>(System.StringComparer.Ordinal);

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

        /* ── 网格页 ──
         *
         * 三步的顺序不能变：先把页本身洗干净（重名/空名），默认页才有意义，
         * 按应用绑定最后才能判"指向的页还在不在"。
         *
         * 重名页只留**先配的那一页**：页名是按应用绑定和默认页的主键，
         * 留两个同名页等于让"chrome 用哪一页"这个问题没有唯一答案 ——
         * 那种情况下用户改什么都像是没生效。
         */
        GridPages ??= new List<GridPage>();
        for (int i = GridPages.Count - 1; i >= 0; i--)
        {
            GridPage? page = GridPages[i];
            if (page == null) { GridPages.RemoveAt(i); continue; }

            page.Name = (page.Name ?? "").Trim();
            page.Items ??= new List<string>();
            if (page.Name.Length == 0) { GridPages.RemoveAt(i); continue; }

            /* 布局五字段（T03）：手改 json 能塞进负数 / int.MaxValue。
             * 夹而不是丢 —— 用户可能只是某一次编辑被写坏了，留一个能用的值
             * 比"整页布局突然回到默认"好查。0 一律保持 0（= 今天的行为）。 */
            page.SanitizeLayout();

            bool duplicate = false;
            for (int j = 0; j < i; j++)
            {
                GridPage? earlier = GridPages[j];
                if (earlier == null) continue;
                if (string.Equals((earlier.Name ?? "").Trim(), page.Name, StringComparison.OrdinalIgnoreCase))
                {
                    duplicate = true;
                    break;
                }
            }
            if (duplicate) GridPages.RemoveAt(i);
        }

        /* 默认页：写着的那页不在了就落到第一页（见 GridDefault 的注释）。
         * 一页都没有时清空 —— 留着旧名字会让"之后新建一页恰好同名"时莫名其妙当了默认页。 */
        GridDefault = (GridDefault ?? "").Trim();
        if (GridPages.Count == 0)
        {
            GridDefault = "";
        }
        else
        {
            GridPage? def = GridPageResolver.Find(this, GridDefault);
            GridDefault = def?.Name ?? GridPages[0].Name;
        }

        /* 按应用绑定：App 规整（通配原样保留）、指向不存在的页的规则丢掉。
         * 丢掉而不是留着：留着的规则永远不会被用上，却会在设置页列出一行
         * "chrome.exe → 某个已经没有的页"，用户点删除还得先找到它。 */
        GridPerApp ??= new List<GridAppRule>();
        for (int i = GridPerApp.Count - 1; i >= 0; i--)
        {
            GridAppRule? rule = GridPerApp[i];
            if (rule == null) { GridPerApp.RemoveAt(i); continue; }

            rule.App = BarAppRules.NormalizeApp(rule.App);
            rule.Page = (rule.Page ?? "").Trim();
            if (rule.App.Length == 0 || GridPageResolver.Find(this, rule.Page) == null)
            {
                GridPerApp.RemoveAt(i);
            }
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
        /* 收起策略的边界：0 是**合法值**（= 不收起），所以不能走 `<= 0 ? 默认 : 原值`
         * 那套 —— 那会把用户明确关掉的"不收起"强行改回 5 秒。负数按 0 处理。 */
        IdleHideSecs = System.Math.Clamp(IdleHideSecs, 0, 60);
        AwayHidePx = System.Math.Clamp(AwayHidePx, 0, 2000);
        ShowDelayMs = System.Math.Clamp(ShowDelayMs, 0, 1500);

        /* 外观细项。同样是"0 与负数含义不同"的一族：
         *   · Padding / Corner = 0 是**合法值**（贴边 / 直角），负数才是坏值；
         *   · DimAlpha = 0 没有意义（横条会彻底看不见），按"关掉淡出"处理；
         *   · DimDelayMs = 0 是"立刻淡"，也合法。 */
        Padding = System.Math.Clamp(Padding, 0, 12);
        Corner = System.Math.Clamp(Corner < 0 ? 10 : Corner, 0, 18);
        DimAlpha = System.Math.Clamp(DimAlpha <= 0 ? 100 : DimAlpha, 10, 100);
        DimDelayMs = System.Math.Clamp(DimDelayMs, 0, 5000);

        if (Position is not ("below" or "above")) Position = "below";

        /* 面板尺寸记忆（v1.8.16）。**只夹非 0** —— 0 是"没设过"这个语义本身，
         * 把它夹成 560 就等于替用户做了决定，而且会写进他的配置文件。
         * 上界 4000 是"两块 4K 屏拼起来也到不了"的防御值：手改 json 塞个
         * int.MaxValue 进来会让窗口创建时抛"尺寸超出范围"。 */
        if (PanelWidth != 0) PanelWidth = System.Math.Clamp(PanelWidth, (int)BarTokens.Panel.MinWidth, 4000);
        if (PanelHeight != 0) PanelHeight = System.Math.Clamp(PanelHeight, (int)BarTokens.Panel.MinHeight, 4000);

        /* 提示时长：1~15 秒。0 与前一条不同 —— "停留 0 秒"的提示等于不提示，
         * 那不是用户想要的（想关掉有 NotifyFeature 这个开关），所以 <= 0 按出厂 3 秒。
         * 上界 15 与 Quick Achieve 的滑块一致：再长就会盖住右下角的托盘图标。 */
        NotifySeconds = System.Math.Clamp(NotifySeconds <= 0 ? 3 : NotifySeconds, 1, 15);

        /* 与字段默认值保持一致：手改 json 写成 "Select"/"ACTIVE "/空 等非法值时
         * 回落到**同一个**出厂值。这里以前回落 "select"，而字段默认已改成 "active"，
         * 不改的话"清空配置"与"从没配过"会得到两种不同行为。 */
        if (TriggerMode is not ("select" or "ctrl" or "active" or "hotkey")) TriggerMode = "active";

        /* 全局热键的合法性清洗。**回落而不是清空**（见 Hotkey 字段的注释）：
         * 判据直接用全局热键那唯一一份解析器，避免"设置页说能用、注册时解析失败"。
         * 只 Trim + 判合法，**不改写用户写法的大小写/顺序** —— 用户写 Ctrl+Alt+Q
         * 就让它保持那个样子回显，除非它根本解析不出来。 */
        Hotkey = (Hotkey ?? "").Trim();
        if (HotkeyCombo.Parse(Hotkey) == null) Hotkey = DefaultHotkey;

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

        /* ── 数据模型层迁移 / 清洗（T01）──
         *
         * **必须是本函数的最后一行**：它要读已经洗完的 Items / PerApp / GridPages
         * （EntryPeers 的游离键按"这三处提到的 token"剪）。
         *
         * 幂等、不抛、不读盘、不依赖 BarCatalog 加载成功。对旧配置（Items 全是引擎名）
         * 它是**恒等映射** + 一个版本戳 —— 元素数、顺序、`|` 的位置一个字都不动。
         * 详细语义见 BarEntries.Normalize 的注释。 */
        BarEntries.Normalize(this);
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
                copy.GridPages ??= new List<GridPage>();
                copy.GridPerApp ??= new List<GridAppRule>();
                copy.GridDefault ??= "";
                /* 数据模型层（T01）的三张新表走 JSON 往返时天然是新实例，
                 * 但 null 仍可能出现（手写的 json 里 "CustomEngines": null）。 */
                copy.CustomEngines ??= new List<EngineDef>();
                copy.GoEntries ??= new List<GoEntry>();
                copy.EntryPeers ??= new Dictionary<string, List<string>>(System.StringComparer.Ordinal);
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
            /* v1.9.0（T02c）：漏了它的症状是"点一次取消，热键回到出厂值"——
             * 而这条兜底路径只在 JSON 往返失败时才走，极难复现。 */
            Hotkey = Hotkey,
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
            TriggerModeMigrated = TriggerModeMigrated,
            /* 收起策略的四项。**此前漏了**——这条兜底路径只在 JSON 往返失败时才走，
             * 所以"点取消之后无操作收起回到 5 秒、没取到文字又变成不许空条"这个症状
             * 从来没被人报过（它需要一个反常的配置才会触发）。补上，
             * 并且以后加字段照这个位置加，别再靠"想起来"。 */
            IdleHideSecs = IdleHideSecs,
            AwayHidePx = AwayHidePx,
            ShowDelayMs = ShowDelayMs,
            NeedsText = NeedsText,
            RegionAdjust = RegionAdjust,
            NotifyFeature = NotifyFeature,
            NotifySeconds = NotifySeconds,
            UnifyIcons = UnifyIcons,
            /* v1.8.8 第二轮的外观细项。这条兜底路径**只在 JSON 往返失败时**走，
             * 漏一个字段的症状是"取消之后这个字段回退了"——极易被当成别的 bug。 */
            Padding = Padding,
            Corner = Corner,
            DimAlpha = DimAlpha,
            DimDelayMs = DimDelayMs,
            Animations = Animations,
            Shadow = Shadow,
            Position = Position,
            /* v1.8.16 面板尺寸记忆。这条兜底路径只在 JSON 往返失败时走 ——
             * 漏一行的症状是"拖过面板大小、点一次取消，尺寸回退了"。 */
            PanelWidth = PanelWidth,
            PanelHeight = PanelHeight,
            /* 字典也必须**深拷**：浅拷会让"取消"之后编辑器里改过的覆盖表
             * 还留在活对象上（和三个 List 是同一个坑）。 */
            IconOverrides = new Dictionary<string, string>(System.StringComparer.Ordinal),
            IconInsets = new Dictionary<string, double>(System.StringComparer.Ordinal),
            /* 网格页也是三条新集合。这条兜底路径**只在 JSON 往返失败时**走，
             * 漏一个的症状是"点取消之后网格页全没了"——比字段回退严重得多。 */
            GridPages = new List<GridPage>(),
            GridPerApp = new List<GridAppRule>(),
            GridDefault = GridDefault,
            /* 数据模型层（T01）的三张表 + 版本戳。同一条纪律：
             * 漏掉的症状是"点一次取消，自定义引擎/直达条目/按格多模型全没了"。 */
            CustomEngines = new List<EngineDef>(),
            GoEntries = new List<GoEntry>(),
            EntryPeers = new Dictionary<string, List<string>>(System.StringComparer.Ordinal),
            EntriesVersion = EntriesVersion,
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
        if (GridPages != null)
        {
            foreach (GridPage page in GridPages)
            {
                if (page != null) manual.GridPages.Add(page.Clone());
            }
        }
        if (GridPerApp != null)
        {
            foreach (GridAppRule rule in GridPerApp)
            {
                if (rule != null) manual.GridPerApp.Add(rule.Clone());
            }
        }
        /* 三张新表也必须**逐项 clone**：List<T> 浅拷会让副本与原件共享同一个
         * EngineDef/GoEntry 实例，用户改副本里那一条的名字，原件跟着变 —— "取消"等于没取消。
         * Dictionary 同理要重建（连内层 List 一起新造）。 */
        if (CustomEngines != null)
        {
            foreach (EngineDef def in CustomEngines)
            {
                if (def != null) manual.CustomEngines.Add(def.Clone());
            }
        }
        if (GoEntries != null)
        {
            foreach (GoEntry go in GoEntries)
            {
                if (go != null) manual.GoEntries.Add(go.Clone());
            }
        }
        if (EntryPeers != null)
        {
            foreach (System.Collections.Generic.KeyValuePair<string, List<string>> kv in EntryPeers)
            {
                if (kv.Key == null) continue;
                manual.EntryPeers[kv.Key] = new List<string>(kv.Value ?? new List<string>());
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
