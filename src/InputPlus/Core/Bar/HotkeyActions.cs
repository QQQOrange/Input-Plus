using System;
using System.Collections.Generic;
using InputPlus.Core.Actions;
using InputPlus.Core.Input;
using InputPlus.Core.Interop;

namespace InputPlus.Core.Bar;

/// <summary>
/// 「快捷键类」横条格子的执行器（P0-2）：点了之后**真的**按一下那个组合键。
///
/// <h3>为什么需要一张白名单，而不是"能不能解析就发"</h3>
/// 这一类的载荷是 <see cref="BarEngineItem.Hotkey"/>，一个纯文本组合串。
/// 只要"能解析"就发，等于**让数据文件决定要按什么键** —— 那条数据是从 Quick Achieve
/// 转出来的（<c>tools/convert-qa-engines.py</c>），一次重转、一次手改、一次导入
/// 就可能多出一条 <c>ctrl+shift+delete</c> 之类的东西，而用户点的是一个叫「截图」的格子。
/// 所以：**内置只跑这 26 条**（<see cref="BuiltinNames"/>，冻结），
/// 用户自建的 <c>c:</c> 引擎必须**语法完整可解析**才跑（每一段都得认得出来）。
///
/// 组合串本身仍然读 <see cref="BarEngineItem.Hotkey"/>（数据是唯一真值，
/// 数据里改了组合不需要改代码）；<see cref="BuiltinNames"/> 里那份"期望值"
/// 只给自检用 —— `TestBarHotkeyWhitelist` 逐条比对，数据一旦漂移就红。
///
/// <h3>为什么 win+l 不合成按键</h3>
/// Win+L 是 Windows 的保留组合键，外壳只认真实键盘产生的序列，
/// <c>SendInput</c> 注入的 Win+L 会被静默忽略（用户看到"点了没反应"，还没有错误码）。
/// 这一类改成直接调 <see cref="NativeMethods.LockWorkStation"/> —— 详见那个声明处的注释。
///
/// <h3>发键为什么复用 CustomKeyRunner</h3>
/// 不是因为懒：那条路已经解决了「先确保应用在跑 → 等窗口 → 带扫描码逐键发」
/// （见 <c>CustomKeyRunner</c> 的类注释与 <c>InputSender.ChordScanned</c> 的注释）。
/// 另写一份 <c>WithModifiers + Tap</c> 就是 2026-11-30 那个"Chromium 丢掉合成快捷键"
/// 的现场再来一次。自建的 hotkey 要读 <see cref="BarEngineItem.AppPath"/>（**不是 Url**）：
/// Url 是 search/open 的载荷，路径塞进去会被当成网址打开。
/// </summary>
internal static class HotkeyActions
{
    /// <summary>
    /// 内置「快捷键」分类的 26 条 —— **冻结名单**。
    ///
    /// 值是该条在 <c>Assets/bar-engines.json</c> 里的组合串，**只用于自检比对**
    /// （执行时读的是数据里的 <see cref="BarEngineItem.Hotkey"/>）。
    /// 名字不在表里的一律拒跑：数据里将来多出第 27 条，不会自动获得"可以替用户按键"的权限。
    /// </summary>
    internal static readonly IReadOnlyDictionary<string, string> BuiltinNames =
        new Dictionary<string, string>(StringComparer.Ordinal)
        {
            // 系统
            ["截图"] = "win+shift+s",
            ["全屏截图"] = "prtsc",
            ["剪贴板历史"] = "win+v",
            ["显示桌面"] = "win+d",
            ["文件资源管理器"] = "win+e",
            ["锁定屏幕"] = "win+l",
            ["任务视图"] = "win+tab",
            ["任务管理器"] = "ctrl+shift+esc",
            ["表情面板"] = "win+.",
            ["Xbox 游戏栏"] = "win+g",
            ["放大镜"] = "win+plus",
            ["屏幕键盘"] = "ctrl+win+o",
            ["系统设置"] = "win+i",
            ["运行对话框"] = "win+r",
            ["系统搜索"] = "win+s",
            ["快速设置"] = "win+a",
            ["投影面板"] = "win+p",
            ["通知中心"] = "win+n",
            // 浏览器
            ["恢复关闭的标签页"] = "ctrl+shift+t",
            ["浏览器历史"] = "ctrl+h",
            ["下载内容"] = "ctrl+j",
            ["收藏本页"] = "ctrl+d",
            ["全屏模式"] = "f11",
            ["无痕窗口"] = "ctrl+shift+n",
            ["新标签页"] = "ctrl+t",
            ["关闭标签页"] = "ctrl+w",
        };

