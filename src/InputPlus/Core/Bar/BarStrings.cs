namespace InputPlus.Core.Bar;

/// <summary>
/// 划词横条这一块的**全部中文文案**，一个键一个常量、一句注释。
///
/// ## 为什么集中在一个文件，而不是往 <c>src/InputPlus.Localization/Assets/Lang/en-US.json</c> 里加
///
/// 先看事实：那个文件当前工作区里带着 v1.7.130 那批的改动（`git diff` 只有两行 ——
/// 删掉 `"已接管 {0} 次滚轮，注入 {1} 像素。"`、加进 `"滚轮事件 {0} 次 / 已接管 {1} 次，注入 {2} 像素。"`），
/// 全部是**滚轮/平滑滚动**的键，与横条一个字都不重叠。所以严格说"没撞"。
///
/// 但结论仍然是**不动那个工程**，三条理由：
///   ① 那两行改动是别人手上未提交的活，同一个文件里再塞 30 个横条键，
///      切分提交时会把两批活拧在同一块 diff 里（这个仓库正在做文件级切分，已经踩过一次）；
///   ② 项目一直有一条明规矩：横条这一版不许动 <c>InputPlus.Localization</c>
///      （见 <c>BarSettingsWindow</c> 原来的类注释）；
///   ③ 本版横条的中文本来就是硬写在 XAML 里的，只挑一半搬进 en-US.json，
///      结果是"有的字走 Loc、有的字不走"—— 比全都不走更难排查。
///
/// 于是统一收在这里，运行时仍然经 <see cref="Loc.T"/> 过一道（<c>Loc.T</c> 查不到就原样返回），
/// 将来真要本地化时，把本文件的常量接进 <c>Loc.T</c> 的字典即可，**只改这一个文件**。
/// 自检里有一条断言"横条窗口里不出现裸露的中文文案"靠的就是这个约定。
/// </summary>
public static class BarStrings
{
    // ── 横条窗口（SelectionBarWindow）──

    /// <summary>一条引擎都没有时摆在横条里的那句话。</summary>
    public const string Empty = "横条里一个引擎都没有（去设置里勾几个）";

    /// <summary>右键"最近用过"里一条都没有时的提示。</summary>
    public const string NoRecent = "还没有用过的引擎";

    /// <summary>右端那个固定格的字符。</summary>
    public const string GridGlyph = "≡";

    /// <summary><c>≡</c> 的悬停提示。</summary>
    public const string GridTip = "打开全部引擎（网格页）";

    /// <summary>选中上限到了/整批被拒时，横条上面那一行提示。</summary>
    public const string TooMany = "一次最多 8 个";

    /// <summary>长按进入拖拽后提示"松手即生效"。</summary>
    public const string DropHint = "松手放下 · Esc 取消";

    /// <summary>Shift 多选时的提示（告诉用户"再点一次执行它们"）。</summary>
    public const string MultiHint = "再点一下执行选中的这些";

    /// <summary>按应用停用时（理论上不弹，这条只用于日志与调试提示）。</summary>
    public const string SuppressedByApp = "这个应用里已停用横条";

    // ── 设置页（BarSettingsWindow）──

    /// <summary>窗口标题（也用在托盘菜单）。</summary>
    public const string SettingsTitle = "划词横条";

    /// <summary>标题下面那段说明。</summary>
    public const string SettingsSubtitle =
        "选中文字（或复制一段）之后，在鼠标旁边弹出一排引擎，点一下就搜。\n" +
        "默认不主动注入 Ctrl+C —— 用的是你自己按下 Ctrl+C 时捕获的那段文字；" +
        "想「松手就弹」请把触发方式改成主动取词。";

    /// <summary>总开关。</summary>
    public const string Enable = "启用划词横条";

    /// <summary>"触发方式"小标题。</summary>
    public const string TriggerMode = "触发方式";

    /// <summary>
    /// 触发方式一：先复制过，再点左键就弹。
    ///
    /// ⚠ v1.8.8 之前这句写的是"选中文字后左键一点就弹"。那是**假话**：
    /// 这一档走的是被动通道（<c>SelectionWatcher.LastSelectionWithin</c>），
    /// 而选区监听只认用户**真的按过一次 Ctrl+C**（Raw Input 旁听），
    /// 所以"选中 → 松手"什么都不会发生。用户按这句话去用，只会得到
    /// "这功能根本没做"的结论 —— 文案撒谎的代价全落在功能口碑上。
    /// </summary>
    public const string ModeSelect = "复制过文字后，点左键就弹";

    /// <summary>触发方式二：只有按住 Ctrl 才弹（仍走被动通道，同样要先复制过）。</summary>
    public const string ModeCtrl = "按住 Ctrl 点左键才弹（也要先复制）";

    /// <summary>
    /// 触发方式三：只认热键。
    ///
    /// ⚠ 上一版这句写的是"只认热键（暂未接）"。现在接上了（<see cref="BarHotkeyService"/>
    /// 真注册 <c>RegisterHotKey</c>），所以必须把那半句去掉 —— 留着等于劝用户别选它，
    /// 而这一档是本程序唯一"不塞 Ctrl+C、也不监听鼠标"的干净触发方式。
    /// </summary>
    public const string ModeHotkey = "只认热键（按快捷键才弹）";

    /// <summary>触发方式四：主动取词（松手就由我们模拟一次 Ctrl+C）。</summary>
    public const string ModeActive = "主动取词（松手即弹）";

    /// <summary>
    /// 主动取词下面的那句灰字。
    ///
    /// 必须说清"我们会往你正在用的软件里塞一次 Ctrl+C" —— 这是唯一一条会**反向写入**
    /// 用户其它程序的选项，一句话不讲明白，用户会在密码框、代码编辑器里撞见它。
    /// </summary>
    public const string ActiveCaptureHint =
        "会在你选中文字并松手后自动复制一次，快捷键类软件里可能被感知。";

