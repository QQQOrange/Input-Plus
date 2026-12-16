using System;
using System.Collections.Generic;
using System.Linq;
using System.Windows;
using System.Windows.Controls.Primitives;
using InputPlus.Core.Gestures;
using InputPlus.Core.Scripting;

namespace InputPlus;

/// <summary>
/// 自检：手势菜单的两块（v1.9.38）。
///
/// ① 从 WGestures 2 导入 <c>MenuCommand</c> —— 以前 `TranslateCommand` 里没有 `Menu`
///    分支，落到 `default` 返回空动作，那条手势被静默丢掉（列表里看不见、也没人解释）。
/// ② 菜单的「列数」`Columns`（1..8）与网格排布 —— 参考实现里是 `<UniformGrid>`。
///
/// 这一组全部是**纯对象 + 窗口结构**断言：不去点鼠标、不真的弹到屏幕上执行动作，
/// 那两样在 CI 机器上不存在。窗口只用来读"排布到底换没换"这一件事（`ItemsPanel`）。
/// 像素级的观感这里一条都不验 —— 那只能靠人眼，报告里会写清楚。
/// </summary>
public static partial class SelfTest
{
    /// <summary>
    /// ① WG2 的 `MenuCommand`：菜单要**真的建进配置**，手势的动作要指回它。
    ///
    /// 夹具照 WG2 默认配置里的真实形态写（`full/Resources/gestures.json` 的
    /// `General.Intents[3]`：`Columns: 2` + 几个脚本按钮），另外补了三样这一版必须
    /// 咬住的边角：嵌套的 `Menu`、翻不出来的 `Script`、以及 `Columns` 越界/缺省。
    /// </summary>
    private static void TestWgImportMenu()
    {
        Section("WG 菜单导入：MenuCommand → 手势菜单 + menu:<id>");

        const string json = """
        {
          "General": { "Intents": [
            { "Name": "菜单手势",
              "Gesture": [ { "$type": "KeyDown", "Key": "MOUSE:1" },
                           { "$type": "Stroke", "P": [0, 0, 120, 0] } ],
              "Command": { "$type": "Menu", "Columns": 2, "Commands": [
                { "Name": "设置", "Command": { "$type": "Script", "Code": "function wgAction() WG.ShowSettings() end" } },
                { "Name": "打印", "Command": { "$type": "SendKeys", "Keys": "^p" } },
                { "Name": "网址", "Command": { "$type": "WebSearch", "Engine": "https://example.com" } },
                { "Name": "子菜单", "Command": { "$type": "Menu", "Columns": 1, "Commands": [
                    { "Name": "里面", "Command": { "$type": "SendKeys", "Keys": "^q" } } ] } },
                { "Name": "跑不通", "Command": { "$type": "Script", "Code": "return 1" } }
              ] } },
            { "Name": "列数越界",
              "Gesture": [ { "$type": "KeyDown", "Key": "MOUSE:2" },
                           { "$type": "Stroke", "P": [0, 0, 0, 120] } ],
              "Command": { "$type": "Menu", "Columns": 12, "Commands": [
                { "Name": "唯一一项", "Command": { "$type": "SendKeys", "Keys": "^a" } } ] } },
            { "Name": "列数缺省",
              "Gesture": [ { "$type": "KeyDown", "Key": "MOUSE:3" },
                           { "$type": "Stroke", "P": [0, 0, 0, -120] } ],
              "Command": { "$type": "Menu", "Commands": [
                { "Name": "唯一一项", "Command": { "$type": "SendKeys", "Keys": "^b" } } ] } },
            { "Name": "全翻不出来",
              "Gesture": [ { "$type": "KeyDown", "Key": "MOUSE:4" },
                           { "$type": "Stroke", "P": [0, 0, 60, 60] } ],
              "Command": { "$type": "Menu", "Commands": [
                { "Name": "脚本", "Command": { "$type": "Script", "Code": "return 1" } } ] } }
          ] }
        }
        """;

        string path = System.IO.Path.Combine(
            System.IO.Path.GetTempPath(), "wg-menu-" + Guid.NewGuid().ToString("N") + ".json");
        System.IO.File.WriteAllText(path, json, new System.Text.UTF8Encoding(false));

        try
        {
            var settings = new Core.Settings.AppSettings();
            var (imported, skipped) = GesturePackTranslator.ImportFile(path, settings);

            MouseGesture? Find(string n) => settings.Gestures.Find(g => g.Name == n);

            var g = Find("菜单手势");

            /* ★ 回归守门人：这条断言就是这次 bug 的形状 —— Action 为空 = 静默死条目。
             * 以后谁再加分支把菜单翻译成空串，这里先红。 */
            Check("WG 菜单导入：手势本身进来了（Action 不为空 —— 静默死条目守门人）",
                g != null && !string.IsNullOrEmpty(g.Action),
                g == null ? "手势没导进来" : "Action='" + g.Action + "'");

            Check("WG 菜单导入：Action 是指向菜单的 menu:<id>",
                g?.Action.StartsWith("menu:", StringComparison.Ordinal) == true,
                "Action='" + (g?.Action ?? "null") + "'");

            CheckEqual("WG 菜单导入：菜单真的建进了配置（3 份：菜单手势 / 列数越界 / 列数缺省）",
                settings.GestureMenus.Count, 3);

            var menu = settings.GestureMenus.Count > 0 ? settings.GestureMenus[0] : null;
            Check("WG 菜单导入：菜单名取的是那条手势的名字",
                menu != null && string.Equals(menu.Name, "菜单手势", StringComparison.Ordinal),
                menu?.Name ?? "没有菜单");

            CheckEqual("WG 菜单导入：手势指向的就是这份菜单（menu:<它的 id>）",
                g?.Action ?? "", "menu:" + (menu?.Id ?? "?"));

            /* 5 个源条目 → 3 个能翻（设置/打印/网址）、1 个嵌套跳过、1 个脚本跳过。
             * 数字写死是有意的：它就是"只取第一层 + 明确丢弃"这个决策的刻度。 */
            CheckEqual("WG 菜单导入：条目数与可翻项一致（3 项）", menu?.Items.Count ?? -1, 3);

            CheckEqual("WG 菜单导入：条目名称按源顺序",
                string.Join(",", (menu?.Items ?? new List<GestureMenuItem>()).Select(i => i.Title)),
                "设置,打印,网址");

            CheckEqual("WG 菜单导入：每一项的动作都翻译了（同一个翻译表，不是另造一套）",
                string.Join(",", (menu?.Items ?? new List<GestureMenuItem>()).Select(i => i.Action)),
                "openSettings,customKey,webPage");

            /* SendKeys 从 5.13 起并入 `customKey`（同一个动作、同一种参数），
             * 所以 `^p` 落成 `customKey` + 一段 CustomKeySpec。真的走没走 ConvertKeys，
             * 要把参数按运行期的方式解析出来看键位 —— 直接比字符串会被 `\u002B` 转义坑到。 */
            CheckEqual("WG 菜单导入：子命令按键走的是 ConvertKeys（^p → ctrl+p）",
                menu != null && menu.Items.Count > 1
                    ? Core.Actions.CustomKeySpec.FromArg(menu.Items[1].Arg).Key
                    : "",
                "ctrl+p");

            CheckEqual("WG 菜单导入：网址项的参数就是那个网址",
                menu != null && menu.Items.Count > 2 ? menu.Items[2].Arg : "",
                "https://example.com");

            CheckEqual("WG 菜单导入：列数照源里的 2 带过来", menu?.Columns ?? -1, 2);

            CheckEqual("WG 菜单导入：菜单来源写在小字里（可见反馈）",
                menu?.Hint ?? "", "从 WGestures 2 导入");

            /* 嵌套：明确"没有导入"，而且要真的没有多出第二份菜单、没有多出子项。 */
            Check("WG 菜单导入：嵌套的子菜单没有被展开成第二份菜单",
                settings.GestureMenus.Count == 3,
                string.Join(" / ", settings.GestureMenus.Select(m => m.Name)));

            Check("WG 菜单导入：嵌套项没有被偷偷塞进一级",
                menu != null && menu.Items.All(i => !string.Equals(i.Title, "里面", StringComparison.Ordinal)),
                string.Join(",", (menu?.Items ?? new List<GestureMenuItem>()).Select(i => i.Title)));

            Check("WG 菜单导入：备注里明说嵌套项没导入",
                g?.Note.Contains("1 项是 WGestures 的子菜单，没有导入") == true,
                g?.Note ?? "没有备注");

            Check("WG 菜单导入：备注里明说翻不出来的脚本项没导入",
                g?.Note.Contains("1 项动作这里没有对应物，没有导入") == true,
                g?.Note ?? "没有备注");

            Check("WG 菜单导入：备注里有「已创建手势菜单」这句可见反馈",
                g?.Note.StartsWith("已创建手势菜单「菜单手势」（3 项）", StringComparison.Ordinal) == true,
                g?.Note ?? "没有备注");

            CheckEqual("WG 菜单导入：Columns 越界（12）夹到 8",
                settings.GestureMenus.Count > 1 ? settings.GestureMenus[1].Columns : -1, GestureMenuDef.MaxColumns);

            CheckEqual("WG 菜单导入：Columns 缺省（源里没写）落成 1",
                settings.GestureMenus.Count > 2 ? settings.GestureMenus[2].Columns : -1, 1);

            /* 一项都翻不出来 = 整条不导：不留空菜单，也不留"弹出来什么都没有"的手势。 */
            Check("WG 菜单导入：一项都翻不出来的菜单整条不导（不留空壳）",
                Find("全翻不出来") == null, "手势居然进来了");
            CheckEqual("WG 菜单导入：翻不出来的那一条计进跳过数", skipped, 1);
            CheckEqual("WG 菜单导入：成功导入 3 条（其余是同一份文件里的死条目）", imported, 3);

            /* 幂等：`ReadIntents` 的签名去重在 `Parse` **之后**才生效，所以这里必须靠
             * 菜单自己的内容指纹去重，否则第二次导入会造孤儿菜单。 */
            var again = GesturePackTranslator.ImportFile(path, settings);
            CheckEqual("WG 菜单导入：重复导入不重复建菜单（仍 3 份）", settings.GestureMenus.Count, 3);
            CheckEqual("WG 菜单导入：重复导入手势也不翻倍", settings.Gestures.Count, 3);
            CheckEqual("WG 菜单导入：重复导入一条都不算新导入", again.Imported, 0);
        }
        finally
        {
            try { System.IO.File.Delete(path); } catch { }
        }
    }

