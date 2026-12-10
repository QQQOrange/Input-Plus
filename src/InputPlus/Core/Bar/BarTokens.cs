namespace InputPlus.Core.Bar;

/// <summary>
/// 四块表面（横条 / 更多引擎面板 / 网格页 / 右键菜单与悬停提示）共用的**代码侧**令牌。
///
/// ## 分工（每个值只在一处存在）
///
/// <list type="bullet">
///   <item>随主题变的颜色 → <c>Theme/Light.xaml</c> + <c>Theme/Dark.xaml</c>
///         （主题切换 = 换这两份字典，放别处切主题不跟着变）；</item>
///   <item>与主题无关的尺寸 / 字号 / 圆角 → <c>Theme/Controls.xaml</c>
///         （放主题色文件里会被复制两份，迟早分叉）；</item>
///   <item><b>XAML 表达不了的东西</b> → 这里：动画时长、缓动、布局算式，
///         以及 <see cref="Keys"/> 里那批资源键名常量。</item>
/// </list>
///
/// 所以本文件**不重复声明任何 XAML 已拥有的值**，只持键名 + 代码独占的数值。
/// 这是这套方案能长期不腐化的唯一保证 —— 一旦这里开始抄 XAML 的数字，
/// 迟早出现"改了 XAML，C# 那边还是旧值"的静默偏差。
///
/// ## 为什么键名必须是常量
///
/// C# 侧取令牌只能 <c>TryFindResource("Brush.xxx")</c>，键名写错**不报错**，
/// 表现是"这块没颜色 / 没圆角"，而 WPF 不会在日志里留一个字。
/// 用常量的话，写错就是编译错误。
/// </summary>
public static class BarTokens
{
    /// <summary>
    /// XAML 资源键名。与 <c>Theme/Light.xaml</c>、<c>Theme/Dark.xaml</c>、
    /// <c>Theme/Controls.xaml</c> 里的 <c>x:Key</c> 逐字一致 —— 改一处必须改两处。
    /// </summary>
    public static class Keys
    {
        // ── 随主题变的颜色（Light.xaml / Dark.xaml 各一份）──
        public const string OverlayRowActive = "Brush.OverlayRowActive";
        public const string KindSearchFg      = "Brush.KindSearchFg";
        public const string KindSearchBg      = "Brush.KindSearchBg";
        public const string KindOpenFg        = "Brush.KindOpenFg";
        public const string KindOpenBg        = "Brush.KindOpenBg";
        public const string KindHotkeyFg      = "Brush.KindHotkeyFg";
        public const string KindHotkeyBg      = "Brush.KindHotkeyBg";

        // ── 与主题无关的圆角（Controls.xaml）──
        public const string RadiusPanel       = "Radius.Panel";
        public const string RadiusCell        = "Radius.Cell";

        // ── 与主题无关的字号（Controls.xaml）──
        public const string SizeCaption       = "Size.Caption";
        public const string SizeBodySmall     = "Size.BodySmall";

        // ── 与主题无关的尺寸（Controls.xaml）──
        public const string CellHeight        = "Bar.Cell.Height";
        public const string CellIcon          = "Bar.Cell.Icon";
        public const string CellMinWidth      = "Bar.Cell.MinWidth";
        public const string PillHeight        = "Bar.Pill.Height";
        public const string BadgeHeight       = "Bar.Badge.Height";
        public const string Space1            = "Space.1";
        public const string Space2            = "Space.2";
        public const string Space3            = "Space.3";
    }

    /// <summary>
    /// 格子的几何（DIP）。与 <c>Theme/Controls.xaml</c> 的 <c>Bar.Cell.*</c> 同值 ——
    /// 改一处必须改两处；两边不一致的症状是"XAML 画的格子和 C# 算的列数对不上"，
    /// 表现为最后一行挤出边界。<c>tools/check-bar-tokens.ps1</c> 会盯着新增的裸数字。
    /// </summary>
    public static class Cell
    {
        /// <summary>格子高。32 = 图标 20 + 上下各 6 的呼吸。</summary>
        public const double Height = 32;

        /// <summary>图标容器边长。20 是"一屏能放 44 颗且认得出图形"的折中。</summary>
        public const double Icon = 20;

        /// <summary><c>minmax(120px, 1fr)</c> 里的那个 120。</summary>
        public const double MinWidth = 120;

        /// <summary>格子之间的 gap（横竖同值）。</summary>
        public const double Gap = 4;

        /// <summary>格子内左边距（图标离格子左边）。</summary>
        public const double PadLeft = 6;

        /// <summary>格子内右边距（名字省略号到格子右边的距离）。</summary>
        public const double PadRight = 8;
    }

    /// <summary>虚拟化行的几何。</summary>
    public static class Row
    {
        /// <summary>
        /// 行高 = 格子高 + 行间距。虚拟化（<c>ScrollUnit=Pixel</c>）按这个值算滚动偏移，
        /// 与 XAML 里 <c>PanelRowBlock</c> 模板的 Margin 必须一致。
        /// </summary>
        public const double Height = Cell.Height + Cell.Gap;
    }

    /// <summary>
    /// 面板窗口的几何。**算式只写在这一处**，XAML 里只引用资源键或
    /// <c>{x:Static}</c>，不再各写一个数字。
    /// </summary>
    public static class Panel
    {
        /// <summary>面板内边距（四边同值，与 <see cref="Keys.RadiusPanel"/> 的 12 配）。</summary>
        public const double Padding = 12;

        /// <summary>头部那一行的高度（= 搜索框 / 页签条 / 图标按钮的高度）。</summary>
        public const double HeadHeight = 32;

        /// <summary>头部与下一行之间、以及筛子行与身体之间的间距。</summary>
        public const double HeadGap = 10;

