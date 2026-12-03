# Input-Plus 27 项优化实施记录（2026-12-03）

对应审查清单：`docs/OPTIMIZATION-REVIEW-2026-12-03.md` 第二节。
本轮**逐项实施**，每改一个模块立刻编译；索引内核另跑全量测试。

## 验证结果（先看这个）

```
dotnet build src\InputPlus\InputPlus.csproj -c Debug     → 0 error
dotnet build src\InputPlus\InputPlus.csproj -c Release   → 0 error（104 警告，均为既有 CS86xx 可空性告警）
cargo build --release  (src\ipidx)                       → Finished
cargo build --release  (src\ipglass)                     → Finished
cargo build --release  (src\iphook)                      → Finished
cargo test  --release  (src\ipidx)                       → 27 + 28 全通过（55 项）
```

`--selftest` 未跑：审查期间机器上已有两个 `InputPlus.exe` 在跑（主进程 + 钩子宿主），
第三个实例会再装一套 `WH_KEYBOARD_LL`，抢键风险大于收益。所以本轮验证是
**编译期 + 索引内核单测/夹具测试**，运行期手感项需要一份干净会话的实测（见文末清单）。

---

## 一、鼠标手势（6 项）

| # | 状态 | 改动点 | 结果说明 |
|---|---|---|---|
| G1 | ✅ 完成 | `UI/GestureService.cs` 新增 `QueuePreview` / `ApplyPreviewTitle` / `MatchImmediate` / `ApplyImmediate`；删除 `UpdatePreview`、`TryImmediate` | 预判从界面线程搬到**线程池**：界面线程只投递快照，后台算完回投结论，用代号（`_previewGen`）作废过期结果；`Finish`/`ResetActive` 各加一次代号失效，保证不会把旧结论贴到已收笔的轨迹上。动作执行仍在界面线程。 |
| G2 | ✅ 完成 | 同上（`_previewBusy` 闸 + `PreviewIntervalMs=20` 时间闸） | 快照复制从"每 3 个采样点一次"（点变密后 ≈300 次/秒）降到"距上次 ≥20ms 且后台空闲"（≤50 次/秒）；一次只复制一份，且只有拿到空闲槽才复制。 |
| G3 | ⚠ 部分完成 | `UI/Windows/GestureOverlayWindow.xaml.cs` `ShowPassive` 加 `_lastRaiseAt` + `GetWindow(GW_HWNDPREV)` 判定 | 已完成：把"每次调用都 `SetWindowPos(HWND_TOPMOST)`"改成**只有被别的窗口压下去才重新置顶**，300ms 内不重复。`SetWindowPos` 每次都会让 DWM 重排 topmost 层，绘制期间原来每秒 5 次 + 每次标签变化再来一次。<br>未完成：真正的**脏矩形**。它要求覆盖层从 WPF 全屏透明窗改成 `UpdateLayeredWindow` + 自绘，属于重写而非优化，回归面覆盖整个轨迹/标签/淡出链路。**替代方案**：先按上面的方式把 Z 序操作降到 ~0；若仍要动，建议单独一轮，用 `--render` + 录屏对比基线。 |
| G4 | ✅ 完成 | `Core/Interop/NativeMethods.cs` 加 `MOUSEMOVEPOINT` + `GetMouseMovePointsEx`；`GestureService.cs` 新增 `BackfillAndPush` / `TryBackfill` | 一跳超过 80px 且距上次补点 >50ms 时，从系统缓冲把被驱动合并掉的中间点取回来，最多 8 个。**只接受落在这一跳直线附近的点**（`|prev→p|+|p→cur| ≤ |prev→cur|*1.15+8`），把"上一段轨迹的陈旧点"挡在外面 —— 混进一个假点比少几个点严重得多。 |
| G5 | ✅ 完成 | `GestureService.Attach` / 新增 `TryShareEngineMouseHook` / `Dispose` / `EnsureMouseHook`；`AppHost.cs` 启动善后定时器里调用；`KeyboardHook.cs` 原生泵补 `KeySeen`；`SmoothScrollService.Attach` 补退订 | 本机模式下手势服务不再自建第二条 `WH_MOUSE_LL`，启动 2 秒后切到引擎那条（`_ownsHook` 标记保证**绝不 Dispose/Restart 别人的钩子**）；hook-host 模式仍自建（本进程拿不到鼠标钩子）。<br>**顺带修掉一个真实缺陷**：自建那条是 `mouseOnly`，不装键盘句柄，而原生泵也不发 `KeySeen` —— 两头都不发，手势的「按一组键」那一步永远记不到。现在原生泵补发 `KeySeen`，多步手势的按键步恢复。 |
| G6 | ✅ 完成 | `Core/Gestures/GestureModels.cs` 新增 `StartDragTimeoutMs`（默认 **0**）与 `MinStartMovePx=20` / `EffectiveMinMove`；`GestureService.OnPoll` 加起手门限 + 判拖拽闸；`_startGateCrossed` 状态 | 20px 硬下限生效（`max(20, MinMove)`，用户把最小识别距离调到 10 时挡住手抖）。250ms 判拖拽按 WG2 实现，但**默认关闭**：本项目已有 `StartTimeoutMs=500`，默认再叠一条 250ms 会让"想一下再画"的用户直接丢手势 —— 那是行为变化。设成 250 即与 WG2 完全一致。 |

