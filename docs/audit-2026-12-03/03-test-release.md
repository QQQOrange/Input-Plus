# 03 · 测试体系与发布工程审查

**审查对象**：`D:\Local AI\git\Input-Plus源代码`，工作区状态 `bfbd9f7` + 82 个未提交文件（csproj = 1.7.87）
**审查人**：严过关（QA）
**审查时间**：2026-12-03
**审查方式**：只读。未运行 `InputPlus.exe`；只跑了 `cargo` 未跑（沿用主理人已核实的 55 项通过与）、`dotnet build -t:` 单目标探测一次。
**结论一句话**：**这家公司的质量保障实际上是"一个人 + 一个跑不起来的 3000 行自检 + 一条会红的 CI"，而不是一套护栏。**

---

## TL;DR（先看这 10 行）

| # | 结论 | 证据 |
|---|---|---|
| 1 | 有 5,130 处断言，**没有一处跑在 CI 的合并门上** | `build.yml` 的 `selftest` job 挂 `continue-on-error: true`，注释写明"红了不拦合并" |
| 2 | CI 的 `build` job **现在应当是红的**，所以 `selftest` 从来没跑过 | CI 不编 `ipglass.dll`；csproj 的 `EnsureIpGlassNative` 在 Release 下 `Error`；`*.dll` 被 gitignore |
| 3 | **`iphook.dll` 没有任何守卫，BUILD.md 里 0 次提及**，忘编/编旧就静默降级 —— v1.7.68 的四项修复（K2 disguise、vk×16 吞键表、D13-04 小键盘归一、K1 事件泵）可以整批不在包里 | csproj 只有 `EnsureIpIdxNative` / `EnsureIpGlassNative`；`grep -ic iphook BUILD.md`=0；打包只比 mtime 不比版本（§5.6.1） |
| 4 | 41 处断言被写死成 `true`（"跳过"），**集中在最容易出事故的 7 个模块** | `SelfTest.Startup.cs` 16 处、`Ui.cs` 8、`HoldDrag.cs` 4、`Osd.cs` 4、`Input.cs` 4… |
| 5 | 一个用例抛异常 → **后面 238 个用例全部不跑**，且只记 1 条失败 | `SelfTest.T()` 无 try/catch，异常一路冒到 `RunAll` 的单个 catch |
| 6 | 版本号有 6 处来源，**只有 `Version` 与 tag 被校验**，`AssemblyVersion` 漂移会导致"发布包自己弹更新" | `release.yml` 只比 `<Version>`；`UpdateService.CurrentVersion` 读 `AssemblyVersion` |
| 7 | tag 停在 **v1.7.33**，代码已经到 **1.7.87** —— 54 个版本的改动没有一个 tag | `git describe` = `v1.7.33-2-gbfbd9f7` |
| 8 | 唯一的可用发版路径是**某人本机**：`tools/release.ps1` 里没有一行 `cargo` | `grep -in cargo tools/release.ps1` → 只有注释 |
| 9 | 回滚能力被 `CleanupLeftovers()` **主动销毁**：换版后第一次启动就删掉 `*.old-*.exe` | `UpdateService.cs:725` |
| 10 | 47 个诊断开关全部**跳过启动密码门**，其中 `--gesture-import` 会覆盖真实手势表 | `CliFlags.DiagnosticFlags` + `StartupPassword.ShouldSkip` |

---

## 一、测试现状评估

### 1.1 家底盘点（硬数字）

| 指标 | 值 | 说明 |
|---|---|---|
| C# 测试工程 | **0 个** | 全仓只有 4 个 `.csproj`：`InputPlus` / `InputPlus.Localization` / `tools/glass-probe` / `artifacts/decomp`（反编译工程）；**仓库连 `.sln` 都没有**（`find -name "*.sln*"` 为空）；`*Test*.csproj` 无结果 |
| `SelfTest*.cs` | 49 个文件 / **29,697 行** | 单文件最大 `SelfTest.Input.cs` 2,990 行 |
| `Test*` 方法 | 324 个（239 个由 `T(nameof(...))` 注册，其余是分派/子方法） | 分派器模式：`TestCapsloxLayer()` 里只调 4 个子方法 |
| `Check*` 调用点 | **5,130** | 实跑断言数 6,703（`ACCEPTANCE.md` §0 的基线） |
| `CheckEqual(name, expr, 字面量)` | **1,293** | 这批可以直接机械转成 xUnit `[Theory]`，见 §3.4 |
| 写死为 `true` 的"跳过"断言 | **41** | 见 §1.3 |
| `*ForTest` 测试接缝 | **1,150 处** | 说明逻辑本来就够得着，缺的不是接缝而是工程 |
| Rust 测试 | ipidx 55 项；**ipglass 0 项（2,330 行）；iphook 0 项（1,318 行）** | ipglass 里有纯数学（uv 旋转、cbuffer 偏移），见 §3.2 |

**第一判断**：29,697 行自检代码不是"没有测试"，而是"测试写在了错误的容器里"。它的问题不是覆盖不足，是**不可执行性**：不能在 1 秒内跑、不能并发、不能单条重跑、失败后不能继续、结果不能被机器消费。

### 1.2 按模块：测了什么 / 没测什么

| 模块（文件） | 用例 | 断言 | 真断言？ | 没测到的部分（缺口） |
|---|---|---|---|---|
| `Input`（2,990 行） | 23 | 548 | ✅ 强 | 注入链路走 dry-run（`--selftest` 在 `DryRunFlags` 里）→ **真实 `SendInput` 永远没被测过**；IME 组合期行为只在有中文 IME 的机器上测 |
| `Settings`（2,303） | 25 | 444 | ✅ 强 | 并发保存（UI 线程改 + 后台写）无压测；`.bak` 原子轮换的**强杀**路径无测试 |
| `Qbar`（2,183） | 25 | 462 | ✅ 强 | 检索质量只有"条数/包含"断言，**排序正确性**（`QbarNameScore`）无独立用例 |
| `Layers`（1,866） | 28 | 258 | ✅ 强 | — |
| `Startup`（1,761） | 24 | 306 | ⚠ 中 | **16 条剪贴板断言写死 `true`**；开机自启只断言"决策"，不断言真实任务被注册 |
| `Ui`（1,984） | 34 | 311 | ⚠ 中 | 8 条"没有窗口可点"直接 `true`；所有断言都是"属性对不对"，**没有一个像素/布局断言** |
| `HoldDrag`（1,485） | 11 | 217 | ⚠ 中 | 4 条 `true`；真窗口 + 假光标，最大化/假全屏段在桌面被占时跳 |
| `Osd`（1,336） | 11 | 241 | ⚠ 中 | 4 条 `true`（无音频设备 / 无 `Application`）；**亮度只测数学不测硬件**（`--hwtest` 才测） |
| `MiddleMenu`（1,296） | 12 | 208 | ⚠ 中 | 1 条 `true`；真机命中判定从未在 CI 跑过 |
| `Gestures` 系（5 个文件） | ~10 | ~390 | ✅ 强 | 手势**时序**（预判节拍、补点）无测试 —— 见 §1.4 G1/G2/G4 |
| `Scroll`（603） | **1** | 98 | ⚠ | 98 条断言塞在 1 个方法里：一条红就整块红，`--only` 也切不开 |
| `QbarIndex`（757） | 3 | 121 | ⚠ | 用真实用户数据目录的索引（`SELFTEST-NOTES.md` §1/§2 明说整跑会 `PermissionDenied`）|
| `FileDialogBar`（697） | 16 | 136 | ⚠ | 3 条 `true`；**判型靠真对话框**，没有一条基于录制的 UIA 控件树的用例 |
| `Macros` / `Devices` / `Snippet*` / `Security` / `Update` | 合计 | ~400 | ✅ | 见下方缺口 |
| `SelfTest.cs`（harness） | — | 10 | ✅ | 只有 3 条环境断言 |

**全局缺口清单（按"缺了会怎样"排序）**

1. **更新链路**：`TestUpdateDigest` / `TestUpdateAssetPick` / `TestUpdateCancellation` 三条，覆盖的是纯函数。`ApplyAndRestart` 的**失败矩阵**（staged 复制失败 / 二次摘要不符 / `File.Move` 失败回滚 / 回滚也失败）零覆盖 —— 而这段代码里每一行都是"用户没有程序了"。
2. **崩溃与异常上报**：0。`App.xaml.cs:1209 OnUnhandled` 只看代码，没有任何用例验证"界面上给出的是什么、日志里留下的是什么"。
3. **日志脱敏**：0。日志里写不写剪贴板内容、写不写用户全路径，没有断言。
4. **并发**：只有 `TestLruCache` / `TestIdleReclaimer` 两个局部用例；`AppSettings` 集合在 UI 线程被改 + 后台序列化（`CODE-REVIEW` P0-4 的错误）**没有复现用的压测**。
5. **性能门槛**：0。`tools/bench*.ps1` 产出的是人看的表格，不是 errno。
6. **原生层**：ipglass（2,330 行）、iphook（1,318 行）**一行测试都没有**，而它们承载了旋转屏、HDR、DXGI 输出枚举、原生钩子 —— 全是"只在特定机器上坏"的东西。
7. **首次安装体验**：0。"没装 .NET 10 桌面运行时"是什么表现，谁也不知道（见 §5.3）。
8. **多屏 / 高 DPI / 竖屏**：有 `TestScreenPlacement`、`TestOsdScalesAcrossDisplays`，但都靠"机器上真的有第二块屏"，CI 里必然是跳过。
9. **降级/回退路径**：`iphook` 不在 → 退托管钩子；`ipglass` 不在 → 退默认材质；`iphook_wait` 不在 → 退 2ms 轮询。这三条降级**都是"设计上正确、从来没人验过"**。
10. **诊断开关契约**：0。47 个开关的"跑完即退 + 退出码语义"没有一条用例（见 §5.5 的 `--render` 在精简版里变成常驻进程）。

