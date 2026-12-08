using System;
using System.Collections.Generic;
using System.Globalization;
using InputPlus.Core.Gestures;
using InputPlus.Core.Gestures.WG;

namespace InputPlus;

/// <summary>
/// 自检：从 WGestures 2.9.1 移植过来的手势识别引擎（Core/Gestures/WG/）。
///
/// 这批用例的期望值不是随手定的：下面每一条的边界都来自独立控制台工程跑出的
/// 真实距离（同形手绘两次 ≈ 0.010~0.017，异形 ≈ 0.071~0.130），所以断言一律用区间，
/// 不钉具体小数 —— 换个采样密度数字就会动，但"同形远小于门限、异形远大于门限"不会动。
///
/// 数据一律走 Add 采点（含 18° 合并与取整），别在这里手搓 Signature：
/// 那样测的就不是运行时真正走的那个管线了。
/// </summary>
public static partial class SelfTest
{
    private static void TestWGesturesEngine()
    {
        Section("WGestures 手势引擎（形状距离）");

        // ---- 基线：归一化之后，尺度与采样密度都不该影响同一形状 ----
        var straight = WgBuild(WgLine(0, 0, 400, 0, 101));
        var straightRev = WgBuild(new List<WgVec2> { new WgVec2(400, 0), new WgVec2(0, 0) });
        var straight3 = WgBuild(WgScale(WgLine(0, 0, 400, 0, 101), 3.0));
        var straight03 = WgBuild(WgScale(WgLine(0, 0, 400, 0, 101), 0.3));
        var sine = WgBuild(WgSine(0, 400, 2, 30.0, 40.0));

        CheckEqual("WG 引擎：同一笔与自己距离为 0", straight.DistanceTo(straight), 0.0);
        Check("WG 引擎：首尾颠倒不算同一笔",
            straight.DistanceTo(straightRev) >= WgEngine.MaxDistance - 1e-9,
            WgFmt(straight.DistanceTo(straightRev)));
        Check("WG 引擎：放大 3 倍仍是同一笔（弧长归一化）",
            straight.DistanceTo(straight3) < 1e-9, WgFmt(straight.DistanceTo(straight3)));
        Check("WG 引擎：缩小 0.3 倍仍是同一笔",
            straight.DistanceTo(straight03) < 1e-9, WgFmt(straight.DistanceTo(straight03)));

        // 正弦波 122 点 vs 直线 2 点：源码的"点数比 > 10 倍即不可比"先把它挡掉了，
        // 所以这里拿到的是 +∞ 而不是一个很大的有限值。两者都算"明显不同"。
        double waveVsLine = sine.DistanceTo(straight);
        Check("WG 引擎：正弦波不会认成直线",
            double.IsPositiveInfinity(waveVsLine) || waveVsLine > WgEngine.DefaultThreshold,
            WgFmt(waveVsLine));

        // ---- 平移不变 ----
        var polyPts = WgPolyline(5, new double[] { 0, 0, 200, 0, 200, 200, 400, 200 });
        var poly = WgBuild(polyPts);
        var polyShift = WgBuild(WgTranslate(polyPts, 123, -77));
        CheckEqual("WG 引擎：同形平移距离为 0", poly.DistanceTo(polyShift), 0.0);

        // ---- 真人手绘：同一条形状录两次（模板/输入），都带 ±2px 抖动 ----
        // 这是源码能工作的真实前提：模板本身也是录下来的手绘，点数与输入同量级。
        var tLine = WgBuild(WgJitter(WgLine(0, 0, 400, 0, 81), 2.0, 12));
        var tL = WgBuild(WgJitter(polyPts, 2.0, 11));
        var tWave = WgBuild(WgJitter(WgSine(0, 400, 5, 60.0, 42.0), 2.0, 13));
        var dLine = WgBuild(WgJitter(WgLine(0, 0, 400, 0, 79), 2.0, 22));
        var dL = WgBuild(WgJitter(polyPts, 2.0, 21));
        var dWave = WgBuild(WgJitter(WgSine(0, 400, 5, 60.0, 42.0), 2.0, 23));

        Check("WG 引擎：同一手势手抖两次仍是同一手势",
            dL.DistanceTo(tL) < WgEngine.DefaultThreshold &&
            dLine.DistanceTo(tLine) < WgEngine.DefaultThreshold &&
            dWave.DistanceTo(tWave) < WgEngine.DefaultThreshold,
            "L 形 " + WgFmt(dL.DistanceTo(tL)) + " / 横线 " + WgFmt(dLine.DistanceTo(tLine)) +
            " / 波浪 " + WgFmt(dWave.DistanceTo(tWave)));

        // 异形之间必须拉开：实测最小的一对是 0.071，同形最大 0.017，
        // 这 4 倍差距就是 0.05 这个门限的立足点。
        Check("WG 引擎：不同手势之间的距离远大于门限",
            tLine.DistanceTo(dL) > WgEngine.DefaultThreshold &&
            tLine.DistanceTo(dWave) > WgEngine.DefaultThreshold &&
            tL.DistanceTo(dWave) > WgEngine.DefaultThreshold,
            WgFmt(tLine.DistanceTo(dL)) + " / " + WgFmt(tLine.DistanceTo(dWave)) + " / " +
            WgFmt(tL.DistanceTo(dWave)));

        var templates = new List<WgPath>
        {
            WgPath.FromStroke(tLine),
            WgPath.FromStroke(tL),
            WgPath.FromStroke(tWave)
        };
        CheckEqual("WG 引擎：横线命中横线模板",
            WgEngine.BestMatch(templates, WgPath.FromStroke(dLine), WgEngine.DefaultThreshold), 0);
        CheckEqual("WG 引擎：L 形命中 L 形模板",
            WgEngine.BestMatch(templates, WgPath.FromStroke(dL), WgEngine.DefaultThreshold), 1);
        CheckEqual("WG 引擎：波浪命中波浪模板",
            WgEngine.BestMatch(templates, WgPath.FromStroke(dWave), WgEngine.DefaultThreshold), 2);

        // ---- 各种"不可比"：必须 +∞，不能是 NaN，也不能是个混得过门限的小数 ----
        var dot = WgBuild(new List<WgVec2> { new WgVec2(10, 10) });
        var still = WgBuild(new List<WgVec2> { new WgVec2(50, 50), new WgVec2(50, 50), new WgVec2(50, 50) });
        Check("WG 引擎：单点笔不可比",
            double.IsPositiveInfinity(dot.DistanceTo(straight)), WgFmt(dot.DistanceTo(straight)));
        Check("WG 引擎：零长度笔不可比（NaN 必须堵掉）",
            double.IsPositiveInfinity(still.DistanceTo(still)), WgFmt(still.DistanceTo(still)));
        var saw129 = WgBuild(WgSaw(129));
        var saw128 = WgBuild(WgSaw(128));
        Check("WG 引擎：模板点数上限 128",
            double.IsPositiveInfinity(saw129.DistanceTo(saw129)) &&
            !double.IsPositiveInfinity(saw128.DistanceTo(saw128)),
            WgFmt(saw129.DistanceTo(saw129)) + " / " + WgFmt(saw128.DistanceTo(saw128)));
        Check("WG 引擎：点数相差 10 倍以上不可比",
            double.IsPositiveInfinity(WgBuild(WgSaw(30)).DistanceTo(
                WgBuild(new List<WgVec2> { new WgVec2(0, 0), new WgVec2(30, 0) }))));

        // ---- 多步路径：步数必须相等、角必须是同一个角 ----
        var pathStroke = WgPath.FromStroke(poly);
        var pathCorner = new WgPath().Add(new WgStrokeStep(poly)).Add(new WgCornerStep(WgCorner.LeftTop));
        var pathCornerSame = new WgPath().Add(new WgStrokeStep(polyShift)).Add(new WgCornerStep(WgCorner.LeftTop));
        var pathCornerOther = new WgPath().Add(new WgStrokeStep(poly)).Add(new WgCornerStep(WgCorner.RightBottom));
        CheckEqual("WG 路径：笔画 + 同角两步距离为 0", pathCorner.DistanceTo(pathCornerSame), 0.0);
        Check("WG 路径：角不同即不可比",
            double.IsPositiveInfinity(pathCorner.DistanceTo(pathCornerOther)));
        Check("WG 路径：步数不等即不可比",
            double.IsPositiveInfinity(pathStroke.DistanceTo(pathCorner)));
        Check("WG 路径：前缀匹配只看结构",
            pathCorner.StartsWith(pathStroke) && pathStroke.StartsWith(pathStroke) &&
            !pathStroke.StartsWith(pathCorner));
        CheckEqual("WG 路径：克隆后与原件等价", pathCorner.Clone().DistanceTo(pathCorner), 0.0);

        // ---- 诊断串：识别不灵时第一眼要看的东西 ----
        string desc = WgEngine.Describe(poly);
        Check("WG 引擎：诊断串含点数与长度",
            desc.StartsWith("4", StringComparison.Ordinal) &&
            desc.IndexOf("点 长度", StringComparison.Ordinal) > 0,
            desc);

        // ---- 门限收紧后，同一条手绘也必须被拒（说明门限是真的在起作用） ----
        Check("WG 引擎：门限收紧后同一手势也会被拒",
            WgEngine.BestMatch(templates, WgPath.FromStroke(dL), 0.005) < 0,
            WgFmt(dL.DistanceTo(tL)));
    }

