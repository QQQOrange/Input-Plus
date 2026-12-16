using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace InputPlus.Host;

/// <summary>
/// JSON settings document with atomic writes: the previous file is rotated to
/// <c>&lt;path&gt;.bak</c> before the new content replaces it through a sibling
/// temporary file.  A failed write never truncates the existing document.
/// </summary>
public sealed class HostSettingsStore
{
    public HostSettingsStore(string filePath)
    {
        if (string.IsNullOrWhiteSpace(filePath)) throw new ArgumentException("settings path required", nameof(filePath));
        FilePath = Path.GetFullPath(filePath);
    }

    public string FilePath { get; }

    public string BackupPath => FilePath + ".bak";

    public JsonObject Load()
    {
        if (!File.Exists(FilePath)) return new JsonObject();
        string text = File.ReadAllText(FilePath, Encoding.UTF8);
        if (string.IsNullOrWhiteSpace(text)) throw new InvalidDataException("settings file is empty");
        JsonNode? node = JsonNode.Parse(text);
        return node as JsonObject ?? throw new InvalidDataException("settings root must be a JSON object");
    }

    public void Save(JsonObject document)
    {
        ArgumentNullException.ThrowIfNull(document);
        string? directory = Path.GetDirectoryName(FilePath);
        if (!string.IsNullOrEmpty(directory)) Directory.CreateDirectory(directory);
        if (File.Exists(FilePath)) File.Copy(FilePath, BackupPath, overwrite: true);

        string tempPath = FilePath + ".tmp-" + Guid.NewGuid().ToString("N");
        string json = document.ToJsonString(new JsonSerializerOptions { WriteIndented = true });
        try
        {
            File.WriteAllText(tempPath, json + Environment.NewLine, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
            File.Move(tempPath, FilePath, overwrite: true);
        }
        finally
        {
            if (File.Exists(tempPath)) File.Delete(tempPath);
        }
    }

    public static string? ReadString(JsonObject document, string key)
    {
        ArgumentNullException.ThrowIfNull(document);
        return document.TryGetPropertyValue(key, out JsonNode? node) && node is JsonValue value && value.TryGetValue(out string? text)
            ? text
            : null;
    }

    public static bool ReadBool(JsonObject document, string key, bool fallback)
    {
        ArgumentNullException.ThrowIfNull(document);
        if (!document.TryGetPropertyValue(key, out JsonNode? node) || node is not JsonValue value) return fallback;
        if (value.TryGetValue(out bool b)) return b;
        if (value.TryGetValue(out string? text))
        {
            string trimmed = text.Trim();
            if (bool.TryParse(trimmed, out b)) return b;
            if (trimmed == "1") return true;
            if (trimmed == "0") return false;
        }
        return fallback;
    }

    public static int ReadInt(JsonObject document, string key, int fallback)
    {
        ArgumentNullException.ThrowIfNull(document);
        if (!document.TryGetPropertyValue(key, out JsonNode? node) || node is not JsonValue value) return fallback;
        if (value.TryGetValue(out int i)) return i;
        if (value.TryGetValue(out string? text) && int.TryParse(text.Trim(), out i)) return i;
        return fallback;
    }

    public static double ReadDouble(JsonObject document, string key, double fallback)
    {
        ArgumentNullException.ThrowIfNull(document);
        if (!document.TryGetPropertyValue(key, out JsonNode? node) || node is not JsonValue value) return fallback;
        if (value.TryGetValue(out double d)) return d;
        if (value.TryGetValue(out string? text) && double.TryParse(text.Trim(), System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out d)) return d;
        return fallback;
    }

    public static Dictionary<string, string> ReadWireStrings(JsonObject document)
    {
        ArgumentNullException.ThrowIfNull(document);
        var values = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (KeyValuePair<string, JsonNode?> pair in document)
        {
            if (pair.Value is not JsonValue value) continue;
            if (value.TryGetValue(out string? text))
            {
                values[pair.Key] = text;
            }
            else if (value.TryGetValue(out bool b))
            {
                values[pair.Key] = b ? "true" : "false";
            }
            else
            {
                string raw = value.ToJsonString();
                values[pair.Key] = raw;
            }
        }
        return values;
    }
}
