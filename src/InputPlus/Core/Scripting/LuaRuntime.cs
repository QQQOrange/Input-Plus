using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text;

namespace InputPlus.Core.Scripting;

internal enum LuaKind
{
    Nil,
    Bool,
    Number,
    String,
    Table,
    Function,
}

/// <summary>Lua 值：nil / 布尔 / 数字 / 字符串 / 表 / 函数。</summary>
internal readonly struct LuaValue
{
    public readonly LuaKind Kind;
    public readonly bool Bool;
    public readonly double Number;
    public readonly object? Obj;

    private LuaValue(LuaKind kind, bool b = false, double n = 0, object? o = null)
    {
        Kind = kind;
        Bool = b;
        Number = n;
        Obj = o;
    }

    public static readonly LuaValue Nil = new(LuaKind.Nil);
    public static readonly LuaValue True = new(LuaKind.Bool, b: true);
    public static readonly LuaValue False = new(LuaKind.Bool, b: false);

    public static LuaValue FromBool(bool v) => v ? True : False;
    public static LuaValue FromNumber(double v) => new(LuaKind.Number, n: v);
    public static LuaValue FromString(string v) => new(LuaKind.String, o: v ?? "");
    public static LuaValue FromTable(LuaTable t) => new(LuaKind.Table, o: t);
    public static LuaValue FromFunction(LuaFunction f) => new(LuaKind.Function, o: f);

    public bool IsNil => Kind == LuaKind.Nil;
    public bool Truthy => Kind != LuaKind.Nil && !(Kind == LuaKind.Bool && !Bool);
    public string AsString => (string)Obj!;
    public LuaTable AsTable => (LuaTable)Obj!;
    public LuaFunction AsFunction => (LuaFunction)Obj!;

    public string TypeName => Kind switch
    {
        LuaKind.Nil => "nil",
        LuaKind.Bool => "boolean",
        LuaKind.Number => "number",
        LuaKind.String => "string",
        LuaKind.Table => "table",
        LuaKind.Function => "function",
        _ => "nil",
    };

    public string Display()
    {
        switch (Kind)
        {
            case LuaKind.Nil: return "nil";
            case LuaKind.Bool: return Bool ? "true" : "false";
            case LuaKind.Number:
                if (double.IsNaN(Number)) return "nan";
                if (double.IsPositiveInfinity(Number)) return "inf";
                if (double.IsNegativeInfinity(Number)) return "-inf";
                if (Number == Math.Floor(Number) && Math.Abs(Number) < 1e15)
                    return ((long)Number).ToString(CultureInfo.InvariantCulture);
                return Number.ToString("G14", CultureInfo.InvariantCulture);
            case LuaKind.String: return AsString;
            case LuaKind.Table: return "table: " + (Obj?.GetHashCode() ?? 0).ToString("x8", CultureInfo.InvariantCulture);
            case LuaKind.Function: return "function: " + (Obj?.GetHashCode() ?? 0).ToString("x8", CultureInfo.InvariantCulture);
            default: return "nil";
        }
    }

    public bool TryNumber(out double value)
    {
        if (Kind == LuaKind.Number)
        {
            value = Number;
            return true;
        }
        if (Kind == LuaKind.String)
        {
            string s = AsString.Trim();
            if (s.Length == 0)
            {
                value = 0;
                return false;
            }
            if (s.StartsWith("0x", StringComparison.OrdinalIgnoreCase)
                && long.TryParse(s.Substring(2), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out long hex))
            {
                value = hex;
                return true;
            }
            if (double.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out double d))
            {
                value = d;
                return true;
            }
        }
        value = 0;
        return false;
    }

    public bool RawEquals(LuaValue other)
    {
        if (Kind != other.Kind) return false;
        return Kind switch
        {
            LuaKind.Nil => true,
            LuaKind.Bool => Bool == other.Bool,
            LuaKind.Number => Number == other.Number,
            LuaKind.String => string.Equals(AsString, other.AsString, StringComparison.Ordinal),
            _ => ReferenceEquals(Obj, other.Obj),
        };
    }
}

