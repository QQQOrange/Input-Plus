using System;
using System.Runtime.InteropServices;
using System.Windows.Interop;
using System.Windows.Threading;
using InputPlus.Core.Input;
using InputPlus.Core.Settings;

namespace InputPlus.Core.Bar;

/// <summary>
/// 「只认热键」（<see cref="BarSettings.TriggerMode"/> == <c>hotkey</c>）的注册器：
/// 一个零尺寸的 <c>HwndSource</c> 承载 <c>WM_HOTKEY</c>，按下去就喊一声"该弹横条了"。
///
/// <h3>为什么用 RegisterHotKey 而不是再装一颗键盘钩子</h3>
/// 钩子本程序已经有一条（<c>HotkeyEngine</c> 占着），再装一条等于两套判定；
/// 而 <c>RegisterHotKey</c> 不抢输入、不需要管理员权限，正好是"按一下就弹浮层"这种用法。
/// 本仓已有三处先例（文件对话框浮层、建议隐藏、手势总开关/中键菜单），这里照同一套写法。
///
/// <h3>为什么 hotkey 模式只注册、不参与鼠标判定</h3>
/// "只认热键"的字面意思就是**鼠标一律不弹**（<see cref="BarService.OnMouseSeen"/> 里
/// 那条 return 保留原样）。所以这一档的接线只有一处：注册成功之后按下去 → 取词 → 弹条。
///
/// <h3>失败必须让用户看见</h3>
/// <c>RegisterHotKey</c> 最常见的失败是 **1409（这个热键已被别的程序占用）** ——
/// 那台机器上 Ctrl+Alt+F 就被输入法占了。失败时只写日志的话，用户看到的是
/// "选了只认热键、按了没反应、日志也懒得看"。所以这里把原因留在
/// <see cref="LastError"/> 上，设置页两处（主窗口「划词搜索」页与「划词横条」页）
/// 都把它显示成红字。
/// </summary>
public sealed class BarHotkeyService : IDisposable
{
    private const int WmHotkey = 0x0312;

    /// <summary>按住不放不要重复投递：连按会把自己的焦点抢掉。</summary>
    private const uint ModNoRepeat = 0x4000;

    /// <summary>
    /// 热键消息 ID。**必须与仓里已用的几个都不同** —— 同一个线程里两条热键用同一个 ID，
    /// <c>WM_HOTKEY</c> 的 wParam 就分不清是谁的（两个窗口各收一条时更乱）。
    /// 已占：0x4644（文件对话框 'FD'）、0x4748（建议隐藏 'GH'）、0x4B47 / 0x4B48（手势）。
    /// 这里取 0x5342 = 'S''B'（selection bar）。
    /// </summary>
    private const int HotkeyId = 0x5342;

    private const int ErrorHotkeyAlreadyRegistered = 1409;

    private readonly Func<AppSettings> _settings;
    private readonly Action _trigger;
    private readonly Dispatcher _dispatcher;

    private HwndSource? _host;
    private bool _registered;
    private bool _disposed;

    /// <param name="settings">取最新配置（热键/触发方式随时可能被设置页改掉）。</param>
    /// <param name="trigger">真的按下去之后干什么（宿主接的是 <see cref="BarService.TriggerFromHotkey"/>）。</param>
    /// <param name="dispatcher">界面线程：<c>HwndSource</c> 必须在它上面建。</param>
    public BarHotkeyService(Func<AppSettings> settings, Action trigger, Dispatcher dispatcher)
    {
        _settings = settings ?? throw new ArgumentNullException(nameof(settings));
        _trigger = trigger ?? throw new ArgumentNullException(nameof(trigger));
        _dispatcher = dispatcher ?? throw new ArgumentNullException(nameof(dispatcher));
    }

    /// <summary>当前是否真的注册上了（false 时设置页要显示 <see cref="LastError"/>）。</summary>
    public bool Active => _registered;

    /// <summary>注册上的组合（规范化写法，如 <c>Ctrl+Alt+Q</c>）。空 = 没注册。</summary>
    public string RegisteredCombo { get; private set; } = "";

    /// <summary>最后一次注册失败的原因（"" = 没失败）。给设置页的红字用。</summary>
    public string LastError { get; private set; } = "";

