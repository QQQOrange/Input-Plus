using System;
using System.Collections.Generic;

namespace InputPlus.Core.Bar;

/// <summary>
/// 「一行几颗」与「把扁平列表切成一页页的行」—— 两个**纯函数**。
///
/// 抽出来单独一个文件、且不碰任何 WPF 类型，是为了让"528 到底几列"这种问题
/// 有一个可以写进自检的确定答案。放在窗口里算的话，验它就得建一个窗口。
/// </summary>
public static class PanelChunker
{
    /// <summary>
    /// 给定 body 内可用宽，算能放几列：
    /// <c>floor((width + gap) / (minWidth + gap))</c>，**下限 1**。
    ///
    /// 那个 <c>+ gap</c> 的来历：N 颗格子占 <c>N×min + (N−1)×gap</c> =
    /// <c>N×(min+gap) − gap</c>，反解 N 就是上式。漏掉它会少算一列
    /// （528 会算出 3 而不是 4）。
    ///
    /// 实测：528 → 4；688 → 5；100 → 1（窗口被拖到极窄时也不返回 0，
    /// 返回 0 会让 <see cref="Chunk{T}"/> 除零）。
    /// </summary>
    public static int ColumnsFor(double innerWidth,
                                 double minCellWidth = BarTokens.Cell.MinWidth,
                                 double gap = BarTokens.Cell.Gap)
    {
        double min = minCellWidth > 0 ? minCellWidth : BarTokens.Cell.MinWidth;
        double g = gap >= 0 ? gap : 0;
        if (double.IsNaN(innerWidth) || double.IsInfinity(innerWidth) || innerWidth <= 0) return 1;

        double columns = Math.Floor((innerWidth + g) / (min + g));
        if (columns < 1) return 1;
        /* 上限 12：不是几何限制，是防御 —— 有人把 MinWidth 调到 20 时，
         * 一个 720 宽的窗口会算出 30 列，那是"看不清的格子海"。 */
        return (int)Math.Min(columns, 12);
    }

    /// <summary>
    /// 把扁平列表按列数切成行（纯函数，自检直接喂 <c>int</c> 列表）。
    ///
    /// 返回值里每一行长 ≤ <paramref name="columns"/>，**最后一行可以不满**；
    /// 总数守恒（各行长度之和 == 输入条数）。空输入返回空列表（不是"一个空行"——
    /// 一个空行会在列表里留下一条看不见的高度）。
    /// </summary>
    public static List<IReadOnlyList<T>> Chunk<T>(IReadOnlyList<T> items, int columns)
    {
        var rows = new List<IReadOnlyList<T>>();
        if (items == null || items.Count == 0) return rows;

        int cols = columns > 0 ? columns : 1;
        for (int start = 0; start < items.Count; start += cols)
        {
            int end = Math.Min(start + cols, items.Count);
            var row = new List<T>(end - start);
            for (int i = start; i < end; i++) row.Add(items[i]);
            rows.Add(row);
        }
        return rows;
    }
}
