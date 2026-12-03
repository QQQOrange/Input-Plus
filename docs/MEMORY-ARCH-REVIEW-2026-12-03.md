# Input Plus 内存与架构优化评估

- 日期：2026-12-03
- 对象：`v1.7.81`（`src/InputPlus`，445 个 `.cs` / 189,689 行 / 56 个 XAML）
- 测试机：Windows，单显示器 3840×2160 @200% 缩放，47.7 GB 内存，AMD RX 9070 XT
- 测量工具：`Get-Process` / `Get-Counter "\Process(x)\Working Set - Private"` / `dotnet-counters` / 自建 `VirtualQueryEx` 区域扫描器（vmlite）

---

## 一、结论（先看这段）

### 1. 任务管理器里的“500MB”是三个不同指标混在一起

同一时刻，同一个进程可以量出三个数，差一倍以上：

| 指标 | 含义 | 现状（托盘常驻） |
|---|---|---|
| 工作集（Working Set） | 含共享的字体、DLL、映射文件 | **341 MB** |
| **内存（专用工作集）** | 任务管理器默认“内存”列 | **175 MB** |
| 提交大小（Commit） | 已提交的虚拟内存，含换出的 | **243 MB** |

再叠加**钩子宿主**这个独立子进程（`InputPlus.exe` 的第二份拷贝）：**+77 MB 工作集 / +28 MB 提交**。
所以整机口径是 **≈418 MB 工作集 / ≈271 MB 提交**；打开 Qbar 搜一次，工作集到 **454–472 MB** —— 这就是“启动后 500MB”的来源。

### 2. 100MB 可行性：分口径回答，不能一句话答

- **“托盘空闲、面板没开”的专用工作集 → 可以到 90 MB 左右（已实测）**。现状 175 MB 里，**82 MB 是两个常驻预热浮层**，关掉即回。
- **“任何时候都 <100 MB”（含 Qbar 打开）→ 用 WPF 做不到**。本机实测：一个**空白 WPF 窗口**就要 84 MB 专用工作集 / 134 MB 提交；再加中文界面必然映射的 `msyh.ttc`、字体缓存、ICU，预算在画第一帧时就已经花完。
- **“提交大小 <100 MB” → 现状架构下不可能**。WPF 的 GPU/分层窗口提交内存在窗口销毁后**不会还给系统**（实测：预热→关闭→GC→`SetProcessWorkingSetSize` 后，专用工作集 91 MB，但提交仍是 175 MB）。只有**进程退出**才能归零。

**因此**：把目标写成“空闲专用工作集 ≤100 MB”是可达的；“全场景 ≤100 MB”必须改进程模型（见第六节），换 UI 栈（Win32/Direct2D 自绘）才有可能真正压到 100 MB 内。

### 3. 最值得做的五件事（按收益/风险排序）

| # | 动作 | 收益（实测/推算） | 风险 |
|---|---|---|---|
| 1 | 手势覆盖层不再常驻预热（改为首次用时创建 + 空闲关闭） | 提交 −64 MB / 专用工作集 −45 MB | 低（首笔手势多 30–60 ms） |
| 2 | 文件对话框浮层不再预热渲染 | 提交 −54 MB / 专用工作集 −37 MB | 低（首个对话框晚 30–50 ms 出现） |
| 3 | 钩子宿主瘦身（现在是第二个完整 .NET 进程） | 工作集 −65 MB / 提交 −24 MB | 中（要独立工程） |
| 4 | 索引生命周期收紧（空闲 5 分钟释放 + 旧索引目录清理 1.09 GB） | 搜索后回落 100–250 MB | 低 |
| 5 | 网页图标预热加熔断 | 空闲 CPU 2.25% → ~0.2%，异常 16 次/秒 → 0 | 低 |

1–2 两项合计，**空闲专用工作集 175 → 91 MB**、工作集 341 → 182 MB，这是本报告唯一“实测闭环”的结论（见 3.1）。

---

## 二、测量方法与原始数据

### 2.1 口径

- `WorkingSet64`：任务管理器“内存”列在旧版叫法上有歧义，这里只用它做总量参考；
- `\Process(x)\Working Set - Private`：**专用工作集**，最接近用户看到的“内存”；
- `PrivateMemorySize64`：提交大小；
- `dotnet-counters` 的 `dotnet.gc.last_collection.*`：托管堆（GC）实际占用；
- vmlite：逐区域 `VirtualQueryEx`，能把“31.64 MB”这种整块对回 `3840×2160×4` 的位图。

### 2.2 六种状态的实测值（每次冷启动、稳定 14–16 秒后采样）

