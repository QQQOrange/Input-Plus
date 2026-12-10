using System;
using InputPlus.Core.Qa;

namespace InputPlus;

/// <summary>
/// 自检：框选的可调整阶段（v1.8.13）。
///
/// 只验**纯几何**那一层（<see cref="RegionGeometry"/> / <see cref="RegionBox"/>）：
/// 命中判定、拖角只动一条边、平移不出屏、贴边吸附、小框不细分边角。
/// 这几条的错法都是"眼睛看不出来、拖起来就是别扭"，必须离线钉住。
///
/// 窗口本身（手柄摆在哪、动作条会不会压住选区）由 <c>--region-adjust-shot</c> 出图验。
/// </summary>
public static partial class SelfTest
{
    private static void TestRegionGeometry()
    {
        /* ── 归一化：反向拖框（右→左、下→上）不出负数 ── */
        RegionBox b = RegionBox.FromPoints(300, 200, 100, 50);
        CheckEqual("反向拖框：左边界取小值", b.X, 100);
        CheckEqual("反向拖框：上边界取小值", b.Y, 50);
        CheckEqual("反向拖框：宽为正", b.W, 200);
        CheckEqual("反向拖框：高为正", b.H, 150);

        RegionBox zero = RegionBox.FromPoints(10, 10, 10, 10);
        Check("点一下（没拖开）= 空框", zero.IsEmpty);

        /* ── 命中判定 ── */
        var box = new RegionBox(100, 100, 300, 200);   // 100,100 → 400,300
        CheckEqual("不在调整阶段：一律当新框", RegionGeometry.HitTest(box, 250, 200, adjusting: false),
                   RegionHandle.New);
        CheckEqual("左上角命中 NW", RegionGeometry.HitTest(box, 100, 100, true), RegionHandle.NW);
        CheckEqual("右下角命中 SE", RegionGeometry.HitTest(box, 400, 300, true), RegionHandle.SE);
        CheckEqual("右上角命中 NE", RegionGeometry.HitTest(box, 400, 100, true), RegionHandle.NE);
        CheckEqual("左下角命中 SW", RegionGeometry.HitTest(box, 100, 300, true), RegionHandle.SW);
        CheckEqual("上边中点命中 N", RegionGeometry.HitTest(box, 250, 100, true), RegionHandle.N);
        CheckEqual("右边中点命中 E", RegionGeometry.HitTest(box, 400, 200, true), RegionHandle.E);
        CheckEqual("内部命中 Move", RegionGeometry.HitTest(box, 250, 200, true), RegionHandle.Move);
        CheckEqual("外面（超出手柄半径）算新框", RegionGeometry.HitTest(box, 60, 60, true), RegionHandle.New);

        /* 手柄吸附半径是 7：差 5 算命中，差 12 不算。 */
        CheckEqual("离角 5 DIP 仍算命中", RegionGeometry.HitTest(box, 95, 95, true), RegionHandle.NW);
        CheckEqual("离边 12 DIP 不算命中", RegionGeometry.HitTest(box, 250, 88, true), RegionHandle.New);

        /* ── 小框不细分边角 ──
         * 20×20 的框，左右两条吸附带会重叠，"正中间"会被判成拖左边 ——
         * 这一条就是钉住那个老毛病的。 */
        var small = new RegionBox(100, 100, 20, 20);
        CheckEqual("小框内部整块当 Move", RegionGeometry.HitTest(small, 110, 110, true), RegionHandle.Move);
        CheckEqual("小框边缘也当 Move（不细分）", RegionGeometry.HitTest(small, 100, 100, true), RegionHandle.Move);
        Check("小框不画手柄", !RegionGeometry.ShowHandles(small));
        Check("大框画手柄", RegionGeometry.ShowHandles(box));

        /* ── 拖角：只动被拖的那条边 ── */
        RegionBox e = RegionGeometry.Drag(box, RegionHandle.E, 50, 40, 1920, 1080);
        CheckEqual("拖右边：左边不动", e.X, 100);
        CheckEqual("拖右边：宽 +50", e.W, 350);
        CheckEqual("拖右边：高不变", e.H, 200);

        RegionBox w = RegionGeometry.Drag(box, RegionHandle.W, -50, 40, 1920, 1080);
        CheckEqual("拖左边：左边界 -50", w.X, 50);
        CheckEqual("拖左边：右边不动（宽 +50）", w.W, 350);
        CheckEqual("拖左边：纵向的位移被忽略", w.Y, 100);

        RegionBox nw = RegionGeometry.Drag(box, RegionHandle.NW, -20, -30, 1920, 1080);
        CheckEqual("拖左上角：X 跟着动", nw.X, 80);
        CheckEqual("拖左上角：Y 跟着动", nw.Y, 70);
        CheckEqual("拖左上角：右下角不动", nw.Right, 400);
        CheckEqual("拖左上角：下边界不动", nw.Bottom, 300);

        /* ── 拖角不会翻面 ──
         * 往右拖过头时宽度至少留 1 DIP（松手时 < 8 才判取消），
         * 而不是变成负数把框画到反方向去。 */
        RegionBox flip = RegionGeometry.Drag(box, RegionHandle.W, 9999, 0, 1920, 1080);
        Check("拖过头：宽度仍是正的", flip.W > 0, $"w={flip.W:0.##}");
        CheckEqual("拖过头：右边仍在原处", flip.Right, 400);

        /* ── 夹在屏内 ── */
        RegionBox outE = RegionGeometry.Drag(box, RegionHandle.E, 5000, 0, 1920, 1080);
        CheckEqual("右边拖出屏：夹到屏宽", outE.Right, 1920);
        RegionBox outN = RegionGeometry.Drag(box, RegionHandle.N, 0, -5000, 1920, 1080);
        CheckEqual("上边拖出屏：夹到 0", outN.Y, 0);

        /* ── 平移：尺寸不变，整块留在屏内 ── */
        RegionBox mv = RegionGeometry.Drag(box, RegionHandle.Move, 30, -20, 1920, 1080);
        CheckEqual("平移：宽不变", mv.W, 300);
        CheckEqual("平移：高不变", mv.H, 200);
        CheckEqual("平移：X +30", mv.X, 130);
        CheckEqual("平移：Y -20", mv.Y, 80);

        RegionBox mvOut = RegionGeometry.Drag(box, RegionHandle.Move, 9999, 9999, 1920, 1080);
        CheckEqual("平移出界：右边贴屏宽", mvOut.Right, 1920);
        CheckEqual("平移出界：下边贴屏高", mvOut.Bottom, 1080);
        CheckEqual("平移出界：尺寸没被压扁", mvOut.W, 300);

        /* ── 贴边吸附：只吸收正在拖的那条边 ── */
        var near = new RegionBox(3, 4, 300, 200);      // 左边离 0 只有 3
        RegionBox sn = RegionGeometry.Snap(near, RegionHandle.W, 1920, 1080);
        CheckEqual("吸附：左边吸到 0", sn.X, 0);
        CheckEqual("吸附：右边不动", sn.Right, 303);

        RegionBox snE = RegionGeometry.Snap(new RegionBox(100, 100, 300, 200), RegionHandle.E, 1920, 1080);
        CheckEqual("拖右边时左边不会被吸走", snE.X, 100);

        var nearRight = new RegionBox(1600, 100, 317, 200);  // 右边 1917，离屏宽 3
        CheckEqual("吸附：右边吸到屏宽",
                   RegionGeometry.Snap(nearRight, RegionHandle.E, 1920, 1080).Right, 1920);
        CheckEqual("离得远（>8）不吸",
                   RegionGeometry.Snap(new RegionBox(100, 100, 300, 200), RegionHandle.E, 1920, 1080).W, 300);

        /* 平移与新框不参与吸附：整块吸过去会让"我只是想挪一下"变成贴边。 */
        CheckEqual("平移不吸附",
                   RegionGeometry.Snap(new RegionBox(3, 3, 300, 200), RegionHandle.Move, 1920, 1080).X, 3);

        /* ── 手柄中心点 ── */
        CheckEqual("NW 手柄在左上角", RegionGeometry.HandleCenter(box, RegionHandle.NW).X, 100);
        CheckEqual("S 手柄在底边中点", RegionGeometry.HandleCenter(box, RegionHandle.S).Y, 300);
        CheckEqual("E 手柄在右边中点", RegionGeometry.HandleCenter(box, RegionHandle.E).X, 400);

        /* ── 动作表：顺序与名字、id 往返 ── */
        CheckEqual("动作条顺序与 Quick Achieve 一致（4 个）", RegionActions.All.Count, 4);
        CheckEqual("第一个是识别", RegionActions.Describe(RegionActions.All[0]), "识别");
        CheckEqual("最后一个是复制图片", RegionActions.Describe(RegionActions.All[3]), "复制图片");
        Check("复制图片不需要内核", !RegionActions.NeedsKernel(RegionAction.CopyImage));
        Check("识别需要内核", RegionActions.NeedsKernel(RegionAction.Ocr));
        foreach (RegionAction a in RegionActions.All)
        {
            RegionAction? parsed = RegionActions.Parse(RegionActions.Id(a));
            CheckEqual($"{RegionActions.Describe(a)} 的 id 能往返", parsed, (RegionAction?)a);
        }
        Check("认不出的 id 返回 null", RegionActions.Parse("nope") == null);
        Check("空 id 返回 null", RegionActions.Parse(null) == null);
    }
}
