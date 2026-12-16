using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text;

namespace InputPlus.Core.Scripting;

/// <summary>Lua 语法错误（带行号，展示为「第 N 行：原因」）。</summary>
internal sealed class LuaSyntaxException : Exception
{
    public int Line { get; }

    public LuaSyntaxException(int line, string message) : base($"第 {line} 行：{message}")
    {
        Line = line;
    }
}

internal enum LuaTokKind
{
    Eof,
    Name,
    Number,
    String,
    Symbol,
}

internal sealed class LuaToken
{
    public LuaTokKind Kind;
    public string Text = "";
    public double Number;
    public int Line;
}

/// <summary>Lua 词法分析：标识符、数字、字符串（含长括号）、符号、注释。</summary>
internal static class LuaLexer
{
    private static readonly string[] Symbols3 = { "..." };
    private static readonly string[] Symbols2 = { "..", "==", "~=", "<=", ">=", "::" };

    public static List<LuaToken> Tokenize(string src)
    {
        var tokens = new List<LuaToken>();
        int i = 0;
        int line = 1;
        int n = src.Length;

        int SkipNewline(int p)
        {
            if (p < n && src[p] == '\r')
            {
                if (p + 1 < n && src[p + 1] == '\n') return p + 2;
                return p + 1;
            }
            if (p < n && src[p] == '\n') return p + 1;
            return p;
        }

        while (i < n)
        {
            char c = src[i];
            if (c == ' ' || c == '\t' || c == '\f' || c == '\v')
            {
                i++;
                continue;
            }
            if (c == '\r' || c == '\n')
            {
                i = SkipNewline(i);
                line++;
                continue;
            }
            if (c == '-' && i + 1 < n && src[i + 1] == '-')
            {
                i += 2;
                if (i < n && src[i] == '[')
                {
                    int eq = LongBracketLevel(src, i);
                    if (eq >= 0)
                    {
                        ReadLongBracket(src, i, eq, ref line, out i);
                        continue;
                    }
                }
                while (i < n && src[i] != '\n' && src[i] != '\r') i++;
                continue;
            }
            if (c == '[')
            {
                int eq = LongBracketLevel(src, i);
                if (eq >= 0)
                {
                    int startLine = line;
                    string text = ReadLongBracket(src, i, eq, ref line, out i);
                    tokens.Add(new LuaToken { Kind = LuaTokKind.String, Text = text, Line = startLine });
                    continue;
                }
            }
            if (char.IsLetter(c) || c == '_')
            {
                int start = i;
                while (i < n && (char.IsLetterOrDigit(src[i]) || src[i] == '_')) i++;
                tokens.Add(new LuaToken { Kind = LuaTokKind.Name, Text = src.Substring(start, i - start), Line = line });
                continue;
            }
            if (char.IsDigit(c) || (c == '.' && i + 1 < n && char.IsDigit(src[i + 1])))
            {
                int start = i;
                int startLine = line;
                if (c == '0' && i + 1 < n && (src[i + 1] == 'x' || src[i + 1] == 'X'))
                {
                    i += 2;
                    int hexStart = i;
                    while (i < n && Uri.IsHexDigit(src[i])) i++;
                    if (i == hexStart) throw new LuaSyntaxException(line, "十六进制数字缺少位数");
                    string hex = src.Substring(hexStart, i - hexStart);
                    double val = 0;
                    foreach (char h in hex) val = val * 16 + Convert.ToInt32(h.ToString(), 16);
                    tokens.Add(new LuaToken { Kind = LuaTokKind.Number, Text = src.Substring(start, i - start), Number = val, Line = startLine });
                    continue;
                }
                while (i < n && char.IsDigit(src[i])) i++;
                if (i < n && src[i] == '.')
                {
                    i++;
                    while (i < n && char.IsDigit(src[i])) i++;
                }
                if (i < n && (src[i] == 'e' || src[i] == 'E'))
                {
                    int save = i;
                    i++;
                    if (i < n && (src[i] == '+' || src[i] == '-')) i++;
                    int ds = i;
                    while (i < n && char.IsDigit(src[i])) i++;
                    if (i == ds) i = save;
                }
                string numText = src.Substring(start, i - start);
                if (!double.TryParse(numText, NumberStyles.Float, CultureInfo.InvariantCulture, out double num))
                    throw new LuaSyntaxException(startLine, $"非法数字「{numText}」");
                tokens.Add(new LuaToken { Kind = LuaTokKind.Number, Text = numText, Number = num, Line = startLine });
                continue;
            }
            if (c == '"' || c == '\'')
            {
                char quote = c;
                int startLine = line;
                i++;
                var sb = new StringBuilder();
                bool closed = false;
                while (i < n)
                {
                    char ch = src[i];
                    if (ch == quote)
                    {
                        i++;
                        closed = true;
                        break;
                    }
                    if (ch == '\r' || ch == '\n')
                        throw new LuaSyntaxException(startLine, "字符串还没有结束（跨行了）");
                    if (ch != '\\')
                    {
                        sb.Append(ch);
                        i++;
                        continue;
                    }
                    i++;
                    if (i >= n) throw new LuaSyntaxException(startLine, "字符串以反斜杠结尾");
                    char e = src[i++];
                    switch (e)
                    {
                        case 'a': sb.Append('\a'); break;
                        case 'b': sb.Append('\b'); break;
                        case 'f': sb.Append('\f'); break;
                        case 'n': sb.Append('\n'); break;
                        case 'r': sb.Append('\r'); break;
                        case 't': sb.Append('\t'); break;
                        case 'v': sb.Append('\v'); break;
                        case '\\': sb.Append('\\'); break;
                        case '"': sb.Append('"'); break;
                        case '\'': sb.Append('\''); break;
                        case '\r':
                        case '\n':
                            i--;
                            i = SkipNewline(i);
                            line++;
                            sb.Append('\n');
                            break;
                        case 'z':
                            while (i < n && char.IsWhiteSpace(src[i]))
                            {
                                if (src[i] == '\r' || src[i] == '\n')
                                {
                                    i = SkipNewline(i);
                                    line++;
                                }
                                else i++;
                            }
                            break;
                        case 'x':
                            if (i + 2 > n || !Uri.IsHexDigit(src[i]) || !Uri.IsHexDigit(src[i + 1]))
                                throw new LuaSyntaxException(startLine, "\\x 后面必须跟两位十六进制数");
                            sb.Append((char)Convert.ToInt32(src.Substring(i, 2), 16));
                            i += 2;
                            break;
                        case 'u':
                            if (i >= n || src[i] != '{') throw new LuaSyntaxException(startLine, "\\u 后面必须跟 {十六进制}");
                            i++;
                            int uStart = i;
                            while (i < n && src[i] != '}') i++;
                            if (i >= n) throw new LuaSyntaxException(startLine, "\\u{...} 缺少右花括号");
                            string hexU = src.Substring(uStart, i - uStart);
                            if (!int.TryParse(hexU, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out int cp)
                                || cp < 0 || cp > 0x10FFFF || (cp >= 0xD800 && cp <= 0xDFFF))
                                throw new LuaSyntaxException(startLine, $"\\u{{{hexU}}} 不是合法码位");
                            sb.Append(char.ConvertFromUtf32(cp));
                            i++;
                            break;
                        default:
                            if (e >= '0' && e <= '9')
                            {
                                int val = e - '0';
                                int digits = 1;
                                while (digits < 3 && i < n && src[i] >= '0' && src[i] <= '9')
                                {
                                    val = val * 10 + (src[i] - '0');
                                    i++;
                                    digits++;
                                }
                                if (val > 255) throw new LuaSyntaxException(startLine, "十进制转义超出 255");
                                sb.Append((char)val);
                            }
                            else
                            {
                                throw new LuaSyntaxException(startLine, $"不认识的转义 \\{e}");
                            }
                            break;
                    }
                }
                if (!closed) throw new LuaSyntaxException(startLine, "字符串还没有结束");
                tokens.Add(new LuaToken { Kind = LuaTokKind.String, Text = sb.ToString(), Line = startLine });
                continue;
            }

            bool matched = false;
            foreach (string s in Symbols3)
            {
                if (i + s.Length <= n && string.CompareOrdinal(src, i, s, 0, s.Length) == 0)
                {
                    tokens.Add(new LuaToken { Kind = LuaTokKind.Symbol, Text = s, Line = line });
                    i += s.Length;
                    matched = true;
                    break;
                }
            }
            if (matched) continue;
            foreach (string s in Symbols2)
            {
                if (i + s.Length <= n && string.CompareOrdinal(src, i, s, 0, s.Length) == 0)
                {
                    tokens.Add(new LuaToken { Kind = LuaTokKind.Symbol, Text = s, Line = line });
                    i += s.Length;
                    matched = true;
                    break;
                }
            }
            if (matched) continue;

            if ("+-*/%^#=<>(){}[];:,.&|~".IndexOf(c) >= 0)
            {
                tokens.Add(new LuaToken { Kind = LuaTokKind.Symbol, Text = c.ToString(), Line = line });
                i++;
                continue;
            }
            throw new LuaSyntaxException(line, $"不认识的字符「{c}」");
        }

        tokens.Add(new LuaToken { Kind = LuaTokKind.Eof, Text = "", Line = line });
        return tokens;
    }

