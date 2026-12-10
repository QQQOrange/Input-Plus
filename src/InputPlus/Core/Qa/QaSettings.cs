using System;
using System.Collections.Generic;
using System.Text.Json.Serialization;

namespace InputPlus.Core.Qa;

/// <summary>
/// OCR / 翻译 / 识图的配置。挂在 <see cref="AppSettings.Qa"/> 上随 settings.json 一起存。
///
/// ⚠ 加字段之后**必须**同时改 <c>SettingsStore.CopyInto</c>（加一行 <c>target.Qa = copy.Qa;</c>）。
/// 那里是逐字段手写复制，漏一行就是"从备份恢复之后用户的全部 API Key 静默消失"——
/// 而这个症状在日志里完全看不出来，用户只会觉得"我明明填过"。
///
/// ## 凭据为什么不再加一层字段级加密
///
/// <c>SettingsStore</c> 已经把整份 settings.json 交给 <c>DataVault.Encrypt</c>
/// （见该文件里的写入/读取路径），文件在磁盘上本来就是密文。再加一层字段级加密
/// 只会在"vault 关闭"（用户没设启动密码）时多出一条解密分支，而那条分支一旦写错，
/// 表现是"凭据读出来是乱码"，比现在糟得多。
///
/// ## 凭据的**唯一**硬约束
///
/// **绝不把值写进日志、异常消息、ToString、标题栏、错误提示。**
/// 界面上只允许出现"已配置 / 未配置"这种存在性标记（见 <c>QaImport</c> 的 Masked 计数）。
/// 这个类刻意**不重写 <c>ToString()</c>** —— 默认实现只打印机类型名，永远安全；
/// 有人为了调试去写一个打印所有字段的 ToString，那才是泄漏的开始。
/// </summary>
public sealed class QaSettings
{
    // ── 识别（OCR） ──

    /// <summary>
    /// 识别引擎 id。默认 <c>windows</c>：本地识别、零凭据、装好系统语言包就能用。
    /// 换任何一家云端引擎都必须自带 Key，所以默认值选"不需要任何配置也能跑"的那个。
    /// </summary>
    public string OcrEngine { get; set; } = "windows";

    /// <summary>
    /// 一轮并行识别的**其它**引擎 id。结果窗顶部那条"多引擎状态条"靠它。
    /// 空 = 只跑 <see cref="OcrEngine"/> 一家（默认）。
    /// </summary>
    public List<string> OcrPeers { get; set; } = new();

    /// <summary>语言档位（<c>auto</c> / <c>chi_sim</c> …）。<c>auto</c> 交给各引擎自己判。</summary>
    public string OcrLang { get; set; } = "auto";

    /// <summary>百度通道要「高精度版」。其它引擎忽略这个字段。</summary>
    public bool OcrAccurate { get; set; } = true;

    /// <summary>单次识别超时（秒）。Rust 侧 clamp 到 5~60，这里先夹一遍免得日志里出现 9999。</summary>
    public int OcrTimeoutSecs { get; set; } = 60;

    /// <summary>按引擎 id 分桶的 API Key。键 = 注册表里的 <c>id</c>（<c>baidu</c> / <c>tencent</c> …）。</summary>
    public Dictionary<string, string> OcrKeys { get; set; } = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>按引擎 id 分桶的副凭据（百度 Secret Key / 腾讯 SecretKey / 有道应用密钥）。</summary>
    public Dictionary<string, string> OcrSecrets { get; set; } = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>按引擎 id 分桶的 base_url（OpenAI 兼容通道用）。</summary>
    public Dictionary<string, string> OcrBases { get; set; } = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>按引擎 id 分桶的视觉模型名（OpenAI 兼容通道用）。</summary>
    public Dictionary<string, string> OcrModels { get; set; } = new(StringComparer.OrdinalIgnoreCase);

    // ── 翻译 ──

    /// <summary>
    /// 翻译引擎 id。默认 <c>microsoft</c>：它是注册表里"免密可用"的那一档
    /// （走公开端点），没填任何 Key 也能先跑起来。
    /// </summary>
    public string TransEngine { get; set; } = "microsoft";

    /// <summary>目标语言（<c>zh</c> / <c>en</c> / <c>ja</c> / <c>ko</c> / <c>fr</c> / <c>de</c> / <c>ru</c> / <c>es</c>）。</summary>
    public string TransTo { get; set; } = "zh";

    public Dictionary<string, string> TransKeys { get; set; } = new(StringComparer.OrdinalIgnoreCase);

    public Dictionary<string, string> TransSecrets { get; set; } = new(StringComparer.OrdinalIgnoreCase);

    public Dictionary<string, string> TransBases { get; set; } = new(StringComparer.OrdinalIgnoreCase);

    public Dictionary<string, string> TransModels { get; set; } = new(StringComparer.OrdinalIgnoreCase);

    // ── 识图 ──

