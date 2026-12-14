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
/// 手势服务里「第二颗键」那一段：按下时的组合判定 + 松手后的等待窗
/// （第一批拆分，从 <c>GestureService.cs</c> L1788–2151 切出，含 banner「松手后的组合键等待窗（v1.7.22）」）。
///
/// 一组的原因：全部是**第二颗键**的语义 —— <c>TryChord</c> / <c>TryTapChord</c> /
/// 录制态的 <c>TryRecordChord</c> 判"按下这一下算不算组合"；
/// <c>AwaitChordPlanned</c> → <c>ArmChordWindow</c> → <c>TryPendingChord</c> 是"松手后还等不等"的一条流水线。
/// 它们共用 <c>_chordGate</c> + <c>_chordWait</c> + <c>_pendingChord*</c> 一整套状态；
/// 切成两个文件等于把同一次加锁拆到两处看。
///
/// 为什么 <c>HandleRecordButton</c> 在这里（它一半是录制入口）：<c>TryRecordChord</c> 的
/// **唯一读者**就是它。拆开会让"起手距离以内按的不算组合（那是手抖）"这条规则的两个镜像
/// （<c>TryChord</c> 里的 <c>Extent &lt; ActivationDistance</c> 与 <c>TryRecordChord</c> 里的同一道门槛）
/// 分居两个文件 —— 改一处忘另一处，就是"录制出来的手势跟运行时判得不一样"。
///
/// 三条跨文件协议（改这里要看对面）：
///   · <c>_chordGate</c>：字段声明在主文件，**全部加锁点都在本文件**，别在别的文件里再锁它；
///   · <c>_chordSwallow</c>：**置值**（= 某颗键）全在本文件；**读取与清零**在主文件的鼠标按键入口
///     （抬起时 <c>_chordSwallow == vk</c> 就吞掉并清零）与 ResetActive 的收尾；
///   · <c>_swallowUpVk</c>：这是全类型共享的"吞抬起"账本，本文件只写不读 —— 写它的人还有
///     <c>Tap.cs</c>（<c>TryTap</c>）、<c>Overlay.cs</c>、<c>MiddleMenu.cs</c> 与主文件的 Hook 入口，
///     读它的只有主文件的抬起分支。改吞键规则时**必须五个文件一起看**。
/// </summary>
public sealed partial class GestureService
{
    /// <summary>
    /// 零笔画的组合手势（<c>Kind="tap"</c> + <c>Chord</c>，v1.7.120）：
    /// 按住起始键、**一笔都不划**、点一下第二颗键就触发。
    ///
    /// 典型例子是「新建」：按住右键点左键。以前这种条目在导入时被丢掉，
    /// 因为 <see cref="TryChord"/> 有一条"还没起手就按第二颗键不算组合"的护栏
    /// （那是防手抖的，见那里的注释）—— 而零笔画手势恰恰要求"没起手"。
    /// 两者用 <c>Kind</c> 分开，不是放宽那条护栏：手抖防的是"形状手势"，
    /// 不是"用户明确配了一个不划的按键组合"。
    /// </summary>
    private bool TryTapChord(AppSettings settings, int primaryVk, int chordVk, GestureOptions opts)
    {
        string button = GestureButtons.FromVk(primaryVk);
        string chordName = GestureButtons.FromVk(chordVk);
        if (button.Length == 0 || chordName.Length == 0) return false;

        string app;
        lock (_gate) app = _appPath;
        var (cx, cy) = CursorPos();
        /* 同样是"此刻指针贴着什么"，不动状态机（见 TryTap 里的说明）。 */
        int zone = ZoneAt(cx, cy);

        var hit = settings.Gestures.FirstOrDefault(
            g => TapChordMatches(g, button, chordName, zone, app, opts, _specialDesktop, _specialTaskbar));

        if (hit == null) return false;

        lock (_gate)
        {
            _active = false;
            _tracker = null;
            _cornerCandidate = null;
            _cornerFired = false;
            /* 第二颗键自己也要吞（否则前台会收到一次没有按下的 MouseUp），
             * 起始键的抬起同样吞 —— 与带笔画的组合手势同一套。 */
            _chordSwallow = chordVk;
            _swallowUpVk = primaryVk;
        }
        Execute(hit, cx, cy);
        SettleOverlay(hit, cx, cy, immediate: true);
        CoreLog.Info($"按键组合触发：{hit.Title(ActionCatalogTitle(hit))}（{button} + {chordName}）");
        GestureTrace.Write($"按键组合触发：{hit.Title(ActionCatalogTitle(hit))} {button}+{chordName}");
        return true;
    }

