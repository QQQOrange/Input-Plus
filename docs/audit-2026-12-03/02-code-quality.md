# 代码级质量与缺陷风险审查（2026-12-03）

**审查对象**：`D:\Local AI\git\Input-Plus源代码` @ `bfbd9f7` + 82 个未提交改动
**实测规模**：C# **191,930 行 / 446 文件**，XAML **13,788 行**；`SelfTest*.cs` **29,697 行 / 49 文件**（占 C# 总量 **15.5%**）
**构建基线**：`dotnet build -c Release -t:Rebuild` → **0 error / 52 条唯一警告**（104 = 52 × 2，WPF 会为 `*_wpftmp.csproj` 再算一遍）
**纪律**：只读审查，未改产品源码；未运行 `InputPlus.exe`（已有实例占用钩子）；构建只产生 `obj/bin` 产物。

---

## 〇、结论摘要

| 等级 | 条数 | 一句话 |
|---|---|---|
| **P0 高危** | 4 | 自检写坏真实配置的闸门判据用错；UIPI 探路读的是没被设置的 LastError；按住拖拽 H1 的挂起判定用错返回值；**Lua 超时后 `while true do end` 每跑一次永久烧满一个核**（§七 Q-1） |
| **P1 高** | 6 | 反编译代码整体粘贴回工程；自检钩子侵入 93 个生产文件；**别名展开把用户前台输入明文写进 `%TEMP%` 且在钩子回调里做同步文件 IO**（§七 Q-2）；**G1 后台预判遍历活集合、异常被吞导致 Immediate 手势静默不触发**（§七 Q-3）；`catch { }` 377 处；Win32 重复声明 10 组 |
| **P2 中** | 6 | 手势采样环跨笔残留、`Attach()` 非幂等、`DispatcherTimer` 187 个、UI 线程同步 IO、无锁结构缺 `int` 溢出保护、诊断文案会误导排查 |
| **正向结论** | 11 | 见 §五「逐项研判表」——多数高危猎区**实测无问题**，证据在表里，不必再查 |

**最值得先做的五件事**（合计改动 < 30 行，风险接近零）：
1. `SelfTest.Settings.cs:971` 的闸门从 `DataDirIsRedirected` 改成 `DataDirIsSelfTest` —— 堵掉 2026-11-17 数据丢失的同类复发路径。
2. `Core/Interop/NativeMethods.cs:784` 补 `SetLastError = true` —— 让 6 个 fail-open 判定有真实依据。
3. `Modules/HoldDrag/Core/AltDragSink.cs:1526` 补 `SMTO_ABORTIFHUNG` 并改用 `GetLastWin32Error() == 1460` 判超时。
4. `UI/GestureService.cs:3358` 的 `foreach (var g in settings.Gestures)` 加 `.ToArray()` —— 修掉 G1 重新引入的跨线程遍历缺陷（§七 Q-3）。
5. `Core/Scripting/LuaRunner.cs:170-209` 加单脚本槽 `SemaphoreSlim(1,1)` —— 把"每次超时 +1 个满载核"压到恒定 1 个（§七 Q-1）。

---

## 一、P0 高危缺陷

### P0-1 · 自检破坏性用例的闸门用错判据：便携模式下会写坏**真实** `settings.json`

| 项 | 内容 |
|---|---|
| **位置** | `src/InputPlus/SelfTest.Settings.cs:971`（闸门）、`:982`（写空壳）；`src/InputPlus/Core/ActionQueue.cs:109`（判据定义）、`:167-180`（`INPUTPLUS_DATA` 分支） |
| **现象** | `--selftest` 会把 `settings.json` 写成 `{"Global":{"Theme":"dark"}}`、把 `.bak` 写成默认设置，只在"数据目录未隔离"时跳过。而它用的判据是 `DataDirIsRedirected`。 |
| **根因** | `DataDirIsRedirected => DataDirIsSelfTest \|\| _customDataDir`。`_customDataDir` 在**用户显式设置 `INPUTPLUS_DATA`** 时为 true —— 这是本项目自己文档化的**便携模式**用法（`Core/ActionQueue.cs:77`：「可用环境变量 INPUTPLUS_DATA 覆盖（便携模式 / 自检用）」）。所以"便携模式 + `--selftest`"这个组合会**通过闸门**，然后把用户真实的 `settings.json` 写成 27 字节空壳。<br>注意 `DataDirIsRedirected` 的语义是"**目录被指到别处了**"（用于备份目录、迁移、剪枝——写错地方就是数据丢失），它被**借用**成了"**目录是安全的**"。这两个命题不等价：`INPUTPLUS_DATA` 指的完全可能就是用户真实数据目录。 |
| **影响面** | 便携版用户 / 脚本化部署（`dist/*.ps1` 都会传 `INPUTPLUS_DATA`）/ 任何照着文档设了环境变量的人。触发只需要跑一次 `--selftest`，且中途被强杀（`Stop-Process -Force`、蓝屏、断电）就永久损失配置。这正是 2026-11-17 事故的**同一类**。 |
| **最小修复** | `SelfTest.Settings.cs:971` 改为 `if (!AppPaths.DataDirIsSelfTest)`。1 行。理由：破坏性用例只允许在 `Path.GetTempPath()/InputPlus-selftest-<pid>` 这个**一次性目录**里跑；`INPUTPLUS_DATA` 交给测试脚本自己指定，不享受"安全"豁免。<br>若担心 `--selftest` + `INPUTPLUS_DATA` 的既有测试脚本会因此跳过这两条用例：让 `ResolveDataDir()` 在 `selfTest && EnvDataDir` 时也设 `DataDirIsSelfTest = false`（保持现状）但把闸门改成"目录必须在 `Path.GetTempPath()` 之下且名字含 `selftest`"，两者择一。 |
| **回归风险** | 低。仅影响 `--selftest` 在"自定义数据目录"下的用例数量（2 条跳过），不影响产品行为。 |
| **验证方式** | ①静态：`grep -n "DataDirIsRedirected" src/InputPlus/SelfTest*.cs` 应为 0 命中。<br>②动态（安全，不碰真实数据）：`set INPUTPLUS_DATA=%TEMP%\ip-portable-probe` → `InputPlus.exe --selftest` → 确认该目录下 `settings.json` 仍是完整 JSON 而非 27 字节；日志里有"数据目录未隔离…已跳过"。<br>③回归：`dist/check-data-loss.ps1` 必须仍 PASS。 |

### P0-2 · `IsForegroundHigherIntegrity()` 读的 LastError 从没被 `SetLastError` 填过

| 项 | 内容 |
|---|---|
| **位置** | `src/InputPlus/Core/Interop/NativeMethods.cs:784-785`（声明缺 `SetLastError`）→ `src/InputPlus/Core/Input/InputSender.cs:373-375`（读 `GetLastWin32Error()`） |
| **现象** | 探路逻辑：发一个 `WM_NULL`，被 UIPI 拦下时 `SendMessageTimeout` 返回 0 且 LastError=5。实际结果是 LastError 是**上一次任意 Win32 调用残留的值**。 |
| **根因** | P/Invoke 默认 `SetLastError=false`，CLR **不会**在调用后捕获 `GetLastError()`；`Marshal.GetLastWin32Error()` 返回的是线程上那个已被其它调用污染的槽位。<br>同仓反证：`Modules/HoldDrag/Platform/Native.cs:1017` 的**同名同签名**声明**带了** `SetLastError = true`。这是"重复声明 + 属性不一致"造成实际缺陷的教科书案例（见 P1-4）。 |
| **影响面** | 6 个调用点把它的返回值当作"能不能注入/能不能操作前台窗口"的门：<br>`Core/FileDialog/DialogBackfill.cs:67`、`:129`（决定要不要补一次点击）<br>`Core/Macro/MacroPlayer.cs:193`、`:229`（决定宏每一步走 SendInput 还是别的路）<br>`Core/Actions/ActionContext.Selection.cs:309`、`Core/Text/TextActions.cs:107`（决定取词/选区操作是否直接放弃）<br>误判为 true → 功能**静默不执行**；误判为 false → 硬发、失败后被吞。两类都属"用户报不上来、我们也复现不了"。 |
| **最小修复** | `NativeMethods.cs:784` 改为 `[DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]`。1 处属性。 |
| **回归风险** | 极低。`SetLastError=true` 只会让 CLR 多存一次 LastError（一次 TLS 写），不改返回值。 |
| **验证方式** | 加一条自检：前台是 `cmd.exe`（普通权限）时 `IsForegroundHigherIntegrity()` 必须为 false；前台是 `管理员 cmd` 时必须为 true。当前状态下这条自检应当在**至少一侧**失败（说明修复前确实是坏的）。<br>命令：`InputPlus.exe --selftest` 里加 `Check(...)`，或临时 `--hwtest`。 |

### P0-3 · 按住拖拽 H1 的"挂起判定"：用返回值当超时信号 + 漏了 `SMTO_ABORTIFHUNG`

