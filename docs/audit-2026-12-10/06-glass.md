# 06 · Qbar「液态磨砂」 vs liquidDX11 — 行为/实现对账（2026-12-10）

**审计对象**：`src/ipglass/src/lib.rs`(1,930)、`shaders.rs`(527)、`src/InputPlus/Core/Glass/*`(830)、
`QbarWindow.xaml.cs`(5,774) 中玻璃相关段落、`SelfTest.Qbar.cs` 玻璃判据。
**上游**：`_归档/liquidDX11-main/examples/example_win32_directx11`（`src/glass/backdrop.cpp` 294 行、`shaders.h` 363 行、`main.cpp` 872 行）。
基线 HEAD `90103b9` / v1.7.128。**只读审计，未改 `src/`。**

---

## 一、结论

### ① 与上游最关键的三条行为差异

| # | 差异 | 证据 | 判定 |
|---|---|---|---|
| 1 | **出图路径不同**：上游是 swapchain + ImGui 单窗口直出；本项目是「独立原生置顶窗口 + D3D11 离屏合成 + staging 回读 + `UpdateLayeredWindow`」。每帧多一次 CPU 回读（`blit`+`last_blit` 两份，1080p 面板级 ~1.1MB×2），换来真正的 per-pixel alpha。 | `lib.rs:9-11`、`:1179-1294` | **有意为之**，注释里写清了取舍；正确 |
| 2 | **节流模型不同**：上游 `blurFps=10Hz` 固定节流 + 遮挡 `Sleep(10)`（`main.cpp:294-296`、`:282-284`、`ui_state.inc:44`）；本项目按「是否有新帧」事件驱动 —— 桌面在动时**每拍都跑完整 6+5 级链**（宿主 30fps），静止时抓到 3.75Hz 探帧。1080p 下每帧约 8.0Mpx 写入 / 42M 次采样，活跃期 GPU 约为上游 **3×**。 | `lib.rs:1751-1761`、`QbarWindow.xaml.cs:2389` | **差异 + 性能量级差**（见 N4） |
| 3 | **深色主题玻璃几乎不透**：为把白字压到 4.5:1，`LiquidDarkMinTint=0.76`，即深色档 `tint.a ≥ 0.76`；上游运行期 `tint_opacity=0.306`。浅色档 0.30~0.31 与上游一致。 | `QbarWindow.xaml.cs:1614`、`:1690-1694`；`LiquidRuntime.cs:20`；上游 `glass_config.inc` | **有意的可读性取舍**，但深色档「玻璃感」明显弱于上游（见 N9） |

结论：**实现本身与上游同构且忠实**（Kawase 权重、`erUse` 边缘霜、DirLight、tbl_fill、glow 谐波逐项对上，见 §四）；差异集中在出图/节流/深色染色三处，均有注释支撑。**没有发现照抄上游坏实践**。

### ② 现存最严重的 bug

**G1（P1）玻璃不可用或崩掉之后，面板退化成「22% 染色的透明覆盖层」，而不是注释承诺的"默认材质"。**
`EnsureGlass()` 在检查 `LiquidGlass.Available` **之前**就先调了 `ApplyPanelTint()`（`QbarWindow.xaml.cs:2164`），
而 `_glassFirstFrame=false` 分支给的是 `PendingGlassTint`（alpha **0x38**，`QbarWindow.xaml.cs:1995-2000`、`:2062-2063`）。
`Available` 为假时直接 `return`（`:2180-2184`），`_glassFirstFrame` 永远不会置真 →
面板从此一直是一层 22% 的面板色 + **没有模糊**。背景纯白时合成亮度约 0.78，白字对比度 ~1.2:1。
同一路径也覆盖「锁屏/远程桌面连续 30 帧抓不到桌面 → `StopGlass()`」（`:2379-2385`、`:2666-2667`），
即用户从锁屏回来会看到面板变成"半透明幽灵"，直到关掉重开。
**真正的最坏后果不是观感，而是"看起来像功能坏了"且无任何提示。**

### ③ 最值得先做的三件事

1. **G1**：不可用/已撤层时走"非液态"底板（可直接复用 `ThinAcrylic.MaterialBrush` 的 FallbackColor，`ThinAcrylic.cs:18-22`）。
2. **G5**：面板跨屏拖动后玻璃背景仍是原屏 —— `set_rect` 里检查窗口中心是否离开 `output_rect`，离开就作废 duplication 下一拍重建。
3. **G2 + G3**（都是一两行）：`set_visible` 复位 `idle_ticks`（首帧少等最多 231ms）；`last_blit` 挪到 ULW 成功之后（一次 ULW 失败不再被永久当成"已贴"）。

