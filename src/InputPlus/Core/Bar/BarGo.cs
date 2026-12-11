using System;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;

namespace InputPlus.Core.Bar;

/// <summary>
/// 智能直达（P0-4）的<b>执行</b>那一半：把一个 <c>goto</c> 格子变成"真的去那个地方"。
///
/// <h3>三类目标的语义</h3>
/// <list type="bullet">
///   <item><c>app</c> —— 启动一个 exe（<c>UseShellExecute=true</c>，让 shell 处理 UAC/工作目录/参数）；</item>
///   <item><c>url</c> —— 交给默认浏览器，<b>复用 <see cref="BarExecutor.OpenUrl"/></b>，不另写一份；</item>
///   <item><c>file</c> —— 文件或文件夹，同样 <c>UseShellExecute=true</c>（shell 用默认程序打开，.lnk 也能吃）。</item>
/// </list>
///
/// <h3>为什么"目标不存在"必须返回 false 并给出一句话</h3>
/// 这一类的载荷是用户自己填的路径，最常见的失效不是崩溃而是"路径没了"（U 盘拔了、
/// 程序卸载了、快捷方式指向的东西被删了）。如果只是什么都不做，用户看到的是
/// "点了没反应"，而这恰恰是最难自查的一种失效 —— 他会怀疑横条坏了。
///
/// <h3>探测口径与 <see cref="GoEntry.Probe"/> 一致</h3>
/// 只有<b>全路径</b>才做存在性判断（<see cref="Path.IsPathRooted"/>）：
/// 像 <c>chrome.exe</c> 这种裸名字是靠 <c>PATH</c> 找的，在这里判"不存在"会误杀；
/// 那种情况交给启动失败兜底（会带回 <c>Win32Exception.NativeErrorCode</c>）。
///
/// 探测只用于<b>这一瞬间</b>的判断，绝不写回 <see cref="GoEntry.Probe"/>：
/// 那个字段是设置页的观测结论，两者混在一起会出现"执行一次就把 missing 改回来了"。
/// </summary>
internal static class BarGo
{
    /// <summary>
    /// 真正启动进程的那一下。
    ///
    /// 做成可替换委托的理由与 <see cref="HotkeyActions.LockScreen"/> 一样：
    /// 自检不能真的去启动用户的程序（会弹窗、会抢前台、会留在后台）。
    /// 用例把它换成记数替身，于是"探测通过之后确实调了启动、参数对不对"可验证，
    /// 而机器上什么都不会被拉起来。
    /// </summary>
    /// <param name="psi">已经填好的启动参数（<c>UseShellExecute = true</c>）。</param>
    /// <param name="error">失败时给用户看的一句话；成功时为空串。</param>
    internal delegate bool Launcher(ProcessStartInfo psi, out string error);

    internal static Launcher Launch { get; set; } = DefaultLaunch;

    /// <summary>
    /// 打开网址的那一下。默认就是 <see cref="BarExecutor.OpenUrl"/> ——
    /// 那边踩过的 <c>UseShellExecute</c> 坑（false 会把网址当 exe 启动）复制一份就会再踩一次。
    /// 可替换只为自检：用例不该真的弹出一个浏览器窗口。
    /// </summary>
    internal static Func<string, bool> Open { get; set; } = BarExecutor.OpenUrl;

    /// <summary>
    /// 执行一次。返回 true 表示"确实发出去了"（进程已启动 / 浏览器已接管）。
    /// 失败时 <paramref name="reason"/> 一定非空，而且是一句**给用户看**的话。
    /// </summary>
    internal static bool TryRun(BarEngineItem? item, out string reason)
    {
        reason = "";

        if (item == null)
        {
            reason = "没有条目";
            return false;
        }

        GoEntry? go = item.Go;
        if (go == null)
        {
            /* 走到这里说明某条 <c>goto</c> 条目没有带载荷 —— 数据层不该发生
             * （<see cref="BarEntries.ResolveOne"/> 从 <see cref="BarSettings.GoEntries"/> 合成），
             * 但"点了没反应"绝不能是答案。 */
            reason = "这一格没有直达目标";
            return false;
        }

        string type = GoEntry.NormalizeType(go.Type);
        string target = (go.Target ?? "").Trim();
        string name = DisplayName(item, go);

        if (target.Length == 0)
        {
            reason = $"「{name}」还没填目标";
            return false;
        }

        if (type == "url")
        {
            /* 网址不判"存在"（那要发网络请求，不该在点击路径上做），只判"像个绝对地址"。
             * 少一个 http:// 是最常见的手填错误，直接说清楚比抛 Win32Exception 好读。 */
            if (!LooksLikeUrl(target))
            {
                reason = $"「{name}」的目标不是一个完整网址：{target}（要 http:// 或 https:// 开头）";
                return false;
            }

            if (Open(target)) return true;
            reason = $"打不开这个网址：{target}";
            return false;
        }

        /* app / file：只有全路径才判存在性。裸名字（chrome.exe）靠 PATH 找，
         * 在这里判"不存在"就是误杀 —— 见类注释。 */
        if (Path.IsPathRooted(target) && !TargetExists(type, target))
        {
            reason = $"目标不存在：{target}";
            return false;
        }

        var psi = new ProcessStartInfo(target) { UseShellExecute = true };

        if (Launch(psi, out string error)) return true;

        reason = error.Length > 0 ? error : $"启动失败：{target}";
        return false;
    }