    /// <summary>
    /// 真正锁屏的那一下。
    ///
    /// 做成可以替换的委托只有一个理由：**自检绝对不能把跑测试的人锁出去**。
    /// 用例把这里换成一个只记数的替身（见 `TestHotkeyActionLockScreen`），
    /// 于是"win+l 走的是 LockWorkStation"这件事可验证、且不会真的锁屏。
    /// 换掉整个委托时，下面那层干跑保护就绕过去了 —— 自检要的正是"绕过去看它被调用"。
    /// </summary>
    internal static Func<bool> LockScreen { get; set; } = DefaultLockScreen;

    /// <summary>默认实现：干跑环境下**不真锁屏**（一行日志 + 假装成功），否则调用系统 API。</summary>
    private static bool DefaultLockScreen()
    {
        if (InputSender.DryRun)
        {
            CoreLog.Info("[横条] 干跑环境：跳过真正锁屏");
            return true;
        }
        return NativeMethods.LockWorkStation();
    }

    /// <summary>
    /// 执行计划：解析出来的一次按键。纯数据，<see cref="TryPlan"/> 不产生任何副作用 ——
    /// 自检靠它验证"解析成什么"，不必真的按键。
    /// </summary>
    /// <param name="Combo">原样的组合串（日志/提示用）。</param>
    /// <param name="Modifiers">修饰键虚拟键码（顺序固定 Ctrl → Shift → Alt → Win）。</param>
    /// <param name="Vk">主键虚拟键码（0 = 没解析出来，此时 <see cref="TryPlan"/> 一定返回 false）。</param>
    /// <param name="AppPath">自建 hotkey 要先拉起的程序（内置恒为空串）。</param>
    /// <param name="IsLockScreen">这一条走 <see cref="LockScreen"/> 而不是合成按键。</param>
    internal readonly record struct Plan(
        string Combo, int[] Modifiers, int Vk, string AppPath, bool IsLockScreen);

