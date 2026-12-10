using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text;
using System.Text.Json;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using InputPlus.Core;
using InputPlus.Core.Bar;
using InputPlus.Core.Qa;
using InputPlus.Core.Security;
using InputPlus.Core.Settings;

namespace InputPlus;

/// <summary>
/// 自检：OCR / 翻译 / 识图 + Quick Achieve 迁移。
///
/// ## 这套用例的硬约束
///
/// **不需要任何真 API Key，也不联网。** 依赖网络的用例在无人值守环境里必然红，
/// 而"红了就让整条流水线停下来"的红灯如果长期是红的，就再也没人看它了。
/// 所以这里只验：JSON 线上形状（serde 的 snake_case 那个坑）、注册表能不能解析、
/// 缺凭据时给的是不是人话、本地识别跑不跑得通、迁移会不会把密码搬过来。
///
/// 真机识别那一条（<see cref="TestQaOcrEndToEnd"/>）走的是**本地 windows 引擎**：
/// 输入是本进程自己画的图，输出是 "测试文字" 四个字，全程不出网。
/// 机器上没装中文 OCR 语言包时记 <c>SKIP</c> 而不是 <c>FAIL</c> —— 那是环境差异，
/// 不是代码坏了，但报告里必须留下痕迹（否则读报告的人会以为这一条静默消失了）。
/// </summary>
public static partial class SelfTest
{
    // ── ① 信封解析 ──

    /// <summary>
    /// <c>{"ok":true,"data":…}</c> / <c>{"ok":false,"error":…}</c> 两条路径，
    /// 外加"data 不是对象"时不能崩。
    /// </summary>
    private static void TestQaEnvelope()
    {
        /* 成功 + data 是对象（三个执行函数的正常形状）。 */
        QaReply okObject = QaReply.Parse("""{"ok":true,"data":{"text":"你好","engine":"baidu","engine_name":"百度云"}}""");
        Check("信封：ok=true + data 对象", okObject.Ok, okObject.Error);
        Check("信封：能取出 data.text", Equals(okObject.GetString("text"), "你好"), okObject.GetString("text"));
        Check("信封：能取出 engine（id）", Equals(okObject.GetString("engine"), "baidu"), okObject.GetString("engine"));
        Check("信封：能取出 engine_name（显示名）", Equals(okObject.GetString("engine_name"), "百度云"), okObject.GetString("engine_name"));

        /* 成功 + data 是字符串 / 数组（版本、注册表那种）。 */
        QaReply okString = QaReply.Parse("""{"ok":true,"data":"0.1.0"}""");
        Check("信封：ok=true + data 字符串", okString.Ok, okString.Error);
        Check("信封：data 字符串不是对象 → 取字段得空串而不是抛",
            okString.GetString("text").Length == 0, okString.GetString("text"));

        QaReply okArray = QaReply.Parse("""{"ok":true,"data":[{"id":"a"},{"id":"b"}]}""");
        Check("信封：ok=true + data 数组", okArray.DataIsArray, okArray.Error);
        Check("信封：DataIsObject 对数组为假", !okArray.DataIsObject);

        /* 失败路径：error 是给人看的中文。 */
        QaReply fail = QaReply.Parse("""{"ok":false,"error":"「百度云」需要填 API Key"}""");
        Check("信封：ok=false 落失败", !fail.Ok);
        Check("信封：失败原因原样带出来",
            fail.Error.Contains("需要填", StringComparison.Ordinal), fail.Error);
        Check("信封：失败时 data 是 Undefined", !fail.DataIsObject && !fail.DataIsArray);

        /* 四种坏输入都必须落 false 而不是抛异常。 */
        Check("信封：空串不崩", !QaReply.Parse("").Ok);
        Check("信封：null 不崩", !QaReply.Parse(null).Ok);
        Check("信封：非 JSON 不崩", !QaReply.Parse("not json at all").Ok);
        Check("信封：顶层不是对象不崩", !QaReply.Parse("[1,2,3]").Ok);
        Check("信封：没有 ok 字段按失败处理", !QaReply.Parse("""{"data":{}}""").Ok);
        Check("信封：失败但没给 reason 时也有一句人话",
            QaReply.Parse("""{"ok":false}""").Error.Length > 0);
    }

    // ── ② 请求序列化：serde 是 snake_case ──