---

## 二、历史项复核（全部到当前 HEAD 核实行号）

| 项 | 历史结论 | 当前状态 | 证据 |
|---|---|---|---|
| BUG-1 `LastPresentTime` | P0，已修 | ✅ **已修**。`!first && info.LastPresentTime == 0` → 只 `ReleaseFrame` 返回，模糊图原样保留 | `lib.rs:925-942` |
| L1 屏幕旋转 | P1，已修 | ✅ **已修，且优于上游**（上游 `backdrop.cpp` 全程不读 `Rotation`）。`rotation` 在 `DuplicateOutput` 成功后取（`lib.rs:878-885`），uv 改用**输出矩形**归一化（`:1103-1113`），`mat15[0]` 传旋转码（`:1114-1115`），`rotUv` 在显示空间→纹理空间（`shaders.rs:201-206`、`:374-382`）。手工验算 90°/180°/270° 的映射与 DXGI 旋转语义一致，`cdir` 的仿射旋转处理也正确 | 同左 |
| L2 HDR/宽色域 | P1，已修 | ✅ **已修**。按源格式建 `desktop`（`make_target_fmt`，`lib.rs:571-641`、`:966-984`），格式变化才重建；模糊链首采样由 D3D 转 UNORM。与上游 `CreateRT(desktop_,…,fd.Format,…)` 同构 | 同左 |
| L3 静止节流 | P2，已修 | ✅ 已修（`idle_ticks` + 1/8 探帧，`lib.rs:1745-1761`），但**引入了新问题**，见 N1/N4 | 同左 |
| L4 跨适配器 | P2，已修 | ⚠️ **只修了一半**：同一 adapter 内多 output 已逐个试（`:862-894`），但 output 仍只来自 `dxgi_dev.GetAdapter()`（`:820-826`）→ 混合显卡 + 外接屏仍然无效（N3） | 同左 |
| L5 SDF 求值 | P3，已修 | ✅ 已修：中心差分→前向差分，复用 `d`，每像素 `sdRoundRect` 4 次（`d`/`dS`/`dx`/`dy`，`shaders.rs:308-311`）。`squircle_power` 默认 2.0 且 `n<=2.001` 走 `length()` 分支，`pow` 只在 squircle>2 时执行（`:214`）——比上游更省 | 同左 |
| ULW 呈现（透明度调不动） | 已修 | ✅ 已修：per-pixel alpha 唯一正确路径，`ULW_ALPHA` + 预乘（`lib.rs:1220-1291`、`shaders.rs:454-457`） | 同左 |
| 面板错位 64px | 已修 | ✅ 已修：`place_glass_window` 是唯一算窗口坐标的地方（`lib.rs:1793-1815`） | 同左 |
| 双渲染线程 | 已修 | ✅ 已修：`IsAlive` 判据 + 退出位 + `Join(200)`（`QbarWindow.xaml.cs:2232-2249`、`:2681-2693`） | 同左 |
| 首帧空窗（底板先透明） | 2026-12-04 已修 | ✅ 逻辑已修（`PendingGlassTint` 顶住 + `OnGlassFirstFrame` 让位），但降级路径反被它拖累（G1） | `:1962-2049` |

---

## 三、新发现问题

