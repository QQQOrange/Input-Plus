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
/// 手势服务里「覆盖层」那一段（第一批拆分，从 <c>GestureService.cs</c> L5131–5674 切出，
/// 对应源文件 banner「覆盖层」）。
///
/// 一组的原因：全是"画什么、留多久、什么时候淡出"。它们只碰 <c>_overlayHost</c> 与几个计时字段，
/// 与识别逻辑零耦合。对外的两个出口是 <c>HoldOverlay</c> / <c>OverlayHoldActive</c>：
/// 前者的调用方在 <c>GestureService.Chord.cs</c>（等待窗要压住覆盖层）与主文件采样段，
/// 后者是自检钉看门狗规则用的纯函数。
/// </summary>
public sealed partial class GestureService
{
    // ───────────────────────── 覆盖层 ─────────────────────────

    private void Ui(Action action)
    {
        var app = Application.Current;
        if (app == null) return;
        try
        {
            if (app.Dispatcher.CheckAccess()) action();
            else app.Dispatcher.BeginInvoke(action);
        }
        catch (Exception ex) { CoreLog.Swallow(ex, "手势界面调度"); }
    }

    /// <summary>
    /// 懒建覆盖层（**每台显示器一个窗口**，见 <see cref="GestureOverlayHost"/>）。
    ///
    /// 建窗时机仍然是"第一次真的起手"：4K 上每块整屏位图 31.64 MB，托盘常驻一整天
    /// 只划两三笔的用法不该为它常驻；空闲 3 分钟没有新轨迹会整批关掉（见
    /// <see cref="CloseIdleOverlay"/>）。
    /// </summary>
    private GestureOverlayHost EnsureOverlayHost()
    {
        if (_overlayHost != null) return _overlayHost;

        /* 只能在界面线程上建：WPF 对象绑定在创建它的 Dispatcher 上。从钩子线程
         * new 出来的窗口，之后每次 Show() 都会抛线程亲和性异常，而那条异常会被
         * Ui() 吞掉 —— 表现就是"从此以后每笔手势都画得出来、但一个像素都不显示"。
         * 现在所有调用点都在 Ui() 里；这里留一道闸，越界就记日志并放弃这一次
         * （host 内部也有一道同样的闸，见 GestureOverlayHost.AssertUiThread）。 */
        if (Application.Current is { } app && !app.Dispatcher.CheckAccess())
        {
            CoreLog.Warn("[手势] 覆盖层被非界面线程创建，已忽略（轨迹这一笔不会显示）");
            throw new InvalidOperationException("GestureOverlayHost 必须在界面线程创建");
        }

        var host = new GestureOverlayHost();

        /* Closed 一定要把字段置空：EnsureOverlayHost 靠它判断"要不要重建"。
         * 空闲关闭走的就是 Close()，不置空的话下一次起手会拿到一组已销毁的窗口
         * （Show 抛 ObjectDisposedException，而它会被 Ui() 吞掉 —— 表现是"手势从此不显示"）。
         * host 在**第一块**表面关闭时把整组一起收，所以这里只需要处理一次。 */
        host.Closed += (_, _) =>
        {
            _overlayIdle.Cancel(OverlayIdleKey);
            if (ReferenceEquals(_overlayHost, host)) _overlayHost = null;
        };

        /* 可见性就是"用没用"的信号：
         *   · 任意一台屏显示 → 取消倒计时（正在用，别关）；
         *   · 全部隐藏 → 重新开始 3 分钟倒计时（一笔画完，等下一笔）。
         * 覆盖层内部的"空一帧再藏"、淡出、看门狗补藏都会落到 Hide()，
         * 而每台窗口的 IsVisibleChanged 都由 host 汇总成这一次事件，
         * 所以在这里挂一次就能覆盖全部收起路径。 */
        host.VisibilityChanged += (_, _) =>
        {
            try
            {
                if (host.AnyVisible) _overlayIdle.Cancel(OverlayIdleKey);
                else ArmOverlayIdle();
            }
            catch (Exception ex) { CoreLog.Swallow(ex, "覆盖层空闲计时"); }
        };

        _overlayHost = host;
        return host;
    }

