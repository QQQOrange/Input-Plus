# 按住拖拽审计（Input-Plus ↔ AltSnap）— 2026-12-10 · v1.7.128

> 基线：`D:\Local AI\git\Input-Plus源代码`，HEAD `90103b9` / tag `v1.7.128`（`git describe` = `v1.7.128-1-g90103b9`）。
> 上游：`D:\Local AI\_归档\AltSnap-main`（C 源码）。
> 本报告**只读**，未改动 `src\` 下任何文件。每条结论后的 `文件:行号` 均为当前 HEAD 行号；标「推断」的条目无直接证据。
> 范围：`src/InputPlus/Modules/HoldDrag/`（约 9,100 行，含 `Core/` `Input/` `Platform/`）、`src/InputPlus/Core/HoldDrag/`、`src/InputPlus/SelfTest.HoldDrag.cs`。

---

## 1. 结论

**① 与上游最关键的差异（按用户可感程度）**

1. **起拖时同步等 `WM_ENTERSIZEMOVE`**（`AltDragSink.cs:1290`，`SMTO_ABORTIFHUNG` + `SendTimeoutMs=200`）。上游是 `PostMessage`（`hooks.c:581-592` 的 `NotifySizeMoveStaEnd`）。这是**钩子回调里的又一次同步跨进程调用**：目标窗口正卡在 `WM_SIZE`/`WM_PAINT` 里时，起手会顿最多 200ms，而系统摘钩线约 300ms（`AltDragSink.cs:1358-1363` 自己写过这条复盘，但只给"松手"那一侧改了线程池，起手侧没改）。
2. **`NotifyWinEvent` 只声明、零调用**（`Native.cs:1033` 是唯一出现处；`EVENT_SYSTEM_MOVESIZESTART/END` 常量在 `Native.cs:497,499` 备好了也没用）。上游在 `NotifySizeMoveStaEnd` 里成对发送（`hooks.c:581-592`）。后果：UIA 无障碍工具、部分录屏/窗口管理软件感知不到"正在拖动"。
3. **模块内那套 i18n 从未工作，而它 27 条词条全部面向界面**。`Loc._current` 默认 `Zh`（`Loc.cs:25`），`LanguagePack.LoadAll()` 恒空（`Platform/LanguagePack.cs:20`），`Loc.Init/Set` 全仓无调用点 ⇒ `Loc.T(zh)` 恒返回中文（`Loc.cs:126-131`）。而这 27 处 `Loc.T` 全在 `Actions.DisplayName`（`Core/Actions.cs:66-76`，8 处）与 `KeysUtil.DisplayName`（`Input/KeysUtil.cs:364` 起，19 处），经 `HoldDragView.xaml.cs:81,125,249,257` 与 `TriggerKeyWindow.xaml.cs:26,71` 直接进界面 ⇒ **英文界面下"动作下拉/触发键名"整段是中文**。

**② 现存最严重的 bug**：第 ①-3 条（P1，纯文案但用户一眼能看见，且是 Roadmap P2 #35 那笔"收编"债的实际后果）；功能侧最重的是第 ①-1 条（P1，钩子被拖过摘钩线的余量被吃掉）。

**③ 最值得先做的三件事**

1. 给模块 Loc 接上宿主语言（`HoldDragService.ApplySettings` 里 `Loc.Set(Core.Localization.Loc.Language)` + 订阅 `Loc.Changed`），或把 `Actions/KeysUtil.DisplayName` 改走宿主 `Loc.T`。半天。
2. `AltDragSink.cs:1290` 换 `Native.PostMessageW`（`Native.cs:848` 已声明），与上游对齐。十分钟。
3. `BeginDrag`/`EndDrag` 补 `NotifyWinEvent(MOVESIZESTART/END)`（常量与 DllImport 都在）。半小时。

---

## 2. 历史项复核表

| 项 | 历史结论 | 当前状态 | 证据（HEAD 行号） |
|---|---|---|---|
| **H1** 同步 `WM_SYNCPAINT` 被拖过摘钩线 | P3，需真机验证 | **已修 + 是有意取舍**：`fuFlags` 已是 `SMTO_ABORTIFHUNG`（不再是不带标志的 0），并有"连等 3 次就不再等"的熔断 | `AltDragSink.cs:1598-1625`（`_syncPaintMisses`/`SyncPaintMaxMisses=3` 在 `:143,147`；归零在 `:1300,1621-1623`）；复盘注释 `:1541-1568` |
| **H2** 环形缓冲 / 首帧必写 | P2 | **已修（首帧）**；**环形缓冲刻意不做**（同步写不需要队列，代码有复盘） | `_dragWrites` 在 `:146`，判定 `:922`，自增 `:938`，归零 `:1301`；异步版为什么被回滚见 `:1541-1568` |
| **H3** 拖动时透明化 | P3，判定不适用 | **确认不适用**：`AppConfig` 无 `MoveTrans` 字段，模块内无 `SetLayeredWindowAttributes` 调用 ⇒ **"退出后残留透明度"这一类问题在本项目结构上不可能发生** | `Modules/HoldDrag/AppConfig.cs`（全字段，无 MoveTrans）；`docs/OPTIMIZATION-DONE-2026-12-03.md:47-50` |
| **H4** `IsWindowSnapped` | P3 | **已修**，且已接入 `SetupMove` 的"还原尺寸"判定 | 实现 `Native.cs:770-783`；调用 `AltDrag.cs:319`（与 `IsZoomed` 同一条 OR）；残留差异见 F8 |
| **ROADMAP P0 #9** 挂起判定 | ①补 `SMTO_ABORTIFHUNG` ②改 `GetLastWin32Error()==1460` 判超时 | **①已修；②这条建议本身是错的，不应采纳** —— `SendMessageTimeout` 的返回值语义是"0 = 超时/失败，非 0 = 成功"，`WM_SYNCPAINT` 的处理结果在 `lpdwResult` 出参里，用 `painted == IntPtr.Zero` 恰恰是**正确**判据（也是唯一能覆盖"失败但非超时"的判据）。代码里已经把这段论证写进注释 | `AltDragSink.cs:1601-1625`（判据 `:1612-1615`，注释 `:1601-1611` 明确写出"不要改成 GetLastWin32Error()==1460"） |
| **ROADMAP P2 #35** HoldDrag 收编 | "27 处 `Loc.T` 只服务日志" | **这句描述已经过时（方向反了）**：27 处全部面向界面，**没有一处服务日志**；`AppPaths` 已成死文件；`Log` 已收编到 `DataDir\logs` | `Loc.cs:126-131`；`Actions.cs:66-76`；`KeysUtil.cs:364+`；`Platform/AppPaths.cs` 模块内零引用；`Core/HoldDrag/HoldDragService.cs:181-184` |

---

## 3. 11 个对照点逐条

| # | 对照点 | Input-Plus 现状 | 上游做法 | 性质 |
|---|---|---|---|---|
| 1 | 环形缓冲 | **无环、无双缓冲**：钩子线程同步写（`:934` `lock(_gate)` → `:1555 WriteWindow`） | 8 槽静态环 `winrr_buf[8]` + 满则丢弃（`hooks.c:1365-1405`） | **有意不做**。环只为异步配套；同步写不需要，且丢弃语义会让"最后一帧"失真。见"不要做" |
| 2 | 移动执行线程 | 钩子线程 + `System.Threading.Timer`(100ms) 两条，均同步写窗口，靠 `_gate` 互斥 | `WorkerThread` + `WM_DOMOUSEMOVE`，且 `PeekMessage` 跳过连续移动只跑最后一条（`hooks.c:699-740`） | **等价**（`AltDragSink.cs:934/1771`）。上游那条 `PeekMessage` 合帧被"SamePt 去重 + 抽帧 + 补帧定时器"替代（`:870-873,921-928,1764-1801`） |
| 3 | 挂起判定 | `SMTO_ABORTIFHUNG` + `painted==0` + 三次熔断 | `SMTO_NORMAL` 且**忽略返回值**（`hooks.c:1495`） | **本项目更严**（修了上游的盲等）。历史 P0 #9 的替代建议见上表 |
| 4 | DWM 不可见边框 | **未使用**：几何全走 `GetWindowRect`；`TryGetVisibleRect`（`Native.cs:1407-1424`，DWM `EXTENDED_FRAME_BOUNDS`）**零调用** | `FixDWMRectLL`/`GetWindowRectLL`（`unfuck.h:1163-1196`），Aero 吸附写入前 `*posx -= borders.left`（`hooks.c:1768-1771`） | **差异**（F7）：Win10+ 窗口矩形比可见外框大 1~7px，吸附对齐与 Aero 半屏可能差几像素 |
| 5 | 贴边状态 | `Native.IsWindowSnapped`（`showCmd != SW_MAXIMIZE && |Δw|>4 || |Δh|>4`，`Native.cs:770-783`）+ 另一套 `IsAnySnapped`（rect vs `rcWork`，±2px 且要求过半屏，`AltDragSink.cs:1985-2013`） | `unfuck.h:1620-1635` 严格不等；`snap.c:195-203` 的 `IsAnySnapped = IsZoomed || restoreFlag || IsWindowSnapped` | **已对齐语义**，判据实现不同（F8）：本项目 `ShouldDragWait` 不调 `IsWindowSnapped` |
| 6 | 透明化精确还原 | 不实现 | `MoveTransWin` 存 `oldtrans`/原 alpha（`hooks.c:632-666`） | **不适用**（H3），且规避了上游"退出后残留透明度"那一整类 bug |
| 7 | 触发组合 / 手势冲突 | 触发键按住才接管（`TriggerHeld`，`:345-376`）；右键动作默认 `Resize`；手势侧在 `GestureService.cs:1303`（鼠标键）与 `:2146`（滚轮）主动让路 | AltSnap 用 `ModKey`+动作表 | **已解决**（`UI/GestureService.cs:954-958`）。页面上的"按住拖拽"与手势不会互抢右键 |
| 8 | 进出消息 / 焦点 Z 序 | `WM_ENTERSIZEMOVE` **同步 200ms**（`:1290`）；`WM_EXITSIZEMOVE` 线程池异步（`:1365-1381`）；Esc 不发 EXITSIZEMOVE（`:1963-1976`）；不调 `NotifyWinEvent` | 两者都 `PostMessage`（同一目标队列、天然有序），并发 WinEvent | **差异**：F2（起手阻塞）、F3（无无障碍通知）、F12（Esc 与上游同构）、F13（异步可乱序，推断） |
| 9 | 黑名单 | 按"进程名或标题 + 类名"匹配，`Cache` 带 pid 指纹（句柄回收不再误判），默认含 `|#32770` 与三件 UWP 壳类 | `blacklisted()` + `Snaplist` | **已对齐且更稳**（`AppRules.cs:93-96,110-113`、`AppConfig.cs:17`）。提权窗口拖不动是 UIPI 共性限制，上游同样无解 |
| 10 | 影子设施收编 | `Log` 已收编到 `DataDir\logs`；`Loc` **仍未工作且已进界面**（F1）；`AppPaths` 死文件（F11）；`HookWatchdog` 文案指已删类（F10） | — | **未完成**，其中 F1 已升级为用户可见 |
| 11 | DPI 与缩放 | 进程 PerMonitorV2（`app.manifest:47`）⇒ `CoordSpace.Scale` 在生产恒 1.0，且 `CoordSpace.Init()` **只有自检在调**（`SelfTest.HoldDrag.cs:1537`） | 上游 `SetProcessDPIAware` + 逻辑坐标 | **空转**（F9）：`ToProcess`/`ToPhysical` 在生产是恒等变换，双转换不产生误差也不产生作用 |

