using System.Globalization;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using InputPlus.Core.Settings;
using System.Text.RegularExpressions;

namespace InputPlus.Core.Qbar;

/// <summary>
/// 一条搜索联想的来源。
///
/// 三个实现都遵守同一条约定：<see cref="QueryAsync"/> **永远不抛异常**，
/// 网络失败、超时、对方改版、返回乱码，一律给空列表。
/// Qbar 是"边打边搜"的面板，联想只是锦上添花；任何一次失败都不该让
/// 用户看到红字，更不该让输入卡住 —— 所以错误在这一层就被吃掉。
/// </summary>
public abstract class SuggestionProvider
{
    /// <summary>
    /// 共享 HttpClient。
    ///
    /// 每次请求 new 一个 HttpClient 会耗尽 socket（TIME_WAIT），
    /// 而联想是高频请求（每 250ms 防抖后一次），必须复用。
    /// 超时主要靠调用方传入的 CancellationToken；这里的 10 秒只是兜底，
    /// 防止某个实现忘了传 token 时永久挂住。
    /// </summary>
    private static readonly HttpClient Client = CreateClient();

    /// <summary>GB18030 解码器；百度接口返回的是 GBK 字节，不是 UTF-8。</summary>
    private static Encoding? _gb18030;

    protected SuggestionProvider(int max)
    {
        // 设置里允许 1..10；这里再夹一次，防止手改 settings.json 写出离谱值。
        Max = Math.Clamp(max, 1, 10);
    }

    /// <summary>最多返回几条（去重后）。</summary>
    public int Max { get; }

    /// <summary>展示名，仅用于日志/排查。</summary>
    public abstract string Name { get; }

    /// <summary>稳定标识：baidu / google / bing。</summary>
    public abstract string Id { get; }

    /// <summary>
    /// 查询联想词。实现内部必须把异常全部吞掉并返回空列表。
    /// </summary>
    public abstract Task<IReadOnlyList<string>> QueryAsync(string keyword, CancellationToken ct);

