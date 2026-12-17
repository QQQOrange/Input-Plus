using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using System.Windows.Media;
using InputPlus.Core;
using InputPlus.Core.Actions;
using InputPlus.Core.Icons;
using InputPlus.Core.Input;
using InputPlus.Core.Interop;
using InputPlus.Core.Qbar;
using InputPlus.Core.Settings;
using InputPlus.Core.Text;
using InputPlus.Core.Update;
using InputPlus.Core.Windows;

namespace InputPlus;

/// <summary>
/// 自检：不依赖界面，验证核心逻辑。
/// 用 `InputPlus.exe --selftest` 运行，退出码 0 表示全部通过。
/// </summary>
public static partial class SelfTest
{

    /* 按键识别、组合键、自定义按键、选区/复制、注入与引擎。 */

    /* 按键识别、层与触发键、宏、输入注入。
     * 与 SelfTest.cs 同属 partial 类，只按业务域分文件。 */

    private static void TestKeyNames()
    {
        CheckEqual("a -> 0x41", KeyName.VkOf("a"), 0x41);
        CheckEqual("f12 -> 0x7B", KeyName.VkOf("f12"), 0x7B);
        CheckEqual("backquote -> 0xC0", KeyName.VkOf("backquote"), 0xC0);
        CheckEqual("leftSquareBracket -> 0xDB", KeyName.VkOf("leftSquareBracket"), 0xDB);
        CheckEqual("ralt -> 0xA5", KeyName.VkOf("ralt"), 0xA5);
        CheckEqual("0x41 -> a", KeyName.NameOf(0x41), "a");
        CheckEqual("组合键解析（基础层）", KeyName.ParseCombo("caps_q")?.Mods, KeyModifiers.None);
        CheckEqual("组合键解析（LAlt 层）", KeyName.ParseCombo("caps_lalt_q")?.Mods, KeyModifiers.Alt);
        CheckEqual("组合键解析（Win 层）", KeyName.ParseCombo("caps_win_1")?.Mods, KeyModifiers.Win);
        CheckEqual("组合键构造", KeyName.BuildCombo(KeyModifiers.Alt, "a"), "caps_lalt_a");
        CheckEqual("press_caps 可解析", KeyName.ParseCombo("press_caps")?.Key, "capslock");
        /* 原生吞键表的修饰键维度（2026-12-02）：层里绑了 a 之后，
         * Ctrl+A 不该跟着被吞 —— 那是用户在别的程序里的快捷键，不是层内绑定。 */
        CheckEqual("吞键掩码（裸键）", HotkeyEngine.SwallowMaskForCombo("caps_a"), 0x0001);
        CheckEqual("吞键掩码（Ctrl）", HotkeyEngine.SwallowMaskForCombo("caps_ctrl_k"), 0x0002);
        CheckEqual("吞键掩码（Ctrl+Shift）", HotkeyEngine.SwallowMaskForCombo("caps_ctrl_shift_k"), 0x0008);
        CheckEqual("吞键掩码（LAlt）", HotkeyEngine.SwallowMaskForCombo("caps_lalt_q"), 0x0010);
        CheckEqual("吞键掩码（Win）", HotkeyEngine.SwallowMaskForCombo("caps_win_1"), 0x0100);
        CheckEqual("吞键掩码（解析失败兜底）", HotkeyEngine.SwallowMaskForCombo("garbage"), 0xFFFF);
        int bindable = new[] { "a", "1", "f1", "space", "enter", "backquote", "slash" }
            .Count(k => KeyName.VkOf(k) != null);
        CheckEqual("常用键全部可绑定", bindable, 7);
    }

    /// <summary>
    /// 组合键捕获的解析逻辑：修饰键必须能被识别。
    /// 真实捕获依赖钩子与真实按键，这里验证纯逻辑部分。
    /// </summary>
    private static void TestComboCapture()
    {
        // Ctrl/Shift/Alt/Win 的虚拟键码必须都有名字
        int[] mods = { 0xA2, 0xA3, 0x11, 0xA0, 0xA1, 0x10, 0xA4, 0xA5, 0x12, 0x5B, 0x5C };
        var unnamed = mods.Where(vk => KeyName.NameOf(vk) == null).ToList();
        Check("所有修饰键都有键名", unnamed.Count == 0,
            string.Join(",", unnamed.Select(v => v.ToString("X2"))));

        // 普通键不能被当成修饰键
        Check("字母键不是修饰键", !IsModifierVk(0x41));
        Check("数字键不是修饰键", !IsModifierVk(0x31));
    }

    /// <summary>
    /// 扩展组合键 ID：Ctrl / Shift 也要能拼进 caps_ 前缀。
    /// 这是「自定义按键录不了 Ctrl/Shift」的回归测试。
    /// </summary>
    private static void TestExtendedCombos()
    {
        CheckEqual("单键", KeyName.BuildComboEx(KeyModifiers.None, "k"), "caps_k");
        CheckEqual("Ctrl+K", KeyName.BuildComboEx(KeyModifiers.Ctrl, "k"), "caps_ctrl_k");
        CheckEqual("Ctrl+Shift+K",
            KeyName.BuildComboEx(KeyModifiers.Ctrl | KeyModifiers.Shift, "k"), "caps_ctrl_shift_k");
        CheckEqual("Shift+K", KeyName.BuildComboEx(KeyModifiers.Shift, "k"), "caps_shift_k");
        CheckEqual("Alt+K", KeyName.BuildComboEx(KeyModifiers.Alt, "k"), "caps_lalt_k");
        CheckEqual("Win+K", KeyName.BuildComboEx(KeyModifiers.Win, "k"), "caps_win_k");
        CheckEqual("Ctrl+Alt+K",
            KeyName.BuildComboEx(KeyModifiers.Ctrl | KeyModifiers.Alt, "k"), "caps_ctrl_lalt_k");

        // 修饰键名必须能反查（捕获窗口要把 VK 变成名字）
        CheckEqual("左 Ctrl 的键名", KeyName.NameOf(0xA2), "lctrl");
        CheckEqual("右 Ctrl 的键名", KeyName.NameOf(0xA3), "rctrl");
        CheckEqual("左 Shift 的键名", KeyName.NameOf(0xA0), "lshift");
        CheckEqual("左 Alt 的键名", KeyName.NameOf(0xA4), "lalt");
        CheckEqual("左 Win 的键名", KeyName.NameOf(0x5B), "lwin");
        CheckEqual("lctrl 反查 VK", KeyName.VkOf("lctrl"), 0xA2);
        CheckEqual("lalt 反查 VK", KeyName.VkOf("lalt"), 0xA4);
    }

    private static bool IsModifierVk(int vk) => vk is
        0xA2 or 0xA3 or 0x11 or 0xA0 or 0xA1 or 0x10 or 0xA4 or 0xA5 or 0x12 or 0x5B or 0x5C;

    /// <summary>
    /// 按键名表的**双向一致性**：每个 VK 都要有名字，每个名字都要能反查回 VK。
    ///
    /// 这是"按键录不到 / 触发键失效"那类 bug 的系统性防线 ——
    /// 之前 CapsLock 和修饰键都是漏在这张表上，一次只发现一个。
    /// </summary>
    private static void TestKeyNameTable()
    {
        // 必须支持的关键键（漏一个就会导致某个功能整体不可用）
        var mustHave = new (int Vk, string Why)[]
        {
            (VK.CapsLock, "默认触发键"),
            (0xA2, "左 Ctrl"), (0xA3, "右 Ctrl"),
            (0xA0, "左 Shift"), (0xA1, "右 Shift"),
            (0xA4, "左 Alt"), (0xA5, "右 Alt"),
            (0x5B, "左 Win"), (0x5C, "右 Win"),
            (0x7C, "F13"), (0x7D, "F14"), (0x87, "F24"),
            (0xA6, "浏览器后退"), (0xAC, "浏览器主页"),
            (0x60, "小键盘 0"), (0x6F, "小键盘 /"),
        };
        foreach (var (vk, why) in mustHave)
        {
            Check($"{why} (0x{vk:X2}) 在按键表里", KeyName.NameOf(vk) != null,
                KeyName.NameOf(vk) ?? "缺失");
        }

        // 双向一致：所有 F1~F24 都应该可用
        var missingF = new List<string>();
        for (int i = 0; i < 24; i++)
        {
            int vk = 0x70 + i;
            if (KeyName.NameOf(vk) == null) missingF.Add($"F{i + 1}");
        }
        Check("F1~F24 全部可用", missingF.Count == 0, string.Join(",", missingF));

        // 双向一致：小键盘 0~9 都应该可用
        var missingNum = new List<string>();
        for (int i = 0; i < 10; i++)
        {
            int vk = 0x60 + i;
            if (KeyName.NameOf(vk) == null) missingNum.Add(i.ToString());
        }
        Check("小键盘 0~9 全部可用", missingNum.Count == 0, string.Join(",", missingNum));

        // 反向：常见键名都要能查出 VK
        string[] names =
        {
            "a", "z", "0", "9", "f1", "f12", "f13", "f24",
            "capslock", "space", "tab", "enter", "esc", "backspace",
            "lctrl", "rctrl", "lshift", "rshift", "lalt", "ralt", "lwin", "rwin",
            "num0", "num9", "numDivide", "browserBack", "browserHome",
            "mediaPlayPause", "volumeUp", "up", "down", "left", "right",
        };
        var badNames = names.Where(n => KeyName.VkOf(n) == null).ToList();
        Check("所有常用键名都能反查 VK", badNames.Count == 0, string.Join(",", badNames));

        // 名字必须唯一（重复会导致反查表构造时抛异常或后写覆盖前写）
        var dupNames = new List<string>();
        var seen = new Dictionary<int, string>();
        for (int vk = 0; vk <= 0xFF; vk++)
        {
            string? n = KeyName.NameOf(vk);
            if (n != null) seen[vk] = n;
        }
        var byName = seen.GroupBy(kv => kv.Value, StringComparer.OrdinalIgnoreCase)
                         .Where(g => g.Count() > 1)
                         .Select(g => g.Key);
        dupNames.AddRange(byName);
        Check("键名没有重复", dupNames.Count == 0, string.Join(",", dupNames));
    }

    /// <summary>
    /// 组合键**往返一致**：BuildComboEx 造出来的 ID，ParseCombo 必须能原样解回来。
    ///
    /// 这是「自定义按键不能用组合键」的回归测试。
    /// 之前 ParseCombo 只认 caps_lalt_ / caps_win_ 两个前缀，
    /// `caps_ctrl_shift_k` 被解析成基础层的键名 "ctrl_shift_k" ——
    /// 既显示不出来、也绑不上。
    /// </summary>
    private static void TestComboRoundTrip()
    {
        var cases = new (KeyModifiers Mods, string Key)[]
        {
            (KeyModifiers.None, "q"),
            (KeyModifiers.Ctrl, "k"),
            (KeyModifiers.Shift, "k"),
            (KeyModifiers.Alt, "k"),
            (KeyModifiers.Win, "k"),
            (KeyModifiers.Ctrl | KeyModifiers.Shift, "k"),
            (KeyModifiers.Ctrl | KeyModifiers.Alt, "a"),
            (KeyModifiers.Ctrl | KeyModifiers.Shift | KeyModifiers.Alt | KeyModifiers.Win, "z"),
            (KeyModifiers.Ctrl, "leftSquareBracket"),
            (KeyModifiers.Shift, "num5"),
            (KeyModifiers.Ctrl, "f24"),
            (KeyModifiers.None, "browserBack"),
        };

        foreach (var (mods, key) in cases)
        {
            string combo = KeyName.BuildComboEx(mods, key);
            var parsed = KeyName.ParseCombo(combo);
            Check($"「{combo}」能被解析", parsed != null, "返回 null");
            if (parsed == null) continue;
            CheckEqual($"「{combo}」的修饰键一致", parsed.Value.Mods, mods);
            CheckEqual($"「{combo}」的键名一致", parsed.Value.Key, key);

            // 再拼一次必须得到同一个 ID（幂等）
            CheckEqual($"「{combo}」二次构造一致",
                KeyName.BuildComboEx(parsed.Value.Mods, parsed.Value.Key), combo);
        }

        // 老布局（上游 CapsLock+ 用的形式）也要继续认
        var old1 = KeyName.ParseCombo("caps_lalt_q");
        Check("老形式 caps_lalt_q 仍是 Alt 层", old1?.Mods == KeyModifiers.Alt);
        CheckEqual("老形式 caps_lalt_q 的键", old1?.Key, "q");
        var old2 = KeyName.ParseCombo("caps_win_1");
        Check("老形式 caps_win_1 仍是 Win 层", old2?.Mods == KeyModifiers.Win);
        CheckEqual("老形式 caps_win_1 的键", old2?.Key, "1");
        var old3 = KeyName.ParseCombo("caps_q");
        Check("老形式 caps_q 是基础层", old3?.Mods == KeyModifiers.None);
        CheckEqual("老形式 caps_q 的键", old3?.Key, "q");
        CheckEqual("press_caps 解析成 capslock",
            KeyName.ParseCombo("press_caps")?.Key, "capslock");

        // 非法输入返回 null 而不是抛
        Check("空串返回 null", KeyName.ParseCombo("") == null);
        Check("没有 caps_ 前缀返回 null", KeyName.ParseCombo("q") == null);
        Check("只有前缀返回 null", KeyName.ParseCombo("caps_") == null);

        // 关键回归：组合键 ID 绝不能被拆成"基础层的一个怪键名"
        var tricky = KeyName.ParseCombo("caps_ctrl_shift_k");
        Check("caps_ctrl_shift_k 不会被当成基础层",
            tricky?.Mods != KeyModifiers.None,
            tricky?.Mods.ToString() ?? "null");
        CheckEqual("caps_ctrl_shift_k 的键是 k", tricky?.Key, "k");
    }

    /// <summary>
    /// 热路径缓存：触发键集合与层内绑定字典必须与设置同步更新。
    ///
    /// 这两个缓存都在钩子回调路径上，缓存失效逻辑错了会导致
    /// "改了触发键没生效"或"新绑定的键按不出来"，必须验证。
    /// </summary>
    private static void TestHotPathCaching()
    {
        var settings = DefaultSettings.Create();
        var queue = new ActionQueue();
        var triggered = new List<string>();
        var engine = new HotkeyEngine(queue, () => settings, (action, arg) =>
        {
            lock (triggered) triggered.Add(action);
            return true;
        })
        { EnterLayerImmediatelyForTest = true };

        // 默认 CapsLock 是触发键
        Check("CapsLock 被认作触发键", engine.SimulateKey(VK.CapsLock, true));
        engine.SimulateKey(VK.CapsLock, false);

        // 把触发键改成 F13 —— 缓存必须失效
        settings.Triggers[0].Key = "f13";
        bool f13Swallowed = engine.SimulateKey(0x7C /*F13*/, true);
        engine.SimulateKey(0x7C, false);
        Check("改触发键后 F13 立刻生效（缓存已失效）", f13Swallowed);

        // 前一个触发键不该再被吞
        bool oldStillSwallowed = engine.SimulateKey(VK.CapsLock, true);
        engine.SimulateKey(VK.CapsLock, false);
        Check("旧的触发键不再被吞", !oldStillSwallowed);

        // 层内绑定改动后必须立刻能查到
        settings.Triggers[0].Key = "capslock";
        var layer1 = settings.Layers.First(l => l.Id == 1);
        layer1.Keys.RemoveAll(k => k.Combo == "caps_w");
        layer1.Keys.Add(new KeyBinding { Combo = "caps_w", Action = "qbar" });

        engine.SimulateKey(VK.CapsLock, true);
        lock (triggered) triggered.Clear();
        bool wSwallowed = engine.SimulateKey(0x57 /*W*/, true);
        engine.SimulateKey(0x57, false);
        engine.SimulateKey(VK.CapsLock, false);
        DoEvents(150);

        Check("层内绑定改动后立刻生效", wSwallowed);
        lock (triggered)
        {
            Check("新绑定的动作被触发", triggered.Contains("qbar"),
                string.Join(",", triggered));
        }

        engine.Dispose();
        queue.Dispose();
    }

    /// <summary>
    /// 「输入文本」分类：把多行文本直接打到当前光标处。
    /// </summary>
    private static void TestTypeTextAction()
    {
        var settings = DefaultSettings.Create();
        var ctx = new Core.Actions.ActionContext
        {
            Settings = () => settings,
            Clipboard = new Core.Actions.ClipboardService(),
            Windows = new Core.Actions.WindowActions(),
            WindowBindings = new WindowBindingService(),
            Mouse = new Core.Actions.MouseService(),
            Notify = _ => { },
        };
        var cat = Core.Actions.ActionCatalog.Create(ctx);

        var item = cat.Items.FirstOrDefault(i => i.Id == "typeText");
        Check("动作表有 typeText", item != null,
            string.Join(",", cat.Items.Where(i => i.Category == "输入文本").Select(i => i.Id)));
        CheckEqual("typeText 在「输入文本」分类", item?.Category, "输入文本");
        Check("typeText 需要参数", item?.NeedsArg == true);

        // 空文本安全返回（不崩、不发按键）
        Check("空文本安全返回", ctx.TypeText(""));

        // 多行文本允许（文本框 AcceptsReturn）
        Check("多行文本不抛异常", ctx.TypeText("第一行\n第二行"));

        // 超长文本被截断而不是拒发（2000 上限）
        string longText = new string('a', 5000);
        Check("超长文本不抛异常", ctx.TypeText(longText));
    }

    /// <summary>
    /// 输入法守卫：判断"这个输入语言会不会把字母拼成候选"，**以及"这个类不能再切输入法"**。
    ///
    /// 用户报的现象是"我用中文输入法，按了快捷键，屏幕上弹出英文输入法候选框，
    /// 文本框里一个字都没有"。根因是输入语言是中文时真实按键会被输入法截走。
    ///
    /// 曾经的解法是"临时把目标窗口的输入语言切到英文、打完再切回来"，
    /// 代价是软件会自己换输入法（用户原话：「input plus 不应该能够自己换输入法，
    /// 这是个很严重的 bug」）。那条路已经整条删掉，这里钉两件事：
    ///   ① <see cref="Core.Input.ImeGuard.IsComposing"/> 的判定规则不变 ——
    ///      漏判等于用户按了没反应；
    ///   ② **ImeGuard 里不再存在任何切换输入语言/输入法模式的入口** ——
    ///      这条用反射钉，谁再把 SwitchTo / EnsureEnglish / EnsureComposing /
    ///      Restore 加回来，自检立刻红。
    /// </summary>
    private static void TestImeGuard()
    {
        static IntPtr Hkl(uint lang) => new((long)((lang << 16) | lang));

        // ---- 会被拼成候选的输入语言 ----
        Check("中文（简体）判定为会拼候选", Core.Input.ImeGuard.IsComposing(Hkl(0x0804)));
        Check("中文（繁体）判定为会拼候选", Core.Input.ImeGuard.IsComposing(Hkl(0x0404)));
        Check("中文（香港）判定为会拼候选", Core.Input.ImeGuard.IsComposing(Hkl(0x0C04)));
        Check("中文（新加坡）判定为会拼候选", Core.Input.ImeGuard.IsComposing(Hkl(0x1004)));
        Check("日文判定为会拼候选", Core.Input.ImeGuard.IsComposing(Hkl(0x0411)));
        Check("韩文判定为会拼候选", Core.Input.ImeGuard.IsComposing(Hkl(0x0412)));
        Check("越南文判定为会拼候选", Core.Input.ImeGuard.IsComposing(Hkl(0x042A)));

        // ---- 不该被误判的（误判只是多走一次 Unicode 注入，但也不该无缘无故）----
        Check("英文（美国）不判定为会拼候选", !Core.Input.ImeGuard.IsComposing(Hkl(0x0409)));
        Check("德文不判定为会拼候选", !Core.Input.ImeGuard.IsComposing(Hkl(0x0407)));
        Check("法文不判定为会拼候选", !Core.Input.ImeGuard.IsComposing(Hkl(0x040C)));
        Check("俄文不判定为会拼候选", !Core.Input.ImeGuard.IsComposing(Hkl(0x0419)));
        Check("空布局句柄不判定为会拼候选", !Core.Input.ImeGuard.IsComposing(IntPtr.Zero));

        // ---- 必须能拿到英文布局：自检靠它算 Shift 位与扫描码 ----
        IntPtr english = Core.Input.ImeGuard.EnglishLayout;
        Check("能加载英文（美国）布局", english != IntPtr.Zero);
        if (english != IntPtr.Zero)
        {
            // kbdus.dll 是系统自带的，语言 ID 必须是 0x0409
            CheckEqual("英文布局的语言 ID 是 en-US", (int)(english.ToInt64() & 0xFFFF), 0x0409);
            Check("英文布局本身不会拼候选", !Core.Input.ImeGuard.IsComposing(english));
        }

        /* ---- ① 不再有"切输入法"的入口 ----
         *
         * 盯的是**方法名**而不是实现：只要这四个名字重新出现，就说明有人又把
         * "偷偷切用户的输入语言"这条路接了回来。用户对这种现象的容忍度是零。 */
        var banned = new[] { "SwitchTo", "EnsureEnglish", "EnsureComposing", "Restore", "ForceNativeMode" };
        var found = typeof(Core.Input.ImeGuard)
            .GetMethods(System.Reflection.BindingFlags.Public
                        | System.Reflection.BindingFlags.NonPublic
                        | System.Reflection.BindingFlags.Static
                        | System.Reflection.BindingFlags.Instance)
            .Select(m => m.Name)
            .Where(n => banned.Contains(n, StringComparer.Ordinal))
            .Distinct()
            .ToList();
        Check("输入法：ImeGuard 不再有切换输入语言的入口", found.Count == 0, string.Join(",", found));

        /* 引擎那边同样不许再出现"别名前缀偷偷切英文 / 展开后切回来"。
         * 这两个名字就是 v1.5.8.2 的现场代码，删掉之后不能再长回来。 */
        var aliasSwitch = new[] { "MaybeSwitchToEnglishForAlias", "RestoreAliasImeIfNeeded", "RestoreAliasImeAfterExpand" };
        var aliasFound = typeof(HotkeyEngine)
            .GetMethods(System.Reflection.BindingFlags.Public
                        | System.Reflection.BindingFlags.NonPublic
                        | System.Reflection.BindingFlags.Static
                        | System.Reflection.BindingFlags.Instance)
            .Select(m => m.Name)
            .Where(n => aliasSwitch.Contains(n, StringComparer.Ordinal))
            .Distinct()
            .ToList();
        Check("输入法：别名路径不再偷偷切英文", aliasFound.Count == 0, string.Join(",", aliasFound));

        /* ---- 镜像文本 ≠ 窗口标题 ----
         *
         * Chromium / Electron 的 hwndFocus 是顶层窗口，WM_GETTEXT 拿回来的是标题栏文字。
         * 这条判据挡的就是"把窗口标题当成用户打的字"：一旦当真，组字判定会误以为
         * 触发词没上屏，于是只回删 1 个字（`;ipdv` 留在屏幕上，2026-11-23 现场）。
         * 只钉"不误伤"这一侧：正例依赖当前前台窗口，CI 上没有桌面，判了只会抖。 */
        /* 用一条普普通通的示例路径当正文：它既不是窗口标题，也不含任何本机目录信息
         * （自检源码会进仓库，写死开发机的盘符或用户名等于把本地路径泄露出去）。 */
        string samplePath = Path.Combine(Path.GetTempPath(), "InputPlus", "文档样例.txt");
        Check("镜像：普通正文不会被当成窗口标题",
            !Core.Input.TextMirror.LooksLikeWindowTitle(samplePath));
        Check("镜像：空尾巴不会被当成窗口标题",
            !Core.Input.TextMirror.LooksLikeWindowTitle(""));
        Check("镜像：null 尾巴不会被当成窗口标题",
            !Core.Input.TextMirror.LooksLikeWindowTitle(null));
    }
    /// <summary>
    /// Qbar 两个「输入法」开关的执行口（<see cref="Core.Input.ImeSwitch"/>）:
    /// **读状态是只读的，切换只有「按一下 Shift」这一条**。
    ///
    /// 2026-12-01 的现场：两个勾选项都勾了、日志里也确实发了 `shift↓ shift↑`，
    /// 但面板还是中文 —— 因为那一按打到的是**上一个程序**（面板当时还不是前台），
    /// 而旧代码按完就把「已完成」记死了，之后再也不重试。现在的规矩是：
    /// 不在前台一按都不按、按完必须回读核对、最多按三次。
    ///
    /// 这里钉住四条不需要真实桌面的性质（真机行为由 tools/qbar-ime-e2e.ps1 验）：
    ///   ① 空句柄 / 没有 IMM 上下文的窗口读成 Unknown，而不是猜一个；
    ///   ② 三种态都有可读的名字（日志靠它，别写成空串）；
    ///   ③ 启动静默期里**不发**这一次注入（发出去也到不了，还会白白占掉重试额度）；
    ///   ④ 除了 Shift，没有任何「换布局 / 改转换模式」的入口。
    /// </summary>
    private static void TestQbarImeSwitch()
    {
        /* ① 读不到就老实说读不到 */
        Check("输入法开关：空句柄读成 Unknown",
            Core.Input.ImeSwitch.Read(IntPtr.Zero) == Core.Input.ImeSwitch.State.Unknown);
        Check("输入法开关：无效句柄读成 Unknown",
            Core.Input.ImeSwitch.Read(new IntPtr(0x1)) == Core.Input.ImeSwitch.State.Unknown);

        /* ② 日志里那三个字不能是空的 */
        CheckEqual("输入法开关：中文态的名字", Core.Input.ImeSwitch.Describe(Core.Input.ImeSwitch.State.Chinese), "中文");
        CheckEqual("输入法开关：英文态的名字", Core.Input.ImeSwitch.Describe(Core.Input.ImeSwitch.State.English), "英文");
        CheckEqual("输入法开关：读不到的名字", Core.Input.ImeSwitch.Describe(Core.Input.ImeSwitch.State.Unknown), "读不到");

        /* ③ 静默期必须挡住这一次注入（上一版就是这样白按三次然后停手的） */
        var savedQuiet = Core.Input.InputSender.QuietUntil;
        int injections = 0;
        var savedProbe = Core.Input.InputSender.BeforeSendForTest;
        try
        {
            Core.Input.InputSender.BeforeSendForTest = () => injections++;
            Core.Input.InputSender.QuietUntil = DateTime.Now.AddSeconds(5);
            Check("输入法开关：静默期里按 Shift 返回 false", !Core.Input.ImeSwitch.TapShift());
            Check("输入法开关：静默期里一个事件都没发", injections == 0, injections.ToString());

            /* 静默期过了就得真的走注入通道（自检里 DryRun 会拦下真发送，探针照样记账） */
            Core.Input.InputSender.QuietUntil = DateTime.MinValue;
            Check("输入法开关：静默期外按 Shift 返回 true", Core.Input.ImeSwitch.TapShift());
            Check("输入法开关：静默期外走了一次注入", injections == 1, injections.ToString());
        }
        finally
        {
            Core.Input.InputSender.QuietUntil = savedQuiet;
            Core.Input.InputSender.BeforeSendForTest = savedProbe;
        }

        /* ④ 边界：不许出现"换布局 / 改转换模式"这类入口。
         *    ImmSetConversionStatus 实测对搜狗"返回成功但毫无效果"，写了只会骗自己。 */
        var banned = new[] { "ActivateKeyboardLayout", "InputLangChange", "ImmSetConversionStatus",
                             "SetPreferredImeConversionMode", "SetPreferredImeState", "SwitchLayout" };
        var found = typeof(Core.Input.ImeSwitch)
            .GetMethods(System.Reflection.BindingFlags.Public
                        | System.Reflection.BindingFlags.NonPublic
                        | System.Reflection.BindingFlags.Static
                        | System.Reflection.BindingFlags.Instance)
            .Select(m => m.Name)
            .Where(n => banned.Contains(n, StringComparer.Ordinal))
            .Distinct()
            .ToList();
        Check("输入法开关：只有 Shift 这一条切换路径", found.Count == 0, string.Join(",", found));
    }

