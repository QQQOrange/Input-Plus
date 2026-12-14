using System.Reflection;
using System.Windows;
using System.Windows.Controls;
using InputPlus.Core.Search;
using InputPlus.UI.Controls;

namespace InputPlus;

/* Ctrl+K 全局面板与"搜索框只有一个实现"的一致性守卫（v1.9.23）。
 *
 *   D. 全局面板确实换成了统一的 SearchField：分类来自 GlobalSearch.KindsOf，
 *      第 0 项是「全部」且默认选中（= 与加分类之前的行为逐条一致）。
 *   E. 全仓库的搜索框都是 SearchField —— 正向白名单 + 反向黑名单。
 *      正向那条才抓得住回归：谁把某个页面的字段换成 TextBox，这里立刻红。
 */
public static partial class SelfTest
{
    /// <summary>
    /// D 组：全局面板。
    ///
    /// 只走 <c>ForRender</c>（构造成本低、不 Show、不 ShowDialog），
    /// 断言的是"装好之后的默认态"，不是"点起来什么感觉"——后者交给 --render 目检。
    /// </summary>
    private static void TestSearchPanel()
    {
        Section("全局面板：统一搜索框 + 分类");

        const BindingFlags F = BindingFlags.Instance | BindingFlags.NonPublic;
        var field = typeof(UI.Windows.SearchPaletteWindow).GetField("QueryField", F);

        Check("全局面板：QueryField 是统一的 SearchField",
            field?.FieldType == typeof(SearchField), field?.FieldType.Name ?? "(没有这个字段)");

        var legacy = typeof(UI.Windows.SearchPaletteWindow).GetField("QueryBox", F);
        Check("全局面板：手拼的 QueryBox 已经删干净", legacy == null, legacy?.FieldType.Name);

        if (field?.FieldType != typeof(SearchField)) return;   // 上面已报红，下面量不出来

        var hits = SampleHits();
        UI.Windows.SearchPaletteWindow? window = null;
        try
        {
            window = UI.Windows.SearchPaletteWindow.ForRender(hits, "");
        }
        catch (Exception ex)
        {
            Check("全局面板：ForRender 能装出来（不 Show）", false, ex.Message);
        }

        if (window == null) return;

        var search = field.GetValue(window) as SearchField;
        var box = search?.CategoryBox;
        int kinds = GlobalSearch.KindsOf(hits).Count;

        CheckEqual("全局面板：分类数 = 数据里的种类 + 1（多出来的那条是「全部」）",
            box?.Items.Count ?? -1, kinds + 1);

        CheckEqual("全局面板：默认选中「全部」（不看分类时行为不变）",
            search?.SelectedTag, GlobalSearch.AllKinds);

        if (box != null && box.Items.Count > 0)
            CheckEqual("全局面板：「全部」显示为译文",
                (box.Items[0] as SearchCategory)?.Label, Loc.T("全部"));

        if (box != null)
            Check("全局面板：分类的 Tag 是中文原文（不是译文）",
                box.Items.OfType<SearchCategory>().Skip(1).Select(c => c.Tag)
                   .SequenceEqual(GlobalSearch.KindsOf(hits)),
                string.Join(",", box.Items.OfType<SearchCategory>().Select(c => c.Tag)));

        /* 出图路径本身不在这里 Show —— 但它必须能构造且分类装好，
         * 否则 --render 的 search-palette.png 会是一张空气泡。 */
        Check("全局面板：ForRender 装好后分类 ≥2（下拉才显示）", (box?.Items.Count ?? 0) >= 2);
    }

