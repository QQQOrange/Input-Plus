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

