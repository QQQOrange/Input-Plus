using System.Text;

namespace InputPlus.HoldDrag;

/// <summary>One grab point of the nine-cell probe over a window rectangle.</summary>
public sealed record NineGridRow(string Label, PointD Grab, string EdgeX, string EdgeY, string Verdict);

/// <summary>
/// Pure diagnostics report for hold-drag tuning: a readable summary of the
/// effective values (after normalisation) plus a nine-cell probe that runs the
/// real intent classifier on a sample window so single-axis and two-axis
/// outcomes are visible without any Win32 interaction.
/// </summary>
public static class HoldDragConfigProbe
{
    public static readonly Rect DefaultProbeWindow = new(100, 100, 400, 300);

    public static IReadOnlyList<string> Describe(DragTuning tuning)
    {
        ArgumentNullException.ThrowIfNull(tuning);
        DragTuning t = tuning.Normalize();
        int sidePercent = (100 - t.CenterFraction) / 2;
        int centerPercent = Math.Max(0, 100 - (2 * sidePercent));
        Translucency translucency = t.Translucency;
        var lines = new List<string>
        {
            $"CenterFraction = {t.CenterFraction}%（边带 {sidePercent}%，中间带 {centerPercent}%）",
            $"SidesFraction = {t.SidesFraction}",
            $"ResizeCenter = {t.ResizeCenter}{ResizeCenterLabel(t.ResizeCenter)}",
            $"ResizeBothAxes = {(t.ResizeBothAxes ? "true" : "false")}",
            $"ResizeAxesThreshold = {t.ResizeAxesThreshold} px",
            $"MoveTrans = {t.MoveTrans}（{(translucency.Dims ? "拖拽期不透明度 " + t.MoveTrans : "不透明哨兵，不改窗口透明度")}）",
            $"MoveRate = {t.MoveRate}，ResizeRate = {t.ResizeRate}",
            $"HoldDelayMs = {t.HoldDelayMs} ms",
            $"MinWindow = {t.MinWindowWidth} x {t.MinWindowHeight}",
        };

        if (t.ResizeCenter == 3)
        {
            lines.Add("提示：ResizeCenter=3 在角上按最近的一条边单轴缩放。");
        }
        if (sidePercent * 2 >= 100)
        {
            lines.Add("提示：CenterFraction 过小，中间带消失，任意抓点都会命中边带。");
        }
        return lines;
    }

    /// <summary>
    /// Short label of a resize-centre policy: 0 fixed bottom-right, 1 four-way
    /// expansion around the centre, 2 the grab turns into a move, 3 the single
    /// nearest side.
    /// </summary>
    public static string ResizeCenterLabel(int policy) => policy switch
    {
        0 => "（固定改右下）",
        1 => "（四向扩张，出厂值）",
        2 => "（转成移动）",
        3 => "（按最近的一条边 —— 单轴）",
        _ => "（未知，按四向扩张处理）",
    };

    public static IReadOnlyList<NineGridRow> NineGrid(Rect window, DragTuning tuning, PointD dragDelta = default)
    {
        ArgumentNullException.ThrowIfNull(tuning);
        DragTuning t = tuning.Normalize();
        (string Label, double Fx, double Fy)[] probes =
        {
            ("左上角", 0.01, 0.01), ("上边中", 0.50, 0.01), ("右上角", 0.99, 0.01),
            ("左边中", 0.01, 0.50), ("正中间", 0.50, 0.50), ("右边中", 0.99, 0.50),
            ("左下角", 0.01, 0.99), ("下边中", 0.50, 0.99), ("右下角", 0.99, 0.99),
        };

        var rows = new List<NineGridRow>(probes.Length);
        foreach ((string label, double fx, double fy) in probes)
        {
            var grab = new PointD(window.X + (window.Width * fx), window.Y + (window.Height * fy));
            // Probe the resize-pinned classification (the real path when a
            // button is mapped to resize), so the centre-band ResizeCenter
            // policy is visible in the table.
            DragIntent intent = DragIntentClassifier.ClassifyWithForce(window, grab, dragDelta, t, DragMode.Resize);
            string edgeX = HorizontalEdge(intent);
            string edgeY = VerticalEdge(intent);
            if (intent.Mode == DragMode.Move)
            {
                // A move verdict loses the band information: report the band the
                // grab point sits in so a reader can still see where it landed.
                (edgeX, edgeY) = BandEdges(window, grab, t);
            }
            rows.Add(new NineGridRow(label, grab, edgeX, edgeY, Verdict(intent, t)));
        }
        return rows;
    }