### 1.3 "真断言" vs "跑一遍不崩" —— 四类，逐类给数

我把 5,130 处 `Check*` 分成四类，只有第 1 类是"真断言"：

| 类别 | 数量（估算） | 判定 | 例子 |
|---|---|---|---|
| ① 真断言：输入 → 输出，期望值独立于实现 | ~4,900（95%） | ✅ 可信 | `CheckEqual("缓动：t=0 → 0", Ease(0), 0.0)` |
| ② 写死 `true` 的跳过 | **41** | ❌ **等于没测，而且算进"通过"** | `Check("（环境限制）没有可用的播放设备，跳过真实音量读写", true)` |
| ③ 只断言"不抛异常 / 集合非空" | ~150 | ⚠ 弱 | 大量 UI 用例：`Check("窗口建出来了", w != null)` |
| ④ 断言的是被测代码自己算出来的常量 | ~40 | ⚠ 自证 | `CheckEqual("手势：按住上限就是 8 秒", GestureService.GestureHoldLimitMs, 8000)` —— 常量对常量，改了常量这条跟着绿 |

第 ② 类的分布值得单独看，因为它**精确地落在最危险的位置**：

```
SelfTest.Startup.cs   16 条   ← 剪贴板还原（DATA-LOSS 事故的同一条链路）
SelfTest.Ui.cs         8 条   ← 窗口句柄 / 点选 / 遮罩层级
SelfTest.HoldDrag.cs   4 条   ← 真窗口拖动
SelfTest.Osd.cs        4 条   ← 音量设备 / 亮度图标
SelfTest.Input.cs      4 条   ← 取词、选区读取
SelfTest.FileDialogBar.cs 3 条 ← 对话框跟随
SelfTest.MiddleMenu.cs 1 条   ← 桌面命中判定
```

**这不是"恰好"，而是"凡是靠环境的断言，最后都只能写 `true`"。** 这 41 条就是"缺一套能在无桌面环境里跑的测试"的直接代价。

### 1.4 harness 本身的 6 个结构缺陷

| # | 缺陷 | 位置 | 后果 |
|---|---|---|---|
| H1 | `T()` 不捕获异常 | `SelfTest.cs:699` | 任一用例抛异常 → 冒到 `RunAll()` 的单个 catch → **`_failed++` 一次、剩余全部用例不跑**。日志里只有一行 `[FATAL]`，看起来像"跑完了，1 项失败" |
| H2 | 全局静态计数器 | `_passed` / `_failed` | 不可并行、不可重入、不能"只重跑失败的那 3 条" |
| H3 | 用例之间共享单例状态 | `SELFTEST-NOTES.md` §1 | 整跑 `QbarIndex` 撞 `PermissionDenied`，单跑 116 项全绿 —— 这是**测试污染**，不是产品缺陷，但每次都要人花半天分辨 |
| H4 | 跑在 UI 线程 + 手写 `DoEvents` | `SelfTest.cs:783` | 任何"等异步结果"的断言靠 `WaitUntil(2000)`，超时靠猜；`CODE-REVIEW` 里那句"'投递完 60ms 后一定已经跑完'只在 Debug 下偶然成立"就是它 |
| H5 | 报告写进 `AppPaths.DataDir` | `SelfTest.cs:670` | 手工在用户机上跑一次 `--selftest` 就会往真实数据目录丢一个 `selftest.log`（`--selftest` 已自动重定向到 `%TEMP%`，这是修好的；但 `--only` 与其他诊断入口没有） |
| H6 | 没有"跳过"语义 | `Check(name, true, "跳过…")` | 跳过和通过共用一个计数器 → **"6703 项全过"这个数字不成立**，里面至少有 41 条什么都没验 |

> **对 `--selftest` 的一句话评价**：它是一个**很好的手工诊断工具**，被当成了**测试套件**用。这两件事的工程要求完全不同。

### 1.5 这 5 项"仍需真机确认"，是不是测试体系漏掉的类型？

`docs/OPTIMIZATION-DONE-2026-12-03.md` 文末列的 5 项，我逐条判断"能不能自动化"：

| 项 | 内容 | 能不能自动验 | 现在为什么漏 |
|---|---|---|---|
| G1/G2 | 后台预判节拍（`PreviewIntervalMs=20`）、长笔画是否跟手 | **能**：`INPUTPLUS_ATTACH_DIAG` 已经会打预判节拍，节拍是可断言的数字 | 没人把"节拍上限"写成断言；自检里没有时序类用例 |
| G4 | `GetMouseMovePointsEx` 补点是否真的补上、补的点是否落在直线附近 | **能（90%）**：补点的几何过滤（`\|prev→p\|+\|p→cur\| ≤ \|prev→cur\|*1.15+8`）是纯函数，可以喂合成点集断言；"1000Hz 鼠标快甩"这半句要真机 | 缺"把纯判定从钩子回调里拆出来"的力气，不是缺环境 |
| G5 | 全机只有一条 `WH_MOUSE_LL` | **完全能**：`GetHookCount` 式的进程内计数 / 遍历系统钩子链，是可断言的 | 断言写起来需要 20 行 P/Invoke；没人写 |
| K1 | 空闲 CPU 从 ~0.3% 降到 ~0% | **完全能**：`GetProcessTimes` 在 60 秒窗口内的增量 | 没有性能门槛（§1.2 缺口 5） |
| L1/L2 | 旋转屏 uv、HDR 格式 | **部分能**：旋转矩阵与格式选择是**纯数学**，可以在 `cargo test` 里钉死 4 个象限 + `make_target_fmt` 的分支；"画面对不对"要真机 | ipglass 零测试（§1.2 缺口 6） |

**结论**：5 项里有 **4 项本来就能自动化**，只有"画面对不对"必须真机。它们被归到"仍需真机确认"，说明的不是环境限制，而是**没人在拆分'哪一半是纯逻辑'**。

对照 `docs/CODE-REVIEW-2026-10-22.md` 的 BrightnessService 案例：那是"静态看不出来、实测才暴露"的典型（快路径漏 `EnsurePump()`）。**它后来是怎么被挡住的？** 5 条干跑自检 + `--hwtest` + `tools/e2e_brightness.py` 读 DDC。注意这三件事的性质：

- 5 条干跑自检 = **纯逻辑**（顺序契约）；
- `--hwtest` = 真机断言（推进线程存活）；
- `e2e_brightness.py` = 真机 + **硬件读数**（DDC/CI）。

**这就是本项目已经在用、但只用了这一次的正确范式**：纯逻辑下沉 + 真机断言 + 硬件/外部观测。其余 26 项优化没有按这个范式补，所以它们只能停在"编译过了"。

---

## 二、CI 的 selftest 为什么是无效护栏

### 2.1 三层失效，任何一层单独出现就已经废了

**第一层 · 它根本跑不起来（当前状态）**

```
.gitignore: *.dll           → src/ipglass/target/release/ipglass.dll 不入库
build.yml                   → 只编 ipidx，没编 ipglass / iphook
InputPlus.csproj:182        → EnsureIpGlassNative：Release 且 !Exists(...) → <Error>
build.yml:50                → dotnet build -c Release
build.yml:57                → selftest job: needs: build
```

**推论：全新 checkout 上 `dotnet build -c Release` 必然失败，`selftest` job 永远不执行。**
（本机验证：`dotnet build -c Release -t:EnsureIpGlassNative` 在本地**成功**，因为本地 `target/release/ipglass.dll` 存在 —— 正好证明了这条守卫只在干净环境里才生效，也就是只在 CI 里生效。）

> 复现（一条命令，5 分钟）：`git clone <repo> /tmp/fresh && cd /tmp/fresh && dotnet build src/InputPlus/InputPlus.csproj -c Release` → 期望看到"Release 构建需要 ipglass.dll"。

**第二层 · 即使跑起来，结论也被丢掉**

`continue-on-error: true` 挂在 **job 级**。GitHub 的语义是：这个 job 失败不算 workflow 失败。于是：
- PR 页面显示的是绿色（或一个灰色的 ⚠，没人看）；
- 分支保护规则（如果配了）看到的是 success；
- 上传的 `selftest-log` artifact 会保留 90 天，**没有任何流程读它**。

**第三层 · 即使读了，结论也没有意义**

一个没有交互会话的 `windows-latest` 上跑"需要真实键盘钩子 + 剪贴板 + 前台焦点"的 6,703 条断言：失败的不知道是不是环境的错，通过的不知道验的是什么。

### 2.2 必然假失败（在无桌面会话里一定是红的，且不是回归）

| 用例 | 为什么会红 |
|---|---|
| `TestHook` / `TestInput` / `TestTypeTextAndVault` / `TestClipboardPaste` / `TestCopyChordEndToEnd` | `SendInput` 发出去没有前台窗口接；`GetForegroundWindow()` 返回 runner 自己的控制台窗口或 0；断言"目标收到文本"必然不成立 |
| `TestImeGuard` / `TestQbarImeSwitch` | runner 只有 en-US，没有中文 IME → `ImmGetContext`/候选窗全空，断言失败 |
| `TestOsdScalesAcrossDisplays` | 单显示器，断言"跨屏缩放"没有第二个屏可算 |
| `TestSelectionWatcher` / `TestContextHasSelectionWatcher` / `TestSelectionElevated` | UIA 需要一个真的前台宿主，runner 上没有 |
| `TestWindowActivateAndMinimize` / `TestWindowPreview` / `TestPickerCommitKeepsResult` | `SetForegroundWindow` 跨进程在服务会话里被拒 |
| `TestStartupTaskXml` / `TestStartupTaskCommands` | `schtasks` 在 runner 上权限/服务状态不确定 |
| `TestWebDav` | 需要可达的 WebDAV 端；仓库里没有可用的公开测试端 |
| `TestSingleInstance` | `--selftest` 不参与单实例互斥（`CliFlags`），这段逻辑在 CI 里等于没跑 |

