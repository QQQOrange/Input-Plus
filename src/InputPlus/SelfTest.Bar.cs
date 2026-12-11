using System;
using System.Text.Json;
using InputPlus.Core;
using InputPlus.Core.Bar;
using InputPlus.Core.Settings;

namespace InputPlus;

/// <summary>
/// 自检：划词横条（v1.8）。
///
/// 只验**不碰界面、不碰网络**的那部分：目录能不能加载、转义对不对、配置存得住、
/// CopyInto 有没有漏。真正"弹出来长什么样"由 <c>--bar-demo</c> 那条日志负责 ——
/// 自检里建窗口会在无人值守环境下弹出一块浮条，那是污染而不是验证。
/// </summary>
public static partial class SelfTest
{
    /// <summary>目录本身：条数 / 分类 / toolbar。三个数字是转换脚本的验收标准，掉一条就红。</summary>
    private static void TestBarCatalog()
    {
        Check("横条目录加载成功", BarCatalog.LoadError.Length == 0, BarCatalog.LoadError);
        CheckEqual("横条引擎条数", BarCatalog.All.Count, 777);
        CheckEqual("横条分类数", BarCatalog.Categories.Count, 27);
        CheckEqual("横条 toolbar 条数", BarCatalog.DefaultToolbar.Count, 7);

        /* toolbar 里那 7 个名字必须都能在分类表里找到 —— 否则默认横条会少几个格子，
         * 而用户看到的是"默认就有 5 个"，根本想不到是名字对不上。 */
        int resolved = 0;
        foreach (string name in BarCatalog.DefaultToolbar)
        {
            if (BarCatalog.Find(name) != null) resolved++;
        }
        CheckEqual("toolbar 每个名字都能解析", resolved, BarCatalog.DefaultToolbar.Count);

        /* 每一条的 Category 都非空：设置页按它分组，空了就会冒出一个标题为空白的分组。 */
        int noCategory = 0;
        foreach (BarEngineItem item in BarCatalog.All)
        {
            if (string.IsNullOrEmpty(item.Category)) noCategory++;
        }
        CheckEqual("每条引擎都有分类", noCategory, 0);
    }

    /// <summary>所有 search 类都必须带 <c>%s</c>，否则拼出来的 URL 会把选中文字丢掉。</summary>
    private static void TestBarSearchUrls()
    {
        int search = 0;
        int bad = 0;
        foreach (BarEngineItem item in BarCatalog.All)
        {
            if (!item.IsSearch) continue;
            search++;
            if (!item.Url.Contains("%s", StringComparison.Ordinal)) bad++;
        }
        Check("横条里确实有 search 类引擎", search > 0, search.ToString());
        CheckEqual("每个 search 引擎的 Url 都含 %s", bad, 0);

        /* open 类反过来：没有 %s 才对，出现 %s 说明转换时把搜索和打开搞混了。 */
        int openWithPlaceholder = 0;
        foreach (BarEngineItem item in BarCatalog.All)
        {
            if (item.IsOpen && item.Url.Contains("%s", StringComparison.Ordinal)) openWithPlaceholder++;
        }
        CheckEqual("open 类不该含 %s", openWithPlaceholder, 0);
    }

    /// <summary>URL 转义：中文 / 空格 / & 三条是最容易错的。</summary>
    private static void TestBarUrlEscaping()
    {
        var item = new BarEngineItem
        {
            Name = "自检",
            Kind = "search",
            Url = "https://example.invalid/s?q=%s",
        };

        /* 输入故意是「中 文&x」——一个字符串同时测三件事：多字节、空格、&。
         * 注意中文之间那个空格，所以两个汉字的转义**不是**连着的
         * （实际是 %E4%B8%AD%20%E6%96%87），断言必须分开写。 */
        string url = BarExecutor.BuildUrl(item, "中 文&x");

        Check("中文被百分号转义（中）", url.Contains("%E4%B8%AD", StringComparison.OrdinalIgnoreCase), url);
        Check("中文被百分号转义（文）", url.Contains("%E6%96%87", StringComparison.OrdinalIgnoreCase), url);
        Check("空格转成 %20", url.Contains("%20", StringComparison.Ordinal), url);
        /* 空格绝不能变成 +：GET 的 query 里 + 代表"一个加号"，
         * 用户搜「C++ 教程」时会变成搜「C  教程」。 */
        Check("空格没有变成 +", !url.Contains('+', StringComparison.Ordinal), url);
        Check("& 被转义成 %26", url.Contains("%26x", StringComparison.OrdinalIgnoreCase), url);
        Check("占位符 %s 已被替换掉", !url.Contains("%s", StringComparison.Ordinal), url);

        /* open 类不该拿文字去拼：传进去什么都应当原样返回。 */
        var openItem = new BarEngineItem { Name = "首页", Kind = "open", Url = "https://example.invalid/" };
        CheckEqual("open 类原样返回", BarExecutor.BuildUrl(openItem, "随便什么"), "https://example.invalid/");
    }

    /// <summary>配置对象必须能存能读：漏一个字段就是"设完重开就没了"。</summary>
    private static void TestBarSettingsRoundTrip()
    {
        var original = new BarSettings
        {
            Enabled = true,
            TriggerMode = "ctrl",
            Items = new System.Collections.Generic.List<string> { "百度", "Google" },
            IconSize = 34,
            Alpha = 71,
            AnchorAtMouse = true,
            Padding = 3,
            Corner = 14,
            DimAlpha = 55,
            DimDelayMs = 900,
            Animations = false,
            Position = "above",
            NotifyFeature = false,
            NotifySeconds = 7,
            UnifyIcons = false,
            RecentMax = 4,
            Recent = new System.Collections.Generic.List<string> { "Google" },
            ShowTooltip = false,
            /* v1.8.13：**故意设成 true**（出厂是 false）。设成 false 的话，
             * "没进序列化"和"就是默认值"两种情形在断言上长得一模一样 ——
             * 往返比必须让这个值偏离默认，才验得出它真的走了一趟 JSON。 */
            RegionAdjust = true,
            /* v1.8.14：浮层阴影出厂是 false，这里故意设 true（理由同上一条）。 */
            Shadow = true,
            /* 网格页（v1.8.12）：一条页 + 一条绑定。少一项就会在往返里显形。 */
            GridPages = new System.Collections.Generic.List<GridPage>
            {
                new GridPage { Name = "写作", Items = new System.Collections.Generic.List<string> { "百度", "Google" } },
                new GridPage { Name = "看图" },
            },
            GridDefault = "看图",
            GridPerApp = new System.Collections.Generic.List<GridAppRule>
            {
                new GridAppRule { App = "*chrome*", Page = "写作" },
            },
        };

        string json = JsonSerializer.Serialize(original);
        BarSettings? back = JsonSerializer.Deserialize<BarSettings>(json);
        Check("BarSettings 能反序列化回来", back != null);
        if (back == null) return;

        CheckEqual("round-trip Enabled", back.Enabled, original.Enabled);
        CheckEqual("round-trip TriggerMode", back.TriggerMode, original.TriggerMode);
        CheckEqual("round-trip Items 条数", back.Items.Count, original.Items.Count);
        CheckEqual("round-trip IconSize", back.IconSize, original.IconSize);
        CheckEqual("round-trip Alpha", back.Alpha, original.Alpha);
        CheckEqual("round-trip AnchorAtMouse", back.AnchorAtMouse, original.AnchorAtMouse);
        CheckEqual("round-trip RecentMax", back.RecentMax, original.RecentMax);
        CheckEqual("round-trip Recent 条数", back.Recent.Count, original.Recent.Count);
        CheckEqual("round-trip ShowTooltip", back.ShowTooltip, original.ShowTooltip);

        /* v1.8.8 新增的四项。不走 JSON 往返就永远发现不了"加了字段但没进序列化"，
         * 而那种失效的表现是"设置页改了、重启就没了"——用户会来回改三遍才报。 */
        CheckEqual("round-trip NeedsText", back.NeedsText, original.NeedsText);
        CheckEqual("round-trip RegionAdjust", back.RegionAdjust, original.RegionAdjust);
        CheckEqual("round-trip ShowDelayMs", back.ShowDelayMs, original.ShowDelayMs);
        CheckEqual("round-trip IdleHideSecs", back.IdleHideSecs, original.IdleHideSecs);
        CheckEqual("round-trip AwayHidePx", back.AwayHidePx, original.AwayHidePx);

        /* v1.8.8 第二轮的外观细项。这六项里只要有一个没进 settings.json，
         * 症状就是"设置页拖了滑块、横条不变 / 重启变回原样"，
         * 而界面上一点报错都没有 —— 只能靠往返比。 */
        CheckEqual("round-trip Padding", back.Padding, original.Padding);
        CheckEqual("round-trip Corner", back.Corner, original.Corner);
        CheckEqual("round-trip DimAlpha", back.DimAlpha, original.DimAlpha);
        CheckEqual("round-trip DimDelayMs", back.DimDelayMs, original.DimDelayMs);
        CheckEqual("round-trip Animations", back.Animations, original.Animations);
        CheckEqual("round-trip Shadow", back.Shadow, original.Shadow);
        CheckEqual("round-trip Position", back.Position, original.Position);

        /* v1.9.0 的「已使用」提示两项。同样靠往返比：
         * 漏进序列化的表现是"关了提示，下次启动又开始弹"。 */
        CheckEqual("round-trip NotifyFeature", back.NotifyFeature, original.NotifyFeature);
        CheckEqual("round-trip NotifySeconds", back.NotifySeconds, original.NotifySeconds);
        CheckEqual("round-trip UnifyIcons", back.UnifyIcons, original.UnifyIcons);

        /* 网格页（v1.8.12）。这三项漏进序列化的表现最隐蔽：
         * 设置页里页还在（内存里的对象），重启之后网格页退回"跟随横条"——
         * 用户会以为"这个功能本来就没做"。 */
        CheckEqual("round-trip GridPages 页数", back.GridPages.Count, original.GridPages.Count);
        CheckEqual("round-trip GridDefault", back.GridDefault, original.GridDefault);
        CheckEqual("round-trip GridPerApp 条数", back.GridPerApp.Count, original.GridPerApp.Count);
        CheckEqual("round-trip 第一页的条数", back.GridPages.Count > 0 ? back.GridPages[0].Items.Count : -1,
            original.GridPages[0].Items.Count);
        CheckEqual("round-trip 绑定的 App", back.GridPerApp.Count > 0 ? back.GridPerApp[0].App : "",
            original.GridPerApp[0].App);
    }

