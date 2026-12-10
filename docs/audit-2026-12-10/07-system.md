# 07 · 整体成熟度 / 兼容性 / 项目结构（2026-12-10，v1.7.128）

- 对象：`D:\Local AI\git\Input-Plus源代码`，HEAD `90103b9`（tag `v1.7.128`）；**§一/§二 的规模与告警计数测于此提交**（当时的干净基线）。交稿时工作区另有 21 个文件的修复改动（`git diff --stat`，fixer 当日交付，见 §过程说明「修复状态」「B-01」两条）；§四/§七 涉及修复点的行号已按**交稿时工作树**复核，但 fixer 仍在编辑，**引用以文中锚点文本为准**（如"`if (!horizontal && WheelBindingHeld`"），行号只作定位提示
- 口径：只读产品源码；全部数字为本轮实测，命令随表给出；不做上游对账（由其他分报告负责）
- 对照基线：`docs/AUDIT-2026-12-03-ROADMAP.md` 的 42 项与规模表

## 一、结论（五句话，按风险排序）

1. **最严重的不是漏检，是几条"看起来有、实际不跑"的护栏仍在原位**：`--selftest` 在 CI 里挂在 `continue-on-error: true` 的任务上（`build.yml:132`），发布链（`release.yml`）**一次都不跑自检**；自检的 `T()` 没有 try/catch（`SelfTest.cs:981-990`），一个异常吞掉后面全部用例。3,961 条 `Check(` 目前仍然是"要么全绿、要么一片红、红了不拦"。
2. **更新链是 fail-open，且没有回滚**：`expectedSha256` 为空直接跳过校验（`UpdateService.cs:546-557`、`:656-667`）；`--updated` 只用来弹一句"已更新到 x"（`App.xaml.cs:1134-1142`），没有健康校验、没有自动退回；而 `CleanupLeftovers()` 在**新进程刚起来、任何界面都没建**的时候就删掉 `*.old-*.exe`（`App.xaml.cs:1115` → `UpdateService.cs:735-738`）。发一个能启动但坏掉的版本，用户没有退路。
3. **发布链有一个已经上膛的静默降级**：`tools/install-to-myself.ps1:21` 默认取 `dist\InputPlus.exe`，而该文件实测是 **v1.7.96（12-03 22:46）**，部署位是 **v1.7.128**。今天直接跑这个脚本 = 把线上版本倒回 32 个版本之前的 exe，脚本只在 `:52` 打印版本、不做任何断言（**交稿时已修：四层守卫见 §七 B-01**，本条保留为基线记录）。
4. **"外来器官"没有收编，还在长大**：`Modules\HoldDrag` 9,572 行（12-03 为 9,191），自带 `Log`/`Loc`/`AppPaths`/`LanguagePack`/`Native`/`KeysUtil` 六件影子设施，其中 `Loc.Apply` 至今**没有任何生产调用点**；`QbarWindow.xaml.cs` 5,774 行（12-03 为 4,493），ILSpy 标记残留 **102** 处（复测：`grep -rn "//IL_[0-9A-Fa-f]" --include=*.cs src/InputPlus | wc -l`）。54 条可空告警里 42 条出自 `QbarWindow`。
5. **兼容性有真实缺口，不是打磨项**：全仓 `SystemColors` 运行时用量 **0**（唯一一处是注释，`Theme/Controls.xaml:877`）、高对比度无任何分支；`AutomationProperties` 仅 80 处，`QbarWindow.xaml`/`SettingsView.xaml` 为 0；RDP 检测 **0 处**（`SM_REMOTESESSION` 全仓未出现），只有 `--software` 手工逃生口。exe **未签名**（`Get-AuthenticodeSignature` = `NotSigned`）。

## 二、实测基线表（本轮 vs 2026-12-03）

| 指标 | 12-03 | 12-10（本轮） | 趋势 | 测量命令 |
|---|---|---|---|---|
| `.cs` 文件数 | 446 | **466** | 恶化 | `find . -name "*.cs" -not -path "./obj/*" -not -path "./bin/*" \| wc -l` |
| C# 总行数 | 191,930 | **208,591** | 恶化 +8.7% | 逐文件 `wc -l` 累加（466 文件） |
| `SelfTest*.cs` | 29,697 / 49 文件 | **36,703 / 63 文件 = 17.6%** | 恶化 | 同上，按文件名过滤 |
| 业务代码 | — | **171,888 / 403 文件** | — | 同上，排除 `SelfTest*` |
| Release 告警 | 104 报告 / 52 唯一 | **108 报告 / 54 唯一** | 持平略差 | `dotnet build -c Release -p:RuntimeIdentifier=win-x64 --no-incremental`（WPF 对 `*_wpftmp.csproj` 再编一遍，报告数恰为唯一数 2 倍） |
| 告警集中度 | 42 条在 QbarWindow | **42/54 在 `QbarWindow.xaml.cs`（78%）** | 持平 | 同上，按文件分组 |
| `DispatcherTimer` 创建点 | 86 | **66（非自检）／69（含自检）** | 改善 | `grep -rn "new DispatcherTimer" --include=*.cs .` |
| `DispatcherTimer` 引用 | 187 | **190（非自检）／196** | 持平 | `grep -rn "DispatcherTimer" --include=*.cs .` |
| `Thread.Sleep` | 267 | **269（非自检 172／自检 97）** | 持平 | `grep -rn "Thread\.Sleep" --include=*.cs .` |
| `catch { }` | 377 | **394（非自检 321）** | 持平 | `grep -rnP "catch\s*\{\s*\}" --include=*.cs .` |
| `catch (Exception` | 1,103 | **1,182（非自检 1,105）** | 恶化 | `grep -rn "catch (Exception" --include=*.cs .` |
| `DllImport` | 483 | **466** | 持平 | `grep -rn "\[DllImport" --include=*.cs .` |
| `LibraryImport` | 0 | **0** | 持平 | `grep -rn "\[LibraryImport" --include=*.cs .` |
| 同名 Win32 跨文件重复组 | 10 组 | **101 组** | 恶化 | 解析 `[DllImport]+static extern NAME(`，按名聚合、文件数 ≥2 |
| 其中属性不一致（`SetLastError`/`CharSet`） | — | **57 组** | 新增量化 | 同上，比 DllImport 特性串 |
| `GetLastWin32Error()` 依赖点 | — | **33 处 / 18 文件** | 新增量化 | `grep -rln "GetLastWin32Error" --include=*.cs .` |
| 测试钩子侵入 | 558 处 / 93 文件 | **1,669 处 / 95 个非自检文件** | 恶化 | `grep -rn "ForTest\|ForRender" --include=*.cs .` |
| `Core` 引 WPF | 22–30 文件 | **30 / 291 文件（10.3%）** | 持平 | `grep -rl "using System.Windows" --include=*.cs Core/` |
| `en-US.json` 条数 | 4,777 | **4,771 实条**（+2 元数据） | 持平 | Python `json.load` 计数 |
| XAML `loc:T` 唯一键 / 缺译 | 1,182 / 245 | **1,184 / 254（21.5%）** | 恶化 | 正则抽 `loc:T '...'` 去重，与 en-US 键差集 |
| C# 含中文字面量 | "硬编码 86" | **8,168 条 / 394 文件** | 口径不同，见 §4 | Python：剥注释后统计含汉字的字符串字面量 |
| 设置单次加载 | 加载 2 次 | **仍 2 次**（`App.xaml.cs:909`、`:934`） | 持平 | `grep -n "SettingsStore.Load" App.xaml.cs` |
| 版本一致性 | 4 处不一致 | **csproj 3 字段一致；README 不一致** | 改善 | 见 §4 N-06 |
| 磁盘卫生 | 已 ignore | **已 ignore，`git ls-files` 命中 0** | 持平 | `grep -cE "^(artifacts\|dist\|out-test\|ke-work)/"` on `git ls-files` |
| 解决方案 / 测试工程 | 无 `.sln`、无 `tests/` | **仍无** | 持平 | `find . -maxdepth 3 -name "*.sln*"`；`ls tests` |

## 二·补、构建与发布链逐项核查（务实现状）

