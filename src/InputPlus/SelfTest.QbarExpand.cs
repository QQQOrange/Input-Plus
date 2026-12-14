using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Windows.Input;
using System.Windows.Threading;
using InputPlus.Core;
using InputPlus.Core.Qbar.Search;
using InputPlus.UI.Controls;
using InputPlus.UI.Windows;

namespace InputPlus;

public static partial class SelfTest
{
    /// <summary>
    /// 展开窗口的表头排序。
    ///
    /// 这段逻辑只活在窗口的代码后置里，界面上靠"点一下表头"验证，回归时看不出来；
    /// 而且最典型的错法很隐蔽 —— 拿显示字符串排序（"10 MB" 排在 "9 KB" 前面、
    /// "2026-1-9" 排在 "2026-07-08" 后面），肉眼扫一遍根本发现不了。
    /// 所以喂假数据直接把两个坑钉死。
    /// </summary>
    private static void TestQbarExpandSort()
    {
        static QbarExpandWindow.Row R(string name, string folder, long size, int day, int rank)
            => new()
            {
                Name = name,
                Folder = folder,
                SizeBytes = size,
                DayValue = day,
                Rank = rank,
            };

        // rank 0 是"最大的"，但名字排最后 —— 每个用例都要能区分"按值排"和"没排"。
        var rows = new List<QbarExpandWindow.Row>
        {
            R("a.txt", @"C:\small", 9 * 1024, 100, 0),
            R("b.txt", @"C:\big", 10L * 1024 * 1024, 300, 1),
            R("c.txt", @"C:\mid", 512 * 1024, 200, 2),
        };

        QbarExpandWindow.SortRows(rows, "size", true);
        Check("展开窗口排序：大小降序按字节值而不是显示字符串",
            string.Join(",", rows.Select(r => r.Name)) == "b.txt,c.txt,a.txt",
            string.Join(",", rows.Select(r => r.Name)));

        QbarExpandWindow.SortRows(rows, "size", false);
        Check("展开窗口排序：大小升序",
            string.Join(",", rows.Select(r => r.Name)) == "a.txt,c.txt,b.txt",
            string.Join(",", rows.Select(r => r.Name)));

        QbarExpandWindow.SortRows(rows, "date", true);
        Check("展开窗口排序：日期降序按天序号而不是格式化文本",
            string.Join(",", rows.Select(r => r.Name)) == "b.txt,c.txt,a.txt",
            string.Join(",", rows.Select(r => r.Name)));

        QbarExpandWindow.SortRows(rows, "name", false);
        Check("展开窗口排序：名称升序",
            string.Join(",", rows.Select(r => r.Name)) == "a.txt,b.txt,c.txt",
            string.Join(",", rows.Select(r => r.Name)));

        // 同值不许乱序：用户按日期排完再筛选，同一天的几条应该保持原来的相关度序。
        var ties = new List<QbarExpandWindow.Row>
        {
            R("z.txt", @"C:\x", 1, 500, 0),
            R("y.txt", @"C:\x", 1, 500, 1),
            R("x.txt", @"C:\x", 1, 500, 2),
        };
        QbarExpandWindow.SortRows(ties, "date", true);
        Check("展开窗口排序：同值时保持原相关度序",
            string.Join(",", ties.Select(r => r.Name)) == "z.txt,y.txt,x.txt",
            string.Join(",", ties.Select(r => r.Name)));

        // 回到 rank：不能把 _all 的顺序搞乱，否则"清除排序"之后列表就变了。
        var back = new List<QbarExpandWindow.Row>
        {
            R("second.txt", @"C:\x", 3, 10, 1),
            R("first.txt", @"C:\x", 2, 20, 0),
        };
        QbarExpandWindow.SortRows(back, "rank", false);
        Check("展开窗口排序：rank 不做任何改动",
            back[0].Name == "second.txt" && back[1].Name == "first.txt",
            string.Join(",", back.Select(r => r.Name)));

        // 目录的大小是 -1（表示"不适用"），升序时不许因此跑到最前面冒充最小的文件。
        var dirs = new List<QbarExpandWindow.Row>
        {
            R("folder", @"C:\x", -1, 100, 0),
            R("file.txt", @"C:\x", 2048, 100, 1),
        };
        QbarExpandWindow.SortRows(dirs, "size", true);
        Check("展开窗口排序：目录按 -1 排在小文件之后（降序）",
            dirs[0].Name == "file.txt",
            string.Join(",", dirs.Select(r => r.Name)));
    }

