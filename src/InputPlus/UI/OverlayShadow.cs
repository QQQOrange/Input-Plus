using System.Collections.Generic;
using System.ComponentModel;
using System.Windows.Media;
using System.Windows.Media.Effects;

namespace InputPlus.UI;

/// <summary>
/// 「浮层阴影」总开关在**纯 WPF 浮层**上的落点。
///
/// 为什么不逐元素改：投影在这些窗口里是写在 XAML 上的 <c>DropShadowEffect</c>
/// （右键菜单卡、文件对话框横条、搜索面板）。想关掉它，直觉做法是遍历视觉树把
/// <c>Effect</c> 置空 —— 那既慢又脆（模板里的元素还没生成、名字还拿不到）。
///
/// 为什么不是"改那个 Effect 的 Opacity"：试过，**行不通**。样式一旦密封
/// （<c>Style.Seal</c>），Setter 里的 <c>Freezable</c> 会被 WPF 冻结成只读，
/// 之后任何写入都抛 <c>InvalidOperationException: 因为它处于只读状态</c> ——
/// 自检就是这么炸的（v1.8.14 第一版）。把实例冻在样式里、又想运行时改它，这两件事
/// 在 WPF 里天然互斥。
///
/// 所以改成**绑定**：样式/元素上的 <c>Effect</c> 绑到 <see cref="State"/> 的同名属性，
/// 关掉时那些属性返回 <c>null</c>、打开时返回共享实例。好处有三个：
///   · 关掉时 Effect 真的是 null —— 连"把内容渲进中间位图再乘 0"那一步都省了，
///     比置 <c>Opacity = 0</c> 更彻底（这也是"完全无影"字面意义上的实现）；
///   · 绑定源是普通对象，不会被冻结，切换时无需碰任何元素；
///   · 绑定表达式会自己把新值推到所有活着的元素上，不用遍历树。
///
/// **不在本类管辖范围内的浮层**（写在这里免得下次有人以为漏了）：
///   · 玻璃面（横条 / 展开面板 / 网格页）—— 投影是原生着色器画的，
///     开关走 <see cref="Core.Glass.LiquidRuntime.ShadowStrength"/>；
///   · 划词横条 —— 它用的是老的 <c>LiquidGlass.SetParams</c> 接口，没有材质投影；
///   · 手势录制 / 按键捕获提示 —— "三层递减底衬"，刻意不用 DropShadowEffect
///     （它们是会动的 HUD，效果类投影每帧都要把整块内容渲到中间位图）。
/// </summary>
public static class OverlayShadow
{
    /// <summary>一张浮层的出厂参数。开关只决定"用不用它"，模糊半径/偏移/方向永远是这里的值。</summary>
    private sealed class Surface
    {
        public Surface(double blur, double depth, double opacity, double direction)
        {
            Blur = blur;
            Depth = depth;
            Opacity = opacity;
            Direction = direction;
            /* 共享实例在建表时一次建好。**只会被赋到 Effect 上，永远不改它的属性** ——
             * 一旦它进过密封的样式就被 WPF 冻结了，写属性会抛"处于只读状态"（见类注释）。 */
            Effect = new DropShadowEffect
            {
                BlurRadius = blur,
                ShadowDepth = depth,
                Direction = direction,
                Opacity = opacity,
                Color = Colors.Black,
            };
        }

        public double Blur { get; }
        public double Depth { get; }
        public double Opacity { get; }
        public double Direction { get; }

        public DropShadowEffect Effect { get; }
    }

    /* ⚠ 声明顺序有意义：下面几个字段在初始化时就调 Make()，而 Make() 往 All 里登记。
     * 把 All 挪到后面 = 静态初始化跑到一半时 All 还是 null → TypeInitializationException。 */
    private static readonly List<Surface> All = new();

    private static readonly Surface MenuCardSurface = Make(blur: 16, depth: 0, opacity: 0.18);
    private static readonly Surface DialogBarSurface = Make(blur: 16, depth: 3, opacity: 0.38);
    private static readonly Surface SearchPanelSurface = Make(blur: 26, depth: 4, opacity: 0.35);

