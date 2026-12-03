# Input-Plus 架构 / 性能 / 可维护性结构审查（2026-12-03）

- 审查对象：`D:\Local AI\git\Input-Plus源代码`（`bfbd9f7` v1.7.69 + 82 个未提交改动；csproj 写 1.7.87）
- 审查范围：分层与依赖方向、组合根与生命周期、进程与 IPC、线程模型、性能、可维护性结构、横切关注点
- 方法：只读代码审查（446 个 `.cs` 里 grep 出的行号均为当前工作区实际行号）+ 引用既有文档的**实测**数字。
  **未运行 `InputPlus.exe`**（本机已有实例占用键盘钩子）。
- 与既有报告的关系：
  - `docs/OPTIMIZATION-REVIEW-2026-12-03.md` + `docs/OPTIMIZATION-DONE-2026-12-03.md`（27 项功能对照）**不重复**；
  - `docs/MEMORY-ARCH-REVIEW-2026-12-03.md`（内存口径、预热、索引、宿主瘦身）**不重复测量结论**，
    只在"它的建议是否落地、落地后是否还有结构性问题"这一层提；
  - `docs/CODE-REVIEW-2026-10-22.md`（13 项）只在"结构性问题导致它复发"时引用。
- 约定：**[实测]** = 有既有文档的实测数字；**[推断]** = 从代码路径推出的结论，附验证方法。

---

## 零、结论摘要

| ID | 优先级 | 一句话 | 证据 |
|---|---|---|---|
| A01 | **P0** | 冷启动被"第二个 .NET 进程"串行阻塞：UI 线程最多等 2500ms 才建托盘/窗口 | `App.xaml.cs:983` → `AppHost.cs:491` → `AppHost.HookHost.cs:568` |
| A02 | **P0** | 415KB 的设置对象图在启动时被**完整加载两次**；钩子宿主每次配置变更再完整解析一次 | `App.xaml.cs:861`+`:886`；`HookHost.cs:66`/`:341` |
| A03 | P1 | "Core 不依赖 WPF"不成立（22 个 Core 文件引用 WPF），最痛的一处是 `HotkeyEngine` 用 `DispatcherTimer`，逼宿主外挂一个 20ms tick | `Core/Input/HotkeyEngine.cs:701`、`HookHost.cs:302-307` |
| A04 | P1 | 没有组合根：初始化是 5 段**手写有序序列**（OnStartup / ctor / Start / ReloadAll / Dispose），顺序契约只写在注释里，已因此出过 3 次事故 | `App.xaml.cs:54`、`AppHost.cs:69/442`、`AppHost.Settings.cs` ReloadAll |
| A05 | P1 | 钩子宿主与主进程是**同一个 exe / 同一个程序集**，因此不可能裁剪/AOT；IPC 协议无版本、无 ack，配置靠文件 mtime 轮询 | `App.xaml.cs:220`、`HookHost.cs:264-279` |
| A06 | P1 | 仓库最大的 4 个文件是 **ILSpy 反编译产物**（44 处 `//IL_xxxx` 标记），`artifacts/decomp/` 还留着整套反编译工程 | `UI/Windows/QbarWindow.xaml.cs:517`；`git log 3b62148` |
| A07 | P1 | `QbarWindow` 一个类型承担 8 个职责（视图/玻璃合成/输入路由/IME/查询编排/建议/右键菜单/图标解析） | `UI/Windows/QbarWindow.xaml.cs`（4493 行）|
| A08 | P1 | Lua 沙箱**没有指令数上限**，超时只是"放弃等待"，死循环脚本永久占一个核 | `Core/Scripting/LuaRunner.cs:195-209`、`:229` |
| A09 | P2 | 86 个 `DispatcherTimer` 创建点、187 处引用，没有调度抽象；4 个 8ms 定时器 | `grep` 结果见 §5.4 |
| A10 | P2 | Qbar **首开无预热**：UI 线程上建 4493 行窗口 + 建 DXGI 桌面复制；查询的非文件部分也在 UI 线程 | `QbarWindow.xaml.cs:2114`、`:1395`、`:3177-3191` |
| A11 | P2 | `Modules/HoldDrag` 仍是"模块内自成一体"：自带 Loc/Log/AppPaths/KeysUtil/LanguagePack，其中 `LanguagePack.LoadAll()` 恒返回空、27 处 `Loc.T` 只服务日志 | `Modules/HoldDrag/Platform/LanguagePack.cs:20`；`Modules/HoldDrag/Loc.cs:20-38` |
| A12 | P2 | 诊断文件 `%TEMP%\clp-snippet-last.txt` **明文**写入用户输入尾巴与前台进程，与本程序"静态数据一律加密"的目标冲突 | `Core/Input/HotkeyEngine.Bindings.cs:124-138`、`:360-381` |
| A13 | P2 | 更新包摘要与下载地址来自**同一份** GitHub 响应，没有独立签名 → 只防损坏，不防投毒 | `Core/Update/UpdateService.cs:416`、`:660` |
| A14 | P3 | 事实性全局单例的最小集合是 5 个（SettingsStore / QbarIndex / InjectionBridge / InputSender / CoreLog），其余 33 个静态可写成员是测试缝，可以先不动 | `SettingsStore.cs:11`、`QbarIndex.cs:29`、`InjectionBridge.cs:37` |
| A15 | P1 | **原生键盘钩子层没有构建守卫（四层漏洞）**：文档不提（`BUILD.md` 0 命中）、产物无版本判据（`PreserveNewest`）、构建不拦（无 `EnsureIpHook`）、自检放行（"在但没接管"整块跳过）→ 发布包里这层可以不存在或过期 | `InputPlus.csproj:137`、`BUILD.md`、`SelfTest.Input.cs:2694/2696`；四层表见 `03-test-release.md` §5.6.1 |

> 一句话：**功能层面已经打磨得很细（27 项 + 内存 P0 都落地了），剩下的问题全部集中在"边界"上——
> 进程边界（A01/A05）、线程边界（A03/A08/A14）、类型边界（A06/A07/A11）、启动边界（A02/A04）。**

---

## 一、分层与依赖方向

### A03 · "Core 不依赖 WPF"是一句不成立的自我约定

**位置**
- 断言原文：`Core/Settings/SettingsStore.cs:47-50`（"Core 层不引用 WPF，所以由上层注入一个 marshal 函数"）
- 反例（22 个文件引用 WPF 命名空间）：
  - `Core/Input/HotkeyEngine.cs:701`（`new System.Windows.Threading.DispatcherTimer`）、`:1055`
  - `Core/Memory/IdleReclaimer.cs:39/78`（`Dictionary<string, DispatcherTimer>`）
  - `Core/FileDialog/FileDialogBarService.cs`（`DispatcherTimer` + `Window`）
  - `Core/Windows/ScreenPlacement.cs`（入参是 `Window`）、`Core/Windows/WindowSummonAnimator.cs`（对 `Window` 播动画）、`Core/Windows/OverlayWindowStyle.cs`
  - `Core/Icons/*`（`ImageSource`/`BitmapSource`）、`Core/Text/TextMetrics.cs`（`FormattedText`）
- 只有 2 个文件是真的只用到 WinForms：`Core/FileDialog/DialogE2E.cs`、`Core/Text/SelectionWatcher.cs`

**现象**
"Core"这个词在这个仓库里指的是**命名空间**，不是**可移植的层**。实际的分层是
`Core = 不含 Window 子类的代码`，而 `UI = 含 Window 子类的代码`，两者共享同一个程序集、同一套 WPF 依赖。

**根因**
单程序集 + 无项目边界 ⇒ 没有任何编译期力量阻止 `Core` 里 `using System.Windows`。
注释里的约定只能靠人守，而 22 个文件说明它没守住。

**最痛的一处不是"不干净"，是它直接造成了一个运行期补丁**：
`Core/Input/HotkeyEngine.cs:675-686` 的注释自己写着——
"主程序里这活由 DispatcherTimer 干，但宿主进程**没有 WPF 消息循环**，那个计时器根本不会滴答"，
于是 `Core/HookHost.cs:304-307` 必须自己起一个 `System.Threading.Timer(20ms)` 去调 `engine.TickHold()`。
也就是说：**因为 Core 偷用了 WPF 的调度器，宿主不得不手工模拟一个调度器**。
这正是 `CODE-REVIEW-2026-10-22.md` 里 BrightnessService 那条教训的同构版本
（"两条路径的初始化契约不一致"）：主进程靠 Dispatcher 驱动，宿主靠外挂驱动，两条路的语义迟早分叉。

**建议动作（最小、可分批）**
1. 定义 `Core/Input/ITickSource { void Post(Action a, int intervalMs); }`（或更简单的
   `IHoldTicker.Start(Action onTick, int ms)/Change(int ms)/Stop()`），`HotkeyEngine` 只持有接口；
   主进程注入 `DispatcherTickSource`，宿主注入 `ThreadPoolTickSource`。删掉 `TickHold()` 这个公开补丁口。
2. 把 `Core/Windows/{ScreenPlacement,WindowSummonAnimator,OverlayWindowStyle,OsdBandSurface}` 移到 `UI/Windows/`（它们本来就是 UI 基础设施）。
3. 把 `Core/Icons`、`Core/Text/TextMetrics` 里的 WPF 类型换成"输出 BGRA 缓冲"的签名，图片解码留在 UI 侧。
   这一步**不急**，前两步做完就能让"Core 不依赖 WPF"变成可验证的（对 `Core/` 加一条 CI 检查：禁止 `using System.Windows.Media` 等）。

**预期收益**
- 解锁 A05 的宿主瘦身（没有 WPF 类型混杂，宿主工程才可能 `PublishAot`）；
- 长按判定只剩一条实现路径，消掉"宿主里长按不生效"这类只在特定模式下出现的 bug 类；
- 新增一条可自动化的架构护栏（比注释可靠）。

**回归风险**：中。触碰的是长按状态机（`CheckHoldThreshold`），而它被
`SelfTest.Input.cs` 的 `TestHoldThreshold` / `TestContinuousVolumeRepeat` 覆盖着。
`--selftest --only=Hold` 必须全过，另外要手动验"按住触发键不放 3 秒"在**两种模式**下都进层。

**验证方式**：`--selftest --only=Hold`；`--hooktest` 结束后用 `--trace` 看宿主侧
`TRIG 1` 是否在按住后 ~200ms 到达（现在要靠 20ms 外挂定时器，改造后应完全等价）。

---

### A14 · 事实性全局单例：只有 5 个需要变成实例，其余 33 个是测试缝

**位置**
- `Core/Settings/SettingsStore.cs:11` `public static class`，静态可变状态 `:38-42`
  （`_pendingSave` / `_debounce` / `_queuedJson` / `_writerThread` / `WriteSignal`）、`:51` `Marshal`、`:187` `LoadFailure`
- `Core/Qbar/QbarIndex.cs:29` `internal static class`，**30+ 个静态可变计数器**（`:101-172`）构成一套完整状态机
- `Core/App/InjectionBridge.cs:37` `SendLine`（跨进程通道，全局可替换）、`:45` `HostElevated`
- `Core/Input/InputSender.cs`：`SendLevel` / `AcceptInjectedLevel` / `DryRun` / `QuietUntil` / `ForceKeyTyping`（5 个全局可写）
- `Core/CoreLog.cs:27`：静态类 + 一条永不退出的后台泵线程（`:145-177`）
- 其余 **33 个** `static { get; set; }`（`grep` 共 45 个减上面 12 个）都是 `*ForTest` 拦截器，属于**合理的静态缝**，不用动

**现象**
不是"静态类太多"（253 个 static class 里绝大多数是无状态工具类，这是好事），
而是**有 5 个静态类同时承担"生命周期 + 可变状态 + 线程所有权"**。它们的共同后果：
1. 同一进程里无法存在第二份（自检、并行测试、将来多用户/多配置都做不到）；
2. 状态转移散落在各处：`QbarIndex` 的 `_started/_building/_ready/_awake/_armedTicks/_idleTimer`
   在 6 个文件里被读写（`QbarIndex.cs`、`QbarService.cs`、`QbarWindow.xaml.cs`、`ContentIndex.cs`、`ScheduleHookHostRecovery`…）；
3. `SettingsStore.Marshal` 由 `AppHost` 构造函数注入（`AppHost.cs:82`）——**第二个 AppHost 实例会覆盖第一个的 marshal**，
   这在"重新加载配置"路径上侥幸没出问题（`ReloadAll` 不重建 AppHost），但它是纯运气。

**建议动作（最小集合，按性价比排序）**
1. `SettingsStore` → `SettingsStore`(实例) + `ISettingsCodec`(加解密/序列化) + `SettingsWriteQueue`(写线程)。
   实例由组合根持有并注入；`Load()` 的**结果**由组合根缓存（见 A02）。
