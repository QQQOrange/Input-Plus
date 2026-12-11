using System;
using System.Collections.Generic;
using InputPlus.Core.Bar;

namespace InputPlus;

/// <summary>
/// 自检：划词横条的**数据模型层**（T01）—— token 解析、旧配置迁移、三张新表的清洗、
/// 以及"设置页保存不丢新条目"那个守门用例。
///
/// 这批用例全部**只造内存对象**：不读真实 settings.json、不落盘、不建窗口、不联网
/// （<c>docs/DATA-LOSS-POSTMORTEM-2026-11-17.md</c> 之后，任何碰真实配置的用例都要单独论证）。
/// 需要引擎目录时走 <see cref="BarCatalog.Everything"/>（只读内嵌资源）。
///
/// 方法名都带 <c>BarEntries</c>／<c>EngineDef</c>／<c>GoEntry</c>，
/// 于是 <c>--selftest --only=BarEntries</c> 能单独跑这一组。
/// </summary>
public static partial class SelfTest
{
    /// <summary>
    /// 旧配置的**迁移恒等性**：这是本任务的核心验收 —— 老用户升级之后横条观感必须一模一样。
    ///
    /// 三条产品口径（2026-12-11 拍板，与设计文档 §1.4 的差异已记录）：
    ///   ① 不做去重 —— <c>["百度","百度","必应"]</c> 必须还是三个格子；
    ///   ② 未知 token 保留在 Items 里（Resolve 时跳过），删掉就再也回不来；
    ///   ③ 空列表仍灌 <see cref="BarCatalog.DefaultItems"/>（既有行为，不重复灌）。
    /// </summary>
    private static void TestBarEntriesLegacyMigration()
    {
        /* ① 真实老配置形状：只有 Items，三张新表全缺（反序列化出来是空表 + 版本 0）。 */
        var legacy = new BarSettings
        {
            Items = new List<string> { "百度", "|", "必应" },
            EntriesVersion = 0,
        };
        legacy.EnsureDefaults();

        CheckEqual("旧配置：元素数不变", legacy.Items.Count, 3);
        CheckEqual("旧配置：顺序与内容逐元素相等", string.Join(",", legacy.Items), "百度,|,必应");
        Check("旧配置：分隔线仍在第 2 位",
            legacy.Items.Count == 3 && BarCatalog.IsSeparatorName(legacy.Items[1]),
            legacy.Items.Count == 3 ? legacy.Items[1] : "(条数不对)");
        CheckEqual("旧配置：迁移后打上版本戳", legacy.EntriesVersion, 1);

        /* ② 幂等：连跑三次，序列化结果必须逐字相同。
         * （幂等不做的话，每次启动都会在用户文件里写一遍，那是"配置自己会变"的经典来源。） */
        string first = string.Join("\u0001", legacy.Items);
        legacy.EnsureDefaults();
        legacy.EnsureDefaults();
        CheckEqual("旧配置：EnsureDefaults 幂等（三次结果相同）",
            string.Join("\u0001", legacy.Items), first);
        CheckEqual("旧配置：版本戳不会被重复迁移改写", legacy.EntriesVersion, 1);

        /* ③ 重复 token **不去重**：两个百度是两个格子，这是合法布局。 */
        var dup = new BarSettings
        {
            Items = new List<string> { "百度", "百度", "必应" },
        };
        dup.EnsureDefaults();
        CheckEqual("重复 token 不去重：仍是 3 项", dup.Items.Count, 3);
        Check("重复 token 不去重：前两项同名",
            dup.Items.Count == 3 && dup.Items[0] == "百度" && dup.Items[1] == "百度",
            string.Join(",", dup.Items));

        List<BarEngineItem> dupResolved = BarEntries.Resolve(dup.Items, dup);
        CheckEqual("重复 token 不去重：Resolve 也产出 3 项", dupResolved.Count, 3);
        Check("重复 token 不去重：前两项渲染成同一条引擎",
            dupResolved.Count == 3 && dupResolved[0].Name == dupResolved[1].Name,
            dupResolved.Count == 3 ? dupResolved[0].Name + " / " + dupResolved[1].Name : "(条数不对)");

        /* ④ 未知 token：**保留在 Items 里**，Resolve 跳过、不抛。 */
        var unknown = new BarSettings { Items = new List<string> { "zzz" } };
        unknown.EnsureDefaults();
        CheckEqual("未知 token：Items 里仍然留着", unknown.Items.Count, 1);
        List<BarEngineItem> unknownResolved = BarEntries.Resolve(unknown.Items, unknown);
        CheckEqual("未知 token：Resolve 跳过它", unknownResolved.Count, 0);

        /* ⑤ 悬空 c:/g:：同样保留（"表恢复后能复活"），同样跳过。 */
        var dangling = new BarSettings
        {
            Items = new List<string> { "c:nope", "g:deadbeef", "百度" },
        };
        dangling.EnsureDefaults();
        CheckEqual("悬空 c:/g:：Items 三条一条不删", dangling.Items.Count, 3);
        CheckEqual("悬空 c:/g:：Resolve 只出百度那一条",
            BarEntries.Resolve(dangling.Items, dangling).Count, 1);

        /* ⑥ 空列表 → 默认 10 条（3 个动作 + QA 的 7 个）。 */
        var blank = new BarSettings { Items = new List<string>() };
        blank.EnsureDefaults();
        CheckEqual("空 Items：灌默认 10 条", blank.Items.Count, BarCatalog.DefaultItems.Count);
        CheckEqual("空 Items：默认条数就是 10", blank.Items.Count, 10);

        /* ⑦ 空白 / null 元素被清掉（这是 Normalize 唯一"删东西"的地方）。 */
        var messy = new BarSettings { Items = new List<string> { " 百度 ", "", "   ", "必应" } };
        messy.EnsureDefaults();
        CheckEqual("空白 token：只留下两条", messy.Items.Count, 2);
        CheckEqual("空白 token：Trim 过", string.Join(",", messy.Items), "百度,必应");
    }

