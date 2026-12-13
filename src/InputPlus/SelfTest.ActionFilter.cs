using System.Windows;
using System.Windows.Controls;
using InputPlus.Core.Actions;
using InputPlus.Core.Search;

namespace InputPlus;

/* 「先分类、后搜索」这套东西的自检（v1.9.23 起，v1.9.24 改过形状）。
 *
 * 三组用例：
 *   A. 动作目录的纯函数（分类清单 / 按类取子集 / 一个动作是否匹配）；
 *   B. 全局搜索的分类过滤（Query 的 kind 参数、KindsOf 的顺序）；
 *   C. 宏动作面板的**组成**（分类在搜索框里、外置分类框必须消失、
 *      参数格按需显隐、"全部分类"能选回去、两个下拉的项怎么算、
 *      两个宽度下的高度预算）。
 *
 * 为什么几乎全部走纯函数 / 静态构造器：这些断言要挡的是"算法被改坏"，
 * 不需要真窗口、真宿主、真键盘 —— 真点一遍既慢又会挂在模态窗口上。
 * 界面部分只 new 视图、不 Show、不点（同 TestMacroInsertGroups 的做法）。
 * 唯一一处"真控件"是 new 一个 SearchField 亲手装分类 —— 那是在验"选得回去"，
 * 光看静态数据验不出来。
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
    /// C 组：宏动作面板（"分类 → 搜索 → 功能 + 参数"）。
    ///
    /// 只 new 视图、不 Show、不点：
    ///   · 控件存在性 + **外置分类框必须不存在**（v1.9.24 把分类搬进了搜索框）；
    ///   · 分类往返：装 19 类之后能选到某一类，也能选回「全部分类」
    ///     （专治 <c>SelectCategory(null)</c> 提前 return 那个坑）；
    ///   · 参数格按需显隐（<c>ArgNeeded</c> 纯函数 + 两个控件默认收起）；
    ///   · 两个下拉的项怎么算（纯静态构造器，不需要宿主）；
    ///   · 578px（@1240 窗口）与 318px（@980 最窄窗口）两个宽度下的高度预算。
    ///
    /// 视图里的 <c>ActionSearchBox.SelectedTag</c> 在自检环境里是 <c>null</c>：
    /// 分类是 <c>FillActionCategories</c>（要 _host 的动作目录）装进去的，
    /// 而这里没有宿主 —— 所以"默认「全部分类」"这条改在真 SearchField 上验，
    /// 等价且不依赖宿主。视图里那根线由 XAML 的 CategoryChanged="..." 保证
    /// （事件名写错编译就过不去），另有 §E 一致性守卫盯着控件身份。
    /// </summary>
    private static void TestMacroActionPanel()
    {
        Section("宏动作面板：分类 → 搜索 → 功能");

        var view = new UI.Views.MacrosView();

        var panel = view.FindName("ActionEditPanel") as FrameworkElement;
        var search = view.FindName("ActionSearchBox") as UI.Controls.SearchField;
        var stepBox = view.FindName("ActionStepBox") as ComboBox;
        var argBox = view.FindName("ActionArgBox") as TextBox;
        var argPanel = view.FindName("ActionArgPanel") as FrameworkElement;
        var argHint = view.FindName("ActionArgHint") as TextBlock;
        var captureButton = view.FindName("ActionArgCaptureButton") as Button;
        var notice = view.FindName("ActionStepNotice") as TextBlock;

        /* 外置分类框必须消失：v1.9.24 之前这里是"150px 分类下拉 + 搜索框"并排，
         * 与全软件其它 12 处 SearchField 的观感不一致，用户认不出那是搜索框。
         * 这条断言是防回潮的钉子 —— 谁把分类搬回框外，这里立刻红。 */
        Check("宏动作面板：外置分类框已删掉（分类在搜索框里）",
            view.FindName("ActionCategoryBox") == null);

        Check("宏动作面板：搜索框是统一的 SearchField", search != null);
        Check("宏动作面板：功能下拉在", stepBox != null);
        Check("宏动作面板：参数框在", argBox != null);

        /* 参数格默认整格收起：大多数动作不需要参数，常驻一个空框只会让人猜它是干什么的。 */
        Check("宏动作面板：参数格在", argPanel != null);
        Check("宏动作面板：参数格默认收起（不需要参数时不占位置）",
            argPanel?.Visibility == Visibility.Collapsed, argPanel?.Visibility.ToString());
        Check("宏动作面板：参数提示在，且默认收起",
            argHint != null && argHint.Visibility == Visibility.Collapsed);
        Check("宏动作面板：参数提示会折行", argHint?.TextWrapping == TextWrapping.Wrap);

        /* 「录制按键」按钮与"当前功能不在这一分类里"那行提示：都必须在、都默认收起。
         * 常驻出现会让"不需要参数的动作"也顶着两个空控件。 */
        Check("宏动作面板：录制按键按钮在", captureButton != null);
        Check("宏动作面板：录制按键按钮默认收起",
            captureButton?.Visibility == Visibility.Collapsed, captureButton?.Visibility.ToString());
        Check("宏动作面板：动作不在分类里的提示在", notice != null);
        Check("宏动作面板：动作不在分类里的提示默认收起",
            notice?.Visibility == Visibility.Collapsed, notice?.Visibility.ToString());
        Check("宏动作面板：动作不在分类里的提示会折行",
            notice?.TextWrapping == TextWrapping.Wrap);

        Check("宏动作面板：默认收起（没选中动作步骤时不占位置）",
            panel?.Visibility == Visibility.Collapsed);

        if (panel is System.Windows.Controls.Panel rows)
        {
            /* 说明文字是**最后**一个 TextBlock：中间夹了 ActionStepNotice，
             * 用 FirstOrDefault 会拿错对象（两条都 Wrap，断言会假通过）。 */
            var hint = rows.Children.OfType<TextBlock>().LastOrDefault();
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

            /* 结构上的证据：第一行**就是**搜索框本身，不是"分类下拉 + 搜索框"并排。
             * 直接子元素 = [SearchField, Grid(功能+参数), ActionStepNotice, TextBlock(说明)]。 */
            Check("宏动作面板：第一行就是搜索框本身（左边没有并排的分类框）",
                rows.Children.Count == 4 && ReferenceEquals(rows.Children[0], search),
                $"{rows.Children.Count} 个直接子元素");

            CheckEqual("宏动作面板：只剩一行 Grid（功能 + 参数），分类那行是搜索框本身", grids.Count, 1);
            /* 说明文字必须折行：它是最长的一行，不折的话最小窗口下会把面板撑破
             * （318 − 两行控件之后只剩一条，靠 TextWrapping 收住）。 */
            Check("宏动作面板：说明文字会折行（最窄窗口下不撑破）",
                hint?.TextWrapping == TextWrapping.Wrap);
        }

        var sample = SampleActions();

        // ---- 分类项的组成 ----
        var catItems = UI.Views.MacrosView.CategoryItemsFor(sample);
        Check("宏动作面板：分类第一项是「全部分类」（老配置的默认出口）",
            catItems.Count > 1 && catItems[0].Tag == ActionCatalog.AllCategories,
            $"{catItems.Count} 项");
        CheckEqual("宏动作面板：「全部分类」显示为译文", catItems[0].Label, Loc.T("全部分类"));
        Check("宏动作面板：后面的分类与动作目录同序同集合",
            catItems.Skip(1).Select(i => i.Tag)
                    .SequenceEqual(ActionCatalog.CategoryList(sample)),
            string.Join(",", catItems.Skip(1).Select(i => i.Tag)));

        /* Tag 必须是中文原文、Label 才是译文：分类的身份要拿去和
         * ActionCatalog.Matches（Ordinal 比原文）对，一旦 Tag 存了译文，
         * 切语言之后整排分类全部失配。
         * 注意 Label 用的是**当前语言**（中文界面上就等于原文），
         * 所以这里不能拿英文包的值去比 Label —— 英文包只用来证明"译文 ≠ 原文"。 */
        string? enWindow = Loc.PackForTest("en-US").TryGetValue("窗口功能", out string? enVal) ? enVal : null;
        var winCat = catItems.FirstOrDefault(i => i.Tag == "窗口功能");
        Check("宏动作面板：分类的 Tag 是中文原文", winCat != null && winCat!.Tag == "窗口功能",
            winCat?.Tag);
        Check("宏动作面板：分类的 Label 跟随当前语言",
            winCat != null && winCat.Label == Loc.T("窗口功能"), winCat?.Label);
        Check("宏动作面板：译文与原文不同，且拿译文当分类一定取不到动作"
              + "（这就是 Tag 不能存译文的原因）",
            enWindow != null && enWindow != "窗口功能"
            && ActionCatalog.InCategory(sample, enWindow).Count == 0,
            enWindow);
        CheckEqual("宏动作面板：分类的显示文是译文",
            catItems[1].Label, Loc.T(catItems[1].Tag));

        // ---- 分类往返（真控件）----
        /* 这一段是"选得回去"的唯一可执行证据：SearchField.SelectCategory(null)
         * 会直接 return（"没有标识就别选"的守卫），而「全部分类」的 Tag 是空串 ——
         * 若宿主直接把 null 传下去，「全部分类」就再也选不回来了，下拉会卡在
         * 用户上次点的那一类上。 */
        var field = new UI.Controls.SearchField();
        field.SetCategories(catItems.ToArray());
        CheckEqual("宏动作面板：装完分类默认选中「全部分类」",
            field.SelectedTag, ActionCatalog.AllCategories);

        UI.Views.MacrosView.SelectCategoryOrAll(field, "窗口功能");
        CheckEqual("宏动作面板：能选到某一类", field.SelectedTag, "窗口功能");

        UI.Views.MacrosView.SelectCategoryOrAll(field, null);
        CheckEqual("宏动作面板：传 null 也能选回「全部分类」（不是卡在上一个类）",
            field.SelectedTag, ActionCatalog.AllCategories);

        UI.Views.MacrosView.SelectCategoryOrAll(field, "窗口功能");
        UI.Views.MacrosView.SelectCategoryOrAll(field, "");
        CheckEqual("宏动作面板：传空串同样落回「全部分类」",
            field.SelectedTag, ActionCatalog.AllCategories);

        /* 目录里已经没有这个分类：SelectCategory 找不到就不动，
         * 落点必须仍然是「全部分类」——不能变成"卡住不动"或"选中第一类"。 */
        UI.Views.MacrosView.SelectCategoryOrAll(field, "这个分类已经没有了");
        CheckEqual("宏动作面板：分类不存在时仍停在「全部分类」",
            field.SelectedTag, ActionCatalog.AllCategories);

        // ---- 参数格要不要露出来（纯函数）----
        /* 样例动作里没有 NeedsArg 的项（<see cref="SampleActions"/> 的计数断言都按 8 条算），
         * 所以这里单独造两条，形状照真实目录里的「打开网址」。 */
        var needsArg = new ActionInfo("openUrl", "系统", "打开网址", "打开参数里的网址",
            NeedsArg: true, ArgHint: "例如 https://github.com");
        Check("参数格：需要参数的动作 → 露出来", UI.Views.MacrosView.ArgNeeded(needsArg));
        Check("参数格：需要参数的动作带着某条提示（否则框下那行就没东西可显示）",
            !string.IsNullOrWhiteSpace(needsArg.ArgHint), needsArg.ArgHint);

        Check("参数格：不需要参数的动作 → 收起",
            !UI.Views.MacrosView.ArgNeeded(sample.First(i => i.Id == "winPin")));

        Check("参数格：查不到的动作（null）→ 收起",
            !UI.Views.MacrosView.ArgNeeded(null));

        /* customKey 是唯一的例外：NeedsArg 是 false，但 Arg 里装的是"键 + 应用"的
         * 序列化结果。当成"无参数"处理会既藏了编辑入口又把配置清空 —— 直接废掉那条动作。 */
        var customKey = new ActionInfo("customKey", "自定义按键", "发送按键（可绑定应用）", "把设定的键发给它");
        Check("参数格：customKey 的 NeedsArg 是 false（所以不能只看它）", !customKey.NeedsArg);
        Check("参数格：customKey 仍然要参数格（它的 Arg 是序列化配置）",
            UI.Views.MacrosView.ArgNeeded(customKey));

        // ---- 「录制按键」按钮（纯函数）----
        Check("录制按钮：customKey → 露", UI.Views.MacrosView.ShowsCaptureButton(customKey));
        Check("录制按钮：普通动作 → 不露",
            !UI.Views.MacrosView.ShowsCaptureButton(needsArg));
        Check("录制按钮：查不到的动作（null）→ 不露",
            !UI.Views.MacrosView.ShowsCaptureButton(null));

        /* 按钮文字按 spec 里的 Key 判，而不是"arg 字符串非空"：
         * 空 spec 序列化出来也是一串非空 JSON，拿它判会把"从没录过"显示成"重新录制"。 */
        string emptySpecArg = new CustomKeySpec().ToArg();
        Check("录制按钮：空 spec 的 arg 仍然是非空 JSON（所以不能拿它判）",
            emptySpecArg.Length > 0, emptySpecArg);
        CheckEqual("录制按钮：没录过键 → 显示「录制按键」",
            UI.Views.MacrosView.CaptureButtonText(emptySpecArg), Loc.T("录制按键"));
        CheckEqual("录制按钮：arg 是空串 → 也是「录制按键」",
            UI.Views.MacrosView.CaptureButtonText(""), Loc.T("录制按键"));

        var recordedSpec = new CustomKeySpec { Key = "ctrl+c" };
        CheckEqual("录制按钮：录过键 → 显示「重新录制」",
            UI.Views.MacrosView.CaptureButtonText(recordedSpec.ToArg()), Loc.T("重新录制"));

        /* 手填纯键名的老 arg（CustomKeySpec.FromArg 兼容那条路）也算"录过" */
        CheckEqual("录制按钮：arg 是纯键名（老配置）→ 也算录过，显示「重新录制」",
            UI.Views.MacrosView.CaptureButtonText("ctrl+v"), Loc.T("重新录制"));

        // ---- 参数框在「只读」与「可编辑」之间必须切换得回来 ----
        /* 这条是本轮最容易漏的：只加了 IsReadOnly = true，却没在别的动作上复位，
         * 结果"选过自定义按键之后，其它动作的参数框再也打不进字"。
         * 证据不是"我写了那一行"，而是拿一个真 TextBox 走一遍来回。 */
        var probeBox = new TextBox();
        UI.Views.MacrosView.ApplyArgBoxMode(probeBox, customKey);
        Check("参数框：customKey → 只读、不进 Tab 序列",
            probeBox.IsReadOnly && !probeBox.IsTabStop, $"只读={probeBox.IsReadOnly} TabStop={probeBox.IsTabStop}");

        UI.Views.MacrosView.ApplyArgBoxMode(probeBox, needsArg);
        Check("参数框：换成需要参数的普通动作 → **复位成可编辑**（这条专治「只加不复位」）",
            !probeBox.IsReadOnly && probeBox.IsTabStop,
            $"只读={probeBox.IsReadOnly} TabStop={probeBox.IsTabStop}");

        UI.Views.MacrosView.ApplyArgBoxMode(probeBox, customKey);
        UI.Views.MacrosView.ApplyArgBoxMode(probeBox, null);
        Check("参数框：从 customKey 换到查不到的动作 → 也复位成可编辑",
            !probeBox.IsReadOnly && probeBox.IsTabStop,
            $"只读={probeBox.IsReadOnly} TabStop={probeBox.IsTabStop}");

        // ---- 换动作跨过 customKey 这条边要重置 arg ----
        Check("换动作：换到 customKey → 跨边界（要重置 arg）",
            UI.Views.MacrosView.CrossesCustomKey(customKey, "openUrl"));
        Check("换动作：从 customKey 换走 → 也跨边界",
            UI.Views.MacrosView.CrossesCustomKey(needsArg, "customKey"));
        Check("换动作：普通动作之间 → 不跨边界",
            !UI.Views.MacrosView.CrossesCustomKey(needsArg, "winPin"));

        // ---- 「当前功能不在这一分类里」的文案 ----
        string noticeText = UI.Views.MacrosView.StepNoticeText("winSnapLeft");
        Check("提示文案：占位符被替换掉了", !noticeText.Contains("{0}"), noticeText);
        Check("提示文案：不是空话", noticeText.Length > Loc.T("当前功能「{0}」不在这个分类里；重新选一个才会替换它").Length / 2,
            noticeText);
        Check("提示文案：目录里没有的动作退回 Id（不显示空白）",
            UI.Views.MacrosView.StepNoticeText("不存在的动作").Contains("不存在的动作"),
            UI.Views.MacrosView.StepNoticeText("不存在的动作"));

        // ---- 功能下拉的组成（纯筛选：分类 ∩ 命中词） ----
        var all = UI.Views.MacrosView.ActionItemsFor(sample, ActionCatalog.AllCategories, "");
        var visibleIds = sample.Where(a => !a.Hidden).Select(a => a.Id).ToList();
        Check("宏动作面板：全部分类 + 空关键词 = 全部可见动作",
            all.Count == visibleIds.Count && all.All(i => visibleIds.Contains(i.Tag as string ?? "")),
            $"{all.Count} 项");
        Check("宏动作面板：功能下拉不含隐藏动作",
            all.All(i => i.Tag as string != "smartOpen" && i.Tag as string != "openUrl"));

        var scoped = UI.Views.MacrosView.ActionItemsFor(sample, "窗口功能", "");
        Check("宏动作面板：选了分类就只剩这一类",
            scoped.Count == 2 && scoped.All(i => (i.Tag as string ?? "").StartsWith("win", StringComparison.Ordinal)),
            string.Join(",", scoped.Select(i => i.Tag as string)));

        var searched = UI.Views.MacrosView.ActionItemsFor(sample, "窗口功能", "贴左");
        Check("宏动作面板：分类 ∩ 关键词",
            searched.Count == 1 && (searched[0].Tag as string) == "winSnapLeft",
            string.Join(",", searched.Select(i => i.Tag as string)));

        var nowhere = UI.Views.MacrosView.ActionItemsFor(sample, "窗口功能", "不存在的词");
        Check("宏动作面板：关键词一个都不命中时列表为空（不是退回全部）", nowhere.Count == 0);

        /* ★ 本版真正的回归钉子：给定某一分类、关键词为空时，列表里**每一项**的
         * Category 都必须等于传入的那个分类 —— 也就是"列表 = 当前分类 ∩ 命中词"。
         *
         * 以前 `mustInclude` 会往列表里插一条**别的分类**的动作：选「文本编辑」，
         * 「贴左半屏」照样躺在列表第 0 位并且被选中（用户报的 bug）。
         * 更糟的是它每次重建都复发 —— RefreshSteps 换 ItemsSource → 清选中 →
         * OnStepSelected → 再设 SelectedIndex → BindStepEditor，所以
         * 改一个参数字、上移下移、插入删除、录完键刷新都会把旧动作塞回来。
         * 现在注入整条拆掉了，谁再往结果里塞东西，这条断言立刻红。 */
        foreach (string cat in new[] { "基础", "窗口功能", "文本编辑" })
        {
            var catRows = UI.Views.MacrosView.ActionItemsFor(sample, cat, "");
            var cats = catRows
                .Select(i => sample.FirstOrDefault(a => a.Id == (i.Tag as string ?? ""))?.Category ?? "<不在样例里>")
                .Distinct(StringComparer.Ordinal)
                .ToList();
            Check($"回归钉子：分类「{cat}」的列表里没有别的分类的动作",
                catRows.Count > 0 && cats.Count == 1 && cats[0] == cat,
                $"{catRows.Count} 项 / 分类={string.Join("|", cats)}");
        }

        /* 老配置里的动作不在当前分类：注入拆掉之后，正确做法是**把分类挪到它那一类**
         * （<see cref="UI.Views.MacrosView.CategoryTargetFor"/>），挪过去之后它天然就在列表里。
         *
         * 但**隐藏动作**是个例外：<see cref="ActionCatalog.Matches(ActionInfo, string?, string?)"/>
         * 第一行就把 <c>Hidden</c> 排掉了，所以它在任何分类下都不出现 ——
         * 挪分类救不了它，只能走"提示条说话、配置一个字节不动"那条路。
         * 这条断言把该例外写实，免得以后有人以为挪分类能救全部老配置。 */
        Check("宏动作面板：隐藏动作在任何分类下都不出现（Matches 排 Hidden）→ 老配置的隐藏动作走提示条",
            UI.Views.MacrosView.ActionItemsFor(sample, "智能直达", "").Count == 0);

        Check("宏动作面板：别的分类下也不会被塞回来（注入已拆）",
            UI.Views.MacrosView.ActionItemsFor(sample, "窗口功能", "")
                .All(i => (i.Tag as string) != "smartOpen"));

        /* 可见动作挪分类就够：它所属的那一类里一定有它。 */
        Check("宏动作面板：可见动作在**它自己那一类**下一定在（挪分类就能显示）",
            UI.Views.MacrosView.ActionItemsFor(sample, "窗口功能", "")
                .Any(i => (i.Tag as string) == "winSnapLeft"));

        Check("宏动作面板：当前动作本来就在这一类里 → 不重复出现",
            UI.Views.MacrosView.ActionItemsFor(sample, "窗口功能", "")
                .Count(i => (i.Tag as string) == "winPin") == 1);

        Check("宏动作面板：关键词不命中时不会被塞回列表",
            UI.Views.MacrosView.ActionItemsFor(sample, "窗口功能", "贴左")
                .All(i => (i.Tag as string) != "winPin"));

        // ---- 筛选跟步骤走：该把分类切到哪一类（四情形） ----
        /* EnsureActionVisible 要 _host + 真控件，测不了；判定逻辑全在
         * CategoryTargetFor 里，所以这里逐条验那四种情形。
         * 返回 null 的语义是"一个字不动"，非 null 才是"切到这一类"。 */
        Check("分类对齐：id 为空（新建步骤还没选功能）→ 不动",
            UI.Views.MacrosView.CategoryTargetFor(null, "窗口功能", "文本编辑") == null);
        Check("分类对齐：id 是空白 → 不动",
            UI.Views.MacrosView.CategoryTargetFor("  ", "窗口功能", "文本编辑") == null);

        Check("分类对齐：动作已从目录里消失（查不到分类）→ 不动，交给提示条说话",
            UI.Views.MacrosView.CategoryTargetFor("winSomeGone", null, "文本编辑") == null);

        Check("分类对齐：当前是「全部分类」（空串）→ 不动（它本来就包含一切）",
            UI.Views.MacrosView.CategoryTargetFor("winSnapLeft", "窗口功能", "") == null);
        Check("分类对齐：当前是「全部分类」（null）→ 不动",
            UI.Views.MacrosView.CategoryTargetFor("winSnapLeft", "窗口功能", null) == null);

        Check("分类对齐：动作已经在当前分类里 → 不动",
            UI.Views.MacrosView.CategoryTargetFor("winPin", "窗口功能", "窗口功能") == null);

        CheckEqual("分类对齐：动作不在当前分类 → 切到动作所属的那一类（这就是修 bug 的那一条）",
            UI.Views.MacrosView.CategoryTargetFor("winSnapLeft", "窗口功能", "文本编辑"), "窗口功能");

        Check("分类对齐：分类比较大小写不敏感（切换语言/手写配置不会抖）",
            UI.Views.MacrosView.CategoryTargetFor("winPin", "Window", "window") == null);
    }
}
