using System;
using System.Text.Json;
using InputPlus.Core;
using InputPlus.Core.Actions;
using InputPlus.Core.Bar;
using InputPlus.Core.Input;

namespace InputPlus;

/// <summary>
/// 自检：横条的「快捷键」类引擎 + 「只认热键」那一档（P0-2 / T02b / T02c）。
///
/// ## 为什么必须单独一个文件
///
/// 这块的用例全部围绕两件"会真的产生外部副作用"的事：
///   ① 替用户按键（<c>InputSender.ChordScanned</c>）—— 自检跑的是干跑环境，
///      但"能不能规划出正确的按键"仍然是纯逻辑，可以逐条验；
///   ② 锁屏（<c>LockWorkStation</c>）—— 真调一下就把跑自检的人锁在登录界面外面。
///      所以 <see cref="HotkeyActions.LockScreen"/> 做成可替换委托，用例换成记数替身，
///      验的是"win+l 走的是锁屏而不是合成按键"，而**不会真的锁屏**。
///
/// ## 命名约定
///
/// 方法名都带 <c>BarHotkey</c> / <c>HotkeyAction</c>，方便
/// <c>--selftest --only=BarHotkey</c> 单跑这一段（排查时不必等全量）。
/// </summary>
public static partial class SelfTest
{
    /// <summary>
    /// 26 条内置快捷键：名称与键位必须和冻结白名单**逐条相等**，且每一条都能规划出按键。
    ///
    /// 这条用例真正的价值不在"今天对不对"，而在"数据漂移会被发现"：
    /// 那 26 条的键位来自 <c>Assets/bar-engines.json</c>，由
    /// <c>tools/convert-qa-engines.py</c> 转换出来。一次重转、一次手改就可能把
    /// 「关闭标签页」的 <c>ctrl+w</c> 变成别的东西 —— 用户点下去，替他在浏览器里
    /// 按了另一颗键。执行侧靠白名单（按名字）拦住"多出来的条目"，
    /// 而"老条目换了键位"只有这里能发现。
    /// </summary>
    private static void TestBarHotkeyBuiltins()
    {
        var hotkeyItems = new List<BarEngineItem>();
        foreach (BarEngineItem item in BarCatalog.Everything)
        {
            if (item.IsHotkey) hotkeyItems.Add(item);
        }

        CheckEqual("快捷键：目录里 hotkey 类条数 = 冻结白名单条数",
            hotkeyItems.Count, HotkeyActions.BuiltinNames.Count);

        int planned = 0;
        foreach (var pair in HotkeyActions.BuiltinNames)
        {
            string name = pair.Key;
            string expectedCombo = pair.Value;

            BarEngineItem? item = null;
            foreach (BarEngineItem candidate in hotkeyItems)
            {
                if (string.Equals(candidate.Name, name, StringComparison.Ordinal)) { item = candidate; break; }
            }

            if (item == null)
            {
                Check($"快捷键「{name}」还在目录里", false, "目录里找不到同名条目");
                continue;
            }

            Check($"快捷键「{name}」键位与冻结表一致",
                string.Equals(item.Hotkey, expectedCombo, StringComparison.OrdinalIgnoreCase),
                $"数据里 [{item.Hotkey}] / 冻结表 [{expectedCombo}]");

            /* 只规划、不执行：这一步是纯函数，跑多少次都不会往任何窗口发键。 */
            if (HotkeyActions.TryPlan(item, out HotkeyActions.Plan plan, out string reason))
            {
                planned++;
                Check($"快捷键「{name}」主键解析出来了", plan.Vk != 0, $"vk={plan.Vk}");
            }
            else
            {
                Check($"快捷键「{name}」能规划出按键", false, reason);
            }
        }

        CheckEqual("快捷键：26 条全部能规划出按键", planned, HotkeyActions.BuiltinNames.Count);

        /* 锁定屏幕那条必须被识别成"走锁屏 API"，而不是"合成 Win+L"。
         * 理由是硬的：Win+L 是系统保留键，SendInput 注入会被**静默忽略**
         * （没有错误码、没有日志），用户看到的就是"点了没反应"。 */
        BarEngineItem? lockItem = null;
        foreach (BarEngineItem candidate in hotkeyItems)
        {
            if (string.Equals(candidate.Name, "锁定屏幕", StringComparison.Ordinal)) { lockItem = candidate; break; }
        }
        if (lockItem != null && HotkeyActions.TryPlan(lockItem, out HotkeyActions.Plan lockPlan, out _))
        {
            Check("快捷键：锁定屏幕走的是锁屏 API（不是合成 Win+L）", lockPlan.IsLockScreen);
        }

        /* 表情面板 / 放大镜：这两条就是 T02a 那个符号别名 bug 的现场。
         * 它们能规划出来，说明 `win+.` 与 `win+plus` 都过了 KeyName.VkOf。 */
        foreach (string name in new[] { "表情面板", "放大镜" })
        {
            BarEngineItem? item = null;
            foreach (BarEngineItem candidate in hotkeyItems)
            {
                if (string.Equals(candidate.Name, name, StringComparison.Ordinal)) { item = candidate; break; }
            }
            Check($"快捷键：「{name}」的符号写法能被解析",
                item != null && HotkeyActions.TryPlan(item, out HotkeyActions.Plan p, out _) && p.Vk != 0,
                item?.Hotkey ?? "(条目没找到)");
        }
    }