    /// <summary>上一次主动取词走的哪条通道 + 花多久。<c>{0}</c> 通道，<c>{1}</c> 毫秒。</summary>
    public const string ActiveCaptureLastFormat = "上次：{0} / {1} 毫秒";

    /// <summary>还没试过一次主动取词时显示的占位。</summary>
    public const string ActiveCaptureNoLast = "上次：还没试过";

    /// <summary>「只认热键」那一档旁边的标签。</summary>
    public const string HotkeyLabel = "弹出快捷键";

    /// <summary>
    /// 热键行的常显说明。
    ///
    /// 必须讲清"这是全局键、会跟别的软件抢"：注册失败最常见的原因就是这个，
    /// 而用户界面上如果不提前说，他只会看到一句红字却不知道该怎么办。
    /// </summary>
    public const string HotkeyHint =
        "全局生效，别的软件占着同一个组合时本程序会注册失败（下面会提示）。";

    /// <summary>「录键…」按钮（打开 <c>KeyCaptureWindow</c>）。</summary>
    public const string HotkeyRecord = "录键…";

    /// <summary>把热键恢复成出厂值。</summary>
    public const string HotkeyReset = "恢复默认";

    /// <summary>当前没注册上时的兜底提示（没有更具体的原因时才用）。</summary>
    public const string HotkeyNotRegistered = "当前没有注册上，按这个键不会有反应";

    /// <summary>录键结果非法（只有修饰键）时的提示。</summary>
    public const string HotkeyInvalid = "这个组合不行：要有一个修饰键 + 一个普通键";

    /// <summary>录键成功后的一行提示。<c>{0}</c> = 规范化组合。</summary>
    public const string HotkeySetFormat = "弹出快捷键已设为 {0}";

    /// <summary>
    /// 状态行里"只认热键"那一档的说明。<c>{0}</c> = 规范化组合。
    ///
    /// 必须把这颗键**写出来**：这一档下鼠标完全不会弹，
    /// 状态行是用户唯一能确认"到底按哪个键"的地方。
    /// </summary>
    public const string HotkeyStatusFormat = "按 {0} 才弹（鼠标不会弹）";

    /// <summary>悬停提示开关。</summary>
    public const string ShowTooltip = "悬停显示引擎名";

    /// <summary>"图标大小"标签。</summary>
    public const string IconSize = "图标大小";

    /// <summary>"不透明度"标签。</summary>
    public const string Alpha = "不透明度";

    /// <summary>"长按拖拽"标签。</summary>
    public const string LongPress = "长按多久算拖拽";

    /// <summary>长按毫秒数的提示。</summary>
    public const string LongPressTip = "按住超过这个时间不动，就可以左右拖动排序（250~900 毫秒）";

    /* ── 收起策略四项（v1.8.8，对齐 Quick Achieve 的同一组设置）──
     *
     * 这四项的共同点是"都决定横条**什么时候消失**"，而在此之前这个页面一项都没有：
     * 横条是写死 3 秒后自己消失的。于是用户对它的全部印象就是"好像闪了一下"。
     * 文案都按 Quick Achieve 那套写法：先一句人话讲行为，再补括号里的边界值。 */

    /// <summary>出现延迟。</summary>
    public const string ShowDelay = "出现延迟";

    /// <summary>出现延迟的说明。</summary>
    public const string ShowDelayTip =
        "松手后等这么久才弹（0~1500 毫秒）。调大可避免还拖着选区时横条就冒出来挡住鼠标。";

    /// <summary>无操作自动收起。</summary>
    public const string IdleHide = "无操作自动收起";

    /// <summary>无操作自动收起的说明。</summary>
    public const string IdleHideTip =
        "横条弹出后这么久没有任何操作（指针没移上来、没点、没按键）就自己收起。0 = 不收起。";

    /// <summary>鼠标移远就收起。</summary>
    public const string AwayHide = "鼠标移远就收起";

    /// <summary>鼠标移远就收起的说明。</summary>
    public const string AwayHideTip =
        "指针离横条超过这个距离，说明这条你不需要了，随后收起。0 = 不收起。";

    /// <summary>没取到文字就不弹。</summary>
    public const string NeedsText = "没取到文字就不弹";

    /// <summary>没取到文字就不弹的说明。</summary>
    public const string NeedsTextTip =
        "开着：真的选到文字才弹 —— 拖滚动条、拖画布、拖图片都不会冒空条。" +
        "关掉：拖一下就弹一条空的，适合自绘界面取不到词时仍想点「识图 / 文字识别」。";

    /// <summary>框选后可调整 / 换用途（v1.8.13，对齐 Quick Achieve <c>s-regionAdjust</c>）。</summary>
    public const string RegionAdjust = "框选后可调整 / 换用途";

    /// <summary>框选后可调整的说明。默认关的理由照抄 Quick Achieve v2.23.3。</summary>
    public const string RegionAdjustTip =
        "默认关：框完立刻执行你点的那个功能（识别就是识别、识图就是识图），不弹动作条、不问你第二遍。" +
        "打开：松手后停在选区上 —— 四角出拖角手柄可微调，旁边浮出动作条可临时换成识别 / 翻译 / 识图 / " +
        "复制图片，双击或回车才执行。";

    /* ── 外观细项（v1.8.8 第二轮，对齐 Quick Achieve「横条外观」）──
     *
     * 这几项的说明都写成"一句人话 + 括号里的边界值"，和上面那四项同一套写法：
     * Quick Achieve 那边的原文就是这个口气，用户迁移过来时看到的是同一句话。 */

    /// <summary>横条内边距。</summary>
    public const string Padding = "横条内边距";

    /// <summary>横条内边距的说明。</summary>
    public const string PaddingTip =
        "图标离底板边缘留多少（0~12 px）。0 = 图标贴着边，整条更紧凑。";

