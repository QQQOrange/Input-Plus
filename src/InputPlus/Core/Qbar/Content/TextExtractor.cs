using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Text;
using System.Text.RegularExpressions;
using System.Xml;

namespace InputPlus.Core.Qbar.Content;

/// <summary>
/// 正文抽取：把"文件"变成"可索引的文本"。
///
/// 支持面按**能不能离线、准不准**挑的：
///   · docx / xlsx / pptx：Office 的 OPC 就是 zip + xml，用 <see cref="ZipArchive"/> +
///     <see cref="XmlReader"/> 直接取文本节点 —— 不引第三方库，也不会因为用户没装
///     Office / WPS 就抽不出字（Windows 自带的 IFilter 恰恰依赖装没装）；
///   · ODF（odt / ods / odp）与 epub：同样是 zip + xml，复用同一条 OPC 通路；
///     flat ODF（fodt / fods / fodp）就是单个 xml 文件，直接过 <see cref="XmlText"/>；
///   · Visio（vsdx / vsdm）：也是 OPC zip，正文在 <c>visio/pages/page*.xml</c> 的
///     <c>&lt;Text&gt;</c> 里。**母版（<c>visio/masters/*.xml</c>）不抽** —— 那里的字是
///     模板文字（"流程开始"这类形状里的占位提示），不是这一个文件的内容；
///   · rtf：纯托管手写解析（7-bit 安全编码，正文靠控制字和 <c>\'hh</c> 转义）；
///   · pdf：PdfPig（纯托管、MIT、无原生依赖）。加密/损坏/扫描件会失败，失败计数会
///     显示在设置页，不假装成功；
///   · 纯文本家族：按 BOM → UTF-8 严格 → GB18030 的顺序解码（中文 txt 大量是 GBK）。
///
/// 三条硬约束：
///   一、**永不抛**：任何一个文件抽失败都只是这一条不索引，不能带崩扫描线程；
///   二、**有限**：单文件字节数、PDF 页数、总字符数都有上限，防一个 2 GB 的日志把进程拖死；
///   三、**可解释**：失败原因用短码返回（unsupported / too-large / empty / encrypted …），
///       设置页能看到"失败 N 个，最多的是 pdf 加密"。
/// </summary>
internal static class TextExtractor
{
    /// <summary>单条文档最多索引多少字符（2-3 gram 的倒排按字符数线性涨）。</summary>
    internal const int MaxChars = 64_000;

    /// <summary>纯文本家族一次最多读多少字节（超出截断，不跳过）。</summary>
    internal const long MaxReadBytes = 8L * 1024 * 1024;

    /// <summary>
    /// 抽取器认识的全部扩展名。
    ///
    /// `internal` 而不是 private：自检要遍历它，逐条核对"出厂默认串里有没有漏"
    /// （<c>TestQbarContentWhitelistSource</c>）。那正是"支持 60 种、默认只抽 10 种"
    /// 这类静默缺口唯一能自动发现的地方。
    /// </summary>
    internal static readonly HashSet<string> Supported = new(StringComparer.OrdinalIgnoreCase)
    {
        "pdf",
        "docx", "docm", "dotx",
        "xlsx", "xlsm", "xltx",
        "pptx", "pptm",
        "odt", "ods", "odp",
        "fodt", "fods", "fodp",
        "epub",
        "vsdx", "vsdm",
        "rtf",
        "txt", "text", "md", "markdown", "log", "rst", "tex",
        "json", "xml", "csv", "tsv", "ini", "cfg", "conf", "toml", "yaml", "yml", "properties",
        "html", "htm", "xhtml",
        "cs", "java", "js", "mjs", "ts", "tsx", "jsx", "py", "rs", "go", "c", "cc", "cpp", "h", "hpp",
        "css", "scss", "less", "sql", "sh", "bash", "ps1", "bat", "cmd", "lua", "vb", "php", "rb",
    };

    /// <summary>这个扩展名有没有抽取器。</summary>
    internal static bool Supports(string ext) => !string.IsNullOrEmpty(ext) && Supported.Contains(ext);