    /// <summary>开始/重置"覆盖层空闲倒计时"（隐藏后调用）。</summary>
    private void ArmOverlayIdle()
        => _overlayIdle.Arm(OverlayIdleKey, OverlayIdleTimeout, CloseIdleOverlay);

    /// <summary>
    /// 空闲到点：把覆盖层关掉，把整屏位图还给系统。
    ///
    /// 安全阀：正在画（<see cref="IsTracking"/>）就不关 —— 倒计时理论上不会在
    /// 显示期间跑到（显示时就 Cancel 了），但"抬起丢了"这类异常路径下
    /// 窗口可能一直留着可见，宁可不关也不能把用户正在画的一笔打断。
    /// 这种情况下不重新 Arm：等这一笔真正收起时 VisibilityChanged 会再 Arm 一次。
    /// </summary>
    private void CloseIdleOverlay()
    {
        if (IsTracking) return;

        GestureOverlayHost? host = _overlayHost;
        if (host == null) return;

        /* 先把字段置空再关窗：host.Close() 会触发 Closed，那条回调里还会再置一次空
         * （看到 ReferenceEquals 失败就跳过）。置空在前还有个好处 ——
         * 关闭过程中万一有新的起手路径进来，它建的是**新** host，而不是撞上这只正在关的。 */
        _overlayHost = null;
        try
        {
            host.Close();
            MemoryTrimmer.AfterHeavyWindowClosed("手势覆盖层");
        }
        catch (Exception ex)
        {
            CoreLog.Swallow(ex, "空闲关闭手势覆盖层");
        }
    }

    /// <summary>没有轨迹的一次性触发（角落手势、角落 + 滚轮）：只闪一下名字。</summary>
    private void ShowLabelOnly(MouseGesture g, double px, double py)
    {
        if (g.HideLabel) { HideOverlay(0); return; }
        /* 建窗与显示都交给 ShowLabel 里的 Ui()：这里原来先 EnsureOverlayHost() 再 ShowLabel，
         * 而 OnWheel 跑在钩子线程上 —— 第一次走这条路会把覆盖层建在钩子线程上。 */
        ShowLabel(g.Title(ActionCatalogTitle(g)), px, py);
    }

    private void ShowTimeoutDot(double px, double py)
    {
        /* 「超时后显示此标志」关掉时，超时就只是安静地结束，屏幕什么都不画。 */
        if (!Settings().GestureOptions.ShowStartTimeoutIndicator)
        {
            HideOverlay(0);
            return;
        }
        Ui(() =>
        {
            var host = EnsureOverlayHost();
            host.ShowPassive();
            host.ShowTimeoutDot(px, py);
            /* 红点没有"下一拍收起"的定时器：它就是让人看清"起手超时了"。
             * 给它 1.5 秒的排期，到点由看门狗兜底收掉 —— 既不遮屏幕太久，
             * 也不会像以前那样 100ms 就被看门狗擦掉（等于没显示）。 */
            HoldOverlay(1500);
        });
    }

    private void ShowToast(string text, double px, double py)
    {
        Ui(() =>
        {
            var host = EnsureOverlayHost();
            host.ShowPassive();
            host.ShowLabel(text, px, py);
            HideOverlay(1600);
        });
        CoreLog.Info($"显示手势提示：{text}");
    }

