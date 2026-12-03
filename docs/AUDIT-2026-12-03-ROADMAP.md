# Input Plus 全方位审查与优化路线图

- 日期：2026-12-03
- 审查对象：`D:\Local AI\git\Input-Plus源代码`（csproj 1.7.87 / HEAD `bfbd9f7` 提交信息 v1.7.69 / 最新 tag v1.7.33 / 工作区 82 个未提交文件）
- 方法：四个维度并行的只读审查，逐条带 `文件:行号` 证据；不改产品源码、不运行 exe。
- 分报告（按维度，含完整证据与逐项核实表）：
  - [`docs/audit-2026-12-03/01-architecture.md`](audit-2026-12-03/01-architecture.md) — 架构、线程模型、性能、可维护性结构（949 行）
  - [`docs/audit-2026-12-03/02-code-quality.md`](audit-2026-12-03/02-code-quality.md) — 代码质量、并发、P/Invoke、资源、异常（280 行，含 11 个"已判定无问题"猎区）
  - [`docs/audit-2026-12-03/03-test-release.md`](audit-2026-12-03/03-test-release.md) — 测试体系、CI、发布与更新链路（717 行）
  - [`docs/audit-2026-12-03/04-ux-product.md`](audit-2026-12-03/04-ux-product.md) — 首次上手、信息架构、交互语义、可访问性、英文质量、文档

> 与既有审查的关系：`docs/OPTIMIZATION-REVIEW-2026-12-03.md` 已把六大功能逐一对照上游并落地 27 项，
> `docs/UI-CONSISTENCY-AUDIT-2026-12-03.md` 已记录 23 处视觉不一致，`docs/MEMORY-ARCH-REVIEW-2026-12-03.md`
> 已做过内存口径实测。**本文不重复上述结论**，只写它们没覆盖的：系统结构、代码级缺陷、质量护栏、
> 新用户第一分钟、发布工程。

---

## 零、结论摘要

### 五句话

1. **当前最大的风险不是代码质量，是"不可回退"**：54 个版本只存在于工作区，tag 停在 v1.7.33，而 CI 在干净 checkout 上必然构建失败。质量护栏（6,703 条自检断言、104 条告警）在这两个前提下**没有产生过任何信息**。
2. **两个"外来器官"解释了大部分"改不动"**：`Modules/HoldDrag`（9,191 行，自带一套 Log/Loc/AppPaths，其中 i18n 从未工作）与 4 个 ILSpy 反编译产物（`QbarWindow` 4,493 行等，52 条可空告警里 42 条出自这里）。
3. **产品默认值与"尊重用户"自相矛盾**：52 条内置手势**全部默认启用**、41 条绑在右键上（含 `killApp`），而引导页的「跳过」实际是"接受默认值并写入开机自启"（`StartupOn.IsChecked="True"`）。团队在"防御已知风险"上极其扎实，在"新用户第一分钟"上缺设计。
4. **可观测性断在"数字"上**：日志、崩溃上下文、加密通道都有，但没有启动耗时埋点、没有句柄/内存趋势、没有翻译覆盖率门。这个项目最典型的三种回归（BrightnessService 快路径、20 ms 常驻定时器、空闲 CPU）**都只能靠运行时数字发现**。
5. **性能的主要矛盾已经不在算法，在"进程边界"**：冷启动把 UI 线程挂在第二个 .NET 进程的冷启动上（最坏 2.5 s），415 KB 的设置图启动时完整加载两次，钩子宿主每次配置变更再全量解析一次。

### 一句话优先级

> **今天 30 分钟**：提交+打 tag、两行闸门（`SetLastError` / 自检数据目录）、手势预判快照（1 行回归）、关掉 41 条右键手势的默认开关、Lua 单脚本槽。
> **本周半天**：让 CI 能绿（补两条 `cargo build`）、给 `iphook.dll` 补齐四处守卫。
> **两周**：自检 harness 三态化 + 首批 10 条真单测、启动埋点、设置单次加载、英文 640 处补齐。

### 规模基线（本次实测，供后续对照）

| 指标 | 数值 |
|---|---|
| C# / XAML | 446 个 `.cs` / 191,930 行；13,788 行 XAML（56 个） |
| 自检代码占比 | `SelfTest*.cs` 29,697 行 / 49 文件 = **15.5%** |
| Rust | `iphook` 1,318 / `ipidx` 2,982 / `ipglass` 2,330 行 |
| Release 告警 | 104 条 = **52 条唯一**（WPF 会为 `*_wpftmp.csproj` 再算一遍），42 条在 `QbarWindow.xaml.cs` |
| 常驻唤醒面 | `DispatcherTimer` 187 处、`Thread.Sleep` 267 处、稳态 6 条周期唤醒 |
| 异常面 | `catch {}` 733 + `catch (Exception` 1,103；空 `catch { }` 377 |
| P/Invoke | 483 个 `DllImport` / **0** 个 `LibraryImport`；10 组同名 Win32 声明重复 |
| 测试钩子侵入 | 558 处 `*ForTest/*ForRender`，分布在 **93 个生产文件**；`IncludeDiagnostics` 出厂 true |
| 配置体量 | `settings.json` 415,731 字节，启动加载 2 次 |
| 界面文案 | `en-US.json` 4,777 条；XAML 键 1,182 个中 **245 个缺译**，加 C#/硬编码/手势名/浮层共 **≥640 处中文** |
| 版本真相 | csproj 1.7.87 / HEAD 提交信息 1.7.69 / tag 1.7.33 / README 头部 1.5.8.2 |

