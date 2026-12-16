using System;
using System.Windows.Media;

namespace InputPlus.Core.Gestures;

/// <summary>
/// 夜间轨迹色：把用户选的**日间色**压暗几个度。
///
/// 用户 2026-12-12 的需求原话：白天用他选的颜色，夜间让同一个颜色「深几个度」。
/// 夜间色**不是自选**，也**不新增设置项** —— 设置页那颗色块永远显示日间色，
/// 夜间色是同一颗色在暗色外观下的默认自带变形。
///
/// 三条设计约束，改之前先读完：
/// <list type="number">
/// <item>**只压 HSL 的 L**，H / S / A 一个都不碰。A 尤其不能动：
///   <c>#00000030</c>（出厂「未识别」色）的 19% 就是它的语义 —— "没认出来"的淡灰，
///   动 alpha 等于改了观感，那不是"换个颜色"。</item>
/// <item>**用乘不用加减**。<c>#FFD400</c> 这种高明度色减 0.1 掉的是观感的一半；
///   乘 0.78 才是"暗几个度"的一致步长（暗色系变化小、亮色系变化大，和人眼一致）。</item>
/// <item>**绝不提亮**。L 已经在下限以下（纯黑就是纯黑）时原样返回 ——
///   "夜间 = 更暗"的反面不是"夜间 = 更亮"。</item>
/// </list>
///
/// 为什么单独一个文件而不是塞进 <see cref="RgbaColorText"/>：那一层是 WGestures 2 的
/// 颜色串口径（解析 / 格式化 / 归一化），昼夜变形是我们自己的派生规则，
/// 两者混在一起以后谁都不敢改其中一个。
///
/// ★ v1.9.13：**手势名称框也走这里**。用户 2026-12-12 追发的原话是
/// 「记得手势名称也要一起暗几度……**以相同的程度**」——"相同的程度"落在代码上
/// 就是"同一个 <see cref="DefaultFactor"/>、同一个 <see cref="Darken(Color)"/>"，
/// 不是两处各乘一个 0.78。名称框那边只多一件事：底色压暗之后**仍然**要走
/// 它自己的 <c>0x8C</c> 不透明度下限（见 GestureOverlayWindow.ApplyLabelLook）。
/// </summary>
public static class TrailNightColor
{
    /// <summary>
    /// 夜间明度系数：L' = L × 0.78（约"暗两度"，同一个色仍然一眼认得出）。
    ///
    /// ★ v1.9.13：**这是全仓唯一的夜间系数**。手势轨迹与手势名称框都调
    /// <see cref="Darken(Color)"/> 这一个单参重载，谁也不许再写第二个
    /// `LabelNightFactor` 之类的常量 —— 用户的要求是名称框与轨迹"以相同的程度"变暗，
    /// 那必须是编译期保证（同一个常量），不是两处各写 0.78 靠人眼对齐。
    /// </summary>
    public const double DefaultFactor = 0.78;

    /// <summary>
    /// 夜间明度下限：L 收到 0.18 为止（约 #2E2E2E 的明度）。
    /// 有了它，<c>#FFFFFF</c> 这种极端亮色也不会被压成"看不见"，而纯黑仍然原样。
    /// </summary>
    public const double DefaultFloor = 0.18;

    /// <summary>
    /// 渲染入口：日间原样、夜间压暗。**日间这一支必须逐字节等于入参**
    /// （白天一点都不能变），所以白天走的是原值直传，不过 HSL 往返 ——
    /// 往返一次 RGB→HSL→RGB 就会差 ±1，那就是"白天颜色被悄悄改了"。
    /// </summary>
    public static Color Resolve(Color day, bool dark) => dark ? Darken(day) : day;

    /// <summary>
    /// 按默认系数压暗 —— 轨迹与名称框共用这一支（"相同的程度"）。
    ///
    /// 单独给一个单参重载而不是让调用方写 <c>Darken(c, 0.78)</c>：调用点不该再出现
    /// 系数这个数字，改系数时才只有 <see cref="DefaultFactor"/> 一处要动。
    /// </summary>
    public static Color Darken(Color day) => Darken(day, DefaultFactor, DefaultFloor);

