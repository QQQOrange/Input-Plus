using System.Text.Json;

namespace InputPlus.Gestures;

/// <summary>Kind of external gesture data file recognised by format sniffing.</summary>
public enum GestureFileKind
{
    Unknown = 0,
    BuiltinPack = 1,
    UserConfig = 2,
}

/// <summary>
/// One gesture of a built-in gesture pack.  <see cref="Path"/> stores the
/// source's flat 0..1000 normalised integer pairs divided by 1000, so every
/// coordinate lies in [-1, 1].  All other fields stay verbatim strings so the
/// caller decides how to interpret action payloads.
/// </summary>
public sealed record BuiltinGestureEntry(
    string Id,
    string Name,
    string Kind,
    string Button,
    string Chord,
    int Wheel,
    int Corner,
    int Edge,
    IReadOnlyList<Vec2> Path,
    string Pattern,
    string Action,
    string Arg,
    string AppPath,
    bool Enabled,
    bool Immediate,
    bool HideLabel,
    string Note)
{
    public int PathPointCount => Path.Count;

    public bool HasPath => Path.Count > 0;

    /// <summary>Mouse code of <see cref="Button"/>, or -1 when unrecognised.</summary>
    public int MouseCode => GestureImportFormat.ButtonCode(Button);
}

/// <summary>Result of parsing a built-in gesture pack document.</summary>
public sealed record BuiltinGesturePack(
    int Version,
    string GeneratedFrom,
    IReadOnlyList<BuiltinGestureEntry> Gestures,
    int Skipped)
{
    public int Count => Gestures.Count;
}

/// <summary>
/// One step of a configured intent: a key press (<c>KeyDown</c>), a freehand
/// stroke (<c>Stroke</c>) or a move-to-edge-or-corner constraint.
/// </summary>
public sealed record GestureStepRecord(
    string Kind,
    string Key,
    int EdgeMask,
    IReadOnlyList<Vec2> Path);

/// <summary>
/// One command attached to an intent.  <see cref="Fields"/> keeps the simple
/// scalar members of the command object verbatim; nested command lists are
/// counted, not flattened.
/// </summary>
public sealed record GestureCommandRecord(
    string Type,
    IReadOnlyDictionary<string, string> Fields,
    int NestedCommandCount);

/// <summary>One configured intent inside a scope (general, app, group, special).</summary>
public sealed record GestureIntentRecord(
    string Name,
    IReadOnlyList<GestureStepRecord> Steps,
    GestureCommandRecord? Command,
    bool ExecuteOnRecognize)
{
    public bool HasStroke
    {
        get
        {
            for (int i = 0; i < Steps.Count; i++)
            {
                if (Steps[i].Kind.Equals("Stroke", StringComparison.Ordinal)
                    && Steps[i].Path.Count >= 2)
                {
                    return true;
                }
            }
            return false;
        }
    }
}

public enum GestureScopeKind
{
    General = 0,
    Application = 1,
    Group = 2,
    Special = 3,
}

/// <summary>One scope collection entry with its intents.</summary>
public sealed record GestureScopeRecord(
    GestureScopeKind Kind,
    string Id,
    string Name,
    string Path,
    IReadOnlyList<string> Children,
    IReadOnlyList<GestureIntentRecord> Intents);

/// <summary>Parsed user configuration: scopes, intent totals and skipped entries.</summary>
public sealed record GestureConfigDocument(
    IReadOnlyList<GestureScopeRecord> Scopes,
    int IntentCount,
    int SkippedIntents);

/// <summary>
/// Read-only parser for the two external gesture data shapes: the shipped
/// built-in pack format (<c>{ Version, GeneratedFrom, Gestures: [...] }</c>)
/// and the user configuration format (<c>{ General, Apps, Groups, Specials }</c>).
/// This module only decodes structure; it never translates commands into
/// actions and never touches the file system.  Entries that cannot be shaped
/// into the model are counted in <c>Skipped</c> instead of throwing.
/// </summary>
public static class GestureImportFormat
{
    public const double PathUnitsPerPoint = 1000.0;

