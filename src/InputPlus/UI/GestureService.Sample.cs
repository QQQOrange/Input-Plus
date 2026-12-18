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
/// 手势服务的「采样与收尾」：8ms 采样定时器、状态复位、覆盖层看门狗
/// （第二批拆分，从 <c>GestureService.cs</c> L2415–2823 切出，含作者 banner 与一行历史残留的 summary）。
///
/// 7 个 <c>lock (_gate)</c> 全在本文件内。
///
/// ★ <c>ResetActive</c> 是<b>唯一</b>把一笔手势复位的地方，它清的字段里有 4 个声明在别的文件：
///   · <c>_keysDown</c>     → <c>GestureService.Match.cs</c>
///   · <c>_middleTap</c>    → <c>GestureService.MiddleMenu.cs</c>
///   · <c>_chordSwallow</c> → 主文件 <c>GestureService.cs</c>（写方在 <c>GestureService.Chord.cs</c>）
///   · <c>_cornerFired</c>  → 主文件 <c>GestureService.cs</c>
/// 新增任何"每笔要复位"的字段时，没有任何机制强制它加进 ResetActive —— 缺陷 D5。
/// 缺陷 D1（已修）：拆分前主文件 2417 那行孤立的 summary 曾是 ResetActive 的旧文档残留，
/// 叠在 MaybeDismissShell 的两段 summary 上面；本批已删掉该行，并把其中
/// 「抬起丢了 / 选项被关掉 / 进入录制模式」这三种触发场景并进 ResetActive 自己的 summary。
/// 原行号 2417 是拆分前的，拆分后落在本文件 :42（本次已删，行号仅作历史定位）。
/// </summary>
public sealed partial class GestureService
{
    // ───────────────────────── 采样与收尾 ─────────────────────────

    /// <summary>
    /// 在开始菜单 / 搜索上起笔时，把浮层收起来再继续画。
    ///
    /// 触发条件只有两个：起笔时前台确实是 shell 浮层（_shellOverlayUp），
    /// 且指针已经划过激活距离 —— 不划过就收，等于"点一下开始菜单它自己关了"。
    /// 收的动作交给 <see cref="ShellOverlay.Dismiss"/>，这里只负责只收一次、
    /// 并安排一次「重算作用目标」：收起后光标下面已经是别的窗口了。
    /// </summary>
    private void MaybeDismissShell(double extent)
    {
        if (!_shellOverlayUp || _shellOverlayDismissed) return;

        var opts = Settings().GestureOptions;
        if (extent < Math.Max(8, opts.ActivationDistance)) return;

        _shellOverlayDismissed = true;
        _shellOverlayAt = Environment.TickCount64;

        if (!ShellOverlay.Dismiss())
        {
            /* 前台已经自己换掉了：什么都不用做，轨迹本来就是可见的。 */
            _shellOverlayUp = false;
            return;
        }

        CoreLog.Info("[手势] 在开始菜单/搜索上起笔：先收起浮层，轨迹才看得见");
        _ = RetargetAfterShellDismiss();
    }

    /// <summary>
    /// 收起 shell 浮层之后重新认一次"这一笔要作用在哪个窗口"。
    ///
    /// 为什么不能沿用起笔时那个：起笔时光标在开始菜单上，ResolveTarget 认到的是
    /// SearchHost.exe；收起之后同一个位置是桌面或某个应用窗口，那才是用户想操作的东西。
    /// 用 120ms 的延迟等切换落定（开始菜单的收起动画约 100ms），再在后台线程问一次 ——
    /// 不能阻塞 8ms 的轮询，否则轨迹会一顿一顿。
    /// </summary>
    private async Task RetargetAfterShellDismiss()
    {
        try
        {
            await Task.Delay(120).ConfigureAwait(false);

            string app;
            lock (_gate)
            {
                if (!_active) return;      // 用户已经松手/取消了，别再改
            }

            (app, IntPtr targetWindow) = ResolveTarget(Settings().GestureOptions);
            lock (_gate)
            {
                if (!_active) return;
                _appPath = app;
                _targetWindow = targetWindow;
            }

            /* 前台切换会让别的窗口重新置顶一次，刚抬起来的轨迹窗可能又沉下去。 */
            Ui(() => _overlayHost?.ShowPassive());

            CoreLog.Info($"[手势] 收起浮层后改认目标：{app}");
        }
        catch (Exception ex) { CoreLog.Swallow(ex, "手势改认目标"); }
    }

