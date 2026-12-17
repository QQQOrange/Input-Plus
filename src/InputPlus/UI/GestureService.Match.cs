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
/// 手势服务里「打分与候选筛选」那一段（第一批拆分，从 <c>GestureService.cs</c> L4556–5128 切出，
/// 对应源文件 banner「多步 / 贴边 / 双击角落（v1.5.0）」）。
///
/// 一组的原因：这一整节回答的是"这一笔最像哪条手势" —— 距离、作用域、模板、贴着哪条边、
/// 落在哪个角、是不是同一个程序、最终发给哪个窗口。它们之间密集互调，对外只有少数几个入口，
/// 整节搬是唯一不制造碎片的切法。
///
/// <c>_keysDown</c> 在这里声明、在主文件的按键入口读写（跨文件字段，partial 合法）。
/// <c>Settings()</c> **故意留在主文件**：22 个调用点里 20 个不在本节，留在这儿是纯反向噪声。
/// </summary>
public sealed partial class GestureService
{
    // ───────────────────────── 多步 / 贴边 / 双击角落（v1.5.0） ─────────────────────────

    /* 多步手势里的「按一组键」：钩子把每个按键旁观着报过来，这里攒成一步。
     * 只记修饰键之外的键 —— 单按 ctrl 不算一步。 */
    private readonly List<int> _keysDown = new();

    private static bool IsModifierVk(int vk) => vk is 0x10 or 0x11 or 0x12 or 0x5B or 0x5C
        or 0xA0 or 0xA1 or 0xA2 or 0xA3 or 0xA4 or 0xA5;

    /// <summary>把按住的键拼成 ctrl+shift+k 这种写法（认不出的键返回空串）。</summary>
    private static string ComboText(IEnumerable<int> down)
    {
        bool ctrl = false, shift = false, alt = false, win = false;
        int main = 0;

        foreach (int vk in down)
        {
            switch (vk)
            {
                case 0x11: case 0xA2: case 0xA3: ctrl = true; break;
                case 0x10: case 0xA0: case 0xA1: shift = true; break;
                case 0x12: case 0xA4: case 0xA5: alt = true; break;
                case 0x5B: case 0x5C: win = true; break;
                default: main = vk; break;
            }
        }

        if (main == 0) return "";
        string name = KeyName.NameOf(main) ?? "";
        if (name.Length == 0) return "";

        var parts = new List<string>(5);
        if (ctrl) parts.Add("ctrl");
        if (shift) parts.Add("shift");
        if (alt) parts.Add("alt");
        if (win) parts.Add("win");
        parts.Add(name);

        CustomKeyRunner.TryNormalize(string.Join("+", parts), out string canonical, out _);
        return canonical.Length > 0 ? canonical : string.Join("+", parts);
    }

    /// <summary>
    /// 按键旁观：多步手势正在等「按一组键」时，把松手的那一组记成一步。
    ///
    /// 不吞键 —— 多步手势是"看着你操作"，不是"接管你的键盘"：
    /// 被按的那组键该发到哪里还是发到哪里（旧版手势引擎的多步手势也是这个行为）。
    /// </summary>
    private void OnKeySeen(int vk, bool down, bool injected)
    {
        if (injected) return;

        lock (_gate)
        {
            if (down)
            {
                if (!_keysDown.Contains(vk)) _keysDown.Add(vk);
                return;
            }

            bool was = _keysDown.Remove(vk);
            if (!_active || !_multiExpected) return;
            if (!was || IsModifierVk(vk)) return;

            /* 松手才算"按完了这一组"：先按住 ctrl 再按 a，松 a 时才成步。 */
            string combo = ComboText(_keysDown.Concat(new[] { vk }));
            if (combo.Length == 0) return;

            if (_stepsDrawn.Count < GestureStep.MaxSteps)
                _stepsDrawn.Add(new GestureStep { Kind = "key", Key = combo });
            _segStart = _points.Count;
        }
    }