/// <summary>Lua 表：键值为 string / number / boolean / 引用类型，值为 LuaValue；nil 值等于删除键。</summary>
internal sealed class LuaTable
{
    private readonly Dictionary<object, LuaValue> _map = new();
    private readonly List<object> _order = new();

    private static object KeyOf(LuaValue key)
    {
        switch (key.Kind)
        {
            case LuaKind.Nil:
                throw new LuaRuntimeException("表索引不能是 nil");
            case LuaKind.Bool:
                return key.Bool;
            case LuaKind.Number:
                double d = key.Number;
                if (double.IsNaN(d)) throw new LuaRuntimeException("表索引不能是 NaN");
                if (d == 0) d = 0;
                return d;
            case LuaKind.String:
                return key.AsString;
            default:
                return key.Obj!;
        }
    }

    private static LuaValue KeyFrom(object key)
    {
        if (key is string s) return LuaValue.FromString(s);
        if (key is double d) return LuaValue.FromNumber(d);
        if (key is bool b) return LuaValue.FromBool(b);
        if (key is LuaTable t) return LuaValue.FromTable(t);
        if (key is LuaFunction f) return LuaValue.FromFunction(f);
        return LuaValue.Nil;
    }

    public LuaValue Get(LuaValue key)
    {
        if (key.Kind == LuaKind.Nil) return LuaValue.Nil;
        object k = KeyOf(key);
        return _map.TryGetValue(k, out LuaValue v) ? v : LuaValue.Nil;
    }

    public LuaValue GetString(string key)
    {
        return _map.TryGetValue(key, out LuaValue v) ? v : LuaValue.Nil;
    }

    public void Set(LuaValue key, LuaValue value)
    {
        object k = KeyOf(key);
        if (value.Kind == LuaKind.Nil)
        {
            _map.Remove(k);
            return;
        }
        if (!_map.ContainsKey(k)) _order.Add(k);
        _map[k] = value;
    }

    public void SetString(string key, LuaValue value) => Set(LuaValue.FromString(key), value);

    public int Count => _map.Count;

    public int Length()
    {
        int n = 0;
        while (true)
        {
            LuaValue v = Get(LuaValue.FromNumber(n + 1));
            if (v.Kind == LuaKind.Nil) break;
            n++;
            if (n > 10_000_000) break;
        }
        return n;
    }

    public IEnumerable<(LuaValue Key, LuaValue Value)> Entries()
    {
        foreach (object k in _order)
        {
            if (_map.TryGetValue(k, out LuaValue v))
                yield return (KeyFrom(k), v);
        }
    }

    public bool Next(LuaValue key, out LuaValue nextKey, out LuaValue nextValue)
    {
        nextKey = LuaValue.Nil;
        nextValue = LuaValue.Nil;
        if (key.Kind == LuaKind.Nil)
        {
            foreach (object k in _order)
            {
                if (_map.TryGetValue(k, out LuaValue v))
                {
                    nextKey = KeyFrom(k);
                    nextValue = v;
                    return true;
                }
            }
            return false;
        }
        object target = KeyOf(key);
        int at = _order.IndexOf(target);
        if (at < 0) return false;
        for (int i = at + 1; i < _order.Count; i++)
        {
            object k = _order[i];
            if (_map.TryGetValue(k, out LuaValue v))
            {
                nextKey = KeyFrom(k);
                nextValue = v;
                return true;
            }
        }
        return false;
    }
}

internal abstract class LuaFunction
{
    public abstract LuaValue[] Invoke(LuaVm vm, LuaValue[] args);
}

internal sealed class NativeLuaFunction : LuaFunction
{
    private readonly Func<LuaVm, LuaValue[], LuaValue[]> _body;
    public string Name { get; }

    public NativeLuaFunction(string name, Func<LuaVm, LuaValue[], LuaValue[]> body)
    {
        Name = name;
        _body = body;
    }

    public override LuaValue[] Invoke(LuaVm vm, LuaValue[] args) => _body(vm, args);
}

internal sealed class LuaClosure : LuaFunction
{
    public List<string> Params;
    public bool Vararg;
    public LuaBlock Body;
    public LuaScope Env;

