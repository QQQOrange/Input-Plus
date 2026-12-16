using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.IO.Compression;
using System.Text;

namespace InputPlus.Core.Qbar.Content;

/// <summary>PDF 带口令加密（或声明的加密字典）时抛出；名字里带 Encrypt，抽取层据此归因为 encrypted。</summary>
internal sealed class PdfEncryptedException : Exception
{
    public PdfEncryptedException() : base("PDF 已加密") { }
}

/// <summary>PDF 语法树里的值。</summary>
internal abstract class PdfValue { }

internal sealed class PdfNull : PdfValue
{
    public static readonly PdfNull Instance = new();
}

internal sealed class PdfBool : PdfValue
{
    public readonly bool Value;
    public PdfBool(bool value) => Value = value;
}

internal sealed class PdfNumber : PdfValue
{
    public readonly double Value;
    public PdfNumber(double value) => Value = value;
    public int IntValue => (int)Value;
}

internal sealed class PdfName : PdfValue
{
    public readonly string Value;
    public PdfName(string value) => Value = value;
}

internal sealed class PdfString : PdfValue
{
    public readonly byte[] Bytes;
    public PdfString(byte[] bytes) => Bytes = bytes;
}

internal sealed class PdfKeyword : PdfValue
{
    public readonly string Value;
    public PdfKeyword(string value) => Value = value;
}

internal sealed class PdfRef : PdfValue
{
    public readonly int Num;
    public readonly int Gen;
    public PdfRef(int num, int gen)
    {
        Num = num;
        Gen = gen;
    }
}

internal sealed class PdfArray : PdfValue
{
    public readonly List<PdfValue> Items = new();
}

internal sealed class PdfDict : PdfValue
{
    public readonly Dictionary<string, PdfValue> Map = new(StringComparer.Ordinal);
}

internal sealed class PdfStream : PdfValue
{
    public readonly PdfDict Dict;
    public readonly byte[] Raw;
    public PdfStream(PdfDict dict, byte[] raw)
    {
        Dict = dict;
        Raw = raw;
    }
}

/// <summary>PDF 词法 / 语法分析：数字、名字、字符串、字典、数组、间接引用。</summary>
internal sealed class PdfLexer
{
    private readonly byte[] _data;
    public int Pos;

    public PdfLexer(byte[] data, int pos = 0)
    {
        _data = data;
        Pos = pos;
    }

    public int Length => _data.Length;
    public int Remaining => _data.Length - Pos;

    public static bool IsWhitespace(byte b)
        => b == 0 || b == 9 || b == 10 || b == 12 || b == 13 || b == 32;

    public static bool IsDelimiter(byte b)
        => b == (byte)'(' || b == (byte)')' || b == (byte)'<' || b == (byte)'>'
        || b == (byte)'[' || b == (byte)']' || b == (byte)'{' || b == (byte)'}'
        || b == (byte)'/' || b == (byte)'%';

    public static bool IsTokenEnd(byte b) => IsWhitespace(b) || IsDelimiter(b);

    public void SkipWhitespace()
    {
        while (Pos < _data.Length)
        {
            byte b = _data[Pos];
            if (IsWhitespace(b))
            {
                Pos++;
                continue;
            }
            if (b == (byte)'%')
            {
                while (Pos < _data.Length && _data[Pos] != (byte)'\r' && _data[Pos] != (byte)'\n') Pos++;
                continue;
            }
            break;
        }
    }

    /// <summary>读一个普通词（关键字或数字记号）。单引号/双引号是单独的运算符。</summary>
    public bool TryReadKeyword(out string word)
    {
        SkipWhitespace();
        word = "";
        if (Pos >= _data.Length) return false;
        byte b0 = _data[Pos];
        if (b0 == (byte)'\'' || b0 == (byte)'"')
        {
            Pos++;
            word = ((char)b0).ToString();
            return true;
        }
        int start = Pos;
        while (Pos < _data.Length && !IsTokenEnd(_data[Pos])) Pos++;
        if (Pos == start) return false;
        word = Encoding.Latin1.GetString(_data, start, Pos - start);
        return true;
    }

    /// <summary>读一个整数记号（跳过空白；不合法时回到原位置并返回 false）。</summary>
    public bool TryReadInt(out long value)
    {
        SkipWhitespace();
        value = 0;
        if (Pos >= _data.Length) return false;
        int start = Pos;
        bool negative = false;
        if (_data[Pos] == (byte)'+' || _data[Pos] == (byte)'-')
        {
            negative = _data[Pos] == (byte)'-';
            Pos++;
        }
        long acc = 0;
        int digits = 0;
        while (Pos < _data.Length && _data[Pos] >= (byte)'0' && _data[Pos] <= (byte)'9')
        {
            if (acc < long.MaxValue / 10) acc = acc * 10 + (_data[Pos] - (byte)'0');
            Pos++;
            digits++;
        }
        if (digits == 0)
        {
            Pos = start;
            return false;
        }
        value = negative ? -acc : acc;
        return true;
    }

    public PdfValue ParseValue(int depth = 0)
    {
        if (depth > 64) throw new InvalidDataException("PDF 嵌套过深");
        SkipWhitespace();
        if (Pos >= _data.Length) throw new InvalidDataException("PDF 意外结束");

        byte b = _data[Pos];
        switch (b)
        {
            case (byte)'/':
                return ReadName();
            case (byte)'(':
                return new PdfString(ReadLiteralString());
            case (byte)'<':
                if (Pos + 1 < _data.Length && _data[Pos + 1] == (byte)'<')
                    return ReadDictionary(depth);
                return new PdfString(ReadHexString());
            case (byte)'[':
                return ReadArray(depth);
            case (byte)'\'':
            case (byte)'"':
                Pos++;
                return new PdfKeyword(((char)b).ToString());
            case (byte)']':
            case (byte)')':
            case (byte)'>':
            case (byte)'}':
            case (byte)'{':
                throw new InvalidDataException("PDF 出现意外的分隔符");
        }

        if (b == (byte)'+' || b == (byte)'-' || b == (byte)'.' || (b >= (byte)'0' && b <= (byte)'9'))
            return ReadNumberOrRef();

        return ReadKeywordValue();
    }

    public void SkipInlineImage()
    {
        /* 内联图像数据是裸字节，按关键字扫会撞上假 token；直接找带边界的 EI 结束符。 */
        int p = Pos;
        while (p + 1 < _data.Length)
        {
            if (_data[p] == (byte)'E' && _data[p + 1] == (byte)'I')
            {
                bool before = p == 0 || IsTokenEnd(_data[p - 1]);
                bool after = p + 2 >= _data.Length || IsTokenEnd(_data[p + 2]);
                if (before && after)
                {
                    Pos = p + 2;
                    return;
                }
            }
            p++;
        }
        Pos = _data.Length;
    }

    private PdfName ReadName()
    {
        Pos++; // '/'
        var bytes = new List<byte>(16);
        while (Pos < _data.Length && !IsTokenEnd(_data[Pos]))
        {
            byte b = _data[Pos++];
            if (b == (byte)'#' && Pos + 1 < _data.Length
                && TryHexNibble(_data[Pos], out int hi) && TryHexNibble(_data[Pos + 1], out int lo))
            {
                bytes.Add((byte)((hi << 4) | lo));
                Pos += 2;
            }
            else
            {
                bytes.Add(b);
            }
        }
        return new PdfName(Encoding.Latin1.GetString(bytes.ToArray()));
    }