    /// <summary>
    /// <see cref="BarEntries.ResolveOne"/> 的分派：内置 / 分隔线 / 自定义 / 直达 / 未知。
    ///
    /// 内置表用 <see cref="BarCatalog.Everything"/>（只读内嵌资源），
    /// 自定义与直达用内存对象 —— 全部离线可证。
    /// </summary>
    private static void TestBarEntriesResolve()
    {
        IReadOnlyList<BarEngineItem> builtin = BarCatalog.Everything;

        var bar = new BarSettings();
        bar.CustomEngines.Add(new EngineDef
        {
            Id = "c:my1",
            Name = "我的搜索",
            Kind = "search",
            Url = "https://example.com/s?q=%s",
            IconFile = "my1.png",
            Inset = 0.9,
            Category = "自定义",
        });
        bar.GoEntries.Add(new GoEntry
        {
            Id = "g:go1",
            Type = "url",
            Target = "https://example.com/",
            Name = "示例站",
            Note = "测试用",
        });

        /* ① 内置引擎名。 */
        BarEngineItem? baidu = BarEntries.ResolveOne("百度", bar, builtin);
        Check("内置：百度能解析出来", baidu != null && baidu.Name == "百度");
        Check("内置：来源标记仍是空（兼容旧图标表按名字取键）",
            baidu != null && baidu.Source.Length == 0 && baidu.Id.Length == 0,
            baidu == null ? "(null)" : baidu.Source + "/" + baidu.Id);

        /* ② 分隔线。 */
        BarEngineItem? sep = BarEntries.ResolveOne("|", bar, builtin);
        Check("分隔线：解析成 sep 条目", sep != null && BarCatalog.IsSeparator(sep));

        /* ③ 自定义引擎：Name / Url / Kind / 来源 / id 全部对得上。 */
        BarEngineItem? custom = BarEntries.ResolveOne("c:my1", bar, builtin);
        Check("自定义：能解析出来", custom != null);
        CheckEqual("自定义：Name 取 EngineDef.Name", custom?.Name ?? "", "我的搜索");
        CheckEqual("自定义：Url 原样搬", custom?.Url ?? "", "https://example.com/s?q=%s");
        CheckEqual("自定义：Kind 原样搬", custom?.Kind ?? "", "search");
        CheckEqual("自定义：Id 是稳定 id", custom?.Id ?? "", "c:my1");
        Check("自定义：IsCustom 为真", custom != null && custom.IsCustom);
        Check("自定义：CanRun 为真（search 带 %s）", custom != null && custom.CanRun);
        CheckNear("自定义：内缩带过来", (float)(custom?.Inset ?? 0), 0.9f);
        CheckEqual("自定义：图标文件名带过来", custom?.IconFile ?? "", "my1.png");

        /* ④ 智能直达：IsGo 为真、载荷是最初那条对象。 */
        BarEngineItem? go = BarEntries.ResolveOne("g:go1", bar, builtin);
        Check("直达：能解析出来", go != null);
        Check("直达：IsGo 为真", go != null && go.IsGo);
        Check("直达：IsGoto 与 IsGo 同义", go != null && go.IsGoto == go.IsGo);
        CheckEqual("直达：Kind 是 goto", go?.Kind ?? "", "goto");
        Check("直达：CanRun 为真（否则面板里是灰的、点不动）", go != null && go.CanRun);
        Check("直达：Go 载荷非空且指向同一条", go?.Go != null && ReferenceEquals(go.Go, bar.GoEntries[0]));
        CheckEqual("直达：Name 用 GoEntry.Name", go?.Name ?? "", "示例站");

        /* ⑤ 未知 / 悬空：一律 null，且**不抛**。 */
        Check("未知：c: 指向不存在的 id → null", BarEntries.ResolveOne("c:不存在", bar, builtin) == null);
        Check("未知：g: 指向不存在的 id → null", BarEntries.ResolveOne("g:nope", bar, builtin) == null);
        Check("未知：普通未知名字 → null", BarEntries.ResolveOne("zzz", bar, builtin) == null);
        Check("未知：空串 / null → null",
            BarEntries.ResolveOne("", bar, builtin) == null && BarEntries.ResolveOne(null, bar, builtin) == null);

        List<BarEngineItem> mixed = BarEntries.Resolve(
            new[] { "c:不存在", "百度", "zzz", "c:my1", "|", "g:go1" }, bar, builtin);
        CheckEqual("混合列表：只跳过不认识的两条", mixed.Count, 4);
        Check("混合列表：顺序保持（百度 → 我的搜索 → 分隔线 → 示例站）",
            mixed.Count == 4 && mixed[0].Name == "百度" && mixed[1].Name == "我的搜索"
            && BarCatalog.IsSeparator(mixed[2]) && mixed[3].IsGo,
            string.Join(",", mixed.ConvertAll(x => x.Name)));

        /* ⑥ IsStructural：结构 token 的判据只此一处（merge 保护靠它）。 */
        Check("IsStructural：`|` 是结构 token", BarEntries.IsStructural("|"));
        Check("IsStructural：`c:x` 是结构 token", BarEntries.IsStructural("c:x"));
        Check("IsStructural：`g:x` 是结构 token", BarEntries.IsStructural("g:x"));
        Check("IsStructural：引擎名不是", !BarEntries.IsStructural("百度"));
        Check("IsStructural：大写前缀不是（只能是路径/畸形，不做半天猜测）",
            !BarEntries.IsStructural("C:x") && !BarEntries.IsStructural("G:x"));
        Check("IsStructural：null / 空串不是",
            !BarEntries.IsStructural(null) && !BarEntries.IsStructural("  "));
        Check("IsStructural：`h:` 不是（本次未实现，不许粘在横条上）",
            !BarEntries.IsStructural("h:组一"));

        /* ⑦ 「最近用过」本次**仍只认引擎名**：自定义引擎与直达条目不会从 Recent 进来
         *    （P1 才改成存 id）。这条钉的是产品口径，不是实现细节。 */
        var recentBar = new BarSettings { Items = new List<string> { "必应" } };
        recentBar.Recent = new List<string> { "百度", "c:my1", "g:go1" };
        recentBar.CustomEngines.Add(new EngineDef { Id = "c:my1", Name = "我的搜索", Url = "https://e/?q=%s" });
        recentBar.GoEntries.Add(new GoEntry { Id = "g:go1", Type = "url", Target = "https://e/", Name = "示例" });

        List<BarEngineItem> withRecent = BarEntries.ResolveFromSettings(recentBar, includeRecent: true);
        CheckEqual("最近用过：只认出引擎名，c:/g: 不进最近列表", withRecent.Count, 2);
        Check("最近用过：第一条是最近用过的引擎",
            withRecent.Count == 2 && withRecent[0].Name == "百度",
            withRecent.Count == 2 ? withRecent[0].Name : "(条数不对)");
        Check("最近用过：横条正文照旧解析",
            withRecent.Count == 2 && withRecent[1].Name == "必应",
            withRecent.Count == 2 ? withRecent[1].Name : "(条数不对)");
    }