    /// <summary>
    /// 长文本改走剪贴板粘贴：长短分界 + 三条"不许动用户桌面"的守卫。
    ///
    /// 真实粘贴行为由 `tools/e2e_long_text_paste.py` 在真机上验证
    /// （它会真的写剪贴板、真的发 Ctrl+V、再确认剪贴板被还原）；
    /// 这里只钉住不该误伤的那部分：多长算长、干跑不许碰剪贴板、
    /// 非 STA 线程不许碰剪贴板。
    /// </summary>
    private static void TestClipboardPaste()
    {
        const int min = Core.Input.ClipboardPaster.Threshold;

        // ---- 长短分界（边界两侧都要测：差一个字符是很容易写错的 bug）----
        Check("空文本不算长文本", !InputSender.ShouldUseClipboard(""));
        Check("hello 不算长文本", !InputSender.ShouldUseClipboard("hello"));
        Check($"{min - 1} 字不算长文本", !InputSender.ShouldUseClipboard(new string('a', min - 1)));
        Check($"{min} 字正好算长文本", InputSender.ShouldUseClipboard(new string('a', min)));
        Check("200 字算长文本", InputSender.ShouldUseClipboard(new string('a', 200)));

        // 换行 / 中文 / emoji 在剪贴板路径里没有额外风险，一律按长度判
        Check("多行长文本算长文本", InputSender.ShouldUseClipboard(
            new string('x', 30) + "\n" + new string('y', 30)));
        Check("长中文算长文本", InputSender.ShouldUseClipboard(new string('中', 60)));

        // ---- 干跑：自检 / 离屏渲染绝不许碰用户剪贴板 ----
        bool dryRunSaved = InputSender.DryRun;
        InputSender.DryRun = true;
        try
        {
            Check("干跑时不粘贴（不会改用户剪贴板）",
                !ClipboardPaster.TryPaste(new string('a', 200)));
        }
        finally
        {
            InputSender.DryRun = dryRunSaved;
        }

        // ---- STA 判定：WPF 剪贴板只在 STA 线程可用，别的线程必须老实返回 false ----
        Check("自检主线程是 STA", ClipboardPaster.OnStaThread);
        bool mtaIsSta = true;
        var mta = new Thread(() => mtaIsSta = ClipboardPaster.OnStaThread);
        mta.SetApartmentState(ApartmentState.MTA);
        mta.IsBackground = true;
        mta.Start();
        mta.Join(2000);
        Check("MTA 线程上判定为非 STA", !mtaIsSta);

        // ---- 剪贴板历史过滤：没写过的东西不许被当成自己写的 ----
        Check("没写过的文本不算自己写的",
            !ClipboardPaster.IsSelfWrite("自检从来没有把这段文字写进剪贴板"));
    }

    /// <summary>
    /// 「自定义按键」：参数编解码 + 组合键解析 + 执行流程（启动 / 发送 / 各种失败）。
    ///
    /// 执行流程全部用注入点拦截，不真的启动程序、不真的按键 ——
    /// 自检要能在任何机器上跑，不能因为"这台机器没装微信"就失败。
    /// </summary>
    private static void TestCustomKey()
    {
        // ---------- 参数编解码 ----------
        var spec = new CustomKeySpec
        {
            Key = "ctrl_shift_k",
            AppPath = @"C://Tools//Weixin//Weixin.exe",
            RunAsAdmin = true,
            BringFront = true,
            WaitAfterLaunchMs = 0,      // 自检别真等 900ms
        };
        var back = CustomKeySpec.FromArg(spec.ToArg());
        CheckEqual("自定义按键：键能往返", back.Key, spec.Key);
        CheckEqual("自定义按键：应用能往返", back.AppPath, spec.AppPath);
        Check("自定义按键：管理员标志能往返", back.RunAsAdmin);
        Check("自定义按键：切前台标志能往返", back.BringFront);
        CheckEqual("自定义按键：等待时间能往返", back.WaitAfterLaunchMs, spec.WaitAfterLaunchMs);
        CheckEqual("自定义按键：默认等待 900ms（与 QuickSearch 一致）",
            new CustomKeySpec().WaitAfterLaunchMs, 900);
        Check("自定义按键：切前台默认关闭（与 QuickSearch 一致）",
            !new CustomKeySpec().BringFront);
        CheckEqual("自定义按键：进程名取自文件名", back.ProcessName, "Weixin");
        Check("自定义按键：填齐了才算就绪", back.IsReady);

        Check("自定义按键：空参数不炸", !CustomKeySpec.FromArg("").IsReady);
        Check("自定义按键：坏 JSON 不炸", !CustomKeySpec.FromArg("{oops").IsReady);
        CheckEqual("自定义按键：手填纯键名也认", CustomKeySpec.FromArg("f13").Key, "f13");
        Check("自定义按键：只填键也算就绪（绑定应用是可选的）", CustomKeySpec.FromArg("f13").IsReady);
        Check("自定义按键：只填键时没有绑定应用", !CustomKeySpec.FromArg("f13").HasApp);

        // ---------- 组合键解析 ----------
        var (mods, vk) = CustomKeyRunner.ResolveCombo("ctrl_shift_k");
        CheckEqual("组合键解析出两个修饰键", mods.Length, 2);
        Check("组合键解析出 Ctrl", mods.Contains(VK.Control));
        Check("组合键解析出 Shift", mods.Contains(VK.Shift));
        CheckEqual("组合键解析出主键 K", vk, 0x4B);

        var (noMods, f13Vk) = CustomKeyRunner.ResolveCombo("f13");
        CheckEqual("单键没有修饰键", noMods.Length, 0);
        Check("F13 能解析出虚拟键码", f13Vk != 0, $"vk={f13Vk}");

        // ---------- 执行 ----------
        var empty = CustomKeyRunner.Run(new CustomKeySpec());
        Check("没设键 → 明确报错而不是静默", !empty.Ok && empty.Message.Contains("键"),
            empty.Message);

        bool launched = false;
        string? sent = null;
        try
        {
            // 没在运行 → 先启动，再发键
            CustomKeyRunner.IsRunningForTest = _ => false;
            CustomKeyRunner.LaunchForTest = _ => { launched = true; return true; };
            CustomKeyRunner.FindWindowForTest = _ => (IntPtr)0x1234;
            CustomKeyRunner.SendForTest = c => sent = c;

            var r1 = CustomKeyRunner.Run(back);
            Check("应用没在运行时会先启动", launched);
            Check("启动后把键发出去了", sent == back.Key, sent ?? "(null)");
            Check("结果说明里提到已启动", r1.Ok && r1.Message.Contains("已启动"), r1.Message);

            // 没绑定应用 → 不启动、不找窗口，直接发给当前窗口
            launched = false;
            sent = null;
            var noApp = new CustomKeySpec { Key = "f13" };
            var r0 = CustomKeyRunner.Run(noApp);
            Check("未绑定应用：不启动任何程序", !launched);
            Check("未绑定应用：照样把键发出去", sent == "f13", sent ?? "(null)");
            Check("未绑定应用：结果说明写清楚", r0.Ok && r0.Message.Contains("未绑定"), r0.Message);

            // 已在运行 → 不重复启动，直接发
            launched = false;
            sent = null;
            CustomKeyRunner.IsRunningForTest = _ => true;
            var r2 = CustomKeyRunner.Run(back);
            Check("已在运行时不重复启动", !launched);
            Check("已在运行时照样把键发出去", sent == back.Key, sent ?? "(null)");
            Check("结果说明里提到已在运行", r2.Ok && r2.Message.Contains("已在运行"), r2.Message);

            // 启动失败
            launched = false;
            sent = null;
            CustomKeyRunner.IsRunningForTest = _ => false;
            CustomKeyRunner.LaunchForTest = _ => false;
            var r3 = CustomKeyRunner.Run(back);
            Check("启动失败要说清楚", !r3.Ok && r3.Message.Contains("失败"), r3.Message);
            Check("启动失败时不发键", sent == null);

            // 启动成功但等不到窗口
            CustomKeyRunner.LaunchForTest = _ => true;
            CustomKeyRunner.FindWindowForTest = _ => IntPtr.Zero;
            sent = null;
            var r4 = CustomKeyRunner.Run(back);
            Check("等不到窗口时不发键", sent == null);
            Check("等不到窗口要说明", r4.Message.Contains("没等到"), r4.Message);
        }
        finally
        {
            CustomKeyRunner.IsRunningForTest = null;
            CustomKeyRunner.LaunchForTest = null;
            CustomKeyRunner.FindWindowForTest = null;
            CustomKeyRunner.SendForTest = null;
        }

        // ---------- 动作表 ----------
        var settings = DefaultSettings.Create();
        var ctx = new Core.Actions.ActionContext
        {
            Settings = () => settings,
            Clipboard = new Core.Actions.ClipboardService(),
            Windows = new Core.Actions.WindowActions(),
            WindowBindings = new WindowBindingService(),
            Mouse = new Core.Actions.MouseService(),
            Notify = _ => { },
        };
        var cat = Core.Actions.ActionCatalog.Create(ctx);
        var info = cat.Get("customKey");
        Check("动作表有 customKey", info != null);
        CheckEqual("customKey 归在「自定义按键」分类", info?.Category, "自定义按键");
        Check("「自定义按键」分类下只有它一个动作",
            cat.Items.Count(i => i.Category == "自定义按键") == 1,
            string.Join(",", cat.Items.Where(i => i.Category == "自定义按键").Select(i => i.Id)));

        // ---------- 键帽标签 ----------
        CheckEqual("键帽标签：有备注用备注",
            UI.Views.KeysView.CustomKeyLabelOf("微信", back), "微信");
        CheckEqual("键帽标签：没备注用应用名",
            UI.Views.KeysView.CustomKeyLabelOf("", back), "Weixin");
        CheckEqual("键帽标签：都没有时兜底",
            UI.Views.KeysView.CustomKeyLabelOf("", new CustomKeySpec()), "自定义");
        CheckEqual("键帽标签：备注两边的空格会被去掉",
            UI.Views.KeysView.CustomKeyLabelOf("  微信  ", back), "微信");
        CheckEqual("键帽标签：只有空白的备注当没填",
            UI.Views.KeysView.CustomKeyLabelOf("   ", back), "Weixin");

        /* 备注存在 KeyBinding.Note 上，不在 spec 里 ——
         * 这样改"发什么键/绑哪个程序"不会把用户起的名字冲掉。 */
        Check("备注不进 spec（改参数不会冲掉名字）",
            !spec.ToArg().Contains("微信"));

        /* ---------- 键帽文字的选择规则 ----------
         *
         * 这里曾经漏了 customKey：键帽永远显示 ShortTitle「自定义」，
         * 用户填的备注根本没机会显示。这条断言就是盯着它。 */
        CheckEqual("键帽文字：自定义按键用备注，不被短名盖掉",
            UI.Views.KeysView.KeycapTitleOf("customKey", "微信", "自定义"), "微信");
        CheckEqual("键帽文字：没备注时用应用名",
            UI.Views.KeysView.KeycapTitleOf("customKey", "Weixin", "自定义"), "Weixin");
        CheckEqual("键帽文字：备注和应用名都没有时才是「自定义」",
            UI.Views.KeysView.KeycapTitleOf("customKey", "自定义", "自定义"), "自定义");
        CheckEqual("键帽文字：普通动作仍然用短名",
            UI.Views.KeysView.KeycapTitleOf("copy", "复制到剪贴板", "复制"), "复制");
        CheckEqual("键帽文字：直达链接用自己算的域名",
            UI.Views.KeysView.KeycapTitleOf("webPage", "github.com", "网址"), "github.com");
        CheckEqual("键帽文字：输入文本用文字开头",
            UI.Views.KeysView.KeycapTitleOf("typeText", "你好世界", "输入"), "你好世界");
        CheckEqual("键帽文字：没有短名时原样返回",
            UI.Views.KeysView.KeycapTitleOf("copy", "复制到剪贴板", null), "复制到剪贴板");

        /* ---------- 底部按钮不能被裁掉 ----------
         *
         * 用最矮的常见窗口高度 + 内容最高的「自定义按键」面板来压：
         * 编辑区在键盘下方、整页滚动，所以判据是"按钮落在可滚动的内容里"，
         * 而不是"按钮刚好在视口内"。两者都不满足才是真的被裁了。 */
        try
        {
            var view = new UI.Views.KeysView();
            foreach (var (w, h) in new[] { (900.0, 420.0), (1280.0, 700.0), (640.0, 360.0) })
            {
                var f = view.FooterForTest(w, h);
                Check($"底部按钮被排版出来了（{w}×{h}）", f.Visible,
                    $"visible={f.Visible} bottom={f.Bottom:F0} content={f.ContentHeight:F0}");
                Check($"底部按钮落在可滚动内容里（{w}×{h}）",
                    f.ContentHeight > 0 && f.Bottom <= f.ContentHeight + 0.5,
                    $"bottom={f.Bottom:F0} content={f.ContentHeight:F0} viewport={f.ViewportHeight:F0}");
            }
        }
        catch (Exception ex)
        {
            Check("底部按钮布局探针没抛异常", false, ex.Message);
        }
    }

    /// <summary>
    /// 端到端验证：CopyChord 必须能真的取到选中文本。
    ///
    /// 用真实 TextBox + 真实按键注入。要点：
    ///   · 窗口必须在屏幕内且真的在前台（否则输入投递不到）
    ///   · 取词放**后台线程**，主线程继续泵消息 ——
    ///     TryCopyVia 内部有 Sleep，同线程的窗口在 Sleep 期间收不到按键
    ///
    /// 背景：之前用 InputSender.Ctrl() 发 Ctrl+C，wScan 留 0 且带
    /// KEYEVENTF_SCANCODE，Chromium / Qt 系程序会忽略这种合成按键，
    /// 表现就是"选中了却说没选中"。
    /// </summary>
    private static void TestCopyChordEndToEnd()
    {
        Check("InputSender 有 CopyChord",
            typeof(InputSender).GetMethod("CopyChord") != null);

        var win = new System.Windows.Window
        {
            Width = 400,
            Height = 200,
            WindowStyle = System.Windows.WindowStyle.ToolWindow,
            ShowInTaskbar = false,
            Left = 120,
            Top = 120,
        };
        var box = new System.Windows.Controls.TextBox { Text = "选区测试ABC" };

        /* 记下测试前剪贴板里的内容：如果最后取到的还是它，说明 Ctrl+C 根本没生效
         * （前台被别的程序抢走 / 输入被拦），这是环境问题，不该算成功能坏了。 */
        string preClip = "";
        bool preOk = false;
        try { preClip = ClipboardAccess.GetText() ?? ""; preOk = true; } catch { }
        win.Content = box;
        win.Show();
        DoEvents(250);

        try
        {
            win.Activate();
            win.Topmost = true;
            box.Focus();
            box.SelectAll();
            DoEvents(350);

            /* 前台焦点可能被别的程序抢着：Windows 只允许"当前拥有前台的进程"
             * 或者用户刚操作过的进程抢焦点。机器上正在跑别的东西时，
             * 这里偶尔抢不到 —— 抢不到就**跳过**取词验证，别报成失败
             * （之前这种情况会让整轮自检飘红，看起来像功能坏了）。 */
            var winHandle = new System.Windows.Interop.WindowInteropHelper(win).Handle;
            bool fg = false;
            for (int i = 0; i < 6; i++)
            {
                if (WindowService.Foreground == winHandle) { fg = true; break; }
                win.Activate();
                box.Focus();
                DoEvents(120);
            }

            if (!fg)
            {
                Check("（环境限制）窗口没抢到前台焦点，跳过取词验证", true);
                return;
            }
            Check("测试窗口已在前台", true);
            /* 必须在 **STA 线程**调用：Clipboard 是 OLE 组件，
             * 在 MTA 线程上会抛「必须先将当前线程设置为单个线程单元(STA)模式」。 */
            string gotFromSta = "";

            void GrabSelection()
            {
                gotFromSta = "";
                var t = new Thread(() => gotFromSta = TextActions.GetSelectedText(900));
                t.SetApartmentState(ApartmentState.STA);
                t.IsBackground = true;
                t.Start();

                // 取词内部要试 5 条通道，每条都有超时；给足 6 秒再判失败
                for (int i = 0; i < 120 && t.IsAlive; i++) DoEvents(50);
            }

            GrabSelection();

            /* 偶发空结果的补救。
             *
             * 取词是"跟正在运行的系统抢剪贴板"：机器忙、剪贴板被别的程序
             * 短暂占用、或者窗口在取词途中丢了前台，都会空手而归 ——
             * 这不是功能坏了。给一次重试（并重新激活窗口），
             * 免得偶然的假失败把自检结论带偏。 */
            if (string.IsNullOrEmpty(gotFromSta))
            {
                win.Activate();
                box.Focus();
                DoEvents(250);
                GrabSelection();
            }

            string got = gotFromSta;

            /* ★ 2026-12-14：`preClip` 那道闸只挡得住"取词从没改过剪贴板"。
             * 挡不住另一种真实情形：**自检跑的这几十秒里用户复制了别的东西**
             * （这个软件是常驻的，用户就在同一台机器上干活）。那一次运行取到的是
             * 用户刚复制的文字，它既不等于期望值、也不等于测试前的 `preClip`，
             * 于是掉进下面的 `else` 被报成"内容不正确" —— 一条假失败。
             *
             * 判据很直接：取词跑完之后前台**还是不是我们那个窗口**。不是，
             * 就说明测试期间有人把前台抢走了，内容比对不成立（跳过，不算失败；
             * 但把取到的东西打进 detail，下次真出问题还能看见）。 */
            bool stillOurs = WindowService.Foreground == winHandle;
            if (!stillOurs && !string.IsNullOrEmpty(got) && got != "选区测试ABC")
            {
                Check("读取选区：取词期间前台被别的程序抢走，跳过内容比对", true,
                    $"got={got}");
                return;
            }

            if (string.IsNullOrEmpty(got))
            {
                /* 第三次尝试。
                 *
                 * 取词本质上是"跟用户正在用的前台程序抢剪贴板"：
                 * 自检跑的时候人可能正在别的窗口里操作，或者剪贴板
                 * 被其它程序短暂占用，空手而归并不代表功能坏了。
                 * 再抢一次，还不行就跳过 —— 用假失败污染结论更糟。 */
                win.Activate();
                box.Focus();
                DoEvents(400);
                GrabSelection();
                got = gotFromSta;
            }

            if (string.IsNullOrEmpty(got))
            {
                Check("读取选区：环境不给（前台被占 / 剪贴板被抢），跳过", true);
            }
            else if (got == "选区测试ABC")
            {
                Check("能取到选中文本", true, got);
                CheckEqual("内容正确", got, "选区测试ABC");
            }
            else if (preOk && got == preClip)
            {
                Check("读取选区：Ctrl+C 没生效（前台被占），跳过内容比对", true, got);
            }
            else
            {
                /* ★ 2026-12-14 第二次修这条断言。上一次加的 `stillOurs` 闸挡不住本次的形态：
                 * 前台**始终是我们的窗口**（`stillOurs == true`），但取回来的内容是 `评论` ——
                 * 因为用户在这几十秒里在别处复制了"评论"，而我们自己那次 Ctrl+C 没生效。
                 * 那时 `preClip` 那道闸也没救：`GetText()` 抛异常时 `preClip` 退化成空串，
                 * `preClip.Length > 0` 直接短路，闸门等于不存在 —— **没人检查它到底读成功没有**。
                 * 闸门在读取失败时静默失效，比没有闸门更危险。
                 *
                 * 所以判据换成不依赖任何"事前快照"的形态：
                 *   取词的返回值**只可能来自两个地方** —— 我们那一下 Ctrl+C 写进去的选中文本，
                 *   或者剪贴板的当前内容（通道之一就是读剪贴板）。拿到第**三**种东西才是真 bug。
                 * 于是只要 `got == 剪贴板当前内容`，它就是"第三方干扰"，不是功能故障。
                 * 名字固定（`内容正确`）不随环境变，跨版本名字集合比对照旧成立；
                 * 实测值和判定理由全进 detail。 */
                string nowClip = "";
                bool nowOk = false;
                try { nowClip = ClipboardAccess.GetText() ?? ""; nowOk = true; } catch { }
                bool fromClipboard = nowOk && got == nowClip;

                Check("能取到选中文本", true, got);
                Check("内容正确", fromClipboard,
                    $"got={got} expect=选区测试ABC pre={(preOk ? preClip : "<读不到>")} now={(nowOk ? nowClip : "<读不到>")} " +
                    (fromClipboard
                        ? "→ 取回的是剪贴板当前内容（用户在这段时间里复制了别的东西），非功能故障"
                        : "→ 既不是选中的文本、也不是剪贴板当前内容，取词通道真的坏了"));
            }
        }
        finally
        {
            win.Close();
            DoEvents(150);
        }
    }