    /// <summary>若位置 p 是长括号开头 [=*[，返回等号个数；否则 -1。</summary>
    private static int LongBracketLevel(string src, int p)
    {
        if (p >= src.Length || src[p] != '[') return -1;
        int i = p + 1;
        int eq = 0;
        while (i < src.Length && src[i] == '=')
        {
            eq++;
            i++;
        }
        return i < src.Length && src[i] == '[' ? eq : -1;
    }

    private static string ReadLongBracket(string src, int p, int eq, ref int line, out int next)
    {
        int i = p + 1 + eq + 1;
        int start = i;
        string close = "]" + new string('=', eq) + "]";
        int closeAt = src.IndexOf(close, i, StringComparison.Ordinal);
        if (closeAt < 0) throw new LuaSyntaxException(line, $"长括号没有闭合（缺少 {close}）");
        string body = src.Substring(start, closeAt - start);
        if (body.Length > 0 && (body[0] == '\r' || body[0] == '\n'))
        {
            if (body[0] == '\r' && body.Length > 1 && body[1] == '\n') body = body.Substring(2);
            else body = body.Substring(1);
        }
        body = body.Replace("\r\n", "\n").Replace('\r', '\n');
        for (int k = start; k < closeAt; k++)
        {
            if (src[k] == '\r')
            {
                line++;
                if (k + 1 < closeAt && src[k + 1] == '\n') k++;
            }
            else if (src[k] == '\n') line++;
        }
        next = closeAt + close.Length;
        return body;
    }
}