    // ---------------- 数据构造（全部走 Add，与实时识别同一条管线） ----------------

    private static WgStroke WgBuild(List<WgVec2> pts)
    {
        var s = new WgStroke();
        for (int i = 0; i < pts.Count; i++)
        {
            s.Add(pts[i].X, pts[i].Y);
        }

        return s;
    }

    private static List<WgVec2> WgLine(double x0, double y0, double x1, double y1, int n)
    {
        var pts = new List<WgVec2>(n);
        for (int i = 0; i < n; i++)
        {
            double t = n == 1 ? 0.0 : (double)i / (n - 1);
            pts.Add(new WgVec2(x0 + (x1 - x0) * t, y0 + (y1 - y0) * t));
        }

        return pts;
    }

    private static List<WgVec2> WgSine(double x0, double x1, double step, double amp, double period)
    {
        var pts = new List<WgVec2>();
        for (double x = x0; x <= x1 + 1e-9; x += step)
        {
            pts.Add(new WgVec2(x, amp * Math.Sin(x / period)));
        }

        return pts;
    }

    /// <summary>按步长采样一串折线段（x0,y0,x1,y1,x2,y2,…）。</summary>
    private static List<WgVec2> WgPolyline(double step, double[] xy)
    {
        var pts = new List<WgVec2>();
        for (int i = 0; i + 3 < xy.Length; i += 2)
        {
            double x0 = xy[i];
            double y0 = xy[i + 1];
            double x1 = xy[i + 2];
            double y1 = xy[i + 3];
            double len = Math.Sqrt((x1 - x0) * (x1 - x0) + (y1 - y0) * (y1 - y0));
            int n = Math.Max(1, (int)Math.Round(len / step));
            for (int k = 0; k < n; k++)
            {
                double t = (double)k / n;
                pts.Add(new WgVec2(x0 + (x1 - x0) * t, y0 + (y1 - y0) * t));
            }
        }

        pts.Add(new WgVec2(xy[xy.Length - 2], xy[xy.Length - 1]));
        return pts;
    }