| 状态 | 工作集 | 专用工作集 | 提交 | 说明 |
|---|---|---|---|---|
| 空白 WPF（无窗口，`ShutdownMode=OnExplicitShutdown`） | 40.6 | ~8（估） | 10.5 | 运行时底座 |
| 空白 WPF（一个空窗口） | 161.7 | 83.9 | 134.1 | **画第一帧的代价** |
| Input Plus 托盘，**关闭全部预热** | 212.0 | 93.0 | 122.1 | 只剩服务与钩子 |
| Input Plus 托盘，现状（全部预热） | 341.0 | 175.1 | 244.5 | 用户平时看到的值 |
| 预热 → 立即关闭 → GC + Trim | 181.8 | **90.7** | 175.3 | 验证“按需创建”可行 |
| Qbar 打开（未搜索） | 368.6 | 189.0 | 274.2 | +14 MB |
| Qbar + 一次搜索 | 454–472 | 267–290 | 370–389 | **“500MB”现场** |
| 钩子宿主子进程 | 76.8 | — | 28.4 | 24 线程 |

### 2.3 区域级证据（为什么是这些数）

全部预热状态下，vmlite 在进程里扫到三块 **31.64 MB** 的整块区域：

```
PRIVATE  32.00 MB   prot=0x404        ← GPU 可见的写合并映射
MAPPED   31.64 MB   prot=0x4          ← 分层窗口 DIB 段
PRIVATE  31.64 MB   prot=0x4          ← WPF 渲染目标/后缓冲
```

`3840 × 2160 × 4 B = 31.64 MB` —— 一块整屏 BGRA。**一个全屏透明覆盖层至少三块**。
同一份清单里还能看到 `msyh.ttc`（18.79 MB ×2）、`StaticCache.dat`（19.25 MB）、`~FontCache-*.dat`（16 MB + 8 MB + 12.40 MB ×2）、`icudtl.dat`（29.71 MB）。前四类是字体/字形缓存（**共享**，算工作集不算专用），ICU 是全球化数据。

关闭全部预热后，这三块 31.64 MB 与那批字体映射一起消失，提交从 244 → 122 MB。

### 2.4 GC 不是问题（别把它当主菜）

`dotnet-counters` 实测：托管堆 gen2 6.4 MB + gen1 2.9 MB + LOH 9.3 MB + gen0 3.9 MB ≈ **22 MB**，提交 31.9 MB。

对 GC 参数做了 A/B（空闲态）：

| 配置 | 专用工作集 | 提交 |
|---|---|---|
| 现状 `ConserveMemory=5` | 93.0 | 122.1 |
| `DOTNET_GCConserveMemory=9` | 93.3 | 122.7 |
| `DOTNET_GCDynamicAdaptationMode=1`（DATAS） | 93.4 | 121.5 |
| 两者同开 | 91.3 | 119.9 |

**最好的一档也只省 1.7 MB / 2.2 MB。** 结论：`csproj` 里那条 `ConserveMemory=5` 可以留着（无害），但**不要指望调 GC 解决内存问题**——这个程序 90% 的占用在原生侧。

---

## 三、内存去哪了（逐项归因）

### 3.1 两个常驻预热浮层：122 MB 提交（最大单一来源）

`AppHost` 启动时（`ApplicationIdle` 优先级）做了三件事：

| 位置 | 动作 | 提交增量 | 专用工作集增量 |
|---|---|---|---|
| `GestureService.Attach()` → `EnsureOverlay().WarmUp()` | `ShowPassive()` + `Hide()` 一个**全屏 4K** 透明窗口 | **+64 MB** | +45 MB |
| `AppHost.cs` → `FileDialogBar.WarmUp()` | 建窗 → `Show()` → `UpdateLayout()` → `Hide()` | **+54 MB** | +37 MB |
| `AppHost.cs` → `OsdWindow.Warmup()` | 亮度横条 | +2 MB | +1 MB |

- **手势覆盖层**：`GestureOverlayWindow.xaml` 是 `AllowsTransparency=True` + `IsHitTestVisible=False` + 尺寸=虚拟屏幕。200% 缩放下就是 3840×2160，WPF 分层窗口要准备 DIB 段 + 渲染目标 + 后缓冲，一块 31.64 MB，实测三块。为了“第一笔手势省 30 ms”，常驻付出 64 MB。
- **文件对话框浮层**：窗口本身只有 720×44 DIP，但 `Show()`+`UpdateLayout()` 会触发**本进程第一次中文文本布局**，把 `msyh.ttc`、`StaticCache.dat`、字形缓存、D3D 设备一次性拉起来。这部分开销不管谁先画字都得付，但“为了可能永远不出现的对话框先付掉”是不划算的。
- **验证**：把这两个 WarmUp 改成“预热后立刻 `Close()`”，再 `GC.Collect` + `MemoryTrimmer.Trim(true)`，专用工作集 **175.1 → 90.7 MB**、工作集 341 → 182 MB。这说明**按需创建 + 主动归还**这条路是通的。
- **注意**：`Close()` 只能归还工作集和私有页，**提交停在 175 MB 不再下降**（WPF 的 D3D/字体提交要等进程退出）。要连提交一起省，只能“根本不创建”。

### 3.2 4K + 200% 缩放把每一笔都放大 4 倍