    private byte[] ReadLiteralString()
    {
        Pos++; // '('
        var ms = new MemoryStream();
        int nesting = 1;
        while (Pos < _data.Length)
        {
            byte b = _data[Pos++];
            if (b == (byte)'\\')
            {
                if (Pos >= _data.Length) break;
                byte c = _data[Pos++];
                switch (c)
                {
                    case (byte)'n': ms.WriteByte((byte)'\n'); break;
                    case (byte)'r': ms.WriteByte((byte)'\r'); break;
                    case (byte)'t': ms.WriteByte((byte)'\t'); break;
                    case (byte)'b': ms.WriteByte((byte)'\b'); break;
                    case (byte)'f': ms.WriteByte((byte)'\f'); break;
                    case (byte)'(': ms.WriteByte((byte)'('); break;
                    case (byte)')': ms.WriteByte((byte)')'); break;
                    case (byte)'\\': ms.WriteByte((byte)'\\'); break;
                    case (byte)'\r':
                        if (Pos < _data.Length && _data[Pos] == (byte)'\n') Pos++;
                        break;
                    case (byte)'\n':
                        break;
                    default:
                        if (c >= (byte)'0' && c <= (byte)'7')
                        {
                            int value = c - (byte)'0';
                            for (int k = 0; k < 2 && Pos < _data.Length; k++)
                            {
                                byte d = _data[Pos];
                                if (d < (byte)'0' || d > (byte)'7') break;
                                value = value * 8 + (d - (byte)'0');
                                Pos++;
                            }
                            ms.WriteByte((byte)value);
                        }
                        else
                        {
                            ms.WriteByte(c);
                        }
                        break;
                }
                continue;
            }
            if (b == (byte)'(')
            {
                nesting++;
                ms.WriteByte(b);
                continue;
            }
            if (b == (byte)')')
            {
                nesting--;
                if (nesting == 0) break;
                ms.WriteByte(b);
                continue;
            }
            if (b == (byte)'\r')
            {
                if (Pos < _data.Length && _data[Pos] == (byte)'\n') Pos++;
                ms.WriteByte((byte)'\n');
                continue;
            }
            ms.WriteByte(b);
        }
        return ms.ToArray();
    }

    private byte[] ReadHexString()
    {
        Pos++; // '<'
        var bytes = new List<byte>(32);
        int hi = -1;
        while (Pos < _data.Length)
        {
            byte b = _data[Pos++];
            if (b == (byte)'>') break;
            if (IsWhitespace(b)) continue;
            if (!TryHexNibble(b, out int nibble)) continue;
            if (hi < 0)
            {
                hi = nibble;
            }
            else
            {
                bytes.Add((byte)((hi << 4) | nibble));
                hi = -1;
            }
        }
        if (hi >= 0) bytes.Add((byte)(hi << 4));
        return bytes.ToArray();
    }

    private PdfArray ReadArray(int depth)
    {
        Pos++; // '['
        var arr = new PdfArray();
        while (true)
        {
            SkipWhitespace();
            if (Pos >= _data.Length) throw new InvalidDataException("PDF 数组未闭合");
            if (_data[Pos] == (byte)']')
            {
                Pos++;
                return arr;
            }
            arr.Items.Add(ParseValue(depth + 1));
        }
    }

    private PdfDict ReadDictionary(int depth)
    {
        Pos += 2; // '<<'
        var dict = new PdfDict();
        while (true)
        {
            SkipWhitespace();
            if (Pos + 1 < _data.Length && _data[Pos] == (byte)'>' && _data[Pos + 1] == (byte)'>')
            {
                Pos += 2;
                return dict;
            }
            if (Pos >= _data.Length) throw new InvalidDataException("PDF 字典未闭合");
            if (_data[Pos] != (byte)'/') throw new InvalidDataException("PDF 字典键不是名字");
            PdfName key = ReadName();
            PdfValue value = ParseValue(depth + 1);
            dict.Map[key.Value] = value;
        }
    }

    private PdfValue ReadKeywordValue()
    {
        int start = Pos;
        while (Pos < _data.Length && !IsTokenEnd(_data[Pos])) Pos++;
        if (Pos == start) throw new InvalidDataException("PDF 出现无法识别的记号");
        string word = Encoding.Latin1.GetString(_data, start, Pos - start);
        return word switch
        {
            "true" => new PdfBool(true),
            "false" => new PdfBool(false),
            "null" => PdfNull.Instance,
            _ => new PdfKeyword(word),
        };
    }

    private PdfValue ReadNumberOrRef()
    {
        int start = Pos;
        while (Pos < _data.Length && !IsTokenEnd(_data[Pos])) Pos++;
        string token = Encoding.Latin1.GetString(_data, start, Pos - start);
        if (!double.TryParse(token, NumberStyles.Float, CultureInfo.InvariantCulture, out double number))
            throw new InvalidDataException("PDF 数字不合法");

        bool integer = token.IndexOfAny(new[] { '.', 'e', 'E' }) < 0;
        int afterNumber = Pos;
        if (integer && number >= int.MinValue && number <= int.MaxValue)
        {
            SkipWhitespace();
            int p = Pos;
            long gen = 0;
            bool digits = false;
            while (Pos < _data.Length && _data[Pos] >= (byte)'0' && _data[Pos] <= (byte)'9')
            {
                gen = gen * 10 + (_data[Pos] - (byte)'0');
                Pos++;
                digits = true;
            }
            if (digits)
            {
                SkipWhitespace();
                if (Pos < _data.Length && _data[Pos] == (byte)'R'
                    && (Pos + 1 >= _data.Length || IsTokenEnd(_data[Pos + 1])))
                {
                    Pos++;
                    return new PdfRef((int)number, (int)gen);
                }
            }
            Pos = p;
        }
        Pos = afterNumber;
        return new PdfNumber(number);
    }

    public static bool TryHexNibble(byte b, out int value)
    {
        if (b >= (byte)'0' && b <= (byte)'9') { value = b - (byte)'0'; return true; }
        if (b >= (byte)'a' && b <= (byte)'f') { value = b - (byte)'a' + 10; return true; }
        if (b >= (byte)'A' && b <= (byte)'F') { value = b - (byte)'A' + 10; return true; }
        value = 0;
        return false;
    }
}

/// <summary>PDF 文档：交叉引用表 / 对象流 / 流解码 / 页面树。</summary>
internal sealed class PdfDocument
{
    private readonly byte[] _data;
    private readonly Dictionary<int, long> _offsets = new();
    private readonly Dictionary<int, (int Stream, int Index)> _compressed = new();
    private readonly Dictionary<int, PdfValue> _cache = new();
    private readonly Dictionary<PdfStream, byte[]> _decoded = new();
    private readonly HashSet<int> _loading = new();
    private readonly PdfDict _trailer = new();
    private readonly PdfDict _catalog;

    public PdfDocument(byte[] data)
    {
        _data = data;
        if (data.Length < 8 || !StartsWith(data, 0, "%PDF-"))
            throw new InvalidDataException("不是 PDF 文件");

        ParseXrefChain();
        if (!_trailer.Map.ContainsKey("Root"))
            RebuildByScan();

        if (_trailer.Map.TryGetValue("Encrypt", out PdfValue? enc) && enc is not PdfNull)
        {
            throw new PdfEncryptedException();
        }

        if (!_trailer.Map.TryGetValue("Root", out PdfValue? root)
            || Resolve(root) is not PdfDict catalog)
        {
            throw new InvalidDataException("PDF 缺少 Root 目录对象");
        }
        _catalog = catalog;
    }

    public static PdfValue DictGet(PdfDict dict, string key)
        => dict.Map.TryGetValue(key, out PdfValue? value) ? value : PdfNull.Instance;

