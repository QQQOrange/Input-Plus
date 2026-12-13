using System.Windows;
using System.Windows.Controls;
using InputPlus.Core.Actions;
using InputPlus.Core.Search;

namespace InputPlus;

/* 「先分类、后搜索」这套东西（v1.9.23）的自检。
 *
 * 三组用例：
 *   A. 动作目录的纯函数（分类清单 / 按类取子集 / 一个动作是否匹配）；
 *   B. 全局搜索的分类过滤（Query 的 kind 参数、KindsOf 的顺序）；
 *   C. 宏动作面板的**组成**（四件控件都在、搜索框里没塞分类、两个下拉的项怎么算、
 *      两个宽度下的高度预算）。
 *
 * 为什么几乎全部走纯函数 / 静态构造器：这些断言要挡的是"算法被改坏"，
 * 不需要真窗口、真宿主、真键盘 —— 真点一遍既慢又会挂在模态窗口上。
 * 界面部分只 new 视图、不 Show、不点（同 TestMacroInsertGroups 的做法）。
 */
public static partial class SelfTest
{
    /// <summary>
    /// 自检样例动作：3 个分类 + 2 条隐藏 + 1 条空分类 + 1 条只有短名/描述才能命中的。
    ///
    /// 特意做成 200 条真实目录的"缩小模型"：隐藏项（openUrl / openFolder 那种只为老配置
    /// 保留执行能力的）、空分类（历史数据里可能有）、重复分类（窗口功能两条）都在里面。
    /// </summary>
    private static List<ActionInfo> SampleActions() => new()
    {
        new("doNothing", "基础", "不绑定", "该组合键不执行任何动作", ShortTitle: "不绑定"),
        new("winPin", "窗口功能", "窗口置顶 / 取消", "让当前窗口永远在最前面", ShortTitle: "置顶"),
        new("winSnapLeft", "窗口功能", "贴左半屏", "Win11 风格贴边"),
        new("upperCase", "文本编辑", "转大写", "把选中文本转成大写"),
        new("probe", "文本编辑", "标题甲乙", "描述丙丁", ShortTitle: "短名独有"),
        new("smartOpen", "智能直达", "智能直达", "先选中一段文字再按这个键", Hidden: true),
        new("openUrl", "系统", "打开网址", "打开参数里的网址", Hidden: true),
        new("orphan", "", "孤儿动作", "分类是空的"),
    };

    /// <summary>
    /// 自检样例搜索结果：覆盖 11 种 Kind 里的 6 种（含排在最后一位的 Qbar），
    /// 以及"同一关键词在不同类里都有命中"这种情况。
    /// </summary>
    private static List<GlobalHit> SampleHits() => new()
    {
        new("页面", "按键映射", "打开这个页面", Page: "keys", Keywords: "key remap"),
        new("页面", "别名替换", "打开这个页面", Page: "hotstrings"),
        new("功能", "改键：单击出什么、长按出什么", "按键映射", Page: "keys"),
        new("功能", "别名替换：打缩写自动展开", "别名替换", Page: "hotstrings"),
        new("动作", "窗口置顶 / 取消", "窗口功能", Page: "keys"),
        new("别名", "mail", "邮箱地址", Page: "hotstrings", AliasTrigger: "mail"),
        new("别名", "addr", "家庭地址", Page: "hotstrings", AliasTrigger: "addr"),
        new("手势", "左划", "后侧键 · 后退", Page: "gestures"),
        new("Qbar", "bili", "Qbar · 搜索", Page: "qbar"),
    };

