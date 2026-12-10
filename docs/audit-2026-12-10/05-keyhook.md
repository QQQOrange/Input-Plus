# 05 · 键盘钩子 vs AutoHotkey 对账（只读审计）

- 基线：`v1.7.128` / HEAD `90103b9`；原生层 `src/iphook/src/lib.rs`（1,318 行），C# 侧 `Core/Input/`，宿主 `Core/HookHost.cs` + `UI/AppHost.HookHost.cs`
- 上游：`D:\Local AI\_归档\AutoHotkey-alpha\source\hook.cpp`
- 纪律：未修改任何 `src/` 文件；每条结论带当前 HEAD 行号；推断处已标注「推断」

## 0. 结论（三问三答）

**① 与上游最关键的行为差异（3 条）**

1. **"吞键"有两套语义，而原生模式只实现了其中一套**：C# 版能让 `KeyEvent` 返回值直接吞键（`KeyboardHook.cs:925,951`），原生版把返回值**丢弃**（`KeyboardHook.cs:739`），只认预下发的静态表。而那张表只含 `触发键 ∪ 层内已绑定键 ∪ 子层键 ∪ 预装空格`（`HotkeyEngine.Layers.cs:182-254`）——**不含**层内未绑定键、层内修饰键、Esc 安全阀、基础改键源键、替换层源键。这些键在 C# 模式下按设计被吞，在原生模式（默认路径）下全部漏给前台。`KeyEvents.cs:304-305` 的注释写着「原生模式下连 iphook 的吞键表里都有」，**这句与实现不符**。
2. **K2 的 Win 键伪装照抄了结论、没照抄手法**：AHK 在**修饰键抬起**事件里调用进程内 `KeyEventMenuMask`（`hook.cpp:2048-2055`，注释「we haven't done CallNextHookEx() yet」），InputPlus 在**被吞键按下**时于**钩子回调内**发 `SendInput`（`lib.rs:476-498`）。回调里 SendInput 是唯一可能把回调拖过 300ms 的调用，而它的耗时恰好被统计口径排除（见 N6）。托管回退路径完全没有伪装。
3. **宿主 IPC 仍是"A 侧没落地"的形态**：`ACT/READY/BYE/HELLO` 无版本、无 seq、无 ack（`HookHost.cs:24-32,126,343`），配置靠 `settings.json` mtime 轮询+700ms 节流重读全量（`HookHost.cs:246-372`）。历史 `audit-2026-12-03/01-architecture.md` A05 的第 1~3 条**全部未落地**。

**② 现存最严重的 bug**：N1 —— 原生模式下"层内接管键盘"语义静默失效（含 Esc 安全阀与基础改键源键）。用户在默认配置下按住的触发键时，未绑定的字母会真的打进前台；`Esc` 既退出层又关掉前台窗口；`Caps→Esc` 这类改键会**同时**发出原键与新键。

**③ 最值得先做的 3 件事**
1. 补表覆盖（N1）：先补"显式清单"（Esc / 层内修饰键 / 改键源键 / 替换层源键），再评估 blanket。
2. 熔断/降级时**撤掉原生表**（N2）：现在 C# 的 fail-open 在原生模式下是一句空话。
3. 清 `SWALLOWED_DOWN` 的会话切换残留（历史 BUG-06，仍未修）：3 行 Rust 改动。

## 1. 历史项复核表