    /// <summary>
    /// v1.8.15：横条里的**用户自定义分隔线**（Quick Achieve 的 <c>|</c>）。
    ///
    /// 这一组钉的是三件最容易"做了但没用"的事：
    ///   ① 哨兵能被认出来（否则横条上根本不画）；
    ///   ② 它**不是可执行条目**（点它不该去开网页，也不该进 Shift 批量）；
    ///   ③ 保存时不丢（设置页是按引擎目录重建列表的，分隔线不在那份目录里）。
    /// 第 ③ 条是最隐蔽的：功能全对，但用户改一次透明度，分组线就消失了。
    /// </summary>
    private static void TestBarSeparator()
    {
        /* ① 认得出来 */
        BarEngineItem? sep = BarCatalog.Find("|");
        Check("分隔线：按 `|` 能查到", sep != null);
        Check("分隔线：kind 是 sep", sep != null && sep.Kind == "sep",
            "实际 " + (sep?.Kind ?? "(null)"));
        Check("分隔线：IsSeparator 认它", BarCatalog.IsSeparator(sep));
        Check("分隔线：IsSeparatorName 认它", BarCatalog.IsSeparatorName("|"));
        Check("分隔线：普通引擎名不算分隔线", !BarCatalog.IsSeparatorName("百度"));
        Check("分隔线：null 不算分隔线", !BarCatalog.IsSeparatorName(null));

        /* ② 不画图标（画了就会顶掉窗口自己画的那根线） */
        Check("分隔线：没有图标", BarCatalog.IconFor(sep!, 28) == null);

        /* ③ Resolve 按顺序保留，且不吞掉邻居 */
        List<BarEngineItem> resolved = BarCatalog.Resolve(new[] { "文字识别", "|", "翻译" });
        CheckEqual("分隔线：Resolve 三项都在", resolved.Count, 3);
        Check("分隔线：Resolve 中间那项是分隔线",
            resolved.Count == 3 && BarCatalog.IsSeparator(resolved[1]));
        Check("分隔线：Resolve 之后邻居没乱",
            resolved.Count == 3 && resolved[0].Name == "文字识别" && resolved[2].Name == "翻译");

        /* ④ 不可执行：点了不该打开任何东西。
         * 传真文字进去，确保"被当搜索类执行"那条路也走不通。 */
        Check("分隔线：执行它一定返回 false", !BarExecutor.Execute(sep!, "测试文字"));

        /* ⑤ 保存时保住位置 —— 设置页只勾了引擎，分隔线要从旧列表搬回来。 */
        var before = new List<string> { "A", "B", "|", "C", "D" };
        List<string> merged = BarCatalog.MergeKeepingSeparators(new[] { "A", "B", "C", "D" }, before, null);
        CheckEqual("分隔线：全选时位置不变", string.Join(",", merged), "A,B,|,C,D");

        /* 用户取消勾选 A：分隔线仍应紧跟在 B 后面（它原本的邻居），
         * 而不是因为"少了一个"就漂到最前面 —— 这是按"已落位条目数"定位的意义。 */
        merged = BarCatalog.MergeKeepingSeparators(new[] { "B", "C", "D" }, before, null);
        CheckEqual("分隔线：取消前一项勾选后仍跟着原邻居", string.Join(",", merged), "B,|,C,D");

        /* 首位的分隔线（用户就想让横条以一个分组起点开头） */
        merged = BarCatalog.MergeKeepingSeparators(new[] { "A", "B" }, new List<string> { "|", "A", "B" }, null);
        CheckEqual("分隔线：在首位时也保住", string.Join(",", merged), "|,A,B");

        /* 没有旧列表（第一次保存）→ 原样返回，不许凭空塞一根线进去 */
        merged = BarCatalog.MergeKeepingSeparators(new[] { "A", "B" }, null, null);
        CheckEqual("分隔线：没有旧列表时不无中生有", string.Join(",", merged), "A,B");
    }

    /// <summary>
    /// v1.8.15：老配置「select + 主动取词关着」的一次性升级。
    ///
    /// 这不是"某个开关坏了"，而是**升级路径上的一个空洞**：出厂值改成了 active，
    /// 可已经存在的 settings.json 不会跟着改。用户升级完看到的仍是
    /// "先按 Ctrl+C 再点左键"，而设置页上一切正常 —— 于是他的结论是
    /// "划词搜索根本没生效"（现场取证撞到的正是这一例）。
    ///
    /// 这几条钉的是**边界**，不是"能不能改"：迁移只许动那对自相矛盾的组合，
    /// 用户真实的 select 选择一个字都不许碰。
    /// </summary>
    private static void TestBarTriggerModeMigration()
    {
        /* ① 现场那一例：select + 主动取词关着 + 从没迁移过 → 变成「松手即弹」。 */
        var legacy = new AppSettings
        {
            Bar = new BarSettings { TriggerMode = "select", ActiveCapture = false },
        };
        SettingsStore.MigrateBarTriggerModeForTest(legacy);
        CheckEqual("老配置 select → 升级为 active", legacy.Bar.TriggerMode, "active");
        Check("老配置没开主动取词的 → 升级后打开", legacy.Bar.ActiveCapture);
        Check("迁移后打上标记（只做一次）", legacy.Bar.TriggerModeMigrated);

        /* ② 幂等：已经迁过的配置再跑一遍不许改动任何东西。
         * 用户迁移完又主动改回 select 时，靠的就是这个标记 —— 否则每次启动都改回 active。 */
        var again = new AppSettings
        {
            Bar = new BarSettings { TriggerMode = "select", ActiveCapture = false, TriggerModeMigrated = true },
        };
        SettingsStore.MigrateBarTriggerModeForTest(again);
        CheckEqual("已迁移过的配置：用户手改回 select 要保留", again.Bar.TriggerMode, "select");
        Check("已迁移过的配置：主动取词开关保持关着", !again.Bar.ActiveCapture);

        /* ③ 用户明确选了 select **并且**自己打开了主动取词 → 尊重，不动触发方式。
         * 这一对在语义上不矛盾（他可能只是想留着主动取词给别的入口用）。 */
        var chosen = new AppSettings
        {
            Bar = new BarSettings { TriggerMode = "select", ActiveCapture = true },
        };
        SettingsStore.MigrateBarTriggerModeForTest(chosen);
        CheckEqual("用户开着主动取词时选了 select：不覆盖", chosen.Bar.TriggerMode, "select");

        /* ④ 其它三种模式一个都不碰（ctrl / hotkey / active 都是有效选择）。 */
        foreach (string mode in new[] { "active", "ctrl", "hotkey" })
        {
            var keep = new AppSettings { Bar = new BarSettings { TriggerMode = mode, ActiveCapture = false } };
            SettingsStore.MigrateBarTriggerModeForTest(keep);
            CheckEqual("模式 " + mode + " 不被迁移改动", keep.Bar.TriggerMode, mode);
            Check("模式 " + mode + " 的主动取词开关不被迁移改动", !keep.Bar.ActiveCapture);
        }

        /* ⑤ 出厂：标记是 false，第一次启动才会真的检查一遍。 */
        Check("出厂：迁移标记是关的", !new BarSettings().TriggerModeMigrated);
        /* ⑥ 拷贝要带上标记 —— 漏了它，设置页「取消」之后下次启动会重新迁一遍。 */
        var src = new BarSettings { TriggerMode = "select", ActiveCapture = false, TriggerModeMigrated = true };
        Check("Clone 带上了迁移标记", src.Clone().TriggerModeMigrated);
    }