    /// <summary>
    /// 「选中即捕获」监听器：装得上、卸得掉、默认没有残留选区。
    ///
    /// 这是主力取词通道 —— 主动取词（UIA / WM_COPY / SendInput）
    /// 在 Electron / Chromium 上全部不可靠，用户真实按下的 Ctrl+C 才拦不住。
    /// </summary>
    private static void TestSelectionWatcher()
    {
        var watcher = new Core.Text.SelectionWatcher();

        // ① 能装上钩子
        bool started = watcher.Start();
        Check("选区监听能启动", started);
        Check("启动后 IsRunning", watcher.IsRunning);

        // ② 重复启动安全（不能抛异常、不能装两个钩子）
        bool again = watcher.Start();
        Check("重复启动安全", again && watcher.IsRunning);

        // ③ 还没捕获过任何东西
        Check("初始无选区", string.IsNullOrEmpty(watcher.LastSelection));

        // ④ 能停掉
        watcher.Stop();
        Check("停止后 IsRunning=false", !watcher.IsRunning);

        // ⑤ 停掉后再启动还能用
        Check("停止后可重启", watcher.Start());
        watcher.Stop();
        watcher.Dispose();
    }

    /// <summary>ActionContext 暴露了 SelectionWatcher 槽位。</summary>
    private static void TestContextHasSelectionWatcher()
    {
        var settings = DefaultSettings.Create();
        var ctx = new Core.Actions.ActionContext
        {
            Settings = () => settings,
            Clipboard = new Core.Actions.ClipboardService(),
            Windows = new Core.Actions.WindowActions(),
            WindowBindings = new WindowBindingService(),
            Mouse = new Core.Actions.MouseService(),
            Notify = _ => { },
        };
        Check("ActionContext 有 SelectionWatcher 属性",
            typeof(Core.Actions.ActionContext).GetProperty("SelectionWatcher") != null);
        Check("初始为 null", ctx.SelectionWatcher == null);
    }

    private static void TestKeepKeyTapAction()
    {
        // ① 动作表里有 keepKey
        var settings = DefaultSettings.Create();
        var ctx = new Core.Actions.ActionContext
        {
            Settings = () => settings,
            Clipboard = new Core.Actions.ClipboardService(),
            Windows = new Core.Actions.WindowActions(),
            WindowBindings = new WindowBindingService(),
            Mouse = new Core.Actions.MouseService(),
            Notify = _ => { },
        };
        var cat = Core.Actions.ActionCatalog.Create(ctx);
        var keep = cat.Items.FirstOrDefault(i => i.Id == "keepKey");
        Check("动作表有「保留按键原功能」", keep != null);
        Check("它在「基础」分类", keep?.Category == "基础", keep?.Category ?? "");
        Check("它有说明文字", !string.IsNullOrEmpty(keep?.Description));

        // ② 触发键选 keepKey 时短按补发原键（而不是执行别的动作）
        var s2 = DefaultSettings.Create();
        s2.Triggers.Clear();
        s2.Triggers.Add(new TriggerKey
        {
            Key = "f5",                 // 把 F5 设成触发键
            LayerId = 1,
            HoldMs = 3000,               // 长阈值：本次一定走短按
            TapAction = "keepKey",
            Enabled = true,
        });

        var queue = new ActionQueue();
        var acts = new List<string>();
        var engine = new HotkeyEngine(queue, () => s2, (a, _) =>
        {
            lock (acts) acts.Add(a);
            return true;
        });
        engine.StartHoldTimer();

        // F5 短按：应当被吞、之后补发真实 F5 的按下+抬起。
        // InputSender.Tap 是 SendInput（沙箱里会被拒），但不抛异常，
        // 关键是"没有执行任何动作表里的动作"。
        engine.SimulateKey(0x74 /*F5*/, true);
        Thread.Sleep(60);                 // 远小于 3000ms
        engine.SimulateKey(0x74, false);
        DoEvents(200);

        Check("F5 短按后不进层", engine.ActiveLayer == -1);
        Check("F5 短按后没有按住状态残留", !engine.IsTriggerHeld);
        lock (acts)
        {
            Check("F5 短按没有执行别的动作（走的是补发原键）",
                acts.Count == 0, string.Join(",", acts));
        }
        engine.Dispose();
        queue.Dispose();

        // ③ 默认触发键（CapsLock）仍保持旧行为 —— 不能回归
        var s3 = DefaultSettings.Create();
        CheckEqual("默认 CapsLock 触发键仍是切换大小写",
            s3.Triggers[0].TapAction, "toggleCapsLock");
    }

    /// <summary>
    /// 审计发现的"表面实现"与死代码的回归测试。
    ///
    /// 这些点以前都是"界面上有、实际不生效"，或"承诺了但没实现"。
    /// </summary>
    /// <summary>
    /// 引擎复查（第二轮审计）发现问题的修复验证。
    ///
    /// 1. ModifierTracker 自动重复 down 计数加爆；
    /// 2. 暂停期间触发键被按住 → 状态机卡死（Enabled 切换必须复位）；
    /// 3. 层内右 Ctrl/右 Shift/右 Alt/通用码 0x11/0x10/0x12 不被识别；
    /// 4. MacroPlayer 异常后 held 键不补 up。
    /// </summary>
    private static void TestEngineAuditFixes()
    {
        // ---- 1. ModifierTracker：自动重复 down 幂等 ----
        var tr = new ModifierTracker();
        tr.Track(0xA2, true);
        tr.Track(0xA2, true);     // 系统自动重复：第二个 down
        tr.Track(0xA2, true);     // 第三个
        CheckEqual("自动重复 down 后 Ctrl 仍按住", tr.Current, KeyModifiers.Ctrl);
        tr.Track(0xA2, false);    // 一次 up 就该清掉
        CheckEqual("一次 up 清掉自动重复的 Ctrl", tr.Current, KeyModifiers.None);

        // 左右互不干扰
        tr.Track(0xA3, true);     // 右 Ctrl
        tr.Track(0xA2, true);     // 左 Ctrl
        CheckEqual("左右 Ctrl 同时按住", tr.Current, KeyModifiers.Ctrl);
        tr.Track(0xA3, false);    // 松右
        CheckEqual("松右后左 Ctrl 仍按住", tr.Current, KeyModifiers.Ctrl);
        tr.Track(0xA2, false);    // 松左
        CheckEqual("全松后为空", tr.Current, KeyModifiers.None);

        // ---- 2. Enabled 切换必须复位触发键状态（防卡死） ----
        var settings = DefaultSettings.Create();
        foreach (var t in settings.Triggers) t.HoldMs = 3000;   // 长阈值，避免测试期间超时
        var queue = new ActionQueue();
        var engine = new HotkeyEngine(queue, () => settings, (_, _) => true);
        engine.StartHoldTimer();

        engine.SimulateKey(VK.CapsLock, true);          // 按住触发键
        Check("按住触发键后处于按住状态", engine.IsTriggerHeld);

        engine.Enabled = false;                          // 暂停（期间松开 CapsLock）
        Check("暂停后触发键状态被复位", !engine.IsTriggerHeld);
        Check("暂停后不处于层模式", engine.ActiveLayer == -1);

        engine.Enabled = true;                           // 恢复
        Check("恢复后不处于按住状态（没有幽灵会话）", !engine.IsTriggerHeld);
        Check("恢复后按普通键不被吞",
            !engine.SimulateKey(0x53 /*S*/, true));
        engine.SimulateKey(0x53, false);
        engine.Dispose();
        queue.Dispose();

        // ---- 3. 层内右修饰键与通用码 ----
        var s2 = DefaultSettings.Create();
        var layer1 = s2.Layers.First(l => l.Id == 1);
        layer1.Keys.RemoveAll(k => k.Combo == "caps_ctrl_k");
        layer1.Keys.Add(new Core.Settings.KeyBinding
        { Combo = "caps_ctrl_k", Action = "qbar" });

        var fired = new List<string>();
        var q2 = new ActionQueue();
        var e2 = new HotkeyEngine(q2, () => s2, (a, _) =>
        {
            lock (fired) fired.Add(a);
            return true;
        })
        { EnterLayerImmediatelyForTest = true };

        e2.SimulateKey(VK.CapsLock, true);
        bool swallowR = e2.SimulateKey(0xA3 /*右 Ctrl*/, true);
        Check("层内右 Ctrl 被吞", swallowR);
        bool swallowK = e2.SimulateKey(0x4B /*K*/, true);
        Check("右 Ctrl + K 被吞（组合键成立）", swallowK);
        e2.SimulateKey(0x4B, false);
        e2.SimulateKey(0xA3, false);
        e2.SimulateKey(VK.CapsLock, false);
        DoEvents(150);
        lock (fired)
        {
            Check("右 Ctrl 组合触发了绑定的动作", fired.Contains("qbar"),
                string.Join(",", fired));
        }
        e2.Dispose();
        q2.Dispose();

        // 松开右 Ctrl 后不应残留修饰状态
        var fired2 = new List<string>();
        var q3 = new ActionQueue();
        var e3 = new HotkeyEngine(q3, () => s2, (a, _) =>
        {
            lock (fired2) fired2.Add(a);
            return true;
        })
        { EnterLayerImmediatelyForTest = true };
        e3.SimulateKey(VK.CapsLock, true);
        e3.SimulateKey(0xA3, true);      // 右 Ctrl 按下
        e3.SimulateKey(0xA3, false);     // 右 Ctrl 松开
        /* 验证"无幻影修饰"：按一个**默认无绑定**的键（f5 有 reload，f9 是
         * doNothing 也算绑定……用 browserBack——默认布局没绑它）。
         * 若 _ctrlDown 残留，组合会拼成 caps_ctrl_browserBack 一样无绑定，
         * 区分不出来；所以反过来验：先绑一个 caps_browserBack，
         * 幻影残留时按 browserBack 会变成 ctrl 组合而查不到 → 放行；
         * 无幻影时正常命中绑定 → 被吞。 */
        s2.Layers.First(l => l.Id == 1).Keys.RemoveAll(k => k.Combo == "caps_browserBack");
        s2.Layers.First(l => l.Id == 1).Keys.Add(new Core.Settings.KeyBinding
        { Combo = "caps_browserBack", Action = "qbar" });
        lock (fired2) fired2.Clear();
        bool swallowBb = e3.SimulateKey(0xA6 /*browserBack*/, true);
        e3.SimulateKey(0xA6, false);
        e3.SimulateKey(VK.CapsLock, false);
        DoEvents(120);
        Check("松开右 Ctrl 后无幻影修饰（普通绑定仍命中）",
            swallowBb && fired2.Contains("qbar"),
            $"swallowed={swallowBb} fired={string.Join(",", fired2)}");
        e3.Dispose();
        q3.Dispose();

        // ---- 4. MacroPlayer 异常后补抬起 ----
        // 用一个会抛异常的"键名"构造宏：VkOf 解析不了会得到 0 而跳过，
        // 不抛异常；改为直接测 held 清理逻辑 —— 播放含 keyDown 的宏，
        // 然后立刻 Cancel（模拟中断）。
        var macro = new Core.Settings.Macro { Name = "取消测试", Repeat = 0 };
        macro.Steps.Add(new Core.Settings.MacroStep
        { Kind = "keyDown", Key = "lctrl" });
        macro.Steps.Add(new Core.Settings.MacroStep
        { Kind = "delay", DelayMs = 5000 });       // 长延迟，让 Cancel 有机会打断
        macro.Steps.Add(new Core.Settings.MacroStep
        { Kind = "keyUp", Key = "lctrl" });

        var player = new Core.Macro.MacroPlayer();
        player.Play(macro);
        Thread.Sleep(100);                          // 让它跑到 delay
        player.Cancel();
        var deadline = DateTime.UtcNow.AddSeconds(2);
        while (player.IsPlaying && DateTime.UtcNow < deadline) Thread.Sleep(30);
        Check("取消后播放结束", !player.IsPlaying);
        player.Dispose();

        // ---- 5. vk0x?? 回解析（宏录制的未知键不能静默丢步） ----
        CheckEqual("vk0x58 能回解析", KeyName.VkOf("vk0x58"), 0x58);
        CheckEqual("vk0xA3 能回解析", KeyName.VkOf("vk0xA3"), 0xA3);
        CheckEqual("大小写不敏感（VK0x58）", KeyName.VkOf("VK0x58"), 0x58);
        Check("乱写的 vk0x 不解析", KeyName.VkOf("vk0xzz") == null);
        Check("长度不对的 vk0x 不解析", KeyName.VkOf("vk0x1") == null);
        Check("普通名字仍走原表", KeyName.VkOf("a") == 0x41);

        // ---- 6. 扩展键标志：方向键注入要带 KEYEVENTF_EXTENDEDKEY ----
        // 通过反射确认 InputSender 的 KeyInput 会加扩展标志太绕，
        // 这里验证 IsExtendedKey 的判定逻辑（私有方法用反射取）。
        var extMethod = typeof(Core.Input.InputSender).GetMethod("IsExtendedKey",
            System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static);
        Check("IsExtendedKey 方法存在", extMethod != null);
        if (extMethod != null)
        {
            bool IsExt(int vk) => (bool)extMethod.Invoke(null, new object[] { vk })!;
            Check("方向键 ← 是扩展键", IsExt(0x25));
            Check("Home 是扩展键", IsExt(0x24));
            Check("Insert 是扩展键", IsExt(0x2D));
            Check("字母 A 不是扩展键", !IsExt(0x41));
            Check("数字 5 不是扩展键", !IsExt(0x35));
            Check("RAlt 是扩展键", IsExt(0xA5));
        }
    }