| 项 | 内容 |
|---|---|
| **位置** | `src/InputPlus/Modules/HoldDrag/Core/AltDragSink.cs:1526`（唯一的 `flags = 0u` 调用）<br>对照：同文件 `:1226`、`:1311`，`AltDrag.cs:250`、`:694` 全部带 `Native.SMTO_ABORTIFHUNG` |
| **现象** | H1 的意图是"目标窗口卡死时最多付三次 `WM_SYNCPAINT` 等待就放弃"。实际代码：<br>① `fuFlags = 0u` = `SMTO_NORMAL`，**没有** `SMTO_ABORTIFHUNG` → 卡死的窗口不会被提前放弃，每次照样阻塞到 120ms 超时。<br>② 放弃判据是 `painted == IntPtr.Zero`。但 `WM_SYNCPAINT` 由 `DefWindowProc` 处理、**正常返回 0** —— 于是健康窗口也每次都被判成"等不到"，`_syncPaintMisses` 三帧后必到 3。<br>③ `Log.Info("目标窗口连续 3 帧等不到 WM_SYNCPAINT…")` 因此在**正常窗口上也会打印**。 |
| **根因** | `SendMessageTimeout` 的返回 0 语义是二义的（超时 / 处理函数返回 0）。区分手段只有一个：`SetLastError=true` + 超时后 `GetLastError()==1460 (ERROR_TIMEOUT)`。全仓 `grep -rn "1460\|ERROR_TIMEOUT"` **0 命中**，说明这个分辨手段从未被用过。 |
| **影响面** | ①`AsyncWindowPos=1` 的用户（出厂 `false`，`AppConfig.cs:180`）每次拖拽只在前 3 帧同步等待，之后行为退回"不等"—— H1 想保留的同步语义没有真正保留。<br>②卡死窗口场景下最坏仍是 3 × 120ms = 360ms 的**钩子线程**停滞（钩子回调停滞 >300ms 就会被系统摘钩，`LowLevelHooksTimeout`）。<br>③**排查误导**：用户报"拖动卡"，日志给的是"目标窗口等不到 SYNCPAINT"，而该窗口其实是健康的 —— 这一条会把人带去查目标程序，方向完全错。 |
| **最小修复** | ```csharp\n// AltDragSink.cs:1526\nNative.SendMessageTimeoutW(_hwnd, Native.WM_SYNCPAINT,\n    IntPtr.Zero, IntPtr.Zero, Native.SMTO_ABORTIFHUNG, 120u, out var _);\nbool hung = Marshal.GetLastWin32Error() == 1460;   // ERROR_TIMEOUT\n```<br>把 `if (painted == IntPtr.Zero)` 换成 `if (hung)`；日志文案同步改成"目标窗口对 WM_SYNCPAINT 超时（1460）"。 |
| **回归风险** | 中-低：`SMTO_ABORTIFHUNG` 会让"已标记为挂起"的窗口立刻返回（这正是想要的），但会改变卡死窗口的行为节奏 → 必须实测一次。 |
| **验证方式** | **需实测**。两个窗口：①记事本（健康）—— 修好后 `_syncPaintMisses` 应恒为 0，日志**不应**出现那句；②`tools` 里造一个 3 秒不处理消息的 Win32 窗口（`SendMessage` 里 `Sleep(3000)`），拖它 —— 修好后应只等约一次 120ms，日志出现一次然后停止等待。命令：开 `AsyncWindowPos=1` 后用 `HookProbe` 级日志观察 `WriteWindow cost=` 序列。<br>回归线：正常窗口 `cost` 中位数应 ≤ 修复前，且**不能**出现"窗口内容落后一帧"。 |

---

## 二、P1 高优先缺陷

### P1-1 · `QbarWindow.xaml.cs` 与 `AltDragSink.cs` 是**反编译产物整体粘贴回工程**

| 项 | 内容 |
|---|---|
| **位置** | `src/InputPlus/UI/Windows/QbarWindow.xaml.cs`（4,493 行）、`src/InputPlus/Modules/HoldDrag/Core/AltDragSink.cs`（2,352 行） |
| **证据（可复算）** | 全仓 446 个 `.cs` 中，**只有这两个文件用 Tab 缩进**（`grep -cP '^\t'` → 4143 / 2186，`grep -cP '^    '` → 0 / 0）；其余全部空格缩进。<br>`QbarWindow.xaml.cs` 里有 ILSpy 特征串：`bool flag` × **14**、`string text = ` × **19**、`num2` × **12**、`(T)(object)` × **2**、`((DispatcherObject)this).Dispatcher.BeginInvoke((Delegate)(Action)(...))`。<br>**52 条唯一可空性警告里 42 条集中在这两个文件**（QbarWindow 38×CS8600 + 3×CS8602 + 1×CS4014，AltDragSink 通过 `Native.cs` 间接）。 |
| **现象** | 编译警告、可读性、可维护性问题全部集中在这 6,845 行上；`QbarWindow` 因此成为全仓最大文件，且**没有人愿意改它**。 |
| **根因** | 上游 Qbar 面板（疑似某闭源/半开源实现）被反编译后整体替换回来，而不是照着行为重写。反编译输出保留了 IL 的局部变量名与冗余装箱/委托转换。 |
| **影响面** | ①`Release` 104 条警告的**唯一来源**，导致"警告数"这个健康指标失去信号价值（真问题会淹在噪声里）。②`QbarWindow` 4493 行里没有任何 `catch` 分层的统一风格（`catch { }` 与 `CoreLog.Swallow` 混用），出错时无法定位。③后续任何"给 Qbar 加功能"都要在这个文件里做，改动面无法评估。 |
| **最小修复（分两步，别一次重写）** | 第 1 步（半天，零风险）：只做**标注**——把 38 条 CS8600 的文件级 `#nullable disable` 收敛到该文件头部 1 行（`#nullable disable` + 注释说明"反编译遗留，新代码在本文件内必须显式 `?`"），使全仓警告数归 0，恢复警告的告警能力。第 2 步（按需）：把文件按职责切 partial：`QbarWindow.Input.cs`（输入/命中）、`QbarWindow.Results.cs`（结果列表与渲染）、`QbarWindow.Chip.cs`（Chip 生命周期）、`QbarWindow.Kind.cs`（按 `QbarKind` 分发）。每切一个，顺手把该段的 `bool flag`/`num2` 改回语义名。 |
| **回归风险** | 第 1 步零风险（不改 IL）；第 2 步中（WPF 事件处理器拆 partial 要保证 `x:Name` 可见性一致）。 |
| **验证方式** | 第 1 步：`dotnet build -c Release -t:Rebuild` 警告数 104 → 0。<br>第 2 步：`InputPlus.exe --render` 的 Qbar 各页面截图与基线逐像素比对（`UI/RenderTools.cs` 已具备该能力）。 |

### P1-2 · 自检侵入 93 个生产文件、558 处测试钩子；`Release` 默认把它编进去

| 项 | 内容 |
|---|---|
| **位置** | 生产文件里 `ForTest / ForRender / ForSelfTest / LaunchInterceptForTest / ForDiagnostics` 共 **558 处**，分布在 **93 个** 非 `SelfTest*.cs` 文件（含 `Core/`、`UI/Views/`、`Modules/`）。<br>代表性危险项：`Modules/HoldDrag/Core/AltDragSink.cs:1560` `internal static bool InlineWriteForTest { get; set; }`；`Core/Actions/WindowBindingService.cs` `LaunchInterceptForTest`（`static` 可变委托，置上就**真的不去启动程序**）。<br>`InputPlus.csproj:93` `<IncludeDiagnostics Condition="'…' == ''">true</IncludeDiagnostics>` —— **出厂默认编进 Release**，只有显式 `-p:IncludeDiagnostics=false` 才裁掉。 |
| **现象** | 产品的行为可以由一个 `static` 字段改变；自检代码 29,697 行（15.5%）与产品代码同进程、同程序集、同编译单元。 |
| **根因** | 自检从"验证产品"演化成"产品为自检开洞"。`InnerWriteForTest` 这类 `static` 属性没有 `#if` / 访问闸门，生产路径里只要有人写错就是静默行为变更。 |
| **影响面** | ①自检**反过来限制了产品重构**：改任何签名都要同时改 558 个钩子，这才是 `QbarWindow`/`GestureService` 没人敢动的真实原因。<br>②`LaunchInterceptForTest` 若因异常未复位（当前 selftest 有 `finally`，但**没有**进程级兜底），同进程后续所有"切换窗口"都变成空操作。<br>③exe 体积与启动 JIT 面。 |
| **最小修复（按投入排序）** | ①（1 小时，零风险）给所有 `static` 测试钩子加一道写闸：`if (!AppPaths.DataDirIsSelfTest && !DiagEnabled) return;`——只允许 `--selftest` 进程写。②（半天）csproj 把 `IncludeDiagnostics` 默认改成 `false`，`CodeAnalysis`/CI 用 `-p:IncludeDiagnostics=true` 跑自检。这一步会**立刻**暴露所有"产品代码直接引用 SelfTest 成员"的耦合点（编译期一次性列清）。③（按需）把 `ForTest` 成员逐步替换为"测试用 `InternalsVisibleTo` + 独立 `InputPlus.Tests` 项目"。 |
| **回归风险** | ②会让 `dist/*.ps1` 里的 `--selftest` 在裁过的 exe 上失效 —— 必须同时改发布脚本传 `-p:IncludeDiagnostics=true`，或在发版产物里保留自检。 |
| **验证方式** | ①写闸：`dotnet build` 后跑一次正常启动，在 UI 里切换窗口，确认 `LaunchInterceptForTest` 为 null（日志或 `--hwtest` 断言）。②`-p:IncludeDiagnostics=false` 构建必须 0 error；若报错，报错清单就是耦合点清单。 |

