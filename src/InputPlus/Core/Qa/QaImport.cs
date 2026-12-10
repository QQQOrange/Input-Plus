using System;
using System.Collections.Generic;
using System.IO;
using InputPlus.Core.Settings;

namespace InputPlus.Core.Qa;

/// <summary>一条"要不要迁移"的凭据。<b>只有引擎名与存在性，没有任何 key 的值。</b></summary>
public sealed class QaCredRow
{
    /// <summary>引擎 id（<c>baidu</c> / <c>tencent</c> …）。</summary>
    public string EngineId { get; init; } = "";

    /// <summary>引擎显示名（<c>百度云</c>）。注册表里查不到时退回 id。</summary>
    public string EngineName { get; init; } = "";

    /// <summary>本机 Input Plus 里**已经**填过同 id 的 Key。</summary>
    public bool AlreadySet { get; init; }

    /// <summary>默认值：已经填过就不勾（别静默覆盖用户手填的新 key）。</summary>
    public bool Selected { get; set; }

    /// <summary>界面上那一行。</summary>
    public override string ToString()
        => EngineName + (AlreadySet ? "（本机已有，默认不覆盖）" : "（未配置）");
}

/// <summary>
/// 迁移预览：跑一次 <c>ipqa_qa_import</c>，把"能搬什么"列清楚给用户勾。
///
/// 为什么必须有预览这一步（而不是一键就搬）：迁移会写用户的设置和磁盘目录，
/// 而且是**不可逆**的覆盖风险。预览让用户看见"到底搬几家引擎、几个图标"，
/// 再决定。CLI 的 <c>--qa-import</c> 不带 <c>--apply</c> 时打印的就是这份东西。
/// </summary>
public sealed class QaImportPreview
{
    public bool Ok { get; init; }
    public string Error { get; init; } = "";

    /// <summary>源目录（<c>%APPDATA%\QuickAchieve</c>）。</summary>
    public string SourceDir { get; init; } = "";

    /// <summary>
    /// 源配置加过备份密码。**只报有/无，绝不带值** ——
    /// 这个密码是 QA 自己的东西，跟着搬过来只会让 Input Plus 多背一份明文密码。
    /// </summary>
    public bool SourceHasPassword { get; init; }

    /// <summary>识别凭据（按注册表顺序）。</summary>
    public List<QaCredRow> OcrCredentials { get; init; } = new();

    /// <summary>翻译凭据（按注册表顺序）。</summary>
    public List<QaCredRow> TransCredentials { get; init; } = new();

    /// <summary>源图标目录里的 png 个数（用户自己换过的图标）。</summary>
    public int IconCount { get; init; }
    public string IconsDir { get; init; } = "";

    /// <summary>微信 OCR 组件目录在不在（<c>WeChatOCR.exe</c> + <c>mmmojo_64.dll</c> + <c>Model</c>）。</summary>
    public bool HasWechatOcr { get; init; }
    public string WechatOcrDir { get; init; } = "";

    /// <summary>源配置里识别引擎的默认值（有就一起搬）。</summary>
    public string SourceOcrEngine { get; init; } = "";

    /// <summary>源配置里翻译的默认引擎 / 目标语言。</summary>
    public string SourceTransEngine { get; init; } = "";
    public string SourceTransTo { get; init; } = "";

    public static QaImportPreview Fail(string error) => new() { Ok = false, Error = error };

    /// <summary>CLI / 日志用的摘要。**只有数量与引擎名，没有任何凭据值。**</summary>
    public string Summary()
    {
        if (!Ok) return "迁移预览失败：" + Error;
        var sb = new System.Text.StringBuilder();
        sb.Append($"源目录 {SourceDir}；识别 {OcrCredentials.Count} 家凭据");
        if (OcrCredentials.Count > 0)
        {
            sb.Append("（");
            for (int i = 0; i < OcrCredentials.Count; i++)
            {
                if (i > 0) sb.Append("、");
                sb.Append(OcrCredentials[i].EngineName);
            }
            sb.Append('）');
        }
        sb.Append($"，翻译 {TransCredentials.Count} 家凭据，图标 {IconCount} 个");
        sb.Append(HasWechatOcr ? $"，微信 OCR 组件在（{WechatOcrDir}）" : "，微信 OCR 组件不在");
        sb.Append(SourceHasPassword ? "；源配置有备份密码（不迁移）" : "");
        return sb.ToString();
    }
}

