using System.Diagnostics;
using System.Security.Principal;
using InputPlus.Core.Windows;

namespace InputPlus.Core;

/// <summary>
/// 提权辅助。
///
/// 为什么需要管理员权限：
///   * 普通进程的键盘钩子**收不到更高完整性级别窗口的输入**（UIPI 限制），
///     所以对着"以管理员身份运行"的程序按 Caps 组合键会完全没反应 ——
///     而且不报错，很难排查；
///   * 窗口绑定要操作提权程序的窗口也需要管理员。
///
/// 因此默认启动时如果当前不是管理员，就用 runas 重新拉起自己（只弹一次 UAC）。
/// 用户拒绝 UAC 时继续以普通权限运行，功能照常，只是管不了提权窗口。
///
/// ⚠ 关于"锁屏时也能用快捷键"：这件事**管理员权限做不到**。
///    锁屏会切到独立的 Winlogon 安全桌面，Windows 从设计上禁止普通进程
///    （包括管理员 + uiAccess）在那个桌面上安装键盘钩子或注入输入。
///    这是安全边界，不是权限高低的问题。详见 README 与 app.manifest。
/// </summary>
public static class ElevationHelper
{
    private const string ElevatedFlag = "--elevated";

    /// <summary>
    /// 诊断 / 自检类参数：这些命令不弹 UAC，否则会打断命令行流程
    /// （自检要立即返回结果，弹个 UAC 对话框就卡住了）。
    /// </summary>
    private static readonly string[] NoElevateArgs =
    {
        "--selftest", "--diag", "--render", "--render-diag",
        "--qbar", "--trace", "--svg2png", "--webdav-test",
        "--qbar-query", "--qbar-bench", "--qbar-command", "--index-status", "--settings-dump", "--holddrag-config", "--shell-probe",
        "--noelevate", "--elevated", "--updated",
        /* 取词助手本身就是被 runas 拉起来的提权进程；它再走一次提权逻辑只会自我复制。 */
        InputPlus.Core.Text.SelectionElevated.ServerFlag,
    };

    /// <summary>自检用：白名单快照。诊断开关每加一个都必须同步进来，否则命令行一跑就弹 UAC。</summary>
    internal static IReadOnlyList<string> NoElevateArgsForTest => NoElevateArgs;

    public static bool IsElevated
    {
        get
        {
            try
            {
                using var identity = WindowsIdentity.GetCurrent();
                var principal = new WindowsPrincipal(identity);
                return principal.IsInRole(WindowsBuiltInRole.Administrator);
            }
            catch
            {
                return false;
            }
        }
    }

    /// <summary>返回 true 表示已经拉起了提权实例，当前进程应当退出。</summary>
    public static bool TryRelaunchElevated(string[] args)
    {
        if (IsElevated) return false;

        /* 上一轮明确请求过"以普通权限重启"：这一次就老实按普通权限跑。
         * 标记是一次性的，读一次就删（见 RequestMediumRestartOnce）。 */
        if (ConsumeMediumRestartOnce())
        {
            CoreLog.Warn("按上一轮的请求以普通权限启动（这次不主动提权）");
            return false;
        }
        /* 两条豁免：
         *   ① NoElevateArgs —— 显式白名单（历史清单，读起来最直观）；
         *   ② CliFlags.IsDiagnostic —— 诊断开关的**唯一真源**。以前只查白名单，
         *      新增开关忘了同步就会在"默认管理员启动"下先弹一次 UAC 再跑自检，
         *      命令行流程当场卡住。现在按类别兜底，新开关自动豁免。 */
        if (CliFlags.IsDiagnostic(args)) return false;
        if (args.Any(a => NoElevateArgs.Contains(a, StringComparer.OrdinalIgnoreCase)))
            return false;

        return RelaunchElevated(args, out _);
    }

    /* ── 「下次启动请以普通权限跑」的一次性标记（v1.7.23）────────────────────
     *
     * 为什么不靠 CLI 参数：真正的降权只能借普通权限的 explorer 去拉起，而
     * explorer.exe **不转发参数** —— 多给一个 `--noelevate` 会被它当成第二个
     * 路径去打开，解析不出来就弹「文档」文件夹，目标程序根本没起来。
     * 2026-11-29 现场就是这样：钩子自愈触发"以普通权限重启" → 文档窗口开了、
     * 程序没了、用户一脸问号。
     *
     * 现在改成"落地一个标记 + 一次干净的 explorer 启动"：新进程启动时读到标记
     * 就跳过提权，然后把标记删掉。2 分钟内有效，防止手滑留下的旧标记一直生效。
     */
    internal const string MediumRestartMarkerName = "restart-medium.once";