1080p 上一块全屏位图是 8.3 MB，这台机器上是 31.64 MB。
凡是“全屏/整窗大小的离屏表面”，在本机上成本 ×4：覆盖层、截图/取词、模糊背景、手势轨迹层。
**这是本机特有但很常见的配置**（4K 屏默认 200%），优化时必须按这个前提算账。

### 3.3 字体与 ICU：约 130 MB 工作集（共享，不算专用）

`msyh.ttc` 18.79×2、`StaticCache.dat` 19.25、`~FontCache-*` 16+8+12.4×2、`icudtl.dat` 29.71。
这些是**映射文件**，物理内存全系统一份，不该按“它占了我 130 MB”理解；但任务管理器的“工作集”会算进去，用户截图时容易被吓到。
`InvariantGlobalization=true` 可以省掉 ICU 那 29.71 MB，但会改变 `DateTime.ToString`、字符串比较、`ToUpper` 等行为——**本程序有中文排序/拼音/日期展示，必须先审计再开**，不要为了 30 MB 冒功能风险。

### 3.4 索引：mmap 是“可回收的大块”，写缓冲是“真金白银”

- 数据目录 **1.7 GB**，其中当前文件索引 376 MB、正文索引 170 MB，另有 **4 份历史残留索引共 1.09 GB**（`.dirty/.loop/.storm/.storm2-20261125`）。
- tantivy 用 `MmapDirectory`（`src/ipidx/src/lib.rs:996`），打开索引后随着查询触碰的页进入工作集，**最多可到索引文件大小**；这些页可被系统回收，但任务管理器会算进工作集。
- 更硬的是写缓冲：`lib.rs:1016-1044` 明确写着 **2 个 writer × 32 MB/线程**，文件索引 + 正文索引同时在跑就是 **128 MB**，而且**合并的内存不受这个预算约束**（代码里记着一次 22.6 GB 的事故）。建索引/增量提交时冲到 450–500 MB 就是这么来的。
- 现有设计已经不错（启动只 `Arm` 不打开、`NoMergePolicy`、`ReloadPolicy::Manual`），问题在**收尾**：空闲释放是 30 分钟，且历史目录没人清。

### 3.5 钩子宿主：第二份完整的 .NET 进程

`钩子宿主启动：Direct` 之后，`InputPlus.exe` 会以宿主模式再起一个自己：**76.8 MB 工作集 / 28.4 MB 提交 / 24 线程**。
它只做一件事——装着 `iphook.dll` 收键、把事件通过管道送回来。用一整个 .NET + WPF 程序集去干这件事，代价是 77 MB。
`iphook` 本来就是 Rust 写的，理论上一个 NativeAOT 或纯 Rust 的 5–10 MB 宿主就够。

### 3.6 其余零碎

- 85 个程序集 / 213 个模块（WPF + WinForms + WMI + UIAutomation + MoonSharp + PdfPig + TinyPinyin + System.Drawing）；
- 38–64 个线程（每线程 1 MB 保留栈，实际提交几十 KB～几百 KB）；
- 2400–2500 个句柄（钩子、窗口、GDI、管道、文件映射）。

这些加起来是“关掉预热后那 93 MB”的主体，没有单项超过 20 MB，**不值得逐个抠**，值得做的是别让它们继续长（见第七、八节）。

---

## 四、优化方案（可执行）

> 每条都给：改哪里、怎么改、依据、预期收益、代价、怎么验。
> 收益均以本机实测为准；“推算”会标注。

### P0-1 手势覆盖层：从“常驻预热”改为“按需创建 + 空闲关闭”

**位置**：`UI/GestureService.cs:442`、`UI/Windows/GestureOverlayWindow.xaml.cs:344`

**改法**
1. `Attach()` 里删掉 `EnsureOverlay().WarmUp()`；`EnsureOverlay()` 保持懒建（第一次 `Begin()` 时创建）。
2. 新增“覆盖层空闲计时”：一笔手势结束后启动 3 分钟定时器；到点 `Close()` 并置 `_overlay = null`，同时 `GC.Collect(2, Forced, blocking: true)` + `MemoryTrimmer.Trim(true)`。
3. 设置项 `GestureOptions.PrewarmOverlay`（默认 **false**）保留给“我就是要零延迟”的用户，打开才走现在的预热路径。
4. 若担心首笔延迟，用**更便宜的热身**替代：只 `EnsureHandle()` 不 `Show()`（实测建句柄约 +3 MB，`Show()` 才是大头）。

**依据**：实测预热 → 关闭 → 回收后专用工作集 175 → 91 MB；本机一个空 WPF 窗口 84 MB 专用工作集，覆盖层是全屏透明窗口，只会更贵。

**收益**：提交 −64 MB，专用工作集 −45 MB，工作集 −64 MB。
**代价**：第一笔手势多 30–60 ms（只影响本次会话的第一笔）。**风险**：低。

**验收**：`--selftest --only=Gesture` 全过；手动划一笔看轨迹是否完整；任务管理器看“内存”列回落。

### P0-2 文件对话框浮层：不要预热渲染，改为首次命中时建窗

