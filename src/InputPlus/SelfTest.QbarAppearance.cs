using System;
using System.Collections.Generic;
using System.IO;

namespace InputPlus;

/* Qbar 默认外观的源码守卫（v1.9.50 判据）。
 *
 * 默认外观 = 非分层窗口 + TintFill 面板色 + 原生系统亚克力
 * （user32!SetWindowCompositionAttribute 的 Attr=19 / AccentState=4 / AccentFlags=2）
 * + CompositionTarget.BackgroundColor = Colors.Transparent（没有它 WPF 合成底不透明，
 *   亚克力透不上来、浅色面板发暗）
 * + DWM 原生圆角（WindowChrome.EnableRounded）。
 * 且 Show() 前定位只读已存在句柄，不提前建 Qbar 的 HWND（提前建窗会让亚克力在窗口
 * 显示前被应用而失效，显示后底层发黑）。
 *
 * 只读源码文本；发布后的单文件 exe 旁没有源码时按设计 Skip，不算失败。
 */
public static partial class SelfTest
{
    private static void TestQbarDefaultAppearanceGuard()
    {
        string? qbarSrc = ReadRepoSourceForGuard(Path.Combine("src", "InputPlus", "UI", "Windows", "QbarWindow.xaml.cs"));
        if (qbarSrc == null)
        {
            Skip("Qbar 默认外观：仍走 v1.9.1 的原生亚克力路径（Attr=19 / state=4）",
                "找不到/读不到 QbarWindow.xaml.cs（非开发目录运行，按设计跳过）");
        }
        else
        {
            var missing = new List<string>();
            foreach (string token in new[]
                     {
                         "EnableAccent(handle, flag ? 4 : 0, flag ? AccentGradient() : 0u);",
                         "Attribute = 19",
                         "CompositionTarget.BackgroundColor = Colors.Transparent",
                         "WindowChrome.EnableRounded(this)",
                     })
            {
                if (!qbarSrc.Contains(token, StringComparison.Ordinal)) missing.Add(token);
            }

            Check("Qbar 默认外观：仍调用 SetWindowCompositionAttribute(Attr=19, state=4) 且合成底透明（v1.9.1 默认外观同一条路径）",
                missing.Count == 0, string.Join(" / ", missing));

            var drift = new List<string>();
            foreach (string token in new[] { "DwmSetWindowAttribute", "TrySetBackdrop", "ThinAcrylic" })
            {
                if (qbarSrc.Contains(token, StringComparison.Ordinal)) drift.Add(token);
            }

            Check("Qbar 默认外观：没有偏离到 DWMWA_SYSTEMBACKDROP_TYPE / ThinAcrylic 回退分支（v1.9.1 默认外观没有这两条）",
                drift.Count == 0, string.Join(" / ", drift));
        }

        string? placeSrc = ReadRepoSourceForGuard(Path.Combine("src", "InputPlus", "Core", "Windows", "ScreenPlacement.cs"));
        if (placeSrc == null)
        {
            Skip("Qbar 默认外观：Show() 前量目标屏工作区不提前建 Qbar 的 HWND（F08 定位不破坏亚克力）",
                "找不到/读不到 ScreenPlacement.cs（非开发目录运行，按设计跳过）");
        }
        else
        {
            int begin = placeSrc.IndexOf("public static bool TryGetWorkAreaDipFor(", StringComparison.Ordinal);
            int end = begin >= 0 ? placeSrc.IndexOf("internal static (int X, int Y) ComputePoint(", begin, StringComparison.Ordinal) : -1;
            string region = begin >= 0 && end > begin ? placeSrc.Substring(begin, end - begin) : "";
            bool clean = region.Length > 0
                         && !region.Contains("TryResolveWork(window", StringComparison.Ordinal)
                         && !region.Contains("helper.EnsureHandle()", StringComparison.Ordinal);
            Check("Qbar 默认外观：Show() 前量目标屏工作区不提前建 Qbar 的 HWND（F08 定位不破坏亚克力）",
                clean, region.Length == 0
                    ? "找不到 TryGetWorkAreaDipFor 方法体"
                    : "TryGetWorkAreaDipFor 仍经 TryResolveWork/EnsureHandle 提前建窗");
        }
    }

    /// <summary>读仓库里的源文件；找不到 / 读不到都返回 null（调用方按 Skip 处理）。</summary>
    private static string? ReadRepoSourceForGuard(string relativePath)
    {
        string? path = FindRepoFile(relativePath);
        if (path == null) return null;
        try { return File.ReadAllText(path); }
        catch { return null; }
    }
}
