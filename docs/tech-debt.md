# 技术债清单

> 记"知道有问题、但本轮不该动"的东西。每条都写清**为什么欠着**和**动了会怎样**，
> 免得下次又从头查一遍。
>
> 约定：
> - **P0** = 会造成数据错 / 用户可感知的功能失效；
> - **P1** = 一致性 / 可维护性问题，不影响当前功能；
> - **P2** = 纯清洁工作（删死代码、改名、合并重复）。
>
> 新增条目请按"现象 → 为什么没修 → 怎么修"三段写，别只留一句"待优化"。

---

## TD-01 `ActionPickerWindow` 是死代码（P2）— ✅ **已修 v1.9.31**

**现象**：`src/InputPlus/UI/Windows/ActionPickerWindow.xaml(.cs)` 约 400 行，全仓库
**没有任何** `new ActionPickerWindow`，也没有 XAML / 菜单 / 快捷键引用它。
它的一级分类硬编码了 6 组（文本与光标 / 窗口与系统 / 鼠标 / 剪贴板 / 按键与工作流 /
链接与直达），与 `ActionCatalog` 的 19 个 `Category` 原文属**两套体系**。

**为什么没修**（v1.9.23 决定）：

1. **不复活**。它的两级分类与 `ActionCatalog` 对不上，复活等于在软件里再造第三套分类
   （现在已经有"动作目录 19 类"和"Ctrl+K 的 10 种命中种类"），用户会看到同一个功能
   在三个地方归在不同的类里。
2. **本轮不删**。删它会产生一大坨与本次需求无关的 diff（XAML + code-behind + 语言键），
   评审时真正要看的"搜索分类统一"会被淹没。

**当前处理**：在类头写了 `⚠️ 这是死代码` 的警告块，指明新的功能选择器该抄
`KeysView.NormalActionPicker` 或 `MacrosView.ActionEditPanel`；`SelfTest.SearchPanel`
的一致性守卫仍然把它算在"必须是 `SearchField`"的 12 个宿主里（它今天确实是，
留着这条断言等于：谁要是复活它并顺手换掉搜索框，自检会先叫）。

**怎么修**：确认没有分支/插件在用之后，一次性删除：
`ActionPickerWindow.xaml` / `.xaml.cs` + `en-US.json` 里只属于它的键 +
`SelfTest.SearchPanel.cs` 白名单里那一行。删之前跑一遍 `--selftest`，
守卫会因为"字段不存在"先红，改完名单应全绿。

---

## TD-02 两处手拼搜索框（P1）— ✅ **已修 v1.9.33**（上半 v1.9.31）

一致性守卫（`SelfTest.SearchPanel.TestUnifiedSearchBoxes`）要求"名字带 Query/Search 的
`TextBox` 必须是 `SearchField`"。曾经白名单里有两条，各有各的理由：

| 位置 | 当初为什么不换 | 后来怎么换的 |
|---|---|---|
| `FileDialogBarWindow.QueryBox` | 文件对话框上方的**覆盖条**，配色源是 `Brush.Overlay*`、尺寸与页面不同源。统一要连带改主题层 | **v1.9.31**：`SearchField` 加 `Density`(Normal/Compact) 与 `Palette`(Page/Overlay) 两个附加属性，这一处开 `Compact + Overlay` |
| `QbarExpandWindow.QueryBox` | Qbar「文件搜索」浮窗（1120×720）里那一行：`MinHeight=40` / `FontSize=15` 跟随 Qbar 的密度，且与右边「刷新」按钮是一个视觉组合。**"套 34px 的 SearchField 会把这一行压扁"** | **v1.9.33**：开 `Density=Compact`（40 高 / 15 字号，与原来手写的**一模一样**），不开 `Palette`（本窗底色与 `Brush.Surface` 同源）。外观只增不减：多出放大镜与清空叉 |

> ⚠️ **那句话是错的，留在上面当反面材料**：`Density=Compact` 的定义就是
> 40 高 / 15 字号（`SearchField.xaml.cs` 的 `CompactShellMinHeight` / `CompactFontSize`，
> 取自 Qbar 这一行本身）。当初把它当成"只会把这一行压扁"的根据，是把
> `Normal`（34 / 13.5）当成了 `SearchField` 的唯一形态 —— 于是这条债白留了一个版本。

**代价**：这两处没有"先选分类再搜索"，与软件里其它搜索框的行为不一致。
**怎么修（已完成）**：先做主题层的"密集体 SearchField"变体（一个 `Density` 附加属性），
两处再换上；换完把白名单对应行删掉，守卫会自动收紧。
v1.9.33 之后 **E-2 黑名单已清空**（`allowedRaw` 为空数组），并额外加了一条
"名单必须为空"的断言：下次要开豁免，必须显式改代码。

---

## TD-03 按键映射页顶部搜索**不跟分类下拉联动**（P1）— ✅ **已修 v1.9.31**

`KeysView.BindingSearchBox` 搜的是**全部分类**，与下面的 `CategoryBox` 各管各的。
即：选着「窗口功能」，在顶部搜「贴左」，仍会把「文本编辑」的贴左搜出来。

**为什么没修**：这是**另一个需求**（用户本次的诉求只覆盖"宏动作面板"和"Ctrl+K"两处），
而且两种语义都说得通（"我在这一页里找东西" vs "我在这一类里找东西"），
改之前得先问用的人想按哪个来。

**怎么修**：`KeysView.Search.cs` 的过滤处把 `ActionCatalog.Matches(item, category, keyword)`
接上顶部搜索，分类取值来自 `CategoryBox` 的选中 Tag（同样是原文）。
注意**必须**保住"搜到了但被分类挡住"的那条可见性提示，否则用户会以为搜索坏了。

---

## TD-04 宏动作搜索框是**瞬态筛词**（P2，属有意取舍）— ✅ **已修 v1.9.31**

改动作 / 改参数后 `RefreshSteps(keepSelection: true)` → `BindStepEditor()` →
`ActionSearchBox.SearchText = ""`，**筛词会被清空**。

**为什么这么定**：重建列表时若带着旧词，用户改完参数回来会发现下拉里只剩一条
（或者干脆是空的，因为词只匹配上一个动作），看起来像"功能没了"。
清空至少是"回到这一类全部"，可控。

**代价**：想"筛着词连改几个步骤"就要重打一遍词。
**怎么修**：改成按 step 记忆筛词（`Dictionary<int, string>`，步骤删除时同步清理），
在 `BindStepEditor` 里回填而不是清空。做之前先确认这不是用户嫌"筛词粘着不走"的原因。

