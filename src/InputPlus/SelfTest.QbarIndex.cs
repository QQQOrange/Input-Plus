using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using InputPlus.Core;
using InputPlus.Core.Qbar;
using InputPlus.Core.Qbar.Search;

namespace InputPlus;

/// <summary>
/// 文件索引与查询后端的自检。
///
/// 这一组是"索引内核换成 tantivy"之后新增的主体用例：中文子串、拼音首字母/全拼、
/// 正则、globs、谓词组合、取反、目录 vs 文件、排序与状态。每条都打在真实索引上
/// （夹具树 → <see cref="QbarIndex.PublishForTest"/> → 查询），不是 mock。
/// </summary>
public static partial class SelfTest
{
    /// <summary>
    /// 建一棵确定的夹具树。所有断言都只依赖这棵树里有什么，
    /// 不依赖用户磁盘上的内容 —— 换台机器跑结果必须一样。
    /// </summary>
    internal static string BuildIndexFixture(string root)
    {
        if (Directory.Exists(root)) Directory.Delete(root, true);
        Directory.CreateDirectory(root);

        void W(string relative, string content)
        {
            string full = Path.Combine(root, relative);
            Directory.CreateDirectory(Path.GetDirectoryName(full)!);
            File.WriteAllText(full, content, Encoding.UTF8);
        }

        W(@"文档\报告-2026.docx", "annual report body");
        /* 正则片段预筛（F5）要一条**真正存在**、形状又必须自动机才编得出来的名字：
         * `^rep\b-?\d+\.docx$` 里的 `\b` 不被 tantivy 的自动机接受，只能靠 rep + .docx 两段预筛。 */
        W(@"文档\rep-2026.docx", "regex fragment body");
        W(@"文档\说明.txt", "readme body");
        W(@"文档\设计稿\首页.html", "<html></html>");
        W(@"批量\00\filler-001.txt", "filler one");
        W(@"批量\00\filler-002.txt", "filler two");
        W(@"批量\01\filler-003.txt", "filler three");
        W(@"批量\01\子目录\placeholder.txt", "nested");
        W(@"下载\chrome_setup.exe", "not really an exe");
        W(@"图片\图-001.png", "not really a png");
        Directory.CreateDirectory(Path.Combine(root, "空目录"));
        return root;
    }

    /// <summary>
    /// 给夹具造一个临时根目录名。**后缀里不许有任何数字**（v1.7.119）。
    ///
    /// 为什么：取反词（`-002`）匹配的是「文件名 **或** 父目录全路径」—— 和肯定词共用
    /// 同一套 name_or_dir（Rust `build_parts` 的 `spec.neg` 分支，C# 侧
    /// `QbarSpecFilter.cs:110-111` 的 `leaf`/`dir` 两行同义）。夹具根名过去是
    /// `...-<32 位随机十六进制>`，那串里**偶尔正好出现 `002`**，于是
    /// `Spec(["filler"], NegTerms=["002"])` 会把整棵树一次性剔光，
    /// 表现成「取 0 条 · 本地复核剔除 0 条」—— 看着像索引坏了，其实是夹具自己撞的。
    /// v1.7.117 / v1.7.118 的全量里各红过一次，单跑却永远是绿的，
    /// 就是这个"每次随机串不同"在作祟。
    ///
    /// 根目录是测试自己造的，就该是确定的：去掉数字之后，任何数字型取反词
    /// 都不再可能命中它。十六进制只剩 a~f，6^32 种组合，够唯一。
    /// </summary>
    internal static string NewFixtureRoot(string prefix)
    {
        var letters = new StringBuilder(32);
        foreach (char c in Guid.NewGuid().ToString("N"))
        {
            if (char.IsLetter(c)) letters.Append(c);
        }
        return Path.Combine(Path.GetTempPath(), prefix + "-" + letters);
    }

    /// <summary>并发用例用：在某个目录下建 200 个不重叠文件，返回它们的路径（顺序固定）。</summary>
    private static List<string> BuildFanout(string dir, string tag)
    {
        var list = new List<string>(200);
        for (int i = 0; i < 200; i++)
        {
            string path = Path.Combine(dir, tag + "-" + i.ToString("000") + ".txt");
            File.WriteAllText(path, tag, Encoding.UTF8);
            list.Add(path);
        }
        return list;
    }



    /// <summary>把命中列表压成一行，断言失败时看得到到底命中了什么。</summary>
    internal static string DescribeHits(IEnumerable<FileSearchHit> hits)
    {
        var list = hits.Take(6).Select(h => (h.IsDir ? "[D] " : "") + System.IO.Path.GetFileName(h.Path)).ToList();
        return list.Count == 0 ? "（0 条）" : string.Join(" | ", list);
    }

    /// <summary>夹具索引上跑一次查询（谓词全部下推 + 本地复核）。</summary>
    private static List<FileSearchHit> SearchFixture(QbarSearchSpec spec, int limit = 40)
    {
        bool ok = QbarTantivyBackend.TryRun(spec, limit, out List<FileSearchHit> hits, out _, out _);
        return ok ? hits : new List<FileSearchHit>();
    }

    private static QbarSearchSpec Spec(List<string> terms, Action<QbarSearchSpec>? tweak = null)
    {
        var spec = new QbarSearchSpec();
        foreach (string t in terms) spec.Terms.Add(t);
        tweak?.Invoke(spec);
        return spec;
    }

