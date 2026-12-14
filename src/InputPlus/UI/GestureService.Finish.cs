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
/// 手势服务的「收尾与执行」：<c>Finish</c> 的五个分支、<c>FinishHit</c> / <c>ImmediateHit</c>、以及 <c>Execute</c>
/// （第二批拆分，从 <c>GestureService.cs</c> L3090–3573 切出）。
///
/// 6 个 <c>lock (_gate)</c> 全在本文件内。Finish 的两次取锁（先取 IsRecording、再一次性搬走全部状态）
/// 是"抬起与轮询抢同一笔"的关键，两个块都在同一个方法里。
///
/// ★ 两个跨三份的字段：<c>_recordDone</c> 由 <c>GestureService.Attach.cs</c> 的 <c>BeginRecord</c> 写、
/// 本文件读+清；<c>_recordChordVk</c> 由 <c>GestureService.Chord.cs</c> 的 <c>TryRecordChord</c> 写、本文件读+清。
/// </summary>
public sealed partial class GestureService
{
    /// <summary>
    /// 收尾：先判定，再决定是执行动作、还是把这一下还原成普通单击。
    ///
    /// 「还原成单击」是右键手势能用的前提 —— 我们吞掉了按下与抬起，
    /// 如果没画出手势又不补发一次右键，用户的右键菜单就永远打不开了。
    /// </summary>
    private void Finish(bool execute, string? keepOverlayFor = null)
    {
        GestureTrace.Write($"Finish execute={execute} keep={keepOverlayFor} tracking={IsTracking}");
        /* G1：作废在路上的预判结果（见 ResetActive 的同一条）。 */
        Interlocked.Increment(ref _previewGen);
        bool recording;
        lock (_gate) recording = IsRecording;
        List<GestureMath.Pt> points;
        int vk;
        string app;
        MouseGesture? corner;
        string pattern;
        bool wasInjected;
        /* 中键那半截记录在这里一次性取走并清掉：这一笔无论成不成笔，结算之后都不该留尾巴。 */
        MiddleTap middleTap;
        lock (_gate)
        {
            _active = false;
            /* 这笔是不是从注入事件起手的（改键回声那张通行证）。
             * 中键菜单要用它：注入的中键一律不弹，不然"点中键"这条动作会一路套娃。 */
            wasInjected = _activeInjected;
            _activeInjected = false;
            middleTap = _middleTap;
            _middleTap = default;
            points = new List<GestureMath.Pt>(_points);
            _points.Clear();
            vk = _vk;
            app = _appPath;
            corner = _cornerCandidate;
            _previewTitle = "";
            _previewCount = 0;
            pattern = _tracker?.Pattern ?? "";
            _tracker = null;
        }
        _poll?.Stop();

        var opts = Settings().GestureOptions;
        double extent = GestureMath.Extent(points);
        var (px, py) = CursorPos();

        /* 只有真正画了一笔（不是点击）才计入"手势太频繁"的窗口 —— 口径见 OnButton 那段。 */
        if (extent >= opts.MinMove) lock (_gate) _gestureBurst.Enqueue(Environment.TickCount64);

        /* ★ 这里是「笔画平滑」拆除后的现场，不是漏写 —— 别再照着补回来。
         *
         * 以前这里对新采的点做一遍滑动平均，只改"接下来比对形状、存进手势、回放和
         * 缩略图用的那份点"，不动屏幕上正在画的那一笔。那段平滑已经删了：
         * 收尾这条路现在只负责把原始点交出去。
         *
         * 为什么删（原话见 Core/Gestures/GestureEngine.cs 的 StrokeOf，:309-318）：
         * WG2 的识别输入就是「32 设备像素门槛采样出来的点」直接过 18° 合并，
         * 中间没有等距化、也没有滑动平均。InputPlus 以前多做了 Resample + Smooth 两件事，
         * 删掉是为了让"你画什么"和"模板是什么"严格同源 —— 平滑会把直角磨圆、
         * 重采样会把短手势的折点摊平，两边一起偏之后阈值就没法对着 WG2 校准了。
         * （那边现在的 Dejitter 不是"平滑"：它是把上游采点阶段本来就抹掉的抖动补回来，
         *  位置不同、等价。）
         *
         * 将来真要加平滑，**加在 GestureEngine.StrokeOf 里，别加在这里**：
         * 模板和手绘必须过同一个函数。只平滑手绘这一侧，就会变成"干净直线 vs 抖动模板"，
         * 距离反而更大；而且这里动的是交出去的点、跟屏幕显示的点是两套，
         * "比对形状用的点"和"显示用的点"一旦分叉，阈值就更对不上了。 */

        /* 不是录制、也不是松手结算：这是滚轮在跟踪中途按到了动作，
         * 只停止这一笔并保留一下名称。以前这里会误走录制分支。 */
        if (!execute && !recording)
        {
            /* 这一笔到此结束。顺序照抄 WG2：先换"未识别"配色（A/T.cs:506），
             * 再让这一帧合成出去，最后才清空+隐藏（:511 的归零）。
             * 以前这里是 Ui(ClearTrail) 紧跟 HideOverlay(0)，两件事同一拍 ——
             * 用户看到的是"划完凭空消失"，而 WG2 会先灰一下。 */
            Ui(() =>
            {
                _overlayHost?.MarkUnrecognized();
                if (string.IsNullOrWhiteSpace(keepOverlayFor))
                {
                    /* 投到 Render 优先级：同一拍里改色 + 隐藏，WPF 只会提交最终状态。
                     *
                     * ★ TD-08：以前这里拿的是 `_overlay.Dispatcher` —— 每台屏一个窗口
                     * 之后"那一个 Dispatcher"不再存在（所有覆盖窗口都建在界面线程的
                     * 同一个 Dispatcher 上），直接投界面线程即可；分派到哪台屏由 host 决定。 */
                    if (Application.Current is { } app)
                    {
                        app.Dispatcher.BeginInvoke(
                            System.Windows.Threading.DispatcherPriority.Render,
                            new Action(() => HideOverlay(0)));
                    }
                }
                else
                {
                    ShowLabel(keepOverlayFor!, px, py);
                }
            });
            return;
        }

        /* 多步手势：把最后一段也收进来，再跟 Steps 逐项比。 */
        var steps = new List<GestureStep>();
        if (_multiExpected)
        {
            lock (_gate)
            {
                CloseStepLocked(px, py, opts.MinMove);
                steps.AddRange(_stepsDrawn);
                _stepsDrawn.Clear();
                _multiExpected = false;
            }
        }

        MouseGesture? hit = null;
        double score = 1;
        /* 借用了刚落脚的角时，路径第一步是那个角（上游 A/K.cs:318 的 A_f11.A(ec, pos)）。 */
        int startMask = _startZoneOverride != 0 ? _startZoneOverride : StartZoneMask(points);
        bool desktop = _specialDesktop, taskbar = _specialTaskbar;
        if (execute)
        {
            if (steps.Count >= 2)
                (hit, score) = PickSteps(Settings(), vk, app, steps, opts, desktop, taskbar);

            if (hit == null && extent >= opts.MinMove)
                (hit, score) = PickStroke(Settings(), vk, app, points, opts, startMask, desktop, taskbar);

            /* 沿边移动：整条都贴着同一条边 → 那是「贴边手势」。 */
            if (hit == null && extent >= opts.MinMove)
                (hit, score) = PickEdge(Settings(), vk, app, points, opts, desktop, taskbar);

            if (hit == null && extent < opts.MinMove && corner != null)
                hit = corner;

            if (hit == null && extent < opts.MinMove)
            {
                /* 中键菜单（路径 B）：中键手势没成笔 —— 先问菜单要不要接手。
                 * 接手了就**不要**补发原生中键：否则用户会同时得到一次自动滚动和一份菜单
                 * （这就是任务书里那句"不然用户会同时看到一次原生中键加一个菜单"）。 */
                if (MiddleMenuInterceptsTap(vk, px, py, wasInjected, middleTap)) return;

                AttachDiag($"  -> 没成笔：补发一次 vk=0x{vk:X2}（extent={extent:0.0}，MinMove={opts.MinMove}）");

                /* 没画出形状 → 用户只是想点一下。走统一入口补发（见 QueueReplayTap）：
                 * 静默期、贴边连点记账、线程池发送、补发自检都在那里面 ——
                 * 以前这里和各处各写一份，"少补发一条路"就是右键失效。 */
                QueueReplayTap(vk);
            }
            else if (hit == null)
            {
                /* 画了、但没认出任何手势，而且已经超过点击门槛 → 既不执行也不补发。
                 * 记一行：用户报"右键点了没反应"时，先看是不是走了这条（多半是手抖超过 MinMove）。 */
                AttachDiag($"  -> 笔画没认出来，未补发：vk=0x{vk:X2} extent={extent:0.0} MinMove={opts.MinMove}");
            }
        }
        else
        {
            // 录制模式：把轨迹交回界面，不执行
            Action<MouseGesture>? done;
            lock (_gate)
            {
                done = _recordDone;
                _recordDone = null;
                IsRecording = false;
            }
            /* 落库前过一遍轨迹校正：存下来的就是"校正后的那一笔"，以后回放、缩略图、
             * 以及识别都统一用它 —— 用户看到的就是校正后的样子。
             * 判定那一侧不在这里校正：GestureEngine.StrokeOf 里两侧已经统一过了一次，
             * 两个入口都做就成了双重校正。 */
            var canonical = StrokeCanonicalizer.Canonicalize(points);
            var recorded = new MouseGesture
            {
                Id = MouseGesture.NewId(),
                Button = GestureButtons.FromVk(vk),
                /* 录到的组合键（没有就是空串）：它参与手势身份，去重时必须能区分开。 */
                Chord = _recordChordVk != 0 ? GestureButtons.FromVk(_recordChordVk) : "",
                Kind = "stroke",
                Path = GestureMath.ToFlat(GestureMath.Normalize(canonical)),
                Pattern = GesturePattern.FromPoints(
                    canonical, opts.ActivationDistance, opts.TurnTolerance, opts.MaxTurnDistance)
            };
            GestureTrace.Write($"录制完成：{recorded.Button} {recorded.Pattern} 组合键=[{recorded.Chord}]");
            _recordChordVk = 0;
            HideOverlay(0);
            try { done?.Invoke(recorded); }
            catch (Exception ex) { CoreLog.Swallow(ex, "手势录制回调"); }
            return;
        }

        if (hit != null)
        {
            /* 有"同形状、带组合键"的另一条（右键 ↓← 与 右键 ↓←+左键 这种）：
             * 松手先别执行，挂 ChordGraceMs 等下一下子键 —— 否则组合那条永远轮不到。 */
            if (AwaitChordPlanned(HasChordTwin(Settings(), vk, app, points, opts), hit, extent, opts.MinMove))
            {
                ArmChordWindow(hit, points, vk, app, px, py, score);
                return;
            }

            /* 松手结算模式：画的过程中方框一直在（预览），用户松手 → 执行动作，
             * 名称换成「已执行」配色再淡出（见 FinishHit / SettleOverlay）。 */
            FinishHit(hit, px, py, score);
        }
        else
        {
            /* ★ v1.7.122：未识别也**同帧清空**，屏幕上什么都不留 —— 退回上游。
             *
             * 上游在抬起回调里**无条件** `A_f3.D()`（清轨迹）+ `e()`（停名称停留）：
             *   · `A/T.cs:492-496` —— 抬起事件 `A_f7` 的唯一处理就是这两句；
             *   · `A/T.cs:509-514` —— 未识别（intent == null）时名称框
             *     `a(!(intent==null | flag3) ? 1 : 0)` 直接归零，连字都不写；
             * 也就是说：**认出来**和**没认出来**，抬起那一拍屏幕上都只剩"已执行"的名称框
             * （未识别时连名称框都没有），轨迹一律不留。
             *
             * 我们此前在这里 `ShowUnrecognized` + `UnrecognizedHoldMs(250)`：
             * 轨迹变灰 + 「未识别」三个字一起挂 250ms。那是 v1.7.17 按用户要求
             * 加回来的**项目增量**（v1.7.8 曾照抄上游删干净），代价正是用户这次报的
             * "松手了线还赖在屏幕上"。250ms 是肉眼明显能看出的一档，和上游的 0 差得出来。
             *
             * 「灰色 + 一句话」这套笔**没有删**：按住超时（8 秒）那条还用它
             * （见 ShowHoldTimeout → ShowGrayFlash），那条属于上游没有的增量功能，
             * 用户 2026-12-04 明确要求过。 */
            HideOverlay(UnrecognizedHoldMs);
            if (extent >= opts.MinMove)
            {
                /* 未命中的原因必须写在明处（v1.7.105）：
                 * 原来只有一句「偏差 1.000」，读不出是"形状差 0.06"还是
                 * "折点数差 40 倍根本没比"——这两种的处置完全不同。
                 * 代价只在未命中这一笔上多跑一遍候选，命中路径不经过这里。 */
                string why = "";
                try
                {
                    var bucket = Candidates(Settings(), vk, app, includeWheel: false, _specialDesktop, _specialTaskbar)
                        .Where(g => g.Kind == "stroke").ToList();
                    why = "；" + GestureEngine.Explain(bucket, points, opts);
                }
                catch (Exception ex) { CoreLog.Swallow(ex, "手势未命中说明"); }
                CoreLog.Info($"手势未命中（偏差 {score:0.000}）{why}");
                GestureTrace.Write($"未命中明细：偏差={score:0.000} extent={extent:0.0} 点数={points.Count}{why}");
            }
        }
    }