    /// <summary>
    /// 出厂默认值必须"装上就能用"。
    ///
    /// 这几条是**产品契约**而不是实现细节：v1.8.7 以及更早的版本默认
    /// <c>Enabled=false</c> + <c>TriggerMode=select</c>，于是新用户装上之后
    /// 选一段字、松手、什么都不会发生，而唯一的线索是设置页右上角一个默认关着的
    /// 开关 —— 用户的结论是"这功能根本没做"。
    ///
    /// 这三项还必须是**一致**的：只把 Enabled 改成 true 而 TriggerMode 还是 select，
    /// 效果等于没改（select 要求用户先自己按一次 Ctrl+C）。
    /// </summary>
    private static void TestBarFreshDefaults()
    {
        var fresh = new BarSettings();
        Check("出厂：总开关是开的（否则装上之后什么都不发生）", fresh.Enabled);
        Check("出厂：触发方式是主动取词（select 要求先复制一次，等于不工作）",
            fresh.TriggerMode == "active", "实际 " + fresh.TriggerMode);
        Check("出厂：主动取词通道是开的（与 TriggerMode 必须成对）", fresh.ActiveCapture);
        Check("出厂：没取到文字就不弹", fresh.NeedsText);
        /* v1.8.13：出厂**不开**「框选后可调整」—— Quick Achieve v2.23.3 特意从开改成关，
         * 用户原话是"点文本识别就只要文本识别"。这条钉住出厂值，免得哪天手一抖又改回开。 */
        Check("出厂：框选后不停下来（松手就执行）", !fresh.RegionAdjust);
        Check("出厂：无操作 5 秒收起", fresh.IdleHideSecs == 5, "实际 " + fresh.IdleHideSecs);
        Check("出厂：鼠标移远 400px 收起", fresh.AwayHidePx == 400, "实际 " + fresh.AwayHidePx);
        CheckEqual("出厂：出现延迟为 0（松手就弹）", fresh.ShowDelayMs, 0);

        /* 非法值要回落到**同一个**出厂值。以前 EnsureDefaults 回落 "select"，
         * 而字段默认是 "active" —— 于是"手改 json 写错一个字母"和"从没配过"
         * 会得到两种不同的行为，而设置页上看起来一模一样。 */
        var broken = new BarSettings { TriggerMode = "Select " };
        broken.EnsureDefaults();
        Check("非法 TriggerMode 回落到出厂值 active", broken.TriggerMode == "active",
            "实际 " + broken.TriggerMode);

        /* 0 在这三项里是**合法值**（= 关掉这一条规则），不能被 clamp 回默认。 */
        var zeroed = new BarSettings { IdleHideSecs = 0, AwayHidePx = 0, ShowDelayMs = 0 };
        zeroed.EnsureDefaults();
        CheckEqual("0 秒 = 不自动收起（不许被改回 5）", zeroed.IdleHideSecs, 0);
        CheckEqual("0 px = 不按距离收起（不许被改回 400）", zeroed.AwayHidePx, 0);

        var negative = new BarSettings { IdleHideSecs = -3, AwayHidePx = -1, ShowDelayMs = -50 };
        negative.EnsureDefaults();
        CheckEqual("负数按 0 处理（负数意味着不做，不是意味着默认）", negative.IdleHideSecs, 0);
        CheckEqual("负数按 0 处理（距离）", negative.AwayHidePx, 0);
        CheckEqual("负数按 0 处理（延迟）", negative.ShowDelayMs, 0);

        /* ── 外观细项的出厂值：必须等于**旧行为** ──
         * 这几项是这一轮新加的，默认值不能顺手照抄 Quick Achieve
         * （它默认内边距 5 / 圆角 9 / 悬停前 45%）：升级上来的老用户会看到
         * 一根"忽然变淡、变圆、变瘦"的横条，而设置页上一项都没动过。 */
        CheckEqual("出厂：内边距 6px（等于原来写死的 6）", fresh.Padding, 6);
        CheckEqual("出厂：圆角 10px（28px 图标下与旧的 IconSize/3 差不到 1px）", fresh.Corner, 10);
        CheckEqual("出厂：悬停前透明度 100%（= 关掉淡出，旧行为就是一直不透明）",
            fresh.DimAlpha, 100);
        Check("出厂：界面动画是开的", fresh.Animations);
        /* 浮层阴影出厂关（与 Quick Achieve 的 s-shadow 一致）。
         * 这一条同时是"默认值别被人顺手改成 true"的守门：投影是唯一会画到
         * 面板外的像素，默认给影等于替用户选了"浮起来"这个风格。 */
        Check("出厂：浮层阴影是关的（和 Quick Achieve 一致）", !fresh.Shadow);
        Check("出厂：弹在鼠标下方", fresh.Position == "below", "实际 " + fresh.Position);

        /* 0 与 100 在这里同样是**合法值**：0px 内边距 = 贴边、0 圆角 = 直角、
         * 0 毫秒 = 立刻淡。它们一个都不许被夹成默认值。 */
        var flat = new BarSettings { Padding = 0, Corner = 0, DimDelayMs = 0, DimAlpha = 100 };
        flat.EnsureDefaults();
        CheckEqual("0px 内边距 = 贴边（不许被改回 6）", flat.Padding, 0);
        CheckEqual("0px 圆角 = 直角（不许被改回 10）", flat.Corner, 0);
        CheckEqual("0ms 渐隐延迟 = 立刻淡", flat.DimDelayMs, 0);

        var outOfRange = new BarSettings
        {
            Padding = 99, Corner = 99, DimAlpha = 5, DimDelayMs = 99999, Position = "left",
        };
        outOfRange.EnsureDefaults();
        CheckEqual("内边距上限夹到 12", outOfRange.Padding, 12);
        CheckEqual("圆角上限夹到 18", outOfRange.Corner, 18);
        CheckEqual("悬停前透明度下限 10%", outOfRange.DimAlpha, 10);
        CheckEqual("渐隐延迟上限夹到 5000ms", outOfRange.DimDelayMs, 5000);
        Check("非法 Position 回落到 below", outOfRange.Position == "below", "实际 " + outOfRange.Position);

        var zeroDim = new BarSettings { DimAlpha = 0, Corner = -5 };
        zeroDim.EnsureDefaults();
        CheckEqual("0% 悬停前透明度没有意义，按 100%（关掉淡出）", zeroDim.DimAlpha, 100);
        CheckEqual("负圆角按默认 10（不是按 0 —— 0 是用户明确要的直角）", zeroDim.Corner, 10);

        /* ── 「已使用」提示（v1.9.0） ──
         * 出厂与 Quick Achieve 一致：开、3 秒。0 秒在这里**不是**合法值 ——
         * "停留 0 秒的提示"等于不提示，想关掉有开关，所以 0 与负数都按 3 秒。 */
        Check("出厂：右下角「已使用」提示是开的", fresh.NotifyFeature);
        /* 统一图标大小出厂开：399 个图标画布一样大但主体占比不同，
         * 不裁的话一排看过去高高低低（Quick Achieve 出厂也是开的）。 */
        Check("出厂：统一图标大小是开的", fresh.UnifyIcons);
        CheckEqual("出厂：提示停留 3 秒", fresh.NotifySeconds, 3);

        var badNotify = new BarSettings { NotifySeconds = 0 };
        badNotify.EnsureDefaults();
        CheckEqual("0 秒按出厂 3 秒（不是合法的\"立刻消失\"）", badNotify.NotifySeconds, 3);

        var negativeNotify = new BarSettings { NotifySeconds = -4 };
        negativeNotify.EnsureDefaults();
        CheckEqual("负数秒按出厂 3 秒", negativeNotify.NotifySeconds, 3);

        var longNotify = new BarSettings { NotifySeconds = 99 };
        longNotify.EnsureDefaults();
        CheckEqual("超过 15 秒夹到 15（再长会盖住右下角托盘图标）", longNotify.NotifySeconds, 15);

        var shortNotify = new BarSettings { NotifySeconds = 1 };
        shortNotify.EnsureDefaults();
        CheckEqual("1 秒是合法值，不许被抬回 3", shortNotify.NotifySeconds, 1);
    }