    /// <summary>强锯齿：保证 18° 合并吃不掉点，用来打点数上限/点数比这两道门。</summary>
    private static List<WgVec2> WgSaw(int n)
    {
        var pts = new List<WgVec2>(n);
        for (int i = 0; i < n; i++)
        {
            pts.Add(new WgVec2(i * 3, (i % 2 == 0) ? 0 : 60));
        }

        return pts;
    }

    private static List<WgVec2> WgScale(List<WgVec2> pts, double k)
    {
        var r = new List<WgVec2>(pts.Count);
        for (int i = 0; i < pts.Count; i++)
        {
            r.Add(new WgVec2(pts[i].X * k, pts[i].Y * k));
        }

        return r;
    }

    private static List<WgVec2> WgTranslate(List<WgVec2> pts, double dx, double dy)
    {
        var r = new List<WgVec2>(pts.Count);
        for (int i = 0; i < pts.Count; i++)
        {
            r.Add(new WgVec2(pts[i].X + dx, pts[i].Y + dy));
        }

        return r;
    }

    /// <summary>模拟手抖：每个采样点加 ±amp 均匀噪声，种子固定以便复现。</summary>
    private static List<WgVec2> WgJitter(List<WgVec2> pts, double amp, int seed)
    {
        var rnd = new Random(seed);
        var r = new List<WgVec2>(pts.Count);
        for (int i = 0; i < pts.Count; i++)
        {
            double dx = (rnd.NextDouble() * 2.0 - 1.0) * amp;
            double dy = (rnd.NextDouble() * 2.0 - 1.0) * amp;
            r.Add(new WgVec2(pts[i].X + dx, pts[i].Y + dy));
        }

        return r;
    }

    private static string WgFmt(double v)
    {
        if (double.IsPositiveInfinity(v)) { return "+inf"; }
        if (double.IsNaN(v)) { return "NaN"; }
        return v.ToString("0.000000", CultureInfo.InvariantCulture);
    }

