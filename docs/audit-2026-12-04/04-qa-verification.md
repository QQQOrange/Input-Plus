# 04 · QA 复核报告（严过关）

> 复核对象：`01-architecture-performance.md`（架构师）/ `02-bugs.md`（工程师）/ `03-ui-ux.md`（产品经理）
> 基线：`8134a48`（v1.7.96），对照 `bfbd9f7`（v1.7.90 前后）
> 复核方式：**只读**。全部结论均附亲自读过的 `文件:行号`。未修改任何源文件、未执行 git 写操作、未构建、未运行 `InputPlus.exe`。

---

## ① 裁定表（5 处冲突 + 1 处新增）

| # | 冲突点 | 裁定结论 | 证据 | 谁对谁错 |
|---|---|---|---|---|
| 1 | `SendMessageTimeoutW` 的 `SetLastError` | **3 份声明，只有 `DialogNative.cs:164` 缺 —— 架构师对。但定性错：那份声明零调用点，是死代码。** | `NativeMethods.cs:796` ✅有 / `Modules/HoldDrag/Platform/Native.cs:1017` ✅有 / `Core/FileDialog/DialogNative.cs:164` ❌缺。唯一读 LastError 的调用点 `Core/Input/InputSender.cs:381-387` 走的是有 `SetLastError` 的那份；`Core/Text/UiaSelectionReader.cs:388` 用 `using static`（第 6 行）也走那份。全仓 grep `SendMessageTimeout` 在 `Core/FileDialog/` 下**只返回声明本身**；`git log -S "DialogNative.SendMessageTimeoutW"` 为空 | 架构师**事实对、定性错**（当成了活缺陷）；工程师"已补"**只对一半**（他只查了 `NativeMethods.cs`）。12-03 roadmap 的 P0-5（`NativeMethods.cs:784`）确已修 |
| 2 | ipglass panic 策略 | **架构师全对。** `panic="abort"` + 0 处 `catch_unwind` + 12 个 `extern "C"` 导出，且 5 处 `unwrap()` 全部有前置守卫 | `src/ipglass/Cargo.toml` 有 `panic = "abort"`；`iphook`/`ipidx` 的 Cargo.toml 各有注释明说"刻意不写 panic=abort"。实测 ipglass `catch_unwind`=0、`extern "C" fn`=12、`no_mangle`=12；iphook 6 处（`lib.rs:23` use + `861/905/944/967/1053`）；ipidx 靠 `guard()/guard_buf()`（`lib.rs:294-317`）统一包装 19 处。ipglass 5 处 unwrap 逐个核实：`:908`（被 `ensure_duplication()` 守卫，`:811` 早退）、`:915`（被 `if hr.is_err()` 守卫）、`:1434/:1435`（被 `:1418` 三重判空守卫）、`:1469`（空串不可能失败）。Mutex 全部 `if let Ok` / `unwrap_or_default`（`:547/554/557/1472/1799`），无 `lock().unwrap()` | **架构师对**，"是风险不是已发缺陷"的定性准确。增量：iphook 35 个导出**只包了 5 个**，其余 30 个（含 `iphook_wait:186`、`iphook_drain:1061`）未包 —— 但都是原子量读写，无 panic 源，可接受 |
| 3 | ipglass 渲染线程两条结论是否同源 | **不同源。** 架构 2.6 讲**线程生命周期**，产品 T3 讲**出图判据** | 架构侧：`QbarWindow.xaml.cs:1649 while(true)`、`:1662`/`:1671` 收起后 `Sleep(25)`（=40Hz 空转）、`:1972-1987 StopGlass` 持锁 `Destroy` 但**从不 Join 也不置 null `_glassThread`**。产品侧：`:1686 busy = Core.Input.InputSafety.SystemIdleMs < 500`（`InputSafety.cs:127-142` 走 `GetLastInputInfo`，**键盘也算输入** → 打字时一帧不出）；`ipglass/src/lib.rs:1654 if gl.mat.mat4[1] > 0.001` + 托管侧硬编码 `QbarWindow.xaml.cs:1866 Liquid = (float)Core.Glass.LiquidRuntime.Flow` + `LiquidRuntime.cs:27 Flow = 16.0` + `LiquidPresets.cs:40-46` 三档预设**无 Liquid 字段** → `needs_compose` 恒真 | **两人都对，但会互相掩盖**：先做 T3 的"忙时 Liquid 置 0"无收益（`busy` 时本来就 `continue` 不调 `Render`）。必须先 2.6 再 T3 |
| 4 | `SnippetDebugOn` 回归 vs 片段区域其他结论 | **三处同源**（都是 v1.7.96 前后"片段热路径"改动）。2.1 回归成立；2.2 需修正；BUG-04 成立 | 见下方 §② 详表 | 架构师 2.1 **成立**；2.2 **部分成立**；工程师 BUG-04 **成立** |
| 5 | BUG-05 是否与已修 P0 同类 | **是"修复不彻底留下的同类隐患"，不是独立问题。** v1.7.90 只加了引用计数，没加锁 | `git show 6eba54d`：只加 `NativeHook._refs`（`:121`）+ `KeyboardHook._ownsNative`（`:58 volatile`、`:613`、`:1579-1583`）。`NativeHook.cs:105 private static bool _started;` **无 volatile 无锁**；`:150 if (_started) { Interlocked.Increment(ref _refs); return IsActive; }` 与 `:165-166 _started = true;` 之间判断-动作窗口仍在 | **工程师定性对**。但并发时序描述需修正：`HotkeyEngine.cs:1400` 的 `RestartHook` 在 `if (!RawFallbackActive)` 分支内（只在跃迁那一刻调一次）；`AppHost.HookHost.cs:1077` 那条有 `RawReplayPolicy.ShouldRestartHook` 30 秒限频（`RawReplayPolicy.cs:26/43-46`）+ `:1045 _hookHeals >= 2` 上限；且 `HookDelegatedToHost` 为真时两条路都早退（`HotkeyEngine.cs:1451`）—— 重合窗口存在但比报告描述窄 |
| **6** | **【新增·三份报告都漏掉】** `AltDragSink.cs:1526` 的 12-03 P0-3 至今未修 | **未修。** `WM_SYNCPAINT` 仍用 `0u` flags + `painted == IntPtr.Zero` 二义判定，全仓 0 处 `1460`/`ERROR_TIMEOUT` | `src/InputPlus/Modules/HoldDrag/Core/AltDragSink.cs:1526`；`grep -rn "1460\|ERROR_TIMEOUT" src/` **0 命中** | **三份报告都漏了**。这是 12-03 roadmap 里明确列过的 P0，至今挂着 |

---

## ② 逐条核实表

### 架构师

