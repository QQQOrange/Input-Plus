namespace InputPlus.Gestures;

/// <summary>
/// Wire codec for the three user-facing alignment thresholds.  Released
/// configuration files keep their historical key names; only this adapter
/// knows those spellings, every other source file uses AlignTuning names.
/// </summary>
public static class GestureOptionsWire
{
    // Historical wire keys retained verbatim for configuration compatibility.
    public const string ThresholdKey = "WgThreshold"; // g1-allow: released config wire key
    public const string ImmediateThresholdKey = "WgImmediateThreshold"; // g1-allow: released config wire key
    public const string TieMarginKey = "WgTieMargin"; // g1-allow: released config wire key

    public static readonly string[] Keys = { ThresholdKey, ImmediateThresholdKey, TieMarginKey };

    public static Dictionary<string, string> ToWire(AlignTuning tuning)
    {
        ArgumentNullException.ThrowIfNull(tuning);
        var values = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            [ThresholdKey] = tuning.Threshold.ToString("R", System.Globalization.CultureInfo.InvariantCulture),
            [ImmediateThresholdKey] = tuning.ImmediateThreshold.ToString("R", System.Globalization.CultureInfo.InvariantCulture),
            [TieMarginKey] = (tuning.TieMarginRatio * tuning.Threshold).ToString("R", System.Globalization.CultureInfo.InvariantCulture),
        };
        return values;
    }

    public static AlignTuning FromWire(IReadOnlyDictionary<string, string> values, AlignTuning? baseTuning = null)
    {
        ArgumentNullException.ThrowIfNull(values);
        AlignTuning t = baseTuning ?? AlignTuning.Default;
        double threshold = Parse(values, ThresholdKey, t.Threshold);
        double immediate = Parse(values, ImmediateThresholdKey, t.ImmediateThreshold);
        double tieAbsolute = Parse(values, TieMarginKey, t.TieMarginRatio * threshold);
        threshold = Math.Clamp(threshold, 0.001, 1.0);
        immediate = Math.Clamp(immediate, 0.001, 1.0);
        double ratio = threshold <= 0.0 ? t.TieMarginRatio : Math.Clamp(tieAbsolute / threshold, 0.0, 1.0);
        return t with
        {
            Threshold = threshold,
            ImmediateThreshold = immediate,
            TieMarginRatio = ratio,
        };
    }

    private static double Parse(IReadOnlyDictionary<string, string> values, string key, double fallback)
    {
        if (!values.TryGetValue(key, out string? text) || string.IsNullOrWhiteSpace(text)) return fallback;
        return double.TryParse(text, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out double parsed)
            ? parsed
            : fallback;
    }
}
