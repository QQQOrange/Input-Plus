using System;
using System.Collections.Generic;
using System.Text;

namespace InputPlus.Core.Scripting;

/// <summary>一次模式匹配的结果（0 基区间 + 捕获区间）。</summary>
internal sealed class LuaPatternMatch
{
    public int Start;
    public int End;
    public int[] CapStart = Array.Empty<int>();
    public int[] CapEnd = Array.Empty<int>();
    public int Level;
    public string Whole = "";

    public int CaptureCount => Level;
}

internal sealed class LuaPatternException : Exception
{
    public LuaPatternException(string message) : base(message) { }
}

/// <summary>
/// 字符串模式匹配：字符类（%a %d %s %w … 及其大写补集）、集合 [..]、量词 * + - ?、
/// 锚点 ^ $、捕获 (..) 与反向引用 %1..%9、%bxy 配对、%f[..] 边界。
/// 与 Lua 的模式语义保持一致（不是正则表达式）。
/// </summary>
internal static class LuaPattern
{
    private const int MaxCaptures = 32;

    public static LuaPatternMatch? Find(string s, string pattern, int init = 0)
    {
        // init 是 0 基字符偏移（调用方负责把 Lua 的 1 基位置换算过来）。
        int start = init;
        if (start < 0) start = 0;
        if (start > s.Length) return null;

        bool anchored = pattern.Length > 0 && pattern[0] == '^';
        int bodyStart = anchored ? 1 : 0;
        if (bodyStart > pattern.Length) bodyStart = pattern.Length;

        if (anchored)
        {
            var m = TryAt(s, pattern, start, bodyStart);
            return m;
        }

        for (int p = start; p <= s.Length; p++)
        {
            var m = TryAt(s, pattern, p, 0);
            if (m != null) return m;
        }
        return null;
    }

    private static LuaPatternMatch? TryAt(string s, string pattern, int start, int patternStart)
    {
        var matcher = new Matcher(s, pattern);
        int end = -1;
        if (!matcher.MatchFrom(start, patternStart, ref end)) return null;
        var m = new LuaPatternMatch
        {
            Start = start,
            End = end,
            Level = matcher.Level,
            Whole = s.Substring(start, end - start),
        };
        int n = matcher.Level;
        m.CapStart = new int[n];
        m.CapEnd = new int[n];
        Array.Copy(matcher.CapStart, m.CapStart, n);
        Array.Copy(matcher.CapEnd, m.CapEnd, n);
        return m;
    }

    /// <summary>把匹配里第 index 个捕获（0 = 整个匹配，1.. = 括号捕获）取成字符串。</summary>
    public static string CaptureText(string s, LuaPatternMatch m, int index)
    {
        if (index <= 0) return m.Whole;
        int i = index - 1;
        if (i >= m.Level) return "";
        int from = m.CapStart[i];
        int to = m.CapEnd[i];
        if (from < 0 || to < from) return "";
        return s.Substring(from, to - from);
    }

    private sealed class Matcher
    {
        private readonly string _s;
        private readonly string _p;
        public readonly int[] CapStart = new int[MaxCaptures];
        public readonly int[] CapEnd = new int[MaxCaptures];
        private int _depth;

        public int Level;

        public Matcher(string s, string p)
        {
            _s = s;
            _p = p;
            Array.Fill(CapStart, -1);
            Array.Fill(CapEnd, -1);
        }

        public bool MatchFrom(int si, int pi, ref int end)
        {
            Level = 0;
            Array.Fill(CapStart, -1);
            Array.Fill(CapEnd, -1);
            return Match(si, pi, ref end);
        }

        private int ClassEnd(int pi)
        {
            if (pi >= _p.Length) throw new LuaPatternException("模式不完整");
            char c = _p[pi];
            if (c == '%')
            {
                if (pi + 1 >= _p.Length) throw new LuaPatternException("模式以 % 结尾");
                return pi + 2;
            }
            if (c == '[')
            {
                int i = pi + 1;
                if (i < _p.Length && _p[i] == '^') i++;
                if (i < _p.Length && _p[i] == ']') i++;
                while (i < _p.Length)
                {
                    if (_p[i] == '%')
                    {
                        i += 2;
                        continue;
                    }
                    if (_p[i] == ']') return i + 1;
                    i++;
                }
                throw new LuaPatternException("模式里缺少 ]");
            }
            return pi + 1;
        }

        private static bool IsAlpha(char c) => (c >= 'a' && c <= 'z') || (c >= 'A' && c <= 'Z');
        private static bool IsDigit(char c) => c >= '0' && c <= '9';
        private static bool IsLower(char c) => c >= 'a' && c <= 'z';
        private static bool IsUpper(char c) => c >= 'A' && c <= 'Z';
        private static bool IsAlnum(char c) => IsAlpha(c) || IsDigit(c);
        private static bool IsSpace(char c) => c == ' ' || (c >= '\t' && c <= '\r');
        private static bool IsPunct(char c) => c > 32 && c < 127 && !IsAlnum(c);
        private static bool IsXDigit(char c) => IsDigit(c) || (c >= 'a' && c <= 'f') || (c >= 'A' && c <= 'F');
        private static bool IsCntrl(char c) => c < 32 || c == 127;