    /// <summary>按住 <paramref name="primaryVk"/> 时又点了 <paramref name="chordVk"/>：按组合手势处理。</summary>
    private bool TryChord(AppSettings settings, int primaryVk, int chordVk, GestureOptions opts)
    {
        string chordName = GestureButtons.FromVk(chordVk);
        if (chordName.Length == 0) return false;

        string app;
        var drawn = new List<GestureMath.Pt>();
        lock (_gate)
        {
            app = _appPath;
            drawn.AddRange(_points);
        }

        /* 还没起手就按第二颗键，不能当成组合手势：那只是用户起手时手抖带了一下别的键。
         * "起手"看指针走了多远（起手距离），不再看方向串 —— v5.13 起没有方向串判定。
         *
         * ★ v1.7.120：但有一族手势**就是**"一笔都不划"的（Kind="tap" + Chord，
         * 例如「新建 = 右键 + 左键」）。它们和"手抖"长得很像，区别只在配置里
         * 明确写了这么一条 —— 所以先问它们，问不到才按老规矩当作手抖放行。 */
        if (GestureMath.Extent(drawn) < opts.ActivationDistance)
            return TryTapChord(settings, primaryVk, chordVk, opts);

        var sameKey = Candidates(settings, primaryVk, app, includeWheel: false, _specialDesktop, _specialTaskbar, includeChords: true)
            .Where(g => string.Equals(g.Chord, chordName, StringComparison.OrdinalIgnoreCase))
            .ToList();
        if (sameKey.Count == 0) return false;

        /* 识别还是那一套：这一笔的形状和"同一颗第二键"的候选比，最像的那条就是它。
         * 通配（"*"）没有形状，跟 PickStroke 一样只当最后兜底。 */
        foreach (var g in sameKey) g.EnsurePattern();
        var shaped = sameKey.Where(g => !g.IsWildcard).ToList();
        MouseGesture? hit = shaped.Count > 0 ? GestureEngine.Match(shaped, drawn, opts).Hit : null;
        hit ??= sameKey.FirstOrDefault(g => g.IsWildcard);

        if (hit == null) return false;

        lock (_gate)
        {
            _active = false;
            _tracker = null;
            _chordSwallow = chordVk;
            /* 组合手势在第二颗键按下时就执行，此时起始键还按着。
             * 它的抬起也必须吞掉，否则系统会收到一个没有按下的 MouseUp。 */
            _swallowUpVk = primaryVk;
        }
        var (cx, cy) = CursorPos();
        Execute(hit, cx, cy);
        SettleOverlay(hit, cx, cy);
        CoreLog.Info($"组合手势命中：{hit.Title(ActionCatalogTitle(hit))}");
        return true;
    }

    /// <summary>
    /// 录制时按下**第二颗键** = 组合手势（右键画 ↓←，末尾再点一下左键）。v1.7.19
    ///
    /// 以前录制端根本不认第二颗键：它会把这颗键当成"新手势的起点"重置整笔，
    /// 于是录出来的东西和普通手势一模一样 —— 保存时被判"同样的手势已经存在"。
    /// 门槛与运行时 <see cref="TryChord"/> 一致：起手距离以内按的不算组合（那是手抖）。
    /// </summary>
    private bool TryRecordChord(int vk)
    {
        bool started;
        int primary;
        lock (_gate) { started = _active; primary = _vk; }
        if (!started || vk == primary) return false;

        string chordName = GestureButtons.FromVk(vk);
        if (chordName.Length == 0) return false;

        double extent;
        lock (_gate) extent = GestureMath.Extent(_points);
        if (extent < _host.Settings.GestureOptions.ActivationDistance) return false;

        lock (_gate) _recordChordVk = vk;
        GestureTrace.Write($"录制：记下组合键 {chordName}（主键 {GestureButtons.FromVk(primary)}，起笔距离 {extent:0}）");
        return true;
    }

    // ───────────────────── 松手后的组合键等待窗（v1.7.22） ─────────────────────

    /// <summary>
    /// 松手这一刻要不要挂组合键等待窗。纯函数，自检直接喂值 —— 规则只有三条：
    /// ① 候选里真有同形状的组合手势；② 命中的是一条笔画（角落/滚轮没有"第二颗键"的语义）；
    /// ③ 这一笔真的画开了（没成笔的点击不可能是组合手势）。
    /// </summary>
    internal static bool AwaitChordPlanned(bool hasChordTwin, MouseGesture? hit, double extent, double minMove)
        => hasChordTwin && hit is { Kind: "stroke" } && extent >= minMove;