    public LuaClosure(List<string> parameters, bool vararg, LuaBlock body, LuaScope env)
    {
        Params = parameters;
        Vararg = vararg;
        Body = body;
        Env = env;
    }

    public override LuaValue[] Invoke(LuaVm vm, LuaValue[] args)
    {
        var scope = new LuaScope(Env);
        for (int i = 0; i < Params.Count; i++)
        {
            scope.Declare(Params[i], i < args.Length ? args[i] : LuaValue.Nil);
        }
        if (Vararg)
        {
            int start = Math.Min(Params.Count, args.Length);
            var rest = new LuaValue[args.Length - start];
            Array.Copy(args, start, rest, 0, rest.Length);
            scope.Varargs = rest;
        }
        return vm.ExecuteFunctionBody(Body, scope);
    }
}

internal sealed class LuaScope
{
    private readonly Dictionary<string, LuaValue> _vars = new(StringComparer.Ordinal);
    public readonly LuaScope? Parent;
    public LuaValue[]? Varargs;

    public LuaScope(LuaScope? parent)
    {
        Parent = parent;
    }

    public void Declare(string name, LuaValue value) => _vars[name] = value;

    public bool TryGet(string name, out LuaValue value)
    {
        for (LuaScope? s = this; s != null; s = s.Parent)
        {
            if (s._vars.TryGetValue(name, out value!)) return true;
        }
        value = LuaValue.Nil;
        return false;
    }

    public bool TrySet(string name, LuaValue value)
    {
        for (LuaScope? s = this; s != null; s = s.Parent)
        {
            if (s._vars.ContainsKey(name))
            {
                s._vars[name] = value;
                return true;
            }
        }
        return false;
    }

    public LuaValue[] GetVarargs()
    {
        for (LuaScope? s = this; s != null; s = s.Parent)
        {
            if (s.Varargs != null) return s.Varargs;
        }
        return Array.Empty<LuaValue>();
    }
}

internal class LuaRuntimeException : Exception
{
    public LuaRuntimeException(string message) : base(message) { }
}

internal sealed class LuaReturnSignal : Exception
{
    public LuaValue[] Values { get; }
    public LuaReturnSignal(LuaValue[] values)
    {
        Values = values;
    }
}

internal sealed class LuaBreakSignal : Exception
{
}

/// <summary>
/// 树遍历解释器：执行语法树、作用域链、函数调用、算术/比较/拼接、表访问与多返回值。
/// </summary>
internal sealed class LuaVm
{
    public const int MaxCallDepth = 180;

    public LuaScope Globals { get; } = new(null);
    public Action<string>? Print { get; set; }

    private LuaScope _env;
    private int _line;
    private int _callDepth;

    public LuaVm()
    {
        _env = Globals;
    }

    public LuaValue[] ExecuteChunk(LuaBlock chunk)
    {
        var scope = new LuaScope(Globals);
        _env = scope;
        try
        {
            foreach (LuaStmt stmt in chunk.Stmts) ExecStmt(stmt);
            return Array.Empty<LuaValue>();
        }
        catch (LuaReturnSignal ret)
        {
            return ret.Values;
        }
    }

    public LuaValue[] ExecuteFunctionBody(LuaBlock body, LuaScope scope)
    {
        LuaScope saved = _env;
        _env = scope;
        try
        {
            foreach (LuaStmt stmt in body.Stmts) ExecStmt(stmt);
            return Array.Empty<LuaValue>();
        }
        catch (LuaReturnSignal ret)
        {
            return ret.Values;
        }
        finally
        {
            _env = saved;
        }
    }

    public void SetGlobal(string name, LuaValue value) => Globals.Declare(name, value);

    public LuaValue GetGlobal(string name) => Globals.TryGet(name, out LuaValue v) ? v : LuaValue.Nil;

    public LuaValue[] CallValue(LuaValue fn, LuaValue[] args)
    {
        if (fn.Kind != LuaKind.Function)
        {
            throw Err($"尝试调用 {fn.TypeName} 值（不是函数）");
        }
        if (_callDepth >= MaxCallDepth)
        {
            throw Err("函数调用层数过深（可能无限递归）");
        }
        _callDepth++;
        try
        {
            return fn.AsFunction.Invoke(this, args);
        }
        finally
        {
            _callDepth--;
        }
    }

