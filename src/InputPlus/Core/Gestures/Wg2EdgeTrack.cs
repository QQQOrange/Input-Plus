namespace InputPlus.Core.Gestures;

/// <summary>
/// 屏幕边/角的进出判定 —— **逐行照抄 WGestures 2 的 <c>src/A/O.cs</c>**。
///
/// 为什么整段搬过来（而不是继续自己调数值）：
/// 「边缘手势」（四角悬停 + 贴边滚轮）的手感前后改了四版（离开距离 60 → 220 → 24px，
/// 触发距离固定 8px，再用"两个方向都离开一个方块"迟滞），现场还是会连响 / 偶发不响。
/// 那些数字没有一个来自 WG2 —— 它们是一次次猜出来的。WG2 的模型其实只有四条规矩：
///
///   · **进入距离 6px**：贴到边/角 6px 以内才算"到了"；
///   · **纯边要求两侧各 100px 以外**：离角不到 100px 的地方**不算边**（那是角的地盘），
///     所以"贴着上边缘从角上往右蹭"不会在角与边之间来回切换；
///   · **离开一条边 16px、离开一个角 20px**：单向迟滞，不再是"两个方向都离开"；
///   · 三个距离里取**最小值**一起回给调用方（WG2 用它判断"是不是刚擦了一下就走"）。
///
/// 状态是"当前在哪个边/角"（0 = 都不在）。只有**状态发生变化**时调用方才该动作 ——
/// 停在角上不动、或者沿边滑动，都不会重复触发；要再触发一次必须真的离开那个区再回来。
///
/// 全套常量都是**物理像素**（和 WG2 一致，不做 DPI 换算）。
/// </summary>
public sealed class Wg2EdgeTrack
{
    /* ── O.cs 的四个字段，一个都没改 ───────────────────────────────────── */

    /// <summary>进入距离（<c>O.A_f = 6.0</c>）：距边/角 6px 以内算"到了"。</summary>
    public const double EnterPx = 6.0;

    /// <summary>离开一条边的距离（<c>O.a_f = 16.0</c>）。</summary>
    public const double LeaveEdgePx = 16.0;

    /// <summary>离开一个角的距离（<c>O.B_f = 20.0</c>）。</summary>
    public const double LeaveCornerPx = 20.0;

    /// <summary>角/边的"方块"尺寸（<c>O.b_f = 100.0</c>）：离垂直方向那条边不到这么远，
    /// 就不算"纯边"，算角的地盘。</summary>
    public const double CornerBlockPx = 100.0;

    /// <summary>当前所在的边/角（<c>O.A_f2</c>）。位掩码：上 1 / 右 2 / 下 4 / 左 8，
    /// 两个相邻位 = 一个角（左上 9、右上 3、右下 6、左下 12）；0 = 不在任何边角上。</summary>
    public int Current { get; private set; }

    /// <summary>最近一次判定给出的"离边/角的最小距离"（<c>O.A(..., out P_2)</c>）。</summary>
    public double LastDistance { get; private set; }

    /// <summary>回到"什么都不在"的状态（切显示器、挂起、重新武装时用）。</summary>
    public void Reset()
    {
        Current = 0;
        LastDistance = 0;
    }

    /// <summary>
    /// 用指针位置更新状态。<paramref name="left"/>…<paramref name="bottom"/> 是**指针所在那块屏幕**
    /// 的矩形（WG2 也是按显示器算的，见 <c>B/E.cs</c> 的 <c>MonitorFromPoint</c>）。
    /// </summary>
    /// <returns>true = 状态变了（此时 <see cref="Current"/> 是新状态）；false = 原地不动。</returns>
    public bool Update(double left, double top, double right, double bottom, double x, double y)
    {
        /* O.A(Vec4, Vec2, out double)：四条边各算一次距离，带上是哪条边。 */
        var dTop = (D: Math.Abs(y - top), Edge: Wg2Triggers.EdgeTop);
        var dBottom = (D: Math.Abs(bottom - y), Edge: Wg2Triggers.EdgeBottom);
        var dRight = (D: Math.Abs(right - x), Edge: Wg2Triggers.EdgeRight);
        var dLeft = (D: Math.Abs(x - left), Edge: Wg2Triggers.EdgeLeft);

        double dist = 0;

        /* 顺序和 WG2 一模一样：上 → 下 → 右 → 左（|| 短路，第一个给定论的就够了）。
         * 顺序有意义：正好在角上时先被"上"那条认走，得到的是"上+左"或"上+右"。 */
        bool changed =
            Check(dTop, dLeft, dRight, ref dist)
            || Check(dBottom, dLeft, dRight, ref dist)
            || Check(dRight, dTop, dBottom, ref dist)
            || Check(dLeft, dTop, dBottom, ref dist);

        LastDistance = dist;
        return changed;
    }