    /// <summary>把当前待识别的一小段切成一步（锁内调用，只碰字段不算界面）。</summary>
    private void CloseStepLocked(double px, double py, int minMove)
    {
        if (_points.Count - _segStart < 2) return;

        var seg = new List<GestureMath.Pt>(_points.Count - _segStart);
        for (int i = _segStart; i < _points.Count; i++) seg.Add(_points[i]);
        _segStart = _points.Count;

        double extent = GestureMath.Extent(seg);
        if (extent < 1) return;

        var opts = Settings().GestureOptions;
        int corner = CornerAt(px, py, opts.CornerSize);
        int edge = EdgeAt(px, py, opts.EdgeSize);

        GestureStep step;
        if (extent < minMove && corner != 0)
        {
            step = new GestureStep { Kind = "corner", Corner = corner };
        }
        else if (extent >= minMove && edge != 0 && HugsEdge(seg, edge, opts.EdgeSize))
        {
            step = new GestureStep { Kind = "edge", Edge = edge };
        }
        else if (extent >= minMove)
        {
            step = new GestureStep
            {
                Kind = "stroke",
                /* 多步手势的每一小段也存校正后的形状（同一条入口规则）。 */
                Path = GestureMath.ToFlat(GestureMath.Normalize(StrokeCanonicalizer.Canonicalize(seg)))
            };
        }
        else
        {
            return;   // 太短、也不在角上：当手抖丢掉
        }

        if (_stepsDrawn.Count < GestureStep.MaxSteps) _stepsDrawn.Add(step);
        /* ⚠ 这里**绝不能清覆盖层轨迹**（v1.7.17 修的现场，用户连报三次）。
         *
         * 以前这一行是 `Ui(() => _overlay?.ClearTrail())`，注释写着"这一步已经切走了，
         * 覆盖层从这儿重新画，免得看着像一笔"。问题是：
         *   · `_multiExpected` 是"这个键的候选里**有任意一条**多步手势" —— 不是
         *     "用户正在画多步手势"。所以只要候选表里有一条多步手势，**每一笔**都进多模式；
         *   · 于是用户画完一段、**手停 300ms**（很自然），轨迹就被整条擦掉，
         *     而名称框还挂着 —— 表现就是"没松手，手势自己消失了"。
         * 日志现场（%TEMP%\inputplus-gesture.log）：
         *     22:32:42.589  ClearTrail caller=<CloseStepLocked>b__143_0
         *
         * 切步只是**识别用的切分**（`_segStart` 往后挪），画面没有任何理由跟着清空：
         * 用户的心理模型是"我还没松手，这条线就该一直在"。 */
        GestureTrace.Write($"CloseStepLocked: 记下第 {_stepsDrawn.Count} 步（轨迹保留，不清屏）");
    }

    /// <summary>
    /// 作用域层级，顺序沿用 旧版手势引擎的 `P.Level`：
    /// 全局 0（`a.R`=10）、分组 1（`a.r`=100）、程序 2（`a.S`=1000）、
    /// 特殊目标（桌面/任务栏）3（=10000）。
    /// 数值不用沿用，**顺序**必须沿用：越大越具体、越优先。
    /// </summary>
    internal static int ScopeRank(MouseGesture g)
    {
        if (string.IsNullOrWhiteSpace(g.AppPath)) return 0;
        if (g.AppPath.StartsWith("special:", StringComparison.OrdinalIgnoreCase)) return 3;
        return g.AppPath.StartsWith("group:", StringComparison.OrdinalIgnoreCase) ? 1 : 2;
    }

    /// <summary>
    /// 同形手势按目标层级择优：两条手势画得一样像时，
    /// 作用域更具体的那个赢 —— 特殊目标(桌面/任务栏) &gt; 具体程序 &gt; 分组 &gt; 全局。
    /// 分桶顺序（应用专属先于全局）不变，这里只处理"同一个桶里也有层级"的情况。
    ///
    /// **判据**（v1.7.124）：
    /// <list type="number">
    /// <item>每一档只留分数最好的那一条；</item>
    /// <item>按档位升序走一遍；</item>
    /// <item>分数**严格**更好就换；
    ///       否则看"近似"：`min(两条模板的形状距离, |Δ分数|) &lt; 0.01` 也换。</item>
    /// </list>
    ///
    /// 第三条是"近似即认更具体的目标"：程序里的「↑」和全局的「↑」形状一模一样时，
    /// 分数差多少都该算程序的 —— 以前这里是"不比最优差 0.02 就赢"，
    /// 那是一条拍脑袋的容差（0.01 与"形状距离"这半个维度都没有）。
    /// </summary>
    internal static (MouseGesture? Hit, double Score) MatchWithScope(
        List<MouseGesture> bucket, IReadOnlyList<GestureMath.Pt> points, GestureOptions opts,
        InputPlus.Core.Gestures.GestureAnchor startZone = InputPlus.Core.Gestures.GestureAnchor.None)
        => MatchWithScope(bucket, points, GestureEngineAdapter.DrawnShape(points), opts, startZone);

