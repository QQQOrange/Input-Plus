using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text;

namespace InputPlus.Core.Scripting;

/// <summary>
/// 内置标准库子集：基础函数、string（含 Lua 模式匹配）、table、math。
/// 有意不提供 os / io / dofile / loadfile / require / load：脚本只能通过 ip.* 接触外部能力。
/// </summary>
internal static class LuaStdLib
{
    private static LuaValue Fn(string name, Func<LuaVm, LuaValue[], LuaValue[]> body)
        => LuaValue.FromFunction(new NativeLuaFunction(name, body));

    private static LuaValue Arg(LuaValue[] args, int i) => i >= 0 && i < args.Length ? args[i] : LuaValue.Nil;

    private static string TypeOf(LuaValue[] args, int i) => Arg(args, i).TypeName;

    private static LuaTable RequireTable(LuaVm vm, LuaValue[] args, int i, string fn)
    {
        LuaValue v = Arg(args, i);
        if (v.Kind != LuaKind.Table)
            throw new LuaRuntimeException($"bad argument #{i + 1} to '{fn}' (table expected, got {v.TypeName})");
        return v.AsTable;
    }

    private static string RequireString(LuaValue[] args, int i, string fn)
    {
        LuaValue v = Arg(args, i);
        if (v.Kind == LuaKind.String) return v.AsString;
        if (v.Kind == LuaKind.Number) return v.Display();
        throw new LuaRuntimeException($"bad argument #{i + 1} to '{fn}' (string expected, got {v.TypeName})");
    }

    private static double RequireNumber(LuaVm vm, LuaValue[] args, int i, string fn)
    {
        LuaValue v = Arg(args, i);
        if (v.TryNumber(out double d)) return d;
        throw new LuaRuntimeException($"bad argument #{i + 1} to '{fn}' (number expected, got {v.TypeName})");
    }

    private static int OptInt(LuaValue[] args, int i, int def, string fn)
    {
        LuaValue v = Arg(args, i);
        if (v.IsNil) return def;
        if (v.TryNumber(out double d)) return (int)Math.Truncate(d);
        throw new LuaRuntimeException($"bad argument #{i + 1} to '{fn}' (number expected, got {v.TypeName})");
    }

    private static int PosRelat(int pos, int len)
    {
        if (pos >= 0) return pos;
        if (-pos > len) return 0;
        return len + pos + 1;
    }

