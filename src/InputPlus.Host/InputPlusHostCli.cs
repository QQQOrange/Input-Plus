using System.Globalization;
using System.Text;
using System.Text.Json.Nodes;
using InputPlus.Gestures;
using InputPlus.HoldDrag;
using InputPlus.Wheelflow;

namespace InputPlus.Host;

/// <summary>Outcome of one host CLI invocation: report text, exit code and written file path.</summary>
public sealed record HostCliResult(string Report, int ExitCode, string ReportPath);

/// <summary>
/// Host-side shell around the three pure CLI contracts: real JSON settings
/// persistence with <c>.bak</c> rotation, report files in the data directory,
/// and the file-system adapter for preference import.  Hook installation and
/// input injection remain outside; the scroll probe accepts the captured
/// counters from its caller.
/// </summary>
public sealed class InputPlusHostCli
{
    private readonly HostSettingsStore _store;
    private readonly FileSystemPrefsIo _prefsIo = new();
    private readonly string _reportDirectory;
    private readonly Func<DateTime> _clock;

    public InputPlusHostCli(string settingsPath, string? reportDirectory = null, Func<DateTime>? clock = null)
    {
        _store = new HostSettingsStore(settingsPath);
        _reportDirectory = string.IsNullOrWhiteSpace(reportDirectory)
            ? Path.GetDirectoryName(_store.FilePath) ?? "."
            : Path.GetFullPath(reportDirectory);
        _clock = clock ?? (() => DateTime.Now);
    }

    public string SettingsPath => _store.FilePath;

    public string DataDirectory => _reportDirectory;

    public HostCliResult RunGesturePrefs(string[] args)
    {
        JsonObject document = _store.Load();
        GestureAppearanceSettings current = ReadAppearance(document);
        var environment = new GesturePrefsCliEnvironment(
            DataDirectory,
            Stamp(),
            _prefsIo,
            current,
            updated =>
            {
                WriteAppearance(document, updated);
                _store.Save(document);
                return true;
            });
        GesturePrefsCliResult result = GesturePrefsCliContract.Run(args, environment);
        return PersistReport(result.Report, GesturePrefsCliContract.ReportFileName, result.ExitCode);
    }

    public HostCliResult RunHoldDragConfig()
    {
        JsonObject document = _store.Load();
        Dictionary<string, string> wire = HostSettingsStore.ReadWireStrings(document);
        DragTuning tuning = DragOptionsWire.FromWire(wire, DragTuning.Default);
        string json = HostSettingsStore.ReadString(document, "HoldDragJson") ?? string.Empty;
        var config = new HoldDragCliConfig(
            DataDirectory,
            HoldDragEnabled: HostSettingsStore.ReadBool(document, "HoldDragEnabled", true),
            HoldDragJson: json,
            TriggerKey: HostSettingsStore.ReadString(document, "HoldDragTriggerKey") ?? "xbutton1",
            TriggerDisplayName: HostSettingsStore.ReadString(document, "HoldDragTriggerDisplayName") ?? "鼠标侧键1",
            TriggerHoldMs: HostSettingsStore.ReadInt(document, "HoldDragTriggerHoldMs", tuning.HoldDelayMs),
            DeviceLabel: HostSettingsStore.ReadString(document, "HoldDragDeviceLabel") ?? "全部显示器",
            SwallowTrigger: HostSettingsStore.ReadBool(document, "HoldDragSwallowTrigger", false),
            ActionLeft: HostSettingsStore.ReadString(document, "HoldDragActionLeft") ?? "none",
            ActionRight: HostSettingsStore.ReadString(document, "HoldDragActionRight") ?? "menu",
            ActionMiddle: HostSettingsStore.ReadString(document, "HoldDragActionMiddle") ?? "none",
            ActionX1: HostSettingsStore.ReadString(document, "HoldDragActionX1") ?? "back",
            ActionX2: HostSettingsStore.ReadString(document, "HoldDragActionX2") ?? "forward",
            DefaultCenterFraction: HostSettingsStore.ReadInt(document, "DefaultCenterFraction", 24),
            AutoSnap: HostSettingsStore.ReadBool(document, "AutoSnap", true),
            SnapThreshold: HostSettingsStore.ReadInt(document, "SnapThreshold", 14),
            Tuning: tuning);
        HoldDragConfigCliResult result = HoldDragConfigCliContract.Build(config);
        return PersistReport(result.Report, HoldDragConfigCliContract.ReportFileName, result.ExitCode);
    }

    public HostCliResult RunScrollProbe(ScrollProbeEnvironment environment)
    {
        ArgumentNullException.ThrowIfNull(environment);
        ScrollProbeCliResult result = ScrollProbeCliContract.Build(environment);
        return PersistReport(result.Report, ScrollProbeCliContract.ReportFileName, result.ExitCode);
    }