2. `QbarIndex` → `FileIndex`(实例) + `IndexState`(显式状态枚举，替代 8 个 `int` 标志位)。
3. `InjectionBridge` → `InjectionChannel`(实例)，由 `HookHostConnection` 持有（见 A05）。
4. `InputSender` 的 3 个全局开关（`DryRun`/`SendLevel`/`QuietUntil`）收进 `InputPolicy` 对象；
   `DryRun` 保留静态（它只在测试进程里为真，且 `App.xaml.cs:544` 一次性设置）。
5. `CoreLog` **不动**（它必须在任何对象的构造函数之前可用，改成实例会让日志初始化顺序变成新的坑）。

**预期收益**
- 自检里 `XxxForTest` 的复位样板可以少一大片（现在每个用到的自检都要 `try/finally` 复位）；
- `QbarIndex` 的 8 个 `int` 标志位换成显式状态后，"重复 Start / 半开状态"这类 bug 会在编译期暴露；
- 为将来"便携模式跑两份配置"（现在靠 `INPUTPLUS_MUTEX_SUFFIX` 硬绕）留出正路。

**回归风险**：中高（`QbarIndex` 是纯手写状态机，改动面大）。
建议**只做第 1、3 项**，`QbarIndex` 单独排期。

**验证方式**：`--selftest --only=Qbar`（含 `SelfTest.QbarIndex.cs`）+ `--index-status` 输出与改造前逐字段一致。

---

## 二、组合根与生命周期

### A04 · 没有组合根：5 段手写有序序列，顺序契约只活在注释里

**位置（这是本次审查里证据最密的一处）**

| 序列 | 位置 | 规模 | 顺序契约注释数 |
|---|---|---|---|
| ① 进程启动 | `App.xaml.cs:54-1104`（`OnStartup`，1310 行） | 44 个 `--xxx` 诊断分支 + 20 个有序步骤 | **22 处**"必须在…之前" |
| ② 装配 | `AppHost.cs:69-312`（构造函数） | 建 12 个服务 + 9 处 `SettingsChanged +=` | 6 处 |
| ③ 启动 | `AppHost.cs:442-733`（`Start()`） | **40 个有序步骤**，5 个 `DispatcherTimer` | 11 处 |
| ④ 重载 | `UI/AppHost.Settings.cs:385` `ReloadAll()` | 30 个步骤 | 3 处 |
| ⑤ 收尾 | `UI/AppHost.Shell.cs:78-113`（`Dispose`） | 18 个有序释放 | 0 处（**顺序仍然是有讲究的**） |

**现象：这些顺序契约不是理论风险，它们每一条都对应一次真实故障。** 抽出几条最典型的：

| 注释原文（省略号处为省略） | 对应事故 |
|---|---|
| `App.xaml.cs:973-977`"`--trace` 必须**在 `Host.Start()` 之前**打开…以前这里是 Start() 之后才开追踪，那几行因此永远写不进明文 trace" | 排查时看不到钩子选型 |
| `AppHost.cs:447-449`"这一句以前只挂在 `ReloadAll()` 里，而启动根本不走 `ReloadAll` —— 于是用户那条空壳记录**依然**每次重启都还在" | 空壳绑定清不掉 |
| `AppHost.cs:714-719`"音频接口必须在**动作队列这条 STA 线程**上建…让界面线程抢先创建的话，动作队列之后就在跨线程用别人的指针 —— 未定义行为" | COM 公寓错配 |
| `AppHost.Settings.cs:402-409`"Suspended 要**一起**复位，三个功能一个都不能漏。以前只复位 Engine：用户点过'暂停'之后再点'重新加载配置'，引擎活了，但手势/滚动/按住拖拽还挂在 true" | "功能莫名全没了" |
| `AppHost.cs:488-489`"宿主进程通过环境变量继承是否追踪按键（`--trace` 只设了主进程的开关，而钩子在宿主里）" | 必须早于 `StartHookHost` |
| `CODE-REVIEW-2026-10-22.md` P0-1 补充段：`BrightnessService.AddTarget` 快路径漏 `EnsurePump()` | "按亮度键屏幕不动" |

**根因**
`AppHost` 同时是**容器**（持有 20 个服务字段）、**组合根**（决定构造顺序）、
**事件总线**（9 个 `SettingsChanged` 订阅）、**门面**（UI 只通过它访问功能）、
**生命周期管理器**（Start/ReloadAll/Dispose）——五种角色一个类。任何一种角色变化都会牵动另外四种。

**建议动作：显式启动阶段表（不引 DI 容器）**

把 `OnStartup` 里那 20 个有序步骤抽成**一个数据结构**，而不是一段代码：

```csharp
// App/StartupPipeline.cs
internal sealed record StartupStage(string Name, Action<BootContext> Run, bool Fatal);

internal static class StartupPipeline
{
    internal static readonly StartupStage[] Stages =
    {
        new("os-check",        c => OsGate.Require(),                      Fatal: true),
        new("vault-recover",   c => VaultRecovery.Recover(),               Fatal: false),
        new("single-instance", c => c.Single = SingleInstance.Acquire(),   Fatal: true),
        new("settings",        c => c.Settings = SettingsStore.Load(),     Fatal: true),
        new("migrate",         c => SettingsMigrations.Apply(c.Settings),  Fatal: false),
        new("theme-font-i18n", c => UiEnvironment.Apply(c.Settings),       Fatal: false),
        new("services",        c => c.Host = AppHost.Build(c),             Fatal: true),
        new("hotkeys",         c => c.Host.StartInput(),                   Fatal: false),
        new("shell",           c => c.Host.StartShell(),                   Fatal: false),  // 托盘/窗口：这一步之后才有 UI
        new("background",      c => c.Host.StartBackground(),              Fatal: false),  // 索引/同步/更新
    };
}
```
关键不是"拆文件"，而是三件具体的事：
1. **每一步打一条耗时日志**（`CoreLog.Info($"[boot] {Name} {ms}ms")`）——现在整条启动链**一个测点都没有**
   （唯一的 `Stopwatch` 在 `App.xaml.cs:115`/`:139`，是给 `--pick-test` 用的）。
2. **`UiEnvironment.Apply` 与 `SettingsStore.Load` 各只出现一次**（见 A02）。
3. 声明"哪一步之后可以显示 UI"（上表 `shell` 之前不许 `new Window()`），把 A01 的阻塞点画出来。

44 个 `--xxx` 诊断分支同样外提为 `IDiagnosticCommand { string Flag; int Run(string[] args); }[]`
（MEMORY-ARCH 6.2-2 已建议，**未落地**）。这一步是纯机械迁移，风险最低，收益是 `OnStartup` 从 1310 行降到 150 行左右。

**预期收益**
- 启动耗时可归因（现在只能测到"718ms"这个总数：[实测] `InputPlus.csproj:73-74` 的 5 轮 A/B，"中位数 718ms → 716ms"）；
- 顺序契约从注释变成**数据**，新增一步不需要读懂 1310 行；
- `--render`/`--selftest` 这类"跳过单实例"的分支（`App.xaml.cs:808-822`）可以表达成阶段参数，而不是散落的 if。

**回归风险**：中（44 个诊断入口每个都有人用）。建议分两次：先外提诊断入口（纯机械），再抽阶段表。

**验证方式**：`dotnet build` + 对每个高频诊断入口跑一次
（`--selftest`、`--render`、`--index-status`、`--drag-e2e`、`--glass-diag`、`--dump-triggers`），
对比输出与改造前逐字节一致；启动日志里应出现 10 行 `[boot]`。

---

### A01（P0）· 冷启动把 UI 线程挂在第二个进程的冷启动上

**位置**
```
App.xaml.cs:971   Host = new AppHost(settings, Dispatcher);     // 构造：不建窗口
App.xaml.cs:983   Host.Start();
  AppHost.cs:491      bool hookHostReady = StartHookHost();     // 同步！在 UI 线程上
    AppHost.HookHost.cs:381  HookHostLauncher.TryStart(...)     // Process.Start 起第二个 InputPlus.exe
    AppHost.HookHost.cs:568  WaitHandle.WaitAny(ready, hookFailed, 2500)   // ★ UI 线程阻塞点
  AppHost.cs:498      if (ShowTrayIcon) CreateTray();           // 托盘图标在握手之后才出现
App.xaml.cs:1069-1084  才轮到 ShowQbar / ShowMainWindow
```
而宿主那边要做的准备是（`Core/HookHost.cs`）：
```
:53   new NamedPipeClientStream(...).Connect(5000)
:66   var settings = SettingsStore.Load();      // ★ 解密 415KB + 反序列化 + Normalize + 3 个迁移
:154  new HotkeyEngine(...)
:300  engine.Start()                            // 装 WH_KEYBOARD_LL
:322  SendLine("READY")                         // 到这一步主进程才解开 WaitAny
```

**现象**
用户从双击到看见托盘图标的时间 = 主进程启动 + **一个完整 .NET 进程的冷启动 + 一次 415KB 配置解析 + 装钩子**。
`WaitAny` 的超时是 2500ms，也就是说**最坏情况下界面线程会僵死 2.5 秒**（这段时间连托盘都没有，
任务管理器里表现为"点了没反应"）。这不是罕见路径：`--tray` 开机自启走的正是这条。

**根因**：把"进程间握手"放在了"显示 UI"之前，而握手的另一端是一个完整的 .NET 应用（A05）。

**建议动作（两条，先做 1）**
1. **把 `StartHookHost()` 挪到 UI 出现之后**：`CreateTray()` 先建（它不依赖钩子），
   然后 `_dispatcher.BeginInvoke(Background, () => StartHookHost())`，
   在握手完成前 `Engine.Start(installHook: true)` 先让主进程自己装钩子（现在本来就有这条退路：
   `AppHost.cs:497` 的 `installHook: !hookHostReady`），握手成功后按现有 `ScheduleHookHostRecovery`
   的交接流程（`AppHost.HookHost.cs:676-699`）把钩子交还给宿主。
   —— 这条交接路径**已经存在并且验证过**（宿主崩溃恢复走的就是它），只是没用在启动时。
2. 中期：宿主不再解析完整设置（A02/A05）。

**预期收益（推断，需实测确认）**
按 `InputPlus.csproj:74` 的 718ms 总数，其中握手段保守估计 **200~500ms**；
挪到后台后"双击→托盘图标"应落到 **200~300ms**，最坏情况从 2.5s 降到"钩子稍后可用"。
内存/CPU 无变化。

**回归风险**：中。启动前 1~2 秒内热键由主进程钩子提供、之后交给宿主 —— 交接窗口内**不能两边同时装钩子**
（`AppHost.HookHost.cs:630-631` 注释记录了"按一下打开两个程序"的历史事故）。
必须复用现有的 `DetachHookForHost()` + `HookEngine.HookDelegatedToHost` 语义，不能新写一条。

**验证方式**
- 加 `[boot]` 阶段日志（A04），对比改造前后 `host-handshake` 那一行；
- `--trace` 观察启动后前 3 秒按键是否都能触发动作（不能有"前两秒热键没反应"）；
- 连续 10 次冷启动取样，记录"进程启动 → 托盘可见"（`Get-Process` 无窗口到有窗口不可直接测，
  建议在 `CreateTray()` 里打一条 `[boot] tray {ms}`）。

---

### A02（P0）· 415KB 的设置图被完整加载两次；宿主每变更一次再解析一次

**位置**
```
App.xaml.cs:861   var s = SettingsStore.Load();        // 只为读 Global.RunAsAdmin
App.xaml.cs:886   var settings = SettingsStore.Load(); // 紧接着又完整读一遍
```
`SettingsStore.Load()`（`Core/Settings/SettingsStore.cs:189-380`）每次做的工作：
```
:206-213  DrainWritesLocked()                     // 先把待写的刷盘（可能真的写文件）
:215      Directory.CreateDirectory(DataDir)
:225      SnippetRecovery.SnapshotFile()          // ★ 每天都做：CreateDirectory + File.Copy + Directory.GetFiles().OrderByDescending().Skip(30)
:227      File.ReadAllText(415KB)                 // [实测] D:\software\myself\InputPlus Data\settings.json = 415,731 字节
:231/251  两层解密判定 + AES 解密（LocalCrypto / DataVault）
:265      JsonSerializer.Deserialize<AppSettings>  // AppSettings 2050 行 / 256 个可写属性
:297      Normalize(s)                          // :1582 起，含 :119 SanitizeNulls（★ 全图反射遍历）
:298-299  MigrateBuiltinEngines | MigrateBuiltinWebAndRun | MigrateSendKeysToCustomKey
```
宿主侧同样一份，而且**不是一次**：
```
Core/HookHost.cs:66    var settings = SettingsStore.Load();          // 启动时
Core/HookHost.cs:264   DateTime settingsStamp = SafeStamp();          // 靠文件 mtime 发现变更
Core/HookHost.cs:327-351  while(true){ Thread.Sleep(100); if (stamp 变了 && 距上次 ≥700ms) settings = SettingsStore.Load(); }
```