    /// <summary>
    /// 「统一图标大小」：裁的必须是**透明边**，画面本身一个像素都不许动。
    ///
    /// 这条只能用合成位图验：真实图标长什么样取决于那 399 个 PNG，
    /// 而这条规则的本质是"包围盒算得对" —— 造一张已知留白的图，答案就是确定的。
    ///
    /// 三个分支都要走到：
    ///   · 中间一块不透明、四周透明 → 裁成那块；
    ///   · 整张不透明 → **原样返回**（裁了也是同一张图，白花一次内存）；
    ///   · 整张全透明 → 原样返回（否则裁出 0×0，图标直接消失）。
    /// </summary>
    private static void TestBarIconCrop()
    {
        BarIcons.ClearCropCache();

        /* ① 64×64 画布，中心 24×24 不透明 → 裁完应当正好 24×24。 */
        var padded = MakeIcon(64, 64, 20, 20, 24, 24);
        var cropped = BarIcons.ContentCropped(padded);
        Check("留白图标被裁过（不再等于原图）", !ReferenceEquals(cropped, padded));
        CheckEqual("裁出来的宽 = 可见内容宽", cropped?.PixelWidth ?? -1, 24);
        CheckEqual("裁出来的高 = 可见内容高", cropped?.PixelHeight ?? -1, 24);

        /* ② 顶满的图标不许被动。 */
        var full = MakeIcon(64, 64, 0, 0, 64, 64);
        Check("顶满的图标原样返回（省一次位图分配）",
            ReferenceEquals(BarIcons.ContentCropped(full), full));

        /* ③ 全透明：裁出 0×0 会让图标整个消失，所以必须原样返回。 */
        var blank = MakeIcon(64, 64, 0, 0, 0, 0);
        Check("全透明图标原样返回（否则图标会整块消失）",
            ReferenceEquals(BarIcons.ContentCropped(blank), blank));

        Check("null 进 null 出（调用方不必先判空）", BarIcons.ContentCropped(null) == null);

        /* ④ 缓存：同一个源位图第二次问必须拿到**同一个实例**，
         * 否则每次重排都要重新扫一遍 alpha（399 个图标 × 65k 像素）。 */
        var again = BarIcons.ContentCropped(padded);
        Check("同一源位图命中缓存", ReferenceEquals(again, cropped));

        BarIcons.ClearCropCache();
    }

    /// <summary>造一张 Pbgra32 位图：在 (x,y) 处画一块 w×h 的不透明白色，其余全透明。</summary>
    private static System.Windows.Media.Imaging.BitmapSource MakeIcon(
        int canvasW, int canvasH, int x, int y, int w, int h)
    {
        var bmp = new System.Windows.Media.Imaging.WriteableBitmap(
            canvasW, canvasH, 96, 96, System.Windows.Media.PixelFormats.Pbgra32, null);

        var pixels = new byte[canvasW * canvasH * 4];
        for (int yy = 0; yy < canvasH; yy++)
        {
            for (int xx = 0; xx < canvasW; xx++)
            {
                bool inside = xx >= x && xx < x + w && yy >= y && yy < y + h;
                int i = (yy * canvasW + xx) * 4;
                pixels[i + 0] = 0xFF;                     // B
                pixels[i + 1] = 0xFF;                     // G
                pixels[i + 2] = 0xFF;                     // R
                pixels[i + 3] = inside ? (byte)0xFF : (byte)0x00;
            }
        }

        bmp.WritePixels(new System.Windows.Int32Rect(0, 0, canvasW, canvasH),
            pixels, canvasW * 4, 0);
        bmp.Freeze();
        return bmp;
    }

    /// <summary>
    /// 「已使用：功能 · 软件」的去重与拼句。
    ///
    /// 这两条规则**都只能在这里验**：真机上要复现"同一功能 60 秒内只弹一次"，
    /// 得真的点两次识别再掐表；而拼句错了（比如拿不到进程名时拼出"· 未知应用"）
    /// 只有在那台"进程不让查"的机器上才看得见。所以时间由参数传进来，不读时钟。
    /// </summary>
    private static void TestFeatureNotifier()
    {
        FeatureNotifier.ResetForTest();

        var t0 = new DateTime(2026, 12, 10, 12, 0, 0, DateTimeKind.Utc);

        Check("第一次必然要弹", FeatureNotifier.ShouldShow("文字识别", t0));
        Check("同一功能 1 秒后不再弹", !FeatureNotifier.ShouldShow("文字识别", t0.AddSeconds(1)));
        Check("同一功能 59 秒后仍不弹", !FeatureNotifier.ShouldShow("文字识别", t0.AddSeconds(59)));
        Check("同一功能 60 秒后重新弹", FeatureNotifier.ShouldShow("文字识别", t0.AddSeconds(60)));

        /* 不同功能各算各的：识别完马上翻译，两条都该看得见 ——
         * 若共用一张"上次提示时刻"，用户会以为翻译那一下没生效。 */
        Check("另一个功能不受影响（各算各的）",
            FeatureNotifier.ShouldShow("翻译", t0.AddSeconds(61)));
        Check("刚弹过的翻译立刻再点就不弹了",
            !FeatureNotifier.ShouldShow("翻译", t0.AddSeconds(62)));

        /* 时钟被改回去时**不弹**：另一条路（弹）会让时间回拨变成一连串提示。 */
        Check("时钟回拨时不弹（宁可少一条，也不要刷屏）",
            !FeatureNotifier.ShouldShow("文字识别", t0.AddSeconds(-30)));

        Check("空功能名不弹", !FeatureNotifier.ShouldShow("", t0));
        Check("全空白功能名不弹", !FeatureNotifier.ShouldShow("   ", t0));

        /* 拼句：有进程名时"功能 · 软件"，没有时只省掉后半段 ——
         * 不写"未知应用"，那看起来像出了故障。 */
        CheckEqual("拼句（有进程名）", FeatureNotifier.Compose("文字识别", "chrome.exe"),
            "已使用：文字识别 · chrome.exe");
        CheckEqual("拼句（进程名取不到）", FeatureNotifier.Compose("识图", ""), "已使用：识图");
        CheckEqual("拼句（进程名是空白）", FeatureNotifier.Compose("识图", "  "), "已使用：识图");
        CheckEqual("拼句（功能名前后有空格）", FeatureNotifier.Compose("  翻译 ", "code.exe"),
            "已使用：翻译 · code.exe");
        CheckEqual("拼句（没有功能名 → 空串，调用方据此不显示）",
            FeatureNotifier.Compose("", "code.exe"), "");

        FeatureNotifier.ResetForTest();
        Check("清空之后同一功能又能弹（自检互不干扰）",
            FeatureNotifier.ShouldShow("文字识别", t0));
        FeatureNotifier.ResetForTest();
    }

    /// <summary>
    /// 三个动作（文字识别 / 翻译 / 识图）必须有图标。
    ///
    /// 它们的 <c>IconFile</c> 是空的（不是 QA 目录里的网页引擎），而它们恰好是横条
    /// **最左边三格**。以前这里一路落到字母徽标，横条一弹出来前三个是「字」「翻」「识」
    /// 三个灰方块 —— "没做完"的观感主要来自这三格。
    /// </summary>
    private static void TestBarActionIcons()
    {
        foreach (string kind in new[] { "ocr", "translate", "imgsearch" })
        {
            Check("动作 kind 被识别（" + kind + "）", Core.Bar.BarCatalog.IsActionKind(kind));
        }
        Check("普通引擎不会被当成动作", !Core.Bar.BarCatalog.IsActionKind("search"));

        foreach (Core.Bar.BarEngineItem action in Core.Bar.BarCatalog.Actions)
        {
            Check("动作「" + action.Name + "」的图标画得出来",
                Core.Bar.BarCatalog.IconFor(action, 28) != null,
                "IconFile=\"" + action.IconFile + "\" kind=" + action.Kind);
            Check("动作「" + action.Name + "」的 IconFile 是空的（所以必须靠绘制）",
                action.IconFile.Length == 0);
        }
    }