    /// <summary>
    /// 白名单与语法校验：**该拒的必须拒，且拒的理由要能看懂**。
    ///
    /// 为什么拒跑比"尽力发一下"重要：这一类的副作用是往用户当前窗口发键盘。
    /// 发错一次（比如把 <c>ctrl+shift+k+j</c> 静默当成 <c>ctrl+shift+j</c>）
    /// 用户根本无从察觉 —— 他只是点了一个叫「截图」的格子。
    /// </summary>
    private static void TestBarHotkeyRejects()
    {
        /* ① 名字不在冻结表里（内置来源）：拒。这是"数据里多出第 27 条"的守门。 */
        var stray = new BarEngineItem { Name = "顺手格式化一下", Kind = "hotkey", Hotkey = "ctrl+shift+delete" };
        Check("快捷键：白名单外的内置条目不执行",
            !HotkeyActions.TryPlan(stray, out _, out string strayWhy), strayWhy);
        Check("快捷键：拒跑时给出理由（用户要能看懂为什么没反应）",
            strayWhy.Length > 0 && strayWhy.Contains("白名单"), strayWhy);

        /* ② 键位为空：拒（不许"猜一个键按下去"）。 */
        var empty = new BarEngineItem { Name = "截图", Kind = "hotkey", Hotkey = "" };
        Check("快捷键：没有键位就不执行",
            !HotkeyActions.TryPlan(empty, out _, out string emptyWhy), emptyWhy);
        Check("快捷键：空键位的理由提到键位", emptyWhy.Length > 0, emptyWhy);

        /* ③ 自建引擎（Source=custom）靠语法兜住：中间那段认不出来就整条拒。
         * `ctrl+shift+k+j` 的最后一段 j 是主键，k 是"认不出的修饰键段"。
         * CustomKeyRunner.ResolveCombo 会把 k 静默丢掉（当成 ctrl+shift+j），
         * 对"替用户按键"来说那是危险的静默降级。 */
        var greedy = new BarEngineItem
        {
            Name = "我的键", Kind = "hotkey", Source = "custom", Hotkey = "ctrl+shift+k+j",
        };
        Check("快捷键：自建引擎里认不出的段 → 整条拒",
            !HotkeyActions.TryPlan(greedy, out _, out string greedyWhy), greedyWhy);
        Check("快捷键：拒跑理由点名那段", greedyWhy.Contains("k"), greedyWhy);

        /* ④ 裸字母：拒。发出去就是往用户前台窗口打一个字。 */
        var bare = new BarEngineItem { Name = "我的键", Kind = "hotkey", Source = "custom", Hotkey = "k" };
        Check("快捷键：裸字母不执行（会打进当前窗口）",
            !HotkeyActions.TryPlan(bare, out _, out string bareWhy), bareWhy);
        Check("快捷键：裸字母的理由让他加修饰键", bareWhy.Contains("修饰键"), bareWhy);

        /* ⑤ 裸功能键：放行。F11 发给谁都不会污染输入，内置就有「全屏模式」这一条。 */
        var fkey = new BarEngineItem { Name = "我的键", Kind = "hotkey", Source = "custom", Hotkey = "f12" };
        Check("快捷键：裸功能键放行（F12 不会往输入框塞字符）",
            HotkeyActions.TryPlan(fkey, out HotkeyActions.Plan fkeyPlan, out string fkeyWhy), fkeyWhy);
        CheckEqual("快捷键：裸功能键没有修饰键", fkeyPlan.Modifiers.Length, 0);

        /* ⑥ 不是快捷键类的条目：拒（复用同一入口时不要误发）。 */
        var search = new BarEngineItem { Name = "百度", Kind = "search", Url = "https://baidu.com/s?wd=%s" };
        Check("快捷键：非 hotkey 条目不走发键路径",
            !HotkeyActions.TryPlan(search, out _, out string searchWhy), searchWhy);

        /* ⑦ null 不炸。 */
        Check("快捷键：null 条目不炸", !HotkeyActions.TryPlan(null, out _, out string nullWhy), nullWhy);
        Check("快捷键：null 也给出理由", nullWhy.Length > 0, nullWhy);
    }