    /// <summary>
    /// 出厂默认白名单 —— **这是唯一真源**。
    ///
    /// 在 v1.9.7 之前，"抽取器支持哪些格式"（<see cref="Supported"/>）和"默认抽哪些"
    /// 是两份手写的名单：前者 57 种，后者只有 10 种，剩下 47 种必须用户自己去设置页
    /// 一个个加进去才会被抽 —— 面板里等于"从没抽过"。现在两边并成一个：
    /// <c>QbarContentOptions.Extensions</c> 的初始值直接引用这里，
    /// 自检 `TestQbarContentWhitelistSource` 双向断言"两边逐字一致"，
    /// 以后谁往 <see cref="Supported"/> 里加格式却忘了这里，自检立刻红。
    ///
    /// 顺序按序号排序（不依赖运行期哈希顺序 —— 那个在 .NET 里不保证稳定，
    /// 每次进程重启都可能变，落进 settings.json 会让 diff 乱跳）。
    /// </summary>
    internal const string DefaultExtensionsCsv =
        "bash;bat;c;cc;cfg;cmd;conf;cpp;cs;css;csv;docm;docx;dotx;epub;fodp;fods;fodt;go;h;hpp;htm;html;" +
        "ini;java;js;json;jsx;less;log;lua;markdown;md;mjs;odp;ods;odt;pdf;php;pptm;pptx;properties;ps1;py;" +
        "rb;rs;rst;rtf;scss;sh;sql;tex;text;toml;ts;tsv;tsx;txt;vb;vsdm;vsdx;xhtml;xlsm;xlsx;xltx;xml;yaml;yml";

    internal static bool TryExtract(string path, string ext, long maxBytes, int maxPdfPages,
                                    out string text, out string reason)
    {
        text = "";
        reason = "";
        try
        {
            if (!Supports(ext)) { reason = "unsupported"; return false; }

            var info = new FileInfo(path);
            if (!info.Exists) { reason = "missing"; return false; }
            if (info.Length <= 0) { reason = "empty-file"; return false; }

            switch (ext.ToLowerInvariant())
            {
                case "docx":
                case "docm":
                case "dotx":
                    text = FromDocx(path);
                    break;
                case "xlsx":
                case "xlsm":
                case "xltx":
                    text = FromXlsx(path);
                    break;
                case "pptx":
                case "pptm":
                    text = FromPptx(path);
                    break;
                case "odt":
                case "ods":
                case "odp":
                    /* ODF 的正文全在 content.xml（styles.xml 里是样式，meta.xml 里是作者/时间）。
                     * 三种文档共用这一个条目名，所以一个实现够三种 —— 取不到就是 ""。 */
                    text = FromOpc(path, "content.xml");
                    break;
                case "fodt":
                case "fods":
                case "fodp":
                    text = FromXmlFile(path);
                    break;
                case "epub":
                    text = FromEpub(path, Math.Min(info.Length, maxBytes));
                    break;
                case "vsdx":
                case "vsdm":
                    /* vsdm 与 vsdx 同路径：宏存在与否只影响宏代码流，页面的 xml 位置一模一样。 */
                    text = FromVisio(path);
                    break;
                case "rtf":
                    text = FromRtf(path, Math.Min(info.Length, maxBytes));
                    break;
                case "pdf":
                    text = FromPdf(path, maxPdfPages);
                    break;
                case "html":
                case "htm":
                case "xhtml":
                    text = StripHtml(ReadTextHead(path, Math.Min(info.Length, maxBytes)));
                    break;
                default:
                    text = ReadTextHead(path, Math.Min(info.Length, maxBytes));
                    break;
            }

            text = Clean(text);
            if (text.Length == 0) { reason = "empty"; return false; }
            if (text.Length > MaxChars) text = text.Substring(0, MaxChars);
            return true;
        }
        catch (Exception ex) when (ex.GetType().Name.Contains("Encrypt", StringComparison.OrdinalIgnoreCase))
        {
            // 加密的 PDF/Office：最常见的一类失败，单独标出来（设置页能看到计数）
            reason = "encrypted";
            return false;
        }
        catch (InvalidDataException) { reason = "corrupt"; return false; }
        catch (UnauthorizedAccessException) { reason = "denied"; return false; }
        catch (IOException) { reason = "io"; return false; }
        catch (Exception ex)
        {
            reason = "error:" + ex.GetType().Name;
            return false;
        }
    }

