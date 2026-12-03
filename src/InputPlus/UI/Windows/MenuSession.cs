using System;
using System.Threading;

namespace InputPlus.UI.Windows;

/// <summary>
/// 附加菜单**卡片的屏幕矩形快照**（物理像素）。
///
/// 为什么要有它：钩子线程要回答"这一下点在菜单里还是外面"，但它绝不能碰 WPF
/// （跨线程访问 UI 对象会抛，或者更糟——把钩子回调拖慢到被系统摘掉）。
/// 所以界面线程在每个布局拍点算好一组矩形，换引用发布；钩子线程只读这一份不可变快照。
/// 换引用是原子的，读到的永远是"完整的一版"，不会读到一半新一半旧。
/// </summary>
internal sealed class MenuHitSnapshot
{
    /* 每张卡片 4 个数：left, top, right, bottom（屏幕物理像素）。 */
    private readonly double[] _rects;

    public MenuHitSnapshot(double[] rects)
    {
        _rects = rects ?? Array.Empty<double>();
    }

    /// <summary>至少有一张卡片量到了尺寸。</summary>
    public bool HasGeometry => _rects.Length >= 4;

    /// <summary>这个屏幕点（物理像素）是不是落在某张卡片上。</summary>
    public bool Hit(double x, double y)
    {
        double[] r = _rects;
        for (int i = 0; i + 3 < r.Length; i += 4)
        {
            if (x >= r[i] && x <= r[i + 2] && y >= r[i + 1] && y <= r[i + 3]) return true;
        }
        return false;
    }
}

/// <summary>
/// 附加菜单会话的**无锁开关 + 几何快照**。
///
/// 谁读它：低级鼠标钩子回调（钩子线程），用来决定"这一下归菜单还是归底下那个程序"。
/// 谁写它：菜单窗口（界面线程）。
///
/// 规矩只有一条：这里**不许出现 WPF 类型、锁、IO**。钩子回调里多花一百微秒，
/// 整台机器的鼠标就跟着抖一下；超过 LowLevelHooksTimeout 还会被系统直接把钩子摘掉
/// （2026-12-01 09:33:20 现场就发生过一次）。
/// </summary>
internal static class MenuSession
{
    private static volatile MenuHitSnapshot? _snapshot;
    private static int _open;
    private static int _generation;

    /// <summary>界面线程 1.5 秒没响应（监视线程置位）。监视线程当前默认不启动，留作扩展点。</summary>
    public static volatile bool UiStuck;

    /// <summary>会话是否还开着（钩子线程每一拍都问一次）。</summary>
    public static bool IsOpen => Volatile.Read(ref _open) != 0;

    /// <summary>
    /// 开一次会话，返回**这一份的代号**（v1.7.55）。
    ///
    /// 为什么要代号：窗口关得晚一点时，旧窗口的 <c>Closed</c> 会把**新开的**会话一起关掉。
    /// 现场就是"菜单还在、点外面却不收"——闸门读到 IsOpen=false 直接放行，
    /// 之后所有点击都掉进手势/补发那条路。谁开的会话谁才能关它。
    /// </summary>
    public static int Open()
    {
        int gen = Interlocked.Increment(ref _generation);
        _snapshot = null;
        Volatile.Write(ref _open, 1);
        return gen;
    }

    /// <summary>发布一版新的卡片矩形。会话已经关了就当没发生。</summary>
    public static void Publish(MenuHitSnapshot snapshot)
    {
        if (Volatile.Read(ref _open) != 0) _snapshot = snapshot;
    }

    /// <summary>
    /// 收会话：只有**自己那一份**才收得掉。
    ///
    /// ★ 2026-12-03：`generation == 0` 不再解释成"强制收"。
    ///
    /// 现场：菜单窗口如果在拿到代号**之前**就走完关闭流程（构造里抛异常、Show 之前被收），
    /// `SessionGeneration` 还是默认 0；那一句 `Close(0)` 会把**下一份**刚开好的会话一起收掉。
    /// 会话一关，钩子就不再对菜单 fail-open，鼠标事件掉进手势/层逻辑被吞 ——
    /// 用户看到的是"菜单还在屏上，但星标点不动、整个鼠标像死了"。
    /// 强制收现在只能走无参的 <see cref="Close()"/>，语义显式，不会再被 0 误触发。
    /// </summary>
    public static void Close(int generation)
    {
        /* 0 = 强制收（历史约定，ProcessExit / 自检直接用）。
         * 窗口自己的关闭路径**必须**传真实代号：见 GestureMenuWindow.SafeClose 里对
         * 「代号还是 0」的处理 —— 那种窗口根本没拿到会话，不该去关别人的。 */
        if (generation != 0 && Volatile.Read(ref _generation) != generation) return;
        Volatile.Write(ref _open, 0);
        _snapshot = null;
    }

    /// <summary>强制收（不管是谁开的）。</summary>
    public static void Close() => Close(0);

    /// <summary>这个屏幕点（物理像素）在不在卡片上。</summary>
    public static bool Hit(double x, double y)
    {
        MenuHitSnapshot? s = _snapshot;
        return s != null && s.Hit(x, y);
    }

    /// <summary>当前几何是不是已经量到过（没量到就当"不在卡片上"，宁可放行）。</summary>
    public static bool HasGeometry
    {
        get
        {
            MenuHitSnapshot? s = _snapshot;
            return s != null && s.HasGeometry;
        }
    }
}
