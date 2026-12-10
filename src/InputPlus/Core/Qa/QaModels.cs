using System.Collections.Generic;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace InputPlus.Core.Qa;

/// <summary>
/// ipqa.dll 的 JSON 线上形状：请求 DTO + 返回信封 + 引擎注册表条目。
///
/// ⚠ **这里的每一个字段名都必须与 Rust 侧逐字对齐**，而 Rust 的 <c>serde</c> 默认
/// 是 <c>snake_case</c>，C# 的 <c>JsonSerializer</c> 默认是 <c>PascalCase</c>。
/// 不加 <see cref="JsonPropertyNameAttribute"/> 的话，序列化出来是
/// <c>{"Engine":"","TimeoutSecs":60}</c>，Rust 那边 <c>#[serde(default)]</c> 会把它们
/// 全部当成"没给"、统统吃默认值 —— 于是 <c>engine</c> 是空串，
/// <c>ipqa_ocr</c> 返回「没有指定识别引擎」，而 C# 代码里明明填了引擎。
/// 这种 bug 不报错、不抛异常，只表现为"请求参数没生效"，极难查。
/// 所以：**新增字段一律显式标注**，并让 <c>SelfTest.Qa</c> 断言序列化结果
/// 字面上含有 <c>"timeout_secs":</c>。
///
/// 反向（读回来）同样受限：<c>QaJson.Options</c> 开了
/// <see cref="JsonSerializerOptions.PropertyNameCaseInsensitive"/>，
/// 但注册表里 <c>need_key</c> 这种下划线字段仍然必须显式标注，否则读不到。
/// </summary>
internal static class QaJson
{
    /// <summary>
    /// 序列化请求用的选项。
    ///
    /// <c>DefaultIgnoreCondition = Never</c>（默认值，这里写出来是为了明确意图）：
    /// 字段**一个都不许省**。省了就等于让 Rust 去吃默认值，而"我们以为传了、
    /// 其实没传"正是本文件最怕的那种静默错误。
    /// </summary>
    internal static readonly JsonSerializerOptions Options = new()
    {
        PropertyNameCaseInsensitive = true,
        WriteIndented = false,
        DefaultIgnoreCondition = JsonIgnoreCondition.Never,
    };

    internal static string ToJson<T>(T value) => JsonSerializer.Serialize(value, Options);
}

/// <summary>
/// 识别请求，与 Rust 的 <c>OcrReq</c> 一一对应。
/// <c>windows</c> / <c>wechat</c> 是本地引擎，<c>key</c> / <c>secret</c> 留空即可。
/// </summary>
public sealed class OcrReq
{
    /// <summary>引擎 id（来自 <c>ipqa_ocr_engines</c> 的 <c>id</c>）。空串会被 Rust 判成"没指定引擎"。</summary>
    [JsonPropertyName("engine")] public string Engine { get; set; } = "";

    /// <summary>API Key / SecretId / 应用 ID / Bearer token。</summary>
    [JsonPropertyName("key")] public string Key { get; set; } = "";

    /// <summary>副凭据（百度 Secret Key / 腾讯 SecretKey / 有道应用密钥）。</summary>
    [JsonPropertyName("secret")] public string Secret { get; set; } = "";

    /// <summary>OpenAI 兼容接口的 base_url（空 = 用注册表预置值）。</summary>
    [JsonPropertyName("base")] public string Base { get; set; } = "";

    /// <summary>视觉模型名（空 = 用注册表预置值）。</summary>
    [JsonPropertyName("model")] public string Model { get; set; } = "";

    /// <summary>语言档位。<c>auto</c> / 空 → 百度通道归一成 <c>CHN_ENG</c>。</summary>
    [JsonPropertyName("lang")] public string Lang { get; set; } = "auto";

    /// <summary>百度通道要「高精度版」（true）还是「标准版」。</summary>
    [JsonPropertyName("accurate")] public bool Accurate { get; set; } = true;

    /// <summary>单次请求超时（秒）。Rust 侧会 clamp 到 5~60，这里先夹一遍免得日志里出现 9999。</summary>
    [JsonPropertyName("timeout_secs")] public ulong TimeoutSecs { get; set; } = 60;
}