    /// <summary>
    /// 锁定屏幕：走 <see cref="HotkeyActions.LockScreen"/> 那条委托，**不合成按键**。
    ///
    /// 用例把委托换成记数替身 —— 自检绝对不能把跑测试的人锁出去。
    /// 换掉委托之后"干跑保护"就绕过去了，这正合用：我们要看的就是"它被调用了"。
    /// </summary>
    private static void TestHotkeyActionLockScreen()
    {
        BarEngineItem? item = null;
        foreach (BarEngineItem candidate in BarCatalog.Everything)
        {
            if (candidate.IsHotkey && string.Equals(candidate.Name, "锁定屏幕", StringComparison.Ordinal))
            {
                item = candidate;
                break;
            }
        }

        if (item == null)
        {
            Check("快捷键：锁定屏幕条目存在", false, "目录里找不到「锁定屏幕」");
            return;
        }

        int locked = 0;
        int sent = 0;
        Func<bool> original = HotkeyActions.LockScreen;
        try
        {
            HotkeyActions.LockScreen = () => { locked++; return true; };
            CustomKeyRunner.SendForTest = _ => sent++;

            bool ok = HotkeyActions.TryRun(item, out string why);
            Check("快捷键：锁定屏幕执行成功", ok, why);
            CheckEqual("快捷键：锁定屏幕调了锁屏 API（替身记到一次）", locked, 1);
            CheckEqual("快捷键：锁定屏幕没有合成任何按键（注入会被系统静默忽略）", sent, 0);

            /* 锁屏失败要能说出来，不能返回 true 假装成功。 */
            HotkeyActions.LockScreen = () => false;
            Check("快捷键：锁屏失败返回 false",
                !HotkeyActions.TryRun(item, out string failWhy), failWhy);
            Check("快捷键：锁屏失败有理由", failWhy.Length > 0, failWhy);
        }
        finally
        {
            HotkeyActions.LockScreen = original;
            CustomKeyRunner.SendForTest = null;
        }
    }