/// <summary>迁移实际写下去了什么（返回给界面/CLI 显示）。</summary>
public sealed class QaImportResult
{
    public bool Ok { get; init; }
    public string Error { get; init; } = "";

    public int OcrKeysWritten { get; init; }
    public int TransKeysWritten { get; init; }
    public int IconsCopied { get; init; }
    public int WechatFilesCopied { get; init; }

    public string Describe()
        => Ok
            ? $"迁移完成：识别凭据 {OcrKeysWritten} 项、翻译凭据 {TransKeysWritten} 项、"
              + $"图标 {IconsCopied} 个、微信 OCR 组件 {WechatFilesCopied} 个文件"
            : "迁移失败：" + Error;
}

/// <summary>
/// Quick Achieve 个人数据迁移：读 QA 的 <c>%APPDATA%\QuickAchieve</c>，
/// 把引擎选择、凭据、用户图标、微信 OCR 组件搬过来。
///
/// ## 三样东西**必须丢掉、绝不复制、绝不记日志**
///
/// <c>backup_password</c>、<c>webdav_pass</c>、<c>webp_pass</c>
/// （以及任何名字里带 <c>pass</c> / <c>secret</c> 且不属于那 8 张凭据表的键）。
/// 它们是 QA 自己的账号体系密码，搬到 Input Plus 来只会让这边多背三份明文密码，
/// 而这边的备份/网盘密码本来就有自己的一套。本类**从不按名字读这些键**，
/// 于是它们连"被读到临时变量"这一步都不会发生。
///
/// ## 为什么连微信 OCR 组件也要搬
///
/// 那 16 家识别引擎里，识别中文截图最准的就是 <c>wechat</c>（本地、免费、无需网络）。
/// 它的运行条件是 <c>WeChatOCR.exe</c> + <c>mmmojo_64.dll</c> + <c>Model</c> 三件套
/// 落在固定目录。不搬 = 用户迁移完之后最准的那家直接废掉，而界面上它还在列表里
/// —— 用户会以为"A 比 B 差这么多？"，根本想不到是缺文件。
/// </summary>
public static class QaImport
{
    /// <summary>QA 的数据目录。<c>%APPDATA%\QuickAchieve</c>。</summary>
    public static string DefaultSourceDir
        => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "QuickAchieve");

    /// <summary>
    /// 读源目录并生成预览。**只读，不写任何东西**。
    /// </summary>
    /// <param name="sourceDir">空 = 用 <see cref="DefaultSourceDir"/>。</param>
    /// <param name="qa">当前设置，用来标"本机已有"。可以为 null（自检里的纯读取）。</param>
    public static QaImportPreview Preview(string? sourceDir, QaSettings? qa)
    {
        try
        {
            string dir = string.IsNullOrWhiteSpace(sourceDir) ? DefaultSourceDir : sourceDir!;
            if (!Directory.Exists(dir)) return QaImportPreview.Fail("找不到 Quick Achieve 数据目录：" + dir);

            QaImportData data = QaNative.QaImport(dir);
            if (!data.Ok) return QaImportPreview.Fail(data.Error);

            /* 键名照抄 QA 的 config.json，**不许猜**：
             * 这 8 个 map 是 QA 用来存引擎凭据的，多一个少一个都会让用户
             * 迁移完之后"某家引擎明明填过却说没填"。 */
            Dictionary<string, string> ocrKeys = data.Map("ocr_keys");
            Dictionary<string, string> ocrSecrets = data.Map("ocr_secrets");
            Dictionary<string, string> transKeys = data.Map("trans_keys");
            Dictionary<string, string> transSecrets = data.Map("trans_secrets");

            var ocrRows = BuildRows(QaNative.GetOcrEngines(), ocrKeys, ocrSecrets, qa, isTrans: false);
            var transRows = BuildRows(QaNative.GetTransEngines(), transKeys, transSecrets, qa, isTrans: true);

            int iconCount = CountIcons(data.IconsDir);
            bool wechat = Directory.Exists(data.WechatOcrDir)
                          && File.Exists(Path.Combine(data.WechatOcrDir, "WeChatOCR.exe"));

            return new QaImportPreview
            {
                Ok = true,
                SourceDir = dir,
                SourceHasPassword = data.HasPassword,
                OcrCredentials = ocrRows,
                TransCredentials = transRows,
                IconCount = iconCount,
                IconsDir = data.IconsDir,
                HasWechatOcr = wechat,
                WechatOcrDir = data.WechatOcrDir,
                SourceOcrEngine = data.Str("ocr_engine"),
                SourceTransEngine = data.Str("trans_engine"),
                SourceTransTo = data.Str("trans_to"),
            };
        }
        catch (Exception ex)
        {
            CoreLog.Swallow(ex, "生成 Quick Achieve 迁移预览");
            return QaImportPreview.Fail("生成迁移预览失败：" + ex.Message);
        }
    }

    /// <summary>
    /// 按注册表顺序列出有凭据的引擎。**只判断"有没有填"，不读值以外的任何信息。**
    /// </summary>
    private static List<QaCredRow> BuildRows(
        List<QaEngineInfo> registry,
        Dictionary<string, string> keys,
        Dictionary<string, string> secrets,
        QaSettings? qa,
        bool isTrans)
    {
        var rows = new List<QaCredRow>();

        /* 先按注册表顺序走 —— 用户看到的是引擎名而不是一堆 id，顺序也和设置页一致。
         * 注册表里没有的 id（QA 里的老引擎/自定义引擎）放到后面，用 id 当名字。 */
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (QaEngineInfo info in registry)
        {
            if (!HasAny(keys, info.Id) && !HasAny(secrets, info.Id)) continue;
            seen.Add(info.Id);
            bool already = isTrans ? qa?.HasTransKey(info.Id) == true : qa?.HasOcrKey(info.Id) == true;
            rows.Add(new QaCredRow
            {
                EngineId = info.Id,
                EngineName = info.Name.Length > 0 ? info.Name : info.Id,
                AlreadySet = already,
                Selected = !already,
            });
        }

        foreach (KeyValuePair<string, string> pair in keys)
        {
            if (string.IsNullOrWhiteSpace(pair.Value) || seen.Contains(pair.Key)) continue;
            rows.Add(new QaCredRow
            {
                EngineId = pair.Key,
                EngineName = pair.Key + "（注册表里没有这个 id）",
                AlreadySet = false,
                Selected = true,
            });
        }
        return rows;
    }

    private static bool HasAny(Dictionary<string, string> map, string id)
    {
        if (map == null) return false;
        foreach (KeyValuePair<string, string> pair in map)
        {
            if (string.Equals(pair.Key, id, StringComparison.OrdinalIgnoreCase)
                && !string.IsNullOrWhiteSpace(pair.Value)) return true;
        }
        return false;
    }

    private static int CountIcons(string dir)
    {
        try
        {
            if (string.IsNullOrWhiteSpace(dir) || !Directory.Exists(dir)) return 0;
            return Directory.GetFiles(dir, "*.png", SearchOption.TopDirectoryOnly).Length;
        }
        catch (Exception ex)
        {
            CoreLog.Swallow(ex, "统计 QA 图标");
            return 0;
        }
    }

    /// <summary>
    /// 按预览里勾选的项真正写下去。**调用方负责落盘**（<paramref name="save"/>）。
    /// </summary>
    public static QaImportResult Apply(QaImportPreview preview, QaSettings qa, Action? save = null)
    {
        if (preview == null || !preview.Ok) return new QaImportResult { Ok = false, Error = "预览没有成功，不能应用" };
        if (qa == null) return new QaImportResult { Ok = false, Error = "没有设置对象" };

        try
        {
            qa.EnsureDefaults();

            /* 再读一次源（预览与应用之间用户可能改过 QA 的配置）；读不到就沿用预览里那份结构，
             * 但值必须重新拿 —— 预览里刻意**没有存值**（存了就有泄漏风险）。 */
            QaImportData data = QaNative.QaImport(preview.SourceDir);
            if (!data.Ok) return new QaImportResult { Ok = false, Error = data.Error };

            Dictionary<string, string> ocrKeys = data.Map("ocr_keys");
            Dictionary<string, string> ocrSecrets = data.Map("ocr_secrets");
            Dictionary<string, string> ocrBases = data.Map("ocr_bases");
            Dictionary<string, string> ocrModels = data.Map("ocr_models");
            Dictionary<string, string> transKeys = data.Map("trans_keys");
            Dictionary<string, string> transSecrets = data.Map("trans_secrets");
            Dictionary<string, string> transBases = data.Map("trans_bases");
            Dictionary<string, string> transModels = data.Map("trans_models");

            int ocrWritten = 0;
            foreach (QaCredRow row in preview.OcrCredentials)
            {
                if (!row.Selected) continue;
                /* 勾了 = 允许覆盖。默认不勾（AlreadySet 的那些），所以"手填的新 key 被旧 key 冲掉"
                 * 只会在用户明确点勾之后发生 —— 那是他要的。 */
                ocrWritten += WriteBucket(qa.OcrKeys, row.EngineId, ocrKeys);
                ocrWritten += WriteBucket(qa.OcrSecrets, row.EngineId, ocrSecrets);
                /* base/model 不单独勾：它们跟着引擎一起走，否则"迁了 Key 却丢了自建端点"
                 * 会让 OpenAI 兼容那几家指向官方地址、直接 401。 */
                WriteBucket(qa.OcrBases, row.EngineId, ocrBases);
                WriteBucket(qa.OcrModels, row.EngineId, ocrModels);
            }

            int transWritten = 0;
            foreach (QaCredRow row in preview.TransCredentials)
            {
                if (!row.Selected) continue;
                transWritten += WriteBucket(qa.TransKeys, row.EngineId, transKeys);
                transWritten += WriteBucket(qa.TransSecrets, row.EngineId, transSecrets);
                WriteBucket(qa.TransBases, row.EngineId, transBases);
                WriteBucket(qa.TransModels, row.EngineId, transModels);
            }

            /* 引擎选择：源里选的是哪家，这边也选哪家 —— 但**只在那边真的填写过凭据时**才切。
             * 否则会把用户从"零凭据的本地识别"切到一家没有 Key 的云端引擎上，
             * 下一次识别直接报「需要填 API Key」。 */
            if (preview.SourceOcrEngine.Length > 0
                && (qa.HasOcrKey(preview.SourceOcrEngine) || IsLocalEngine(preview.SourceOcrEngine)))
            {
                qa.OcrEngine = preview.SourceOcrEngine;
            }
            if (preview.SourceTransEngine.Length > 0 && qa.HasTransKey(preview.SourceTransEngine))
            {
                qa.TransEngine = preview.SourceTransEngine;
            }
            if (preview.SourceTransTo.Length > 0) qa.TransTo = preview.SourceTransTo;

            int icons = CopyIcons(preview.IconsDir);
            int wechatFiles = preview.HasWechatOcr ? CopyDirectory(preview.WechatOcrDir, WechatDir) : 0;

            save?.Invoke();

            CoreLog.Info($"已从 Quick Achieve 迁移：识别凭据 {ocrWritten} 项 / 翻译凭据 {transWritten} 项 / "
                         + $"图标 {icons} 个 / 微信 OCR {wechatFiles} 个文件");

            return new QaImportResult
            {
                Ok = true,
                OcrKeysWritten = ocrWritten,
                TransKeysWritten = transWritten,
                IconsCopied = icons,
                WechatFilesCopied = wechatFiles,
            };
        }
        catch (Exception ex)
        {
            CoreLog.Error("应用 Quick Achieve 迁移失败", ex);
            return new QaImportResult { Ok = false, Error = ex.Message };
        }
    }

    /// <summary>本地引擎（不需要凭据但可以当默认值的那两家）。</summary>
    private static bool IsLocalEngine(string id)
        => string.Equals(id, "windows", StringComparison.OrdinalIgnoreCase)
           || string.Equals(id, "wechat", StringComparison.OrdinalIgnoreCase);

    /// <summary>把一个引擎的某个值写进目标桶。返回实际写入的条数（0 或 1）。</summary>
    private static int WriteBucket(
        Dictionary<string, string> target, string id, Dictionary<string, string> source)
    {
        if (target == null || source == null) return 0;
        string value = "";
        foreach (KeyValuePair<string, string> pair in source)
        {
            if (string.Equals(pair.Key, id, StringComparison.OrdinalIgnoreCase))
            {
                value = pair.Value ?? "";
                break;
            }
        }
        if (string.IsNullOrWhiteSpace(value)) return 0;
        target[id] = value;
        return 1;
    }

    /// <summary>本库数据目录下的图标目录（与 <c>BarCatalog.MigratedIconsDir</c> 同一个位置）。</summary>
    public static string IconsDir => Path.Combine(AppPaths.DataDir, "qa", "icons");

    /// <summary>本库数据目录下的微信 OCR 组件目录（与 Rust 侧 <c>config::data_dir()</c> 的约定一致）。</summary>
    public static string WechatDir => Path.Combine(AppPaths.DataDir, "qa", "wechat-ocr");

    /// <summary>搬用户图标。<b>不覆盖</b>：本机已有的同名 png 优先（那可能是用户后来自己换的）。</summary>
    private static int CopyIcons(string srcDir)
    {
        if (string.IsNullOrWhiteSpace(srcDir) || !Directory.Exists(srcDir)) return 0;
        int n = 0;
        try
        {
            Directory.CreateDirectory(IconsDir);
            foreach (string src in Directory.GetFiles(srcDir, "*.png", SearchOption.TopDirectoryOnly))
            {
                string dst = Path.Combine(IconsDir, Path.GetFileName(src));
                if (File.Exists(dst)) continue;
                try
                {
                    File.Copy(src, dst, overwrite: false);
                    n++;
                }
                catch (Exception ex) { CoreLog.Swallow(ex, "迁移图标 " + Path.GetFileName(src)); }
            }
        }
        catch (Exception ex) { CoreLog.Swallow(ex, "迁移图标目录"); }
        return n;
    }

    /// <summary>
    /// 递归搬一个目录（微信 OCR 组件）。
    ///
    /// 同名文件按"长度不同就覆盖"判断：那些 dll 是二进制，大小一致基本就是同一个版本；
    /// 而 QA 升级过之后这边留着旧 dll 会直接崩（mmmojo 的版本必须和 WeChatOCR.exe 配套）。
    /// </summary>
    private static int CopyDirectory(string srcDir, string dstDir)
    {
        if (string.IsNullOrWhiteSpace(srcDir) || !Directory.Exists(srcDir)) return 0;
        int n = 0;
        try
        {
            Directory.CreateDirectory(dstDir);
            foreach (string src in Directory.GetFiles(srcDir, "*", SearchOption.AllDirectories))
            {
                string rel = Path.GetRelativePath(srcDir, src);
                string dst = Path.Combine(dstDir, rel);
                string? parent = Path.GetDirectoryName(dst);
                if (!string.IsNullOrEmpty(parent)) Directory.CreateDirectory(parent);

                try
                {
                    if (File.Exists(dst) && new FileInfo(dst).Length == new FileInfo(src).Length) continue;
                    File.Copy(src, dst, overwrite: true);
                    n++;
                }
                catch (Exception ex) { CoreLog.Swallow(ex, "迁移微信 OCR 文件 " + rel); }
            }
        }
        catch (Exception ex) { CoreLog.Swallow(ex, "迁移微信 OCR 目录"); }
        return n;
    }
}