| 原编号 | 结论 | 裁定 | 证据 / 修正 |
|---|---|---|---|
| 2.1 | `SnippetDebugOn` 从 `static readonly` 退化成属性，每键读环境变量 | **成立✅** | `git diff bfbd9f7..8134a48 -- HotkeyEngine.Triggers.cs` 显示 `- private static readonly bool SnippetDebugOn =` → `+ private static bool SnippetDebugOn =>`（`Triggers.cs:20`）。注释仍写"平时零开销（一次静态读）"，与实现矛盾。三个正确写法可对照：`QbarWindow.xaml.cs:3386-3389`（且其注释自称"和 `CLP_SNIPDBG` 同一套做法"——已成错）、`SmoothScrollService.cs:895-896`、`HookProbe.cs:26` |
| 2.1 | **调用点数量（team-lead 要求裁定）** | **架构师 11 / 工程师 7 → 真实为 10 处读取点（11 处出现，含定义）** | 全部出现：`Triggers.cs:20`（定义）、`684/750/765/843/851/860/891/1111`、`Bindings.cs:566`、`KeyEvents.cs:519`。**每键路径上只有 1 处**：`Triggers.cs:684`（`ObserveSnippet` 内），且它前面有 3 个早退（`:643 SnippetScope.ExpandedByPopup`、`:655` 无别名配置、`:672` 无前缀匹配）—— **用户没配别名时每键 0 次**。其余 9 处全部被门控：`750/765/843/851/860` 在 `if (opt.ExpandOnSpace && vk == 0x20)` 内（仅空格）、`891` 在 `vk is 0x20 or 0x0D or 0xE5` + `imeCommit`（仅回车+组字）、`1111` 在 `NoteSnippetFocus` 的 `ShouldResetSnippetFocus` 真分支（仅换焦点）、`Bindings.cs:566` 在 `ExpandSnippet`（仅命中）、`KeyEvents.cs:519` 在带修饰键分支 |
| 2.2 | 片段热路径分配（含"200 条别名单键约 800 次分配"） | **部分成立⚠️** | 分配源成立：`AppSettings.cs:270-292 EffectivePrefixes`（每次 `new List<string>()` + 局部函数 `Add` 捕获 `list`）、`:295 EffectivePrefix => EffectivePrefixes.Count > 0 ? EffectivePrefixes[0] : ""`（**调两次**）、`SnippetMatcher.cs:159-165 Fold`（每次 `new StringBuilder` + `ToString()`）、`:181-187 LowerAscii`（同）、`:213-223 StartsWithAnyPrefix`（每候选 `Fold(trigger)` + 每前缀 `Fold(p)`）、`:288-330 MatchSpan`、`:416-427 AllowedIn`（每候选 `Split`）。**但需修正两点**：① `Triggers.cs:664-668` 的 `prefixes.Count == 0 ? all : ...` 在未配前缀时**不分配**；② `RefreshSnippetSpaceArming`（`SpaceArm.cs:246-289`）有 `:257 if (SwallowEffective)` 与 `:264 if (!NativeSwallowTable)` 两个早退 —— **托管钩子模式下根本跑不到 `MatchSpan`**，"一键之内翻倍"只在原生模式成立 |
| 2.3 | `NoteSnippetFocus` 4 次 P/Invoke + 2 次托管分配 | **成立但数字错⚠️ → 实际 5 次 P/Invoke** | `Triggers.cs:1091-1127`：`ForegroundFocusHandle()`（`:1186-1207`：`GetForegroundWindow` + `GetWindowThreadProcessId` + `Marshal.SizeOf<GUITHREADINFO>()` + `GetGUIThreadInfo` = 3 次 + 1 次托管分配）+ `IsImeWindow`（`:1160-1170`：`new StringBuilder(32)` + `GetClassName` + `sb.ToString()` = 1 次 P/Invoke + 2 次分配）+ **`WindowService.RootOf`（`Core/Windows/WindowService.cs:43-48`）内部还有一次 `GetAncestor(hwnd, GA_ROOT)`** ← 报告漏算 |
| 2.5 | HookHost 三条唤醒 | **成立但需修正⚠️** | `HookHost.cs:304-307 holdTimer = new Timer(..., 20, 20)`（50Hz）**只在 `else` 分支即非 relayOnly 时创建**（`:283 if (relayOnly) {...} else { engine.Start(); holdTimer = ...; }`）—— 中继模式下只有 `:329 Thread.Sleep(100)`（10Hz）与 `:143 TryTake(out _, 50)`（20Hz）两条。`:382 Process.GetProcessById(parentPid).HasExited`、`:397-405 SafeStamp()`（`File.Exists` + `File.GetLastWriteTimeUtc` = 2 次 syscall）成立 |
| 2.7 | `QbarCommandStore.Effective()` 至少重建 3 遍 / 20 条约 567 对象 | **部分成立⚠️** | `QbarCommandStore.cs`（345 行）：`:41-124 Builtins()` 实测 **9 个 `new QbarCommand`**、`:135-143 Default(id)` 又调 `Builtins()`、`:164-210 Effective(user)`（`Builtins()` + 每条用户命令 `Default(command.Id)`）。调用点 12 处（`ActionContext.Selection.cs:376`、`DictionaryLauncher.cs:112`、`QbarService.cs:194/419/508`、`QbarSearchCli.cs:512`、`QbarSettingsView.xaml.cs:1777/3257/3523/3567`、`QbarWindow.xaml.cs:3709/4068`）。**修正**：`StartFileQuery:3773-3776 if (_chip != null || effective.Length < 2) return;` —— 单字符输入或 chip 模式只有 2 次重建，"至少 3 遍"应改为"**≥2 字符且非 chip 时 3 遍**" |
| 2.8 | Core↔Modules 循环依赖 | **不成立❌（措辞错）** | 只有一个 `src/InputPlus/InputPlus.csproj`（+ Localization 项目），Core 与 Modules 在**同一程序集**内。Core→Modules 引用确实多（`Core/HoldDrag/HoldDragService.cs:23/24/25/28/77/84/93/133/156/170/183/190/191/212/218/219/222/244/251` 等），Modules→Core 只有 `Modules/HoldDrag/Core/AltDragSink.cs:956` 一处 —— 但这是**命名空间级双向引用，不是编译期循环依赖**。是设计气味，不是缺陷 |
| 2.9 | P/Invoke 重复声明"实测 18 组" | **结论方向对，数字严重低估⚠️ → 实测 107 组** | `DllImport` 总数 **483**、`LibraryImport` **0**（与报告一致）。按函数名聚合 ≥2 份的**共 107 组**。报告表格里逐个列出的行号**全部核对正确**：`GetWindowThreadProcessId` 7 份（`DialogNative.cs:109`、`DragE2E.cs:430`、`NativeMethods.cs:342`、`SelectionElevated.cs:535`、`ShellOverlay.cs:204`、`Modules/.../Native.cs:851`、`GestureService.cs:4364`）一字不差。补：报告未列的 `SetWindowPos` **6 份**（12-03 说"2 份"）、`AttachThreadInput` 5 份、`GetCurrentThreadId` 5 份。`OpenProcess` 签名不一致确认：`NativeMethods.cs:516` 用 `uint dwDesiredAccess`、`:776` 用 `int access`、`DialogNative.cs:205` 用 `uint access` |
| 2.10 | `ipglass_last_error` UTF-8/ANSI 错配 | **成立✅** | `ipglass/src/lib.rs:1791-1803` 返回 `s.as_ptr() as *const u8`（CString = UTF-8），注释自称"托管侧是按 ANSI C 字符串读的"；`Core/Glass/LiquidGlass.cs:249-258 LastError` 用 `Marshal.PtrToStringAnsi(p)`。`note()`（`:552-562`）里有 5 处中文串：`:1242 "分层缓冲为空"`、`:1270 "GetDC(screen) 失败"`、`:1320 "CreateCompatibleDC 失败"`、`:1340 "CreateDIBSection 失败"`、`:1785 "写 BMP 失败: {e}"` —— GBK 解 UTF-8 必乱码 |