### 2.3 必然假通过（绿得毫无意义，比红更危险）

| 类别 | 具体 | 为什么假 |
|---|---|---|
| **41 条写死 `true`** | §1.3 第 ② 类 | 断言体里根本没有被测对象 |
| **注入是 dry-run** | `CliFlags.DryRunFlags` 含 `--selftest` | `TestInput` 那 548 条断言验的是"干跑记录器记了什么"，**真实 `SendInput` 一行没跑** |
| **剪贴板是内存后端** | `SelfTest.Run()`：`if (!_realClipboard) ClipboardAccess.UseMemory()` | 默认永不碰 Win32 剪贴板 → 系统剪贴板路径 0 覆盖（这是**对的**设计，但必须承认它测不到什么） |
| **提权全程 `--noelevate`** | `build.yml:91` | `TestElevation` / `TestElevationRoute` / `ElevatedPick` 全部走非提权分支 |
| **无硬件音频设备** | `SelfTest.Osd.cs:57` | 音量只剩 `TestVolumeCore` 的数学 |
| **无 WMI 亮度** | runner 是虚拟机 | `BrightnessService` 的 DDI/DDC 那半条链路永远不进 CI |
| **无第二块屏 / 无竖屏 / 无 HDR** | — | `ScreenPlacement`、`ipglass` 旋转、HDR 格式全部未验 |

**一句话给这一段**：这条流水线现在的信息量是 **0 比特**。它既不能证明"没坏"，也不能证明"坏了"。

### 2.4 最小可行的改造（下周能做完）

1. **把 `selftest` job 的 `continue-on-error` 改成 `false`，同时把已知环境依赖的用例改成真"跳过"**：给 harness 加 `Skip(reason)`，计入独立 `_skipped`，并且——
2. **CI 模式（`--selftest --ci`）下：跳过数 > 0 就失败**。理由：CI 上不应该有"环境限制"，凡是环境受限的都该在 `--ci` 里被排除，而不是被跳过。
3. **建白名单**：`--ci` 只跑一个显式列出的子集（先 600 条纯逻辑断言），其余不跑。宁可 600 条真绿灯，也不要 6,703 条假绿灯。
4. **在 `build` job 里补 `cargo build --release` 到 `src/ipglass` 与 `src/iphook`**，并把 `grep -a iphook.dll` 作为产物断言。

---

## 三、可落地的测试架构

### 3.1 工程布局（不动产品源码，只加两处）

```
Input-Plus/
├─ src/InputPlus/InputPlus.csproj           ← 改 1 行：加 InternalsVisibleTo
├─ tests/
│  ├─ InputPlus.Tests/
│  │  ├─ InputPlus.Tests.csproj             ← net10.0-windows / UseWPF / xunit
│  │  ├─ Data/                               ← [Theory] 数据源（从 SelfTest 抽出来的黄金数据）
│  │  ├─ Gestures/  Settings/  Qbar/  Sync/  Scroll/  Input/  Update/  Native/
│  │  └─ _Fixtures/                          ← 录制的 UIA 控件树、路径样本、损坏的 settings.json
│  └─ InputPlus.Tests.Native/               ← （可选）只跑 ipidx/ipglass/iphook 的 cargo 包装
└─ Directory.Build.props                     ← 可选：统一 InputPlusVersion
```

`InputPlus.Tests.csproj` 的四个关键点（不加会踩坑）：

```xml
<TargetFramework>net10.0-windows</TargetFramework>   <!-- 主工程是 windows TFM -->
<UseWPF>true</UseWPF>                                <!-- 主工程引用 WPF 类型 -->
<RuntimeIdentifier>win-x64</RuntimeIdentifier>       <!-- 主工程钉了 RID，跟着钉 -->
<PublishSingleFile>false</PublishSingleFile>         <!-- 否则测试宿主被打成单文件 -->
<IsPackable>false</IsPackable>
```

主工程加一行（`internal` 类型是主要障碍：`WgStrokeDistance`、`QbarNameScore`、`JsonNodeTool`、`HotkeyCombo` 全是 `internal`）：

```xml
<ItemGroup>
  <InternalsVisibleTo Include="InputPlus.Tests" />
</ItemGroup>
```

**为什么不拆 `InputPlus.Core` 类库**：拆库要动 509 个 `.cs` 文件的命名空间与两个 csproj，回归面覆盖全部；而 `InternalsVisibleTo` + 引用 exe 是**零行为变更**。等第一版 30 条用例跑绿了再考虑拆库，那时拆库的收益（能跑在 Linux 上）才有意义。

**一个必须承认的取舍**：测试工程引用 WPF 主程序集 ⇒ 测试进程也要起 .NET 10 桌面运行时 ⇒ **仍然只能在 Windows 上跑**。这是 `InternalsVisibleTo` 方案的天花板。真要在 Linux CI 上跑，只有拆库一条路（`InputPlus.Core` 目标 `net10.0`，不引 WPF）。

### 3.2 零改动可测的 14 个类型（逐个核过定义位置与可访问性）

| 类型 | 位置 | 形态 | 能挡住什么 |
|---|---|---|---|
| `WgStrokeDistance` | `Core/Gestures/WG/WgStroke.cs:254` | `internal static`，纯函数 | 手势"改动后同一条笔画认不出来/乱认" |
| `WgPath` / `WgStroke` | `Core/Gestures/WG/WgPath.cs:40` | `sealed class`，可构造 | 手势规范化、DP 简化、弧长 |
| `QbarNameScore` | `Core/Qbar/QbarNameScore.cs:27` | `internal static`，纯 | 搜索排序（"明明有这个文件却排第 40 条"）|
| `RecRules` / `RecMerger` | `Core/Suggestions/IRecommendationSource.cs:85` / `RecMerger.cs:41` | `public` | 建议列表去重/合并/上限/排序 |
| `JsonNodeTool` | `Core/Sync/JsonNodeTool.cs:16` | `internal static` | 备份序列化剔字段（P0-4 那条"活对象跨线程"） |
| `BackupMerge` | `Core/Sync/BackupMerge.cs:27` | `public static` | 两份备份合并（丢配置的另一条路） |
| `HotkeyCombo` | `Core/HotkeyCombo.cs:12` | `internal static` | 触发键/组合键解析往返、`vk0xXX` 兜底 |
| `DialogClassifier` | `Core/FileDialog/DialogClassifier.cs:21` | `public static` | 文件对话框判型（"Vista 家族 vs 老式 vs 文件夹"）|
| `DialogBarAnchor.GetTargetRect` | `Core/FileDialog/DialogBarAnchor.cs:70` | **`public static`，参数是 `DialogRect`（非 WPF 类型）** | 浮层贴对话框下沿还是上沿、超宽/超高时怎么翻、多 DPI 下的吸附 —— `ACCEPTANCE` Task1 #11/#12（拖动跟随、双屏 100%/150%）原本是"未实测"，纯函数化后自动有覆盖 |
| `ElevationState.ResolveRoute` | `Core/App/ElevationState.cs:98` | `internal static`，4 个 bool 入参 | 提权/非提权/钩子宿主三条路的判定表 —— 现在 `--selftest` 全程 `--noelevate`，这张表等于没测过 |
| `GestureService.StrokeExpired` | `UI/GestureService.cs` | **`static` + 纯时间参数** | 8 秒看门狗（已经在自检里，说明这个形态好）|
| `SmoothScrollService` 曲线/节拍 | `Core/Scroll/SmoothScrollService.cs` | 需拆 2 个 `internal static`（见下） | 滚动位移漂移、首帧被抽、120Hz 帧间隔 |
| `AppSettings` 迁移/往返 | `Core/Settings/AppSettings.cs` | `public` | 升级丢设置项、`5.15.0` vs `1.0` 版本比较 |
| `ipglass` 旋转/格式数学 | `src/ipglass/src/{lib,shaders}.rs` | Rust 纯函数 | 旋转屏错位、HDR 灰板（**L1/L2**） |

**唯一需要"微改"的一处**：`SmoothScrollService` 的曲线与帧间隔目前是私有实现，需要抽两个 `internal static`：

```csharp
internal static int FrameIntervalFromHz(int hz)      // 60→16 / 120→8 / 144→7 / 165→6，clamp[6,16]
internal static double Advance(double remaining, int frameMs)   // 每帧吃掉多少、余量会不会漂
```

这是 10 行改动、零行为变更，但它把 S1~S4 四项优化从"仍需真机确认"变成"有单测"。

### 3.3 首批 30 条用例（按"能挡住哪类真实事故"排序）

排序原则：**先挡已经发生过的事故，再挡"事故形态已经出现过"的同类，最后才补覆盖率。**