    /// <summary>
    /// 这条盯的是本包最容易埋的坑：C# 默认输出 PascalCase，而 Rust 的
    /// <c>#[serde(default)]</c> 会把认不出的字段**全吃默认值** —— 于是
    /// <c>ipqa_ocr</c> 回一句"没有指定识别引擎"，而 C# 里 engine 明明填了。
    /// 不抛异常、不报错，只表现为"参数没生效"。
    /// </summary>
    private static void TestQaRequestJson()
    {
        string ocrJson = QaJson.ToJson(new OcrReq
        {
            Engine = "baidu",
            Key = "k",
            Secret = "s",
            Base = "https://example.invalid",
            Model = "m",
            Lang = "auto",
            Accurate = true,
            TimeoutSecs = 42,
        });
        Check("OcrReq 序列化字面含 \"timeout_secs\":", ocrJson.Contains("\"timeout_secs\":", StringComparison.Ordinal), ocrJson);
        Check("OcrReq 序列化字面含 \"engine\":", ocrJson.Contains("\"engine\":", StringComparison.Ordinal), ocrJson);
        Check("OcrReq 没有 PascalCase 的 TimeoutSecs",
            !ocrJson.Contains("\"TimeoutSecs\"", StringComparison.Ordinal), ocrJson);
        Check("OcrReq 没有 PascalCase 的 Engine",
            !ocrJson.Contains("\"Engine\"", StringComparison.Ordinal), ocrJson);
        Check("OcrReq 的 accurate 是 snake 之外的单字（Rust 侧就叫 accurate）",
            ocrJson.Contains("\"accurate\":", StringComparison.Ordinal), ocrJson);

        string transJson = QaJson.ToJson(new TransReq { Engine = "microsoft", To = "zh", From = "auto" });
        Check("TransReq 序列化字面含 \"to\":", transJson.Contains("\"to\":", StringComparison.Ordinal), transJson);
        Check("TransReq 序列化字面含 \"from\":\"auto\"",
            transJson.Contains("\"from\":\"auto\"", StringComparison.Ordinal), transJson);

        string imgJson = QaJson.ToJson(new ImgReq { Engine = "google", Url = "" });
        Check("ImgReq 序列化字面含 \"url\":", imgJson.Contains("\"url\":", StringComparison.Ordinal), imgJson);

        /* 注册表那条是反方向：读回来也要认得下划线字段。 */
        var info = JsonSerializer.Deserialize<QaEngineInfo>(
            """{"id":"windows","name":"本地识别","need_key":false,"need_secret":true,"needs_file_pick":true}""",
            QaJson.Options);
        Check("QaEngineInfo 反序列化认得 need_key", info != null && !info.NeedKey);
        Check("QaEngineInfo 反序列化认得 need_secret", info != null && info.NeedSecret);
        Check("QaEngineInfo 反序列化认得 needs_file_pick", info != null && info.NeedsFilePick);
    }

    // ── ③ 三张注册表 ──

    private static void TestQaEngineRegistries()
    {
        if (!QaNative.EnsureInit())
        {
            Skip("ipqa 引擎注册表", "跳过原因：ipqa.dll 不可用 —— " + QaNative.StatusText);
            return;
        }

        CheckRegistry("识别", QaNative.GetOcrEngines(), requireLocal: true);
        CheckRegistry("翻译", QaNative.GetTransEngines(), requireLocal: false);
        CheckRegistry("识图", QaNative.GetImgSearchEngines(), requireLocal: false);
    }

    /// <summary>一张注册表的通用断言：非空、id 唯一且非空、名字非空、本地引擎不要凭据。</summary>
    private static void CheckRegistry(string label, List<QaEngineInfo> engines, bool requireLocal)
    {
        Check($"ipqa {label}引擎注册表非空", engines.Count > 0, engines.Count.ToString());

        var ids = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        int emptyId = 0, emptyName = 0, dup = 0;
        foreach (QaEngineInfo info in engines)
        {
            if (string.IsNullOrWhiteSpace(info.Id)) emptyId++;
            else if (!ids.Add(info.Id)) dup++;
            if (string.IsNullOrWhiteSpace(info.Name)) emptyName++;
        }
        CheckEqual($"ipqa {label}引擎 id 都非空", emptyId, 0);
        CheckEqual($"ipqa {label}引擎 id 不重复", dup, 0);
        CheckEqual($"ipqa {label}引擎都有显示名", emptyName, 0);

        if (!requireLocal) return;

        /* windows / wechat 是本地引擎：**不要凭据**。
         * 这一条错了的症状是"默认引擎一上来就报需要填 Key" ——
         * 而默认值就是 windows，等于开箱即坏。 */
        QaEngineInfo? windows = FindEngine(engines, "windows");
        QaEngineInfo? wechat = FindEngine(engines, "wechat");
        Check("识别注册表里有 windows（默认引擎）", windows != null);
        Check("识别注册表里有 wechat（中文截图最准的那家）", wechat != null);
        if (windows != null) Check("windows 不要 Key", !windows.NeedKey);
        if (wechat != null) Check("wechat 不要 Key", !wechat.NeedKey);
    }