---

## 4. 新发现问题表

| # | 问题 | 级别 | 证据 | 影响 |
|---|---|---|---|---|
| **F1** | 模块 Loc 从未初始化，27 条界面词条恒中文 | **P1** | `Loc.cs:25,71,92,106,126-131`；`Platform/LanguagePack.cs:20`；`Actions.cs:66-76`；`KeysUtil.cs:364+`；`HoldDragView.xaml.cs:81,125,249,257`；`TriggerKeyWindow.xaml.cs:26,71` | 英文界面中英混排（动作名/键名整段中文）。功能无风险 |
| **F2** | 起拖 `WM_ENTERSIZEMOVE` 同步 200ms | **P1** | `AltDragSink.cs:1290` | 重窗口起手顿最多 200ms；叠加同帧同步写更接近摘钩线 |
| **F3** | 不发 `EVENT_SYSTEM_MOVESIZESTART/END` | P2 | `Native.cs:1033`（仅声明）、`:497,499`（常量闲置） | 无障碍/录屏/第三方窗口工具感知不到拖动 |
| **F4** | 吸附目标缺 cloaked / 零尺寸过滤 | P2 | `SnapEngine.cs:401-415`（只判 `IsWindowVisible` + `IsIconic`）；上游 `unfuck.h:1228-1231` | 幽灵吸附点（UWP 后台窗、最小化到 0×0 的窗） |
| **F5** | 吸附基准用整块显示器矩形而非工作区 | P2 | `SnapEngine.cs:348-352`（`Screen.AllScreens[i].Bounds`）；上游 `EnumMonitorsProc` 用 `mi.rcWork`（`hooks.c:661-667`） | 底边吸附会落到任务栏后面；任务栏矩形被单独加入（`:361-367`）部分补偿 |
| **F6** | 吸附目标只认 `WS_CAPTION`（+Snaplist），缺 `WS_THICKFRAME` | P2 | `SnapEngine.cs:407-412`；上游 `hooks.c:675-687` | 无边框可缩放窗口不参与吸附 |
| **F7** | DWM 不可见边框未修正；`TryGetVisibleRect` 死代码 | P2 | `Native.cs:1407-1424` 零调用；`MoveMouse` 基准 `:1466-1474` | 吸附/Aero 半屏可能差 1~7px；多显示器负坐标下同样适用 |
| **F8** | `IsWindowSnapped` 4px 容差；`ShouldDragWait` 另用一套 `IsAnySnapped` | P2 | `Native.cs:783`；`AltDragSink.cs:1985-2013`；上游 `unfuck.h:1620-1635` | 同一窗口在"起手死区"与"起手还原"两处可能得出不同答案（低概率、低影响） |
| **F9** | `CoordSpace.Init()` 生产无调用点 | P3 | `CoordSpace.cs:44-48`；唯一调用 `SelfTest.HoldDrag.cs:1537` | DPI 换算是死代码（当前无害，若将来去掉 PerMonitorV2 会静默错位） |
| **F10** | 告警文案指向已删除的 `DragEngine/WindowActions` | P3 | `HookWatchdog.cs:259` | 排障时被引向不存在的文件 |
| **F11** | `Platform/AppPaths.cs` 死文件 | P3 | 模块内零引用（grep 仅自身定义） | 收编债，易误用 |
| **F12** | Esc 取消不发 `WM_EXITSIZEMOVE` | P2 | `AltDragSink.cs:1963-1976`；上游 `hooks.c:976-980` 同 | **与上游同构**：目标窗口可能停在 sizing 态。差异不存在，但缺陷共享 |
| **F13** | `WM_EXITSIZEMOVE` 线程池异步，可与下一次 `WM_ENTERSIZEMOVE` 倒序 | P3（推断） | `:1365-1381` vs `:1290`；上游两者皆 `PostMessage` | 快速连拖时目标窗口可能先收到 EXIT 再收 ENTER |
| **F14** | 钩子侧 `lock(_gate)` 无上限；后台线程用 `TryEnter` 持有期间可阻塞钩子 | P2 | `:934`（`lock`）vs `:1725,1771,2131,2235`（`TryEnter`） | 定时器线程正常路径会持锁走完 `WriteWindow`（含 `KickBack` 64ms / `WM_SYNCPAINT` 120ms），钩子最多被顺延约 200ms。**不在 H1 熔断覆盖范围内**（熔断只管钩子自己那笔写） |

