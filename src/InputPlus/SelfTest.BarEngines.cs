using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using InputPlus.Core.Bar;

namespace InputPlus;

/// <summary>
/// 自检：自建引擎（P0-6 / T04c）—— 清单的来源、勾选回写、以及 T01 欠的那笔"图标键"。
///
/// <para>
/// 这一组里有三条是**端到端守门断言**，任何一条红都意味着"用户能建、但用不上"：
/// <list type="number">
///   <item>新建一条自建 search 引擎 → 在清单里勾上 → 经
///         <see cref="BarCatalog.MergeKeepingSeparators"/> 存盘 → 再读回来还能解析出来；</item>
///   <item>取消勾选它 → 从 <c>Items</c> 里消失，但 <c>CustomEngines</c> 里那条**还在**
///         （否则"取消勾选"等于"删除配置"，用户想加回来得从头再填一遍）；</item>
///   <item>图标覆盖表 / 内缩表 / 图标缓存按 <see cref="BarEngineItem.Key"/> 取键之后，
///         内置条目（Key == Name）的缓存键**逐字节不变**，自建条目也能被
///         <see cref="BarCatalog.ForgetIcon"/> 清到。</item>
/// </list>
/// </para>
///
/// 全部离线：不读真实 settings.json、不落盘、不联网、不弹窗
/// （<c>EngineEditorWindow</c> 只构造不 Show，验证 XAML 解析与样式名）。
/// </summary>
public static partial class SelfTest
{
    /// <summary>
    /// <see cref="BarEntries.VisibleEngines"/>：清单的来源 = 内置目录 + 自建引擎 + 智能直达。
    ///
    /// 为什么必须有这条：设置页那张勾选清单原来是"只遍历目录"。自建引擎与直达条目
    /// **都不在目录里**，于是用户建完了在设置页看不到 —— 症状是"我以为没建成功"。
    /// </summary>
    private static void TestBarEntriesVisibleEngines()
    {
        /* ① 没有配置（旧版本 / 自检 / 还没接线）：只剩内置目录，一条不多一条不少。 */
        List<BarEngineItem> plain = BarEntries.VisibleEngines(null);
        CheckEqual("清单来源：没有配置时条数等于目录条数",
            plain.Count, BarCatalog.Everything.Count);
        Check("清单来源：没有配置时一条都不是自建/直达",
            plain.All(i => BarEntries.SourceOf(BarEntries.TokenOf(i)) != "custom" &&
                           BarEntries.SourceOf(BarEntries.TokenOf(i)) != "go"),
            plain.Count.ToString());

        /* ② 有配置：内置在前（顺序不变），自建、直达接在后面。 */
        var bar = new BarSettings();
        bar.CustomEngines.Add(new EngineDef
        {
            Id = "c:mysearch", Name = "我的搜索", Kind = "search",
            Url = "https://e.com/?q=%s", Category = "自定义",
        });
        bar.GoEntries.Add(new GoEntry
        {
            Id = "g:1a2b3c4d", Type = "url", Target = "https://e.com/", Name = "示例站点",
        });

        List<BarEngineItem> with = BarEntries.VisibleEngines(bar);
        CheckEqual("清单来源：自建 + 直达各多一条",
            with.Count, BarCatalog.Everything.Count + 2);
        Check("清单来源：内置部分顺序不变",
            ReferenceEquals(with[0], BarCatalog.Everything[0]),
            with.Count > 0 ? with[0].Name : "(空)");

        BarEngineItem last = with[with.Count - 1];
        BarEngineItem second = with[with.Count - 2];
        CheckEqual("清单来源：自建引擎排在直达之前", second.Id ?? "", "c:mysearch");
        CheckEqual("清单来源：直达排在最后", last.Id ?? "", "g:1a2b3c4d");
        CheckEqual("清单来源：自建的 Source 标成 custom", second.Source, "custom");
        CheckEqual("清单来源：直达的 Source 标成 go", last.Source, "go");
        CheckEqual("清单来源：自建的名字是显示名", second.Name, "我的搜索");
        CheckEqual("清单来源：自建的 Key 就是 token", second.Key, "c:mysearch");
        CheckEqual("清单来源：直达的 Key 就是 token", last.Key, "g:1a2b3c4d");

        /* ③ 脏数据不许让整条清单消失：无 id 的条目没有 token，谁也引用不到它。 */
        bar.CustomEngines.Add(new EngineDef { Id = "", Name = "没有 id 的脏数据" });
        bar.GoEntries.Add(null!);
        CheckEqual("清单来源：无 id 的自建条目被跳过",
            BarEntries.VisibleEngines(bar).Count, BarCatalog.Everything.Count + 2);

        /* ④ 内置条目的 Key 必须**恒等于**名字：老配置、老图标表、老内缩表全靠这条
         *    "一字不改"地继续工作（T01 定的兼容口径）。 */
        int drift = BarCatalog.Everything.Count(i => !string.Equals(i.Key, i.Name, StringComparison.Ordinal));
        CheckEqual("清单来源：内置条目的 Key 与 Name 逐条相同（老数据的映射是恒等）", drift, 0);
    }