    public LuaValue CallSingle(LuaValue fn, params LuaValue[] args)
    {
        LuaValue[] r = CallValue(fn, args);
        return r.Length > 0 ? r[0] : LuaValue.Nil;
    }

    public LuaRuntimeException Err(string message) => new($"第 {_line} 行：{message}");

    public LuaRuntimeException BadArg(int index, string expected, LuaValue got)
        => new($"bad argument #{index + 1} ({expected} expected, got {got.TypeName})");

    private void ExecBlock(LuaBlock block)
    {
        var scope = new LuaScope(_env);
        ExecBlockInScope(block, scope);
    }

    private void ExecBlockInScope(LuaBlock block, LuaScope scope)
    {
        LuaScope saved = _env;
        _env = scope;
        try
        {
            foreach (LuaStmt stmt in block.Stmts) ExecStmt(stmt);
        }
        finally
        {
            _env = saved;
        }
    }

    private void ExecStmt(LuaStmt stmt)
    {
        _line = stmt.Line;
        switch (stmt)
        {
            case LuaEmptyStmt:
                break;
            case LuaDoStmt d:
                ExecBlock(d.Body);
                break;
            case LuaWhileStmt w:
                while (EvalSingle(w.Cond).Truthy)
                {
                    try
                    {
                        ExecBlock(w.Body);
                    }
                    catch (LuaBreakSignal)
                    {
                        break;
                    }
                }
                break;
            case LuaRepeatStmt rep:
                while (true)
                {
                    var scope = new LuaScope(_env);
                    LuaScope saved = _env;
                    _env = scope;
                    bool done;
                    try
                    {
                        try
                        {
                            foreach (LuaStmt inner in rep.Body.Stmts) ExecStmt(inner);
                        }
                        catch (LuaBreakSignal)
                        {
                            break;
                        }
                        done = EvalSingle(rep.Cond).Truthy;
                    }
                    finally
                    {
                        _env = saved;
                    }
                    if (done) break;
                }
                break;
            case LuaIfStmt iff:
                bool taken = false;
                foreach (var (cond, body) in iff.Clauses)
                {
                    if (EvalSingle(cond).Truthy)
                    {
                        ExecBlock(body);
                        taken = true;
                        break;
                    }
                }
                if (!taken && iff.Else != null) ExecBlock(iff.Else);
                break;
            case LuaNumericForStmt nf:
            {
                LuaValue startV = EvalSingle(nf.Start);
                LuaValue limitV = EvalSingle(nf.Limit);
                LuaValue stepV = nf.Step != null ? EvalSingle(nf.Step) : LuaValue.FromNumber(1);
                if (!startV.TryNumber(out double start) || !limitV.TryNumber(out double limit) || !stepV.TryNumber(out double step))
                    throw Err("for 循环的初值、上限、步长必须是数字");
                if (step == 0) throw Err("for 循环步长不能是 0");
                for (double v = start; step > 0 ? v <= limit : v >= limit; v += step)
                {
                    var scope = new LuaScope(_env);
                    scope.Declare(nf.Name, LuaValue.FromNumber(v));
                    try
                    {
                        ExecBlockInScope(nf.Body, scope);
                    }
                    catch (LuaBreakSignal)
                    {
                        break;
                    }
                }
                break;
            }
            case LuaGenericForStmt gf:
            {
                LuaValue[] init = EvalExprListMulti(gf.Exprs);
                LuaValue iterator = init.Length > 0 ? init[0] : LuaValue.Nil;
                LuaValue state = init.Length > 1 ? init[1] : LuaValue.Nil;
                LuaValue control = init.Length > 2 ? init[2] : LuaValue.Nil;
                while (true)
                {
                    LuaValue[] step = CallValue(iterator, new[] { state, control });
                    if (step.Length == 0 || step[0].IsNil) break;
                    control = step[0];
                    var scope = new LuaScope(_env);
                    for (int i = 0; i < gf.Names.Count; i++)
                        scope.Declare(gf.Names[i], i < step.Length ? step[i] : LuaValue.Nil);
                    try
                    {
                        ExecBlockInScope(gf.Body, scope);
                    }
                    catch (LuaBreakSignal)
                    {
                        break;
                    }
                }
                break;
            }
            case LuaLocalDeclStmt ld:
            {
                LuaValue[] values = EvalExprListMulti(ld.Exprs);
                for (int i = 0; i < ld.Names.Count; i++)
                    _env.Declare(ld.Names[i], i < values.Length ? values[i] : LuaValue.Nil);
                break;
            }
            case LuaLocalFunctionStmt lf:
            {
                _env.Declare(lf.Name, LuaValue.Nil);
                var closure = new LuaClosure(lf.Func.Params, lf.Func.Vararg, lf.Func.Body, _env);
                _env.Declare(lf.Name, LuaValue.FromFunction(closure));
                break;
            }
            case LuaAssignStmt asg:
            {
                LuaValue[] values = EvalExprListMulti(asg.Values);
                var targets = new List<(LuaTable? Table, LuaValue Key)>();
                foreach (LuaExpr target in asg.Targets)
                {
                    if (target is LuaIndexExpr idx)
                    {
                        LuaValue obj = EvalSingle(idx.Obj);
                        LuaValue key = EvalSingle(idx.Key);
                        if (obj.Kind != LuaKind.Table)
                            throw Err($"尝试给 {obj.TypeName} 值的字段赋值");
                        _ = KeyForRead(obj.AsTable, key);
                        targets.Add((obj.AsTable, key));
                    }
                    else
                    {
                        targets.Add((null, LuaValue.Nil));
                    }
                }
                for (int i = 0; i < asg.Targets.Count; i++)
                {
                    LuaValue val = i < values.Length ? values[i] : LuaValue.Nil;
                    if (asg.Targets[i] is LuaVarExpr v)
                    {
                        if (!_env.TrySet(v.Name, val)) Globals.Declare(v.Name, val);
                    }
                    else
                    {
                        var (table, key) = targets[i];
                        try
                        {
                            table!.Set(key, val);
                        }
                        catch (LuaRuntimeException ex)
                        {
                            throw Err(ex.Message);
                        }
                    }
                }
                break;
            }
            case LuaCallStmt cs:
                _ = EvalMultiExpr(cs.Call);
                break;
            case LuaReturnStmt ret:
                throw new LuaReturnSignal(EvalExprListMulti(ret.Values));
            case LuaBreakStmt:
                throw new LuaBreakSignal();
        }
    }

