using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Text;
using InputPlus.Core.Settings;

namespace InputPlus;

/// <summary>
/// 正文抽取（全文搜索的"文件 → 文本"那一步）的格式覆盖，以及"支持哪些格式"与
/// "默认抽哪些"并成同一个真源。
///
/// 为什么要专门钉：正文抽取**抽不出字不会报错**。文件照样被枚举、照样进索引，
/// 只是那条记录里没有正文 —— 用户看到的是"我明明搜索得到文件名、搜不到里面的字"，
/// 而设置页只会显示"失败 0 个"。这一组用例就是那个缺口唯一的警报器。
///
/// 夹具一律现场造（<see cref="ZipArchive"/> / 直接写字节），用完即删：
/// 仓库里不放二进制夹具，否则 diff 看不出改了什么、也说不清是谁造的。
/// </summary>
public static partial class SelfTest
{
    // ───────────────────────── 夹具助手 ─────────────────────────

    private static string NewContentDir()
    {
        string dir = Path.Combine(Path.GetTempPath(), "ip-content-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        return dir;
    }

    private static void DropContentDir(string dir)
    {
        try { Directory.Delete(dir, recursive: true); } catch { /* 自检不因清理失败变红 */ }
    }

    /// <summary>造一个 zip：条目名 → 文本内容（UTF-8）。</summary>
    private static void WriteContentZip(string path, params (string name, string content)[] entries)
    {
        using var fs = new FileStream(path, FileMode.Create, FileAccess.Write);
        using var zip = new ZipArchive(fs, ZipArchiveMode.Create);
        foreach ((string name, string content) in entries)
        {
            ZipArchiveEntry entry = zip.CreateEntry(name, CompressionLevel.Fastest);
            using var s = entry.Open();
            byte[] bytes = Encoding.UTF8.GetBytes(content);
            s.Write(bytes, 0, bytes.Length);
        }
    }

    /// <summary>抽一段文本；失败时返回 <c>&lt;失败:原因码&gt;</c>，让断言里能看见原因。</summary>
    private static string ContentText(string path, string ext)
    {
        bool ok = Core.Qbar.Content.TextExtractor.TryExtract(path, ext, 8L * 1024 * 1024, 50,
                                                            out string text, out string reason);
        return ok ? text : "<失败:" + reason + ">";
    }

    private static string OdfXml(string text) =>
        "<?xml version=\"1.0\" encoding=\"UTF-8\"?>" +
        "<office:document-content xmlns:office=\"urn:oasis:names:tc:opendocument:xmlns:office:1.0\" " +
        "xmlns:text=\"urn:oasis:names:tc:opendocument:xmlns:text:1.0\">" +
        "<office:body><office:text><text:p>" + text + "</text:p></office:text></office:body>" +
        "</office:document-content>";

    // ───────────────────────── 1. ODF ─────────────────────────

    /// <summary>odt / ods / odp 三种共用一个 content.xml；flat 版（没有 zip）也要能抽。</summary>
    internal static void TestQbarContentFormats()
    {
        string dir = NewContentDir();
        try
        {
            foreach ((string ext, string marker) in new[]
                     {
                         ("odt", "文字处理的正文段落"),
                         ("ods", "表格里的单元格文字"),
                         ("odp", "演示页的标题文字"),
                     })
            {
                string path = Path.Combine(dir, "样张." + ext);
                WriteContentZip(path, ("content.xml", OdfXml(marker)));
                CheckEqual("正文抽取：ODF(" + ext + ") 取出 content.xml 的正文", ContentText(path, ext), marker);
            }

            // 没有 content.xml：不能抛，也不能算"抽成功"（否则索引里一条空记录，谁也看不出）
            string broken = Path.Combine(dir, "没有正文.odt");
            WriteContentZip(broken,
                ("META-INF/manifest.xml", "<manifest/>"),
                ("styles.xml", "<styles/>"));
            CheckEqual("正文抽取：ODF 没有 content.xml → empty（不抛）", ContentText(broken, "odt"), "<失败:empty>");

            // flat ODF：整份就是一个 xml 文件，没有 zip
            foreach ((string ext, string marker) in new[]
                     {
                         ("fodt", "flat 文档的正文"),
                         ("fods", "flat 表格的单元格"),
                         ("fodp", "flat 演示的标题"),
                     })
            {
                string path = Path.Combine(dir, "flat." + ext);
                File.WriteAllText(path, OdfXml(marker), new UTF8Encoding(false));
                CheckEqual("正文抽取：flat ODF(" + ext + ") 直接从 xml 取正文", ContentText(path, ext), marker);
            }
        }
        finally { DropContentDir(dir); }
    }

    // ───────────────────────── 2. epub ─────────────────────────

    internal static void TestQbarContentEpub()
    {
        string dir = NewContentDir();
        try
        {
            string path = Path.Combine(dir, "书.epub");
            WriteContentZip(path,
                ("mimetype", "application/epub+zip"),
                ("OEBPS/ch01.xhtml",
                 "<html><body><h1>第一章标题</h1><p>第一章的正文内容</p></body></html>"),
                ("OEBPS/ch02.htm",
                 "<html><body><p>第二章的正文内容</p></body></html>"),
                ("OEBPS/cover.jpg", "not really a jpeg"));   // 非 xhtml 条目必须被跳过

            string text = ContentText(path, "epub");
            Check("正文抽取：epub 抽到第一章", text.Contains("第一章的正文内容", StringComparison.Ordinal), text);
            Check("正文抽取：epub 抽到 .htm 的第二章", text.Contains("第二章的正文内容", StringComparison.Ordinal), text);
            Check("正文抽取：epub 去掉了标签", !text.Contains("<p>", StringComparison.Ordinal), text);
            CheckEqual("正文抽取：epub 按条目名排序（ch01 在 ch02 之前）",
                text.IndexOf("第一章", StringComparison.Ordinal) < text.IndexOf("第二章", StringComparison.Ordinal), true);
            Check("正文抽取：epub 不把 jpg 条目当正文",
                !text.Contains("not really a jpeg", StringComparison.Ordinal), text);
        }
        finally { DropContentDir(dir); }
    }

    // ───────────────────────── 3. rtf ─────────────────────────

    internal static void TestQbarContentRtf()
    {
        string dir = NewContentDir();
        try
        {
            string Make(string name, string rtf)
            {
                string p = Path.Combine(dir, name);
                File.WriteAllText(p, rtf, Encoding.Latin1);   // RTF 是 7-bit 安全编码
                return p;
            }

            CheckEqual("正文抽取：rtf 控制字 \\par 变空格",
                ContentText(Make("a.rtf", @"{\rtf1\ansi hello \par world}"), "rtf"), "hello world");

            CheckEqual("正文抽取：rtf \\uN 有符号码位（\\u20320?\\u22909? → 你好）",
                ContentText(Make("b.rtf", @"{\rtf1\ansi \u20320?\u22909?}"), "rtf"), "你好");

            CheckEqual("正文抽取：rtf \\'hh 按 GB18030 解（\\'d6\\'d0\\'b9\\'fa → 中国）",
                ContentText(Make("c.rtf", @"{\rtf1\ansi \'d6\'d0\'b9\'fa}"), "rtf"), "中国");

            /* 这两条用**纯 ASCII** 造：真实的 RTF 文件里不可能出现裸中文 ——
             * 字符要么是 `\uN`、要么是 `\'hh`，文件本身是 7-bit 安全的。
             * 中文覆盖由上面 `\'hh` 与 `\uN` 两条负责。 */
            CheckEqual("正文抽取：rtf 跳过 fonttbl 组（字体名不算正文）",
                ContentText(Make("d.rtf", @"{\rtf1{\fonttbl{\f0\fnil Arial;}}\ansi body only these words}"), "rtf"),
                "body only these words");

            CheckEqual("正文抽取：rtf 跳过 \\* 未知组",
                ContentText(Make("e.rtf", @"{\rtf1{\*\generator Riched20 10.0;}\ansi body}"), "rtf"), "body");

            CheckEqual("正文抽取：rtf 转义 \\\\ \\{ \\}",
                ContentText(Make("f.rtf", @"{\rtf1 a\\b \{c\} }"), "rtf"), "a\\b {c}");
        }
        finally { DropContentDir(dir); }
    }

    // ───────────────────────── 4. visio（vsdx / vsdm） ─────────────────────────

    /// <summary>
    /// vsdx / vsdm 也是 OPC zip，正文在 <c>visio/pages/page*.xml</c> 的 <c>&lt;Text&gt;</c> 里。
    ///
    /// 这一组真正要钉的是**"母版不进索引"**：<c>visio/masters/*.xml</c> 里是模具自带的
    /// 模板文字（"流程开始""输入""判断"这类占位提示），属于模板而不是这一个文件的作者
    /// 写下的内容 —— 抽进来的后果是每个用了同一套模具的图都多出同一批词，
    /// 而且搜这些词会命中一堆"其实没写过"的图。
    /// </summary>
    internal static void TestQbarContentVisio()
    {
        string dir = NewContentDir();
        try
        {
            const string ns = "xmlns:v=\"http://schemas.microsoft.com/office/visio/2012/main\"";
            string Page(string text) =>
                "<?xml version=\"1.0\" encoding=\"UTF-8\"?>" +
                "<v:PageContents " + ns + "><v:Shapes><v:Shape><v:Text>" + text + "</v:Text>" +
                "</v:Shape></v:Shapes></v:PageContents>";

            var texts = new Dictionary<string, string>(StringComparer.Ordinal);
            foreach (string ext in new[] { "vsdx", "vsdm" })
            {
                string path = Path.Combine(dir, "流程图." + ext);
                WriteContentZip(path,
                    ("[Content_Types].xml", "<Types/>"),
                    ("visio/pages/page1.xml", Page("流程从这一步开始")),
                    ("visio/pages/page2.xml", Page("第二页的说明文字")),
                    ("visio/pages/_rels/pages.xml.rels", "<Relationships/>"),   // 不是 .xml 也不该进
                    ("visio/masters/master1.xml", Page("母版里的模板文字")),
                    ("visio/document.xml", Page("文档级设置里的字体名")));

                string text = ContentText(path, ext);
                texts[ext] = text;
                Check("正文抽取：" + ext + " 页面里的文字进索引",
                    text.Contains("流程从这一步开始", StringComparison.Ordinal), text);
                Check("正文抽取：" + ext + " 第二页的文字也进索引",
                    text.Contains("第二页的说明文字", StringComparison.Ordinal), text);
                Check("正文抽取：" + ext + " 母版文字不进索引（那是模板文字，不是这个文件的内容）",
                    !text.Contains("母版里的模板文字", StringComparison.Ordinal), text);
                Check("正文抽取：" + ext + " 的 visio/document.xml 不进索引",
                    !text.Contains("文档级设置里的字体名", StringComparison.Ordinal), text);
            }

            CheckEqual("正文抽取：vsdm 与 vsdx 走同一条路径（抽出的文字完全相同）",
                texts["vsdm"], texts["vsdx"]);
        }
        finally { DropContentDir(dir); }
    }

    // ───────────────────────── 5. docx / pptx 的非正文 ─────────────────────────

    internal static void TestQbarContentOfficeExtras()
    {
        string dir = NewContentDir();
        try
        {
            const string ns = "xmlns:w=\"urn:schemas-microsoft-com:office:word\"";
            string Para(string t) => "<w:p><w:r><w:t>" + t + "</w:t></w:r></w:p>";
            string Doc(string body) =>
                "<?xml version=\"1.0\" encoding=\"UTF-8\"?><w:document " + ns + "><w:body>" + body + "</w:body></w:document>";

            string docx = Path.Combine(dir, "带页眉.docx");
            WriteContentZip(docx,
                ("word/document.xml", Doc(Para("正文第一段"))),
                ("word/header1.xml", Doc(Para("页眉里的公司名"))),
                ("word/footer1.xml", Doc(Para("页脚里的页码说明"))),
                ("word/footnotes.xml", Doc(Para("脚注里的定义"))),
                ("word/comments.xml", Doc(Para("批注里的审阅意见"))),
                ("word/styles.xml", Doc(Para("样式名不该进索引"))));

            string docxText = ContentText(docx, "docx");
            Check("正文抽取：docx 正文还在", docxText.Contains("正文第一段", StringComparison.Ordinal), docxText);
            Check("正文抽取：docx 页眉文字进索引", docxText.Contains("页眉里的公司名", StringComparison.Ordinal), docxText);
            Check("正文抽取：docx 页脚文字进索引", docxText.Contains("页脚里的页码说明", StringComparison.Ordinal), docxText);
            Check("正文抽取：docx 脚注文字进索引", docxText.Contains("脚注里的定义", StringComparison.Ordinal), docxText);
            Check("正文抽取：docx 批注文字进索引", docxText.Contains("批注里的审阅意见", StringComparison.Ordinal), docxText);
            Check("正文抽取：docx 的 styles.xml 不进索引",
                !docxText.Contains("样式名不该进索引", StringComparison.Ordinal), docxText);

            string pptx = Path.Combine(dir, "带备注.pptx");
            WriteContentZip(pptx,
                ("ppt/slides/slide1.xml", "<p:sld xmlns:p=\"urn:p\"><p:t>第一页的标题文字</p:t></p:sld>"),
                ("ppt/notesSlides/notesSlide1.xml", "<p:notes xmlns:p=\"urn:p\"><p:t>演讲者备注的内容</p:t></p:notes>"),
                ("ppt/slideLayouts/slideLayout1.xml", "<l:lay xmlns:l=\"urn:l\"><l:t>版式里的占位符</l:t></l:lay>"));

            string pptxText = ContentText(pptx, "pptx");
            Check("正文抽取：pptx 幻灯片正文进索引", pptxText.Contains("第一页的标题文字", StringComparison.Ordinal), pptxText);
            Check("正文抽取：pptx 演讲者备注进索引", pptxText.Contains("演讲者备注的内容", StringComparison.Ordinal), pptxText);
            Check("正文抽取：pptx 的 slideLayouts 不进索引",
                !pptxText.Contains("版式里的占位符", StringComparison.Ordinal), pptxText);
        }
        finally { DropContentDir(dir); }
    }

    // ───────────────────────── 6. 白名单真源 ─────────────────────────

    /// <summary>
    /// "抽取器支持哪些格式" 与 "出厂默认抽哪些" 必须是同一份名单。
    ///
    /// v1.9.7 之前是两处手写：Supported 57 种，默认串 10 种 —— 剩下 47 种只有用户
    /// 自己去设置页加才会被抽，而没有任何提示、也没有任何用例会红。这条断言就是
    /// 那个缺口的封口条：谁往 Supported 里加格式却忘了默认串，这里立刻报出来。
    /// </summary>
    internal static void TestQbarContentWhitelistSource()
    {
        var supported = Core.Qbar.Content.TextExtractor.Supported;

        var defaults = new HashSet<string>(
            (new QbarContentOptions().Extensions ?? "")
                .Split(new[] { ';', ',', ' ' }, StringSplitOptions.RemoveEmptyEntries)
                .Select(x => x.Trim().TrimStart('.').ToLowerInvariant()),
            StringComparer.OrdinalIgnoreCase);

        List<string> missing = supported.Where(x => !defaults.Contains(x))
                                        .OrderBy(x => x, StringComparer.Ordinal).ToList();
        CheckEqual("正文白名单：Supported 里每个扩展名都在出厂默认里", missing.Count, 0);
        if (missing.Count > 0)
            Check("正文白名单：漏在默认串外的扩展名", false, string.Join(";", missing));

        List<string> ghosts = defaults.Where(x => !supported.Contains(x))
                                      .OrderBy(x => x, StringComparer.Ordinal).ToList();
        CheckEqual("正文白名单：出厂默认里没有'抽取器不认识'的扩展名", ghosts.Count, 0);
        if (ghosts.Count > 0)
            Check("正文白名单：默认串里多出来的扩展名", false, string.Join(";", ghosts));

        CheckEqual("正文白名单：条数与可抽格式数一致", defaults.Count, supported.Count);

        // 默认串本身要干净：不带点、没有空段、没有重复
        string raw = new QbarContentOptions().Extensions ?? "";
        Check("正文白名单：默认串里没有点号", !raw.Contains('.', StringComparison.Ordinal), raw);
        CheckEqual("正文白名单：默认串拆出来的段数 = 去重后的段数",
            raw.Split(new[] { ';' }, StringSplitOptions.RemoveEmptyEntries).Length, defaults.Count);
    }

    // ───────────────────────── 7. 老配置迁移 ─────────────────────────

    /// <summary>
    /// 改了属性的初始值，只对"全新安装"生效 —— 老用户的 settings.json 里存着旧默认串，
    /// 读回来就把它盖回去了。这一组钉迁移的两条边界：**恰好等于旧默认串**才换，
    /// 其余一律不动（那是用户自己的决定）。
    /// </summary>
    internal static void TestQbarContentMigration()
    {
        string newDefault = new QbarContentOptions().Extensions;

        var old = DefaultSettings.Create();
        old.Qbar.Content.Extensions = QbarContentOptions.LegacyDefaultExtensions;
        SettingsStore.Normalize(old);
        CheckEqual("配置迁移：旧默认串 → 换成新默认（全量）", old.Qbar.Content.Extensions, newDefault);

        string once = old.Qbar.Content.Extensions ?? "";
        SettingsStore.Normalize(old);
        CheckEqual("配置迁移：迁移是幂等的（再跑一次不变）", old.Qbar.Content.Extensions, once);

        var custom = DefaultSettings.Create();
        custom.Qbar.Content.Extensions = "pdf;txt";
        SettingsStore.Normalize(custom);
        CheckEqual("配置迁移：用户自己改过的 pdf;txt 原样保留", custom.Qbar.Content.Extensions, "pdf;txt");

        var emptied = DefaultSettings.Create();
        emptied.Qbar.Content.Extensions = "";
        SettingsStore.Normalize(emptied);
        CheckEqual("配置迁移：空串（＝用户清空了）也不动", emptied.Qbar.Content.Extensions, "");

        // 大小写/空白不同的旧默认串同样算"从没动过"
        var messy = DefaultSettings.Create();
        messy.Qbar.Content.Extensions = "  PDF;DOCX;XLSX;PPTX;TXT;MD;HTML;HTM;CSV;JSON;LOG  ";
        SettingsStore.Normalize(messy);
        CheckEqual("配置迁移：仅大小写/首尾空白不同的旧默认串也算没动过",
            messy.Qbar.Content.Extensions, newDefault);
    }

    // ───────────────────────── 重建失败的真话 ─────────────────────────

    /// <summary>
    /// 「重建正文索引」在**旧目录删不掉**时不许假装成功（2026-12-11 的用户现场）。
    ///
    /// 现场链路：点重建 → <c>_cts.Cancel()</c> → 抽取线程还没退干净、文件句柄还开着
    /// → `Directory.Delete(recursive: true)` 失败被空 catch 吞掉 → 照样 `Start()`
    /// → 在一份旧 schema 的目录上重开 →
    /// `Schema error: 'An index exists but the schema does not match.'`。
    /// 用户看到的是"点了重建，报失败，还卡着不动"，而屏幕上没有任何可行动的线索。
    ///
    /// 这条断言钉住三件事（任何一条漏掉都会让"假成功"回来）：
    ///   · <c>Building == false</c> —— 失败之后不能挂着一个假的"正在重建"；
    ///   · <c>Problem</c> 非空且带路径 —— 设置页才有东西可显示，用户才知道该删哪个目录；
    ///   · <c>Ready == false</c> —— 否则搜索会拿旧索引冒充"已就绪"。
    ///
    /// 夹具：一个被 <see cref="FileShare.None"/> 独占打开的文件。删它必然失败，
    /// 这是"删不掉"最小、最稳定的复现，不需要真的装一个杀软。
    /// 索引目录用 <c>UseIndexDirForTest</c> 借出、Dispose 时还原 ——
    /// 绝不能把用户真实的索引路径和状态留在临时值上。
    ///
    /// 另外配一个**反面对照**（干净目录 → 必须真的清掉、Problem 必须为空）：
    /// 否则把删除重试改成"永远失败"的注入会让上面几条照样全绿，
    /// 那只能证明"失败时没崩"，证明不了"成功路径还在"。
    /// </summary>
    internal static void TestQbarContentRebuildFailure()
    {
        string dir = NewContentDir();
        string locked = Path.Combine(dir, "locked.idx");
        try
        {
            using var hold = new FileStream(locked, FileMode.Create, FileAccess.Write, FileShare.None);
            using (Core.Qbar.Content.ContentIndex.UseIndexDirForTest(dir))
            {
                Core.Qbar.Content.ContentIndex.RequestRebuild();

                Check("重建正文索引：旧目录删不掉时不许挂着「正在建」",
                    !Core.Qbar.Content.ContentIndex.Building,
                    "Building 仍为 true");
                Check("重建正文索引：旧目录删不掉时 Problem 要有原因（界面得能显示出来）",
                    Core.Qbar.Content.ContentIndex.Problem.Length > 0, "");
                Check("重建正文索引：旧目录删不掉时 Ready 必须归零（不许拿旧索引冒充就绪）",
                    !Core.Qbar.Content.ContentIndex.Ready, "");
                Check("重建正文索引：失败原因里带着索引目录路径",
                    Core.Qbar.Content.ContentIndex.Problem.Contains(dir, StringComparison.OrdinalIgnoreCase),
                    Core.Qbar.Content.ContentIndex.Problem);
                Check("重建正文索引：删不掉时旧目录**原样留着**（没有删一半就往下走）",
                    File.Exists(locked), "");
            }
        }
        finally
        {
            DropContentDir(dir);
        }

        /* 反面对照：目录能删掉的时候必须**真的清掉再开始**。
         * 没有这一条，把删除重试改成"永远失败"的注入会让上面四条照样全绿 ——
         * 那种断言只能证明"失败时没崩"，证明不了"成功路径还在"。 */
        string clean = NewContentDir();
        string marker = Path.Combine(clean, "stale.idx");
        try
        {
            File.WriteAllText(marker, "旧索引残留");
            using (Core.Qbar.Content.ContentIndex.UseIndexDirForTest(clean))
            {
                Core.Qbar.Content.ContentIndex.RequestRebuild();

                Check("重建正文索引：旧目录能删掉时真的清干净了（不许在旧目录上重开）",
                    !File.Exists(marker), "旧文件还在：" + marker);
                Check("重建正文索引：能删掉时 Problem 必须是空的（不许把成功也报成失败）",
                    Core.Qbar.Content.ContentIndex.Problem.Length == 0,
                    Core.Qbar.Content.ContentIndex.Problem);
            }
        }
        finally
        {
            DropContentDir(clean);
        }
    }

    // ───────────────────────── 8. PDF 自带解析器 ─────────────────────────

    private static byte[] PdfLatin(string text) => Encoding.Latin1.GetBytes(text);

    private static byte[] PdfStreamBody(string entries, byte[] data)
    {
        string head = "<< " + entries + (entries.Length > 0 ? " " : "") + "/Length " + data.Length + " >>\nstream\n";
        byte[] hb = PdfLatin(head);
        byte[] tail = PdfLatin("\nendstream");
        var result = new byte[hb.Length + data.Length + tail.Length];
        Buffer.BlockCopy(hb, 0, result, 0, hb.Length);
        Buffer.BlockCopy(data, 0, result, hb.Length, data.Length);
        Buffer.BlockCopy(tail, 0, result, hb.Length + data.Length, tail.Length);
        return result;
    }

    private static byte[] PdfZlib(byte[] raw)
    {
        using var ms = new MemoryStream();
        ms.WriteByte(0x78);
        ms.WriteByte(0x9C);
        using (var ds = new DeflateStream(ms, CompressionLevel.Optimal, leaveOpen: true))
            ds.Write(raw, 0, raw.Length);
        return ms.ToArray();
    }

    private static byte[] PdfAssemble(IReadOnlyList<byte[]> bodies, bool encrypted = false)
    {
        using var ms = new MemoryStream();
        void Write(string text)
        {
            byte[] b = PdfLatin(text);
            ms.Write(b, 0, b.Length);
        }
        Write("%PDF-1.4\n%\u00E2\u00E3\u00CF\u00D3\n");
        var offsets = new int[bodies.Count + 1];
        for (int i = 0; i < bodies.Count; i++)
        {
            offsets[i + 1] = (int)ms.Position;
            Write((i + 1).ToString(CultureInfo.InvariantCulture) + " 0 obj\n");
            ms.Write(bodies[i], 0, bodies[i].Length);
            Write("\nendobj\n");
        }
        int xrefPos = (int)ms.Position;
        Write("xref\n0 " + (bodies.Count + 1).ToString(CultureInfo.InvariantCulture) + "\n");
        Write("0000000000 65535 f \n");
        for (int i = 1; i <= bodies.Count; i++)
            Write(offsets[i].ToString("D10", CultureInfo.InvariantCulture) + " 00000 n \n");
        Write("trailer\n<< /Size " + (bodies.Count + 1).ToString(CultureInfo.InvariantCulture) + " /Root 1 0 R"
              + (encrypted ? " /Encrypt 6 0 R" : "") + " >>\nstartxref\n" + xrefPos.ToString(CultureInfo.InvariantCulture)
              + "\n%%EOF\n");
        return ms.ToArray();
    }

    /// <summary>PDF 1.5 形态：对象打包进对象流，交叉引用走带 PNG 预测器的 xref 流。</summary>
    private static byte[] PdfPacked(string contentText)
    {
        string o1 = "<< /Type /Catalog /Pages 2 0 R >>";
        string o2 = "<< /Type /Pages /Kids [3 0 R] /Count 1 /Resources << /Font << /F1 5 0 R >> >> >>";
        string o3 = "<< /Type /Page /Parent 2 0 R /MediaBox [0 0 612 792] /Contents 4 0 R >>";
        byte[] o1b = PdfLatin(o1);
        byte[] o2b = PdfLatin(o2);
        byte[] o3b = PdfLatin(o3);
        int off2 = o1b.Length + 1;
        int off3 = off2 + o2b.Length + 1;
        byte[] header = PdfLatin($"1 0 2 {off2} 3 {off3}\n");
        byte[] payload = new byte[header.Length + o1b.Length + 1 + o2b.Length + 1 + o3b.Length];
        int p = 0;
        Buffer.BlockCopy(header, 0, payload, p, header.Length); p += header.Length;
        Buffer.BlockCopy(o1b, 0, payload, p, o1b.Length); p += o1b.Length; payload[p++] = (byte)'\n';
        Buffer.BlockCopy(o2b, 0, payload, p, o2b.Length); p += o2b.Length; payload[p++] = (byte)'\n';
        Buffer.BlockCopy(o3b, 0, payload, p, o3b.Length);

        byte[] fontObj = PdfLatin("<< /Type /Font /Subtype /Type1 /BaseFont /Helvetica /Encoding /WinAnsiEncoding >>");
        byte[] contentObj = PdfStreamBody("", PdfLatin(contentText));
        byte[] objStm = PdfStreamBody("/Type /ObjStm /N 3 /First " + header.Length.ToString(CultureInfo.InvariantCulture)
                                      + " /Filter /FlateDecode", PdfZlib(payload));

        using var ms = new MemoryStream();
        void Write(string text)
        {
            byte[] b = PdfLatin(text);
            ms.Write(b, 0, b.Length);
        }
        Write("%PDF-1.5\n");
        int off5 = (int)ms.Position;
        Write("5 0 obj\n");
        ms.Write(fontObj, 0, fontObj.Length);
        Write("\nendobj\n");
        int off4 = (int)ms.Position;
        Write("4 0 obj\n");
        ms.Write(contentObj, 0, contentObj.Length);
        Write("\nendobj\n");
        int off6 = (int)ms.Position;
        Write("6 0 obj\n");
        ms.Write(objStm, 0, objStm.Length);
        Write("\nendobj\n");
        int off7 = (int)ms.Position;

        byte[][] rows = new byte[8][];
        byte[] Row(byte type, long field2, long field3) => new[]
        {
            type,
            (byte)(field2 >> 24), (byte)(field2 >> 16), (byte)(field2 >> 8), (byte)field2,
            (byte)(field3 >> 8), (byte)field3,
        };
        rows[0] = Row(0, 0, 65535);
        rows[1] = Row(2, 6, 0);
        rows[2] = Row(2, 6, 1);
        rows[3] = Row(2, 6, 2);
        rows[4] = Row(1, off4, 0);
        rows[5] = Row(1, off5, 0);
        rows[6] = Row(1, off6, 0);
        rows[7] = Row(1, off7, 0);

        // PNG Up（Predictor 12）编码：每行前缀 2 + 与上一行的差值
        byte[] encoded = new byte[rows.Length * 8];
        var prev = new byte[7];
        for (int r = 0; r < rows.Length; r++)
        {
            encoded[r * 8] = 2;
            for (int i = 0; i < 7; i++)
            {
                encoded[r * 8 + 1 + i] = (byte)(rows[r][i] - prev[i]);
                prev[i] = rows[r][i];
            }
        }
        byte[] xrefBody = PdfStreamBody(
            "/Type /XRef /Size 8 /W [1 4 2] /Root 1 0 R /Filter /FlateDecode /DecodeParms << /Predictor 12 /Columns 7 >>",
            PdfZlib(encoded));
        Write("7 0 obj\n");
        ms.Write(xrefBody, 0, xrefBody.Length);
        Write("\nendobj\nstartxref\n" + off7.ToString(CultureInfo.InvariantCulture) + "\n%%EOF\n");
        return ms.ToArray();
    }

    internal static void TestQbarContentPdf()
    {
        string dir = NewContentDir();
        try
        {
            string Save(string name, byte[] bytes)
            {
                string path = Path.Combine(dir, name);
                File.WriteAllBytes(path, bytes);
                return path;
            }

            // 1) 经典 xref 表 + WinAnsi 简单字体
            var objects = new List<byte[]>
            {
                PdfLatin("<< /Type /Catalog /Pages 2 0 R >>"),
                PdfLatin("<< /Type /Pages /Kids [3 0 R] /Count 1 /Resources << /Font << /F1 5 0 R >> >> >>"),
                PdfLatin("<< /Type /Page /Parent 2 0 R /MediaBox [0 0 612 792] /Contents 4 0 R >>"),
                PdfStreamBody("", PdfLatin("BT /F1 24 Tf 72 720 Td (Hello PDF World) Tj ET")),
                PdfLatin("<< /Type /Font /Subtype /Type1 /BaseFont /Helvetica /Encoding /WinAnsiEncoding >>"),
            };
            CheckEqual("PDF：经典 xref + WinAnsi 抽出正文",
                ContentText(Save("simple.pdf", PdfAssemble(objects)), "pdf"), "Hello PDF World");

            // 2) TJ 数组里的大负字距补空格
            objects[3] = PdfStreamBody("", PdfLatin("BT /F1 12 Tf 72 700 Td [(Alpha) -300 (Beta)] TJ ET"));
            CheckEqual("PDF：TJ 负字距补空格",
                ContentText(Save("kern.pdf", PdfAssemble(objects)), "pdf"), "Alpha Beta");

            // 3) FlateDecode 内容流 + Td 换行
            objects[3] = PdfStreamBody("/Filter /FlateDecode",
                PdfZlib(PdfLatin("BT /F1 12 Tf 72 700 Td (Line one) Tj 0 -20 Td (Line two) Tj ET")));
            CheckEqual("PDF：FlateDecode 内容流 + 换行",
                ContentText(Save("flate.pdf", PdfAssemble(objects)), "pdf"), "Line one Line two");

            // 4) Type0 + Identity-H + ToUnicode（bfchar / bfrange）还原中文
            string cmap =
                "/CIDInit /ProcSet findresource begin\n12 dict begin\nbegincmap\n" +
                "/CMapName /Adobe-Identity-UCS def\n/CMapType 2 def\n" +
                "1 begincodespacerange\n<0000> <FFFF>\nendcodespacerange\n" +
                "2 beginbfchar\n<0001> <4F60>\n<0002> <597D>\nendbfchar\n" +
                "1 beginbfrange\n<0003> <0004> <4E16>\nendbfrange\nendcmap\nend\nend\n";
            var cjk = new List<byte[]>
            {
                PdfLatin("<< /Type /Catalog /Pages 2 0 R >>"),
                PdfLatin("<< /Type /Pages /Kids [3 0 R] /Count 1 /Resources << /Font << /F1 5 0 R >> >> >>"),
                PdfLatin("<< /Type /Page /Parent 2 0 R /MediaBox [0 0 612 792] /Contents 4 0 R >>"),
                PdfStreamBody("", PdfLatin("BT /F1 18 Tf 72 720 Td <0001000200030004> Tj ET")),
                PdfLatin("<< /Type /Font /Subtype /Type0 /BaseFont /SimSun /Encoding /Identity-H " +
                         "/DescendantFonts [6 0 R] /ToUnicode 7 0 R >>"),
                PdfLatin("<< /Type /Font /Subtype /CIDFontType2 /BaseFont /SimSun " +
                         "/CIDSystemInfo << /Registry (Adobe) /Ordering (Identity) /Supplement 0 >> >>"),
                PdfStreamBody("", PdfLatin(cmap)),
            };
            CheckEqual("PDF：Type0 + Identity-H + ToUnicode 还原中文（bfchar + bfrange 递增）",
                ContentText(Save("cjk.pdf", PdfAssemble(cjk)), "pdf"), "你好世丗");

            // 5) 多页 + maxPdfPages 上限
            var pages = new List<byte[]>
            {
                PdfLatin("<< /Type /Catalog /Pages 2 0 R >>"),
                PdfLatin("<< /Type /Pages /Kids [3 0 R 4 0 R] /Count 2 /Resources << /Font << /F1 7 0 R >> >> >>"),
                PdfLatin("<< /Type /Page /Parent 2 0 R /MediaBox [0 0 612 792] /Contents 5 0 R >>"),
                PdfLatin("<< /Type /Page /Parent 2 0 R /MediaBox [0 0 612 792] /Contents 6 0 R >>"),
                PdfStreamBody("", PdfLatin("BT /F1 12 Tf 72 700 Td (FirstPage) Tj ET")),
                PdfStreamBody("", PdfLatin("BT /F1 12 Tf 72 700 Td (SecondPage) Tj ET")),
                PdfLatin("<< /Type /Font /Subtype /Type1 /BaseFont /Helvetica /Encoding /WinAnsiEncoding >>"),
            };
            string multi = Save("multi.pdf", PdfAssemble(pages));
            CheckEqual("PDF：多页按顺序拼起来", ContentText(multi, "pdf"), "FirstPage SecondPage");
            bool multiOk = Core.Qbar.Content.TextExtractor.TryExtract(multi, "pdf", 8L * 1024 * 1024, 1,
                out string firstOnly, out string multiReason);
            Check("PDF：maxPdfPages=1 时只抽第一页", multiOk && firstOnly.Contains("FirstPage", StringComparison.Ordinal)
                && !firstOnly.Contains("SecondPage", StringComparison.Ordinal), firstOnly + "/" + multiReason);

            // 6) 加密 / 损坏 / 没有正文
            var encrypted = new List<byte[]>(objects)
            {
                PdfLatin("<< /Filter /Standard /V 1 /R 2 >>"),
            };
            CheckEqual("PDF：带 /Encrypt 归因为 encrypted",
                ContentText(Save("enc.pdf", PdfAssemble(encrypted, encrypted: true)), "pdf"), "<失败:encrypted>");
            CheckEqual("PDF：不是 PDF 的内容归因为 corrupt",
                ContentText(Save("bad.pdf", PdfLatin("%PDF-1.4\nthis is not a pdf\n")), "pdf"), "<失败:corrupt>");
            objects[3] = PdfStreamBody("", PdfLatin("BT ET"));
            CheckEqual("PDF：没有文字归因为 empty",
                ContentText(Save("empty.pdf", PdfAssemble(objects)), "pdf"), "<失败:empty>");

            // 7) PDF 1.5 对象流 + xref 流（含 PNG 预测器）
            CheckEqual("PDF：对象流 + xref 流 + PNG 预测器",
                ContentText(Save("packed.pdf", PdfPacked("BT /F1 14 Tf 72 700 Td (Packed Xref Text) Tj ET")), "pdf"),
                "Packed Xref Text");
        }
        finally { DropContentDir(dir); }
    }
}