    /// <summary>
    /// 同上，但手绘形状由调用方先建好（分层匹配一次建形状、四个桶共用）。
    /// 本方法内部只建一次形状；桶内每条候选只做一次模板距离，不再重走整条管线。
    /// </summary>
    internal static (MouseGesture? Hit, double Score) MatchWithScope(
        List<MouseGesture> bucket, IReadOnlyList<GestureMath.Pt> points,
        GestureShape? drawn, GestureOptions opts,
        InputPlus.Core.Gestures.GestureAnchor startZone = InputPlus.Core.Gestures.GestureAnchor.None)
    {
        var (hit, score) = GestureEngineAdapter.MatchDrawn(bucket, drawn, opts, false, startZone);
        if (hit == null) return (null, score);

        double threshold = Math.Max(GestureEngineAdapter.ThresholdOf(opts, false), 1e-6);

        /* ① 每一档留一条最优。d 顺手算一次就存下来 —— 下面还要拿它做 |Δ分数|。
         *    ★ 形状只建一次（上面 MatchDrawn 用的同一个 drawn），这里每条候选
         *    只查一次模板缓存 + 一次形状距离；以前这里对每条候选调 Distance，
         *    每条都把整条手绘轨迹重新走一遍校正/抽稀/归一化/重采样。 */
        var perRank = new Dictionary<int, (MouseGesture G, double D)>();
        foreach (var g in bucket)
        {
            if (g == null || g.IsWildcard) continue;
            if (!GestureEngineAdapter.CanMatch(g)) continue;

            double d = GestureEngineAdapter.DistanceToDrawn(g, drawn, startZone);
            if (!(d <= threshold)) continue;      // 超出阈值：不算候选

            int rank = ScopeRank(g);
            /* 同分时后到的赢（比较用 <=，稳定）。*/
            if (!perRank.TryGetValue(rank, out var cur) || d <= cur.D) perRank[rank] = (g, d);
        }

        /* 只有一档（绝大多数情况：一桶里全全局、或全程序）就照 Match 的结论，
         * 不要再走一遍"近似"—— 那会在同一档内部凭空改变平局的结果。 */
        if (perRank.Count <= 1) return (hit, score);

        var order = new List<KeyValuePair<int, (MouseGesture G, double D)>>(perRank);
        order.Sort((a, b) => a.Key.CompareTo(b.Key));

        MouseGesture best = order[0].Value.G;
        double bestDistance = order[0].Value.D;

        for (int i = 1; i < order.Count; i++)
        {
            var (g, d) = order[i].Value;
            if (PreferHigherScope(d, bestDistance, TemplateDistance(g, best)))
            {
                best = g;
                bestDistance = d;
            }
        }

        return (best, bestDistance / threshold);
    }

    /// <summary>
    /// 「更高档位要不要赢」这一拍：
    /// 分数严格更优就赢，或者"近似"——<c>min(模板距离, |Δ分数|)</c> 小于
    /// <see cref="ScopeTieEpsilon"/>（0.01）。
    ///
    /// 抽成纯函数是为了自检能直接钉边界：`< 0.01` 与 `&lt;= 0.01` 差一条边界，
    /// 少一个等号就会让"刚好近似"变成"不近似"，而这种差别在真鼠标上要几百笔才撞一次。
    /// </summary>
    /// <param name="dNext">更高档位那条的原始距离。</param>
    /// <param name="dBest">当前最优的原始距离。</param>
    /// <param name="templateDistance">两条模板之间的形状距离；+∞ = 比不了（不参与近似）。</param>
    internal static bool PreferHigherScope(double dNext, double dBest, double templateDistance)
        => dNext < dBest || Math.Min(templateDistance, Math.Abs(dNext - dBest)) < ScopeTieEpsilon;

    /// <summary>
    /// 「近似」判据的门槛。
    /// 和 <see cref="GestureEngineAdapter"/> 的距离用同一把尺：接受阈值
    /// <see cref="GestureOptions.AcceptThreshold"/> 默认 0.05，这个 0.01 与它同尺度，
    /// 不需要换算。
    /// </summary>
    internal const double ScopeTieEpsilon = 0.01;

