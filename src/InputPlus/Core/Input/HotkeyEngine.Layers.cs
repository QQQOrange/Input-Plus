using System;
using System.Collections.Generic;
using System.Linq;
using InputPlus.Core.Settings;

namespace InputPlus.Core.Input;

/// <summary>
/// 层的"查找"部分（partial 拆分之五）。
///
/// 单独拆出来的是**纯查询**：给定层号与 combo，找出绑定；以及子层键的识别与拼装。
/// 它们不改变任何状态，是最容易单独验证的一块 —— 剩下的 `OnKeyDownInLayer`
/// 才是真正的状态机，仍然留在主文件里。
/// </summary>
public sealed partial class HotkeyEngine
{
    /// <summary>当前按住的非修饰键子层键（空 = 没有子层）。</summary>
    private string _subLayerKeyDown = "";

    /// <summary>当前激活的子层键（界面/OSD 用来显示"已切到 Tab 子层"）。</summary>
    public string ActiveSubLayer => _subLayerKeyDown;

    /// <summary>
    /// 这个键是不是当前层配置的子层键（且不是修饰键）。
    ///
    /// 只处理"非修饰键"的子层键；Ctrl/Shift/Alt/Win 由上面的分支单独记录，
    /// 它们通过位标记参与 combo 前缀。
    /// </summary>
    private bool IsSubLayerKey(AppSettings s, string keyName)
    {
        var layer = s.Layers.FirstOrDefault(l => l.Id == _activeLayer);
        if (layer == null) return false;

        foreach (var sub in layer.EffectiveSubLayers)
        {
            if (string.IsNullOrWhiteSpace(sub.Key)) continue;

            // 只取单键形式（多段的是 ctrl_shift 这类修饰组合，不在这里处理）
            if (sub.Key.Contains('_')) continue;

            if (string.Equals(sub.Key, keyName, StringComparison.OrdinalIgnoreCase))
                return true;
        }
        return false;
    }

    // ─────────────────────── 原生钩子的吞键表 ───────────────────────

    /// <summary>
    /// 组合键 → 原生吞键表的 16 位修饰键掩码（bit1=Ctrl bit2=Shift bit4=Alt bit8=Win）。
    ///
    /// 掩码的语义是"**在这一态下**才吞"，位号就是"按住哪些修饰键"的位值：
    ///   caps_a            → 0x0001（第 0 位：没按修饰键）
    ///   caps_ctrl_k       → 0x0002（第 1 位：Ctrl）
    ///   caps_ctrl_shift_k → 0x0008（Ctrl+Shift = 1|2 = 3，1&lt;&lt;3）
    ///   caps_lalt_q       → 0x0010（Alt = 4，1&lt;&lt;4）
    /// 解析不出来 → 0xFFFF（整键都吞：宁可多吞，也不能把按键漏给前台）。
    ///
    /// ★ 2026-12-03：<paramref name="triggerMods"/> = **触发键自己的修饰位**。
    ///
    /// 为什么必须并进去：用户把右 Alt 配成触发键时，按住期间"当前修饰键状态"
    /// 里**永远带着 Alt**（iphook 的 PHYS_MODS 在按键事件里就把 RAlt 记上了，
    /// 它并不知道那个键被我们当成了触发键）。而层里 `caps_w` 的掩码是按
    /// "没按修饰键"（1&lt;&lt;0）编的 —— 状态是 4 就永远对不上，
    /// iphook 于是**不吞**，那个键漏给前台：功能不执行、屏幕上多出一个字母。
    /// （CapsLock 层不犯，因为 CapsLock 不在那 16 位里，状态仍是 0。）
    ///
    /// 并法：把"组合键的修饰位"和"触发键的修饰位"按位或成一个**必要条件**，
    /// 然后把这个条件的**所有超集**一起点亮。
    ///   · 触发键不是修饰键（绝大多数配置）→ 走老路径 `1 << mods`，**逐位不变**；
    ///   · 触发键是 Alt + 组合键无修饰 → 点亮 4/5/6/7/12/13/14/15 这几位。
    ///     多点亮那几位是有意的：右 Alt 在不少键盘上是 AltGr，系统会同时合成
    ///     Ctrl+Alt（状态 = 5），只点第 4 位的话仍然对不上、仍然会漏键。
    ///     多吞的后果只是"层内某个没绑定的组合什么都不做"，与本层
    ///     "键盘交给这一层"的语义一致；少吞的后果是"屏幕上多出一个字母"。
    /// </summary>
    internal static int SwallowMaskForCombo(string combo, KeyModifiers triggerMods = KeyModifiers.None)
    {
        var parsed = KeyName.ParseCombo(combo);
        if (parsed is not { Key.Length: > 0 } p) return 0xFFFF;

        int mods = (int)p.Mods & 0xF;
        int trigger = (int)triggerMods & 0xF;

        // 触发键不是修饰键（或没有触发键会话）→ 与改造前逐位一致
        if (trigger == 0) return 1 << mods;

        int need = mods | trigger;
        int mask = 0;
        for (int state = 0; state < 16; state++)
            if ((state & need) == need) mask |= 1 << state;
        return mask;
    }

