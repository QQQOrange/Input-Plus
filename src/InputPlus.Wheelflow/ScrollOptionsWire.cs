using System.Globalization;

namespace InputPlus.Wheelflow;

/// <summary>
/// Persistence adapter for the eleven scroll settings fields.  The wire keys are
/// the field names themselves; values are stored as invariant-culture text and
/// clamped on read.  No other module is allowed to spell these keys.
/// </summary>
public static class ScrollOptionsWire
{
    public static readonly string[] Keys =
    {
        nameof(WheelTuning.Enabled),
        nameof(WheelTuning.StepSize),
        nameof(WheelTuning.AnimationTimeMs),
        nameof(WheelTuning.PulseScale),
        nameof(WheelTuning.Acceleration),
        nameof(WheelTuning.AccelerationDeltaMs),
        nameof(WheelTuning.AccelerationMax),
        nameof(WheelTuning.Horizontal),
        nameof(WheelTuning.HorizontalShift),
        nameof(WheelTuning.Reverse),
        nameof(WheelTuning.IgnoreTouchpad),
    };

    public static Dictionary<string, string> ToWire(WheelTuning tuning)
    {
        ArgumentNullException.ThrowIfNull(tuning);
        WheelTuning t = tuning.Normalize();
        return new Dictionary<string, string>(StringComparer.Ordinal)
        {
            [nameof(WheelTuning.Enabled)] = t.Enabled ? "true" : "false",
            [nameof(WheelTuning.StepSize)] = t.StepSize.ToString(CultureInfo.InvariantCulture),
            [nameof(WheelTuning.AnimationTimeMs)] = t.AnimationTimeMs.ToString(CultureInfo.InvariantCulture),
            [nameof(WheelTuning.PulseScale)] = t.PulseScale.ToString("R", CultureInfo.InvariantCulture),
            [nameof(WheelTuning.Acceleration)] = t.Acceleration ? "true" : "false",
            [nameof(WheelTuning.AccelerationDeltaMs)] = t.AccelerationDeltaMs.ToString(CultureInfo.InvariantCulture),
            [nameof(WheelTuning.AccelerationMax)] = t.AccelerationMax.ToString(CultureInfo.InvariantCulture),
            [nameof(WheelTuning.Horizontal)] = t.Horizontal ? "true" : "false",
            [nameof(WheelTuning.HorizontalShift)] = t.HorizontalShift ? "true" : "false",
            [nameof(WheelTuning.Reverse)] = t.Reverse ? "true" : "false",
            [nameof(WheelTuning.IgnoreTouchpad)] = t.IgnoreTouchpad ? "true" : "false",
        };
    }

    /// <summary>
    /// Parse a wire map over a base tuning.  Missing or malformed entries keep
    /// their base value; unknown keys are ignored.  The result is normalised.
    /// </summary>
    public static WheelTuning FromWire(IReadOnlyDictionary<string, string> values, WheelTuning? baseTuning = null)
    {
        ArgumentNullException.ThrowIfNull(values);
        WheelTuning t = baseTuning ?? WheelTuning.Default;
        if (values.TryGetValue(nameof(WheelTuning.Enabled), out string? enabled) && TryBool(enabled, out bool b)) t = t with { Enabled = b };
        if (values.TryGetValue(nameof(WheelTuning.StepSize), out string? step) && TryInt(step, out int i)) t = t with { StepSize = i };
        if (values.TryGetValue(nameof(WheelTuning.AnimationTimeMs), out string? anim) && TryInt(anim, out i)) t = t with { AnimationTimeMs = i };
        if (values.TryGetValue(nameof(WheelTuning.PulseScale), out string? scale) && TryDouble(scale, out double d)) t = t with { PulseScale = d };
        if (values.TryGetValue(nameof(WheelTuning.Acceleration), out string? acc) && TryBool(acc, out b)) t = t with { Acceleration = b };
        if (values.TryGetValue(nameof(WheelTuning.AccelerationDeltaMs), out string? delta) && TryInt(delta, out i)) t = t with { AccelerationDeltaMs = i };
        if (values.TryGetValue(nameof(WheelTuning.AccelerationMax), out string? max) && TryInt(max, out i)) t = t with { AccelerationMax = i };
        if (values.TryGetValue(nameof(WheelTuning.Horizontal), out string? hz) && TryBool(hz, out b)) t = t with { Horizontal = b };
        if (values.TryGetValue(nameof(WheelTuning.HorizontalShift), out string? hs) && TryBool(hs, out b)) t = t with { HorizontalShift = b };
        if (values.TryGetValue(nameof(WheelTuning.Reverse), out string? rev) && TryBool(rev, out b)) t = t with { Reverse = b };
        if (values.TryGetValue(nameof(WheelTuning.IgnoreTouchpad), out string? tp) && TryBool(tp, out b)) t = t with { IgnoreTouchpad = b };
        return t.Normalize();
    }

    private static bool TryBool(string text, out bool value)
    {
        if (bool.TryParse(text.Trim(), out value)) return true;
        if (text.Trim() == "1") { value = true; return true; }
        if (text.Trim() == "0") { value = false; return true; }
        value = false;
        return false;
    }

    /// <summary>
    /// Integer wire value.  A decimal string such as "137.5" is accepted and rounded
    /// half-away-from-zero (older builds wrote fractional text); the result is clamped
    /// afterwards by <see cref="WheelTuning.Normalize"/>.
    /// </summary>
    private static bool TryInt(string text, out int value)
    {
        if (int.TryParse(text.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out value)) return true;
        if (double.TryParse(text.Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out double d)
            && !double.IsNaN(d) && !double.IsInfinity(d))
        {
            if (d <= int.MinValue) { value = int.MinValue; return true; }
            if (d >= int.MaxValue) { value = int.MaxValue; return true; }
            value = (int)Math.Round(d, MidpointRounding.AwayFromZero);
            return true;
        }
        value = 0;
        return false;
    }

    private static bool TryDouble(string text, out double value) =>
        double.TryParse(text.Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out value);
}
