using System;
using System.Text;
using InputPlus.Core.Windows;

namespace InputPlus.Core;

/// <summary>
/// `--reset-opacity`：把所有被本程序压暗过的窗口恢复成不透明。
///
/// 为什么要有这个命令：`winTransparent` 作用的是**当时的前台窗口**
/// （`WindowActions.Target =&gt; WindowService.Foreground`），所以
///   · 误触发之后，用户根本不知道被改的是哪个窗口；
///   · 那个窗口一关，连进程内的档位缓存都跟着没了，只能猜；
///   · 档位是 255 → 215 → 175 → 135 → 90 循环，误触发的窗口可能正停在
///     中间某一档，用户按几次也未必能按回 255（按过头又变暗）。
///
/// 判据放在 <see cref="WindowService.RestoreAllOpacity"/> 里：
/// 只看 alpha 是否命中本程序那四档，看到 layered 就动是绝对不行的。
/// </summary>
public static class OpacityReset
{
    public static int Run(string[] args)
    {
        var sb = new StringBuilder();
        sb.AppendLine("=== 恢复窗口透明度 ===");
        sb.AppendLine($"时间: {DateTime.Now:yyyy-MM-dd HH:mm:ss}");
        sb.AppendLine($"数据目录: {AppPaths.DataDir}");
        sb.AppendLine();

        var restored = WindowService.RestoreAllOpacity();
        if (restored.Count == 0)
        {
            sb.AppendLine("没有找到被本程序压暗的窗口：所有 layered 窗口的 alpha 都不是本程序的档位");
            sb.AppendLine("（215 / 175 / 135 / 90）。要么已经被恢复过，要么那个窗口已经关掉了。");
            sb.AppendLine();
            sb.AppendLine("注：本命令只认这几档，**不会**去动浏览器、播放器、WPF 弹层这些");
            sb.AppendLine("自己合法使用 layered 的窗口。");
        }
        else
        {
            /* 「→ {To}」而不是写死 255：这个命令现在有**两遍**恢复 ——
             * 认四档 alpha 的 EnumWindows（一律回 255），和拖动半透明按盘上账本还原的那遍。
             * 后者对"原本就半透明"的窗口要还回它自己那一档（比如 140），
             * 写死 255 会对着用户报一个假结果。老那趟的输出完全不变（215 → 255 还是 215 → 255）。 */
            sb.AppendLine($"已恢复 {restored.Count} 个窗口（alpha 归位，原本不分层的摘掉 WS_EX_LAYERED）：");
            foreach (var r in restored)
            {
                string title = r.Title.Length > 70 ? r.Title[..70] + "…" : r.Title;
                sb.AppendLine($"  0x{r.Hwnd.ToInt64():X}  {r.From,3} → {r.To,3}  {r.Proc}  | {title}");
            }
        }

        CliOutput.Report("Input Plus · 恢复窗口透明度", "opacity-reset.txt", sb.ToString());
        return 0;
    }
}