| 核查点 | 现状 | 证据 |
|---|---|---|
| CI 编了几个原生库 | **三个都编**：`ipidx`/`ipglass`/`iphook` 各一条 `cargo build --release`，build 与 selftest 两个 job 各有一份 | `build.yml:100-110`、`:145-155`；`release.yml:37-47` |
| `cargo test` 覆盖面 | **只有 ipidx**；`iphook`/`ipglass` 无测试步骤 | `build.yml:112-114` |
| `--selftest` 是否在 CI 跑过 | **跑，但不拦**：独立 job，`continue-on-error: true`；build job 完全不跑自检 | `build.yml:125-132`、`:165-177` |
| `continue-on-error` 是否掩盖失败 | **是**。注释自己承认"红了先看 selftest.log，不直接拦合并"。且该 job `needs: build`——**build 一红，自检连机会都没有** | `build.yml:128-132` |
| 发布链是否跑自检 | **不跑**。`release.yml` 步骤序列是 checkout→SDK→Rust→读版本→`release.ps1`→核对产物→建 Release | `release.yml:26-107` |
| 版本一致性门 | **有**，且是硬门：csproj `<Version>` 与 tag 不一致直接 `throw` | `release.yml:49-70` |
| 原生库拷贝语义 | `CopyToOutputDirectory="PreserveNewest"` + `CopyToPublishDirectory="PreserveNewest"`，且外层包 `Condition="Exists(...)"`——**只比 mtime、只查存在** | `InputPlus.csproj:129`、`:132`、`:137` |
| 构建期守卫 | **三个都有，Release 缺库即 Error**（`ipidx` 因"能启动、搜索永远没结果"；`ipglass` 因"每个参数都没反应"；`iphook` 因"四项修复只在原生层生效"） | `InputPlus.csproj:173-195` |
| 发布脚本是否强制重编原生库 | **不重编**。文件头注释说要编，正文 270 行无 `cargo`。仅靠 csproj 的存在性守卫 | `release.ps1:10-11` vs 全文 |
| 发布脚本是否断言 dll 时间戳 | **不断言**。只对 exe 做 `FileVersion.StartsWith($version)` 的**警告级**检查（不 `throw`） | `release.ps1:156-158` |
| 版本单点 | `Version`=`FileVersion`=`AssemblyVersion`=1.7.128 三处一致；tag=`v1.7.128`；**README 两处不一致**（见 N-06） | `InputPlus.csproj:31/32/35` |
| 签名 | **无**。`Get-AuthenticodeSignature` 对部署位与 `dist\InputPlus.exe` 都是 `NotSigned`；`release.yml` 无签名步骤 | PowerShell 实测 |

## 二·补 2、常驻唤醒面与冷启动（实测明细）

- **`DispatcherTimer` 创建点 66**（非自检）/ **引用 190**。启动路径上**无条件**就开始跑的有 9 条：
  `AppHost.cs:641 healTimer`、`:698 stuckWatch`、`:727 leakWatch`、`:743 trimTimer`、`:753 tip`、`:755 _clipboard`、`:756 _watchdog`、`:770 _selectionWatcher`（后两条受 `CLP_NO_SELECTION` 影响），外加 `HotkeyEngine._holdTimer`（`HotkeyEngine.cs:813`，空闲 250 ms / 激活 20 ms，`:273`/`:292`）。
- **`Thread.Sleep` 269 处**（非自检 172）。`Task.Delay` 仅 20 处——说明"阻塞式等待"仍是主流写法。
- **组合根**：`OnStartup` 1,364 行，实际是 **18 段有序序列**（OS 检查 → 会话结束钩子 → 软件渲染 → 取词代理 → 取词助手 → 诊断分流 → 单实例 → 提权 → 解锁 vault → 读设置 ×2 → 迁移 ×2 → 主题 → 字体 → 语言 → 启动密码 → `Host` ctor → `Host.Start()`）。顺序契约 **44 处**只写在注释里（`grep -c "之前\|必须在\|顺序"` on `App.xaml.cs` + `AppHost*.cs`），没有任何机制或测试固定它。
- **首帧路径上的同步 IO**（均在 UI 线程）：`SettingsStore.Load()` **两次**（`App.xaml.cs:909`、`:934`，第二次读的与第一次是同一份文件）；`VaultRecovery.Recover()`（`:208`，`File.Exists` + 可能读 JSON）；`LocalDataProtection.MigrateAll()`（`AppHost.cs:541`，遍历并可能重写老明文文件）；`StartHookHost()` 里 `WaitAny(2500)`（`AppHost.HookHost.cs:626`）。
- **钩子宿主**：与主进程**同一个 exe**（`App.xaml.cs:253` 的 `--hookhost` 分支）；IPC 有 `HELLO`（带"是否提升 + pid"）与 `READY` ack，**无协议版本、无 seq**（`AppHost.HookHost.cs:468-489`）；配置变更走 `CFG` 命令（`SendHookHostCommand`），**不是**文件 mtime 轮询（`grep LastWriteTime` 在宿主相关文件为 0）。
- **`Core` 依赖 WPF**：30/291 文件（10.3%）用 `using System.Windows`，主要是图标/浮层/剪贴板/UIA。真正卡住"宿主脱离 WPF"的是 `HotkeyEngine` 里的 `System.Windows.Threading.DispatcherTimer`（`HotkeyEngine.cs:813`、`:1207`），不是这 30 个文件。
- **跨模块因果（据 `audit-scroll` 反馈核实并记录）**：冷启动那段 `WaitAny(2500)` 不只是性能污染源，还是一个**真实的功能上游阻塞点**——平滑滚动的接入判据是 `MouseHookInstalled`（`AppHost.cs:378`，定义在 `KeyboardHook.cs:232` = `_mouseHook != IntPtr.Zero`），而鼠标钩子线程由 `KeyboardHook.StartMouseHookThread()`（`KeyboardHook.cs:809`）拉起。若 2.5 s 等待窗口内钩子线程尚未就绪，用户第一次滚轮就会落进"钩子未装"分支，由 `RetryScrollAttach`（`AppHost.cs:363-401`）逐次重试。**故 B-06 挪后台时不能只挪等待本身**，必须保证"先起鼠标钩子线程 → 再建托盘 → 再后台等宿主"这个顺序，否则会把一次启动阻塞换成一次首滚失效。**失败是优雅的**：滚动侧本来就是"装不上就退避重试"（`BeginInvoke` 自旋），代价只是一次首滚落进 `Pass`（一格不平滑），不抛异常、不留残余状态——所以这条顺序约束**不引入新的阻塞点**，只在退化路径上多一次 8ms 级别的采样损失。

## 三、历史 42 项复核：**仅列仍然存在的**

**已修，不再占篇幅**：#1 未提交文件（工作区干净）、#2 CI 缺原生库（三库齐编，`build.yml:100-110`）、#4 自检闸门（`SelfTest.Settings.cs:971` 已收紧到 `DataDirIsSelfTest`）、#5 `SetLastError`（`NativeMethods.cs:796`）、#6 活集合快照（`GestureService.cs:4407` 用 `.ToArray()`）、#8「跳过=同意」（`OnboardingWindow.xaml.cs:170`）、#9 拖拽挂起判定（`AltDragSink.cs:1601-1612`，且**明确论证不改** `ERROR_TIMEOUT` 判据）、#29a `IsOverExpandButton`（改为 `catch (Exception) → CoreLog.Swallow`；且经核实 `TryEntryAt` 的返回契约**蕴含** `row != null`，原判的"吞 NRE → 点箭头变成执行那一项"不成立，降为纯告警，见 §7 B-07）、#31 明文片段日志（已收进 `INPUTPLUS_TRACE_SNIPPET=1`，`HotkeyEngine.Bindings.cs:354`）。

