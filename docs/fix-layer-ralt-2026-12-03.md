# 修复：修饰键当触发键时，层内绑定全部失效（按住右 Alt 按 W 打出字符 w）

- 版本：1.7.88（当前已发布版本）→ 本修复不改版本号，发版由主理人负责
- 日期：2026-12-03
- 范围：`Core/Input/HotkeyEngine.Triggers.cs`、`Core/Input/HotkeyEngine.cs`、
  `Core/Input/HotkeyEngine.Layers.cs`、`Core/Input/HotkeyEngine.Bindings.cs`（仅新增一个只读自检缝）、
  `SelfTest.LayerTriggerMods.cs`（新增）、`SelfTest.cs`（注册一行）
- 未触碰：`UI/Windows/QbarWindow.xaml.cs`、以及 Qbar 别名相关文件（由另一位工程师处理）

---

## 1. 现场与复现

用户触发键配置（`--dump-triggers` 实读）：

```
capslock → 层1，tab → 层2，ralt → 层3，三条 HoldMs = 200
```

第 3 层 20 条绑定全部写成 `caps_*`（例：`caps_w → webPage`）。

操作：按住**右 Alt**，再按 **W**。
期望：执行 `caps_w`（打开网页）。
实际：**打出了字符 `w`**，功能一个都没执行。

对照：CapsLock 层（第 1 层）的 `caps_w` 一切正常 —— 只有"触发键是修饰键"的层坏。

---

## 2. 根因链路（三处叠加，缺一不可）

### 2.1 `_laltDown` 被触发键自己弄脏，没人清

- `HotkeyEngine.Triggers.cs:130` `UpdateModifierState(vk, down)`
  → `case VK.LMenu or VK.RMenu or 0x12: _laltDown = down;`（`:140-142`）
- 调用点：`HotkeyEngine.KeyEvents.cs:366`，即"每个按键事件的最前面"。
  右 Alt 的按下**当然**会走到这里，于是 `_laltDown = true`。
- `OnTriggerDown` / `OnTriggerUp` 里确实有 `ClearModifierFlag(vk)`
  （`Triggers.cs:262 / 291 / 316`）兜底，但那是一条**顺序依赖**的兜底：
  自动重复早退、抬起阈值补判、"重新按下"复位、抬起事件丢失后重来……
  任何一条路径少跑一次，脏值就留在原地。

### 2.2 `SyncModifierFlagsWithPhysical` 对"触发键家族"只做"跳过更新"

`HotkeyEngine.cs:940` 起（改造前 `:957-966`）：

```csharp
if (!SameFamily(skip, VK.LMenu) && !SwallowedInFamily(VK.LMenu))
    _laltDown = PhysDownFamily(VK.LMenu);      // skip 就是触发键 → 整句被跳过
```

`skip = _triggerHeld ? _activeTriggerVk : -1`。触发键是右 Alt 时
`SameFamily(0xA5, VK.LMenu)` 恒真 ⇒ **这一句永远不执行**，于是
2.1 置上的 `true` 一直留着。

同一段里的 AltGr 判断（`:953`）只覆盖"右 Alt + **物理 Ctrl**"一种情形：
AltGr 的假 Ctrl 那一支也只是"跳过更新"，同样把 `_ctrlDown = true` 留在了原地。

⇒ 层内按 W 时 `mods = Alt`，`KeyName.BuildComboEx(mods, "w")`（`KeyName.cs:400`）
拼出 **`caps_lalt_w`**；而绑定是 **`caps_w`** ⇒ `FindInLayer` 查不到
⇒ 走"层内未绑定 = 吞掉"分支（`Bindings.cs:1093` `return true`）。

### 2.3 原生吞键表的掩码对不上 → C# 的 `return true` 不算数

