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
/// 手势服务的「后台预判 G1/G2」（第二批拆分，从 <c>GestureService.cs</c> L2824–3089 切出，含作者那整块 banner）。
/// 唯一带<b>后台线程</b>的一份：<c>QueuePreview</c> 把 PickStroke + MatchImmediate 丢到线程池，
/// 结论用 <c>Ui()</c> 回投界面线程；<c>_previewGen</c> 是"过期结论直接丢"的代号。
///
/// <c>_previewBusy</c> 是本批唯一"只在本文件出现"的私有字段（4 次全在本文件）。
/// 2 个 <c>lock (_gate)</c> 都在 <c>ApplyImmediate</c> 里，且都是"复核状态就退出"的三行块。
/// </summary>
public sealed partial class GestureService
{
    /* ── G1/G2：后台预判（2026-12-03）────────────────────────────────────
     *
     * 改之前：OnPoll（界面线程，8ms 一拍）里直接 `PickStroke` + `TryImmediate`，
     * 每次都要
     *     DrawnPath（整条轨迹 RDP + 归一化 + 18° 合并）
     *   + 几十条候选的 DP
     * 各跑 2~4 遍。轨迹一长（几百个点），单次就是几十毫秒 —— 界面线程被自己的
     * 预判吃满，采样定时器掉拍，反过来又丢手势点。这就是"画得越长越卡、越卡越认不出"。
     *
     * 对照 WGestures 2：它的识别在**引擎线程**上（`A/m.cs:478` 起），
     * 钩子只负责入队（`A/D.cs:207`），界面（overlay）由另一条路径驱动。
     *
     * 现在：
     *   · 界面线程只在"有新点 + 距上次满 20ms"时复制一份快照（G2），投一个后台任务；
     *   · 后台线程跑完 PickStroke + MatchImmediate，把**结论**（标题/命中/分数）回投；
     *   · 回投时用代号（generation）比对：过期的结论直接丢，绝不会拿旧结论去执行。
     *   · 上一轮还在算的时候不再投新的（`_previewBusy`）—— 队列永远只有一个元素，
     *     天然就是"最新值优先"，不需要额外队列。
     *
     * 注意：**动作执行仍然在界面线程**（ApplyImmediate），这里只搬计算。
     */
    private int _previewBusy;
    private int _previewGen;

    private void QueuePreview(int vk, string app, List<GestureMath.Pt> points, double px, double py)
    {
        if (Interlocked.CompareExchange(ref _previewBusy, 1, 0) != 0) return;
        int gen = Interlocked.Increment(ref _previewGen);

        var settings = Settings();
        var opts = settings.GestureOptions;
        /* 起手掩码在**界面线程**上算好再投出去：`_startZoneOverride` 是可变字段，
         * 后台线程自己读会和"下一笔已经起手"赛跑。 */
        int startMask = _startZoneOverride != 0 ? _startZoneOverride : StartZoneMask(points);
        /* 特殊目标同理：按下那一拍定死，别让后台线程再问一次"指针在哪"。 */
        bool desktop = _specialDesktop, taskbar = _specialTaskbar;
        System.Threading.ThreadPool.UnsafeQueueUserWorkItem(_ =>
        {
            MouseGesture? preview = null;
            MouseGesture? immediate = null;
            double score = 1;
            try
            {
                if (GestureMath.Extent(points) >= opts.MinMove)
                {
                    preview = PickStroke(settings, vk, app, points, opts, startMask, desktop, taskbar).Hit;
                    var (ih, isc) = MatchImmediate(settings, vk, app, points, opts, desktop, taskbar);
                    if (ih != null) { immediate = ih; score = isc; }
                }
            }
            catch (Exception ex) { CoreLog.Swallow(ex, "后台手势预判"); }
            finally
            {
                Interlocked.Exchange(ref _previewBusy, 0);
            }

            /* 回投。代号在界面线程侧比对，过期直接丢。 */
            Ui(() =>
            {
                try
                {
                    if (gen != Volatile.Read(ref _previewGen)) return;
                    /* 标题在**界面线程**上算：它要读动作目录与语言包，
                     * 不是纯计算 —— 不该在后台线程碰。 */
                    string? title = preview?.Title(ActionCatalogTitle(preview));
                    /* 「名字显不显示」和「认没认出来」是两件事，上游也是分开的：
                     * 换色（A/T.cs:506）在 if 外面，关掉名称照样换色；
                     * 名字才受 `A_f.D()`（= 显示手势名称）与 `intent.DontShowName` 两道闸。 */
                    bool showName = title != null && opts.ShowGestureName && !preview!.HideLabel;
                    ApplyPreviewTitle(title, showName, px, py);
                    if (immediate != null) ApplyImmediate(vk, immediate, score, px, py);
                }
                catch (Exception ex) { CoreLog.Swallow(ex, "应用后台预判结果"); }
            });
        }, null);
    }