| # | 项 | 当前状态（本轮证据） | 优先级 |
|---|---|---|---|
| 3 | iphook 四层守卫 | **部分**：csproj 已补 `EnsureIpHookNative`（`InputPlus.csproj:192-195`，Release 缺库即 Error）；但 `BUILD.md` 提及 `iphook` **仍为 0 次**（`grep -ic iphook BUILD.md`）；`tools/release.ps1` 全文**没有一句 `cargo build`**（尽管文件头注释 `:10-11` 说"发布前要先把 Rust 侧编出来"）；自检"已接管"仍受门控 | P1 |
| 7 | 52 条内置手势全默认启用 / 41 条绑右键 | **原样**：`Assets/gestures-builtin.json` 52/52 `Enabled` 缺省为真，right 41 / middle 9 / x1 2 | P1 |
| 10 | 冷启动阻塞 UI 线程 2.5 s | **原样**：`AppHost.HookHost.cs:626-627` `WaitHandle.WaitAny(..., 2500)`，由 `AppHost.cs:572` 同步调用，链路起于 `App.xaml.cs:1031 Host.Start()`（UI 线程） | P1 |
| 11 | i18n 无覆盖率门 | **原样**：`SelfTest.I18n.cs` 只验"英文包里没有汉字"与切换行为，**不验界面键 ⊆ en-US** | P1 |
| 12 | Lua 无指令数上限 | **原样**：`Core/Scripting/LuaRunner.cs:195` 仍是 `worker.Join(TimeoutMs)`，全文件无 `SemaphoreSlim` | P1 |
| 13 | 设置图启动加载两次 | **原样**（`App.xaml.cs:909` 与 `:934`） | P2 |
| 14 | `HotkeyEngine` 依赖 `DispatcherTimer`，Core 未解耦 WPF | **原样**：`HotkeyEngine.cs:813` 建 `DispatcherTimer`、`:794 public void TickHold()`、`:273 HoldTickActiveMs=20 / :292 HoldTickIdleMs=250`；无 `ITickSource` | P2 |
| 15 | 无组合根，5 段手写有序序列 | **恶化**：`OnStartup` 1,364 行（12-03 为 1,310）；`App.xaml.cs`+`AppHost*.cs` 里"必须…之前/顺序"类契约注释 **44 处**（12-03 记 22 处）；`AppHost` 仍是 10 个 partial / 5,804 行；`Start()` 单函数 302 行（`AppHost.cs:513-814`） | P2 |
| 16 | 无 `.sln` / 无 C# 测试工程 | **原样**（`find -name "*.sln*"` 空；无 `tests/`） | P2 |
| 17 | 自检 harness 三缺陷 | **原样**：`T()` 无 try/catch（`SelfTest.cs:981-990`）；`Skip(` 仅 31 处 vs `Check(` 3,961 处；`Check("...", true)` 44 处 | P1 |
| 18 | 更新无健康校验 / 无回滚 / 首启即删旧 exe | **原样**，见结论 2 | P1 |
| 19 | 更新摘要 fail-open + 未签名 | **原样**：`UpdateService.cs:547`、`:657` 都是 `if (expected.Length > 0)`；`Get-AuthenticodeSignature` = `NotSigned`（部署位与 `dist/` 均如此） | P1 |
| 20 | 版本三处可漂移 | **改善但未闭环**：`Version`/`FileVersion`/`AssemblyVersion` 三处均 `1.7.128`（csproj:31/32/35），但**没有**用 `$(Version)` 派生；`README.md:13` 仍写 **1.5.8.2**、`README.en.md:14` 仍写 **v5.4.1 且声称支持 x86 与 Win7** | P2 |
| 28 | 4 个 ILSpy 反编译产物未标注 | **原样**：`//IL_xx` 标记 **102** 处（`QbarWindow.xaml.cs` 67、`GesturesView.xaml.cs` 18、`QbarExpandWindow.xaml.cs` 13、`QbarTitleHighlight.cs` 4；复测命令 `grep -rc "//IL_[0-9A-Fa-f]" --include=*.cs src/InputPlus`）；4 个文件仍用 Tab 缩进；无文件头声明 | P2 |
| 30 | 同名 Win32 声明重复 | **量化后更严重**：101 组跨文件重名，**57 组属性不一致**，33 处 `GetLastWin32Error()`。同类缺陷已制造过一次 P0（#5） | P1 |
| 34 | `QbarWindow` 一型八责 | **恶化**：5,774 行（+1,281） | P2 |
| 35 | `Modules\HoldDrag` 影子设施 | **原样**：9,572 行，`Platform/{Log,AppPaths,LanguagePack,Native}.cs` + `Loc.cs` + `Input/KeysUtil.cs` 全在；`Loc.Apply` 无生产调用点（仅 `SelfTest.I18n.cs` 调主程序集的 `Loc`） | P2 |
| 36 | 钩子宿主同 exe / IPC 无版本 | **部分**：`--hookhost` 仍是同一个 exe 的分支（`App.xaml.cs:253`）；IPC 有 `HELLO`（带"是否提升 + pid"）与 `READY` ack（`AppHost.HookHost.cs:468-489`），但 **`HELLO` 不带协议版本号** | P2 |
| 37 | Qbar 首开同步建窗 + 同步跑查询 | 未复核（属 `audit-scroll`/Qbar 专题范围） | — |
| 38 | 定时器合并 | **改善但未做**：创建点 86→66；但稳态启动即走的仍有 ~9 条（`AppHost.cs:641 healTimer / :698 stuckWatch / :727 leakWatch / :743 trimTimer / :753 tip / :755 _clipboard / :756 _watchdog / :770 _selectionWatcher` + `HotkeyEngine._holdTimer`） | P2 |
| 39 | 屏幕阅读器 / 高对比度 | **原样**：`SystemColors` 运行时 0 处；`AutomationProperties` 80 处但 `QbarWindow.xaml` 0 / `SettingsView.xaml` 0 / `KeysView.xaml` 1 | P2 |
| 40 | README 过长 + 英文版缺节 | **原样**：`README.md` 109,733 字节 / `README.en.md` 40,172 字节且内容与中文版**结构不一致**（英文版还停在 x86/Win7 时代） | P2 |
| 41 | 缺 .NET 10 桌面运行时 → 英文原生 MessageBox | **原样**：`SelfContained=false`（csproj:84）+ 无引导器；`app.manifest` 无自定义 hostfxr 提示 | P2 |
| 42 | `GestureService` 小修三条 | **部分**：`_moveWrite`/`_moveRead` 仍是 `int`（`GestureService.cs:2620/2622`），约 24 天翻负——但经 `audit-gestures` 核算**实际后果只有跨翻负那一拍丢 8~16 个采样点**（见 N-10 修正）；`Attach()` 幂等性未复核 | P3 |
| 33 | `--trace` 无时间上限 | **部分**：有 2 MB 上限（`KeyboardHook.cs:394`），**无时间/条数上限**；仍写明文按键 + 前台窗口标题 | P3 |

## 四、新发现问题

| ID | 优先级 | 现象 | 证据 | 影响 | 建议动作 |
|---|---|---|---|---|---|
| **N-01** | **P0** | `install-to-myself.ps1` 的默认源是 `dist\InputPlus.exe` = **v1.7.96（12-03）**，目标位是 **v1.7.128**；脚本打印源文件时间与大小但**不做任何版本/时间断言** | `tools/install-to-myself.ps1:21`、`:27-29`、`:50-52`；`Get-Item dist\InputPlus.exe` → `FileVersion=1.7.96`、`LastWriteTime=2026-12-03 22:46` | 一次误执行就把线上 32 个版本倒回去，且脚本会打印"已覆盖…版本 1.7.96"，很容易被当成成功 | 落位前读 `$SourceExe.VersionInfo.FileVersion` 与 csproj `<Version>` 比对，不等则 `throw`；再加一条 `$srcTime -lt (Get-Item $target).LastWriteTime` 的告警 |
| **N-02** | P1 | 更新后**无健康校验**：`--updated` 只在 `App.xaml.cs:1134-1142` 弹一句 toast；`CleanupLeftovers()` 在 `:1115`（任何窗口/钩子之前）删 `.old-*.exe` | 同上 | 新版"能起、但功能坏"时，旧 exe 在用户还没看到界面时已被删除，无回滚路径 | `update-pending.json` 两阶段：新版跑满 60 s 才删标记；下次启动发现标记仍在 → 自动退回 `*.old-*.exe` 并拉黑 24 h |
| **N-03** | P1 | 发布链**不跑自检**：`release.yml` 只有 build→pack→Release，无 `--selftest` 步骤；`build.yml` 的 `selftest` job `continue-on-error: true` | `.github/workflows/release.yml:72-107`；`build.yml:132` | tag 一推就直接发；"自检全过"这个信号从未拦过任何东西 | `release.yml` 在 `出发布产物` 前插一步 `--selftest`，**不加** `continue-on-error`；若怕 CI 无桌面，就把用例分 `Headless`/`Desktop` 两组，只跑前者 |
| **N-04** | P1 | `tools/release.ps1` 声称"发布前要先把 Rust 侧编出来"，实际**没有任何 `cargo build`**，也不校验 dll 是否比 `.rs` 新 | `tools/release.ps1:10-11`（注释）vs 全文 270 行（无 cargo） | 本地发版时若忘了 `cargo build`，`Ensure*Native` 只查**存在性**、`PreserveNewest` 只比 mtime → 旧 dll 静默随新 exe 发出。本机当前三库 mtime 均晚于源码（`ipidx.dll` 15:25:59 vs `lib.rs` 15:25:45 等），**这次是巧合对齐，不是机制保证** | 脚本开头对三个 crate 各跑 `cargo build --release`；再断言 `dll.LastWriteTime > max(*.rs, Cargo.toml)`，否则 `throw` |
| **N-05** | P1 | 57 组同名 Win32 声明 `SetLastError`/`CharSet` 不一致，配合 33 处 `GetLastWin32Error()` | 例：`GetClassNameW` 在 `DialogNative.cs` 无 `SetLastError`、在 `NativeMethods.cs` 有；`PostMessageW` 有三种写法（`CharSet=Unicode` / `SetLastError=true` / 两者都有） | 与已发生过的 P0 #5 同型；调用点读到的是上一次任意 Win32 的残留错误码 | 自检里加一条反射断言：同名同 arity 的 `DllImport` 必须 `SetLastError`/`CharSet`/`EntryPoint` 一致（不改声明，只加门）。要改声明只改**被 `GetLastWin32Error` 依赖的那 33 处** |
| **N-06** | P1 | 版本四处真相，README 两处严重落后 | `README.md:13` = `版本 1.5.8.2`；`README.en.md:14` = `Version v5.4.1` 且宣称 `Windows 7 SP1 (x64/x86)` | 用户按 README 判断能力矩阵会得到完全错误的结论（支持的架构、体积、最低系统） | `<FileVersion>$(Version)</FileVersion>` 等两行；README 头部改为由 `release.ps1` 生成/校验一行；英文版整段重写 |
| **N-07** | P1 | RDP 无任何检测：`SM_REMOTESESSION` 全仓 0 次；`GetSystemMetrics` 在 `NativeMethods` 里没有该常量 | `grep -rn "SM_REMOTESESSION\|RemoteSession"` = 0 | RDP 下 DXGI 桌面复制（`ipglass`）与 LL 钩子的行为与本地不同，用户只能靠 `--software` 猜；`App.xaml.cs:105` 的注释说明作者知道这个场景，但代码没有分支 | 启动时读一次 `SM_REMOTESESSION`，为真则默认 `RenderMode.SoftwareOnly` + 关闭液态磨砂单文件路径 + 日志标明 |
| **N-08** | P2 | `catch { }` 无注释 243 处（非自检），其中 63 处带"预期内"注释——**注释覆盖率仅 20.6%** | `grep -rnP "catch\s*\{\s*\}\s*$"` 非自检 243；`grep "catch { }" \| grep -c "预期内"` = 63 | 无法区分"深思熟虑的清理动作"与"顺手吞掉的 NRE"，每次审计都要重新判断一遍 | CI 加一条"空 catch 必须带注释"的 grep 门（只拦增量，`git diff` 范围） |
| **N-09** | P2 | 自检 `T()` 无异常边界，`Skip` 只有 31 处 | `SelfTest.cs:981-990` | 3,961 条断言的**可信度取决于第一个抛异常的位置**；CI 下无法区分"跳过"与"通过" | `T()` 包 try/catch 记 `[ERROR] name` 继续；`Skip(reason)` 三态；CI 断言"跳过=0 且 失败=0" |
| **N-10** | P3 | `_moveWrite` 是 `int`（采样序号），约 24 天翻负。**修正（据 `audit-gestures` 核算）**：`DrainMoveSamples` 的 `w - read` **差**在二补数下仍正确，所以"落后超过一圈"这道保护不会误判；真正失效的只有 `for (; read < w; read++)`（`GestureService.cs:2786`）——跨翻负那一拍 `read` 是正大数、`w` 是负大数，条件恒假 → **只丢一拍**，随后 `_moveRead = w` 自愈。后果量级 = 8~16 个采样点（约 8ms）的小缺口，在 1px 门槛下不可感知。我原判"翻负后比较逻辑失效、P1"是overstatement | `GestureService.cs:2620`（声明）、`:2628`（写侧 `int w = _moveWrite`）、`:2776-2786`（读侧 `DrainMoveSamples`） | 影响是**可忽略**的 | **不改类型**，改计数式循环（3 行）：`int n = w - read; if (n > MoveRingCap - 1) { read = w - (MoveRingCap - 1); n = MoveRingCap - 1; } for (int i = 0; i < n; i++, read++) {...}`。改 `long` 同样可行（只出 `win-x64`，`Volatile.Read/Write(ref long)` 在 CLR 下本就保证 64 位原子），只是改动面更大、收益相同 |
| **N-11** | P3 | 源码树里躺着 `InputPlus_15fjuuhi_wpftmp.csproj`（WPF 标记编译残留） | `ls src/InputPlus/*_wpftmp.csproj` | 已被 `.gitignore` 覆盖，但会误导"这里是工程文件" | 手工删掉即可；不需要改代码 |
| **N-12** | P3 | `app.manifest` 声明 Win8.1 `supportedOS`，而实际最低是 Win10 1809 | `app.manifest:38-40` | 语义不一致；Win8.1 机器上 `Environment.OSVersion` 会被谎报成 6.3 从而触发 `EnsureSupportedOs` 的拒绝（行为正确但不干净） | 删掉 8.1 那条 |
| **N-13** | P2（已缓解，判据已升级） | **版本号 ≠ 产物完整**：`src\InputPlus\bin\Release\...\InputPlus.exe` 是 **215,040 字节**的 apphost，`FileVersion` 却是 **1.7.128**，与 `dist` 里 19.6 MB 的单文件产物在版本上完全无法区分（`dotnet build` ≠ `dotnet publish`，`PublishSingleFile` 只在 publish 生效） | 复测：`Get-Item ...\InputPlus.exe | %{ $_.Length; $_.VersionInfo.FileVersion }` → `215040` / `1.7.128`；`dist\1.7.125\InputPlus.exe` = 19,637,287 字节 | "取最高版本"这类启发式会挑中不可发布的壳子，落位后双击无反应、日志显示"已落位 1.7.128" | **已缓解 + 判据升级**（交稿时已落地）：`tools/install-to-myself.ps1:108-130` 新增**结构性判据** —— 源 exe 同目录只要有同名 `InputPlus.dll` 就 `throw`（依据 `PublishSingleFile` + `IncludeNativeLibrariesForSelfExtract`：单文件产物结构上不留该 dll；与 exe 多大无关，19.6 MB 的"大 exe + 人造同名 dll"同样被拒）；`:132-147` 的 8 MiB 降为**兜底**（只挡截断/空壳/测试桩）；`:79` 扫描目录收为 `dist-native/dist/artifacts`，`bin\Release` 不再进候选。**"将来裁剪会让 8 MiB 误杀"这条风险随结构判据消失**。长期建议仍不变：**不要动 exe 元数据** —— `InputPlus.csproj:36-40` 已刻意关掉 `IncludeSourceRevisionInInformationalVersion`（"版本号就是版本号"，理由写得很清楚），再塞 `+publish` 会撞这条有意决策；出处由**发布目录自带**的 `manifest.json`/`SHA256SUMS.txt` 声明（脚本 `:118-120` 已把这条写成理由），不必新增 `publish.json`。另：`dist\InputPlus.exe`（1.7.96）待清理（仓库卫生，不进本轮可修清单） |

