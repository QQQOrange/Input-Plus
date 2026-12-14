using InputPlus.Core.Security;
using System;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading;

namespace InputPlus.Core.Health;

/// <summary>
/// 上次是不是"正常退出"的标记。
///
/// ## 为什么需要
///
/// 用户遇到"软件好像坏了"时，最有用的第一个问题是：
/// **上次有没有正常退出？** 崩溃、被任务管理器结束、断电，
/// 都会留下没写完的队列文件或半截日志，而用户自己并不知道。
///
/// 做法很土但可靠：启动时**先读后写**一个标记文件，正常退出时删掉它。
///   · 启动时标记已存在 → 上次没走正常退出 → 记日志 + 界面上提示一次；
///   · 正常退出 → 删除标记，下次启动自然就"干净"。
///
/// 标记文件很小（一行时间戳），即使盘满也不会写坏什么；
/// 所有 IO 都吞异常 —— 它只是"提示"，绝不该成为新的崩溃点。
/// </summary>
public static class CrashGuard
{
    /// <summary>标记文件名（放在数据目录里）。</summary>
    public const string FlagName = "running.flag";

    /// <summary>标记文件的完整路径。</summary>
    public static string FlagPath(string dataDir) => Path.Combine(dataDir, FlagName);

    /// <summary>
    /// 启动时调用：返回**上一次**是否异常退出，然后写下本次的标记。
    /// </summary>
    /// <param name="dataDir">数据目录（自检里可以传临时目录）。</param>
    /// <param name="startedAt">本次启动时间，便于事后对照日志。</param>
    public static bool MarkRunning(string dataDir, DateTime? startedAt = null)
    {
        string path = FlagPath(dataDir);
        bool unclean = false;

        try
        {
            if (File.Exists(path))
            {
                unclean = true;

                /* 把上次留下的时间戳读出来写进本次的日志，
                 * 这样"上次到底什么时候挂的"能直接对上。 */
                string prev;
                try { prev = SecureFile.ReadAllText(path).Trim(); }
                catch { prev = ""; }

                if (!string.IsNullOrEmpty(prev))
                    CoreLog.Warn($"上次没有正常退出（标记时间 {prev}），本次启动为 {Now(startedAt)}");
                else
                    CoreLog.Warn("上次没有正常退出（标记文件在，但内容读不出来）");
            }
        }
        catch (Exception ex)
        {
            CoreLog.Swallow(ex, "检查异常退出标记");
        }

        try
        {
            Directory.CreateDirectory(dataDir);
            SecureFile.WriteAllText(path, Now(startedAt));
        }
        catch (Exception ex)
        {
            // 写不了标记不影响使用，只是下次可能误报"上次异常退出"
            CoreLog.Swallow(ex, "写入异常退出标记");
        }

        return unclean;
    }

    /// <summary>
    /// 上次异常退出时，把日志末尾一段另存成 crash-context 文件。
    ///
    /// 为什么不是"崩溃时写"：崩溃往往发生在写不了文件的时刻（磁盘/权限/栈已坏）。
    /// **下次启动**时日志已经完整落盘了，这时拷一段最靠谱。
    /// 只保留最近 <paramref name="keep"/> 份，避免越积越多。
    /// </summary>
    public static string? SaveContext(string dataDir, string logPath,
        int tailLines = 200, int keep = 5)
    {
        try
        {
            if (!File.Exists(logPath)) return null;

            /* 日志是加密存储的：先解出明文再截取末尾，
             * 否则快照里会是一堆 CLP2:...（对排查毫无用处）。 */
            string[] lines = SecureFile.ReadLog(logPath)
                .Replace("\r\n", "\n").Split('\n');
            var tail = lines.Length <= tailLines ? lines : lines[^tailLines..];

            string path = Path.Combine(dataDir,
                $"crash-context-{DateTime.Now:yyyyMMdd-HHmmss}.log");

            var text = new System.Text.StringBuilder();
            text.AppendLine("=== 上次运行没有正常退出 ===");
            text.AppendLine($"检测时间: {Now(null)}");
            text.AppendLine($"日志文件: {logPath}（共 {lines.Length} 行，下面是最后 {tail.Length} 行）");
            text.AppendLine();
            foreach (string line in tail) text.AppendLine(line);

            /* ★ v1.9.45：快照必须是**明文**。
             *
             * 这里以前用的是 SecureFile.WriteAllText —— 它内部再加密一次，
             * 于是上面那句"日志是加密的，先解出明文再截取"白做了：文件落盘又变回
             * 一行 `CLP2:...`（2026-12-14 现场：数据目录里 5 份 crash-context 全是密文，
             * 谁看都是乱码，包括本程序自己都没有解密入口）。
             *
             * 取舍：快照只留最后 200 行、只存本机、只留最近 5 份；它的**全部用途**
             * 就是给人在出事后读一遍（否则不如不存）。真正的完整日志仍然加密。
             * 不想留明文的人可以删掉 `crash-*.log`，或把 SaveContext 调用点去掉。 */
            WritePlainAtomic(path, text.ToString());

            /* 只留最近几份：崩溃多的时候不能让数据目录被这些文件撑满。 */
            PruneSnapshots(dataDir, keep);

            CoreLog.Warn($"已保存崩溃现场：{Path.GetFileName(path)}");
            return path;
        }
        catch (Exception ex)
        {
            CoreLog.Swallow(ex, "保存崩溃现场");
            return null;
        }
    }