    public PdfValue Resolve(PdfValue? value)
    {
        int guard = 0;
        while (value is PdfRef r && guard++ < 64)
            value = GetObject(r.Num);
        return value ?? PdfNull.Instance;
    }

    public string? AsName(PdfValue? value) => (Resolve(value) as PdfName)?.Value;
    public PdfDict? AsDict(PdfValue? value) => Resolve(value) as PdfDict;
    public int? AsInt(PdfValue? value) => Resolve(value) is PdfNumber n ? (int)n.Value : null;

    private PdfValue GetObject(int num)
    {
        if (_cache.TryGetValue(num, out PdfValue? cached)) return cached;
        if (!_loading.Add(num)) return PdfNull.Instance;
        try
        {
            PdfValue? loaded = null;
            if (_offsets.TryGetValue(num, out long offset) && offset > 0 && offset < _data.Length)
            {
                loaded = ParseIndirectAt((int)offset, allowResolve: true, expectedNum: num);
            }
            else if (_compressed.TryGetValue(num, out var comp))
            {
                loaded = LoadCompressed(num, comp.Stream);
            }
            loaded ??= PdfNull.Instance;
            _cache[num] = loaded;
            return loaded;
        }
        catch (Exception ex) when (ex is InvalidDataException || ex is IOException || ex is OverflowException)
        {
            _cache[num] = PdfNull.Instance;
            return PdfNull.Instance;
        }
        finally
        {
            _loading.Remove(num);
        }
    }

    private PdfValue ParseIndirectAt(int offset, bool allowResolve, int expectedNum = -1)
    {
        var lex = new PdfLexer(_data, offset);
        if (!lex.TryReadInt(out long num) || num < 0 || num > int.MaxValue)
            throw new InvalidDataException("PDF 对象头不合法");
        if (expectedNum >= 0 && num != expectedNum)
            throw new InvalidDataException("PDF 对象号与引用不一致");
        if (!lex.TryReadInt(out long _)) throw new InvalidDataException("PDF 对象缺少代号");
        if (!lex.TryReadKeyword(out string kw) || kw != "obj") throw new InvalidDataException("PDF 对象缺少 obj");
        PdfValue value = lex.ParseValue();

        lex.SkipWhitespace();
        int save = lex.Pos;
        if (lex.TryReadKeyword(out string next) && next == "stream")
        {
            if (value is not PdfDict dict) throw new InvalidDataException("PDF 流缺少字典");
            byte[] raw = ReadStreamBytes(lex, dict, allowResolve);
            return new PdfStream(dict, raw);
        }
        lex.Pos = save;
        return value;
    }

    private byte[] ReadStreamBytes(PdfLexer lex, PdfDict dict, bool allowResolve)
    {
        int pos = lex.Pos;
        if (pos < _data.Length && _data[pos] == (byte)'\r')
        {
            pos++;
            if (pos < _data.Length && _data[pos] == (byte)'\n') pos++;
        }
        else if (pos < _data.Length && _data[pos] == (byte)'\n')
        {
            pos++;
        }
        int start = pos;

        int length = -1;
        if (dict.Map.TryGetValue("Length", out PdfValue? lv))
        {
            if (allowResolve) lv = Resolve(lv);
            if (lv is PdfNumber pn && pn.Value >= 0 && pn.Value < int.MaxValue)
                length = (int)pn.Value;
        }

        if (length >= 0 && start + length <= _data.Length)
        {
            int end = start + length;
            int probe = end;
            int limit = Math.Min(_data.Length, end + 32);
            while (probe < limit && PdfLexer.IsWhitespace(_data[probe])) probe++;
            if (probe + 9 <= _data.Length && Matches(_data, probe, "endstream"))
            {
                var buf = new byte[length];
                Buffer.BlockCopy(_data, start, buf, 0, length);
                return buf;
            }
        }

        int idx = IndexOf(_data, start, "endstream");
        if (idx < 0) throw new InvalidDataException("PDF 流缺少 endstream");
        int rawEnd = idx;
        if (rawEnd > start && _data[rawEnd - 1] == (byte)'\n') rawEnd--;
        if (rawEnd > start && _data[rawEnd - 1] == (byte)'\r') rawEnd--;
        if (rawEnd < start) rawEnd = start;
        var data = new byte[rawEnd - start];
        Buffer.BlockCopy(_data, start, data, 0, rawEnd - start);
        return data;
    }

    private PdfValue LoadCompressed(int num, int streamNum)
    {
        if (GetObject(streamNum) is not PdfStream xs) throw new InvalidDataException("PDF 对象流缺失");
        byte[] data = DecodeStream(xs);
        int count = AsInt(DictGet(xs.Dict, "N")) ?? 0;
        int first = AsInt(DictGet(xs.Dict, "First")) ?? 0;
        var lex = new PdfLexer(data, 0);
        for (int i = 0; i < count; i++)
        {
            if (!lex.TryReadInt(out long objNum) || !lex.TryReadInt(out long relOffset)) break;
            if (objNum == num)
            {
                if (first + relOffset < 0 || first + relOffset >= data.Length)
                    throw new InvalidDataException("PDF 对象流偏移越界");
                var target = new PdfLexer(data, (int)(first + relOffset));
                return target.ParseValue();
            }
        }
        throw new InvalidDataException("PDF 对象流里找不到对象");
    }

    // ─────────────────────────── 交叉引用 ───────────────────────────

    private void ParseXrefChain()
    {
        int offset = FindStartXref();
        var visited = new HashSet<int>();
        while (offset > 0 && offset < _data.Length && visited.Add(offset))
        {
            if (!TryParseXrefAt(offset, out PdfDict? trailer, out int prev, out int hybrid)) break;
            if (trailer != null) MergeTrailer(trailer);
            if (hybrid > 0 && visited.Add(hybrid) && TryParseXrefAt(hybrid, out PdfDict? hybridTrailer, out _, out _) && hybridTrailer != null)
                MergeTrailer(hybridTrailer);
            if (prev <= 0) break;
            offset = prev;
        }
    }

    private bool TryParseXrefAt(int offset, out PdfDict? trailer, out int prev, out int hybrid)
    {
        trailer = null;
        prev = -1;
        hybrid = -1;
        try
        {
            var lex = new PdfLexer(_data, offset);
            lex.SkipWhitespace();
            int save = lex.Pos;
            if (lex.TryReadKeyword(out string kw) && kw == "xref")
                return ParseClassicXref(lex, out trailer, out prev, out hybrid);
            lex.Pos = save;

            PdfValue value = ParseIndirectAt(offset, allowResolve: false);
            if (value is not PdfStream xs) return false;
            ParseXrefStream(xs);
            trailer = xs.Dict;
            prev = AsInt(DictGet(xs.Dict, "Prev")) ?? -1;
            return true;
        }
        catch
        {
            return false;
        }
    }

    private bool ParseClassicXref(PdfLexer lex, out PdfDict? trailer, out int prev, out int hybrid)
    {
        trailer = null;
        prev = -1;
        hybrid = -1;
        while (true)
        {
            lex.SkipWhitespace();
            if (lex.Pos >= _data.Length) return trailer != null;
            int save = lex.Pos;
            if (lex.TryReadKeyword(out string kw) && kw == "trailer")
            {
                lex.SkipWhitespace();
                if (lex.ParseValue() is PdfDict td)
                {
                    trailer = td;
                    prev = AsInt(DictGet(td, "Prev")) ?? -1;
                    hybrid = AsInt(DictGet(td, "XRefStm")) ?? -1;
                    return true;
                }
                return false;
            }
            lex.Pos = save;
            if (!lex.TryReadInt(out long start) || !lex.TryReadInt(out long count)) return false;
            if (count < 0 || count > 1_000_000) return false;
            for (long i = 0; i < count; i++)
            {
                if (!lex.TryReadInt(out long objOffset)) return false;
                if (!lex.TryReadInt(out long _)) return false;
                lex.SkipWhitespace();
                if (lex.Pos >= _data.Length) return false;
                byte flag = _data[lex.Pos++];
                int num = (int)(start + i);
                if (flag == (byte)'n' && objOffset > 0 && objOffset < _data.Length && !_offsets.ContainsKey(num))
                    _offsets[num] = objOffset;
            }
        }
    }