    /// <summary>
    /// 两条**模板**之间的形状距离（模板对模板，走同一套形状比对）。
    /// 任意一条带起手约束时返回 +∞ —— 比较两步路径要一个真实的起手边角，
    /// 拿"此刻的边角"凑上去，等于把两步路径和普通路径混着比，
    /// 那种"近似"是假的，宁可只按分数判。
    /// </summary>
    private static double TemplateDistance(MouseGesture a, MouseGesture b)
    {
        if (a.HasStartConstraint || b.HasStartConstraint) return double.PositiveInfinity;
        if (!a.HasPath || !b.HasPath) return double.PositiveInfinity;
        if (ReferenceEquals(a, b)) return 0;
        /* 方向沿用引擎：模板是 receiver、另一条的路径当 drawn。
         * 以前这里调 GestureEngineAdapter.Distance(b, a.Points()) —— 每条候选的模板点
         * 都要现建一遍形状。其实 a 的模板形状与"把 a.Points() 当手绘"走的是同一条
         * 管线（template == DrawnShape(Points())），直接查缓存即可。
         * 唯一的差异是 Distance 对不足 3 点的"手绘"返回 +∞，这里保留那一条。 */
        if (a.Points().Count < 3) return double.PositiveInfinity;
        var sa = GestureEngineAdapter.TemplateFor(a);
        var sb = GestureEngineAdapter.TemplateFor(b);
        if (sa == null || sb == null) return double.PositiveInfinity;
        double d = sb.DistanceTo(sa);
        return double.IsNaN(d) ? double.PositiveInfinity : d;
    }

    /// <summary>
    /// 一步与模板一步的距离：类型必须一样；笔画比形状（同一套形状引擎、同一个阈值），
    /// 按键比组合，滚轮比方向，角落/边比编号。任何一项对不上就是无穷远。
    /// </summary>
    internal static double StepDistance(MouseGesture g, IReadOnlyList<GestureStep> drawn, GestureOptions opts)
    {
        if (g?.Steps == null || drawn == null || g.Steps.Count != drawn.Count) return double.MaxValue;

        double threshold = Math.Max(GestureEngineAdapter.ThresholdOf(opts, false), 1e-6);
        double worst = 0;

        for (int i = 0; i < drawn.Count; i++)
        {
            var t = g.Steps[i];
            var d = drawn[i];
            string tk = (t.Kind ?? "").Trim().ToLowerInvariant();
            string dk = (d.Kind ?? "").Trim().ToLowerInvariant();
            if (tk != dk) return double.MaxValue;

            switch (tk)
            {
                case "stroke":
                {
                    if (!t.HasPath || !d.HasPath) return double.MaxValue;
                    var tpl = new MouseGesture { Kind = "stroke", Path = new List<int>(t.Path) };
                    if (!GestureEngineAdapter.CanMatch(tpl)) return double.MaxValue;
                    double dist = GestureEngineAdapter.Distance(tpl, d.Points());
                    if (double.IsNaN(dist) || dist > threshold) return double.MaxValue;
                    worst = Math.Max(worst, dist / threshold);
                    break;
                }
                case "corner":
                    if (t.Corner != 0 && d.Corner != 0 && t.Corner != d.Corner) return double.MaxValue;
                    break;
                case "edge":
                    if (t.Edge != 0 && d.Edge != 0 && t.Edge != d.Edge) return double.MaxValue;
                    break;
                case "key":
                    if (!string.Equals(
                            CustomKeyRunner.Canonical(t.Key),
                            CustomKeyRunner.Canonical(d.Key),
                            StringComparison.OrdinalIgnoreCase))
                        return double.MaxValue;
                    break;
                case "scroll":
                    if (t.Wheel != 0 && d.Wheel != 0 && Math.Sign(t.Wheel) != Math.Sign(d.Wheel))
                        return double.MaxValue;
                    break;
                default:
                    return double.MaxValue;
            }
        }

        return worst;
    }

    /// <summary>
    /// 多步手势识别：步数一样、每一步都对得上，取最像的那一条。
    /// 只比"序列"，不做单笔手势那套闭环变体 —— 多步手势本来就没有闭环容错的余地。
    /// </summary>
    internal static (MouseGesture? Hit, double Score) PickSteps(
        AppSettings settings, int vk, string app, IReadOnlyList<GestureStep> steps, GestureOptions opts,
        bool desktop = false, bool taskbar = false)
    {
        if (steps == null || steps.Count < 2) return (null, 1);

        MouseGesture? best = null;
        double bestScore = 1;
        foreach (var g in Candidates(settings, vk, app, includeWheel: false, desktop, taskbar, includeChords: true))
        {
            if (!g.HasSteps || g.Steps.Count != steps.Count) continue;
            double score = StepDistance(g, steps, opts);
            if (score >= 1) continue;
            if (best == null || score < bestScore)
            {
                best = g;
                bestScore = score;
            }
        }

        return best == null ? (null, 1) : (best, bestScore);
    }