---

## TD-05 分类的"全部分类"出口只存在于宏动作面板（P2）— ✅ **已修 v1.9.31**

宏动作面板的分类下拉第 0 项是「全部分类」（`ActionCatalog.AllCategories` = 空串），
默认选中它 —— 因为步骤里的 `ActionId` 可能是任意分类的历史值，默认"全部"才能无痛回填。

按键映射页（`KeysView`）**没有**这个出口，默认选中「基础」。两页的默认值因此不一致。

**为什么没修**：改按键映射页的默认值会改变"新建绑定时的默认功能范围"，
属于交互变更而不是统一化，风险比收益大。

**怎么修**：如果确认要统一，给 `KeysView.BuildCategoryBox` 也插第 0 项「全部分类」，
并把 `BuildActionBox` 的默认分类从「基础」改成它；同时补一条"新建绑定后
`ActionId` 不为第一条可见动作"的断言。

---

## TD-06 宏动作面板的"不写配置"链路，自检只能覆盖一半（P1）— ✅ **已修 v1.9.31**

**现象**：宏动作面板有两条铁律——① 写配置的入口第一行必须 `SelectedStepOrNull()`
（`_suppress` 期间返回 null）；② 切分类绝不写 `step.ActionId`。这两条一旦破，
表现是"用户只是看了看别的分类，步骤里的动作就被换成第一条"（按键映射页历史上踩过）。

**为什么自检覆盖不了**：`MacrosView` 的宿主类型是具体的 `AppHost`，构造它会起钩子、
读设置、连 Qbar，不是自检里能随手造的替身。没有宿主时 `SelectedStepOrNull()` 恒为 null，
所有写配置的处理器都提前 return —— 断言等于测空气。所以今天能测的只有
**纯函数部分**（`CategoryItemsFor` / `ActionItemsFor` 的组成），装填与事件链只能靠代码结构保证。

**怎么修**（按性价比排序）：
1. 把 `MacrosView` 对宿主的依赖抽成一个窄接口（`SaveSettings()` / `Actions` / `EditingMacros` /
   `MacroRecorder` 四个成员），`AppHost` 实现它，自检造一个内存替身 —— 之后就能真跑
   "点切分类 → `ActionId` 不变"这条断言。**这是根治**，但要动 20 多处 `_host.`。
2. 退一步：在 `SelfTest` 里加一条**源码级**检查（读 `MacrosView.xaml.cs` 文本，
   断言 `step.ActionId =` 只出现一次且所在方法是 `OnActionStepChanged`）。便宜、能防新增写入口，
   但防不住"有人改了 `_suppress` 的作用范围"。
3. 最便宜：不改代码，只在 PR 模板 / 评审清单里写明"改宏动作面板必须手验：切分类后
   配置里的动作不变"。

**v1.9.25 补充**：本轮新增的「录制按键」（`OnCaptureActionArgKey`）**没有**按铁律 ①
走 `SelectedStepOrNull()` 的第一行，而是先抓 `actionId` / `_editing.Id`，回调里重新取一次
当前步骤再比这两个值。这是有意的：取键窗口是非模态的，回调时才调 `SelectedStepOrNull()`
拿到的可能是**用户已经切过去的另一步**，直接写就是写错人。所以这里用"重取 + 三重身份校验"
代替"入口第一行守卫"，两者目标相同（别写到不该写的步骤上），形状不同。
目前 `step.ActionId =` 全仓库仍只有一处（`OnActionStepChanged`，第 1564 行），
`step.ActionArg =` 有两处（`OnActionArgChanged` / `OnCaptureActionArgKey`）——
后者只改 JSON 里的 `Key` 一个字段，不碰其余四个。若将来加第三条写 `ActionArg` 的路，
第 2 条建议（源码级断言）就该落地了。

---

## TD-07 `CustomKeyRunner` 的注释说"空格无所谓"，实现里空格是段分隔符（P1）— ✅ **已修 v1.9.31**

**现象**：`Core/Actions/CustomKeyRunner.cs` 的类注释写着
"`CTRL + C` 和 `ctrl_c` 存下来是同一个值"。但 `SplitCombos` 把**空格 / Tab / 逗号 / 分号 / 竖线**
全部当段分隔符（为了让 `ctrl+v enter` 能表达"按完 ctrl+v 再按 enter"），
于是 `"CTRL + C"` 被切成 `CTRL`、`+`、`C` 三段，`TryNormalize` 认不出 `+` 这一段而失败。

**为什么没修**（v1.9.25 决定）：**实现是对的，注释是错的**。录制器（`KeyCaptureWindow`）
只产出 `ctrl+shift+k` 这种无空格形态，用户手填也一直是这个形状；把空格改成"可有可无的装饰"
就得区分"`ctrl + v` 是一个键"和"`ctrl+v enter` 是两个键"，那是行为变更，
还会让"多段序列"这个唯一用途变得含混。本轮只把它记下来，并把自检里的断言从
`"CTRL + C"` 改成 `"CTRL+C"`，另加一条 `[观测]` 把归一化结果留痕。

**怎么修**：二选一，别混着改 ——
1. **改注释**（推荐）：把类注释改成"段分隔符是空格 / Tab / 逗号 / 分号 / 竖线；
   键内不许有空格，写成 `ctrl+c`"。零风险，改完把自检里那条 `[观测]` 一起删掉。
2. **改行为**：`SplitCombos` 先按分隔符切，再对每段做一次"去掉 `+` 两侧空格"的归一化；
   好处是手填容错，坏处是 `ctrl + v enter` 的语义要靠猜。要做就得同时补
   "`ctrl + v` 与 `ctrl+v` 同值"和"`ctrl+v enter` 仍是两段"两条断言。

---

## TD-08 混合 DPI 下 `GestureOverlayWindow` 只有一个缩放比（P0）— ✅ **已修 v1.9.30**

**现象**：`UI/Windows/GestureOverlayWindow` 是一个**覆盖整个虚拟桌面**的窗口，
内部画轨迹时用**单一** `scale`（来自 `VisualTreeHelper.GetDpi(this)`）。
虚拟桌面横跨两块不同 DPI 的显示器时（笔记本 150% + 外接 100% 是最常见的组合），
覆盖窗口只拿到**其中一块屏**的 DPI，于是另一块屏上：

