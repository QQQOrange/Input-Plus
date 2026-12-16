using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Text;
using InputPlus.Core.Settings;

namespace InputPlus.Core.Gestures;

/// <summary>
/// 手势表整表替换（--gesture-import &lt;文件&gt; [--keep]）。
///
/// 回答的问题："我不想一条条手点，能不能把 WGestures 2 那套手势原样搬过来？"
/// 输入可以是 .wg28bw（WGestures 2 的备份包，本质是 zip，里面装着 gestures.json），
/// 也可以直接是解出来的 gestures.json。
///
/// 默认**先清空再导入**：用户要的是"换成 WG2 那一套"，不是"在旧表上再叠一套"——
/// 叠上去只会让两条同形手势互相抢，正是识别不稳的一大来源。
/// 加 --keep 才退回追加模式（按签名去重）。
///
/// 输出：控制台（如果能挂上）、数据目录 logs\gesture-import.txt。
/// 退出码：0 成功；1 导入 0 条；2 参数/文件有问题；3 异常。
/// </summary>
internal static class GestureImport
{
    private const string Flag = "--gesture-import";

    public static int Run(string[] args)
    {
        string outPath = Path.Combine(AppPaths.DataDir, "gesture-import.txt");
        var sb = new StringBuilder();
        sb.AppendLine("Input Plus · 手势表导入");
        sb.AppendLine($"时间：{DateTime.Now:yyyy-MM-dd HH:mm:ss}");
        sb.AppendLine($"数据目录：{AppPaths.DataDir}");
        sb.AppendLine();

        string? temp = null;
        string? tempPrefs = null;
        try
        {
            string? source = Value(args);
            bool keep = CliFlags.Has(args, "--keep");

            if (string.IsNullOrWhiteSpace(source))
            {
                sb.AppendLine($"缺少参数。用法：--gesture-import <gestures.json 或 .wg28bw> [--keep]");
                return Finish(sb, outPath, 2);
            }
            if (!File.Exists(source))
            {
                sb.AppendLine($"文件不存在：{source}");
                return Finish(sb, outPath, 2);
            }

            sb.AppendLine($"来源：{source}（{new FileInfo(source).Length} 字节）");
            string json = Unwrap(source, ref temp, sb);

            var settings = SettingsStore.Load();
            settings.Gestures ??= new List<MouseGesture>();
            int before = settings.Gestures.Count;
            sb.AppendLine($"替换前：{before} 条手势");
            if (!keep)
            {
                settings.Gestures.Clear();
                sb.AppendLine("已清空原有手势（--keep 可改成追加）");
            }

            var (imported, skipped) = GesturePackTranslator.ImportFile(json, settings);
            sb.AppendLine($"导入：{imported} 条；跳过：{skipped} 条（翻译不了的动作，或分组的成员一个都还原不出来）");

            /* ★ v1.7.115：外观/时序偏好也要搬。
             *
             * 以前只搬 gestures.json —— 手势是同一套，用起来却"看着不像"：
             * WG2 那边是 1.73 的细线、0.17 的标签位置、半透明青、执行后 250ms 淡出；
             * 我们这边是 2.0、0.25、不透明橙红、执行后瞬消。
             * 用户 2026-12-08 说"使用上存在一些差别"，这是最直接的一处。
             *
             * 只在**文件里真的写了**的项上动手，并在报告里逐项留痕（旧值 → 新值）。 */
            string? prefsPath = PrefsPath(source, ref tempPrefs, sb);
            var prefs = prefsPath == null ? null : GesturePrefsTranslator.ReadFile(prefsPath);
            if (prefs != null)
            {
                var skippedPrefs = new List<string>();
                var changes = GesturePrefsTranslator.Apply(prefs, settings, skippedPrefs);
                sb.AppendLine();
                sb.AppendLine($"== 外观/时序偏好（prefs.json，认出 {prefs.Count} 项） ==");
                if (changes.Count == 0)
                    sb.AppendLine("  与你现在的设置一致，没有改动");
                else
                    foreach (string line in changes) sb.AppendLine("  " + line);
                foreach (string line in skippedPrefs) sb.AppendLine("  跳过：" + line);
            }
            else
            {
                sb.AppendLine();
                sb.AppendLine("== 外观/时序偏好 ==");
                sb.AppendLine(prefsPath == null
                    ? "  来源里没有 prefs.json，外观保持当前设置"
                    : "  prefs.json 读不出可识别的项，外观保持当前设置");
            }

            /* 顺手清掉"不按键 + 滚轮"这种永远触发不了的条目：
             * 老导入器把 WG2 的「贴边 + 滚轮」写成了这种形态（Button 空、Kind=wheel），
             * 界面上只看到一排永远不响的音量/亮度条目。现在它们会被正确导入成
             * 贴边滚轮（edgewheel），这些死条目留着只会占位置。 */
            int deadWheel = settings.Gestures.RemoveAll(g => g.Kind == "wheel" && string.IsNullOrWhiteSpace(g.Button));
            if (deadWheel > 0) sb.AppendLine($"清掉 {deadWheel} 条永远触发不了的「不按键 + 滚轮」旧条目");

            sb.AppendLine($"替换后：{settings.Gestures.Count} 条手势");

            /* 导入当场就把重复项收掉，别只提示"启动时会保留第一条"。
             *
             * 以前这里只是打印一行警告、导入当场不删（旧注释原话），于是在"导入后、
             * 重启前"这段时间重复项并存，用户画那条手势永远只命中列表靠前的那条 ——
             * 现场就是右键 ↓ 一簇四条（粘贴 / 粘贴并 Enter / 系统设置 / 刷新）只有一条能响。
             *
             * 判据与启动时完全同一套（同签名 + 形状 ≤2%，见 GestureIdentity.SameShape）。
             * 排序按 UseCount：导入来的条目次数都是 0，所以实际等于"留排在前面的"，
             * 与旧行为一致；真正起作用的是下面那次保存 —— 它会把上一代（导入前）的
             * 主文件轮换成 settings.json.bak，用户后悔时还找得回来。 */
            var beforeMerge = settings.Gestures
                .Select(g => (g.Id, Name: g.Title()))
                .ToList();

            /* ★ 2026-12-04（BUG-03）：合并**之前**先留一份带时间戳的手势快照。
             * `.bak` 只保一代（导入路径后面立刻 Save 一次，用户随后任何一次界面改动
             * 就把它冲掉了），所以这条路径同样需要独立于 .bak 轮换的撤销入口。
             * 必须在 Merge 之前取 —— RemoveDuplicates 是就地 Clear + AddRange。 */
            var snapshotSource = new List<MouseGesture>(settings.Gestures);
            int merged = GestureDedupe.Merge(settings, "导入手势表", oncePerSnapshot: false);
            if (merged > 0)
            {
                string snap = SettingsStore.WriteGestureSnapshot(snapshotSource);
                sb.AppendLine();
                if (snap.Length > 0)
                    sb.AppendLine($"合并前的整份手势表已另存：{Path.GetFileName(snap)}（不参与 .bak 轮换，可原样恢复）");

                var keptIds = settings.Gestures
                    .Select(g => g.Id)
                    .ToHashSet(StringComparer.OrdinalIgnoreCase);
                sb.AppendLine();
                sb.AppendLine($"合并重复手势：{merged} 条（同签名 + 形状 ≤2%，保留使用次数最多的那条）");
                foreach (var (id, name) in beforeMerge.Where(x => !keptIds.Contains(x.Id)))
                    sb.AppendLine($"  合并掉：{name}（明细见 logs\\app.log 的「[手势] 去重：删…留…」）");
            }
            else
            {
                sb.AppendLine("没有重复手势需要合并");
            }

            sb.AppendLine();
            sb.AppendLine("== 导入结果 ==");
            /* 作用域列要把分组印成**分组名**（v1.7.126）：分组名存在目标清单里，
             * 光凭 `group:<guid>` 拿不到，所以这里把一份目标清单递进去。
             * 递不进去的话这一列会退化成「分组」，等于告诉用户"有一条分组手势"
             * 却不说清是哪一组 —— 而用户手上往往有好几个组。 */
            var scopeTargets = settings.GestureOptions?.Targets2();
            foreach (var g in settings.Gestures)
            {
                string where = GestureIdentity.ScopeText(g.AppPath, scopeTargets);
                string trigger = g.Kind switch
                {
                    "stroke" => $"笔画 {g.Button}{(string.IsNullOrEmpty(g.Chord) ? "" : "+" + g.Chord)} {g.Pattern}",
                    "corner" => $"角落 {g.Corner}",
                    "hotcorner" => $"热角 {g.Corner}",
                    "wheel" => $"滚轮 {g.Wheel}",
                    "edgewheel" => $"贴边滚轮 {g.Edge}/{g.Wheel}",
                    /* 零笔画触发：位置约束与第二颗键各写各的，别让报告里只剩一个 "tap"。 */
                    "tap" => $"按键 {g.Button}"
                             + (string.IsNullOrEmpty(g.Chord) ? "" : "+" + g.Chord)
                             + (g.Corner != 0 ? $" @角{g.Corner}" : g.Edge != 0 ? $" @边{g.Edge}" : ""),
                    _ => g.Kind
                };
                sb.AppendLine($"  {g.Name}　[{where}]　{trigger}　→ {g.Action}");
            }

            /* 导入器已经不再写老动作了（见 GesturePackTranslator），这里再兜一次底：
             * 保证落盘的每一条都是界面上选得出来的正式动作，不会留下"旧功能"。 */
            int migrated = InputPlus.Core.Actions.LegacyActionMigration.Apply(settings);
            if (migrated > 0)
            {
                sb.AppendLine();
                sb.AppendLine($"老动作已换成正式动作：{migrated} 处（参数不变）");
            }

            bool saved = SettingsStore.Save(settings);
            sb.AppendLine();
            sb.AppendLine(saved ? "已写盘：settings.json" : "写盘失败（见日志）");
            return Finish(sb, outPath, imported > 0 ? 0 : 1);
        }
        catch (Exception ex)
        {
            sb.AppendLine();
            sb.AppendLine("导入异常：" + ex);
            return Finish(sb, outPath, 3);
        }
        finally
        {
            if (temp != null)
            {
                try { File.Delete(temp); } catch { /* 临时文件删不掉不影响结果 */ }
            }
            if (tempPrefs != null)
            {
                try { File.Delete(tempPrefs); } catch { /* 同上 */ }
            }
        }
    }

