using System.Globalization;

namespace InputPlus.Gestures;

/// <summary>
/// RGBA colour in an 8-bit channel model.  Text form is <c>#RRGGBB</c> or
/// <c>#RRGGBBAA</c> (colour first, opacity last); parsing is case-insensitive
/// and tolerates a missing leading '#'.  Malformed text yields the fallback.
/// </summary>
public readonly record struct LabelColor(byte R, byte G, byte B, byte A)
{
    public static LabelColor Transparent { get; } = new(0, 0, 0, 0);

    public static LabelColor OpaqueWhite { get; } = new(255, 255, 255, 255);

    public LabelColor WithAlpha(byte alpha) => new(R, G, B, alpha);

    public string ToHex() =>
        "#" + R.ToString("X2", CultureInfo.InvariantCulture)
            + G.ToString("X2", CultureInfo.InvariantCulture)
            + B.ToString("X2", CultureInfo.InvariantCulture)
            + A.ToString("X2", CultureInfo.InvariantCulture);

    public static LabelColor Parse(string? hex, LabelColor fallback)
    {
        string s = (hex ?? "").Trim();
        if (s.StartsWith('#')) s = s[1..];
        if (s.Length is not (6 or 8)) return fallback;
        if (!uint.TryParse(s, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out uint value))
        {
            return fallback;
        }

        if (s.Length == 6)
        {
            return new LabelColor((byte)(value >> 16), (byte)(value >> 8), (byte)value, 255);
        }

        return new LabelColor((byte)(value >> 24), (byte)(value >> 16), (byte)(value >> 8), (byte)value);
    }
}

/// <summary>
/// Name-tag appearance settings.  <see cref="Position"/> maps 0 to the bottom
/// of the work area and 1 to the top (horizontally centred); the displayed
/// border thickness is twice <see cref="BorderWidth"/> because the drawn ring
/// sits on both sides of the outline.
/// </summary>
public sealed record GestureLabelStyle
{
    public bool ShowBorder { get; init; } = true;

    public double BorderWidth { get; init; } = 1.0;

    public string ColorNormal { get; init; } = "#00000030";

    public string ColorExecuted { get; init; } = "#FF5900FF";

    public double Position { get; init; } = LabelPlacement.DefaultPosition;

    public static GestureLabelStyle Default { get; } = new();

    public GestureLabelStyle Normalize()
    {
        double border = double.IsFinite(BorderWidth) ? Math.Clamp(BorderWidth, 0.0, 64.0) : 1.0;
        double position = double.IsFinite(Position) ? Math.Clamp(Position, 0.0, 1.0) : LabelPlacement.DefaultPosition;
        return this with { BorderWidth = border, Position = position };
    }
}

/// <summary>Drop shadow parameters of the name tag.</summary>
public readonly record struct LabelShadow(double BlurRadius, double Opacity, double DirectionDegrees, double Depth);

/// <summary>
/// Resolved visual appearance of one name tag: background fill, corner
/// radius, border thickness, border colour, text colour and drop shadow.
/// </summary>
public sealed record LabelAppearance(
    LabelColor Background,
    double BorderThickness,
    LabelColor BorderColor,
    double CornerRadius,
    LabelColor Foreground,
    LabelShadow Shadow);

/// <summary>
/// Pure name-tag renderer contract: parses the configured colours, clamps the
/// background opacity floor so light text stays readable on pale windows, and
/// derives the six appearance values from the style and execution state.
/// </summary>
public static class GestureLabelRenderer
{
    public const double CornerRadiusPx = 16.0;

    /// <summary>Minimum background alpha (0x8C = 55% black) for legible light text.</summary>
    public const byte MinBackgroundAlpha = 0x8C;

    public const double MinBorderWidthPx = 1.0;

    public const byte BorderAlpha = 0xCC;

    public const double ShadowBlurRadius = 8.0;

    public const double ShadowOpacity = 0.5;

    public const double ShadowDirectionDegrees = -90.0;

    public const double ShadowDepth = 0.0;

    private static readonly LabelColor NormalFallback = new(0x00, 0x00, 0x00, 0x30);
    private static readonly LabelColor ExecutedFallback = new(0xFF, 0x59, 0x00, 0xFF);

    public static LabelAppearance Resolve(GestureLabelStyle? style, bool executed)
    {
        GestureLabelStyle s = (style ?? GestureLabelStyle.Default).Normalize();
        LabelColor background = LabelColor.Parse(
            executed ? s.ColorExecuted : s.ColorNormal,
            executed ? ExecutedFallback : NormalFallback);
        if (background.A < MinBackgroundAlpha)
        {
            background = background.WithAlpha(MinBackgroundAlpha);
        }

        double border = s.ShowBorder ? Math.Max(MinBorderWidthPx, s.BorderWidth) * 2.0 : 0.0;
        LabelColor borderColor = border > 0 ? LabelColor.OpaqueWhite.WithAlpha(BorderAlpha) : LabelColor.Transparent;
        return new LabelAppearance(
            background,
            border,
            borderColor,
            CornerRadiusPx,
            LabelColor.OpaqueWhite,
            new LabelShadow(ShadowBlurRadius, ShadowOpacity, ShadowDirectionDegrees, ShadowDepth));
    }
}