- 轨迹线的粗细、圆角、光晕按错误的缩放比画 → 副屏上明显偏细或偏粗；
- 落点圆环与指针有系统性的像素偏移，屏越大偏得越多；
- 截图对比时表现为"这块屏上的手势拖影和鼠标不是一条线"。

**为什么没修**：PerMonitorV2 只保证"窗口跟着它所在的显示器缩放"，
而这块窗口**同时覆盖两块**显示器 —— 平台层面没有"一个窗口两个 DPI"这种东西。
正解是**每台显示器一个覆盖窗口**（`MonitorFromPoint` 枚举 → 每屏一个
`GestureOverlayWindow`，各自的 DPI 由 PerMonitorV2 自动给对），
涉及窗口生命周期、跨窗口画线（一笔手势从 A 屏划到 B 屏时要交接）、
`Topmost` 顺序、以及 12 处直接引用单例的地方。这是本轮最贵的一条。

**怎么修**：
1. 把 `GestureOverlayWindow` 改成"只管一台显示器"（构造时传入 `RECT`，画之前减掉原点）；
2. 新增 `GestureOverlayHost`：`DisplayChanged` 时重建 N 个窗口，按 `MonitorFromPoint`
   把轨迹点分派给对应窗口；跨屏那一段在**两个**窗口里各画自己那半截；
3. 12 处 `_overlay` 单例引用改为 `_overlayHost`；
4. 自检补：`OverlayHost` 的"点 → 窗口"分派是纯函数（`PickWindow(monitors, pt)`），
   可以喂假显示器直接断言（照 `CornerIn`/`EdgeIn` 的做法）。

### ✅ v1.9.30 怎么修的

四条全做了，纯函数名定为 `PickMonitor` / `LocalizePoint`（`GestureOverlayHost.cs:377` / `:401`）：

1. **`GestureOverlayWindow` 只管一台屏**：新增 `GestureOverlayWindow(Rect monitorBounds, double dpiScale)`；
   四个 `SM_*VIRTUALSCREEN` 常量与 `GetSystemMetrics` 一并删掉。DPI 在**建窗之前**
   由 `GetDpiForMonitor(MDT_EFFECTIVE_DPI)` 取定 —— 不能用 `GetDpiForWindow` 兜底，
   窗口还没摆到目标屏时它会答成主屏的值（这正是缺陷本身的形状）。
   无参构造保留"全桌面模式"，只给 `GestureOverlayDiag` / `RenderTools` / 两个自检当画布用。
2. **`GestureOverlayHost` 持有 N 个窗口**：`ProbeMonitors()`（`EnumDisplayMonitors`）→
   每屏一个 `Slot{Bounds,Scale,Surface}`；`DisplaySettingsChanged` /
   `UserPreferenceChanged` / `Window.DpiChanged` 三条事件都进 `PostRebuild()`。
   重建有三条护栏，缺一条就出事故：**正在画不重建**（记欠账，下一笔 `Begin` 补）、
   `DpiChanged` 先比 `|NewDpi - slot.Scale| >= 0.01`（否则 WPF 首次显示落在异 DPI 屏上
   必然发的那次 WM_DPICHANGED 会跟重建互相触发成死循环）、**500ms 节流**。
3. **12 处 `_overlay` 改投 `_overlayHost`**，含 `ApplyPreviewStep` / `OnOverlayGuard` /
   `ShowToast` / `SettleOverlay` / `HideOverlayFading` / `Dispose`。
4. **自检 26 条**（`TestGestureOverlayPerMonitor`）：判据 22 条 + **接线 4 条**。

**跨屏那一拍的补点顺序是这一条最容易写反的地方**：切屏时必须
**新窗口先收上一个点 → 旧窗口再收当前点**，两个窗口各多收 1 个、画到自己屏外的
部分被窗口边界裁掉。反过来的话新窗口画的是一条"从屏内往外走"的线，接缝那头缺一截。
第一版就写反过，是断言「跨屏：右屏窗口的起点是左屏最后一个点」把它反推出来的。

**顺带修的悬空引用**：`GestureOverlayDiag.cs:178` 反射 `_overlay` 私有字段做诊断③。
字段改名后这条会静默降级成"反射没找到，跳过"——不崩但诊断失效，已改成
`_overlayHost` + "任何一台屏可见"（`AnyVisible(host)`），判据跟着缺陷一起改了：
只问单数窗口会漏掉"名称框只画在副屏上"的情形。

---

## TD-09 `ipglass` 的 D3D11 设备丢失之后**不会重建**（P1）— ✅ **已修 v1.9.30**

**现象**：`src/ipglass/src/lib.rs:1486` 是全文件唯一一处 `D3D11CreateDevice`，
之后 `self.dev` 再也不重新赋值。设备丢失（`DXGI_ERROR_DEVICE_REMOVED` /
`DEVICE_RESET`，显卡驱动升级、休眠唤醒、TDR、切换独显集显、远程桌面接管
都会触发）之后：

- 之后每一次合成都失败，Qbar 面板**永久**没有背景（薄/常规/厚三档看起来一模一样）；
- 托管侧那条"连续 30 帧失败就退回默认材质"的兜底计数**永不增长** ——
  因为 `lib.rs:1777` 的 `if !gl.needs_compose { return 0; }` 把 capture 失败
  也返回成"成功 0"（`return 0` 在导出约定里就是成功）。

用户看到的是"液态磨砂突然没了，重开程序才好"，日志一片安静。

**为什么没修**：`DeviceCtx`（device / context / swapchain / rtv / srv / shaders）
是一个 400 行的整体，`Drop` 与重建要按 D3D 的严格顺序来（先解绑 RTV、再放
swapchain、再放 context、最后放 device）。在没有真机复现的前提下改这段，
风险是"原本能用的机器上也挂"。

**怎么修**：
1. 先把 `DeviceCtx` 拆成可 `Drop` + 可重建的两半（`DeviceCtx::create()` / `rebuild()`）；
2. `Present` 的返回值区分三种：成功 / 设备丢失 / 其它失败。设备丢失时
   `rebuild()` 一次，重建失败才返回失败；
3. `needs_compose` 为假时**不要**返回 0，要返回一个"这次没合成"的独立码，
   让托管侧那条 30 帧兜底真的能增长（现在它是死代码）；
4. 自检/诊断：`--glass-diag` 增加一行"设备代次 + 最近一次丢失原因"。

### ✅ v1.9.30 怎么修的