    /// <summary>圆角。</summary>
    public const string Corner = "圆角";

    /// <summary>圆角的说明。</summary>
    public const string CornerTip =
        "横条底板与图标按钮的圆角（0~18 px）。0 = 直角。以前它跟着图标大小算，现在可以单独调。";

    /// <summary>悬停前透明度。</summary>
    public const string DimAlpha = "悬停前透明度";

    /// <summary>悬停前透明度的说明。</summary>
    public const string DimAlphaTip =
        "鼠标没移上去时的淡度（10~100%）。100% = 关掉这套行为，横条一直保持上面的不透明度。";

    /// <summary>渐隐延迟。</summary>
    public const string DimDelay = "渐隐延迟";

    /// <summary>渐隐延迟的说明。</summary>
    public const string DimDelayTip =
        "横条弹出后先保持不透明，过这么久才渐渐变淡到上面的「悬停前透明度」（0~5000 毫秒）。0 = 立即变淡。";

    /// <summary>界面动画。</summary>
    public const string Animations = "界面动画";

    /// <summary>界面动画的说明。</summary>
    public const string AnimationsTip = "关掉之后横条瞬间出现、瞬间收起，不做淡入淡出。";

    /// <summary>浮层阴影。</summary>
    public const string Shadow = "浮层阴影";

    /// <summary>浮层阴影的说明。</summary>
    public const string ShadowTip =
        "给横条、面板、右键菜单加一层柔和投影，让浮层更立体；关闭则完全无影。"
        + "打开后横条投影的强度仍由外观页的「投影」滑杆决定。";

    /// <summary>弹出方向（相对鼠标）。</summary>
    public const string Position = "弹出方向";

    /// <summary>弹出方向的说明。</summary>
    public const string PositionTip =
        "横条出现在鼠标的下方还是上方。那一边放不下时会自动翻到另一边。";

    /// <summary>弹出方向：鼠标下方（默认）。</summary>
    public const string PositionBelow = "鼠标下方";

    /// <summary>弹出方向：鼠标上方。</summary>
    public const string PositionAbove = "鼠标上方";

    /// <summary>托盘设置窗里那一组滑块的小标题（外观 + 收起）。</summary>
    public const string LooksGroup = "外观 / 收起";

    /// <summary>
    /// 顶部状态条：已启用时的说法（<c>{0}</c> 是触发方式的人话描述）。
    ///
    /// 为什么要这一行：这一页以前只有右上角一个开关，关着的时候整页看起来和"做完"了
    /// 一模一样 —— 没有任何地方告诉你"现在其实什么都不会发生"。用户排查"划词没反应"
    /// 时最容易漏的就是这个开关。
    /// </summary>
    public const string StatusOnFormat = "已启用 · {0}";
    /// <summary>顶部状态条：关闭时的说法。</summary>
    public const string StatusOff =
        "已关闭 —— 现在选中文字不会有任何横条弹出。打开右上角的开关即可使用。";

    /// <summary>状态条上"发动机清单有几个"的补充说法（<c>{0}</c> 是引擎数）。</summary>
    public const string StatusEngineFormat = " · 横条上 {0} 个引擎";

    /// <summary>引擎列表的摘要模板占位说明（实际拼接见 <c>BarEnginePicker.RefreshSummary</c>）。</summary>
    public const string SummaryPrefix = "已勾选 ";

    /// <summary>"全选"按钮。</summary>
    public const string SelectAll = "全选";

    /// <summary>"全不选"按钮。</summary>
    public const string SelectNone = "全不选";

    /// <summary>动作分组的标题前缀。</summary>
    public const string ActionsGroup = "动作";

    /// <summary>
    /// hotkey 类引擎的悬停提示：这一格会**真的替你按键**，按的是什么。
    /// <c>{0}</c> = 组合键（如 <c>Win+Shift+S</c>）。
    ///
    /// ⚠ 上一版这里写的是"这一条点了不会执行"并把勾选框灰掉。26 条现在都接上了
    /// （见 <c>HotkeyActions</c>），灰掉等于"用户永远选不到本来能用的格子"。
    /// 但副作用必须写出来：它是唯一一组会往用户当前窗口发键盘的引擎。
    /// </summary>
    public const string HotkeyTipFormat = "点一下会替你按下 {0}";

    /// <summary>"清空最近用过"按钮。</summary>
    public const string ClearRecent = "清空「最近用过」";

    /// <summary>"最近用过"行的前缀。</summary>
    public const string RecentPrefix = "最近用过：";

    /// <summary>"最近用过"为空时括号里的字。</summary>
    public const string RecentNone = "（无）";

    /// <summary>Quick Achieve 迁移按钮。</summary>
    public const string QaImport = "从 Quick Achieve 迁移…";

    /// <summary>Quick Achieve 迁移按钮的提示。</summary>
    public const string QaImportTip =
        "把 Quick Achieve 里的识别/翻译凭据、你换过的图标、微信 OCR 组件搬过来（先预览再执行）";

    /// <summary>"取消"。</summary>
    public const string Cancel = "取消";

    /// <summary>"保存"。</summary>
    public const string Save = "保存";

    // ── 按应用绑定（设置页里的那一组）──

    /// <summary>分组标题。</summary>
    public const string PerAppTitle = "按应用";

    /// <summary>分组说明。</summary>
    public const string PerAppHint =
        "某个程序在前台时，横条只摆它那一份列表；勾了「停用」就干脆不弹。用 exe 名认，跟安装路径无关。";

    /// <summary>"添加当前前台应用"按钮。</summary>
    public const string PerAppAdd = "添加当前前台应用";

    /// <summary>拿不到前台应用时的提示。</summary>
    public const string PerAppNoForeground = "取不到当前前台程序（可能是全屏游戏或受保护的窗口）";

    /// <summary>该应用已经在列表里时的提示。</summary>
    public const string PerAppExists = "这个程序已经在列表里了";