    /// <summary>
    /// 自检：WGestures 2 的「移到边/角」(MoveToEdgeCorner) 该怎么翻译。
    ///
    /// 它的 <c>EdgeCorner.Value</c> 是**位掩码**：1=左、2=上、4=右、8=下，
    /// 两条边相加就是一个角（3=左上、6=右上、9=左下、12=右下）。
    /// 老代码正好反着理解：把 1/2/4/8 当"四个角"、3/6/9/12 当"整条边" ——
    /// 于是「左边缘 + 滚轮」的音量键被导成"不按键 + 滚轮"（永远触发不了），
    /// 「右上角悬停」因为 6 不在表里直接归零。用户看到的就是"边缘手势没了"（2026-11-29）。
    /// </summary>
    private static void TestWgImportEdgeCorner()
    {
        Section("WGestures 导入：边/角手势");

        const string json = """
        {
          "General": { "Intents": [
            { "Name": "音量-", "Gesture": [
                { "$type": "MoveToEdgeCorner", "EdgeCorner": { "Value": 1 } },
                { "$type": "KeyDown", "Key": "VSCROLL:-120" } ],
              "Command": { "$type": "SendKeys", "Keys": "^c" } },
            { "Name": "右上角悬停", "Gesture": [
                { "$type": "MoveToEdgeCorner", "EdgeCorner": { "Value": 6 } } ],
              "Command": { "$type": "SendKeys", "Keys": "^v" } },
            { "Name": "右上角滚轮", "Gesture": [
                { "$type": "MoveToEdgeCorner", "EdgeCorner": { "Value": 6 } },
                { "$type": "KeyDown", "Key": "VSCROLL:120" } ],
              "Command": { "$type": "SendKeys", "Keys": "^t" } },
            { "Name": "左上角悬停", "Gesture": [
                { "$type": "MoveToEdgeCorner", "EdgeCorner": { "Value": 3 } } ],
              "Command": { "$type": "SendKeys", "Keys": "^n" } }
          ] }
        }
        """;

        string path = System.IO.Path.Combine(
            System.IO.Path.GetTempPath(), "wg-edge-" + Guid.NewGuid().ToString("N") + ".json");
        System.IO.File.WriteAllText(path, json, new System.Text.UTF8Encoding(false));
        try
        {
            var settings = new Core.Settings.AppSettings();
            Core.Gestures.WGesturesImporter.ImportFile(path, settings);
            var byName = new Dictionary<string, Core.Gestures.MouseGesture>(StringComparer.Ordinal);
            foreach (var g in settings.Gestures) byName[g.Name] = g;

            bool volume = byName.TryGetValue("音量-", out var v)
                          && v.Kind == "edgewheel" && v.Edge == 4 && v.Wheel == 1;
            Check("WG 导入：左边缘 + 滚轮 → 贴边滚轮（左边缘、向下滚）", volume,
                byName.TryGetValue("音量-", out var v2) ? $"{v2.Kind} edge={v2.Edge} wheel={v2.Wheel}" : "缺失");

            bool hot = byName.TryGetValue("右上角悬停", out var h)
                       && h.Kind == "hotcorner" && h.Corner == 2 && h.Button.Length == 0;
            Check("WG 导入：右上角单独悬停 → 热角（右上、不带按键）", hot,
                byName.TryGetValue("右上角悬停", out var h2) ? $"{h2.Kind} corner={h2.Corner} button='{h2.Button}'" : "缺失");

            bool cornerWheel = byName.TryGetValue("右上角滚轮", out var cw)
                               && cw.Kind == "edgewheel" && cw.Edge == 1;
            Check("WG 导入：右上角 + 滚轮 → 贴上边缘的滚轮", cornerWheel,
                byName.TryGetValue("右上角滚轮", out var cw2) ? $"{cw2.Kind} edge={cw2.Edge}" : "缺失");

            bool leftTop = byName.TryGetValue("左上角悬停", out var lt)
                           && lt.Kind == "hotcorner" && lt.Corner == 1;
            Check("WG 导入：左上角悬停 → 热角（左上）", leftTop,
                byName.TryGetValue("左上角悬停", out var lt2) ? $"{lt2.Kind} corner={lt2.Corner}" : "缺失");
        }
        finally
        {
            try { System.IO.File.Delete(path); } catch { }
        }
    }