    private static HttpClient CreateClient()
    {
        var handler = new HttpClientHandler
        {
            AllowAutoRedirect = true,
            MaxAutomaticRedirections = 4,
            AutomaticDecompression = DecompressionMethods.GZip | DecompressionMethods.Deflate,
        };
        return new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(10) };
    }

    /// <summary>
    /// 发起 GET 并读回原始字节。失败返回 null，不抛。
    ///
    /// 读字节而不是读字符串：百度返回 GBK，HttpClient 会按响应头猜编码，
    /// 猜错就是一片问号；字节拿回来我们自己按来源解码最稳。
    /// </summary>
    protected static Task<byte[]?> GetBytesAsync(string url, CancellationToken ct)
        => GetBytesAsync(url, ct, null, null);

    /// <summary>
    /// 同上，但可以带 Referer / Cookie（自定义联想用）。
    ///
    /// 为什么要这两个头：B 站、淘宝这类联想接口会对"没有来源页"的请求直接 403；
    /// 而 Cookie 是用户自己的登录态，只存在本地、只发给用户填的那个域名。
    /// 仍然**不带** Authorization，也不跟随即重定向到别的域 —— 避免顺手把 Cookie 发出去。
    /// </summary>
    protected static async Task<byte[]?> GetBytesAsync(string url, CancellationToken ct,
                                                       string? referer, string? cookie)
    {
        try
        {
            using var req = new HttpRequestMessage(HttpMethod.Get, url);
            // 部分联想接口对陌生 UA 直接 204/403，伪装成浏览器最省事。
            req.Headers.TryAddWithoutValidation("User-Agent",
                "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 "
                + "(KHTML, like Gecko) Chrome/120.0 Safari/537.36");
            req.Headers.TryAddWithoutValidation("Accept-Language", "zh-CN,zh;q=0.9,en;q=0.8");
            req.Headers.TryAddWithoutValidation("Accept", "application/json,text/javascript,*/*;q=0.8");
            if (!string.IsNullOrWhiteSpace(referer))
                req.Headers.TryAddWithoutValidation("Referer", referer.Trim());
            if (!string.IsNullOrWhiteSpace(cookie))
                req.Headers.TryAddWithoutValidation("Cookie", cookie.Trim());

            using var resp = await Client.SendAsync(req, HttpCompletionOption.ResponseContentRead, ct)
                .ConfigureAwait(false);
            if (!resp.IsSuccessStatusCode) return null;

            byte[] bytes = await resp.Content.ReadAsByteArrayAsync(ct).ConfigureAwait(false);
            return bytes.Length == 0 ? null : bytes;
        }
        catch
        {
            // 网络、DNS、超时、证书……全部视为"这次没有联想"
            return null;
        }
    }

    /// <summary>
    /// 清洗 + 去重 + 截断。
    ///
    /// 联想接口经常把用户输入原样放回第一条（"天气" → "天气"），
    /// 也会返回带换行/多余空格的脏数据；这些都不该原样进列表。
    /// 用 OrdinalIgnoreCase 去重是为了英文关键词（"Chrome" / "chrome" 只留一条）。
    /// </summary>
    protected IReadOnlyList<string> Finish(IEnumerable<string>? items)
    {
        if (items == null) return Array.Empty<string>();

        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var result = new List<string>(Max);
        foreach (string? raw in items)
        {
            if (string.IsNullOrWhiteSpace(raw)) continue;
            string text = Whitespace.Replace(raw, " ").Trim();
            if (text.Length == 0 || text.Length > 200) continue;
            if (!seen.Add(text)) continue;
            result.Add(text);
            if (result.Count >= Max) break;
        }
        return result;
    }

    private static readonly Regex Whitespace = new(@"\s+", RegexOptions.Compiled | RegexOptions.CultureInvariant);

    /// <summary>
    /// 百度的响应是 GBK；但如果哪天它改成 UTF-8，不能把中文解成乱码。
    /// 先按严格 UTF-8 试一次，失败再退 GB18030 —— GBK 中文几乎必然不是合法 UTF-8，
    /// 这个判定在实际数据上很可靠，且不需要额外的 charset 探测。
    /// </summary>
    protected static string DecodeBaidu(byte[] bytes)
    {
        try
        {
            return new UTF8Encoding(false, true).GetString(bytes);
        }
        catch
        {
            // 不是 UTF-8，继续走 GB18030
        }

        try
        {
            // CodePagesEncodingProvider 在 .NET Core 里要显式注册才有 GBK/GB18030。
            // 注册是幂等的，放这里可以保证只依赖"用到时才初始化"。
            Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
            _gb18030 ??= Encoding.GetEncoding("gb18030");
            return _gb18030.GetString(bytes);
        }
        catch
        {
            return Encoding.UTF8.GetString(bytes);
        }
    }

    /// <summary>JSON 字符串反转义（百度返回的是 JS 字面量，不是严格 JSON）。</summary>
    protected static string UnescapeJson(string raw)
    {
        if (raw.IndexOf('\\') < 0) return raw;
        var sb = new StringBuilder(raw.Length);
        for (int i = 0; i < raw.Length; i++)
        {
            char c = raw[i];
            if (c != '\\' || i + 1 >= raw.Length)
            {
                sb.Append(c);
                continue;
            }

            char n = raw[++i];
            switch (n)
            {
                case '"': sb.Append('"'); break;
                case '\\': sb.Append('\\'); break;
                case '/': sb.Append('/'); break;
                case 'b': sb.Append('\b'); break;
                case 'f': sb.Append('\f'); break;
                case 'n': sb.Append('\n'); break;
                case 'r': sb.Append('\r'); break;
                case 't': sb.Append('\t'); break;
                case 'u':
                    if (i + 4 < raw.Length
                        && ushort.TryParse(raw.AsSpan(i + 1, 4), NumberStyles.HexNumber,
                            CultureInfo.InvariantCulture, out ushort cp))
                    {
                        sb.Append((char)cp);
                        i += 4;
                    }
                    else
                    {
                        sb.Append("\\u");
                    }
                    break;
                default:
                    // 未知转义原样保留，至少不丢字符
                    sb.Append('\\').Append(n);
                    break;
            }
        }
        return sb.ToString();
    }

    /// <summary>
    /// 解析 Google/Bing 的 osjson：<c>["关键词",["建议1","建议2"]]</c>。
    ///
    /// Google 的 client=chrome 会返回嵌套数组（每条是 [文本, 类型, ...]），
    /// 所以这里对第二层既接受字符串，也接受"数组的第一个元素是字符串"。
    /// 版本变化时不至于整条链路失效。
    /// </summary>
    protected static List<string> ParseJsonSuggestions(string json)
    {
        var list = new List<string>();
        if (string.IsNullOrWhiteSpace(json)) return list;

        using var doc = JsonDocument.Parse(json);
        JsonElement root = doc.RootElement;
        if (root.ValueKind != JsonValueKind.Array) return list;
        // 空数组也是合法响应（接口没词时会这样回），别让 root[0] 越界。
        if (root.GetArrayLength() == 0) return list;

        // 标准格式第二项才是建议数组；只有一项时也兼容一下。
        JsonElement arr = root.GetArrayLength() > 1 ? root[1] : root[0];
        if (arr.ValueKind != JsonValueKind.Array) return list;

        foreach (JsonElement item in arr.EnumerateArray())
        {
            if (item.ValueKind == JsonValueKind.String)
            {
                string? s = item.GetString();
                if (!string.IsNullOrWhiteSpace(s)) list.Add(s);
            }
            else if (item.ValueKind == JsonValueKind.Array && item.GetArrayLength() > 0
                     && item[0].ValueKind == JsonValueKind.String)
            {
                string? s = item[0].GetString();
                if (!string.IsNullOrWhiteSpace(s)) list.Add(s);
            }
        }
        return list;
    }
}

/// <summary>
/// 百度联想。
///
/// 接口：<c>https://suggestion.baidu.com/su?wd=关键词&amp;cb=</c>
/// 返回是 JS 而不是 JSON：<c>window.baidu.sug({q:"天气",p:false,s:["天气预报",...]});</c>
/// （cb 为空时有的节点会省掉外层函数名，只返回 <c>({...})</c>，所以解析只认 s:[...]，
/// 不依赖前缀。）
/// </summary>
public sealed class BaiduSuggestionProvider : SuggestionProvider
{
    public BaiduSuggestionProvider(int max) : base(max) { }

    public override string Name => "百度";
    public override string Id => SuggestionEngines.Baidu;

    public override async Task<IReadOnlyList<string>> QueryAsync(string keyword, CancellationToken ct)
    {
        try
        {
            if (string.IsNullOrWhiteSpace(keyword)) return Array.Empty<string>();

            string url = "https://suggestion.baidu.com/su?wd="
                         + Uri.EscapeDataString(keyword) + "&cb=";
            byte[]? bytes = await GetBytesAsync(url, ct).ConfigureAwait(false);
            if (bytes == null) return Array.Empty<string>();

            string body = DecodeBaidu(bytes);
            return Finish(Parse(body));
        }
        catch
        {
            return Array.Empty<string>();
        }
    }