    /// <summary>绑定源：XAML 通过它拿"这一刻该不该有影子"。</summary>
    private static readonly ShadowState _state = new();

    /// <summary>XAML 侧的绑定源。三个属性与三张浮层一一对应，值为 <c>null</c> 表示"这张不要影子"。</summary>
    public static ShadowState Source => _state;

    /// <summary>最近一次 <see cref="Apply"/> 的结果 —— 给自检和诊断用。</summary>
    public static bool Enabled { get; private set; }

    /// <summary>受管的浮层张数。</summary>
    public static int SurfaceCount => All.Count;

    private static Surface Make(double blur, double depth, double opacity, double direction = 270)
    {
        var s = new Surface(blur, depth, opacity, direction);
        All.Add(s);
        /* 一个实例反复赋给不同元素是允许的，而且能让"打开之后是不是原来那一份"
         * 用引用相等来验（见 SelfTest.Shadow.cs）。 */
        return s;
    }

    /// <summary>
    /// 按开关刷新所有浮层的投影。幂等，可以反复调。
    ///
    /// 只翻一个 bool 然后发通知 —— 不碰任何元素、不改任何 Effect。
    /// 活着的元素靠绑定自己收新值；还没建的元素下次绑定时直接拿到正确结果。
    /// </summary>
    public static void Apply(bool on)
    {
        Enabled = on;
        _state.RaiseAll();
    }

    /// <summary>第 <paramref name="index"/> 张浮层此刻生效的（模糊半径, 不透明度）；关掉时是 (0, 0)。</summary>
    public static (double Blur, double Opacity) Current(int index)
        => index < 0 || index >= All.Count || !Enabled
            ? (0, 0)
            : (All[index].Blur, All[index].Opacity);

    /// <summary>第 <paramref name="index"/> 张浮层的出厂（模糊半径, 不透明度） —— 自检用来核对"还原对不对"。</summary>
    public static (double Blur, double Opacity) Factory(int index)
        => index < 0 || index >= All.Count
            ? (double.NaN, double.NaN)
            : (All[index].Blur, All[index].Opacity);

    /// <summary>第 <paramref name="index"/> 张浮层此刻拿到的实例（关掉时是 null） —— 自检用。</summary>
    public static DropShadowEffect? Instance(int index)
        => index switch
        {
            0 => _state.MenuCard,
            1 => _state.DialogBar,
            2 => _state.SearchPanel,
            _ => null,
        };

    /// <summary>一行说明，进 settings 落盘文本与自检日志。</summary>
    public static string Describe()
        => (Enabled ? "有影" : "无影") + "（" + All.Count + " 张纯 WPF 浮层）";

    /// <summary>
    /// 三个绑定源属性。
    ///
    /// 为什么需要 <see cref="INotifyPropertyChanged"/>：<c>Effect</c> 是 DP，
    /// 绑到普通对象上只有在源发通知时才会重算。没有它，点开关之后已经建好的
    /// 菜单卡片会一直带着旧值 —— 正是"设了不生效"那种症状。
    /// </summary>
    public sealed class ShadowState : INotifyPropertyChanged
    {
        public event PropertyChangedEventHandler? PropertyChanged;

        /// <summary>右键菜单卡片（手势菜单）。</summary>
        public DropShadowEffect? MenuCard => Enabled ? MenuCardSurface.Effect : null;

        /// <summary>文件对话框里的划词横条 —— 它贴在系统对话框上，比别的浮层更需要"浮起来"。</summary>
        public DropShadowEffect? DialogBar => Enabled ? DialogBarSurface.Effect : null;

        /// <summary>搜索面板（主搜索浮层）。</summary>
        public DropShadowEffect? SearchPanel => Enabled ? SearchPanelSurface.Effect : null;

        internal void RaiseAll()
        {
            PropertyChangedEventHandler? h = PropertyChanged;
            if (h == null) return;
            h(this, new PropertyChangedEventArgs(nameof(MenuCard)));
            h(this, new PropertyChangedEventArgs(nameof(DialogBar)));
            h(this, new PropertyChangedEventArgs(nameof(SearchPanel)));
        }
    }
}
