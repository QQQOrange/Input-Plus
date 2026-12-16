using System.IO.Compression;
using System.Text;

namespace InputPlus.Gestures;

/// <summary>Parsed command line of <c>--gesture-prefs</c>.</summary>
public sealed record GesturePrefsArgs(bool Present, string? Source, bool Dry);

/// <summary>
/// File system surface required by the preference import contract.  Production
/// code passes a real file system adapter; tests pass an in-memory map.  The
/// contract layer itself never opens a path or writes anything.
/// </summary>
public interface IGesturePrefsIo
{
    bool FileExists(string path);

    bool DirectoryExists(string path);

    long GetFileLength(string path);

    string ReadAllText(string path);

    byte[] ReadAllBytes(string path);
}

/// <summary>
/// Host-supplied environment for one import run: storage location, clock
/// label, file access, the current local values and the persistence callback.
/// The callback is invoked only when at least one value actually changes and
/// the run is not a dry run.
/// </summary>
public sealed record GesturePrefsCliEnvironment(
    string DataDirectory,
    string TimestampText,
    IGesturePrefsIo Io,
    GestureAppearanceSettings CurrentSettings,
    Func<GestureAppearanceSettings, bool>? SaveSettings = null);

/// <summary>Deterministic result of one run: the full report text and exit code.</summary>
public sealed record GesturePrefsCliResult(string Report, int ExitCode);

/// <summary>
/// Pure contract for <c>--gesture-prefs &lt;path&gt; [--dry]</c>: argument
/// parsing, input-shape resolution (preference file, containing directory,
/// <c>.wg28bw</c> zip backup, or a sibling preference file next to a gesture
/// list), report text and exit-code rules.  All side effects are delegated to
/// <see cref="IGesturePrefsIo"/> and the save callback.
/// </summary>
public static class GesturePrefsCliContract
{
    public const string Flag = "--gesture-prefs";
    public const string DryFlag = "--dry";
    public const string ReportFileName = "gesture-prefs.txt";
    public const string PrefsFileName = "prefs.json";
    public const string GestureFileName = "gestures.json";

    public const int ExitOk = 0;
    public const int ExitUsageOrFile = 2;
    public const int ExitFailure = 3;

    public const string HeaderLine = "Input Plus · 手势外观/时序偏好导入";
    public const string UsageLine = "缺少参数。用法：--gesture-prefs <prefs.json | 目录 | .wg28bw> [--dry]";
    public const string NoPrefsLine = "这个路径里没有 prefs.json（外观设置就在它旁边）。";
    public const string UnreadableLine = "认不出任何可导入的项（文件损坏，或者不是该格式的外观配置文件）。";
    public const string NoChangesLine = "  与你现在的设置一致，没有改动";
    public const string DryLine = "（--dry：只演练，没有写盘）";
    public const string SavedLine = "已写盘：settings.json（旧版已轮换成 settings.json.bak）";
    public const string SaveFailedLine = "写盘失败（见日志）";

    /// <summary>
    /// Extracts the flag, the first following non-flag token as the source and
    /// whether <c>--dry</c> appears anywhere on the command line.
    /// </summary>
    public static GesturePrefsArgs Parse(string[]? args)
    {
        if (args is null) return new GesturePrefsArgs(false, null, false);

        int index = Array.FindIndex(args, static a => string.Equals(a, Flag, StringComparison.OrdinalIgnoreCase));
        bool dry = false;
        for (int i = 0; i < args.Length; i++)
        {
            if (string.Equals(args[i], DryFlag, StringComparison.OrdinalIgnoreCase)) dry = true;
        }
        if (index < 0) return new GesturePrefsArgs(false, null, dry);

        string? source = null;
        for (int j = index + 1; j < args.Length; j++)
        {
            if (args[j].StartsWith("--", StringComparison.Ordinal)) continue;
            source = args[j];
            break;
        }
        return new GesturePrefsArgs(true, source, dry);
    }