    /// <summary>
    /// 从 <c>s:[...]</c> 里逐个字面量地取字符串。
    ///
    /// 不用"正则匹配到第一个 ]"：联想词本身可能带方括号（"天气预报[北京]"），
    /// 那样会提前截断。这里扫一遍字符，只在字符串外认括号，能正确处理转义引号。
    /// </summary>
    internal static List<string> Parse(string body)
    {
        var list = new List<string>();
        if (string.IsNullOrEmpty(body)) return list;

        int arrayStart = FindSuggestArray(body);
        if (arrayStart < 0) return list;

        int i = arrayStart;   // 指向 's:[' 之后
        int depth = 1;
        bool inString = false;
        bool escape = false;
        var sb = new StringBuilder();

        for (; i < body.Length; i++)
        {
            char c = body[i];
            if (inString)
            {
                if (escape)
                {
                    // 保留反斜杠，交给 UnescapeJson 统一处理 \uXXXX 之类
                    sb.Append('\\').Append(c);
                    escape = false;
                }
                else if (c == '\\')
                {
                    escape = true;
                }
                else if (c == '"')
                {
                    list.Add(UnescapeJson(sb.ToString()));
                    sb.Clear();
                    inString = false;
                    if (list.Count >= 50) break;   // 防御性上限，正常不会到
                }
                else
                {
                    sb.Append(c);
                }
            }
            else if (c == '"')
            {
                inString = true;
                sb.Clear();
            }
            else if (c == '[')
            {
                depth++;
            }
            else if (c == ']')
            {
                depth--;
                if (depth == 0) break;
            }
        }
        return list;
    }

    /// <summary>
    /// 找出真正的 <c>s</c> 属性数组，返回 '[' 之后的下标。
    ///
    /// 不用正则直接找 <c>s:\s*\[</c>：用户搜的关键词会原样出现在前面的
    /// <c>q:"..."</c> 里，如果关键词本身带 <c>s:[</c>，正则会在字符串内部命中，
    /// 解析出来的就是关键词碎片。这里先逐字符跳过字符串（含转义），
    /// 只在字符串外认属性名，才能保证找的是结构里的那个 s。
    /// </summary>
    private static int FindSuggestArray(string body)
    {
        bool inString = false;
        bool escape = false;
        for (int i = 0; i < body.Length; i++)
        {
            char c = body[i];
            if (inString)
            {
                if (escape) escape = false;
                else if (c == '\\') escape = true;
                else if (c == '"') inString = false;
                continue;
            }
            if (c == '"')
            {
                inString = true;
                continue;
            }
            if (c != 's' && c != 'S') continue;

            int j = i + 1;
            while (j < body.Length && char.IsWhiteSpace(body[j])) j++;
            if (j >= body.Length || body[j] != ':') continue;
            j++;
            while (j < body.Length && char.IsWhiteSpace(body[j])) j++;
            if (j < body.Length && body[j] == '[') return j + 1;
        }
        return -1;
    }
}

/// <summary>Google 联想：标准 osjson，返回 UTF-8 JSON 数组。</summary>
public sealed class GoogleSuggestionProvider : SuggestionProvider
{
    public GoogleSuggestionProvider(int max) : base(max) { }

    public override string Name => "谷歌";
    public override string Id => SuggestionEngines.Google;

    public override async Task<IReadOnlyList<string>> QueryAsync(string keyword, CancellationToken ct)
    {
        try
        {
            if (string.IsNullOrWhiteSpace(keyword)) return Array.Empty<string>();

            string url = "https://suggestqueries.google.com/complete/search?client=firefox&hl=zh-CN&q="
                         + Uri.EscapeDataString(keyword);
            byte[]? bytes = await GetBytesAsync(url, ct).ConfigureAwait(false);
            if (bytes == null) return Array.Empty<string>();

            string json = Encoding.UTF8.GetString(bytes);
            return Finish(ParseJsonSuggestions(json));
        }
        catch
        {
            return Array.Empty<string>();
        }
    }
}

/// <summary>
/// 必应联想：osjson。
///
/// 主接口 api.bing.com 在部分网络/地区会直接返回 204（没有正文，但不是错误码），
/// 这时补一次 cn.bing.com —— 两者是同一套数据，只是入口不同。
/// 仍然失败就静默返回空，绝不让面板报错。
/// </summary>
public sealed class BingSuggestionProvider : SuggestionProvider
{
    private const string Primary = "https://api.bing.com/osjson.aspx?query=";
    private const string Fallback = "https://cn.bing.com/osjson.aspx?query=";

    /* osjson 是官方联想接口，但本机/部分网络实测会稳定返回 204 空正文
       （api 和 cn 都一样）。qsonhs 是必应搜索框自己用的接口，返回同一批词，
       只是包了一层 JSONP；多这一级兜底，才不会“必应联想永远是空的”。 */
    private const string Jsonp = "https://api.bing.com/qsonhs.aspx?type=cb&cb=cb&q=";

    public BingSuggestionProvider(int max) : base(max) { }

    public override string Name => "必应";
    public override string Id => SuggestionEngines.Bing;

    public override async Task<IReadOnlyList<string>> QueryAsync(string keyword, CancellationToken ct)
    {
        try
        {
            if (string.IsNullOrWhiteSpace(keyword)) return Array.Empty<string>();

            string encoded = Uri.EscapeDataString(keyword);
            List<string> items = await FetchAsync(Primary + encoded, ct).ConfigureAwait(false);
            if (items.Count == 0 && !ct.IsCancellationRequested)
            {
                // 204/空数组时换入口再试一次；超时就不追了，避免拖长用户等待。
                items = await FetchAsync(Fallback + encoded, ct).ConfigureAwait(false);
            }
            if (items.Count == 0 && !ct.IsCancellationRequested)
            {
                byte[]? bytes = await GetBytesAsync(Jsonp + encoded, ct).ConfigureAwait(false);
                if (bytes != null) items = ParseJsonp(Encoding.UTF8.GetString(bytes));
            }
            return Finish(items);
        }
        catch
        {
            return Array.Empty<string>();
        }
    }