    /// <summary>
    /// 进程真的要死的时候，把异常**明文**写一份（v1.9.45）。
    ///
    /// 为什么与 <see cref="SaveContext"/> 分开：那个是"下次启动时补写"，而真正的
    /// 未处理异常可能来不及让日志落盘（CLR 结束进程、栈已坏、加密写失败）。
    /// 这里只做一件最不容易失败的事：一次明文原子写，内容 = 异常完整 ToString。
    ///
    /// 只在 <c>AppDomain.UnhandledException</c> / WPF <c>DispatcherUnhandledException</c>
    /// 里调；所有异常吞掉 —— 崩溃处理本身绝不能再抛。
    /// </summary>
    public static string? SaveFatal(string dataDir, Exception? ex, string origin, int keep = 5)
    {
        try
        {
            Directory.CreateDirectory(dataDir);
            string path = Path.Combine(dataDir, $"crash-fatal-{DateTime.Now:yyyyMMdd-HHmmss}.txt");

            var text = new System.Text.StringBuilder();
            text.AppendLine("=== 未处理异常（进程即将结束） ===");
            text.AppendLine($"时间: {Now(null)}");
            text.AppendLine($"来源: {origin}");
            text.AppendLine($"版本: {VersionText()}");
            text.AppendLine($"提权: {(SafeElevated() ? "是" : "否")}");
            text.AppendLine($"线程: {Environment.CurrentManagedThreadId}" +
                            $"（{(Thread.CurrentThread.IsBackground ? "后台" : "前台")}）");
            text.AppendLine($"数据目录: {dataDir}");
            text.AppendLine();
            text.AppendLine("--- 异常 ---");
            text.AppendLine(ex?.ToString() ?? "(没有 Exception 对象 —— 可能是非托管崩溃或 Environment.FailFast)");
            text.AppendLine();
            text.AppendLine("--- 环境 ---");
            text.AppendLine($"OS: {Environment.OSVersion}  x64={Environment.Is64BitProcess}");
            text.AppendLine($"工作集: {Environment.WorkingSet / (1024 * 1024)} MB");
            text.AppendLine($"已运行: {UptimeText()}");

            WritePlainAtomic(path, text.ToString());
            PruneSnapshots(dataDir, keep);
            return path;
        }
        catch
        {
            return null;
        }
    }

    /// <summary>数据目录里的崩溃快照（<c>crash-*.log</c> 与 <c>crash-fatal-*.txt</c>），按时间倒序。</summary>
    public static FileInfo[] ListSnapshots(string dataDir)
    {
        try
        {
            var dir = new DirectoryInfo(dataDir);
            if (!dir.Exists) return Array.Empty<FileInfo>();

            return dir.GetFiles("crash-*.log")
                .Concat(dir.GetFiles("crash-fatal-*.txt"))
                .OrderByDescending(f => f.LastWriteTime)
                .ToArray();
        }
        catch
        {
            return Array.Empty<FileInfo>();
        }
    }

    /// <summary>只留最近 <paramref name="keep"/> 份快照（两类一起算）。</summary>
    private static void PruneSnapshots(string dataDir, int keep)
    {
        try
        {
            foreach (var f in ListSnapshots(dataDir).Skip(Math.Max(keep, 1)))
            {
                try { f.Delete(); } catch { /* 预期内：可能正被别的进程读着，下次再删 */ }
            }
        }
        catch
        {
            /* 清理失败不影响"已经写下的那一份" */
        }
    }

    /// <summary>
    /// 明文原子写：先写 <c>.tmp</c> 再改名。
    /// 崩溃现场宁可少一份，也不要留下写了一半的文件（半截堆栈比没有更难判断）。
    /// </summary>
    private static void WritePlainAtomic(string path, string text)
    {
        string tmp = path + ".tmp";
        File.WriteAllText(tmp, text, new System.Text.UTF8Encoding(false));
        try
        {
            File.Move(tmp, path, overwrite: true);
        }
        catch
        {
            try { File.Copy(tmp, path, overwrite: true); File.Delete(tmp); }
            catch { /* 两种都失败：让调用方的 catch 收 */ throw; }
        }
    }

    /// <summary>正常退出时调用：删掉标记。异常一律吞掉。</summary>
    public static void MarkCleanExit(string dataDir)
    {
        try
        {
            string path = FlagPath(dataDir);
            if (File.Exists(path)) File.Delete(path);
        }
        catch (Exception ex)
        {
            CoreLog.Swallow(ex, "清除异常退出标记");
        }
    }

    private static string Now(DateTime? at)
        => (at ?? DateTime.Now).ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture);

    /// <summary>程序集版本（三段式），读不到就 "?" —— 崩溃报告里缺一行，不该再抛一次。</summary>
    private static string VersionText()
    {
        try { return typeof(CrashGuard).Assembly.GetName().Version?.ToString(3) ?? "?"; }
        catch { return "?"; }
    }

    /// <summary>是否提权运行；探测失败按"否"记（路由错误的代价远小于崩溃处理里抛异常）。</summary>
    private static bool SafeElevated()
    {
        try { return Core.App.ElevationState.Elevated; }
        catch { return false; }
    }

    /// <summary>进程已运行多久（取 CurrentProcess.StartTime，读不到就 "?"）。</summary>
    private static string UptimeText()
    {
        try
        {
            var span = DateTime.Now - System.Diagnostics.Process.GetCurrentProcess().StartTime;
            return $"{(int)span.TotalHours} 小时 {span.Minutes} 分";
        }
        catch { return "?"; }
    }
}