    private static LuaValue KeyForRead(LuaTable table, LuaValue key)
    {
        _ = table;
        return key;
    }

    private LuaValue[] EvalExprListMulti(List<LuaExpr> exprs)
    {
        if (exprs.Count == 0) return Array.Empty<LuaValue>();
        var result = new List<LuaValue>(exprs.Count);
        for (int i = 0; i < exprs.Count; i++)
        {
            if (i == exprs.Count - 1 && (exprs[i] is LuaCallExpr || exprs[i] is LuaVarargExpr))
            {
                result.AddRange(EvalMultiExpr(exprs[i]));
            }
            else
            {
                result.Add(EvalSingle(exprs[i]));
            }
        }
        return result.ToArray();
    }

    private LuaValue EvalSingle(LuaExpr expr)
    {
        if (expr is LuaCallExpr || expr is LuaVarargExpr)
        {
            LuaValue[] values = EvalMultiExpr(expr);
            return values.Length > 0 ? values[0] : LuaValue.Nil;
        }
        return EvalValue(expr);
    }

    private LuaValue[] EvalMultiExpr(LuaExpr expr)
    {
        _line = expr.Line;
        if (expr is LuaCallExpr call) return EvalCall(call);
        if (expr is LuaVarargExpr) return _env.GetVarargs();
        return new[] { EvalValue(expr) };
    }