- `HotkeyEngine.Layers.cs:157` 推层内绑定时：`Add(p.Key, SwallowMaskForCombo(combo))`。
- `SwallowMaskForCombo`（改造前 `:59`）的语义是"**只在修饰键处于这一态时才吞**"：
  `caps_w`（无修饰）→ `1 << 0` = `0x0001`。
- iphook 侧 `src/iphook/src/lib.rs:351 should_swallow()`：
  `state = mods_state() & !mod_self_index(self_bit)` —— 按 W 时 `state` 里**带着 Alt**
  （`PHYS_MODS` 一看到 0xA5 就置了 `MOD_RALT`，它并不知道那个键被我们当成了触发键），
  即 `state = 4` ⇒ `mask & (1 << 4)` = `0x0001 & 0x0010` = **0** ⇒ **不吞**。
- 而原生模式下 C# 的返回值**被丢弃**：
  `KeyboardHook.StartNativePump` 里 `KeyEvent?.Invoke(...)` 的原注释就是
  「返回值忽略：吞键在原生层按表执行」。

⇒ 这个键漏给前台 → 屏幕上多出一个 `w`。

**CapsLock 层为什么不犯**：CapsLock 不在那 16 位掩码里（`mod_bit(0x14) = 0`），
`state` 仍是 0，`0x0001 & 0x0001` 命中 ⇒ 照常吞。这正是"只有修饰键当触发键的层坏"的原因。

> 两个症状（功能不执行 + 打出字符）来自同一条链的两半：
> 2.1/2.2 让**查不到绑定**，2.3 让**吞不住键**。只修一半都不够。

---

## 3. 三条改动

### 改动 ① `UpdateModifierState`：触发键自己不是组合键的一部分

`HotkeyEngine.Triggers.cs:130` 函数开头新增：

```csharp
if (_triggerHeld && IsModifierKey(vk) && SameKey(vk, _activeTriggerVk))
{
    ClearModifierFlag(vk);      // 不是"不置"，而是"显式清掉"
    return;
}
```

- 用 `SameKey` 而不是 `==`：同一个物理键可能以专用码 0xA5 或通用码 0x12 到来；
- 新增两个纯函数：`IsModifierKey(int)`、`KeyModifierOfVk(int)`
  （`Triggers.cs`，与 `ClearModifierFlag` / `UpdateModifierState` 的 switch 分支
  **逐一对应**，避免"三处漏一处"这种最难查的半截生效）。

### 改动 ② `SyncModifierFlagsWithPhysical`：从"跳过"改成"显式置 false"

`HotkeyEngine.cs:940` 整段重写为：

```csharp
int skip = _triggerHeld ? _activeTriggerVk : -1;
bool altGr = SameFamily(skip, VK.RMenu) && PhysDownFamily(VK.RMenu) && PhysDownFamily(VK.LControl);

SyncModifierFlag(VK.LControl, ref _ctrlDown, self: SameFamily(skip, VK.LControl) || altGr);
SyncModifierFlag(VK.LShift,   ref _shiftDown, self: SameFamily(skip, VK.LShift));
SyncModifierFlag(VK.LMenu,    ref _laltDown, self: SameFamily(skip, VK.LMenu));
SyncModifierFlag(VK.LWin,     ref _lwinDown, self: SameFamily(skip, VK.LWin));
SyncModifierFlag(VK.RWin,     ref _rwinDown, self: SameFamily(skip, VK.RWin));
```

新增 `SyncModifierFlag(int family, ref bool flag, bool self)`，优先级从硬到软：

1. `<c>SwallowedInFamily(family)</c>`（层内按下、被我们吞着的修饰键）→ **只信事件流，不碰**；
2. `self`（触发键自己的家族，或 AltGr 合成的假 Ctrl）→ **显式置 false**；
3. 其余 → 物理状态可信，照实校正。

顺序不能反：触发键是 ralt 时，层内按下的 **LAlt** 同属 Alt 家族，
但它**真的**按着（只是被吞了、物理读数不可信），清掉就等于
"RAlt 层里的 caps_lalt_xxx 全废"。①排在②前面正是为了保住这一格。

