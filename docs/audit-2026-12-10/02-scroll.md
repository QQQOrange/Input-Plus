# 02 平滑滚动 vs SmoothScroll（v1.7.128 / HEAD `90103b9`）

审计对象：`src/InputPlus/Core/Scroll/`（ScrollMath 136 行、ScrollPulse 174 行、SmoothScrollService 1078 行、ScrollProbeCli 167 行）
调用侧：`KeyboardHook.cs`（事件入口）、`AppHost.cs:170-195, 363-412`（接线）、`HotkeyEngine.Bindings.cs:1337`（绑定让位）
自检：`SelfTest.Scroll.cs`（665 行）
上游：`D:\Local AI\_归档\SmoothScroll\source\SmoothScrollEngine\decompiled\SmoothScroll.pseudo.c`（下称 `pseudo.c`）

---

## 一、结论

**① 与上游最关键的三条差异**

1. **投递路径相同，节拍来源不同。** 两边都用 `SendInput` + `MOUSEEVENTF_WHEEL`（`InputSender.cs:1686-1703` / `pseudo.c:74142`），**没有 SendMessageTimeout / PostMessage**，所以"不响应窗口 / `SMTO_ABORTIFHUNG` / 超时值"这一整类风险在本功能里不存在（上游也没有）。真正的差别在节拍：上游是 `D3DKMTWaitForVerticalBlankEvent` → `Sleep(2)`，拿不到 vblank 退 `Sleep(15)`（`pseudo.c:74257-74289`）；本项目是线程池 `Timer` + 按 `VREFRESH` 推算的 6/7/8/16ms（`SmoothScrollService.cs:774-800`），**与合成器无相位关系**，高刷屏上靠"帧更密"掩盖台阶，而不是对齐。
2. **多段模型一致，边界不同。** 两边都是"每格单开一段、每帧求和"；上游是固定数组、写入无上限检查（`pseudo.c:73958-73966`），本项目 64 段封顶并做同向合并（`ScrollPulse.cs:49-76`）。这是有意的改进，不是差异风险。
3. **放行条件本项目更窄也更宽。** 上游对右键按住 / Alt / Ctrl / Shift 一律放行，且 **Ctrl 会顺带掐掉正在跑的动画**（`pseudo.c:73602-73615`，`73610` 就是 `timeEndPeriod` + `SuspendThread`）；本项目只放行 Ctrl/Alt 且**仅纵向**（`SmoothScrollService.cs:352`），不看拖拽。反过来，本项目的 **delta 口径闸（触摸板闸）也只对纵向生效**（`:358-369`），横向完全没有——上游的 `|delta|<0x32` 与 120/100 倍数判定对横纵一视同仁（`pseudo.c:73632-73661`）。

**② 现存最严重的问题**

平滑滚动的一次注入失败会把**全进程的注入熔断**拉满：`SendInput` 返回 0 → `InputSender.Block()`（`InputSender.cs:382-385`，档位 15s→30s→…→300s，`:304`）。滚过一个管理员权限窗口后，手势与改键会一起静默停 15 秒起，而界面上"平滑滚动 = 已开启"、"手势 = 已开启"。这是跨功能、静默、可复现的 P1，也是本模块唯一会波及别人的缺陷。

**③ 最该先做的三件事**

1. 让滚轮的注入失败不进全局熔断（或至少"错误 5 + 前台提权"这一种不进）——见 §五 BUG-2；
2. 修横向滚轮把用户的"滚轮左拨/右拨"改键吞掉（判据 + 顺序问题）——BUG-1；
3. 把 `Pass()` 的插值字符串移出钩子热路径（触摸板每报点一次分配）——BUG-3。

---

## 二、十个必查对照点