### P1-3 · 空 `catch { }` **377 处**：数量不是主要问题，**没有闸门** + 已确认 2 处造成错行为才是

| 项 | 内容 |
|---|---|
| **复算口径** | `grep -rn "catch\s*{" --include=*.cs \| wc -l` → **733**（所有裸 catch，含多行块）；其中 `catch { }`（连注释都没有）→ **377**；`catch (Exception` → **1103**；`CoreLog.Swallow` → **517**；`catch (Exception)`（连变量都没有，必吞）→ **14**。<br>与 `CODE-REVIEW-2026-10-22.md` §三 P1-1 的"87 处空 catch"**不同口径**（那次只数单行 `catch { }`），不能直接比大小；同一口径下本次没做历史基线，**不做"增长"断言**。<br>分布（Top）：`Core/Windows` 68、`Core/Input` 62、`Core/Qbar` 56、`Core/Text` 46、`UI/Windows` 39、`Core/FileDialog` 39。 |
| **好消息（核过，不是问题）** | 抽查了看起来最危险的两块：<br>· `Core/Qbar/QbarIndex.cs` 28 处 catch，**25 处**走 `CoreLog.Swallow` 或带节流 WARN，剩下的 `:925 catch { continue; }`（枚举单条目失败）、`:1566`/`:1578`（判驱动器根）都是逐条目容错，**正确**。<br>· `UI/AppHost.*` 的裸 catch 绝大多数是清理路径（`_hookHost?.Kill()`、`_hostPipeCts?.Cancel()`、`SingleInstance.Release()`、dying dispatcher 上的 `BeginInvoke`），**失败确实无需处理**。<br>→ 结论：**377 这个数字本身不是问题**，问题是没有机制阻止它继续增长。 |
| **已确认造成错行为的一处** | `UI/Windows/GestureMenuWindow.Cascade.cs:671` —— `IsOverExpandButton(row, screen)`（`:658`）整个实现体在 `try/catch (Exception ex) { Swallow(...) }` 里，而 `row` 是 `ListBoxItem?`（`:594`、`:613` 两处调用传入可空值，这也是 **2 条 CS8604 警告的来源**）。`row` 为 null 时 `row.PointFromScreen` 抛 NRE → 被吞 → 返回 false。后果：**快速点击"展开"箭头会执行那一项的默认动作，而不是展开子菜单**（用户描述成"点箭头有时候直接跑了"）。<br>**最小修复**：`IsOverExpandButton` 首行加 `if (row == null) return false;`（1 行），或把两个调用点的 `out ListBoxItem? row` 改成 `out ListBoxItem row` 并在 `TryEntryAt` 里保证非空。 |
| **第二处（会造成"设置改了没生效"）** | `UI/AppHost.cs:207`、`:352` —— `try { SettingsStore.RequestSave(settings); } catch { }`。`RequestSave` 内会 `new System.Threading.Timer(...)` 与 `_debounce.Change(...)`，在退出/关闭阶段可抛 `ObjectDisposedException`。被吞之后**这次设置改动就不存在了**，而用户在界面上明明改了 —— 与 `DATA-LOSS-POSTMORTEM-2026-11-17.md` 属同一类"无声的数据丢失"。<br>**最小修复**：改成 `catch (Exception ex) { CoreLog.Error("请求保存设置失败", ex); }` + 界面提示一次；或让 `RequestSave` 自身不抛（内部 try 包住定时器创建，失败时退回同步 `Save`）。 |
| **最小治理策略** | 不要一次清 377 处。只做一条**增量闸门**：新增自检扫源码统计"无注释、无日志的 `catch { }`"数量，固定为当前值并只允许下降（2026-10-22 报告提过，未落地）。再按上面两处逐个修。 |
| **回归风险** | 低。 |
| **验证方式** | 自检 `TestNoNewSilentCatch`；数量从 377 起步，每次 PR 只准减。 |

### P1-4 · Win32 声明重复 10 组、483 个 `DllImport` / 0 个 `LibraryImport`；`SetLastError` 属性不一致已造成 P0-2

| 项 | 内容 |
|---|---|
| **重复清单（`static extern` 同名同签名）** | `SetWindowPos` **6** 份（`Core/Interop/NativeMethods.cs:375`、`Core/FileDialog/DialogNative.cs:156`、`Core/HoldDrag/DragTarget.cs:81`、`Core/Windows/ShellOverlay.cs:213`、`Modules/HoldDrag/Platform/Native.cs:748`、`UI/Windows/GestureOverlayWindow.xaml.cs:642`）<br>`GetCursorPos` **4**、`GetWindowRect` **4**、`SetForegroundWindow` **4**、`OpenProcess` **4**（其中 `NativeMethods.cs` 内部就有 2 份：`:516` 用 `uint`、`:776` 用 `int`）<br>`GetClassNameW` **3**、`EnumWindows` **3**、`PostMessage` **3**、`SendMessageTimeoutW` **2**、`GetWindowLong` **2**、`SetLayeredWindowAttributes` **2**、`DestroyIcon`/`DeleteObject`/`DeleteDC`/`SelectObject`/`CreateCompatibleDC` 各 **2** |
| **已经造成的缺陷** | `SetWindowPos`：`NativeMethods.cs:374` **无** `SetLastError=true`，`Modules/HoldDrag/Platform/Native.cs:747` **有**。`SendMessageTimeoutW`：`NativeMethods.cs:784` **无**，`Platform/Native.cs:1017` **有** → 直接导致 P0-2。<br>`OpenProcess`：`NativeMethods.cs:516` 用 `uint dwDesiredAccess`、`:776` 用 `int access` —— 两份都有人调，`PROCESS_QUERY_LIMITED_INFORMATION (0x1000)` 在两份里都安全，但这是纯粹的复制失控。 |
| **影响面** | 每加一个新 P/Invoke，作者会就近复制当前文件里那一份；属性不一致 → 错误码读到垃圾；`CharSet` 不一致 → 中文路径/窗口类名在某些调用点变成 `?`。 |
| **最小修复** | ①（半小时，零风险）把上面 10 组统一收敛到 `Core/Interop/NativeMethods.cs`，其余位置改成 `using static` 或直接删除私有副本；`Platform/Native.cs` 保留（它是上游 AltDrag 的移植边界，删了回归面大），但**必须**与 `NativeMethods.cs` 逐属性对齐 —— 用一条自检做：反射扫描两个类型的 `DllImportAttribute`，同名函数的 `SetLastError`/`CharSet`/`EntryPoint` 不一致就 FAIL。②新代码一律 `[LibraryImport]`（源生成，编译期就能发现签名错）。 |
| **回归风险** | 低-中（`Platform/Native.cs` 是独立模块，改动只限"加属性"，不动签名）。 |
| **验证方式** | 新自检 `TestPInvokeAttributesConsistent`（纯反射，不跑任何 Win32）+ `dotnet build` 0 warning。 |

---

## 三、P2 中优先缺陷

### P2-1 · 手势采样环：跨笔残留 **1 个**陈旧采样点（概率低，但后果是"这一笔形状莫名歪掉"）

| 项 | 内容 |
|---|---|
| **位置** | `src/InputPlus/UI/GestureService.cs:2042`（`if (Volatile.Read(ref _active)) BackfillAndPush(x, y);`）、`:2127-2143`、`:1256`（起笔时 `_moveRead = Volatile.Read(ref _moveWrite)`） |
| **现象** | 起笔 B 时把 `_moveRead` 追平到 `_moveWrite`，将上一笔的残留点全部丢弃。但如果钩子线程此刻**正卡在** `BackfillAndPush` 里（已通过 `_active` 判断），它随后写入的那 1 个点是**上一笔末尾**的位置；界面线程下一拍 `DrainMoveSamples` 会把它当成笔 B 的第 2 个点收进去（`GestureService.cs:2199` 的 2px 门限只跟 `last` 比，`last` 是笔 B 的起点，距离通常远大于 2px，直接通过）。 |
| **根因** | 写序号 `_moveWrite` 的递增与"哪一笔"没有绑定；起笔时只清读游标，没有给写侧打代号（generation）。 |
| **影响面** | 需要用户在上一笔松手后 **< 数微秒** 内按下一次（同一次鼠标 up→down 之间），实际概率极低；但一旦发生，形状的第一个点是错的，模板匹配直接判未识别 —— 属于"偶发、复现不了"那一类。 |
| **最小修复** | 给写侧加代号：`private int _moveGen;`，起笔时 `Interlocked.Increment(ref _moveGen)`；`PushMoveSample` 前先读一次代号记在局部，写完序号后再核一次，不一致就丢弃（或在 `BackfillAndPush` 入口把代号与 `_moveGen` 比对，不一致直接 return）。3~5 行。 |
| **回归风险** | 极低（只多一次 `Volatile.Read`，且只在起笔时变）。 |
| **验证方式** | 自检：直接调 `BackfillAndPush` 与 `DrainMoveSamples` 复现该交错（用 `ManualResetEventSlim` 卡住钩子线程那一侧），断言笔 B 的 `_points[1] != 陈旧点`。**目前无覆盖**（`SelfTest` 里没有采样环用例）。 |