    /// <summary>
    /// A 组：动作目录的三个纯函数。
    ///
    /// 这里是"先分类、后搜索"两个页面（宏动作面板 / Ctrl+K 面板）共用的唯一实现，
    /// 出一次错两边同时错，所以边界全钉一遍：出现顺序不能变成字典序
    /// （用户记得"基础在最上面"）、隐藏动作不算分类也不算可选、
    /// 分类比较必须走中文原文（拿译文比是**空**）、多词是「且」。
    /// </summary>
    private static void TestActionCategoryPure()
    {
        Section("动作分类与匹配（纯函数）");

        var items = SampleActions();

        // ---- 分类清单 ----
        var cats = ActionCatalog.CategoryList(items);
        CheckEqual("分类清单：去重后按出现顺序（基础 / 窗口功能 / 文本编辑）",
            string.Join("|", cats), "基础|窗口功能|文本编辑");

        Check("分类清单：隐藏动作不贡献分类（智能直达 / 系统都只藏在隐藏项里）",
            !cats.Contains("智能直达") && !cats.Contains("系统"),
            string.Join("|", cats));

        Check("分类清单：空分类不算一类", !cats.Contains(""), string.Join("|", cats));

        var dictOrder = cats.OrderBy(c => c, StringComparer.Ordinal).ToList();
        Check("分类清单：不许排序（出现顺序 ≠ 字典序）",
            !cats.SequenceEqual(dictOrder),
            "出现顺序 = " + string.Join(",", cats) + " / 字典序 = " + string.Join(",", dictOrder));

        // ---- 按分类取子集 ----
        var win = ActionCatalog.InCategory(items, "窗口功能");
        Check("按分类取子集：只剩这一类的可见动作",
            win.Count == 2 && win.All(i => i.Category == "窗口功能"), $"{win.Count} 条");

        CheckEqual("null 分类 = 全部可见动作", ActionCatalog.InCategory(items, null).Count, 6);
        CheckEqual("空串分类 = 全部可见动作", ActionCatalog.InCategory(items, "").Count, 6);
        CheckEqual("空白分类 = 全部可见动作", ActionCatalog.InCategory(items, "   ").Count, 6);
        CheckEqual("「全部分类」的 Tag 就是空串", ActionCatalog.AllCategories, "");

        // ---- 原文 / 译文 ----
        /* 拿**译文**去比必须一条都取不到：分类的身份是中文原文。
         * 不真去切语言（切了要还、顺序也会乱），直接读英文包里那条译文 ——
         * 等价于"英文界面下 Loc.T("窗口功能") 给出这串"，而它不该命中。
         * 这就是"界面切成英文后，原文比较不会因为翻译失配"的守卫。 */
        string english = Loc.PackForTest("en-US").TryGetValue("窗口功能", out string? en)
            ? en
            : "(英文包里缺这条)";
        Check("分类比较是原文：拿译文去比是空的（英文界面下也不会失配）",
            ActionCatalog.InCategory(items, english).Count == 0, english);
        Check("分类比较是原文：中文原文照样命中",
            ActionCatalog.InCategory(items, "窗口功能").Count == 2);

        // ---- 关键词匹配 ----
        var probe = items.First(i => i.Id == "probe");
        Check("匹配标题", ActionCatalog.Matches(probe, "标题甲"));
        Check("匹配短名", ActionCatalog.Matches(probe, "短名独有"));
        Check("匹配描述", ActionCatalog.Matches(probe, "丙丁"));
        Check("匹配 Id", ActionCatalog.Matches(probe, "prob"));
        Check("匹配分类（看得见的那个名字）", ActionCatalog.Matches(probe, "文本编辑"));

        Check("多个词是「且」：都命中才算", ActionCatalog.Matches(items[1], "窗口 置顶"));
        Check("多个词是「且」：有一个不命中就整条不算",
            !ActionCatalog.Matches(items[1], "窗口 不存在的词"));

        Check("空查询不筛：空格串 = 没有关键词", ActionCatalog.Matches(items[0], " "));
        Check("空查询不筛：null 也不筛", ActionCatalog.Matches(items[0], null));

        Check("大小写不敏感（Id）", ActionCatalog.Matches(items[1], "WINPIN"));
        Check("大小写不敏感（描述里的英文）", ActionCatalog.Matches(items[2], "win11"));

        Check("隐藏动作永远不匹配（哪怕 Id 一模一样）",
            !ActionCatalog.Matches(items.First(i => i.Id == "smartOpen"), "smartOpen"));

        Check("分类与关键词是「且」：贴左 在窗口功能里命中、在文本编辑里不命中",
            items.Any(i => ActionCatalog.Matches(i, "窗口功能", "贴左")) &&
            !items.Any(i => ActionCatalog.Matches(i, "文本编辑", "贴左")));
    }