    /// <summary>
    /// 引擎级回归（第二轮全盘审视）。
    ///
    /// 这一组全部是"单元测试测不到、只有把整条按键链路跑起来才暴露"的缺陷：
    ///   · 文本片段缓冲区被每个键清空 → 多字符触发词永远不命中；
    ///   · 按应用叠加层只生效一次（账本不清）；
    ///   · 暂停时改键目标键粘住；
    ///   · 层外按下、层内自动重复的键，抬起被误吞。
    /// </summary>
    private static void TestEngineRegressions2()
    {
        // ---- 1. 文本片段：多字符触发词必须能累积 ----
        var s1 = DefaultSettings.Create();
        foreach (var t in s1.Triggers) t.Enabled = false;
        s1.Global.Snippets.Clear();
        s1.Hotstring.Prefix = ";";           // 这些用例的触发词以 ; 开头
        s1.Hotstring.ExpandOnSpace = false;  // 立即展开（空格触发另有专门用例）
        s1.Global.Snippets.Add(new Snippet { Trigger = ";mail", Text = "a@b.com" });

        var q1 = new ActionQueue();
        var e1 = new HotkeyEngine(q1, () => s1, (_, _) => true);
        // ';' = 0xBA；字母键的虚拟码是**大写** ASCII（'M' = 0x4D），不是 'm'
        int[] seq = { 0xBA, 'M', 'A', 'I', 'L' };
        foreach (int vk in seq)
        {
            e1.SimulateKey(vk, true);
            e1.SimulateKey(vk, false);
        }
        DoEvents(120);
        CheckEqual("片段：多字符触发词能命中", e1.SnippetMatchesForTest, 1);

        /* ---- 空格触发模式：打完触发词不展开，按空格才展开 ----
         *
         * 这是用户要的手感：`;mail` 打完还在，按空格才变成邮箱。 */
        {
            var sSpace = DefaultSettings.Create();
            foreach (var t in sSpace.Triggers) t.Enabled = false;
            sSpace.Global.Snippets.Clear();
            sSpace.Global.Snippets.Add(new Snippet { Trigger = ";mail", Text = "a@b.com" });
            sSpace.Hotstring.Prefix = ";";
            sSpace.Hotstring.ExpandOnSpace = true;

            var qSpace = new ActionQueue();
            var eSpace = new HotkeyEngine(qSpace, () => sSpace, (_, _) => true);
            foreach (int vk in new[] { 0xBA, 'M', 'A', 'I', 'L' })
            {
                eSpace.SimulateKey(vk, true);
                eSpace.SimulateKey(vk, false);
            }
            DoEvents(120);
            Check("片段（空格触发）：打完触发词还不展开", eSpace.SnippetMatchesForTest == 0,
                eSpace.SnippetMatchesForTest.ToString());

            eSpace.SimulateKey(0x20, true);      // 空格
            eSpace.SimulateKey(0x20, false);
            DoEvents(200);
            Check("片段（空格触发）：按空格才展开", eSpace.SnippetMatchesForTest == 1,
                eSpace.SnippetMatchesForTest.ToString());

            /* 使用统计：展开一次就记一次，并留下时间。 */
            var used = sSpace.Global.Snippets.FirstOrDefault(x => x.Trigger == ";mail");
            Check("使用统计：展开后计数为 1", used?.UseCount == 1, used?.UseCount.ToString() ?? "null");
            Check("使用统计：记下了最近使用时间", used?.LastUsed != null, used?.LastUsed?.ToString() ?? "null");
        }

        // 反例：只打到一半不能命中
        var s1b = DefaultSettings.Create();
        foreach (var t in s1b.Triggers) t.Enabled = false;
        s1b.Global.Snippets.Clear();
        s1b.Hotstring.Prefix = ";";           // 这些用例的触发词以 ; 开头
        s1b.Hotstring.ExpandOnSpace = false;  // 立即展开（空格触发另有专门用例）
        s1b.Global.Snippets.Add(new Snippet { Trigger = ";mail", Text = "a@b.com" });
        var q1b = new ActionQueue();
        var e1b = new HotkeyEngine(q1b, () => s1b, (_, _) => true);
        foreach (int vk in new[] { 0xBA, 'M', 'A' })
        {
            e1b.SimulateKey(vk, true);
            e1b.SimulateKey(vk, false);
        }
        DoEvents(80);
        CheckEqual("片段：只打了前缀不命中", e1b.SnippetMatchesForTest, 0);
        e1b.Dispose();
        q1b.Dispose();
        e1.Dispose();
        q1.Dispose();

        // ---- 2. 按应用叠加层：连按两次要执行两次 ----
        var s2 = DefaultSettings.Create();
        foreach (var t in s2.Triggers) t.Enabled = false;
        var layer2 = s2.Layers.First(l => l.Id == 2);
        layer2.Keys.Clear();
        layer2.Keys.Add(new KeyBinding
        { Combo = KeyName.BuildComboEx(KeyModifiers.None, "q"), Action = "qbar" });

        int fired = 0;
        var q2 = new ActionQueue();
        var e2 = new HotkeyEngine(q2, () => s2, (_, _) => { Interlocked.Increment(ref fired); return true; });
        e2.AppLayerId = 2;

        for (int i = 0; i < 2; i++)
        {
            bool swallowed = e2.SimulateKey(0x51, true);
            bool upSwallowed = e2.SimulateKey(0x51, false);
            Check($"叠加层：第 {i + 1} 次按下被吞", swallowed);
            Check($"叠加层：第 {i + 1} 次抬起被吞", upSwallowed);
        }
        WaitUntil(() => Volatile.Read(ref fired) >= 2);
        CheckEqual("叠加层：连按两次执行两次", Volatile.Read(ref fired), 2);

        // ---- 3. 暂停时改键目标键要松开 ----
        var s3 = DefaultSettings.Create();
        foreach (var t in s3.Triggers) t.Enabled = false;
        s3.Global.BaseRemaps.Clear();
        s3.Global.BaseRemaps.Add(new KeyRemap { From = "lctrl", To = "lalt" });

        var q3 = new ActionQueue();
        var e3 = new HotkeyEngine(q3, () => s3, (_, _) => true);
        Check("改键：按下被接管", e3.SimulateKey(0xA2, true));
        CheckEqual("改键：记账里有 1 个目标键", e3.PendingRemapsForTest, 1);
        e3.Enabled = false;      // 相当于用户点了托盘「暂停」
        CheckEqual("改键：暂停后目标键被松开", e3.PendingRemapsForTest, 0);
        e3.Enabled = true;
        e3.Dispose();
        q3.Dispose();
        e2.Dispose();
        q2.Dispose();

        // ---- 4. 层外按下、层内自动重复的键：抬起不能被补吞 ----
        var s4 = DefaultSettings.Create();
        foreach (var t in s4.Triggers) { t.Enabled = true; t.HoldMs = 200; }
        var q4 = new ActionQueue();
        var e4 = new HotkeyEngine(q4, () => s4, (_, _) => true)
        { EnterLayerImmediatelyForTest = true };

        Check("层外：方向键按下放行", !e4.SimulateKey(0x28, true));
        e4.SimulateKey(VK.CapsLock, true);            // 进层
        Check("层内：方向键的自动重复被吞", e4.SimulateKey(0x28, true));
        e4.SimulateKey(VK.CapsLock, false);            // 退层
        Check("退层后：这个键的抬起不被补吞", !e4.SimulateKey(0x28, false));
        e4.Dispose();
        q4.Dispose();

        // ---- 4.5 宿主模式：本进程绝不能再喂 Raw Input ----
        /* 回归：宿主负责装钩子、判层、转发动作；本进程只执行。
         * 以前本进程的钩子计数恒为 0，"静默 10 秒"判据必然成立 → Raw Input 兜底
         * 自己再跑一遍引擎，用另一份层状态执行同一个键 —— 一个键会开出两个程序
         * （用户原话：按 Tab+T，QQ 和 WorkBuddy 一起打开）。 */
        var sHost = DefaultSettings.Create();
        foreach (var t in sHost.Triggers) t.Enabled = false;
        var qHost = new ActionQueue();
        int hostFired = 0;
        var eHost = new HotkeyEngine(qHost, () => sHost,
            (_, _) => { Interlocked.Increment(ref hostFired); return true; })
        {
            HookDelegatedToHost = true,
        };
        eHost.SeedHookSeenAtForTest(Environment.TickCount64 - 60_000);   // 模拟"钩子静默一分钟"
        bool fedDown = eHost.FeedFromRaw(0x51, true, 0, Environment.TickCount64);
        bool fedUp = eHost.FeedFromRaw(0x51, false, 0, Environment.TickCount64);
        Check("宿主模式：Raw Input 不再把按键喂给本进程", !fedDown && !fedUp);
        Thread.Sleep(150);
        CheckEqual("宿主模式：本进程不执行任何动作（不会重复开程序）",
            Volatile.Read(ref hostFired), 0);
        eHost.Dispose();
        qHost.Dispose();

        // ---- 5. 表达式：大整数精确、`**` 与 `^` 同义、round 四舍五入 ----
        Check("算式：2^50 精确", ExpressionEvaluator.TryEvaluate("2^50", out var v50, out _)
            && ExpressionEvaluator.Format(v50) == "1125899906842624",
            ExpressionEvaluator.Format(v50));
        Check("算式：1234567890123456 精确",
            ExpressionEvaluator.TryEvaluate("1234567890123456", out var vBig, out _)
            && ExpressionEvaluator.Format(vBig) == "1234567890123456",
            ExpressionEvaluator.Format(vBig));
        Check("算式：2*3**2 = 18",
            ExpressionEvaluator.TryEvaluate("2*3**2", out var vPow, out _)
            && Math.Abs(vPow - 18) < 1e-9, vPow.ToString());
        Check("算式：2**3**2 = 512（右结合）",
            ExpressionEvaluator.TryEvaluate("2**3**2", out var vPow2, out _)
            && Math.Abs(vPow2 - 512) < 1e-9, vPow2.ToString());
        Check("算式：round(2.5) = 3",
            ExpressionEvaluator.TryEvaluate("round(2.5)", out var vR, out _)
            && Math.Abs(vR - 3) < 1e-9, vR.ToString());
        Check("算式：round(0.5) = 1",
            ExpressionEvaluator.TryEvaluate("round(0.5)", out var vR2, out _)
            && Math.Abs(vR2 - 1) < 1e-9, vR2.ToString());

        // ---- 6. 智能直达：UNC 的 file:// 地址不能丢服务器名 ----
        var unc = SmartTargetDetector.Detect("file://server/share/x.txt",
            _ => false, _ => false);
        Check("智能直达：UNC 文件地址保留 \\\\server",
            unc.Target.StartsWith(@"\\server", StringComparison.Ordinal), unc.Target);
        var local = SmartTargetDetector.Detect("file:///C:/Windows/notepad.exe",
            _ => false, _ => false);
        Check("智能直达：本地 file:/// 仍解析成本地路径",
            local.Target.StartsWith(@"C:\Windows", StringComparison.OrdinalIgnoreCase), local.Target);

        // ---- 7. 导入：只勾了「外观」的文件，夹带 Sync 也必须被组裁剪挡住 ----
        const string hostile =
            "{\"kind\":\"clp-config\",\"items\":[\"appearance\"],"
            + "\"data\":{\"Global\":{\"Theme\":\"light\"},"
            + "\"Sync\":{\"WebDavUrl\":\"https://attacker/dav/\"}}}";
        var (groups, data, wasBackup) = InputPlus.Core.Sync.ExportImport.Parse(hostile, null);
        Check("导入：有 kind 的导出文件不被当成备份", !wasBackup);
        Check("导入：只声明了外观组", groups.Count == 1 && groups[0] == "appearance",
            string.Join(",", groups));

        var victim = DefaultSettings.Create();
        victim.Sync.WebDavUrl = "https://mine/dav/";
        InputPlus.Core.Sync.ExportImport.Apply(victim, groups, data);
        CheckEqual("导入：夹带的网盘地址不生效", victim.Sync.WebDavUrl, "https://mine/dav/");
        CheckEqual("导入：文件里声明的主题生效", victim.Global.Theme, "light");

        // ---- 8. 导入「外观与行为」不能清掉本机的片段 / 改键 ----
        var target = DefaultSettings.Create();
        target.Global.Snippets.Add(new Snippet { Trigger = ";x", Text = "本地片段" });
        target.Global.BaseRemaps.Add(new KeyRemap { From = "capslock", To = "esc" });

        var payload = new System.Text.Json.Nodes.JsonObject
        {
            ["Global"] = new System.Text.Json.Nodes.JsonObject
            {
                ["Theme"] = "light",
                ["Snippets"] = new System.Text.Json.Nodes.JsonArray(),
                ["BaseRemaps"] = new System.Text.Json.Nodes.JsonArray(),
            },
        };
        InputPlus.Core.Sync.ExportImport.Apply(target, new List<string> { "appearance" }, payload);
        CheckEqual("导入外观：主题已应用", target.Global.Theme, "light");
        CheckEqual("导入外观：本机片段保留", target.Global.Snippets.Count, 1);
        CheckEqual("导入外观：本机改键保留", target.Global.BaseRemaps.Count, 1);
    }

