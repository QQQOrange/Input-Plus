using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text.Json;
using InputPlus.Core.Settings;

namespace InputPlus.Core.Gestures;

/// <summary>
/// WGestures 2 的 <c>prefs.json</c>：只取"会改变手感/外观"的那几项。
///
/// 为什么要它：以前「从 WGestures 导入」只搬 <c>gestures.json</c>，用户的
/// 颜色、线宽、标签位置、执行后的收尾节奏全留在 WG2 那边 —— 搬过来的手势是同一套，
/// 用起来却"看着不像、收得也不像"。用户 2026-12-08 的原话是"我感觉两者在使用上
/// 存在一些差别，最好能够在使用上能够对齐"，这一项就是最直接的一处。
///
/// 只读**文件里真的写了的键**：WG2 的 prefs 里少一个键（老版本）时，对应的
/// 属性留 null，落到我们自己的默认值上，绝不拿默认值去覆盖用户已经调好的设置。
/// </summary>
public sealed class WgPrefs
{
    public string? PathColorNormal { get; init; }
    public string? PathColorRecognized { get; init; }
    public string? LabelColorNormal { get; init; }
    public string? LabelColorExecuted { get; init; }

    public double? PathLineWidth { get; init; }
    public double? PathBorderWidth { get; init; }
    public double? LabelBorderWidth { get; init; }
    public double? GestureNamePos { get; init; }

    public bool? ShowPath { get; init; }
    public bool? ShowGestureName { get; init; }
    public bool? FadeOutExecuted { get; init; }
    public bool? ShowStartDragTimeoutIndicator { get; init; }

    public int? StrokeMinMove { get; init; }
    public int? StartDragTimeout { get; init; }

    /// <summary>这份 prefs 里认出了几项（0 = 等于什么都没导）。</summary>
    public int Count
    {
        get
        {
            int n = 0;
            foreach (var v in new object?[]
                     {
                         PathColorNormal, PathColorRecognized, LabelColorNormal, LabelColorExecuted,
                         PathLineWidth, PathBorderWidth, LabelBorderWidth, GestureNamePos,
                         ShowPath, ShowGestureName, FadeOutExecuted, ShowStartDragTimeoutIndicator,
                         StrokeMinMove, StartDragTimeout
                     })
                if (v != null) n++;
            return n;
        }
    }
}

/// <summary>读 WG2 的 prefs.json，并把它按项落到本软件的设置上。</summary>
public static class WGesturesPrefs
{
    /// <summary>读一份 prefs.json。文件不在、读不动、不是 JSON → null（调用方当"没有外观可导"）。</summary>
    public static WgPrefs? ReadFile(string path)
    {
        if (string.IsNullOrWhiteSpace(path) || !File.Exists(path)) return null;
        try
        {
            using var doc = JsonDocument.Parse(File.ReadAllText(path));
            return Read(doc.RootElement);
        }
        catch (Exception ex)
        {
            CoreLog.Swallow(ex, "读 WGestures 偏好");
            return null;
        }
    }

    /// <summary>从一段 JSON 里读（拆出来是为了能被自检直接喂字符串）。</summary>
    public static WgPrefs? Read(JsonElement root)
    {
        if (root.ValueKind != JsonValueKind.Object) return null;

        var p = new WgPrefs
        {
            PathColorNormal = Color(root, "PathColorNormal"),
            PathColorRecognized = Color(root, "PathColorRecognized"),
            LabelColorNormal = Color(root, "LabelColorNormal"),
            LabelColorExecuted = Color(root, "LabelColorExecuted"),

            /* 线宽：WG2 的界面范围是 1~4，超出的一律当"没写"（手改坏了的配置不该把手感带歪）。 */
            PathLineWidth = Number(root, "PathLineWidth", 1, 4),
            PathBorderWidth = Number(root, "PathBorderWidth", 0, 8),
            LabelBorderWidth = Number(root, "LabelBorderWidth", 0, 8),
            GestureNamePos = Number(root, "GestureNamePos", 0, 1),

            ShowPath = Bool(root, "ShowPath"),
            ShowGestureName = Bool(root, "ShowGestureName"),
            FadeOutExecuted = Bool(root, "FadeOutExecuted"),
            ShowStartDragTimeoutIndicator = Bool(root, "ShowStartDragTimeoutIndicator"),

            /* StrokeMinMove=30 是 WG2 的"这一笔算不算画了"的门限；给 5~300 的合理区间。 */
            StrokeMinMove = Integer(root, "StrokeMinMove", 5, 300),
            /* StartDragTimeout：0 = 永不判拖拽（WG2 也是这个语义），上限 3 秒。 */
            StartDragTimeout = Integer(root, "StartDragTimeout", 0, 3000)
        };

        return p.Count == 0 ? null : p;
    }