    /// <summary>「沿边移动」：整条轨迹都贴着同一条屏幕边，长度也够。</summary>
    internal static (MouseGesture? Hit, double Score) PickEdge(
        AppSettings settings, int vk, string app, IReadOnlyList<GestureMath.Pt> points, GestureOptions opts,
        bool desktop = false, bool taskbar = false)
    {
        if (points == null || points.Count < 2) return (null, 1);

        /* 带宽：用户配的 EdgeSize（出厂 3）只该当"多敏感"，不该当"必须像素级贴边"。
         * 3px 的带子在真实鼠标下几乎不可能整笔待在里面，所以这里给一个 8px 的地板。 */
        int band = Math.Max(8, opts.EdgeSize);

        /* 从**终点**认边（用户最后停在哪条边就是哪条），认不到再看起点 —— 单向滑到边上的手势，
         * 起点还在屏幕中间，只看终点会漏；反过来只看起点会漏"从中间滑到边上"的那种。 */
        var first = points[0];
        var last = points[^1];
        int edge = EdgeAt(last.X, last.Y, band);
        if (edge == 0) edge = EdgeAt(first.X, first.Y, band);
        if (edge == 0 || !HugsEdge(points, edge, band)) return (null, 1);

        var hit = Candidates(settings, vk, app, includeWheel: false, desktop, taskbar)
            .FirstOrDefault(g => g.Kind == "edge" && (g.Edge == 0 || g.Edge == edge));
        return hit == null ? (null, 1) : (hit, 0);
    }

    /// <summary>
    /// 整条轨迹是不是都在这条边的带宽里。
    ///
    /// 允许少量采样点出带（手画的线不可能一帧都不抖）：出带比例超过 15% 才判不贴边。
    /// 以前要求**全部**点都在带内，等于只有拿尺子画才认得出贴边手势。
    /// </summary>
    internal static bool HugsEdge(IReadOnlyList<GestureMath.Pt> points, int edge, int size)
    {
        if (points == null || points.Count == 0 || edge == 0) return false;

        int inside = 0;
        foreach (var p in points)
            if (EdgeAt(p.X, p.Y, size) == edge) inside++;

        /* 太短的轨迹（少于 3 个采样点）没有统计意义，按"全部在带内"处理。 */
        if (points.Count < 3) return inside == points.Count;
        return inside >= 3 && inside >= (int)Math.Ceiling(points.Count * 0.85);
    }

    /// <summary>贴边连点两下：旧版手势引擎 用它把"点在边附近"当成角落手势。</summary>
    private bool IsEdgeDoubleTap(double px, double py, GestureOptions opts)
    {
        long last;
        GestureMath.Pt pt;
        lock (_gate)
        {
            last = _lastTapAt;
            pt = _lastTapPt;
        }

        if (last == 0 || Environment.TickCount64 - last > 420) return false;
        double dx = px - pt.X, dy = py - pt.Y;
        if (dx * dx + dy * dy > 900) return false;      // 30px 以内算同一下
        return EdgeAt(px, py, Math.Max(opts.EdgeSize, 24)) != 0;
    }

    /// <summary>离指针最近的那个角：1 左上、2 右上、3 左下、4 右下、0 不知道在哪儿。</summary>
    internal static int NearestCorner(double px, double py)
    {
        /* 用**指针所在显示器**的矩形，不是整个虚拟桌面的外接矩形（见 RectAt 的注释）。
         * 拿不到显示器（锁屏/登录界面期间 GetCursorPos 也会失败，见 TryCursorPos）
         * 就返回 0 = "不知道"，不猜：猜错的代价是执行**别的角**上那条手势。 */
        if (!RectAt(px, py, out double left, out double top, out double right, out double bottom))
            return 0;

        bool leftHalf = px - left <= right - px;
        bool topHalf = py - top <= bottom - py;
        return topHalf ? (leftHalf ? 1 : 2) : (leftHalf ? 3 : 4);
    }