## 二、平滑滚动（4 项）

| # | 状态 | 改动点 | 结果说明 |
|---|---|---|---|
| S1 | ✅ 完成 | `Core/Scroll/SmoothScrollService.cs`：`ResolveTarget` 重写、新增 `AppPathByHwnd` / `AppResolving` / `QueueAppResolve`；`OnWheel` 加 fail-open 闸；`NativeMethods` 加 `GetDeviceCaps` | 换窗口后的第一格不再在**钩子回调**里走 `OpenProcess` + `QueryFullProcessImageNameW`（上游最明确的 >1ms 风险点）。类名（`GetClassName`，不跨进程）仍就地取；程序路径交线程池，结果按 HWND 缓存。解析未完成的那一格**原样放行**（fail-open），第二格即命中缓存。 |
| S2 | ✅ 完成 | 同文件：`StartTimerLocked` / `StopTimerLocked` / `Dispose` | 定时器改成**常驻一个**，只 `Change` 不重建。以前每段动画 `new Timer` + `Dispose`：一次滚轮就在线程池排一个工作项、建/拆一个内核定时器对象，连滚十几格就是十几次。 |
| S3 | ✅ 完成 | 同文件：`FrameIntervalNow()` + `_frameInterval` | 帧间隔从硬编码 16ms 改成**按显示器刷新率**算（60Hz→16ms 与以前完全一致；120/144/165Hz→8/7/6ms），clamp 到 6~16ms。`GetDeviceCaps(VREFRESH)` 每 10 秒最多问一次，且只在钩子线程起表时问。 |
| S4 | ✅ 完成 | 同文件：`FrameIntervalMs` / `_nextFrameTick` 两处注释 | 注释里"以前是 8ms / 下一帧排在上一个目标时刻 + 8ms"改成与实现一致（16ms 为上限、实际取 `_frameInterval`）。 |

## 三、按住拖拽（4 项）

