using System;
using System.Collections.Generic;
using System.Windows;
using System.Windows.Controls;

using InputPlus.Core.Bar;

namespace InputPlus.UI.Controls;

/// <summary>
/// 「更多引擎」面板里的一行格子：<b>自己排、自己管格子</b>，不经过
/// <c>ItemsControl + UniformGrid</c>。
///
/// ## 为什么不再用 ItemsControl（v1.8.16 第三轮，P0-8 收尾）
///
/// 归因数字摆在那里：敲下第 1 个字符「S」总共 87.8ms，其中
/// <c>ScrollIntoView</c> 强制生成那一下占了 <b>70.4ms</b>，而它生成的东西
/// 是 12 个容器 × 4 颗 = <b>48 颗 <see cref="BarCellTile"/></b>。
/// 每颗 <see cref="BarCellTile"/> 构造都要跑一遍 <c>InitializeComponent</c>
/// （BAML 解析 + 十几个元素的可视树），实测约 1.2~1.4ms —— 48 × 1.3 ≈ 62ms。
///
/// 也就是说：**慢的不是筛选，是"每次筛选都把整屏格子重新造一遍"**。
/// 而格子本身与"筛选结果"没有关系 —— 同一颗引擎在 3 种筛选下画的都是
/// 图标 + 名字 + 角标。所以它就该被**复用**，而不是重建。
///
/// 做法：一个进程级的小池（<see cref="BarCellPool"/>）。行被回收（关窗、
/// 换筛选把容器拆了）时把格子还回去，下一个行来租。稳态下 <b>新建 0 颗</b>，
/// 每颗只是换一次 <see cref="BarCellTile.Cell"/> 依赖属性 —— 绑在
/// <c>Cell.*</c> 上的那几条 Binding 会自己刷新（图标 / 名字 / 角标 / 透明）。
///
/// ## 为什么不跟着做"ItemsSource 只挂一次"
///
/// 那是另一条路（复用行对象、原地改集合）。这里没走，理由有两条：
/// ① 归因显示拆旧源只花 5ms、挂新源本身 0.1ms —— 容器这一层的成本本来就不大，
///    真正的 70ms 全在格子构造上；② 原地改集合会让内层 <c>ItemsControl</c>
///    对每一行发 Replace，反而**又造一遍**那 4 颗格子。一次只改一条线，
///    所以只改成本最大的那一条。
///
/// ## 行高为什么是算出来的令牌值
///
/// <see cref="BarTokens.Row.Height"/> = 格高 32 + 间距 4。以前行高靠
/// <c>UniformGrid</c> 量内容得到（32+4），现在直接写死令牌 ——
/// 虚拟化不必为了知道"这行多高"而去实例化它的内容，这在
/// <c>ScrollUnit=Pixel</c> 下是实打实的省。
///
/// ## 为什么这个类是 public
///
/// XAML 不能实例化 internal 类型（<c>&lt;controls:CellRowHost/&gt;</c> 会编译报
/// "类型不可见"）。<see cref="BarCellTile"/> 也是 public，同样的原因。
/// 数据侧的类型（<c>PanelCell</c>）仍然是 internal —— 这里的
/// <see cref="CellsProperty"/> 声明成 <see cref="IEnumerable"/>，
/// 不把内部模型漏到公开面上。
/// </summary>
public sealed class CellRowHost : Panel
{
    /// <summary>这一行要画的格子（<c>PanelCell</c> 序列，按 <see cref="IEnumerable"/> 收）。</summary>
    public static readonly DependencyProperty CellsProperty =
        DependencyProperty.Register(
            nameof(Cells),
            typeof(System.Collections.IEnumerable),
            typeof(CellRowHost),
            new FrameworkPropertyMetadata(null, FrameworkPropertyMetadataOptions.AffectsMeasure, OnCellsChanged));

    /// <summary>这一行分几列（窗口拖宽之后同一批数据会重切成不同的列数）。</summary>
    public static readonly DependencyProperty ColumnsProperty =
        DependencyProperty.Register(
            nameof(Columns),
            typeof(int),
            typeof(CellRowHost),
            new FrameworkPropertyMetadata(1, FrameworkPropertyMetadataOptions.AffectsMeasure, OnColumnsChanged));