    /// <summary>索引主体用例。约 70 条断言，全部走真实索引。</summary>
    private static void TestQbarIndex()
    {
        Check("索引：native 库可加载", TantivyApi.IsAvailable, TantivyApi.StatusText);
        Check("索引：native 库状态可读", TantivyApi.StatusText.Length > 0, TantivyApi.StatusText);
        Check("索引：索引目录在数据目录下",
            QbarIndex.IndexDir.StartsWith(AppPaths.DataDir, StringComparison.OrdinalIgnoreCase), QbarIndex.IndexDir);
        Check("索引：旧快照目录名与新目录不同",
            !string.Equals(QbarIndex.LegacyDir, QbarIndex.IndexDir, StringComparison.OrdinalIgnoreCase), "");

        /* ---- 根目录：盘根一律加（D61），且折叠逻辑必须生效 ----
         * 这两条守的是"覆盖面"这个最容易被顺手改掉的行为：盘根一旦退回"只在提权时加"，
         * D:\tmp、C:\Windows 这类路径就会从索引里消失，而所有查询断言都还是绿的
         * （它们查的是夹具树）。所以必须有独立用例钉住"根目录里到底有什么形状"。 */
        string[] roots = QbarRoots.Compute();
        bool hasDriveRoot = false;
        for (int i = 0; i < roots.Length; i++)
        {
            string r = roots[i];
            if (r.Length == 3 && r[1] == ':' && (r[2] == '\\' || r[2] == '/')) { hasDriveRoot = true; break; }
        }
        Check("索引：根目录包含固定磁盘盘根", hasDriveRoot,
            roots.Length == 0 ? "（一个根都没有）" : string.Join(" ；", roots));

        string nested = "";
        for (int i = 0; i < roots.Length && nested.Length == 0; i++)
        {
            for (int j = 0; j < roots.Length; j++)
            {
                if (i == j) continue;
                /* 双向都得是假：任意一个方向为真就说明其中一个被另一个包含（或两者相等），
                 * 那等于同一批文件被扫了两遍，结果里会出现两条一模一样的路径。 */
                if (QbarRoots.IsSameOrUnder(roots[i], roots[j])
                    || QbarRoots.IsSameOrUnder(roots[j], roots[i]))
                {
                    nested = roots[i] + " ⇄ " + roots[j];
                    break;
                }
            }
        }
        Check("索引：根目录互不包含", nested.Length == 0,
            roots.Length < 2 ? "根太少（" + roots.Length + " 个），无法判包含" : nested);

        string root = NewFixtureRoot("inputplus-qbar-idxfix");
        try
        {
            BuildIndexFixture(root);

            /* 钉住上一条注释里的前提。这两条看起来"在测测试自己"，守的却是一个
             * 会让整组用例**无声变红**的坑：只要有人把根名改回带随机数字的样子，
             * 下面「取反词剔除对应条目」就会以千分之几的概率假红，
             * 而且红的时候信息量几乎为零（0 条、剔除 0 条）。有这两条在，
             * 下次改夹具的人会在同一屏里看到真正的原因。
             *
             * 第一条只看**文件名**：`C:\Users\64381\...` 那段前缀自带数字，
             * 它是环境给的、不是夹具造的，拿它去判"有没有数字"只会天天红。 */
            Check("索引：夹具根名字不含数字（随机串不能再撞数字型取反词）",
                !Path.GetFileName(root).Any(char.IsDigit), Path.GetFileName(root));
            Check("索引：夹具根路径不含 002（否则下面那条取反词断言会把整棵树剔光）",
                root.IndexOf("002", StringComparison.Ordinal) < 0, root);

            /* 先把入口作废，验"未就绪时查询给空而不是抛异常"。 */
            QbarPinyinIndex.Invalidate();
            Check("索引：未就绪时拼音查询返回空而不抛异常",
                !QbarPinyinIndex.Ready && QbarPinyinIndex.Query("sjg", 5).Count == 0, QbarPinyinIndex.Status);

            int files = QbarIndex.PublishForTest(root);
            Check("索引：夹具树建索引成功", files >= 8, "写入 " + files + " 个文件");
            Check("索引：建完即就绪", QbarIndex.Ready, QbarIndex.Status);
            Check("索引：文档条数非 0", QbarIndex.DocCount > 0, QbarIndex.DocCount.ToString());
            Check("索引：目录条数非 0", QbarIndex.DirCount > 0, QbarIndex.DirCount.ToString());
            Check("索引：索引体积可读", QbarIndex.IndexBytes > 0, QbarIndex.IndexBytes + " 字节");
            Check("索引：状态行可读", QbarIndex.Describe().Length > 0, QbarIndex.Describe());

            /* ---- 夹具索引的临时目录（2026-12-11 补）----
             * `PublishForTest` 每建一次夹具就在 %TEMP% 开一个新目录，而且开完没人删 ——
             * 本机实测攒下 2,484 个、309 MB。清理动作会**删目录树**，所以判据先钉死：
             * 只认自己那个前缀，别人的目录一个都不许碰。 */
            CheckEqual("索引：夹具临时目录认自己建的那些",
                QbarIndex.IsFixtureDir(Path.Combine(Path.GetTempPath(),
                    QbarIndex.FixtureDirPrefix + "0123456789abcdef")), true);
            CheckEqual("索引：前缀相同但只有前缀（没有 guid）不算夹具目录",
                QbarIndex.IsFixtureDir(Path.Combine(Path.GetTempPath(), QbarIndex.FixtureDirPrefix)), false);
            CheckEqual("索引：别的程序的临时目录不算夹具目录",
                QbarIndex.IsFixtureDir(Path.Combine(Path.GetTempPath(), "ip-selftest-0337b630")), false);
            CheckEqual("索引：空路径不算夹具目录", QbarIndex.IsFixtureDir(""), false);
            CheckEqual("索引：null 不算夹具目录", QbarIndex.IsFixtureDir(null), false);
            Check("索引：建过夹具之后账上至少有一个待清目录",
                QbarIndex.FixtureDirCountForTest >= 1, QbarIndex.FixtureDirCountForTest.ToString());

            IndexStats stats = TantivyApi.Stats();
            Check("索引：stats 返回 ok", stats.Ok, stats.Error);
            Check("索引：stats 的 schema 版本对得上", stats.SchemaVersion == QbarIndex.SchemaVersion,
                stats.SchemaVersion.ToString());
            Check("索引：stats 的文件数不少于夹具文件数", stats.Files >= 8, stats.Files.ToString());

            /* ---- 校准的幂等性（F1）----
             * 校准每 6 小时跑一次，它必须**幂等**：连跑两次后条数不变、路径不重复。
             * 早期实现只 AddDocs 不删旧条目，tantivy 是 append-only，同一路径立刻变成
             * 两条文档 —— 用户看到的是"每个文件都出现两遍"，而这一天的索引体积翻倍。 */
            long docsBefore = QbarIndex.DocCount;
            long filesBefore = QbarIndex.FileCount;
            /* ★ R2-05（v1.7.98）：这里原来写死 generation = 0。
             *
             * Calibrate 的判据是 IsRoundStale(token, generation)（QbarIndex.cs:790）=
             * token.IsCancellationRequested || generation != _generation，
             * 所以写死 0 的含义是"只要 _generation 非 0，这趟校准一进门就 break"：
             * changed 恒 0，下面那条"校准确实走了一遍夹具树"必红。
             *
             * 它一直没红，**唯一**的兜底是注册顺序 —— TestQbarIndex（SelfTest.cs:271）
             * 排在 TestQbarIndexLifecycle（:274）前面，而后者里的
             * ClaimWorkerSlotRealForTest() 会自增 _generation。谁把这两个用例调个
             * 顺序、或在前面新加一个自增代数的用例，这条立刻红，而且错误信息只说
             * "第一次 0 条 / 第二次 0 条"，跟"注册顺序"八竿子打不着，极难排查。
             *
             * 改成现读当前代数：Calibrate 走的是"当前这一轮"的判据，语义上本来就该
             * 如此（它不是历史某一轮的收尾）。ResetForTest() 故意不复位 _generation
             * （代数本来就该单调递增），所以这里必须现读，不能缓存成局部变量。 */
            int changed1 = QbarIndex.Calibrate(CancellationToken.None, QbarIndex.CurrentGenerationForTest);
            long docsAfter1 = QbarIndex.DocCount;
            int changed2 = QbarIndex.Calibrate(CancellationToken.None, QbarIndex.CurrentGenerationForTest);
            long docsAfter2 = QbarIndex.DocCount;
            Check("索引：校准确实走了一遍夹具树", changed1 > 0 && changed2 > 0,
                "第一次 " + changed1 + " 条 / 第二次 " + changed2 + " 条");
            Check("索引：连跑两次校准条数不翻倍",
                docsAfter1 == docsBefore && docsAfter2 == docsBefore,
                "校准前 " + docsBefore + " → 第一次 " + docsAfter1 + " → 第二次 " + docsAfter2
                + "（改动 " + changed1 + "/" + changed2 + " · stats " + TantivyApi.Stats().Docs
                + " · 问题 " + QbarIndex.Problem + " · 目录 " + TantivyApi.CurrentDir + "）");
            Check("索引：连跑两次校准文件数不翻倍",
                QbarIndex.FileCount == filesBefore,
                "校准前 " + filesBefore + " → 现在 " + QbarIndex.FileCount);
            IndexStats diagStats = TantivyApi.Stats();
            Check("索引：校准后统计可读", diagStats.Ok && diagStats.Docs == docsBefore,
                "ok=" + diagStats.Ok + " docs=" + diagStats.Docs + " files=" + diagStats.Files
                + " err=" + diagStats.Error + " last=" + TantivyApi.LastError
                + " dir=" + diagStats.Dir + " seg=" + diagStats.Segments);

            var dupSpec = Spec(new List<string> { "filler" });
            IndexSearchResult dupRaw = QbarIndex.Search(QbarTantivyBackend.BuildQuery(dupSpec), 200);
            var seenPaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            int duplicates = 0;
            foreach (IndexHit hit in dupRaw.Hits)
            {
                if (!seenPaths.Add(hit.Path)) duplicates++;
            }
            Check("索引：校准之后同一路径不会出现两条", duplicates == 0,
                "命中 " + dupRaw.Hits.Count + " 条，重复 " + duplicates + " 条");

            /* ---- 中文子串 ---- */
            List<FileSearchHit> report = SearchFixture(Spec(new List<string> { "报告" }));
            Check("索引：中文 2 字子串命中", report.Any(h => h.Path.EndsWith("报告-2026.docx", StringComparison.Ordinal)),
                DescribeHits(report));
            Check("索引：中文子串不误伤无关文件", !report.Any(h => h.Path.EndsWith("说明.txt", StringComparison.Ordinal)),
                DescribeHits(report));

            List<FileSearchHit> design = SearchFixture(Spec(new List<string> { "设计" }));
            Check("索引：中文子串命中目录名", design.Any(h => h.Path.IndexOf("设计稿", StringComparison.Ordinal) >= 0),
                DescribeHits(design));

            List<FileSearchHit> single = SearchFixture(Spec(new List<string> { "报" }));
            Check("索引：中文单字也能命中", single.Any(h => h.Path.EndsWith("报告-2026.docx", StringComparison.Ordinal)),
                DescribeHits(single));

            List<FileSearchHit> miss = SearchFixture(Spec(new List<string> { "没有这个词" }));
            Check("索引：不相干的词返回空", miss.Count == 0, DescribeHits(miss));

            /* ---- 英文 / 大小写 ---- */
            List<FileSearchHit> filler = SearchFixture(Spec(new List<string> { "filler" }));
            Check("索引：英文子串命中", filler.Count >= 3, DescribeHits(filler));
            List<FileSearchHit> upper = SearchFixture(Spec(new List<string> { "FILLER" }));
            Check("索引：英文大小写不敏感", upper.Count == filler.Count, DescribeHits(upper));

            /* ---- 拼音 ---- */
            QbarPinyinIndex.Start();
            List<QbarPinyinHit> sjg = QbarPinyinIndex.Query("sjg", 5);
            Check("索引：拼音首字母 sjg 命中设计稿",
                sjg.Count > 0 && sjg.Any(h => h.Path.IndexOf("设计稿", StringComparison.Ordinal) >= 0),
                sjg.Count == 0 ? "0 条" + QbarPinyinIndex.DebugSummary : sjg[0].Path);
            List<QbarPinyinHit> fullPinyin = QbarPinyinIndex.Query("shejigao", 5);
            Check("索引：拼音全拼 shejigao 命中设计稿",
                fullPinyin.Count > 0 && fullPinyin.Any(h => h.Path.IndexOf("设计稿", StringComparison.Ordinal) >= 0),
                fullPinyin.Count == 0 ? "0 条" : fullPinyin[0].Path);
            List<QbarPinyinHit> bb = QbarPinyinIndex.Query("bg", 5);
            Check("索引：拼音首字母 bg 命中报告", bb.Count > 0, bb.Count + " 条");
            Check("索引：拼音查询单字母直接返回空", QbarPinyinIndex.Query("b", 5).Count == 0, "");
            Check("索引：拼音质量分越高越靠前",
                sjg.Count == 0 || sjg[0].Quality >= 200, sjg.Count == 0 ? "" : sjg[0].Quality.ToString());

            /* ---- 模糊（子序列 + 编辑距离兜底） ---- */
            var fuzzyQuery = new IndexQuery();
            fuzzyQuery.Terms.Add("chrme");
            IndexSearchResult fuzzyResult = QbarIndex.FuzzySearch(fuzzyQuery, 10);
            List<IndexHit> fuzzyRaw = fuzzyResult.Hits;
            int fuzzyScore = 0;
            foreach (IndexHit hit in fuzzyRaw)
            {
                int score = QbarNameScore.Subsequence(Path.GetFileName(hit.Path), "chrme");
                if (score > fuzzyScore) fuzzyScore = score;
            }
            Check("索引：模糊 chrme 能捞到 chrome 的候选",
                fuzzyRaw.Count > 0,
                fuzzyResult.Ok ? fuzzyRaw.Count + " 条" : "查询失败：" + fuzzyResult.Error);
            Check("索引：模糊候选能算出子序列分", fuzzyScore > 0, "分 " + fuzzyScore);
            Check("索引：子序列打分对不匹配返回 0", QbarNameScore.Subsequence("chrome.exe", "zzz") == 0, "");
            Check("索引：子序列打分对匹配给正分", QbarNameScore.Subsequence("chrome.exe", "chrme") > 0, "");

            /* ---- 扩展名 ---- */
            List<FileSearchHit> docxOnly = SearchFixture(Spec(new List<string>(), s => s.Extensions.Add("docx")));
            Check("索引：ext 白名单只回 docx",
                docxOnly.Count > 0 && docxOnly.All(h => h.Path.EndsWith(".docx", StringComparison.OrdinalIgnoreCase)),
                DescribeHits(docxOnly));
            List<FileSearchHit> noTxt = SearchFixture(Spec(new List<string>(), s => s.NegExtensions.Add("txt")));
            Check("索引：否定扩展名不返回 txt",
                noTxt.Count > 0 && noTxt.All(h => !h.Path.EndsWith(".txt", StringComparison.OrdinalIgnoreCase)),
                "命中 " + noTxt.Count + " 条");
            Check("索引：扩展名过滤不会把目录带出来", docxOnly.All(h => !h.IsDir), "");

            /* ---- 目录 vs 文件 ---- */
            List<FileSearchHit> dirsOnly = SearchFixture(Spec(new List<string>(), s => s.FoldersOnly = true));
            Check("索引：folder: 只返回目录", dirsOnly.Count > 0 && dirsOnly.All(h => h.IsDir), DescribeHits(dirsOnly));
            List<FileSearchHit> filesOnly = SearchFixture(Spec(new List<string>(), s => s.FilesOnly = true));
            Check("索引：file: 只返回文件", filesOnly.Count > 0 && filesOnly.All(h => !h.IsDir), DescribeHits(filesOnly));
            Check("索引：空目录也能被 folder: 搜到",
                dirsOnly.Any(h => h.Path.EndsWith("空目录", StringComparison.Ordinal)), DescribeHits(dirsOnly));

            /* ---- 大小 / 日期 ---- */
            List<FileSearchHit> big = SearchFixture(Spec(new List<string>(), s => s.MinSize = 1024L * 1024L));
            Check("索引：size>1mb 滤掉夹具里的小文件", big.Count == 0, "命中 " + big.Count + " 条");
            List<FileSearchHit> small = SearchFixture(Spec(new List<string>(), s => s.MaxSize = 1024L * 1024L));
            Check("索引：size<1mb 保留夹具里的全部文件", small.Count > 0, "命中 " + small.Count + " 条");
            List<FileSearchHit> today = SearchFixture(Spec(new List<string>(),
                s => s.MinDay = QbarSyntaxValues.ToDay(DateTime.Now)));
            Check("索引：date:today 命中刚创建的文件", today.Count > 0, "命中 " + today.Count + " 条");
            List<FileSearchHit> future = SearchFixture(Spec(new List<string>(),
                s => s.MinDay = QbarSyntaxValues.ToDay(DateTime.Now) + 30));
            Check("索引：未来日期区间返回空", future.Count == 0, "命中 " + future.Count + " 条");

            /* ---- path 谓词 ---- */
            List<FileSearchHit> pathPin = SearchFixture(Spec(new List<string>(), s => s.PathPins.Add("批量")));
            Check("索引：path: 片段只回该目录子树",
                pathPin.Count > 0 && pathPin.All(h => h.Path.IndexOf("批量", StringComparison.Ordinal) >= 0),
                DescribeHits(pathPin));
            List<FileSearchHit> negPath = SearchFixture(Spec(new List<string>(), s => s.NegPathPins.Add("批量")));
            Check("索引：-path: 排除该子树",
                negPath.Count > 0 && negPath.All(h => h.Path.IndexOf("批量", StringComparison.Ordinal) < 0),
                "命中 " + negPath.Count + " 条");

            /* ---- 取反词 ---- */
            List<FileSearchHit> negTerm = SearchFixture(Spec(new List<string> { "filler" }, s => s.NegTerms.Add("002")));
            Check("索引：取反词剔除对应条目",
                negTerm.Count > 0 && negTerm.All(h => h.Path.IndexOf("002", StringComparison.Ordinal) < 0),
                DescribeHits(negTerm) + " · " + QbarTantivyBackend.LastDetail + " · 根 " + root);

            /* ---- 短语（当作整体子串） ---- */
            List<FileSearchHit> phrase = SearchFixture(Spec(new List<string> { "报告-2026" }));
            Check("索引：带标点的短语按整体子串匹配",
                phrase.Any(h => h.Path.EndsWith("报告-2026.docx", StringComparison.Ordinal)), DescribeHits(phrase));

            /* ---- glob / 正则 ---- */
            List<FileSearchHit> glob = SearchFixture(Spec(new List<string>(), s => s.Glob = "*.docx"));
            Check("索引：wfn:*.docx 只回 docx", glob.Count > 0 && glob.All(h => h.Path.EndsWith(".docx")),
                DescribeHits(glob));
            List<FileSearchHit> globQ = SearchFixture(Spec(new List<string>(), s => s.Glob = "filler-00?.txt"));
            Check("索引：wfn 的 ? 只匹配一个字符",
                globQ.Count == 3 && globQ.All(h => Path.GetFileName(h.Path).StartsWith("filler-00", StringComparison.Ordinal)),
                "命中 " + globQ.Count + " 条");
            List<FileSearchHit> globQ2 = SearchFixture(Spec(new List<string>(), s => s.Glob = "fill???-001.txt"));
            Check("索引：wfn 的 ? 不能匹配多个字符", globQ2.Count == 0, "命中 " + globQ2.Count + " 条");
            List<FileSearchHit> regex = SearchFixture(Spec(new List<string>(), s => s.RegexText = "^报告.*\\.docx$"));
            Check("索引：锚定正则由本地复核收紧",
                regex.Count > 0 && regex.All(h => h.Path.EndsWith("报告-2026.docx", StringComparison.Ordinal)),
                DescribeHits(regex));
            List<FileSearchHit> regexMixed = SearchFixture(Spec(new List<string> { "filler" },
                s => s.RegexText = "^filler-00[12]\\.txt$"));
            Check("索引：正则可以和普通词共存（不再有全局正则开关）",
                regexMixed.Count == 2, "命中 " + regexMixed.Count + " 条");

            /* 自动机编不出来（`\b`）→ 多个字面量片段 AND 预筛 → 再按真正则复核。
             * 这条路径以前只留"最长的一段"（.docx），候选窗口会被无关的 docx 填满；
             * 现在 rep 与 .docx 两段都要有，窗口才对得上。 */
            List<FileSearchHit> regexFragments = SearchFixture(Spec(new List<string>(),
                s => s.RegexText = @"^rep\b-?\d+\.docx$"));
            Check("索引：自动机编不出来的正则靠多片段预筛仍能命中",
                regexFragments.Count == 1
                && regexFragments[0].Path.EndsWith("rep-2026.docx", StringComparison.Ordinal),
                DescribeHits(regexFragments));

            /* ---- 组合谓词 ---- */
            List<FileSearchHit> combo = SearchFixture(Spec(new List<string> { "filler" },
                s => { s.Extensions.Add("txt"); s.MaxSize = 1024L * 1024L; }));
            Check("索引：词 + ext + size 同时生效",
                combo.Count >= 3 && combo.All(h => h.Path.EndsWith(".txt")), DescribeHits(combo));

            /* ---- 排序 ---- */
            List<FileSearchHit> bySize = SearchFixture(Spec(new List<string> { "filler" }));
            Check("索引：命中项带大小", bySize.All(h => h.SizeKb >= 0), "");

            /* ---- 引擎接线 ---- */
            var context = new QbarQueryContext();
            context.Rules.Add(new QbarPriorityRule
            {
                Id = "test.dni",
                FolderPath = Path.Combine(root, "批量"),
                Level = "dontindex",
                Enabled = true,
            });

            QbarSearchOutcome doNotIndex = QbarSearchEngine.Run(context, "filler", 30);
            var openBook = new QbarQueryContext();
            QbarSearchOutcome unfiltered = QbarSearchEngine.Run(openBook, "filler", 30);
            string offender = "";
            foreach (QbarSearchHit probe in doNotIndex.Hits)
            {
                if (probe.Path.IndexOf("批量", StringComparison.Ordinal) < 0) continue;
                offender = probe.Path;
                break;
            }
            Check("引擎：DoNotIndex 目录的结果被彻底剔除",
                unfiltered.Hits.Count > 0 && doNotIndex.Hits.Count == 0 && offender.Length == 0,
                "原始 " + unfiltered.Hits.Count + " 条 → 剔除后 " + doNotIndex.Hits.Count +
                " 条，隐藏 " + doNotIndex.HiddenDoNotIndex + " 条");
            Check("引擎：剔除数量写进诊断", doNotIndex.HiddenDoNotIndex > 0,
                "DoNotIndex=" + doNotIndex.HiddenDoNotIndex);
            Check("引擎：后端标记是 tantivy", unfiltered.Backend == "tantivy", unfiltered.BackendText);

            var clear = new QbarQueryContext();
            QbarSearchOutcome precise = QbarSearchEngine.Run(clear, "filler-001", 10);
            Check("引擎：命中区间返回给 UI 用于高亮",
                precise.Hits.Count > 0 && precise.Hits[0].Highlights.Count > 0,
                precise.Hits.Count == 0 ? "没有命中" : precise.Hits[0].Name + " / " + precise.Hits[0].Highlights.Count);
            Check("引擎：分面口径与来源一致（文案跟着 FacetsAreGlobal 走）",
                precise.Facets.Count == 8
                && precise.FacetSummary().StartsWith(precise.FacetsAreGlobal ? "全部：" : "本页：", StringComparison.Ordinal),
                precise.FacetSummary() + " · global=" + precise.FacetsAreGlobal);

            /* F9：分面必须覆盖**全部命中**，而不是页面上的那几条。
             * limit=2 时页面只有 2 条，而夹具里能命中 "filler" 的条目远多于 2。 */
            QbarSearchOutcome facetScope = QbarSearchEngine.Run(new QbarQueryContext(), "filler", 1);
            int facetTotal = 0;
            foreach ((string label, int count) in facetScope.Facets)
            {
                if (label == "近7天") continue;   // 这一桶是"全部命中"的子集，不能加进总数
                facetTotal += count;
            }
            /* limit=2 时页面只有 2 条（拼音/模糊增强可能再补几条），而分面覆盖的是
             * **全部命中** —— 所以分面合计必须大于页面条数。 */
            Check("引擎：分面覆盖全部命中而不是本页",
                facetScope.FacetsAreGlobal && facetTotal > 1 && facetScope.Facets.Count == 8,
                "请求 1 条 / 页面 " + facetScope.Hits.Count + " 条 / 分面合计 " + facetTotal
                + " 条 · " + facetScope.FacetSummary());

            var folderRule = new QbarQueryContext();
            folderRule.Rules.Add(new QbarPriorityRule
            {
                Id = "test.high",
                FolderPath = Path.Combine(root, "批量", "00"),
                Level = "high",
                Enabled = true,
            });
            QbarSearchOutcome high = QbarSearchEngine.Run(folderRule, "filler", 30);
            Check("引擎：High 规则把目录前置",
                high.Hits.Count > 0 && high.Hits[0].Path.IndexOf(Path.Combine("批量", "00"), StringComparison.Ordinal) >= 0,
                high.Hits.Count == 0 ? "0 条" : high.Hits[0].Path);

            /* ---- 索引损坏自愈（F2）----
             * 场景：段文件被杀软删掉。`ipidx_open` 必须失败（这是前提，不是巧合），
             * 然后自愈路径要能把这个目录清空重建，而不是把程序永久钉在"索引打开失败"。
             *
             * 注意：这一步会**真的删掉一个段文件**，所以放在所有查询用例之后、
             * 并且在它之后重新发布一次夹具索引（后面还要继续查）。 */
            string damagedDir = TantivyApi.CurrentDir;
            string? victim = null;
            if (damagedDir.Length > 0 && Directory.Exists(damagedDir))
            {
                foreach (string pattern in new[] { "*.term", "*.store", "*.idx" })
                {
                    string[] found = Directory.GetFiles(damagedDir, pattern);
                    if (found.Length > 0) { victim = found[0]; break; }
                }
            }
            Check("索引：找得到可以删的段文件（自愈用例的前提）", victim != null,
                victim ?? ("目录里没有 *.term/*.store/*.idx：" + damagedDir));
            if (victim != null)
            {
                TantivyApi.Close();
                File.Delete(victim);
                int broken = TantivyApi.OpenEx(damagedDir);
                Check("索引：段文件缺一个之后打开会失败", broken != 0,
                    "返回码 " + broken + " / " + TantivyApi.LastError);

                TantivyApi.Close();
                int healedRc = QbarIndex.OpenIndexWithRecovery(damagedDir, out bool healed);
                Check("索引：损坏的索引目录能被自愈路径重建", healedRc == 0 && healed,
                    "返回码 " + healedRc + " / 自愈 " + healed + " / " + TantivyApi.LastError);
                Check("索引：自愈留痕写进了状态说明", QbarIndex.RecoveryNote.Contains("索引损坏"),
                    QbarIndex.RecoveryNote);

                /* 重建之后的目录里应该是空的（清空过），再写一条就能验证"能写" ——
                 * 只断言"打开成功"不够：一个能打开但写不进去的索引等于没有索引。
                 * 这里走**生产写入口**（UpsertForTest）而不是裸 AddDocs+Commit：
                 * 它带着"commit 失败就把这一批重新 add 一次"的重试，而火绒正好会在
                 * 刚清空重建的目录上瞬时捏住 .store（本机已知环境行为）。 */
                int wrote = QbarIndex.UpsertForTest(new[] { Path.Combine(root, "文档", "报告-2026.docx") });
                IndexStats healedStats = TantivyApi.Stats();
                Check("索引：自愈后的目录能重新写入并提交", wrote > 0 && healedStats.Docs > 0,
                    "写入 " + wrote + " / DocCount " + healedStats.Docs + " / " + QbarIndex.Problem);
                QbarIndex.ResetForTest();
                /* 自愈用例把夹具索引目录整个清空过，后面的用例还得在真实索引上跑 ——
                 * 重新发布一次（这也是"自愈之后能继续工作"的一部分）。 */
                int republished = QbarIndex.PublishForTest(root);
                Check("索引：自愈用例之后夹具索引已重新发布", republished >= 8, "写入 " + republished + " 个文件");
            }

            /* ---- 写入路径的竞态与批内重复（F3）----
             * 三条断言都打在**唯一写入口**上：批内同路径只留一条、同批增删以删为准、
             * 两个线程各写 200 条不重叠路径时条数恰好 +400（±0）。
             * 这三件事以前都没有用例，而它们正是"索引里出现幽灵条目"的全部来源。 */
            string liveDir = Path.Combine(root, "并发");
            Directory.CreateDirectory(liveDir);
            string dupPath = Path.Combine(liveDir, "dup.txt");
            File.WriteAllText(dupPath, "dup", Encoding.UTF8);
            long docsBeforeDup = QbarIndex.DocCount;
            QbarIndex.Upsert(new[] { dupPath, dupPath, dupPath });
            long docsAfterDup = QbarIndex.DocCount;
            Check("索引：同一批重复路径只留一条", docsAfterDup == docsBeforeDup + 1,
                docsBeforeDup + " → " + docsAfterDup + "（同一路径写了 3 次）");
            IndexSearchResult dupOnce = QbarIndex.Search(QbarTantivyBackend.BuildQuery(
                Spec(new List<string> { "dup" })), 20);
            int dupHits = dupOnce.Hits.Count(h => string.Equals(h.Path, dupPath, StringComparison.OrdinalIgnoreCase));
            Check("索引：同一批重复路径查出来只有一条", dupHits == 1, "命中 " + dupHits + " 条");

            /* ---- ★ 1.9.4：删除失败 ⇒ 绝不写重 ----
             *
             * 这一组钉的是 1.9.3 交付说明里被写成"残留风险、未改行为"的那一条，用户原话
             * "那这个问题为什么不修呢？一起修啊！"。原文：`ReplayOps` 与
             * `ApplyAndCommitLocked` 对"删除失败"只 `WarnOnce` 一句就照 add ——
             * append-only 的索引里同一路径**两条**，而账上全绿（`--index-status`
             * 看不出来、`Done` 照样 true、搜索里两条一模一样的条目）。
             *
             * 六条断言，覆盖两个方向（不写重 / 能补上）与两本账（可能残留 / 丢条）：
             *   ① 删除失败时这一批不写 —— 条数一动不动；
             *   ② 这不算丢条（方向是"多"不是"少"）；
             *   ③ 删除恢复后下一次写入补上，且**只有一条**；
             *   ④ 纯删除失败时条目还在（这就是"幽灵"的样子）；
             *   ⑤ 它进了"可能残留"那本账、不进丢条；
             *   ⑥ 下一次写入前补删掉（自己好），条目消失。
             *
             * 没有这一步的话，"删除失败"在健康机器上一次都不发生 —— 只能等杀软偶然
             * 捏一下，30 轮碰不到一次，等于没测。注入让每次自检都真的走一遍这条路。 */
            string guardDir = Path.Combine(root, "删除失败");
            Directory.CreateDirectory(guardDir);
            string guardPath = Path.Combine(guardDir, "guard-probe.txt");
            File.WriteAllText(guardPath, "guard", Encoding.UTF8);
            long guardBefore = QbarIndex.DocCount;
            QbarIndex.SetDeleteFaultForTest(2);                 // 原调用 + 立即重试，两次都失败
            int guardWritten = QbarIndex.UpsertForTest(new[] { guardPath });
            long guardAfter = QbarIndex.DocCount;
            QbarIndex.SetDeleteFaultForTest(0);
            Check("索引：删除失败时这一批不写（宁可少一条，不写重）",
                guardWritten == 0 && guardAfter == guardBefore,
                guardBefore + " → " + guardAfter + "（写入 " + guardWritten + " 条 · 问题 "
                + QbarIndex.Problem + "）");
            Check("索引：删除失败不记丢条（这是「多」不是「少」）",
                QbarIndex.DroppedDocs == 0,
                "丢条 " + QbarIndex.DroppedDocs + " · 可能残留 " + QbarIndex.StaleLeftDocs);

            int guardRetry = QbarIndex.UpsertForTest(new[] { guardPath });
            IndexSearchResult guardHits = QbarIndex.Search(QbarTantivyBackend.BuildQuery(
                Spec(new List<string> { "guard-probe" })), 20);
            int guardCount = guardHits.Hits.Count(h => string.Equals(h.Path, guardPath, StringComparison.OrdinalIgnoreCase));
            Check("索引：删除恢复后下一次写入补上，且同一路径只有一条",
                guardRetry == 1 && guardCount == 1,
                "写入 " + guardRetry + " 条 · 命中 " + guardCount + " 条 · 条数 "
                + guardBefore + " → " + QbarIndex.DocCount);

            /* 纯删除失败：条目删不掉 → 它还在索引里（用户看到"删掉的文件还能搜到"），
             * 但账上不能记成丢条 —— 它记进"可能残留"，而且下一次写入前会自己好。 */
            long staleBefore = QbarIndex.StaleLeftDocs;
            QbarIndex.SetDeleteFaultForTest(2);
            int guardDeleted = QbarIndex.DeleteForTest(new[] { guardPath });
            QbarIndex.SetDeleteFaultForTest(0);
            IndexSearchResult ghostProbe = QbarIndex.Search(QbarTantivyBackend.BuildQuery(
                Spec(new List<string> { "guard-probe" })), 20);
            int ghostCount = ghostProbe.Hits.Count(h => string.Equals(h.Path, guardPath, StringComparison.OrdinalIgnoreCase));
            Check("索引：删除失败时那一条还在（幽灵条目就是这样来的）",
                guardDeleted == 0 && ghostCount == 1, "删除返回 " + guardDeleted + " · 命中 " + ghostCount + " 条");
            Check("索引：删除失败记进「可能残留」而不是丢条",
                QbarIndex.StaleLeftDocs == staleBefore + 1 && QbarIndex.DroppedDocs == 0,
                "可能残留 " + staleBefore + " → " + QbarIndex.StaleLeftDocs
                + " · 丢条 " + QbarIndex.DroppedDocs);

            /* 任意一次写入都会先补删一次（见 DrainRetryDeletes）—— 这就是"自己好"的那一半。 */
            QbarIndex.UpsertForTest(new[] { Path.Combine(root, "文档", "说明.txt") });
            IndexSearchResult ghostGone = QbarIndex.Search(QbarTantivyBackend.BuildQuery(
                Spec(new List<string> { "guard-probe" })), 20);
            int ghostLeft = ghostGone.Hits.Count(h => string.Equals(h.Path, guardPath, StringComparison.OrdinalIgnoreCase));
            Check("索引：下一次写入前补删掉幽灵条目（可能残留归零、条目消失）",
                QbarIndex.StaleLeftDocs == staleBefore && ghostLeft == 0,
                "可能残留 " + QbarIndex.StaleLeftDocs + " · 仍命中 " + ghostLeft + " 条");

            /* ---- 重放一侧：直喂清单给 `ReplayOps`（自愈那一步真正调用的就是它）----
             * 为什么不用"真造一次 commit 失败"来触发：那要靠 icacls 卡住 .store，
             * 时好时坏、还会被杀软顺手救活。清单是重放的全部输入，直接喂给它，
             * 断言打的仍然是生产代码本身。 */
            string[] replayPaths =
            {
                Path.Combine(root, "文档", "报告-2026.docx"),
                Path.Combine(root, "文档", "说明.txt"),
            };
            long replayBefore = QbarIndex.DocCount;
            /* 4 次 = 清单里那条 delete op 自己连试 2 次 + add 前的删除连试 2 次 ——
             * 两个位置各试两遍是生产行为（TryDeletePaths 的 attempts 默认值）。 */
            QbarIndex.SetDeleteFaultForTest(4);
            bool replayOk = QbarIndex.ReplayForTest(replayPaths, replayPaths,
                out int replayPlanned, out int replayAccepted, out string replayStop);
            QbarIndex.SetDeleteFaultForTest(0);
            Check("重放：add 前删除失败就不写（同一路径两条的唯一入口被堵上）",
                !replayOk && replayPlanned == 0 && replayStop.Length > 0
                && QbarIndex.DocCount == replayBefore,
                "清单 " + replayPaths.Length + " 条 · 计划 " + replayPlanned + " · 接收 " + replayAccepted
                + " · 条数 " + replayBefore + " → " + QbarIndex.DocCount + " · 停因 " + replayStop);
            Check("重放：清单里还要 add 回来的路径不进重试队列（否则那个文件会彻底消失）",
                QbarIndex.StaleLeftDocs == 0, "可能残留 " + QbarIndex.StaleLeftDocs);

            bool replayOk2 = QbarIndex.ReplayForTest(replayPaths, replayPaths,
                out int replayPlanned2, out int replayAccepted2, out string replayStop2);
            Check("重放：删除正常时幂等（条数不变、不写重）",
                replayOk2 && replayPlanned2 == replayPaths.Length && QbarIndex.DocCount == replayBefore,
                "计划 " + replayPlanned2 + " · 接收 " + replayAccepted2 + " · 条数 "
                + replayBefore + " → " + QbarIndex.DocCount + " · " + replayStop2);

            string ghostPath = Path.Combine(liveDir, "ghost.txt");
            File.WriteAllText(ghostPath, "ghost", Encoding.UTF8);
            /* 同一批里既增又删：以删为准。这正是改名与"删了又立刻建同名文件"交错时的样子。 */
            var conflicted = new WatcherBatch();
            conflicted.Upserted.Add(ghostPath);
            conflicted.Deleted.Add(ghostPath);
            QbarIndex.OnWatcherBatchForTest(conflicted);
            IndexSearchResult ghostHits = QbarIndex.Search(QbarTantivyBackend.BuildQuery(
                Spec(new List<string> { "ghost" })), 20);
            Check("索引：同名既增又删以删为准",
                !ghostHits.Hits.Any(h => string.Equals(h.Path, ghostPath, StringComparison.OrdinalIgnoreCase)),
                "命中 " + ghostHits.Hits.Count + " 条");

            /* ---- F02：批次的**代次闸**（v1.9.48）----
             *
             * 现场：`onDirty` 早就捕获了本轮自己的 token/generation（G-04），而 `onBatch` 是
             * 裸方法组传进 watcher 的 —— 上一轮残余的批次会被写进新一轮（或已清空）的索引，
             * 同一文件于是能搜出两条。这里直接打生产入口 `OnWatcherBatch`：
             * 过期代次 / 已取消令牌的批次必须一条都不落库，当前轮的照常落（对照组）。 */
            string stalePath = Path.Combine(liveDir, "zombie-stalegate.txt");
            File.WriteAllText(stalePath, "stale", Encoding.UTF8);
            var staleBatch = new WatcherBatch();
            staleBatch.Upserted.Add(stalePath);

            bool HasStale()
            {
                IndexSearchResult r = QbarIndex.Search(QbarTantivyBackend.BuildQuery(
                    Spec(new List<string> { "zombie" })), 20);
                return r.Hits.Any(h => string.Equals(h.Path, stalePath, StringComparison.OrdinalIgnoreCase));
            }

            int gateGeneration = QbarIndex.CurrentGenerationForTest;
            QbarIndex.OnWatcherBatchForTest(staleBatch, CancellationToken.None, gateGeneration - 1);
            Check("F02 代次闸：上一轮的过期批次不落进索引（同一个文件不会搜出两条）", !HasStale());

            using (var gateCts = new CancellationTokenSource())
            {
                gateCts.Cancel();
                QbarIndex.OnWatcherBatchForTest(staleBatch, gateCts.Token, gateGeneration);
                Check("F02 代次闸：令牌已取消的批次不落进索引", !HasStale());
            }

            QbarIndex.OnWatcherBatchForTest(staleBatch);       // 无参重载 = 当前轮 → 必须放行
            Check("F02 代次闸：当前轮的批次照常落库（对照组，闸不能把正常路也挡住）", HasStale());

            string parallelDir = Path.Combine(liveDir, "并发200");
            Directory.CreateDirectory(parallelDir);
            long docsBeforeParallel = QbarIndex.DocCount;
            int writtenA = -1, writtenB = -1;
            var writerA = new Thread(() => { writtenA = QbarIndex.UpsertForTest(BuildFanout(parallelDir, "a")); });
            var writerB = new Thread(() => { writtenB = QbarIndex.UpsertForTest(BuildFanout(parallelDir, "b")); });
            writerA.IsBackground = true;
            writerB.IsBackground = true;
            writerA.Start();
            writerB.Start();
            writerA.Join(30000);
            writerB.Join(30000);
            long docsAfterParallel = QbarIndex.DocCount;
            Check("索引：并发写入后条目数正确", docsAfterParallel == docsBeforeParallel + 400,
                docsBeforeParallel + " → " + docsAfterParallel + "（期望 +400，两批各写 " +
                writtenA + "/" + writtenB + " 条 · 问题 " + QbarIndex.Problem + "）");
            /* ★ QA 第四轮（2026-12-12）：**把数字留在报告里**。
             * 这条断言以前只在失败时打明细，于是"全绿"的报告里看不到 `20 → 420` ——
             * 而"这条用例到底是 +400 还是 +201"正是 QA 唯一能用的判据
             * （r8 现场那次是 `20 → 221`，缺口 199 条没有任何一本账记得）。
             * 自愈链路一动，这一行就是前后对比的全部证据。 */
            Log.AppendLine($"[观测] 并发写入：{docsBeforeParallel} → {docsAfterParallel}"
                           + $"（期望 +400，写回 {writtenA}/{writtenB} 条 · 丢条 {QbarIndex.DroppedDocs:N0}"
                           + $" · 问题 {(QbarIndex.Problem.Length == 0 ? "无" : QbarIndex.Problem)}"
                           + (QbarIndex.HealNote.Length == 0 ? " · 本轮没走自愈" : " · " + QbarIndex.HealNote)
                           + "）");

            /* ---- 停机期间的增删：目录快照 diff（F6）---- */
            string newDir = Path.Combine(root, "快照新增");
            Directory.CreateDirectory(newDir);
            string newFile = Path.Combine(newDir, "snapshot-probe.txt");
            File.WriteAllText(newFile, "probe", Encoding.UTF8);
            int stampChanged = QbarIndex.CalibrateFromStamps(CancellationToken.None);
            IndexSearchResult probeHits = QbarIndex.Search(QbarTantivyBackend.BuildQuery(
                Spec(new List<string> { "snapshot-probe" })), 20);
            Check("索引：启动快照能发现新增目录",
                stampChanged > 0
                && probeHits.Hits.Any(h => string.Equals(h.Path, newFile, StringComparison.OrdinalIgnoreCase)),
                "补入 " + stampChanged + " 条 · 命中 " + probeHits.Hits.Count + " 条 · 快照 " + QbarIndex.StampStatus);

            /* 快照里写一条磁盘上并不存在的**子目录**：v1.7.75 起不再整根重扫。
             *
             * 旧行为是"根下面任何一个目录不在 → 整根重扫"。17 万个目录的快照里
             * 临时目录/卸载的虚拟盘随时会少几个，于是**每次启动**都判定 C:\ 与 D:\
             * 整根重扫（全盘两遍、40 秒、峰值 537MB）。现在只有根本身不存在才算。
             * 这里要钉住新合同：不抛、不把索引打成未就绪、不安排重扫。 */
            QbarIndex.WaitRescansForTest(10000);
            string ghostDir = Path.Combine(root, "快照里有过、磁盘上没了");
            QbarIndex.InjectStampForTest(ghostDir);
            int ghostChanged = QbarIndex.CalibrateFromStamps(CancellationToken.None);
            Check("索引：快照缺失**子目录**不再触发整根重扫",
                ghostChanged == 0 && QbarIndex.Ready && !QbarIndex.Building,
                "处理 " + ghostChanged + " 项 · 就绪 " + QbarIndex.Ready + " · " + QbarIndex.Status);
            /* 后台重扫队列应当是空的（这条用例不再制造整根重扫）。 */
            Check("索引：后台重扫队列为空", QbarIndex.WaitRescansForTest(20000), "仍在重扫");

            /* ---- 二进制写入协议的写后读回（F8，最关键的一条）----
             * 只比条数等于没验：字段错位（比如 size 读到 day 上）条数照样对。
             * 这里造 40 个**真实文件**（大小从 0 到 40×37，含 0/1/1023 这几个 KB 边界），
             * 写进去之后逐条按名字查回来，比对 path / isdir / size / day 全等。 */
            string binDir = Path.Combine(root, "二进制");
            Directory.CreateDirectory(binDir);
            var binFiles = new List<string>(40);
            var binSizes = new List<long>(40);
            var binDays = new List<int>(40);
            for (int i = 0; i < 40; i++)
            {
                string p = Path.Combine(binDir, "bin-probe-" + i.ToString("000") + ".bin");
                int size = i == 0 ? 0 : i == 1 ? 1 : i == 2 ? 1023 : i * 37;
                File.WriteAllBytes(p, new byte[size]);
                DateTime stamp = new DateTime(2024, 1, 1).AddDays(i * 11);
                File.SetLastWriteTimeUtc(p, stamp);
                binFiles.Add(p);
                binSizes.Add(size);
                binDays.Add(QbarSyntaxValues.ToDay(stamp));
            }
            long binDocsBefore = QbarIndex.DocCount;
            int binWritten = QbarIndex.UpsertForTest(binFiles);
            long binDocsAfter = QbarIndex.DocCount;
            Check("索引：二进制入口写入 40 条", binWritten == 40, binWritten.ToString());
            Check("索引：二进制写入后文档数恰好 +40", binDocsAfter - binDocsBefore == 40,
                binDocsBefore + " → " + binDocsAfter + "（期望 +40，写入 " + binWritten
                + " · 问题 " + QbarIndex.Problem + " · last " + TantivyApi.LastError + "）");

            int mismatched = 0;
            string firstMismatch = "";
            for (int i = 0; i < binFiles.Count; i++)
            {
                string leaf = Path.GetFileNameWithoutExtension(binFiles[i]);
                /* 窗口给足 400 条：40 个 probe 名字高度相似（共同前缀 bin-probe-），
                 * 按 BM25 取前 5 条时目标可能不在里面 —— 那是"窗口太小"，不是"字段写错"。
                 * 断言仍然逐条比对四个字段，不退让。 */
                IndexSearchResult one = QbarIndex.Search(QbarTantivyBackend.BuildQuery(
                    Spec(new List<string> { leaf })), 400);
                IndexHit? match = null;
                foreach (IndexHit hit in one.Hits)
                {
                    if (string.Equals(hit.Path, binFiles[i], StringComparison.OrdinalIgnoreCase)) { match = hit; break; }
                }
                bool ok = match != null
                          && match.IsDir == 0
                          && match.Size == binSizes[i]
                          && match.Day == binDays[i];
                if (ok) continue;
                mismatched++;
                if (firstMismatch.Length == 0)
                {
                    firstMismatch = leaf + "：期望 s=" + binSizes[i] + " t=" + binDays[i]
                                    + "，实际 " + (match == null
                                        ? "没查回来"
                                        : "s=" + match.Size + " t=" + match.Day + " d=" + match.IsDir);
                }
            }
            Check("索引：二进制写入的字段逐条读回全等（path/isdir/size/day）",
                mismatched == 0, mismatched == 0 ? "40/40 全等" : (mismatched + " 条不符：" + firstMismatch));

            /* 目录也要走一遍二进制入口：isdir 位错位的话，上面那条永远抓不到。 */
            string binSubDir = Path.Combine(binDir, "bin-probe-dir");
            Directory.CreateDirectory(binSubDir);
            QbarIndex.UpsertForTest(new[] { binSubDir });
            IndexSearchResult dirBack = QbarIndex.Search(QbarTantivyBackend.BuildQuery(
                Spec(new List<string> { "bin-probe-dir" })), 400);
            Check("索引：二进制写入的目录 isdir 位读回为真",
                dirBack.Hits.Any(h => h.IsDir == 1
                    && string.Equals(h.Path, binSubDir, StringComparison.OrdinalIgnoreCase)),
                dirBack.Hits.Count + " 条");

            /* ---- 索引没就绪时的行为 ---- */
            QbarIndex.ResetForTest();
            Check("索引：重置之后不再是就绪态", !QbarIndex.Ready, QbarIndex.Status);
            QbarSearchOutcome off = QbarSearchEngine.Run(new QbarQueryContext(), "filler", 10);
            Check("索引：没就绪时引擎标记为 off（不静默换源）", off.Backend == "off", off.BackendText);
            Check("索引：没就绪时给出可读提示", off.BackendDetail.Length > 0, off.BackendDetail);
            Check("索引：没就绪时结果为空", off.Hits.Count == 0, off.Hits.Count.ToString());
            Check("索引：没就绪时说明可读", off.BackendText.Contains("不可用"), off.BackendText);
        }
        finally
        {
            try { QbarIndex.ResetForTest(); } catch (Exception ex) { CoreLog.Swallow(ex, "清理索引自检"); }
            try { Directory.Delete(root, true); } catch (Exception ex) { CoreLog.Swallow(ex, "清理索引夹具"); }
        }
    }