---

## 5. 可直接修的 bug 清单（均为只读审计建议，未改代码）

**B1 · 模块 i18n 接上宿主语言（F1）— P1**
- 位置：`src/InputPlus/Modules/HoldDrag/Loc.cs:25,126-131`；`Platform/LanguagePack.cs:20`；消费点 `Core/Actions.cs:66-76`、`Input/KeysUtil.cs:364+`。
- 根因：`_current` 只在 `Init/Set` 里改，而二者全仓无调用点（`LanguagePack.LoadAll()` 恒空也使 `ApplyPack` 永远选不到包）。
- 最小改法（二选一，推荐后者更彻底）：
  - (a) `Core/HoldDrag/HoldDragService.cs:120 ApplySettings()` 里加 `Modules.HoldDrag.Loc.Set(InputPlus.Core.Localization.Loc.Language)`，构造时订阅 `InputPlus.Core.Localization.Loc.Changed`（`InputPlus.Localization/Core/Localization/Loc.cs:91`）转发一次；模块内置 zh→en `Map` 已够用，`Normalize`（`Loc.cs:44`）能吃下 `en-US`/`zh-CN`。
  - (b) 把 `Actions.DisplayName` / `KeysUtil.DisplayName` 的 `Loc.T` 换成宿主 `InputPlus.Core.Localization.Loc.T`（`Loc.cs:107`），模块 Loc 整体删除。