    private void ParseXrefStream(PdfStream xs)
    {
        byte[] decoded = DecodeStream(xs);
        PdfDict dict = xs.Dict;
        if (Resolve(DictGet(dict, "W")) is not PdfArray wArr || wArr.Items.Count < 3)
            throw new InvalidDataException("PDF 交叉引用流缺少 W");
        int[] w = new int[3];
        for (int i = 0; i < 3; i++)
        {
            if (Resolve(wArr.Items[i]) is not PdfNumber n || n.Value < 0 || n.Value > 8)
                throw new InvalidDataException("PDF 交叉引用流 W 不合法");
            w[i] = (int)n.Value;
        }
        if (w[0] + w[1] + w[2] <= 0) throw new InvalidDataException("PDF 交叉引用流 W 全为零");

        var ranges = new List<(int Start, int Count)>();
        if (Resolve(DictGet(dict, "Index")) is PdfArray indexArr && indexArr.Items.Count >= 2)
        {
            for (int i = 0; i + 1 < indexArr.Items.Count; i += 2)
            {
                int start = AsInt(indexArr.Items[i]) ?? 0;
                int count = AsInt(indexArr.Items[i + 1]) ?? 0;
                if (count > 0) ranges.Add((start, count));
            }
        }
        else
        {
            int size = AsInt(DictGet(dict, "Size")) ?? 0;
            if (size > 0) ranges.Add((0, size));
        }

        int pos = 0;
        foreach ((int start, int count) in ranges)
        {
            for (int i = 0; i < count; i++)
            {
                if (pos + w[0] + w[1] + w[2] > decoded.Length) return;
                long f1 = ReadBigEndian(decoded, ref pos, w[0]);
                long f2 = ReadBigEndian(decoded, ref pos, w[1]);
                long f3 = ReadBigEndian(decoded, ref pos, w[2]);
                int type = w[0] == 0 ? 1 : (int)f1;
                int num = start + i;
                if (type == 1)
                {
                    if (f2 > 0 && f2 < _data.Length && !_offsets.ContainsKey(num))
                        _offsets[num] = f2;
                }
                else if (type == 2)
                {
                    if (f2 >= 0 && f2 < int.MaxValue && f3 >= 0 && f3 < int.MaxValue)
                        _compressed[num] = ((int)f2, (int)f3);
                }
            }
        }
    }

    private static long ReadBigEndian(byte[] data, ref int pos, int width)
    {
        long value = 0;
        for (int i = 0; i < width; i++) value = (value << 8) | data[pos++];
        return value;
    }

    private void MergeTrailer(PdfDict dict)
    {
        foreach (var kv in dict.Map)
        {
            if (!_trailer.Map.ContainsKey(kv.Key)) _trailer.Map[kv.Key] = kv.Value;
        }
    }

    private int FindStartXref()
    {
        int idx = LastIndexOf(_data, "startxref");
        if (idx < 0) return -1;
        var lex = new PdfLexer(_data, idx + 9);
        return lex.TryReadInt(out long value) ? (int)value : -1;
    }

    /// <summary>交叉引用表损坏时的兜底：顺序扫描所有 “N G obj” 头，并找 trailer / Catalog。</summary>
    private void RebuildByScan()
    {
        if (_offsets.Count == 0)
        {
            for (int i = 0; i + 2 < _data.Length; i++)
            {
                if (_data[i] != (byte)'o' || _data[i + 1] != (byte)'b' || _data[i + 2] != (byte)'j') continue;
                if (i + 3 < _data.Length && !PdfLexer.IsTokenEnd(_data[i + 3])) continue;
                int p = i - 1;
                if (p < 0 || !PdfLexer.IsWhitespace(_data[p])) continue;
                while (p >= 0 && PdfLexer.IsWhitespace(_data[p])) p--;
                int genEnd = p;
                while (p >= 0 && _data[p] >= (byte)'0' && _data[p] <= (byte)'9') p--;
                if (p == genEnd) continue;
                if (p >= 0 && !PdfLexer.IsTokenEnd(_data[p])) continue;
                while (p >= 0 && PdfLexer.IsWhitespace(_data[p])) p--;
                int numEnd = p;
                while (p >= 0 && _data[p] >= (byte)'0' && _data[p] <= (byte)'9') p--;
                if (p == numEnd) continue;
                int numStart = p + 1;
                if (p >= 0 && !PdfLexer.IsTokenEnd(_data[p])) continue;
                string numStr = Encoding.Latin1.GetString(_data, numStart, numEnd - numStart + 1);
                if (!int.TryParse(numStr, NumberStyles.None, CultureInfo.InvariantCulture, out int num)) continue;
                if (!_offsets.ContainsKey(num)) _offsets[num] = numStart;
            }
        }

        if (!_trailer.Map.ContainsKey("Root"))
        {
            int from = 0;
            while (true)
            {
                int idx = IndexOf(_data, from, "trailer");
                if (idx < 0) break;
                try
                {
                    var lex = new PdfLexer(_data, idx + 7);
                    if (lex.ParseValue() is PdfDict td) MergeTrailer(td);
                }
                catch
                {
                    // 坏 trailer 跳过，继续找下一个
                }
                from = idx + 7;
            }
        }

        if (!_trailer.Map.ContainsKey("Root"))
        {
            foreach (int num in _offsets.Keys)
            {
                if (GetObject(num) is PdfDict d && AsName(DictGet(d, "Type")) == "Catalog")
                {
                    _trailer.Map["Root"] = new PdfRef(num, 0);
                    break;
                }
            }
        }
    }

    // ─────────────────────────── 流解码 ───────────────────────────

    public byte[] DecodeStream(PdfStream stream)
    {
        if (_decoded.TryGetValue(stream, out byte[]? cached)) return cached;

        byte[] current = stream.Raw;
        PdfValue filterVal = Resolve(DictGet(stream.Dict, "Filter"));
        PdfValue parmsVal = Resolve(DictGet(stream.Dict, "DecodeParms"));

        var filters = new List<string>();
        if (filterVal is PdfName single) filters.Add(single.Value);
        else if (filterVal is PdfArray arr)
        {
            foreach (PdfValue item in arr.Items)
            {
                string? name = AsName(item);
                if (name != null) filters.Add(name);
            }
        }

        for (int i = 0; i < filters.Count; i++)
        {
            PdfDict? parms = null;
            if (parmsVal is PdfDict pd && filters.Count == 1) parms = pd;
            else if (parmsVal is PdfArray pa && i < pa.Items.Count) parms = Resolve(pa.Items[i]) as PdfDict;
            current = ApplyFilter(filters[i], current, parms);
        }

        _decoded[stream] = current;
        return current;
    }

    private static byte[] ApplyFilter(string name, byte[] data, PdfDict? parms)
    {
        switch (name)
        {
            case "FlateDecode":
            case "Fl":
                return FlateDecode(data, parms);
            case "ASCIIHexDecode":
            case "AHx":
                return AsciiHexDecode(data);
            case "ASCII85Decode":
            case "A85":
                return Ascii85Decode(data);
            case "Crypt":
                return data;
            default:
                throw new InvalidDataException("不支持的 PDF 流过滤器：" + name);
        }
    }