    /// <summary>识图引擎 id。默认 <c>google</c>：上传→跳转，不需要任何凭据。</summary>
    public string ImgSearchEngine { get; set; } = "google";

    /// <summary>
    /// 边界值兜底 + 空容器补齐。**只补不覆盖**（用户故意把 peers 清空是合法的）。
    /// </summary>
    public void EnsureDefaults()
    {
        OcrPeers ??= new List<string>();
        OcrKeys ??= new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        OcrSecrets ??= new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        OcrBases ??= new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        OcrModels ??= new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        TransKeys ??= new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        TransSecrets ??= new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        TransBases ??= new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        TransModels ??= new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

        if (string.IsNullOrWhiteSpace(OcrEngine)) OcrEngine = "windows";
        if (string.IsNullOrWhiteSpace(TransEngine)) TransEngine = "microsoft";
        if (string.IsNullOrWhiteSpace(ImgSearchEngine)) ImgSearchEngine = "google";
        if (string.IsNullOrWhiteSpace(OcrLang)) OcrLang = "auto";
        if (string.IsNullOrWhiteSpace(TransTo)) TransTo = "zh";

        /* 5~60 与 Rust 侧的 clamp 一致：这里夹一次，只是为了让设置页显示的
         * 数字和真正生效的数字是同一个（不然用户填 120、界面显示 120、
         * 实际按 60 跑，排查时会怀疑人生）。 */
        OcrTimeoutSecs = Math.Clamp(OcrTimeoutSecs <= 0 ? 60 : OcrTimeoutSecs, 5, 60);
    }

    /// <summary>把当前配置拼成一次识别请求。<paramref name="engine"/> 为空时用默认引擎。</summary>
    public OcrReq BuildOcrReq(string? engine = null)
    {
        EnsureDefaults();
        string id = string.IsNullOrWhiteSpace(engine) ? OcrEngine : engine!;
        return new OcrReq
        {
            Engine = id,
            Key = Lookup(OcrKeys, id),
            Secret = Lookup(OcrSecrets, id),
            Base = Lookup(OcrBases, id),
            Model = Lookup(OcrModels, id),
            Lang = OcrLang,
            Accurate = OcrAccurate,
            TimeoutSecs = (ulong)Math.Clamp(OcrTimeoutSecs, 5, 60),
        };
    }

    /// <summary>拼一次翻译请求。</summary>
    public TransReq BuildTransReq()
    {
        EnsureDefaults();
        string id = TransEngine;
        return new TransReq
        {
            Engine = id,
            Key = Lookup(TransKeys, id),
            Secret = Lookup(TransSecrets, id),
            Base = Lookup(TransBases, id),
            Model = Lookup(TransModels, id),
            To = TransTo,
            From = "auto",
        };
    }

    /// <summary>拼一次识图请求。<paramref name="publicUrl"/> 只对 url 类引擎有意义。</summary>
    public ImgReq BuildImgReq(string? publicUrl = null)
    {
        EnsureDefaults();
        return new ImgReq
        {
            Engine = ImgSearchEngine,
            Url = publicUrl ?? "",
        };
    }

    /// <summary>某个引擎有没有填过 Key（**只回答"有没有"，绝不返回值**）。</summary>
    public bool HasOcrKey(string? id)
        => !string.IsNullOrWhiteSpace(id) && Lookup(OcrKeys, id!).Trim().Length > 0;

    /// <summary>某个翻译引擎有没有填过 Key（同样只回答存在性）。</summary>
    public bool HasTransKey(string? id)
        => !string.IsNullOrWhiteSpace(id) && Lookup(TransKeys, id!).Trim().Length > 0;

    /// <summary>
    /// 字典取值。**大小写不敏感**：QA 那边存的是小写 id，手填的配置可能写成
    /// <c>Baidu</c>；这里统一按忽略大小写比，免得"填了却说没填"。
    /// </summary>
    private static string Lookup(Dictionary<string, string> map, string key)
    {
        if (map == null || string.IsNullOrEmpty(key)) return "";
        if (map.TryGetValue(key, out string? direct) && direct != null) return direct;
        foreach (KeyValuePair<string, string> pair in map)
        {
            if (string.Equals(pair.Key, key, StringComparison.OrdinalIgnoreCase)) return pair.Value ?? "";
        }
        return "";
    }

    /// <summary>
    /// 诊断用的一句话摘要：**只有数量，没有任何值**。
    /// 日志里出现"识别 3 家 / 翻译 1 家有凭据"是安全的，出现 key 的前四位不是。
    /// </summary>
    [JsonIgnore]
    public string Summary
        => $"识别 {CountFilled(OcrKeys)} 家凭据 / 翻译 {CountFilled(TransKeys)} 家凭据";

    private static int CountFilled(Dictionary<string, string> map)
    {
        if (map == null) return 0;
        int n = 0;
        foreach (KeyValuePair<string, string> pair in map)
        {
            if (!string.IsNullOrWhiteSpace(pair.Value)) n++;
        }
        return n;
    }
}