- 风险：(a) 需先核 `Loc.Keys()` 覆盖 27 条词条，缺词条会回落中文（`Loc.cs:134-139`），即"部分仍中文"；(b) 改动面稍大（两个文件），但一次收编、后续无重复词表。两案都不触碰拖拽逻辑。

**B2 · 起拖改 `PostMessage`（F2）— P1**
- 位置：`AltDragSink.cs:1290`。
- 根因：与上游 `NotifySizeMoveStaEnd`（`hooks.c:581-592`）不同，用了同步 `SendMessageTimeoutW(..., 200ms)`，把可 200ms 的等待放进钩子回调。
- 最小改法：`Native.PostMessageW(num2, Native.WM_ENTERSIZEMOVE, 0, 0)`（`Native.cs:848` 已声明），`if (!flag)`（iTunes 例外，`:1216`）保持不变。
- 风险：投递失败不可感知（上游同样不检查）；与 `PostExitSizeMove`（`:1365-1381`）同一目标队列，顺序性反而变好（顺带缓解 F13）。

**B3 · 补 `NotifyWinEvent`（F3）— P2**
- 位置：`AltDragSink.cs:1290` 之后 + `:1347-1350`（或 `PostExitSizeMove` 内 `:1371` 之前）。
- 根因：DllImport（`Native.cs:1033`）与常量（`:497,499`）都在，但无调用点。
- 最小改法：起拖处 `Native.NotifyWinEvent(Native.EVENT_SYSTEM_MOVESIZESTART, num2, 0, 0)`；结束处成对发 `EVENT_SYSTEM_MOVESIZEEND`（`idObject=OBJID_WINDOW=0`、`idChild=CHILDID_SELF=0`）。注意 Esc 取消路径（`:1963-1976`）也要发 END，否则监听方会卡在"拖动中"。
- 风险：纯通知，极低；需保证成对（含 `AbortLostMouseUp` `:1932-1948`）。

