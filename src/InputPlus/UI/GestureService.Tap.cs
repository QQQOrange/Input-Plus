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
/// 手势服务里「零笔画的贴边/角落 + 按键」（第一批拆分，从 <c>GestureService.cs</c> L1666–1786 切出）。
///
/// 一组的原因：五个成员都在回答同一个问题 —— **这一下按下，要不要在"按下的那一拍"就结算**。
/// <c>TryTap</c> 是结算本身；<c>ZoneAt</c> 与三个纯函数是判据（匹配矩阵、进不进候选、
/// 零笔画组合的矩阵）。<c>TapCandidate</c> 的第 ② 种情形（"在等第二颗键"）要用
/// <c>TapChordMatches</c>，所以后者必须同在这里，否则光为一个纯函数就要跨文件跳。
///
/// 与 <c>GestureService.Chord.cs</c> 的连线是**单向**的：Chord 侧的 <c>TryTapChord</c>
/// 会调这里的 <c>ZoneAt</c> 与 <c>TapChordMatches</c>（同一 partial 类型，跨文件合法）。
/// 反过来 Chord 侧没有任何成员被这里调用。
/// </summary>
public sealed partial class GestureService
{
    /// <summary>
    /// 零笔画的「贴边/角落 + 按键」（<c>Kind="tap"</c>，v1.7.120）：**按下即触发**。
    ///
    /// 这是 WG2 里 <c>MoveToEdgeCorner + KeyDown</c> 这种配法的落点 ——
    /// 典型例子是「静音」：指针贴在屏幕边上按一下中键，一笔都不划。
    /// 以前导入器把这种条目直接丢掉（说"按钮式触发已移除"），用户那边就是"静音没了"。
    ///
    /// 触发的三个条件都必须在按下这一拍核对：
    ///   · 键对得上（`Button`）；
    ///   · 指针真在配的那条边/那个角里（`Edge` / `Corner`，0 = 不限）；
    ///   · 没有第二颗键（带 Chord 的走 <see cref="TryChord"/>，那条要等第二颗键）。
    ///
    /// 不做的事：不记"手势太频繁"、不开笔、不补发点击 —— 这一下从此到松手都吞掉。
    /// </summary>
    private bool TryTap(int vk, AppSettings settings, GestureOptions opts, string app,
        double px, double py, IntPtr targetWindow)
    {
        string button = GestureButtons.FromVk(vk);
        if (button.Length == 0) return false;

        /* 用**无状态**的判定，不喂 `_edgeTrack`：这里是"我该不该接管这一下"的提问，
         * 不该顺手改掉边角状态机 —— 改了以后采样线程看不到"状态变了"，
         * 同一个位置上真正该响的热角反而不会响。 */
        int zone = ZoneAt(px, py);

        var hit = settings.Gestures.FirstOrDefault(
            g => TapMatches(g, button, zone, app, opts, _specialDesktop, _specialTaskbar));

        if (hit == null) return false;

        lock (_gate)
        {
            /* 按下与抬起都要吞：动作已经做完了，再让系统收到一次中键点击
             * 就会变成"静音 + 浏览器自动滚动"两件事。 */
            _swallowUpVk = vk;
            _active = false;
            _tracker = null;
            _cornerCandidate = null;
            _cornerFired = false;
            /* 动作的收件人必须换成"这一次按下时算出来的那个窗口"：
             * 走 `_active = true` 那条路时是开笔时写的，我们这里在它之前就结算了，
             * 留着上一笔的目标窗口会让「按键触发」把动作发给上一次的程序。 */
            _targetWindow = targetWindow;
        }
        Execute(hit, px, py);
        SettleOverlay(hit, px, py, immediate: true);
        CoreLog.Info($"按键触发：{hit.Title(ActionCatalogTitle(hit))}"
                     + $"（{button} @ 边角掩码 {zone}）");
        GestureTrace.Write($"按键触发：{hit.Title(ActionCatalogTitle(hit))} 掩码={zone}");
        return true;
    }

    /// <summary>
    /// 一个点落在哪个边/角上（**无状态**，只看距离）。
    /// 与 <see cref="UpdateEdgeZone"/> 的区别：不改 <see cref="Wg2EdgeTrack"/> 的状态，
    /// 也不做 16/20px 迟滞 —— 回答的是"此刻指针贴着什么"，不是"状态机走到哪了"。
    /// </summary>
    private static int ZoneAt(double px, double py)
        => RectAt(px, py, out double left, out double top, out double right, out double bottom)
            ? Wg2EdgeTrack.ZoneOf(left, top, right, bottom, px, py)
            : 0;