    /// <summary>
    /// 松手命中：立刻执行动作，名称换「已执行」配色再收掉。
    /// </summary>
    private void FinishHit(MouseGesture hit, double px, double py, double score)
    {
        Execute(hit, px, py);
        SettleOverlay(hit, px, py);
        CoreLog.Info($"手势命中：{hit.Title(ActionCatalogTitle(hit))}（偏差 {score:0.000}）");
    }

    /// <summary>
    /// 立即执行（画到一半就命中）：动作当场下去，画面也**当场收**。
    /// 调用点在 UI 线程（轮询回调），这里直接碰覆盖层。
    ///
    /// ★ v1.7.112：退回上游行为。上游 <c>A/T.cs:497-527</c> 在识别到意图的那一刻
    /// 就把这一笔结算掉 —— 收轨迹、名称框按 FadeOutExecuted 淡出，没有"等松手"。
    /// 这里以前是 v1.7.11 那套「手指还按着就不许收」（`_immediateHoldVk` + 看门狗 +
    /// `HideOverlay` 的门），用户 2026-12-08 要求与上游一致，整套机制已删除。
    ///
    /// ⚠ 抬起仍然要吞（`_swallowUpVk`，在 ApplyImmediate 里设）—— 否则前台会收到
    /// 一个没有配对的 MouseUp。这跟"画面留多久"是两件事，别顺手一起删了。
    /// </summary>
    private void ImmediateHit(MouseGesture hit, double px, double py, double score)
    {
        Execute(hit, px, py);
        /* immediate: true —— 这一笔是「识别即执行」，走上游 A/T.cs:519 那一档淡出
         * （关掉「执行后淡出」时停 250ms；松手才执行的走 :540 的 50ms）。 */
        SettleOverlay(hit, px, py, immediate: true);
        CoreLog.Info($"手势立即执行：{hit.Title(ActionCatalogTitle(hit))}（偏差 {score:0.000}）");
    }