    /// <summary>标记文件路径（放在数据目录，跟设置一起走）。</summary>
    public static string MediumRestartMarkerPath =>
        System.IO.Path.Combine(AppPaths.DataDir, MediumRestartMarkerName);

    /// <summary>请求"下一次启动以普通权限运行"（在拉起新进程之前调用）。</summary>
    public static void RequestMediumRestartOnce()
    {
        try
        {
            System.IO.Directory.CreateDirectory(AppPaths.DataDir);
            System.IO.File.WriteAllText(MediumRestartMarkerPath, DateTime.Now.ToString("O"));
        }
        catch (Exception ex) { CoreLog.Swallow(ex, "写普通权限重启标记"); }
    }

    /// <summary>撤销请求（新进程没拉起来时必须撤）：否则下次启动会莫名其妙不提权。</summary>
    public static void CancelMediumRestartOnce()
    {
        try { System.IO.File.Delete(MediumRestartMarkerPath); } catch { }
    }

    /// <summary>读并消费标记：true = 这一次启动按普通权限跑。</summary>
    public static bool ConsumeMediumRestartOnce()
    {
        try
        {
            string path = MediumRestartMarkerPath;
            if (!System.IO.File.Exists(path)) return false;
            TimeSpan age = DateTime.Now - System.IO.File.GetLastWriteTime(path);
            System.IO.File.Delete(path);
            return age < TimeSpan.FromMinutes(2);
        }
        catch { return false; }
    }

    /// <summary>
    /// 主动请求提权重启（用户在设置里点"以管理员身份重启"时用）。
    /// </summary>
    /// <returns>true = 已拉起新实例，调用方应当退出当前进程。</returns>
    public static bool RelaunchElevated(string[] args, out string? error)
    {
        error = null;
        if (IsElevated)
        {
            error = "当前已经是管理员权限";
            return false;
        }

        string? exe = Environment.ProcessPath;
        if (string.IsNullOrEmpty(exe))
        {
            error = "取不到程序路径";
            return false;
        }

        try
        {
            /* 走统一入口：runas 只换令牌，不换子进程的"家"。
             * 重启的是我们自己，工作目录必须是 exe 所在目录 ——
             * 否则新实例的当前目录还停在上一个实例的目录上，配置/日志会跟着漂。 */
            var psi = ExternalLaunch.ForTarget(exe, runAs: true);
            // 把原有参数带过去，但去掉 --elevated / --noelevate 避免冲突
            foreach (var a in args)
            {
                if (a.Equals(ElevatedFlag, StringComparison.OrdinalIgnoreCase)) continue;
                if (a.Equals("--noelevate", StringComparison.OrdinalIgnoreCase)) continue;
                psi.ArgumentList.Add(a);
            }
            psi.ArgumentList.Add(ElevatedFlag);
            Process.Start(psi);
            return true;
        }
        catch (Exception ex)
        {
            error = ex.Message;
            CoreLog.Warn("提权失败：" + ex.Message);
            return false;
        }
    }

    /// <summary>说明当前权限状态下哪些功能受限（给界面显示用）。</summary>
    public static string PermissionSummary() => IsElevated
        /* 两段各自走一次翻译再用 Loc.Cat 拼：语言包是按"一句一条"组织的，
         * 直接写成相邻字面量拼接的话，编译器会把两段合成一条**新**字符串，
         * 那条字符串在语言包里根本不存在 → 英文界面会原样显示中文。
         * 而用 `+` 拼两句译文又会缺空格（`recommended.Hotkeys`），所以走 Loc.Cat。 */
        ? Localization.Loc.Cat(
            Localization.Loc.T("管理员权限：可以操作管理员程序的窗口，键盘钩子能收到所有普通窗口的输入。"),
            Localization.Loc.T("但锁屏状态下快捷键无法使用 —— 那是 Windows 的安全桌面限制，管理员权限也绕不过。"))
        : Localization.Loc.Cat(
            Localization.Loc.T("普通权限：对着「以管理员身份运行」的程序按快捷键不会有反应，建议以管理员身份运行。"),
            Localization.Loc.T("另外锁屏状态下快捷键同样无法使用（Windows 安全限制）。"));
}