---

## 一、P0：今天到本周（低成本、高后果）

排序原则：**先恢复"可回退"，再恢复"能被发现"，最后才是优化本身。**

| # | 维度 | 问题 | 证据 | 最小动作 | 成本 | 收益 |
|---|---|---|---|---|---|---|
| **1** | 发布 | 82 个未提交文件（+5,101/−496）是 v1.7.34–1.7.87 的**唯一副本**，tag 停在 v1.7.33 | `git status --porcelain \| wc -l` = 82；`git describe` = v1.7.33-2-gbfbd9f7 | `git add -A && git commit && git tag v1.7.87`（不发版也要打） | 10 分钟 | 从"一次误 checkout 丢 54 个版本"变成"随时可回" |
| **2** | CI | `build.yml` 只编 `ipidx`，而 csproj 在 Release 下对缺失的 `ipglass.dll` 直接 `Error` → build 必红，`selftest` job（`needs: build`）**从未执行** | `.github/workflows/build.yml`（仅一条 `cargo build`）；`InputPlus.csproj:182-185` | CI 补 2 条 `cargo build --release`（`src/ipglass`、`src/iphook`） | 半天 | 让 6,703 条断言第一次有机会产生信息 |
| **3** | 构建 | `iphook.dll` **四层漏洞叠加**，缺库即静默退回托管钩子：**①文档层** `BUILD.md` 0 次提及 → 按文档构建的人不知道要编；**②产物层** `CopyToPublishDirectory="PreserveNewest"` 只比 mtime，不比"是不是这次编的" → 11 月编的旧 dll 能跟着 12 月的 exe 发出去；**③构建层** 无 `EnsureIpHookNative`（`ipidx`/`ipglass` 都有）；**④自检层** "可加载"是无条件断言（这半会红），但"已接管"被 `if (hook.NativeMode)` 门住 → **"dll 在、能加载、但没接管"永远绿**；而这条闸从未被拉下过（CI 必红 → `--selftest` 在发布产物上从未执行） | `InputPlus.csproj:137`（`PreserveNewest`）、`:173-185`（只有两个 Target）；`grep -ic iphook BUILD.md` = 0；`tools/publish-release.ps1`；`SelfTest.Input.cs:2694`（无条件）`:2696-2698`（被门住） | ①加 `EnsureIpHookNative`（Release 缺则 Error，8 行）②BUILD.md 补一节 ③自检去掉 `if (hook.NativeMode)`，改成"dll 在就必须真接管"的无条件契约 ④发布脚本 publish 前强制重编 + 断言 dll mtime 不早于本次构建 | 1 小时 | 保住 v1.7.68 的四项原生修复（Win 组合键 disguise、vk×16 掩码吞键表、numpad scancode 归一、事件泵 wait）——**缺库时它们整批不生效**，且 `KeyboardHook.cs:570` 那句"失败就是退回，不会变差"已过时，需加现况说明 |
| **4** | 代码 | 便携模式（`INPUTPLUS_DATA`）下跑 `--selftest` 会**通过隔离闸门**并把**真实** `settings.json` 写成空壳 | `SelfTest.Settings.cs:971`（判 `DataDirIsRedirected`）`:982`；`ActionQueue.cs:109/161/177` | 闸门改判 `AppPaths.DataDirIsSelfTest`（1 行） | 5 分钟 | 保住便携用户的全部配置 |
| **5** | 代码 | `SendMessageTimeoutW` 声明漏 `SetLastError = true`，`IsForegroundHigherIntegrity()` 读到的是**上一次任意 Win32 调用的残留错误码** → UIPI 探路随机答是/否 | `NativeMethods.cs:784` → `InputSender.cs:373-375` | 补 1 个属性 | 5 分钟 | 让"前台是否更高权限"这个决定变确定 |
| **6** | 并发 | **已存在的静默降级，且是本轮引入**：G1 把预判搬到线程池后，worker 遍历 `settings.Gestures`（活 `List`，循环体内还 `EnsurePattern()` 写对象），界面线程同时增删 → `集合已修改` 被 `Swallow` 吞掉 → **同 try 块的 `PickStroke`/`MatchImmediate` 一起作废 → 标了"立即执行"的手势这一次静默不触发**，日志只有一条 Swallow。本质是 G1 把 P0-4「设置图跨线程无快照」原样搬回（当时只修了 `SyncService`） | `GestureService.cs:2738-2752`（捕获点）`:3352-3364`（`Candidates` 遍历活集合） | `foreach (var g in settings.Gestures.ToArray())`（**1 行**，`Candidates` 是 static，4 个调用点全受益）+ 写一条自检，**先在当前代码上跑成 FAIL** 再修 | 10 分钟 | 消掉"立即执行手势偶尔不灵"这条无日志可查的故障；同时把"先有会红的测试"这个习惯立起来 |
| **7** | 交互 | 52 条内置手势**全部默认启用**，**41 条绑右键**，含 `强制退出 = killApp`；引导页一个字没提手势 | `Assets/gestures-builtin.json`（实测 52/52 启用，right 41 / middle 9 / x1 2）；`GestureModels.cs:316`；`BuiltinGestures.cs:62`；`OnboardingWindow.xaml:78-144` | ①首次安装只启用 5–8 条无破坏性的 ②引导页增加一页"手势开关" ③`killApp` / `Ctrl+W` 类默认不给右键 | 2 小时 | 消除"装完第一次右键拖动就关了我的标签页"这一卸载理由 |
| **8** | 交互 | 引导页「跳过」与 Esc **不是跳过，是接受默认值并落盘**：`StartupOn.IsChecked="True"` + `OnSkip → Finish()` 直接写 `StartWithWindows` 与 `OnboardingDone` | `OnboardingWindow.xaml:104`；`OnboardingWindow.xaml.cs:68/70-88` | 跳过 = 只保留主题，不写自启与手势 | 1 小时 | "取消"不再等于"同意"；顺便避免不知情写入开机启动项（杀软告警来源之一） |
| **9** | 代码 | 拖拽挂起判定两处都错：`fuFlags = 0u`（全仓唯一不带 `SMTO_ABORTIFHUNG` 的一处）+ 拿 `painted == IntPtr.Zero` 当超时信号（`WM_SYNCPAINT` 正常也返回 0）→ 健康窗口三帧后必被误判 | `AltDragSink.cs:1526`（对照 `:1226`/`:1311`、`AltDrag.cs:250/694` 都带 ABORTIFHUNG） | ①补 `SMTO_ABORTIFHUNG` ②改用 `GetLastWin32Error() == 1460` 判超时 | 半天（含实测） | 日志不再谎报，卡死窗口不再白等 3×120 ms |
| **10** | 架构 | 冷启动把 UI 线程挂在第二个 .NET 进程的冷启动上：`StartHookHost()` 同步等 `WaitAny(2500)` | `App.xaml.cs:983` → `AppHost.cs:491` → `AppHost.HookHost.cs:568` | 先建托盘，再把 `StartHookHost` 挪到 Background；握手前主进程自己装钩子，就绪后走已有的 `DetachHookForHost` 交接 | 1 天（有交接窗口历史坑） | 双击→托盘 ~718 ms → 200–300 ms |
| **11** | i18n | 英文界面残留 **≥640 处中文**：XAML 1,182 个键缺 245、C# `Loc.T` 缺 254、硬编码 86、手势名 52、浮层 10；自检只校验"英文包没有汉字"，**不校验"界面用到的键都有译文"** | [`04-ux-product.md`](audit-2026-12-03/04-ux-product.md) §七；`SelfTest.I18n.cs` | ①自检加"覆盖率门"（界面键 ⊆ en-US 键）②按报告清单分批补译 | 3 天 | 英文版从"没翻"变成"能交付" |
| **12** | 安全 | Lua 沙箱**没有指令数上限**，5 s 只是"放弃等待"（`worker.Join(5s)` 超时后线程继续跑）→ `while true do end` 永久占一个核，每跑一次多一条，重启才恢复 | `LuaRunner.cs:195-209`、`:229`；`grep InstructionCountLimit` = **0**（本机 MoonSharp 2.0.0 符号表实测无此 API，只有 `AttachDebugger`/`DebuggerAction`） | **A 档（必做）** 单脚本槽：`static SemaphoreSlim(1,1)`，已有一个在跑就拒绝并提示"上一个脚本还没停下来"；**B 档（可选）** `AttachDebugger` + `GetAction(ip)` 自数指令，超限抛异常弹栈（开销待测） | 10 行 | 死循环最多占一个核、可被下一次点击发现，不再累积 |