### 四·补、跨模块交叉记录（**汇总勿重复计数**，条目归属见括注）

| ID | 归属 | 一句话 | 我这边补的证据 |
|---|---|---|---|
| X-01 | `02-scroll.md` **N15 / BUG-8**（P2） | 钩子"装上了"的唯一判据是句柄非空，四处同真（`KeyboardHook.cs:232` → `AppHost.cs:378` → `ScrollView.xaml.cs:298`），"句柄在、事件不来"时日志零行 | `AppHost.cs:369-376` 那段注释只覆盖"装失败→对象在→判成补上了"这一半，另半是静默的。解药确实免费：`KeyboardHook.cs:435/440/443` 已在数 `WheelEventCount` / `PhysicalWheelEventCount` / `InjectedWheelEventCount`，`CoreLog` 是 `ConcurrentQueue` + 泵线程（`CoreLog.cs:48-49`、`:145-161`），钩子线程调用不阻塞 → 首次滚轮 `CoreLog.Info` 一次 + `Installed` 旁加只读 `WheelEventsSeen`，挂进**已有**的 1 Hz `UpdateStatus()`（`ScrollView.xaml.cs:28`/`:35`/`:44`/`:288-319`，本就在读 `Installed`/`SmoothCount`），**唤醒面增量为 0**，不新增定时器。**已在可修清单内闭环**（不动判据，约 10 行）。附一条对宿主有用的观察：`UpdateStatus()` 在 `Installed` 为真时永远显示"已接管 N 次"（`:316-318` 已覆盖"有 N 次注入被拦截"文案），所以"N 长期为 0"正是**用户看得见症状、看不出因果**的那一半——这也是 BUG-2（注入失败计入全局熔断）在 UI 上已有一半表述、却缺少因果链的同一处。**并置 `WheelEventCount` 与 `SmoothCount` 可把三态分离**：`N==0` 事件没进来 / `N>0 且 M==0` 全被闸拦 / `M>0` 正常。**两处实现陷阱（我实测，行号经 `audit-scroll` 复核更正）**：①`SmoothScrollService.Attach`（`:263-277`，`_hook` 在 `:274` 被换；`:265` 有 `ReferenceEquals` 早退，重复 Attach 同一对象是空操作）会换掉 `_hook`，`Dispose()`（`:1109`，`_hook = null` 在 `:1122`）会置空它 —— 全仓**没有 `Detach` 方法**，别去找。故 `_hook?.WheelEventCount ?? 0` 在每次重装/交接后归零 → 三态误报"N==0"。**已按此落地（我复核最终树）**：`OnWheel` 首句 `Interlocked.Increment(ref _eventsSeen)`（`:126` 字段 / `:129` `WheelEventsSeen` / `:302` 自增），`ScrollView.xaml.cs:314-318` 已把"滚轮事件 N 次 / 已接管 M 次 / 注入 P 像素"并置，沿用 `:28`/`:35`/`:44` 那条已有 1 Hz 定时器。代价与 `KeyboardHook.cs:1226` 已有计数同级（≤125 次/s，非每帧），**天生免疫换钩子/置空**，且衡量的是"事件真正送达服务"（钩子计数含订阅前的事件，这正是基线要补的洞）。记基线（`Attach` 时继承旧值、暴露差值）亦可行，两行，语义"自本次订阅起"；②`AppHost.cs:370` 注释称"全仓只有一处 `ScrollWheelEvent?.Invoke`"，实际已重构为 `is { } scrollWheel` + 本地调用，落点 `KeyboardHook.cs:1249`（垂直）与 `:1303`（水平）**两处**，语义结论（宿主只接管键盘、滚轮泵在进程内）仍成立，但**别再引这句当"唯一投递点"的证据**。判据补半句（`audit-scroll` 补）：并列的计数还要能回答**"为什么是 0"** —— `Installed`+`SmoothCount` 只能证明"没接管"，加 `_eventsSeen` 才分得出"没进来"与"进来了被拦" |
| X-02 | `01-gestures.md` F9 / bug #9 | `_moveWrite` 翻负（= 本文 N-10）、`GestureMenuWindow` 箭头行非空不变式（= 本文 §七 **B-07**） | 三条描述均已按对方核算修正，本条仅留指针 |
| X-03 | `02-scroll.md`（滚动侧自检覆盖） | **滚动自检对横向几乎不设防**：`SelfTest.Scroll.cs` 共 **30 处** `OnWheel(...)`（`grep -c "OnWheel(" src/InputPlus/SelfTest.Scroll.cs`），其中横向只有 **1 处**（`:405`；`grep -n "OnWheel([^)]*, *true)"` 只此一条），而这条只断言"纵向绑定占着时 `RejectedBinding` 没动"、**不验横向平滑本身**；其余 29 处第三参数一律 `horizontal: false`（`grep -n "OnWheel(" src/InputPlus/SelfTest.Scroll.cs` 可逐条核对），`:659` 的"活链路"用例把 `InjectedEcho`（`Func<long>`，`SmoothScrollService.cs:143`）桩成 `Interlocked.Increment`，回声恒单调增 → 该用例只证明"活链路不被误判"，**证明不了判据本身**（分支被构造性地固定）。这正是 §一 结论 1"看起来有、实际不跑"的第二个实例（第一个是 CI 的 `continue-on-error`）。**推论（`audit-scroll` 提出，我认同）**：由于绿灯的成本低于被测行为的真实成本，**"全绿"应从"通过条件"退为"免责条件"** —— 它只证明"没把别处弄坏"，不证明"改对了"；复核顺序应是①改动位置是否落在报告指的那几行 → ②是否动了相邻语义（纵向/熔断）→ ③全绿（仅作下限证据） |
| X-04 | `02-scroll.md` **N1（与本条同源，同一次修复覆盖）** | **两轴串台**：纵向判据 `caps_lalt_wheelUp/Down` 被无差别套用到横向事件 —— `SmoothScrollService.cs` 里那句 `bound(delta > 0 ? 1 : -1, horizontal)`（改前 `:322`）位于 `:363`/`:369` 两道 `if (!horizontal)` 闸**之前**（改后该行 `:352`、两道闸移到 `:393`/`:399`，见修法），横向 delta 被拿去查纵向绑定 → **只在触发键层里成立**（`HasWheelBinding` 开头 `if (!_triggerHeld \|\| !_layerActive \|\| !Enabled \|\| Suspended) return false;`，没按 Caps+Alt 时不受影响）：用户绑了"Caps+Alt+滚轮下"，按住触发键横拨一格也落 `Pass("触发键绑定占着")` | **横向绑定是用户真能配出来的（我最初判成死代码，错）**：`src/InputPlus/UI/Views/KeysView.Mouse.cs:29-30` 把 `("wheelLeft","滚轮左拨")`、`("wheelRight","滚轮右拨")` 与左/中/侧键放进**同一个** `MouseKeyList`，`:43` `FindInCurrentLayer(ComboFor(name))`；拼 combo 的唯一规则在 `KeysView.Inputs.cs:957-963`（`ComboFor` → `KeyName.BuildComboEx(mods, prefix + keyId)`），Alt 段由 `KeyName.cs:400-409` 展开成 `lalt`，键名见 `KeyName.cs:145-146` —— 用户在 Alt 子层给"滚轮左拨"绑动作，落盘即 `caps_lalt_wheelLeft`。**修法（team-lead 最终裁定，交稿时已落地）两处**：①`SmoothScrollService.cs` 那句改 `if (!horizontal && WheelBindingHeld is { } bound && bound(delta > 0 ? 1 : -1))`（交稿时 `:352`）—— **横向事件不走纵向判据**，**不引入轴参数**（`HasWheelBinding(int direction)` 保持单参，`HotkeyEngine.Bindings.cs:1337-1342` 的注释写明"只用于纵向"及原因）；②`KeyboardHook.cs` 的 `WM_MOUSEHWHEEL` 分支让位顺序改为 **手势 → `MouseButtonEvent`（改键/层绑定/替换层/宏）→ `ScrollWheelEvent`**（`:1277-1305`）：原来是"先平滑、再改键"，只要横向平滑开着（`ScrollOptions.Horizontal` 默认开），用户配的"滚轮左拨 → 音量减"整格拿不到且无一行日志。**为什么不加轴参数**：`MouseButtonEvent → OnMouseButton → OnKeyEvent`（`HotkeyEngine.Device.cs:110-118`）覆盖**严格包含** `HasWheelBinding`（后者被 `!_triggerHeld` 挡住、只看 caps_lalt 层），走到 `ScrollWheelEvent` 时必然无绑定接管 —— 横向那份判据即使加了轴也永远不成立，正是 X-03 批的形状（"注释宣称修了、一次没跑过"）。**更易踩的坑（`audit-scroll` 提，我复核）**：纵向 `KeyboardHook.cs:1231` 的 `if (!injectedByUs)` 把本进程注入的滚轮挡在 `OnWheel` 之外，横向 `:1274` 起**没有**这层 if、`injected` 原样传入 → "注入事件到不了 `OnWheel`"**只在纵向成立**，横向靠 `SmoothScrollService.cs:304` 的 `if (injected) … Pass` 兜（`audit-scroll` 已单立为 **N16（P3）**，同一件事，勿重复计数）。**勿与 N1 重复计数** |

