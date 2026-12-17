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
/// 手势服务的「查询」：候选集、打分、分层匹配（第二批拆分，从 <c>GestureService.cs</c> L3574–3755 切出）。
/// 这是整个类型里唯一<b>零字段</b>的一份 —— 对 _gate / _points / _active 之类的使用数 = 0，
/// 数据全部从参数进来（settings 也是参数，不调 <c>Settings()</c>）。方向是单向的：
/// 主文件与 <c>GestureService.Finish.cs</c> / <c>GestureService.Preview.cs</c> 调这里。
/// </summary>
public sealed partial class GestureService
{
    // ───────────────────────── 查询 ─────────────────────────

    /// <summary>
    /// 这一次按下是否值得开一笔手势。只有真正可能触发的触发方式才拦：
    /// 角落手势看指针是否真在对应角落，笔画手势任何位置都可能画。
    /// 用不到的手势如果也拦，右键就会被迫走“吞掉 → 注入补发”，提权窗口里补发被
    /// UIPI 丢掉，表现就是右键菜单偶尔不弹。
    /// </summary>
    internal static bool CanStart(MouseGesture g, GestureOptions opts, int cornerAt) => g.Kind switch
    {
        "corner" => cornerAt != 0 && (g.Corner == 0 || g.Corner == cornerAt),
        "stroke" => true,
        /* 「沿边移动」（Kind=edge）也要开一笔才能识别：它和笔画一样是"按住键画一段"，
         * 区别只在最后按"整条是不是贴着同一条屏幕边"来判定（见 PickEdge）。
         * 以前这里把它漏掉了 —— 某颗键**只配了贴边手势**时，按下根本不开笔，
         * 那条手势永远轮不到 PickEdge，等于配了不生效。 */
        "edge" => true,
        /* 「按键触发」（Kind=tap，v1.7.120）：零笔画 —— 按下那一拍全齐（见 TryTap）。
         * 但它**不能**在这里无脑放行：这类手势大多带位置约束，
         * 位置不对时它一点机会都没有，放进候选只会让每一次中键都走
         * "吞掉 → 补发"（提权窗口里补发被 UIPI 丢掉 = 中键没反应）。
         * 所以它的判据放在调用点，由 TapCandidate 同时在"位置对不对"和
         * "是不是在等第二颗键"两件事上裁决。 */
        "tap" => false,
        _ => false
    };

    private static List<MouseGesture> Candidates(AppSettings settings, int vk, string app, bool includeWheel,
        bool desktop = false, bool taskbar = false, bool includeChords = false)
    {
        var list = new List<MouseGesture>();

        /* ★ 2026-12-03：遍历前先取快照（ToArray），别再直接 foreach 活集合。
         *
         * `settings.Gestures` 是界面线程随时会改的 List：用户在设置页里加一条手势、
         * 删一条、拖一下顺序，都会改它的版本号。而这个方法有 8 个调用点，
         * 其中 <see cref="PickStroke"/> 是**手势预判**这条路 —— 它在钩子回调里跑，
         * 和界面线程是两个线程。直接 foreach 一个正在被改的 List，会抛
         * <c>InvalidOperationException: Collection was modified</c>；
         * 预判里抛异常的表现不是"报错"，而是这一笔手势直接断掉（用户看到的是
         * "某个手势偶尔不生效"，而且只在打开设置页的时候复现）。
         *
         * 快照只多一次几十项的数组分配（手势是十几个到几十个的量级），
         * 换来的是"改配置期间手势照旧可用"。 */
        foreach (var g in settings.Gestures.ToArray())
        {
            /* `g == null` 不是防御性编程的摆设：`List<T>.ToArray()` **本身**也不是原子的
             * —— 它先读 `_size` 再拷数组，而界面线程的 `RemoveAt` 会先把 `_size` 减一、
             * 再把尾槽置成 `default(T)`（也就是 null）。两个线程正好卡在这两步之间时，
             * 拷出来的数组里就会有一个 null 槽位。
             * 引用读取是原子的，所以最坏只会读到 null，不会读到"半截对象"——
             * 容忍它一代而过，比让这一笔手势直接抛 NullReferenceException 强。
             * （自检 TestGestureCandidatesSnapshot 就是这么把这个形状压出来的：
             *   修之前 4000 次预判里 1400+ 次抛异常。） */
            if (g == null || !g.Enabled) continue;
            if (!includeChords && (g.Chord?.Length ?? 0) > 0) continue;   // 组合手势只在按住时点第二键触发
            if (GestureButtons.ToVk(g.Button) != vk) continue;
            if (!includeWheel && g.Kind == "wheel") continue;
            if (g.Kind == "stroke")
            {
                g.EnsurePattern();
                if (!g.HasPath && string.IsNullOrEmpty(g.Pattern)) continue;
            }
            if (!AppMatches(g, app, settings.GestureOptions, desktop, taskbar)) continue;
            list.Add(g);
        }
        return list;
    }