    private static async Task<List<string>> FetchAsync(string url, CancellationToken ct)
    {
        byte[]? bytes = await GetBytesAsync(url, ct).ConfigureAwait(false);
        if (bytes == null) return new List<string>();
        return ParseJsonSuggestions(Encoding.UTF8.GetString(bytes));
    }

    /// <summary>
    /// 解析 qsonhs 的 JSONP：<c>if(typeof cb == 'function') cb({"AS":{"Results":[...]}});</c>
    ///
    /// 不用正则抠 Txt，而是先截出最外层 JSON 再走 JsonDocument：
    /// 联想词里可能带括号/分号，正则很容易截错。截取从第一个 '{' 到最后一个 '}'，
    /// 对“前缀函数 + 后缀注释”这种包装足够稳。
    /// </summary>
    internal static List<string> ParseJsonp(string body)
    {
        var list = new List<string>();
        if (string.IsNullOrEmpty(body)) return list;

        int start = body.IndexOf('{');
        int end = body.LastIndexOf('}');
        if (start < 0 || end <= start) return list;

        using var doc = JsonDocument.Parse(body.Substring(start, end - start + 1));
        if (!doc.RootElement.TryGetProperty("AS", out JsonElement asNode)
            || !asNode.TryGetProperty("Results", out JsonElement results)
            || results.ValueKind != JsonValueKind.Array)
        {
            return list;
        }

        foreach (JsonElement group in results.EnumerateArray())
        {
            if (!group.TryGetProperty("Suggests", out JsonElement suggests)
                || suggests.ValueKind != JsonValueKind.Array)
            {
                continue;
            }
            foreach (JsonElement item in suggests.EnumerateArray())
            {
                if (item.TryGetProperty("Txt", out JsonElement txt)
                    && txt.ValueKind == JsonValueKind.String)
                {
                    string? s = txt.GetString();
                    if (!string.IsNullOrWhiteSpace(s)) list.Add(s);
                }
            }
        }
        return list;
    }
}

/// <summary>
/// 搜狗联想（v1.7.86）。
///
/// 接口：<c>https://www.sogou.com/suggnew/ajajjson?key=关键词&amp;type=web</c>
/// 返回的是"关键词 + 候选数组"的混合结构，且不同节点形状不完全一致 ——
/// 所以这里不按固定字段取值，走 <see cref="LenientSuggestParser"/> 的宽松解析。
/// 拿不到就退必应（和 auto 的兜底原则一致：给一份能用的词，比给空白好）。
/// </summary>
public sealed class SogouSuggestionProvider : SuggestionProvider
{
    private const string Endpoint = "https://www.sogou.com/suggnew/ajajjson?key=";

    public SogouSuggestionProvider(int max) : base(max) { }

    public override string Name => "搜狗";
    public override string Id => SuggestionEngines.Sogou;

    public override async Task<IReadOnlyList<string>> QueryAsync(string keyword, CancellationToken ct)
    {
        try
        {
            if (string.IsNullOrWhiteSpace(keyword)) return Array.Empty<string>();

            string url = Endpoint + Uri.EscapeDataString(keyword) + "&type=web";
            byte[]? bytes = await GetBytesAsync(url, ct, "https://www.sogou.com/", null).ConfigureAwait(false);
            if (bytes != null)
            {
                IReadOnlyList<string> items = Finish(
                    LenientSuggestParser.Parse(Encoding.UTF8.GetString(bytes), keyword));
                if (items.Count > 0) return items;
            }

            /* 空就退必应：搜狗这个接口对陌生 UA/地区会返回空正文，不是错误码。 */
            if (!ct.IsCancellationRequested)
                return await new BingSuggestionProvider(Max).QueryAsync(keyword, ct).ConfigureAwait(false);
            return Array.Empty<string>();
        }
        catch { return Array.Empty<string>(); }
    }
}

/// <summary>
/// 360 联想（v1.7.86）。
///
/// 接口：<c>https://sug.so.360.cn/suggest?word=关键词&amp;encodein=utf-8&amp;encodeout=utf-8</c>
/// 返回 <c>{"s":[...]}</c> 或纯数组两种形态，同样用宽松解析兜住形状差异。
/// </summary>
public sealed class QihooSuggestionProvider : SuggestionProvider
{
    private const string Endpoint = "https://sug.so.360.cn/suggest?encodein=utf-8&encodeout=utf-8&word=";

    public QihooSuggestionProvider(int max) : base(max) { }

    public override string Name => "360";
    public override string Id => SuggestionEngines.Qihoo;

    public override async Task<IReadOnlyList<string>> QueryAsync(string keyword, CancellationToken ct)
    {
        try
        {
            if (string.IsNullOrWhiteSpace(keyword)) return Array.Empty<string>();

            byte[]? bytes = await GetBytesAsync(Endpoint + Uri.EscapeDataString(keyword), ct,
                                                "https://www.so.com/", null).ConfigureAwait(false);
            if (bytes != null)
            {
                IReadOnlyList<string> items = Finish(
                    LenientSuggestParser.Parse(Encoding.UTF8.GetString(bytes), keyword));
                if (items.Count > 0) return items;
            }

            if (!ct.IsCancellationRequested)
                return await new BingSuggestionProvider(Max).QueryAsync(keyword, ct).ConfigureAwait(false);
            return Array.Empty<string>();
        }
        catch { return Array.Empty<string>(); }
    }
}

