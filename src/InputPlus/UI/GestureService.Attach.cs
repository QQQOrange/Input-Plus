using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Threading;
using InputPlus.Core;
using InputPlus.Core.Actions;
using InputPlus.Core.Gestures;
using InputPlus.Core.Input;
using InputPlus.Core.Interop;
using InputPlus.Core.Memory;
using InputPlus.Core.Settings;
using InputPlus.Core.Windows;
using InputPlus.UI.Windows;

namespace InputPlus.UI;

/// <summary>
/// 手势服务里"把钩子装起来 / 拆下去"那一段（第一批拆分，从 <c>GestureService.cs</c> L649–961 切出）。
///
/// 一组的原因：它们全是**装配层** —— 钩子的持有（<c>Hook</c>）与安装、默认值初始化与一次性导入、
/// 生命周期收尾（<c>Dispose</c>），再加上界面直接调的录制开关（<c>BeginRecord</c> / <c>CancelRecord</c>）。
/// 彼此只有单向调用（<c>Attach</c> → <c>EnsureMouseHook</c> → <c>Hook</c>），
/// 不依赖识别逻辑里的任何私有状态。
///
/// <c>TryShareEngineMouseHook</c> 里有一段被条件编译关掉的代码（条件写的是 false）：
/// 那是"复用引擎钩子会 Dispose 掉自建钩子、
/// 之后键盘彻底收不到按键"那次现场的记录（用户打的字全丢）。整段随方法一起搬过来了，
/// 别因为它不参与编译就当死代码删掉 —— 它说明的是**为什么这条路必须能退**。
/// </summary>
public sealed partial class GestureService
{
    /// <summary>
    /// 手势用的鼠标钩子：平滑滚动也挂在同一条上。
    /// WH_MOUSE_LL 是全局单点资源，装两条只会互相拖慢（每条都在同一条系统
    /// 钩子链上），所以后来的功能一律复用这一条。
    /// </summary>
    internal KeyboardHook? Hook => _gestureHook;

    /// <summary>
    /// G5（2026-12-03）：引擎的鼠标钩子装好之后，把自建的那条换掉。
    ///
    /// 为什么不在 <see cref="Attach"/> 里直接判定：启动顺序是
    /// `Gestures.Attach()`（AppHost.cs:165）**先于** `Engine.Start(installHook:)`（:497），
    /// 那一刻引擎钩子还没装，`MouseHookInstalled` 一定是 false。
    /// 所以由外部在钩子起来之后调一次（AppHost 的启动善后定时器里，幂等）。
    ///
    /// hook-host 模式下引擎钩子在**另一个进程**，本进程这条永远装不上 →
    /// 这里会直接返回，保留自建的那条（那正是它存在的理由）。
    /// </summary>
    public bool TryShareEngineMouseHook()
    {
        /* ★ 2026-12-03 关掉（回归）：这条"复用"会 Dispose 掉自建钩子，而 iphook 是
         * 进程级单例 —— 现场表现为 Qbar 打开约 0.5 秒后键盘钩子彻底收不到按键
         * （`[钩子看护] installed=True eventCount=0`，用户打的字全丢）。
         * 参照计数/所有权已经加上了，但这条路径一旦出错代价太大（整个键盘失灵），
         * 宁可多留一条 WH_MOUSE_LL，也不拿输入链冒险。要重开必须先在真机上
         * 证明"复用之后 eventCount 仍在增长"。 */
        return false;
#if false
        if (!_ownsHook || _gestureHook == null) return false;
        try
        {
            var shared = _host.Engine?.Hook;
            if (shared is not { MouseHookInstalled: true } || ReferenceEquals(shared, _gestureHook))
                return false;

            KeyboardHook old = _gestureHook;
            old.GestureButtonEvent -= OnButton;
            old.GestureWheelEvent -= OnWheel;
            old.KeySeen -= OnKeySeen;
            old.MouseMoveEvent -= OnMouseMoveSample;
            old.Dispose();

            _gestureHook = shared;
            _ownsHook = false;
            shared.GestureButtonEvent += OnButton;
            shared.GestureWheelEvent += OnWheel;
            shared.KeySeen += OnKeySeen;
            shared.MouseMoveEvent += OnMouseMoveSample;

            CoreLog.Info("[手势] 已复用引擎的鼠标钩子（少一条 WH_MOUSE_LL，键盘旁观也接上了）");
            return true;
        }
        catch (Exception ex)
        {
            CoreLog.Swallow(ex, "切换到共享鼠标钩子");
            return false;
        }
#endif
    }