    /// <summary>取开关后面的那个参数（跳过其他以 -- 开头的开关）。</summary>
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

    /// <summary>
    /// 找一个能和 <paramref name="source"/> 配套的 prefs.json：压缩包（.wg28bw）里解出来，
    /// 或者 gestures.json 的同目录。找不到返回 null —— 调用方据此说"外观保持当前设置"。
    /// </summary>
    private static string? PrefsPath(string source, ref string? temp, StringBuilder sb)
    {
        try
        {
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
                sb.AppendLine($"压缩包：prefs.json（{entry.Length} 字节）");
                return temp;
            }

            string dir = Path.GetDirectoryName(Path.GetFullPath(source)) ?? "";
            string sibling = Path.Combine(dir, "prefs.json");
            return File.Exists(sibling) ? sibling : null;
        }
        catch (Exception ex)
        {
            /* 外观是"锦上添花"：读不出来也不该让整次导入手势失败。 */
            sb.AppendLine("prefs.json 读取失败（外观保持当前设置）：" + ex.Message);
            return null;
        }
    }

    /// <summary>
    /// WGestures 2 的备份是 zip（.wg28bw）。把里面的 gestures.json 解到临时文件，
    /// 再交给导入器 —— 这样用户直接给备份包就行，不用自己去解压。
    /// </summary>
    private static string Unwrap(string path, ref string? temp, StringBuilder sb)
    {
        using var probe = File.OpenRead(path);
        if (probe.Length < 4) return path;

        Span<byte> magic = stackalloc byte[2];
        probe.ReadExactly(magic);
        probe.Position = 0;
        if (magic[0] != (byte)'P' || magic[1] != (byte)'K') return path;   // 不是 zip，按 json 处理

        using var zip = new ZipArchive(probe, ZipArchiveMode.Read);
        var entry = zip.Entries
            .FirstOrDefault(e => e.Name.Equals("gestures.json", StringComparison.OrdinalIgnoreCase))
            ?? zip.Entries.FirstOrDefault(e => e.Name.EndsWith(".json", StringComparison.OrdinalIgnoreCase)
                                               && e.Length < 8 * 1024 * 1024);
        if (entry == null)
        {
            sb.AppendLine("压缩包里没有 gestures.json");
            throw new InvalidDataException("压缩包里没有 gestures.json");
        }

        temp = Path.Combine(Path.GetTempPath(), "ke-import-" + Guid.NewGuid().ToString("N") + ".json");
        entry.ExtractToFile(temp, overwrite: true);
        sb.AppendLine($"压缩包：{Path.GetFileName(path)} → 解出 {entry.FullName}（{entry.Length} 字节）");
        return temp;
    }

    private static int Finish(StringBuilder sb, string outPath, int code)
    {
        string text = sb.ToString();
        try { File.WriteAllText(outPath, text, new UTF8Encoding(false)); } catch { /* 写不出报告也不影响退出码 */ }
        Console.WriteLine(text);
        return code;
    }
}