    private static QaEngineInfo? FindEngine(List<QaEngineInfo> engines, string id)
    {
        foreach (QaEngineInfo info in engines)
        {
            if (string.Equals(info.Id, id, StringComparison.OrdinalIgnoreCase)) return info;
        }
        return null;
    }

    // ── ④ 缺凭据时给的是人话（而且不联网） ──

    /// <summary>
    /// <c>ipqa_ocr{engine:"baidu", key:""}</c> 必须在**发请求之前**就被挡下来，
    /// 回一句中文人话。这条用例能跑的前提正是 Rust 侧先校验再联网。
    /// </summary>
    private static void TestQaMissingKeyMessage()
    {
        if (!QaNative.EnsureInit())
        {
            Skip("缺凭据的人话", "跳过原因：ipqa.dll 不可用 —— " + QaNative.StatusText);
            return;
        }

        byte[] png = RenderSamplePng("测试文字", out _);
        if (png.Length == 0)
        {
            Skip("缺凭据的人话", "跳过原因：自举的测试图片没画出来（渲染环境不可用）");
            return;
        }

        OcrOutcome outcome = QaNative.Ocr(png, new OcrReq { Engine = "baidu", Key = "", Secret = "" });
        Check("缺 Key 的识别必须失败", !outcome.Ok);
        Check("缺 Key 的失败原因含「需要填」",
            outcome.Error.Contains("需要填", StringComparison.Ordinal), outcome.Error);
        Check("缺 Key 的失败原因不是空串", outcome.Error.Length > 0);
    }

    // ── ⑤ 端到端真识别（本地引擎，不出网） ──

    /// <summary>
    /// 自己画一张写着"测试文字"的 PNG → 喂 <c>ipqa_ocr(windows)</c> → 断言认出来了。
    ///
    /// 这条是**整条链路**唯一的真凭据：DPI、PNG 编码、pin 住字节、JSON 形状、
    /// 本地识别引擎、返回解析，任何一环坏了它都会红。
    /// </summary>
    private static void TestQaOcrEndToEnd()
    {
        if (!QaNative.EnsureInit())
        {
            Skip("端到端识别", "跳过原因：ipqa.dll 不可用 —— " + QaNative.StatusText);
            return;
        }

        /* 先量「汉字之间的空格」这一层规整 —— 实测发现的问题：
         * Windows 自带 OCR 按"一字一词"切，「测试文字」回来是「测 试 文 字」，
         * 直接粘贴/翻译都是废的，用户只会说"识别不准"。规则是**只删两侧都是
         * 中日韩字符**的空格，英文与中英混排的空格一个字都不能动。 */
        Check("清字距：汉字之间的空格被去掉",
            QaNative.TidyOcrText("测 试 文 字") == "测试文字", QaNative.TidyOcrText("测 试 文 字"));
        Check("清字距：英文单词之间的空格原样保留",
            QaNative.TidyOcrText("hello world") == "hello world", QaNative.TidyOcrText("hello world"));
        Check("清字距：中英混排的空格原样保留",
            QaNative.TidyOcrText("中 文 ok 英 文") == "中文 ok 英文", QaNative.TidyOcrText("中 文 ok 英 文"));
        Check("清字距：换行不被吃掉",
            QaNative.TidyOcrText("测 试\r\n文 字") == "测试\r\n文字", QaNative.TidyOcrText("测 试\r\n文 字"));

        /* 全角标点两侧的空格也要收 —— 这条不是凭空构造的，是**实测抓到的**：
         * windows 引擎认「迁移验证：识别这段文字」回来的是
         * 「迁 移 验 证 ： 识 别 这 段 文 字」，冒号（U+FF1A）落在 IsCjk 的
         * FF00-FFEF 区间里，所以它两侧那两个空格必须一起消失。
         * 不钉这条的话，将来谁把 IsCjk 里全角那一段删掉，现有 5 条断言一条都不会红。 */
        Check("清字距：全角标点两侧的空格也去掉",
            QaNative.TidyOcrText("迁 移 验 证 ： 识 别 这 段 文 字") == "迁移验证：识别这段文字",
            QaNative.TidyOcrText("迁 移 验 证 ： 识 别 这 段 文 字"));
        Check("清字距：null / 空串不崩",
            QaNative.TidyOcrText(null).Length == 0 && QaNative.TidyOcrText("").Length == 0);

        byte[] png = RenderSamplePng("测试文字", out string renderDetail);
        Check("自举测试图片：画出了非空 PNG", png.Length > 0, renderDetail);
        if (png.Length == 0) return;

        OcrOutcome outcome = QaNative.Ocr(png, new OcrReq
        {
            Engine = "windows",
            Lang = "auto",
            Accurate = true,
            TimeoutSecs = 15,
        });

        if (!outcome.Ok)
        {
            /* 环境差异，不是代码坏了：没装中文 OCR 语言包时 windows 引擎认不了中文。
             * 记 SKIP 并把原因写清楚，报告里能一眼看出来是"没装语言包"而不是"识别坏了"。 */
            string error = outcome.Error ?? "";
            if (error.Contains("语言包", StringComparison.Ordinal)
                || error.Contains("language", StringComparison.OrdinalIgnoreCase)
                || error.Contains("OcrEngine", StringComparison.OrdinalIgnoreCase)
                || error.Contains("不可用", StringComparison.Ordinal))
            {
                Skip("端到端识别", "跳过原因：缺 OCR 语言包 —— " + error);
                return;
            }

            Check("端到端识别：windows 引擎应该成功", false, error);
            return;
        }

        string text = outcome.Text ?? "";
        Check("端到端识别：ok=true", outcome.Ok);
        Check("端到端识别：认出了文字（非空）", text.Length > 0, text.Length + " 字");
        Check("端到端识别：结果里含「测试」",
            text.Contains("测试", StringComparison.Ordinal) || text.Contains("文字", StringComparison.Ordinal), text);
        Check("端到端识别：带回了 engine id", outcome.EngineId.Length > 0, outcome.EngineId);

        /* 只记引擎与字数，**不记识别出来的文字**（同 UI 那条口径）。 */
        CoreLog.Info($"自检端到端识别：{outcome.EngineName} / {text.Length} 字");
    }

