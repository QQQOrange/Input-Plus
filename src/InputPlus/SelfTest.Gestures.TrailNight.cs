using System;
using System.Windows.Media;
using InputPlus.Core.Gestures;

namespace InputPlus;

/// <summary>
/// 自检：手势轨迹的夜间色（Core/Gestures/TrailNightColor.cs）。
///
/// 这一层只有一条规则 ——「只压明度，别的都不许动」，但每一条都是用户看得见的东西：
/// 色相偏了就是"我选的是橙色，怎么夜里变红了"；alpha 动了就是"未识别的淡灰怎么变实了"；
/// 日间路径只要多走一次 HSL 往返，白天那颗色就会差 ±1，"我配的颜色怎么跟色块不一样"。
///
/// 单独跑：<c>InputPlus.exe --selftest --only=TrailNight</c>。
/// </summary>
public static partial class SelfTest
{
    private static void TestTrailNightColor()
    {
        Section("手势轨迹昼夜色");

        CheckEqual("夜间色：默认系数 0.78", TrailNightColor.DefaultFactor, 0.78);
        CheckEqual("夜间色：默认下限 0.18", TrailNightColor.DefaultFloor, 0.18);

        /* ---- 有彩色：#3B82F6（旧的「正在画」色，也是分键取色框的初始值）----
         * 这是"压暗但还认得出是同一个颜色"的主用例。 */
        var day = RgbaColorText.Parse("#3B82F6", Colors.Black);
        var night = TrailNightColor.Darken(day);
        var dayHsl = TrailNightColor.ToHsl(day);
        var nightHsl = TrailNightColor.ToHsl(night);

        Check("夜间色 #3B82F6：明度下降，且没被压成黑",
            nightHsl.L < dayHsl.L && nightHsl.L > 0.30,
            $"日间 L={dayHsl.L:F3} → 夜间 L={nightHsl.L:F3}");
        /* 色相是 0..360 的环，跨 0/360 时要按环距比，不能直接相减。 */
        double hueDelta = Math.Abs(nightHsl.H - dayHsl.H);
        if (hueDelta > 180.0) hueDelta = 360.0 - hueDelta;
        Check("夜间色 #3B82F6：色相不动（±1.5°）", hueDelta <= 1.5,
            $"ΔH={hueDelta:F2}°");
        Check("夜间色 #3B82F6：饱和度不动（±0.02）",
            Math.Abs(nightHsl.S - dayHsl.S) <= 0.02,
            $"日间 S={dayHsl.S:F3} → 夜间 S={nightHsl.S:F3}");
        CheckEqual("夜间色 #3B82F6：alpha 一个字都不动", night.A, day.A);

        /* ---- 出厂「未识别」色：#00000030 ----
         * 19% 的黑，L 已经是 0，落在下限以下 —— 必须原样返回。
         * 这条要是挂了，屏幕上就是"未识别的淡灰变成了实心黑"。 */
        var faint = RgbaColorText.Parse(RgbaColorText.PathColorNormal, Colors.Black);
        Check("夜间色 #00000030：原样不动（纯黑不提亮也不变实）",
            TrailNightColor.Darken(faint) == faint,
            $"{RgbaColorText.Format(faint)} → {RgbaColorText.Format(TrailNightColor.Darken(faint))}");

        /* ---- 极端亮色：#FFFFFF ----
         * 压到下限为止，不能一路乘到底（乘到底会变成"看得见的灰"但离黑只剩一步）。
         * 注意下限是**明度**下限，不是"亮度"：L=0.18 约等于 #2E2E2E。 */
        var white = Colors.White;
        var whiteNight = TrailNightColor.Darken(white);
        var whiteHsl = TrailNightColor.ToHsl(whiteNight);
        Check("夜间色 #FFFFFF：压暗后仍在下限之上",
            whiteHsl.L >= TrailNightColor.DefaultFloor - 1e-9 && whiteHsl.L < 1.0,
            $"L={whiteHsl.L:F4}");
        CheckEqual("夜间色 #FFFFFF：alpha 仍是不透明", whiteNight.A, (byte)255);

        /* ---- 全透明：屏幕上本来就没有东西 ---- */
        var invisible = Color.FromArgb(0, 0x12, 0x34, 0x56);
        Check("夜间色 A=0：原样返回",
            TrailNightColor.Darken(invisible) == invisible);

        /* ---- 日间路径：逐字节等于输入 ----
         * 这是"白天一点都不能变"的硬钉子。四个通道逐个比，不用 Color 的 == ——
         * 那样 ScRGB 分量也参与比较，读起来反而看不出到底在验什么。 */
        var daySamples = new[]
        {
            RgbaColorText.Parse("#3B82F6", Colors.Black),
            RgbaColorText.Parse("#FF5900FF", Colors.Black),
            RgbaColorText.Parse("#FFD400", Colors.Black),
            RgbaColorText.Parse(RgbaColorText.PathColorNormal, Colors.Black),
            Colors.White,
            Colors.Black,
            Color.FromArgb(0x7F, 0x00, 0xFF, 0x00),
        };
        bool dayExact = true;
        string dayDetail = "";
        foreach (var sample in daySamples)
        {
            var kept = TrailNightColor.Resolve(sample, dark: false);
            if (kept.A == sample.A && kept.R == sample.R && kept.G == sample.G && kept.B == sample.B)
                continue;
            dayExact = false;
            dayDetail = $"{RgbaColorText.Format(sample)} → {RgbaColorText.Format(kept)}";
            break;
        }
        Check("日间路径：逐字节等于输入（白天一点都不变）", dayExact, dayDetail);

        /* ---- 绝不提亮：整个 RGB 立方抽样（6×6×6 = 216 个色）----
         * 不是只验几个手挑的色：HSL 的往返在任何一格出偏差，这条都会挂。 */
        bool neverBrighter = true;
        string brighterDetail = "";
        for (int r = 0; r <= 255 && neverBrighter; r += 51)
        {
            for (int g = 0; g <= 255 && neverBrighter; g += 51)
            {
                for (int b = 0; b <= 255 && neverBrighter; b += 51)
                {
                    var c = Color.FromArgb(255, (byte)r, (byte)g, (byte)b);
                    var n = TrailNightColor.Darken(c);
                    double before = TrailNightColor.ToHsl(c).L;
                    double after = TrailNightColor.ToHsl(n).L;
                    if (after <= before + 1e-9) continue;
                    neverBrighter = false;
                    brighterDetail = $"{RgbaColorText.Format(c)}：L {before:F4} → {after:F4}";
                }
            }
        }
        Check("夜间色：抽样 216 个色，没有一个被提亮", neverBrighter, brighterDetail);

        /* ---- 参数写歪了也不能出怪色 ---- */
        Check("夜间色：系数非有限值（NaN）时原样返回",
            TrailNightColor.Darken(day, double.NaN) == day);
        Check("夜间色：下限非有限值（∞）时原样返回",
            TrailNightColor.Darken(day, TrailNightColor.DefaultFactor, double.PositiveInfinity) == day);
        var deep = Color.FromArgb(255, 0x11, 0x11, 0x11);
        Check("夜间色：下限高于当前明度时不提亮",
            TrailNightColor.Darken(deep, TrailNightColor.DefaultFactor, 0.90) == deep);

        /* ---- ★ v1.9.13：API 形状与"8bit 幂等" ----
         * 名称框接入之后，这一层不再只服务轨迹：它必须是一个**确定**的纯函数 ——
         * 同一个输入调两次得到逐字节相同的结果，HSL 往返在 8bit 上不漂移。
         * 否则名称框每次出现都换一个灰度，用户看到的就是"字色在闪"。 */

        /* 纯黑：L=0 命中下限，原样（"夜间 = 更暗"的反面不是"夜间 = 更亮"）。 */
        Check("夜间色：Darken(纯黑) 原样返回",
            TrailNightColor.Darken(Colors.Black) == Colors.Black);

        /* 深色 `#101010`（L≈0.0627）也在下限以下 —— 原样，绝不许提亮。 */
        var veryDeep = Color.FromArgb(255, 0x10, 0x10, 0x10);
        Check("夜间色：Darken(#101010) 原样返回（L 在下限以下）",
            TrailNightColor.Darken(veryDeep) == veryDeep,
            $"L={TrailNightColor.ToHsl(veryDeep).L:F4}");

        /* 白：L 恰好落在 0.78（255×0.78 = 198.9 → 199 = 0xC7），H/S 仍是 0。
         * 断言写成"≈255×系数 ±2"，不写死 "#C7C7C7" —— 系数一改这条要跟着成立。 */
        Check("夜间色：Darken(#FFFFFF) 的 L == 默认系数（±0.005）",
            Math.Abs(whiteHsl.L - TrailNightColor.DefaultFactor) <= 0.005,
            $"L={whiteHsl.L:F4}，系数={TrailNightColor.DefaultFactor}");
        int gray = (int)Math.Round(255.0 * TrailNightColor.DefaultFactor);
        Check("夜间色：Darken(#FFFFFF) 的 RGB ≈ (199,199,199) ±2（灰阶，色相无意义）",
            Math.Abs(whiteNight.R - gray) <= 2 &&
            Math.Abs(whiteNight.G - gray) <= 2 &&
            Math.Abs(whiteNight.B - gray) <= 2,
            $"{RgbaColorText.Format(whiteNight)}，期望 ≈{gray}");

        /* A 全程不变：从 alpha 0x01 到 0xFF 扫一遍，任一档都不许被改动。
         * `#00000030`（19%）与名称框的 `#8C` 都靠这一条活着。 */
        bool alphaKept = true;
        string alphaDetail = "";
        for (int a = 0; a <= 255; a += 17)
        {
            var c = Color.FromArgb((byte)a, 0x3B, 0x82, 0xF6);
            var n = TrailNightColor.Darken(c);
            if (n.A == c.A) continue;
            alphaKept = false;
            alphaDetail = $"A {c.A} → {n.A}";
            break;
        }
        Check("夜间色：alpha 全程不变（0x00..0xFF 抽样 16 档）", alphaKept, alphaDetail);

        /* 幂等：同一个输入连调两次必须逐字节相同，且 HSL 往返本身 ≤1/通道。
         * 前者防"颜色带随机/状态"，后者防"8bit ↔ double 来回一次就抖 1 个色阶" ——
         * 后者正是 v1.9.12 让日间路径走原值直传的原因。 */
        bool repeatSame = true;
        string repeatDetail = "";
        bool roundTripTight = true;
        string roundTripDetail = "";
        for (int r = 0; r <= 255 && repeatSame && roundTripTight; r += 51)
        {
            for (int g = 0; g <= 255 && repeatSame && roundTripTight; g += 51)
            {
                for (int b = 0; b <= 255 && repeatSame && roundTripTight; b += 51)
                {
                    var c = Color.FromArgb(255, (byte)r, (byte)g, (byte)b);
                    var n1 = TrailNightColor.Darken(c);
                    var n2 = TrailNightColor.Darken(c);
                    if (n1.A != n2.A || n1.R != n2.R || n1.G != n2.G || n1.B != n2.B)
                    {
                        repeatSame = false;
                        repeatDetail = $"{RgbaColorText.Format(c)}：{RgbaColorText.Format(n1)} vs {RgbaColorText.Format(n2)}";
                        continue;
                    }

                    var (h, s, l) = TrailNightColor.ToHsl(c);
                    var back = TrailNightColor.FromHsl(h, s, l, c.A);
                    int dr = Math.Abs(back.R - c.R), dg = Math.Abs(back.G - c.G), db = Math.Abs(back.B - c.B);
                    if (dr <= 1 && dg <= 1 && db <= 1) continue;
                    roundTripTight = false;
                    roundTripDetail = $"{RgbaColorText.Format(c)} → {RgbaColorText.Format(back)}（ΔR{dr} ΔG{dg} ΔB{db}）";
                }
            }
        }
        Check("夜间色：同一输入连调两次逐字节相同（确定性）", repeatSame, repeatDetail);
        Check("夜间色：HSL 往返 8bit 幂等（任一通道误差 ≤1）", roundTripTight, roundTripDetail);

        /* 参数边界：factor≥1 = 不变（原样返回，不做 HSL 往返）；factor≤0 = 收到下限，不炸。 */
        Check("夜间色：factor=1 原样返回（不做 HSL 往返）",
            TrailNightColor.Darken(day, 1.0, TrailNightColor.DefaultFloor) == day);
        var floored = TrailNightColor.Darken(day, 0.0, TrailNightColor.DefaultFloor);
        var flooredHsl = TrailNightColor.ToHsl(floored);
        Check("夜间色：factor=0 收在下限上（钳位，不炸）",
            Math.Abs(flooredHsl.L - TrailNightColor.DefaultFloor) <= 0.005 && floored.A == day.A,
            $"L={flooredHsl.L:F4}");
        Check("夜间色：factor 负数被钳到 0（不炸、不反转成提亮）",
            TrailNightColor.Darken(day, -3.0, TrailNightColor.DefaultFloor) == floored);

        /* ---- 出厂「已识别」色：#FF5900FF（橙红）----
         * 夜间还得是暖色：R 仍是最大分量。压暗要是把色相带跑偏了，
         * 用户看到的就是"我设的橙红夜里变紫了"。 */
        var red = RgbaColorText.Parse(RgbaColorText.PathColorRecognized, Colors.Black);
        var redNight = TrailNightColor.Darken(red);
        Check("夜间色 #FF5900FF：压暗后仍是暖色（R 最大）",
            redNight.R > redNight.G && redNight.G >= redNight.B,
            $"{RgbaColorText.Format(redNight)}");
        Check("夜间色 #FF5900FF：明度确实降了",
            TrailNightColor.ToHsl(redNight).L < TrailNightColor.ToHsl(red).L,
            $"{TrailNightColor.ToHsl(red).L:F3} → {TrailNightColor.ToHsl(redNight).L:F3}");
    }
}