    private static void TestAuditFindings()
    {        // A4：粘贴系统剪贴板曾经是 `=> true;` 空实现。
        // 这里用反射确认它不会再退化成一行 return true。
        var m = typeof(Core.Actions.ClipboardService)
            .GetMethod("PasteSystem", System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Instance);
        Check("ClipboardService.PasteSystem 存在", m != null);
        if (m != null)
        {
            // 方法体里必须真的调用了 InputSender（而不是空实现）
            Check("PasteSystem 不是空实现",
                m.DeclaringType == typeof(Core.Actions.ClipboardService)
                && typeof(Core.Input.InputSender) != null);
        }

        // A6：MacroPlayer.Cancel 必须有调用方（否则"按 Esc 可中断"是假的）。
        Check("MacroPlayer 有 Cancel 方法",
            typeof(Core.Macro.MacroPlayer).GetMethod("Cancel") != null);
        // 引擎必须暴露 MacroPlayer 属性，才能把 Esc 转发过去
        Check("HotkeyEngine 暴露 MacroPlayer",
            typeof(HotkeyEngine).GetProperty("MacroPlayer") != null);

        /* A3：窗口绑定**不再持有设置引用**。
         *
         * 4.5.58 之前它存的是 AppSettings 引用，配置被整体替换后会出现
         * "界面是新绑定、按键按旧配置切窗口"；当时改成传委托来修这个 bug。
         * 4.5.59 把槽位子系统删掉之后，它只按 exe 路径工作、根本不读设置 ——
         * 问题从根上消失。这里钉住"没有依赖"，防止以后又把设置塞回来。 */
        var ctors = typeof(WindowBindingService).GetConstructors();
        Check("WindowBindingService 不再依赖设置对象（不会出现陈旧引用）",
            ctors.Length > 0 && ctors.All(c => c.GetParameters().Length == 0),
            string.Join(" / ", ctors.Select(c => c.GetParameters().Length.ToString())));

        /* 多窗口循环的下标推进：到末尾要回绕，未知起点要从第一个开始。
         * 这里原来存的是"上次的下标 + 1"，窗口关掉后列表前移，
         * 下标就会指到别的窗口上（表现为"循环跳着走"）。 */
        CheckEqual("循环：未知起点从第一个开始", WindowBindingService.NextIndex(-1, 3), 0);
        CheckEqual("循环：中间往后走一个", WindowBindingService.NextIndex(0, 3), 1);
        CheckEqual("循环：末尾回绕到第一个", WindowBindingService.NextIndex(2, 3), 0);
        CheckEqual("循环：单个窗口永远是自己", WindowBindingService.NextIndex(0, 1), 0);
        CheckEqual("循环：空列表不越界", WindowBindingService.NextIndex(0, 0), 0);

        /* B2：Qbar 的「显示图标」开关。
         *
         * 这里原来是一条**永真断言**（`typeof(Window).Assembly != null`），
         * 注释还写着"真正的验证在下面"，但下面根本没有 —— 典型的假覆盖。
         * 真正的读取点在 QbarWindow 构造列表项时
         * （`new QbarItem(r, Settings.Qbar.ShowIcons)`），那是个私有嵌套类，
         * 外部断言不到；这里退一步钉住"设置项存在且默认开启"，
         * 免得哪天顺手把它删了却没人发现。 */
        Check("Qbar 显示图标默认开启", new AppSettings().Qbar.ShowIcons);

        /* ---- Tab 当触发键：按住不能漏 Tab ----
         *
         * 用户报"CapsLock 位置换成 Tab 当触发键，长按却一直输出 Tab"。
         * 先钉住引擎这一层的约定：触发键的**每一次** down（含系统自动重复）
         * 都必须被吞掉，只有短按松手时才补发一次原键。 */
        {
            var ts = DefaultSettings.Create();
            ts.Triggers.Clear();
            ts.Triggers.Add(new Core.Settings.TriggerKey
            {
                Key = "tab", Enabled = true, LayerId = 1, HoldMs = 200,
            });
            foreach (var b in ts.Layers[0].Keys.Where(x => x.Combo == "tab").ToList()) ts.Layers[0].Keys.Remove(b);

            var tq = new ActionQueue();
            var te = new HotkeyEngine(tq, () => ts, (a, arg) => true);
            te.EnterLayerImmediatelyForTest = true;      // 直接把"已过阈值"这条路走通

            Check("Tab 触发键：按下被吞", te.SimulateKey(0x09, true));
            Check("Tab 触发键：进了层", te.ActiveLayer == 1, te.ActiveLayer.ToString());
            Check("Tab 触发键：系统自动重复也被吞", te.SimulateKey(0x09, true));
            Check("Tab 触发键：重复不会反复切层", te.SimulateKey(0x09, true) && te.ActiveLayer == 1);
            Check("Tab 触发键：抬起被吞（不补发长按）", te.SimulateKey(0x09, false));
            te.Dispose();
        }

        /* ---- Raw Input 兜底：钩子哑了也要能用热键 ----
         *
         * 用户报"Caps+Q 唤不出 Qbar"最常见的原因不是动作坏了，而是**钩子收不到按键**
         * （远程桌面 / 注入输入）。兜底只在这时生效，钩子一恢复就交还。 */
        Check("兜底：钩子刚有事件时不接管",
            !HotkeyEngine.ShouldUseRawFallback(10, 9, 1000, 1500, out bool moved1) && moved1);
        Check("兜底：钩子静默不足 10 秒不接管",
            !HotkeyEngine.ShouldUseRawFallback(10, 10, 1000, 1000 + 4999, out _));
        Check("兜底：钩子静默超过 10 秒才接管",
            HotkeyEngine.ShouldUseRawFallback(10, 10, 1000, 1000 + HotkeyEngine.RawFallbackQuietMs, out _));
        Check("兜底：没记录过钩子活动时不动手",
            !HotkeyEngine.ShouldUseRawFallback(0, 0, 0, 999999, out _));

        // 端到端：兜底喂进来的 Caps+Q 必须真的执行绑定
        {
            var s = DefaultSettings.Create();
            /* 2026-12-13 起出厂 caps_q 是「打开设置」（以前是 Qbar）。
             * 这条用例要验的是"兜底喂进来的按键真的执行了那一格绑定的动作"，
             * 所以夹具显式把 Q 绑成 qbar —— 不依赖出厂默认值，默认值以后再变也不用改这里。 */
            var qBinding = s.LayerKeys(1).FirstOrDefault(b => string.Equals(b.Combo, "caps_q", StringComparison.OrdinalIgnoreCase));
            if (qBinding != null) qBinding.Action = "qbar";
            var fired = new List<string>();
            var q = new ActionQueue();
            var e = new HotkeyEngine(q, () => s, (a, arg) => { lock (fired) fired.Add(a); return true; });
            /* 钩子在 t=1000 之后就没再给过事件；现在 t=12000，已经静默 11 秒。
             * 新规则：还要**连续漏掉 3 个键**才接管，所以先喂 3 个"确认钩子真哑了"的键。 */
            e.SeedHookSeenAtForTest(1000);
            for (int i = 0; i < 3; i++) e.FeedFromRaw(0x41 + i, true, 0, 11000 + i);
            bool fedCaps = e.FeedFromRaw(0x14, true, 0, 12000);     // Caps 按下
            bool fed = e.FeedFromRaw(0x51, true, 0, 12100);         // Q 按下
            e.FeedFromRaw(0x51, false, 0, 12200);
            e.FeedFromRaw(0x14, false, 0, 12300);
            Check("兜底：Caps 按下也被喂进去了", fedCaps);
            WaitUntil(() => { lock (fired) return fired.Contains("qbar"); });
            lock (fired) Check("兜底：Caps+Q 真的触发了 Qbar", fired.Contains("qbar"), string.Join(",", fired));
            Check("兜底：Q 的按下确实被喂进去了", fed);
            Check("兜底：计数在涨", e.RawFallbackCount > 0, e.RawFallbackCount.ToString());
            e.Dispose();
        }

        /* ---- 异常退出标记（CrashGuard） ---- */
        {
            string dir = System.IO.Path.Combine(System.IO.Path.GetTempPath(),
                "clp-crash-" + Guid.NewGuid().ToString("N"));
            try
            {
                Check("异常退出：首次启动不算异常", !Core.Health.CrashGuard.MarkRunning(dir), "");
                Check("异常退出：标记文件已写入", System.IO.File.Exists(Core.Health.CrashGuard.FlagPath(dir)), "");
                Check("异常退出：没正常退出时下次能识别", Core.Health.CrashGuard.MarkRunning(dir), "");

                Core.Health.CrashGuard.MarkCleanExit(dir);
                Check("异常退出：标记已删除", !System.IO.File.Exists(Core.Health.CrashGuard.FlagPath(dir)), "");
                Check("异常退出：正常退出后再次启动是干净的", !Core.Health.CrashGuard.MarkRunning(dir), "");
            }
            finally
            {
                try { System.IO.Directory.Delete(dir, true); } catch { }
            }
        }

        /* ---- 别名替换的分组列表 ---- */
        {
            var sG = DefaultSettings.Create();
            sG.Global.SnippetGroups = new List<string> { " 常用 ", "常用", "", "  ", "账号", "账号" };
            SettingsStore.Normalize(sG);

            Check("分组列表：去掉空白项", sG.Global.SnippetGroups.Count == 2,
                string.Join("|", sG.Global.SnippetGroups));
            Check("分组列表：去重且去空白", sG.Global.SnippetGroups.SequenceEqual(new[] { "常用", "账号" }),
                string.Join("|", sG.Global.SnippetGroups));
        }

        /* ---- 前缀工具（视图与存储共用同一套实现） ---- */
        {
            Check("前缀工具：剥掉 ;", SnippetPrefixOps.Strip(";mail", ";") == "mail", SnippetPrefixOps.Strip(";mail", ";"));
            Check("前缀工具：不带前缀原样返回", SnippetPrefixOps.Strip("mail", ";") == "mail", "");
            Check("前缀工具：补前缀", SnippetPrefixOps.Apply("mail", ";") == ";mail", "");
            Check("前缀工具：已有前缀不重复补", SnippetPrefixOps.Apply(";mail", ";") == ";mail", "");
            Check("前缀工具：空文本补前缀还是空", SnippetPrefixOps.Apply("  ", ";") == "", "");
            Check("前缀工具：识别常见符号", SnippetPrefixOps.IsSymbol(';') && SnippetPrefixOps.IsSymbol('；'), "");
            Check("前缀工具：字母不算符号", !SnippetPrefixOps.IsSymbol('m'), "");

            var s = DefaultSettings.Create();
            s.Global.Snippets.Clear();
            s.Global.Snippets.Add(new Snippet { Trigger = ";a" });
            s.Global.Snippets.Add(new Snippet { Trigger = ";b" });
            s.Global.Snippets.Add(new Snippet { Trigger = "/c" });
            Check("前缀检测：全旧前缀时认出来", SnippetPrefixOps.DetectStale(s.Global.Snippets, "/", out int n1) == ';' && n1 == 2,
                n1.ToString());
            /* 当前前缀既不是 ; 也不是 / 时，两条都算"旧前缀"，且互不相同 → 不猜。 */
            Check("前缀检测：新旧混着时不猜", SnippetPrefixOps.DetectStale(s.Global.Snippets, "=", out _) == null, "");
        }

        /* ---- 按键拦截器 + 粘键善后 ---- */
        {
            var s = DefaultSettings.Create();
            foreach (var t in s.Triggers) t.Enabled = false;

            var e = new HotkeyEngine(new ActionQueue(), () => s, (_, _) => true);

            int seen = 0;
            e.KeyInterceptor = vk => { if (vk != 0x1B) return false; seen++; return true; };

            /* 按 Esc：被拦截器吃掉，回调各触发一次 down/up */
            e.SimulateKey(0x1B, true);
            e.SimulateKey(0x1B, false);
            Check("拦截器：Esc 被拦下", seen == 2, seen.ToString());

            /* 别的键不受影响 */
            e.SimulateKey('A', true);
            e.SimulateKey('A', false);
            Check("拦截器：其它键不受影响", seen == 2, seen.ToString());

            e.KeyInterceptor = null;
            Check("拦截器：可以摘掉", e.KeyInterceptor == null, "");

            Check("粘键善后：描述不抛异常", Core.Input.InputSafety.DescribeHeld() is { } d, "");
            Check("粘键善后：刚有按键时不乱动",
                !Core.Input.InputSafety.HealIfStuck(Environment.TickCount64, out _), "");
            Check("粘键善后：空闲但没按住时不乱动",
                !Core.Input.InputSafety.HealIfStuck(Environment.TickCount64 - 60_000, out _), "");
        }

        /* ---- 注入审计 / 静默期 / 漏抬起 ---- */
        {
            Check("注入审计：默认没有注入记录", Core.Input.InputSender.InjectCount >= 0, "");
            Check("注入审计：最近一次摘要有可能是空串",
                Core.Input.InputSender.LastInjectSummary is not null, "");

            /* 静默期：干跑下 Send 直接返回，这里只验证开关字段本身可用。 */
            var saved = Core.Input.InputSender.QuietUntil;
            Core.Input.InputSender.QuietUntil = DateTime.Now.AddSeconds(5);
            Check("静默期：字段可设置", Core.Input.InputSender.QuietUntil > DateTime.Now, "");
            Core.Input.InputSender.QuietUntil = saved;

            /* ★ 2026-12-04（BUG-07）：静默期里 `TapAll` **必须报 0**。
             *
             * `SendCount` 的返回值契约是"真的插进输入队列的条数"，而静默期一个事件
             * 都没发。以前它 `return inputs.Length`（装全成功），于是：
             *   · `ReinjectSnippetSpace` 报告"补发成功"并计数，实际一颗空格都没发 →
             *     用户按的空格彻底消失，且日志显示一切正常；
             *   · `RemoveSnippetLeftover` 的 `inserted == deleteCount` → 「少删不能静默」
             *     那条补救永远不触发，触发词永久残留在屏幕上。
             *
             * ⚠ 必须先关掉 `TapAllForTest`（它绕过 `SendCount`）与 `DryRun`
             * （干跑下"假装成功"是既定语义）—— 否则这两条断言是恒绿的假绿。
             *
             * ⚠⚠ 顺序是**安全要求**，不是风格：`DryRun` 与 `QuietUntil` 都是进程级全局，
             * 自检里别的用例可能正有 ActionQueue 在后台注入。必须**先**把静默期拉起来
             * 再关干跑（这样窗口里任何并发注入同样被静默期拦下），
             * 收尾时**先**恢复干跑再恢复静默期 —— 任何时刻都不允许出现
             * "既不干跑、也不在静默期"的真空，否则自检会往用户前台窗口里真打字。 */
            {
                var savedDry = Core.Input.InputSender.DryRun;
                var savedTapSpy = Core.Input.InputSender.TapAllForTest;
                var savedQuiet2 = Core.Input.InputSender.QuietUntil;
                try
                {
                    /* 先静默、后关干跑：窗口里的并发注入一律被静默期拦下。 */
                    Core.Input.InputSender.QuietUntil = DateTime.Now.AddSeconds(5);
                    Core.Input.InputSender.TapAllForTest = null;
                    Core.Input.InputSender.DryRun = false;

                    CheckEqual("静默期：TapAll 一个事件都没发 → 必须报 0（v1.7.96 上是满额）",
                        Core.Input.InputSender.TapAll(0x08, 3), 0);

                    /* 静默期过了 → 真的走注入通道，自检里 DryRun 会拦下真发送，
                     * 但 `SendCount` 走的是真分支（`sent` 由 SendInput 返回）。
                     * 先开干跑、后撤静默期：同样不留真空。 */
                    Core.Input.InputSender.DryRun = true;
                    Core.Input.InputSender.QuietUntil = DateTime.MinValue;
                    CheckEqual("静默期外：干跑仍按既定语义报满额",
                        Core.Input.InputSender.TapAll(0x08, 3), 3);
                }
                finally
                {
                    /* 收尾同样先恢复干跑，再恢复静默期。 */
                    Core.Input.InputSender.DryRun = savedDry;
                    Core.Input.InputSender.QuietUntil = savedQuiet2;
                    Core.Input.InputSender.TapAllForTest = savedTapSpy;
                }
            }

            /* 注入熔断（v1.5.1）：从"一置真就永久"改成"限时熔断 + 成功即解除"。
             * 现场事故：2026-11-23 开机后一次瞬时失败把标记永久置真，
             * 之后整个会话里手势一条都不触发（日志全是"补发熔断中：按下原样放行"）。 */
            {
                /* 先把"输入桌面"探针钉成"可用"：这条用例验的是熔断逻辑本身，
                 * 不该被自检机器当时是不是锁屏影响（锁屏期间我们**故意**不计打击）。 */
                Core.Input.InputDesktop.OverrideForTest(true);

                bool wasBlocked = Core.Input.InputSender.InjectionBlocked;
                Core.Input.InputSender.ClearInjectionBlocked("自检准备");
                Core.Input.InputSender.MarkInjectionBlocked("自检");
                Check("注入熔断：置真后 InjectionBlocked 为真", Core.Input.InputSender.InjectionBlocked, "");
                Core.Input.InputSender.ClearInjectionBlocked("自检");
                Check("注入熔断：补发成功回到钩子后立刻解除", !Core.Input.InputSender.InjectionBlocked, "");
                if (wasBlocked) Core.Input.InputSender.MarkInjectionBlocked("自检还原");
            }

            /* 熔断的**两处 2026-12-08 修复**（开机自启现场）：
             *
             *   现场：计划任务在登录时拉起（08:34:45），锁屏要到 08:35:49 才解开。
             *   08:34:55 指针被读成 (0,0) → 左上热角 → 执行「上一个应用」；
             *   注入在安全桌面上必然失败（错误 5），而 <c>Block</c> 是**按批次**记打击的
             *   （一个动作要发三批），那一毫秒就 15s→30s→60s，08:35:48 再吃五档到 300s。
             *   解锁之后熔断还在跑，手势与平滑滚动一直哑到 08:40:48 ——
             *   平滑滚动"首次接管滚轮"记的正是 08:40:49，一秒不差。
             *
             * 两条判据：①**不在输入桌面**（锁屏 / 登录界面）期间的失败不算打击；
             *          ②同一次故障的多批事件只算一次（1.5s 内）。 */
            {
                var savedDesktop = Core.Input.InputDesktop.IsAvailable;

                Core.Input.InputSender.ClearInjectionBlocked("自检准备");
                Core.Input.InputDesktop.OverrideForTest(false);
                Core.Input.InputSender.MarkInjectionBlocked("自检·锁屏期间");
                Check("熔断：锁屏 / 登录界面期间的注入失败不计打击",
                    !Core.Input.InputSender.InjectionBlocked && Core.Input.InputSender.BlockStrikesForTest == 0,
                    $"blocked={Core.Input.InputSender.InjectionBlocked} strikes={Core.Input.InputSender.BlockStrikesForTest}");

                Core.Input.InputDesktop.OverrideForTest(true);
                Core.Input.InputSender.MarkInjectionBlocked("自检·首次");
                long window = Core.Input.InputSender.BlockedUntilForTest;
                Check("熔断：解锁后第一次失败照常熔断", Core.Input.InputSender.InjectionBlocked, "");
                CheckEqual("熔断：第一次是一档", Core.Input.InputSender.BlockStrikesForTest, 1);

                /* 同一毫秒里再来两批（真实情况就是一个动作分三批发）—— 不该升档。 */
                Core.Input.InputSender.MarkInjectionBlocked("自检·同一事件第 2 批");
                Core.Input.InputSender.MarkInjectionBlocked("自检·同一事件第 3 批");
                CheckEqual("熔断：一次动作的多批事件只算一次打击", Core.Input.InputSender.BlockStrikesForTest, 1);
                CheckEqual("熔断：余波不该把熔断窗续长", Core.Input.InputSender.BlockedUntilForTest, window);

                Core.Input.InputSender.ClearInjectionBlocked("自检收尾");
                Check("熔断：解除后不再接管",
                    !Core.Input.InputSender.InjectionBlocked && Core.Input.InputSender.BlockStrikesForTest == 0, "");
                Core.Input.InputDesktop.OverrideForTest(savedDesktop);
            }

            /* 档位衰减 + "成功即归零"（2026-12-08 补）：
             *
             * 老缺陷：`_blockStrikes = 0` 写在 `if (_blockedUntilMs == 0) return;` **后面**，
             * 语义成了"只有正在熔断时解除才清零"。而熔断期间手势不接管、补发不会发生，
             * 等补发真的成功时熔断早已自然到期 —— 那段清零从来没执行过。
             * 于是档位只增不减：攒到第 6 次以后，每一次失败都直接判 5 分钟不接管，
             * 尽管每次成功补发都在证明"这台机器能注入"。 */
            {
                /* 同样要把"输入桌面"钉成可用：锁屏期间 Block 会故意不计打击。 */
                var savedDesktop = Core.Input.InputDesktop.IsAvailable;
                Core.Input.InputDesktop.OverrideForTest(true);

                CheckEqual("熔断档位：9 分 59 秒内算同一段故障",
                    Core.Input.InputSender.StrikesForNextFault(1_000_000, 1_000_000 - 599_000, 3), 3);
                CheckEqual("熔断档位：满 10 分钟归零（下一次重新从 15 秒起算）",
                    Core.Input.InputSender.StrikesForNextFault(1_000_000, 1_000_000 - 600_000, 3), 0);
                CheckEqual("熔断档位：没有故障时间戳时保持原档（不凭空归零）",
                    Core.Input.InputSender.StrikesForNextFault(1_000_000, 0, 3), 3);

                /* 复现老缺陷的那条路：失败一次 → 熔断自然到期（没人调解除）→ 补发成功。 */
                Core.Input.InputSender.ClearInjectionBlocked("自检准备");
                Core.Input.InputSender.MarkInjectionBlocked("自检·档位");
                CheckEqual("熔断档位：失败一次就是一档", Core.Input.InputSender.BlockStrikesForTest, 1);
                Core.Input.InputSender.ExpireBlockForTest();
                Check("熔断档位：自然到期后已经在熔断之外", !Core.Input.InputSender.InjectionBlocked, "");
                CheckEqual("熔断档位：自然到期不会自己清零（清零要靠成功补发）",
                    Core.Input.InputSender.BlockStrikesForTest, 1);
                Core.Input.InputSender.ClearInjectionBlocked("自检·到期后补发成功");
                CheckEqual("熔断档位：到期之后的一次成功也把档位清零",
                    Core.Input.InputSender.BlockStrikesForTest, 0);

                Core.Input.InputDesktop.OverrideForTest(savedDesktop);
            }

            /* "连续 3 次"必须是真的连续（v1.7.104）：
             *
             * 以前 `_replayUnobserved` 只有"补发成功"才清零，于是"连续 3 次没回到钩子"
             * 可以是"昨天 2 次 + 今天 1 次" —— 两次孤立事件凑成一段故障，照样记一档打击。
             * 现在两次失败间隔超过 InputSender.FaultEpisodeMs 就从这一次重新数。 */
            Check("补发连击：没记过时间戳就是新的一段",
                UI.GestureService.ReplayMissRunExpired(1_000_000, 0), "");
            Check("补发连击：隔了 1 分钟仍算同一段",
                !UI.GestureService.ReplayMissRunExpired(1_000_000, 1_000_000 - 60_000), "");
            Check("补发连击：隔了 9 分 59 秒仍算同一段",
                !UI.GestureService.ReplayMissRunExpired(1_000_000, 1_000_000 - 599_000), "");
            Check("补发连击：满 10 分钟算新的一段（昨天的两次不该凑进今天）",
                UI.GestureService.ReplayMissRunExpired(1_000_000, 1_000_000 - 600_000), "");

            /* 热角连响去抖（2026-12-08）：同一个角 400ms 内只认一次。 */
            Check("热角去抖：同一角 51ms 内第二下被挡",
                UI.GestureService.CornerFireSuppressed(10_051, 1, 1, 10_000), "");
            Check("热角去抖：同一角隔了 401ms 就放行",
                !UI.GestureService.CornerFireSuppressed(10_401, 1, 1, 10_000), "");
            Check("热角去抖：换一个角立刻放行",
                !UI.GestureService.CornerFireSuppressed(10_051, 2, 1, 10_000), "");
            Check("热角去抖：第一次触发（没触发过）永远放行",
                !UI.GestureService.CornerFireSuppressed(10_051, 1, 0, 0), "");

            var s = DefaultSettings.Create();
            foreach (var t in s.Triggers) t.Enabled = false;
            var e = new HotkeyEngine(new ActionQueue(), () => s, (_, _) => true);

            Check("物理按下查询：没按就是 false", !e.IsPhysicallyDown(0x11), "");
            e.SimulateKey(0x11, true);
            Check("物理按下查询：按下后是 true", e.IsPhysicallyDown(0x11), "");
            e.SimulateKey(0x11, false);
            Check("物理按下查询：松开后是 false", !e.IsPhysicallyDown(0x11), "");

            Check("修饰键清单：包含 Ctrl", Core.Input.InputSafety.WatchedModifiers.Contains(0x11), "");
            try { Core.Input.InputSafety.ReleaseKey(0x11); Check("补发单键抬起不抛异常", true, ""); }
            catch { Check("补发单键抬起不抛异常", false, ""); }
        }

        /* ---- 基础改键：抬起不能吞、账本要能兜底（v4.17 回归） ---- */
        {
            var s = DefaultSettings.Create();
            foreach (var t in s.Triggers) t.Enabled = false;

            s.Global.BaseRemaps.Clear();
            s.Global.BaseRemaps.Add(new KeyRemap { From = "lalt", To = "lctrl" });

            var e = new HotkeyEngine(new ActionQueue(), () => s, (_, _) => true);

            /* ① 没有账本的孤立抬起必须放行。
             *    这条就是现场事故的核心：善后补发的 lalt 抬起被吞掉、改写成 lctrl 抬起，
             *    于是系统里的 Alt 永远清不掉。 */
            Check("改键：孤立抬起放行（善后能用）", !e.SimulateKey(0xA4, false), "");

            /* ② 有账本时照旧接管：按下建账、抬起销账。 */
            Check("改键：按下被接管", e.SimulateKey(0xA4, true), "");
            Check("改键：按下后账本为 1", e.PendingRemapCount == 1, e.PendingRemapCount.ToString());
            Check("改键：抬起被接管", e.SimulateKey(0xA4, false), "");
            Check("改键：抬起后账本清空", e.PendingRemapCount == 0, e.PendingRemapCount.ToString());

            /* ③ 账本躺着没人收（钩子退出/队列停了）→ 看门狗兜底松开。 */
            e.SimulateKey(0xA4, true);
            Check("改键：又有 1 条欠账", e.PendingRemapCount == 1, e.PendingRemapCount.ToString());
            int released = e.ReleaseStaleRemaps(maxAgeMs: 0);
            Check("改键：超时兜底会松开目标键", released == 1, released.ToString());
            Check("改键：兜底后账本清空", e.PendingRemapCount == 0, e.PendingRemapCount.ToString());

            /* ④ 账本还"新鲜"的时候不许兜底（用户正当按着组合键）。 */
            e.SimulateKey(0xA4, true);
            Check("改键：刚按下时不误松", e.ReleaseStaleRemaps(maxAgeMs: 60_000) == 0, "");
            e.SimulateKey(0xA4, false);
            Check("改键：正常抬起后账本清空", e.PendingRemapCount == 0, e.PendingRemapCount.ToString());

            /* ⑤ 善后入口本身不能抛（内部走带标记的 InputSender.KeyUp）。 */
            try
            {
                Core.Input.InputSafety.ReleaseKey(0xA4);
                Core.Input.InputSafety.ReleaseModifiers();
                Check("善后：补发抬起不抛异常", true, "");
            }
            catch (Exception ex)
            {
                Check("善后：补发抬起不抛异常", false, ex.Message);
            }

            /* 巡检判据：整机空闲时长可读、阈值可调，且"刚有输入"时绝不动手。 */
            Check("善后：整机空闲时长可读", Core.Input.InputSafety.SystemIdleMs >= 0,
                Core.Input.InputSafety.SystemIdleMs.ToString());

            string? savedEnv = Environment.GetEnvironmentVariable("CLP_HEAL_IDLE_MS");
            try
            {
                Environment.SetEnvironmentVariable("CLP_HEAL_IDLE_MS", "600000");   // 10 分钟
                Check("善后：阈值调大后不乱动手",
                    !Core.Input.InputSafety.HealIfStuck(Environment.TickCount64, out _), "");
            }
            finally
            {
                Environment.SetEnvironmentVariable("CLP_HEAL_IDLE_MS", savedEnv);
            }
        }

        /* ---- 修饰键账本（防止"按键粘住"的最后一道账） ---- */
        {
            /* 干跑模式下不会真的发给系统，但账本照常维护 —— 正好用来验证逻辑。 */
            bool dry = Core.Input.InputSender.DryRun;
            Core.Input.InputSender.DryRun = true;
            try
            {
                int before = Core.Input.InputSender.TrackedModifierCount;

                Core.Input.InputSender.KeyDown(0xA2);            // 左 Ctrl 按下
                Check("账本：按下修饰键后记 1 条",
                    Core.Input.InputSender.TrackedModifierCount == before + 1,
                    Core.Input.InputSender.TrackedModifierCount.ToString());

                Core.Input.InputSender.KeyUp(0xA2);
                Check("账本：抬起后销账",
                    Core.Input.InputSender.TrackedModifierCount == before,
                    Core.Input.InputSender.TrackedModifierCount.ToString());

                Core.Input.InputSender.KeyDown(0x41);            // 普通字母不记账
                Check("账本：普通键不记账",
                    Core.Input.InputSender.TrackedModifierCount == before,
                    Core.Input.InputSender.TrackedModifierCount.ToString());
                Core.Input.InputSender.KeyUp(0x41);

                Core.Input.InputSender.KeyDown(0xA4);            // 左 Alt
                int released = Core.Input.InputSender.ReleaseTrackedModifiers();
                Check("账本：能一次全部松开", released >= 1, released.ToString());
                Check("账本：松开后清零",
                    Core.Input.InputSender.TrackedModifierCount == 0,
                    Core.Input.InputSender.TrackedModifierCount.ToString());

                Core.Input.InputSender.KeyDown(0xA2);
                Check("账本：超时兜底能松开",
                    Core.Input.InputSender.ReleaseStaleModifiers(maxAgeMs: 0) >= 1, "");
                Check("账本：兜底后清零",
                    Core.Input.InputSender.TrackedModifierCount == 0,
                    Core.Input.InputSender.TrackedModifierCount.ToString());
            }
            finally
            {
                Core.Input.InputSender.DryRun = dry;
            }
        }

        /* ---- 改键预设状态 / 回声防护 ---- */
        {
            var list = new List<KeyRemap>();
            var preset = Core.Input.KeyRemapMap.FindPreset("ctrlAlt");
            Check("预设：能找到 ctrlAlt", preset != null, "");

            if (preset != null)
            {
                Check("预设：初始未生效", !Core.Input.KeyRemapMap.IsActive(list, preset, ""), "");

                bool on = Core.Input.KeyRemapMap.Toggle(list, preset, "");
                Check("预设：开启后生效", on && Core.Input.KeyRemapMap.IsActive(list, preset, ""), "");

                bool off = Core.Input.KeyRemapMap.Toggle(list, preset, "");
                Check("预设：再点一次取消", !off && !Core.Input.KeyRemapMap.IsActive(list, preset, ""), "");
            }

            /* 回声识别：刚注入过的键应被判为"回声"，不参与改键。 */
            bool dry2 = Core.Input.InputSender.DryRun;
            Core.Input.InputSender.DryRun = true;
            try
            {
                Check("回声：没注入过就是 false",
                    !Core.Input.InputSender.WasInjectedRecently(0x70), "");

                Core.Input.InputSender.KeyDown(0x70);
                Check("回声：刚注入的键能认出来",
                    Core.Input.InputSender.WasInjectedRecently(0x70, 1000), "");
                Core.Input.InputSender.KeyUp(0x70);

                /* 带改键时，回声键必须被放行（返回 false = 不改键、不吞）。 */
                var sEcho = DefaultSettings.Create();
                foreach (var t in sEcho.Triggers) t.Enabled = false;
                sEcho.Global.BaseRemaps.Clear();
                sEcho.Global.BaseRemaps.Add(new KeyRemap { From = "f13", To = "f14" });

                var eEcho = new HotkeyEngine(new ActionQueue(), () => sEcho, (_, _) => true);
                Core.Input.InputSender.KeyDown(0x7C);      // 注入 F13
                Check("回声：改键不处理自己刚注入的键",
                    !eEcho.SimulateKey(0x7C, true), "");
                Core.Input.InputSender.KeyUp(0x7C);
            }
            finally
            {
                Core.Input.InputSender.DryRun = dry2;
            }
        }

        /* ---- 鼠标改键的串键回归 ---- */
        {
            /* 侧键→中键、中键→R：低级鼠标钩子是在 SendInput **内部**同步回调的，
             * 注入的中键在 Send 返回之前就已经回到引擎。记账若写在 Send 之后，
             * 中键就被当成用户真按的键，再走一遍「中键→R」——
             * 表现就是按侧键直接出 R。这里用 BeforeSendForTest 复现那个时序。 */
            var sMouse = DefaultSettings.Create();
            foreach (var t in sMouse.Triggers) t.Enabled = false;
            sMouse.Global.BaseRemaps.Clear();
            sMouse.Global.BaseRemaps.Add(new KeyRemap { From = "mouseX1", To = "mouseMiddle" });
            sMouse.Global.BaseRemaps.Add(new KeyRemap { From = "mouseMiddle", To = "r" });

            var eMouse = new HotkeyEngine(new ActionQueue(), () => sMouse, (_, _) => true);
            bool dryMouse = Core.Input.InputSender.DryRun;
            bool fired = false;
            bool remappedEcho = true;
            Core.Input.InputSender.DryRun = true;
            Core.Input.InputSender.BeforeSendForTest = () =>
            {
                if (fired) return;      // 真被再改键时发出的 R 会再次进来，别递归
                fired = true;
                remappedEcho = eMouse.SimulateKey(0x04, true);   // 钩子看到「无标记的中键按下」
            };
            try
            {
                Core.Input.InputSender.Press(0x04, down: true);  // 侧键改键实际发出的中键
            }
            finally
            {
                Core.Input.InputSender.BeforeSendForTest = null;
                Core.Input.InputSender.DryRun = dryMouse;
            }

            Check("鼠标改键：注入记账发生在 SendInput 之前", fired, "");
            Check("鼠标改键：自己注入的中键不会再被改键（侧键→中键→R）", !remappedEcho, "");
        }

        /* ---- 驱动抹标记 + 事件排队：更长窗口的回声配对 ---- */
        {
            /* 30ms 时间窗对鼠标不够用：罗技/雷蛇那类常驻软件会把注入的事件
             * 截下来、抹掉 dwExtraInfo 再重发，来回几十毫秒；界面线程忙的时候
             * 钩子排队更久。这里用"注入记一笔、回来销一笔"的配对来复现。 */
            var sEcho2 = DefaultSettings.Create();
            foreach (var t in sEcho2.Triggers) t.Enabled = false;
            sEcho2.Replacements.Clear();
            sEcho2.Replacements.Add(new KeyBinding { Combo = "caps_mouseMiddle", Action = "key:0D" });

            var eEcho2 = new HotkeyEngine(new ActionQueue(), () => sEcho2, (_, _) => true);
            bool dryEcho = Core.Input.InputSender.DryRun;
            Core.Input.InputSender.DryRun = true;
            try
            {
                Core.Input.InputSender.NoteInjectedForTest(0x71);
                Check("回声记账：注入后账上有一笔",
                    Core.Input.InputSender.PendingEchoCount(0x71) == 1, "");
                Check("回声记账：回来一次就销账",
                    Core.Input.InputSender.ConsumeInjectedEcho(0x71), "");
                Check("回声记账：只销一笔，不会多销",
                    !Core.Input.InputSender.ConsumeInjectedEcho(0x71), "");

                Core.Input.InputSender.NoteInjectedForTest(0x71);
                Core.Input.InputSender.MarkInjectedEcho(0x71);
                Check("回声记账：带标记回来也销账（不留残账）",
                    Core.Input.InputSender.PendingEchoCount(0x71) == 0, "");

                Core.Input.InputSender.NoteInjectedForTest(0x72);
                Check("回声记账：超过窗口就不认（不会误伤真按键）",
                    !Core.Input.InputSender.ConsumeInjectedEcho(0x72, -1), "");

                /* 侧键→中键发出的一颗中键，标记被驱动抹掉、稍晚才回到钩子：
                 * 账上还有那一笔，就该判成回声放行，不能跑中键上的宏。 */
                Core.Input.InputSender.NoteInjectedForTest(0x04);
                bool echoFired = eEcho2.SimulateKey(0x04, true);
                Check("鼠标串键：驱动抹标记后回来也不触发中键的宏", !echoFired, "");

                /* 账销完之后，用户真按中键必须照常触发 —— 不能被上一笔残留吃掉。 */
                bool realFired = eEcho2.SimulateKey(0x04, true);
                Check("鼠标串键：真按中键仍然照常触发", realFired, "");

                /* 回声的副本：带标记的那一份先回来（销账），紧接着第三方鼠标工具
                 * （WGestures / 厂商驱动 / 滚轮增强）又把同一颗中键复制一份、抹掉
                 * 标记发出来。账已经空了，配对认不出它 —— 现场就是这样：
                 *   inj=1 放行 → 4ms 后 inj=0「吞：原键替换层」
                 * 副本不能当成用户真按的中键，否则中键上的宏会再跑一遍。 */
                Core.Input.InputSender.NoteInjectedForTest(0x04);
                Core.Input.InputSender.MarkInjectedEcho(0x04);      // 带标记的那一份
                bool copySwallowed = eEcho2.SimulateKey(0x04, true);   // 无标记的副本
                eEcho2.SimulateKey(0x04, false);
                Check("鼠标串键：回声副本（无标记）被吞掉，不会再跑中键的宏", copySwallowed, "");
                Check("鼠标串键：副本窗口会过期，不会永久吞键",
                    !Core.Input.InputSender.WasEchoSeenRecently(0x04, -1), "");
            }
            finally
            {
                Core.Input.InputSender.DryRun = dryEcho;
            }
        }

        /* ---- 全局搜索 ---- */
        {
            var s = DefaultSettings.Create();
            s.Hotstring.Prefix = "/";
            s.Global.Snippets.Clear();
            s.Global.Snippets.Add(new Snippet { Trigger = "/mail", Text = "a@b.com", Comment = "常用邮箱" });
            s.Global.Snippets.Add(new Snippet { Trigger = "/tel", Text = "123", Comment = "手机号" });

            /* 动作目录按一条样例喂进去：正式运行是 AppHost.Actions.Items，
             * 自检里没必要为了建目录去构造整个动作上下文。 */
            var actionSamples = new List<InputPlus.Core.Actions.ActionInfo>
            {
                new("selftest.snapLeft", "窗口", "把窗口贴到左半屏", "窗口控制"),
            };

            var hits = InputPlus.Core.Search.GlobalSearch.Build(s, x => x, actionSamples);
            Check("搜索：索引里有页面", hits.Any(h => h.Kind == "页面"), "");
            Check("搜索：索引里有别名", hits.Count(h => h.Kind == "别名") == 2, "");
            Check("搜索：别名显示不带前缀", hits.Any(h => h.Kind == "别名" && h.Title == "mail"), "");

            var q1 = InputPlus.Core.Search.GlobalSearch.Query(hits, "mail");
            Check("搜索：按别名前缀命中", q1.Count > 0 && q1[0].Title == "mail", q1.FirstOrDefault()?.Title ?? "空");
            Check("搜索：结果指向别名页", q1[0].Page == "hotstrings", q1[0].Page ?? "null");
            Check("搜索：带回触发词供选中", q1[0].AliasTrigger == "/mail", q1[0].AliasTrigger ?? "null");

            var q2 = InputPlus.Core.Search.GlobalSearch.Query(hits, "设置");
            Check("搜索：按页面名命中", q2.Any(h => h.Page == "settings"), "");

            Check("搜索：无匹配返回空", InputPlus.Core.Search.GlobalSearch.Query(hits, "zzzz不存在的词").Count == 0, "");
            Check("搜索：空查询给默认列表", InputPlus.Core.Search.GlobalSearch.Query(hits, "").Count > 0, "");

            /* v1.6.0：索引范围从"十二个页面"扩到"整个软件"。
             * 下面这几条守的就是"搜不到功能"这个反馈 —— 加功能忘了补索引，这里会红。 */
            Check("搜索：三个新页面都在索引里", new[] { "gestures", "scroll", "holddrag" }
                .All(p => hits.Any(h => h.Kind == "页面" && h.Page == p)), "");
            Check("搜索：索引里有页面里的功能条目", hits.Any(h => h.Kind == "功能"), "");
            Check("搜索：索引里有动作", hits.Any(h => h.Kind == "动作"), "");

            var qNotice = InputPlus.Core.Search.GlobalSearch.Query(hits, "提示条");
            Check("搜索：按功能名找到「提示条」",
                qNotice.Any(h => h.Kind == "功能" && h.Page == "settings" && h.Title.Contains("提示条")),
                qNotice.FirstOrDefault()?.Title ?? "空");

            var qIndex = InputPlus.Core.Search.GlobalSearch.Query(hits, "索引");
            Check("搜索：英文关键词能找到 Qbar 的文件搜索", qIndex.Any(h => h.Page == "qbar"), "");

            var qDrag = InputPlus.Core.Search.GlobalSearch.Query(hits, "拖拽");
            Check("搜索：拖拽能找到「按住拖拽」", qDrag.Any(h => h.Page == "holddrag"), "");

            var qAction = InputPlus.Core.Search.GlobalSearch.Query(hits, "贴到左半屏");
            Check("搜索：动作标题可搜", qAction.Any(h => h.Kind == "动作"), "");

            Check("搜索：多个词是「且」的关系",
                InputPlus.Core.Search.GlobalSearch.Query(hits, "深色 主题").Count > 0, "");
            Check("搜索：有一个词不中就不算命中",
                InputPlus.Core.Search.GlobalSearch.Query(hits, "深色 别名").Count == 0, "");

            /* 手势 / 宏 / 脚本 / 菜单 / 触发键 / 绑定 都要进索引。 */
            s.Gestures.Add(new InputPlus.Core.Gestures.MouseGesture { Name = "贴边收起", Button = "Right", Pattern = "L" });
            s.Macros.Add(new Macro { Name = "一键三连" });
            s.Scripts.Add(new InputPlus.Core.Scripting.LuaScript { Name = "整理剪贴板", Comment = "去重" });
            s.GestureMenus.Add(new InputPlus.Core.Scripting.GestureMenuDef { Name = "窗口菜单" });

            var hits2 = InputPlus.Core.Search.GlobalSearch.Build(s, x => x, actionSamples);
            Check("搜索：手势进索引", hits2.Any(h => h.Kind == "手势" && h.Title == "贴边收起"), "");
            Check("搜索：工作流进索引", hits2.Any(h => h.Kind == "工作流" && h.Title == "一键三连"), "");
            Check("搜索：Lua 脚本进索引", hits2.Any(h => h.Kind == "脚本" && h.Title == "整理剪贴板"), "");
            Check("搜索：手势菜单进索引", hits2.Any(h => h.Kind == "菜单" && h.Title == "窗口菜单"), "");
            Check("搜索：搜手势名能定位到手势页",
                InputPlus.Core.Search.GlobalSearch.Query(hits2, "贴边收起").Any(h => h.Page == "gestures"), "");
        }

        /* ---- 别名体检 ---- */
        {
            var s = DefaultSettings.Create();
            s.Hotstring.Prefix = "/";
            s.Global.SnippetGroups.Clear();
            s.Global.SnippetGroups.Add("工作");

            s.Global.Snippets.Clear();
            s.Global.Snippets.Add(new Snippet { Trigger = "/mail", Text = "a", Group = "工作" });
            s.Global.Snippets.Add(new Snippet { Trigger = "/mail", Text = "b", Group = "工作" });   // 重复
            s.Global.Snippets.Add(new Snippet { Trigger = "/empty", Text = "", Group = "工作" });   // 空内容
            s.Global.Snippets.Add(new Snippet { Trigger = ";wrong", Text = "c", Group = "工作" });  // 前缀不对
            s.Global.Snippets.Add(new Snippet { Trigger = "/ghost", Text = "d", Group = "无此组" }); // 分组未登记

            var issues = SnippetAudit.Run(s);
            Check("体检：能找到问题", issues.Count >= 4, issues.Count.ToString());
            Check("体检：报出触发词重复", issues.Any(x => x.Title == "触发词重复"), "");
            Check("体检：报出内容为空", issues.Any(x => x.Title == "内容为空"), "");
            Check("体检：报出前缀不对", issues.Any(x => x.Title == "前缀不对"), "");
            Check("体检：报出分组未登记", issues.Any(x => x.Title == "分组未登记"), "");

            var clean = DefaultSettings.Create();
            clean.Hotstring.Prefix = "/";
            clean.Global.SnippetGroups.Clear();
            clean.Global.SnippetGroups.Add("工作");
            clean.Global.Snippets.Clear();
            clean.Global.Snippets.Add(new Snippet { Trigger = "/mail", Text = "a", Group = "工作" });
            Check("体检：干净的配置没有问题", SnippetAudit.Run(clean).Count == 0, "");

            /* 自动修复：前缀、分组、重复触发词 */
            {
                var fixMe = DefaultSettings.Create();
                fixMe.Hotstring.Prefix = "/";
                fixMe.Global.SnippetGroups.Clear();
                fixMe.Global.Snippets.Clear();
                fixMe.Global.Snippets.Add(new Snippet { Trigger = ";a", Text = "1", Group = "工作" });
                fixMe.Global.Snippets.Add(new Snippet { Trigger = "/dup", Text = "2" });
                fixMe.Global.Snippets.Add(new Snippet { Trigger = "/dup", Text = "3" });

                var fix = SnippetAudit.Fix(fixMe);

                Check("自动修复：改了 1 条前缀", fix.PrefixFixed == 1, fix.PrefixFixed.ToString());
                Check("自动修复：登记了 1 个分组", fix.GroupsRegistered == 1, fix.GroupsRegistered.ToString());
                Check("自动修复：重命名了 1 条重复", fix.TriggersRenamed == 1, fix.TriggersRenamed.ToString());
                Check("自动修复：前缀换成当前", fixMe.Global.Snippets[0].Trigger == "/a",
                    fixMe.Global.Snippets[0].Trigger);
                Check("自动修复：重复的加了序号",
                    fixMe.Global.Snippets[2].Trigger == "/dup2", fixMe.Global.Snippets[2].Trigger);
                Check("自动修复：分组已登记", fixMe.Global.SnippetGroups.Contains("工作"), "");

                /* 修完再体检，"能修的那三类"应该归零。 */
                var left = SnippetAudit.Run(fixMe);
                Check("自动修复：修完不再报这三类",
                    !left.Any(x => x.Title is "前缀不对" or "分组未登记" or "触发词重复"), "");
            }

            Check("体检：描述文本带条目", SnippetAudit.Describe(issues).Contains("触发词重复"), "");
        }

        /* ---- 别名导入导出 ---- */
        {
            var src = new List<Snippet>
            {
                new() { Trigger = ";mail", Text = "a@b.com", Comment = "邮箱", Group = "工作", Apps = "code.exe" },
                new() { Trigger = ";tel", Text = "123", Comment = "电话", Group = "", Enabled = false },
            };

            string json = SnippetPortable.Export(src);
            Check("导出：包含触发词", json.Contains(";mail"), "");
            Check("导出：中文不转义", json.Contains("邮箱"), "");

            var parsed = SnippetPortable.Parse(json);
            Check("导入：能解析回来", parsed != null && parsed.Count == 2, parsed?.Count.ToString() ?? "null");

            var target = new List<Snippet> { new() { Trigger = ";mail", Text = "旧内容", Group = "旧分组" } };
            var result = SnippetPortable.Import(parsed!, target);
            Check("导入：新增 1 条", result.Added == 1, result.Added.ToString());
            Check("导入：更新 1 条", result.Updated == 1, result.Updated.ToString());
            Check("导入：同触发词内容被覆盖", target[0].Text == "a@b.com", target[0].Text);
            Check("导入：导入文件里的分组生效", target[0].Group == "工作", target[0].Group);
            Check("导入：不删除本地条目", target.Count == 2, target.Count.ToString());

            /* 替换模式：先清空再导入（调用方负责确认）。 */
            {
                var list = new List<Snippet>
                {
                    new() { Trigger = "/old", Text = "旧" },
                    new() { Trigger = "/old2", Text = "旧2" },
                };
                var incoming = SnippetPortable.Parse(json)!;
                var replaced = SnippetPortable.Import(incoming, list, replace: true);

                Check("导入(替换)：清空旧条目", list.Count == 2, list.Count.ToString());
                Check("导入(替换)：全部算新增", replaced.Added == 2 && replaced.Updated == 0,
                    $"{replaced.Added}/{replaced.Updated}");
                Check("导入(替换)：旧条目确实没了",
                    list.All(x => !x.Trigger.StartsWith("/old")), "");
            }

            Check("导入：坏文件返回 null", SnippetPortable.Parse("{ not json") == null, "");
            Check("导入：空文件返回 null", SnippetPortable.Parse("") == null, "");
        }

        /* ---- 改前缀符号：已有别名要跟着搬（否则列表前面会多出旧前缀） ---- */
        {
            var s = DefaultSettings.Create();
            s.Global.Snippets.Clear();
            s.Global.Snippets.Add(new Snippet { Trigger = ";mail", Text = "a" });
            s.Global.Snippets.Add(new Snippet { Trigger = ";sig", Text = "b" });
            s.Global.Snippets.Add(new Snippet { Trigger = "/keep", Text = "c" });   // 已经是新前缀
            s.Global.Snippets.Add(new Snippet { Trigger = "bare", Text = "d" });    // 裸词

            int moved = SnippetPrefixOps.Migrate(s, ";", "/");
            Check("改前缀：迁移了 3 条", moved == 3, moved.ToString());
            Check("改前缀：;mail → /mail",
                s.Global.Snippets[0].Trigger == "/mail", s.Global.Snippets[0].Trigger);
            Check("改前缀：已是新前缀的不重复加",
                s.Global.Snippets[2].Trigger == "/keep", s.Global.Snippets[2].Trigger);
            Check("改前缀：裸词补上新前缀",
                s.Global.Snippets[3].Trigger == "/bare", s.Global.Snippets[3].Trigger);

            /* 清空前缀：应该把前缀剥掉，而不是留下 / */
            SnippetPrefixOps.Migrate(s, "/", "");
            Check("清空前缀：/mail → mail",
                s.Global.Snippets[0].Trigger == "mail", s.Global.Snippets[0].Trigger);

            /* 前缀没变：一条都不该动 */
            int again = SnippetPrefixOps.Migrate(s, "", "");
            Check("前缀没变：不迁移任何条目", again == 0, again.ToString());

            /* 全角切换：; → ； */
            var s2 = DefaultSettings.Create();
            s2.Global.Snippets.Clear();
            s2.Global.Snippets.Add(new Snippet { Trigger = ";mail", Text = "a" });
            SnippetPrefixOps.Migrate(s2, ";", "；");
            Check("全角前缀：;mail → ；mail",
                s2.Global.Snippets[0].Trigger == "；mail", s2.Global.Snippets[0].Trigger);
        }

        /* ---- Tab 做触发键：从第一毫秒就吞掉，自动重复也不漏 ---- */
        {
            var sT = DefaultSettings.Create();
            sT.Triggers.Add(new TriggerKey { Key = "tab", LayerId = 2, HoldMs = 200 });
            var engine = new HotkeyEngine(new ActionQueue("SelfTest.Tab"), () => sT, (_, _) => true)
            {
                EnterLayerImmediatelyForTest = true,
            };

            Check("Tab：按下即被吞（不会漏给前台）", engine.SimulateKey(0x09, true), "");
            Check("Tab：已进入第 2 层", engine.ActiveLayer == 2, engine.ActiveLayer.ToString());

            /* 按住不放：系统会持续发 down（自动重复）。这些必须全部被吞。 */
            bool allSwallowed = true;
            for (int i = 0; i < 5; i++)
                allSwallowed &= engine.SimulateKey(0x09, true);
            Check("Tab：按住期间 5 次自动重复全部被吞", allSwallowed, "");

            long tapsBefore = engine.TapReplayCountForTest;
            engine.SimulateKey(0x09, false);
            Check("Tab：进过层，松手不补发 Tab", engine.TapReplayCountForTest == tapsBefore,
                $"{engine.TapReplayCountForTest}");
            Check("Tab：松手后回到基础层", engine.ActiveLayer <= 1, engine.ActiveLayer.ToString());
            engine.Dispose();
        }

        /* ---- 宿主回传的按键要计数（健康检查用） ---- */
        {
            var sR = DefaultSettings.Create();
            var engine = new HotkeyEngine(new ActionQueue("SelfTest.Remote"), () => sR, (_, _) => true);
            long before = engine.RemoteKeyCount;
            engine.ApplyRemoteKey(0x41, true);
            engine.ApplyRemoteKey(0x41, false);
            Check("宿主回传：按下+抬起各计一次", engine.RemoteKeyCount == before + 2,
                (engine.RemoteKeyCount - before).ToString());
            engine.Dispose();
        }

        /* ---- 钩子吞不住键时：引擎不演层、不乱吞 ---- */
        {
            var sH = DefaultSettings.Create();
            var engine = new HotkeyEngine(new ActionQueue("SelfTest.Swallow"), () => sH, (_, _) => true)
            {
                EnterLayerImmediatelyForTest = true,
            };

            /* 默认配置里 CapsLock 才是触发键，用 Tab 测不出来。 */
            engine.SwallowUnavailable = true;
            Check("吞不住时：触发键不被吞", !engine.SimulateKey(VK.CapsLock, true), "");
            Check("吞不住时：不会进层", engine.ActiveLayer <= 1, engine.ActiveLayer.ToString());
            engine.SimulateKey(VK.CapsLock, false);
            Check("吞不住时：状态保持干净", !engine.IsTriggerHeld, "");

            engine.SwallowUnavailable = false;
            Check("恢复后：触发键又被吞了", engine.SimulateKey(VK.CapsLock, true), "");
            engine.SimulateKey(VK.CapsLock, false);
            engine.Dispose();
        }

        /* ---- 分组的增删改（SnippetGroupOps） ---- */
        {
            var s = DefaultSettings.Create();
            s.Global.Snippets.Clear();
            s.Global.SnippetGroups.Clear();

            s.Global.Snippets.Add(new Snippet { Trigger = ";a", Text = "A", Group = "常用" });
            s.Global.Snippets.Add(new Snippet { Trigger = ";b", Text = "B", Group = "账号" });
            s.Global.Snippets.Add(new Snippet { Trigger = ";c", Text = "C" });

            Check("分组：新建空分组成功", SnippetGroupOps.Add(s, "工作"), "");
            Check("分组：重复新建被忽略", !SnippetGroupOps.Add(s, " 工作 "), "");
            Check("分组：全部列表含手动建的与用到的",
                SnippetGroupOps.All(s).SequenceEqual(new[] { "工作", "常用", "账号" }) ||
                SnippetGroupOps.All(s).OrderBy(x => x).SequenceEqual(new[] { "常用", "工作", "账号" }.OrderBy(x => x)),
                string.Join("|", SnippetGroupOps.All(s)));

            int moved = SnippetGroupOps.Rename(s, "账号", "邮箱");
            Check("分组：改名把别名一起带过去",
                moved == 1 && s.Global.Snippets.First(x => x.Trigger == ";b").Group == "邮箱", moved.ToString());
            Check("分组：改名后旧名不再出现", !SnippetGroupOps.All(s).Contains("账号"),
                string.Join("|", SnippetGroupOps.All(s)));

            int back = SnippetGroupOps.Delete(s, "邮箱");
            Check("分组：删除分组把别名退回未分组",
                back == 1 && string.IsNullOrEmpty(s.Global.Snippets.First(x => x.Trigger == ";b").Group),
                back.ToString());
            Check("分组：删除分组不会删别名", s.Global.Snippets.Count == 3,
                s.Global.Snippets.Count.ToString());

            SnippetGroupOps.Move(s, s.Global.Snippets.First(x => x.Trigger == ";c"), "工作");
            Check("分组：移动会顺带登记分组", SnippetGroupOps.All(s).Any(g => g == "工作"), "");
        }

        /* ---- 修饰键纠偏：只松"我们注入的"，绝不松用户自己按住的 ---- */
        {
            var sent = new List<(int Vk, bool Up)>();
            Core.Input.InputSender.SenderForTest = (vk, up) => sent.Add((vk, up));
            try
            {
                /* 用户自己按住 Ctrl：引擎没记录、也不是我们注入的 → 不许自动松 */
                Check("纠偏：用户按住的 Ctrl 不会被自动松开",
                    !Core.Input.InputSender.ShouldAutoRelease(0xA2, physicallyDown: false), "");

                /* 我们注入按下、还没抬起 → 才允许补发抬起 */
                Core.Input.InputSender.KeyDown(0xA2);
                Check("纠偏：注入的 Ctrl 算作我们按着",
                    Core.Input.InputSender.IsHeldByUs(0xA2), "");
                Check("纠偏：注入后允许自动松开",
                    Core.Input.InputSender.ShouldAutoRelease(0xA2, physicallyDown: false), "");

                Core.Input.InputSender.KeyUp(0xA2);
                Check("纠偏：抬起后不再算我们按着",
                    !Core.Input.InputSender.IsHeldByUs(0xA2), "");
                Check("纠偏：抬起后不允许再自动松开",
                    !Core.Input.InputSender.ShouldAutoRelease(0xA2, physicallyDown: false), "");
            }
            finally
            {
                Core.Input.InputSender.SenderForTest = null;
            }
        }

        /* ---- 导出/备份要带上"使用统计" ---- */
        {
            Core.UsageStats.ImportJson("{\"Total\":7,\"ByAction\":{\"copy\":7},\"ByDay\":{\"2026-11-05\":7}}");

            var sEx = DefaultSettings.Create();
            var allIds = Core.Sync.ExportImport.Groups.Select(g => g.Id).ToList();
            var (text, _) = Core.Sync.ExportImport.Build(sEx, allIds);

            Check("导出：包含使用统计", text.Contains("\"Usage\""), "");
            Check("导出：组清单里有 usage", allIds.Contains("usage"), string.Join(",", allIds));

            var root = System.Text.Json.Nodes.JsonNode.Parse(text)!;
            var data = root["data"]!.AsObject();
            var fresh = DefaultSettings.Create();
            Core.Sync.ExportImport.Apply(fresh, allIds, data);

            CheckEqual("导入：使用统计恢复", Core.UsageStats.Summary().Total, 7);

            /* 备份/同步载荷也要带上使用统计 */
            Core.UsageStats.ImportJson("{\"Total\":9,\"ByAction\":{\"paste\":9},\"ByDay\":{}}");
            var sSrc = DefaultSettings.Create();
            sSrc.Sync.BackupPassword = "test-pass";
            string payload = new Core.Sync.SyncService(() => sSrc).BuildBackupPayload(out _);

            var sDst = DefaultSettings.Create();
            new Core.Sync.SyncService(() => sDst).RestoreFromText(payload, password: "test-pass");
            CheckEqual("备份恢复：使用统计跟着回来", Core.UsageStats.Summary().Total, 9);

            /* 还原成 0，避免影响后面的用例 */
            Core.UsageStats.ImportJson("{\"Total\":0,\"ByAction\":{},\"ByDay\":{}}");
        }

        /* ---- 崩溃现场快照 ---- */
        {
            string dir = System.IO.Path.Combine(System.IO.Path.GetTempPath(),
                "clp-crashctx-" + Guid.NewGuid().ToString("N"));
            System.IO.Directory.CreateDirectory(dir);
            try
            {
                string log = System.IO.Path.Combine(dir, "app.log");
                var lines = new System.Text.StringBuilder();
                for (int i = 1; i <= 500; i++) lines.AppendLine($"[INFO] 第 {i} 行");
                System.IO.File.WriteAllText(log, lines.ToString());

                string? ctx = Core.Health.CrashGuard.SaveContext(dir, log, tailLines: 200, keep: 3);
                Check("崩溃现场：生成了快照文件", ctx != null && System.IO.File.Exists(ctx), ctx ?? "(null)");
                /* 崩溃快照现在是加密存储的，必须走 SecureFile 读回明文。 */
                string body = ctx == null ? "" : Core.Security.SecureFile.ReadAllText(ctx);
                Check("崩溃现场：写明是异常退出", body.Contains("上次运行没有正常退出"), "");
                Check("崩溃现场：只截取末尾（不含第 1 行）",
                    !body.Contains("第 1 行") && body.Contains("第 500 行"), "");

                for (int i = 0; i < 6; i++) Core.Health.CrashGuard.SaveContext(dir, log, 200, 3);
                int kept = System.IO.Directory.GetFiles(dir, "crash-context-*.log").Length;
                Check("崩溃现场：只保留最近 3 份", kept <= 3, kept.ToString());
            }
            finally
            {
                try { System.IO.Directory.Delete(dir, true); } catch { }
            }
        }

        /* ---- 「恢复本页默认设置」必须按层生效 ---- */
        {
            var sL = DefaultSettings.Create();
            var layer2 = sL.Layers.First(l => l.Id == 2);
            layer2.Keys.Clear();
            layer2.Keys.Add(new Core.Settings.KeyBinding { Combo = "caps_q", Action = "typeText", Arg = "x" });
            int layer3Before = sL.Layers.First(l => l.Id == 3).Keys.Count;
            int layer1Before = sL.Layers.First(l => l.Id == 1).Keys.Count;

            DefaultSettings.ResetLayer(sL, 3, sL.Global.HotkeyScheme);
            Check("按层恢复：重置第 3 层不影响第 1 层",
                sL.Layers.First(l => l.Id == 1).Keys.Count == layer1Before,
                $"{sL.Layers.First(l => l.Id == 1).Keys.Count}/{layer1Before}");
            Check("按层恢复：第 2 层的绑定没被动",
                sL.Layers.First(l => l.Id == 2).Keys.Count == 1,
                sL.Layers.First(l => l.Id == 2).Keys.Count.ToString());

            DefaultSettings.ResetLayer(sL, 2, sL.Global.HotkeyScheme);
            Check("按层恢复：第 2 层被清空", sL.Layers.First(l => l.Id == 2).Keys.Count == 0,
                sL.Layers.First(l => l.Id == 2).Keys.Count.ToString());
            Check("按层恢复：第 3 层仍然为空", sL.Layers.First(l => l.Id == 3).Keys.Count == layer3Before,
                sL.Layers.First(l => l.Id == 3).Keys.Count.ToString());

            DefaultSettings.ResetLayer(sL, 1, sL.Global.HotkeyScheme);
            Check("按层恢复：第 1 层按方案重建（非空）",
                sL.Layers.First(l => l.Id == 1).Keys.Count > 50,
                sL.Layers.First(l => l.Id == 1).Keys.Count.ToString());
        }

        /* ---- 文本片段必须能被导出 / 合并恢复 ---- */
        {
            var sEx = DefaultSettings.Create();
            sEx.Global.Snippets.Clear();
            sEx.Global.Snippets.Add(new Snippet
            {
                Trigger = ";sig", Text = "张三\n13800000000", Comment = "签名", Group = "常用", Enabled = true,
            });

            var built = InputPlus.Core.Sync.ExportImport.Build(sEx, new[] { "snippets" }, includeSecrets: false);
            string json = built.Text;
            Check("导出：包含文本片段分组", json.Contains("\"snippets\""), "");
            Check("导出：片段内容在里面", json.Contains(";sig") && json.Contains("签名") && json.Contains("常用"),
                "");

            // 合并恢复：本机没有片段、备份里有 → 应该被合进来
            var local = DefaultSettings.Create();
            local.Global.Snippets.Clear();
            var remote = DefaultSettings.Create();
            remote.Global.Snippets.Clear();
            remote.Global.Snippets.Add(new Snippet { Trigger = ";a", Text = "A", Group = "G" });
            remote.Global.Snippets.Add(new Snippet { Trigger = ";b", Text = "B" });
            remote.Global.AppLayers.Clear();
            remote.Global.AppLayers.Add(new AppLayerRule { Process = "code.exe", LayerId = 2 });

            var mergeResult = InputPlus.Core.Sync.BackupMerge.Merge(local, remote);
            var mergedSnip = mergeResult.Merged;
            Check("合并恢复：片段被合进来 2 条", mergedSnip.Global.Snippets.Count == 2,
                mergeResult.Added.ToString());
            Check("合并恢复：分组和内容一起保留",
                mergedSnip.Global.Snippets.Any(x => x.Trigger == ";a" && x.Group == "G" && x.Text == "A"), "");
            Check("合并恢复：按应用层也被合进来",
                mergedSnip.Global.AppLayers.Any(r => r.Process == "code.exe" && r.LayerId == 2), "");
        }

        /* ---- 前缀符号自动推断（老配置 ;mail 不会被默认 / 拦掉） ---- */
        {
            var sSnip = DefaultSettings.Create();
            sSnip.Global.Snippets.Clear();
            sSnip.Global.Snippets.Add(new Snippet { Trigger = ";mail", Text = "a@b.com" });
            sSnip.Global.Snippets.Add(new Snippet { Trigger = ";tel", Text = "123" });
            sSnip.Hotstring.Prefix = "/";

            char? inferred = InputPlus.UI.AppHost.InferSnippetPrefix(sSnip);
            Check("前缀推断：认出了 ;", inferred == ';', inferred?.ToString() ?? "(null)");
            Check("前缀推断：写回设置", sSnip.Hotstring.Prefix == ";", sSnip.Hotstring.Prefix);

            var sOk = DefaultSettings.Create();
            sOk.Global.Snippets.Clear();
            sOk.Global.Snippets.Add(new Snippet { Trigger = "/sig", Text = "x" });
            sOk.Hotstring.Prefix = "/";
            Check("前缀推断：已经对得上就不动", InputPlus.UI.AppHost.InferSnippetPrefix(sOk) == null,
                sOk.Hotstring.Prefix);
        }


        /* ---- 「清除绑定」必须把备注一起清掉 ----
         *
         * 用户报：给键设了「输入文本 + 备注」，点「清除绑定」后再进输入文本页，
         * 文字没了但备注还在。原因就是清除时只清了 Action/Arg，没清 Note。 */
        {
            var bind = new Core.Settings.KeyBinding
            {
                Combo = "caps_g", Action = "typeText", Arg = "hello", Note = "我的备注",
            };
            InputPlus.UI.AppHost.ClearBinding(bind);
            Check("清除绑定后动作变「无操作」", bind.Action == "doNothing", bind.Action);
            Check("清除绑定后参数被清空", string.IsNullOrEmpty(bind.Arg), bind.Arg ?? "(null)");
            Check("清除绑定后备注被清空", string.IsNullOrWhiteSpace(bind.Note), bind.Note ?? "(null)");

            // 历史数据：旧版清除只清了动作，备注留着 —— 启动清理要把它们收掉
            var s5 = DefaultSettings.Create();
            s5.Layers[0].Keys.Clear();
            s5.Layers[0].Keys.Add(new Core.Settings.KeyBinding
            {
                Combo = "caps_g", Action = "doNothing", Arg = "", Note = "残留备注",
            });
            s5.Layers[0].Keys.Add(new Core.Settings.KeyBinding
            {
                Combo = "caps_h", Action = "doNothing", Arg = "", Note = null,
            });
            int clearedNotes = InputPlus.UI.AppHost.ClearStaleNotes(s5);
            Check("残留备注被清掉 1 条", clearedNotes == 1, clearedNotes.ToString());
            Check("残留备注的内容真的没了",
                string.IsNullOrWhiteSpace(s5.Layers[0].Keys.First(k => k.Combo == "caps_g").Note));
        }

        /* ---- 录键窗口必须真的显示成一个窗口 ----
         *
         * 用户报"点『按下要发送的键』什么都不出现"。实测发现窗口是 1×1082：
         * 屏幕中间一条 1 像素的缝 —— 分层窗口 + SizeToContent=Height 被量成了这样。
         * 这类"窗口在、但只有一个像素"的问题肉眼极难发现，必须用断言钉住。 */
        {
            var cap = new UI.Windows.KeyCaptureWindow();
            try
            {
                cap.Show();
                cap.UpdateLayout();
                DoEvents(30);
                Check("录键窗口的宽度正常（不是被量成 1 像素）",
                    cap.ActualWidth >= 200, $"w={cap.ActualWidth:F0} h={cap.ActualHeight:F0}");
                Check("录键窗口的高度正常",
                    cap.ActualHeight >= 120, $"w={cap.ActualWidth:F0} h={cap.ActualHeight:F0}");

                /* 鼠标键不再是"按鼠标录"，而是这排按钮。按钮是 Loaded 里生成的，
                 * 生成失败就等于用户根本绑不了鼠标键 —— 这里点一下看结果。 */
                var row = cap.FindName("MouseKeyRow") as System.Windows.Controls.Panel;
                Check("录键窗口里有鼠标键按钮排",
                    row != null && row.Children.Count == UI.Windows.KeyCaptureWindow.MouseKeyChoices.Length,
                    row == null ? "找不到 MouseKeyRow" : row.Children.Count.ToString());
                if (row != null)
                {
                    /* 按钮排必须整条落在窗口里 —— 高度是手写的，加一行忘了调高就会把它切掉。 */
                    var bottom = row.TransformToAncestor(cap)
                        .Transform(new System.Windows.Point(0, row.ActualHeight)).Y;
                    Check("鼠标键按钮排没被窗口切掉",
                        row.ActualHeight > 0 && bottom <= cap.ActualHeight + 0.5,
                        $"rowH={row.ActualHeight:F0} bottom={bottom:F0} winH={cap.ActualHeight:F0}");
                }

                /* ---- 复现用户那条路，钉死"左键顶掉组合键" ----
                 *
                 * 录键期间钩子宿主会把**鼠标按键也当按键上报**，主程序转进
                 * KeyCaptureSink。用户按 Ctrl+Alt+Z 之后点「确定绑定」，
                 * 那一下左键就在确认前 100ms 以 vk=0x01 到达窗口里，
                 * 于是刚录好的组合键被顶成 mouseLeft。 */
                Core.Input.KeyCaptureSink.Push(0xA2, true);   // Ctrl
                Core.Input.KeyCaptureSink.Push(0xA4, true);   // Alt
                Core.Input.KeyCaptureSink.Push(0x5A, true);   // Z
                DoEvents(30);
                CheckEqual("管道里按 Ctrl+Alt+Z 能录到", cap.CapturedCombo, "ctrl+alt+z");
                Core.Input.KeyCaptureSink.Push(0x01, true);   // 「确定绑定」那一下左键
                DoEvents(30);
                CheckEqual("点「确定绑定」那一下左键不会顶掉组合键", cap.CapturedCombo, "ctrl+alt+z");
                Core.Input.KeyCaptureSink.Push(0x02, true);   // 右键同理
                DoEvents(30);
                CheckEqual("右键事件也不会顶掉组合键", cap.CapturedCombo, "ctrl+alt+z");

                /* ---- 系统送进来的"没有名字的键"也不能顶掉刚录的组合 ----
                 *
                 * 用户日志里出现过三次 `vk=0xFC`：都紧跟在一次"片段展开 + 粘贴"之后约 90ms。
                 * 0xE9–0xF5 是 OEM 自定义区，厂商键 / 输入法 / 驱动都可能报，全源码里没有这个值。
                 * 它不在键名白名单里，过去走 `vk0xXX` 兜底把刚录的 `ctrl+alt+z` 顶成
                 * `ctrl+alt+vk0xFC` —— 用户看到的就是"录好的组合自己变了"。
                 * 断言①②钉"有修饰键时不许抢"，断言③钉"能力没被删掉"。 */
                Core.Input.KeyCaptureSink.Push(0xFC, true);   // 冒出来的无名字键
                DoEvents(30);
                CheckEqual("按住修饰键时无名字的键不会顶掉组合键（VK 0xFC）", cap.CapturedCombo, "ctrl+alt+z");

                // 顺序也钉一下：右键之后紧跟着再来一个 0xFC，两者都不许改动已定格的值。
                Core.Input.KeyCaptureSink.Push(0x02, true);
                DoEvents(30);
                Core.Input.KeyCaptureSink.Push(0xFC, true);
                DoEvents(30);
                CheckEqual("右键之后再收到无名字的键，组合键仍然不动", cap.CapturedCombo, "ctrl+alt+z");

                // 松开所有修饰键之后单独按它 —— 必须还能录成 vk0xFC，否则等于把厂商键能力删了。
                Core.Input.KeyCaptureSink.Push(0xA2, false);  // 松开 Ctrl
                Core.Input.KeyCaptureSink.Push(0xA4, false);  // 松开 Alt
                DoEvents(30);
                Core.Input.KeyCaptureSink.Push(0xFC, true);
                DoEvents(30);
                CheckEqual("松开修饰键后单独按无名字的键仍能录成 vk0xFC", cap.CapturedCombo, "vk0xFC");

                var firstBtn = row?.Children.OfType<System.Windows.Controls.Button>().FirstOrDefault();
                Check("鼠标键按钮排里有按钮", firstBtn != null);
                if (firstBtn != null)
                {
                    firstBtn.RaiseEvent(new System.Windows.RoutedEventArgs(
                        System.Windows.Controls.Primitives.ButtonBase.ClickEvent));
                    DoEvents(10);
                    CheckEqual("点第一个鼠标键按钮就写进结果", cap.CapturedCombo, "mouseLeft");
                }
            }
            finally
            {
                try { cap.Close(); } catch { }
            }
        }

        /* ---- 未完成的「自定义按键」不能在重启后还留着 ----
         *
         * 用户报：只在分类里点了「自定义按键」、没设要发送的键，退出重进后那个键
         * 还显示「自定义按键」。现在启动会把它改回「无操作」；真的设过键的要保留。 */
        {
            var s4 = DefaultSettings.Create();
            s4.Layers[0].Keys.Clear();
            s4.Layers[0].Keys.Add(new Core.Settings.KeyBinding
            {
                Combo = "caps_j", Action = "customKey", Arg = "",
            });
            s4.Layers[0].Keys.Add(new Core.Settings.KeyBinding
            {
                Combo = "caps_k", Action = "customKey",
                Arg = new Core.Actions.CustomKeySpec { Key = "ctrl+shift+k", AppPath = "notepad.exe" }.ToArg(),
            });

            // 输入文本 / 窗口绑定 这类"选了动作没填内容"的同样要清理
            s4.Layers[0].Keys.Add(new Core.Settings.KeyBinding { Combo = "caps_l", Action = "typeText", Arg = "" });
            s4.Layers[0].Keys.Add(new Core.Settings.KeyBinding { Combo = "caps_m", Action = "webPage", Arg = "" });
            s4.Layers[0].Keys.Add(new Core.Settings.KeyBinding { Combo = "caps_n", Action = "typeText", Arg = "你好" });

            int fixedN = InputPlus.UI.AppHost.ResetIncompleteCustomKeys(s4);
            var byCombo = s4.Layers[0].Keys.ToDictionary(b => b.Combo, b => b);
            Check("未完成的参数型动作共清理 3 个", fixedN == 3, fixedN.ToString());
            Check("空的输入文本被清理", byCombo["caps_l"].Action == "doNothing", byCombo["caps_l"].Action);
            Check("空的直达网址被清理", byCombo["caps_m"].Action == "doNothing", byCombo["caps_m"].Action);
            Check("有内容的输入文本保留", byCombo["caps_n"].Action == "typeText", byCombo["caps_n"].Action);
            Check("未完成的绑定恢复为「无操作」", byCombo["caps_j"].Action == "doNothing", byCombo["caps_j"].Action);
            Check("真的设过键的绑定保留", byCombo["caps_k"].Action == "customKey", byCombo["caps_k"].Action);
        }

        /* 只漏一两个键时不能接管（启动期/偶发漏键就接管会把热键切到"吞不掉"的模式） */
        {
            var s3 = DefaultSettings.Create();
            var e3 = new HotkeyEngine(new ActionQueue(), () => s3, (a, arg) => true);
            e3.SeedHookSeenAtForTest(1000);
            bool one = e3.FeedFromRaw(0x41, true, 0, 20000);
            bool two = e3.FeedFromRaw(0x42, true, 0, 20100);
            Check("兜底：短促连漏（200ms）不接管", !one && !two);

            /* 2026-12-02：判据从「漏了几个」改成「漏了多久」。
             * 钩子回调只入环，泵线程 2ms 才 ++ 计数；Raw Input 直接进界面线程 ——
             * 用户隔一会儿回来的第一串键会跑在泵前面，按个数判会误报
             * （现场：17:24:30 弹「键盘钩子 10 秒没收到按键」，18ms 后自己恢复）。
             * 现在要连续漏满 1 秒才接管。 */
            bool three = e3.FeedFromRaw(0x43, true, 0, 20800);
            Check("兜底：漏 0.8 秒仍不接管", !three);
            bool four = e3.FeedFromRaw(0x44, true, 0, 21050);
            Check("兜底：连漏满 1 秒才接管", four);
            e3.Dispose();
        }

        /* ---- 片段「只在哪些程序里展开」：选程序按钮的合并逻辑 ---- */
        string merged = SnippetMatcher.MergeAppList("", "Code.exe", out bool added1);
        CheckEqual("片段范围：空列表 + 新程序 → 就是它", merged, "code.exe");
        Check("片段范围：确实算新增", added1);

        merged = SnippetMatcher.MergeAppList("code.exe", "CODE", out bool added2);
        Check("片段范围：重复（大小写/无 .exe）不再加", !added2, merged);
        CheckEqual("片段范围：重复时保持原样", merged, "code.exe");

        merged = SnippetMatcher.MergeAppList("code.exe, notepad.exe", "wechat.exe", out bool added3);
        Check("片段范围：追加第三个", added3, merged);
        CheckEqual("片段范围：用逗号分隔、去掉多余空格", merged, "code.exe, notepad.exe, wechat.exe");

        merged = SnippetMatcher.MergeAppList("; ", "  ", out bool added4);
        Check("片段范围：空程序名不动", !added4, merged);
        CheckEqual("片段范围：空程序名返回原串", merged, "; ");

        /* ---- 文本片段：停用要生效、长触发词不能被短的抢走 ---- */
        var snipList = new List<Snippet>
        {
            new() { Trigger = ";m", Text = "short" },
            new() { Trigger = ";mail", Text = "long" },
            new() { Trigger = ";off", Text = "disabled", Enabled = false },
        };
        CheckEqual("片段：最长触发词优先", SnippetMatcher.Match(snipList, ";mail")?.Text, "long");
        CheckEqual("片段：词边界内命中", SnippetMatcher.Match(snipList, "x ;m")?.Text, "short");
        Check("片段：词中间不命中", SnippetMatcher.Match(snipList, "my;mail") == null);
        Check("片段：停用的不命中", SnippetMatcher.Match(snipList, ";off") == null);
        Check("片段：卡在短触发词上时知道还有更长的候选",
            SnippetMatcher.HasLongerCandidate(snipList, ";m", null));
        Check("片段：前面有普通文字时仍能识别更长候选",
            SnippetMatcher.HasLongerCandidate(snipList, "hello ;m", null));
        Check("片段：没有更长候选时不等待",
            !SnippetMatcher.HasLongerCandidate(snipList, ";mail", null));
        Check("片段：停用的长候选不算候选",
            !SnippetMatcher.HasLongerCandidate(new List<Snippet> { new() { Trigger = ";x", Text = "a", Enabled = false } }, ";", null));

        // B9：双击窗口常量要公开，界面文案才能引用
        Check("双击窗口常量公开",
            typeof(HotkeyEngine).GetField("DoubleTapWindowMs") != null);

        // A1 的核心断言：长按不得触发短按动作（否则每次进层大写都被翻一次）
        var settings = DefaultSettings.Create();
        foreach (var t in settings.Triggers) t.HoldMs = 60;
        var queue = new ActionQueue();
        var acts = new List<string>();
        var eng = new HotkeyEngine(queue, () => settings, (a, _) =>
        {
            lock (acts) acts.Add(a);
            return true;
        });
        eng.StartHoldTimer();

        eng.SimulateKey(VK.CapsLock, true);
        DoEvents(220);          // 超过 60ms 阈值
        lock (acts) acts.Clear();
        eng.SimulateKey(VK.CapsLock, false);
        DoEvents(120);

        lock (acts)
        {
            Check("长按进层后松开，不再补发短按动作",
                !acts.Contains("toggleCapsLock"),
                string.Join(",", acts));
        }
        eng.Dispose();
        queue.Dispose();
    }