    /// <param name="holdMs">
    /// 这次提示停留多久；null = 用配置里的 <see cref="LabelHoldMs"/>。
    /// 命中并执行了动作时**不走这里**（走 <see cref="SettleOverlay"/>，由覆盖层
    /// 自己的 <c>FadeOutLabel</c> 按 FadeOutExecuted 淡出），这里只剩预览 / 滚轮换层。
    /// </param>
    private void ShowLabel(string text, double px, double py, int? holdMs = null)
    {
        Ui(() =>
        {
            /* 兜底创建：立即执行/特殊路径可能还没建过覆盖层；
             * ShowLabel 以前只在覆盖层非空时显示，导致日志有名字但屏幕没有。 */
            var host = EnsureOverlayHost();
            /* 无条件重新置顶：手势动作经常紧接着激活/打开一个窗口
             * （比如 Win+E 打开资源管理器），如果只在“首次显示”时置顶，
             * 新窗口会把胶囊压到下面，用户就只看到轨迹、看不到名字。 */
            host.ShowPassive();
            /* 只留名称框，轨迹一律不留 —— WG2 的轨迹归轨迹、名称归名称：
             * 轨迹在手势结束那一刻就整条清掉（A/T.cs:115-119），
             * 名称框按 FadeOutExecuted / 停留时间自己收。 */
            host.ShowLabel(text, px, py, keepTrail: false);

            /* 动作打开的窗口可能在这一帧之后才完成激活，160ms 后再顶一次，
             * 防止资源管理器/浏览器把胶囊盖住。只顶一次，不改变窗口状态。
             *
             * 复用同一个定时器（以前每次 new 一个，频繁弹名字时会堆一串），
             * 而且回调里要再确认窗口还可见 —— 这 160ms 里名字可能已经被收掉了，
             * 这时 ShowPassive() 会把窗口重新 Show() 出来、贴上旧表面（闪第二下）。 */
            _raise ??= new DispatcherTimer(DispatcherPriority.Send)
            {
                Interval = TimeSpan.FromMilliseconds(160)
            };
            _raise.Stop();
            _raise.Tick -= OnRaiseTick;
            _raise.Tick += OnRaiseTick;
            _raise.Start();
        });
        CoreLog.Info($"显示手势名：{text}");
        /* 这段时长只决定名称框留多久：轨迹在收尾那一帧就已经清掉了
         * （见 host.ShowLabel 的 keepTrail:false），不会再出现
         * "手势画完了、线还在屏幕上挂着"的尾巴。 */
        HideOverlay(holdMs ?? LabelHoldMs(Settings().GestureOptions));
    }

    /// <summary>
    /// 没有执行动作的提示（预览、滚轮换层）名称框在屏幕上停留多久。
    ///
    /// **不包含轨迹**：轨迹在手势结束那一刻就已经清掉了（WG2 <c>A/T.cs:115-119</c>），
    /// 这条时长只决定名称框自己留多久。
    /// </summary>
    internal static int LabelHoldMs(GestureOptions opts)
        => Math.Max(1200, opts.LabelLingerMs);

    /// <summary>
    /// 按住超时（停手满 8 秒）：轨迹变灰 + 写一句「手势超时」，停
    /// <see cref="HoldTimeoutLingerMs"/> 之后再收。
    ///
    /// 用户 2026-12-04 的时序要求（原话）：「只要对应按键没有松开，该轨迹就应当持续显示；
    /// 只有当持续时间达到 8 秒后，才应提示超时并将轨迹变灰，随后再消失」。
    /// 以前 8 秒到点走的是裸 `ResetActive()` → `HideOverlay(0)`：轨迹**同一帧**消失，
    /// 屏幕上既没有"超时"两个字，也没有变灰那一帧 —— 用户只看到线自己没了。
    /// 现在先换灰色（<see cref="MarkUnrecognized"/> 那支笔），再写文字，最后按排期收
    /// （灰色这一帧必须真的合成出去，否则等于没变）。
    ///
    /// ⚠ 这是本项目**独有的增量**（上游没有超时提示），所以它不受
    /// v1.7.122 那次「未识别同帧清空」的影响 —— 别顺手一起改成 0。
    /// </summary>
    private void ShowHoldTimeout(double px, double py)
    {
        ShowGrayFlash(Loc.T("手势超时"), px, py, HoldTimeoutLingerMs);
        CoreLog.Info("手势按住超时：轨迹变灰 + 「手势超时」，稍后收起");
    }

    /// <summary>
    /// 「变灰 + 一句话」然后延迟收起 —— 现在**只有「按住超时」走这条**
    /// （v1.7.122 起「未识别」改成同帧清空，不再经过这里）。
    ///
    /// ⚠ <paramref name="holdMs"/> 必须 &gt; 0：`HideOverlay(0)` 是**同帧**硬清，
    /// 灰色与文字都来不及合成（WPF 只会提交最终状态），用户看到的还是"凭空消失"。
    /// </summary>
    private void ShowGrayFlash(string text, double px, double py, int holdMs)
    {
        Ui(() =>
        {
            var host = EnsureOverlayHost();
            host.ShowPassive();
            host.ShowUnrecognized(px, py, text);
            /* 文字与变灰的轨迹一起留、一起收（同一个定时器，见 HideOverlay）。 */
            HideOverlay(holdMs);
        });
    }

