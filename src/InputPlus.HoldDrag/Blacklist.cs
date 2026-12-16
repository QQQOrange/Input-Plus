using System.Globalization;

namespace InputPlus.HoldDrag;

/// <summary>Which hold-drag gesture a blacklist rule suppresses.</summary>
[Flags]
public enum BlockedActions
{
    None = 0,
    Move = 1,
    Resize = 2,
    Both = Move | Resize,
}

/// <summary>
/// One blacklist rule with the actions it blocks and its rationale.
///
/// <para>两种形态（对应旧版 <c>[Blacklist]</c> 的 "左边|窗口类"）：</para>
/// <list type="bullet">
/// <item><description>单段规则（<see cref="ClassPattern"/> 为 <c>null</c>）：<see cref="Pattern"/>
/// 对窗口类名或进程名任一命中即拦（<see cref="Blacklist.DefaultRules"/> 里的 shell 面就是这类）。</description></item>
/// <item><description>复合规则（<see cref="ClassPattern"/> 非 <c>null</c>，可为空串或 <c>*</c> 表示"任意"）：
/// <see cref="Pattern"/> 对进程名 / 去掉 .exe 的进程名 / 窗口标题三者 OR，<see cref="ClassPattern"/>
/// 对窗口类名，<b>两边同时命中</b>才拦。</description></item>
/// </list>
/// </summary>
public sealed record BlacklistRule(
    string Pattern,
    BlockedActions Actions = BlockedActions.Both,
    string Reason = "",
    string? ClassPattern = null)
{
    /// <summary>复合规则：左段 <see cref="Pattern"/> 对进程/标题、右段 <see cref="ClassPattern"/> 对窗口类名，须同时命中。</summary>
    public bool IsComposite => ClassPattern is not null;

    /// <summary>复合规则左段（进程名 / 去 .exe 进程名 / 窗口标题三者 OR）的可读别名。</summary>
    public string ProcessOrTitlePattern => Pattern;
}

/// <summary>
/// Window exclusion table keyed by class name, process name or window title.  Patterns
/// are case-insensitive globs (<c>*</c> any run, <c>?</c> one character); an empty or
/// <c>*</c> side means "any".  The built-in table only lists operating-system shell
/// surfaces whose own window classes are publicly documented and that must never be
/// moved or resized, plus the volume-control overlay (process/title <c>Volume Control</c>
/// with class <c>Windows.UI.Core.CoreWindow</c> only — never every UWP window of that class).
/// </summary>
public sealed class Blacklist
{
    private readonly BlacklistRule[] _rules;

    public Blacklist(IEnumerable<BlacklistRule> rules)
    {
        ArgumentNullException.ThrowIfNull(rules);
        _rules = rules
            .Where(r => r is not null
                && r.Actions != BlockedActions.None
                && (r.ClassPattern is not null || !string.IsNullOrWhiteSpace(r.Pattern)))
            .ToArray();
    }

    public static IReadOnlyList<BlacklistRule> DefaultRules { get; } = new[]
    {
        new BlacklistRule("Progman", BlockedActions.Both, "desktop program manager"),
        new BlacklistRule("Worker*", BlockedActions.Both, "desktop wallpaper host"),
        new BlacklistRule("Shell_TrayWnd", BlockedActions.Both, "primary taskbar"),
        new BlacklistRule("Shell_SecondaryTrayWnd", BlockedActions.Both, "secondary taskbar"),
        new BlacklistRule("MultitaskingViewFrame", BlockedActions.Both, "task view surface"),
        new BlacklistRule("Volume Control", BlockedActions.Both, "volume control overlay", "Windows.UI.Core.CoreWindow"),
    };

    public static Blacklist Default { get; } = new(DefaultRules);

    public IReadOnlyList<BlacklistRule> Rules => _rules;

    public int Count => _rules.Length;

    public bool IsBlocked(string? className, string? processName, BlockedActions action) =>
        IsBlocked(className, processName, null, action, out _);

    public bool IsBlocked(string? className, string? processName, BlockedActions action, out BlacklistRule? match) =>
        IsBlocked(className, processName, null, action, out match);

    /// <summary>Like <see cref="IsBlocked(string?, string?, BlockedActions)"/> but also supplies the window title for composite rules.</summary>
    public bool IsBlocked(string? className, string? processName, string? title, BlockedActions action) =>
        IsBlocked(className, processName, title, action, out _);

    public bool IsBlocked(
        string? className, string? processName, string? title, BlockedActions action, out BlacklistRule? match)
    {
        for (int i = 0; i < _rules.Length; i++)
        {
            BlacklistRule rule = _rules[i];
            if ((rule.Actions & action) == 0) continue;
            if (MatchesRule(rule, className, processName, title))
            {
                match = rule;
                return true;
            }
        }
        match = null;
        return false;
    }

