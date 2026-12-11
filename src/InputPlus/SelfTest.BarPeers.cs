using System;
using System.Collections.Generic;
using System.Text.Json;
using InputPlus.Core;
using InputPlus.Core.Bar;
using InputPlus.Core.Qa;

namespace InputPlus;

/// <summary>
/// 自检：按格多模型（P0-5 / T04b）。
///
/// <h3>这一块最容易出的错不是崩溃，是"配了不生效"</h3>
/// 一条 peers 要经过四站才真的影响结果：<c>EntryPeers</c>（数据）→ <c>ResolveOne</c>
/// （挂到条目上）→ <c>BarExecutor</c>（原样交给宿主）→ <c>QaActionHost</c>（回落）
/// → <c>OcrResultWindow</c>（拼首轮清单）。任何一站漏了，界面都毫无异常：
/// 用户勾了"再加一家"，识别还是只跑一家。
/// 所以这里的用例是**按这四站逐段钉**的，不是只测最后一句 if。
///
/// <h3>另一半是"老用户一个字都不许变"</h3>
/// 从没配过 <c>EntryPeers</c> 的人（绝大多数）走的必须还是
/// <c>QaSettings.OcrPeers</c> 那条老路：同样的引擎、同样的顺序、同样的兜底。
/// 所以 <see cref="QaOcrPeers.Compose"/> 的每条分支都拿**旧实现的行为**当期望值。
/// </summary>
public static partial class SelfTest
{
    /// <summary>
    /// 「这一轮跑哪几家」的判定：回落规则 + 首轮清单拼法。
    ///
    /// <see cref="QaOcrPeers.Compose"/> 里那段是**逐字搬自** <c>OcrResultWindow</c>
    /// 的旧内联实现，搬出来就是为了让这里能钉住它。
    /// </summary>
    private static void TestQaOcrPeers()
    {
        /* ── ① 回落：peers 为空/null 一律用全局，且**原样**（不去重、不 Trim）── */
        var global = new List<string> { "wechat", "baidu" };

        CheckEqual("多模型：peers 为 null 时回落全局（顺序不变）",
            string.Join(",", QaOcrPeers.Effective(null, global)), "wechat,baidu");
        CheckEqual("多模型：peers 空表时回落全局",
            string.Join(",", QaOcrPeers.Effective(new List<string>(), global)), "wechat,baidu");
        CheckEqual("多模型：这一格配了就用自己的（不混进全局）",
            string.Join(",", QaOcrPeers.Effective(new List<string> { "tencent" }, global)), "tencent");
        CheckEqual("多模型：两边都没有 → 空表（不是 null）",
            QaOcrPeers.Effective(null, null).Count, 0);

        /* 复制而不是把全局那个 List 直接传下去：结果窗是异步的，
         * 设置页随时会改全局列表。这里钉"是副本"。 */
        List<string> effective = QaOcrPeers.Effective(null, global);
        Check("多模型：回落时给的是副本（不是全局那个 List 本身）",
            !ReferenceEquals(effective, global));

        /* ── ② 首轮清单：主引擎在前 + peers 去重 + 一家都没有时兜底 ── */
        CheckEqual("多模型：没有 peers 时只跑主引擎（老行为）",
            string.Join(",", QaOcrPeers.Compose("windows", new List<string>())), "windows");
        CheckEqual("多模型：主引擎 + peers",
            string.Join(",", QaOcrPeers.Compose("windows", new List<string> { "baidu", "wechat" })),
            "windows,baidu,wechat");
        CheckEqual("多模型：没有主引擎时只有 peers",
            string.Join(",", QaOcrPeers.Compose("", new List<string> { "baidu" })), "baidu");
        CheckEqual("多模型：主引擎与 peers 都空时兜底 windows",
            string.Join(",", QaOcrPeers.Compose("", new List<string>())), "windows");
        CheckEqual("多模型：peers 为 null 也不炸",
            string.Join(",", QaOcrPeers.Compose("windows", null)), "windows");
        CheckEqual("多模型：peers 里的主引擎被去重（忽略大小写）",
            string.Join(",", QaOcrPeers.Compose("baidu", new List<string> { "BAIDU", "wechat" })),
            "baidu,wechat");
        CheckEqual("多模型：peers 里的空串被跳过",
            string.Join(",", QaOcrPeers.Compose("windows", new List<string> { "", "baidu" })),
            "windows,baidu");

        /* ── ③ 老配置逐字节不变：反序列化一份"没有 EntryPeers 的" Qa 配置 ── */
        const string LegacyJson = "{\"OcrEngine\":\"windows\",\"OcrPeers\":[\"wechat\",\"baidu\"]}";
        QaSettings? legacy = JsonSerializer.Deserialize<QaSettings>(LegacyJson);
        Check("多模型：老配置（没有 EntryPeers 字段）能加载", legacy != null);
        if (legacy == null) return;

        CheckEqual("多模型：老配置的全局 peers 原样保留", string.Join(",", legacy.OcrPeers), "wechat,baidu");

        List<string> legacyIds = QaOcrPeers.Compose(legacy.OcrEngine,
            QaOcrPeers.Effective(null, legacy.OcrPeers));
        CheckEqual("多模型：老配置的首轮清单与 T04b 之前逐字节一致",
            string.Join(",", legacyIds), "windows,wechat,baidu");

        /* 全局 peers 里有一条 null（手改 json）时，旧实现会 NRE 并被首轮的 try/catch
         * 收成"识别失败"，看不出原因。现在跳过它 —— 这是**修**，不是改语义。 */
        var withNull = new List<string?> { "wechat", null, "baidu" };
        var cleaned = QaOcrPeers.Effective(null, withNull!);
        CheckEqual("多模型：全局 peers 里的 null 被跳过（旧实现会 NRE）",
            string.Join(",", cleaned), "wechat,baidu");
    }