    public static void Install(LuaVm vm, Action<string>? print)
    {
        vm.Print = print;

        vm.SetGlobal("print", Fn("print", (v, args) =>
        {
            var parts = new string[args.Length];
            for (int i = 0; i < args.Length; i++) parts[i] = args[i].Display();
            v.Print?.Invoke(string.Join("\t", parts));
            return Array.Empty<LuaValue>();
        }));

        vm.SetGlobal("tostring", Fn("tostring", (v, args) => new[] { LuaValue.FromString(Arg(args, 0).Display()) }));
        vm.SetGlobal("type", Fn("type", (v, args) => new[] { LuaValue.FromString(TypeOf(args, 0)) }));

        vm.SetGlobal("tonumber", Fn("tonumber", (v, args) =>
        {
            LuaValue val = Arg(args, 0);
            LuaValue baseVal = Arg(args, 1);
            if (baseVal.IsNil)
            {
                if (val.Kind == LuaKind.Number) return new[] { val };
                if (val.Kind == LuaKind.String && val.TryNumber(out double n)) return new[] { LuaValue.FromNumber(n) };
                return new[] { LuaValue.Nil };
            }
            if (val.Kind != LuaKind.String)
                throw new LuaRuntimeException($"bad argument #1 to 'tonumber' (string expected, got {val.TypeName})");
            int b = (int)RequireNumber(v, args, 1, "tonumber");
            if (b < 2 || b > 36) throw new LuaRuntimeException("bad argument #2 to 'tonumber' (base out of range)");
            string text = val.AsString.Trim();
            bool neg = false;
            if (text.StartsWith("-", StringComparison.Ordinal)) { neg = true; text = text.Substring(1); }
            else if (text.StartsWith("+", StringComparison.Ordinal)) text = text.Substring(1);
            if (text.Length == 0) return new[] { LuaValue.Nil };
            double acc = 0;
            foreach (char c in text)
            {
                int d = char.IsDigit(c) ? c - '0' : char.ToLowerInvariant(c) - 'a' + 10;
                if (d < 0 || d >= b) return new[] { LuaValue.Nil };
                acc = acc * b + d;
            }
            return new[] { LuaValue.FromNumber(neg ? -acc : acc) };
        }));

        vm.SetGlobal("next", Fn("next", NextImpl));

        vm.SetGlobal("pairs", Fn("pairs", (v, args) =>
        {
            LuaTable t = RequireTable(v, args, 0, "pairs");
            return new[]
            {
                Fn("next", NextImpl),
                LuaValue.FromTable(t),
                LuaValue.Nil,
            };
        }));

        vm.SetGlobal("ipairs", Fn("ipairs", (v, args) =>
        {
            LuaTable t = RequireTable(v, args, 0, "ipairs");
            LuaValue iter = Fn("ipairs_iter", (v2, a) =>
            {
                LuaValue tableVal = Arg(a, 0);
                if (tableVal.Kind != LuaKind.Table) return Array.Empty<LuaValue>();
                double index = Arg(a, 1).TryNumber(out double d) ? d : 0;
                int nextIndex = (int)index + 1;
                LuaValue item = tableVal.AsTable.Get(LuaValue.FromNumber(nextIndex));
                if (item.IsNil) return Array.Empty<LuaValue>();
                return new[] { LuaValue.FromNumber(nextIndex), item };
            });
            return new[] { iter, LuaValue.FromTable(t), LuaValue.FromNumber(0) };
        }));

        vm.SetGlobal("select", Fn("select", (v, args) =>
        {
            if (args.Length == 0) throw new LuaRuntimeException("bad argument #1 to 'select'");
            if (args[0].Kind == LuaKind.String && args[0].AsString == "#")
                return new[] { LuaValue.FromNumber(args.Length - 1) };
            if (!args[0].TryNumber(out double d))
                throw new LuaRuntimeException("bad argument #1 to 'select' (number expected)");
            int n = (int)d;
            int count = args.Length - 1;
            if (n < 0) n = count + n + 1;
            if (n < 1) throw new LuaRuntimeException("bad argument #1 to 'select' (index out of range)");
            if (n > count) return Array.Empty<LuaValue>();
            var result = new LuaValue[count - n + 1];
            Array.Copy(args, n, result, 0, result.Length);
            return result;
        }));

        vm.SetGlobal("error", Fn("error", (v, args) =>
        {
            LuaValue msg = Arg(args, 0);
            string text = msg.Kind == LuaKind.String ? msg.AsString : msg.Display();
            throw new LuaRuntimeException(text.Length == 0 ? "脚本主动报错" : text);
        }));

        vm.SetGlobal("assert", Fn("assert", (v, args) =>
        {
            if (Arg(args, 0).Truthy) return args;
            LuaValue msg = Arg(args, 1);
            string text = msg.IsNil ? "assertion failed!" : (msg.Kind == LuaKind.String ? msg.AsString : msg.Display());
            throw new LuaRuntimeException(text);
        }));

        vm.SetGlobal("pcall", Fn("pcall", (v, args) =>
        {
            if (args.Length == 0) throw new LuaRuntimeException("bad argument #1 to 'pcall' (value expected)");
            var callArgs = new LuaValue[args.Length - 1];
            Array.Copy(args, 1, callArgs, 0, callArgs.Length);
            try
            {
                LuaValue[] r = v.CallValue(args[0], callArgs);
                var outValues = new LuaValue[r.Length + 1];
                outValues[0] = LuaValue.True;
                Array.Copy(r, 0, outValues, 1, r.Length);
                return outValues;
            }
            catch (LuaRuntimeException ex)
            {
                return new[] { LuaValue.False, LuaValue.FromString(ex.Message) };
            }
            catch (LuaPatternException ex)
            {
                return new[] { LuaValue.False, LuaValue.FromString(ex.Message) };
            }
        }));

        vm.SetGlobal("unpack", Fn("unpack", (v, args) =>
        {
            LuaTable t = RequireTable(v, args, 0, "unpack");
            int i = OptInt(args, 1, 1, "unpack");
            int j = OptInt(args, 2, t.Length(), "unpack");
            if (i > j) return Array.Empty<LuaValue>();
            var list = new List<LuaValue>(j - i + 1);
            for (int k = i; k <= j; k++) list.Add(t.Get(LuaValue.FromNumber(k)));
            return list.ToArray();
        }));

        vm.SetGlobal("string", LuaValue.FromTable(BuildStringLib()));
        vm.SetGlobal("table", LuaValue.FromTable(BuildTableLib()));
        vm.SetGlobal("math", LuaValue.FromTable(BuildMathLib()));
    }