**现象**
- 启动时同一份 415KB 图被解析两遍（第二遍纯属浪费）；
- 用户在设置页拖滑杆/改数字时，主进程 400ms 防抖写盘（`SettingsStore.cs:34`），
  宿主 700ms 节流重读 —— **每次都是完整的解密 + 反序列化 + 反射 Sanitize + Normalize + 迁移**。
  `HookHost.cs:268-277` 的注释自己写了这个成本（"全量跑一遍要几十毫秒"）；
- 三份副本（主进程 / 宿主 / 自检）之间没有任何"同一份配置"的概念。

**根因**：设置以"全局文件 + 轮询"作为进程间传递机制，而不是一条显式的配置快照消息；
以及启动时"为了一个布尔值读整份配置"。

**建议动作**
1. **立刻可做（1 行）**：`App.xaml.cs:861` 那次读只为了 `s.Global.RunAsAdmin`，
   改成读同一个对象（把 `settings` 提到前面），或让 `Load()` 有进程内缓存
   （`Lazy<AppSettings>`），后续 `ReloadAll()` 显式 `Invalidate()`。—— 省一整次 415KB 解析。
2. **`SanitizeNulls` 只在需要时跑**：它存在的理由是"`JsonSerializer` 对非可空 string 照样赋 null"
   （`SettingsStore.cs:1588-1600`）。正解是 `[JsonRequired]` / `required` + `JsonSerializerContext`（源生成），
   让反序列化本身拒绝 null；退一步可以只在 `JsonException` 时才跑一遍反射兜底。
3. **`SnapshotFile()` 从 `Load()` 里挪走**（它属于"每天一次"的维护任务，不该在每次读配置时枚举目录）。
4. **宿主不再读整份配置**：主进程在设置变更后通过控制管道推一条
   `CFG <版本号> <base64(只含钩子需要的字段)>`（吞键表、层、触发键、改键、设备规则 ——
   大约 8 个字段），宿主只反序列化这一小块。这是 A05 的一半内容。

**预期收益（推断）**
- 启动：省一次完整解析，按注释口径"几十毫秒"，双加载合计 **−30~80ms**（需实测）；
- 稳态：改设置时的宿主重读从"415KB 全量"降到"几 KB 快照"，`HookHost.cs:274` 那条
  "白烧 CPU 和磁盘读"的注释可以删掉；
- 顺带消掉一个隐患：宿主与主进程对"配置是什么"的理解不再靠文件系统时序对齐。

**回归风险**：中低。第 1、3 项几乎无风险；第 4 项要保证"宿主拿到的快照"与"主进程的引擎"在
`--trace` 下逐键一致（尤其是"按应用层"与"设备专属改键"）。

**验证方式**：
- 第 1 项：加 `[boot] settings {ms}` 日志，两次改一次后应只剩一行；
- 第 4 项：`--trace` 下改一次设置，宿主日志应打印"已应用配置快照 vN"而不再出现
  `钩子宿主：已重读配置（设置文件有更新）`；`--selftest --only=Input` 全过。

---

## 三、进程与 IPC 模型

### A05 · 双进程本身是对的，但"同一份 exe"让它付了双份代价，协议也不够硬

**必要性判断（先说结论：双进程该留）**
`Core/HookHost.cs:17-23` 的理由是**实测**得出的，而且论据充分：
低级钩子是托管回调，进程里任何一次 GC 停顿超过 `LowLevelHooksTimeout`(300ms) 系统就静默摘钩。
把钩子放进一个"什么都不做"的进程，是当前技术栈下唯一可靠的解法。
`DECISIONS.md` D13 又进一步把鼠标钩子留在主进程的专用 `TIME_CRITICAL` 线程 —— 也有据可查。
**这套形态不要推翻。**

**问题 1：宿主不是一个"最小进程"，而是同一个 19 万行程序集的第二个实例**
```
App.xaml.cs:220-237   if (--hookhost) { HookHost.Run(...); }
```
即：宿主 = 同一个 `InputPlus.exe` + 同一个 `InputPlus.dll`（445 个 .cs 全在里面，含 WPF、含 29,697 行 SelfTest）。
它只是"不建窗口"。代价：[实测] 76.8MB 工作集 / 28.4MB 提交 / 24 线程
（`MEMORY-ARCH-REVIEW-2026-12-03.md` §3.5），而它干的事只有"装钩子 + 转发事件"。
MEMORY 报告给的 A 档（独立 Exe + `PublishAot`）**未落地**（§十 状态表）。

**为什么 A 档现在做不了**：宿主引用的 `HotkeyEngine` 依赖 `DispatcherTimer`（A03），
宿主引用的 `SettingsStore.Load()` 依赖 `AppSettings` 全图 + `LocalCrypto` + `AppPaths`，
`AppPaths` 又依赖……这棵依赖树把几乎整个 Core 拖进来了。**A03 是 A05 的前置条件，不能跳。**

**问题 2：协议没有版本、没有 ack、没有背压语义**
```
Core/HookHost.cs:29-33   协议注释：ACT / READY / BYE + RELOAD
Core/HookHost.cs:126     ACT\t{action}\t{base64(arg)}     —— 无序号、无 ack
Core/HookHost.cs:102-106 两个 BlockingCollection：显示消息 512 有界丢弃、动作消息无界不丢
Core/App/InjectionBridge.cs:20  INJECT|k:...|m:...        —— 另一套语法，前缀识别
AppHost.HookHost.cs:492-502   兼容旧版："先按新协议解，解不开再按旧协议用"  ← 已经出现过版本漂移
```
主进程与宿主是**同一个 exe**，理论上永远同版本；但现场存在"升级瞬间两端版本不一致"
（`AppHost.HookHost.cs:491-492` 的注释已经踩过），以及"旧宿主进程还在跑、新主进程起来了"
（`Core/HookHost.cs:371-378` 只按 `parentPid` 判活，`IsConnected` 被注释说明不可靠）。现在靠 try/catch 兜。

**问题 3：配置传播走文件 mtime 轮询**（见 A02 第 4 条）

**建议动作**
1. **协议升 v2，一行一条 JSON**（或保留 TSV 但在 `HELLO` 里带 `ver`）：
   ```
   宿主→主:  HELLO {ver, elevated, pid}   /  READY {hookAlive}  /  ACT {seq, id, arg}  /  KEY / TRIG / LAYER  /  BYE
   主→宿主:  CFG {ver, snapshot}  /  CAPTURE {on}  /  SUSPEND {on}  /  ENABLED {on}  /  REHOOK  /  INJECT {inputs[]}
   ```
   加 `ver` 不匹配时**主动**降级（而不是靠 base64 解不开来猜）。
2. `ACT` 加 `seq`，主进程按 `seq` 去重 —— 现在宿主重连后无任何重放保护。
3. 把 `HookHostCommandLimit = 32` 的队列（`AppHost.HookHost.cs:288`）改成"带计数的环形 + 丢弃时告警"，
   现在满 32 条就静默 `return false`，而调用方（`InputSender`）把它当"下沉失败"处理 —— 语义对，但用户看不到。
4. 中期（A03 完成后）：`InputPlus.HookHost` 独立工程，只引用 `InputPlus.Core` 的
   `HotkeyEngine`（无 WPF）+ `iphook`，`PublishAot=true`。

**预期收益**：[实测口径] 宿主 76.8MB → 15~25MB（A 档）/ 5~10MB（B 档）。
协议改造本身不省内存，但它把"宿主重启后的第一秒"从"可能重复执行动作"变成可证明的幂等。

**回归风险**：中高（钩子链路不能出错）。必须保留"旧宿主/旧协议"的读取路径一个版本。

**验证方式**
- 协议：`--selftest` 里已有一条"编码往返"的用例（`InjectionBridge.Encode/Decode` 纯函数）——扩成对 `HELLO`/`ACT` 的往返 + 版本不匹配用例；
- 宿主瘦身：`Get-Process InputPlus` 看两个进程的 `WorkingSet64` / `PrivateMemorySize64`；
- 故障注入：任务管理器杀掉宿主，10 秒内热键应仍可用（现有 `ScheduleHookHostRecovery` 路径）。

---

### A15（P1）· 原生键盘钩子层没有构建守卫：发布包里"这一层可以不存在"，且失败是静默的

**位置（三处缺失，合起来构成一个洞）**
```
InputPlus.csproj:129   ipidx.dll    Content + Condition="Exists(...)"   + Target EnsureIpIdxNative（:173，Release 缺则 <Error>）
InputPlus.csproj:132   ipglass.dll  Content + Condition="Exists(...)"   + Target EnsureIpGlassNative（:182，Release 缺则 <Error>）
InputPlus.csproj:137   iphook.dll   Content + Condition="Exists(...)"   + ★ 没有任何 EnsureXxx Target（grep EnsureIpHook = 0）
BUILD.md              第 1 节教 ipidx、第 1.5 节教 ipglass —— ★ 全文没有出现过 "iphook"（grep -i iphook BUILD.md = 0 命中）
tools/release.ps1     270 行里只是"注释里要求先编 ipidx"，脚本本身从不调用 cargo
```

**现象**
`Content Include` 上的 `Exists` 条件是"有就拷、没有就跳过"，对 ipidx/ipglass 来说这是对的设计（跳过之后有 `Ensure*` 兜底报错）；
但 iphook **既没有 `Ensure*` 兜底，也不在 BUILD.md 里**。于是：

- 开发者按 `BUILD.md` 从零构建 → 编了 ipidx、编了 ipglass、**不知道要编 iphook**；
- `dotnet publish -c Release` → 三个 `Exists` 里两个有文件、iphook 没有 → **构建成功，包里没有 iphook.dll**；
- 运行时 `KeyboardHook.TryStartNative()` → `NativeHook.TryStart()` 返回 false → 静默退回托管钩子
  （`Core/Input/KeyboardHook.cs:566-586`，注释写着"这条路**失败就是退回**，不会变差"）；
- 自检只抓住一半（**初稿这里我说过头了，与 `03-test-release.md` §5.6.1 对账后收窄**）：
  `SelfTest.Input.cs:2694` 的 `Check("原生钩子库可加载", nativeOk, nativeDetail)` 是**无条件**的 ——
  "dll 不在 / 导出不全"**会红**。真正抓空的是"**dll 在、能加载、但没接管**"：
  导出齐但 `TryStart()` 失败 / `CLP_NATIVE_HOOK=0` / 钩子装不上 → `NativeMode == false`
  → `:2696-2698` 那句 `if (hook.NativeMode) { Check("原生钩子已接管键盘", ...) }` **整块跳过**。
- **而且这条闸实际上从未被拉下过**：`--selftest` 在发布产物上运行这件事从来没有发生过
  （CI 的 `build` job 在干净 checkout 上必红、`selftest` job 从未真正执行，见 `03-test-release.md` R3/R4）。

**为什么这是架构问题（而不是发布小毛病）**
"失败就是退回，不会变差"这个判断在 **v1.7.68 之前**成立，现在不成立了。
下面这些能力**只存在于原生层**，退回托管钩子等于整批消失：
- K2 `disguise_win_combo`（`KeyboardHook.cs:591-593` `NativeHook.SetDisguise(true)`）——
  吞掉 Win 组合后补一次 Ctrl，没有它"Win+X 类绑定吞掉后开始菜单照弹"；
- `DECISIONS.md` D13-02 的 vk × 16 修饰键掩码吞键表（"只按 vk 判断会把层里的 Ctrl+C 也吞掉"那个修复）；
- D13-04 的小键盘按扫描码归一（NumLock 关闭时 `numpad7` 绑定失灵那个修复）；
- K1 的事件驱动泵（`iphook_wait`）—— 托管路径回到 `Thread.Sleep(2)` 空转。

也就是说：**发布包里"原生钩子层"是否存在，决定了 D13 + K1/K2/K4 这四项修复是否生效，而这件事没有任何构建期或自检期的保证。**
我在第九节架构图里画的 `iphook.dll` 那一层，在真实发布物里可能是空的 —— 这是本文档里唯一一处"架构图可能与交付物不一致"的地方。

**建议动作（三条，都很小）**
1. `InputPlus.csproj` 补一个与另两个对称的 target（10 行，照抄 `EnsureIpGlassNative` 改名字）：
   ```xml
   <Target Name="EnsureIpHookNative" BeforeTargets="Build"
           Condition="!Exists('$(MSBuildThisFileDirectory)..\iphook\target\release\iphook.dll')">
     <Message Importance="high" Text="缺少 iphook.dll：先在 src\iphook 下跑 cargo build --release（见 BUILD.md）。" />
     <Error Condition="'$(Configuration)' == 'Release'" Text="Release 构建需要 iphook.dll（原生键盘钩子）。" />
   </Target>
   ```