    /// <summary>
    /// 图标包必须真的嵌在程序集里，且解得出足够多的文件。
    ///
    /// 这一条守的是一个**只影响发布版**的缺陷：图标以前靠一条写死的开发机路径
    /// （<c>D:\Local AI\git\Quick Achieve 源代码\ui\data\icons</c>）兜底，开发机上
    /// 一切正常，任何别的机器上 399 个图标全变字母徽标，而且不报错。
    ///
    /// 现在图标以 zip 形式嵌进程序集、首次需要时解到数据目录。这里验三件事：
    /// 资源在不在、解得出多少、解出来的目录能不能被 IconsRoot 认到。
    /// </summary>
    private static void TestBarIconsPack()
    {
        var asm = typeof(BarSettings).Assembly;
        using System.IO.Stream? res = asm.GetManifestResourceStream("InputPlus.Assets.qa-icons.zip");
        Check("图标包嵌在程序集里（InputPlus.Assets.qa-icons.zip）", res != null);
        if (res == null) return;

        Check("图标包不是空文件", res.Length > 100_000, "实际 " + res.Length + " 字节");

        Core.Bar.QaIconsPack.ResetForTest();
        Check("图标包能解到磁盘", Core.Bar.QaIconsPack.EnsureExtracted());

        string dir = Core.Bar.QaIconsPack.TargetDir;
        int count = 0;
        try { count = System.IO.Directory.GetFiles(dir).Length; } catch { }
        /* 399 是当前的实际条目数；这里只要求"足够多"，不锁死具体数字 ——
         * 以后往包里加图标不该让这条自检红。 */
        Check("解出的图标数量足够（≥300）", count >= 300, "实际 " + count + " 个 → " + dir);

        /* 关键的一条：IconsRoot 必须**真的指向解出来的目录**。
         * 只验"文件在磁盘上"是不够的 —— 探测顺序里任何一档排在前面，
         * 界面上看到的还是另一套（或什么都没有）。 */
        Core.Bar.BarCatalog.ResetIconsRootProbeForTest();
        string root = Core.Bar.BarCatalog.IconsRoot;
        Check("图标目录指向解包处（不是开发机路径）", root == dir,
            "IconsRoot=\"" + root + "\" 期望=\"" + dir + "\"");

        /* 拿一个真实引擎验端到端：图标文件在、且能解码成位图。 */
        Core.Bar.BarEngineItem? sample = null;
        foreach (Core.Bar.BarEngineItem it in Core.Bar.BarCatalog.All)
        {
            if (it.IconFile.Length > 0) { sample = it; break; }
        }
        Check("目录里有带图标文件的引擎", sample != null);
        if (sample != null)
        {
            Check("真实引擎的图标从磁盘解得出（" + sample.Name + "）",
                Core.Bar.BarCatalog.TryLoadFromDisk(sample, 28) != null,
                "iconFile=" + sample.IconFile);
        }
    }

    /// <summary>
    /// CopyInto 必须把 Bar 一起拷过去。
    ///
    /// 这条是**防回归**：SettingsStore.CopyInto 是逐字段手写复制，
    /// 新加一个配置分区时最容易漏的就是它，而漏了的症状是"从备份恢复之后
    /// 这个功能回到默认"，日志里一个字都不会有。
    /// </summary>
    private static void TestBarCopyInto()
    {
        AppSettings source = DefaultSettings.Create();
        AppSettings target = DefaultSettings.Create();

        source.Bar.Enabled = true;
        source.Bar.TriggerMode = "ctrl";
        source.Bar.Items = new System.Collections.Generic.List<string> { "淘宝" };
        source.Bar.Alpha = 66;

        /* 先把目标改成相反值：如果 CopyInto 没拷 Bar，这里会留在 false/默认值上。 */
        target.Bar.Enabled = false;
        target.Bar.TriggerMode = "select";
        target.Bar.Items = new System.Collections.Generic.List<string>();

        SettingsStore.CopyInto(target, source);

        Check("CopyInto 带上了 Bar.Enabled", target.Bar.Enabled);
        CheckEqual("CopyInto 带上了 Bar.TriggerMode", target.Bar.TriggerMode, "ctrl");
        CheckEqual("CopyInto 带上了 Bar.Items 条数", target.Bar.Items.Count, 1);
        CheckEqual("CopyInto 带上了 Bar.Items 内容", target.Bar.Items.Count > 0 ? target.Bar.Items[0] : "", "淘宝");
        CheckEqual("CopyInto 带上了 Bar.Alpha", target.Bar.Alpha, 66);
    }

    /// <summary>执行器的拒绝路径：这些**不会**打开浏览器，所以能安全地在自检里跑。</summary>
    private static void TestBarExecutorGuard()
    {
        var search = new BarEngineItem { Name = "空文本", Kind = "search", Url = "https://example.invalid/s?q=%s" };
        Check("search 类空文字不执行", !BarExecutor.Execute(search, ""));
        Check("search 类空文字（全空白）不执行", !BarExecutor.Execute(search, "   "));

        var noUrl = new BarEngineItem { Name = "无网址", Kind = "open", Url = "" };
        Check("open 类没有网址不执行", !BarExecutor.Execute(noUrl, "x"));

        /* hotkey 类**现在会执行**（T02b：HotkeyActions 真的替你按下那颗键），
         * 所以这条的判据从"整类不跑"改成"白名单外的不跑"——
         * 守的是同一件事：数据里多出来的条目不会自动获得"可以替用户按键"的权限。
         *
         * 真正该跑的那 26 条在 SelfTest.BarHotkey.cs 里验（用替身发键，不碰真输入）。 */
        var hotkey = new BarEngineItem { Name = "来路不明", Kind = "hotkey", Hotkey = "ctrl+shift+delete" };
        Check("hotkey 类：白名单外的不执行（不替用户按键）", !BarExecutor.Execute(hotkey, "x"));

        var unknown = new BarEngineItem { Name = "怪东西", Kind = "wat", Url = "https://example.invalid/" };
        Check("未知 kind 不执行", !BarExecutor.Execute(unknown, "x"));
    }

    // ── v1.8 交互四件：离线可证的部分 ──

    /// <summary>
    /// 长按阈值与"手抖不算长按"。
    ///
    /// 这两条是**一定会写错、写错了还看不出来**的：
    ///   · 阈值不夹：手改 settings.json 写 0，<c>DispatcherTimer.Interval=0</c>
    ///     会每个消息循环都开火 —— 用户点一下，条里所有格子瞬间开始播放让位动画；
    ///   · 取消距离用 <c>&gt;=</c>：鼠标抖 4.000px 就永远进不了拖拽（"这个条拖不动"）；
    ///   · 取消距离太大：正常点击变成"顺手排了个序"，还吞掉了那次点击。
    /// </summary>
    private static void TestBarLongPress()
    {
        var clampedLow = new BarSettings { LongPressMs = 100 };
        clampedLow.EnsureDefaults();
        CheckEqual("长按阈值低于 250 被夹到下限", clampedLow.LongPressMs, 250);

        var clampedHigh = new BarSettings { LongPressMs = 5000 };
        clampedHigh.EnsureDefaults();
        CheckEqual("长按阈值高于 900 被夹到上限", clampedHigh.LongPressMs, 900);

        var keep = new BarSettings { LongPressMs = 400 };
        keep.EnsureDefaults();
        CheckEqual("默认 400 原样保留", keep.LongPressMs, 400);

        var zero = new BarSettings { LongPressMs = 0 };
        zero.EnsureDefaults();
        CheckEqual("0 按 400 兜底（不能让计时器每帧开火）", zero.LongPressMs, 400);

        /* 4px 是"手抖"与"想拖"的分界：3px 内不算，正好 4px 也不算（判据是 >）。 */
        Check("位移 3px 不算拖拽", !BarDrag.MovedTooFar(3, 0));
        Check("位移正好 4px 仍不算（判据是大于）", !BarDrag.MovedTooFar(4, 0));
        Check("位移 4.1px 算拖拽", BarDrag.MovedTooFar(4.1, 0));
        Check("斜着走 3+3px 算（直线距离 4.24）", BarDrag.MovedTooFar(3, 3));
        Check("原地不动不算", !BarDrag.MovedTooFar(0, 0));
    }