## 五、兼容性矩阵

| 场景 | 现状 | 证据 | 风险 |
|---|---|---|---|
| 最低系统 Win10 1809 | **已做**：`EnsureSupportedOs()` 运行期判 `build >= 17763`，弹双语 MessageBox 后 `Shutdown(2)` | `App.xaml.cs:26-52`、`:86` | 低。取版本失败时**放行**（`:46-51`）是有意为之 |
| Win11 圆角 | **已做**：`DWMWA_WINDOW_CORNER_PREFERENCE=33`，Win10 上调用失败即忽略 | `UI/Theme/WindowChrome.cs:15`、`:50`、`:249` | 低 |
| Win11 Mica / Acrylic | **已做且带版本分支**：`SupportsSystemBackdrop => Build >= 22621`，`TrySetBackdrop` 返回系统是否接受，调用方据此决定要不要透明 | `WindowChrome.cs:196-215` | 低。Win10 退纯色 |
| Snap Layouts / 悬停最大化按钮 | 未见自定义 `WM_NCHITTEST` 处理 | 全仓无 `HTMAXBUTTON` | 低（WPF 默认不破坏） |
| DPI PerMonitorV2 | **已做**：清单 `dpiAwareness=PerMonitorV2` + `dpiAware=true/pm` | `app.manifest:46-47` | 低 |
| 多显示器不同缩放 | **已做且判据正确**：优先 `GetDpiForMonitor(MDT_EFFECTIVE_DPI)`（问"这块屏"），失败退 `GetDpiForWindow`，再退 1.0；73 处 DPI 相关调用 | `Core/Windows/OsdPlacement.cs:412-432`；`NativeMethods.cs:409-415` 有专门注释说明为何不用 `GetDpiForWindow` | 低 |
| 高对比度 | **未做**：`SystemColors` 运行时用量 0；168 处 XAML 硬编码 `#RRGGBB`、95 处 `Color.FromRgb/Argb` | `grep -rhoE "#[0-9A-Fa-f]{6,8}"` = 168（XAML） | **中-高**：HC 用户看到的是固定深色主题，可能低对比 |
| 减少动画 | **部分**：只在一个地方响应 `SystemParameters.ClientAreaAnimation`（菜单展开），主窗口/Qbar/手势轨迹不响应 | `UI/Windows/GestureMenuWindow.Cascade.cs:383-385` | 中 |
| 屏幕阅读器 | **基本未做**：`AutomationProperties` 80 处（口径：XAML 68 + C# 12），核心页 `QbarWindow.xaml` 0、`SettingsView.xaml` 0、`KeysView.xaml` 1 | `grep -rn AutomationProperties src/InputPlus --include=*.xaml \| wc -l` = 68；`--include=*.cs` = 12 | 中 |
| 输入法（中文/日文/韩文/越南） | **已做**：`ImeGuard` 用语言 ID 而非 `ImmIsIME`（注释说明 `ImmIsIME` 对所有布局都返回 TRUE 的实测），7 个 composing 语言 | `Core/Input/ImeGuard.cs:33-63` | 低 |
| 全屏游戏 | 未见专项；`Qbar` 有"例外程序"配置 | — | 低-中（推断） |
| 远程桌面 | **未做**（N-07） | `SM_REMOTESESSION` = 0 | 中 |
| UAC 提权窗口 / 跨完整性 | **已做**：`SelectionProxy`（降权代理）+ `SelectionElevated`（提权助手）双向；`uiAccess="false"` 并在清单里写清代价 | `App.xaml.cs:115-139`；`app.manifest:6-26` | 低。注释明确"锁屏与 Ctrl+Alt+Del 拦不住" |
| 安全桌面（锁屏 / UAC 桌面） | **已做**：`InputDesktop` 用 `OpenInputDesktop` + `DESKTOP_READOBJECTS` 判 `ACCESS_DENIED`；`KeyboardHook.cs:1529` 取桌面对像名 | `Core/Input/InputDesktop.cs:24-74` | 低 |
| ARM64 / x86 | **未做**：`<RuntimeIdentifier>win-x64</RuntimeIdentifier>` 硬编码，无 `PlatformTarget`、无 ARM64 分支 | `InputPlus.csproj:87` | 中。Win11 on ARM 上走 x64 仿真（能跑，钩子与桌面复制未验证）；**但 `README.en.md:14` 宣称支持 x86/Win7，是错误承诺** |
| 缺 .NET 10 桌面运行时 | 框架依赖单文件（csproj:84）；无引导器 → 双击后是 hostfxr 的英文原生对话框 | `SelfContained=false` | 中。对中文小白用户等于"点了没反应" |
| Authenticode 签名 | **无**：`Get-AuthenticodeSignature` = `NotSigned` | 部署位与 `dist/InputPlus.exe` 均如此 | **中-高**：LL 键盘钩子 + `AttachThreadInput` 注入 + 计划任务自启（`Core/Settings/StartupTask.cs:8-28`，用 `schtasks` 最高权限）= 典型 EDR 启发式画像；SmartScreen 每次更新都会拦一道（代码里已手动删 `Zone.Identifier` 绕开，`UpdateService.cs:673`——这本身也提高可疑度） |