| 项 | 历史结论 | 当前状态（HEAD 行号） |
|---|---|---|
| **K1** 泵空转 | 改成 `WaitForSingleObject` + `SetEvent` | **已修**。`lib.rs:134-197`（`WAKE`/`wake_handle`/`iphook_wait`）、`lib.rs:219` `wake_pump`；C# `KeyboardHook.cs:688-708`（旧 dll 与"钩子不在"时退回 `Sleep(2)`，注释解释了为什么要退） |
| **K2** Win 伪装 | 吞 `#键` 后补一次 Ctrl | **已实现，实现方式与上游不同**。`lib.rs:459-503` + 调用点 `lib.rs:672-679`；两道闸（只在真吞+Win 按下；250ms 一次）都在。差异见 N3 |
| **K3** 会话切换复位 | 挂会话事件 + `ResetHook(true)` | **已修**。`InputSafety.cs:196-245` 用 `SystemEvents.SessionSwitch` + `PowerModeChanged(Resume)`，且比 AHK 多了"解锁即清注入熔断/桌面缓存"（`InputSafety.cs:180-193`）。**但漏了 `SWALLOWED_DOWN`**，见 BUG-06 复核 |
| **K4** SendLevel | 中间档透传 | **已修**。`InputSender.cs:31-75`（魔数 `CLP!` + 高 32 位 level，等价 AHK `KEY_IGNORE_LEVEL`）、`HotkeyEngine.KeyEvents.cs:56-79`。注入事件"永不吞"与上游 `KEY_IGNORE` 语义一致 |
| BUG-04 空格补发判据 | 用 `FLAG_SWALLOWED` 事实位 | **已修**。`lib.rs:572,683` + `KeyEvents.cs:104,137,152-156` |
| BUG-05 `NativeHook` 生命周期 | 引用计数与 `_started` 收进同一临界区 | **已修**。`NativeHook.cs:150-165,236-273`（`LifecycleGate`），`TryStart` 里"标记在但句柄不在→先停干净"也在 |
| **BUG-06** `SWALLOWED_DOWN` 会话切换不清 | P2，建议 `iphook_release_mods_now` 一起清 | **仍存在**。`lib.rs:1186-1194` 与 `docs/audit-2026-12-04/02-bugs.md:1191` 的 before 逐字相同，全仓库无 `clear_swallowed` 导出；`InputSafety.cs:241-245` 仍只清 `PHYS_MODS`。缓解项：每 30 秒一次 `iphook_rearm`（`KeyboardHook.cs:84,1428`）会经 `install_hook` 清账（`lib.rs:718-720`），所以残留最多存活 ≤30 秒，但那一颗抬起仍会被误吞 |
| **BUG-09** 主回车/小键盘回车共用位 | P2 | **仍存在**。`lib.rs:244-262` 仍是 `vk → 1 bit`，`normalize_numpad`（`lib.rs:585-602`）不区分 0x1C 扩展位，`KeyName.cs:93` 两者都是 `0x0D` |
| P1 #31 明文片段日志 | 明文正文 | **已修**。`HotkeyEngine.Bindings.cs:349-414`：只记"长度/命中/组字"，**不记正文**；`INPUTPLUS_TRACE_SNIPPET=1` 才写；256KB 自截断。`--trace` 有 4000 行环形 + 单文件 2MB 滚存（`KeyboardHook.cs:34,391-395`） |
| 录键 `vk0xFC` | 无名字键顶掉已录组合 | **已修**。`KeyCaptureWindow.xaml.cs:640-643` + `SelfTest.Input.cs:2575-2597`（三格：不许顶掉、顺序、单独按仍录成 `vk0xFC`） |
| P0 #3 `iphook.dll` 四层漏洞 | 缺库静默退回 | **部分修**。① `EnsureIpHookNative` 已加（`InputPlus.csproj:187-194`，Release 缺则 Error）；② `BUILD.md` 仍 **0 次**提及 iphook；③ 自检"已接管"仍被 `if (hook.NativeMode)` 门住（`SelfTest.Input.cs:2869-2872`）；④ 发布脚本未加 mtime 断言 |
| 「比 AHK 强」的部分 | 看门狗 / Raw 对照 / 注入熔断 | **成立，且比文档写的更完整**：AHK 无看门狗；这里有 30s 原位重装 + `ERROR_INVALID_HOOK_HANDLE(1404)` 确认计数（`lib.rs:398,786-791`）+ Raw Input 交叉判定三态（`AppHost.HookHost.cs:855-900`）+ 补喂上限（`RawReplayPolicy`）。`lib.rs:399-408` 明确写"按时间猜必然误伤"，默认阈值 0，与 AHK 的取舍一致 |

## 1.5 12 个必查对照点逐项结论