// ─────────────────────────── AST ───────────────────────────

internal abstract class LuaStmt
{
    public int Line;
}

internal sealed class LuaBlock
{
    public List<LuaStmt> Stmts = new();
}

internal abstract class LuaExpr
{
    public int Line;
}

internal sealed class LuaNilExpr : LuaExpr { }
internal sealed class LuaBoolExpr : LuaExpr { public bool Value; }
internal sealed class LuaNumberExpr : LuaExpr { public double Value; }
internal sealed class LuaStringExpr : LuaExpr { public string Value = ""; }
internal sealed class LuaVarExpr : LuaExpr { public string Name = ""; }
internal sealed class LuaVarargExpr : LuaExpr { }

internal sealed class LuaIndexExpr : LuaExpr
{
    public LuaExpr Obj = null!;
    public LuaExpr Key = null!;
}

internal sealed class LuaCallExpr : LuaExpr
{
    public LuaExpr? Callee;
    public bool IsMethod;
    public LuaExpr? Self;
    public string MethodName = "";
    public List<LuaExpr> Args = new();
}

internal sealed class LuaFunctionExpr : LuaExpr
{
    public List<string> Params = new();
    public bool Vararg;
    public LuaBlock Body = null!;
}

internal sealed class LuaTableExpr : LuaExpr
{
    public List<(LuaExpr? Key, LuaExpr Value)> Items = new();
}

internal sealed class LuaUnaryExpr : LuaExpr
{
    public string Op = "";
    public LuaExpr Operand = null!;
}

internal sealed class LuaBinaryExpr : LuaExpr
{
    public string Op = "";
    public LuaExpr Left = null!;
    public LuaExpr Right = null!;
}