        private static bool MatchClass(char cl, char ch)
        {
            bool result;
            char lower = char.ToLowerInvariant(cl);
            switch (lower)
            {
                case 'a': result = IsAlpha(ch); break;
                case 'c': result = IsCntrl(ch); break;
                case 'd': result = IsDigit(ch); break;
                case 'g': result = ch > 32 && ch < 127; break;
                case 'l': result = IsLower(ch); break;
                case 'p': result = IsPunct(ch); break;
                case 's': result = IsSpace(ch); break;
                case 'u': result = IsUpper(ch); break;
                case 'w': result = IsAlnum(ch); break;
                case 'x': result = IsXDigit(ch); break;
                case 'z': result = ch == '\0'; break;
                default: return cl == ch;
            }
            return char.IsUpper(cl) ? !result : result;
        }

        private bool MatchBracketClass(char ch, int pi, int ec)
        {
            bool negate = false;
            int i = pi + 1;
            if (i < ec && _p[i] == '^')
            {
                negate = true;
                i++;
            }
            bool matched = false;
            while (i < ec)
            {
                if (_p[i] == '%' && i + 1 < ec)
                {
                    if (MatchClass(_p[i + 1], ch)) matched = true;
                    i += 2;
                }
                else if (i + 2 < ec && _p[i + 1] == '-')
                {
                    if (_p[i] <= ch && ch <= _p[i + 2]) matched = true;
                    i += 3;
                }
                else
                {
                    if (_p[i] == ch) matched = true;
                    i++;
                }
            }
            return negate ? !matched : matched;
        }

        private bool SingleMatch(char ch, int pi, int ep)
        {
            char c = _p[pi];
            if (c == '.') return true;
            if (c == '%') return MatchClass(_p[pi + 1], ch);
            if (c == '[') return MatchBracketClass(ch, pi, ep - 1);
            return c == ch;
        }

        private bool MatchBalance(int si, int pi, ref int nextSi)
        {
            if (pi + 3 >= _p.Length) throw new LuaPatternException("模式里 %b 缺少参数");
            if (si >= _s.Length || _s[si] != _p[pi + 2]) return false;
            char open = _p[pi + 2];
            char close = _p[pi + 3];
            int count = 1;
            int i = si + 1;
            while (i < _s.Length)
            {
                if (_s[i] == close)
                {
                    count--;
                    if (count == 0)
                    {
                        nextSi = i + 1;
                        return true;
                    }
                }
                else if (_s[i] == open)
                {
                    count++;
                }
                i++;
            }
            return false;
        }

        private bool Match(int si, int pi, ref int end)
        {
            if (++_depth > 400)
            {
                _depth--;
                throw new LuaPatternException("模式匹配回溯过深");
            }
            try
            {
                return MatchCore(si, pi, ref end);
            }
            finally
            {
                _depth--;
            }
        }