    private HostCliResult PersistReport(string report, string fileName, int exitCode)
    {
        Directory.CreateDirectory(_reportDirectory);
        string path = Path.Combine(_reportDirectory, fileName);
        File.WriteAllText(path, report, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
        return new HostCliResult(report, exitCode, path);
    }

    private string Stamp() => _clock().ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture);

    private static GestureAppearanceSettings ReadAppearance(JsonObject document)
    {
        GestureAppearanceSettings defaults = GestureAppearanceSettings.Default;
        return new GestureAppearanceSettings
        {
            PathColorNormal = HostSettingsStore.ReadString(document, GesturePrefsCompat.PathColorNormalKey) ?? defaults.PathColorNormal,
            PathColorRecognized = HostSettingsStore.ReadString(document, GesturePrefsCompat.PathColorRecognizedKey) ?? defaults.PathColorRecognized,
            PathLineWidth = HostSettingsStore.ReadDouble(document, GesturePrefsCompat.PathLineWidthKey, defaults.PathLineWidth),
            ShowPathBorder = HostSettingsStore.ReadDouble(document, GesturePrefsCompat.PathBorderWidthKey, defaults.ShowPathBorder ? 1.0 : 0.0) > 0.0,
            ShowPath = HostSettingsStore.ReadBool(document, GesturePrefsCompat.ShowPathKey, defaults.ShowPath),
            ShowGestureName = HostSettingsStore.ReadBool(document, GesturePrefsCompat.ShowGestureNameKey, defaults.ShowGestureName),
            FadeOutExecuted = HostSettingsStore.ReadBool(document, GesturePrefsCompat.FadeOutExecutedKey, defaults.FadeOutExecuted),
            ShowStartTimeoutIndicator = HostSettingsStore.ReadBool(document, GesturePrefsCompat.ShowStartDragTimeoutIndicatorKey, defaults.ShowStartTimeoutIndicator),
            StartDragTimeoutMs = HostSettingsStore.ReadInt(document, GesturePrefsCompat.StartDragTimeoutKey, defaults.StartDragTimeoutMs),
            MinMove = HostSettingsStore.ReadInt(document, GesturePrefsCompat.StrokeMinMoveKey, defaults.MinMove),
            LabelBorderWidth = HostSettingsStore.ReadDouble(document, GesturePrefsCompat.LabelBorderWidthKey, defaults.LabelBorderWidth),
            LabelPosition = HostSettingsStore.ReadDouble(document, GesturePrefsCompat.GestureNamePosKey, defaults.LabelPosition),
            LabelColorNormal = HostSettingsStore.ReadString(document, GesturePrefsCompat.LabelColorNormalKey) ?? defaults.LabelColorNormal,
            LabelColorExecuted = HostSettingsStore.ReadString(document, GesturePrefsCompat.LabelColorExecutedKey) ?? defaults.LabelColorExecuted,
        };
    }

    private static void WriteAppearance(JsonObject document, GestureAppearanceSettings settings)
    {
        document[GesturePrefsCompat.PathColorNormalKey] = settings.PathColorNormal;
        document[GesturePrefsCompat.PathColorRecognizedKey] = settings.PathColorRecognized;
        document[GesturePrefsCompat.PathLineWidthKey] = settings.PathLineWidth;
        double currentBorderWidth = HostSettingsStore.ReadDouble(document, GesturePrefsCompat.PathBorderWidthKey, 1.0);
        bool wasBorderVisible = currentBorderWidth > 0.0;
        if (settings.ShowPathBorder != wasBorderVisible)
        {
            currentBorderWidth = settings.ShowPathBorder ? 1.0 : 0.0;
        }
        document[GesturePrefsCompat.PathBorderWidthKey] = currentBorderWidth;
        document[GesturePrefsCompat.ShowPathKey] = settings.ShowPath;
        document[GesturePrefsCompat.ShowGestureNameKey] = settings.ShowGestureName;
        document[GesturePrefsCompat.FadeOutExecutedKey] = settings.FadeOutExecuted;
        document[GesturePrefsCompat.ShowStartDragTimeoutIndicatorKey] = settings.ShowStartTimeoutIndicator;
        document[GesturePrefsCompat.StartDragTimeoutKey] = settings.StartDragTimeoutMs;
        document[GesturePrefsCompat.StrokeMinMoveKey] = settings.MinMove;
        document[GesturePrefsCompat.LabelBorderWidthKey] = settings.LabelBorderWidth;
        document[GesturePrefsCompat.GestureNamePosKey] = settings.LabelPosition;
        document[GesturePrefsCompat.LabelColorNormalKey] = settings.LabelColorNormal;
        document[GesturePrefsCompat.LabelColorExecutedKey] = settings.LabelColorExecuted;
    }
}
