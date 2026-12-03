# Input-Plus 逐模块优化审查（2026-12-03）

审查对象：`D:\Local AI\git\Input-Plus源代码`（`bfbd9f7` v1.7.69 + 工作区未提交改动）
方法：6 个功能逐一对照各自的参考项目源码，只看"同一件事上游怎么解"，不看代码风格。
基线：`dotnet build`（Debug）通过；`cargo build --release`（ipglass）通过。

> 工作区在本次审查**之前**已有 48 个文件的未提交改动，本文只记录本次新增的 3 处修复。

> **本文第二节的 27 项已于同日逐项实施，逐条状态与改动点见
> [`OPTIMIZATION-DONE-2026-12-03.md`](OPTIMIZATION-DONE-2026-12-03.md)**。
> 其中 G3 只完成了一部分（脏矩形未做，理由与替代方案见该文档），H3 判定为不适用。

---

## 一、已修复的 bug

### BUG-1（P0）液态磨砂：把"只有光标动"当成"桌面来了新帧"，整条 Kawase 链白跑

**位置**：`src/ipglass/src/lib.rs` `Glass::capture()`（原 843-895 行）

**根因**：`AcquireNextFrame` 的返回值只说明"有东西变了"，而 **指针位置变化也算变了**。
此时 `DXGI_OUTDUPL_FRAME_INFO.LastPresentTime == 0`，桌面图像原样没有更新。
原实现对成功返回不区分，一律 `CopyResource` + `run blur`。

参考实现正是靠这一个字段判断的（`liquidDX11-main/glass/backdrop.cpp:274`）：

```cpp
bool new_image = (info.LastPresentTime.QuadPart != 0) || !have_first_;
if (new_image) { CopyResource(...); RunBlur(); }
```

**影响**：Qbar 面板开着、鼠标在面板附近移动时，每一拍都跑一次
1080p 的 6 级 down / 5 级 up（约 550 万像素写入、约 4000 万次采样）。
这是"面板开着就发烫/风扇转"的直接来源之一，且对画面没有任何贡献。

**改动**：首帧照常取；之后 `LastPresentTime == 0` 只 `ReleaseFrame` 直接返回。
模糊图与 `needs_compose` 保持原样（布局没变，画面本来就是对的）。

**验证**：`cargo build --release` 通过；`ipglass.dll` 已被 csproj 拷进输出目录。
现场验证方式：`--glass-diag` 看 `heavy` 的更新时间戳，静止+动鼠标时应不再刷新。

---

### BUG-2（P0）笔画采样靠 8ms 的 UI 定时器轮询，掉一帧就丢一段形状

**位置**：`src/InputPlus/UI/GestureService.cs` `OnPoll()` / `OnMouseMoveSample()`

**根因**：轨迹点一直由 `DispatcherTimer(8ms, DispatcherPriority.Render)` 主动去问
`GetCursorPos()`。三条损失叠加：

1. 定时器在**界面线程**上：设置页重排、Qbar 出图、覆盖层重绘都会把它挤后，
   实测一次卡顿 40~120ms，手快时这一段指针已经走过 200~500px，整段形状被跳过；
2. 定时器只会晚不会早，系统一忙 8ms 变 30ms，采样密度掉到 1/4；
3. 掉点之后 `(s, θ)` 曲线被拉直，引擎按弧长积分算出的距离对不上模板 → 判未识别。

用户可感知的说法就是「**画快一点手势时灵时不灵，慢慢画反而稳**」。

对照 WGestures 2：它的点**全部来自鼠标钩子的移动事件**（`A/D.cs:207` 入队、引擎线程消费），
并用 `GetMouseMovePointsEx` 把驱动攒下的历史点补回来（`A/D.cs:169-186`，一次最多 64 点）。
钩子事件"每动一下就来一次"，不依赖任何定时器，所以它没有这个问题。

**改动**：
- 钩子回调里加一条 O(1) 写入：`PushMoveSample(x, y)` 把坐标写进定长环
  （`_moveRing`，2048×2 int）。**单生产者、无锁**——钩子回调里加锁就是自找
  `LowLevelHooksTimeout`；写完再 `Volatile.Write` 发布序号（Release/Acquire 配对）。