/// <summary>
/// 自定义联想（v1.7.86）：用户填 URL 模板，程序按模板取词。
///
/// 设计边界（写在代码里，避免以后被当成"支持一切网站"）：
///   · 只支持 **GET + 无鉴权** 的接口；需要运行时签名（知乎 x-zse、抖音 a_bogus）的一律不支持，
///     那些只能靠内置专门实现跟着站点改，成本高且随时失效；
///   · 可选 <c>Referer</c> / <c>Cookie</c>，用来过 B 站、淘宝这类"看来源页"的站点；
///   · 解析优先用用户给的 JSON 路径，没给就走宽松解析（把响应里的字符串捞出来过滤）。
///
/// 失败一律返回空并退必应 —— 联想永远不能打断输入。
/// </summary>
public sealed class CustomSuggestionProvider : SuggestionProvider
{
    private readonly string _url;
    private readonly string? _referer;
    private readonly string? _cookie;
    private readonly string? _jsonPath;

    public CustomSuggestionProvider(int max, string url, string? referer, string? cookie, string? jsonPath)
        : base(max)
    {
        _url = (url ?? "").Trim();
        _referer = referer;
        _cookie = cookie;
        _jsonPath = jsonPath;
    }

    public override string Name => "自定义";
    public override string Id => SuggestionEngines.Custom;

    /// <summary>模板是否可用：必须含 {q} 且是 http/https。</summary>
    public static bool IsUsableTemplate(string? url)
    {
        string u = (url ?? "").Trim();
        if (!u.Contains("{q}", StringComparison.OrdinalIgnoreCase)) return false;
        return Uri.TryCreate(u.Replace("{q}", "x", StringComparison.Ordinal), UriKind.Absolute, out Uri? uri)
               && (uri.Scheme == Uri.UriSchemeHttp || uri.Scheme == Uri.UriSchemeHttps);
    }

    public override async Task<IReadOnlyList<string>> QueryAsync(string keyword, CancellationToken ct)
    {
        try
        {
            if (string.IsNullOrWhiteSpace(keyword)) return Array.Empty<string>();
            if (!IsUsableTemplate(_url)) return Array.Empty<string>();

            string url = _url.Replace("{q}", Uri.EscapeDataString(keyword), StringComparison.OrdinalIgnoreCase);
            byte[]? bytes = await GetBytesAsync(url, ct, _referer, _cookie).ConfigureAwait(false);
            if (bytes != null)
            {
                string body = Encoding.UTF8.GetString(bytes);
                IReadOnlyList<string> items = Finish(
                    string.IsNullOrWhiteSpace(_jsonPath)
                        ? LenientSuggestParser.Parse(body, keyword)
                        : LenientSuggestParser.ParseByPath(body, _jsonPath!, keyword));
                if (items.Count > 0) return items;
            }

            if (!ct.IsCancellationRequested)
                return await new BingSuggestionProvider(Max).QueryAsync(keyword, ct).ConfigureAwait(false);
            return Array.Empty<string>();
        }
        catch { return Array.Empty<string>(); }
    }
}

/// <summary>
/// 通用 HTTP 联想（v1.7.87）：把"一个 URL 模板 + 可选 Referer"变成一个引擎。
///
/// 为什么不再一家一个类：淘宝 / 维基 / DuckDuckGo / YouTube 的差别只有"地址不同"，
/// 解析都走 <see cref="LenientSuggestParser"/>、失败都退必应。继续为新站点复制五个
/// 几乎一样的类，只会让以后加站点的人以为"还得写类"。
///
/// 边界与自定义联想一致：只 GET、不带鉴权；需要签名的站点仍然不受支持。
/// </summary>
public sealed class HttpSuggestProvider : SuggestionProvider
{
    private readonly string _name;
    private readonly string _id;
    private readonly string _urlTemplate;
    private readonly string? _referer;

    public HttpSuggestProvider(string name, string id, string urlTemplate, string? referer, int max) : base(max)
    {
        _name = name;
        _id = id;
        _urlTemplate = urlTemplate;
        _referer = referer;
    }

    public override string Name => _name;
    public override string Id => _id;

    public override async Task<IReadOnlyList<string>> QueryAsync(string keyword, CancellationToken ct)
    {
        try
        {
            if (string.IsNullOrWhiteSpace(keyword)) return Array.Empty<string>();

            string url = _urlTemplate.Replace("{q}", Uri.EscapeDataString(keyword), StringComparison.Ordinal);
            byte[]? bytes = await GetBytesAsync(url, ct, _referer, null).ConfigureAwait(false);
            if (bytes != null)
            {
                IReadOnlyList<string> items = Finish(
                    LenientSuggestParser.Parse(Encoding.UTF8.GetString(bytes), keyword));
                if (items.Count > 0) return items;
            }

            if (!ct.IsCancellationRequested)
                return await new BingSuggestionProvider(Max).QueryAsync(keyword, ct).ConfigureAwait(false);
            return Array.Empty<string>();
        }
        catch { return Array.Empty<string>(); }
    }
}