2. `BUILD.md` 补一节 "1.7 编原生键盘钩子（iphook.dll）"，措辞与 1.5 节一致（"没有它程序照跑，但 K2/掩码吞键表/小键盘归一全部退回"）。
3. 把 `SelfTest.Input.cs:2696-2698` 的条件断言改成**契约**（1 行）：
   `Check("dll 在就必须真接管", !nativeOk || NativeHook.IsActive, ...)` —— 语义从"可选能力"变成"dll 在就得生效"。
4. **第四层（`03-test-release.md` §5.6.1 补充，比前三层更隐蔽）**：`csproj:137` 用的是
   `CopyToPublishDirectory="PreserveNewest"`，MSBuild 只比**源文件 mtime vs 目标 mtime**，
   不比"这个 dll 是不是这次从这批源码编出来的"——**一个 11 月编的旧 `iphook.dll` 会跟着 12 月的 exe 一起发出去，
   而且没人能看出来**（`--selftest` 也验不出旧：`ProbeLoadable` 只验能否加载、导出是否齐全）。
   修法：`release.ps1` publish 前对 iphook 强制重编，并在产物断言里加一句
   "dll 的 mtime 不早于本次构建开始时间"。

**预期收益**：D13 + K 批次四项修复在发布物里可从构建期保证；`--selftest` 从"永远绿"变成"能报红"。
**回归风险**：低。唯一代价是"没装 Rust 工具链的人无法 Release 构建" —— 但 ipidx/ipglass 已经接受了这个代价，
且 Debug 仍然只报警告。
**验证方式**：临时把 `src/iphook/target/release/iphook.dll` 改名，`dotnet build -c Release` 应当**失败**；
`--selftest --only=Input` 应当出现一条失败（改造后）。

---

## 四、线程模型

### 现状：线程归属没有书面化，靠"注释 + 惯例"

全仓 `new Thread(` 43 处、`Thread.Sleep` 267 处、`DispatcherTimer` 187 处（86 个创建点）。
下面这张表是**我从代码里读出来的**（仓库里没有这样一张表）：

| 线程 | 创建点 | 优先级 | 拥有的状态 | 谁能碰 |
|---|---|---|---|---|
| UI / Dispatcher | WPF | Normal | 全部 `Window`、`AppSettings` 对象图、**所有 DispatcherTimer 回调** | 任何线程通过 `BeginInvoke` |
| 动作队列 (STA) | `Core/ActionQueue.cs:18-25` | AboveNormal | COM 指针（音量/亮度）、动作执行顺序 | 串行，外部只 `Post` |
| 鼠标钩子 | `Core/Input/KeyboardHook.cs:479/756` | TIME_CRITICAL(15) | 手势采样环、滚动状态、`_gate` | 与 UI 线程共享 `GestureService` 字段 |
| 原生键盘泵 | `iphook`(Rust) → C# 泵 | — | 吞键表、修饰键位图、`WAKE` 事件 | C# 侧有镜像副本 |
| 宿主主线程 | `Core/HookHost.cs:327` | Normal | `settings` 副本、`engine` | 管道线程 + ctl 线程 |
| 宿主 writer | `Core/HookHost.cs:129-152` | Normal | `outQueue`/`actQueue` | 锁 `writeGate` |
| 宿主 ctl | `Core/HookHost.cs:188-260` | Normal | 远程命令（CAPTURE/SUSPEND/INJECT） | 直接改 `engine` |
| 玻璃渲染 | `QbarWindow.StartGlassLoop` | — | `_glass` 句柄、参数 | `_glassLock`，**UI 线程不拿锁** |
| 索引扫描 | `Core/Qbar/QbarIndex.cs:431` | BelowNormal | 文件快照、状态计数器 | 30+ 静态字段 |
| 索引 writer/merge | `ipidx`(Rust) | — | tantivy 句柄 | C# 侧 `WriteGate` |
| 设置写 | `Core/Settings/SettingsStore.cs:507` | BelowNormal | `_queuedJson` | `Gate` |
| 日志泵 | `Core/CoreLog.cs:151` | BelowNormal | `Pending` 队列 | 跨进程命名 Mutex |
| 线程池 | 各 `Task.Run` / `UnsafeQueueUserWorkItem` | Normal | 手势预判快照、图标、建议、UIA | **约定只读快照** |
| Lua | `Core/Scripting/LuaRunner.cs:170` | Normal | 沙箱 | 每次运行一条，超时被弃 |
| Shell STA | `Core/App/HookHostLauncher.cs:197` | Normal | COM `Shell.Application` | 1.5s 超时后弃线程 |

**已经做得好的地方**（不要改）：钩子回调里只做 O(1) 记账（`GestureService.PushMoveSample` 无锁单生产者）、
`PumpHookTraffic` / `ProbeHookOnce` 都是"UI 线程只踢一脚、重活在后台"（`AppHost.HookHost.cs:143-165`、`:196-207`），
`_probeBusy` / `_hookTrafficBusy` 单飞闸 —— 这三处是"曾被拖垮过之后修对的"，是正面样板。

**问题：唯一没有 owner 的东西是 `AppSettings` 对象图。** 它被以下路径同时读/写：
- UI 线程：全部编辑、`SettingsStore.SerializeLocked`（`SettingsStore.cs:537`）；
- 线程池：`GestureService.QueuePreview` 起的 worker，往下走到 `Candidates()`
  （`UI/GestureService.cs:3358-3362`）—— 那里是 `foreach (var g in settings.Gestures)`，
  **遍历的是活集合**，且在循环体里调 `g.EnsurePattern()` 写 `MouseGesture.Pattern`
  （`Core/Gestures/GestureModels.cs:132-146`）；
- 后台：`SyncService` 备份/指纹（靠 UI 线程序列化快照规避，`AppHost.cs:91`）、`SettingsStore` 写线程（只碰 JSON 字符串）；
- 另一个进程：宿主里整份复制。

`SettingsStore.cs:44-48` 那句"对象图只在界面线程被修改"是**唯一**的约束表达，而这里违反了它。

**复核后要修正定性：这不是"潜在风险"，是一条已存在的静默降级路径。**
初稿我说"写的是同一个 string 的幂等值、引用赋值原子，所以只是理论风险"——单看 `EnsurePattern`
这句是对的，但**问题不在写 `Pattern`，在遍历**：

- `AppSettings.Gestures` 是普通 `List<MouseGesture>`（`Core/Settings/AppSettings.cs:1844`，非并发集合）；
- 用户在 worker 跑的同时增/删/导入手势（设置页删除、`GestureImport`、
  `GestureIdentity.RemoveDuplicates` 里的 `RemoveAll`）→ `foreach` 抛
  `InvalidOperationException: Collection was modified`；
- 该异常被 `GestureService.cs:2752` 的 `catch (Exception ex) { CoreLog.Swallow(ex, "后台手势预判"); }` **吞掉**
  → 同一 try 块里的 `PickStroke` 与 `MatchImmediate` 一起作废 → `ApplyImmediate` 不执行
  → **标了"立即执行"的手势这一次不触发**。用户看到的是"手势有时候不灵"，日志里只有一条 Swallow。
- 而且**这是本轮引入的**：`CODE-REVIEW-2026-10-22.md` §二 **P0-4**「设置对象图跨线程共享，没有快照边界」
  当时只修了 `SyncService`；G1 把预判搬到线程池，等于把这个缺陷类原样搬回来了，
  而 `OPTIMIZATION-DONE-2026-12-03.md` 的兼容性说明第 5 条只论证了"后台不会执行动作"，
  **完全没覆盖"后台读的是活对象"**。

**建议动作**
1. **先做 1 行修复**：`GestureService.cs:3358` 的 `foreach (var g in settings.Gestures)`
   → `foreach (var g in settings.Gestures.ToArray())`。`Candidates` 是 `private static`，4 个调用点全部受益；
   手势 <50 条、预判 ≤50 次/秒 → 最多约 2,500 元素/秒 的 Gen0 分配，可忽略。
2. **加强版**（与第 3 项一致）：在 `QueuePreview` 的**界面线程**侧就把候选快照下来传进 worker，
   连 `EnsurePattern()` 的后台写也一起消掉 —— 但要改 `PickStroke`/`MatchImmediate` 签名 3 处，属中等改动。
3. **把上面那张表写进 `docs/THREADING.md`**，并在每个线程创建点上方加一行
   `/// <thread-owner> 本线程拥有 X；外部只能通过 Y 访问`（成本几乎为零，收益是把隐式知识变成可 review 的）。
4. 中期：`AppSettings` 加一条"它是 UI 线程独占对象"的封装（`SettingsAccessor`，所有跨线程访问走
   `Snapshot()`），把注释变成唯一入口。

**预期收益**：消掉"标了立即执行的手势偶尔不触发"这一条无日志可查的故障；
为将来"后台线程做更多事"（A01 的握手、A10 的查询）扫清障碍。
**回归风险**：第 1 项极低（只把遍历改成快照，语义不变）。
**验证方式**：`--selftest --only=Gesture`；另需一条压测——一边画手势一边在设置页反复删/增手势，
期望"要么识别成功、要么明确失败"，不出现"手势没反应且日志只有一条 Swallow"。

---

## 五、性能

### 5.1 冷启动逐段拆解（从代码顺序推，标注实测/推断）

唯一的总量实测是 `InputPlus.csproj:72-75`：**718ms**（5 轮交替取中位数，ReadyToRun 对比实验的对照组）。
另一处是 `CHANGELOG.md:8232` 的旧版 "冷启动到可响应 180ms"（v4.5.88，与当前版本不可比）。
**除此之外，启动链上一个测点都没有** —— 这是本节最重要的一条结论：
不是"哪一段慢"，而是"我们不知道哪一段慢"。

| # | 段 | 代码 | 成本 | 性质 |
|---|---|---|---|---|
| 1 | 运行时 + 单文件装载 | `PublishSingleFile=true`、`IncludeNativeLibrariesForSelfExtract=true`（csproj:79/96） | 80~150ms | 推断（3 个原生 dll 需解压到临时目录） |
| 2 | 系统版本 + vault 恢复 + 首份设置 | `App.xaml.cs:68/175/861` | 15~40ms | 推断（415KB 解密+反序列化+反射 Sanitize） |
| 3 | **第二份设置（纯重复）** | `App.xaml.cs:886` | 15~40ms | 推断 |
| 4 | 主题/字体/语言 | `App.xaml.cs:904/912/920` | 10~30ms | 推断（4774 条语言包 + 字体枚举） |
| 5 | `AppHost` 构造 | `AppHost.cs:69-312` | 20~60ms | 推断（12 个服务、`KeyboardDeviceTracker.Start` 注册 Raw Input、`WarmWebIcons` 排队） |
| 6 | **钩子宿主握手** | `AppHost.cs:491` → `AppHost.HookHost.cs:568` | **200~500ms（最坏 2500）** | 推断（次进程 .NET 冷启 + 415KB 设置 + 装钩子） |
| 7 | 引擎/托盘/定时器/索引上膛/预热排队 | `AppHost.cs:497-733` | 20~50ms | 推断 |

**最大的一块是第 6 段**（见 A01），第二块是第 2+3 段（见 A02）。

### 5.2 空闲态

- CPU：[实测] 空闲 2.25% 单核来自"网页图标预热失败风暴"，已由熔断修复（`MEMORY-ARCH` §P1-2，状态表 ✅）。
  但**新的空闲耗电源已经长出来了**：`CoreLog` 的泵线程每 250ms 醒一次
  （`CoreLog.cs:168 Signal.WaitOne(250)`，且永不退出）、`HookHost` 主循环每 100ms 醒一次
  （`HookHost.cs:329 Thread.Sleep(100)`）、`_hookWatch` 3 秒、`_probeTimer` 60 秒、
  `stuckWatch` 5 秒、`leakWatch` 1 秒、`trimTimer` 60 秒（`AppHost.cs:537/592/624/652`）。
  稳态下主进程有 **6 条常驻周期性唤醒**，宿主 1 条。这些都便宜，但"便宜 × 永不停止"是笔记本待机的敌人。
- 内存：[实测] 托盘空闲 94MB 专用工作集 / 124MB 提交（`MEMORY-ARCH` §十）；宿主 +77MB 未变。

### 5.3 Qbar 打开与搜索

**位置**
```
UI/AppHost.Windows.cs:292-301   EnsureQbar() → new QbarWindow(this, IsLiquid)   // 首次打开才建
QbarWindow.xaml.cs:2114         Open(): ApplyStyle + Show + UpdateLayout + Place + EnsureGlass
QbarWindow.xaml.cs:1395         EnsureGlass(): LiquidGlass.Create + AttachQbar + ApplyGlassParams（★ 首次在 UI 线程同步跑，
                                其中含 DXGI Desktop Duplication 建立）
QbarWindow.xaml.cs:3177-3191    RunQuery(): _host.Qbar.QueryPrepared(...)  ★ 在 UI 线程同步执行
QbarWindow.xaml.cs:608          _queryTimer(45ms 防抖) → RunQuery
```