    /// <summary>
    /// <see cref="BarEntries.Normalize(BarSettings?)"/> 对三张新表的清洗。
    ///
    /// 每一条都对应一个"用户手改 json 之后会静默出问题"的场景。
    /// </summary>
    private static void TestBarEntriesTables()
    {
        var bar = new BarSettings();

        /* ① EngineDef：空 id 的条目被丢（没有 id 就无法被 Items 引用，
         *    留着只会在设置页长出一行删不掉的死条目）。 */
        bar.CustomEngines.Add(new EngineDef { Id = "", Name = "没有 id", Kind = "search" });
        /* ② id 缺前缀 → 补 c:。
         * ③ Kind 非法 → 回落 search。 */
        bar.CustomEngines.Add(new EngineDef { Id = "baidu-map", Name = "地图", Kind = "bogus" });
        /* ④ Name 空 → 用 id。 */
        bar.CustomEngines.Add(new EngineDef { Id = "c:no-name", Name = "", Kind = "open", Url = "https://x" });
        /* ⑤ 重复 id 只留第一个。 */
        bar.CustomEngines.Add(new EngineDef { Id = "c:baidu-map", Name = "重复的", Kind = "search" });

        /* ⑥ GoEntry：Target 空 → 整条丢；Type 非法 → url；Probe 非法 → 空。
         * ⑦ Name 空 → 用主机名。 */
        bar.GoEntries.Add(new GoEntry { Id = "g:1", Type = "ftp", Target = "", Name = "空目标" });
        bar.GoEntries.Add(new GoEntry { Id = "g:2", Type = "ftp", Target = "https://a.example.com/x", Name = "", Probe = "weird" });

        /* ⑧ EntryPeers：游离键剪掉、值去空去重（忽略大小写）、空值整条丢。 */
        bar.Items = new List<string> { "文字识别", "c:baidu-map" };
        bar.EntryPeers["c:gone"] = new List<string> { "baidu" };
        bar.EntryPeers["文字识别"] = new List<string> { "", "baidu", " Baidu ", "  " };
        bar.EntryPeers["c:baidu-map"] = new List<string>();

        BarEntries.Normalize(bar);

        CheckEqual("引擎表：空 id 的条目被丢掉（4 条进 → 2 条留）", bar.CustomEngines.Count, 2);
        Check("引擎表：重复 id 的那条（Name=重复的）没留下",
            bar.CustomEngines.Count(x => x.Name == "重复的") == 0);
        CheckEqual("引擎表：id 自动补 c: 前缀", bar.CustomEngines[0].Id, "c:baidu-map");
        CheckEqual("引擎表：非法 Kind 回落 search", bar.CustomEngines[0].Kind, "search");
        CheckEqual("引擎表：Name 保留用户的值", bar.CustomEngines[0].Name, "地图");
        CheckEqual("引擎表：空 Name 用 id 兜底", bar.CustomEngines[1].Name, "c:no-name");
        CheckEqual("引擎表：重复 id 只留第一个", bar.CustomEngines.Count(x => x.Id == "c:baidu-map"), 1);

        CheckEqual("直达表：空 Target 的条目被丢掉", bar.GoEntries.Count, 1);
        CheckEqual("直达表：非法 Type 回落 url", bar.GoEntries[0].Type, "url");
        CheckEqual("直达表：空 Name 用主机名兜底", bar.GoEntries[0].Name, "a.example.com");
        CheckEqual("直达表：非法 Probe 清空", bar.GoEntries[0].Probe, "");

        CheckEqual("按格多模型：游离键被剪掉", bar.EntryPeers.Count, 1);
        Check("按格多模型：只剩 Items 里那条", bar.EntryPeers.ContainsKey("文字识别"));
        CheckEqual("按格多模型：值去空 / 忽略大小写去重",
            string.Join(",", bar.EntryPeers["文字识别"]), "baidu");
        Check("按格多模型：空值整条丢（空 = 用全局由'键不存在'表达）",
            !bar.EntryPeers.ContainsKey("c:baidu-map"));

        /* ⑨ 三张表被写成 null 时不许炸（反序列化的 "CustomEngines": null）。 */
        var nulled = new BarSettings
        {
            Items = new List<string> { "百度" },
            CustomEngines = null!,
            GoEntries = null!,
            EntryPeers = null!,
        };
        nulled.EnsureDefaults();
        Check("null 表兜底：三张表都被补成空实例",
            nulled.CustomEngines != null && nulled.GoEntries != null && nulled.EntryPeers != null);
        CheckEqual("null 表兜底：Items 不受影响", string.Join(",", nulled.Items), "百度");

        /* ⑩ id 前缀折小写只对"形体确实是 id"的 token 生效 ——
         *    `C:\Windows` 这种盘符路径一个字都不许动。 */
        CheckEqual("前缀小写：C:my1 → c:my1",
            string.Join(",", BarEntries.Normalize(new[] { "C:my1" })), "c:my1");
        CheckEqual("前缀小写：G:abc → g:abc",
            string.Join(",", BarEntries.Normalize(new[] { "G:abc" })), "g:abc");
        CheckEqual("前缀小写：盘符路径原样保留",
            string.Join(",", BarEntries.Normalize(new[] { @"C:\Windows\System32" })), @"C:\Windows\System32");

        /* ⑪ 新 id 的生成：唯一、形状合法、可读。 */
        var ids = new BarSettings();
        string id1 = BarEntries.NewId(ids, "地图");
        ids.CustomEngines.Add(new EngineDef { Id = id1, Name = "地图" });
        string id2 = BarEntries.NewId(ids, "地图");
        Check("新引擎 id：两次生成不同", id1 != id2, id1 + " / " + id2);
        Check("新引擎 id：都以 c: 开头", id1.StartsWith("c:", StringComparison.Ordinal)
                                          && id2.StartsWith("c:", StringComparison.Ordinal), id1 + " / " + id2);
        Check("新引擎 id：主体符合 [a-z0-9-]",
            EngineDef.IsWellFormedId(id1) && EngineDef.IsWellFormedId(id2), id1 + " / " + id2);
        CheckEqual("新引擎 id：中文名的兜底 slug 是 e", id1, "c:e");
        CheckEqual("新引擎 id：重名加序号", id2, "c:e-2");

        string goId = BarEntries.NewGoId(ids);
        Check("新直达 id：以 g: 开头且 8 位", EngineDef.IsWellFormedId(goId) && goId.Length == 10, goId);

        /* ⑫ hotkey 型自定义引擎：Keys 搬到 Hotkey、Path 搬到 AppPath、Url 清空
         *    （URL 里放键位会让执行侧把它当网址打开）。 */
        var hkBar = new BarSettings();
        hkBar.CustomEngines.Add(new EngineDef
        {
            Id = "c:hk1", Name = "重开标签", Kind = "hotkey",
            Keys = "ctrl+shift+t", Path = @"C:\x\app.exe", Url = "不该保留",
        });
        BarEntries.Normalize(hkBar);
        BarEngineItem? hk = BarEntries.ResolveOne("c:hk1", hkBar, BarCatalog.Everything);
        CheckEqual("自定义 hotkey：Keys → Hotkey", hk?.Hotkey ?? "", "ctrl+shift+t");
        CheckEqual("自定义 hotkey：Path → AppPath", hk?.AppPath ?? "", @"C:\x\app.exe");
        CheckEqual("自定义 hotkey：Url 被清空", hk?.Url ?? "(null)", "");
    }