> 另注（同一处，低优先）：`_moveWrite` 是 `int` 且单调递增，写满 2³¹ 次会翻转到负数，`w - read > MoveRingCap - 1` 的判定随即失效。按"只在 `_active` 时写"的口径，1000Hz 鼠标**连续画**约 24 天才会触发。建议顺手改成 `long`。

### P2-2 · `GestureService.Attach()` 非幂等（当前只调一次，是"靠约定"而不是"靠结构"）

| 项 | 内容 |
|---|---|
| **位置** | `src/InputPlus/UI/GestureService.cs:470`（`Attach()` 入口）、`:512`（`_gestureHook.MouseMoveEvent += OnMouseMoveSample;`），对比 `:435`（`TryShareEngineMouseHook` 里**有**先 `-=` 再 `+=`） |
| **现象** | `Attach()` 先 `_ownsHook = false` 再可能 `= true`，然后无条件 `+=` 四个事件，**没有**先退订。若被调用两次，每次点击会走两遍 `OnButton` → 手势动作执行两遍 / 补发两次点击。 |
| **根因** | 当前唯一调用点是 `UI/AppHost.cs:165`，靠"只调一次"的约定保证正确；`TryShareEngineMouseHook` 的写法说明作者知道要退订，但 `Attach` 忘了。 |
| **影响面** | 现在无 bug。但这是**下一个**"挂起恢复后重新 Attach"需求的定时炸弹，而且症状（动作执行两遍）与已知的"补发丢一次"缺陷长得一样，排查会走弯路。 |
| **最小修复** | 在 `Attach()` 的订阅块前加 4 行 `-=`（与 `:432-435` 完全同构），或将订阅集中到私有 `Subscribe(KeyboardHook hook)` 与 `Unsubscribe(KeyboardHook hook)` 两个方法，`Attach` 与 `TryShareEngineMouseHook` 都只调这两个。 |
| **回归风险** | 零。 |
| **验证方式** | 自检：连续 `Attach()` 两次，断言 `_gestureHook` 的 `GestureButtonEvent` 委托链长度 == 1（可加 `internal` 只读属性，或用 `GetInvocationList()` 反射）。 |

### P2-3 · UI 线程上的同步 IO（仍未清完）

| 项 | 内容 |
|---|---|
| **位置（已实测确认在 UI 线程路径上）** | ①`Core/Icons/IconCache.cs:675` `new MemoryStream(File.ReadAllBytes(path))` —— 结果列表每次滚动到新行都会走；`.svg` 更大。<br>②`Core/Icons/ShellIcons.cs:800` `SHGetFileInfo(...)` —— 同步 Shell 调用，网络路径/离线共享上可达**秒级**（Shell 默认超时）。<br>③`Core/Settings/SettingsStore.cs:520` 起的同步 `Save()`（AES + 3 次磁盘操作），由 `UI/Views/BackupView.xaml.cs:231`、`:254` 在界面线程直接调用。<br>④`UI/Windows/RestoreWindow.xaml.cs:152` `SyncService.ListLocal()` —— `LoadAsync()` 里**没有** try/catch 包这一段。 |
| **为什么这四条比别的更值得修** | ②的失败形态是"Qbar 卡住 2~3 秒然后恢复"，用户描述成"输入法/你的软件卡了"，日志里什么都没有（`SHGetFileInfo` 失败不抛异常，只是慢）。④的失败形态是**进程消失**：`LoadAsync` 由 `async void OnCloudTab/OnLocalTab/OnRefresh`（`:45`/`:53`/`:68`）驱动，`ListLocal()` 抛 `IOException`（目录在网盘、被占用、被删）→ 异常逃出 `async void` → `DispatcherUnhandledException`。 |
| **最小修复** | ②：`SHGetFileInfo` 加 `SHGFI_USEFILEATTRIBUTES` 快路径（按扩展名出图标，不走网络），或在第一次遇到 UNC/网络路径时直接用扩展名图标。<br>④：`RestoreWindow.LoadAsync` 把 `LoadLocalRows()` 包进 `try { … } catch (Exception ex) { StatusText.Text = Loc.T("读取本地备份失败：") + ex.Message; }`（与 `:124` 的云端分支对齐）。5 行。 |
| **回归风险** | ②低（图标会退化成"按类型"而不是"按文件"）；④零。 |
| **验证方式** | ②把 Qbar 指向一个离线网络共享目录，看展开耗时是否从秒级降到 10ms 级。④把 `InputPlus Back` 目录改名后打开"恢复"页，确认是状态栏报错而不是闪退。 |

### P2-4 · `DispatcherTimer` 187 处 / `Thread.Sleep` 267 处：**常驻**与**钩子线程**两类没有结构性约束

| 项 | 内容 |
|---|---|
| **实测** | `DispatcherTimer` **187**；`Thread.Sleep` **267**（其中 `UI/` 目录 20 处）。 |
| **好消息（已核实无问题）** | `UI/Windows/QbarWindow.xaml.cs:1479` 的 `GlassLoop` 是**裸后台线程**，每个 `continue` 路径都有 `Sleep(25/30/33)` 兜底，`try/catch` 外循环兜底，不会忙转也不会让进程崩 —— 这段写得比多数同类代码好。<br>`UI/GestureService.cs:877-892` 的 `Thread.Sleep(160)` 在 `ThreadPool.QueueUserWorkItem` 里（`:865`），**不在钩子回调里** —— 作者专门为此写了注释（`:862-864`），是正确做法。 |
| **需要约束的** | "常驻定时器"与"在钩子线程里 Sleep"这两件事现在**没有任何机制阻止**新代码写出来。上一轮 P0-1（20ms 常驻定时器）就是这样产生的。 |
| **最小修复** | 加两条自检（静态扫描源码，不跑运行期）：<br>①`HookProc` / `LowLevelProc` / `*HookCallback` 方法体内出现 `Thread.Sleep` / `Monitor.Enter` / `lock (` / `Dispatcher.Invoke(` → FAIL。<br>②`DispatcherTimer` 的 `Interval` < 100ms 且字段声明为 `static`/实例常驻 → 报警（白名单显式列出）。 |
| **验证方式** | 两条自检就位后，故意往 `OnButton` 里插一句 `Thread.Sleep(1)`，自检必须 FAIL。 |

### P2-5 · `SelfTest` 与产品代码的耦合已达 15.5%，且自检**不做**运行期隔离

| 项 | 内容 |
|---|---|
| **实测** | `SelfTest*.cs` **29,697 行 / 49 文件**，产品 C# **191,930 行 / 446 文件** → 15.5%。<br>历史包袱仍在：2026-10-22 报告里 `SelfTest.cs` 单体 6,418 行，现在 `SelfTest.cs` 是 **824 行**（拆开了，是进步），但**总数从 6,418 涨到 29,697**（+4.6 倍）。 |
| **为什么值得单列** | 15.5% 的自检代码与产品同进程、同程序集，是 P1-2 的根因；而且它让"产品行数"这个指标失去意义（4493 行的 QbarWindow 里有多少是为自检加的？无法回答）。 |
| **最小修复** | 不建议拆项目（回归面太大）。只做一件事：在 `SelfTest.cs` 入口加一条断言，扫描 `Assembly.GetExecutingAssembly()` 里所有 `*ForTest`/`*ForRender` 成员的**写入点**是否都在 `SelfTest*.cs` 里（用 Roslyn 分析器，或退化成 grep 自检）。这条能防止"生产代码调用测试钩子"这种最坏情况。 |
| **验证方式** | 故意在产品代码里写 `WindowBindingService.LaunchInterceptForTest = _ => true;`，自检必须 FAIL。 |

### P2-6 · 诊断文案会主动误导排查方向

| 项 | 内容 |
|---|---|
| **位置** | `Modules/HoldDrag/Core/AltDragSink.cs:1532`（"目标窗口连续 3 帧等不到 WM_SYNCPAINT" —— 见 P0-3，正常窗口也会打）；`Core/Input/InputSender.cs:355-358`（"目标窗口拒绝输入（UIPI 拦截，错误 5）" —— 依赖 P0-2 那个垃圾 LastError 分支，见下） |
| **现象** | 日志里写了一个**具体的、看起来可行动的**原因，但那个原因可能是错的。 |
| **根因** | 用"返回 0"或"错误码 5"当作单点判据，而这两个信号都有多个来源。 |
| **影响面** | 这是"用户报不上来、我们也复现不了"的放大器：用户把日志发过来，日志把人带向错误方向，比没有日志更贵。 |
| **最小修复** | 给这两条日志加上"证据不够"的措辞与补充字段：`"（WM_SYNCPAINT 超时 1460）"` / `"（LastError=5；也可能是上一次调用的残留，见 NativeMethods.SendMessageTimeoutW 的 SetLastError）"`。修完 P0-2/P0-3 后自然正确。 |
| **回归风险** | 零。 |

---

## 四、结构性重构建议（按「改动成本 vs 收益」排序）

