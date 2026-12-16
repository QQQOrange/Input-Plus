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
            $"ResizeCenter = {t.ResizeCenter}（{ResizeCenterLabel(t.ResizeCenter)}）",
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

    public static string ResizeCenterLabel(int policy) => policy switch
    {
        0 => "关闭缩放（一律移动）",
        1 => "九宫格边带缩放（角上双轴，边中单轴）",
        3 => "最近边单轴（冷路径）",
        _ => "未知",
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
            DragIntent intent = DragIntentClassifier.Classify(window, grab, dragDelta, t);
            rows.Add(new NineGridRow(
                label,
                grab,
                HorizontalEdge(intent),
                VerticalEdge(intent),
                Verdict(intent)));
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

    private static string HorizontalEdge(DragIntent intent)
    {
        if (intent.Mode != DragMode.Resize) return "None";
        if ((intent.Edges & ResizeEdges.Left) != 0) return "Left";
        if ((intent.Edges & ResizeEdges.Right) != 0) return "Right";
        return "Center";
    }

    private static string VerticalEdge(DragIntent intent)
    {
        if (intent.Mode != DragMode.Resize) return "None";
        if ((intent.Edges & ResizeEdges.Top) != 0) return "Top";
        if ((intent.Edges & ResizeEdges.Bottom) != 0) return "Bottom";
        return "Center";
    }

    private static string Verdict(DragIntent intent)
    {
        if (intent.Mode == DragMode.Move) return "移动";
        bool horizontal = intent.ResizesHorizontally;
        bool vertical = intent.ResizesVertically;
        if (horizontal && vertical) return "宽高同时变";
        if (horizontal) return "只变宽";
        if (vertical) return "只变高";
        return "无变化";
    }
}