    /// <summary>
    /// **防数据丢失主用例**：设置页保存（勾选 → <see cref="BarCatalog.MergeKeepingSeparators"/>）
    /// 之后，分隔线、自定义引擎、直达条目必须都还在。
    ///
    /// 这条对应设计 §5.2 风险 ①：<c>SelectedNames()</c> 只遍历引擎目录，
    /// <c>c:</c>/<c>g:</c> 根本不在那份目录里，于是用户改一次透明度就会
    /// "自建引擎和直达条目集体消失、日志零字"。本次把判据收进
    /// <see cref="BarEntries.IsStructural"/>，这条用例就是它的守门人。
    ///
    /// <para>
    /// ⚠ <b>T04c 之后这条用例有两副面孔</b>，必须分开断言：
    /// · 传 <c>bar = null</c>（定义查不到）→ 悬空 token **照旧保住**，这是老配置的兼容面；
    /// · 传真实的 <c>bar</c> 且定义还在、但没进 selected → **不许补回来**，
    ///   那正是"用户在设置页取消了自建引擎"这一动作的全部意思。
    /// 两者混为一谈就会写出"取消勾选无效"或者"取消勾选等于删除配置"两种反向 bug。
    /// </para>
    /// </summary>
    private static void TestBarEntriesSurvivePickerSave()
    {
        var before = new List<string> { "|", "百度", "c:my1", "必应", "g:go1" };
        List<string> merged = BarCatalog.MergeKeepingSeparators(new[] { "百度", "必应" }, before, null);

        Check("保存不丢分隔线", merged.Contains("|"), string.Join(",", merged));
        Check("保存不丢自定义引擎（定义查不到 = 悬空 token，仍保住）",
            merged.Contains("c:my1"), string.Join(",", merged));
        Check("保存不丢智能直达（定义查不到 = 悬空 token，仍保住）",
            merged.Contains("g:go1"), string.Join(",", merged));
        CheckEqual("保存后结构 token 的位置仍在原邻居后面",
            string.Join(",", merged), "|,百度,c:my1,必应,g:go1");

        /* 用户取消勾选一项：结构 token 仍跟着它原来的邻居，不许漂到最前面。 */
        merged = BarCatalog.MergeKeepingSeparators(new[] { "必应" }, before, null);
        CheckEqual("取消前一项勾选：结构 token 不漂移",
            string.Join(",", merged), "|,c:my1,必应,g:go1");

        /* 两条分隔线是合法布局，merge 之后仍是两条（不许被压成一条）。 */
        merged = BarCatalog.MergeKeepingSeparators(new[] { "百度", "必应" },
            new List<string> { "|", "百度", "|", "必应" }, null);
        int seps = 0;
        foreach (string token in merged) if (BarCatalog.IsSeparatorName(token)) seps++;
        CheckEqual("两条分隔线都保住", seps, 2);
        CheckEqual("两条分隔线：位置也对", string.Join(",", merged), "|,百度,|,必应");

        /* 反向：selected 里**已经带着** c:/g:（T04 的 SelectedIds 回来时就是那样），
         * 不许补成两条。 */
        merged = BarCatalog.MergeKeepingSeparators(new[] { "百度", "c:my1", "必应" }, before, null);
        CheckEqual("selected 已含 c: 时不重复插入", CountOf(merged, "c:my1"), 1);
        CheckEqual("selected 已含 c: 时整体顺序不变",
            string.Join(",", merged), "|,百度,c:my1,必应,g:go1");

        /* 没有旧列表（第一次保存）→ 原样返回，不许凭空塞结构 token。 */
        CheckEqual("没有旧列表时不无中生有",
            string.Join(",", BarCatalog.MergeKeepingSeparators(new[] { "百度" }, null, null)), "百度");

        /* ── 守门断言 ②：取消勾选一个自建引擎 ──
         * 定义还在（bar.CustomEngines 里那条原封不动）、但用户没勾它：
         * 它必须从 Items 里消失，而定义本身**还在表里**（下次还能勾回来）。
         * 这两个断言缺一不可：只断言前半句会漏掉"顺手把定义删了"的实现，
         * 只断言后半句会漏掉"取消无效"的实现。 */
        var bar = new BarSettings { Items = new List<string>(before) };
        bar.CustomEngines.Add(new EngineDef
        {
            Id = "c:my1", Name = "我的搜索", Kind = "search", Url = "https://e.com/?q=%s",
        });
        bar.GoEntries.Add(new GoEntry
        {
            Id = "g:go1", Type = "url", Target = "https://e.com/", Name = "示例",
        });

        merged = BarCatalog.MergeKeepingSeparators(new[] { "百度", "必应" }, before, bar);
        CheckEqual("取消勾选：自建引擎从 Items 里消失", CountOf(merged, "c:my1"), 0);
        CheckEqual("取消勾选：直达条目从 Items 里消失", CountOf(merged, "g:go1"), 0);
        Check("取消勾选：分隔线仍在", merged.Contains("|"), string.Join(",", merged));
        CheckEqual("取消勾选：定义仍在 CustomEngines 里（不许顺手删）",
            bar.CustomEngines.Count, 1);
        CheckEqual("取消勾选：定义仍在 GoEntries 里（不许顺手删）",
            bar.GoEntries.Count, 1);
        CheckEqual("取消勾选：定义 id 未被改写", bar.CustomEngines[0].Id ?? "", "c:my1");
        Check("取消勾选：定义仍能解析回来（IsDefined 为真）",
            BarEntries.IsDefined(bar, "c:my1"), "c:my1");

        /* 勾着的自建引擎必须还在，且只出现一次 —— 与"取消"那一半形成对照，
         * 避免实现干脆把 c: 全丢掉（那样这半句会绿、上一条会红，但只有两条都在才叫对）。 */
        merged = BarCatalog.MergeKeepingSeparators(new[] { "百度", "c:my1", "g:go1" }, before, bar);
        CheckEqual("勾上的自建引擎仍在", CountOf(merged, "c:my1"), 1);
        CheckEqual("勾上的直达条目仍在", CountOf(merged, "g:go1"), 1);
        Check("勾上的自建引擎位置没漂", merged.IndexOf("c:my1") < merged.IndexOf("g:go1"),
            string.Join(",", merged));
    }

