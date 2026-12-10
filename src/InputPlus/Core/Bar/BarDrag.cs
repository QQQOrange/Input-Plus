using System;
using System.Collections.Generic;

namespace InputPlus.Core.Bar;

/// <summary>
/// 长按拖拽重排的**纯计算**部分：什么时候该取消长按、松手之后顺序应该是什么。
///
/// 为什么从窗口里抠出来：这两件事都是"一定会写错、写错了还看不出来"的地方 ——
///   · 取消距离写成 <c>&gt;=</c> 而不是 <c>&gt;</c>，手放在鼠标上抖一个像素就永远进不了拖拽；
///   · 重排时先插后删 / 先删后插搞反，索引差一位，用户拖第 1 个到第 3 个位置，
///     结果第 1 个和第 2 个换了个位置 —— 而且列表长度不变、不报错、不重复。
/// 窗口里只负责"什么时候调它"，判据全在这儿，自检能一条条钉住。
/// </summary>
internal static class BarDrag
{
    /// <summary>
    /// 长按判定期间允许的位移（DIP）。超过它就不再算"按住不动"，长按计时当场取消。
    ///
    /// 4 是实测值：正常人按住鼠标不动时手抖 1~2px，触摸板/轨迹球能到 3px；
    /// 而 5px 以上基本就是"他其实想拖着走"。门槛给 1px 会让长按永远触发不了，
    /// 给 8px 会让"想点一下"变成"不小心排了个序"。
    /// </summary>
    internal const double CancelDistance = 4.0;

    /// <summary>这次 <c>MouseMove</c> 的位移是不是已经超出"按住不动"的范围。</summary>
    /// <remarks>
    /// 用距离平方比：省一次 <see cref="Math.Sqrt"/>（这个函数每来一个鼠标消息就调一次），
    /// 而且 <c>&gt;</c> 与 <c>&gt;=</c> 的差别在平方上同样成立，不会引入新误差。
    /// </remarks>
    internal static bool MovedTooFar(double dx, double dy)
        => dx * dx + dy * dy > CancelDistance * CancelDistance;

    /// <summary>
    /// 把 <paramref name="from"/> 位置的元素移到 <paramref name="to"/>，返回**新列表**。
    ///
    /// 返回值一定是新实例：调用方拿它去覆盖配置，不能顺手改到原来的 Items
    /// （拖拽中按 Esc 要能原样还原，共享实例就还原不回去了）。
    /// 越界/原地不动一律返回等价副本（不抛）：拖拽过程中鼠标可能甩出窗口，
    /// 那时算出来的索引完全可能是负数。
    /// </summary>
    internal static List<string> Move(IReadOnlyList<string>? order, int from, int to)
    {
        var copy = new List<string>(order ?? Array.Empty<string>());
        if (copy.Count == 0) return copy;
        if (from < 0 || from >= copy.Count) return copy;
        if (to < 0) to = 0;
        if (to >= copy.Count) to = copy.Count - 1;
        if (from == to) return copy;

        string moved = copy[from];
        copy.RemoveAt(from);
        copy.Insert(to, moved);
        return copy;
    }

    /// <summary>
    /// 鼠标在当前这一排格子里的第几格该落。
    ///
    /// <paramref name="x"/> 是**相对第一个格子左边缘**的坐标；<paramref name="cellWidth"/>
    /// 含左右空隙。取"最近格子中心"：加半个格宽再向下取整，
    /// 于是鼠标走过两个格子的正中间才换位置 —— 与列表里拖拽的手感一致。
    /// </summary>
    internal static int TargetIndex(double x, double cellWidth, int count)
    {
        if (count <= 0) return 0;
        if (cellWidth <= 0 || double.IsNaN(cellWidth) || double.IsInfinity(cellWidth)) return 0;

        int idx = (int)Math.Floor(x / cellWidth + 0.5);
        if (idx < 0) return 0;
        if (idx > count - 1) return count - 1;
        return idx;
    }

    /// <summary>拖到最左 / 最右时窗口该不该亮边框（见 <c>SelectionBarWindow</c> 的说明）。</summary>
    internal static bool AtEdge(int targetIndex, int count)
        => count > 1 && (targetIndex <= 0 || targetIndex >= count - 1);
}
