using System.Globalization;
using System.Text.Json;

namespace InputPlus.Gestures;

/// <summary>
/// Read-only snapshot of the appearance/timing preferences written by an
/// external mouse-gesture tool.  Only keys that are actually present and valid
/// in the source file are recorded; a key that is missing, malformed or out of
/// range stays <c>null</c> so it can never overwrite a local value.
/// </summary>
public sealed record GesturePrefsSnapshot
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

    /// <summary>Number of recognised non-null fields (0 means nothing to import).</summary>
    public int Count
    {
        get
        {
            int n = 0;
            if (PathColorNormal is not null) n++;
            if (PathColorRecognized is not null) n++;
            if (LabelColorNormal is not null) n++;
            if (LabelColorExecuted is not null) n++;
            if (PathLineWidth is not null) n++;
            if (PathBorderWidth is not null) n++;
            if (LabelBorderWidth is not null) n++;
            if (GestureNamePos is not null) n++;
            if (ShowPath is not null) n++;
            if (ShowGestureName is not null) n++;
            if (FadeOutExecuted is not null) n++;
            if (ShowStartDragTimeoutIndicator is not null) n++;
            if (StrokeMinMove is not null) n++;
            if (StartDragTimeout is not null) n++;
            return n;
        }
    }
}

/// <summary>
/// Local appearance/timing values that a preference import may write.  The
/// defaults mirror the shipped defaults of this redesign so that a preview run
/// against an untouched profile shows the same lines a real run would.
/// </summary>
public sealed record GestureAppearanceSettings
{
    public string PathColorNormal { get; init; } = "#00000030";
    public string PathColorRecognized { get; init; } = "#FF5900FF";
    public double PathLineWidth { get; init; } = 2.0;
    public bool ShowPathBorder { get; init; } = true;
    public bool ShowPath { get; init; } = true;
    public bool ShowGestureName { get; init; } = true;
    public bool FadeOutExecuted { get; init; } = true;
    public bool ShowStartTimeoutIndicator { get; init; } = true;
    public int StartDragTimeoutMs { get; init; }
    public int MinMove { get; init; } = 30;

    public double LabelBorderWidth { get; init; } = 1.0;
    public double LabelPosition { get; init; } = 0.25;
    public string LabelColorNormal { get; init; } = "#00000030";
    public string LabelColorExecuted { get; init; } = "#FF5900FF";

    public static GestureAppearanceSettings Default { get; } = new();

    /// <summary>The label subset in the shape consumed by the gesture overlay.</summary>
    public GestureLabelStyle ToLabelStyle() => new()
    {
        ShowBorder = true,
        BorderWidth = LabelBorderWidth,
        ColorNormal = LabelColorNormal,
        ColorExecuted = LabelColorExecuted,
        Position = LabelPosition,
    };
}

/// <summary>
/// Parses and maps the external preference file.  This type is deliberately
/// side-effect free: it only takes text and returns values, callers own all
/// file and settings storage.  Colour strings follow the source format
/// <c>#RRGGBB</c> / <c>#RRGGBBAA</c> (alpha last) and are canonicalised to
/// upper case.
/// </summary>
public static class GesturePrefsCompat
{
    public const string PathColorNormalKey = "PathColorNormal";
    public const string PathColorRecognizedKey = "PathColorRecognized";
    public const string LabelColorNormalKey = "LabelColorNormal";
    public const string LabelColorExecutedKey = "LabelColorExecuted";
    public const string PathLineWidthKey = "PathLineWidth";
    public const string PathBorderWidthKey = "PathBorderWidth";
    public const string LabelBorderWidthKey = "LabelBorderWidth";
    public const string GestureNamePosKey = "GestureNamePos";
    public const string ShowPathKey = "ShowPath";
    public const string ShowGestureNameKey = "ShowGestureName";
    public const string FadeOutExecutedKey = "FadeOutExecuted";
    public const string ShowStartDragTimeoutIndicatorKey = "ShowStartDragTimeoutIndicator";
    public const string StrokeMinMoveKey = "StrokeMinMove";
    public const string StartDragTimeoutKey = "StartDragTimeout";

    /// <summary>All fourteen recognised key names, in file order.</summary>
    public static readonly string[] Keys =
    {
        PathColorNormalKey, PathColorRecognizedKey, LabelColorNormalKey, LabelColorExecutedKey,
        PathLineWidthKey, PathBorderWidthKey, LabelBorderWidthKey, GestureNamePosKey,
        ShowPathKey, ShowGestureNameKey, FadeOutExecutedKey, ShowStartDragTimeoutIndicatorKey,
        StrokeMinMoveKey, StartDragTimeoutKey,
    };

    public const double PathLineWidthMin = 1.0;
    public const double PathLineWidthMax = 4.0;
    public const double PathBorderWidthMin = 0.0;
    public const double PathBorderWidthMax = 8.0;
    public const double LabelBorderWidthMin = 0.0;
    public const double LabelBorderWidthMax = 8.0;
    public const double GestureNamePosMin = 0.0;
    public const double GestureNamePosMax = 1.0;
    public const int StrokeMinMoveMin = 5;
    public const int StrokeMinMoveMax = 300;
    public const int StartDragTimeoutMin = 0;
    public const int StartDragTimeoutMax = 3000;