/// <summary>翻译请求，与 Rust 的 <c>TransReq</c> 一一对应。</summary>
public sealed class TransReq
{
    [JsonPropertyName("engine")] public string Engine { get; set; } = "";

    [JsonPropertyName("key")] public string Key { get; set; } = "";

    [JsonPropertyName("secret")] public string Secret { get; set; } = "";

    [JsonPropertyName("base")] public string Base { get; set; } = "";

    [JsonPropertyName("model")] public string Model { get; set; } = "";

    /// <summary>目标语言代码（<c>zh</c> / <c>en</c> / <c>ja</c> …，也认中文名）。</summary>
    [JsonPropertyName("to")] public string To { get; set; } = "zh";

    /// <summary>
    /// 源语言。**恒为 <c>auto</c>**：各家接口现在都只有自动检测，Rust 收下这个字段但不使用。
    /// 留在 ABI 里是为了请求形状稳定，将来真要指定源语言时不用改两端。
    /// </summary>
    [JsonPropertyName("from")] public string From { get; set; } = "auto";
}

/// <summary>识图请求，与 Rust 的 <c>ImgReq</c> 一一对应。</summary>
public sealed class ImgReq
{
    [JsonPropertyName("engine")] public string Engine { get; set; } = "";

    /// <summary>
    /// 公网图片地址。**只对 <c>yandex-url</c> / <c>tracemoe-url</c> 有意义**，其余引擎忽略。
    ///
    /// 这两家要的是"浏览器能自己下载到的 URL"，我们没有图床、也不会替用户把图传到公网，
    /// 所以界面上把这两家标灰（见 <c>QaEngineInfo.CanUseWithLocalFile</c>）。
    /// </summary>
    [JsonPropertyName("url")] public string Url { get; set; } = "";
}

/// <summary>
/// 一个引擎的注册信息（识别 / 翻译 / 识图三张注册表共用一个形状）。
/// 字段名照抄 <c>src/ipqa/src/lib.rs</c> 的 <c>*_engines_json()</c>。
/// </summary>
public sealed class QaEngineInfo
{
    [JsonPropertyName("id")] public string Id { get; set; } = "";

    [JsonPropertyName("name")] public string Name { get; set; } = "";

    /// <summary>
    /// 识别/翻译是"通道类型"（<c>local</c> / <c>baidu</c> / <c>openai</c> …）；
    /// 识图是"走法"（<c>upload</c> / <c>page</c> / <c>url</c>）。**两边语义不同**，别混。
    /// </summary>
    [JsonPropertyName("kind")] public string Kind { get; set; } = "";

    [JsonPropertyName("signup")] public string Signup { get; set; } = "";

    [JsonPropertyName("docs")] public string Docs { get; set; } = "";

    [JsonPropertyName("need_key")] public bool NeedKey { get; set; }

    [JsonPropertyName("need_secret")] public bool NeedSecret { get; set; }

    [JsonPropertyName("need_model")] public bool NeedModel { get; set; }

    [JsonPropertyName("need_base")] public bool NeedBase { get; set; }

    [JsonPropertyName("default_base")] public string DefaultBase { get; set; } = "";

    [JsonPropertyName("default_model")] public string DefaultModel { get; set; } = "";

    [JsonPropertyName("note")] public string Note { get; set; } = "";

    /// <summary>识图专用：这一家要不要一张临时图落盘（浏览器只吃原生文件框的那几家）。</summary>
    [JsonPropertyName("needs_file_pick")] public bool NeedsFilePick { get; set; }

    /// <summary>识图专用：能不能真上传（false = 只会打开页面，界面不该承诺"直接出结果"）。</summary>
    [JsonPropertyName("can_upload")] public bool CanUpload { get; set; }

    /// <summary>不用填任何凭据就能跑（本地识别两家就是这种）。</summary>
    [JsonIgnore] public bool NeedsNothing => !NeedKey && !NeedSecret;

    /// <summary>
    /// 能不能吃"本地截图"。只有 <c>kind == "url"</c>（yandex-url / tracemoe-url）
    /// 不吃本地文件 —— 它们要的是公网地址。
    /// </summary>
    [JsonIgnore]
    public bool CanUseWithLocalFile
        => !string.Equals(Kind, "url", System.StringComparison.OrdinalIgnoreCase);

    public override string ToString() => Name.Length > 0 ? Name : Id;
}