| # | 对照点 | 现状（HEAD 行号） | 判定 |
|---|---|---|---|
| 1 | Win 键伪装 | `lib.rs:459-503` 实现、调用点 `lib.rs:672-679`；托管路径无 | 已实现，手法不同 → N3 |
| 2 | 吞键配对 | 抬起只看 `SWALLOWED_DOWN` 位图（`lib.rs:244-262`），比 AHK `down_was_suppressed`（`hook.cpp:562-572`）更严格地"同生死" | 语义成立；缺"谁清账" → BUG-06 / N1 |
| 3 | 事件泵 | `lib.rs:134-197,219` + `KeyboardHook.cs:688-708` | K1 已修，无回退理由 |
| 4 | 会话切换复位 | `InputSafety.cs:196-245`，比 AHK 多清注入熔断与桌面缓存 | 已修；漏 `SWALLOWED_DOWN` |
| 5 | SendLevel / 注入分级 | 魔数 `CLP!` + 高 32 位 level（`InputSender.cs:29-75`），判定侧 `KeyEvents.cs:56-79` | 与 `KEY_IGNORE_LEVEL` 等价，成立 |
| 6 | VK vs Scancode | 表是 vk × 16 位修饰（`Layers.cs:163-172`，`lib.rs:645-664`）；numpad 归一 `lib.rs:585-602` | 漏 `0x4C`（N4）、未过 `normalize_vk`（N5）、无 `MapVirtualKey` 布局回退 |
| 7 | 长按 / 重复 | `Repeat.cs:52-56`（380/45ms）、`:64-154`（主判据 `_swallowedDown` `:94`，10s 强制收手 `:114`）；与拖拽共存靠 hold-on-other-key（`KeyEvents.cs:460-480`） | 成立 |
| 8 | 三层分发 | 原生层 O(1) 查表吞（`lib.rs:645-684`）；复杂判定内联在泵线程，只有计时器跨线程（`HotkeyEngine.cs:827-848`） | 边界合理；`LowLevelHooksTimeout` 风险集中在 N3/N9 |
| 9 | 看门狗 | `KeyboardHook.cs:1403-1510`（30s 周期、先装新再卸旧），`ERROR_INVALID_HOOK_HANDLE` 计数 `lib.rs:786-791` | 比 AHK 强（AHK 无） |
| 10 | 钩子宿主 | 协议 `HookHost.cs:24-32,126`（无版本/seq/ack）、配置 mtime 轮询 `:246-372`、崩溃接管 `AppHost.HookHost.cs:1131-1148` | 可用；管道无认证 → N8 |
| 11 | 录键 | `KeyCaptureSink.cs:8-55` 三路去重；`vk0xFC` 三条自检 `SelfTest.Input.cs:2575-2597` | 已排掉 |
| 12 | 安全 / 隐私 | 片段日志只记判定不记正文（`Bindings.cs:349-414`）；`--trace` 4000 行 + 2MB 滚存（`KeyboardHook.cs:34,391-395`） | 有上限；但 trace 含 vk+窗口标题 → N9 |

## 2. 新发现问题

| # | 现象 | 优先级 |
|---|---|---|
| N1 | 原生模式下"层内接管键盘"只对表里有的键成立：未绑定键/修饰键/Esc/改键源键全部漏给前台 | **P0** |
| N2 | 注入熔断（`InjectionBlocked`）与 `SwallowUnavailable` 只让 C# 放行，原生表照旧吞键 | **P1** |
| N3 | K2 伪装在钩子回调内 `SendInput`；托管回退路径无伪装 | P1 |
| N4 | `normalize_numpad` 漏 `0x4C`：NumLock 关闭时 `numpad5/num5` 绑定失效 | P2 |
| N5 | 查表用原始 vk，不用 `normalize_vk` 归一结果：通用码 `0x11/0x12/0x10` 打不到 `0xA2/0xA4/0xA0` 那一位 | P2 |
| N6 | 回调耗时统计排除**被吞**事件（`lib.rs:688` `!swallow`），恰好把 disguise 这条最慢的路排除了 | P2 |
| N7 | 原生层没有"回调卡住"计时（C# 有 `CallbackStuckMs`），钩子线程被挂住时只能靠"收不到键"推断 | P2 |
| N8 | 宿主命令管道无认证/无版本：同用户任意进程可抢先连 `${pipe}-cmd` 并注入 `SWALLOW 0`/`REHOOK`/`INJECT` | P2 |
| N9 | `--trace` 打开时，托管钩子回调里做 `GetForegroundWindow/GetClassName/GetWindowText` 且**加锁**（`KeyboardHook.cs:311-327,916`） | P3 |

### N1（P0）原生模式下"层内接管"静默失效