**位置**：`UI/AppHost.cs:511-519`、`UI/Windows/FileDialogBarWindow.xaml.cs:739`

**改法**
1. 默认不调用 `FileDialogBar.WarmUp()`；`FileDialogBarService.OnAppeared` 里第一次 `ShowBar` 时建窗（本来就有 120 ms 重试窗口，30–50 ms 的建窗时间可以吃掉）。
2. 保留 `WarmUp()` 但内部**只 `EnsureHandle()` + 读 DPI，不 `Show()`/`UpdateLayout()`**——这样模板不实例化，字体缓存不触发。
3. 若仍想要“列表首帧就绪”，把预热挪到**用户第一次打开文件对话框之后**（命中过一次就说明会用），而不是开机就付。

**依据**：`WarmUp()` 的成本几乎全在 `Show()` + `UpdateLayout()` 触发的首次文本布局（实测新增两处 `msyh.ttc` 映射与 `~FontCache-*`，合计 40 MB 量级），窗口本身 720×44 DIP 只值 1 MB 以内。

**收益**：提交 −54 MB，专用工作集 −37 MB。
**代价**：第一个对话框的浮层晚 30–50 ms。**风险**：低。

### P0-3 归还策略：把“关窗就还”做成统一出口

**位置**：`Core/MemoryTrimmer.cs`、`UI/AppHost.Shell.cs:110`、`UI/AppHost.Windows.cs:171`

**改法**
1. 新增 `MemoryTrimmer.AfterHeavyWindowClosed()`：`GC.Collect(2, Forced, true, true)` → `GC.WaitForPendingFinalizers()` → 再收一次 → `SetProcessWorkingSetSize(-1,-1)`。
2. 在 `GestureOverlayWindow.Closed`、`FileDialogBarWindow.Closed`、`QbarWindow.Hide` 之后调用（保留现有 30 秒节流，避免频繁抖动）。
3. **不要**在按键热路径上调（`Trim` 会让下一次分配重新缺页，反而卡）。

**依据**：实测“关闭 + GC + Trim”能把工作集从 341 压到 182、专用工作集到 91；不 trim 则只回到 278/144。
**收益**：让 P0-1/P0-2 的收益真正体现在任务管理器上。
**风险**：低（`SetProcessWorkingSetSize` 被组策略拒绝时已有降级处理）。

### P0-4 索引：**不动空闲释放**、只清理历史目录（已按上游依据修正）

**位置**：`Core/Qbar/QbarIndex.cs`、`Core/Qbar/Content/ContentIndex.cs`、数据目录

**先说结论：空闲释放保持 30 分钟，不回落到 5 分钟。**
初稿建议"缩到 5 分钟"，对照上游后否掉了：`src/ipidx/src/lib.rs` 的 `arm_merge_after`
（179 行）在**每次打开索引**之后都会把合并策略装回来，并最多跑 6 批合并
（`MERGE_MAX_STEPS_PER_SESSION`）；打开本身还要 mmap + 目录快照 diff。
把窗口压到 5 分钟，等于让"偶尔搜一下"的用户每次搜索都重新付一次合并，
而合并的内存**不受** `memory_budget_per_thread` 约束（同文件 1055 行记着一次
工作集 22.6 GB / CPU 417% 的事故）。真正该砍的"开机就打开"已由按需模式解决。

**改法（已实施）**
1. **启动时清理历史索引目录**：新增 `Core/Qbar/IndexHousekeeping.cs`，
   只删 `<活动目录名>.xxx` 且**一周没被写过**的副本（判据抽成纯函数，11 条自检钉住）。
   之所以不删"一周内"的：别人可能正在做重建实验，刚改名就删等于毁现场。
2. 清理跑在 `ArmLazy()` 的线程池上，不占启动预算；失败只记日志。
3. 空闲释放保留 30 分钟，并在代码里写清"为什么不是越短越好"，避免后人再改回去。

**依据**：本机 `file-index-tantivy.dirty/loop/storm/storm2-20261125` 合计 **1.09 GB**，
程序从不读取；`lib.rs:1016` 注释写明 2×32 MB/线程 × 两个 writer = 128 MB 硬开销。

**收益**：磁盘 −1.09 GB（7 天后自动生效）；避免"误开旧索引"与备份膨胀。
**风险**：低（只命中我们自己造的后缀，且有 7 天保护期）。

### P1-1 钩子宿主瘦身

**位置**：`Core/HookHost.cs`（宿主模式）、`src/iphook`（Rust）

**改法**（两档，按投入选）
- **A 档（小）**：宿主模式启动时加 `DOTNET_` 级裁剪——它不需要 WPF/WinForms，把宿主入口做成独立 `Exe` 工程，只引用 `InputPlus.Core` 的接口与 `iphook`，目标 `PublishTrimmed=true` + `PublishAot=true`。预期 77 MB → **15–25 MB**。
- **B 档（彻底）**：把宿主逻辑下沉进 `iphook.dll`，用一个 ~200 行的 Rust `cdylib` 宿主（托盘程序用 `CreateProcess` 拉起），预期 **5–10 MB**。