| # | P | 问题 | 证据 | 影响 | 建议 |
|---|---|---|---|---|---|
| **N1** | P2 | **`idle_ticks` 在 `set_visible(false)` 时没有复位** | `lib.rs:1634-1647` 清了 `dupl`/`have_frame`/`last_blit`，唯独没清 `idle_ticks`（`lib.rs:523-524`）；下次唤起 `probe = idle<8 \|\| idle%8==0`（`:1752`）仍按旧的空闲计数节流 | 第二次及以后唤起，玻璃首帧**平均多等 ~116ms、最多 231ms**（7 拍×33ms）才发起第一次 `AcquireNextFrame`。这正好命中 `OnGlassFirstFrame` 的 60ms 日志阈值（`QbarWindow.xaml.cs:2044-2046`）——v1.7.97 修掉的「先透明、随后才被玻璃盖住」会以另一条路径复现 | `set_visible` 的 visible=true 分支加一句 `gl.idle_ticks = 0;` |
| **N2** | P2 | **`present()` 在 ULW 成功之前就更新了 `last_blit`** | `lib.rs:1214-1218`（比较+赋值）早于 `:1231`(`ensure_layered`) 与 `:1274-1291`(ULW) | 一次 `UpdateLayeredWindow` 失败后 `present` 返回 false；下一拍 `compose` 结果逐字节相同 → `last_blit == blit` → **`return true`（rc=0）** → 宿主把 `_glassFailures` 清零（`QbarWindow.xaml.cs:2363-2365`），而实际上窗口一直是"有 `WS_EX_LAYERED` 但没有有效表面"（DWM 会显示成品红/空）。恢复要等画面内容变化 | 把 `last_blit` 的赋值移到 ULW 成功之后；失败时 `last_blit.clear()` |
| **N3** | P2 | **跨 adapter 仍未解决（L4 残留）** | `lib.rs:820-826` 只 `GetAdapter()`；`:895-899` 失败只记 `note` | 混合显卡（iGPU 驱动主屏 + 独显直连外接屏）下 Qbar 开在外接屏：枚举不到包含窗口的 output → 退回第一个 output（`:862-872`）→ `uv_origin` 全部 `.max(0)` 夹到 0（`:1109-1112`）→ 玻璃显示的是**另一块屏左上角的像素**。用户看到"面板背景是别人的一块灰" | 短期：`last_error` 里明确写「窗口所在显示器不在本 adapter」（`--glass-diag` 能看到）；长期需要第二 device + shared texture，成本远大于收益，**建议只做诊断不做实现** |
| **N4** | P2 | **活跃期没有 blur 节流**：桌面在动（视频/滚屏）时每拍跑完整 6+5 级链 | `lib.rs:1753-1756`（`capture()` 真→立刻 `blur()`）；上游 `main.cpp:294-296` 强制 10Hz | 1080p 下约 42M 采样/帧 × 30Hz ≈ 1.26G sample/s，上游约 0.42G。面板只开几秒，属短时尖峰，但正是"边看视频边搜"的场景 | native 侧加「新帧也最多 15Hz」的闸（复用 `idle_ticks` 的语义即可）；或宿主 busy 时把 `Sleep(33)` 拉到 66ms |
| **N5** | P1 | **跨屏拖动后背景仍是原屏** | `ensure_duplication` 只在 `dupl.is_none()` 时建（`lib.rs:808-811`）；`set_rect`（`:1590-1617`）不检查 output 归属 | 面板可拖动且会持久化 `CustomPosition`（`QbarWindow.xaml.cs:2831/2958`）。**同一次显示内**把面板拖到另一块屏（或跨屏边界），duplication 仍是原屏 → `uv_origin` 变成 >1 或被夹到 0 → 玻璃显示的是原屏边缘的一端拉伸条。关掉重开才恢复 | `set_rect` 里：若新窗口中心不在 `output_rect` 内 → `gl.dupl=None; gl.have_frame=false;`（下一拍自动重建，代价几十 ms，可接受） |
| **N6** | P2 | **没有辅助功能响应**：高对比度 / "减少透明效果" / 远程桌面 | 全工程仅 `GestureMenuWindow.Cascade.cs:385` 用了 `SystemParameters.ClientAreaAnimation`；玻璃只看 `IsLiquid && AllowsTransparency`（`QbarWindow.xaml.cs:2134`） | 高对比度用户拿到一块半透明玻璃（本来只需纯色底）；上游有 `reduceTransp`/`hiContrast` 开关（`ui_state.inc:41`、`main.cpp:374`）做同一件事 | `LiquidMaterial` 里加 `&& !SystemParameters.HighContrast`；`EnableTransparency` 注册表项为 0 时同样退回非液态 |
| **N7** | P3 | **`ensure_layered` 的文档与代码相反** | `lib.rs:1296-1299` 写「DIB 用 **top-down**（biHeight 为负）」；实际是 `biHeight: self.h as i32`（bottom-up，`:1328`）并在 `present` 里逐行倒着写（`:1246-1252`） | 下一个人照注释改成负高度就会整块画面上下颠倒 | 改注释（代码是对的，`:1234-1240` 已解释为什么必须 bottom-up） |
| **N8** | P3 | **「60fps」注释与实际 30fps 不符** | `QbarWindow.xaml.cs:581`（"跑到 60fps"）、`:2253`（"约 60fps"）、`:578-580`；实拍 `Thread.Sleep(33)`（`:2389`） | 排查节流/延迟时会被这些注释误导（N1/N4 的量级估算也依赖它） | 改注释为 30fps |
| **N9** | P2 | **深色档 tint 下限 0.76 vs 上游 0.306** | 见 §一 差异 3 | 深色主题下玻璃基本不透，"折射/模糊/液态波动"全部被压掉；与浅色档（0.30）观感割裂 | 若要接近上游：把 0.76 降到"按对比度反解的最小值"（`MinDarkTintFor` 已经在算，`:1690`），并允许把前景三档再提亮一档；或给「玻璃通透度」单独滑杆 |
| **N10** | P3 | **`raster` / `blend_none` / `depth_off` 三个 state 创建后从未 `Set`** | 创建于 `lib.rs:772-801`；`draw_fullscreen`(`:996-1028`) 与 `draw_compose`(`:1137-1177`) 只设 RTV/VP/topology/shader/CB/SRV | 当前正确性依赖默认状态：默认 `CullMode=BACK` + 顶点绕序恰好是 CW（`shaders.rs:29-36` 的 `(0,0)(1,0)(0,1)` 映射到屏幕后为顺时针）。谁改了绕序就会整块消失，且报错无从查起 | 要么删掉这三个对象，要么在 `draw_fullscreen` 里显式 `RSSetState`/`OMSetBlendState`/`OMSetDepthStencilState`（后者更稳） |
| **N11** | P3 | **`t2`(原图) 绑定了却从未采样** | `lib.rs:1167-1173` 绑 3 张 SRV；`shaders.rs:123` 声明 `t2`，全文件 0 次 `t2.Sample` | 每帧多一次绑定；注释「圆角外露原图」与实际行为不符（`shapes<=0` 直接返回全透明，`:293-297`） | 删绑定或删注释 |
| **N12** | P3 | **低模糊档浪费 4 张 `up` 目标** | `up` 固定分配 5 张（`lib.rs:657-661`），`blur_levels()` 最少返回 2，即只用 `up[0]`（`:1064-1070` 的 `idx=4-j`） | 4K 下多占约 12MB 显存（2.98Mpx×4B） | 按 `blur_levels()` 上限分配，或按需分配 |
| **N13** | P3 | **收起时玻璃先消失、WPF 再淡出 90ms** | `QbarWindow.xaml.cs:3403` `HideGlass()` 在淡出动画（`:3422`）之前；native 立刻 `SW_HIDE`（`lib.rs:1646`） | 最后 ~90ms 面板是"没有玻璃的淡出幽灵"（底板已是 1/255 命中色） | 把 `HideGlass()` 挪到淡出 `Completed` 里（玻璃在 Qbar 下一层，不会盖住字） |
| **N14** | P3 | **`ipglass_destroy` 先 `DestroyWindow` 再释放 COM，且无 `ClearState`/`Flush`** | `lib.rs:1564-1572`（`Box::from_raw` 后 `DestroyWindow`，字段按声明序 drop：`dev` 早于 `dupl`，`:485-487`） | duplication 内部持有 device 引用，不会悬空；Debug 层会报 live-object（本工程不建 Debug device，故无实际症状） | 关机路径加 `ctx.ClearState()` + `Flush()`，或先 `dupl=None` 再销毁窗口 |

