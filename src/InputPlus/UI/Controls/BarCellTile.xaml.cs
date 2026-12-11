using System;
using System.Threading;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using InputPlus.Core;
using InputPlus.Core.Bar;

namespace InputPlus.UI.Controls;

/// <summary>
/// 「更多引擎」面板里的一颗格子（图标 + 名字 + 角标）。
///
/// ## 为什么是一个 <see cref="UserControl"/> 而不是一段 DataTemplate
///
/// 一屏会实例化四十多颗，虚拟化回收时同一份模板要被复用几十次。写成
/// <see cref="UserControl"/> 的好处是"一套可视树、一个强类型数据源（<see cref="Cell"/>）"：
/// 图标到位的换图、按下态的底色、角标的三种配色都收敛在这个类里，
/// 面板那边只需要 <c>Cell="{Binding}"</c> 一行。
///
/// ## 主题响应
///
/// 所有变色都走 <c>SetResourceReference</c>（等价于 XAML 的 <c>DynamicResource</c>），
/// **不用** <c>TryFindResource</c> 取一次就写死 —— 后者会让"面板开着时切深色"
/// 只有新出现的格子变色，已经在屏上的那批保持旧色（P1-6 的反例）。
/// </summary>
public partial class BarCellTile : UserControl
{
    /// <summary>
    /// 进程内一共构造了多少颗格子。**只给基准用**（<c>--panel-bench</c> 的归因计数）。
    ///
    /// 为什么值得留一个计数：格子的构造要跑一遍 <c>InitializeComponent</c>（BAML 解析 +
    /// 一整套可视树），是所有开销里最重的一件。而"一屏四十多颗"这个数字在真实会话里
    /// 应该是**可见行 + 缓存行**乘列数，不该随命中数（203）线性涨。一旦它涨了，
    /// 就说明虚拟化只虚拟化了"行"这一层、行内容在数据侧或模板里被提前建全了。
    /// 没有这个计数，只能靠"感觉变快了"来判断优化是否生效。
    /// </summary>
    private static int _created;

    /// <summary>从上次 <see cref="ResetCreated"/> 起新建的格子数。</summary>
    internal static int Created => Volatile.Read(ref _created);

    /// <summary>把计数归零（基准每次测量前调一次）。</summary>
    internal static void ResetCreated() => Volatile.Write(ref _created, 0);

    /// <summary>这颗格子画的是哪个引擎。</summary>
    public static readonly DependencyProperty CellProperty =
        DependencyProperty.Register(
            nameof(Cell),
            typeof(object),
            typeof(BarCellTile),
            new PropertyMetadata(null, OnCellChanged));

    public BarCellTile()
    {
        Interlocked.Increment(ref _created);
        InitializeComponent();

        /* 悬停与"划出去就松开"这两个事件在 XAML 里没有挂（那里只挂了按下/抬起/离开），
         * 统一在构造里接，免得模板里三处分散。 */
        Hit.MouseEnter += (_, _) => ApplyHover();
        Hit.MouseLeave += (_, _) => ClearFeedback();

        ApplyBadgeForeground();
    }

    /// <summary>
    /// 数据源（面板里的 <c>PanelCell</c>）。声明成 <see cref="object"/> 是为了让本控件
    /// 不必引用 <c>UI.Windows</c> 里的内部模型 —— 取值走 <see cref="IBarCellModel"/> 接口，
    /// 强类型、无反射（理由见 <see cref="KindOfCell"/>）。
    /// </summary>
    public object? Cell
    {
        get => GetValue(CellProperty);
        set => SetValue(CellProperty, value);
    }