    private static LuaValue[] NextImpl(LuaVm vm, LuaValue[] args)
    {
        LuaTable t = RequireTable(vm, args, 0, "next");
        LuaValue key = Arg(args, 1);
        if (t.Next(key, out LuaValue nk, out LuaValue nv)) return new[] { nk, nv };
        return new[] { LuaValue.Nil };
    }

    private static LuaValue[] MatchValues(string s, LuaPatternMatch m)
    {
        if (m.Level > 0)
        {
            var caps = new LuaValue[m.Level];
            for (int i = 0; i < m.Level; i++)
                caps[i] = LuaValue.FromString(LuaPattern.CaptureText(s, m, i + 1));
            return caps;
        }
        return new[] { LuaValue.FromString(m.Whole) };
    }

    private static int LuaInitToOffset(LuaValue init, int len)
    {
        if (!init.TryNumber(out double d)) return 0;
        int pos = (int)Math.Truncate(d);
        if (pos > 0) return pos - 1;
        if (pos == 0) return 0;
        int off = len + pos;
        return off < 0 ? 0 : off;
    }

    private static LuaTable BuildStringLib()
    {
        var lib = new LuaTable();
        void Add(string name, Func<LuaVm, LuaValue[], LuaValue[]> body) => lib.SetString(name, Fn(name, body));

        Add("len", (v, args) => new[] { LuaValue.FromNumber(RequireString(args, 0, "len").Length) });
        Add("upper", (v, args) => new[] { LuaValue.FromString(RequireString(args, 0, "upper").ToUpperInvariant()) });
        Add("lower", (v, args) => new[] { LuaValue.FromString(RequireString(args, 0, "lower").ToLowerInvariant()) });
        Add("reverse", (v, args) =>
        {
            char[] chars = RequireString(args, 0, "reverse").ToCharArray();
            Array.Reverse(chars);
            return new[] { LuaValue.FromString(new string(chars)) };
        });
        Add("rep", (v, args) =>
        {
            string s = RequireString(args, 0, "rep");
            int n = OptInt(args, 1, 0, "rep");
            string sep = Arg(args, 2).IsNil ? "" : RequireString(args, 2, "rep");
            if (n <= 0) return new[] { LuaValue.FromString("") };
            var sb = new StringBuilder(s.Length * n + sep.Length * (n - 1));
            for (int i = 0; i < n; i++)
            {
                if (i > 0) sb.Append(sep);
                sb.Append(s);
            }
            return new[] { LuaValue.FromString(sb.ToString()) };
        });
        Add("sub", (v, args) =>
        {
            string s = RequireString(args, 0, "sub");
            int len = s.Length;
            int i = PosRelat(OptInt(args, 1, 1, "sub"), len);
            int j = PosRelat(OptInt(args, 2, -1, "sub"), len);
            if (i < 1) i = 1;
            if (j > len) j = len;
            if (i > j) return new[] { LuaValue.FromString("") };
            return new[] { LuaValue.FromString(s.Substring(i - 1, j - i + 1)) };
        });
        Add("byte", (v, args) =>
        {
            string s = RequireString(args, 0, "byte");
            int i = PosRelat(OptInt(args, 1, 1, "byte"), s.Length);
            int j = PosRelat(OptInt(args, 2, i, "byte"), s.Length);
            if (i < 1) i = 1;
            if (j > s.Length) j = s.Length;
            if (i > j) return Array.Empty<LuaValue>();
            var vals = new LuaValue[j - i + 1];
            for (int k = i; k <= j; k++) vals[k - i] = LuaValue.FromNumber(s[k - 1]);
            return vals;
        });
        Add("char", (v, args) =>
        {
            var sb = new StringBuilder(args.Length);
            foreach (LuaValue a in args)
            {
                if (!a.TryNumber(out double d)) throw new LuaRuntimeException("bad argument to 'char' (number expected)");
                int code = (int)d;
                if (code < 0 || code > 0x10FFFF) throw new LuaRuntimeException("bad argument to 'char' (value out of range)");
                sb.Append(char.ConvertFromUtf32(code));
            }
            return new[] { LuaValue.FromString(sb.ToString()) };
        });
        Add("format", FormatImpl);

        Add("find", (v, args) =>
        {
            string s = RequireString(args, 0, "find");
            string pat = RequireString(args, 1, "find");
            int init = LuaInitToOffset(Arg(args, 2), s.Length);
            bool plain = Arg(args, 3).Truthy;
            if (plain || !HasPatternMagic(pat))
            {
                if (init > s.Length) return new[] { LuaValue.Nil };
                int at = s.IndexOf(pat, init, StringComparison.Ordinal);
                if (at < 0) return new[] { LuaValue.Nil };
                return new[] { LuaValue.FromNumber(at + 1), LuaValue.FromNumber(at + pat.Length) };
            }
            LuaPatternMatch? m = LuaPattern.Find(s, pat, init);
            if (m == null) return new[] { LuaValue.Nil };
            var result = new List<LuaValue> { LuaValue.FromNumber(m.Start + 1), LuaValue.FromNumber(m.End) };
            for (int i = 0; i < m.Level; i++)
                result.Add(LuaValue.FromString(LuaPattern.CaptureText(s, m, i + 1)));
            return result.ToArray();
        });

        Add("match", (v, args) =>
        {
            string s = RequireString(args, 0, "match");
            string pat = RequireString(args, 1, "match");
            int init = LuaInitToOffset(Arg(args, 2), s.Length);
            LuaPatternMatch? m = LuaPattern.Find(s, pat, init);
            if (m == null) return new[] { LuaValue.Nil };
            return MatchValues(s, m);
        });

        Add("gmatch", (v, args) =>
        {
            string s = RequireString(args, 0, "gmatch");
            string pat = RequireString(args, 1, "gmatch");
            int pos = 0;
            bool anchored = pat.Length > 0 && pat[0] == '^';
            LuaValue iter = Fn("gmatch_iter", (v2, a) =>
            {
                if (pos > s.Length) return Array.Empty<LuaValue>();
                if (anchored && pos > 0) return Array.Empty<LuaValue>();
                LuaPatternMatch? m = LuaPattern.Find(s, pat, pos);
                if (m == null)
                {
                    pos = s.Length + 1;
                    return Array.Empty<LuaValue>();
                }
                pos = m.End == m.Start ? m.End + 1 : m.End;
                return MatchValues(s, m);
            });
            return new[] { iter };
        });

        Add("gsub", (v, args) =>
        {
            string s = RequireString(args, 0, "gsub");
            string pat = RequireString(args, 1, "gsub");
            LuaValue repl = Arg(args, 2);
            if (repl.IsNil) throw new LuaRuntimeException("bad argument #3 to 'gsub' (string/function/table expected)");
            bool replIsString = repl.Kind == LuaKind.String || repl.Kind == LuaKind.Number;
            bool replIsFunc = repl.Kind == LuaKind.Function;
            bool replIsTable = repl.Kind == LuaKind.Table;
            if (!replIsString && !replIsFunc && !replIsTable)
                throw new LuaRuntimeException("bad argument #3 to 'gsub' (string/function/table expected, got " + repl.TypeName + ")");
            string text = LuaPattern.Replace(s, pat, (m, input) =>
            {
                if (replIsString)
                {
                    string r = repl.Display();
                    var sb = new StringBuilder(r.Length);
                    for (int i = 0; i < r.Length; i++)
                    {
                        char c = r[i];
                        if (c != '%' || i + 1 >= r.Length)
                        {
                            sb.Append(c);
                            continue;
                        }
                        char n = r[++i];
                        if (n == '%')
                        {
                            sb.Append('%');
                        }
                        else if (n >= '0' && n <= '9')
                        {
                            int idx = n - '0';
                            if (idx == 0) sb.Append(m.Whole);
                            else if (idx <= m.Level) sb.Append(LuaPattern.CaptureText(input, m, idx));
                            else throw new LuaRuntimeException($"invalid capture index %{idx}");
                        }
                        else
                        {
                            throw new LuaRuntimeException($"invalid use of '%' in replacement string");
                        }
                    }
                    return sb.ToString();
                }
                if (replIsTable)
                {
                    LuaValue key = m.Level > 0
                        ? LuaValue.FromString(LuaPattern.CaptureText(input, m, 1))
                        : LuaValue.FromString(m.Whole);
                    LuaValue val = repl.AsTable.Get(key);
                    if (val.IsNil || (val.Kind == LuaKind.Bool && !val.Bool)) return null;
                    if (val.Kind == LuaKind.String || val.Kind == LuaKind.Number) return val.Display();
                    throw new LuaRuntimeException("invalid replacement value (a " + val.TypeName + ")");
                }
                LuaValue[] callArgs = m.Level > 0
                    ? MatchValues(input, m)
                    : new[] { LuaValue.FromString(m.Whole) };
                LuaValue[] res = v.CallValue(repl, callArgs);
                LuaValue first = res.Length > 0 ? res[0] : LuaValue.Nil;
                if (first.IsNil || (first.Kind == LuaKind.Bool && !first.Bool)) return null;
                if (first.Kind == LuaKind.String || first.Kind == LuaKind.Number) return first.Display();
                throw new LuaRuntimeException("invalid replacement value (a " + first.TypeName + ")");
            }, out int count);
            return new[] { LuaValue.FromString(text), LuaValue.FromNumber(count) };
        });

        return lib;
    }