- `OnPoll` 先 `DrainMoveSamples(_points, ref _last)` 把这一拍之间攒下的点按顺序并进轨迹，
  再补"此刻的 `CursorPos()`"。2px 门槛与原来完全一致，所以有钩子/没钩子时形状口径不变。
- 落后超过一整圈时只取最近一圈（`Cap-1`，避免读到"半新半旧"的那一格）。
- 录制路径（`HandleRecordButton`）同样受益——模板本身就是人画的，采样保真度必须一致。
- 配套加了一道**边画边判的时间闸**（`PreviewIntervalMs = 20`）：点变密之后
  只按"每 3 个点"触发，会变成每拍都跑一遍"整条轨迹重新 RDP + 18° 合并 + 几十条候选 DP"，
  界面线程被自己的预判吃满 —— 那正是要消灭的掉点。

**退化安全**：钩子没装上（`mouseOnly` 安装失败）时 `_active` 永不置位，环里没有数据，
`drain` 返回 0，行为与改动前**逐字节一致**。

**验证**：编译通过。现场验证方式：用 `INPUTPLUS_ATTACH_DIAG` 打点，对比改动前后
一笔快笔的 `_points.Count`（应从"十几个点"回到"几十上百个点"），同一笔手势的成功率。

---

### BUG-3（P1）手势 DP 表每次比较都 `new double[]`，界面线程 GC 抖动

**位置**：`src/InputPlus/Core/Gestures/WG/WgStroke.cs` `WgStrokeDistance.Compute()`

**根因**：朴素地每次 `new double[pn*qn]`。而原版是 unsafe + 池化数组
（反编译 `A/G.cs:300` 那张表由调用方传进来）。

**量级**：一次识别要比几十条候选；一条 40 点的手绘 × 40 点模板 = 1600 个 double（12.8 KB），
60 条候选 = 每轮 **768 KB**，每秒几十轮，全落在界面线程上。
它和 BUG-2 是同一个故障的两半：GC 一抖 → 定时器掉拍 → 丢点 → 认不出。

**改动**：改 `ArrayPool<double>.Shared` 租借 + `try/finally` 归还。
表里每一格照样整段写初值（`Infinite`），所以租来的脏数组不影响正确性；结果与改动前逐位相同。

---

## 二、各模块可优化项（按优先级）

### 2.1 鼠标手势（对照 WGestures 2）

| # | 优先级 | 问题 | 上游怎么做 | 预期收益 |
|---|---|---|---|---|
| G1 | P1 | 识别与预判跑在**界面线程**（`UpdatePreview` / `TryImmediate`） | WG2 的识别在引擎线程，钩子只入队（`A/D.cs:207`） | 界面卡顿时不再连带丢识别；与 BUG-2 互补 |
| G2 | P1 | `_points` 每 3 点**整份复制**一份快照给预判 | 引擎持有唯一一份轨迹 | 长笔（>1000 点）时每拍 8KB 复制 + 一条 GC 压力 |
| G3 | P2 | 覆盖层是 **WPF 全屏透明窗**，8ms 轮询里还每 200ms `SetWindowPos` 顶一次 Z 序 | WG2 用 `UpdateLayeredWindow` + **脏矩形**，只提交变化的区域（`B/a.cs:100-126`） | 4K 下省一整块全屏合成；拖动时 CPU 明显下降 |
| G4 | P2 | 缺 `GetMouseMovePointsEx` 补点 | `A/D.cs:169-186`，一次最多 64 点、32px 过滤 | 高回报率鼠标（1000Hz）同帧多点被驱动合并时，形状仍完整 |
| G5 | P2 | 手势服务装了**第二颗** `WH_MOUSE_LL`（引擎已有一颗） | — | 本机模式下每个鼠标事件要穿两次托管回调；hook-host 模式下才必须独立 |
| G6 | P2 | 缺 WG2 的"起手 20px 硬门限 + 250ms 超时判拖拽"双闸 | `A/H.cs:97`、`B/d.cs:237-250` | 现在靠 `MinMove` + `StartTimeoutMs` 近似；`MinMove` 偏小时容易把"手抖"当手势 |

### 2.2 平滑滚动（对照 SmoothScroll）

