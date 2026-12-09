using System;
using System.Collections.Generic;
using InputPlus.Core.Gestures;
using InputPlus.Core.Interop;
using InputPlus.Core.Settings;
using InputPlus.UI;

namespace InputPlus;

/// <summary>
/// 自检：v1.7.124 把 `docs/GESTURE-WG2-PARITY.md` 第七节剩下的两处补完 ——
/// <list type="number">
/// <item>候选排序照 WGestures 2 的 `A/m.cs:496-533`：每档取最优 → 按档位升序 →
///       「分数严格更好，或 `min(模板距离, |Δ分数|) &lt; 0.01`」；</item>
/// <item>补点的三条判据（`A/D.cs:169-186`）：`dwExtraInfo == 0`、64 条上限、锚点匹配。</item>
/// </list>
///
/// 两条都是"几年才撞一次"的差别，靠真鼠标试是抽奖。所以钉法分两层：
/// 判据本身做成纯函数直接喂边界值，另加一条**真走引擎**的整链断言
/// （全局和程序两条同形手势，程序那条必须赢）。
/// </summary>
public static partial class SelfTest
{
    private static void TestGestureScopeOrder()
    {
        Section("作用域排序 / 补点判据（照 WG2 的 A/m.cs 与 A/D.cs）");

        /* ── 1. 档位顺序（上游 P.Level()：10 / 100 / 1000 / 10000）─────────
         * 数值不用一样，**顺序**必须一样：特殊目标最具体。 */
        CheckEqual("档位：全局 0（上游 a.R = 10）",
            GestureService.ScopeRank(new MouseGesture { AppPath = "" }), 0);
        CheckEqual("档位：分组 1（上游 a.r = 100）",
            GestureService.ScopeRank(new MouseGesture { AppPath = "group:dev" }), 1);
        CheckEqual("档位：程序 2（上游 a.S = 1000）",
            GestureService.ScopeRank(new MouseGesture { AppPath = @"C:\Apps\browser.exe" }), 2);
        CheckEqual("档位：桌面 3（上游 a.s = 10000）",
            GestureService.ScopeRank(new MouseGesture { AppPath = GestureTarget.DesktopId }), 3);
        CheckEqual("档位：任务栏也是 3",
            GestureService.ScopeRank(new MouseGesture { AppPath = GestureTarget.TaskbarId }), 3);

        /* ── 2. 近似判据的边界（上游 C() = 0.01，`<` 不是 `<=`）────────── */
        Check("近似：分数严格更好就赢（不看模板距离）",
            GestureService.PreferHigherScope(0.030, 0.040, double.PositiveInfinity));
        Check("近似：分数更差，但 |Δ分数| = 0.004 &lt; 0.01 → 赢",
            GestureService.PreferHigherScope(0.044, 0.040, double.PositiveInfinity));
        Check("近似：|Δ分数| 正好 0.01 不算近似（上游是 &lt;）",
            !GestureService.PreferHigherScope(0.050, 0.040, double.PositiveInfinity));
        Check("近似：模板距离 0.008 &lt; 0.01 → 赢（形状一样就算同一件事）",
            GestureService.PreferHigherScope(0.900, 0.040, 0.008));
        Check("近似：模板距离与 |Δ分数| 都 &gt;= 0.01 → 不赢",
            !GestureService.PreferHigherScope(0.080, 0.040, 0.030));
        Check("近似：模板距离取更小的那个（0.005 与 Δ0.03 取 0.005）",
            GestureService.PreferHigherScope(0.070, 0.040, 0.005));

        /* ── 3. 特殊目标的作用域匹配 ─────────────────────────────────────
         * 上游 `B/F.cs:67-82` 按壳窗口判：指针在桌面上时「桌面」这条进候选、
         * 「任务栏」不进 —— 两条互相不能串。 */
        var opts = new GestureOptions();
        var onDesktop = new MouseGesture { AppPath = GestureTarget.DesktopId };
        var onTaskbar = new MouseGesture { AppPath = GestureTarget.TaskbarId };
        var global = new MouseGesture { AppPath = "" };
        var unknown = new MouseGesture { AppPath = "special:startmenu" };

        Check("匹配：全局手势在桌面上也生效", GestureService.AppMatches(global, "explorer.exe", opts, true, false));
        Check("匹配：桌面手势在桌面上生效", GestureService.AppMatches(onDesktop, "explorer.exe", opts, true, false));
        Check("匹配：桌面手势不到任务栏上抢",
            !GestureService.AppMatches(onDesktop, "explorer.exe", opts, false, true));
        Check("匹配：任务栏手势在任务栏上生效",
            GestureService.AppMatches(onTaskbar, "explorer.exe", opts, false, true));
        Check("匹配：任务栏手势不到桌面上抢",
            !GestureService.AppMatches(onTaskbar, "explorer.exe", opts, true, false));
        Check("匹配：两个都不是时特殊手势一律不生效",
            !GestureService.AppMatches(onDesktop, "explorer.exe", opts, false, false));
        Check("匹配：认不出的特殊作用域不生效（别让它变成第二个全局层）",
            !GestureService.AppMatches(unknown, "explorer.exe", opts, true, true));

        /* ── 4. 整链：同形手势，更具体的目标必须赢 ─────────────────────
         * 这一条真走 GestureEngine（不是纯判据）：全局和程序两条路径**完全一样**，
         * 引擎给的距离也完全一样 —— 只有档位能分胜负。 */
        var pts = new List<GestureMath.Pt> { new(100, 100), new(300, 100), new(500, 100) };
        var flat = GestureMath.ToFlat(GestureMath.Normalize(pts));

        var settings = new AppSettings();
        settings.Gestures.Add(new MouseGesture
        {
            Id = "global", Name = "全局", Kind = "stroke", Button = "right",
            Path = flat, Action = "copy"
        });
        settings.Gestures.Add(new MouseGesture
        {
            Id = "app", Name = "程序", Kind = "stroke", Button = "right",
            Path = flat, Action = "winClose", AppPath = @"C:\Apps\browser.exe"
        });
        settings.Gestures.Add(new MouseGesture
        {
            Id = "desk", Name = "桌面", Kind = "stroke", Button = "right",
            Path = flat, Action = "paste", AppPath = GestureTarget.DesktopId
        });

        var inApp = GestureService.PickStroke(
            settings, 0x02, @"C:\Apps\browser.exe", pts, settings.GestureOptions);
        CheckEqual("整链：程序里同形手势取程序那条", inApp.Hit?.Id, "app");

        var onDeskDesktop = GestureService.PickStroke(
            settings, 0x02, @"C:\Windows\explorer.exe", pts, settings.GestureOptions, 0, true, false);
        CheckEqual("整链：桌面上同形手势取「桌面」那条（档位最高）", onDeskDesktop.Hit?.Id, "desk");

        var onDeskTaskbar = GestureService.PickStroke(
            settings, 0x02, @"C:\Windows\explorer.exe", pts, settings.GestureOptions, 0, false, true);
        CheckEqual("整链：任务栏上没有「任务栏」手势 → 退回全局那条", onDeskTaskbar.Hit?.Id, "global");

        /* ── 5. 补点：ExtraInfo / 锚点 / 直线判据（上游 A/D.cs:176-185）──
         * 缓冲是倒序（[0] 最新）。这里手工摆一条"从 (0,0) 拉到 (200,0)"的跳。 */
        var buf = new NativeMethods.MOUSEMOVEPOINT[8];
        void Put(int i, int x, int y, IntPtr extra = default) =>
            buf[i] = new NativeMethods.MOUSEMOVEPOINT { X = x, Y = y, Time = (uint)(100 - i), ExtraInfo = extra };

        /* 锚点是 index 1（当前这一跳的终点），比它老的 2/3/4 是这一跳之间的点。 */
        Put(0, 210, 0);            // 缓冲里比当前点还新的点：不该被收（它在锚点前面）
        Put(1, 200, 0);            // 锚点
        Put(2, 150, 0);
        Put(3, 100, 0);
        Put(4, 50, 0);
        Put(5, 0, 0);
        Put(6, 0, 0);
        Put(7, 0, 0);

        /* 缓冲里 i=5 那个点就在起点 (0,0) 上（a = 0 &lt; 3），会被"重合"那条挡掉，
         * 所以这一跳之间真正能收的是 50 / 100 / 150 三个。 */
        var picked = GestureService.SelectBackfill(buf, 6, 0, 0, 200, 0);
        CheckEqual("补点：只收锚点之后的点，条数 = 3", picked.Count, 3);
        Check("补点：按时间从老到新排（第一个是最老的 50）", picked.Count > 0 && picked[0].X == 50);
        Check("补点：最后一个是 150（锚点自己不重复进）", picked.Count > 0 && picked[^1].X == 150);
        Check("补点：比锚点更新的点（210）不收", picked.TrueForAll(p => p.X != 210));

        /* 注入的点：`SendInput` 造出来的移动不算用户画的（上游 :176 的 dwExtraInfo 判据）。 */
        Put(2, 150, 0, new IntPtr(0x51));
        var noInjected = GestureService.SelectBackfill(buf, 6, 0, 0, 200, 0);
        CheckEqual("补点：dwExtraInfo != 0 的点被丢掉", noInjected.Count, 2);
        Check("补点：被丢掉的是注入那一个", noInjected.TrueForAll(p => p.X != 150));

        /* 锚点不在缓冲里：这一跳和缓冲已经错位，一个都不补（上游不写 label 也不进环）。 */
        CheckEqual("补点：缓冲里找不到当前点 → 一个不补",
            GestureService.SelectBackfill(buf, 6, 0, 0, 777, 0).Count, 0);

        /* 不在这一跳的直线上：属于上一段轨迹，收进来会把形状带歪。 */
        Put(2, 150, 90);
        Check("补点：偏离这条直线的点被丢掉",
            GestureService.SelectBackfill(buf, 6, 0, 0, 200, 0).TrueForAll(p => p.Y == 0));

        /* 和起点重合（a &lt; 3）：没信息量，还会把弧长积分喂出 0 长度段。 */
        Put(2, 2, 0);
        Check("补点：与起点几乎重合的点被丢掉",
            GestureService.SelectBackfill(buf, 6, 0, 0, 200, 0).TrueForAll(p => p.X >= 3));

        /* 上限：一次最多 64 条（上游 `F.A(..., 64)`），这里用小 cap 验"截断真的生效"。 */
        var wide = new NativeMethods.MOUSEMOVEPOINT[80];
        wide[0] = new NativeMethods.MOUSEMOVEPOINT { X = 800, Y = 0 };
        for (int i = 1; i < 80; i++)
            wide[i] = new NativeMethods.MOUSEMOVEPOINT { X = 800 - i * 10, Y = 0 };
        var capped = GestureService.SelectBackfill(wide, 80, 0, 0, 800, 0, 5);
        CheckEqual("补点：cap 生效（最多补 cap 条）", capped.Count, 5);
        Check("补点：cap 取的也是最老的几条", capped.Count == 5 && capped[0].X == 10);

        /* 走真 API 的路径也不能崩：拿一个必然取不到点的坐标问一次。 */
        Check("补点：真 API 在取不到点时安全返回", GestureService.BackfillProbeForTest(0, 0, 0, 0) >= 0);
    }
}