    /// <summary>
    /// 当前按住的触发键自己的修饰位（没有触发键会话 / 触发键不是修饰键 → None）。
    ///
    /// 读 <c>_activeTriggerVk</c> 而不是配置里的字符串：配置写 `ralt`、实际事件
    /// 可能是通用码 0x12，两者同属 Alt 家族（<see cref="KeyModifierOfVk"/> 都认）。
    /// </summary>
    private KeyModifiers ActiveTriggerMods()
        => _triggerHeld ? KeyModifierOfVk(_activeTriggerVk) : KeyModifiers.None;

    private int _swallowPushBusy;

    /// <summary>
    /// 排一次"重推吞键表"。**必须异步** —— 调用点有的在钩子回调路径上
    /// （`_layerActive` 的 setter 就可能由 `KeyEvents` 触发），在那里遍历几十条绑定
    /// 会把回调拖长，正是这套原生钩子要躲开的东西。
    ///
    /// 用 `_swallowPushBusy` 去重：连续进层/退层只排一次，表总是按**最新状态**重算。
    /// </summary>
    private void ScheduleSwallowTablePush()
    {
        if (!_hook.NativeMode)
        {
            return;
        }
        if (Interlocked.Exchange(ref _swallowPushBusy, 1) == 1)
        {
            return;
        }
        try
        {
            _queue.Post(() =>
            {
                Interlocked.Exchange(ref _swallowPushBusy, 0);
                try { PushSwallowTableToNative(); }
                catch (Exception ex) { CoreLog.Swallow(ex, "推吞键表"); }
            });
        }
        catch (Exception ex)
        {
            Interlocked.Exchange(ref _swallowPushBusy, 0);
            CoreLog.Swallow(ex, "排吞键表");
        }
    }