1. **`DeviceCtx` 拆出来了**：29 个由 `ID3D11Device` 生出来、或生命周期不能跨设备的成员
   整块搬进去（纹理/视图/着色器/采样器/管线状态/`ctx`/`dev`），
   `Glass` 只留设备无关的部分（`LayeredSurface`、参数、回读缓冲）。
   **`layered` 故意不重建** —— 它是 GDI 分层窗口面，与 D3D 设备无关，
   重建它会在设备丢失那一刻把面板黑一下。
   `DeviceCtx::create(gen)` 是全文件唯一的 `D3D11CreateDevice`；`rebuild()` 是
   **先建后换**（`let next = create()?; *self = next;`）：建失败时手里仍是一个
   "死了但结构完整"的上下文，调用方据此回 `-5`；反过来会出现"设备没了而且手里是空"。
   `Drop` 五步有序：`ClearState+Flush` → `dupl` → 视图+纹理 → 着色器/状态 → `ctx`/`dev`
   （靠字段声明顺序保证 `ctx` 先于 `dev` 死）。
2. **返回码分三档，且旧码一个都没重排**：`0 = 只有合成出新帧`（语义**收窄**，
   这就是缺陷根源）、`1 = 这一拍不需要合成`（新增）、负数 = 失败；
   新增 `-5 = 设备丢失且重建失败`、`-6 = 抓不到桌面`。
   设备丢失时先 `rebuild()` 再重试**一次**；每帧都重建会变成"渲染线程上不停建 D3D 设备"。
   另加 `GetDeviceRemovedReason()` 每帧查一次 —— D3D11 设备丢失后大部分调用是
   **静默 no-op**，靠失败反推会白跑好几帧，那正是"日志一片安静"的来源。
3. **30 帧兜底原来为什么永不触发**（三个环节缺一不可，全在一条链上）：
   旧 `capture() -> bool` 把 `Idle`（正常没新帧）和 `Failed`（抓不到）压成同一个
   `false` → `needs_compose` 不置位 → `if !needs_compose { return 0 }` 回 0 →
   托管侧 `if (rc >= 0) { _glassFailures = 0; }` **每帧清零**。
   所以 `>= 30` 在数学上不可达。现在 `GlassFailureTracker`：`Composed` 清零、
   `Failed` +1（封顶 30，到 30 → `StopGlass()`）、**`Skipped` 既不清零也不累加**
   （面板收起 / 玻璃没显示 / 鼠标忙，本来就不是"玻璃活着"的证据 —— 这一条是新旧
   行为差异里最要紧的一条，写错了就退化成"隐藏一会儿就撤层"）。
4. **诊断**：`--glass-diag` 多打「设备代次 + 最近一次丢失原因」，`gen > 1` 时额外给结论。

**自检 30 条**（`TestGlassRenderVerdict` 及三个子测试）：返回码表 9 条、
30 帧兜底 12 条（含"29 失败 + Skipped + 1 失败 = 30"这一对 —— 它正是原缺陷现场的反证：
旧代码在这里得 1 不触发，新代码得 30 触发）、接线 5 条。Rust 侧 2 条常量断言。

**已知用户可见变化**（写进 CHANGELOG 了）：锁屏 / 远程桌面接管现在会**真的**在
1 秒后撤掉玻璃层（以前是永久留一块没背景的空玻璃）；`-6` 从静默成功改成算失败。

---

## TD-10 索引没有「按前缀删除」，目录改名/删除会留下整棵脏子树（P1）— ✅ **已修 v1.9.30**

**现象**：`QbarIndexWatcher.Parse` 收到 `FILE_ACTION_RENAMED_OLD_NAME`（`case 4`）时
执行 `_deleted.Add(full); _deleted.AddRange(ExpandChildren(full));`，
而 `ExpandChildren` 第一句是 `if (!Directory.Exists(path)) return list;` ——
**旧路径已经不存在了，恒返回空**。于是"把一个文件夹改名"之后：

- 文件夹本身那条记录被删掉；
- 它底下**所有文件**的记录留在索引里，路径还是旧的；
- 用户搜得到这些文件，点开是"文件不存在"，直到 6 小时校准或整根重扫。

同一件事还有第二个入口：删掉一个非空目录，`ReadDirectoryChangesW` 只报目录那一条。

**为什么没修**：正解需要 `ipidx` 新增一个导出函数（`ipidx_delete_query`），
把 tantivy 的 `delete_query(Box<dyn Query>)` + `RangeQuery` 暴露出来 ——
`delete_term(pathid)` 是 append-only 的、只吃它之前 add 过的同一个 term，
按前缀删必须走 query 删除。这条要改 Rust、重编 `ipidx.dll`、并给 18 个
单元测试补一组"前缀删除"的用例。本轮把 `QbarIndexWatcher` 的线程存活问题
（溢出即死）先修了，前缀删除留在这里。

**怎么修**：
1. `src/ipidx`：新增 `ipidx_delete_prefix(root_ptr, prefix_ptr) -> i32`，
   内部 `RangeQuery::new(prefix..=prefix_upper_bound)` 走 `delete_query`；
2. 托管侧 `QbarIndex.DeletePrefix(string dir)`：先 `delete_prefix`，再兜底
   `TryDeletePaths`（对拍：删完 `num_docs` 应减少 `ExpandChildren` 数）；
3. `Parse` 的 `case 4` 改成"旧路径按前缀删"（不再依赖 `ExpandChildren` 在
   已消失目录上枚举）；
4. 自检：`--only=QbarIndex` 加一组"改名一个 200 文件的目录 → 旧路径搜不到任何一条"。

### ✅ v1.9.30 怎么修的

导出名定为 `ipidx_delete_prefix`（不是清单里写的 `ipidx_delete_query` —— 归一化与上界
应该在**原生侧**做一次，托管侧再算一遍就会有两份可能走偏的判据）。
`delete_query(Box<dyn Query>)` 在 vendored tantivy 里确实可用（`index_writer.rs:721`），
所以不需要 collect + `delete_term` 的退路 —— 后者要把每条命中的 `pathid` 读出来、
再发几千次 `delete_term`，一次目录改名就是几千次。`RangeQuery` 的 weight 直接对着
词条字典求值，一次就完，全程不碰 stored。

**归一化 `prefix_key` 有两个坑，都在自检里钉住了：**