**依据**：实测子进程 76.8 MB 工作集 / 28.4 MB 提交 / 24 线程，而它只做“挂钩子 + 转发事件”。
**收益**：工作集 −50～−70 MB，提交 −20～−25 MB（全机口径）。
**风险**：中（钩子这条路不能出错，必须先做 A/B 灰度，保留回退开关）。

### P1-2 网页图标预热加熔断

**位置**：`Core/Icons/IconCache.cs:152` `WarmWebIcons`

**改法**：`WarmWebIcons` 内加“整批失败计数”，连续失败 ≥ 8 次就 `return`，并写一条 `.miss` 汇总；下次启动再试。同时把候选地址从 4 个降到 2 个（`/favicon.ico` + 一个公共服务）。

**依据**：实测空闲态持续抛 `HttpRequestException` 10 次/秒 + `TaskCanceledException` 6–12 次/秒，空闲 20 秒烧 0.45 秒 CPU（≈2.25% 单核）。数据目录里有 **44 个 `.miss`**，按每站 4 个候选算就是 ~176 次注定失败的请求。异常在 `CoreLog.Swallow` 里被吞掉，日志里看不到，所以一直没人发现。
**收益**：空闲 CPU 2.25% → ~0.2%；少一次启动风暴的 GC 压力。
**风险**：低。

### P1-3 图标缓存改 LRU，按档位限容

**位置**：`Core/Icons/IconCache.cs:474`、`Core/Icons/ShellIcons.cs:586`

**改法**：现在是 `Count > 256 → Clear()`（到顶全清，下一次全部重新解码，抖动 + 峰值）。改为 `Dictionary + LinkedList` 的 LRU（或 `MemoryCache` 带 `SizeLimit`），并按像素档位分别限容：28 DIP 在 200% 下只用到 32/48/64 三档，256 档只给“大图标”视图。

**依据**：`Buckets = {16,24,32,48,64,96,256}`，256×256×4 = 262 KB/张；一次全清会让 Qbar 下一帧同时解码几十张图。
**收益**：峰值 −10～20 MB，且消除“用着用着卡一下”。**风险**：低。

### P1-4 发布形态：默认不带自检

**位置**：`InputPlus.csproj` `IncludeDiagnostics`

**改法**：`IncludeDiagnostics` 默认 `true` → 发布脚本显式传 `false`。自检 29,340 行（占代码 15%）编进主程序集，虽然 JIT 只在调用时发生，但 IL/元数据、`--selftest` 相关类型静态构造、字符串常量都在镜像里。
**收益**：程序集更小、启动映射页更少；**内存收益 <5 MB**，主要是体积与攻击面。**风险**：低（但会让“让用户跑一次自检”的售后流程失效，要保留一个带自检的诊断包）。

### P2 进程隔离（唯一能让“提交”也回到 100 MB 级别的路）

见第六节。不是本轮该做的事，但如果“100 MB”是硬指标，这是唯一解。

---

## 五、100 MB 可行性推演

以本机（4K@200%）为准，按 P0 全部落地后的估算：

| 场景 | 现状专用工作集 | 优化后（估） | 能否 <100 MB |
|---|---|---|---|
| 托盘空闲（从未划过手势、没开过对话框） | 175 | **90–95** | ✅ 勉强 |
| 托盘空闲（已划过手势/开过对话框，窗口已关） | 175 | 95–105 | ⚠️ 临界 |
| Qbar 打开 | 189 | 110–125 | ❌ |
| Qbar + 搜索（索引已开） | 267–290 | 170–210 | ❌ |
| 任意时刻的**提交大小** | 243–389 | 175–280 | ❌ |

三条硬约束决定了上限：

1. **一个空白 WPF 窗口在本机就是 84 MB 专用工作集 / 134 MB 提交**（实测）。这是平台税，跟代码写得好不好无关。
2. **中文界面的字体映射 ≈ 60–70 MB 工作集**（`msyh.ttc` 两份 + `StaticCache` + 字形缓存）。共享页，但算工作集。
3. **WPF 的提交不归还**。窗口 `Close()` 之后专用工作集能压到 91 MB，提交仍 175 MB。

**所以：**

- 想把“任务管理器·内存”做到 **<100 MB**：**可行**，代价是“首笔手势/首个对话框多几十毫秒”，并且要接受“开过面板后会略高于 100”。
- 想做到 **“任何时候 <100 MB”**：**不可行**，除非
  - (a) 拆进程（下节），让 UI 进程空闲即退出；或
  - (b) 换掉 WPF，用 Win32 + Direct2D 自绘（工作量以人月计，不建议）。

---

## 六、架构评估：有没有重构价值

### 6.1 现状：一个 19 万行的单体，四个“影子实现”