| # | 项目 | Input-Plus 现状 | 上游做法 | 差异与影响 | 级别 |
|---|---|---|---|---|---|
| 1 | 事件入口 | 鼠标钩子独占一条 `TIME_CRITICAL` 线程 + 自己的泵（`KeyboardHook.cs:809-862`）；回调里只做 `GetCursorPos`+`WindowFromPoint`+`GetClassName`+字典查表，`OpenProcess`/`QueryFullProcessImageName` 已移到线程池（`SmoothScrollService.cs:520-553`、`562-592`）；回调耗时 30ms 起记日志（`KeyboardHook.cs:1153-1178`） | 同样在回调里 `GetCursorPos + WindowFromPoint`（`pseudo.c:73666`），**HWND 一变就在回调里 `OpenProcess(0x410)+QueryFullProcessImageNameW`**（`pseudo.c:73668-73670` → `84777-84870`） | S1 已落地且方向正确。回调里剩下的全是微秒级调用，离 300ms 摘钩线三个数量级。**唯一例外是诊断开关 `CLP_SCROLL_TRACE=1`**：`Trace` 在钩子线程同步 `File.AppendAllText`（`:932-943`） | ✔ 已修 |
| 2 | 曲线 | 与上游 `FUN_14005d210` 逐字同源的两段式指数 + `1/pulse(1)` 归一化（`ScrollMath.cs:41-61`），自检对 201 点做逐点比对（`SelfTest.Scroll.cs:76`） | `pseudo.c:74338-74360`：`x*=scale`，`x<1 ? x-(1-e^-x) : e^-1+(1-e^-1)(1-e^-x)`，乘归一化常数 | 曲线本身无差异。区别于**取整模型**：上游给每段"已发量"初值 ±0.99（`pseudo.c:73943`），第一帧必吐 2px，正方向每格多滚 1px；本项目改成"第一帧算出 0 才补 1px + 末帧 `Round` 补齐 + 段内不许反向"（`ScrollMath.cs:83-101`）。方向对称性本项目更好 | ✔ 优于上游 |
| 3 | 节拍 | 常驻单 `Timer`（`:757-763`），`_timerArmed` 守卫（`:742`），`_nextFrameTick += interval` 自校正、落后一帧就重对齐（`:830-834`），动画期间 `timeBeginPeriod(1)` 并在停表时归还（`ScrollPulse.cs:146-167`） | 一条独立动画线程，`REALTIME_PRIORITY_CLASS` + `TIME_CRITICAL`（`pseudo.c:74187-74188`），vblank 对齐 + `Sleep(2)`；拿不到 vblank 时 `Sleep(15)`（`:74289`） | S3 只解决了"帧率跟随刷新率"，**没有解决"与 vblank 同相位"**。144Hz 上 7ms 与真实 6.94ms 每帧漂 0.06ms，一段 360ms 抖 3ms（亚帧，可忽略）；真正的问题是 `GetDC(NULL)` 只拿主屏刷新率（`:786`），副屏 60Hz 时按主屏 144Hz 发帧 | P3 |
| 4 | 多段并行 | 不打断、不重置、不叠加残余：新格 `Add` 一段，旧段时间线不动（`ScrollPulse.cs:52-76`、`SmoothScrollService.cs:711-727`）；自检钉住"旧段已发量原封不动"（`SelfTest.Scroll.cs:220-229`） | 同一模型（`pseudo.c:73958-73966` 按 `0x20` 步长写槽 + `74039` 起逐段求和） | **无差异**。上游数组无上限，本项目 64 段封顶、满了把最老段的同向余量并进新段（`ScrollPulse.cs:60-66`）——更稳 | ✔ 优于上游 |
| 5 | 横向 | `WM_MOUSEHWHEEL` 走同一条 `ScrollWheelEvent(delta, injected, true)`（`KeyboardHook.cs:1260-1291`）；换轴时先把另一轴余量一次补发（`SmoothScrollService.cs:718`）；`Shift+滚轮` 转横并取反（`:373-377`） | 同一段代码用 `uVar15=0x1000` 切 `MOUSEEVENTF_HWHEEL`、`sVar16=-sVar16`（`pseudo.c:73920-73924`），但**横纵共用同一个脉冲数组和同一个 flags 字段**，混轴时会给旧段套新 flags | 本项目换轴 flush 是明确修好的（上游这里会串轴）。**但横滚路径少了三道闸**：Ctrl/Alt（`:352`）、触摸板 delta 口径（`:358-369`）、`WheelBindingHeld`（`:311`）全部只判纵向 | P2 |
| 6 | 必须放行 | Ctrl/Alt ✔（`:352`）；Shift ✔（转横，`:373`）；System32 ✔（`:335`）；经典控件 ✔（`:339`）；触摸板细碎 delta ✔（仅纵向）；**拖拽中 ✘**；**全屏游戏 ✘**；**远程桌面**：靠 `LooksLikeNotchDelta` 接受 100 的倍数（`:680`）；`WS_EX_TRANSPARENT`：`WindowFromPoint` 天然跳过，规则取到的是下层真实窗口 | 右键 / Alt / Ctrl / Shift 全放行（`pseudo.c:73602-73619`）；无全屏 / 拖拽判定；无经典控件名单（靠 System32 间接覆盖） | 差两条：**按钮按住时仍接管**（上游按右键就放行），**全屏程序不区分**。后者项目里已有现成纯函数 `GestureService.IsTrueFullscreen`（`GestureService.cs:988-996`）与开关 `DisableInFullscreen`，平滑滚动没接 | P2 |
| 7 | 程序例外 | 进程名/全路径（`GestureTriggerMap.SameApp`）+ 前缀同族 + WPS `office6` 同目录（`SmoothScrollService.cs:1014-1060`）；规则快照只在设置变更时重建（`:683-693`）；**但**空快照时会在回调里懒重建一次（`:699`，`ToArray()`） | 只按全路径精确匹配（`pseudo.c:73670` → `FUN_140069e90`）；explorer 单独放行并 ×3 距离 + 改 `SPI_SETWHEELSCROLLLINES`（`pseudo.c:73880-73903`） | 本项目匹配能力更强（WPS 套件是真需求）。风险在**前缀匹配过宽**：`SameFamily` 是"一方是另一方前缀且 ≥3 字母"（`ForegroundFileProbe.cs:501-510`），`code.exe` 的规则会命中 `codeblocks.exe` | P2 |
| 8 | 目标送达 | `SendInput`，串行化在 `SendGate`（`SmoothScrollService.cs:863-883`） | `SendInput(1, &input, 0x28)`，一次一帧、`mouseData` = 本帧累计（`pseudo.c:74142`） | **无差异**。`fuFlags/SMTO_ABORTIFHUNG/超时` 全部不适用（全仓无 `SendMessageTimeout` 投递滚轮）。代价与上游一致：规则按**指针下**窗口判（`WindowFromPoint`），事件实际进**前台**窗口，靠 Win10 的"悬停滚动非活动窗口"把两者对齐 | ✔ 一致 |
| 9 | 回声判死 | 钩子自己数"带 `CLP!` 标记的滚轮"（`KeyboardHook.cs:1228-1230`、`:443`），服务侧 150ms 内没涨就判死、按**格数**冷却 3 格（`SmoothScrollService.cs:447-498`、`:139-142`） | 只有"`dwExtraInfo==99` → 直接 return"（`pseudo.c:73599`），**没有任何跨事件状态** | 上游没有回声概念，本项目的补充是必要的（宿主/过滤驱动会静默吃事件）。设计上已从"static + 30s~5min"退回"实例 + 3 格"，方向对。瑕疵：计数是进程全局的，宏/手势注入的滚轮会替死链路"作证"（假活） | P3 |
| 10 | 状态复位 | 暂停 → 清队列且**不补发**（`:215-219`）；关开关 / 换轴 / 退出 → 补发余量（`:257`、`:718`、`:849-861`、`:1066`）；**切前台 / 锁屏 / 会话切换 → 什么都不做** | 同样什么都不做（Ctrl 按下时才顺带停动画） | 与上游一致。残余风险低：动画最长 2s，且跨桌面注入必然失败 → 走 `_passNotches` 冷却。可作为改进项，不是缺陷 | P3 |

