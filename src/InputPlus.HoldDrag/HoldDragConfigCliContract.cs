using System.Globalization;
using System.Text;

namespace InputPlus.HoldDrag;

/// <summary>
/// Effective runtime configuration shown by <c>--holddrag-config</c>.  The
/// drag tuning members drive the live classification; the remaining strings
/// and numbers are host settings that the report prints verbatim.
/// </summary>
public sealed record HoldDragCliConfig(
    string DataDirectory,
    bool HoldDragEnabled,
    string? HoldDragJson,
    string TriggerKey,
    string TriggerDisplayName,
    int TriggerHoldMs,
    string DeviceLabel,
    bool SwallowTrigger,
    string ActionLeft,
    string ActionRight,
    string ActionMiddle,
    string ActionX1,
    string ActionX2,
    int DefaultCenterFraction,
    bool AutoSnap,
    int SnapThreshold,
    DragTuning Tuning)
{
    /// <summary>
    /// Four-step auto-snap level as stored by the runtime configuration.  A
    /// negative value means "not supplied" and falls back to the boolean
    /// <see cref="AutoSnap"/> (true = level 3).  The report prints the level
    /// because that is the value the user actually configured.
    /// </summary>
    public int AutoSnapLevel { get; init; } = -1;
}

/// <summary>Deterministic report and exit code of the configuration probe.</summary>
public sealed record HoldDragConfigCliResult(string Report, int ExitCode);

/// <summary>
/// Pure contract for <c>--holddrag-config</c>: lays out the effective
/// hold-drag configuration, the edge-band arithmetic, the two warning lines
/// and the nine-cell classification table on a 400x300 window at (100,100).
/// The nine rows come from <see cref="HoldDragConfigProbe.NineGrid"/> so the
/// report shows exactly what the real classifier resolves.  Host settings and
/// file output stay outside this type.
/// </summary>
public static class HoldDragConfigCliContract
{
    public const string Flag = "--holddrag-config";
    public const string ReportFileName = "holddrag-config.txt";
    public const int ExitOk = 0;
    public const int ProbeWidth = 400;
    public const int ProbeHeight = 300;
    public const int ProbeX = 100;
    public const int ProbeY = 100;

    public const string FooterLine = "提示：想改这几个值，可在设置 → 按住拖拽里改（界面没暴露的项存进 HoldDragJson，需手改 JSON）。";

    public static Rect ProbeWindow => new(ProbeX, ProbeY, ProbeWidth, ProbeHeight);