- **必须补尾部分隔符**。`pathid` 存的是小写全路径，`d:\foo` 既是目录 `foo` 自己那条记录、
  又是 `d:\foobar\x` 的字面前缀。不补 `\` 的区间会把**相邻前缀整棵树**删掉 ——
  这就是清单里描述的"改 `D:\a` 的名 → `D:\ab\...` 全消失"。
- **必须拒绝空串与盘根**。空前缀在词条字典上等于整个索引，一次误传就是清库；
  盘根同理，而 watcher 永远报不出盘根本身。
- 还有一条是**删一个目录要发两条**：目录自己那条记录不带尾部分隔符，
  **不落在** `d:\a\` 区间里。所以「精确删 + 前缀删」缺一不可，缺了正好留下一条
  指向旧路径的目录记录。

**上界选紧的那一个**：`lower = prefix`，`upper = prefix[..^1] + (last+1)`，
`\`(U+005C) + 1 = ]`(U+005D)。不用 `prefix + "\u{10FFFF}"` —— 那个对
"名字里真含 U+10FFFF"的路径会漏删。

**watcher 那一侧多了一道压风暴的闸**：`rm -rf node_modules` 会来 3 万条 `REMOVED`。
`Flush` 先按归一化 key 去重、再**收敛到最上层前缀**（只留不被任何已保留前缀覆盖的），
3 万条塌成 1 条删除操作；被删子树下欠着的 `_upsert` 也一并剔掉
（否则"删了又加"的乱序会留下幽灵）。这是本次改动里唯一有算法味的地方。

**诚实的局限（没假装解决，写进代码注释了）**：
1. `case 2`（`FILE_ACTION_REMOVED`）win32 只报一条、且事后拿不到任何属性，
   **watcher 无法区分文件还是目录**。选择"两个都发"——多发的那个前缀查询命中为空，
   代价是微秒级一次空区间求值。理论上会误伤"恰好以这个文件名为父目录"的路径，
   但 Windows 下同名文件与目录不能共存，实际到不了。
2. **content 索引没有同步前缀删**：它只认精确路径，改名后旧路径的正文块
   要等 6 小时校准或整根重扫。要做需要另开 `ipidx_content_delete_prefix`，不在本次边界内。

**自检**：Rust 4 条（含"206 篇文档：`d:\a\` 前缀删后剩 5 篇、`f123` 搜不到、`g1` 仍能搜到、
再灌空/盘根前缀返回 0 且文档数不变"）+ C# 41 条（`TestQbarIndexPrefixDelete`，
含"递归删目录后残留清零"与"改名后残留清零"两个原症状的直证，以及
"前缀删除失败进独立重试账、不冒充少一条"）。

---

## TD-11 `TryTextAsKeys` 部分落地时，`Text()` 会把已打出的前缀**再打一遍**（P1）— ✅ **已修 v1.9.30**

**现象**：`InputSender.TryTextAsKeys` 以前无条件 `return true`，本轮改成按
"落地条数"判定（`LandingComplete`）。这修掉了"全部被 UIPI 挡住时静默无字"，
但**部分落地**这一种变得更明显：返回 `false` → `Text()` 走 `TextUnicode(整段)` →
已经打上去的那几十个字**再来一遍**。

`TypePlanAsKeys` 已经把 `charsLanded`（完整落地的字符数）算出来了，
缺的只是调用方的契约：现在只有一个 `bool`，没有"打到第几个字"的位置。

**为什么没修**：改契约要动 `Text()` / `TypeText()` / 两个调用点
（`ActionRunner` 的 type 动作、`SnippetStream` 的粘贴回放），
还要保证"补打尾巴"时前台的输入法状态与第一次一致（Unicode 注入不受影响，
但真实按键那一段受影响）。本轮先把"全失败静默"这一种收口 ——
它连一个字符都没打出去，退回是纯赚；部分落地这一种至少日志如实（带 `charsLanded`）。

**怎么修**：
1. `TryTextAsKeys` 改成 `bool TryTextAsKeys(string text, out int charsTyped)`；
2. `Text()`：`charsTyped == 0` → 整段 Unicode；`0 < charsTyped < len` →
   `TextUnicode(text[charsTyped..])`；`== len` → 什么都不做；
3. 自检：`DryRunLandingForTest` 已经有"假装落地几条"的缝，补一条
   "落地 1.5 批 → 只补打后半段"的断言（字符数与补打起点都要钉）。

**已修（v1.9.30）**：三步全做了，另加一条原清单没想到的。

1. 契约换成 `TryTextAsKeys(string text, out int charsTyped)`（`bool` 重载保留，只是转发）；
   `charsTyped` 是"**从第一个字开始连续打全**的字符数"——不是"总共打出去几个"，
   因为中间断掉之后第 N+1 个之后的都没落地，重打必须从断点开始。
2. `TypePlanAsKeys` 内部按 `costs[]`（每个字 2 或 4 条事件，看是否需要 Shift）
   反推出"第几个字刚好用完已发事件数"，落到字级。**原清单漏的那一条**：
   断在字中间时那个字可能已经按下去了、抬起没发出去 —— 补打之前必须先补一对
   `KeyDown(vk) + KeyUp(Shift)`，否则那个字会在前台**卡住不放**（粘键）。
3. `Text()` 三分支：`== len` 直接返回；`0 < n < len` 只补 `text[n..]`（走 Unicode，
   不再走按键）；`== 0` 整段 Unicode（强制 Keys 但整条不可用时也走这里 ——
   什么都不输入比输入得"不够完美"更糟）。
4. 自检 4 条（`SelfTest.Input.cs`）：全落地交回 40、部分落地交回 32、
   停在批中间时精确到 16 且 `landed==32 && total==80`、一条都没发时交回 0。

---

## TD-12 三套钩子拓扑共用一套生命周期字段（P1）— ✅ **v1.9.32 已销账**

**现象**：`Core/Input/KeyboardHook.cs` 一个类里跑三种互斥的钩子拓扑
（原生 `iphook.dll` / 托管专用线程 / `CLP_HOOK_UI_THREAD` 界面线程实验路），
它们共用 `_running` / `_threadId` / `_hook` / `_mouseHook` 四个字段。
v1.9.30 给"线程代次"（`_runGen` + `ShouldClearLifecycle`）与"泵代次"
（`_pumpGen`）各加了一道闸，把"旧线程收尾打死新一代"这个 P0 堵住了，
但**根因是字段共享**：任何一处新写的 `_running = ...` 仍然可能跨拓扑生效。