    /// <summary>
    /// <see cref="BarEntries.IsDefined"/>：merge 判"取消勾选"还是"悬空 token"的唯一依据。
    /// 判错任何一边都会出事：判成"没定义"→ 取消勾选无效；判成"有定义"→ 定义丢了也不补回来。
    /// </summary>
    private static void TestBarEntriesIsDefined()
    {
        var bar = new BarSettings();
        bar.CustomEngines.Add(new EngineDef { Id = "c:my1", Name = "我的", Kind = "open", Url = "https://e.com/" });
        bar.GoEntries.Add(new GoEntry { Id = "g:go1", Type = "url", Target = "https://e.com/", Name = "示例" });

        Check("定义判定：自建引擎的定义还在", BarEntries.IsDefined(bar, "c:my1"), "c:my1");
        Check("定义判定：直达条目的定义还在", BarEntries.IsDefined(bar, "g:go1"), "g:go1");
        Check("定义判定：不存在的自建 id 判为悬空", !BarEntries.IsDefined(bar, "c:nope"), "c:nope");
        Check("定义判定：不存在的直达 id 判为悬空", !BarEntries.IsDefined(bar, "g:nope"), "g:nope");

        /* 分隔线与内置名字一律 false —— 它们**必须**永远被保住：分隔线没有"定义"这回事，
         * 内置名字不在那两张表里，判成"有定义"会让用户摆的分组线在保存时消失。 */
        Check("定义判定：分隔线永远算'没有定义'（于是永远保住）",
            !BarEntries.IsDefined(bar, BarCatalog.SeparatorName), BarCatalog.SeparatorName);
        Check("定义判定：内置名字算'没有定义'", !BarEntries.IsDefined(bar, "百度"), "百度");
        Check("定义判定：没有配置时一律 false", !BarEntries.IsDefined(null, "c:my1"), "(null)");
        Check("定义判定：空 token 是 false", !BarEntries.IsDefined(bar, "  "), "(空白)");
    }