---

## 二、P1：两周（结构性收益，但需要设计）

| # | 维度 | 问题 | 证据 | 动作 | 风险/前置 |
|---|---|---|---|---|---|
| 13 | 架构 | 415 KB 设置图启动**加载两次**；钩子宿主每次配置变更再全量解析（解密+反序列化+Sanitize+Normalize+3 迁移） | `App.xaml.cs:861` 与 `:886`；`HookHost.cs:66`、`:327-351`；`SettingsStore.cs:189-299` | ①两次合并为一次 ②迁移挂 `SchemaVersion` 只升级时跑 ③宿主改收 8 字段 CFG 快照 | 1–3 低；4 需逐键对齐 |
| 14 | 架构 | `HotkeyEngine` 用 `DispatcherTimer` → 逼钩子宿主外挂 20 ms tick 补丁；"Core 不依赖 WPF"不成立（22–30 个 Core 文件引用 WPF） | `HotkeyEngine.cs:701/1055`、`:675-686`；`HookHost.cs:302-307` | 抽 `ITickSource`（主进程 Dispatcher / 宿主 ThreadPool），删公开 `TickHold()` | 触碰长按状态机，靠 `--selftest --only=Hold` + 双模式手测 |
| 15 | 架构 | 没有组合根：初始化是 5 段手写有序序列（`OnStartup` 1,310 行 / 22 处"必须在…之前"、ctor、`Start` 40 步、`ReloadAll` 30 步、`Dispose` 18 步），顺序契约只在注释里，已 3 次因此出事故 | `App.xaml.cs:54`；`AppHost.cs:69/442`；`AppHost.Settings.cs:385` | 先做机械部分：44 个 `--xxx` 诊断外提为 `IDiagnosticCommand[]`；再做阶段表 + 每步耗时日志 | 低（纯机械），44 个入口需逐个人工验 |
| 16 | 测试 | 0 个 C# 测试工程，仓库连 `.sln` 都没有；1,150 处 `*ForTest` 接缝说明逻辑本来够得着 | `*Test*.csproj` 无结果；`SelfTest*.cs` 5,130 处 Check | 建 `tests/InputPlus.Tests`（net10.0-windows/UseWPF/xunit）+ 1 行 `InternalsVisibleTo`；先写 30 条**不需要真机**的（优先挡已发生过的 4 类事故） | 纯增量，零产品风险 |
| 17 | 测试 | 自检 harness 三个缺陷：①41 条断言写死 `true` 当通过 ②一个用例抛异常 → 后续 238 个不跑 ③CI 下无法区分"跳过"与"通过" | `SelfTest.cs:699`（`T()` 无 try/catch）；`build.yml:61` `continue-on-error` | `Skip(reason)` 三态 + `T()` 包 try/catch 记 `[ERROR] 方法名` 继续 + CI 下"跳过数>0 即失败" | 低 |
| 18 | 发布 | 更新后无健康校验、无自动回滚；`CleanupLeftovers()` 在换版后**首次启动就删** `*.old-*.exe` | `UpdateService.cs:725`、`:634/645` | `update-pending.json` 两阶段：新版 60 s 健康后删标记；下次启动发现标记还在 → 自动退回 + 拉黑 24 h | 80 行，收益极高（"发了个起不来的版本"） |
| 19 | 安全 | 更新摘要与二进制**同渠道同信任域**，且 `expectedSha256` 为空时**直接跳过校验**；exe 未签名 | `UpdateService.cs:656` `if (expected.Length > 0)` | ①空摘要 fail-closed（5 行）②Authenticode（OV）+ GitHub Artifact Attestation | 证书成本；先做 ① |
| 20 | 发布 | `Version` / `FileVersion` / `AssemblyVersion` 三处可漂移（`CurrentVersion` 读 `AssemblyVersion`） | `InputPlus.csproj:31-35`；`release.yml` 只比 `<Version>` | `<FileVersion>$(Version)</FileVersion>` 等 2 行 + 1 条单测 | 零 |
| 21 | 交互 | 引导讲完三步就结束，**从不验证"它现在能不能用"**：钩子被安全软件拦下时，用户看到的是"装了个没用的软件"，只有日志知道 | `OnboardingWindow.xaml.cs:70-88`（Finish 里只 `Notify`） | 完成页加一次"按住触发键试一下"的真实检测（复用 `KeyTestView` 的判据），失败给三条具体处置 | 低；直接减少"装了没反应"类反馈 |
| 22 | 交互 | 「文件对话框浮层」默认开、每个保存对话框都出现，设置却埋在「Qbar 面板」页第 1050 行，导航无入口 | `QbarSettingsView.xaml`（约第 1050 行） | 导航新增独立项，或并入"窗口与浮层"分组 | 低 |
| 23 | 交互 | 16 个视图 / 15 个导航项**按模块排**不按意图；「触发键与层」（自述"理解全部快捷键的钥匙"）排第 7；「设置」页混装外观/按键行为/数据维护 | [`04-ux-product.md`](audit-2026-12-03/04-ux-product.md) §二 | 按"打字 / 鼠标 / 搜索 / 启动器 / 系统"重排一级导航；「设置」拆成外观、行为、数据三页 | 中；先做导航分组不动页面内容 |
| 24 | 交互 | 「按键映射」页**会自动把窗口撑大**再缩回；键帽文字 6.5/8.5 DIP 且外层 Viewbox 无缩放下限 → 1366 屏 + 125% 缩放下有效字号可低到 4–6 DIP | `KeysView.xaml`（键帽与 Viewbox） | 页面改为可滚动而非改窗口尺寸；键帽设最小字号 + 允许换行 | 中 |
| 25 | 交互 | 两处破坏性操作与全产品纪律相反：「重新加载配置」**会顺手解除"暂停"**但不告知；「清空统计」**无确认** | `SettingsView.xaml.cs`（重新加载）；`AboutView`/统计入口 | 前者在确认文案写明副作用；后者补二次确认 | 低 |
| 26 | 交互 | 同一功能多组别名：别名替换 / 文本片段 / 热字串；文件对话框浮层 / 浮条 / 文件搜索（已有记录的"Qbar 三名"之外又 3 组） | [`04-ux-product.md`](audit-2026-12-03/04-ux-product.md) §四 | 先定术语表，再统一界面文案与搜索关键词 | 低（纯文案） |
| 27 | 交互 | 同步（测试/上传）**没有忙态与进度**：已有 `SemaphoreSlim` 不会重复上传，但点下去没反应、失败只有一行字 | `BackupView.xaml.cs` | 按钮进入 busy 态 + 进度 + 结果 Toast（复用索引进度条那套） | 低 |
| 28 | 代码 | 4 个最大文件是 ILSpy 反编译产物（Tab 缩进、`bool flag`/`num2` 特征）；52 条告警根源在此 | `QbarWindow.xaml.cs:517`、`GesturesView.xaml.cs`、`AltDragSink.cs`、`QbarExpandWindow` | 第一步只加文件头 `#nullable disable` + 注释（告警 104→0，**恢复告警信号价值**）；第二步随拆分逐块手写 | 第一步零风险 |
| 29 | 代码 | 两处空 catch 有实害：①`IsOverExpandButton` 吞 NRE → 点"展开"箭头变成执行那一项 ②退出期 `RequestSave` 吞 `ObjectDisposedException` → 本次改动不存在 | `GestureMenuWindow.Cascade.cs:671`；`AppHost.cs:207/352` | ①`if (row == null) return false;` ②`catch (Exception ex) { CoreLog.Error(...) }` | 低 |
| 30 | 代码 | 10 组同名 Win32 声明重复、属性不一致**已造成第 5 条 P0** | `NativeMethods.cs:375` vs `Platform/Native.cs:748` | 收敛到 `NativeMethods` + 加自检（反射比 `SetLastError`/`CharSet`/`EntryPoint`） | 低-中 |
| 31 | 安全/隐私 | `HotkeyEngine.Bindings` 把用户输入**明文**写进 `%TEMP%\clp-snippet-last.txt`：前/后各 64 字符、256 KB ≈ **约 1,750 次展开的完整历史**；同一段回调里还有 `Thread.Sleep(20)`×N 的回删循环与一次跨进程 `WM_GETTEXT`，全压在 **300 ms 硬超时**内，且无开关（只有 try/catch） | `HotkeyEngine.Bindings.cs:124-138`、`:343-381`（调用链 `KeyboardHook.cs:852`→`HotkeyEngine.cs:590`→`KeyEvents.cs:441`→`Triggers.cs:719/731`） | ①把这 4 次文件 IO 移出钩子回调（复用 `CoreLog` 内存队列 + 后台泵）②`INPUTPLUS_TRACE_SNIPPET=1` 才写 ③只记长度不记正文 + 改名 + 启动清旧文件 | 低。**与 #3 强耦合**：有 iphook 时这段在 `iphook-pump` 线程；缺库退回托管钩子后它就落回键盘关键路径 |
| 32 | 可观测性 | 启动链**零耗时埋点**：全仓唯一启动数字是 csproj 注释里的 718 ms 与 CHANGELOG 的 180 ms；两个 `Stopwatch` 都在 `--pick-test/--selection-test` 分支 | `App.xaml.cs:115/139`；`csproj:73-74` | `OnStartup → StartupPipeline → Host.Start() → 首帧` 各打一行 `[boot] <stage> <ms>`，用 `TickCount64 - Process.StartTime` 计（含 hostfxr/WPF 初始化） | 低；是后续所有性能优化的前提 |
| 33 | 测试 | `--trace` 是明文按键记录（VK 名 + 前台窗口标题），2 MB 滚动但**无时间上限**；`--gesture-import` 整表覆盖真实手势且无备份 | `KeyboardHook.cs:368`；`CliFlags.Usage:65` | trace 加 10 分钟/5000 条自动过期 + 首行警示；导入前自动 `.bak-<时间戳>` | 低（同时消除"被 EDR 当键盘记录器"） |