    /// <summary>
    /// v1.7.115：从 WG2 导入时，外观/时序偏好也要跟着搬（prefs.json）。
    ///
    /// 这一批断言盯的是三件事：
    ///   ① 该读的读进来了（用户 2026-12-08 那份 prefs 的真实数值）；
    ///   ② 文件里没写的键**不许**拿默认值去覆盖用户已经调好的设置；
    ///   ③ 越界/坏值当"没写"（手改坏的配置不该把手感带歪）。
    /// 另外"第二次应用必须一条都不改"—— 导入是幂等的，重复导不该反复写盘。
    /// </summary>
    private static void TestWgPrefs()
    {
        Section("WGestures 偏好导入（外观/时序）");

        /* 用户 2026-12-08 的真机 prefs 摘录（只留与本用例相关的键）。 */
        const string real = """
        {"AutoStart":false,"ShowPath":true,"ShowGestureName":true,
         "PathColorNormal":"#00000030","PathColorRecognized":"#35B3FFFF",
         "LabelColorNormal":"#00000030","LabelColorExecuted":"#20D678E6",
         "PathLineWidth":1.73,"LabelBorderWidth":1.0,"PathBorderWidth":1.0,
         "GestureNamePos":0.17,"FadeOutExecuted":false,
         "ShowStartDragTimeoutIndicator":true,"StrokeMinMove":30,"StartDragTimeout":500}
        """;

        var prefs = InputPlus.Core.Gestures.WGesturesPrefs.Read(
            System.Text.Json.JsonDocument.Parse(real).RootElement);
        Check("偏好导入：认出了 prefs 里的项", prefs != null && prefs.Count >= 10,
            prefs == null ? "null" : prefs.Count.ToString());

        var settings = new InputPlus.Core.Settings.AppSettings();
        var skipped = new List<string>();
        var lines = InputPlus.Core.Gestures.WGesturesPrefs.Apply(prefs!, settings, skipped);
        var go = settings.GestureOptions;
        var label = settings.GestureLabel;

        Check("偏好导入：轨迹粗细 1.73（出厂 2.0 被改掉）",
            Math.Abs(go.PathLineWidth - 1.73) < 1e-9, go.PathLineWidth.ToString("0.##"));
        Check("偏好导入：轨迹色 #35B3FFFF",
            go.PathColorRecognized == "#35B3FFFF", go.PathColorRecognized);
        Check("偏好导入：未识别轨迹色 #00000030",
            go.PathColorNormal == "#00000030", go.PathColorNormal);
        Check("偏好导入：执行后不淡出（WG2 的 FadeOutExecuted=false）",
            go.FadeOutExecuted == false, go.FadeOutExecuted.ToString());
        Check("偏好导入：名称框位置 0.17",
            Math.Abs(label.Position - 0.17) < 1e-9, label.Position.ToString("0.##"));
        Check("偏好导入：名称框描边 1",
            Math.Abs(label.BorderWidth - 1) < 1e-9, label.BorderWidth.ToString("0.##"));
        Check("偏好导入：已执行名称色 #20D678E6",
            label.ColorExecuted == "#20D678E6", label.ColorExecuted);
        Check("偏好导入：判拖拽门限照搬 500ms（v1.7.117 起补发在超时当场，与 WG2 一致）",
            go.StartDragTimeoutMs == 500 && skipped.Count == 0,
            $"timeout={go.StartDragTimeoutMs} skipped={skipped.Count}");
        Check("偏好导入：最小识别距离 30px",
            go.MinMove == 30, go.MinMove.ToString());
        Check("偏好导入：有改动就留痕（每条都带旧值→新值）",
            lines.Count >= 4 && lines.TrueForAll(l => l.Contains('→')), "×" + lines.Count);

        /* 幂等：同一份 prefs 再应用一次，一条都不该改。 */
        var again = InputPlus.Core.Gestures.WGesturesPrefs.Apply(prefs!, settings);
        Check("偏好导入：重复应用不再改动（幂等）", again.Count == 0, "×" + again.Count);

        /* 只写了一个键的 prefs：其余项必须保持默认，不许被"默认值"冲掉。 */
        var only = InputPlus.Core.Gestures.WGesturesPrefs.Read(
            System.Text.Json.JsonDocument.Parse("""{"PathColorRecognized":"#11223344"}""").RootElement);
        var s2 = new InputPlus.Core.Settings.AppSettings();
        s2.GestureOptions.PathLineWidth = 3.25;      // 用户自己调过的值
        s2.GestureLabel.Position = 0.6;
        InputPlus.Core.Gestures.WGesturesPrefs.Apply(only!, s2);
        Check("偏好导入：没写的键不动用户的设置（线宽 3.25 保住）",
            Math.Abs(s2.GestureOptions.PathLineWidth - 3.25) < 1e-9,
            s2.GestureOptions.PathLineWidth.ToString("0.##"));
        Check("偏好导入：没写的键不动用户的设置（位置 0.6 保住）",
            Math.Abs(s2.GestureLabel.Position - 0.6) < 1e-9,
            s2.GestureLabel.Position.ToString("0.##"));
        Check("偏好导入：写了的键照改（#11223344）",
            s2.GestureOptions.PathColorRecognized == "#11223344", s2.GestureOptions.PathColorRecognized);

        /* 越界与坏值：一律当"没写"。 */
        var bad = InputPlus.Core.Gestures.WGesturesPrefs.Read(
            System.Text.Json.JsonDocument.Parse(
                """{"PathLineWidth":99,"GestureNamePos":-3,"PathColorRecognized":"红色","StrokeMinMove":"abc"}""")
                .RootElement);
        Check("偏好导入：越界/坏值全部忽略（读不出任何一项）", bad == null,
            bad == null ? "ok" : "×" + bad.Count);

        /* 一个键都没有 → null，调用方据此说"外观保持当前设置"。 */
        Check("偏好导入：空对象不产生任何改动",
            InputPlus.Core.Gestures.WGesturesPrefs.Read(
                System.Text.Json.JsonDocument.Parse("{}").RootElement) == null);

        /* 接线：导入流程真的会去找 prefs.json（CLI 那条路 + 首次自动导入那条路）。 */
        var importRun = typeof(InputPlus.Core.Gestures.GestureImport)
            .GetMethod("PrefsPath", System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.NonPublic);
        Check("偏好导入：导入流程里有「找 prefs.json」这一步", importRun != null);
    }