    public static GestureFileKind Detect(string? json)
    {
        if (string.IsNullOrWhiteSpace(json)) return GestureFileKind.Unknown;
        try
        {
            using JsonDocument document = JsonDocument.Parse(json);
            return DetectRoot(document.RootElement);
        }
        catch (JsonException)
        {
            return GestureFileKind.Unknown;
        }
    }

    public static BuiltinGesturePack? ParseBuiltinPack(string? json)
    {
        if (string.IsNullOrWhiteSpace(json)) return null;
        try
        {
            using JsonDocument document = JsonDocument.Parse(json);
            return ParseBuiltinRoot(document.RootElement);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    public static GestureConfigDocument? ParseUserConfig(string? json)
    {
        if (string.IsNullOrWhiteSpace(json)) return null;
        try
        {
            using JsonDocument document = JsonDocument.Parse(json);
            return ParseUserRoot(document.RootElement);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    /// <summary>
    /// Maps a textual button name to the numeric mouse code shared by the
    /// trigger catalogue (left=1, right=2, middle=0, side1=3, side2=4).
    /// </summary>
    public static int ButtonCode(string? button) => (button ?? string.Empty).Trim().ToLowerInvariant() switch
    {
        "left" => 1,
        "right" => 2,
        "middle" => 0,
        "x1" or "side1" or "xbutton1" => 3,
        "x2" or "side2" or "xbutton2" => 4,
        _ => -1,
    };

    private static GestureFileKind DetectRoot(JsonElement root)
    {
        if (root.ValueKind != JsonValueKind.Object) return GestureFileKind.Unknown;
        if (root.TryGetProperty("Gestures", out JsonElement gestures) && gestures.ValueKind == JsonValueKind.Array)
        {
            return GestureFileKind.BuiltinPack;
        }
        if (root.TryGetProperty("General", out _)
            || root.TryGetProperty("Apps", out _)
            || root.TryGetProperty("Groups", out _)
            || root.TryGetProperty("Specials", out _))
        {
            return GestureFileKind.UserConfig;
        }
        return GestureFileKind.Unknown;
    }

    private static BuiltinGesturePack? ParseBuiltinRoot(JsonElement root)
    {
        if (root.ValueKind != JsonValueKind.Object) return null;
        if (!root.TryGetProperty("Gestures", out JsonElement gestures) || gestures.ValueKind != JsonValueKind.Array)
        {
            return null;
        }

        int version = Int(root, "Version");
        string generatedFrom = Str(root, "GeneratedFrom");
        var entries = new List<BuiltinGestureEntry>();
        int skipped = 0;

        foreach (JsonElement item in gestures.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.Object)
            {
                skipped++;
                continue;
            }
            string name = Str(item, "Name");
            if (name.Length == 0)
            {
                skipped++;
                continue;
            }

            entries.Add(new BuiltinGestureEntry(
                Id: Str(item, "Id"),
                Name: name,
                Kind: Str(item, "Kind"),
                Button: Str(item, "Button"),
                Chord: Str(item, "Chord"),
                Wheel: Int(item, "Wheel"),
                Corner: Int(item, "Corner"),
                Edge: Int(item, "Edge"),
                Path: ReadFlatPath(item, "Path", 1.0 / PathUnitsPerPoint),
                Pattern: Str(item, "Pattern"),
                Action: Str(item, "Action"),
                Arg: Str(item, "Arg"),
                AppPath: Str(item, "AppPath"),
                Enabled: Bool(item, "Enabled", true),
                Immediate: Bool(item, "Immediate"),
                HideLabel: Bool(item, "HideLabel"),
                Note: Str(item, "Note")));
        }
        return new BuiltinGesturePack(version, generatedFrom, entries, skipped);
    }

    private static GestureConfigDocument? ParseUserRoot(JsonElement root)
    {
        if (root.ValueKind != JsonValueKind.Object) return null;
        bool recognised = root.TryGetProperty("General", out _)
            || root.TryGetProperty("Apps", out _)
            || root.TryGetProperty("Groups", out _)
            || root.TryGetProperty("Specials", out _);
        if (!recognised) return null;

        var scopes = new List<GestureScopeRecord>();
        int skipped = 0;

        if (root.TryGetProperty("General", out JsonElement general) && general.ValueKind == JsonValueKind.Object)
        {
            scopes.Add(new GestureScopeRecord(
                GestureScopeKind.General, "general", string.Empty, string.Empty,
                Array.Empty<string>(), ReadIntents(general, ref skipped)));
        }

        if (root.TryGetProperty("Apps", out JsonElement apps) && apps.ValueKind == JsonValueKind.Array)
        {
            foreach (JsonElement app in apps.EnumerateArray())
            {
                if (app.ValueKind != JsonValueKind.Object)
                {
                    skipped++;
                    continue;
                }
                scopes.Add(new GestureScopeRecord(
                    GestureScopeKind.Application,
                    Str(app, "Id"),
                    Str(app, "Name"),
                    Str(app, "Path"),
                    Array.Empty<string>(),
                    ReadIntents(app, ref skipped)));
            }
        }

        if (root.TryGetProperty("Groups", out JsonElement groups) && groups.ValueKind == JsonValueKind.Array)
        {
            foreach (JsonElement group in groups.EnumerateArray())
            {
                if (group.ValueKind != JsonValueKind.Object)
                {
                    skipped++;
                    continue;
                }
                var children = new List<string>();
                if (group.TryGetProperty("Children", out JsonElement childArray)
                    && childArray.ValueKind == JsonValueKind.Array)
                {
                    foreach (JsonElement child in childArray.EnumerateArray())
                    {
                        if (child.ValueKind != JsonValueKind.String) continue;
                        string id = (child.GetString() ?? string.Empty).Trim();
                        if (id.Length > 0) children.Add(id);
                    }
                }
                scopes.Add(new GestureScopeRecord(
                    GestureScopeKind.Group,
                    Str(group, "Id"),
                    Str(group, "Name"),
                    string.Empty,
                    children,
                    ReadIntents(group, ref skipped)));
            }
        }

        if (root.TryGetProperty("Specials", out JsonElement specials) && specials.ValueKind == JsonValueKind.Array)
        {
            foreach (JsonElement special in specials.EnumerateArray())
            {
                if (special.ValueKind != JsonValueKind.Object)
                {
                    skipped++;
                    continue;
                }
                string type = Str(special, "$type");
                string id = type.Length > 0 ? type : Str(special, "Id");
                scopes.Add(new GestureScopeRecord(
                    GestureScopeKind.Special,
                    id,
                    Str(special, "Name"),
                    string.Empty,
                    Array.Empty<string>(),
                    ReadIntents(special, ref skipped)));
            }
        }

        int intentCount = 0;
        foreach (GestureScopeRecord scope in scopes) intentCount += scope.Intents.Count;
        return new GestureConfigDocument(scopes, intentCount, skipped);
    }

    private static IReadOnlyList<GestureIntentRecord> ReadIntents(JsonElement owner, ref int skipped)
    {
        if (!owner.TryGetProperty("Intents", out JsonElement intents) || intents.ValueKind != JsonValueKind.Array)
        {
            return Array.Empty<GestureIntentRecord>();
        }

        var list = new List<GestureIntentRecord>();
        foreach (JsonElement intent in intents.EnumerateArray())
        {
            if (intent.ValueKind != JsonValueKind.Object)
            {
                skipped++;
                continue;
            }

            string name = Str(intent, "Name");
            IReadOnlyList<GestureStepRecord> steps = ReadSteps(intent);
            GestureCommandRecord? command = ReadCommand(intent);
            bool executeOnRecognize = Bool(intent, "ExecuteOnRecognize");

            // An entry with neither a shape nor a command is an empty shell,
            // whatever its display name is.
            if (steps.Count == 0 && command is null)
            {
                skipped++;
                continue;
            }
            list.Add(new GestureIntentRecord(name, steps, command, executeOnRecognize));
        }
        return list;
    }

    private static IReadOnlyList<GestureStepRecord> ReadSteps(JsonElement intent)
    {
        if (!intent.TryGetProperty("Gesture", out JsonElement gesture) || gesture.ValueKind != JsonValueKind.Array)
        {
            return Array.Empty<GestureStepRecord>();
        }

        var steps = new List<GestureStepRecord>();
        foreach (JsonElement part in gesture.EnumerateArray())
        {
            if (part.ValueKind != JsonValueKind.Object) continue;
            string type = Str(part, "$type");
            switch (type)
            {
                case "KeyDown":
                    steps.Add(new GestureStepRecord("KeyDown", Str(part, "Key"), 0, Array.Empty<Vec2>()));
                    break;

                case "Stroke":
                    steps.Add(new GestureStepRecord(
                        "Stroke", string.Empty, 0, ReadFlatPath(part, "P", 1.0)));
                    break;

                case "MoveToEdgeCorner":
                    steps.Add(new GestureStepRecord(
                        "MoveToEdgeCorner", string.Empty, ParseEdgeCornerMask(part), Array.Empty<Vec2>()));
                    break;

                default:
                    steps.Add(new GestureStepRecord(type, string.Empty, 0, Array.Empty<Vec2>()));
                    break;
            }
        }
        return steps;
    }

    /// <summary>
    /// Reads the bit-mask edge/corner constraint: 1=top, 2=right, 4=bottom,
    /// 8=left; a corner is the sum of its two sides (3, 6, 9, 12).
    /// </summary>
    private static int ParseEdgeCornerMask(JsonElement part)
    {
        if (!part.TryGetProperty("EdgeCorner", out JsonElement edgeCorner)) return 0;
        if (edgeCorner.ValueKind != JsonValueKind.Object) return 0;
        return Int(edgeCorner, "Value");
    }

    private static GestureCommandRecord? ReadCommand(JsonElement intent)
    {
        if (!intent.TryGetProperty("Command", out JsonElement command) || command.ValueKind != JsonValueKind.Object)
        {
            return null;
        }

        string type = Str(command, "$type");
        var fields = new Dictionary<string, string>(StringComparer.Ordinal);
        int nested = 0;
        foreach (JsonProperty property in command.EnumerateObject())
        {
            switch (property.Value.ValueKind)
            {
                case JsonValueKind.String:
                    fields[property.Name] = property.Value.GetString() ?? string.Empty;
                    break;
                case JsonValueKind.Number:
                case JsonValueKind.True:
                case JsonValueKind.False:
                    fields[property.Name] = property.Value.GetRawText();
                    break;
                case JsonValueKind.Array:
                    if (property.Name.Equals("Commands", StringComparison.Ordinal))
                    {
                        nested = property.Value.GetArrayLength();
                    }
                    break;
            }
        }
        return new GestureCommandRecord(type, fields, nested);
    }

    private static IReadOnlyList<Vec2> ReadFlatPath(JsonElement owner, string property, double scale)
    {
        if (!owner.TryGetProperty(property, out JsonElement array) || array.ValueKind != JsonValueKind.Array)
        {
            return Array.Empty<Vec2>();
        }

        var numbers = new List<double>();
        foreach (JsonElement element in array.EnumerateArray())
        {
            if (element.ValueKind != JsonValueKind.Number) continue;
            if (element.TryGetDouble(out double value) && double.IsFinite(value)) numbers.Add(value);
        }

        var points = new List<Vec2>(numbers.Count / 2);
        for (int i = 0; i + 1 < numbers.Count; i += 2)
        {
            points.Add(new Vec2(numbers[i] * scale, numbers[i + 1] * scale));
        }
        return points;
    }

    private static string Str(JsonElement owner, string name)
        => owner.ValueKind == JsonValueKind.Object
           && owner.TryGetProperty(name, out JsonElement value)
           && value.ValueKind == JsonValueKind.String
            ? (value.GetString() ?? string.Empty).Trim()
            : string.Empty;

    private static int Int(JsonElement owner, string name, int fallback = 0)
        => owner.ValueKind == JsonValueKind.Object
           && owner.TryGetProperty(name, out JsonElement value)
           && value.ValueKind == JsonValueKind.Number
           && value.TryGetInt32(out int parsed)
            ? parsed
            : fallback;

    private static bool Bool(JsonElement owner, string name, bool fallback = false)
    {
        if (owner.ValueKind != JsonValueKind.Object || !owner.TryGetProperty(name, out JsonElement value))
        {
            return fallback;
        }
        return value.ValueKind switch
        {
            JsonValueKind.True => true,
            JsonValueKind.False => false,
            _ => fallback,
        };
    }
}