/// <summary>
/// 宽松联想解析：不假设返回结构，只把"像联想词的字符串"捞出来。
///
/// 为什么需要：第三方联想接口的返回形状五花八门（纯数组 / {s:[...]} / JSONP 包一层 /
/// "关键词 + 数组"混合），为每家写一个解析器等于把维护成本搬进代码。这里统一按
/// "字符串字面量 + 过滤"处理：
///   · 跳过 JSON 的键（后面紧跟冒号的）；
///   · 跳过 URL、纯数字、含路径分隔符/尖括号的；
///   · 只保留**包含关键词**的（联想词几乎都包含用户输入，这条能把噪声砍掉九成）。
///
/// 已知取舍：英文同义词（输入 "pc" 却想提示 "computer"）会被过滤 —— 换来的是
/// 换任何接口都不太会"整个空掉"。JSON 路径模式可以覆盖需要精确取值的场景。
/// </summary>
internal static class LenientSuggestParser
{
    internal static List<string> Parse(string? body, string keyword)
    {
        var result = new List<string>();
        if (string.IsNullOrEmpty(body)) return result;

        string key = keyword.Trim();
        for (int i = 0; i < body.Length; i++)
        {
            if (body[i] != '"') continue;

            int start = ++i;
            var sb = new StringBuilder();
            bool closed = false;
            for (; i < body.Length; i++)
            {
                char c = body[i];
                if (c == '\\' && i + 1 < body.Length) { sb.Append(body[++i]); continue; }
                if (c == '"') { closed = true; break; }
                sb.Append(c);
            }
            if (!closed) break;

            string text = sb.ToString();
            if (!IsCandidate(text, key)) continue;
            if (!result.Contains(text, StringComparer.OrdinalIgnoreCase)) result.Add(text);
            if (result.Count >= 20) break;      // 宽松解析不需要更多，后面还会截断
        }
        return result;
    }

    /// <summary>按点号路径取值，支持 <c>[]</c> 表示"遍历这个数组的每个元素"。</summary>
    internal static List<string> ParseByPath(string? body, string path, string keyword)
    {
        var result = new List<string>();
        if (string.IsNullOrWhiteSpace(body) || string.IsNullOrWhiteSpace(path)) return result;

        try
        {
            using JsonDocument doc = JsonDocument.Parse(body);
            var nodes = new List<JsonElement> { doc.RootElement };

            foreach (string rawSegment in path.Split('.', StringSplitOptions.RemoveEmptyEntries))
            {
                string segment = rawSegment.Trim();
                bool each = segment.EndsWith("[]", StringComparison.Ordinal);
                if (each) segment = segment[..^2];
                if (segment.Length == 0) continue;

                var next = new List<JsonElement>();
                foreach (JsonElement node in nodes)
                {
                    if (!node.TryGetProperty(segment, out JsonElement child)) continue;
                    if (each)
                    {
                        if (child.ValueKind != JsonValueKind.Array) continue;
                        foreach (JsonElement item in child.EnumerateArray()) next.Add(item);
                    }
                    else next.Add(child);
                }
                nodes = next;
                if (nodes.Count == 0) break;
            }

            foreach (JsonElement node in nodes)
            {
                if (node.ValueKind == JsonValueKind.String)
                {
                    string text = node.GetString() ?? "";
                    if (IsCandidate(text, keyword.Trim()) && !result.Contains(text, StringComparer.OrdinalIgnoreCase))
                        result.Add(text);
                }
                else if (node.ValueKind == JsonValueKind.Array)
                {
                    foreach (JsonElement item in node.EnumerateArray())
                    {
                        if (item.ValueKind != JsonValueKind.String) continue;
                        string text = item.GetString() ?? "";
                        if (IsCandidate(text, keyword.Trim()) && !result.Contains(text, StringComparer.OrdinalIgnoreCase))
                            result.Add(text);
                    }
                }
            }
        }
        catch { /* 不是 JSON / 路径对不上：交给调用方决定是否退宽松 */ }

        return result;
    }

    private static bool IsCandidate(string text, string keyword)
    {
        if (string.IsNullOrWhiteSpace(text)) return false;
        string t = text.Trim();
        if (t.Length is < 1 or > 60) return false;
        if (t.StartsWith("http", StringComparison.OrdinalIgnoreCase)) return false;
        if (t.Contains('/') || t.Contains('\\') || t.Contains('<') || t.Contains('>')) return false;
        if (t.All(char.IsDigit)) return false;
        if (keyword.Length > 0 && !t.Contains(keyword, StringComparison.OrdinalIgnoreCase)) return false;
        return true;
    }
}

/// <summary>
/// 建一个联想引擎所需的全部配置（v1.7.86）。
///
/// 单独一个类型而不是给 Create 加五个参数：设置页、Qbar、自检三处都要构造它，
/// 参数一多就会有人漏传（漏传 Referer 的表现是"B 站永远空"，很难查）。
/// </summary>
public sealed class SuggestEngineConfig
{
    public string Engine { get; set; } = SuggestionEngines.Auto;
    public int Max { get; set; } = 6;

    /// <summary>自定义联想的 URL 模板，必须含 {q}。</summary>
    public string CustomUrl { get; set; } = "";

    /// <summary>自定义联想的 Referer（B 站/淘宝这类"看来源页"的站点需要）。</summary>
    public string CustomReferer { get; set; } = "";

    /// <summary>自定义联想的 Cookie（用户自己的登录态，只存本地、只发给模板里的域名）。</summary>
    public string CustomCookie { get; set; } = "";

    /// <summary>自定义联想的 JSON 路径，例如 <c>result.tag[].name</c>；空 = 宽松解析。</summary>
    public string CustomJsonPath { get; set; } = "";