    /// <summary>
    /// ② 列数的钳位与"要不要切网格" —— 全部是纯函数，不建窗口。
    ///
    /// `UseGridLayout` 单独抽出来的唯一目的就是这里能断言：
    /// **列数 = 1（含被夹回来的 0/负数）必须仍走原来那一列**，升级后界面一个像素都不变。
    /// </summary>
    private static void TestMenuColumns()
    {
        Section("手势菜单：列数钳位与网格判据");

        CheckEqual("菜单列数：0 夹到 1", GestureMenuDef.ClampColumns(0), 1);
        CheckEqual("菜单列数：负数夹到 1", GestureMenuDef.ClampColumns(-5), 1);
        CheckEqual("菜单列数：9 夹到 8", GestureMenuDef.ClampColumns(9), 8);
        CheckEqual("菜单列数：合法值原样（3）", GestureMenuDef.ClampColumns(3), 3);
        CheckEqual("菜单列数：上限是 8（照 WG2 的 Math.Clamp(columns, 1, 8)）",
            GestureMenuDef.MaxColumns, 8);

        CheckEqual("菜单列数：新建菜单默认 1 列 = 升级前唯一的形态",
            new GestureMenuDef().Columns, 1);

        Check("菜单列数：列数 1 不切网格（老界面一个字节都不动）",
            !GestureMenuDef.UseGridLayout(1));
        Check("菜单列数：列数 0 也不切网格（老配置反序列化后就是这样）",
            !GestureMenuDef.UseGridLayout(0));
        Check("菜单列数：列数 2 才切网格", GestureMenuDef.UseGridLayout(2));
        Check("菜单列数：列数 9（夹到 8）切网格", GestureMenuDef.UseGridLayout(9));

        var legacy = new GestureMenuDef { Columns = 0 };
        legacy.Normalize();
        CheckEqual("菜单列数：读盘处 Normalize 把 0 夹回 1", legacy.Columns, 1);

        var dirty = new GestureMenuDef { Columns = 99 };
        dirty.Normalize();
        CheckEqual("菜单列数：读盘处 Normalize 把 99 夹回 8", dirty.Columns, 8);

        /* 端到端一次：走**真的**读盘那条路（`SettingsStore.Normalize`）。
         * 只断言 `GestureMenuDef.Normalize` 等于没验"读盘处到底调没调它"。 */
        var loaded = new Core.Settings.AppSettings();
        loaded.GestureMenus.Add(new GestureMenuDef { Name = "老的", Columns = 0 });
        loaded.GestureMenus.Add(new GestureMenuDef { Name = "手改坏的", Columns = 99 });
        Core.Settings.SettingsStore.Normalize(loaded);
        CheckEqual("菜单列数：读盘那条路（SettingsStore.Normalize）把 0 夹回 1",
            loaded.GestureMenus[0].Columns, 1);
        CheckEqual("菜单列数：读盘那条路把 99 夹回 8", loaded.GestureMenus[1].Columns, 8);

        Core.Settings.SettingsStore.Normalize(loaded);
        CheckEqual("菜单列数：再读一遍列数不动（Normalize 幂等）", loaded.GestureMenus[0].Columns, 1);

        loaded.GestureMenus = null!;                       // 手改成 "GestureMenus": null 的那种配置
        Core.Settings.SettingsStore.Normalize(loaded);
        Check("菜单列数：「GestureMenus」是 null 也补成空表（不崩）", loaded.GestureMenus != null);

        /* 输入处那一份钳位（窗口的 TextChanged 走的就是这个纯函数）：
         * 打 "0"/"99" 不许把配置写成非法值，打字母/空串当"没输入"，什么都不改。 */
        CheckEqual("菜单列数：输入框打 0 → 1", GestureMenuDef.ParseColumns("0"), 1);
        CheckEqual("菜单列数：输入框打 99 → 8", GestureMenuDef.ParseColumns("99"), 8);
        CheckEqual("菜单列数：输入框打 3 → 3", GestureMenuDef.ParseColumns("3"), 3);
        CheckEqual("菜单列数：输入框前后空白吃掉（\" 3 \" → 3）", GestureMenuDef.ParseColumns(" 3 "), 3);
        CheckEqual("菜单列数：输入框打字母 → 解析不出来（不改配置）", GestureMenuDef.ParseColumns("abc"), null);
        CheckEqual("菜单列数：输入框清空 → 解析不出来（不改配置）", GestureMenuDef.ParseColumns(""), null);
        CheckEqual("菜单列数：输入框是 null → 解析不出来（不改配置）", GestureMenuDef.ParseColumns(null), null);

        var original = new GestureMenuDef { Columns = 99 };
        CheckEqual("菜单列数：Clone 带的是夹过的列数", original.Clone().Columns, 8);

        CheckEqual("菜单布局：3 列 5 项就是 3 列", GestureMenuDef.ColumnsFor(3, 5), 3);
        CheckEqual("菜单布局：3 列 2 项不超过条目数（2 列）", GestureMenuDef.ColumnsFor(3, 2), 2);
        CheckEqual("菜单布局：没有条目时回落 1 列", GestureMenuDef.ColumnsFor(8, 0), 1);
        CheckEqual("菜单布局：ColumnsFor 也会钳位（99 且 20 项 → 8）", GestureMenuDef.ColumnsFor(99, 20), 8);
    }