## 六、项目结构优化建议（按依赖序）

> 排序原则与 12-03 一致：先让"信息可信"，再动结构。**每项都标注前置**，未满足前置不启动。

| 序 | 动作 | 前置 | 风险 | 收益 | 判据 |
|---|---|---|---|---|---|
| S1 | **把护栏接到会被执行的地方**：`release.yml` 加 `--selftest`（去 `continue-on-error`）；`T()` 加 try/catch；`Skip()` 三态；CI 断言"跳过=0" | 无 | 低。可能立刻变红——**这正是它的价值** | 让 3,961 条断言第一次产生信息 | CI 红→绿一次，且绿的时候能指出"跑了几条" |
| S2 | **发布脚本补 `cargo build` + mtime 断言** | 无 | 低 | 关掉 N-04 的静默旧 dll 通道 | 故意把 `ipidx.dll` 改旧，脚本必须 `throw` |
| S3 | **`install-to-myself.ps1` 加版本断言** | 无 | 零 | 关掉 N-01 的倒版通道 | 用 `dist\InputPlus.exe`（1.7.96）跑一次，必须拒绝 |
| S4 | **更新两阶段 + fail-closed**：空摘要 `return false`；`update-pending.json`；60 s 健康后再删 `.old-*.exe` | S1（要先有自检能证明"健康"） | 中。改的是唯一能自杀的代码路径，必须在真机上做"构造一个启动即崩的假版本"实验 | 发一个坏版本能自动退回 | 手工构造坏版本 → 60 s 后旧 exe 回来 |
| S5 | **Win32 声明一致性反射门**（57 组不一致，先加门不改声明） | S1 | 低 | 把 #5 那类 P0 变成编译期/自检期发现 | 门上线时先跑成"红"，再逐条修被 `GetLastWin32Error` 依赖的那 33 处 | 
| S6 | **`Modules\HoldDrag` 收编（五步，逐步骤可独立发布）**：①删 `LanguagePack`（`LoadAll()` 恒空，i18n 从未工作）→ ②`Log` 转发到 `CoreLog` → ③`AppPaths` → `Core.AppPaths` → ④`KeysUtil` → `KeyName` → ⑤`Platform/Native.cs` 里 1,467 行声明按需迁回 `NativeMethods` | S5（先有声明一致性门，否则第⑤步会引入新重复） | ①–③ 低（纯转发）；④ 中（键名映射语义）；⑤ 中-高 | 9,572 行从"独立世界"变成"能被宿主自检覆盖"。**不建议重写**——重构成本远高于收编 | 每步后 `grep -c "HoldDrag.Log\|HoldDrag.AppPaths"` 归零，且拖拽自检 `TestHoldDrag` 仍绿 |
| S7 | **`QbarWindow` 拆分的前置标注**：先给 4 个 ILSpy 文件加 `#nullable disable` + 文件头 `// 部分内容由 ILSpy 还原` | 无 | 零（不改一行逻辑） | 54 条告警一次归零 42 条，**恢复告警的信号价值**——这是后面所有重构的安全网 | 告警 54→12；并在 `CODE-REVIEW` 里记录"这 4 个文件需要更小心" |
| S8 | **`QbarWindow` 拆 6 个类型**（Pane / Presenter / ImeController / ResultMenu / ResultItem / GlassSurface） | S7 必须有 | 高。5,774 行反编译产物，边拆边猜 | 首开体验与可测性 | 先只拆 `ImeController` 与 `ResultMenu`，`--render` 逐页像素对比做回归 |
| S9 | **`HotkeyEngine` 的 12 个 partial 不拆文件，改拆类型**：抽 `ITickSource`（主进程 Dispatcher / 宿主 ThreadPool），删公开 `TickHold()` | S1 | 中。触碰长按状态机 | 解开"Core 依赖 WPF"的**最硬那一根**；也是 S11 的前置 | `--selftest` 的 Hold 组在两种 tick 源下都绿 |
| S10 | **是否值得引 `tests/` 工程：值得，但不是现在。** 阈值 = S1 完成后。理由：1,669 处 `*ForTest` 接缝说明逻辑本来够得着，xunit + `InternalsVisibleTo` 是纯增量、零产品风险；但**在 S1 之前建 test 工程，等于把断言从"一个不读的表"搬到"另一个不读的表"** | S1 | 零产品风险 | 首批 30 条不需要真机的用例（优先挡已发生过的 4 类事故：剪贴板代理泄漏、设置闸门、活集合遍历、`SetLastError`） | `dotnet test` 在 CI 里拦合并 |
| S11 | **是否值得把钩子宿主拆独立工程：不值得先做。** 硬前置是 S9——`HotkeyEngine` 现在直接用 `System.Windows.Threading.DispatcherTimer`（`HotkeyEngine.cs:813`），只要这一根在，宿主就**无法**脱离 WPF，也就无法 NativeAOT。拆工程的收益（77 MB 干 5 MB 的活的进程）**小于**"两个工程共享 5,800 行 `AppHost` 契约"的成本 | S9 完成 | 高 | 低-中 | **建议替代方案**：不拆工程，只给 IPC 加协议版本（`HELLO v2 <elevated> <pid> <buildHash>`，1 行），让"主进程/宿主版本不一致"这个真实故障模式可被发现 |
| S12 | **诊断入口外提**：`App.xaml.cs` 里 20+ 个 `--xxx` 分支（`--hookhost`/`--render`/`--pick-test`/`--menu-diag`/`--gesture-overlay-diag`…）提成 `IDiagnosticCommand[]` | 无（纯机械） | 低，但每个入口要人工验一次 | `OnStartup` 从 1,364 行降到 ~700；顺序契约从 44 处降到可枚举的阶段表 | `--help` 列表与 `CliFlags.Usage` 逐条对齐 |

### 分期（含硬依赖）

```
第 0 批（≤2 小时，互不依赖，全是"关通道"）
  B-01 install 脚本版本断言   B-09/B-10 README 版本   B-11 manifest 8.1
  B-07 箭头行非空不变式（1 行，P3，消告警）   B-05 采样环改计数式循环（3 行，P3，可延后）

第 1 批（本周，让信息可信 —— 一切派生的前提）
  S1 自检接进 CI 且不 continue-on-error  ──► S4 / S10 的前置
  S2 release.ps1 补 cargo + mtime 断言
  S5 Win32 声明一致性反射门（先红后修）
  S7 4 个 ILSpy 文件标注（告警 54 → 12）  ──► S8 的前置

第 2 批（两周）
  S3 已完成 ─  B-02/B-03 摘要 fail-closed（先确认 digest 可用）
  S4 更新两阶段 + 60 s 健康 + 自动回滚
  S12 诊断入口外提（OnStartup 1,364 → ~700）
  S9 ITickSource（顺带解掉 HoldTick 的 DispatcherTimer）

第 3 批（一个月）
  S6 HoldDrag 收编五步（①→②→③ 可一天内完成，④⑤ 单独排期）
  B-06 冷启动把 StartHookHost 挪到后台（依赖 S9 的交接路径已稳定）
  IPC 版本号（`HELLO v2 ...`，1 行）
  S10 tests/ 首批 30 条 + InternalsVisibleTo

第 4 批（一季度，需独立设计）
  S8 QbarWindow 拆类型（先 Ime + Menu）  ──► S11 拆工程才有意义
```

**四条硬依赖（违反任一条，后续工作即无判据）**：
`S1 → S4/S10`（自检不跑，更新回滚与单测都无法验证）；
`S7 → S8`（不先标注就拆 5,774 行反编译产物 = 边拆边猜）；
`S5 → S6⑤`（先有声明一致性门，才敢把 `Native.cs` 的 1,467 行往回搬）；
`S9 → S11`（`DispatcherTimer` 不除，宿主无法 AOT，拆工程只剩成本）。

## 七、可直接修的 bug 清单

> 本表是 **12-10 审计基线**的清单（已闭环的条目也不从表中删除，便于对照）。截至交稿的修复状态见 §过程说明的「修复状态」与「B-01」两条：**已闭环 B-01 / B-08 / B-09 / B-10 / B-11**（加上交叉项 X-01、X-04）；**未动 B-02 / B-03 / B-04 / B-05 / B-06 / B-07 / B-12**。

