using System;
using InputPlus.Core.Input;
using InputPlus.Core.Settings;
using InputPlus.Host;

namespace InputPlus.Core.HoldDrag;

/// <summary>
/// 「按住拖拽」的宿主服务：对外保持原有公开面，内部换成
/// <see cref="HoldDragHostAdapter"/> + <c>InputPlus.HoldDrag</c> 引擎。
///
///   · 钩子不再自建：挂到主仓 <see cref="KeyboardHook"/>（手势/改键共用的那一条）上，
///     靠显式 priority 排在鼠标手势之前，不再有"两套钩子 + 谁先谁后"的问题；
///   · 配置仍然只存在 <see cref="AppSettings.HoldDragJson"/> 里（键名一个不改），
///     由 <see cref="HoldDragConfigProjection"/> 投影成引擎的 tuning / 黑名单；
///   · 改配置只是重投影（<see cref="HoldDragHostAdapter.Apply"/>），不动任何钩子。
/// </summary>
public sealed class HoldDragService : IDisposable
{
    private readonly Func<AppSettings> _settings;
    private readonly Action<AppSettings>? _persist;
    private readonly HoldDragHostAdapter _adapter;
    private readonly object _gate = new();

    private bool _applying;
    private bool _disposed;

    /// <summary>全局暂停（标题栏的「暂停」按钮）。</summary>
    private volatile bool _suspended;

    public HoldDragService(Func<AppSettings> settings, Action<AppSettings>? persist = null)
    {
        _settings = settings ?? throw new ArgumentNullException(nameof(settings));
        _persist = persist;
        _adapter = new HoldDragHostAdapter(settings, new Win32HostPlatform());
    }

    /// <summary>
    /// 全局暂停：不再接管任何鼠标事件（"按住触发键拖窗口"也停）。
    /// 暂停不改 <see cref="AppSettings.HoldDragEnabled"/> —— 恢复时按原设置回来。
    /// </summary>
    public bool Suspended
    {
        get => _suspended;
        set
        {
            if (_suspended == value) return;
            _suspended = value;
            _adapter.Suspend(value);
            ApplySettings();
        }
    }

    /// <summary>钩子挂着且开关开着（界面状态行用）。</summary>
    public bool Installed => _adapter.Installed;

    /// <summary>最后一次出错的原因，空串表示没出过问题。</summary>
    public string LastError => _adapter.LastError;

    /// <summary>
    /// 触发键此刻是不是按着（或者正在拖 / 缩）。鼠标手势用它让路：
    /// 按着触发键说明用户要拖窗口 / 改大小，同一颗鼠标键不该再被当成手势起笔。
    /// </summary>
    public bool IsTriggerHeld => _adapter.TriggerHeld;

    /// <summary>把"这个键是哪台键盘按的"交给内核（AppHost 接的是 KeyboardDeviceTracker）。</summary>
    public Func<int, string?>? DeviceResolver
    {
        set => _adapter.DeviceResolver = value;
    }

    /// <summary>钩子被系统重装（自愈）的次数。</summary>
    public int Rescues => _adapter.Rearms;

    /// <summary>
    /// 挂到主仓钩子栈：鼠标侧是手势共用那条（<paramref name="hook"/>），
    /// 触发键是专用只装键盘的实例（<paramref name="keyHook"/>）。同一对再调是幂等的。
    /// </summary>
    public void Attach(KeyboardHook? hook, KeyboardHook? keyHook) => _adapter.Attach(hook, keyHook);

    /// <summary>
    /// Raw Input 的第二路触发键事件（带设备标识）。低级键盘钩子收不到"投递给本程序窗口"的按键时
    /// （提权时前台是自家窗口），触发键的按下 / 抬起只靠这一路；没有它，松开触发键之后
    /// 按住拖拽状态不会退出，左右键还能拖窗口 / 改大小。与钩子那一路幂等。
    /// </summary>
    public void NotifyRawKey(int vk, bool down, bool physical, string? deviceId)
        => _adapter.NotifyRawKey(vk, down, physical, deviceId);

    /// <summary>
    /// 锁屏 / 睡眠唤醒 / 会话切换之后把触发键"按着"的状态强制清掉：
    /// 那段时间低级钩子不在链上，抬起事件没人收，不清就会停在按住态。
    /// </summary>
    public void ReleaseTrigger(string reason) => _adapter.ReleaseTrigger(reason);

    /// <summary>已接上的鼠标钩子（自检核对接线用）。</summary>
    internal KeyboardHook? PointerHookForTest => _adapter.PointerHook;

    /// <summary>已接上的键盘触发钩子（自检核对接线用）。</summary>
    internal KeyboardHook? KeyHookForTest => _adapter.KeyHook;

    /// <summary>界面编辑用的副本（改完再交给 <see cref="ApplyEditedConfig"/>）。</summary>
    internal DragSettings EditableConfig()
    {
        AppSettings? settings = _settings();
        return DragSettings.Parse(settings?.HoldDragJson);
    }

    /// <summary>把界面上改好的参数写回设置并落盘，然后重投影到引擎（不重装钩子）。</summary>
    internal bool ApplyEditedConfig(DragSettings cfg)
    {
        if (cfg is null || _disposed) return false;
        try
        {
            cfg.Normalize();
            string json = cfg.Serialize();
            AppSettings? settings = _settings();
            if (settings is null) return false;
            settings.HoldDragJson = json;
            _persist?.Invoke(settings);
            _adapter.Apply();
            return true;
        }
        catch (Exception ex)
        {
            Report(ex, "应用按住拖拽参数");
            return false;
        }
    }

    /// <summary>按当前设置刷新投影（开关、触发键、tuning、黑名单）。幂等。</summary>
    public void ApplySettings()
    {
        if (_disposed || _applying) return;
        _applying = true;
        try
        {
            _adapter.Suspend(_suspended);
            _adapter.Apply();
        }
        catch (Exception ex)
        {
            Report(ex, "应用按住拖拽设置");
        }
        finally
        {
            _applying = false;
        }
    }

    /// <summary>界面保存后的统一入口（写回设置 + 落盘 + 重投影）。</summary>
    internal void SaveAndApply(DragSettings edited)
    {
        if (edited is null) return;
        ApplyEditedConfig(edited);
    }

    private void Report(Exception ex, string what)
    {
        try { CoreLog.Swallow(ex, what); } catch { }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        try { _adapter.Dispose(); } catch { }
    }
}