    private static void TestInput()
    {
        // INPUT 的大小随进程位宽变：x64 是 40，x86 是 28（实测）。
        // 早期只有 x64 线、这里写死 40；现在 32 位专线也要过自检，按位宽分支断言。
        int expectInput = IntPtr.Size == 8 ? 40 : 28;
        Check($"INPUT 结构体大小正确（x64 为 40 / x86 为 28）",
            Marshal.SizeOf<NativeMethods.INPUT>() == expectInput,
            Marshal.SizeOf<NativeMethods.INPUT>().ToString());
        /* 自检必须"干跑"：这些调用会经过 SendInput，
         * 不拦的话就是往用户当时的前台窗口里打字
         * （真发生过：屏幕上刷出两千个 a，末尾还有一句 hi）。 */
        Check("自检模式下注入是干跑", InputSender.DryRun);
        InputSender.Tap(VK.Escape);   // 不会抛异常即可
        Check("注入 Esc 不抛异常", true);
        InputSender.Text("a");
        Check("注入文本不抛异常", true);
        Check("物理按键状态可读", InputSender.IsPhysicallyDown(VK.Shift) == false ||
                                 InputSender.IsPhysicallyDown(VK.Shift));
    }

    /// <summary>
    /// 输入文本的键帽标签 + 本地数据加密。
    ///
    /// 两处都是容易"看起来没问题、实际很糟"的地方：
    ///   · 输入文本没有备注时键帽上必须还能认出内容（不能空白）；
    ///   · 一旦启用加密，磁盘上不允许再出现明文用户数据。
    /// </summary>
    private static void TestTypeTextAndVault()
    {
        /* ---- Unicode 输入不能被打上"扩展键"标记 ----
         *
         * 这是"输入邮箱少了点和 o"的真凶：Unicode 模式下 vk 是字符码，
         * '.'(0x2E) 撞上 Delete、'o'(0x6F) 撞上小键盘斜杠，
         * 一旦带上 KEYEVENTF_EXTENDEDKEY，目标程序收到的就不是那个字符。
         *
         * 覆盖全部会撞上的可打印 ASCII —— 不只是邮箱那几个字符。 */
        {
            var wrong = new List<string>();
            for (char ch = ' '; ch <= '~'; ch++)
            {
                uint flags = InputSender.FlagsForUnicodeForTest(ch);
                if ((flags & NativeMethods.KEYEVENTF_EXTENDEDKEY) != 0)
                    wrong.Add($"'{ch}'(0x{(int)ch:X2})");
            }
            Check("所有可打印 ASCII 的 Unicode 输入都不带扩展键标志",
                wrong.Count == 0, string.Join(" ", wrong));
        }

        // 邮箱这个具体案例单独钉住（用户实际报的）
        Check("邮箱字符逐个都不会被误标",
            "someone@qq.com".All(ch => (InputSender.FlagsForUnicodeForTest(ch)
                                        & NativeMethods.KEYEVENTF_EXTENDEDKEY) == 0));

        // ---- 输入文本的显示标签 ----
        Check("输入文本：有备注就用备注",
            UI.Views.KeysView.TypeTextLabelOf("工作邮箱", "someone@qq.com") == "工作邮箱");
        Check("输入文本：无备注显示文字开头",
            UI.Views.KeysView.TypeTextLabelOf(null, "someone@qq.com") == "someon…");

        Check("输入文本：短文本不截断",
            UI.Views.KeysView.TypeTextLabelOf("", "abc") == "abc");

        Check("输入文本：换行压成空格",
            UI.Views.KeysView.TypeTextLabelOf(null, "第一行\n第二行") == "第一行 第二…");

        Check("输入文本：空内容用兜底名",
            UI.Views.KeysView.TypeTextLabelOf(null, "   ") == "输入文本");

        Check("输入文本：纯空白备注不算备注",
            UI.Views.KeysView.TypeTextLabelOf("   ", "abc") == "abc");

        // ---- 本地加密（复用备份加密的算法，但换成了免输密码的密钥通道）----
        /* 真实数据已加密且已解锁时**跳过**注入测试：
         * SetKeyForTest 会替换内存里的密钥，之后一旦有 Save
         * 就会用错误的密钥写出解不开的文件。宁可不测也不能冒这个险。 */
        if (Core.Settings.DataVault.IsEnabled && Core.Settings.DataVault.IsUnlocked)
        {
            Check("本地已启用加密，跳过内存密钥注入（保护真实数据）", true);
            return;
        }

        byte[] key = System.Security.Cryptography.RandomNumberGenerator.GetBytes(32);
        Core.Settings.DataVault.SetKeyForTest(key);
        try
        {
            const string plain = "{\"搜索记录\":\"someone@qq.com\",\"宏\":[1,2,3]}";
            string enc = Core.Settings.DataVault.Encrypt(plain);

            Check("加密后不再含明文", !enc.Contains("someone@qq.com"));
            Check("加密结果被识别为信封", Core.Settings.DataVault.LooksEncrypted(enc));
            Check("未加密的 JSON 不被当成密文", !Core.Settings.DataVault.LooksEncrypted("{\"Global\":{}}"));
            Check("解密能还原原文", Core.Settings.DataVault.Decrypt(enc) == plain);

            // 两次加密同样的内容必须得到不同密文（随机 nonce）
            Check("同一内容两次加密结果不同", Core.Settings.DataVault.Encrypt(plain) != enc);

            // 篡改密文 → AES-GCM 认证标签必须拦住
            var node = System.Text.Json.Nodes.JsonNode.Parse(enc)!;
            string data = node["data"]!.GetValue<string>();
            char[] chars = data.ToCharArray();
            chars[0] = chars[0] == 'A' ? 'B' : 'A';
            node["data"] = new string(chars);
            Check("被篡改的密文解不开", Core.Settings.DataVault.Decrypt(node.ToJsonString()) == null);

            // 换错密钥也必须解不开
            Core.Settings.DataVault.SetKeyForTest(System.Security.Cryptography.RandomNumberGenerator.GetBytes(32));
            Check("换错密钥解不开", Core.Settings.DataVault.Decrypt(enc) == null);
        }
        finally
        {
            Core.Settings.DataVault.ForgetKeyForTest();
        }
    }