    /// <summary>
    /// 把 <paramref name="day"/> 压暗：转 HSL、只压 L、H/S/A 原样带回。
    /// </summary>
    /// <param name="day">日间色（用户的配置色）。</param>
    /// <param name="factor">明度系数，默认 <see cref="DefaultFactor"/>。≥1 等于不变。</param>
    /// <param name="floor">明度下限，默认 <see cref="DefaultFloor"/>。</param>
    public static Color Darken(Color day, double factor, double floor = DefaultFloor)
    {
        /* 非有限值（NaN / ±∞）原样退回。不退回的话 HSL 会一路算成 NaN，
         * 最后被 ToByte 的 Clamp 截成 0 —— 整条轨迹变纯黑，比"没压暗"糟得多。
         * 这一条就是断言：宁可不动，也不许把一个有颜色的东西变成黑的。 */
        if (!double.IsFinite(factor) || !double.IsFinite(floor)) return day;

        /* 参数收进合法区间：factor=1 等于不变，factor=0 落到下限；
         * floor 收在 [0,1]，否则它自己就能把颜色顶到更亮。
         * 这两行是"参数写歪了也不出怪色"的兜底，不是给正常路径用的。 */
        factor = Math.Clamp(factor, 0.0, 1.0);
        floor = Math.Clamp(floor, 0.0, 1.0);

        /* 系数收到 1 就是"不压暗"。原样返回而不是继续往下走一次 HSL 往返 ——
         * 往返一次就差 ±1，"设成不变却变了 1 个色阶"是最难查的那种偏差。
         * 0.88 / 0.78 这类真实系数不会命中这一支。 */
        if (factor >= 1.0) return day;

        /* 全透明 = 屏幕上什么都没有。原样退回：动 RGB 也看不见，
         * 反而会让人以为"夜里配色变了"。出厂「未识别」色就是靠 alpha 说话的。 */
        if (day.A == 0) return day;

        var (h, s, l) = ToHsl(day);

        /* 已经是暗的（L 落在下限以下）：原样退回。**绝不许提亮** ——
         * 用户把轨迹色设成 #111111 就是想要深色，夜里再把它抬起来是反着干。 */
        if (l <= floor) return day;

        double night = Math.Min(Math.Max(l * factor, floor), l);

        return FromHsl(h, s, night, day.A);
    }

    /// <summary>
    /// RGB → HSL。<paramref name="c"/> 的 alpha 不在结果里（调用方自己带着走）。
    /// </summary>
    internal static (double H, double S, double L) ToHsl(Color c)
    {
        double r = c.R / 255.0, g = c.G / 255.0, b = c.B / 255.0;
        double max = Math.Max(r, Math.Max(g, b));
        double min = Math.Min(r, Math.Min(g, b));
        double l = (max + min) / 2.0;
        double d = max - min;

        /* 灰阶（含纯黑 / 纯白）：色相与饱和度都没有定义，一律归 0。
         * 这一支是 #00000030 与 #FFFFFF 的必经之路。 */
        if (d <= 0) return (0.0, 0.0, l);

        double s = l > 0.5 ? d / (2.0 - max - min) : d / (max + min);

        double h;
        if (max == r) h = (g - b) / d + (g < b ? 6.0 : 0.0);
        else if (max == g) h = (b - r) / d + 2.0;
        else h = (r - g) / d + 4.0;

        return (h * 60.0, s, l);
    }

    /// <summary>
    /// HSL → RGB：<paramref name="a"/> 是原色带的 alpha，原样写回。
    /// 标准弦长公式（H 用度，S / L 用 0..1），没有走 WPF 的 <c>Color.FromScRgb</c>：
    /// 那条路是线性 RGB，与 HSL 假设的 sRGB 不同，往返会整体偏亮一档。
    /// </summary>
    internal static Color FromHsl(double h, double s, double l, byte a)
    {
        h = ((h % 360.0) + 360.0) % 360.0;
        s = Math.Clamp(s, 0.0, 1.0);
        l = Math.Clamp(l, 0.0, 1.0);

        double c = (1.0 - Math.Abs(2.0 * l - 1.0)) * s;
        double x = c * (1.0 - Math.Abs((h / 60.0) % 2.0 - 1.0));
        double m = l - c / 2.0;

        double r, g, b;
        switch ((int)Math.Floor(h / 60.0) % 6)
        {
            case 0: r = c; g = x; b = 0.0; break;
            case 1: r = x; g = c; b = 0.0; break;
            case 2: r = 0.0; g = c; b = x; break;
            case 3: r = 0.0; g = x; b = c; break;
            case 4: r = x; g = 0.0; b = c; break;
            default: r = c; g = 0.0; b = x; break;
        }

        return Color.FromArgb(a, ToByte(r + m), ToByte(g + m), ToByte(b + m));
    }

    private static byte ToByte(double v)
        => (byte)Math.Clamp(Math.Round(v * 255.0), 0, 255);
}
