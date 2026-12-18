using System;
using System.Diagnostics;
using System.IO;
using System.Text;
using System.Threading;
using InputPlus.Core.Qbar;
using InputPlus.Core.Qbar.Search;
using InputPlus.Core.Settings;

namespace InputPlus.Core.FileDialog;

/// <summary>
/// <c>--dialog-search "词"</c>：只跑文件对话框浮层这一条搜索链路
/// （<see cref="DialogSearchProvider"/> → qbar 引擎），不开对话框、不建浮层。
///
/// 为什么需要它：这个浮层的坏法只有一种表现 —— 空列表。而空列表可能来自
/// 「索引没打开 / 索引真没有 / 被优先级规则藏了 / 被范围筛掉了」，
/// 在界面上长得一模一样（v1.7.106 之前更糟：连"空"都不显示，屏幕上毫无反应）。
/// 命令行这一份把每一环的原始状态打出来，还能实测"叫醒索引之后要不要重查"。
/// </summary>
internal static class DialogSearchCli
{
    public static int Run(string[]? args)
    {
        try { Console.OutputEncoding = Encoding.UTF8; } catch (IOException) { }

        string keyword = "";
        bool folders = false;
        for (int i = 0; args != null && i < args.Length; i++)
        {
            if (args[i].Equals("--dialog-search", StringComparison.OrdinalIgnoreCase) && i + 1 < args.Length)
                keyword = args[i + 1];
            else if (args[i].Equals("--folders", StringComparison.OrdinalIgnoreCase)) folders = true;
        }
        keyword = (keyword ?? "").Trim();

        var sb = new StringBuilder();
        sb.AppendLine("=== 文件对话框浮层的搜索链路 ===");
        sb.AppendLine("时间: " + DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss"));
        sb.AppendLine("关键词: " + (keyword.Length == 0 ? "（空：只取最近使用）" : keyword));
        sb.AppendLine("范围: " + (folders ? "只搜文件夹" : "文件和文件夹"));
        sb.AppendLine("索引（查询前）: " + QbarIndex.Status
                      + " · Ready=" + QbarIndex.Ready + " Building=" + QbarIndex.Building
                      + " Starting=" + QbarIndex.Starting);
        sb.AppendLine();

        var provider = new DialogSearchProvider(SettingsStore.Load);
        var query = DialogSearchQuery.Create(keyword, folders ? DialogScope.Folders : DialogScope.All);

        DialogSearchResult result = default;
        var watch = Stopwatch.StartNew();
        int attempt = 0;
        while (watch.Elapsed.TotalSeconds < 15)
        {
            attempt++;
            var sw = Stopwatch.StartNew();
            result = provider.Search(query, 20);
            sw.Stop();

            /* 这一行就是浮层脚注上会显示的那句话：Note 为空 = 后端答了（真没有）。 */
            sb.AppendLine($"第 {attempt} 次: {result.Count} 条 · {sw.Elapsed.TotalMilliseconds:0.0}ms"
                          + " · Ready=" + QbarIndex.Ready
                          + " · " + (result.Note.Length == 0 ? "（后端答了：真没有）" : result.Note));

            if (result.Count > 0 || !result.IndexPending) break;
            Thread.Sleep(250);
        }
        sb.AppendLine();
        sb.AppendLine("唤醒索引次数: " + provider.WakeCount);
        sb.AppendLine("索引（查询后）: " + QbarIndex.Status
                      + " · 文件 " + QbarIndex.FileCount + " 个，目录 " + QbarIndex.DirCount + " 个");
        sb.AppendLine("后端一句话: " + (QbarTantivyBackend.LastDetail.Length == 0 ? "（没走索引）" : QbarTantivyBackend.LastDetail));
        sb.AppendLine();
        sb.AppendLine("命中:");
        foreach (DialogSelection item in result.Items)
            sb.AppendLine("  " + (item.IsFolder ? "[目录] " : "[文件] ") + item.Path);

        Write("clp-dialog-search.txt", sb.ToString());
        return result.Count > 0 ? 0 : 3;
    }

    private static void Write(string fileName, string text)
    {
        try { Console.Out.WriteLine(text); } catch { }
        foreach (string dir in new[] { Path.GetTempPath(), AppPaths.DataDir })
        {
            try
            {
                if (string.IsNullOrEmpty(dir)) continue;
                Directory.CreateDirectory(dir);
                File.WriteAllText(Path.Combine(dir, fileName), text, Encoding.UTF8);
            }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }
    }
}