    public static string Format(DragTuning tuning, Rect probeWindow, PointD dragDelta = default)
    {
        ArgumentNullException.ThrowIfNull(tuning);
        DragTuning t = tuning.Normalize();
        var sb = new StringBuilder();
        sb.AppendLine("按住拖拽配置");
        foreach (string line in Describe(t))
        {
            sb.Append("  ").AppendLine(line);
        }
        sb.AppendLine();
        sb.AppendLine($"九宫格演算（窗口 {probeWindow.Width:0} x {probeWindow.Height:0} @ {probeWindow.X:0},{probeWindow.Y:0}）");
        foreach (NineGridRow row in NineGrid(probeWindow, t, dragDelta))
        {
            sb.Append("  ").Append(row.Label)
              .Append("  (").Append(row.Grab.X.ToString("0.0")).Append(", ").Append(row.Grab.Y.ToString("0.0")).Append(")")
              .Append("  ").Append(row.EdgeX).Append('/').Append(row.EdgeY)
              .Append("  ").AppendLine(row.Verdict);
        }
        return sb.ToString();
    }

    /// <summary>Edge band names of a grab point, independent of the resize policy.</summary>
    private static (string X, string Y) BandEdges(Rect window, PointD grab, DragTuning tuning)
    {
        double ratio = tuning.ResizeZoneRatio;
        double zoneX = window.Width * ratio;
        double zoneY = window.Height * ratio;
        double dLeft = grab.X - window.Left;
        double dRight = window.Right - grab.X;
        double dTop = grab.Y - window.Top;
        double dBottom = window.Bottom - grab.Y;

        string x = "Center";
        if (dLeft <= zoneX && dLeft <= dRight) x = "Left";
        else if (dRight <= zoneX && dRight < dLeft) x = "Right";
        string y = "Center";
        if (dTop <= zoneY && dTop <= dBottom) y = "Top";
        else if (dBottom <= zoneY && dBottom < dTop) y = "Bottom";
        return (x, y);
    }

    private static string HorizontalEdge(DragIntent intent)
    {
        if (intent.Mode != DragMode.Resize) return "None";
        bool left = (intent.Edges & ResizeEdges.Left) != 0;
        bool right = (intent.Edges & ResizeEdges.Right) != 0;
        if (left && right) return "Center";
        if (left) return "Left";
        if (right) return "Right";
        return "Center";
    }

    private static string VerticalEdge(DragIntent intent)
    {
        if (intent.Mode != DragMode.Resize) return "None";
        bool top = (intent.Edges & ResizeEdges.Top) != 0;
        bool bottom = (intent.Edges & ResizeEdges.Bottom) != 0;
        if (top && bottom) return "Center";
        if (top) return "Top";
        if (bottom) return "Bottom";
        return "Center";
    }

    private static string Verdict(DragIntent intent, DragTuning tuning)
    {
        if (intent.Mode == DragMode.Move)
        {
            // Only the centre band of policy 2 (centre grab turns into move)
            // reaches a move verdict from the classifier.
            return "换成移动";
        }
        bool left = (intent.Edges & ResizeEdges.Left) != 0;
        bool right = (intent.Edges & ResizeEdges.Right) != 0;
        bool top = (intent.Edges & ResizeEdges.Top) != 0;
        bool bottom = (intent.Edges & ResizeEdges.Bottom) != 0;
        bool allFour = left && right && top && bottom;
        if (allFour) return "四向扩张（宽高同时变）";
        bool horizontal = intent.ResizesHorizontally;
        bool vertical = intent.ResizesVertically;
        if (horizontal && vertical) return "宽高同时变";
        if (horizontal) return "只变宽";
        if (vertical) return "只变高";
        return "无变化";
    }
}