**现象**
- 第一次 `Caps+Q` 要：解析 4493 行窗口的 XAML + 建 HWND + 建原生玻璃层（含桌面复制），
  全在 UI 线程，**且不预热**（`MEMORY-ARCH` 的 P0-1/P0-2 只去掉了手势覆盖层和对话框浮层，
  Qbar 本来就没预热）。首次估计 200~500ms 才能出第一帧（**推断**）。
- 每次按键：45ms 防抖后，在 UI 线程上跑 `QbarService.QueryPrepared`
  —— 程序/网址/别名/剪贴板/计算/命令/过滤器这一整组（`Core/Qbar/QbarService.cs:336` 起，约 470 行）。
  文件索引那一路是异步的（`StartFileQuery`），并且**有耗时埋点**
  （`QbarSearchOutcome.TranslateMs/SearchMs/RankMs/TotalMs`，`Core/Qbar/Search/QbarSearchEngine.cs:134-137`）；
  **而 UI 线程上这一段没有埋点**。
- 已有目标：[实测口径] `ACCEPTANCE.md:57`"冷启动后唤出启动器，建议 80ms 内出现｜**通过（缓存命中）**"
  —— 注意括号：这个 80ms 是**温启动**。

**建议动作**
1. 给 `RunQuery` 的两段各加一个 `Stopwatch`（≤10 行），把 UI 线程耗时打进现有的 `QbarSearchOutcome.Profile`。
   **先测再改**——现在改任何一行都是猜。
2. 若实测 >16ms：把 `QueryPrepared` 里只依赖设置的纯计算段（299 条内置引擎匹配、URL/路径/数学判定）
   移到后台，UI 线程只做 `ApplyResults`（现有 `_querySeq` 已经具备作废机制，语义现成）。
3. 首次打开延迟：**不预热整个窗口**（那是 +14MB 起），而是
   "首次按下的那一次先显示一个骨架（输入框已可见），玻璃层异步补上" ——
   `EnsureGlass` 已经有"创建失败就退回默认材质"的分支（`QbarWindow.xaml.cs:1422-1445`），
   把它扩展成"先不带玻璃、成功后补画"即可。

**预期收益（推断）**：首次打开从 200~500ms 降至"输入框立刻可见"；稳态按键查询的 UI 线程占用降到 1~2ms。
**回归风险**：中（Qbar 是最高频界面）。**验证方式**：`--qbar-bench` 已有基准入口；
`INPUTPLUS_QBAR_PROFILE=1` 打开分段耗时；`--render` 截 Qbar 各态对比。

### 5.4 手势识别 / 索引 / 浮层渲染

这三块**已经被 `OPTIMIZATION-REVIEW-2026-12-03.md` 逐条覆盖并实施**（G1-G6 / T1-T4 / L1-L5），
本轮不重复。只补两条结构性观察：

1. **手势的输入端已经改对了（钩子采样环 + 无锁），但输出端没有**：识别结果仍然回到 UI 线程
   通过 `GestureOverlayWindow` 画（`ApplyPreviewTitle` → `EnsureOverlay().ShowPassive()`），
   而覆盖层是 `AllowsTransparency=True` 的全屏分层窗口（WPF 走软件合成）。
   `MEMORY-ARCH` §8.6 已指出这条路的内存代价（3×31.64MB）；**性能上它还是"每帧一次全屏合成"**。
   G3 只做了"不重复置顶"，脏矩形被明确留到以后。结论：**这是全仓最后一个"数量级"级别的图形优化点**，
   但它是重写（Direct2D + `UpdateLayeredWindow`），不建议与本轮结构改造并行。
2. **`DispatcherTimer` 没有调度抽象**：86 个创建点、187 处引用（`grep` 实测），
   其中 4 个是 8ms 周期（`Interval = TimeSpan.FromMilliseconds(8)`）。
   8ms 定时器在 UI 线程上意味着"每帧都要抢一次消息循环"。
   `Core/Memory/IdleReclaimer.cs` 已经是一个"按 key 复用定时器"的雏形，但没有被广泛采用。
   建议：把常驻轮询（probe 60s / traffic 3s / stuck 5s / leak 1s / trim 60s / overlay guard 100ms）
   合并到**一个** 100ms 心跳 + 一个 deadline 队列（成本 ≈ 半天，收益是"空闲唤醒"从 6 条变 2 条）。

---

## 六、可维护性结构

### A06 · 最大的 4 个文件是反编译产物

**位置与证据**
```
UI/Windows/QbarWindow.xaml.cs          4493 行   44 处 "//IL_xxxx: Unknown result type (might be due to invalid IL or missing references)"（首处 :517）
UI/Views/GesturesView.xaml.cs          2921 行   17 处同类标记
UI/Windows/QbarExpandWindow.xaml.cs      736 行   7 处同类标记
UI/Windows/QbarTitleHighlight.cs          96 行   2 处同类标记
artifacts/decomp/                      整套 ILSpy 反编译工程（InputPlus.csproj + 全部命名空间目录）
git log: 3b62148 "v1.6.6: …Qbar 按安装包反编译重写外观…"
```
**现象**：`//IL_002b: Unknown result type` 是 ILSpy 在"无法还原类型"时留下的标记。
它出现在生产源码里，等于这份代码**从 IL 回来之后就没再被真正重写过**。
伴随的可读性特征：`((DispatcherObject)this).Dispatcher.BeginInvoke(...)`、
`num` / `flag` / `nint` 变量、`switch` 被还原成 if 链、
`QbarWindow.xaml.cs:62` 的嵌套类 `QbarItem` 里塞了图标解析 + DPI 计算 + 网络 favicon 回退。

**根因**：为了"外观 1:1 复刻"，选择了"反编译 → 手改外观"的最短路径。当时是对的（快），
但**这份代码后来成了最常改的文件之一**（`git log` 里 Qbar 相关提交最密），
而反编译代码的每一次修改都伴随"看不懂为什么要这么写"的风险。

**建议动作（不要重写，要"逐个方法地重新拥有"）**
1. 给这 4 个文件加文件头注释：`// 本文件部分内容由 ILSpy 还原（v1.6.6），修改前请确认原意` —— 成本 4 行，收益是让 review 的人知道该多小心。
2. 以 A07 的拆分为载体，**新写的类型全部手写**，把反编译块留在越来越少的地方
   （先搬"纯数据/纯计算"：`QbarItem`、图标候选、DPI 换算 → 这些能直接写成干净代码并有自检）。
3. 本地清理 `artifacts/`（**427MB**，其中 `verify/` 269MB、`baseline/` 59MB，另有 `InputPlus.prev.exe` 一份旧包），
   并放一份 `artifacts/README.md` 写明"历史产物、不参与构建、可安全删除"。
   **注意：`artifacts/` 已经在 `.gitignore:78`（`git ls-files artifacts` = 0），不需要再改 .gitignore**——
   这里的问题是磁盘卫生与"新人把旧 exe 当现行版本"，不是版本库问题。

**预期收益**：这类文件是"改一处 → 不知为何坏"的主要来源。逐步替换后，Qbar 的每个改动都能被自检覆盖。
**回归风险**：低（纯提取，行为不变）。**验证方式**：`--render` 截图逐页对比 + `--selftest --only=Qbar`。

### A07 · `QbarWindow` 一个类型 = 8 个职责

**位置**：`UI/Windows/QbarWindow.xaml.cs`（4493 行），职责清单（都能指到具体方法）：

| # | 职责 | 代表成员 | 行号 |
|---|---|---|---|
| 1 | 窗口/视图 | `Open` / `ReopenFromFade` / `ApplyRowPalette` | 2114 / — / 3823 |
| 2 | **原生玻璃合成** | `EnsureGlass` / `ApplyGlassParams` / `ApplyGlassVisibility` / `ApplyPanelClip` / `StartGlassLoop` | 1395 / 1598 / 1759 / 515 |
| 3 | 输入路由 | `OnWindowKeyDown` / `OnInputKeyDown` / `OnPanelMouseDown` / `OnPanelMouseMove` / `OnGlobalMouseDown` | 2612 / 2679 / 1878 / 2021 / 1048 |
| 4 | **IME 状态机** | `_imeApplied/_imeKey/_imeRetry/_imeTarget/_imeTaps/_imeNote/_imeTimer/_imeVerify` + `OnCompositionStart/Update/End` | 297-317 / 3116-3157 |
| 5 | 查询编排 | `_queryTimer` / `RunQuery` / `ApplyResults` / `UpdateFacets` / `UpdateDebugPanel` | 608 / 3177 / 3347 / 3469 / 3478 |
| 6 | 搜索前建议 | `_suggestTimer` / `ShowSuggestions` / `OnSuggestionsChanged` | 320 / 3041 / 3401 |
| 7 | 右键菜单 | `_menuActions` / `OnResultsRightClick` / `ShowProperties` | 348 / 4027 / 4255 |
| 8 | 图标解析 | 嵌套 `QbarItem`：`ResolveIconAsync` / `WebFaviconFallback` / `UiDpiScale` | 62-283 |

**现象**：225 个 `private` 声明、100+ 字段、7 个 `DispatcherTimer`。
`x:Name=` 1005 处 vs `{Binding}` 243 处（全仓）说明这不是 MVVM 而是命令式 code-behind，
所以"视图"和"逻辑"根本没法分开——这既是问题也是**现状约束**。

**根因**：Qbar 是"一个窗口解决所有事"的功能（输入框 + 结果列表 + 玻璃 + 拖拽 + 菜单），
需求迭代全落在同一个文件上，而 partial 化（`KeysView` 那样）只是把行数摊开，
**不解决"一个类有 8 个变更理由"**。

**建议动作：按"能被单独测"的边界拆，不按行数拆**
```
QbarPaneWindow.xaml.cs      ≈300 行  仅：XAML 事件转发 + 生命周期（Show/Hide/Place）
QbarPresenter.cs            ≈700 行  查询编排 + 结果状态机（纯 C#，可自检；输入 IQueryService）
QbarImeController.cs        ≈200 行  IME 状态机（10 个字段 + 3 个事件处理全搬走）
QbarResultMenu.cs           ≈250 行  右键菜单（_menuActions 那张表）
QbarResultItem.cs           ≈200 行  嵌套 QbarItem 提出来（图标解析 + DPI）
QbarGlassSurface.cs         ≈400 行  EnsureGlass / ApplyGlass* / StartGlassLoop（原生层门面）
                           ────────
                           约 2050 行，剩 2400 行是纯布局/样式逻辑，可以留给 XAML
```
**先做 `QbarImeController` 和 `QbarResultMenu`**：它们与渲染完全解耦、有明确输入输出、能写自检，
且是历史上出 bug 最多的地方（`_imeShiftedEnglish` v1.7.60~62 那个坑、右键菜单状态残留）。
`QbarGlassSurface` 有原生句柄生命周期，风险最大，放最后。

**预期收益**：Qbar 的改动从"改 4500 行里的某处"变成"改 5 个文件里的 1 个"；
IME 与菜单终于能被自检覆盖（现在必须真跑窗口）。
**回归风险**：中（Qbar 是核心界面）。**验证方式**：`--render` 全态截图 + `--selftest --only=Qbar` +
手测"中英切换/组字中回车/右键菜单连开三次"。

### A11 · `Modules/HoldDrag` 的影子基础设施：里面有一半是死的

**位置**
```
Modules/HoldDrag/  17 个 .cs / 9,191 行
  Loc.cs                    802 行   自带 _current / Changed / LanguagePack 扫描
  Platform/LanguagePack.cs   ~25 行  LoadAll() => new();     ← ★ 恒返回空
  Platform/Log.cs           /  AppPaths.cs  /  Native.cs(114 个 DllImport)  /  Input/KeysUtil.cs(467 行)  /  Input/HookWatchdog.cs
```

**现象**：`MEMORY-ARCH` §6.1 已把它列为"四个影子实现"，但这次能补一个更硬的判据：
**那套本地化从来就不可能工作**——`LanguagePack.LoadAll()` 是空实现（`Platform/LanguagePack.cs:20`），
`Modules.HoldDrag.Loc.Apply()` 全仓**无任何调用点**（`grep "Modules.HoldDrag.Loc"` 只在 `HoldDragService.cs:218` 用于一条日志），
所以 `_current` 永远是 `Zh`。27 处 `Loc.T(...)` 的实际消费者是
`Actions.DisplayName`（只在 `--holddrag-config`/`--drag-e2e` 输出里）、`KeysUtil.DisplayName`（只在日志里）。

也就是说：**这 802 行 + 语言包机制，服务的是"日志里的中文"**，而日志本来就是中文的。
更麻烦的是它给后来者一个错误暗示："HoldDrag 有自己的 i18n"。