    /// <summary>
    /// 丢掉当前这一笔，把状态机退回"什么都没在画"。
    /// 触发场景：抬起丢了、选项被关掉、进入录制模式。
    /// </summary>
    /// <param name="hideOverlay">
    /// 收完状态之后要不要**立刻**擦屏。默认 true（挂起/禁用/取消这一笔，这一屏不要了）。
    /// 只有"按住满 8 秒"那条路传 false：它要先把轨迹换成灰色、写一句「手势超时」，
    /// 让人看清"是超时了"再收（用户 2026-12-04 的时序要求：变灰 → 再消失）。
    /// 传 false 时**调用方必须自己排一次 <see cref="HideOverlay"/>**，否则轨迹会赖在屏上
    /// （看门狗兜底那头由 <see cref="_overlayHoldUntil"/> 放行，不会替它收）。
    /// </param>
    private void ResetActive(bool hideOverlay = true)
    {
        GestureTrace.Write($"ResetActive tracking={IsTracking} activeSince={_activeSince} lastMove={_lastMoveAt} points={_points.Count} hide={hideOverlay}");
        /* G1：作废还在路上的预判结果 —— 否则它回投时会把标签重新贴到一笔已经收掉的轨迹上。 */
        Interlocked.Increment(ref _previewGen);
        Interlocked.Exchange(ref _swallowUpVk, 0);
        Interlocked.Exchange(ref _replayClickOnUpVk, 0);
        lock (_gate)
        {
            _active = false;
            _activeInjected = false;
            _tracker = null;
            _cornerCandidate = null;
            _cornerFired = false;
            _startZoneOverride = 0;
            _edgeSlideRef = double.NaN;
            _previewTitle = "";
            _previewCount = 0;
            _stepsDrawn.Clear();
            _keysDown.Clear();
            _segStart = 0;
            _multiExpected = false;
            _points.Clear();
            _overlayPointCount = 0;
            _chordSwallow = 0;
            /* 中键那半截"点击"状态跟着一起清：抬起丢了（安全桌面/锁屏）之后
             * 残留的 pending 会让下一次中键抬起读到上一笔的命中结论。 */
            _middleTap = default;
            _targetWindow = IntPtr.Zero;
            _shellOverlayUp = false;
            _shellOverlayDismissed = false;
            _shellOverlayAt = 0;
        }
        _poll?.Stop();
        /* 等待窗里挂着的那条普通手势：这一笔已经作废（挂起/禁用/丢掉），
         * 它也不该再补执行 —— 用户的意图是"这一下不要了"。 */
        DropPendingChord();
        if (hideOverlay) HideOverlay(0);
    }