**v1.9.32 怎么修的**：拆 `IHookBackend`，三条拓扑各成一个类
（`NativeBackend` / `ManagedThreadBackend` / `UiThreadBackend`），共用层只留
`HookRunGeneration` + 消息泵 + 就地重装。十个共享字段全部消失，改成"每个 backend
实例只拥有自己那份"。`KeyboardHook` 2157 → 1612 行，只剩"选一个 backend + 转发"。

**拆出来的两个附带问题**（都在同一版修掉）：

1. **P0 · 泵读错代次账本**。`HookBackendBase.PumpMessages` 硬读 base 的 `Gen`，
   而 `NativeBackend` 的鼠标钩子线程用的是它自己的 `_mouseGen` —— 原生模式从不推进
   base 的 `Gen`，`Gen.Current` 恒为 0，循环第一圈就退出，线程收尾把自己刚装的
   鼠标钩子卸掉。默认路径（原生）上等于**手势 / 拖拽 / 平滑滚动全哑**。
   修法是让 `PumpMessages` 接受账本参数，不是把 `_mouseGen` 改成 `Gen`。
2. **竞态**：托管拓扑 `Install()` 等 `Hook != Zero` 就返回，而键盘句柄先写、鼠标钩子后装，
   中间夹着一条落盘日志 —— `Start()` 返回时鼠标钩子可能还没装。改成等 `Settled`。

**教训**：拆分本身是对的（共享状态确实消掉了），但**判据不能跟着代码搬家就换个主语**。
`Gen.IsCurrent(myGen)` 在搬之前是对的（同一个类，同一个账本），搬到共用层之后
"myGen 是谁的"这个问题被丢掉了 —— 而编译器一个字都不会提醒。

**验证**：`--only=Hook` 最小复现 → 修复后 101 项全绿；全量 10292 项 / 0 失败 / 1 跳过，
断言集合逐名比对无丢失。

~~**为什么没修**~~（历史记录）：拆 `IHookBackend` 要动 `Start()` / `Stop()` / `RearmHooks()` /
看门狗 / `NativePumpOnce` 与 8 处自检桩，属于纯结构改动，
一旦动错就是"钩子彻底装不上"——比现在这个"有条件才错"的状态更糟。
事后看这句判断是对的：拆的过程确实踩出了一个"钩子装上了又被自己卸掉"的 P0，
只是它被自检的一条老断言当场抓住了。

**怎么修**：
1. 抽出 `IHookBackend { bool Install(); void Uninstall(); bool IsAlive; uint ThreadId; }`，
   三个实现（`NativeBackend` / `ManagedThreadBackend` / `UiThreadBackend`）；
2. `KeyboardHook` 只留"选一个 backend + 转发"和鼠标钩子；
3. `SwallowTable` 收成一个对象（`Push` 之后调 `AssertMatchesNative()` 断言三份副本一致）；
4. 自检：`--only=HookHygiene` 加"换 backend 之后 `IsAlive` 与 `ThreadId` 语义不变"。

### 🔶 v1.9.30 修了哪一半

**做了第 3 条（`SwallowTable`）**，因为它是四条里唯一**每天都在漏**的一条 ——
另外三条（代次、`IHookBackend` 拆分）在上一轮已经有闸了，`SwallowTable` 没有。

三份副本原来是：
① `HotkeyEngine` 算的期望值（散在它的字典里）；
② `NativeHook.LastMask[256]` 差分缓存；
③ iphook `SWALLOW_MODS[64]` 真正生效的那一份。

现在 ①② 收进 `Core/Input/SwallowTable.cs` 一个对象，③ 仍在原生侧，
并且"该写哪几个 vk"变成**纯函数** `PendingWrites()`（自检直接喂假表断言，
不需要装钩子）。四条硬约束：

- `WantAll()` **不在表里的 vk 一律清零**（退层时上一层的键要写回掩码 0；
  漏掉这一步就是"退出层了快捷键还没了"）；
- `PushSwallowTable` **写成功才 `MarkPushed`**（先记后写会留下"缓存说推了、
  原生没推"——那正是本类要根治的脱节）；
- `ResetPushed()` 连总闸一起清（原生 `iphook_swallow_clear()` 之后缓存若还留着
  "已对齐"，全量推表一条都不写 → 界面显示层已生效、实际一个键都不吞）；
- 掩码截到 16 位（原生是 `uint`，只认 Ctrl/Shift/Alt/Win 四位；高位漏下去
  同样造成"缓存记着 0x1FFFF、原生当未知位忽略"）。

自检 `TestSwallowTable` 31 条，含两条**接线**断言（`SwallowMaskWriterForTest`
探针走 `SetSwallowMaskNow` 真实入口，证明期望值与已推值是**一起**更新的）。

**没做第 1、2 条**（`IHookBackend` 三实现拆分）：那不是"漏了"，是**故意留**——
本轮同时有 TD-08 在改 `GestureService` 的 12 处窗口引用、TD-09 在改 Rust 设备层，
再叠一次"钩子拓扑整体重排"，出了问题三种改动混在一起没法二分。
**下一步**（建议单独一轮，不动别的）：按上面第 1 条抽 `IHookBackend`，
把 `KeyboardHook` 里三套拓扑的 `_running/_threadId/_hook` 写成各自的字段，
`KeyboardHook` 只留"选一个 + 转发"；`Stop()` 的 `Join` 超时语义一并搬进去。



---

# v1.9.31 销账记录（2026-12-15）

## 一、TD-01 ~ TD-07 全部关闭