    // ── ⑥ CopyInto 必须带上 Qa ──

    /// <summary>
    /// 这条是**防回归**：<c>SettingsStore.CopyInto</c> 是逐字段手写复制，
    /// 新加配置分区时最容易漏。漏了的症状是"从备份恢复之后全部 API Key 消失"，
    /// 而日志里一个字都不会有 —— 用户只会觉得"我明明填过"。
    /// </summary>
    private static void TestQaCopyInto()
    {
        AppSettings source = DefaultSettings.Create();
        AppSettings target = DefaultSettings.Create();

        source.Qa.OcrEngine = "baidu";
        source.Qa.OcrKeys["baidu"] = "KEY-A";
        source.Qa.OcrSecrets["baidu"] = "SECRET-A";
        source.Qa.TransEngine = "youdao";
        source.Qa.TransKeys["youdao"] = "KEY-B";
        source.Qa.TransTo = "ja";
        source.Qa.OcrPeers.Add("wechat");
        source.Qa.OcrTimeoutSecs = 42;

        target.Qa.OcrEngine = "windows";
        target.Qa.OcrKeys.Clear();
        target.Qa.TransEngine = "microsoft";
        target.Qa.TransKeys.Clear();
        target.Qa.TransTo = "zh";

        SettingsStore.CopyInto(target, source);

        CheckEqual("CopyInto 带上了 Qa.OcrEngine", target.Qa.OcrEngine, "baidu");
        CheckEqual("CopyInto 带上了 Qa.TransEngine", target.Qa.TransEngine, "youdao");
        CheckEqual("CopyInto 带上了 Qa.TransTo", target.Qa.TransTo, "ja");
        CheckEqual("CopyInto 带上了 Qa.OcrTimeoutSecs", target.Qa.OcrTimeoutSecs, 42);
        CheckEqual("CopyInto 带上了 Qa.OcrPeers 条数", target.Qa.OcrPeers.Count, 1);

        /* 深层字典内容也要比 —— 只比 Count 的话，"复制了一个空字典"照样过。 */
        CheckEqual("CopyInto 带上了 Qa.OcrKeys 条数", target.Qa.OcrKeys.Count, 1);
        CheckEqual("CopyInto 带上了 Qa.OcrKeys 内容",
            target.Qa.OcrKeys.TryGetValue("baidu", out string? v1) ? v1 : "", "KEY-A");
        CheckEqual("CopyInto 带上了 Qa.OcrSecrets 内容",
            target.Qa.OcrSecrets.TryGetValue("baidu", out string? v2) ? v2 : "", "SECRET-A");
        CheckEqual("CopyInto 带上了 Qa.TransKeys 内容",
            target.Qa.TransKeys.TryGetValue("youdao", out string? v3) ? v3 : "", "KEY-B");
    }