/// <summary>
/// 返回信封 <c>{"ok":true,"data":…}</c> / <c>{"ok":false,"error":"人话"}</c> 的解析结果。
///
/// 为什么自己解析而不让 <c>JsonSerializer</c> 直接反序列化到泛型：
/// 信封的 <c>data</c> 是**三种完全不同的形状**（对象 / 字符串 / 数组），
/// 用泛型反序列化就得为每种组合写一个信封类；而 <see cref="System.Text.Json.JsonElement"/>
/// 已经能表达任意形状，且**不需要正则、不需要 IndexOf 抠字段**
/// （那两种写法碰到 JSON 里的转义引号、嵌套引号就会错，而且错得很安静）。
/// </summary>
internal readonly struct QaReply
{
    private QaReply(bool ok, string error, JsonElement data)
    {
        Ok = ok;
        Error = error;
        Data = data;
    }

    /// <summary>dll 说成功了没有。</summary>
    internal bool Ok { get; }

    /// <summary>失败时的人话（Rust 侧直接给中文）；成功时为空串。</summary>
    internal string Error { get; }

    /// <summary>成功时的 <c>data</c>；失败时是 <see cref="JsonValueKind.Undefined"/>。</summary>
    internal JsonElement Data { get; }

    /// <summary>构造一个"本地就失败了"的回复（dll 缺失、JSON 坏了都走这里）。</summary>
    internal static QaReply Fail(string error) => new(false, error, default);

    /// <summary>构造一个成功回复（自检里伪造注册表用）。</summary>
    internal static QaReply Success(JsonElement data) => new(true, "", data);

    /// <summary>
    /// 解析信封。
    ///
    /// 三种"坏回复"都必须落到 <see cref="Ok"/>=false 而不是抛：
    /// 空串、不是 JSON、是 JSON 但没有 <c>ok</c> 字段。dll 的 <c>guarded()</c> 保证
    /// 失败也给 JSON，但"保证"只写在它那边的注释里，这里自己再兜一次。
    /// </summary>
    internal static QaReply Parse(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return Fail("ipqa 返回了空串");

        try
        {
            using JsonDocument doc = JsonDocument.Parse(raw);
            JsonElement root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
            {
                return Fail("ipqa 返回的不是 JSON 对象：" + Shorten(raw));
            }

            /* `ok` 可能是 true / false，也可能因为 Rust 侧将来改名而消失 ——
             * 用 TryGetProperty 而不是 GetProperty（后者找不到会抛 KeyNotFound）。 */
            bool ok = root.TryGetProperty("ok", out JsonElement okEl)
                      && okEl.ValueKind == JsonValueKind.True;

            if (!ok)
            {
                string error = root.TryGetProperty("error", out JsonElement errEl)
                               && errEl.ValueKind == JsonValueKind.String
                    ? errEl.GetString() ?? ""
                    : "";
                if (error.Length == 0) error = "ipqa 没有给出失败原因：" + Shorten(raw);
                return Fail(error);
            }

            /* Clone() 是必须的：doc 出了 using 就被 Dispose，
             * 那时候 JsonElement 指向的内存已经无效，再读会抛 ObjectDisposedException。 */
            JsonElement data = root.TryGetProperty("data", out JsonElement dataEl)
                ? dataEl.Clone()
                : default;
            return Success(data);
        }
        catch (JsonException)
        {
            /* 不是 JSON：这种情况最可能是 dll 版本不匹配（老版本导出的形状不对），
             * 把原文截一段记下来，比一句"解析失败"有用得多。 */
            return Fail("ipqa 返回的内容不是合法 JSON：" + Shorten(raw));
        }
    }

    /// <summary>data 是不是一个对象（判断"该有的字段在不在"之前先看类型）。</summary>
    internal bool DataIsObject => Ok && Data.ValueKind == JsonValueKind.Object;

    /// <summary>data 是不是一个数组（注册表就是数组）。</summary>
    internal bool DataIsArray => Ok && Data.ValueKind == JsonValueKind.Array;

    /// <summary>从 data 对象里取一个字符串字段（不存在/类型不对 → 空串）。</summary>
    internal string GetString(string name)
    {
        if (!DataIsObject) return "";
        return Data.TryGetProperty(name, out JsonElement el) && el.ValueKind == JsonValueKind.String
            ? el.GetString() ?? ""
            : "";
    }

    /// <summary>
    /// 从 data 对象里取一个整数字段（不存在/类型不对 → 0）。
    ///
    /// 为什么不直接 <c>GetProperty(...).GetInt32()</c>：那两个都会抛
    /// （`KeyNotFoundException` / `InvalidOperationException`），而这里的所有调用点
    /// 都是"dll 少给了一个字段"这种**版本不匹配**场景 —— 那种场景应当降级成 0 让人看见
    /// （"count 是 0" 一眼就知道不对），而不是让整条链路抛到界面上。
    /// 用 `TryGetInt32` 而不是 `TryGetProperty` + `GetInt32`：前者对
    /// `1.0` / `"1"` 这类"看着像数字但不是 int"的值直接给 false，不会静默截断。
    /// </summary>
    internal int GetInt(string name)
    {
        if (!DataIsObject) return 0;
        return Data.TryGetProperty(name, out JsonElement el) && el.TryGetInt32(out int value) ? value : 0;
    }

    private static string Shorten(string raw)
        => raw.Length <= 200 ? raw : raw[..200] + "…";
}