    private static MouseGesture? CornerCandidateFor(List<MouseGesture> candidates, int corner) =>
        candidates.FirstOrDefault(g => g.Kind == "corner" && (g.Corner == 0 || g.Corner == corner));

    /// <summary>
    /// 这条手势在这个程序里算不算数。作用域为空 = 全局，任何程序都算。
    /// 分组作用域（group:xxx）按组里的程序列表匹配 —— 这是 旧版手势工具 分组的本意：
    /// 一组程序共用一套手势，不是给组另存一份。
    ///
    /// <paramref name="desktop"/> / <paramref name="taskbar"/>：指针此刻是不是压在
    /// 桌面上/任务栏上（同一拍算出来的，见 <see cref="SpecialTargetsAt"/>）。
    /// 旧版手势引擎里「桌面」「任务栏」是不看 exe 的独立目标
    ///（`WinDesktopTarget` / `WinTaskbarTarget` 判壳窗口），
    /// 所以它们跟 `explorer.exe` 的应用程序手势**同时**在候选里，靠 Level 分胜负。
    /// </summary>
    internal static bool AppMatches(MouseGesture g, string foreground, GestureOptions options,
        bool desktop = false, bool taskbar = false)
    {
        if (string.IsNullOrWhiteSpace(g.AppPath)) return true;
        if (g.AppPath.StartsWith("special:", StringComparison.OrdinalIgnoreCase))
        {
            /* `special:desktop` / `special:taskbar`（见 `GestureTarget.DesktopId/TaskbarId`）。
             * 认不出的特殊作用域一律不匹配 —— 宁可这条手势不生效，
             * 也不要让它变成"在任何地方都生效"的第二个全局层。 */
            if (g.AppPath.Equals(GestureTarget.DesktopId, StringComparison.OrdinalIgnoreCase)) return desktop;
            if (g.AppPath.Equals(GestureTarget.TaskbarId, StringComparison.OrdinalIgnoreCase)) return taskbar;
            return false;
        }
        if (g.AppPath.StartsWith("group:", StringComparison.OrdinalIgnoreCase))
        {
            var group = options.TargetList?.FirstOrDefault(t =>
                string.Equals(t.Id, g.AppPath, StringComparison.OrdinalIgnoreCase));
            if (group?.Members == null || group.Members.Count == 0) return false;
            return group.Members.Any(m => SameApp(m, foreground));
        }
        return SameApp(g.AppPath, foreground);
    }

    /// <summary>这个程序是否被用户设成“所有手势都不触发”。</summary>
    private bool IsTargetDisabled(string? app)
    {
        if (string.IsNullOrWhiteSpace(app)) return false;
        var disabled = Settings().GestureOptions.DisabledTargets;
        if (disabled == null || disabled.Count == 0) return false;
        foreach (string target in disabled)
            if (SameApp(target, app)) return true;
        return false;
    }

    /// <summary>
    /// 两条"程序标识"算不算同一程序。判据只有一份 —— 见
    /// <see cref="GestureTriggerMap.SamePathOfRule"/>：**规则里带路径就按全路径比**，
    /// 只有规则本身只写了文件名时才退化成裸名比较。
    ///
    /// 以前这里无条件比文件名主干，于是"禁用手势"与应用程序作用域都会跨同名 exe 泄漏
    /// （见那条注释）。参数顺序必须保持 (规则, 目标)，反过来会让裸名那一支失效。
    /// </summary>
    private static bool SameApp(string? a, string? b) => GestureTriggerMap.SamePathOfRule(a, b);

    private static MouseGesture? CornerCandidate(List<MouseGesture> candidates, double px, double py, int size)
    {
        int corner = CornerAt(px, py, size);
        if (corner == 0) return null;
        return candidates.FirstOrDefault(g => g.Kind == "corner" && (g.Corner == 0 || g.Corner == corner));
    }

    /// <summary>指针在哪个角：1 左上、2 右上、3 左下、4 右下、0 不在角上。</summary>
    public static int CornerAt(double px, double py, int size)
        => RectAt(px, py, out double left, out double top, out double right, out double bottom)
            ? CornerIn(left, top, right, bottom, px, py, size)
            : 0;