    /// <summary>规则行里"停用"复选框的文字。</summary>
    public const string PerAppDisabled = "停用";

    /// <summary>规则行右侧的简短状态（停用时不显示条数，显示这三个字）。</summary>
    public const string SuppressShort = "停用中";

    /// <summary>规则行里"删除"按钮的文字。</summary>
    public const string PerAppRemove = "删除";

    /// <summary>规则行里"用当前勾选覆盖"按钮的文字。</summary>
    public const string PerAppUseCurrent = "用上面的勾选覆盖";

    /// <summary>还没有任何按应用规则时列表里的那句话。</summary>
    public const string PerAppNone = "还没有规则 —— 所有程序都用上面那份列表。";

    // ── 网格页（BarGridWindow）──

    /// <summary>网格页标题。</summary>
    public const string GridTitle = "全部引擎";

    /// <summary>网格页右下角"关闭"按钮。</summary>
    public const string Close = "关闭";

    /// <summary>分类下拉里的"全部"。</summary>
    public const string GridAllCategories = "全部";

    /// <summary>搜索框的占位提示。</summary>
    public const string GridSearchHint = "搜名字或别名…";

    /// <summary>网格页底部统计文字的前缀。</summary>
    public const string GridCountPrefix = "共 ";

    /// <summary>网格页底部统计文字的后缀。</summary>
    public const string GridCountSuffix = " 条";

    /// <summary>搜索生效时追加的说明。<c>{0}</c> 是用户敲的词。</summary>
    public const string GridFilteredFormat = "（按「{0}」筛）";

    /// <summary>双击执行成功。</summary>
    public const string GridRanPrefix = "已执行：";

    /// <summary>双击执行失败。<c>{0}</c> 是引擎名。</summary>
    public const string GridRunFailedFormat = "执行失败：{0}（详情见日志）";

    /// <summary>右键改横条条目失败（写配置抛异常）。</summary>
    public const string GridCannotChange = "改不了（详情见日志）";

    /// <summary>右键菜单：加入横条。</summary>
    public const string GridAdd = "加入横条";

    /// <summary>右键菜单：移出横条。</summary>
    public const string GridRemove = "移出横条";

    /// <summary>双击执行但这条是搜索类、当前又没有文字时的提示。</summary>
    public const string GridNeedText = "这条要用选中文字，现在没有文字";

    /// <summary>已加入横条的条目标记（列表右侧那个小圆点）。</summary>
    public const string GridInBar = "已在横条";

    // ── 网格页：多页（v1.8.12）──

    /// <summary>页选择器左边的标签。</summary>
    public const string GridPageLabel = "页";

    /// <summary>默认页在列表/下拉里的标记（Quick Achieve 用 ★ 标默认页）。</summary>
    public const string GridPageDefaultMark = "★";

    /// <summary>没建过页时的说明（此时勾选仍然是"在横条里"）。</summary>
    public const string GridPageNoneHint = "还没建页：这里勾的是横条那份内容";

    /// <summary>切到某一页之后的提示。<c>{0}</c> 是页名。</summary>
    public const string GridPageSwitchedFormat = "已切到「{0}」";

    /// <summary>页模式下的右键菜单：加入本页。</summary>
    public const string GridAddToPage = "加入本页";

    /// <summary>页模式下的右键菜单：移出本页。</summary>
    public const string GridRemoveFromPage = "移出本页";

    /// <summary>页选择器右边的说明：这一页是<b>按应用绑定</b>选中的。<c>{0}</c> 是进程名。</summary>
    public const string GridPageBoundFormat = "（按 {0} 绑定）";

    /// <summary>页选择器右边的说明：这一页是默认页。</summary>
    public const string GridPageIsDefault = "★ 默认页";

    /// <summary>设置页里打开网格页管理器的按钮。</summary>
    public const string GridManage = "管理网格页…";

    /// <summary>网格页管理器的窗口标题。</summary>
    public const string GridPagesTitle = "网格页";

    /// <summary>网格页管理器的副标题（说清"这里改的和横条不是同一份"）。</summary>
    public const string GridPagesSubtitle =
        "横条与网格页是两套内容：这里改的是网格页（≡ 点开的那一屏），横条那份在「划词搜索」页里改。"
        + "所有改动立即生效，没有保存按钮。";

    /// <summary>管理器：左侧页列表的小标题。</summary>
    public const string GridPagesListTitle = "页";

    /// <summary>管理器：页名输入框的占位提示。</summary>
    public const string GridPagesNameHint = "页名，例如「写作」";

    /// <summary>管理器：新建 / 重命名 / 删除 / 设为默认 四个按钮。</summary>
    public const string GridPagesAdd = "新建";
    public const string GridPagesRename = "重命名";
    public const string GridPagesDelete = "删除";
    public const string GridPagesSetDefault = "设为默认";

    /// <summary>管理器：当前默认页的说明。<c>{0}</c> 是页名。</summary>
    public const string GridPagesDefaultFormat = "默认页：{0}";

    /// <summary>管理器：一页都没有时的说明。</summary>
    public const string GridPagesEmpty = "还没有页。新建一页之后，网格页就会按页显示内容。";

    /// <summary>管理器：页名为空 / 重名 / 找不到页时的提示。</summary>
    public const string GridPagesNeedName = "先写一个页名";
    public const string GridPagesNameTaken = "已经有同名的页了";
    public const string GridPagesNoSelection = "先在左边选一页";

    /// <summary>管理器：新建成功 / 重命名成功 / 删除成功的提示。<c>{0}</c> 是页名。</summary>
    public const string GridPagesAddedFormat = "已新建「{0}」";
    public const string GridPagesRenamedFormat = "已改名为「{0}」";
    public const string GridPagesDeletedFormat = "已删除「{0}」";

    /// <summary>管理器：设为默认的提示。<c>{0}</c> 是页名。</summary>
    public const string GridPagesDefaultSetFormat = "默认页改成「{0}」";