### 已核实为「差异但非缺陷」的项（不要误报）

- `mat7.x` 基础混合上限 0.90 而非 1.0 → 为给磨砂滑杆留余量（`lib.rs:1693-1701`，注释含 probe 数据）。
- 模糊层数随倍率 2→6 级（上游固定 6）→ 修"滑杆拖到底也一样"（`lib.rs:1047-1091`）。
- `ipglass_set_params` 4 参数兼容入口（`lib.rs:1656-1682`）→ 允许托管/原生分两步升级。
- 三档预设共用运行期 7 项、只差亮度/颗粒/内阴影/描边/投影（`LiquidPresets.cs:37-77`）→ 与 `SetGlobalMaterial` 覆盖后的上游行为一致。
- 没有 `discard`、改为输出 `alpha=0`（`shaders.rs:293-297`）→ ULW 必须要有 alpha，上游是 swapchain 直出。**这是正确的改写**。
- 缺 `tilt`（视差）→ Qbar 面板不做倾斜，无对应语义。

---

## 四、着色器逐项对账（`shaders.rs` vs 上游 `shaders.h`）

| 项 | 上游 | 本项目 | 结论 |
|---|---|---|---|
| Kawase down | 中心×4 + 四角，/8 | 同（`shaders.rs:42-55`） | 一致 |
| Kawase up | 轴±2h 权重1、对角±h 权重2，/12 | 同（`:59-76`） | 一致 |
| 半纹素 | `1/(w,h)` × spread | `0.5*spread/dims`（`:48`） | 等价 |
| 混合 | `sampleBackdrop` / `sampleBackdropFrost` 两函数 | 合一为 `sampleBackdrop(uv,mixv)`（`:227-231`） | 等价，仅 BASEMIX 上限差 |
| 4 邻域霜 | `tpx=1+frost*6+rblur*5` | 同（`:238-252`） | 一致 |
| DirLight | 前/背向 pow + 镜面 + sheen（`shaders.h:193-214`） | 逐行同（`:256-270`） | 一致 |
| 内阴影 + tbl_fill | `inner_shadow*edge_shadow` / `+tbl_fill` | 同（`:436-437`） | 一致 |
| glow 谐波 | sin(ang-gph)*w*step+1+bias | 同（`:445-450`） | 一致 |
| 预乘输出 | swapchain（不需 alpha） | `float4(glass*a, a+shadowA*(1-a))`（`:454-457`） | **正确改写** |