    private void Execute(MouseGesture g, double px, double py)
    {
        if (string.IsNullOrWhiteSpace(g.Action)) return;

        /* 练习模式（引导页「试一试」）：只报「认出来了」，**一个动作都不发**。
         *
         * 为什么挡在这里而不是别处：Execute 是所有执行路径的唯一出口 ——
         * 松手命中（FinishHit）、立即执行（ImmediateHit）、组合手势（TryChord）
         * 最后都走到这一行（见下面 UseCount 那段注释）。挡在出口就等于全挡，
         * 不会漏掉"画到一半就执行"那条立即执行的路径。
         *
         * 也不记 UseCount / LastUsed：练习的这一笔不该算进"用过几次"，
         * 否则用户刚装完软件，手势表里的排序就被一次试用污染了。 */
        if (!ShouldFireAction(_practiceMode))
        {
            RaiseGestureRecognized(g);
            return;
        }

        /* 使用次数：去重时"保留最有用的那一条"就靠它（见 GestureIdentity.RemoveDuplicates）。
         *
         * 记在这里，因为 Execute 是**所有执行路径的唯一出口**：松手命中（FinishHit）、
         * 立即执行（ImmediateHit）、组合手势（TryChord）最后都走到这一行；
         * 记在识别处会把"认出来但因为限流/暂停没执行"也算成用过。
         * 只在内存里 +1，落盘交给既有的保存时机（退出/改设置），不额外写盘。 */
        g.UseCount++;
        g.LastUsed = DateTime.Now;
        RaiseGestureRecognized(g);
        string action = g.Action;
        string arg = g.Arg;
        /* 老配置里可能残留上一个动作的参数（例如从 sendKeys 换成“直接搜索”）。
         * 不需要参数的动作必须把 Arg 清掉，否则 SearchSelection 会把残留串
         * 当成“显式关键词”，反而搜不到当前选中的文字。 */
        if (_host.Actions.Get(action) is { NeedsArg: false } actionInfo && actionInfo.Id != "customKey") arg = "";

        IntPtr target;
        lock (_gate)
        {
            target = _targetWindow;
            _targetWindow = IntPtr.Zero;
        }

        Interlocked.Exchange(ref _gestureSuppressUntil, Environment.TickCount64 + 700);

        Ui(() =>
        {
            void Run()
            {
                /* 现场：**真正发动作的那一瞬**前台是谁。
                 *
                 * 用户报「手势触发了、绑定的功能却没生效」（2026-11-30 12:53:56 的「退出」
                 * → Ctrl+W → 浏览器标签页没关）：判定和动作执行都有日志，唯独"键落到了
                 * 哪个程序上"没有 —— 而 customKey 的效果完全取决于前台是谁。
                 * 这一行必须在 InvokeAction **之前**取，因为动作自己会弹提示/抢前台，
                 * 事后取到的就不是收件人了。 */
                try
                {
                    GestureTrace.Write($"执行 {action} 前台={ForegroundExe()} " +
                                       $"目标窗口={(target != IntPtr.Zero ? WindowService.ClassNameOf(target) ?? "有" : "无")} " +
                                       $"参数={arg}");
                }
                catch (Exception ex) { CoreLog.Swallow(ex, "写手势执行轨迹"); }

                /* ★ 照抄 WGestures 2 的顺序（`SendKeysCommand.Execute` → `a.H.B(query.WinId)`）：
                 * 它在**发键之前**再把目标窗口切一次前台，而不是只在检查阶段切。
                 * 为什么这一下不能省：画手势那几百毫秒里焦点可能已经变了
                 * （浮层收起的动画、上一笔动作的提示条、系统弹出），
                 * 而快捷键型动作是发给"此刻的前台"的 —— 切晚了就等于发给别人。
                 * 上面那次 Activate 只决定"要不要投递到输入队列"，这一次才是"发给谁"。 */
                if (target != IntPtr.Zero)
                {
                    try { WindowService.Activate(target); }
                    catch (Exception ex) { CoreLog.Swallow(ex, "发键前再切一次目标窗口"); }
                }

                /* 手势名字松手时就浮在屏幕上了（「关闭」），动作再补一条
                 * 「已发送 Ctrl+W（未绑定应用，发给当前窗口）」等于同一件事说第二遍。
                 * 这一段里只放失败提示过去，成功的全部省掉。 */
                using (_host.QuietSuccess())
                {
                    try { _host.InvokeAction(action, arg); }
                    catch (Exception ex) { CoreLog.Swallow(ex, "执行手势动作"); }
                }

                /* 事后一眼：键到底进了哪个程序。和上面那行配对看，
                 * 就能分出"切不过去"（前后都是旧窗口）和"发了但程序不认"（前后都是目标）。 */
                try { GestureTrace.Write($"执行完 {action} 前台={ForegroundExe()}"); }
                catch (Exception ex) { CoreLog.Swallow(ex, "写手势执行轨迹"); }
            }

            /* 先切窗口再发键：快捷键型动作（Ctrl+W / Ctrl+C …）落在焦点窗口上，
             * 而画手势时那颗按键被我们吞了，焦点还停在上一个窗口。切过去
             * 等一帧，让目标窗口真的拿到焦点，再发键。 */
            if (target != IntPtr.Zero)
            {
                try
                {
                    if (WindowService.Activate(target))
                    {
                        /* 切完窗口不要睡 70ms：把动作排到输入优先级队列的下一拍，
                         * 既让焦点切换落地，又满足"松手立刻生效"。 */
                        var dispatcher = System.Windows.Application.Current?.Dispatcher;
                        if (dispatcher != null)
                            dispatcher.BeginInvoke(new Action(Run), DispatcherPriority.Input);
                        else
                            Run();
                        return;
                    }
                }
                catch (Exception ex) { CoreLog.Swallow(ex, "切到手势目标窗口"); }
            }

            Run();
        });
    }

