using System;

namespace InputPlus.Core.Qa;

/// <summary>
/// 框选矩形（DIP）。**负宽高不存在** —— 一律由 <see cref="FromPoints"/> 归一化。
///
/// 为什么不用 <c>System.Windows.Rect</c>：它的构造函数对负宽高**抛异常**，
/// 而框选天生会给出负值（用户从右下往左上拖）。要么每处都记得先 Normalize，
/// 要么干脆用一个不会炸的类型 —— 后者能在自检里直接钉住"反向拖框"这条。
/// </summary>
public readonly struct RegionBox
{
    public RegionBox(double x, double y, double w, double h)
    {
        X = x;
        Y = y;
        W = w;
        H = h;
    }

    public double X { get; }
    public double Y { get; }
    public double W { get; }
    public double H { get; }

    public double Right => X + W;
    public double Bottom => Y + H;

    /// <summary>宽或高为 0 —— 还没框开（按下但没移动）。</summary>
    public bool IsEmpty => W <= 0 || H <= 0;

    /// <summary>两个对角点 → 归一化矩形。反向拖框（右→左、下→上）不会出负数。</summary>
    public static RegionBox FromPoints(double ax, double ay, double bx, double by)
        => new(Math.Min(ax, bx), Math.Min(ay, by), Math.Abs(bx - ax), Math.Abs(by - ay));

    /// <summary>夹进 [0,maxW]×[0,maxH]：拖到屏幕外时鼠标坐标会越界。</summary>
    public RegionBox Clamp(double maxW, double maxH)
    {
        double w = Math.Min(W, Math.Max(0, maxW));
        double h = Math.Min(H, Math.Max(0, maxH));
        double x = Math.Clamp(X, 0, Math.Max(0, maxW - w));
        double y = Math.Clamp(Y, 0, Math.Max(0, maxH - h));
        return new RegionBox(x, y, w, h);
    }

    /// <summary>日志用：<c>120,80 300×200</c>。定点 3 位，别把 0.30000000000000004 写进日志。</summary>
    public override string ToString() => $"{X:0.###},{Y:0.###} {W:0.###}×{H:0.###}";
}

/// <summary>鼠标落在选区的哪一部分上。语义与 Quick Achieve 的 <c>hitTest</c> 逐条对齐。</summary>
public enum RegionHandle
{
    /// <summary>空白处 —— 按下就是拉一个新框，双击也不会执行（见 <c>RegionCaptureWindow</c>）。</summary>
    New,
    /// <summary>选区内部 —— 按住平移，尺寸不变。</summary>
    Move,
    N, S, E, W, NW, NE, SW, SE,
}

/// <summary>
/// 框选几何：命中判定、拖角改大小、平移、贴边吸附。**纯函数，不碰 UI**。
///
/// 单独拿出来的理由：这几条规则的错法都很隐蔽 —— 拖右边却把左边一起挪了、
/// 反向拖成负宽、框拖出屏幕外、小框的左右吸附带重叠导致"框正中间被判成拖左边"。
/// 全是"眼睛盯着屏幕看不出来、但用户一拖就觉得别扭"的那类。放进 Core 才能离线钉住。
///
/// 常量也都取自 Quick Achieve 的 <c>ui/region.html</c>，改之前先看那边的注释。
/// </summary>
public static class RegionGeometry
{
    /// <summary>小于 8 DIP 当误触（用户只是点了一下，不是要框）。</summary>
    public const double MinSide = 8;

    /// <summary>手柄吸附半径（DIP）。</summary>
    public const double Grab = 7;

    /// <summary>小于这个尺寸不画手柄、整块当一个"挪"的目标。</summary>
    public const double HideHandlesBelow = 24;

    /// <summary>贴边吸附范围（DIP）。</summary>
    public const double SnapPx = 8;

    /// <summary>拖动过程中允许多小 —— 比 <see cref="MinSide"/> 松，松手时才判取消。</summary>
    private const double MinDragSide = 1;

    /// <summary>
    /// 指针落在哪里。
    /// </summary>
    /// <param name="adjusting">是否处于"框好了、还能调"的阶段。不在这个阶段一律 <see cref="RegionHandle.New"/>。</param>
    public static RegionHandle HitTest(RegionBox box, double px, double py, bool adjusting)
    {
        if (!adjusting || box.IsEmpty) return RegionHandle.New;

        bool inside = px >= box.X && px <= box.Right && py >= box.Y && py <= box.Bottom;

        // 只有落在"选区外扩 Grab"的范围里，才可能命中某个手柄
        if (px < box.X - Grab || px > box.Right + Grab || py < box.Y - Grab || py > box.Bottom + Grab)
            return RegionHandle.New;

        /* 小框不细分边角：宽度就那么点，左右两条吸附带会**重叠**，
         * 于是"框的正中间"会被判成拖左边 —— 用户拖起来完全费解。
         * 这种尺寸下界面本来也不画手柄，整块当"挪"是对的。 */
        if (box.W < HideHandlesBelow || box.H < HideHandlesBelow)
            return inside ? RegionHandle.Move : RegionHandle.New;

        bool nearL = Math.Abs(px - box.X) <= Grab;
        bool nearR = Math.Abs(px - box.Right) <= Grab;
        bool nearT = Math.Abs(py - box.Y) <= Grab;
        bool nearB = Math.Abs(py - box.Bottom) <= Grab;

        if (nearL && nearT) return RegionHandle.NW;
        if (nearR && nearT) return RegionHandle.NE;
        if (nearL && nearB) return RegionHandle.SW;
        if (nearR && nearB) return RegionHandle.SE;
        if (nearL) return RegionHandle.W;
        if (nearR) return RegionHandle.E;
        if (nearT) return RegionHandle.N;
        if (nearB) return RegionHandle.S;
        if (inside) return RegionHandle.Move;

        return RegionHandle.New;
    }