| 维度 | 现状 | 问题 |
|---|---|---|
| 规模 | 445 个 `.cs` / 189,689 行 / 56 个 XAML | 单程序集，改一处要全量编译 |
| 头部文件 | `QbarWindow.xaml.cs` 4,390 行；`QbarSettingsView.xaml.cs` 4,294 行；`GestureService.cs` 3,873 行；`SettingsStore.cs` 3,012 行 | 上帝类，UI 与业务逻辑混在一起 |
| 自检 | 29,340 行（15%）在同一个程序集 | 发布体积、认知负担 |
| 钩子 | `Core/Input/KeyboardHook.cs`（C# 低级钩子，兜底）+ `NativeHook`（iphook）+ `Modules/HoldDrag/Input/HookEngine.cs`（**第三套**） | 三套键盘钩子，三套生命周期 |
| 本地化 | `InputPlus.Localization` 工程 + `Modules/HoldDrag/Loc.cs`（802 行，自带语言包） | 两套翻译，切换语言可能出现一半一半 |
| 键名表 | `Core/Input/KeyName.cs` + `Modules/HoldDrag/Input/KeysUtil.cs`（467 行） | 两套映射，新键要改两处 |
| P/Invoke | `Core/Interop/NativeMethods.cs`（138 个 `DllImport`）+ `Modules/HoldDrag/Platform/Native.cs`（114 个） | 252 个声明，大量重复 |
| 路径/日志 | `Core/AppPaths` / `CoreLog` + `Modules/HoldDrag/Platform/{AppPaths,Log}.cs` | 第二套日志落盘与目录解析 |
| 入口 | `App.xaml.cs` 里 44 个 `--xxx` 诊断开关、约 26 个分支 | 启动流程被诊断代码淹没 |

`Modules/HoldDrag` 共 **9,122 行**，是把 AltSnap 的 C 代码直译过来的“模块内自成一体”结构。它当年这样落地是对的（移植快、边界清楚），但**现在它同时持有第二套钩子、第二套日志、第二套路径、第二套本地化、第二套键名表**，这五样每一样都和 Core 有一份功能重叠的实现。

### 6.2 值得做的重构（按性价比排序）

1. **把 HoldDrag 的“基础设施”并回 Core**（估计可删 2,500–3,000 行）
   - `Loc` → 用 `InputPlus.Localization`；`Log` → `CoreLog`；`AppPaths` → `Core.AppPaths`；`KeysUtil` → `KeyName`；`Native` 里与 `NativeMethods` 重复的声明合并。
   - 保留它自己的 `AltDrag.cs` / `AltDragSink.cs` / `SnapEngine.cs`（那是 AltSnap 的真实逻辑，别动）。
   - 收益：少一套状态机、少一处“改了这边的日志那边看不到”的坑。
2. **把诊断入口从 `App.xaml.cs` 抽出去**（估计可减 600–800 行）
   - 用一个 `IDiagnosticCommand { string Flag; int Run(string[] args); }` 列表 + 反射/手工注册，`OnStartup` 只留“遍历匹配 → 执行 → Exit”。
   - 收益：启动路径可读，新增诊断不用改主流程。
3. **把 Qbar 的查询/排序/过滤从窗口里抽出来**
   - `QbarWindow.xaml.cs` 4,390 行里混了“数据准备 + 布局 + 交互 + 动画”。抽 `QbarViewModel`（纯 C#，可单测），窗口只留渲染与输入。
   - 收益：能被自检覆盖，内存上也便于“面板关闭即释放视图模型”。
4. **进程模型分三档**（真正的架构级优化）
   - `InputPlus.HookHost`（常驻，极简，5–25 MB）：钩子 + 事件转发；
   - `InputPlus.Core`（库）：动作、手势、索引、同步；
   - `InputPlus.UI`（按需）：Qbar/菜单/浮层，**空闲 10 分钟自己退出**，下次热键再拉起。
   - 这样“提交大小”才有机会长期停在 30–60 MB（宿主）+ 0（UI 未启动）。
   - 代价：进程间通信、启动延迟（冷启 UI 300–500 ms）、状态同步复杂度。**不建议一次做完**，先做 P1-1 的宿主瘦身验证收益。

> **不建议**整体重写。19 万行里真正“写坏了”的部分很少，主要是**边界没划清**（UI 里塞业务、模块里复制基础设施）。按上面 1→2→3 逐步收，风险可控。

---

## 七、可删除 / 可清理清单

### 7.1 代码（已确认零引用或重复）

| 文件 | 行数 | 判据 | 删除影响 |
|---|---|---|---|
| `Core/Gestures/FolderPeek.cs` | 99 | 全仓 `FolderPeek` 仅 1 次（自身声明），无调用 | 无。功能已由 `ForegroundFiles`/`QuickSwitchFolderProbe` 覆盖 |
| `Core/Gestures/WheelGestureSession.cs` | 176 | 同上，仅 1 次 | 无。滚轮手势走 `GestureService` 的 `Wheel` 分支 |
| `Core/Native.cs::TrimWorkingSet` | ~10 | 无调用方（`MemoryTrimmer` 已覆盖） | 无 |
| `Modules/HoldDrag/{Loc,Log,AppPaths,KeysUtil}.cs` | 1,828 | 与 Core 同名职责重复 | 需逐个替换调用点；建议按 6.2-1 做，不要直接删 |
| `Modules/HoldDrag/Platform/Native.cs` 中与 `NativeMethods` 重复的声明 | ~60 条 | 逐条比对 P/Invoke 签名 | 合并后编译期即可发现漏改 |
| `SelfTest*.cs`（15 个文件） | 29,340 | 仅 `--selftest` 用 | **不要删**，用 `IncludeDiagnostics=false` 从发布包排除 |