| # | 优先级 | 问题 | 上游怎么做 | 预期收益 |
|---|---|---|---|---|
| S1 | P1 | `ResolveTarget()` 在**钩子回调里**做 `WindowFromPoint` + `GetAncestor` + `GetWindowThreadProcessId` + `QueryFullProcessImageName`（换窗口后第一格） | 上游同样在回调里做（`FUN_14005bc60`），这是它已知的 >1ms 风险点 | 移到窗口切换事件里异步预解析，回调里只读缓存；避免偶发接近 300ms 摘钩线 |
| S2 | P2 | 每段动画新建一个 `System.Threading.Timer`，跑完 `Dispose` | 上游复用一条常驻线程 + `SuspendThread` | 每次滚轮都排一次线程池工作项；复用一个常驻 Timer 可省掉 |
| S3 | P2 | 帧节拍固定 16ms（`FrameIntervalMs`） | 上游 vsync 对齐（`D3DKMTWaitForVerticalBlankEvent` + 2ms） | 144/240Hz 屏上 16ms 会有可感的"台阶"；`DwmFlush` 可拿到近似节拍，**不要**照抄上游提 REALTIME 优先级 |
| S4 | P3 | 注释与实现不一致：`FrameIntervalMs` 上方的说明写"以前是 8ms"，`_nextFrameTick` 那段写"+ 8ms"，实际都是 16 | — | 只影响可读性 |

> 已经比上游好的地方（保持）：多段并行求和、`ceil` + 末帧补齐（上游正方向每格多滚 1px）、
> 按 `LastPresentTime` 语义的"回声判死"、规则快照（回调里不再 `ToArray()`）、
> HWHEEL 与 Shift 横滚、程序例外支持同族进程（WPS 套件）。

### 2.3 按住拖拽（对照 AltSnap）

这一块移植得最完整：DWM 不可见边框（`Platform/Native.cs:1307`）、绝对定位
`pt - offset`、`WM_ENTERSIZEMOVE`/`WM_EXITSIZEMOVE` 成对、跨进程一律
`SendMessageTimeout`、`SWP_ASYNCWINDOWPOS`、钩子看门狗（`Input/HookWatchdog.cs`）都有。

| # | 优先级 | 问题 | 上游怎么做 | 预期收益 |
|---|---|---|---|---|
| H1 | P3（需真机验证） | `WriteWindow` 在**钩子线程**同步写窗口，`AsyncWindowPos` 分支还会再等一次 `WM_SYNCPAINT` 120ms（`Core/AltDragSink.cs:1457-1511`） | 上游把 `SetWindowPos` + `SYNCPAINT` 全丢给 worker 线程（`hooks.c:699-740`）；但本项目 2026 年试过那条路，因为"窗口落后一两帧 / 松手还在动"被回滚，代码里留着复盘（`:1450-1470`） | **不是疏忽、是已知取舍**。要动必须先解决"跟手"，再带慢窗口跑一轮 `--drag-e2e`；在解决之前不要碰 |
| H2 | P2 | 移动请求是否做了**环形缓冲 + 满了就丢** | `hooks.c:1365-1405`，8 槽静态环，满了丢弃不阻塞 | AltSnap 的核心稳定性设计：宁可少动一帧，也不让回调卡住 |
| H3 | P3 | 拖拽中"目标窗口变半透明"是否精确还原原 `WS_EX_LAYERED` 状态 | `hooks.c:632-666` 保存原 alpha 再还原 | 退出拖拽后个别程序会残留透明度 |
| H4 | P3 | `IsWindowSnapped`（系统贴边但 `showCmd` 仍是 NORMAL）是否自实现 | `unfuck.h:1620-1635` | 少了它，贴边窗口"一拖就跳" |

### 2.4 本地搜索（对照 tantivy）