    /// <summary>
    /// ② 窗口结构：`Columns == 1` 时 ItemsPanel 没被碰过（一字节不变的证据），
    /// `Columns >= 2` 时换上的确实是 `UniformGrid` 且行数交给它自算。
    ///
    /// 这里只读**结构**（面板类型、列数、条目顺序），不验像素。像素只能人眼看。
    /// </summary>
    private static void TestMenuGridLayout()
    {
        Section("手势菜单：网格排布（结构断言）");

        var single = new GestureMenuDef { Name = "一列", Columns = 1 };
        for (int i = 0; i < 5; i++) single.Items.Add(SendKeyItem("一二三四五"[i].ToString(), "^a"));

        var win1 = NewMenuWindowForTest(single);
        try
        {
            CheckEqual("菜单网格：Columns=1 时不换排布（生效列数 0）", win1.GridColumnsApplied, 0);
            /* "一字节不变"的证据：`ItemsPanel` 我们一次都没赋值。
             * 注意它**本来就不一定是 null** —— 主题里的 ListBox 样式会通过 Setter
             * 给一个面板（这里实测拿到的是主题那个），所以能断的是"不是我们搭的网格"。 */
            var singlePanel = win1.ItemList.ItemsPanel?.LoadContent();
            Check("菜单网格：Columns=1 时排布没被换成网格（仍是主题原来那个面板）",
                singlePanel is not UniformGrid,
                singlePanel == null ? "null（没注入）" : singlePanel.GetType().Name);
            CheckEqual("菜单网格：Columns=1 时条目顺序照旧", win1.EntriesForTest.Count, 5);
        }
        finally
        {
            try { win1.Close(); } catch { }
        }

        var grid = new GestureMenuDef { Name = "三列", Columns = 3 };
        for (int i = 0; i < 5; i++) grid.Items.Add(SendKeyItem("一二三四五"[i].ToString(), "^a"));

        var win3 = NewMenuWindowForTest(grid);
        try
        {
            CheckEqual("菜单网格：Columns=3 时生效列数 3", win3.GridColumnsApplied, 3);

            var panel = win3.ItemList.ItemsPanel?.LoadContent() as UniformGrid;
            Check("菜单网格：Columns=3 时排布换成了 UniformGrid", panel != null);
            CheckEqual("菜单网格：网格的列数就是 3", panel?.Columns ?? -1, 3);
            CheckEqual("菜单网格：行数交给 UniformGrid 自算（Rows=0）", panel?.Rows ?? -1, 0);

            /* 1..9 快选在 OnPreviewKeyDown 里是 `_entries[digit-1]`，
             * 而 UniformGrid 是行优先（左→右、再下一行），于是"条目顺序 = 视觉顺序 = 编号顺序"。
             * 只要这里不动 _entries 的顺序，第 4 项就一定在按 4 的位置上。 */
            CheckEqual("菜单网格：条目顺序没被重排（不是列优先）",
                string.Join(",", win3.EntriesForTest.Select(e => e.Title)), "一,二,三,四,五");
            CheckEqual("菜单网格：3 列 5 项时第 4 项仍在第 4 位（按 4 打中它）",
                win3.EntriesForTest.Count > 3 ? win3.EntriesForTest[3].Title : "", "四");

            /* 只换 ItemsPanel、不换控件：容器还是 ListBoxItem，于是悬停 / 选中 /
             * 方向键上下 / 1..9 快选 / 二级展开全都不受影响（用户 2026-11 报的那套交互）。 */
            Check("菜单网格：只换排布不换控件（一级仍是原来那个 ListBox）",
                win3.ItemList is System.Windows.Controls.ListBox);
        }
        finally
        {
            try { win3.Close(); } catch { }
        }

        var over = new GestureMenuDef { Name = "列数超过条数", Columns = 8 };
        for (int i = 0; i < 3; i++) over.Items.Add(SendKeyItem("甲乙丙"[i].ToString(), "^a"));

        var win8 = NewMenuWindowForTest(over);
        try
        {
            CheckEqual("菜单网格：列数 8 但只有 3 项 → 按 3 列排（不会空出一排）", win8.GridColumnsApplied, 3);
            var panel8 = win8.ItemList.ItemsPanel?.LoadContent() as UniformGrid;
            CheckEqual("菜单网格：列数 8 但只有 3 项 → UniformGrid.Columns 也是 3", panel8?.Columns ?? -1, 3);
        }
        finally
        {
            try { win8.Close(); } catch { }
        }
    }