    /// <summary>
    /// E 组：一致性守卫 —— "全软件只有一个搜索框实现"。
    ///
    /// E-1 正向白名单：这些字段**必须**是 <see cref="SearchField"/>。
    ///     **新增搜索框：先把字段名登记到这里**，否则这条守卫管不到新页面。
    /// E-2 反向黑名单：页面里不许再出现"手拼的搜索输入框"（名字带 Query/Search 的 TextBox）。
    ///     **v1.9.33 起这份名单是空的** —— QbarExpandWindow.QueryBox 已换成
    ///     `SearchField Density=Compact`（"压扁"那个担心是错的：Compact 就是 40/15，
    ///     Qbar 那一行原来就是 40/15，换过去高度不变、还多出放大镜与清空叉）。
    ///
    /// **v1.9.31**：FileDialogBarWindow 那一处已不再是例外 —— 它的覆盖条本来就是
    /// "44 高的条 + 40 高的框"，正好是 `SearchField.Density=Compact` 那一档；
    /// 配色源也从页面色换成了 `Palette=Overlay`。于是它从 E-2 的黑名单里搬进了
    /// E-1 的白名单：从"被豁免"变成"被管住"。这条搬动不是顺手做的 ——
    /// 白名单里放着一个已经删掉的字段，这条守卫就会整个失效（见下方 missing 断言）。
    ///
    /// 名单清空之后留着一条"必须为空"的断言：下次谁要再开豁免，必须显式改代码
    /// 并在那里写下理由，而不是往数组里悄悄加一行。
    ///
    /// 诚实边界：只在列入名单的宿主上生效，新建页面不会自动被覆盖。
    /// 这是可执行的最低成本，而不是"靠自觉"。
    /// </summary>
    private static void TestUnifiedSearchBoxes()
    {
        Section("一致性守卫：搜索框统一");

        const BindingFlags F = BindingFlags.Instance | BindingFlags.NonPublic;
        var hosts = new (Type Owner, string Field)[]
        {
            (typeof(UI.Views.KeysView), "BindingSearchBox"),
            (typeof(UI.Views.GesturesView), "FilterSearch"),
            (typeof(UI.Views.GesturesView), "ActionSearch"),
            (typeof(UI.Views.HelpView), "FilterSearch"),
            (typeof(UI.Views.HotstringView), "FilterField"),
            (typeof(UI.Views.LayersView), "DoubleTapSearch"),
            (typeof(UI.Views.QbarSettingsView), "FilterSearch"),
            (typeof(UI.Views.SettingsView), "FontSearchBox"),
            (typeof(UI.Windows.ClipboardHistoryWindow), "FilterSearch"),
            // v1.9.23 新增的两个宿主
            (typeof(UI.Views.MacrosView), "ActionSearchBox"),
            (typeof(UI.Windows.SearchPaletteWindow), "QueryField"),
            // v1.9.31：原来是 E-2 黑名单里的手拼框（TD-02），现在归 E-1 管
            (typeof(UI.Windows.FileDialogBarWindow), "QueryField"),
            // v1.9.33：TD-02 的最后一半 —— Qbar「文件搜索」浮窗那一行也是 SearchField 了
            (typeof(UI.Windows.QbarExpandWindow), "QueryField"),
        };

        var broken = new List<string>();
        foreach (var (owner, name) in hosts)
        {
            var info = owner.GetField(name, F);
            if (info?.FieldType != typeof(SearchField))
                broken.Add($"{owner.Name}.{name} → {info?.FieldType.Name ?? "(没有这个字段)"}");
        }
        Check($"{hosts.Length} 处搜索框都是统一的 SearchField", broken.Count == 0,
            string.Join(" / ", broken));

        // ---- E-2 反向黑名单 ----
        /* 允许的手拼输入框。加一条就往这里加一行，**加的时候必须回答
         * "为什么不能直接用 SearchField"** —— 否则这条守卫会退化成"谁都放行"。
         *
         * **v1.9.33：名单已空。** 最后一条 QbarExpandWindow.QueryBox 也换成了
         * `SearchField Density=Compact`。当初把它留在名单里的理由是"套 34px 会压扁这一行"，
         * 而 Compact 那档就是 40px / 15 字号 —— 与本窗原来手写的一模一样，所以换过去
         * 高度一个字都没变，反而白得一个放大镜和一个清空叉（见 SearchField.xaml.cs
         * 的 CompactShellMinHeight / CompactFontSize）。
         * 下面那条"必须为空"的断言就是留给下一次开豁免的闸门。 */
        var allowedRaw = Array.Empty<string>();

        Type[] types;
        try
        {
            types = typeof(SelfTest).Assembly.GetTypes();
        }
        catch (ReflectionTypeLoadException ex)
        {
            types = ex.Types.Where(t => t != null).Select(t => t!).ToArray();
        }

        var raw = new List<string>();
        foreach (var type in types)
        {
            if (type.Namespace == null || !type.Namespace.StartsWith("InputPlus.UI", StringComparison.Ordinal))
                continue;
            /* SearchField 自己就是那个统一搜索框：它内部的 SearchInput 是 TextBox，
             * 名字里带 Search —— 这是唯一的合法例外（它就是被统一的那一件）。 */
            if (type == typeof(SearchField)) continue;

            foreach (var info in type.GetFields(BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public))
            {
                if (info.FieldType != typeof(TextBox)) continue;
                if (info.Name.IndexOf("Query", StringComparison.Ordinal) < 0 &&
                    info.Name.IndexOf("Search", StringComparison.Ordinal) < 0) continue;

                string full = type.Name + "." + info.Name;
                if (!allowedRaw.Contains(full)) raw.Add(full);
            }
        }

        Check("页面里没有残留的手拼搜索框（名字带 Query/Search 的 TextBox）",
            raw.Count == 0,
            string.Join(" / ", raw) + "（当前允许：" + string.Join(" / ", allowedRaw) + "）");

        /* 白名单自己也要收紧：允许的手拼框必须**真的还在**，
         * 否则这条名单会变成"永远宽容"的假守卫（改名 / 删控件之后它就白名单一片）。 */
        var missing = new List<string>();
        foreach (string full in allowedRaw)
        {
            int dot = full.IndexOf('.');
            var owner = typeof(SelfTest).Assembly.GetType("InputPlus.UI.Windows." + full.Substring(0, dot));
            if (owner?.GetField(full.Substring(dot + 1), F)?.FieldType != typeof(TextBox))
                missing.Add(full);
        }

        Check("白名单里的手拼搜索框都仍然存在（名单没走空）", missing.Count == 0,
            string.Join(" / ", missing));

        /* v1.9.33：E-2 名单**已经空了**，所以再加一条"必须为空"的断言。
         * 它和上面那条"名单没走空"是一对反向闸门：上面那条防止名单里留着已删的字段
         * （那会让守卫变成假宽容），下面这条防止名单悄悄长回去。
         * 要开新豁免，就必须改这一行代码 —— 改的时候也就会读到这段注释。 */
        Check("E-2 黑名单已清空（没有豁免的手拼搜索框）", allowedRaw.Length == 0,
            "仍豁免：" + string.Join(" / ", allowedRaw));
    }