### 改动 ③ `SwallowMaskForCombo`：把触发键自己的修饰位并进掩码

`HotkeyEngine.Layers.cs:59` 签名扩成 `SwallowMaskForCombo(string combo, KeyModifiers triggerMods = KeyModifiers.None)`：

```csharp
int mods = (int)p.Mods & 0xF;
int trigger = (int)triggerMods & 0xF;
if (trigger == 0) return 1 << mods;              // 触发键不是修饰键 → 与改造前逐位一致
int need = mods | trigger;
int mask = 0;
for (int state = 0; state < 16; state++)
    if ((state & need) == need) mask |= 1 << state;
return mask;
```

- `HotkeyEngine.Layers.cs:152` 那段先算 `KeyModifiers triggerMods = ActiveTriggerMods();`
  再对每条层内绑定调 `Add(p.Key, SwallowMaskForCombo(combo, triggerMods))`；
- `ActiveTriggerMods()` 读 `_activeTriggerVk`（实际事件码），不是配置字符串；
- 为什么要点亮"所有超集"而不只是 `1 << (mods|trigger)`：
  右 Alt 在绝大多数键盘上就是 **AltGr**，系统会**同时合成一个 Ctrl**，
  iphook 侧看到的 `state` 是 `Ctrl|Alt = 5`。只点第 4 位仍然对不上、仍然漏键。
  多点亮那几位的后果只是"层内某个没绑定的组合什么都不做"，
  与本层"键盘交给这一层"的语义一致；少吞的后果是"屏幕上多出一个字母"。

### 顺带复核（未改动，按主理人要求）

`HotkeyEngine.Layers.cs:135` 那段"触发键本身 `Add(t.Key, 0xFFFF)`"**保持原样**，理由：

- C# 的 `IsTrigger` 同样**不看修饰键**（只看 vk），所以 "Shift+Caps 里的 Caps"、
  "Alt+Tab 里的 Tab" 本来就会被当成触发键按下并进层；
- 表里若只点第 0 位，那一颗键会**按下放行、抬起吞掉**
  （`finalize_swallow` 的账本 `take_swallowed_down` 对不上），
  前台收到一个没有按下的抬起 —— 比多吞严重得多（游戏 / 远程桌面会判定输入异常）；
- 真正代价是"触发键配成 Tab/Alt 之后，带修饰的同一颗键也被它接管"，
  那是"把这个键改成触发键"这个选择的固有语义，不是这条掩码造成的。

### 自检缝（生产路径无行为变化）

`HotkeyEngine.Bindings.cs` 新增只读属性 `LastLayerComboForTest`：记下
"这一颗键**实际拿去查绑定**的 combo ID"。没有它，"拼错了修饰位"和
"绑定根本不在这层"在外部表现完全一样（都是"没执行 + 漏了字符"），
自检只能断言"动作执行了没"，回归时还得靠人肉猜。

---

## 4. 验证（全部有断言，`--selftest --only=TestLayerTriggerModifierMask`）

新增用例 `SelfTest.LayerTriggerMods.cs` / `TestLayerTriggerModifierMask`（60 项断言）：

