using System;
using System.Collections.Generic;
using System.IO;
using InputPlus.Core.Settings;
using InputPlus.Gestures;

namespace InputPlus.Core.Gestures;

/// <summary>
/// 外部鼠标手势工具的 <c>prefs.json</c>（外观/时序偏好）→ 本软件设置的适配层。
///
/// 解析与"旧值 → 新值"差异计算全部委托 <see cref="GesturePrefsCompat"/>；
/// 这里只负责文件读取与 <see cref="AppSettings"/> 的字段映射。
/// 只读**文件里真的写了的键**：文件里少一个键时对应属性留 null，
/// 落到本软件自己的默认值上，绝不拿默认值去覆盖用户已经调好的设置。
/// </summary>
public static class GesturePrefsTranslator
{
    /// <summary>读一份 prefs.json；文件不在、读不动、不是 JSON → null。</summary>
    public static GesturePrefsSnapshot? ReadFile(string path)
    {
        if (string.IsNullOrWhiteSpace(path) || !File.Exists(path)) return null;
        try
        {
            return GesturePrefsCompat.Read(File.ReadAllText(path));
        }
        catch (Exception ex)
        {
            CoreLog.Swallow(ex, "读 WGestures 偏好");
            return null;
        }
    }

    /// <summary>把当前设置里与外观/时序有关的字段取成兼容层的中立快照。</summary>
    internal static GestureAppearanceSettings ToAppearance(AppSettings settings)
    {
        var go = settings.GestureOptions ?? new GestureOptions();
        var label = settings.GestureLabel ?? new InputPlus.Core.Settings.GestureLabelStyle();
        return new GestureAppearanceSettings
        {
            PathColorNormal = go.PathColorNormal,
            PathColorRecognized = go.PathColorRecognized,
            PathLineWidth = go.PathLineWidth,
            ShowPathBorder = go.ShowPathBorder,
            ShowPath = go.ShowPath,
            ShowGestureName = go.ShowGestureName,
            FadeOutExecuted = go.FadeOutExecuted,
            ShowStartTimeoutIndicator = go.ShowStartTimeoutIndicator,
            StartDragTimeoutMs = go.StartDragTimeoutMs,
            MinMove = go.MinMove,
            LabelBorderWidth = label.BorderWidth,
            LabelPosition = label.Position,
            LabelColorNormal = label.ColorNormal,
            LabelColorExecuted = label.ColorExecuted,
        };
    }

    /// <summary>把兼容层算好的值写回设置对象（只表示最终值，差异已由调用方报告）。</summary>
    internal static void WriteBack(GestureAppearanceSettings updated, AppSettings settings)
    {
        var go = settings.GestureOptions ??= new GestureOptions();
        var label = settings.GestureLabel ??= new InputPlus.Core.Settings.GestureLabelStyle();

        go.PathColorNormal = updated.PathColorNormal;
        go.PathColorRecognized = updated.PathColorRecognized;
        go.PathLineWidth = updated.PathLineWidth;
        go.ShowPathBorder = updated.ShowPathBorder;
        go.ShowPath = updated.ShowPath;
        go.ShowGestureName = updated.ShowGestureName;
        go.FadeOutExecuted = updated.FadeOutExecuted;
        go.ShowStartTimeoutIndicator = updated.ShowStartTimeoutIndicator;
        go.StartDragTimeoutMs = updated.StartDragTimeoutMs;
        go.MinMove = updated.MinMove;

        label.BorderWidth = updated.LabelBorderWidth;
        label.Position = updated.LabelPosition;
        label.ColorNormal = updated.LabelColorNormal;
        label.ColorExecuted = updated.LabelColorExecuted;
    }

    /// <summary>
    /// 把 prefs 落到设置上，返回"改了什么"的人话清单（一行一项，可直接打到导入报告里）。
    /// 每一项都只在 prefs 里**有值**且与当前不同才动，打印的是"旧值 → 新值"。
    /// </summary>
    public static List<string> Apply(GesturePrefsSnapshot? prefs, AppSettings settings, List<string>? skipped = null)
    {
        var lines = new List<string>();
        if (prefs == null || settings == null) return lines;

        GestureAppearanceSettings current = ToAppearance(settings);
        (GestureAppearanceSettings updated, IReadOnlyList<string> changes) =
            GesturePrefsCompat.Apply(prefs, current, skipped);
        WriteBack(updated, settings);

        foreach (string line in changes) lines.Add(line);
        return lines;
    }
}