| # | 用例 | 挡哪次真实事故 / 形态 | 文件 | 断言要点 |
|---|---|---|---|---|
| 1 | `Brightness_FastPath_StartsPump` | **2026-10 亮度键不动**（`CODE-REVIEW` §补充） | `Windows/BrightnessServiceTests` | 预热 → 走快路径 → 推进线程 `IsAlive` |
| 2 | `Settings_CorruptShell_RestoresFromBak` | **2026-11-17 数据丢失**（81 字节空壳） | `Settings/SettingsStoreTests` | 写空壳 → Load → 配置项回来 + `.broken-*` 存在 |
| 3 | `Settings_BakRotation_AtomicUnderKill` | 同上（`.bak` 被写成默认设置） | 同上 | 写一半即"断电"→ `.bak` 仍是完整 JSON |
| 4 | `Settings_ThreeLayerRecovery_GoodIsLast` | 同上（`.good` 是最后一层） | 同上 | 主文件坏 + `.bak` 坏 → 从 `.good` 恢复 |
| 5 | `Settings_RoundTrip_KeepsUnknownFields` | 升级后设置项静默消失 | `Settings/AppSettingsTests` | 未知字段原样保留 |
| 6 | `Settings_LastVersion_NumericCompare` | `5.15.0` 被当成比 `1.0` 新 | 同上 | 字符串比较的坑 |
| 7 | `JsonNodeTool_StripFields_DoesNotMutateSource` | P0-4 备份序列化活对象 | `Sync/JsonNodeToolTests` | 源 JsonNode 不变 |
| 8 | `BackupMerge_MergesTwoArchives_NoLostKeys` | 恢复备份后按键变少 | `Sync/BackupMergeTests` | 并集 + 冲突取新 |
| 9 | `Crypto_WrongPassword_NoPlaintextLeak` | 备份密码/本地加密 | `Sync/CryptoBoxTests` | 错误密码返回 false + 不吐半截 |
| 10 | `StartupPassword_IterationClamp` | 手改 `startup.json` 绕过 | `Settings/StartupPasswordTests` | `[10_000, 10_000_000]` 外一律拒 |
| 11 | `Update_NormalizeDigest_AllFourFormats` | 更新包校验永远不过 | `Update/UpdateServiceTests` | `sha256:` / 空格 / `=` / 裸摘要 + `sha256` 本身是十六进制的坑 |
| 12 | `Update_ApplyAndRestart_RefusesEmptyDigest` | 摘要为空 ⇒ 不校验（现在会装任意包） | 同上 | 期望**拒绝** |
| 13 | `Update_PickAsset_NoMatch_ExactFalse` | 下错包（Win7/x86 名） | 同上 | 只有一份 win-x64 资产时的选择 |
| 14 | `HotkeyCombo_RoundTrip_AllKeys` | 改键后组合键显示/生效不一致 | `Input/HotkeyComboTests` | f(VK,mods) → 文本 → f⁻¹ |
| 15 | `HotkeyCombo_UnknownKey_FallsBackToVk0x` | 未收录键不能绑（P1-4） | 同上 | `vk0xE8` 可解析 |
| 16 | `WgStrokeDistance_IdenticalIsZero` | 手势改动后同笔画不认 | `Gestures/WgStrokeDistanceTests` | 自比 = 0 |
| 17 | `WgStrokeDistance_MirroredIsLarge` | 镜像手势误判 | 同上 | 左右镜像距离 > 阈值 |
| 18 | `WgCanonical_SameShapeDifferentScale` | 小屏画的手势大屏不认 | `Gestures/WgCanonicalTests` | 缩放不变性 |
| 19 | `WgSimplifyDP_PreservesEndpoints` | 简化后末点漂移 | 同上 | 首末点不变、点数下降 |
| 20 | `QbarNameScore_ExactPrefixBeatsSubstring` | "有这个文件却排很后" | `Qbar/QbarNameScoreTests` | 有序三元组 |
| 21 | `QbarNameScore_ChineseVsPinyinTieBreak` | 中英混排排序 | 同上 | 中文优先 |
| 22 | `RecRules_ExcludesTmpByDefault_WhitelistOverrides` | 建议里混进 .tmp | `Suggestions/RecRulesTests` | 白名单覆盖黑名单 |
| 23 | `RecMerger_DedupesAndMergesBadges` | 同一文件出现两次 | `Suggestions/RecMergerTests` | 7→3，badge 合并 |
| 24 | `RecMerger_CapsAt2000` | 列表爆内存 | 同上 | 2500→2000 |
| 25 | `DialogClassifier_VistaSave_Uia` | 回填到错控件 | `FileDialog/DialogClassifierTests`（用 `_Fixtures/` 里录的控件树） | route=Uia |
| 26 | `DialogClassifier_FolderPicker` | **AutomationId 1152 那次修复** | 同上 | 判为 folder |
| 27 | `Scroll_TotalDistance_NoDrift` | 平滑滚动累加漂移 | `Scroll/SmoothScrollTests` | Σ帧 = N×delta（±1px） |
| 28 | `Scroll_FirstFrameAlwaysWrites` | **H2 那次的"按下→立刻动"** | 同上 | rate=2 时首帧仍写 |
| 29 | `Scroll_FrameInterval_MapsHz` | 120/144/165Hz 屏节拍 | 同上 | 16/8/7/6，clamp |
| 30 | `Loc_F_UnknownKeyOrBadArgs_NeverThrows` | 语言包缺项导致界面崩 | `I18n/LocTests` | 回退原文 + 不抛 |

**加分项（第 31~35，半天能写完）**：`DialogBarAnchor.GetTargetRect` 的四种放置（下沿/上沿/左右夹紧/贴边收窄）+ 双 DPI 换算、`ElevationState.ResolveRoute` 的 4×4 判定表、`ipglass` 的 `rotation_uv()` 四象限 `cargo test`、`make_target_fmt()` 的格式分支、`FilePath_Normalize`（长路径 / UNC / 尾部点空格）。

> 第 31、32 条特别划算：`GetTargetRect` 和 `ResolveRoute` 都是**参数全是值类型的纯静态函数**，一行 mock 都不用写；而它们对应的正是 `ACCEPTANCE.md` 里"未实测"最多的两块（浮动搜索栏定位 12 条里 9 条未实测；提权链路因为 `--noelevate` 全程不可测）。

**排期建议**：1~4 天写 1~10（全是文件系统与加密，最稳、最不依赖环境），1 天写 11~13，1 天写 27~29。**30 条里没有一条需要真机**，这是选它们的第一标准。

### 3.4 把 SelfTest 的黄金数据变成 `[Theory]` 数据源（机械路径）

**已有资产**：`CheckEqual("<名字>", <表达式>, <字面量>)` 共 **1,293 处**，形态完全规整。

**第一步（2 小时，脚本）**：写 `tools/extract-golden.py`，正则扫 `SelfTest*.cs`，产出 CSV：

```csv
file,method,name,expr,expected,kind
SelfTest.FavoriteFile.cs,TestFavoriteKeywords,关键词：Annual Report 2024 → ar,Keyword("Annual Report 2024"),"ar",string
```

已核过的样本：

```csharp
CheckEqual("关键词：Annual Report 2024 → ar（数字跳过）", Keyword("Annual Report 2024"), "ar");
CheckEqual("缓动：t=0 → 0", Ease(0), 0.0);
```

**第二步（1 天）**：`Data/GoldenData.cs` 里放 `public static TheoryData<string, string>`，用例写成：

```csharp
[Theory]
[MemberData(nameof(GoldenData.FavoriteKeywords))]
public void FavoriteKeyword_MatchesGolden(string input, string expected)
    => Assert.Equal(expected, FavoriteCapture.Keyword(input));
```

**第三步（关键，1 天）**：把**数据源的生产者**反向接到 SelfTest 上——`SelfTest.FavoriteFile.cs` 改成遍历同一份 `GoldenData`：

```csharp
foreach (var (input, expected) in GoldenData.FavoriteKeywordsRows)
    CheckEqual($"关键词：{input} → {expected}", Keyword(input), expected);
```

这样**一份数据，两个执行器**（xUnit 有隔离和并行，`--selftest` 保留"在我机器上跑一遍"的能力），从此不会出现"自检绿了但没人知道绿的是什么"。

**不要试图把 1,293 条全搬完**。先搬 200 条（有字面量、无环境依赖、无静态状态的那批），剩下的留在 SelfTest 里当冒烟。

---

## 四、UI / E2E 策略

### 4.1 现有资产盘点

| 资产 | 数量 | 现状 |
|---|---|---|
| `tools/e2e_*.py` | 8 个（brightness / ime_typing / layer_idle / long_text_paste / qbar_dismiss / smoke / typing_capslock / typing_scancode） | **全部要求真实交互桌面**：`SendInput` + `SetForegroundWindow` + 记事本。全部手工跑，不进任何流水线 |
| `tools/probe_*.py` | 5 个 | 同 |
| `tools/e2e_startup_password.ps1`、`qbar-ime-e2e.ps1` | 2 个 | 同 |
| `tools/qbar-golden.ps1` / `qbar-golden-compare.ps1` | 2 个 | **有基线对照能力**（查询结果集 diff），但基线是"当天的磁盘内容"，天然漂移 |
| `docs/screenshots/*.png` | **80 张** | 事实上就是黄金基线，**但没有一个 CI 步骤拿它做比较** |
| `tools/cmp_png.py` | 1 | 逐像素精确比较（`diff` 计数 + `maxd`），**没有容差参数** |
| `--render <目录>` | 应用内 | 离屏渲染全部页面/浮层，**不受遮挡/焦点影响** —— 这是全套里最值钱的资产 |
| `--render-diag` | 应用内 | 额外输出布局度量 + **未翻译文案审计** |

**结论**：UI 回归的东西**全都已经有了**，缺的是"一条能跑的流水线"和"一个容差"。

### 4.2 分层建议

```
L0  纯逻辑 xUnit                     ← §3，CI 必过，< 10s
L1  离屏渲染像素回归（--render）      ← 自托管 runner / 任意 Windows，无需桌面，CI 必过
L2  进程内自检子集（--selftest --ci）  ← 需要会话但不需人，自托管 runner，CI 必过
L3  E2E（e2e_*.py）                  ← 需要真实交互桌面，**每晚一次**，不拦 PR
L4  人手验收（ACCEPTANCE.md）          ← 只在发版前，且必须有勾选表
```

**L1 是本次审查最大的机会**：`--render` 不依赖桌面、不依赖焦点、不依赖 DPI 缩放（离屏），**可以在 GitHub 的 `windows-latest` 上直接跑**。现在这一层是空的。