    /// <summary>
    /// 把 prefs 落到设置上，返回"改了什么"的人话清单（一行一项，可直接打到导入报告里）。
    ///
    /// 每一项都只在 prefs 里**有值**时才动，且打印的是"旧值 → 新值"，
    /// 用户能一眼看出导入把哪个数字改了 —— 这类"悄悄改设置"的行为必须留痕。
    /// </summary>
    public static List<string> Apply(WgPrefs p, AppSettings settings, List<string>? skipped = null)
    {
        var lines = new List<string>();
        if (p == null || settings == null) return lines;

        var go = settings.GestureOptions ??= new GestureOptions();
        var label = settings.GestureLabel ??= new GestureLabelStyle();

        if (p.PathColorNormal is { } cn && cn != go.PathColorNormal)
        {
            lines.Add($"未识别轨迹色　{go.PathColorNormal} → {cn}");
            go.PathColorNormal = cn;
        }
        if (p.PathColorRecognized is { } cr && cr != go.PathColorRecognized)
        {
            lines.Add($"轨迹色　{go.PathColorRecognized} → {cr}");
            go.PathColorRecognized = cr;
        }
        if (p.PathLineWidth is { } lw && Math.Abs(lw - go.PathLineWidth) > 0.001)
        {
            lines.Add($"轨迹粗细　{Num(go.PathLineWidth)} → {Num(lw)}");
            go.PathLineWidth = lw;
        }
        if (p.PathBorderWidth is { } pbw)
        {
            /* WG2 的 PathBorderWidth 是"白描边的宽度"，0 = 没有描边；
             * 我们这边只有一个开关（宽度是内置的），所以按 >0 折算。 */
            bool on = pbw > 0;
            if (on != go.ShowPathBorder)
            {
                lines.Add($"轨迹描边　{(go.ShowPathBorder ? "开" : "关")} → {(on ? "开" : "关")}");
                go.ShowPathBorder = on;
            }
        }
        if (p.ShowPath is { } sp && sp != go.ShowPath)
        {
            lines.Add($"显示轨迹　{(go.ShowPath ? "开" : "关")} → {(sp ? "开" : "关")}");
            go.ShowPath = sp;
        }
        if (p.ShowGestureName is { } sgn && sgn != go.ShowGestureName)
        {
            lines.Add($"显示手势名称　{(go.ShowGestureName ? "开" : "关")} → {(sgn ? "开" : "关")}");
            go.ShowGestureName = sgn;
        }
        if (p.FadeOutExecuted is { } fo && fo != go.FadeOutExecuted)
        {
            lines.Add($"执行后淡出　{(go.FadeOutExecuted ? "开" : "关")} → {(fo ? "开" : "关")}");
            go.FadeOutExecuted = fo;
        }
        if (p.ShowStartDragTimeoutIndicator is { } si && si != go.ShowStartTimeoutIndicator)
        {
            lines.Add($"起手超时提示　{(go.ShowStartTimeoutIndicator ? "开" : "关")} → {(si ? "开" : "关")}");
            go.ShowStartTimeoutIndicator = si;
        }
        /* ★ 判拖拽门限：v1.7.117 起**照搬**（以前只报告、不写入）。
         *
         * 上游的语义是"按住超过 StartDragTimeout 才越过起手门限 → 判定你想拖拽/要右键菜单，
         * **当场**把按键还给你"：`B/d.cs:267-269` 判出超时后直接调 `A()`，
         * 而 `A()`（B/d.cs:101）就是抬起收尾那条路径，补发在里面发生。
         *
         * v1.7.116 及以前我们只在**抬起时**补发，所以那会儿照搬这个数字的后果是
         * "手势被取消、菜单还要等松手" —— 比不写更糟，于是当时故意跳过并留了报告。
         * v1.7.117 把补发改成当场（见 GestureService.OnPoll 的 drag-timeout 分支），
         * 两边语义一致了，这里才可以照搬。侧键 X1/X2 的 500ms 下限在识别侧生效
         * （`GestureService.DragLimitFor`），与上游同位置。 */
        if (p.StartDragTimeout is { } sdt && sdt != go.StartDragTimeoutMs)
        {
            lines.Add($"判拖拽门限　{(go.StartDragTimeoutMs <= 0 ? "关" : go.StartDragTimeoutMs + "ms")}"
                      + $" → {(sdt <= 0 ? "关" : sdt + "ms")}");
            go.StartDragTimeoutMs = sdt;
        }
        if (p.StrokeMinMove is { } mm && mm != go.MinMove)
        {
            lines.Add($"最小识别距离　{go.MinMove}px → {mm}px");
            go.MinMove = mm;
        }

        /* ── 名称框（v1.6.3 起是独立的 GestureLabelStyle，不再挂在 GestureOptions 上） ── */
        if (p.LabelBorderWidth is { } lbw && Math.Abs(lbw - label.BorderWidth) > 0.001)
        {
            lines.Add($"名称框描边　{Num(label.BorderWidth)} → {Num(lbw)}");
            label.BorderWidth = lbw;
        }
        if (p.GestureNamePos is { } pos && Math.Abs(pos - label.Position) > 0.0005)
        {
            lines.Add($"名称框位置　{Num(label.Position)} → {Num(pos)}");
            label.Position = pos;
        }
        if (p.LabelColorNormal is { } lcn && lcn != label.ColorNormal)
        {
            lines.Add($"未识别名称色　{label.ColorNormal} → {lcn}");
            label.ColorNormal = lcn;
        }
        if (p.LabelColorExecuted is { } lce && lce != label.ColorExecuted)
        {
            lines.Add($"已执行名称色　{label.ColorExecuted} → {lce}");
            label.ColorExecuted = lce;
        }

        return lines;
    }