| # | 文件:行 | 根因 | 最小改法 | 风险 |
|---|---|---|---|---|
| B-01 | `tools/install-to-myself.ps1:66-99`（选源）/ `:152-177`（版本守卫） | 默认源指向 32 个版本前的 `dist\InputPlus.exe`（实测 1.7.96），且无版本/结构断言 —— **版本号通过 ≠ 产物完整**（N-13） | **四层（交稿时已落地）**：①**结构判据** —— 源 exe 同目录有同名 `InputPlus.dll` 即 `throw`（`:108-130`，与体积无关）；②**体积兜底** 8 MiB（`:132-147`，挡截断/空壳/测试桩）；③**版本守卫** —— 源版本从 csproj `<Version>` 反解，落位前（`:152-177`）与落位后（`:212-241`）各比一次，不等即 `throw` 并自动复原；④**`staged + move` 原子落位**（`:203-210`），失败清残留、不留半截 exe。默认源改为在 `dist-native/dist/artifacts` 里取最高版本（`:79`） | **低**（脚本只在发版时手动跑） |
| B-02 | `src/InputPlus/Core/Update/UpdateService.cs:547` | 摘要为空 → 整段校验跳过（fail-open） | `if (expected.Length == 0) { TryDelete(temp); return (false, "", "发布方没有提供摘要，拒绝安装", false); }` | 中：若历史 Release 都没有 `digest` 字段，会把所有更新挡死 → **先确认 `manifest.json` 里的 `sha256` 已经被现有链路消费**，或回退到拉 `SHA256SUMS.txt` |
| B-03 | `src/InputPlus/Core/Update/UpdateService.cs:657` | 同上（落位前二次校验） | 同上 | 同上 |
| B-04 | `src/InputPlus/App.xaml.cs:1115` | `CleanupLeftovers()` 在**新进程任何界面建成之前**删 `.old-*.exe` | 挪到主窗口/托盘首次 `ContentRendered` 之后，或改为"只在本次会话正常退出时删" | **低**（只是延后删除） |
| B-05 | `src/InputPlus/UI/GestureService.cs`（`DrainMoveSamples`：一圈保护 `:2783`、循环 `for (; read < w; read++)` 交稿时 `:2786`） | `for (; read < w; read++)` 用直接比较，跨 `int` 翻负那一拍条件恒假 → 丢一拍（`w - read` 的差本身正确，`:2783` 那道"落后超过一圈"的保护不受影响） | 改计数式循环：`int n = w - read; if (n > MoveRingCap - 1) { read = w - (MoveRingCap - 1); n = MoveRingCap - 1; } for (int i = 0; i < n; i++, read++) {…}`（3 行，**不改 `int` 类型**）。改 `long` 同样可行（本项目只出 `win-x64`，无撕裂风险），但改动面更大、收益相同 | **极低**（P3，影响 8ms 采样缺口）。**与 `01-gestures.md` 的 F9 是同一处，汇总勿重复计数** |
| B-06 | `src/InputPlus/Core/Input/HotkeyEngine.cs:794` `TickHold()` + `UI/AppHost.HookHost.cs:626` | 冷启动在 UI 线程 `WaitAny(2500)` | 先建托盘再把 `StartHookHost` 挪到后台线程，握手前本进程自装钩子，就绪后走已有 `DetachHookForHost` 交接。**顺序约束**：必须先 `StartMouseHookThread()`（`KeyboardHook.cs:809`）再建托盘再后台等，否则首滚会落进"钩子未装"分支（见 §二·补 2 跨模块因果） | **中-高**（有交接窗口历史坑，见 `App.xaml.cs:1264-1306` 的长注释） |
| B-07 | `src/InputPlus/UI/Windows/GestureMenuWindow.Cascade.cs:601` / `:620` | CS8604 是**纯告警，逻辑不可达**（据 `audit-gestures` 提示核实）：`TryEntryAt`（`:834-855`）只在 `row?.DataContext is GestureMenuEntry found` 时返回 true，故 `TryEntryAt(...) && entry != null` **蕴含 `row != null`**。我原判"会被 `catch` 吞掉 → 点箭头变成执行那一项"不成立 | 把 `TryEntryAt` 的 `out ListBoxItem? row` **收紧为非空**（`row!.DataContext` 之后 `out row`），两处调用点 `:601`（轮询 down）/ `:620`（`FastClick`）都不必各写一遍 `row is not null`，且不变式写进契约 | **极低**（P3，纯可空性告警，与 B-08 同 species） |
| B-08 | `src/InputPlus/UI/GestureService.cs:2947` | CS8604 是**纯告警，逻辑上不可达**：`:2930` 的锁外快照 `armed = _cornerCandidate` 已用 `hasCandidate: armed != null` 挡住 null，`:2948` 第二次进门又判 `_cornerCandidate == null` 才返回。真正的缺陷是**一致性窗口**——`armed` 是锁外快照，第二次判定读的是**字段**，两者之间 `_cornerCandidate` 可能被换成另一个非空手势，于是执行的是旧快照 | 第二次 `lock` 内 `_cornerCandidate == null` 判定之后补一行 `armed = _cornerCandidate;`（消告警 + 关掉替换窗口，1 行）—— **已修（交稿时 `:2952`，我复核）** | **低**。**与 `01-gestures.md` 的 bug #9 是同一处、同一定位，汇总勿重复计数** |
| B-09 | `README.md:13` | 版本写死 1.5.8.2 | 改 1.7.128；长期由 `release.ps1` 生成这一行 | 零 |
| B-10 | `README.en.md:14` | 写 v5.4.1 且宣称 Win7/x86 支持 | 整行重写为与 `README.md` 同结构 | 零 |
| B-11 | `src/InputPlus/app.manifest:39-40` | 声明 Win8.1 `supportedOS`，与最低 Win10 1809 矛盾 | 删掉 8.1 那条 GUID | 零 |
| B-12 | `.github/workflows/release.yml:72` | 发版前不跑自检 | 在 `出发布产物` 前插 `--selftest` 步骤（不加 `continue-on-error`） | 中：可能立刻红，需先跑通 S1 |

## 八、明确不要做的

1. **不要**为了让 CI 变绿而给 `--selftest` 继续加 `continue-on-error` 或 `|| true`。当前的红是真实信息，把它静音等于把 3,961 条断言彻底作废。
2. **不要**把 `Modules\HoldDrag` 重写。它是可用的工作代码，方向是"逐件换掉影子设施"（S6 的五步），重写会一次性丢掉所有拖拽边界行为。
3. **不要**在 S7（ILSpy 文件标注 + `#nullable disable`）之前动手拆 `QbarWindow`。42 条告警是唯一的安全网，拆的时候没有了就只能靠猜。
4. **不要**为了"进程更干净"急着把钩子宿主拆成独立工程（S11）。`HotkeyEngine` 还挂在 `DispatcherTimer` 上，拆了也 AOT 不了；先做 IPC 版本号这一行。
5. **不要**引入 DI 容器替换现在的"手写有序序列"。顺序契约是已经出过 3 次事故的地方，容器会把"显式的顺序"变成"隐式的解析顺序"。
6. **不要**继续把大类拆成更多 `partial`。`HotkeyEngine` 已经是 12 个 partial / 6,935 行，`AppHost` 10 个 / 5,804 行——拆文件不解决职责，要按"能被单独测"拆**类型**。
7. **不要**对全部 `.cs` 加 `#nullable disable` 来把 54 条告警清零。只对这 4 个反编译产物这么做，其余按可空性逐处修。
8. **不要**在 `release.ps1` 里用 `-t:Rebuild`。`DECISIONS.md` D27-03 有实测：Clean 语义会删掉输出目录再按源文件时间戳拷回（`TinyPinyin.dll` 2020-12-30），在那 19 秒里另一份正在跑的全量会 `FileNotFoundException`。有实例在跑时只许增量构建。
9. **不要**把 `artifacts/`（704 MB）/`dist/`（893 MB）当 git 问题处理——已正确 ignore，`git ls-files` 命中 0。它只是磁盘卫生，加一句 `artifacts/README.md` 说明"可删"即可。
10. **不要**在这个版本上追求 ARM64 / x86 支持。`RuntimeIdentifier` 硬编码 `win-x64`，而两个原生 crate（`ipidx`/`ipglass`）+ `PerMonitorV2` + DXGI 桌面复制都要重新验证；正确动作是**先把 README 的错误承诺删掉**（B-10）。

---

## 九、本轮未覆盖范围（显式声明，防误信）

本次审计的价值在于"哪些结论有证据"，不在于"看起来覆盖了多少行"。下列区域**没有逐段审**，结论只能按"点状抽样"理解：

| 区域 | 行数 | 状态 | 已知风险方向 |
|---|---|---|---|
| `Modules\HoldDrag\**`（17 文件） | 9,572 | **全程零逐段审**。本轮只做结构与影子设施清点（§四 N-05、§六 S6），行为差异交给 `audit-holddrag` 对账 | 自带 `Log`/`Loc`/`AppPaths`/`LanguagePack`/`Native`，异常面与 i18n 均不在宿主自检覆盖内 |
| `UI/Windows/QbarWindow.xaml.cs` | 5,774 | 只读了告警定位段；42/54 条可空告警出自此 | 8 职责、7 个定时器、ILSpy 残留 67 处 |
| `Core/Settings/SettingsStore.cs` | 3,190 | 只读 `:400-510` 的写入链 | 写盘失败路径、加密与迁移的交界 |
| `UI/Windows/GestureMenuWindow.Cascade.cs` | 1,339 | 只读 `:586-625`、`:665-679`、`:834-855`（为核 B-07）；`audit-gestures` 为同一点状覆盖 | 事件轮询 + 悬停展开状态机 |
| `Core/Scripting/*`（Lua） | — | 只核了 `Join` 超时（N-05 的 #12 项） | 沙箱逃逸面未审 |