    /// <summary>
    /// 这一笔有没有"同形状、带组合键"的另一条候选。
    ///
    /// 判据和 <see cref="TryChord"/> 一样走 <see cref="GestureEngine.Match"/>：
    /// 只要这一笔**认得出**某条组合手势（同一颗起手键 + 同一个作用目标 + 形状在阈值内），
    /// 就说明"用户可能还想补一下第二颗键"，值得等 ChordGraceMs。
    /// 通配（"*"）没有形状可比，但它的语义是"任何笔画 + 这颗键"，照样要等。
    /// </summary>
    private bool HasChordTwin(AppSettings settings, int vk, string app, List<GestureMath.Pt> points, GestureOptions opts)
    {
        var twins = Candidates(settings, vk, app, includeWheel: false, _specialDesktop, _specialTaskbar, includeChords: true)
            .Where(WaitChordFor)
            .ToList();
        if (twins.Count == 0) return false;
        if (twins.Any(g => g.IsWildcard)) return true;

        foreach (var g in twins) g.EnsurePattern();
        return GestureEngine.Match(twins, points, opts).Hit != null;
    }

    /// <summary>
    /// 这条组合手势值不值得让"普通那条"多等 300ms —— **只认用户明确勾过的**。
    ///
    /// 松手那一刻没人知道用户还会不会补第二颗键，等就必然多 0.3 秒延迟；
    /// 一条普通手势只要形状和某条组合手势像（比如「最大化 ↗」和「全屏 ↗+左键」），
    /// 就会平白变慢。所以默认不等，勾了 <see cref="MouseGesture.WaitChordAfterRelease"/> 才等。
    /// </summary>
    internal static bool WaitChordFor(MouseGesture g)
        => g != null && g.Chord.Length > 0 && g.WaitChordAfterRelease;

    /// <summary>挂上等待窗：普通那条先记着不执行，<see cref="ChordGraceMs"/> 内没下文就执行它。</summary>
    private void ArmChordWindow(MouseGesture plain, List<GestureMath.Pt> points, int vk,
        string app, double px, double py, double score)
    {
        lock (_chordGate)
        {
            _pendingChordPlain = plain;
            _pendingChordPoints = new List<GestureMath.Pt>(points);
            _pendingChordVk = vk;
            _pendingChordApp = app;
            _pendingChordX = px;
            _pendingChordY = py;
            _pendingChordScore = score;
            _pendingChordUntil = Environment.TickCount64 + ChordGraceMs;
        }

        /* 这一屏先留着：轨迹还在，用户看得见自己刚画的那一笔，也知道
         * "这一下点完才会执行"。不加这句，看门狗会按"没在跟踪"把它提前收掉。 */
        HoldOverlay(ChordGraceMs + OverlayHoldGraceMs);
        GestureTrace.Write($"组合等待：{plain.Title(ActionCatalogTitle(plain))} 松手后等 {ChordGraceMs}ms 看有没有第二颗键");
        StartChordWait();
    }

    private void StartChordWait()
    {
        Ui(() =>
        {
            _chordWait ??= new DispatcherTimer(DispatcherPriority.Background);
            _chordWait.Stop();
            _chordWait.Interval = TimeSpan.FromMilliseconds(30);
            _chordWait.Tick -= OnChordWaitTick;
            _chordWait.Tick += OnChordWaitTick;
            _chordWait.Start();
        });
    }

    private void OnChordWaitTick(object? sender, EventArgs e)
    {
        MouseGesture? plain;
        long until;
        lock (_chordGate) { plain = _pendingChordPlain; until = _pendingChordUntil; }
        if (plain == null) { try { _chordWait?.Stop(); } catch { } return; }
        if (Environment.TickCount64 < until) return;
        FirePendingPlain("等待窗到点");
    }

