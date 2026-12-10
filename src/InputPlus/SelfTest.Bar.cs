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
            RecentMax = 4,
            Recent = new System.Collections.Generic.List<string> { "Google" },
            ShowTooltip = false,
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

        var hotkey = new BarEngineItem { Name = "截图", Kind = "hotkey", Hotkey = "win+shift+s" };
        Check("hotkey 类 v1 不执行（返回 false 而不是假装成功）", !BarExecutor.Execute(hotkey, "x"));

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
}