    /// <summary>
    /// 格高；<c>0</c> = <see cref="BarTokens.Cell.Height"/>。
    ///
    /// 为什么默认值也要走"0 = 令牌"这一套而不是直接把 32 写进元数据：
    /// 网格页的五个布局字段全部以 0 表示"跟今天一样"（见 <see cref="GridPage"/>），
    /// 这里跟着用同一个哨兵，两边的 0 才指向同一个数。
    /// </summary>
    public static readonly DependencyProperty CellHeightProperty =
        DependencyProperty.Register(
            nameof(CellHeight),
            typeof(double),
            typeof(CellRowHost),
            new FrameworkPropertyMetadata(0.0, FrameworkPropertyMetadataOptions.AffectsMeasure));

    /// <summary>格子间距；<c>0</c> = <see cref="BarTokens.Cell.Gap"/>。</summary>
    public static readonly DependencyProperty CellGapProperty =
        DependencyProperty.Register(
            nameof(CellGap),
            typeof(double),
            typeof(CellRowHost),
            new FrameworkPropertyMetadata(0.0, FrameworkPropertyMetadataOptions.AffectsMeasure));

    /// <summary>圆角；<c>0</c> = 主题里的 <c>Radius.Cell</c>。</summary>
    public static readonly DependencyProperty CellCornerProperty =
        DependencyProperty.Register(
            nameof(CellCorner),
            typeof(double),
            typeof(CellRowHost),
            new FrameworkPropertyMetadata(0.0, FrameworkPropertyMetadataOptions.AffectsMeasure));

    /// <summary>从 <see cref="Cells"/> 取出来的对象，按位置摊平（避免每次都重新枚举）。</summary>
    private readonly List<object> _items = new();

    /// <summary>当前这几颗格子有没有把 <see cref="BarCellTile.Cell"/> 都刷成最新的。</summary>
    private bool _bound;

    public CellRowHost()
    {
        /* 行被回收时（换筛选把容器拆了 / 关窗）把格子还回池子。
         * Unloaded 是唯一能保证"这一行已经离开可视树"的通知 ——
         * Loaded/Unloaded 在 WPF 里成对，不会漏。 */
        Unloaded += (_, _) => ReleaseAll();

        /* 反过来的那一半：同一个行元素被再次挂上可视树时，子元素已经被
         * ReleaseAll 清空，必须让 Measure 重新走"租格子 + 刷数据"那条路，
         * 否则这一行会画成空白（而且是一个**看起来像 bug 的**空白）。 */
        Loaded += (_, _) =>
        {
            _bound = false;
            InvalidateMeasure();
        };
    }

    /// <summary>见 <see cref="CellsProperty"/>。</summary>
    public System.Collections.IEnumerable? Cells
    {
        get => (System.Collections.IEnumerable?)GetValue(CellsProperty);
        set => SetValue(CellsProperty, value);
    }

    /// <summary>见 <see cref="ColumnsProperty"/>。</summary>
    public int Columns
    {
        get => (int)GetValue(ColumnsProperty);
        set => SetValue(ColumnsProperty, value);
    }

    /// <summary>见 <see cref="CellHeightProperty"/>。</summary>
    public double CellHeight
    {
        get => (double)GetValue(CellHeightProperty);
        set => SetValue(CellHeightProperty, value);
    }

    /// <summary>见 <see cref="CellGapProperty"/>。</summary>
    public double CellGap
    {
        get => (double)GetValue(CellGapProperty);
        set => SetValue(CellGapProperty, value);
    }

    /// <summary>见 <see cref="CellCornerProperty"/>。</summary>
    public double CellCorner
    {
        get => (double)GetValue(CellCornerProperty);
        set => SetValue(CellCornerProperty, value);
    }

