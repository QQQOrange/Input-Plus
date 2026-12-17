namespace InputPlus.Gestures;

/// <summary>
/// Wire codec for the three user-facing alignment thresholds.  Current
/// configuration files use the three <c>Align*</c> keys below; the legacy
/// spellings are accepted on read only and are never written back.  Only
/// this adapter knows the legacy spellings; every other source file uses
/// AlignTuning names.
/// </summary>
public static class GestureOptionsWire
{
    // Current wire keys: the only names ToWire emits; FromWire prefers them.
    public const string ThresholdKey = "AlignThreshold";
    public const string ImmediateThresholdKey = "AlignImmediateThreshold";
    public const string TieMarginKey = "AlignTieMargin";

    // Legacy wire keys: read-only compatibility with released configuration files.
    public const string LegacyThresholdKey = "WgThreshold"; // g1-allow: legacy read-only wire key
    public const string LegacyImmediateThresholdKey = "WgImmediateThreshold"; // g1-allow: legacy read-only wire key
    public const string LegacyTieMarginKey = "WgTieMargin"; // g1-allow: legacy read-only wire key

    public static readonly string[] Keys = { ThresholdKey, ImmediateThresholdKey, TieMarginKey };
    public static readonly string[] LegacyKeys = { LegacyThresholdKey, LegacyImmediateThresholdKey, LegacyTieMarginKey };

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
        double threshold = ParseEither(values, ThresholdKey, LegacyThresholdKey, t.Threshold);
        double immediate = ParseEither(values, ImmediateThresholdKey, LegacyImmediateThresholdKey, t.ImmediateThreshold);
        double tieAbsolute = ParseEither(values, TieMarginKey, LegacyTieMarginKey, t.TieMarginRatio * threshold);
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

    private static double ParseEither(IReadOnlyDictionary<string, string> values, string key, string legacyKey, double fallback)
    {
        if (values.TryGetValue(key, out string? text) && !string.IsNullOrWhiteSpace(text))
            return ParseText(text, fallback);
        if (values.TryGetValue(legacyKey, out string? legacyText) && !string.IsNullOrWhiteSpace(legacyText))
            return ParseText(legacyText, fallback);
        return fallback;
    }

    private static double ParseText(string text, double fallback) =>
        double.TryParse(text, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out double parsed)
        && double.IsFinite(parsed)
            ? parsed
            : fallback;
}
