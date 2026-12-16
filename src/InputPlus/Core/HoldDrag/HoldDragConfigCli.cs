using System;
using System.Text;
using InputPlus.Core.Settings;
using InputPlus.HoldDrag;

namespace InputPlus.Core.HoldDrag;

/// <summary>
/// `--holddrag-config` 的薄壳：读一次设置 → 投影成 <see cref="HoldDragCliConfig"/> →
/// 交给纯契约 <see cref="HoldDragConfigCliContract.Build"/> 排版 → 标准输出 + 落盘。
///
/// 报告格式（行序、字段名、九宫格表头与 9 行判词、结尾提示）全部由契约决定，
/// 本文件只管文件 IO 与退出码 —— 自检拿 <c>docs/golden/holddrag-config.golden.txt</c>
/// 与这里的输出逐字节比对。
/// </summary>
internal static class HoldDragConfigCli
{
    public static int Run(string[] args)
    {
        _ = args;
        AppSettings settings = SettingsStore.Load();
        HoldDragEffective effective = HoldDragConfigProjection.Project(settings.HoldDragJson);
        DragSettings doc = effective.Document;

        var config = new HoldDragCliConfig(
            DataDirectory: AppPaths.DataDir,
            HoldDragEnabled: settings.HoldDragEnabled,
            HoldDragJson: settings.HoldDragJson,
            TriggerKey: doc.TriggerChord,
            TriggerDisplayName: HoldDragKeyText.DisplayName(doc.TriggerChord),
            TriggerHoldMs: doc.HoldDelayMs,
            DeviceLabel: HoldDragDeviceScope.Label(doc.DeviceScope),
            SwallowTrigger: doc.ConsumeTrigger,
            ActionLeft: doc.LeftButtonAction,
            ActionRight: doc.RightButtonAction,
            ActionMiddle: doc.MiddleButtonAction,
            ActionX1: doc.Side1Action,
            ActionX2: doc.Side2Action,
            DefaultCenterFraction: DragSettings.DefaultCenterFraction,
            AutoSnap: doc.SnapMode > 0,
            SnapThreshold: doc.SnapEdgePx,
            Tuning: effective.Tuning)
        {
            AutoSnapLevel = doc.SnapMode,
        };

        HoldDragConfigCliResult result = HoldDragConfigCliContract.Build(config);
        Console.Out.Write(result.Report);
        try
        {
            string file = System.IO.Path.Combine(AppPaths.DataDir, HoldDragConfigCliContract.ReportFileName);
            System.IO.File.WriteAllText(file, result.Report, new UTF8Encoding(false));
        }
        catch
        {
            // 写不出文件不影响结论：标准输出已经有了。
        }
        return result.ExitCode;
    }
}