    /// <summary>
    /// 「这一笔撑满了 8 秒」的统一收尾（OnPoll 与覆盖层看门狗共用，v1.7.101）。
    ///
    /// 做三件事，顺序不能换：
    ///   1. <see cref="ResetActive"/> 但**先不擦屏**（`hideOverlay: false`）——
    ///      状态机退回空闲，屏幕上那条轨迹原样留着；
    ///   2. 把这一下按下记成「抬起要吞掉并补发一次点击」—— 按下是我们吞的，
    ///      `IsPhysicallyDown` 判不出来（同 <see cref="StrokeExpired"/> 上面那段），
    ///      按"还按着"处理才不会凭空多一次点击、也不会把这一次点击弄丢；
    ///   3. <see cref="ShowHoldTimeout"/>：变灰 + 「手势超时」→ 停一下 → 自己收。
    /// </summary>
    /// <param name="showHint">false = 这一屏有别的反馈（中键菜单接走了），按原来那样直接收。</param>
    private void ExpireStrokeOnHold(int vk, double px, double py, bool showHint = true)
    {
        GestureTrace.Write($"hold-expired: 停手满 {GestureHoldLimitMs}ms（vk=0x{vk:X2}）→ "
            + (showHint ? "变灰 + 提示，稍后收起" : "直接收起（有别的反馈接手）"));
        ResetActive(hideOverlay: false);
        if (vk != 0)
        {
            /* 抬起还没到：等它来时按"配对的那一下"吞掉并补发一次点击（见 OnButton 的 !down 分支）。 */
            Interlocked.Exchange(ref _swallowUpVk, vk);
            Interlocked.Exchange(ref _replayClickOnUpVk, vk);
        }

        if (showHint) ShowHoldTimeout(px, py);
        else HideOverlay(0);
    }

    /// <summary>
    /// 「未识别」在屏幕上停留多久：**0**（v1.7.122 起）。
    ///
    /// 上游抬起回调里只做两句（<c>A/T.cs:492-496</c>）：`A_f3.D()` 清轨迹 + `e()` 停名称停留；
    /// 未识别（intent == null）时名称框 `a(0)`（<c>:511</c>）**连字都不写**。
    /// 所以上游是"松手即空屏"，没有任何停留 —— 这里也跟着是 0。
    ///
    /// 历史（git 实证，行号见 <c>docs/analysis-gesture-2026-12-03.md</c> A.4）：
    ///   · v1.0.0（<c>8bc9380</c>）= 120ms —— 观感是"轨迹闪一下就没了"；
    ///   · v1.2.4（<c>04b6470</c>）= 整段删掉（"完全照抄 WG2"，未命中时屏幕上什么都不留）；
    ///   · v1.7.17（<c>9be3dbb</c>）= 500ms —— 恢复「变灰 + 未识别」；
    ///   · v1.7.x 某版 = 250ms —— 用户反馈"变灰后停留太久"；
    ///   · **v1.7.122 = 0** —— 用户反馈"松手了线还赖着"，要求与上游一致；
    ///     至此「未识别」不再有任何屏幕停留（同帧清空）。
    ///
    /// ⚠ 常量留在这里是**给自检钉的**：谁要是又把停留加回来，`TestGestureLabelLook`
    /// 旁边那条断言会红。产品上它只该是 0 —— `HideOverlay(0)` 就是同帧硬清。
    /// </summary>
    internal const int UnrecognizedHoldMs = 0;

    /// <summary>
    /// 「手势超时」在屏幕上停留多久（v1.7.101）。
    ///
    /// 它**不受** <see cref="UnrecognizedHoldMs"/> = 0 的影响：上游没有"按住超时"这回事，
    /// 这条提示是本项目独有的增量，用户 2026-12-04 明确要求过。留 600ms 的理由：
    ///   · 「超时」是"按住 8 秒没动"这种罕见状态，用户此刻已经等了 8 秒，
    ///     屏幕上突然变灰又立刻消失只会更困惑 —— 要留够读完三个字的时间；
    ///   · 600ms 与起始超时红点的 1.5 秒处在同一量级，不会让一条作废的轨迹赖在屏幕上。
    /// 自检会钉住「400~1000ms」这个区间。
    /// </summary>
    internal const int HoldTimeoutLingerMs = 600;