**给 `audit-holddrag` 的一句话交接**：`Modules\HoldDrag` 9,572 行里最值得先看的三处是 `Core/AltDragSink.cs`（2,481 行，含拖拽挂起与 `SendMessageTimeoutW` 判据）、`Platform/Native.cs`（1,467 行，101 组重复声明里它是大户）、`Platform/LanguagePack.cs`（`LoadAll()` 恒空，整套 i18n 从未工作）。

## 过程说明（必须披露）

- 本轮执行过一次 `dotnet build -c Release -t:Rebuild`（20.9 s，用于取告警基线），**违反了 `DECISIONS.md` D27-03**（`-t:Rebuild` 带 Clean 语义，会伤到同时跑的全量自检）。已改为 `--no-incremental` 复测（结果一致：54 唯一告警 / 0 错误）。若期间有同伴在同一棵 `bin\Release` 上跑全量自检，请重跑一次。
- 未修改 `src/` 下任何文件；`obj/`、`bin/` 为构建产物，已在 `.gitignore`。
- 所有计数命令已随表给出，可逐条复算。
- **本轮可复用的四条审计方法（建议写进终稿收尾，署名 `audit-system`）**：①**引用别人的"最小改法"时，方法名与行号二选一**；选行号就自己再 `grep -n` 核一次方法 —— 我在 X-01 犯过"行号对、方法名不存在（`Detach`）"的错，经 `audit-scroll` 更正为 `Dispose()`。**可执行版**：引用私有/静态方法用 `grep -n "<关键字>" <文件>`，**不要按签名猜**——修饰符（`static`/`partial`/`unsafe`/`extern`）是高频漏网项，`public void` 与 `private static void` 混用的仓里尤甚（本轮实例：`grep "private void EnsurePump"` 得 0 命中，实际是 `private static void`，`CoreLog.cs:145`）。**代价不对称**：找不到只浪费一次查询，**误判正确项会去改一行没坏的代码**，后者更贵。②**"有数"≠"能定位"**：并列的计数必须能回答"为什么是 0"，否则只是把不可见变成不可解。③**摘出来的片段行为 ≠ 上下文里的行为**：引用"某函数/某命令"的行为前，先看它所在**作用域的前置设置** —— 本仓与本次实测最典型的两处是 `$ErrorActionPreference`（`install-to-myself.ps1:29`、`release.ps1:48` 都是 `Stop`，故 `-ErrorAction Stop` 是防御性而非必需）与 `#nullable`（文件级开关会改变同一行代码的告警含义）。我这一轮三次错（`Detach` 配错行号、`Volatile` 撕裂、`-ErrorAction Stop` 必需）**全是同一个病**：只在被摘出来的那一行成立，放回上下文就不成立。④**"`grep` 0 命中"只能否证"字面量存在"，不能否证"可配置/可构造"；要否证后者，得顺着构造链走到用户入口** —— 本轮两次踩反：`grep "private void EnsurePump"` 漏了 `static`，把**对的**引用误判成错的；`grep "caps_lalt_wheelLeft"` 漏了"id 在运行期由 `KeyName.BuildComboEx` 拼出"，把**真能配出来的**绑定误判成死代码（可达性链：`KeysView.Mouse.cs:29-30` 键位页列出"滚轮左拨/右拨" → `KeysView.Inputs.cs:957-963` 拼 combo → `KeyName.cs:400-409` 加上 `lalt` 段、`caps_` 前缀）。两个方向的错相反，所以 0 命中只能当"去查构造链"的提示，不能当证据。
- **§七/§四 的修复状态（截至交稿，`git diff --stat` + 逐点复核；只读，未参与实现）**：**已闭环** B-01（四层，见下条）、B-08（`GestureService.cs:2952` 补 `armed = _cornerCandidate;`）、B-09/B-10（两份 README 头部改为 1.7.128，英文版删掉 x86/Win7 宣称）、B-11（`app.manifest` 删 Win8.1 `supportedOS` 并注明原因）；交叉项 X-01/BUG-8（`_eventsSeen`/`WheelEventsSeen` + 状态行并置）、X-04/BUG-1（`!horizontal` + 钩子让位顺序，`SelfTest.Scroll.cs:404-406` 补 1 条横向断言）。**未动**：B-02/B-03（`UpdateService.cs:547`/`:657` 摘要仍 fail-open）、B-04（`App.xaml.cs:1115` `CleanupLeftovers` 时机）、B-05（`GestureService.cs` 仍是 `for (; read < w; read++)`）、B-06（`AppHost` 未改）、B-07、B-12 / N-03（`release.yml` 仍无自检）、N-04（`release.ps1` 仍无 `cargo build`）—— `git diff --stat .github tools/release.ps1 src/InputPlus/Core/Update/UpdateService.cs src/InputPlus/App.xaml.cs src/InputPlus/UI/AppHost.cs src/InputPlus/UI/Windows/GestureMenuWindow.Cascade.cs` 为空。
- **B-01 已闭环（四层：结构判据 → 体积兜底 → 版本守卫 → 原子落位，我复核三轮）**：①**结构判据**（`tools/install-to-myself.ps1:108-130`）—— 源 exe 同目录有同名 `InputPlus.dll` 就 `throw`。这是**不变量**不是经验值：`PublishSingleFile` + `IncludeNativeLibrariesForSelfExtract` 的单文件产物结构上不留该 dll；fixer 四格实测里"19,637,287 字节的大 exe + 人造同名 dll"只被这一条拒，证明与体积无关。②**体积兜底**（`:132-147`，`$MinExeBytes = 8MB`，实测单文件产物 12.7–19.6 MB）只挡截断/空壳/测试桩，对自动扫描候选与显式 `-SourceExe` 一律生效、**无绕过开关**。③**版本守卫**（源版本从 csproj `<Version>` 反解）落位前 `:152-177`、落位后 `:212-241` 各比一次，不一致即 `throw` 并**自动复原**。④**`staged + move`**（`:203-210`）：先 `Copy-Item` 到 `$target.new`，再 `Move-Item -Force` 同卷改名，与产品更新链同手法（`UpdateService.cs:646` → `:652` → `:688`），失败清残留并 `throw`；`:195` 备份补 `-ErrorAction Stop`（备份失败即中止，否则"没有备份可回滚"会让第③层失效）。**体积守卫与结构判据都是 team-lead / `fix-native-release` 顶回来的、我漏掉的那一类**：`src\InputPlus\bin\Release\...\InputPlus.exe` 实测 **215,040 字节**、`FileVersion=1.7.128`（我复测确认）—— 那是 apphost，代码在同目录 `InputPlus.dll`，`PublishSingleFile` 只在 `dotnet publish` 生效；它能**完全通过版本守卫**，落位后就是"没有 DLL 的壳子、双击无反应、日志显示成功"。故自动扫描目录已从四处收为三处（`:79` `dist-native/dist/artifacts`，摘掉 `bin\Release`），而"同目录有同名 dll"这条判据拦的是**这一整类**，不只这一个实例。fixer 四格实测（部署位未动）：Debug 输出（215,040 + 7.5 MB 同目录 dll）结构性命中；大 exe + 人造 dll 仅结构性拒绝；3 MB 假 exe 无 dll 走体积兜底；真产物 `dist\1.7.125` 两道全过、只在版本守卫 125≠128 失败（**无误杀**）。
- **一处被我误传的机制（已更正）**：我曾说"`Copy-Item` 的错误是非终止型，不写 `-ErrorAction Stop` 就进不了 `catch`"。**在本脚本里不成立** —— `install-to-myself.ps1:29` 已有 `$ErrorActionPreference = "Stop"`，实测（无目标路径 + 全局 Stop）`try/catch` **确实捕获**；换成 `Continue` 才捕获不到。所以 `-ErrorAction Stop` 是**防御性标注**（防止有人删掉顶部那行、或把代码段搬进别的脚本/函数作用域），**不是"必须"**。结论仍保留改动，但理由要写对：这类"注释里的理由是错的"与 README 版本漂移是同一种债（§四 N-06 口径）。连带更正：`tools/release.ps1:149` 的 `Copy-Item` 没写 `-ErrorAction`，**不是缺陷** —— 该脚本 `:48` 同样是 `$ErrorActionPreference = 'Stop'`。
- **旁证（`audit-scroll` 核，我复核）**：`SmoothScrollService.cs:1065-1075` 的 `SameAppOrFamily` 判定分两层 —— `:1067` 整路径 `SameApp` 先判、`:1069` 去扩展名 `StemOf`、`:1072` `SameFamily` **只在 stem 上比**，故"`code.exe` 命中 `codeblocks.exe`"发生在 stem 层、扩展名不参与；这是"跨模块判据要看比较对象落在哪一层"的一个实例 —— **`SameFamily` 自身逻辑没错，错在喂进去的输入已被降维**（`code.exe` → `code`），修法应是让它拿到带扩展名的原始串（或在 stem 相等时再比目录 + 扩展名），**不是去收紧 `SameFamily` 内部的前缀长度**。