    /// <summary>
    /// 把后台算好的"现在最像哪条"落到覆盖层上（G1）。**只在界面线程调用**。
    ///
    /// ★ v1.7.113：这里**要切色**，而且两个方向都切 —— 上游 `A/T.cs:506` 就是
    /// <c>A_f.A_f3.A(gestureIntent != null ? c() : C())</c>：意图一来换「已识别」色，
    /// 意图没了退回「未识别」色，每一次识别事件都重算，不是"一次性"。
    ///
    /// 2026-12-04 把这一行删掉过一次，注释里的前提是错的：它说
    /// "`PickStroke` 只要够 MinMove（30px）就一定给出最像的那一条"。实际不是 ——
    /// <see cref="GestureEngineAdapter.Match"/> 判两件事：距离必须 **≤ 阈值**（`bestDistance > threshold`
    /// 直接返回 null），且与次佳的差距要超过容差（"两条都像"也不给结论）。
    /// 所以"预览出名字" ⟺ "真的认出来了"，与上游的意图判定是同一套刻度。
    ///
    /// v1.7.112 只留了 <see cref="SettleOverlay"/> 里那一次切色，而那一拍 `keepTrail:false`
    /// 把轨迹同帧清空 —— 结果是**颜色一次都没变**（起手灰、收笔还是灰），
    /// 用户 2026-12-08 报的就是这个。现在切回预览阶段：
    ///   · 画出阈值之前 → 灰（`Begin`）；
    ///   · 认出来的那一刻 → 换配置色，整条线一起换（只有一个 Path，与上游一致）；
    ///   · 继续画到不像了 → 名字撤掉，颜色跟着退回灰；
    ///   · 松手结算 → 名称框换「已执行」配色，轨迹同帧清空。
    /// </summary>
    private void ApplyPreviewTitle(string? title, bool showName, double px, double py)
    {
        switch (ClassifyPreviewTitle(title, _previewTitle))
        {
            case PreviewTitleStep.Ignore:
                return;

            /* 认出来的结论又没了（继续画、形状跑偏）：名字撤掉，颜色退回「正在画」的灰。
             * 上游同样会退 —— 只有 intent 非空才用 c()。 */
            case PreviewTitleStep.RevertToPending:
                _previewTitle = "";
                if (_overlayHost != null) ApplyPreviewStep(_overlayHost, PreviewTitleStep.RevertToPending, null, showName, px, py);
                return;

            default:
                _previewTitle = title!;
                ApplyPreviewStep(EnsureOverlayHost(), PreviewTitleStep.Show, title, showName, px, py);
                return;
        }
    }

    /// <summary>「预览标题」这一步该做什么 —— 纯函数，自检直接盯这四个格子。</summary>
    internal enum PreviewTitleStep
    {
        /// <summary>标题没变（或本来就没标题）：不动。</summary>
        Ignore,
        /// <summary>刚认出来 / 换成另一条：换「已识别」色 + 摆名字。</summary>
        Show,
        /// <summary>认出来的结论又没了：撤名字 + 退回「正在画」的灰。</summary>
        RevertToPending
    }

    internal static PreviewTitleStep ClassifyPreviewTitle(string? title, string previous)
    {
        if (string.IsNullOrEmpty(title))
            return previous.Length == 0 ? PreviewTitleStep.Ignore : PreviewTitleStep.RevertToPending;
        return title == previous ? PreviewTitleStep.Ignore : PreviewTitleStep.Show;
    }

    /// <summary>
    /// 把「预览标题」这一步落到覆盖层上（**只在界面线程**）。
    ///
    /// 单独抽成静态方法，是为了让自检能直接喂一个真覆盖层实例、断言颜色真的变了 ——
    /// 这一行（<c>MarkRecognized</c>）2026-12-04 被当成"起手就红"的元凶删过一次，
    /// 结果 v1.7.112 变成"从头到尾都灰"，两次都是**没人能测到这条接线**。
    ///
    /// ★ TD-08：参数从"一个窗口"改成 <see cref="GestureOverlayHost"/>。为什么不是
    /// "对当前窗口操作"：这一步要做**两件互不相同的事** ——
    ///   · 换色必须落到**所有**窗口（轨迹横跨两台屏时，整条线要一起变色）；
    ///   · 摆名字必须只落到**点所在那台屏**的窗口（一块屏上不能出现两个名字）。
    /// 只传一个窗口的话，调用方就得先在外面算出"这是哪台屏"，那正是
    /// <see cref="GestureOverlayHost.PickMonitor"/> 的活；让 host 自己分派，
    /// 判据与落地在同一个地方，不会出现"算对了但传错了窗口"。
    /// 自检里用 <see cref="GestureOverlayHost.ForTest(IOverlaySurface)"/> 把单个真窗口
    /// 包成单屏 host，这条接线照样能被钉住。
    /// </summary>
    internal static void ApplyPreviewStep(
        GestureOverlayHost host, PreviewTitleStep step, string? title, bool showName, double px, double py)
    {
        switch (step)
        {
            case PreviewTitleStep.RevertToPending:
                host.HideLabelOnly();
                host.MarkUnrecognized();
                break;

            case PreviewTitleStep.Show:
                host.ShowPassive();
                /* 先换色再摆名字：ShowLabel 只重算名称框的尺寸与位置，不动轨迹笔刷。 */
                host.MarkRecognized();
                /* 名称可以被「显示手势名称」/ 手势自己的「不显示名称」关掉，但**颜色不受影响** ——
                 * 上游 A/T.cs:506 的换色在 if 外面。 */
                if (showName) host.ShowLabel(title!, px, py, keepTrail: true);
                else host.HideLabelOnly();
                break;
        }
    }