- 证据：`HotkeyEngine/Bindings.cs:1058-1064`（未知键吞）、`1044-1049`（Esc 退出层并吞）、`1135-1155`（未绑定→吞，注释写明 v4.5.4 按用户要求改成"键盘完全交给这一层"）、`1004-1034`（层内修饰键一律吞）都 `return true`；原生泵丢弃该返回值（`KeyboardHook.cs:739`）；表内容见 `Layers.cs:182-256`。
- 上游：AHK 没有"层"这一层语义（`#If` 只管被绑定的键），所以这不是"抄错"，而是本产品**自己新增的语义在原生层没有落地**。
- 影响：默认配置（原生优先，`KeyboardHook.cs:485`）下层内按未绑定字母会落屏；按 Esc 既退层又触发前台 Esc；`Caps→Esc` 会同时发出 Caps 与 Esc（`KeyRemapMap` 源键不在表内）。托管自检看不到这个问题：`SelfTest.Input.cs:1770-1789` 是引擎级断言，测的正是被丢弃的那个返回值。
- 建议：先补**显式清单**（Esc `0x1B`、四个修饰键族、`GlobalOptions.BaseRemaps` 源键、`Replacement` 源键）→ 覆盖最痛的三个症状、风险最低；完整解是"层激活时给 0~255 全填 `0xFFFF`"，但那会把失败模式从"漏键"翻转成"键盘死"，必须先解决"退层同步撤表"（现在退表走 `_queue.Post` 异步，`Layers.cs:113-137`）。

### N2（P1）熔断/降级时原生表不撤

- 证据：`KeyEvents.cs:334-339`（`SwallowUnavailable` → 全部放行）、`356-363`（`InjectionBlocked` → 全部放行）都只是 `return false`；原生表由 `Layers.cs:256` 推下去后无人撤，`SetSwallowEnabled`（`NativeHook.cs:424-432`）全仓库**无调用点**。
- 影响：`InjectionBlocked` 期间（15s 起、封顶 300s，`InputSender.cs:158-243`）触发键仍被原生吞掉，而动作发不出去 —— 正是那两段注释声称已经修好的"整个键盘失灵"。触发键失效期间 `ResetTriggerState` 会把层清掉，所以其余键会恢复，但**每次按触发键都白按**。
- 建议：进熔断时 `NativeHook.SetSwallowEnabled(false)` 并清 `_swallowPushBusy`；`ClearInjectionBlocked` 后 `ScheduleSwallowTablePush()` 重推。同一处也顺手覆盖 `SwallowUnavailable`（宿主 `SWALLOW 0`，`HookHost.cs:217-225`；主程序已不再发，属兼容死路径）。

### N3（P1）disguise 在回调内 SendInput

- 证据：`lib.rs:494-497` 在 `ll_keyboard` 内（`lib.rs:604`）调用 `SendInput`；上游 `hook.cpp:2048-2055` 用的是进程内 `KeyEventMenuMask`，注释明确依赖"还没 `CallNextHookEx`"这个时机，不需要任何 IPC/驱动往返。
- 影响：`SendInput` 在低级钩子回调内是已知的高风险调用（要排进输入队列，还要再过自己的钩子链），最坏会把回调顶到 `LowLevelHooksTimeout`（300ms）被系统摘钩；而这条路径的耗时**量不到**（N6）。用户可感的是"按住 Win 连按层内键时偶发一顿"。
- 建议：**不要**为了这条去重写 Rust 的输入模拟；最小改法是把 disguise 改成"记一个待注入标志，由 C# 泵线程在 1~2ms 内发 Ctrl"（时序上仍早于 Win 抬起，绝大多数情况足够），或者至少在 `disguise_win_combo` 外面加"回调耗时超过 N µs 就跳过本次伪装"的自限。

### N4（P2）`numpad5` 未归一

- 证据：`lib.rs:589-600` 的映射表含 `0x47/48/49/4B/4D/4F/50/51/52/53`，**独缺 `0x4C`**；NumLock 关闭时小键盘 5 报 `VK_CLEAR(0x0C)`，`KeyName.cs:83` 的 `Numpad5=0x65` 永远匹配不上。`lib.rs:1217-1230` 的单测也没覆盖 0x4C。
- 影响：`num5` 绑定在 NumLock 关闭时"失灵"——与 D13-04 声称已解决的那类症状同型，只是漏了一颗键。
- 最小改法：`0x4C => 0x65,` 一行 + 单测一格。

### N5（P2）查表未用归一后的 vk

- 证据：`lib.rs:629` 用 `normalize_vk` 算 `self_bit`，但 `lib.rs:645,664` 查表用的是 `normalize_numpad` 结果（**未过 `normalize_vk`**）。通用码 `0x11/0x12/0x10`（部分驱动/远程桌面）打表时找的是 `0x11`，而表里存的是配置名对应的 `0xA2/0xA5/0xA0`。
- 影响：把 `ralt` 配成触发键、事件却是 `0x12` 的机器上，触发键不被吞 → 前台拉起菜单栏（与 12-03 的 ralt 事故同型，那条只修了掩码、没修 vk 族）。
- 最小改法：C# 侧 `Add()` 时把同族 vk 一起写进 `masks`（`0x11↔0xA2/0xA3`、`0x12↔0xA4/0xA5`、`0x10↔0xA0/0xA1`、`0x5B/0x5C`）；不改 Rust，风险最低。