    private static void OnCellChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is not BarCellTile tile) return;
        tile.ApplyBadgeForeground();
        tile.ClearFeedback();
    }

    /// <summary>
    /// 角标前景色跟着 kind 换：搜 = 中性、开 = 绿、键 = 琥珀。
    ///
    /// 背景色在 XAML 里由 DataTrigger 换（三种底都只是令牌引用，放 XAML 更直观）；
    /// 前景色必须在这里换 —— <see cref="TextBlock.ForegroundProperty"/> 在
    /// <c>BadgeText</c> 上被三处触发共用，写进 XAML 会变成一个三元嵌套的 Style。
    /// </summary>
    private void ApplyBadgeForeground()
    {
        string key = BarCellKinds.ForegroundKey(KindOfCell());
        try
        {
            BadgeText.SetResourceReference(TextBlock.ForegroundProperty, key);
        }
        catch (Exception ex)
        {
            CoreLog.Swallow(ex, "面板角标配色");
        }
    }

    /// <summary>
    /// 读数据源的角标种类。
    ///
    /// **不要**改回反射（<c>GetProperty("BadgeKind")</c>）：v1.8.16 第二轮之前就是这么写的，
    /// 把 <c>PanelCell.BadgeKind</c> 改个名，反射读不到 → 静默返回空串 → 所有角标退成
    /// 「搜」的灰蓝色，编译 0 错误、自检 0 失败。现在走 <see cref="IBarCellModel"/> 接口，
    /// 改名 / 改签名都是**编译错误**。
    /// </summary>
    private BarCellKind KindOfCell()
    {
        return Cell is IBarCellModel model ? model.Kind : BarCellKind.None;
    }

    // ── 悬停 / 按下（P1-3：四块表面共用同一个按下色令牌）──

    private void ApplyHover()
    {
        try
        {
            if (Mouse.LeftButton == MouseButtonState.Pressed)
            {
                Hit.SetResourceReference(Border.BackgroundProperty, BarTokens.Keys.OverlayRowActive);
                return;
            }
            Hit.SetResourceReference(Border.BackgroundProperty, "Brush.OverlayRowHover");
        }
        catch (Exception ex)
        {
            CoreLog.Swallow(ex, "面板格子悬停");
        }
    }

    private void ClearFeedback()
    {
        try
        {
            /* ClearValue 而不是赋 Transparent：回头再 SetResourceReference 时，
             * 局部值与资源引用会打架（谁最后设置谁生效，但"透明"是一个看得见的值）。 */
            Hit.ClearValue(Border.BackgroundProperty);
        }
        catch (Exception ex)
        {
            CoreLog.Swallow(ex, "面板格子复原");
        }
    }

    private void OnPressDown(object sender, MouseButtonEventArgs e)
    {
        try
        {
            Hit.SetResourceReference(Border.BackgroundProperty, BarTokens.Keys.OverlayRowActive);
        }
        catch (Exception ex)
        {
            CoreLog.Swallow(ex, "面板格子按下");
        }
        /* 不设 Handled：点击的语义在面板那一层统一收口（见 BarGridWindow.Panel.cs 的
         * OnBlockLeftUp）——这里只负责一帧按下反馈。 */
    }

    private void OnPressUp(object sender, MouseButtonEventArgs e)
    {
        /* 抬起之后回 hover 或回透明，取决于指针还在不在上面。 */
        if (IsMouseOver) ApplyHover();
        else ClearFeedback();
    }

    private void OnPressCancel(object sender, MouseEventArgs e) => ClearFeedback();

    /* ── 几何（T03）───────────────────────────────────────────────────────
     *
     * 「这一格现在是按哪个几何画的」记在这里，因为 GridPageLayout 的间距 / 格高 /
     * 圆角是**每颗格子各不相同地复用**的（格子来自进程级池子），而
     * <c>CellRowHost.ApplyGeometry</c> 每轮量都会把这些值刷一遍。
     *
     * 为什么要记：刷值这条路上有两个"设一次就够"的动作 ——
     * <c>SetResourceReference</c> 和 <c>Height=</c>。每帧无条件重设会不断换掉
     * 依赖属性的表达式 / 值，量布局期间反复失效是那种"CPU 25%、界面不卡但一直重排"
     * 的隐性毛病。记下来比"只在 Rent 时设"安全：同一颗格子换数据（同一行复用、
     * 或者从池子借给另一页）时值会不同，比较一下就重设。
     */

    /// <summary>已经画上去的格高；<c>-1</c> = 从没动过（还是 XAML 的令牌默认值）。</summary>
    private double _appliedHeight = -1;

    /// <summary>已经画上去的圆角；<c>-1</c> = 从没动过。</summary>
    private double _appliedCorner = -1;

    /// <summary>
    /// 改这一格的圆角；<c>0</c> = **恢复主题里的 <c>Radius.Cell</c>**。
    ///
    /// 为什么 0 不能走 <c>ClearValue</c>：XAML 里那个 <c>CornerRadius="{DynamicResource Radius.Cell}"</c>
    /// 是一个本地值，<c>ClearValue</c> 会把整条抹掉 —— 圆角变成 0（直角），
    /// 而用户填 0 的本意是"跟今天一样"。所以恢复走 <c>SetResourceReference</c>，
    /// 与 <see cref="ApplyHover"/> / <see cref="ClearFeedback"/> 是同一套做法。
    /// </summary>
    internal void SetCorner(double radius)
    {
        double want = radius > 0 ? radius : 0;
        if (Math.Abs(_appliedCorner - want) < 0.001) return;

        try
        {
            if (want <= 0) Hit.SetResourceReference(Border.CornerRadiusProperty, BarTokens.Keys.RadiusCell);
            else Hit.CornerRadius = new CornerRadius(want);
            _appliedCorner = want;
        }
        catch (Exception ex)
        {
            CoreLog.Swallow(ex, "面板格子圆角");
        }
    }

    /// <summary>
    /// 改这一格的高度；<c>0</c> = **恢复主题里的 <c>Bar.Cell.Height</c>**。
    ///
    /// 光让 <see cref="Core.Bar.GridPageLayout"/> 把行高算大是不够的：这颗格子的
    /// <c>Height</c> 在 XAML 里是本地值（<c>{DynamicResource Bar.Cell.Height}</c>），
    /// 本地值会盖住排布给的高度 —— 症状是"把格高调到 60，行变高了、格子还是 32 高，
    /// 中间留一道 28px 的空白"。所以高度必须一起改。
    ///
    /// 恢复默认同样不能走 <c>ClearValue</c>（会抹成"没有高度"，整行塌成 0），
    /// 走 <c>SetResourceReference</c>，与 <see cref="SetCorner"/> 同一个理由。
    /// </summary>
    internal void SetHeight(double height)
    {
        double want = height > 0 ? height : 0;
        if (Math.Abs(_appliedHeight - want) < 0.001) return;

        try
        {
            if (want <= 0) SetResourceReference(FrameworkElement.HeightProperty, BarTokens.Keys.CellHeight);
            else Height = want;
            _appliedHeight = want;
        }
        catch (Exception ex)
        {
            CoreLog.Swallow(ex, "面板格子高度");
        }
    }
}