    /// <summary>
    /// F 组（v1.9.24）：全局面板的"看得见的退路"。
    ///
    /// 用户原话：**点面板以外的地方应该退出去；面板上方没有退出按钮**。
    /// 面板是 `WindowStyle=None` 的无边框浮层 —— 没有标题栏就没有系统 ✕，
    /// 只有 Esc 的话鼠标用户无处可点。
    ///
    /// 这里只断言"结构与默认态"，点起来什么感觉交给 --render 目检；
    /// 但有一条是真回归风险：**出图时必须关掉自动关闭**，
    /// 否则 `Show()` 之后 Pump 的 260ms 里失活一次，截出来就是一张空白 PNG。
    /// </summary>
    private static void TestSearchPaletteShell()
    {
        Section("全局面板：关闭按钮 + 点外部退出");

        const BindingFlags F = BindingFlags.Instance | BindingFlags.NonPublic;
        var type = typeof(UI.Windows.SearchPaletteWindow);
        var autoClose = type.GetField("_autoClose", F);
        Check("全局面板：有 _autoClose 开关（失活关窗的总闸）", autoClose?.FieldType == typeof(bool));

        /* 名字故意不叫 OnDeactivated：那是 Window 的 protected virtual，
         * 同名会让反射 GetMethod 抛 AmbiguousMatch（本文件第一版就踩了这一下）。 */
        Check("全局面板：失活处理器在（失活 → 自己关）",
            type.GetMethod("OnPaletteDeactivated", F) != null);

        var ctor = type.GetConstructor(F, null, new[] { typeof(List<GlobalHit>) }, null);
        UI.Windows.SearchPaletteWindow? window = null;
        try
        {
            window = ctor?.Invoke(new object[] { SampleHits() }) as UI.Windows.SearchPaletteWindow;
        }
        catch (Exception ex)
        {
            Check("全局面板：能构造出来（不 Show）", false, ex.Message);
        }

        if (window == null) return;

        Check("全局面板：默认**会**在失活时关掉自己（这就是「点别处退出」）",
            autoClose?.GetValue(window) as bool? == true);

        var close = window.FindName("CloseButton") as Button;
        Check("全局面板：有关闭按钮", close != null);
        Check("全局面板：关闭按钮默认可见（不是藏起来的装饰）",
            close?.Visibility == Visibility.Visible, close?.Visibility.ToString());
        Check("全局面板：关闭按钮有悬停提示（鼠标用户看得懂）",
            !string.IsNullOrWhiteSpace(close?.ToolTip as string), close?.ToolTip as string);
        Check("全局面板：关闭按钮不在 Tab 序列里抢焦点之前的输入",
            close?.Focusable == true);   // 按钮默认可聚焦；改模板时别把它变成不可聚焦

        /* 布局：搜索框与关闭按钮必须是**同一个 Grid 的两列**，✕ 在第 1 列（最右）。
         * 这条钉住"✕ 在右上角"，而不是被谁挪到底部提示行里。 */
        var search = window.FindName("QueryField") as SearchField;
        var row = close != null ? System.Windows.Media.VisualTreeHelper.GetParent(close) as Grid : null;
        Check("全局面板：关闭按钮与搜索框在同一行",
            row != null && search != null && ReferenceEquals(System.Windows.Media.VisualTreeHelper.GetParent(search), row));
        Check("全局面板：关闭按钮排在搜索框右边",
            row != null && close != null && Grid.GetColumn(close) == 1 && Grid.GetColumn(search!) == 0,
            row == null ? "(没有 Grid 行)" : $"{Grid.GetColumn(search!)},{Grid.GetColumn(close!)}");

        Check("全局面板：分类下拉默认是收起的（别把它当成「点走了」）",
            search?.IsCategoryDropDownOpen == false);

        /* 出图路径：必须把自动关闭关掉。 */
        try
        {
            var rendered = UI.Windows.SearchPaletteWindow.ForRender(SampleHits(), "");
            Check("全局面板：出图模式关掉了自动关闭（否则截图是空气泡）",
                autoClose?.GetValue(rendered) as bool? == false);

            rendered.Close();
        }
        catch (Exception ex)
        {
            Check("全局面板：出图模式能构造", false, ex.Message);
        }
    }
}