    /// <summary>
    /// 查询构造 / 谓词翻译的自检：只验"spec 变成索引查询"这一层，不碰索引。
    /// </summary>
    private static void TestQbarIndexQuery()
    {
        var spec = new QbarSearchSpec();
        spec.Terms.Add("报表");
        spec.Extensions.Add("docx");
        spec.NegTerms.Add("tmp");
        spec.PathPins.Add("Documents");
        spec.MinSize = 1024;

        IndexQuery query = QbarTantivyBackend.BuildQuery(spec);
        Check("查询构造：词被搬进索引查询", query.Terms.Count == 1 && query.Terms[0] == "报表", "");
        Check("查询构造：扩展名被搬进索引查询", query.Ext.Count == 1, "");
        Check("查询构造：取反词被搬进索引查询", query.Neg.Count == 1, "");
        Check("查询构造：路径钉被搬进索引查询", query.Path.Count == 1, "");
        Check("查询构造：大小下界被搬进索引查询", query.MinSize == 1024, query.MinSize.ToString());
        Check("查询构造：带 size 时只搜文件（目录没有大小）", query.Files && !query.Dirs, "");

        var dirs = new QbarSearchSpec { FoldersOnly = true };
        IndexQuery dirQuery = QbarTantivyBackend.BuildQuery(dirs);
        Check("查询构造：folder: 只搜目录", dirQuery.Dirs && !dirQuery.Files, "");

        var glob = new QbarSearchSpec { Glob = "*.pdf" };
        Check("查询构造：wfn 原样带给索引", QbarTantivyBackend.BuildQuery(glob).Glob == "*.pdf", "");

        var regex = new QbarSearchSpec { RegexText = "^rep.*\\.docx$" };
        Check("查询构造：正则原样带给索引", QbarTantivyBackend.BuildQuery(regex).Regex.Length > 0, "");

        Check("查询构造：描述串可读",
            QbarTantivyBackend.Describe(query).Contains("terms="), QbarTantivyBackend.Describe(query));

        /* spec 里没有任何谓词时，描述串要写"空查询"而不是空串。 */
        Check("查询构造：空查询有可读描述",
            QbarTantivyBackend.Describe(new IndexQuery()) == "(空查询)",
            QbarTantivyBackend.Describe(new IndexQuery()));

        /* ---- 谓词复核（不依赖索引） ---- */
        var filterSpec = new QbarSearchSpec();
        filterSpec.Extensions.Add("docx");
        Check("复核：doc: 接受 docx",
            QbarSpecFilter.AcceptPath(filterSpec, @"C:\a\报表.docx", false, 10, 100, out _), "");
        Check("复核：doc: 拒绝 tmp",
            !QbarSpecFilter.AcceptPath(filterSpec, @"C:\a\报表.tmp", false, 10, 100, out _), "");
        Check("复核：doc: 拒绝目录",
            !QbarSpecFilter.AcceptPath(filterSpec, @"C:\a\报表", true, 0, 100, out _), "");

        var negSpec = new QbarSearchSpec();
        negSpec.NegExtensions.Add("tmp");
        Check("复核：-ext:tmp 剔掉 tmp",
            !QbarSpecFilter.AcceptPath(negSpec, @"C:\a\x.tmp", false, 10, 100, out _), "");
        Check("复核：-ext:tmp 保留 txt",
            QbarSpecFilter.AcceptPath(negSpec, @"C:\a\x.txt", false, 10, 100, out _), "");

        var globSpec = new QbarSearchSpec { Glob = "*.pdf" };
        Check("复核：wfn:*.pdf 只收 pdf",
            QbarSpecFilter.AcceptPath(globSpec, @"C:\a\x.pdf", false, 10, 100, out _), "");
        Check("复核：wfn:*.pdf 拒 docx",
            !QbarSpecFilter.AcceptPath(globSpec, @"C:\a\x.docx", false, 10, 100, out _), "");

        var sizeSpec = new QbarSearchSpec { MinSize = 1024L * 1024L };
        Check("复核：size 下界命中",
            QbarSpecFilter.AcceptPath(sizeSpec, @"C:\a\big.bin", false, 2048, 100, out _), "");
        Check("复核：size 下界外剔除",
            !QbarSpecFilter.AcceptPath(sizeSpec, @"C:\a\small.bin", false, 1, 100, out _), "");

        /* ---- 大小按字节而不是 KB（F4）----
         * 500 字节的文件在 KB 口径里是 0，早期实现会让它**不满足** `size:>0`。 */
        var positiveSize = new QbarSearchSpec { MinSize = 1 };
        Check("复核：500 字节的文件满足 size:>0",
            QbarSpecFilter.AcceptPath(positiveSize, @"C:\a\half-kb.txt", false, 0,
                QbarSyntaxValues.ToDay(DateTime.Now), out _, sizeBytes: 500), "KB 口径是 0，字节口径是 500");
        Check("复核：0 字节的文件不满足 size:>0",
            !QbarSpecFilter.AcceptPath(positiveSize, @"C:\a\empty.txt", false, 0,
                QbarSyntaxValues.ToDay(DateTime.Now), out _, sizeBytes: 0), "字节口径 0");

        Check("复核：glob 通配 * 跨越任意字符", QbarSpecFilter.GlobMatch("report.docx", "rep*ocx"), "");
        Check("复核：glob 通配 ? 只匹配一个字符", QbarSpecFilter.GlobMatch("a1c", "a?c"), "");
        Check("复核：glob 不匹配时返回 false", !QbarSpecFilter.GlobMatch("abc", "abd"), "");
    }