    /// <summary>Executes one import run against the supplied environment.</summary>
    public static GesturePrefsCliResult Run(string[]? args, GesturePrefsCliEnvironment environment)
    {
        ArgumentNullException.ThrowIfNull(environment);

        var report = new StringBuilder();
        report.AppendLine(HeaderLine);
        report.AppendLine($"时间：{environment.TimestampText}");
        report.AppendLine($"数据目录：{environment.DataDirectory}");
        report.AppendLine();

        try
        {
            GesturePrefsArgs parsed = Parse(args);
            if (!parsed.Present || string.IsNullOrWhiteSpace(parsed.Source))
            {
                report.AppendLine(UsageLine);
                return Finish(report, ExitUsageOrFile);
            }

            string source = parsed.Source;
            bool isFile = environment.Io.FileExists(source);
            bool isDirectory = environment.Io.DirectoryExists(source);
            if (!isFile && !isDirectory)
            {
                report.AppendLine($"路径不存在：{source}");
                return Finish(report, ExitUsageOrFile);
            }

            ResolvedPrefs? resolved = Resolve(source, isDirectory, environment.Io, out string? archiveNotice);
            if (resolved is null)
            {
                report.AppendLine(NoPrefsLine);
                return Finish(report, ExitUsageOrFile);
            }
            if (archiveNotice is not null) report.AppendLine(archiveNotice);

            report.AppendLine($"来源：{resolved.Label}（{resolved.Length} 字节）");
            GesturePrefsSnapshot? prefs = GesturePrefsCompat.Read(resolved.Text);
            if (prefs is null)
            {
                report.AppendLine(UnreadableLine);
                return Finish(report, ExitUsageOrFile);
            }
            report.AppendLine($"认出 {prefs.Count} 项");
            report.AppendLine();

            (GestureAppearanceSettings updated, IReadOnlyList<string> changes) =
                GesturePrefsCompat.Apply(prefs, environment.CurrentSettings);

            report.AppendLine("== 改动 ==");
            if (changes.Count == 0)
            {
                report.AppendLine(NoChangesLine);
            }
            else
            {
                foreach (string line in changes) report.AppendLine("  " + line);
            }

            if (parsed.Dry)
            {
                report.AppendLine();
                report.AppendLine(DryLine);
                return Finish(report, ExitOk);
            }

            bool saved = changes.Count == 0
                || (environment.SaveSettings is not null && environment.SaveSettings(updated));
            report.AppendLine();
            report.AppendLine(saved ? SavedLine : SaveFailedLine);
            return Finish(report, saved ? ExitOk : ExitFailure);
        }
        catch (Exception ex)
        {
            report.AppendLine();
            report.AppendLine("异常：" + ex.GetType().Name + ": " + ex.Message);
            return Finish(report, ExitFailure);
        }
    }

    private sealed record ResolvedPrefs(string Label, long Length, string Text);

    private static ResolvedPrefs? Resolve(string source, bool isDirectory, IGesturePrefsIo io, out string? archiveNotice)
    {
        archiveNotice = null;
        if (isDirectory)
        {
            string inside = CombinePath(source, PrefsFileName);
            if (!io.FileExists(inside)) return null;
            return new ResolvedPrefs(inside, SafeLength(io, inside), io.ReadAllText(inside));
        }

        byte[] bytes = io.ReadAllBytes(source);
        if (bytes.Length < 4) return null;

        if (bytes[0] == (byte)'P' && bytes[1] == (byte)'K')
        {
            try
            {
                using var stream = new MemoryStream(bytes, writable: false);
                using var archive = new ZipArchive(stream, ZipArchiveMode.Read);
                ZipArchiveEntry? entry = null;
                foreach (ZipArchiveEntry candidate in archive.Entries)
                {
                    if (candidate.Name.Equals(PrefsFileName, StringComparison.OrdinalIgnoreCase))
                    {
                        entry = candidate;
                        break;
                    }
                }
                if (entry is null) return null;

                string text;
                using (Stream entryStream = entry.Open())
                using (var reader = new StreamReader(entryStream, Encoding.UTF8, detectEncodingFromByteOrderMarks: true))
                {
                    text = reader.ReadToEnd();
                }
                archiveNotice = $"压缩包：{FileName(source)} → 解出 {entry.FullName}（{entry.Length} 字节）";
                return new ResolvedPrefs($"{source} → {entry.FullName}", entry.Length, text);
            }
            catch (InvalidDataException)
            {
                return null;
            }
        }

        string name = FileName(source);
        if (name.Equals(PrefsFileName, StringComparison.OrdinalIgnoreCase))
        {
            return new ResolvedPrefs(source, bytes.Length, Decode(bytes));
        }

        // Any other file: look for its sibling preference file first.
        string sibling = CombinePath(DirectoryName(source), PrefsFileName);
        if (io.FileExists(sibling))
        {
            return new ResolvedPrefs(sibling, SafeLength(io, sibling), io.ReadAllText(sibling));
        }
        return null;
    }

    private static string Decode(byte[] bytes)
    {
        using var stream = new MemoryStream(bytes, writable: false);
        using var reader = new StreamReader(stream, Encoding.UTF8, detectEncodingFromByteOrderMarks: true);
        return reader.ReadToEnd();
    }

    private static long SafeLength(IGesturePrefsIo io, string path)
    {
        try
        {
            return io.GetFileLength(path);
        }
        catch (Exception)
        {
            return 0;
        }
    }

    private static GesturePrefsCliResult Finish(StringBuilder report, int exitCode)
        => new(report.ToString(), exitCode);

    private static string FileName(string path)
    {
        int index = path.LastIndexOfAny(new[] { '/', '\\' });
        return index >= 0 ? path[(index + 1)..] : path;
    }

    private static string DirectoryName(string path)
    {
        int index = path.LastIndexOfAny(new[] { '/', '\\' });
        if (index < 0) return string.Empty;
        if (index == 0) return path[..1];
        return path[..index];
    }

    private static string CombinePath(string directory, string name)
    {
        if (directory.Length == 0) return name;
        char last = directory[^1];
        if (last is '/' or '\\') return directory + name;
        char separator = directory.Contains('\\') ? '\\' : '/';
        return directory + separator + name;
    }
}
