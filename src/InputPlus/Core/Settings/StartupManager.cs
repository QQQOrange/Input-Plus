using Microsoft.Win32;

namespace InputPlus.Core.Settings;

/// <summary>开机自启当前由谁承载。</summary>
public enum StartupMode
{
    /// <summary>没有自启项。</summary>
    None,
    /// <summary>HKCU\...\Run（普通权限，管理员模式下每次登录会弹 UAC）。</summary>
    RunKey,
    /// <summary>计划任务（最高权限，登录时静默提权启动）。</summary>
    Task,
}

/// <summary>
/// 开机自启。
///
/// 两种载体：
///   · **Run 键**（HKCU\...\Run）—— 不需要管理员权限，但无法表达"以管理员启动"，
///     管理员模式下每次登录都会弹一次 UAC；
///   · **计划任务**（<see cref="StartupTask"/>）—— 需要管理员权限注册，
///     但登录时可静默提权启动，不弹 UAC。
///
/// 由 <see cref="Sync"/> 按"是否开启管理员模式"自动选择，并在两者间互斥切换，
/// 避免同时存在两条自启项导致开两个实例。
/// </summary>
public static class StartupManager
{
    private const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";

    /// <summary>注册表值名（新名称）。</summary>
    private const string ValueName = "InputPlus";

    /// <summary>
    /// 改名前的注册表值名（**注意：这里以前写成和 <see cref="ValueName"/> 一样的
    /// "InputPlus"，等于一条都没清掉**）。
    ///
    /// 2026-12-03 现场：用户机器上 `HKCU\...\Run` 同时留着
    /// `KeyboardEnhance = "...\InputPlus.exe" --tray` 和计划任务 `InputPlus --tray`。
    /// 每次登录两个实例一起起来，第二个走单实例分支调 `ActivateExisting()`，
    /// 于是**主窗口被叫出来**（用户报的"开机自启总是自动打开软件页面"），
    /// 而且哪个实例先抢到互斥体是随机的 —— 抢到的是普通权限那份时，
    /// 钩子宿主也提不了权，"开机后所有功能都不生效、退出重开才好"。
    ///
    /// 产品改过名的历史：CapsLock+ → KeyboardEnhance → Input Plus。
    /// 旧名一个都不能留，而且**只要指向本程序 exe 的 Run 值，名字不认识也要清**。
    /// </summary>
    private static readonly string[] LegacyValueNames =
    {
        "KeyboardEnhance", "Input Plus", "CapsLock+", "CapslockPlus", "CapsLockPlus",
        "CLP", "KeyboardEnhancer",
    };

    /// <summary>是否存在**任意**一种自启项（计划任务也算）。</summary>
    public static bool IsEnabled()
    {
        try { if (StartupTask.Exists()) return true; } catch { }
        return IsRunKeySet();
    }

    /// <summary>Run 键存在，且指向的文件真的存在。</summary>
    public static bool IsRunKeySet()
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(RunKey);
            if (key?.GetValue(ValueName) is not string s) return false;