### 工程师

| 原编号 | 结论 | 裁定 | 证据 / 修正 |
|---|---|---|---|
| **BUG-03** | 手势去重静默删手势 + 立即落盘，判 P0 | **核心成立✅，但三处描述需修正；建议维持 P1** | **判据确认不看 Action/Name/Enabled** ✅：`GestureIdentity.cs:118-155 RemoveDuplicates`（`:128 twinAt = kept.FindIndex(k => SameTrigger(k, g) && SameShape(k, g))`，`:164-174 LogRemoval` 只写日志不改行为，`:201-219 SameShape` 用 `GestureMath.Distance(...) <= 0.02`）；`GestureDedupe.cs:83-130 Fingerprint` 混入 Id/Kind/Button/Chord/AppPath/Pattern/Corner/Edge/Wheel/UseCount/Path/Steps —— **确无 Enabled/Action/Name**。**四条路径全部确认** ✅：`UI/AppHost.cs:505`、`UI/AppHost.Settings.cs:436`、`UI/Views/GesturesView.xaml.cs:2476`、`Core/Gestures/GestureImport.cs:93`。**`.bak` 退路会被冲掉** ✅：`SettingsStore.cs:779-789` 轮换 `.bak`（=保存前那一代）、`:791-803` 另写 `.good`（=**刚保存完的这一代**）—— 所以 `.good` 帮不上。**三处修正**：① `announce:false` 那条**并非无提示** —— `AppHost.Settings.cs:475-476` 把 `mergedGestures` 拼进了"配置已重新加载"那条；② 导入路径**有明细输出** —— `GestureImport.cs:96-101` 逐条 `sb.AppendLine($"  合并掉：{name}...")`；③ `SaveSettings()`（`AppHost.Settings.cs:46-50`）走 `SettingsStore.RequestSave` = **400ms 防抖 + 后台写线程**（`SettingsStore.cs:409-423`），不是同步立即落盘。**P0 判据应改为**："无独立于 `.bak` 轮换的撤销入口"（全仓无手势快照机制，`grep "WriteSnapshot\|gestures-.*json"` 无命中）—— 这一点成立 |
| **BUG-11** | `TrailingTriggerLength` 语义从后缀换成前缀，两条路径塌成一条 | **部分成立⚠️ —— 语义翻转、判据重叠、`peelOne` 被绕过、后缀残留永久不删 全部成立；但"多删正文"与测试断言 #3 不成立** | 见下方 §②-BUG-11 专节 |
| **BUG-01** | Raw Input 补喂自激 | **成立✅** | `AppHost.cs:287-290` 记 `_rawSilentKeys` 时**不带 `physical`**、`:292` 才把 `physical` 传给 `FeedFromRaw`；`RawReplayPolicy.cs:29` `PendingKey(int Vk, bool Down, long Seq, long TickMs)` **类型里无 physical 字段**；`HotkeyEngine.RawReplay.cs:63` `OnKeyEvent(vk, down, injectLevel: -1)` **硬编码 -1 = 当物理键**；`HotkeyEngine.cs:1296`（`OwnWindowInputMode && !physical` 才早退）与 `:1409` 同为 -1。`RawReplayPolicy.Plan` 的 `k.Seq <= lastReplayedSeq`（`:72`）只保证"不重放第二次"，不保证"不重放注入键" |
| **BUG-02** | Qbar 抢前台风暴，"最坏 215 次 AttachThreadInput + 430 次全系统广播" | **成立✅，数字微调** | `QbarWindow.xaml.cs:1018-1021` DispatcherTimer **20ms**；`:1058 if (++_focusTries > 200)` → **200 次 tick**；`:1064 allowUnlockTimeout = _focusTries >= 6` → 195 次带解锁；`WindowService.cs:285-324 ForceForeground` 每 tick 走 `:302 AttachThreadInput`（1 次）；`:368-401 ForceForegroundUnlocking` 每次 **2 次 `SPIF_SENDCHANGE`**（try 里 1 次 + finally 还原 1 次）。**另有一条并行路径**：`QbarWindow.xaml.cs:970-989` 后台线程 `for (int i = 0; i < 20; i++)` + `Sleep(200)`，每次 `ForceForeground(h, allowUnlockTimeout: true)` → 20 次 AttachThreadInput + 40 次广播。**合计：220 次 AttachThreadInput（报告 215，略低）+ 430 次全系统广播（报告数字精确）**。风险点：`ForceForeground` 的 ①② 步**不在** `ForegroundUnlockGate` 锁内（只有 `ForceForegroundUnlocking` 持锁），DispatcherTimer 与后台线程并发时 `AttachThreadInput` 可交错 —— 这正是 `WindowService.cs:331-341` 注释里"DeepSeekRuntime 里唤出附加菜单，接下来几秒所有按键都没反应"的同款机制 |
| **BUG-04** | 原生已给 `FLAG_SWALLOWED` 却在 `KeyboardHook.cs:726` 被丢弃 | **成立✅（且修复成本比预期低）** | `iphook/src/lib.rs:572 const FLAG_SWALLOWED: u32 = 0x8000_0000`、`:683 let flags = kb.flags.0 \| if swallow { FLAG_SWALLOWED } else { 0 }`、`:667 SWALLOWED_COUNT.fetch_add(1)`；`NativeHook.cs:42-50 HookEvent` **有 `public uint Flags`**；`KeyboardHook.cs:726 KeyEvent?.Invoke((int)e.Vk, down, e.Level);` —— **Flags 未传**；`:99 public event Func<int, bool, int, bool>? KeyEvent;` 签名里根本没有 flags 通道。`EnqueueTrace`（`:279-287`）会解 bit31 显示 `[吞]`，证明信息在托管侧可得但只进了 trace。`KeyEvents.cs:106 bool spaceSwallowedByTable = down && vk == VkSpace && _snippetSpaceArmed;` 确实靠推断。**修复成本低**：全仓 `KeyEvent +=` 只有 2 处（`HotkeyEngine.cs:698`、`SelfTest.Input.cs:2679`） |
| **BUG-05** | 与已修 P0 同类 | **成立✅** | 见 §① 冲突 5 |
| **BUG-07** | `SendCount` 静默期假成功 | **成立✅** | `InputSender.cs:231-240`：`if (DateTime.Now < QuietUntil) { ...; return inputs.Length; }` —— **一个都没发却返回全部成功**；`:214 private static bool Send(params INPUT[] inputs) => SendCount(inputs) == inputs.Length;` 于是 `Send` 返回 true；`Bindings.cs:719 int inserted = InputSender.TapAll(0x08, deleteCount)` 拿到满额 → `:732` 的补发分支（`missing`）永不触发。窗口 = `AppHost.cs:530 QuietUntil = DateTime.Now.AddSeconds(2)`（**启动后 2 秒**）。`SpaceArm.cs:319 int sent = InputSender.TapAll(VkSpace, 1)` 同受影响（补发空格假成功 → 空格永久丢失）。已有测试缝 `TapAllForTest`（`InputSender.cs:945`），注释明说"不能拿 DryRun 顶替 —— 干跑时 SendCount 直接返回 inputs.Length" |