    /// <summary>管理器：按应用选页的小标题。</summary>
    public const string GridPagesAppTitle = "按应用选页";

    /// <summary>管理器：按应用选页的说明。</summary>
    public const string GridPagesAppTip =
        "填进程名（任务管理器 → 详细信息里的「名称」列，如 chrome.exe），支持 * 通配（*chrome* 能命中 Chrome 的各种进程）。"
        + "优先级：精确 > 通配；同为通配时模式更长的优先；仍并列时先配的优先。没命中就用默认页。";

    /// <summary>管理器：进程名输入框占位。</summary>
    public const string GridPagesAppHint = "chrome.exe";

    /// <summary>管理器：按应用绑定的添加 / 更新按钮，以及删除。</summary>
    public const string GridPagesAppAdd = "添加 / 更新";
    public const string GridPagesAppDelete = "删除这条";

    /// <summary>管理器：绑定列表为空时的说明。</summary>
    public const string GridPagesAppEmpty = "还没有绑定：所有应用都用默认页。";

    /// <summary>管理器：绑定写入成功的提示。<c>{0}</c> 应用名、<c>{1}</c> 页名。</summary>
    public const string GridPagesAppBoundFormat = "{0} → {1}";

    /// <summary>管理器：绑定失败（应用名为空 / 没选页）的提示。</summary>
    public const string GridPagesAppNeedApp = "先写一个进程名";

    // ── 网格页的布局（T03）──

    /// <summary>布局分组的标题。</summary>
    public const string GridLayoutTitle = "布局";

    /// <summary>布局分组的说明（把"0 是什么意思"一次说清，省得五个框各解释一遍）。</summary>
    public const string GridLayoutTip =
        "全填 0 = 跟今天一样：每行几格按窗口宽度自己算、格子 32 高、间距 4、圆角跟主题。想固定成几行几列再填数字。";

    /// <summary>每行格数。</summary>
    public const string GridLayoutCols = "每行格数";

    /// <summary>每行格数的说明。</summary>
    public const string GridLayoutColsHint = "一行摆几颗（1~12）。0 = 按窗口宽度自己算。";

    /// <summary>行数。</summary>
    public const string GridLayoutRows = "行数";

    /// <summary>行数的说明。</summary>
    public const string GridLayoutRowsHint = "我要几行，每行几颗你自己算（1~12）。只在「每行格数」是 0 时生效。";

    /// <summary>格子高。</summary>
    public const string GridLayoutCell = "格子高";

    /// <summary>格子高的说明。</summary>
    public const string GridLayoutCellHint = "格子的高度（也算「一格至少多宽」）。0 = 32。";

    /// <summary>间距。</summary>
    public const string GridLayoutGap = "间距";

    /// <summary>间距的说明。</summary>
    public const string GridLayoutGapHint = "格子之间的距离（横竖同值）。0 = 4。";

    /// <summary>圆角。</summary>
    public const string GridLayoutCorner = "圆角";

    /// <summary>圆角的说明。</summary>
    public const string GridLayoutCornerHint = "格子的圆角半径。0 = 跟主题走。";

    /// <summary>预览按钮。</summary>
    public const string GridLayoutPreview = "预览";

    /// <summary>预览按钮的说明（强调"就是真窗口"，不是画一张图）。</summary>
    public const string GridLayoutPreviewTip = "按现在的数字弹一次真窗口 —— 看到的就是以后弹出来的样子。";

    /// <summary>布局正在编辑哪一页。</summary>
    public const string GridLayoutCurrentFormat = "正在改「{0}」的布局。改完点一下别处（或按回车）就生效。";

    /// <summary>布局已保存。</summary>
    public const string GridLayoutSavedFormat = "「{0}」的布局已保存";

    // ── 「更多引擎」面板（v1.8.16，Quick Achieve 式图标平铺）──

    /* 这一组是面板重做之后**新增的全部可见文案**。写法照本文件的老规矩：
     * 一个键一句注释，XAML 与 C# 都只引用键、不写字面量
     * （裸中文一旦散进 XAML，将来接 Loc.T 就得满仓库找）。 */

    /// <summary>页签一：全部引擎（默认页签，当用户没建过网格页时也用它）。</summary>
    public const string PanelTabAll = "全部引擎";

    /// <summary>页签二：我的页（= 老网格页那一屏，只在 <c>GridPages</c> 非空时出现）。</summary>
    public const string PanelTabPages = "我的页";

    /// <summary>格子右上角角标：拿选中文字去搜（<c>kind=search</c>）。</summary>
    public const string BadgeSearch = "搜";

    /// <summary>格子右上角角标：直接打开网址（<c>kind=open</c>）。</summary>
    public const string BadgeOpen = "开";

    /// <summary>格子右上角角标：快捷键动作（<c>kind=hotkey</c>）。</summary>
    public const string BadgeHotkey = "键";

    /// <summary>大类胶囊：网页（23 分类 / 683 条）。</summary>
    public const string GroupWeb = "网页";

    /// <summary>大类胶囊：软件（3 分类 / 68 条）。</summary>
    public const string GroupApp = "软件";

    /// <summary>大类胶囊：快捷键（1 分类 / 26 条）。</summary>
    public const string GroupHotkey = "快捷键";

    /// <summary>大类胶囊：全部（默认选中）。</summary>
    public const string GroupAll = "全部";

    /// <summary>
    /// 分组标题：动作。
    ///
    /// 它**不是第 5 颗胶囊**（P0-2 的验收句写死"胶囊共 4 颗"），
    /// 而是「全部」视图里一个独立的分组标题。与设置页那个
    /// <see cref="ActionsGroup"/> 同值 —— 直接指过去，避免同一个词有两个真值。
    /// </summary>
    public const string GroupAction = ActionsGroup;