    /// <summary>
    /// 自建 hotkey：<c>AppPath</c> 要传到 <see cref="CustomKeySpec"/> 上（**不是 Url**），
    /// 而且真的把那颗键发出去了。
    ///
    /// 为什么盯这一条：<c>BarEngineItem.Url</c> 是 search / open 的载荷，
    /// 把一个 exe 路径塞进 Url 会被 <c>OpenUrl</c> 当网址丢给 shell（浏览器里打开一个
    /// 叫 "C:\Tools\App.exe" 的地址，然后 404）。这类错很难在界面上看出来。
    /// </summary>
    private static void TestHotkeyActionCustomAppPath()
    {
        var item = new BarEngineItem
        {
            Name = "我的小工具",
            Kind = "hotkey",
            Source = "custom",
            Id = "c:abc123",
            Hotkey = "ctrl+alt+z",
            AppPath = @"C:\Tools\App.exe",
            Url = @"https://example.invalid/不该被当成地址",
        };

        Check("快捷键：自建引擎能规划出按键",
            HotkeyActions.TryPlan(item, out HotkeyActions.Plan plan, out string why), why);
        CheckEqual("快捷键：自建引擎带上 AppPath", plan.AppPath, item.AppPath);
        Check("快捷键：AppPath 不是 Url（Url 是 search/open 的载荷）",
            !string.Equals(plan.AppPath, item.Url, StringComparison.Ordinal), plan.AppPath);
        Check("快捷键：自建引擎不走锁屏", !plan.IsLockScreen);
        CheckEqual("快捷键：修饰键顺序固定 Ctrl → Alt", plan.Modifiers.Length, 2);
        CheckEqual("快捷键：第一个修饰键是 Ctrl", plan.Modifiers.Length > 0 ? plan.Modifiers[0] : 0, VK.Control);
        CheckEqual("快捷键：第二个修饰键是 Alt", plan.Modifiers.Length > 1 ? plan.Modifiers[1] : 0, VK.Menu);

        string? sent = null;
        try
        {
            /* 让"应用已在运行 + 找得到窗口"成立：这样流程走到 Deliver，
             * 不会真的去启动进程、也不会真等 900ms（见 CustomKeyRunner.WaitWindowMs 的说明）。*/
            CustomKeyRunner.IsRunningForTest = _ => true;
            CustomKeyRunner.FindWindowForTest = _ => (IntPtr)0x1234;
            CustomKeyRunner.SendForTest = combo => sent = combo;

            bool ok = HotkeyActions.TryRun(item, out string runWhy);
            Check("快捷键：自建引擎执行成功", ok, runWhy);
            CheckEqual("快捷键：发出去的是那颗键", sent, "ctrl+alt+z");
        }
        finally
        {
            CustomKeyRunner.IsRunningForTest = null;
            CustomKeyRunner.FindWindowForTest = null;
            CustomKeyRunner.SendForTest = null;
        }

        /* 描述文本：日志和提示条用的是同一份，别各写一套（"Ctrl+Alt+Z"）。
         * 大小写与顺序错一点点就够让用户怀疑自己是不是设对了。 */
        CheckEqual("快捷键：日志写法规范化", HotkeyActions.Describe(plan), "Ctrl+Alt+Z");
    }

    /// <summary>
    /// 横条执行器的接线：<c>BarExecutor.Execute</c> 遇到 hotkey 类必须走
    /// <see cref="HotkeyActions"/>，而且**真按下去了才返回 true**
    /// （返回 true 横条才会收起并记"最近用过"）。
    /// </summary>
    private static void TestBarHotkeyExecutorWiring()
    {
        BarEngineItem? closeTab = null;
        foreach (BarEngineItem candidate in BarCatalog.Everything)
        {
            if (candidate.IsHotkey && string.Equals(candidate.Name, "关闭标签页", StringComparison.Ordinal))
            {
                closeTab = candidate;
                break;
            }
        }

        if (closeTab == null)
        {
            Check("快捷键：关闭标签页条目存在", false, "目录里找不到「关闭标签页」");
            return;
        }

        string? sent = null;
        try
        {
            CustomKeyRunner.SendForTest = combo => sent = combo;

            Check("快捷键：横条执行 hotkey 条目返回 true",
                BarExecutor.Execute(closeTab, "随便一段文字"), "返回 false 时横条不会收起");
            CheckEqual("快捷键：横条执行发出去的就是条目上的键位", sent, closeTab.Hotkey);

            /* 白名单外的伪造条目：执行器必须返回 false（否则横条会收起，
             * 用户看到的是"点了、条没了、什么都没发生"）。 */
            var stray = new BarEngineItem { Name = "来路不明", Kind = "hotkey", Hotkey = "ctrl+shift+delete" };
            sent = null;
            Check("快捷键：白名单外的条目执行返回 false",
                !BarExecutor.Execute(stray, "随便一段文字"), "不该替用户按这个键");
            Check("快捷键：被拒的条目一个键都没发", sent == null, sent ?? "(null)");
        }
        finally
        {
            CustomKeyRunner.SendForTest = null;
        }
    }