        /// <summary>大类胶囊行高。</summary>
        public const double PillRowHeight = 24;

        /// <summary>
        /// 身体区高度。400 而不是 380：
        /// 「最近使用」非空时它占掉约 56（标题 18 + 行 32 + 间距 6），
        /// 380−56 = 324 → 9 行 × 4 列 = 36 颗，正好卡在"首屏 ≥36"那条线上、没有一点余量。
        /// 抬到 400 之后是 9.5 行 → 36 颗（最近使用在）/ 11 行 → 44 颗（不在）。
        /// </summary>
        public const double BodyHeight = 400;

        /// <summary>身体区最小高（窗口拖到 <see cref="MinHeight"/> 时的取值，8 行）。</summary>
        public const double BodyMinHeight = 288;

        /// <summary>身体与底栏之间的间距。</summary>
        public const double FootGap = 9;

        /// <summary>底栏高度。</summary>
        public const double FootHeight = 22;

        /// <summary>默认宽。</summary>
        public const double DefaultWidth = 560;

        /// <summary>
        /// 默认高。算式 24(padding×2) + 32 + 10 + 24 + 10 + 400 + 9 + 22 = 531，
        /// **取整到 532**（奇数码会让 1px 描边落在半像素上，150% DPI 下发虚）。
        /// 见设计 §3.1.4。
        /// </summary>
        public const double DefaultHeight = 532;

        /// <summary>最小宽。</summary>
        public const double MinWidth = 520;

        /// <summary>最小高（用户自己拖小不追责：body 288 → 8 行 → 32 颗）。</summary>
        public const double MinHeight = 420;

        /// <summary>最大宽（再宽就是"一行 6 颗"，扫视反而变慢）。</summary>
        public const double MaxWidth = 720;

        /// <summary>最大高占工作区的比例（老笔记本 768 高时才用得上）。</summary>
        public const double MaxHeightRatio = 0.8;

        /// <summary>
        /// 滚动条让位宽。主题里的 <c>ScrollBarWidth</c> 是 7，这里留 8 ——
        /// 算列数时宁可少算一像素，也不要出现"最后一列被滚动条压掉一条边"。
        /// </summary>
        public const double ScrollGutter = 8;
    }

    /// <summary>入场动画。QA 的 <c>cubic-bezier(.22,1,.36,1)</c> 在 WPF 侧的对应物。</summary>
    public static class Anim
    {
        /// <summary>整块淡入时长（只有 Opacity，**不带 transform**）。</summary>
        public const int PanelFadeMs = 150;

        /// <summary>头 / 身 / 尾各自的落位时长。</summary>
        public const int PanelRiseMs = 190;

        /// <summary>身体比头部晚起跑。</summary>
        public const int BodyDelayMs = 10;

        /// <summary>尾部再晚一点。</summary>
        public const int FootDelayMs = 20;

        /// <summary>落位的起点偏移（从上方 7px 落下来）。</summary>
        public const double RiseOffsetY = -7;

        /* 下面两个是设计 §3.4 原本要的"搜索框聚焦时长宽"，**本轮没有启用**：
         * 那个宽动画在 QA 里成立，是因为它的搜索框是固定宽度、右边空着；
         * 我们这一行是 搜索框(*) + 页签 + 二维码 + 关闭，搜索框吃掉 `*` 列，
         * 给它写死一个 Width 反而会把它从 ~470 缩到 180，四颗格子的横向节奏当场断掉。
         * 实际做法是聚焦时把描边换成 Brush.Accent（见 BarGridWindow.Panel.cs 的
         * OnSearchGotFocus）。常量留在这里是为了让"当初想过这条路"可查 ——
         * 真要恢复，改的是那两处事件，不是这里。 */

        /// <summary>搜索框聚焦时的宽度（从 MinWidth 140 长到 180）。<b>本轮未启用</b>，见上方说明。</summary>
        public const double SearchFocusWidth = 180;

        /// <summary>搜索框聚焦时的宽度动画时长。<b>本轮未启用</b>，见上方说明。</summary>
        public const int SearchGrowMs = 120;

        /// <summary>
        /// 缓动。QA 是 <c>cubic-bezier(.22, 1, .36, 1)</c>；
        /// WPF 的 <see cref="System.Windows.Media.Animation.QuinticEase"/> + EaseOut
        /// = <c>cubic-bezier(.23,1,.32,1)</c>，与目标差 0.01 / 0.04，肉眼无差。
        /// **不用** <c>CubicEase EaseOut</c>（= .215,.61,.355,1，中段明显偏慢，"落位"感不足）。
        /// </summary>
        public static System.Windows.Media.Animation.IEasingFunction Ease()
            => new System.Windows.Media.Animation.QuinticEase
            {
                EasingMode = System.Windows.Media.Animation.EasingMode.EaseOut,
            };
    }

    /// <summary>图标分批解码队列的节奏。</summary>
    public static class Pump
    {
        /// <summary>每一档解几张。6 张 × 平均 2.7KB，解一次不到 2ms，不会顶掉一帧。</summary>
        public const int Batch = 6;

        /// <summary>两档之间的间隔。16ms ≈ 60fps 的一帧，用户看到的仍然是"立刻有图"。</summary>
        public const int TickMs = 16;
    }

    /// <summary>右上角那枚「搜 / 开 / 键」角标的几何。</summary>
    public static class Badge
    {
        /// <summary>角标高。</summary>
        public const double Height = 15;

        /// <summary>角标最小宽（一个字也要撑成方块）。</summary>
        public const double MinWidth = 15;

        /// <summary>离格子顶边。</summary>
        public const double Top = 2;

        /// <summary>离格子右边。</summary>
        public const double Right = 3;
    }
}