    /// <summary>「最近使用」那一栏的标题（带时钟标识、独立胶囊底）。</summary>
    public const string RecentTitle = "最近使用";

    /// <summary>搜到 0 条时居中那块占位的正文。<c>{0}</c> 是用户敲的词。</summary>
    public const string PanelEmptyFormat = "没找到「{0}」";

    /// <summary>0 命中占位下面那行小字（告诉他下一步能做什么，而不是一块空白板）。</summary>
    public const string PanelEmptyHint = "换个词，或点「全部」看全部引擎";

    /// <summary>底栏左侧的统计。<c>{0}</c> 是当前可见条数。</summary>
    public const string PanelTotalFormat = "共 {0} 个引擎";

    /// <summary>
    /// 底栏右侧的操作提示（P2-2 的内容，但文案必须先落在这里 ——
    /// XAML 里不许出现裸中文）。用一个 · 分隔两个动作。
    /// </summary>
    public const string PanelFootHint = "Esc 关闭 · 右键加入横条";

    // ── 图标编辑器（IconEditorWindow）──

    /// <summary>设置页里打开图标编辑器的按钮。</summary>
    public const string IconEdit = "自定义图标…";

    /// <summary>图标编辑器窗口标题。</summary>
    public const string IconEditorTitle = "自定义图标";

    /// <summary>编辑器上方那句说明（能吃哪些格式、拖进来就行）。</summary>
    public const string IconEditorHint =
        "把图片拖进来，或点「浏览」选一个。支持 png / jpg / webp / svg —— 保存时统一转成 PNG。";

    /// <summary>「浏览」按钮。</summary>
    public const string IconBrowse = "浏览…";

    /// <summary>还没选图时的占位提示。</summary>
    public const string IconNoFile = "还没有选图";

    /// <summary>「去掉背景」按钮。</summary>
    public const string IconMatte = "去掉背景";

    /// <summary>「内缩」滑块标签（图标在格子里占多大）。</summary>
    public const string IconInset = "内缩";

    /// <summary>「圆角」滑块标签。</summary>
    public const string IconRadius = "圆角";

    /// <summary>「恢复默认图标」按钮。</summary>
    public const string IconReset = "恢复默认图标";

    /// <summary>已保存成功的提示。</summary>
    public const string IconSaved = "已保存，横条图标已更新";

    /// <summary>保存失败时的前缀（后面接具体原因）。</summary>
    public const string IconSaveFailed = "保存失败：";

    /// <summary>抠图后内核说"没有可信背景"时的提示（不是失败）。</summary>
    public const string IconMatteNoBackground =
        "这张图看不出背景（主体顶满四边，或整张一个色），没有改动。换一张主体和背景分得开的图试试。";

    /// <summary>内核不可用（缺 ipqa.dll）时的提示。</summary>
    public const string IconMatteUnavailable = "抠图内核不可用（缺 ipqa.dll），只能手动处理";

    /// <summary>还没有自定义图标时，「恢复默认」按钮的提示。</summary>
    public const string IconNoOverride = "这个引擎现在就是默认图标";

    /* ── 「提示」分组（v1.9.0，对齐 Quick Achieve 的 s-notifyFeature / s-notifySeconds）──
     *
     * 写法照这个文件的老规矩：**先一句人话，再括号里的边界值**。
     * 这两条尤其要说清"什么时候**不**弹" —— 用户最想知道的是"会不会被烦到"。
     */

    /// <summary>分组小标题。</summary>
    public const string NotifyGroup = "提示";

    /// <summary>「右下角提示当前功能」开关标签。</summary>
    public const string NotifyFeature = "右下角提示当前功能";

    /// <summary>开关说明。</summary>
    public const string NotifyFeatureTip =
        "只在你真的用了一项功能（文字识别 / 翻译 / 识图）时，在右下角写一句「已使用：功能 · 软件」。"
        + "弹横条、开网格页不提示；同一功能 60 秒内只提示一次，不同功能各算各的。";

    /// <summary>「提示显示时长」滑块标签。</summary>
    public const string NotifySeconds = "提示显示时长";
    /// <summary>时长说明（会拼上当前白话读数）。</summary>
    public const string NotifySecondsTip =
        "上面那条提示停留多久才自己消失（1~15 秒）。只影响这一条，不影响其它提示。";

    /// <summary>「统一图标大小」开关标签（对齐 Quick Achieve 的 s-unifyIcons）。</summary>
    public const string UnifyIcons = "统一图标大小";

    /// <summary>开关说明。</summary>
    public const string UnifyIconsTip =
        "按图标**看得见的那块**统一大小：有些图四周留着一圈透明边，不裁的话它在横条上会显得比别人小。"
        + "关掉就按原图等比缩放，留白多的一排看过去会高高低低。";

    /* ── 智能直达（GoEntry / GoEntryEditorWindow）──
     *
     * 这一组是 P0-4 的界面文案。和上面几段一样：**先一句人话，再括号里的边界**，
     * 而且凡是有"填错了会怎样"的地方都要写出来 —— 直达的载荷是用户自己手填的
     * 路径/网址，这里最容易出的是"点了没反应"（见 BarGo 的类注释）。
     */

    /// <summary>引擎勾选区头部的「＋ 添加直达…」按钮。</summary>
    public const string GoAdd = "＋ 添加直达…";

    /// <summary>新建直达时的窗口标题。</summary>
    public const string GoEditorTitleNew = "添加直达";

    /// <summary>编辑已有直达时的窗口标题。</summary>
    public const string GoEditorTitleEdit = "编辑直达";

    /// <summary>窗口顶部那句说明：这是什么、点了会怎样。</summary>
    public const string GoEditorHint =
        "横条上的一格，点了就打开一个程序、一个网址，或一个文件/文件夹。名字不填就按目标自动取。";

    /// <summary>「类型」那一行的标签。</summary>
    public const string GoType = "类型";

    /// <summary>类型：启动程序。</summary>
    public const string GoTypeApp = "应用";