    /// <summary>
    /// 按应用绑定：命中 / 未命中 / 停用 / 大小写 / 拿不到前台进程。
    ///
    /// 最后一条尤其重要：受保护进程（SystemSettings.exe、反作弊、UWP 壳）会让
    /// <c>Process.GetProcessById</c> 抛 Win32Exception。抛出去等于"横条在那些窗口上
    /// 永远不弹"，而且没有任何日志能看出原因。
    /// </summary>
    private static void TestBarPerApp()
    {
        /* 规整：路径 / 引号 / 不带 .exe / 大小写，四种输入归一到同一个值。 */
        CheckEqual("规整：全路径", BarAppRules.NormalizeApp(@"C:\Program Files\Chrome\chrome.EXE"), "chrome.exe");
        CheckEqual("规整：只有名字", BarAppRules.NormalizeApp("Chrome"), "chrome.exe");
        CheckEqual("规整：带引号", BarAppRules.NormalizeApp("\"chrome.exe\""), "chrome.exe");
        CheckEqual("规整：反斜杠路径（任务管理器那种）",
            BarAppRules.NormalizeApp(@"D:/App/vlc.exe"), "vlc.exe");
        CheckEqual("规整：空串", BarAppRules.NormalizeApp("   "), "");

        var bar = new BarSettings { Items = new System.Collections.Generic.List<string> { "百度", "Google" } };
        bar.PerApp.Add(new BarAppRule { App = "Chrome.exe", Items = new System.Collections.Generic.List<string> { "必应" } });
        bar.PerApp.Add(new BarAppRule { App = "game.exe", Disabled = true });
        bar.PerApp.Add(new BarAppRule { App = "word.exe", Items = new System.Collections.Generic.List<string> { "有道" } });

        System.Collections.Generic.IReadOnlyList<string> hit = BarAppRules.ItemsFor(bar, "chrome.exe", out bool hitSuppressed);
        Check("按应用：命中不抑制", !hitSuppressed);
        CheckEqual("按应用：命中用该应用的列表（条数）", hit.Count, 1);
        CheckEqual("按应用：命中用该应用的列表（内容）", hit.Count > 0 ? hit[0] : "", "必应");

        System.Collections.Generic.IReadOnlyList<string> miss = BarAppRules.ItemsFor(bar, "notepad.exe", out bool missSuppressed);
        Check("按应用：未命中不抑制", !missSuppressed);
        CheckEqual("按应用：未命中退回默认列表", miss.Count, 2);

        /* 大小写不敏感：Windows 上 chrome.exe 与 CHROME.EXE 是同一个程序，
         * 规则里存的是小写，传进来的却可能是任何写法（Process.ProcessName 大小写不定）。 */
        System.Collections.Generic.IReadOnlyList<string> upper = BarAppRules.ItemsFor(bar, "CHROME.EXE", out _);
        CheckEqual("按应用：exe 名大小写不敏感", upper.Count, 1);

        System.Collections.Generic.IReadOnlyList<string> dis = BarAppRules.ItemsFor(bar, "GAME.EXE", out bool disSuppressed);
        Check("按应用：停用的应用要抑制", disSuppressed);
        CheckEqual("按应用：停用返回空列表（= 干脆不弹）", dis.Count, 0);

        System.Collections.Generic.IReadOnlyList<string> none = BarAppRules.ItemsFor(bar, "", out bool noneSuppressed);
        Check("按应用：前台名取不到时不抑制", !noneSuppressed);
        CheckEqual("按应用：前台名取不到时走默认列表", none.Count, 2);

        /* 拿不到前台进程要返回空串，而不是抛。这条真的跑一次 Win32 链路：
         * 自检进程自己就是"前台"（无人值守时可能是 0），两种结果都算通过。 */
        string current = "";
        bool threw = false;
        try { current = BarAppRules.CurrentAppName(); }
        catch (Exception ex) { threw = true; CoreLog.Swallow(ex, "自检取前台应用名"); }
        Check("取前台应用名不抛异常", !threw);
        Check("取前台应用名要么空串要么是小写 exe 名",
            current.Length == 0 || (current.EndsWith(".exe", StringComparison.Ordinal) && current == current.ToLowerInvariant()),
            current);

        /* 手改 settings.json 留下的脏规则：空 App 的条目匹配不上任何程序，
         * 留着只会在设置页列出一行空白（用户既删不掉也点不着）。 */
        var messy = new BarSettings();
        messy.PerApp.Add(new BarAppRule());
        messy.PerApp.Add(new BarAppRule { App = @"C:\x\Chrome.EXE" });
        messy.EnsureDefaults();
        CheckEqual("空 App 的规则被丢掉", messy.PerApp.Count, 1);
        CheckEqual("规则里的 App 被规整成小写 exe 名", messy.PerApp.Count > 0 ? messy.PerApp[0].App : "", "chrome.exe");
    }

    /// <summary>
    /// Shift 多选：上限 8、选中 3 个执行 3 次、收起后清空。
    ///
    /// 执行器是**假的**（只计数）。真执行器会 <c>Process.Start</c> 开浏览器 ——
    /// 自检绝不能干这个：一台机器上跑一次自检就冒出 3 个标签页。
    /// </summary>
    private static void TestBarMultiSelect()
    {
        /* 上限：第 9 个选不上（不是"选了再拒绝执行"）。 */
        var many = new BarSelection();
        int accepted = 0;
        for (int i = 0; i < 9; i++)
        {
            if (many.Toggle("引擎" + i)) accepted++;
        }
        CheckEqual("Shift 选中上限是 8（第 9 个被拒）", accepted, 8);
        CheckEqual("被拒之后集合里仍是 8 个", many.Count, 8);

        /* 取消选中不受上限影响：满了以后还能取消，否则用户永远退不出来。 */
        Check("满了以后仍然可以取消某个", many.Toggle("引擎0"));
        CheckEqual("取消后剩 7 个", many.Count, 7);

        /* 选中 3 个 → 计划 3 个 → 执行 3 次。 */
        var lookup = new System.Collections.Generic.Dictionary<string, BarEngineItem>(StringComparer.Ordinal);
        for (int i = 0; i < 12; i++)
        {
            lookup["引擎" + i] = new BarEngineItem { Name = "引擎" + i, Kind = "open", Url = "https://example.invalid/" };
        }
        var clicked = new BarEngineItem { Name = "被点的", Kind = "open", Url = "https://example.invalid/" };

        var three = new BarSelection();
        three.Toggle("引擎1");
        three.Toggle("引擎2");
        three.Toggle("引擎3");

        System.Collections.Generic.List<BarEngineItem> plan =
            BarMultiSelect.Plan(three.Names, clicked, name => lookup.TryGetValue(name, out BarEngineItem? found) ? found : null);
        CheckEqual("选中 3 个 → 计划里是 3 个", plan.Count, 3);
        Check("选中项优先：被点的那个不在计划里",
            !plan.Exists(i => string.Equals(i.Name, clicked.Name, StringComparison.Ordinal)));

        int calls = 0;
        BarBatchResult result = BarMultiSelect.Run(plan, "一段文字", (item, text) =>
        {
            calls++;
            Check("批量执行把文字原样交给每一格", text == "一段文字");
            return true;
        });
        CheckEqual("选中 3 个 → 执行了 3 次", calls, 3);
        CheckEqual("3 个全部成功", result.Succeeded, 3);
        CheckEqual("成功名单也 3 条", result.SuccessNames.Count, 3);
        CheckEqual("全成功时没有错误文案", result.Error.Length, 0);

        /* 没有选中项 → 执行被点的那个（老行为）。 */
        var origin = BarMultiSelect.Plan(System.Array.Empty<string>(), clicked);
        CheckEqual("没有选中时执行被点的那个", origin.Count, 1);
        CheckEqual("没有选中时计划里就是它", origin.Count > 0 ? origin[0].Name : "", "被点的");

        /* 9 个一起执行要被**整批**拒掉，不能"跑前 8 个" ——
         * 跑一半的话用户看到的是"我选了 9 个，怎么只开了 8 个"。 */
        var nine = new System.Collections.Generic.List<BarEngineItem>();
        for (int i = 0; i < 9; i++) nine.Add(lookup["引擎" + i]);
        int calls9 = 0;
        BarBatchResult rejected = BarMultiSelect.Run(nine, "x", (_, _) => { calls9++; return true; });
        Check("9 个被整批拒绝", rejected.Rejected);
        CheckEqual("被拒时一个都没执行", calls9, 0);
        Check("拒绝的提示里有上限数字（" + BarStrings.TooMany + "）",
            rejected.Error.Contains("8", StringComparison.Ordinal), rejected.Error);

        /* 收起时清空：不清的话"上次选的还亮着"，用户随手一点同时开 N 个。 */
        var stale = new BarSelection();
        stale.Toggle("引擎1");
        stale.Toggle("引擎2");
        stale.Clear();
        CheckEqual("横条收起后 Shift 选中被清空", stale.Count, 0);

        /* 单个失败不拖累后面的：批量执行里一条抛异常，剩下几条还得跑。 */
        var two = new System.Collections.Generic.List<BarEngineItem> { nine[0], nine[1] };
        int ran = 0;
        BarBatchResult partial = BarMultiSelect.Run(two, "x", (item, _) =>
        {
            ran++;
            if (ReferenceEquals(item, two[0])) throw new InvalidOperationException("自检故意抛");
            return true;
        });
        CheckEqual("一条抛异常时后面的仍然执行", ran, 2);
        CheckEqual("部分失败时成功数是 1", partial.Succeeded, 1);
        Check("部分失败时给出原因", partial.Error.Length > 0, partial.Error);
    }