    /// <summary>
    /// 数据层：<see cref="BarSettings.EntryPeers"/> 的写入口径 + 能不能挂到条目上。
    ///
    /// 两条硬规矩：
    ///   ① <b>空选择 = 删键</b>（键不存在才叫"用全局"，空列表是一种没有任何界面对应的死状态）；
    ///   ② 内置条目是**共享单例**，挂 peers 必须复制，绝不能就地改 ——
    ///      就地改会让"这一格"的选择泄漏到所有同名格，而且配置改回去也不还原。
    /// </summary>
    private static void TestBarEntryPeers()
    {
        var bar = new BarSettings();

        /* ① 写：去空白 + 去重（忽略大小写） */
        Check("多模型：给一格配上两家",
            BarEntries.SetPeers(bar, "文字识别", new List<string> { " wechat ", "baidu", "BAIDU", "" }));
        CheckEqual("多模型：存下来是两家（去空白、去重、保序）",
            string.Join(",", BarEntries.PeersFor(bar, "文字识别")), "wechat,baidu");

        /* ② 同样的内容再写一次：不该再触发一次落盘 */
        Check("多模型：内容没变时 SetPeers 返回 false（不制造无意义的写盘）",
            !BarEntries.SetPeers(bar, "文字识别", new List<string> { "wechat", "baidu" }));

        /* ③ 空选择 = 删键 */
        Check("多模型：清空选择时 SetPeers 返回 true", BarEntries.SetPeers(bar, "文字识别", new List<string>()));
        Check("多模型：清空之后**键不存在**（不是留一个空列表）",
            !bar.EntryPeers.ContainsKey("文字识别"));
        CheckEqual("多模型：清空之后 PeersFor 是空表", BarEntries.PeersFor(bar, "文字识别").Count, 0);

        /* null 等价于空 */
        BarEntries.SetPeers(bar, "文字识别", new List<string> { "wechat" });
        Check("多模型：传 null 也等于清空", BarEntries.SetPeers(bar, "文字识别", null));
        Check("多模型：传 null 之后键不存在", !bar.EntryPeers.ContainsKey("文字识别"));

        /* 空键是无效操作（不能往字典里塞一个 "" 键） */
        Check("多模型：空键不写", !BarEntries.SetPeers(bar, "", new List<string> { "wechat" }));
        CheckEqual("多模型：空键没在字典里留下东西", bar.EntryPeers.Count, 0);

        /* ④ 挂到条目上：内置条目走 WithPeers 复制一份 */
        var settings = new BarSettings();
        BarEntries.SetPeers(settings, "文字识别", new List<string> { "wechat", "baidu" });

        BarEngineItem? shared = BarCatalog.Find("文字识别");
        Check("多模型：目录里有「文字识别」这个动作（下面几条的前提）", shared != null);
        if (shared == null) return;

        BarEngineItem? resolved = BarEntries.ResolveOne("文字识别", settings, null);
        Check("多模型：内置识别格子能解析出来", resolved != null);
        CheckEqual("多模型：解析出来的条目带上了这一格的 peers",
            string.Join(",", resolved?.Peers ?? new List<string>()), "wechat,baidu");
        CheckEqual("多模型：共享单例自己没被改（原地写会泄漏到所有同名格）", shared.Peers.Count, 0);
        Check("多模型：配了 peers 时返回的是副本（不是目录里那个实例）",
            resolved != null && !ReferenceEquals(resolved, shared));

        /* ⑤ 没配 peers 时**原样返回同一个实例**：780 条绝大多数都没配，
         *    每次弹横条多分配 780 个对象不值。 */
        var blank = new BarSettings();
        Check("多模型：没配 peers 时原样返回目录里那个实例",
            ReferenceEquals(BarEntries.ResolveOne("文字识别", blank, null), shared));

        /* ⑥ 落盘往返：EntryPeers 必须跟着 BarSettings 一起存得住（T01 的 Clone/清洗不许把它吃掉） */
        BarSettings copy = settings.Clone();
        CheckEqual("多模型：深拷贝把 EntryPeers 带过来了",
            string.Join(",", BarEntries.PeersFor(copy, "文字识别")), "wechat,baidu");

        string json = JsonSerializer.Serialize(settings);
        BarSettings? reloaded = JsonSerializer.Deserialize<BarSettings>(json);
        Check("多模型：序列化再读回来不丢", reloaded != null);
        CheckEqual("多模型：读回来之后 peers 还在",
            string.Join(",", BarEntries.PeersFor(reloaded, "文字识别")), "wechat,baidu");
    }