| # | 建议 | 改动成本 | 收益（可量化） | 风险 |
|---|---|---|---|---|
| **R1** | **统一 P/Invoke 到 `NativeMethods` + 属性一致性自检**（P1-4） | 0.5~1 人日 | 10 组重复 → 1 组；消除"属性不一致"这一整类缺陷（已造成 1 个 P0）；新 P/Invoke 有唯一正确去处 | 低 |
| **R2** | **`#nullable disable` 收敛到 `QbarWindow.xaml.cs` 头部一行**（P1-1 第 1 步） | 2 小时 | Release 警告 104 → **0**，恢复警告的信号价值；后面任何新警告都是真问题 | **零** |
| **R3** | **`IncludeDiagnostics` 默认改 false**（P1-2 第 2 步） | 半天 + 发布脚本调整 | 编译期一次性列出全部"产品→自检"耦合点；exe 减重；自检代码不再能被用户触发 | 中（发版脚本要同步） |
| **R4** | **裸 `catch` 数量闸门自检**（P1-3） | 半天 | 377 → 只减不增；把"静默失败"变成可追责的指标 | 低 |
| **R5** | **`QbarWindow` 拆 4 个 partial**（P1-1 第 2 步） | 3~5 人日 | 4493 → 每个 ≤ 1200 行；`Qbar` 相关改动的影响面可评估 | 中（需 `--render` 逐页比对） |
| **R6** | **`SelfTest` 拆独立项目 + `InternalsVisibleTo`** | 5~8 人日 | 产品/自检物理隔离；558 个测试钩子可逐步删除 | 高（回归面覆盖所有自检） |
| **R7** | **钩子回调白名单静态检查**（P2-4） | 1 人日 | 结构性阻止"钩子线程里 Sleep/等锁"再次发生 | 低 |

**不建议做的**（避免过度工程）：
- 给 `GestureService` / `AltDragSink` 引入 DI 容器或事件总线 —— 这两处的锁与状态机是**有意**贴着 Win32 语义写的，解耦会破坏"钩子回调里绝不等锁"的既有保证。
- 把 267 处 `Thread.Sleep` 全换成 `Task.Delay` —— 钩子线程与裸线程上用 `Task.Delay` 是错的（无同步上下文、要额外线程），现状是对的。
- 重写 `ipglass` / `iphook` 的内存模型 —— 本轮 K1‑K4、L1‑L5 的 Rust 改动我逐条看过，`WAKE` 用 `AtomicIsize` + `compare_exchange` 收多余句柄、`render` 的 `idle_ticks` 闸、`ensure_duplication` 的"先收齐再试"都是正确写法，没有问题。

---

## 五、逐项研判表（有 / 无 + 证据）

> 这张表是给下次审查省时间的：**"无"的那些不用再查**。