    /// <summary>
    /// 钩子自愈：鼠标钩子没装成功（被别的钩子挤掉、桌面临时不可用）时重装。
    /// 平滑滚动复用这条钩子，钩子没了它也就静默失效 —— 表现正是"开了没效果"。
    /// </summary>
    public void EnsureMouseHook()
    {
        try
        {
            /* G5：只有自己装的钩子才允许 Restart —— 复用引擎那颗时它有自己的看门狗，
             * 从这里再 Restart 一次会把引擎的键盘钩子一起拆掉重装。 */
            if (_ownsHook && _gestureHook is { MouseHookInstalled: false }) _gestureHook.Restart();
        }
        catch (Exception ex) { CoreLog.Swallow(ex, "重装手势鼠标钩子"); }
    }

    public void Attach()
    {
        try
        {
            /* ★ G5（2026-12-03）：**本机模式下复用引擎那颗鼠标钩子**。
             *
             * `WH_MOUSE_LL` 是全局单点资源：以前手势服务自己又装了一颗，于是每次
             * 鼠标移动要走两遍托管回调、每次点击要被两条链各判一次 ——
             * 而两条链的优先级顺序（手势在前、改键在后）恰好等于单条链里的既有顺序，
             * 合起来不改变任何判定结果，只是少一次往返。
             *
             * 什么时候必须自建：hook-host 模式下真正的钩子在**另一个进程**里，
             * 本进程这颗是没装过的空壳（`MouseHookInstalled == false`）——
             * 订阅它等于一条手势也收不到。所以先问一句"引擎的钩子在本进程装上了吗"。
             *
             * 顺带把多步手势的按键步修好了：自建的那颗是 `mouseOnly`，
             * 连键盘句柄都没有，`KeySeen` 永远不触发（详见 KeyboardHook 原生泵那段）。
             * 复用引擎钩子之后键盘事件也一并接上。 */
            _ownsHook = false;
            try
            {
                var shared = _host.Engine?.Hook;
                if (shared is { MouseHookInstalled: true })
                {
                    _gestureHook = shared;
                }
            }
            catch (Exception ex) { CoreLog.Swallow(ex, "复用引擎鼠标钩子"); }

            if (_gestureHook == null)
            {
                _gestureHook = new KeyboardHook();
                _ownsHook = true;
                _gestureHook.Start(mouseOnly: true);
            }

            _gestureHook.GestureButtonEvent += OnButton;
            _gestureHook.GestureWheelEvent += OnWheel;
            _gestureHook.KeySeen += OnKeySeen;
            /* 边/角判定要跟着**每一次**指针移动走（WG2 就是这么判的）。
             * 只挂 60ms 轮询的话，手快一点就整个跳过 6px 的进入窗口 ——
             * 用户看到的是"有时候得慢慢再滑一下才触发"。 */
            _gestureHook.MouseMoveEvent += OnMouseMoveSample;
        }
        catch (Exception ex) { CoreLog.Swallow(ex, "安装手势鼠标钩子"); }

        // 第一次启动时把 WGestures 的手势搬过来：用户升级上来就能直接用，
        // 不用先学会"导入"在哪。放到空闲优先级，等主窗口建好再改设置。
        try
        {
            Application.Current?.Dispatcher.BeginInvoke(
                new Action(InitializeDefaults),
                DispatcherPriority.ApplicationIdle);
        }
        catch (Exception ex) { CoreLog.Swallow(ex, "安排手势自动导入"); }

        ApplyHotkey();
        StartHotWatch();
    }

