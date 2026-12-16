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

/// <summary>One blacklist pattern with the actions it blocks and its rationale.</summary>
public sealed record BlacklistRule(string Pattern, BlockedActions Actions = BlockedActions.Both, string Reason = "");

/// <summary>
/// Window exclusion table keyed by class name or process name.  Patterns are
/// case-insensitive globs (<c>*</c> any run, <c>?</c> one character).  The
/// built-in table only lists operating-system shell surfaces whose own window
/// classes are publicly documented and that must never be moved or resized.
/// </summary>
public sealed class Blacklist
{
    private readonly BlacklistRule[] _rules;

    public Blacklist(IEnumerable<BlacklistRule> rules)
    {
        ArgumentNullException.ThrowIfNull(rules);
        _rules = rules
            .Where(r => r is not null && !string.IsNullOrWhiteSpace(r.Pattern) && r.Actions != BlockedActions.None)
            .ToArray();
    }

    public static IReadOnlyList<BlacklistRule> DefaultRules { get; } = new[]
    {
        new BlacklistRule("Progman", BlockedActions.Both, "desktop program manager"),
        new BlacklistRule("Worker*", BlockedActions.Both, "desktop wallpaper host"),
        new BlacklistRule("Shell_TrayWnd", BlockedActions.Both, "primary taskbar"),
        new BlacklistRule("Shell_SecondaryTrayWnd", BlockedActions.Both, "secondary taskbar"),
        new BlacklistRule("MultitaskingViewFrame", BlockedActions.Both, "task view surface"),
    };

    public static Blacklist Default { get; } = new(DefaultRules);

    public IReadOnlyList<BlacklistRule> Rules => _rules;

    public int Count => _rules.Length;

    public bool IsBlocked(string? className, string? processName, BlockedActions action) =>
        IsBlocked(className, processName, action, out _);

    public bool IsBlocked(string? className, string? processName, BlockedActions action, out BlacklistRule? match)
    {
        for (int i = 0; i < _rules.Length; i++)
        {
            BlacklistRule rule = _rules[i];
            if ((rule.Actions & action) == 0) continue;
            if (Matches(rule.Pattern, className) || Matches(rule.Pattern, processName))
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
    /// the actions.  Empty, <c>true</c>/<c>yes</c>/<c>both</c> mean both actions;
    /// <c>false</c>/<c>no</c>/<c>0</c> disable the entry; <c>1</c>/<c>move</c> and
    /// <c>2</c>/<c>resize</c> select a single action; <c>3</c> or any other
    /// unrecognised value blocks both (fail closed).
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
            rules.Add(new BlacklistRule(pattern, actions, "configured"));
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

    private static bool IsWord(string text, string word) =>
        string.Equals(text, word, StringComparison.OrdinalIgnoreCase);
}