    /// <summary>
    /// 覆盖层看门狗：**不在跟踪状态**却还有可见的轨迹/名称框 —— 直接收掉；
    /// 还在跟踪、但物理键早就松开了 —— 说明抬起丢了，把这一笔收干净。
    ///
    /// 为什么必须有它：收尾路径有四五条（命中淡出 / 未命中 / 起始超时 / 立即执行 / 抬起丢失），
    /// 每条都靠 `epoch + IsTracking` 那对条件判断该不该收。只要有一条漏了、或者某个
    /// 定时器被别处 Stop 掉，轨迹就会赖在屏幕上跟着鼠标走，直到下一次起手才被清掉
    /// （用户 2026-11-22 报的就是这个：滑完一直跟着鼠标，非再按一下右键不可）。
    /// 这条看门狗**不依赖任何状态机**，100ms 一次，代价可以忽略。
    ///
    /// 顺带：按下已经不再被我们吞掉（见 OnButton），所以这里可以直接问系统
    /// "这颗键还按着吗" —— 以前查不准正是因为它被吞了。
    /// </summary>
    private void OnOverlayGuard(object? sender, EventArgs e)
    {
        try
        {
            if (IsTracking)
            {
                /* 按下重新被吞掉之后，`GetAsyncKeyState` 查不出真实状态（系统队列里根本没有这次按下），
                 * 所以这里按"多久没有新轨迹点"兜底（v1.7.14：口径从"按下之后"改成"最后动过之后"，
                 * 见 <see cref="StrokeExpired"/>）—— 用户按住不动会一直留着，是画的过程中
                 * 它绝不能被收掉；只有停手满 8 秒才按"抬手丢了"处理。 */
                long lastMove;
                int vk;
                double lx, ly;
                lock (_gate)
                {
                    lastMove = _lastMoveAt;
                    vk = _vk;
                    lx = _last.X;
                    ly = _last.Y;
                }
                if (vk != 0 && StrokeExpired(Environment.TickCount64, lastMove))
                {
                    AttachDiag($"guard: 抬手丢了，收掉这一笔 vk=0x{vk:X2}");
                    /* 按下早被我们吞了，`IsPhysicallyDown` 对它一律报"没按下"，
                     * 所以不能拿它判"还按着吗"（v1.7.101 删掉的那个 800ms 自愈
                     * 就是栽在这上面）。这里和 OnPoll 共用同一条收尾。 */
                    ExpireStrokeOnHold(vk, lx, ly);
                }
                return;
            }

            var host = _overlayHost;
            if (host == null || !host.AnyVisible) return;

            /* 这一屏可能是"故意留给人看"的：热角/贴边/滚轮手势的名字、手势太频繁的
             * 提示、起始超时的红点都会在**没有跟踪**的状态下挂在屏幕上，各自由
             * HideOverlay 排了收起的点。以前这里只问"有没有可见内容"，100ms 一到
             * 就把它们清掉 —— 名字和提示根本来不及看清。现在按排期放行。 */
            long holdUntil = Volatile.Read(ref _overlayHoldUntil);
            if (OverlayHoldActive(Environment.TickCount64, holdUntil)) return;

            AttachDiag("guard: 收掉残留的轨迹/名称框");
            host.HideWhenBlank();
        }
        catch (Exception ex) { CoreLog.Swallow(ex, "覆盖层看门狗"); }
    }

    private void StartOverlayGuard()
    {
        if (_overlayGuard != null) return;
        _overlayGuard = new DispatcherTimer(DispatcherPriority.Background)
        {
            Interval = TimeSpan.FromMilliseconds(100),
        };
        _overlayGuard.Tick += OnOverlayGuard;
        _overlayGuard.Start();
    }

    /// <summary>
    /// 启动 8ms 采样定时器。间隔是写死的常量：<see cref="GestureOptions"/> 里没有采样间隔字段，
    /// 所以这里不接 <c>opts</c>（以前挂过一个从不使用的参数，本批已删）。
    /// </summary>
    private void StartPoll()
    {
        _poll ??= new DispatcherTimer(DispatcherPriority.Render) { Interval = TimeSpan.FromMilliseconds(8) };
        _poll.Tick -= OnPoll;
        _poll.Tick += OnPoll;
        _poll.Start();
    }