    /// <summary>
    /// 配置层：「只认热键」那一档的热键字段（<see cref="BarSettings.Hotkey"/>）。
    ///
    /// 三条守的都是"用户看起来配置是对的、实际上永远弹不出来"这一类：
    ///   ① 老配置里没有这个字段 → 用出厂值，不能是空串（空串 = 这一档死掉）；
    ///   ② 值解析不出来 → **回落**到出厂值，而不是清空；
    ///   ③ 对话框的"取消"（<c>Clone</c> 手写兜底路径）不能把热键弄丢。
    /// </summary>
    private static void TestBarHotkeySettings()
    {
        var fresh = new BarSettings();
        CheckEqual("热键：出厂值", fresh.Hotkey, BarSettings.DefaultHotkey);
        Check("热键：出厂值本身能注册（有修饰键 + 主键）",
            HotkeyCombo.Parse(BarSettings.DefaultHotkey) != null, BarSettings.DefaultHotkey);

        /* ① 老配置里根本没有 hotkey 这个键 → 反序列化出来必须是出厂值。 */
        BarSettings? legacy = JsonSerializer.Deserialize<BarSettings>("{\"Enabled\":true}");
        Check("热键：老配置里没有该字段也能加载", legacy != null);
        CheckEqual("热键：老配置拿到出厂值（不是空串）",
            legacy?.Hotkey ?? "", BarSettings.DefaultHotkey);

        /* ② 解析不出来 → 回落到出厂值，而不是清空。
         * 清空最坏：这一档永远弹不出来，注册侧也不报错（没键可注册 ≠ 注册失败），
         * 用户只会得到"选了只认热键、按什么都没用"。 */
        var broken = new BarSettings { Hotkey = "Ctrl+Shift" };   // 只有修饰键
        broken.EnsureDefaults();
        CheckEqual("热键：非法值回落到出厂值（不清空）", broken.Hotkey, BarSettings.DefaultHotkey);

        broken.Hotkey = "";
        broken.EnsureDefaults();
        CheckEqual("热键：空值回落到出厂值", broken.Hotkey, BarSettings.DefaultHotkey);

        broken.Hotkey = "   ";
        broken.EnsureDefaults();
        CheckEqual("热键：全空白也回落到出厂值", broken.Hotkey, BarSettings.DefaultHotkey);

        var custom = new BarSettings { Hotkey = "  ctrl+alt+f9  " };
        custom.EnsureDefaults();
        CheckEqual("热键：合法值原样保留（只去掉两边空白）", custom.Hotkey, "ctrl+alt+f9");

        /* ③ 对话框"取消"路径：Clone 里手写那段兜底不能漏掉 Hotkey。 */
        var source = new BarSettings { Hotkey = "ctrl+alt+f9" };
        BarSettings clone = source.Clone();
        CheckEqual("热键：Clone 之后值保持一致（取消不会把热键弄丢）",
            clone.Hotkey, source.Hotkey);

        clone.Hotkey = "ctrl+alt+f10";
        CheckEqual("热键：改副本不影响原对象", source.Hotkey, "ctrl+alt+f9");
    }
}