    /// <summary>
    /// 守门断言 ①②（端到端）：新建 → 勾上 → 存盘 → 读回来还在；取消勾选 → 从
    /// <c>Items</c> 消失但定义还在。
    ///
    /// 这条走的是**真实的控件**（<see cref="UI.Controls.BarEnginePicker"/>），
    /// 不是自己拼一个 List 假装是勾选结果 —— 因为要复现的 bug 恰恰出在
    /// "控件按名字记勾选、而配置里存的是 c:xxx"这个错位上。
    /// </summary>
    private static void TestBarEnginePickerIds()
    {
        UI.Controls.BarEnginePicker? picker = null;

        try
        {
            var bar = new BarSettings { Items = new List<string> { "百度", "|" } };
            var def = new EngineDef
            {
                Id = "c:mysearch", Name = "我的搜索", Kind = "search",
                Url = "https://e.com/?q=%s", Category = "自定义",
            };
            bar.CustomEngines.Add(def);

            picker = new UI.Controls.BarEnginePicker { Bar = bar };
            picker.EnsureBuilt();

            /* 宿主每次 Refresh 都会做的那一步：把 Items **原样**交给控件。
             * 少了这一步，测试就绕过了"分隔线怎么被记住"这条 ——
             * 而那一格恰恰是最容易被 merge 弄丢的东西。 */
            picker.SetChecked(bar.Items);

            /* ① 清单里真的多出了这一行（不是"建成功了但看不见"）。 */
            int total = CountCheckBoxes(picker, out int disabled);
            CheckEqual("自建引擎：清单条数 = 目录 + 1（一行不多一行不少）",
                total, BarCatalog.Everything.Count + 1);
            CheckEqual("自建引擎：清单里没有灰掉的条目", disabled, 0);

            CheckBox? box = FindCheckBox(picker, "c:mysearch");
            Check("自建引擎：清单里能找到它那一格（Tag 是 token）", box != null,
                box == null ? "(找不到 Tag=c:mysearch 的勾选框)" : null);
            if (box == null) return;

            /* 回填：Items 里没有 c:mysearch，所以它现在**不该**是勾上的。 */
            Check("自建引擎：没在 Items 里时是不勾的", box.IsChecked != true, box.IsChecked?.ToString() ?? "(null)");

            /* 勾上 —— 走真正的 Checked 事件（手点一下等价）。 */
            box.IsChecked = true;
            List<string> ids = picker.SelectedIds();
            Check("自建引擎：勾上之后 SelectedIds 里带着它的 token",
                ids.Contains("c:mysearch", StringComparer.Ordinal), string.Join(",", ids));

            /* 落盘：MergeKeepingSeparators（保存按钮走的就是这条）→ JSON 往返 → 再解析。 */
            List<string> merged = BarCatalog.MergeKeepingSeparators(ids, bar.Items, bar);
            Check("自建引擎：存盘之后 token 还在 Items 里",
                merged.Contains("c:mysearch", StringComparer.Ordinal), string.Join(",", merged));
            Check("自建引擎：分隔线也被保住", merged.Contains(BarCatalog.SeparatorName),
                string.Join(",", merged));

            bar.Items = merged;
            string json = JsonSerializer.Serialize(bar);
            BarSettings? reloaded = JsonSerializer.Deserialize<BarSettings>(json);
            Check("自建引擎：序列化再读回来不丢", reloaded != null);
            BarEntries.Normalize(reloaded);
            BarEngineItem? resolved = BarEntries.ResolveOne("c:mysearch", reloaded, null);
            Check("自建引擎：读回来之后仍然能解析出来", resolved != null,
                resolved == null ? "(解析失败)" : null);
            CheckEqual("自建引擎：读回来之后名字没变", resolved?.Name ?? "", "我的搜索");

            /* ② 取消勾选：从 Items 里消失，但**定义还在**（还能再勾回来）。 */
            box.IsChecked = false;
            ids = picker.SelectedIds();
            Check("取消勾选：SelectedIds 里不再有它",
                !ids.Contains("c:mysearch", StringComparer.Ordinal), string.Join(",", ids));

            merged = BarCatalog.MergeKeepingSeparators(ids, bar.Items, bar);
            Check("取消勾选：Items 里不再有它（merge 不许把它当悬空 token 补回来）",
                !merged.Contains("c:mysearch", StringComparer.Ordinal), string.Join(",", merged));
            CheckEqual("取消勾选：定义仍在 CustomEngines 里", bar.CustomEngines.Count, 1);
            Check("取消勾选：定义仍能被 IsDefined 查到",
                BarEntries.IsDefined(bar, "c:mysearch"), "c:mysearch");
            Check("取消勾选：分隔线仍在（它没有定义，永远保住）",
                merged.Contains(BarCatalog.SeparatorName), string.Join(",", merged));

            /* 反向对照：如果这里把定义一起删了，上面那条"定义仍在"会绿——
             * 所以再钉一条"删了定义之后 token 会被当悬空 token 保住"，
             * 证明两条判据确实是分开的（老配置的兼容面）。 */
            bar.CustomEngines.Clear();
            merged = BarCatalog.MergeKeepingSeparators(new[] { "百度" },
                new List<string> { "百度", "c:mysearch" }, bar);
            Check("定义没了之后：悬空 token 仍被保住（老配置/手改 json 的兼容面）",
                merged.Contains("c:mysearch", StringComparer.Ordinal), string.Join(",", merged));
        }
        catch (Exception ex)
        {
            Check("自建引擎：清单/勾选/存盘整条链", false, ex.GetType().Name + ": " + ex.Message);
        }
        finally
        {
            /* 控件没有挂到任何窗口上，方法返回之后由 GC 收走 —— 不需要 Close，
             * 也不要往它的 Style 上写东西（那会把控件自身那份默认样式覆盖掉）。 */
            picker = null;
        }
    }