    private LuaValue[] EvalCall(LuaCallExpr call)
    {
        if (call.IsMethod)
        {
            LuaValue self = EvalSingle(call.Self!);
            var args = new List<LuaValue> { self };
            foreach (LuaExpr a in call.Args)
            {
                if (a == call.Args[call.Args.Count - 1] && (a is LuaCallExpr || a is LuaVarargExpr))
                    args.AddRange(EvalMultiExpr(a));
                else
                    args.Add(EvalSingle(a));
            }
            LuaValue method = LookupMember(self, call.MethodName);
            if (method.Kind != LuaKind.Function)
                throw Err($"方法「{call.MethodName}」不存在（{self.TypeName}）");
            return CallValue(method, args.ToArray());
        }
        else
        {
            LuaValue callee = EvalSingle(call.Callee!);
            var args = new List<LuaValue>(call.Args.Count);
            for (int i = 0; i < call.Args.Count; i++)
            {
                LuaExpr a = call.Args[i];
                if (i == call.Args.Count - 1 && (a is LuaCallExpr || a is LuaVarargExpr))
                    args.AddRange(EvalMultiExpr(a));
                else
                    args.Add(EvalSingle(a));
            }
            return CallValue(callee, args.ToArray());
        }
    }

    private LuaValue LookupMember(LuaValue obj, string name)
    {
        if (obj.Kind == LuaKind.Table)
        {
            return obj.AsTable.GetString(name);
        }
        if (obj.Kind == LuaKind.String)
        {
            LuaValue stringLib = GetGlobal("string");
            if (stringLib.Kind == LuaKind.Table) return stringLib.AsTable.GetString(name);
            return LuaValue.Nil;
        }
        throw Err($"尝试索引 {obj.TypeName} 值（取方法「{name}」）");
    }

    private LuaValue EvalValue(LuaExpr expr)
    {
        _line = expr.Line;
        switch (expr)
        {
            case LuaNilExpr:
                return LuaValue.Nil;
            case LuaBoolExpr b:
                return LuaValue.FromBool(b.Value);
            case LuaNumberExpr n:
                return LuaValue.FromNumber(n.Value);
            case LuaStringExpr s:
                return LuaValue.FromString(s.Value);
            case LuaVarExpr v:
                return _env.TryGet(v.Name, out LuaValue val) ? val : LuaValue.Nil;
            case LuaIndexExpr idx:
            {
                LuaValue obj = EvalSingle(idx.Obj);
                LuaValue key = EvalSingle(idx.Key);
                if (obj.Kind == LuaKind.Table)
                {
                    try
                    {
                        return obj.AsTable.Get(key);
                    }
                    catch (LuaRuntimeException ex)
                    {
                        throw Err(ex.Message);
                    }
                }
                if (obj.Kind == LuaKind.String)
                {
                    if (key.Kind == LuaKind.String)
                    {
                        LuaValue stringLib = GetGlobal("string");
                        if (stringLib.Kind == LuaKind.Table) return stringLib.AsTable.GetString(key.AsString);
                    }
                    return LuaValue.Nil;
                }
                throw Err($"尝试索引 {obj.TypeName} 值");
            }
            case LuaTableExpr t:
                return LuaValue.FromTable(EvalTable(t));
            case LuaFunctionExpr f:
                return LuaValue.FromFunction(new LuaClosure(f.Params, f.Vararg, f.Body, _env));
            case LuaUnaryExpr u:
                return EvalUnary(u);
            case LuaBinaryExpr bin:
                return EvalBinary(bin);
            case LuaCallExpr:
            case LuaVarargExpr:
            {
                LuaValue[] values = EvalMultiExpr(expr);
                return values.Length > 0 ? values[0] : LuaValue.Nil;
            }
            default:
                return LuaValue.Nil;
        }
    }

    private LuaTable EvalTable(LuaTableExpr expr)
    {
        var table = new LuaTable();
        int arrayIndex = 1;
        for (int i = 0; i < expr.Items.Count; i++)
        {
            var (keyExpr, keyValExpr) = expr.Items[i];
            if (keyExpr != null)
            {
                LuaValue key = EvalSingle(keyExpr);
                LuaValue val = EvalSingle(keyValExpr);
                try
                {
                    table.Set(key, val);
                }
                catch (LuaRuntimeException ex)
                {
                    throw Err(ex.Message);
                }
            }
            else if (i == expr.Items.Count - 1 && (keyValExpr is LuaCallExpr || keyValExpr is LuaVarargExpr))
            {
                foreach (LuaValue val in EvalMultiExpr(keyValExpr))
                    table.Set(LuaValue.FromNumber(arrayIndex++), val);
            }
            else
            {
                table.Set(LuaValue.FromNumber(arrayIndex++), EvalSingle(keyValExpr));
            }
        }
        return table;
    }