**B4 · 吸附目标补 cloaked/零尺寸过滤（F4）— P2**
- 位置：`SnapEngine.cs:401-415`。
- 根因：只判 `IsWindowVisible` + `IsIconic`；上游 `IsVisible = IsWindowVisible && !IsWindowCloaked && !HasWindowSizeZero`（`unfuck.h:1228-1231`）。
- 最小改法：在 `IsWindowVisible` 分支后加 `if (Native.GetWindowIntAttribute(hWnd, 14 /*DWMWA_CLOAKED*/) == 1) return true;`（`Native.cs:1320` 已有该辅助），零尺寸用后续已有的 `GetWindowRect` 结果判 `Width<=0||Height<=0`。
- 风险：极低（只减少候选目标）。

**B5 · 告警文案（F10）— P3**
- 位置：`HookWatchdog.cs:259`。"请检查 DragEngine/WindowActions" → "请检查 HoldDrag/AltDragSink 的跨进程调用"。
- 风险：无。

**B6 · 删死文件（F11）— P3，需人工确认**
- `Platform/AppPaths.cs` 模块内零引用。**建议由团队负责人决定是否删除**（删除属不可逆改动，本次审计未执行）。

**不建议在"直接修"范围内的两条**：F5（显示器矩形 → `rcWork`）会改变吸附手感，需真机验证后再动；F14（钩子侧改 `Monitor.TryEnter(_gate, 0)` 丢帧）虽然有理论收益，但会引入"某帧不写"的新语义，应先有 e2e 断言。