        private bool MatchCore(int si, int pi, ref int end)
        {
            while (pi < _p.Length)
            {
                char c = _p[pi];
                if (c == '(')
                {
                    if (pi + 1 < _p.Length && _p[pi + 1] == ')')
                    {
                        if (Level >= MaxCaptures) throw new LuaPatternException("捕获组太多");
                        int idx = Level++;
                        CapStart[idx] = si;
                        CapEnd[idx] = si;
                        if (Match(si, pi + 2, ref end)) return true;
                        Level = idx;
                        return false;
                    }
                    if (Level >= MaxCaptures) throw new LuaPatternException("捕获组太多");
                    int startIdx = Level++;
                    CapStart[startIdx] = si;
                    CapEnd[startIdx] = -1;
                    if (Match(si, pi + 1, ref end)) return true;
                    Level = startIdx;
                    return false;
                }
                if (c == ')')
                {
                    if (Level == 0) throw new LuaPatternException("模式里有不配对的 )");
                    int idx = Level - 1;
                    int oldEnd = CapEnd[idx];
                    CapEnd[idx] = si;
                    if (Match(si, pi + 1, ref end)) return true;
                    CapEnd[idx] = oldEnd;
                    return false;
                }
                if (c == '$' && pi == _p.Length - 1)
                {
                    if (si == _s.Length)
                    {
                        end = si;
                        return true;
                    }
                    return false;
                }
                if (c == '%' && pi + 1 < _p.Length)
                {
                    char n = _p[pi + 1];
                    if (n == 'b')
                    {
                        int after = 0;
                        if (!MatchBalance(si, pi, ref after)) return false;
                        si = after;
                        pi += 4;
                        continue;
                    }
                    if (n == 'f')
                    {
                        int bracket = pi + 2;
                        if (bracket >= _p.Length || _p[bracket] != '[')
                            throw new LuaPatternException("模式里 %f 后面必须是 [");
                        int ep = ClassEnd(bracket);
                        char prev = si == 0 ? '\0' : _s[si - 1];
                        char cur = si >= _s.Length ? '\0' : _s[si];
                        if (MatchBracketClass(prev, bracket, ep - 1)) return false;
                        if (!MatchBracketClass(cur, bracket, ep - 1)) return false;
                        pi = ep;
                        continue;
                    }
                    if (n >= '1' && n <= '9')
                    {
                        int idx = n - '1';
                        if (idx >= Level) throw new LuaPatternException("模式里引用了不存在的捕获");
                        int cs = CapStart[idx];
                        int ce = CapEnd[idx];
                        if (ce < 0) throw new LuaPatternException("模式里引用了未闭合的捕获");
                        int len = ce - cs;
                        if (si + len > _s.Length) return false;
                        for (int k = 0; k < len; k++)
                        {
                            if (_s[si + k] != _s[cs + k]) return false;
                        }
                        si += len;
                        pi += 2;
                        continue;
                    }
                }

                int atomEnd = ClassEnd(pi);
                char quant = atomEnd < _p.Length ? _p[atomEnd] : '\0';
                bool single = si < _s.Length && SingleMatch(_s[si], pi, atomEnd);

                if (quant == '?')
                {
                    if (single)
                    {
                        int savedLevel = Level;
                        if (Match(si + 1, atomEnd + 1, ref end)) return true;
                        Level = savedLevel;
                    }
                    pi = atomEnd + 1;
                    continue;
                }
                if (quant == '+')
                {
                    if (!single) return false;
                    return MaxExpand(si + 1, pi, atomEnd, ref end);
                }
                if (quant == '*')
                {
                    return MaxExpand(si, pi, atomEnd, ref end);
                }
                if (quant == '-')
                {
                    return MinExpand(si, pi, atomEnd, ref end);
                }

                if (!single) return false;
                si++;
                pi = atomEnd;
            }
            end = si;
            return true;
        }

        private bool MaxExpand(int si, int pi, int atomEnd, ref int end)
        {
            int count = 0;
            int i = si;
            while (i < _s.Length && SingleMatch(_s[i], pi, atomEnd))
            {
                count++;
                i++;
            }
            for (int k = count; k >= 0; k--)
            {
                int savedLevel = Level;
                int candidate = si + k;
                if (Match(candidate, atomEnd + 1, ref end)) return true;
                Level = savedLevel;
            }
            return false;
        }

        private bool MinExpand(int si, int pi, int atomEnd, ref int end)
        {
            int i = si;
            while (true)
            {
                int savedLevel = Level;
                if (Match(i, atomEnd + 1, ref end)) return true;
                Level = savedLevel;
                if (i >= _s.Length || !SingleMatch(_s[i], pi, atomEnd)) break;
                i++;
            }
            return false;
        }
    }

    /// <summary>gsub：返回替换后的字符串与替换次数。repl 返回 null 表示保留原文。</summary>
    public static string Replace(string input, string pattern, Func<LuaPatternMatch, string, string?> repl, out int count)
    {
        count = 0;
        if (pattern.Length == 0)
        {
            // 空模式：在原串每个字符边界插入一次，与 Lua 行为一致。
            var sb = new StringBuilder(input.Length + 8);
            var m = new LuaPatternMatch { Start = 0, End = 0, Whole = "" };
            for (int i = 0; i <= input.Length; i++)
            {
                var r = repl(m, "");
                if (r != null)
                {
                    sb.Append(r);
                    count++;
                }
                if (i < input.Length) sb.Append(input[i]);
            }
            return sb.ToString();
        }

        bool anchored = pattern[0] == '^';
        string body = anchored ? pattern.Substring(1) : pattern;
        var output = new StringBuilder(input.Length + 16);
        int last = 0;
        int pos = 0;
        while (pos <= input.Length && (!anchored || pos == 0))
        {
            var m = TryAt(input, body, pos, 0);
            if (m != null)
            {
                if (m.Start > last) output.Append(input, last, m.Start - last);
                var r = repl(m, input);
                if (r != null)
                {
                    output.Append(r);
                    count++;
                }
                else
                {
                    output.Append(input, m.Start, m.End - m.Start);
                }
                last = m.End;
                if (m.End == m.Start)
                {
                    if (pos < input.Length) output.Append(input[pos]);
                    pos++;
                    last = pos;
                }
                else
                {
                    pos = m.End;
                }
                if (anchored) break;
            }
            else
            {
                pos++;
            }
        }
        if (last < input.Length) output.Append(input, last, input.Length - last);
        return output.ToString();
    }
}
