using System.Windows.Controls;
using System.Windows.Media;
using InputPlus.Core.Gestures;

namespace InputPlus.UI;

/// <summary>
/// 调色小工具：手势设置窗口与「提示条」共用一套，两处的色块看起来才是同一个东西。
///
/// 三条约定：
/// <list type="bullet">
/// <item>色块按原色的 alpha 画，但**垫一个下限 0x66** —— 出厂未识别色是 0x30 的 alpha，
/// 原样画几乎看不见；纯不透明又会把「淡」这个信息丢掉。原始 #RRGGBBAA 放 ToolTip。</item>
/// <item><c>ColorDialog</c> 没有 alpha 通道：**取色框只决定色相**。默认（<see cref="PickRgba"/>）
/// 把原来的 alpha 贴回去 —— 手势**名称框底色**与**提示条底色**只有 alpha 这一个浓淡维度，
/// 抹掉它等于替用户删掉一个能调的维度（出厂都是 19% 黑，挑一次就变成一堵不透明的色块）。</item>
/// <item>**轨迹色**是唯一例外（<see cref="PickOpaqueRgba"/>）：它另有「轨迹透明度」滑杆
/// （<c>GestureOptions.TrailOpacity</c>）单独管浓淡，所以取色一律按不透明上屏。</item>
/// </list>
///
/// ★ 2026-12-04（T5）：第三条是这一轮新增的**例外**，只给轨迹色用。
/// 原因：出厂未识别色 <c>#00000030</c> 是 19% 黑，若沿用原 alpha，从它出发挑正红会得到
/// <c>#FF000030</c> = **19% 的红**，屏上是一层淡到发灰的粉；而色块被 0x66 下限提到 40%，
/// 用户看到"色块是红的、轨迹是灰的"—— 这就是"配了颜色轨迹却不变"的直接原因。
/// 名称框 / 提示条**没有**滑杆，所以它们必须继续用 <see cref="PickRgba"/>。
/// </summary>
internal static class ColorSwatch
{
    /// <summary>把 #RRGGBBAA 画到小色块上（alpha 不低于 0x66）。</summary>
    public static void Apply(Border swatch, string hex)
    {
        var c = RgbaColorText.Parse(hex, Colors.Magenta);
        byte a = Math.Max(c.A, (byte)0x66);
        swatch.Background = new SolidColorBrush(Color.FromArgb(a, c.R, c.G, c.B));
        swatch.ToolTip = hex.ToUpperInvariant();
    }

    /// <summary>
    /// 挑一个颜色，返回 #RRGGBBAA：**保留原来的 alpha**；用户取消时返回 null。
    ///
    /// 给手势「名称框底色」和「提示条底色」用 —— 这两处没有别的浓淡控件，
    /// alpha 就是用户唯一的表达方式（见类头第二条约定）。
    /// </summary>
    public static string? PickRgba(string current)
    {
        var before = RgbaColorText.Parse(current, Colors.Magenta);
        /* 打开对话框时的初始色带上原 alpha：ColorDialog 会忽略它，
         * 但 `ColorTranslator.FromHtml` 认 #AARRGGBB，颜色本身不会因此走样。 */
        var picked = Pick($"#{before.A:X2}{before.R:X2}{before.G:X2}{before.B:X2}");
        if (picked == null) return null;
        return ToKeepAlphaRgba(Color.FromRgb(picked.Value.R, picked.Value.G, picked.Value.B), before);
    }

    /// <summary>
    /// 挑一个颜色，返回 #RRGGBBAA：**固定不透明**；用户取消时返回 null。
    ///
    /// 只给手势**轨迹色**用：浓淡由「轨迹透明度」滑杆负责，取色框不该再乘一遍原 alpha。
    /// </summary>
    public static string? PickOpaqueRgba(string current)
    {
        var before = RgbaColorText.Parse(current, Colors.Magenta);
        var picked = Pick($"#{before.A:X2}{before.R:X2}{before.G:X2}{before.B:X2}");
        if (picked == null) return null;
        return ToOpaqueRgba(Color.FromRgb(picked.Value.R, picked.Value.G, picked.Value.B));
    }

    /// <summary>
    /// 取色框选中的 RGB + **原来的 alpha** → 上屏用的 <c>#RRGGBBAA</c>。
    ///
    /// 名称框底色 / 提示条底色的语义：取色框只管**色相**，浓淡沿用原值 ——
    /// 这两处没有别的浓淡控件，alpha 是用户唯一的表达方式，不能被取色抹掉。
    /// </summary>
    internal static string ToKeepAlphaRgba(Color picked, Color before)
        => RgbaColorText.Format(Color.FromArgb(before.A, picked.R, picked.G, picked.B));

    /// <summary>
    /// 取色框选中的 RGB → 上屏用的 <c>#RRGGBBAA</c>：**固定不透明**。
    ///
    /// 为什么轨迹色不沿用原 alpha：取色框里根本没有不透明度这个维度，用户"挑成红色"
    /// 表达的意图是"我要红色"，不是"我要 19% 的红"。保留旧 alpha 等于把上一个
    /// 值偷偷乘进来 —— 出厂未识别色恰好是 19%，于是任何新颜色都被压成一层灰。
    ///
    /// 两个函数都抽成纯函数，是为了自检能直接断言，不用真去弹一个模态对话框
    /// （见 SelfTest.Gestures 的「手势轨迹色 · 从配置到上屏」一组）。
    /// </summary>
    internal static string ToOpaqueRgba(Color picked)
        => RgbaColorText.Format(Color.FromArgb(0xFF, picked.R, picked.G, picked.B));

    /// <summary>原生取色对话框（WinForms 的，WPF 没有）。</summary>
    public static System.Drawing.Color? Pick(string initial)
    {
        System.Drawing.Color start;
        try { start = System.Drawing.ColorTranslator.FromHtml(initial); }
        catch { start = System.Drawing.Color.FromArgb(0x3B, 0x82, 0xF6); }

        using var dialog = new System.Windows.Forms.ColorDialog
        {
            FullOpen = true,
            Color = start,
        };
        return dialog.ShowDialog() == System.Windows.Forms.DialogResult.OK ? dialog.Color : null;
    }
}