    /// <summary>
    /// 命中并执行之后覆盖层怎么收 —— WGestures 2 的「执行后淡出」：
    /// 勾了 FadeOutExecuted（默认）→ 名称换「已执行」配色，停 100ms 后消失；
    /// 没勾 → 停 250ms（立即执行那条路是 50ms，见覆盖层的 <c>FadeOutTiming</c>），
    /// 再用 250ms 缓入淡出。手势自己勾了「执行时不显示手势名称」
    /// 或者全局关了「显示手势名称」，就当场清掉，一个像素都不留。
    /// </summary>
    /// <param name="immediate">
    /// 这一笔是「识别即执行」（上游 <c>A/T.cs:519</c>）还是「松手才执行」（<c>:540</c>）。
    /// 两者只在关掉「执行后淡出」时差 200ms 的延迟 —— 上游就是不对称的，照抄。
    /// </param>
    private void SettleOverlay(MouseGesture g, double px, double py, bool immediate = false)
    {
        var opts = Settings().GestureOptions;
        if (g.HideLabel || !opts.ShowGestureName)
        {
            /* 这条手势不显示名称（或者全局关了名称）：屏幕上本来就没什么可看的，
             * 轨迹必须**松手这一拍就消失**（v1.7.25）。以前这里排了 250ms 的
             * 「停留给人看」，可那一刻屏幕上只有一条已经作废的轨迹 ——
             * 用户看到的就是"手都松了，线还赖着"。 */
            HideOverlay(0);
            return;
        }

        string title = g.Title(ActionCatalogTitle(g));
        /* ★ v1.7.123：轨迹要留到**抬起**那一拍，只有 immediate（= 还没松手）才留。
         *
         * 上游 `A/T.cs:492-496` 是清轨迹的**唯一**地方（抬起回调里的 `A_f3.D()`）；
         * 识别到意图时（`:497-527`）结算的只有名称框。我们在结算这一拍连轨迹一起清，
         * 用户看到的就是"认出来的瞬间线先没了"，比上游早一整段。
         * 松手才执行的（Finish 那条路）本来就在抬起这一拍，照旧同帧清 —— 不欠债。 */
        bool keepTrail = immediate;
        if (keepTrail) Volatile.Write(ref _trailUntilUp, 1);

        Ui(() =>
        {
            var host = EnsureOverlayHost();
            host.ShowPassive();
            host.MarkRecognized();
            host.ShowLabel(title, px, py, keepTrail: keepTrail, executed: true);
            /* 轨迹留着时**不能**走 HideOverlayFading：它淡完就 HideWhenBlank，
             * 而 HideWhenBlank 先 Clear() —— 会把轨迹一起擦掉（正是要修的那个现象）。
             * 这里只让名称框自己走完淡出（WPF 动画，与定时器无关）。 */
            if (keepTrail) host.FadeOutLabel(immediate);
        });

        if (keepTrail)
        {
            ArmTrailWatchdog();
            return;
        }

        HideOverlayFading(immediate);
    }

    /// <summary>
    /// 「立即执行后轨迹等抬起」的兜底看门狗（v1.7.123）。
    ///
    /// 正常路径是抬起那一刻自己清（<see cref="ClearTrailAtUp"/>）；这条只管
    /// **抬起丢了**的情况 —— 钩子被重装、切到安全桌面、回调抢不到状态锁，
    /// 没有它的话那条线会一直挂在屏幕上，用户只能重启。
    /// </summary>
    private void ArmTrailWatchdog()
    {
        Ui(() =>
        {
            _trailWatch ??= new DispatcherTimer(DispatcherPriority.Background);
            _trailWatch.Stop();
            _trailWatch.Interval = TimeSpan.FromMilliseconds(TrailUntilUpWatchdogMs);
            _trailWatch.Tick -= OnTrailWatchdog;
            _trailWatch.Tick += OnTrailWatchdog;
            _trailWatch.Start();
        });
    }

