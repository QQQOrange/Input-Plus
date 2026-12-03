using System.Collections.Generic;
using InputPlus.Core.Qbar;

namespace InputPlus;

/// <summary>
/// 自检：自研联想解析器（v1.7.86）。
///
/// 这些解析器是"接口形状一变就静默变空"的高危区：没有网络也能用固定样本钉住行为，
/// 至少保证"结构没变时我们没解析错"。真实接口的连通性由设置页的「测试」按钮负责。
/// </summary>
public static partial class SelfTest
{
    private static void TestLenientSuggestParser()
    {
        /* 360 的常见形状：{"s":["…"]} —— 键 "s" 必须被跳过，URL 必须被过滤。 */
        var items = LenientSuggestParser.Parse(
            "{\"s\":[\"天气预报\",\"天气 北京\",\"http://x.com\",\"123\"]}", "天气");
        Check("联想解析：从对象数组里取到词", items.Count == 2, string.Join("|", items));
        Check("联想解析：跳过键名与 URL", !items.Contains("s") && !items.Contains("http://x.com"));
        Check("联想解析：包含关键词的才留下", items.Contains("天气预报"));

        /* 纯数组（搜狗的形态之一）：第一条是原词，应当保留（去重在 Finish 里做）。 */
        var arr = LenientSuggestParser.Parse("[\"天气\",\"天气预报\"]", "天气");
        Check("联想解析：纯数组也能取", arr.Count == 2);

        /* JSON 路径：result.tag[].name */
        var byPath = LenientSuggestParser.ParseByPath(
            "{\"result\":{\"tag\":[{\"name\":\"原神攻略\"},{\"name\":\"原神 更新\"}]}}",
            "result.tag[].name", "原神");
        Check("联想解析：JSON 路径取值", byPath.Count == 2, string.Join("|", byPath));

        /* 路径对不上时返回空，由调用方决定是否退宽松 —— 不能抛。 */
        var missing = LenientSuggestParser.ParseByPath("{\"a\":1}", "x.y", "词");
        Check("联想解析：路径对不上时安全返回空", missing.Count == 0);

        /* 模板校验：必须含 {q} 且是 http/https。 */
        Check("自定义联想：合法模板", CustomSuggestionProvider.IsUsableTemplate(
            "https://s.search.bilibili.com/main/suggest?term={q}"));
        Check("自定义联想：缺 {q} 的模板不合法",
            !CustomSuggestionProvider.IsUsableTemplate("https://a.com/suggest"));
        Check("自定义联想：file:// 模板不合法",
            !CustomSuggestionProvider.IsUsableTemplate("file:///c:/a?q={q}"));
    }
}