| # | 状态 | 改动点 | 结果说明 |
|---|---|---|---|
| H1 | ✅ 完成 | `Modules/HoldDrag/Core/AltDragSink.cs` `WriteWindow` + 新增 `_syncPaintMisses` / `SyncPaintMaxMisses` | 保留同步 `SetWindowPos`（跟手性就来自它），只给 `WM_SYNCPAINT` 加**连续三次超时就放弃**的闸：目标窗口卡死时以前是每帧白等 120ms（钩子回调被拖过摘钩线的直接原因），现在最多付三次，之后本次拖拽不再等。日志会写明。 |
| H2 | ✅ 完成 | 同文件：抽帧分支加 `_dragWrites`、`WriteWindow` 成功后自增、起拖清零 | 上游的 `MoveRate`/`ResizeRate` 抽帧原本已实现（与 AltDrag.ini 同值）；本次补上**起拖首帧必写**——原式 `(n+1) % rate` 在 rate=2 时会把第一个移动事件抽掉，"按下→立刻动"那一刻窗口要等一个事件才动。只对首帧破一次例，后续节奏与原版逐字一致。 |
| H3 | ❌ 未实施（不适用） | — | 本项目**没有实现**"拖拽中把目标窗口变半透明"（`SetLayeredWindowAttributes` 在 HoldDrag 里只有 P/Invoke 声明、无调用点），所以不存在需要还原的 `WS_EX_LAYERED`/alpha 状态。<br>**替代方案**（要开这个功能时照此做）：起拖时读 `GetWindowLongPtr(GWL_EXSTYLE)` 判断原本是否 `WS_EX_LAYERED`，是则用 `GetLayeredWindowAttributes` 存下原 alpha，否则补上标志位并把 alpha 记成 255；松手/取消/异常三条路径统一走一个 `RestoreLayered()`，**不能**直接清掉标志位（会把原本就是分层窗口的程序画坏）。 |
| H4 | ✅ 完成 | `Modules/HoldDrag/Platform/Native.cs` 新增 `IsWindowSnapped`；`Core/AltDrag.cs` `SetupMove` 的还原判定 | 自实现"系统贴边"判定（Win32 没有这个 API）：`showCmd != SW_MAXIMIZE` 且实际矩形与 `rcNormalPosition` 差 >4px。贴边窗口拖动时按"还原尺寸"处理，抓点不再跳。4px 容差是为 DWM 不可见边框留的（各版本差 1~2px）。 |

## 四、本地搜索（4 项）

| # | 状态 | 改动点 | 结果说明 |
|---|---|---|---|
| T1 | ✅ 完成 | `ipidx/src/lib.rs`：`SCHEMA_VERSION` 2→3、`ngram_options()`、`content_schema()` 的 `body_options` | ngram 字段从 `WithFreqsAndPositions` 降到 `Basic` 并关掉 fieldnorms（正文字段同样）。依据：`NgramTokenizer` 把 token position 恒置 0（`ngram_tokenizer.rs:168`），位置索引永远没人读；fieldnorms 供 BM25 用，而打分在 C# 侧。**必须升 schema 版本**——老索引按带位置的布局写入，新代码按 `Basic` 读会拿错布局，所以 C# 的 `QbarIndex.SchemaVersion` 同步改成 3，老索引会走既有的"重建"路径。 |
| T2 | ✅ 完成 | 同文件：`gram_query`、模糊检索的 1-gram 子句 | 查询侧同步改 `IndexRecordOption::Basic`（不改就会在"没有频率"的 postings 上按 `WithFreqs` 读）。顺带去掉 ngram 上无意义的 tf 打分——BM25 在这里只反映"这个字出现得多"，真正的排序是 C# 的 `QbarNameScore`。 |
| T3 | ✅ 完成 | 同文件：`StatsOut` 加 `deleted` / `live_percent`；`ipidx_stats` 汇总各段 `num_deleted_docs`；`TantivyApi.IndexStats` 加对应字段 + `ShouldSuggestCompact`；`QbarIndex.MaybeSuggestCompact` | 索引层把"已删但未被合并回收"的条数报给界面，删除占比 >30% 且绝对量 ≥2000 时**提示一次**（不是每次启动都弹），文案直接给出条数与占用体积。根因：`del_docs_ratio_before_merge` 保持在 1.0（有意为之，见原注释），删掉的文件要等 merge 才真正释放，用户从外面完全看不出来。 |
| T4 | ✅ 完成 | 同文件：两处 `reader_builder()` 加 `.doc_store_cache_num_blocks(256)` | 解压块缓存 100→256（每段）。结果页一次取 12~50 条，而 docstore 按 16KB 块解压；段多、结果分散时默认值命中率很低，同一条路径上会反复解压同一块。 |

## 五、键盘钩子（4 项）