internal sealed class LuaEmptyStmt : LuaStmt { }
internal sealed class LuaDoStmt : LuaStmt { public LuaBlock Body = null!; }
internal sealed class LuaWhileStmt : LuaStmt { public LuaExpr Cond = null!; public LuaBlock Body = null!; }
internal sealed class LuaRepeatStmt : LuaStmt { public LuaBlock Body = null!; public LuaExpr Cond = null!; }

internal sealed class LuaIfStmt : LuaStmt
{
    public List<(LuaExpr Cond, LuaBlock Body)> Clauses = new();
    public LuaBlock? Else;
}

internal sealed class LuaNumericForStmt : LuaStmt
{
    public string Name = "";
    public LuaExpr Start = null!;
    public LuaExpr Limit = null!;
    public LuaExpr? Step;
    public LuaBlock Body = null!;
}

internal sealed class LuaGenericForStmt : LuaStmt
{
    public List<string> Names = new();
    public List<LuaExpr> Exprs = new();
    public LuaBlock Body = null!;
}

internal sealed class LuaLocalDeclStmt : LuaStmt
{
    public List<string> Names = new();
    public List<LuaExpr> Exprs = new();
}

internal sealed class LuaLocalFunctionStmt : LuaStmt
{
    public string Name = "";
    public LuaFunctionExpr Func = null!;
}

internal sealed class LuaAssignStmt : LuaStmt
{
    public List<LuaExpr> Targets = new();
    public List<LuaExpr> Values = new();
}

internal sealed class LuaCallStmt : LuaStmt { public LuaExpr Call = null!; }
internal sealed class LuaReturnStmt : LuaStmt { public List<LuaExpr> Values = new(); }
internal sealed class LuaBreakStmt : LuaStmt { }

// ─────────────────────────── 语法分析 ───────────────────────────

internal sealed class LuaParser
{
    private static readonly HashSet<string> Keywords = new(StringComparer.Ordinal)
    {
        "and", "break", "do", "else", "elseif", "end", "false", "for", "function", "goto", "if", "in",
        "local", "nil", "not", "or", "repeat", "return", "then", "true", "until", "while",
    };

    private readonly List<LuaToken> _tokens;
    private int _pos;

    private LuaParser(List<LuaToken> tokens)
    {
        _tokens = tokens;
    }

    public static LuaBlock ParseChunk(string code)
    {
        var parser = new LuaParser(LuaLexer.Tokenize(code ?? ""));
        LuaBlock block = parser.ParseBlock(stopAtEnd: true);
        if (parser.Current.Kind != LuaTokKind.Eof)
        {
            throw parser.Error($"「{parser.Current.Text}」后面不该有内容");
        }
        return block;
    }

    private LuaToken Current => _tokens[_pos];
    private LuaToken Next => _pos + 1 < _tokens.Count ? _tokens[_pos + 1] : _tokens[_tokens.Count - 1];

    private LuaToken Advance()
    {
        LuaToken t = Current;
        if (_pos < _tokens.Count - 1) _pos++;
        return t;
    }

    private bool Is(string text) => Current.Text == text && (Current.Kind == LuaTokKind.Symbol || Current.Kind == LuaTokKind.Name);

    private bool Match(string text)
    {
        if (!Is(text)) return false;
        Advance();
        return true;
    }

    private LuaSyntaxException Error(string message) => new(Current.Line, message);

    private LuaToken Expect(string text)
    {
        if (!Is(text)) throw Error($"这里应当出现「{text}」，实际是「{Describe(Current)}」");
        return Advance();
    }

    private static string Describe(LuaToken t) => t.Kind switch
    {
        LuaTokKind.Eof => "文件结尾",
        LuaTokKind.String => "字符串",
        LuaTokKind.Number => "数字 " + t.Text,
        _ => t.Text,
    };

    private LuaToken ExpectName()
    {
        if (Current.Kind != LuaTokKind.Name || Keywords.Contains(Current.Text))
            throw Error($"这里应当出现名字，实际是「{Describe(Current)}」");
        return Advance();
    }