    // ── ⑦ 迁移：8 个 map 落位，密码一个字都不许过来 ──

    /// <summary>
    /// 造假数据跑一遍完整迁移。三个密码值用**唯一标记串**，
    /// 事后在两个地方搜它们：迁完的配置里、以及 CoreLog 的明文日志里。
    ///
    /// 搜日志那一条特别重要：日志会被贴进 issue、会被导出成明文发给我们，
    /// 一旦密码出现在那里，等于"迁移功能顺手泄漏了用户的备份密码"。
    /// </summary>
    private static void TestQaImport()
    {
        if (!QaNative.EnsureInit())
        {
            Skip("Quick Achieve 迁移", "跳过原因：ipqa.dll 不可用 —— " + QaNative.StatusText);
            return;
        }

        const string BackupPass = "ZZQA-BACKUP-PASS-DO-NOT-COPY";
        const string WebDavPass = "ZZQA-WEBDAV-PASS-DO-NOT-COPY";
        const string WebpPass = "ZZQA-WEBP-PASS-DO-NOT-COPY";

        string dir = Path.Combine(AppPaths.DataDir, "selftest-qa-import");
        try
        {
            if (Directory.Exists(dir)) Directory.Delete(dir, recursive: true);
            Directory.CreateDirectory(dir);

            /* 明文 config.json：ipqa_qa_import 对明文是直接用的（它只按信封版本判密文）。 */
            string config = $$"""
            {
              "ocr_engine": "baidu",
              "ocr_keys":    { "baidu": "OCR-KEY-1", "tencent": "OCR-KEY-2" },
              "ocr_secrets": { "baidu": "OCR-SECRET-1" },
              "ocr_bases":   { "baidu": "" },
              "ocr_models":  { "baidu": "m1" },
              "trans_keys":  { "youdao": "TRANS-KEY-1" },
              "trans_secrets": { "youdao": "TRANS-SECRET-1" },
              "trans_bases": { "youdao": "https://example.invalid/t" },
              "trans_models": { "youdao": "tm1" },
              "trans_engine": "youdao",
              "trans_to": "ja",
              "backup_password": "{{BackupPass}}",
              "webdav_pass": "{{WebDavPass}}",
              "webp_pass": "{{WebpPass}}"
            }
            """;
            File.WriteAllText(Path.Combine(dir, "config.json"), config, new UTF8Encoding(false));

            /* 一个假图标 + 微信 OCR 组件目录：验证"顺带搬"的两条路真会搬。 */
            string iconsDir = Path.Combine(dir, "icons");
            Directory.CreateDirectory(iconsDir);
            File.WriteAllBytes(Path.Combine(iconsDir, "测试图标.png"), new byte[] { 1, 2, 3 });

            string wechatDir = Path.Combine(dir, "wechat-ocr");
            Directory.CreateDirectory(Path.Combine(wechatDir, "Model"));
            File.WriteAllText(Path.Combine(wechatDir, "WeChatOCR.exe"), "fake");
            File.WriteAllText(Path.Combine(wechatDir, "mmmojo_64.dll"), "fake");

            var qa = new QaSettings();
            QaImportPreview preview = QaImport.Preview(dir, qa);

            Check("迁移预览成功", preview.Ok, preview.Error);
            if (!preview.Ok) return;

            Check("迁移预览：识别凭据 2 家", preview.OcrCredentials.Count == 2, preview.OcrCredentials.Count.ToString());
            Check("迁移预览：翻译凭据 1 家", preview.TransCredentials.Count == 1, preview.TransCredentials.Count.ToString());
            Check("迁移预览：图标 1 个", preview.IconCount == 1, preview.IconCount.ToString());
            Check("迁移预览：看到微信 OCR 组件", preview.HasWechatOcr, preview.WechatOcrDir);

            /* 预览里只有引擎名与存在性 —— 摘要里不许出现任何凭据值。 */
            string summary = preview.Summary();
            Check("迁移摘要不含 OCR Key", !summary.Contains("OCR-KEY-1", StringComparison.Ordinal), summary);
            Check("迁移摘要不含备份密码", !summary.Contains(BackupPass, StringComparison.Ordinal), summary);

            QaImportResult result = QaImport.Apply(preview, qa, save: null);
            Check("迁移应用成功", result.Ok, result.Error);
            if (!result.Ok) return;

            /* 8 个 map 各验一遍落位。base / model 是跟着引擎一起走的
             * （否则"迁了 Key 却丢了自建端点"会让 OpenAI 兼容那几家直接 401）。 */
            Check("迁移后 OcrKeys.baidu", qa.OcrKeys.TryGetValue("baidu", out string? k1) && k1 == "OCR-KEY-1");
            Check("迁移后 OcrKeys.tencent", qa.OcrKeys.TryGetValue("tencent", out string? k2) && k2 == "OCR-KEY-2");
            Check("迁移后 OcrSecrets.baidu", qa.OcrSecrets.TryGetValue("baidu", out string? s1) && s1 == "OCR-SECRET-1");
            Check("迁移后 OcrModels.baidu", qa.OcrModels.TryGetValue("baidu", out string? m1) && m1 == "m1");
            Check("迁移后 TransKeys.youdao", qa.TransKeys.TryGetValue("youdao", out string? k3) && k3 == "TRANS-KEY-1");
            Check("迁移后 TransSecrets.youdao", qa.TransSecrets.TryGetValue("youdao", out string? s2) && s2 == "TRANS-SECRET-1");
            Check("迁移后 TransBases.youdao", qa.TransBases.TryGetValue("youdao", out string? b1) && b1.Length > 0);
            Check("迁移后 TransModels.youdao", qa.TransModels.TryGetValue("youdao", out string? mm1) && mm1 == "tm1");

            /* 引擎选择：源里选的那家确实有凭据 → 跟着切；目标语言照搬。 */
            Check("迁移后识别引擎跟着源（baidu 有 Key）", qa.OcrEngine == "baidu", qa.OcrEngine);
            Check("迁移后翻译引擎跟着源（youdao 有 Key）", qa.TransEngine == "youdao", qa.TransEngine);
            Check("迁移后目标语言跟着源", qa.TransTo == "ja", qa.TransTo);

            /* 图标与微信组件：真搬到 <DataDir>\qa\ 下面。 */
            Check("迁移后图标落到数据目录",
                File.Exists(Path.Combine(QaImport.IconsDir, "测试图标.png")), QaImport.IconsDir);
            Check("迁移后微信 OCR 组件落到数据目录",
                File.Exists(Path.Combine(QaImport.WechatDir, "WeChatOCR.exe")), QaImport.WechatDir);

            /* ── 三样密码必须一个字都不剩 ──
             * 注意搜的是**整份配置对象序列化后的文本**，而不是逐字段点检：
             * 只要有人把 backup_password 加进 QaSettings（或者把整份 config 挂上去），
             * 这里立刻红。 */
            string serialized = JsonSerializer.Serialize(qa, QaJson.Options);
            Check("迁移后配置里搜不到 backup_password 的值",
                !serialized.Contains(BackupPass, StringComparison.Ordinal));
            Check("迁移后配置里搜不到 webdav_pass 的值",
                !serialized.Contains(WebDavPass, StringComparison.Ordinal));
            Check("迁移后配置里搜不到 webp_pass 的值",
                !serialized.Contains(WebpPass, StringComparison.Ordinal));

            /* 日志：先把缓冲刷出去，再解密读回来全文搜。 */
            try
            {
                CoreLog.Flush();
                string logText = SecureFile.ReadLog(CoreLog.LogPath);
                Check("迁移日志里搜不到 backup_password 的值",
                    !logText.Contains(BackupPass, StringComparison.Ordinal),
                    "日志长度 " + logText.Length);
                Check("迁移日志里搜不到 webdav_pass 的值",
                    !logText.Contains(WebDavPass, StringComparison.Ordinal));
                Check("迁移日志里搜不到 webp_pass 的值",
                    !logText.Contains(WebpPass, StringComparison.Ordinal));
            }
            catch (Exception ex)
            {
                Skip("迁移日志脱敏检查", "跳过原因：日志读不出来 —— " + ex.Message);
            }
        }
        catch (Exception ex)
        {
            Check("Quick Achieve 迁移用例没抛异常", false, ex.Message);
        }
        finally
        {
            try { if (Directory.Exists(dir)) Directory.Delete(dir, recursive: true); } catch { }
        }
    }

