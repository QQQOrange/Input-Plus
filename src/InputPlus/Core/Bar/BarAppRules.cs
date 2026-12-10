using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using InputPlus.Core.Interop;

namespace InputPlus.Core.Bar;

/// <summary>
/// 「按应用绑定」的取值链：前台 exe → 命中哪条规则 → 这一屏该摆哪些引擎。
///
/// 全部是**纯函数 + 一次 Win32 查询**，没有窗口、没有事件循环，所以自检能直接验：
/// 命中 / 未命中 / 停用 / 大小写 / 拿不到前台进程 —— 五条都能离线跑。
/// 真正的"弹之前查一次"在 <see cref="BarService.DoShow"/> 里，只调一次
/// <see cref="ItemsFor"/> —— 查早了（渲染时查）用户切了窗口横条内容不会跟着变，反而更迷惑。
/// </summary>
internal static class BarAppRules
{
    /// <summary>
    /// 把用户手填/别处拿来的字符串规整成"小写 exe 名"。
    ///
    /// 去路径、去引号、补 <c>.exe</c>、转小写：用户可能填
    /// <c>C:\...\chrome.exe</c>、<c>"chrome.exe"</c>、<c>Chrome</c> —— 三种都得认。
    /// </summary>
    internal static string NormalizeApp(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return "";

        string s = raw.Trim().Trim('"');

        /* 通配模式**不能**走"只取文件名"那一步：`*chrome*` 里没有分隔符还好，
         * 但 `C:\*\far.exe` 这种写法会把前半段整个吃掉，用户看不出为什么匹配不到。
         * 带 * 的就整串原样保留，只做小写化。 */
        bool wildcard = s.IndexOf('*') >= 0;

        if (!wildcard)
        {
            try
            {
                /* 只取文件名：路径分隔符两种都认（用户可能从任务管理器粘过来）。 */
                int cut = s.LastIndexOfAny(new[] { '\\', '/' });
                if (cut >= 0 && cut + 1 < s.Length) s = s[(cut + 1)..];
            }
            catch { /* 极端输入（全是分隔符）时保持原样 */ }
        }

        if (s.Length == 0) return "";

        /* 通配模式也补 .exe —— **但只在它没有 * 的时候**：
         * `*chrome*` 补成 `*chrome*.exe` 就再也匹配不上 `chrome.exe` 了
         * （* 会先吃掉 `chrome`，剩下的 `.exe` 又要求原串以 `.exe` 结尾，
         * 而 `chrome.exe` 确实以它结尾……看似能中，但 `*chrome` 这种写法人本意是
         * "以 chrome 结尾"，补上之后语义就变了）。所以规则很简单：
         * 带 * 就一点都不动，用户写什么就是什么。 */
        if (!wildcard && !s.EndsWith(".exe", StringComparison.OrdinalIgnoreCase)) s += ".exe";
        return s.ToLowerInvariant();
    }

    /// <summary>
    /// 当前前台窗口属于哪个 exe（**小写文件名**，例如 <c>chrome.exe</c>）。
    ///
    /// 拿不到就返回**空串**，绝不抛：
    ///   · <c>SystemSettings.exe</c>、反作弊、UWP 壳（ApplicationFrameHost）这些
    ///     进程常常拒绝 <c>Process.GetProcessById</c>（Win32Exception：拒绝访问）；
    ///   · 会话切换/锁屏那一瞬前台句柄可能是 0。
    /// 抛出去等于"横条在这些窗口上永远不弹"，而且用户完全看不出原因 ——
    /// 所以这里一律吞掉，返回空串，调用方退回默认列表。
    /// </summary>
    internal static string CurrentAppName()
    {
        try
        {
            IntPtr hwnd = NativeMethods.GetForegroundWindow();
            if (hwnd == IntPtr.Zero) return "";

            NativeMethods.GetWindowThreadProcessId(hwnd, out uint pid);
            if (pid == 0) return "";

            using Process p = Process.GetProcessById((int)pid);
            string name = p.ProcessName;
            if (string.IsNullOrWhiteSpace(name)) return "";

            /* ProcessName 不带 .exe（chrome），补上再规整。 */
            return NormalizeApp(name);
        }
        catch (Exception ex)
        {
            /* 这个函数每次弹横条都会被调一次，失败也常是"那个进程不让查"这种常态 ——
             * 不能每次刷一行日志。第一次记一条就够排查了（用户报"某窗口不弹"时正要看它）。 */
            if (!_warnedAppName)
            {
                _warnedAppName = true;
                CoreLog.Info("取前台应用名失败（按应用绑定退回默认列表）：" + ex.GetType().Name + " / " + ex.Message);
            }
            return "";
        }
    }

    /// <summary>"取前台应用名失败"是不是已经记过一次了（避免每个窗口刷一行）。</summary>
    private static bool _warnedAppName;

    /// <summary>
    /// 找出匹配 <paramref name="app"/> 的那条规则。<paramref name="app"/> 先规整，
    /// 规则里的 <see cref="BarAppRule.App"/> 也按规整后的形式比 —— 这样手改
    /// settings.json 写成 <c>Chrome.exe</c> 也照样命中。
    /// </summary>
    internal static BarAppRule? Match(IReadOnlyList<BarAppRule>? rules, string? app)
    {
        string want = NormalizeApp(app);
        if (want.Length == 0 || rules == null) return null;

        /* 命中与优先级全交给 AppPattern（精确 > 通配 > 字面更长 > 先配的优先），
         * 与网格页共用同一套 —— 两边对"哪条规则算命中"的回答必须一致。 */
        return AppPattern.Choose(rules, rule => NormalizeApp(rule.App), want);
    }

    /// <summary>
    /// 这一屏该摆哪些引擎名。
    ///
    /// 取值链（顺序不能变）：
    ///   ① 命中规则且 <see cref="BarAppRule.Disabled"/> → <paramref name="suppressed"/> = true，
    ///      返回空列表（**这一条应用里干脆不弹**，不是"弹个空板子"）；
    ///   ② 命中规则 → 用规则的 <see cref="BarAppRule.Items"/>；
    ///   ③ 未命中（或前台名拿不到）→ 用 <see cref="BarSettings.Items"/>。
    /// </summary>
    internal static IReadOnlyList<string> ItemsFor(BarSettings bar, string? app, out bool suppressed)
    {
        suppressed = false;
        if (bar == null) return Array.Empty<string>();

        // ─ network: 前台名取不到时 CurrentAppName 返回空串，Match 直接返回 null → 走默认。
        BarAppRule? rule = Match(bar.PerApp, app);
        if (rule == null) return bar.Items ?? new List<string>();

        if (rule.Disabled)
        {
            suppressed = true;
            return Array.Empty<string>();
        }

        return rule.Items ?? new List<string>();
    }

    /// <summary>
    /// 同上，但直接给出可执行的门面：调用方（自检/设置页预览）不用管 out 参数。
    /// <c>suppressed</c> 为 true 时返回空列表。
    /// </summary>
    internal static IReadOnlyList<string> ResolveNames(BarSettings bar, string? app)
        => ItemsFor(bar, app, out _);

    /// <summary>
    /// 兜底补 <c>.exe</c> 的那层判断，设置页"添加当前前台应用"用它把
    /// <c>chrome</c> 显示成 <c>chrome.exe</c>（用户填的是名字，看到的是文件名）。
    /// </summary>
    internal static string DisplayName(BarAppRule rule)
        => rule == null ? "" : Path.GetFileName(NormalizeApp(rule.App));
}
