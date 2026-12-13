using System.Collections.Concurrent;
using System.Diagnostics;
using System.IO;
using System.Text.RegularExpressions;
using InputPlus.Core.Localization;
using InputPlus.Core.Windows;

namespace InputPlus.Core.Macro;

/// <summary>
/// 宏条件求值时看到的外部状态快照。
///
/// 做成不可变快照而不是"边判断边问系统"，是为了：
///   · 同一次求值里多次读到的前台窗口是同一时刻的，不会前后矛盾；
///   · 求值逻辑是纯函数，自检里能直接构造，不需要真的有那个窗口。
/// </summary>
public readonly record struct MacroContext(string Process, string Title, string Clipboard)
{
    /// <summary>读一次真实状态。取不到的字段留空串，不影响其它条件。</summary>
    public static MacroContext Capture()
    {
        string process = "";
        string title = "";
        string clip = "";

        try
        {
            IntPtr hwnd = ForegroundWatcher.ForegroundWindow();
            process = ForegroundWatcher.ProcessNameOf(hwnd);
            title = ForegroundWatcher.TitleOf(hwnd);
        }
        catch (Exception ex)
        {
            CoreLog.Swallow(ex, "宏条件读取前台窗口");
        }

        try
        {
            /* 播放线程被显式设成 STA，所以能直接用 WPF 的 Clipboard。
             * 剪贴板被别的程序锁住时会抛 COMException —— 当作"读不到"而不是失败。 */
            if (Thread.CurrentThread.GetApartmentState() == ApartmentState.STA &&
                ClipboardAccess.ContainsText())
            {
                clip = ClipboardAccess.GetText() ?? "";
            }
        }
        catch (Exception ex)
        {
            CoreLog.Swallow(ex, "宏条件读取剪贴板");
        }

        return new MacroContext(process, title, clip);
    }
}

/// <summary>
/// 宏里的条件表达式：一个类型 + 一个比较值 + 是否取反。
///
/// 刻意只做"包含"这一种比较：
/// 完整正则/通配符听起来更强，但用户真正要的是"在编辑器里"、"标题里有「未保存」"，
/// 而写错一个正则的代价是宏静默走错分支 —— 比不支持更难查。
/// </summary>
public static class MacroCondition
{
    public const string App = "app";
    public const string Title = "title";
    public const string Clipboard = "clipboard";
    public const string ClipboardEmpty = "clipboardEmpty";

    /// <summary>变量比较：比较值形如 `i &gt;= 3`（见 <see cref="MacroVars.TryCompare"/>）。</summary>
    public const string Var = "var";

    /// <summary>正则匹配前台窗口标题（比较值就是正则）。</summary>
    public const string Regex = "regex";

    /// <summary>文件存在（比较值是路径，可用 `{var}`）。</summary>
    public const string FileExists = "fileExists";

    /// <summary>文件夹存在（比较值是路径，可用 `{var}`）。</summary>
    public const string FolderExists = "folderExists";

    /// <summary>进程正在运行（比较值是进程名，带不带 .exe 都行）。</summary>
    public const string ProcessRunning = "processRunning";

    /// <summary>可选的类型（界面下拉用）。</summary>
    public static readonly string[] Kinds =
    {
        App, Title, Clipboard, ClipboardEmpty, Var,
        Regex, FileExists, FolderExists, ProcessRunning,
    };

    /// <summary>
    /// 已经警告过的非法正则。
    ///
    /// 为什么要记账：`waitFor` 是**每 100ms 求值一次**的轮询，一个写错的正则
    /// 能在几秒里刷出上万条日志 —— 用户把日志发给我们就什么都看不见了。
    /// 同一个正则只提醒一次，"哪里写错了"照样能找到。
    /// </summary>
    private static readonly ConcurrentDictionary<string, byte> WarnedRegex = new(StringComparer.Ordinal);

    /// <summary>
    /// 判断这个 if 步骤在当前状态下成立与否。
    /// </summary>
    /// <param name="vars">宏的变量表；为 null 时 `var` 条件一律不成立。</param>
    public static bool Evaluate(Core.Settings.MacroStep step, MacroContext ctx,
        MacroVars? vars = null)
        => Matches(step.Cond, step.CondValue, step.Not,
                   ctx.Process, ctx.Title, ctx.Clipboard, vars);

    /// <summary>
    /// 纯函数版本（自检直接调这个）。
    ///
    /// 一条硬规则：**比较值为空时，含空判断恒为假**。
    /// 否则用户新建一个 if 还没来得及填值，条件就是"永远成立"，
    /// 宏会静默走错分支 —— 空值表现为"不成立"更容易被发现。
    /// </summary>
    public static bool Matches(string? kind, string? value, bool not,
        string? process, string? title, string? clipboard, MacroVars? vars = null)
    {
        string v = (value ?? "").Trim();

        /* `{变量}` 先展开一次：路径 / 正则 / 进程名常常由前面的「取值」步骤决定
         * （取到当前文档路径 → 判断它旁边的配置文件在不在），
         * 不展开就等于"条件永远是那串花括号"。
         *
         * 变量条件除外：它的右侧本来就在 TryCompare 里展开，
         * 而且整条表达式参与解析（`i >= {n}`），提前展开会把变量值里的
         * 运算符一起塞进表达式，反而把语义搞乱。 */
        if (vars != null && !IsVarKind(kind) && v.IndexOf('{') >= 0) v = vars.Expand(v).Trim();

        bool hit = (kind ?? App) switch
        {
            App => v.Length > 0 && Contains(process, v),
            Title => v.Length > 0 && Contains(title, v),
            Clipboard => v.Length > 0 && Contains(clipboard, v),
            ClipboardEmpty => string.IsNullOrEmpty(clipboard),

            /* 变量条件：表达式写不出来（空）或没有变量表时一律不成立 ——
             * 与其它条件"比较值为空恒为假"同一条规则，避免刚建好就命中。 */
            Var => v.Length > 0 && vars != null && vars.TryCompare(v, out bool r) && r,

            Regex => v.Length > 0 && RegexHits(title, v),

            /* 存在性判断：空路径恒为假（同一条"空值不成立"规则）。
             * File.Exists 对非法路径返回 false、不抛，这里不再多包一层 try。 */
            FileExists => v.Length > 0 && File.Exists(v),
            FolderExists => v.Length > 0 && Directory.Exists(v),

            ProcessRunning => v.Length > 0 && IsRunning(v, process),

            _ => false,
        };
        return not ? !hit : hit;
    }

