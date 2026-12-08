using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Text;
using InputPlus.Core.Settings;

namespace InputPlus.Core.Gestures;

/// <summary>
/// <c>--gesture-prefs &lt;路径&gt; [--dry]</c>：只搬 WGestures 2 的**外观/时序偏好**，
/// 一条手势都不动。
///
/// 为什么要有这个入口：手势表是用户一条条调出来的，重导一次（--gesture-import）
/// 会整表替换，风险和收益不成比例；而"用起来像不像 WG2"这件事，
/// 一半是外观（线宽 / 颜色 / 标签位置 / 收尾节奏）决定的。
/// 用户 2026-12-08 说"两者在使用上存在一些差别" —— 这条入口就是把差别抹平的那一半，
/// 而且**可逆**：报告里逐项写着旧值，照着改回去就行。
///
/// 输入可以是 prefs.json、含 prefs.json 的目录、或者 .wg28bw 备份包。
/// 退出码：0 成功；2 参数/文件问题；3 异常。
/// </summary>
internal static class GesturePrefsCli
{
    private const string Flag = "--gesture-prefs";

    public static int Run(string[] args)
    {
        string outPath = Path.Combine(AppPaths.DataDir, "gesture-prefs.txt");
        var sb = new StringBuilder();
        sb.AppendLine("Input Plus · WGestures 外观/时序偏好导入");
        sb.AppendLine($"时间：{DateTime.Now:yyyy-MM-dd HH:mm:ss}");
        sb.AppendLine($"数据目录：{AppPaths.DataDir}");
        sb.AppendLine();

        string? temp = null;
        try
        {
            string? source = Value(args);
            bool dry = CliFlags.Has(args, "--dry");

            if (string.IsNullOrWhiteSpace(source))
            {
                sb.AppendLine($"缺少参数。用法：--gesture-prefs <prefs.json | 目录 | .wg28bw> [--dry]");
                return Finish(sb, outPath, 2);
            }
            if (!File.Exists(source) && !Directory.Exists(source))
            {
                sb.AppendLine($"路径不存在：{source}");
                return Finish(sb, outPath, 2);
            }

            string? prefsPath = Resolve(source, ref temp, sb);
            if (prefsPath == null)
            {
                sb.AppendLine("这个路径里没有 prefs.json（WG2 的外观设置就在它旁边）。");
                return Finish(sb, outPath, 2);
            }

            sb.AppendLine($"来源：{prefsPath}（{new FileInfo(prefsPath).Length} 字节）");
            var prefs = WGesturesPrefs.ReadFile(prefsPath);
            if (prefs == null)
            {
                sb.AppendLine("认不出任何可导入的项（文件损坏，或者不是 WGestures 2 的 prefs.json）。");
                return Finish(sb, outPath, 2);
            }
            sb.AppendLine($"认出 {prefs.Count} 项");
            sb.AppendLine();

            var settings = SettingsStore.Load();
            var skipped = new List<string>();
            var changes = WGesturesPrefs.Apply(prefs, settings, skipped);

            sb.AppendLine("== 改动 ==");
            if (changes.Count == 0) sb.AppendLine("  与你现在的设置一致，没有改动");
            else foreach (string line in changes) sb.AppendLine("  " + line);

            if (skipped.Count > 0)
            {
                sb.AppendLine();
                sb.AppendLine("== 跳过（只报告，不写入） ==");
                foreach (string line in skipped) sb.AppendLine("  " + line);
            }

            if (dry)
            {
                sb.AppendLine();
                sb.AppendLine("（--dry：只演练，没有写盘）");
                return Finish(sb, outPath, 0);
            }

            bool saved = changes.Count == 0 || SettingsStore.Save(settings);
            sb.AppendLine();
            sb.AppendLine(saved ? "已写盘：settings.json（旧版已轮换成 settings.json.bak）" : "写盘失败（见日志）");
            return Finish(sb, outPath, saved ? 0 : 3);
        }
        catch (Exception ex)
        {
            sb.AppendLine();
            sb.AppendLine("异常：" + ex);
            return Finish(sb, outPath, 3);
        }
        finally
        {
            if (temp != null)
            {
                try { File.Delete(temp); } catch { /* 临时文件删不掉不影响结果 */ }
            }
        }
    }

    /// <summary>把三种输入统一成一个 prefs.json 路径（压缩包解到临时文件）。</summary>
    private static string? Resolve(string source, ref string? temp, StringBuilder sb)
    {
        if (Directory.Exists(source))
        {
            string inside = Path.Combine(source, "prefs.json");
            return File.Exists(inside) ? inside : null;
        }

        using var probe = File.OpenRead(source);
        if (probe.Length < 4) return null;

        Span<byte> magic = stackalloc byte[2];
        probe.ReadExactly(magic);
        probe.Position = 0;

        if (magic[0] == (byte)'P' && magic[1] == (byte)'K')
        {
            using var zip = new ZipArchive(probe, ZipArchiveMode.Read);
            var entry = zip.Entries.FirstOrDefault(e => e.Name.Equals("prefs.json", StringComparison.OrdinalIgnoreCase));
            if (entry == null) return null;

            temp = Path.Combine(Path.GetTempPath(), "ke-prefs-" + Guid.NewGuid().ToString("N") + ".json");
            entry.ExtractToFile(temp, overwrite: true);
            sb.AppendLine($"压缩包：{Path.GetFileName(source)} → 解出 {entry.FullName}（{entry.Length} 字节）");
            return temp;
        }

        /* 直接给了 gestures.json：按同目录找它的兄弟 prefs.json。 */
        string name = Path.GetFileName(source);
        if (!name.Equals("prefs.json", StringComparison.OrdinalIgnoreCase))
        {
            string sibling = Path.Combine(Path.GetDirectoryName(Path.GetFullPath(source)) ?? "", "prefs.json");
            if (File.Exists(sibling)) return sibling;
            if (!name.Equals("gestures.json", StringComparison.OrdinalIgnoreCase)) return null;
            return null;
        }
        return source;
    }

    private static string? Value(string[] args)
    {
        int i = Array.FindIndex(args, a => a.Equals(Flag, StringComparison.OrdinalIgnoreCase));
        if (i < 0) return null;
        for (int j = i + 1; j < args.Length; j++)
        {
            if (args[j].StartsWith("--", StringComparison.Ordinal)) continue;
            return args[j];
        }
        return null;
    }

    private static int Finish(StringBuilder sb, string outPath, int code)
    {
        string text = sb.ToString();
        try { File.WriteAllText(outPath, text, new UTF8Encoding(false)); } catch { /* 写不出报告也不影响退出码 */ }
        Console.WriteLine(text);
        return code;
    }
}