    /// <summary>
    /// 指针是不是在任务栏/托盘上。Explorer 的托盘右键菜单不认注入的右键，
    /// 所以这里不接管；直接让 Explorer 自己处理。
    /// </summary>
    private static bool IsShellTaskbarAtCursor()
    {
        try
        {
            if (!NativeMethods.GetCursorPos(out var pt)) return false;
            var hwnd = NativeMethods.WindowFromPoint(pt);
            for (int i = 0; i < 2 && hwnd != IntPtr.Zero; i++)
            {
                var sb = new StringBuilder(64);
                if (NativeMethods.GetClassName(hwnd, sb, sb.Capacity) > 0)
                {
                    string cls = sb.ToString();
                    if (cls is "Shell_TrayWnd" or "Shell_SecondaryTrayWnd"
                        or "NotifyIconOverflowWindow" or "TopLevelWindowForOverflowXamlIsland")
                        return true;
                }
                hwnd = NativeMethods.GetAncestor(hwnd, NativeMethods.GA_ROOT);
            }

            /* 任务栏自动隐藏时，指针可能落在已经缩下去的空白处，
             * WindowFromPoint 拿不到 Shell_TrayWnd；底部这条带子直接让给 Explorer。
             *
             * ★ 2026-12-15：带子的底边取**指针所在显示器**的 bottom。
             * 以前用 `GetSystemMetrics(SM_CYSCREEN)` —— 那是**主屏高度**，
             * 于是：副屏摆在上方时它整块顶部 80px 被当成任务栏；
             * 副屏比主屏矮时贴近顶部的一大片被判成任务栏；
             * 副屏比主屏高时这条带子根本不可达（真实任务栏反而判不出来）。 */
            if (RectAt(pt.X, pt.Y, out _, out _, out _, out double monBottom)
                && monBottom > 0 && pt.Y >= monBottom - 80) return true;
        }
        catch { }
        return false;
    }