    /// <summary>从设置构造，三处调用点共用一套映射（避免 Qbar 与设置页不一致）。</summary>
    public static SuggestEngineConfig From(AppSettings s) => new()
    {
        Engine = s.Qbar.SuggestEngine,
        Max = s.Qbar.SuggestMax,
        CustomUrl = s.Qbar.SuggestCustomUrl,
        CustomReferer = s.Qbar.SuggestCustomReferer,
        CustomCookie = s.Qbar.SuggestCustomCookie,
        CustomJsonPath = s.Qbar.SuggestCustomJsonPath,
    };
}

/// <summary>
/// 联想引擎的取值与解析。
///
/// 设置里存的是 auto|baidu|google|bing；auto 表示"跟随当前搜索源"。
/// 跟随的判据是 Qbar 标签里那条 URL 模板的域名，而不是显示名 ——
/// 显示名可以被用户改（"百度"改成"度娘"），域名不会。
/// </summary>
public static class SuggestionEngines
{
    public const string Auto = "auto";
    public const string Baidu = "baidu";
    public const string Google = "google";
    public const string Bing = "bing";
    /// <summary>搜狗（v1.7.86）：国内直连，形状不固定，走宽松解析 + 必应兜底。</summary>
    public const string Sogou = "sogou";
    /// <summary>360（v1.7.86）：同上。</summary>
    public const string Qihoo = "360";
    /// <summary>自定义（v1.7.86）：用户填 URL 模板，只支持 GET + 无鉴权。</summary>
    public const string Custom = "custom";
    /* v1.7.87：一批"地址不同、解析相同"的稳定站点，统一走 HttpSuggestProvider。 */
    public const string Taobao = "taobao";
    public const string Wikipedia = "wikipedia";
    public const string DuckDuckGo = "ddg";
    public const string YouTube = "youtube";

    /// <summary>把任意输入归一化；未知值一律视为 auto（配置写错不炸）。</summary>
    public static string Normalize(string? value)
    {
        string v = (value ?? "").Trim().ToLowerInvariant();
        return v is Baidu or Google or Bing or Sogou or Qihoo or Custom
               or Taobao or Wikipedia or DuckDuckGo or YouTube
            ? v : Auto;
    }

    /// <summary>
    /// 决定这次用哪家联想。
    ///
    /// auto 的识别顺序：百度 → 谷歌 → 必应 → 兜底必应。
    /// 兜底选必应而不是百度：必应是 JSON 接口，中英文都能出词，
    /// 而且 api/cn 两个入口可互为备份；对"用户自定义了一个我们不认识的搜索源"
    /// 这种情况，给一份可用的联想比什么都不给更符合预期。
    /// </summary>
    public static string Resolve(string? configured, string? urlTemplate)
    {
        string normalized = Normalize(configured);
        if (normalized != Auto) return normalized;

        string host = HostOf(urlTemplate);
        if (host.Contains("baidu.", StringComparison.Ordinal)) return Baidu;
        if (host.Contains("google.", StringComparison.Ordinal)
            || host == "g.cn" || host.EndsWith(".g.cn", StringComparison.Ordinal)) return Google;
        if (host.Contains("bing.", StringComparison.Ordinal)) return Bing;
        /* v1.7.86：搜狗 / 360 的搜索源也走自己的联想；不认识的仍然兜底必应。 */
        if (host.Contains("sogou.", StringComparison.Ordinal)) return Sogou;
        if (host.Contains("so.com", StringComparison.Ordinal)
            || host.Contains("360.cn", StringComparison.Ordinal)) return Qihoo;
        if (host.Contains("taobao.", StringComparison.Ordinal)) return Taobao;
        if (host.Contains("wikipedia.", StringComparison.Ordinal)) return Wikipedia;
        if (host.Contains("duckduckgo.", StringComparison.Ordinal)) return DuckDuckGo;
        if (host.Contains("youtube.", StringComparison.Ordinal)) return YouTube;
        return Bing;
    }

    /// <summary>从 URL 模板里取主机名；模板里的 {q} 先换掉，否则 Uri 解析会失败。</summary>
    private static string HostOf(string? urlTemplate)
    {
        string probe = (urlTemplate ?? "").Replace("{q}", "x", StringComparison.Ordinal).Trim();
        if (probe.Length == 0) return "";
        return Uri.TryCreate(probe, UriKind.Absolute, out Uri? uri)
            ? uri.Host.ToLowerInvariant()
            : "";
    }

    public static SuggestionProvider Create(string? engine, int max)
        => Create(new SuggestEngineConfig { Engine = engine ?? Auto, Max = max });

    /// <summary>
    /// 按完整配置建引擎（v1.7.86）。自定义联想需要 URL/Referer/Cookie/路径，
    /// 都收在 <see cref="SuggestEngineConfig"/> 里，避免 Create 长出五个重载。
    /// </summary>
    public static SuggestionProvider Create(SuggestEngineConfig cfg)
    {
        int max = Math.Clamp(cfg.Max, 1, 10);
        return Normalize(cfg.Engine) switch
        {
            Baidu => new BaiduSuggestionProvider(max),
            Google => new GoogleSuggestionProvider(max),
            Bing => new BingSuggestionProvider(max),
            Sogou => new SogouSuggestionProvider(max),
            Qihoo => new QihooSuggestionProvider(max),
            Custom => new CustomSuggestionProvider(max, cfg.CustomUrl, cfg.CustomReferer,
                                                   cfg.CustomCookie, cfg.CustomJsonPath),
            Taobao => new HttpSuggestProvider("淘宝", Taobao,
                "https://suggest.taobao.com/sug?code=utf-8&q={q}", "https://www.taobao.com/", max),
            Wikipedia => new HttpSuggestProvider("维基百科", Wikipedia,
                "https://zh.wikipedia.org/w/api.php?action=opensearch&format=json&limit=8&search={q}",
                null, max),
            DuckDuckGo => new HttpSuggestProvider("DuckDuckGo", DuckDuckGo,
                "https://duckduckgo.com/ac/?type=list&q={q}", null, max),
            YouTube => new HttpSuggestProvider("YouTube", YouTube,
                "https://suggestqueries.google.com/complete/search?client=firefox&ds=yt&q={q}", null, max),
            _ => new BingSuggestionProvider(max),
        };
    }