### 产品经理

| 原编号 | 结论 | 裁定 | 证据 / 修正 |
|---|---|---|---|
| T1 | 深色主题+液态磨砂+浅桌面主文字对比度 **1.71:1** | **成立✅（数字精确，引用全部核对无误）** | 我独立复算：`#C5C6C8` on `#FFFFFF` = **1.71**（WCAG 相对亮度公式）。引用逐条核对：`QbarWindow.xaml.cs:1297-1321`（`PrimaryOn` + `ApplyForegroundPalette`）✅、`shaders.rs:390-399`（`lerp(B, tint.rgb, opEff)`）✅、`QbarWindow.xaml.cs:1810-1814`（`lightAppearance` / `brightness`）✅、`AppSettings.cs:1342 LiquidTint = 31` ✅、调用点 `:1444 ApplyForegroundPalette(panelColor)` ✅。**shader 常量我追到了底**：`shaders.rs:126-128/145-146/156` 的 `SATURATION/BRIGHTNESS/CONTRAST/ADAPT_TH/ADAPT_W/SAT_POP` 全是 `mat0/mat5/mat7` 运行时 uniform，**PM 假设的 `SATURATION=1.35`/`CONTRAST=1.04` 经 `QbarWindow.xaml.cs:1837 Saturation = (float)(preset.Saturation / 100.0)` + `LiquidPresets.cs:45 SharedSaturation = 135` + `:54 Contrast: 1.04` 证实正确**（`lib.rs:52` 注释里的 1.65 是另一套参考值，不走这条路）。复算其余格子：`#8A93A6` on `#F5F8FC` = 2.90 ✅（PM 写 2.90）、`#838487` on `#000000` = 5.62（PM 写 4.66，**这格有偏差**）、`#C5C6C8` 族次级/三级 1.17/1.96 我未逐格复算 |
| T2 | 手势轨迹 `#00000030` | **成立✅** | `Core/Gestures/Wg2Triggers.cs:18 public const string PathColorNormal = "#00000030";` —— alpha `0x30`=48/255≈**18.8% 黑**。`GestureOverlayWindow.xaml.cs:185-191 ApplyPathColor` 把它乘上 `_opts.TrailOpacity`（`:187 double opacity = Math.Clamp(_opts.TrailOpacity, 0.05, 1.0)`）—— **实际 alpha 是 18.8% × TrailOpacity，比 PM 说的还淡**。PM 提的"和手势名称框同源"（`03-ui-ux.md:1057`）成立 |
| T5 | 引导页无手势 + Esc 静默开自启 | **成立✅** | `OnboardingWindow.xaml:104 <RadioButton x:Name="StartupOn" GroupName="startup" IsChecked="True"` —— **默认勾选自启**；`OnboardingWindow.xaml.cs:19 PreviewKeyDown += (_, e) => { if (e.Key == Key.Escape) OnSkip(this, e); }` → `:67 OnSkip => Finish()` → `:71-72 bool startup = StartupOn.IsChecked == true; _host.Settings.Global.StartWithWindows = startup;` → `:79 StartupManager.Sync(startup, ...)`。**Esc 一键开自启、零确认**。第 3 步内容（`OnboardingWindow.xaml:110-150`）只有 Caps+S / Caps+Q / Caps+F2 三条，**确无手势引导** |
| T6 | 中键手势菜单卡片 160 DIP | **成立✅** | `GestureMenuWindow.xaml:229 <Setter Property="Width" Value="160" />`（`Menu.Card` 样式）、`:316 Width="160" Margin="14,14,0,14"`（`MainCard`）。注释自称"宽度钉死 160（宽窄不随条目文字长短变）"—— 与"长条目会截断/换行"的可用性问题一致 |
| T11 | 机制性发现（4425 行 / 62 处 SaveSettings / FontSize 覆盖 / FontFamily 字面量） | **成立✅，SaveSettings 实测 64 处** | `wc -l QbarSettingsView.xaml.cs` = **4425** ✅；`grep -c SaveSettings` = **64**（PM 写 62，**略低**）。FontSize/FontFamily 部分我未逐处核实 |

### §②-BUG-11 专节（team-lead 要求重点核实）

**已独立核实的 6 项：**

1. **语义确实从后缀翻转成前缀** ✅
   - 旧（`git show bfbd9f7:.../HotkeyEngine.Bindings.cs:115-122`）：`for (int k = max; k >= 2; k--) if (foldedTail.EndsWith(foldedTrigger[^k..], StringComparison.Ordinal)) return k;` —— `[^k..]` 是**真后缀**
   - 新（`Bindings.cs:424-428`）：`int observed = SnippetMatcher.ObservedTailLength(foldedTail, foldedTrigger); return observed >= 2 ? observed : 0;`
   - `SnippetMatcher.cs:362-374 ObservedTailLength`：`for (int k = max; k >= 1; k--) if (tail.EndsWith(trigger[..k], StringComparison.Ordinal)) return k;` —— `[..k]` 是**真前缀**
2. **两处文档互相矛盾** ✅：`Bindings.cs:418` 的 `TrailingTriggerLength` 文档写"尾巴以触发词的多长**后缀**结尾"；`SnippetMatcher.cs:350-361` 的 `ObservedTailLength` 文档写"取触发词最长的、又是尾巴后缀的那个**前缀**"。实现跟了错误的一边。
3. **两条判据完全重叠** ✅ —— 我手算：
   - `TrailingTriggerLength("x;ip", ";ipdv")`：k=4 `EndsWith(";ipd")`✗ → k=3 `EndsWith(";ip")`✓ → observed=3 ≥2 → **返回 3**（旧实现：k=4 `EndsWith("ipdv")`✗、k=3 `EndsWith("pdv")`✗、k=2 `EndsWith("dv")`✗ → **0**）
   - `TrailingTriggerHeadLength("x;ip", ";ipdv")`（`Bindings.cs:446-455`）：observed=3，`3 >= trigger.Length(5)`✗ → **返回 3**
   - **两者返回值完全相同**，前缀残留同时被两条路径认领
   - `TrailingTriggerLength("xpdv", ";ipdv")`：k=4..1 全部 `EndsWith(";ipd"/";ip"/";i"/";")`✗ → **0**；`TrailingTriggerHeadLength` 同为 **0** → `Bindings.cs:168 return;` → **后缀残留 `pdv` 永久留在屏幕上** ✅（旧实现：k=3 `EndsWith("pdv")`✓ → 3，能救）
4. **三层保护确实被绕过** ✅
   - `peelOne`（`Bindings.cs:151 const int peelOne = 1;`）**只在 head 分支**。`keep` 分支（`:120-131`）先执行：`minKeep = Math.Min(5, 3) = 3`，`keep=3 >= 3 && 3 <= budget(5)` → **直接 `TapAll(0x08, 3)` 一次删 3 个**，然后 `continue` —— head 分支永远到不了
   - `budget`（`:91 int budget = foldedTrigger.Length;` = 5）第一轮 `keep(3) <= 5` 恒成立，**拦不住**
   - `MaxLeftoverRounds = 4`（`:196`）只限轮数，不限单轮删除量
