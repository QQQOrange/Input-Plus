using System.Text;
using InputPlus.Core.Input;
using InputPlus.Core.Interop;
using InputPlus.Core.Macro;

namespace InputPlus.Core;

/// <summary>
/// 真机验收「鼠标落点」（<c>--point-probe</c>）：真的发一次绝对移动，再读回光标位置。
///
/// 为什么非要真机跑一遍：
///   · 自检里那一组坐标断言全部拦在 <c>InputSender.MouseAtForTest</c> 之前 ——
///     它能证明"我们打算落到哪个像素"，但**证明不了系统真的把光标放到了那里**；
///   · 真正会翻车的是这一层：`MOUSEEVENTF_VIRTUALDESK` 忘了带（副屏整块落回主屏）、
///     归一化用了 <c>W</c> 而不是 <c>W-1</c>（最右一列差一个像素）、
///     高 DPI 下把 DIP 当成了物理像素，这些只有"发出去再读回来"才看得见。
///
/// 只移动光标、不按键：点击和移动用的是同一份坐标与同一组标志位，
/// 移动对了点击的落点就对了；而真点一下会点到桌面上的任意东西，不能作为自动化验收。
/// </summary>
internal static class PointProbe
{
    /// <summary>允许的误差（像素）。系统会把绝对坐标量化到 16 位格子，1px 内属正常。</summary>
    private const int TolerancePx = 1;

    public static int Run(string[] args)
    {
        var sb = new StringBuilder();
        var geometry = MacroPoint.Current();

        sb.AppendLine("Input Plus · 鼠标落点体检（真的移动光标，跑完会回到原位）");
        sb.AppendLine();
        sb.AppendLine($"虚拟桌面：原点 ({geometry.X}, {geometry.Y})，尺寸 {geometry.W}×{geometry.H}");
        sb.AppendLine($"换算分母：{geometry.W - 1} × {geometry.H - 1}（用 W 而不是 W-1 会让最右一列永远差 1 像素）");

        if (!geometry.IsValid)
        {
            sb.AppendLine();
            sb.AppendLine("✗ 取不到虚拟桌面尺寸，无法验收（远程会话 / 无桌面环境）。");
            CliOutput.Report("Input Plus · 鼠标落点体检", "point-probe.txt", sb.ToString(), showDialog: false);
            return 2;
        }

        bool hasOrigin = NativeMethods.GetCursorPos(out NativeMethods.POINT origin);
        sb.AppendLine($"起始光标位置：{(hasOrigin ? $"({origin.X}, {origin.Y})" : "取不到")}");
        sb.AppendLine();

        var targets = BuildTargets(geometry);

        int pass = 0;
        int fail = 0;
        sb.AppendLine("  目标点                实际读数            误差   判定");
        sb.AppendLine("  ------------------------------------------------------------");

        foreach (var (tx, ty) in targets)
        {
            /* 启动静默期里 SendInput 会被**主动丢弃**（见 InputSender.QuietUntil）：
             * 这段时间里移动不会发生，读回来还是原位 —— 不等待的话会报一整片假失败。 */
            for (int wait = 0; wait < 20 && InputSender.SendingMuted; wait++) Thread.Sleep(100);

            int gotX = int.MinValue;
            int gotY = int.MinValue;
            bool moved = false;

            /* 重试三次：绝对移动是投递到系统输入队列的，机器忙的时候
             * 第一次的落点可能还没生效就被我们读走了（读得太快会看到旧位置）。 */
            for (int attempt = 0; attempt < 3; attempt++)
            {
                if (!InputSender.MoveToScreen(tx, ty)) break;

                Thread.Sleep(40);
                if (!NativeMethods.GetCursorPos(out NativeMethods.POINT got)) break;

                gotX = got.X;
                gotY = got.Y;
                if (Math.Abs(gotX - tx) <= TolerancePx && Math.Abs(gotY - ty) <= TolerancePx)
                {
                    moved = true;
                    break;
                }

                Thread.Sleep(60);
            }

            int dx = gotX == int.MinValue ? -1 : Math.Abs(gotX - tx);
            int dy = gotY == int.MinValue ? -1 : Math.Abs(gotY - ty);
            bool ok = moved;

            if (ok) pass++; else fail++;

            string gotText = gotX == int.MinValue ? "读不到" : $"({gotX}, {gotY})";
            sb.AppendLine($"  ({tx,6}, {ty,6})      {gotText,-18}  {dx,2},{dy,-2}  {(ok ? "✓" : "✗")}");
        }

        /* 收尾：把光标放回去。这是"体检"不是"折腾用户"，
         * 跑完光标还停在桌面角落的话，用户会以为程序出问题了。 */
        if (hasOrigin)
        {
            try
            {
                if (!InputSender.MoveToScreen(origin.X, origin.Y))
                    NativeMethods.SetCursorPos(origin.X, origin.Y);
            }
            catch (Exception ex) { CoreLog.Swallow(ex, "落点体检：还原光标"); }
        }

        sb.AppendLine();
        sb.AppendLine($"==== 通过 {pass} 点，失败 {fail} 点 ====");
        sb.AppendLine(fail == 0
            ? "结论：绝对坐标、虚拟桌面标志、归一化分母三处都对得上。"
            : "结论：有落点对不上，先看误差是 1 像素（归一化分母）还是一整屏（虚拟桌面标志丢了）。");

        CliOutput.Report("Input Plus · 鼠标落点体检", "point-probe.txt", sb.ToString(), showDialog: false);
        return fail == 0 ? 0 : 1;
    }

    /// <summary>
    /// 取一批目标点：四角、中心、四分之一处，以及四角内缩 1 像素的那一格。
    ///
    /// "内缩 1 像素"专门用来抓 <c>W</c> / <c>W-1</c> 这种分母写错 ——
    /// 那种错误在中心点看不出来，只在最右/最下一列差 1 像素。
    /// </summary>
    private static List<(int X, int Y)> BuildTargets(ScreenGeometry g)
    {
        int left = g.X;
        int top = g.Y;
        int right = g.X + g.W - 1;
        int bottom = g.Y + g.H - 1;

        int midX = g.X + (g.W - 1) / 2;
        int midY = g.Y + (g.H - 1) / 2;

        return new List<(int, int)>
        {
            (left, top),
            (right, bottom),
            (midX, midY),
            (left + 1, top + 1),
            (right - 1, bottom - 1),
            (left + (g.W - 1) / 4, top + (g.H - 1) / 4),
            (left + (g.W - 1) * 3 / 4, top + (g.H - 1) * 3 / 4),
            (midX, top),
            (left, midY),
        };
    }
}