    /// <summary>
    /// 起手位置约束（v1.7.116）：「先甩到边/角，再画这一笔」。
    ///
    /// 现场（用户 2026-12-08 的配置 + `--gesture-probe` 实测）：
    ///   · 「休眠」= 左边缘 + 右键 + ↓→，「关闭」= ↓→ —— 导入时前者那个
    ///     MoveToEdgeCorner 步被丢掉，两条形状一模一样（probe 距离 **0.0000**），
    ///     各 1/3 的识别率，互相认成对方；
    ///   · 「任务管理器」= 上边缘 + ↑↓↑↓，退化成"在任何地方画都触发"。
    /// 修法是把它存成 MouseGesture.StartEdge/StartCorner，让模板变成**两步**
    /// （角步 + 笔画），识别时按"这一笔从哪儿起手"分层。
    ///
    /// 下面钉三件事：位置判得对、位置不同就不可比、分层能分出胜负。
    /// </summary>
    private static void TestStartConstraint()
    {
        Section("手势起手位置约束（边/角 + 笔画）");

        const double W = 1920, H = 1080;
        int top = InputPlus.Core.Gestures.Wg2Triggers.EdgeTop;
        int right = InputPlus.Core.Gestures.Wg2Triggers.EdgeRight;
        int bottom = InputPlus.Core.Gestures.Wg2Triggers.EdgeBottom;
        int left = InputPlus.Core.Gestures.Wg2Triggers.EdgeLeft;

        int Zone(double x, double y) =>
            InputPlus.Core.Gestures.Wg2EdgeTrack.ZoneOf(0, 0, W, H, x, y);

        /* ── 1. 边角判定：规则照 O.cs 的"进入"分支 ───────────────────── */
        Check("起手判定：左上角 = 上+左", Zone(2, 2) == (top | left), $"{Zone(2, 2)}");
        Check("起手判定：右上角 = 上+右", Zone(W - 2, 2) == (top | right), $"{Zone(W - 2, 2)}");
        Check("起手判定：右下角 = 右+下", Zone(W - 2, H - 2) == (right | bottom), $"{Zone(W - 2, H - 2)}");
        Check("起手判定：左下角 = 左+下", Zone(2, H - 2) == (left | bottom), $"{Zone(2, H - 2)}");
        Check("起手判定：左边缘中段 = 纯左", Zone(2, H / 2) == left, $"{Zone(2, H / 2)}");
        Check("起手判定：屏幕中间什么都不算", Zone(W / 2, H / 2) == 0, $"{Zone(W / 2, H / 2)}");
        /* 离角不到 100px 的地方**不算边** —— 那是角的地盘（O.cs 的 b_f=100）。
         * 少了这一条，"贴着上边缘从角上往右蹭"会在角与边之间来回切换。 */
        Check("起手判定：贴左边但离上角只有 50px → 不算边（角的地盘）",
            Zone(2, 50) == 0, $"{Zone(2, 50)}");
        Check("起手判定：贴左边且离两端都远 → 算左边缘",
            Zone(2, H / 2) == left, $"{Zone(2, H / 2)}");

        /* ── 2. 两套编号的映射 ───────────────────────────────────────── */
        Check("映射：掩码(上+左) → 左上角", GestureEngine.ZoneOfMask(top | left) == WgCorner.LeftTop);
        Check("映射：掩码(左) → 左边缘", GestureEngine.ZoneOfMask(left) == WgCorner.LeftEdge);
        Check("映射：掩码(2,右) → 右边缘", GestureEngine.ZoneOfMask(right) == WgCorner.RightEdge);
        Check("映射：掩码(4,下) → 下边缘", GestureEngine.ZoneOfMask(bottom) == WgCorner.BottomEdge);
        Check("映射：掩码(0) → 不限", GestureEngine.ZoneOfMask(0) == WgCorner.None);

        Check("映射：StartCorner=1 → 左上角",
            GestureEngine.StartZoneOf(new MouseGesture { StartCorner = 1 }) == WgCorner.LeftTop);
        Check("映射：StartEdge=4 → 左边缘",
            GestureEngine.StartZoneOf(new MouseGesture { StartEdge = 4 }) == WgCorner.LeftEdge);
        Check("映射：没约束 → 不限",
            GestureEngine.StartZoneOf(new MouseGesture()) == WgCorner.None);
        Check("映射：同时写了角和边 → 只认角",
            GestureEngine.StartZoneOf(new MouseGesture { StartCorner = 2, StartEdge = 4 })
                == WgCorner.RightTop);

        /* ── 3. 模板：带约束的是两步，不带约束的是一步 ───────────────── */
        var down = new List<GestureMath.Pt>();
        for (int i = 0; i <= 20; i++) down.Add(new GestureMath.Pt(500, 200 + i * 20));   // 下 400px
        for (int i = 1; i <= 20; i++) down.Add(new GestureMath.Pt(500 + i * 20, 600));   // 右 400px

        var shape = GestureMath.ToFlat(GestureMath.Normalize(down));

        var close = new MouseGesture
        {
            Id = "c", Name = "关闭", Kind = "stroke", Button = "right",
            Path = new List<int>(shape), Pattern = "↓→"
        };
        var sleep = new MouseGesture
        {
            Id = "s", Name = "休眠", Kind = "stroke", Button = "right",
            Path = new List<int>(shape), Pattern = "↓→", StartEdge = 4
        };

        var tplClose = GestureEngine.TemplateFor(close);
        var tplSleep = GestureEngine.TemplateFor(sleep);
        Check("模板：无约束是一条", tplClose is { Count: 1 }, tplClose?.Count.ToString() ?? "null");
        Check("模板：带起手约束是两步（先到边上，再画这一笔）",
            tplSleep is { Count: 2 }, tplSleep?.Count.ToString() ?? "null");
        Check("模板：带约束的第一步是角步、第二步是笔画",
            tplSleep is { Count: 2 }
            && tplSleep.Steps[0] is WgCornerStep { Corner: WgCorner.LeftEdge }
            && tplSleep.Steps[1] is WgStrokeStep);

        /* ── 4. 位置不对就不可比（这是"两条不同手势"的全部依据） ─────── */
        double plainDist = GestureEngine.Distance(close, down, WgCorner.None);
        double edgeDist = GestureEngine.Distance(sleep, down, WgCorner.LeftEdge);
        double wrongPlace = GestureEngine.Distance(sleep, down, WgCorner.None);
        double wrongEdge = GestureEngine.Distance(sleep, down, WgCorner.TopEdge);

        Check("距离：普通手势随时能比", !double.IsPositiveInfinity(plainDist), $"{plainDist:0.0000}");
        Check("距离：带约束的从左边起手 → 能比", !double.IsPositiveInfinity(edgeDist), $"{edgeDist:0.0000}");
        Check("距离：带约束的没从边上起手 → 不可比", double.IsPositiveInfinity(wrongPlace),
            $"{wrongPlace}");
        Check("距离：带约束的从**别的**边上起手 → 也不可比", double.IsPositiveInfinity(wrongEdge),
            $"{wrongEdge}");

        /* ── 5. 分层：左边起手是休眠，屏幕中间是关闭 ─────────────────── */
        var opts = new Core.Settings.AppSettings().GestureOptions;
        var both = new List<MouseGesture> { close, sleep };

        var atLeft = InputPlus.UI.GestureService.MatchLayered(both, down, opts, WgCorner.LeftEdge);
        var atMiddle = InputPlus.UI.GestureService.MatchLayered(both, down, opts, WgCorner.None);

        Check("分层：在左边缘起手画 ↓→ → 休眠（不是关闭）",
            ReferenceEquals(atLeft.Hit, sleep), atLeft.Hit?.Name ?? "未命中");
        Check("分层：在屏幕中间画 ↓→ → 关闭（不是休眠）",
            ReferenceEquals(atMiddle.Hit, close), atMiddle.Hit?.Name ?? "未命中");

        /* ── 6. 导入器：MoveToEdgeCorner + Stroke 的位置要落到 StartEdge ── */
        const string json = """
        {
          "General": { "Intents": [
            { "Name": "休眠", "Gesture": [
                { "$type": "MoveToEdgeCorner", "EdgeCorner": { "Value": 1 } },
                { "$type": "KeyDown", "Key": "MOUSE:1" },
                { "$type": "Stroke", "P": [0,0, 0,50, 50,50] } ],
              "Command": { "$type": "Cmd", "Code": "shutdown /h" } },
            { "Name": "任务管理器", "ExecuteOnRecognize": true, "Gesture": [
                { "$type": "MoveToEdgeCorner", "EdgeCorner": { "Value": 2 } },
                { "$type": "Stroke", "P": [50,50, 50,0, 50,50, 50,0, 50,50] } ],
              "Command": { "$type": "Cmd", "Code": "taskmgr" } },
            { "Name": "关闭", "Gesture": [
                { "$type": "KeyDown", "Key": "MOUSE:1" },
                { "$type": "Stroke", "P": [0,0, 0,50, 50,50] } ],
              "Command": { "$type": "SendKeys", "Keys": "^w" } }
          ] }
        }
        """;

        string path = System.IO.Path.Combine(
            System.IO.Path.GetTempPath(), "wg-start-" + Guid.NewGuid().ToString("N") + ".json");
        System.IO.File.WriteAllText(path, json, new System.Text.UTF8Encoding(false));
        try
        {
            var settings = new Core.Settings.AppSettings();
            InputPlus.Core.Gestures.WGesturesImporter.ImportFile(path, settings);
            var list = settings.Gestures;

            MouseGesture? Find(string name) => list.Find(g => g.Name == name);

            var impSleep = Find("休眠");
            var impTask = Find("任务管理器");
            var impClose = Find("关闭");

            Check("导入：休眠 带上了「左边缘」起手约束",
                impSleep != null && impSleep.StartEdge == 4,
                impSleep == null ? "没导进来" : $"StartEdge={impSleep.StartEdge}");
            Check("导入：任务管理器 带上了「上边缘」起手约束",
                impTask != null && impTask.StartEdge == 1,
                impTask == null ? "没导进来" : $"StartEdge={impTask.StartEdge}");
            Check("导入：关闭 没有起手约束（它本来就是全局笔画）",
                impClose != null && !impClose.HasStartConstraint,
                impClose == null ? "没导进来" : $"edge={impClose.StartEdge} corner={impClose.StartCorner}");
            Check("导入：任务管理器的「认出来就执行」也搬了",
                impTask != null && impTask.Immediate, impTask?.Immediate.ToString() ?? "没导进来");
            Check("导入：普通手势不会被误加上「认出来就执行」",
                impClose != null && !impClose.Immediate, impClose?.Immediate.ToString() ?? "没导进来");
        }
        finally
        {
            try { System.IO.File.Delete(path); } catch { /* 临时文件删不掉不影响结论 */ }
        }
    }