| # | 优先级 | 问题 | 依据 | 预期收益 |
|---|---|---|---|---|
| T1 | **P0** | ngram 字段用 `IndexRecordOption::WithFreqsAndPositions`（`lib.rs:346`） | tantivy 的 `NgramTokenizer` 把每个 token 的 `position` **恒置 0**（`ngram_tokenizer.rs:168`），所以位置索引**永远用不上**；`PhraseQuery` 在 ngram 上必然 0 命中（代码自己也在 `lib.rs:540` 注明了）。`TextFieldIndexing::default()` 的 `fieldnorms` 也是开的，对 ngram 同样无意义 | 索引从 480 MB 量级**降 30%~50%**（`.pos` 通常占 `.idx` 的 1~3 倍），建索引更快、段更少。代价：schema 升到 3 → 全量重建一次，必须挑时机 |
| T2 | P1 | 查询用 `IndexRecordOption::WithFreqs` + `order_by_score`（`lib.rs:567/575`、`:1627`） | BM25 在"2-gram AND"上没有语义（tf 高只说明这个字出现得多），真正的排序在 C# 的 `QbarNameScore` | 改 `Basic` + 关闭打分后，窗口选取不再被 tf 带偏，且省掉一次打分；`EnableScoring::disabled` 可让 Block-WAND 退化为纯 docset 交集，更快 |
| T3 | P2 | `del_docs_ratio_before_merge` 保持 1.0（不按删除比例合并，`lib.rs:1051-1064`） | 上游默认值是 1.0，注释自己写"not a very sensible default"；被删文档只有 merge 才真正消失 | 现在靠"分批合最小 8 段"兜底，已被真机验证过（22.6 GB 那次）；维持现状是对的，**但要在设置页给出"索引可压缩"提示**，否则用户看到索引只涨不缩 |
| T4 | P2 | `doc_store_cache_num_blocks` 未调（默认 100 块/段） | 结果页一次取 12~50 条，命中不同块时会反复解压 16KB | 调到 256 可减少取回时的解压次数 |

> 已经比"教科书做法"更细的地方（保持）：`ReloadPolicy::Manual` + commit 后显式
> `reload()`（上游默认 `OnCommitWithDelay` 是 500ms 轮询，`file_watcher.rs:12`）；
> 打开时挂 `NoMergePolicy` 再延迟 180s 装回（真机 2.1GB/三分钟的复盘）；
> 2 个写入线程 × 32MB、2 个合并线程（合并线程不是越少越好，`lib.rs:1014-1043` 有实测）。

### 2.5 键盘钩子（对照 AutoHotkey）

| # | 优先级 | 问题 | 依据 | 预期收益 |
|---|---|---|---|---|
| K1 | P1 | 原生事件泵空闲时 `Thread.Sleep(2)`（`KeyboardHook.cs:648-652`） | 500 次唤醒/秒、常驻整夜 | 笔记本待机功耗与"空闲时 CPU 0.x%"的可见差异。建议 iphook 增加 `iphook_wait(timeout_ms)`（`CreateEventW` + `WaitForSingleObject`，`push_event` 里 `SetEvent`），C# 侧改为阻塞等待 |
| K2 | P1 | 缺 AHK 的 `sDisguiseNextMenu`：吞掉 `#键` 之后，Win 抬起时补一次 `Ctrl` 让系统认为"Win 被修饰过" | `hook.cpp:2024-2056`——注释点明"必须在 `CallNextHookEx` 之前注入才有效" | 现在 `Win+X` 类绑定吞掉之后开始菜单仍会弹；这是 AHK 里最容易被忽略、用户最容易注意到的一条 |
| K3 | P2 | 锁屏 / 会话切换后没有强制清修饰键状态 | AHK 在 Win+L 与 Ctrl+Alt+Del 两处 `ResetHook(true)`（`hook.cpp:1926-1982`） | 回来之后"Ctrl 粘住"的偶发问题；可挂 `WM_WTSSESSION_CHANGE` 补上（AHK 自己也没做，这是可以超过它的地方） |
| K4 | P2 | 吞键表按"当前修饰键状态"查，按下吞、抬起不一定吞 | AHK 用 `down_was_suppressed` 位掩码配对（`hook.cpp:562-572`） | Input-Plus 已用 `SWALLOWED_DOWN` 位图做了同一件事（`iphook/src/lib.rs:173-216`），**已对齐**；剩下的是"注入事件按 SendLevel 分级"这一层，目前只有 0/自检两档 |

> 已经比 AHK 强的地方（保持）：原生层 O(1) 查表决定吞/放（AHK 也在钩子线程，
> 但它的复杂判定会 `PostMessage` 回主线程）；有钩子看门狗（AHK 完全没有，
> 被系统摘钩只能静默失效）；`ModifierTracker` 用物理键集合而不是计数
> （AHK 的 `pPrefixKey` 单指针也是为了这个）。