            /* 不只看有没有值，还要看**指向的文件真的存在**。
             * 用户可能手工把 exe 挪走了，那种情况下"已启用"是假象。 */
            string? path = ExtractExePath(s);
            return path != null && File.Exists(path);
        }
        catch { return false; }
    }

    /// <summary>当前实际生效的自启方式。</summary>
    public static StartupMode CurrentMode()
    {
        try { if (StartupTask.Exists()) return StartupMode.Task; } catch { }
        return IsRunKeySet() ? StartupMode.RunKey : StartupMode.None;
    }

    /// <summary>
    /// 按设置推出"应该用哪种方式"。
    ///
    /// 纯函数、不看当前状态 —— 这样自检可以直接验证四种组合，
    /// 不需要真的去注册计划任务。
    /// </summary>
    public static StartupMode Decide(bool enabled, bool adminMode)
        => !enabled ? StartupMode.None
           : adminMode ? StartupMode.Task
           : StartupMode.RunKey;

    /// <summary>从命令行里取出 exe 路径（可能带引号、可能带参数）。</summary>
    private static string? ExtractExePath(string commandLine)
    {
        string s = commandLine.Trim();
        if (s.Length == 0) return null;

        if (s[0] == '"')
        {
            int end = s.IndexOf('"', 1);
            return end > 1 ? s[1..end] : null;
        }

        // 无引号：取到第一个空格前的部分
        int sp = s.IndexOf(' ');
        return sp > 0 ? s[..sp] : s;
    }

    /// <summary>
    /// 清理改名前的自启项，以及**任何指向本程序 exe 的重复 Run 值**。
    ///
    /// 旧版本只删一个名字、而且那个名字还写错了（见 <see cref="LegacyValueNames"/>），
    /// 结果每条历史自启项都留了下来。现在按两条判据清：
    ///   · 名字在 <see cref="LegacyValueNames"/> 里（历史遗留）；
    ///   · 或者命令行指向的 exe 文件名与本程序相同（哪怕值名是用户手工起的）。
    /// 只动"确实是本程序"的值，别的软件的自启项一个都不碰。
    /// </summary>
    public static int CleanupDuplicates(string? exePath = null)
    {
        int removed = 0;
        try
        {
            string exe = exePath ?? PreferredLaunchPath();
            string ourFile = "";
            try { ourFile = Path.GetFileName(exe); } catch { }

            using var key = Registry.CurrentUser.OpenSubKey(RunKey, writable: true);
            if (key == null) return 0;

            foreach (string name in key.GetValueNames())
            {
                if (string.Equals(name, ValueName, StringComparison.OrdinalIgnoreCase)) continue;
                if (key.GetValue(name) is not string command) continue;

                string? target = ExtractExePath(command);
                bool legacyName = LegacyValueNames.Any(n =>
                    string.Equals(n, name, StringComparison.OrdinalIgnoreCase));
                bool ourExe = target != null && ourFile.Length > 0
                    && string.Equals(Path.GetFileName(target), ourFile, StringComparison.OrdinalIgnoreCase);

                if (!legacyName && !ourExe) continue;

                /* 历史名字但指向别人（用户把旧版本装到别处了）—— 也别替人删；
                 * 只有"名字是我们的旧名"并且"路径已经不在了"才顺手清掉。 */
                if (legacyName && !ourExe && target != null && File.Exists(target)) continue;

                try
                {
                    key.DeleteValue(name, throwOnMissingValue: false);
                    removed++;
                    CoreLog.Info($"已清理重复的开机自启项：{name} = {command}");
                }
                catch (Exception ex) { CoreLog.Warn($"清理自启项 {name} 失败：{ex.Message}"); }
            }
        }
        catch (Exception ex)
        {
            CoreLog.Warn("清理重复自启项失败：" + ex.Message);
        }
        return removed;
    }

    /// <summary>Run 键里是否还有**别的名字**指向本程序（有 = 开机会多起一个实例）。</summary>
    public static bool HasDuplicateRunValues(string? exePath = null)
    {
        try
        {
            string exe = exePath ?? PreferredLaunchPath();
            string ourFile = Path.GetFileName(exe);
            using var key = Registry.CurrentUser.OpenSubKey(RunKey);
            if (key == null) return false;

            foreach (string name in key.GetValueNames())
            {
                if (string.Equals(name, ValueName, StringComparison.OrdinalIgnoreCase)) continue;
                if (key.GetValue(name) is not string command) continue;
                string? target = ExtractExePath(command);
                if (target == null) continue;
                if (string.Equals(Path.GetFileName(target), ourFile, StringComparison.OrdinalIgnoreCase))
                    return true;
            }
        }
        catch { }
        return false;
    }

    /// <summary>
    /// 兼容旧调用：清理改名前的自启项。
    ///
    /// 只在**新值还没设置**时才迁移，避免覆盖用户当前的选择 —— 这条约束现在由
    /// <see cref="CleanupDuplicates"/> 自己保证（它从不碰 <see cref="ValueName"/>）。
    /// </summary>
    public static void MigrateLegacyValue() => CleanupDuplicates();

    /// <summary>
    /// 开机自启该指向哪个 exe。
    ///
    /// 只有一个 exe，自启就写它自己（<see cref="Environment.ProcessPath"/>）。
    ///
    /// ★ G-09（v1.7.97）：早期版本这里会去找"启动器"（先检查 .NET 运行时、缺了弹中文提示的
    /// 那个外壳），现在没有那东西了 —— 留下来的空 try 块与不可达的 <c>catch { }</c> 都是死代码
    /// （try 里一句可能抛出的语句都没有，那个 catch 永远进不去）。
    /// </summary>
    private static string PreferredLaunchPath() => Environment.ProcessPath ?? "";

    /// <summary>
    /// 兼容旧调用：只改 Run 键。
    ///
    /// 新代码请用 <see cref="Sync"/> —— 它会根据"是否管理员模式"选择载体，
    /// 并在两种载体之间互斥切换。
    /// </summary>
    public static void SetEnabled(bool enabled, string? exePath = null)
        => SetRunValue(enabled, exePath);

    private static void SetRunValue(bool enabled, string? exePath = null)
    {
        try
        {
            using var key = Registry.CurrentUser.CreateSubKey(RunKey);
            if (key == null) return;
            if (enabled)
            {
                string path = exePath ?? PreferredLaunchPath();
                if (!string.IsNullOrEmpty(path)) key.SetValue(ValueName, $"\"{path}\" {StartupTask.StartupArgs}");
            }
            else
            {
                key.DeleteValue(ValueName, false);
                // 顺手清掉所有可能残留的旧值（名字对得上的、以及指向同一个 exe 的），
                // 避免"关了自启却还在启动"。
                CleanupDuplicates(exePath);
            }
        }
        catch (Exception ex)
        {
            CoreLog.Error("设置开机自启失败", ex);
        }
    }

    /* ---------------- 两种载体的同步 ---------------- */

    private const string StateKey = @"Software\InputPlus";
    private const string TaskExeValue = "TaskExe";

    /// <summary>
    /// 是否需要重建/切换自启项。
    ///
    /// 三种情况要修：
    ///   · 应该用任务、实际用注册表（刚打开管理员模式）；
    ///   · 应该用注册表、实际是任务（刚关闭管理员模式，任务还在）；
    ///   · 任务指向的 exe 换了位置（用户挪了安装目录）。
    ///
    /// 都不是就什么都不做 —— 避免每次启动都重建任务。
    /// </summary>
    public static bool NeedsRepair(bool enabled, bool adminMode, string? exePath = null)
    {
        var desired = Decide(enabled, adminMode);
        if (desired != CurrentMode()) return true;

        /* 还有一种"看着一致、其实每次登录起两个"的情况：另有一个名字（历史遗留 /
         * 用户手工加的）指向同一个 exe。2026-12-03 现场就是它把主窗口叫出来的，
         * 所以这也算需要修。 */
        if (HasDuplicateRunValues(exePath)) return true;

        if (desired == StartupMode.Task)
        {
            string exe = exePath ?? PreferredLaunchPath();
            /* ★ G-08：记号读不出结论时**不**按路径判"要修"（v1.7.97）——
             * 那会把"读失败"当成"路径变了"，每次启动都重建一次计划任务。
             * ★ NEW-02（v1.7.98）：注册表键不存在现在是"有结论"（空串），
             * 于是这条判据会把"任务指向旧 exe"正确判成"要修" —— 自启因此能自愈。 */
            if (TryReadTaskExe(StateKey, out string taskExe)
                && !string.Equals(taskExe, exe, StringComparison.OrdinalIgnoreCase)) return true;

            /* 老任务（v1.7.73 及以前注册的）没有 WorkingDirectory —— 任务计划程序
             * 会用 C:\Windows\System32 当工作目录，和手工双击不是同一个环境。
             *
             * v1.7.80：判据改成"**读得出结论、且结论是空**"。原来直接看
             * ReadWorkingDirectory().Length == 0，而 COM 被禁 / 没权限时它也返回空串 ——
             * 那种机器上这条判据恒为真，每次启动都判定"要修"，却永远修不好。
             * 现在读不到结论就当作"不知道"，不修。 */
            try
            {
                if (StartupTask.Exists()
                    && StartupTask.TryReadWorkingDirectory(out string workDir)
                    && workDir.Length == 0)
                {
                    CoreLog.Info("开机自启：计划任务缺少工作目录（老版本注册的），重建一次");
                    return true;
                }
            }
            catch (Exception ex) { CoreLog.Swallow(ex, "检查计划任务工作目录"); }
        }
        return false;
    }

    /// <summary>
    /// 让"实际自启方式"与设置一致。幂等，启动时与切换开关时都可调用。
    ///
    /// 关键约束：**两种载体互斥**。任务和 Run 键同时存在会在开机时拉起两个实例，
    /// 所以每次切换都要把另一种删干净。
    /// </summary>
    public static StartupMode Sync(bool enabled, bool adminMode, string? exePath = null)
    {
        var desired = Decide(enabled, adminMode);
        string exe = exePath ?? PreferredLaunchPath();

        if (desired == StartupMode.None)
        {
            SetRunValue(false);
            RemoveTask(allowElevated: true);
            CoreLog.Info("开机自启：已关闭");
            return StartupMode.None;
        }

        if (desired == StartupMode.Task)
        {
            if (ElevationHelper.IsElevated && EnsureTask(exe))
            {
                /* 任务已经能静默提权启动，Run 键必须删干净，
                 * 否则同一个账号登录时会启动两次（第二个实例被单实例逻辑踢掉，
                 * 但会闪一下托盘图标，看起来像"自己重启了"）。 */
                SetRunValue(false);
                CleanupDuplicates(exe);
                CoreLog.Info("开机自启：使用计划任务（登录时静默提权，不弹 UAC）");
                return StartupMode.Task;
            }

            /* 注册失败：没提权（用户拒绝了 UAC）或被组策略禁止。
             * 退回 Run 键，保证"至少还能自启"；下次以管理员启动时会自动转回任务。 */
            if (!StartupTask.Exists())
            {
                SetRunValue(true, exe);
                CleanupDuplicates(exe);
                CoreLog.Warn("开机自启：计划任务不可用，退回注册表自启（登录时会弹一次 UAC）");
                return StartupMode.RunKey;
            }
            /* 已有任务但这次没能重建（比如普通权限）：至少把重复的 Run 值清掉，
             * 别让用户每次登录起两个实例。 */
            CleanupDuplicates(exe);
            return StartupMode.Task;      // 已有任务：不要再叠加 Run 键
        }

        // 普通权限模式
        SetRunValue(true, exe);
        CleanupDuplicates(exe);
        RemoveTask(allowElevated: true);
        CoreLog.Info("开机自启：使用注册表（普通权限）");
        return StartupMode.RunKey;
    }

    /// <summary>
    /// 计划任务要不要重建。**纯函数**，只吃四个事实，方便自检直接覆盖。
    ///
    /// 为什么单独抽出来（v1.7.80）：这里曾经有一对互相矛盾的判断 ——
    /// <see cref="NeedsRepair"/> 看到"任务没有工作目录"就说"要修"，
    /// 而 <see cref="EnsureTask"/> 只比了"路径相同 + 任务存在"就直接返回成功，
    /// 于是那个"重建一次"从来没有真正发生过：老任务的工作目录永远是 System32，
    /// 每次启动还照样往日志里写一行"重建一次"。自检 <c>开机自启：缺工作目录才算要重建</c>
    /// 盯住的就是这条。
    /// </summary>
    /// <param name="samePath">任务（按注册表记号）指向的 exe 与当前 exe 相同。</param>
    /// <param name="exists">任务确实存在。</param>
    /// <param name="workDirKnown">工作目录读出了结论（false = COM 不可用，什么都不知道）。</param>
    /// <param name="workDir">任务里的工作目录（只在 <paramref name="workDirKnown"/> 为真时有意义）。</param>
    internal static bool TaskNeedsCreate(bool samePath, bool exists, bool workDirKnown, string? workDir)
    {
        if (!exists) return true;                                  // 没有任务：建
        if (!samePath) return true;                                // 指向别处（exe 挪过）：重建
        if (workDirKnown && string.IsNullOrEmpty(workDir)) return true;  // 老任务缺工作目录：重建
        return false;                                              // 都对了：一个字节都不动
    }

    /// <summary>
    /// 确保任务存在且指向当前 exe。
    ///
    /// 每次启动都对一次路径：用户可能把 exe 挪了位置，或换了安装目录。
    /// 用注册表记号避免每次都重建（重建本身只要几十毫秒，但会让
    /// 任务计划程序里的"上次运行结果"一直重置）。
    /// </summary>
    private static bool EnsureTask(string exe)
    {
        if (string.IsNullOrWhiteSpace(exe)) return false;

        /* ★ G-08：记号读不出结论时，samePath 按"相同"算（v1.7.97）——
         * 也就是**不因路径判重建**，重建只由"任务不存在"与"确实读到记号且路径不同"触发。
         * 以前 ReadTaskExe() 把"读失败"和"没写过"都返回 ""，于是注册表一打不开，
         * samePath 恒为假、每次启动都重建一次计划任务，:380-381 那句设计意图彻底作废。
         * TaskNeedsCreate 的签名与语义保持不变（自检直接覆盖它）。
         *
         * ★ NEW-02（v1.7.98）：注册表键不存在现在算"有结论"（空串）而不是"读失败" ——
         * 于是 samePath=false → TaskNeedsCreate 第二行 `if (!samePath) return true;` →
         * 任务会被重建，自启重新指向当前 exe。修复前这里会把键不存在误判成读失败，
         * 结果是"任务还在、指向一个不存在的 exe、且永远不自愈"。 */
        bool markerKnown = TryReadTaskExe(StateKey, out string marker);
        bool samePath = !markerKnown
                        || string.Equals(marker, exe, StringComparison.OrdinalIgnoreCase);
        if (!markerKnown)
            CoreLog.Warn("开机自启：读不出计划任务记号，本次不按路径判定（避免每次启动都重建任务）");

        bool exists = StartupTask.Exists();
        bool workDirKnown = StartupTask.TryReadWorkingDirectory(out string workDir);

        if (!TaskNeedsCreate(samePath, exists, workDirKnown, workDir)) return true;

        /* 走到这里才重建。缺工作目录这一条要留一行日志：它是"开机后功能不对、
         * 退出重开就好"的根因，现场靠这一行认出来。 */
        if (exists && samePath)
            CoreLog.Info("开机自启：计划任务缺少工作目录（老版本注册的），重建一次");

        if (!StartupTask.Create(exe)) return false;
        WriteTaskExe(exe);
        return true;
    }

    private static bool RemoveTask(bool allowElevated)
    {
        try
        {
            if (!StartupTask.Exists()) { ClearTaskExe(); return true; }

            bool ok = ElevationHelper.IsElevated
                ? StartupTask.Delete()
                : (allowElevated && StartupTask.DeleteElevated());

            if (!ok)
            {
                CoreLog.Warn("计划任务未删除（缺少权限或被拒绝），下次以管理员启动时会再试");
                return false;
            }

            /* ★ G-06：删完再核一次（v1.7.97）。
             * Delete() 报成功但任务还在（COM 静默失败 / 提权进程还没跑完）的时候，
             * 记号一清就再也没人管了 —— 用户明明关了自启，任务照样每次登录拉起。
             * 核不通过就不清记号、不报成功，下次启动还会再试。 */
            if (StartupTask.Exists())
            {
                CoreLog.Warn("计划任务删除后仍然存在：本次不记成功，下次启动会再试");
                return false;
            }

            ClearTaskExe();
            return true;
        }
        catch (Exception ex)
        {
            CoreLog.Warn("删除计划任务失败：" + ex.Message);
            return false;
        }
    }

    /// <summary>
    /// 读 TaskExe 记号。
    ///
    /// ★ G-08：必须区分"读失败"与"没写过"（v1.7.97）。
    /// 以前是 <c>catch { return ""; }</c>，把两者混成一个空串；而调用方
    /// （<see cref="NeedsRepair"/> / <see cref="EnsureTask"/>）正是拿"记号 ≠ 当前 exe"
    /// 判定"任务指向别处、要重建" —— 于是注册表一打不开（权限 / 组策略 / 杀软），
    /// 每次启动都重建一次计划任务，任务计划程序里的"上次运行结果"每次都被重置。
    ///
    /// ★ NEW-02（v1.7.98）：<c>OpenSubKey</c> 的三态语义必须按它**真实**的语义判 ——
    ///   · 键**不存在** → 返回 <c>null</c>（QA 本机实测：<c>OpenSubKey("Software\InputPlus_NoSuchKey_QA")</c> 就是 null）；
    ///   · 权限不足 / 组策略禁用 → **抛 <see cref="System.Security.SecurityException"/>**；
    ///   · 键在、值不在 → 返回键对象，<c>GetValue</c> 返回 null。
    /// v1.7.97 把第一种也当成"读不出结论"（<c>if (k == null) return false;</c>），于是
    /// 「任务还在 + 指向旧 exe + 注册表键不存在」这个组合变成：<c>markerKnown=false</c>
    /// → <c>samePath=true</c> → <see cref="TaskNeedsCreate"/> 判"不用重建" →
    /// **自启永远指向一个不存在的 exe，且再也不会自愈**（修复前 <c>ReadTaskExe()</c> 返回
    /// 空串 → <c>samePath=false</c> → 会重建；G-08 反而把它改坏了）。
    ///
    /// 返回 false 现在只剩一条路：<c>catch</c>（即真的读不出结论）。调用方不得据此判定"路径变了"。
    /// 返回 true 时 <paramref name="exe"/> 是真实值（空串 = 确实没写过 / 键不存在）。
    /// </summary>
    /// <param name="stateKey">注册表子键（生产路径恒为 <see cref="StateKey"/>；自检会喂一个不存在的键）。</param>
    /// <param name="exe">读到的记号；没写过 / 键不存在时为空串。</param>
    private static bool TryReadTaskExe(string stateKey, out string exe)
    {
        exe = "";
        try
        {
            using var k = Registry.CurrentUser.OpenSubKey(stateKey);
            /* ★ NEW-02：键不存在 = **确实没写过**，是有结论的（true + 空串）。
             * 只有抛异常才是"读不出结论"。 */
            if (k == null) return true;
            object? v = k.GetValue(TaskExeValue);
            if (v is string s) { exe = s; return true; }    // 读到了（空串也算读到）
            return true;                                    // 键在、值不在 = 确实没写过
        }
        catch (Exception ex)
        {
            CoreLog.Warn("读取计划任务记号失败：" + ex.Message);
            return false;
        }
    }

    /// <summary>自检专用：<see cref="TryReadTaskExe"/> 的直调（可以喂一个不存在的键）。</summary>
    internal static bool TryReadTaskExeForTest(string stateKey, out string exe)
        => TryReadTaskExe(stateKey, out exe);

    /// <summary>
    /// 写 TaskExe 记号。
    ///
    /// ★ G-08：失败必须留日志（v1.7.97）—— 以前是空 catch，写不进去也静默通过，
    /// 于是记号永远缺、每次启动都重建任务，而日志里一个字都没有，现场根本认不出来。
    /// </summary>
    private static void WriteTaskExe(string exe)
    {
        try
        {
            using var k = Registry.CurrentUser.CreateSubKey(StateKey);
            if (k == null)
            {
                CoreLog.Warn("写计划任务记号失败：注册表键 " + StateKey + " 创建不出来"
                             + "（下次启动会按「路径未知」处理，不会每次重建任务）");
                return;
            }
            k.SetValue(TaskExeValue, exe);
        }
        catch (Exception ex) { CoreLog.Warn("写计划任务记号失败：" + ex.Message); }
    }

    private static void ClearTaskExe()
    {
        try
        {
            using var k = Registry.CurrentUser.OpenSubKey(StateKey, writable: true);
            k?.DeleteValue(TaskExeValue, throwOnMissingValue: false);
        }
        catch { }
    }
}