### N6（P2）耗时统计的取样偏差

- 证据：`lib.rs:688` `if t0 != 0 && !swallow` —— 被吞的那一颗不计入 `MAX_CB_NS/SUM_CB_NS/CB_SAMPLES`，而 disguise、`mark_swallowed_down`、`push_event` 全在被吞分支里（`lib.rs:666-684`）。
- 影响：`--hooktest` 打印的"最长回调 0.x µs"只代表放行事件；`KeyboardHook.cs:1096-1102` 的注释（"原生模式下必须报原生层的数字"）因此会给出**过于乐观**的假绿。
- 最小改法：删掉 `&& !swallow`，或给被吞事件单独记一份 `SWALLOW_CB_NS`。

### N7（P2）原生层缺"回调卡住"计时

- 证据：C# 有 `_callbackStartedTick`/`CallbackStuckMs`（`KeyboardHook.cs:970-983`）并被探针日志用到（`AppHost.HookHost.cs:943`）；Rust 侧只在 `ll_keyboard` 返回后算耗时，**回调不返回就永远不更新**（`lib.rs:688-695`）。原生模式又没有那条 C# 回调，`CallbackStuckMs` 恒 0。
- 影响：钩子线程被挂住时（N3 的极端情形），日志里"回调卡住=0ms"会误导。
- 最小改法：在 `ll_keyboard` 入口把 `now_ns()` 写进一个 `AtomicU64 CB_STARTED`、出口清 0，新增 `iphook_cb_stuck_ms()`；C# 诊断面板接到 `MaxCallbackCostMs` 旁边。

### N8（P2）宿主命令管道无认证

- 证据：`AppHost.HookHost.cs:377-398` 用默认 ACL 建 `${pipe}-cmd`（`PipeOptions.None`，无 `PipeSecurity`），`HookHost.cs:194-260` 按前缀解析，**无 HELLO 认证、无版本**，`INJECT` 直接进 `SendInput`（`InjectionBridge.ApplyFromWire`）。
- 影响：同用户低权限进程可抢先连接并伪造 `SWALLOW 0`（让吞键失效）、`REHOOK`（反复摘装钩子 → 漏键）、`INJECT`（替本程序注入按键，绕过 UIPI 语义）。威胁模型是"本机同用户恶意程序"，不是提权，但比现状可接受的水位低。
- 最小改法：① `NamedPipeServerStream` 加"仅当前用户 SID"的 `PipeSecurity`；② 第一条写死的 `TOKEN <随机值>`（主线生成、经命令行传给宿主），对不上就断。

### N9（P3）trace 在回调里取窗口信息并加锁

- 证据：`KeyboardHook.cs:916`（回调内 `EnqueueTrace`）→ `311-327` `ForegroundTag()`：`GetForegroundWindow` + `GetClassName` + `GetWindowText` + `lock (FgGate)`。原生模式这条路在泵线程上（`KeyboardHook.cs:727-730`），只有托管模式才踩回调。
- 影响：仅 `--trace` 时；500ms 窗口缓存已把频率压到很低，但锁在回调里这一点与本文件其他地方的纪律相反。
- 建议：`--trace` 里删掉窗口列，或改成"回调只入 `(vk,down,flags,tick)`，窗口信息在 flush 线程补"。

## 3. 可直接修的 bug 清单