**L2 的前提**是 §2.4 的改造（`--ci` + 白名单 + 跳过即失败），并且**必须有自托管 runner**：GitHub 托管的 runner 没有交互会话，`SetForegroundWindow`、`WH_KEYBOARD_LL`、UIA 全不可靠。给一台常开 Windows 机器装 self-hosted runner，标注 `[self-hosted, windows, desktop]`，L2/L3 都跑在上面。成本：一台机器 + 1 小时配置。

**L3 的会话隔离**：不要跑在登录会话里（会和真人操作抢键）。用 `psexec -i <session>` 开一个专用会话，或者更简单——**跑之前先检测并拒绝**：

```python
# 现有 e2e 脚本都缺这一步
if get_foreground_window_class() != expected: abort("检测到有人正在操作这台机器，放弃本次 E2E")
```

### 4.3 哪些指标值得做断言（都已存在埋点，缺的是阈值）

| 指标 | 现有来源 | 建议阈值 | 采集方式 |
|---|---|---|---|
| 首屏建议耗时 | `--suggestions-probe` 已打 `FirstScreen(20)` ms | **p95 ≤ 80ms**（`ACCEPTANCE.md` Task1 #16 已经定了这个预算，但没人执行） | 探针写 JSON → CI 读数 |
| Qbar 查询 p95 | `--qbar-bench`（实测 19.2ms / 预算 50ms） | p95 ≤ 50ms，均值 ≤ 15ms | 同上 |
| 手势覆盖层首帧 | `--gesture-overlay-diag`（已测"建窗/首帧要多久"） | 首帧 ≤ 1 帧（16ms） | 同上 |
| 空闲 CPU | `GetProcessTimes` 前后差 | **60s 窗口内 < 500ms**（≈0.83%，K1 的目标是 ~0%） | 新增 `--perf-idle <秒> --out=<json>` |
| 工作集内存 | `Process.WorkingSet64` | 稳态 < 150MB，24h 增长 < 20MB | 同上 |
| GDI / USER 句柄数 | `GetGuiResources` | 24h 内不单调增长（**句柄泄漏是常驻程序的头号杀手，现在完全没看**） | 同上 |
| 面板出现延迟 | `e2e_qbar_dismiss.py` 的计时 | ≤ 120ms | L3 |
| 启动到托盘就绪 | **没有埋点**（见下） | ≤ 900ms | 需新增 |

> **启动链目前一个耗时测点都没有**（架构审查并行确认）：全仓唯一的启动数字是 csproj:73-74 注释里的"5 轮 A/B 中位数 718ms"和 `CHANGELOG.md:8232` 的旧版 180ms —— 都是**一次性的手工测量，没有留在代码里**。`App.xaml.cs` 里仅有的两个 `Stopwatch` 都在 `--pick-test` / `--selection-test` 分支里，测的是取词耗时，与启动无关。
>
> **最小动作（半天）**：在 `App.OnStartup` → `StartupPipeline` → `Host.Start()` → 首帧 这几个阶段各打一行 `[boot] <stage> <ms>`（自进程启动算起，用 `Environment.TickCount64` 减 `Process.StartTime`，不依赖外部计时器）。有了这一行，`--perf-idle` 或 `--diag` 顺手就能输出"冷启动 = 900ms（其中 WPF 初始化 320 / 设置加载 180 / 索引 Arm 40 / 钩子 60）"。
>
> 为什么这条必须做：`--render` 的像素回归能告诉你"界面变了"，但**告诉不了你"变慢 200ms"**。而"冷启动变慢"是这个项目最容易被用户先感知、最难被现有任何手段发现的回归类型 —— 参见 `CODE-REVIEW` P0-1（20ms 定时器：静态看不出来、只有任务管理器 CPU 曲线能看出来）的同构问题。

> **`GetGuiResources` 那条要单独强调**：这是个常驻 24 小时的托盘程序，托盘图标、钩子、窗口句柄天天在创建/销毁。现在**没有任何用例看句柄数**，而"跑了三天之后右键菜单弹不出来"正是这一类。`--perf-idle` 里加两行 P/Invoke 就有了。

### 4.4 像素对比怎么才稳

`cmp_png.py` 现在是**逐像素精确**比较。对 `--render` 的离屏输出，这在不同 .NET 补丁版本、不同字体版本之间会炸。做法：

1. **固定渲染环境**：`--render` 的进程里，字体（微软雅黑 / Segoe UI）与 `dpiScale` 必须显式钉住，不用系统的；
2. **冻结时间**：所有动画/渐变/光标闪烁在 `--render` 时使用固定时间戳（这是**唯一需要动产品代码**的地方，`RenderTools` 里加一个 `FrozenClock`，约 20 行）；
3. **两级判据**：
   - 结构层（严格）：窗口尺寸、`--render-diag` 输出的布局度量（每个控件的 x/y/w/h）—— **断言这个，不靠像素**。这是最值的：布局回归用数字判，稳定且能看出"谁挪了"。
   - 像素层（宽松）：`|Δ| ≤ 2/255` 的像素占比 ≤ 0.5%，且不存在"整块差异 > 64×64"的区域（防"某块背景没画"）；
4. **基线入库 + 显式更新**：`cmp_png.py --update` 只在人工确认后跑，并把 `git diff docs/screenshots` 一起提交。**不允许 CI 自动更新基线**（那等于取消门槛）。

---

## 五、发布工程风险（逐条给结论）

### 5.1 版本号：6 处来源，1 处被校验

| # | 来源 | 消费者 | 有没有校验 |
|---|---|---|---|
| 1 | `csproj <Version>1.7.87</Version>` | 文件名、Release 名、manifest | ✅ `release.yml` 与 tag 比 |
| 2 | `csproj <FileVersion>` | exe 属性 → 用户看"我装的是哪个版" | ❌ 无 |
| 3 | `csproj <AssemblyVersion>` | **`UpdateService.CurrentVersion`** | ❌ 无 |
| 4 | git tag | `release.yml` 触发条件 | 只与 #1 比 |
| 5 | `CHANGELOG.md` 首行 `## vX.Y.Z` | `release.ps1` 抽成本版说明 | ❌ 无 |
| 6 | `dist/<版本>/manifest.json` | 排障、复核 | 由 #1 派生（安全） |

**结论 1（P1）**：`<AssemblyVersion>` 是**唯一会引发用户可见错误的漂移点**。csproj 自己的注释就写着这个坑：

> AssemblyVersion 必须跟 `<Version>` 一致：`UpdateService.CurrentVersion` 读的是 `Assembly.GetName().Version`（三段式），漏改的话发布包会自己弹一次「发现新版本」。

**最小动作（5 分钟）**——让两个值从 `Version` 派生，从根上消除错误来源：

```xml
<Version>1.7.87</Version>
<FileVersion>$(Version)</FileVersion>
<AssemblyVersion>$(Version)</AssemblyVersion>
```

再加一条 xUnit：`Assert.Equal(Version, Assembly.GetName().Version.ToString(3))`。

**结论 2（P0，最急）**：**tag 停在 `v1.7.33`，csproj 是 `1.7.87`，中间 54 个版本的改动没有 tag，其中 82 个文件连 commit 都没有。**

后果有三层：
- `release.yml`（tag 触发）事实上**废用**——没有任何 tag 能通过"与 csproj 一致"的校验；
- 发版只能靠本机 `tools/release.ps1`（§5.6）；
- **工作区是这批改动唯一的副本**。一次误操作 `git checkout .`、一次磁盘故障，v1.7.34~v1.7.87 全没，而且因为这些 tag 从没存在过，**连"从旧版恢复"都做不到**。

**最小动作（10 分钟，今天就该做）**：

```bash
git add -A && git commit -m "v1.7.87: 27 项优化 + 联想/磨砂/钩子下沉"
git tag v1.7.87
```

哪怕不发版、哪怕只是本地 tag。额外加一条 `pre-push` 钩子：`csproj Version` 与 `git describe --tags` 不一致时警告（不阻断，但让人看见）。

### 5.2 未签名 exe + 同渠道 SHA256：供应链评估

**现状**

- exe **无 Authenticode 签名**（`release.ps1` 里没有 `signtool`）。
- 更新摘要来自 GitHub API 的 `assets[].digest`，与二进制**同渠道、同信任域**：只能防"传输中损坏"，**不能防"仓库被入侵/资产被替换"**，也不能防拿到仓库权限的人。
- `ApplyAndRestart(downloadedPath, expectedSha256)` 在 `expected` 为空时**直接跳过校验**（代码里 `if (expected.Length > 0) { ...校验... }`）。
- 好消息：这段代码写得比行业平均好——staged 复制 → TOCTOU 二次校验 → 失败回滚到原程序 → 清 `Zone.Identifier`。**问题不在实现，在信任根。**

**方案取舍**

| 方案 | 解决什么 | 解决不了什么 | 成本 | 建议 |
|---|---|---|---|---|
| **Authenticode（OV/EV 证书）** | ① SmartScreen「未知发布者」→ 有名字的发布者；② UAC 弹框从蓝变白（安装/自启场景）；③ 部分杀软的白名单加权；④ 用户可右键看"数字签名" | 不防"签名者自己的账号被盗"（除非 EV + 硬件令牌 + 双人） | 证书 ¥2k–4k/年；EV 需硬件令牌/云 HSM；`release.ps1` 加 3 行 `signtool` | **✅ 首选**。这是唯一能改变**首次双击体验**的方案 |
| **minisign / ed25519 分离签名** | 更新包真伪（内嵌公钥，验 `.minisig`） | 不解决 SmartScreen / UAC / 杀软；用户看不懂 | 1 天（Rust/纯 C# 都有实现） | ⚠ 只有当**更新链路**是主要威胁模型时才值得；在 Authenticode 到位后是冗余 |
| **GitHub Artifact Attestations** | "这个二进制由这个 repo 的这个 commit 的这个 workflow 构建" | Windows 不认它；用户不会验 | 免费，加 1 个 action + `permissions: attestations: write` | **✅ 作为第二道**，防"Release 资产被换包"，且能让我们自己复核 |