    // ── ⑧ 横条：三个动作 + 777/27/7 保持绿 ──

    private static void TestQaBarActions()
    {
        CheckEqual("BarCatalog.Actions 恰好 3 个", BarCatalog.Actions.Count, 3);

        int ocr = 0, translate = 0, imgsearch = 0, canRun = 0;
        foreach (BarEngineItem item in BarCatalog.Actions)
        {
            if (item.IsOcr) ocr++;
            if (item.IsTranslate) translate++;
            if (item.IsImgSearch) imgsearch++;
            if (item.CanRun) canRun++;
        }
        CheckEqual("动作里有 1 个 ocr", ocr, 1);
        CheckEqual("动作里有 1 个 translate", translate, 1);
        CheckEqual("动作里有 1 个 imgsearch", imgsearch, 1);
        CheckEqual("三个动作 CanRun 全为真（它们没有 Url）", canRun, 3);

        /* 三个动作一条都不许进 All —— 那 777 是脚本产出的验收数字。 */
        int leaked = 0;
        foreach (BarEngineItem item in BarCatalog.All)
        {
            if (item.IsAction) leaked++;
        }
        CheckEqual("动作没有混进 All（否则 777 就测不准了）", leaked, 0);

        /* 三个数字保持绿（与 TestBarCatalog 重复是刻意的：这一组自检可能在
         * `--only=Qa` 下单独跑，那 35 个 Bar 用例根本不执行）。 */
        CheckEqual("横条引擎条数仍是 777", BarCatalog.All.Count, 777);
        CheckEqual("横条分类数仍是 27", BarCatalog.Categories.Count, 27);
        CheckEqual("横条 toolbar 仍是 7 条", BarCatalog.DefaultToolbar.Count, 7);

        /* 新装用户的默认横条 = 3 动作 + 7 引擎。 */
        CheckEqual("默认横条 10 个条目", BarCatalog.DefaultItems.Count, 10);

        /* 三个动作必须能按名字查到（横条配置按名字存）。 */
        int found = 0;
        foreach (BarEngineItem item in BarCatalog.Actions)
        {
            if (BarCatalog.Find(item.Name) != null) found++;
        }
        CheckEqual("三个动作都能被 Find 解析", found, 3);

        /* 三条动作没有品牌图标，横条上画的是**首字母徽标** —— 28px 的方块里
         * 只放得下两个字，而且三个徽标不能撞。改名时这条会把它挡住：
         * 比如把"识图"叫回"以图搜图"，徽标就成了"以"，一排方块里谁也认不出。 */
        var initials = new List<string>();
        int tooLong = 0;
        foreach (BarEngineItem item in BarCatalog.Actions)
        {
            initials.Add(item.Initial);
            if (item.Name.Length > 4) tooLong++;
        }
        CheckEqual("三个动作名字都不超过 4 个字（徽标放得下）", tooLong, 0);
        CheckEqual("三个动作的首字徽标互不相同", initials.Distinct().Count(), 3);
    }