    private void OnPoll(object? sender, EventArgs e)
    {
        bool stale;
        lock (_gate)
        {
            /* 不能用 GetAsyncKeyState 判断“键还按着没有”：手势起点键的
             * WM_*BUTTONDOWN 已经被我们吞掉，系统队列里根本没有这次按下，
             * 查询结果会是 0。以前这里一进 OnPoll 就把刚开的一笔当成
             * “抬起丢了”清掉，表现就是右键画不出任何手势。
             * 现在只保留 8 秒超时兜底，口径是**最后动过之后**（见 StrokeExpired，v1.7.14）；
             * 抬起丢失主要由下一次同键按下复位，以及 Suspended/禁用时的 ResetActive 处理。
             *
             * ⚠ 这 8 秒是"按住不放"的唯一例外（用户明确要求）：
             * 只要还在画、或者停手不到 8 秒，这一笔和它的覆盖层都不许自己消失。 */
            stale = _active && StrokeExpired(Environment.TickCount64, _lastMoveAt);
            if (stale) GestureTrace.Write($"stale: 停手 {Environment.TickCount64 - _lastMoveAt}ms → 收笔");
        }
        if (stale)
        {
            /* 8 秒还没收笔 = 抬起丢了，或者用户真的按着不放。
             *
             * 两种可能**分不出来**，因为按下是被我们吞掉的（见上面那段）：
             * `IsPhysicallyDown` 查的也是 `GetAsyncKeyState`，对这一整笔永远说"没按下"。
             * 以前这里据此判成"键已经松了"，于是按住 8 秒的代价是
             * ① 轨迹当场消失（用户要的是先变灰、再消失）、
             * ② 凭空补发一次点击（手指还按着，屏幕上却多出一下）。
             * 现在按"我们没收到抬起"处理：把这一下记成「抬起要吞掉并补发一次点击」，
             * 等它真的抬起来再配对 —— 和起始超时、分段过多那两条路同一套口径。 */
            int lostVk;
            lock (_gate) lostVk = _vk;
            /* 中键的命中结论要在 ResetActive 之前取走 —— 它会把 _middleTap 一起清掉。 */
            bool menuTook = lostVk != 0 && MiddleMenuOnSilentCancel(lostVk, 0, 0);
            var (hx, hy) = CursorPos();
            ExpireStrokeOnHold(lostVk, hx, hy, showHint: !menuTook);
            return;
        }

        var (px, py) = CursorPos();
        bool add;
        bool tooManySegments = false;
        bool startTimedOut = false;
        string pattern;
        int vk;
        string app;
        int minMove = Settings().GestureOptions.MinMove;
        int startGate = Settings().GestureOptions.EffectiveMinMove;
        int dragTimeout = Settings().GestureOptions.StartDragTimeoutMs;
        int timeoutMs = Math.Clamp(Settings().GestureOptions.StartTimeoutMs, 100, 3000);
        bool showPath = Settings().GestureOptions.ShowPath;
        List<GestureMath.Pt>? snapshot = null;
        List<GestureMath.Pt>? overlayFeed = null;
        double extent = 0;
        int replayNowVk = 0;   // 判拖拽要**当场**补发的键（v1.7.117，出锁后再发）
        lock (_gate)
        {
            if (!_active) return;
            long now = Environment.TickCount64;

            /* ★ 先把钩子这一拍之间记下的所有移动点按顺序吃掉（2026-12-03）。
             *
             * 顺序很重要：钩子给的这些点**比 CursorPos() 更早**，先并进来再补
             * "此刻的位置"，轨迹的时间顺序才对。掉了这一步就等于还在用 8ms 轮询 ——
             * 界面一忙就丢一段形状（见 _moveRing 的注释）。 */
            int drained = DrainMoveSamples(_points, ref _last);
            add = drained > 0;
            if (add) _lastMoveAt = now;

            extent = GestureMath.Extent(_points);
            double dx = px - _last.X, dy = py - _last.Y;
            if (dx * dx + dy * dy >= 4)   // 2px 一处，够画圆也够省内存
            {
                add = true;
                _last = new GestureMath.Pt(px, py);
                _points.Add(_last);
                _lastMoveAt = now;
                _ = _tracker?.Move(px, py);
            }

            /* 本拍新进的轨迹点抄成**局部副本**再出锁喂给覆盖层：
             * 以前是把共享的 _overlayFeed 填好、出锁后边喂边 Clear() —— 钩子线程
             * 收笔/重置时拿着 _gate 也会 Clear() 同一张表，界面线程手里的迭代器
             * 会撞上它（少喂点、甚至抛集合已修改）。现在锁内拷完就不再碰共享字段，
             * 出锁只读自己的副本。 */
            if (showPath && _points.Count > _overlayPointCount)
            {
                overlayFeed = new List<GestureMath.Pt>(_points.Count - _overlayPointCount);
                for (int i = _overlayPointCount; i < _points.Count; i++)
                    overlayFeed.Add(_points[i]);
            }
            _overlayPointCount = _points.Count;

            /* 多步手势：停 300ms 就算"这一步做完了"，把这一小段切出来存成一步。
             * 单笔手势不进来 —— 它的整条轨迹还要原样比形状。 */
            if (_multiExpected && !add && now - _lastMoveAt >= StepPauseMs)
                CloseStepLocked(px, py, minMove);

            /* ── G6（2026-12-03）：起手门限 + "判拖拽"闸 ────────────────────
             *
             * 门限：`max(20, MinMove)`。旧版手势引擎里 20px 是常量，
             * 与可调的采样间隔是两件事；用户把最小识别距离调到 10 的时候，
             * 这 20px 就是挡住手抖误触的那道墙。
             *
             * 判拖拽（旧版手势引擎的 起手拖拽超时，默认关闭见选项注释）：
             * 越过门限的那一刻，如果**按下已经过去很久**，说明用户是在拖东西、
             * 只是先按住停了一下 —— 取消手势并补发点击，别把拖拽变成手势。 */
            if (!_startGateCrossed && extent >= startGate)
            {
                _startGateCrossed = true;
                if (IsDragTimeout(_vk, dragTimeout, now - _activeSince))
                {
                    int dragLimit = DragLimitFor(_vk, dragTimeout);
                    AttachDiag($"  -> 起手越过门限用了 {now - _activeSince}ms > {dragLimit}ms：判为拖拽，不收笔");
                    GestureTrace.Write($"drag-timeout: 越过门限用了 {now - _activeSince}ms > {dragLimit}ms → 判为拖拽，收笔");
                    int dragVk = _vk;
                    ResetActive();
                    Interlocked.Exchange(ref _swallowUpVk, dragVk);
                    /* ★ v1.7.117：**当场**补发这一次点击，不再等抬起（对齐 旧版手势引擎）。
                     *
                     * 旧版实现在移动处理里判出超时后走的就是"抬起"那条路径
                     * ，
                     * 于是右键菜单在**还按着**的时候就弹出来了。我们以前只挂
                     * `_replayClickOnUpVk`，补发要等到松手 —— 用户看到的是
                     * "按住右键停一下，菜单不出来"，这正是四类差别里的第三条。
                     *
                     * 补发走 QueueReplayTap（线程池 + 按下抬起之间留 40ms），
                     * 所以这一下是完整的 Down+Up；随后真实的抬起由 `_swallowUpVk`
                     * 配对吞掉，菜单不会被自己关掉。
                     *
                     * 注意**不在这里发**：SendInput 会同步把事件送回钩子线程，
                     * 而钩子那边要抢 `_gate`（OnButton 的 TryEnter 只等 20ms）。
                     * 在锁里发等于让它先卡一下，抢不到就被记成"补发没回来"，
                     * 连着三次就把整个手势接管熔断了。所以只记下来，出锁再发。 */
                    replayNowVk = dragVk;
                    return;
                }
            }

            pattern = _tracker?.Pattern ?? "";
            tooManySegments = pattern.Length >= GestureSegmentLimit;
            startTimedOut = !add
                && now - _lastMoveAt >= timeoutMs
                && GestureMath.Extent(_points) < minMove;
            vk = _vk;
            app = _appPath;
            /* 边画边判的节流：**至少 3 个新点、且距上一次判定满 20ms**。
             *
             * 以前只有"3 个新点"这一条 —— 那是因为点本来就稀（8ms 轮询 + 2px 门槛，
             * 快画时一拍才一两个点）。2026-12-03 起点改成钩子给的（见 _moveRing），
             * 密度跟着鼠标回报率走，一条快笔可以在 8ms 里进来十几个点；
             * 只按点数触发就等于每拍都跑一遍"整条轨迹重新 RDP + 18° 合并 + 几十条候选 DP"，
             * 界面线程被自己的预判吃满，反而丢掉手势 —— 加时间闸把它压回原来的频率。
             * 20ms ≈ 50fps，人眼看着仍是连续的。 */
            if (_points.Count - _previewCount >= 3 && now - _lastPreviewAt >= PreviewIntervalMs)
            {
                _previewCount = _points.Count;
                _lastPreviewAt = now;
                snapshot = new List<GestureMath.Pt>(_points);
            }
        }

        /* 判拖拽的补发在这里发（锁外）：见上面 replayNowVk 那段注释。 */
        if (replayNowVk != 0)
        {
            QueueReplayTap(replayNowVk, countAsTap: false);
            return;
        }

        if (tooManySegments)
        {
            /* 这一条会把屏上的轨迹直接收掉：写进明文追踪，下次再有人说"线自己没了"
             * 时能一眼分开是"划太多"还是别的路径（v1.7.101，见 GestureTrace 的用途）。 */
            GestureTrace.Write($"too-many-segments: 图案已 {pattern.Length} 段（上限 {GestureSegmentLimit}）→ 收笔 + 提示");
            ResetActive();
            Interlocked.Exchange(ref _swallowUpVk, vk);
            /* 按下吞了、抬起也吞了 —— 这一下必须补发，否则"划太多"的代价是这颗键彻底没反应。
             * 唯一的例外：中键（菜单键）手里还握着一份"可弹"的记录，那松手时由
             * MiddleMenuOnSwallowedUp 弹菜单，不能再补一次原生中键（否则菜单 + 自动滚动一起出现）。 */
            if (!(IsMenuButton(vk) && MiddleMenuTapPending()))
                Interlocked.Exchange(ref _replayClickOnUpVk, vk);
            ShowToast("手势划动太多，已达到限制", px, py);
            return;
        }

        if (startTimedOut)
        {
            GestureTrace.Write($"start-timeout: 停手 {Environment.TickCount64 - _lastMoveAt}ms 且位移不足 → 收笔 + 红点");
            /* 中键菜单：按下后半天不动，这一笔同样"没成笔"。慢按一次中键也要算一次点击 ——
             * 少了这一句，慢按的观感是"菜单不弹、原生中键还被吞了"，最难解释。
             * 必须在 ResetActive 之前问：它会把 _middleTap 一起清掉。 */
            bool menuTook = MiddleMenuOnSilentCancel(vk, px, py);
            ResetActive();
            Interlocked.Exchange(ref _swallowUpVk, vk);
            /* ★ 右键失效的主因就在这里（v1.4.4 修）：
             * 起始超时把这一笔收掉了，但按下已经被我们吞掉。以前抬起照样吞掉、
             * **什么都不补发** —— 于是「按住右键超过 500ms 再松开」等于右键从来没按过，
             * 任何程序都不会有反应。现在标记成"抬起时补发一次点击"。
             * v1.5：中键也要补 —— 只有菜单真的接手了（menuTook）才不补，
             * 否则"在浏览器/WPS 里按住中键稍久一点"就又变成什么都没发生。 */
            if (!menuTook) Interlocked.Exchange(ref _replayClickOnUpVk, vk);
            ShowTimeoutDot(px, py);
            CoreLog.Info("手势起始超时");
            return;
        }

        if (!add) return;

        /* 开始菜单/搜索上起笔：指针一过激活距离就先收浮层，见 MaybeDismissShell。 */
        MaybeDismissShell(extent);

        /* 覆盖层每 200ms 重新顶一次最前：画的过程中别的程序可能把自己置顶
         * （开始菜单那种高带窗口、刚被激活的置顶窗体），一压下去整条轨迹就看不见了。
         * SetWindowPos 只改 Z 序、不改窗口状态，8ms 轮询里按 200ms 节流。 */
        long raiseNow = Environment.TickCount64;
        if (raiseNow - _lastRaiseAt >= RaiseIntervalMs)
        {
            _lastRaiseAt = raiseNow;
            _overlayHost?.ShowPassive();
        }

        /* 把这一拍新进的轨迹点**全部**按顺序喂给覆盖层。
         * 以前这里只喂当前光标位置 (px,py) 一个点：钩子环形缓冲补回来的中间点
         * 全部不上屏，快划/掉拍时轨迹就会一段一段跳（用户说的"不流畅"）。
         * 覆盖层侧用 AddPoints 成批合并重绘：一拍的多个点全部 Seal 后只重建一次几何。 */
        if (showPath && overlayFeed != null && overlayFeed.Count > 0)
            _overlayHost?.AddPoints(overlayFeed);

        /* G1（2026-12-03）：预判（"现在最像哪条" + "够不够立即执行"）搬到后台线程。
         * 见 QueuePreview —— 这里只投递，不在界面线程上跑 DP。
         * 真正命中/松手时再用最终名称覆盖（名字和轨迹一起留到点，见 ShowLabel）。 */
        if (snapshot is not null) QueuePreview(vk, app, snapshot, px, py);
    }
}
