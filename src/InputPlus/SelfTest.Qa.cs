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

            /* 第四种环境差异：引擎**一个词都没认出**（"这块区域里没有识别到文字"）。
             * 托管 runner（Windows Server 2022）上就是这条：Windows.Media.Ocr 在那种
             * 镜像里对任何图都返回空结果。它到底是"这台机器没有 OCR"还是"我们传错了"，
             * 用一个**更简单、更大号、纯英文**的样本再探一次就能分开：
             *   · 英文样本也空 → 这台机器就是不出字（没有可用 OCR 引擎）→ SKIP；
             *   · 英文能出字、中文空 → 缺中文语言包 → SKIP。
             * 两种都写清原因，报告里一眼能看出不是我们的链路坏了。
             * 真正还会红的是**别的**错误串（超时、dll 报错、崩溃）—— 那些一律落回下面的 Check。 */
            if (error.Contains("没有识别到文字", StringComparison.Ordinal))
            {
                byte[] probePng = RenderSamplePng("TEST 123", out _);
                OcrOutcome probe = QaNative.Ocr(probePng, new OcrReq
                {
                    Engine = "windows",
                    Lang = "en",
                    Accurate = false,
                    TimeoutSecs = 15,
                });
                bool engineSaysNothing = !probe.Ok && (probe.Error ?? "").Contains("没有识别到文字", StringComparison.Ordinal);
                if (engineSaysNothing)
                {
                    Skip("端到端识别", "跳过原因：这台机器的 Windows OCR 连大号英文样本都认不出（没有任何可用 OCR 引擎）—— " + error);
                }
                else
                {
                    Skip("端到端识别", "跳过原因：缺中文 OCR 语言包（英文样本能认出来）—— " + error);
                }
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

    // ── ⑤.5 二维码：编进去什么、解出来就是什么 ──

    /// <summary>
    /// 二维码**往返**（v1.8.4）。
    ///
    /// ## 为什么非要有这一条
    ///
    /// <see cref="TestQaQrCode"/> 只钉**形状**：PNG 签名、模块数满足 `4v+17`、
    /// 1200 能过 1201 不能过、每模块像素数被夹。这些全是"生成器没崩"的证据，
    /// **一条都不证明这张图真的能扫出来** —— 而 <see cref="QrCode"/> 的注释自己就写着
    /// "只生成、不解码"。
    ///
    /// 最典型的漏网错误是编码参数退化：`forceUtf8: false` 时 QRCoder 按 ISO-8859-1 编，
    /// 中文被替换成 `'?'`。那一刻 PNG 完全合法、模块数完全合法、1200/1201 边界照样对，
    /// **形状断言全绿**，而用户扫出来是一串问号。只有"解回来比对"能抓住它。
    ///
    /// ## 三个正例分别钉什么
    ///
    ///   · URL（纯 ASCII + 大小写混合）—— 最短路径，验证基本编码；
    ///   · 中文 —— 钉 `forceUtf8: true`。中文若走 ISO-8859-1 会变成 `?`，
    ///     全等比对当场红；
    ///   · 约 600 字的长文本 —— 钉"版本升高之后仍然解得回来"。短文本走的是
    ///     版本 2~3，长文本会跳到 20 以上，那一段的分块/交织逻辑与短文本不是同一条。
    ///
    /// ## 两条反例分别钉什么
    ///
    ///   · 一张**画着字、没有码**的图（复用 OCR 那条的自举图）—— 证明"不是二维码时
    ///     给的是人话，不是崩溃"；
    ///   · 空数组 / 1×1 PNG —— 证明"输入坏到不能更坏"时也只给 `Ok=false`。
    ///     这两条都**不抛**：解码在 Rust 侧、套着 `guarded()`，panic 也会变成一句人话。
    /// </summary>
    private static void TestQaQrRoundTrip()
    {
        if (!QaNative.Available)
        {
            Skip("二维码往返", "跳过原因：ipqa.dll 不可用 —— " + QaNative.StatusText);
            return;
        }

        /* 一条正例的完整闭环。抽成本地函数是为了让"三个正例走的是**同一条**判据"
         * 这件事写在代码里 —— 复制三遍的话，将来改判据必然漏掉一条。 */
        void RoundTrip(string label, string text)
        {
            byte[]? png = QrCode.Encode(text, out string encodeError, out int modules);
            Check($"二维码往返：{label} 生成成功",
                png != null && png.Length > 0,
                encodeError.Length > 0 ? encodeError : "生成了空字节");
            if (png == null || png.Length == 0) return;

            /* 生成这一侧的形状先钉一次：解不出来时能立刻分清是"编码坏了"还是
             * "解码坏了"。只判 4 字节签名就够 —— 模块数的那些形状断言在
             * TestQaQrCode 里已经钉过了，这里不重复。 */
            Check($"二维码往返：{label} 是 PNG（89 50 4E 47）",
                png.Length > 8 && png[0] == 0x89 && png[1] == 0x50 && png[2] == 0x4E && png[3] == 0x47,
                "前 4 字节不是 PNG 签名");

            QrDecodeOutcome decoded = QaNative.QrDecode(png);
            Check($"二维码往返：{label} 解得开", decoded.Ok,
                decoded.Error.Length > 0 ? decoded.Error : "Ok=false 且没有错误串");

            /* ★ 核心判据：**全等**，不是"包含"、不是"长度差不多"。
             * 中文变问号、末尾多一个换行、编码被截断，这三种错都只有全等能抓住。 */
            Check($"二维码往返：{label} 解出来的文字与编进去的完全一致",
                decoded.Ok && string.Equals(decoded.Text, text, StringComparison.Ordinal),
                decoded.Ok
                    ? $"期望 {text.Length} 字 / 实际 {decoded.Text.Length} 字"
                      + $"（首个不同位置 {FirstDiff(text, decoded.Text)}）"
                    : decoded.Error);

            Check($"二维码往返：{label} 只数出一个二维码", decoded.Ok && decoded.Count == 1,
                decoded.Ok ? "count=" + decoded.Count : decoded.Error);

            /* 模块数是给人看的诊断信息，不进判据 —— 但解不开时这一行能省一轮排查。 */
            if (!decoded.Ok)
                CoreLog.Warn($"二维码往返失败：{label} / {modules} 模块 / {png.Length} 字节 / {decoded.Error}");
        }

        RoundTrip("URL", "https://github.com/QQQOrange/Input-Plus");
        RoundTrip("中文", "中文二维码：识别这段文字");

        /* 约 600 字：拼接生成，别超 1200（超了生成侧会按设计拒绝，那就测不到解码了）。
         * 刻意做成"少量中文 + 大量 ASCII"：纯 600 汉字是 1800 字节，会把版本推到 40，
         * 而这一条要验的是"版本升高之后仍然解得回来"，不是"最大容量"——
         * 最大容量由 TestQaQrCode 的 1200/1201 边界管。 */
        var longText = new StringBuilder();
        for (int i = 0; longText.Length < 600; i++)
        {
            longText.Append("seg-").Append(i).Append(": 二维码往返 round-trip 校验。");
        }
        string longBody = longText.ToString();
        Check("二维码往返：长文本样本约 600 字且没超上限",
            longBody.Length >= 600 && longBody.Length <= QrCode.MaxChars, longBody.Length + " 字");
        RoundTrip("长文本", longBody);

        /* ── 反例 1：一张画着字、**没有码**的图 ──
         * 直接复用 OCR 那条的自举图（480×140 白底黑字）。
         * 它是一张完全合法的 PNG，所以走的正是"图能解开但没找到码"那条分支 ——
         * 现实里用户拖进来一张普通截图走的就是这条，最该保证的是"给人话、不崩"。 */
        byte[] noQr = RenderSamplePng("测试文字", out string noQrDetail);
        Check("二维码反例：自举图渲染出来了", noQr.Length > 0, noQrDetail);
        if (noQr.Length > 0)
        {
            QrDecodeOutcome noQrResult = QaNative.QrDecode(noQr);
            Check("二维码反例：图里没有码时 Ok=false", !noQrResult.Ok,
                "Ok=" + noQrResult.Ok + " / Text=" + noQrResult.Text.Length + " 字");
            Check("二维码反例：没有码时给的是人话（错误串非空）",
                noQrResult.Error.Length > 0, "错误串是空的 —— 用户会看到一条没有任何原因的失败");
            Check("二维码反例：没有码时 Count 是 0", noQrResult.Count == 0, noQrResult.Count.ToString());
        }

        /* ── 反例 2：空数组 ──
         * 这一条走的是 C# 侧的入口闸（"没有图片内容"），**不经过 dll** ——
         * 但正是"调用方传了个空数组"这种最常见的手滑，必须有确定行为。 */
        QrDecodeOutcome emptyBytes = QaNative.QrDecode(Array.Empty<byte>());
        Check("二维码反例：空数组 Ok=false 且不抛", !emptyBytes.Ok && emptyBytes.Error.Length > 0,
            "Ok=" + emptyBytes.Ok + " / " + emptyBytes.Error);

        /* ── 反例 3：1×1 PNG ──
         * 合法的 PNG，但小到不可能有定位图案。这一条才真的进到 Rust 侧：
         * `image` 解得开 → `detect_grids` 返回空 → "图里没有识别到二维码"。
         * 它钉的是"极小图不许 panic、也不许报成功"。 */
        byte[] onePixel = RenderSolidPng(1, 1, out string onePixelDetail);
        Check("二维码反例：1×1 PNG 渲染出来了", onePixel.Length > 0, onePixelDetail);
        if (onePixel.Length > 0)
        {
            QrDecodeOutcome tiny = QaNative.QrDecode(onePixel);
            Check("二维码反例：1×1 PNG 解不出码且不抛",
                !tiny.Ok && tiny.Error.Length > 0,
                "Ok=" + tiny.Ok + " / " + tiny.Error);
        }
    }

    /// <summary>两个串第一个不同的下标（全等时返回 -1）。失败 detail 里用它定位差在哪。</summary>
    private static int FirstDiff(string expected, string actual)
    {
        int n = Math.Min(expected.Length, actual.Length);
        for (int i = 0; i < n; i++)
        {
            if (expected[i] != actual[i]) return i;
        }
        return expected.Length == actual.Length ? -1 : n;
    }

    /// <summary>画一张纯白的 <paramref name="width"/>×<paramref name="height"/> PNG。</summary>
    private static byte[] RenderSolidPng(int width, int height, out string detail)
    {
        detail = "";
        try
        {
            var visual = new DrawingVisual();
            using (DrawingContext dc = visual.RenderOpen())
            {
                dc.DrawRectangle(Brushes.White, null, new Rect(0, 0, width, height));
            }

            var bitmap = new RenderTargetBitmap(width, height, 96, 96, PixelFormats.Pbgra32);
            bitmap.Render(visual);
            BitmapFrame frame = BitmapFrame.Create(bitmap);
            frame.Freeze();

            var encoder = new PngBitmapEncoder();
            encoder.Frames.Add(frame);
            using var ms = new MemoryStream();
            encoder.Save(ms);
            byte[] png = ms.ToArray();
            detail = $"{width}×{height} / {png.Length} 字节";
            return png;
        }
        catch (Exception ex)
        {
            CoreLog.Swallow(ex, "自检渲染纯色 PNG");
            detail = "渲染失败：" + ex.Message;
            return Array.Empty<byte>();
        }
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

            /* 成功启动后必须报一次「已使用：某功能」——传的是**功能名**，
             * 不是拼好的整句（拼句归 FeatureNotifier，那里单独验）。
             * 这条如果丢了，症状就是"点了识别，右下角什么都不出现"，
             * 而动作本身是成功的，用户会以为点空了。 */
            CheckEqual("imgsearch 成功后报了一次「已使用」", fake.NotifyCalls, 1);
            CheckEqual("报的功能名就是引擎名", fake.LastFeature, imgsearch.Name);

            /* 失败时**不许**报「已使用」：把"没做成"包装成"做成了"比不提示更糟。 */
            fake.Reset();
            Check("translate 空文字 → false", !BarExecutor.Execute(translate, ""));
            CheckEqual("失败时不报「已使用」", fake.NotifyCalls, 0);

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
        internal int NotifyCalls;
        internal int NotifyFailureCalls;
        internal string LastText = "";
        internal string LastFeature = "";
        internal string LastFailure = "";

        /// <summary>上一次 <see cref="RunOcr"/> 拿到的 peers（<c>null</c> = 没传，等价于"用全局"）。</summary>
        internal System.Collections.Generic.List<string>? LastPeers;

        internal void Reset()
        {
            OcrCalls = 0;
            ImgCalls = 0;
            TranslateCalls = 0;
            NotifyCalls = 0;
            NotifyFailureCalls = 0;
            LastText = "";
            LastFeature = "";
            LastFailure = "";
            LastPeers = null;
        }

        public bool RunOcr(System.Collections.Generic.IReadOnlyList<string>? peers = null)
        {
            OcrCalls++;
            LastPeers = peers == null
                ? null
                : new System.Collections.Generic.List<string>(peers);
            return true;
        }

        public bool RunImgSearch() { ImgCalls++; return true; }

        public bool RunTranslate(string text) { TranslateCalls++; LastText = text ?? ""; return true; }

        public void NotifyFeature(string feature) { NotifyCalls++; LastFeature = feature ?? ""; }

        public void NotifyFailure(string message) { NotifyFailureCalls++; LastFailure = message ?? ""; }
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