| # | 文件:行号 | 根因 | 最小改法 | 风险 |
|---|---|---|---|---|
| F1 | `src/iphook/src/lib.rs:1186-1194` | `iphook_release_mods_now` 只清 `PHYS_MODS`，不清 `SWALLOWED_DOWN`（BUG-06 原样） | 函数开头加 `for w in SWALLOWED_DOWN.iter() { w.store(0, Relaxed); }`，再判 `mods == 0` 早退 | 低。最坏漏一颗"没有按下的抬起"，与 `install_hook:718-720` 的既有取舍一致 |
| F2 | `src/iphook/src/lib.rs:589-600` | numpad 映射漏 `0x4C` | 加 `0x4C => 0x65, // Numpad5/Clear` + `lib.rs:1218` 单测一格 | 低 |
| F3 | `src/iphook/src/lib.rs:688` | 统计排除被吞事件 | 去掉 `&& !swallow` | 低（只是统计，会立刻暴露 disguise 的真实耗时） |
| F4 | `HotkeyEngine.Layers.cs:182-237` | 表不含 Esc / 层内修饰键 / 改键源键 | 在该块内追加：Esc `0x1B`、`0xA0-0xA5,0x5B,0x5C`（仅层激活时，`0xFFFF`）、`KeyRemapMap` 全部源键与 `Replacement` 源键（`0xFFFF`）；不改 blanket | 中低。多吞的后果是"某个改键源键按下没反应"（本来也就不该有别的作用），不会出现"键盘死" |
| F5 | `HotkeyEngine.KeyEvents.cs:356-363` | 熔断不撤原生表 | 熔断为真且首次进入时 `NativeHook.SetSwallowEnabled(false)`；`ClearInjectionBlocked` 后调 `ScheduleSwallowTablePush()` | 中。撤表窗口内触发键会漏给前台（预期的 fail-open），恢复时依赖重推；需保证 `_swallowPushBusy` 不被残留置位卡住 |
| F6 | `HotkeyEngine.Layers.cs:165-172` 的 `Add` | 通用码/专用码不互为别名（同名不同码写不进同一族） | `Add()` 里对通用码 `0x11/0x12/0x10/0x5B/0x5C` 展开成整族一起写表 | 低 |
| F7 | `apphost` 侧 `AppHost.HookHost.cs:377-398` | 命令管道无认证 | 加 `PipeSecurity`（仅当前用户）+ 首行 `TOKEN` 校验 | 中低。旧宿主/新主机会被拒 → 需要保留一个版本的双读路径 |

**建议顺序**：F1 → F2 → F3（各 <10 行，独立可验） → F4（止血清单） → F5 → F6 → F7。N1 的 blanket 完整解**不要**和 F4 同一批做，先把"退层同步撤表"做出来。

## 4. 明确不要做的

- **不要**给 `RELEASE_AFTER_NS` 打开非 0 默认值来"顺便"修卡键（`lib.rs:399-408` 的论证成立：按时间猜必然误伤长按 Shift 选区）。
- **不要**把 `LLKHF_INJECTED` 当成"是不是自己发的"（`KeyboardHook.cs:884-890` 已经论证过：会连带废掉触摸键盘/远程桌面）。魔数 + level 这套与 AHK 的 `KEY_IGNORE_LEVEL` 等价，别再改。
- **不要**把原生泵退回 `Thread.Sleep(2)`（K1 的收益是实测的），也不要为"响应更快"把 `iphook_wait` 超时改成 0 忙等。
- **不要**为了让 N1 一次性对齐，把"层内 blanket"实现成"没有超时兜底的自动过期"——那会造出"键盘死 30 秒"这种比漏键严重得多的事故。
- **不要**在钩子回调里补日志/锁/反射（N9 是反例，别扩散）；也不要为了 disguise 在 Rust 里实现一套 AHK 的进程内模拟输入。
- **不要**照抄 AHK 的 `THREAD_PRIORITY_TIME_CRITICAL` 之外的 REALTIME 级优先级（`lib.rs:737` 与 `KeyboardHook.cs:823` 的现有取舍已经足够）。
- **不要**在 `PushSwallowTable` 里恢复"先关总闸→清空→逐位重填"（`NativeHook.cs:340-356` 记录的漏键窗口）。

## 5. 证据缺口（只读审计看不到的部分）

- **非 US 布局**：`MapVirtualKey` 往返没有在本仓库出现（`lib.rs` 全靠 `sc` 查表 + `normalize_numpad`），日文/俄文布局下 `sc → vk` 是否会给出"表里没有的 vk"只能静态推断，需要实机验证（列为 N5 的同族风险）。
- **EDR / 安全管理器摘钩**：看门狗的重装逻辑（`KeyboardHook.cs:1403-1510`）在没有第三方摘钩的机器上无法证伪；`1404` 计数是否会被"钩子被静默作废"以外的错误码掩盖，未测。
- **宿主崩溃接管**：`AppHost.HookHost.cs:1131-1148` 的"两次救不回来就杀掉宿主本进程接管"路径，需要真的杀一次宿主进程才能确认时间窗内不丢键。
- **回调内 `SendInput` 的实际耗时**：N3/N6 的所有结论都建立在"计时口径排除了被吞事件"这一静态事实上；修掉 F3 之后应重跑 `--hooktest` 拿到 disguise 的真实数字再决定是否改架构。

以上四项均建议由手工冒烟测试覆盖，而不是继续靠读代码推断。