**建议动作（按依赖顺序，不要一次并完）**
1. 删 `Modules/HoldDrag/Platform/LanguagePack.cs`，把 `Loc.cs` 收缩成
   `internal static class Loc { public static string T(string s) => Core.Localization.Loc.T(s); }`
   —— 27 个调用点一行不改，行为不变（日志仍然中文），但**第二套状态机消失了**。
2. `Platform/Log.cs` → `CoreLog`（`Modules.HoldDrag/Log.Info` 只有 3 个调用点）。
3. `Platform/AppPaths.cs` → `Core.AppPaths`。
4. `Input/KeysUtil.cs` → `Core.Input.KeyName`（**这一步要小心**：467 行里有 AltSnap 的键位语义，只搬"名字"不搬"匹配"）。
5. `Platform/Native.cs` 与 `Core/Interop/NativeMethods.cs` 的 60 条重复声明合并。

**预期收益**：少一套状态机、少一套日志落盘；`grep` 时不再有两份同名结果；
`Log` 合并后"改了这边的日志那边看不到"这一类坑消失。**不改变任何行为**。
**回归风险**：第 1-3 项极低，第 4 项中（键名/键码语义）。**验证方式**：第 1-3 项只需 `--selftest --only=HoldDrag`；
第 4 项必须跑 `--drag-e2e`（真装钩子、真发按键、量窗口位移）+ `--holddrag-config` 输出逐字对比。

---

## 七、横切关注点

### 7.1 日志与可观测性

**已做对**（不要改）：`CoreLog` 的"调用方永不碰文件"模型（`:94-115` 入队即返回、
`:180-213` 后台批写、`:117-143` 跨进程命名 Mutex、`:250-255` 2MB 轮转）——
这是被"钩子被摘"教训出来的正确设计。`Swallow(ex, scene)`（`:83-92`）给静默异常留了痕，方向对。

**问题**：`Swallow` 的节流是**每场景 60 秒只记第一次**，之后完全静默（`MEMORY-ARCH` §8.3 记录过一次
"10 次/秒的异常风暴在日志里一行都没有"）。修法是退出时汇总一条计数。
另：`catch` 总量 892 处（其中 377 处是真正的 `catch { }`）、`catch (Exception` 1103 处 ——
数量本身不是问题（这个项目到处都是"清理/探测/回退"），问题是**没有任何机制区分"我预期它会失败"和"我不知道为什么失败"**。
建议：给 `CatchScope` 加一个极轻的枚举（`Cleanup / Probe / Fallback / Unknown`），
新代码必须选一个，`Unknown` 在自检里计数（这是 `CODE-REVIEW` P1-1 的自然延续，不要重做一遍）。

### 7.2 崩溃可观测性

`Core/Health/CrashGuard.cs`（146 行）：`MarkRunning`/`MarkCleanExit`/`SaveContext`，
`App.xaml.cs:1297` 把"干净退出"标记放在最后一刻（这个细节做得很对）。
`App.xaml.cs:1209-1214` 的 `OnUnhandled` 会 `e.Handled = true` 并 Toast —— **吞掉所有 UI 线程异常**。
这是有意的（不能因为一个页面的空引用就退出），但它意味着"界面静默降级"是常态。
建议：`Handled=true` 时若同一异常签名 5 分钟内出现 ≥3 次，落一条 `crash-context`（现在只在进程死掉时才留）。

### 7.3 配置迁移

迁移逻辑全部长在 `SettingsStore` 里（`MigrateSendKeysToCustomKey` 64 行、
`MigrateBuiltinEngines` 181 行、`MigrateBuiltinWebAndRun` 49 行、`ResolveLegacyQbarKeyConflicts` 68 行、
`Normalize` 333 行），合计约 700 行"数据修复代码"，**每次 `Load()` 都跑**（`:298-299`）。
另有 `LegacyActionMigration`（`App.xaml.cs:894`）与 `VaultRecovery`（`:175`）。
**结构问题**：迁移没有版本号，靠"跑一遍、看有没有变化"来判断（返回 int/bool），
所以每次启动都在重新验证"这段历史修复是否还需要"。
建议：`AppSettings.SchemaVersion` 已经存在（`:304`），把 `Migrate*` 全部挂到
`if (s.SchemaVersion < N) { ...; s.SchemaVersion = N; }` 下面 —— 跑一次的代码只在升级时跑。
收益不只是启动时间，更重要的是"新增迁移不会被旧数据反复触发"。

### 7.4 i18n 架构

- 现状：**中文整句当 key**，`en-US.json` 4774 条（`src/InputPlus.Localization/Assets/Lang/en-US.json`），
  `zh-CN.json` 只有 59 字节（`{"__name":"简体中文",...}`，靠 `Loc.T` 的"查不到返回原文"兜底，`Loc.cs:103-111`）。
- 优点：改中文界面不需要动 key，`Loc.F` 用 try/catch 兜住占位符写错（`Loc.cs:114-126`），
  `SelfTest.I18n.cs` 已经覆盖了"包完整性 / 占位符 / 热切换 / 令牌刷新"。
- **结构风险**（不是 bug，是将来会咬人的地方）：
  1. **key 里含格式占位符**（如 `"\n\n恢复前的配置已另存：{0}"`）—— 译者把 `{0}` 写成 `{1}` 不会编译失败，
     自检能查（`FormatItem` 正则），但只在跑全量自检时；
  2. **没有覆盖率保证**：新增一句 `Loc.T("…")` 而忘了加英文 → 英文界面露出中文，**只有在截图核对时才发现**
     （`SelfTest.I18n.cs:13` 自己承认"界面到底有没有中文残留，自检查不出来"）；
  3. 1708 个 `Loc.T(` 调用点 vs 4774 条条目 —— 说明有大量条目只被 XAML 的 `{loc:T}` 引用，
     两边的对应关系没有任何工具能校验。
- 建议：加一个**构建期**（不是运行期）脚本，扫描 `.cs`/`.xaml` 里的 `Loc.T("…")` 字面量与
  `en-US.json` 做差集，缺一条就让 CI 报警。这是唯一能把"漏译"从"用户发现"提前到"提交时"的办法。
  同时把"占位符集合一致"也放进同一个检查（现在就靠自检，但自检要跑整个程序）。

### 7.5 安全姿态

| 面 | 现状 | 判断 |
|---|---|---|
| 键盘钩子 | `WH_KEYBOARD_LL` + `iphook` 原生吞键；`--trace` 可把每个键写进日志 | **这是事实上的 keylogger 能力面**。当前缓解：日志加密（`SecureFile`，整体文件一条密文 / 追加日志每批一条密文）、无遥测、`--trace` 需显式开启。 |
| **读别的程序的文本** | `Core/Input/TextMirror.cs:52` 对**前台焦点控件**发 `WM_GETTEXT` 读尾巴（别名展开需要）；`SelectionWatcher` 监听 `Ctrl+C` 拿选区；UIA 读选区 | 能力面比钩子更宽（能读到"用户在某程序里正在打的字"）。**这是杀软误报的结构性原因**（`DECISIONS.md` §七 有专门一章）。 |
| 明文残留 | `%TEMP%\clp-snippet-last.txt` **明文**写 `尾巴=[…] 前台=xxx.exe`（`HotkeyEngine.Bindings.cs:124-138`、`:360-381`） | **与本程序"静态数据一律加密"（`LocalDataProtection`）自相矛盾**。见 A12。 |
| 本地数据 | `settings.json` 用 `LocalCrypto`（本机密钥，`CLP2:` 前缀）或 `DataVault`（用户密码）双层加密；DPAPI 缓存密钥 | 好。`VaultRecovery`/`vault.pending.json` 的断点续做（`App.xaml.cs:173-185`）做得比大多数商业软件细。 |
| 更新 | `asset.Digest`（sha256）来自**同一份** GitHub API 响应，落位前二次校验（`UpdateService.cs:660`），并清 `Zone.Identifier` | 防损坏 ✅，**防投毒 ❌**（无独立签名/Authenticode 验证）。见 A13。 |
| 脚本沙箱 | MoonSharp `Preset_HardSandbox`（无 io/os/dofile/load/require），只暴露 `ip.*` | 沙箱边界选对了，**但没有 CPU 上界**。见 A08。 |
| 提权 | 默认普通权限；用户显式勾选才 `runas`；提升后注入下沉到 medium IL 宿主（`HookHostLauncher` 三条路，含 1.5s 超时防 COM 挂死） | 设计得很认真。`CLP_SKIP_ELEVATE=1` 的自救通道（`App.xaml.cs:866`）是个好细节。 |

### A08 · Lua 沙箱没有 CPU 上界（P1）

**位置**：`Core/Scripting/LuaRunner.cs`
```
:49    TimeoutMs = 5000
:170   var worker = new Thread(() => Execute(state, code)) { IsBackground = true }
:195   if (worker.Join(TimeoutMs)) return ...;
:202   state.Abandon();                    // "先通知脚本线程收手"
:207   Error = "脚本运行超过 5 秒，已放弃（线程还在后台收尾，下次别写死循环）"
:229   new Script(CoreModules.Preset_HardSandbox | CoreModules.ErrorHandling)
```
**现象**：`Abandon()` 只是立一个标志位，靠 `ip.sleep` 等 API 调用去检查。
**纯 Lua 循环（`while true do end` / `for i=1,1e9 do end`）永远不会调用任何 API**，
于是那条线程会**以 100% 单核一直跑到进程退出**。每跑一次这样的脚本就多一条。

**根因**：把"超时"实现成"调用方不等了"，而不是"让脚本停下来"。

**先纠正一个我自己的错误（初稿写错了，已由缺陷审查侧复核）**：
初稿建议的 `script.Options.InstructionCountLimit` **在 MoonSharp 2.0.0 上不存在，写了编译不过**。
实测依据（对本机发行版 DLL `src/InputPlus/bin/Release/.../MoonSharp.Interpreter.dll` 做符号扫描）：

| 符号 | 出现次数 |
|---|---|
| `InstructionCountLimit` / `InstructionCountCheckInterval` / `Debugger_ForceInstructionCount` | **0 / 0 / 0** |
| `AttachDebugger` / `DebuggerAction` / `DebuggerCaps` / `CanDebugSourceCode` | 1 / 1 / 1 / 1 |
| `GetAction` / `GetDebuggerCaps` / `SignalExecutionEnded` / `SignalRuntimeException` | 1 / 1 / 1 / 1 |
| `UseLuaDebugger` / `MaxInstructions` / `Thread.Abort`（全仓） | 0 / 0 / 0 |

即：2.0.0 只有**调试器钩子**，没有"指令数上限"这个选项，也没有 `DebuggerAction` 的 abort 语义。

**建议动作（两档，第一档必须做）**

**A 档 · 版本无关的硬闸（10 行，推荐先做）**——把损失从"每次 +1 个满载核"压到"恒定最多 1 个"：
```csharp
private static readonly SemaphoreSlim Slot = new(1, 1);   // 全局单飞

public LuaRunResult Run(...)
{
    if (!Slot.Wait(0))
        return new LuaRunResult { Ok = false,
            Error = Loc.T("上一个脚本还没停下来（纯 Lua 死循环无法中断），请重启程序后再试") };
    try { ...现有 worker + Join(TimeoutMs) + Abandon() 逻辑... }
    finally { /* worker 真正结束时 */ Slot.Release(); }   // 注意：超时路径下由 worker 的 finally 释放，不能用 using
}
```
效果：用户最多浪费一个核，不会每次重跑再叠一个；且"第二个脚本跑不动"这件事**是可见的**，
而不是像现在这样静默叠加。

**B 档 · 真正的上界（可选，需实测开销）**——用 2.0.0 确实存在的调试器钩子自己数指令：
```csharp
script.AttachDebugger(new InstructionBudget(5_000_000));   // 实现 ILuaDebug.GetAction(int ip, SourceRef)
// GetAction 里累加 ip；超预算就 throw new ScriptRuntimeException("指令数超限") 把解释器栈弹出来
```
2.0.0 的 `DebuggerAction` **没有 abort 动作**，只能靠从 `GetAction` 抛异常跳出解释器。
`GetAction` 是逐指令回调，**开销未实测**（标为待测），所以放 B 档、默认不开。

**已核实的边界（避免过度修补）**：全仓 `thread.Join(timeout)` 共 11 处，其余 10 处被放弃的都是
**有界阻塞调用**（UIA / 网络 / Shell / 进程启动），调用最终由系统超时返回，不会永久烧 CPU；
`Thread.Abort` / `Thread.Interrupt` 全仓 0 处。**这是孤例，不需要横扫。**

**预期收益**：把"用户写错一个死循环 → 每个核都可能被占满、只能重启"变成"最多占一个核 + 明确提示"。
**回归风险**：极低（A 档只加一把闸，不改执行语义）。
**验证方式**：新增自检 `TestLuaRunawayIsGated`（跑 `while true do end` 两次，断言第二次**立刻**返回
"上一个脚本还没停下来"，而不是又起一条线程）；`--selftest --only=Lua`。