---

## 三、P2：一个月到一季度（结构性重构）

| # | 维度 | 问题 | 动作 | 前置 |
|---|---|---|---|---|
| 34 | 架构 | `QbarWindow` 一个类型 = 8 个职责（视图/原生玻璃合成/输入路由/IME 状态机/查询编排/建议/右键菜单/图标），100+ 字段 7 个定时器 | 按"能被单独测"拆 6 个类型：Pane / Presenter / ImeController / ResultMenu / ResultItem / GlassSurface；先做 Ime 与 Menu | 先完成 28 |
| 35 | 架构 | `Modules/HoldDrag` 9,191 行自成一体：`Platform/LanguagePack.LoadAll()` 恒返回空、`Loc.Apply` 全仓无调用点 → 那套 i18n **从未工作**，27 处 `Loc.T` 只服务日志 | 按依赖序：①删 LanguagePack、Loc 收成转发 ②`Log`→`CoreLog` ③`AppPaths`→`Core.AppPaths` ④`KeysUtil`→`KeyName` ⑤`Native` 去重 | ①②③ 极低；④ 中 |
| 36 | 架构 | 钩子宿主与主进程是**同一个 exe/程序集**（77 MB 干 5 MB 的活）；IPC 无版本无 ack，配置靠文件 mtime 轮询 | 协议 v2（HELLO 带 ver、ACT 带 seq、CFG 快照）；拆分 `InputPlus.HookHost` 工程 + NativeAOT | 先完成 14 |
| 37 | 性能 | Qbar 首开在 UI 线程建 4,493 行窗口 + 建 DXGI 桌面复制；非文件部分的查询（~470 行打分）也在 UI 线程同步跑且无埋点 | 先给 `RunQuery` 两段加 `Stopwatch` 打进 Profile；首开改"输入框先可见、玻璃异步补" | 先有 32 |
| 38 | 性能 | 86 个 `DispatcherTimer` 创建点 / 187 处引用，4 个 8 ms 定时器，稳态 6 条常驻唤醒 | 合并为 100 ms 心跳 + deadline 队列；复用 `IdleReclaimer` 的"按 key 复用" | 低 |
| 39 | 交互 | 核心页屏幕阅读器信息为零（`KeysView` 1 处、`QbarWindow` 0 处），高对比度完全不响应（`SystemColors` 用量 0） | 先给核心控件补 `AutomationProperties`；高对比度单独立项 | 中 / L |
| 40 | 文档 | README 1,304 行 / 109 KB / 22 节 / 无目录 / 单行最长 943 字符；英文版缺「平滑滚动」「按住拖拽」两整节 | 拆成 快速开始 / 功能参考 / 故障排查 / 开发者；README 只留前两屏 | 低 |
| 41 | 发布 | 缺 .NET 10 桌面运行时 → **英文原生 MessageBox**，无中文无品牌 | `InputPlus-Setup.exe` 引导器（半天） | 低 |
| 42 | 代码 | `GestureService.Attach()` 非幂等（无条件 `+=` 四个事件，无 `-=`）；采样环跨笔残留 1 个陈旧点；`_moveWrite` 是 `int`（约 24 天翻负） | 补 4 行 `-=`；写侧加 `_moveGen`；改 `long` | 零 |