| # | 猎区 | 结论 | 证据 / 说明 |
|---|---|---|---|
| 1a | 无锁环缓冲：可见性 | **无问题** | `GestureService.cs:2108` `Volatile.Write`（release）+ `:2184` `Volatile.Read`（acquire），经典 SPSC 正确配对；`:2190` 用 `Cap-1` 而不用 `Cap`，专门避开了"读者读生产者正在写的那个槽位"的撕裂窗口 —— 注释里写明了理由，是对的。 |
| 1b | 无锁环缓冲：**跨笔残留** | **有（低概率）** | 见 P2-1。 |
| 1c | 无锁环缓冲：`int` 溢出 | **有（24 天后）** | 见 P2-1 末注。 |
| 1d | `Monitor.TryEnter(_gate, 20)` 遗漏路径 | **无问题** | `GestureService.cs:927` 是**唯一**带超时的锁点，`:938` `finally { Monitor.Exit }` 配对；`:1238` 明确把"最长 90ms 的 UIA 查询"放在 lock **外**。全仓 `Monitor.TryEnter(…, timeout)` 仅 4 处，另 3 处（`AltDragSink.cs:2002/2106`、`QbarWindow.xaml.cs:2261`）都在钩子/渲染线程且语义正确。 |
| 1e | `SettingsStore`「界面线程序列化 + 后台落盘」契约绕过点 | **有（1 处，低危）** | `SettingsStore.cs:409-423` `RequestSave` → 定时器回调里读 `Marshal`；`Marshal` 为 null（`UI/AppHost.cs:82` 之前）时 `SaveDeferredNow()` 会在**定时器线程**上序列化活对象图（`:446`）。启动早期唯一的调用点是 `App.xaml.cs:894`，此时没有 UI 并发改集合，所以当前无害。**修法**：`RequestSave` 里 `Marshal == null` 时直接同步 `Save()`，不要 `Serialize` 活对象。 |
| 1f | `QbarIndex` 静态单 writer 假设 | **无问题** | `QbarIndex.cs:98-99` 有 `Gate` + `WriteGate` 两把锁，写路径（`WriteGate`）与读路径分离；`:150` `_commitBlockedUntil` 有失败熔断。**但**：~60 个可变 `static` 字段集中在 `static class` 里（全仓 253 个 `static class`），跨进程不可能、跨线程靠锁，属可接受。 |
| 1g | `AsyncWindowPos` / `SendMessageTimeout` 重入与死锁 | **有（1 处）** | 见 P0-3。`:1526` 是全仓**唯一**不带 `SMTO_ABORTIFHUNG` 的 `SendMessageTimeout` 调用 —— 其余 8 处全部带，说明这是遗漏而非有意。 |
| 1h | `event` 订阅未退订（长命持短命） | **无问题** | UI 里 5 处 `_host.*+=` 全部有配对 `-=`（`GesturesView:134/133`、`GuideView:53/52,59`、`HelpView:70/69,84`、`MainWindow:70-71/89-90`、`BackupView` 的 `SyncCompleted`）。`SystemEvents` 的两处（`ShellIcons.cs:916` 在 `static` 构造函数、`InputSafety.cs:168/177` 有 `Interlocked.Exchange` 幂等闸）都是"进程级只订阅一次"，无泄漏。 |
| 2a | `IDisposable` / GDI 句柄 | **无问题（核过全部 12 个创建点）** | `OsdBandSurface.cs:233/250/258` 与 `:303/304/310` 配对（含 `SelectObject` 还原旧位图）；`IconCache.cs:718-739` 同时 `DestroyIcon` 大图**和**小图（注释说明这是修过的泄漏）；`ShellIcons.cs:761-773` `CreateBitmapSourceFromHBitmap` + `finally DeleteObject`；`WindowChrome.cs:287-288` `SetWindowRgn` 成功后**不** `DeleteObject`（所有权转移），失败才删 —— 这是最容易写错的一处，写对了。 |
| 2b | `DllImport` 未用 `SafeHandle` | **有（设计层面，不改）** | 483 个 `DllImport` 全部用 `IntPtr`/`nint`。`OsdBandSurface`（HICON/HBITMAP/HDC 组合）、`KeyboardHook`（HHOOK）是少数长期持句柄的地方，都有显式 `Dispose`。改 `SafeHandle` 收益低于风险（`SetWindowsHookEx` 的句柄必须在**安装它的线程**上 `Unhook`，`SafeHandle` 终结器会在错误线程上跑）。**明确不建议改**。 |
| 2c | 单文件自解压原生 dll 的句柄生命周期 | **未覆盖（本次未查）** | 需先确认解压释放路径在哪个模块（`Core/Glass/`、`Core/Input/NativeHook.cs` 里有加载逻辑），留给架构审查。 |
| 3a | `SetLastError=true` 缺失 | **有（已造成 P0-2）** | 见 P0-2 / P1-4。全仓 483 个声明里只有约 180 个带该属性。**高危补充**：`Core/FileDialog/DialogNative.cs:164` 的 `SendMessageTimeoutW` 也缺 —— 它的 3 个调用点目前都不读 LastError，暂无害。 |
| 3b | `CharSet` / `StructLayout` / `Pack` 不一致 | **无证据（未逐一比对 483 个）** | 抽查了 `WINDOWPLACEMENT`（`Platform/Native.cs:745` 带 `[In]`）、`MOUSEMOVEPOINT`（`NativeMethods.cs` 新增，`Marshal.SizeOf<MOUSEMOVEPOINT>()` 传参正确，`GetMouseMovePointsEx` 的 `cbSize` 语义满足）、`INPUT`（`InputSize` 常量 + `Marshal.SizeOf` 双口径一致）。→ **需实测**：`--hwtest` 跑一遍 `SendInput` 路径，确认未出现 `ERROR_INVALID_PARAMETER (87)`。 |
| 3c | `bool` 封送 | **无问题** | 默认封送即 `UnmanagedType.Bool`（4 字节 `BOOL`），与 Win32 一致；无需 `[MarshalAs]`。`SetWindowPos`/`SetForegroundWindow`/`SetThreadDesktop` 等返回值都是 `bool`，正确。 |
| 3d | x64 指针宽度 / `GetWindowLongPtr` 32-64 分支 | **无问题** | 全仓 `GetWindowLongPtr` 有正确实现（`DialogNative.cs:143-153`、`Platform/Native.cs:1032-1055` 都做了 `IntPtr.Size == 8` 分支）。声明为 `int` 的 `GetWindowLong` 只用于 `GWL_EXSTYLE`/`GWL_STYLE`（32 位字段）—— 抽查 `OverlayWindowStyle.cs:36`、`WindowService.cs:470/491`、`QbarWindow.xaml.cs:1835`（用 `-20` = `GWL_EXSTYLE`）、`WindowPickerWindow.xaml.cs:145`，**全部**是 style 字段，**没有**一处用于 `GWLP_WNDPROC`/`GWLP_HINSTANCE`。 |
| 4a | `catch (Exception` 无日志 | **多数已留痕** | 1103 处 `catch (Exception`，其中 517 处调 `CoreLog.Swallow`；其余多数 `CoreLog.Warn/Error` 或 `Notify`。真正"连变量都不留"的只有 **14** 处。风险集中在 **377 处裸 `catch { }`**（P1-3）。 |
| 4b | 把异常当控制流 | **有几处，均无害** | `QbarSettingsView.xaml.cs:800-801`（`ExportImport.Parse` 抛异常→返回 false，是解析器的既定契约）、`:3170-3171`（`new Regex(pattern)` 抛 `ArgumentException` 做正则校验）—— 都是标准做法。 |
| 4c | `async void` | **16 处，全部是 `RoutedEventArgs` 事件处理器** | 按 WPF 惯例这是唯一正确写法。**但** `UI/Windows/RestoreWindow.xaml.cs:45/53/68` 的 `LoadAsync()` 缺 try/catch 覆盖 `LoadLocalRows()`（`:152`），异常会逃出去 —— 见 P2-3④。其余（`BackupView:426/434/515/526/536`、`MacrosView:573`、`AboutView:248/483`、`QbarSettingsView:1892`、`QbarWindow:2961`）都在 `try` 内或有上层兜底。 |
| 4d | `.Result` / `.Wait()` 在 UI 线程 | **有 1 处需确认，其余安全** | `Core/Text/UiaSelectionReader.cs:83` `req.Done.Wait(timeoutMs)` —— 调用点 `GestureService.cs:1238` 的注释明确说它"最长等 90ms、**在 lock 外面**"，方向是对的，但**是否在 UI 线程上调用需要实测**（`grep` 无法判定）。**需实测**：`--selftest` 加断言 `!Dispatcher.CheckAccess()` 或直接在该处打日志记录 `Thread.CurrentThread.ManagedThreadId == 主线程 id`。<br>其余：`AppHost.Settings.cs:95` `op.Task.Result`（已有超时）、`SyncService.cs:1516` `task.IsCompletedSuccessfully ? task.Result : …`（正确）、`ShellIcons.cs:212` `completion.Tcs.Task.Result`（在后台取图任务里，见 `:176` 的 continuation）。 |
| 5 | 可空性 104 条的真实风险 | **几乎全是标注缺失，真正会 NRE 的 0 条** | 52 条唯一警告：**42 条在 `QbarWindow.xaml.cs`**（反编译产物，见 P1-1）。逐类核过：<br>· 38×CS8600 全是"`FirstOrDefault` 结果赋给非空变量后**紧接着**判 null"（如 `QbarWindow.cs:2302` → `:2303 if (qbarFilter != null)`）或"`bool flag = x != null` 后编译器不认这个收窄"（`:3755`/`:3758`）—— **不是 bug**。<br>· `QbarWindow.cs:4420` `TextPromptWindow.Ask(...)` 返回 `string?` → 下一行 `IsNullOrWhiteSpace` —— **安全**。<br>· `QbarSettingsView.xaml.cs:1641` `LiquidPresets.For(key)` —— 实现 `LiquidPresets.cs:72-77` 有 `_ => Regular` 兜底，**永不返回 null**，纯标注问题。<br>· 3×CS8625 `MenuPaintDiag.cs:104/217/679` —— 给 `[DllImport]` 的 `string` 参数传 `null`，运行期正确。<br>· 1×CS4014 `QbarWindow.cs:3235` —— `Dispatcher.BeginInvoke` 未 await，**这是有意的**（fire-and-forget 到 UI 线程）。<br>**最小修复集**：只在 `QbarWindow.xaml.cs` 头部加 `#nullable disable`（1 行），或逐个补 `?`（52 处，半小时）。**不要**为这 52 条改任何运行时逻辑。 |
| 6a | 重复：路径规范化 | **无问题（已收敛）** | 唯一实现 `ShellIcons.NormalizePath`（`ShellIcons.cs:243`），6 个调用点全部走它（`IconCache.cs:546/622`、`ShellIcons.cs:137/149/188/316`、`QbarWindow.cs:219/236`）。**这是全仓做得最好的一处抽象**。 |
| 6b | 重复：Win32 声明 | **有（10 组）** | 见 P1-4。 |
| 6c | 重复：设置保存 / JSON 读写 | **有 2 份，危害低** | `SettingsStore.SerializeLocked` 与 `SyncService` 的备份序列化各走一遍（`CODE-REVIEW-2026-10-22.md` §五 #6 提过，未合并）。目前两处口径一致，**暂不动**。 |
| 6d | 重复：图标获取 | **有 3 条路径，但已明确分层** | `IconCache`（缓存 + `ExtractIconEx` 兜底）/ `ShellIcons`（`SHGetFileInfo` + `SHGetImageList`）/ `SvgBatch`（SVG）。`IconCache.cs:76-77` 有注释说明分工。**无问题**。 |
| 6e | **最该合并的 3 处** | — | ①Win32 声明（P1-4，10 组）；②设置序列化 + 加密（2 份，`SettingsStore` / `SyncService`）；③浮层样式（`CODE-REVIEW-2026-10-22.md` §五 #3，`OsdWindow`/`ToastWindow`/`RecordingHud`/`QbarWindow` 各一套）—— 第 3 条属 UI 范畴，见 `01-ui-ux.md`。 |
| 7a | 死代码：`FolderPeek.cs` / `WheelGestureSession.cs` 残留引用 | **无（可安全提交删除）** | `git status` 显示两者为 `D `（已暂存删除）。全仓 `grep -rn "FolderPeek\|WheelGestureSession"` 只命中 `SelfTest.MiddleMenu.cs:840` 的 `win.OpenFolderPeekForRender(0)` 与 `GestureMenuWindow.Cascade.cs:1288` 的同名方法 —— **那是 `GestureMenuWindow` 的渲染入口，与已删文件无关**。结论：**零残留引用**。另外 `Core/Native.cs` 也是 `D `（已删），未发现残留。 |
| 7b | 注释掉的大段代码 | **无** | `grep -rn "^\s*//\s*\(if \|for \|var \|return \|public \|private \)"` → **0 命中**。 |
| 7c | `#if` 分支 | **仅 4 处，均合理** | `App.xaml.cs:553/1016/1030`（`NO_DIAGNOSTICS`，配合 `IncludeDiagnostics`）+ `Core/Security/AesGcmFactory.cs:25`（`NET8_0_OR_GREATER`，为旧 TFM 留的降级路径，当前 TFM 是 `net10.0-windows` 所以恒真 —— 可删，但删了会让回退到 net8 变难）。 |
| 7d | 只在自检里用的生产代码 | **558 处** | 见 P1-2 / P2-5。 |
| 8a | UI 线程同步 IO | **有 4 处** | 见 P2-3。 |
| 8b | 每帧分配 / LINQ 热路径 | **有 1 处值得注意** | `UI/RenderTools.cs` 与 `Core/Icons/IconCache.cs:450` 的 `BitmapFrame.Create` 每次新建编码器（仅取图时，非每帧）。真正的每帧路径 `QbarWindow.GlassLoop`（`:1479`）只用 `GetWindowRect` + 原生调用，**无托管分配**，是干净的。 |
| 8c | 正则未预编译 | **无问题** | `new Regex(` 仅 **3** 处；`RegexOptions.Compiled` / `static readonly Regex` / `GeneratedRegex` 共 **24** 处 —— 比例正确。 |
| 8d | `ToArray()` / `ToList()` 快照 | **118 处，多在 UI 事件与后台任务，不在每帧路径** | 唯一需注意的是 `Core/Macro/MacroRecorder.cs:76` `lock (_gate) { return _events.ToArray(); }` —— 播放时对整段宏一起拍快照，宏长度受录制上限约束，可接受。 |
| 8e | `ObservableCollection` 批量增删未 `DeferRefresh` | **有（9 个集合，0 处 `DeferRefresh`）** | 最典型：`QbarWindow` 结果列表逐条 `Add`（`_items`）、`RestoreWindow._rows.Clear()` + 循环 `Add`（`RestoreWindow.xaml.cs:83/130-142`）。结果列表一次 12~50 条，WPF 会做 12~50 次布局失效 → 展开 Qbar 的首帧抖动。<br>**最小修复**：对**只有** `CollectionViewSource` 绑定且不在生成器里的集合，用 `using (collectionView.DeferRefresh())` 或直接换成 `List<T>` + 一次性 `ItemsSource` 赋值。改 `RestoreWindow` 那一处收益最高（云端 100+ 份备份时会明显）。 |
| 8f | WPF 视觉树过深 / `x:Name` vs `Binding` | **有（1005 vs 245）** | `x:Name` 1005 处 / `{Binding}` 245 处 → 代码后置直接操作控件为主。这是 P1-1（4493 行的 QbarWindow）、P1-2（558 个测试钩子都要能摸到控件）的**共同根源**。属架构层，见 `01-architecture.md`。 |
| 8g | 图片解码未降采样 | **几乎无问题** | `IconCache.cs:381` 与 `:681` 都设了 `DecodePixelWidth = 64`。**唯一漏的**是 `IconCache.cs:728-733`（`ExtractIconEx` 兜底路径）没设 —— 但那条路径源图最大 48×48，影响可忽略。 |
| 9 | 主动补充：会造成"用户报不上来"的模式 | **4 类** | ①**静默 fail-open 的连锁**：`InputSender.InjectionBlocked` 熔断（`InputSender.cs`）→ 手势全放行 → 用户看到"手势忽然不管用了"，日志里只有一行 WARN（`GestureService.cs:910`）。②**自检闸门误判**（P0-1）。③**误导性诊断文案**（P2-6）。④**`async void` 里未捕获的 IO 异常**（P2-3④）→ 进程直接消失（`QbarWindow.cs:1483-1494` 的注释里描述的就是这个形态：事件日志 1026 + 0xe0434352，用户"只看到软件啪一下没了"）。 |