    /// <summary>给人看的名字：条目名 → 直达条目名 → 目标推断名 → 目标原文。</summary>
    private static string DisplayName(BarEngineItem item, GoEntry go)
    {
        if (!string.IsNullOrWhiteSpace(item.Name)) return item.Name;
        if (!string.IsNullOrWhiteSpace(go.Name)) return go.Name;
        string fallback = GoEntry.FallbackName(go.Type, go.Target);
        return fallback.Length > 0 ? fallback : (go.Target ?? "");
    }

    /// <summary>像一个绝对网址：有 scheme、有主机或路径。<c>www.bing.com</c> 不算（缺 scheme）。</summary>
    /// <remarks>
    /// <c>internal</c> 而不是 <c>private</c>：编辑器（<c>GoEntryEditorWindow</c>）保存前
    /// 要用**同一把尺子**判一遍。界面放行、执行时才说"不是网址"，等于让用户点一次才知道填错了。
    /// </remarks>
    internal static bool LooksLikeUrl(string target)
    {
        if (target.IndexOf("://", StringComparison.Ordinal) <= 0) return false;
        return Uri.TryCreate(target, UriKind.Absolute, out Uri? uri)
               && (uri.Scheme is "http" or "https" or "file" or "ftp")
               && (uri.Host.Length > 0 || uri.IsFile);
    }

    /// <summary>
    /// <c>file</c> 允许目录（<see cref="GoEntry.Target"/> 的注释明写"文件或文件夹"），
    /// 所以这里比 <c>app</c> 多判一次 <see cref="Directory.Exists"/>。
    /// </summary>
    /// <remarks><c>internal</c> 的理由同 <see cref="LooksLikeUrl"/>：编辑器复用同一个判据。</remarks>
    internal static bool TargetExists(string type, string target)
    {
        try
        {
            if (File.Exists(target)) return true;
            return string.Equals(type, "file", StringComparison.Ordinal) && Directory.Exists(target);
        }
        catch (Exception ex)
        {
            /* 非法路径字符之类：**当作不存在**并让调用方给出"目标不存在"。
             * 这里吞掉异常是有意的 —— 点击路径不该因为一个手填的怪字符串崩掉。 */
            CoreLog.Swallow(ex, "判断直达目标是否存在 " + target);
            return false;
        }
    }

    /// <summary>
    /// 探一次，返回能写进 <see cref="GoEntry.Probe"/> 的结论（<c>ok</c> / <c>missing</c> / <c>""</c>）。
    ///
    /// <para>
    /// 为什么这件事在 <see cref="BarGo"/> 里而不是编辑器里：<see cref="GoEntry.Probe"/> 是
    /// "设置页的观测"，但观测口径必须与执行判据一致，否则会出现"这里说能找到、点下去说
    /// 目标不存在"这种自相矛盾的界面。两套判据 = 两个真值，所以只留这一份。
    /// </para>
    ///
    /// <para>
    /// 三种"不下结论"的情形都返回空串（= 没探过）：
    /// 目标为空 / 网址（要发网络请求才知道在不在，不该在这里做）/ 全路径以外的程序名
    /// （靠 PATH 找，判"不存在"会误杀）。
    /// </para>
    /// </summary>
    internal static string ProbeOf(string? type, string? target)
    {
        string t = (target ?? "").Trim();
        if (t.Length == 0) return "";

        string ty = GoEntry.NormalizeType(type);

        /* 网址只判"写法成不成立"：这不是"存在性"，但它是执行时唯一会拦下来的原因，
         * 提示成"找不到"会和真实的失效路径混淆，所以这里只对**写得不对**给 missing。 */
        if (ty == "url") return LooksLikeUrl(t) ? "" : "missing";

        if (!Path.IsPathRooted(t)) return "";   // 裸名字：观测不了，别报一个假的 missing

        return TargetExists(ty, t) ? "ok" : "missing";
    }

    /// <summary>
    /// 默认启动实现。
    ///
    /// <c>Win32Exception.NativeErrorCode</c> 必须带出来：2 = 找不到文件、5 = 拒绝访问、
    /// 740 = 需要提升权限。用户看到的得是"为什么打不开"，而不是"点了没反应"。
    /// </summary>
    private static bool DefaultLaunch(ProcessStartInfo psi, out string error)
    {
        error = "";
        try
        {
            Process.Start(psi);
            return true;
        }
        catch (Win32Exception ex)
        {
            error = $"启动失败：{ex.Message}（错误 {ex.NativeErrorCode}）";
            CoreLog.Warn($"[横条] 直达启动失败 {psi.FileName}：{error}");
            return false;
        }
        catch (Exception ex)
        {
            /* 权限、被组策略拦、参数被 shell 拒…… 都不是 Win32Exception 就是别的，
             * 一律收成一句话：点击路径不许把异常抛回给横条。 */
            error = $"启动失败：{ex.Message}";
            CoreLog.Warn($"[横条] 直达启动失败 {psi.FileName}：{ex.Message}");
            return false;
        }
    }
}