    /// <summary>
    /// 图标键迁移（T01 欠的那笔）：<c>CacheKeyFor / OverrideFor / ForgetIcon / InsetFor</c>
    /// 从"按 <see cref="BarEngineItem.Name"/> 取键"改成"按 <see cref="BarEngineItem.Key"/> 取键"。
    ///
    /// 症状对照：改之前，自建引擎换的图标/拖的内缩**写进去读不回来**
    /// （用户看到的是"换了图标一重启又回去"）；内置条目因为 Key == Name，
    /// 缓存键与老版本**逐字节相同**，所以不需要迁移任何存量数据。
    /// </summary>
    private static void TestBarEngineIconKey()
    {
        Func<IReadOnlyDictionary<string, string>?>? savedOverride = null;

        try
        {
            var bar = new BarSettings();
            var def = new EngineDef
            {
                Id = "c:myicon", Name = "我的图标", Kind = "open",
                Url = "https://e.com/", Inset = 0.9,
            };
            bar.CustomEngines.Add(def);
            bar.IconOverrides ??= new Dictionary<string, string>(StringComparer.Ordinal);

            BarEngineItem? custom = BarEntries.VisibleEngines(bar).LastOrDefault();
            Check("图标键：能找到合成出来的自建条目", custom != null && custom.Id == "c:myicon",
                custom?.Id ?? "(null)");
            if (custom == null) return;

            /* ① 内缩表按 Key 读写：用显示名取的话这一步会读回默认值 1.0。 */
            BarIcons.SetInset(bar, custom.Key, 0.75);
            Check("图标键：自建引擎的内缩写进了 IconInsets（键是 c:myicon）",
                bar.IconInsets != null && bar.IconInsets.ContainsKey("c:myicon"),
                bar.IconInsets == null ? "(null)" : string.Join(",", bar.IconInsets.Keys));
            CheckEqual("图标键：内缩读回来就是刚写的那个值",
                BarIcons.InsetOf(bar, custom), 0.75);

            /* ② 内置条目：Key == Name → 老的内缩表键照旧命中。 */
            BarEngineItem? builtin = BarCatalog.Find("百度");
            Check("图标键：目录里有「百度」", builtin != null);
            if (builtin != null)
            {
                bar.IconInsets!["百度"] = 0.8;
                CheckEqual("图标键：老的内缩表（按名字写的键）仍然命中",
                    BarIcons.InsetOf(bar, builtin), 0.8);
            }

            /* ③ 图标缓存：内置条目的缓存键必须与老版本逐字节相同。
             *    这条只能靠"存 → 查得到 → ForgetIcon 清掉"来间接钉住 ——
             *    直接断言键的字符串会把实现细节焊死，而这里要钉的是
             *    "CacheKeyFor 与 ForgetIcon 用的是同一个键"。 */
            BarCatalog.SetIconOverrideSource(() => bar.IconOverrides);
            BarCatalog.ClearIconCache();

            if (builtin != null)
            {
                bar.IconOverrides["百度"] = "custom_missing.png";   // 文件不存在 → 落到内置图标
                BarCatalog.IconFor(builtin, 28);
                Check("图标键：内置条目取过图标之后缓存里有它",
                    BarCatalog.TryGetCachedIcon(builtin, 28, out _), "百度");
                BarCatalog.ForgetIcon(builtin.Key);
                Check("图标键：ForgetIcon 能清掉内置条目的缓存项（键口径一致）",
                    !BarCatalog.TryGetCachedIcon(builtin, 28, out _), "百度");
            }

            /* ④ 自建条目同样：用 Name 取键的话 ForgetIcon 清不到它。
             *    这条就是"换了图标一重启又回去"的守门断言。 */
            bar.IconOverrides["c:myicon"] = "custom_missing2.png";
            BarCatalog.IconFor(custom, 28);
            Check("图标键：自建条目取过图标之后缓存里有它",
                BarCatalog.TryGetCachedIcon(custom, 28, out _), "c:myicon");
            BarCatalog.ForgetIcon(custom.Key);
            Check("图标键：ForgetIcon 能清掉自建条目的缓存项",
                !BarCatalog.TryGetCachedIcon(custom, 28, out _), "c:myicon");

            /* ⑤ 自建条目的 id 不撞内置名字：c: 前缀保证这一点，所以两张表可以共用。 */
            CheckEqual("图标键：自建的 Key 不是显示名", custom.Key, "c:myicon");
            Check("图标键：自建的 Key 与显示名不同",
                !string.Equals(custom.Key, custom.Name, StringComparison.Ordinal), custom.Name);

            /* ⑥ 覆盖表按 Key 取：写上 c:myicon 之后 IconFor 真的会用那个文件。
             *    这里只验"读得到覆盖项"——文件不存在时按"没有覆盖"降级，
             *    与 BarCatalog.OverrideFor 的降级口径一致。 */
            Check("图标键：覆盖表里 c:myicon 这一项读得到",
                bar.IconOverrides.TryGetValue("c:myicon", out string? file) && file == "custom_missing2.png",
                file ?? "(null)");
        }
        catch (Exception ex)
        {
            Check("图标键：内缩/缓存按 Key 取键", false, ex.GetType().Name + ": " + ex.Message);
        }
        finally
        {
            /* 这两处是**全局静态状态**，不清会污染后面的用例（图标缓存是进程级的）。 */
            BarCatalog.SetIconOverrideSource(savedOverride);
            BarCatalog.ClearIconCache();
        }
    }