    /// <summary>
    /// 高亮切段。窗口里"为什么这一条命中"全靠它 —— 段切错的表现是：
    /// 要么整行都没加亮（区间越界被全裁），要么文件名里冒出一截重复文字。
    /// </summary>
    private static void TestQbarTitleSegments()
    {
        static string Render(IReadOnlyList<QbarTitleSegment> segments)
            => string.Join("|", segments.Select(s => (s.Match ? "*" : "") + s.Text));

        IReadOnlyList<QbarTitleSegment> plain = QbarTitleHighlight.Segments("Report.dll", null);
        Check("高亮切段：没有区间时整段普通",
            Render(plain) == "Report.dll", Render(plain));

        var marks = new List<QbarHighlight> { new(0, 6) };
        Check("高亮切段：前缀命中切成 命中+其余",
            Render(QbarTitleHighlight.Segments("Report.dll", marks)) == "*Report|.dll",
            Render(QbarTitleHighlight.Segments("Report.dll", marks)));

        var middle = new List<QbarHighlight> { new(3, 2) };
        Check("高亮切段：中段命中前后都保留",
            Render(QbarTitleHighlight.Segments("abcdef", middle)) == "abc|*de|f",
            Render(QbarTitleHighlight.Segments("abcdef", middle)));

        // 越界与零长度：宁可少加亮，也不能抛异常或把名字拼坏。
        var broken = new List<QbarHighlight> { new(5, 100), new(-3, 2), new(2, 0) };
        Check("高亮切段：越界/负数/零长区间被裁掉且不抛异常",
            Render(QbarTitleHighlight.Segments("abc", broken)) == "abc",
            Render(QbarTitleHighlight.Segments("abc", broken)));

        var overlap = new List<QbarHighlight> { new(1, 3), new(2, 2) };
        Check("高亮切段：重叠区间不重复出字",
            Render(QbarTitleHighlight.Segments("abcdef", overlap)) == "a|*bcd|ef",
            Render(QbarTitleHighlight.Segments("abcdef", overlap)));
    }