    private static byte[] FlateDecode(byte[] data, PdfDict? parms)
    {
        byte[] inflated;
        try
        {
            inflated = Inflate(data, preferZlibHeader: true);
        }
        catch
        {
            inflated = Inflate(data, preferZlibHeader: false);
        }
        return ApplyPredictor(inflated, parms);
    }

    private static byte[] Inflate(byte[] data, bool preferZlibHeader)
    {
        if (data.Length == 0) return Array.Empty<byte>();
        int start = 0;
        if (preferZlibHeader && data.Length >= 2 && (data[0] & 0x0F) == 8
            && (((data[0] << 8) | data[1]) % 31) == 0)
        {
            start = 2;
        }
        using var input = new MemoryStream(data, start, data.Length - start, writable: false);
        using var deflate = new DeflateStream(input, CompressionMode.Decompress);
        using var output = new MemoryStream();
        deflate.CopyTo(output);
        return output.ToArray();
    }

    private static byte[] ApplyPredictor(byte[] data, PdfDict? parms)
    {
        if (parms == null) return data;
        int predictor = ReadParmInt(parms, "Predictor", 1);
        if (predictor <= 1) return data;
        int colors = ReadParmInt(parms, "Colors", 1);
        int bits = ReadParmInt(parms, "BitsPerComponent", 8);
        int columns = ReadParmInt(parms, "Columns", 1);
        if (colors < 1 || colors > 32) colors = 1;
        if (bits < 1 || bits > 16) bits = 8;
        if (columns < 1 || columns > 1_000_000) columns = 1;

        int bytesPerPixel = Math.Max(1, (colors * bits + 7) / 8);
        int rowLength = (columns * colors * bits + 7) / 8;

        if (predictor == 2)
        {
            var result = (byte[])data.Clone();
            for (int row = 0; row + rowLength <= result.Length; row += rowLength)
            {
                for (int i = bytesPerPixel; i < rowLength; i++)
                    result[row + i] = (byte)(result[row + i] + result[row + i - bytesPerPixel]);
            }
            return result;
        }

        int stride = rowLength + 1;
        if (stride <= 1) return data;
        using var output = new MemoryStream(data.Length);
        var prev = new byte[rowLength];
        var cur = new byte[rowLength];
        for (int pos = 0; pos + stride <= data.Length; pos += stride)
        {
            int type = data[pos];
            Buffer.BlockCopy(data, pos + 1, cur, 0, rowLength);
            switch (type)
            {
                case 0:
                    break;
                case 1:
                    for (int i = bytesPerPixel; i < rowLength; i++)
                        cur[i] = (byte)(cur[i] + cur[i - bytesPerPixel]);
                    break;
                case 2:
                    for (int i = 0; i < rowLength; i++)
                        cur[i] = (byte)(cur[i] + prev[i]);
                    break;
                case 3:
                    for (int i = 0; i < rowLength; i++)
                    {
                        int left = i >= bytesPerPixel ? cur[i - bytesPerPixel] : 0;
                        cur[i] = (byte)(cur[i] + ((left + prev[i]) >> 1));
                    }
                    break;
                case 4:
                    for (int i = 0; i < rowLength; i++)
                    {
                        int a = i >= bytesPerPixel ? cur[i - bytesPerPixel] : 0;
                        int b = prev[i];
                        int c = i >= bytesPerPixel ? prev[i - bytesPerPixel] : 0;
                        int p = a + b - c;
                        int pa = Math.Abs(p - a);
                        int pb = Math.Abs(p - b);
                        int pc = Math.Abs(p - c);
                        int pr = pa <= pb && pa <= pc ? a : (pb <= pc ? b : c);
                        cur[i] = (byte)(cur[i] + pr);
                    }
                    break;
                default:
                    throw new InvalidDataException("PNG 预测器类型不合法");
            }
            output.Write(cur, 0, rowLength);
            Buffer.BlockCopy(cur, 0, prev, 0, rowLength);
        }
        return output.ToArray();
    }

    private static int ReadParmInt(PdfDict parms, string key, int fallback)
    {
        if (!parms.Map.TryGetValue(key, out PdfValue? v)) return fallback;
        return v is PdfNumber n ? (int)n.Value : fallback;
    }

    private static byte[] AsciiHexDecode(byte[] data)
    {
        var output = new List<byte>(data.Length / 2);
        int hi = -1;
        foreach (byte b in data)
        {
            if (b == (byte)'>') break;
            if (PdfLexer.IsWhitespace(b)) continue;
            if (!PdfLexer.TryHexNibble(b, out int nibble)) continue;
            if (hi < 0) hi = nibble;
            else
            {
                output.Add((byte)((hi << 4) | nibble));
                hi = -1;
            }
        }
        if (hi >= 0) output.Add((byte)(hi << 4));
        return output.ToArray();
    }

    private static byte[] Ascii85Decode(byte[] data)
    {
        var output = new List<byte>(data.Length);
        var group = new int[5];
        int n = 0;
        foreach (byte b in data)
        {
            if (PdfLexer.IsWhitespace(b)) continue;
            if (b == (byte)'~') break;
            if (b == (byte)'z' && n == 0)
            {
                output.Add(0);
                output.Add(0);
                output.Add(0);
                output.Add(0);
                continue;
            }
            if (b < 33 || b > 117) throw new InvalidDataException("ASCII85 数据不合法");
            group[n++] = b - 33;
            if (n == 5)
            {
                uint value = 0;
                for (int i = 0; i < 5; i++) value = value * 85 + (uint)group[i];
                output.Add((byte)(value >> 24));
                output.Add((byte)(value >> 16));
                output.Add((byte)(value >> 8));
                output.Add((byte)value);
                n = 0;
            }
        }
        if (n > 0)
        {
            for (int i = n; i < 5; i++) group[i] = 84;
            uint value = 0;
            for (int i = 0; i < 5; i++) value = value * 85 + (uint)group[i];
            for (int i = 0; i < n - 1; i++) output.Add((byte)(value >> (24 - i * 8)));
        }
        return output.ToArray();
    }

    // ─────────────────────────── 页面树 ───────────────────────────

    public IEnumerable<(PdfDict Page, PdfDict? Resources)> EnumeratePages()
    {
        if (!_catalog.Map.TryGetValue("Pages", out PdfValue? pages) || pages is PdfNull) yield break;
        var seen = new HashSet<int>();
        foreach (var item in WalkPages(pages, null, 0, seen)) yield return item;
    }

    private IEnumerable<(PdfDict Page, PdfDict? Resources)> WalkPages(PdfValue nodeVal, PdfDict? inheritedResources,
                                                                       int depth, HashSet<int> seen)
    {
        if (depth > 32) yield break;
        if (nodeVal is PdfRef r && !seen.Add(r.Num)) yield break;
        if (Resolve(nodeVal) is not PdfDict node) yield break;

        PdfDict? resources = AsDict(DictGet(node, "Resources")) ?? inheritedResources;
        if (Resolve(DictGet(node, "Kids")) is PdfArray kids)
        {
            foreach (PdfValue kid in kids.Items)
            {
                foreach (var item in WalkPages(kid, resources, depth + 1, seen)) yield return item;
            }
        }
        else
        {
            yield return (node, resources);
        }
    }

    public byte[] GetPageContent(PdfDict page)
    {
        using var ms = new MemoryStream();
        AppendContent(DictGet(page, "Contents"), ms, 0);
        return ms.ToArray();
    }