    /// <summary>
    /// 先导入 WGestures 配置，再补内置边角手势，最后把老动作换成正式动作（顺序不能反）。
    /// </summary>
    private void InitializeDefaults()
    {
        AutoImportOnce();
        try
        {
            if (GestureDefaults.Ensure(_host.Settings)) _host.SaveSettings();
        }
        catch (Exception ex) { CoreLog.Swallow(ex, "补齐内置边角手势"); }

        /* 老配置里的兼容动作（openUrl 这类）在这里一次性换成正式动作。
         * 不做的话，界面上打开那一条只能显示成"旧功能"，用户一保存就丢功能。
         * 换完参数不变、执行路径也不变，只是 id 变成界面上选得出来的那个。 */
        try
        {
            if (InputPlus.Core.Actions.LegacyActionMigration.Apply(_host.Settings) > 0) _host.SaveSettings();
        }
        catch (Exception ex) { CoreLog.Swallow(ex, "老动作换成正式动作"); }

        /* ★ 2026-12-03：**不再开机预热覆盖层**（v1.7.82）。
         *
         * 以前这里会 `EnsureOverlay().WarmUp()`：建一个全屏透明窗、显示一次、再藏起来，
         * 换来"第一笔手势省 30ms"。代价是整场会话常驻三块 4K 位图 —— 实测
         * 提交 +64 MB、专用工作集 +45 MB，而用户可能一整天只划两三笔。
         *
         * 现在改为：第一次真的起手时由 EnsureOverlayHost() 懒建（30–60 ms，只付一次），
         * 隐藏 3 分钟后由 IdleReclaimer 关闭并回收（见字段注释）。
         * 绘制与识别路径与上游 WGestures 2 完全一致，改的只是窗口生命周期。
         *
         * ★ TD-08：现在是"每台显示器一个窗口"，所以第一次起手建的是**一组**窗口
         * （每块屏各一块整屏位图）。总量与修复前"一张铺满整个虚拟屏的窗口"相当，
         * 但每块屏都能拿到自己的 DPI（这正是那次修复要的）。 */


        /* 看门狗从起手那一刻就该在跑：它要能兜住"抬起丢了"和"收尾漏了一次"这两种情况。 */
        try { Ui(() => StartOverlayGuard()); }
        catch (Exception ex) { CoreLog.Swallow(ex, "启动覆盖层看门狗"); }
    }