---

## 四、系统级判断（跨模块，单看任何一个模块都看不出来）

1. **护栏的顺序错了。** CI 必红 → `selftest` 从不执行 → 6,703 条断言、"自检全过"、"104 条告警"这三类信号全部失效。**任何覆盖率工作都必须排在 CI 修好之后**，否则只是往一个不读的表里加行。
2. **"外来器官"是维护成本的主要来源，而不是"文件太大"。** `Modules/HoldDrag` 与反编译产物都带着自己的世界（自有 Log/Loc/AppPaths/命名风格/缩进），它们不与宿主共享基础设施，所以既不能被宿主的自检覆盖，也不能被宿主的重构带动。处理方向是"收编"（逐个换掉影子设施），不是"重写"。
3. **默认值反映的是作者视角，不是新用户视角。** 同一个团队写出了全产品最扎实的破坏性操作确认文案（逐条写清"丢什么/留什么/能不能撤销"），却把 41 条右键手势默认打开、把引导页的"跳过"实现成"同意"。**防御已知风险的能力很强，设计"第一分钟"的能力偏弱**——这不是代码问题，是缺一条"新用户走一遍"的验收线。
4. **加密做得比排障做得彻底。** 日志与崩溃上下文都是 `CLP2:` 密文，只有 `LogExport` 能解；这本身是正确取舍，但缺少"一键导出诊断包"。今天的 `InputPlus Data\` 下有 5 份 `crash-context-*.log`（13:58/14:18/14:22/15:01/15:44），我无法判断是开发期强杀还是真崩溃——**这正是可观测性缺口的具体形态**。
5. **版本真相有四处，且没有一处是权威。** csproj（1.7.87）、HEAD 提交信息（1.7.69）、最新 tag（1.7.33）、README 头部（1.5.8.2）。发布工程应当先收敛到"tag 即真相"，其余全部从 tag 派生。
6. **测试与产品代码互相绑架。** 558 处 `*ForTest` 钩子侵入 93 个生产文件，`IncludeDiagnostics` 出厂 true，于是产品行为可以被一个 `static` 字段改掉（`WindowBindingService.LaunchInterceptForTest` 置上就真的不启动程序）；反过来，自检需要这些钩子，又限制了把静态类改成可注入实例。**这两个约束必须一起解**。
7. **"三处都写了，三处都没生效"是这次的典型失败模式。** `iphook.dll` 的守卫在 csproj 注释、BUILD.md、发布脚本、自检四处都有痕迹，但没有一处真正拦住缺失；同一模式还出现在 `IncludeDiagnostics`（注释说"最小体积时用"，从没人用）和自检的"跳过即通过"（41 条）。**建议把"约束必须落在一个会被执行的地方"当成工程纪律**：要么构建期 Error，要么 CI 门禁，要么自检 FAIL——注释不算。
8. **本轮 27 项优化已经产生了 1 个回归（第 6 条）。** 这不是否定那批改动，而是说明"改并发行为"目前没有回归网：那 27 项里至少 6 项动了线程/定时器/钩子，验证方式却全是"编译通过 + 真机试一下"。
9. **钩子数量已经收敛，不必再当成问题。** 稳态是 1 条键盘钩子（原生 `iphook`，失败退回托管）+ 2 条鼠标钩子（引擎共享给手势与滚动、HoldDrag 自有），仅在录键与文件对话框期间临时多加。上一轮 G5 已消掉重复的那一条——这点值得写进文档，避免下次又被当成优化项重查。

---

## 五、产品级机会（不只打磨，是可验证的新东西）

| 机会 | 用户价值 | 最小验证方式 |
|---|---|---|
| **统一命令面板** | 现在 6 个搜索入口、回车行为各不同（执行/跳转/绑定/过滤/填框），用户只记得住一个。统一成一个输入框 + 前缀语法 + 结果区按类型分组，把"搜索/执行/绑定"的差异藏进结果项 | 先用帮助页一页把 6 个入口画成一张对照表，看有几个能被同一个框吃掉；再选 2 个做合并原型 |
| **手势安全模式与学习曲线** | 首次只开 5–8 条、按周解锁；冲突检测（同一轨迹绑了两个动作时警告）；支持从 WGestures 2 / StrokesPlus 导入并去重（`gestures-vs-wg2.md` 已有对照） | 统计现有 52 条里有多少条从未被触发（`usage.json` 已有数据），先删/降权"死手势" |
| **功能包分享** | 现在只有整份 `settings.json`（415 KB）可导出；用户想分享"一套 PS 手势"只能给全量配置。做成单个功能包（手势集/宏集/键位方案）可导入可订阅 | 先用现有导入器把"手势"单独导出一次，验证包格式与冲突合并 |
| **便携模式做完整** | `INPUTPLUS_DATA` 已经能用，但没有 UI、没有多设备冲突合并、没有"跟着 U 盘走"的说明 | 在设置页暴露"数据目录"与"切换为便携"，并把冲突策略写成三条规则 |
| **一键诊断包** | 日志是密文、崩溃上下文是密文、配置是密文——用户想说清问题只能截图。做成一个按钮：解密日志 + 配置摘要（不带隐私字段）+ 环境 + 最近 3 次崩溃 | 先实现 `--diag-pack <dir>`，用今天就有的 5 份 crash-context 跑一次 |

---

## 六、分期路线图（含依赖）

```
第 0 批（今天，≤1 小时，互相独立）
  #1 提交+tag ──► 之后所有改动才有 diff 基线
  #4 自检闸门（1 行）      #5 SetLastError（1 行）      #6 手势预判快照（1 行）
  #7 手势默认值 + #8 引导页跳过语义
  #12 Lua 单脚本槽（10 行）