    /// <summary>
    /// <c>O.A((double, RectEdge) x3, ref double)</c> 的逐行翻译。
    ///
    /// 参数含义：<paramref name="main"/> 是这一轮"主方向"的那条边，
    /// <paramref name="sideA"/><paramref name="sideB"/> 是它的两个垂直方向 ——
    /// 主方向够近时，再看这两个里有没有也够近的：有 → 是个角，都没有 → 是条纯边。
    /// </summary>
    private bool Check((double D, int Edge) main, (double D, int Edge) sideA, (double D, int Edge) sideB, ref double dist)
    {
        if (Current == 0)
        {
            /* 主方向都不够近：这一条边/角没戏。 */
            if (main.D > EnterPx) return false;

            if (sideA.D <= EnterPx) Current = main.Edge | sideA.Edge;        // 角（主 + 侧 A）
            else if (sideB.D <= EnterPx) Current = main.Edge | sideB.Edge;   // 角（主 + 侧 B）
            else
            {
                /* 纯边：两个垂直方向都必须**远于方块尺寸**。
                 * 这一条就是"角附近不算边"的来源，也是"沿边蹭不会连响"的关键。 */
                if (sideA.D < CornerBlockPx || sideB.D < CornerBlockPx) return false;
                Current = main.Edge;
            }
        }
        else if (Current == main.Edge
                 && (main.D > LeaveEdgePx || sideA.D < CornerBlockPx || sideB.D < CornerBlockPx))
        {
            /* 已经在一条边上：走开 16px 以上，或者沿边滑进了角的地盘（<100px）→ 离开。
             * 后者让"贴着边滑到角上"能顺利从"边"切换成"角"，中间不残留旧状态。 */
            Current = 0;
        }
        else if (Current == (main.Edge | sideA.Edge)
                 && (main.D > LeaveCornerPx || sideA.D > LeaveCornerPx))
        {
            /* 已经在一个角上：**任一方向**走开 20px 就算离开（单向迟滞，不是"两边都离开"）。 */
            Current = 0;
        }
        else if (Current == (main.Edge | sideB.Edge)
                 && (main.D > LeaveCornerPx || sideB.D > LeaveCornerPx))
        {
            Current = 0;
        }
        else
        {
            return false;   // 状态没变：停在原处、或者还在同一个区里挪动
        }

        dist = Math.Min(main.D, Math.Min(sideA.D, sideB.D));
        return true;
    }

