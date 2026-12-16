using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text;
using InputPlus.Core.Settings;
using InputPlus.Gestures;
using InputPlus.Host;

namespace InputPlus.Core.Gestures;

/// <summary>
/// <c>--gesture-prefs &lt;路径&gt; [--dry]</c>：只搬**外观/时序偏好**，一条手势都不动。
///
/// 参数解析 / 输入形态（prefs.json、目录、备份包、同目录兄弟 prefs.json）/ 报告文本 /
/// 退出码全部委托 <see cref="GesturePrefsCliContract"/>；这里只接真实设置与文件系统，
/// 并把报告写到数据目录（gesture-prefs.txt）。
/// 退出码：0 成功；2 参数/文件问题；3 异常。
/// </summary>
internal static class GesturePrefsCli
{
    public static int Run(string[] args)
    {
        string outPath = Path.Combine(AppPaths.DataDir, GesturePrefsCliContract.ReportFileName);
        try
        {
            var settings = SettingsStore.Load();
            var environment = new GesturePrefsCliEnvironment(
                AppPaths.DataDir,
                DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture),
                new FileSystemPrefsIo(),
                GesturePrefsTranslator.ToAppearance(settings),
                updated =>
                {
                    GesturePrefsTranslator.WriteBack(updated, settings);
                    return SettingsStore.Save(settings);
                });

            GesturePrefsCliResult result = GesturePrefsCliContract.Run(args, environment);
            WriteReport(outPath, result.Report);
            Console.WriteLine(result.Report);
            return result.ExitCode;
        }
        catch (Exception ex)
        {
            var sb = new StringBuilder();
            sb.AppendLine(GesturePrefsCliContract.HeaderLine);
            sb.AppendLine($"时间：{DateTime.Now:yyyy-MM-dd HH:mm:ss}");
            sb.AppendLine($"数据目录：{AppPaths.DataDir}");
            sb.AppendLine();
            sb.AppendLine("异常：" + ex);
            WriteReport(outPath, sb.ToString());
            Console.WriteLine(sb.ToString());
            return GesturePrefsCliContract.ExitFailure;
        }
    }

    private static void WriteReport(string path, string report)
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllText(path, report, new UTF8Encoding(false));
        }
        catch
        {
            // 写不出报告也不影响退出码。
        }
    }
}