结论：合成着色器是**忠实移植**，没有发现抄错参数或漏项。

---

## 五、可直接修的 bug 清单（按建议顺序）

1. **G1** `QbarWindow.xaml.cs:2164`（+`:2180-2184`、`:2666-2667`）
   根因：`ApplyPanelTint()` 在 `Available`/创建成功判定之前执行，且 `!_glassFirstFrame` 一律用 `PendingGlassTint`（22%）。
   最小改法：加字段 `_glassPermanent = false`；`!Available`、`Create()==0`、`StopGlass()` 三处置 true；`ApplyPanelTint` 里
   `if (LiquidMaterial && !_glassPermanent)` 才走玻璃分支，否则走非液态分支（或直接用 `ThinAcrylic` 的 FallbackColor 作为不透明底板）。
   风险：低。注意非液态分支的 alpha 必须 ≠0（命中测试，见 `:1983-1986`）；`SelfTest.Qbar.cs:1320-1326` 的判据不受影响。

2. **G5** `lib.rs:1590-1617`（`set_rect_impl`）
   根因：duplication 绑定创建时的 output，窗口移到别的屏后不会重建。
   最小改法：`if gl.dupl.is_some() && 窗口中心 ∉ output_rect { gl.dupl=None; gl.have_frame=false; }`（放在 `needs_compose=true` 之前）。
   风险：低。重建 ~几十 ms，且 `have_frame=false` 会让这一拍返回 -2（宿主容忍 30 拍）。

3. **G2** `lib.rs:1630-1633`（visible=true 分支）
   最小改法：加 `gl.idle_ticks = 0;`。风险：无。
   验证：`--glass-diag` 或 `OnGlassFirstFrame` 的 60ms 日志，第二次唤起应 <60ms。

4. **G3** `lib.rs:1214-1218`
   最小改法：把两行赋值挪到 `UpdateLayeredWindow` 成功之后；`ensure_layered`/ULW 失败分支加 `self.last_blit.clear()`。
   风险：低（最多多一次 ULW）。注意 `:1231` 的 `ensure_layered` 失败也要走 clear。

5. **G4** `lib.rs:1296-1299` 注释改正（bottom-up），零风险；顺手改 `QbarWindow.xaml.cs:581/2253` 的 60fps → 30fps。

6. **G6** `lib.rs:808-811` 语义保留，只在 `:895-899` 的 `note` 里加"窗口所在显示器属于另一个 adapter（混合显卡）"这一句 —— 让 `--glass-diag` 能一眼定性。

---

## 五之二、线程契约 / 帧循环 / 资源边界（第 9、11 项核验）

