using System;
using System.Collections.Generic;

namespace InputPlus.Core.Bar;

/// <summary>
/// 网格页里的一格：第几行第几列 + 它的矩形（DIP，相对面板身体区左上角）。
///
/// 纯数据、不碰 WPF（<c>Core</c> 纪律）。窗口那边把它当"该摆在哪"的唯一答案，
/// 自检那边直接拿它当断言对象 —— 同一个结构被两边读，就不会出现
/// "预览和真弹出来的不一样"。
/// </summary>
public readonly struct GridCellRect
{
    public GridCellRect(int row, int col, double x, double y, double width, double height)
    {
        Row = row;
        Col = col;
        X = x;
        Y = y;
        Width = width;
        Height = height;
    }

    /// <summary>行号（从 0 起）。</summary>
    public int Row { get; }

    /// <summary>列号（从 0 起）。</summary>
    public int Col { get; }

    /// <summary>左边距。</summary>
    public double X { get; }

    /// <summary>上边距。</summary>
    public double Y { get; }

    /// <summary>格宽。</summary>
    public double Width { get; }

    /// <summary>格高。</summary>
    public double Height { get; }

    /// <summary>右下角坐标（自检里用来核"有没有出界 / 有没有留空洞"）。</summary>
    public double Right => X + Width;

    /// <summary>下边界坐标。</summary>
    public double Bottom => Y + Height;

    public override string ToString()
        => "(" + Row + "," + Col + ") " + X.ToString("0.##") + "," + Y.ToString("0.##")
           + " " + Width.ToString("0.##") + "×" + Height.ToString("0.##");
}

/// <summary>
/// 一页的布局结算结果：几列、几行、格子多大、间距多少、圆角多少。
///
/// <see cref="MinCellWidth"/> / <see cref="Gap"/> 记的是**真正喂给
/// <see cref="PanelChunker.ColumnsFor"/> 的那两个入参**，而不是用户填的原值 ——
/// 这是"五字段全 0 时走的还是今天那条代码路径"能被断言、而不是只能靠肉眼看的唯一办法。
/// </summary>
public readonly struct GridPageMetrics
{
    public GridPageMetrics(int columns, int rows, double cellWidth, double cellHeight,
                           double gap, double corner, double innerWidth, double minCellWidth)
    {
        Columns = columns;
        Rows = rows;
        CellWidth = cellWidth;
        CellHeight = cellHeight;
        Gap = gap;
        Corner = corner;
        InnerWidth = innerWidth;
        MinCellWidth = minCellWidth;
    }

    /// <summary>一行几格（下限 1）。</summary>
    public int Columns { get; }

    /// <summary>要几行（= <c>ceil(条数 / Columns)</c>，0 条时是 0）。</summary>
    public int Rows { get; }

    /// <summary>格宽（把可用宽按列数均分，扣掉列间距）。</summary>
    public double CellWidth { get; }

    /// <summary>格高。</summary>
    public double CellHeight { get; }

    /// <summary>格子间距（横竖同值）。</summary>
    public double Gap { get; }

    /// <summary>圆角。<c>0</c> = 交给主题的 <c>Radius.Cell</c>。</summary>
    public double Corner { get; }

    /// <summary>参与计算的可用宽（原始入参，取证用）。</summary>
    public double InnerWidth { get; }

    /// <summary>真正传给 <see cref="PanelChunker.ColumnsFor"/> 的 <c>minCellWidth</c>。</summary>
    public double MinCellWidth { get; }

    /// <summary>行高 = 格高 + 间距（虚拟化按它算滚动偏移，与 <see cref="BarTokens.Row"/> 同口径）。</summary>
    public double RowHeight => CellHeight + Gap;

    /// <summary>这份结算结果是不是"今天的行为"（五字段全 0）。</summary>
    public bool IsClassic => MinCellWidth == BarTokens.Cell.MinWidth
                             && Gap == BarTokens.Cell.Gap
                             && CellHeight == BarTokens.Cell.Height;
}

/// <summary>
/// 网格页的布局算式：<b>输入条数 + 五个布局字段 + 可用宽高，输出每格的矩形</b>。
///
/// ## 为什么必须是纯函数
///
/// "10 条、4 列，最后一行应该是 2 格且不留空洞"这种问题，写在窗口里就只能靠
/// 打开窗口截图看；写成纯函数就能进自检，一次跑完几十种组合。
///
/// ## 为什么 0 值一定要**原样委托**给 <see cref="PanelChunker"/>
///
/// 面板原来那条路是 <c>PanelChunker.ColumnsFor(innerWidth)</c>（不传后两个参数）。
/// 如果这里为了"统一"另写一份 <c>floor((w+gap)/(min+gap))</c>，那么两份算式
/// 迟早会分叉 —— 症状是"设置页里预览是 4 列，真弹出来是 3 列"，而两边
/// 单看都"没错"。所以五字段全 0 时这里**一个参数都不传**，让默认值由
/// <see cref="PanelChunker"/> 自己填；非 0 时才把值透过去。
/// </summary>
public static class GridPageLayout
{
    /// <summary>列数上限。与 <see cref="PanelChunker.ColumnsFor"/> 的防御值同一个数。</summary>
    public const int MaxColumns = 12;