第 1 批（本周，半天）
  #2 CI 补 cargo build ──► 质量护栏的前提
  #3 iphook 四处守卫（csproj / BUILD.md / 发布脚本 / 自检）
  #20 版本单点

第 2 批（两周）
  #32 启动埋点 ──► 后续性能项的唯一裁判
  #13 设置单次加载（依赖 #32 量化）
  #14 ITickSource ──► #36 的前置
  #16 首批 10 条单测 + #17 harness 三态化（依赖 #2）
  #11 英文 640 处 + 覆盖率门
  #28 反编译文件标注 ──► #34 的前置
  #9 拖拽判定（需实测）+ #29 两处空 catch + #30 Win32 收敛
  #31 明文片段日志 + #33 trace 过期
  #21 引导验收 + #22 浮层入口 + #27 同步忙态

第 3 批（一个月）
  #15 组合根（先做诊断外提）→ #10 冷启动重组
  #18 更新两阶段 + #19 fail-closed
  #23 导航重排 + #24 键帽字号 + #25 危险操作 + #26 术语统一

第 4 批（一季度）
  #34 Qbar 拆分 → #37 首开体验
  #35 HoldDrag 收编
  #36 宿主独立工程 + AOT
  #38 定时器合并 → #39 无障碍 → #40 文档重构 → #41 安装引导器 → #42 手势小修