    private void OnTrailWatchdog(object? sender, EventArgs e)
    {
        _trailWatch?.Stop();
        if (Volatile.Read(ref _trailUntilUp) == 0) return;
        CoreLog.Info($"立即执行后 {TrailUntilUpWatchdogMs}ms 没等到抬起：兜底收起轨迹");
        ClearTrailAtUp("等抬起超时");
    }

    /// <summary>
    /// 抬起那一拍清轨迹（上游 <c>A/T.cs:492-496</c>：`A_f3.D()` + `e()`，
    /// 那句是上游**唯一**清轨迹的地方）。
    ///
    /// 名称框如果还在淡出，让它自己走完 —— 上游 `e()` 停的是"停留计时器"，
    /// 名称框的淡出动画照样跑到头。
    /// </summary>
    private void ClearTrailAtUp(string why)
    {
        if (Interlocked.Exchange(ref _trailUntilUp, 0) == 0) return;
        _trailWatch?.Stop();
        GestureTrace.Write($"抬起清轨迹（{why}）");
        Ui(() =>
        {
            if (IsTracking) return;            // 新手势已经接手这一屏：不许擦
            /* 每台屏各清自己那一截：跨屏的一笔在收尾时两台窗口都要清，
             * 否则没被清掉的那台会留着半条线赖在屏幕上。 */
            var host = _overlayHost;
            if (host == null) return;
            host.ClearTrail();
            if (!host.IsLabelVisible) host.HideWhenBlank();
        });
    }

    /// <summary>
    /// 新手势起手：先把上一笔排的「收起覆盖层」全部作废。
    ///
    /// 连着划两下时，上一笔的淡出定时器（默认 100~350ms）常常正好在第二笔
    /// 中途到点 —— 它会 Clear()+Hide()，第二笔的轨迹和名字就全没了，
    /// 而动作照常执行。所以起手这一下必须把两段定时器停掉并换一代号，
    /// 让已经排进消息队列的回调也一并失效（见 <see cref="_hideEpoch"/>）。
    ///
    /// 只在钩子线程/轮询线程上调，两个字段的 Stop 都是线程安全的：
    /// DispatcherTimer.Stop 可以从任意线程调用。
    /// </summary>
    private void BeginStrokeVisual()
    {
        Interlocked.Increment(ref _hideEpoch);
        /* 新手势接手这一屏：上一笔"等抬起清轨迹"的债当场作废 ——
         * 否则下一次抬起会把**这一笔**刚画出来的线擦掉（v1.7.123）。 */
        Volatile.Write(ref _trailUntilUp, 0);
        try { _trailWatch?.Stop(); } catch (Exception ex) { CoreLog.Swallow(ex, "停等抬起看门狗"); }
        /* 新手势接手这一屏：上一笔的"还留着给人看"的排期一律作废，
         * 否则看门狗会拿上一笔的截止时间放行，反而漏收新一笔的残留。 */
        /* 新手势接手这一屏：上一笔还挂在"组合键等待窗"里的普通手势先结算掉 ——
         * 那一笔已经画完了，用户不该因为手快而被吞掉一次动作。 */
        FirePendingPlain("新手势接手");
        Volatile.Write(ref _overlayHoldUntil, 0);
        try { _linger?.Stop(); } catch (Exception ex) { CoreLog.Swallow(ex, "停手势名称停留"); }
        try { _fade?.Stop(); } catch (Exception ex) { CoreLog.Swallow(ex, "停手势名称淡出"); }
        _lastRaiseAt = 0;
    }