    private void AppendContent(PdfValue value, MemoryStream ms, int depth)
    {
        if (depth > 16) return;
        PdfValue resolved = Resolve(value);
        if (resolved is PdfStream stream)
        {
            byte[] bytes = DecodeStream(stream);
            ms.Write(bytes, 0, bytes.Length);
            ms.WriteByte((byte)'\n');
        }
        else if (resolved is PdfArray arr)
        {
            foreach (PdfValue item in arr.Items) AppendContent(item, ms, depth + 1);
        }
    }

    // ─────────────────────────── 字面量工具 ───────────────────────────

    private static bool StartsWith(byte[] data, int offset, string ascii)
    {
        if (offset < 0 || offset + ascii.Length > data.Length) return false;
        for (int i = 0; i < ascii.Length; i++)
        {
            if (data[offset + i] != (byte)ascii[i]) return false;
        }
        return true;
    }

    private static bool Matches(byte[] data, int offset, string ascii) => StartsWith(data, offset, ascii);

    private static int IndexOf(byte[] data, int from, string ascii)
    {
        if (from < 0) from = 0;
        int max = data.Length - ascii.Length;
        for (int i = from; i <= max; i++)
        {
            if (StartsWith(data, i, ascii)) return i;
        }
        return -1;
    }

    private static int LastIndexOf(byte[] data, string ascii)
    {
        for (int i = data.Length - ascii.Length; i >= 0; i--)
        {
            if (StartsWith(data, i, ascii)) return i;
        }
        return -1;
    }
}

/// <summary>PDF 字体：ToUnicode 映射 + 单字节编码表，把字符串字节解成文本。</summary>
internal sealed class PdfFont
{
    private readonly bool _twoByte;
    private readonly bool _ucs2;
    private readonly Dictionary<int, string>? _toUnicode;
    private readonly char[]? _simple;

    private PdfFont(bool twoByte, bool ucs2, Dictionary<int, string>? toUnicode, char[]? simple)
    {
        _twoByte = twoByte;
        _ucs2 = ucs2;
        _toUnicode = toUnicode;
        _simple = simple;
    }

    public static PdfFont Fallback() => new(false, false, null, NewSimpleTable());

    public static PdfFont Load(PdfDocument doc, PdfDict dict)
    {
        string? subtype = doc.AsName(PdfDocument.DictGet(dict, "Subtype"));
        bool type0 = string.Equals(subtype, "Type0", StringComparison.Ordinal);

        string? encodingName = null;
        PdfDict? encodingDict = null;
        PdfValue encoding = doc.Resolve(PdfDocument.DictGet(dict, "Encoding"));
        if (encoding is PdfName en) encodingName = en.Value;
        else if (encoding is PdfDict ed) encodingDict = ed;

        bool ucs2 = encodingName != null
            && (encodingName.Contains("UCS2", StringComparison.OrdinalIgnoreCase)
                || encodingName.Contains("UTF16", StringComparison.OrdinalIgnoreCase));

        Dictionary<int, string>? toUnicode = null;
        if (doc.Resolve(PdfDocument.DictGet(dict, "ToUnicode")) is PdfStream stream)
        {
            try
            {
                toUnicode = ParseToUnicode(doc.DecodeStream(stream));
            }
            catch
            {
                toUnicode = null;
            }
        }

        char[]? simple = type0 ? null : BuildSimpleTable(doc, encodingName, encodingDict);
        return new PdfFont(type0, ucs2, toUnicode, simple);
    }

    public void Decode(byte[] bytes, StringBuilder output)
    {
        if (_twoByte)
        {
            for (int i = 0; i + 1 < bytes.Length; i += 2)
            {
                int code = (bytes[i] << 8) | bytes[i + 1];
                if (_toUnicode != null && _toUnicode.TryGetValue(code, out string? mapped))
                {
                    output.Append(mapped);
                }
                else if (_ucs2)
                {
                    output.Append((char)code);
                }
            }
            return;
        }

        foreach (byte b in bytes)
        {
            int code = b;
            if (_toUnicode != null && _toUnicode.TryGetValue(code, out string? mapped))
            {
                output.Append(mapped);
                continue;
            }
            if (_simple != null)
            {
                char c = _simple[code];
                if (c != '\0') output.Append(c);
            }
        }
    }

    // ─────────────────────────── ToUnicode CMap ───────────────────────────

    private static Dictionary<int, string> ParseToUnicode(byte[] data)
    {
        var tokens = new List<PdfValue>();
        var lex = new PdfLexer(data, 0);
        try
        {
            while (true)
            {
                lex.SkipWhitespace();
                if (lex.Pos >= data.Length) break;
                tokens.Add(lex.ParseValue());
            }
        }
        catch
        {
            // 截断的 CMap：保留已解析的部分条目
        }

        var map = new Dictionary<int, string>();
        int i = 0;
        while (i < tokens.Count)
        {
            if (tokens[i] is PdfKeyword kw && kw.Value == "beginbfchar")
            {
                i++;
                while (i + 1 < tokens.Count)
                {
                    if (tokens[i] is PdfKeyword end && end.Value == "endbfchar")
                    {
                        i++;
                        break;
                    }
                    if (tokens[i] is PdfString src && tokens[i + 1] is PdfValue dst)
                    {
                        AddCharEntry(map, src, dst);
                        i += 2;
                    }
                    else
                    {
                        i++;
                    }
                }
            }
            else if (tokens[i] is PdfKeyword kr && kr.Value == "beginbfrange")
            {
                i++;
                while (i + 2 < tokens.Count)
                {
                    if (tokens[i] is PdfKeyword end && end.Value == "endbfrange")
                    {
                        i++;
                        break;
                    }
                    if (tokens[i] is PdfString lo && tokens[i + 1] is PdfString hi)
                    {
                        AddRangeEntry(map, lo, hi, tokens[i + 2]);
                        i += 3;
                    }
                    else
                    {
                        i++;
                    }
                }
            }
            else
            {
                i++;
            }
        }
        return map;
    }

    private static void AddCharEntry(Dictionary<int, string> map, PdfString src, PdfValue dst)
    {
        int code = CodeOf(src.Bytes);
        if (dst is PdfString s)
        {
            map[code] = DecodeUtf16Be(s.Bytes);
        }
        else if (dst is PdfName name)
        {
            string glyph = GlyphToChar(name.Value);
            if (glyph.Length > 0) map[code] = glyph;
        }
    }

    private static void AddRangeEntry(Dictionary<int, string> map, PdfString lo, PdfString hi, PdfValue dst)
    {
        int start = CodeOf(lo.Bytes);
        int end = CodeOf(hi.Bytes);
        if (end < start || end - start > 65535) return;

        if (dst is PdfString s)
        {
            char[] chars = DecodeUtf16Be(s.Bytes).ToCharArray();
            for (int code = start; code <= end; code++)
            {
                map[code] = new string(chars);
                IncrementChars(chars);
            }
        }
        else if (dst is PdfArray arr)
        {
            for (int k = 0; k < arr.Items.Count && start + k <= end; k++)
            {
                if (arr.Items[k] is PdfString item)
                    map[start + k] = DecodeUtf16Be(item.Bytes);
            }
        }
    }

    private static int CodeOf(byte[] bytes)
    {
        if (bytes.Length == 1) return bytes[0];
        if (bytes.Length >= 2) return (bytes[0] << 8) | bytes[1];
        return 0;
    }

    private static string DecodeUtf16Be(byte[] bytes)
    {
        if (bytes.Length == 0) return "";
        var chars = new char[(bytes.Length + 1) / 2];
        int n = 0;
        for (int i = 0; i < bytes.Length; i += 2)
        {
            int unit = i + 1 < bytes.Length ? (bytes[i] << 8) | bytes[i + 1] : bytes[i];
            chars[n++] = (char)unit;
        }
        return new string(chars, 0, n);
    }