    /// <summary>
    /// 拖拽重排：10 个条目换位置之后，写回去的顺序必须**无重复、无丢失**。
    ///
    /// 这里最容易出的两个错都不会报错：
    ///   · 先插后删：10 个变 11 个，其中一个是重复的；
    ///   · 索引差一位：长度不变、无重复，但拖第 1 个到第 3 个位置，结果 1 和 2 换了。
    /// 所以断言里既有"条数 == 10"，也有"元素集合与原来完全相同"，还有"逐个位置"。
    /// </summary>
    private static void TestBarReorder()
    {
        var order = new System.Collections.Generic.List<string>();
        for (int i = 0; i < 10; i++) order.Add("E" + i);

        System.Collections.Generic.List<string> toEnd = BarDrag.Move(order, 0, 9);
        CheckEqual("重排后条数不变", toEnd.Count, 10);
        CheckEqual("重排后第一个是原来的第二个", toEnd[0], "E1");
        CheckEqual("重排后最后一个是原来第一个", toEnd[9], "E0");
        CheckEqual("重排后没有重复", new System.Collections.Generic.HashSet<string>(toEnd).Count, 10);

        System.Collections.Generic.List<string> back = BarDrag.Move(toEnd, 9, 0);
        bool same = back.Count == order.Count;
        for (int i = 0; same && i < order.Count; i++)
        {
            if (!string.Equals(back[i], order[i], StringComparison.Ordinal)) same = false;
        }
        Check("移过去再移回来，顺序与原样完全一致", same);

        System.Collections.Generic.List<string> mid = BarDrag.Move(order, 4, 5);
        CheckEqual("中间挪一位：E4 落到第 6 格", mid[5], "E4");
        CheckEqual("中间挪一位：E5 补到第 5 格", mid[4], "E5");

        System.Collections.Generic.List<string> oob = BarDrag.Move(order, -1, 99);
        CheckEqual("越界索引不抛、条数不变", oob.Count, 10);
        CheckEqual("越界索引不改变顺序", oob[0], "E0");

        Check("Move 返回的是新实例（Esc 取消要能还原）", !ReferenceEquals(toEnd, order));

        /* 真把结果写回配置对象 —— 验收里"写回后 Items 顺序正确"这条就在这儿。 */
        var bar = new BarSettings();
        bar.Items = new System.Collections.Generic.List<string>(order);
        bar.Items = BarDrag.Move(bar.Items, 0, 9);
        CheckEqual("写回配置后条数仍是 10", bar.Items.Count, 10);
        CheckEqual("写回配置后第一个元素正确", bar.Items[0], "E1");
        CheckEqual("写回配置后无重复", new System.Collections.Generic.HashSet<string>(bar.Items).Count, 10);
    }

    /// <summary>
    /// 设置页"取消"能回滚的前提：<see cref="BarSettings.Clone"/> 必须是**深**拷贝。
    ///
    /// 浅拷贝（MemberwiseClone）的症状特别隐蔽：用户打开设置页 → 点了"清空最近" →
    /// 点取消 → 以为没变 → 下次别的原因触发一次保存 → 最近用过真的没了。
    /// 所以这里不只比"值相等"，而是**逐个 List 断言不是同一个实例**，再改副本验原件没动。
    /// </summary>
    private static void TestBarClone()
    {
        var live = new BarSettings
        {
            Enabled = true,
            TriggerMode = "ctrl",
            Items = new System.Collections.Generic.List<string> { "百度", "Google" },
            Recent = new System.Collections.Generic.List<string> { "Google" },
            IconSize = 34,
            Alpha = 71,
            LongPressMs = 300,
        };
        live.PerApp.Add(new BarAppRule
        {
            App = "chrome.exe",
            Items = new System.Collections.Generic.List<string> { "必应" },
            Disabled = false,
        });

        BarSettings copy = live.Clone();

        Check("副本不是同一个对象", !ReferenceEquals(live, copy));
        Check("Items 不是同一个 List", !ReferenceEquals(live.Items, copy.Items));
        Check("Recent 不是同一个 List", !ReferenceEquals(live.Recent, copy.Recent));
        Check("PerApp 不是同一个 List", !ReferenceEquals(live.PerApp, copy.PerApp));
        Check("规则对象本身也是新的", !ReferenceEquals(live.PerApp[0], copy.PerApp[0]));
        Check("规则里的 Items 也是新的", !ReferenceEquals(live.PerApp[0].Items, copy.PerApp[0].Items));

        CheckEqual("副本 Items 内容相同", copy.Items.Count, 2);
        CheckEqual("副本 Recent 内容相同", copy.Recent.Count, 1);
        CheckEqual("副本 PerApp 内容相同", copy.PerApp.Count, 1);
        CheckEqual("副本 LongPressMs 跟着抄过来", copy.LongPressMs, 300);

        /* 改副本 —— 原件一个都不许动（这就是"取消回滚"的全部含义）。 */
        copy.Items.Add("新加的");
        copy.Recent.Clear();
        copy.PerApp[0].Items.Add("动态加的");
        copy.PerApp.Clear();
        copy.Alpha = 33;

        CheckEqual("改副本的 Items 不影响原件", live.Items.Count, 2);
        CheckEqual("清空副本的 Recent 不影响原件", live.Recent.Count, 1);
        CheckEqual("改副本规则里的 Items 不影响原件", live.PerApp[0].Items.Count, 1);
        CheckEqual("清空副本的 PerApp 不影响原件", live.PerApp.Count, 1);
        CheckEqual("改副本的 Alpha 不影响原件", live.Alpha, 71);
    }

    /// <summary>
    /// 右端 <c>≡</c> 不占 <see cref="BarSettings.Items"/> 的名额。
    ///
    /// 断言的是"视觉格子数 = 条目数 + 1"，而不是"窗口里有个 ≡ 按钮"——
    /// 后者要建窗口（自检里建窗口会在无人值守时弹一块浮条，那是污染）。
    /// 真机上这条由 <c>--bar-demo</c> 那行 <c>engines=10 cells=11</c> 兜底。
    /// </summary>
    private static void TestBarGridCell()
    {
        CheckEqual("视觉格子 = 条目数 + 1（≡ 固定格）", BarLayout.CellCount(10), 11);
        CheckEqual("一条都没有时也只有一个 ≡", BarLayout.CellCount(0), 1);
        CheckEqual("只在配置里有 10 条（≡ 不在 Items 里）", BarCatalog.DefaultItems.Count, 10);

        /* ≡ 既不能在目录里，也不能被 Find 解析到 —— 否则它会混进设置页的勾选列表。 */
        Check("≡ 不在 780 条的目录里", BarCatalog.Find(BarStrings.GridGlyph) == null);
        int glyph = 0;
        foreach (BarEngineItem item in BarCatalog.Everything)
        {
            if (string.Equals(item.Name, BarStrings.GridGlyph, StringComparison.Ordinal)) glyph++;
        }
        CheckEqual("目录里没有任何条目叫 ≡", glyph, 0);
    }

    // ── 通配匹配（v1.8.12）──

