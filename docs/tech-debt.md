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

## TD-01 `ActionPickerWindow` 是死代码（P2）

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

## TD-02 两处手拼搜索框（P1）

一致性守卫（`SelfTest.SearchPanel.TestUnifiedSearchBoxes`）要求"名字带 Query/Search 的
`TextBox` 必须是 `SearchField`"，白名单里只留了两条，各有不统一的硬理由：

| 位置 | 为什么不换 |
|---|---|
| `FileDialogBarWindow.QueryBox` | 文件对话框上方的**覆盖条**，配色源是 `Brush.Overlay*`、尺寸与页面不同源。统一要连带改主题层 |
| `QbarExpandWindow.QueryBox` | Qbar「文件搜索」浮窗（1120×720）里那一行：`MinHeight=40` / `FontSize=15` 跟随 Qbar 的密度，且与右边「刷新」按钮是一个视觉组合。套 34px 的 `SearchField` 会把这一行压扁，还要改外观色源 |

**代价**：这两处没有"先选分类再搜索"，与软件里其它搜索框的行为不一致。
**怎么修**：各自单独排期，先做主题层的"密集体 SearchField"变体（一个 `Density` 附加属性），
两处再换上；换完把白名单对应行删掉，守卫会自动收紧。

---

## TD-03 按键映射页顶部搜索**不跟分类下拉联动**（P1）

`KeysView.BindingSearchBox` 搜的是**全部分类**，与下面的 `CategoryBox` 各管各的。
即：选着「窗口功能」，在顶部搜「贴左」，仍会把「文本编辑」的贴左搜出来。

**为什么没修**：这是**另一个需求**（用户本次的诉求只覆盖"宏动作面板"和"Ctrl+K"两处），
而且两种语义都说得通（"我在这一页里找东西" vs "我在这一类里找东西"），
改之前得先问用的人想按哪个来。

**怎么修**：`KeysView.Search.cs` 的过滤处把 `ActionCatalog.Matches(item, category, keyword)`
接上顶部搜索，分类取值来自 `CategoryBox` 的选中 Tag（同样是原文）。
注意**必须**保住"搜到了但被分类挡住"的那条可见性提示，否则用户会以为搜索坏了。

---

## TD-04 宏动作搜索框是**瞬态筛词**（P2，属有意取舍）

改动作 / 改参数后 `RefreshSteps(keepSelection: true)` → `BindStepEditor()` →
`ActionSearchBox.SearchText = ""`，**筛词会被清空**。

**为什么这么定**：重建列表时若带着旧词，用户改完参数回来会发现下拉里只剩一条
（或者干脆是空的，因为词只匹配上一个动作），看起来像"功能没了"。
清空至少是"回到这一类全部"，可控。

**代价**：想"筛着词连改几个步骤"就要重打一遍词。
**怎么修**：改成按 step 记忆筛词（`Dictionary<int, string>`，步骤删除时同步清理），
在 `BindStepEditor` 里回填而不是清空。做之前先确认这不是用户嫌"筛词粘着不走"的原因。

---

## TD-05 分类的"全部分类"出口只存在于宏动作面板（P2）

宏动作面板的分类下拉第 0 项是「全部分类」（`ActionCatalog.AllCategories` = 空串），
默认选中它 —— 因为步骤里的 `ActionId` 可能是任意分类的历史值，默认"全部"才能无痛回填。

按键映射页（`KeysView`）**没有**这个出口，默认选中「基础」。两页的默认值因此不一致。

**为什么没修**：改按键映射页的默认值会改变"新建绑定时的默认功能范围"，
属于交互变更而不是统一化，风险比收益大。

**怎么修**：如果确认要统一，给 `KeysView.BuildCategoryBox` 也插第 0 项「全部分类」，
并把 `BuildActionBox` 的默认分类从「基础」改成它；同时补一条"新建绑定后
`ActionId` 不为第一条可见动作"的断言。

---

## TD-06 宏动作面板的"不写配置"链路，自检只能覆盖一半（P1）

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

## TD-07 `CustomKeyRunner` 的注释说"空格无所谓"，实现里空格是段分隔符（P1）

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

## TD-08 混合 DPI 下 `GestureOverlayWindow` 只有一个缩放比（P0）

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

---

## TD-09 `ipglass` 的 D3D11 设备丢失之后**不会重建**（P1）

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

---

## TD-10 索引没有「按前缀删除」，目录改名/删除会留下整棵脏子树（P1）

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

---

## TD-11 `TryTextAsKeys` 部分落地时，`Text()` 会把已打出的前缀**再打一遍**（P1）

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

---

## TD-12 三套钩子拓扑共用一套生命周期字段（P1）

**现象**：`Core/Input/KeyboardHook.cs` 一个类里跑三种互斥的钩子拓扑
（原生 `iphook.dll` / 托管专用线程 / `CLP_HOOK_UI_THREAD` 界面线程实验路），
它们共用 `_running` / `_threadId` / `_hook` / `_mouseHook` 四个字段。
本轮给"线程代次"（`_runGen` + `ShouldClearLifecycle`）与"泵代次"
（`_pumpGen`）各加了一道闸，把"旧线程收尾打死新一代"这个 P0 堵住了，
但**根因是字段共享**：任何一处新写的 `_running = ...` 仍然可能跨拓扑生效。

**为什么没修**：拆 `IHookBackend` 要动 `Start()` / `Stop()` / `RearmHooks()` /
看门狗 / `NativePumpOnce` 与 8 处自检桩，属于纯结构改动，
一旦动错就是"钩子彻底装不上"——比现在这个"有条件才错"的状态更糟。

**怎么修**：
1. 抽出 `IHookBackend { bool Install(); void Uninstall(); bool IsAlive; uint ThreadId; }`，
   三个实现（`NativeBackend` / `ManagedThreadBackend` / `UiThreadBackend`）；
2. `KeyboardHook` 只留"选一个 backend + 转发"和鼠标钩子；
3. `SwallowTable` 收成一个对象（`Push` 之后调 `AssertMatchesNative()` 断言三份副本一致）；
4. 自检：`--only=HookHygiene` 加"换 backend 之后 `IsAlive` 与 `ThreadId` 语义不变"。