    // ─────────────────────────── 纯文本 ───────────────────────────

    /// <summary>读文件头最多 <paramref name="take"/> 字节（再夹到 <see cref="MaxReadBytes"/>）。</summary>
    private static int ReadHeadBytes(string path, long take, out byte[] buf)
    {
        buf = Array.Empty<byte>();
        if (take <= 0) return 0;
        using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite, 64 * 1024);
        int n = (int)Math.Min(take, MaxReadBytes);
        buf = new byte[n];
        int read = 0;
        while (read < n)
        {
            int got = fs.Read(buf, read, n - read);
            if (got <= 0) break;
            read += got;
        }
        return read;
    }

    /// <summary>BOM → UTF-8 严格 → GB18030。解不出来一律退回替换字符，**不抛**。</summary>
    private static string DecodeBytes(byte[] buf, int read)
    {
        if (read <= 0) return "";

        // BOM 优先
        if (read >= 3 && buf[0] == 0xEF && buf[1] == 0xBB && buf[2] == 0xBF)
            return Encoding.UTF8.GetString(buf, 3, read - 3);
        if (read >= 2 && buf[0] == 0xFF && buf[1] == 0xFE)
            return Encoding.Unicode.GetString(buf, 2, read - 2);
        if (read >= 2 && buf[0] == 0xFE && buf[1] == 0xFF)
            return Encoding.BigEndianUnicode.GetString(buf, 2, read - 2);

        // 有 NUL 的基本是二进制（把 .cs 之外的东西误判成文本时挡一下）
        int nul = 0;
        for (int i = 0; i < read; i++) if (buf[i] == 0 && ++nul > 4) return "";

        try
        {
            return new UTF8Encoding(false, throwOnInvalidBytes: true).GetString(buf, 0, read);
        }
        catch (DecoderFallbackException)
        {
            /* 中文 txt / 老 csv 大量是 GBK。GB18030 是它的超集，
             * 解不出来也不会抛（非法字节会变成替换字符）。 */
            return Gb18030.GetString(buf, 0, read);
        }
    }

    private static string ReadTextHead(string path, long take)
    {
        int read = ReadHeadBytes(path, take, out byte[] buf);
        return DecodeBytes(buf, read);
    }

    /// <summary>从 zip 条目里读一段文本（epub 的每个 xhtml 都这么读）。</summary>
    private static string ReadEntryHead(ZipArchiveEntry entry, long take)
    {
        if (take <= 0) return "";
        int n = (int)Math.Min(take, MaxReadBytes);
        var buf = new byte[n];
        int read = 0;
        using (var s = entry.Open())
        {
            while (read < n)
            {
                int got = s.Read(buf, read, n - read);
                if (got <= 0) break;
                read += got;
            }
        }
        return DecodeBytes(buf, read);
    }

    private static Encoding? _gb18030;

    private static Encoding Gb18030
    {
        get
        {
            if (_gb18030 != null) return _gb18030;
            try
            {
                Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
                _gb18030 = Encoding.GetEncoding(54936, EncoderFallback.ReplacementFallback,
                                                DecoderFallback.ReplacementFallback);
            }
            catch
            {
                // 系统连代码页都没有时退回 Latin1 至少不丢结构（只会乱码，不会抛）
                _gb18030 = Encoding.Latin1;
            }
            return _gb18030;
        }
    }

    // ─────────────────────────── OPC（docx/xlsx/pptx/odf） ───────────────────────────

    private static string FromOpc(string path, string entryName)
    {
        using var zip = ZipFile.OpenRead(path);
        var entry = zip.GetEntry(entryName);
        if (entry == null) return "";
        using var stream = entry.Open();
        return XmlText(stream);
    }

    /// <summary>flat ODF（fodt/fods/fodp）：整份文件就是一个 xml，没有 zip 包。</summary>
    private static string FromXmlFile(string path)
    {
        using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite, 64 * 1024);
        return XmlText(fs);
    }

    /// <summary>
    /// docx 系列：正文 <c>word/document.xml</c> **加上**页眉/页脚/脚注/尾注/批注。
    ///
    /// 为什么必须加：这些东西在 Word 里叫"不影响正文"，但对搜索来说全是内容 ——
    /// 页眉里是公司名/文件名、脚注里是定义与出处、批注里是审阅意见。
    /// 只读 document.xml 的后果是"我明明在页眉写了项目编号，搜不到"。
    /// </summary>
    private static string FromDocx(string path)
    {
        var sb = new StringBuilder(4096);
        using var zip = ZipFile.OpenRead(path);

        var main = zip.GetEntry("word/document.xml");
        if (main != null)
        {
            using var s = main.Open();
            sb.Append(XmlText(s)).Append(' ');
        }

        foreach (var entry in zip.Entries)
        {
            string n = entry.FullName;
            if (!n.StartsWith("word/", StringComparison.OrdinalIgnoreCase)) continue;
            if (!n.EndsWith(".xml", StringComparison.OrdinalIgnoreCase)) continue;

            /* header1.xml / footer2.xml 这类带序号的用前缀匹；footnotes / endnotes / comments
             * 是固定名。`StartsWith` 必须带上 "word/" 前缀，否则 styles.xml 之类也会进来
             * （样式名是几十个 "Heading 1"，进索引只会制造噪声）。 */
            bool extra =
                n.StartsWith("word/header", StringComparison.OrdinalIgnoreCase) ||
                n.StartsWith("word/footer", StringComparison.OrdinalIgnoreCase) ||
                n.Equals("word/footnotes.xml", StringComparison.OrdinalIgnoreCase) ||
                n.Equals("word/endnotes.xml", StringComparison.OrdinalIgnoreCase) ||
                n.Equals("word/comments.xml", StringComparison.OrdinalIgnoreCase);
            if (!extra) continue;

            using var s = entry.Open();
            sb.Append(XmlText(s)).Append(' ');
        }
        return sb.ToString();
    }

    private static string FromXlsx(string path)
    {
        var sb = new StringBuilder(4096);
        using var zip = ZipFile.OpenRead(path);

        // 共享字符串表：单元格里的文字都在这里
        var shared = zip.GetEntry("xl/sharedStrings.xml");
        if (shared != null)
        {
            using var s = shared.Open();
            sb.Append(XmlText(s)).Append(' ');
        }

        // 内联字符串/数字：直接扫每张表里的 <t>/<v> 文本节点
        foreach (var entry in zip.Entries)
        {
            if (!entry.FullName.StartsWith("xl/worksheets/", StringComparison.OrdinalIgnoreCase)) continue;
            if (!entry.FullName.EndsWith(".xml", StringComparison.OrdinalIgnoreCase)) continue;
            using var s = entry.Open();
            sb.Append(XmlText(s)).Append(' ');
        }
        return sb.ToString();
    }

    /// <summary>
    /// pptx：幻灯片正文 + **演讲者备注**（<c>ppt/notesSlides/</c>）。
    /// 备注里常常是"这一页要讲什么"，是搜索的高频目标，之前一个字都没抽。
    /// </summary>
    private static string FromPptx(string path)
    {
        var sb = new StringBuilder(4096);
        using var zip = ZipFile.OpenRead(path);
        foreach (var entry in zip.Entries)
        {
            string n = entry.FullName;
            if (!n.EndsWith(".xml", StringComparison.OrdinalIgnoreCase)) continue;
            if (!n.StartsWith("ppt/slides/", StringComparison.OrdinalIgnoreCase) &&
                !n.StartsWith("ppt/notesSlides/", StringComparison.OrdinalIgnoreCase)) continue;
            using var s = entry.Open();
            sb.Append(XmlText(s)).Append(' ');
        }
        return sb.ToString();
    }

    /// <summary>
    /// Visio（vsdx / vsdm）：OPC zip，正文是每个页面 <c>visio/pages/page*.xml</c> 里
    /// <c>&lt;Text&gt;</c> 元素的文本（命名空间 2012/main，但取文本节点不必关心命名空间）。
    ///
    /// **只取 pages，不取 masters**：母版里是"模板文字"—— 形状里那些"流程开始"、"输入"、
    /// "判断"之类是模具自带的占位提示，属于模板而不是这一个文件的作者写下的内容。
    /// 把它们捞进索引，等于每个用了同一套模具的 vsdx 都多了同一批词。
    ///
    /// 顺序按 zip 里的条目序（pages/page1..pageN 本来就是按页号建的），不影响命中。
    /// </summary>
    private static string FromVisio(string path)
    {
        var sb = new StringBuilder(4096);
        using var zip = ZipFile.OpenRead(path);
        foreach (var entry in zip.Entries)
        {
            string n = entry.FullName;
            if (!n.StartsWith("visio/pages/", StringComparison.OrdinalIgnoreCase)) continue;
            if (!n.EndsWith(".xml", StringComparison.OrdinalIgnoreCase)) continue;
            using var s = entry.Open();
            sb.Append(XmlText(s)).Append(' ');
        }
        return sb.ToString();
    }

    /// <summary>从一个 xml 流里取全部文本节点（忽略标签结构，对正文索引足够）。</summary>
    private static string XmlText(Stream stream)
    {
        var sb = new StringBuilder(2048);
        using var reader = XmlReader.Create(stream, new XmlReaderSettings
        {
            DtdProcessing = DtdProcessing.Ignore,
            IgnoreWhitespace = false,
            CloseInput = false,
        });
        while (reader.Read())
        {
            if (reader.NodeType == XmlNodeType.Text || reader.NodeType == XmlNodeType.CDATA)
                sb.Append(reader.Value).Append(' ');
            if (sb.Length > MaxChars * 4) break;   // 先兜一个上限，后面还会截
        }
        return sb.ToString();
    }

    // ─────────────────────────── epub ───────────────────────────

    /// <summary>
    /// epub 就是 zip + 一堆 xhtml。取所有 <c>.xhtml / .html / .htm</c> 条目，
    /// 去标签后拼起来。
    ///
    /// **顺序按条目名排，不是 OPF spine 的阅读顺序** —— 正文索引只关心"这本书里有没有
    /// 这个词"，顺序不影响命中；真要按阅读顺序还得多解一层 container.xml → OPF → spine，
    /// 对摘要级的功能不值得。
    /// </summary>
    private static string FromEpub(string path, long maxBytes)
    {
        var pages = new List<ZipArchiveEntry>();
        using var zip = ZipFile.OpenRead(path);
        foreach (var entry in zip.Entries)
        {
            string n = entry.FullName;
            if (n.EndsWith(".xhtml", StringComparison.OrdinalIgnoreCase) ||
                n.EndsWith(".html", StringComparison.OrdinalIgnoreCase) ||
                n.EndsWith(".htm", StringComparison.OrdinalIgnoreCase))
                pages.Add(entry);
        }
        pages.Sort((a, b) => string.CompareOrdinal(a.FullName, b.FullName));

        var sb = new StringBuilder(4096);
        foreach (var page in pages)
        {
            sb.Append(StripHtml(ReadEntryHead(page, maxBytes))).Append(' ');
            if (sb.Length > MaxChars * 2) break;   // 后面 Clean/截断还会收一次
        }
        return sb.ToString();
    }

    // ─────────────────────────── rtf ───────────────────────────

    /// <summary>
    /// rtf：纯托管手写解析，不引库。
    ///
    /// RTF 是 **7-bit 安全**编码：文件里的字节全在 ASCII 范围内，真正的字符要么是
    /// 控制字（<c>\uN</c>），要么是 <c>\'hh</c> 转义（一个字节）。所以按 Latin1 一对一
    /// 映射读进来不会乱 —— 需要"解码"的只有这两类。
    ///
    /// 只做正文索引需要的部分：跳掉字体表/颜色表/样式表/文档属性/图片/嵌入对象/页眉页脚
    /// （这些组里的字符串是配置不是内容），把 <c>\par \line \tab</c> 换成空格。
    /// 未知的格式控制字（<c>\fs24 \deff0</c> 之类）本来就不产字，忽略即可。
    /// </summary>
    private static string FromRtf(string path, long maxBytes)
    {
        int read = ReadHeadBytes(path, maxBytes, out byte[] buf);
        string raw = Encoding.Latin1.GetString(buf, 0, read);

        var sb = new StringBuilder(raw.Length / 2);
        int depth = 0;
        int skipFrom = -1;                    // 进入"整段跳过"的组时的深度；-1 = 不在跳过中

        /* 连续的 \'hh 必须攒起来一起解：中文是**两字节**（\'d6\'d0 = "中"），
         * 一个字节单独丢给 GB18030 只会得到一个替换字符。 */
        var pending = new List<byte>(8);
        void Flush()
        {
            if (pending.Count == 0) return;
            sb.Append(Gb18030.GetString(pending.ToArray()));
            pending.Clear();
        }

        int i = 0;
        while (i < raw.Length)
        {
            char c = raw[i];

            if (c == '{') { depth++; i++; continue; }
            if (c == '}')
            {
                if (skipFrom == depth) skipFrom = -1;
                if (depth > 0) depth--;
                if (skipFrom < 0) Flush();     // 组结束时把攒着的转义字节吐出来
                i++;
                continue;
            }
            if (skipFrom >= 0) { i++; continue; }   // 跳过组里只跟踪花括号

            if (c == '\\')
            {
                i++;
                if (i >= raw.Length) break;
                char e = raw[i];

                if (e == '\'')
                {
                    if (i + 2 < raw.Length && TryHex(raw[i + 1], out int hi) && TryHex(raw[i + 2], out int lo))
                    {
                        pending.Add((byte)((hi << 4) | lo));
                        i += 3;
                        continue;
                    }
                    i += 1;
                    continue;
                }
                if (e == '\\' || e == '{' || e == '}')
                {
                    Flush();
                    sb.Append(e);
                    i++;
                    continue;
                }
                if (e == '\r' || e == '\n')
                {
                    // 行末的反斜杠 = 换行控制符（RTF 用它断行，不是内容）
                    Flush();
                    sb.Append(' ');
                    i++;
                    if (i < raw.Length && raw[i] == '\n') i++;
                    continue;
                }
                if (e == '*')
                {
                    // \* 开头的组是"不认识就整段忽略"的提示，直接跳
                    Flush();
                    skipFrom = depth;
                    i++;
                    continue;
                }
                if (!char.IsAsciiLetter(e)) { i++; continue; }

                // 控制字：名字 + 可选有符号参数 + 一个空格分隔符（那个空格不是内容）
                int nameStart = i;
                while (i < raw.Length && char.IsAsciiLetter(raw[i])) i++;
                string word = raw.Substring(nameStart, i - nameStart).ToLowerInvariant();

                bool negative = false;
                if (i < raw.Length && raw[i] == '-') { negative = true; i++; }
                int digitStart = i;
                int number = 0;
                while (i < raw.Length && raw[i] >= '0' && raw[i] <= '9')
                {
                    number = (number * 10) + (raw[i] - '0');
                    i++;
                }
                bool hasNumber = i > digitStart;
                if (negative) number = -number;
                if (i < raw.Length && raw[i] == ' ') i++;

                switch (word)
                {
                    case "fonttbl":
                    case "colortbl":
                    case "stylesheet":
                    case "info":
                    case "pict":
                    case "object":
                    case "header":
                    case "headerl":
                    case "headerr":
                    case "headerf":
                    case "footer":
                    case "footerl":
                    case "footerr":
                    case "footerf":
                        Flush();
                        skipFrom = depth;
                        break;

                    case "par":
                    case "line":
                    case "tab":
                    case "sect":
                    case "page":
                        Flush();
                        sb.Append(' ');
                        break;

                    case "u":
                        Flush();
                        if (hasNumber)
                        {
                            // 有符号 16 位；负数 +65536 才是真正的码位（\u-10179? 这种）
                            int code = number < 0 ? number + 65536 : number;
                            if (code > 0 && code <= 0xFFFF) sb.Append((char)code);
                            /* 紧随的"替身字符"（通常是 ? 或 \'hh）不属于正文 —— 跳过它。
                             * 上标/下标那类非 BMP 字符是两个 \u 连着，跳过替身之后
                             * 两个代理项仍然相邻，拼起来就是完整的一对。 */
                            if (i < raw.Length)
                            {
                                if (raw[i] == '\\' && i + 1 < raw.Length && raw[i + 1] == '\'')
                                    i += (i + 3 < raw.Length) ? 4 : 2;
                                else i++;
                            }
                        }
                        break;

                    default:
                        // \ansi \deff0 \fs24 \pard \ql … 都是格式，不产字
                        break;
                }
                continue;
            }

            if (c == '\r' || c == '\n' || c == '\t') { i++; continue; }   // 源文件里的换行只是排版
            Flush();
            sb.Append(c);
            i++;
        }
        Flush();
        return sb.ToString();
    }

    private static bool TryHex(char c, out int value)
    {
        if (c >= '0' && c <= '9') { value = c - '0'; return true; }
        if (c >= 'a' && c <= 'f') { value = c - 'a' + 10; return true; }
        if (c >= 'A' && c <= 'F') { value = c - 'A' + 10; return true; }
        value = 0;
        return false;
    }

    // ─────────────────────────── PDF ───────────────────────────

    private static string FromPdf(string path, int maxPages)
    {
        if (maxPages <= 0) maxPages = 50;
        using var doc = UglyToad.PdfPig.PdfDocument.Open(path);
        var sb = new StringBuilder(4096);
        int page = 0;
        foreach (var p in doc.GetPages())
        {
            if (++page > maxPages) break;
            sb.Append(p.Text).Append(' ');
            if (sb.Length > MaxChars * 2) break;
        }
        return sb.ToString();
    }

    // ─────────────────────────── 清洗 ───────────────────────────

    private static readonly Regex ScriptStyle = new(
        @"<(script|style)\b[^>]*>.*?</\1>",
        RegexOptions.IgnoreCase | RegexOptions.Singleline | RegexOptions.Compiled);

    private static readonly Regex Tags = new(@"<[^>]+>", RegexOptions.Compiled);

    private static string StripHtml(string html)
    {
        if (html.Length == 0) return "";
        string noScript = ScriptStyle.Replace(html, " ");
        return Tags.Replace(noScript, " ");
    }

    /// <summary>压空白、去控制字符：倒排索引不需要它们，留着只会让摘要难读。</summary>
    private static string Clean(string text)
    {
        if (string.IsNullOrEmpty(text)) return "";
        var sb = new StringBuilder(text.Length);
        bool lastSpace = false;
        foreach (char c in text)
        {
            if (c == '\uFFFD') continue;
            if (char.IsControl(c))
            {
                if (c is '\n' or '\r' or '\t') { if (!lastSpace) { sb.Append(' '); lastSpace = true; } }
                continue;
            }
            if (char.IsWhiteSpace(c))
            {
                if (!lastSpace) { sb.Append(' '); lastSpace = true; }
                continue;
            }
            sb.Append(c);
            lastSpace = false;
        }
        return sb.ToString().Trim();
    }
}
