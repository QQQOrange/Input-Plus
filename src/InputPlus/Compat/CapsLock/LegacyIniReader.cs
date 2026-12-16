using InputPlus.HoldDrag;

namespace InputPlus.Compat.CapsLock;

/// <summary>Parsed key/value sections of a historical configuration file.</summary>
public sealed record IniDocument(IReadOnlyDictionary<string, IReadOnlyDictionary<string, string>> Sections)
{
    private static readonly IReadOnlyDictionary<string, string> Empty =
        new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

    public bool HasSection(string name) => Sections.ContainsKey(name);

    public IReadOnlyDictionary<string, string> Section(string name) =>
        Sections.TryGetValue(name, out IReadOnlyDictionary<string, string>? section) ? section : Empty;
}

/// <summary>Typed settings read from a historical configuration file.</summary>
public sealed record LegacyConfig
{
    public DragTuning Tuning { get; init; } = DragTuning.Default;

    public SnapTuning Snap { get; init; } = SnapTuning.Default;

    public Blacklist Blacklist { get; init; } = Blacklist.Default;

    public bool DragEnabled { get; init; } = true;

    public bool HasBlacklistSection { get; init; }
}

/// <summary>
/// Reader for the historical configuration file format only (sections with
/// key=value lines, ';' and '#' comments, optional BOM and quotes).  This is the
/// single place that spells the three released section names; every consumer
/// works with typed objects, and unknown keys are ignored instead of failing.
/// </summary>
public static class LegacyIniReader
{
    public const string InteractionSection = "Input";
    public const string TuningSection = "Performance";
    public const string BlockSection = "Blacklist";

    public static IniDocument Parse(string? text)
    {
        var sections = new Dictionary<string, IReadOnlyDictionary<string, string>>(StringComparer.OrdinalIgnoreCase);
        Dictionary<string, string>? current = null;
        if (!string.IsNullOrEmpty(text))
        {
            string body = text.TrimStart('\uFEFF').Replace("\r\n", "\n").Replace('\r', '\n');
            foreach (string raw in body.Split('\n'))
            {
                string line = raw.Trim();
                if (line.Length == 0 || line[0] == ';' || line[0] == '#') continue;
                if (line[0] == '[')
                {
                    int close = line.IndexOf(']');
                    if (close <= 1) continue;
                    string name = line.Substring(1, close - 1).Trim();
                    if (name.Length == 0) continue;
                    current = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                    sections[name] = current;
                    continue;
                }
                int eq = line.IndexOf('=');
                if (eq <= 0 || current is null) continue;
                string key = line.Substring(0, eq).Trim();
                if (key.Length == 0) continue;
                current[key] = Unquote(line.Substring(eq + 1).Trim());
            }
        }
        return new IniDocument(sections);
    }

    public static LegacyConfig Read(string? text)
    {
        IniDocument doc = Parse(text);
        Dictionary<string, string> merged = Merge(doc.Section(TuningSection), doc.Section(InteractionSection));

        DragTuning tuning = DragOptionsWire.FromWire(merged);
        SnapTuning snap = SnapOptionsWire.FromWire(merged);
        bool enabled = !merged.TryGetValue("HoldDragEnabled", out string? flag) || !IsFalse(flag);

        Blacklist blacklist = Blacklist.Default;
        bool hasBlockSection = doc.HasSection(BlockSection);
        if (hasBlockSection)
        {
            blacklist = blacklist.Concat(Blacklist.FromIni(doc.Section(BlockSection)));
        }
        return new LegacyConfig
        {
            Tuning = tuning,
            Snap = snap,
            Blacklist = blacklist,
            DragEnabled = enabled,
            HasBlacklistSection = hasBlockSection,
        };
    }

    private static Dictionary<string, string> Merge(
        IReadOnlyDictionary<string, string> first,
        IReadOnlyDictionary<string, string> second)
    {
        var merged = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (KeyValuePair<string, string> pair in first) merged[pair.Key] = pair.Value;
        foreach (KeyValuePair<string, string> pair in second) merged[pair.Key] = pair.Value;
        return merged;
    }

    private static bool IsFalse(string text)
    {
        string t = text.Trim();
        return IsWord(t, "false") || IsWord(t, "no") || IsWord(t, "off") || t == "0";
    }

    private static bool IsWord(string text, string word) =>
        string.Equals(text, word, StringComparison.OrdinalIgnoreCase);

    private static string Unquote(string value)
    {
        if (value.Length >= 2 && value[0] == '"' && value[^1] == '"')
        {
            return value.Substring(1, value.Length - 2);
        }
        return value;
    }
}
