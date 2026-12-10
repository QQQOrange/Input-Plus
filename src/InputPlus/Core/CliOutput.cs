using InputPlus.Core.Security;
using System;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using static InputPlus.Core.Interop.NativeMethods;

namespace InputPlus.Core;

/// <summary>
/// 诊断命令的输出通道。
///
/// 为什么需要它：本程序是**窗口型 exe**（WinExe），没有控制台。
/// 用户在 PowerShell 里直接 `<c>&amp; InputPlus.exe --hooktest</c> 时：
///   · PowerShell 不等 GUI 程序，命令"立刻返回"，看起来像没反应；
///   · 即使等到进程结束，<c>Console.WriteLine</c> 也没有控制台可写，输出直接丢掉。
///
/// 于是诊断结果谁都看不到 —— 这正是"发了命令一点反应都没有"的原因。
///
/// 现在统一走这里：
///   ① 尝试挂上父进程的控制台（从命令行启动时能看到文字）；
///   ② 一定写一份到数据目录 <c>logs\*.txt</c>；
///   ③ 还弹一个消息框 —— 双击运行也能看到结论。
/// </summary>
internal static class CliOutput
{

    private const int AttachParentProcess = -1;

    /// <summary>报告写到哪里（数据目录下）。</summary>
    public static string ReportPath(string name)
        => Path.Combine(AppPaths.DataDir, "logs", name);

    /// <summary>
    /// 输出一段诊断结果：能挂上控制台就打印，同时写文件，并弹窗显示。
    /// </summary>
    /// <param name="title">窗口标题</param>
    /// <param name="fileName">报告文件名（logs 目录下）</param>
    /// <param name="text">报告正文</param>
    public static void Report(string title, string fileName, string text)
    {
        bool hasConsole = false;

        // ① 从命令行启动时，挂到父进程的控制台上
        try
        {
            if (AttachConsole(AttachParentProcess))
            {
                hasConsole = true;
                var stdout = Console.OpenStandardOutput();
                Console.SetOut(new StreamWriter(stdout, new UTF8Encoding(false)) { AutoFlush = true });
                Console.WriteLine();
                Console.WriteLine(text);
            }
        }
        catch { /* 没有控制台是常态 */ }

        /* 有没有人替用户把文字**接住**了：控制台（cmd / PowerShell 里直接跑）
         * 或者管道（bash 的 $(...)、`| tee`、CI 采集）。这两种情况下弹窗纯粹是
         * 帮倒忙 —— 它是**模态**的，会一直卡在那里等一次点击，于是脚本永远拿不到
         * 退出码。实测踩到过：`--qa-import` 在管道里跑，报告早就写完了，进程却
         * 挂在消息框上，只能用 taskkill 收尸（退出码 1，看着像命令失败）。
         *
         * 所以真正的判据不是"能不能打印"，而是"用户还会不会需要一眼看见它"：
         * 双击 exe 时没有控制台也没有管道 —— 那才是必须弹窗的那一种。 */
        bool delivered = hasConsole || StdOutIsPipedOrFile();

        // ② 一定落盘，方便用户把文件发出来
        string path = ReportPath(fileName);
        try
        {
            string? dir = Path.GetDirectoryName(path);
            if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
            SecureFile.WriteAllText(path, text + Environment.NewLine);
        }
        catch { /* 写不了就只弹窗 */ }

        // ③ 弹窗：只在"文字没到任何人手里"时（双击运行就这么一种）
        if (!delivered)
        {
            try
            {
                string body = text;
                try { if (File.Exists(path)) body += Environment.NewLine + "报告已保存：" + path; } catch { }
                System.Windows.MessageBox.Show(body, title,
                    System.Windows.MessageBoxButton.OK, System.Windows.MessageBoxImage.Information);
            }
            catch { /* 无界面环境（如服务）时忽略 */ }
        }

        if (hasConsole)
        {
            try { FreeConsole(); } catch { }
        }
    }

    /// <summary>
    /// 标准输出是不是被管道或文件接走了（<c>$(...)</c>、<c>| tee</c>、CI 采集）。
    ///
    /// 为什么不用 <c>Console.IsOutputRedirected</c>：本程序是 WinExe，没有控制台时
    /// 标准句柄是**空句柄**，而 <c>Console</c> 那一串属性在空句柄上的行为并不稳定
    /// （.NET 的实现细节，不是契约）。这里直接问内核要句柄类型，双击启动的场景
    /// 拿到的是 0（无效句柄）→ 返回 false → 照常弹窗，pd 行为与以前一致。
    /// </summary>
    private static bool StdOutIsPipedOrFile()
    {
        try
        {
            IntPtr handle = GetStdHandle(StdOutputHandle);
            if (handle == IntPtr.Zero || handle == new IntPtr(-1)) return false;

            /* FILE_TYPE_DISK = 1（重定向到文件）、FILE_TYPE_PIPE = 3（管道）。
             * FILE_TYPE_CHAR = 2 是控制台本身 —— 那种情况 AttachConsole 已经处理了。 */
            uint type = GetFileType(handle);
            return type == 1 || type == 3;
        }
        catch { return false; }
    }
}