    /// <summary>
    /// 这条手势算不算「贴边/角落 + 按键」（<c>Kind="tap"</c> + 位置，v1.7.120）。
    /// 纯函数 —— 真跑起来要输入钩子，自检里只能靠它验矩阵。
    /// </summary>
    /// <param name="zone">此刻指针的边角掩码（<see cref="ZoneAt"/> 或 <see cref="Wg2EdgeTrack.ZoneOf"/>）。</param>
    internal static bool TapMatches(MouseGesture g, string button, int zone, string app, GestureOptions opts,
        bool desktop = false, bool taskbar = false)
    {
        if (g is not { Enabled: true } || g.Kind != "tap") return false;
        if (!string.Equals(g.Button, button, StringComparison.OrdinalIgnoreCase)) return false;
        /* 带第二颗键的另走一条（TryTapChord）—— 那条要等第二颗键按下来。 */
        if (g.Chord.Length != 0) return false;
        if (g.HasSteps) return false;
        /* 一定要有位置约束：没有位置的"纯单击"是「单击也触发」那套的事，
         * 不归这里管 —— 否则一次普通点击就会被当成手势吞掉。 */
        if (g.Edge == 0 && g.Corner == 0) return false;
        /* 贴边按**掩码位**比，不要求"纯边"：指针在角上时两条边都算贴着，
         * 于是「贴左边缘」在左上角附近也会触发（WG2 就是这么判的，见 MaskOfEdge）。 */
        if (g.Edge != 0 && (zone & Wg2EdgeTrack.MaskOfEdge(g.Edge)) == 0) return false;
        if (g.Corner != 0 && Wg2EdgeTrack.MaskCorner(zone) != g.Corner) return false;
        return AppMatches(g, app, opts, desktop, taskbar);
    }

    /// <summary>
    /// 这条「按键触发」要不要进这一次按下的候选 —— 也就是"这一下吞不吞"（v1.7.120）。
    ///
    /// 两种进候选的情形，缺一不可：
    ///   ① **此刻就能触发**（贴边/角落 + 按键）：进候选 → 按下即结算（<see cref="TryTap"/>）；
    ///   ② **在等第二颗键**（右键 + 左键）：必须先进候选开一笔，否则第二颗键按下来时
    ///      根本没有"正在进行的一笔"可组合，<see cref="TryTapChord"/> 永远轮不到。
    ///
    /// 其余一律不进候选 —— 位置不对的贴边按键放进候选，会让每一次普通中键都走
    /// "吞掉 → 注入补发"，而在提权窗口里补发会被 UIPI 丢掉，用户看到的就是"中键没反应"。
    /// </summary>
    internal static bool TapCandidate(MouseGesture g, string button, int zone, string app, GestureOptions opts,
        bool desktop = false, bool taskbar = false)
    {
        if (g is not { Enabled: true } || g.Kind != "tap") return false;
        if (!string.Equals(g.Button, button, StringComparison.OrdinalIgnoreCase)) return false;
        if (TapMatches(g, button, zone, app, opts, desktop, taskbar)) return true;
        return g.Chord.Length != 0 && TapChordMatches(g, button, g.Chord, zone, app, opts, desktop, taskbar);
    }

    /// <summary>
    /// 这条手势算不算「零笔画按键组合」（<c>Kind="tap"</c> + 第二颗键，v1.7.120）。
    /// 位置约束可以是 0（「新建 = 右键 + 左键」就没有位置）。纯函数。
    /// </summary>
    internal static bool TapChordMatches(
        MouseGesture g, string button, string chord, int zone, string app, GestureOptions opts,
        bool desktop = false, bool taskbar = false)
    {
        if (g is not { Enabled: true } || g.Kind != "tap") return false;
        if (!string.Equals(g.Button, button, StringComparison.OrdinalIgnoreCase)) return false;
        if (!string.Equals(g.Chord, chord, StringComparison.OrdinalIgnoreCase)) return false;
        if (g.HasSteps) return false;
        if (g.Edge != 0 && (zone & Wg2EdgeTrack.MaskOfEdge(g.Edge)) == 0) return false;
        if (g.Corner != 0 && Wg2EdgeTrack.MaskCorner(zone) != g.Corner) return false;
        return AppMatches(g, app, opts, desktop, taskbar);
    }
}