### 2.6 Qbar 液态磨砂（对照 liquidDX11）

| # | 优先级 | 问题 | 依据 | 预期收益 |
|---|---|---|---|---|
| L1 | P1 | **屏幕旋转未处理**：不读 `DXGI_OUTDUPL_DESC.Rotation` | 上游也没读，但它是 demo；竖屏/旋转屏上 UV 会错位 | 竖屏用户面板背景错位/发黑 |
| L2 | P1 | HDR/宽色域只 `note` 不降级（`lib.rs:874-878`） | 源是 `R16G16B16A16_FLOAT` 时 `CopyResource` 目标固定 `B8G8R8A8`，格式不符会静默失败 | 现在只清成中性灰 → "一块没内容的玻璃"。建议显式走一条 `R16F → B8G8R8A8` 的转换 pass，或明确提示用户关 HDR |
| L3 | P2 | 静止时不停帧：`ipglass_render` 仍被宿主按固定节拍调用，每拍 `AcquireNextFrame(0)` | 上游有 `blurFps` 独立节流（10Hz）+ 遮挡即 `Sleep(10)` | BUG-1 修完之后 capture 已经很便宜；再把"连续 N 拍无新帧"降频到 2~4Hz，可让空闲 GPU 占用接近 0 |
| L4 | P2 | 跨适配器：只用 `GetAdapter()` 拿到的那个 adapter 枚举 output，失败即放弃（`lib.rs:787-830`） | 上游同样只认 `GetAdapter()` | 混合显卡笔记本 + 外接屏时可能永远拿不到帧；建议失败后退回"整个桌面"（`IDXGIOutput1` 任取一个 + 用 `output_rect` 换算 UV） |
| L5 | P3 | 超大面板的 SDF 求值次数偏多 | 上游每个像素 6 次 `sdScene`（含 `pow` 的 squircle） | 先算 `d` 再解析求梯度，或 2 次前向差分，可省 2/3 的 SDF 计算 |

---

## 三、明确**不建议**做的（会踩坑）

1. **不要**照抄 SmoothScroll 的 `SetPriorityClass(REALTIME)` / `THREAD_PRIORITY_TIME_CRITICAL`。
   它换来的是"顺滑"，代价是整机调度被一个滚动工具压住；本项目的钩子已经在关键路径上，
   优先级再往上抬会把卡顿转嫁给输入法。
2. **不要**照抄 SmoothScroll 全局改 `SPI_SETWHEELSCROLLLINES`（explorer 那一段）。
   崩溃/强杀会残留系统设置，而收益只是"资源管理器里能按像素滚"。
3. **不要**打开 `set_del_docs_ratio_before_merge(0.3)` —— 项目里 2026-11-25 的实测
   （工作集 22.6 GB、CPU 417%、40 秒不落）已经证明这条路要先解决合并内存，
   不是改一个数字。
4. **不要**把合并线程降到 1（同上，段数会震荡）。
5. **不要**给手势钩子回调加锁。现在的 `Monitor.TryEnter(_gate, 20)` 是正确方向，
   新加的采样环也必须是"无锁 + 单生产者"，否则退回"鼠标卡死"那一类问题。

---

## 四、验证方式（本次实际执行）

```
dotnet build src\InputPlus\InputPlus.csproj -c Debug    # 0 error
cd src\ipglass && cargo build --release                 # Finished
```

`--selftest` 未在本机执行：审查期间已有两个 `InputPlus.exe` 在跑（主进程 + 钩子宿主），
第三个实例装 `WH_KEYBOARD_LL` 会与它们抢键，风险大于收益。建议在干净会话里跑一次：

```
dist\InputPlus.exe --selftest
```

回归关注点（按本次改动）：
- 手势：快画 / 慢画 / 画到一半停 3 秒 / 组合手势 / 录制新手势；
- 液态磨砂：`--glass-diag` 看静止与移动时的 `heavy` 更新时间；
- 有钩子与"钩子装不上"两种模式都要过一遍（后者走的是原来的轮询路径）。