| 断言 | 结果 |
|---|---|
| 掩码：capslock 层 `caps_w` = `0x0001`、`caps_ctrl_k` = `0x0002`、`caps_ctrl_shift_k` = `0x0008`（**逐位不变**） | PASS |
| 掩码：ralt 层 `caps_w` **包含 Alt 位**（`& 0x0010`）、且不糊成 `0xFFFF` | PASS |
| 掩码：ralt 层 `caps_w` 也覆盖 `Ctrl+Alt`（AltGr 假 Ctrl，`& 0x0020`） | PASS |
| 掩码：ralt 层 `caps_w` 不含"无修饰"位（只在按住 Alt 那一族态下吞） | PASS |
| 掩码：rctrl 层 `caps_w` 含 Ctrl 位；rwin 层 `caps_w` 含 Win 位 | PASS |
| 掩码：ralt 层 `caps_ctrl_k` 覆盖 `Ctrl+Alt`、**不覆盖**"只 Ctrl"、**不覆盖**"只 Alt" | PASS |
| 掩码：同一个 ralt 层里 `caps_w` 与 `caps_ctrl_k` 的掩码**不同**（修饰位没被糊平） | PASS |
| `ralt` 作触发键 → 进第 3 层，`ActiveTriggerKey == "ralt"` | PASS |
| 按住 `ralt`（含自动重复）时 `ModifierHeldForTest(Alt) == false` | PASS |
| 按 W → `LastLayerComboForTest == "caps_w"`（**不是 `caps_lalt_w`**） | PASS |
| 按 W → 被层吞掉（`SimulateKey` 返回 true ⇒ 不会再漏成字符 w） | PASS |
| 按 W → 执行了 `caps_w` 的动作 | PASS |
| 同层按 Ctrl+K → `caps_ctrl_k`，执行 `copy` 且**不回退**到 `caps_w`（"只在 Ctrl 态命中"） | PASS |
| 松开 Ctrl → Ctrl 标记清零；同层 Shift+E → `caps_shift_e`（Shift 没被糊掉） | PASS |
| 松开 ralt → 退出层、`ModifierHeldForTest(Alt) == false`、**四个修饰位全部归零、无残留** | PASS |
| 层外再按 W 不被接管（回归：没有把整个键盘扣住） | PASS |
| **AltGr**（右 Alt 按下时系统同时合成物理 Ctrl）→ 拼出的仍是 `caps_w`，动作执行，松开后 Ctrl 归零 | PASS |
| 触发键为 `rwin`：进第 4 层、Win 标记不脏、拼出 `caps_w`（不是 `caps_win_w`）、被吞、执行、松开归零 | PASS |
| 触发键为 `rctrl`：进第 5 层、Ctrl 标记不脏、拼出 `caps_w`（不是 `caps_ctrl_w`）、被吞、执行、松开归零 | PASS |
| 专用码 0xA5 按下 + 通用码 0x12 重复/抬起（混发）→ 拼出 `caps_w`、执行、抬起后归零 | PASS |

> 其中 **AltGr 那一条**是本次修复**真正由红转绿**的用例：
> 改造前 `altGr` 只让代码"跳过更新"，`_ctrlDown` 保留着假 Ctrl 的 `true`
> ⇒ 拼出 `caps_ctrl_w` ⇒ 查不到 ⇒ 不执行 + 漏字符。
> 掩码那几条（ralt 层 `caps_w` 必须含 Alt 位）在改造前同样不可能通过。

回归：

| 命令 | 结果 |
|---|---|
| `dotnet build src\InputPlus\InputPlus.csproj -c Debug -t:Rebuild` | **0 error** |
| `dotnet build src\InputPlus\InputPlus.csproj -c Release -t:Rebuild` | **0 error** |
| `InputPlus.exe --selftest --only=TestLayerTriggerModifierMask` | 通过 60 / 失败 0 |
| `InputPlus.exe --selftest --only=Input` | 通过 108 / 失败 0 |
| `InputPlus.exe --selftest --only=Alias` | 通过 142 / 失败 0 |
| `InputPlus.exe --selftest`（全量） | **通过 8042 / 失败 0**，退出码 0 |

全量结果：`通过 8042 项，失败 0 项`（`%TEMP%\InputPlus-selftest-*\selftest.log`，退出码 0）。

---

## 5. 残留风险

1. **AltGr 字符输入会被触发键吃掉。** 右 Alt 一旦配成触发键，它就不再是 AltGr：
   `Add(t.Key, 0xFFFF)` 让它任何修饰态下都被吞，层内也没绑定 ⇒ 打不出 `@` / `€`
   这类 AltGr 字符。这是"把右 Alt 改成触发键"的固有代价（改造前也一样），
   本次**未改动**，但如果用户抱怨，可选方案是给触发键条目加一个
   "按住其它修饰键时放行为 AltGr"的开关。需要主理人拍板。
