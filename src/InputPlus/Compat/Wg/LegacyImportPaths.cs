using System;
using System.IO;
using System.Linq;

namespace InputPlus.Compat.Wg;

/// <summary>
/// 旧版手势配置的自动探测路径（兼容层，仅此一处知道旧目录名）。
/// 首次启动且尚无手势时读取一次；保留两个版本周期后移除。
/// </summary>
public static class LegacyImportPaths
{
    /// <summary>旧版在 %APPDATA% 下的目录名。</summary>
    public const string LegacyRootFolder = "WGestures2";

    /// <summary>
    /// 找到可直接导入的 gestures.json；找不到返回 null。
    /// 目录下按版本名倒序取最新一个子目录，与历史导入顺序一致。
    /// </summary>
    public static string? AutoImportGestureFile()
    {
        string root = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
            LegacyRootFolder);
        if (!Directory.Exists(root)) return null;

        string? dir = Directory.GetDirectories(root)
            .OrderByDescending(d => d, StringComparer.OrdinalIgnoreCase)
            .FirstOrDefault();
        if (dir == null) return null;

        string file = Path.Combine(dir, "gestures.json");
        return File.Exists(file) ? file : null;
    }

    /// <summary>与找到的 gestures.json 同目录的外观/时序偏好文件。</summary>
    public static string PrefsFileFor(string gestureFile) =>
        Path.Combine(Path.GetDirectoryName(gestureFile) ?? "", "prefs.json");

    /// <summary>旧版默认配置里「打开设置」那条手势的名称。</summary>
    private const string LegacySettingsGestureName = "WG 设置";

    /// <summary>
    /// 旧版导入的「打开设置」占位条目：每次启动顺手清掉，避免与新设置入口抢同一触发方式。
    /// </summary>
    public static bool IsLegacySettingsGesture(bool legacyImported, string? name, string? action) =>
        legacyImported &&
        (string.Equals(name, LegacySettingsGestureName, StringComparison.Ordinal) ||
         string.Equals(action, "openSettings", StringComparison.Ordinal));
}