    /// <summary>
    /// 笔画匹配：应用手势优先。给某个程序单独配过的手势，先只在"这个程序的"里找；
    /// 找不到再退回全局的 —— 否则全局的"↑ 上滚"会抢在浏览器的"↑ 新标签页"前面。
    ///
    /// 识别只有一套：<see cref="GestureEngineAdapter"/>（形状相似度）。
    /// 记过轨迹的手势直接比形状；只有方向串的存量手势由 <see cref="GesturePattern.Sketch"/>
    /// 把方向串画成等长折线，进同一个引擎、同一个阈值 —— v5.13 起没有
    /// "形状没中就退回方向串"的第二层判定，也不再出现两套刻度谁更像。
    ///
    /// 顺序是硬的：应用专属 → 全局 → 应用专属通配 → 全局通配。
    /// 这样"浏览器里 ↑ 是新标签、桌面 ↑ 是上滚"能同时成立，而通配只是兜底，
    /// 永远不会抢走一条真配了笔画的手势。
    /// </summary>
    internal static (MouseGesture? Hit, double Score) PickStroke(
        AppSettings settings, int vk, string app,
        IReadOnlyList<GestureMath.Pt> points, GestureOptions opts,
        bool desktop = false, bool taskbar = false)
        => PickStroke(settings, vk, app, points, opts, StartZoneMask(points), desktop, taskbar);

    /// <summary>
    /// 这一笔是从哪个边/角起手的（掩码，0 = 不在任何边角上）。
    ///
    /// 用**第一个点**判：它就是用户按下去的地方。没有用 <see cref="EdgeZone"/>
    /// 那个有状态的对象 —— 识别是"事后"算的，再喂一次指针位置会把真实的边角状态搞乱。
    /// 判定规则看过 <see cref="EdgeZone.ZoneOf"/>（和 O.cs 的进入分支逐条一致）。
    /// </summary>
    private static int StartZoneMask(IReadOnlyList<GestureMath.Pt> points)
    {
        if (points == null || points.Count == 0) return 0;
        var p = points[0];
        if (!RectAt(p.X, p.Y, out double left, out double top, out double right, out double bottom))
            return 0;
        return EdgeZone.ZoneOf(left, top, right, bottom, p.X, p.Y);
    }

    /// <summary>
    /// <param name="startMask">这一笔的起手边/角掩码，见 <see cref="StartZoneMask"/>。</param>
    /// <param name="desktop">按下那一刻指针在桌面上（决定「桌面」特殊目标的手势是否进候选）。</param>
    /// <param name="taskbar">同上，任务栏。</param>
    internal static (MouseGesture? Hit, double Score) PickStroke(
        AppSettings settings, int vk, string app,
        IReadOnlyList<GestureMath.Pt> points, GestureOptions opts, int startMask,
        bool desktop = false, bool taskbar = false)
    {
        var strokes = Candidates(settings, vk, app, includeWheel: false, desktop, taskbar)
            .Where(g => g.Kind == "stroke")
            .ToList();
        foreach (var g in strokes) g.EnsurePattern();

        return MatchLayered(strokes, points, opts, startMask);
    }