    private LuaBlock ParseBlock(bool stopAtEnd)
    {
        var block = new LuaBlock();
        while (Current.Kind != LuaTokKind.Eof)
        {
            if (Is(";"))
            {
                Advance();
                continue;
            }
            if (stopAtEnd && (Is("end") || Is("else") || Is("elseif") || Is("until"))) break;
            block.Stmts.Add(ParseStatement());
        }
        return block;
    }

    private LuaBlock ParseBlockUntil(params string[] stops)
    {
        var block = new LuaBlock();
        while (Current.Kind != LuaTokKind.Eof)
        {
            if (Is(";"))
            {
                Advance();
                continue;
            }
            bool stop = false;
            foreach (string s in stops)
            {
                if (Is(s)) { stop = true; break; }
            }
            if (stop) break;
            block.Stmts.Add(ParseStatement());
        }
        return block;
    }

    private LuaStmt ParseStatement()
    {
        int line = Current.Line;
        if (Is("local"))
        {
            Advance();
            if (Match("function"))
            {
                LuaToken name = ExpectName();
                LuaFunctionExpr fn = ParseFunctionBody(null, line);
                return new LuaLocalFunctionStmt { Line = line, Name = name.Text, Func = fn };
            }
            var names = new List<string> { ExpectName().Text };
            while (Match(",")) names.Add(ExpectName().Text);
            if (Match("<"))
            {
                ExpectName();
                Expect(">");
            }
            var exprs = new List<LuaExpr>();
            if (Match("=")) exprs = ParseExprList();
            return new LuaLocalDeclStmt { Line = line, Names = names, Exprs = exprs };
        }
        if (Is("function"))
        {
            Advance();
            LuaToken nameTok = ExpectName();
            LuaExpr target = new LuaVarExpr { Line = line, Name = nameTok.Text };
            bool method = false;
            while (Match("."))
            {
                LuaToken field = ExpectName();
                target = new LuaIndexExpr
                {
                    Line = line,
                    Obj = target,
                    Key = new LuaStringExpr { Line = line, Value = field.Text },
                };
            }
            if (Match(":"))
            {
                LuaToken field = ExpectName();
                target = new LuaIndexExpr
                {
                    Line = line,
                    Obj = target,
                    Key = new LuaStringExpr { Line = line, Value = field.Text },
                };
                method = true;
            }
            LuaFunctionExpr fn = ParseFunctionBody(method ? "self" : null, line);
            var stmt = new LuaAssignStmt { Line = line };
            stmt.Targets.Add(target);
            stmt.Values.Add(fn);
            return stmt;
        }
        if (Is("if"))
        {
            Advance();
            var stmt = new LuaIfStmt { Line = line };
            LuaExpr cond = ParseExpr();
            Expect("then");
            LuaBlock body = ParseBlockUntil("elseif", "else", "end");
            stmt.Clauses.Add((cond, body));
            while (Match("elseif"))
            {
                LuaExpr c = ParseExpr();
                Expect("then");
                LuaBlock b = ParseBlockUntil("elseif", "else", "end");
                stmt.Clauses.Add((c, b));
            }
            if (Match("else"))
            {
                stmt.Else = ParseBlockUntil("end");
            }
            Expect("end");
            return stmt;
        }
        if (Is("while"))
        {
            Advance();
            LuaExpr cond = ParseExpr();
            Expect("do");
            LuaBlock body = ParseBlockUntil("end");
            Expect("end");
            return new LuaWhileStmt { Line = line, Cond = cond, Body = body };
        }
        if (Is("repeat"))
        {
            Advance();
            LuaBlock body = ParseBlockUntil("until");
            Expect("until");
            LuaExpr cond = ParseExpr();
            return new LuaRepeatStmt { Line = line, Body = body, Cond = cond };
        }
        if (Is("for"))
        {
            Advance();
            LuaToken name = ExpectName();
            if (Match("="))
            {
                LuaExpr start = ParseExpr();
                Expect(",");
                LuaExpr limit = ParseExpr();
                LuaExpr? step = null;
                if (Match(",")) step = ParseExpr();
                Expect("do");
                LuaBlock body = ParseBlockUntil("end");
                Expect("end");
                return new LuaNumericForStmt { Line = line, Name = name.Text, Start = start, Limit = limit, Step = step, Body = body };
            }
            var names = new List<string> { name.Text };
            while (Match(",")) names.Add(ExpectName().Text);
            Expect("in");
            List<LuaExpr> exprs = ParseExprList();
            Expect("do");
            LuaBlock gbody = ParseBlockUntil("end");
            Expect("end");
            return new LuaGenericForStmt { Line = line, Names = names, Exprs = exprs, Body = gbody };
        }
        if (Is("do"))
        {
            Advance();
            LuaBlock body = ParseBlockUntil("end");
            Expect("end");
            return new LuaDoStmt { Line = line, Body = body };
        }
        if (Is("return"))
        {
            Advance();
            var stmt = new LuaReturnStmt { Line = line };
            if (Current.Kind != LuaTokKind.Eof && !Is(";") && !Is("end") && !Is("else") && !Is("elseif") && !Is("until"))
            {
                stmt.Values = ParseExprList();
            }
            Match(";");
            return stmt;
        }
        if (Is("break"))
        {
            Advance();
            return new LuaBreakStmt { Line = line };
        }
        if (Is("goto") || Is("::"))
        {
            throw Error("不支持 goto / 标签");
        }

        LuaExpr first = ParseSuffixed();
        if (Is("=") || Is(","))
        {
            var stmt = new LuaAssignStmt { Line = line };
            ValidateTarget(first, line);
            stmt.Targets.Add(first);
            while (Match(","))
            {
                LuaExpr t = ParseSuffixed();
                ValidateTarget(t, line);
                stmt.Targets.Add(t);
            }
            Expect("=");
            stmt.Values = ParseExprList();
            return stmt;
        }
        if (first is LuaCallExpr)
        {
            return new LuaCallStmt { Line = line, Call = first };
        }
        throw new LuaSyntaxException(line, "这一行既不是赋值也不是函数调用");
    }