5. **SelfTest 用例确实落在前后缀重合区、确实缺关键断言** ✅
   - `SelfTest.Alias.cs:135` `TrailingTriggerLength(";ipdv",";ipdv") == 5` —— 整串既是前缀也是后缀，两种实现都返回 5
   - `SelfTest.Alias.cs:137` `TrailingTriggerLength("x;",";ipdv") == 0` —— 新实现 observed=1 被 `>= 2` 挡掉返回 0；旧实现循环 `k >= 2` 也返回 0
   - `SelfTest.SnippetBuffer.cs:191` `TrailingTriggerLength(";mail",";mail") == 5` —— 同为整串重合
   - `SelfTest.Alias.cs:131` `TrailingTriggerHeadLength("x;ip",";ipdv") == 3` **恰恰证明前缀残留是 3**，而**全仓没有任何用例断言 `TrailingTriggerLength("x;ip",";ipdv")`** ✅ 缺失确认
6. **修复方案 A 更安全，B 会留下永久残留** ✅
   - **A（恢复后缀语义）**：把 `TrailingTriggerLength` 改回 `foldedTail.EndsWith(foldedTrigger[^k..])`，**但必须保留 `LowerAscii`**（旧 `bfbd9f7` 版本没有 `LowerAscii`，只有 `Fold`；而 `SelfTest.Alias.cs:132` 的 `TrailingTriggerHeadLength("x;IP",";ipdv") == 3` 与 `:104 ObservedTailLength("abc;IPd",";ipdv") == 4` 依赖大小写不敏感）。**关键：A 绝不能改 `ObservedTailLength` 本身** —— 它在 `Bindings.cs:368`（trace 诊断）和 `:626`（`observedOnScreen`，展开前"屏幕上看得见几个触发词字符"）两处**前缀语义是对的**（触发词从左往右打，留下的必然是前缀）
   - **B（保留前缀 + 一次只删 1 个）**：`TrailingTriggerLength("xpdv",";ipdv")` 仍返回 0 → **`pdv` 永久残留问题完全不解决**。B 只修了粒度，没修功能回归

**不成立的两项（这是本报告最有价值的部分）：**

7. ❌ **"多删正文" / 屏幕级验收"一次删 3 个会把 `见` 一起吃掉" —— 算术不成立。**
   我按 `Bindings.cs:114-131` 逐步手算：尾巴 `"见;ip"`、`foldedTrigger=";ipdv"` → `keep = 3` → `TapAll(0x08, 3)` 删掉**最后 3 个字符 = `;ip`**，剩下 `"见"`。**`见` 存活。** 要吃掉 `见` 需要 `keep=4`，即尾巴以 `;ipd` 结尾，此时删 4 个 = `;ipd`，`见` 依然存活 —— 因为 `ObservedTailLength` 返回的 k 恰好等于"尾巴上属于触发词前缀的那几个字符"，删 k 个**在数学上不可能越过匹配边界**。
   **更关键**：在"稳定双读成立"的前提下，**新旧实现的删除总量收敛到同一个数**。以 `"见;ip"` 为例 —— 旧实现走 head 分支：第 0 轮 head=3 → 删 1 → `"见;i"`；第 1 轮 head=2 → 删 1 → `"见;"`；第 2 轮 head=1 → 删 1 → `"见"`；第 3 轮 head=0 → return。**同样删 3 个。**
   所以真正的回归是**粒度与可中断性**，不是"删得更多"：新实现一次 `TapAll(0x08, 3)` 凭单次判定删 3 个；旧实现每删 1 个就重新稳定双读一次，判据错了也只吃 1 个。`Bindings.cs:146-150` 的注释"这条路径的判据是最弱的……一次删多个，判据错一次就吃掉正文"说的正是这个 —— **保护被绕过成立，"多删"不成立。**

8. ❌ **测试断言 #3（`SnippetDeletesForTest` 增量 ≤ 1）是错的 —— 修好之后它仍然是红的。**
   工程师要求：令 `ReadTailForTest` **恒返回** `"用户正文;ip"`，断言增量 ≤ 1。我手算：
   - **当前 HEAD**：第 0 轮 keep=3 → `+= 3`，budget=2；第 1 轮 keep=3 但 `3 <= budget(2)`✗ → 落 head：`head=3 <= 2`✗ → return。**合计 3。**
   - **修复 A 之后**：第 0 轮 keep=0 → head=3 → `peelOne` `+= 1`，budget=4；第 1 轮 head=3 → `+= 1`，budget=3；第 2 轮 `+= 1`，budget=2；第 3 轮 `head=3 <= 2`✗ → return。**合计 3。**
   **恒定 probe 下两者都是 3** —— 因为 probe 不会随删除而变短，`MaxLeftoverRounds=4` 会一直喂同一个尾巴。**这条断言在正确修复后依然失败，会被误判成"没修好"。**
   **必须改成有状态 probe**（见 §⑤ 的正确写法）。

---

## ③ 误报清单

> 以下条目我**不建议按原报告修**，或需降级/改措辞。按"误报严重度"排序。