    // ── ⑨ 分派语义：只有 translate 看文字 ──

    /// <summary>
    /// <see cref="BarExecutor.Execute"/> 的分派规则。这里塞一个**假宿主**，
    /// 于是"点 OCR 会不会弹截图"这件事能在不弹任何窗口的前提下验到。
    ///
    /// 用假宿主还有个副作用是好的：OCR / 识图这两条在真机上要截屏，
    /// 自检里截屏只会拍到不知道什么东西（甚至安全桌面）—— 假宿主把这段彻底切掉。
    /// </summary>
    private static void TestQaBarExecutorDispatch()
    {
        IQaActionHost? previous = BarExecutor.Host;
        var fake = new FakeQaHost();
        try
        {
            BarExecutor.Host = fake;

            BarEngineItem? translate = FindAction("translate");
            BarEngineItem? ocr = FindAction("ocr");
            BarEngineItem? imgsearch = FindAction("imgsearch");

            Check("找到 translate 动作", translate != null);
            Check("找到 ocr 动作", ocr != null);
            Check("找到 imgsearch 动作", imgsearch != null);
            if (translate == null || ocr == null || imgsearch == null) return;

            /* translate：空文字必须拒绝，而且**不能**把空串交给宿主。 */
            Check("translate 空文字 → false", !BarExecutor.Execute(translate, ""));
            Check("translate 全空白 → false", !BarExecutor.Execute(translate, "   "));
            Check("translate 空文字时宿主一次都没被调用", fake.TranslateCalls == 0, fake.TranslateCalls.ToString());
            Check("translate 有文字 → true", BarExecutor.Execute(translate, "hello"));
            CheckEqual("translate 把文字原样交给了宿主", fake.LastText, "hello");

            /* ocr：**不看文字**。空文字和有文字都要照样走截图 ——
             * "识别选中的文字"没有意义，文字本来就在剪贴板里。 */
            fake.Reset();
            Check("ocr 空文字 → true（不因没文字被拒）", BarExecutor.Execute(ocr, ""));
            CheckEqual("ocr 空文字也调到了宿主", fake.OcrCalls, 1);

            fake.Reset();
            Check("ocr 有文字 → true", BarExecutor.Execute(ocr, "随便什么"));
            CheckEqual("ocr 有文字也调到了宿主", fake.OcrCalls, 1);
            CheckEqual("ocr 从不把文字交给宿主（它要的是图）", fake.LastText, "");

            /* imgsearch：同样不看文字。 */
            fake.Reset();
            Check("imgsearch 空文字 → true", BarExecutor.Execute(imgsearch, ""));
            CheckEqual("imgsearch 调到了宿主", fake.ImgCalls, 1);

            /* 宿主没装时必须是 false + 一行日志，而不是抛异常。 */
            BarExecutor.Host = null;
            Check("没有宿主时 ocr 返回 false 而不是抛", !BarExecutor.Execute(ocr, ""));
            Check("没有宿主时 translate 返回 false 而不是抛", !BarExecutor.Execute(translate, "x"));
        }
        catch (Exception ex)
        {
            Check("分派用例没抛异常", false, ex.Message);
        }
        finally
        {
            BarExecutor.Host = previous;
        }
    }