    /// <summary>
    /// 把"当前状态下要吞哪些键"编成表推给原生钩子。
    ///
    /// 表 = 触发键 ∪ 当前层绑定的键 ∪ 当前层的子层键。
    ///
    /// 原生模式下 C# 的 `KeyEvent` 返回值**被忽略**，这张表就是唯一的吞键依据 ——
    /// 漏一个键就会漏给前台（按 Caps+A，前台照样收到 a）。所以宁可多算几个，
    /// 也不能少：多吞的后果是"某个键失灵"，少吞的后果是"屏幕上多出一个字母"。
    /// </summary>
    private void PushSwallowTableToNative()
    {
        if (!_hook.NativeMode)
        {
            return;
        }

        var s = _settings();

        /* 收集 vk → 修饰键掩码。
         *
         * 掩码的位约定与原生层一致：1=Ctrl 2=Shift 4=Alt 8=Win（就是 KeyModifiers 的值）。
         * 为什么不能只收 vk：层里绑了 `caps_a` 之后，按 Ctrl+A 会被一起吞掉 ——
         * 用户看到的是"进了层，Ctrl+C / Ctrl+V 全没了"。AutoHotkey 的热键表
         * 本来就是 vk × 修饰键 的二维结构，这里补上同一维度。 */
        var masks = new Dictionary<int, int>();

        void Add(string name, int mask)
        {
            if (string.IsNullOrWhiteSpace(name)) return;
            int? vk = KeyName.VkOf(name);
            if (vk is not (> 0 and <= 255)) return;
            masks[vk.Value] = masks.TryGetValue(vk.Value, out int old) ? (old | mask) : mask;
        }

        // 1) 触发键本身一定要吞（而且不看修饰键）：否则 CapsLock 会真切大小写、Tab 会真跳焦点
        //
        // ★ 2026-12-03 复核过"0xFFFF 会不会把触发键在别的修饰态下也吞掉（不该）"：
        // 结论是**保持 0xFFFF**。C# 这边的 `IsTrigger` 同样不看修饰键（只看 vk），
        // 所以 "Caps+Shift 里的 Caps"、"Alt+Tab 里的 Tab" 本来就会被当成触发键按下并进层；
        // 表里若只点第 0 位，那一颗键会**按下放行、抬起吞掉**（finalize_swallow 的账本对不上），
        // 前台会收到一个没有按下的抬起 —— 比多吞严重得多。
        // 真正的代价是"触发键配上 Tab/Alt 之后，带修饰的同一颗键也被它接管"，
        // 这是"把某个键改成触发键"这个选择的固有语义，不是这条掩码造成的。
        foreach (var t in s.Triggers)
        {
            Add(t.Key, 0xFFFF);
        }

        // 2) 当前层的绑定键：按组合键自带的修饰键决定"哪一态吞"
        //
        // ⚠ 2026-12-02 撤回"触发键一按下就预推层内绑定"：
        // 菜单这类动作会在动作队列上同步阻塞，而撤表也是排队推的 ——
        // 结果层内绑定（含鼠标键）在菜单开着时一直留在原生表里，C# 却已经不在层里，
        // 点击/按键被原生吞掉又没人处理：星标点不动、点外面菜单不关、全程键鼠失灵。
        // 宁可留"进层那颗键偶尔漏一次"的小毛病，也不能把整台机器的输入锁死。
        //
        // ⚠ v1.7.80：附加菜单开着时（PopupInputGate）**整段都不推**。
        // 这是上一条的根源修复：只要菜单还开着，层内绑定就不该出现在原生表里 ——
        // 否则 C# 这边就算放行，按键也已经在 iphook 那一层被吞掉了。
        if (_layerActive && !PopupInputGate.IsOpen)
        {
            var layer = s.Layers.FirstOrDefault(l => l.Id == _activeLayer);
            if (layer != null)
            {
                /* 触发键自己的修饰位：按住它期间，"当前修饰键状态"里永远带着
                 * 这一位（iphook 不知道那个键被我们当成了触发键）。
                 * 层内绑定的掩码必须把它并进去，否则一个都不吞 —— 见
                 * SwallowMaskForCombo 的说明。 */
                KeyModifiers triggerMods = ActiveTriggerMods();

                foreach (var b in layer.Keys)
                {
                    string combo = b?.Combo ?? "";
                    if (combo.Length == 0) continue;

                    var parsed = KeyName.ParseCombo(combo);
                    if (parsed is { Key.Length: > 0 } p)
                    {
                        /* 组合键带修饰键：只吞那一态（并把触发键自己那一位并进去）。
                         * 例：caps_ctrl_k → 只吞"按住 Ctrl 时的 K"，裸 K 放行。 */
                        Add(p.Key, SwallowMaskForCombo(combo, triggerMods));
                    }
                    else
                    {
                        /* 解析不出来（旧数据 / 特殊写法）：退回"整键都吞"，
                         * 宁可多吞一个也不要漏给前台。 */
                        int at = combo.LastIndexOf('_');
                        Add(at >= 0 ? combo[(at + 1)..] : combo, 0xFFFF);
                    }
                }

                // 子层键是"前缀"，必须无条件吞
                foreach (var sub in layer.EffectiveSubLayers)
                {
                    if (!string.IsNullOrWhiteSpace(sub.Key) && !sub.Key.Contains('_'))
                    {
                        Add(sub.Key, 0xFFFF);
                    }
                }
            }
        }

        /* ★ 2026-12-03（v2）：把"预装吞空格"并进表。
         *
         * 别名展开在原生钩子下不能靠 C# 的返回值吞键（`KeyboardHook.StartNativePump`
         * 丢弃返回值），也不能靠"删多一个字符"去补那个漏出去的触发空格 ——
         * 中文输入法会把那个空格拿去提交组字，屏幕上是 5 个字却删了 6 个，
         * 多出来的一个是从用户正文里吃的（用户实测：多删一个字符）。
         *
         * 现在改成"让它根本不落屏"：缓冲区尾巴命中一条触发词时，引擎把
         * VK_SPACE 以 0xFFFF（任何修饰键状态都吞）预装进这张表；
         * 不命中/处理不了时补发一颗真实空格。详见 HotkeyEngine.SpaceArm.cs。
         *
         * 这里必须把字段并进**全量推表**：层进出、菜单开关、设置变化都会重推，
         * 漏了这一步就会把 armed 的那一位冲掉 —— 表现是"有时候展开后多一个空格"。 */
        MergeSwallowExtra(masks, Volatile.Read(ref _swallowExtraVk));

        NativeHook.PushSwallowTable(masks, enable: true);

        /* 明文留痕：排查"触发键没被吞"时，要同时看到**名字**和**解析结果** ——
         * 只有 vk 列表的话，分不清"配置里没有这个名字"和"名字解析不出来"。
         * 顺带把设置整体的形状打出来：实测运行实例里 Triggers 只有 1 条，
         * 而磁盘配置有 3 条，得先分清是"设置不完整"还是"字段被过滤"。 */
        var layerShapes = string.Join("|", s.Layers.Take(4).Select(l => $"L{l.Id}:{l.Keys.Count}k"));
        KeyboardHook.TraceNote(
            $"swallow-table: triggers={s.Triggers.Count}[{string.Join(",", s.Triggers.Select(t => t.Key))}] " +
            $"layers={s.Layers.Count}[{layerShapes}] " +
            $"vks=[{string.Join(",", masks.Select(kv => "0x" + kv.Key.ToString("X2") + ":0x" + kv.Value.ToString("X4")))}] " +
            $"extraVk=0x{Volatile.Read(ref _swallowExtraVk):X2} " +
            $"layerActive={_layerActive} activeLayer={_activeLayer}");
    }