---

## 六、可自动化拦截的规则（分析器 / CI）

按"能落到 CI 里、且不会立刻大面积报警"排序。全部建议以**自检 + Roslyn 分析器**双轨实现（本项目已有 29,697 行自检基建，自检是最低成本的落点）。

| # | 规则 | 实现方式 | 初始化 | 阻挡级别 |
|---|---|---|---|---|
| **A1** | `Release` 构建 **0 警告**（`TreatWarningsAsErrors` 只对 CS86xx 开） | `InputPlus.csproj`: `<WarningsAsErrors>CS8600;CS8602;CS8604;CS8625;CS4014</WarningsAsErrors>` + 先做 R2（`#nullable disable` 局部化） | 需先清掉现有 52 条 | **Error** |
| **A2** | `DllImport` 属性一致性 | 自检反射扫描两个 `Native` 类型的同名导出，`SetLastError`/`CharSet`/`EntryPoint` 必须一致 | 直接可上（现在会 FAIL 2 组，正好是 P0-2 与 `SetWindowPos`） | Error |
| **A3** | 钩子回调体内禁止 `Thread.Sleep` / `lock` / `Dispatcher.Invoke` | Roslyn 分析器：标注 `[HookCallback]`，或按方法名 `OnKeyEvent/OnButton/OnWheel/MouseProc/KeyboardProc` 白名单匹配 | 直接可上（当前 0 违规，是"防回归"而非"清债"） | Error |
| **A4** | 裸 `catch { }` 数量只减不增 | 自检 `TestNoNewSilentCatch`，基线 377 | 直接可上 | Error |
| **A5** | 破坏性测试必须 `DataDirIsSelfTest` | 自检：扫 `SelfTest*.cs` 里出现 `File.WriteAllText(AppPaths.SettingsFile` / `File.Delete` 的方法，其所在方法体必须包含 `DataDirIsSelfTest` 闸门 | 直接可上（现在会 FAIL → 命中 P0-1） | Error |
| **A6** | `SendMessageTimeout` 超时必须用 `GetLastWin32Error()==1460` 判定 | Roslyn 分析器：`SendMessageTimeout*` 调用后 3 行内若把返回值与 `IntPtr.Zero`/`0` 比较 → 报警 | 直接可上（命中 P0-3 与 `TextMirror.cs:159/171`、`BlankHit.cs:303/369` —— 后两处需逐个确认） | Warning |
| **A7** | `async void` 方法体必须有 `try/catch` 覆盖全部 `await` | Roslyn 分析器 | 会命中 `RestoreWindow.LoadAsync` 的调用链（需先修 P2-3④） | Warning |
| **A8** | 生产代码不得引用 `*ForTest` / `*ForRender` 成员 | 自检：反射扫描所有非 `SelfTest*.cs` 的 IL，找出对 `*ForTest` 的调用 | 直接可上（当前 0 违规） | Error |
| **A9** | 新增 `DispatcherTimer` 的 `Interval < 100ms` 需显式白名单 | 自检：正则扫源码 | 直接可上 | Warning |
| **A10** | `ObservableCollection` 循环内 `Add` 超过 10 次 → 建议 `DeferRefresh` | Roslyn 分析器（启发式） | 可选 | Info |
| **A11** | **`ThreadPool` / `Task.Run` / `new Thread` 体内禁止 `foreach` 遍历 `settings.*` 集合**（必须先用 `.ToArray()` 快照） | Roslyn 分析器：匹配"lambda/局部函数作为 `UnsafeQueueUserWorkItem`/`QueueUserWorkItem`/`Task.Run` 参数"的语法树，其体内出现 `foreach (… in <expr>.Gestures/.Keys/.Layers/…)` → 报警 | 直接可上（现在会 FAIL → 命中 §七 Q-3，这是 P0-4 缺陷类的结构性护栏） | Error |
| **A12** | `thread.Join(timeout)` 的结果被忽略时，被放弃的线程必须是**有界**的 | 自检 + 白名单：扫所有 `!.Join(`/`(join` 调用，未检查返回值的方法必须出现在 `LuaRunner`（已加槽）/`KeyboardHook`（自带看门狗）等显式白名单里 | 直接可上（当前 11 处，10 处合理，1 处是 §七 Q-1） | Warning |
| **A13** | 输入/钩子路径禁止往 `%TEMP%` 写**明文用户内容** | 自检：扫 `Path.GetTempPath()` 的写入点，同文件内必须存在显式的诊断开关判定（不能无条件写） | 直接可上（现在会 FAIL → 命中 §七 Q-2） | Error |

**CI 顺序建议**：`A2/A3/A4/A5/A8` 是**纯静态、零运行期依赖**，进 `dotnet build` 的 analyzer 阶段；`A1` 在 R2 之后开；`A6/A7/A9/A10` 先只报不挡，跑一个版本观察噪声。

---

## 七、架构审查移交的三条（缺陷视角复核）

> 来源：`01-architecture.md` 作者移交。三条均已定位到行、给出判定，其中 **Q-3 的定性被修正**（不是"潜在风险"，是**本轮 G1 改动的副作用 + 已存在静默降级路径**）。

### Q-1 · Lua 超时后线程永不停止：`while true do end` 每个核烧满到进程退出 —— **确认 P0**

| 项 | 内容 |
|---|---|
| **位置** | `Core/Scripting/LuaRunner.cs:170-209`（`worker.Join(TimeoutMs)` → `state.Abandon()`）、`:223-229`（`new Script(CoreModules.Preset_HardSandbox \| CoreModules.ErrorHandling)`）、`:622-640`（`Sleep` 检查 `Cancelled`） |
| **复核结论** | 架构审查的判断**成立，且比描述更硬**：<br>① 全仓 `grep -rn "InstructionCountLimit\|Debugger_Force\|InstructionCount"` → **0 命中**。<br>② 我在 `MoonSharp 2.0.0` 的 `MoonSharp.Interpreter.dll` 里做符号扫描：**`InstructionCountLimit` 不存在**、`Debugger_ForceInstructionCount` 不存在 → **架构审查建议的"加上 InstructionCountLimit"这个修法在 2.0.0 上做不到**（该选项是 MoonSharp 更新版本才有的）。可用的是 `Script.AttachDebugger(ILuaDebug)` + `DebuggerAction`（DLL 里确认存在），但调试器钩子有明确开销。<br>③ `state.Abandon()` 只置 `CancellationTokenSource`，只有 `ip.*` API 与 `Sleep` 会检查（`:590`、`:622`）。`while true do end` / `repeat until false` / 纯算术死循环**一次都不调** Lua 侧 API → 永不退出。<br>④ 线程 `IsBackground = true`，所以**不阻塞退出**，但每一个超时脚本**永久多占一个核 100% CPU**，且线程闭包持有 `RunState`（含 `ActionContext`、`Invoke` 委托、`_lines` 队列）→ 对象图也一起泄漏。 |
| **最小修复（不依赖 MoonSharp 版本）** | 加一个**单脚本闸**：`private static readonly SemaphoreSlim Slot = new(1, 1);`<br>· 取不到槽 → 直接返回 `Error = "上一个脚本还没停下来（纯 Lua 死循环无法中断），请重启程序"`；<br>· `worker` 结束时 `Slot.Release()`。<br>效果：最坏情况从"每次 +1 核"降到"**恒定最多 1 核**"，10 行以内，零 API 依赖。<br>**可选加强**（需实测开销）：`script.AttachDebugger(计数版 ILuaDebug)`，每 N 条指令检查一次 `state.Cancelled`，超限返回 `DebuggerAction.Abort`。 |
| **回归风险** | 低。合法脚本仍在 5 秒内跑完；只有"已经在跑死循环"的用户会被拒绝第二次运行（这本来也该拒绝）。 |
| **验证方式** | ①`--selftest` 里跑 `LuaRunner.Run("while true do end")` 两次，断言第二次返回"上一个脚本还没停"且**进程里 `InputPlus.Lua` 线程数 == 1**（`Process.GetCurrentProcess().Threads` 按名字数）。②任务管理器观察超时后 CPU 是否从 100%×N 收敛到 100%×1。 |
| **同类模式排查（架构审查问的第 2 问）** | 全仓 `thread.Join(timeout)` 共 **11 处**，其余 10 处都是"**有界阻塞调用**被放弃"，不会永久烧 CPU：<br>`HookHostLauncher.cs:210`(1500)、`DialogUia.cs:287`、`QuickSwitchFolderProbe.cs:95`(1200)、`ShellIcons.cs:676`、`KeyboardHook.cs:471/1518/1522/1560`、`BrowserPageProbe.cs:94`、`WindowService.cs:911`(3000)、`QbarIndexWatcher.cs:123`、`SuggestionsService.cs:328`。<br>它们会漏一个线程 + 一次 UIA/网络/Shell 调用，但那调用最终会由系统超时返回 —— **唯一的无界项就是 LuaRunner**。另外全仓 `Thread.Abort` / `Thread.Interrupt` **0 处**，没有更糟的写法。 |