    private void ValidateTarget(LuaExpr expr, int line)
    {
        if (expr is LuaVarExpr || expr is LuaIndexExpr) return;
        throw new LuaSyntaxException(line, "赋值号左边必须是变量或表字段");
    }

    private LuaFunctionExpr ParseFunctionBody(string? implicitFirst, int line)
    {
        Expect("(");
        var fn = new LuaFunctionExpr { Line = line };
        if (implicitFirst != null) fn.Params.Add(implicitFirst);
        if (!Is(")"))
        {
            while (true)
            {
                if (Is("..."))
                {
                    Advance();
                    fn.Vararg = true;
                    break;
                }
                fn.Params.Add(ExpectName().Text);
                if (!Match(",")) break;
            }
        }
        Expect(")");
        fn.Body = ParseBlockUntil("end");
        Expect("end");
        return fn;
    }

    private List<LuaExpr> ParseExprList()
    {
        var list = new List<LuaExpr> { ParseExpr() };
        while (Match(",")) list.Add(ParseExpr());
        return list;
    }

    private LuaExpr ParseExpr() => ParseSubExpr(1);

    private static int BinaryPrecedence(string op) => op switch
    {
        "or" => 1,
        "and" => 2,
        "<" or ">" or "<=" or ">=" or "~=" or "==" => 3,
        ".." => 4,
        "+" or "-" => 5,
        "*" or "/" or "%" => 6,
        "^" => 10,
        _ => -1,
    };

    private static bool RightAssoc(string op) => op == ".." || op == "^";

    private LuaExpr ParseSubExpr(int minPrec)
    {
        LuaExpr left = ParseUnary();
        while (true)
        {
            string op = Current.Text;
            int prec = BinaryPrecedence(op);
            if (prec < minPrec) break;
            int line = Current.Line;
            Advance();
            LuaExpr right = ParseSubExpr(RightAssoc(op) ? prec : prec + 1);
            left = new LuaBinaryExpr { Line = line, Op = op, Left = left, Right = right };
        }
        return left;
    }

    private LuaExpr ParseUnary()
    {
        int line = Current.Line;
        if (Is("not") || Is("-") || Is("#"))
        {
            string op = Current.Text;
            Advance();
            LuaExpr operand = ParseSubExpr(8);
            return new LuaUnaryExpr { Line = line, Op = op, Operand = operand };
        }
        return ParseSuffixed();
    }