---

## 三、历史项复核（逐条到代码）

| ID | 历史结论 | 现状 | 证据 |
|---|---|---|---|
| S1 | `ResolveTarget` 在回调里 `OpenProcess` | **已修**。类名就地取（不跨进程），路径交 `UnsafeQueueUserWorkItem`，按 HWND 缓存；解析未完成的那一格按"无例外"平滑 | `SmoothScrollService.cs:520-553`、`562-592` |
| S2 | 每段动画 `new Timer` + `Dispose` | **已修**。常驻一个 `Timer`，只 `Change`；`_timerArmed` 守卫 2026-12-04 从"对象建过没"改成"表排上没"（否则只有第一段会滚） | `:730-764`、`:957-962`；回归用例 `SelfTest.Scroll.cs:465-520` |
| S3 | 帧间隔固定 16ms | **部分修**。改成按 `VREFRESH` 推算并 clamp 6~16ms；**仍未 vblank 对齐**，且只探主屏 | `:74-75`、`:774-800` |
| S4 | 注释写"8ms"与实现不符 | **已修**。注释与实际一致（16 为上限、取 `_frameInterval`） | `:59-75`、`:826-834` |
| 历史"更好"① 多段并行求和 | 保持 | 仍是"每帧对各段求和"，未退回"单条动画改目标" | `ScrollPulse.cs:82-113`、`SelfTest.Scroll.cs:198-216` |
| 历史"更好"② `ceil` + 末帧补齐 | 保持 | 另加了"起手补 1px 但不回跳"，比历史结论更进一步 | `ScrollMath.cs:83-101`、`SelfTest.Scroll.cs:123-147` |
| 历史"更好"③ 回声判死 | 保持 | 已从 static 改实例、从秒改格 | `:113-142`、`:447-498` |
| 历史"更好"④ 规则快照 / 同族匹配 | 保持 | 但有 N7（懒重建）与 N6（前缀过宽）两个瑕疵 | `:683-708`、`:1014-1060` |
| 2026-12-04「平滑滚动整场失效」 | 已修 | `_timerArmed` 取代 `_timer != null`，两段式回归用例钉住 | `:42-57`、`SelfTest.Scroll.cs:465-520` |
| 历史 27 项中 BUG-1/2/3 | 无关 | 磨砂 / 手势采样 / 手势 DP，都不在本模块 | `docs/OPTIMIZATION-REVIEW-2026-12-03.md:17-92` |

---

## 四、本轮新发现