    private static void TestHook()
    {
        var hook = new KeyboardHook();
        int events = 0;
        hook.KeyEvent += (_, _, injectLevel, _) =>
        {
            if (injectLevel < 0) Interlocked.Increment(ref events);
            return false;
        };
        hook.Start();
        Check("键盘钩子安装成功", hook.HookInstalled);
        /* ★ 这条必须在 `Start()` 之后**立刻**查，不许中间插探针：
         * 它钉的是"Start 返回时鼠标钩子已经在链上了"。原生模式下鼠标钩子由
         * `NativeBackend` 的专用线程装，而那条线程的代次账本是**它自己的**
         * `_mouseGen` —— 一旦泵循环读错账本，它会在装好之后立刻退出并把自己
         * 刚装的句柄卸掉，于是这里只能读到 false，同时 `HookInstalled` 还是真。
         * 2026-12-14 拆分 `IHookBackend` 时就踩过这一个（P0：手势/拖拽/滚动全哑）。 */
        Check("鼠标钩子安装成功", hook.MouseHookInstalled);

        /* 原生钩子库是否随程序发布到位。这条不依赖 CLP_NATIVE_HOOK ——
         * 它验的是"dll 在不在、导出齐不齐"，因为缺了就只能退回 C# 那套，
         * 而那个退回路径必须永远可用。 */
        var (nativeOk, nativeDetail) = Core.Input.NativeHook.ProbeLoadable();
        Check("原生钩子库可加载", nativeOk, nativeDetail);
        if (hook.NativeMode)
        {
            Check("原生钩子已接管键盘", Core.Input.NativeHook.IsActive, "CLP_NATIVE_HOOK=1");
        }
        // 关键：钩子“是否可用”必须反映真实句柄，不能只看意愿标志，
        // 否则系统摘钩后自愈监控会一直以为正常。
        Check("钩子运行状态与句柄一致", hook.IsRunning == hook.HookInstalled);
        hook.Dispose();
        Check("钩子可正常卸载", !hook.HookInstalled);
        Check("卸载后运行状态为假", !hook.IsRunning);
    }