/// <summary>
/// 一次识别的结果。失败时 <see cref="Error"/> 是**给人看的中文**
/// （Rust 侧直接给，例如「「百度云」需要填 API Key」），界面原样显示、不加前缀。
/// </summary>
public sealed class OcrOutcome
{
    public bool Ok { get; init; }
    public string Error { get; init; } = "";

    /// <summary>识别出来的文字（成功时）。</summary>
    public string Text { get; init; } = "";

    /// <summary>引擎 **id**（<c>baidu</c> / <c>windows</c> …）—— 程序用。</summary>
    public string EngineId { get; init; } = "";

    /// <summary>引擎**显示名**（<c>百度云</c> / <c>本地识别</c>）—— 界面那行标注用它。</summary>
    public string EngineName { get; init; } = "";

    /// <summary>失败的快捷构造。</summary>
    public static OcrOutcome Fail(string error) => new() { Ok = false, Error = error };
}

/// <summary>一次翻译的结果。<c>data</c> 只有 <c>text</c>。</summary>
public sealed class TransOutcome
{
    public bool Ok { get; init; }
    public string Error { get; init; } = "";
    public string Text { get; init; } = "";

    public static TransOutcome Fail(string error) => new() { Ok = false, Error = error };
}

/// <summary>
/// 一次识图的结果。<c>data</c> 是 <c>{"url":…}</c>，AI 类引擎额外给 <c>{"file":…}</c>。
/// </summary>
public sealed class ImgOutcome
{
    public bool Ok { get; init; }
    public string Error { get; init; } = "";

    /// <summary>要在浏览器里打开的地址。</summary>
    public string Url { get; init; } = "";

    /// <summary>落盘的临时截图路径（AI 类引擎才有，空串 = 没有）。</summary>
    public string File { get; init; } = "";

    public static ImgOutcome Fail(string error) => new() { Ok = false, Error = error };
}

/// <summary>
/// 一次二维码**解码**的结果（<c>ipqa_qr_decode</c>，v1.8.4）。
///
/// 为什么需要它：<see cref="QrCode"/> 那边只生成不解码，于是自检只能钉 PNG 的形状
/// （签名、模块数 4v+17、1200/1201 边界）—— 那些都是"生成器没崩"的证据，
/// **一条都不证明这张图真的能扫出来**。最典型的漏网错误是编码参数退化成
/// ISO-8859-1：中文被换成 <c>?</c>，PNG 完全合法、模块数完全合法，扫出来却是问号。
/// 有了这条，判据变成"编进去什么、解出来就是什么"。
/// </summary>
public sealed class QrDecodeOutcome
{
    public bool Ok { get; init; }

    /// <summary>失败时的人话（Rust 侧直接给中文，界面原样显示、不加前缀）。</summary>
    public string Error { get; init; } = "";

    /// <summary>
    /// 解出来的文字（成功时）。与 <see cref="QrCode.Encode"/> 编进去的**逐字相同** ——
    /// 包括尾部换行：实测 rqrr 不补换行，所以 Rust 侧也没做 trim（剪了就是篡改用户内容）。
    /// </summary>
    public string Text { get; init; } = "";