**结论**：**Authenticode 优先，Artifact Attestation 搭车，minisign 不做。**

**两条零成本、下周就能做的加固（比证书更急）**：

1. `ApplyAndRestart` 的 `expected` 为空时**必须失败**（fail-closed）。现在等于"上游没给摘要就随便装"。
2. 更新前校验下载文件的 `CompanyName == "QQQOrange" && ProductName == "Input Plus"`（`FileVersionInfo`），挡掉"下到一个同样叫 InputPlus.exe 的别人的程序"。这两条各 5 行，各配 1 条 xUnit。

### 5.3 框架依赖（要求用户装 .NET 10 桌面运行时）的失败形态

**失败形态实测推断**（`SelfContained=false` + `PublishSingleFile` + `RuntimeIdentifier=win-x64`）：

缺运行时时，`apphost`（单文件包里的引导桩）找不到 `Microsoft.WindowsDesktop.App 10.x`，弹的是 **hostfxr 的原生 MessageBox**：

```
You must install or update .NET to run this application.
Framework: 'Microsoft.WindowsDesktop.App', version '10.0.0' (x64)
```

特征：**全英文、无品牌、没有一个中文字、链接指向 microsoft.com**。对一个中文托盘小工具来说，这和"软件坏了/中毒了"没有区别。而我们的 README 顶层确实写了依赖，但**用户是先双击、后看 README 的**（如果会看的话）。

**最小动作（半天）**：

1. 发一个 `InputPlus-Setup.exe`（200 行 WinForms 就够）：`dotnet --list-runtimes` 里没有 `Microsoft.WindowsDesktop.App 10.` → 一个中文提示框 + 一个"去下载"按钮（`Process.Start("https://aka.ms/dotnet/10.0/windowsdesktop")`）→ 装完再拉起主程序。**这一个动作能把"装不上"从 60% 掉到 ~5%。**
2. 如果不做引导器，退一步：Release 正文和下载按钮文案改成 **"第一步：装运行时（链接）；第二步：下 exe"**，并且在 exe 文件名里带提示（`InputPlus-1.7.87-需先装.NET10.exe`）。

**可验证性（这条可以完全自动化，而且现在没有）**：

```powershell
# 模拟"没装运行时"：把 DOTNET_ROOT 指向空目录 + 禁止 roll-forward
$env:DOTNET_ROOT = "$env:TEMP\no-dotnet"
$env:DOTNET_ROLL_FORWARD = "Disable"
$p = Start-Process .\dist\1.7.87\InputPlus.exe -PassThru -Wait -RedirectStandardError err.txt
# 断言：退出码 != 0，且 err.txt 里出现 "Framework" / "Microsoft.WindowsDesktop.App"
```

这一条放进 L1 层（不需要桌面），跑在 `windows-latest` 上就够。**它能防住的正是"某次发布把 SelfContained 改回 true / 忘了给 RID，结果包变成 70MB"这类事故。**

### 5.4 回滚与灰度：现在没有，而且被主动销毁

| 事实 | 位置 | 后果 |
|---|---|---|
| 更新后**第一次启动就删 `*.old-*.exe`** | `UpdateService.CleanupLeftovers()` | 唯一回滚物活不过一次重启 |
| 没有 `--rollback` / 没有降级入口 | 全仓 | 用户只能去 GitHub 找旧版，而 Releases 只推 latest |
| 更新后**不校验新版本是否可用** | `ApplyAndRestart` 启动新进程后即返回 `true` | 新版起不来（钩子装不上 / 数据打不开）→ 用户面对一个空桌面，**旧版已经被删了** |
| 无灰度 | — | 100% 直接推 |
| 失败自愈 | 只有"换文件失败 → 回滚文件" | 覆盖的是**安装那一刻**，不覆盖**装好之后跑不起来** |

**最小可用护栏（1~2 天，不需要服务端）**：

1. **两阶段更新 + 看门狗**（约 80 行）：
   - 更新前写 `%DataDir%\update-pending.json`：`{ "from": "1.7.86", "to": "1.7.87", "oldExe": "...old-183000.exe", "startedAt": ... }`
   - 新版本启动成功、稳定运行 60 秒（`Host.Start()` 完成 + 钩子 `IsRunning` + 设置可读）后删除该文件；
   - 下次启动时**若该文件还在**（说明上一版没活过 60 秒）→ 自动把 `oldExe` 换回来、重启一次、并把 `1.7.87` 写进 `update-blocked.json` 屏蔽 24 小时、Toast 告知"新版本启动失败，已退回 1.7.86"。
   - **这是唯一能防住"发了个起不来的版本"的机制**，而"发了个起不来的版本"这件事在任何项目里都是概率事件。
2. `CleanupLeftovers()` 改成**保留最近 1 个 `.old-*.exe` 7 天**（一个 `if`）。
3. **人工灰度**（零成本）：Release 先发 `prerelease: true` 24 小时，只让自己 + 2 位用户装；`UpdateService` 只认 `prerelease == false`（现在怎么处理需要确认，若认了 pre-release，用户会收到测试版）。
4. CHANGELOG 每版末尾加一行固定文案：「**回滚方法**：下载 vX.Y.Z 覆盖 exe，数据向后兼容」。

### 5.5 `IncludeDiagnostics` 默认 true：诊断入口的风险面

**先纠正一个前提**：`--selftest` 已经**不会**碰真实数据目录了（`AppPaths.ResolveDataDir` 在 `--selftest` 且无 `INPUTPLUS_DATA` 时重定向到 `%TEMP%\InputPlus-selftest-<pid>`，并清理 24 小时前的旧目录）。这是 2026-11-17 事故后修得最干净的一处。所以"用户跑一次自检把配置写坏"这个风险**已经关掉了**。

**真正的风险面是另外三件事**：

| # | 风险 | 证据 | 严重度 | 最小动作 |
|---|---|---|---|---|
| 1 | **47 个诊断开关全部跳过启动密码门 + 跳过单实例** | `CliFlags.DiagnosticFlags`（47 项）→ `StartupPassword.ShouldSkip` | 中。威胁模型里"拿到用户账户的人"本来就能删 `startup.json`（文档明说这是退路），所以**不扩大实质攻击面**。但 `--dump-triggers`（**解密后的**触发键/层配置）、`--dump-bindings`、`--settings-dump` 会把这些明文打到 **stdout**，用户截图 / 贴 issue 时一起泄露 | P2：输出默认写 `%TEMP%\*.txt`（多数已经是），**不再回显控制台**；`--dump-*` 需要 `--out=<路径>` 显式指定 |
| 2 | **`--gesture-import <文件>` 会整表替换真实手势表** | `CliFlags.Usage` 第 65 行「把手势表整表换成 WGestures 2 的配置」；不在 `DryRunFlags`，也不看 `DataDirIsRedirected` | **高**（数据破坏） | P1：导入前自动写 `gestures.json.bak-<时间戳>`；`!DataDirIsRedirected` 且未加 `--force` 时拒绝执行并打印原因 |
| 3 | **`--webdav-test <地址> [用户名] [密码]` 把密码放在命令行** | `CliFlags.Usage` 第 79 行 | 中（进 PowerShell 历史 / 进程列表 / 截图） | P2：去掉密码参数，只从设置读；或改成 `--webdav-test <地址> --ask` |
| 4 | **`--render` 在精简版（`IncludeDiagnostics=false`）上会变成常驻托盘进程** | `App.xaml.cs:1016`：`#if NO_DIAGNOSTICS` 下 `renderIndex = -1`，于是 `--render out` 走**普通启动** | 中（脚本里表现为"渲染卡住"，正是他们修过的 `--render-diag` 同类 bug） | P2：精简版遇到任何诊断开关 → 打印"此版本不含诊断入口"并 `Exit(3)`（`--selftest` 已经这么做了，把其余开关补齐） |
| 5 | `keys-trace.log` 是**明文按键日志**（VK 名 + 前台窗口标题），2MB 滚动，**没有时间上限** | `KeyboardHook.cs:368` | 中（用户为排障开 `--trace`，忘了关 → 长期明文键记录在磁盘上，随时可能被打包发给开发者） | P1：`--trace` 加**自动过期**（10 分钟 / 5000 条，二选一先到）+ 启动时 Toast 明确"正在记录按键"；日志首行写"此文件含按键记录，请勿公开" |

**结论**：`IncludeDiagnostics` 默认 true **不是安全问题，是"排障便利 vs 体积"的正常取舍**。真正该改的是上面 5 条"工具本身的破坏性/泄露面"，它们和"要不要把自检编进发布版"是两件事——**即使 `IncludeDiagnostics=false`，这些开关在 `--dump-triggers` 这类入口上依然存在**（`CliFlags` 里没有按 `NO_DIAGNOSTICS` 裁剪）。

### 5.6 发布流水线的真实形状（这一节最影响"能不能交付"）

```
声明中的流水线                      实际在用的流水线
─────────────────                  ─────────────────
tag push                           开发者的本机
  → release.yml                      → cargo build --release ×3（手工，在 3 个目录里）
    → cargo build ipidx              → dotnet publish（手工或 release.ps1）
    → release.ps1                    → release.ps1（只算哈希/清单，不编 cargo）
    → gh release                     → publish-release.py / push-via-api.py 上传
```

证据：

- `grep -in cargo tools/release.ps1` → **只命中注释**（"发布前要先把 Rust 侧的原生索引内核编出来"），**没有一行构建命令**；
- `github/workflows/*` 全历史里**从未出现过 `ipglass`**（`git log -S ipglass -- .github/` 为空）；
- 本地 tag 最新是 `v1.7.33`，而代码在 `1.7.87`；
- `dist/1.7.87/InputPlus.exe` 19,333,157 字节（`BUILD.md` 里写的"约 3.8 MB"已经严重过期 —— 文档没跟上发布形态）。