    /// <summary>
    /// 只解析、不执行。返回 false 时 <paramref name="reason"/> 一定非空
    /// （**给用户看的一句话**，调用方必须把它记进日志或提示，否则用户只看到"没反应"）。
    /// </summary>
    internal static bool TryPlan(BarEngineItem? item, out Plan plan, out string reason)
    {
        plan = new Plan("", Array.Empty<int>(), 0, "", false);
        reason = "";

        if (item == null)
        {
            reason = "没有条目";
            return false;
        }

        if (!item.IsHotkey)
        {
            reason = $"不是快捷键类条目（kind=\"{item.Kind}\"）";
            return false;
        }

        string combo = (item.Hotkey ?? "").Trim();
        if (combo.Length == 0)
        {
            /* QA 表里这一类的组合串都在 "hotkey" 字段里；空串说明这条数据本身没写键位，
             * 或者（自建引擎）用户还没填 Keys。两种都不该"猜一个键按下去"。 */
            reason = "这一格没有键位（hotkey 为空）";
            return false;
        }

        /* ① 来源白名单。内置必须在那 26 条里；自建（Source=custom）放行，靠 ② 的语法校验兜住。
         * 既不是内置也不带 c: 的（理论上只有 goto，已经在上面被 IsHotkey 拦掉了）不跑。 */
        if (!item.IsCustom && !BuiltinNames.ContainsKey(item.Name))
        {
            reason = $"内置快捷键白名单里没有「{item.Name}」，不替用户按这个键";
            return false;
        }

        /* ② 语法完整：**每一段**都要认得出来。
         *
         * 为什么不能只用 CustomKeyRunner.ResolveCombo：它是"尽力而为"的 ——
         * 认不出的修饰键段会静默退化成 None，于是 `ctrl+shift+k+j` 会被当成
         * `ctrl+shift+j` 发出去（k 被吃掉）。对一个"替用户按键"的动作来说，
         * 静默丢段比拒跑危险得多。 */
        if (!TryParseCombo(combo, out int[] mods, out int vk, out string bad))
        {
            reason = $"键位「{combo}」写不全：第「{bad}」段认不出来";
            return false;
        }

        if (vk == 0)
        {
            reason = $"键位「{combo}」的主键认不出来";
            return false;
        }

        /* ③ 没有修饰键的快捷键只能是"功能键"那一类。
         *
         * `f11`、`prtsc` 这类发给谁都不会污染输入；而一个裸字母（`k`）发出去
         * 就是往用户当时的前台窗口里打一个字 —— 用户点的是「关闭标签页」，
         * 结果在浏览器地址栏多了一个 k。这类只在自建引擎里出现（内置那两条裸键都是功能键）。 */
        if (mods.Length == 0 && !IsActionKey(vk))
        {
            reason = "只有主键会把按键打进当前窗口，请加一个 ctrl / alt / win 修饰键";
            return false;
        }

        /* ④ win+l：系统保留键，注入无效 → 走真正的锁屏 API。判据是"只有 Win + L"，
         * 带别的修饰键的（win+shift+l 之类）仍然走合成按键，那是另一回事。
         * 0x4C 就是 'L'：VK 常量表里只登记了功能键与 Oem 键，字母键一律用字符码。 */
        bool lockScreen = mods.Length == 1 && mods[0] == VK.LWin && vk == 0x4C;

        plan = new Plan(combo, mods, vk, (item.AppPath ?? "").Trim(), lockScreen);
        return true;
    }

    /// <summary>
    /// 执行一次。返回 true 表示"确实按下去了"（或确实锁了屏）。
    /// 失败返回 false，并把原因写进 <paramref name="reason"/>（非空）。
    /// </summary>
    internal static bool TryRun(BarEngineItem? item, out string reason)
    {
        if (!TryPlan(item, out Plan plan, out reason)) return false;

        try
        {
            if (plan.IsLockScreen)
            {
                bool ok = LockScreen();
                if (!ok)
                {
                    reason = "锁屏调用失败（user32!LockWorkStation 返回 false）";
                    return false;
                }
                CoreLog.Info($"[横条] 已锁定屏幕（{item!.Name}）");
                return true;
            }

            /* 自建 hotkey 的 AppPath 在这里生效：非空就"先拉起来再发键"。
             * **读 AppPath 不读 Url** —— Url 是 search/open 的载荷，
             * 把一个 exe 路径塞进 Url 会被 OpenUrl 当网址丢给 shell。 */
            var spec = new CustomKeySpec
            {
                Key = plan.Combo,
                AppPath = plan.AppPath,
            };

            CustomKeyRunner.Result result = CustomKeyRunner.Run(spec);
            if (!result.Ok)
            {
                reason = result.Message.Length > 0 ? result.Message : "发送按键失败";
                return false;
            }

            CoreLog.Info($"[横条] 已发送 {Describe(plan)}（{item!.Name}）");
            return true;
        }
        catch (Exception ex)
        {
            CoreLog.Error($"横条：执行快捷键 {item?.Name} 失败", ex);
            reason = "执行时抛异常（详情见日志）";
            return false;
        }
    }

    /// <summary>给人看的写法：<c>Ctrl+Shift+S</c>。日志与设置页共用，别各写一份。</summary>
    internal static string Describe(Plan plan)
    {
        var parts = new List<string>(5);
        foreach (int mod in plan.Modifiers)
        {
            if (mod == VK.Control) parts.Add("Ctrl");
            else if (mod == VK.Shift) parts.Add("Shift");
            else if (mod == VK.Menu) parts.Add("Alt");
            else if (mod == VK.LWin) parts.Add("Win");
        }

        string name = KeyName.NameOf(plan.Vk) ?? KeyName.GeneratedName(plan.Vk);
        if (name.Length == 1) name = name.ToUpperInvariant();
        else name = KeyName.Display(name);
        parts.Add(name);
        return string.Join("+", parts);
    }