---

## 6. 明确不要做的

1. **不要为对齐上游引入 8 槽环形缓冲 / worker 线程。** 环是异步写的配套设施，而"同步写在钩子回调内"是本项目的**有意取舍**，理由（异步版"不跟手、松手还在动"被回滚）已写在 `AltDragSink.cs:1541-1568`。H2 的"首帧必写"（`:922`）已把上游 `_updaterate` 的缺陷补上。
2. **不要按 P0 #9 的第二条建议改判据。** `GetLastWin32Error() == 1460` 不成立：`SendMessageTimeout` 返回 0 表示超时/失败，"处理结果"在 `lpdwResult`；`painted == IntPtr.Zero`（`:1612-1615`）才是对的，且覆盖"失败但非超时"。`AltDragSink.cs:1601-1611` 已论证过，改回去等于把已修好的地方改坏。
3. **不要实现拖动透明化（H3）。** 现状反而规避了上游 `MoveTransWin`（`hooks.c:632-666`）那类"退出后残留透明度"的问题；`AppConfig` 也没有 `MoveTrans` 字段，缺的是产品决策不是代码。
4. **不要照抄上游把钩子线程提到 `REALTIME`**（本项目 `HookEngine.cs:145` 是 `AboveNormal`，正确）。
5. **不要为了"与上游一致"去掉 `IsWindowSnapped` 的 4px 容差。** 上游能严格不等，是因为它比的是同源的 `GetWindowRect` 与 `rcNormalPosition`；AeroSnap 的差值是半屏量级，4px 容差不会漏判，反而挡住 DWM 边框抖动。F8 只需在两处判据的统一上做取舍，不需要改容差。
6. **不要在同一轮里动 F5/F14。** 二者都会改变手感或写入节奏，必须有 e2e 断言跟着（`SelfTest.HoldDrag.cs:1901-1918` 目前只钉了"写过一帧之后"的抽帧，没有钉"本次拖拽首帧必写"，先补断言再改）。
7. **不要在钩子回调里再加锁。** `_gate` 已经是钩子与定时器共享的临界区（`:934` vs `:1771`），再加一层只会拉长最坏阻塞。
8. **不要照抄上游把合并线程降到 1、全局改 `SPI_SETWHEELSCROLLLINES`、`del_docs_ratio_before_merge(0.3)`** —— 这三条与本模块无关，属其他审计人范围，此处仅登记"不要顺手带进来"。

---

## 7. 附：上游函数 ↔ 本项目实现对照（取证用）