    /// <summary>
    /// <see cref="AppPattern"/>：精确 / 通配 / 优先级。
    ///
    /// 这一段全是**纯函数**，没有窗口也没有配置文件 —— 于是"*chrome* 到底命中什么"、
    /// "精确和通配谁优先"这类问题可以在这里给出确定答案，而不必去真机上
    /// 挂一个 Chrome 再点横条。
    /// </summary>
    private static void TestAppPattern()
    {
        Check("精确命中（大小写不敏感）", AppPattern.Matches("chrome.exe", "Chrome.EXE"));
        Check("精确不命中别的应用", !AppPattern.Matches("chrome.exe", "chromium.exe"));

        /* 通配：前后都能兜住。这是 Quick Achieve 最常用的一种写法
         * （Chrome 有 chrome.exe / chrome_proxy.exe / chrome_crashpad_handler.exe）。 */
        Check("*chrome* 命中 chrome.exe", AppPattern.Matches("*chrome*", "chrome.exe"));
        Check("*chrome* 命中 chrome_proxy.exe", AppPattern.Matches("*chrome*", "chrome_proxy.exe"));
        Check("*chrome* 不命中 firefox.exe", !AppPattern.Matches("*chrome*", "firefox.exe"));

        Check("*.exe 命中所有 exe", AppPattern.Matches("*.exe", "word.exe"));
        Check("单独的 * 命中任意", AppPattern.Matches("*", "whatever.exe"));
        Check("* 不能漏掉空串以外的要求", !AppPattern.Matches("chrome*", "xchrome.exe"));

        /* 空模式一律不命中：空串当成"匹配所有"会让一条手改坏的空规则劫持全部应用。 */
        Check("空模式不命中", !AppPattern.Matches("", "chrome.exe") && !AppPattern.Matches(null, "chrome.exe"));
        Check("空应用名不命中", !AppPattern.Matches("*", ""));

        /* 回溯不能把 * 用成"贪婪到底"：a*b 要能命中 aXbYb（* 吃 X，b 对最后的 b）。 */
        Check("单个 * 可以吃多段", AppPattern.Matches("a*b", "aXXbYYb"));
        Check("多个 * 也能回溯", AppPattern.Matches("a*b*c", "a1b2b3c"));

        /* 灾难性回溯的老坑：模式里一串 * 对着长串不命中，双指针实现也必须秒回。
         * 这里只要求"能返回"，不测时间 —— 真死循环的话这条自检会卡住整个自检。 */
        Check("一串 * 对着长串不命中", !AppPattern.Matches("a*a*a*a*a*a*b", "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaa"));

        /* 特异度：精确最大；通配按**字面字符数**。 */
        Check("精确的特异度最大", AppPattern.Specificity("chrome.exe") > AppPattern.Specificity("*chrome*"));
        Check("*chrome* 比 *ch* 更具体",
            AppPattern.Specificity("*chrome*") > AppPattern.Specificity("*ch*"));

        /* 优先级：精确 > 通配；同为通配时更长的优先；并列时先配的优先。 */
        var rules = new System.Collections.Generic.List<BarAppRule>
        {
            new BarAppRule { App = "*chrome*", Items = new System.Collections.Generic.List<string> { "通配" } },
            new BarAppRule { App = "chrome.exe", Items = new System.Collections.Generic.List<string> { "精确" } },
        };
        BarAppRule? hit = BarAppRules.Match(rules, "chrome.exe");
        CheckEqual("精确优先于通配", hit != null && hit.Items.Count > 0 ? hit.Items[0] : "", "精确");

        var wild = new System.Collections.Generic.List<BarAppRule>
        {
            new BarAppRule { App = "*ch*", Items = new System.Collections.Generic.List<string> { "短" } },
            new BarAppRule { App = "*chrome*", Items = new System.Collections.Generic.List<string> { "长" } },
        };
        BarAppRule? longHit = BarAppRules.Match(wild, "chrome.exe");
        CheckEqual("同为通配时更长的优先", longHit != null && longHit.Items.Count > 0 ? longHit.Items[0] : "", "长");

        var tied = new System.Collections.Generic.List<BarAppRule>
        {
            new BarAppRule { App = "*chrome*", Items = new System.Collections.Generic.List<string> { "先" } },
            new BarAppRule { App = "*chrome*", Items = new System.Collections.Generic.List<string> { "后" } },
        };
        BarAppRule? tieHit = BarAppRules.Match(tied, "chrome.exe");
        CheckEqual("并列时先配的优先", tieHit != null && tieHit.Items.Count > 0 ? tieHit.Items[0] : "", "先");

        /* 规整：通配串**不许**被补 .exe / 被截成文件名，否则用户写的模式静默失效。 */
        CheckEqual("通配串原样保留（不补 .exe）", BarAppRules.NormalizeApp("*chrome*"), "*chrome*");
        CheckEqual("通配串小写化", BarAppRules.NormalizeApp("*Chrome*"), "*chrome*");
        CheckEqual("通配串不取文件名", BarAppRules.NormalizeApp(@"C:\*\far.exe"), @"c:\*\far.exe");
        CheckEqual("普通名字仍补 .exe", BarAppRules.NormalizeApp("Chrome"), "chrome.exe");
    }

    // ── 网格页（v1.8.12）──

    /// <summary>
    /// 网格页的取值链与自愈。全是纯逻辑：
    /// "没有页 / 有页 / 命中绑定 / 绑定指向已删的页 / 页名重名"五种情况
    /// 都在这里定死，界面那边只负责显示结果。
    /// </summary>
    private static void TestGridPages()
    {
        /* ① 一页都没有：HasPages=false、Resolve=null。
         * 这个 null 很关键 —— 网格页靠它决定要不要退回"勾选 = 在横条里"的老行为。 */
        var empty = new BarSettings();
        empty.EnsureDefaults();
        Check("没建页时 HasPages=false", !GridPageResolver.HasPages(empty));
        Check("没建页时 Resolve 返回 null", GridPageResolver.Resolve(empty, "chrome.exe") == null);

        /* ② 一页：它自己就是默认页（哪怕 GridDefault 还没写）。 */
        var one = new BarSettings();
        one.GridPages.Add(new GridPage { Name = "写作" });
        one.EnsureDefaults();
        CheckEqual("只有一页时它自动成为默认页", one.GridDefault, "写作");
        Check("一页时 Resolve 给出它", GridPageResolver.Resolve(one, "chrome.exe")?.Name == "写作");

        /* ③ 指定默认页 + 精确绑定。 */
        var two = new BarSettings
        {
            GridPages = new System.Collections.Generic.List<GridPage>
            {
                new GridPage { Name = "写作", Items = new System.Collections.Generic.List<string> { "百度" } },
                new GridPage { Name = "看图", Items = new System.Collections.Generic.List<string> { "识图" } },
            },
            GridDefault = "看图",
            GridPerApp = new System.Collections.Generic.List<GridAppRule>
            {
                new GridAppRule { App = "word.exe", Page = "写作" },
            },
        };
        two.EnsureDefaults();
        Check("绑定的应用拿到指定页", GridPageResolver.Resolve(two, "word.exe")?.Name == "写作");
        Check("没绑定的应用拿默认页", GridPageResolver.Resolve(two, "excel.exe")?.Name == "看图");
        Check("前台名拿不到时也拿默认页", GridPageResolver.Resolve(two, "")?.Name == "看图");

        /* ④ 通配绑定 + 大小写。 */
        two.GridPerApp.Add(new GridAppRule { App = "*chrome*", Page = "写作" });
        Check("通配绑定命中 chrome_proxy.exe",
            GridPageResolver.Resolve(two, "chrome_proxy.exe")?.Name == "写作");
        Check("绑定比较忽略大小写", GridPageResolver.Resolve(two, "WORD.EXE")?.Name == "写作");

        /* ⑤ 绑定指向不存在的页：落回默认页，不抛也不空。 */
        two.GridPerApp.Add(new GridAppRule { App = "ghost.exe", Page = "已经被删掉的页" });
        Check("绑定指向不存在的页时落回默认页",
            GridPageResolver.Resolve(two, "ghost.exe")?.Name == "看图");

        /* ⑥ EnsureDefaults 的自愈：空名页 / 重名页 / 失效的 GridDefault / 失效的绑定。 */
        var messy = new BarSettings
        {
            GridPages = new System.Collections.Generic.List<GridPage>
            {
                new GridPage { Name = "  写作  " },
                new GridPage { Name = "" },
                new GridPage { Name = "写作" },
                new GridPage { Name = null! },
            },
            GridDefault = "不存在的页",
            GridPerApp = new System.Collections.Generic.List<GridAppRule>
            {
                new GridAppRule { App = "", Page = "写作" },
                new GridAppRule { App = "chrome.exe", Page = "不存在的页" },
                new GridAppRule { App = "word.exe", Page = "写作" },
            },
        };
        messy.EnsureDefaults();
        CheckEqual("空名与 null 名的页被丢掉（只剩两页：写作 + 重名的那页丢一个）", messy.GridPages.Count, 1);
        CheckEqual("页名去空白", messy.GridPages.Count > 0 ? messy.GridPages[0].Name : "", "写作");
        CheckEqual("失效的默认页落到第一页", messy.GridDefault, "写作");
        CheckEqual("App 为空的绑定被丢掉、指向不存在页的绑定也被丢掉", messy.GridPerApp.Count, 1);
        CheckEqual("留下来的绑定是 word.exe", messy.GridPerApp.Count > 0 ? messy.GridPerApp[0].App : "", "word.exe");

        /* ⑦ 重名判断：重命名时要把自己排除掉，否则"名字没改就点确定"会被自己挡住。 */
        Check("重名能被发现", GridPageResolver.NameTaken(two, "写作"));
        Check("重名判断忽略大小写", GridPageResolver.NameTaken(two, "写作 "));
        Check("排除自己之后不算重名", !GridPageResolver.NameTaken(two, "写作", "写作"));
        Check("空名字不算重名", !GridPageResolver.NameTaken(two, ""));

        /* ⑧ 深拷贝：设置页"取消"全靠它，改副本绝不能动到原件。 */
        BarSettings copy = two.Clone();
        Check("克隆出的页不是同一批对象",
            copy.GridPages.Count > 0 && two.GridPages.Count > 0 &&
            !ReferenceEquals(copy.GridPages[0], two.GridPages[0]));
        if (copy.GridPages.Count > 0 && copy.GridPages[0].Items != null &&
            two.GridPages.Count > 0 && two.GridPages[0].Items != null)
        {
            copy.GridPages[0].Items.Add("只加在副本里");
            CheckEqual("改副本的页内容不影响原件", two.GridPages[0].Items.Count, 1);
        }
        copy.GridPages.Clear();
        copy.GridPerApp.Clear();
        CheckEqual("清空副本的页不影响原件", two.GridPages.Count, 2);
        CheckEqual("清空副本的绑定不影响原件", two.GridPerApp.Count, 3);

        /* ⑨ 一页都没有时 GridDefault 必须清空：留着旧名字会让"以后新建一页
         * 恰好同名"时莫名其妙当了默认页。 */
        var cleared = new BarSettings { GridPages = new System.Collections.Generic.List<GridPage>(), GridDefault = "写作" };
        cleared.EnsureDefaults();
        CheckEqual("没有页时默认页名清空", cleared.GridDefault, "");
    }
}

