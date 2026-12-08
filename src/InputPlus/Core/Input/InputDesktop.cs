using System;
using System.Threading;

namespace InputPlus.Core.Input;

/// <summary>
/// 「我们现在是不是站在**输入桌面**上」—— 也就是"用户此刻能不能真的操作这台机器"。
///
/// ## 为什么需要它
///
/// 2026-12-08 08:34:45 开机自启现场（计划任务在登录时拉起，比用户解锁早了整整一分钟）：
///
///   · 08:34:55 指针被判在 (0,0) —— 左上热角 → 执行「上一个应用」；
///   · 同一毫秒 `SendInput` 连续失败 3 次（错误 5），08:35:48 又失败 5 次；
///   · 注入熔断按**批次**计打击：15s → 30s → 60s → 120s → 240s → 300s；
///   · 08:35:49 解锁（SessionUnlock），熔断却还在跑，直到 08:40:48 才到点；
///   · 08:40:49 平滑滚动"首次接管滚轮" —— 也就是说解锁之后**五分钟**，
///     手势与平滑滚动全线不接管，用户看到的就是"开机自启之后功能失效，退出重开就好"。
///
/// 而错误 5 在这里根本**不是** UIPI：锁屏 / 登录界面 / UAC 安全桌面期间，
/// 我们这张桌面不是输入桌面，`SendInput` 必然被拒。这种失败不代表"这台机器注不了入"，
/// 没有任何理由拿它去加长熔断。
///
/// 判据用 <c>OpenInputDesktop</c>：在正常桌面下它总能拿到句柄；
/// 一旦切到 Winlogon（锁屏 / 登录 / UAC）就以 ACCESS_DENIED 失败。
/// 这是系统给的唯一可靠信号 —— 拿 `GetCursorPos` / `GetForegroundWindow` 判都会被
/// 骗（前者在锁屏时回落成 (0,0)，后者是 null 或残留值）。
///
/// 探一次要开/关一个内核句柄，而调用方（60ms 的热角兜底采样）频率很高，
/// 所以结果缓存 <see cref="CacheMs"/>：锁屏状态的变化在几十毫秒内被看到就够了。
/// </summary>
internal static class InputDesktop
{
    /// <summary>探测结果的有效期（毫秒）。</summary>
    private const int CacheMs = 400;

    /// <summary>只申请"读对象"这一项权限：够判断能不能打开，也最不容易被权限拒绝。</summary>
    private const uint DesktopReadObjects = 0x0001;

    private static long _expireAtMs;
    private static bool _available = true;

    /// <summary>
    /// 此刻我们是不是在输入桌面上（false = 锁屏 / 登录界面 / UAC 安全桌面）。
    ///
    /// 判不出来时按 **true** 返回：宁可让功能照常跑（真锁屏时下游的注入本来就会失败），
    /// 也不能因为一次探测异常把整套鼠标功能永久关掉。
    /// </summary>
    public static bool IsAvailable
    {
        get
        {
            if (Environment.TickCount64 < Interlocked.Read(ref _expireAtMs)) return _available;
            return Probe();
        }
    }

    /// <summary>丢掉缓存，下一次问就是真的问一遍（解锁 / 唤醒 / 会话切换时调用）。</summary>
    public static void Invalidate() => Interlocked.Exchange(ref _expireAtMs, 0);

    /// <summary>仅供自检：不碰系统，直接给一个结论。</summary>
    internal static void OverrideForTest(bool available)
    {
        _available = available;
        Interlocked.Exchange(ref _expireAtMs, Environment.TickCount64 + CacheMs);
    }

    private static bool Probe()
    {
        bool available;
        IntPtr handle = IntPtr.Zero;
        try
        {
            handle = Interop.NativeMethods.OpenInputDesktop(0, false, DesktopReadObjects);
            available = handle != IntPtr.Zero;
        }
        catch (Exception ex)
        {
            /* 探测本身失败（P/Invoke 缺失之类）不能当成"锁屏" —— 那会把功能关掉。 */
            CoreLog.Swallow(ex, "探测输入桌面");
            available = true;
        }
        finally
        {
            if (handle != IntPtr.Zero)
            {
                try { Interop.NativeMethods.CloseDesktop(handle); } catch { }
            }
        }

        _available = available;
        Interlocked.Exchange(ref _expireAtMs, Environment.TickCount64 + CacheMs);
        return available;
    }
}
