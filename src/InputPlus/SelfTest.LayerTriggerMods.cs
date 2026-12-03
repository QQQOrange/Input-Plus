using InputPlus.Core;
using InputPlus.Core.Input;
using InputPlus.Core.Interop;
using InputPlus.Core.Settings;

namespace InputPlus;

/// <summary>
/// 自检：**修饰键当触发键**时，触发键自己绝不能算进层内组合键。
///
/// 现场（用户实测，1.7.88）：
///   · 触发键配置 = capslock→层1、tab→层2、**ralt→层3**，三条 HoldMs=200；
///   · 第 3 层 20 条绑定全部写成 `caps_*`（例：`caps_w → webPage`）；
///   · 用户按住**右 Alt** 再按 **W** → 期望执行 `caps_w`，实际**打出了字符 "w"**、
///     功能一个都没执行。
///
/// 三处叠加（缺一不可）：
///   ① `UpdateModifierState` 把触发键本身记成"按住的修饰键"（右 Alt 按下 → `_laltDown=true`）；
///   ② `SyncModifierFlagsWithPhysical` 对"触发键家族"只做"这次不更新"，
///      早先被置上的脏值没人清 → 层内按键被拼成 `caps_lalt_w`；
///   ③ 原生吞键表里 `caps_w` 的掩码是"无修饰键时吞"（1&lt;&lt;0），
///      而 iphook 比较的是"Alt 按着"（1&lt;&lt;4）→ 不匹配 → **不吞**，
///      而原生模式下 C# 的 `return true` 被丢弃（KeyboardHook.StartNativePump），
///      于是那个键漏给了前台。
///
/// CapsLock 层不犯，因为 CapsLock 不在那 16 位掩码里，掩码仍对得上 ——
/// 这正是"只有修饰键当触发键的层坏"的原因。
///
/// 单独跑：`InputPlus.exe --selftest --only=TestLayerTriggerModifierMask`。
/// </summary>
public static partial class SelfTest
{
    /// <summary>触发键是修饰键时：层内 combo 不带触发键的修饰位，且原生掩码把它并进去。</summary>
    private static void TestLayerTriggerModifierMask()
    {
        /* ---------- ① 掩码：触发键**不是**修饰键时，逐位与改造前一致 ---------- */
        CheckEqual("掩码：capslock 层里 caps_w 仍是「无修饰键时吞」",
            HotkeyEngine.SwallowMaskForCombo("caps_w", KeyModifiers.None), 0x0001);
        CheckEqual("掩码：capslock 层里 caps_ctrl_k 仍是「Ctrl 态」",
            HotkeyEngine.SwallowMaskForCombo("caps_ctrl_k", KeyModifiers.None), 0x0002);
        CheckEqual("掩码：capslock 层里 caps_ctrl_shift_k 仍是「Ctrl+Shift 态」",
            HotkeyEngine.SwallowMaskForCombo("caps_ctrl_shift_k", KeyModifiers.None), 0x0008);
        CheckEqual("掩码：解析不出来的组合键仍然整键都吞",
            HotkeyEngine.SwallowMaskForCombo("这不是一个 combo", KeyModifiers.Alt), 0xFFFF);

        /* ---------- ② 掩码：触发键是修饰键时，必须把这一位并进去 ---------- */
        int wOnAlt = HotkeyEngine.SwallowMaskForCombo("caps_w", KeyModifiers.Alt);
        Check("掩码：ralt 层里 caps_w 的掩码包含 Alt 位（第 4 位）",
            (wOnAlt & 0x0010) != 0, $"0x{wOnAlt:X4}");
        Check("掩码：ralt 层里 caps_w 不会糊成「什么都吞」",
            wOnAlt != 0xFFFF && wOnAlt != 0, $"0x{wOnAlt:X4}");
        Check("掩码：ralt 层里 caps_w 也覆盖 Ctrl+Alt（AltGr 合成的假 Ctrl）",
            (wOnAlt & 0x0020) != 0, $"0x{wOnAlt:X4}");
        Check("掩码：ralt 层里 caps_w 只在「按住 Alt 那一族」的态下吞（不含无修饰位）",
            (wOnAlt & 0x0001) == 0, $"0x{wOnAlt:X4}");

        int wOnCtrl = HotkeyEngine.SwallowMaskForCombo("caps_w", KeyModifiers.Ctrl);
        Check("掩码：rctrl 层里 caps_w 的掩码包含 Ctrl 位（第 1 位）",
            (wOnCtrl & 0x0002) != 0, $"0x{wOnCtrl:X4}");

        int wOnWin = HotkeyEngine.SwallowMaskForCombo("caps_w", KeyModifiers.Win);
        Check("掩码：rwin 层里 caps_w 的掩码包含 Win 位（第 8 位）",
            (wOnWin & 0x0100) != 0, $"0x{wOnWin:X4}");

        int kCtrlOnAlt = HotkeyEngine.SwallowMaskForCombo("caps_ctrl_k", KeyModifiers.Alt);
        Check("掩码：ralt 层里 caps_ctrl_k 覆盖「Ctrl+Alt」这一态",
            (kCtrlOnAlt & 0x0020) != 0, $"0x{kCtrlOnAlt:X4}");
        Check("掩码：ralt 层里 caps_ctrl_k **不包括**「只按 Ctrl」这一态",
            (kCtrlOnAlt & 0x0002) == 0, $"0x{kCtrlOnAlt:X4}");
        Check("掩码：ralt 层里 caps_ctrl_k **不包括**「只按 Alt」这一态",
            (kCtrlOnAlt & 0x0010) == 0, $"0x{kCtrlOnAlt:X4}");

        // 同一层里两种绑定的掩码必须不同 —— 否则"修饰位被糊平"，Ctrl 子层就白配了
        Check("掩码：同一个 ralt 层里 caps_w 与 caps_ctrl_k 的掩码不同",
            wOnAlt != kCtrlOnAlt, $"0x{wOnAlt:X4} vs 0x{kCtrlOnAlt:X4}");

        /* ---------- ③ 行为：ralt 作触发键，层里 caps_w 必须命中 ---------- */
        var s = DefaultSettings.Create();
        foreach (var t in s.Triggers) t.Enabled = false;
        s.Triggers.Add(new TriggerKey
        {
            Key = "ralt", LayerId = 3, HoldMs = 60, TapAction = "keepKey", Enabled = true,
        });
        var layer3 = s.Layers.First(l => l.Id == 3);
        layer3.Keys.Clear();
        layer3.Keys.Add(new KeyBinding { Combo = "caps_w", Action = "webPage" });
        layer3.Keys.Add(new KeyBinding { Combo = "caps_ctrl_k", Action = "copy" });
        layer3.Keys.Add(new KeyBinding { Combo = "caps_shift_e", Action = "esc" });

        var fired = new List<string>();
        var queue = new ActionQueue();
        var engine = new HotkeyEngine(queue, () => s, (action, arg) =>
        {
            lock (fired) fired.Add(action);
            return true;
        });
        engine.StartHoldTimer();
        engine.EnterLayerImmediatelyForTest = true;      // 不等真实时间，聚焦到"拼 combo"这件事

        /* 模拟物理键盘：真实环境里右 Alt 当触发键时它**当然**是按着的 ——
         * 这正是脏值的来源，所以必须让物理探测说"按着"，否则这条用例
         * 会像改造前那样被"跳过校正"绕过去（旧自检就是这样绿的）。 */
        var physicallyDown = new HashSet<int>();
        engine.PhysicalDownProbe = vk => physicallyDown.Contains(vk);

        physicallyDown.Add(VK.RMenu);
        engine.SimulateKey(VK.RMenu, true);
        CheckEqual("ralt 作触发键进第 3 层", engine.ActiveLayer, 3);
        CheckEqual("激活的触发键是 ralt", engine.ActiveTriggerKey, "ralt");
        Check("按住 ralt 期间不把自己算成「按住的 Alt」",
            !engine.ModifierHeldForTest(KeyModifiers.Alt));

        // 系统自动重复：按住 500ms 后每 30~50ms 一次 down
        engine.SimulateKey(VK.RMenu, true);
        engine.SimulateKey(VK.RMenu, true);
        Check("自动重复之后仍然不把自己算成「按住的 Alt」",
            !engine.ModifierHeldForTest(KeyModifiers.Alt));

        lock (fired) fired.Clear();
        bool wSwallowed = engine.SimulateKey(0x57 /*W*/, true);
        DoEvents(80);
        CheckEqual("ralt 层里按 W 拼出来的是 caps_w（不是 caps_lalt_w）",
            engine.LastLayerComboForTest, "caps_w");
        Check("ralt 层里按 W 被层吞掉（不会再漏成字符 w）", wSwallowed);
        lock (fired)
            Check("ralt 层里按 W 执行了 caps_w 的动作", fired.Contains("webPage"),
                string.Join(",", fired));
        engine.SimulateKey(0x57, false);

        /* ---------- ④ 同一层里 caps_ctrl_k 仍然只在 Ctrl 态命中 ---------- */
        engine.SimulateKey(VK.LControl, true);       // 层内按下 Ctrl（会被吞掉）
        Check("层内按下的 Ctrl 被记为按住",
            engine.ModifierHeldForTest(KeyModifiers.Ctrl));
        lock (fired) fired.Clear();
        engine.SimulateKey(0x4B /*K*/, true);
        DoEvents(80);
        CheckEqual("Ctrl 态里拼出的是 caps_ctrl_k", engine.LastLayerComboForTest, "caps_ctrl_k");
        lock (fired)
            Check("Ctrl 子层命中 caps_ctrl_k（没有回退到 caps_w）",
                fired.Contains("copy") && !fired.Contains("webPage"),
                string.Join(",", fired));
        engine.SimulateKey(0x4B, false);
        engine.SimulateKey(VK.LControl, false);
        Check("松开 Ctrl 后修饰状态清零",
            !engine.ModifierHeldForTest(KeyModifiers.Ctrl));

        // Shift 也一样：不能因为触发键是 Alt 就把 Shift 一并糊掉
        engine.SimulateKey(VK.LShift, true);
        engine.SimulateKey(0x45 /*E*/, true);
        DoEvents(80);
        CheckEqual("Shift 态里拼出的是 caps_shift_e", engine.LastLayerComboForTest, "caps_shift_e");
        engine.SimulateKey(0x45, false);
        engine.SimulateKey(VK.LShift, false);

        /* ---------- ⑤ 松开触发键：Alt 标记必须归零、不残留 ---------- */
        engine.SimulateKey(VK.RMenu, false);
        physicallyDown.Clear();
        CheckEqual("松开 ralt 后退出层", engine.ActiveLayer, -1);
        Check("松开 ralt 后 Alt 标记归零", !engine.ModifierHeldForTest(KeyModifiers.Alt));
        Check("松开 ralt 后没有任何修饰标记残留",
            !engine.ModifierHeldForTest(KeyModifiers.Alt)
            && !engine.ModifierHeldForTest(KeyModifiers.Ctrl)
            && !engine.ModifierHeldForTest(KeyModifiers.Shift)
            && !engine.ModifierHeldForTest(KeyModifiers.Win));

        // 层外再按 W：本来就不该被引擎接管（放行给前台才是对的）
        bool wOutside = engine.SimulateKey(0x57, true);
        engine.SimulateKey(0x57, false);
        Check("层外按 W 不被接管（回归：没有把整个键盘扣住）", !wOutside);

        /* ---------- ⑥ AltGr 键盘：右 Alt 按下时系统同时合成一个 Ctrl ---------- */
        /* 绝大多数键盘的**右 Alt 就是 AltGr** —— 按下时会额外合成一个 Ctrl。
         * 那个假 Ctrl 是**物理**按下的（GetAsyncKeyState 读得到），但它属于
         * "触发键自己带来的修饰位"，绝不能算进层内组合键，否则层里每个键都变成
         * caps_ctrl_xxx。改造前这里只做到"跳过校正"，脏值原样留着 —— 这条用例
         * 是本次修复**真正由红转绿**的那一条。 */
        var altGrDown = new HashSet<int>();
        var fired2 = new List<string>();
        var queue2 = new ActionQueue();
        var e2 = new HotkeyEngine(queue2, () => s, (action, arg) =>
        {
            lock (fired2) fired2.Add(action);
            return true;
        });
        e2.StartHoldTimer();
        e2.EnterLayerImmediatelyForTest = true;
        e2.PhysicalDownProbe = vk => altGrDown.Contains(vk);

        altGrDown.Add(VK.LControl);                  // AltGr 合成的假 Ctrl（物理按着）
        e2.SimulateKey(VK.LControl, true);            // 它先到
        altGrDown.Add(VK.RMenu);
        e2.SimulateKey(VK.RMenu, true);               // 然后是右 Alt 本体
        CheckEqual("AltGr：右 Alt 作触发键进第 3 层", e2.ActiveLayer, 3);

        lock (fired2) fired2.Clear();
        bool altGrW = e2.SimulateKey(0x57 /*W*/, true);
        DoEvents(80);
        CheckEqual("AltGr：合成出来的 Ctrl 不算进 combo，拼出的是 caps_w",
            e2.LastLayerComboForTest, "caps_w");
        Check("AltGr：W 被层吞掉", altGrW);
        lock (fired2)
            Check("AltGr：执行了 caps_w 的动作（不是跑到 caps_ctrl_w 那条空路）",
                fired2.Contains("webPage"), string.Join(",", fired2));
        e2.SimulateKey(0x57, false);
        e2.SimulateKey(VK.RMenu, false);
        altGrDown.Clear();
        Check("AltGr：松开后 Ctrl 标记归零",
            !e2.ModifierHeldForTest(KeyModifiers.Ctrl));
        e2.Dispose();
        queue2.Dispose();

        /* ---------- ⑦ 右 Win 作触发键 ---------- */
        s.Triggers.Clear();
        s.Triggers.Add(new TriggerKey
        {
            Key = "rwin", LayerId = 4, HoldMs = 60, TapAction = "keepKey", Enabled = true,
        });
        var layer4 = s.Layers.First(l => l.Id == 4);
        layer4.Keys.Clear();
        layer4.Keys.Add(new KeyBinding { Combo = "caps_w", Action = "qbar" });

        physicallyDown.Add(VK.RWin);
        engine.SimulateKey(VK.RWin, true);
        CheckEqual("rwin 作触发键进第 4 层", engine.ActiveLayer, 4);
        CheckEqual("激活的触发键是 rwin", engine.ActiveTriggerKey, "rwin");
        Check("按住 rwin 期间不把自己算成「按住的 Win」",
            !engine.ModifierHeldForTest(KeyModifiers.Win));

        engine.SimulateKey(VK.RWin, true);            // 自动重复
        engine.SimulateKey(VK.RWin, true);
        lock (fired) fired.Clear();
        bool rwinW = engine.SimulateKey(0x57, true);
        DoEvents(80);
        CheckEqual("rwin 层里按 W 拼出的是 caps_w（不是 caps_win_w）",
            engine.LastLayerComboForTest, "caps_w");
        Check("rwin 层里按 W 被吞掉", rwinW);
        lock (fired)
            Check("rwin 层里按 W 执行了 caps_w 的动作", fired.Contains("qbar"),
                string.Join(",", fired));
        engine.SimulateKey(0x57, false);
        engine.SimulateKey(VK.RWin, false);
        physicallyDown.Clear();
        CheckEqual("松开 rwin 后退出层", engine.ActiveLayer, -1);
        Check("松开 rwin 后 Win 标记归零", !engine.ModifierHeldForTest(KeyModifiers.Win));

        /* ---------- ⑧ 右 Ctrl 作触发键 ---------- */
        s.Triggers.Clear();
        s.Triggers.Add(new TriggerKey
        {
            Key = "rctrl", LayerId = 5, HoldMs = 60, TapAction = "keepKey", Enabled = true,
        });
        var layer5 = s.Layers.First(l => l.Id == 5);
        layer5.Keys.Clear();
        layer5.Keys.Add(new KeyBinding { Combo = "caps_w", Action = "webPage" });

        physicallyDown.Add(VK.RControl);
        engine.SimulateKey(VK.RControl, true);
        CheckEqual("rctrl 作触发键进第 5 层", engine.ActiveLayer, 5);
        CheckEqual("激活的触发键是 rctrl", engine.ActiveTriggerKey, "rctrl");
        Check("按住 rctrl 期间不把自己算成「按住的 Ctrl」",
            !engine.ModifierHeldForTest(KeyModifiers.Ctrl));

        engine.SimulateKey(VK.RControl, true);        // 自动重复
        lock (fired) fired.Clear();
        bool rctrlW = engine.SimulateKey(0x57, true);
        DoEvents(80);
        CheckEqual("rctrl 层里按 W 拼出的是 caps_w（不是 caps_ctrl_w）",
            engine.LastLayerComboForTest, "caps_w");
        Check("rctrl 层里按 W 被吞掉", rctrlW);
        lock (fired)
            Check("rctrl 层里按 W 执行了 caps_w 的动作", fired.Contains("webPage"),
                string.Join(",", fired));
        engine.SimulateKey(0x57, false);
        engine.SimulateKey(VK.RControl, false);
        physicallyDown.Clear();
        CheckEqual("松开 rctrl 后退出层", engine.ActiveLayer, -1);
        Check("松开 rctrl 后 Ctrl 标记归零", !engine.ModifierHeldForTest(KeyModifiers.Ctrl));

        /* ---------- ⑨ 通用码（0x12）与专用码（0xA5）混发：同样是"触发键自己" ---------- */
        /* 有些键盘/驱动只发通用码、也有"按下 0xA5、重复/抬发送 0x12"的混发。
         * 判定用 SameKey 而不是 `==`，所以这一路也必须清得掉脏位。 */
        s.Triggers.Clear();
        s.Triggers.Add(new TriggerKey
        {
            Key = "ralt", LayerId = 6, HoldMs = 60, TapAction = "keepKey", Enabled = true,
        });
        var layer6 = s.Layers.First(l => l.Id == 6);
        layer6.Keys.Clear();
        layer6.Keys.Add(new KeyBinding { Combo = "caps_w", Action = "webPage" });

        physicallyDown.Add(VK.RMenu);
        engine.SimulateKey(VK.RMenu, true);           // 按下：专用码
        CheckEqual("混发：右 Alt 专用码进第 6 层", engine.ActiveLayer, 6);
        engine.SimulateKey(0x12, true);               // 自动重复：通用码
        Check("混发：通用码的重复不能把自己记成「按住的 Alt」",
            !engine.ModifierHeldForTest(KeyModifiers.Alt));
        /* 等过动作去重窗口（150ms）：上一小节也执行过 webPage，
         * 同签名动作挨得太近会被 ExecuteBinding 的防重逻辑丢掉，
         * 那是**另一条**正确的保护，不该在这里被误判成"没执行"。 */
        DoEvents(200);
        lock (fired) fired.Clear();
        engine.SimulateKey(0x57, true);
        DoEvents(80);
        CheckEqual("混发：拼出的是 caps_w", engine.LastLayerComboForTest, "caps_w");
        lock (fired)
            Check("混发：执行了 caps_w 的动作", fired.Contains("webPage"), string.Join(",", fired));
        engine.SimulateKey(0x57, false);
        engine.SimulateKey(0x12, false);              // 抬起：通用码
        physicallyDown.Clear();
        Check("混发：抬起后 Alt 标记归零", !engine.ModifierHeldForTest(KeyModifiers.Alt));

        engine.Dispose();
        queue.Dispose();
    }
}
