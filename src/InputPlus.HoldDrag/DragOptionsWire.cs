using System.Globalization;

namespace InputPlus.HoldDrag;

/// <summary>
/// Persistence adapter for hold-drag tuning.  Wire keys are the property names;
/// values use invariant text and are clamped on read.  All key spelling for
/// this module lives here.
/// </summary>
public static class DragOptionsWire
{
    public static Dictionary<string, string> ToWire(DragTuning tuning)
    {
        ArgumentNullException.ThrowIfNull(tuning);
        DragTuning t = tuning.Normalize();
        return new Dictionary<string, string>(StringComparer.Ordinal)
        {
            [nameof(DragTuning.CenterFraction)] = t.CenterFraction.ToString(CultureInfo.InvariantCulture),
            [nameof(DragTuning.SidesFraction)] = t.SidesFraction.ToString(CultureInfo.InvariantCulture),
            [nameof(DragTuning.MoveTrans)] = t.MoveTrans.ToString(CultureInfo.InvariantCulture),
            [nameof(DragTuning.MoveRate)] = t.MoveRate.ToString(CultureInfo.InvariantCulture),
            [nameof(DragTuning.ResizeRate)] = t.ResizeRate.ToString(CultureInfo.InvariantCulture),
            [nameof(DragTuning.ResizeCenter)] = t.ResizeCenter.ToString(CultureInfo.InvariantCulture),
            [nameof(DragTuning.ResizeBothAxes)] = t.ResizeBothAxes ? "true" : "false",
            [nameof(DragTuning.ResizeAxesThreshold)] = t.ResizeAxesThreshold.ToString(CultureInfo.InvariantCulture),
            [nameof(DragTuning.HoldDelayMs)] = t.HoldDelayMs.ToString(CultureInfo.InvariantCulture),
            [nameof(DragTuning.MinWindowWidth)] = t.MinWindowWidth.ToString(CultureInfo.InvariantCulture),
            [nameof(DragTuning.MinWindowHeight)] = t.MinWindowHeight.ToString(CultureInfo.InvariantCulture),
            [nameof(DragTuning.ResizeFineRate)] = t.ResizeFineRate.ToString(CultureInfo.InvariantCulture),
            [nameof(DragTuning.AutoRemaximize)] = t.AutoRemaximize.ToString(CultureInfo.InvariantCulture),
            [nameof(DragTuning.AutoFocus)] = t.AutoFocus ? "true" : "false",
            [nameof(DragTuning.RefreshDelayMs)] = t.RefreshDelayMs.ToString(CultureInfo.InvariantCulture),
        };
    }

    public static DragTuning FromWire(IReadOnlyDictionary<string, string> values, DragTuning? baseTuning = null)
    {
        ArgumentNullException.ThrowIfNull(values);
        DragTuning t = baseTuning ?? DragTuning.Default;
        if (TryInt(values, nameof(DragTuning.CenterFraction), out int i)) t = t with { CenterFraction = i };
        if (TryInt(values, nameof(DragTuning.SidesFraction), out i)) t = t with { SidesFraction = i };
        if (TryInt(values, nameof(DragTuning.MoveTrans), out i)) t = t with { MoveTrans = i };
        if (TryInt(values, nameof(DragTuning.MoveRate), out i)) t = t with { MoveRate = i };
        if (TryInt(values, nameof(DragTuning.ResizeRate), out i)) t = t with { ResizeRate = i };
        if (TryInt(values, nameof(DragTuning.ResizeCenter), out i)) t = t with { ResizeCenter = i };
        if (TryBool(values, nameof(DragTuning.ResizeBothAxes), out bool b)) t = t with { ResizeBothAxes = b };
        if (TryInt(values, nameof(DragTuning.ResizeAxesThreshold), out i)) t = t with { ResizeAxesThreshold = i };
        if (TryInt(values, nameof(DragTuning.HoldDelayMs), out i)) t = t with { HoldDelayMs = i };
        if (TryInt(values, nameof(DragTuning.MinWindowWidth), out i)) t = t with { MinWindowWidth = i };
        if (TryInt(values, nameof(DragTuning.MinWindowHeight), out i)) t = t with { MinWindowHeight = i };
        if (TryInt(values, nameof(DragTuning.ResizeFineRate), out i)) t = t with { ResizeFineRate = i };
        if (TryInt(values, nameof(DragTuning.AutoRemaximize), out i)) t = t with { AutoRemaximize = i };
        if (TryBool(values, nameof(DragTuning.AutoFocus), out b)) t = t with { AutoFocus = b };
        if (TryInt(values, nameof(DragTuning.RefreshDelayMs), out i)) t = t with { RefreshDelayMs = i };
        return t.Normalize();
    }

    private static bool TryInt(IReadOnlyDictionary<string, string> values, string key, out int value)
    {
        value = 0;
        return values.TryGetValue(key, out string? text) &&
               int.TryParse(text.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out value);
    }

    private static bool TryBool(IReadOnlyDictionary<string, string> values, string key, out bool value)
    {
        value = false;
        if (!values.TryGetValue(key, out string? text)) return false;
        string trimmed = text.Trim();
        if (bool.TryParse(trimmed, out value)) return true;
        if (trimmed == "1") { value = true; return true; }
        if (trimmed == "0") { value = false; return true; }
        return false;
    }
}