    /// <summary>
    /// B 组：全局搜索的分类过滤。
    ///
    /// 三条最容易写错的语义都在这儿：
    ///   · 空查询时分类**仍然**生效（否则点了分类没反应，像 bug）；
    ///   · 数据里没有的分类返回**空**，不静默退回"全部"（静默会让 bug 藏起来）；
    ///   · <c>max</c> 在分类**之后**生效（是"该分类内最多几条"）。
    /// </summary>
    private static void TestGlobalSearchKind()
    {
        Section("全局搜索：按种类筛");

        var hits = SampleHits();

        // ---- KindsOf ----
        var kinds = GlobalSearch.KindsOf(hits);
        var expected = GlobalSearch.KindOrder.Where(k => kinds.Contains(k)).ToList();
        Check("种类清单：顺序与 KindOrder 一致", kinds.SequenceEqual(expected),
            string.Join(",", kinds));
        CheckEqual("种类清单：只给数据里真有的", kinds.Count, 6);

        var withFuture = hits.Append(new GlobalHit("未来", "未来的东西", "样例"));
        var kinds2 = GlobalSearch.KindsOf(withFuture);
        Check("种类清单：未列名的 Kind 追加在末尾（不被丢掉）",
            kinds2.Count == 7 && kinds2[^1] == "未来", string.Join(",", kinds2));

        CheckEqual("种类清单：空 Kind 不算一类", GlobalSearch.KindsOf(new List<GlobalHit>
        {
            new("", "没分类的东西", "x"),
        }).Count, 0);

        // ---- 空查询 + 分类 ----
        var aliasOnly = GlobalSearch.Query(hits, "", "别名");
        Check("空查询 + 分类：仍然只给这一类的",
            aliasOnly.Count == 2 && aliasOnly.All(h => h.Kind == "别名"), $"{aliasOnly.Count} 条");

        // ---- 非空查询 + 分类 ----
        Check("非空查询 + 分类：不筛时能搜到 mail",
            GlobalSearch.Query(hits, "mail", null).Any(h => h.Title == "mail"));

        var q1 = GlobalSearch.Query(hits, "mail", "别名");
        Check("非空查询 + 分类：这一类里命中",
            q1.Count > 0 && q1[0].Title == "mail", string.Join(",", q1.Select(h => h.Title)));

        var q2 = GlobalSearch.Query(hits, "mail", "页面");
        Check("非空查询 + 分类：别的类里搜不到",
            q2.All(h => h.Kind == "页面") && q2.All(h => h.Title != "mail"));

        // ---- 未知分类 ----
        CheckEqual("未知分类：返回空（不静默退回全部）",
            GlobalSearch.Query(hits, "mail", "不存在的类").Count, 0);
        CheckEqual("未知分类：空查询也返回空",
            GlobalSearch.Query(hits, "", "不存在的类").Count, 0);

        // ---- "*" / 空串 / null ----
        CheckEqual("「*」与 null 等价",
            GlobalSearch.Query(hits, "mail", GlobalSearch.AllKinds).Count,
            GlobalSearch.Query(hits, "mail", null).Count);
        CheckEqual("空串与 null 等价",
            GlobalSearch.Query(hits, "mail", "").Count,
            GlobalSearch.Query(hits, "mail", null).Count);

        // ---- max 在分类之后 ----
        CheckEqual("max：全量取前 5", GlobalSearch.Query(hits, "", null, 5).Count, 5);

        var capped = GlobalSearch.Query(hits, "", "别名", 5);
        Check("max：分类内最多 5 条，且全是这一类的",
            capped.Count <= 5 && capped.All(h => h.Kind == "别名"), $"{capped.Count} 条");

        /* 这一条才是"过滤在 Take 之前"的真正证据：Qbar 那条排在数据第 9 位，
         * 如果先 Take(1) 再过滤，结果必然是空。 */
        var late = GlobalSearch.Query(hits, "", "Qbar", 1);
        Check("过滤在 Take 之前：排在数据末尾的那一类 + max=1 也能取到",
            late.Count == 1 && late[0].Kind == "Qbar", $"{late.Count} 条");

        // ---- 排序不受分类影响 ----
        var all = GlobalSearch.Query(hits, "别名", null);
        string firstKind = all.Count > 0 ? all[0].Kind : "";
        var scoped = GlobalSearch.Query(hits, "别名", firstKind);
        Check("同一查询：不筛分类与筛首条分类，首条相同",
            all.Count > 0 && scoped.Count > 0 && scoped[0].Title == all[0].Title,
            $"{all.FirstOrDefault()?.Title} / {scoped.FirstOrDefault()?.Title}");

        // ---- 徽章显示 ----
        var page = hits[0];
        CheckEqual("DisplayKind = 翻译器给的那个名字", page.DisplayKind, Loc.T("页面"));
        CheckEqual("DisplayKind 不改 Kind 本身（过滤仍用原文）", page.Kind, "页面");
    }