2. **掩码变宽了一档。** 触发键是修饰键时，层内绑定的掩码点亮的是一组"超集态"
   （ralt 层的 `caps_w` 覆盖 4/5/6/7/12/13/14/15）。含义是"按住右 Alt 期间，
   即使同时按着 Ctrl/Shift/Win，这些键也归本层"。C# 侧仍然按精确 combo 查表
   （Ctrl+Alt+W 会去查 `caps_ctrl_w`，查不到 ⇒ 空操作），所以**行为没有分叉**，
   只是"多吞"了一点 —— 与"层接管键盘"的语义一致。若将来有人抱怨
   "按住右 Alt 时 Ctrl+Alt+W 失效了"，看这一段，**不要**把超集改回单点：
   单点在 AltGr 键盘上（state = 5）会重新漏键。
3. **触发键家族被强制置 false**，所以"触发键是 ralt 的同时再按住 lalt"这一格
   不会命中 `caps_lalt_xxx`（`_laltDown` 被强制 false）。这一格在改造前是
   "留着脏值"，本来也不可靠；现在的行为是**确定**的空操作。极罕见配置，
   若真有人需要，改法是在 `SyncModifierFlag` 的 ① 之前再判一次 `SameKey`。
4. **`LastLayerComboForTest` 是新增的只读属性**，只在 `OnKeyDownInLayer` 里赋值，
   不参与任何判定；但它每次层内按键都会写一次字符串（本来就要拼 comboId，
   这里是复用同一个字符串，没有额外分配）。
5. 全量自检里有若干用例依赖真实桌面/剪贴板/网络，其红绿与本次改动无关；
   本次只对 `Input` / `Alias` 两个子集与新增用例做了逐一核对。

---

## 6. 改动清单（file:line，以改造后文件为准）

| 文件 | 位置 | 内容 |
|---|---|---|
| `Core/Input/HotkeyEngine.Triggers.cs` | `:132`（`UpdateModifierState` 开头） | 新增"触发键自己不算修饰键"的拦截（清成 false） |
| `Core/Input/HotkeyEngine.Triggers.cs` | `:219` / `:236` | 新增 `IsModifierKey(int)`、`KeyModifierOfVk(int)` |
| `Core/Input/HotkeyEngine.cs` | `:940`（`SyncModifierFlagsWithPhysical`） | 整段改成 `SyncModifierFlag` 五连调；触发键家族与 AltGr 假 Ctrl 显式置 false |
| `Core/Input/HotkeyEngine.cs` | `:995`（`SyncModifierFlag`，新增） | 三条优先级：吞着的 → 不动；触发键自己 → false；其余 → 物理状态 |
| `Core/Input/HotkeyEngine.Layers.cs` | `:77`（`SwallowMaskForCombo`） | 新增 `triggerMods` 形参，点亮"必要条件的所有超集" |
| `Core/Input/HotkeyEngine.Layers.cs` | `:207`（`PushSwallowTableToNative` 层内段） | 先算 `ActiveTriggerMods()`，再并进每条绑定的掩码 |
| `Core/Input/HotkeyEngine.Layers.cs` | `:101`（`ActiveTriggerMods()`，新增） | 当前按住触发键的修饰位 |
| `Core/Input/HotkeyEngine.Bindings.cs` | `:1105`（`OnKeyDownInLayer` 查表处） | 记录 `LastLayerComboForTest`（只读自检缝，声明在 `:930`） |
| `SelfTest.LayerTriggerMods.cs` | 新文件 | `TestLayerTriggerModifierMask`，60 项断言 |
| `SelfTest.cs` | 键盘层章节 | 注册一行 `T(nameof(TestLayerTriggerModifierMask), …)` |