    private static bool HasPatternMagic(string pat)
    {
        for (int i = 0; i < pat.Length; i++)
        {
            char c = pat[i];
            if (c == '%' && i + 1 < pat.Length) return true;
            if ("^$*+?.([-".IndexOf(c) >= 0) return true;
        }
        return false;
    }

    private static LuaValue[] FormatImpl(LuaVm vm, LuaValue[] args)
    {
        string fmt = RequireString(args, 0, "format");
        var sb = new StringBuilder();
        int argIndex = 1;
        int i = 0;
        while (i < fmt.Length)
        {
            char c = fmt[i++];
            if (c != '%')
            {
                sb.Append(c);
                continue;
            }
            if (i >= fmt.Length) throw new LuaRuntimeException("invalid option '%' to 'format'");
            if (fmt[i] == '%')
            {
                sb.Append('%');
                i++;
                continue;
            }
            bool leftAlign = false;
            bool plus = false;
            bool space = false;
            bool zeroPad = false;
            while (i < fmt.Length)
            {
                char f = fmt[i];
                if (f == '-') leftAlign = true;
                else if (f == '+') plus = true;
                else if (f == ' ') space = true;
                else if (f == '0') zeroPad = true;
                else if (f == '#') { }
                else break;
                i++;
            }
            int width = 0;
            while (i < fmt.Length && char.IsDigit(fmt[i]))
            {
                width = width * 10 + (fmt[i] - '0');
                i++;
            }
            int precision = -1;
            if (i < fmt.Length && fmt[i] == '.')
            {
                i++;
                precision = 0;
                while (i < fmt.Length && char.IsDigit(fmt[i]))
                {
                    precision = precision * 10 + (fmt[i] - '0');
                    i++;
                }
            }
            if (i >= fmt.Length) throw new LuaRuntimeException("invalid option to 'format'");
            char spec = fmt[i++];
            LuaValue value = Arg(args, argIndex++);
            string text;
            switch (spec)
            {
                case 's':
                {
                    text = value.IsNil ? "nil" : value.Display();
                    if (precision >= 0 && text.Length > precision) text = text.Substring(0, precision);
                    break;
                }
                case 'q':
                {
                    text = QuoteLuaString(value.Kind == LuaKind.String ? value.AsString : value.Display());
                    break;
                }
                case 'd':
                case 'i':
                {
                    if (!value.TryNumber(out double d)) throw new LuaRuntimeException($"bad argument #{argIndex} to 'format' (number expected, got {value.TypeName})");
                    long n = (long)Math.Truncate(d);
                    string digits = Math.Abs(n).ToString(CultureInfo.InvariantCulture);
                    if (precision > digits.Length) digits = digits.PadLeft(precision, '0');
                    string sign = n < 0 ? "-" : plus ? "+" : space ? " " : "";
                    if (n == 0 && precision == 0) digits = "";
                    text = sign + digits;
                    if (zeroPad && width > text.Length && !leftAlign)
                        text = sign + digits.PadLeft(width - sign.Length, '0');
                    break;
                }
                case 'u':
                {
                    if (!value.TryNumber(out double d)) throw new LuaRuntimeException($"bad argument #{argIndex} to 'format' (number expected)");
                    text = ((ulong)(long)Math.Truncate(d)).ToString(CultureInfo.InvariantCulture);
                    break;
                }
                case 'x':
                case 'X':
                case 'o':
                {
                    if (!value.TryNumber(out double d)) throw new LuaRuntimeException($"bad argument #{argIndex} to 'format' (number expected)");
                    long n = (long)Math.Truncate(d);
                    if (spec == 'o')
                    {
                        text = Convert.ToString(n, 8);
                    }
                    else
                    {
                        text = ((ulong)n).ToString(spec == 'x' ? "x" : "X", CultureInfo.InvariantCulture);
                    }
                    break;
                }
                case 'c':
                {
                    if (!value.TryNumber(out double d)) throw new LuaRuntimeException($"bad argument #{argIndex} to 'format' (number expected)");
                    text = ((char)(int)Math.Truncate(d)).ToString();
                    break;
                }
                case 'f':
                case 'F':
                case 'e':
                case 'E':
                case 'g':
                case 'G':
                {
                    if (!value.TryNumber(out double d)) throw new LuaRuntimeException($"bad argument #{argIndex} to 'format' (number expected)");
                    int prec = precision >= 0 ? precision : 6;
                    if (spec == 'f' || spec == 'F') text = d.ToString("F" + prec.ToString(CultureInfo.InvariantCulture), CultureInfo.InvariantCulture);
                    else if (spec == 'e' || spec == 'E') text = d.ToString((spec == 'e' ? "e" : "E") + prec.ToString(CultureInfo.InvariantCulture), CultureInfo.InvariantCulture);
                    else text = d.ToString((spec == 'g' ? "g" : "G") + (prec == 0 ? 1 : prec).ToString(CultureInfo.InvariantCulture), CultureInfo.InvariantCulture);
                    if (plus && d >= 0) text = "+" + text;
                    break;
                }
                default:
                    throw new LuaRuntimeException($"invalid conversion '%{spec}' to 'format'");
            }
            if (width > text.Length)
            {
                if (leftAlign) text = text.PadRight(width);
                else if (zeroPad && (spec == 'd' || spec == 'i' || spec == 'u' || spec == 'x' || spec == 'X' || spec == 'o' || spec == 'f' || spec == 'F'))
                    text = text.PadLeft(width, '0');
                else text = text.PadLeft(width);
            }
            sb.Append(text);
        }
        return new[] { LuaValue.FromString(sb.ToString()) };
    }