| ID | 级别 | 问题 | 证据 | 影响 |
|---|---|---|---|---|
| N1 | **P1** | 横向平滑把用户的"滚轮左拨/右拨"改键吞掉 | `KeyboardHook.cs:1280-1282`：`ScrollWheelEvent` 在 `MouseButtonEvent`（`:1284-1289`）**之前**返回 true。改键能力本身是全的：`OnMouseButton` → `OnKeyEvent`（`HotkeyEngine.Device.cs:110/118`），`wheelLeft/wheelRight` 已是可绑定鼠标键（`KeysView.Mouse.cs:22-31`），错的只是顺序；`WheelBindingHeld` 只认 `caps_lalt_wheelUp/Down`（`HotkeyEngine.Bindings.cs:1323/1344`）、且 `!_laltDown` 就直接 false，覆盖不到基础层 | 横向平滑默认开（`ScrollOptions.cs:39`），只要用户配过"滚轮左/右"绑定，那个绑定从此静默失效，且没有任何日志。**另一面**：`WheelBindingHeld` 无轴 → 按下触发键、Alt 子层里绑了纵向滚轮时，横向下拨（`delta > 0`）与"上滚"同域，也会被判"绑定占着"而放行，横向平滑在该方向静默失灵（`_rejectedBinding` 涨、界面仍显示"已接管 N 次"）；`:311` 在 `:352`/`:358-369` 两道 `if (!horizontal)` 闸之前，横向确实走到这一行 |
| N2 | **P1** | 滚轮注入失败污染全局注入熔断 | `SmoothScrollService.cs:872-881` 只设 `_passNotches`；`InputSender.cs:382-385` 在 `sent==0` 时无条件 `Block()`，档位 15s→300s（`:304`）。滚轮是每 6~16ms 一次的**高频**注入源，比手势更容易连续踩中 | 滚过一个管理员窗口 → 手势/改键连带停 15s 起；用户看到的是"手势忽然没了"，而两边的开关都还是"开" |
| N3 | P2 | 钩子回调里每个被拒格都分配字符串 | `Pass(string)`（`:265-269`）在**调用点**先拼好字符串：`:335`（`+ app`）、`:339`（`+ _targetClass`）、`:347`（三段拼接）、`:368`（`$"delta={delta}…"`） | 触摸板（`IgnoreTouchpad` 默认开）每报点一次 → 一次 `string.Format`，60~125 次/秒；System32 窗口 / 经典控件下每个 notch 一次。与"回调里零分配"的设计目标冲突 |
| N4 | P2 | 横向滚轮没有触摸板闸，也没有 Ctrl/Alt 闸 | `:352` 与 `:358-369` 都包在 `if (!horizontal)` 里 | 精密触控板左右滑被整体接管后按 6~16ms 拆帧重投，部分程序会顿/丢；Ctrl+横滚（CAD、表格横向缩放）被吞后重投 |
| N5 | P2 | `_pixelCarry` 在"放行"分支已经被吃掉 | `:400` 先调 `TakeWholePixels`（内部改写 `carry`），`:411-418` 才发现队列空、`return Pass(...)` 放行 | 该格既走了原生滚动，又把这 0~0.5px 残渣留进账本，下一段动画多滚这一点。仅 `IgnoreTouchpad=false` + 极小 delta 可触发，量级 <1px/格但会累积 |
| N6 | P2 | 同族匹配前缀过宽，程序例外会误伤 | `SameAppOrFamily` → `ForegroundFileProbe.SameFamily`（`ForegroundFileProbe.cs:501-510`）：一方是另一方前缀（≥3 字母）即算同族 | `code.exe` 的例外同时禁掉 `codeblocks.exe`；`wps.exe` 会命中 `wpsupdate.exe`。用户报"我明明没禁这个程序" |
| N7 | P2 | 规则快照的懒重建仍在回调里 `ToArray()` | `:699` `if (_ruleSnapshot.Length == 0 && rules is { Count: > 0 }) ApplySettingsCore();` | `ApplySettings()` 只在 `SettingsChanged` 里调（`AppHost.cs:184-195`），启动后没人调 → 全场第一次滚轮（且 `app` 非空）会在钩子线程上重建快照 + 清空路径缓存。"回调里没有 ToArray"这条只对稳态成立 |
| N8 | P2 | 首个动画帧比上游晚一个帧间隔 | `:745` `_nextFrameTick = now + _frameInterval`，`Enqueue` 不发首帧；上游在动画一启动就先跑一帧（`pseudo.c:74248`，在等 vblank 之前） | 每次换向/起手多 6~16ms 延迟。单看不明显，但连滚时"第一格总是慢半拍"是这类实现的典型体感 |
| N9 | P2 | 全屏程序不区分 | 无任何前台全屏判定（`OnWheel` 全流程） | 独占全屏 / 无边框全屏游戏里，滚轮被吞后按小 delta 重投，游戏按整 notch 读 → "游戏里滚轮失灵"。项目已有 `GestureService.IsTrueFullscreen`（`GestureService.cs:988-996`）可复用 |
| N10 | P3 | `Installed` 语义是"对象非空"，不是"钩子装着" | `:195` `_hook != null`；`ScrollView.xaml.cs:298` 用它决定是否显示"鼠标钩子没装上" | 钩子装失败时设置页仍显示"已接管 0 次滚轮"，与 `RetryScrollAttach` 的判据（`AppHost.cs:378`）不一致 |
| N11 | P3 | 诊断开关本身会把钩子拖过摘钩线 | `:932-943` 在钩子线程同步 `File.AppendAllText`，前 200 行 | 只影响开 `CLP_SCROLL_TRACE=1` 的现场；但恰恰是"排查卡顿"时会开的开关 |
| N12 | P3 | 切窗口后第一格按"无程序例外"处理 | `:320-329`（注释已声明这是 S1 的代价） | 在被禁用的程序里，每次切窗口后的第一格仍会被平滑接管一次。上游无此问题（同步解析），但有 OpenProcess 风险——取舍合理，建议写进用户可见的 FAQ 而不是改代码 |
| N13 | P3 | 大 delta（240/360）换算与上游不同 | `PixelsFor` 按 `delta/120` 折算（`ScrollMath.cs:104-108`）；上游每个事件只算一格（`pseudo.c:73929-73932` 只取符号位，不用幅值） | 合并两格的高分滚轮在本项目滚 2 格、在上游滚 1 格。**本项目更正确**，仅记录差异，不要"对齐" |
| N14 | P3 | System32 闸不含 SysWOW64 | `:632-636` 只匹配 `\Windows\System32\` | 32 位经典程序（`C:\Windows\SysWOW64\notepad.exe` 等）不在闸内。上游同样只认 System32，属历史遗留 |
| N15 | **P2** | **装好判据只有"句柄非空"，证明不了回调真的在被调用** | 唯一的订阅闸是 `MouseHookInstalled => _mouseHook != IntPtr.Zero`（`KeyboardHook.cs:232`）；`RetryScrollAttach` 据此 `Scroll.Attach(hook)`（`AppHost.cs:378`），`Installed` 只是 `_hook != null`（`SmoothScrollService.cs:195`），`ScrollView` 据此显示"已接上"（`ScrollView.xaml.cs:298`）。全链路**没有任何一处**校验"滚轮事件真的进来过" | `SetWindowsHookEx` 返回非零但回调永不触发时（EDR / 输入过滤驱动的典型表现），三处判据同时为真：设置页打勾、`Installed=true`、日志一行 WARN 都没有（`AppHost.cs:369-376` 的注释只在"没装上"那条路径留痕）。上游没有更强的判据，所以**不是相对上游的回归**，但本项目已有现成的观测器没用上：`PhysicalWheelEventCount`（`KeyboardHook.cs:440`，物理滚轮计数）与 `WheelEventCount`（`:435`）都是免费的第一手证据。**引证注意**：`AppHost.cs:370` 注释称"全仓只有一处 `ScrollWheelEvent?.Invoke`"，这**已经过期**——实际两处，`KeyboardHook.cs:1249`（纵向）与 `:1280`（横向）；语义结论不变（都在进程内鼠标泵里，宿主不转发滚轮），但别再引这句当"唯一投递点"的证据 |
| N16 | P3 | 纵向与横向的**注入事件语义不对称**，按纵向行为推导横向会错 | 纵向：`KeyboardHook.cs:1230` `if (!injectedByUs) { … }` 把本进程注入的滚轮挡在 `OnWheel` 之外，只计数；横向：`:1280` 起**没有**这层 if，`injected` 原样传进 `OnWheel(delta, injected, true)`，靠服务内部 `if (injected) … Pass`（`SmoothScrollService.cs:303-305`）兜 | "注入事件不会到达 `OnWheel`"这个前提**只在纵向成立**。写横向用例/改横向逻辑时若按纵向推导，会漏掉"注入事件确实进来了"这一支；同时这也是 `InjectedEcho` 只能靠纵向计数作证的边界 |

---

## 五、可直接修的 bug 清单

**行号锚点**：本节行号取自 HEAD `90103b9`。本轮修复落地后最终树已移位，读最终树时按这张换算表：`WheelBindingHeld` 判断 `:311` → **`:352`**、Ctrl/Alt 闸 `:352` → **`:393`**、delta 口径闸 `:358-369` → **`:399`**、`InputSender` 的 `sent == 0` `:382-385` → **`:430`**、`SmoothScrollService.Send` `:872-881` → **`:913-923`**；§六 的 `SelfTest.Scroll.cs:406` 本身就是最终树行号（HEAD 无此用例）。

本节只列"改几行、风险可判"的项（BUG-1~8，合计 ≈70 行改动）。**以下 N 项刻意不计入本轮可修项**，请汇总时不要并入工作量：

| N | 为什么不进清单 |
|---|---|
| N9 全屏不区分 | 行为策略而非缺陷（是否该在游戏里吞滚轮需产品决策）；接入 `IsTrueFullscreen` 只是一行，但"该不该做"要先定 |
| N11 诊断开关同步写文件 | 只影响开了 `CLP_SCROLL_TRACE=1` 的现场，改它属于打磨诊断工具，不是修产品缺陷 |
| N12 切窗口后第一格无例外 | 是 S1 的**已知取舍**（拿 1 格延迟换回调里不跨进程），建议写进 FAQ，不要改代码 |
| N13 大 delta 换算与上游不同 | 本项目更正确，只记录差异，**禁止对齐** |
| N14 System32 闸不含 SysWOW64 | 上游同样只认 System32，属历史遗留；补 SysWOW64 可能有副作用（部分 32 位程序反而需要平滑），需真机验证 |
| N10 `Installed` 语义 | 与 N12 同源，改它要动 `ScrollView` 文案，属 UI 一致性打磨 |

**BUG-1（P1）横向滚轮被改键吞掉 + 两轴判据串线（两处改动，都不动签名）**
- 位置 ①（顺序）：`KeyboardHook.cs:1283-1289` —— `int wheelVk` 在 `:1283`，`if (MouseButtonEvent…)` 块 `:1284-1289`；对照 `:1277-1279` 手势、`:1280-1282` 平滑
- 位置 ②（判据作用域）：`SmoothScrollService.cs:311` 的 `if (WheelBindingHeld is { } bound && bound(delta > 0 ? 1 : -1))`
- 根因 A（顺序）：`WM_MOUSEHWHEEL` 分支里 `ScrollWheelEvent`（`:1280-1282`）先于 `MouseButtonEvent`（`:1284-1289`）返回 true → **改键 / RemapTable / 基础层绑定**永远轮不到。能力本身是全的：`OnMouseButton` → `OnKeyEvent`（`HotkeyEngine.Device.cs:110/118`，与键盘键同一段代码），`wheelLeft/wheelRight = 0x0A/0x0B`（`KeyName.cs:11-12`），改键面板已列为可绑定鼠标键（`KeysView.Mouse.cs:22-31`，`:43` `ComboFor(name)`）
- 根因 B（判据无轴）：`WheelBindingHeld` 只有方向。横向下拨传的是 `delta > 0`（`:311` 的 `delta > 0 ? 1 : -1`），与纵向"上滚"同域；而 `HasWheelBinding` 判的是 `caps_lalt_wheelUp` → **按下触发键后绑了纵向滚轮，横向下拨也会被判"绑定占着"而放行**，横向平滑在该方向静默失灵（`_rejectedBinding` 涨、界面只显示"已接管 N 次"，无日志）。注意 `:311` 位于 `:352`/`:358-369` 两道 `if (!horizontal)` 闸**之前**，所以横向确实会走到这一行
- 最小改法（两处，**都不改 `HasWheelBinding` 签名**）：
  - ① 把 `:1283-1289` 整块移到 `:1279` 之后、`:1280` 之前 —— 顺序变成 手势 → 改键 → 平滑；`swallowed` 判定与 `return new IntPtr(1)` 原样搬运
  - ② `:311` 加作用域限定：`if (!horizontal && WheelBindingHeld is { } bound && bound(delta > 0 ? 1 : -1))`
- 为什么不是"加轴参数"（**不要做**）：reorder 之后，横向凡是命中改键的格都在 `MouseButtonEvent` 就 `return` 了，根本走不到 `OnWheel`，所以横向再查一次绑定表**永远查不到东西**——它是"一个永远不成立的判据替自己作证"。而且它只覆盖触发键层（`HasWheelBinding` 开头 `if (!_triggerHeld || !_layerActive …) return false;`），基础层 `caps_wheelLeft` 与纯 `RemapTable` 本来就绕过它。`!horizontal &&` 是同一处判断的**作用域修正**，不是另一条修法：它只负责"横向别再拿纵向绑定表误伤自己"
- 安全性：`HotkeyEngine.KeyEvents.cs:79` `return injected ? false : swallowed;` 注入事件永不吞 → 自己注入的 HWHEEL 一定落回 `ScrollWheelEvent`；`InputSender.cs:1843-1848` `MouseUp` 对 wheel VK 直接 return → `wheelHandler(vk,false,…)` 是空操作，提前调用不会多补一格
- 风险：低。但**自检保护为零**：横向 29 处 `OnWheel` 调用的 `horizontal` 全是 `false`（§六）。三条验收用例：①次序（`buttonOrder < scrollOrder`，且被吞掉时 `scrollOrder == 0`）②两轴不串（按着触发键、只绑纵向滚轮时，`OnWheel(120,false,true)` 仍返回 true）③回归（未绑定的机器上 `OnWheel(120,false,true)` 仍返回 true）

**BUG-2（P1）滚轮注入失败不应计入全局熔断**
- 位置：`SmoothScrollService.cs:872-881` + `InputSender.cs:382-385`
- 根因：`SendInput` 失败 → `Block()` 无条件升级档位，而平滑滚动每 6~16ms 就注入一次，是熔断的高频触发器；它失败的原因（前台提权 / 锁屏）与"手势补发不可用"并不是同一件事。
- 最小改法：给 `WheelDelta` 一个 `countFailure: false` 的重载（或内部走一条不调 `Block` 的 `SendCount`），失败信息仍写 `LastInjectError` 并由 `SmoothScrollService.Send` 转成 `_passNotches = 3`。若要保留一点自愈语义，只对"非错误 5"计熔断。
- 风险：低。手势侧的熔断判据不变；只是不再被滚轮带偏。

**BUG-3（P2）把 `Pass()` 的字符串移出热路径**
- 位置：`SmoothScrollService.cs:265-269`、`:335`、`:339`、`:347`、`:368`
- 根因：`Pass` 的实参在调用点求值，`+`/`$""` 在 `Trace` 之前就分配了。
- 最小改法：`Pass(string)` 拆成 `Pass(int reason)` + `Trace(int reason, string? a, string? b)`，只在 `_traceOn` 为真时拼串。
- 风险：极低。只改诊断路径。

**BUG-4（P2）横向补齐触摸板闸与 Ctrl/Alt 闸**
- 位置：`:352`、`:358-369`
- 根因：两道闸被 `if (!horizontal)` 包住，而它们与轴无关。
- 最小改法：Ctrl/Alt 提到 `if` 之外；`LooksLikeNotchDelta` 对横向也套用（横向的 delta 同样是 120 的倍数）。
- 风险：低。会让"横向 + 半格 delta"退回原生，属于预期行为。

**BUG-5（P2）`_pixelCarry` 只在真正吞下时才提交**
- 位置：`:400-418`
- 根因：`TakeWholePixels` 先改 `carry`，之后才决定是否 `Pass`。
- 最小改法：`double carry = _pixelCarry; int whole = TakeWholePixels(pixels, ref carry);` 在所有 `return Pass` 之后才 `_pixelCarry = carry;`。
- 风险：极低。

**BUG-6（P2）同族匹配收紧到"同目录或同前缀 + 同目录"**
- 位置：`SmoothScrollService.cs:1021`（`SameAppOrFamily` 定义 `:1014-1024`，其中 `:1021` 就是那句 `ForegroundFileProbe.SameFamily(a, b)`）
- 根因：`SameFamily` 的裸前缀匹配用在用户自定的程序例外上过宽。
- 最小改法：`SameAppOrFamily` 里对 `SameFamily` 再加一条 `SameDir(rule, target)`（`Path.GetDirectoryName` 相等）——与 WPS 那条已有的 `SameWpsInstall` 思路一致。
- 风险：低。个别用户的规则可能失效（可通过"再加一条例外"解决），换来的是不再误伤。

**BUG-7（P3）首帧立即发**
- 位置：`:745`
- 最小改法：`_nextFrameTick = now;`（`Tick` 里已有 `Math.Max(1, …)` 保护），或 `Enqueue` 后直接跑一次 `Tick` 的取帧逻辑（不持锁进 `Send`）。
- 风险：低，但会改变起手手感（更跟手），需要在真机上对比一次再合。

**BUG-8（P2）给"装好"补一条实证：首个滚轮事件到达时留一行日志**
- 位置：`SmoothScrollService.cs:195`（`Installed`）、`AppHost.cs:378`（订阅闸）、`KeyboardHook.cs:232`（`MouseHookInstalled`）
- 根因：三处判据全是"句柄/对象非空"，而 `SetWindowsHookEx` 成功但回调不触发（EDR、输入过滤驱动、桌面切换瞬间）时三者同时为真，设置页打勾、`Installed=true`、日志零行 —— 用户报"一格都没平滑"时无从下手。`AppHost.cs:369-376` 的注释只覆盖了"没装上"这一半。
- 最小改法（约 10 行，不动判据）：① `SmoothScrollService` 加 `private int _firstEventLogged;`，`OnWheel`（定义 `:263`）开头 `if (Interlocked.Exchange(ref _firstEventLogged, 1) == 0) CoreLog.Info($"平滑滚动：首个滚轮事件已到达（delta={delta}, 横向={horizontal}）—— 链路实证可用");`（`CoreLog` 是 `ConcurrentQueue` + 独立泵线程，`CoreLog.cs:48-49`、`:94` 的 `Write`、`:145` `EnsurePump`、`:161` `PumpLoop`，在钩子线程调用既不落盘也不阻塞）；② 计数**必须自带基线，否则会在最需要它的时刻误报**：`Attach` 会换掉 `_hook`（`SmoothScrollService.cs:236-250`：`:245` 退订旧的、`:248-249` 订新的），`Dispose` 会置空（`:1062-1076`），而 `WheelEventCount` 是钩子实例字段、换钩子即归零 —— 于是每次 `RetryScrollAttach` 补订阅之后 `N` 都从 0 起，"N==0 = 事件没进来"会在重装后的头一秒假报警。两种解法取其一：**(a) 推荐**——不做基线，在 `OnWheel`（`:263`）里 `Interlocked.Increment(ref _eventsSeen)`，对外 `WheelEventsSeen => Interlocked.Read(ref _eventsSeen)`：每滚轮一次，代价与 `KeyboardHook.cs:1226` 已有的计数同级，天生免疫换钩子/置空，而且它衡量的正是"事件真的送达服务"，比钩子自己的计数更接近真相；**(b)** `Attach` 时记 `_wheelSeenBase = hook.WheelEventCount`，暴露 `WheelEventCount - _wheelSeenBase`（多两行，语义是"自本次订阅起"）；③ 界面**挂进已有的 1 Hz 状态刷新，不新增任何定时器**：`ScrollView` 本来就有一条 `DispatcherTimer`（`ScrollView.xaml.cs:35-38`）→ `OnStatusTick`（`:44`）→ `UpdateStatus()`（`:288-308`），里面已经在读 `SmoothCount`/`SentPixels`/`InjectionFailures`/`Installed`，多读一个 long 与 `Installed` 同价；文本把两个数**并置**——"已接上 · 滚轮事件 N 次 / 已接管 M 次"（N = `WheelEventCount`，M = `SmoothCount`），这样三种状态第一次可区分：`N==0` = **事件根本没进来**（钩子假活）、`N>0 且 M==0` = 事件进来了**但全被闸拦住**（规则/闸配置问题）、`M>0` = 正常。今天的文案只有 `:305` 那一类，两者都显示成"已接管 0 次"，用户与排查者都无法分辨。
- 风险：低。判据语义不变、只把"看不见的静默"变成一行可搜的日志；`_firstEventLogged` 只写一次；换钩子归零由 (a) 规避；**唤醒面零增量**（复用现有 1 Hz UI tick，不碰钩子线程、不读盘）。

---

## 六、自检覆盖（哪些行为已经被钉死）

已钉死：曲线与上游公式逐点一致（`SelfTest.Scroll.cs:76`）；`ceil` + 末帧补齐的总和精确（`:95-107`、`:150-175`）；原版 ±0.99 偏置导致的 121px 被量化成断言（`:123-129`）；小数步长的像素余量（`:183-196`）；多段叠加与"旧段已发量不被清零"（`:198-229`）；反向相消（`:232-288`）；加速是比例式而非阶跃（`:289-297`）；掉帧补偿（`:298-305`）；**两段滚动的回归**（`:465-520`）；四道闸 + delta 口径（`:545-608`）；回声两态（`:605-660`）。

**盲区（建议补）**：
1. **横向路径全链路零覆盖**——修复前全文件 **29 处** `OnWheel(...)` 调用的第三参数（`horizontal`）**无一为 `true`**，是"构造上不可能"而非"漏测"。修复后只多了一条**闸级**用例（`SelfTest.Scroll.cs:406` 断言 `RejectedBinding` 不变），仍**没有**：`OnWheel(120,false,true)` 的接管断言、`Enqueue(horizontal: true)`、换轴 `FlushLocked`（`:718`）、以及**钩子里的让位次序**（`buttonOrder < scrollOrder`）。钩子那条要真测需把 `MouseCallbackCore`（`KeyboardHook.cs:1205`，`private`，无 `ForTest` 接缝）的决策抽成可调用函数 —— 不是必须开放回调，但本轮未做，故 X-03 的结论不变；
2. `Shift+滚轮 → 横向且取反`、`Reverse`、`Acceleration` 端到端（只有纯函数）都没有用例；
3. `Suspended` 只测了"不接管"，没测"清队列、不补发"；
4. `SelfTest.Scroll.cs:646` 的"活链路"用例**把判据本身绕过去了**：`InjectedEcho` 是 `Func<long>`（`SmoothScrollService.cs:122`），`:646` 把它桩成 `() => Interlocked.Increment(ref liveEcho)`，于是每次读取都单调增 → "有回响就一直接管"这条分支被**构造性地固定**。它不是把断言写成了 `true`（该文件无字面 `true/false` 断言），而是**桩决定了分支**：这条用例只能证明"活链路不被误判"，证明不了判据本身，等价于恒真。

---

## 七、明确不要做的

1. **不要**照抄上游的 `SetPriorityClass(REALTIME)` / `THREAD_PRIORITY_TIME_CRITICAL`（`pseudo.c:74187-74188`）。注：`KeyboardHook.cs:823` 给**钩子线程**提的 TIME_CRITICAL 是另一回事（回调只有几十微秒，且必须跑在输入路径上），不要与动画线程混为一谈。
2. **不要**照抄 `SPI_SETWHEELSCROLLLINES`（`pseudo.c:73890/73897`）与 explorer 的 ×3 距离（`:73903`）。强杀会残留系统设置，收益只有"资源管理器里按像素滚"。
3. **不要**为了"和上游一致"把大 delta 的换算改回"每事件一格"（N13）。现在是 `delta/120`，更符合"一格 = 120"的语义。
4. **不要**把投递改成 `SendMessageTimeout` 到目标窗口。两边都是 `SendInput`，改成同步投递会引入跨进程阻塞、UIPI 拒绝和 `SMTO_ABORTIFHUNG` 的一整套新问题，而现方案根本没有"窗口不响应"这类风险。
5. **不要**把 ±0.99 的起手偏置抄回来（`pseudo.c:73943`）。它是"上滚 121 / 下滚 120"那个失衡的根，自检已经把它固化成反例。
6. **不要**把 `EchoLooksDead` 改回"按秒退避"。按格数冷却（`:139-142`）是上一轮复盘的正确结论；要动只动"回响计数是进程全局"这一个瑕疵。

---

### 附：本次用到的关键行号索引

| 事实 | 位置 |
|---|---|
| 每格一段、每帧求和 | `SmoothScrollService.cs:711-727`、`ScrollPulse.cs:82-113` |
| 64 段上限与同向合并 | `ScrollPulse.cs:49-76` |
| 常驻 Timer / 停表 / 启动精度 | `:730-764`、`:957-962`、`ScrollPulse.cs:149-167` |
| 帧间隔推导（含 10s 缓存） | `:774-800` |
| 节拍自校正 | `:830-834` |
| 规则快照与懒重建 | `:683-708` |
| 目标窗口解析（异步） | `:506-592` |
| 四道闸 + delta 口径 | `:335`、`:339`、`:352`、`:365`、`:675-681` |
| 回声判死 / 记一笔 | `:447-475`、`:478-498` |
| 横向轴切换补发 | `:718` |
| 上游 `SendInput` | `pseudo.c:74142` |
| 上游 vblank 线程与首帧 | `pseudo.c:74187-74289`、`74248` |
| 上游曲线 | `pseudo.c:74338-74360` |
| 上游 ±0.99 初值 | `pseudo.c:73943` |
| 上游回调里的 OpenProcess | `pseudo.c:73668-73670` |