| # | 报告 | 原结论 | 裁定 | 说明 |
|---|---|---|---|---|
| **M1** | 工程师 BUG-11 | 测试断言 #3：`SnippetDeletesForTest` 增量 **≤ 1** | ❌ **测试本身错** | 恒定 `ReadTailForTest` 下，正确修复 A 也得到 3（4 轮 × peelOne）。这条断言修好之后仍红，会误导修复者。见 §⑤ 的有状态 probe 写法 |
| **M2** | 工程师 BUG-11 | "一次删 3 个会把 `见` 一起吃掉"/"多删用户正文" | ❌ **算术错** | `keep` 恒等于尾巴上匹配到的前缀长度，删 `keep` 个不可能越过匹配边界。新旧实现删除**总量相同**，差别只在粒度与可中断性。屏幕级验收"正文一个字符都不许少"这条**当前实现下不会红** |
| **M3** | 架构师 2.9 | P/Invoke 重复声明"实测 18 组" | ⚠️ **严重低估（真实 107 组）** | 结论方向对，但 18 这个数字会让修复排期被严重低估。不过报告表格里逐个列出的行号**全部正确** |
| **M4** | 架构师 2.8 | "真实的编译期循环依赖" | ❌ **措辞错** | Core 与 Modules 在**同一 csproj / 同一程序集**内，是命名空间级双向引用。编译期循环依赖在 .NET 里不可能存在于同一程序集内 |
| **M5** | 架构师 2.1 | `SnippetDebugOn` **11 处读取点，其中 2 处在每键路径** | ⚠️ **11 是出现次数（10 读取 + 1 定义）；"每键路径"实为 1 处** | 每键路径只有 `Triggers.cs:684`，且它前面有 3 个早退（`:643`/`:655`/`:672`）—— **用户没配别名时每键 0 次**。把它当 P0 会挤掉真 P0 的排期 |
| **M6** | 工程师 BUG-11 | "7 处调用点都在每键路径"（转述） | ❌ **两个数字都错** | 真实 10 处读取点；那 7 处是 `ObserveSnippet` 内的子集，其中 6 处被空格/回车门控。team-lead 转述的这条交叉印证**不成立** |
| **M7** | 架构师 冲突1 | `DialogNative.cs:164` 缺 `SetLastError` 是"FileDialog 路径的活缺陷" | ⚠️ **定性错** | 该声明**零调用点**，自 v1.3.16（`b70ea4c`）引入起就是死声明。应降级为"死代码清理 / 声明一致性"，甚至可直接删掉 |
| **M8** | 架构师 2.3 | `NoteSnippetFocus` **4 次** P/Invoke | ⚠️ **漏算 1 次** | `WindowService.RootOf`（`WindowService.cs:43-48`）内部还有一次 `GetAncestor`。实际 5 次 |
| **M9** | 工程师 BUG-03 | `announce:false` 那条路径"完全无提示" | ⚠️ **不准确** | `AppHost.Settings.cs:475-476` 把 `mergedGestures` 数字拼进了"配置已重新加载"那条提示 |
| **M10** | 工程师 BUG-03 | 导入路径"静默" | ⚠️ **不准确** | `GestureImport.cs:96-101` 有逐条明细输出 |
| **M11** | 工程师 BUG-03 | "立即落盘" | ⚠️ **不准确** | `SaveSettings()` 走 `RequestSave` = 400ms 防抖 + 后台写线程，不是同步落盘 |
| **M12** | 工程师 BUG-02 | "215 次 AttachThreadInput" | ⚠️ **略低（实为 220）** | 200 次 tick（`:1058`）+ 20 次后台线程（`:975`）。**430 次广播这个数字是精确的** |
| **M13** | 产品 T1 | 浅色主题 + 纯黑背景 `#838487` = **4.66** | ⚠️ **这格算错（我复算 5.62）** | 其余格子（1.71 / 2.90）复算一致。不影响 T1 的 P0 定级 |
| **M14** | 产品 T11 | "62 处 SaveSettings" | ⚠️ **实测 64 处** | 4425 行这个数字正确 |
| **M15** | 架构师 2.7 | "单次输入至少重建 3 遍" | ⚠️ **需加限定** | `StartFileQuery:3773-3776` 在 chip 模式或输入 <2 字符时早退，只有 2 遍 |

**没有误报、值得直接修的**：BUG-01、BUG-04、BUG-05、BUG-07、T2、T5、T6、架构 2.1（回归本身）、2.10。

---

## ④ 修复实施顺序建议

依赖关系（`→` 表示必须先做）：

```
【批次 0 · 与 ipglass 无关，可立即并行】
  BUG-04（KeyEvent 加 flags 通道）      ← 独立，2 个订阅方，成本最低
  BUG-07（静默期假成功）                 ← 独立
  架构 2.1（SnippetDebugOn 改回 static readonly） ← 一行改动
  BUG-11 方案 A（恢复后缀语义）           ← 纯函数，但必须补 SelfTest 断言
  BUG-03（手势去重撤销入口）              ← 独立
  冲突1 死代码清理（删 DialogNative 声明） ← 零风险
  AltDragSink.cs:1526（12-03 遗留 P0-3） ← 独立，被三份报告漏掉

【批次 1 · 有依赖】
  BUG-05（NativeHook._started 加 volatile/锁）
    → BUG-01（Raw 补喂自激）  ← 两者都动钩子启停，同一次改动更安全

【批次 2 · UI】
  T1（前景色板按实时玻璃底色重算）
    → T3（ipglass 出图判据）  ← PM 已指出耦合（03-ui-ux.md:1042），我确认：
        T3 让玻璃在打字时活起来 → 底色实时变化 → T1 的对比度问题暴露更频繁
  T2（手势轨迹 alpha）+ 手势名称框描边  ← PM 建议一起改，我确认同源
  T5（引导页 Esc 不静默开自启）← 独立
  T6（卡片 160 DIP）           ← 独立

【批次 3 · 必须合并到同一次发版（都要重编 ipglass）】
  架构 2.6（渲染线程生命周期：收起后真正退出或降到 1Hz）
    → 产品 T3（busy 判据改鼠标 idle）
    → 架构 2.4 / 冲突2（ipglass panic 策略：改 unwind + 12 个导出全包 catch_unwind）
  ★ 2.6 必须先于 T3：T3 的"忙时 Liquid 置 0"在 2.6 未修时无收益
    （busy 时 GlassLoop 本来就 continue 不调 Render —— QbarWindow.xaml.cs:1726）
```

**关键排序理由**：
- BUG-11 放批次 0 —— 它是纯函数、有现成测试缝、且**当前正在造成可见的功能回归**（后缀残留永久不删），成本最低收益最高
- BUG-04 放批次 0 —— 全仓只有 2 个 `KeyEvent +=` 订阅方，改委托签名成本极低，却能去掉一整套"靠 `_snippetSpaceArmed` 猜原生有没有吞键"的推断逻辑
- 架构 2.1 虽然被标 P0，但真实每键开销只有 1 次环境变量读（且需用户配了别名），**不应占用批次 0 的 P0 名额**
- 批次 3 的三件事**必须同一次发版**，否则要重编两次 ipglass

---

## ⑤ 每条 P0/P1 的验证方案

### BUG-11（方案 A）· 纯函数 + 有状态 probe，**可完全自动化**

```csharp
// ① 两条纯函数断言 —— 当前 HEAD 上都会红
CheckEqual("后缀那条不认前缀残留",
    HotkeyEngine.TrailingTriggerLength("x;ip", ";ipdv"), 0);      // 当前 3
CheckEqual("后缀那条认后缀残留",
    HotkeyEngine.TrailingTriggerLength("xpdv", ";ipdv"), 3);      // 当前 0

// ② 现有两条必须保持绿（它们落在前后缀重合区，抓不到这个反转）
CheckEqual("整串", HotkeyEngine.TrailingTriggerLength(";ipdv", ";ipdv"), 5);
CheckEqual("单字符", HotkeyEngine.TrailingTriggerLength("x;", ";ipdv"), 0);

// ③ 大小写不敏感不能丢（方案 A 回退时最容易漏这条）
CheckEqual("大写后缀残留", HotkeyEngine.TrailingTriggerLength("xPDV", ";ipdv"), 3);

// ④ 有状态 probe —— 关键：probe 必须随删除变短，否则恒定尾巴会让
//    MaxLeftoverRounds=4 一直喂同一个字符串，正确实现也删 3 个（工程师的
//    "增量 ≤ 1" 断言就是这么错的）。
[Fact]
public void RemoveSnippetLeftover_SuffixResidue_DeletesExactlyResidue()
{
    var engine = NewEngineForTest();
    const string tail = "用户正文;ipdv";        // 5 个字符的后缀残留
    int deleted = 0;

    engine.ReadTailForTest = () => tail[..^engine.SnippetDeletesForTest];
    engine.SleepForTest = _ => { };              // 不真等 120+40+25ms

    engine.RemoveSnippetLeftoverForTest(new Snippet { Trigger = ";ipdv" });

    deleted = engine.SnippetDeletesForTest;
    Assert.Equal(5, deleted);                    // 当前 HEAD：0（永久残留）
    Assert.Equal("用户正文", tail[..^deleted]);  // 正文一个字符都不许少
}

[Fact]
public void RemoveSnippetLeftover_PrefixResidue_DeletesOnePerRound()
{
    var engine = NewEngineForTest();
    const string tail = "用户正文;ip";           // 3 个字符的前缀残留
    var perRound = new List<int>();

    engine.ReadTailForTest = () => tail[..^engine.SnippetDeletesForTest];
    engine.SleepForTest = _ => perRound.Add(engine.SnippetDeletesForTest);

    engine.RemoveSnippetLeftoverForTest(new Snippet { Trigger = ";ipdv" });

    // 粒度断言：每轮只删 1 个（peelOne 保护），总量 3
    Assert.Equal(3, engine.SnippetDeletesForTest);
    Assert.Equal(new[] { 0, 1, 2 }, perRound);   // 当前 HEAD：{ 0 }（一次删 3）
}
```