### A12 · 明文诊断文件绕过了"静态数据一律加密"（并**在钩子回调里做文件 IO**）

**位置**：`Core/Input/HotkeyEngine.Bindings.cs:120-138`（残留诊断）与 `:360-381`（展开诊断）
```csharp
// "留一份**明文**现场（%TEMP%\clp-snippet-last.txt）：日志是加密的，用户报"没删掉"时
//  这一行能直接看出是哪个进程、尾巴上剩了什么。"
line = 时间 + " 触发词残留：" + hit.Trigger + " | 前台=" + ForegroundProcess + " | 尾巴=" + last
File.AppendAllText(%TEMP%\clp-snippet-last.txt, line)     // 明文
```
**现象（三处，第三处是复核后新增的，比前两处严重）**

1. **写的是两段原文，不是一段**：`:347-348` 同时记 `前=[mirrorBefore]` 与 `后=[afterTail]`，
   各最长 `SnippetMatcher.MaxBuffer = 64` 字符（`Core/Input/SnippetMatcher.cs:24`）——
   即**用户敲的原文**和**展开后的正文**各留一份。
2. **256KB 不是"只留最后一行"**：每条约 150 字节（时间戳 + 触发词 + 前后各 64 + 进程名），
   `256 × 1024 ÷ 150 ≈ 1,750` —— 约 **1,750 次展开的完整明文历史**躺在 `%TEMP%` 里。
3. **这条写入跑在键盘钩子回调里**，而且是**正常展开路径，不是诊断开关后面的**（只有 `try/catch` 包着）：
   ```
   KeyboardHook.cs:852   swallow = KeyEvent?.Invoke(...)        ← 托管模式下就是在 WH_KEYBOARD_LL 回调内联调用
     HotkeyEngine.cs:590  _hook.KeyEvent += OnKeyEvent
       KeyEvents.cs:69    OnKeyEvent → :86 OnKeyEventCore
         KeyEvents.cs:441 else if (ObserveSnippet(settings, vk))
           Triggers.cs:557 ObserveSnippet → :719/:731 ExpandSnippet
             Bindings.cs:359-381  File.Exists + new FileInfo().Length + File.AppendAllText  ← 3~4 次文件系统调用
   ```
   同一段里还有 `InputSender.Tap(0x08)` + `Thread.Sleep(20)` 的 **回删循环**（`Bindings.cs:343-351`，
   注释自己写着"20ms 而不是 6ms"）和一次跨进程 `TextMirror.TryReadTail`（`WM_GETTEXT`）。
   也就是说：**在托管钩子模式下，一次带组字的别名展开 = N×20ms 睡眠 + 一次跨进程消息 + 4 次文件系统调用，
   全部发生在有 300ms 硬超时的回调里。**
   这与本仓自己在 `OPTIMIZATION-REVIEW` S1 立的规矩（把 `OpenProcess`/`QueryFullProcessImageName`
   挪出钩子回调，理由">1ms 就发飘"）**同一条红线，方向相反**。
   在原生模式（`iphook`）下 C# 侧跑在 `iphook-pump` 线程（`KeyboardHook.cs:700`），不在回调关键路径上——
   **所以这一条与 A15 强耦合：包里没有 iphook.dll 时，它就从"不在关键路径"变成"就在关键路径"。**

**为什么是问题**
1. 与 `Core/Security/LocalDataProtection.MigrateAll()`（`AppHost.cs:458`）"把所有老明文数据加密"的目标直接冲突；
2. `%TEMP%` 对同用户任意进程可读，且不受本程序的清理策略管理（`MEMORY-ARCH` §8.8 已注意到数据目录里有明文历史备份，但**没发现这一处**）；
3. 一旦用户把 `%TEMP%` 打包发给开发者，等于把输入内容发出去；
4. 第 3 条现象是**性能/稳定性**问题：它把一个可选的排障动作变成了输入链路上的常态 IO。

**建议动作（三条，第一条最要紧）**
1. **把这 4 次文件系统调用挪出钩子回调**：写进内存环形（现成的 `CoreLog` 队列或一个 `ConcurrentQueue`），
   由后台泵落盘 —— 与 `CoreLog` 的模型完全一致，直接复用。
2. 默认关：现有 `SnippetDebugOn`（`Triggers.cs`）**没有**覆盖这份明文写盘，加一个
   `INPUTPLUS_TRACE_SNIPPET=1` 才写。
3. 只写"长度 + 进程名 + 组字判定"，不写正文（`前=[…] 后=[…]` 换成 `前={len} 后={len}`）；
   文件改名并在启动时删掉旧的 `clp-snippet-last.txt`。

**预期收益**：消除唯一的明文输入残留；别名展开在托管钩子模式下不再有 IO 与睡眠叠加在 300ms 回调里；
每次展开少 4 次系统调用。
**回归风险**：低（诊断能力靠一个环境变量保留）。**验证方式**：`--selftest --only=Snippet`；
展开一次别名后 `%TEMP%` 不应有新文件；`CLP_NATIVE_HOOK=0` 下用 `--trace` 看
`_callbackStartedTick` 那段耗时（`KeyboardHook.cs:849/868` 已有埋点）是否从 20ms+ 降到微秒级。

### A13 · 更新包只防损坏、不防投毒

**位置**：`Core/Update/UpdateService.cs`
```
:395-416   从 GitHub release 的 assets 里挑 .exe，同时取 asset.Digest（"sha256:…"）
:579        NormalizeDigest 兼容几种写法
:657-668    落位前对 staged 文件二次算 SHA256 比对（防 TOCTOU）—— 这段写得很好
```
**现象**：摘要与下载地址**来自同一份 HTTPS 响应**。它保证的是"我下到的字节 = GitHub 说应该有的字节"，
不保证"这个包是作者发的"。若 GitHub 账号/令牌/Release 被攻破，攻击者同时改 exe 与 digest，校验会通过。
另外没有 Authenticode 签名校验（`WinVerifyTrust`）。

**判断**：对一个个人项目 + 用户手动更新的产品，这是**可接受的取舍**，但应该写进文档而不是留空。
**建议动作（按投入递增）**
1. 文档化（`BUILD.md`/Release 说明里写明"摘要用于完整性，不构成来源认证"）—— 成本 1 段话；
2. 引入一个**离线签名的 `SHA256SUMS.sig`**（minisign/age 都行，公钥硬编码在 exe 里，30 行代码）——
   这才是真正的来源认证；
3. Authenticode 需要证书（有成本），可以等有证书再说。

**回归风险**：低。**验证方式**：`--update-test`（若存在）/ 手工篡改 digest 应拒绝（现有路径已覆盖）。

---

## 八、主动补充（用户没提但值得知道）

1. **没有任何单元测试工程**。全仓只有 `cargo test`（ipidx 55 项）是真单测；
   C# 侧 19 万行全靠 `SelfTest*.cs`（29,697 行，编进主程序集）在**应用启动之后**跑。
   后果：(a) 测试需要完整运行环境（WPF、桌面、钩子），CI 里几乎不可跑；
   (b) 29,697 行测试代码与产品代码共享同一个程序集，`--selftest` 失败时无法区分"产品坏了"还是"测试坏了"；
   (c) 修改任何 Core 类型都没有"快速反馈"。
   **最小可做的一步**：把 `Core/` 里**纯函数**部分（`GestureMath`、`QbarNameScore`、
   `DialogBarAnchor.GetTargetRect`、`ElevationState.ResolveRoute`、`SettingsMigrations`）
   抽到一个 `InputPlus.Core.Tests`（xUnit，不引 WPF），先覆盖 200 行最关键算法。
   这些正是 `--render`/`--selftest` 最难覆盖、又最容易改坏的东西。

2. **`AppPaths.DataDir` 在静态初始化里做磁盘 IO 与目录拷贝**（`Core/ActionQueue.cs:68-199`，
   `ResolveDataDir` → `TryPrepare` 写真文件 → `MigrateLegacyData` 递归拷贝）。
   第一次访问 `AppPaths.DataDir` 就会触发，位置不可控。
   极端情况：全新安装 + 老目录里有一份 500MB 索引 → 启动时同步拷贝 500MB（**推断**，需构造场景验证）。
   建议：`DataDir` 只做"路径计算"，建目录/迁移显式放在启动阶段表（A04）的一步里。

3. **`AppPaths` 这个类住在 `Core/ActionQueue.cs` 里**（`:68`）。`CoreLog` 曾经也住在那里，
   被 `CODE-REVIEW` P0-3 要求搬出来了；`AppPaths` 是同一个问题的残留。

4. **`QbarIndex` 的状态机没有显式状态**：`_started/_building/_starting/_ready/_lazy/_awake/_armedTicks/_idleTimer`
   8 个独立 `int`/`long`（`Core/Qbar/QbarIndex.cs:101-125`），转移逻辑散在 2300 行里。
   "重复 Start / 半开状态 / 定时器重入"这类问题在这里只能靠 `Interlocked.CompareExchange` 一个个堵。
   建议改成 `enum IndexState { Dormant, Arming, Opening, Ready, Building, Idle }` + 一个 `Transition()`。

5. **`HotkeyEngine` 5337 行 / 11 个 partial**（`HotkeyEngine.cs` 1468 + `Triggers` 1421 + `Bindings` 916 + …）。
   partial 只是把文件切小，`HotkeyEngine` 仍然同时是"触发键状态机 + 层管理 + 改键 + 别名展开 + 宏录制入口 + 远程事件入口"。
   它的跨线程状态处理得很好（`volatile` + 注释，`:74-75`、`:153-155`），
   但 `ForegroundProcess { get; set; }`（`:81`）没有 `volatile` —— 前台线程写、钩子线程读，
   引用赋值原子但可见性无保证（**实测影响很小**，但既然相邻字段都标了 `volatile`，这一处不标会误导后来者）。

6. **数据目录布局**：`InputPlus Data/` 根部混着 `running.flag`、`elevation-hint.txt`、
   `migrated.txt`、`settings-before-restore-*.json`、`snippet-snapshots/`、`logs/`、`backups/`、
   以及 4 份历史索引目录（1.09GB，已有 `IndexHousekeeping` 清理）。
   `MEMORY-ARCH` §8.9 建议"统一进 logs/ 并加 TTL"，**未落地**。
   最小动作：新建 `state/` 与 `diag/` 两个子目录，把 4 个根文件搬进去（读取方各改一行）。

7. **便携模式其实是"默认模式"**：数据就在 exe 旁边（`ActionQueue.cs:60-66` 的注释），
   `INPUTPLUS_DATA` 只是覆盖。这在便携场景很好，但和"多用户/漫游"天然冲突
   （同一台机器两个用户装同一目录会共用配置）。当前不做也行，但要清楚这是**有意的产品选择**，
   而不是"还没做"。同理，`settings.json` 用本机密钥（DPAPI）加密 ⇒ 拷到另一台机器必须走"备份密码"，这是设计好的。

8. **无障碍**：`AutomationProperties` 68 处（主要在自绘控件），`AccessText`/`KeyboardNavigation` 只有 2 处。
   对一个"以键盘操作著称"的工具来说，**自己界面里的 Tab 顺序与读屏标签是弱项**。
   不必大改，但建议至少给 Qbar 的输入框与结果列表加 `AutomationProperties.Name`（成本 10 行，
   收益是读屏用户能用 Caps+Q）。

---

## 九、目标架构草图

```mermaid
flowchart TB
    subgraph P1["InputPlus.Shell.exe（UI 进程，按需常驻）"]
        BOOT["StartupPipeline<br/>（阶段表 + 每步耗时日志）"]
        HOST["AppHost（组合根 + 门面）<br/>持有 5 个可注入服务"]
        QBAR["QbarPaneWindow<br/>+ QbarPresenter<br/>+ QbarImeController<br/>+ QbarGlassSurface"]
        ACT["ActionQueue（STA）"]
    end

    subgraph P2["InputPlus.Core.dll（net10.0，无 WPF）"]
        ST["SettingsStore(实例)<br/>+ SettingsWriteQueue"]
        IDX["FileIndex(实例) / ContentIndex<br/>显式 IndexState"]
        HK["HotkeyEngine<br/>（只依赖 ITickSource）"]
        INJ["InjectionChannel(实例)"]
        CAT["IActionCatalog"]
        DIAG["IDiagnosticCommand[]"]
    end

    subgraph P3["InputPlus.HookHost.exe（NativeAOT，目标 15–25MB）"]
        IH["iphook.dll<br/>吞键表 + 修饰键位图"]
        CFG["配置快照（8 个字段）<br/>不做完整反序列化"]
    end

    subgraph P4["原生层（保持现状）"]
        IDXN["ipidx.dll（tantivy，进程内）"]
        GL["ipglass.dll（DXGI + Kawase）"]
    end

    BOOT -->|"阶段 1..N"| HOST
    HOST --> ST
    HOST --> IDX
    HOST --> HK
    HOST --> QBAR
    HOST --> ACT
    HK -->|"ITickSource"| TICK["DispatcherTickSource（UI）"]
    HK -.->|"同一接口"| TICK2["ThreadPoolTickSource（宿主）"]
    HK <-->|"IPC v2：HELLO/READY/ACT{seq}/CFG/INJECT"| CFG
    CFG --- IH
    HK --> INJ
    INJ <-->|"INJECT 行"| CFG
    IDX --> IDXN
    QBAR --> GL

    classDef new fill:#e8f4ff,stroke:#2a6fb0
    classDef keep fill:#f2f2f2,stroke:#999
    class BOOT,ST,IDX,HK,INJ,CFG new
    class IDXN,GL,ACT keep
```