**总计可安全删除约 285 行死代码**；经 6.2-1 合并可再减 2,500–3,000 行重复实现。

### 7.2 数据与产物（不删也能跑，但占空间 / 制造误判）

| 项 | 体积 | 说明 | 处理建议 |
|---|---|---|---|
| `InputPlus Data/file-index-tantivy.{dirty,loop,storm,storm2}-20261125` | **1.09 GB** | 历史实验残留，程序不读 | 确认无实例运行后删除 |
| `InputPlus Data/file-index-tantivy` | 376 MB | 当前索引 | 保留；可 `--index-status` 看条数决定是否重建 |
| `InputPlus Data/file-content-tantivy` | 170 MB | 正文索引 | 若不用正文搜索可关掉开关并删除 |
| 仓库根 `dist/`、`dist-native/`、`out-test/`、`artifacts/`、`ke-work/` | **≈905 MB** | 全部未被 git 跟踪的构建产物/临时脚本 | 加进 `.gitignore`，本地清理 |
| `D:\software\myself\InputPlus.exe*.bak*` | **147 MB**（8 份） | 每次发版留的备份 | 只留最近 1 份 |
| `InputPlus Data/crash-context-*.log` | 每份 25–31 KB | 每次非正常退出留一份 | 已有“只留 5 份”的逻辑（`CrashGuard.cs:87`），无需改 |
| `InputPlus Data/icons/*.miss` | 44 个 | 图标下载失败标记 | 由 P1-2 熔断后自然减少 |

---

## 八、你可能忽略、但值得纳入优化的点

1. **“500 MB”里有一半是第二个进程**。`InputPlus.exe --hookhost` 是独立进程（77 MB 工作集）。任何“这软件占内存”的对比都要把两个进程加起来，否则会误判优化效果。
2. **空闲仍在烧 CPU**：实测 20 秒 0.45 秒 CPU（2.25% 单核），来源是网页图标预热失败风暴（10 次/秒 `HttpRequestException` + 6–12 次/秒 `TaskCanceledException`）。托盘程序空闲应当是 0.0x%。这也解释了笔记本上的“风扇偶尔转一下”。
3. **异常被 `CoreLog.Swallow` 吞掉**：`Swallow` 只记第一次，之后静默。上面那场风暴在日志里**一行都没有**。建议给 `Swallow` 加“同类计数”，退出时汇总一条。
4. **句柄从 2411 缓慢涨到 2512**（20 秒内）。样本太短不能定性泄漏，但托盘程序应加“句柄数 > 4000 时记一条告警”，否则长期运行（几天不关机）后可能出现 GDI/USER 对象耗尽。
5. **40–64 个线程**：每条 1 MB 保留栈。24 个在钩子宿主、其余在主进程。线程多本身不致命，但每个 `DispatcherTimer`/`System.Threading.Timer` 都可能带一条。当前 11 个 Timer，建议合并轮询（例如手势看门狗与覆盖层空闲判定共用一个 500 ms tick）。
6. **`AllowsTransparency=True` 的窗口在 WPF 里是软件合成**：不走 D3D 硬件路径，既慢又占内存。全屏轨迹层是最不该用分层窗口的地方——若将来要重做手势轨迹，Direct2D + `UpdateLayeredWindow` 能把 3 块 31.64 MB 压到 1 块。
7. **4K@200% 是隐藏乘数**：所有“整屏位图”类设计（截图、模糊背景、取词高亮、轨迹层）在这类机器上都是 4 倍成本。建议在代码里加一条约定：**任何全屏缓冲必须延迟到首次使用时分配，且用完即释放**。
8. **数据目录 1.7 GB 里有明文历史备份**（`settings-before-restore-*.json`、`drag-trace.txt` 等）。它们不影响内存，但和“本地数据加密”的设计目标冲突，应纳入同一套清理策略。
9. **`running.flag`、`elevation-hint.txt`、`clp-*.txt`** 这类诊断产物散落在数据目录根部，长期累积。建议统一进 `logs/` 并加 TTL。
10. **指标口径要写进 README/Release**：否则每次用户报“占用 500 MB”，我们都要重新解释一遍“工作集 ≠ 专用工作集 ≠ 提交”。建议在关于页直接显示三个数，并标注“任务管理器看到的通常是第二个”。

---

## 九、执行顺序与验收

### 阶段 0：先能测（半天）

1. 增加 `--mem-report` 诊断入口：打印 `WorkingSet / PrivateWS / Commit / GC heap / 句柄 / 线程 / 已加载程序集`，并可 `--mem-report --watch 60` 每 5 秒一行。
2. 把本报告的六态基线写进 `docs/`，作为后续对比基准（同一台机器、同一 DPI、同一数据目录状态）。