    /// <summary>类型：打开网址。</summary>
    public const string GoTypeUrl = "网址";

    /// <summary>类型：打开文件或文件夹。</summary>
    public const string GoTypeFile = "文件/文件夹";

    /// <summary>「应用」表单里目标输入框的标签。</summary>
    public const string GoTargetApp = "程序";

    /// <summary>「网址」表单里目标输入框的标签。</summary>
    public const string GoTargetUrl = "网址";

    /// <summary>「文件/文件夹」表单里目标输入框的标签。</summary>
    public const string GoTargetFile = "路径";

    /// <summary>选程序按钮。</summary>
    public const string GoBrowseApp = "选择程序…";

    /// <summary>选文件按钮。</summary>
    public const string GoBrowseFile = "选择文件…";

    /// <summary>选文件夹按钮。</summary>
    public const string GoBrowseFolder = "选择文件夹…";

    /// <summary>
    /// 应用表单的补充说明。
    /// 为什么要把"裸名字也行"写出来：用户填 <c>notepad.exe</c> 是合理的（走 PATH），
    /// 但界面上看起来像"没选全路径"，不解释一句他会以为必须选到 exe 才算数。
    /// </summary>
    public const string GoAppHint =
        "建议点「选择程序…」选到 exe。也可以只写程序名（如 notepad.exe），那样按系统 PATH 找。";

    /// <summary>网址表单的补充说明。</summary>
    public const string GoUrlHint = "要写完整地址，http:// 或 https:// 开头。没写协议时保存会补上 https://。";

    /// <summary>文件表单的补充说明。</summary>
    public const string GoFileHint = "文件和文件夹都行。文件夹用的是资源管理器打开。";

    /// <summary>「名字」标签（键帽上显示的那个字）。</summary>
    public const string GoName = "名字";

    /// <summary>「备注」标签（悬停提示第二行）。</summary>
    public const string GoNote = "备注";

    /// <summary>「关键字」标签。</summary>
    public const string GoKeywords = "关键字";

    /// <summary>关键字说明。</summary>
    public const string GoKeywordsTip = "空格或逗号分隔，给搜索面板用。可以留空。";

    /// <summary>「上次探测」标签。</summary>
    public const string GoProbe = "目标";

    /// <summary>还没探测过。</summary>
    public const string GoProbeNone = "还没检查过";

    /// <summary>探测结论：在。</summary>
    public const string GoProbeOk = "能找到";

    /// <summary>探测结论：不在。</summary>
    public const string GoProbeMissing = "找不到";

    /// <summary>「重新检查」按钮。</summary>
    public const string GoProbeRefresh = "重新检查";

    /// <summary>
    /// 探测结论只用于设置页提示，不影响执行（执行时现场重判）——
    /// 这句是给"为什么这里写着找不到、点了还能开"那种疑问的答案。
    /// </summary>
    public const string GoProbeTip = "只用于在这里提示，实际点击时会再判一次。";

    /// <summary>目标为空时的报错。</summary>
    public const string GoTargetRequired = "请先选择或填写目标";

    /// <summary>名字与自动取名都为空时的报错。</summary>
    public const string GoNameRequired = "请给它起个名字（键帽上要显示）";

    /// <summary>网址写法不完整时的报错（补了 https:// 也还是不成）。</summary>
    public const string GoUrlInvalid = "这个网址看不懂，请检查一下（要 http:// 或 https:// 开头）";

    /// <summary>新建失败（磁盘/序列化异常）时的报错前缀。</summary>
    public const string GoAddFailed = "添加直达失败：";

    /* ── 按格多模型（EntryPeersWindow，P0-5 / T04b）──
     *
     * 这一组的关键是**把"不勾 = 用全局"说清楚**：用户看到一列没勾的框，
     * 很容易以为"这一格什么引擎都不跑"。事实上不勾就是"跟全局一样"。
     */

    /// <summary>引擎勾选区里每个识别格旁边的按钮。</summary>
    public const string PeersCell = "模型…";

    /// <summary>那个按钮的悬停提示（<c>{0}</c> = 引擎名）。</summary>
    public const string PeersCellTip = "给「{0}」单独选识别引擎（不选 = 跟全局一样）";

    /// <summary>设置窗标题（<c>{0}</c> = 引擎名）。</summary>
    public const string PeersTitleFormat = "「{0}」用哪几家识别";

    /// <summary>窗口顶部说明。</summary>
    public const string PeersHint =
        "勾上的会在识别时**并行**跑（谁先出结果先显示）。"
        + "一家都不勾 = 用全局设置里那几家，行为与以前完全一样。";

    /// <summary>列不出引擎时的占位（ipqa 内核不可用）。</summary>
    public const string PeersNoEngine =
        "拿不到识别引擎清单（识别内核不可用）。可以是精简发布没带 ipqa.dll，或它被杀软隔离了。";

    /// <summary>「主引擎」角标：不论勾不勾都会跑。</summary>
    public const string PeersPrimaryBadge = "主引擎（总会跑）";

    /// <summary>「全部不勾（= 用全局）」按钮。</summary>
    public const string PeersUseGlobal = "用全局";

    /// <summary>「用全局」的悬停说明。</summary>
    public const string PeersUseGlobalTip = "清掉这一格的单独设置，回到全局那几家";

    /// <summary>那几家需要 Key 但没配时的角标（勾上去也会失败，先说清楚）。</summary>
    public const string PeersNeedKeyBadge = "需要 Key";

    /* ── 自建引擎（EngineEditorWindow / 勾选清单的两个分组，P0-6 / T04c）──
     *
     * 这一组的文案有一个共同要求：**不能出现"引擎"以外的术语**。
     * 用户不知道 search/open/hotkey 是什么，界面上写「搜索 / 打开网址 / 快捷键」，
     * 落盘时才折成那三个词（见 EngineDef.NormalizeKind 与 FromEngine）。
     */

