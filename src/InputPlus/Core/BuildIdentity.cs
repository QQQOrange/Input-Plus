using System;
using System.Diagnostics;
using System.IO;

namespace InputPlus.Core;

/// <summary>
/// 当前二进制的"身份"（exe 路径 / 写入时间 / 字节数 / 版本）以及
/// "运行中的实例是不是旧版构建"的判定。
///
/// 为什么要有它（Wave L-10，2026-12-17 16:23 现场）：
/// 覆盖 exe 之后如果旧实例还在托盘里跑，双击新 exe 会撞上单实例锁 ——
/// 新进程只把旧实例唤到前台就退出，**新代码一行都没跑**，日志里也看不出区别。
/// 当天 16:09 换入的新版就是这样被 15:21 启动的旧进程整个吞掉的：
/// 16:23:04 的日志只有一句「已有实例在运行，唤醒它并退出」，用户在旧进程上
/// 复测，16:23:29–16:23:46 又复现了同一个幽灵层，于是反馈「这个问题仍然没有得到解决」。
///
/// 判据（纯比较，便于自检直接喂）：
/// 磁盘上当前 exe 的 UTC 写入时间 晚于 运行中进程的 UTC 启动时间超过 2 秒 →
/// 运行中的进程不可能是这份 exe 启动的（文件是后来才写下的），必须明确提示
/// 用户从托盘退出旧实例后重新启动。2 秒余量用于吃掉复制/解压带来的时间戳误差。
/// </summary>
public static class BuildIdentity
{
    /// <summary>写入时间比启动时间晚多少秒以上才判为"旧实例"。留 2 秒余量避免误报。</summary>
    public const double StaleToleranceSeconds = 2.0;

    /// <summary>一份二进制（或进程映像）的身份快照。时间一律存 UTC。</summary>
    public readonly record struct Snapshot(string? ExePath, DateTime WrittenAtUtc, long SizeBytes, string Version);

    /// <summary>
    /// 当前 exe 是否比正在运行的实例更新（运行中的实例是旧构建）。
    /// 两个参数都必须是 UTC 时间；相同 / 早于 / 只晚 2 秒以内都不算。
    /// </summary>
    public static bool IsOwnExeNewerThanRunning(DateTime ownExeWrittenUtc, DateTime runningStartedUtc)
        => ownExeWrittenUtc - runningStartedUtc > TimeSpan.FromSeconds(StaleToleranceSeconds);

    /// <summary>把 UTC 时间按本机时区格式化成日志里统一的写法；未指定时区的直接按原值输出。</summary>
    public static string FormatLocal(DateTime time)
    {
        DateTime local = time.Kind == DateTimeKind.Utc ? time.ToLocalTime() : time;
        return local.ToString("yyyy-MM-dd HH:mm:ss");
    }

    /// <summary>读取当前进程的 exe 身份。任何一步失败都不抛，用最小/占位值收口。</summary>
    public static Snapshot CaptureOwn(string? exePath = null)
    {
        string? path = exePath ?? SafeProcessPath();
        DateTime written = DateTime.MinValue;
        long size = 0;
        if (!string.IsNullOrEmpty(path))
        {
            try
            {
                var fi = new FileInfo(path);
                if (fi.Exists)
                {
                    written = fi.LastWriteTimeUtc;
                    size = fi.Length;
                }
            }
            catch { }
        }

        string version = "?";
        try { version = typeof(BuildIdentity).Assembly.GetName().Version?.ToString(3) ?? "?"; }
        catch { }
        return new Snapshot(path, written, size, version);
    }

    private static string? SafeProcessPath()
    {
        try { return Environment.ProcessPath; } catch { }
        try { return Process.GetCurrentProcess().MainModule?.FileName; } catch { }
        return null;
    }

    /// <summary>一行式描述，写日志用。</summary>
    public static string Describe(Snapshot s)
        => $"exe={(string.IsNullOrEmpty(s.ExePath) ? "?" : s.ExePath)} " +
           $"写入={FormatLocal(s.WrittenAtUtc)} 大小={s.SizeBytes} 版本={s.Version}";

    /// <summary>发现旧实例仍在运行时给用户看的提示（弹窗正文）。</summary>
    public static string BuildStaleNotice(DateTime ownWrittenUtc, DateTime runningStartedUtc, int pid, string? runningExePath)
    {
        string runPath = string.IsNullOrEmpty(runningExePath) ? "" : $"（{runningExePath}）";
        return "检测到旧版本仍在运行，你刚启动的新版程序不会生效。" + Environment.NewLine + Environment.NewLine +
               $"正在运行的实例：PID {pid}，启动于 {FormatLocal(runningStartedUtc)}{runPath}" + Environment.NewLine +
               $"当前磁盘上的程序：写入于 {FormatLocal(ownWrittenUtc)}" + Environment.NewLine + Environment.NewLine +
               "旧进程不会自动加载刚替换的新代码。请先在系统托盘右键 Input Plus → 退出，" +
               "确认托盘图标消失后，再重新启动本程序。";
    }
}
