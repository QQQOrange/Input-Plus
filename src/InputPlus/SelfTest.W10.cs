using System;
using System.Globalization;
using InputPlus.Core;

namespace InputPlus;

/// <summary>
/// 自检：Wave L-10（2026-12-17）——「换包后新 exe 被旧实例单实例吞掉，复测的仍是旧代码」。
///
/// 现场（验证包 InputPlus Data/logs/app.log 16:23）：
///   15:21:21 启动的旧进程一直活到 16:26:44；16:09 换入的新版 exe 在 16:23:04 双击时
///   只写了一行「已有实例在运行，唤醒它并退出」就退了；随后 16:23:29–16:23:46
///   旧进程照旧复现幽灵层（菜单关掉后鼠标左右键被吞，Esc 14 秒后才退出层）。
///
/// 修复（防呆 + 可观测）：
///   · 单实例唤醒前比较"当前 exe 写入时间"与"运行进程启动时间"（容差 2 秒），
///     前者更新 → 判为旧实例仍在运行：日志写双方身份，手动启动时弹窗明确要求
///     先从托盘退出旧实例再重新启动；
///   · 启动日志加一行 [构建] exe 路径 / 写入时间 / 大小 / 版本 / PID，翻日志即可核对。
/// 这里验证纯判定、提示文案与本机 exe 身份读取。
/// </summary>
public static partial class SelfTest
{
    private static void TestW10StaleInstanceGuard()
    {
        Section("Wave L-10：旧实例仍在运行时的判定与提示（换包未生效防呆）");

        // 现场数字：旧进程本地 15:21:21 启动（UTC 07:21:21），新 exe 本地 16:09:00 写入（UTC 08:09:00）。
        var started = new DateTime(2026, 12, 17, 7, 21, 21, DateTimeKind.Utc);
        var written = new DateTime(2026, 12, 17, 8, 9, 0, DateTimeKind.Utc);

        Check("W10：新 exe 写入晚于运行进程启动（晚 48 分钟）→ 判为旧实例仍在运行",
            BuildIdentity.IsOwnExeNewerThanRunning(written, started));
        Check("W10：同一份 exe 启动（写入早于启动 10 分钟）→ 不是旧实例",
            !BuildIdentity.IsOwnExeNewerThanRunning(started.AddMinutes(-10), started));
        Check("W10：写入时间与启动时间相同 → 不误报",
            !BuildIdentity.IsOwnExeNewerThanRunning(started, started));
        Check("W10：写入只晚 1 秒（容差内）→ 不误报",
            !BuildIdentity.IsOwnExeNewerThanRunning(started.AddSeconds(1), started));
        Check("W10：写入晚 2 秒（容差边界）→ 不误报",
            !BuildIdentity.IsOwnExeNewerThanRunning(started.AddSeconds(2), started));
        Check("W10：写入晚 3 秒（超过容差）→ 判为旧实例",
            BuildIdentity.IsOwnExeNewerThanRunning(started.AddSeconds(3), started));
        Check("W10：运行实例启动时间晚于 exe 写入（正常启动）→ 不是旧实例",
            !BuildIdentity.IsOwnExeNewerThanRunning(written, written.AddHours(1)));

        string startLocal = started.ToLocalTime().ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture);
        string writeLocal = written.ToLocalTime().ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture);
        string notice = BuildIdentity.BuildStaleNotice(
            written, started, 7632, @"D:\Desktop\InputPlus-验证包-2026-12-17\InputPlus.exe");
        Check("W10 提示：写明旧实例 PID、启动时间、新 exe 写入时间与路径",
            notice.Contains("PID 7632") && notice.Contains(startLocal) && notice.Contains(writeLocal)
            && notice.Contains(@"D:\Desktop\InputPlus-验证包-2026-12-17\InputPlus.exe"),
            notice);
        Check("W10 提示：给出「托盘退出 → 重新启动」的明确步骤",
            notice.Contains("托盘") && notice.Contains("退出") && notice.Contains("重新启动")
            && notice.Contains("旧进程不会自动加载刚替换的新代码"));
        Check("W10 提示：运行实例路径未知时也照常生成",
            BuildIdentity.BuildStaleNotice(written, started, 42, null).Contains("PID 42"));

        var own = BuildIdentity.CaptureOwn();
        Check("W10 构建标识：读得到当前 exe 的路径、写入时间、大小与版本",
            !string.IsNullOrEmpty(own.ExePath) && own.SizeBytes > 0
            && own.WrittenAtUtc != DateTime.MinValue && own.Version != "?",
            BuildIdentity.Describe(own));
        string desc = BuildIdentity.Describe(own);
        Check("W10 构建标识：描述行包含路径、写入时间、大小与版本",
            own.ExePath != null && desc.Contains(own.ExePath) && desc.Contains("写入=")
            && desc.Contains(own.SizeBytes.ToString(CultureInfo.InvariantCulture))
            && desc.Contains(own.Version),
            desc);
    }
}