    /// <summary>勾选清单里"自建引擎"分组的标题（分母按实际条数另算）。</summary>
    public const string CustomGroup = "自建引擎";

    /// <summary>勾选清单里"智能直达"分组的标题。</summary>
    public const string GoGroup = "智能直达";

    /// <summary>
    /// 归不进任何分类的条目用的分组标题。
    /// 只在内置条目的 <see cref="BarEngineItem.Category"/> 是空串时出现 ——
    /// 数据表保证非空（<c>SelfTest.BarCatalog</c> 钉着 0 条），所以这是兜底而不是常态。
    /// </summary>
    public const string MiscGroup = "其它";

    /// <summary>勾选清单第二行（与「＋ 添加直达…」并排）的按钮。</summary>
    public const string EngineAdd = "＋ 新建引擎…";

    /// <summary>「＋ 新建引擎…」的悬停说明。</summary>
    public const string EngineAddTip = "自己加一条：搜索 / 打开网址 / 按快捷键";

    /// <summary>
    /// 直达条目的悬停提示：点下去是**启动一个外部东西**，说清楚是什么。
    /// <c>{0}</c> = 这一格的名字。
    /// </summary>
    public const string GoCheckedTipFormat = "点一下会打开「{0}」";

    /// <summary>引擎编辑窗的标题（新建）。</summary>
    public const string EngineEditorTitleNew = "新建引擎";

    /// <summary>引擎编辑窗的标题（编辑）。</summary>
    public const string EngineEditorTitleEdit = "编辑引擎";

    /// <summary>引擎编辑窗顶部那句说明。</summary>
    public const string EngineEditorHint =
        "建好之后它会出现在「自建引擎」那一组里，勾上就进横条。";

    /// <summary>类型标签。</summary>
    public const string EngineKind = "这一格做什么";

    /// <summary>类型 1：拿选中文字去搜。</summary>
    public const string EngineKindSearch = "搜索";

    /// <summary>类型 2：直接打开一个网址。</summary>
    public const string EngineKindOpen = "打开网址";

    /// <summary>类型 3：替你按一串键。</summary>
    public const string EngineKindHotkey = "快捷键";

    /// <summary>搜索地址输入框的标题。</summary>
    public const string EngineSearchUrl = "搜索地址";

    /// <summary>搜索地址的填法说明（<c>%s</c> 是唯一约定，必须写出来）。</summary>
    public const string EngineSearchUrlHint =
        "用 %s 表示选中文字的位置，例如 https://www.bing.com/search?q=%s";

    /// <summary>打开网址输入框的标题。</summary>
    public const string EngineOpenUrl = "网址";

    /// <summary>打开网址的说明。</summary>
    public const string EngineOpenUrlHint =
        "完整地址，http:// 或 https:// 开头。没写协议时保存会补上 https://。";

    /// <summary>键位输入框的标题。</summary>
    public const string EngineKeys = "键位";

    /// <summary>键位写法说明（与 CustomKeyRunner 的规范一致）。</summary>
    public const string EngineKeysHint =
        "用 + 连接，例如 ctrl+shift+k。点一下会真的替你按下去。";

    /// <summary>「先启动这个程序」输入框的标题。</summary>
    public const string EnginePath = "先启动（可留空）";

    /// <summary>「先启动」的说明。</summary>
    public const string EnginePathHint =
        "留空就直接按键给当前窗口。填了就先把这个程序拉起来，再发键。";

    /// <summary>名字输入框的标题。</summary>
    public const string EngineName = "名字";

    /// <summary>名字的说明（留空会退回什么）。</summary>
    public const string EngineNameHint = "键帽上显示的字。留空就用搜索地址/键位本身。";

    /// <summary>别名输入框的标题。</summary>
    public const string EngineAlias = "别名";

    /// <summary>别名的说明。</summary>
    public const string EngineAliasHint = "空格或逗号分隔，搜索面板也能用这个词找到它。可以留空。";

    /// <summary>分类输入框的标题。</summary>
    public const string EngineCategory = "分组";

    /// <summary>分组的说明。</summary>
    public const string EngineCategoryHint = "设置页里它归到哪一组。留空就是「自定义」。";

    /// <summary>图标文件名那一行的标题。</summary>
    public const string EngineIcon = "图标";

    /// <summary>还没选图标时显示的字。</summary>
    public const string EngineIconNone = "（没有图标，画首字）";

    /// <summary>「换个图标…」按钮。</summary>
    public const string EngineIconBrowse = "换个图标…";

    /// <summary>图标说明（为什么只存文件名）。</summary>
    public const string EngineIconHint = "选一张图片，会拷进数据目录。只记文件名，换电脑也不会丢。";

    /// <summary>内缩那一行的标题。</summary>
    public const string EngineInset = "图标大小";

    /// <summary>内缩说明。</summary>
    public const string EngineInsetHint = "图标自带宽白边时往里缩一点，看起来才和其他格子一样大。";

    /// <summary>名字必填（校验）。</summary>
    public const string EngineNameRequired = "请给它起个名字（键帽上要显示）";

    /// <summary>搜索地址必填。</summary>
    public const string EngineUrlRequired = "请先填搜索地址";

    /// <summary>搜索地址必须含 <c>%s</c>。</summary>
    public const string EngineUrlNeedsPlaceholder = "搜索地址里要用 %s 标出选中文字的位置，不然搜出来的永远是同一个词";

    /// <summary>打开网址必须是完整地址。</summary>
    public const string EngineUrlInvalid = "这个网址看不懂，请检查一下（要 http:// 或 https:// 开头）";

    /// <summary>键位必填。</summary>
    public const string EngineKeysRequired = "请先填键位，例如 ctrl+shift+k";

    /// <summary>选图标失败（读写文件）。</summary>
    public const string EngineIconFailed = "换图标失败：";

}