    private static bool IsVarKind(string? kind)
        => string.Equals(kind ?? App, Var, StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// 标题是否命中正则。
    ///
    /// 三条纪律：
    ///   · 正则非法 → false + **只警告一次**（见 <see cref="WarnedRegex"/>）；
    ///   · 给 200ms 上限 —— 灾难性回溯的正则（用户抄来的那种 `(a+)+$`）
    ///     会让播放线程在这里卡死，表现和"宏卡住"一模一样；
    ///   · 任何异常都在这里吃掉，绝不抛到播放线程。
    /// </summary>
    private static bool RegexHits(string? title, string pattern)
    {
        try
        {
            return System.Text.RegularExpressions.Regex.IsMatch(
                title ?? "", pattern, RegexOptions.None, TimeSpan.FromMilliseconds(200));
        }
        catch (RegexMatchTimeoutException)
        {
            WarnOnce(pattern, "正则匹配超时（写得过于复杂），按不成立处理");
            return false;
        }
        catch (ArgumentException)
        {
            WarnOnce(pattern, "正则写错了，按不成立处理");
            return false;
        }
        catch (Exception ex)
        {
            CoreLog.Swallow(ex, "宏正则条件求值");
            return false;
        }
    }

    private static void WarnOnce(string pattern, string why)
    {
        if (!WarnedRegex.TryAdd(pattern, 0)) return;
        CoreLog.Warn($"[宏] 条件「{pattern}」{why}");
    }

    /// <summary>
    /// 这个进程名是否正在运行。
    ///
    /// 前台进程先直接成全（省一次枚举，也让"我在正在用的程序里"这种情况立刻成立）；
    /// 否则再问系统进程表 —— 后台程序（音乐、同步盘、虚拟机）才是"进程在跑"
    /// 这个条件真正的用武之地，光看前台判断不出来。
    /// 名字比较一律去掉路径与 .exe：用户在任务管理器里看到的是 "Code"，
    /// 写条件时既可能写 "Code" 也可能写 "Code.exe"。
    /// </summary>
    private static bool IsRunning(string name, string? foregroundProcess)
    {
        string want = BaseName(name);
        if (want.Length == 0) return false;

        if (string.Equals(want, BaseName(foregroundProcess), StringComparison.OrdinalIgnoreCase))
            return true;

        try
        {
            var list = Process.GetProcessesByName(want);
            bool any = list.Length > 0;
            foreach (var p in list) p.Dispose();
            return any;
        }
        catch (Exception ex)
        {
            CoreLog.Swallow(ex, "宏判断进程是否运行");
            return false;
        }
    }

    /// <summary>把 "A:\B\code.exe" / "code.exe" / "code" 统一成 "code"。</summary>
    private static string BaseName(string? name)
    {
        string n = (name ?? "").Trim().Trim('"');
        if (n.Length == 0) return "";

        try
        {
            string file = Path.GetFileName(n);
            if (file.Length > 0) n = file;
        }
        catch { /* 路径里有非法字符：按原串比 */ }

        return n.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) ? n[..^4] : n;
    }

    private static bool Contains(string? haystack, string needle)
        => !string.IsNullOrEmpty(haystack) &&
           haystack.Contains(needle, StringComparison.OrdinalIgnoreCase);

    /// <summary>条件的可读描述。</summary>
    public static string Describe(string? kind, string? value, bool not)
    {
        string body = (kind ?? App) switch
        {
            App => Loc.F("前台是「{0}」", Trim(value)),
            Title => Loc.F("标题含「{0}」", Trim(value)),
            Clipboard => Loc.F("剪贴板含「{0}」", Trim(value)),
            ClipboardEmpty => Loc.T("剪贴板为空"),
            Var => Loc.F("变量「{0}」", Trim(value)),
            Regex => Loc.F("标题匹配「{0}」", Trim(value)),
            FileExists => Loc.F("文件「{0}」存在", Trim(value)),
            FolderExists => Loc.F("文件夹「{0}」存在", Trim(value)),
            ProcessRunning => Loc.F("进程「{0}」在运行", Trim(value)),
            _ => kind ?? "",
        };
        return not ? Loc.F("不满足：{0}", body) : body;
    }

    private static string Trim(string? s)
    {
        string t = (s ?? "").Trim();
        return t.Length <= 20 ? t : t[..20] + "…";
    }
}