    /// <summary>
    /// 在一批笔画候选里按**起手位置分层**挑最像的一条。
    ///
    /// 分成四轮（+ 通配兜底），顺序是硬的：
    /// <list type="number">
    /// <item>应用专属 + 起手约束对上了；</item>
    /// <item>全局 + 起手约束对上了；</item>
    /// <item>应用专属、无起手约束；</item>
    /// <item>全局、无起手约束；</item>
    /// </list>
    ///
    /// ★ v1.7.116 为什么要有前两轮：「休眠」（左边缘 + ↓→）和「关闭」（↓→）
    /// 形状完全相同（probe 实测距离 0.0000）。以前只有"应用专属 → 全局"两档，
    /// 两条只能靠列表顺序决胜负，各 1/3 的识别率、互相认成对方。
    /// 旧版手势引擎 那边它们不是同一条（第一步 甩到边角，位置不对就不可比），
    /// 所以让"约束真的对上了"的独占一轮：左边起手画 ↓→ 是休眠，
    /// 屏幕中间画 ↓→ 是关闭。
    ///
    /// 抽成独立方法是为了让 `--gesture-probe` 走**同一份**分层 ——
    /// 诊断自己再写一遍迟早会和运行期漂开，那比不诊断更糟。
    /// </summary>
    internal static (MouseGesture? Hit, double Score) MatchLayered(
        List<MouseGesture> strokes, IReadOnlyList<GestureMath.Pt> points,
        GestureOptions opts, int startMask)
        => MatchLayered(strokes, points, opts, GestureEngineAdapter.ZoneOfMask(startMask));

    /// <summary>
    /// <param name="zone">已经解好的起手边/角（`--gesture-probe` 用这条路，
    /// 它要模拟"从这条手势自己要求的那个位置起手"）。</param>
    /// </summary>
    internal static (MouseGesture? Hit, double Score) MatchLayered(
        List<MouseGesture> strokes, IReadOnlyList<GestureMath.Pt> points,
        GestureOptions opts, InputPlus.Core.Gestures.GestureAnchor zone)
    {
        bool IsScoped(MouseGesture g) => !string.IsNullOrWhiteSpace(g.AppPath);

        var scopedStarted = strokes.Where(g => IsScoped(g) && g.HasStartConstraint).ToList();
        var globalStarted = strokes.Where(g => !IsScoped(g) && g.HasStartConstraint).ToList();
        var scopedPlain = strokes.Where(g => IsScoped(g) && !g.HasStartConstraint).ToList();
        var globalPlain = strokes.Where(g => !IsScoped(g) && !g.HasStartConstraint).ToList();

        /* 手绘形状整笔只建一次：四个桶、桶内每条候选共用它。
         * 以前每个非空桶的 Match 都要重新走一遍 校正→抽稀→归一化→重采样。 */
        var drawn = GestureEngineAdapter.DrawnShape(points);

        foreach (var bucket in new[] { scopedStarted, globalStarted, scopedPlain, globalPlain })
        {
            if (bucket.Count == 0) continue;
            var (hit, score) = MatchWithScope(bucket, points, drawn, opts, zone);
            if (hit != null) return (hit, score);
        }

        /* ③④ 通配 * 永远最后，不会抢走一条真配了笔画的手势。
         * 通配按定义没有形状，也就不会有起手约束，只可能落在 plain 两个桶里。 */
        foreach (var bucket in new[] { scopedPlain, globalPlain })
        {
            var wild = bucket.Where(g => g.IsWildcard).ToList();
            if (wild.Count == 0) continue;
            /* 通配就是"随便什么形状都算"：不看形状、不打分，直接命中第一条。
             * 它会走到这里，本身就意味着前面没有任何一条真配了形状的手势接住这一笔。 */
            return (wild[0], 0);
        }

        return (null, 1);
    }
}