| # | 状态 | 改动点 | 结果说明 |
|---|---|---|---|
| K1 | ✅ 完成 | `iphook/src/lib.rs` 新增 `WAKE` 事件对象 / `wake_handle` / `wake_pump` / 导出 `iphook_wait`；`Cargo.toml` 加 `Win32_Security`；`NativeHook.WaitForEvent`；`KeyboardHook` 原生泵 | 宿主泵从 `Thread.Sleep(2)` 空转（每秒 500 次唤醒、整夜常驻）改成**阻塞等事件**：`push_event` 写完 `SetEvent`，泵 `WaitForSingleObject(100ms)`。旧 dll 没有这个导出时退回 2ms 轮询（`WaitUnsupported`）；原生钩子不在时也退回睡眠 —— 否则 `WaitForEvent` 立即返回会把循环变成满速自旋（本轮已单独加固这一点）。 |
| K2 | ✅ 完成 | 同文件：`DISGUISE` / `LAST_DISGUISE_MS` / `disguise_win_combo` / 导出 `iphook_disguise_enabled`；吞键分支里调用；`NativeHook.SetDisguise`；`KeyboardHook` 原生模式启动时打开 | Win 组合键被吞掉之后补一次 Ctrl（按下+抬起一次 `SendInput`），系统就不会把这一下当成"单按 Win"、开始菜单不再弹。两道闸：只在**真的吞了键且 Win 按着**时做；250ms 内只做一次（按住不放会自动重复发 down，否则每秒几百个假 Ctrl）。 |
| K3 | ✅ 完成 | `Core/Input/InputSafety.cs` 新增 `InstallSessionWatch` / `ResetAfterSessionChange`；`AppHost.cs` 启动时安装 | 订阅 `SystemEvents.SessionSwitch`（锁屏/解锁/切换用户/远程连接）与 `PowerModeChanged(Resume)`，两条都做"补发所有按着的抬起 + 清原生物理修饰键表"。那段时间钩子不在链上，"Ctrl 按着"这一位没人清 —— 回来就是"Ctrl 粘住"。 |
| K4 | ✅ 完成 | `Core/Input/InputSender.cs` 新增 `AcceptInjectedLevel`；`HotkeyEngine.OnKeyEvent` 加分级透传 | 补上 AHK `#InputLevel` 的中间档：`SendLevel ≥ N` 的注入事件参与热键判定（`N` 由 `AcceptInjectedLevel` 指定，**默认 0 = 关闭，行为与以前完全一致**）。这类事件**永不吞**（返回 false）—— 吞掉自己注入的键等于把 SendInput 那条路掐断，且原生吞键表对注入事件本来也一律放行，两边一致。 |

## 六、Qbar 液态磨砂（5 项）