| 条目 | 关法 | 证据 |
|---|---|---|
| TD-01 | 删 `ActionPickerWindow.xaml` / `.xaml.cs`（361 行）；`SelfTest.SearchPanel` 白名单同步删一行 | 全仓库无引用；`--selftest` 的"白名单没走空"断言由红转绿 |
| TD-02 | 上半：`SearchField` 增加 `Density`(Normal/Compact) 与 `Palette`(Page/Overlay) 两个**附加属性**（能写在宿主上、能从 Style 设）；`FileDialogBarWindow.QueryBox` 换成 `SearchField`（下半 v1.9.33 关闭：`QbarExpandWindow.QueryField`，见下节） | 该处从 E-2 黑名单搬进 E-1 白名单，即"被豁免"变成"被管住" |
| TD-03 | 分类真值从搜索框自己的下拉改成页面左上角 `CategoryBox`；新增"被分类挡住"的可见性提示 | `TestKeysSearchFollowsCategory` 12 条 |
| TD-04 | `_stepFilters`（`MacroStep` → 词）按对象引用记账；删步骤时 `PruneStepFilters`；记忆不许把该步自己的动作挡在下拉外 | `TestMacroStepFilterMemory` 10 条 |
| TD-05 | `CategoryBox` 第 0 项 `Tag = ActionCatalog.AllCategories`（空串，与宏动作面板同值）；`SyncCategoryBoxes` 不把空串同步给另外四个下拉 | `TestKeysSearchFollowsCategory` 内 2 条 |
| TD-06 | 宿主窄接口 `IMacrosHost`（9 成员）+ `Core/MacroProbe.cs` 的 `IMacroEngineProbe` / `IMacroPlayback` | `TestMacrosViewNeverWritesOnCategorySwitch` 12 条，用内存替身真的跑一遍 |
| TD-07 | 注释更正 + 把 `[观测]` 升成真断言（`CTRL + C` 必须失败，失败段是 `+`） | `SelfTest.Macros` 内 1 条 |

### TD-06 为什么值得单独说一句

这条原来的结论是"**测不了**"。真正的原因不是"没法测"，而是**宿主依赖太宽**：
`MacrosView` 要 `Initialize(AppHost)`，而 `AppHost` 构造会起钩子、读设置、连 Qbar。
把它收窄成 9 个成员的接口之后，两条一直"只能靠代码结构保证"的铁律立刻变成断言。

**教训**：「测不了」本身是一个可以修的结构缺陷，不是一个可以接受的现状。

## 二、TD-02 还剩一半 — ✅ **v1.9.33 已关闭**

这里的原话是：`QbarExpandWindow.QueryBox` 与右边「刷新」按钮是**一个视觉组合**，
"套 `Density=Compact` 会把这一行压扁"。

**那句话是错的。** `Density=Compact` 就是 40 高 / 15 字号 —— 与本窗手写的那一行
逐字相同（`SearchField.xaml.cs` 的常量取自 Qbar 这一行本身，注释里也写着）。
所以 v1.9.33 只是把这行换成 `<controls:SearchField Density="Compact">` 就完了：
高度不变、外观只多不少。

**顺手修掉的那个真实缺陷**（比外观值钱）：构造里 `QueryBox.Text = query` 会触发
XAML 上的 `TextChanged` → 起 160ms 防抖；紧接着 `Loaded` 又立刻 `RunQuery()`。
于是从 Qbar 带着过滤串展开时，开窗瞬间跑一次全盘搜索（seq=1），160ms 后又跑一次
一模一样的（seq=2），第一次的结果被 `seq == _seq` 丢掉 —— 白烧一次最贵的路径。
改用 `SearchField.SearchText` 之后，程序化赋值走 `_syncing` 卫兵、**不发**
`SearchChanged`，防抖不会启动，双查询自动消失。
断言见 `SelfTest.QbarExpand.TestQbarExpandQueryField` 第 4 条（旧代码上必红）。

**教训**：判断"这条债能不能修"时，要对着**常量的定义**核一遍，
而不是对着这个控件在别处的默认形态。`Normal` 不是 `SearchField` 的唯一形态。

## 三、本轮新增的三处结构收口（不在原 TD 清单里）

原清单第 3/4 条（`ScreenGeometry` 单一真值、`WheelVerdict` 纯函数化）
和"vblank 对齐的帧节拍"这三项在本轮一起做完了：

### 1. `Core/Scroll/FrameClock.cs` — 帧节拍相位

原来：起手时 `_nextFrameTick = now + interval`，`now` 是"用户滚了第一格"那一刻，
与显示器垂直同步毫无关系 → 每帧落在 vblank 之后的随机相位上。60Hz 上能踩上一半，
144Hz 的帧窗只有 7ms，台阶感就浮出来了 —— 这才是"高刷屏反而更不平滑"的机制。

现在：每段动画的**第一个 Tick** 观测一次 `DwmFlush` 相位（不在钩子线程上做），
之后所有帧都按它取同余。拿不到合成器（远程桌面 / 无 DWM / dll 缺失）退回自由跑 ——
相位错了顶多慢半拍，而没有相位就停掉平滑滚动才是真的坏。

顺带把两条从没被断言过的判据变成纯函数：
`GetDeviceCaps(VREFRESH)` 的 `0`/`1` 是**哨兵值**（以前 `refresh=1` 会算出 1000ms 一帧，
动画等于停了）；`IntervalForHz` 的 6..16ms 双端 clamp（下限是经典控件 `delta/120`
整数除法的存活线，上限是刷新率）。

### 2. `Core/Scroll/WheelVerdict.cs` — 判定梯子

`OnWheel` 原有 15 条 `return Pass(...)` 散在 150 行里。其中至少 5 条顺序是**承重**的，
而这一点只写在注释里。抽成三段纯函数之后：

- **顺序**变成断言（"注入熔断必须先于吞"、"回声冷却必须先于绑定"、
  "System32 必须先于经典控件"…共 10 条）；
- **计数归属**变成断言（`ZeroDelta` 不记账、`InjectionBlocked` 与 `SendingMuted` 同桶、
  三个规则类分支都记 `Rule` 桶…）；
- 三段的划分（不读设置 / 读设置 / 要目标窗口）由函数签名表达，重排会编译不过。

### 3. `UI/MonitorGeometry.cs` — 屏幕几何单一真值

"指针在哪台屏 / 这台屏的矩形 / 这台屏的 DPI"原来有**两份独立实现**：
`GestureService.RectAt` 走 `MonitorFromPoint`，`GestureOverlayHost.ProbeMonitors`
走 `EnumDisplayMonitors` 回调。两份各自都对，只是没有对账 —— TD-08 那个 P0
（双屏上角落手势一次都不触发）就是这个形状的产物。

现在三处共用一处真值，`MonitorEnumProc` / `EnumDisplayMonitors` 的**声明也跟着实现搬**
（声明在 A、实现在 B 是另一种两份真值）。

⚠ 命名注意：`InputPlus.Core.Macro.ScreenGeometry` 是一个**已存在**的
`readonly record struct`（虚拟桌面几何，宏坐标换算用）。所以这个类是
`MonitorGeometry` —— 它回答的是"哪台显示器"，不是"虚拟桌面多大"。
两者的区别正是 TD-08 混淆的那一处。

## 四、仍然欠着的（下一轮）