    /// <summary>
    /// **真正解出来**的二维码个数（不是候选框数量 —— 误检的候选框会被丢掉）。
    /// 一张图里并排放两个码时是 2，<see cref="Text"/> 给的是第一个。
    /// </summary>
    public int Count { get; init; }

    public static QrDecodeOutcome Fail(string error) => new() { Ok = false, Error = error };
}

/// <summary>
/// <c>ipqa_qa_import</c> 的结果：Quick Achieve 那边解出来的明文配置 + 两个目录。
///
/// <see cref="Config"/> 是**原样的 122 键 JSON 对象**，取值由 <c>QaImport</c> 按名字拿 ——
/// 这里不做逐字段强类型化，因为 QA 那边的键会随它自己的版本变，
/// 强类型化之后多一个键就反序列化失败，而"读不到某个键"应当是"用默认值"而不是"整份导入失败"。
/// </summary>
public sealed class QaImportData
{
    public bool Ok { get; init; }
    public string Error { get; init; } = "";

    /// <summary>QA 的 config.json 是不是加了备份密码（只报"有/没有"，**不含任何密码值**）。</summary>
    public bool HasPassword { get; init; }

    /// <summary>QA 的用户图标目录（用户自己换过的那些 png）。</summary>
    public string IconsDir { get; init; } = "";

    /// <summary>QA 的微信 OCR 组件目录（<c>WeChatOCR.exe</c> + <c>mmmojo_64.dll</c> + <c>Model</c>）。</summary>
    public string WechatOcrDir { get; init; } = "";

    /// <summary>整份明文配置。取值统一走 <see cref="Str"/> / <see cref="Map"/>。</summary>
    public JsonElement Config { get; init; }

    public static QaImportData Fail(string error) => new() { Ok = false, Error = error };

    /// <summary>取一个字符串键（不存在 / 类型不对 → 空串）。</summary>
    public string Str(string key)
    {
        if (Config.ValueKind != JsonValueKind.Object) return "";
        return Config.TryGetProperty(key, out JsonElement el) && el.ValueKind == JsonValueKind.String
            ? el.GetString() ?? ""
            : "";
    }

    /// <summary>
    /// 取一个"引擎 id → 值"的字典（QA 把凭据按引擎 id 分桶存）。
    ///
    /// 两种形状都认：对象 <c>{"baidu":"xxx"}</c> 与数组 <c>[{"id":"baidu","value":"xxx"}]</c> ——
    /// QA 历史版本里两种都出现过，只认一种就会在某个旧版本上"迁移成功但凭据是空的"。
    /// 空值/空白值**不放进结果**（那等于没填，放进去会让界面显示"已配置"）。
    /// </summary>
    public Dictionary<string, string> Map(string key)
    {
        var result = new Dictionary<string, string>(System.StringComparer.OrdinalIgnoreCase);
        if (Config.ValueKind != JsonValueKind.Object) return result;
        if (!Config.TryGetProperty(key, out JsonElement el)) return result;

        if (el.ValueKind == JsonValueKind.Object)
        {
            foreach (JsonProperty prop in el.EnumerateObject())
            {
                string value = prop.Value.ValueKind == JsonValueKind.String
                    ? prop.Value.GetString() ?? ""
                    : "";
                if (value.Trim().Length > 0) result[prop.Name] = value;
            }
            return result;
        }

        if (el.ValueKind == JsonValueKind.Array)
        {
            foreach (JsonElement row in el.EnumerateArray())
            {
                if (row.ValueKind != JsonValueKind.Object) continue;
                string id = row.TryGetProperty("id", out JsonElement idEl) && idEl.ValueKind == JsonValueKind.String
                    ? idEl.GetString() ?? ""
                    : "";
                string value = row.TryGetProperty("value", out JsonElement vEl) && vEl.ValueKind == JsonValueKind.String
                    ? vEl.GetString() ?? ""
                    : "";
                if (id.Length > 0 && value.Trim().Length > 0) result[id] = value;
            }
        }
        return result;
    }

    /// <summary>配置里有没有这个键（用来判断"取不到就保留默认值"）。</summary>
    public bool Has(string key)
        => Config.ValueKind == JsonValueKind.Object && Config.TryGetProperty(key, out _);
}