    /// <summary>
    /// 角判定的**纯函数**（矩形由调用方给）：1 左上、2 右上、3 左下、4 右下、0 不在角上。
    ///
    /// 为什么从 <see cref="CornerAt"/> 里拆出来：`CornerAt` 要问系统要显示器，
    /// 而双屏下的行为恰恰是要盯的东西（见 <see cref="RectAt"/> 的注释）——
    /// 拆成纯函数才能在自检里喂一组假的显示器矩形，不用真的插两块屏。
    ///
    /// `size` 是用户的「角落大小」（`opts.CornerSize`），**不是** `EdgeZone`
    /// 那套 6/16/20 的迟滞 —— 那是另一台状态机，两者不该混。
    /// </summary>
    internal static int CornerIn(double left, double top, double right, double bottom,
        double px, double py, int size)
    {
        bool nearLeft = px <= left + size;
        bool nearRight = px >= right - size;
        bool nearTop = py <= top + size;
        bool nearBottom = py >= bottom - size;

        if (nearLeft && nearTop) return 1;
        if (nearRight && nearTop) return 2;
        if (nearLeft && nearBottom) return 3;
        if (nearRight && nearBottom) return 4;
        return 0;
    }

    /// <summary>指针贴着哪条屏幕边：1 上、2 右、3 下、4 左、0 不在边上。</summary>
    public static int EdgeAt(double px, double py, int size)
        => RectAt(px, py, out double left, out double top, out double right, out double bottom)
            ? EdgeIn(left, top, right, bottom, px, py, size)
            : 0;

    /// <summary>边判定的纯函数（见 <see cref="CornerIn"/>；顺序就是优先级：上→右→下→左）。</summary>
    internal static int EdgeIn(double left, double top, double right, double bottom,
        double px, double py, int size)
    {
        bool nearLeft = px <= left + size;
        bool nearRight = px >= right - size;
        bool nearTop = py <= top + size;
        bool nearBottom = py >= bottom - size;

        if (nearTop) return 1;
        if (nearRight) return 2;
        if (nearBottom) return 3;
        if (nearLeft) return 4;
        return 0;
    }

    /// <summary>桌面、任务栏这类壳窗口不算"应用"，匹配手势时仍按活动窗口算。</summary>
    private static readonly HashSet<string> ShellClasses = new(StringComparer.OrdinalIgnoreCase)
    {
        "Progman", "WorkerW", "Shell_TrayWnd", "Shell_SecondaryTrayWnd",
    };

    /// <summary>
    /// 这一次手势该作用在哪个窗口上 —— 由设置里的「手势作用目标」决定。
    /// 返回 (程序路径, 执行动作前要切过去的窗口)：
    ///   · pointer（默认）= 指针下方的应用，同时把那个窗口记成目标窗口，执行前切过去；
    ///   · active = 当前活动窗口，目标窗口留空 —— 不切窗口，动作直接发给焦点窗口。
    ///
    /// 指针底下是桌面/任务栏、或者拿不到进程路径时退回活动窗口：
    /// 否则用户一旦在「作用目标」里禁用了 explorer.exe，桌面上就再也画不出手势。
    /// </summary>
    internal static (string App, IntPtr Window) ResolveTarget(GestureOptions opts)
    {
        if (opts is not { UsesPointerTarget: true }) return (ForegroundExe(), IntPtr.Zero);

        IntPtr hwnd = RootWindowAtCursor();
        if (hwnd == IntPtr.Zero) return (ForegroundExe(), IntPtr.Zero);

        string? cls = WindowService.ClassNameOf(hwnd);
        if (cls != null && ShellClasses.Contains(cls)) return (ForegroundExe(), IntPtr.Zero);

        string exe = ExeOfWindow(hwnd);
        return exe.Length == 0 ? (ForegroundExe(), IntPtr.Zero) : (exe, hwnd);
    }

    /// <summary>自检用：按指定作用目标解析一次，只读、不改任何运行状态。</summary>
    internal static (string App, IntPtr Window) ResolveTargetForTest(string mode) =>
        ResolveTarget(new GestureOptions { TargetMode = mode });

    private static string ExeOfWindow(IntPtr hwnd)
    {
        try
        {
            if (hwnd == IntPtr.Zero) return "";
            NativeMethods.GetWindowThreadProcessId(hwnd, out uint pid);
            return pid == 0 ? "" : WindowService.GetProcessPath(pid);
        }
        catch (Exception ex)
        {
            CoreLog.Swallow(ex, "取窗口程序路径");
            return "";
        }
    }

    private static string ForegroundExe() => ExeOfWindow(WindowService.Foreground);
}