    /// <summary>
    /// C 组：宏动作面板（"分类 → 搜索 → 功能 + 参数"四件套）。
    ///
    /// 只 new 视图、不 Show、不点：
    ///   · 控件存在性 + 搜索框里**没有**分类（"面板上只留一个分类控件"这条设计被钉住）；
    ///   · 两个下拉的项怎么算（纯静态构造器，不需要宿主）；
    ///   · 578px（@1240 窗口）与 318px（@980 最窄窗口）两个宽度下的高度预算。
    /// </summary>
    private static void TestMacroActionPanel()
    {
        Section("宏动作面板：分类 → 搜索 → 功能");

        var view = new UI.Views.MacrosView();

        var panel = view.FindName("ActionEditPanel") as FrameworkElement;
        var category = view.FindName("ActionCategoryBox") as ComboBox;
        var search = view.FindName("ActionSearchBox") as UI.Controls.SearchField;
        var stepBox = view.FindName("ActionStepBox") as ComboBox;
        var argBox = view.FindName("ActionArgBox") as TextBox;

        Check("宏动作面板：分类下拉在", category != null);
        Check("宏动作面板：搜索框是统一的 SearchField", search != null);
        Check("宏动作面板：功能下拉在", stepBox != null);
        Check("宏动作面板：参数框在", argBox != null);

        Check("宏动作面板：默认收起（没选中动作步骤时不占位置）",
            panel?.Visibility == Visibility.Collapsed);

        /* 搜索框**不**调 SetCategories：面板上只留一个分类控件（外置的那个）。
         * SelectedTag 恒为 null 就是"没塞分类"的直接证据 ——
         * 一旦有人给搜索框也装 19 个分类，这里立刻红。 */
        Check("宏动作面板：搜索框里没塞分类（面板上只有一个分类控件）",
            search?.SelectedTag == null, search?.SelectedTag);

        if (panel is System.Windows.Controls.Panel rows)
        {
            var hint = rows.Children.OfType<TextBlock>().FirstOrDefault();
            var grids = rows.Children.OfType<Grid>().ToList();

            /* Collapsed 的元素 Measure 出来恒为 0，量之前先临时显示；
             * 而且**必须先把 Width 钉住**再量 —— 只给 Measure 约束时星号列会按内容宽度算，
             * 318 那一档等于什么都没量到（同一个 DesiredSize 会原样返回）。
             * Width 取的就是运行时那一列给它的宽度：@1240 窗口 = 578，@980 最窄 = 318。 */
            foreach (var (width, why) in new[] { (578.0, "@1240 窗口"), (318.0, "@980 最窄窗口") })
            {
                panel.Visibility = Visibility.Visible;
                panel.Width = width;
                panel.Measure(new Size(width, double.PositiveInfinity));

                double height = panel.DesiredSize.Height;
                Log.AppendLine($"[观测] 动作面板 {width:F0}px 宽 → {panel.DesiredSize.Width:F1}×{height:F1}px（{why}）");
                Check($"宏动作面板：{width:F0}px 宽时确实按这个宽度排版（否则下一条等于没量）",
                    panel.DesiredSize.Width >= width - 1, $"{panel.DesiredSize.Width:F1}px");
                Check($"宏动作面板：{width:F0}px 宽时总高 ≤140px", height <= 140, $"{height:F1}px");
                Check($"宏动作面板：{width:F0}px 宽时总高 ≥80px（三行都在，没被折叠）",
                    height >= 80, $"{height:F1}px");
            }

            panel.Width = double.NaN;
            panel.Visibility = Visibility.Collapsed;

            CheckEqual("宏动作面板：两行控件（分类+搜索 / 功能+参数）", grids.Count, 2);
            /* 说明文字必须折行：它是最长的一行，不折的话最小窗口下会把面板撑破
             * （318 − 两行控件之后只剩一条，靠 TextWrapping 收住）。 */
            Check("宏动作面板：说明文字会折行（最窄窗口下不撑破）",
                hint?.TextWrapping == TextWrapping.Wrap);
        }

        var sample = SampleActions();

        // ---- 分类下拉的组成 ----
        var catItems = UI.Views.MacrosView.CategoryItemsFor(sample);
        Check("宏动作面板：分类下拉第一项是「全部分类」（老配置的默认出口）",
            catItems.Count > 1 && (catItems[0].Tag as string) == ActionCatalog.AllCategories,
            $"{catItems.Count} 项");
        CheckEqual("宏动作面板：「全部分类」显示为译文", catItems[0].Content as string, Loc.T("全部分类"));
        Check("宏动作面板：后面的分类与动作目录同序同集合",
            catItems.Skip(1).Select(i => i.Tag as string)
                    .SequenceEqual(ActionCatalog.CategoryList(sample)),
            string.Join(",", catItems.Skip(1).Select(i => i.Tag as string)));
        Check("宏动作面板：分类的 Tag 是中文原文（不是译文）",
            catItems.Skip(1).Select(i => i.Tag as string).SequenceEqual(ActionCatalog.CategoryList(sample)),
            string.Join(",", catItems.Skip(1).Select(i => i.Tag as string)));
        CheckEqual("宏动作面板：分类的显示文是译文",
            catItems[1].Content as string, Loc.T(catItems[1].Tag as string ?? ""));

        // ---- 功能下拉的组成 ----
        var all = UI.Views.MacrosView.ActionItemsFor(sample, ActionCatalog.AllCategories, "", null);
        var visibleIds = sample.Where(a => !a.Hidden).Select(a => a.Id).ToList();
        Check("宏动作面板：全部分类 + 空关键词 = 全部可见动作",
            all.Count == visibleIds.Count && all.All(i => visibleIds.Contains(i.Tag as string ?? "")),
            $"{all.Count} 项");
        Check("宏动作面板：功能下拉不含隐藏动作",
            all.All(i => i.Tag as string != "smartOpen" && i.Tag as string != "openUrl"));

        var scoped = UI.Views.MacrosView.ActionItemsFor(sample, "窗口功能", "", null);
        Check("宏动作面板：选了分类就只剩这一类",
            scoped.Count == 2 && scoped.All(i => (i.Tag as string ?? "").StartsWith("win", StringComparison.Ordinal)),
            string.Join(",", scoped.Select(i => i.Tag as string)));

        var searched = UI.Views.MacrosView.ActionItemsFor(sample, "窗口功能", "贴左", null);
        Check("宏动作面板：分类 ∩ 关键词",
            searched.Count == 1 && (searched[0].Tag as string) == "winSnapLeft",
            string.Join(",", searched.Select(i => i.Tag as string)));

        var nowhere = UI.Views.MacrosView.ActionItemsFor(sample, "窗口功能", "不存在的词", null);
        Check("宏动作面板：关键词一个都不命中时列表为空（不是退回全部）", nowhere.Count == 0);

        /* 老配置里被隐藏的动作：在其它分类下也必须挂得住，
         * 而且要用**它自己的本名**出现 —— 不然用户会以为动作被换掉了。 */
        var backfill = UI.Views.MacrosView.ActionItemsFor(sample, "窗口功能", "", "smartOpen");
        Check("宏动作面板：老配置里被隐藏的动作仍能回填（插在第 0 位）",
            backfill.Count == 3 && (backfill[0].Tag as string) == "smartOpen",
            string.Join(",", backfill.Select(i => i.Tag as string)));
        CheckEqual("宏动作面板：回填项用它自己的本名，不写「旧功能」",
            backfill[0].Content as string, "智能直达");

        var keepExisting = UI.Views.MacrosView.ActionItemsFor(sample, "窗口功能", "", "winPin");
        Check("宏动作面板：已经在列表里的动作不会被重复插入", keepExisting.Count == 2);
    }
}