    /// <summary>
    /// 展开窗口的搜索行（v1.9.33，TD-02 的最后一半）。
    ///
    /// 这一组断言盯的是**两件事**，它们同源：
    ///
    /// ① 外观：那一行必须是统一的 <see cref="SearchField"/>（放大镜 / 清空叉都在框里面），
    ///    且是 `Density=Compact` 那一档。当初把它留在 E-2 豁免名单里的理由是
    ///    "套 SearchField 会把这一行压扁" —— 那是**看错了**：Compact 的定义就是
    ///    40 高 / 15 字号（`SearchField.xaml.cs` 的 CompactShellMinHeight / CompactFontSize），
    ///    与本窗原来手写的完全一致。所以下面直接钉死 40 / 15，谁把密度改回 Normal
    ///    （34 / 13.5）这条会立刻红。
    ///
    /// ② 行为：从 Qbar 展开时输入框是**带着过滤串**的（`QbarWindow.OnExpandClick`
    ///    把 `Input.Text` 传进来）。以前构造里写 `QueryBox.Text = query` 会触发
    ///    `TextChanged` → 起 160ms 防抖，紧接着 `Loaded` 又立刻 `RunQuery()`：
    ///    开窗瞬间跑一次全盘搜索（seq=1），160ms 后再跑一次一模一样的（seq=2），
    ///    第一次的结果被 `seq == _seq` 丢掉 —— 白烧一次最贵的路径，用户感知是
    ///    "磁盘响一下 / 首屏结果晚一拍"。改用 `SearchText` 之后有 `_syncing` 卫兵，
    ///    SearchChanged 根本不会发，那个双查询自动消失。**第 4 条就是钉这个的。**
    /// </summary>
    private static void TestQbarExpandQueryField()
    {
        Section("展开窗口：统一搜索框 + 开窗不许跑两遍全盘搜索");

        const BindingFlags F = BindingFlags.Instance | BindingFlags.NonPublic;
        var type = typeof(QbarExpandWindow);

        var field = type.GetField("QueryField", F);
        Check("展开窗：QueryField 是统一的 SearchField",
            field?.FieldType == typeof(SearchField), field?.FieldType.Name ?? "(没有这个字段)");

        var legacy = type.GetField("QueryBox", F);
        Check("展开窗：手拼的 QueryBox 已经删干净", legacy == null, legacy?.FieldType.Name);

        /* 窗口层还留着 PreviewKeyDown（XAML 根元素上那一条）：Esc 清筛选/关窗、
         * Enter 打开选中项、F5 重查、Ctrl+C 复制路径都在那里；SearchField 自己也吃
         * Esc（框里有字时清字），两者是**分工**不是重复 —— PreviewKeyDown 是隧道阶段，
         * 先于框内 KeyDown 跑，所以框里有字时窗口层那一下照样先执行。
         * 这条钉住"窗口层处理器还在"，防将来语义静默漂移。 */
        var keyDown = type.GetMethod("OnWindowKeyDown", F);
        ParameterInfo[]? parameters = keyDown?.GetParameters();
        Check("展开窗：Esc/Enter 仍由窗口层 PreviewKeyDown 接管",
            parameters is { Length: 2 }
            && parameters[0].ParameterType == typeof(object)
            && parameters[1].ParameterType == typeof(KeyEventArgs),
            keyDown == null ? "(没有 OnWindowKeyDown)" : DescribeParameters(parameters));

        if (field?.FieldType != typeof(SearchField)) return;   // 上面已报红，下面量不出来

        /* 唯一构造签名要 AppHost，自检里没有现成 host —— 传 null 且**不 Show**。
         * 构造体只把 host 存进字段（真正用它的是 RunQuery），所以这一步本身就是
         * 一条接线守卫：谁哪天在构造里读了 _host，这条会立刻炸出来（而不是等到运行期）。 */
        QbarExpandWindow window;
        try
        {
            window = new QbarExpandWindow(null!, "abc");
        }
        catch (Exception ex)
        {
            Check("展开窗：host 传 null 也能构造（不 Show）", false, ex.Message);
            return;
        }

        try
        {
            var search = field.GetValue(window) as SearchField;
            var shell = search?.Shell;

            CheckEqual("展开窗：搜索行是密集档（Compact，不是页面档）",
                search?.Density ?? SearchFieldDensity.Normal, SearchFieldDensity.Compact);

            CheckEqual("展开窗：外框高 40（不是被压扁的 34）",
                shell?.MinHeight ?? -1d, 40d);

            CheckEqual("展开窗：字号 15（与 Qbar 那一行同源）",
                search is null ? -1d : search.InputBox.FontSize, 15d);

            /* ★ 没修就会红的那一条：种子词走 SearchText ⇒ 不发 SearchChanged ⇒ 防抖不启动。
             * 反例（很容易写回来）：`QueryField.InputBox.Text = query` —— SearchText 也会变成
             * "abc"，但走的是 TextBox 的 TextChanged 那条路，防抖照样被启动，这条就红。 */
            CheckEqual("展开窗：种子词写进 SearchText（不是直接写里面的 TextBox）",
                search?.SearchText ?? "(没有 QueryField)", "abc");

            var debounce = type.GetField("_debounce", F)?.GetValue(window) as DispatcherTimer;
            Check("展开窗：预填种子词不启防抖（开窗不许跑两遍全盘搜索）",
                debounce != null && !debounce.IsEnabled,
                debounce == null ? "(没有 _debounce 字段)" : $"IsEnabled={debounce.IsEnabled}");
        }
        finally
        {
            /* 不 Show 的窗口也要显式关掉：WindowChrome.AttachTo 往
             * ThemeManager.ThemeChanged 挂了一个订阅，只有 Closed 里才退订。 */
            try { window.Close(); }
            catch (Exception ex) { CoreLog.Swallow(ex, "自检收尾：关掉展开窗"); }
        }
    }

    /// <summary>把反射拿到的参数表写成一句话（断言失败时看得懂差在哪）。</summary>
    private static string DescribeParameters(ParameterInfo[]? parameters)
    {
        if (parameters == null) return "(没有参数表)";
        return string.Join(", ", parameters.Select(p => p.ParameterType.Name));
    }
}