    /// <summary>
    /// <c>EngineEditorWindow</c> 能建出来：XAML 里的样式名、绑定、控件名都对得上。
    ///
    /// 为什么不 Show：自检是无人值守跑的，弹一个模态窗会把整条流水线卡死。
    /// 但**必须构造一次** —— <c>{StaticResource TextBox.Base}</c> 这类引用解析失败时
    /// 编译期不报错，只在窗口打开那一刻抛，而"新建引擎点了没反应"是最难查的现场。
    /// </summary>
    private static void TestBarEngineEditorBuilds()
    {
        const string Title = "自建引擎编辑窗能建出来（XAML 与样式都对得上）";
        UI.Windows.EngineEditorWindow? win = null;

        try
        {
            var bar = new BarSettings();
            win = new UI.Windows.EngineEditorWindow(bar);
            Check(Title, true);

            Check("引擎编辑窗：三种类型都在",
                win.FindName("KindSearch") is RadioButton &&
                win.FindName("KindOpen") is RadioButton &&
                win.FindName("KindHotkey") is RadioButton,
                win.FindName("KindSearch")?.GetType().Name ?? "null");

            Check("引擎编辑窗：三张表单都在（搜索/网址/快捷键）",
                win.FindName("SearchPanel") is StackPanel &&
                win.FindName("OpenPanel") is StackPanel &&
                win.FindName("HotkeyPanel") is StackPanel, "至少缺一个");

            Check("引擎编辑窗：名字/分组/别名/内缩都在",
                win.FindName("NameBox") is TextBox &&
                win.FindName("CategoryBox") is TextBox &&
                win.FindName("AliasBox") is TextBox &&
                win.FindName("InsetSlider") is Slider, "至少缺一个");

            /* 新 id 的口径：不要用户手填，由 BarEntries.NewId 生成，且不撞已有的。 */
            string first = BarEntries.NewId(bar, "我的搜索");
            Check("引擎编辑窗：新 id 有 c: 前缀", first.StartsWith(BarEntries.CustomPrefix, StringComparison.Ordinal), first);
            Check("引擎编辑窗：新 id 的形状合法", EngineDef.IsWellFormedId(first), first);
            Check("引擎编辑窗：中文名会落到一个稳定的兜底 id",
                BarEntries.NewId(bar, "我的搜索") == first, first);

            bar.CustomEngines.Add(new EngineDef { Id = first, Name = "占用者", Kind = "search" });
            string second = BarEntries.NewId(bar, "我的搜索");
            Check("引擎编辑窗：同名的第二条会换一个 id", second != first, second);
            Check("引擎编辑窗：换出来的 id 仍然合法", EngineDef.IsWellFormedId(second), second);
        }
        catch (Exception ex)
        {
            Check(Title, false, ex.GetType().Name + ": " + ex.Message);
        }
        finally
        {
            try { win?.Close(); } catch { /* 自检清理，失败不影响结论 */ }
        }
    }

    // ── 控件树小工具 ──

    /* 勾选框计数直接复用 <c>SelfTest.Ui.cs</c> 里的 CountCheckBoxes（同一个 partial 类）：
     * 两处各写一份遍历，迟早一处改了「进不进 Panel」的口径而另一处没改，
     * 于是"清单条数"这条断言在两个用例里给出不同的答案。 */

    /// <summary>
    /// 按 Tag（token）找勾选框。
    ///
    /// Tag 换成 token 是本任务的核心改动之一 —— 按**名字**找的话，
    /// 自建引擎（<c>c:slug</c>）在清单里永远找不回自己那一格，
    /// 于是"勾不上也取消不掉"。
    /// </summary>
    private static CheckBox? FindCheckBox(DependencyObject root, string token)
    {
        CheckBox? found = null;
        Walk(root);
        return found;

        void Walk(DependencyObject node)
        {
            if (found != null) return;
            foreach (object child in LogicalTreeHelper.GetChildren(node))
            {
                if (child is CheckBox box &&
                    string.Equals(box.Tag as string, token, StringComparison.Ordinal))
                {
                    found = box;
                    return;
                }
                if (child is DependencyObject childNode) Walk(childNode);
            }
        }
    }
}