| 上游（AltSnap-main） | 本项目（HEAD 90103b9） | 对齐度 |
|---|---|---|
| `LowLevelMouseProc` 全序（`hooks.c:5447-5684`） | `AltDragSink.OnMouse`（`:781-824`）→ `OnButton`（`:826-854`）/`OnMove`（`:865-…`） | 主干逐段搬，注释带原行号 |
| `MoveWindowAsync` 8 槽环（`hooks.c:1365-1405`） | 无（同步写） | 有意不做 |
| `MoveWindowNow` 标志位（`hooks.c:1520-1560`） | `AltDragSink.WriteWindow`（`:1555-1678`） | 对齐：`RESIZEFLAG` / `MOVETHICKBORDERS` / `MOVEASYNC` 组合 |
| `MoveResizeWindowNow_`（`hooks.c:1469-1500`） | `WriteWindow` 的 `last`/`KickBack`/`AsyncWindowPos` 三分支 | 对齐；`SMTO_*` 比上游严格（见 §3-3） |
| `LetWindowKickBack`（`hooks.c:1410-1465`） | `AltDrag.cs:674` | 对齐（`SMTO_ABORTIFHUNG` + 64ms） |
| `NotifySizeMoveStaEnd`（`hooks.c:581-592`） | `:1290`（ENTER，同步）/ `PostExitSizeMove`（`:1365-1381`，EXIT，线程池） | **不对齐**（F2/F3） |
| `MoveTransWin`（`hooks.c:632-666`） | 无 | 不适用（H3） |
| `FixDWMRect` / `GetWindowRectLL`（`unfuck.h:1163-1196`） | `TryGetVisibleRect`（`Native.cs:1407`，零调用） | **不对齐**（F7） |
| `IsWindowSnapped`（`unfuck.h:1620-1635`） | `Native.cs:770-783` | 语义对齐、容差不同（F8） |
| `IsAnySnapped`（`snap.c:195-203`） | `AltDragSink.IsAnySnapped`（`:1985-2013`） | 独立实现（F8） |
| `IsVisible`（`unfuck.h:1228-1231`） | `SnapEngine.OnEnumWindow`（`:401-415`） | **不对齐**（F4） |
| `EnumMonitorsProc`（`hooks.c:661-667`，`rcWork`） | `SnapEngine.Collect`（`:348-352`，`Bounds`） | **不对齐**（F5） |
| `ShouldSnapTo`（`hooks.c:675-687`） | `:407-412` | 缺 `WS_THICKFRAME`（F6） |
| `AeroMoveSnap`（`hooks.c:1652-1780`） | `AltDrag.AutoRemaximize`（`:757`）/`RestoreAfterRemaximize`（`:804`）/`ResizeGeometry`（`:1029`） | 主干对齐；缺 DWM 修正 |
| 起手 offset `hooks.c:1661-1683` | `AltDrag.SetupMove`（`:300-361`）、`SetupResize`（`:367-402`） | 对齐（含"贴边先还原尺寸" `:319`） |
| `GetMinMaxInfo`（`hooks.c:1619-1625`） | `AltDrag.QueryMinMax`（`:228-274`） | 对齐，并修了上游 `ptMaxTrackSize.y` 用错度量（注释 `:226`） |
| 双击最大化 / Aero 半屏 | `AltDrag.DoubleClickMaximize`（`:1113`）/`DoubleClickAeroHalf`（`:1144`），入口 `:1168-1186` | 对齐 |
| `blacklisted()` + `Snaplist` | `AppRules`（`:93-96,110-113`） | **更稳**（pid 指纹） |

## 8. 附：自检覆盖缺口（决定"能不能安全改"）

| 缺口 | 说明 | 与本次结论的关系 |
|---|---|---|
| 未钉"本次拖拽首帧必写" | `SelfTest.HoldDrag.cs:1901-1918` 的抽帧断言发生在 `_dragWrites=1` 之后，只证明"写过之后按 rate 抽" | 动 F2/F14 前应先补这条，否则回归面不可见 |
| 未钉 `WM_ENTERSIZEMOVE/EXITSIZEMOVE` 的发送形态 | `grep ENTERSIZEMOVE src/InputPlus/SelfTest.HoldDrag.cs` 为空 | B2/B3 改完没有自动化护栏，需手工验证（起手顿感、UIA 通知） |
| 未钉 `IsWindowSnapped` 与 `IsAnySnapped` 的一致性 | "贴边"断言只覆盖 `SetupMove` 那一侧 | F8 若统一判据，需要用同一组窗口矩体验两次 |
| 未钉 Esc 取消后目标窗口的状态 | `CancelDrag`（`:1963-1976`）无断言 | F12 若决定修（补 EXIT），先加断言 |

## 9. 一句话给结论读者

按住拖拽模块的**主体逻辑与上游高度同构**（几何、九宫格、吸附档位、双击、KickBack、抽帧都能逐行对上），历史 H1–H4 全部落地、P0 #9 的第一半已修而第二半是错建议；真正剩下的问题集中在**三个"钩子周边"的小口子**（起拖同步 200ms、无无障碍通知、钩子侧无上限等锁）和**一个从未通电的影子 i18n**（27 条界面词条恒中文）。这四项都不需要动几何代码，改动量以"一行到半天"计。