    /// <summary>Return a new table with <paramref name="extra"/> rules appended after these ones.</summary>
    public Blacklist Concat(Blacklist? extra)
    {
        if (extra is null || extra._rules.Length == 0) return this;
        return new Blacklist(_rules.Concat(extra._rules));
    }

    /// <summary>Case-insensitive glob match; <c>*</c> spans any run, <c>?</c> exactly one character.</summary>
    public static bool Matches(string? pattern, string? value)
    {
        if (string.IsNullOrEmpty(pattern) || string.IsNullOrEmpty(value)) return false;
        int p = 0, v = 0, star = -1, mark = 0;
        while (v < value.Length)
        {
            if (p < pattern.Length && (pattern[p] == '?' || char.ToUpperInvariant(pattern[p]) == char.ToUpperInvariant(value[v])))
            {
                p++;
                v++;
            }
            else if (p < pattern.Length && pattern[p] == '*')
            {
                star = p;
                mark = v;
                p++;
            }
            else if (star >= 0)
            {
                p = star + 1;
                mark++;
                v = mark;
            }
            else
            {
                return false;
            }
        }
        while (p < pattern.Length && pattern[p] == '*') p++;
        return p == pattern.Length;
    }

    /// <summary>
    /// Build a table from a key/value section: key is the pattern, value encodes
    /// the actions.  A key containing <c>|</c> is parsed as the composite
    /// "process-or-title|class" rule.  Empty, <c>true</c>/<c>yes</c>/<c>both</c>
    /// mean both actions; <c>false</c>/<c>no</c>/<c>0</c> disable the entry;
    /// <c>1</c>/<c>move</c> and <c>2</c>/<c>resize</c> select a single action;
    /// <c>3</c> or any other unrecognised value blocks both (fail closed).
    /// </summary>
    public static Blacklist FromIni(IReadOnlyDictionary<string, string> entries)
    {
        ArgumentNullException.ThrowIfNull(entries);
        var rules = new List<BlacklistRule>();
        foreach (KeyValuePair<string, string> pair in entries)
        {
            string pattern = pair.Key.Trim();
            if (pattern.Length == 0) continue;
            BlockedActions actions = ParseActions(pair.Value);
            if (actions == BlockedActions.None) continue;
            int bar = pattern.IndexOf('|');
            if (bar >= 0)
            {
                rules.Add(new BlacklistRule(pattern[..bar].Trim(), actions, "configured", pattern[(bar + 1)..].Trim()));
            }
            else
            {
                rules.Add(new BlacklistRule(pattern, actions, "configured"));
            }
        }
        return new Blacklist(rules);
    }

    public static BlockedActions ParseActions(string? text)
    {
        string s = (text ?? string.Empty).Trim();
        if (s.Length == 0) return BlockedActions.Both;
        if (IsWord(s, "true") || IsWord(s, "yes") || IsWord(s, "both")) return BlockedActions.Both;
        if (IsWord(s, "false") || IsWord(s, "no")) return BlockedActions.None;
        if (IsWord(s, "move")) return BlockedActions.Move;
        if (IsWord(s, "resize")) return BlockedActions.Resize;
        if (int.TryParse(s, NumberStyles.Integer, CultureInfo.InvariantCulture, out int n))
        {
            return n switch
            {
                <= 0 => BlockedActions.None,
                1 => BlockedActions.Move,
                2 => BlockedActions.Resize,
                _ => BlockedActions.Both,
            };
        }
        return BlockedActions.Both;
    }

    private static bool MatchesRule(BlacklistRule rule, string? className, string? processName, string? title)
    {
        if (!rule.IsComposite)
        {
            return AnyMatch(rule.Pattern, className) || AnyMatch(rule.Pattern, processName);
        }
        string process = processName ?? string.Empty;
        bool left = AnyMatch(rule.Pattern, process)
            || AnyMatch(rule.Pattern, StripExe(process))
            || AnyMatch(rule.Pattern, title);
        bool right = AnyMatch(rule.ClassPattern, className);
        return left && right;
    }

    /// <summary>空或 <c>*</c> 表示"任意"（旧版 <c>Wildcard</c> 的语义）；否则走 glob 匹配。</summary>
    private static bool AnyMatch(string? pattern, string? value)
    {
        string p = (pattern ?? string.Empty).Trim();
        if (p.Length == 0 || p == "*") return true;
        return Matches(p, value);
    }

    private static string StripExe(string process) =>
        process.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) ? process[..^4] : process;

    private static bool IsWord(string text, string word) =>
        string.Equals(text, word, StringComparison.OrdinalIgnoreCase);
}