    private static string Num(double v)
        => Math.Abs(v - Math.Round(v)) < 0.0005
            ? ((int)Math.Round(v)).ToString(CultureInfo.InvariantCulture)
            : v.ToString("0.##", CultureInfo.InvariantCulture);

    /// <summary>读颜色：必须是 WG2 那套 <c>#RRGGBB</c> / <c>#RRGGBBAA</c>，读不成当没写。</summary>
    private static string? Color(JsonElement root, string name)
    {
        string s = Text(root, name);
        if (s.Length == 0) return null;

        if (!s.StartsWith("#", StringComparison.Ordinal)) s = "#" + s;
        string hex = s[1..];
        if (hex.Length is not (6 or 8)) return null;
        foreach (char c in hex)
            if (!Uri.IsHexDigit(c)) return null;
        return s.ToUpperInvariant();
    }

    private static double? Number(JsonElement root, string name, double min, double max)
    {
        if (!TryGet(root, name, out var v)) return null;
        double d;
        if (v.ValueKind == JsonValueKind.Number) d = v.GetDouble();
        else if (v.ValueKind == JsonValueKind.String
                 && double.TryParse(v.GetString(), NumberStyles.Float, CultureInfo.InvariantCulture, out double parsed))
            d = parsed;
        else return null;
        return d < min || d > max ? null : d;
    }

    private static int? Integer(JsonElement root, string name, int min, int max)
    {
        var d = Number(root, name, min, max);
        return d == null ? null : (int)Math.Round(d.Value);
    }

    private static bool? Bool(JsonElement root, string name)
    {
        if (!TryGet(root, name, out var v)) return null;
        return v.ValueKind switch
        {
            JsonValueKind.True => true,
            JsonValueKind.False => false,
            _ => null
        };
    }

    private static string Text(JsonElement root, string name)
        => TryGet(root, name, out var v) && v.ValueKind == JsonValueKind.String
            ? (v.GetString() ?? "").Trim()
            : "";

    /// <summary>大小写不敏感地取键（WG2 写的是 PascalCase，但手改过的配置不一定）。</summary>
    private static bool TryGet(JsonElement root, string name, out JsonElement value)
    {
        if (root.TryGetProperty(name, out value)) return true;
        foreach (var p in root.EnumerateObject())
        {
            if (!p.Name.Equals(name, StringComparison.OrdinalIgnoreCase)) continue;
            value = p.Value;
            return true;
        }
        value = default;
        return false;
    }
}