    /// <summary>一条"发按键"的菜单项，省得每组都写三行。</summary>
    private static GestureMenuItem SendKeyItem(string title, string keys)
        => new() { Title = title, Action = "sendKeys", Arg = keys };

    /// <summary>
    /// 建一个真的菜单窗（自检里读 ItemsPanel 必须有窗口实例）。
    ///
    /// 必须摆在**屏幕内**：`PlaceAtCursor` 会按工作区夹位置，挪到 -32000 时所有候选
    /// 都在屏外，WPF 会自己挑一个（与 `SelfTest.MiddleMenu` 里那句话同一个道理）。
    /// 悬停/动画关掉：自检不需要它们，开着只会引入 200ms 级别的随机等待。
    /// </summary>
    private static UI.Windows.GestureMenuWindow NewMenuWindowForTest(GestureMenuDef def)
    {
        var win = new UI.Windows.GestureMenuWindow(def, _ => "", null)
        {
            ShowInTaskbar = false,
            WindowStartupLocation = WindowStartupLocation.Manual,
            Left = SystemParameters.WorkArea.Left + 60,
            Top = SystemParameters.WorkArea.Top + 60,
        };

        win.HoverEnabledForTest = false;
        win.AnimationsEnabledForTest = false;
        win.Show();
        DoEvents(120);
        win.UpdateLayout();
        return win;
    }
}
