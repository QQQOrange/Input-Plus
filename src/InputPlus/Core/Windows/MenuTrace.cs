using System;
using System.IO;

namespace InputPlus.Core.Windows;

/// <summary>
/// 附加菜单（中键菜单）交互的**明文**诊断（v1.7.40）。
///
/// 为什么要有它：附加菜单出问题时，能说明真相的东西全在**加密**日志里
/// （`CLP2:` 开头），而且"悬停不开二级 / 点了没反应 / 点完卡住"这三种
/// 完全不同的故障在加密日志里长得一模一样 —— 用户报一句"卡死"，
/// 排查就得先让他导日志、再解密，来回一轮半天。
///
/// 2026-11-30 的现场就吃过这个亏：日志停在"菜单已弹出"之后整整 3 分钟一行都没有，
/// 既分不清是"点击没送到窗口"还是"送到了但处理卡住"。
///
/// 这里只记**低频**事件（弹出 / 悬停展开 / 点击 / 动作 / 关闭），
/// 每行一个时间戳，写在 `%TEMP%\inputplus-menu.log`：用户直接把文件发过来，
/// 一眼就能看出断在哪一步。超过 256KB 直接重写，不会无限长。
/// </summary>
internal static class MenuTrace
{
    private static readonly object Gate = new();

    /// <summary>诊断文件路径（提示用户时直接给这个）。</summary>
    internal static string Path => System.IO.Path.Combine(System.IO.Path.GetTempPath(), "inputplus-menu.log");

    /* ★ 写盘改到后台线程（v1.7.52）。
     *
     * 为什么：这个函数会在**低级鼠标钩子的回调里**被调用（闸门判"点在外面"、
     * 会话钩子判命中）。同步 File.AppendAllText 一旦碰上磁盘忙 / 杀软扫描，
     * 回调就超过 LowLevelHooksTimeout（默认 300ms）—— 系统会**静默摘掉钩子**
     * 并把这次输入丢掉，用户看到的就是"鼠标键盘全卡住"。
     * 仓库里 AttachDiag 早就踩过同一个坑，注释写得很清楚，这里照抄它的做法：
     * 只入队，写盘交给一条后台线程；队列满了直接丢 —— 日志永远不能拖住输入。
     */
    private static readonly System.Collections.Concurrent.ConcurrentQueue<string> Queue = new();
    private static int _pumpStarted;

    internal static void Write(string line)
    {
        if (Queue.Count > 512) return;
        Queue.Enqueue($"{DateTime.Now:yyyy-MM-dd HH:mm:ss.fff}  {line}");
        if (Interlocked.Exchange(ref _pumpStarted, 1) != 0) return;

        var thread = new System.Threading.Thread(Pump)
        {
            IsBackground = true,
            Name = "InputPlus.MenuTrace",
            Priority = System.Threading.ThreadPriority.BelowNormal,
        };
        thread.Start();
    }

    private static void Pump()
    {
        while (true)
        {
            try
            {
                if (!Queue.TryDequeue(out string? line))
                {
                    System.Threading.Thread.Sleep(120);
                    continue;
                }

                lock (Gate)
                {
                    var info = new FileInfo(Path);
                    if (info.Exists && info.Length > 256 * 1024) File.Delete(Path);
                    File.AppendAllText(Path, line + Environment.NewLine);
                }
            }
            catch
            {
                System.Threading.Thread.Sleep(300);   // 写不进去就歇一会儿，绝不重试到把线程烧死
            }
        }
    }
}