    public static HoldDragConfigCliResult Build(HoldDragCliConfig config)
    {
        ArgumentNullException.ThrowIfNull(config);
        DragTuning tuning = (config.Tuning ?? DragTuning.Default).Normalize();
        string json = config.HoldDragJson ?? string.Empty;
        var report = new StringBuilder();

        report.AppendLine("按住拖拽配置（" + config.DataDirectory + "）");
        report.AppendLine("  总开关 HoldDragEnabled = " + Bool(config.HoldDragEnabled));
        report.AppendLine("  HoldDragJson 长度 = " + json.Length.ToString(CultureInfo.InvariantCulture)
                          + (string.IsNullOrWhiteSpace(json) ? "（没存过，全部走出厂值）" : string.Empty));
        report.AppendLine();

        report.AppendLine("  触发键        = " + config.TriggerKey + "（" + config.TriggerDisplayName + "）");
        report.AppendLine("  长按阈值      = " + config.TriggerHoldMs.ToString(CultureInfo.InvariantCulture) + " ms");
        report.AppendLine("  设备范围      = " + config.DeviceLabel);
        report.AppendLine("  吞掉触发键    = " + Bool(config.SwallowTrigger));
        report.AppendLine("  左/右/中键    = " + config.ActionLeft + " / " + config.ActionRight + " / " + config.ActionMiddle);
        report.AppendLine("  X1/X2        = " + config.ActionX1 + " / " + config.ActionX2);
        report.AppendLine("  节流/步进    = 移动 " + tuning.MoveRate.ToString(CultureInfo.InvariantCulture)
                          + " / 缩放步进 " + tuning.ResizeRate.ToString(CultureInfo.InvariantCulture) + "%");
        report.AppendLine("  CenterFraction= " + tuning.CenterFraction.ToString(CultureInfo.InvariantCulture)
                          + " %（中间带；出厂 " + config.DefaultCenterFraction.ToString(CultureInfo.InvariantCulture) + "）");
        report.AppendLine("  SidesFraction = " + tuning.SidesFraction.ToString(CultureInfo.InvariantCulture)
                          + "（已不参与选边，只做 ini 往返）");
        report.AppendLine("  ResizeCenter  = " + tuning.ResizeCenter.ToString(CultureInfo.InvariantCulture)
                          + " " + HoldDragConfigProbe.ResizeCenterLabel(tuning.ResizeCenter));
        report.AppendLine("  同时两轴      = " + (tuning.ResizeBothAxes
            ? "True（一轴在中间带时按手势收养）"
            : "False（纯九宫格，一轴必被锁死）"));
        report.AppendLine("  收养阈值      = " + tuning.ResizeAxesThreshold.ToString(CultureInfo.InvariantCulture)
                          + " px（越过它才把中间带那一轴跟着改）");
        int autoSnapLevel = config.AutoSnapLevel >= 0 ? config.AutoSnapLevel : (config.AutoSnap ? 3 : 0);
        report.AppendLine("  AutoSnap      = " + autoSnapLevel.ToString(CultureInfo.InvariantCulture)
                          + "   SnapThreshold = " + config.SnapThreshold.ToString(CultureInfo.InvariantCulture) + " px");

        int sidePercent = (100 - tuning.CenterFraction) / 2;
        report.AppendLine();
        report.AppendLine("  边带宽度 = 宽/高的 " + sidePercent.ToString(CultureInfo.InvariantCulture)
                          + "%，中间带 = " + Math.Max(0, 100 - (2 * sidePercent)).ToString(CultureInfo.InvariantCulture) + "%");
        if (tuning.ResizeCenter == 3)
        {
            report.AppendLine("  ⚠ ResizeCenter=3：抓到正中间只会按最近的一条边缩放 —— 这一档天然是单轴。");
        }
        if (sidePercent * 2 >= 100)
        {
            report.AppendLine("  ⚠ CenterFraction 太小（或为 0）：中间带消失，任何一点都会命中边带。");
        }

        report.AppendLine();
        report.AppendLine("九宫格演算（窗口 " + ProbeWidth + "x" + ProbeHeight + " @ " + ProbeX + "," + ProbeY + "）");
        report.AppendLine("  抓点           EdgeX/EdgeY       结果");
        foreach (NineGridRow row in HoldDragConfigProbe.NineGrid(ProbeWindow, tuning))
        {
            report.AppendLine("  " + Pad(row.Label, 12) + " " + Pad(row.EdgeX + "/" + row.EdgeY, 18) + " " + Verdict(row));
        }

        report.AppendLine();
        report.AppendLine(FooterLine);
        return new HoldDragConfigCliResult(report.ToString(), ExitOk);
    }

    /// <summary>Report wording for one nine-cell row, computed from its verdict.</summary>
    public static string Verdict(NineGridRow row)
    {
        ArgumentNullException.ThrowIfNull(row);
        return row.Verdict switch
        {
            "移动" => "换成移动",
            "换成移动" => "换成移动",
            "四向扩张（宽高同时变）" => "四向扩张（宽高同时变）",
            "宽高同时变" => "宽高同时变",
            "只变宽" => "单轴（只变宽）",
            "只变高" => "单轴（只变高）",
            "无变化" => "无变化",
            _ => row.Verdict,
        };
    }

    private static string Bool(bool value) => value ? "True" : "False";

    private static string Pad(string text, int width)
    {
        int length = 0;
        foreach (char c in text) length += c > 0x7F ? 2 : 1;
        if (length >= width) return text;
        var padded = new StringBuilder(text, width);
        for (int i = length; i < width; i++) padded.Append(' ');
        return padded.ToString();
    }
}