    /// <summary>
    /// 严格拆解：分隔符与 <c>CustomKeyRunner.ResolveCombo</c> 一致（<c>+</c> 与 <c>_</c>），
    /// 但**每一段**都必须是认得出来的修饰键或（最后一段）主键。
    /// </summary>
    /// <param name="bad">认不出来的那一段（失败时非空）。</param>
    private static bool TryParseCombo(string combo, out int[] modifiers, out int vk, out string bad)
    {
        modifiers = Array.Empty<int>();
        vk = 0;
        bad = "";

        string[] parts = combo.Split(new[] { '+', '_' }, StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length == 0)
        {
            bad = combo;
            return false;
        }

        var mods = new List<int>(4);
        for (int i = 0; i < parts.Length - 1; i++)
        {
            int code = ModifierVk(parts[i]);
            if (code == 0)
            {
                bad = parts[i];
                return false;
            }
            if (!mods.Contains(code)) mods.Add(code);
        }

        /* 主键那一段交给 KeyName（含 `prtsc` 一类手写别名，见 CustomKeyRunner.VkForKeyName）。
         * 复用那条路是为了"设置页说能用、执行时说认不出"这种两份真值不会出现。 */
        var (_, key) = CustomKeyRunner.ResolveCombo(parts[^1]);
        if (key == 0)
        {
            bad = parts[^1];
            return false;
        }

        vk = key;
        modifiers = OrderModifiers(mods);
        return true;
    }

    /// <summary>
    /// 修饰键字样 → 虚拟键码。**集合与 <c>CustomKeyRunner.ResolveCombo</c> 严格一致** ——
    /// 这里多认一个（比如 <c>control</c>）而它不认，就会变成
    /// "我校验通过、它静默当成没有修饰键"，那是最坏的一种分叉。
    /// （<c>control</c> / <c>menu</c> / <c>windows</c> 这些写法由 <c>HotkeyCombo</c> 那条路认，
    /// 那是**全局热键**的语法，不是横条格子的。）
    /// </summary>
    private static int ModifierVk(string word) => (word ?? "").Trim().ToLowerInvariant() switch
    {
        "ctrl" or "lctrl" or "rctrl" => VK.Control,
        "shift" or "lshift" or "rshift" => VK.Shift,
        "alt" or "lalt" or "ralt" => VK.Menu,
        "win" or "lwin" or "rwin" => VK.LWin,
        _ => 0,
    };

    /// <summary>固定按下顺序 Ctrl → Shift → Alt → Win：同一个组合每次的按键顺序必须一样，
    /// 否则"哪一下被目标程序吃掉"会随写法变化，排查时对不上。</summary>
    private static int[] OrderModifiers(List<int> mods)
    {
        var ordered = new List<int>(4);
        foreach (int want in new[] { VK.Control, VK.Shift, VK.Menu, VK.LWin })
        {
            if (mods.Contains(want)) ordered.Add(want);
        }
        return ordered.ToArray();
    }

    /// <summary>
    /// "裸键也安全"的那一类：功能键、截屏、媒体键、浏览器键、锁定类。
    /// 全是"不发字符"的键，单独按下去不会往输入框里塞东西。
    /// </summary>
    private static bool IsActionKey(int vk)
    {
        if (vk is >= 0x70 and <= 0x87) return true;                 // F1~F24
        return vk switch
        {
            VK.PrintScreen or VK.ScrollLock or VK.Pause or VK.NumLock => true,
            VK.MediaNextTrack or VK.MediaPrevTrack or VK.MediaStop or VK.MediaPlayPause => true,
            VK.VolumeMute or VK.VolumeDown or VK.VolumeUp => true,
            VK.BrowserBack or VK.BrowserForward or VK.BrowserRefresh => true,
            VK.BrowserStop or VK.BrowserSearch or VK.BrowserFavorites or VK.BrowserHome => true,
            _ => false,
        };
    }
}
