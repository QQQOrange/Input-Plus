> **更早的版本（v1.7.99 及以前）见 [CHANGELOG-archive.md](CHANGELOG-archive.md)。**
> 本文件只保留最近约 30 个版本 —— 不是历史被删了，是它太长了（1.24MB）：
> 每次发版的 diff、GitHub 的渲染、编辑器的打开都要付这份钱。

## v1.9.51 — P0 健壮性加固：跨进程状态可观察事实兜底、提权钩子归属澄清、泵卡死代次交接（默认关）（2026-12-18）

> 来源：对重构版四大子系统做「自研 vs 原版」对比评审后落的 P0 三项。全部默认关/零行为变更，本地搜索内核未动。

- **跨进程状态改为「可观察事实为准」（T02）**：原先只有 SNIPSCOPE 有断线兜底，CAPTURE/ENABLED/SUSPENDED/SWALLOW 都是一次性命令，管道丢一段就静默失效。新增 `HostStateSnapshot`（Capture/Enabled/Suspended/Swallow/Scope 五项）与 wire `STATE <0|1>×5`、纯函数 `ParseHostState` 严格校验（6 段、前缀精确、值∈{0,1}，坏行仅 Trace）、幂等 `ApplyHostState`（闸门用 `ExpandedByPopup` 防重复 Enter）；宿主 ctlThread 加 `STATE ` 分支且兼容旧宿主忽略未知行。主侧 `BuildHostState`/`SendHostState`/`FlushHostState`/`TryFlushLatestState` 用「最新值槽」(失败留槽、新值覆盖、成功清槽)，挂到 PumpHookTraffic 3s 巡检、控制管道重连、宿主 READY 交接三处。新增 `SelfTest.HostState.cs`：32 种组合往返、坏行拒绝、连发两次幂等、断线补发、`OrphanScopeExpired` 真值表含「回到自家窗口」、D26 接线断言。
- **提权窗口钩子归属澄清（T01，降级实现）**：实码确认提权时钩子本就装在提升进程（`Engine.Start(installHook:!HookHostReady)`）、高 IL 钩子可见提权窗口，原「显式提权钩子进程」方案风险过高且目标已达成，故降级为零行为风险版——新增纯判据 `HookOwnerFor`（elevated 恒 InProcess）与 `HookOwner` 枚举；订正 `ElevationNotice.Text`/`ElevationState` 里"注入下沉给普通权限中继"的 stale 文案；提权早退加结构化日志 `IL=Elevated, Hook=InProcess, Route=InProcess`；订阅统一走 `ClaimCaptureSinkSubscription` 只挂一次；新增默认关 `ForceLegacyRelayHost` 仅供调试（默认 false 时行为逐字不变）。relay 协议未动。新增 `TestElevatedHookPlacement` 验真值表/默认关/订阅一次/文案订正。
- **泵卡死安全修复 + 故障注入自检（T03，默认关）**：`iphook/ring.rs` 的 `EventRing` 增 `consumer_epoch`，新增 `drain_epoch`（epoch 不符返回 0 且不推进 read_pos）/`bind_consumer`（置 epoch + reset_consumer，seq 单调），保留旧 `drain`；`lib.rs` 导出 `iphook_drain_epoch`/`iphook_bind_consumer`（catch_unwind + 空/cap 守卫）。`NativeHook` P/Invoke 缺导出时吞 EntryPointNotFound/DllNotFound 降级为"不修"；`NativeBackend` 用 `_pumpGen` 绑代次、重建前 `BindConsumer`、`EnsurePump(force)` 可覆盖 IsAlive 拒绝、`ForceRebuildPump`；`HookPumpPolicy` 新增纯函数 `ShouldForceRebuild` 与 `IHookPumpControl`/`PumpFaultOutcome`/`HookPumpRecovery` 状态机；探针 PumpStalled 分支接 `ForcePumpRebuild`（**默认关**，old-pump 夺队列问题由代次绑定解决）。新增 `SelfTest.HookPumpFault` 用 fake 驱动全状态机，不碰全局钩子；Rust 2 个 ring 单测。真机泵卡死恢复/提权 UAC 行为当前环境不可复现，默认关保证此刻零风险，留待真机 soak 后再决定是否默认开。
- **构建/测试基线**：`dotnet build` Debug 0 警告 0 错误；`cargo test --offline` iphook 20 passed / 0 failed；`--selftest` 全量两次独立隔离目录 **10870 通过 / 0 失败 / 1 跳过**（基线 10846/1/1 的唯一 p99 抖动本次未复现）；新增子集 HostState 16/0、ElevatedHookPlacement 11/0、HookPumpFault 11/0。QA 独立复现并判定路由 NoOne。设计文档见 `docs/design/P0-1.9.50-detailed-design.md`。
- **CI 发版门禁修复（同版重建）**：首次 `v1.9.51` CI 在 `gen_sbom.py --strict` 失败——`bitflags/libc/time-macros` 的 license 只在开发机 warm Cargo registry 里读得到，Windows 冷缓存不下载这些非目标平台 crate，`--strict` 误报 `missing=2`；随后中文诊断行撞上 CI 默认 cp1252 抛 `UnicodeEncodeError`，把真正原因盖住（Release 未创建、资产未上传）。补录三条 crates.io 取证到 `docs/SBOM-EVIDENCE-WAVE-G.tsv`，并让脚本 stdout/stderr 强制 UTF-8；干净 worktree 全量发布链与 SBOM 严格模式本地通过。

## 未发布 — 合规重构（Wave K / Wave L）

> 尚未发布；此处只记改动范围，版本号仍为 1.9.50。

- **第三方依赖清零（Wave K）**：`InputPlus.csproj` 不再引用任何 NuGet 包；`third_party/tantivy` 目录删除，本地索引内核换为自研零依赖 `src/ipidx`（`IndexNative.cs` / `QbarIndexBackend.cs` 为改名后的 FFI 层与 Qbar 索引后端）；Lua 运行时、PDF 文本抽取、拼音内核、WMI 亮度读写均为自研实现（`Core/Scripting/`、`Core/Qbar/Content/PdfTextExtractor.cs`、`Core/Qbar/ChinesePinyin.cs`、`Core/Windows/WmiBrightness.cs`）。`src/iphook` 仍依赖 15 个 Rust crates（`windows` 系 + `proc-macro2`/`quote`/`syn`/`unicode-ident`，`MIT OR Apache-2.0`，`unicode-ident` 另含 `Unicode-3.0`）。（2026-12-18 修订：索引内核已回退 vendored tantivy，`third_party/tantivy` 恢复，FFI 层/后端名回到 `TantivyApi.cs` / `QbarTantivyBackend.cs`，详见本文件同日条目与 `docs/GATE.md` §8.23。）
- **拼音内核升级（Wave L-1）**：`ChinesePinyin.cs` 收集多读音、增加常用词组消歧（最长匹配优先，如 重要→zhongyao、重庆→chongqing、银行→yinhang），修正 `can_g`→`cang` 音节；新增自检 `TestPinyinKernel`（「拼音内核」分组 32 条，位于 `SelfTest.QbarSearch.cs`）；规格见 `docs/design/pinyin-kernel.md`。同时完成 9 项止血（注释中性化、设置项命名 `Wg2*`→`Gesture*`、`GlobalSearch` 别名去 `altdrag`、自检文件 `SelfTest.CapsloxLayer.cs`→`SelfTest.DefaultLayer.cs` 等，持久化键不变）。
- **证据链收口（Wave L-2）**：`THIRD-PARTY-NOTICES.md` 改为留痕式声明（当前依赖 + 历史随包组件留痕）；`licenses/` 只保留当前依赖许可原文 5 份（取自 cargo registry；2026-12-18 回退 tantivy 后为 6 份，恢复 `licenses/tantivy-MIT.txt`），`tools/license.sha256` 同步；`tools/gen_sbom.py --strict` 输出 19 个组件（15 crates + 4 个历史/参考组件；2026-12-18 回退 tantivy 后为 154 个组件 = 135 ipidx crates + 15 iphook crates + 4 历史/参考）全部带许可；账本/审计矩阵重生成且 `tools/ledger_check.py` violations=0；两个 CSV 生成器加 `--dry` 与原子写，`--out` 支持任意盘。
- **按住拖拽触发键修复（Wave L-4）**：Wave E-2 重构后 `HoldDragHostAdapter` 把触发键订阅在手势服务的「仅鼠标」钩子（只装 `WH_MOUSE_LL`）上，`KeyEvent` 永不触发，`_triggerDown` 恒 false → 按住触发键点鼠标无反应。修复：`KeyboardHook.Start(mouseOnly, keyboardOnly)` 增加「只装键盘」形态（`HookBackendBase` / `ManagedThreadBackend` 透传，只装 `WH_KEYBOARD_LL`）；`HoldDragHostAdapter` 改为鼠标侧 `_hook`（`Gestures.Hook`）+ 触发键 `_keyHook`（`AppHost.EnsureHoldDragKeyHook()` 懒启动的专用键盘钩子）双来源，`Installed`/`_active` 要求两条都在位；`AppHost.Shell.Dispose` 释放专用钩子；新增 `SelfTest.W4.TestHoldDragKeyboardWiring` 12 条回归断言。
- **按住拖拽第三方窗口接管门修复（Wave L-5）**：用户反馈 Wave L-4 后仍「还是没用」。带诊断日志实测定位真因：`HoldDragHostAdapter.BeginSession` 的「本程序窗口白名单」判据写反（`if (!OwnWindowRegistry.IsAllowed(hwnd)) { if (!IsOwnProcess(window) || !HasCaption(hwnd)) return false; }`），`OwnWindowRegistry` 只登记本程序主窗口，对别家程序窗口恒为 `return false` 且无日志 → 所有第三方窗口（记事本、浏览器、资源管理器等）的按住拖拽被静默拒绝，会话从不建立。修复：抽出纯函数 `AllowsTargetWindow(ownAllowed, isOwnProcess, hasCaption) => ownAllowed || !isOwnProcess || hasCaption`，`BeginSession` 与 `RunOneShot` 两处统一调用（放行别家窗口；仅拒绝本程序无标题栏且未登记的附加菜单/覆盖层）；所有拒绝分支改走 `Reject(...)` 记 `[按住拖拽] 未接管：<原因>`，新增接管状态、鼠标键命中、会话开始/结束、窗口落位首帧/失败等诊断日志；`SelfTest.W4.cs` 新增 `TestHoldDragTargetWindowGate` 5 条回归断言。
- **按住拖拽跟手性修复（Wave L-6）**：用户反馈 Wave L-5 后「能触发但非常不跟手、整体效率比原版差」。对照原版 HoldDrag（`DragWorker` 独立 AboveNormal 工作线程 + `PostThreadMessageW` 合并过期移动；`SnapEngine` 只做工作区边 8 px 阈值吸附、无居中/邻窗吸附）定位三层根因并修复：① `LayoutSolver.Snap` 的 `EdgeWeights.Triple` t² 加权粘性吸附把每一帧窗口拉向工作区边/中心锚点（`--drag-sim` 光标累计 +100,+100 只跟出 +17.7,+3.4，前两帧原地、第三帧 X 反向 -5.2）→ 删除加权吸附，`DragController.ApplyMove` 只调用阈值型 `SnapSolver.Apply`（工作区边 14 px + 邻窗 16 px，进入才贴、离开即脱离）；② `WindowCommitter` 8 ms 合并窗口（首帧挂起、8 ms 后才提交）→ 改为矩形一变立即提交（`Submit` 即时写 `Committed` 并 `AppliedCount++`，`Tick`/`Flush` 返回 false、`HasPending` 恒 false），每个鼠标事件 1:1 提交；③ `HoldDragHostAdapter.OnMoveHook` 在钩子回调内同步 `SetWindowPos`（无 `SWP_ASYNCWINDOWPOS`，慢窗口阻塞整个低级鼠标钩子）→ 新增专用后台线程 `GeometryPump`（AboveNormal），钩子只做坐标换算与按窗口句柄合并登记（`EnqueueMove`/`EnqueueAlpha`），泵线程异步落窗、慢窗口追不上时丢弃过期帧、静止时必落最后一帧，不同窗口的收尾移动/透明度分键保存。顺带：`SnapSolver.SnapResize` 补缩放工作区边阈值吸附（不破最小尺寸）；`DragController.PointerMove` 首次移动分类修复（未强制模式抓边带也进 Resize，`--drag-sim` 第 8 步由 `Dragging/BeginDrag,ApplyMove` 更正为 `Resizing/ApplyResize`）；`SelfTest.W4.TestHoldDragResponsiveness` 新增 10 条跟手回归断言 + `--drag-sim` 1:1 断言，`docs/golden/drag-sim.golden.txt` 重生成（12 行 / 853 字节）。修复后 `--drag-sim` 逐帧 1:1：`720,420 → 740,440 → 760,460 → 780,480 → 800,500`；`--only=W4` 190/0；全量 10607/0/1。
- **右键缩放修复（Wave L-7）**：用户反馈 Wave L-6 后「左键移动正常，但右键不能调节窗口大小」。日志证据（`--export-log` 导出验证包加密日志）：右键会话正常建立（`鼠标键 vk=0x02 动作=Resize`、`会话开始 … 动作=Resize 阶段=HoldWait`、`窗口落位 第1次 成功=True`、`提交次数=2211`、`阶段=Settled`），但窗口尺寸始终 `2162x1350` 未变。根因：默认 `ResizeCenter=1`（中间带四向扩张）时 `ClassifyMode` 返回 `Left|Top|Right|Bottom`，旧 `LayoutSolver.Resize` 对四条边同加一个 `delta` —— 左右/上下同时选中时宽度/高度不变、窗口只平移。修复：① `LayoutSolver.Resize` 同轴两条对边都选中改为绕原中心对称缩放（宽 `original.Width + 2*delta.X`、高 `original.Height + 2*delta.Y`，按最小 120×90 夹取、中心不动）；② `SnapSolver.SnapResize` 对同轴双选边不吸附（贴一条工作区边会破坏中心对称）；③ `DragController.PointerMove` 强制 Resize 会话在缩放开后固定首帧边带（不再因指针离开原窗口矩形被改判成四向扩张，右键抓边带拖出原窗口仍只拉该边）；④ `WheelResizeSolver.Resize` 四向缩放绕中心对称。新增 `SelfTest.W4.TestHoldDragResizeGeometry` 12 条回归断言；`docs/golden/drag-sim.golden.txt` 不变（逐字节通过）。
- **按住拖拽：松开触发键后左右键仍能拖 / 缩（Wave L-8）**：用户反馈「松开触发键之后，左键和右键都还是能够继续执行移动或者拖拽改变大小功能」。日志证据（`--export-log` 导出验证包加密日志）：`14:53:53.612` 触发键 Enter 按下进了专用键盘钩子（`钩子回调耗时 65ms（vk=0x0D）`）并吞键置 `_triggerDown=true` → `14:54:03.913 [主窗口] 显示：抢前台=True`（前台切成 `inputplus.exe` 自己的窗口）→ `14:54:04.114` 起左键 / 右键仍按「触发键已按住」起 Resize / Move 会话（`proc=InputPlus`）→ `14:54:08.725 [钩子] 前台是自家窗口（inputplus.exe）期间 Raw 收到 70 个按键、钩子 0 个`，且此后无任何触发键抬起的补发记录。根因：低级键盘钩子看不到投递给本进程窗口的按键（热键引擎早有 Raw 兜底，按住拖拽没有），而 `_triggerDown` 只有专用键盘钩子在触发键抬起时才清位 —— 抬起只到了 Raw Input，`HandleTrigger(false)` 永不执行，状态一直停在「按着」。修复：① `KeyboardDeviceTracker` 新增 `RawKeyResolved`（设备解析完成、带设备标识、注入事件不触发）；② `HoldDragHostAdapter.NotifyRawKey` 把 Raw 看到的触发键按下 / 抬起接进同一状态机（只认物理键、按真实设备判名单不阻塞 `DeviceResolver`、与钩子那一路幂等），并区分「钩子吞过按下」与「Raw 单独看到的按下」（只有前者松手补发短按）；③ 短按补发改在 `_gate` 锁外发送（UI 线程 SendInput 会同步回调钩子，持锁发送有互等风险）；④ 新增 `ReleaseTrigger`，`AppHost` 在 `InputSafety.SessionBecameActive`（锁屏 / 解锁 / 睡眠唤醒）时强制清掉残留按住态，钩子重装清残留时记日志；`AppHost` 在 `_deviceTracker.RawKeyResolved` 上转发（过滤自检探针）。新增 `SelfTest.W4.TestHoldDragTriggerRelease` 10 条回归断言。
- **层内唤出附加菜单后鼠标按键失效 / 卡层（Wave L-9）**：用户反馈「用着用着鼠标按键就失效了，疯狂按 Esc 才恢复」。日志证据（`--export-log` 导出隔离目录 `app.log`）：`15:40:03.051 动作：attachMenu` → `15:40:03.063 [输入] 弹出物独占键鼠：开（层暂停，键鼠放行）` → `15:40:03.082 [中键菜单] 已弹出：IsActive=True IsVisible=True（6 条，fromKeyboard=True）`；期间无任何 `前台是自家窗口…改由 Raw Input 驱动` 记录；`15:40:04.513 [输入] 弹出物独占键鼠：关（层恢复）` 后 `15:40:04.519 点击：action=revealForegroundFile`；直到 `15:40:17.533 层里按了 Esc：退出层` + `15:40:17.533 引擎状态复位（按 Esc 退出层）：丢弃未完成的触发键会话` 才恢复。根因：触发键（Caps）在层内唤出附加菜单（`caps_lwin`）后菜单成为前台，提权 UIPI 下低级钩子收不到投递给本进程窗口的输入，菜单开着时松开的 Caps 抬起只有 Raw Input 看到；而 `FeedFromRaw` 当时把该 Raw 键当「钩子已处理过的重复键」在 `hookJustMoved` 分支丢掉（同一时刻 `ForegroundProcess` 缓存尚未更新也会走 `!usable` 门槛丢键），闸门开时的 0.1 早退分支也不记修饰键、闸门关/前台切回不做任何对账 → `_triggerHeld/_layerActive` 永久残留，菜单关掉后「层恢复」把层内未绑定的鼠标左右键全吞掉；鼠标事件仍刷新 `_lastKeyActivity` 拖住 30 秒看门狗，唯一出口是层里的 Esc 安全阀。修复：① `KeyboardDeviceTracker` 维护 Raw 物理按键状态（`_physicalDown` 集合防自动重复失衡、单调 `PhysicalSequence`、`LastPhysicalUpSequence`，只记 `physical=true` 的真实设备事件），`IPhysicalKeyState`/`TrackerPhysicalKeyState` 注入引擎（`AppHost` 在 `_deviceTracker.Start()` 成功后赋值，失败/退出置 null；为空时全部对账跳过、行为同旧版）；② `HotkeyEngine` 记会话开始时的 Raw 序号基线 `_triggerSessionSeq`（`OnTriggerDown` 记、`OnTriggerUp`/`ResetTriggerState` 清）；`ReconcileTriggerWithPhysical` 只在「Raw 看到过本次会话开始后的物理抬起」或「会话已超 300ms 且序号前进而此刻物理未按着」时复位（真按着时不误伤；修饰键触发键按 `FamilyCodes` 同族匹配）；③ `FeedFromRaw`：触发键自己的物理抬起 `activeTriggerUp` 直接补喂给 `OnTriggerUp`（绕过 `hookJustMoved`/静默期门槛，短按补发/双击判定照常；其余物理键进入时先对账）；`ownWindow` 判据改为 `EffectiveOwnWindowInput(cachedOwn, elevated, ForegroundIsSelfNow())`（前台切自家窗口瞬间缓存未更新也能认出来，`ownWindow` 下 `hookJustMoved` 不丢键）；④ 弹出物关闭（`OnPopupGateChanged(false)`）、鼠标按键（`OnMouseButton`）、前台离开自家窗口（`AppHost` 比对 `IsOwnProcess(prev) && !IsOwnProcess(now)`）时对账触发键与修饰键；⑤ `OnKeyEvent` 0.1 闸门放行分支照常 `UpdateModifierState(vk, down)` 并对抬起的键销 `_swallowedDown/_swallowedUp` 账，避免菜单期间松开的 Win/Shift 残留；⑥ `ReconcileModifiersWithPhysical` 按 Raw 物理状态清残留修饰键并销账。新增 `SelfTest.W9.cs` `TestW9RawReconcile` 29 条回归断言（`W9 ` 前缀）。

- **换包后旧实例没退出，新 exe 被单实例静默吞掉（Wave L-10）**：用户反馈 Wave L-9 后「这个问题仍然没有得到解决」。用验证包内 Wave L-9 exe `--export-log` 解密日志核实：`16:23:04.533 [INFO] 已有实例在运行，唤醒它并退出`（用户双击的新 exe 只做了单实例唤醒就退出）；正在运行的 `InputPlus.exe` 进程 PID 7632 创建于 `15:21:21`（早于 15:38 的 Wave L-8 与 16:09 的 Wave L-9 换包，实为 Wave L-7 旧构建），`app.log` 在 15:21 之后没有任何新启动记录；`16:23:29.140 触发键 capslock 期间按了其它键（vk=0x5B lwin）… 动作：attachMenu` → `16:23:29.150 弹出物独占键鼠：开（层暂停，键鼠放行）` → `16:23:29.166 [中键菜单] 已弹出（6 条，fromKeyboard=True）` → `16:23:29.626 前台已换成别的程序、菜单却还在 → 巡检收窗` → `弹出物独占键鼠：关（层恢复）` → `16:23:30.571 动作：attachMenu` → `16:23:32.110 激活行 revealForegroundFile` + `弹出物独占键鼠：关（层恢复）` → 之后无任何点击记录，直到 `16:23:46.105 层里按了 Esc：退出层` + `引擎状态复位（按 Esc 退出层）：丢弃未完成的触发键会话` 才恢复；`16:26:40 托盘退出已启动` → `16:26:46` 干净退出。即 Wave L-9 的修复代码从未被加载运行，用户复测的仍是 Wave L-7 旧实例。修复（防呆 + 可观测）：① 新增 `Core/BuildIdentity.cs`（exe 身份快照：路径 / UTC 写入时间 / 大小 / 版本；`IsOwnExeNewerThanRunning(ownWrittenUtc, runningStartedUtc)` 判据留 2 秒容差；`BuildStaleNotice` 生成提示）；② `Core/SingleInstance.cs` 新增 `FindRunningInstance()`（取启动最早的其它 Input Plus 进程 PID / UTC 启动时间 / 映像路径）；③ `App.xaml.cs` 单实例分支：写日志「已有实例在运行，唤醒它并退出」后核对当前 exe 写入时间与运行进程启动时间，若前者更新（旧实例仍在跑）→ 日志 `[单实例] 检测到旧实例…` + 手动启动时 `MessageBox` 明确提示「正在运行的实例 PID / 启动于 / 磁盘上的程序写入于，请先在系统托盘右键 Input Plus → 退出，确认托盘图标消失后重新启动」（`--tray` 静默自启不弹窗）；④ `AppHost` 启动日志新增 `[构建] exe=… 写入=… 大小=… 版本=… PID=…`；⑤ 新增 `SelfTest.W10.cs` `TestW10StaleInstanceGuard` 12 条回归断言（判据含 2 秒容差边界不误报、提示文案 PID / 双时间 / 托盘退出重启步骤、路径缺失、本机 exe 身份读取与描述）。

- **索引内核回退 vendored tantivy + Qbar 弹窗默认外观恢复（2026-12-18）**：用户反馈「还是换成 tantivy，自己实现的简直是一坨屎，而且你为啥这次改完之后 qbar 弹窗的 ui 也变了，这个要恢复成原来的样子」。
  - **搜索内核**：`third_party/tantivy`（609 文件，`git diff 7663d55^ -- third_party/tantivy` 为空）与旧版 `src/ipidx`（`Cargo.toml` 依赖 vendored tantivy 0.27.0 + `serde`/`serde_json`，`src/lib.rs` 3304 行，`tests/fixture.rs` 452 行，`Cargo.lock` 150 包）整体恢复，删除 Wave K 自研 `src/ipidx/src/{index,json,mmap,regex,search}.rs`；FFI 层/Qbar 后端名回到 `Core/Qbar/Search/TantivyApi.cs`（558 行）与 `QbarTantivyBackend.cs`（468 行），删除 `IndexNative.cs` / `QbarIndexBackend.cs`；`QbarFileBackend.Tantivy = 0`、`QbarSearchEngine` `Backend="tantivy"`、索引目录 `file-index-tantivy` / `file-content-tantivy`、`ContentIndex` 锁/schema 判据英文关键字同步恢复；`SettingsStore.NormalizeQbarBackend`（`QbarFileBackend.BuiltIn`→`Tantivy`）、`AppSettings.cs` / `App.xaml.cs` / `InputPlus.csproj` 注释、`SelfTest.QbarSearch.cs` 2 处 `QbarTantivyBackend`、`SelfTest.QbarContent.cs` 注释、`en-US.json` 6 行文案回到 tantivy 口径。**保留** Wave K 之后的自研 `ChinesePinyin`（Wave L-1 升级版）、Lua 运行时、`PdfTextExtractor`、`WmiBrightness` 及其自检，以及 Wave L-4..L-10 / Wave M / Wave N / 手势 / 单实例等全部后续修复。
  - **路径隐私修复**：vendored tantivy 的 panic location 会把本机源码根目录（`D:\Local AI\…`，189 处）写进 `ipidx.dll`，命中 `check_symbols.py` 隐私规则；新增 `tools/build_ipidx.py`（`CARGO_ENCODED_RUSTFLAGS=--remap-path-prefix=<仓库根>=.`）把路径压回 `.	hird_party\…`，重编 `ipidx.dll` 5,905,920 B（SHA-256 `1baae0fb80b61cd804d7a4055c13c96bf682f678b47a020ec9b2f2216f4ac7a0`），`BUILD.md` §1 改用该脚本并说明原因。
  - **Qbar 弹窗外观**：根因是 Wave H（`f8c9c90`）重写 `OnSourceInitialized` 时误删 `if (PresentationSource.FromVisual(this) is HwndSource hwndSource) { hwndSource.CompositionTarget.BackgroundColor = Colors.Transparent; }`（非分层窗口 WPF 合成底不透明 → 浅色亚克力透不上来、面板发暗）；`QbarWindow.xaml.cs`（4878→4882 行）恢复这 4 行，其余自 v1.9.49 起不可达的液态玻璃代码不恢复；`QbarWindow.xaml` / 主题 / 资源未改动。新增 `SelfTest.QbarAppearance.cs` 的 `TestQbarDefaultAppearanceGuard`（4 个必需 token + 3 个禁止 token + `ScreenPlacement.TryGetWorkAreaDipFor` 区段不得出现 `TryResolveWork(window` / `helper.EnsureHandle()`），并在 `SelfTest.cs` 注册。
  - **许可 / 声明 / 账本**：`licenses/` 回到 6 份（恢复 `licenses/tantivy-MIT.txt`，SHA-256 `92D94F45…95E06D`，`tools/license.sha256` 6 行）；`check_dist.py` `LICENSE_MIN_LICENSE_TEXTS = 6`、`release.ps1` `$minLicTexts`（>1.9.50）= 6；`THIRD-PARTY-NOTICES.md` 口径回到「当前依赖：vendored tantivy 0.27.0（135 crates）+ `src/iphook` 15 crates；历史移除：AltSnap/AltDrag 派生、5 个 NuGet」；`gen_sbom.py --strict` → `version=1.9.50, components=154, with_license=154, allowlisted=0, missing=0`；`PROVENANCE-LEDGER.csv` 恢复 41 条 Wave K 行口径、删除 7 条已删文件行、重算全部实存文件 loc、新增 `SelfTest.QbarAppearance.cs` 与 `tools/build_ipidx.py` 行；`PROVENANCE-LEDGER.auto.csv` 与 `PROVENANCE-AUDIT.csv` 重生成（591 文件；保留 584 / 隔离 7）。
  - **说明**：349 个 `Assets/engine-icons/*.png` 自 W5（`064f612`）起为合规自绘 monogram（影响 Qbar 结果行 / 标签图标），属主动合规改造，本轮未回退；若需换回旧图标需另行评估合规代价。

- **自检/构建基线**：Debug / Release 构建 0 警告 0 错误；`cargo test` ipidx **59 passed / 0 failed**（31 单元 + 28 夹具集成；重映射构建下同）；`--selftest` 全量两次独立隔离目录 **10845 / 10846 通过，0 失败，按设计跳过 1 项**（±1 为前台焦点环境依赖断言）；Release 单文件（`-p:IncludeDiagnostics=false`）**11,831,311 B**（SHA-256 `687b8292eba6a1d4c37f15a3c441cde3af443c4eecd72b1ccf3472f9fa4ee44e`；内含 `ipidx.dll` 5,905,920 B），`SYMBOL GATE PASSED (files=1 bytes=11831311)`；`gen_sbom --strict` 154/154；`ledger_check` rows=193 violations=0。
- 六门中 G2（律师意见）、G3 真机清单、G6（FTO）仍为外部依赖，未闭合；仍按 GPLv3 陈述。

## v1.9.50 — 修复 Qbar 默认外观回归：Show() 前定位不再提前创建 HWND，恢复 v1.9.1 的浅色系统亚克力磨砂（2026-12-15）

> 来源：用户反馈「之前删掉液态磨砂之后把 Qbar 外观搞坏了，删掉之前版本的默认几乎就是想要的（v1.9.1 的默认外观）」。
> 根因在 v1.9.48 F08 的「Qbar 首开按目标屏定位」，v1.9.49 的默认外观路径本身（Attr=19 / state=4 / TintFill / 圆角）没有被改坏。

### 根因：F08 预定位在 Show() 前借 EnsureHandle 提前建了 Qbar 的 HWND

- v1.9.48 F08 让 `QbarWindow.Open()` 在 `Show()` **之前**调用 `ScreenPlacement.TryGetWorkAreaDipFor(this, foregroundWindow, out workDip)` 按目标屏（前台窗口所在显示器）算 `Left/Top`。
- 该函数内部走 `TryResolveWork(window, target, …)`，第一件事是 `hwnd = helper.Handle; if (hwnd == IntPtr.Zero) hwnd = helper.EnsureHandle();` —— **提前创建了 Qbar 的 HWND**。
- Qbar 的默认材质是 Win32 亚克力：`OnSourceInitialized` → `ApplyPanelTint` → `ApplyAccent` → `SetWindowCompositionAttribute(Attr=19, AccentState=4, AccentFlags=2)`。由于 HWND 在 `Show()` 前已建好，`OnSourceInitialized` 在窗口尚未显示时就跑完了；随后 `Show()` 显示出来的窗口底层是黑色，α≈55 的浅色 `TintFill`（`#37F5F8FC`）叠在黑底上变成 `(53,53,54)` 的深灰面板。
- 现场对比（全新隔离配置目录，同一条截屏探针）：v1.9.46 面板均值 `[237.6,238.0,240.4]`、亮像素占比 0.994（浅色磨砂）；v1.9.49 均值 `[60.8,61.4,63.5]`、中心 `(53,53,54)`、亮像素占比 0.04（深灰）。对已显示的 v1.9.49 窗口从外部改 WCA 的 state/gradient 像素均不再变化，证明显示时系统亚克力未挂上。
- 对照实验：把 `Open()` 完全回退到 v1.9.46 的 Show 后定位流程，面板立即恢复浅色磨砂；仅在 Show 后再补一次 `Place/PlaceAt`（保留 Show 前预定位）仍为深灰，确认关键就是 Show 前提前建 HWND。

### 修复：量工作区只读已存在的句柄，不再碰 Qbar 自己的 HWND

- `Core/Windows/ScreenPlacement.cs`
  - `TryGetWorkAreaDipFor(window, target, out workAreaDip)`：不再调用 `TryResolveWork`。直接用外部 `target` 句柄 `MonitorFromWindow(target)` → `GetMonitorInfo` 取工作区，`ScaleOf(monitor, target)` 取目标屏缩放（`GetDpiForMonitor` 优先，不依赖窗口句柄），全程不创建 Qbar 的 HWND。`target == 0` 或解析失败时仍回退 `TryGetWorkAreaDip`（对象仍是同一块屏的自身句柄回退）。
  - `TryGetWorkAreaDip(window, out workArea)`：去掉 `if (hwnd == IntPtr.Zero) hwnd = helper.EnsureHandle();`，句柄尚未建立时直接返回 false，由调用方各自的 `SystemParameters.WorkArea` 兜底（MainWindow 的 Clamp / ApplyPageMinimum、KeysView 均有既有兜底）。
  - `TryResolveWork` 的 `EnsureHandle` 保留给 `Place/PlaceAt/PlaceByFraction/TryGetFraction`（它们需要在 `SetWindowPos/GetWindowRect` 前有 hwnd；Qbar 的调用点都在 Show 之后）。
- `UI/Windows/QbarWindow.xaml.cs`：保持 v1.9.49/v1.9.1 的默认外观实现不变（`TintFill` α=55、`ApplyAccent` state=4、`EnableRounded`、`CompositionTarget.BackgroundColor=Transparent`）；F08 的 Show 前目标屏定位保留 —— 由于不再提前建窗，`Show()` 时 `OnSourceInitialized` 正常挂上系统亚克力，且仍无 Show 后二次瞬移。
- `SelfTest.QbarMaterial.cs` C 组新增 1 条定位时序源码守卫：`TryGetWorkAreaDipFor` / `TryGetWorkAreaDip` 方法体内不得出现 `TryResolveWork(window` 或 `helper.EnsureHandle()`。

### 验证

- Release 构建 0 警告 0 错误；全量自检 10973 通过 / 0 失败 / 0 跳过（含新增定位时序守卫 PASS）。
- 隔离配置 `--noelevate --qbar` 截屏探针：面板区均值 `[238.2,238.2,240.6]`、亮像素占比 0.994、四角 `(245..251)` —— 与同机现场对照的 v1.9.46 基线 `[237.6,238.0,240.4]` / 0.994 一致，恢复为 v1.9.1 那一栏的浅色系统亚克力磨砂。
- 未恢复「液态磨砂」选项与设置页其它改动（按用户要求保持删除）。

## v1.9.49 — Qbar 面板材质只剩「默认」一项且默认值在所有入口一致；默认外观逐行核对 v1.9.1（仍是原生亚克力 accent state=4，未偏离）+ 默认外观路径源码守卫（2026-12-15）

> 来源：用户要求「删除液态磨砂选项、只保留设置里的『默认』并把它设为面板默认外观，默认值在所有入口一致生效」，
> 随后要求核对 Qbar 默认外观（“我要的是一点九点一版本当中的默认”）。

### 面板材质：只保留「默认」，选择逻辑不再引用液态

- 设置页 `QbarSettingsView.xaml/.xaml.cs`：恢复「面板材质」块只留一个 `MaterialDefault` 单选（`GroupName="QbarMaterial"`）；13 个液态成员（`MaterialLiquid`/`LiquidPanel`/`LiquidTunePanel`/四档/10 滑杆/3 读数及处理器）未恢复；`Refresh()` 恒把 `MaterialDefault.IsChecked = true`，`OnMaterialDefaultChecked` 幂等写回 `"default"`。
- `QbarOptions`：`DefaultMaterial = "default"`、`Material` 默认 `DefaultMaterial`、`IsLiquid` 属性删除（不再由旧配置的 "liquid" 决定外观）。
- `SettingsStore`：`Normalize` 与 `SerializeLocked` 都把 `Qbar.Material` 归一/写死为 `DefaultMaterial`；旧配置里的 `"liquid"` 一律回到 `"default"`（15 个 `Liquid*` 兼容字段原样保留读写）。
- `AppHost.EnsureQbar`：改 `new QbarWindow(this)`（非分层，与 v1.9.1 默认材质同一建窗方式）；`QbarWindow.LiquidMaterial` 恒 `false`（不再读设置/分层状态）。
- 自检 `SelfTest.QbarMaterial.cs`：反射组 + 模型/真实加载序列化组 + 源码文本组 36 条守卫。

### Qbar 默认外观核对：与 v1.9.1 的「默认」逐行同构，无偏离、无需回退

- 对比 `v1.9.1`（`eab24f4`）与当前 `QbarWindow.xaml/.xaml.cs`、`AppHost.Windows.cs`、`WindowChrome.cs`、`AppSettings.cs`、`Theme/*.xaml`：
  - 建窗：非分层（`AllowsTransparency=False`，与 v1.9.1 `Material="default"` 的 `new QbarWindow(this, false)` 相同）；
  - `OnSourceInitialized`：`CompositionTarget.BackgroundColor = Colors.Transparent` → `WS_EX_TOOLWINDOW` → `WindowChrome.EnableRounded(this)`（DWM 原生圆角 `DWMWA_WINDOW_CORNER_PREFERENCE=33`）→ `ApplyPanelTint()`；
  - `ApplyPanelTint` 默认分支：`TintFill` = 面板色 alpha 55（`FixedPanelOpacity=0.31`、`FixedBlurStrength=50` 不变），`Panel.Background=Transparent` → `ApplyAccent()`；
  - `ApplyAccent → EnableAccent`：`SetWindowCompositionAttribute(Attribute=19, AccentState=4 ACCENT_ENABLE_ACRYLICBLURBEHIND, AccentFlags=2, GradientColor=0x40|B<<16|G<<8|R)`；`RefreshBackdrop() => ApplyAccent()`；
  - 主题色 `Brush.SurfaceAlt`/`Brush.OverlayBorder`/`Brush.OverlayCard` 资源自 v1.9.1 未改动。
- 本机（Win11 26H1 build 28000.3782，3840×2160 200%）探针实测：accent state=4 产出有色半透明模糊（面板区 mean≈65.8 / std 2.7 / 梯度 1.03），无 accent 时 mean≈6.8，`DWMWA_SYSTEMBACKDROP_TYPE=3(Acrylic)`（含 +`DwmExtendFrameIntoClientArea(-1)`）只给均匀实色 tint（mean≈172.8 / std 0.0）。因此 v1.9.1 默认材质依赖的正是 accent 路径，**保持它、不改用 DWMWA 38**；`ThinAcrylic` 仍未被任何运行期代码接线。
- 当前 Debug 构建实跑 `--qbar`：截屏面板区 mean≈56.6 / std 16.4，与 accent 探针一致（无 accent 会接近 6.8），确认默认路径在运行期真的生效。
- 新增 2 条源码守卫（`SelfTest.QbarMaterial.cs` C 组 ③）：`QbarWindow.xaml.cs` 必须含 `EnableAccent(handle, flag ? 4 : 0, flag ? AccentGradient() : 0u);`、`Attribute = 19`、`CompositionTarget.BackgroundColor = Colors.Transparent`、`WindowChrome.EnableRounded(this)`，且不得出现 `DwmSetWindowAttribute` / `TrySetBackdrop` / `ThinAcrylic`。

## v1.9.48 — 优化审查十项（F01–F10）全部落地：启动只加载一次设置、更新失败可自动回滚、目录监视可取消、Lua 单槽、玻璃层与钩子热路径减负（2026-12-15）

> 来源：对 v1.9.46/v1.9.47 的只读优化审查（架构视角）给出 10 条发现 F01–F10，本轮全部实现并逐条配自检断言。
> 只增不改契约：既有断言零删除（3 条与新语义冲突的旧断言按新语义改写为等价/更强），Release/Debug 均 0 警告 0 错误。

### F01 启动不再把整套加密设置加载两遍

- `App.xaml.cs` 新增 `ResolveStartupSettings(load, decideRelaunch)`：提权判定与正式加载共用**同一次** `SettingsStore.Load()`（原先 `OnStartup` 里两次完整 Load：解密 + 反序列化 + Normalize + 3 个迁移 + 快照目录枚举 + 2 次全文复读 + 明文清理）。
- `SettingsStore`：`Load()` 入口计数探针 `LoadCallCountForTest`；`ShouldPurgePlaintextCopies` 门控（`_purgeScanned` 只扫一次）；`NeedsEncrypt(raw0, …)` 复用函数开头读到的原文，不再复读两遍整文件。
- `SnippetRecovery.SnapshotFile()`：当日快照文件已存在即返回（不再每次枚举目录 + 排序 + 清理 >30 份）。
- 自检 `TestStartupLoadsOnce`（25 条）：启动路径只进一次 Load、快照幂等、明文清理只扫一次、`NeedsEncrypt` 各输入组合。

### F02 + F06 目录监视：可取消的 overlapped 读 + 写队列离开监视线程 + 代次闸

- `QbarIndexWatcher` 读端改用 `FILE_FLAG_OVERLAPPED` + 自建事件：`ReadDirectoryChangesW` 发起后 `WaitForMultipleObjects([ioEvent, stopEvent])`，`Stop()` 只 `_stop.Set()` + `CancelIoEx`，**不再** `Join(500)` 串行阻塞（原最坏 N×500ms 挡在 `lock(Gate)` 里）；`CloseRoot` 是唯一关句柄路径（`CancelIoEx` + `GetOverlappedResult(bWait:true)`）；`Recover()` 只在 `Run()` 的 `finally` 恰好一次 —— 修掉「Stop 后线程走退避分支 `Degrade` 把全局不实时计数永久 +1」。
- 关键细节（QA 第 1 轮修订）：等待返回失败时**先取** `Marshal.GetLastWin32Error()` 再 `CancelPendingRead`，否则错误码被覆盖成 `ERROR_OPERATION_ABORTED` 而丢失真实原因。
- 新增 `Core/Qbar/WatcherWriteQueue.cs`：`Flush()` 改为把批次入队（`MaxPending=64`，单消费者 FIFO，溢出丢最旧并回退整根重扫，异常计数 + `WarnOnce`，空闲线程自退），监视线程不再同步做索引写入与 commit（避免慢提交溢出 64 KB 内核缓冲 → 反复整根重扫）。
- `QbarIndex.StartWatchers` 给 `onBatch` 也捕获 `token/generation`，`OnWatcherBatch(batch, token, generation)` 开头过代次闸（旧轮解析结果不再落进新轮索引）；`QbarIndex.Build.cs` `IsRoundStale` 改 `internal`；测试钩子保留无参重载 + 新 3 参重载。
- 自检：`SelfTest.QbarIndexLifecycle.cs` `DegradeCounts` 4 条 + `TestQbarWatcherStop` 3 条 + `TestQbarWriteQueue` 13 条；`SelfTest.QbarIndex.cs` 代次闸 3 条。

### F03 Lua 脚本单槽：超时死循环不再叠加

- `LuaRunner`：`Interlocked.CompareExchange(ref _running, 1, 0)` 占槽；被拒的新运行直接返回失败 + 明确文案「上一次脚本还没结束（可能卡在死循环里）。请在任务管理器结束本进程后重试，或等它自己结束；本次没有启动新脚本。」；超时 `Abandon()` **不释槽**（纯计算死循环取消令牌打不断，MoonSharp 2.0.0 无指令数上限，本轮不做 `IDebugger` 中断，见本轮设计 §8.1/§14）；`Execute` 最外层 `finally` 正常结束才释槽。
- 测试入口 `RunForTest(code, timeoutMs)` / `ResetForTest` / `RunningForTest` / `RejectedCountForTest`。
- 自检 `TestLuaSingleSlot` 19 条：死循环短超时后第二次被拒、正常脚本释槽、Sleep 可被取消、并发拒绝计数等。

### F04 自动更新：换岗后健康校验 + 失败自动回滚 + 空摘要拒绝

- 换岗 `ApplyAndRestart` 成功后写 `<exe>.update-pending`（`UpdatePending{ OldFileName, FromVersion, ToVersion, AtUnixSeconds, Attempts, StartAttempted }`）；摘要校验硬拒：`DigestAllowsAutoApply(sha256)` 要求规范化后 64 位十六进制，缺摘要/短摘要/非 hex 一律不自动下载（转打开下载页提示）；二次校验失败在 `using` 外删 `.new`。
- 启动最早期（任何界面/解锁之前）`CheckPendingAtStartup()` → 纯决策 `DecidePending(markerExists, currentVersion, toVersion, attempts, startAttempted)` 五档：
  - `None`：无标记；
  - `FirstLaunch`：`current == ToVersion && !startAttempted` —— 新版第一次起来，写回 `StartAttempted=true` 放行（**修掉第 1 轮「首次启动被误判回滚」的阻塞缺陷**）；
  - `Confirm`：`current != ToVersion`（已回滚到旧版）→ 到成功点按提示「上次更新未成功，已回滚到 X」；
  - `Rollback`：`current == ToVersion && startAttempted` → `TryRollbackAndRestart`（新版本已拉起来过一次却没能走到成功点）；
  - `GiveUp`：`attempts >= 1` 仍到回滚点 → 记 Error 不再回环。
- `ConfirmHealthyStart()` 到成功点才删标记并清理 `.old-* / .bad-* / .new`；`CleanupLeftoversIn` 的清理门控改为 `ReadPending(currentExe) != null`（**有效**标记才保护旧版源文件；损坏标记不再永久卡住清理）。
- `TryRollbackAndRestartCore` 可注入 `launch` / `beforeLaunch` / `move`（生产为 `ExternalLaunch.ForTarget` + `--elevated`（不带 `--updated`）+ `SingleInstance.Release` + `File.Move`）；失败分支：旧版缺失→删标记+false；改名失败→保留标记+false；旧版就位失败→移回恢复现场+保留标记+false；拉起失败→不回退文件（换名已完成、标记已写回 `Attempts+=1/StartAttempted=true`）+false。
- 已知边界（`App.xaml.cs` 注释）：带启动密码的机器首次更新停在密码门、或 `--render`/`--macro-e2e` 等早退路径未到成功点退出 → 下次同版启动按设计回滚（「未到成功点即视为失败」的既定取舍，宁可偶发多回滚一次，也不让真起不来的新版占着程序名）；启动最早期即崩无法自愈。
- 自检 `TestUpdatePendingRollback` 75 条（`--only`）：决策表、旧 JSON 兼容、`CheckPendingAtStartupCore` 7 条、`ApplyAndRestartCore` 联动 4 条、`TryRollbackAndRestartCore` 16 条、损坏/有效标记清理 8 条。变异实测：删 `m.Attempts += 1;` → 73/2 红；清理门控改回 `File.Exists` → 74/1 红；删坏标记分支 `TryDeletePending` → 73/2 红。

### F05 平滑滚动回声冷却计数：CAS 只清自己减出的负数

- `SmoothScrollService`：`if (leftNotches < 0) Interlocked.CompareExchange(ref _passNotches, 0, leftNotches);`（原 `Exchange(0)` 可能抹掉注入失败刚写下的冷却 `k`，在 UIPI 拦注入的坏环境里把「滚不动」窗口拉长）；新增纯判据 `CooldownClearAllowed` 与计数探针。
- 自检 `TestEchoCooldownClearRace`（`SelfTest.Scroll.cs`）。

### F07 液态磨砂出图（`src/ipglass`）：去整帧拷贝、缓存屏 DC、帧去重

- `presenter.rs`：`frame_unchanged` 判据；`blit` 改为 `std::mem::swap(&mut last_blit, frame)` 所有权交换（去掉每帧 `extend_from_slice` 整帧拷贝）；`current(&frame)` 唯一读入口 + `current_is_last` 状态；`invalidate_current()`（只置状态，写点共四处）；`screen_dc` 缓存 + `invalidate_screen_dc` + `impl Drop`。
- `lib.rs` 两处读侧改 `presenter.current(&gl.blit)`；`set_rect` 的 `size_changed`（`blit.clear()` 后）与 `set_material` 的 `dpi_changed` 分支 `invalidate_current()`；`duplicator.rs` `present(&mut self.blit)` 且 `readback` 去掉 `staging.clone()`。
- Rust 单测 6 → **12 passed / 0 failed**（新增 6 条：swap 双缓冲不拷贝、相同帧去重、读入口跟随 swap、reset 不碰 GDI 面、渲染码语义、invalidate 后回帧分支）。
- `QbarWindow` GlassLoop 注释里过期的 60fps/16ms 更正为 30fps/33ms（`Sleep(33)` 未变）。

### F08 Qbar 首次打开按目标屏一次定位

- `ScreenPlacement.TryGetWorkAreaDipFor(Window, IntPtr target, out Rect)` + `ComputeDipPosition(...)`：`QbarWindow.Open()` 在 `Show()` 之前按 `GetForegroundWindow()` 所在屏的 DPI 算好 `Left/Top`（拿不到前台窗才回落旧 `PlaceAt/Place`）—— 副屏/混合 DPI 不再先出现在主屏再瞬移。
- `SettleFirstFrame` 合并冗余布局轮次（`Results.UpdateLayout(); UpdateLayout();`）。
- 自检 `TestQbarDipFirstOpen` 14 条 + `CountIlCalls` IL 调用计数接线断言。

### F09 钩子/热键热路径减负

- `KeyboardHook`：鼠标回调的 GC 暂停读数改为 50ms 摊销采样（`ShouldRefreshGcMark` / `ClampGcDelta` / `IsGcAttributed` 纯函数，`ObserveMouseCallbackCost(t0)`；首次 `_gcMarkTick==0` 时增量记 0 只挪基线）；`_mCallbackStartedTick` 改 `Volatile.Write`。
- `HotkeyEngine`：`TriggerMark` 快照数组（`TriggerSnap` record struct）替代每次 `new StringBuilder(32)` 拼串 + LINQ；`IsTrigger` 改 for 循环；`KeyEvents` 同一按键事件只算一次 `isTrigger`。
- 自检 `TestHookHotPath` 26 条（含 `TriggerEvalCountForTest` 证明同事件只评估一次）。

### F10 手势边沿采样去委托分配 + 环序号 int→long

- `GestureService`：缓存 `_edgeSampleAction`（构造时一次 `new Action(OnEdgeSampleTick)`，不再每次采样入队新建闭包）；`_moveWrite/_moveRead` 改 `long` + `Volatile.Read/Write`；`MoveRingCap` 改 `internal const`；探针 `MoveRingOverrun/MoveRingIndex/EdgeSampleActionForTest`。
- 自检 `TestGestureMoveRing` 16–21 条（含分配不增、环绕多圈序号单调）。

### 验收

- `dotnet build -c Debug` / `-c Release`：**各 0 警告 0 错误**。
- `InputPlus.exe --selftest`（全量，Release）：**通过 10944–10945 项，失败 0 项，跳过 0 项**，退出码 0（±1 为既有「读取选区」环境条件分支）。相对 v1.9.47 基线 10746/0/0：真实业务新增 **199** 条断言（第 1/2 轮 175 + 第 3 轮 24），自检源码相对 v1.9.47 纯增 1416 行、删除 0 行。
- `cargo test --offline`（`src/ipglass`）：12 passed / 0 failed / 0 ignored；其余 crate 无改动（`iphook`/`ipidx` 未触碰）。
- 变异抽检 4 项全部变红后还原（见 F04 段；另含 `invalidate_current()` 赋值变异第 2 轮已验证）。
- 剩余非阻塞观察：`CleanupLeftoversIn` 把「有效标记读不出来（IO 异常）」与「无标记/坏标记」同样按 `pending=false` 处理，读异常瞬间会清掉 `.old-*`（概率极低，坏标记被删前同一次启动即清）；如需更稳可让 `ReadPending` 区分「不存在」与「读异常」。

## v1.9.47 — 设置页移除 Qbar「面板材质」整块（默认 / 液态磨砂 + 档位 + 10 条液态滑杆），运行期固定默认材质（2026-12-15）

> 用户要求：删除 qbar 面板里“面板材质”处的液态磨砂值设置项，**保留当前默认值，且该默认值也不在界面中显示**。

### ① 设置页：「面板材质」整块删掉，一个字都不留

`QbarSettingsView.xaml` 原「外观」卡片里的 1246–1349 行整块移除：

- 标题「面板材质」；
- `MaterialDefault`（默认）/ `MaterialLiquid`（液态磨砂）两个单选项；
- 说明句「液态磨砂：抓取面板背后的桌面做实时模糊 + 折射高光…切换后下次唤出生效」；
- `LiquidPanel` 整块：「液态磨砂参数（只在该材质下生效）」、四档 `LiquidPresetThin/Regular/Thick/Custom`、`LiquidPresetNote` 说明、`LiquidTunePanel` 及 10 个滑杆（不透明度 / 模糊 / 磨砂 / 染色 / 折射 / 色散 / 边缘高光 / 自适应 / 投影 / 透镜）、3 个实时读数 `LiquidOpacityValue / LiquidBlurValue / LiquidTintValue`。

删后外观页从「主色调」直接接到「列表显示行数」；连“默认”那个单选项也不再显示 —— 界面上没有任何材质相关字样。

代码后置 `QbarSettingsView.xaml.cs` 删掉 13 个成员（`OnMaterialChanged`、`RefreshLiquidPanel`、`RefreshLiquidTunePanel`、`PushLiquidCustomToSliders`、`LiquidCustomActive`、`IsLiquidSlider`、`_loadingLiquidPreset`、`SelectLiquidPreset`、`CurrentLiquidPresetKey`、`UpdateLiquidPresetNote`、`OnLiquidPresetChanged`、`ApplyLiquidPreset`、`UpdateLiquidLabels`），`Refresh()` 里的材质初始化段与 `OnAppearanceChanged` 里的 10 个液态滑杆 case 一并清除。其余外观控件（列表行数 / 最近打开条数 / 字号 / 显示图标 / 输入法两开关）的「谁动写谁 + `SaveSettings` + `RefreshQbarGlass`」语义**一字未改**。

### ② 默认值保留，运行期恒为默认材质

- `QbarOptions.Material`（默认 `"default"`）以及全部 `LiquidPreset/LiquidCustomBase/Liquid*` 字段**原样保留**，只作配置往返兼容（老配置读进来还能原样写回，不丢数据）。
- `QbarOptions.IsLiquid` 改为**恒 `false`**（保留属性作为单一入口）：`AppHost.EnsureQbar` 的 `new QbarWindow(this, Settings.Qbar.IsLiquid)` 与 `QbarWindow.LiquidMaterial` 自然落入默认分支（WPF 面板 + 系统亚克力），不再启动 D3D11 液态玻璃层。
- **用户可见行为变化**：原先选着「液态磨砂」的用户（旧配置写着 `"liquid"` / 大小写变体）升级后会**静默回落为默认材质** —— 因为界面上已经没有材质切换入口，若让旧值继续生效，就会把用户锁在一个改不掉的材质里。想恢复液态，需在代码里改回 `IsLiquid` 判定并补回设置入口。
- 液态渲染代码（`Core/Glass/*`、`src/ipglass`、`QbarWindow` 液态分支）与既有纯函数/渲染自检**不删不改**；`AppHost.InvalidateQbarWindow()` 注释更新为「目前无调用方，保留为唯一安全作废 Qbar 通道」（原调用方 `OnMaterialChanged` 已删）。

### ③ 新增守卫自检（12 条断言）

`SelfTest.QbarMaterial.cs`（注册到 `SelfTest.cs`，紧邻 `TestLiquidPresets`）：

- **反射组（永远能跑）**：`QbarSettingsView` 上不再有 22 个材质/液态控件字段与 13 个成员；反向钉住 10 个其余外观控件仍在；另以 `ColorSwatches` 反射命中证明反射真能看到 XAML 生成字段（防“字段全无”假绿）。
- **模型组**：新建 `QbarOptions` 的 `Material == "default"`、`IsLiquid == false`；旧配置 `"liquid"`/`"LIQUID"` 同样不激活液态层；15 个兼容字段仍存在；三档液态预设仍在。
- **源码文本组**：从 `AppContext.BaseDirectory` 向上找 `QbarSettingsView.xaml(.cs)`，断言不再含 `面板材质/液态磨砂/MaterialDefault/MaterialLiquid/LiquidPanel/LiquidPreset/LiquidTunePanel` 与 22 个代码标识符；发布版单文件 exe 旁无源码时按设计 `Skip`（开发产物目录下真跑，本次 12 条全 PASS，无 Skip）。
- 变异实测：把 `IsLiquid` 临时改回读 `Material`、XAML 临时加回 `MaterialDefault` 与「液态磨砂」字样，`--only=TestQbarMaterialSettingRemoved` 退出码 1，4 条对应断言按预期变红。

### 验证

- `dotnet build -c Release`：**0 警告 0 错误**（含 `--no-incremental` 等价全量重建）。
- `InputPlus.exe --selftest`：**通过 10747 项，失败 0 项，跳过 0 项**，退出码 0；新增 12 条断言全部 PASS。
- 基线独立复算（`git archive` 出 v1.9.46 快照单独构建运行）：**通过 10735 / 失败 0**（比 v1.9.46 记录少 1 条，是条件断言「支持的通道能读出亮度」当次亮度读回 null 未执行，与本次无关）→ 实际净增 **+12**。
- 本地化 `en-US.json` / `zh-CN.json` 未改：相关键成为悬空未用键（约 16 个），不影响 `SelfTest.I18n`；清理另开一次改动。

## v1.9.46 — 日志不再自己骗人：正常退出不再记成「钩子死了」，`重放缓冲已满（0/24,000）` 也不再说反话（2026-12-14）

> 两件都不改功能，只改**日志说真话**。触发点是一致的：v1.9.45 的 `--export-log` 导出的 8,835 行明文里，
> 最刺眼的两类记录全是**假警报或自相矛盾**。日志里最吓人的那条如果是假的，真出事时就没人看它。

### ① 正常退出程序不再留一条 `[ERROR] 钩子线程退出 … 从此不再收到任何按键`

**现象**：`app.log` 里有 5 条

```
[ERROR] 钩子线程退出（_running=False 代次=1/1）：从此不再收到任何按键
[INFO ] 鼠标钩子线程退出（_running=False 代次=1/1）
```

时间分别是 12-13 21:03:31、12-14 09:21:59 / 12:01:22 / 14:09:27 / 19:20:46 —— **全部对得上部署后重启的那一刻**，
程序是正常退出的，键盘从头到尾没出过问题。

**根因**：`HookBackendBase.PumpMessages` 只有三个退出条件（意愿归零 `Running=false`、代次被新一代换掉、
`GetMessage` 报错返回 ≤0），而 `ManagedThreadBackend.KeyboardThreadBody` 收尾时**不看是哪一个**，无条件写
`CoreLog.Error("钩子线程退出…从此不再收到任何按键")`。于是 `Stop()` / `Uninstall()` 这条最正常的路径，
每次都会在日志里留一条"键盘报废了"。

**改法**：把"这次退出是谁要求的"抽成纯函数 `HookBackendBase.ClassifyHookExit(running, genCurrent)`
→ `HookExitKind.Requested / Superseded / Crashed`，线程体按三档分别记：

| 情形 | 判据 | 级别 | 文案 |
|---|---|---|---|
| `Stop`/`Uninstall` 主动退出 | `Running == false` | INFO | 钩子线程按要求退出（代次 x/y）：这是 Stop/Uninstall 的结果… |
| 新一代已接上、旧线程让位 | `Running && !Gen.IsCurrent(myGen)` | INFO | [钩子] 旧线程（代次 x/y）让位退出：新一代已在跑，键盘不受影响 |
| 真·泵死了 | `Running && Gen.IsCurrent(myGen)` | **ERROR** | 钩子线程意外退出：从此不再收到任何按键，看门狗应重装 |

**验证（真机，不是只钉纯函数）**：`CLP_NATIVE_HOOK=0` + `--hooktest`（强制走托管线程、真装钩子再正常退出），
导出日志得到

```
[INFO] 钩子线程 tid=39144 安装结果=0xA7F187B；钩子桌面=Default（与输入桌面一致）
[INFO] 钩子线程按要求退出（代次=1/1）：这是 Stop/Uninstall 的结果，键盘随后由新一代接管或随程序一起停
```

`从此不再收到任何按键` 在整份导出里 **0 条**。

### ② `重放缓冲已满（0/24,000 条）` 不再出现：一批太大 ≠ 缓冲满了

**现象**：`app.log` 里 191 条 `重放缓冲已满`，其中相当一部分长这样 —— 缓冲明明是**空的**：

```
[WARN] 重放缓冲已满（0/24,000 条），新批次不再留底：39,286 条 add 先挂起，等下一次提交确认是否真的落盘
```

**根因**：`QbarIndex.ReplayBudgetExceeded(retained, incoming)` 有两个完全不同的触发口径 ——
（a）留底攒满了，再来一小批就超；（b）留底是空的，但**这一批自己**就比整个预算大（整棵子树重扫，
实测 39,286 > 24,000）。三处日志共用一句 `重放缓冲已满（{retained}/{Max}）`，于是 (b) 打出来就是
`已满（0/24,000）`：数字自己打自己的脸，读的人只会怀疑是打印错了。

**改法**：新增纯函数 `QbarIndex.ReplayBudgetReason(retained, incoming)`，两种口径分开说：

- `本批 39,286 条本身就超出重放预算 24,000 条（当前留底 0 条）`
- `留底已有 23,999 条，再加本批 2 条会超出预算 24,000 条`

三处调用点（`QbarIndex.Delete.RetainForReplayLocked`、`QbarIndex.Api.RetainPrefixForReplayLocked` 的
`NoteWriteFault` 与 `WarnOnce`）全部改用它，节流键从 `索引重放缓冲已满` 改为 `重放未留底`。
**行为一个字没改**：判据仍是 `incoming > 0 && retained > Max - incoming`，超预算时的处置
（放弃留底 + 记写故障 + add 挂 `_provisionalAdds`）原样不动 —— 这次只让日志把原因说对。

### 自检

新增 11 条断言：`TestHookExitClassification`（6 条：三种情形互不串味、四种组合里只有一格该记 ERROR）、
`TestLogThrottle` 的 ⑧b 段（5 条：两种口径文案必须不同、一批就超不许说"缓冲已满"、攒满要说清两个数字、
边界 `incoming == Max` 仍走攒满口径）。

- 构建 `-c Release -t:Rebuild`：**0 警告 0 错误**
- `--selftest` 全量：**10736 通过 / 0 失败**
- 真机验证：托管模式 `--hooktest` 正常退出记 INFO；导出日志里那句假故障 0 条

### 诚实边界

- 这两条**都不修功能缺陷**：`钩子线程意外退出` 该报的照旧报；重放预算该拒的照旧拒，丢条记账口径不变。
- 日志是加密的（CLP2），复现要看明文得走 `--export-log`；本次没改加密与导出链路。
- 安装位 `D:\software\myself\InputPlus.exe` 已覆盖成 v1.9.45（SHA256 与发布产物逐字节一致），
  但当时**正在运行的那个进程**还是旧镜像（v1.9.31，无法在非管理员 shell 里结束它）——
  界面上的变化要**重启程序**才看得到。

## v1.9.45 — 液态磨砂三档各有整套默认参数；崩溃现场不再是读不出的 `CLP2:` 密文（2026-12-14）

> 两件独立的事：用户报的「薄 / 常规 / 厚选哪档都看下面那排滑杆」，以及崩溃快照被二次加密成一行 `CLP2:` 谁也读不出。

### ① Qbar 液态磨砂：薄 / 常规 / 厚各是一整套默认参数，滑杆只在「自定义」出现

**现象**：选了液态磨砂后，薄 / 常规 / 厚无论选哪个，外观都由档位下面那排滑杆决定 —— 换档几乎看不出变化。

**根因（两层）**：

1. `LiquidPresets` 三档只提供 9 个「参考运行期不覆盖」的字段（亮度 / 颗粒 / 内阴影 / 描边强度 /
   描边宽 / sheen / 投影半径 / 投影偏移 / 对比）；其余 11 项（染色 / 磨砂 / 折射 / 色散 / 边缘高光 /
   投影 / 饱和度 / 模糊 / 不透明度 / 自适应 / 透镜）在 `RequestGlassParams` 里全部直接读
   `QbarOptions.Liquid*` —— 也就是界面那排滑杆。三档真正读进渲染的只有那 9 个细项，肉眼基本分不出来。
2. `ApplyLiquidPreset` 换档只写 6 个滑杆（Tint / Frost / Refraction / Chroma / Rim / Shadow），
   而这 6 个正是三档共用的同一组常量（31 / 100 / 31 / 94 / 40 / 8）⇒ 换档后滑杆数值纹丝不动，
   看起来就是「选档没用」。

**改法**：

- `LiquidPreset` 从 16 项扩成 **20 项完整参数**（10 个滑杆项 + 10 个光学项）。三档默认值取参考
  `kMaterials[Thin / Regular / Thick]`（`glass.cpp:264-267`）的**整行**：

  | 档位 | Opacity | Blur | Frost | Tint | Refraction | Chroma | Rim | Adapt | Shadow | Lens | Saturation | Brightness | Grain | InnerShadow | Border | Sheen | Radius / OffsetY |
  |---|---|---|---|---|---|---|---|---|---|---|---|---|---|---|---|---|---|
  | 薄 | 100 | 1.0 | 28 | 30 | 20 | 3 | 35 | 0 | 13 | 100 | 165 | 5 | 0.012 | 0.12 | 0.18 / 1.4 | 0.45 | 28 / 9 |
  | 常规 | 100 | 1.0 | 0 | 0 | 50 | 19 | 83 | 0 | 100 | 100 | 50 | 5 | 0.010 | 0.14 | 0.20 / 1.4 | 0.40 | 46 / 16 |
  | 厚 | 100 | 1.0 | 58 | 52 | 33 | 6 | 46 | 0 | 30 | 100 | 165 | 4 | 0.008 | 0.16 | 0.22 / 1.4 | 0.50 | 52 / 20 |

  （Opacity / Blur / Adapt / Lens 是参考表里没有的 4 个滑杆项，每档也写全；Chroma 按现值口径 `/32` 换算。）
- 新增 `LiquidPresets.Resolve(q)` 作为**渲染唯一入口**：预设档（thin / regular / thick）只读档位表、
  **完全忽略 `q.Liquid*`**；`custom` 档的 10 个滑杆项读 `q.Liquid*`（夹回滑杆区间），另外 10 个光学项
  跟随 `LiquidCustomBase`（进入自定义时的基准档）。`QbarWindow.RequestGlassParams` 全部改读 `preset.*`。
- 新增 **`custom`（自定义）档**：「自定义」单选。从某预设档点进自定义时 `SeedCustomFrom` 把该档整套参数
  抄进滑杆（画面不跳），并记下基准档；已经在自定义档里就保留用户值。
- 界面：10 个液态滑杆（不透明度 / 模糊 / 磨砂 / 染色 / 折射 / 色散 / 边缘高光 / 自适应 / 投影 / 透镜）
  整块收进 `LiquidTunePanel`，**只在「自定义」档显示**；选预设档时整块隐去。
  `OnAppearanceChanged` 对液态滑杆加了 `LiquidCustomActive` 闸：预设档下任何残留事件都不许写回。
- 档位说明文字重写：每档写明关键默认值（薄：染色 30% / 磨砂 28% / 折射 20% / 投影 13%…）。
- `QbarOptions` 新增 `LiquidCustomBase`（老配置缺键时默认 `"regular"`）。

**⚠ 诚实边界 / 观感变化**：

- 选着预设档（含出厂默认「常规」）时外观**会变**：以前生效的是「参考运行期 7 项 + 常规档 9 项 + 滑杆值」，
  现在「常规」= `kMaterials[Regular]` 整行（不染色、0 霜面、折射 50%、边缘光 83%、投影 100%）。
  老配置里滑杆存的值不会被迁移进自定义档；想继续用旧那套观感：点「自定义」（出厂滑杆初值就是
  参考运行期那套 31 / 100 / 31 / 94 / 40 / 8…）。
- 深色主题染色下限 0.76、浅色 0.30 的对比度保护不变（`ResolveGlassLook` 没动），所以薄 / 常规的染色
  在深色下都落 0.76 —— 三档差异主要来自磨砂 / 折射 / 色散 / 边缘光 / 投影 / 饱和度。
- 自检不构造窗口：XAML 的可见性切换与单选联动没有被自动点击；纯逻辑（解析 / 忽略滑杆 / 种子 / 夹取 /
  设置往返 / 老配置兼容）由 `SelfTest.LiquidPreset.cs` 的 18 条断言钉住。

### ② 崩溃现场：以前写进磁盘的是又加密一遍的一行 `CLP2:`，现在可读

- 根因：`CrashGuard.SaveContext` 把加密日志解出明文、截尾后，用 `SecureFile.WriteAllText` 落盘 ——
  那个函数内部**又会加密一次**。真实数据目录里 5 份 `crash-context-*.log` 全是一行 `CLP2:` 密文，
  用户贴过来谁也读不出，程序自己也没有解码入口。
- `SaveContext` 改用明文原子写 `WritePlainAtomic`（`.tmp` → `File.Move`）；新增 `SaveFatal`：
  `AppDomain.UnhandledException` 同步落一份 `crash-fatal-*.txt`（异常完整 `ToString()` / 来源 / 版本 /
  线程 / OS / 工作集 / 已运行时长），同样按 keep 收口。
- 新增 `--crash-report [--all]`（`CrashReportCli`）：默认输出最近一份，`--all` 输出全部
  `crash-*.log` / `crash-fatal-*.txt`，经 `SecureFile.ReadAllText` 兼容解出**旧版加密快照**；
  写 `%TEMP%\clp-crash-report.txt` 并打印。
- 自检 `SelfTest.CrashReport.cs` 8 条：明文落盘 / 只截尾 / keep 收口 / 致命异常内容 / 两类列表按时间倒序 /
  旧密文可解 / 默认只给最近一份。

### 验收

- `dotnet build src/InputPlus/InputPlus.csproj -c Release -t:Rebuild`：0 警告 0 错误。
- `--selftest --only=LiquidPresets`：23 通过 / 0 失败（18 条新增 + 环境 / 剪贴板守卫）；
  全量 `--selftest`：**10725 通过 / 0 失败**。
- 真实数据目录 `--crash-report --all`：5 份快照 1042 行全部导出，旧密文成功解出。

## v1.9.44 — 注入部分落地必须补抬：别让一颗键按着不放（2026-12-15）

> 一个只在"一批事件发到一半被打断"时才出的事故 —— 概率低，后果是一颗键卡住，而且**没有任何兜底**。

### 根因：部分落地 = 抬起丢了

`SendInput` 的返回值是"真的插进输入队列几条"，而且它是**从第 0 条起连续插入**的。所以返回
`sent ∈ 1..len-1` 精确等于"前 sent 条进去了、后面没进去"。旧代码对这一段只做两件事：记一笔
`_landedEvents`，然后 `return sent` —— **不补抬、不熔断**（`sent == 0` 那条走 `NoteZeroLanding`，
恰好跳过这一格）。

而批里 **down 永远排在 up 前面**。全仓恰 5 个跨多条的发送点（已 grep 复核）：

| 位置 | 批的形状 |
|---|---|
| `Tap(int)` `InputSender.cs:1212` | `[down, up]` 键盘单键；音量/方向键/所有 click 类动作都走它 |
| `Click(bool)` `:2230` | `[down, up]` 鼠标整批；`clickLeft`/`clickRight`、`LuaRunner` 都调 |
| `TapAll` 键盘分支 `:1534` | `times` 对 down/up；sent 为奇数时最后一颗只按下 |
| `TextUnicode` `:2133` | 每字 down+up，一批最多 32 字 |
| `CopyChord` `:1598` | 四次单条、裸 `SendInput`（见"诚实边界"） |

所以这一格最常见的现场就是：**按下进去了、抬起没进去** —— 目标程序会一直当那颗键按着。

### 为什么鼠标键没有兜底（所以必须在这里补）

- `InputSafety.ReleaseMouseButtons` / `ReleaseAll` 只在启停、退出、暂停、会话切换、宿主死亡、
  回调连续异常时调（`App.xaml.cs:1597`、`AppHost.Actions.cs:283`、`AppHost.cs:762`、
  `AppHost.HookHost.cs:911`、`AppHost.Sync.cs:233`、`HotkeyEngine.cs:1723`）；修饰键另有
  `leakWatch` 的 3 秒窗口；
- 粘键巡检 `HealIfStuck`（`InputSafety.cs:282-306`）的门是 `SystemIdleMs >= 30s`（`:298`）——
  **整机 30 秒没有任何输入**（键盘、鼠标、滚轮都算）；
- 左键粘住时用户正在拖鼠标，整机输入一直有、idle 永远归零 ⇒ 巡检**永远不触发**，用户只能
  退出或暂停才恢复。

### 改法：只补抬，不补按

`SendCount` 的 `sent != inputs.Length` 分支里，在 `sent == 0` 之后新增 `else`：把前 `sent` 条之后
的所有**抬起事件**逐条补发（`ResendOrphanUps` / `IsReleaseEvent`，`InputSender.cs:592` / `:604`）。

- 缺的是**按下** = 那颗键压根没按下去，没有卡住状态；
- 缺的是**抬起** = 有卡住状态，必须补；
- 补按下还可能把一颗用户没按的键按下去 —— 所以不补。

其余改动：

- 新增 `SendInputForTest` 自检缝（**属性**，不是字段 —— 精简构建不会报 CS0649）与 `SendRaw`
  （一次原始发送，`SendCount` 与补发路径共用，**不经过任何记账**）；
- 发送前 `Marshal.SetLastPInvokeError(0)`：`SendInput` 不重置 last error，此前 `GetLastWin32Error()`
  常常取到上一次的残留，日志里的错误码会指错方向（任务书写的是 `Marshal.SetLastError`，.NET 里
  没有这个 API，实际用的是 `SetLastPInvokeError`）；
- `_landedEvents` **只加 `sent`**，补发的那几条不算 —— 那个数被 `SendMouseTapCounted` 当
  "我这一批落地了没有"用，把补发算进去 = 把"部分落地"粉饰成"成功"；
- 补发只在失败分支里跑：`new[] { inputs[i] }` 的分配只在那里发生，**正常路径一个字节都不多分**
  （`SendCount` 是整机最高频路径）；
- 清掉 v1.9.43 留下的空参：`OnLockedDesktop()` 不再收 `reason`（从来没用到），两个调用点跟着改。

### ⚠ 诚实边界

- **真机没有复现过部分落地。** 它取决于 UIPI 在批次中途切换、安全软件逐条过滤这类时机，自检里
  造不出来；这里用 `SendInputForTest` 缝把"落地几条"固定下来，走的是**同一条代码路径**
  （`SelfTest.InjectPartial.cs`，6 条断言），没有写恒为真的假断言。
- `CopyChord`（`InputSender.cs:1598`）用的是裸 `SendInput`、连返回值都不看 —— **本次未改**。
  它每次只发 1 条，不可能部分落地；但失败时没有记账（已知未改，不为它编断言）。
- 现场确认办法：`%TEMP%` 日志出现
  `[注入] 部分落地 x/y（错误 N）—— 补发 N 条抬起，避免键卡住` 时，看那颗卡住的键
  （尤其是鼠标左键）是否随即恢复正常。

### 验收

- 两配置 `-t:Rebuild`：`0 警告 0 错误`（`SendInputForTest` 是属性，精简构建没有 CS0649）。
- 自检（各自一次性 `INPUTPLUS_DATA`）连跑两遍：`10689 通过 / 0 失败 / 1 跳过`，两遍一致；
  与 v1.9.43（10683）比：断言名字集合 **lost 0 / added 6**（= 新增 `SelfTest.InjectPartial.cs` 的条数）。
- 版本号 bump 到 v1.9.44 后重建 + 重跑：`10689 / 0 / 1`，lost / added 均为 **0**。

## v1.9.43 — 滚轮注不进去不再牵连手势；Caps+Alt+横拨的绑定不再被静默吞掉（2026-12-15）

> 两处"闸门问错了对象"。第一处把高频噪声记到了全局账本上，第二处拿竖向的组合名去问横向的事。

### ① 滚轮注不进去，以前会把整套手势一起关 15 秒 ~ 5 分钟

`InputSender.SendCount` 里任何一次"投入 0 条"都会走 `Block()` —— 那是给**键盘补发**设计的全局熔断
（15s 起、复犯封顶 5 分钟，期间所有手势 fail-open）。滚轮不是这个量级：它是每秒 60+ 次的高频事件
（实测日志里滚轮注入失败 62 条/秒连发），于是三件事一起发生：

- 熔断被滚轮的高频失败反复点亮，键盘手势陪着一起失效；
- 真正的键盘注入故障被埋进滚轮的噪声里，日志上看不出来；
- 熔断期间平滑滚动整段 fail-open，"滚轮没反应"看起来像滚轮坏了。

**但不能简单删掉这条熔断**：滚轮"注不进去还继续吞"就等于"滚了、屏幕上什么都没动"，死得更彻底。
所以改成**降级**，而不是取消：

- `OnLockedDesktop(reason)` 抽出来给 `Block()` 与新的 `BlockWheel()` 共用（锁屏 / 安全桌面期间注不进去
  是正常的，不计入熔断；日志文本与 10 秒限频窗口一字未改）；
- 新增滚轮局部冷却 `_wheelBlockedUntilMs` + `WheelInjectionBlocked`，**固定 30 秒**（不累加、不封顶 ——
  它不是惩罚，只是"这 30 秒别接管"），到期自己落回 false；
- `NoteZeroLanding(reason, blockOnFail)` 一处分叉：键补发失败 → 全局熔断（照旧），滚轮失败 → 滚轮冷却；
- `Wheel()` / `WheelDelta()` 改走 `SendNoBlock(...)`；`SendCount` 加重载，原有调用方语义不变
  （`ActionCatalog.cs:653` / `LuaRunner.cs:386` 两处都不依赖"失败即熔断"）；
- 梯子里新增 `WheelBranch.WheelInjectBlocked`，排在 `SendingMuted` 之后、`EchoCooldown` 之前
  （回声冷却意味着"下一格照样吞"，而"吞了不滚"比"不平滑"严重），计数桶沿用 `Blocked`；判的是
  `delta = 0` 之前那一格就 return Pass，原事件照旧吐回前台。

### ② Caps+Alt+横拨的绑定被平滑滚动静默吞掉

`BindingHeld` 只有一个 `direction` 参数：横向事件拿着自己的符号去问**竖向**组合名
（`caps_lalt_wheelUp/Down`），于是"横向滚轮被别的功能绑着"永远问不出来 —— 这一格被接管，用户按的
绑定失效，而且没有任何日志。改成 `Func<int, bool, bool>`（方向 + 是否横向），
`HotkeyEngine.HasWheelBinding(int direction, bool horizontal = false)` 按轴向拼名。

组合名与符号约定是查出来的，不是猜的：

- `KeyName.cs:11-12`：`VK.WheelLeft = 0x0A`、`VK.WheelRight = 0x0B`；`:145-146` 名字是 `wheelLeft` / `wheelRight`；
- `KeyboardHook.cs:1258`：`int wheelVk = delta > 0 ? VK.WheelRight : VK.WheelLeft;` —— 横向 delta 正数 = 往右；
- `KeyName.BuildComboEx(Alt, "wheelRight")` → `caps_lalt_wheelRight`，与 `caps_lalt_wheelUp` 同一拼法。

所以横向分支写 `direction > 0 ? "caps_lalt_wheelRight" : "caps_lalt_wheelLeft"` 与钩子的符号一致。

### ⚠ 诚实边界

- **没有真机跑过平滑滚动。** 本轮全部是数值 / 静态 / 接线验证：30 秒冷却到期、梯子的分支与顺序、
  组合名拼法都由自检和 grep 得出。`InputDesktop.IsAvailable` 那条锁屏分支**自检覆盖不到**（跑自检
  时不会是锁屏），代码里已注释写明，没有为它编假断言。
- "横拨不再被吞"依赖 `AppHost.cs:172` 的接线：`WheelBindingHeld = (direction, horizontal) =>
  Engine.HasWheelBinding(direction, horizontal)`。实机确认办法：开启平滑滚动 → 给
  `Caps+Alt+横拨` 绑一个动作（例如切标签）→ 横拨应触发绑定；再横拨空白处，平滑应照旧。
- 已知**未改**：Shift+竖向转横向 在 `EvaluateCheap` 里仍按"竖向"问绑定（那时 `FlipHorizontal` 还没算），
  这是原行为，本次不动，也不假装修好了。
- 自检里两条既有断言做了口径调整，两条都**保留原名**：`滚轮梯子：分支枚举覆盖到 HorizontalOff…`
  的算术跟着枚举末尾挪了一位（并显式检查 `HorizontalOff` 仍在枚举里）—— 它第一次跑就红了（17 ≠ 16），
  这正是它存在的意义；另一条只把 `[观测]` 行里的分支数 15 改成 16。

### 验收

- 两配置 `-p:IncludeDiagnostics=true` / `false` 各 `Rebuild`：`0 警告 0 错误`。
- 自检（各自一次性 `INPUTPLUS_DATA`）连跑两遍：`10683 通过 / 0 失败 / 1 跳过`；与 v1.9.42 的 10673 比，
  断言名字集合 **lost 0 / added 10**（正好是新增 `SelfTest.ScrollInject.cs` 的条数），两遍之间 `comm` 双向为空。
- 版本号 bump 到 v1.9.43 后再重建 + 重跑：`10683 / 0 / 1`，lost / added 均为 **0**。

## v1.9.42 — 删掉手势服务里那条永远走不到的"录制"路径（2026-12-15）

> 这一版没有新功能、没有行为变化。删的是一段**代码在说谎**：它摆着一整套录制状态机，
> 看起来随时能用，运行期却一次都进不去。

### 删掉的是什么

`GestureService` 里那套旧的「进入录制 → 把下一笔的轨迹回传给界面」：
`BeginRecord` / `CancelRecord` / `IsRecording` / `_recordDone` / `_recordChordVk` /
`TryRecordChord` / `HandleRecordButton`，以及 `Finish` 里与执行分支配对的整个 `else`（录制分支）。

### 为什么它一定是死的（证据链，可复核）

- `IsRecording` 全仓只有 **3 个写点**：`GestureService.Attach.cs:333`（`BeginRecord` 里置 true）、
  `:345`（`CancelRecord`）、`GestureService.Finish.cs:198`；
- 而 `BeginRecord` / `CancelRecord` **全仓零调用方** —— `grep -rn "BeginRecord\|CancelRecord" --include=*.cs .`
  只命中两个定义和两条注释；
- ⇒ `IsRecording` 运行期**恒为 false** ⇒ `Finish` 里 `if (!execute && !recording) return;` 之后
  只可能是执行分支，那个录制 `else` 不可达；`HandleRecordButton`（唯一入口是
  `if (recording) return HandleRecordButton(...)`）与它唯一的读者 `TryRecordChord` 同理。

界面上真正的「按住画一个」早就不走这条路了：它走 `GestureRecordWindow`（自有钩子，
`GesturesView.xaml.cs:2518`、`:2627` 与 `RenderTools.cs:600` 三处 `new`）。

### 用户能看到什么变化

**没有。** 唯一可观测的差别是自检少了一条断言（见下）——而且那条断言守的正是这段死代码。

- `CornerLeaveVerdict` 去掉恒为 false 的 `recording` 形参；`GestureService.cs` 的边角判定与
  `OnButton` 里那两句 `IsRecording` 闸门一并删除（闸门后面的逻辑本来就只按"恒 false"走）。
- `Finish` 里 `if (execute) { … }` 这层壳拆掉（上面已经 `if (!execute) return;`，走到那里
  execute 恒为 true），仅整体左移一级；`git diff -w` 里这一段只有删行，没有任何语句变化。

### 唯一的断言减少是故意的

自检 `10674 → 10673`（干净环境口径）：少的是
`离开即结算：正在录制新手势 → 不结算` —— `CornerLeaveVerdict` 不再有 `recording` 形参，
这条用例的输入前提已经不存在。按断言名字集合比对：**lost 恰好 1 条（就是它）/ added 0**。

### ⚠ 诚实边界

- `GestureRecordWindow` 那条**真实**录制路径本次**未改动、也未实机验证**；只做了静态确认
  （上面三处 `new`，与 `GestureService` 无调用关系）。
- 现场确认办法：打开设置 → 手势 → 「按住画一个」录一条新手势，名称能正常回填 = 这条路没被牵连。
- 自检的两个"抓点"用例（WheelResize 吸边 / 按住拖拽）在本机有已知的**环境浮动**：抓点被
  一个不可见的外来窗口（`Afx:…` 类）占用时整组跳过或误报，与被测逻辑无关。本轮多次连跑里
  既有 `0 失败` 的干净轮，也有 `2 / 11 / 12 失败` 的受阻轮；按名字集合比对时已把这一族排除。

### 验收

- 正常 Release `-t:Rebuild`：`0 警告 0 错误`；`-p:IncludeDiagnostics=false -t:Rebuild`：`0 警告 0 错误`
  （删字段没有引出 `CS0169` / `CS0414`）。
- 自检：干净轮 `10673 通过 / 0 失败 / 1 跳过`；版本号 bump 到 v1.9.42 后重跑，lost / added 均为 0。

## v1.9.41 — 「建索引于 …」不再每次重启都说成"今天"（2026-12-15）

> 两件小事，都是同一类病：**盘上明明有真值，程序偏要自己编一个**。

### ① 复用旧索引时，「建索引于」取的是"这次打开的时刻"

`QbarIndex.LoadStats` 里一句 `_builtAtTicks = DateTime.Now.Ticks`，而它同时服务于两条路：
**刚建完**（这时"现在"是对的）和**复用上次建好的索引**（`QbarIndex.Build.cs:234` 的
`LoadStats(QbarPhase.Reused)`）。于是上周建好的索引，今天开机后在设置页写着
「建索引于 <今天这次开机时间>」—— 骗的恰好是用户唯一会主动来看的那一栏。

更冤的是盘上就写着真值：`state.json` 的 `StartedAt` / `FinishedAt` **写得进、零读取点**
（`grep` 全仓只有 `Build.cs:268` / `:487-488` 两处写入）。这两个字段当初就是为这件事加的。

修法：

- `IndexState.BuiltAtOrZero()`（纯函数）：`FinishedAt` 优先 → 否则回退 `StartedAt` →
  两者都是 `default` 就是"不知道"。回退那一支在注释里写明"那是上次**开始建**的时刻，
  不是建完"（老版本 state.json 可能没有 `FinishedAt`）。
- **时钟异常防御**：用户改过系统时间 / 换时区之后盘上时刻可能落在未来，那种值摆到界面上
  是纯粹的假话（「建索引于 明天」），一律钳到 `DateTime.Now`。
- `LoadStats` 加可选参数 `DateTime builtAt = default`：传了就用，不传（= 这一轮刚建完）
  才用现在。复用那条路传 `state.BuiltAtOrZero()`（`state` 是 `IndexState?`，走 `?.` + `??`
  不赌可空分析）。
- 另有一处同型的假话：`_builtAtTicks == 0` 时 `BuiltAt` 是 `DateTime.MinValue`，
  界面原样格式化出 **`0001-01-01 00:00:00`**。设置页与 `--index-status` 摘要行都改成
  「未知」/ `Unknown`（真实日期那条分支的措辞逐字不变 —— `SelfTest.QbarReport.cs` 的
  4 处调用钉着它）。

### ② 精简构建的 18 个 CS0649 清零

原因一直很清楚：`InputPlus.csproj:167` 的 `<Compile Remove="SelfTest*.cs" />` 让
`-p:IncludeDiagnostics=false` 那份把自检整份排除，于是那些**只由自检赋值**的 `*ForTest`
注入点字段（`AltDragSink.CursorProbeForTest` / `SelectionElevated.LaunchForTest` /
`OsdBackdrop.CaptureOverrideForTest` …）在这份构建里没有任何赋值点 → CS0649。

修法只有一种，且与字段编译后的默认值完全相同（**零行为变化**）：给它们写显式初值
（引用类型 `= null`，布尔 `= false`）。在第一个改到的文件里写清为什么，其余文件不重复。

结果：`-p:IncludeDiagnostics=false -t:Rebuild` → **18 → 0 警告，0 错误**。
这批噪声的害处不在数量，在于它会淹没真警告 —— 精简构建正是发布前要过的那一档。

### 验收

- 自检 **10674 通过 / 0 失败 / 1 跳过**（= v1.9.40 的 10663 + 11）。跨版本按断言名字集合
  比对：**lost 0 / added 11**，逐条可对（5 条取值顺序 + 时钟钳制 + 3 条摘要行措辞 + 2 条参数穿透）。
- 正常 Release `-t:Rebuild`：`0 警告 0 错误`；精简 `-t:Rebuild`：`0 警告 0 错误`。

### ⚠ 一个方法论上的坑（留给下一轮）

**这套"按断言名字集合比对"的口径有一处已知的环境浮动**：`SelfTest.Input.cs:786-890`
的取词验证在测试窗口抢不到前台焦点时会走
`（环境限制）窗口没抢到前台焦点，跳过取词验证` 这条分支，于是
`测试窗口已在前台` / `能取到选中文本` / `内容正确` 三条**不执行**，总条数 −2。
同一份二进制我连跑两遍就复现了两个方向：

| 跑次 | 通过数 | 取词三条 |
|---|---|---|
| 第 1 遍 | 10672 | 缺（走环境限制分支） |
| 第 2 遍 | 10674 | 在 |

所以**跨版本比对必须看名字差集、不能只看总数**：第一条命令看到 lost 3 / added 1，
第二遍就是 lost 0 / added 11 —— 差异全部落在这三条上，与代码改动无关。
（机器上有一个正常的 InputPlus.exe 实例在跑，抢焦点是必然的偶发。）

### 没验到的

- **真机重启后设置页到底显示什么**：验不到。自检里没有"重启进程再读旧 state.json"的能力，
  钉住的是 `BuiltAtOrZero` / `BuiltAtTicksOr` / `DescribeSummary` 这三层纯逻辑，
  **没有伪造端到端证据**。
- 设置页的实际渲染（需带界面跑 exe，按约束没跑）；`Loc.T("未知")` 的英文只验了键存在。
- `QbarIndex.Heal.cs:298` 与 `QbarIndex.Write.cs:631` 另有两处把 `_builtAtTicks` 写成"现在"：
  前者是自愈成功、后者是普通提交成功，**它们改成"现在"是对的**（那一刻确实刚写进去），
  不在本次范围。

---

## v1.9.40 — 60 秒那道提交时间闸，第一次真的有人来兑现它（2026-12-15）

> 一个真 bug：`CommitIntervalMs` 是"最多攒 60 秒就落盘"，但**没有任何定时器**在 60 秒后
> 回来看一眼。这条的可见症状正是最难查的那一类 —— 状态页全绿，文件却搜不到。

### 根因：时间闸只有人读，没有人来敲门

`ShouldCommit` 是纯谓词：`pending >= CommitBatchDocs` 立刻提交，否则看
`SinceCommit.ElapsedMilliseconds` 有没有到 `CommitIntervalMs`（60 秒）。问题在**它的调用点**：
全仓只有三处（扫描批次 `MaybeCommit`、watcher 增量 upsert、删目录前缀），三处都是

```csharp
if (!ShouldCommit(...)) return;      // ← 判 false 就回家了，没有"稍后再来"
```

于是磁盘上没有后续变更时，`pending = 1` 的那一条要等到**下一次无关的 watcher 事件**
（任何程序往被监视的目录写一个文件都算）才顺带被提交。用户刚新建/改名的文件因此长时间搜不到。

更糟的是空闲那条路：连续 30 分钟无查询 → `Sleep()` → `Stop()` →
`lock (WriteGate) { TantivyApi.Close(); }` —— **`pending` 被静默丢弃**，磁盘上一点痕迹都没有。
而 `QbarIndex.cs:80` 那句注释写着「代价：新文件最晚 1 分钟可搜」—— 它是假话，且**已经假了很久**。

### 修法：每个"判 false 就 return"的地方都武装一次定时器

- 新增 `ArmCommitTimer(bool afterFailure = false)` / `CommitTick()` / 纯函数
  `CommitTimerDelay(pending, elapsedMs, afterFailure)`（`QbarIndex.Write.cs`）。
- 三处 `ShouldCommit` 调用点在"判 false"分支上各加一行 `ArmCommitTimer()`。
- `CommitTick` 到点后走**增量口径** `ShouldCommit(pending, incremental: true)` 再 `Flush(false)`：
  `MinDocsForTimedCommit = 200` 那道条数闸是给扫描路径防"空转提交"的，增量这边**一条也要
  被时间闸兜住**（那条注释早就写着这个理由，只是从来没有人来触发它）。
- 延迟的下限是 **100 ms** 而不是 0：调用方（扫批 / watcher 写批次）可能还持着 `WriteGate`，
  到点那一拍不能在它的临界区里同步提交。上限是一个整周期，失败后按整周期重试 ——
  否则熔断 5 分钟期间会变成 10 次/秒的空转。
- `Stop()` 改成"先尽力落盘再关 writer"：`lock (WriteGate) { if (pending > 0) CommitLocked(); … Close(); }`，
  落完（或放弃）**把 pending 清零** —— 不管这次成没成，`Close()` 之后 writer 里一个待提交文档都没有了。
  不清的话 `PendingCommits` 会带一个幽灵数回到界面（「待提交 N 条」永不消失），下次唤醒还会
  对着"已经不存在的 N 条"白提交一次。
- `ArmCommitTimer` 里有一条便宜的早退：`TantivyApi.CurrentDir.Length == 0` 就不武装。
  **方向只有一个**：变空 ⇒ 一定没有 writer；反过来不成立（writer 线程被 kill 之后
  `CurrentDir` 一直是满的，见 `_writerDead` 与 `WriteFailureStreakForDead` 的注释）。
  所以它只能当早退用，不许被改写成"非空 = writer 活着"的活性判据。

### 状态不再撒谎：把 pending 和剩余等待摆到台面上

新增纯函数 `DescribePendingCommit(pending, elapsedMs)`：

- 0 条 → 空串（不传就一个字符都不加）
- 已过期 → 「待提交 N 条 · 下一拍就落盘」
- 否则 → 「待提交 N 条 · 最多再等 S 秒」（向上取整，不会出现「再等 0 秒」或负数秒）

接到两处：`--index-status` 的摘要行（`DescribeSummary` **只在参数列表末尾追加可选参数**，
默认值保证既有 4 处调用钉死的措辞逐字不变）和设置页状态卡。设置页的 900 ms 轮询原来
"一就绪就停表"，会让这个数字定格 —— 停表条件因此加上 `PendingCommits == 0`。

这一行是中文**数据**（和 `Problem`、`DescribeWriteFault` 的结论同性质），不走 `Loc.T`：
英文界面里它跟在译文后面，读者看到的是"一句英文 + 一段原始现场"。这是既有约定，不是漏译。

### 验收

- 自检 **10663 通过 / 0 失败 / 1 跳过**（= v1.9.39 的 10640 + 23）。
  跨版本按断言名字集合比对：**lost 0 / added 23**，逐条可对
  （9 条"该不该武装、等多久" + 14 条"文案怎么说"）。
- Release 构建 `0 警告 0 错误`；`-p:IncludeDiagnostics=false` 精简构建 `0 错误`
  （18 条既有 CS0649，无新增）。
- 锁顺序只有 `WriteGate → CommitTimerGate`，`CommitTimerGate` 内**不等待** `WriteGate`；
  `CommitTick` 不持任何锁调 `Flush`。`ShouldCommit` 仍是纯谓词，一个副作用都没加。

### 没验到的

**「60 秒后定时器真的自己提交了」没有机器证明。** 自检进程里 `ShouldCommit` 恒 true、
`pending` 不滞留，所以定时器在自检里**永远不武装**——这是设计使然，不是漏测。自检钉住的是
两个纯函数（该不该武装 / 怎么措辞），`CommitTick → Flush → CommitLocked` 的真实到点落盘、
失败后按整周期重试的实际节奏、`Stop()` 里尽力落盘的实际效果，都只做了代码路径推演。

想亲眼确认的话，三条：
1. 新建一个文件（放在被监视的目录里，**不要**放在 Temp/编译输出那种被排除的地方）；
2. 打开 `设置 → 搜索 →「索引与后端」`，状态卡应出现「待提交 1 条 · 最多再等 N 秒」，N 每 900 ms 减一；
3. 60 秒内这一行应该消失，同时那条文件能被搜到；若 60 秒后还在，说明本轮修法没生效。

---

## v1.9.39 — 液态磨砂在 150% / 200% 屏上不再只有该有的 2/3（2026-12-15）

> 一个几何 bug：原生侧**所有长度量都在物理像素空间**算，而托管侧填的是逻辑像素，
> 于是高 DPI 屏上整块玻璃的折射带、斜切、边框、投影统统按 1/1.5、1/2 缩小，
> 只有圆角是跟了 DPI 的 —— 所以看起来不是"整体偏小"，是"圆角和别的对不上"。

### 根因：物理像素与逻辑像素在同一个表达式里混着算

`PS_COMPOSE` 与 Rust 的 `compose()` 是**纯物理像素空间**的：`rect_px` 是面板的物理宽高、
`hs = rect_px * 0.5`、`d` 是 SDF 的物理像素距离、`pxToUv` 把物理像素换成 uv。
这套几何本身没错（SDF 在物理像素里算才锐利）。错的是**喂进去的量**：

* `MaterialDesc` 里的 `radius_px` / `refr_strength` / `refr_band` / `chroma` / `border_width` /
  `shadow_radius` / `shadow_offset_*` / `cursor_size` 语义都是**逻辑像素**
  （"96 DPI 下看着合适"的那一套），原生侧却当物理像素直接用；
* 着色器里还有一批**内置像素常量**（`44` / `6` 参考尺寸、`5` / `24` 斜切带宽上下界、
  `25` / `90` / `16` / `70` 大面板判据、`6` / `5` 磨砂采样步长、`0.011` 液态相位步长），
  它们同样是按 96 DPI 定的。

改造前**只有圆角跟了 DPI**（`RadiusPx = 8.0 * dpi` 写在 `QbarWindow` 里），其余全按物理像素写死。
结果就是 150% 屏上折射带、边框、投影视觉上清瘦约 1/3，200% 屏清一半；
而圆角是"对的"，于是观感是**不同步**而不是整体变小 —— 这也是它一直没被当成 bug 报的原因。

### 修法：换算只留一个 choke point，别逐处补乘

逐处补乘（每个字段各乘一次 dpi）是这类 bug 的经典轮回：漏一个就再来一轮，
而且 `dpi` 到底乘了几次只能靠肉眼看截图。所以这次的口径是：

> **所有"逻辑像素 → 物理像素"的换算收进 Rust 的 `MaterialDesc::apply_to` 这一个点**，
> 着色器内置常量由 `#define DPI mat15.y` 承担，托管侧只负责填 `DpiScale`。

配套三条，都是为了让"乘了几次"这件事**可被机器断言**：

1. `dpi()` 先把 `dpi_scale` 夹到 `0.5..4.0` **再**乘（先乘再夹的话，一个 999 的半径会被夹到
   上限 80，完全另一回事）；
2. `0 / 负数 / ≤ 0.01` 一律当"没填"→ 按 `1.0` 走。这条是给**老托管侧 / 老 dll 混用**留的：
   `MaterialDesc` 是裸 `#[repr(C)]` 的 f32 序列，新字段只能加在**末尾**
   （两边注释里都写着这句），多出来的字段被忽略而不是错位，`dpi_scale` 缺省 0 就自动等于旧行为；
3. 两个新导出当哨兵：`ipglass_material_size()` 返回原生 `size_of::<MaterialDesc>()`，
   `ipglass_dpi_probe(desc, out, n)` 把 `apply_to` 之后的 8 个长度量原样吐回来。
   前者钉"两边字段增删同步"，后者钉"乘了几倍"—— 否则这两件事都只能靠花屏来发现。

**明确只乘长度量**：`bevel` / `grain` / `fresnel_exp` / 各种强度与比例一律不乘。
`grain` 是每物理像素的噪声，乘了只会变粗；`fwidth` 抗锯齿、法线差分步长 `e = 1.5`
（`normalize` 后只取方向）、`maxOff = uv_scale * 0.12`（uv 比例）同理不动 ——
它们本来就与 DPI 无关，动了才是引入新错。

### `SHADOW_PAD` 64 → 80：顺带修掉 Thick 档被切 8px

投影是画在玻璃窗口的**面板外**区域上的，窗口比面板大一圈，这一圈就是 `SHADOW_PAD`。
旧值 64 是按参考实现里**最大那套**留的 —— 但 Thick 档实际是 `shadow_radius = 52 + offset_y = 20 = 72`，
**旧值本来就切掉约 8px**（在 100% 屏上就是这个数，高 DPI 上更糟，因为它还是常量）。
现在改成**基准 80 逻辑像素**，物理值 = `round(80 × dpi)`，走 `Glass::pad_px()`：

* `compose()` 里 `mat5.zw` 与 `uv_origin`；
* `set_rect` 里算窗口尺寸；
* `place_glass_window` 里 `SetWindowPos` 的坐标。

**三处必须是同一个数**，所以只留 `pad_px()` 一个出口。这里还顺手补了一个真缺陷：
`set_rect` 原来在"面板宽高与坐标都没变"时提前返回，而**窗口尺寸随 dpi 变** ——
把 Qbar 拖到另一台不同缩放的显示器时面板没变、边距就永远不更新（画面整体偏移 + 投影被切）。
现在判据带上 `gl.w / gl.h`，`set_material` 发现 dpi 变了也照 `size_changed` 的路子走：
重算窗口、重新摆位、把 `final_tex / staging / blit` 作废（它们的尺寸必须等于窗口尺寸）。

### 着色器那一半：`#define DPI` 加在 10 处

`44 / 6`（`refScale` 先除回逻辑尺寸再比）、`5 / 24`（`bevelW` 上下界）、
`25 / 90` 与 `16 / 70`（`bigf` / `pbf` 的大面板判据）、`6 / 5`（磨砂采样步长 `tpx`）、
`0.011`（液态相位步长，物理像素要**除**回 DPI，因为频率与 DPI 无关）、
`LIQUID` 的位移幅度（乘）、以及三处"1 像素下限"（`max(SHADOW_R, DPI)`、
`max(REFR_BAND, DPI)`、`max(BORDER_W, DPI)`、`max(CURSOR_SIZE², DPI²)`）——
下限写成 `DPI`（= 1 逻辑像素的物理值），不是 1 物理像素。

### 明确**不做**的（留档，免得下轮又想来一遍）

* **每显示器参数矩阵**：`MONITORINFO`（非 EX）拿不到 `szDevice`，为一个观感参数搭一套
  显示器身份表不值得；现在是"每次 `SetMaterial` 都按当前窗口所在显示器重填 dpi"，
  跨屏拖动由 `set_material` 的 dpi 变更分支兜住。
* **高 DPI 额外加成滑杆**：先看归一到 1.0 之后的实际观感再决定要不要给用户一个偏置；
  现在加等于在错误的基数上再叠一层。
* 模糊金字塔层数、`grain`、`fwidth`、法线差分步长、`maxOff` 比例（理由见上）。

### 验收

* 自检 **10640 通过 / 0 失败 / 1 跳过**（= v1.9.38 的 10567 + 73 条 DPI 断言）；
  跨版本按**断言名字集合**比对：`lost 0 / added 73`，逐条可对（8 个长度量 × 8 组场景 + 5 条探针契约）。
  改版本号后再跑一遍：`lost 0 / added 0`（证明版本号改动零行为影响）。
* **1x 逐字节不变**这条是硬断言：`DpiScale = 1` 时 8 个量必须逐个等于填进去的逻辑值 ——
  它一破，所有既有探针与截图基线都会跟着漂。
* `结构体大小与原生侧一致` 是**真跑不是跳过**（本机 `ipglass.dll` 带 `ipglass_material_size` 导出，
  `Marshal.SizeOf<MaterialDesc>() == size_of::<MaterialDesc>()`）。
* 合成着色器用 `fxc /T ps_5_0 /E main /O3` 离线编译**通过**（只有一条既有的 `pow` 警告，
  来自 `pow(saturate(...))`，与本次无关）—— 运行期是 `D3DCompile`，编译错误只会在运行时炸，
  所以这条必须离线先过一遍。
* Release 构建 `0 警告 0 错误`；`-p:IncludeDiagnostics=false` 精简构建 `0 错误`
  （18 条 CS0649 是既有的自检注入点字段，不在本次范围）；`cargo build --release` 15 条既有 warning，无新增。

### 没验到的

**150% / 200% 屏上的实际观感只做了数值与静态审查，没有真机肉眼比对**（这台机器上没法切缩放）。
观感层面能说的只有：所有长度量现在随 dpi 线性，且圆角不再是唯一跟 DPI 的那个。

---

## v1.9.38 — 从 WGestures 2 导入的手势菜单不再是死条目；菜单支持 1..8 列网格（2026-12-15）

> 两件：一件是真 bug（导入器少一个分支，挂菜单的手势整条消失），
> 一件是把 WG2 菜单的 `Columns` 追平（1 = 和以前一模一样的一列）。

### ① `TranslateCommand` 少一个 `Menu` 分支 —— 导入的菜单手势是静默死条目

`WGesturesImporter.cs` 的 `TranslateCommand` 是照 WG2 的 `[SerializationTypeId]` 分支的
switch，`SendKeys` / `RunApp` / `WebSearch` / `CustomKey` 都有，**就是没有 `Menu`**
（WG2：`YingDev.WGApp.Command/MenuCommand.cs:21`）。落到 `default` 返回空动作 →
`Parse` 返回 `null` → 这条手势被计进"跳过"，用户在列表里看不到它，也没人告诉他为什么。

而 `MenuCommand` 恰恰是 WG2 **默认配置里就有的东西**（`full/Resources/gestures.json`
的 `General.Intents[3]`：两个脚本按钮）。所以「从 WGestures 2 导入」对这几条挂菜单的
手势 = 导入成功、手势列表里没有、计数里算跳过。

修法：`case "Menu":` → `ImportMenu`，**把菜单真的建进 `AppSettings.GestureMenus`**，
手势填 `menu:<它的 id>`。不是只填 id：运行期 `ActionCatalog` 是照
`ctx.Settings().GestureMenus` 逐个注册 `menu:<id>` 的（`ActionCatalog.cs:972-983`），
配置里没有这份菜单，那条手势就是个按了没反应的 id。

#### 嵌套的子菜单：只取第一层，丢几项写在备注里

三条理由，从参考实现到本项目依次收紧：

1. **参考实现自己就没有二级**：`MenuCommandWindow.xaml` 只有一个 `<UniformGrid Name="items">`，
   点击即 `menuCommand.Execute(item)`，没有任何下钻 UI —— WG2 里嵌套的 Menu 项在
   它自己的界面上就是点不到的死数据，我们没有可比着搬的语义。
2. 本项目的 `GestureMenuItem.Children` 语义是"悬停展开的手写分组"，不是"菜单里再放一个菜单动作"。
   递归展开成 `menu:<新id>` 子项 = 菜单里再弹一个菜单窗，套娃且没有出口。
3. 递归展开会给"多个菜单互相引用"开一条自引用路径（A 的项指向 B、B 的项又指向 A），
   运行期 `RequestGestureMenu` 会一层层往上弹。宁可少导几条并说清楚。

所以：嵌套项计数丢弃，备注写「N 项是 WGestures 的子菜单，没有导入」；
另两种丢法同理各有一句（没有 Command 的项、这里翻不出来的动作、超过 `MaxItems` 的溢出）。

#### 重复导入不会长出孤儿菜单

`ReadIntents` 的签名去重在 `Parse` **之后**才生效（`:158-168`），也就是重复导入同一份配置时
`Parse`（含 `ImportMenu`）会再跑一遍。若无条件 `Add`，第二次导入会多出一份一模一样的菜单，
而手势那边被去重掉 —— 一堆没人引用的孤儿菜单。所以先按**内容指纹**找一遍已有菜单：
`MenuSignature` = 名字 + 列数 + 每项（标题=动作 参数），**故意不含 Id**（含 Id 就永远比不中），
命中就复用它的 Id，备注改成「已复用同内容的手势菜单「X」」。

新手势 Id 撞车就换一个（`NewMenuId`），**绝不覆盖已有菜单** —— 覆盖等于悄悄改掉别人绑好的手势。
一项都翻不出来的菜单整条不导（不留空壳，计进跳过数）。
子命令走的是**同一个** `TranslateCommand` 翻译表：WG2 的菜单项可以挂任意 ICommand
（`MenuCommandItem.cs:9-11`），另写一套解析只会让两边慢慢跑偏。
`SendKeys` 从 5.13 起并入 `customKey`，`^p` 落成 `Action="customKey"` + `CustomKeySpec{Key:"ctrl+p"}`。

### ② 菜单列数 `Columns`（1..8）：1 = 和以前一模一样的一列

WG2 的菜单能设列数（`MenuCommand.cs:50` 的 `Math.Clamp(columns, 1, 8)`，界面是
`MenuCommandWindow.xaml.cs:138` 的 `items.Columns = Math.Min(val, list.Count)`）。
这边菜单管理器新增「列数」输入框，`GestureMenuDef.Columns` 默认 1。

**硬约束：`Columns == 1` 时界面一个像素都不变。** 判据抽成纯函数
`GestureMenuDef.UseGridLayout(columns) => ClampColumns(columns) > 1`，
`GestureMenuWindow` 里那一行 `if` 不成立就整个不执行，`ItemsPanel` 一个字节不动
（自检有用结构断言盯着它。注意 `ItemsPanel` 默认**不是** null —— 主题样式通过 Setter
给了面板，所以"没换排布"的判据只能是"不是我们搭的 UniformGrid"）。

真排的时候**只换 `ItemsPanel`，不换控件**：容器还是 `ListBoxItem`，悬停 / 按下 / 选中、
方向键上下、1..9 快选、二级展开全都照旧，差别只有"一行摆几个"。
`UniformGrid` 是行优先（左→右再下一行），恰好等于 1..9 的编号顺序；
列优先的话按 5 会跳到别处。`Rows` 保持 0 让 UniformGrid 自算，
`ColumnsFor` 再按 `Math.Min(列数, 条目数)` 收一次（3 列 5 项 = 3+2，不会空出一排）。

钳位做两处：输入框的 `ParseColumns`（非法输入直接忽略、越界夹到边，**不回写输入框** ——
用户正打"12"时改成"8"会吃掉光标），以及读盘处 `SettingsStore.Normalize` 的
`s.GestureMenus ??= new(); foreach Normalize()`。老配置里没有 `Columns`，
反序列化后是 0，而 0 既不是 1 也不是"自动"；手改过的配置、跨版本回退再回来，都不经过输入框。

### ③ 没验到的（写在这里，别当没有）

1. 网格的**像素观感**：自检只能断言 `UniformGrid` 的列数/项序，行高与宽度边距要人眼看。
2. **1..9 真按键**在网格排布下的落点：自检按条目表验证了"第 4 项仍在第 4 位"，
   但真按键盘的路径没跑。
3. 编辑器 `ColumnsBox` 的 `TextChanged` 连线。
4. "不回写输入框"的观感。
5. 导入时新菜单 Id 与已有菜单冲突的换 Id 路径。
6. 自检里会创建真的 WPF 菜单窗（`Show()`，与既有 `SelfTest.MiddleMenu` 同做法）。

### 验证

- `dotnet build -c Release`：0 警告 0 错误
- `dotnet build -c Release -p:IncludeDiagnostics=false`：0 错误（既有 18 个 CS0649 警告）
- 全量 `--selftest`：**10567 通过 / 0 失败 / 1 按设计跳过**
- 与 v1.9.37 名字集合比对：**lost 0 / added 65**
  （WG 菜单导入 25 / 菜单列数 24 / 菜单网格 12 / 菜单布局 4）

## v1.9.37 — 手势录制时实时告诉你「这一笔会认成谁」（2026-12-15）

> 以前录一笔手势，只有在画完、关窗、回填之后才知道它会不会和已有的撞。
> 现在一边画，录制窗左下角就写着结论。

### ① 为什么不是「把已有预判结果画出来」

我一开始以为这是个显示层的活。查下来不是：**录制时全局预判根本没在跑**。

录制是模态窗 `GestureRecordWindow`，且期间 `_host.Gestures.Suspended = true`
（`GesturesView.xaml.cs:2522`）；`Suspended` 的 setter 直接 `ResetActive()`
（`GestureService.cs:471-491`），而 `ResetActive` 里有 `_poll?.Stop()`
（`GestureService.Sample.cs:150`）—— 8ms 采样定时器停了，`OnPoll` 不再 tick，
`QueuePreview` 一次都不会被调到。

顺带确认了一件更要紧的事：全局预判那条路上的 `ApplyImmediate`
（`GestureService.Preview.cs:265-297`）**没有 `IsRecording` 闸**。也就是说，
谁要是图省事把 `Suspended` 去掉"复用"预判，录制过程中就会**原样执行动作**。
所以这一版在录制窗里自己算，`Preview.cs` / `GestureOverlayHost` / `ApplyImmediate`
一行没动。

### ② 界面上一句「像 92%」是假信息，所以没有百分比

仓库里有两套不同口径的距离：引擎的 `Score = 距离 / 阈值`（`GestureEngine.cs:592`，
1.0 才刚好卡在阈值上），和老的 `GestureMath.Distance`（`GestureMath.cs:112`，0~1，
界面上按 `(1-score)*100`% 显示）。

把 `d/T = 0.92` 显示成「最像 92%」，听起来很像，实际含义是**刚好还差一点才认得出**。
用户看到 92% 却在画完之后没反应 —— 那正是这个项目一路在清的那类"代码在说谎"。
所以界面上一个百分号都没有，改成三档说人话：

- `会认成「X」`
- `「A」和「B」太像，认不出来`
- `还不太像「X」` / `没有相似的手势`

### ③ 判据与结算同源，不另发明一套

预览的结论**只认 `GestureEngine.Match`**（`GestureEngine.cs:540`，`immediate:false`），
排名只用来解释"为什么没中"。`Match` 那条"两条太像时**故意返回 null**"的歧义逻辑
（`:597`，容差 `WgTieMargin`）也如实反映 —— 歧义时**绝不挑一条说"会认成 A"**。

实现时发现不需要给 `GestureEngine` 加诊断出口：`Match` 里"存在过阈值的候选却返回 null"
的唯一路径就是那条 tie 分支，所以「null + 排名第一过阈值 + 次佳存在」⟺ 歧义，信息已经够。

### ④ 一处为了不说假话而多做的：通配兜底

结算那边在四轮形状比完之后还有一步 —— 桶里有通配手势就直接算命中
（`Query.cs:198-211`）。原设计只说"形状不中 → 没有相似的手势"，那样在存在通配时
**是错的**：用户明明能触发，预览却说没有。所以加了 `Wildcard` 结论，
文案 `会认成「X」（通配：任何形状都算）`，判定顺序严格照抄结算：
形状命中 → 歧义 → 通配 → 近/远。

### ⑤ 性能：每条候选只算一次距离，不是 N×整条管线

`GestureEngine.Distance(g, points, ...)`（`:498-507`）**每次调用都会重建一遍 DrawnPath**
（Decimate + NoiseScale 排序 + Dejitter RDP + `StrokeCanonicalizer.Canonicalize` 里还有
RDP + 切段 + 两次 `GesturePattern.FromPoints` + Hausdorff 双向偏差 + Normalize + Build
+ 18° 合并）。对着 N 条候选循环调它是 O(N × 整条管线)，这正是
`Preview.cs:39-40` 那行 banner 里"几十条各跑 2~4 遍、单次几十毫秒"的来源。

`GestureRanking.TopN` 的**入参就是已经建好的 `WgPath`**，从签名上杜绝重复构建：
drawn path 建一次，每条候选只做一次 `DistanceTo`（模板走既有缓存）。
节流照全局预判的口径（≥3 个新点 且 ≥20ms，常量 `PreviewIntervalMs`），
每拍成本固定 2 条管线，与候选条数无关。

### ⑥ 三条已知局限（写在这里，别当成没有）

1. **作用域错配**：候选只取全局手势（`AppPath` 为空）。用户正在某个程序的作用域里录，
   而那个程序有一条形状更贴近的手势时，预览可能说"没有相似的手势"而结算其实会命中它。
   要修得把 `_scope` 一起注入并把"应用专属 → 全局"的分层搬进预览 ——
   搬一半比不搬更会撒谎，所以这一版没搬。
2. **多步手势不进预览**：多步是另一套触发（按步数配，`Match.cs:354`）。
   每条多步手势身上的单笔 `Path` 若还在，结算会把它当单笔命中，而预览不会。
3. **界面没有肉眼验收**：用户机器上跑着实例，这一轮只做了结构性保证
   （控件存在、初始隐藏、不吃鼠标、字号与右上角角标同一档），没有截图。
   想看真图需要有人跑一次 `--render`。

### ⑦ 顺手纠正一条我自己定错的纪律

上一批拆分时我给的纪律是"新文件不许叫 `SelfTest.*.cs`"——**记反了**。
`InputPlus.csproj:167` 的 `<Compile Remove="SelfTest*.cs" />` 是**通配整份排除**，
注释（`:162-165`）写得很清楚：只排除 `SelfTest.cs` 的话，剩下那些分部文件全都找不到
`T(...)` / `Configure` / `Run`，`IncludeDiagnostics=false` 那份构建会直接编译不过。

所以新增的自检分部**必须**叫 `SelfTest.xxx.cs`。这一版实跑验证过：
`dotnet build -c Release -p:IncludeDiagnostics=false` → **0 错误**。
顺带把注释里"59 个 partial 文件"这个已经漂移的数字改成真实情况（**82 个**，
且写清"只会更多"），并把"新自检文件必须叫这个名字"这条原先只在我脑子里、
没写进代码的约束补进注释 —— 否则下一个人换个名字，正常构建一切正常，
错误只会在打精简包那天出现。

### ⑧ 新发现、本版不修

`IncludeDiagnostics=false` 那份精简构建虽然 0 错误，但有 **18 个 CS0649 警告**
（`AltDragSink.CursorProbeForTest` / `SelectionElevated.LaunchForTest` 这类自检注入点，
排除自检后就没有赋值方了）。这是既有问题、不是本版引入，记在这里当待办。

### 验证

- `dotnet build -c Release`：0 警告 0 错误
- `dotnet build -c Release -p:IncludeDiagnostics=false`：0 错误（18 个既有警告，见第 ⑧ 条）
- 全量 `--selftest`：**10502 通过 / 0 失败 / 1 按设计跳过**
- 与 v1.9.36 名字集合比对：**lost 0 / added 72**，72 条全部是本次新增
  （排名 15 / 同源 13 / 歧义 9 / 候选过滤 9 / 通配 5 / 节流 15 / 界面结构 6）

## v1.9.36 — 清掉四处「代码在说谎」，其中一个是真的会报错原因给用户（2026-12-15）

> 四件事都是拆分那两批里按纪律「只搬运、不修改」原样留下来的既有缺陷。
> 它们的共同性质是**注释/文档描述的事情和代码实际做的事不一致** ——
> 不是崩溃，但会直接误导下一个改这块的人，而且其中一条真会让用户看到错的失败原因。

### ① `_deleteError` 漏了 `volatile`（这一条是真 bug）

`QbarIndex.cs:258`。同一个文件里 `_statusDetail` / `_status` / `_problem` / `_recoveryNote`
和 `QbarIndex.Stamps.cs:42` 的 `_stampStatus` 全是 `volatile`，只有它漏了。

它是「最后一次删除失败的原话」：写方在删除线程（`QbarIndex.Delete.cs` 8 处），
读方在界面线程拼错误消息（`QbarIndex.Api.cs` 5 处）。缺 `volatile` 意味着界面线程
可能读到**上一次**删除留下的旧原话 —— 用户看到的失败原因和这次真正失败的事对不上，
而且这种错位**只在偶发时序下出现**，事后看日志也复现不了。

### ② 一行孤立的 `<summary>` 叠在别人的文档上

`GestureService.Sample.cs:42`。它是 `ResetActive` 的旧文档残留，位置正好在
`MaybeDismissShell` 的 doc 上面，等于给 `MaybeDismissShell` 挂了两份互相矛盾的说明。
删掉该行，并把「抬起丢了 / 选项被关掉 / 进入录制模式」这三种触发场景并进
`ResetActive` 自己的 summary（它本来就有完整 doc，就是缺这三句）。

### ③ 一整段讲「笔画平滑」的注释，下面没有代码

`GestureService.Finish.cs:84-89`。注释详细描述了要做滑动平均、还说明了"放在 extent 之后
是故意的"，然后**两个空行**，代码块是空的 —— 平滑在 `GestureEngine.cs:263-327` 明写着
是故意删掉的。这段注释是遗迹，但写成了"正在生效"的语气。

改成诚实的遗址说明：这里曾经是什么、为什么删（WG2 的识别输入就是原始点直接过 18°
合并，InputPlus 以前多做的 Resample + Smooth 会让"你画什么"和"模板是什么"不同源）、
以及**将来真要加应该加在 `GestureEngine.StrokeOf` 里而不是这里**（模板和手绘必须过
同一个函数，只平滑手绘那一侧会变成"干净直线 vs 抖动模板"，距离反而更大）。

没有删掉了事：删掉之后下一个人会以为是漏写，然后又补一遍。

### ④ `StartPoll` 挂着一个从未使用的参数

`GestureService.Sample.cs:228` 的 `StartPoll(GestureOptions opts)`，`opts` 一次都没用过，
8ms 是硬编码常量（`GestureOptions` 里也确实没有任何采样间隔字段 —— 不是漏接线）。
删掉参数，两个调用点同步；两个调用点的 `opts` / `o` 变量本来还被
`host.Begin(...)` 用着，所以没有连带产生未使用变量。

### 验证

- `dotnet build -c Release`：0 警告 0 错误
- 全量 `--selftest`：**10430 通过 / 0 失败 / 1 按设计跳过**
- 与 v1.9.35 断言名字集合比对：**lost 0 / added 0** —— 四处都是注释与签名清理，
  外加一个字段修饰符，没有一条断言被碰到（这也是这四处「不该改行为」的反证）

## v1.9.35 — 按住拖拽补齐最后一个缺口：拖动半透明（MoveTrans）+ 盘上账本 + 崩溃救援（2026-12-15）

> `docs/holddrag-gaps-spec.md` 三个缺口到这一版全部落地（`SnapGap` / `WheelResize` 在 v1.9.34）。
> 这一个是**唯一会永久改变别的窗口属性的功能**，所以排最后、做最慢：
> 先有账本和救援路径，再接线。`docs/holddrag-gaps-spec.md` 里那份施工清单已就地销账。

### ① 语义边界：0 和 255 都是「关」

上游 `UCHAR MoveTrans`（`hooks.c:214`）出厂 **255**（`:322`），而 `:636` 是
`if (conf.MoveTrans == 0 || conf.MoveTrans == 255) return;` ——
**有效区间只有 1..254**，1 几乎全透明、254 几乎看不出来。
所以「没配过」必须等于「没有这个功能」：出厂配置是**零行为变化**，老用户升级后
不会看到任何窗口突然变淡。配置层只按 `UCHAR` 物理边界钳 0..255，
「255 = 关闭」这个语义**不在配置层改写成有效值**，交给 `DragOpacity.Decide` 判 ——
在配置层"顺手改成有效值"就会让出厂值失去它唯一的含义。

另一个跟上游一致、但容易被当 bug 改掉的点：**按下就生效，不等 `DragThreshold`**。
上游在 `init_movement_and_actions()` 里 ActionMove/ActionResize 返回后无条件设一次
（`:5176`），和"光标要不要先挪出死区才开始写窗口"是两件独立的事。
用户按下的那一刻看到窗口变淡，是他确认"抓住了这个窗口"的全部反馈。
只对移动 / 缩放生效，最小化 / 居中 / 置顶 / 关闭不变透明（上游也只在 `MOUVEMENT` 那一支调）。

### ② 上游有两处 bug，**不能照抄** —— 照抄就是把用户别的窗口永久搞坏

**① 不许摘别人的 `WS_EX_LAYERED` 位。**
`GetLayeredWindowAttributes` 对 `UpdateLayeredWindow` 类窗口（WPF `AllowsTransparency`、
我们自己的 `OsdWindow`）是**失败**的。上游失败时把 `oldtrans` 留成 0，还原时走
`if (!oldtrans || oldtrans == 255)` 把窗口当初"本来不透明"，于是把 `WS_EX_LAYERED`
**摘掉** —— 一个画好的分层窗口被打成普通窗口（`hooks.c:638-642`）。
这里对应判据 3：`probeOk == false → Apply = false`。**宁可不做，不能做坏。**

**② 不许丢原始 alpha。**
`:3343` 的 `SetWindowTrans((HWND)-1)` 只做 `oldhwnd=NULL; oldtrans=0;`、**不还原**。
于是"拖动中滚一下滚轮"就把拖动前那一档原始 alpha 永久丢弃，松手时因为 `oldhwnd==NULL`
什么都不做，窗口停在滚轮最后调到的那一档。对应两件事：原始 alpha 有内存和磁盘两份；
`Restore` **幂等**（`Applied == false` 立刻返回），随时可调、可重复调，含 `Dispose`。
本轮明确**不做** `AC_TRANSPARENCY`（拖动中滚轮调透明度）：它和 `winTransparent`
抢同一个 alpha，语义没法对用户解释。

**落地时撞出的第三种形态（设计时没想到，自检逼出来的）**：只打过 `WS_EX_LAYERED`、
一次属性都没设过的窗口，`GetLayeredWindowAttributes` **会成功**，回填 `flags=0, alpha=0`。
按 255 记账则还原时摘位 —— 那正是 bug ① 换了个入口进来。
所以判据是 7 条不是 6 条：`layered && probeOk && (flags & LWA_ALPHA) == 0 → Apply = false`。
**上游的 bug 是一类，不是一处**：每一个"不知道原值却必须去摘位"的入口都会复现。

顺带挡住第四种：用 `LWA_COLORKEY` 抠背景的窗口一律不动 —— 再给它 `LWA_ALPHA`
会顺手把颜色键撤掉，用户看到的是「毛边突然回来了」。

### ③ 盘上账本：`{数据目录}\drag-opacity.ledger`

上游只有内存里的 `static BYTE oldtrans` + `static HWND oldhwnd`（`hooks.c:634`），
进程一崩（或用户 `taskkill /f`）"这个窗口被我们改过、原来是多少"就彻底没了，
那个窗口会一直半透明直到它自己关掉 —— 这正是 v1.9.27 那次事故的形态。

行格式 `0x{hwnd:X}:{pid}:{layered:0|1}:{alphaBefore}`。**pid 不是装饰**：
一次崩溃之后 HWND 会被系统复用，没有这条校验就可能把无关窗口的 `WS_EX_LAYERED` 摘掉。
既然它是**救援路径**，它自己绝不能抛：坏行、读不到、死窗口一律跳过并 Warn。

三条硬约定：
1. `Apply` **先写盘再改窗口**；写盘失败照样改窗口（磁盘问题不该让功能静默失效），但留一条 Warn。
2. `Restore` 成功后**只删自己那一行**（`DeleteRow`）。**不许删整份** ——
   账本里可能还躺着"另一次拖动还原失败"的行（那种情况只 Warn、不删文件），
   那笔账对应的窗口此刻还是半透明的；一次成功就删整份，等于把还没救成的线索交给这次成功销毁。
   整份 `Delete` 只属于 `RestoreAll`：它读完整份、逐行处理完，那才是整份账的使命结束。
3. 账本用 `InputPlus.Core.AppPaths.DataDir`，不是 `Modules.HoldDrag` 里那个旧版
   `AppPaths` —— 前者认 `INPUTPLUS_DATA` / `--selftest` 的一次性目录。
   用后者，自检会写进用户真实的 `%APPDATA%\HoldDrag`，而救援报告指的却是另一个目录。

`--reset-opacity` 现在有**两遍**恢复：认四档 alpha 的 `EnumWindows`（一律回 255），
和按盘上账本还原的那遍（原本就半透明的窗口要还回它自己那一档，比如 140）。
所以报告里那行从写死的 `→ 255` 改成打印实际目标 —— 写死的话，对着账本还原出来的
140 会印成 `140 → 255`，是一句假信息。老那趟的输出一个字节都没变。

### ④ 设置界面

`按住拖拽 → 拖动时半透明`，一个数字框，紧挨着「吸附留缝」——
两个都是"拖动时窗口长什么样"的观感项，调的时候能在同一屏看到效果。
按字段原值显示，不做"255 → 空"之类的美化：用户看到的就是配置里的数。

### ⑤ 顺手改掉 6 条「名字里带环境值」的断言

断言名 = 断言在**断言什么**；实测值 / 环境值一律进附注。
这条不是洁癖：跨版本比对只能靠**断言名字集合**，名字里拼了环境值就会在两次运行之间
自己翻转，表现为假的「丢失 1 + 新增 1」—— 本轮就被误导过一次。
改掉的 6 条：系统外观、中键菜单落点、`LVM_HITTEST` 裁决、背光后端名、回读音量、音量目标档。
另外 `亮度通道：不支持` 改成 `亮度通道后端可读`：原名把结论写反了（这条断言在说"能读"）。

### ⑥ 验证

- `dotnet build -c Release`：0 警告 0 错误
- 拆分笔中间态独立验证（干净 worktree，只叠拆分文件）：**10383 通过 / 0 失败**，
  断言名字集合与 `2c53f4d` **逐条相同（lost 0 / added 0）**
- 本版全量 `--selftest`：**10430 通过 / 0 失败 / 1 按设计跳过**
- 名字集合比对：`10383 → 10430 = +47`，逐条核过 ——
  **47 条**新的 `拖动半透明…` 断言 + **6 条**改名（lost 6 / added 6 一一对应），
  无一条无法解释的丢失
- 本轮还修掉一条**自检假失败**（`SelfTest.Input` 的「内容正确」）：见下

### ⑦ 顺手修掉「内容正确」这条断言的假失败

跑验证时它红了一次：`期望 选区测试ABC，实际 评论`。现场是——
前台**始终是我们的测试窗口**（上一次为这类假失败加的 `stillOurs` 闸没拦住），
但取词拿回来的是 `评论`，因为用户在这几十秒里在别处复制了"评论"。

真正的原因在闸门自身：`preClip`（测试前的剪贴板快照）读取失败时会**退化成空串**，
而下游判据是 `preClip.Length > 0 && got == preClip` —— 空串让第一个条件直接短路，
**闸门静默失效，且没有任何人检查它到底读成功没有**。闸门在读取失败时消失，
比没有闸门更危险：它给人一种"这里已经防住了"的错觉。

换成不依赖任何事前快照的判据：取词返回值**只可能来自两个地方** ——
我们那一下 Ctrl+C 写进去的选中文本，或者剪贴板的当前内容（通道之一就是读剪贴板）。
拿到第**三**种东西才是真 bug。于是 `got == 剪贴板当前内容` 就是"第三方干扰"，不是故障。
断言名固定为 `内容正确`（不随环境变，跨版本名字集合比对照旧成立），
实测值和判定理由全进 detail。

## v1.9.34 — 按住拖拽补齐 AltSnap 的两个缺口：吸附留缝（SnapGap）+ 拖动期间滚轮缩放（AC_ZOOM）（2026-12-15）

> 这一版把 `docs/holddrag-gaps-spec.md` 里的两个缺口（`SnapGap` / `WheelResize`）落地。
> 三件事放在一个版本里，因为它们是同一条上游链路上的相邻两环：
> 吸附之后留多少缝（SnapGap）→ 拖动中滚轮缩放（AC_ZOOM）→ 缩放完也要吸边。
> 第三个缺口 `MoveTrans`（拖动时半透明）**故意没做** —— 它是唯一会**永久**改变
> 别的窗口属性的功能，必须先有账本 + `--reset-opacity` 第二遍，排在后面单独做。

### ① 吸附留缝：`SnapGap`

上游 `altsnap.c:24/:81`：出厂 **0**，范围 **-128..127**（`char` 的物理边界）。
正数往里留缝、负数让窗口溢出屏幕边缘。

它和 `SnapThreshold` **是两件完全不同的事**，之前容易被混成一件：
- `SnapThreshold` 是**判定半径**（离多近算吸附）；
- `SnapGap` 是**结果偏移**（吸上之后停在离边多远）。

所以它**不参与「吸不吸」的判断**，只参与「吸到哪儿」。副作用要写清：`SnapGap != 0`
时 `IsAnySnapped` 的容差必须跟着放大，否则"吸住了"会判成"没吸住" ——
现在的容差是 `2 + |SnapGap|`（`SnapGap.TouchTolerance`）。
另外一个已知边界：**它不作用于 Aero 半屏**（那是另一条代码路径）。

### ② 拖动期间滚轮缩放：`AC_ZOOM`

上游 `hooks.c:3649-3732`。每滚一格，把**那条轴翻到对面** —— 于是"一左一右交替长"：
这次长大右边、下次长大左边。分母 `div = Shift ? ZoomFracShift(64) : ZoomFrac(16)`；
下限 `T = Shift ? 1 : SnapThreshold/2 + 1`（出厂 20 → 11），也就是说
**Shift = 细调 1px，不按 Shift = 每格至少 11px**。

落在 `Modules/HoldDrag/Core/WheelResize.cs`，三个纯函数 `DeltaOf` / `Step` / `Apply`，
全部可在自检里直接断言。接线在 `AltDragSink` 的 `WM_MOUSEWHEEL` 分支 → `OnWheel`，
几何基于 `alt.Track`、写回走统一的 `WriteWindow`（不另开写路径 ——
两条写路径迟早有一条漏掉 Track 回写，表现是"滚两下才动一下"）。

### ③ 缩放这一条路上还有两步，这一版补上

- **最大化窗口先还原成「监视器工作区大小」再缩放**（`hooks.c:3653-3657`）。
  关键细节：还原是**就地改矩形、本格缩放继续执行，不 return**。
  复用起手那条 `AltDragCore.SetupResize`（它已经做了 `SW_RESTORE` + `SetWindowPlacement`
  + `Rebase` 重定边），不新写还原逻辑。
- **缩完要吸边**（`hooks.c:3712-3719`）。两个容易抄错的点：
  ① 阈值**不是** `SnapThreshold` 本身，而是「这一格单边增量 − 1，封顶 `SnapThreshold`」
  （`SnapThresholdFor`）—— 非 Shift 时实际≈`SnapThreshold/2`，这样吸住之后下一格还滚得出去；
  Shift 细调 step=1 → 阈值 0 → 事实上不吸，这正是"细调时不该被吸附打扰"的来源。
  ② 吸附档位在这一条路上**强制取 `cfg.AutoSnap`**，不取拖动中的 `_snap` ——
  空格临时关吸附对滚轮缩放不生效，这是上游行为，不是漏了。
  吸附同时改位置与尺寸、且**只吸正在动的那条边**；`SnapGap.Expand`/`Shrink` 包住
  `SnapEngine.Resize` 就是上游 `:1268-1281` 那份 DWM 不可见边框补偿。

### ④ 与上游的已知差异（不是漏做，都写在代码注释里）

- 上游 `ResizeSnap` 一次收 `(thresholdX, thresholdY)` 两个阈值；我们 `SnapEngine.Resize`
  只有一个 `threshold`，于是**按轴各调一次、另一轴传 `Center`**。
  不能传 `min`（该吸的不吸）、不能传 `max`（吸住之后滚不出来）。
  将来若给 `SnapEngine` 加双阈值重载，这一段要改回一次调用 —— 注释里已写死这句。
- 上游吸附收集器用 `rcWork`，我们 `SnapEngine.Collect` 收**整屏** `Bounds`；
  改它会同时改掉拖动路径的吸附行为，属另一件事，这里不动。
- 上游缩放起点用 `GetWindowRect`（不带 gap），我们 `SetupResize` 用 `GetMonitorInfoAt(pt)`
  + `rcNormalPosition = rcMonitor`。同样按"不波及拖动路径"保留。
- 上游有 `AeroMaxSpeed` 速度闸（缩放吸附时按拖动速度决定吸不吸），
  我们没有速度来源 —— **不加这个配置项**，加了就是死配置。

### ⑤ 这一版最重要的一条自检教训：环境依赖断言

第一版写的是「最大化窗口滚一格 → 退出最大化 → **再放大一格**」。
在开发机上它红：`→ 0,0 3840x2160 work=0,0 3840x2160`。
原因不是代码错，是**断言的前提在这台机器上不成立** —— 工作区铺满整屏（任务栏隐藏）时，
窗口还原到工作区就已经顶到 `WM_GETMINMAXINFO` 报的 max track，**一个像素都长不出去**。
上游 `hooks.c:3727-3728` 同样是"吸附后 CLAMP 一次"，所以"长不动"才是正确行为。

换成了不依赖 max track 的形态：还原后断言**落在工作区**（`MaxTrack == work` 时绿、
更大时红并把 `min=/max=` 打出来，它同时是个探测器），
再滚一格**缩小**断言 `Width == work.Width − 一格` ——
**后者才是"本格缩放继续执行、没有 return"的真判据**，而且缩小方向永远在 max track 以内。
教训：**判据不要假设环境参数之间有某种大小关系；判据要能自己把那个关系打出来。**

### ⑥ 验证

- `dotnet build -c Release`：0 警告 0 错误
- 全量 `--selftest`：**10384 通过 / 0 失败 / 1 按设计跳过**
- 与上一版基线按「断言名字集合」比对：新增 34 条、丢失 0 条（唯一"丢失"是
  `12 处搜索框…` → `13 处搜索框…` 的改名，属上一版改动）

## v1.9.33 — TD-02 销账（下半）：Qbar「文件搜索」浮窗换统一搜索框，顺手修掉开窗跑两遍全盘搜索（2026-12-15）

> 一版只做一件事：`QbarExpandWindow` 那一行手拼的 `TextBox` 换成全软件统一的
> `SearchField`，并把藏在它下面的一个真实缺陷一起修掉 —— 两件事同源，
> 所以是同一刀。

### ① 外观：换过去高度一个字都没变

`<TextBox Name="QueryBox" MinHeight="40" FontSize="15">` →
`<controls:SearchField x:Name="QueryField" Density="Compact">`。

`Density=Compact` 的定义就是 **40 高 / 15 字号**（`SearchField` 的常量取自
Qbar 这一行本身），与本窗原来手写的逐字相同；不开 `Palette` —— 本窗底色
（`Brush.WindowGradient` + `Card`）与 `Brush.Surface` 同源，页面色就是对的。
**用户看到的净变化**：框里多了放大镜和清空叉。

### ② 行为：开窗不再跑两遍全盘搜索

`QbarWindow` 展开时会把输入框里的词带过去（`Input.Text`）。以前构造里写
`QueryBox.Text = query` → 触发 `TextChanged` → 起 160ms 防抖；紧接着
`Loaded` 又立刻 `RunQuery()`。于是开窗瞬间跑一次全盘搜索（seq=1），
160ms 后再跑一次一模一样的（seq=2），第一次的结果被 `seq == _seq` 丢掉 ——
白烧一次最贵的路径，用户感知是"磁盘响一下 / 首屏结果晚一拍"。

改用 `QueryField.SearchText` 之后，`SearchField` 的程序化赋值走 `_syncing` 卫兵，
**不发** `SearchChanged`，防抖根本不会启动，双查询自动消失。

### ③ 焦点：光标落尾，不被 Activate 抢走

新增 `FocusQueryField()`：`InputBox.Focus()` + `Keyboard.Focus` +
`FocusManager.SetFocusedElement`，末尾 **`CaretIndex = SearchText.Length`**。
**没有**用 `SearchField.FocusInput()` —— 它内部 `SelectAll()`，会把 Qbar 预填的词
在用户下一次按键时整串抹掉。另外用 `Dispatcher.BeginInvoke(..., Input)` 补一次焦：
`QbarWindow.OnExpandClick` 是"先 `Show()` 再 `Activate()`"，`Loaded` 里那一次会被抢走。

### ④ 守卫联动

- `SelfTest.SearchPanel`：`QbarExpandWindow.QueryField` 进 E-1 白名单；
  **E-2 黑名单清空**，并新增"名单必须为空"的断言（下次开豁免必须显式改代码）。
- 新增 `SelfTest.QbarExpand.TestQbarExpandQueryField`（5 条）：搜索行是 `SearchField`、
  手拼的 `QueryBox` 已删、密度 40/15、**种子词不启防抖**（这条在旧代码上必红）、
  窗口层 `PreviewKeyDown` 仍在。
- 自检里直接用 `new QbarExpandWindow(null!, "abc")` 不 Show：构造体不碰 `_host`，
  这本身也是一条接线守卫（谁在构造里读 host，自检立刻炸）。

### ⑤ 文档

`docs/tech-debt.md` TD-02 标 ✅ 并**改掉那句错话**（"套 `Density=Compact` 会压扁这一行"：
Compact 就是 40/15，不会压扁）；`docs/qbar/DESIGN.md` 的「QueryBox + 刷新」改成 `QueryField`。

## v1.9.32 — TD-12 另一半销账：三套钩子拓扑各归各的账（2026-12-14）

> 这一版只做一件事：把 `KeyboardHook`（2157 行）里**三套拓扑共用一套生命周期字段**
> 这个结构性隐患拆掉。拆的过程中自己踩了一个 P0，也在这一版里修掉了。
>
> `KeyboardHook` 2157 → **1612 行**（-855 / +328），新增 6 个文件共 1149 行：
>
> | 文件 | 行数 | 是什么 |
> |---|---|---|
> | `Core/Input/IHookBackend.cs` | 137 | 拓扑契约 + 宿主契约（`IHookBackendHost`，11 个出口） |
> | `Backends/HookBackendInterop.cs` | 116 | 三条拓扑唯一一份消息泵 / Win32 出口 |
> | `Backends/HookRunGeneration.cs` | 55 | 每个 backend 一份代次账本 |
> | `Backends/HookBackendBase.cs` | 166 | 共用层：自己那份 `Hook/Tid/Running/Carrier` + 泵 + 就地重装 |
> | `Backends/NativeBackend.cs` | 470 | 拓扑① 原生 iphook + 鼠标专用线程 |
> | `Backends/ManagedThreadBackend.cs` | 163 | 拓扑② 托管专用线程（必须永远可用） |
> | `Backends/UiThreadBackend.cs` | 76 | 拓扑③ `CLP_HOOK_UI_THREAD` |
>
> 自检：一次性数据目录下 **10292 项通过 / 0 失败 / 1 项按设计跳过**（可重复）。
> 断言集合与 v1.9.31 同目录状态下的 10299 项逐名比对过：丢失 0。

### ① 拆掉的到底是什么

拆分前 `_nativeMode / _running / _threadId / _hook / _thread / _nativePump / _ownsNative /
_pumpGen / _runGen / _uiThreadMode` 十个字段横跨三套拓扑共用。后果不是理论上的：
`Stop()` 的 `Join(3000)` 超时后 `Start()` 照样拉起下一条线程，于是"旧线程还在跑、
新线程已经装好"是真实状态，旧线程收尾时无条件写 `_running = false` 等于**把新一代打死**
—— 新泵循环立刻退出、看门狗从此空转，而句柄非零、界面全绿、一个键都收不到。

拆分后每个 backend 实例**只拥有自己那份**状态，"旧线程删掉新线程状态"这件事在结构上
不再可能。**代次闸（`ShouldClearLifecycle`）没删**：它管的是另一件事（同一条 backend
内新旧两代），两条闸分工写在 `IHookBackend` 的注释里。

公共 API 一个字没变：`Start/Stop/Restart/Ping/SelfProbe/EnsureNativePump` 与全部事件、
属性同签名。`IHookBackendHost` 由 `KeyboardHook` **显式实现**，不把内部出口漏成公共 API。

### ② 拆出来的 P0：泵读错了代次账本（`PumpMessages`）

`HookBackendBase.PumpMessages` 硬读 base 的 `Gen` 判断"我还是不是当前代"。
但 `NativeBackend` 的鼠标钩子线程用的是它**自己的** `_mouseGen` —— 而原生模式从不推进
base 的 `Gen`，`Gen.Current` 恒为 0，于是 `Gen.IsCurrent(1)` 永远是 false：

```
鼠标钩子装上了 → 泵循环第一圈就退出 → 线程收尾把自己刚装的句柄卸掉
```

真机表现是**手势 / 按住拖拽 / 平滑滚动全哑**（原生是默认路径），而 `HookInstalled`
一度还报绿。自检里就一条：「鼠标钩子安装成功」FAIL，且 `--only=Hook` 能最小复现 ——
说明它跟"跑久了"无关，是确定性的。

修法不是把 `_mouseGen` 改成 `Gen`（那会让"鼠标线程另起一代"这件事消失，
`EnsureMouseThread` 补线程时的代次判据跟着失效），而是让 `PumpMessages` 接受账本参数：
判据必须以"这条线程属于哪本账"为准，不能以"哪本账先被测到"为准。

### ③ 顺手补掉的一个竞态：`Settled`

托管拓扑的 `Install()` 原来等 `Hook != IntPtr.Zero` 就返回。但键盘句柄先写、
鼠标钩子后装，中间还夹着一条 `CoreLog.Info`（落盘，可能几毫秒）—— `Start()` 返回时
鼠标钩子**可能还没装**，主实例的手势在开头几十毫秒是死的。

改成等 `Settled`（两个钩子的安装尝试都结束了，成没成都算）：线程体在两条失败日志
之后置位，所以**装失败也不会白等满 1500ms**。三条拓扑都置位，语义一致。

### ④ 还欠着的

- `QbarIndex.cs`（6085 行）/ `GestureService.cs`（5720 行）的拆分 —— 方案调研中。
- HoldDrag 三缺口（`MoveTrans` / `WheelResize` / `SnapGap`）—— 实现规格已落
  `docs/holddrag-gaps-spec.md`，未施工。
- `Stop` 的 `Join` 超时后两条 C# 键盘钩子仍可能短暂共存。拆分消掉的是"旧代打死新代"，
  这个共存窗口靠代次闸 + "只卸自己句柄"兜，和拆分前一样。

## v1.9.31 — TD-01 ~ TD-07 全部销账，另加三处结构收口（2026-12-15）

> 上一轮交付时把七条记成"这轮不动"，用户回了句"怎么还有这些没动呢？赶紧动！"。
> 这一轮七条全部动完，顺手把原清单里第 3、4 条（屏幕几何单一真值、滚轮判定纯函数化）
> 和"vblank 对齐的帧节拍"一起做掉了。
>
> 自检基线 10120 → **10290 项，0 失败**：净增 170 条、丢失 0 条。
>
> | 编号 | 一句话 | 断言 |
> |---|---|---|
> | TD-01 | 删掉 `ActionPickerWindow`（361 行死代码） | — |
> | TD-02 | `SearchField` 密度/配色变体；文件对话框覆盖条换上 | 12 条守卫继续绿 |
> | TD-03 | 按键映射页搜索跟分类下拉联动 | 12 |
> | TD-04 | 宏动作筛词按步骤记忆 | 10 |
> | TD-05 | 「全部分类」出口不再只存在于宏动作面板 | 2 |
> | TD-06 | 宿主窄接口 `IMacrosHost`，两条铁律终于能测 | 12 |
> | TD-07 | `CTRL + C` 真的会失败（空格是段分隔符） | 1 |
> | 新① | 平滑滚动帧节拍对齐 vblank | 45 |
> | 新② | `OnWheel` 15 条放行分支收成三段纯判定 | 50 |
> | 新③ | 屏幕几何单一真值 `MonitorGeometry` | 36 |

### ① 「测不了」是一个可以修的结构缺陷（TD-06）

`MacrosView` 有两条铁律：写配置的第一行必须问 `SelectedStepOrNull()`；
切分类时**绝不**写 `step.ActionId`。这两条一直在注释里写着，也一直"只能靠代码结构保证"。

真正的原因不是"没法测"，而是宿主依赖太宽 —— 它要 `Initialize(AppHost)`，
而 `AppHost` 构造会起钩子、读设置、连 Qbar，自检里造不出来。于是没宿主时
`SelectedStepOrNull()` 恒为 null，所有写配置的处理器都在第一行 return，断言等于测空气。

收窄成 9 个成员的 `IMacrosHost` 之后，自检塞一个内存替身就能构造整页：
选中一个动作步骤 → 切到另一个分类 → 断言 `ActionId` / `ActionArg` 一个字节都没变。
这条链上真正会写坏配置的是 `OnActionStepChanged`（全文件唯一写 `step.ActionId` 的地方）：
`FillActionItems()` 换掉下拉的 Items 会让选中项先变成 null、再被设成新分类的第一条，
两次 `SelectionChanged` 都会撞进那个处理器。挡住它的是 `_suppress` —— 这条断言
测的正是"`_suppress` 到底有没有罩住这一段"。

### ② 高刷屏"反而更不丝滑"的机制是相位，不是帧数（新①）

`SmoothScrollService` 早就按刷新率算帧间隔了（60Hz→16ms，144Hz→7ms），
但起手时 `_nextFrameTick = now + interval` 里的 `now` 是"用户滚了第一格"那一刻，
与显示器垂直同步毫无关系。于是每一帧都落在 vblank 之后的随机相位上：
相位偏早，注入的滚轮到达时这一帧已经画完；相位偏晚，刚画完就被重排。

60Hz 的帧窗 16ms，随机相位能踩上一半，所以这个毛病长期被描述成"不够丝滑"；
144Hz 的帧窗只有 7ms，命中率掉到一半以下，台阶感就出来了。

现在每段动画的**第一个 Tick** 观测一次 `DwmFlush` 相位（不在钩子线程上做，
`DwmFlush` 最坏要等一整帧，把钩子回调拖住 16ms 是不该付的代价），
之后所有帧按它取同余。拿不到合成器（远程桌面 / 无 DWM / `dwmapi.dll` 缺失）
就退回自由跑 —— 相位错了顶多慢半拍，没有相位就停掉平滑滚动才是真的坏。

### ③ 15 条 `return Pass(...)` 里的顺序，终于变成断言（新②）

`OnWheel` 原来有 15 条放行分支，其中至少 5 条顺序是**承重**的，而这一点只写在注释里：

- 「注入熔断」必须在「吞」之前 —— 否则前台是高完整性窗口时，物理滚轮被吞掉、
  `SendInput` 却一个像素都注不进去，用户看到"滚轮完全不动"而开关还显示"已开启"；
- 「回声冷却」必须在「触发键绑定」之前 —— 吞了不滚比不平滑严重得多；
- 「注入的滚轮」必须最前 —— 否则回声会被自己吃掉，形成死循环；
- 「System32 / 经典控件」必须在「排队」之前 —— 那两类控件的 `delta / 120`
  整数除法会把小位移直接丢掉。

这些句子在没有断言的时候可以被一次无关重排悄悄破坏：代码照样编译、自检照样全绿，
只有用户在特定窗口上发现滚轮不动。现在它们是一条有名字的梯子，分三段：

| 段 | 需要什么 | 为什么这么分 |
|---|---|---|
| `EvaluatePre` | 什么都不需要 | 自回响每帧一次（60~165 次/秒），不该被它高频踩设置 |
| `EvaluateCheap` | 设置 | 熔断/静默/回声都在这里，都必须在"吞"之前 |
| `EvaluateTarget` | 解析出指针下的窗口 | 解析要 `OpenProcess`，是异步且昂贵的 |

顺带把**计数归属**也提成纯函数：`ZeroDelta` 不记账（驱动噪声不该污染
"为什么没平滑"的统计）、`InjectionBlocked` 与 `SendingMuted` 同桶、
三个规则类分支都记 `Rule` 桶。以前这些归属只存在于散落的 `Interlocked.Increment` 里。

### ④ 屏幕几何曾经有两份真值（新③）

TD-08 那个 P0（双屏上角落手势一次都不触发）的根因不是"算错了"，是**同一个概念写了两遍**：
角落/贴边判定走 `MonitorFromPoint`（指针那一台屏），热角判定当时走
`GetSystemMetrics(SM_*VIRTUALSCREEN)`（整个虚拟桌面的外接矩形）。两条路各自都对，
只是在双屏下答案不同。

上一轮把这两条收敛成一条，但**覆盖层建窗那边仍是另一份独立的实现**
（`EnumDisplayMonitors` 回调 + 自己的 `ScaleOf`）。现在三处共用 `UI/MonitorGeometry.cs`，
连 `MonitorEnumProc` / `EnumDisplayMonitors` 的声明都跟着实现搬了过去 ——
声明在 A、实现在 B 是另一种两份真值。

⚠ 命名：`InputPlus.Core.Macro.ScreenGeometry` 是一个**已存在**的 `readonly record struct`
（虚拟桌面几何，宏坐标换算用）。所以这个类叫 `MonitorGeometry`：它回答的是
"哪台显示器"，不是"虚拟桌面多大"。两者的区别正是 TD-08 混淆的那一处。

### 还欠着的

`TD-12` 的另一半（`IHookBackend` 三实现）、三个大文件的 partial 拆分
（`QbarIndex` 6085 / `GestureService` 5720 / `ipglass`）、AltSnap 三件
（`Transparency` / 滚轮动作族 / `SnapGap`）、`MenuCommand`、
索引「最近变更」视图、手势录制实时预览、Qbar 每显示器磨砂参数。
理由都写在 `docs/tech-debt.md` 第五节 —— 主要原因是**不能和别的改动叠在一起**
（上一轮 `ipglass` 拆分的中间态有 46 个编译错误，已回滚）。

## v1.9.30 — 上一轮剩下的五条技术债全部销掉（2026-12-14）

> v1.9.29 把 11 个缺陷修完之后，还剩五条记在 `docs/tech-debt.md` 里"下轮再说"。
> 这一轮把五条全部动完（TD-08 ~ TD-12），没有一条继续欠着。
>
> 自检基线 9989 → **10120 项，0 失败**：新增 132 条、丢失 0 条。另外 2 条
> "亮度通道"是运行期探测（断言名里带后端名），基线那次跑的时候外接屏还在、
> 这次不在，属于环境项。
>
> | 编号 | 一句话 | 断言 |
> |---|---|---|
> | TD-08 | 混合 DPI 下每台显示器一个覆盖窗口 | 26 |
> | TD-09 | 液态磨砂设备丢失后真的重建 | 30 |
> | TD-10 | 索引「按前缀删除」，改名不再留整棵脏子树 | 41 |
> | TD-11 | 真实按键打一半不再把已打出的字重打一遍 | 4 |
> | TD-12 | 吞键表三份副本对账 | 31 |

### ① 混合 DPI：手势拖影和鼠标不是一条线（TD-08，P0）

`app.manifest` 声明的是 PerMonitorV2，语义是"**窗口跟着它所在那台显示器**缩放"。
而覆盖窗口以前是**一个**铺满整个虚拟桌面的窗口 —— 平台层面不存在"一个窗口两个 DPI"，
于是它只拿到其中一台屏的缩放比：另一台屏上轨迹的粗细/圆角/光晕全按错的比画，
落点圆环与指针有**系统性像素偏移**，屏越大偏得越多（笔记本 150% + 外接 100%
是最常见的组合）。

现在每台显示器一个窗口，DPI 在建窗**之前**由 `GetDpiForMonitor` 取定
（不能用 `GetDpiForWindow` 兜底：窗口还没摆到目标屏时它会答成主屏的值 ——
那正是缺陷本身的形状）。点按**它自己落在哪台屏**分派：
`PickMonitor` / `LocalizePoint` 两个纯函数，接缝用半边开区间保证只有一个答案。

跨屏那一拍最容易写反：必须**新窗口先收上一台屏的最后一个点 → 旧窗口再收当前点**，
两个窗口各多收一个，画到自己屏外的部分由窗口边界裁掉。反过来的话新窗口画的是
一条"从屏内往外走"的线，接缝那头缺一截（第一版就写反了，是断言把它反推出来的）。

### ② 液态磨砂"突然没了，重开才好"（TD-09，P1）

`D3D11CreateDevice` 全文件只有一处，之后设备再也不重建。驱动升级 / 休眠唤醒 /
TDR / 切换独显集显 / 远程桌面接管之后设备丢失，此后每一次合成都失败，
Qbar 面板**永久**没有背景（薄/常规/厚三档看起来一模一样），日志一片安静。

**兜底计数为什么永不触发**（三个环节缺一不可）：旧 `capture() -> bool` 把
"正常没新帧"和"抓不到桌面"压成同一个 `false` → `needs_compose` 不置位 →
`return 0` → 托管侧 `if (rc >= 0) { _glassFailures = 0; }` **每帧清零**。
`>= 30` 在数学上不可达。

现在 `DeviceCtx` 拆成可 `Drop` + 可重建（29 个设备相关成员整块搬进去，
`layered` 是 GDI 对象**故意**不重建，重建它会黑一下）；返回码 `0` 收窄成
"**只有**合成了新帧"、新增 `1 = 这一拍不需要合成`、`-5 = 设备丢失且重建失败`、
`-6 = 抓不到桌面`（旧码一个都没重排）。设备丢失先 `rebuild()` 再重试一次。

**用户可见变化**：锁屏 / 远程桌面接管现在会真的在 1 秒后撤掉玻璃层
（以前是永久留一块没背景的空玻璃）。`30 帧兜底`里 `Skipped` **不清零** ——
那几拍本来就不是"玻璃活着"的证据，这一条写错了就退化成"隐藏一会儿就撤层"。

### ③ 改一个文件夹的名字，索引里留下一整棵脏子树（TD-10，P1）

`FILE_ACTION_RENAMED_OLD_NAME` 分支靠 `ExpandChildren` 补齐旧子树，
而 `ExpandChildren` 第一句是 `if (!Directory.Exists(path)) return list;` ——
**旧路径已经不存在了，恒返回空**。于是改名之后文件夹自己那条记录被删、
底下所有文件的记录留在索引里（路径还是旧的）：搜得到、点开"文件不存在"，
直到 6 小时校准。递归删目录是同一个症状的第二个入口。

现在 `ipidx` 新增导出 `ipidx_delete_prefix`，走 tantivy 的 `RangeQuery` +
`delete_query`（一次对着词条字典求值，不是几千次 `delete_term`）。

**归一化两个坑，都在自检里钉住了**：① 必须补尾部分隔符 —— `d:\foo` 既是目录
`foo` 自己那条记录、又是 `d:\foobar\x` 的字面前缀，不补 `\` 的区间会把**相邻前缀
整棵树**删掉（就是"改 `D:\a` 的名 → `D:\ab` 全消失"）；② 必须拒绝空串与盘根 ——
空前缀在词条字典上等于整个索引，一次误传就是清库。还有一条：删一个目录要发
**两条**（目录自己那条记录不带尾部分隔符，不落在 `d:\a\` 区间里）。

顺带压掉一个风暴：`rm -rf node_modules` 会来 3 万条 `REMOVED`，
`Flush` 先按归一化 key 去重、再收敛到最上层前缀，3 万条塌成 1 条删除操作。

**诚实的两条局限**（没假装解决）：`case 2` 无法区分文件还是目录（win32 只给一条
记录且事后拿不到属性），选择"两个都发"——多发的那个前缀查询命中为空；
**content 索引没有同步前缀删**，改名后旧路径的正文块要等 6 小时校准。

### ④ 打字打了一半，把已经打出去的字又打一遍（TD-11，P1）

`TryTextAsKeys` 的契约从 `bool` 换成 `out int charsTyped`（"从头开始**连续**打全了
几个字"）。以前部分落地时返回 `false`，`Text()` 就整段走 Unicode 注入 ——
用户看到 `abc` 变成 `abcabc`。

现在三分支：全打完直接返回、打了一半只补 `text[n..]`、一个字没出去才整段走 Unicode。
`TypePlanAsKeys` 还补了一个清单没写到的坑：停在**字中间**时 `vk↓` 发了 `vk↑` 没发，
那个字会在前台卡住连发 —— 断点处补一对**抬起**（只补抬起，补按下就是凭空多敲一个字）。

### ⑤ 吞键表的三份副本之间没有对账（TD-12，P1）

"哪些键要吞"同一张表有三份：`HotkeyEngine` 算的期望值、`NativeHook.LastMask[256]`
差分缓存、iphook `SWALLOW_MODS[64]` 真正生效的那一份。三份各自都对，
错的是**它们之间没有对账**：缓存一旦与真实状态脱节（`iphook_swallow_clear` 之后
缓存没清、写失败但缓存已更新），下一次全量推表会把那个 vk 当"已对齐"跳过 ——
结果是**某个键永远不再被吞**，而界面、日志、自检全绿。

现在期望值 + 已推值收进 `SwallowTable` 一个对象，"该写哪几个 vk"是纯函数
`PendingWrites()`。四条硬约束：不在表里的 vk 一律清零（退层要恢复成不吞，
漏了就是"退出层了快捷键还没了"）、**写成功才记账**、`ResetPushed()` 连总闸一起清、
掩码截到 16 位。

**这一条只做了 `SwallowTable` 那一半**：`IHookBackend` 三个实现的拆分**故意留到
单独一轮**——本轮同时有 TD-08 在改 `GestureService` 的 12 处窗口引用，
再叠一次钩子拓扑重排，出问题三种改动混在一起没法二分。

### 顺带修掉的两个自检自身问题

1. `GestureOverlayDiag.cs` 反射 `GestureService._overlay` 私有字段做诊断③。
   字段改名后这条会**静默降级**成"反射没找到，跳过"（不崩但诊断失效）。
   已改成 `_overlayHost` + "任何一台屏可见"——只问单数窗口会漏掉
   "名称框只画在副屏上"的情形，判据得跟着缺陷一起改。
2. 选词自检的假失败：`preClip` 那道闸只挡得住"取词从没改过剪贴板"，
   挡不住"自检跑的这几十秒里**用户复制了别的东西**"（这个软件是常驻的，
   用户就在同一台机器上干活）。那一次取到的是用户刚复制的文字，
   既不等于期望值、也不等于 `preClip`，被报成"内容不正确"。
   补一道"取词跑完前台还是不是我们那个窗口"，不是就跳过内容比对。

## v1.9.29 — 双屏上角落手势一次都不触发；「Ctrl+滚轮放行」默认配置下永久失效（2026-12-14）

> 全盘审视（六项功能各对一遍上游）之后的修复轮，11 个缺陷。完整报告见
> [`docs/AUDIT-2026-12-14-全盘审视与修复.md`](docs/AUDIT-2026-12-14-全盘审视与修复.md)。
>
> 自检基线 9930 → **9989 项，0 失败，断言只增不减**（新增 62 条，重命名 3 条且语义更严）。

### ① 四条 P0，两条是"默认配置下就是坏的"

| 缺陷 | 现场症状 | 根因 |
|---|---|---|
| 物理修饰键判定恒 false | 「Ctrl/Alt+滚轮放行」「Shift+滚轮=横向」开着却一次不生效 | 只读 `_physCtrl/_physAlt/_physShift`，而这三个只由 `HookCallback` 写；原生模式下那个回调**根本不装**。iphook 的 `PHYS_MODS` 早就记好了，全仓唯一消费者是它自己那句日志 |
| 旧钩子线程打死新一代 | 钩子彻底失灵、界面全绿，只能重启 | `Stop()` 的 `Join(3000)` 超时后 `Start()` 照样起新线程；旧线程收尾无条件 `_running=false; _threadId=0` |
| 双屏角落手势不触发 | 副屏四个角四条边全不算，而热角正常 | `CornerAt/EdgeAt/NearestCorner` 用 `SM_*VIRTUALSCREEN`（外接矩形），`ZoneAt` 用 `MonitorRectAt`（指针所在屏）—— 两套坐标系 |
| 程序例外跨同名 exe 泄漏 | 禁了 `C:\Games\Foo\foo.exe`，`D:\Tools\foo.exe` 也没手势；且"禁了 wps，et 里照样平滑"那条修复从未在生产生效 | 判据有两份：生产走 `SameApp`（只比裸名主干），带同族 + WPS 套件判定的 `FindRule`/`SameAppOrFamily` **只有自检在调** |

修法：物理修饰键三级取真（原生账本 → 托管账本 → `GetAsyncKeyState` 兜底）并与
`GetAsyncKeyState` **相与**（防摘钩后位图冻住 = 永久放行），位图与 iphook 逐位一致、左右分位；
钩子线程加代次（`ShouldClearLifecycle`），原生泵另给一份代次；
屏幕矩形收敛成唯一入口 `RectAt` + 纯函数 `CornerIn/EdgeIn`，任务栏 80px 带子改用指针所在屏的 bottom；
程序归属收敛成 `SamePathOfRule`（规则带路径就按全路径比）+ `RuleKey`/`RuleMatches` 单一判据，
`_ruleSnapshot` 改预计算键（钩子线程只剩 `string.Equals`）。

### ② 索引"溢出一次就永久不实时"

`ReadDirectoryChangesW` 失败（最常见 `ERROR_NOTIFY_ENUM_DIR(1022)`）时
`_onDirty(_root); return;` —— 线程永久消失，而状态还写着"全部实时"。
用户看到的是"新建的文件永远搜不到，重启才好"。

现在 `Decide(err, fails)` 纯函数四路：1022 → 重扫后**接着读**（500ms 限速，
防高速 churn 目录把机器拖死）；995/6 → 关句柄重开；其它 → 退避 1s→30s；连续 5 次才停。
`Flush()` 移进 `finally`（以前 `return` 与异常两条路都会跳过它，
丢的正是"出事前最后那几次变更"）。状态字符串带上降级原因。

### ③ 真实按键"只落地一部分"被当成成功

`Send(arr.ToArray());` 丢弃返回值、收尾恒 `return true` —— 全被 UIPI 挡住时
一个字没打出去却报成功，`Text()` 于是跳过 Unicode 兜底：用户看到"什么都没发生"。
部分落地时更糟：停在 `[Shift↓, vk↓, vk↑, Shift↑]` 中间 = **Shift↓ 已发、Shift↑ 没发**，
修饰键在前台程序里卡住。现在按 `LandingComplete(landed, total)` 判定，日志带完整字符数。

> 已知副作用（记入 TD-11）：部分落地时 `Text()` 会把已打出的前缀重打一遍 ——
> 正解是让 `TryTextAsKeys` 交回 `charsTyped`、只补尾巴。全失败那一档是纯赚。

### ④ 其余

- 按住拖拽看门狗改走 `Reinstall()`（`Install()` 能装回来但**不广播**，
  sink 的 `HooksReinstalled` 不复位 → 触发键黏住）；
- `_passNotches` 跨线程裸 `int` → `Volatile`/`Interlocked`（它是"注入失败时别再吞滚轮"的
  **唯一**保护，丢了就是"滚轮完全没反应"）；
- `AltDragSink` 每键 / 每帧无条件拼诊断串 → 4 处 `HookProbe.Enabled` 短路；
- `IsSystemProgram` 补 `\Windows\SysWOW64\`（32 位记事本 / 注册表编辑器用同一批经典控件，
  漏了就是"吞掉 + 注入 <120 delta" → 滚不动）。

### ⑤ 技术债补 TD-08 ~ TD-12

混合 DPI 下 `GestureOverlayWindow` 只有一个缩放比（P0）／`ipglass` 设备丢失不重建（P1）／
索引缺「按前缀删除」，目录改名留整棵脏子树（P1）／`TryTextAsKeys` 的调用契约（P1）／
三套钩子拓扑共用一套生命周期字段（P1）。每条都写了"为什么这轮不动"和"怎么修"。

## v1.9.28 — 「钩子被摘了，已切 Raw Input 兜底」原来是假告警：自家窗口前台时那批键不再上当（2026-12-14）

### ① 现场：用户报「钩子掉了」，可日志里 `osStripped=0`

```
11:13:24.536  [主窗口] 显示 settings：抢前台=True              ← 用户打开了设置窗口
11:13:32.670  [钩子] 自家窗口在前台（inputplus.exe）而钩子没有计数：改由 Raw Input 驱动
11:13:32.812  [钩子] 句柄仍在链上但系统已停止投递（本窗口 Raw 收到 25 个物理键）… rearms=360
11:13:42.595  钩子自检失败，且 Raw Input 收到 9 个按键而钩子 0 个：钩子确实被摘掉了
11:13:44.811  管理员模式下键盘钩子连续漏掉物理按键（重装额度已用完）：已切 Raw Input 兜底
11:13:45.108  键盘钩子恢复，热键交还给它                        ← 手一离开设置窗口就"恢复"
```

两句话说的是**同一批按键**：用户在 InputPlus 自己的窗口里打字，Raw Input 全收到（25/21/12/16 颗），
低级钩子一颗没收到 —— 提权运行时钩子按设计在 medium IL 的 `--hookhost` 里，而 UIPI 不把
投递给高完整性级别窗口的输入送进低 IL 进程的钩子。**这是结构决定的正常状态**，引擎本来也认得
（那条「改由 Raw Input 驱动」就是它打的），热键全程可用。

问题是另外两条独立看护（`CheckHookTraffic` 的流量看护、`ProbeHookOnce` 的探针）不知道这件事，
拿**未扣除**的 Raw 增量去和钩子增量比，把同一批键二次判成"钩子被摘"：弹提示、烧重装额度、
30 秒一次重装。`rearms` 因此从 128 一路涨到 **364**，钩子链被反复空窗重装。
09:19 / 09:20 那两轮（12/36/18 颗）是同一个形状，不是新问题。

### ② 修法：先归因，再判据

新增纯函数 `Core/Input/HookTrafficAttribution.cs`：

- `Attributable(rawΔ, ownΔ)` —— 从 Raw 增量里扣掉"前台是自家窗口时收到的那些"，剩下的才算证据；
  任一为负或倒挂（前台切换瞬间）一律**钳 0**，绝不出负数 —— 负账会让 `_rawSinceHook` 永远凑不满阈值，
  真被摘掉的钩子反而再也发现不了；
- `SilenceIsConclusive(ownWindowForeground)` —— 自家窗口前台时，钩子 0 颗**证明不了任何事**。

落点三处：

- `AppHost.cs` 的 Raw `KeyObserved` 回调：前台是自家窗口时额外记一颗（用引擎同一个 `OwnWindowInputMode` 判据，
  保证 `rawΔ` 与 `ownΔ` 同一批键）。
- `CheckHookTraffic`：`_rawSinceHook += rawΔ` → 只累加 `attributable`；全打在自家窗口时只写一条 Info
  （不计额度、不重装、不补喂），静默账恒 0 就直接返回 —— 两条弹窗出口都走不到了。
- `ProbeHookOnce`：护栏放在**泵三格判定之后**（`PumpExited`/`PumpStalled`/`PumpBusy` 与"前台是谁"无关，
  泵真死了照样喊得出来），自家窗口前台时只记一条 `probe-skip`，不累加失败次数、不 REHOOK、不弹提示，
  并把探针间隔退回 60 秒（否则某次真失败留下的 5 秒节奏会在自家窗口里无限空注入 F24）。

判据顺序（`HookSilenceVerdict`）、额度语义（`HookHealPolicy`）、吞键（`SWALLOW`）一行未动。

### ③ 顺带修掉的：补喂双喂

这批键以前会被 `RawReplayPolicy` 攒进补喂名单，而实时 Raw 通路（`FeedFromRaw`）本来就在喂 ——
同一颗键有被喂两次的风险。现在它们进不了名单。

### ④ 验证

- 自检新增 7 条用例（全自家窗口 → 0 颗 / 混合 → 只算别处那几颗 / 倒挂与负增量 → 钳 0 / 探针两格）；
  用 `git stash -u` 数基线 **9921**、修后 **9928**（集合比对证明新增恰好 7 条、删除 0 条）；
- **变异测试**：把 `Attributable` 改成 `return rawDelta`，7 条新用例 **4 条变红**，还原后 md5 一致、全量回绿；
- 灵敏度没被削弱：用户切回别的程序打字，`ownΔ` 归零、`attributable` 回到 `rawΔ`，判据**一拍内恢复**。

## v1.9.27 — 透明度误触发之后救得回来：`--reset-opacity`；层内命中/进层日志带上 vk；诊断命令不再卡在看不见的弹窗上（2026-12-14）

### ① 现场：没按 F4，窗口却变透明了

用户报「我根本没按 F4，窗口透明度却被切了一档」。取证只能靠 `--export-log` 把密文日志导出来看，
结论是**链路完全合法、只是没有任何证据**：

```
08:49:22.186  触发键 capslock 期间按了其它键，立即进入第 1 层
08:49:22.218  动作：winTransparent
```

两条日志合在一起仍然答不出"是哪颗键点着的" —— `vk` 没记，`combo` 没记，改的是哪个窗口也没记。
历史上一共只发生过两次（12-12、12-14），两次都是这个形状。

这一次做的不是"猜一个修法"，而是**把这条链路变成可定案的**，并把破坏面收窄。

### ② 新增 `--reset-opacity`：把被压暗的窗口恢复回来

`winTransparent` 作用的是**执行那一刻的前台窗口**（`Target => Foreground`），档位是
255 → 215 → 175 → 135 → 90 循环。于是误触发之后用户面对三个问题：
不知道该去哪个窗口按、窗口一关线索全丢、按几次可能又按过头。

新命令反过来从**窗口自身的分层属性**判定，不看进程内缓存（`WindowService.RestoreAllOpacity`）：

- 只认 `WS_EX_LAYERED` + `LWA_ALPHA` + alpha 命中本程序那四档的窗口 —— 这是"我们改过"的指纹；
- 看到 layered 就动是绝对不行的：浏览器、播放器、WPF 弹层都合法地用着 layered；
- 先 `alpha → 255` 再摘 `WS_EX_LAYERED`（反过来的话 `SetLayeredWindowAttributes` 会直接失败，
  留下"不透明但还挂着 layered"的窗口，远程桌面/录屏会变慢）。

出包时实测：`0x10DF0 215 → 255 msedge.exe | WorkBuddy2API · 控制台…`，正是现场那个窗口。

### ③ 日志：一处动作执行，现在能追到"哪颗键、什么来源"

- 进层：`触发键 capslock 期间按了其它键（vk=0x73 f4），立即进入第 1 层`
- 命中：`[层] 第 1 层 caps_f4 → winTransparent（vk=0x73 f4）`（带子层时写 `子层=tab`，带注入标注）
- 改窗口：`窗口透明度：0x10DF0（msedge）→ 215`

三条一起，下次再出现同类问题不需要再导出 60 万字日志逐行找。

### ④ 真 bug：诊断命令会卡在一个**看不见的** MessageBox 上

`--dump-bindings` 从命令行/脚本跑，报告文件是全的，但进程不退出：`CliOutput.Report` 默认
`showDialog: true`，弹了个模态框等人点确定。实测一次被 `timeout` 在 45 秒处杀掉，另一次后台跑了
**19 分 31 秒**才结束 —— 自动化侧读起来就是"诊断命令卡死"。

判据改成"**挂上控制台就不弹窗**"：有控制台说明调用方看得见文字；双击运行时父进程是 explorer、
没有控制台，弹窗照旧（那是双击时唯一能看见结果的出口）。改完 `--dump-bindings` 直接 0 秒退出。

### ⑤ 顺手补齐的三处

- `--export-log` 从来没出现在 `--help` 里 —— 而它是**唯一**能把 `CLP2:` 密文日志变成明文的手段，
  排查时找不到它等于没有。已补进帮助。
- Raw 兜底/补喂的键现在也进 `keys-trace.log`：这条路径带 `injectLevel = -1`（按物理键处理）、
  会走完整判定链，却原来一颗都不进 trace。
- 托管钩子那条路以前把 `flags` 写成常量 `0u`，**LLKHF_INJECTED 被一起扔掉**（原生那条路一直带着），
  于是"这颗键是不是别的程序注入的"在两条路上答案不一样。现在原样透传，只在诊断日志里标注
  `外部注入`，**不改任何判定行为**（触摸键盘、屏幕键盘、远程桌面注入的键仍然照常触发热键）。

## v1.9.26 — 宏功能下拉：从"把动作塞进列表"改成"筛选跟着步骤走"；录制按键按引用认人（2026-12-13）

v1.9.25 出包后我派了一个独立复核者挑刺，它指出需求 ① 只修了一半 —— 复核是对的，这一版把它真正修完。

### ① 为什么 v1.9.25 只修了一半

v1.9.25 的做法是给 `ActionItemsFor` 加一个 `injectKeep` 开关：用户主动切分类/改搜索词时传 `false`（列表干净），
回填时传 `true`（把配置里的动作塞进列表，好让它显示成选中）。

问题出在"回填"这两个字上：它**不只在"用户点了一步"时发生**。`RefreshSteps` 会把 `ItemsSource` 整个换掉
→ 清选中 → `OnStepSelected` → 再设 `SelectedIndex` → `OnStepSelected` → `BindStepEditor`。
所以**改一个参数字（`OnActionArgChanged`）、上移下移一步、插入/删除一步、录完键刷新**，
每一次都走回填，每一次都把旧动作塞进当前分类的第 0 位并选中，提示条同时收起。

复现：选「贴左半屏」（分类=窗口功能）→ 切到「文本编辑」（此刻干净、提示条出现，看着是对的）
→ 在参数框里打一个字 → 「贴左半屏」又躺在「文本编辑」列表第 0 位。用户报的原现象原样回来。

### ② 方向错了：不该塞动作，该挪分类

列表的不变式只有一条：**列表 = 当前分类 ∩ 命中词，且选中的动作必须是列表里的一项**。
v1.9.25 想同时保住"列表干净"和"选中的动作在列表里"，于是往列表里塞东西 —— 那必然破坏前一半。

这一版反过来：**让筛选条件跟着步骤走**。回填时若配置里的动作不在当前分类，就把分类挪到它所属的那一类
（`EnsureActionVisible` → `CategoryTargetFor`），它在列表里就天然存在，一个东西都不用塞。

判定全在纯函数 `CategoryTargetFor(id, actionCategory, currentCategory)` 里，四种情形都返回 null（一个字不动）：

| 情形 | 为什么不动 |
| --- | --- |
| id 为空（新步骤还没选动作） | 没有"该对齐到哪一类"这回事 |
| 动作已从目录里消失 | 没有任何分类装得下它，交给提示条说话 |
| 当前是「全部分类」 | 它本来就包含一切，切了反而把用户上一次的筛选弄丢 |
| 已经在同一类里 | 无事可做 |

`ActionItemsFor` / `FillActionItems` / `RebuildActionItems` 的 `mustInclude` / `injectKeep` **整个删掉**
（不是传 false，是签名里没有这两个参数）。这一步是故意的：`FillActionItems(step.ActionId)` 现在编译不过，
谁想再把动作塞进列表都得先改签名 —— 把陷阱焊死，而不是留一条"记得传 false"的口头约定。

**代价说清楚**：既然分类跟着动作走，**点开一个别的步骤时分类会跳回那一步所属的类**。
这是"分类跟随配置里的动作"的直接后果，不是残留；换来的是"下拉里显示的永远等于配置里存的"。

### ③ 录制按键：认人不能只认名字

复核还发现一条窄但真实的毁数据路径：一个宏里可以有**两个** `customKey` 步骤（各绑不同应用），
点第一步的「录制按键」、等键期间点一下第二步、再按键 —— v1.9.25 的回调只校验 `ActionId`，
而两个都是 `customKey`，相等 —— 于是键写进第二步，覆盖它的
`AppPath` / `BringFront` / `WaitAfterLaunchMs`，第一步没变，全程无提示。

现在回调里加了 `ReferenceEquals(current, step)`，放在**任何写操作之前**。名字会撞，引用不会。

### ④ 顺手补的一处

`BindStepEditor` 是全文件唯一一处 `_suppress = true` 之后不存现场、结尾硬写 `false` 的地方
（其余 6 处都是 `bool was` 模式）。目前所有调用点都在 `false` 上进来所以没出事，
但只要有人在 suppress 里调它，装填期就会变成"可写"。改成 `was` + `try/finally`。

### ⑤ 一个必须说清的边界：隐藏动作

`ActionCatalog.Matches` 会跳过 `Hidden` 动作，所以老配置里的 `openUrl` / `openFolder` / `esc` / `enter` /
`tab` / `space` / `backspace` / `delete` 在回填时列表里**永远没有它** → 空选中 + 提示条。

这条路实际上不可达：`LegacyActionMigration` 在启动时把这 8 个 id 全部改写成正式 id，
**包括宏里的「执行动作」步骤**（`Core/Actions/LegacyActionMigration.cs` 的 `Map` + `Apply`，`App.xaml.cs:951` 调用）。
正常启动过一次的配置里不会再有它们，剩下的只有"手改配置文件且不重启"这种边角 —— 提示条兜底，配置一个字节不动。

### ⑥ 提示条改口径

原来写「不在这个分类里」，可把动作筛掉的可能是分类、可能是上面那个搜索词、也可能是它被标成 `Hidden`。
后两种情况下这句话在**说错原因** —— 用户看着搜索框里的词、读着"不在这个分类里"，只会更糊涂。
改成「不在这个列表里」，三种情形都对。

### 验证

| 项 | 数字 |
| --- | --- |
| 编译 | 0 警告 0 错误 |
| 全量自检 | **0 失败**（连跑 2 轮，通过 9910 / 9910；按设计跳过 1 项） |
| `--only=Macro` | 744 / 0（v1.9.25 是 735，+9） |
| `--only=Localization` | 62 / 0 |
| 新增回归钉子 | 三个分类各跑一遍，断言结果里**每一项**的 `Category` 都等于传入的分类（"列表里不许有别的分类的东西"） |
| 新增 `CategoryTargetFor` | 8 条（四情形 + 空串/null 两种「全部分类」+ 大小写不敏感 + 已在同类） |
| 新增 `CategoryOf` | 5 条 |
| 动作面板高度 | 578px / 318px 仍**都是 100.0px**（上限 140 未动） |
| 偶发（如实记） | 首跑全量有 1 条红：`点第一个鼠标键按钮就写进结果 → 期望 mouseLeft，实际 mouseMiddle`（`TestAuditFindings`，与本次改动无关的 UI 时序）。单独跑该用例 **3/3 通过**，随后连跑 2 轮全量 **0 失败**。判为既有偶发，未改断言。 |

条数会随数据状态浮动（工程师跑出 9917、我跑出 9909 / 9910），**失败数两次都是 0**。

## v1.9.25 — 选过的功能不再"跟着"换分类；自定义按键加「录制按键」（2026-12-13）

两条反馈：一条是 bug（选了功能 A，切分类后 A 还躺在别的分类里），一条是补入口
（`customKey` 不做单独面板，但要有一个「录制按键」按钮）。数据层没动。

### ① 那个 bug：一个参数背了两件事

根因不在筛选条件，在 `ActionItemsFor` 的 `mustInclude`：它同时干了两件相反的活。

- **回填老配置**必须注入：`step.ActionId` 一旦不在当前筛选结果里，`SelectedIndex` 就掉到 -1，
  界面看起来是"这一步没设动作"，可配置里明明有 —— 这是"以前能用现在按了没反应"的开头。
  所以回填时把当前 `ActionId` **硬塞进列表**。
- **用户主动筛选**也照旧注入了，于是选中的 A 被塞进新分类的列表。用户看到的就是"A 跟着我走"。

`mustInclude` → 显式的 `injectKeep` 开关，两条路分开：

| 路径 | `injectKeep` | 列表内容 |
| --- | --- | --- |
| 回填（`BindStepEditor` → `RebuildActionItems` / `SelectAction`） | `true` | 当前分类 ∩ 命中词 **+ 配置里那一条** |
| 用户切分类 / 改搜索词（`OnActionCategoryChanged` / `OnActionSearchChanged`） | `false` | 严格 = 当前分类 ∩ 命中词 |

不注入之后下拉会变空，**但不能让它落到第 0 项**：那等于"用户只是切了个分类，步骤里的动作就被悄悄换掉了"
（按键映射页历史上踩过这个）。所以 `SelectedIndex = -1`，下面露一行 `ActionStepNotice`：

> 当前功能「窗口置顶」不在这个分类里；重新选一个才会替换它

这一行**不写配置**，只是告诉用户"下拉空着不是你的步骤坏了"。重新选一个才替换；
切回「全部分类」时 `ActionId` 又落在筛选结果里，选中会自己回来（已按这条路径验过）。

### ② 自定义按键：「录制按键」按钮

`customKey` 的 arg 是一段 JSON（`CustomKeySpec`：键 + 应用路径 + 管理员 + 置前 + 启动后等待），
`NeedsArg` 却是 `false`。上一版把它当例外放出一个参数框，可框里显示的是 `ComboDisplay` 出来的人话
（`ctrl+c`），写回去就把 JSON 覆盖成一行键名 —— 所以那个框只能只读。用户看得见键名、改不了键，
提的要求也很具体：**不做单独面板，但要有「录制按键」**。

- `ActionArgCaptureButton` 在参数框与示例之间，默认收起，只有 `customKey` 才露（`ShowsCaptureButton`）；
- 文字跟状态走：没录过 → 「录制按键」，录过 → 「重新录制」。"录过"包含"老配置里只存了纯键名
  （不是 JSON）"那种 —— 它们同样必须能重录，否则那条动作永远改不了键；
- 复用按键映射页同一个 `KeyCaptureWindow.Capture`（非模态取键窗口），一处没改；
- 回调里**三重校验**才落盘：重新取当前步骤（不用点按钮时那个引用）、`_editing.Id` 没变、
  `ActionId` 没变。取键窗口是非模态的，等键期间用户完全可能切到别的步骤 ——
  少任何一条，键就写到别人身上了；
- 只改 `spec.Key`，**`AppPath` / `RunAsAdmin` / `BringFront` / `WaitAfterLaunchMs` 一个字节都不动**。
  这是本轮最容易毁数据的地方，自检专门钉了"改键后 AppPath 仍在"；
- 参数框在 `customKey` 下只读：`ApplyArgBoxMode` 同时写 `IsReadOnly` 和 `IsTabStop`
  （只写前者 Tab 还能进去改），前景降到 `TextSecondary`，ToolTip 直说"这里的键名是只读的，要改键请重新录制"；
- `OnActionArgChanged` 第一道守卫是 `ShowsCaptureButton` 早退 —— 否则 `UpdateArgVisibility`
  往框里写 `ComboDisplay(...)` 会触发 `TextChanged`，一行键名当场覆盖整串 JSON。

### 一条留下的债（记进 TD-07）

`CustomKeyRunner.SplitCombos` 把空格也当段分隔符（`ctrl+v enter` 是两段），
所以 `"CTRL + C"` 会被拆成三段、`TryNormalize` 失败。**行为本身是对的**——录制器只产出
`ctrl+shift+k` 这种无空格形态；错的是类注释里那句"`CTRL + C` 和 `ctrl_c` 存下来是同一个值"。
本轮不动代码（要改就得先决定"空格算不算段分隔符"，那是一次行为变更），只把注释与实现不符记进技术债。

### 验证

| 项 | 数字 |
| --- | --- |
| 编译 | 0 警告 0 错误 |
| 全量自检 | **9896 项 0 失败**（按设计跳过 1 项；v1.9.24 是 9852） |
| 新增：宏动作面板（C 组） | 44 → 70 格（+26：`injectKeep` 两条路径、提示条三条、`ApplyArgBoxMode` 四步往返、`Children.Count == 4`） |
| 新增：自定义按键录制 | 19 格 + 1 条观测（带空格写法的归一化结果留痕） |
| 动作面板实测高度 | 578px 与 318px 宽**都是 100.0px**（预算 140 未动） |
| 离屏渲染 | `--render-diag` 146 张 |
| 本地化 | en-US 新增 2 键 → 5626 键、重复 0、含 CJK 的值 0 条 |

## v1.9.24 — 试用反馈四修：搜索框统一到框内、参数框按需出现、全局面板能退、备注默认空（2026-12-13）

v1.9.23 出包后用户试用提了四条，全是界面上的事，数据层没动。

### ① 宏动作面板的搜索框：分类挪进框里

上一版是「外置分类下拉(150px) + 搜索框」并排。全软件其它 11 处 `SearchField` 的形状是
「放大镜在框内左侧 → 输入框 → 分类下拉在框内右侧」，用户一眼就看出"这个搜索框和别处长得不一样"。

现在：**删掉外置 `ActionCategoryBox`**，分类交给 `SearchField.SetCategories`（第 0 项仍是「全部分类」，
Tag 仍是中文原文）。面板上从此只有一个分类控件——上一版为了"避免两个分类控件互相触发"才把分类放在外面，
现在两个都不用了，靠 `_suppress` 挡程序化装填的事件。

一个坑写进代码里了：`SearchField.SelectCategory(null)` 会**直接 return**（它的实现如此），
所以「全部分类」（Tag = 空串）不能用 null 选回去，得传空串。为此加了
`SelectCategoryOrAll(SearchField, string?)`：null / 空一律换成 `AllCategories` 再调。
自检里做了往返验证：默认 `""` → 选「窗口功能」→ 传 null 能回 `""` → 传空串也能 → 传不存在的分类仍停在 `""`。

### ② 参数框：不需要参数就整格收起

那个框是 `MacroStep.ActionArg`，播放时原样传给 `ActionCatalog.Invoke(id, arg)`。
**只有一部分动作需要它**：执行命令、直达网址、直达文件、输入文本、切换窗口、运行工作流/脚本、Qbar 引擎命令。
其余大多数动作（贴左、置顶、复制…）不需要，所以它在 90% 的步骤里永远空着——用户的原话是"感觉它没用"。

按键映射页早就解决了：`ShowArgPanelFor` 按 `ActionInfo.NeedsArg` 决定整块显隐。本版照抄这个形状：

- 不需要参数 → 参数格 `Collapsed`，功能下拉占满整行；
- 需要 → 露出来，并在框下显示该动作自己的示例（`ArgHint`，如 `例如 ipconfig 或 notepad.exe D:\笔记.txt`）。

`customKey` 是唯一例外：它的 `NeedsArg` 是 false，但 `Arg` 里装的是"键 + 应用 + 两个开关"的序列化结果，
当"无参数"处理会既藏掉编辑入口又把配置清空。判定是 `NeedsArg || Id == "customKey"`，
与 `GestureService` 第 4143 行同口径。

**清残留参数只在"用户真的换了动作"时做**（`ClearStaleArg`），回填（`BindStepEditor`）只摆显隐、一个字节都不改配置。
理由：从「打开网址」换成「窗口置顶」后那个网址字符串没人读，但"我只是点开一个老步骤看了看，配置就变了"
是比脏数据更坏的体验——这个仓库为这类事挨过打。

### ③ 全局搜索面板：点别处就退出 + 右上角 ✕

根因不是"没写关闭逻辑"，是 **`ShowDialog()` 把主窗口禁用了**：点主窗口根本不产生"失活"事件，
所以用户点哪儿都"没反应"，面板还立在那儿。改成 `Show()` + 压一层 Dispatcher 帧
（`ShowDialog` 内部做的就是这件事，所以调用方拿返回值的写法一个字不用改），主窗口照常收鼠标，
面板随即失活 → 自己关掉。

失活关闭有三条放过条件，且**延后一次输入事件再判**：出图模式、`IsActive` 又回来了、
以及**框里的分类下拉正展开**。最后这条是必须的——下拉是"失活之后才展开"的独立弹层，
当场判会把"点分类"误判成"点走了"。

另外补了右上角 ✕：这个面板是 `WindowStyle=None` 的无边框浮层，没有标题栏就没有系统关闭按钮，
在此之前鼠标用户只能靠猜 Esc。

**出图路径必须显式关掉自动关闭**（`ForRender` 置 `_autoClose = false`）：截图脚本 `Show()` 之后要
Pump 260ms 才 `Save`，这期间任何一次失活都会把窗口关掉，截出来是一张空白 PNG。自检里钉了这一条。

### ④ 取点后的备注：默认留空

原实现读的是"取点**前**的前台窗口标题"，注释还写着"取点窗口一弹出来自己就成了前台，弹完再问只会拿到它自己的标题"。
但真正的入口是软件里的「记录鼠标位置」按钮——**那一刻前台必然是 Input Plus 自己**，
于是这条逻辑永远只会填进 "Input Plus" 这种噪声，一次都没起过作用。

现在 `PointNote = ""`，`ForegroundTitleForNote()` 整个方法删除，重新取点也不再补一条。
自检用两层挡：数据层验真（`MacroPoint.Record` 不碰 `PointNote`、重复记录也不碰、用户写好的备注不被覆盖），
源码层反射守卫（`ForegroundTitleForNote` 必须不存在、`TryPickPoint` 的 out 里不许有 string）——
想回潮就得把方法加回来，加回来立刻红。

### 验证

| 项 | 数字 |
| --- | --- |
| 编译 | 0 警告 0 错误 |
| 全量自检 | **9852 项 0 失败**（按设计跳过 1 项；v1.9.23 是 9812） |
| 新增：宏动作面板（C 组） | 29 → 44 格（+15：外置分类框已删 / 分类在框内且默认「全部分类」/ 传 null 能选回 / 参数格按需 / customKey 例外） |
| 新增：取点备注 | 11 格 |
| 新增：全局面板退出 | 10 格（`_autoClose` 总闸 / ✕ 在且可见有提示 / ✕ 与搜索框同行右列 / 分类下拉默认收起 / 出图模式关掉自动关闭） |
| 动作面板实测高度 | 578px 与 318px 宽**都是 100.0px**（v1.9.23 是 102，预算 140 未动） |
| 离屏渲染 | `--render-diag` 146 张；`search-palette.png` 197,703 B（v1.9.23 是同尺寸 197,578 B，多了 ✕ 那 125 字节） |
| 本地化 | `--only=Localization` 62 项全绿；en-US 新增 1 键（`例如 ipconfig 或 notepad.exe D:\笔记.txt`），5624 键、重复 0、含 CJK 的值 0 条 |

## v1.9.23 — 搜索框统一：先选分类，再在这一类里搜（2026-12-13）

用户的诉求是三件：**① 宏工作流里「执行动作」的搜索框要和全局一致，先选分类再搜；② 功能选择拆成"分类 + 功能"两个框，先分类后功能；③ 主窗口的全局搜索（Ctrl+K）也要能先选分类。**并且明确要求：**先看有没有共用组件，有就复用，目标是全软件所有搜索框都用同一个"自带分类"的框。**

### 先说结论：确实共用，没有新造轮子

| 共用件 | 位置 | 角色 | 本轮 |
| --- | --- | --- | --- |
| **搜索框控件** | `UI/Controls/SearchField` | 全软件唯一的搜索框实现，放大镜 / 清空叉 / 框内分类下拉都在里面；分类 0～1 项时自动把下拉和竖线收起来 | **一行没改**，只加两个调用方 |
| **分类数据源** | `Core/Actions/ActionCatalog` | 19 个动作分类的唯一来源。`Category` 是**中文原文的身份**，`DisplayCategory` 才走翻译 | 补 `CategoryList` / `InCategory` / `Matches` 三个纯函数 |
| **全局过滤** | `Core/Search/GlobalSearch.Query` | 纯函数，10 种命中种类 | 加 `kind` 参数（插在 `max` 前面，11 处两实参调用零破坏） |

改造前 `SearchField` 已有 **10 个实例**，其中 9 处装过分类；`SettingsView.FontSearchBox`、
`ClipboardHistoryWindow.FilterSearch` 两个**不带分类**——所以"不带分类的 SearchField"是既有合法形态，
宏面板用同一件控件、只是不装分类，不是特例。

### ① 宏动作面板：一个下拉 → 「分类 → 搜索 → 功能」漏斗

以前是**一个** ComboBox 把 100 多项动作平铺成 `分类 · 标题`，找一个"窗口置顶"要靠滚轮翻。

- 行 1：`ActionCategoryBox`（150px，与按键映射页同宽；**第 0 项是「全部分类」且默认选中**）+ `ActionSearchBox`；
- 行 2：`ActionStepBox`（只列「当前分类 ∩ 命中词」）+ `ActionArgBox`；
- 行 3：原来的说明文字。

**为什么搜索框不装分类**（这是本版最容易做错的一处）：如果外层已经有了「分类」下拉，
再给 `SearchField` 装 19 项分类，面板上就有两个控件管同一件事；程序化回填时
`SelectCategory` 会连发 `CategoryChanged` + `SearchChanged`，两边互相触发、状态永远对不齐。
所以它只是"在当前分类里再筛词"。

**为什么默认「全部分类」而不是「基础」**：步骤里的 `ActionId` 可能是任意分类的历史值，
默认"全部"才能在回填时把老配置原样显示成选中——否则会出现"下拉显示的是第一条，配置里存的是另一条"，
接着任何一次重建都把配置改掉（表现就是"以前能用，现在按了没反应"）。

**铁律两条**（代码里各有一段注释钉着）：

1. 写配置的入口第一行必须是 `SelectedStepOrNull()`（回填期 `_suppress` 期间它返回 null）；
2. **分类这一层绝不写 `step.ActionId`**。它只决定"功能下拉里看得见哪些"，是纯界面状态。
   按键映射页当年有过教训：光切一下分类就把键绑上了。`ActionId` 的唯一写入口是 `OnActionStepChanged`。

**顺修一个既有 bug**：`_actionItemsBuilt` 这个一次性标志从不复位，而宏页每次增删宏都会
`_host.RebuildActions()` 重建目录——结果新增/改名宏之后动作下拉仍是旧的。现在每次回填都按
"分类子集"重算（十几项去重是微秒级，不值得为它留缓存）。

### ② Ctrl+K 全局面板：手拼输入框 → 共用搜索框 + 分类

以前这里是**手拼的**「TextBlock 放大镜 + TextBox」，与其它 10 个页面不同源。现在换成 `SearchField`，
分类项 = `全部`（默认）+ 数据里**真有的**命中种类（按 `KindOrder` 排序；未来新种类追加在末尾，
不会"选了分类却永远搜不到"）。

三条语义是刻意定的：

- **空查询时分类照样生效**：选了「别名」第一屏就该是别名。否则点了分类没反应，看着像 bug；
- **未知种类返回空列表，不静默退回"全部"**：静默会把 bug 藏起来，空列表一眼看得见、也能被自检断言；
- **先筛后取**：分类过滤在打分排序与 `Take(40)` **之前**，所以"最多 40 条"是"这一类里最多 40 条"。

键盘没被换控件破掉：↑↓/Enter 仍走窗口级 `PreviewKeyDown`（隧道先于控件，焦点在框里也收得到）；
Esc 加了守卫——**框里有字且焦点在框内时，第一次 Esc 只清空**，再按一次才关窗（抄 `ActionPickerWindow`
里验证过的写法）。`ForRender` 签名没动，离屏出图脚本零改动。

顺手修掉一个既有瑕疵：结果左边那枚分类徽章以前绑的是 `Kind`（中文原文），英文界面下仍是"页面/动作"；
现在绑 `DisplayKind => Loc.T(Kind)`。

### ③ 一致性守卫：以后谁再手拼一个搜索框，自检会先红

自检里新增一条**反射式**检查：扫所有 `InputPlus.UI.*` 类型，凡是 `TextBox` 且字段名带 `Query`/`Search`
的，必须是 `SearchField`。今天唯一的两条例外进白名单，**且每条都要回答"为什么不能直接用"**：

| 白名单 | 理由 |
| --- | --- |
| `FileDialogBarWindow.QueryBox` | 文件对话框上方的覆盖条，配色源是 `Brush.Overlay*`、尺寸与页面不同源 |
| `QbarExpandWindow.QueryBox` | Qbar「文件搜索」浮窗里那一行：`MinHeight=40` / `FontSize=15` 跟随 Qbar 密度，与右侧「刷新」是一个视觉组合。套 34px 的 `SearchField` 会把这一行压扁 |

白名单自己也加了"必须仍然存在"的断言——否则名单会退化成"永远宽容"的假守卫。
这条守卫的边界也老实写在注释里：**新页面不会自动被覆盖**（新写的类照样能塞一个 TextBox 叫 `Input`），
所以新增搜索框时请顺手登记。

### 两处行为变化（不是回归）

1. **宏动作搜索框是瞬态筛词**：改动作 / 改参数后列表重建，筛词会被清空。带旧词重建会让下拉只剩一条
   （或直接空），看着像"功能没了"；清空至少是"回到这一类全部"。想要"筛着词连改几步"属新需求。
2. **Ctrl+K 里 Esc 变成两段式**：有字先清字，空框才关窗。跟软件里其它搜索框一致。

### 死代码标注

`ActionPickerWindow` 全仓库**没有任何引用**（`new` 都没有），且它的一级分类是硬编码 6 组，
与 `ActionCatalog` 的 19 类属两套体系。**不复活**（复活等于再造第三套分类），本轮也**不删**
（避免无关 diff 淹没评审），改为在类头写警告块 + 记进新建的 `docs/tech-debt.md`（TD-01）。

### 验证

| 项 | 数字 |
| --- | --- |
| 编译 | 0 警告 0 错误 |
| 全量自检 | **9812 项 0 失败**（按设计跳过 1 项；v1.9.22 是 9740） |
| 新增：动作分类与匹配（纯函数） | 24 格（去重有序 / 隐藏不出现 / 中文原文比较 / 多词且 / 大小写） |
| 新增：全局搜索按种类筛 | 18 格（顺序 / 只给真有的 / 未列名追加 / 空查询仍生效 / 未知种类空 / `*` 等价 null） |
| 新增：宏动作面板 | 27 格（漏斗四件控件在 / 默认全部分类 / 老动作挂得住 / 隐藏不出现 / 578 与 318 宽高度 ≤140px） |
| 新增：全局面板 + 一致性守卫 | 10 格（`QueryField` 是 `SearchField` / 分类装填 / 12 宿主全是 `SearchField` / 无残留手拼框 / 白名单非空） |
| 离屏渲染 | `--render-diag` 146 张，`search-palette.png`（1320×920）正常出图 |
| 本地化 | `--only=Localization` 62 项全绿；en-US 新增 3 键，值里 CJK 残留 0 |

**关于总条数**：同一份二进制在同一台机器上跑两次都是 9812；与开发环境（9819）差 7 格，
落在既有"按数据状态展开"的断言上（空数据目录里少几条配置就少几格），**失败数两次都是 0**。

## v1.9.22 — 界面收口：坐标可手填、宏工作流挪到别名替换下面、插入按钮分组（2026-12-13）

三件都是界面上的事，用户一句话一句事：**① 坐标要能手输；② 宏工作流挪到「别名替换」下方、
「剪贴板」上方；③ 插入区那 19 颗按钮太挤，分组重排。**数据层一个字没动，老配置照旧能读。

### ① 鼠标位置：坐标可以直接改

v1.9.21 里坐标是一行**只读**读数，想改只能重新取点。手填解决的是"我知道那个点的数字"
（从设计稿、从别的工具、从日志里抄一个坐标），取点窗口解决的是"我知道那个点在哪" —— 两件事。

- 编辑面板换成 `X` / `Y` 两个输入框，**回车**或**点到别处**生效（不是逐字符写回：
  边打字边写回会把光标从框里抢走，`007` 会当场变成 `7`）；
- 输入不合法（空、只有负号、`12.5`、`1,234`）一律**一个字都不改**，只把两格恢复成原值 ——
  敲了一半时点不能先跳到 `(新X, 旧Y)`；
- 超范围钳到 ±1,000,000（远大于任何真实桌面，只挡天文数字）；负数照填（副屏在主屏左边）；
- 手填后按**当前**桌面尺寸记账：以后换分辨率 / 插拔副屏，播放时仍按比例落到同一处。

**这里有个必须避开的坑**：编辑框失焦会提交一次，而"点开另一步"就是最典型的失焦场景 ——
用户根本没想改任何坐标。如果那次提交照写不误，就会把这一步**原本的记录几何**换成当前桌面，
换过分辨率的老点本该"按比例搬过去"，被换成当前几何之后就变成"照原数字落"，落点直接偏掉。
所以 `MacroPoint.ApplyManual` 在**坐标没变时绝不调用 `Record`**，自检里有一格专门钉这件事。

### ② 侧栏：「宏工作流」挪到「别名替换」下面、「剪贴板」上面

两者都是"一次配置、反复触发"的内容，隔着一行「剪贴板」时要多往下找一行；
剪贴板是随手翻的东西，放它后面更顺手。

XAML 顺序和 `NavOrderForTest` **两处都改**了 —— 只改 XAML 的话，页面还没建出来时的兜底下标
会整体后移一位（v4.5.10 就是这类错，点「宏」高亮跑到「触发键与层」）。自检补了三条：
在别名替换后面、在剪贴板前面、且紧跟别名替换（中间不留页）。

### ③ 插入区：19 颗平铺按钮 → 四组

| 分组 | 按钮 | 为什么这么分 |
| --- | --- | --- |
| **基本输入** | 延迟(毫秒)、随机延迟、文本、按键 按下、按键 抬起 | 录不到的手工补，最常用 |
| **流程控制** | 如果、否则、结束如果、循环、结束循环、等待条件、重试、结束重试 | 成对出现的块紧挨着排，结束标记不会找错 |
| **动作与数据** | 执行动作、设置变量、插入取值、插入子工作流 | 动画、取数据、调别人的工作流 |
| **鼠标定位** | 插入鼠标位置、插入移动步骤 | 这两个都会弹取点窗口，放一起免得点错 |

原来是一整排：眼睛要扫完 19 个才知道有没有「否则」。分组后每组一行标题，找"流程控制"
只在这一组里找。**总高没涨**（604px 宽下四组共 120px，和平铺时一样）—— 分组标题塞进了
原本就空着的左侧 68px 列，不是靠多占一行换来的。

顺带把每颗按钮重复写了 19 遍的 `Padding="11,5" Margin="0,0,8,6"` 收成两条样式
（`InsertButton` / `InsertGroupCaption`）：改间距不用再改 19 处、也不会漏掉一两颗导致行高参差。

### 验证

| 项 | 数字 |
| --- | --- |
| 编译 | 0 警告 0 错误 |
| 全量自检 | **9740 项 0 失败**（v1.9.21 是 9698，本轮 +42；其中 2 项随环境分支浮动，见下） |
| 新增：手填坐标 | 20 格（解析边界 12 格 + 写入语义 4 格 + 界面 4 格） |
| 新增：插入区分组 | 12 格（四组数量 8 + 总数 1 + 提示 1 + 高度预算 2） |
| 新增：侧栏顺序 | 3 格（在别名替换后 / 在剪贴板前 / 紧邻） |
| 离屏渲染 | `--render-diag` 146 张，宏页面构建通过；插入区分组总高实测 120px（604px 宽） |

**关于高度预算那两格**：`--render-diag` 只能告诉我"这一屏能渲染"，看不出"窗口拉到最小高度时
步骤列表还剩几像素"。所以自检里按真实右栏宽度（604px）给 `InsertGroups` 量了一遍 `DesiredSize`，
钉住 120–200px 这个带 —— 布局再涨回去，这一格会先红，而不是等用户把窗口拉小才发现列表没了。

**那 2 项浮动**是既有环境相关分支（中键菜单的桌面空白判定、选区在前台被占时走 Skip），
和本版代码无关：同一份二进制两次跑分别得到 9738 / 9740，两项差在分支条数上，失败数始终是 0。

## v1.9.21 — 「宏」变成「宏工作流」：取值 / 子工作流 / 条件扩展，加上鼠标位置定位与记录（2026-12-13）

这一版是用户提的两件事一起落地：**① 把软件自己的功能接进宏，做成真正的工作流；② 在录制/编辑里增加鼠标位置定位与记录。**
顺带把显示层的「宏」全部改名为「宏工作流 / 工作流」（配置里的身份标识不变，老配置照旧能读）。

### ① 改名：显示层叫「宏工作流」，数据层不动

54 条旧文案连键带值改名（`宏` → `宏工作流`、`录制宏` → `录制工作流`、`播放宏：xxx` → `运行工作流：xxx`…），
`zh-CN.json` 只加一条 `"宏": "宏工作流"` 的**显示覆盖**。

**为什么不改数据结构里的 `Macro` / `Macros` / 动作 id `macro:<id>`**：这些是身份标识，改名等于让所有用户
的绑定、备份、云同步、导入导出全部失配 —— 而用户要求改的是**界面上看到的字**。所以
`ActionCatalog` 的 `category` 保持原文（`DisplayCategory => Loc.T(Category)` 负责显示），
`SelfTest` 里 62 项本地化断言照旧全绿。

### ② 宏 → 工作流：能取环境的值、能调用别的流程、能判更多东西

| 新能力 | 步骤 / 条件 | 说明 |
| --- | --- | --- |
| **取值** | `capture` | 9 个来源：剪贴板、最近选中的文字、剪贴板历史第 N 条、前台窗口标题、前台进程名、资源管理器当前路径、今天日期、当前时间、当前日期时间。取到的东西写进变量，后面用 `{名字}` 引用 |
| **子工作流** | `call` | 播放前**扁平展开**（`MacroCalls.TryExpand`，纯函数）：深度上限 8、循环引用 / 目标不存在 / 子宏配对错误一律**不播并说明原因**，而不是播到一半崩掉 |
| **条件扩展** | `if` / `waitFor` | 新增 `regex`（正则非法判 false + Warn，绝不把异常抛进播放线程）、`fileExists`、`folderExists`、`processRunning`；`CondValue` 支持 `{var}` 展开 |
| **静态检查** | `MacroVars.Audit` | 认得 `capture` 定义的变量，不再把"取值 → 使用"误报成"变量没定义" |
| **时长估算** | `Macro.EstimatedMs` | 对 `call` 递归估算，带 "正在估哪些宏" 的集合挡循环引用（否则点开宏页面直接闪退） |

**宿主接线（这一步不做，取值功能就是"看起来能用、实际永远空着"）**：`AppHost` 把**唯一那个**
`SelectionWatcher` 和剪贴板历史来源交给播放器。播放器自己 new 一个是不行的 —— 第二个低级钩子会把
整条输入链拖住（`SelectionWatcher.Start` 顶部有实测结论）；而它的兜底"主动取词"在 Edge / Chromium 上
拿不到字（UIA 被拒、合成输入被过滤）。

界面补上了此前**只有引擎、没有入口**的两步：插入按钮 + 编辑面板（取值来源下拉直接读
`MacroPlayer.CaptureSources`，不另抄一份清单，免得"能选的"和"播放器认识的"漂开）。

### ③ 鼠标位置定位与记录（用户这次的主诉求）

**交互**：宏页面点「记录鼠标位置」→ 弹出跟随光标的十字准星 → 左键或 Enter 确认、Esc / 右键取消、
方向键微调（Shift = 10 像素）→ 记下这一点的屏幕坐标，插到当前选中步骤**后面**。

**为什么是"300×170 的小窗跟随"而不是"铺满桌面的一张画布"**：铺满整张虚拟桌面时，WPF 只给一个统一
缩放，横跨 100% + 150% 两块屏就会让画在 DIP 里的准星和物理光标错开几十像素 —— 而用户要的正是
"准星底下那一个像素"。小窗永远只在一块屏上，位置用 `SetWindowPos` 按物理像素摆，完全不经过 WPF 的
屏幕坐标换算。另外它**必须吃点击**（左键就是确认键，穿透的话这一下会点开下面那个程序里的东西）、
**必须能拿键盘**（方向键微调、Enter/Esc）—— 这两条与手势轨迹层正好相反。

**数据结构**（存在步骤上，跟着备份 / 同步 / 导入导出一起走）：

```json
{ "Kind": "pointClick", "X": 1234, "Y": 566,
  "ScreenX": 0, "ScreenY": 0, "ScreenW": 2560, "ScreenH": 1440,
  "PointAction": "left", "PointNote": "登录 — Chrome" }
```

- `X/Y`：**记录那一刻的屏幕绝对坐标**（虚拟桌面坐标，副屏在主屏左边时为负）。
  存屏幕坐标而不是"相对某个窗口"：窗口会动、会被重建，相对坐标反而更容易飘。
- `ScreenX/Y/W/H`：记录时的虚拟桌面几何，**只**用于"后来换了分辨率 / 插拔了副屏"时换算。
  缺失（老配置）时按"未知"处理 —— 原样使用，绝不瞎缩放。
- `PointAction`：`left` / `right` / `middle` / `double`（`pointMove` 不用）。空串兜底成左键。
- `PointNote`：只用于列表显示，播放不读它。

**怎么与后续模拟动作绑定执行**：`Kind` 决定"只移过去"还是"按一下"，`PointAction` 决定按哪个键。
播放时 `MacroPoint.Resolve` 先按"记录几何 → 当前几何"把点搬到今天这张桌面上（几何没变就是原样返回，
不引入任何浮点漂移），再由 `InputSender.ClickAtScreen` 发 `MOUSEEVENTF_MOVE|ABSOLUTE|VIRTUALDESK`
+ 按下 + 抬起 —— **三条事件共用同一份坐标**（这是 v1.7.114 那条"划完手势鼠标失灵"的教训：
两条各自取当前光标，贴边点会让抬起落到另一个窗口上）。双击就是同一个左键点两下（间隔 80ms，落点相同）。

**失败算失败**：取不到桌面几何、UIPI 拦注入（目标程序是管理员）都判这一步失败，**交给最近的重试块** ——
静默跳过会让后面的步骤点在一堆错误的位置上。

### 验证

| 项 | 结果 |
| --- | --- |
| `dotnet build`（Release） | **0 警告 0 错误** |
| 全量自检 | **9696 项 0 失败**（按设计跳过 1 项） |
| `--only=Macro` | 601 项 0 失败 |
| `--only=Localization` | 62 项 0 失败（新文案全部有英文译文，占位符/换行数逐条对齐） |
| `--only=Ui` | 124 项 0 失败 |
| `--render-diag` | 146 张页面图全部渲染成功（宏页面的新面板没有缺失资源） |
| `--point-probe`（**新增**，真机） | **9 点全过**，误差 0~1 像素，跑完还原光标 |

**为什么还要一个真机探针**：自检里的坐标断言全部拦在 `InputSender.MouseAtForTest` 之前，它能证明
"我们打算落到哪个像素"，但证明不了**系统真的把光标放到了那里**。真正会翻车的是那一层：
`VIRTUALDESK` 忘了带（副屏整块落回主屏）、归一化用了 `W` 而不是 `W-1`（最右一列差 1 像素）、
高 DPI 下把 DIP 当成物理像素。现在 `--point-probe` 真的移动九处（四角、中心、四分之一、四角内缩 1 像素）
再读回来比对，本机（3840×2160）9/9 通过。它只移动、不按键 —— 点击与移动共用同一份坐标和同一组标志位，
而真点一下会点到桌面上的任意东西，不能作为自动化验收。

顺带修掉一个"诊断跑不完"的坑：`CliOutput.Report` 的第三步是模态弹窗，从命令行调用时进程会挂在那里等人
点确定，调用方永远等不到退出码。加了 `showDialog` 参数（默认仍弹，双击运行的场景需要它），探针传 false。

---

## v1.9.20 — 宏录制去重从「时间窗猜测」升级成「物理事件身份」；钩子假绿、录键误收、宏双击回放一并修（2026-12-13）

### 1.9.19 修好了什么，又留下了什么

1.9.19 用一本**来源无关**的去重账 + 纯函数 `IsDuplicateKey` 修掉了"用户按 `521521`、
录出 `552211552211`"，全量自检 9330 项 0 失败。但判定凭据仍是
**「80ms 时间窗 + 同方向 + 锚点之后没有反向事件」**，本质上还是**猜**。于是留下三条残留风险：

1. **两路真相差 > 80ms 会多记一颗**（极端拥塞、钩子泵卡一拍、界面线程被占住都能做到）；
2. **长按自动重复被折叠**：Windows 的重复速率最快约 31 次/秒（间隔约 32ms），稳稳落进 80ms 窗
   且中间没有反向事件 → 被判成同一颗键的副本，长按只留一颗 down。
   这是**相对 1.9.18 的行为退化**（用户在长按 Enter / 方向键时能直接感觉到）；
3. **去重账只留最近 64 条**，锚点可能被同向洪水挤出窗口。

### 这一版：把去重凭据换成「物理事件身份 + 传输来源」

**① 精确事件编号（消灭残留风险 1）**

`AppHost` 的 Raw Input 分发点本来就有一枚每颗键自增的序号（原来叫 `_rawSilentSeq`，
只给"补喂去重"用）。这一版把它升格成全链路唯一的**物理事件编号** `_rawPacketSeq`，
在探针过滤之后分配，三处投喂带**同一个号**：

| 入口 | 调用 | 带的编号 |
| --- | --- | --- |
| Raw 直录 | `MacroRecorder.RecordRaw(vk, down, pkt)` | `pkt` |
| 引擎 Raw 兜底 | `HotkeyEngine.FeedFromRaw(..., pkt)` → `MacroRecorder.Record` | `pkt` |
| 钩子静默后的补喂重放 | `FeedMissedRawKeys`（`PendingKey.Seq`） | `key.Seq` |

录制器的第一步判定因此变成**精确匹配**：账上存在「同 `PacketId` + 同 vk + 同方向」→ 重复。
**不看时间、不看来源** —— 同一个号就是同一颗键，两路相差 1 秒也只有一颗。
顺带把第三个同类入口也钉住了：以前"补喂重放"会把 Raw 直录已经记过的同一颗键再记一遍。

**② 同源不折叠（消灭残留风险 2，恢复 1.9.18 的行为）**

去重账元素加了一格 `Src`（`Hook` / `RawDirect` / `RawFallback`）。回退判定（拿不到编号的
真钩子那条路）多一条**硬规则**：

> 锚点来源与本次来源**相同** → 一律不折叠。

同一条传输自己连着送两次同向事件，只可能是长按自动重复，必须原样记下来。
只有**来源不同**（同一颗物理键的两条独立传输）才折叠。自检钉死：Raw 直录 30 次自动重复
+ 每次紧跟一颗引擎透传的同 id 副本 → **恰好 30 颗 down**（不是 1 颗，也不是 60 颗）；
钩子路 30 次自动重复 + 每颗都有 Raw 副本 → 同样恰好 30 颗。

**③ 账本按时间裁剪（消灭残留风险 3）**

容量从 64 提到 128，并且 `Remember` 时**先按时间裁剪**（丢掉 `now - Tick > DedupWindowMs * 4`
= 320ms 之前的），再看容量上限。顺序不能反：先砍容量再按时间裁，等于让"这一批新事件"把还在
窗口内的锚点挤出去。容量只是兜底，**真正保证锚点不丢的是时间裁剪**。

**④ 日志加一个不随中文措辞变动的稳定锚**

这两行日志的**中文文案一个字都没改**，只在末尾追加 ASCII 标记：

```
宏录制完成：12 个事件，时长 4123ms，生成 25 步 [macro evt=12 hook=0 raw=12 dedup=0 probe=0]
宏录制结束：录制到 12 个事件（引擎交付 0 / Raw 直录 12），钩子期间累计增加 0 个 [macro end hook=0 raw=12]
```

★ **这是给外部脚本解析的稳定锚**：键名、顺序、分隔符都当成契约维护，
以后改中文文案不会让外部解析静默失效（1.9.19 就把"钩子 / Raw Input 补录"改成了
"引擎交付 / Raw 直录"，靠中文子串做解析的脚本当场全废）。

### ⑤ 钩子「假绿」与「永久放弃」：四个真 bug

现场那份日志里，钩子句柄在链上、泵还活着、每秒还在回应探针，但**一个按键都收不到**——
而旧代码把三种完全不同的状态报成了同一句"钩子正常 / 钩子被摘"。这一版把它们拆开：

| 判决（`HookSilenceVerdict`） | 含义 | 处置 |
| --- | --- | --- |
| `Ok` | 有流量、泵活着 | 什么都不做 |
| `SilentWhileInstalled` | **句柄在链上，系统停止投递**（本次事故就是它） | 计入流量看护、重装，并**单独提示用户**（中英双语） |
| `HandleGone` | 句柄已被摘 | 重装 |
| `PumpStalled` / `PumpExited` | 泵卡死 / 线程已退（`PumpStallLimitMs = 1000`） | 重装；此时 `Rearm` 一万次也没用 |

* `KeyboardHook.Ping` 的原生分支原来只 `return NativeHook.IsActive` —— 事故现场三个条件
  （句柄在 / 泵活 / 9.8 拍每秒）**全部满足**，所以即使修完 Ping 也盖不住那一格；
  现在改成三合一（`IsActive && NativePumpAlive && NativePumpStalledMs ∈ [0,1000]`）。
* 重装额度从"一场会话两次"改成 **每 10 分钟两次**（`HookHealPolicy.MaxHeals = 2`、
  `BudgetWindowMs = 600_000`），并且 `Decide(recording, heals)` 让 **录制中优先于额度**：
  正在录宏时钩子掉了，宁可超额度也要立刻重装（额度是防止反复重装拖慢输入，不是惩罚用户）。
* 提权模式下**不再拉同级中继宿主**：宿主自报也是提升的，既管不了钩子也管不了注入，
  纯空转。日志现在直说「提权模式下不再拉同级中继宿主…注入路线：InProcess」。
  顺带把 `EnsureCaptureSinkHooked()` 提到早退之前 —— 否则提权用户的录键窗按什么键
  都会同时触发热键。

### ⑥ 录键窗口只认「手按的键」

自检里那条「右键之后再收到无名字的键」忽然变成 `ctrl+alt+5`：不是 flake，是并行脚本用
`SendInput` 敲 `5 2 1 5 2 1`，`0x35`（=5）经 Raw Input 灌进了录键窗口 —— 和 1.9.18
「凭空多出 F24」是同一个洞：**窗口看不出这颗键是谁按的**。

新增 `Core/Input/CaptureKeyFilter`（纯函数，四判决 `Accept / NoKey / SelfTestProbe / Injected`），
三处发送端全部收口：

* `KeyCaptureSink.Push(vk, down, physical, injected)` 在**出口**挡掉，不再靠窗口里 40ms 的
  (vk,方向) 去重 —— 那只能合并"同一颗键投递三次"，挡不住"另一颗键"；
* `KeyCaptureWindow` 自己那条全局低级钩子：`LLKHF_INJECTED`（0x10）命中就不进判定，
  且**照常 `CallNextHookEx`**（不吞别人的键）；
* `AppHost` 的 Raw Input 分发点把真实 `physical` 传下去（远程桌面 `ROOT\RDP_*` 仍算物理）。

自检 `TestCaptureKeyHygiene` 17 条：真值表 10 条 + 端到端 spy 7 条（含"注入的键没送到窗口"、
"正当时机的探针 F24 没送到窗口"、"窗口只收到一颗手按的 A"）。

### ⑦ 宏里录的「双击大写键唤 Qbar」，回放唤不出

根因不是配置：**注入的键永远进不了热键判定**。`HotkeyEngine.OnKeyEvent` 对
`injectLevel >= 0` 的事件直接放行不判定，钩子停摆时注入键改走 Raw 兜底、那条路又把
非物理键硬编码成 `injectLevel: 0` 再喂一遍 —— 所以"抬 SendLevel / 打开 AcceptInjectedLevel"
在这类机器上必然无效。

采用的语义：**录的是手势，回放就执行那个手势对应的动作**。

* `MacroGestureReplay`（新）：`DoubleTapWindowMs = 420`（与引擎同一个数，自检把两个数字钉在一起）、
  `MaxTapHoldMs = 420`；`DoubleTapTracker.OnTap` 判定成功即**消费掉这一对**（三击不会算两次）。
* `MacroPlayer`：`keyDown` 记起点、`keyUp` 后判双击，三判据（该键配了动作 / 短按 / 间隔 ≤420ms）
  满足才 `ActionInvoker(action, "")`；**不回注按键**（那两击本来就已按宏注入了，再注等于改用户的宏）；
  查询抛异常只 `Swallow`，动作返回 false 只 Warn，都不算宏失败。
* `HotkeyEngine.DoubleTapActionOf(vk)`：纯只读访问器，顺序与引擎一致 ——
  **触发键自带的双击优先**（复用 `FindTrigger`，停用的触发键同样不算），没有再查通用手势表。
* 记账每**场**播放一份、每**轮**再 `Clear()` 一次：否则 Repeat>1 的宏"末尾一刀、开篇一刀"
  会被跨轮配成双击，平白多开一次面板。

自检 `TestMacroReplayDoubleTap` 46 条：真值表 9 条 + 常量 3 条 + 访问器 7 条 +
集成（脚本化时钟，间隔 150ms→1 次 / 600ms→0 次 / 单击→0 次 / 长按→0 次 / 注入数一颗不多）+
负向 4 条 + 异常 2 条 + 跨轮 2 条 + 录制侧回归 3 条。

### 确定性自检（不熬夜）

`MacroRecorder.NowMs` 抽成一个可替换的时钟委托，自检把它换成脚本化计数器，于是：

* 同一颗键的两条传输相差 **0 / 80 / 300 / 1000 / 5000ms** → 全部只记 1 颗（**没有一次 `Thread.Sleep`**）；
* 长按自动重复、三源重叠、反向骨架、真连按、账本裁剪、探针护栏逐格钉死
  （新增 `TestMacroDedupExactIdentity`；本版收尾时全量 **9509 项 0 失败、按设计跳过 1 项**，
  `--only=Macro` 417 项、`--only=MacroReplayDoubleTap` 51 项、`--only=HookHygiene` 50 项）。

### 还剩什么（诚实说明）

**真低级钩子与 Raw 两条传输之间没有共享事件编号。** 钩子回调拿不到 `WM_INPUT` 的序号，
`packetId` 只能是 0，所以「钩子先到、Raw 随后」这种情况仍然靠**回退判定**：
80ms 时间窗 + 来源不同 + 锚点之后没有反向事件。实测这两条传输相差 **1~2ms**
（同一个物理中断被两条链各取一次），80ms 有三个数量级的余量 —— 但它终究还是"判"，不是"认"。

要真正消灭这条尾巴，得让 iphook 把 `WM_INPUT` 的序号回填到钩子事件上（原生层改动，
本次不动 Rust），届时 `packetId` 在钩子那条路也能非 0，`DedupWindowMs` 就可以彻底退役。

另有一条实测碰不到的边界：精确匹配依赖"两条传输之间没有别的键把这条记录挤掉"。
记录 320ms 后按时间裁剪，所以"两路相差 > 320ms 且中间还夹了别的按键"仍会多记一颗。
真实场景里两路相差 1~2ms，这个组合不存在；写在这里是为了下次有人拿极端值来问时不用重新推。

## v1.9.19 — 宏录制每个键被记两遍：两条投喂路径互不相识，去重只能按物理按键做（2026-12-13）

### 现场

用户只按了 `5 2 1 5 2 1`，录出来是 `55 22 11 55 22 11` —— **每个键都被记了两遍**。

他导出的明文日志（`ip-log-export.txt`）里，2026-12-13 16:07:48 那次录制逐行如下：

```
16:07:49.352 [INFO] 宏录制（Raw Input 补录）：vk=0x14 down=True
16:07:49.352 [INFO] 宏录制：vk=0x14 down=True
16:07:54.658 [INFO] 宏录制结束：录制到 34 个事件（钩子 18 / Raw Input 补录 16），钩子期间累计增加 0 个
```

三件事只在这两行里就看得清：

1. **同一毫秒**（`.352` 与 `.352`）、**同一个键**（`vk=0x14`）、**同一个方向**（`down=True`）被记了两次；
   另一处 16:07:36.019 的 `vk=0x14 down=False` 也是成对两条。
2. 结束行里 **34 = 18 + 16**：两路几乎平分了整场录制。这不是"漏录后补录"，是**同一个按键被两条路各录了一遍**。
3. 「钩子期间累计增加 0 个」—— 现场那一整场钩子**没有在投递**（这正是 1.9.18 修的那条线：
   钩子被摘/静默时由 Raw Input 兜底），于是兜底这条路把每一颗键都又投了一遍。

### 根因：两条投喂路径互不知道对方记过什么，而 `Record` 从不做去重

宏录制器有**两个入口**，各自独立：

1. `AppHost` 的 `_deviceTracker.KeyObserved` → `MacroRecorder.RecordRaw(vk, down)`（Raw 直录）；
2. `HotkeyEngine.OnKeyEventCore`（`HotkeyEngine.KeyEvents.cs:282`）→ `MacroRecorder.Record(vk, down)`。

关键在 ② 的**上游既可能是真低级钩子，也可能是 `FeedFromRaw` 喂进来的 Raw 键** ——
录制宏时前台就是本程序（宏页面），`HotkeyEngine.cs:1353-1366` 的
「自家窗口在前台而钩子不计数」分支会打开 `RawFallbackActive`，把所有 Raw 键喂给引擎。
于是同一颗物理按键：Raw 直录一次 + 引擎（Raw 兜底）再录一次 = **两遍**。

而 `MacroRecorder.Record` 从设计上就**从不做去重**（`git diff` 可见改前也是如此），
只有 `RecordRaw` 会拿 `_hookRecent` 去查 —— 而钩子没在投递时 `_hookRecent` 是空的，
**等于没去重**。这不是 1.9.18 引入的：它是长期潜伏的，只是这次被"钩子不投递 + 兜底生效 + 用户录宏"
这个组合稳定暴露出来（此前钩子正常时两路只有一路有货，看不出问题）。

### 改法

1. **去重账改成来源无关**（`MacroRecorder`）：删掉只服务单侧的 `_hookRecent`，
   改成**一个** `_recent`，`Record` 与 `RecordRaw` **都先查它、都往里写**。
   只写**真的记下来**的那条（被跳过的不进账，否则后面的真按键会被"连坐"）。
2. **判定抽成纯静态函数** `internal static bool IsDuplicateKey(recent, vk, down, now, windowMs)`：
   · 从**最新**往回找第一条"同 vk、同方向、落在窗内"的记录当锚点，找不到 → 不是重复；
   · 锚点**之后**出现过**同 vk 的反方向**事件 → 那是**新的一次按下**，必须记；
   · 锚点之后没有反向事件 → 同一颗按键被两路各投一次 → 跳过。

   这条"还要看中间有没有反方向"是必须的：只按"同 vk + 同方向 + 80ms 内"判重会**误杀真连按**
   （`l l`、`00` 这类双击的 down 间隔实测只有 40~70ms，全落在窗内）。
   锚点必须取**最新**那条而不是任意一条：三路重叠时账上会有 `down / up / down` 再加一份 `down` 副本，
   取最早那条会看到它后面的 `up`，把真正的副本误判成新按键。
3. **计数语义不变**：哪条路先记上就算哪条路（`HookEventCount` / `RawEventCount`）；
   被跳过的那条**不计数、不写 `_events`、不抛 `Recorded`**。
   新增 `DedupSkippedCount`，录制结束时打在「宏录制完成」那行（`，跳过 N 次重复投喂`）——
   现场以后再出现这类反馈，这个数字就是**正向证据**（两路都在投、第二路全被跳过）；
   它反而是 0 才可疑（只剩一路在投，或去重没走到）。
4. **探针过滤一处未动**（`DropSelfTest`）：两个入口仍然都**先**判探针、**再**判重复，
   日志仍在**锁外**打（钩子线程里做 IO 超 300ms 会被系统摘钩，这规矩 1.9.18 刚立）。
   探针走的是 `return`，所以它**不进** `DedupSkippedCount` 的账。
5. **日志标签改诚实**（`MacrosView.xaml.cs:284`）：`（钩子 N / Raw Input 补录 M）`
   → `（引擎交付 N / Raw 直录 M）`。第一格的上游不一定是钩子（可能是 Raw 兜底），
   写着"钩子"会把定位方向带偏 —— 现场那对同毫秒的事件就很容易被误读成"钩子记了两次"。
   同行后半句「钩子期间累计增加 …」一个字未动。

### 验证

- 编译（`dotnet build src/InputPlus/InputPlus.csproj`）：**0 警告 0 错误**。
- 全量 `--selftest`：**9330 项通过、0 失败**（退出码 0；1.9.18 是 9294，本次净增 36 条断言）。
- 子集：`--only=Macro` rc=0（13 个用例方法 / 296 项）、`--only=SelfTestProbe` rc=0（1 / 24 项）、
  `--only=HookPump` rc=0（1 / 16 项）、`--only=Hook` rc=0（4 / 37 项）。
- 新增用例 `TestMacroDedupTwoSources`（36 条断言，全部确定性调用，不需要真实按键）：
  · **现场复现**：`RecordRaw(0x14,true)` 紧接 `Record(0x14,true)`（同一毫秒）→ 1 个事件、
    `RawEventCount=1`、`HookEventCount=0`、只抛 1 次实时事件、`DedupSkippedCount=1`；
  · **反向顺序**：`Record` 先、`RecordRaw` 后 → 仍然 1 个事件（1.9.18 之前唯一能去重的方向，不许回归）；
  · **三源重叠**：`Record + RecordRaw + Record` → 1 个事件、两次重复都记账；
  · **真连按不许误杀**：`down@0, up@40, down@40, up@80`（全部落在 80ms 窗内）→ **4 个事件**，
    且 down 两次、up 两次（纯函数真值表 + 真实入口各验一遍）；
  · **同向第三颗 + 同毫秒副本** → 3 个事件（只去掉副本）；
  · **超出窗口**：`down@0` 然后 `down@120`（中间无 up）→ 2 个事件（边界钉死：80ms 命中、81ms 不命中）；
  · **副本不进去重账**：`down, down(副本), up, down` → 3 个事件（松开后再按的那颗不会被连坐）；
  · **回归护栏**：探针 0x87（`NoteSelfTestTap` 之后）两个入口都被滤、`EventCount` 不涨、
    不计数、不进 `DedupSkippedCount`。
- 发布产物：`dist/1.9.19`（单文件、非自包含、win-x64），`FileVersion=1.9.19`。

### 残留风险（说清楚，别假装没有）

- **`IsDuplicateKey` 的窗口边界是 80ms，仍然是"猜"**：现场两遍是**同毫秒**，80ms 有 4~5 倍余量；
  但两路真差 > 80ms（极端拥塞、钩子泵卡一拍）时仍会重复记一次 —— 这个方向是"漏杀"，
  症状是"偶尔某颗键还是两遍"，可用 `DedupSkippedCount` 与结束行里的两格计数继续收敛。
- **按住键的自动重复会被折叠**：Windows 最快重复率约 31 次/秒（间隔 ~32ms），落进 80ms 窗
  且中间**没有**反方向事件 → 被判为重复跳过。1.9.18 之前这些重复是照录的（而且两条路都录，
  等于双倍）。宏里只认 `keyDown/keyUp`，重复 down 本来就是噪音，但这是**行为变化**：
  若有人反馈"长按录出来的宏比以前短"，原因在这里（要还原就把窗口收紧到 < 32ms，
  但那会牺牲兜底去重的余量，不建议）。
- **去重账只保留最近 64 条**：> 64 颗同向键在 80ms 内连发时最老的锚点会被挤出，
  可能重复记一颗。每秒 64 颗同向按键在物理上做不到，但写清楚。
- **真实两路并发时序无法在无人值守环境复现**：自检钉住的是判定真值表与计数语义，
  "钩子 + Raw 兜底同时在线"的真实投递顺序要等真机（现场那种安全软件/输入防护环境）复现。
- 日志标签改了（`引擎交付 / Raw 直录`）：如果有外部脚本按老文案
  `（钩子 ` grep 日志，会 grep 不到 —— 仓库内已核，没有这种用法，只有人读。

## v1.9.18 — 录制里凭空多出的 F24 和「永远修不回来的钩子」：一个是我们自己的探针，一个是泵线程死了没人补（2026-12-14）

### 现场

用户两句话，同一台机器、同一次录制：

> 我在录制宏的时候没有按 f24 这个按键，结果录制里面却出现了 f24 按键；其次就是在录制过程当中键盘钩子也掉了。

app.log 里这两件事是同一个时间窗里的两段：

```
13:50:50.322 [WARN] 钩子自检失败，且 Raw Input 收到 30 个按键而钩子 0 个：钩子确实被摘掉了
13:50:54.577 [INFO] 宏录制开始：钩子=正常，钩子响应=正常，引擎=启用，已挂到引擎=是，钩子累计收到=310
13:50:55.324 [INFO] 宏录制（Raw Input 补录）：vk=0x87 down=True      ← 用户没按 F24
13:50:55.741 [INFO] 宏录制（Raw Input 补录）：vk=0x14 down=True      ← 用户真正按的 Caps
13:51:03.721 [INFO] 宏录制结束：录制到 62 个事件（钩子 28 / Raw Input 补录 34），钩子期间累计增加 0 个
13:51:08 … 13:52:08  每 10 秒重复「钩子自检失败 → 正在重装 → 重装后仍然失败」，连到第 9 次
```

### 根因一：那颗 F24 是我们自己的自检探针 —— 钩子认得它，Raw Input 不认得

- 钩子探针（`InputSender.TapUntagged`）固定敲一颗 **F24（0x87）** 来验"钩子还在不在链上"，
  注入时带 `LevelSelfTest` 标记，`HotkeyEngine.OnKeyEvent` 认出它直接放行 —— 不进判定、不进录制。
- 但 **Raw Input 拿不到 `dwExtraInfo`**，任何标记都认不出。而这次录制正好处在
  "钩子被摘、完全靠 Raw Input 补录"的状态 —— 于是 13:50:55.324 那颗探针 F24 被当成用户按键录进了宏。
- 时间点对得上：13:50:50 第一次探针失败把复查间隔改成了 5 秒，13:50:55 那一轮正好落在录制开始 0.75 秒后。

同一个漏点还有三个受害者（不是只有录制）：Raw Input 的唯一分发点会把探针喂给
**按键捕获**（用户点「按下要发送的键」时赶上探针，F24 会被当成他按的键**写进配置**）、
会话级选区监听，以及 `_rawKeyCount`（钩子健康判据 —— 探针自己每轮灌 2 颗进去，
让"Raw Input 有、钩子没有"更容易成立，等于用探针自证钩子坏了）。

### 根因二：钩子没死，死的是「消费端」

- 原生模式（iphook.dll）下事件由 `KeyboardHook.StartNativePump()` 的**泵线程**消费，
  `_keyEvents` 在那个线程里自增。
- 所有"是否正常"的判据都在别处：`IsRunning` 只看 `_running + NativeHook.IsActive`，
  `HookInstalled` 只看 `IsActive`。**泵线程死了这两条都还是 true** ——
  日志里"句柄非零=True、线程=存活、探活=有响应、最长回调=0ms"就是这个假绿。
- 两条自愈路径（内置看门狗 `StartWatchdog`、`RestartCore` 的原生分支）都只调 `NativeHook.Rearm()`：
  那是让 iphook 在**它自己的线程**里"卸了再装"，修的是**钩子链**，**从不重建 C# 的泵线程**。
  泵一死，探针永远失败、每轮重装都白做 → 每 10 秒一轮"失败 → 重装 → 仍失败"，只能重启进程。
- 录制会放大它：开始录制前的 `IsHookAlive` 也是假绿（界面显示"钩子=正常"，实际一个键都收不到），
  而探针每轮的重装会在录制过程中反复 `ResetTriggerState("钩子重装")`，把键序和吞键状态打断。

### 改法

1. **探针注入记账**（`InputSender`）：`TapUntagged` 在注入**前**记一笔 `(vk, TickCount64)`，抬起前再刷一次；
   新增 `IsSelfTestEcho(vk, windowMs = 200)`（`Volatile`/`Interlocked` 无锁；`DryRun` 不留账）。
   窗口 200ms 盖得住 down→up 那 12ms 和排队延迟，又不会挡住用户真按 F24。
2. **四处一起挡**：Raw Input 的唯一分发点（`AppHost` 的 `_deviceTracker.KeyObserved`）入口先判一次就 `return`
   —— 宏录制补录、按键捕获、选区监听、`_rawKeyCount` 一次全干净；
   `MacroRecorder.Record` / `RecordRaw` 里再挡一次（纵深防御），被滤掉时不进 `_events`、不计数、不抛 `Recorded`，
   首次滤掉记一条日志，录制结束时在"宏录制完成"那行报出总共滤掉几颗。
3. **录制期间不探针、不重装**（`ProbeHookOnce`）：录制中直接跳过，复查排到 15/30 秒后；
   录制结束（`SetMacroRecorder(null)`）复位到 60 秒一轮。这段窗口本来就不需要探针 ——
   钩子没收到而 Raw Input 收到了，`CheckHookTraffic` 照样会发现。
4. **泵线程不许被异常带走**：泵循环整体 try/catch（任何异常只记日志 + 睡 10ms 继续），
   起泵防重入（两条泵同时 drain 同一个环形队列会丢事件、down/up 乱序），退出时写一条带计数的日志。
5. **泵死了只重建泵**：新增 `KeyboardHook.NativePumpAlive / NativePumpBeats / NativePumpStalledMs / EnsureNativePump`；
   看门狗与 `RestartCore` 的原生分支都"先补泵、补过就不 Rearm"（消费端的问题，重装钩子只会白造一次空窗）。
6. **探针分清四种坏法**：新增纯函数 `HookPumpPolicy.Judge`，用探针窗口内三个增量定案 ——
   原生事件数（`NativeHook.EventCount()`）、C# 交付数（`KeyEventCount`）、泵心跳。
   · 原生有 / C# 无 / 心跳在动 → 消费滞后，只记日志；
   · 原生有 / C# 无 / 心跳不动 / 线程还在 → 泵卡死，**不能重建**（会两条泵抢队列），把 `StuckVk` 报出来；
   · 原生有 / C# 无 / 线程已退 → **只重建泵**；
   · 原生也没有 → 钩子真被摘，照旧重装。
7. **失败退避**：连续 3 次以上把复查间隔从 10 秒退到 60 秒 —— 现场那 9 轮每轮都在钩子链上白造一次空窗。
8. **诊断可读**：开始录制那行日志加了"泵=正常/已停"与原生计数；泵循环里也给"回调进行中"打点，
   于是 `HookCallbackStuckMs / HookStuckVk` 在原生模式下终于有意义（以前恒 0，是另一个假绿）。
9. **录制期间也不重装钩子**（`CheckHookTraffic`）：第 3 条只守住了探针那条路，流量巡检这条漏了 ——
   而用户遇到的组合恰恰是"钩子 0 事件 + Raw Input 收到 30 个键"，于是录到一半被拉去 `RestartHook()`：
   钩子链空一次，`ResetTriggerState("钩子重装")` 还把正在录的键序打断（宏里多一步/少一步，事后查不出原因）。
   现在录制中只 `_reinstallPending = true` 并记**一条** Warn（不刷屏），**不消耗 `_hookHeals`**（挂起这段不算自愈机会）；
   录制结束（`SetMacroRecorder(null)`）先复位探针节奏、再补做那次重装并记一条 Info ——
   "录制期间不探针、不重装（结束后补做）"这句话到这一条才算真的兑现。
10. **起泵的返回值不再误报**（`StartNativePump`）：抢不到单飞闸时不再直接返回，改成**有界等待**
    最多 50ms、每 5ms 看一次真实 `IsAlive`。以前另一条线程"已 `new Thread` 但还没 `Start()`"的窗口里
    会被判成"没能重建"，调用方白白去 `NativeHook.Rearm()`（多一次钩子链空窗），探针还把这一轮
    从"立即复验"退到 30 秒后。日志随之改成只在"等待后仍未起活"时才说"没能重建"。
11. **`_nativePump` 加 `volatile`**：这条字段被装钩子的线程写、被看门狗线程和探针线程读。
    不加会长期看到旧值 —— "活着被判成死了 → 再起一条抢同一个环形队列（丢事件、down/up 乱序）"，
    或者反过来"死了却一直当成活着、永远不修"。
12. **热键真的没了就说出来**（`ProbeHookOnce` 里两条提前 `return` 的分支）：泵卡死、重建泵失败
    以前都在 `_degradedNotified` 那段 Toast 之前 return，用户面对的是"热键全没了"却一句提示都没有。
    现在两条都走同一条提示出口，且**三条分支共用同一句文案**
    （不再多一条没有英文译文的串，也顺手消掉了"重启程序恢复…重启程序可恢复"这种自重复；
    泵卡死的细节——心跳停了多久、卡在哪个 vk——本来就在紧邻的那条日志里）。
13. **补做那次重装也要守两道刹车，而且不能在界面线程上跑**：
    · 刹车一：补做后同样更新 `_lastHookRestartMs`（30 秒限频）—— 否则补做完 3~6 秒后流量巡检
      若仍判"钩子漏键"会**立刻**再装一次，正是这个限频要防的"连着重装 = 每分钟固定漏几次"；
    · 刹车二：补做同样 `_hookHeals++` —— 否则"一场会话最多两次"对"边录边坏"的用户失效（录 10 次重装 10 次）。
      记账刻意放在真正动手**之后**，try 里失败不算一次成功；
    · 线程：`SetMacroRecorder(null)` 在界面线程上，而 `RestartHook` 走到
      "钩子线程已死 → `Stop()` → 等 800ms → `Start()`"时最坏近 3 秒 —— 界面线程在这卡住，
      用户点了"停止录制"窗口就没反应。所以只把"动手重装"这段丢进 `Task.Run`，
      标志位（`_reinstallPending` / `_reinstallDeferredLogged`）的清除仍留在界面线程同步做，
      免得后台还没被调度时流量巡检又判一次、重复挂起。

### 验证

- 编译 0 警告 0 错误（新增代码没有引入新警告）。
- 全量 `--selftest`：**9294 项通过、0 失败**（退出码 0）。
- 新增两组用例逐格钉住本次行为：
  · `TestMacroSelfTestProbeHidden`（19 条）：探针窗口内 `RecordRaw` 返回 false 且 `EventCount/RawEventCount/HookEventCount`
    都不动、不抛实时事件；`Record` 那条路同样漏不进；**换 vk（0x88）一样挡**、**窗口挪到 5 秒前真按 F24 仍照录**、
    **账清掉之后照录** —— 证明没有把 F24 这个键写死挡掉。
  · `TestHookPumpVerdict`（11 条）：`HookPumpPolicy.Judge` 的真值表六格 + 非原生模式下泵判据必须是中性值
    （否则 C# 钩子模式会误报"泵停了"）。
- 发布产物：`dist/1.9.18`（单文件、非自包含、win-x64）。

### 残留风险（说清楚，别假装没有）

- **真实钩子回调没法在无人值守环境里验**：这次修的是"泵死了能自愈"，而重现它需要一条真被卡死/退出的原生泵线程。
  自检只能钉住纯判据（`HookPumpPolicy`）与"探针不进录制"，`EnsureNativePump` 之后事件能否立刻恢复
  要等真机复现（现场那种安全软件/输入防护环境）。
- 泵线程**卡死**（`IsAlive=true` + 心跳停）这条我们只报不修：重建会让两条线程抢同一个环形队列，
  比现在更糟。真遇到只能提示用户重启 —— 但至少日志里会写清是"卡在哪个 vk 上"。
- `IsSelfTestEcho` 的 200ms 窗口理论上会滤掉"探针刚跑完、用户正好按 F24"：F24 不在任何实体键盘上，
  实际影响为零；将来若要支持 F24 当热键，记得把窗口收紧到 50ms 以内。

## v1.9.17 — 亮度横条和音量横条终于是同一个配方：错的不是数值，是拿错了整套材质（2026-12-13）

### 现场

v1.9.16 给亮度横条做了自制磨砂（抓屏 → 高斯 → 叠一层亮度层），当时的依据是
`ThinAcrylic.cs` 里那组常量：亮色压白 0.44、暗色压黑 0.64。用户看到实机后立刻反馈：

> 当前亮度横条背景颜色跟 Windows 十一系统的音量横条背景颜色，准确来说是透明度不一致啊，要搞得一致。

### 根因：`0.44 / 0.64` 是「薄亚克力」，而音量横条用的是「瞬态浮出层」

`ThinAcrylic.cs` 文件头写明来源是 Files 的 `SetThinAcrylicBackdropProperties()`，
那组数（TintColor #D3D3D3、TintOpacity 0、**TintLuminosityOpacity 0.44 / 0.64**）
是 **Thin Acrylic**，用途是**应用内导航栏** —— 它天生就该透，好让内容透上来。

而 Windows 自己的浮出层（音量横条、亮度横条、右键菜单）根本不是这套材质。
翻 microsoft-ui-xaml issue #3478「Update acrylic theme resources」里的提案表，
瞬态表面的那支笔刷 `SystemControlTransientBackgroundBrush` 是：

| 主题 | TintColor | TintOpacity | TintLuminosityOpacity | FallbackColor |
|---|---|---|---|---|
| 浅 | `#FCFCFC` | 0.00 | **0.85** | `#FCFCFC` |
| 深 | `#2C2C2C` | 0.15 | **0.96** | `#2C2C2C` |

两处偏差叠在一起，所以颜色和透明度同时不对：

1. **底色**：我们压的是**纯白 / 纯黑**，系统压的是 `#FCFCFC` / `#2C2C2C`（灰）。
2. **浓度**：我们 0.44 / 0.64，系统 0.85 / 0.96 —— 系统浮出层实得多，
   桌面透上来的比例是 15% / 3.4%，不是我们原来的 56% / 36%。

### 改法

- `ThinAcrylic` 新增一组 `Transient*` 常量（褪色层 + 染色层），并给了一个等效 alpha：
  `a = 1 − (1−TintOpacity)(1−TintLuminosityOpacity)` —— 浅 0.85、深 0.966。
  染两层用的是同一个颜色，折成一层不会丢信息。
- `OsdBackdrop` 的亮度层改取这组：颜色 `#FCFCFC` / `#2C2C2C`，浓度 0.85 / 0.966。
- **Qbar 面板不动**：它继续用原来那组薄亚克力。用户认过 Qbar 的样子，
  这次只对亮度横条负责，不顺手改别的面板。

### 量化的变化（自检直接钉住，不是估计）

| | 改前 | 改后 |
|---|---|---|
| 浅色压黑底 | 255×0.44 = **112** | 252×0.85 = **214** |
| 深色压白底 | 255×(1−0.64) = **92** | 255×0.034 + 44×0.966 ≈ **52** |
| 桌面透出比例（浅/深） | 56% / 36% | **15% / 3.4%** |

### 验证

- 编译 0 警告 0 错误。
- 全量 `--selftest`：**9257 项通过、0 失败、1 项按设计跳过**；磨砂那 16 条断言逐条 PASS，
  其中三条专门钉住这次的配方（瞬态常量等于 0.85/0.96+0.15、`#FCFCFC`/`#2C2C2C`、
  以及等效 alpha 折算），不再有"0.44/0.64 这种数字散落在断言里"。
- 顺带把两处"压白底/压黑底"的期望值改成按 **底色×浓度 + 背景×(1−浓度)** 算 ——
  以前亮度层是纯黑纯白才敢那么写，现在底色是灰，旧的算式会直接算错。

## v1.9.15 — 全盘重建里的「writer 被杀」：查到底，是 Windows 原子写撞了「拒绝访问」（2026-12-13）

### 现场

v1.9.14 修好「一按重建就报索引打开失败」之后，全盘重建（扫 `C:\` + `D:\`、撞 25 万文件
上限、一轮约 100 秒）会稳定打印出一段没人能解释的东西：

```
本轮自愈: 26 次 · 最后一次 第 26 次重开+重放成功（重放 187 条）
写入异常: … 首次失败：写入索引失败：写入文档失败：An error occurred in a thread:
          'An index writer was killed.. A worker thread encountered an error (io::Error most likely) or panicked.'
```

三次实跑的自愈次数分别是 26 / 17 / 23 / 21，其中两次还出现了 `（本轮丢条 1）` 和
`（本轮丢条 135）`。同时 `摘要:` 那一行**自相矛盾**：嘴上说「索引已就绪」，括号里却说
「本轮没建完：写入索引失败：…」，而 `state.json` 里的 `Done=true` 其实已经写下去了。

用户的要求是明确的：「碰见问题就必须要全部修好之后你才能跟我说，我要的是一个修好的版本，
而不是你跟我说有问题还没修的版本。」所以这一版不接受「让它自愈顶着」。

### 根因第一层：`writer was killed` 只是症状

这条错误出自 `send_add_documents_batch`：`index_writer_status.is_alive()` 为假就报这一句。
而状态被杀的唯一途径是 `IndexWriterBomb` 被 drop 时没 `defuse()` —— 也就是**索引线程
已经先死了一次**，后面每一批 `add_document` 都只能看到这句症状。

真正的错误被上游**结构性丢掉**了：worker 线程体是 `index_documents(...)?`，`?` 让闭包带着
`Err` 结束、炸弹随之落地；而 `impl Drop for IndexWriter` 里是 `let _ = work.join();` ——
`JoinHandle` 的 `Result` 被丢弃。所以只靠日志**永远不可能**知道它为什么死，这不是"再多打点
日志"能解决的，是通道本身不存在。

### 根因第二层：真实死因是 Windows 的「拒绝访问」

先补一条通道（`third_party/tantivy` 内新增 `LAST_INDEX_WORKER_ERROR`，worker 闭包与 `Drop`
里各记一次，经 `ipidx_last_error` 冒上来），立刻抓到原文：

```
Failed to open file for write: 'IoError { io_error: Os { code: 5, kind: PermissionDenied,
message: "拒绝访问。" }, filepath: "4e5cf531bd6d425eac550c76cbca21d1.store" }'
```

看起来很直白——"某个段文件打不开"。**但这是路径误导**：`ManagedDirectory::open_write` 的
第一件事是 `register_file_as_managed(path)`，它要把 `.managed.json` 整份重写一遍
（同目录建临时文件 → `sync_data` → `rename` 覆盖）。这条路上的 io 错误被上游用
**"我正准备打开的那个段文件"** 包装，于是「重写 `.managed.json` 失败」被说成了
「`xxx.store` 打不开」。

判定依据四条：

1. **失败的文件名每轮都不一样**：`.pos`、`.fast`、`.store`、历史日志里还有 `.fieldnorm`，
   分属建段序列的不同位置。`create_new` 开一个**全新随机 UUID 名**被别人占住是解释不通的；
   而 `rename` 覆盖一个**每建一个段文件就要重写一次**的文件，是 Windows 上经典的
   `ERROR_ACCESS_DENIED(5)` 场景。
2. **频率对得上**：一轮约 1140 次这种重写（160~200 个段 × 6 个组件），实测失败
   17~26 次 ≈ 1.5~2%，是罕见竞态，不是确定性 bug。
3. **对照组**：在同一目录用 `CREATE_NEW` 连建 5000 个段文件命名的新文件，**5000/5000 全成**。
   所以"这个目录不让写"式的 ACL 一票否决不成立，必须是"替换已存在文件"那条路。
4. 外部是谁最可能是**实时防护**：它会在文件刚写出的一刻打开看一眼，只要那次打开没带
   `FILE_SHARE_DELETE`，`rename` 覆盖就会拿到 `拒绝访问。`。这一点没有也不需要在代码里
   去"证明是谁"，因为**修法本来就不该依赖外部行为**。

### 做法（全部自己扛下来，不推给用户加白名单）

1. **tantivy 的原子写做有界重试**（`mmap_directory/mod.rs` 的 `atomic_write`）：
   8 次尝试、退避 15/30/60/120/240/480/960 ms（合计约 1.9 s），**只**重试
   `PermissionDenied` / `Os error 5` / `Os error 32`（`ERROR_SHARING_VIOLATION`）。
   磁盘满、只读、路径不存在这类确定性错误立刻返回，不为它们白等。8 次仍失败就**原样返回
   Err** —— C# 那边的「关掉 → 换 writer → 整份重放」兜底行为一个字没变。
   一处覆盖两条路径：`.managed.json`（杀死索引线程的那条）与 `meta.json`
   （历史日志里 `commit 失败：… PermissionDenied` 那条）都走这个函数。
2. **把死因留下来**：worker 闭包与 `Drop for IndexWriter` 都不再丢弃 `Err`，`ipidx` 侧在
   失败时把底层原因拼进错误原文（`（索引线程底层原因：…）`）。这是永久能力，不是一次性调试。
3. **修掉路径误导**（`managed_directory.rs` / `segment_updater.rs`）：失败原文里现在同时有
   「重写 `.managed.json` 失败（正在打开 `xxx.pos`）」和「原子写 … 重试 8 次后仍失败」，
   `meta.json` 那条单列成「commit 期重写 meta.json 失败」。下次再出事，能一眼看出哪一步。
4. **叙述分流：自愈 ≠ 失败**。新增 `WriteFaultIsRealLoss(droppedDocs, phase)`（只看
   **亏没亏**，不看自愈了几次）与 `DescribeWriteFault(...)`：
   - 零丢条 + 已可搜 ⇒ 只许用"自愈 / 已全部重放补回 / 未丢条"，**不许出现**"异常""失败"；
   - 真丢条或失败族 ⇒ "异常"叙述保留，且**丢条数排在"失败"之前**（第一眼看到的是亏了多少）；
   - 健康轮次 / 正在建 ⇒ 返回空串，**不许凭空多一行**。
   失败族是**枚举出来的**（`FailurePhase`），不用"不在可搜族即失败"的补集 —— 否则
   `Building / Rebuilding` 会在报告里变成「本轮写入失败（正在建立索引）」。
5. **`摘要:` 不再自相矛盾**：`DescribeSummary(...)` 抽成纯函数，`（本轮没建完：X）`
   只给真丢条 / 失败族；没丢条且可搜时，撞配额如实写成「索引已达上限」，不许再套"没建完"。
   `摘要:` 里也不许把上千字的原话搬第二遍（09:06 那份报告就是这样涨到 1100 多字的）。
6. **顺手修掉一处独立的真实缺陷**：`AppDialog.IsDark()` 写的是 `Current == Mode.Dark`，
   把「跟随系统 + 系统暗色」判成白天 —— 全项目**六十多个**对话框都从这里取标题栏按钮的
   前景色，判错方向就是浅色字画在浅色标题栏上、几乎看不见。改成走
   `ThemeManager.IsDarkNow`，并把解析抽成纯函数 `ResolveDark(mode, systemDark)`，
   用四条真值表断言钉死 —— 这个组合以前**测不到**（真机自检不能改注册表去构造它），
   所以盲了好几个版本。其余六处 `IsDark` 类判据（`WindowChrome` / `TrayIcon` /
   `ActionPickerWindow` / `FavoriteCaptureWindow` / `TextPromptWindow` / `MainWindow`）
   逐处核对过，都带 System 分支，`AppDialog` 是唯一的漏网。

### 证据：改前 vs 改后（同一台机器、同一份全盘重建、全新隔离目录）

| | 改前（3 轮） | 改后（3 轮） |
|---|---|---|
| `本轮自愈:` | **17 / 23 / 21 次** | **0 / 0 / 0 次（整行不再出现）** |
| 原子写重试 | 无（还没这条） | **13 / 7 / 15 次，全部第 2 次即成功** |
| `（本轮丢条 N）` | 有（另两次实跑 1 / 135） | 无 |
| 文档总数 | 419,341 ×3 | 419,345 / 419,351 / 419,353 |
| 段数 | 190 / 202 / 198 | **160 / 160 / 160** |
| 建索引耗时 | 106,832 / 104,672 / 107,699 ms | **103,368 / 93,497 / 89,398 ms** |

段数从 190~202 掉到 160 是修复的**副作用**：以前每次 writer 被杀、重开，都会在盘上留下
半成品段；自愈归零后它们不再产生。耗时降了十几秒，是因为原来每次自愈都要
「关掉 → 重开 → 整份重放」，26 次加起来是实打实的一截。

### 为什么这不算"碰巧没触发"

改前的自愈 17/23/21 与改后的重试 13/7/15 是**同一量级、同一处**（stderr 里每一行都是
`.managed.json`）、同一轮全盘重建。也就是说：冲突照旧发生，但它被 15 ms 的第一次退避
就吃掉了，再也走不到「索引线程死掉 → 炸弹落地 → 整份重放」那条路。960 ms 那一档一次都
没用到 —— 8 次/1.9 s 是上界，不是常态。

修复后一共实跑了 **5 轮**全盘重建，重试次数分别是 **13 / 7 / 15 / 26 / 17**，
**每一轮全部是第 2 次即成功、全部打在 `.managed.json` 上**，自愈与丢条 5 轮全为 0。
最后一轮（1.9.15 正式产物 + 修复版 `ipidx.dll`）的结果：419,365 条、160 段、
建索引 87,706 ms（枚举 5,951 ms · 写索引 12,285 ms）、最近一次提交 7 ms、重试 17 次。

一个必须说清的副作用：**「自愈 26 次但最后已就绪」这个形态，在生产环境里已经自然复现不出来了**
—— 它被更早的一层吃掉了。所以那一套文案改由自检用 2026-12-13 的现场数字钉死（0 丢条 /
7,284 条重放 / 26 次自愈 / `ReadyCapped` / 有原话），而不是靠真跑。证据的性质变了，这里如实记下。

### 数据安全

- **`RoundIncomplete` 与 `Done=true` 的判据一行没动**。那套保守判定是 2026-12-11 真机
  「本轮丢了 58% 文档却照样写 `Done=true`」换来的，这次一个字都不许碰。
- 原子写重试**不改变语义**：8 次都失败仍然原样抛错，上层照旧自愈；重试成功时重写的是
  **同一份内容**（整段重建临时文件 → 再 rename），不存在"写了一半"的中间态。
- 三轮改后实跑都是 419,34x 条、无丢条、无残段堆积。

### 自检

- `TestQbarWriteFaultNarrative` / `TestQbarWriteFaultLoss`：现场形态（0 丢条 / 7,284 重放 /
  26 次自愈 / `ReadyCapped` / 有原话）⇒ 文案**不含**"异常""失败"且含自愈次数与重放数；
  丢条 135 ⇒ 含 `135` 且 `135` 排在"失败"之前；可搜族与失败族**全枚举扫描**（新增枚举值
  没归类会红）。
- `TestQbarSummaryLine`：`摘要:` 不许"没建完 / 失败 / 异常"，但该保留的
  `250,000`、`本轮自愈: N 次`、`已达上限` 一个都不许少；也不许把整段原话搬进来。
- `TestTheme` 补四条真值表：`(Dark, false)`、(…) 、`(System, true)` = 深、
  `(System, false)` = 浅。
- 新增断言共 150+ 条，`--only=QbarWriteFault` 129 项 / `--only=QbarSummaryLine` 20 项
  全通过；`--selftest` 全量 0 失败。

## v1.9.14 — 「重建索引」不再一按就报「索引打开失败」：先接班，再开门（2026-12-12）

### 现场

用户原话：「我在索引与后端页面点击重建索引按钮就会变成正在建立，之后我也没有看到
进度条呀。而且索引与后端这里直接就会提示索引打开失败。」

### 根因：同一份索引目录，tantivy 只允许一个写入器

`ipidx_open` 内部会 `index.writer_with_options(...)`。抢不到 `.tantivy-writer.lock`
就返回 `IoError(Os { code: 5, PermissionDenied })`，经 FFI 变成返回码 **-6**
（「创建写入器失败」）。Windows 上**同一进程内也不行** —— tantivy 自己的错误原文就写着
"there is already an `IndexWriter` working on this `Directory`, in this process or in a
different process"。

而 `QbarIndex.Worker` 的顺序是「**先** `OpenIndexWithRecovery`（:1728）、**后**
`TantivyApi.Close()`（:1752，且只在 `!reusable` 分支里）」。GUI 里写入器是**常驻**的：
重建与沿用两条路最后都进 `CalibrateLoop`，老 worker 一直攥着 writer，只有 `Stop()`
才关。于是用户点「重建索引」那一刻**必然**已经有一个写入器在手，新 worker 第一跳就撞锁
→ `-6` → `SetPhase(QbarPhase.OpenFailed)` → 界面「索引打开失败」。

### 进度条消失是同一个根因的第二个症状

`ApplyIndexRebuildBar` 的判据是 `Building || Starting`。`-6` 那条路提前 `return` 把
`_starting` 放掉了，条形图立刻折叠 —— 用户看到的就是"按钮文字闪一下『正在建立』，
然后什么都没有，只有一句打开失败"。所以**不是一个独立的 UI 缺陷**，是同一条链的下游。

对照组就在同一份代码里：`ContentIndex.RequestRebuild`（正文索引）2026-12-11 已经修过
完全同型的锁冲突，做法是 Cancel → 等线程退出 → `ContentNative.Close()` → 再清再起。
文件索引这一份漏了。

### 做法

1. **`_liveWorkers` 活体线程计数**（Worker 第一行 `+1`、finally 第一步 `−1`）。
   为什么不能复用现成的两盏灯：`_started` 被 `CancelAndAbandonWorkerSlot` **主动**清成 0，
   它答的是"槽位有没有人占"；`_building` 只在扫描阶段为 1，而老 worker 恰恰是留在
   `CalibrateLoop` 里 —— 那种时候它早就是 0 了，这正是现场的形状。
2. **`RequestRebuildCore` 改成「先接班，再开门」**：取消 → `WaitLiveWorkersExit(3000)`
   → `lock (WriteGate) { TantivyApi.Close(); }` → 才删 `state.json` → 才 `StartCore()`。
   等待有界，**超时也继续**：真卡住的老 worker 只能靠关掉 writer 让它那一跳失败退出，
   在这里 fail-fast 等于把用户这次点击作废。
   `lock (WriteGate)` 本身就把"老 worker 还在提交最后一批"那段时间等掉了。
3. **删 `state.json` 排到"接班"之后**。它是**不可回滚的副作用**，而接班是唯一还可能
   失败的一步。旧顺序「先删再起 worker」一旦在 `-6` 上失败，索引数据一条没少，
   却把「可沿用」这个标记弄丢了 —— 下一次冷启动只能整份清空重扫
   （现场 131 MB / 41 万条）。
4. **`-6` 不再笼统报「索引打开失败」**，改成能照着动作的句子：写明「同一份索引同时只能
   有一个写入器」，给了唯一能动手的两件事（关掉多余进程 / 再点一次），原生原话留在末尾
   给排查用（它包含"到底是谁的锁"这一层信息，翻译掉就没了）。
5. **进度条从点击那一拍就出现**：判据补上 `CurrentPhase == Rebuilding`。
   `SetPhase(Rebuilding)` 在起线程之前，而 `_starting` 要等新线程跑到 `Worker` 第一行 ——
   这中间的窗口以前两盏灯都是 0。`IsIndeterminate = true` 保持不动：`QbarIndex` 里
   没有"总数"这个量，宁可不给百分比，也不造一个永远卡在 37% 的假条。

### 数据安全

这次故障**没有丢任何索引数据**。现场核查：`meta.json` 只引用一个段，
`max_doc = 413,844`（= 250,000 个文件 + 163,844 个目录），`opstamp = 414,713`；
目录里另有一个 `7f0127c4…` 半截残段（`.idx`/`.term`/`.pos`/`.fast`/`.fieldnorm`
全 0 字节，只有 `.store` 13 KB），`meta.json` **没有**引用它，只等着被清理。
唯一代价是 `state.json` 被失败的点击删掉了，那一次冷启动要整份重扫。

### 自检

新增 `SelfTest.Qbar.RebuildOpen.cs`，8 条断言，其中三条是这次的关键：

- `r2: 不关闭就再开必然 -6` —— **根因的可执行证据**。这条如果哪天变成 0，说明
  ipidx / tantivy 的行为变了，整套修法的前提就不成立，该重新论证而不是改小这条断言。
- `dryRun: 自检的重建请求不许关掉真实 writer` —— 钉住 `if (!dryRun)` 守卫。
  守卫一旦被删，一条自检用例就能把用户那份索引的写入器关掉。
- `修复后: 原来必 -6 的第二次打开，经过接班之后必须 == 0` —— 打在
  `QbarIndex.QuiesceWriterForTest()` 上（它只包生产代码那两行，不复制逻辑），
  所以把生产代码里那两行删掉，这条立刻红。

`--selftest --only=QbarRebuildOpen` → 13 通过 / 0 失败；全量 → 0 失败。

## v1.9.13 — 手势名称框跟着轨迹一起分昼夜：同一个系数，不加设置项（2026-12-12）

### 这一版补的是 v1.9.12 漏掉的那一半（先把事实写清楚）

v1.9.12 只做了**轨迹**。名称框那条需求是在同一时刻追发的、没有进那一版的实现，
所以 v1.9.12 的 CHANGELOG 通篇没有一句提到名称框 —— 它诚实地只声明了轨迹这一半。
本版补齐名称框，**两处共用同一个 `DefaultFactor`**（"相同的程度"是编译期保证）。

用户原话（2026-12-12，追发）：「记得手势名称也要一起暗几度，随着白日间模式的切换。
**以相同的程度**。」

### 做法：系数只有一处，名称框不另起一份

- 底色：`ApplyLabelLook` 里解析出 `color` 之后
  `if (ThemeManager.IsDarkNow) color = TrailNightColor.Darken(color);`
  —— 调的是**单参重载**，没有第二参数、没有第二个常量。
  谁要是加一个 `LabelNightFactor`，"相同的程度"就退化成两个人眼对齐的数字。
- 字色：新增 `GestureOverlayWindow.LabelTextBrush()`，
  夜间是 `Darken(Colors.White)`（≈`#C7C7C7`），白天是 `Brushes.White`。
  **全仓只此一份**：`ApplyLabelStyle` 里那行写死的 `Brushes.White` 已换成它，
  没有第二个地方写死白色。
- `executed`（"已执行"那一档，出厂 `#FF5900FF`）走的是同一个 `color` 变量，
  所以它同样被压暗 —— 用户要的是"名称框整体暗几度"，不是"平时那一档暗"。

### 顺序：先压暗、后钳 alpha，不许反

`ApplyLabelLook` 里原来的 `LabelMinBackgroundAlpha = 0x8C`（55% 的不透明度下限）
必须排在压暗**之后**：`Darken` 不动 alpha，所以钳位照样生效；
反过来就是"先把淡色抬到 55% 再压暗"，出厂那颗 19% 的淡黑会被抬成实心黑，
观感全变。自检按生产顺序算期望值，顺序反了会红。

出厂底色 `#00000030` 压不暗（纯黑，L=0 命中 `L <= floor` 原样返回）——
这是**设计内行为**，不是漏压；为它加特判才是错的。

### 一处改动、三块屏同时正确

`ApplyLabelLook` 的三个调用方，`Border.Child` 都是同一个东西：运行时 `LabelBox` 的
子元素是 `LabelText`，"手势设置"页两个预览（`LabelPreviewNormal` /
`LabelPreviewExecuted`）的子元素也是 `TextBlock`。所以只在方法末尾加一句：

```csharp
if (box.Child is TextBlock labelText) labelText.Foreground = LabelTextBrush();
```

真弹出来的框和两档预览就不可能对不上。各自去设 `Foreground` 才是"迟早漏一处"的写法
（投影就漏改过一次，前车之鉴）。XAML 里那两个 `Foreground="White"` 保留作**设计期默认值**
（设计器里看到的样子），旁边补了注释说明运行期会被覆盖。

描边（白 0xCC）/ 投影（8 / 0.5 / -90）/ 圆角（16）**一个字节都没动** ——
它们是"与主色无关的常量"，压暗它们只会把框画糊。设置页那颗取色块也保持日间色。

### 明色下零变化（像素级证据，不是"我看着一样"）

`IsDarkNow == false` 时，名称框的底色 / 字色 / 描边 / 投影与 v1.9.12 **完全一致**。
证据不是断言，是两张出图逐字节相同（同一台机器、同一套默认配置、都是浅色主题）：

| 出图 | v1.9.12 的 SHA-256（前 16 位） | v1.9.13 | 像素 |
| --- | --- | --- | --- |
| `gestures-prefs.png`（含两个名称框预览） | `2ca86b18e8730daa` | `2ca86b18e8730daa` | 完全相同 |
| `gestures-prefs-params.png` | `c65900b54953c596` | `c65900b54953c596` | 完全相同 |
| `gesture-trail-day.png` | `69a8fa27f720b73f` | `69a8fa27f720b73f` | 完全相同 |
| `gesture-trail-night.png` | `f8d12e50334d3a33` | `f8d12e50334d3a33` | 完全相同 |
| `gestures.png` | `f43000f553feb15c` | `f43000f553feb15c` | 完全相同 |

设置页那张尤其关键：它里面就是 `ApplyLabelLook` 画的两个预览，
逐字节相同 = 明色分支一点没被碰到。

### 出图（`--render`，浅色 / 深色同一台机器）

- `gesture-label-day.png` / `gesture-label-night.png` —— 出厂样式（`#00000030` 底）
- `gesture-label-color-day.png` / `gesture-label-color-night.png` —— 临时彩色底
  `#3B82F6`（只改这一轮进程里的一份 style 对象，**不写 settings.json**）；
  这张最能看出"底色也被压暗了"，因为出厂纯黑底压不动
- `gesture-label-078-vs-088.png`、`gesture-trail-078-vs-088.png` —— 0.78 / 0.88 对照
  （0.88 是临时改一个常量重出的，**没有提交**）

实测像素（框内取最高频色，字色取出现次数最多的非底色）：

| 场景 | 框内底色 | 字色 | 实测对比度 |
| --- | --- | --- | --- |
| 明色 · 出厂样式 | `#515151` | `#FFFFFF` | 7.94:1 |
| 暗色 · 出厂样式 | `#0A0A0A` | `#C7C7C7` | 11.71:1 |
| 明色 · 彩色底 `#3B82F6` | `#3B82F6` | `#FFFFFF` | 3.68:1 |
| 暗色 · 彩色底（压暗后 `#0A5DE3`） | `#0A5DE3` | `#C7C7C7` | 3.37:1 |

### 已知取舍：夜间白字压暗之后的对比度

**先说口径**。v1.7.112 那份算式（也是本版之前代码注释里的那个 4.74:1）算的是
"`#8C` 的黑压在纯白窗口上合成 `#737373`"，**不含边框那层投影**。按这个口径
（WCAG 相对亮度，`(L1+0.05)/(L2+0.05)`，`#FFFFFF` 的 L=1.0000、`#737373` 的 L=0.1714、
`#C7C7C7` 的 L=0.5711）：

```
v1.9.12   白字  : (1.0000+0.05)/(0.1714+0.05) = 4.74 : 1
v1.9.13   #C7C7C7: (0.5711+0.05)/(0.1714+0.05) = 2.80 : 1   ← 低于 WCAG 大字号 3:1
```

**但这个口径偏保守。** 名称框的边框挂着 `DropShadowEffect`（8 / 0.5 / ShadowDepth 0），
投影垫在**55% 透明**的底色下面会透上来，出图实测框内是 `#515151` 而不是 `#737373`
（`255 × (1 − 0.5×0.549) × (1 − 0.549) = 83`，与渲染图逐像素吻合）。按框内实测：

```
白字    : (1.0000+0.05)/(0.0873+0.05) = 7.69 : 1
#C7C7C7 : (0.5711+0.05)/(0.0873+0.05) = 4.55 : 1   ← 仍过 4.5:1
```

两个口径都列出来，是因为**用户看的是屏幕上那一块**，那更接近后者；
但"要不要把系数从 0.78 抬到 0.88"这件事该由用户拿图拍板，不由我改：
0.88 那一档字色是 `#E0E0E0`（模型 3.59:1 / 实测 5.83:1），0.70 则是 2.24:1。
**这一版不改系数、不给字偷加阴影**（v1.7.112 明确删过那圈黑晕，24 号字加阴影只会糊）。

### 自检

新增 `SelfTest.Gestures.LabelNight.cs`（31 项）：夜间底色 == `Darken(日间色)`
（逐通道）、色相不动（±1.5°）、alpha 不被改、出厂纯黑底只剩钳到 `0x8C`、
`executed` 那一档同样被压、字色 == `Darken(白)` 且 RGB ≈ 199±2（不写死 `#C7C7C7`）、
**日间逐字节等于 v1.9.12**（彩色底 / `#8C000000` / 纯白字）、两个预览的
`TextBlock.Foreground` == `LabelTextBrush()`、真实 `ShowLabel` 走一遍、
`IsDarkNow` 三值 × 系统外观的真值表 ＋ `DarkForTest` 注入点三态。

`SelfTest.Gestures.TrailNight.cs` 扩了 12 项：`Darken(纯黑)` / `Darken(#101010)` 原样、
`Darken(#FFFFFF)` 的 L == 系数、alpha 全程不变（16 档抽样）、同一输入连调两次逐字节相同、
HSL 往返 8bit 幂等（任一通道误差 ≤1）、`factor=1` 原样返回、`factor=0` 收在下限、
负数钳到 0 不反转。

全量 `--selftest`：**9015 项通过 / 0 项失败**（v1.9.12 是 8979）。

`ThemeManager` 侧把 `Apply()` 里那份同义判断改成复用 `IsDarkNow`
（"跟随系统 + 系统暗色"被漏判过一次，就是因为两处各写一份），
并加了 `internal static bool? DarkForTest` 注入点 —— 自检切明暗只能走它，
不碰 `Current`、更不碰用户的注册表与 `settings.json`。

### 工具侧：`--render` 不许落在真实数据目录上

2026-12-12 我用已安装的二进制出图时忘了设 `INPUTPLUS_DATA`，把用户数据目录里的
`settings.json.bak` 重写了一次（`settings.json` 本身没变）。出图是**工具行为**，
工具误伤用户数据不该靠自觉，所以现在：

- `--render` / `--render-diag` 启动时先判断数据目录：**没被 `INPUTPLUS_DATA` 重定向**，
  或解析后的绝对路径**等于 exe 旁边的 `InputPlus Data`**（含回落到 `%LocalAppData%` 的情形），
  一律 `EXIT=2` 直接退出，不进入正常启动路径；
- 判据用 `Path.GetFullPath` + `TrimEndingDirectorySeparator` 之后的**绝对路径比较**，
  写相对路径、大小写不同、末尾多一个 `\` 都绕不过去；
- 提示三个出口：控制台（挂着才看得见）、数据目录 `logs\render-refused.txt`（明文）、
  日志一条 Warn。**不弹 MessageBox** —— `--render` 是脚本入口，模态框会把流水线挂死。

验证：无环境变量 → `EXIT=2` 且不产出任何图；`INPUTPLUS_DATA` 显式指向真实目录 → `EXIT=2`；
指向隔离目录 → `EXIT=0` 并正常出图。

## v1.9.12 — 手势轨迹分昼夜：白天用你选的颜色，夜间自动压暗几个度（2026-12-12）

### 需求

用户原话：「白天用用户选的颜色；夜间让同一个颜色"深几个度"」。夜间色**不是自选**，
也**不新增设置项** —— 它是同一颗色在暗色外观下的默认自带变形。所以这一版
**没有**动 `GestureOptions`、没有加任何配置键、没有加字段。「手势设置」里那颗色块
和取色器照旧显示日间色：那是用户选的东西，不该在设置页里变形。

### 做法：只压 HSL 的 L，H / S / A 一个都不碰

新文件 `Core/Gestures/TrailNightColor.cs`：

```
L' = Math.Max(L × 0.78, 0.18)
```

- **为什么乘不加减**：`#FFD400` 这类高明度色减 0.1 掉的是观感的一半；
  乘 0.78 才是"暗几个度"的一致步长（暗色系变化小、亮色系变化大，和人眼一致）。
- **为什么死守 alpha**：出厂「未识别」色 `#00000030` 的 19% 就是它的语义
  （"没认出来"的淡灰）。动 alpha 等于改了观感 —— 那是换语义，不是换颜色。
- 四条边界，每条都在自检里钉住（不是注释里的君子协定）：
  `A == 0` 原样返回；`L <= floor`（黑就是黑）**原样返回、绝不提亮**；
  `factor` / `floor` 非有限值（NaN / ∞）原样返回；参数越界钳回 `[0,1]`。
- **绝不提亮是代码不是注释**：`night = Math.Min(Math.Max(L × factor, floor), L)` ——
  最后那个 `Math.Min(..., L)` 就是"只能往下"这条不变量本身。

### 判据：`ThemeManager.IsDarkNow`，不是 `Current == Mode.Dark`

`ThemeManager.Mode` 是三值的（Light / Dark / **System**），`Current` 是**用户选的模式**、
不是解析后的外观 —— 用户选「跟随系统」而系统是暗的时候，`Current == Mode.Dark` 为假，
轨迹就会被当成白天画、夜间色永远不出现。所以新增：

```csharp
public static bool IsDarkNow =>
    Current == Mode.Dark || (Current == Mode.System && IsDarkSystem);
```

与 `Apply()` 里那行 `bool dark = …` 是同一条判据，两边必须同时改。

### 接入点

- `GestureOverlayWindow.NormalColor()`（起手 / 滑动 / 未识别）与 `MainColor()`（认出来之后）
  各自过一遍 `TrailNightColor.Resolve(日间色, ThemeManager.IsDarkNow)`。
- **分键自定义色也一起压暗**：压的是 `TrailColorFrom(...)` 的结果，也就是"这一笔最终该用的
  日间色"—— 统一色与 `ButtonTrailColors` 两个来源自然都照顾到，不必各写一遍。
- **颜色每笔重新解析**：覆盖层是复用的缓存窗（`GestureService.EnsureOverlay`，空闲才 Close），
  颜色如果存进字段，用户切完主题要等窗口被回收才生效。现在的路径是
  `Begin()` / `MarkRecognized()` / `MarkUnrecognized()` / `ShowUnrecognized()` 每次现算，
  切主题后**下一笔**就对。
- **描边 / 阴影的派生一行没动**：白描边在暗背景上就是高光，把它一起压暗只会把线画糊。
  用户要的是"没那么刺眼"，不是"看不清"。

### 出图：同一个色的明 / 暗两张（`--render` 新增两张）

`--render` 原来只拍页面和浮层，这次加了两张真实笔迹图（同一笔 S 形、同一条渲染路径）：

| 文件 | 底色 | 主线像素（实测） | 亮度 | 对比度 |
|---|---|---|---|---|
| `gesture-trail-day.png` | `#F7F7F7` | `(53,179,255)` = `#35B3FF` | 0.4022 | 2.17:1（对浅底） |
| `gesture-trail-night.png` | `#1E1E1E` | `(0,150,240)` = `#0096F0` | 0.2810 | 5.26:1（对深底） |

- 白天那一格 **逐字节等于当前配置的 `PathColorRecognized`（`#35B3FF`）** ——
  "白天一点都不能变"这条在真实像素上成立（`Resolve(day, dark: false)` 是原值直传，
  不经过 HSL 往返，所以不会有 ±1 的漂移）。
- 夜间那一格与手算的 `0.78 × L` 逐位一致：`#35B3FF` 的 `L = 0.6039` → `0.4710`，
  H = 202.6°、S = 1.0 原样带回，正好落在 `#0096F0`。
- 绝对亮度降 **30.1%**（不那么刺眼），而对着暗底仍有 **5.26:1**（看得见）。
  这组数字就是"看得见但没那么刺眼"的量化口径。

### 自检

- 新增 `TestTrailNightColor`（`--selftest --only=TrailNight`）：17 项，覆盖
  `#3B82F6` 的 L 下降 / H±1.5° / S±0.02 / A 不变、`#00000030` 原样、`#FFFFFF` 压后仍在下限之上、
  `A=0` 原样、日间路径逐字节等于输入、**216 个抽样色没有一个被提亮**、参数 NaN/∞ 原样、
  `#FF5900FF` 压暗后仍是暖色。
- 全量 `--selftest`：**8979 项通过 / 0 失败**，退出码 0（8962 + 新增 17）。
- 编译：`dotnet build -c Release` → **0 错误 / 0 警告**。
- **一条环境红，与代码无关**：前两次全量在索引组偶发失败，报的是 tantivy 在临时目录写
  `.fieldnorm` / `.fast` 时「拒绝访问」（杀软 / 索引服务短暂占用）。对照：同一台机器、
  **拿 v1.9.11 已发布的那个二进制**（代码完全没动）跑 `--only=QbarIndex` 两次 ——
  第一次同样 6 条失败、第二次全绿。是环境抖动，第三次全量即 8979 / 0。

### 顺带复核：「`Current == Mode.Dark` 写歪」的四处，只有一处是真的

这一版只在手势轨迹上用了 `IsDarkNow`，那四处**一处都没动**。复核结论（下一单再修）：

| 位置 | 结论 |
|---|---|
| `UI/Theme/WindowChrome.cs:96` | **不是问题**。`IsDarkTheme()` 是跨两行的 `Current == Dark \|\| (System && IsDarkSystem)`，行号指到了第一行 |
| `UI/Windows/ActionPickerWindow.xaml.cs:66` | **不是问题**，同上（`:67` 就是那半截 `\|\|`） |
| `UI/Windows/MainWindow.xaml.cs:111` | **不是问题**，同上（`:112` 是那半截） |
| `UI/Windows/AppDialog.xaml.cs:270` | **真歪了**：`IsDark() => Current == Mode.Dark;`，漏了 System 那一支 |

`AppDialog` 那一处的实际影响：全仓 60 多处对话框（退出确认、各类警告、重建索引提示……）都走
`WindowChrome.Apply(dlg, IsDark(), …)`。在「跟随系统 + 系统暗色」下传进去的是 `dark: false`，
于是 `DWMWA_USE_IMMERSIVE_DARK_MODE` 没打开 —— 标题栏右侧那三个系统按钮按**浅色**配色画
（深字形）压在深色标题栏上，几乎看不见；系统在 DPI 变化 / 还原 / 从托盘唤回重绘时也会回落到浅色默认。
同理 `TrayIcon` / `FavoriteCaptureWindow` / `TextPromptWindow` 三处复核后都是完整的两段式，没问题。

## v1.9.11 — 108 条历史编译警告清零：一句 NoWarn 没加，一个 pragma 没写（2026-12-12）

### 先说计数：108 是「消息条数」，代码里要改的地方是 **54 处**

`dotnet build -c Release -t:Rebuild -v:m` 打出来 216 行 warning；按「文件 + 行 + 列 + 代码」去重是
**54 处** —— 每个站点被 msbuild 报 4 次（XAML 临时工程与真工程各两遍），平时说的「108 条」就是
54 × 2。这一版两个口径都归零：消息 **216 → 0**，站点 **54 → 0**。

| 文件 | 代码 | 站点 | 改法 |
|---|---|---|---|
| `QbarWindow.xaml.cs` | CS8600 | 38 | 局部量按实际可空性标 `?`（12 处）；三处「硬转 + 三元式塞 null」改模式匹配（`is T x` / `as`）；`out Action value` → `out Action?` |
| `QbarWindow.xaml.cs` | CS8602 | 3 | 补判空 / 改用已经判过非空的那个局部量（不再回头解引用字段） |
| `QbarWindow.xaml.cs` | CS4014 | 1 | `_ = Dispatcher.BeginInvoke(...)`（见下，这条最值得说） |
| `MenuPaintDiag.cs` | CS8625 | 3 | `InvokeAction("attachMenu", null)` → `""`（该动作不吃参数） |
| `QbarTitleHighlight.cs` | CS8600 | 2 | `(object)null` / `(object)value` → `(object?)` |
| `QbarSettingsView.xaml.cs` | CS8602 | 2 | 补 `if (_host == null) return;`（同文件其它 20 多个入口本来都有） |
| `GestureMenuWindow.Cascade.cs` | CS8604 | 2 | `TryEntryAt` 的 `row` 也一起判空（它与 `entry` 同生同灭） |
| `QbarExpandWindow.xaml.cs` | CS8600 | 1 | `ImageSource?` |
| `GestureService.cs` | CS8604 | 1 | `armed` 显式判空早退（它是锁窗口里的快照） |
| `SelfTest.Gestures.Leave.cs` | CS0219 | 1 | 删掉从没用过的 `rightTop` 常量 |

### CS4014 那条：报警的不是 `Task.Run`，是 `DispatcherOperation`

`Dispatcher.BeginInvoke` 返回的 `DispatcherOperation` **实现了 `GetAwaiter()`**，所以「排队了没人接」
就会报 CS4014。而这里恰恰**不能** `await`：调用方是线程池线程（查词回来那条路），await 一个
DispatcherOperation 等于拿后台线程去等 UI 线程，是标准死锁姿势。改成 `_ = …` 并写清兜底：
lookup 失败原本就 catch 成 `entry.Error`（界面照旧显示「查不到」），回调体内的异常在 UI 线程抛、
由 `App.OnUnhandled`（`DispatcherUnhandledException`）记录 —— 没有静默丢失的路径。

### 顺手查出来的两件事（都不是本轮新引入的）

1. **`QbarSettingsView` 那两处是真的会 NRE**：`_host` 是 `AppHost?`，同一文件里 20 多个入口
   第一行都是 `if (_host == null) return;`，只有 `ApplyLiquidPreset` 和 `LoadSuggestCustom` 漏了。
   CS8602 在这里不是「编译器洁癖」，是「别人的方法都在防、这两处没防」。补上判空，语义 = 宿主没就绪就不刷。
2. **`SelfTest.Gestures.Leave.cs` 的 `rightTop` 是死代码**：右上角在那个用例里是用 `Zone(W - 2, 2)`
   表达的（走坐标不走掩码），常量声明了但一次没用过。删掉，并在原处留一句注释说明它为什么不该回来。

### 底线（这一版的红线，逐条对照）

- **没有** `<NoWarn>`、`<WarningsNotAsErrors>`、`#pragma warning disable`、`[SuppressMessage]`；
  **没有**改 `Nullable` / `LangVersion` / `TreatWarningsAsErrors`。
- **没有**无注释的 `!`：整版两处需要「断言非空」的地方都落在「同一方法里前面刚判过」的位置，
  而且都在旁边写了注释（`_chip` 的快照 `chip`、`TryEntryAt` 的 `row`/`entry`）。
- **没有**顺手重构：`QbarWindow.xaml.cs` 42 处站点合计改动 113 行（含注释），平均每处不到 3 行。

### 自检

- 每批之后各跑一次全量 `--selftest`（共 4 次：8960 / 8962 / 8961+1 环境红 / 8962）。
- 终版全量：**8962 项通过 / 0 失败**，退出码 0，77.8 s。
- **一条环境红，与代码无关**：`--only=QbarIndex` 的「重放：删除正常时幂等」偶发失败，报的是
  tantivy 在临时目录里写 `.fieldnorm` / `.pos` / `.del` 时 `拒绝访问`（杀软/索引服务短暂占用）。
  对照：**同一台机器、连 v1.9.10 已发布的那个二进制**（代码完全没动）跑 3 次，2 次同样失败，
  且失败的文件名每次不同；本轮代码跑 3 次里 2 次全绿。是环境抖动，不是这一版引入的回归。
- 编译：`dotnet build -c Release` → **0 错误 / 0 警告**。

## v1.9.10 — 索引状态串收进状态机：英文界面里那半句中文终于没了（2026-12-12）

### 病症

英文界面里，正文索引的进度行前半句**永远**是中文：

```
正在抽取正文 1.4 万/6.7 万（37%） · 已入库 1.4 万 条
```

那一整句来自 `ContentIndex.Status` —— 一个 `volatile string`，全文件二十二处
`_status = "……"` 各写各的中文，设置页 `ContentRebuildStatus.Text` 把它**原样**塞进
`TextBlock`。`ContentIndex.Phase` 同病。`QbarIndex` 是同一个模子刻出来的：二十四处
`_status = "……"`，`ApplyIndexRebuildBar` / `ApplyIndexStatus` 照样原样显示。
右下角那条常驻进度条更彻底：标题 `switch` 的是**中文** phase 串（`"扫描"` / `"抽取"`），
正文直接印 `ContentIndex.Status` —— 英文界面里整条都是中文。

不修的代价：用户把界面切成英文之后，恰好是"出问题时最需要看懂的那句话"看不懂。

### 不许这样修（这两条都试过，都不行）

* **UI 侧对中文串做 `switch` / `Contains` 映射** —— 文案改一个字，映射静默失效，
  界面退回中文，而且没有任何报错。比现在更难查。
* **加一份英文字典按整句匹配** —— 这些串带计数（`13742/67123`），整句匹配不上。

### 改法：状态只有一个来源

1. **`ContentIndex` 加状态机**：`internal enum ContentPhase`（`Unknown` / `Disabled` /
   `SelfTest` / `Unavailable` / `Asleep` / `NotBuilt` / `LockBusy` / `RebuildFailed` /
   `Rebuilding` / `Scanning` / `Extracting` / `Ready` / `Cleared` / `Interrupted` /
   `Failed` / `OpenFailed` / `StaleSchema` / `StartFailed`，18 个值）+ `CurrentPhase`，
   并用**唯一的写入口** `SetPhase(phase, detail)` 同时写枚举、尾巴、以及由
   `StatusZh(phase, detail)` 派生出来的中文 `_status`。原来二十二处
   `_status = "……"` 全部归位，一处裸字符串都没留。
   ——枚举值按"用户看到的结论"分，不按代码分支分：`OpenFailed` / `StaleSchema` /
   `StartFailed` 看着都是"打不开"，但设置页要显示的下一句话完全不同。
2. **`QbarIndex` 同样处理**：`internal enum QbarPhase`（21 个值，含 `ReadyCapped`
   "已达上限"、`ReadyPartial` "本轮没建完但索引已恢复可搜"、`Reused` "沿用已建好的
   索引"），二十四处 `_status = "……"` 一起归位。
   ——**这里超出了"只做屏上那两支"的范围，理由写清**：这些替换是机械的、零行为变化，
   而留下来那十处裸字符串下次一定会漂；要么全做，要么就是"修了一半"。
3. **UI 侧按枚举拼句子**：新文件 `UI/IndexStatusText.cs`
   （`ContentPhaseText.Short/Progress/Describe`），全部走 `Loc.T` / `Loc.F`。
   `ContentIndex.Describe()` 那条中文串**从 Core 删掉**了 —— 留着就总会有人再把它
   塞进 `TextBlock`，那正是这一版的病根。日志那侧继续用中文 `Status`，两边都从
   同一个枚举派生，不会各写各的漂移。
4. **`ProgressInfo` 加 `Code`（枚举）**：`AppHost.Actions` 里
   `info.Phase == "就绪"`、`info.Phase is "已中断" or "失败"` 两处**中文比较**
   改成枚举比较。右下角进度条的标题 `switch` 也从中文串改成枚举。
5. **`FormatCount` 跟语言走**：以前无条件产出 `1.4 万`，而它被塞进**已翻译**的模板
   （` · 已入库 {0} 条`）里 —— 英文界面同一行两个数字系统。现在 zh/ja/ko 用「万」，
   其它用千分位 `14,000`。
6. **`en-US.json` 补 70 条**（本轮动到的每个状态词与模板，外加设置页「索引」卡片上
   那几句一直漏翻的）。有两条**故意不翻**：`Problem`（带路径的那句"哪个目录删不掉"）
   原样当**数据**接在译文后面 —— 翻译它会把"下一步该做什么"磨掉。

### 顺带查出来的（不在这一版的范围）

`Loc.T` / `Loc.F` / `{loc:T}` 在代码里一共用了 **3061** 个不同的键，
而 `en-US.json` 里**缺 658 个**（21%）。最集中在
`QbarSettingsView.xaml`（159 个）和 `QbarSettingsView.xaml.cs`（151 个），
其次 `QbarWindow.xaml.cs`（31）、`BackupView.xaml.cs`（26）、`SettingsView.xaml.cs`（20）。
这些键在英文界面下**原样显示中文**（`Loc` 的兜底行为）。这一版只补齐了索引相关的
那一片；剩下的是单独一轮的活（要逐条决定译法，不是机械替换）。

### 行为上的可见变化（有意为之，逐条列出）

* `索引已就绪：1,234 个文件、56 个目录` → `索引已就绪 · 1,234 个文件、56 个目录`
  （尾巴分隔符从全角冒号改成 ` · `：同一根尾巴也会进英文句子，`：` 会让
  "英文界面夹中文标点"换个形式再来一次）。`正在建立索引（3/5）：D://x` 同理变成
  `正在建立索引 · 3/5 · D://x`。
* `ResetForTest` 之后的状态从 `未建立` 变成 `文件索引未建立`（和初始值同一句）。
* 构建刚开始那个瞬时态 `正在建立正文索引` 并到 `正在扫描文件` —— 它本来就在
  `_phase = "扫描"` 之后几微秒，用户从来没机会看到。
* 右下角进度条的正文从"状态原句"换成"状态 + 百分比 + 已入库条数 + 已扫描项数"：
  信息更多，而且每个数字都跟着语言走。

### 自检

* 新增 `SelfTest.IndexStatusText.cs`，17 条，判据都是**可判定**的（非空 / 不等于枚举名 /
  英文包里真有条目 / 译文里没有汉字 / 英文界面下状态词真的变了 / `Status` 与
  `StatusZh(CurrentPhase, StatusDetail)` 相等）。遍历用 `Enum.GetValues<T>()`：
  以后谁加了新状态忘了配文案，这里立刻红，不用记得回来改用例。
  没有"永远为真"的断言。
* `--only=IndexStatus`：**通过 17 项，失败 0 项**，退出码 0。
* `--only=QbarContent`：**通过 58 项，失败 0 项**，退出码 0（与 v1.9.9 同）。
* 全量 `--selftest`：**通过 8962 项，失败 0 项**，退出码 0。
  8945（v1.9.9）＋ 17（本轮新增）＝ 8962，数目对得上。
  这一轮没有出现 tantivy 的环境假红；跑的时候用户那两个提权实例还在（数据目录被
  `--selftest` 重定向到 `%TEMP%`，不碰 `D://software//myself//InputPlus Data`）。

### 没做的

* 剩下的 658 条漏翻键（见上）。
* 108 条历史编译警告（下一轮单独做；不许 `<NoWarn>`、不许 `#pragma warning disable`、
  不许无注释的 `!` 批量压掉，`CS4014` 优先）。

## v1.9.9 — 退出确认框的「退出」改红、Esc 与 × 都不再退出：v1.9.8 里记的那条妥协补上了（2026-12-12）

v1.9.8 的「没做的」里写过一句话：*"退出确认框只有两个按钮：`AppDialog` 的确定按钮是
`IsDefault`，所以「继续重建」占主按钮、「退出」走次按钮（也意味着 `Esc` ＝ 退出）"*。
这一版把那条妥协补上，另外修掉了一条**写 v1.9.8 时自己埋下的坑**。

### 三件事，一件比一件糟

1. **「退出」根本不红。** `AppDialog.xaml:57-62` 里 `CancelButton` 是 `Button.Ghost`；
   只有 `kind == Warn && showCancel` 时才会把**确定按钮**换成 `Button.Danger`
   （`AppDialog.xaml.cs:171-177`）。把破坏性动作用在次按钮上，等于两头都不对：
   既不红，也不是"危险按钮"该在的那颗。
2. **Esc 直接退出。** `CancelButton` 带 `IsCancel="True"`，所以按 Esc ＝ 点次按钮
   ＝「退出」。对"要不要中断一轮正在跑的索引"这种问法，Esc 必须落在安全答案上。
3. **点标题栏 × 反而放行（v1.9.8 新引入）。** `ExitGuard` 当时靠
   `Confirm(...)` 再取反：`return !keepBuilding;`。而点 × 关掉模态框时
   `ShowDialog()` 正常返回、`_accepted` 保持 `false` → `Confirm` 返回 false →
   取反得 **true = 退出**。也就是说：一个什么都没确认的人，被当成了"确认要退出"。

第 3 条是根因层面的错：**"没做选择"和"选了次按钮"被同一个布尔值表达了**。

### 修法

1. **`AppDialog.ApplyKind` 追加两个可选参数**（`dangerCancel` / `escChoosesOk`），
   与既有的 `kind == Warn` 那条规则**互相独立**：
   - `dangerCancel` → 次按钮换成 `Button.Danger`（红在哪颗按钮上，取决于破坏动作是谁，
     不取决于语气图标）；
   - `escChoosesOk` → `CancelButton.IsCancel = false; OkButton.IsCancel = true;`
     （`OkButton.IsDefault` 保持 true：回车与 Esc 落在同一颗安全按钮上）。
   `Show(...)` / `CreateForRender(...)` 同步透传，`--render` 与自检都能用上新形状。
2. **新增 `AppDialog.ConfirmSecondary(...)`**：返回 true 只代表
   **"用户真的点了次按钮"**（新字段 `_cancelClicked`，在 `OnCancel` 里记）。
   点 × / Alt+F4 / Esc 关掉对话框一律按主按钮处理。
   `Confirm` / `ConfirmDanger` 的签名与语义一个字没动 —— 全仓 17 处调用不用改。
3. **`ExitGuard` 改用 `ConfirmSecondary`**，去掉 `return !keepBuilding` 那个双否定；
   文字走 `Loc.T(...)`（`ApplyKind` 只翻译 `ok`/`取消` 这两个兜底值，传进来的不翻）。
   无界面环境（自检 / 命令行）仍按"放行"处理，但会 `CoreLog.Info` 记一句。

### 出图（这次两帧都出了）

`--render` 的 keys 页新增两张，正文用「两套索引同时在建」的真实长度（两段）：

- `dialog-exit-default.png` —— 老形状：次按钮 Ghost、Esc 走次按钮；
- `dialog-exit-indexing.png` —— 新形状：次按钮 `Button.Danger`、Esc 归主按钮。

像素级核对（两张图同为 878×454，按 175% 缩放）：
- 两图形状不同的像素共 **1576** 个，全部落在 `(480,350)-(632,417)` ——
  正好是「退出」那颗按钮的字形区域，**其它一个像素都没动**；
- 「退出」这颗：老形状 0 个红色像素、275 个浅灰文字像素；新形状 276 个
  `Brush.Danger`(#FF6369) 像素、0 个浅灰 —— 确实变红了；
- 「继续重建」这颗：两张图都是 10282 个 `Brush.Accent`(#5B93FF) 像素，
  实心主按钮，位置与视觉重量都没变；
- 正文最右文字像素在 x=822/878，右边留 55px（≈31 逻辑像素，等于 `Padding="22,20,22,18"`），
  两段长正文没有溢出；两图高 454px ≈ 256 逻辑像素，正文区 `MaxHeight=360`，
  也就是根本没触发滚动 —— 不会被截。

（`Button.Danger` 在这个设计体系里是**红字**，和界面里删除按钮一致，不是红底填充。）

### 自检

新增 16 条断言（`SelfTest.AppDialog.cs`，分区「对话框外观」），用
`CreateForRender` 建实例但不 `ShowDialog`（自检绝不能弹模态框）：

- 新形状：次按钮 `Style` **就是** `Button.Danger`（引用相等）、`IsCancel == false`、
  主按钮 `IsCancel == true`、`IsDefault == true`、主按钮仍是 `Button.Primary`、
  次按钮可见且文案是「退出」；
- 老形状：次按钮 `IsCancel == true`、`Style` **不是** `Button.Danger`、
  主按钮仍是 `Button.Primary`、默认文案仍是「取消」—— 钉住"17 处老调用没被改坏"；
- `ConfirmDanger` 形状（`Warn` + 有次按钮）：**确定按钮**才是 `Button.Danger`，
  次按钮没跟着变红 —— 两条规则各钉一条，只钉一条的话"要么都不红、要么都红"发现不了。

`ConfirmSecondary` 的"点过才算"没法在自检里点按钮，所以**没有**编一条假断言；
那一条靠上面的像素证据 + 代码里"× 关闭时 `_accepted` 天然为 false"的注释钉住。

实测：`--only=QbarContent` **58 通过 / 0 失败 / 退出码 0**；
全量 **8943 通过 / 0 失败 / 0 跳过 / 退出码 0**。
（与 v1.9.8 的 8930 差 +13 ＝ 新增 16 条 − 3 条环境相关：本机外接屏 DDC 通道
与"窗口抢到前台"这两组这次走了受限分支，逐名 diff 已核对。）

### 没做的

- `AppDialog` 仍然只有两颗按钮，没有"三按钮"形状（这次不需要）。
- 「退出」是红字而非红底：设计体系里 `Button.Danger` 就是红字，
  要红底得改主题里全仓共用的样式，没顺手动。

## v1.9.8 — 重建正文索引删不掉不再"假成功"：两个重建按钮有真进度，重建期间退出先确认（2026-12-12）

这一版修的是一个**报失败、卡住不动、而且在屏幕上骗人**的现场。

### 现场：点「重建正文索引」，报失败，还一直卡着

用户点设置页「重建正文索引」之后：先是弹一句「正文索引已在后台重建」，然后搜索面板里
正文搜索一直是"还没就绪"，设置页的状态停在"正在抽取正文 1.1 万/6.7 万"不动，
日志里只有一行 tantivy 的原文：

```
Schema error: 'An index exists but the schema does not match.'
```

现场那台机器上的索引目录是 `file-content-tantivy`（**schema=1 / 40 个段 / 10,240 条**，
12-03 建的），抽取线程还在里面空转。

### 根因：删不掉被当成了删掉了

`ContentIndex.RequestRebuild()` 原来是这么写的：

```csharp
lock (Gate) { _cts?.Cancel(); }
ContentNative.Close();
try { if (File.Exists(StatePath)) File.Delete(StatePath); } catch { }
try { if (Directory.Exists(_dir)) Directory.Delete(_dir, recursive: true); } catch { }
...
Start();
```

`Cancel()` 只是**发出**取消信号 —— 抽取线程（`qbar-content-build`，最低优先级）当时正抱着
`WriteGate` 往 tantivy 里写批/Commit/合段，不会在那一行就停。于是两行
`catch { }` 各自吞掉"文件还被占着"，`Directory.Delete` 实际什么也没删掉，
**接着照样 `Start()`**，在一份根本没删掉的旧目录上重开 —— 旧 schema 对不上当前程序，
就有了上面那句 `Schema error`。用户看到的"失败"其实在这两行就被注定了，
而屏幕上唯一的一句话（"已在后台重建"）是假的。

顺带记一笔：同一条链路上，`StartCore()` 里 **schema 清理那条分支早就修过**（用严格的
`TryClearIndexDir` 逐文件/逐子目录删、删不掉如实报错），但 `RequestRebuild()` 这条
**入口没跟上** —— 两个入口两套判据，坏的总是没被改的那一个。

### 修法：有界等线程 + 严格清理 + 删不掉就不 Start

`RequestRebuild()` 现在的顺序，每一步都带边界，绝不死等：

1. `Cancel()` 之后**有界等**抽取线程退出：100ms 一次轮询 `_building`，最多 **3 秒**；
   超时就继续往下走（那时候删目录会如实失败，那是一个真实结论，比让用户什么都看不到强）。
2. `ContentNative.Close()`，然后用 `StartCore` 那条分支上的**同一个**严格判据
   `TryClearIndexDir` 重试清空：最多 **3 次、间隔 300ms**（杀软/同步盘/残留句柄的占用通常是瞬时的），
   每次失败的 `clearError` 都写进日志。`state.json` 就在目录里，目录清干净它自然没了，
   不再单独删一次。
3. **三次都失败 ⇒ 绝不 `Start()`**，正常 `return`：
   - `Problem` = 「旧正文索引目录删不掉（可能被杀软、同步盘或残留句柄占着）：`<目录>`。
     请退出 Input Plus 后手动删掉这个目录，再点「重建正文索引」。」
   - `Status` = 「重建正文索引失败：旧索引目录删不掉」；
   - `Ready` / `Started` 归零，再 `PublishProgress(-1)` 发一次"已停"，让界面立刻停下进度条。
     在一份旧/残缺目录上重开的两种结局（schema 直接失败、或"打开了"但缺段导致搜索结果随机缺文件）
     都比"明确失败"更糟，所以这里宁可什么都不做。
4. 清理成功才清计数（`Docs/Bytes/Failed/Skipped`）、`Status=正在重建正文索引`、`PublishProgress(0)`、`Start()`。

另外把 schema 报错改成人话（**行为不变，只改文案**，也没有新增自愈循环）：
`LastError` 里含 `schema does not match` 时，设置页显示
「正文索引是旧版本建的，当前程序打不开，且自动清除失败：<原文>」，
状态行「正文索引版本过旧，自动清除失败」。原来的 `Schema error: 'An index exists but…'`
对用户零信息量 —— 他会以为索引坏了，却不知道该删什么。

### 进度：两个重建按钮各有真进度条，失败原因上屏

以前这些状态全都在（`ContentIndex.Progress/Status/Docs/Problem`、`QbarIndex.Status/Problem/ScannedFiles/ScannedDirs`），
**只是从来没人订阅** —— 界面上永远只有一句静态文案。

- **正文索引**：点按钮后起一块 500ms 的 `DispatcherTimer`（`Unloaded` 里停表，页面被丢弃重建时不留孤儿定时器）。
  `Building` 时把 `Progress` 画成确定进度（`Progress < 0` ＝"不知道百分比"，切成不确定动画 ——
  宁可不给，也不造一个假的），状态行写 `Status（P%）· 已入库 N 条`；
  收尾时 `Problem` **原样显示在页面上**并弹 toast，否则报"已重建：N 条"或"已停止但未就绪：<Status>"。
  删掉了那句 `Notify("正文索引已在后台重建：…")` —— 它是在**还没开始抽**之前宣布成功的。
  另有一个 `_contentRebuildPending` 窗口（最多 12 秒）：`RequestRebuild` 从"点了按钮"到"真的开始抽"
  中间还有上面那 3.9 秒的阻塞，这期间 `Building` 仍是 false，没有这个标志第一次 500ms 就会误判"已停"。
- **文件索引**：同一张卡里也加了进度条 + 状态行。`QbarIndex` **没有百分比字段**
  （它只报"已扫多少文件/目录"，总数在扫描阶段本来就不知道），所以一律是不确定动画。
  撞配额时显眼提示「已达上限：本轮只索引了一部分文件，剩余目录被截断，搜索结果会不全。」——
  判据复用 `QbarIndex` 现成的 `ScanCapped`（`MaxFiles = 250,000` / `MaxDirs = 200,000` 两个数值
  **一个字没改**，那是一份独立评估）。重建结束时 `done == false` 且 `Problem` 非空，
  原因写进状态行本身，不再只弹两秒就消失的 toast。

### 重建期间退出先问一句

新增 `UI/ExitGuard.ConfirmExitWhileIndexing()`：

- 判据**只用** `QbarIndex.Building` / `ContentIndex.Building`。**不用 `Ready`** ——
  它只是"索引里有文档"这个缓存事实，重建期间任何一次打开/统计都能把它重新置 1，
  于是"点了重建几百毫秒后就提示已就绪"（v1.7.13 在 `OnRebuildIndex` 上踩过同一个坑）。
- 两个都不在建 ⇒ 直接放行，**零弹窗**（正常退出是每天都要做的事）。
- 在建 ⇒ `AppDialog` 确认框：标题「正在重建索引」，正文按在建的是哪套来拼（文件索引带"已扫 N 个文件"，
  正文索引带"已入库 N 条，P%"；`Progress = -1` 时不硬塞百分比），主按钮（默认按钮）「继续重建」，
  另一个按钮「退出」。
- 弹窗自己抛异常 ⇒ 记日志 + 放行（它是退出路径上的一环，不能变成新的退出障碍）。
- 接上 4 个真正的退出入口：托盘 →「退出」、`Caps+Backspace` 的「退出软件」动作、
  主窗口点 ×（关掉"关闭时最小化到托盘"的那一支）、Qbar 的 `exit` 命令。
  **不拦**：更新后重启（`UpdatePromptWindow`，那条是"装完新版本必须重启"）、
  以及 `AppHost.ExitApp()` 内部的 `Environment.Exit(0)` 兜底（在那里再问一次＝同一次退出问两遍）。

### 托盘「访问 GitHub 页面」

托盘菜单「使用帮助」同一组里新增一项，地址只认 `UpdateService.GitHubUrl`（地址单源，
和「关于」页的链接、更新检查用的是同一个常量），起进程走 `ExternalLaunch.ForTarget`
（网址不是本机路径，不设工作目录）。失败时 toast + 记日志。

### 自检

新增 1 个用例方法 / **7 条断言**（`TestQbarContentRebuildFailure`，`--only=QbarContent` 里跑）：

- 失败侧（`FileShare.None` 独占打开一个文件 ⇒ 删除必然失败，不需要真装杀软）：
  「不许挂着『正在建』」（`Building == false`）、「`Problem` 要有原因」、「`Ready` 必须归零」、
  「失败原因里带着索引目录路径」、「删不掉时旧目录**原样留着**（没有删一半就往下走）」。
- 反面对照（干净目录）：**必须真的清干净**、**`Problem` 必须为空**。
  这一对是**故意**加的：只有失败侧那几条的话，把删除重试改成"永远失败"的注入会让它们照样全绿 ——
  那只能证明"失败时没崩"，证明不了"成功路径还在"。

实测（本机、跑前清空所有 `InputPlus` 实例）：

- `--only=QbarContent`：**58 通过 / 0 失败 / 0 跳过，退出码 0**（v1.9.7 是 51）。
- 全量 `--selftest`：**8929 通过 / 0 失败 / 0 跳过，退出码 0**。
  跨环境不要拿 v1.9.7 的 8915 直接减：`读取选区` 那组会随前台/剪贴板是否被占变成"一条汇总"或"逐条跑"。
- **能真的红（做了一次，已还原并 md5 校验：`ContentIndex.cs` 指纹 `e82121a7e6522d646de04199f28f4a80`）**
  把 `TryClearIndexDirWithRetry` 改成永远返回失败 ⇒ `--only=QbarContent` **56 通过 / 2 失败，退出码 1**，
  红的正是「旧目录能删掉时真的清干净了（不许在旧目录上重开） → 旧文件还在：…\stale.idx」
  与「能删掉时 Problem 必须是空的（不许把成功也报成失败）」。
  还原后 `md5sum` 与注入前逐字节一致，再 `-t:Rebuild` 复跑 58/0、8929/0。

顺带一提：跑全量自检时**第一次**红过 19 项（`索引：二进制入口写入 40 条 → 0`、
`.store` 上 `code 5 拒绝访问`、以及下游的拼音/结构化检索一串），原样复跑即全绿 ——
是杀软/句柄瞬时占用，不是回归。这也正是"跑之前先 `Stop-Process InputPlus`"的原因。

### 没做的（如实记）

- 没改 `MaxFiles = 250,000` / `MaxDirs = 200,000`（撞上限本身是另一件事）。
- 没清那 108 条历史编译警告（`QbarWindow.xaml.cs` 的 CS8600/CS8602/CS4014、
  `MenuPaintDiag.cs` 的 CS8625 等）—— 本版构建前后按"文件｜代码"分组对比 0 增 0 减，留单独一轮。
- 退出确认框只有两个按钮：`AppDialog` 的确定按钮是 `IsDefault`，所以「继续重建」占主按钮、
  「退出」走次按钮（也意味着 `Esc` ＝ 退出）。要"红色危险按钮 + `Esc` 不退出"需要给
  `AppDialog` 加第三种按钮，那会动全仓共用组件，没顺手做。
- 正文索引的 `Status` 串本身仍是硬编码中文（`正在抽取正文 1.1 万/6.7 万` 这类，历来如此），
  英文界面下进度行的前半句还是中文 —— 与状态卡里 `QbarIndex.Status` 的既有行为一致，没扩大改动面。

## v1.9.7 — 正文索引补齐能抽的格式：把"支持"和"默认抽"并成一个真源（2026-12-12）

这一轮**只补不删**：PDF 一律保留，没有任何现有能力被砍掉。

### 缺口：抽取器认识 68 种，"默认抽"只写了 10 种

`TextExtractor.Supported` 里 68 个扩展名各有抽取器，而出厂默认白名单
（`QbarContentOptions.Extensions`）只手写了 10 个。剩下 58 种**从来不会被抽**——
不是"抽失败"，是压根没进过扫描列表：在面板里搜一个 .odt 文档的内容永远搜不到，
设置页也不会提示（失败计数是 0）。这是"支持"和"默认"两份手写名单各自漂移的结果。

### 补的格式（原来一个字都抽不出）

- **odt / ods / odp**：ODF 也是 zip + xml，正文全在 `content.xml` —— 复用现有 OPC 通路，
  一个实现覆盖三种；取不到条目就返回空（与 docx 一致）。
- **fodt / fods / fodp**（flat ODF）：整份就是一个 xml 文件、没有 zip 包，直接过 XML 文本节点。
- **epub**：取所有 `.xhtml/.html/.htm` 条目，去标签后拼接。顺序按条目名排，
  **不是 OPF spine 的阅读顺序**（正文索引只关心"这本书里有没有这个词"，顺序不影响命中；
  要真按阅读顺序还得多解一层 container.xml → OPF → spine，对摘要级功能不值）。
- **vsdx / vsdm**：Visio 也是 OPC zip，正文在每个页面 `visio/pages/page*.xml` 的 `<Text>` 里，
  复用同一条 zip + 文本节点通路（vsdm 只是多了宏代码流，页面位置一模一样）。
  **母版 `visio/masters/*.xml` 不抽**：那里的字是模具自带的模板文字（"流程开始""输入""判断"
  这类占位提示），属于模板而不是这一个文件的作者写下的内容 —— 抽进来等于每个用了同一套
  模具的图都多出同一批词，搜这些词会命中一堆"其实没写过"的图。`visio/document.xml` 同理
  不进（里面是文档级设置与字体名）。eml / mht **这一版不做**：MIME 的 base64 /
  quoted-printable / 多段解码、以及"正文与附件名必须分开"要单独设计，塞进这一版只增加风险。
- **rtf**：纯托管手写解析，不引库。RTF 是 7-bit 安全编码，按 Latin1 一对一读入；
  跳掉 `fonttbl/colortbl/stylesheet/info/pict/object/header/footer` 与所有 `\*` 未知组；
  `\'hh` 连续字节**攒起来**按 GB18030 解（中文是两字节，单解只会得到替换字符）；
  `\uN` 按有符号 16 位取码位并跳过紧随的替身字符；`\par/\line/\tab` 各换一个空格。

### 补的非正文部分（原来漏字）

- **docx**：正文 `word/document.xml` 之外，再追加 `word/header*.xml`、`word/footer*.xml`、
  `word/footnotes.xml`、`word/endnotes.xml`、`word/comments.xml`。页眉里的公司名/项目编号、
  脚注里的定义、批注里的审阅意见，以前一律搜不到。`word/styles.xml` 明确**不进**索引
  （样式名是几十个 "Heading 1"，进索引只会制造噪声）。
- **pptx**：`ppt/slides/*.xml` 之外追加 `ppt/notesSlides/*.xml`（演讲者备注）——
  备注里常写"这一页要讲什么"，是搜索的高频目标。
- xlsx 没动：`sharedStrings` + 全部 worksheet 本来就已覆盖。

### "支持"与"默认抽"并成一个真源

- 删掉 `TextExtractor.DefaultExtensions`（死字段：全仓库 0 引用，值又和出厂默认不一致）。
- 新增 `TextExtractor.DefaultExtensionsCsv`：Supported 里**全部 68 个**扩展名，按序号排序
  （不依赖 HashSet 的运行期顺序 —— 那个在 .NET 里不保证稳定，落进 settings.json 会让 diff 乱跳）。
  `QbarContentOptions.Extensions` 的初始值直接引用它，从此没有第二份手写名单。
- 新增自检：遍历 `Supported` **双向**核对出厂默认串。以后谁加了格式却忘了默认串，自检立刻红。

### 老配置迁移（否则这次改动对已有安装等于没发生）

属性的初始值只对**全新安装**生效；老同学的 `settings.json` 里存着旧默认串，反序列化会把它
盖回去。所以在 `SettingsStore.Normalize` 里补一次**幂等**迁移：
- 持久化值**恰等于**旧默认串 `pdf;docx;xlsx;pptx;txt;md;html;htm;csv;json;log`
  （含仅大小写/首尾空白不同的形状，说明他从没动过这一栏）⇒ 换成新默认；
- 任何别的值（自己删过、加过、只留 `pdf;txt`、清空成 `""`）⇒ **一律不动**，那是用户的决定。

### 自检

新增 7 个用例方法 / 46 条断言（`--only=QbarContent`，实跑 **51 通过 / 0 失败**：含组内环境项与收尾项）：
三种 ODF + 三种 flat ODF、epub（两个 xhtml + 一个 htm + 一个必须被跳过的 jpg）、
rtf 六条（`\par` / `\uN` / `\'hh` / 跳 `fonttbl` / 跳 `\*` / 转义）、
vsdx 与 vsdm 各四条（页面文字进、第二页也进、**母版文字不进**、`visio/document.xml` 不进）
外加一条"vsdm 与 vsdx 抽出的文字完全相同"、docx 页眉页脚脚注批注各一条且 styles 不进来、
pptx 备注、白名单双向一致性、迁移五条。夹具全部现场造（`ZipArchive` / 直接写字节），
用完即删，仓库里不放二进制夹具。

全量 `--selftest`（`INPUTPLUS_DATA` 隔离、全新目录）：**8915 通过 / 0 失败 / 按设计跳过 1**。
账：v1.9.6 的 8869 + 46 条新增 = 8915（唯一跳过项是"不在真实数据目录里跑破坏性用例"）。

**变红实做（三次，均已还原并 md5 校验：`TextExtractor.cs` 指纹 `a9cc72b6…`，残留 grep 0）**
- 把 `rtf` 从默认串里摘掉 ⇒ `正文白名单：Supported 里每个扩展名都在出厂默认里` 等 **3 条**红：
  「漏在默认串外的扩展名 → rtf」「条数与可抽格式数一致 期望 66，实际 65」
  （这一次跑在补 vsdx/vsdm 之前，所以真值还是 66）。
- 把 `\'hh` 的解码从 GB18030 换成 Latin1 ⇒ `正文抽取：rtf \'hh 按 GB18030 解（\'d6\'d0\'b9\'fa → 中国）`
  **1 条**红：`期望 中国，实际 ÖÐ¹ú`。
- 把 Visio 的条目过滤前缀从 `visio/pages/` 放宽成 `visio/`（母版跟着进来）⇒ **4 条**红：
  「正文抽取：vsdx 母版文字不进索引」「vsdx 的 visio/document.xml 不进索引」
  「vsdm 母版文字不进索引」「vsdm 的 visio/document.xml 不进索引」，
  失败现场直接印出抽到的全文：`流程从这一步开始 第二页的说明文字 母版里的模板文字 文档级设置里的字体名`。

### 附：许可证换成 GPLv3 全文（与正文索引无关，同一版一起出）

- **许可证换成 GPLv3 全文**（`LICENSE` 338 行 → 674 行，文本取自 GNU 官方发布件）：此前 `LICENSE` 是 GPLv2 正文、
  而 HoldDrag 里来自 AltSnap/AltDrag 的移植代码是 GPLv3、`README` 又写 GPL-3.0 —— 三处互斥。现在正文、两份 README、
  `THIRD-PARTY-NOTICES.md` 一致，且 README 不再声称"上游是 GPL-3.0"（实测 `upstream/LICENSE` 与 `upstream/license`
  两份均为 338 行 v2 正文且内容一致，GitHub 对上游的判定亦为 GPL-2.0）。`upstream/` 副本未改动、沿用 GPLv2。
  `DELIVERY.md` 里 `upstream/` 的版本号一并改正。

### 没做的（如实记）

- 没引入任何第三方文档库；没改 PDF 通路；没砍任何现有格式。
- **eml / mht 不做**：MIME 的 base64 / quoted-printable / 多段解码，以及"正文与附件名必须分开"
  需要单独设计，塞进这一版只会增加风险 —— 留到专门那一轮。
- Visio 只抽页面、不抽母版（理由见上）；vsdx/vsdm 不做形状几何、连接线与被折叠的图层。
- epub 不按 spine 阅读顺序（理由见上）；rtf 只做正文索引需要的那部分（不解析表格/图片/字段）。

## v1.9.6 — qbar 的别名改按键判：判据源换掉，旧的三证据/时间窗/Esc 取消层一起删掉（2026-12-12）

v1.9.5 那一轮在"判这一下是不是真提交"上又加了一层（第三证据 + 推迟到文本落定 + Esc 取消层），
**没有解决问题**：面板里 `；ipdv` 仍然不展开。这次换的是判据源本身。

### 根因（这一轮才被日志钉死）

引擎按**键**判，qbar 按**文本**判。输入法让"文本"不再是"键"的函数：

```
[Qbar文本] 折叠=;IP地址 键流=;ipdv
```

同一个 `SnippetMatcher.MatchSpan`，喂 `;IP地址` 必然不命中，喂 `;ipdv` 必然命中。
更关键的是：中文输入法下 `[KeyDown]` 计数是 **0**（按键全被 TSF 吃掉，只到 `PreviewKeyDown`），
所以 `OnInputKeyDown` 那条路径从头到尾没运行过 —— 前两轮往里面加的记账（时间戳、Esc 证据）
**一次都没被赋过值**。修法不是继续给文本判据加时间窗，而是让 qbar 也用键判。

### 修法：键痕三件套 + 一条落盘路径

- **键痕**（`QbarKeyTrace`）：每颗键记三样 —— 折叠后的键字符、**按键前的屏幕长度**（快照）、当时是否在组字。
  喂痕只有一个地方：`OnInputKeyDown`（控件级 `PreviewKeyDown`）；窗口级只记 Esc 收起面板，不喂。
  清痕六个时机：开新一局 / 程序写文本前 / 映射不出字符的键（方向键、Home/End、退格、删除、Esc、回车、功能键）/
  `Ctrl+V`（粘贴是这次有意删掉的那条路）/ 光标离开末尾 / 展开落盘之后。
- **替换范围是测出来的**：起点 = 触发词**第一颗键**按下那一刻屏幕上的长度（快照），终点 = 落盘那一刻的文本长度。
  不用 `Trigger.Length`、不用 `Fold(trigger).Length`、不做"键数 ↔ 字符数"换算 ——
  这是本次唯一的安全论证：那一段只可能是"这几颗键吐出来的东西"，不解释它、不校验它，只按测量的位置删掉它。
- **只有一条落盘路径**（`QbarPhysicalExpand.Commit` + 幂等的 `TryCommitPendingKeyExpand`）：空格那一刻立计划，
  三个尝试点（空格 / 每次 `TextChanged` / 组字结束）问同一个函数，谁先满足谁落盘，落盘即丢待办 ⇒
  "正文贴两遍"在结构上不可能。组字中**只许 Waiting**（事实未定，既非成功也非失败），`Rejected` 才丢弃待办。

### 行为变更（不是修复）

**在 qbar 面板里，把触发词粘贴进来再按空格，不再展开。** 必须重新敲一遍那几颗键。

原因：面板现在按**物理键**判定，而键流看不见粘贴（`Ctrl+V` 会清空键痕 —— 这是有意的）。
这条行为删除是修法的直接代价：留着它就得给"没敲过的键"造一份假的快照，那个假快照会删进用户正文。
自检里原来那条 `;ipdv `（尾部带空格的文本）用例的期望**反转为"不展开"**，用例名改成
`粘贴带分隔符的触发词不再就地展开（2026-12-13 向引擎对齐，键流看不见粘贴）` —— 用例本身保留，
它就是这条行为变更的活标本。

### 删掉的代码（这一刀与接线同一个提交）

- `SnippetInlineExpand`（文本判据的就地展开，被 `QbarPhysicalExpand` 整体取代）
- `SnippetKeyTrigger`（上一轮刚落地、还没接 UI 的纯函数；判据与快照换算被 `QbarKeyTrace` + `QbarPhysicalExpand`
  完整覆盖，留着就是第二套账）
- `SelfTest.SnippetKeyTrigger`（那 26 条断言对应同一批规则）
- 窗口里那一整套：`IsRealImeCommit`（三证据）、`TimestampFresh` + 四个时间窗（600/2000/2500/800ms）、
  Esc 取消层、`ScheduleImeCommitRecheck` / `RecheckImeCommitExpansion`（补判）、`_imeKeySeenAtMs` /
  `_snippetImeCommitAtMs` / `_snippetSeparatorAtMs` 记账

### 发版前自查修正（三条，都是死代码与不可达分支，不改判据语义）

复核时发现上一刀留下三样"看起来在保护我们、实际没有任何读者"的东西，每一处都写着**错的**承诺：

- **`PhysicalPlan.TraceGeneration` 从来没有被读过**，而它的文档写"落盘前用它证明…"。`Commit` 的签名里
  根本没有 trace 参数，全仓库除构造外再无读者；更关键的是这个校验**按现在的写法根本没法加** ——
  `OnInputKeyDown` 立完待办后立刻 `_keyTrace.Clear()`，代数必然已经变了，真加进去每一条计划都会被自己否掉。
  "计划失效"这件事已经由 `DropPendingKeyExpand`（新按键 / 粘贴 / 不产字符的键 / 程序写文本）四处在每个入口显式做掉。
- **`PhysicalPlan.PreLen` 同样零读者**（文档说"用于日志/跨度上限"，但日志打的是 `now.Length - StartLen`）。
  两个字段一起删，`PhysicalPlan` 收到 6 个位置参数。
- **`QbarKeyTrace.Generation`** 存在的唯一理由就是喂上面那个死字段，一并删（自检里那两条 Generation 断言跟着删，
  "空表上再弹不会变成负数"保留）。断言名集合因此少 2 条。
- **`Commit` 里 `TextShrank` 那一格永远到不了**：`text.StartsWith(plan.Prefix)` 排在 `span < 0` 之前，
  而 `Plan` 造计划时 `Prefix = text[..StartLen]`（前缀长度恒等于起点）—— 文本一短于起点，`StartsWith` 必然先失败，
  "屏幕被清短了"这个真相永远显示成"前缀被改过"。处置都是 `Rejected`，但日志里的原因必须是真相。
  修法：`span < 0` 提到前缀判之前，`span == 0 → Waiting(NothingOnScreen)` 留在原处。
  修完后把顺序改回原样做了一次变红：`落盘：文本比起点还短 → TextShrank → 期望 TextShrank，实际 PrefixChanged`。
- **用例④原本是假绿**：`StartLen=3` 配 `Prefix="；I"`（2 个字）——`Plan` 造不出这种计划，测的是真实路径不可能出现的状态，
  所以那条断言怎么改实现都不会红。改成自洽的 `StartLen=3` / `Prefix="；IP"` / 文本 `"；I"`（`span = -1`）。

（方法改名：`TestQbarSnippetInlineExpand` → `TestQbarSnippetPhysicalMatch` —— 旧名指的是已删的 `SnippetInlineExpand`，
而它现在测的是"按键流判据下的匹配规则"。`--only=QbarSnippet` 照样跑得到。）

### 自检

全量 `--selftest` **8869 通过 / 0 失败 / 按设计跳过 1**。
断言名集合（对本轮起点的 `898a8b6`）：**8872 − 104 + 101 = 8869**。
删 104：`Qbar 就地展开` 36、`原因码` 16、组字提交/时间窗/证据窗/补判窗口/Esc 取消层 50、两条 Generation 2；
增 101：`键流痕迹` 25、`按键流判据` 40、`现场序列` 10、`落盘` 17、`计划原因码` 10、粘贴反转 1、`不改文本` 1、`读取选区` 1。
（"读取选区"那组会随前台/剪贴板是否被占而多一条或少一条，不同环境跑出来是 8868/8869，不是回归。）

两条变红实做（`--only=Qbar` 子集，做完还原并 md5 校验）：

- 摘掉 `Commit` 里 `if (composing) return Waiting(Composing)` → **7 条红**：现场序列的"组字中 ⇒ Waiting"与"组字中不许动文本"、
  落盘的"组字中 → Waiting(Composing)" / "组字中的原因" / "组字中不许动文本" / "组字中即使文本已到齐也只许 Waiting"、
  "不改文本：非 Ok 的每一格都返回 Target == null"。
- 把 `Plan` 里 `trace.LengthBeforeFromEnd(keyCount)` 换成 `text.Length − keyCount` → **3 条红**：
  "按键流判据：起点是测量值"（期望 0，实际 1）、"多吐出来的那个字跟着触发词一起被删掉"（实际 `；身份证号码`，多留一个全角分号）、
  "计划原因码：快照比屏幕还长 → BadSnapshot"。
  换个位置（`Commit` 里改起点）则 7 条红，含 `TextShrank` / `NothingOnScreen` / `SpanTooLong` 三格。
  **第三格是这次实验补出来的**：实验前全表"测量值"与"换算值"恰好相等（英文逐字输入 1 键 1 字），换回换算值一条都不红 ——
  那说明当时的断言集钉不住"测出来的"这件事，不是换算值对。所以新增了 ⑰ 那一格（同一段里比键数多吐一个字）。

### 真机验收（已做）

临时数据目录（`INPUTPLUS_DATA` 指过去、源目录只读）+ `CLP_QBTEXT=2` + `--qbar`，用真实 VK 事件手打 `；ipdv` 再按空格，
微软拼音自己组字：

```
[Qbar流] 输入键 key=ImeProcessed(155) 输入法键=Oem1(140) 组字=False 键数=0
[Qbar文本] 文本=[；] 文本长度=1 键数=5 组字=True 命中=;ipdv 原因=Ok 吞空格=0
[Qbar键] 继续等待 原因=Composing 键=5 起点=0 文本长度=5
[Qbar] 片段展开：;ipdv → 390 字（物理键判据 键=5 起点=0 跨度=5 正文=390）
[Qbar提交] 组字结束 送出长度=4 文本长度=390 落盘=1 待展开=0
```

输入框：打字前空 → 敲完 `ipdv` 仍只有 `；`（全在组字）→ 按空格后变成正文，**只展开一次**。
（如实记一笔：注入侧第一颗 `;` 会被"刚拿到前台"吃掉，脚本补敲一次才落 `；`；这是注入的取巧，不是产品行为。）

## v1.9.5 — 全角符号 + 输入法，qbar 里的别名换不出来

同一个别名 `；ipdv`，在别的窗口里能换出来，在 qbar 弹窗里换不出来 —— 差别在于**两条完全不同的展开路径**：

- 别的窗口：全局钩子 → 物理键缓冲 → 回删 + 注入（`HotkeyEngine.ObserveSnippet`）
- qbar 自己：就地替换控件里的文本（`TryExpandSnippetInPlace`）

半角、英文模式下两条路都是好的（v1.9.4 部署版日志里 `[Qbar] 片段展开：;ipdv → 390 字（就地替换，不走注入）` 一直在打）。出问题的只有"**全角符号 + 中文输入法**"这一格。

### 根因：判"这一下是不是真提交"的两格判据，某些输入法上同时落空

qbar 要在组字提交的那一刻判断"用户是打完了触发词"，判据原本只有两格：

```csharp
hadComposition || committedLength >= 2
```

某些输入法提交时三种证据一起消失：组字串从没通过 `OnCompositionUpdate` 报过（只发 Start/End）、字符在组字期间就进了控件、提交事件本身是空的。于是 `realCommit=false` —— 600ms 窗口不刷新、提交那一刻也不判；而提交前后 `Input.Text` 字符串没变、`TextChanged` 也可能不触发。**别名一次都不会展开。**

### 修法：加第三条证据，并把真正的替换推迟到文本落定之后

1. **第三证据 `Key.ImeProcessed`**：输入法接管的那一下按键，`e.Key` 是 `Key.ImeProcessed` 而不是 `Key.A`。本机实测连空格都带这个标记：

   ```
   [Qbar按键] 空格 key=ImeProcessed(155) ime=Space(18) 组字=True
   [Qbar提交] 组字结束 组字串长度=0 送出长度=4 在组字=True 有内容过=True 输入法键=True 跨时=375ms 算提交=1
   ```

   判据变成 `hadComposition || committedLength >= 2 || imeKeyWhileComposing`。旧的两参数重载**原样保留**，作为"去掉第三证据会退化成什么样"的活标本，并加了一组等价性断言钉住它。

2. **不在 `OnCompositionEnd` 里改文本**：那个回调挂在 `AddPreviewTextInputHandler`，是 Preview 阶段、控件**还在组字态**。在这一刻整段改写正文，紧接着的提交很可能把触发词再插一遍 —— 而这条路径真机上没法用 SendInput 复现，验不出来等于没验。改成只记账 + `Dispatcher.BeginInvoke(…, DispatcherPriority.Input)` 补判一次：那时本轮输入已处理完、组字已定稿、`Input.Text` 是最终文本。

3. **Esc 取消层**：用户按下 Esc 取消组字时，某些输入法仍会派发一次"看起来像提交"的 End。不加这层，按一次 Esc 就会把上一段输入的尾巴替换成别名内容（自检里那条断言写得很直白：尾部是一条完整合法触发词时，取消层没了就会真的展开）。取消证据记在窗口级 `PreviewKeyDown` 最前面，只记时间戳、不设 `e.Handled`、不 return —— 收起面板那条既有路径一个字没动。

### 顺带的 5 项优化

- **钩子宿主 READY 等待可早退**：原来盲等 2500ms。成功路径本来就不等满（READY 一到就返回），白等的是**失败路径** —— 宿主被拦/启动即崩/缺 `iphook.dll` 时进程早没了，`WaitAny` 却只认两个信号，固定坐满 2.5 秒才回退。那 2.5 秒里既没有窗口也没有热键，用户看到的是"双击后两三秒没反应，然后才出托盘"。现在 100ms 分片，一跳就能发现进程没了。另有 `钩子宿主等待结束：…，耗时 …ms` 一条日志，让这段耗时第一次可见（发布前实测成功路径 `耗时 312ms` —— READY 一到就返回，从来不等满预算；失败路径的早退由纯函数断言钉住，没在真机上人为制造宿主崩溃去验那 2.4 秒）。
- **钩子探针短路**：探针默认关，但实参字符串在调用前就拼好了 —— 这里是低级钩子回调，系统只给 300ms 预算，不该为关着的探针付 8 次 int→string 和 2 次十六进制格式化。改成开着时输出逐字节相同、关着时一次分配都不做。
- **"全机装了几套低级钩子"进日志**：拖拽这套自带键盘 + 鼠标钩子，主程序的钩子也在装。低级钩子是**链式**的，同一事件要依次过每一个回调。排"打字发飘""拖动卡一下"时这是第一个要排除的，而以前只有读源码才知道。
- **字体实例缓存**：`UiFamily` / `MonoFamily` 每次 get 都 `new FontFamily`。当前只有一处调用，实测成本是 0 —— 改它是因为 `Application.Resources` 里存的是**实例**，将来有人把字体接进资源绑定，没有缓存就会变成"每次取资源都换一个新对象"，WPF 侧字体回退链跟着重建。
- **`.gitignore` 收窄 + 文档漂移**：删掉六条 VS C++ 时代的产物目录规则（`[Dd]ebug/`、`[Rr]elease/`、`x64/` 等）。它们**一条都没在用**，却匹配**任意层级** —— 仓库里真出现同名源码目录就会被静默吞掉（这个仓库 2026-10-25 已经因为宽规则误删过一次 `icons/`，靠反编译才找回来）。删完立刻暴露了一处实证：`src/InputPlus.Localization/bin2/` 一直靠 `[Rr]elease/` 隐身。另修掉 `ACCEPTANCE.md` 等 6 处仍写着 `net7.0-windows` 的说明 —— 那条命令现在报 NETSDK1005，照着它验收的人会先怀疑环境。

### 自检

全量 `--selftest` **8843 通过 / 0 失败 / 按设计跳过 1**。净增 **47 条**断言：qbar 组字判据 20 条、Esc 取消 10 条、两/三参数判据等价性 8 条、钩子宿主等待 5 条、字体缓存 4 条。

三处"能真的红"都实做过：把 `IsRealImeCommit` 改回旧两格 → qbar 子集 128/3 失败；摘掉 Esc 取消层 → 3 条失败（含"尾部是完整触发词会真的展开"）；把 `DecideHostWait` 里 READY 那一格与宿主退出对调 → 红在"READY 与进程退出同时 → 仍按 READY 交接"（这一格判反 = 两套钩子同时装，按键会执行两次）。

### 仍待人工验收

**真机中文输入法"组字提交 → 别名展开"那一段**：沙箱送不了 TSF 组字（本机输入法会把 `ipdv` 转成汉字，触发词落不进控件）。沙箱里能证明的只有"第三证据在真机上取得到"和"普通打字不会被误判成提交"（普通打字实测 `跨时=0ms` 且连 Update 都不发，`算提交=0` 全程 0 次）。

排查口径：`CLP_QBTEXT=1` 看 `[Qbar提交]` 那行。真提交时若 `跨时=0~几毫秒`，可调小 `SnippetCompositionMinSpanMs`；若 `输入法键=False` 而 `在组字=True`（说明该输入法连 `ImeProcessed` 都不给），则需要退到"组字期间文本变化过"那一路，届时按日志再定。

## v1.9.4 — 删除失败不再"警告一下照加"：那条风险真的修了

1.9.3 的交付说明末尾留着一段"已记入文档、未改行为"的残留风险，用户当场回了一句：

> **「那这个问题为什么不修呢？一起修啊！」**

那句话是对的。原文是：

> 若 `DeletePaths` 失败而该路径已落盘，会再 add 一次 → append-only 出现同路径两条。
> 现在只记一行 `WarnOnce`，没并进问题字段。

### 根因：`delete` 失败之后继续 `add`，写出来的是**永久**的两条

两处都是同一个形状（`ReplayOps` 的 add 分支、`ApplyAndCommitLocked`）：

```csharp
if (TantivyApi.DeletePaths(stale) < 0)
    CoreLog.WarnOnce("删除旧索引条目失败", "…");   // 留痕
// 然后照加
```

upsert 的"先删后加"是**正确性**而不是优化（见 `ApplyUpsert` 的注释）。删除没成，
紧接着 `add` 出去的那一条就会和旧条目**并存**：tantivy 是 append-only，没有任何一步会回头合掉它。
后果是三条一起发生：

* 搜索里同一路径**两条**（历史现场的用户原话是"每个文件都出现两遍"，见 `SelfTest.QbarIndex` 里那条校准用例）；
* `stats().docs` 虚高、索引体积一路涨；
* **没有任何一本账记得** —— `Problem` 空、`DroppedDocs` 0、`Done=true`、`--index-status` 全绿。

### 修法：删不掉就**不写**，方向永远不翻

1. **唯一的删除出口 `TryDeletePaths`**：连试两次（杀软/同步盘的占用是瞬时的，本机现场
   `PermissionDenied` 一秒内自愈），失败回 `false` 并把原话留在 `_deleteError`。
   所有删除调用点（重放里的 delete op、add 前的删除、增量 upsert、纯删除）都过它 ——
   一处统一，才不会有下一处又写成 `WarnOnce` 之后照加。
2. **删不掉就不 `add`**（`ReplayOps` 的 add 分支、`ApplyAndCommitLocked`）：
   这一批/这一次尝试直接算失败。为什么选"少"不选"多"：
   * "少"这一侧**有账** —— 失败分支按 `atRisk - landed` 的实测差值记丢条，恒等式
     `盘上 + 丢条 <= 计划` 照样成立；
   * "少"这一侧**有修** —— `droppedDocs > 0` ⇒ `Done=false` ⇒ 下次启动重扫；
   * "多"那一侧两个都没有：账上干净、盘上脏、而且永远不会自己好。
3. **纯删除失败（watcher 报的删除）另走一条**：没有 add 要保护，"不写"保护不了什么。
   路径排进**失删重试队列**，下一次写入前**在 add 之前**再删一遍（`delete_term` 只吃它之前的
   add，位置排错就等于把刚写进去的一起删掉）。删掉了就清账；仍删不掉就记进
   `StaleLeftDocs`（**不并进丢条**：方向相反，并进去会让 `Done` 与退出码在这条毛病上说谎）。
   队列上限 4096 条，满了只记账不再排队。
4. **`--index-status` 新增一行"可能残留 N 条"**（降级报告同样带）：
   "已删的文件可能仍搜得到，或同一路径留下两条；下一次写入前会自动重试，也可 `--rebuild` 清"。

### 为什么 1.9.3 当时判"先不改"

当时的理由是"并进问题字段会让每次瞬时删除失败都写 `Done=false` + 整盘重扫"。
这个担心本身没错，但它把两件事绑死了：**"要不要记成丢条"** 与 **"要不要写重"**。
现在拆开：写重这一半直接靠"不写"消掉（不需要 `Done=false`），记账这一半
交给原有的失败分支实测口径 + 新的"可能残留"一行。代价只剩"这一批这次没写进去"，
而它本来就有账、有下一次。

### 代价说清

| 场景 | 1.9.3 | 1.9.4 |
|---|---|---|
| 删除瞬时失败（杀软捏一下） | 写入成功、索引多一条同路径旧条目（永久） | 这一批不写；watcher 下一次事件 / 校准 / 重扫补上；纯删除由队列自动补删 |
| 删除系统性失败 | 每条 upsert 都留一份重复 | 写入全部被拒 + `Problem` + 退出码 1（**能看见**，而不是悄悄长胖） |
| 重放里 add 前删除失败 | 重放"成功"、多一条重复 | 该次尝试失败 → 最多 3 次重试 → 仍失败则按实测差值记账 + `Done=false` + 重扫 |

### 自检：把这条不变式每次都真跑一遍

"删除失败"在健康机器上一次都不发生，不注入就只能等杀软偶然捏一下（30 轮碰不到一次）。
新增注入接缝（`SetDeleteFaultForTest`，只有自检会写），九条钉子：

* `索引：删除失败时这一批不写（宁可少一条，不写重）`
* `索引：删除失败不记丢条（这是「多」不是「少」）`
* `索引：删除恢复后下一次写入补上，且同一路径只有一条`
* `索引：删除失败时那一条还在（幽灵条目就是这样来的）`
* `索引：删除失败记进「可能残留」而不是丢条`
* `索引：下一次写入前补删掉幽灵条目（可能残留归零、条目消失）`
* `重放：add 前删除失败就不写（同一路径两条的唯一入口被堵上）`
* `重放：清单里还要 add 回来的路径不进重试队列（否则那个文件会彻底消失）`
* `重放：删除正常时幂等（条数不变、不写重）`

`--only=QbarIndex` **171 → 180** 项；`--only=LogThrottle` 仍 **82** 项（本轮没删纯函数，也没加）。
10 轮连跑：**180/0 全绿，每轮 `20 → 420`**。

### 还没做的（明确留在这里，不留成"文档里的行为"）

* 重放清单里"还要 add 回来"的路径不进重试队列（`QueueRetryDelete` 的注释写了为什么：
  队列只删不加，排队等于"过一会儿把它们删掉、但没人再加回来"，那个文件就彻底消失）。
  它们的旧条目靠"整份重放 + 失败分支实测差值 + 重扫"兜；
* 清账发生在删除**被 writer 接收**那一刻，不是提交成功那一刻：万一紧接着的提交失败、
  且 `Close()` 内部那次 commit 也没救回来，这一条删除会丢、幽灵再活一轮。
  两害相权取轻 —— 留在队列里等下一次，那条迟到的 `delete_term` 会吃掉之后 add 的同一路径
  （文档消失），比幽灵重得多。

## v1.9.3 — 自愈不再"跳过"，因为它跳掉的那 200 条没有任何账

**1.9.2 发版后 10 分钟就抓到它自己的静默丢口。** 同一个夹具（两线程各 upsert 200 条，
期望 `20 → 420`）连跑 30 轮，第 12 轮给出：

```
20 → 220（期望 +400，写回 200/200 条 · 丢条 0 · 问题 无 · 本轮自愈: 1 次
  · 最后一次 第 1 次重开+重放成功（重放 400 条，跳过 200 条，实际接收 200 条
    〔跳过分母：清单 add 200 · 删除 200 · 基线 220 · 实测增量 200〕））
```

`丢条 0`、`Problem` 空、`Done=true` —— 而索引里实实在在少了 200 条。
这正是 1.9.1 → 1.9.2 一直在消灭的那种"账本说假话"，只是换了个位置。

### 根因：`skip` 在 upsert 批次里**永远**不成立

`skip` 的判据（1.9.2 的 `ReplaySkipAdds`）是：

> 盘上增量 ≥ 清单里的 add 条数 ⇒ 整份都已落盘 ⇒ 这 200 条 add 可以整份跳过。

那 200 条**确实**落盘了（`Close()` 里的 `writer.commit()` 干的，基线 220 → 重开后 420，
"实测增量 200" 是真的）。问题在下一条：upsert 的留底清单里紧挨着还有 **200 条 delete**
（`ApplyUpsert` 的"先删后加"语义，`RetainForReplayLocked(docs, stale, added)` 把两者都留了底），
而 `ReplayOps` 对 delete 是**无条件执行**的：

```
delete 200 条（删掉刚被 Close 落盘的那 200 条）
→ 跳过 200 条 add（"已经在盘上了"）
→ 净 −200，而 skip 跳过的这些既不在 writer、也不在盘、也不会再被重放
```

判据不是不够严，**方向错了**：它数的是"盘上多了几条"，而重放的动作**既有加也有删**。
同一次重放里，让这批文档 durable 的那个动作会被紧随其后的 delete 撤销。

### 修法：`skip` 整个删掉，落盘基线改成"关之前现场数"

1. **`skip` 取消**（`ReplayOps` 的 `skipAdds` 参数一并删除，恒为整份重放）。
   重放本身是"先删后加"、幂等的，多放一遍只是多烧几百次 I/O；自愈本来就是稀有事件，
   这点 I/O 不值得为它冒一次静默丢失。
2. **落盘验证的基线改为每次尝试在 `TantivyApi.Close()` 之前现场数**（`landedBase = DocsIfKnown()`）：
   原来用 `_docs`（"上一次成功提交时多少条"），它在并发轮里可能正好停在**别的线程那一批提交之前**，
   于是把别人刚落盘的条数算成这一批的。现场数没有这个时间差；读不到（`-1`）则
   `measurable = false` —— 那一格只记客观已知的接收缺口，不猜、也不写"盘上只多 N 条"。
3. **删掉三个纯函数与其自检钉子**（`ReplaySkipAdds` 6 格 + `ReplayTailStart` 4 格 + 一条 r8 验收线）：
   函数没了还留钉子就是留一台会撒谎的仪器。`--only=LogThrottle` 因此 **93 → 82** 项，
   `--only=QbarIndex` 仍是 **171** 项。

### 实测（同一台机器、同一个夹具）

| 二进制 | 轮次 | `20 → 420` | 其它 |
|---|---|---|---|
| `dist/1.9.2/InputPlus.exe` | 44 | 42 | **2 轮 `20 → 220`**（丢条 0、`Done=true`、日志 `跳过 200 条`） |
| 本轮 | 40 | **38** | 2 轮 `0 → 0` + `PermissionDenied`（杀软捏 `.term` / `.fieldnorm`，写时就没进去，另一类环境债） |

40 轮里 28 次自愈、**0 行 `记丢条`、0 行 `跳过 N 条`**。

独立复核（另一位 QA，不看我的结论）**110 轮全部 `20 → 420`**（串行 18 + 6×6 并发 36 +
人为占文件制造拒写 56），其中 3 次真触发自愈；`--only=LogThrottle` 82/0、`--only=QbarIndex` 171/0；
110 轮里"跳过 N 条"与"记丢条"各 0 次。

复核还抓到**这一轮我自己引入的一处反方向回归**，已修：失败分支的基线我换成了"最后一次尝试
Close 前"的数，而 `atRisk` 是整份清单 —— 若第 1 次 Close 已落盘、之后几次重放失败，
会把已在盘上的 200 条**多记**成丢条（`盘上 + 丢条 > 计划`，且误写 `Done=false`）。
现在失败分支改用**第一次尝试之前**的 `firstBase`，每次尝试的落盘验证仍用各自的 `landedBase`。

### 顺带写清的两件事

* 1.9.2 那三条"实测总表"里的 `413,845 / 413,861 / 413,877` 是**不同轮次**的数字（工程师自跑与 QA 复测各一组），
  组内自洽、组间不可拼账；见第九章 9.8 的注。
* 失败分支的 `baseDocs` 同步改用现场基线：原来那本账同样借 `_docs`，会把别人的落盘算成自己的。

### 仍然没解决

与 1.9.2 第九章 9.9 的同一份清单，逐条未变（`ipidx` 一行没动、3–8 s 中长故障窗口未实测、
`EnsureQueryable` 不共享 3 秒暂停、自愈轮比基线少 1 条、成功分支"落盘不足"文案仍是死代码、
失败分支丢条在 `Stats()` 读不到时仍是上界）。**这一轮只删了一个会说谎的判据，没有新增能力。**

* **新增一处残留风险（复核提出，未改代码）**：`skip` 取消后每次重放都"先删后加"，
  于是 `DeletePaths` 失败（现在只 `WarnOnce` 后继续）而该路径**已落盘**时，会把它再 add 一次 ——
  tantivy 是 append-only，搜索里可能出现同路径两条。方向是**多**不是**少**，
  与本章修掉的静默丢条相反；`--only=QbarIndex` 的"恰好 +400"断言能抓到它。
  没并进问题字段，是因为并进去会让每次瞬时删除失败都写成 `Done=false` + 整盘重扫。

---

## v1.9.2 — writer 被 kill 不再作废整轮（自愈：换 writer + 幂等重放）

> 注：本节描述的 `ReplayTailStart` / `ReplaySkipAdds` 判据在 **v1.9.3 已被删除** ——
> 它会在 upsert 批次里跳掉没落盘的 add（见上一条）。本节其余内容（换 writer、先删后加、
> 补开熔断、`Done` 只认丢条）仍然有效。

v1.9.1 把"索引残缺被登记成完整"修好了 —— 它开始**说实话**。这一轮接着修的是
"为什么会残缺"：`tantivy` 的 writer 一旦因为 IO 错误被标成 killed，**这个 writer 就永远复活不了**，
而旧代码的选择是"整轮作废"。在这台机器上，这个选择的后果是**接近 100% 的失败率**：
零注入的干净基线连跑两次都只写进 349,866 / 102,495 条（计划 413,850）。

同一台机器、同一个夹具、同一天：

| 二进制 | 干净基线结果 |
|---|---|
| `dist/1.9.1/InputPlus.exe` | 349,866 条（丢条 4–6 万）、102,495 条 —— **2/2 失败** |
| 本轮 | **413,845 条 ×3，丢条 0，`Done=true`** |

### 根因：writer 死了不可复活，而"关掉重开"那一步自己会 commit

`src/ipidx/src/lib.rs:1144`：

```rust
pub unsafe extern "C" fn ipidx_close() -> i32 {
    if let Some(engine) = g.take() {
        let mut engine = engine;
        let _ = engine.writer.commit();          // ← 关索引时又提交一次
```

于是「关掉 → 换 writer → 重放」这条路有两个必须同时成立的约束：
重开之后**不知道**上一批到底落没落盘（只能数一遍），而重放**必须幂等**（写重了搜索里会出现两条一样的）。

### 修法（四层，每层都有实测）

**① 先删后加的重放。** 每个 add 之前先按路径 `DeletePaths`：真落过盘的被删掉再补一次，
没落盘的删不到东西照常加进去。重放起点由「重开后盘上比上次成功提交多出来多少」决定
（`ReplayTailStart` + `DurableAddsLocked`）；没有可信基线时**返回 0 而不是猜** ——
跳过多 = 静默丢文档，不跳只是多重放一遍（幂等），永远选安全的那边。

第一版按"只留尾巴"实现，自检立刻红两条（`isdir 位读回为真 → 0 条`、`校准前 19 → 第一次 0`），
根因就是上面那句 `close()` 自己 commit —— 于是改成**整批留底 + 重开后数一遍**。
留底上限 `24,000` 条（最坏 ~36 MB），超预算的那批不再留底并**如实记账**。

**② 补开熔断：`OpenEx` 1,377 次 / 2.6 秒 → 4 次 / 10 秒。**
第一版自愈上线后，QA 注入"永久拒写"打出 1,377 行 `打开文件索引失败`、521.8 KB 日志、
CPU 单核均值 135.6%。根因是熔断装错了地方：`_commitFailStreak >= 3` 才置位，
而永久拒写只产生 **1 次** commit 失败（之后 writer 已死，批次卡在 `AddDocsBinary`，`Commit` 再不会被调用），
streak 永远停在 1 → 每一批都发一次 `OpenEx`。修法是补开之前三道短路：
`_openFailStreak >= 3` → 暂停 3 秒、`ShouldTryReopen` 判宽限、补开失败单独计数。

| 指标 | 修前 | 修后（两次独立跑） |
|---|---|---|
| `打开文件索引失败` | 1,377 行 / 2.6 s | **4 行 / 10.0 s**、4 行 / 10.1 s |
| 明文日志总行 | 1,385 行（521.8 KB） | **18 行** |
| CPU 单核均值 | 135.6 %（峰值 182.8 %） | **82.1 % / 64.2 %** |
| 永久拒写一轮 | 19.03 s（被强杀） | **11.1 s 自行退出，rc 1** |

暂停取 **3 秒不是 30 秒**：30 秒会把"6 秒拒写结束后立刻补开、接着把剩下 386,775 条写进去"
这条路彻底堵死（扫描线程 10 秒后自停）。3 秒 + 按次数预算后，永久拒写一轮 `OpenEx ≤ 8`（实测 4），
而 2 秒窗口那一轮自愈确实发生在拒写窗口内（自愈 1 次、重放 221 条、`rc 1`）。

**③ 失败路径按实测差值记账。** 第一版按"整份清单"记丢条（宁可多记），QA 当场算出不自洽：

```
文档总数 386,775 + 丢条 32,087 = 418,862  >  计划 413,847
```

多出的 5,015 条**既在盘上又在丢条里**（它们被 `close()` 那句 commit 落了盘）。改成
`lostAdds = atRisk - landed`（`landed` 从盘上实测），四轮恒等式全部 `≤ 计划`：
`144,702 / 141,336 / 413,849 ≤ 413,850`。"救回来多少"单列一本账（「另有 M 条已重放补回」），
**不参与** `Done=true` 判定 —— 拿它抵丢条等于给"少了一截"开后门。

**④ 重放短收必须记账（QA 第三轮，中危）。** `AddDocsBinary` 返回的是**接收条数**，
而 `ReplayOps` 只判 `< 0`：磁盘被持续捏住时它短收（`0 ≤ got < docs.Count`），代码照样 commit
并 `return true` → `_replayedBack` 把「提交 400 条」记成「救回 400 条」，损失的 400−got 条
**没有任何一本账记得**。QA 现场：两次"重放 400 条成功"，盘上只多 201 条 / 2 条。

现在：`got < 0` 才放弃；短收不中断（顺序没坏），按 `shortfall = planned − accepted` 记丢条、
`_replayedBack` 记 `totalAdds − shortfall`，自愈日志同时打「实际接收」：

```
第 2 次重开+重放成功（重放 400 条，实际接收 221 条，179 条记丢条）
```

无短收时文案与旧版逐字一致（`重放 5,000 条`），既有日志断言与 1:1 计数不受影响。

**⑤ 但短收记账接不住真正的那一半 —— 而 QA 把它抓出来了。** `add_docs_common`
（`src/ipidx/src/lib.rs:1348-1376`）只对空路径 `continue`，其它写失败一律 `return -5`：
所以"盘被捏住"**从不产生短收**，它产生的是「全接收了、只落了一部分」。现场（3/3 复现）：

```
索引已自愈：第 1 次重开+重放成功（重放 400 条）
[FAIL] 索引：并发写入后条目数正确 → 20 → 221（期望 +400）
```

`plannedAdds == acceptedAdds == 400` ⇒ 短收算出 0 ⇒ `CountDroppedLocked` 一次没调 ⇒
**199 条没有任何一本账，而 `Done` 会照写 `true`**（`RoundIncomplete` 四条判据全 false）。

199 条是这样溜走的：`skip = CurrentDocCount() − committedDocs`（旧 `DurableAddsLocked`）
把**一个总数**当成了**留底清单的前缀长度**去跳过。一旦这个差值高估，它就把"其实没进盘"的
199 条当成"已经落盘"跳过 —— 被跳过的文档既不进 writer、也不进盘、重放清单还会被
`ForgetPendingReplayLocked` 放掉，**三本账一本都不进**。

改法三条：

* **`skip` 只有两档**：`grew >= totalAdds` 才整份跳过，`0 < grew < totalAdds` **一律 0**。
  `skip=0` 不会写重（重放是先删后加、幂等的），只是多烧一点 I/O；跳错一次是静默丢文档。代价差一个数量级。
* **`Commit()` 返回 0 不算成功，数一遍盘才算**（`LandedSince`）：落不全就 `skip=0` 整份重放一次，
  仍不够才 `break` 到失败分支按 `atRisk − landed` 记账 —— 能救回来却记丢，和救不回来如实记丢，是两种性质。
* **落盘缺口必须变成丢条**（`ReplayBooked`，`Done` 的唯一信号源）：
  `booked = min(planned, max(短收, 落盘缺口))`，`booked > 0` ⇒ `droppedDocs > 0` ⇒
  `RoundIncomplete` 自动为真 ⇒ 不写 `Done=true`。`RoundIncomplete` **一行未改** ——
  它一直是对的，错的是喂给它的 `droppedDocs` 是假的。

另加第三态 `DocsIfKnown()`：`Stats()` 读不到时回 **-1**（读不到和"索引是空的"都回 0，长得一样）。
测不出就 `measurable=false`、只记客观已知的短收，**不按"盘上一动不动"猜** ——
那种局面 `writerClosed` 已为真、`Done` 本来就写不出去，而记满会撑破 `盘上 + 丢条 <= 计划`。

同一份自检、只换二进制的前后对照：

| 二进制 | `--only=QbarIndex` |
|---|---|
| `f914422`（改前） | 8 轮栽 **2** 轮：`20 → 221`（与 QA 现场逐字一致）、**`20 → 22`**（skip 吃掉 398，同一根因更狠） |
| `33a80b4`（改后） | **6 轮 6/6 `20 → 420`**，丢条 0，全部 171/0 |

主路径验收（`--index-status --rebuild` 真扫 C:\ D:\，第 10 秒 `icacls` 捏住索引目录 4 秒）：

```
状态:   本轮没建完，但索引已恢复可搜：79,601 个文件、5,569 个目录
写入异常: 本轮丢条 62,284 条（另有 5,461 条已重放补回）
文档总数: 85,170   文件/目录: 79,601 / 5,569   退出码: 1
state.json: { "Done": false, "Completed": [], "Roots": ["C:\\","D:\\"] }
```

### 这一轮的实测总表

| 场景 | 结果 |
|---|---|
| 干净基线 ×3（零注入） | **413,845 条 / 丢条 0 / `Done=true`** |
| 58 ms 瞬时拒写 | 自愈 3 次、重放 5,000 条、**413,849**、丢条 0、`Done=true`；`--qbar-query` 抽查 40/40 与 2/2 全唯一（无写重） |
| 12 次自愈压力轮 | `413,845 = 250,000 + 163,845`、零丢条 |
| 2 s 拒写 | 自愈 1 次、重放 221 条、丢条 68,348、`rc 1` |
| 6 s 拒写 | 可搜 **72,738** 条、丢条 71,964、`rc 1`、`Done=false`（旧版同条件静默丢 79.8% 且写 `Done=true`） |
| 永久拒写 ×2 | `OpenEx` 4 次、日志 18 行、11.1 s 自行退出、`rc 1`、`Completed: []` |
| 主路径 3 轮、25 次自愈（终版） | **`盘上 == 计划` 413,861 ×3**、丢条 0、`Done=true`；`另有 8,733 / 11,013 / 6,140` 与逐条重放之和**逐项相等** |
| 主路径 9 s 全程拒写（终版） | `193,523 = 162,055 + 31,468`、丢条 72,875（另有 6,824）、`Done=false`、`FinishedAt=0001-01-01`、`rc 1` |
| 失败分支口径（终版，**上界**） | `索引写入器换了 3 次都没救回来…5,035 条记入丢条`。这一格要读准：那轮收尾那次重开被 3 秒暂停**闸掉了**（`tryFinalReopen=false`，且 `NoteOpenFailure` / `RememberOpen` 都在闸内 ⇒ **一行日志都不打**，所以"没有失败行"不等于"成功"），于是 `Stats()` 读到 0 是**读不到**、不是量出来是 0，`5,035` 是**按整批计的上界**。`72,875` 里走同一支的部分同理；其余约 67,840 来自 `FlushBatch` 整批记账（那批从没进 writer，`batch.Count` 是精确的） |
| 夹具 `20 → 221` 现场（改前 vs 终版） | 改前 8 轮栽 3 轮（`20 → 221` / `20 → 22` / `20 → 220`）；**终版 19 轮 19/19 `20 → 420`**，`记丢条` 0 行 |

恒等式三处逐字相等：`413,849 = 249,999 + 163,850`、`72,738 = 68,020 + 4,718`、
`413,850 = 250,000 + 163,850`。

### 顺带修掉的三件小事

* **`--index-status` 退出码**：丢条 > 0 现在返回 **1**（原来丢 32,087 条也返回 0）；
  `Done=false` 与 `Problem` 非空同样返回 1。四行退出码矩阵写在 `QbarSearchCli.cs` 的注释里。
* **`--index-status` 会永久挂住**：`RunIndexStatusCore` 补了 `EnsureQueryable("索引体检")`，
  索引停在"未打开"时体检自己补开，不再挂死。
* **自检往 `%TEMP%` 漏索引目录**：`PublishForTest` 每建一个夹具索引就开一个
  `%TEMP%\inputplus-qbar-idx-<guid>`，**从不删除** —— 清出 **2,484 个 / 309 MB**。
  现在记名单 + 收尾统一删（先 `Close` 再递归删），判据只认"最后一段目录名以前缀开头且前缀后还有内容"，
  且只删本进程记过账的路径（不去 `%TEMP%` 按前缀扫 —— 会删掉另一个正在跑的自检进程的目录）。

### 自检

* `--only=LogThrottle`：**93 通过 / 0 失败**（24 → 51 → 58 → 65 → 78 → 86 → 93）。
  本轮新增的钉子：`RoundIncomplete` 七例、`IsFixtureDir` 六例、`BackoffDelayMs` / `IsWriterKilledError` /
  `ReplayBudgetExceeded` / `ReplayTailStart` / `HealLogDue` / `ShouldTryReopen` / `ShouldHealOnAddFailure`、
  `ReplayShortfall` 七例、`ReplaySkipAdds` 六例 + 一条验收线 `20 + (400 − ReplaySkipAdds(400,199,20)) == 420`、
  `ReplayLandedShort` 六例、`ReplayBooked` 十二例、`ExpectedGrow` 三例。
* `--only=QbarIndex`：**171 / 0**（19 轮里 17 轮干净，2 轮挂在夹具 store 的 `PermissionDenied`）
* 全量：三次 8,732/30、8,763/1、8,762/2 —— **没有一次 0 失败**，但失败项全是夹具 store 的
  `.idx/.pos/.term/.fast` `PermissionDenied`（杀软实时扫描），且**未改动的 `dist/1.9.1` 跑同组也偶发**
  （3 轮 1 挂 vs 新二进制 8 轮 2 挂，同量级）。按环境债归档，不改索引逻辑。

### 仍然没解决（别当成已修）

1. **触发链还在**：`PermissionDenied` → `An index writer was killed` 仍然会发生，`ipidx` 一行没动。
   本轮修的是"它一死整轮就废"，让失败降级成"慢几百毫秒 + 账目如实"。
2. **3–8 秒中长故障窗口没有实测**（只测了 58 ms / 191 ms / 712 ms / 2 s / 6 s / 9 s 全程）。
3. **`EnsureQueryable` 不共享那 3 秒暂停**，只吃 1 秒节流；大盘拒写 + 并发查询时查询侧仍可能每秒 1 次 `OpenEx`。
4. **自愈轮比干净基线少 1 条**（413,849 vs 413,850，丢条 0），方向是"漏"不是"重"。
5. 失败轮 `state.json` 的 `StartedAt == FinishedAt` 只剩"复用已就绪索引"那条路还在。
6. **成功分支的"落盘不足"文案与那五个数（提交/接收/删除/期望净增/实测净增）目前打不出来**：
   分母统一之后，落盘不足会先 `break` 到失败分支，所以成功路径的 `landedShort` 恒 0。
   代码留着是**防御性**的（防止将来有人把"验证"与"记账"再拆成两个分母），但别指望它在日志里出现；
   真正的缺口在失败分支的「索引写入器换了 N 次都没救回来」那行，口径是 `atRisk − landed`。
   下一轮若要让仪器活，把它搬到失败分支。

详见 `docs/OPTIMIZATION-REVIEW-2026-12-11.md` 第九章。

---

## v1.9.1 — 别名在 Qbar 里用全角/输入法不展开（第五轮，根因在宿主进程）；控制通道从未启动

用户报的是老问题：Qbar 弹窗里用**全角触发符**、或者**配合输入法**打触发词，别名不展开。
前四轮（v1.7.88 / v1.7.99 / v1.7.100 / 1.9.0 基线）都在修主进程这一侧的判据，
这一轮用 1.9.0 真实二进制在沙箱里复现，日志把方向直接翻了过来。

### 根因一：闸门是进程内的，而钩子在另一个进程

`AppHost.StartHookHost` 里 `bool wantRelay = elevated` —— **非管理员**运行时钩子装在
`--hookhost` 宿主进程里，`HotkeyEngine.ObserveSnippet` 也在宿主里跑。而 Qbar 的
「片段展开归我」闸门 `SnippetScope` 是**进程内静态量**，宿主看不见。于是两条路同时活着：

```
13:31:55.820 [片段] 预装吞空格：缓冲区命中 ;zzqd，下一颗空格在原生层吞掉
13:31:56.239 [注入#1] backspace↓ ×5
13:31:56.555 [Qbar文本] 文本=[SANDBOX-OK] 待分隔符=1 … 命中=否
```

宿主把搜索框里的字删了、正文也注入了，Qbar 的就地替换**每次扑空**；再打一轮就是
`SANDBOX-OKSANDBOX-OK`（正文贴两遍）。

修法：主程序控制管道上新增 `SNIPSCOPE 1/0`，宿主收到后对自己的闸门做同样的进出，
并**同时**调 `YieldSnippetToPopup()` 撤掉已预装进 iphook 原生表的那颗空格
（只设闸门挡不住它，那颗空格会被原生层吃掉、连 TextBox 都收不到）。

配套两条兜底，因为 `SNIPSCOPE 0` 是**状态**不是心跳，丢一次就会"关掉 Qbar 之后
哪儿都不展开别名"，而用户只能重启：

* `HookHost.OrphanScopeExpired`：闸门开着、前台连续 3 秒不是本程序 ⇒ 自动收回；
* 宿主 READY 时若 Qbar 已接管则补投一条（`--qbar` 启动可能赶在宿主就绪之前）。

### 根因二：宿主的控制通道线程 `new` 出来就没 `Start()`

```csharp
_ = new Thread(() => { … CAPTURE / ENABLED / SUSPEND / SWALLOW / REHOOK … })
    { IsBackground = true, Name = "HookHost.Ctl" };   // ← 少了 .Start()
```

也就是说钩子模式下这些命令**一次都没生效过**，而且不报错、不写日志：

| 命令 | 本意 | 实际（1.9.0 及之前） |
|---|---|---|
| `CAPTURE 1/0` | 录键期间宿主停止吞键 | 录 Caps/Tab 仍被吞，录不到 |
| `ENABLED 0` | 托盘"暂停" | 暂停后宿主照常吞键、照常触发 |
| `SUSPEND` | 录制中挂起引擎 | 无效 |
| `SWALLOW 0/1` | 钩子失效时先放行按键 | 无效 |
| `REHOOK` | 宿主重装被摘掉的钩子 | 无效（日志说"让宿主重装"，宿主没动） |

现场证据：主进程发出 `SNIPSCOPE 1` 之后，管道服务端连"已连上"都没有 —— 客户端没人 `Connect`。

### 根因三：`OnCompositionEnd` 不是"输入法提交"

WPF 对**普通键盘输入**也派发 `PreviewTextInputStart/Update/TextInput`，只是
`CompositionText` 为空。而 T6 那轮把 `OnCompositionEnd` 当成"用户提交了组字"，无条件刷新
600ms 提交窗口并当场展开 —— "提交"于是退化成"刚敲了一个字"：

```
13:49:09.025 文本=[;]     待分隔符=1     ← 第一个字就"有分隔符"
13:49:09.245 文本=[;zzqd] 待分隔符=1 命中=;zzqd  ← 还没按空格就展开
13:49:09.602 [Qbar按键] 空格 … 文本=[SANDBOX-OK]  ← 用户按的空格多出来
```

三条用户能直接感知的后果：**没按空格就展开**（违背 `ExpandOnSpace`）、展开后**多一个空格**、
想接着打 `;zzqdx` 时触发词已经被换掉。

修法：纯函数 `QbarWindow.IsRealImeCommit(hadComposition, committedLength)` ——
只有"之前真有组字内容"或"这次送出 ≥2 个字"才算输入法提交；普通打字走回"按空格才展开"的正路
（空格键本身会把这一颗吞掉，屏幕上不会多出来）。

### 验证

* `--selftest --only=QbarSnippet`：**100 项全过**（原 96 项 + 新增 16 条宿主闸门钉子 +
  4 条 `IsRealImeCommit` 钉子）；
* 沙箱端到端（新二进制，三轮 + 收起面板）：

```
宿主让开(SNIPSCOPE 1): True        宿主收回(SNIPSCOPE 0): True
宿主抢跑(预装吞空格): False  ← 修复前 True
宿主回删(backspace↓): False  ← 修复前 True
Qbar 就地展开次数: 3（三轮各一次，没有贴两遍）
```

* 详细根因、日志与未覆盖项见 `docs/fix-qbar-snippet-host-scope-2026-12-11.md`。

> 仍待人工验收：真实中文输入法**组字提交**那条路（沙箱送不了 TSF 组字）；
> 以及 `CAPTURE` / `ENABLED` / `REHOOK` 首次真正通到宿主之后的行为
> （录 Caps 能不能录到、托盘暂停是否真的停）。

### 顺带修掉：索引写入失败会把自己记成"一切正常"，还把日志刷爆

这一轮排查时用 `--export-log` 把沙箱的加密日志解成明文，数出来的结果比 bug 本身更难看：

```
总行数 6578
 6458  写入索引失败：写入文档失败：An error occurred in a thread:
       'An index writer was killed.. A worker thread encountered an error (io::Error …) or panicked.'
```

**98.2% 的日志是同一句话。** `app.log` 1.96 MB，贴着 `CoreLog.MaxBytes = 2MB` 的轮转线，
而轮转是 `File.Delete` —— 它会在用户报"搜索坏了"、最需要那份日志的时候，**把真正的历史日志删掉**。

三个问题叠在一起：

1. `QbarIndex.FlushBatch` 写失败时是**裸 `Warn`**（失败可预期、但每批都会重来），
   而 `CoreLog` 当时只有 `Swallow(Exception)` 带 60 秒节流，字符串告警没有出口；
2. 失败后不清 `_ready`，`--index-status` 继续报"N 个文件、建于 …"——**状态页说谎**；
3. 更糟的是收尾那一处照样写 `Done=true` 的 state.json。writer 死了那次扫描一条都没落进索引，
   这个完成标记却告诉下一次启动"这棵子树建完了、别扫了"，**索引永久空着**，
   用户唯一的自救是手动点「重建索引」。

修法三处，判据都收在纯函数里：

```csharp
// ① 节流出口（CoreLog），与 Swallow 同语义：同一场景 60 秒一条
CoreLog.WarnOnce("索引写入失败", _problem);

// ② 判死：连续失败 3 批，或 writer 已被显式关闭（CurrentDir 变空）
internal static bool WriterDeadOnFailure(int consecutiveFailures, bool writerClosed)
    => writerClosed || consecutiveFailures >= WriteFailureStreakForDead;

// ③ 收尾：这一轮没建成就绝不写 Done=true，也不写目录快照（快照留着同样会让下次跳过补扫）
internal static bool RoundIncomplete(bool lastFlushOk, int consecutiveFailures, bool writerClosed)
    => !lastFlushOk || WriterDeadOnFailure(consecutiveFailures, writerClosed);
```

> **这段我第一版写错了，得记下来**：最初的判据是"`TantivyApi.CurrentDir` 变空 = writer 死了"。
> 查 `TantivyApi.AddDocsBinary`（`TantivyApi.cs:296-300`）才发现 —— 它失败时**只 `return -1`，
> 不调 `Close()`**，而 `CurrentDir` 只在 `OpenEx` / `Close()` 里清空。所以 Rust 侧 writer
> 被杀之后 `CurrentDir` 一直是满的，那条判死**在真实现场永远不触发**，整条修复等于只做了日志节流。
> 现在主判据是"连续失败批数"，`CurrentDir` 只留作"确定死了"的快路径。

正文索引 `ContentIndex` 有同一处毛病（写失败后仍 `WriteState(done:true)` + `_ready=1`），一起修了：
新增本轮的 `writeFailed` 判据，失败时状态写「失败」、`ready` 保持 0。

节流同时铺到另外四个会重复告警的点：输入法静默期拦注入、建议热键被占用、
加密日志多进程并发写、索引提交/删除/重扫失败。

**故意没做**：写入失败后提前终止本轮扫描。那要把"取消"信号穿过 worker 的
`IsRoundStale` / `RecordScanRootResult` 那一套记账，风险远大于收益 ——
日志已经压到 1 条/分钟，状态页也不再撒谎，剩下那点空转是有限且可见的。

验收：

```
--selftest --only=LogThrottle:  22 条钉子全过（WarnOnceDue 五边界 + WarnOnce 只写一条
                                + 判死规则五例 + 收尾判定四例）
--selftest（全量）:             8729 通过 / 0 失败 / 1 按设计跳过
```

> 审查全文（含 P0–P2 分级与"已核实不是问题"那张表）见 `docs/OPTIMIZATION-REVIEW-2026-12-11.md`。

### 真机故障注入：同一台机器上又查出两处（比上面那条更值得修）

前面三处都靠读代码推断。2026-12-11 以管理员权限在**隔离数据目录**（`INPUTPLUS_DATA` 指到
`%TEMP%`）里跑了真实的端到端注入，不再碰用户现成的索引。基线先立住：

```
--index-status（隔离目录，首次全量建）
  66 秒 · 307,189 条 · 170,506 文件 / 136,683 目录 · 106.0 MB · 段数 116
  枚举 3019 ms · 写索引 6836 ms · watcher 6 个根全部实时 · 查询 p50 6.3 ms / p95 21.6 ms
  日志：1 条记录
```

然后在**写入阶段**注入（`icacls <索引目录> /deny <用户>:(OI)(CI)(WD,AD)`，等价于"杀软把目录捏住"
或"盘变只读"），查出两件事：

#### ① 收尾把 `Flush(force: true)` 的返回值**丢掉了**

```csharp
Flush(force: true);          // ← 返回值没人接
… 后面照样写 Done = true 的 state.json
```

`CommitLocked` 失败时会把这一批的条数**原样加回 pending**（不丢数据，但也没落盘）。
所以"停在最后一万条上"的现场 —— 进程被更新程序杀掉、杀软正好捏住 `.store` 那一秒 ——
索引缺一截，`Done=true` 却照写。下一次启动读到它就再也不补扫，**和 writer 中途死掉是同一个结局，
只是从另一扇门进去**。这条路不需要任何罕见竞态，一次瞬时占用就够。

修法就是别丢返回值，并把它并入收尾判据（`RoundIncomplete`）。

同一处野路子还有第二份：`MarkDirtyAndRescan` 里 `Flush(force: true)` 之后**无条件**
`Volatile.Write(ref _ready, 1)` + "索引已就绪"。那条改的是"不动 ready、但别再说就绪" ——
增量重扫失败时索引里的旧内容仍然可搜，把 `ready` 打掉会把"落后一点"升级成"完全搜不到"。

#### ② `--index-status` 在这个现场会**永久挂住**

注入之后那个进程跑了 **8 分半**：CPU 恒定 54.03 秒不再增长、13 个线程、`clp-index-status.txt`
从没更新、退出码永远不出现。删掉 ACL 也不再恢复。

链条是：索引目录在**打开之后**被拒写 → 原生 `commit` 卡在 Rust 侧的文件操作上不返回 →
`EnsureIndex` 那 300 秒上限到点后主线程去调 native `Stats()` → 跟着卡死 → 写报告那一行永远到不了。

**一个用来排障的命令卡死，比报错更糟：用户手上唯一的证据没了。** 所以给 `--index-status`
加了一道 360 秒硬时钟（`IndexStatusBudgetMs`）：正文跑在后台线程，到点就把**托管侧一定读得到**的
那部分交出去 —— 状态 / 问题 / 是否在建 / 条数 / watcher / 快照，外加一句"原生调用没返回，
最常见原因是目录被拒写或被隔离" —— 并以退出码 2 结束。

#### ③ `_writerDead` 立起来了，**却没有任何人读它**（上一轮我自己留的洞）

上面①的修法是"把 writer 死亡这件事记下来，收尾就不许写 Done=true"。当时立了一个
`_writerDead` 标志，注释里写着"收尾处据此拒绝写 Done=true"。**收尾那一处并没有读它** ——
它读的是 `TantivyApi.CurrentDir.Length == 0`（另一个信号）。

真机日志把这个现场留得很完整（`ip-fault-run2`，隔离目录 + 目录拒写）：

```
15:29:56 [WARN] 写入索引失败：写入文档失败：… An index writer was killed.
15:30:35 [WARN] 提交索引失败：commit 失败：PermissionDenied … "拒绝访问。"
15:30:47       收尾：Flush(force:true) 成功 → 连续失败计数被清零 → 判定"建完了"
```

那一轮的 `state.json` 是 `Done: true`、`Completed: ["C:\\","D:\\"]`，而盘上只有
**127,873 条**（应有 307,200 条）。收尾看到的是"最后一批成功、通道现在活着"，
这一轮实际丢了 58% 的文档。

根因是判据用了一个**连续**计数（成功一批就清零）去回答一个**单调**问题
（"这一轮有没有丢过东西"）。修法是把两个单调量补进来：

```csharp
internal static bool RoundIncomplete(bool lastFlushOk, int consecutiveFailures, bool writerClosed,
                                     bool writerDead, long droppedDocs)
    => !lastFlushOk || writerDead || droppedDocs > 0
       || WriterDeadOnFailure(consecutiveFailures, writerClosed);
```

配套三处，缺一处这条修复就还是"只给测试看"：

| 配套 | 为什么缺不得 |
|---|---|
| `_droppedDocs` 单调计数（整批拒收 + 短收都记） | `_writeFailStreak` 会被任意一次成功清零，丢掉的条数不会 |
| `_writeFault` 整轮留痕 | `_problem` 在 commit 成功时会被清空，那时状态行会只剩一句"索引建立失败：" |
| 停扫宽限 `WriterDeadGraceMs = 10s` | 判死即停会把"能搜到十二万条"换成"一条都没有"；真实现场是**时好时坏**（同一轮 280 批被拒、仍有 129,853 条落盘） |

还有一处可用性倒退，我自己改出来又改回去了：判死时清 `_ready` 的本意是"别让状态页谎报
一切正常"，但那会让"缺一截"直接掉到"什么都搜不到"。现在收尾按真实条数
`RefreshCounters(commit: false)` 把 `ready` 恢复回来 —— 状态行已经说了"建立失败 + 丢条 N"，
谎报问题解决了，不该再拿可用性去换。

#### ④ 同条件 A/B：旧版会说"已就绪"，新版说实话

同一分钟、同一台机器、同样的隔离目录，只换二进制：

| | 1.9.0（旧） | 本轮修复后 |
|---|---|---|
| 状态行 | `索引已就绪：82,850 个文件、47,003 个目录` | `索引建立中断：… An index writer was killed` |
| 文档 | 129,853（应有 ~307,000） | 75,620，并单列`写入异常: 本轮丢条 67,287 条` |
| 完成标记 | `Done: true`、`Completed: ["C:\\","D:\\"]` | **未写**（下次启动重扫） |
| 退出码 | 0 | 1 |
| 日志 | `writer was killed` **280 次**（WarnOnce 节流后仍这么多） | 同样原因，只是不再埋着 |

注意左边那一行：**旧版跑到 42% 就收工，还告诉调用方"已就绪"**。这正是要修的东西 ——
不是"重建慢"，是"残缺的索引被登记成了完整的"。

#### ⑤ 顺带修掉一处混算的配额（会让枚举静默截断）

```csharp
if (Interlocked.Read(ref _dirs) + dirs >= MaxDirs) continue;    // 旧
if (Interlocked.Increment(ref _roundDirs) > MaxDirs) { … }      // 新
```

`_dirs` 是"**索引里现在有多少个目录**"（`RefreshCounters` 每次 commit 后从原生 `Stats()` 刷回来），
`dirs` 是"**这一根扫到了多少个目录**"。两个口径不同的量相加去比 `MaxDirs`，两种读法都错：

· 扫描中 `_dirs` 一路涨 → 判据实际等于"2 × 已扫目录数"，上限在扫到十万个目录时就被用光；
· 整根重扫 / 增量重扫时 `_dirs` 是上一轮的存量 → 配额凭空少掉十几万。

两种都会让枚举**静默**停在一个随机目录上，后面的整棵子树连文件带目录一起消失。
现场证据：同一条命令跑两轮，一轮的快照里有 146,381 个目录、另一轮只有 119,841 个，
且后者是前者的**真子集** —— 少的 26,540 个非空目录不是"新建的"，是被跳过的。

配额本身（防跑飞）是对的，现在只看本轮计数，并且撞上限时
`--index-status` 会明说"索引已达上限、索引不全"，不再假装完整。

#### ⑥ 没有解决的：writer 为什么会被 kill

到这一步必须说清楚**边界**：上面修的是"后果"，不是"原因"。writer 被 kill 的触发条件
在这台机器上仍然存在，而且不是测试环境特有 —— 用户正在运行的实例
（`D:\software\myself\InputPlus Data`，v1.9.0）当天日志里就有：

```
13:21:18 [WARN] 提交索引失败：commit 失败：PermissionDenied … "拒绝访问。"
13:56:24 [WARN] 增量写入失败：… An index writer was killed.
```

`PermissionDenied` + `An index writer was killed` 是同一个链子的两端：段文件在被写入的
那一瞬间被别的进程捏住（实时扫描 / 同步盘 / 备份工具），Rust 侧 writer 线程随之死亡。
下一步该做的是"写索引时对段文件加占用退避重试"，那是**另一个改动**，本轮不夹带。

#### ⑦ 自检每跑一次，往 `%TEMP%` 里漏一个索引目录

收尾清理测试残留时发现的，顺手量了一下：`%TEMP%\inputplus-qbar-idx-*` 有 **2,484 个、309 MB**。

`PublishForTest` 每次都给夹具索引开一个**新**目录，而且必须新 —— 复用同一个名字会和上一轮
没放干净的句柄打架（火绒会瞬时捏住段文件，`OpenEx` 直接 `PermissionDenied`）。
但开完从来没人删：

```csharp
string dir = Path.Combine(Path.GetTempPath(), "inputplus-qbar-idx-" + Guid.NewGuid().ToString("N"));
Directory.CreateDirectory(dir);      // ← 这就是全部的"生命周期管理"
```

一个自检进程跑一轮会开好几个；CI 每跑一次留一批。单个目录 ~124 KB（`meta.json` +
`.store/.idx/.term/.pos/.fieldnorm/.fast` 各一份），看着不多，两年下来就是几百 MB 的垃圾
落在用户机器的临时目录里 —— 而且**没人知道它们是谁的**，因为目录名里没有程序名以外的线索。

修法：建的时候记进 `_fixtureDirs`，`SelfTest.Run` 写报告前统一删（先 `TantivyApi.Close`，
Windows 上段文件被 writer 持有，直接删会留下半个目录 —— 那比不删更糟，下次 `OpenEx` 读到残缺索引）。

判据抽成纯函数 `IsFixtureDir` 并钉了 6 条断言，因为这个动作**会删目录树**：
判据错一次的后果不是"少删一个"，而是"删掉别人的目录"。所以：
只认**最后一段目录名**的前缀、前缀后面必须还有内容（只有前缀的那个不是我们建的）、
不碰 `ip-selftest-*` 这类别的程序的临时目录、空串/null 一律不认。

实测（本轮）：

```
跑前 %TEMP%\inputplus-qbar-idx-* : 2,484
--only=QbarIndex 连跑三轮        : 每轮 [观测] 已清理本轮夹具索引临时目录 2 个
跑后                             : 2,484        （净值 0，不再增长）
```

### 再修一处：闸门命令是**状态**，却放在一条**会丢**的队列里

顺着上一节查"还有没有同类问题"时发现的，属于上一轮修复留下的洞：

```
private bool SendHookHostCommand(string command)
{
    if (_hookHostCommands.Count >= HookHostCommandLimit) return false;   // 上限 32，满了直接拒收
    _hookHostCommands.Enqueue(command);
    return true;
}
```

`SNIPSCOPE 1/0` 和 `CAPTURE` / `SWALLOW` / `REHOOK` 共用这条队列。这几种命令的语义根本不同：

| | 丢了会怎样 |
|---|---|
| `CAPTURE` / `SWALLOW`（事件） | 少一次动作，下一次还会发 |
| `SNIPSCOPE 1`（状态） | 宿主以为闸门没开 → **两条路同时展开，正文贴两遍**（就是用户报的那个 bug） |
| `SNIPSCOPE 0`（状态） | 宿主的闸门**永远开着** → **关掉面板之后哪儿都不再展开别名**，只能重启 |

而且当时唯一的兜底 `OrphanScopeExpired` 判的是"前台不是本程序"——
用户收起面板后回到自己的设置窗口时这条判据不成立，兜底不会触发。

修法：状态走单独的"最新值"槽（最后写入者赢，与事件语义正好相反），
推不出去就留在槽里，由 3 秒一次的钩子流量巡检和管道重连后各重发一次：

```csharp
internal static bool TryFlushScopeState(ref int pending, Func<string, bool> send)
{
    int value = Volatile.Read(ref pending);
    if (value < 0) return true;                     // 没有待发
    if (!send(SnippetScopeCommand(value == 1))) return false;   // 推失败 → 值原样留着
    Interlocked.CompareExchange(ref pending, -1, value);        // 只清"我推出去的那个值"
    return true;
}
```

`CompareExchange` 那一句不是多余的：用户快速开合面板时，推的过程中状态可能已经翻了，
新值必须留着，不能被当成"已发送"。

验收：`--selftest --only=QbarSnippet` **103 项全过**（原 100 + 3 条新钉子：
没有待发 → 不发 / 推成功 → 清槽 / **推失败 → 槽里的值原样留着**）；
全量 **8717 通过 / 0 失败 / 1 按设计跳过**。

> 索引那组用例偶发 `PermissionDenied` 是老现象（`docs/SELFTEST-NOTES.md` 第 1、2 条）。
> 这次按第 4 条的姿势比过基线：**未改动的 1.9.0 发布二进制三次里也失败过一次**，
> 改动后的二进制同组用例三次全绿 —— 是环境，不是改动。判据已补进那份文档。

## v1.9.0 — 撤掉划词横条与 Quick Achieve 内核；侧栏按使用频率重排

这一版是一次**回退**，起因也要说清楚：v1.8 整条线把 Quick Achieve 的能力搬进来，
方式是"同一件事在同一个程序里实现两遍" —— 内核只复用了 15%（12 个导出 / 234 个命令），
前端复用 0%（70 个功能点里 45 个是 WPF 重写），横条、网格页、Qbar 三处各有一套状态。
结果是每一版都要在两边同步同一件事，用户看到的是"两边都像、两边都不像"。

所以 **v1.8.0 – v1.8.16 的 24 个提交整条撤出主干**，回到 v1.7.128 的行为基线：

- 消失的功能：划词横条、横条网格页、"更多引擎"面板、`src/ipqa` 内核
  （16 家云端识别 / 11 家翻译 / 10 家识图 / 二维码 / 抠图 / webp 图标解码）。
- 保留的功能：v1.7.128 的全部 —— 按键映射、触发键与层、鼠标手势、平滑滚动、
  按住拖拽、别名替换、剪贴板、宏、Qbar 面板、同步与备份。
- 代码不再被打包：`ipqa.dll` 不在发布清单里，单文件从 24.4 MB 回到 19.65 MB。

> 回退不是"删掉就完了"：`ipqa` 是 Debug 可选、**Release 硬拦**的依赖，所以这一次
> 是把「依赖」和「使用者」一起摘干净，而不是留一个"用不上但还在打包"的空壳。

### 侧栏顺序：按实际使用频率重排

新的顺序（从上到下）：

`快速上手 · 按键映射 · 触发键与层 · Qbar 面板 · 鼠标手势 · 平滑滚动 · 按住拖拽 ·`
`别名替换 · 剪贴板 · 宏 · 同步与备份 · 设置 · 测试 · 快捷键速查 · 关于`

顺序不是审美问题：`触发键与层`、`Qbar 面板` 是每天开合十几次的页，
以前被压在第三、四位之后；`宏`、`同步与备份` 一个月开两次，排到后半段。

### 顺带修掉一个"迟早会再犯"的坑：侧栏下标有两个来源

以前页面名到侧栏下标的映射抄了两份：`MainWindow.xaml` 里 15 个 `ListBoxItem` 的顺序，
和 `MainWindow.xaml.cs` 里那张 `NavOrderForTest` 数组。v4.5.10 就吃过一次亏 ——
只改 XAML 没改数组，点「宏」高亮跑到「触发键与层」、点「关于」拿到越界下标。

这次重排本来要把两份都改一遍，改成**只认 XAML 的实际顺序**：

```csharp
// NavIndexOf：按 Tag 在 NavList 里现找，数组只作"控件还没建出来"时的兜底
for (int i = 0; i < NavList.Items.Count; i++)
    if (NavList.Items[i] is ListBoxItem it && (it.Tag as string) == page) return i;
```

判据是"加一页只需改 XAML 一处"，而不是"记得同时改两处"。

### 验收

```
Build:      0 error / 108 warning
--selftest: 8681 通过 / 0 失败（exit 0）
发布产物:   dist/1.9.0/InputPlus.exe = 19,653,671 B，单文件、框架依赖
```

> 回退后自检基线从 8680 变成 8681 是同步复跑时的环境分支（`读取选区`：前台有没有选区），
> 不是新增断言。

## v1.7.128 — 补上「能静默复活」的缺口：命中判据拆成纯函数 + 7 条钉子（三层）

这一版只有一件事，起因是一次**必须承认的过失**。

v1.7.127 发布后，QA 把 `AppRules.Describe` 的 `&& value.Pid == pid` 注入成 `&& true`（等价于
「退回只看类名」）——**`--only=TestHoldDrag` 243 条全绿，一条都没红**。也就是说：那个 bug
能静默复活，我们没有任何东西会报警。

根因不是 QA 没验，是**钉子设计错了**。v1.7.127 那条钉子判的是「改标题前后 `ProcessNameQueries`
不涨」，而标题本来就不在指纹里 ⇒ 它钉的是「标题不进指纹」，钉不到「pid 进指纹」。
**钉子有牙，但牙长在别的方向上。**

### 一、为什么必须三层，一层不够

| 层 | 内容 | 钉住什么 | 不加会怎样 |
|---|---|---|---|
| ① 纯函数 | `AppRules.CacheHit(cachedClass, cachedPid, nowClass, nowPid)` + 4 格真值表 | 判据本体 | 删掉 `cachedPid == nowPid` 无人报警 |
| ② 调用点 | `SeedCacheForTest` 塞假记录 + 3 条断言（假记录必须被采用 / pid 差 1 必须不认 / 真值必须写回） | `Describe` 到底有没有走 `CacheHit` | `Describe` 退回无条件命中，① 照样全绿 |

②的现场证据：把 `Describe` 里的 `&& CacheHit(...)` 整段去掉，**4 格真值表 84–87 全 PASS**，
只有调用点那 2 条红。**只上①，这个退化抓不到。**

### 二、判据为什么是「pid + 类名」而不是签名形式

`CacheHit` 只做相等比较，而相等是对称的 —— 扁平签名 `(cachedClass, cachedPid, nowClass, nowPid)`
里两个 `uint` 写反了，**判据结果与产品行为完全一样**。所以「改用元组签名防参数写反」这个理由
不成立（我提出过，当场撤回）。这类非对称笔误（同一个参数传两次）由调用点第 2 条兜住：
`pid+1` 那条会把「pid 没参与比较」直接照出来。

### 三、验收数据

```
[子集 TestHoldDrag]      250 / 0   exit=0   261 行   （v1.7.127 是 243，代码 +7）
[子集 TestAuditFindings] 267 / 0   exit=0   278 行
[全量 / 发布形态 1.7.128] 8681 / 0  exit=0  8936 行  [FAIL]=0 [SKIP]=0 [FATAL]=0
```

全量口径：**本机 `8681` 是环境数**（`亮度通道：DDC/CI（外接屏）` 那 2 条在 `7303/7304`，
换机器可能翻成 1 条）。**验收线只写「代码 +7」**，这与 v1.7.127 的 D25-01 一致。

**形态要说清**：同一个 `8681/0` 在**四份二进制**上各跑过一次，不是一份跑出来的结论：

```
[Debug 树 / 终树 f55ccc5]  8681 / 0  exit=0  8936 行  exe 0CA14B3B / 215,040 B   （补跑，76 s）
[发布形态 / 本机 publish]   8681 / 0  exit=0  8936 行  exe 5430B8C1 / 19,653,671 B
[发布形态 / CI 资产]        8681 / 0  exit=0  8936 行  exe 1CD97819 / 19,650,190 B （79.9 s）
[部署位]                    = CI 资产，sha256 逐字相同
```

四份里 7 条钉子都在 `2842–2848` 全 PASS。`亮度通道` 这次落在 `7303` 一条（另一种形态出现过
`7303/7304` 两条，总数不变 —— 就是 D25-01 说的"平移"），所以**验收线仍然只写"代码 +7"**。

Debug 树那条是**补跑**的：`29312` 那份 `8681/0` 对应不带复位行的 `b55a4276`，不是终树，
不能拿来当终树的证据。补跑用的是增量 `dotnet build`（跑道已确认为空，不必 `-t:Rebuild`），
产物 `0CA14B3B`、`FileVersion 1.7.128`。

### 四、故障注入：两个独立的人得到同一组红集

| 注入 | 改动 | 结果 | 该红的 |
|---|---|---|---|
| A | `CacheHit` 里 `cachedPid == nowPid` → `true` | `247 / 3` | 第 2 格（类名同/pid 不同）、`pid 差 1 必重查`、`写回真值` |
| B | `Describe` 去掉 `&& CacheHit(...)` | `248 / 2` | 后两条，**四格全绿** |

```
[FAIL] 窗口描述：命中判据 类名同/pid 不同 → 必不命中（pid 进了指纹）
    → 应当不命中：退回只看类名就会红在这里
[FAIL] 窗口描述：pid 差 1 必重查（Describe 不许认那条假记录）
    → pidOff=fake-proc-for-selftest.exe 真pid=<本次 pid>
[FAIL] 窗口描述：pid 失配那次重查把真值写回缓存（假记录不会赖着不走）
    → recovered=fake-proc-for-selftest.exe 现查=InputPlus.exe
```

工程侧与 QA 侧**各自独立跑出 A=3 / B=2，且 `[FAIL]` 原文逐字一致**。两边除这几条外零连带红。

> 第 3 条（`写回真值`）是 `pid 差 1 必重查` 的**结构性下游**：写回只发生在后者那次 `Describe` 里。
> 所以 A 红 3 条不是「连带红一片」，但**不红就说明假记录会赖着不走**，是两个不同的缺陷。

### 五、`SeedCacheForTest` 这个口子

给产品类加了一个 `internal` 测试入口（往 `Cache` 里塞一条记录）。为什么开这个口子：

要验证「pid 差异必重查」，必须让缓存里的 pid 与现查 pid 不等；而唯一的活 hwnd 的 pid 是固定的。
替代方案是自检反射写 `Cache`，但**字段一改名整个用例会抛异常**（报告变成「没跑完」而不是「一条红」），
比缺口更糟。**口子只此一个，不扩散**；`ProcessNameQueries` 那个计数器早就是同一性质的先例。

### 六、更正 v1.7.127 条目里的三处

1. **「断言名去重 249 → 250」是我抄错的数。** QA 用七种口径（完整去重 / 剥括号 / 数字归一 /
   重复名种数 / 只出现一次 / 章节数 / 源码调用点）都算不出 249→250。实际可核的是子集：
   `--only=TestHoldDrag` 242→243、`--only=TestAuditFindings` 264→267。**以后只报「代码 +N」。**
2. **「pid 已被断言护着」在 v1.7.127 时不成立**，现在成立（三层）。原文保留，此处更正。
3. **`8677 钉死`这个说法不成立**（工程师提过，已当场纠正）：纯常量断言只让**这 7 条**环境无关，
   全量总数仍随 `亮度通道` 分支在 1 条 ↔ 2 条之间平移。

### 七、复位行为什么只算「无害」不算「已验证」

第 7 条钉子之后有一行非断言复位（把现查真值塞回缓存），防的是「注入时假记录驱逐不掉、
后面每个调 `Describe` 的用例连带红」。但**实测两次注入都没有外溢**（A=3、B=2 正好是预期红集），
所以它的作用是**预防性的**：今天证到「无害」，没证到「能限爆」。等 `Describe` 调用点变多之后
再回来看它。

### 八、发版形态对账：Release 资产与部署位是同一份

CI 构建的资产和本机 `dotnet publish` 出来的**不是同一个二进制**：CI `19,650,190 B` /
`1CD97819…`，本机 `19,653,671 B` / `5430B8C1…`，差 3,481 B。这与 v1.7.127 那次
「同尺寸不同哈希」不同 —— 这次连尺寸都不一样，属构建环境差异（runner 的 SDK / 源码路径
被嵌进单文件壳）。`SHA256SUMS.txt` 与下载后实算逐字一致 ⇒ 资产是完好的，不是传坏了。

处置：**先对 CI 资产补跑一次全量（`8681/0`），再把部署位换成它**，于是「本机在跑的」
「Release 可下载的」「我亲手跑过全量的」合成同一份。旧的本机产物留备份
`InputPlus.exe.bak-20261210-1000-1.7.128-local`。

规矩（已入 `BUILD.md`）：**部署位优先选「与 Release 资产同一份」**，前提是它先在本地跑过全量；
两份都验过时，取身份一致的那份，而不是「先验过的那份」—— 出问题时要能拿同一个二进制复现，
而不是拿一份"名字对得上"的产物。

## v1.7.127 — 无名字的键不再抢已录的组合（`vk0xFC` 真凶），`Describe` 改 pid 指纹消掉两条残留，两处 BOM 补回

这一版收的是 v1.7.126 之后剩下的三笔，全都来自**用户追问"没做的要做"**：

| 线 | 性质 | 一句话 |
|---|---|---|
| (A) 无名字的键抢走已录组合 | **产品修补** | Ctrl+Alt+Z 录完，屏幕上变成 `ctrl+alt+vk0xFC`；真凶不是右键，是系统送进来的无名字 vk |
| (B) `Describe` 拿标题当指纹 | **产品修补** | 两条"已知残留"其实能一次消掉：缓存里只存进程名，而进程名是 pid 的函数 → 改 pid 校验 |
| (C) 两处 BOM 丢了 | **工程债** | `InputPlus.csproj` 没 BOM（早前脚本写坏）、`install-to-myself.ps1` 因此在本机根本跑不起来 |

**验收线：代码 +4 条断言，一条没删。** 本机全量 `8674` 是**环境数**（外接屏 DDC/CI
这次可读，亮度通道那 1 条翻了分支），代码面是 `8669 + 4 = 8673` —— 以后全量报数一律写
"代码 +N"，不用绝对总数当验收线（这条写进了 `DECISIONS.md` D25）。

### 一、(A) `vk0xFC` 是哪来的：先把事实钉住，再改

用户报的形态是「右键事件也不会顶掉组合键 → `ctrl+alt+vk0xFC`」。照字面像是"右键顶掉了组合键"，
但一查就分岔了：

- `0xFC` 在**全源码 0 处出现**（`*.cs` / `*.rs` / `*.md` 全 grep 过）—— 不是我们造的。
- 它在本机历史日志里出现过 3 次，全在 `artifacts/qbar-snippet/` 的 `[片段DBG]` 行：
  `vk=0xFC mods=---- buf=[]`，`fg=notepad.exe` / `msedge.exe`。三次都紧跟在一次
  「片段展开 + 剪贴板粘贴」之后约 90ms（`control-fixed.txt:52-61`：`19:59:41.145` 粘贴完
  390 字，`19:59:41.237` 就是那条）。
- 鼠标键走 `0x01`–`0x06`（`KeyboardHook.TryMouseButton` 只产出这六个，
  `KeyboardDeviceTracker.ReadMouse` 也只映射到这六个），而录键窗 `HandleKey:517` 早就把它们丢掉了。
  所以「右键顶掉组合键」那条断言一直是绿的、也是对的 —— **顶掉它的是另一个东西**。

结论：`0xFC` 是系统送进来的**无名字键**（`0xE9`–`0xF5` 属 OEM 自定义区，厂商键 / 输入法 /
驱动都可能报）。它不是 bug，但**它不该抢走用户刚按的组合**。

### 二、(A) 处置：三条件闸，只在"抢"这件事上关门

`KeyCaptureWindow.HandleKey` 的 `if (down)` 里，取到 `known` 之后、定格之前：

```
known == null                       无名字（KeyName 白名单没有）
&& mods != KeyModifiers.None        有修饰键按着
&& CapturedCombo 非空               已经有定格
   → 记 [捕获] 日志 + 界面提示 + return true（吞掉，不漏给前台）
   → CapturedCombo / CapturedMods / ConfirmButton.IsEnabled 一律不动
```

三条缺一条就走原路，所以：

- **单按未知键照旧定格成 `vk0xXX`** —— 厂商键能绑这个能力没删（`:630-633` 那段解释原文保留）；
- **不顺手禁用「确定绑定」按钮** —— 那是另一个 bug，只有吞掉和提示两件事。

钉子三条（`SelfTest.Input.cs`，`TestAuditFindings`）：按住修饰键时无名字键不顶掉组合、
右键之后再收到无名字键仍不动、**松开修饰键后单独按仍能录成 `vk0xFC`**。第三条是**反向钉子**：
光钉"不许顶掉"很容易被"直接把兜底删了"糊弄成绿，这条钉的是"能力还在"。

**负对照（工程师与 QA 各自独立做了一遍，结果逐字一致）**：把闸改成 `if (false)` →
`exit=1`、`265 通过 / 2 失败`，失败详情正是
`期望 ctrl+alt+z，实际 ctrl+alt+vk0xFC` —— 现场复现了用户看到的那一幕。
第三条在负对照里**仍然 PASS**，证明它与前两条正交。

### 三、(B) `Describe`：标题当指纹换成 pid 校验，两条残留一起消掉

v1.7.126 修的是"句柄被回收后仍答旧类名"，指纹用的是 `(类名, 标题)`。
当时留下两条"已知残留"：①同 class + 同标题的两个窗口仍可能串味；②标题常变的窗口
每次 mousedown 多一次 `ProcessNameOf`（要 `OpenProcess`，贵）。

两条其实是同一个毛病：**把不该当钥匙的东西当了钥匙**。缓存里存的唯一东西是"进程名"，
而进程名是 pid 的函数，所以：

- 指纹改成 `(pid, 类名)`。**pid 相同 + 类名相同 ⇒ 缓存值必然仍对**；pid 不同 ⇒ 必重查，
  跨进程串味从机制上关门。
- 类名还要比：同进程内 A 窗口的句柄被同进程 B 窗口复用，pid 相同但类名不同。
- **标题彻底移出缓存**（`Describe` 里那句 `TitleOf` 删掉），于是标题怎么变都不重查 ——
  原来每次 mousedown 一次 `OpenProcess`，现在 0 次。
- 新增 `PidOf(hwnd)`（`GetWindowThreadProcessId`，句柄内查询）与 `ProcessNameOf(uint)`
  两层拆分：`Describe` 里 pid 已经取过，不查第二遍句柄。

**残余只剩"pid 被复用 + 同进程 + 同 class"**，概率远低于原来的"标题也相同"，代价也只是一次
`OpenProcess`。注释里写的是"没彻底消除"，不是满话 —— pid 复用是 OS 层的事。

钉子：`窗口描述：只改标题不触发重查进程名（pid 校验取代标题校验）`，判法是**计数式、不依赖计时**：
改标题 → 查询计数必须一次不涨 → 还原标题 → 仍不涨。负对照：把 `value.Pid == pid` 改成 `true`
（等于退回只看类名）→ 这条必红。

### 四、(C) 两处 BOM：一件是"下次必然再撞"的坑

- `src/InputPlus/InputPlus.csproj`：早前用脚本改版本号把 UTF-8 BOM 写丢了。补回，其余字节零改动
  （`tail -c +4 | md5sum` 与 HEAD 逐字节相同）。
- `tools/install-to-myself.ps1`：中文注释被 PowerShell 5.1 按 ANSI 读成乱码，**整个脚本解析不过**
  （`ParserError`），上一版是用手工三条命令绕过部署的 —— 绕过去就等于留了个下次必踩的坑。
  转成 UTF-8 with BOM 后，PowerShell 5.1 才按 UTF-8 读。

这一条的验证方式刻意选了"真跑"而不是"能解析"：`-InstallDir` 指到临时目录真执行，
它跑到了自己第 44 行并按设计拒绝（`InputPlus 还在跑，没能覆盖…`）——
**中文输出渲染正常、没一个字乱码**，说明编码、参数绑定、字符串输出整条链路都通了。
备份/覆盖那两行由本版的真实部署来证（发版第 6 步就是跑这个脚本）。

### 五、验收数据（收口指纹见下，两方各自跑）

```
代码指纹  AppRules.cs 0307f44b / KeyCaptureWindow 3947baeb / SelfTest.Input bf42730f
          SelfTest.HoldDrag 36ebf32f / Native.cs c53a06fe / csproj a95e7d8d / ps1 3b6f9f97
--only=TestHoldDrag      243/0  exit=0  15.1s   （242 + 1 条 pid 钉子）
--only=TestAuditFindings 267/0  exit=0   4.0s   （264 + 3 条 0xFC 钉子）
--only=TestGestures      375/0  exit=0   1.0s
全量                      8674/0 exit=0  77.4s  [FAIL]=0 [SKIP]=0
断言名去重                249 → 250
```

- **负对照 ×3**（独立副本）：`EnsureGrabOwned` 恒 `false` → `189 通过 / 1 失败 / 1 跳过`、
  `exit=1`（证明 v1.7.126 那条"Skip 之后必红"真的会响，不是死代码）；录键闸 `if (false)` →
  `265/2`；`value.Pid == pid` 改 `true` → pid 钉子必红。三份还原后都回绿（`-t:Rebuild`）。
- **强恢复在新指纹上重验**（不是拿旧证据）：四行 `[观测]` 成对出现，抢完把前台还给了真实的
  `Chrome_WidgetWin_1"…Microsoft Edge"`，`243/0`、16.0s；还原源码后复跑 `243/0`、
  `强恢复` 行 0 命中 —— 干净路径不会误触发。

### 六、已知残留 / 刻意不做

- `pid` 被复用 + 同进程 + 同 class 仍可能串味（代价一次 `OpenProcess`，认这个取舍）。
- `ProcessNameQueries` 计数器留在产品类里（`internal`，全仓只有自检读、不参与任何判断；
  改成反射挖缓存只会更脆）。`Interlocked.Increment(ref int)` 理论可回绕 2^31，钉子只比差值，无影响。
- `tools/install-to-myself.ps1` 没有 `-WhatIf` / 干跑开关 —— 建议以后补
  `[CmdletBinding(SupportsShouldProcess)]`，本版没动（只批了 BOM）。

## v1.7.126 — 「按住拖拽」假红的两个真根因（靶窗没人拆 / 句柄复用误判黑名单），导入侧补上分组层

现象（v1.7.118 起陆续记录，与手势改动无关）：`--selftest` 全量偶发红 2 条，
红的是「设置里关掉吸附，下一次起拖立刻不吸附」和「右键按在底边能开始改大小」；
`--only=TestHoldDrag` 却稳定 240/0，在 v1.7.123 的发布形态上复跑同样能复现。
**没有放宽任何断言，条数只增不减**（本机 A/B：HEAD 8661 项 → 本版 8669 项，
多出来的 8 条都是新加的回归钉子，见第三、四节）。

这一版是三件独立的事，被同一条线索串起来：

| 线 | 性质 | 一句话 |
|---|---|---|
| (A) 自检靶窗没人拆 | **测试侧** | 三扇置顶靶窗留在屏幕上盖住抓点 → "按下不接管"被读成产品坏了 |
| (B) `Describe` 按句柄缓存旧类名 | **产品缺陷** | Windows 回收句柄 → 靶窗被迫继承 `#32770` → 出厂黑名单误判 → **真的拖不动** |
| (C) 导入侧不读 `Groups` | **功能缺口** | WG2 的分组级手势一条都导不进来（运行期早就认 `group:*`） |

挑明 (B) 是产品缺陷这件事很要紧：它不是"自检加固"，修的是**用户手上那扇窗为什么拖不动**。

### 一、(A) 根因：三扇置顶靶窗没人拆，拆的那一扇还拆错了线程

`TestHoldDragLive` / `TestHoldDragSync` / `TestHoldDragRefreshThrottle` 各自用
**同一个写死矩形 (200,200,400,300)** 造一扇 `STATIC` 靶窗，并且都 `SetWindowPos(HWND_TOPMOST)`。
收尾时：前两段完全没拆；第一段虽然写了 `DestroyWindow`，但那是**跨线程**调用 ——
Win32 规定拆窗必须由创建它的线程来做，别线程调用只是返回 `false`，窗口照旧留在屏幕上。

于是只要进程还没退（自检跑挂、被外部工具挂起、同机另一份自检正在跑），
屏幕上就躺着**别的窗口盖住抓点**。`BeginDrag` 按设计拒绝接管（黑名单里有
`TaskSwitcherWnd` / `MultitaskingViewFrame` / `#32770`），于是
`WasTaken=false`、`_snap` 不重算 —— 报告上看起来就是"产品坏了"。

### 二、(A) 处置

- **靶窗在它自己的线程上拆**：`CloseProbeWindow` 下发 `WM_CLOSE`（泵线程派给
  `DefWindowProc`，它内部才调 `DestroyWindow`），再 `WM_QUIT` 让泵线程退出。
  三段用例的 `finally` 都挂上，**结构上不可能再漏**。
- **屏幕独占闸**：真窗口那三段用跨进程命名互斥量（`ScreenGate`）排队 ——
  同机同时跑两份自检时，两边的置顶靶窗占同一个矩形，会互相把对方判成"按下不接管"
  （实测形态：`at=Static"inputplus-holddrag-selftest"`，`target` 却是**另一个进程**里的同名窗口）。
  最多等 3 分钟，等不到照常跑并留一行 `[观测]`，绝不把自检挂死。
- **布景与断言分层**：抓点被外部窗口压住时，先把自检窗口顶回最上层再按下
  （`EnsureGrabOwned`，是一条**布景**不是断言，条数不变）；拿不回来就记一行
  `[观测] 挡在前面的是 <类名>"<标题>"` —— 下次红的时候不用再猜。
- **`BeginDrag` 的诊断口**：新增 `LastBeginSkipForTest`，把"按下为什么没起手"的
  那一道闸（手上还有一笔没收尾 / 触发键没按着 / WindowFromPoint=0 / 自家浮层 /
  黑名单 / 无标题栏且铺满屏 …）落到断言详情里。只读诊断，不改任何行为。
- **双击判定窗口问系统真值**：`Thread.Sleep(600)` 换成 `GetDoubleClickTime() + 60`。
  这个值用户可调（200~5000ms），写死等于假设"一定是默认的 500"。

### 三、(B) 真产品缺陷：`Describe` 按句柄缓存旧类名 → 出厂黑名单误判

这条是从 (A) 的排查里挖出来的，看日志的第一眼像是**诊断自己写错了**：

```
skip=黑名单 class=Static title=inputplus-holddrag-selftest
at=Static"inputplus-holddrag-selftest" (就是我)
```

判的是黑名单、可抓点明明归自己，而按出厂黑名单
（`*|MultitaskingViewFrame, Volume Control|Windows.UI.Core.CoreWindow, *|TaskSwitcherWnd,
*|TaskSwitcherOverlayWnd, |#32770`）**`#32770` 匹配不上 `STATIC`**，这个组合按配置不可能出现。

真因在 `AppRules.Describe`：它把 `(进程名, 类名)` **按 hwnd 缓存**。Windows 会**回收窗口句柄** ——
自检前面造过的 `#32770` 对话框销毁后，句柄数值被复用给这扇 `STATIC` 靶窗，缓存仍答 `#32770`，
而黑名单最后一条 `|#32770`（左边为空 = **任何进程**）当场命中 → `BeginDrag` 拒绝起手。
于是同一条日志里出现"判定用旧类名、文案用新类名"的自相矛盾。

**用户侧的形态是**：「这扇窗明明该能拖，却怎么都拖不动」，而且**攒够 256 条缓存自己就好了**
（`Cache.Count > 256` 会 `Clear`）—— 这种"过一会儿自己好"的毛病最难被报上来。

修法：

- 缓存扩成 `(进程名, 类名, 标题)`，`Describe` 命中前先用 **类名 + 标题当指纹**校验；
  指纹不一致就重查进程名。两个指纹查询（`GetClassNameW` / `GetWindowTextW`）都是
  本进程就能做的，不跨进程发消息；贵的 `Process.GetProcessById` 仍然被缓存。
- 新增 `AppRules.BlacklistHit(cfg, hwnd)`：返回**命中的那条规则原文**，判据与 `IsBlacklisted`
  逐字一致（同一套 `Rows` / `Wildcard` / `StripExe`）。`BeginDrag` 的黑名单分支现在打
  `命中=窗口:|#32770`，以后一眼能分"本来不该命中"和"配置里真写了"。
- 两条**回归钉子**（纯函数判据，不依赖屏幕层叠，闸门跳过整组时它们照样跑）：
  靶窗不得命中出厂黑名单；`Describe` 必须返回**现查**的类名。钉子能管什么要说明白 ——
  它防的是"以后有人把 `Describe` 改回返回缓存旧值"这类回归，**并没有真的模拟句柄被回收**
  （那要造"同一个 hwnd 换主人"，塞不进常规自检），别把它当成本 bug 的完整覆盖。

### 四、(C) 导入侧补上分组层（`Groups`）

WG2 设置根是**四个**集合（`A/Q.cs:190-231`）：`General`(Level 10) / **`Groups`(100)** /
`Apps`(1000) / `Specials`(10000)。v1.7.125 补了 `Specials`，这一版补 `Groups` ——
运行期早就认 `group:*`，导入侧却只读 `General` + `Apps`，于是分组级手势一条都进不来。

分组存的是**成员 Id**，不是路径（`RxSet<Guid> Children`，`A/R.cs:78-110`），
所以导入必须落成两半，缺一半这一层就是白导：

- 读 `Apps` 时顺带建一张 **Guid → exe 全路径**表（键经 `Guid.TryParse` 归一化 ——
  `{6f1c…}` / `6f1c…` / 无连字符三种写法原样当键，会让 `Children` 明明指着某个 App 却"查不到"）；
- `Members` = `Children` 查表、去重、**查不到的丢掉**（WG2 自己也清这种孤儿，`Q.cs:259-277`）；
- **`Members` 为空 → 整块跳过并计数，绝不建空目标、更不降级成全局**。运行期
  `AppMatches` 的 `group:` 分支是 `if (Members == null || Count == 0) return false;` ——
  空成员在运行期**恒 false**，导进来就是"看着导进来了、按下去没反应"的死条目；
- 作用域统一成 `group:<小写带连字符的 guid>`：同一次备份换个写法重导，必须落到同一个 Id；
- 目标走 `Targets2()`：没有就新建，**已有只补缺失成员，不冲掉用户改过的分组名**（幂等）。

报告那边跟着说人话：`ScopeText` 认分组 —— 查得到名字印名字（「办公」），查不到印「分组」；
`--gesture-import` 的汇总行括注也改准了（`skipped` 从 v1.7.125 起就不只装"翻译不了的动作"，
还装"认不出的特殊目标""成员全还原不出来的分组"，旧括注会把用户引去查错方向）。

### 五、环境闸门：多给一次机会，拿不回来就判红

抓点被外来窗口压住时，把自检窗口顶回最上层再按下（三次，每次 70ms）；还拿不回来，
先做**一次强恢复** —— 把本线程挂到前台线程、把靶窗设成前台、等 500ms，再顶一轮 ——
仍然归别人，就 `Skip` 一句（写明是谁占住了那个像素）**并补一条 `Check(false)`**：

```
按住拖拽：三次置顶 + 一次强恢复后仍拿不回抓点（屏幕层叠异常或自检靶窗不可被命中，本轮结果不可信）
```

这里有一条**被实验证伪的设计**要记下来，免得以后有人重新发明它。最初写的是"跳过预算"：
`Skip` 计数到第 4 次才判红，理由是"偶发一块悬浮窗不该把发布门判红"。故障注入直接推翻了它 ——
5 道闸门**全在同一个方法里**、每处失败都 `return` 出方法，所以计数最多到 1，`== 4` 是死代码。
代价是实测出来的：

```
注入 EnsureGrabOwned 恒 false  →  通过 188 项，失败 0 项，按设计跳过 1 项   exit=0
```

一次跳过静默吃掉 **54 条**断言，门却是绿的 —— 正是这套机制要防的那扇假绿，而门闩装在了另一扇门上。
所以口径改成一个更丑但更诚实的说法：**宁可偶发一红，不可静默丢掉几十条断言**。
抓点都拿不回来，说明这一轮的靶窗/环境不可信，结论本来就不该算数；这时绿是错的，红才是对的。
"允许偶发"落实在**多给一次机会**（强恢复），而不是"允许四次静默"。

强恢复只用 `AttachThreadInput` + `SetForegroundWindow` + `SetWindowPos`，
**不模拟按键**（不碰 `DialogFocusLadder` 里"模拟一次 Alt"那一级）：自检里注入合成输入会污染真实键盘状态。

两件事都实测过，一起写下来，只写一半是骗人的：

- **强恢复不是死代码**：把前两道成功出口故意堵死、逼它走强恢复，日志出现
  `[观测] 强恢复（前台 + 置顶）后拿回来了` —— `AttachThreadInput` + `SetForegroundWindow`
  这条路对我们这扇 `STATIC` 靶窗真的有效，"只把误红推迟 0.6 秒"的担心不成立。
- **代价**：一扇**置顶的 Chrome** 压在抓点上时（`Chrome_RenderWidgetHostHWND "Chrome Legacy Window"`），
  强恢复也拿不回来 → **直接一条红、exit≠0**。以前这种情况是 `Skip`。

代价是**刻意接受**的。试过所有"把环境和技术缺陷分开"的判据，每条都有漏：判 `at` 属不属于本进程 ——
靶窗若被加了 `WS_EX_TRANSPARENT`（不可被命中），`WindowFromPoint` 返回的是**它背后的外来窗口**，
于是"我们自己的窗坏了"会被读成"环境压住"，正好漏掉最该抓的那类；按 class/title 建豁免名单 ——
等于把 Chrome 写进白名单，那天真挡住就永远不红。所以只剩一条绕不过去的规则：
**拿不回抓点 ⇒ 这一轮的拖拽覆盖无效 ⇒ 红**。误红的成本是一次重跑（关掉悬浮窗，一分钟），
假绿的成本是 54 条断言永久静默消失 —— 不是一个量级。而且这条红不神秘，detail 里就写着
`仍归 Chrome_RenderWidgetHostHWND "Chrome Legacy Window"`。

**抢到前台，用完要还**：强恢复会把自检窗 `SetForegroundWindow` 到前台，之后必须把
原来的前台窗口还回去 —— 否则一次层叠会连带污染后面那些依赖"前台是不是自己"的用例，
方向跟"宁可一红不可假绿"正好相反。还原点挂在**强恢复这段的两个出口**（成功 `return true`
之前、失败 `return false` 之前），**不放 `finally`**：`finally` 会在刚把窗设成前台之后
立刻撤掉激活，而第二轮的置顶复查还在后面，那段的意义就被削了。原前台取不到（`== 0`，
比如切到了别的桌面）就不还原 —— 拿 0 去设前台是白调。还原成功/失败各打一行 `[观测]`，
因为不可观测的代码等于没验证过。

### 六、验证

```
全量 Debug × 3 连续    : 8669/0、8669/0、8669/0（74.4s / 74.3s / 79.4s，[FAIL]=0、[SKIP]=0）
--only=TestHoldDrag    : 242/0（15.0s）
--only=TestGestures    : 375/0（0.9s）
两份 --only=TestHoldDrag 并发（修复前必红）: 两边都 240/0（修复前：236/4 与 240/5，现场 target≠hwnd）
断言条数               : 8661 → 8669（+8：HoldDrag +2 钉子，Gestures +6 分组），没有一条被删
故障注入               : EnsureGrabOwned 恒 false → 通过 188 / 失败 1 / 跳过 1、exit=1
                         （同一注入在"跳过预算"那一版是 失败 0 / exit=0 —— 假绿门关上了）
                         还原后 md5 逐字节一致，回到 242/0
强恢复可用性           : 堵死前两道成功出口逼它走强恢复 → [观测] 强恢复（前台 + 置顶）后拿回来了
                         同一次里抢来的前台被还回原窗口（GetForegroundWindow 对比一致）
导入报告文案           : INPUTPLUS_DATA 指到一次性沙箱、喂最小 WG2 配置，
                         控制台与 gesture-import.txt 都印出
                         「导入：1 条；跳过：1 条（翻译不了的动作，或分组的成员一个都还原不出来）」
```

注入为什么只有 **1 条** `[SKIP]`（而不是 5 条）：5 道闸门全在 `TestHoldDragLive` 一个方法里，
第一处失败就 `return` 出方法。把 5 处 `return;` 换成 `{ }` 的对照实验能跑到 `5×[SKIP] + 1×[FAIL]`，
证明"次数预算"那套逻辑本身没错、只是**在现结构里不可达** —— 所以撤掉了它，不是因为它写得不对。

新增的分组断言钉的是"能用"而不只是"条数对"：分组手势落成 `group:<guid>`、
`Targets2()` 里真有该 Id 且 `Members` 含成员 exe 全路径、分组名能印成「办公」、
坏分组整块跳过且不建空目标、重复导入不重复建目标也不重复塞成员。

### 七、已知残留（不修，写清楚比留着好）

- **看到红指向我们自己的窗，别去查屏幕**：闸门那条红的 detail 若写着
  `class=Static title=inputplus-holddrag-selftest`，那**只可能来自故障注入** ——
  正常代码里 `WindowFromPoint` 一旦等于靶窗就立刻返回成功，走不到红。真层叠的红指向的是外来窗
  （例如 `Chrome_RenderWidgetHostHWND "Chrome Legacy Window"`、`TaskSwitcherWnd`、`#32770`）。
- `Describe` 的指纹是「类名 + 标题」，**不保证唯一**：同 class + 同标题（尤其空标题）
  的两个窗口之间复用句柄仍可能串味。比原来（只用 hwnd）好得多，但不是零风险。
- 标题会变的窗口（浏览器换标签 / 加载完成）每次 `mousedown` 会多走一次
  `Process.GetProcessById`。量级是"每次起拖 1~2 次"，不至于卡；将来有"起拖前有一点点延迟"
  的报告，往这里看。
- 还原前台属于"卫生、不是断言"：极罕见情况下 `SetForegroundWindow(h)` 返回 false 但其实抢到了，
  这时会漏还一次 —— 不加额外探测去核实它。
- `Groups` 导入不搬各组/各目标的 `Triggers`（「允许的触发方式」三态）—— 从 v1.7.125 起就是已知缺口。

## v1.7.125 — 导入侧补上特殊目标（桌面 / 任务栏）

v1.7.124 让**运行期**认 `special:desktop` / `special:taskbar`，但**导入侧**没跟上：
`WGesturesImporter.ReadIntents` 只遍历 `General` 与 `Apps` 两个集合。于是从 WG2 导入的
桌面/任务栏手势一条都进不来 —— 设置页那两栏永远空的，看着像"这功能没做"。
WG2 的出厂配置里本来就有一个桌面目标（`docs/wg2-settings-spec.md:79`：`Specials 1 个（Desktop）`）。

### 一、读 WG2 设置根的第 4 个集合

WG2 的根是**四个**集合（`A/Q.cs:190-231`）：`General`(Level 10) / `Groups`(100) /
`Apps`(1000) / **`Specials`(10000)**。`Specials` 的元素类型是 `a.s`，具体就两个类，
序列化类型 id 是类名本身（`[SerializationTypeId("WinDesktopTarget", null)]`，
`YingDev.WGApp/WinDesktopTarget.cs:9` 与 `WinTaskbarTarget.cs:9`）。

- 认桌面/任务栏：按 `$type` 的**子串**认（`Desktop` / `Taskbar`），不写全等 ——
  配置里哪天带上程序集前缀也不会整层丢光；
- 作用域直接写 `special:desktop` / `special:taskbar`：与运行期（`AppMatches`）、
  界面（`ScopeTitle`）、排序（`ScopeRank=3`）用的是**同一个标识**；
- **认不出的特殊目标整块跳过并计数，绝不退回全局导**。退回的后果是「只在桌面上生效」
  变成「在任何地方都生效」—— 多了几条到处乱响的手势，比少几条难查得多。

### 二、顺带把报告里的作用域说成人话

`--gesture-import` 的结果清单以前对所有作用域都印 `Path.GetFileNameWithoutExtension`，
特殊目标会原样印出 `special:desktop` —— 那是内部标识，不该见人。现在统一走
`GestureIdentity.ScopeText`：全局 / 桌面 / 任务栏 / exe 文件名。同处补上 `tap` 的描述
（v1.7.120 起的零笔画触发，以前报告里只剩一个 `tap`，看不出是"贴边 + 中键"还是"右键 + 左键"）。

### 三、验证

```
--only=TestGestures   : 369/0（新增 5 条断言）
全量 Debug            : 8665/0
端到端 --gesture-import : 4 条（全局 1 / 桌面 2 / 任务栏 1），报告里逐条标出作用域
```

新增断言钉的四件事：桌面目标导成 `special:desktop` 且排第 3 档、任务栏目标导成
`special:taskbar`、认不出的特殊目标不落成全局、同形手势在不同作用域不算重复。

## v1.7.124 — 作用域排序对齐 Level、补点补三条判据（第七节清空）

`docs/GESTURE-WG2-PARITY.md` 第七节最后两条。一条是排序判据，一条是补点参数。

### 一、候选排序：判据换成上游 `A/m.cs:496-533`

以前是"更高作用域只要不比最优差 0.02 就赢" —— 一条拍脑袋的容差。上游不是这么判的：

```
每一档只留分数最好的那一条        // A/m.cs:501-505 的 A_f21
按档位升序走                       // :100 的比较器 A_f2
  分数严格更好 → 换               // :523  num2 < tuple.Item3
  否则 min(模板形状距离, |Δ分数|) < 0.01 → 也换   // :521-525，C() = 0.01
```

第三条就是"近似即认更具体的目标"：程序里的「↑」和全局的「↑」画得一模一样时，分数差多少
都该算程序的。我们那 0.02 里既没有"两条模板之间像不像"这半个维度，也没有 0.01 这个来源。
阈值不用换算：上游 `b()` 也是 0.05（`A/m.cs:126`），我们的 `WgThreshold` 默认值就是 0.05，
同一个引擎、同一把尺。

### 二、作用域的第四档：桌面 / 任务栏（上游 `a.s`，Level 10000）

WG2 的目标树是四层，我们只有三层 —— 差的不是抽象的"窗口级"，是 `WinDesktopTarget` /
`WinTaskbarTarget`（`B/F.cs:67-82` 按壳窗口判：`H.E()` 桌面、`H.e()` 任务栏）。
界面那栏（「特殊目标」里的任务栏/桌面）从 v1.7.x 起就有，**运行期从来没认过**：
`AppMatches` 只比 exe，`special:xxx` 永远匹配不上，导进来的条目是死的。

- `ScopeRank` 加第 3 档；`AppMatches` 认 `special:desktop` / `special:taskbar`，
  认不出的 `special:*` 一律不匹配（宁可这条不生效，也不要它变成第二个全局层）；
- `_specialDesktop` / `_specialTaskbar` 在**按下那一拍**定死（和 `_appPath` 同一个理由：
  识别在后台线程、结算在抬起那一拍，再问一次"指针在哪"会跟状态机赛跑）；
- 贯穿所有会决定"这一下吞不吞"的路径：`Candidates` / `PickStroke` / `PickSteps` /
  `PickEdge` / `MatchImmediate` / `TapMatches` / `TapChordMatches` / `TapCandidate` /
  滚轮三条 / 热角。**漏掉任何一条的表现都一样**：闸门看不见这条手势 → 按下不吞 →
  系统照常收到点击 → 手势永远不响，而设置页里它明明在。

### 三、补点：补上上游 `A/D.cs:169-186` 的三条判据

- **`dwExtraInfo == 0`**：`SendInput` 注入的移动不是用户画的，不收（上游 `:176`）；
- **64 条**：一次请求的条数（上游 `F.A(..., 64)`），我们以前 16/8；
- **锚点匹配**：先在缓冲里找到"当前这一跳"在哪个位置，**只收比它更老的**（`:181-185`）。
  以前默认"缓冲第 0 个就是当前点"直接跳过，系统多推一两个点时会把"未来"的点当成
  "这一跳之间"的点塞进轨迹 —— 形状被拧一下，正是"偶尔一笔认不出"的来源之一。

有意不跟上游的两处（写进代码注释）：**触发条件**（上游在一笔的第一次移动时问一次，
我们在一跳 > 80px 且距上次 > 50ms 时问；因为我们有 2048 点采样环，起笔那段本来就不缺点）、
**32px 栅格**（上游要求相邻补点隔 32px；引擎按弧长积分算 `(s, θ)`，栅格会把快甩的弧度拉直）。
取点逻辑抽成纯函数 `SelectBackfill`，自检才能验（以前只有真鼠标才能试出来）。

### 四、验证

```
--only=TestGestureScopeOrder : 38/0（新增 33 条断言）
全量 Debug                    : 8660/0（v1.7.123 是 8627）
```

> 附注：全量自检里「按住拖拽」那两处（关掉吸附后的档位、右键改大小被挤光标）**本来就会抖**，
> 不是本版引入：v1.7.123 的发布形态全量复跑一次也会 8618/8，单跑 `--only=TestHoldDrag`
> 稳定 240/0。要修得单独一轮，别混在功能版里。

## v1.7.123 — 角落三件事 + 立即执行的轨迹留到抬起（全照 WG2 补完）

这一版把 `docs/GESTURE-WG2-PARITY.md` 里剩下的三处「❌」一次做完，外加上一版标了 ⚠️
的那处"我们比上游早收轨迹"。四条改动共用一条主线：**上游清轨迹只有一个时机 —— 抬起。**

### 一、立即执行时轨迹要留到抬起

上游 `A/T.cs:492-496` 是清轨迹的**唯一**地方（抬起回调里的 `A_f3.D()`）；
识别到意图时（`:497-527`）结算的只有**名称框**，它按 100ms / 1ms 那一档淡出。

我们以前在结算那一拍连轨迹一起清 —— 用户看到"认出来的瞬间线先没了"，比上游早一整段。
现在 `SettleOverlay` 的 `keepTrail = immediate`：

- **立即执行**（还按着键）→ 轨迹留在屏幕上，抬起那一拍由 `ClearTrailAtUp` 清（上游同一拍）；
- **松手执行** → 本来就在抬起这一拍，照旧同帧清（`Finish` 不动）。

兜底：抬起丢了（钩子重装 / 安全桌面 / 回调抢不到锁）时，8 秒看门狗 `ArmTrailWatchdog`
自己收 —— 否则那条线会永远挂在屏幕上。

### 二、落下时借用刚落脚的角（`A/K.cs:314-321`，100ms）

用户"从角上滑出去 → 松手 → 马上又按回来"时，上游直接拿**刚离开的那个角**当起点开笔，
不看此刻指针在哪（`A_f13 = (leaveTime, ec)`，`:494` 写、`:318` 读，窗口 100ms）。
我们以前按"此刻位置"重算，于是第二次按下另起一笔，那个角落手势永远不响。

- `BorrowCorner` / 纯判据 `BorrowedCornerVerdict`（100ms、不看距离，与上游同）；
- 借来的角既进候选（角落手势能响），也当**起手约束**用（`_startZoneOverride`）——
  等于上游给路径加的那个角步，否则带约束的笔画在借用这一拍会比不起来；
- ⚠ 只影响"候选"和"起手掩码"，**不影响**"这颗键在这个目标上允不允许触发"那道闸
  （那道仍按此刻位置判），免得一次普通笔画按下被当"角落键"挡掉。

### 三、沿边再走一步（`B/E.cs:115-134` + `A/K.cs:514-537`，20px / 250ms）

上游在**纯边**上每走 20px 就算一步：

- 与上一步相隔 ≤250ms → 还是同一段，只往当前笔画里补点（`:531`）；
- 相隔 >250ms 且路径已经不止"一个角步" → 把识别路径**退回只剩那个角**（`:521-525`）。

落到我们这边：`SampleEdgeZone` 在"状态没变"时也判一次 `TryEdgeSlideStep`；
>250ms 走 `ResetStrokeToCornerLocked` —— **只退识别用的点，绝不清屏幕轨迹**
（v1.7.17 的教训：手还按着线自己没了）。≤250ms 那支没有额外动作：v1.7.118 起我们**每个点**
都喂识别，比上游密。

⚠ 生效面比看上去窄：单笔角落手势在 v1.7.120 里离开角就结算了（`_cornerFired`），走不到这里；
真正吃这条的是**多步角落手势**。这与上游 `A_f12 == j.A` 那道闸是同构的，不是漏。

### 四、顺带修的一个取样顺序

"离开角的时刻"原来记在 `if (!allowFire) return;` 后面 —— 滚轮那条路只读位置、
不触发，但它照样会把边角状态推过去；滚一下正好盖住"离开角"那一拍，借用就再也记不到
（现场表现是"偶尔不借"）。现在这一句提到 `allowFire` 之前，无条件记。

### 五、验证

新增 `SelfTest.Gestures.Corner.cs`（24 条）：三个常量、`BorrowedCornerVerdict` 的 6 种边界
（含 100ms 整 / 101ms / 四角掩码换算）、`EdgeStepSlowVerdict` 的 4 种边界（含 250ms 整 / 251ms），
以及**拿真覆盖层走一遍** `ShowLabel(keepTrail:true/false)` 断言轨迹几何在不在 ——
`keepTrail` 传错一个布尔，屏幕上就是"线比名字先没"，光看代码看不出来。

```
--only=TestGestureCornerBorrow  : 29/0
全量 Debug                       : 8626/0（v1.7.122 是 8602，+24）
```

## v1.7.122 — 松手即消失：未识别不再赖 250ms，与上游同帧清空

### 一、现场

松手之后画面上还有东西没走。分两种，只有一种是我们偏离了上游：

| 场景 | 屏幕上剩什么 | 上游 | 我们（改前） | 结论 |
|---|---|---|---|---|
| 命中 | 轨迹 | 抬起同帧清空 | 同帧清空（`keepTrail:false`） | 已一致 |
| 命中 | 名称框 | 停 100ms 淡 1ms（`FadeOutExecuted` 出厂 true） | 同 | 已一致 |
| **未识别** | 轨迹 + 「未识别」 | **同帧清空，一个像素都不留** | **变灰 + 文字，留 250ms** | **偏差，本次修** |
| 8 秒超时 | 轨迹 + 「手势超时」 | 上游没有这个功能 | 600ms | 项目增量，保留 |

也就是说：认出来的手势，抬起那一拍轨迹就没了（跟上游一样）；**没认出来的**手势，
我们让轨迹变灰、写上「未识别」，再挂 250ms —— 250ms 是肉眼明显看得出的，
和上游的"立刻没"差得很清楚。用户报的正是这一档。

### 二、上游是怎么做的（反编译实证）

1. **抬起回调里无条件清屏**（`A/T.cs:492-496`，同一份逻辑在 `:115-119` 还有一份）：
   ```csharp
   h3.A_f7 = (obj, n2) => { A_f.A_f3.D(); A_f.e(); };
   ```
   `A_f3.D()` 是轨迹窗口的 `U.E()`（整条清空 + 重画成透明），`e()` 停掉名称停留计时器。
   **这一句不看有没有识别出来** —— 认出来、没认出来，都走这里。

2. **未识别时连名称都不写**（`A/T.cs:509-514`）：
   ```csharp
   A_f.a((double)(!((gestureIntent == null) | flag3) ? 1 : 0));   // 未识别 → 0
   A_f.A_f4.LabelText = gestureIntent?.Name.Value;               // 未识别 → null
   ```
   未识别（`intent == null`）时名称框不透明度直接归零，`if (flag)`（执行）那一支根本进不去
   （上游是 `execute=false` 才可能没有 intent）。

**结论：上游对"没认出来"的处理就是同帧清空，屏幕上什么都不留。** 它没有"变灰"这一帧，
也没有任何提示文案 —— 那是我方 v1.7.17 起的增量（v1.7.8 曾照抄上游删干净过）。

### 三、改了什么

- `GestureService.Finish` 的未命中分支：`ShowUnrecognized(px,py)`（变灰 + 文字 + 250ms 停留）
  → **`HideOverlay(UnrecognizedHoldMs)`**，`UnrecognizedHoldMs = 0`（同帧硬清）。
  未命中的**日志/原因分析一条没动**（`GestureEngine.Explain` 照旧），只是不上屏。
- 删掉 `ShowUnrecognized`（服务侧）与 `UnrecognizedFlashMs`；常量改名
  `UnrecognizedHoldMs = 0` 并留注释（给自检钉"不许加回来"）。
- **「变灰 + 一句话」这套笔保留**：8 秒超时（`ShowHoldTimeout` → `ShowGrayFlash`）还在用，
  那是用户 2026-12-04 明确要求过的增量功能，不受本次影响。
- 断言跟着改：`未识别：松手同帧清空（0ms）`、`超时提示必须 > 0`；
  覆盖层 `ShowUnrecognized` 的入口断言保留（超时在用）。

### 四、验证

- `--selftest` 全量：见下方发版记录。
- 相关用例：`TestGestures` 的未识别那一组、`TestGestureHoldExpiryUx`。

## v1.7.121 — 名称框外观补上回归护栏（只加断言，产品行为一字未改）

### 一、为什么现在补

v1.7.112 把名称框对齐到上游 `GestureLabelView.xaml`（圆角 12→16、投影 16/0.45→8/0.5、
去掉文字阴影、删掉 MinWidth/MinHeight 120×52），但**那份对齐只写在文档里**
（`docs/GESTURE-WG2-PARITY.md` 第四节「标签外观」那一行 ✅），一条断言都没有。
等于说：下次谁"顺手把圆角统一成全站卡片规格"，跑完全量自检照样全绿。

圆角这一项尤其隐蔽 —— **真正生效的是 code-behind 的 `ApplyLabelLook`**，
它会给 `Border.CornerRadius` 赋值、把 XAML 里那份覆盖掉。只改 XAML 既看不出效果、
也测不出问题（v1.7.112 上一版就踩在这里）。所以断言必须同时钉住"覆盖前"和"覆盖后"两份。

### 二、钉了什么（新增 26 条，`SelfTest.Gestures.Label.cs`）

- **圆角**：`LabelCornerRadius = 16`；`ApplyLabelLook` 会覆盖 XAML 的圆角
  （先故意塞 12，再断言变成 16 —— 只改 XAML 的改法在这条上必红）。
- **投影**：`BlurRadius=8` / `Opacity=0.5` / `Direction=-90` / `ShadowDepth=0`，
  「正常」「已执行」两档逐项相同（两档若各写一份，迟早对不上 —— 投影就漏改过一次）。
- **框的大小只由 Padding + 文字决定**：XAML 的 `MinWidth`/`MinHeight` 必须是 0。
  钉的是"别再把它加回来"（加回去 = 短名字「上」「右」的框凭空宽一圈）。
- **XAML 那一份**：`Padding=24,14,24,16` / `BorderThickness=2` / `Background=#55000000` /
  描边白 / `FontSize=24` / 白字 / `CharacterEllipsis` / 水平垂直都居中。
- **字上不许有 Effect**：XAML 里没有，走一遍真实 `ShowLabel` 之后也没有
  （`ApplyLabelStyle` 是可以偷偷加回来的，只在 XAML 上断言抓不到）。

### 三、验证

- `--selftest --only=TestGestureLabelLook`：**31 项全过**（26 条新增 + 5 条基础用例）。
- 全量 Debug：**8602 / 0**（v1.7.120 是 8576，差值正好 26）。

## v1.7.120 — 角落手势不用再抬手；「静音」「右键+左键」这两族零笔画触发也补上了

### 一、现场

用户把「WGestures 2 vs Input Plus 使用差别」四类全勾了。这是其中两类的收尾：

- **「角落/边缘手势要抬手才生效」**（第二类）：v1.7.116 只做到"认得出" —— 真按着键
  落到角上，还得等松手才执行。WG2 不是这样：指针一离开那个角，动作当场就出去了。
- **「有些手势画了不认」**（第四类的尾巴）：查到最后剩下的不是识别问题，是**两族手势根本不存在**。
  WG2 的「静音」= 贴左边缘 + 按中键、「新建」= 右键 + 左键 —— 一个笔画都不画。
  我们只有 `edgewheel`（贴边 + **滚轮**）和 `stroke`（必须有 `Path`），这两族没有落脚点，
  导入时被整条丢掉。

### 二、上游是怎么做的（反编译 `A/K.cs`、`B/E.cs`）

不是"离开就执行"这么一句，是三条互锁的路径：

1. **离开时结算**（`A/K.cs:491-512`）：边角状态一变就回调 `leave(ec, pos, dist)`，
   `dist` 是**离开那一刻**指针到最近一条边的距离（`B/E.cs:74-92`）。
   `dist < 阈值` 才 `fire_async(true)`，否则只复位。
2. **落下时借用**（`A/K.cs:316-321`）：按下鼠标时若 **100ms 内**刚离开过某边/角，
   直接拿那个边角当笔画起点，不看此刻指针在哪。
3. **沿边再走一步**（`A/K.cs:514-537`）：250ms 内再跨一次边 = 沿边走；超过 250ms
   且已走过 >1 步，才用当前边角重起一段。

**第 1 条的关键是那个阈值**：它区分的是"贴着边挪开"和"从角上划出去"。
后者属于**笔画手势**（`↘`、`↓` 从角落起手）—— 只看"离开就执行"会把它们全吃掉，
而 v1.7.116 刚修好「角落 + 笔画」，两边正好打架。

### 三、改了什么

1. **`CornerLeaveFirePx = 60`**（`GestureService`）。取值的三个约束写进了常量注释：
   必须 > `LeaveCornerPx`(20)，否则状态机刚判"离开"就已经超阈值、永远结算不了；
   不能 > `CornerBlockPx`(100)，否则"划出去"的笔画手势被抢；
   沿边滑的时候 `dist` 里有一条恒为 0，所以"贴着边挪开"永远在阈值内 —— 这是对的。
2. **`TryFireCornerOnLeave`**：插在 `SampleEdgeZone` 的 `zone == 0 → return` **之前**
   （离开角时新状态就是 0，放后面这条路径永远走不到，v1.7.116 就差在这一行）。
   执行完 `_active = false`：松手既不再判一次、也不补发点击 —— 用户已经拿到动作了。
3. **`_cornerFired`**：结算过的这一笔记住，**每次按下清零**。
   （清零必须放在按下那一拍：结算后 `_active` 已经是 false，抬手路径走不到 `ResetActive`。）
4. **`CornerLeaveVerdict`**：把上面那串 if 抽成纯函数，自检能喂矩阵 —— 运行期要靠鼠标钩子，
   自检里点不了鼠标。
5. **新增 `Kind="tap"`（按键触发）**：
   - `TryTap` 贴边/角落 + 按键，**按下即结算**；
   - `TryTapChord` 零笔画组合（右键 + 左键），挂在 `TryChord` 那条"手抖护栏"前面问一句
     —— 手抖防的是"形状手势起手时蹭到别的键"，不是"用户明确配了一个不划的组合"；
   - `TapCandidate` 决定这一下**吞不吞**（下一条）。
6. **`Kind="tap"` 不能无脑放行**（`CanStart` 里 `"tap" => false`）：
   它大多带位置约束，位置不对时放进候选，会让每一次中键都走"吞掉 → 注入补发"，
   提权窗口里补发被 UIPI 丢掉 —— 就是 v1.4.x 修过的"中键没反应"。
   现在由 `TapCandidate` 在两个条件里放行：**此刻就能触发**，或**在等第二颗键**。
7. **贴边判定用掩码位**（新增 `Wg2EdgeTrack.MaskOfEdge`），不要求"纯边"：
   指针在角上时两个方向都算贴着。否则「贴左边缘」在离上角 100px 以内就失效，
   而 WG2 里它照样触发。
8. **导入器**：只写了键、没有笔画的条目落成 `Kind="tap"`；
   但**纯单击**（没位置、没第二颗键）仍然不导 —— 那是 Input Plus「单击也触发」的分工，
   导进来只是一条触发不了的死条目。`Title()` 补了 `"tap" => "按键触发"`。
9. 中键那一笔在离开角结算时顺手 `_middleTap = default`：不然抬起时还会按"只点了一下"
   去判中键菜单，用户看到"角落动作 + 菜单"一起发生。

### 四、顺手挖出来的坑：`MOUSE:n` 是两套编号

同一个文件里并存两套鼠标键编号，抄错一次「静音」就从"中键"变成"左键"：

| 场景 | 编号 |
|---|---|
| `gestures.json` 的 `KeyDown Key="MOUSE:n"` | Windows 鼠标数据：**0 左 / 1 右 / 2 中 / 3 侧键1 / 4 侧键2** |
| `Wg2Triggers` 的触发串（`mouse:n`） | **1 左 / 2 右 / 0 中 / 3 侧键1 / 4 侧键2** |

判据是 WG2 自带的默认配置：`Mute` = `MoveToEdgeCorner(Value:1) + MOUSE:2`，而静音在中键上。
自检里有一条断言拿它当样本钉住这件事。

### 五、验证

```
--only=TestCornerLeaveAndTap : 通过 49 项，失败 0 项
全量 Debug                   : 通过 8576 项，失败 0 项   （v1.7.119 是 8531）
--gesture-probe              : 合计 162/162 次认出了自己（100%）
```

新增 49 条断言分成六块，每条对着一个用户能感知的行为：

- 阈值与边角常量的关系（>20、≤100）；
- **离开角那一拍就执行**（滑到左边缘中段 / 上边缘中段）、还在角里不执行、之前是纯边不执行；
- **划出去不抢**（80px 不执行；=60 执行；60.1 不执行）、悬停移开不执行、已结算不再执行、
  多步手势不结算、挂起/录制/总开关关着都不结算；
- 贴边按键：左边缘命中、屏幕中间不命中、**在左上角上也命中**、键不对不命中、
  没位置不命中、带第二颗键走另一条、作用域匹配；
- 吞不吞：指针在边缘 → 进候选；在屏幕中间 → **不进候选**（普通中键照常）；
  右键组合 → 进候选（要开一笔等左键）；
- 导入器：贴边 + 中键不再丢、右键 + 左键不再丢（含侧键那一族）、**备注写对**、
  并且**拿导入结果直接喂运行期的判定函数**（只断言字段等于什么等于没测那条链）。

旧用例改了两条，都是 v1.7.120 有意改的：

- 「导入两条笔画/角落、跳过一条脚本」2/3 → **3/2**：「右键加左键」不再是"纯单击"，而是零笔画组合；
- 「纯单击配置不再导入」保留「静音」那半（它确实还是不导），去掉「右键加左键」那半，
  另加一条断言它导成 `Kind=tap` + 右键 + 左键。

### 六、还没做的

- **落下时借用**（上游 `A/K.cs:316-321`）：从角上滑出去、100ms 内又按回来时，
  上游拿刚离开的角当起点。我们按"此刻位置"重算，所以那一下会另起一段（不响）。
- **沿边再走一步**（20px / 250ms）：仍未做。
- 笔画**之后**再补一颗键（WG2 的「剪切」= 右键手势 + 左键）：那半截左键还是丢的。

## v1.7.119 — 自检里那条「取反词」假红修掉了：夹具目录名不许带数字

### 一、现场

v1.7.118 发版前后跑全量自检，两次都红在同一条上，而单跑永远是绿的：

```
[FAIL] 索引：取反词剔除对应条目
  →（0 条） · 夹具索引已就绪：10 个文件、9 个目录 · 索引 0.1 ms · 取 0 条 · 本地复核剔除 0 条
```

```
Debug 全量     ：通过 8524 项，失败 1 项
CI 产物全量    ：通过 8528 项，失败 1 项
--only=QbarIndex：通过 163 项，失败 0 项   ← 连跑两次都是绿
```

`取 0 条 · 本地复核剔除 0 条` 这两句放在一起是有信息的：**索引层就已经返回空集**了，
C# 侧的复核一次都没参与（否则剔除数不会为 0）。所以既不是"复核误杀"，
也不是"结果被裁窗口裁掉"。

### 二、根因：取反词是按「文件名 **或** 父目录全路径」匹配的

两处实现同义，正词与取反词共用一套 name_or_dir：

- Rust 侧 `build_parts` 的 `spec.neg` 分支（`name_or_dir` 同时查 `name` 与 `dir` 两个字段）
- C# 侧复核 `QbarSpecFilter.cs:110-111`：`leaf` 命中就剔，`dir.IndexOf(neg)` 命中也剔

而 `dir` 字段存的是**父目录全路径**（`split_path(&d.p)` 取 parent 整段）。
夹具树过去建在：

```
%TEMP%\inputplus-qbar-idxfix-<32 位随机十六进制>
```

这条断言用的是 `NegTerms = ["002"]`，夹具里确实有 `filler-002.txt` —— 意图是"名字带 002 的剔掉"。
但那串随机十六进制**偶尔正好含 `002`**，于是所有文档的父路径都命中取反词，
整棵树被一次性剔光：`filler-001` / `filler-003` 本来该剩下 2 条，变成 0 条。

概率是 30 个三字符窗口 / 4096 ≈ 千分之七，**每次全量独立掷一次骰子** ——
这解释了为什么单跑永远绿、全量偶尔红，也解释了为什么红的时候信息量为零。

### 三、怎么证的

不猜，直接让它必然发生：把夹具根名硬写成 `inputplus-qbar-idxfix-002-<guid>`，跑一次。

```
[FAIL] 索引：取反词剔除对应条目
  →（0 条） · 夹具索引已就绪：10 个文件、9 个目录 · 索引 0.1 ms · 取 0 条 · 本地复核剔除 0 条
```

与偶发时的签名**逐字一致**。根因钉死：不是索引坏了、不是跨查询缓存污染、不是夹具时序。

### 四、改了什么

1. **夹具根名不许有数字**（`SelfTest.QbarIndex.NewFixtureRoot`）：把 GUID 里的数字全去掉，
   十六进制只剩 `a~f`，6^32 种组合，唯一性足够。任何数字型取反词都不再可能命中它。
2. 两处共用这棵夹具树的地方都改走它：`TestQbarIndex`（`inputplus-qbar-idxfix`）、
   `TestSpecSearchAndEngine`（`inputplus-qbar-test`）。
3. **加两条断言钉住前提**，让同一个坑下次在改夹具那一行就现形：
   - `索引：夹具根名字不含数字（随机串不能再撞数字型取反词）`
     只看**文件名** —— `C:\Users\64381\...` 那段前缀自带数字，是环境给的，不该拿它判。
   - `索引：夹具根路径不含 002（否则下面那条取反词断言会把整棵树剔光）`
4. 那条断言的失败消息补上**夹具根路径**。它红的时候第一件想知道的就是"根在哪、撞了什么"。

### 五、验证

```
--only=TestQbarIndex : 通过 165 项，失败 0 项
全量 ×3              : 通过 8531 项，失败 0 项   （73s / 74s / 73s）
```

8531 = 原 8529 + 新增 2 条。

### 六、这类红为什么必须修掉

千分之七听起来很小，但它红的是**部署门**。这种"重跑一次就绿"的红最伤纪律：
第一次还会去查，第三次就会条件反射地重跑，等到真红那次也被当成偶发忽略掉。
所以要么让夹具确定，要么让断言诚实 —— 这次两件都做了。

产品行为没动：`-002` 依然会剔掉「路径里带 002」的条目（与 `2024` 能搜到
`D:\2024备份\` 里的文件是同一套语义，对称的）。

## v1.7.118 — 手画的线改成按 32 像素记点，「画了不认」89% → 100%；顺带修好「吸附关不掉」

### 一、现场

用户勾的四类差别里的第四类：

> 有些手势画了不认（尤其右键往下那一簇）

拿装好的 1.7.116 跑 `--gesture-probe`：把 `gestures.json` 里每条模板按真人手速重放三遍
（`一模一样` / `手抖 1.5px` / `手抖 3px`），看能不能认出它自己。

```
合计：145/162 次认出了自己（89%）
```

失败的 16 条**全是 2/3**：一模一样和 1.5px 都过，只有 3px 那条挂；原因一栏清一色
`手抖 3.0px → 距离超阈`。挑「最大化」那段看：

```
[一模一样] 手绘折点 2   命中  分数 0.000
[手抖 3px]  手绘折点 9   命中  分数 0.126      ← 同一条线、同样的起点终点
```

一条直线被记成 9 个折点，距离自然超阈。所以问题不在模板，在**我们怎么记这条线**。

### 二、根因：我们比上游密 16 倍地灌点

上游采点是按**固定步长**记的（`A/D.cs:357`）：`A_f8 = 1024`，判据 `DistanceSquared >= A_f8`，
即光标走出 **32 设备像素**才落一个点。一条 300px 的手势，上游只存 10 个点。

我们这边每个 `WM_MOUSEMOVE` 都往里塞（相当于 2px 步长）。同样 ±3px 的手抖：

| 采点步长 | 300px 上的点数 | ±3px 抖动折合的方向噪声 | 18° 合并能不能吃掉 |
|---|---|---|---|
| 2px（我们，修前） | ~150 | **56°** | 吃不掉 → 打散成一串折点 |
| 32px（上游＝我们，修后） | ~10 | **5°** | 轻松吃掉 |

方向噪声 ≈ `atan(抖动 / 步长)`：步长越小，同样的手抖在方向上放大得越厉害。
**上游那条 18° 合并阈值是配着 32px 步长调的**；我们原样搬了阈值，却把步长缩小了 16 倍。

顺带说明为什么不用 v1.7.105 的 `Dejitter`：它是"先估抖动幅度、再按估出来的幅度抽稀"，
而手抖是白噪声（均匀分布），幅度估不准时抽稀就时灵时不灵。`Decimate` 补的是上游真正的机制 ——
**按固定步长记点**，不需要估任何东西。

### 三、改了什么

**1. `GestureEngine.Decimate(points, step)`**：从起点开始，距离上一个**保留点**不足 `step`
就丢掉，够了才记；首尾点必留（末尾那点单独判一次，否则一笔的落点会被吞掉）。

**2. `DrawnStroke` 传 `CollectStepPx = 32.0`**，**只抽手绘那一侧**：

```csharp
public static WgStroke? DrawnStroke(IReadOnlyList<GestureMath.Pt> points)
    => StrokeOf(points, CollectStepPx);      // 手绘：设备像素，走 32px 步长
```

模板侧不走这一步，理由是坐标就是两套：模板是 0~1000 的归一化空间，套 32 等于按整笔 3%
抽稀 —— 那是改形状，不是去抖。模板本来就是"按同样步长录下来的"，再抽一次只会把折点抹掉。

### 四、验证

同一条 `--gesture-probe`，修后：

```
合计：162/162 次认出了自己（100%）
```

「最大化」那条在 3px 抖动下：**手绘折点 9 → 2，分数 0.126 → 0.000**。

撞车表（互相认成别人的那几条）没有新增，仍是三条先天同形的：
`新建≈新建`、`添加滴答清单任务≈搜索书签`、`后退≈backspace`。

新增 `TestCollectStep` 自检（`SelfTest.Gestures.Margin.cs`）：步长常量是 32；201 点直线抽成
6~9 点；首尾点保留；相邻保留点间距 ≥32；步长 0 / 少于 3 点 / 空输入原样返回；
端到端 ±3px 白噪声下折点 ≤3（修前 9）、距离 <0.05（修前 0.126）；画大 60% 仍命中。

顺带把 `SelfTest.HoldDrag.cs` 里「抓右边框中段竖着拖」那条失败查清楚了 —— 它一开始看着像
"落地层读太早"（`SetWindowPos` 投给窗口线程，最后一帧晚到），加了"等稳定再读"照样红，
稳定下来就是 436。**它不是测试的问题，是上面第五节那个产品缺陷**。断言保持"挪完立刻读"
（它本来打的就是正确的层），只留一次 +80ms 复读和状态回显，给下次红的时候省一轮排查。

全量 `--selftest`：**8529/0**。`--only=HoldDrag` 单跑 **240/0**。

### 五、顺带抓到的真 bug：吸附关不掉

追那条"宽度自己长 16px"的时候，把拖拽的几何输入打印出来，看到一行：

```
Resize几何 pt=680,410 track=260,240 420x320 edge=Right/Center off=4,400 snap=3/20 → 260,240 436x320
```

`snap=3` —— 可是这一段前面明明已经把 `AutoSnap` 写成 0 了。原因是起拖那一步：

```csharp
// 改之前（AltDragSink 的 BeginDrag）
if (_snap == 0)
{
    _snap = cfg.AutoSnap;      // ← 只有当前档位是 0 才从配置取
}
```

这条 `if` 的本意只有一件事：空格在拖动中把吸附临时关掉（`_snap = 0`），下一次拖动要能恢复。
但它把**设置里改档位**也一起挡住了 —— 只要 `_snap` 曾经是 3（上一次拖动开着吸附，
或者按过一次 Shift），之后无论 `AutoSnap` 改成几都不生效。用户看到的就是
**「吸附关不掉」**：设置里已经写了"关闭"，拖窗口还是会被吸到别的窗口/屏幕边上。

改成每次起拖都按「当前配置 + Shift 是不是真按着」重算：

```csharp
_snap = _shift ? 3 : cfg.AutoSnap;
```

Shift 按着起拖照样拉满（`hooks.c:958-963` 就是无条件设 3）；空格的作用范围本来就只是
"这一次拖动"，下一次起拖从配置重算正是它要的。

回归断言三条（`--only=HoldDrag`）：配置改成 0 之后下一次起拖 `snap` 必须是 0；
Shift 按着起拖、配置是 0 时仍要是 3；松开 Shift 回到配置值。

### 六、还没动的

- **角落/边缘手势要抬手才生效**：v1.7.116 只做了"认得出"，"不用抬手"那半还在上游那边
  （离开角落即执行 `A/K.cs:491-512`、沿边再走一步 `A/K.cs:514-537`）。
- **静音**（贴边 + 中键）、**新建**（右键 + 左键）两条上游手势仍缺触发方式：
  前者要"贴边 + 按键"，现有只有 `edgewheel`；后者是纯组合键、没有笔画路径。

## v1.7.117 — 按住右键停一下，菜单现在**不用松手**就出来了

### 一、现场

用户 2026-12-08 勾的四类差别里的第三条：

> 按住右键停一下，右键菜单不自己出来

WG2 里按住右键、停一下、再稍微动一点，菜单**在手指还按着的时候**就弹出来了；
我们这边要等松手。差的就是这半秒的时机。

### 二、根因：补发挂在"抬起"上

「判拖拽」这条闸（G6，v1.7.106）本身是对的：按下之后过了 `StartDragTimeoutMs`
才越过起手门限，说明用户是在拖东西、不是在画手势，于是取消手势并把这一次点击还回去。
问题在**还的时机**：

```csharp
// 改之前（GestureService.OnPoll 的 drag-timeout 分支）
ResetActive();
Interlocked.Exchange(ref _swallowUpVk, dragVk);
Interlocked.Exchange(ref _replayClickOnUpVk, dragVk);   // ← 要等抬起才补发
return;
```

上游不是这么做的。`B/d.cs:267-269` 判出超时后直接调 `A()`，而 `A()` 是
`B/d.cs:101` 那条**抬起收尾**路径 —— 也就是说它把"超时"当成"抬起"来处理，
补发在里面立刻发生。物理按键还按着，但系统已经收到了一次完整的 Down+Up，
菜单于是当场弹出来。

### 三、改了什么

**1. 补发改到超时当场**（`GestureService.OnPoll`）

```csharp
if (IsDragTimeout(_vk, dragTimeout, now - _activeSince))
{
    int dragVk = _vk;
    ResetActive();
    Interlocked.Exchange(ref _swallowUpVk, dragVk);   // 随后的真实抬起配对吞掉
    QueueReplayTap(dragVk, countAsTap: false);        // ← 当场补发（线程池，Down→40ms→Up）
    return;
}
```

`QueueReplayTap` 本来就是所有"按下吞了、没成手势"分支的统一入口
（起始超时 / 分段过多 / 抬手丢了 / 全屏中止），按下与抬起之间留 40ms，
坐标只取一次 —— 直接复用，不新开一条补发路径。

**2. 侧键 X1/X2 的 500ms 下限**（`DragLimitFor`）

上游 `B/d.cs:237-244` 对侧键取 `Math.Max(500, num)`：侧键在浏览器/资源管理器里
就是"前进/后退"，判错一次跳一页。照抄。

**3. 导入器开始写 `StartDragTimeout`**（`WGesturesPrefs.Apply`）

v1.7.115 时这一项是**故意跳过**的，理由写在代码注释里：那时候补发在松手时，
照搬 500 只会变成"手势被取消、菜单还要等松手"，比不写更糟。现在时机对齐了，
可以照搬本机 WG2 的 500。

**4. 判定抽成纯函数**（`DragLimitFor` / `IsDragTimeout`）

照 `StrokeExpired` 的先例：能直接喂值的就别在自检里造一个 GestureService。

### 四、验证

`--selftest --only=DragTimeout` **20/0**（新增 14 条断言）：

- 0 = 关闭，门限也是 0；
- 500ms 门限：400ms 不算、正好 500ms 不算（严格 `>`）、501ms 算；
- 侧键 X1/X2 在 250ms 配置下被抬到 500ms（300ms 不算、600ms 算）；
- 右键/左键不受这条下限影响；配置 800 时侧键保持 800；
- 导入 `{"StartDragTimeout":500}` → 设置里真的变成 500，且不再进「跳过」清单。

`--only=WgPrefs` **23/0**（改写了原来那条"只报告、不写入"的断言）。

### 五、要用户做一步

这项只在**重新导入一次 WGestures 配置**后才生效（或者在手势页把「判拖拽门限」手填 500）。
导入是幂等的：手势不会重复，只有设置项会跟着 WG2 走。

### 六、还没动的

- **有些手势画了不认（右键往下那一簇）**：剩下 16 条 2/3，根因是模板先天稀疏
  （2~3 点）vs 手绘 25~39 点，点数差 13 倍 —— `WgStroke.DistanceTo` 的"点数比 >10 即 +∞"
  与上游同款，所以不能靠放宽这条修，得看上游怎么让两边可比。
- **角落/边缘手势要抬手才生效**：v1.7.116 只做了"认得出"（起手约束），
  "不用抬手"那半还在上游那边 —— 离开角落即执行（`A/K.cs:491-512`）、
  沿边再走一步（`A/K.cs:514-537`）两条路径都还没搬。
- **静音**（贴边 + 中键）、**新建**（右键 + 左键）两条上游手势仍缺触发方式。

## v1.7.116 — 「先甩到边上再画」那一步，导入时被丢了

### 一、现场

v1.7.115 把外观对上了。用户 2026-12-08 在"最明显的是哪一种不一样"里把四类全勾了，
总评是「落实到体验上，感觉有很多地方都不一样」。这一版处理**角落/边缘**那一族：

> 角落/边缘手势要抬手才生效

### 二、找到的差别：`MoveToEdgeCorner` 这一步从来没写进模型

WG2 的手势是**步序列**：`MoveToEdgeCorner` + `KeyDown` + `Stroke`。
我们的导入器只把最后的 `Stroke` 取出来当普通笔画，**前面"到边上"那一步直接丢了** ——
因为 `MouseGesture` 里压根没有存它的地方（`Edge` 只对 `edgewheel` 有意义）。

丢的后果，逐条对照 `gestures.json`：

| 手势 | WG2 原义 | 导入后 | 后果 |
|---|---|---|---|
| 休眠 | 左边缘 + 右键 + `↓→` | 全局笔画 `↓→` | 和「关闭」（就是 `↓→`）**形状完全一样** |
| 任务管理器 | 上边缘 + `↑↓↑↓`，**认出来就执行** | 全局笔画 `↑↓↑↓` | 任何地方画都触发，还得抬手 |
| 静音 | 左边缘 + 中键 | **整条丢失** | 被当成"只写了起始键"跳过 |
| 新建 | 右键 + 左键（点一下） | **整条丢失** | 没有笔画，走不到任何分支 |

`--gesture-probe` 的实测把第一条钉死了：

```
关闭　≈　休眠　距离 0.0000        ← 撞车表里唯一一条"完全一样"
休眠（模板 3 点） → 1/3            ← 手抖 0.5px 认成了 关闭
关闭（模板 3 点） → 1/3            ← 手抖 1.5px 认成了 休眠
```

两条各 1/3，互相认成对方 —— 这就是"画了不认"里最典型的那个。

### 三、改了什么

**1. 模型里加起手位置**（`GestureModels.cs`）

```csharp
public int StartEdge { get; set; }      // 1 上 2 右 3 下 4 左，0 = 不限
public int StartCorner { get; set; }    // 1 左上 2 右上 3 左下 4 右下，0 = 不限
public bool HasStartConstraint => StartEdge != 0 || StartCorner != 0;
```

`Clone` / `CopyFrom` 都带上了 —— 少一个字段，"编辑器里保存一次就把约束抹掉"这种坑
要等到用户报障才会发现。

**2. 一个点落在哪个边角上**（`Wg2EdgeTrack.ZoneOf`）

`Update` 是给"指针在动"用的（有状态、带 16/20px 迟滞）。识别是**事后**算的，
再喂一次会搞乱真实的边角状态，所以另给一个**纯函数**，判定规则与 `Check` 的进入分支逐条一致：
6px 内算到了、两个垂直方向都 6px 内算角、离垂直边不到 100px 的地方**不算边**（角的地盘）。

**3. 模板变两步，识别按起手位置分层**

- `GestureEngine.EntryFor`：带约束的模板是 `[角步, 笔画]` 两步；不带约束还是单步。
- `Fingerprint` 把两个新字段混进去 —— 漏了它，改约束不会重建模板。
- `PickStroke` 的分桶从 2 轮变 4 轮：

  ```
  应用专属+约束对上 → 全局+约束对上 → 应用专属无约束 → 全局无约束 → 通配
  ```

  于是：**左边缘起手画 ↓→ 是休眠，屏幕中间画 ↓→ 是关闭**，两边都和 WG2 一致。

**4. 导入器把两步都搬**（`WGesturesImporter`）

- `MoveToEdgeCorner` + `Stroke` → `StartEdge`/`StartCorner`；
- `ExecuteOnRecognize: true` → `Immediate`（只有笔画才搬，边角/滚轮本来就不用等松手）。

**5. `--gesture-probe` 跟着走同一份分层**

以前 probe 自己写了一遍"应用专属 → 全局"，现在直接转发 `GestureService.MatchLayered`。
诊断逻辑和运行期一漂开，报出来的"撞车"就是运行期根本不会发生的事 —— 比不诊断更误导。

### 四、验证

`--gesture-probe` 前后（同一套 56 条笔画手势、同一组抖动）：

| | v1.7.115 | v1.7.116 |
|---|---|---|
| 合计认出自己 | 149/168（88%） | **152/168（90%）** |
| 休眠 | 1/3 | **3/3** |
| 关闭 | 1/3 | **2/3** |
| 撞车表里的「关闭 ≈ 休眠」 | 距离 0.0000 | **已消失** |

自检新增 `TestStartConstraint`（30 条断言，36/0 全过），钉住：
位置判得对（含"离角 50px 不算边"）、位置不同就不可比、分层分得出胜负、
导入器真的把 `StartEdge`/`Immediate` 写进去了。

### 五、还没动的

1. **静音（左边缘 + 中键）、新建（右键 + 左键）** —— 这两种触发方式我们没有对应的
   `Kind`（"贴边 + 按键"、"只有组合键没有笔画"）。要补得新增触发路径 + 界面 + 自检，
   不是这一版的量。
2. **手抖 3px 那一族（16 条 2/3）** —— 失败原因全是"距离超阈"或"点数差 13 倍不可比"。
   根子是我们的模板先天稀疏（WG2 的 JSON 只存起终点，2~3 点），手绘侧却会抖出 25~39 点。
   要修得让模板侧也走同一条加密路径，牵动所有手势的距离刻度，得单独一版对着 probe 调。
3. **判拖拽超时**（按住右键停一下，菜单不自己出来）—— 见 v1.7.115 的说明：
   WG2 是"超时那一刻当场还键"，我们的补发在松手时。要改的是那条路径的时机，不只是一个数字。

---



### 一、现场

> 其实我希望你能够模拟一下 wgesture2 模拟使用一下这个软件，然后再对比一下 input plus 的使用，
> 我感觉两者在使用上存在一些差别，最好能够在使用上能够对齐。

按这个要求把两边都摊开对了一遍：本机装着 WGestures 2.9.1（`C:\Program Files\WGestures 2`），
配置在 `%APPDATA%\WGestures2\2.9.1\`，**74 条手势、11 条角落/边缘触发**；
反编译源码在 `D:\Local AI\_归档\WGestures 2\src`，逐行核对过。

### 二、找到的差别

**1. 手势本身没差多少** —— 对照表（`docs/GESTURE-WG2-PARITY.md`）里那些项基本都对齐了，
连"点数差 10 倍就不可比"这条也确认过是上游原文（`A/P.cs:307-316`，比的是**原始点数**，
`B()` 返回的是一点一条记录），不是我们移植错。

**2. 真正没搬的是「外观与收尾节奏」** —— `WGesturesImporter` 只读 `gestures.json`，
**从来不读 `prefs.json`**。于是手势是同一套，看着、收着都不像：

| 项 | 你的 WG2 实际值 | 我们原来的默认 |
|---|---|---|
| 轨迹色 `PathColorRecognized` | `#35B3FFFF`（半透明青） | `#FF5900FF`（不透明橙红） |
| 轨迹粗细 `PathLineWidth` | **1.73** | 2.0 |
| 名称框位置 `GestureNamePos` | **0.17** | 0.25 |
| 执行后淡出 `FadeOutExecuted` | **关**（250ms 平滑淡出） | 开（瞬消） |
| 已执行名称色 `LabelColorExecuted` | `#20D678E6` | `#FF5900FF` |
| 名称框描边 `LabelBorderWidth` | 1.0 | 1（本来就一样） |

线更粗、颜色更艳、标签更低、执行后"啪"一下没了 —— 这几项叠起来就是"用起来不一样"。

**3. 顺手核出的第二件事**：`gesture-probe.txt`（2026-12-03 那次）里，
56 条笔画手势只有 **113/168 = 67%** 能认出自己，其中 `粘贴`/`系统设置`/`刷新`/`后退` 是 0/3。
根因是 4 条同形撞车（右键 ↓ 一簇），因为导入时把 WG2 的**尾步**（`KeyUp` / 中键）
丢掉了，本可区分的手势变成了三条一模一样的形状。这一条**本版没动**（见第五节）。

### 三、改了什么

**1. 新增 `Core/Gestures/WGesturesPrefs.cs`** —— 读 `prefs.json`，只认会改变手感的项：
颜色 4 个、尺寸 4 个、开关 4 个、数值 2 个。规则三条：
- 文件里**没写**的键不碰（落到我们自己的默认值上，绝不拿默认值覆盖用户调过的设置）；
- **越界/坏值当没写**（线宽只认 1~4、位置只认 0~1、颜色必须是 `#RRGGBB[AA]`）；
- 每次改动都留痕（`旧值 → 新值`），报告落在 `数据目录\gesture-prefs.txt`。

**2. 两处自动搬**：`--gesture-import` 整表导入时顺带读同目录/压缩包里的 `prefs.json`；
首次自动导入（手势表为空时的迁入）也会搬一次并写进 `app.log`。

**3. 新开关 `--gesture-prefs <路径> [--dry]`** —— **只搬外观，一条手势都不动**。
手势表是用户一条条调出来的，为了改个线宽去整表重导，风险和收益不成比例。
路径可以是 `prefs.json`、含它的目录、或者 `.wg28bw` 备份包。

**4. 有一项故意不写：`StartDragTimeout`（判拖拽门限）**。
WG2 的语义是"按住超过 500ms 没动 → 当场把按键还给你"，菜单在**按着的时候**就弹出来
（`B/d.cs:237-250`）。我们这条路径只在**抬起时**补发点击 —— 照搬数字的结果是
"手势被取消，菜单却还要等松手"，只添堵不对齐。所以它只出现在报告的「跳过」里。
要真正对齐，得让超时那一刻就补发，那是另一件事。

### 四、验证

- 新增 18 条断言（`TestWgPrefs`）：真实 prefs 的每一项映射、幂等（第二次应用 0 改动）、
  没写的键不覆盖用户值（线宽 3.25 / 位置 0.6 保住）、越界与坏值全部忽略、
  空对象不产生改动、导入流程里确实有「找 prefs.json」这一步、判拖拽只报告不写入。
- 全量自检 **8480 / 0**（1.7.114 是 8459 / 0）。
- 用真机 prefs 演练（`--dry`）：认出 14 项，实际改动 6 项、跳过 1 项。

### 五、还没动的（如实记录）

**同形撞车那一族**（`粘贴` / `粘贴并 Enter` / `刷新` / `系统设置` 全是右键 ↓）：
WG2 靠**尾步**区分它们 —— `粘贴` 是 `[按下, 笔画]`（画完即执行），
`粘贴并 Enter` 是 `[按下, 笔画, 松开]`（松手才执行），`系统设置` 是 `[按下, 笔画, 中键]`。
我们的导入器把尾步丢了，三条变一条。要修得让"步序列"进识别（含松手这一步），
牵动 `PickSteps` 与会话生命周期，**单独一版做**，不在这一版里顺手改。

## v1.7.114 — 「划完手势之后鼠标失灵一阵子」：吞掉的抬起配错了对

### 一、现场

> 划完手势之后有一段时间鼠标会失灵，这是不是你导致的一个 bug？

先摆证据（`--export-log` 明文日志 + `%TEMP%\inputplus-gesture.log`，19:33:31 启动的那次会话）：

- **没有**一条「钩子回调耗时」告警（>30ms 才记），也**没有**一次「鼠标钩子 1 秒 0 个事件 → 重装」；
- 19:35:28 那一笔「↗ 最大化」是**识别即执行**：动作在手指还按着时就做完了，抬起被配对吞掉；
- 19:33:50 的滚轮注入、19:35:31 的选区捕获都正常 —— 输入链路没被堵。

所以不是"卡"，也不是钩子被摘。**是按键状态没配对**：某一拍我们吞掉了按下，
它的抬起却没被我们吞回去，于是前台程序一直以为那颗键还按着 ——
右键菜单不弹、拖着的东西粘在光标上、点什么都没反应，直到下一次按下把它顶回来。
用户嘴里的"失灵一阵子"，在系统看来就是"某个键卡在按下态"。

### 二、两处能造成"按下没有对着抬起"的地方

**1. 抬起配对标记没有到期条件（`GestureService._swallowUpVk`）**

它只在被那一次抬起消费时清零。一旦那次抬起丢了（钩子被重装、锁屏/安全桌面、
回调抢不到状态锁而放行、事件被别的钩子吃掉），标记就一直挂着，
去吞**后来某一次普通点击的抬起** —— 而那一次点击的按下是放行的。
这一下就把"按下+抬起"拆成了两半，前台程序从此卡在按下态。

判据其实早就有，只是没用在它身上：`OnButtonCore` 里 `_active` 那条写着
"同一颗鼠标键在还没收笔时又按下，只可能是上一笔的抬起丢了 —— 直接收干净重来"。
`_swallowUpVk` 与它是同一件事，现在也照这条办：**同一颗键再次按下 = 上一拍的抬起丢了，
配对标记当场作废**。换一颗键（按住右键补左键这种组合手势）不作废 —— 主键的抬起还该吞。

**2. 补发的点击，按下与抬起各取了一次光标（`InputSender.TapMouseWithHold`）**

`SendInput` 的按键消息发给"消息到达那一刻光标下的窗口"。两条事件之间隔了 40ms，
各自 `GetCursorPos` 取坐标：光标只要挪过一条窗口边（贴边点、窗口动画、刚被切成前台），
抬起就落到**另一个**窗口上 —— 前一个窗口收到按下、永远等不到抬起。
现在坐标只取一次，两条事件共用同一个点（上游 WGestures 2 的补发也是这么发的）。

### 三、验证

- 新增 8 条断言：`DropStaleUpSwallow` 四个格子（同键/异键/无标记）、
  以及三条"接线必须真的在"（按下入口调用它、补发只取一次坐标、
  按下与抬起各发一条、老的双取坐标函数不许回来）。
- `--only=Gesture` **481 / 0**；全量 **8459 / 0**。

### 四、还没解释的部分（诚实记录）

日志里没有直接抓到"标记残留 → 下一次点击被吃掉"的那一拍（诊断行 `~~ 上一拍的抬起丢了：
抬起配对标记当场作废` 是本版才加的，**下次复现时它会在
`%TEMP%\inputplus-attach-diag.log` 里留下一条**）。
如果下个版本还出现"失灵"，请把这两份日志连同"失灵时鼠标是完全不动还是点了没反应"一起给我 ——
前者指向驱动/系统层，后者才在这条链路上。

## v1.7.113 — 识别之后轨迹真的换色了（补上 v1.7.112 漏掉的接线）

### 一、现场

> 如果未识别的是灰色，那么识别之后呢？识别之后颜色会更改，但是现在识别之后的颜色没有做更改，
> 在上游是有这个逻辑的。

v1.7.112 把「起手」改回灰（对齐 `PathColorNormal`），但换色的调用点只剩 `SettleOverlay` 那一处，
而它紧接着 `keepTrail:false` 把轨迹同帧清空。结果：**起手灰、收笔还是灰，颜色一次都没变**，
屏上唯一的变化是名称框底色。用户看到的就是"识别之后颜色没有更改"。

### 二、根因：换色跑在了"看不见的那一拍"

上游 `A/T.cs:506` 的 `A_f.A_f3.A(gestureIntent != null ? c() : C())` 在**每一次识别事件**里跑
（`A/m.cs` 的识别主循环 `A_f5?.Invoke((gestureIntent3, value2, false))`），所以是
"画的过程中、认出来的那一刻"换色；意图丢了还会退回 `C()`。

我们 2026-12-04 把这一行从预览路径里删了，理由是「`PickStroke` 只要够 30px 就一定给出最像的那一条」。
**这个前提是错的**：`GestureEngine.Match` 要同时满足"距离 ≤ 阈值"和"与次佳差距 > `WgTieMargin`"，
超了直接 `return (null, 1)`。所以预览出名字 ⟺ 真的认出来了，与上游同一套刻度。
那条注释把"通配 `*` 的兜底"当成了普遍行为。

### 三、改了什么

**1. 预览阶段换色（`GestureService.ApplyPreviewTitle`）**

| 时机 | 行为 |
|---|---|
| 画到阈值之前 | 灰（`Begin` 铺 `PathColorNormal`） |
| 认出来的那一刻 | 换 `PathColorRecognized`（分键色优先），整条线一起换 |
| 继续画到不像了 | 名字撤掉，颜色退回灰（上游同样会退） |
| 松手结算 | 名称框换「已执行」配色，轨迹同帧清空 |

决策抽成纯函数 `ClassifyPreviewTitle(title, previous)` → `Ignore / Show / RevertToPending`，
落地抽成 `ApplyPreviewStep(overlay, step, title, showName, px, py)`。
抽出来是为了**能被测到** —— 这一行删过两次（2026-12-04 删、v1.7.112 忘补），
两次都没人测到这条接线。

**2. 名字的显隐不再跟换色绑在一起**

`showName = ShowGestureName && !gesture.HideLabel`，只挡名称框。上游换色那行在
`if (A_f.D() && ...)` 外面，关掉名称照样换色；名字才受两道闸。此前我们只在
`SettleOverlay` 里认这两道闸，画的过程中无论设置如何都会弹名字。

**3. 自检**（`SelfTest.Gestures.cs`，新增 11 条）

- `ClassifyPreviewTitle` 五个格子：无→有 = Show、换成另一条 = Show、没变 = Ignore、
  有→无 = RevertToPending、一直无 = Ignore；
- 真覆盖层上量颜色：起手灰 → `Show` 后是配置的正红 → `RevertToPending` 后回到灰；
- 关掉名称时：颜色照样换、名称框 `Visibility` 是 `Collapsed`。

为此给覆盖层加了 `LabelVisibleForTest`（只读可见性，`LabelTextForTest` 读不出这个）。

### 四、验证

Debug 形态：

- `--selftest --only=Gesture`：**473 / 0**（462 + 11 条新增）
- 全量 `--selftest`：**8451 / 0**

发布形态（`dist/1.7.113/InputPlus.exe`，19,571,751 B，FileVersion 1.7.113）：

- 全量 `--selftest`：**8452 / 0**

多出来的那 1 条是"发布形态"专项探测（Debug 下跳过），两侧都是 0 失败。

### 五、与上游的关系

v1.7.112 那次对照表里「轨迹配色 ✅」其实是**登记早了**：`Begin` 对、`MarkRecognized` 有，
但调用点在看不见的那一拍。这一版才真的补齐。仍然保留的唯一偏离还是未识别提示 250ms（D15-05）。

## v1.7.112 — 鼠标手势全量对齐上游 WGestures 2

### 一、要求

> 各个方面我都想跟上游项目一致，好好修一修。

不是修某个 bug，是拿上游当基准逐项对照。基准取 `full/Resources/prefs.json` +
反编译源码，**不看字段初值**（v1.7.7 的教训：`FadeOutExecuted` 初值 false、出厂 prefs 是 true）。

### 二、四项确认（都是用户自己提过的增强，逐条问过）

| 项 | 上游 | 处理 |
|---|---|---|
| 未识别提示 | 同帧透明、一个字不留 | **保留**「灰轨迹 + 未识别」250ms（v1.7.17 的诉求） |
| 立即执行按住 | 识别即收 | **退回上游** |
| 轨迹配色 | 起手灰 → 识别紫 | **退回上游** |
| 名称框最小尺寸 120×52 | 没有 | **删掉**，完全照上游 |

### 三、改了什么

**1. 名称框外观**（`GestureOverlayWindow.xaml` / `.xaml.cs`、`GestureOptionsView.xaml`）

| 项 | 改前 | 改后（= 上游 `GestureLabelView.xaml`） |
|---|---|---|
| 圆角 | `Radius.All` = 12 | **16** |
| 投影 | `BlurRadius 16 / Opacity 0.45` | **`BlurRadius 8 / Opacity 0.5 / Direction -90 / ShadowDepth 0`** |
| 文字阴影 | 多挂一圈 `8 / 0.55` 黑晕 | **删掉**（上游只给边框挂投影，字是干净的白） |
| 最小尺寸 | `120 × 52` | **删掉**（尺寸只由 Padding + 文字决定） |
| 文字截断 | `NoWrap` | 补 `TextTrimming="CharacterEllipsis"` |

⚠ 第一遍只改了 XAML，**没生效**：`ApplyLabelLook` 里有一行
`box.CornerRadius = new CornerRadius(ThemeMetrics.RadiusCard)`，运行时会覆盖 XAML。
现在圆角走 `LabelCornerRadius = 16`，投影也搬进 `ApplyLabelLook` ——
设置页预览（`LabelPreviewNormal/Executed`）跟着共用同一份。
预览的 XAML 里此前还各挂着一份 `16 / 0.45`，正是因为各写一份，改一处另一处就漏了。

**2. 淡出四格**（`FadeOutTiming`）

上游 `A/T.cs` 两处**本来就不对称**，照抄这份不对称：

| `FadeOutExecuted` | 立即执行（`:519`） | 松手执行（`:540`） |
|---|---|---|
| `true`（出厂） | 停 100ms / 淡 1ms | 停 100ms / 淡 1ms |
| `false` | 停 250ms / 淡 250ms | 停 **50ms** / 淡 250ms |

**3. 删掉「立即执行后按住不收」（推翻 v1.7.11）**

`ImmediateHit` 改成执行完就地 `SettleOverlay(immediate: true)`，整条链一起删：

- 字段 `_immediateHoldVk` / `_immediateHoldGesture` / `_immediateHoldX,Y` / `_immediateHoldAt`
- `CompleteImmediateHold`、`ExpireImmediateHold`、`ImmediateHoldExpired`
- `HideOverlay` 里"排期收起一律不受理"那道门
- `OnOverlayGuard` 里那一支

**保留两样**：`_swallowUpVk`（抬起必须吞，否则前台收到一个没有配对的 MouseUp）、
`GestureHoldLimitMs = 8000`（现在只对**还在跟踪**的笔画生效，停手 8 秒 = 抬手丢了）。

**4. 轨迹两色模型（推翻 2026-12-04 晚的 T6）**

`Begin` 铺 `NormalColor()`（PathColorNormal，出厂 `#00000030` 灰），
`MarkRecognized()` 才换 `MainColor()`（PathColorRecognized，分键优先）。

T6 当时把起手挪到配置色，理由是"配置的颜色只闪一帧看不见"——而它只闪一帧，
**正是因为**当时也只在结算那一拍才变色。现在识别到就换，长手势有一整段是配置色。

**5. 删掉 `HitLabelLingerMs`**

`GestureService.HitLabelLingerMs = 250` 从来没被 `SettleOverlay` 读过
（那条路走 `HideOverlayFading` → `HoldOverlay(600)`），但自检一直在给它打包票 ——
等于"真实行为（100/1）一条断言没有，没人用的数字倒有断言"。
删掉，断言改成 `FadeOutTiming` 四格 + 真建一个覆盖层问 `FadeOutLabel()` 的返回值。

### 四、验证

Debug 形态：

- `--selftest --only=Gesture`：**462 / 0**
- 全量 `--selftest`：**8438 / 1**；唯一失败是「按住拖拽：抓右边框中段竖着拖不改高度」
  （宽度 429 vs 420），`--only=Drag` 单跑 **237 / 0**，第二次全量 **8440 / 0** ——
  全量跑时的偶发（flaky），不是回归。

发布形态（`dist/1.7.112/InputPlus.exe`，19,567,655 B，FileVersion 1.7.112）：

- `--selftest --only=Gesture`：**462 / 0**
- 全量 `--selftest`：**8440 / 0**

即打包后的产物与 Debug 行为一致，没有「只在发布剪裁下才炸」的分支。

### 五、与上游仍然不同的一处

未识别提示：上游同帧透明、不留字，我们保留「灰轨迹 + 未识别」250ms。
这是 v1.7.17 用户明确要求的（不加就分不清"没认出来"和"根本没触发"），
2026-12-08 确认时他也选了保留。见 `DECISIONS.md` D15-05。

## v1.7.111 — 写入一次之后浮层不再消失

### 一、现场

> 当前有 bug 啊，就是那个浮条使用一次之后它要消失了，除非我把文件名的这个编辑框点击一下，
> 它才会再次弹出来。

「用一次」= 搜索 → 选中 → Enter 写入。写入成功之后浮条就没了，而对话框还开着；
再想用它，只能先用鼠标点一下对话框里的「文件名」编辑框 —— 点完它才自己冒出来。

### 二、根因：收起来之后再没有谁能把它拉回来

`FileDialogBarService.AfterSubmit` 的成功分支是写死的：

```csharp
HideBar("回填成功");
```

问题不在"收起"这个动作，在于**收起之后没有任何东西会再显示它**。浮层的三条重显示路径
全都挂在"前台事件"上：

| 路径 | 触发条件 |
|---|---|
| `OnForegroundChanged` | 收到新的 `EVENT_SYSTEM_FOREGROUND` |
| `ScheduleAppearRetry` | 对话框"出现"时排的 120ms × 6 |
| `StartReShowTimer` | 从"前台离开对话框"那一支里排的 |

而回填恰好发生在**对话框就是前台**的时刻。收起浮层既没换前台、也没换焦点，
系统当然不会发前台事件 → 三条路一条都进不去 → 浮层一直不回来。
用户点一下「文件名」编辑框，对话框重新激活，这一下凑出了一个前台事件，它才跟着弹回来。

对照 `AfterNavigate`：那条路一直是「只有对话框真的没了才收」，提交是唯一的例外。

### 三、改法：该留的地方别收

* `AfterSubmit` 成功分支改成 `if (!KeepBarAfterSubmit(IsWindow(info.Hwnd)))` ——
  **只有对话框已经关闭才收起**，还开着就留着。
* 状态行写「已写入：文件名」，4 秒后自动让位给快捷键提示（复用 `ScheduleStatusClear`）。
* 新增 `FileDialogBarWindow.GiveKeyboardBack()`：把键盘**还给对话框**，浮层留着。
  撤直通钩子（它 `return 1` 吞键）、停焦点看守、退回 `WS_EX_NOACTIVATE`、
  `SetForegroundWindow(对话框)`；但不隐藏窗口、不清输入框、不解绑 owner。
  为什么必须换手：浮层留着却还吃着键盘的话，用户下一步点「打开 / 保存」、按方向键，
  键全落进浮层输入框 —— 那是同一个坑的另一个方向。

不改的方案：`HideBar` 之后延迟再 `ShowBar`。那等于「收了又自己弹出来」，
跟用户按 Esc 的意图冲突，也会让每次写入闪一下。**要留就一开始别收。**

### 四、钉进自检

新增 `TestDialogBarSubmitKeepsBar`：

* `KeepBarAfterSubmit(true)` 为真、`(false)` 为假 —— 语义是「看对话框活没活着」，不是「提交完了」；
* 真实窗口上 `ShowFor` → `SetQuery("报告")` → `GiveKeyboardBack()` 之后：
  浮层 `IsOpen` 仍为真、`KeyboardTaken` 与 `UsingKeyboardHook` 都归零、关键词还在。

### 五、验证

* `--only=FileDialog` **155 通过 / 0 失败**（含新增 5 条）
* `--selftest` 全量 **8430 通过 / 0 失败 / 1 跳过**

---

## v1.7.110 — Qbar 去掉左侧那根竖线，结果行圆角改成跟弹窗一致

### 本版内容

用户两句话，都是 Qbar 结果行的样子：

> 显示的文件如果被选中，它就会有一个蓝色的背景，同时这一条最前面还会有一个竖着的……
> 前面的这一根竖线是没有必要的，不仅不能够加深美观，相反会让人看起来不舒服。
> 而且这个圆角跟 Qbar 弹窗的圆角不一致，这点要修复一下。

### 一、竖条：删掉

那根 3 DIP 的竖条是 T4（2026-12-04）刻意加的：行底色是半透明的，垫在文字下面，
加深它会把文字对比度拉低，所以当时把"哪一行被选中"的信息挪到了竖条上。理由成立，
但**观感不成立** —— 它多出来一个部件，还让左内边距看起来只有 7（条 3 + 文字 10），
右边是 10，整行文字视觉上偏右。

现在整行底色是唯一的状态表达（`Brush.QbarRowHover` / `Brush.QbarRowSelected`），
竖条连同它的两个颜色资源、以及液态磨砂下按玻璃明暗给它换色的那套窗口级覆盖一起删了
（没有竖条，那两档颜色就是死代码）。

### 二、圆角：行比弹窗还圆

行用的是 `Radius.All` = 12，弹窗（`QbarWindow` 的 `Panel`/`TintFill`）是 8 ——
行贴着弹窗内壁，比弹窗还圆的时候，最上/最下一行的弧会顶出弹窗轮廓。

新增 `Radius.Qbar` = 8，**弹窗和结果行共用这一个资源**，以后调圆角只改一处。
为什么是 8 而不是 `Radius.All`：弹窗外形要跟 DWM 的原生圆角对齐
（C# 侧 `ThemeMetrics.NativeRadius = 8`，原生只有 8/4/0 三档），玻璃层的圆角才和它咬得上。

### 三、把这两条钉进自检

新增 `TestQbarRowChrome`：运行时把 `QbarRow` 模板真的实例化出来，检查

* 模板里**没有** 3 DIP 宽、左对齐的 `Border`（按形状找，不按名字找 —— 换个名字加回来也能抓住）；
* 底色块的 `CornerRadius` 取自 `Radius.Qbar`，且 `Radius.Qbar == 8`。

理由很直接：竖条是"上一个版本刻意加的"，只写在注释里迟早被人按 T4 的理由加回来。

### 四、验证

* `--only=QbarRow` **11 通过 / 0 失败**（含新增 6 条）
* `--only=FileDialog` 150 通过 / 0 失败
* `--selftest` 全量 **8424 通过 / 0 失败 / 1 跳过**（1.7.109 是 8419，+5 就是这组外观断言）

---

## v1.7.109 — 判据还差一半：`hwndFocus` 是我们，前台队列却不是

### 一、判据只查了一半

1.7.108 把判据从"我是不是前台"换成"焦点在不在我这里"，但**只查了 `hwndFocus`**。
这还留着一个同样类型的假成功：

* `SetForegroundWindow` 被前台锁挡住（返回 false，不抛异常）时；
* 我们仍然 `SetActiveWindow` + `SetFocus` 成功 —— 因为这是我们自己线程建的窗口；
* 于是 `GetGUIThreadInfo(本线程).hwndFocus == 浮层`，判据判定"抢到了"；
* **可是输入队列不在前台，键盘根本不会送到我们这个队列** —— 字照样进「文件名」框。

换句话说：`SetFocus` 只改"本队列里谁收键"，改不了"键盘送到哪个队列"。
两个条件必须同时成立才算真的拿到键盘：

| 条件 | 判据 | 管什么 |
|---|---|---|
| ① | `GetForegroundWindow()` 的线程 == 本线程 | 键盘被送进**哪个**输入队列 |
| ② | `GetGUIThreadInfo(本线程).hwndFocus` 是浮层 | 队列里**谁**收键 |

`DialogFocusLadder.FocusIsOurs` 现在两条都查，缺一条就继续降级
（AttachThreadInput → AltTap → 键盘直通）。1.7.108 只查 ②，等于把"前台没抢到"
也判成成功 —— 和 1.7.107 是同一个错误的两个方向。

### 二、顺手补一处"抢了不还"

`HideBar()` 以前只 `Hide()`，不管前台。1.7.107 开始浮层会抢前台，于是按 Esc 关掉浮层后，
前台落到 z 序里的下一个窗口（自检里实测出现过 `GetForegroundWindow() == 0`），
用户接着在对话框里打字就打给了别的程序。现在隐藏时若确实抢过键盘，就
`SetForegroundWindow(_dialog)` 还回对话框 —— 它自己队列里的焦点仍在「文件名」框上，
前台一回去，键盘自然落回原处。

### 三、验证

* `--only=FileDialog` **150 通过 / 0 失败**。
* `--selftest` 全量 **8419 通过 / 0 失败 / 1 跳过**（首轮有一条
  「能取到前台窗口信息」偶发失败，正是上面那处"抢了不还"；补完连跑两轮都过）。
* 明文探针 `<数据目录>\bar-focus-probe.txt` 现在同时反映两条：
  `焦点在浮层=True`（含①的前台线程校验）`直通=False 原因=「三件套 + 焦点已复核」`。

---

## v1.7.108 — 判据错了：`GetForegroundWindow()` 是浮层，键盘焦点却在对话框

### 本版内容

1.7.107 把"自动显示也抢键盘"接上之后，用户实测还是不行：

> 浮层出现就接管键盘这个功能是打开的，但是为什么在文件对话框浮层出来的时候，
> 我打字它却不会落脚在文件对话框浮层，而是会在文件名这里。

按 1.7.107 的逻辑，`ShowFor` 只要报告 `Result.Foreground` 就算成功，而现场明文日志
（`%TEMP%\inputplus-dialog-bar.log`）里三次触发全是这一行：

```
浮层已显示：SetForegroundWindow（weixin.exe …）
```

**"成功"是假成功。** 本版改的是一句判据。

### 一、根因：把"我是前台"当成了"我有键盘"

`GetForegroundWindow()` 和键盘焦点是**两个不同的东西**。浮层是文件对话框的
owned window，`SetForegroundWindow(bar)` 经常只是把前台/激活带到 owner 链上：

* `GetForegroundWindow()` 返回浮层 —— 旧代码据此判定抢到了；
* 键盘焦点其实还在对话框线程的输入队列里，`hwndFocus` 仍是 `#32770` 下面的
  Edit 控件 —— 所以打出来的字一个不少地进了「文件名」框。

唯一可靠的判据是 `GetGUIThreadInfo(threadId).hwndFocus`，跨进程可读：

```csharp
internal static bool FocusIsOurs(nint barHwnd)
{
    nint focus = DialogNative.FocusOfThread(DialogNative.GetCurrentThreadId());
    if (focus == 0) return false;
    if (focus == barHwnd) return true;
    return DialogNative.GetAncestor(focus, 2 /* GA_ROOT */) == barHwnd;
}
```

### 二、改法

**1. 判据反转，每一级都要复核焦点。** `DialogFocusLadder` 的 `TryForeground` 换成
`TryForegroundAndFocus`：拿不到焦点这一级就不算成功，继续往下走。三级（前台 /
`AttachThreadInput` / `AltTap`）全败才落到临时键盘钩子。全败时的诊断文案带上
现场三要素，下次出问题不用猜：

```
三级都没拿到焦点（前台 0x… class=…，本线程焦点 0x…，前台线程 …）
```

**2. 三件套补齐。** 只做 `SetForegroundWindow` 会漏掉另外两半：

| 调用 | 管什么 |
|---|---|
| `SetForegroundWindow` | 全局前台窗口 |
| `SetActiveWindow` | **本线程**的激活窗口（浮层正是本线程建的，所以这一半能补） |
| `SetFocus` | 输入队列的焦点 |

`SetActiveWindow` 只对本线程创建的窗口生效 —— 这也是它以前被漏掉的原因，
但对浮层恰好有效。复核用 10ms × 8 拍轮询，避免和 WPF 的布局/激活抢时序。

**3. 焦点看守（`ArmFocusGuard`）。** 抢到之后 120ms × 8 拍（≈1 秒）盯着焦点：

* 被对话框顶回去 → 前两拍重抢一次；
* 还被顶 → 转键盘直通（临时 `WH_KEYBOARD_LL`，`return 1` 吞掉原按键，
  字由程序自己送进搜索框，不会再漏进文件名框，15s 无输入自动卸）；
* 用户已经开始打字（`QueryBox.Text.Length > 0`）或浮层关了 → 立刻停手。

**4. `InstallRedirect` 幂等。** 装第二个钩子会把第一个漏在系统里（没有变量指向它，
永远卸不掉）。补一行 `if (_redirect != null) return true;`。

### 三、验证

* `--only=FileDialog` **150 通过 / 0 失败**（1.7.107 是 149，+1 —— 新增的就是
  「焦点必须真的在浮层上」那条，也就是这次漏过去的那一格）。
* `--selftest` 全量 **8418 通过 / 0 失败 / 1 跳过**。总数比上一版少 1 是因为有
  按环境条件执行的项（索引是否已建、更新源是否可达等），不是删了断言；
  判据只看失败数为 0。
* 新增断言把这次的坑钉住：**"接管键盘后，焦点必须真的在浮层上，或者已经启用直通"** ——
  1.7.107 只断言了"要键盘时一定显示"和"要么接管要么给原因"，所以假成功能溜过去。
* 明文探针 `<数据目录>\bar-focus-probe.txt`：

```
shown=True open=True KeyboardTaken=True 焦点在浮层=True 直通=False
原因=「SetForegroundWindow + SetActiveWindow + SetFocus（焦点已复核）」
```

### 四、代价

多了一次 `GetGUIThreadInfo` 复核（微秒级）+ 最长 80ms 的轮询，只在浮层显示的那一下发生。
抢不到键盘时不再"假装成功"，状态栏会明说「没抢到键盘：点一下搜索栏就能打字」。

---

## v1.7.107 — 文件对话框浮层"打了字却进了对话框"：自动显示那条路径写死了"不抢焦点"

### 本版内容

用户报的是：浮层出来的时候，键盘打的字应该默认落进浮层。查下来是**能力没接上**，
不是焦点阶梯不灵 —— 阶梯本身有四级降级，但**自动显示那条路径从来没叫过它**。
顺着这条线还挖出一个真 bug：焦点阶梯第 2 级的 P/Invoke 一直指错 DLL，
也就是说"第 1 级抢不到就整条崩"，以前因为自动显示根本不抢焦点，所以几乎碰不到。

### 一、根因一：`takeKeyboard: false` 是写死的，热键那条路才是 `true`

自动显示走的是 `FileDialogBarService.AttachAndShow`，最后一行是：

```csharp
ShowBar(info, classification, takeKeyboard: false);   // ← 打开「另存为」走的就是这条
```

`ShowFor(..., takeKeyboard: false)` 的分支只做一件事：

```csharp
SetNoActivate(true);
detail = "只显示不抢焦点（点输入框即可打字）";
```

全仓给 `takeKeyboard: true` 的只有一处 —— 热键 `ToggleBar()`。于是：

* 对话框一出现 → 浮层带 `WS_EX_NOACTIVATE` 显示 → **键盘焦点还在下面那个对话框的「文件名」框**；
* 用户看到搜索栏就在眼前，直接打关键词 → 字符全进了对话框；
* 想搜文件，必须先**用鼠标点一下搜索栏**。

补显示的三条路也一样：`ScheduleAppearRetry` 的重试命中、`TryReShowOnce`、
`OnForegroundChanged` 里前台回到对话框时，原来都是 `takeKeyboard: false`。
**四条路全都不拿键盘**，所以"浮层在眼前但字不进来"不是偶发，是必然。

### 二、根因二：`DialogNative.GetCurrentThreadId` 绑在 `user32.dll`（应在 `kernel32.dll`）

写这条自检用例时它当场炸了：

```text
[FAIL] 浮层：抢键盘契约不抛异常
       → Unable to find an entry point named 'GetCurrentThreadId' in DLL 'user32.dll'.
```

P/Invoke 的入口点**只在调用那一刻**才解析，所以：

* 第 1 级 `SetForegroundWindow` 成功的机器上，永远看不出来；
* 第 1 级被前台锁挡住、走到第 2 级 `AttachThreadInput` 时 → 抛
  `EntryPointNotFoundException` → `ShowFor` 抛出 → 被 `ShowBar` 的 `catch` 吞掉 →
  **浮层直接不显示**，日志里只有一句"显示文件对话框浮层"。

这就是"这功能有时候有、有时候没有"的又一种成因。**如果只做本版的第一条改动、不修这条**，
等于把"搜不到"换成"浮层不出来" —— 新默认一上线就必然踩到，所以它必须同一个版本里修掉。

同一行错误还在 `ThreadKeyboardSender.SendCtrlChord` 里（`ThreadInput` 兜底通道）：
每次调用都在 `GetCurrentThreadId` 那一行炸掉，调用方一律当成"这条路不通"，
线程级注入等于从来没生效过。两处一起改成 `kernel32.dll`。

### 三、改法

1. 新增 `FileDialogBar.TakeKeyboardOnShow`（默认 **true**）。自动显示、补显示重试、
   前台回归重显示三条路统一按它传 `takeKeyboard`；热键那条保持不变（一直是 true）。
2. **抢不到键盘不许把浮层藏掉**。`ShowFor` 的失败分支原来是 `HideBar(); return false;`，
   在提升进程（微信 4.x 那种）或前台被锁死的机器上，浮层连同"点一下就能打字"的退路
   一起消失。现在改成退回带 `WS_EX_NOACTIVATE` 的"只显示"，返回 `true`，
   脚注行写 **「没抢到键盘：点一下搜索栏就能打字」**（`HintNoKeyboard`）。
3. `FocusQueryBox(activate)` 统一"抢到前台后聚焦输入框"这件事，并**排队再补一拍**
   （`Show()` 之后第一帧还在布局，WPF 可能把焦点交还窗口，用户第一下按键就漏进对话框）。
   `activate` 只在**真抢到了前台**时传 true —— 裸调 `Activate()` 失败时 Windows 会把前台
   交给 z 序里下一个程序（实测是 Edge，见 `OpenOverlay` 的注释），那浮条就没了。
4. 焦点阶梯第 2 级整段套 `try/catch`：attach 被拒、入口点异常都只降级到第 4 级，
   不再把异常扔给调用方。
5. 设置页「文件对话框浮层」里加一条勾选：**浮层出现就接管键盘（直接打字搜索）**，
   带上"抢不到会自动退回点一下才打字"的说明。想先在对话框里改文件名的用户可以取消勾选，
   回到 1.7.106 的行为。

### 验证

* 全量自检：**8419 通过 / 0 失败 / 1 跳过**（v1.7.106 是 8410，本版 +9 条断言）。
* `--only=FileDialog` 子集：**149 通过 / 0 失败**。
* 新增断言（8 条）：
  * 默认就接管键盘；老配置缺这一条时也按默认接管；关掉能存下来（JSON 往返）；
  * `GetCurrentThreadId` 能从 `kernel32` 解析（调用不抛入口点异常）——
    **这条在修之前必 FAIL**，实测报的就是上面那段 `Unable to find an entry point …`；
  * `ThreadKeyboardSender.GetCurrentThreadId` 的 `DllImport` 值以 `kernel32` 开头；
  * 要键盘时一定显示（抢不到也不许藏）；显示后要么已接管、要么给出"退回只显示"的原因；
  * 不接管键盘时照样显示、且确实没接管。
* 抢键盘这条自检是**在真实抢前台的条件下跑的**：同一个用例在两次运行里分别走了
  `Foreground`（第 1 级抢到）和 `AttachThreadInput` 分支 —— 这次第 1 级被挡住，
  正好把上面那个 P/Invoke 的洞照出来。

## v1.7.106 — 文件对话框浮层"输入关键词搜不到"：索引从没被叫醒，空态文案也从没画出来

### 本版内容

用户报的是"文件对话框浮层里输入文字搜不到"。查下来不是一个 bug，是**同一件事上的两处断点**，
两处都会单独造成"看起来完全没反应"：

1. 索引是**按需打开**的，而浮层这条路**从来没叫过它** —— 所以关键词查询在界面上是**恒 0 条**；
2. 空态文案（"没有匹配的结果"）和状态消息（`SetStatus` 的每一条）**只写进私有字段 + ToolTip**，
   界面上一行都不显示 —— 所以"恒 0 条"这件事连"0 条"都不会告诉你。

### 一、根因一：`QbarIndex` 是"按需打开"，浮层没按那个开关

启动时 `App` 只调 `QbarIndex.Arm()`（`App.xaml.cs:1045`），它**只上膛**：

```csharp
if (!EagerMode) ArmLazy();   // _status = "索引按需加载（首次搜索时打开，空闲自动释放）"
```

真正打开索引要有人调 `Start()` → `EnsureAwake()`。全仓调它的地方只有 qbar 主窗口
（`QbarWindow` / `QbarProviders.MatchFiles`）、设置页的索引卡片、以及几个命令行入口。
`DialogSearchProvider.Search` 里**没有这一步**，于是：

* `QbarIndex.Ready` 一直是 `false`；
* `QbarTantivyBackend.TryRun` 老老实实返回 `false` + "索引未就绪"；
* `QbarSearchEngine.Run` 给出 `Backend = "off"`、0 条命中；
* 浮层拿到空列表，写一句"没有匹配的结果"（而且这句也看不见，见根因二）。

**这不是"慢"，是恒假**：同一进程里只要没打开过 qbar 主窗口，浮层里搜什么都"没有"。
qbar 主窗口搜同一个词一切正常 —— 因为那边替他把索引打开了。

现场证据（`--index-status`，索引本身是好的）：

```text
状态: 沿用已建好的索引：587,128 个文件、185,895 个目录
原生库: ipidx/0.1.0 schema=3 ok        查询 p50: 4.6 ms / p95: 22.0 ms
```

修法：在 `DialogSearchProvider.Search` 的非空查询分支里补上 `QbarIndex.Start()`
（幂等、不阻塞，只在后台把索引打开），与 qbar 侧那条路对齐。

### 二、根因二：`SetStatus` 写的东西从来没上过屏

`FileDialogBarWindow.SetStatus` 全文只有三行：

```csharp
_status = text ?? "";
Panel.ToolTip = _status.Length == 0 ? null : _status;   // ← 只进了 ToolTip
```

`_status` 除了 `SetRows` 里再赋一次值，**没有任何一处读取它**；XAML 里也没有承载它的控件。
`QueryBox` 又没有 placeholder。于是浮层一出现就是一条**空白输入框**：用户打字，
屏幕上不出现"没有匹配"，不出现"正在打开索引"，也不出现任何一条 `SetStatus`
（"正在写入对话框…"、"已添加收藏"、"导航失败：…"全都在这一档里）。

修法：脚注行（`Footer`，输入框上方那一行）加第三份内容 `HintText`，
`RenderHint()` 统一决定显隐：

* 有结果 → 显示快捷键提示（原来的 `FooterText`）；
* 没结果而有话要说 → 显示 `HintText`（空态/状态/原因）；
* 鼠标悬停在某行上 → 仍然优先显示该行的路径面包屑。

顺带修正文案：范围切换是 **Ctrl+Tab**（`OnPreviewKeyDown` 里 `Key.Tab` + `ModifierKeys.Control`），
原文案写的 "Tab 切换范围" 是错的（Tab 是焦点循环）。

### 三、根因三：后端"为什么没答"被丢在搜索层里

`DialogSearchProvider` 原来只取 `outcome.Hits`，把 `outcome.Backend` / `BackendDetail` 全丢了，
`catch` 也只留一条 `CoreLog.Warn`（而日志是加密的，翻不到）。现在搜索层返回的是
`DialogSearchResult`（条目 + 一句原因 + 要不要重查），0 条时按排查顺序给话：

| 情况 | 浮层上显示 | 会不会自动重查 |
|---|---|---|
| 索引正在打开/建立 | 正在打开文件索引（首次搜索要等它一下），马上重查 | 会 |
| 索引不可用（原生库缺失 / 禁用 / 自检进程） | 文件索引不可用：<原因>（设置 → 搜索 →「索引与后端」） | 不会（等也没用） |
| 索引在、这一次没答上来（查询报错 / 正文索引关闭） | 索引这次没答上来：<后端原话> | 不会 |
| 被优先级规则藏了 | 没有匹配的结果（N 条被优先级规则隐藏…） | 不会 |
| 索引有命中但被范围筛掉 | 没有匹配的文件夹（换 Ctrl+Tab…） | 不会 |
| 真没有 | 没有匹配的结果 · 试试更短的关键词 | 不会 |

### 四、打开索引的那 200ms 不许卡在界面线程上

搜索跑在界面线程（预算 80ms），打开一份 77 万条的索引是几百毫秒。所以：
`Start()` 只负责在后台开库，浮层这边挂一个 250ms 一拍的短定时器（最多 10 秒），
`QbarIndex.Ready` 一变真就**拿输入框里现在这句话**重查一次。

重查读"现在这句话"而不是当初那个词，是为了两边都对：一是用户还在继续打字，
拿旧词查会把新结果盖掉；二是旧词一旦和新词不等、定时器就自己停了，
而用户恰好在这一拍停手 —— 那就永远停在"正在打开"。

### 五、新增诊断入口：`--dialog-search "词" [--folders]`

排"文件对话框里搜不到"的第一条命令，跑的就是浮层这一条链路（不建浮层、不开对话框）：

```text
=== 文件对话框浮层的搜索链路 ===
索引（查询前）: 文件索引未建立 · Ready=False Building=False Starting=False
第 1 次: 0 条 · 207.2ms · Ready=False · 正在打开文件索引（首次搜索要等它一下），马上重查
第 2 次: 20 条 · 96.8ms · Ready=True · （后端答了：真没有）
唤醒索引次数: 2
后端一句话: 沿用已建好的索引：587,128 个文件、185,895 个目录 · 索引 25.2 ms · 取 400 条 · 本地复核剔除 1 条
命中:
  [目录] C:\Users\64381\AppData\Roaming\kimi-desktop\daimon-bundle\release
  [文件] D:\Local AI\git\Quick Achieve 源代码\tools\release.ps1
```

报告写到 `%TEMP%\clp-dialog-search.txt`。退出码 0 = 有结果，3 = 没有。

### 验证

* 新增断言 5 条（`SelfTest.FileDialogBar`）：
  空查询**不**唤醒索引（省内存的边界）、非空查询必须唤醒、没结果必须给原因、
  原因必须提到"索引"、等也没用时不许标成待重查；
  另加 3 条界面断言：空态文案真的可见、状态消息与空态共用那一行、有结果时不让文案占位。
* 全量自检 **8410 通过 / 0 失败 / 1 跳过**（v1.7.105 是 8398）。
* `--dialog-search` 实测（本机 773,023 条文档）：首次查询 ~210ms 唤开索引 → 250ms 后重查命中，
  文件与文件夹两种范围都能出结果；`filedialog-bar-empty.png` 离屏图留作空态版式对照。

---



### 本版内容

用户报的是"手势有时候划出来，但是没有跟当前已经有的手势对应上"。对照上游 WGestures 2 源码
查下来，**阈值、容差、距离算法全是对的**，漏掉的是它们依赖的一个前提。

### 一、根因：采样密度比上游密 16 倍，滤波却没跟上

WG2 记点是有门槛的（`A/D.cs:357`）：

```csharp
public int A_f8 = 1024;
...
if (a_f8.DistanceSquared(mOUSEMOVEPOINT.x, mOUSEMOVEPOINT.y) >= (double)A_f11.A_f8 ...)
```

`DistanceSquared >= 1024` 就是**光标移动 ≥32px 才记一个点**。用户画一条 300px 的手势，
引擎里只有 10 个点；±6px 的手抖落在 32px 的步长上只是约 10° 的方向噪声，18° 合并直接吃掉。
所以 WG2 里 `>128 点` 和 `10 倍点数比` 那两道上限**根本碰不到**——它们是给"每 32px 一个点"
的数据写的。

InputPlus 从钩子环里按 **2px** 灌点（`OnPoll` 的 2px 门槛），把 WG2 的距离算法、18° 合并、
128 点上限、10 倍点数比**原样搬了过来**，唯独没有搬"采点门槛"。结果：

| 这一次的手抖 | 模板折点 | 手绘折点 | 距离 | 结果 |
|---|---|---|---|---|
| ±0px | 3 | 5 | 0.016 | 命中 |
| ±2px | 3 | 6 | 0.019 | 命中 |
| ±4px | 3 | 23 | 0.093 | **超阈值** |
| ±6px | 3 | 107 | **+∞** | **判「不可比」** |
| ±8px | 3 | 124 | **+∞** | **判「不可比」** |

这就是"有时候"的由来：手稳就中，手稍微一抖就完全不中，中间**没有过渡**。
日志里那一串「手势未命中（偏差 1.000）」正是 `+∞` 折成的 1.000。

### 二、修法：入引擎前按自身抖动幅度去一遍抖（`GestureEngine.Dejitter`）

容差不是写死的像素，是从轨迹自己身上量出来的（`NoiseScale`：相邻三点"中间点到底边连线"
垂直距离的**中位数**——用中位数不用最大值，因为一个真实拐角会产生很大的偏差，最大值会被它带飞）。

```csharp
double epsilon = Math.Clamp(noise * 3.0, 2.0, extent * 0.06);
var thin = Simplify(points, epsilon);
```

下限 2px 让干净轨迹基本不动（"画大画小一样"这条没被破坏），上限 6% 保证再抖的轨迹
也不许把真实形状磨掉。位置在**原始坐标**里、`StrokeCanonicalizer` 之前：抖动本来就是
像素级的东西，量它在像素里量；形状才用相对量。

修后同一组数据：

```text
±0px → 5 折点 0.016    ±2px → 5 折点 0.017    ±4px → 5 折点 0.018
±6px → 4 折点 0.009    ±8px → 4 折点 0.017          （阈值 0.05）
```

### 三、未命中的日志要能读懂（`GestureEngine.Explain`）

`Match` 把所有失败都折成 `(null, 1)`，日志里只有一句「偏差 1.000」——读不出是"形状差了 0.06"
还是"折点数差 40 倍根本没比"，而这两类的处置办法完全不同。现在未命中会写清：

```text
手势未命中（偏差 1.000）；最接近的是 关闭，距离 0.061（阈值 0.050，超了 0.011）
手势未命中（偏差 1.000）；没有一条可比：关闭 —— 折点数比 41 : 3，手绘侧超 10 倍
手势未命中（偏差 1.000）；最接近的是 关闭，距离 0.003（被歧义判掉）
```

代价只在未命中那一笔上多跑一遍候选，命中路径完全不经过它。

### 四、顺带更正一处错注释

`StrokeOf` 里原写"WG2 是 20 设备像素采样"，实际是 32px（`A_f8 = 1024` 开根）。
这个数字是本次定位的关键，写错会让人以为 16 倍采样差距只有 8 倍。

### 对照上游后确认**不是**问题的几处

- 阈值 `0.05` / 容差 `0.01` / 立即执行 `0.035` —— 与 `A/m.cs` 的 `A_f11`、`a_f` 一致；
- 耦合距离 DP（`WgStrokeDistance.Compute` ↔ `A/G.cs` 的 `A(Vec2[],Vec2[],int,int)`）——
  连起点格 `0.0`、其余格初值 `0.2`、`while (steps < 4)`、每段代价 `acc * (pSpan + qSpan)`
  都逐行等价；
- 18° 合并（`MergeAngle = 0.1`）、128 点、10 倍比 —— 数值全部对得上；
- 尺度不变：同一个相对形状画 80 / 200 / 600px，距离都是 `0.00000`
  （归一化是等比缩放，不引入角度畸变）。

### 验证

全量自检 **8398 项通过、0 项失败**，新增 1 个用例方法 `TestGestureMargin`，9 条断言：

```text
[PASS] 手势距离与画多大无关（尺度不变）                    80/200/600px 都是 0.00000
[PASS] 快画（采样稀到 25px 一个点）仍然认得
[PASS] 拐角被抹成 30px 圆弧仍然认得                        r30=0.023 r60=0.034
[PASS] 两段长短比例变了仍然认得
[PASS] 起笔过冲一点点仍认得
[PASS] 只有方向串的手势，段长不相等也认得
[PASS] 手抖 ±8px 仍然认得（修前是「不可比」判 +∞）          最差 0.017
[PASS] 未命中的说明里带上了最接近的手势和距离
[PASS] 校正放弃时（10° 歪 + 20px 圆角）距离仍在阈值内
```

---

## v1.7.104 — "连续 3 次没回到钩子"其实可以是"昨天 2 次 + 今天 1 次"

### 本版内容

v1.7.103 修的是熔断**档位**不过期；这一版修同一个毛病的另一半：**触发它的那个计数**也不过期。

`GestureService` 判"这台机器上的补发不可信"靠的是 `_replayUnobserved`：连续 3 次补发都没回到钩子
就记一档打击（15 秒不接管鼠标按键）。但这个"连续"只有一处清零 —— 补发成功的时候：

```csharp
if (Interlocked.Read(ref _lastInjectedMouseSeenAt) >= issuedAt)
{
    Interlocked.Exchange(ref _replayUnobserved, 0);   // ← 唯一的清零
    ...
}
```

于是两次孤立的事件能被凑成一段故障：昨天两次补发没回来（可能只是 160ms 的检查窗刚好错过、
钩子线程被挤了一下），今天再来一次，就凑满 3 次 —— 记一档，15 秒内手势不接管鼠标按键，
而这三次之间根本没有任何关联。

### 一、给"一段故障"一个统一定义（`InputSender.FaultEpisodeMs`）

v1.7.103 里的 `StrikeDecayMs` 改名成 `FaultEpisodeMs`（十分钟），并升级成"**所有**跟连续失败
有关的状态都用它"：档位衰减用它，补发连击也用它。同一个概念只留一个定义，两边不会对不上。

### 二、连击按时间窗重算（`GestureService.ReplayMissRunExpired`）

```csharp
internal static bool ReplayMissRunExpired(long nowMs, long lastMissAtMs)
    => lastMissAtMs == 0 || nowMs - lastMissAtMs >= InputSender.FaultEpisodeMs;
```

记录每次失败的时刻，跟上一次隔了十分钟以上就从这一次重新数；补发成功时把这个时刻一起清掉
（这一段到此为止，下一次不该接着 2/3 往下走）。

**阶梯行为没变**：真坏的环境里，熔断期间手势不接管 → 不会产生补发 → 到点重试再失败，
这几次失败仍然落在同一段里，照样一档一档升到 5 分钟。变的只是"隔了很久的孤立事件"
不再被算进同一段。

### 验证

全量自检 **8393 项通过、0 失败**，新增 4 条断言：

```text
[PASS] 补发连击：没记过时间戳就是新的一段
[PASS] 补发连击：隔了 1 分钟仍算同一段
[PASS] 补发连击：隔了 9 分 59 秒仍算同一段
[PASS] 补发连击：满 10 分钟算新的一段（昨天的两次不该凑进今天）
```

---

## v1.7.103 — 熔断档位只增不减：那段"清零"其实一次都没执行过

### 本版内容

v1.7.102 修完"开机自启后全哑"之后，接着复查熔断模型时发现的问题 —— 不是新缺陷，
是从 v1.5.1 引入限时熔断那天起就一直在那儿。

**熔断的档位（15s → 30s → 60s → … → 300s）本该"一段故障一段账"，实际却是"一个进程一本账"。**

```csharp
internal static void ClearInjectionBlocked(string reason)
{
    Interlocked.Exchange(ref _lastStrikeAtMs, 0);
    if (Interlocked.Exchange(ref _blockedUntilMs, 0) == 0) return;   // ← 早退
    Interlocked.Exchange(ref _blockStrikes, 0);                      // ← 永远到不了
    ...
}
```

清零写在"正在熔断"这个分支后面。可**熔断期间手势根本不接管、补发也不会发生** ——
等补发真的成功时，熔断早已自然到期，走的就是上面那个 early return。
于是 `_blockStrikes` 只增不减：

| 场景 | 旧行为 |
| --- | --- |
| 上午 3 次孤立失败（每次都被成功补发证明过"能注入"） | 15s → 30s → 60s |
| 下午再失败一次 | **直接 300s**，跟这一天的实际状况毫无关系 |
| 跑了一整天的进程 | 之后每次失败都是 5 分钟不接管 |

这跟代码自己的注释（"补发一旦成功回到钩子就立刻解除"）是矛盾的：解除是解除了，
**惩罚却在累加**。

### 一、成功即归零（不管当时是不是正熔断）

`ClearInjectionBlocked` 里两行清零挪到早退**之前**：只要有一次补发真的回到了钩子，
就证明这台机器能注入，档位回到一档。日志仍然只在"真的解除了一个正在生效的熔断"时打。

### 二、十分钟没有新故障，也归零（`StrikeDecayMs`）

还有一条角落：连续失败之后用户可能几小时不再用手势（只打字），档位就冻在那儿，
等下一次失败直接吃高档位。新增纯函数：

```csharp
internal static int StrikesForNextFault(long nowMs, long lastStrikeAtMs, int strikes)
    => lastStrikeAtMs != 0 && nowMs - lastStrikeAtMs >= StrikeDecayMs ? 0 : strikes;
```

十分钟是"人手一段连续操作"的量级：这段时间里一次都没再失败，就不该算进同一段故障。

**阶梯本身保留**：真是"这台机器注不了入"的环境，重试太勤会每 15 秒吃掉用户一次点击，
所以一路加长到 5 分钟封顶这件事没错 —— 错的只是"加长之后再也不回头"。

### 三、顺手修掉一条偶发自检

`附加菜单会话：卡片左外 40px 不命中` 以前只取二级卡片自己的左边：二级贴在主卡**右边**时，
"左边 40px"正好落进主卡 → 全量跑失败、单跑通过（差别只在当时指针停在哪、菜单摆到哪一侧）。
改成取两张卡片的**并集**边界，判的还是同一件事：命中区不许比卡片大出 40 像素。

### 验证

全量自检 **8392 项通过、0 失败**，新增 7 条断言直接钉住老缺陷：

```text
[PASS] 熔断档位：9 分 59 秒内算同一段故障
[PASS] 熔断档位：满 10 分钟归零（下一次重新从 15 秒起算）
[PASS] 熔断档位：没有故障时间戳时保持原档（不凭空归零）
[PASS] 熔断档位：失败一次就是一档
[PASS] 熔断档位：自然到期后已经在熔断之外
[PASS] 熔断档位：自然到期不会自己清零（清零要靠成功补发）
[PASS] 熔断档位：到期之后的一次成功也把档位清零
```

倒数第二条是关键：它证明"自然到期"这条路**确实不会**清零（老代码的现场），
最后一条才是修好之后的期望值。

---

## v1.7.102 — 开机自启后"功能全哑"：锁屏那 64 秒的注入失败，把熔断顶到了 300 秒

### 本版内容

用户报的是「**开机自启之后功能失效**」——不是崩，是手势、平滑滚动、按住拖拽一起不响应，
手动重启一次就全好了。"重启就好"的毛病最容易被当成玄学，所以这一版先把证据摆齐，再逐条钉住。

`InputPlus.exe --export-log` 的明文日志 + `%TEMP%\inputplus-gesture.log` 的轨迹，时间线拼起来是这样：

```text
08:34:45  计划任务在"登录"时拉起（LogonType=InteractiveToken）—— 比解锁早 64 秒
08:34:55  [注入] SendInput 失败 错误 5（当时判成 UIPI，实际是"不在输入桌面"）
08:34:55  轨迹：边角 0→9 于 (0,0)      ← 指针读不到，回落成左上角 = 热角「上一个应用」
08:35:48  再 5 批失败 → 熔断 15s / 30s / 60s / … / 300s
08:35:49  用户解锁（SessionUnlock）—— 熔断没人清
08:40:48  熔断到点；08:40:49 平滑滚动才第一次接管滚轮（一秒不差）
```

三个缺陷叠在一起，任何一个单独存在都不会造成"五分钟全哑"：

1. **`GetCursorPos` 在锁屏 / 登录界面读不到，回落 (0,0)** —— 而 (0,0) 正好是左上热角。
   "还没解锁"这件事本身，就凭空触发了一次「上一个应用」。
2. **注入失败的打击按"批次"计** —— 一次动作里几批 `SendInput` 各记一次，15s→30s→60s 一路翻倍，
   几十毫秒就能顶到 300s 上限。
3. **熔断只在"注入成功"或"重装钩子"时清** —— 解锁不触发任何一条，于是用户回到桌面后
   要干等熔断到点，期间手势判定、平滑滚动全走"注入不可用"的降级分支。

### 一、新增"输入桌面"判据（`Core/Input/InputDesktop.cs`）

`OpenInputDesktop` 能开就说明"当前在输入桌面"（锁屏、登录界面、UAC 安全桌面上开不到）。
400ms 缓存，避免每次注入都开一次句柄；**判不出来按"可用"返回** —— 宁可功能照跑，
也不能因为一次 API 失败把整台机器的输入功能停掉。

### 二、熔断不再被锁屏的失败推着走（`InputSender.Block`）

- 不在输入桌面时的失败**不计打击**（每 10s 最多记一条说明，不刷屏）；
- 打击按"一次动作"算：1.5s 内同一个动作的多批失败只算一次（`_lastStrikeAtMs` 去抖）；
- 错误 5 现在分两种原因打印（不在输入桌面 / UIPI 拦截）——以前一律写成 UIPI，
  照着它去查"提升权限"是白查；
- `ClearInjectionBlocked()` 顺手清掉去抖时间戳，否则解除后的第一次真失败会被它吃掉。

### 三、解锁即清账（`InputSafety`）

新增 `SessionBecameActive` 事件：`SessionUnlock / SessionLogon / ConsoleConnect / RemoteConnect`
四条"回到可操作"的通知，统一做 `ResetAfterSessionChange` + `ClearInjectionBlocked`
+ `InputDesktop.Invalidate()`，再通知订阅方。锁屏、注销、断开仍只做前者。

### 四、热角不再"凭空触发"，也不再连响（`GestureService`）

- `TryCursorPos` 取代原来的 `CursorPos`：读不到就**跳过这一次采样**，不再回落 (0,0)；
- `OnHotWatch` 开头加锁屏守卫：不在输入桌面就把边角状态复位（`RearmEdgeTrack`），
  解锁后重新"上膛"，不会因为指针本来就停在角上而凭空执行；
- 同一个角 400ms 内只认一次（`CornerFireSuppressed`，纯函数便于自检）。
  现场证据：`08:40:37.886` 与 `.937` 角 1 连响两次（51ms）—— 切了**两个**应用；
- 订阅 `SessionBecameActive`：解锁后界面线程重新上膛。

### 五、开机那一分钟不再白跑（`AppHost.Sync` / `App`）

- `ScheduleStartupSync()` 改成每 4s 看一次输入桌面，最多等 5 分钟：锁屏期间不跑备份、
  WebDAV 上传、建议采集 —— 以前这些会和"解锁首屏"抢磁盘，日志里就是
  `382KB 备份 + 两次 WebDAV 上传`全挤在用户还没登录的时候；
- `SessionEnding`（WM_QUERYENDSESSION）里落盘设置、`CrashGuard.MarkCleanExit`、`Flush` 日志：
  关机不再被记成"上次没有正常退出"，也就不会每次开机都"保存崩溃现场"。

### 六、顺手更正的两处错话（`KeyboardHook`）

鼠标回调的注释写着"一次按下要解析作用目标（OpenProcess）、跑候选匹配，中键还要
`LVM_HITTEST`/UIA"——**逐行核对过，回调里一个都没有**（作用目标解析在 `ElevationState`，
动作执行在动作队列线程）。留着这句错话的代价是实打实的：现场出现 `34ms（msg=0x200）` 时
照着它去查"命中判定"会白查一整天。

现在慢回调日志会把责任分清：

```text
鼠标钩子回调耗时 34ms（msg=0x200）：其中 GC 停顿 31ms —— 不是回调里的活，不用改代码
鼠标钩子回调耗时 35ms（msg=0x200）：GC 没停；移动路径只有 O(1) 写环 + 一次 BeginInvoke，慢在这里是线程被抢占
```

做法是入口取一次 `GC.GetTotalPauseDuration()` 做差（一次 QCall，十几纳秒）：
gen2 回收会把**所有**托管线程挂起，`TIME_CRITICAL` 的钩子线程也躲不掉，几十毫秒从计时器里看
和"回调里干了重活"一模一样。

### 验证

- 全量自检 **0 失败**（本轮 8384 项），新增断言全部通过：
  `熔断：锁屏 / 登录界面期间的注入失败不计打击`、`熔断：解锁后第一次失败照常熔断（第一次是一档）`、
  `熔断：一次动作的多批事件只算一次打击`、`熔断：余波不续窗`、`熔断：解除后归零`、
  `热角去抖：同一角 51ms 内第二下被挡 / 401ms 放行 / 换角放行 / 首次放行`。

---

## v1.7.101 — 按住键没松，轨迹自己没了（真凶是 800ms 那个"键卡住"自愈）

### 本版内容

用户第四次报同一类现象，这次的说法最准确：「**按键尚未松开**，鼠标轨迹会提前自动消失。
预期是只要没松手就一直显示，满 8 秒才提示超时、变灰，变灰之后再消失。」

`%TEMP%\inputplus-gesture.log` 里一次就抓到了根因：从 `ClearTrail caller=Begin` 到
`ResetActive tracking=True` 的间隔**恒为 830~1040ms**，与笔画长短、画法无关，同一份日志里
15 次同款。

```text
20:50:49.602  ClearTrail caller=Begin
20:50:50.433  ResetActive tracking=True activeSince=49635734 lastMove=49636218 points=286
20:50:50.434  hide delay=0 tracking=False epoch=51 immediateHold=0
```

凶手是 v1.7.46 加的 `HealStuckButton`：每 800ms 查一次 `GetAsyncKeyState(vk)`，
查到"没按下"就 `ResetActive()` + 补发一次点击。它的前提是"系统能看见这颗键的按下"，
**而起手那一下的按下正是被我们吞掉的**（`OnButton` 末尾"按下必须吞掉"）——
系统队列里从来没有这次按下，`GetAsyncKeyState` 对这一整笔永远返回 0。
于是它等于"每一笔手势画到第 800ms 就被收掉"。

同一个缺陷还有两处连带伤害：

- `_swallowUpVk` 那一支同样被清 → 「立即执行后等松手」的保护被拆
  （日志里 `ResetActive tracking=False ... immediateHold=2` 那一行）；
- 每次误判都 `QueueReplayTap` 注入一次点击 —— 按住不放反而凭空点一下。

---

### 一、轨迹在按键未松开时提前消失

**修法**：整段删掉 `HealStuckButton` 与它的 `_stuckSince`（连注释里的教训一起留下，
写明判据为什么不成立）。"抬起丢了"只由三条既有机制兜底，口径统一：

| 场景 | 兜底 |
|---|---|
| 停手满 8 秒 | `StrokeExpired` → `ExpireStrokeOnHold`（本次新增的时序） |
| 同一颗键再次按下（鼠标键没有自动重复） | `OnButton` 里直接复位重来 |
| 钩子真被系统摘掉 | `WatchInputHealth` ① 的 `MouseEventCount` 体检重装 |

顺带把「这颗键还按着吗」的判据从 `GetAsyncKeyState` / `IsPhysicallyDown` 上摘下来 ——
两者查的是同一个源，对被吞掉按下的键一律报"没按下"，这正是误判的来源。

### 二、8 秒到点必须"先变灰 + 提示，再消失"

以前 8 秒走的是裸 `ResetActive()` → `HideOverlay(0)`：轨迹**同一帧**硬清，
屏幕上既没有"超时"两个字，也没有变灰那一帧。

新增 `ExpireStrokeOnHold`（`OnPoll` 与覆盖层看门狗共用）与 `ExpireImmediateHold`
（「立即执行」那一支），两者都走同一套：`ResetActive(hideOverlay: false)` 只收状态不擦屏
→ 轨迹换成「未识别」那支灰笔 + 名称框写「手势超时」→ 停 `HoldTimeoutLingerMs`
（600ms，明显长于未识别的 250ms）→ 自己收。

`ResetActive` 因此多了一个 `bool hideOverlay = true` 参数，其余全部调用点行为不变。

### 三、顺手钉住的回归点

- `ImmediateHoldExpired(now, holdAt)` 抽出成纯函数，并规定 `holdAt == 0`（两个字段被单独
  清掉后的半拍）必须判"没超时" —— 否则看门狗会在 100ms 内收掉刚执行完的那一屏。
- `too-many-segments` / `start-timeout` / `drag-timeout` 三条"会收掉轨迹"的中止路径
  全部写进 `%TEMP%\inputplus-gesture.log`，下次再报"线自己没了"能一眼分开是哪条。

**验证**：

- `TestGestureHold` 从 7 条扩到 21 条：8 秒边界、`hideOverlay` 参数存在且默认 true、
  超时停留 400~1000ms 且长于未识别、`ExpireStrokeOnHold` / `ShowHoldTimeout` /
  `ExpireImmediateHold` 三个入口存在、`HealStuckButton` 与 `_stuckSince` **不许回来**，
  以及真建一个覆盖层验「手势超时」四个字 + 轨迹确实是灰的（R=G=B）。
- 全量 `--selftest`：**8375 通过 / 0 失败**（v1.7.100 是 8361，+14）。

---

## v1.7.100 — 还是那三个缺陷：v1.7.99 只修掉了各一半

### 本版内容

v1.7.99 动了三条判据，用户复测**现象一模一样**。复核后发现：三条都只修了"两个原因里的一个"，
而且 v1.7.99 自己还给第一条**引入了一个新漏洞**。这一版把剩下的一半补完，并把判据从
"按键事件 / 配置字段 / 累计状态"换成**不依赖它们的来源**。

| 用户看到 | v1.7.99 修掉的 | 这一版补的 |
|---|---|---|
| 液态磨砂不跟深浅主题 | 判据写死 `return true` → 改成看面板主色 | 面板主色在液态下仍可能来自**老配置里的固定深色**字段 |
| 色块是红的、轨迹永远是灰的 | 取色不再继承出厂的 19% alpha | 起手铺的还是**「未识别」色**，配置色只在结算那一拍闪一下 |
| 全角 `；` 配输入法打 `ipdv` 不展开 | 折叠后比"是不是纯 ASCII" | 展开仍靠 `PreviewKeyDown` 抓空格，**TSF 输入法抓不到** |

---

### 一、液态磨砂不跟随系统深浅主题（剩下的那一半）

**v1.7.99 之后仍然能复现的路径**：`LightForeground` 已经改成 `IsLightColor(_panelColor)`，
但 `_panelColor` 在 `Qbar.PanelColor != "auto"` 时来自**配置里的固定值**。设置页早已没有这个
入口（只有"恢复默认"会写回 `auto`），可老配置里凡是存过一个深色（例如 `#1C1F27`）的，
切到浅色主题后 `IsLightColor` 依旧判成"深色外观" —— 液态玻璃恒为深色雾。
也就是说：判据换了，**输入错了**。

**修法**：`ResolvePanelColor()` 抽出纯函数 `PanelColorForTheme(liquid, configured, themeSurface, fallback)`：
液态一支**无条件**取主题的 `Brush.SurfaceAlt`（浅色 `#F5F8FC` / 深色 `#20252F`）；
非液态继续尊重老配置（有些用户的浅色/深色面板就是靠它固定的）。
配置被改坏（不是颜色）时退回主题色，而不是某个写死的深色 —— 后者在浅色主题下会把面板整个翻过来。

**验证**：`TestQbarLiquidPanelColorSource`（新增）逐格钉住四个组合 + 坏值退回；
`TestQbarLiquidThemeFollow` 继续钉染色/亮度/不透明度下限/对比度。两者都在 `--selftest --only=Qbar` 里。

---

### 二、手势轨迹始终灰色（剩下的那一半）

**病因有两处，v1.7.99 一处都没碰**：

1. `GestureOverlayWindow.Begin()` 起手铺的是 `NormalColor()` —— 读 `PathColorNormal`，
   出厂 `#00000030` = 19% 的黑。所以从按下键到松手，**整笔轨迹都是灰的**；
   用户配的「轨迹色」（`PathColorRecognized`）只在 `SettleOverlay` 里由 `MarkRecognized()`
   生效一次，而那一拍紧接着就淡出，屏上几乎看不到。
2. 分键颜色（`ButtonTrailColors`）挂错了层：它被套在「未识别」色上，于是**配了红色的分键色，
   那条红只会出现在"没认出来"的那一帧**。正常路径永远看不到用户配的颜色。

**修法**：新增 `MainColor()` = `TrailColorFrom(PathColorRecognized, …)`（分键优先），
`Begin()` 改铺它；`NormalColor()` 只留给"认不出来"收尾，并且**不再被分键色遮蔽**
（否则"变灰"的语义会被分键色破坏）。`MarkRecognized()` 保留但已幂等 —— 起手就已是主色。
设置页文案同步改：`已识别` → `轨迹色`，说明改为"按住键起手就用轨迹色，认出后不变；
只有认不出来时才换成未识别的灰"；分键色块的回退预览也跟着从「未识别」改成「轨迹色」。

**验证**：`TestGestures` 里原先那三条"起手必须是灰的"断言**方向已反**，改写为七条：
起手 RGB = 配置色、不是 19% 灰、alpha = 配置 × 轨迹透明度、改成正红后起手即红、
分键色在起手生效、未配键回落到全局、以及未识别收尾即使配了分键色也照样换回灰。
存盘往返那一段的夹具从 `PathColorNormal` 改成 `PathColorRecognized` ——
以前的写法等于把"起手读未识别色"这个 bug 当成正确行为钉死（自证错误）。

---

### 三、全角触发符 + 输入法不展开别名（真正的原因）

**这一次找到的是"信号本身拿不到"，不是"判据算错了"**：

展开入口只有两个 —— `TextChanged`（尾部带空格）和 `PreviewKeyDown`（刚按了空格）。
两个入口都靠 `_snippetSeparatorAtMs` 这个时间戳表达"用户按过分隔符"，而它只在
`PreviewKeyDown` 里认出 `Key.Space` 或 `ImeProcessed + ImeProcessedKey == Space` 时才记上。

中文输入法下打 `；ipdv` 的真实时序是：`；` 落屏 → `ipdv` 进组字串（控件里**没有**这几个字母）
→ 按空格，**空格被输入法拿去提交组字，一个字符都不落进控件**。
而 TSF 输入法在组字状态下派发的 `KeyEventArgs` 里，`Key` 常是 `Key.ImeProcessed`、
`ImeProcessedKey` 又拿不到真实键值 —— 两个条件都不成立，时间戳压根没记上。
于是：`TextChanged` 拿到的文本没有尾部空格、`separatorPending` 又是 false，两条入口同时哑掉。
半角 `;ipdv` 在英文模式下能用，正是因为那里没有组字、空格是真键。

**修法**：换一个不依赖按键事件的信号 —— **组字结束 = 一次提交**。

· 新增 `_snippetImeCommitAtMs`：`OnCompositionEnd` 里记时刻；`OnInputChanged` 的判定改成
  `SnippetSeparatorFresh || SnippetImeCommitFresh`（600ms 窗）。中文输入法里提交组字的主动作
  就是空格（数字选词/回车提交的是汉字，尾巴上不会是 ASCII 触发词，匹配器自然不会命中）。
· `OnCompositionEnd` 不再被 `_pendingQueryAfterComposition` 挡住，**无条件**按"有分隔符"判一次。
  那个 bool 只由 `OnCompositionUpdate` 置真，而有的输入法只发 Start / End —— 不发 Update 时
  整段展开逻辑就被跳过，这也是"换个输入法就时好时坏"的来源。
· `Open()` 补清 `_imeComposing` / `_pendingQueryAfterComposition` / `_snippetImeCommitAtMs`。
  上一局若在**组字中途**被关掉，`CompositionEnd` 永远不来，`_imeComposing` 会一直是 true，
  之后每一次 `TextChanged` 都被 `if (_imeComposing) return;` 吃掉 —— 表现是"面板里别名彻底失效"，
  只能重启程序。这一条与触发符无关，但它同样会让用户看到"不展开"。
· 时间窗判据抽成纯函数 `TimestampFresh(at, now, window)`，两个入口共用一套边界语义。

**验证**：`TestQbarSnippetImeSeparator`（新增）钉住时间窗的四个边界（无记录 / 时钟回拨 /
恰好等于窗口 / 超窗 1ms）、`SnippetImeCommitWindowMs == 600` 与"必须比未组字的 800ms 更窄"、
全角触发词 + 全角输入 / 全角触发词 + 半角输入 / 半角触发词 + 全角输入三种混用，
以及反方向护栏：**没有"分隔符待定"时绝不展开**（否则字母一落屏就整段被替换，用户没法接着打）。

---

### 顺带清掉的两处"第二套色源"

· `GestureOptions.TrailColor`（出厂 `#3B82F6`）**从来不上屏**，只剩给分键取色框当初始色。
  注释里写明它不许再被接回渲染，否则会变成第三套颜色的来源。
· `PathColorDrawing`（T2 的"正在画"色）两轮之前就停用了，注释同步到当前语义。

---

### 键位与行为变化（只有一条）

· 设置页「手势设置 → 轨迹颜色」的第二个色块，名字从 **已识别** 改成 **轨迹色**，
  含义从"认出来之后才用"改成"起手就用"。存量配置无需迁移 —— 字段没变，只是生效时机变了。

---

### 验证

· `--selftest` 全量：**8361 项通过 / 0 失败**（v1.7.99 是 8330 项；本版新增 31 条断言）。
· `--selftest --only=Qbar`：622 项全通过。`--selftest --only=TestGestures`：311 项全通过。
· 手工复验（真机）：深色系统下唤出 Qbar 的液态面板为深色雾、浅色系统下为浅色雾；
  设置里把「轨迹色」改成正红，按住右键起手即红、认不出来时收尾转灰；
  中文输入法下打 `；ipdv` + 空格能展开。

---

## 与上游 Capslock+ 的差异

功能语义沿用上游（Junkai Chen 的 AutoHotkey 版本），实现与界面为重新编写。

| 方面 | 上游 | 本版本 |
| --- | --- | --- |
| 配置方式 | 手改 UTF-16 的 ini | 图形界面 + JSON，改完即时生效 |
| 计算能力 | 依赖 IE 引擎跑 JS | 自带表达式解析器，无 IE 也能算 |
| 钩子稳定性 | 长时间运行可能被系统摘钩 | 巡检 + 自动重装 |
| 按键延迟 | 钩子里直接跑功能 | 钩子只判断，功能入队执行 |
| 剪贴板监听 | 定时器轮询 | `WM_CLIPBOARDUPDATE` 消息驱动 |
| 翻译 | 仅有道（需付费 Key） | 内置免密钥引擎兜底，也可填有道 Key |
| 搜索关键字 | 纯文本缩写 | 带图标的标签 |
| 更新 | 手动下载 | 内置自动更新 |








