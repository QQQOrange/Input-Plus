using System;
using System.IO;
using InputPlus.Core.Health;
using InputPlus.Core.Security;

namespace InputPlus;

/// <summary>
/// 自检：崩溃现场必须**可读**（v1.9.45）。
///
/// ── 缺陷 ────────────────────────────────────────────────────────────
/// <c>CrashGuard.SaveContext</c> 先把加密日志解出明文、截出末尾 200 行，注释写的
/// 正是"否则快照里会是一堆 CLP2:…（对排查毫无用处）"，然后它用
/// <c>SecureFile.WriteAllText</c> 落盘 —— **那个函数内部又加密了一次**。
/// 于是每次崩溃留下的都是一行密文：用户贴过来谁也读不出，程序自己也没有解密入口。
/// 2026-12-14 现场：数据目录里 5 份 <c>crash-context-*.log</c> 全是一行 <c>CLP2:</c>。
///
/// 修法：快照改明文原子写（<c>WritePlainAtomic</c>），另加 <c>SaveFatal</c> 给
/// <c>AppDomain.UnhandledException</c> 用（同步、明文、不依赖日志落盘），
/// 并提供 <c>--crash-report</c> 把新旧两种格式都解出来。
///
/// ── 这里测得到什么 ─────────────────────────────────────────────────
/// 全部走真实入口：<c>SaveContext</c> / <c>SaveFatal</c> / <c>BuildReport</c>，
/// 断言的是**落盘后的字节**（不是内存里的字符串）—— 因为这条缺陷正是
/// "内存里对、落盘时被加密"。
/// </summary>
public static partial class SelfTest
{
    private static void TestCrashSnapshots()
    {
        Section("崩溃现场：快照必须可读");

        string dir = Path.Combine(Path.GetTempPath(), "ip-crash-" + Guid.NewGuid().ToString("N"));
        try
        {
            Directory.CreateDirectory(dir);

            /* ── ① 上下文快照是明文 ─────────────────────────────────── */
            string log = Path.Combine(dir, "app.log");
            for (int i = 1; i <= 30; i++) SecureFile.AppendLine(log, $"L{i:00} 这一行是日志内容");

            string? snap = CrashGuard.SaveContext(dir, log, tailLines: 5, keep: 5);
            string raw = snap != null && File.Exists(snap) ? File.ReadAllText(snap) : "";
            Check("崩溃现场：上下文快照落盘是明文（不是一行 CLP2 密文）",
                raw.Length > 0 && !raw.TrimStart().StartsWith("CLP2:", StringComparison.Ordinal)
                && raw.Contains("L30", StringComparison.Ordinal),
                snap == null ? "SaveContext 返回 null" : $"前 24 字符：{raw.Substring(0, Math.Min(24, raw.Length))}");

            /* ── ② 只截末尾 N 行 ────────────────────────────────────── */
            Check("崩溃现场：上下文快照只保留末尾 tailLines 行",
                raw.Contains("L30", StringComparison.Ordinal)
                && !raw.Contains("L01 ", StringComparison.Ordinal),
                raw.Contains("L01 ", StringComparison.Ordinal) ? "首行也被写进去了" : "只看到末段");

            /* ── ③ 超过 keep 份删最旧 ──────────────────────────────── */
            string oldest = Path.Combine(dir, "crash-context-20000101-000000.log");
            File.WriteAllText(oldest, "很老的一份");
            for (int i = 0; i < 4; i++)
            {
                string f = Path.Combine(dir, $"crash-context-2000010{i + 2}-000000.log");
                File.WriteAllText(f, "旧的一份");
                File.SetLastWriteTime(f, new DateTime(2000, 1, i + 2));
            }
            File.SetLastWriteTime(oldest, new DateTime(2000, 1, 1));

            FileInfo[] before = CrashGuard.ListSnapshots(dir);
            CrashGuard.SaveContext(dir, log, tailLines: 5, keep: 5);
            FileInfo[] after = CrashGuard.ListSnapshots(dir);
            Check("崩溃现场：快照超过 keep 份时删最旧的那份",
                after.Length <= 5 && !File.Exists(oldest),
                $"前 {before.Length} 份 → 后 {after.Length} 份，最旧还在={File.Exists(oldest)}");

            /* ── ④ 致命异常：明文、含类型与消息 ────────────────────── */
            string? fatal = CrashGuard.SaveFatal(dir,
                new InvalidOperationException("自检：故意抛的"), "自检来源", keep: 5);
            string fatalText = fatal != null && File.Exists(fatal) ? File.ReadAllText(fatal) : "";
            Check("崩溃现场：致命异常明文含异常类型与消息",
                fatalText.Contains("InvalidOperationException", StringComparison.Ordinal)
                && fatalText.Contains("自检：故意抛的", StringComparison.Ordinal)
                && fatalText.Contains("--- 异常 ---", StringComparison.Ordinal),
                fatal == null ? "SaveFatal 返回 null" : $"长度 {fatalText.Length}");

            /* ── ⑤ 致命异常同样限份数 ──────────────────────────────── */
            for (int i = 0; i < 6; i++)
            {
                string f = Path.Combine(dir, $"crash-fatal-2000010{i + 1}-000000.txt");
                File.WriteAllText(f, "更老的一份");
                File.SetLastWriteTime(f, new DateTime(2000, 1, i + 1));
            }
            CrashGuard.SaveFatal(dir, new Exception("再抛一次"), "自检来源", keep: 5);
            int fatalCount = 0;
            foreach (FileInfo f in CrashGuard.ListSnapshots(dir))
                if (f.Name.StartsWith("crash-fatal-", StringComparison.Ordinal)) fatalCount++;
            Check("崩溃现场：致命异常也按 keep 收口（不会越积越多）",
                fatalCount <= 5, $"当前 {fatalCount} 份");

            /* ── ⑥ 列表：两类都认、按修改时间倒序 ──────────────────── */
            FileInfo[] all = CrashGuard.ListSnapshots(dir);
            bool ordered = true;
            for (int i = 1; i < all.Length; i++)
                if (all[i - 1].LastWriteTime < all[i].LastWriteTime) ordered = false;
            int kinds = 0;
            foreach (FileInfo f in all)
            {
                if (f.Name.StartsWith("crash-context-", StringComparison.Ordinal)) kinds |= 1;
                if (f.Name.StartsWith("crash-fatal-", StringComparison.Ordinal)) kinds |= 2;
            }
            Check("崩溃现场：列表同时包含上下文与致命两类，且按时间倒序",
                ordered && kinds == 3, $"共 {all.Length} 份，类型位={kinds}，有序={ordered}");

            /* ── ⑦ 旧的加密快照仍能被报告解出来 ────────────────────── */
            string legacy = Path.Combine(dir, "crash-context-20261214-000001.log");
            SecureFile.WriteAllText(legacy, "=== 旧版密文快照 ===\nL99 旧密文里的内容\n");
            File.SetLastWriteTime(legacy, new DateTime(2026, 12, 14, 0, 0, 1));

            (string report, int shownAll) = CrashReportCli.BuildReport(dir, all: true, DateTime.Now);
            int nowCount = CrashGuard.ListSnapshots(dir).Length;
            Check("崩溃现场：报告能解出旧版加密快照（且不再带 CLP2: 前缀）",
                report.Contains("L99 旧密文里的内容", StringComparison.Ordinal)
                && !report.Contains("CLP2:", StringComparison.Ordinal)
                && shownAll == nowCount,
                $"shown={shownAll} / 当前 {nowCount} 份（造旧密文前 {all.Length} 份）");

            /* ── ⑧ 默认只输出最近一份 ──────────────────────────────── */
            (string report1, int shown1) = CrashReportCli.BuildReport(dir, all: false, DateTime.Now);
            Check("崩溃现场：--crash-report 默认只给最近一份（--all 才全给）",
                shown1 == 1 && report1.Contains("快照数量:", StringComparison.Ordinal),
                $"shown={shown1}");
        }
        finally
        {
            try { Directory.Delete(dir, recursive: true); } catch { /* 预期内：杀毒/索引仍握着文件 */ }
        }
    }
}