```

**四条硬依赖**：`#2 → #16/#17`（CI 不绿，测试工作无意义）；`#32 → #10/#13/#37`（没有埋点就是凭感觉优化）；`#14 → #36`（不先解掉 DispatcherTimer，宿主无法 AOT）；`#28 → #34`（不先标注就拆 4,500 行反编译产物，等于边拆边猜）。

---

## 七、明确**不要**做的

1. **不要**整体重写，也**不要**引入 DI 容器——会把现在"写在注释里的顺序契约"变成"更隐式的容器解析顺序"，而顺序问题正是已发生 3 次事故的根因。
2. **不要**把大类继续拆成更多 `partial`：`HotkeyEngine` 已经是 11 个 partial / 5,337 行，拆文件不解决职责问题；要按"能被单独测"拆类型。
3. **不要**为了"提交 <100 MB"让 UI 进程空闲退出：WPF 的分层窗口提交内存在窗口销毁后不归还，只有进程退出才归零——换来的是每次唤出重新付一遍首帧成本。
4. **不要**在钩子回调里加锁、做 IO 或 `Dispatcher.Invoke`；现在的 `Monitor.TryEnter(_gate, 20)` 与无锁单生产者采样环是正确方向（第 31 条正是把这个纪律补全）。
5. **不要**把 `HotkeyEngine` 搬进 `iphook`（D13 已论证）；**不要**动 `InputSender`/`InputSafety` 的补发逻辑（v1.6.0→1.6.1 的教训还热着）。
6. **不要**照抄 SmoothScroll 的 `REALTIME` 优先级或全局 `SPI_SETWHEELSCROLLLINES`。
7. **不要**打开 `set_del_docs_ratio_before_merge(0.3)`（2026-11-25 实测 22.6 GB / CPU 417%），也**不要**把合并线程降到 1。
8. **不要**在没有 `[boot]` 埋点之前"凭感觉优化启动"——本轮所有启动数字都标了"推断"。
9. **不要**给所有 `.cs` 加 `#nullable disable` 来把 104 条告警清零：只对反编译产物这么做，其余按可空性逐处修。
10. **不要**把 `artifacts/`（427 MB 本地反编译产物）当成 git 问题处理——它已在 `.gitignore`、`git ls-files` 为 0，属于磁盘卫生，加一句 `artifacts/README.md` 说明"可删"即可。