    /// <summary>
    /// 「判拖拽」门限与"当场补发"（v1.7.117）。
    ///
    /// 上游语义（`B/d.cs:237-250` + `B/d.cs:267-269`）：按下之后过了 StartDragTimeout
    /// 才越过起手门限 → 判为拖拽，取消手势并把这一次点击**当场**还给你，
    /// 右键菜单在还按着的时候就弹出来。以前我们只在抬起时补发，用户看到的是
    /// "按住右键停一下，菜单不出来"。
    ///
    /// 这里只断言判定本身（纯函数）；"当场 vs 抬起"由调用点保证，
    /// 调用点只有一处，见 OnPoll 的 drag-timeout 分支。
    /// </summary>
    private static void TestDragTimeout()
    {
        Section("手势判拖拽（超时当场还键）");

        const int Right = 0x02, X1 = 0x05, X2 = 0x06, Left = 0x01;

        CheckEqual("判拖拽：0 = 关闭，再久也不算超时",
            InputPlus.UI.GestureService.IsDragTimeout(Right, 0, 100000), false);
        CheckEqual("判拖拽：0 = 关闭时门限也是 0",
            InputPlus.UI.GestureService.DragLimitFor(Right, 0), 0);

        CheckEqual("判拖拽：右键 500ms 门限，400ms 不算",
            InputPlus.UI.GestureService.IsDragTimeout(Right, 500, 400), false);
        CheckEqual("判拖拽：右键 500ms 门限，501ms 算（严格大于，与上游 `>` 一致）",
            InputPlus.UI.GestureService.IsDragTimeout(Right, 500, 501), true);
        CheckEqual("判拖拽：正好 500ms 不算（边界）",
            InputPlus.UI.GestureService.IsDragTimeout(Right, 500, 500), false);

        /* 侧键下限 500ms（WG2 `B/d.cs:237-244`）：配置比 500 小时按 500 算。 */
        CheckEqual("判拖拽：侧键 X1 的门限被抬到 500ms",
            InputPlus.UI.GestureService.DragLimitFor(X1, 250), 500);
        CheckEqual("判拖拽：侧键 X2 的门限被抬到 500ms",
            InputPlus.UI.GestureService.DragLimitFor(X2, 250), 500);
        CheckEqual("判拖拽：侧键 250ms 配置下，300ms 还不算（下限挡住了）",
            InputPlus.UI.GestureService.IsDragTimeout(X1, 250, 300), false);
        CheckEqual("判拖拽：侧键 250ms 配置下，600ms 才算",
            InputPlus.UI.GestureService.IsDragTimeout(X1, 250, 600), true);
        CheckEqual("判拖拽：右键不受侧键下限影响（250 就是 250）",
            InputPlus.UI.GestureService.DragLimitFor(Right, 250), 250);
        CheckEqual("判拖拽：左键同样不受下限影响",
            InputPlus.UI.GestureService.DragLimitFor(Left, 250), 250);
        CheckEqual("判拖拽：配置大于 500 时侧键保持配置值",
            InputPlus.UI.GestureService.DragLimitFor(X1, 800), 800);

        /* 导入：WG2 的 prefs 里 StartDragTimeout=500 现在要写进去。 */
        var prefs = InputPlus.Core.Gestures.WGesturesPrefs.Read(
            System.Text.Json.JsonDocument.Parse("""{"StartDragTimeout":500}""").RootElement);
        var settings = new Core.Settings.AppSettings();
        var skipped = new List<string>();
        var lines = InputPlus.Core.Gestures.WGesturesPrefs.Apply(prefs!, settings, skipped);
        CheckEqual("导入：StartDragTimeout 500 真的写进设置",
            settings.GestureOptions.StartDragTimeoutMs, 500);
        Check("导入：这一项不再进「跳过」清单", skipped.Count == 0, "×" + skipped.Count);
        Check("导入：改动留痕带旧值→新值",
            lines.Count == 1 && lines[0].Contains('→'), string.Join(" | ", lines));
    }
}