    /// <summary>
    /// <see cref="BarSettings.Clone"/> 必须**深拷**三张新表。
    ///
    /// 本仓已经因为 Clone 漏字段出过 <c>GridPages</c> 回退事故：
    /// 症状是"点一次取消，用户刚配的东西没了"，而日志里什么都没有。
    /// </summary>
    private static void TestBarEntriesClone()
    {
        var bar = new BarSettings
        {
            Items = new List<string> { "百度", "c:my1", "|", "g:go1" },
            EntriesVersion = 1,
        };
        bar.CustomEngines.Add(new EngineDef
        {
            Id = "c:my1", Name = "我的搜索", Kind = "search",
            Url = "https://e.com/?q=%s", Alias = new List<string> { "wd" },
        });
        bar.GoEntries.Add(new GoEntry { Id = "g:go1", Type = "url", Target = "https://e.com/", Name = "示例" });
        bar.EntryPeers["c:my1"] = new List<string> { "baidu", "bing" };

        BarSettings copy = bar.Clone();

        CheckEqual("深拷贝：Items 内容相同", string.Join(",", copy.Items), string.Join(",", bar.Items));
        CheckEqual("深拷贝：自定义引擎带过来了", copy.CustomEngines.Count, 1);
        CheckEqual("深拷贝：直达条目带过来了", copy.GoEntries.Count, 1);
        CheckEqual("深拷贝：按格多模型带过来了", copy.EntryPeers.Count, 1);
        CheckEqual("深拷贝：版本戳带过来了", copy.EntriesVersion, 1);

        Check("深拷贝：CustomEngines 不是同一个 List", !ReferenceEquals(copy.CustomEngines, bar.CustomEngines));
        Check("深拷贝：EngineDef 不是同一个实例",
            !ReferenceEquals(copy.CustomEngines[0], bar.CustomEngines[0]));
        Check("深拷贝：GoEntry 不是同一个实例",
            !ReferenceEquals(copy.GoEntries[0], bar.GoEntries[0]));
        Check("深拷贝：EntryPeers 不是同一个 Dictionary",
            !ReferenceEquals(copy.EntryPeers, bar.EntryPeers));
        Check("深拷贝：peers 内层 List 也不是同一个",
            !ReferenceEquals(copy.EntryPeers["c:my1"], bar.EntryPeers["c:my1"]));

        /* 真的改副本 —— 原件必须一个字都不动（"取消"的全部意义）。 */
        copy.CustomEngines[0].Name = "改过的名字";
        copy.CustomEngines[0].Alias.Add("new");
        copy.GoEntries[0].Target = "https://changed/";
        copy.EntryPeers["c:my1"].Add("gear");
        copy.Items.Add("必应");

        CheckEqual("改副本：原件的引擎名不变", bar.CustomEngines[0].Name, "我的搜索");
        CheckEqual("改副本：原件的引擎别名不变", bar.CustomEngines[0].Alias.Count, 1);
        CheckEqual("改副本：原件的直达目标不变", bar.GoEntries[0].Target, "https://e.com/");
        CheckEqual("改副本：原件的 peers 不变", bar.EntryPeers["c:my1"].Count, 2);
        CheckEqual("改副本：原件的 Items 不变", bar.Items.Count, 4);
    }

    private static int CountOf(IReadOnlyList<string> list, string token)
    {
        int n = 0;
        for (int i = 0; i < list.Count; i++)
        {
            if (string.Equals(list[i], token, StringComparison.Ordinal)) n++;
        }
        return n;
    }
}
