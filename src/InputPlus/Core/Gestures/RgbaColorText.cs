using System;
using System.Collections.Generic;
using System.Windows.Media;
using InputPlus.Gestures;

namespace InputPlus.Core.Gestures;

/// <summary>
/// 轨迹/标签颜色串：<c>#RRGGBB</c> 或 <c>#RRGGBBAA</c>（RGBA，不是 WPF 的 ARGB）。
/// 编解码走 <see cref="LabelColor"/>，这里只保留宿主的 WPF <see cref="Color"/> 面。
/// </summary>
public static class RgbaColorText
{
    /// <summary>默认未识别轨迹色。</summary>
    public const string PathColorNormal = "#00000030";

    /// <summary>默认「正在画」轨迹色（历史字段默认值，已不参与渲染）。</summary>
    public const string PathColorDrawing = "#FF3B82F6";

    /// <summary>默认已识别轨迹色。</summary>
    public const string PathColorRecognized = "#FF5900FF";

    /// <summary>默认未识别标签色。</summary>
    public const string LabelColorNormal = "#00000030";

    /// <summary>默认已执行标签色。</summary>
    public const string LabelColorExecuted = "#FF5900FF";

    public static Color Parse(string? hex, Color fallback)
    {
        var fb = new LabelColor(fallback.R, fallback.G, fallback.B, fallback.A);
        LabelColor c = LabelColor.Parse(hex, fb);
        return Color.FromArgb(c.A, c.R, c.G, c.B);
    }

    /// <summary>写回成 <c>#RRGGBBAA</c>。</summary>
    public static string Format(Color c) => new LabelColor(c.R, c.G, c.B, c.A).ToHex();

    /// <summary>取一个"认得出来"的颜色串；写错的一律退回默认值。</summary>
    public static string Normalize(string? hex, string fallback)
    {
        string s = (hex ?? "").Trim();
        if (!s.StartsWith("#", StringComparison.Ordinal)) s = "#" + s;
        return s.Length is 7 or 9 ? s.ToUpperInvariant() : fallback;
    }
}