    private LuaValue EvalUnary(LuaUnaryExpr expr)
    {
        LuaValue v = EvalSingle(expr.Operand);
        switch (expr.Op)
        {
            case "not":
                return LuaValue.FromBool(!v.Truthy);
            case "-":
                if (v.TryNumber(out double num)) return LuaValue.FromNumber(-num);
                throw Err($"尝试对 {v.TypeName} 值取负");
            case "#":
                if (v.Kind == LuaKind.String) return LuaValue.FromNumber(v.AsString.Length);
                if (v.Kind == LuaKind.Table) return LuaValue.FromNumber(v.AsTable.Length());
                throw Err($"尝试取 {v.TypeName} 值的长度");
            default:
                throw Err($"不支持的运算符「{expr.Op}」");
        }
    }

    private LuaValue EvalBinary(LuaBinaryExpr expr)
    {
        if (expr.Op == "and")
        {
            LuaValue l = EvalSingle(expr.Left);
            return l.Truthy ? EvalSingle(expr.Right) : l;
        }
        if (expr.Op == "or")
        {
            LuaValue l = EvalSingle(expr.Left);
            return l.Truthy ? l : EvalSingle(expr.Right);
        }

        LuaValue left = EvalSingle(expr.Left);
        LuaValue right = EvalSingle(expr.Right);

        switch (expr.Op)
        {
            case "==":
                return LuaValue.FromBool(left.RawEquals(right));
            case "~=":
                return LuaValue.FromBool(!left.RawEquals(right));
            case "<":
            case "<=":
            case ">":
            case ">=":
                return Compare(expr.Op, left, right);
            case "..":
                return Concat(left, right);
            case "+":
            case "-":
            case "*":
            case "/":
            case "%":
            case "^":
                return Arith(expr.Op, left, right);
            default:
                throw Err($"不支持的运算符「{expr.Op}」");
        }
    }

    private LuaValue Compare(string op, LuaValue left, LuaValue right)
    {
        int cmp;
        if (left.Kind == LuaKind.Number && right.Kind == LuaKind.Number)
        {
            if (double.IsNaN(left.Number) || double.IsNaN(right.Number)) return LuaValue.False;
            cmp = left.Number.CompareTo(right.Number);
        }
        else if (left.Kind == LuaKind.String && right.Kind == LuaKind.String)
        {
            cmp = string.CompareOrdinal(left.AsString, right.AsString);
        }
        else
        {
            throw Err($"尝试比较 {left.TypeName} 与 {right.TypeName}");
        }
        return LuaValue.FromBool(op switch
        {
            "<" => cmp < 0,
            "<=" => cmp <= 0,
            ">" => cmp > 0,
            ">=" => cmp >= 0,
            _ => false,
        });
    }

    private LuaValue Concat(LuaValue left, LuaValue right)
    {
        if ((left.Kind == LuaKind.String || left.Kind == LuaKind.Number)
            && (right.Kind == LuaKind.String || right.Kind == LuaKind.Number))
        {
            return LuaValue.FromString(left.Display() + right.Display());
        }
        throw Err($"尝试拼接 {left.TypeName} 与 {right.TypeName}");
    }

    private LuaValue Arith(string op, LuaValue left, LuaValue right)
    {
        if (!left.TryNumber(out double a) || !right.TryNumber(out double b))
            throw Err($"尝试对 {left.TypeName} / {right.TypeName} 做算术运算");
        double r;
        switch (op)
        {
            case "+": r = a + b; break;
            case "-": r = a - b; break;
            case "*": r = a * b; break;
            case "/": r = a / b; break;
            case "%":
                r = a - Math.Floor(a / b) * b;
                break;
            case "^": r = Math.Pow(a, b); break;
            default: throw Err($"不支持的运算符「{op}」");
        }
        return LuaValue.FromNumber(r);
    }
}