    /// <summary>行数上限。12 行 × 12 列 = 144 格，再多一屏也放不下。</summary>
    public const int MaxRows = 12;

    /// <summary>
    /// 结算一页的布局。
    /// </summary>
    /// <param name="itemCount">这一页有多少条（决定行数；<see cref="GridPage.Rows"/> 反推列数也用它）。</param>
    /// <param name="innerWidth">面板身体区的可用宽（已扣掉 padding / 描边 / 滚动条让位）。</param>
    /// <param name="cols">每行几格；0 = 不指定。</param>
    /// <param name="rows">要几行；0 = 不指定（只在 cols 也是 0 时有意义）。</param>
    /// <param name="cellSize">格子高；0 = <see cref="BarTokens.Cell.Height"/>。</param>
    /// <param name="gap">格子间距；0 = <see cref="BarTokens.Cell.Gap"/>。</param>
    /// <param name="corner">圆角；0 = 交给主题。</param>
    public static GridPageMetrics Measure(int itemCount,
                                          double innerWidth,
                                          int cols = 0,
                                          int rows = 0,
                                          int cellSize = 0,
                                          int gap = 0,
                                          int corner = 0)
    {
        int count = itemCount > 0 ? itemCount : 0;

        /* 0 值先落到令牌上：这三个数既要参与"算列数"，又要参与"算格宽"，
         * 两处必须用同一个值（各算一次就会出现"列数按 32 算、格高按 0 画"）。 */
        double minCellWidth = cellSize > 0 ? cellSize : BarTokens.Cell.MinWidth;
        double usedGap = gap > 0 ? gap : BarTokens.Cell.Gap;
        double cellHeight = cellSize > 0 ? cellSize : BarTokens.Cell.Height;

        int columns;
        if (cols > 0)
        {
            /* ① 按列数切行：用户说了算，只是夹进 1..12。 */
            columns = Math.Clamp(cols, 1, MaxColumns);
        }
        else if (rows > 0)
        {
            /* ② 按行数反推每行格数："我要 2 行，你自己算列"。
             * ceil 保证 10 条 / 3 行 → 4 列（4+4+2），而不是 3 列（3+3+3+1 = 4 行）。 */
            int want = Math.Clamp(rows, 1, MaxRows);
            columns = count > 0 ? (count + want - 1) / want : 1;
            columns = Math.Clamp(columns, 1, MaxColumns);
        }
        else if (cellSize <= 0 && gap <= 0)
        {
            /* ③ 五字段全 0：**今天那条路**。一个参数都不传 —— 默认值由
             *    PanelChunker 自己填，于是"入参逐字节相同"是代码结构本身保证的，
             *    不靠"我记得把默认值抄对了"。 */
            columns = PanelChunker.ColumnsFor(innerWidth);
        }
        else
        {
            /* ④ 只调了格子高 / 间距：还是按宽度算，只是把两个数透过去。 */
            columns = PanelChunker.ColumnsFor(innerWidth, minCellWidth, usedGap);
        }

        double width = innerWidth;
        if (double.IsNaN(width) || double.IsInfinity(width) || width <= 0)
        {
            /* 没量到宽（构造期 Body 还没布局）：给一个"每列最小宽"的底，
             * 免得算出 0 宽把格子压成一条线。 */
            width = minCellWidth * columns;
        }

        double cellWidth = (width - (columns - 1) * usedGap) / columns;
        if (double.IsNaN(cellWidth) || double.IsInfinity(cellWidth) || cellWidth <= 0)
        {
            cellWidth = minCellWidth;
        }

        int rowCount = count > 0 ? (count + columns - 1) / columns : 0;

        return new GridPageMetrics(columns, rowCount, cellWidth, cellHeight,
                                   usedGap, corner > 0 ? corner : 0, innerWidth, minCellWidth);
    }

    /// <summary>按结算结果摊出每格矩形（行优先，最后一行可以不满，**不留空洞**）。</summary>
    public static List<GridCellRect> Build(GridPageMetrics metrics, int itemCount)
    {
        int count = itemCount > 0 ? itemCount : 0;
        var cells = new List<GridCellRect>(count);
        if (count == 0 || metrics.Columns <= 0) return cells;

        double stepX = metrics.CellWidth + metrics.Gap;
        double stepY = metrics.CellHeight + metrics.Gap;

        for (int i = 0; i < count; i++)
        {
            int row = i / metrics.Columns;
            int col = i % metrics.Columns;
            cells.Add(new GridCellRect(row, col, col * stepX, row * stepY,
                                       metrics.CellWidth, metrics.CellHeight));
        }
        return cells;
    }

    /// <summary>一步到位：给入参、直接拿矩形列表（自检与将来的预览都用这一条）。</summary>
    public static List<GridCellRect> Build(int itemCount,
                                           double innerWidth,
                                           int cols = 0,
                                           int rows = 0,
                                           int cellSize = 0,
                                           int gap = 0,
                                           int corner = 0)
        => Build(Measure(itemCount, innerWidth, cols, rows, cellSize, gap, corner), itemCount);
}