    private static void IncrementChars(char[] chars)
    {
        if (chars.Length == 0) return;
        int k = chars.Length - 1;
        while (k >= 0)
        {
            chars[k] = (char)(chars[k] + 1);
            if (chars[k] != '\0') break;
            k--;
        }
    }

    // ─────────────────────────── 单字节编码 ───────────────────────────

    private static char[] BuildSimpleTable(PdfDocument doc, string? encodingName, PdfDict? encodingDict)
    {
        char[] table = NewSimpleTable();
        string? baseName = encodingName;
        if (encodingDict != null)
        {
            baseName = doc.AsName(PdfDocument.DictGet(encodingDict, "BaseEncoding")) ?? baseName;
            if (doc.Resolve(PdfDocument.DictGet(encodingDict, "Differences")) is PdfArray diff)
            {
                int code = 0;
                foreach (PdfValue item in diff.Items)
                {
                    PdfValue resolved = doc.Resolve(item);
                    if (resolved is PdfNumber num)
                    {
                        code = (int)num.Value;
                    }
                    else if (resolved is PdfName glyph)
                    {
                        if (code >= 0 && code < 256)
                        {
                            string mapped = GlyphToChar(glyph.Value);
                            table[code] = mapped.Length > 0 ? mapped[0] : '\0';
                        }
                        code++;
                    }
                }
            }
        }
        _ = baseName; // 目前所有常见 BaseEncoding 都落到同一张 WinAnsi/拉丁表上
        return table;
    }

    private static char[] NewSimpleTable()
    {
        var table = new char[256];
        for (int i = 0x20; i < 0x7F; i++) table[i] = (char)i;
        for (int i = 0xA0; i <= 0xFF; i++) table[i] = (char)i;
        const string high = "\u20AC\u0000\u201A\u0192\u201E\u2026\u2020\u2021\u02C6\u2030\u0160\u2039\u0152\u0000\u017D\u0000" +
                            "\u0000\u2018\u2019\u201C\u201D\u2022\u2013\u2014\u02DC\u2122\u0161\u203A\u0153\u0000\u017E\u0178";
        for (int i = 0; i < high.Length && 0x80 + i < 0xA0; i++) table[0x80 + i] = high[i];
        return table;
    }

    private static readonly Dictionary<string, string> GlyphNames = new(StringComparer.Ordinal)
    {
        ["space"] = " ", ["nbspace"] = "\u00A0", ["exclam"] = "!", ["quotedbl"] = "\"",
        ["numbersign"] = "#", ["dollar"] = "$", ["percent"] = "%", ["ampersand"] = "&",
        ["quotesingle"] = "'", ["parenleft"] = "(", ["parenright"] = ")", ["asterisk"] = "*",
        ["plus"] = "+", ["comma"] = ",", ["hyphen"] = "-", ["period"] = ".", ["slash"] = "/",
        ["zero"] = "0", ["one"] = "1", ["two"] = "2", ["three"] = "3", ["four"] = "4",
        ["five"] = "5", ["six"] = "6", ["seven"] = "7", ["eight"] = "8", ["nine"] = "9",
        ["colon"] = ":", ["semicolon"] = ";", ["less"] = "<", ["equal"] = "=", ["greater"] = ">",
        ["question"] = "?", ["at"] = "@", ["bracketleft"] = "[", ["backslash"] = "\\",
        ["bracketright"] = "]", ["asciicircum"] = "^", ["underscore"] = "_", ["grave"] = "`",
        ["braceleft"] = "{", ["bar"] = "|", ["braceright"] = "}", ["asciitilde"] = "~",
        ["quoteleft"] = "\u2018", ["quoteright"] = "\u2019", ["quotedblleft"] = "\u201C",
        ["quotedblright"] = "\u201D", ["endash"] = "\u2013", ["emdash"] = "\u2014",
        ["bullet"] = "\u2022", ["ellipsis"] = "\u2026", ["dagger"] = "\u2020",
        ["daggerdbl"] = "\u2021", ["periodcentered"] = "\u00B7", ["section"] = "\u00A7",
        ["paragraph"] = "\u00B6", ["degree"] = "\u00B0", ["plusminus"] = "\u00B1",
        ["multiply"] = "\u00D7", ["divide"] = "\u00F7", ["copyright"] = "\u00A9",
        ["registered"] = "\u00AE", ["trademark"] = "\u2122", ["Euro"] = "\u20AC",
        ["fi"] = "fi", ["fl"] = "fl", ["ff"] = "ff", ["ffi"] = "ffi", ["ffl"] = "ffl",
        ["minus"] = "\u2212", ["fraction"] = "\u2044", ["perthousand"] = "\u2030",
        ["guillemotleft"] = "\u00AB", ["guillemotright"] = "\u00BB",
        ["exclamdown"] = "\u00A1", ["questiondown"] = "\u00BF", ["cent"] = "\u00A2",
        ["sterling"] = "\u00A3", ["yen"] = "\u00A5", ["currency"] = "\u00A4",
        ["brokenbar"] = "\u00A6", ["dieresis"] = "\u00A8", ["macron"] = "\u00AF",
        ["acute"] = "\u00B4", ["cedilla"] = "\u00B8", ["ordfeminine"] = "\u00AA",
        ["ordmasculine"] = "\u00BA", ["logicalnot"] = "\u00AC", ["mu"] = "\u00B5",
        ["onesuperior"] = "\u00B9", ["twosuperior"] = "\u00B2", ["threesuperior"] = "\u00B3",
        ["onehalf"] = "\u00BD", ["onequarter"] = "\u00BC", ["threequarters"] = "\u00BE",
        ["germandbls"] = "\u00DF", ["ae"] = "\u00E6", ["AE"] = "\u00C6", ["oe"] = "\u0153",
        ["OE"] = "\u0152", ["oslash"] = "\u00F8", ["Oslash"] = "\u00D8",
        ["lslash"] = "\u0142", ["Lslash"] = "\u0141", ["dotlessi"] = "\u0131",
        ["circumflex"] = "\u02C6", ["tilde"] = "\u02DC", ["florin"] = "\u0192",
        ["agrade"] = "a", ["ecircumflex"] = "\u00EA", ["eacute"] = "\u00E9",
    };

    private static string GlyphToChar(string name)
    {
        if (name.Length == 1) return name;
        if (name.StartsWith("uni", StringComparison.Ordinal) && name.Length >= 7 && (name.Length - 3) % 4 == 0)
        {
            var sb = new StringBuilder();
            for (int i = 3; i + 3 < name.Length; i += 4)
            {
                if (int.TryParse(name.Substring(i, 4), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out int unit))
                    sb.Append((char)unit);
            }
            if (sb.Length > 0) return sb.ToString();
        }
        if (name.StartsWith("u", StringComparison.Ordinal) && name.Length >= 5
            && int.TryParse(name.Substring(1), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out int cp)
            && cp >= 0 && cp <= 0x10FFFF)
        {
            return char.ConvertFromUtf32(cp);
        }
        if (GlyphNames.TryGetValue(name, out string? mapped)) return mapped;
        int dot = name.IndexOf('.');
        if (dot > 0) return GlyphToChar(name.Substring(0, dot));
        return "";
    }
}

/// <summary>内容流文本抽取：跟踪文本状态，把 Tj / TJ / ' / " 的字符串按字体解码并拼成可索引文本。</summary>
internal sealed class PdfContentReader
{
    private readonly PdfDocument _doc;
    private readonly PdfDict? _resources;
    private readonly Dictionary<string, PdfFont> _fonts = new(StringComparer.Ordinal);
    private readonly StringBuilder _out = new();