    /// <summary>只在"没导过 + 自己还没手势 + 找得到 WGestures 配置"时导入一次。</summary>
    private void AutoImportOnce()
    {
        try
        {
            var settings = _host.Settings;
            var options = settings.GestureOptions;
            if (options == null || !string.IsNullOrEmpty(options.AutoImportSource)) return;
            if (settings.Gestures.Count > 0) return;

            string root = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
                "WGestures2");
            if (!Directory.Exists(root)) return;

            string? dir = Directory.GetDirectories(root)
                .OrderByDescending(d => d, StringComparer.OrdinalIgnoreCase)
                .FirstOrDefault();
            if (dir == null) return;

            string file = Path.Combine(dir, "gestures.json");
            if (!File.Exists(file)) return;

            var (imported, skipped) = WGesturesImporter.ImportFile(file, settings);
            options.AutoImportSource = file;

            /* ★ v1.7.115：首次自动导入时，外观/时序偏好也一并搬过来。
             *
             * 只搬 gestures.json 的话，手势是同一套、用起来却不像：WG2 那边是
             * 1.73 的细线、0.17 的标签位置、半透明青、执行后 250ms 淡出，
             * 我们这边是 2.0、0.25、不透明橙红、执行后瞬消。
             * 只在真正发生了"迁入"（上面手势为空才会走到这里）时做一次。 */
            var wgPrefs = WGesturesPrefs.ReadFile(Path.Combine(dir, "prefs.json"));
            if (wgPrefs != null)
            {
                var skippedPrefs = new List<string>();
                var changed = WGesturesPrefs.Apply(wgPrefs, settings, skippedPrefs);
                if (changed.Count > 0)
                    CoreLog.Info($"[手势] 随手势一起导入了 {changed.Count} 项 WG2 外观/时序偏好：{string.Join("；", changed)}");
                foreach (string note in skippedPrefs)
                    CoreLog.Info($"[手势] WG2 偏好跳过：{note}");
            }

            _host.SaveSettings();

            if (imported > 0)
                _host.Notify(Loc.F("已从 WGestures 导入 {0} 条手势（{1} 条需手动处理）", imported, skipped));
        }
        catch (Exception ex) { CoreLog.Swallow(ex, "自动导入手势"); }
    }

    public void Dispose()
    {
        try { _host.SettingsChanged -= ApplyMiddleHotkey; } catch { }
        ReleaseMiddleHotkey();
        try
        {
            if (_gestureHook != null)
            {
                _gestureHook.GestureButtonEvent -= OnButton;
                _gestureHook.GestureWheelEvent -= OnWheel;
                _gestureHook.KeySeen -= OnKeySeen;
                _gestureHook.MouseMoveEvent -= OnMouseMoveSample;
                /* G5：复用引擎钩子时**绝不能 Dispose** —— 那是引擎的键盘+鼠标钩子，
                 * 拆掉等于把整个改键/层/宏一起废掉（还要等下次 Restart 才回来）。 */
                if (_ownsHook) _gestureHook.Dispose();
                _gestureHook = null;
            }
        }
        catch (Exception ex) { CoreLog.Swallow(ex, "卸载手势钩子"); }

        _poll?.Stop();
        _linger?.Stop();
        _fade?.Stop();
        _raise?.Stop();
        _hotWatch?.Stop();
        /* 看门狗也要停：它是界面线程上的 100ms 定时器，不停就等于把整个
         * GestureService（连同钩子、设置引用）一直钉在内存里；服务重建时
         * 还会出现两个看门狗互相抢着 Clear/Hide。 */
        try
        {
            if (_overlayGuard != null)
            {
                _overlayGuard.Stop();
                _overlayGuard.Tick -= OnOverlayGuard;
                _overlayGuard = null;
            }
        }
        catch (Exception ex) { CoreLog.Swallow(ex, "停手势覆盖层看门狗"); }
        try
        {
            if (_hotkeySource != null)
            {
                UnregisterHotKey(_hotkeySource.Handle, ToggleHotkeyId);
                _hotkeySource.RemoveHook(HotkeyWndProc);
                _hotkeySource.Dispose();
                _hotkeySource = null;
            }
        }
        catch (Exception ex) { CoreLog.Swallow(ex, "注销手势热键"); }
        /* 先撤倒计时再关窗：否则定时器可能已经排在队列里，
         * 服务都 Dispose 了还回来摸一次 _overlayHost（会把整个服务钉在内存里）。 */
        try { _overlayIdle.CancelAll(); } catch (Exception ex) { CoreLog.Swallow(ex, "停覆盖层空闲倒计时"); }
        var host = _overlayHost;
        _overlayHost = null;
        try { host?.Close(); } catch (Exception ex) { CoreLog.Swallow(ex, "关闭手势覆盖层"); }
    }

    // ───────────────────────── 录制 ─────────────────────────

    /// <summary>
    /// 进入录制：下一笔（任意按键）不执行动作，而是把轨迹回传给界面。
    /// 设置页用它实现「按住画一个」。
    /// </summary>
    public void BeginRecord(Action<MouseGesture> done)
    {
        lock (_gate)
        {
            _recordDone = done;
            IsRecording = true;
            _active = false;
            _points.Clear();
            _tracker = null;
        }
    }

    public void CancelRecord()
    {
        lock (_gate)
        {
            _recordDone = null;
            IsRecording = false;
            _tracker = null;
        }
        HideOverlay(0);
    }
}