**迁移顺序（每条都能独立发版）**
1. A01 + A02-1 + `[boot]` 阶段日志 —— 纯收益，风险最低，先把"启动可观测"做出来；
2. A04 的前半（外提 44 个诊断入口）；
3. A03-1（`ITickSource`）—— 这是 A05 的前置；
4. **A15（补 iphook 构建守卫 + BUILD.md 一节 + 自检无条件断言）—— 10 行 XML + 一段文档 + 一行断言，当天可完成**；
5. A08（Lua 单飞硬闸）+ A12（明文诊断挪出钩子 + 默认关）+ A13-1（文档）—— 三条独立的小修；
   另加 **手势预判遍历快照（1 行 `ToArray()`，见 §四）** —— 它与 A08 同属"十分钟能修掉的真缺陷"，建议一起发；
6. A06/A07（Qbar 按职责拆，从 IME 与右键菜单开始）；
7. A05（宿主独立工程 + 协议 v2）；
8. A14（SettingsStore/InjectionChannel 实例化）；
9. A11（HoldDrag 影子基础设施，1→3 项零风险）。

---

## 十、明确**不建议**做的

1. **不要整体重写。** 19 万行里真正"写坏了"的部分很少，问题在边界。
   `MEMORY-ARCH` §6.2 已给出同样的结论，本轮审查没有发现推翻它的证据。
2. **不要引入 DI 容器**（MS.DI / Autofac）。本项目的初始化是**有严格顺序的阶段**，
   容器的"构造即解析"会让顺序重新变成隐式的（正好是 A04 要消灭的东西），
   而且启动多一次反射装配。手写 `StartupPipeline` + 构造函数注入足够。
3. **不要把大类拆成更多 `partial`。** `KeysView`（6 个 partial）和 `HotkeyEngine`（11 个 partial）
   证明了 partial 只是把文件变小，类的变更理由数量不变。要拆就拆**类型**。
4. **不要为了"提交大小 <100MB"把 UI 进程改成"空闲即退出"。**
   `MEMORY-ARCH` §5 已证明那需要换 UI 栈；而"热键唤起后等 300–500ms 才出面板"的体感损失，
   比任务管理器里多 100MB 严重得多。
5. **不要给钩子回调加锁、不要在回调里做 IO 或 `Dispatcher.Invoke`。**
   `HookHost.cs:81-95`、`GestureService` 的无锁环、`D13` 的专用线程，都是这条红线的产物。
   新增功能如果想在回调里"顺手做点事"，一律入队。
6. **不要把 `HotkeyEngine` 搬进 `iphook`（Rust）。** `DECISIONS.md` D13 已论证：
   中键命中目标、手势起点回合、平滑滚动按程序开关这三类判定需要**同步 + 上下文**，
   搬进原生层只剩"每次事件阻塞往返"或"丢功能"两条路。
7. **不要动 `InputSender`/`InputSafety` 的补发逻辑来"优化性能"。**
   267 处 `Thread.Sleep` 里相当一部分是"等系统真的把键松开"，删掉会变成丢键。
8. **不要在没有 `[boot]` 测点的情况下凭感觉优化启动。** 现在所有启动优化建议（包括本文的
   A01/A02 收益估算）都是推断；先测量，再动手。
9. **不要在 `AppHost.Start()` 里加新的"必须在某步之前"的步骤。**
   在 A04 落地之前，每加一步都在增加"顺序契约"的债务。

---

## 十一、同行复核与更正（2026-12-03，与 `02-code-quality.md` / `03-test-release.md` 对账后）

本报告初稿有**五处**结论经另两位独立核实后不成立、需要换提法、或可以加强，已在上文就地改正；此处留痕，避免汇总时引用旧版。

### 11.1 与 `03-test-release.md` 对账（2 处）

| # | 初稿说法 | 核实结果 | 现在的处理 |
|---|---|---|---|
| 1 | "`artifacts/`（含 decomp、publish-*）仍未进 `.gitignore`" | **错**。`git ls-files artifacts` = 0、`git status` 不出现、`.gitignore:78` 就是 `artifacts/`；MEMORY 报告里那句"≈905MB 未被 git 跟踪"是 dist/dist-native/out-test/artifacts/ke-work 五个目录的**合计**，不是 artifacts 一家的体积，且原文本就写明"未被跟踪"。本地实测 `du -sh artifacts` = **427MB**（`verify/` 269MB 占大头） | 改为**磁盘卫生**建议（`artifacts/README.md` 标明历史产物 + 定期清理），并明确写"不要再去改 .gitignore，那是空操作"。见 §六 A06 第 3 点 |
| 2 | "`IncludeDiagnostics=false` 未在发布脚本使用，应补上" | **不成立**。发布版只出一个形态、保留 `--selftest` 是**有意的排障选择**（省 0.5MB 换掉"让用户自己跑一次自检"不划算）。真正的问题在别处：精简版对 47 个诊断开关的 exit-code 契约不完整（`App.xaml.cs:1016` 只处理了 `--render` 的一种情形，`--render out` 在精简版上会退化成**普通启动**变常驻托盘），`--selftest` 有 `Exit(3)` 而其余 46 个没有 | 本报告**不列**这条待办；完整分析见 `03-test-release.md` §5.5 / R15 |

另有两条 QA 侧结论对本文档的架构判断有直接影响，已并入：
- **CI 的 `build` job 在干净 checkout 上必然失败**（`build.yml` 只编 ipidx，而 `EnsureIpGlassNative` 在 Release 缺 dll 时 `<Error>`）⇒ `selftest` job 从未真正执行过 ⇒ "CI 绿"没有信息量。这解释了为什么 A01/A02 这类**启动期**回归能一路活到现场。
- **`iphook.dll` 没有构建守卫** ⇒ 已升格为本报告 **A15（P1）**：它不只是发布问题，而是本文档第九节架构图里"原生钩子层"能否存在于交付物的**唯一**保证点。

### 11.2 与 `02-code-quality.md` 对账（3 处，其中 1 处是**我的修法写错了**）

| # | 初稿说法 | 核实结果（我自己复验过，不是照抄） | 现在的处理 |
|---|---|---|---|
| 3 | A08 修法："设 `script.Options.InstructionCountLimit`" | **编译不过**。对本机 `MoonSharp.Interpreter.dll`（2.0.0）做符号扫描：`InstructionCountLimit` / `InstructionCountCheckInterval` / `Debugger_ForceInstructionCount` **各 0 次命中**；存在的是 `AttachDebugger` / `DebuggerAction` / `DebuggerCaps` / `GetAction` / `GetDebuggerCaps` / `SignalExecutionEnded` / `SignalRuntimeException`。2.0.0 只有调试器钩子，**没有指令数上限选项，也没有 abort 动作** | 改为两档：**A 档** `SemaphoreSlim` 单飞闸（版本无关，恒定最多 1 个失控线程 + 可见提示）；**B 档** 用 `AttachDebugger` + `GetAction(ip)` 自数指令、超限靠抛异常弹栈（开销待测）。见 A08 |
| 4 | A12："明文写用户输入尾巴（最长 64 字符），每次展开失败写一行" | 三处都要加重：① `Bindings.cs:347-348` **同时**记 `前=[…]` 与 `后=[…]`，即原文与展开后正文各一份；② 256KB ÷ 约 150B/条 ≈ **1,750 次展开的完整明文历史**；③ **它跑在钩子回调里**（`KeyboardHook.cs:852` 内联 `KeyEvent?.Invoke` → `OnKeyEvent` → `ObserveSnippet` → `ExpandSnippet`），且是正常展开路径、只有 try/catch 没有开关；同段还有 `Thread.Sleep(20)` × N 的回删循环与一次跨进程 `WM_GETTEXT` | A12 升级为"明文 + 钩子回调 IO"双问题；修法第 1 条改成"先把文件 IO 挪出回调"。并与 **A15 交叉引用**：托管钩子模式下这一整段就在 300ms 摘钩线上 |
| 5 | §四："后台写 `Pattern` 是潜在风险，写的是幂等 string，不炸" | **定性要改**。单看写 `Pattern` 我说得对，但**问题在遍历**：`Candidates()`（`GestureService.cs:3358`）是 `foreach (var g in settings.Gestures)` 遍历**活 `List`**（`AppSettings.cs:1844` 非并发集合），用户在 worker 跑时增删手势 → `InvalidOperationException` → 被 `:2752` 的 `Swallow` 吞掉 → 同 try 块里的 `PickStroke`/`MatchImmediate` 一起作废 → **标了"立即执行"的手势这一次静默不触发**。且这是 **G1 把 `CODE-REVIEW` P0-4「设置图跨线程共享无快照」原样搬回来** | §四 改为"已存在的静默降级路径"，并给出 1 行修复：`foreach (var g in settings.Gestures.ToArray())`；排进落地顺序第 5 位一起发 |

**测试相关的分工说明**：QA 报告 §3 是"建 xUnit 工程"的完整落地版（`InternalsVisibleTo` + 30 条按事故排序的用例 + `tools/extract-golden.py` 把 1,293 处 `CheckEqual` 转成 `[Theory]`），比本报告 §八 第 1 条的粗线条建议更可执行，**以那份为准**。我这边只保留两个纯函数候选：`DialogBarAnchor.GetTargetRect`（浮层贴合的唯一判据，`ACCEPTANCE` Task1 #11/#12 目前"未实测"）与 `ElevationState.ResolveRoute`（注入路由的唯一判据，已有纯函数 + 自检，适合作为样板）。

**缺陷分工说明**：A08 / A12 / §四 这三条的结构判断在本报告，**具体缺陷分析、复现条件与最小修法以 `02-code-quality.md` §七（Q-1/Q-2/Q-3）为准**——那里有 `thread.Join` 全仓 11 处的普查（证明 Lua 是唯一无界项）与 1 行修复的取舍论证。

---

## 附录：本次核实过的计数（与本报告结论直接相关）

| 指标 | 数值 | 命令/来源 |
|---|---|---|
| `.cs` 文件 | 446 | `find . -name "*.cs"`（排除 bin/obj） |
| `.cs` 总行数 | 191,908 | `wc -l` |
| `Core` / `UI` / `Modules` / `SelfTest` | 46,577 / **59,160** / 9,191 / 29,697 | 同上（UI 比 Core 大 27%） |
| `static class` | 253（其中 224 在 Core） | `grep "static class"` |
| 可写静态属性（Core） | 45（生产用 12 + `*ForTest` 33） | `grep "static .*{ get; set; }"` |
| `catch { }` / `catch` 总块 / `catch (Exception` | 377 / 892 / 1103 | `grep` |
| `Thread.Sleep` | 267 | `grep` |
| `new Thread(` | 43 | `grep` |
| `DispatcherTimer` 引用 / 创建点 | 187 / 86（8ms 周期 4 个） | `grep` |
| `x:Name=` / `{Binding` | 1005 / 243 | `grep`（.xaml） |
| 设置文件大小 | 415,731 字节 | `ls "D:\software\myself\InputPlus Data\settings.json"` |
| `en-US.json` 条目 | 4,774 | `python json.load` |
| `Loc.T(` 调用点 | 1,708 | `grep -c` |
| 反编译标记 `//IL_` | 44（QbarWindow 首处 `:517`）+ 17 + 7 + 2 | `grep "Unknown result type"` |
| `AppHost` 总行数 | 4,118（9 个文件） | `wc -l` |
| `App.OnStartup` | 1,310 行，22 处顺序契约注释 | `grep "必须在\|之前\|晚一步"` |
| 原生库构建守卫 | ipidx ✅ / ipglass ✅ / **iphook ❌（无 Ensure target，`grep EnsureIpHook` = 0）** | `InputPlus.csproj:173/182`、`BUILD.md` |
| `artifacts/`（已被 gitignore） | 427MB（`verify/` 269MB、`baseline/` 59MB、旧 exe 38MB、`decomp/` 9.3MB） | `du -sh`、`git ls-files artifacts` = 0 |