---

## 八、验证方式

| 改动类别 | 验证 |
|---|---|
| 版本/构建 | `git describe --tags` 与 csproj 一致；干净 clone 后 `dotnet build -c Release` 通过；`grep -a iphook.dll` 确认原生库进包 |
| 自检与单测 | `cargo test --release`（ipidx）；`dotnet test tests/InputPlus.Tests`；`--selftest` 在 CI 下"跳过=0 且 失败=0" |
| 启动/性能 | `[boot]` 各阶段耗时；`GetGuiResources` + `WorkingSet64` 的 `--perf-idle` 采样；空闲 10 s CPU |
| 手势 | 快画/慢画/画一半停 3 s/组合手势/录制；钩子装不上时的退回路径；**预判期间编辑手势表**（第 6 条） |
| 拖拽 | 健康窗口 vs 3 s 不处理消息的假窗口各拖一次（验证 `ERROR_TIMEOUT` 判定） |
| 更新 | 构造一个"启动即崩"的假版本，确认 60 s 后自动回滚 |
| 界面 | `--render` 逐页离屏对比（结构度量 + 像素双轨）；英文界面走一遍全流程 |

---

## 附录 A：P0 证据索引（可点开核对）

| # | 文件:行 |
|---|---|
| 1 | `git status --porcelain`；`git describe --tags` |
| 2 | `.github/workflows/build.yml`（build job 仅 `cargo build` in `src/ipidx`）；`src/InputPlus/InputPlus.csproj:182-185` |
| 3 | `InputPlus.csproj:173-185`；`BUILD.md`（0 次提及 iphook）；`tools/publish-release.ps1`；`SelfTest.Input.cs:2698` |
| 4 | `SelfTest.Settings.cs:971`、`:982`；`ActionQueue.cs:109`、`:161`、`:177` |
| 5 | `NativeMethods.cs:784`；`InputSender.cs:373-375` |
| 6 | `GestureService.cs:2738-2752`、`:3352-3364` |
| 7 | `Assets/gestures-builtin.json`；`GestureModels.cs:316`；`BuiltinGestures.cs:62`；`OnboardingWindow.xaml:78-144` |
| 8 | `OnboardingWindow.xaml:104`；`OnboardingWindow.xaml.cs:68`、`:70-88` |
| 9 | `AltDragSink.cs:1526`；对照 `:1226`、`:1311`、`AltDrag.cs:250/694` |
| 10 | `App.xaml.cs:983`；`AppHost.cs:491`；`AppHost.HookHost.cs:568` |
| 11 | [`04-ux-product.md`](audit-2026-12-03/04-ux-product.md) §七；`en-US.json`（4,777 条） |
| 12 | `LuaRunner.cs:195-209`、`:229` |

## 附录 B：本次审查判定"无问题"的猎区（下次不必重查）

- 无锁环缓冲的可见性/撕裂（`GestureService.cs:2108` `Volatile.Write` 与 `:2184` `Volatile.Read` 配对，`:2190` 用 `Cap-1` 避开正在写的槽位）。
- 事件订阅泄漏（UI 5 处 `+=` 均有配对 `-=`；`ShellIcons.cs:916` 在 static 构造，`InputSafety.cs:168/177` 有 `Interlocked.Exchange` 幂等闸）。
- GDI/HICON/HBITMAP 句柄（12 个创建点逐一对表，含 `SelectObject` 还原与大小图 `DestroyIcon`）。
- `ArrayPool` 租借/归还（`WgStroke.cs:267-342`，`try/finally` 正确）。
- `Thread.Sleep` 的两处热点写法（`QbarWindow.GlassLoop:1479` 每个 continue 路径有兜底 Sleep；`GestureService.cs:892` 在 ThreadPool 而非回调）。
- `FolderPeek.cs` / `WheelGestureSession.cs` / `Core/Native.cs` 删除后**零残留引用**，可安全提交。

## 附录 C：可直接上 CI 的拦截规则

| 规则 | 拦什么 | 实现 |
|---|---|---|
| 分层守卫 | `Core/` 新增 `using System.Windows`（白名单除外） | Roslyn 分析器 / CI grep + 白名单，只拦增量 |
| 禁用 API | 钩子回调体内 `Thread.Sleep` / `lock` / `Dispatcher.Invoke` | Roslyn 分析器，当前违规数 0，适合直接上 |
| 声明一致性 | 同名 Win32 导出的 `SetLastError`/`CharSet`/`EntryPoint` 不一致 | 反射比对（自检里已有同类实现可复用） |
| 翻译覆盖率 | 界面用到的键 ⊆ `en-US.json` | 自检一条，纳入 CI 门禁 |
| 测试门禁 | `--selftest` 在 CI 下"跳过=0 且 失败=0" | `build.yml` 断言 |