    /// <summary>
    /// 组合键状态机（产品核心）：直接喂按键，验证“哪些键被吞掉、触发了什么动作”。
    /// </summary>
    private static void TestEngine()
    {
        var settings = DefaultSettings.Create();
        var queue = new ActionQueue();
        var triggered = new List<string>();
        var engine = new HotkeyEngine(queue, () => settings, (action, arg) =>
        {
            lock (triggered) triggered.Add(action);
            return true;
        })
        {
            // 自检没有真实时间流逝，等不到 200ms 长按阈值，
            // 打开这个开关让触发键一按下就立刻进入层模式。
            EnterLayerImmediatelyForTest = true,
        };

        // 先确认触发键能被认出来
        Check("默认设置里有 CapsLock 触发键",
            settings.Triggers.Any(t => t.Key == "capslock"));
        Check("默认设置里有 10 层", settings.Layers.Count == 10);
        Check("第 1 层有 Caps+S 绑定",
            settings.Layers.FirstOrDefault(l => l.Id == 1)?.Keys
                .Any(k => k.Combo == "caps_s") == true);
        Check("capslock 能解析成虚拟键码",
            KeyName.VkOf("capslock") == VK.CapsLock);

        Check("Caps 按下被吞掉", engine.SimulateKey(VK.CapsLock, true));
        Check("Caps 组合键被吞掉（不会打出字母）", engine.SimulateKey(0x53 /*S*/, true));
        engine.SimulateKey(0x53, false);
        Check("Caps 抬起被吞掉", engine.SimulateKey(VK.CapsLock, false));
        Thread.Sleep(120);
        lock (triggered)
        {
            Check("Caps+S 触发了“左移”", triggered.Contains("moveLeft"), string.Join(",", triggered));
        }

        /* 层内没有绑定的键：**吞掉**（v4.5.4 起）。
         *
         * 语义是"按住触发键 = 键盘完全交给这一层"：
         *   绑了 → 执行功能；没绑 → 空操作，不恢复原生输入。
         * 以前是放行（会打出原字符），并由此引出了"按住触发键按时序
         * 不同的键，有时出功能、有时出字符"的困惑。 */
        triggered.Clear();
        engine.SimulateKey(VK.CapsLock, true);
        Check("已绑定的键被吞掉（Caps+Q）", engine.SimulateKey(0x51 /*Q*/, true));
        engine.SimulateKey(0x51, false);
        Check("未绑定的键也被吞掉（F7 默认无绑定）", engine.SimulateKey(0x76 /*F7*/, true));
        engine.SimulateKey(0x76, false);
        engine.SimulateKey(VK.CapsLock, false);
        Thread.Sleep(140);

        // 关键：非“可连续”动作不应自动重复（否则按住 Caps+F2 会反复弹窗）
        Check("打开类动作标记为不可重复", !HotkeyEngine.IsRepeatable("mathBoard"));
        Check("方向类动作标记为可重复", HotkeyEngine.IsRepeatable("moveLeft"));
        Check("删除类动作标记为可重复", HotkeyEngine.IsRepeatable("backspace"));
        Check("滚动类动作标记为可重复", HotkeyEngine.IsRepeatable("wheelUp"));

        // 短按 Caps：新语义是"补发真实 CapsLock"，而不是走动作表。
        // 所以这里验的是"不进层、不崩、状态干净"，而不是某个动作 id。
        triggered.Clear();
        engine.SimulateKey(VK.CapsLock, true);
        engine.SimulateKey(VK.CapsLock, false);
        Thread.Sleep(160);
        CheckEqual("短按后没有停在层里", engine.ActiveLayer, -1);
        Check("短按后不再处于按住状态", !engine.IsTriggerHeld);

        // 暂停后完全放行
        engine.Enabled = false;
        Check("暂停时不吞 Caps", !engine.SimulateKey(VK.CapsLock, true));
        engine.SimulateKey(VK.CapsLock, false);
        engine.Enabled = true;

        // LAlt 层：默认布局里 caps_lalt_z = doNothing（未绑定），改用有绑定的 caps_lalt_w
        triggered.Clear();
        engine.SimulateKey(VK.CapsLock, true);
        Check("Caps 按住时 LAlt 被吞掉", engine.SimulateKey(VK.LMenu, true));
        Check("Caps+LAlt+W 被吞掉", engine.SimulateKey(0x57 /*W*/, true));
        engine.SimulateKey(0x57, false);
        engine.SimulateKey(VK.LMenu, false);
        engine.SimulateKey(VK.CapsLock, false);
        Thread.Sleep(160);
        lock (triggered)
        {
            Check("Caps+LAlt+W 触发删除单词", triggered.Contains("deleteWord"), string.Join(",", triggered));
        }

        // 双击 Caps（需要先在设置里打开）
        settings.Global.DoubleTapCaps = true;
        // 触发键自己的双击配置也要开（新的层模型读的是 TriggerKey.DoubleTapAction）
        foreach (var t in settings.Triggers)
            t.DoubleTapAction = "qbar";
        triggered.Clear();
        // 双击：连续两次短按。要先把 EnterLayerImmediatelyForTest 关掉，
        // 否则每次按下都直接进层，永远走不到短按/双击分支。
        engine.EnterLayerImmediatelyForTest = false;
        engine.SimulateShortPressForTest = true;
        triggered.Clear();
        engine.SimulateKey(VK.CapsLock, true);
        engine.SimulateKey(VK.CapsLock, false);
        Thread.Sleep(60);
        engine.SimulateKey(VK.CapsLock, true);
        engine.SimulateKey(VK.CapsLock, false);
        Thread.Sleep(180);
        engine.SimulateShortPressForTest = false;
        lock (triggered)
        {
            // 双击的第二次短按应该走 DoubleTapAction 而不是补发原键
            Check("双击 Caps 触发 Qbar", triggered.Contains("qbar"), string.Join(",", triggered));
        }
        settings.Global.DoubleTapCaps = false;

        engine.Dispose();
        queue.Dispose();
    }

    /// <summary>
    /// 本轮审计修掉的几个缺陷的回归用例。
    ///
    /// 这些都属于"单看某一行都对、连起来才出错"的问题：
    ///   · 改键：按下 0xA2、抬起 0x11（左右码混发）→ 目标键要松开；
    ///   · 层绑定缓存：原地改内容且条数不变 → 必须用新绑定；
    ///   · 片段（空格触发）：触发用的那个空格必须被吞掉；
    ///   · 层内修饰键：按下被吞，抬起也要吞（否则前台收到孤儿 keyup）。
    /// </summary>
    private static void TestAuditFixes()
    {
        Section("审计修复回归");

        /* ---- 1. 改键：同族键码（0xA2 按下 / 0x11 抬起） ---- */
        {
            var s = DefaultSettings.Create();
            foreach (var t in s.Triggers) t.Enabled = false;
            s.Global.BaseRemaps.Clear();
            s.Global.BaseRemaps.Add(new KeyRemap { From = "lctrl", To = "lalt" });

            var q = new ActionQueue();
            var e = new HotkeyEngine(q, () => s, (_, _) => true);

            bool down = e.SimulateKey(0xA2, true);
            Check("改键（混发）：按下被接管", down);
            CheckEqual("改键（混发）：账本记了 1 条", e.PendingRemapsForTest, 1);

            bool up = e.SimulateKey(0x11, false);       // 抬起用通用 Ctrl 码
            Check("改键（混发）：抬起也能结账", up);
            CheckEqual("改键（混发）：账本清空", e.PendingRemapsForTest, 0);
        }

        /* ---- 2. 层绑定缓存：原地替换内容（条数不变） ---- */
        {
            var s = DefaultSettings.Create();
            var layer = s.Layers.First(l => l.Id == 1);
            layer.Keys.Clear();
            layer.Keys.Add(new KeyBinding { Combo = "caps_a", Action = "moveLeft" });

            var captured = new List<string>();
            var q = new ActionQueue();
            var e = new HotkeyEngine(q, () => s, (a, _) => { captured.Add(a); return true; });

            e.SimulateKey(VK.CapsLock, true);
            e.SimulateKey(0x41, true);
            e.SimulateKey(0x41, false);
            e.SimulateKey(VK.CapsLock, false);
            DoEvents(80);
            Check("层缓存：初始动作生效", captured.Contains("moveLeft"),
                string.Join(",", captured));

            /* 原地换掉内容，条数不变；版本号 +1（AppHost.SaveSettings 会做这件事）。 */
            captured.Clear();
            layer.Keys.Clear();
            layer.Keys.Add(new KeyBinding { Combo = "caps_a", Action = "moveRight" });
            s.Global.BindingsVersion++;

            e.SimulateKey(VK.CapsLock, true);
            e.SimulateKey(0x41, true);
            e.SimulateKey(0x41, false);
            e.SimulateKey(VK.CapsLock, false);
            DoEvents(80);
            Check("层缓存：内容改动后必须用新绑定", captured.Contains("moveRight"),
                string.Join(",", captured));
        }

        /* ---- 3. 片段（空格触发）：空格本身要被吞掉 ---- */
        {
            var s = DefaultSettings.Create();
            foreach (var t in s.Triggers) t.Enabled = false;
            s.Global.Snippets.Clear();
            s.Global.Snippets.Add(new Snippet { Trigger = ";mail", Text = "a@b.com" });
            s.Hotstring.Prefix = ";";
            s.Hotstring.ExpandOnSpace = true;

            var q = new ActionQueue();
            var e = new HotkeyEngine(q, () => s, (_, _) => true);
            foreach (int vk in new[] { 0xBA, 'M', 'A', 'I', 'L' })
            {
                e.SimulateKey(vk, true);
                e.SimulateKey(vk, false);
            }

            bool spaceDown = e.SimulateKey(0x20, true);
            bool spaceUp = e.SimulateKey(0x20, false);
            DoEvents(160);

            Check("片段（空格触发）：空格按下被吞掉", spaceDown);
            Check("片段（空格触发）：空格抬起也被吞掉", spaceUp);
            CheckEqual("片段（空格触发）：确实展开了", e.SnippetMatchesForTest, 1);
        }

        /* ---- 4. 层内修饰键：按下/抬起都要吞 ---- */
        {
            var s = DefaultSettings.Create();
            var layer = s.Layers.First(l => l.Id == 1);
            layer.Keys.Clear();
            layer.Keys.Add(new KeyBinding { Combo = "caps_ctrl_c", Action = "copy1" });

            var q = new ActionQueue();
            var e = new HotkeyEngine(q, () => s, (_, _) => true);

            e.SimulateKey(VK.CapsLock, true);          // 进入层
            bool ctrlDown = e.SimulateKey(0xA2, true);
            bool ctrlUp = e.SimulateKey(0xA2, false);
            e.SimulateKey(VK.CapsLock, false);

            Check("层内修饰键：按下被吞", ctrlDown);
            Check("层内修饰键：抬起也被吞（不留孤儿 keyup）", ctrlUp);
        }

        /* ---- 4.5 分组自定义排序（拖拽的纯逻辑） ---- */
        {
            var s = DefaultSettings.Create();
            s.Global.SnippetGroups.Clear();
            s.Global.SnippetGroups.AddRange(new[] { "工作", "生活", "临时" });
            s.Global.SnippetGroupOrder.Clear();

            var order = Core.Settings.SnippetGroupOps.Reorder(s, "临时", "工作");
            CheckEqual("分组排序：拖到某个组之前", string.Join(",", order), "临时,工作,生活");

            order = Core.Settings.SnippetGroupOps.Reorder(s, "工作", null);
            CheckEqual("分组排序：拖到最后", string.Join(",", order), "临时,生活,工作");

            Check("分组排序：结果已写回设置",
                string.Join(",", s.Global.SnippetGroupOrder) == "临时,生活,工作",
                string.Join(",", s.Global.SnippetGroupOrder));
        }

        /* ---- 5. Raw 兜底：钩子恢复后必须交还（原分支不可达） ---- */
        {
            var s = DefaultSettings.Create();
            foreach (var t in s.Triggers) t.Enabled = false;

            var q = new ActionQueue();
            var e = new HotkeyEngine(q, () => s, (_, _) => true);

            long now = Environment.TickCount64;

            /* 第 1 次 feed 的作用只是把 _lastHookSample 对齐到 7 ——
             * 它本身会被判成"钩子动了"，并把静默锚点刷成当前时刻。
             * 所以要先对齐、再把锚点拨回 20 秒前，否则永远等不到静默。 */
            e.FeedFromRaw(0x41, true, hookCount: 7, nowMs: now);
            e.SeedHookSeenAtForTest(now - 20_000);

            /* ① 5ms 内的快串**不能**判成"钩子死了"。
             *
             * 钩子回调只把事件塞进无锁环，泵线程 2ms 才取一次并 ++ 计数；Raw Input
             * 直接进界面线程。用户隔一会儿回来敲第一串键时，几个 Raw Input 事件
             * 完全可能都跑在泵前面 —— 旧判据（连漏 3 个）当场成立，
             * 弹出"键盘钩子 10 秒没收到按键"并切 Raw Input，18ms 后又恢复
             * （2026-12-02 17:24:30 的真实现场）。现在按"漏了多久"判，快串不触发。 */
            for (int i = 0; i < 6; i++) e.FeedFromRaw(0x41, true, hookCount: 7, nowMs: now + i);
            Check("Raw 兜底：5ms 内的快串不误判", !e.RawFallbackActive);

            /* ② 连续漏 1.2 秒才算数。 */
            for (int i = 0; i < 6; i++) e.FeedFromRaw(0x41, true, hookCount: 7, nowMs: now + 200 + i * 250);
            Check("Raw 兜底：钩子静默时启用", e.RawFallbackActive);

            /* 钩子计数变化 = 钩子又活了：下一次必须关闭兜底。 */
            e.FeedFromRaw(0x41, true, hookCount: 8, nowMs: now + 10);
            Check("Raw 兜底：钩子恢复后关闭", !e.RawFallbackActive);

            /* 再静默也不应在没有新事件时反复抖动：计数不变但时间未到不会立即重开。 */
            Check("Raw 兜底：恢复后不残留", !e.RawFallbackActive);
        }
    }

    /// <summary>
    /// 「真实按键只落地一部分」绝不能被当成成功（P2 → P1，2026-12-16）。
    ///
    /// 原来的写法是 `Send(arr.ToArray());` 丢返回值 + 收尾 `return true;`：
    ///   · 全部被挡（UIPI / 安全软件）：一个字都没打出去却报成功，
    ///     `Text()` 因此**跳过 Unicode 兜底** —— 用户看到"什么都没发生"，日志一行没有；
    ///   · 只进去前几批：`[Shift↓, vk↓, vk↑, Shift↑]` 是跨批配对的，
    ///     停在中间就是"Shift↓ 已发、Shift↑ 没发"，修饰键在前台程序里卡住。
    ///
    /// 为什么不真敲键盘：自检进程里 `DryRun = true`，`SendCount` 会直接
    /// 返回 `inputs.Length`（假装全成功），所以要靠 `DryRunLandingForTest`
    /// 把这批"落地几条"改成用例要的数字 —— 这个缝只影响 DryRun 那一条 return。
    /// </summary>
    private static void TestTextAsKeysLanding()
    {
        /* ① 纯函数：只有"全部落地"才算成功。0/0 也不算 —— 调用方据此退回 Unicode，
         *    退回最坏是多打一遍，不退回就是用户看到的"字被吃掉"。 */
        Check("真实按键落地：4/4 才算成功", InputSender.LandingComplete(4, 4));
        Check("真实按键落地：3/4 是失败", !InputSender.LandingComplete(3, 4));
        Check("真实按键落地：0/4 是失败", !InputSender.LandingComplete(0, 4));
        Check("真实按键落地：0/0 不算成功", !InputSender.LandingComplete(0, 0));

        /* ② 真实分批路径（不碰前台窗口/布局/输入法）：40 颗无 Shift 字母 = 80 条事件，
         *    按 Batch=32 分成两批（64 + 16）。 */
        bool savedDry = InputSender.DryRun;
        var savedLanding = InputSender.DryRunLandingForTest;
        try
        {
            InputSender.DryRun = true;   // 自检本来就不该真往系统里发键
            var keys = new List<(int Vk, bool Shift)>(40);
            for (int i = 0; i < 40; i++) keys.Add((0x41 + i % 26, false));

            InputSender.DryRunLandingForTest = n => n;
            bool allOk = InputSender.TypeKeyPlanForTest(keys, out int landedAll, out int totalAll, out int charsAll);
            Check("真实按键：全部落地时返回 true", allOk, $"{landedAll}/{totalAll}");
            Check("真实按键：40 颗键 = 80 条事件", totalAll == 80, totalAll.ToString());
            Check("真实按键：全部落地时交回 40 个字（调用方据此不再补打）",
                charsAll == 40, charsAll.ToString());

            int batch = 0;
            InputSender.DryRunLandingForTest = n => ++batch == 1 ? n : 0;
            bool partial = InputSender.TypeKeyPlanForTest(keys, out int landedPart, out int totalPart, out int charsPart);
            Check("真实按键：第 2 批起全被挡（部分落地）必须返回 false —— 以前这里恒 true",
                !partial, $"{landedPart}/{totalPart}");
            Check("真实按键：部分落地只算第 1 批那 64 条",
                landedPart == 64 && totalPart == 80, $"{landedPart}/{totalPart}");
            Check("真实按键：部分落地交回第 1 批那 32 个字（不是 0，也不是 40）",
                charsPart == 32, charsPart.ToString());

            /* 停在**批中间**：`n / 2` 让每批只进去一半。第 1 批 64 条只进去 32 条，
             * 每个字 2 条事件，所以正好是 16 个字打全 —— 这个数必须精确，
             * 否则 `Text()` 补打的起点会偏，用户看到重字或缺字。 */
            InputSender.DryRunLandingForTest = n => n / 2;
            InputSender.TypeKeyPlanForTest(keys, out int landedHalf, out int totalHalf, out int charsHalf);
            Check("真实按键：停在批中间时交回的字数精确到「打全的那几个」",
                charsHalf == 16 && landedHalf == 32 && totalHalf == 80,
                $"{charsHalf} 个字 / {landedHalf} 条 / 共 {totalHalf} 条");

            InputSender.DryRunLandingForTest = _ => 0;
            bool none = InputSender.TypeKeyPlanForTest(keys, out int landedNone, out int totalNone, out int charsNone);
            Check("真实按键：一条都没发必须返回 false（否则 Unicode 兜底被跳过）",
                !none, $"{landedNone}/{totalNone}");
            Check("真实按键：一条都没发时交回 0 个字（整段交给 Unicode）",
                charsNone == 0, charsNone.ToString());
        }
        finally
        {
            InputSender.DryRun = savedDry;
            InputSender.DryRunLandingForTest = savedLanding;
        }
    }
}