    private static void OnCellsChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is not CellRowHost host) return;
        /* 只是标记"要重刷"，真正的租格子放在 Measure 里：数据变了但这一行
         * 可能压根没上屏（虚拟化的缓存行也会绑数据），那里不该租任何东西。 */
        host._bound = false;
    }

    private static void OnColumnsChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is not CellRowHost host) return;
        host._bound = false;
    }

    /// <summary>列数（下限 1）。</summary>
    private int ColumnCount => Columns > 0 ? Columns : 1;

    /// <summary>格高：0 走令牌。</summary>
    private double CellHeightValue => CellHeight > 0 ? CellHeight : BarTokens.Cell.Height;

    /// <summary>间距：0 走令牌。</summary>
    private double CellGapValue => CellGap > 0 ? CellGap : BarTokens.Cell.Gap;

    /// <summary>行高 = 格高 + 间距。<b>只在这一处算</b>（量、排、格子外边距三处共用）。</summary>
    private double RowHeightValue => CellHeightValue + CellGapValue;

    // ── 布局 ──

    /// <summary>
    /// 量：行高固定取 <see cref="BarTokens.Row.Height"/>，宽度吃满。
    ///
    /// 每颗格子按 <c>finalWidth / 列数</c> 的槽位量 —— 与原来的
    /// <c>UniformGrid Columns=N</c> 完全同口径（<c>UniformGrid</c> 也是
    /// 把总宽均分，子元素的 <c>Margin</c> 在排布时再内缩）。
    /// </summary>
    protected override Size MeasureOverride(Size availableSize)
    {
        int columns = ColumnCount;
        ReadCells();

        int count = Math.Min(columns, _items.Count);
        EnsureChildren(count);

        double width = availableSize.Width;
        if (double.IsNaN(width) || double.IsInfinity(width))
        {
            /* 无约束宽（理论上不会：列表项是 Stretch 的）。给一个"每列最小宽"的
             * 底，免得算出 0 宽把格子压成线。 */
            width = BarTokens.Cell.MinWidth * columns;
        }

        double slot = width / columns;
        double rowHeight = RowHeightValue;
        foreach (UIElement child in InternalChildren)
        {
            child.Measure(new Size(slot, rowHeight));
        }

        if (!_bound) BindCells(count);
        return new Size(width, rowHeight);
    }

    /// <summary>排：等宽槽位、单行、从 0 起。</summary>
    protected override Size ArrangeOverride(Size finalSize)
    {
        int columns = ColumnCount;
        double slot = finalSize.Width / columns;
        double rowHeight = RowHeightValue;

        for (int i = 0; i < InternalChildren.Count; i++)
        {
            /* 槽位宽高给满，格子自己的 Margin（0,0,4,4 = BarTokens.Cell.Gap）
             * 会在排布时内缩 —— 视觉上就是原来那 4px 间距。 */
            InternalChildren[i].Arrange(new Rect(i * slot, 0, slot, rowHeight));
        }
        return finalSize;
    }

    // ── 格子池 ──

    /// <summary>把 <see cref="Cells"/> 摊进 <see cref="_items"/>。空 / 非集合都当 0 条。</summary>
    private void ReadCells()
    {
        _items.Clear();
        if (Cells is not System.Collections.IEnumerable source) return;
        foreach (object? one in source)
        {
            if (one == null) continue;
            _items.Add(one);
        }
    }

    /// <summary>让子元素个数等于 <paramref name="count"/>：少了租、多了还。</summary>
    private void EnsureChildren(int count)
    {
        while (InternalChildren.Count > count)
        {
            UIElement last = InternalChildren[InternalChildren.Count - 1];
            InternalChildren.RemoveAt(InternalChildren.Count - 1);
            if (last is BarCellTile tile) BarCellPool.Return(tile);
        }

        while (InternalChildren.Count < count)
        {
            InternalChildren.Add(BarCellPool.Rent());
        }

        /* 间距 / 圆角**每一轮都刷**，不是只在租的时候设一次：
         * 格子是从池子里复用的，同一个行元素也可能换一批数据（间距从 4 变 10）。
         * 只在 Rent 时设的话，症状是"拖了间距滑块，已经显示着的那几行没变"。 */
        ApplyGeometry();
    }

    /// <summary>把当前这一行的间距与圆角刷到每颗格子上。</summary>
    private void ApplyGeometry()
    {
        double gap = CellGapValue;
        double corner = CellCorner;
        var margin = new Thickness(0, 0, gap, gap);

        foreach (UIElement child in InternalChildren)
        {
            if (child is not BarCellTile tile) continue;
            tile.Margin = margin;
            /* 高度也要一起改：格子的 Height 是 XAML 里的本地值，本地值会盖住排布
             * 给出的高度 —— 不设的话"格高 60"只会把行拉高，格子还是 32（见 SetHeight）。 */
            tile.SetHeight(CellHeight);
            tile.SetCorner(corner);
        }
    }

    /// <summary>把租来的格子刷成这一行的数据。<b>只是换依赖属性，不建任何可视树。</b></summary>
    private void BindCells(int count)
    {
        for (int i = 0; i < count && i < InternalChildren.Count; i++)
        {
            if (InternalChildren[i] is BarCellTile tile) tile.Cell = _items[i];
        }
        _bound = true;
    }

    /// <summary>把这一行的格子全部还回池子（行被回收 / 窗口关闭时）。</summary>
    private void ReleaseAll()
    {
        for (int i = InternalChildren.Count - 1; i >= 0; i--)
        {
            UIElement child = InternalChildren[i];
            InternalChildren.RemoveAt(i);
            if (child is BarCellTile tile) BarCellPool.Return(tile);
        }
        _bound = false;
    }
}