- **要不要真单测**：要。纯函数 + 已有 `ReadTailForTest`/`SleepForTest`/`SnippetDeletesForTest`/`RemoveSnippetLeftoverForTest`（`Bindings.cs:217/220/124/265`）四个缝，零产品代码改动
- **手动复现**：记事本 + 中文输入法，触发词 `;ipdv`，别名内容**末尾写成触发词后缀**（`……见pdv`）。展开后屏幕永久留着 `pdv` —— 这是当前 HEAD 的可见回归
- **需要工具**：无

### BUG-03 · 可自动化（纯数据层）

```csharp
[Fact]
public void Merge_TwoGesturesSameShapeDifferentAction_KeepsBoth()
{
    var s = new AppSettings();
    s.Global.Gestures = new List<Gesture> {
        new() { Name="复制", Trigger="右键", Pattern="→", Action="copy",  UseCount=5, Enabled=true },
        new() { Name="粘贴", Trigger="右键", Pattern="→", Action="paste", UseCount=3, Enabled=true },
    };
    int merged = GestureDedupe.Merge(s, "测试", oncePerSnapshot: false);
    Assert.Equal(0, merged);                      // 当前：1（静默删掉"粘贴"）
    Assert.Equal(2, s.Global.Gestures.Count);
}
```

- **判据必须补**：`SameShape`（`GestureIdentity.cs:201-219`）与 `Fingerprint`（`GestureDedupe.cs:83-130`）都**不看 Action/Name/Enabled** —— 建议在 `SameTrigger` 里加 `&& a.Action == b.Action && a.Name == b.Name`
- **撤销入口**：`.bak` 会被下一次保存冲掉（`SettingsStore.cs:779-789`），`.good` 存的是"合并后"（`:791-803`）帮不上。需要独立的手势快照
- **手动复现**：配两条同形状不同动作的手势 → 切一次主题（触发 `AppHost.cs:505`）→ 手势页只剩一条
- **需要工具**：无

### BUG-04 · 可自动化（断言 + 集成）

- **单元**：`NativeHook.HookEvent.Flags`（`NativeHook.cs:48`）已带 bit31；加断言 `(e.Flags & 0x8000_0000u) != 0` 在 iphook 吞键时为真
- **签名改动**：`KeyboardHook.cs:99` 从 `Func<int,bool,int,bool>` 改成 `Func<int,bool,int,uint,bool>`（末位传 flags）。**全仓只有 2 个订阅方**（`HotkeyEngine.cs:698`、`SelfTest.Input.cs:2679`），改起来很轻
- **回归**：`KeyEvents.cs:106` 的 `spaceSwallowedByTable` 改为读真实 flags；断言"原生吞了空格时不再补发"
- **手动复现**：原生钩子模式下打 `;ipdv` + 空格，观察 `;` 是否还留在屏幕上
- **需要工具**：`--trace`（`KeyboardHook.cs:279-287` 已能显示 `[吞]`，可直接对照）

### BUG-05 · 可自动化（并发压力）

```csharp
[Fact]
public void TryStart_Concurrent_DoesNotLeakRefs()
{
    // 16 线程 × 1000 次 TryStart/Stop，看 _refs 是否归零、钩子是否只装一次
    Parallel.For(0, 16, _ => { for (int i = 0; i < 1000; i++) { NativeHook.TryStart(); NativeHook.Stop(); } });
    Assert.Equal(0, NativeHook._refs);   // 需开放 internal 访问
}
```

- **修复**：`NativeHook.cs:105 _started` 加 `volatile`，或把 `:150` 的判断与 `:165-166` 的赋值收进同一个 `lock`
- **手动复现**：极难（窗口极窄），建议只靠压力测试
- **需要工具**：无

### BUG-01 · 需构造钩子静默，**半自动**

- **单元**：给 `RawReplayPolicy.PendingKey`（`RawReplayPolicy.cs:29`）加 `bool Physical` 字段；断言 `Plan` 不会把 `Physical == false` 的键放进 `ReplayPlan.Keys`
- **集成**：`HotkeyEngine.RawReplay.cs:63` 的硬编码 `injectLevel: -1` 改为传入记录的 physical；断言 `OwnWindowInputMode` 下注入键被 `:1296` 早退
- **手动复现**：让钩子静默（`LowLevelHooksTimeout` 300ms 摘钩线）→ 在 Qbar 里打字 → 观察按键是否自我放大
- **需要工具**：需要能触发钩子摘钩的场景（可用调试器挂起钩子线程模拟）

### BUG-02 · 需数系统调用，**手动 + 计数断言**

- **计数断言**（可自动化）：把 `WindowService.ForceForeground` 的调用包一层计数器，断言"一次 Qbar 唤出 ≤ 1 次 `AttachThreadInput`、0 次 `SPIF_SENDCHANGE`"
- **修复方向**：`QbarWindow.xaml.cs:1018-1021` 的 20ms × 200 次 + `:970-989` 的后台 20 次 → 合并成**一条**路径、指数退避（20→50→100→200ms）、总预算 4 秒；`allowUnlockTimeout` 只在最后 1 次尝试时开
- **手动复现**：在 WPS/Electron 里唤出 Qbar，用 Process Monitor 过滤 `SystemParametersInfo` 与 `AttachThreadInput`
- **需要工具**：**Process Monitor**（数 `SPIF_SENDCHANGE` 广播）或 API Monitor

### BUG-07 · 可自动化

```csharp
[Fact]
public void SendCount_DuringQuietPeriod_ReportsFailure()
{
    InputSender.QuietUntil = DateTime.Now.AddSeconds(5);
    try {
        int sent = InputSender.TapAll(0x08, 3);
        Assert.Equal(0, sent);     // 当前：3（一个都没发却报满额）
    } finally { InputSender.QuietUntil = DateTime.MinValue; }
}
```

- **修复**：`InputSender.cs:231-240` 静默期应 `return 0`（或抛/记标志），让 `Bindings.cs:732` 的补发分支能触发
- **手动复现**：启动后 2 秒内（`AppHost.cs:530`）触发一次别名展开，观察触发词是否留在屏幕上
- **需要工具**：无

### T1 · 手动 + 截图比对（**不建议自动化**）