    /// <summary>
    /// 按配置重新注册一次。<b>幂等</b>：先无条件注销，再按当前配置决定要不要注册。
    ///
    /// 设置页每改一次就调一次（<c>AppHost.SettingsChanged</c>），
    /// 所以"改热键"不需要用户重启程序。
    /// </summary>
    public void Apply()
    {
        if (_disposed) return;

        /* HwndSource 有线程亲和性：从钩子线程/后台线程调进来时统统排回界面线程。
         * 这里**不做**"已经在界面线程就直接跑"的分支，因为本方法的调用点全在界面线程上，
         * 多一条分支只是多一条不被测到的路径。 */
        if (!_dispatcher.CheckAccess())
        {
            _dispatcher.BeginInvoke(new Action(Apply), DispatcherPriority.Normal);
            return;
        }

        Unregister();

        BarSettings bar;
        try { bar = _settings().Bar; }
        catch (Exception ex)
        {
            CoreLog.Swallow(ex, "读取横条热键配置");
            return;
        }

        /* 只有"总开关开着 + 触发方式是热键"时才占着这个组合键。
         * 其它三档一律释放 —— 否则用户在别处想用同一个组合会莫名其妙被告知被占用。
         * 同时把 LastError 清掉：切走之后那句红字（"已被别的程序占用"）讲的已经不是
         * 当前配置了，留着会让人以为热键坏了。 */
        if (!bar.Enabled || !string.Equals(bar.TriggerMode, "hotkey", StringComparison.OrdinalIgnoreCase))
        {
            LastError = "";
            return;
        }

        /* **没变就别动**：设置页的每一颗滑块都会走到这里（AppHost.SettingsChanged），
         * 而"先注销再注册"会让这颗键有几十毫秒的空窗 —— 拖滑块时热键趁机失效，
         * 用户按下去没反应，日志里还看不出所以然。
         * 已经在用同一颗键就直接返回；注册失败过的不返回，那是"用户可能刚关掉那个
         * 占用它的程序"，下次保存时该重试一次。 */
        string desired = HotkeyCombo.Normalize(bar.Hotkey);
        if (desired.Length > 0 && _registered &&
            string.Equals(RegisteredCombo, desired, StringComparison.Ordinal))
        {
            return;
        }

        var parsed = HotkeyCombo.Parse(bar.Hotkey);
        if (parsed == null)
        {
            /* EnsureDefaults 已经把非法值回落过；走到这里说明是**代码里绕过 EnsureDefaults**
             * 直接改的配置（或以后有人把回落删了）。照样给一句能看懂的原因。 */
            LastError = $"热键「{bar.Hotkey}」解析不出来（要一个修饰键 + 一个主键）";
            CoreLog.Warn("[横条] " + LastError);
            return;
        }

        /* 自检/诊断模式一律不注册：那些环境没有真实桌面，
         * 注册了会和用户正在用的组合键抢（表现是"跑完自检，我的 Ctrl+Alt+Q 变哑了"）。 */
        if (InputSender.DryRun)
        {
            CoreLog.Info("[横条] 干跑环境：不注册全局热键");
            return;
        }

        _host ??= CreateHost();
        if (_host == null)
        {
            LastError = "创建热键消息窗失败（详情见日志）";
            return;
        }

        if (!RegisterHotKey(_host.Handle, HotkeyId, parsed.Value.Mods | ModNoRepeat,
                (uint)parsed.Value.Vk))
        {
            int code = Marshal.GetLastWin32Error();
            LastError = code == ErrorHotkeyAlreadyRegistered
                ? $"热键 {HotkeyCombo.Normalize(bar.Hotkey)} 已被别的程序占用（错误 1409），按下去不会有反应"
                : $"热键 {HotkeyCombo.Normalize(bar.Hotkey)} 注册失败（错误 {code}）";
            CoreLog.Warn("[横条] " + LastError);
            return;
        }

        _registered = true;
        RegisteredCombo = HotkeyCombo.Normalize(bar.Hotkey);
        LastError = "";
        CoreLog.Info($"[横条] 全局热键已注册：{RegisteredCombo}（只认热键，鼠标不会弹）");
    }

    /// <summary>停止服务：注销热键并关掉消息窗（退出/重载配置时）。</summary>
    public void Stop()
    {
        Unregister();
        try { _host?.Dispose(); } catch (Exception ex) { CoreLog.Swallow(ex, "关闭横条热键消息窗"); }
        _host = null;
        LastError = "";
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        Stop();
    }

    private void Unregister()
    {
        if (!_registered)
        {
            RegisteredCombo = "";
            return;
        }

        try
        {
            if (_host != null) UnregisterHotKey(_host.Handle, HotkeyId);
        }
        catch (Exception ex)
        {
            CoreLog.Swallow(ex, "注销横条热键");
        }
        _registered = false;
        RegisteredCombo = "";
    }

    /// <summary>
    /// 零尺寸消息窗（与文件对话框浮层同一个写法）。窗口不显示、不进任务栏，
    /// 存在的唯一目的是接收 <c>WM_HOTKEY</c>。
    /// </summary>
    private HwndSource? CreateHost()
    {
        try
        {
            var parameters = new HwndSourceParameters("InputPlusBarHotkey")
            {
                Width = 0,
                Height = 0,
                WindowStyle = 0,
            };
            var source = new HwndSource(parameters);
            source.AddHook(HotkeyWndProc);
            return source;
        }
        catch (Exception ex)
        {
            CoreLog.Swallow(ex, "创建横条热键消息窗");
            return null;
        }
    }

    private IntPtr HotkeyWndProc(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (msg != WmHotkey || wParam.ToInt32() != HotkeyId) return IntPtr.Zero;

        handled = true;
        try
        {
            CoreLog.Info($"[横条] 热键 {RegisteredCombo} 触发：开始取词");
            _trigger();
        }
        catch (Exception ex)
        {
            CoreLog.Error("横条热键触发失败", ex);
        }
        return IntPtr.Zero;
    }

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool RegisterHotKey(IntPtr hwnd, int id, uint mods, uint vk);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool UnregisterHotKey(IntPtr hwnd, int id);
}