    /// <summary>
    /// 执行侧接线：<c>goto</c>/动作分派里，OCR 那一路要把 <see cref="BarEngineItem.Peers"/>
    /// <b>原样</b>交给宿主；回落全局**只在宿主里做一次**。
    ///
    /// 为什么"原样"很要紧：如果执行器顺手也回落一次，那么"这一格特意清空了 peers"
    /// （= 用全局）和"这一格没配"会变成两件事，而它们本来就该是同一件事。
    /// </summary>
    private static void TestBarOcrPeersWiring()
    {
        IQaActionHost? savedHost = BarExecutor.Host;

        try
        {
            var fake = new FakeQaHost();
            BarExecutor.Host = fake;

            /* ① 条目上配了两家 → 原样传到宿主 */
            var withPeers = new BarEngineItem
            {
                Name = "文字识别",
                Kind = "ocr",
                Peers = new List<string> { "wechat", "baidu" },
            };
            Check("多模型：带 peers 的识别条目能执行", BarExecutor.Execute(withPeers, ""));
            CheckEqual("多模型：宿主被叫了一次", fake.OcrCalls, 1);
            CheckEqual("多模型：两家原样传到宿主",
                string.Join(",", fake.LastPeers ?? new List<string>()), "wechat,baidu");

            /* ② 条目上没配 → 传空表，**不在执行侧回落全局** */
            fake.Reset();
            var noPeers = new BarEngineItem { Name = "文字识别", Kind = "ocr" };
            Check("多模型：没配 peers 的识别条目也能执行", BarExecutor.Execute(noPeers, ""));
            CheckEqual("多模型：没配时传的是空表（回落是宿主的事）",
                fake.LastPeers?.Count ?? -1, 0);

            /* ③ 端到端：配置 → 解析 → 执行，整条链走一遍。
             *    这条是"配了到底生效没有"的守门断言 —— 少一站就会红。 */
            fake.Reset();
            var settings = new BarSettings { Items = new List<string> { "文字识别" } };
            BarEntries.SetPeers(settings, "文字识别", new List<string> { "tencent" });

            List<BarEngineItem> resolved = BarEntries.Resolve(settings.Items, settings);
            CheckEqual("多模型：端到端——解析出一条", resolved.Count, 1);
            if (resolved.Count == 1)
            {
                Check("多模型：端到端——执行成功", BarExecutor.Execute(resolved[0], ""));
                CheckEqual("多模型：端到端——配的那家真的到了宿主",
                    string.Join(",", fake.LastPeers ?? new List<string>()), "tencent");
            }
        }
        finally
        {
            BarExecutor.Host = savedHost;
        }
    }
}