| 检查点 | 结论 | 证据 |
|---|---|---|
| 玻璃在 UI 线程还是独立线程 | **独立裸 Thread（30fps，`Normal` 优先级）**，刻意不用 `DispatcherTimer` | `QbarWindow.xaml.cs:583-586`、`:2239-2249`、`:2389` |
| UI↔渲染线程通信 | 单向"意图"通道：`_glassParamsDirty` / `_glassWantVisible` / `_glassMat`（换引用，原子）+ `volatile`；UI 线程**不拿锁** | `:542-556`、`:2446-2582`、`:2411-2420` |
| 唯一还让 UI 线程等锁的地方 | 首次创建（`EnsureGlass` 的 lock 段）与 `StopGlass` —— 都是低频路径，符合设计 | `:2195-2204`、`:2645-2658` |
| 退出条件 | `_glassThreadExit`（仅 `StopGlass` 置真）+ `_glassRunning`（收起只停出图不退出，1Hz 待命并 `Reset` 消费信号） | `:673`、`:2278-2301`、`:2292-2299` |
| 渲染线程不得碰 WPF | 用缓存的 `_glassHwnd`，绝不 `new WindowInteropHelper(this)`（历史崩溃点） | `:524-537`、`:2605-2612` |
| 裸 Thread 的异常兜底 | `catch (Exception)` 全包 + 限流日志；`ffi_guard_*` 把 Rust panic 变 `-4` | 宿主 `:2276-2398`；原生 `lib.rs:1361-1429` |
| 连续失败降级 | 30 拍 → `StopGlass`（锁屏/远程桌面/驱动重置）。**但降级后的外观有问题 → G1** | `:2379-2385` |
| `AcquireNextFrame` 超时 / ACCESS_LOST | 超时(0x887A0027)只返回；其它错误 `dupl=None` 下一拍重建；所有路径都 `ReleaseFrame`（不泄帧） | `lib.rs:914-924`、`:939-942`、`:946-948`、`:989` |
| 首次抓帧超时 | `have_frame=false` 时 250ms 阻塞等待；等待期间持有 `_glassLock`（<250ms，可接受） | `lib.rs:913` |
| 尺寸变化 | 只重建"出图那一半"（`final_tex`/`staging`/`blit`），**保住 duplication 会话**（重建要几十 ms，打字会卡） | `lib.rs:1597-1615` |
| 从未抓到帧 | 返回 `-2`，**不输出**任何画面（避免灰板/品红） | `lib.rs:1768-1776` |
| 模糊链初始内容 | 建链即清 0.5 灰（D3D11 纹理初始内容未定义 → 曾糊成品红），与上游同构 | `lib.rs:665-688` |
| `staging` 行跨距 | 逐行拷贝到紧凑缓冲（`RowPitch` 256B 对齐会出斜线接缝） | `lib.rs:1195-1204` |
| IPC/FFI 结构体对齐 | `ComposeParams` 全 float4 槽位 + `mat15` 只能加末尾；`MaterialDesc` 与 C# `Sequential` 一一对应 | `lib.rs:45-94`、`:1703-1706`；`LiquidGlass.cs:44-137` |

---

## 六、明确不要做的

- **不要**为了跨 adapter 引入第二个 D3D device + `CreateSharedHandle` 回读：跨适配器纹理只能走 shared surface + 额外同步，成本远超"玻璃层直接放弃"（现在至少还有兜底）。N3 只做诊断。
- **不要**照抄上游 `blurFps` 的默认值就完事：上游是 240fps UI + 10Hz blur，本项目是 30fps 单循环；直接把 blur 降到 10Hz 会让"背后一动面板立刻跟上"的现有体验退化。要降就降到 15Hz，并用 N4 的闸而不是全局降频。
- **不要**把 `PendingGlassTint` 的 0x38 改大来实现 G1 —— `SelfTest.Qbar.cs:1321` 钉死了 0x38，且它是首帧期（≤1 帧）的临时色；降级应该走另一条分支。
- **不要**把玻璃挪回 `DispatcherTimer`：独立线程是 2026-11-30 那个崩溃（`QbarWindow.xaml.cs:524-537`）的直接修复。
- **不要**改 `WS_EX_NOREDIRECTIONBITMAP`：它与 `UpdateLayeredWindow` 不兼容，现在是**故意不加**。
- **不要**用 `discard` 替换 `:293-297` 的 alpha=0 返回：ULW 路径必须有确定的 alpha。
- **不要**为了"和上游一样透"直接把 `LiquidDarkMinTint` 降到 0.306：那会把深色档白字压到 1.7:1（T1 事故），N9 应按 `MinDarkTintFor` 反解或加独立滑杆。