    /// <summary>
    /// **一个点**落在哪个边/角上 —— 无状态版本，只看距离、不管迟滞。
    ///
    /// <see cref="Update"/> 是给"指针在动"用的（要记住上次在哪、带 16/20px 迟滞），
    /// 而这里回答的是另一个问题：**这一笔是从哪儿起手的**。
    /// 手势识别早就拿到整条轨迹了，不能再去喂一次有状态的对象 ——
    /// 那会把真实的边角状态搞乱。所以单独给一个纯函数，判定规则与
    /// <see cref="Check"/> 的"进入"分支逐条一致：
    ///   · 主方向 6px 内 → 到了这条边；
    ///   · 垂直方向也 6px 内 → 是个角（两位掩码）；
    ///   · 都不在 6px 内、但有任一边 &lt; 100px → 那是角的地盘，**不算纯边**。
    /// 返回掩码（0 = 不在任何边角上），语义与 <see cref="Current"/> 完全相同。
    /// </summary>
    public static int ZoneOf(double left, double top, double right, double bottom, double x, double y)
    {
        double dTop = Math.Abs(y - top);
        double dBottom = Math.Abs(bottom - y);
        double dRight = Math.Abs(right - x);
        double dLeft = Math.Abs(x - left);

        /* 顺序和 Update 一样：上 → 下 → 右 → 左。正好在角上时先被"上"认走。 */
        if (dTop <= EnterPx) return Enter(dLeft, dRight, Wg2Triggers.EdgeLeft, Wg2Triggers.EdgeRight, Wg2Triggers.EdgeTop);
        if (dBottom <= EnterPx) return Enter(dLeft, dRight, Wg2Triggers.EdgeLeft, Wg2Triggers.EdgeRight, Wg2Triggers.EdgeBottom);
        if (dRight <= EnterPx) return Enter(dTop, dBottom, Wg2Triggers.EdgeTop, Wg2Triggers.EdgeBottom, Wg2Triggers.EdgeRight);
        if (dLeft <= EnterPx) return Enter(dTop, dBottom, Wg2Triggers.EdgeTop, Wg2Triggers.EdgeBottom, Wg2Triggers.EdgeLeft);
        return 0;
    }

    /// <summary><see cref="Check"/> 里"当前不在任何区"那一支的纯函数版。</summary>
    private static int Enter(double sideA, double sideB, int edgeA, int edgeB, int main)
    {
        if (sideA <= EnterPx) return main | edgeA;
        if (sideB <= EnterPx) return main | edgeB;
        if (sideA < CornerBlockPx || sideB < CornerBlockPx) return 0;   // 角的地盘，不许当纯边
        return main;
    }

    /* ── 位掩码 → Input Plus 自己的编号 ─────────────────────────────────── */

    /// <summary>掩码是不是一个角（两位）。</summary>
    public static bool IsCorner(int mask) => MaskCorner(mask) != 0;

    /// <summary>掩码是不是一条纯边（一位）。</summary>
    public static bool IsEdge(int mask) => mask is Wg2Triggers.EdgeTop or Wg2Triggers.EdgeRight
        or Wg2Triggers.EdgeBottom or Wg2Triggers.EdgeLeft;

    /// <summary>
    /// 角掩码 → 手势数据里的角编号（1 左上 / 2 右上 / 3 左下 / 4 右下 / 0 不是角）。
    /// 和 <see cref="Wg2Triggers.MaskOfCorner"/> 互为逆运算。
    /// </summary>
    public static int MaskCorner(int mask) => mask switch
    {
        9 => 1,    // LeftTop
        3 => 2,    // RightTop
        12 => 3,   // LeftBottom
        6 => 4,    // RightBottom
        _ => 0,
    };

    /// <summary>
    /// 边掩码 → <c>GestureService.EdgeAt</c> 的编号（1 上 / 2 右 / 3 下 / 4 左 / 0 不是边）。
    /// 两边编号刚好同序，这里只做"是不是纯边"的收口。
    /// </summary>
    public static int MaskEdge(int mask) => mask switch
    {
        Wg2Triggers.EdgeTop => 1,
        Wg2Triggers.EdgeRight => 2,
        Wg2Triggers.EdgeBottom => 3,
        Wg2Triggers.EdgeLeft => 4,
        _ => 0,
    };

    /// <summary>
    /// <c>GestureService.EdgeAt</c> 的编号（1 上 / 2 右 / 3 下 / 4 左）→ 掩码位（1 / 2 / 4 / 8）。
    ///
    /// <see cref="MaskEdge"/> 的逆运算，但**不要求是纯边**：用于"指针贴着哪几条边"这种
    /// 宽松判定（贴边按键，v1.7.120）。落在角上时掩码有两位，两个方向都算贴着 ——
    /// 否则「贴左边缘按中键」在离上角不到 100px 的地方就会失效，而 WG2 里它照样触发。
    /// </summary>
    public static int MaskOfEdge(int edge) => edge switch
    {
        1 => Wg2Triggers.EdgeTop,
        2 => Wg2Triggers.EdgeRight,
        3 => Wg2Triggers.EdgeBottom,
        4 => Wg2Triggers.EdgeLeft,
        _ => 0,
    };
}