**这意味着三件事**：

1. **可复现性 = 0**：同一个 commit 在别人机器上 `release.ps1` 会直接失败（缺 dll），或者打出一个**缺 iphook** 的包（见下）。
2. **`iphook.dll` 是这条链路里最危险的空洞**：csproj 对 ipidx / ipglass 都有 `Error` 守卫，对 iphook **只有一句注释**（"可选依赖：文件不存在也照样构建"）。忘编 → 包照出 → `NativeHook.TryStart()` 返回 false → **静默退回托管钩子**。v1.7.68 的全部工作（K1 事件泵、K2 Win 键伪装、K4 分级透传）在这台用户机器上**一行都不生效**，而且日志里只会有一行不起眼的 warn。这正是 csproj 自己写的那句"比直接构建失败难查一百倍"的翻版。
3. **`artifacts/` 里有 6 个历史产物目录**（`publish-20261128-0004`、`publish-revert-20261128`、`decomp`、`verify`…）+ `InputPlus.prev.exe`，说明"手工回滚"是常态而不是例外。

**最小动作（按性价比排序）**：

| 动作 | 工作量 | 收益 |
|---|---|---|
| ① 给 `iphook` 加 `EnsureIpHookNative`（Release 缺则 Error） | 8 行 | 关掉"招牌功能静默缺席" |
| ② `tools/release.ps1` 开头加 3 条 `cargo build --release`（ipidx / ipglass / iphook） | 15 行 | 发版从"依赖机器状态"变成"依赖源码" |
| ③ `build.yml` 的 `build` job 补同样 2 条 cargo | 6 行 | CI 从"必红"变成"能绿" |
| ④ 产物断言：`grep -a iphook.dll dist/*/InputPlus.exe` 必须命中 | 2 行 | 把"功能在不在包里"变成一条可执行判据 |
| ⑤ 版本号派生（§5.1 的 `$(Version)`） | 3 行 | 消除"弹更新"类事故 |

**附属事实（核对过，与架构报告的口径不同，以本节为准）**：
- `artifacts/` **已经在 `.gitignore:78`**，`git ls-files artifacts` = 0，git 完全忽略它 —— 所以**不存在"905MB 进了版本库"的问题**。
- 真实情况是"**427MB 堆在仓库根目录**"（本地实测 `du -sh artifacts` = 427M，含 `decomp/` 整套反编译工程与 6 个 `publish-*` 目录）。这是**磁盘卫生**问题，不是 git 卫生问题；风险是"新人 clone 后看到 427MB 的 `artifacts/` 以为是产物来源、或误把其中的旧 exe 当现行版本"。
- 建议：`artifacts/` 加一个 `README.md` 说明"这里是历史产物，不参与构建，可安全删除"+ 定期清理。**不建议**动 `.gitignore`（已经对了）。

#### 5.6.1 `iphook` 这条空洞，往下挖还有三层（与架构审查交叉验证后补充）

第一层已经在 R2 写了：**没有构建守卫**。往下三层，一层比一层更难发现：

| 层 | 事实 | 为什么更糟 |
|---|---|---|
| ① 文档层 | `grep -ic iphook BUILD.md` = **0** | BUILD.md 第 1 节教 ipidx、第 1.5 节教 ipglass，**完全没有 iphook 这一节**。按文档从零构建的人**不会知道要编它** —— 这比"忘了编"更根本：这是"没人被告知要编" |
| ② 产物层 | `Content Include` 用的是 `CopyToPublishDirectory="PreserveNewest"`，**没有版本/时间戳/哈希校验** | 只要 `target/release/iphook.dll` 的 mtime 比发布目录新，它就会被静默打进包 —— 一个 11 月编的旧 dll 会跟着 12 月的 exe 一起发出去，而**没人能看出来**。ipidx / ipglass 至少还有 `Ensure*` 兜底"在不在"，iphook 连"是不是这一次编的"都没有判据 |
| ③ 自检层 | `SelfTest.Input.cs:2694` 的 `Check("原生钩子库可加载", NativeHook.ProbeLoadable())` 是**无条件断言**（这条写得对）；但 `if (hook.NativeMode)` 里的 `Check("原生钩子已接管键盘", ...)` **在退回托管时整块跳过** | 所以自检能抓"dll 根本不在"，抓不住"dll 在、能加载、但没接管"（导出不全 / `TryStart` 失败 / `CLP_NATIVE_HOOK=0`）。而后者恰恰是"看起来装了其实没生效"的那一半 |

**影响面比"少个优化"严重**：`KeyboardHook.cs:566` 的注释写着"这条路失败就是退回，**不会变差**"。**这句话在 v1.7.68 之后已经不成立** —— 退回托管钩子会同时静默丢掉四项修复：

- **K2 `disguise_win_combo`**（吞掉 Win 组合键后补一次 Ctrl，否则开始菜单会弹）
- **vk×16 修饰键掩码吞键表**（就是"进层后 Ctrl+C 被吞"那个修复）
- **D13-04 小键盘扫描码归一**
- **K1 事件驱动泵**（`iphook_wait`，空闲 CPU 从 ~0.3% 降到 ~0%）

也就是说：**"包里有没有 iphook.dll"这一个比特，决定了四项用户体验修复是否生效，而它既没有构建期保证，也没有自检期保证，文档里还查不到。**

**修法（合并架构报告 A15，共 4 条、约 40 行）**：
1. csproj 加 `EnsureIpHookNative`（Release 缺则 `Error`，与 ipidx/ipglass 对齐，8 行）；
2. `BUILD.md` 补第 1.6 节"编原生键盘钩子（iphook.dll）"，与 1/1.5 同格式；
3. `SelfTest.Input.cs:2693` 的 `if (hook.NativeMode)` 改成**无条件断言** `NativeHook.IsActive || !ProbeLoadable()` —— 即"dll 在就必须真的接管"，否则红；
4. 产物断言：`grep -a iphook.dll dist/*/InputPlus.exe` 必须命中，且比对该 dll 的 mtime 不早于本次构建（或干脆在 `release.ps1` 里先 `cargo clean -p iphook` 再编）。

---

## 六、风险登记册

| ID | 优先级 | 风险 | 触发条件 | 影响 | 现有护栏 | 建议最小护栏 |
|---|---|---|---|---|---|---|
| **R1** | **P0** | 82 个未提交文件 + tag 停在 v1.7.33，工作区是唯一副本 | 误 `git checkout .` / 磁盘故障 | 丢失 v1.7.34~87 全部改动，**且无 tag 可回** | 无 | `git add -A && git commit && git tag v1.7.87`（今天，10 分钟） |
| **R2** | **P0** | `iphook.dll` 无构建守卫 + **BUILD.md 里 0 次提及** + 打包无版本校验 ⇒ 忘编/编旧则**静默降级**，同时丢掉 K2/disguise、vk×16 吞键表、D13-04 小键盘归一、K1 事件泵 **四项修复** | 换机器 / 清理 target / 按 BUILD.md 从零构建 / CI 发版 | 用户报"按键不灵/进层后 Ctrl+C 失灵"无法复现；v1.7.68 的工作整批不生效 | 只有一句注释；`KeyboardHook.cs:566`"失败就是退回，不会变差"已过期；自检的 `NativeMode` 分支整块跳过 | ① `EnsureIpHookNative`（8 行）② BUILD.md 补 1.6 节 ③ `SelfTest.Input.cs:2693` 改无条件断言 ④ 产物 `grep -a iphook.dll` + mtime 校验（详见 §5.6.1） |
| **R3** | **P0** | CI `build` job 在干净 checkout 上必红（不编 ipglass） | 任何人推 main / 开 PR | 合并门形同虚设；`selftest` job 永不执行 | 无 | `build.yml` 补 2 条 `cargo build` |
| **R4** | **P1** | CI 的 `selftest` 是 `continue-on-error`，结论被丢弃 | 每次 PR | 6,703 条断言 0 信息量；回归全靠用户发现 | 无 | 加 `--ci` 白名单 + 跳过即失败 + 去掉 `continue-on-error` |
| **R5** | **P1** | 41 条断言写死 `true`（"跳过"算通过） | 已存在 | "全绿"结论不可信；剪贴板/窗口/对话框这些高危区恰好是重灾区 | 无 | harness 加 `Skip(reason)` 三态计数；CI 下跳过数 > 0 即失败 |
| **R6** | **P1** | 用例抛异常 → 后续 238 个用例不跑，只记 1 条失败 | 任一用例引入异常 | 一次"1 项失败"其实是"239 项没跑"，排障方向全错 | `RunAll()` 单个 catch | `T()` 里包 try/catch，记 `[ERROR] 方法名` 后继续（20 行） |
| **R7** | **P1** | 更新后**无健康校验、无自动回滚**，且 `CleanupLeftovers` 立刻删旧 exe | 发了一个起不来的版本 | 用户面对空桌面，旧版已删，只能手工找旧包 | 只有"换文件失败"时回滚 | `update-pending.json` 两阶段更新 + 60 秒健康检查 + 自动退回（80 行） |
| **R8** | **P1** | 更新摘要与二进制同渠道，且摘要为空时**跳过校验** | GitHub 账号/资产被替换；上游 API 不返回 digest | 装上被替换的 exe，代码执行 | SHA256（同源） | `expected` 为空即拒绝 + 校验 `CompanyName/ProductName`（10 行）；中期签 Authenticode |
| **R9** | **P1** | exe 未签名 | 每次首次下载 | SmartScreen「未知发布者」→ 用户放弃；UAC 蓝框劝退；杀软误报 | 无 | 买 OV 证书 + `release.ps1` 加 `signtool`；证书到位前用自签 + 文档说明 |
| **R10** | **P1** | 49 个 `SelfTest*.cs`（29,697 行）跑不了单测，天生不可并行/不可重跑 | 每次改动 | 回归周期以"十几分钟"计 → 没人愿意跑 → 实际不跑 | `--only` 子集过滤 | 建 `tests/InputPlus.Tests`，先搬 30 条（§3.3），从 §1.2 缺口 1~4 起 |
| **R11** | **P1** | 版本号 `AssemblyVersion` 与 `Version` 可漂移 | 手工改版本时漏一处 | 发布包自弹"发现新版本"（csproj 注释已记录过） | 无 | `<FileVersion>$(Version)</FileVersion>` 等 2 行 + 1 条 xUnit |
| **R12** | **P2** | `--gesture-import` 覆盖真实手势表且无备份 | 用户/我们跑一次导入 | 用户自调手势全丢 | 无 | 导入前自动 `.bak-<时间戳>`；非重定向目录需 `--force` |
| **R13** | **P2** | `keys-trace.log` 明文按键记录无过期 | 用户开 `--trace` 排障后忘记关 | 长期明文键记录在磁盘，可能被打包外发 | 2MB 滚动 | 10 分钟 / 5000 条自动过期 + 首行警示 |
| **R14** | **P2** | 缺 .NET 10 运行时 → 英文原生 MessageBox，无中文无品牌 | 新用户首次双击 | 用户判定"软件坏了" | README 写了依赖 | `InputPlus-Setup.exe` 引导器（半天）；或改文件名 + Release 文案 |
| **R15** | **P2** | 精简版（`IncludeDiagnostics=false`）上 `--render` 变成常驻托盘进程 | 用精简版跑渲染脚本 | 脚本挂死，误判"渲染器坏了" | `--selftest` 有提示，其余没有 | 精简版对全部诊断开关统一 `Exit(3)` + 提示 |
| **R16** | **P2** | 80 张黄金截图无对比门槛；`cmp_png.py` 无容差 | 每次 UI 改动 | 视觉回归 100% 靠人眼 | 有人工 review | `--render` + 结构度量断言（`--render-diag` 已有数据）进 CI |
| **R17** | **P2** | 无常驻程序最关键的指标：GDI/USER 句柄数、24h 内存增长 | 跑几天之后 | "菜单弹不出来 / 越来越卡"这类无法复现 | 无 | `--perf-idle <秒> --out=json` 采 `GetGuiResources` + `WorkingSet64`（2 小时） |