    /// <summary>
    /// 立刻开始淡出名称框，淡完再清窗口（WG2 的 <c>T.cs:141-150</c>）。
    /// <paramref name="immediate"/> 透传给覆盖层，决定用 <c>A/T.cs:519</c>
    /// 还是 <c>:540</c> 那一档延迟（只在关掉「执行后淡出」时有差别）。
    /// </summary>
    private void HideOverlayFading(bool immediate = false)
    {
        _linger?.Stop();
        int epoch = Interlocked.Increment(ref _hideEpoch);
        /* 淡出最长 250+250ms：这段时间里看门狗不许插手，否则淡出会被截成 100ms
         * （FadeOutExecuted 那条 100ms 的也一样，统一按最长的算，代价只是兜底晚一点）。 */
        HoldOverlay(600);
        Ui(() =>
        {
            if (epoch != Volatile.Read(ref _hideEpoch)) return;      // 新手势已经起手，这一笔的回报作废
            /* 每台屏各排各的淡出，取最长的那一段（见 GestureOverlayHost.FadeOutLabel）：
             * 只有带着名称框的那台屏会返回 >0，其余是 0 —— 定时器按最长的设，
             * 早收会把还在淡出的那一台屏截断。 */
            int fade = _overlayHost?.FadeOutLabel(immediate) ?? 0;
            if (fade <= 0)
            {
                _overlayHost?.HideWhenBlank();
                return;
            }

            _fadeEpoch = epoch;
            _fade ??= new DispatcherTimer(DispatcherPriority.Background);
            _fade.Stop();
            _fade.Interval = TimeSpan.FromMilliseconds(fade);
            _fade.Tick -= OnFadeDone;
            _fade.Tick += OnFadeDone;
            _fade.Start();
        });
    }

    private void OnFadeDone(object? sender, EventArgs e)
    {
        _fade?.Stop();
        int epoch = _fadeEpoch;
        Ui(() =>
        {
            /* 号变了 = 新手势已经开始：这一下是上一笔的尾巴，不许碰现在的画面。 */
            if (epoch != Volatile.Read(ref _hideEpoch) || IsTracking) return;
            _overlayHost?.HideWhenBlank();
        });
    }

    private void HideOverlay(int delayMs)
    {
        GestureTrace.Write($"hide delay={delayMs} tracking={IsTracking} epoch={_hideEpoch}");

        _linger?.Stop();
        _fade?.Stop();
        int epoch = Interlocked.Increment(ref _hideEpoch);
        if (delayMs <= 0)
        {
            /* 立刻收：这一屏不再需要留给用户看，看门狗可以随时接手兜底。 */
            Volatile.Write(ref _overlayHoldUntil, 0);
            Ui(() =>
            {
                if (epoch != Volatile.Read(ref _hideEpoch) || IsTracking) return;
                _overlayHost?.HideWhenBlank();
            });
            return;
        }

        HoldOverlay(delayMs);
        /* 定时器的 Interval/Tick 都在界面线程上改：HideOverlay 有一半调用点来自
         * 钩子线程（ShowLabelOnly → ShowLabel），在那边改 Tick 事件与 UI 线程
         * 触发是并发的（Stop/Start 本身线程安全，但事件订阅不是）。 */
        Ui(() =>
        {
            _lingerEpoch = epoch;
            _linger ??= new DispatcherTimer(DispatcherPriority.Background);
            _linger.Stop();
            _linger.Interval = TimeSpan.FromMilliseconds(delayMs);
            _linger.Tick -= OnLinger;
            _linger.Tick += OnLinger;
            _linger.Start();
        });
    }

    private void OnLinger(object? sender, EventArgs e)
    {
        GestureTrace.Write($"linger fired epoch={_lingerEpoch} now={_hideEpoch} tracking={IsTracking}");
        _linger?.Stop();
        _fade?.Stop();
        int epoch = _lingerEpoch;
        Ui(() =>
        {
            if (epoch != Volatile.Read(ref _hideEpoch) || IsTracking) return;
            _overlayHost?.HideWhenBlank();
        });
    }

    /// <summary>名称框显示 160ms 后的"再顶一次"：只顶还看得见的窗口（见 ShowLabel）。</summary>
    private void OnRaiseTick(object? sender, EventArgs e)
    {
        _raise?.Stop();
        var host = _overlayHost;
        if (host is { AnyVisible: true }) host.ShowPassive();
    }

    /// <summary>
    /// 记下"这一屏还要留给用户看多久"。看门狗按这个时间放行（见 <see cref="_overlayHoldUntil"/>），
    /// 到点之后再兜底清理 —— 名字/提示的停留时长从此由各自排的 HideOverlay 说了算。
    /// </summary>
    private void HoldOverlay(int ms)
        => Volatile.Write(ref _overlayHoldUntil,
            Environment.TickCount64 + Math.Max(0, ms) + OverlayHoldGraceMs);

    /// <summary>看门狗这一刻该不该放行（纯函数，自检里钉规则用）。</summary>
    internal static bool OverlayHoldActive(long now, long holdUntil) => now < holdUntil;
}