| 条目 | 为什么这一轮不动 |
|---|---|
| TD-12 另一半（`IHookBackend` 三实现拆分） | ✅ **v1.9.32 已做** —— 拆的时候自己踩出一个 P0（泵读错代次账本），同一版修掉 |
| `QbarIndex.cs`(6085) / `GestureService.cs`(5720) 拆 partial | 纯结构改动，零用户可见收益，但 diff 覆盖整个文件。必须**单独一轮、不动别的**才能二分 |
| `ipglass` 拆 `Duplicator`/`Presenter` | ✅ **v1.9.31 已做**（commit `e0595f5`）—— 14 个导出符号逐名比对 IDENTICAL，`cargo test` 6/6 |
| AltSnap 三件（`Transparency` / 滚轮动作族 / `SnapGap`） | 都会改"拖动别的应用窗口"的路径。`SetLayeredWindowAttributes` 的声明在，但**从未用过**；一旦漏还原不透明度，用户窗口会永久半透明（v1.9.27 已经出过一次 `--reset-opacity` 救场） |
| `MenuCommand`（一个手势挂 N×M 命令网格） | 新窗口 + 新设置模型 + 新执行路径，是这轮清单里最大的一块，不适合塞在收口批里 |
| 索引「最近变更」视图 / 手势录制实时匹配预览 / Qbar 每显示器磨砂参数 | 都是纯功能新增，互不依赖，可以并行排 |

## 五、验证

```
dotnet build src/InputPlus/InputPlus.csproj -c Release
  → 0 警告 0 错误

InputPlus.exe --selftest（不带 INPUTPLUS_DATA，自建一次性数据目录）
  → ==== 通过 10290 项，失败 0 项 ====
     v1.9.30 基线：10120 项通过 / 0 失败
     净增 170 条，0 条丢失

cargo test（src/iphook）
  → 13 passed / 0 failed
```

⚠ **自检不是幂等的**：如果 `INPUTPLUS_DATA` 指向一个用过的目录，
`演练B1-crash` / `演练B2` 这 9 条会因为拿到上次留下的 vault 状态而失败。
这不是回归 —— 换一次性目录即全绿。要么让这两组自己清理，要么在文档里写清
"跑自检别复用数据目录"。

⚠ **断言总数本身也不是幂等的**：`--selftest` 里有一组「设置主文件损坏时从 .bak 回落」
（7 条），只有在数据目录里已有 `.bak` 时才会跑到。所以跨目录比"10299 vs 10292"
没有意义 —— **要比就比断言名字集合**（`sed -n 's/^  \[\(PASS\|FAIL\)\] //p'` 后 diff），
数数只是看有没有突然塌掉。

---

## 六、v1.9.32 销账记录（TD-12 另一半）

### 拆了什么

`KeyboardHook` 2157 → **1612 行**。十条共享生命周期字段（`_nativeMode` / `_running` /
`_threadId` / `_hook` / `_thread` / `_nativePump` / `_ownsNative` / `_pumpGen` /
`_runGen` / `_uiThreadMode`）全部消失，改成三条拓扑各一个类：

| 文件 | 行数 | 是什么 |
|---|---|---|
| `Core/Input/IHookBackend.cs` | 137 | 拓扑契约 + 宿主契约（11 个出口） |
| `Backends/HookBackendInterop.cs` | 116 | 三条拓扑唯一一份消息泵 / Win32 出口 |
| `Backends/HookRunGeneration.cs` | 55 | 每个 backend 一份代次账本 |
| `Backends/HookBackendBase.cs` | 166 | 共用层：自己那份 `Hook/Tid/Running/Carrier` + 泵 + 就地重装 |
| `Backends/NativeBackend.cs` | 470 | 拓扑① 原生 iphook + 鼠标专用线程 |
| `Backends/ManagedThreadBackend.cs` | 163 | 拓扑② 托管专用线程（必须永远可用） |
| `Backends/UiThreadBackend.cs` | 76 | 拓扑③ `CLP_HOOK_UI_THREAD` |

公共 API 一个字没变。`IHookBackendHost` 由 `KeyboardHook` **显式实现**（不含协变，
`HotkeyEngine Engine` 那类不会自动满足 `IMacroEngineProbe`）。

### 拆出来的 P0：泵读错了代次账本

`HookBackendBase.PumpMessages` 硬读 base 的 `Gen`。但 `NativeBackend` 的鼠标钩子线程
用的是它自己的 `_mouseGen`，而原生模式从不推进 base 的 `Gen` → `Gen.Current` 恒为 0 →
`Gen.IsCurrent(1)` 永远 false → **泵第一圈就退出 → 线程收尾把自己刚装的鼠标钩子卸掉**。

默认路径（原生）上等于手势 / 拖拽 / 平滑滚动全哑，而 `HookInstalled` 一度还报绿。
自检表现为一条 FAIL：「鼠标钩子安装成功」，且 `--only=Hook` 可最小复现（确定性，不是竞态）。

修法：`PumpMessages(HookRunGeneration gen, int myGen)` 重载，判据跟着线程走。
**不是**把 `_mouseGen` 改成 `Gen` —— 那会让"鼠标线程另起一代"这件事消失，
`EnsureMouseThread` 补线程时的代次判据跟着失效。

### 教训（这一条比代码值钱）

拆分本身是对的（共享状态确实消掉了），但**判据不能跟着代码搬家就换个主语**。
`Gen.IsCurrent(myGen)` 在搬之前是对的 —— 同一个类、同一个账本；搬到共用层之后
"myGen 是谁的"这个问题被丢掉了，而编译器一个字都不会提醒。

同样的形状在这个项目里出现过三次：原生 vs 托管、旧代 vs 新代、
虚拟桌面外接矩形 vs 单显示器矩形。**两条各自正确的路径之间的空白**。

### 验证

```
dotnet build src/InputPlus/InputPlus.csproj -c Release
  → 0 警告 0 错误

InputPlus.exe --selftest --only=Hook      （新一次性目录）
  → 101 项通过 / 0 失败   （修复前：FAIL「鼠标钩子安装成功」）

InputPlus.exe --selftest                  （新一次性目录，连跑两次）
  → 10292 项通过 / 0 失败 / 1 项按设计跳过（可重复）
    与 v1.9.31 最强日志的 10299 条断言**逐名 diff**：
      只在旧日志里有的 7 条 = 「主文件损坏时从 .bak 回落」那组（依赖数据目录已有 .bak）
      只在新日志里有的 0 条 → 无丢失
```