    /// <summary>
    /// Parses one preference document.  Returns <c>null</c> for blank text,
    /// malformed JSON, a non-object root, or an object without a single valid
    /// recognised key.
    /// </summary>
    public static GesturePrefsSnapshot? Read(string? json)
    {
        if (string.IsNullOrWhiteSpace(json)) return null;
        try
        {
            using JsonDocument document = JsonDocument.Parse(json);
            return ReadElement(document.RootElement);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static GesturePrefsSnapshot? ReadElement(JsonElement root)
    {
        if (root.ValueKind != JsonValueKind.Object) return null;

        var snapshot = new GesturePrefsSnapshot
        {
            PathColorNormal = Color(root, PathColorNormalKey),
            PathColorRecognized = Color(root, PathColorRecognizedKey),
            LabelColorNormal = Color(root, LabelColorNormalKey),
            LabelColorExecuted = Color(root, LabelColorExecutedKey),

            PathLineWidth = Number(root, PathLineWidthKey, PathLineWidthMin, PathLineWidthMax),
            PathBorderWidth = Number(root, PathBorderWidthKey, PathBorderWidthMin, PathBorderWidthMax),
            LabelBorderWidth = Number(root, LabelBorderWidthKey, LabelBorderWidthMin, LabelBorderWidthMax),
            GestureNamePos = Number(root, GestureNamePosKey, GestureNamePosMin, GestureNamePosMax),

            ShowPath = Bool(root, ShowPathKey),
            ShowGestureName = Bool(root, ShowGestureNameKey),
            FadeOutExecuted = Bool(root, FadeOutExecutedKey),
            ShowStartDragTimeoutIndicator = Bool(root, ShowStartDragTimeoutIndicatorKey),

            StrokeMinMove = Integer(root, StrokeMinMoveKey, StrokeMinMoveMin, StrokeMinMoveMax),
            StartDragTimeout = Integer(root, StartDragTimeoutKey, StartDragTimeoutMin, StartDragTimeoutMax),
        };
        return snapshot.Count == 0 ? null : snapshot;
    }

    /// <summary>
    /// Canonicalises a colour string: optional leading <c>#</c>, exactly six or
    /// eight hexadecimal digits, upper-case result.  Anything else is rejected
    /// (returns <c>null</c>) and treated as "not written".
    /// </summary>
    public static string? NormalizeColor(string? raw)
    {
        string text = (raw ?? string.Empty).Trim();
        if (text.Length == 0) return null;
        if (!text.StartsWith('#')) text = "#" + text;
        string hex = text[1..];
        if (hex.Length is not (6 or 8)) return null;
        foreach (char c in hex)
        {
            if (!Uri.IsHexDigit(c)) return null;
        }
        return text.ToUpperInvariant();
    }

    /// <summary>
    /// Applies a snapshot to an optional current value set and returns the new
    /// values plus a human-readable "old → new" change list.  A field is only
    /// touched when the snapshot carries it and the effective value actually
    /// changes; fields already at the requested value produce no line.
    /// </summary>
    public static (GestureAppearanceSettings Settings, IReadOnlyList<string> Changes) Apply(
        GesturePrefsSnapshot? prefs,
        GestureAppearanceSettings? current = null,
        IList<string>? skipped = null)
    {
        _ = skipped;
        var lines = new List<string>();
        GestureAppearanceSettings s = current ?? GestureAppearanceSettings.Default;
        if (prefs is null) return (s, lines);

        if (prefs.PathColorNormal is { } cn && cn != s.PathColorNormal)
        {
            lines.Add($"未识别轨迹色　{s.PathColorNormal} → {cn}");
            s = s with { PathColorNormal = cn };
        }
        if (prefs.PathColorRecognized is { } cr && cr != s.PathColorRecognized)
        {
            lines.Add($"轨迹色　{s.PathColorRecognized} → {cr}");
            s = s with { PathColorRecognized = cr };
        }
        if (prefs.PathLineWidth is { } lw && Math.Abs(lw - s.PathLineWidth) > 0.001)
        {
            lines.Add($"轨迹粗细　{FormatNumber(s.PathLineWidth)} → {FormatNumber(lw)}");
            s = s with { PathLineWidth = lw };
        }
        if (prefs.PathBorderWidth is { } pbw)
        {
            // The source stores a border width where zero means "no border";
            // the local model has a single switch with a fixed built-in width.
            bool on = pbw > 0.0;
            if (on != s.ShowPathBorder)
            {
                lines.Add($"轨迹描边　{OnOff(s.ShowPathBorder)} → {OnOff(on)}");
                s = s with { ShowPathBorder = on };
            }
        }
        if (prefs.ShowPath is { } sp && sp != s.ShowPath)
        {
            lines.Add($"显示轨迹　{OnOff(s.ShowPath)} → {OnOff(sp)}");
            s = s with { ShowPath = sp };
        }
        if (prefs.ShowGestureName is { } sgn && sgn != s.ShowGestureName)
        {
            lines.Add($"显示手势名称　{OnOff(s.ShowGestureName)} → {OnOff(sgn)}");
            s = s with { ShowGestureName = sgn };
        }
        if (prefs.FadeOutExecuted is { } fo && fo != s.FadeOutExecuted)
        {
            lines.Add($"执行后淡出　{OnOff(s.FadeOutExecuted)} → {OnOff(fo)}");
            s = s with { FadeOutExecuted = fo };
        }
        if (prefs.ShowStartDragTimeoutIndicator is { } si && si != s.ShowStartTimeoutIndicator)
        {
            lines.Add($"起手超时提示　{OnOff(s.ShowStartTimeoutIndicator)} → {OnOff(si)}");
            s = s with { ShowStartTimeoutIndicator = si };
        }
        if (prefs.StartDragTimeout is { } sdt && sdt != s.StartDragTimeoutMs)
        {
            lines.Add($"判拖拽门限　{TimeoutText(s.StartDragTimeoutMs)} → {TimeoutText(sdt)}");
            s = s with { StartDragTimeoutMs = sdt };
        }
        if (prefs.StrokeMinMove is { } mm && mm != s.MinMove)
        {
            lines.Add($"最小识别距离　{s.MinMove}px → {mm}px");
            s = s with { MinMove = mm };
        }
        if (prefs.LabelBorderWidth is { } lbw && Math.Abs(lbw - s.LabelBorderWidth) > 0.001)
        {
            lines.Add($"名称框描边　{FormatNumber(s.LabelBorderWidth)} → {FormatNumber(lbw)}");
            s = s with { LabelBorderWidth = lbw };
        }
        if (prefs.GestureNamePos is { } pos && Math.Abs(pos - s.LabelPosition) > 0.0005)
        {
            lines.Add($"名称框位置　{FormatNumber(s.LabelPosition)} → {FormatNumber(pos)}");
            s = s with { LabelPosition = pos };
        }
        if (prefs.LabelColorNormal is { } lcn && lcn != s.LabelColorNormal)
        {
            lines.Add($"未识别名称色　{s.LabelColorNormal} → {lcn}");
            s = s with { LabelColorNormal = lcn };
        }
        if (prefs.LabelColorExecuted is { } lce && lce != s.LabelColorExecuted)
        {
            lines.Add($"已执行名称色　{s.LabelColorExecuted} → {lce}");
            s = s with { LabelColorExecuted = lce };
        }
        return (s, lines);
    }

    /// <summary>Formats a number the way the import report shows values.</summary>
    public static string FormatNumber(double value)
        => Math.Abs(value - Math.Round(value)) < 0.0005
            ? ((int)Math.Round(value)).ToString(CultureInfo.InvariantCulture)
            : value.ToString("0.##", CultureInfo.InvariantCulture);

    private static string OnOff(bool value) => value ? "开" : "关";

    private static string TimeoutText(int milliseconds)
        => milliseconds <= 0 ? "关" : milliseconds.ToString(CultureInfo.InvariantCulture) + "ms";

    private static string? Color(JsonElement root, string name)
    {
        string text = Text(root, name);
        return text.Length == 0 ? null : NormalizeColor(text);
    }

    private static double? Number(JsonElement root, string name, double min, double max)
    {
        if (!TryGet(root, name, out JsonElement value)) return null;
        double parsed;
        if (value.ValueKind == JsonValueKind.Number)
        {
            if (!value.TryGetDouble(out parsed)) return null;
        }
        else if (value.ValueKind == JsonValueKind.String
                 && double.TryParse(value.GetString(), NumberStyles.Float, CultureInfo.InvariantCulture, out double fromText))
        {
            parsed = fromText;
        }
        else
        {
            return null;
        }
        if (!double.IsFinite(parsed) || parsed < min || parsed > max) return null;
        return parsed;
    }

    private static int? Integer(JsonElement root, string name, int min, int max)
    {
        double? number = Number(root, name, min, max);
        return number is null ? null : (int)Math.Round(number.Value);
    }

    private static bool? Bool(JsonElement root, string name)
    {
        if (!TryGet(root, name, out JsonElement value)) return null;
        return value.ValueKind switch
        {
            JsonValueKind.True => true,
            JsonValueKind.False => false,
            _ => null,
        };
    }

    private static string Text(JsonElement root, string name)
        => TryGet(root, name, out JsonElement value) && value.ValueKind == JsonValueKind.String
            ? (value.GetString() ?? string.Empty).Trim()
            : string.Empty;

    /// <summary>Case-insensitive key lookup so hand-edited casing still matches.</summary>
    private static bool TryGet(JsonElement root, string name, out JsonElement value)
    {
        if (root.TryGetProperty(name, out value)) return true;
        foreach (JsonProperty property in root.EnumerateObject())
        {
            if (!property.Name.Equals(name, StringComparison.OrdinalIgnoreCase)) continue;
            value = property.Value;
            return true;
        }
        value = default;
        return false;
    }
}