    /// <summary>
    /// 指针现在是不是压在「特殊目标」上（桌面 / 任务栏）。
    /// WGestures 2 的目标树里这两项不按 exe 匹配，而是按壳窗口匹配
    /// （类名 Progman / WorkerW / Shell_TrayWnd…），所以单独判一次。
    /// </summary>
    private static (bool Desktop, bool Taskbar) SpecialTargetsAt()
    {
        bool taskbar = IsShellTaskbarAtCursor();
        bool desktop = false;
        try
        {
            if (NativeMethods.GetCursorPos(out var pt))
            {
                IntPtr hwnd = NativeMethods.WindowFromPoint(pt);
                if (hwnd != IntPtr.Zero)
                {
                    string? cls = WindowService.ClassNameOf(hwnd);
                    if (cls == null || cls is "Progman" or "WorkerW" or "SHELLDLL_DefView")
                    {
                        IntPtr root = NativeMethods.GetAncestor(hwnd, NativeMethods.GA_ROOT);
                        string? rootCls = root == IntPtr.Zero ? null : WindowService.ClassNameOf(root);
                        desktop = rootCls is "Progman" or "WorkerW";
                    }
                }
                else
                {
                    // 窗口底下什么都没有：就是桌面。
                    desktop = true;
                }
            }
        }
        catch (Exception ex) { CoreLog.Swallow(ex, "判断特殊作用目标"); }
        return (desktop, taskbar);
    }