    private static string QuoteLuaString(string s)
    {
        var sb = new StringBuilder(s.Length + 2);
        sb.Append('"');
        foreach (char c in s)
        {
            switch (c)
            {
                case '"': sb.Append("\\\""); break;
                case '\\': sb.Append("\\\\"); break;
                case '\n': sb.Append("\\n"); break;
                case '\r': sb.Append("\\r"); break;
                case '\t': sb.Append("\\t"); break;
                case '\0': sb.Append("\\0"); break;
                default:
                    if (c < 32 || c == 127) sb.Append("\\").Append((int)c);
                    else sb.Append(c);
                    break;
            }
        }
        sb.Append('"');
        return sb.ToString();
    }

    private static LuaTable BuildTableLib()
    {
        var lib = new LuaTable();
        void Add(string name, Func<LuaVm, LuaValue[], LuaValue[]> body) => lib.SetString(name, Fn(name, body));

        Add("insert", (v, args) =>
        {
            LuaTable t = RequireTable(v, args, 0, "insert");
            int len = t.Length();
            int pos;
            LuaValue value;
            if (args.Length == 2)
            {
                pos = len + 1;
                value = args[1];
            }
            else if (args.Length >= 3)
            {
                if (!args[1].TryNumber(out double d))
                    throw new LuaRuntimeException("bad argument #2 to 'insert' (number expected)");
                pos = (int)Math.Truncate(d);
                value = args[2];
                if (pos < 1 || pos > len + 1)
                    throw new LuaRuntimeException("bad argument #2 to 'insert' (position out of bounds)");
            }
            else
            {
                throw new LuaRuntimeException("wrong number of arguments to 'insert'");
            }
            for (int k = len; k >= pos; k--)
                t.Set(LuaValue.FromNumber(k + 1), t.Get(LuaValue.FromNumber(k)));
            t.Set(LuaValue.FromNumber(pos), value);
            return Array.Empty<LuaValue>();
        });

        Add("remove", (v, args) =>
        {
            LuaTable t = RequireTable(v, args, 0, "remove");
            int len = t.Length();
            if (len == 0) return new[] { LuaValue.Nil };
            int pos = OptInt(args, 1, len, "remove");
            if (pos < 1 || pos > len)
                throw new LuaRuntimeException("bad argument #2 to 'remove' (position out of bounds)");
            LuaValue removed = t.Get(LuaValue.FromNumber(pos));
            for (int k = pos; k < len; k++)
                t.Set(LuaValue.FromNumber(k), t.Get(LuaValue.FromNumber(k + 1)));
            t.Set(LuaValue.FromNumber(len), LuaValue.Nil);
            return new[] { removed };
        });

        Add("concat", (v, args) =>
        {
            LuaTable t = RequireTable(v, args, 0, "concat");
            string sep = Arg(args, 1).IsNil ? "" : RequireString(args, 1, "concat");
            int i = OptInt(args, 2, 1, "concat");
            int j = OptInt(args, 3, t.Length(), "concat");
            var sb = new StringBuilder();
            for (int k = i; k <= j; k++)
            {
                LuaValue item = t.Get(LuaValue.FromNumber(k));
                if (item.Kind != LuaKind.String && item.Kind != LuaKind.Number)
                    throw new LuaRuntimeException($"invalid value ({item.TypeName}) at index {k} in table for 'concat'");
                if (k > i) sb.Append(sep);
                sb.Append(item.Display());
            }
            return new[] { LuaValue.FromString(sb.ToString()) };
        });

        Add("sort", (v, args) =>
        {
            LuaTable t = RequireTable(v, args, 0, "sort");
            int len = t.Length();
            if (len <= 1) return Array.Empty<LuaValue>();
            var list = new List<LuaValue>(len);
            for (int k = 1; k <= len; k++) list.Add(t.Get(LuaValue.FromNumber(k)));
            LuaValue comp = Arg(args, 1);
            bool Less(LuaValue a, LuaValue b)
            {
                if (!comp.IsNil)
                {
                    if (comp.Kind != LuaKind.Function)
                        throw new LuaRuntimeException("bad argument #2 to 'sort' (function expected, got " + comp.TypeName + ")");
                    return v.CallSingle(comp, a, b).Truthy;
                }
                if (a.Kind == LuaKind.Number && b.Kind == LuaKind.Number) return a.Number < b.Number;
                if (a.Kind == LuaKind.String && b.Kind == LuaKind.String) return string.CompareOrdinal(a.AsString, b.AsString) < 0;
                throw new LuaRuntimeException($"attempt to compare {a.TypeName} with {b.TypeName}");
            }
            // 归并排序：比较函数由脚本提供时保持 O(n log n)，避免大列表卡住。
            var buffer = new LuaValue[len];
            void MergeSort(int lo, int hi)
            {
                if (hi - lo <= 1) return;
                int mid = (lo + hi) / 2;
                MergeSort(lo, mid);
                MergeSort(mid, hi);
                int a = lo, b = mid, k = lo;
                while (a < mid && b < hi)
                {
                    if (Less(list[b], list[a])) buffer[k++] = list[b++];
                    else buffer[k++] = list[a++];
                }
                while (a < mid) buffer[k++] = list[a++];
                while (b < hi) buffer[k++] = list[b++];
                for (int x = lo; x < hi; x++) list[x] = buffer[x];
            }
            MergeSort(0, len);
            for (int k = 0; k < len; k++) t.Set(LuaValue.FromNumber(k + 1), list[k]);
            return Array.Empty<LuaValue>();
        });

        return lib;
    }