    private float _fontSize = 12f;
    private float _leading;
    private PdfFont? _font;

    private float _la = 1f, _lb, _lc, _ld = 1f, _le, _lf;
    private bool _hasLine;
    private float _lastX, _lastY;

    public PdfContentReader(PdfDocument doc, PdfDict? resources)
    {
        _doc = doc;
        _resources = resources;
    }

    public string Read(byte[] content)
    {
        var lex = new PdfLexer(content, 0);
        var operands = new List<PdfValue>(8);
        try
        {
            while (true)
            {
                lex.SkipWhitespace();
                if (lex.Pos >= content.Length) break;
                PdfValue value = lex.ParseValue();
                if (value is PdfKeyword keyword)
                {
                    if (keyword.Value == "BI")
                    {
                        lex.SkipInlineImage();
                        operands.Clear();
                        continue;
                    }
                    HandleOperator(keyword.Value, operands);
                    operands.Clear();
                }
                else
                {
                    operands.Add(value);
                    if (operands.Count > 32) operands.RemoveAt(0);
                }
            }
        }
        catch (InvalidDataException)
        {
            // 内容流截断或夹了坏 token：保留已经抽到的文本，本页到此为止
        }
        catch (IndexOutOfRangeException)
        {
        }
        return _out.ToString();
    }

    private void HandleOperator(string op, List<PdfValue> ops)
    {
        switch (op)
        {
            case "BT":
                _la = 1f; _lb = 0f; _lc = 0f; _ld = 1f; _le = 0f; _lf = 0f;
                break;
            case "Tf":
                if (ops.Count >= 2)
                {
                    if (ops[^2] is PdfName fontName) _font = GetFont(fontName.Value);
                    if (ops[^1] is PdfNumber size && size.Value > 0) _fontSize = (float)size.Value;
                }
                break;
            case "Td":
            case "TD":
                if (ops.Count >= 2 && ops[^2] is PdfNumber tx && ops[^1] is PdfNumber ty)
                {
                    MoveText((float)tx.Value, (float)ty.Value);
                    if (op == "TD") _leading = -(float)ty.Value;
                }
                break;
            case "Tm":
                if (ops.Count >= 6
                    && ops[^6] is PdfNumber m0 && ops[^5] is PdfNumber m1
                    && ops[^4] is PdfNumber m2 && ops[^3] is PdfNumber m3
                    && ops[^2] is PdfNumber m4 && ops[^1] is PdfNumber m5)
                {
                    _la = (float)m0.Value; _lb = (float)m1.Value;
                    _lc = (float)m2.Value; _ld = (float)m3.Value;
                    _le = (float)m4.Value; _lf = (float)m5.Value;
                }
                break;
            case "T*":
                MoveText(0f, -_leading);
                break;
            case "TL":
                if (ops.Count >= 1 && ops[^1] is PdfNumber tl) _leading = (float)tl.Value;
                break;
            case "Tj":
                if (ops.Count >= 1 && ops[^1] is PdfString tj) Show(tj.Bytes);
                break;
            case "'":
                MoveText(0f, -_leading);
                if (ops.Count >= 1 && ops[^1] is PdfString q1) Show(q1.Bytes);
                break;
            case "\"":
                MoveText(0f, -_leading);
                if (ops.Count >= 1 && ops[^1] is PdfString q2) Show(q2.Bytes);
                break;
            case "TJ":
                if (ops.Count >= 1 && ops[^1] is PdfArray arr)
                {
                    foreach (PdfValue item in arr.Items)
                    {
                        if (item is PdfString s)
                        {
                            Show(s.Bytes);
                        }
                        else if (item is PdfNumber gap)
                        {
                            if (gap.Value <= -120.0) AppendSpace();
                        }
                    }
                }
                break;
        }
    }

    private void MoveText(float tx, float ty)
    {
        _le += tx * _la + ty * _lc;
        _lf += tx * _lb + ty * _ld;
    }

    private void Show(byte[] bytes)
    {
        if (_font == null) return;
        var decoded = new StringBuilder(bytes.Length + 8);
        _font.Decode(bytes, decoded);
        if (decoded.Length == 0) return;

        float x = _le;
        float y = _lf;
        if (_out.Length > 0 && _hasLine)
        {
            char last = _out[_out.Length - 1];
            bool lastWhitespace = char.IsWhiteSpace(last);
            float dy = Math.Abs(y - _lastY);
            float dx = x - _lastX;
            if (dy > Math.Max(2f, _fontSize * 0.4f))
            {
                if (!lastWhitespace) _out.Append('\n');
            }
            else if (!lastWhitespace && dx > Math.Max(1f, _fontSize * 0.25f))
            {
                _out.Append(' ');
            }
        }

        _out.Append(decoded);
        _lastX = x + EstimateWidth(decoded, _fontSize);
        _lastY = y;
        _hasLine = true;
    }

    private void AppendSpace()
    {
        if (_out.Length == 0) return;
        if (!char.IsWhiteSpace(_out[_out.Length - 1])) _out.Append(' ');
    }

    private static float EstimateWidth(StringBuilder text, float fontSize)
    {
        float width = 0f;
        for (int i = 0; i < text.Length; i++)
        {
            char c = text[i];
            width += c >= 0x2E80 ? fontSize : fontSize * 0.52f;
        }
        return width;
    }

    private PdfFont GetFont(string name)
    {
        if (_fonts.TryGetValue(name, out PdfFont? cached)) return cached;
        PdfFont? font = null;
        if (_resources != null
            && _doc.Resolve(PdfDocument.DictGet(_resources, "Font")) is PdfDict fonts
            && fonts.Map.TryGetValue(name, out PdfValue? fontVal)
            && _doc.Resolve(fontVal) is PdfDict fontDict)
        {
            font = PdfFont.Load(_doc, fontDict);
        }
        font ??= PdfFont.Fallback();
        _fonts[name] = font;
        return font;
    }
}

/// <summary>
/// 自带的 PDF 正文抽取：解析交叉引用/对象流/页面树与内容流，按字体 ToUnicode 或单字节编码表还原文本。
/// 纯托管、无外部依赖；永不写文件、永不抛到调用方（失败由上层归因成 encrypted / corrupt / empty）。
/// </summary>
internal static class PdfTextExtractor
{
    private const int MaxFileBytes = 128 * 1024 * 1024;

    public static string Extract(string path, int maxPages)
    {
        if (maxPages <= 0) maxPages = 50;
        var info = new FileInfo(path);
        if (!info.Exists) throw new FileNotFoundException("PDF 文件不存在", path);
        if (info.Length <= 0) throw new InvalidDataException("PDF 文件为空");
        if (info.Length > MaxFileBytes) throw new InvalidDataException("PDF 文件过大");
        byte[] data = File.ReadAllBytes(path);

        var doc = new PdfDocument(data);
        var sb = new StringBuilder(4096);
        int pageCount = 0;
        foreach (var (page, resources) in doc.EnumeratePages())
        {
            if (++pageCount > maxPages) break;
            byte[] content;
            try
            {
                content = doc.GetPageContent(page);
            }
            catch
            {
                continue;
            }
            if (content.Length == 0) continue;

            string text;
            try
            {
                text = new PdfContentReader(doc, resources).Read(content);
            }
            catch
            {
                continue;
            }
            if (text.Length == 0) continue;
            if (sb.Length > 0) sb.Append('\n');
            sb.Append(text);
            if (sb.Length > TextExtractor.MaxChars * 2) break;
        }
        return sb.ToString();
    }
}