    /// <summary>
    /// 这一笔按下的「触发方式」键，格式和 WGestures 2 的 TriggerDef 一致：
    /// 普通按下是 <c>mouse:C</c>；在屏幕边角按下是 <c>edge:V:mouse:C</c>
    /// （V 是 RectEdge/RectCorner 的位掩码，见 <see cref="Wg2Triggers.MaskOfCorner"/>）。
    /// </summary>
    internal static string TriggerKeyOf(int vk, int cornerAt)
    {
        string mouse = Wg2Triggers.MouseKeyOfVk(vk);
        if (mouse.Length == 0) return "";
        return cornerAt == 0 ? mouse : "edge:" + Wg2Triggers.MaskOfCorner(cornerAt) + ":" + mouse;
    }

    /// <summary>鼠标位置下的顶层窗口；属于本进程（设置页/浮窗）时返回 0，不去切它。</summary>
    private static IntPtr RootWindowAtCursor()
    {
        try
        {
            if (!NativeMethods.GetCursorPos(out var pt)) return IntPtr.Zero;
            var hwnd = NativeMethods.WindowFromPoint(pt);
            if (hwnd == IntPtr.Zero) return IntPtr.Zero;

            hwnd = NativeMethods.GetAncestor(hwnd, NativeMethods.GA_ROOT);
            if (hwnd == IntPtr.Zero) return IntPtr.Zero;

            NativeMethods.GetWindowThreadProcessId(hwnd, out uint pid);
            if (pid == (uint)Environment.ProcessId) return IntPtr.Zero;
            return hwnd;
        }
        catch { return IntPtr.Zero; }
    }

    private static string ActionCatalogTitle(MouseGesture g)
        => ActionCatalog.TitleOf(g.Action) ?? "";
}