/// <summary>
/// Name-tag placement.  The tag is horizontally centred in the work area of
/// the display that owns the pointer, and vertically placed by
/// <c>top + (height - labelHeight) * (1 - position)</c>, so position 0 pins
/// the tag to the bottom and 1 pins it to the top.
/// </summary>
public static class LabelPlacement
{
    public const double DefaultPosition = 0.25;

    public static Vec2 Place(Bounds workArea, Vec2 labelSize, double position)
    {
        double p = double.IsFinite(position) ? Math.Clamp(position, 0.0, 1.0) : DefaultPosition;
        double x = workArea.MinX + ((workArea.Width - labelSize.X) * 0.5);
        double y = workArea.MinY + ((workArea.Height - labelSize.Y) * (1.0 - p));
        return new Vec2(x, y);
    }

    public static Bounds PlaceBox(Bounds workArea, Vec2 labelSize, double position)
    {
        Vec2 at = Place(workArea, labelSize, position);
        return new Bounds(at.X, at.Y, at.X + labelSize.X, at.Y + labelSize.Y);
    }

    /// <summary>
    /// Work area of the display under <paramref name="point"/>; when no area
    /// contains it the nearest one (by squared distance to its rectangle) wins.
    /// Ties keep the earlier entry.
    /// </summary>
    public static Bounds WorkAreaAt(Vec2 point, IReadOnlyList<Bounds> workAreas)
    {
        ArgumentNullException.ThrowIfNull(workAreas);
        if (workAreas.Count == 0)
        {
            throw new ArgumentException("at least one work area is required", nameof(workAreas));
        }

        for (int i = 0; i < workAreas.Count; i++)
        {
            Bounds b = workAreas[i];
            if (point.X >= b.MinX && point.X <= b.MaxX && point.Y >= b.MinY && point.Y <= b.MaxY)
            {
                return b;
            }
        }

        Bounds best = workAreas[0];
        double bestDistance = DistanceSquared(point, best);
        for (int i = 1; i < workAreas.Count; i++)
        {
            double d = DistanceSquared(point, workAreas[i]);
            if (d < bestDistance)
            {
                best = workAreas[i];
                bestDistance = d;
            }
        }
        return best;
    }

    public static Vec2 PlaceAt(Vec2 point, IReadOnlyList<Bounds> workAreas, Vec2 labelSize, double position) =>
        Place(WorkAreaAt(point, workAreas), labelSize, position);

    private static double DistanceSquared(Vec2 point, Bounds area)
    {
        double dx = point.X < area.MinX ? area.MinX - point.X : point.X > area.MaxX ? point.X - area.MaxX : 0.0;
        double dy = point.Y < area.MinY ? area.MinY - point.Y : point.Y > area.MaxY ? point.Y - area.MaxY : 0.0;
        return (dx * dx) + (dy * dy);
    }
}

/// <summary>Resolved fade-out schedule for one name tag.</summary>
public readonly record struct LabelFadePlan(int DelayMs, int DurationMs, int TotalMs, bool Visible);

/// <summary>
/// Name-tag fade-out timing.  The four cells are intentionally asymmetric:
/// <list type="bullet">
/// <item><description>executed, immediate: wait 100 ms, fade in 1 ms</description></item>
/// <item><description>executed, on release: wait 100 ms, fade in 1 ms</description></item>
/// <item><description>not executed, immediate: wait 250 ms, fade in 250 ms</description></item>
/// <item><description>not executed, on release: wait 50 ms, fade in 250 ms</description></item>
/// </list>
/// <see cref="TotalMs"/> adds a 30 ms compositor margin on top of delay and
/// duration; a hidden tag needs 0 ms and can be cleared at once.
/// </summary>
public static class LabelFade
{
    public const int CompositorMarginMs = 30;
    public const int ExecutedDelayMs = 100;
    public const int ExecutedDurationMs = 1;
    public const int SlowImmediateDelayMs = 250;
    public const int SlowReleaseDelayMs = 50;
    public const int SlowDurationMs = 250;

    public static (int DelayMs, int DurationMs) Timing(bool fadeOutExecuted, bool immediate = false)
    {
        if (fadeOutExecuted) return (ExecutedDelayMs, ExecutedDurationMs);
        return immediate ? (SlowImmediateDelayMs, SlowDurationMs) : (SlowReleaseDelayMs, SlowDurationMs);
    }

    public static int RequiredMs(bool fadeOutExecuted, bool immediate = false)
    {
        (int delay, int duration) = Timing(fadeOutExecuted, immediate);
        return delay + duration + CompositorMarginMs;
    }

    public static LabelFadePlan Plan(bool labelVisible, bool fadeOutExecuted, bool immediate = false)
    {
        if (!labelVisible) return new LabelFadePlan(0, 0, 0, false);
        (int delay, int duration) = Timing(fadeOutExecuted, immediate);
        return new LabelFadePlan(delay, duration, delay + duration + CompositorMarginMs, true);
    }
}
