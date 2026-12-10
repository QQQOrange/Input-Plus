using System.Runtime.InteropServices;

using static InputPlus.Core.Interop.NativeMethods;
namespace InputPlus.Core.Text;

/// <summary>
/// 用**窗口消息**请目标窗口把选区复制到剪贴板（WM_COPY）。
///
/// 存在的理由：以管理员身份运行时，`SendInput` 往非管理员进程投递按键
/// 会被 **UIPI 拦掉** —— 现象就是"管理员模式下取词全都不工作"。
/// 窗口消息走的是另一条路（直接进目标窗口的消息队列），UIPI 拦不住
/// 同权限或低权限窗口的**消息投递**。
///
/// 另外对做过反自动化处理的程序也有效：它们会忽略带 LLKHF_INJECTED
/// 标记的合成按键，但拦不住 WM_COPY。
///
/// ## 两条路，别混用
///
/// · <see cref="PostCopyToFocus"/>：**异步**（PostMessage），投出去就算完。
///   用于「选中文字直接搜索」那条链路 —— 它后面还会等自己的取词超时，
///   不需要知道窗口有没有处理完。
/// · <see cref="SendCopySync"/>：**同步**（SendMessageTimeout），等窗口处理完
///   或者超时才返回。用于主动取词：那条链路要靠"返回之后立刻看剪贴板序号"
///   来判定这次复制成没成，异步版本只能靠猜延时。
/// </summary>
public static class WindowMessageCopier
{
    private const uint WM_COPY = 0x0301;

    /* 这里用的是 NativeMethods 里那份 GUITHREADINFO（cbSize 必须与**调用方**那个
     * DllImport 期望的结构一致 —— 自己再声明一份一定会撞"参数类型不匹配"，
     * 这个文件里原先那份本地结构就是这么被废掉的）。 */

    /// <summary>
    /// 拿一串"可能持有选区"的窗口：焦点窗口、有光标的窗口、活动窗口、前台窗口。
    ///
    /// 为什么是一串候选：真正"有选区"的控件未必是焦点窗口 ——
    /// 浏览器里选区归渲染进程的子窗口，Qt 应用内容在自己的子窗口里。
    /// 全都投一遍命中率最高；WM_COPY 投到没有选区的窗口上是空操作，不会有副作用。
    /// </summary>
    private static List<IntPtr> CollectTargets()
    {
        var targets = new List<IntPtr>();
        try
        {
            IntPtr fg = GetForegroundWindow();
            if (fg != IntPtr.Zero)
            {
                uint tid = GetWindowThreadProcessId(fg, out _);
                if (tid != 0)
                {
                    var gti = new GUITHREADINFO { cbSize = Marshal.SizeOf<GUITHREADINFO>() };                    if (GetGUIThreadInfo(tid, ref gti))
                    {
                        foreach (var h in new[] { gti.hwndFocus, gti.hwndCaret, gti.hwndActive })
                            if (h != IntPtr.Zero && !targets.Contains(h)) targets.Add(h);
                    }
                }
                if (!targets.Contains(fg)) targets.Add(fg);
            }
        }
        catch { }   /* 预期内：探测/重试型，失败即视为无结果 */

        return targets;
    }

    /// <summary>自检用：让 <see cref="SendCopySync"/> 假装往 N 个窗口投过消息。</summary>
    internal static Func<int>? SendCopySyncForTest { get; set; }

    /// <summary>
    /// 往几个候选窗口**异步**投 WM_COPY。返回"至少投出去一条"。
    /// </summary>
    public static bool PostCopyToFocus()
    {
        bool any = false;
        foreach (var h in CollectTargets())
        {
            try
            {
                if (PostMessage(h, WM_COPY, IntPtr.Zero, IntPtr.Zero)) any = true;
            }
            catch { }   /* 预期内：探测/重试型，失败即视为无结果 */
        }
        return any;
    }

    /// <summary>
    /// 往几个候选窗口**同步**投 WM_COPY（<c>SendMessageTimeout</c>，每个窗口最多等
    /// <paramref name="timeoutMs"/>）。返回"投出去几个窗口"。
    ///
    /// 为什么用 <c>SMTO_ABORTIFHUNG</c>：目标窗口卡死时（浏览器渲染进程忙、
    /// IDE 索引中）SendMessage 会**永久阻塞**我们的取词线程。
    /// 200ms 足够正常窗口处理完一条 WM_COPY，卡死的那些直接放弃。
    ///
    /// 为什么不等每条返回就返回：这里只负责"把请求送进去"，
    /// 判定成没成由调用方看剪贴板序号（见 <see cref="SelectionCapture"/>）。
    /// </summary>
    internal static int SendCopySync(int timeoutMs = 200)
    {
        /* 自检用：真投会把消息送进用户**当前前台窗口**（跑自检的人可能正在打字），
         * 所以给一条"假装投了 N 个窗口"的缝。传 null 时走真投。 */
        if (SendCopySyncForTest is { } fake) return fake();

        if (timeoutMs <= 0) timeoutMs = 200;

        int posted = 0;
        foreach (var h in CollectTargets())
        {
            try
            {
                /* 返回 0 通常是"The operation timed out"（窗口没在时限内处理）——
                 * 不算失败：消息可能已经到了队列里，只是对方还没处理完。
                 * 所以这里只数"投了几次"，不数"成功了几次"。 */
                SendMessageTimeoutW(h, WM_COPY, IntPtr.Zero, IntPtr.Zero,
                    SMTO_ABORTIFHUNG, (uint)timeoutMs, out _);
                posted++;
            }
            catch { }   /* 预期内：探测/重试型，失败即视为无结果 */
        }
        return posted;
    }
}