    private static LuaTable BuildMathLib()
    {
        var lib = new LuaTable();
        void Add(string name, Func<LuaVm, LuaValue[], LuaValue[]> body) => lib.SetString(name, Fn(name, body));

        Add("abs", (v, args) => new[] { LuaValue.FromNumber(Math.Abs(RequireNumber(v, args, 0, "abs"))) });
        Add("floor", (v, args) => new[] { LuaValue.FromNumber(Math.Floor(RequireNumber(v, args, 0, "floor"))) });
        Add("ceil", (v, args) => new[] { LuaValue.FromNumber(Math.Ceiling(RequireNumber(v, args, 0, "ceil"))) });
        Add("sqrt", (v, args) => new[] { LuaValue.FromNumber(Math.Sqrt(RequireNumber(v, args, 0, "sqrt"))) });
        Add("max", (v, args) =>
        {
            if (args.Length == 0) throw new LuaRuntimeException("bad argument #1 to 'max' (value expected)");
            double m = RequireNumber(v, args, 0, "max");
            for (int i = 1; i < args.Length; i++) m = Math.Max(m, RequireNumber(v, args, i, "max"));
            return new[] { LuaValue.FromNumber(m) };
        });
        Add("min", (v, args) =>
        {
            if (args.Length == 0) throw new LuaRuntimeException("bad argument #1 to 'min' (value expected)");
            double m = RequireNumber(v, args, 0, "min");
            for (int i = 1; i < args.Length; i++) m = Math.Min(m, RequireNumber(v, args, i, "min"));
            return new[] { LuaValue.FromNumber(m) };
        });
        var rng = new Random();
        Add("randomseed", (v, args) =>
        {
            double seed = RequireNumber(v, args, 0, "randomseed");
            rng = new Random((int)seed);
            return Array.Empty<LuaValue>();
        });
        Add("random", (v, args) =>
        {
            if (args.Length == 0) return new[] { LuaValue.FromNumber(rng.NextDouble()) };
            int m = (int)RequireNumber(v, args, 0, "random");
            if (args.Length == 1)
            {
                if (m < 1) throw new LuaRuntimeException("bad argument #1 to 'random' (interval is empty)");
                return new[] { LuaValue.FromNumber(rng.Next(1, m + 1)) };
            }
            int n = (int)RequireNumber(v, args, 1, "random");
            if (m > n) throw new LuaRuntimeException("bad argument #2 to 'random' (interval is empty)");
            return new[] { LuaValue.FromNumber(rng.Next(m, n + 1)) };
        });
        lib.SetString("huge", LuaValue.FromNumber(double.PositiveInfinity));
        lib.SetString("pi", LuaValue.FromNumber(Math.PI));
        return lib;
    }
}
