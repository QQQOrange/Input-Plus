using System;
using System.IO;
using System.Text;

namespace InputPlus.Core.Health;

/// <summary>
/// `--crash-report [--all]`：把崩溃现场**解出来给人看**（v1.9.45）。
///
/// 为什么要这个命令：数据目录里的 <c>crash-context-*.log</c> 在 v1.9.44 之前是用
/// <see cref="Security.SecureFile.WriteAllText"/> 写的 —— 也就是**加密**的。
/// 现场 5 份快照全是 <c>CLP2:...</c> 一行密文，用户只能把整段乱码贴过来，
/// 而程序自己也没有任何"读回来"的入口。v1.9.45 起新快照是明文，但这个命令仍然有用：
///   · 老快照（加密）照样能解 —— 走 <c>SecureFile.ReadAllText</c>，它认两种格式；
///   · 输出会同时落到 <c>%TEMP%\clp-crash-report.txt</c>，方便直接拖进聊天窗口；
///   · `--all` 一次把所有快照拼在一起（最多 <see cref="CrashGuard"/> 保留的份数）。
///
/// 只在命令行跑，不碰界面、不写配置。报告正文由 <see cref="BuildReport"/> 纯函数生成，
/// 自检直接喂一个假数据目录断言格式（见 <c>SelfTest.CrashReport.cs</c>）。
/// </summary>
internal static class CrashReportCli
{
    internal const string TempFileName = "clp-crash-report.txt";

    internal static int Run(string[] args)
    {
        bool all = Array.Exists(args, a => a.Equals("--all", StringComparison.OrdinalIgnoreCase));
        string dataDir = AppPaths.DataDir;

        (string report, _) = BuildReport(dataDir, all, DateTime.Now);

        string temp = Path.Combine(Path.GetTempPath(), TempFileName);
        try { File.WriteAllText(temp, report, new UTF8Encoding(false)); }
        catch { temp = "(写不出去)"; }

        try { Console.Out.WriteLine(report); } catch { /* 无控制台（WinExe）时只落文件 */ }
        try { Console.Out.WriteLine("报告已写入: " + temp); } catch { }

        return 0;
    }

    /// <summary>
    /// 纯函数：把 <paramref name="dataDir"/> 里的快照拼成一份可读报告。
    /// <paramref name="all"/>=false 时只输出最近一份。
    /// </summary>
    internal static (string Text, int Shown) BuildReport(string dataDir, bool all, DateTime now)
    {
        var sb = new StringBuilder();
        sb.AppendLine("Input Plus · 崩溃现场报告");
        sb.AppendLine("生成时间: " + now.ToString("yyyy-MM-dd HH:mm:ss"));
        sb.AppendLine("数据目录: " + dataDir);
        sb.AppendLine("版本: " + SafeVersion());
        sb.AppendLine();

        FileInfo[] snaps = CrashGuard.ListSnapshots(dataDir);
        sb.AppendLine($"快照数量: {snaps.Length}" + (snaps.Length == 0 ? "（没有崩溃记录 —— 这是好事）" : ""));
        sb.AppendLine();

        int shown = 0;
        foreach (FileInfo f in snaps)
        {
            if (!all && shown >= 1) break;
            shown++;

            sb.AppendLine(new string('=', 72));
            sb.AppendLine($"文件: {f.Name}   大小: {f.Length} 字节   修改: {f.LastWriteTime:yyyy-MM-dd HH:mm:ss}");
            sb.AppendLine(new string('=', 72));

            /* 加密的老快照由 ReadAllText 解；明文的新快照原样读。
             * 读失败也要把"哪一份读不出来"写进报告 —— 静默跳过等于让人以为没有这份。 */
            string body;
            try { body = Security.SecureFile.ReadAllText(f.FullName); }
            catch (Exception ex) { body = $"(读取失败：{ex.GetType().Name}: {ex.Message})"; }

            if (body.Trim().Length == 0) body = "(空文件)";
            sb.AppendLine(body.TrimEnd());
            sb.AppendLine();
        }

        return (sb.ToString(), shown);
    }

    private static string SafeVersion()
    {
        try { return typeof(CrashReportCli).Assembly.GetName().Version?.ToString(3) ?? "?"; }
        catch { return "?"; }
    }
}