    private LuaExpr ParseSuffixed()
    {
        LuaExpr expr = ParsePrimary();
        while (true)
        {
            int line = Current.Line;
            if (Match("."))
            {
                LuaToken field = ExpectName();
                expr = new LuaIndexExpr
                {
                    Line = line,
                    Obj = expr,
                    Key = new LuaStringExpr { Line = line, Value = field.Text },
                };
                continue;
            }
            if (Match("["))
            {
                LuaExpr key = ParseExpr();
                Expect("]");
                expr = new LuaIndexExpr { Line = line, Obj = expr, Key = key };
                continue;
            }
            if (Match(":"))
            {
                LuaToken name = ExpectName();
                var call = new LuaCallExpr
                {
                    Line = line,
                    IsMethod = true,
                    Self = expr,
                    MethodName = name.Text,
                    Args = ParseCallArgs(),
                };
                expr = call;
                continue;
            }
            if (Is("(") || Is("{") || Current.Kind == LuaTokKind.String)
            {
                var call = new LuaCallExpr { Line = line, Callee = expr, Args = ParseCallArgs() };
                expr = call;
                continue;
            }
            break;
        }
        return expr;
    }

    private List<LuaExpr> ParseCallArgs()
    {
        var args = new List<LuaExpr>();
        if (Match("("))
        {
            if (!Is(")")) args = ParseExprList();
            Expect(")");
            return args;
        }
        if (Current.Kind == LuaTokKind.String)
        {
            LuaToken t = Advance();
            args.Add(new LuaStringExpr { Line = t.Line, Value = t.Text });
            return args;
        }
        if (Is("{"))
        {
            args.Add(ParseTableConstructor());
            return args;
        }
        throw Error("函数调用缺少参数表");
    }

    private LuaTableExpr ParseTableConstructor()
    {
        int line = Current.Line;
        Expect("{");
        var expr = new LuaTableExpr { Line = line };
        while (!Is("}"))
        {
            if (Current.Kind == LuaTokKind.Eof) throw Error("表构造缺少 }");
            if (Match("["))
            {
                LuaExpr key = ParseExpr();
                Expect("]");
                Expect("=");
                LuaExpr val = ParseExpr();
                expr.Items.Add((key, val));
            }
            else if (Current.Kind == LuaTokKind.Name && !Keywords.Contains(Current.Text) && Next.Text == "=")
            {
                LuaToken keyName = Advance();
                Advance();
                LuaExpr val = ParseExpr();
                expr.Items.Add((new LuaStringExpr { Line = keyName.Line, Value = keyName.Text }, val));
            }
            else
            {
                LuaExpr val = ParseExpr();
                expr.Items.Add((null, val));
            }
            if (Match(",") || Match(";")) continue;
            break;
        }
        Expect("}");
        return expr;
    }

    private LuaExpr ParsePrimary()
    {
        LuaToken t = Current;
        if (t.Kind == LuaTokKind.Number)
        {
            Advance();
            return new LuaNumberExpr { Line = t.Line, Value = t.Number };
        }
        if (t.Kind == LuaTokKind.String)
        {
            Advance();
            return new LuaStringExpr { Line = t.Line, Value = t.Text };
        }
        if (t.Kind == LuaTokKind.Name)
        {
            switch (t.Text)
            {
                case "nil": Advance(); return new LuaNilExpr { Line = t.Line };
                case "true": Advance(); return new LuaBoolExpr { Line = t.Line, Value = true };
                case "false": Advance(); return new LuaBoolExpr { Line = t.Line, Value = false };
                case "function":
                    Advance();
                    return ParseFunctionBody(null, t.Line);
                case "...":
                    Advance();
                    return new LuaVarargExpr { Line = t.Line };
                default:
                    if (Keywords.Contains(t.Text)) throw Error($"这里不能出现关键字「{t.Text}」");
                    Advance();
                    return new LuaVarExpr { Line = t.Line, Name = t.Text };
            }
        }
        if (Match("...")) return new LuaVarargExpr { Line = t.Line };
        if (Is("{")) return ParseTableConstructor();
        if (Match("("))
        {
            LuaExpr inner = ParseExpr();
            Expect(")");
            return inner;
        }
        throw Error($"这里应当出现表达式，实际是「{Describe(t)}」");
    }
}