    /// <summary>拼"子层键 + 修饰键 + 键"的 combo ID。</summary>
    private static string ComboForSubLayer(string subKey, KeyModifiers mods, string keyName)
        => KeyName.BuildComboEx(mods, subKey + "_" + keyName);
    /// <summary>当前按住的修饰键集合（引擎自己维护的状态）。</summary>
    private KeyModifiers HeldModifiers()
    {
        var m = KeyModifiers.None;
        if (_ctrlDown) m |= KeyModifiers.Ctrl;
        if (_shiftDown) m |= KeyModifiers.Shift;
        if (_laltDown) m |= KeyModifiers.Alt;
        if (_lwinDown || _rwinDown) m |= KeyModifiers.Win;
        return m;
    }

    /// <summary>
    /// 层内绑定的查找缓存：层 ID → (组合键 ID → 绑定)。
    ///
    /// <see cref="FindInLayer"/> 在层模式下**每一次按键**都要跑。
    /// 原实现是 `Layers.FirstOrDefault(...)` 再 `Keys.FirstOrDefault(...)`，
    /// 即两次线性扫描（第 1 层通常有上百条绑定），而且用
    /// `StringComparison.OrdinalIgnoreCase` 做逐字符比较 ——
    /// 单次开销不大，但它在钩子回调路径上，累积起来会顶到
    /// LowLevelHooksTimeout（默认 300ms）的风险。
    ///
    /// 这里预先把每层的绑定建成**大小写不敏感的字典**，查找降为 O(1)。
    /// 用"层对象 + Keys 列表实例 + 条数"作为失效判据：
    /// 重新加载配置会换新实例，用户增删绑定会改变条数，两种情况都能自动重建。
    /// </summary>
    private readonly Dictionary<int, (Dictionary<string, KeyBinding> Map, List<KeyBinding> Src, int Version)>
        _layerMapCache = new();

    /// <summary>
    /// 查这一层里某个组合键绑了什么。设备方案优先于全局层绑定。
    ///
    /// 继承规则（和改键一致）：
    ///   · 这台设备有专属方案，且方案里绑了这个组合 → 用方案里的；
    ///   · 方案里没绑 → <see cref="DeviceProfile.Inherit"/> 为真才回退全局，
    ///     否则视为"空操作"（独立方案的语义就是不继承）；
    ///   · 设备没有专属方案 → 先用通用方案里的绑定，再回退全局。
    ///
    /// 拿不到设备（null）时行为与改动前完全一致。
    /// </summary>
    private KeyBinding? FindInLayer(AppSettings s, int layerId, string comboId, string? device = null)
    {
        if (device != null)
        {
            var hit = DeviceProfiles.ResolveDeviceBinding(s, layerId, comboId, device, out bool blocked);
            if (hit is { IsBound: true }) return hit;

            /* 独立方案、或者这台设备上显式清了这条键：到此为止。
             * 再往下看全局层绑定的话，"给这只键盘另起一套键位"会一直漏。 */
            if (blocked) return null;
        }

        var map = LayerBindingMap(s, layerId);
        return map != null && map.TryGetValue(comboId, out var found) ? found : null;
    }
}