- **验证方式**：写一个离线脚本，按 `shaders.rs:390-399` 的管线（`SATURATION=1.35`/`CONTRAST=1.04`/`BRIGHTNESS`/`tintA=0.31`）代入 7 种"主题 × 桌面底色"组合，算出玻璃底色，再与 `ApplyForegroundPalette`（`QbarWindow.xaml.cs:1306-1321`）给出的前景色算 WCAG 对比度，断言主文字 ≥ 4.5:1、三级文字 ≥ 3:1
- **修复方向**：前景色不能只由配置里的 `_panelColor` 决定 —— 要么给玻璃加一层"底色亮度自适应"的遮罩，要么在 `PrimaryOn` 里按**实测玻璃底色**（可从 `ipglass_debug_pixel`，`lib.rs:1715`）决定黑/白字
- **手动复现**：深色主题 + 液态磨砂 + 白色浏览器窗口，按 Caps+Q
- **需要工具**：截图工具 + 对比度计算器；`ipglass_debug_pixel`（`lib.rs:1715`）/ `ipglass_debug_save_bmp`（`:1749`）可导出实际像素

### T5 / T6 · 手动

- **T5**：断言 `OnboardingWindow.xaml:104` 的 `StartupOn` 默认 `IsChecked` 为 `False`，或 Esc 走"不改动设置"的独立分支（当前 `OnSkip → Finish` 会写 `StartWithWindows`）
- **T6**：断言 `GestureMenuWindow.xaml:229` 的 `Menu.Card` 宽度改为 `MinWidth=160` + `MaxWidth=320`，或按最长条目自适应
- **需要工具**：无

---

## ⑥ 遗漏与风险提示

### 三份报告都漏掉的

1. **`AltDragSink.cs:1526` 的 12-03 P0-3 至今未修**（见 §① 冲突 6）—— `WM_SYNCPAINT` 用 `0u` flags + `painted == IntPtr.Zero` 二义判定，全仓 0 处 `1460`/`ERROR_TIMEOUT`。这是 roadmap 里明确列过的 P0
2. **`iphook` 35 个 `extern "C"` 导出只包了 5 个 `catch_unwind`** —— 其余 30 个（含 `iphook_wait:186`、`iphook_drain:1061`、`iphook_swallow_set_mods:1117`）未包。**当前无 panic 源，可接受**；但若将来往这些函数里加逻辑，会直接带走 WPF 进程。建议加一条"新增导出必须包 catch_unwind"的 CI 检查
3. **`SettingsStore` 无跨进程锁** —— `grep "Mutex\|Global\\\\" SettingsStore.cs` **0 命中**。当前 `HookHost` 只 `Load()` 不写（`HookHost.cs:66/341`），所以**暂时没有并发写**；但 `HookHost.cs:397-405 SafeStamp()` 每秒读 mtime，一旦将来宿主需要写设置就会撞上 `SettingsStore.cs:767 FileShare.None` 的 `.tmp` 争用
4. **`GestureDedupe._lastFingerprint`（`GestureDedupe.cs:38`）是进程级静态、无锁** —— 多线程同时触发合并时可能读到撕裂值。当前调用点都在 UI 线程，风险低

### 我抽查过、**未发现问题**的区域

| 文件 | 行数 | 结论 |
|---|---|---|
| `Core/Caching/LruCache.cs` | 114 | **全文已读，正确**。`TryGet`/`Set`/`Clear` 均 O(1)，淘汰走 `_order.Last`；`capacity < 1` 抛异常；无锁是**刻意设计**（类注释明说"所有调用方必须在自己已有的锁里用它"，`IconCache` 用 `Gate`）。`KeysForTest` 只给自检 |
| `Core/Qbar/IndexHousekeeping.cs` | 124 | `ShouldDelete`（`:53-59`）规则够窄：必须 `StartsWith(activeName + ".")`（所以 `file-index-tantivy2` 不算）**且** ≥7 天未动。抽成纯函数 + 有 `TestIndexHousekeeping` 挡着。**未发现问题** |
| `Core/Qbar/FavoriteUsage.cs` | 180 | `Gate` 锁覆盖 `Record`（`:65`）/ `Score`（`:86`）/ `Flush`（`:128`）/ `SaveLocked`（`:135`）/ `EnsureLoaded`（`:153`）。**未发现问题** |
| `Core/Settings/SettingsStore.cs` 写入路径 | — | `:767` 写 `.tmp` 用 `FileShare.None` + `flushToDisk: true`；`:779-789` 的 `.bak` 与 `:791-803` 的 `.good` **都走 tmp + `File.Move` 原子替换**（注释解释了"直接 Copy 会被 `Stop-Process -Force` 打成半截"）。**单进程内设计正确** |
| `Core/Input/InputSafety.cs` `SystemIdleMs` | — | `:127-142` 走 `GetLastInputInfo`，注释明说"键盘+鼠标+滚轮都算输入" —— 这是 T3 判据错的原因，但**函数本身正确** |
| `Core/Glass/LiquidPresets.cs` / `LiquidRuntime.cs` | — | 三档预设（`:50/58/66`）**均无 Liquid 字段**，`LiquidRuntime.cs:27 Flow = 16.0` 是唯一来源，`QbarWindow.xaml.cs:1866` 硬编码引用 —— 与 T3 结论一致，**未发现新问题** |
| 空 `catch {}` 统计 | — | 精确 `catch {}` **383 处**、含变体 **409 处**。我**未逐个筛查**，只抽查了 `Bindings.cs`（`:410/:413` 诊断写盘失败）、`KeyboardHook.cs`（`:1071-1085 StopFocusTimer`）等几处，均有注释说明且不影响主逻辑。**这一项需要专门一轮筛查，本报告不覆盖** |

### 未覆盖声明（诚实边界）

- 工程师 BUG-06 / BUG-08 / BUG-09 / BUG-10、架构 2.11–2.14、产品 T4/T7/T8/T9/T10 **本轮未复核**
- `Core/Qbar/QbarIndex.cs`（2308 行）、`SuggestionProvider.cs`（1114 行）、`FavoriteCapture.cs`（635 行）、`Content/ContentIndex.cs`、`Settings/StartupManager.cs`、`Settings/StartupTask.cs` **本轮未深审**（前两项只确认了文件存在与规模）
- 产品 T11 的 FontSize 覆盖 / FontFamily 字面量**未逐处核实**
- 架构 2.2 的"200 条别名单键约 800 次分配"**未做实测量级验证**，只确认了分配源清单
- 产品 T1 的次级/三级文字各格对比度**未逐格复算**（只复算了主文字 1.71 与 `#8A93A6` 2.90 两格，另发现 `#838487` on `#000000` 一格 PM 算错）

### 给 team-lead 的排期建议

**批次 0 里最该先动的是 BUG-11 方案 A** —— 它是本轮唯一一条"当前正在造成用户可见功能回归 + 纯函数 + 有现成测试缝 + 修复成本极低"的条目。但**必须按 §⑤ 的有状态 probe 写测试**，不要用工程师给的"增量 ≤ 1"那条（那条修好之后还是红的）。

**BUG-04 是性价比第二高的** —— 2 个订阅方，却能删掉一整套推断逻辑。

**架构 2.1 应从 P0 降到 P2** —— 回归是真的，但每键只有 1 次环境变量读、且需用户配了别名，不该占 P0 名额。