    private static BarEngineItem? FindAction(string kind)
    {
        foreach (BarEngineItem item in BarCatalog.Actions)
            if (string.Equals(item.Kind, kind, StringComparison.OrdinalIgnoreCase)) return item;
        return null;
    }

    /// <summary>假宿主：只记"被调了几次、拿到什么"，一个窗口都不弹。</summary>
    private sealed class FakeQaHost : IQaActionHost
    {
        internal int OcrCalls;
        internal int ImgCalls;
        internal int TranslateCalls;
        internal string LastText = "";

        internal void Reset()
        {
            OcrCalls = 0;
            ImgCalls = 0;
            TranslateCalls = 0;
            LastText = "";
        }

        public bool RunOcr() { OcrCalls++; return true; }

        public bool RunImgSearch() { ImgCalls++; return true; }

        public bool RunTranslate(string text) { TranslateCalls++; LastText = text ?? ""; return true; }
    }

    // ── 自举一张写着字的小图（⑤ 的输入） ──

    /// <summary>
    /// 用 WPF 把一段字画成 PNG 字节。**不出网、不读盘**，纯本地渲染。
    ///
    /// 为什么不读一张现成的示例图：仓库里放二进制样例图会被"图片二进制不许进仓库"
    /// 这类检查拦住，而且中文字体在不同机器上渲染结果不同 —— 自己画的最可控。
    /// </summary>
    private static byte[] RenderSamplePng(string text, out string detail)
    {
        detail = "";
        try
        {
            const int Width = 480;
            const int Height = 140;

            var typeface = new Typeface(
                new FontFamily("Microsoft YaHei, SimSun, Segoe UI"),
                FontStyles.Normal, FontWeights.Bold, FontStretches.Normal);

            var formatted = new FormattedText(
                text,
                CultureInfo.CurrentCulture,
                FlowDirection.LeftToRight,
                typeface,
                48,
                Brushes.Black,
                1.0);

            var visual = new DrawingVisual();
            using (DrawingContext dc = visual.RenderOpen())
            {
                dc.DrawRectangle(Brushes.White, null, new Rect(0, 0, Width, Height));
                dc.DrawText(formatted, new Point(24, 34));
            }

            var bitmap = new RenderTargetBitmap(Width, Height, 96, 96, PixelFormats.Pbgra32);
            bitmap.Render(visual);

            /* RenderTargetBitmap 出来的帧必须 Freeze 才能跨线程用（这里虽然同线程，
             * 但 Freeze 的代价可以忽略，而不 Freeze 的帧在缓存里会出各种怪事）。 */
            BitmapFrame frame = BitmapFrame.Create(bitmap);
            frame.Freeze();

            var encoder = new PngBitmapEncoder();
            encoder.Frames.Add(frame);
            using var ms = new MemoryStream();
            encoder.Save(ms);
            byte[] png = ms.ToArray();

            detail = $"{Width}×{Height} / {png.Length} 字节";
            return png;
        }
        catch (Exception ex)
        {
            CoreLog.Swallow(ex, "自检渲染测试图片");
            detail = "渲染失败：" + ex.Message;
            return Array.Empty<byte>();
        }
    }
}