### 阶段 1：P0（1–2 天，收益 80%）

按 P0-1 → P0-2 → P0-3 → P0-4 顺序做，每步单独提交、单独量：

| 步骤 | 预期（专用工作集 / 提交） | 依据 |
|---|---|---|
| 基线 | 174 / 242 | 实测（多次 341±2 / 175±1.5 / 243±1.5） |
| 去掉覆盖层预热 | ≈130 / 180 | 提交实测；专用工作集为推算 |
| 再去掉浮层预热 | 93 / 122 | 实测 |
| 加关闭回收 | 91 / 122（一旦创建过窗口则提交停在 175） | 实测 |
| 索引 5 分钟释放 | 搜索后 10 分钟内回落到 110 左右 | 推算（取决于触碰页数） |

**回归门槛**：`--selftest` 全量 7751 项必须仍为 0 失败；`--only=Gesture`、`--only=FileDialog`、`--only=Qbar` 三个定向集全过。

### 阶段 2：P1（3–5 天）

- 钩子宿主瘦身（先 A 档 NativeAOT，量到 20 MB 再决定要不要 B 档）；
- 图标缓存 LRU；
- 预热熔断；
- 发布形态（诊断包与普通包分开）。

### 阶段 3：P2（按需）

进程隔离。**只有当“提交大小必须 <100 MB”成为硬指标时才做**，且先用 P1-1 验证“独立宿主”这条路的稳定性。

### 每个阶段的验证脚本（可直接跑）

```powershell
$exe = "…\InputPlus.exe"
$p = Start-Process $exe -ArgumentList "--tray" -PassThru
Start-Sleep 16
$p.Refresh()
$ws  = $p.WorkingSet64/1MB
$pws = (Get-Counter "\Process(inputplus)\Working Set - Private").CounterSamples[0].CookedValue/1MB
"WS={0:N1}  PrivateWS={1:N1}  Commit={2:N1}" -f $ws,$pws,($p.PrivateMemorySize64/1MB)
$p.Kill()
```

---

## 附：一句话回答你的三个问题

1. **为什么 500 MB**：两个进程（主 341 + 宿主 77）+ 两个常驻预热浮层（122 提交，其中覆盖层 64、对话框浮层 54）+ 搜索时索引 mmap 与 128 MB 写缓冲。
2. **能不能到 100 MB**：托盘空闲的“专用工作集”能到 90 MB 左右（实测）；“任何时候”或“提交大小”不能——WPF 的一个空窗口就要 84 MB 专用工作集，且提交不归还。
3. **架构要不要重构**：不要整体重写。按“HoldDrag 基础设施并回 Core → 诊断入口外提 → Qbar 视图模型抽离 → 进程三档”四步收边界，能减 3,000+ 行重复代码，并为将来的进程隔离留好缝。


---

## 十、实施状态（2026-12-03，v1.7.82）

| 项 | 状态 | 说明 |
|---|---|---|
| P0-1 覆盖层按需 + 空闲关闭 | ✅ 已实施 | 去掉预热；首次起手懒建；隐藏 3 分钟后 Close + GC + Trim |
| P0-2 浮层不预热 | ✅ 已实施 | 去掉 `WarmUp()` 调用；首次对话框建窗；收起 2 分钟后 Close |
| P0-3 统一回收出口 | ✅ 已实施 | 新增 `MemoryTrimmer.AfterHeavyWindowClosed()`，两处调用 |
| P0-4 索引空闲释放 | ⛔ **按上游依据维持 30 分钟** | 见该节修正说明 |
| P0-4b 历史索引清理 | ✅ 已实施 | `IndexHousekeeping`，7 天保护期 + 11 条自检 |
| P1-1 钩子宿主瘦身 | ⏸ 未实施 | 需独立工程 + NativeAOT；风险与收益不适合与本批同发 |
| P1-2 图标预热熔断 | ✅ 已实施 | 连续 8 站失败拉闸，不写 `.miss` |
| P1-3 图标缓存 LRU | ✅ 已实施 | IconCache 256 LRU；ShellIcons 512 FIFO |
| P1-4 发布形态 | ⏸ 未实施 | 建议发布脚本显式 `-p:IncludeDiagnostics=false`，需另配诊断包 |
| P2 进程隔离 | ⏸ 未实施 | 架构级，需单独立项 |
| 死代码清理 | ✅ 已实施 | 删 285 行（FolderPeek / WheelGestureSession / Native.TrimWorkingSet） |

**实测结果（同一台机器、同一数据状态、冷启动 20 秒后）**

| 状态 | 改前（专用工作集 / 提交） | 改后 |
|---|---|---|
| 托盘空闲 | 175 / 243 | **94 / 124** |
| 钩子宿主 | 77 工作集 / 28 提交 | 未变 |
| `--selftest` | 7770 项 | **7805 项，0 失败** |