    /// <summary>等待窗里的第二颗键：对上了就执行组合手势并吞掉这一下；对不上就放行。</summary>
    private bool TryPendingChord(int vk)
    {
        MouseGesture? plain;
        List<GestureMath.Pt> points;
        int primary;
        string app;
        long until;
        lock (_chordGate)
        {
            plain = _pendingChordPlain;
            points = _pendingChordPoints ?? new List<GestureMath.Pt>();
            primary = _pendingChordVk;
            app = _pendingChordApp;
            until = _pendingChordUntil;
        }
        if (plain == null) return false;

        if (Environment.TickCount64 > until)
        {
            FirePendingPlain("等待窗已过");
            return false;
        }

        string chordName = GestureButtons.FromVk(vk);
        /* 同键再按一下（新手势起手）或者根本不是鼠标键：这一下和组合无关。 */
        if (chordName.Length == 0 || vk == primary)
        {
            FirePendingPlain("按的不是第二颗键");
            return false;
        }

        var settings = Settings();
        var opts = settings.GestureOptions;
        var chordCandidates = Candidates(settings, primary, app, includeWheel: false, _specialDesktop, _specialTaskbar, includeChords: true)
            .Where(g => string.Equals(g.Chord, chordName, StringComparison.OrdinalIgnoreCase))
            .ToList();

        MouseGesture? hit = null;
        if (chordCandidates.Count > 0)
        {
            foreach (var g in chordCandidates) g.EnsurePattern();
            var shaped = chordCandidates.Where(g => !g.IsWildcard).ToList();
            hit = shaped.Count > 0 ? GestureEngine.Match(shaped, points, opts).Hit : null;
            hit ??= chordCandidates.FirstOrDefault(g => g.IsWildcard);
        }

        if (hit == null)
        {
            /* 这一下不是组合手势的第二键：把普通那条照常执行掉，点击原样交给系统。 */
            FirePendingPlain("第二颗键没有对应的组合手势");
            return false;
        }

        lock (_chordGate)
        {
            _pendingChordPlain = null;
            _pendingChordPoints = new List<GestureMath.Pt>();
            _pendingChordUntil = 0;
        }
        try { _chordWait?.Stop(); } catch { }
        /* 这颗"第二键"的按下吞了，抬起也必须吞 —— 否则前台会收到一个没有按下的 MouseUp。 */
        lock (_gate) _chordSwallow = vk;

        var (cx, cy) = CursorPos();
        Execute(hit, cx, cy);
        SettleOverlay(hit, cx, cy);
        CoreLog.Info($"组合手势命中（松手后补键）：{hit.Title(ActionCatalogTitle(hit))}");
        GestureTrace.Write($"组合等待：接住第二颗键 {chordName} → {hit.Title(ActionCatalogTitle(hit))}");
        return true;
    }

    /// <summary>把等待窗里挂着的那条普通手势执行掉（等待窗到点、或被下一颗键打断）。</summary>
    private void FirePendingPlain(string reason)
    {
        MouseGesture? plain;
        double px, py, score;
        lock (_chordGate)
        {
            plain = _pendingChordPlain;
            px = _pendingChordX;
            py = _pendingChordY;
            score = _pendingChordScore;
            _pendingChordPlain = null;
            _pendingChordPoints = new List<GestureMath.Pt>();
            _pendingChordUntil = 0;
        }
        try { _chordWait?.Stop(); } catch { }
        if (plain == null) return;

        GestureTrace.Write($"组合等待：{reason} → 执行 {plain.Title(ActionCatalogTitle(plain))}");
        FinishHit(plain, px, py, score);
    }

    /// <summary>丢掉等待窗（挂起/禁用/新手势接手）：不执行、不补发。</summary>
    private void DropPendingChord()
    {
        lock (_chordGate)
        {
            _pendingChordPlain = null;
            _pendingChordPoints = new List<GestureMath.Pt>();
            _pendingChordUntil = 0;
        }
        try { _chordWait?.Stop(); } catch { }
    }

    private bool HandleRecordButton(int vk, bool down)
    {
        if (down)
        {
            /* 第二颗键 = 组合键：吞掉它，绝不重置这一笔（见 TryRecordChord）。 */
            if (TryRecordChord(vk)) return true;

            var (px, py) = CursorPos();
            lock (_gate)
            {
                _active = true;
                _vk = vk;
                _recordChordVk = 0;
                _points.Clear();
                _start = new GestureMath.Pt(px, py);
                _last = _start;
                _points.Add(_start);
                /* 采样环从"此刻"开始算：按下之前攒的点不属于这一笔（见 _moveRing）。 */
                _moveRead = Volatile.Read(ref _moveWrite);
                _startGateCrossed = false;
                _lastPushX = (int)px;
                _lastPushY = (int)py;   // G4：补点的起点基准
                var recordOpts = _host.Settings.GestureOptions;
                _tracker = new GesturePattern.Tracker(recordOpts.ActivationDistance, recordOpts.TurnTolerance, recordOpts.MaxTurnDistance);
                _tracker.Start(px, py);
            }
            var opts = _host.Settings.GestureOptions;
            BeginStrokeVisual();
            Ui(() =>
            {
                var host = EnsureOverlayHost();
                host.Begin(opts, GestureButtons.FromVk(vk));
                host.ShowPassive();
                host.AddPoint(px, py);
                StartPoll(opts);
            });
            return true;
        }

        lock (_gate)
        {
            /* 组合键自己的抬起也吞掉：只吞按下会让前台收到一个没有按下的 MouseUp。 */
            if (vk == _recordChordVk) return true;   // 只吞；清空要等 Finish 把 Chord 写进手势之后
            if (!_active || vk != _vk) return false;
        }
        Finish(execute: false);
        return true;
    }
}