---

## 七、主动补充

### 7.1 崩溃上报：有能力收，但没有出口

`App.xaml.cs:1209 OnUnhandled` + `AppDomain.UnhandledException` 都接了，但**只是写日志然后让进程死**。用户侧看到的是"突然消失"，开发者侧看到的是"没人报"。

**最小动作（半天，零服务端）**：
- 崩溃时把 `app.log` 尾部 200 行 + `Environment.OSVersion` + `CurrentVersion` + 最近 20 条动作名 写进 `%DataDir%\crash-<时间戳>.txt`；
- 下次启动检测到该文件 → Toast：「上次启动异常退出，[打开报告] [复制到剪贴板]」，一键复制一段可直接贴进 issue 的文本；
- 报告里**自动脱敏**（见 7.2）。

没有服务端也能把"用户说它崩了"变成"我有 stack"。成本极低，收益极高。

### 7.2 日志脱敏：现在的答案是"部分会泄露"

| 通道 | 现状 | 风险 |
|---|---|---|
| `logs/app.log` | **加密**（"app.log 那种加密块"） | ✅ 好 |
| `logs/keys-trace.log` | **明文** VK 名 + **前台窗口标题** | ⚠ 窗口标题会带文件名/网址/聊天对象名 → 等于记录了用户在干什么 |
| `CoreLog.Warn("保存设置失败：" + ex.Message)` 一族 | 异常消息里**带完整路径** | ⚠ `UnauthorizedAccessException` 会打全路径 → issue 里出现 `C:\Users\<真名>\...` |
| `--settings-dump` / `--dump-triggers` | 明文到 stdout | ⚠ 见 §5.5 |

**最小动作（半天）**：`CoreLog` 入口加一个 8 行的 `Redact(string)`：
```
C:\Users\<name>\...  →  %USERPROFILE%\...
\\server\share\...   →  %UNC%\...
邮箱 / 手机号 / 32+ 位十六进制 →  ***
```
在 `Write()` 里统一过一遍（一处改，全仓生效），配 1 条 xUnit（`Redact` 是纯函数，正好进 §3.3 的第 30 条旁边）。

### 7.3 隐私边界：三件事叠加的合规风险

把三件能力放在一起看，这不是"三个功能"，这是一个**完整的用户行为画像系统**：

| 能力 | 拿到什么 | 默认状态 |
|---|---|---|
| 低级键盘钩子 | **每一次按键**（可还原为输入内容） | 常开 |
| 剪贴板历史 | **复制过的所有内容**（含密码管理器复制出来的密码） | 需开启，开启后默认保存 |
| 全盘文件索引 | **这台机器上有什么文件、什么时候改的**（`ACCEPTANCE` 记到 676,594 条） | 需开启 |
| 前台窗口标题 | 用户在用什么程序、开着什么文档 | 由钩子/建议采集持续获取 |

**三个具体的合规/安全缺口**：

1. **剪贴板历史里的密码**：绝大多数密码管理器（1Password/Bitwarden/KeePass）复制密码后**不清空剪贴板**（多数默认 30~90 秒后清）。这段时间内本程序会把密码存进历史。**最小动作**：剪贴板历史加内置排除规则 —— 前台进程名命中密码管理器黑名单（`1Password.exe`/`Bitwarden.exe`/`KeePass.exe`/`KeePassXC.exe`）时**不入库**；并在设置页写明。这是 20 行代码 + 一张进程名表。
2. **数据落盘的加密边界不清**：`keys/local.key` 就在数据目录里（`DATA-LOSS` 复盘里提到"用 `keys/local.key` 解出来"）。也就是说"本地加密"是**防拷走单文件、不防拷走整个目录**。这没问题，**但必须有文档说明**——现在 README/设置页有没有说清"整个 InputPlus Data 目录要一起保护"，需要核实；没有的话用户会以为"我开了加密所以安全"。
3. **`--trace` 是事实上的键盘记录器**（§5.5 #5 / R13）。一个"键盘增强"工具带一个可随时开启的明文键记录器，在**企业终端管理/EDR 眼**里就是键盘记录器的特征码。这也解释了为什么会有杀软误报（§5.2）。**建议：`--trace` 在发布版里加一个显式确认 + 自动过期，并在代码注释里写清"这是诊断开关，不是功能"** —— 让将来做安全审计的人第一眼就能分清。

**一句话结论**：这不是"要不要做隐私政策"的问题，是**三个高危能力的默认值需要一个显式的、写在设置页上的边界**。三处最小改动（剪贴板黑名单、trace 过期、加密边界文案）加起来约一天。

### 7.4 首次安装体验的可验证性

现在的首次安装链路是**完全不可验证**的：`ACCEPTANCE.md` 里 20 条用例有 16 条"未实测"，没有一条是"全新机器从零到能用"。

**最小动作（半天，能变成 CI）**：把"首次安装"拆成 5 个可断言的步骤：

| 步骤 | 断言 | 自动化 |
|---|---|---|
| 1. 干净目录启动 | `%TEMP%\fresh-<guid>\InputPlus.exe --tray` 退出码 0、60 秒内 `InputPlus Data` 出现 | ✅ 可自动化 |
| 2. 首份设置是出厂值 | `settings.json` 里 `Global.Version == ""`、`Keys.Count > 0`（内置 59 条手势 + 默认键） | ✅ |
| 3. 托盘图标出现 | `Shell_NotifyIcon` 的窗口存在（按类名找 `InputPlusTray`） | ✅ |
| 4. 快捷键可用 | `e2e_smoke.py` 已有的"按住 Caps+Q → Qbar 出现" | ⚠ 需桌面 |
| 5. 卸载干净 | 删目录 + 清注册表 Run 项 + 无残留进程/钩子 | ✅ |

1/2/3/5 全部可以在**无桌面**的 CI 上跑。这一个脚本能挡掉的正是"首次启动崩在设置迁移上"这类最容易漏、最难被老用户发现的问题（老用户机器上已经有合法的 `settings.json`，永远走不到全新分支）。

---

## 附：本次审查用到的可复跑命令

```bash
# 断言/用例规模
grep -o -E "Check(Equal|Near)?\(" src/InputPlus/SelfTest*.cs | wc -l        # 5130
grep -c "T(nameof(" src/InputPlus/SelfTest.cs                              # 239
# 硬编码 true 的跳过断言
grep -n -E 'Check\("[^"]*(跳过|环境限制)[^"]*", true' src/InputPlus/SelfTest*.cs   # 41 条
# 版本漂移
git describe --tags          # v1.7.33-2-gbfbd9f7  ← 与 csproj 1.7.87 相差 54 个版本
git status --porcelain | wc -l   # 82
# 发布链路缺 cargo
grep -in cargo tools/release.ps1    # 只命中注释
git log -S "ipglass" --oneline -- .github/    # 空
# 原生库不入库
git ls-files src/ipglass/target src/iphook/target src/ipidx/target   # 空
# 干净环境应失败的那条守卫
dotnet build src/InputPlus/InputPlus.csproj -c Release -t:EnsureIpGlassNative
```

---

**审查范围声明**：本次未运行 `InputPlus.exe`（本机存在运行中实例，第三次 `WH_KEYBOARD_LL` 抢键风险大于收益），未修改任何产品源码，未运行 `cargo test`（沿用主理人已核实的 ipidx 55 项通过）。§1.2 / §5.6 中标注"应当是红的"的结论来自静态推理链（csproj 条件 + gitignore + workflow 内容），已给出单条复现命令；建议在任何结论落地前先跑一次干净 checkout 的 `dotnet build -c Release` 确认。
