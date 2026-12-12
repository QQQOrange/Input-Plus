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
        var day = Wg2Color.Parse("#3B82F6", Colors.Black);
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
        var faint = Wg2Color.Parse(Wg2Color.PathColorNormal, Colors.Black);
        Check("夜间色 #00000030：原样不动（纯黑不提亮也不变实）",
            TrailNightColor.Darken(faint) == faint,
            $"{Wg2Color.Format(faint)} → {Wg2Color.Format(TrailNightColor.Darken(faint))}");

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
            Wg2Color.Parse("#3B82F6", Colors.Black),
            Wg2Color.Parse("#FF5900FF", Colors.Black),
            Wg2Color.Parse("#FFD400", Colors.Black),
            Wg2Color.Parse(Wg2Color.PathColorNormal, Colors.Black),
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
            dayDetail = $"{Wg2Color.Format(sample)} → {Wg2Color.Format(kept)}";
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
                    brighterDetail = $"{Wg2Color.Format(c)}：L {before:F4} → {after:F4}";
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

        /* ---- 出厂「已识别」色：#FF5900FF（橙红）----
         * 夜间还得是暖色：R 仍是最大分量。压暗要是把色相带跑偏了，
         * 用户看到的就是"我设的橙红夜里变紫了"。 */
        var red = Wg2Color.Parse(Wg2Color.PathColorRecognized, Colors.Black);
        var redNight = TrailNightColor.Darken(red);
        Check("夜间色 #FF5900FF：压暗后仍是暖色（R 最大）",
            redNight.R > redNight.G && redNight.G >= redNight.B,
            $"{Wg2Color.Format(redNight)}");
        Check("夜间色 #FF5900FF：明度确实降了",
            TrailNightColor.ToHsl(redNight).L < TrailNightColor.ToHsl(red).L,
            $"{TrailNightColor.ToHsl(red).L:F3} → {TrailNightColor.ToHsl(redNight).L:F3}");
    }
}
