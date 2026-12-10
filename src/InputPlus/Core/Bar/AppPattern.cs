using System;
using System.Collections.Generic;

namespace InputPlus.Core.Bar;

/// <summary>
/// 「按应用绑定」的**模式匹配**：精确名，或者带 <c>*</c> 的通配串。
///
/// 为什么单独抽出来：横条（<see cref="BarAppRule"/>）与网格页（<see cref="GridAppRule"/>）
/// 用的是**同一条取值链**，只有"命中的规则里取哪个字段"不同。把匹配与优先级放在一处，
/// 两边的"没配 / 配了被清空 / 校验失败"才会表现一致 —— 这也是 Quick Achieve 的做法
/// （Rust 侧 <c>config::resolve_bar</c> / <c>config::resolve_grid_page</c> 共用一套）。
///
/// 优先级照 Quick Achieve 原文，一条都不放宽：
///   **精确 &gt; 通配；同为通配时模式更长（字面字符更多）的优先；仍并列时先配的优先。**
///
/// 最后那条和旧版行为不同（旧版是"后加的优先"）：旧版只支持精确匹配，
/// 同名规则重复添加时会拿最后一条；现在按"先配的优先"统一 ——
/// 否则通配之间并列时的结果取决于列表顺序，用户改不出来也说不清。
/// </summary>
internal static class AppPattern
{
    /// <summary>这个模式里有 <c>*</c> 吗（空串不算）。</summary>
    internal static bool HasWildcard(string? pattern)
        => !string.IsNullOrEmpty(pattern) && pattern.IndexOf('*') >= 0;

    /// <summary>
    /// 全串匹配，大小写不敏感，<c>*</c> 匹配任意长度（含 0 个字符）。
    ///
    /// 用双指针 + 记住最近一个 <c>*</c> 的位置来回溯，不递归、不进正则 ——
    /// 这个函数在"每次弹横条 / 开网格页"的路径上，用户填的模式长度不受控
    /// （粘贴一整行进去也不会栈溢出）。
    /// </summary>
    internal static bool Matches(string? pattern, string? app)
    {
        string p = pattern ?? "";
        string s = app ?? "";
        if (p.Length == 0) return false;

        /* 空应用名 = **拿不到前台进程**（SystemSettings.exe、反作弊、UWP 壳都会拒绝查）。
         * 这时候任何规则都不该命中，包括单独的 `*` —— 否则一条 `*` 规则会把
         * "读不出应用名"的窗口全都当成它，用户会看到横条在某些窗口里莫名其妙
         * 换了内容，而且越查越像随机。宁可落回默认，也不要猜。 */
        if (s.Length == 0) return false;

        if (!HasWildcard(p)) return string.Equals(p, s, StringComparison.OrdinalIgnoreCase);

        int pi = 0, si = 0;
        int star = -1, mark = 0;

        while (si < s.Length)
        {
            if (pi < p.Length && Same(p[pi], s[si]))
            {
                pi++;
                si++;
            }
            else if (pi < p.Length && p[pi] == '*')
            {
                star = pi++;      /* 先让这个 * 什么都不匹配 */
                mark = si;
            }
            else if (star >= 0)
            {
                /* 回溯：让那个 * 多吃一个字符再试。 */
                pi = star + 1;
                si = ++mark;
            }
            else
            {
                return false;
            }
        }

        /* 模式尾巴上剩下的 * 可以匹配空串，其余字符不行。 */
        while (pi < p.Length && p[pi] == '*') pi++;
        return pi == p.Length;
    }

    private static bool Same(char a, char b)
        => a == b || char.ToLowerInvariant(a) == char.ToLowerInvariant(b);

    /// <summary>
    /// 特异度：越大越优先。精确匹配给 <see cref="int.MaxValue"/>，
    /// 通配按**字面字符数**算（<c>*chrome*</c> = 6，比 <c>*ch*</c> = 2 更具体）。
    ///
    /// 用字面字符数而不是整串长度：<c>a*b*c*d</c> 与 <c>abcd*</c> 长度相同，
    /// 但后者能命中的范围明显更窄。
    /// </summary>
    internal static int Specificity(string? pattern)
    {
        string p = pattern ?? "";
        if (p.Length == 0) return -1;
        if (!HasWildcard(p)) return int.MaxValue;

        int literal = 0;
        foreach (char c in p)
        {
            if (c != '*') literal++;
        }
        return literal;
    }

    /// <summary>
    /// 按上面的优先级从一串规则里挑一条命中的；没有就返回 <c>null</c>。
    ///
    /// <paramref name="patternOf"/> 取规则里的模式串（调用方负责先规整），
    /// <paramref name="app"/> 是**已经规整过**的当前前台 exe 名。
    /// 并列（同特异度）时不覆盖已有命中 —— 于是"先配的优先"是自然结果。
    /// </summary>
    internal static T? Choose<T>(IReadOnlyList<T>? rules, Func<T, string?> patternOf, string? app)
        where T : class
    {
        if (rules == null || rules.Count == 0) return null;

        string want = app ?? "";
        if (want.Length == 0) return null;

        T? best = null;
        int bestScore = -1;

        foreach (T rule in rules)
        {
            if (rule == null) continue;

            string? pattern = patternOf(rule);
            if (string.IsNullOrEmpty(pattern)) continue;
            if (!Matches(pattern, want)) continue;

            int score = Specificity(pattern);
            if (score > bestScore)
            {
                best = rule;
                bestScore = score;
            }
        }

        return best;
    }
}