/// <summary>
/// <see cref="BarCellTile"/> 的进程级复用池。
///
/// ## 一句话
///
/// 格子贵在"造"（BAML + 可视树 ≈ 1.3ms），贱在"改"（换一个依赖属性 ≈ 微秒）。
/// 所以造过的不要扔，下一个用得上的人接着用。
///
/// ## 上限为什么不设成无限
///
/// 池子里的格子在关窗之后仍然活着（它们不挂在任何可视树上，但要占内存）。
/// 上限 128 是"两个满屏"（一屏约 48 颗）—— 再多就是纯占内存，
/// 而真实使用里同时存在的行不会超过这个数。
///
/// ## 为什么每次 <see cref="Return"/> 都要清 <see cref="BarCellTile.Cell"/>
///
/// 不清的话，池子里躺着的格子会一路把 <c>PanelCell</c> 绑住，
/// 而 <c>PanelCell</c> 又牵着图标位图 —— 关窗之后那块内存就一直不回收，
/// 内存红线（≤30MB）会在"开关十几次面板"之后破掉。清成 null 之后，
/// 格子只剩自己的可视树，与数据完全脱钩。
/// </summary>
internal static class BarCellPool
{
    /// <summary>池子最多留多少颗（两个满屏）。</summary>
    private const int Capacity = 128;

    private static readonly Stack<BarCellTile> Free = new();

    /// <summary>池子里此刻有多少颗（基准打这个数）。</summary>
    internal static int Count
    {
        get { lock (Free) { return Free.Count; } }
    }

    /// <summary>租一颗：池里有就复用，没有才新建。</summary>
    internal static BarCellTile Rent()
    {
        BarCellTile? tile = null;
        lock (Free)
        {
            if (Free.Count > 0) tile = Free.Pop();
        }

        tile ??= new BarCellTile();

        /* 间距是"模板里那颗格子的 Margin"，原来写死在 DataTemplate 上
         * （Margin="0,0,4,4"）。现在格子由代码租出来，间距就在这里补 ——
         * 值取 BarTokens.Cell.Gap，与横条同一份令牌。 */
        tile.Margin = new Thickness(0, 0, BarTokens.Cell.Gap, BarTokens.Cell.Gap);
        return tile;
    }

    /// <summary>还一颗。调用方必须**已经**把它从父元素上摘下来。</summary>
    internal static void Return(BarCellTile? tile)
    {
        if (tile == null) return;

        /* 还之前先与数据脱钩：不然池子会把 PanelCell（连同图标位图）留住。 */
        try { tile.Cell = null; }
        catch (Exception) { /* 拆绑定失败不影响复用，下一次 Rent 会重设 */ }

        lock (Free)
        {
            if (Free.Count >= Capacity) return;
            Free.Push(tile);
        }
    }
}