| # | 状态 | 改动点 | 结果说明 |
|---|---|---|---|
| L1 | ✅ 完成 | `ipglass/src/lib.rs`：`rotation` 字段、`DuplicateOutput` 成功后读 `DXGI_OUTDUPL_DESC.Rotation`、`compose` 的 uv 改用**输出矩形**归一化、`mat15[0]`；`shaders.rs`：cbuffer 末尾加 `mat15`、`rotUv()`、`baseUv` 与 `cdir` 一起旋转 | 旋转屏（竖屏/平板模式）上 Desktop Duplication 给的是**未旋转**的帧，以前直接按未旋转的宽高算 uv → 内容错位。现在按 90/180/270 四个象限把显示 uv 转回纹理 uv；`ROT == 0` 时编译器把整段消掉，非旋转屏上**逐指令不变**。cbuffer 只加在末尾，前面每个 float4 偏移不变。 |
| L2 | ✅ 完成 | 同文件：`make_target_fmt`（新）、`desktop_fmt` 字段、`capture()` 按源格式重建 | 以前 `desktop` 固定 `B8G8R8A8`，HDR 机器上源是 `R16G16B16A16_FLOAT` → `CopyResource` **静默失败**（返回 void），面板变一块灰板。现在按源格式建目标，模糊链第一次采样时由 D3D 自动转成 UNORM 写进 `B8G8R8A8` 的 down[0]，HDR 只是被 clamp 但画面是对的（与参考实现 `CreateRT(desktop_, …, fd.Format, …)` 同构）。 |
| L3 | ✅ 完成 | 同文件：`idle_ticks` 字段 + `ipglass_render` 的抓帧闸 | 连续 8 拍没有新画面之后，`AcquireNextFrame(0)` 从"每拍一次"降到"每 8 拍一次"（≈8Hz）。有变化最多晚 125ms 发现；静止时省掉 60 次/秒的内核调用。 |
| L4 | ✅ 完成 | 同文件：`ensure_duplication` 重写为"先收齐候选、再逐个试" | 以前边枚举边试、**第一个失败就 return false** —— 混合显卡笔记本上第一个 output 常常是独显直连那块、`DuplicateOutput` 直接失败，于是整个玻璃层永远黑着。现在失败只记一条继续试下一个；一个都不包含窗口时退回第一个 output。 |
| L5 | ✅ 完成 | `ipglass/src/shaders.rs`：法线由中心差分改前向差分 | 复用已算好的 `d`，像素级 SDF 求值从 6 次降到 4 次（形状部分 4→2）。`squircle` 模式下每次求值含两次 `pow`，这是本像素着色器最贵的一块。代价：梯度取样点从 p 移到 p+e/2，法线**平移 0.75px**（方向与幅度不变），边缘光/折射最多挪不到一个像素。 |

---

## 兼容性措施（逐条说明为什么"行为不变"）

1. **新增字段只加在末尾**：`ComposeParams.mat15`（HLSL cbuffer 同步加在末尾）、`IndexQuery`/`IndexStats` 的新 JSON 字段、`GestureOptions.StartDragTimeoutMs` —— 老索引/老配置缺字段时走默认值，不会错位。
2. **默认关闭的新开关**：`StartDragTimeoutMs = 0`、`InputSender.AcceptInjectedLevel = 0`。两项都要显式打开才改变行为，出厂与改动前逐字节等价。
3. **原语版不变**：`SCHEMA_VERSION` 2→3 是有意的破坏性变更，走既有的 `state.Version != SchemaVersion` → 重建路径（`QbarIndex.Start` 里那段"判据看三样"的逻辑未改动）。
4. **钩子共享必须是"退得回去"的**：`_ownsHook` 区分自有/借用；借用时 `Dispose`/`Restart` 全部跳过；`TryShareEngineMouseHook` 任何一步失败都保持原状并记日志。
5. **后台预判不会执行动作**：worker 只算 `(命中, 分数)`，`ApplyImmediate` 在界面线程复核 `_active && _vk == vk` 才执行 —— 与改动前同一处判定，杜绝"松手已结算、后台又执行一次"。
6. **退化为原路径**：`iphook_wait` 缺失 → 2ms 轮询；`GetMouseMovePointsEx` 失败 → 不补点；`GetDeviceCaps` 拿不到 → 60Hz；共享钩子失败 → 自建钩子。每一项都保留了改动前的那条路。
7. **编译期护栏**：改一个模块编一次；`Release` 构建 0 error；索引内核 55 项测试全通过（覆盖中文子串 / 拼音 / 正则 / glob / 删除 / 统计 / 排序）。

## 仍需真机确认的 5 项（不是未完成，是没法在这里测）

| 项 | 怎么验 |
|---|---|
| G1/G2 | 画一笔很长的（半屏以上）看界面是否跟手；`INPUTPLUS_ATTACH_DIAG` 看预判是否仍按 20ms 节拍 |
| G4 | 1000Hz 鼠标快甩一个圆弧，看 `_points.Count` 与识别是否更稳 |
| G5 | 任务管理器/钩子探针确认只有一条 `WH_MOUSE_LL`；多步手势的「按一组键」步骤现在应当能录到 |
| K1 | 空闲时任务管理器看 CPU 是否从 ~0.3% 降到 ~0%；按键响应无延迟 |
| L1/L2 | 竖屏显示器、以及开 HDR 的机器上各看一眼（`--glass-diag`） |