### Q-2 · 别名展开把用户前台输入**明文**写进 `%TEMP%`，且在**键盘钩子回调里**做同步文件 IO —— **确认 P1，并升级**

| 项 | 内容 |
|---|---|
| **位置** | ①`Core/Input/HotkeyEngine.Bindings.cs:360-381`（每次**成功展开**都写）<br>②`Core/Input/HotkeyEngine.Bindings.cs:123-138`（触发词删除失败时写）<br>写入 `%TEMP%\clp-snippet-last.txt`，UTF-8 明文，超 256KB 才删 |
| **复核结论（比移交描述更严重的两点）** | **① 写的是"前 64 字 + 后 64 字"，不是"尾巴 64 字"。** `:371-372` 同时记 `前=[mirrorBefore]` 与 `后=[afterTail]`，两段各最长 `SnippetMatcher.MaxBuffer = 64`（`SnippetMatcher.cs:24`）。也就是**用户在前台控件里敲的原文与展开后的正文各留一份**。<br>**② 256KB 上限 = 约 1,700 次展开的完整明文历史**，不是"最后一行"。每次展开约 150 字符（时间戳 + 触发词 + 前后各 64 + 进程名），`256*1024/150 ≈ 1,748`。用户报告"别名没删干净"时打包 `%TEMP%` 发出来 → **整段输入历史外泄**。<br>**③ 这条写入点在键盘钩子回调里。** 调用链：`HotkeyEngine.Triggers.cs:557` `ObserveSnippet(...)` ← `OnKeyEvent`（`KeyEvent` 钩子处理器）→ `:719`/`:731` `ExpandSnippet(...)` → `:360-381` 的 `File.Exists` + `new FileInfo().Length` + `AppendAllText`（open/write/close）= **4 次文件系统调用**，全程在**钩子回调**内。这与本仓自己在 `SmoothScrollService` S1 里立的规矩直接冲突（那一项专门把 `OpenProcess` 从钩子回调挪到线程池，理由就是 ">1ms 就会让鼠标发飘"）。 |
| **最小修复** | ①**把写入挪出钩子**：改成往一个 `ConcurrentQueue<string>` 里 `Enqueue`，由已有的 `_traceFlushTimer`（`KeyboardHook.cs:508` 那种 1 秒 flush 定时器）落到磁盘 —— 或最省事：复用现有的 `CoreLog`（它已经是"后台写 + 常开句柄 + 逐行 flush"）。<br>②**默认不写**：加 `SnippetDebugOn` 同级的显隐开关（现在 `SnippetDebugOn` 只控制 `CoreLog.Info` 那几行，**没有**控制这份明文），默认关；打开时也**只写长度与进程名，不写正文**（"删了几个、组字判定、控件读不读得到"这三条诊断信息足够定位，正文完全不需要）。<br>③**清历史**：把文件名改成 `clp-snippet-diag.txt`，首次运行删掉旧的 `clp-snippet-last.txt`（老用户机器上已经躺着的明文）。 |
| **回归风险** | 低。诊断能力不减（长度 + 进程名 + 组字判定都在）。唯一损失是"屏幕上具体剩下哪几个字"——而这一条已经有 `CoreLog`（加密）与 `TraceSnippetGiveUp` 覆盖。 |
| **验证方式** | ①`--selftest` 里展开一次别名，断言 `%TEMP%\clp-snippet-last.txt` **不存在**（默认关）。②打开诊断后，断言文件里**不含**测试用的正文串。③钩子侧：用 `HookProbe` 打点，确认 `ExpandSnippet` 返回耗时从 ms 级降到 µs 级（`SnippetDebugOn` 路径除外）。 |

### Q-3 · 后台预判线程**遍历活的 `settings.Gestures` 并在后台写 `Pattern`** —— 定性修正：**不是"潜在风险"，是 G1 改动重新引入的 P0-4 缺陷类**

| 项 | 内容 |
|---|---|
| **位置** | `UI/GestureService.cs:2738-2780`（`QueuePreview`：`var settings = Settings();` ← **活对象**，然后 `ThreadPool.UnsafeQueueUserWorkItem`）<br>→ `:2807-2815` `MatchImmediate` → `:3355-3374` `Candidates`：`foreach (var g in settings.Gestures)` + `g.EnsurePattern()`<br>→ `Core/Gestures/GestureModels.cs:132-146` `EnsurePattern()` 写 `Pattern`<br>→ `Core/Settings/AppSettings.cs:1844` `public List<MouseGesture> Gestures` （普通 `List`，非并发集合）<br>→ `UI/GestureService.cs:3888` `private AppSettings Settings() => _host.Settings;`（**活对象**） |
| **定性修正** | 架构审查写的是"写同一个幂等 string，属于潜在风险而不是现网 bug"。**前半句对，后半句要改**：<br>· 单纯写 `Pattern` 确实是幂等、`string` 赋值原子、不会崩 —— 这部分成立。<br>· **但 `Candidates()` 的 `foreach` 遍历的是活的 `List<MouseGesture>`。** 用户在这个后台 worker 跑的同时**增/删/导入手势**（`GestureImport`、`GestureIdentity.RemoveDuplicates` 里的 `RemoveAll`、设置页的删除按钮），`List` 的版本号就变了 → `InvalidOperationException: Collection was modified`。<br>· 该异常被 `UI/GestureService.cs:2750` 的 `catch (Exception ex) { CoreLog.Swallow(ex, "后台手势预判"); }` **吞掉** → 这一轮 `PickStroke` 与 `MatchImmediate` **双双返回 null** → `ApplyImmediate` 不执行 → **`Immediate` 档的手势这一下不触发**。用户看到的是"手势有时候不灵"，日志里只有一条 Swallow 级记录。 |
| **为什么这是本轮改动引入的** | `CODE-REVIEW-2026-10-22.md` §二 **P0-4**：「设置对象图跨线程共享，没有快照边界」。当时的修法是"保存/备份前统一走 `SettingsStore.Snapshot()`"，只覆盖了 `SyncService`。<br>本轮的 **G1**（`OPTIMIZATION-DONE-2026-12-03.md` §一）把预判从界面线程搬到线程池，**新开了一条读活对象图的后台路径**，等于把这个缺陷类原样搬回来了 —— 而且 G1 的兼容性说明第 5 条只论证了"后台不会执行动作"，**没有覆盖"后台读的是活对象"**。这正是"本轮 27 项改动的副作用"里最该抓的一条。 |
| **最小修复（1 行）** | `UI/GestureService.cs:3358` `Candidates()` 里把<br>`foreach (var g in settings.Gestures)`<br>改成<br>`foreach (var g in settings.Gestures.ToArray())`<br>理由：<br>· `Candidates` 是 `private static`，**4 个调用点**（`:2813` `MatchImmediate`、`:3393` `PickStroke`、以及 `Candidates` 自身的其他调用）全部一次性受益；<br>· 分配量：手势条目通常 <50，预判节流后 ≤50 次/秒 → 最多 2,500 元素/秒的 Gen0 分配，可忽略；<br>· 只快照**集合结构**，不改语义，不引入新类型。 |
| **加强修复（可选，与 P0-4 对齐）** | 在 `QueuePreview`（**界面线程**，`:2735` 处）就把候选快照下来，把 `List<MouseGesture>` 传进 worker，而不是把 `AppSettings` 传进去。这样连 `EnsurePattern()` 的后台写入也一并消失（后台只读快照对象）—— 但要改 `PickStroke`/`MatchImmediate` 签名（3 处），属"中等改动"。 |
| **回归风险** | 极低（`ToArray()` 只改遍历方式）。 |
| **验证方式** | **需实测但可自动化**：自检里起一个线程反复 `settings.Gestures.RemoveAll(...)` + `Add(...)`，同时循环调 `GestureService.PickStroke(settings, vk, app, points, opts)` 10,000 次，断言**0 次抛异常**。当前状态下这条自检应当**稳定 FAIL**（这是判定"修好了没有"的硬指标）。 |

---

## 八、附录：本次未覆盖 / 需后续补

1. **自解压原生 dll 的句柄生命周期**（§五 2c）—— 需先定位解压释放路径。
2. **`WINDOWPLACEMENT`/`INPUT`/`DROPFILES` 等结构体的 `Pack` 逐一比对**（§五 3b）—— 建议用 `Marshal.SizeOf` 与原生 `sizeof` 对表的自检，而不是人眼比对 483 个声明。
3. **`UiaSelectionReader.cs:83` 的 `Wait` 是否在 UI 线程**（§五 4d）—— 需实测。
4. **P0-3 需要真机验证**（健康窗口 vs 卡死窗口两种形态）。
5. `docs/MEMORY-ARCH-REVIEW-2026-12-03.md`、`docs/UI-CONSISTENCY-AUDIT-2026-12-03.md` 在审查期间未逐条复核（前者属架构审查范围，后者属 UI 审查范围）。
