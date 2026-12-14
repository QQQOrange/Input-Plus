using System;
using System.Collections.Generic;
using System.Windows;
using InputPlus.Core;
using InputPlus.UI;
using InputPlus.UI.Windows;

namespace InputPlus;

/// <summary>
/// 自检：屏幕几何的**单一真值**（2026-12-15）。
///
/// ## 这组断言守的是什么
///
/// TD-08 那个 P0（双屏上角落手势一次都不触发）的根因不是"算错了"，是
/// **同一个概念写了两遍**：角落/贴边判定走 `MonitorFromPoint`（指针那一台屏），
/// 热角判定当时走 `GetSystemMetrics(SM_*VIRTUALSCREEN)`（整个虚拟桌面的外接矩形）。
/// 两条路各自都对，只是在双屏下答案不同。
///
/// 上一轮把两条路收敛成一条，但覆盖层建窗那边**仍是另一份独立的枚举**。
/// 现在三处（角落/热角/覆盖层）共用 <see cref="MonitorGeometry"/>。
///
/// 自检给不出"双屏"，所以这里的策略是：
/// · **纯函数逐格钉住**（<see cref="MonitorGeometry.IndexAt"/> 的接缝、退化矩形、越界）；
/// · **转发一致性**（`GestureOverlayHost.PickMonitor` 必须和 `IndexAt` 逐点同值，
///   这是防"另写一份回去"的唯一手段）；
/// · **真实枚举不抛且至少给一台**（只读调用，不改任何状态）。
/// </summary>
public static partial class SelfTest
{
    private static void TestMonitorGeometry()
    {
        Section("屏幕几何：单一真值");

        // ── 一、缩放比归一 ──
        CheckEqual("屏幕几何：拿不到 DPI（0）回 1.0", MonitorGeometry.NormalizeScale(0), 1.0);
        CheckEqual("屏幕几何：离谱小的缩放（0.1）回 1.0", MonitorGeometry.NormalizeScale(0.1), 1.0);
        CheckEqual("屏幕几何：0.49 低于下限，回 1.0", MonitorGeometry.NormalizeScale(0.49), 1.0);
        CheckEqual("屏幕几何：0.5 正好在下限，保留", MonitorGeometry.NormalizeScale(0.5), 0.5);
        CheckEqual("屏幕几何：1.0 原样", MonitorGeometry.NormalizeScale(1.0), 1.0);
        CheckEqual("屏幕几何：1.5 原样", MonitorGeometry.NormalizeScale(1.5), 1.5);
        CheckEqual("屏幕几何：2.0 原样", MonitorGeometry.NormalizeScale(2.0), 2.0);
        CheckEqual("屏幕几何：8.0 正好在上限，保留", MonitorGeometry.NormalizeScale(8.0), 8.0);
        CheckEqual("屏幕几何：驱动乱报 8.1 回 1.0", MonitorGeometry.NormalizeScale(8.1), 1.0);
        CheckEqual("屏幕几何：负数回 1.0", MonitorGeometry.NormalizeScale(-2), 1.0);
        CheckEqual("屏幕几何：NaN 回 1.0（比较恒假，走兜底）", MonitorGeometry.NormalizeScale(double.NaN), 1.0);

        // ── 二、矩形可用性 ──
        Check("屏幕几何：1920×1080 可用", MonitorGeometry.IsUsableRect(1920, 1080));
        Check("屏幕几何：宽 0 不可用", !MonitorGeometry.IsUsableRect(0, 1080));
        Check("屏幕几何：高为负不可用", !MonitorGeometry.IsUsableRect(1920, -1));

        // ── 三、点落在哪块屏（纯函数）──
        var monitors = new List<Rect>
        {
            new(0, 0, 1920, 1080),        // 左屏 0
            new(1920, 0, 1920, 1080),     // 右屏 1（无缝并排）
            new(0, -1200, 2560, 1200),    // 上屏 2（负坐标）
        };

        CheckEqual("屏幕几何：左屏中间的点归左屏", MonitorGeometry.IndexAt(monitors, 960, 540), 0);
        CheckEqual("屏幕几何：右屏中间的点归右屏", MonitorGeometry.IndexAt(monitors, 2880, 540), 1);
        CheckEqual("屏幕几何：上方负坐标屏上的点归它", MonitorGeometry.IndexAt(monitors, 1280, -600), 2);

        /* 接缝：左屏 Right == 右屏 Left == 1920。半边开区间保证接缝上只有一个答案。 */
        CheckEqual("屏幕几何：接缝归右边那一台（半开区间 [Left, Right)）",
            MonitorGeometry.IndexAt(monitors, 1920, 540), 1);
        CheckEqual("屏幕几何：接缝左边一像素仍归左屏",
            MonitorGeometry.IndexAt(monitors, 1919, 540), 0);
        CheckEqual("屏幕几何：接缝横线（上屏 Bottom == 下屏 Top）归下面那一台",
            MonitorGeometry.IndexAt(monitors, 500, 0), 0);

        CheckEqual("屏幕几何：点在虚拟桌面右侧之外 → -1", MonitorGeometry.IndexAt(monitors, 9999, 540), -1);
        CheckEqual("屏幕几何：点在所有屏上方之外 → -1", MonitorGeometry.IndexAt(monitors, 500, -5000), -1);
        CheckEqual("屏幕几何：空表 → -1", MonitorGeometry.IndexAt(new List<Rect>(), 0, 0), -1);
        CheckEqual("屏幕几何：null 表 → -1", MonitorGeometry.IndexAt(null, 0, 0), -1);

        /* 退化矩形（枚举到一台假显示器）：必须跳过，否则一个点会随机归给看不见的屏。 */
        var withGhost = new List<Rect> { new(0, 0, 0, 0), new(0, 0, 1920, 1080) };
        CheckEqual("屏幕几何：宽为 0 的幽灵屏被跳过", MonitorGeometry.IndexAt(withGhost, 960, 540), 1);
        var withTiny = new List<Rect> { new(0, 0, 0.4, 0.4), new(1920, 0, 1920, 1080) };
        CheckEqual("屏幕几何：宽高 ≤ 0.5 的幽灵屏被跳过", MonitorGeometry.IndexAt(withTiny, 0.2, 0.2), -1);

        // 重叠（克隆模式）：取列表里靠前那一台，结果必须稳定可复现。
        var cloned = new List<Rect> { new(0, 0, 1920, 1080), new(0, 0, 1920, 1080) };
        CheckEqual("屏幕几何：两块屏重叠时取靠前那台（克隆模式）",
            MonitorGeometry.IndexAt(cloned, 100, 100), 0);

        // ── 四、接线：覆盖层的 PickMonitor 必须与单一真值逐点同值 ──
        /* 这条防的是"又另写一份回去"。上一轮 PickMonitor 是独立实现，
         * 语义与本类完全一致 —— 正因为一致，重写回去时**没有任何测试会红**。
         * 所以这里逐点比对，两边一旦分歧立刻失败。 */
        bool same = true;
        double[] probes = { -100, 0, 0.2, 500, 959.5, 1919, 1920, 1921, 2879, 2880, 3839, 3840, 5000 };
        foreach (double px in probes)
        {
            foreach (double py in probes)
            {
                if (GestureOverlayHost.PickMonitor(monitors, px, py)
                    != MonitorGeometry.IndexAt(monitors, px, py))
                {
                    same = false;
                }
            }
        }
        Check("屏幕几何：GestureOverlayHost.PickMonitor 与单一真值逐点同值（169 个采样点）", same);

        // ── 五、真实枚举：只读调用，必须不抛且至少给一台可用的屏 ──
        bool threw = false;
        List<(Rect Bounds, double Scale)> alive = new();
        try { alive = MonitorGeometry.ProbeAll(); }
        catch { threw = true; }

        Check("屏幕几何：真实枚举显示器不抛（兜底路径存在）", !threw);
        Check("屏幕几何：真实枚举至少给出一台", alive.Count >= 1, alive.Count.ToString());

        bool allUsable = true;
        bool allScaleSane = true;
        foreach (var (bounds, scale) in alive)
        {
            if (!MonitorGeometry.IsUsableRect(bounds.Width, bounds.Height)) allUsable = false;
            if (scale < MonitorGeometry.MinScale || scale > MonitorGeometry.MaxScale) allScaleSane = false;
        }
        Check("屏幕几何：枚举出来的每台屏矩形都可用", allUsable);
        Check("屏幕几何：枚举出来的缩放比都已归一", allScaleSane);

        /* 指针所在那台屏必须能定位到 —— 这是热角/角落/任务栏三条判定的共同前提。 */
        bool located = MonitorGeometry.TryRectAt(960, 540, out Rect at)
                       && MonitorGeometry.IsUsableRect(at.Width, at.Height);
        Check("屏幕几何：能定位指针所在那台屏的矩形", located,
            located ? $"{at.Left},{at.Top},{at.Width}×{at.Height}" : "定位失败");

        /* 根屏原点必须落在枚举出来的某一块上：否则"点在屏幕原点"这种最常见的情形
         * 会返回 -1，而调用方（覆盖层分派）必须显式处理 -1 —— 它一旦没处理，
         * 表现就是"主屏上第一笔手势画不出来"。 */
        if (alive.Count > 0)
        {
            var boundsOnly = new List<Rect>(alive.Count);
            foreach (var (bounds, _) in alive) boundsOnly.Add(bounds);
            Check("屏幕几何：枚举结果能回答'原点在哪台屏'（不为 -1）",
                MonitorGeometry.IndexAt(boundsOnly, 0, 0) >= 0);
        }

        Log.AppendLine($"[观测] 屏幕几何：枚举到 {alive.Count} 台显示器；"
                       + string.Join(" / ", alive.ConvertAll(m =>
                           $"{m.Bounds.Left},{m.Bounds.Top} {m.Bounds.Width}×{m.Bounds.Height} @{m.Scale:0.##}x")));
    }
}