    /// <summary>
    /// 云占位文件（OneDrive「仅在线」/「释放空间」）不许被正文索引读取。
    ///
    /// 用户 2026-11-26 报的现象："InputPlus 从 OneDrive 里面下文件"。
    /// 根因就是正文索引把每个白名单文件都读一遍 —— 读一个占位符 = 让 OneDrive
    /// 把整个文件下载回来。这条用例把两道闸都钉住：
    ///   · 扫描阶段（EnumerateFiles）不把它当候选；
    ///   · 抽取阶段（TryMakeDoc）即使被路径硬塞进来也直接以 reason=cloud 退出。
    /// </summary>
    private static void TestCloudPlaceholderSkip()
    {
        Check("云占位：RecallOnDataAccess 位算占位",
            Core.Windows.CloudPlaceholder.IsPlaceholder(
                (System.IO.FileAttributes)Core.Windows.CloudPlaceholder.RecallOnDataAccessFlag), "");
        Check("云占位：Offline 位算占位",
            Core.Windows.CloudPlaceholder.IsPlaceholder(System.IO.FileAttributes.Offline), "");
        Check("云占位：普通文件不算占位",
            !Core.Windows.CloudPlaceholder.IsPlaceholder(System.IO.FileAttributes.Normal)
            && !Core.Windows.CloudPlaceholder.IsPlaceholder(System.IO.FileAttributes.Archive), "");

        string dir = Path.Combine(Path.GetTempPath(), "ip-cloud-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        string local = Path.Combine(dir, "local.txt");
        string cloud = Path.Combine(dir, "cloud.txt");
        try
        {
            File.WriteAllText(local, "hello");
            File.WriteAllText(cloud, "hello");
            File.SetAttributes(cloud, FileAttributes.Offline);

            Check("云占位：本地文件不算占位", !Core.Windows.CloudPlaceholder.IsPlaceholder(local), "");
            Check("云占位：置 Offline 后算占位", Core.Windows.CloudPlaceholder.IsPlaceholder(cloud), "");

            Check("云占位：扫描阶段跳过（不当候选）",
                Core.Qbar.Content.ContentIndex.WouldEnumerateForTest(dir, cloud) == false, "");
            Check("云占位：本地文件照常成为候选",
                Core.Qbar.Content.ContentIndex.WouldEnumerateForTest(dir, local), "");

            bool made = Core.Qbar.Content.ContentIndex.TryMakeDocForTest(cloud, out string reason);
            Check("云占位：抽取阶段直接挡下（reason=cloud）", !made && reason == "cloud", reason);
        }
        finally
        {
            try
            {
                File.SetAttributes(cloud, FileAttributes.Normal);
                Directory.Delete(dir, true);
            }
            catch { }
        }
    }
}