    /// <summary>
    /// 拖动一步。只改**被拖的那条边**，其余边保持不动 ——
    /// 拖右边时左边跟着动是框选工具里最常见的手感 bug。
    /// </summary>
    /// <param name="dx">相对按下点的位移（DIP）。</param>
    /// <param name="maxW">可用宽度（窗口宽）。</param>
    public static RegionBox Drag(RegionBox box, RegionHandle handle, double dx, double dy, double maxW, double maxH)
    {
        if (handle == RegionHandle.New) return box;

        if (handle == RegionHandle.Move)
        {
            // 平移：尺寸不变，整块夹在屏内。夹位置而不是夹单边，否则拖到边上会缩水。
            double x = Math.Clamp(box.X + dx, 0, Math.Max(0, maxW - box.W));
            double y = Math.Clamp(box.Y + dy, 0, Math.Max(0, maxH - box.H));
            return new RegionBox(x, y, box.W, box.H);
        }

        double l = box.X, t = box.Y, r = box.Right, b = box.Bottom;

        if (handle is RegionHandle.NW or RegionHandle.W or RegionHandle.SW)
            l = Math.Clamp(box.X + dx, 0, r - MinDragSide);
        if (handle is RegionHandle.NE or RegionHandle.E or RegionHandle.SE)
            r = Math.Clamp(box.Right + dx, l + MinDragSide, Math.Max(l + MinDragSide, maxW));
        if (handle is RegionHandle.NW or RegionHandle.N or RegionHandle.NE)
            t = Math.Clamp(box.Y + dy, 0, b - MinDragSide);
        if (handle is RegionHandle.SW or RegionHandle.S or RegionHandle.SE)
            b = Math.Clamp(box.Bottom + dy, t + MinDragSide, Math.Max(t + MinDragSide, maxH));

        return new RegionBox(l, t, r - l, b - t);
    }

    /// <summary>
    /// 贴边吸附：**只吸附正在拖的那条边**。拖右边时顺手把左边吸到 0，
    /// 用户会以为"框自己在长大"。
    /// </summary>
    public static RegionBox Snap(RegionBox box, RegionHandle handle, double maxW, double maxH, double snap = SnapPx)
    {
        if (handle is RegionHandle.New or RegionHandle.Move) return box;

        double l = box.X, t = box.Y, r = box.Right, b = box.Bottom;

        if ((handle is RegionHandle.NW or RegionHandle.W or RegionHandle.SW) && Math.Abs(l) <= snap) l = 0;
        if ((handle is RegionHandle.NW or RegionHandle.N or RegionHandle.NE) && Math.Abs(t) <= snap) t = 0;
        if ((handle is RegionHandle.NE or RegionHandle.E or RegionHandle.SE) && Math.Abs(r - maxW) <= snap) r = maxW;
        if ((handle is RegionHandle.SW or RegionHandle.S or RegionHandle.SE) && Math.Abs(b - maxH) <= snap) b = maxH;

        return new RegionBox(l, t, r - l, b - t);
    }

    /// <summary>
    /// 手柄该摆在哪（返回手柄中心点）。8 个位置全由矩形算出来，
    /// 不靠百分比 —— 边框宽度一变，百分比就会差半格。
    /// </summary>
    public static (double X, double Y) HandleCenter(RegionBox box, RegionHandle handle) => handle switch
    {
        RegionHandle.NW => (box.X, box.Y),
        RegionHandle.N => (box.X + box.W / 2, box.Y),
        RegionHandle.NE => (box.Right, box.Y),
        RegionHandle.W => (box.X, box.Y + box.H / 2),
        RegionHandle.E => (box.Right, box.Y + box.H / 2),
        RegionHandle.SW => (box.X, box.Bottom),
        RegionHandle.S => (box.X + box.W / 2, box.Bottom),
        RegionHandle.SE => (box.Right, box.Bottom),
        _ => (box.X + box.W / 2, box.Y + box.H / 2),
    };

    /// <summary>这个尺寸该不该画手柄（太小画出来是一坨白点，反而看不清框）。</summary>
    public static bool ShowHandles(RegionBox box)
        => !box.IsEmpty && box.W >= HideHandlesBelow && box.H >= HideHandlesBelow;

    /// <summary>手柄对应的鼠标指针。WPF 的 <c>Cursor</c> 由 UI 侧映射，这里只给语义。</summary>
    public static string CursorHint(RegionHandle handle) => handle switch
    {
        RegionHandle.NW => "SizeNWSE",
        RegionHandle.SE => "SizeNWSE",
        RegionHandle.NE => "SizeNESW",
        RegionHandle.SW => "SizeNESW",
        RegionHandle.N => "SizeNS",
        RegionHandle.S => "SizeNS",
        RegionHandle.E => "SizeWE",
        RegionHandle.W => "SizeWE",
        RegionHandle.Move => "SizeAll",
        _ => "Cross",
    };
}