    /// <summary>
    /// 「立即执行」那一档的匹配（G1，纯计算、可在后台线程跑）。
    ///
    /// 从 <see cref="TryImmediate"/> 里原样抽出来的：候选分桶、只留 `Immediate`、
    /// 更严的阈值、通配只认形状。**不做任何状态判断、不执行动作** ——
    /// 那些留在 <see cref="ApplyImmediate"/>（界面线程）。
    /// </summary>
    private static (MouseGesture? Hit, double Score) MatchImmediate(
        AppSettings settings, int vk, string app, List<GestureMath.Pt> points, GestureOptions opts,
        bool desktop = false, bool taskbar = false)
    {
        if (GestureMath.Extent(points) < opts.MinMove) return (null, 1);

        var strokes = Candidates(settings, vk, app, includeWheel: false, desktop, taskbar)
            .Where(g => g.Kind == "stroke")
            .ToList();
        if (strokes.Count == 0) return (null, 1);
        foreach (var g in strokes) g.EnsurePattern();

        strokes = strokes.Where(g => g.Immediate).ToList();
        if (strokes.Count == 0) return (null, 1);

        var scoped = strokes.Where(g => !string.IsNullOrWhiteSpace(g.AppPath)).ToList();
        var global = strokes.Where(g => string.IsNullOrWhiteSpace(g.AppPath)).ToList();

        MouseGesture? hit = null;
        double score = 1;

        /* 立即执行要更保守：WGestures 引擎的阈值再收紧一档、对"两条都像"零容忍
         * —— 画到一半猜错就是误触发。 */
        var (immediateHit, immediateScore) = GestureEngineAdapter.Match(scoped, points, opts, immediate: true);
        if (immediateHit == null)
            (immediateHit, immediateScore) = GestureEngineAdapter.Match(global, points, opts, immediate: true);
        if (immediateHit != null) { hit = immediateHit; score = immediateScore; }

        /* 通配手势只认形状真正匹配的，不能像 PickStroke 那样兜底取第一条：
         * 画到一半就执行，猜错一次就是误触发。没存过轨迹的通配（纯 "*"）
         * 在这里不参与 —— 它没有形状可比，画到一半时无从判断"猜对没猜对"。 */
        if (hit == null)
        {
            foreach (var bucket in new[] { scoped, global })
            {
                var wild = bucket.Where(g => g.IsWildcard && GestureEngineAdapter.CanMatch(g)).ToList();
                if (wild.Count == 0) continue;
                var (candidate, matchScore) = GestureEngineAdapter.Match(wild, points, opts, immediate: true);
                if (candidate != null) { hit = candidate; score = matchScore; break; }
            }
        }

        return (hit, score);
    }

    /// <summary>
    /// 把后台算出来的"立即执行"落到状态上并执行动作（G1）。**只在界面线程调用**。
    /// 判定条件与抽取前一模一样：状态可能已经被抬起/超时抢先改掉。
    /// </summary>
    private bool ApplyImmediate(int vk, MouseGesture hit, double score, double px, double py)
    {
        if (hit == null) return false;

        lock (_gate)
        {
            if (!_active || _vk != vk) return false;
        }

        /* 先记下“这次抬起要吞”，再复核状态：抬起可能刚好抢先跑完 Finish。 */
        Interlocked.Exchange(ref _swallowUpVk, vk);
        lock (_gate)
        {
            if (!_active || _vk != vk)
            {
                Interlocked.Exchange(ref _swallowUpVk, 0);
                return false;
            }
            _active = false;
            _activeInjected = false;
            _tracker = null;
            _cornerCandidate = null;
            _points.Clear();
        }
        _poll?.Stop();

        /* 立即执行模式：命令当场下去，画面也**当场收** ——
         * 对齐上游 A/T.cs:497-527（识别到就结算，不等松手）。v1.7.112 之前
         * 这里是把"等松手再收"记进 _immediateHoldVk，那套机制已删除。
         * 抬起仍然要吞：那由上面的 `_swallowUpVk` 负责，跟画面留多久是两件事。 */
        ImmediateHit(hit, px, py, score);
        return true;
    }
}