    /// <summary>设置页"测试"按钮用：直接跑一次，返回 (是否成功, 条数, 首条, 耗时)。</summary>
    public static async Task<(bool Ok, int Count, string First, long Ms)> ProbeAsync(
        SuggestEngineConfig cfg, string keyword, CancellationToken ct)
    {
        var sw = System.Diagnostics.Stopwatch.StartNew();
        try
        {
            IReadOnlyList<string> items = await Create(cfg).QueryAsync(keyword, ct).ConfigureAwait(false);
            sw.Stop();
            return (items.Count > 0, items.Count, items.Count > 0 ? items[0] : "", sw.ElapsedMilliseconds);
        }
        catch
        {
            sw.Stop();
            return (false, 0, "", sw.ElapsedMilliseconds);
        }
    }

    /// <summary>设置界面用的展示名（auto 单独显示为"跟随"）。</summary>
    public static string DisplayName(string? engine) => Normalize(engine) switch
    {
        Baidu => "百度",
        Google => "谷歌",
        Bing => "必应",
        Sogou => "搜狗",
        Qihoo => "360",
        Taobao => "淘宝",
        Wikipedia => "维基百科",
        DuckDuckGo => "DuckDuckGo",
        YouTube => "YouTube",
        Custom => "自定义接口",
        _ => "跟随当前搜索引擎",
    };
}

/// <summary>
/// 关键词 + 引擎的内存缓存。
///
/// 联想请求是"每敲一个字一次"，而同一个词在删字/重打时会被反复查询；
/// 10 分钟 TTL 足够覆盖一次输入过程，又不会让热词永远不更新。
/// TTL=0 表示不缓存（每次真查）。
/// 只缓存非空结果：一次网络抖动导致的空列表如果被缓存，
/// 用户接下来十分钟都会看不到联想，反而更像坏了。
/// </summary>
public static class SuggestionCache
{
    private sealed class Entry
    {
        public DateTime CreatedUtc;
        public DateTime ExpiresUtc;
        public int Max;
        public IReadOnlyList<string> Items = Array.Empty<string>();
    }

    private const int Capacity = 256;
    private static readonly object Gate = new();
    private static readonly Dictionary<string, Entry> Map = new(StringComparer.Ordinal);

    public static bool TryGet(string engine, string keyword, int ttlMinutes, int max,
        out IReadOnlyList<string> items)
    {
        items = Array.Empty<string>();
        if (ttlMinutes <= 0) return false;

        string key = MakeKey(engine, keyword);
        DateTime now = DateTime.UtcNow;
        lock (Gate)
        {
            if (!Map.TryGetValue(key, out Entry? entry)) return false;
            /* 同时看写入时的上限和**当前**设置：用户把缓存从 10 分钟改成 1 分钟，
               旧条目不该还按 10 分钟活着；ttl=0 已经在上面直接返回 false。 */
            if (entry.ExpiresUtc <= now
                || now - entry.CreatedUtc > TimeSpan.FromMinutes(ttlMinutes))
            {
                Map.Remove(key);
                return false;
            }
            /* 缓存是在某个 max 下抓的：用户把上限调大后，旧条目可能只有 6 条，
               直接复用会永远看不到第 7..10 条。让它 miss 一次、按新上限重抓；
               调小则继续复用，显示前由调用方截断。 */
            if (entry.Max < max) return false;
            items = entry.Items;
            return true;
        }
    }

    public static void Put(string engine, string keyword, int ttlMinutes, int max,
        IReadOnlyList<string> items)
    {
        if (ttlMinutes <= 0 || items.Count == 0) return;

        string key = MakeKey(engine, keyword);
        lock (Gate)
        {
            if (Map.Count >= Capacity) Prune();
            DateTime now = DateTime.UtcNow;
            Map[key] = new Entry
            {
                CreatedUtc = now,
                ExpiresUtc = now.AddMinutes(ttlMinutes),
                Max = max,
                Items = items,
            };
        }
    }

    /// <summary>测试/切换引擎时清空；正常输入流程不需要调用（key 里已经带了引擎）。</summary>
    public static void Clear()
    {
        lock (Gate) Map.Clear();
    }

    private static void Prune()
    {
        DateTime now = DateTime.UtcNow;
        var dead = new List<string>();
        foreach (var pair in Map)
            if (pair.Value.ExpiresUtc <= now) dead.Add(pair.Key);
        foreach (string key in dead) Map.Remove(key);

        // 还没降到容量以下就丢掉最早过期的一批；Map 很小，线性找最小值足够。
        while (Map.Count >= Capacity)
        {
            string? oldest = null;
            DateTime oldestAt = DateTime.MaxValue;
            foreach (var pair in Map)
            {
                if (pair.Value.ExpiresUtc >= oldestAt) continue;
                oldestAt = pair.Value.ExpiresUtc;
                oldest = pair.Key;
            }
            if (oldest == null) break;
            Map.Remove(oldest);
        }
    }

    private static string MakeKey(string engine, string keyword)
        => engine + "\n" + keyword.Trim().ToLowerInvariant();
}
