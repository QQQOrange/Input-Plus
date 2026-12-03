# Input Plus 界面一致性审查（2026-12-03）

- 审查范围：`src/InputPlus/Theme/*.xaml`（Light 108 行 / Dark 120 行 / Controls 1290 行）、`UI/Views/*.xaml`（16 个）、`UI/Windows/*.xaml`（约 30 个）
- 方法：以主题文件里的令牌为"应有标准"，逐项比对视图层实际写法；统计用 `grep` 全量计数，不做抽样
- 说明：本文只给**位置 + 影响 + 建议**，不改代码。每条的"位置"都是可点开的文件:行号

---

## 零、结论摘要

共发现 **23 处**不一致，按对用户体验的影响排序：

| 级别 | 问题 | 位置 | 影响面 |
|---|---|---|---|
| **P0** | 键盘焦点在开关/复选/单选/下拉项上完全不可见 | `Controls.xaml` 386/465/905/946 等 10 处 `FocusVisualStyle={x:Null}` | 键盘用户不知道空格键会切换哪个开关；输入类工具的核心用户群 |
| **P0** | 同一功能三个名字：Qbar / 搜索面板 / Qbar 面板 | `QbarSettingsView.xaml`、`SettingsView.xaml` 多处文案 | 用户不知道"打开搜索面板"是不是"打开 Qbar" |
| **P1** | 字号有 20 个取值、没有任何一处用 `Size.*` 令牌 | `Size.Text` / `Size.Small` 在 Views 层使用次数 **0** | 界面"看着有点乱"但说不出哪乱；改版要逐处改 |
| **P1** | 图标字体 74 处字面量、4 种回退栈 | 全仓 XAML | 老系统上个别图标变成方框；换图标库要改 74 处 |
| **P1** | 四种蓝：`#2B6CF6` / `#5B93FF` / `#3F7EFF` / `#58A6FF` | `Light.xaml`/`Dark.xaml` 的 Toggle/GestureLabel 画刷 | "主色"到底是哪个说不清；换主题色时四处要改 |
| **P1** | 圆角 6 / 8 / 12 / 16 四档并用，主面板 8、卡片 12 | `QbarWindow.xaml:4,16`、`RecordingHudWindow.xaml:20` | 面板与卡片"不是一套东西"的观感 |
| **P1** | 阴影 6 种模糊半径、3 种不透明度 | 4 个窗口的 `DropShadowEffect` | 浮层的"高度感"不一致 |
| **P2** | 三种标题栏高度 46 / 48 / 56 | 4 个窗口的 `WindowChrome` | 多窗口切换时标题区跳动 |
| **P2** | 页面标题 26 / 17 / 16 三种字号 | `OnboardingWindow`(=H1) vs 其它窗口字面量 | 层级感不统一 |
| **P2** | 间距 4/6/8/10/12 五种纵向节奏混用 | 全仓 `Margin` 统计 | 列表密度不齐 |

---

## 一、配色与主题

### 1.1 令牌体系本身是健康的（先说好的）

`Light.xaml` 与 `Dark.xaml` 的 **74 个键完全一一对应**（脚本比对：两边都无缺失）。这意味着主题切换不会出现"某个画刷没定义、退回黑色"的经典事故。这一层不用动。

### 1.2 问题：四种"主色蓝"并存

| 值 | 键 | 位置 |
|---|---|---|
| `#2B6CF6` | `Color.Accent`（浅色） | `Light.xaml:15` |
| `#5B93FF` | 深色主题的强调色（写死在画刷里） | `Dark.xaml` 的 `Brush.QbarRowSelected` / `OverlayBorderAccent` |
| `#3F7EFF` | `Brush.ToggleOn` | `Light.xaml:53`、`Dark.xaml` 同名 |
| `#58A6FF` | `Brush.GestureLabelBorder` | 两个主题都是这个值 |

**影响**：开关打开是"一种蓝"、选中行是"另一种蓝"、手势名称框描边是"第三种蓝"。单看每一处都合理，放在同一屏（设置页）就是"配色没统一"。而且换主色时，`QbarRowSelected` 里写死的 `#1F2B6CF6` 不会跟着变。

**建议**
1. 定 3 个语义色并让其它值派生：`Accent`（主操作）/ `AccentStrong`（开关、进度）/ `AccentOverlay`（浮层上的强调）。
2. 把 `QbarRowSelected` 改成 `Color="#1F{Accent}"` 这种写法在 XAML 里做不到 —— 改为在 `ThemeManager` 里按 `Color.Accent` 计算一次选中底色（代码里已有 `ThemeManager.cs`，加一个派生画刷即可）。
3. `GestureLabelBorder #9958A6FF` 与主色无关，属于"记号笔"语义，建议明确命名成 `Color.Marker`，不要叫 Accent 系列。

### 1.3 问题：28 个画刷直接写死 hex（每个主题）

`Light.xaml` / `Dark.xaml` 各有 28 个 `SolidColorBrush` 不引用 `Color.*`，而是直接写 hex。
其中一部分是**必须**的（带 alpha 的叠加色，例如 `#F7FFFFFF`、`#0F000000`），另一部分是**本可以引用**的（`#2B6CF6`、`#161A23`）。

**影响**：改了 `Color.Accent`，`Brush.QbarRowSelected`、`Brush.OverlayBorderAccent`、`Brush.OverlayAccent` 仍是旧色 —— "换主题色只换了一半"。

**建议**：把"纯色"的画刷改成 `Color="{DynamicResource Color.X}"`；只保留带 alpha 的叠加色写 hex，并在文件头加一句"以下为叠加层专用，不随主色变"。

### 1.4 问题：对比度已知压线

`QbarSettingsView.xaml:85` 的注释自己写着：日间 `Accent(#2B6CF6)` 落在 `AccentSoft(#E8F0FF)` 上只有约 **4.0:1**，低于 WCAG AA 对小字号正文的 4.5:1。

**影响**：选中态里的次要文字（12px 左右）在浅色主题下偏淡，长时间看会觉得"糊"。

**建议**：把 `Brush.OverlayAccentText`（浮层上的强调文字）在浅色下改成 `#1F5BE0`（AccentHover，约 5.2:1），底色不变。这是纯取值改动，不动结构。

---

## 二、字体与字号层级

### 2.1 现状：令牌有，但基本没用

`Controls.xaml` 定义了完整的排版样式：

| 样式 | 字号 | 用途 |
|---|---|---|
| `Text.Body` | `Size.Text` = **13.5** | 正文 |
| `Text.Secondary` | 13.5 + 次色 | 说明 |
| `Text.Tertiary` | `Size.Small` = **12** + 三级色 | 辅助 |
| `Text.H1` | **26** SemiBold | 页面标题 |
| `Text.H2` | **17** SemiBold | 区块标题 |
| `Text.H3` | **14** SemiBold | 小标题 |

但全仓 XAML 里 **`{DynamicResource Size.*}` 使用次数 = 0**，`FontSize=` 字面量却有 **20 种取值**：

```
12×58  11×48  15×37  11.5×35  13×25  14×19  12.5×16  10.5×11  9×7
16×6   13.5×6  17×5  30×4  24×4  10×4  26×2  20×2  22×1  21×1  18×1
```

最密集的三个文件：`QbarWindow.xaml`（23 处）、`FileDialogBarWindow.xaml`（22 处）、`GesturesView.xaml`（20 处）。

**影响**
- `11` / `11.5` / `12` / `12.5` / `13` / `13.5` 六个值只差 0.5–1px，在高 DPI 下肉眼几乎分不出，但会让行高、基线、控件高度全部对不齐 —— 这是"说不上哪里乱"的典型来源；
- 换字体或整体调大 1px 时，要改几十处；
- 同一层级的标题，`OnboardingWindow` 用 `Text.H1`(26)，`ActionPickerWindow:25`、`SubLayerEditorWindow:19`、`AppDialog:39` 却写 `FontSize="17"`（正好等于 H2，但没用样式），`KeyCaptureWindow:19` 用 16 —— **四个窗口三个值**。

**建议（可执行的收敛路径）**
1. 先定 6 档，写进 `Controls.xaml` 作为唯一来源：

   | 令牌 | 值 | 用途 |
   |---|---|---|
   | `Size.Display` | 26 | 引导页大标题（= 现 H1） |
   | `Size.Title` | 17 | 窗口/区块标题（= 现 H2） |
   | `Size.Body` | 13.5 | 正文（保持） |
   | `Size.BodySmall` | 12 | 次要说明（= 现 Small） |
   | `Size.Caption` | 11 | 标签、键帽、角标 |
   | `Size.Numeric` | 15 | Qbar 输入框级别的强调数字 |

2. 把 `11.5 / 12.5 / 13 / 10.5 / 9` 归并到最近的档（11.5→11 或 12、10.5→11、9→10）。
3. 视图层禁止直接写 `FontSize`，改 `Style="{StaticResource Text.Body}"`；确实要特例的，在样式里加具名变体而不是就地写数字。
4. 四个窗口标题统一用 `Text.H2`（若确认 H2=17 就是"窗口标题"的档）。

> 注意：第 2 步会改变实际视觉（0.5–1px），建议按页面分批做，每批用 `--render` 出图对比。

### 2.2 字体族

- `Font.Ui = Microsoft YaHei UI, Segoe UI Variable Text, Segoe UI`（`Controls.xaml:5`）—— 合理的回退链；
- 但 `QbarSettingsView.xaml` 里还有一处直接写 `Microsoft YaHei UI, Microsoft YaHei, Segoe UI`（多一个 `Microsoft YaHei` 回退），`MainWindow` 另有一处注释提到字体但用的是令牌；
- 等宽：`Font.Mono` 用 4 次，另有 `Consolas`（1 处）、`Consolas, Cascadia Mono`（1 处）两处字面量。

**影响**：极小（回退链最终落到同一个字体），但属于"同一件事三种写法"。

**建议**：统一走 `{DynamicResource Font.Ui}` / `{DynamicResource Font.Mono}`，删掉两处字面量。

---

## 三、间距与布局

### 3.1 现状：五种纵向节奏

`Margin` 统计（Top 10）：

```
8,0,0,0 ×105      0,3,0,0 ×97     0,10,0,0 ×71    0,6,0,0 ×67
0,8,0,0 ×65       6,0,0,0 ×61     0,4,0,0 ×54    0,8,16,8 ×50
0,12,0,0 ×47      0,0,8,0 ×42
```

纵向间距同时存在 **3 / 4 / 6 / 8 / 10 / 12** 六种。其中 8 和 10 是最主要的两种"区块间距"，但两者混用且没有语义区分（同一页里既有 8 也有 10）。

**影响**：设置页滚动时，标题与内容的距离忽紧忽松；列表行之间 6 与 8 交替会让"分组"关系看不出来。

**建议**
1. 定 4 的倍数：`Space.1=4`、`Space.2=8`、`Space.3=12`、`Space.4=16`、`Space.5=24`。
2. 明确语义：**组内 8、组间 16、页边距 24**。把 `0,10,0,0`(71 处) 与 `0,12,0,0`(47 处) 归并到"组间 12 或 16"其中一档。
3. 引入 `Style` 而不是 `Margin`：例如 `Text.SectionTitle` 自带 `Margin="0,16,0,8"`，视图里不再写间距 —— 这是比"统一数字"更彻底的做法（改一处，全站一致）。

### 3.2 布局：主窗口与浮层的固定尺寸

| 窗口 | 尺寸 | 约束 | 位置 |
|---|---|---|---|
| MainWindow | 1240×800 | Min 980×620 | `MainWindow.xaml:6-7` |
| Qbar | 宽 760，高随内容 | 无 MinWidth | `QbarWindow.xaml:2` |
| 文件对话框浮层 | 720×44 | 无 | `FileDialogBarWindow.xaml:7-8` |
| 手势菜单 | 980×680 | Min 780×480 | `GestureMenusWindow.xaml:6` |

**影响**：1366×768 的老笔记本在 125% 缩放下，1240 DIP 已经超出可用宽度（1366/1.25≈1093 DIP），主窗口一打开就是"最大化或裁切"；Qbar 固定 760 在 1024 宽屏上占 3/4 屏。

**建议**：`MainWindow` 加 `MaxWidth="{x:Static SystemParameters.WorkArea.Width}"` 不现实（WPF 无此绑定），改为启动时按当前工作区把初始尺寸夹到 90%（代码里 `MainWindow.xaml.cs` 已有尺寸恢复逻辑，加一次 clamp 即可）；Qbar 宽度改成 `Min(760, 工作区宽 - 48)`。

---

## 四、组件样式与交互状态

### 4.1 覆盖情况（统计）

| 状态 | `Controls.xaml` 中出现次数 | 评价 |
|---|---|---|
| `IsMouseOver` | 19 | 覆盖良好 |
| `IsEnabled` | 9 | 覆盖良好（按钮有 0.45 透明） |
| `IsPressed` | 3 | 只有按钮/主按钮有按压反馈 |
| `IsKeyboardFocusWithin` | 2 | 仅 `TextBox.Base`、`ComboBox.Base` |

### 4.2 P0：10 个控件把焦点视觉关掉且没有自绘替代

`FocusVisualStyle="{x:Null}"` 出现在：

| 行 | 样式 | 键盘可达性 | 影响 |
|---|---|---|---|
| 387 | `ComboBoxItem` | 方向键选择 | 无焦点框（但有选中高亮，可接受） |
| **466** | `ToggleSwitch` | **空格切换** | **看不到焦点在哪个开关上** |
| 574 | `NavItem` | 方向键 + 选中态 | 可接受 |
| 599 | `RowItem` | 同上 | 可接受 |
| 656 | `RowItem.Grid` | 同上 | 可接受 |
| 796 | `QbarRow` | 上下键即选中 | 可接受 |
| 833 / 863 | `DataGridRow` / `DataGridCell` | 方向键选择 | 可接受（有选中态） |
| **906** | `CheckBox.Text` | **空格切换** | **看不到焦点** |
| **947** | `RadioButton`（隐式） | **方向键切换** | **看不到焦点** |

**影响（P0）**：这是一个**键盘工具**，用户很可能全程不碰鼠标。在设置页里用 Tab 导航到一排开关时，屏幕上没有任何"我现在在哪个开关上"的提示，按空格会改错设置。列表行有选中态兜底，开关/复选/单选没有。

**建议**：给这三类补自绘焦点态（不要恢复 WPF 默认虚线框，那个在深色主题下几乎是黑的）：

```xml
<!-- ToggleSwitch / CheckBox.Text / RadioButton 的 ControlTemplate.Triggers 里加： -->
<Trigger Property="IsKeyboardFocused" Value="True">
    <Setter TargetName="Track" Property="BorderBrush" Value="{DynamicResource Brush.Accent}" />
    <Setter TargetName="Track" Property="BorderThickness" Value="2" />
</Trigger>
```

或用统一的 `Focus.Ring`（`Controls.xaml:114` 已有）套一层 `Border`。注意：`FocusVisualStyle` 对自定义模板无效是 WPF 的已知行为，必须在模板里加触发器，**这一点代码注释里已经踩过**（`Controls.xaml:111` 的注释）。

### 4.3 P2：按压反馈只有按钮有

`IsPressed` 仅 3 处。卡片、列表行、Chip 点击时没有"按下"的瞬时反馈，只有 hover。

**影响**：点击后到界面变化之间（例如 Qbar 要查一次索引）会有"点了没反应"的错觉。

**建议**：给 `QbarRow`、`RowItem`、`Chip` 加 `IsPressed → Opacity 0.9` 或 `ScaleTransform 0.99`（后者更"现代"，但要注意 WPF 的 `RenderTransformOrigin`）。

### 4.4 P2：按钮有 5 种变体，缺少使用规则

`Button.Base` / `Primary` / `Ghost` / `Brand` / `BrandGhost` / `Danger` / `Icon` —— 7 个样式，其中 `Primary` 与 `Brand` 视觉上都是"实心主按钮"（一个用 `Accent` 纯色，一个用渐变）。

**影响**：同一个页面上出现两个"最重要按钮"，用户不知道哪个是主操作。

**建议**：明确"每屏最多一个 Primary"；`Brand` 只用于品牌区/引导页，普通对话框一律 `Primary`。在 `Controls.xaml` 的样式注释里写死这条规则，避免下一个人随手选。

---

## 五、图标风格

### 5.1 现状：图标字体 74 处字面量、4 种回退栈

| 写法 | 次数 | 风险 |
|---|---|---|
| `Segoe Fluent Icons, Segoe MDL2 Assets` | 71 | 正常 |
| `Segoe Fluent Icons, Segoe MDL2 Assets, Segoe UI Symbol` | 1 | 多一层回退 |
| `Segoe MDL2 Assets` | 1 | **Win11 上部分新图标缺字**，会显示方框 |
| `Segoe UI Symbol` | 1 | 与其它图标不同粗细/基线 |

另外 `Font.Icon` 这类令牌**不存在**（`{DynamicResource Font.Icon}` 使用次数 0）。

**影响**
- 同一排图标里，来自 MDL2 的与来自 Fluent 的字重不同，看起来"一个粗一个细"；
- Win10 上没有 Fluent Icons，全部回退到 MDL2，个别新图标（如 `\uE8B7` 系列）会变方框；
- 想换图标集（比如统一换成 PNG/SVG）时，要改 74 处。

**建议**
1. 加令牌：`<FontFamily x:Key="Font.Icon">Segoe Fluent Icons, Segoe MDL2 Assets</FontFamily>`，74 处全部替换（纯机械替换，可用 `sed`）。
2. 那 3 处异类（MDL2 only / Symbol）单独确认：如果是有意的（某个字符只有那个字体有），在注释里写明；否则一并归到令牌。
3. 长期：像 `engine-icons/*.png` 那样把"品牌/功能图标"做成资源，字体图标只留"操作类"（关闭、展开、勾选）—— 字体图标在不同 Windows 版本上的渲染差异是系统性风险。

### 5.2 品牌图标与功能图标是两套（这是对的）

`Assets/app.png` 只出现在 `MainWindow:49`、`AboutView:47`、`OnboardingWindow:32`，与 `Segoe` 图标不混用。保持现状即可。

---

## 六、圆角与阴影

### 6.1 圆角：令牌齐全，但有 8 处绕开

令牌：`Radius.All/Top/Bottom/Left = 12`、`Radius.Button = 12`、`Radius.Chip = 6`、`Radius.Pill = 999`；全仓 **165 处**用令牌（纪律不错）。

绕开的 8 处：

| 位置 | 值 | 说明 |
|---|---|---|
| `QbarWindow.xaml:4` | `8` | 主面板外框 |
| `QbarWindow.xaml:16` | `8` | 面板内底色层（必须与外框一致，否则露边） |
| `RecordingHudWindow.xaml:20` | `16` | 录制提示条 |
| 其余 5 处 | `0` / `9` | 直角分隔线、圆形旋钮（9 = 18px 的一半，合理） |

**影响**：主面板 8、卡片 12、录制条 16 —— 三个"容器"三种圆角，同一套 UI 里像三个产品。Qbar 面板是用户最常看到的表面，它的 8 与设置页卡片的 12 直接相邻（Qbar 里也会出现卡片风格的行），差异最明显。

**建议**：把"面板级"统一到 12（与卡片一致）；如果要保留"面板更方"的设计意图，就把 `Radius` 令牌改成分级：`Radius.Panel=8`、`Radius.Card=12`、`Radius.Control=6`，并在文档里写清"哪一级用哪个"。**不要**留着 8 不解释。

### 6.2 阴影：6 种模糊、3 种不透明度

| 位置 | BlurRadius | Opacity |
|---|---|---|
| `HotstringView.xaml:518` | 18 | 0.32 |
| `FileDialogBarWindow.xaml:135` | 16 | 0.38 |
| `OsdCard.xaml:24` | 14 | 0.24 |
| 其它 3 处 | 8 / 20 / 26 | — |

而 `Controls.xaml:85` 明确写着"卡片刻意不用 `DropShadowEffect`（占内存、字发虚）"。

**影响**：三个浮层（浮条/OSD/提示）的"离屏幕高度"不一样，切换时会有"哪个更靠前"的错乱感。

**建议**
1. 定 3 档阴影令牌：`Shadow.Menu`（Blur 16 / Opacity 0.32 / Depth 2）、`Shadow.Hud`（Blur 14 / 0.24 / Depth 0）、`Shadow.Pop`（Blur 20 / 0.36 / Depth 4），写成 `<DropShadowEffect x:Key="...">` 资源。
2. 注意：`DropShadowEffect` 是**共享实例**会报"Freezable 已冻结/正在使用"错误，需 `x:Shared="False"`。
3. 只在"浮在其它窗口之上"的表面用；页面内卡片继续走描边（现有约定是对的）。

---

## 七、文案语气与术语

### 7.1 P0：同一功能三个名字

| 叫法 | 出现 | 例子 |
|---|---|---|
| `Qbar` | 154 个文件 | "打开 Qbar"、"Qbar 面板" |
| `搜索面板` | 146 个文件 | "Q 打开搜索面板" |
| `Qbar 面板` | 少量 | 设置页分区标题 |

**影响**：设置页里"Qbar"与"搜索面板"混着出现，新用户会以为是两个功能；而"Q 打开搜索面板"这句里，Q 打开的其实就是 Qbar —— 一句话里两个名字。

**建议**：定一个**产品名 + 通用名**的组合规则：
- 产品名首次出现用 `Qbar`，之后统一 `Qbar`；
- 需要解释时写 `Qbar（搜索面板）`，**只在一处**（引导页/设置首页）出现；
- 其余全部改成 `Qbar`。这一条建议用脚本做：把用户可见文案里的"搜索面板"批量替换为"Qbar"，然后人工复核 5–6 条语感不顺的。

### 7.2 P1："浮条" vs "浮层"

`QbarSettingsView.xaml:1144` 的用户可见说明写的是"拖动时**浮条**只挪位置"，而设置页其它地方、文档、日志都叫"**浮层**"。

**影响**：小，但会让人怀疑"浮条"是不是另一个东西（历史上确实有过"浮条"这个旧名）。

**建议**：统一为"浮层"（更准确：它包含输入框+列表，不只是"一条"）。

### 7.3 P2："附加菜单" vs "中键菜单"

用户可见文案统一是"附加菜单"（`QbarSettingsView.xaml:261`、`FavoriteCaptureWindow.xaml:136`），但代码注释里大量出现"中键菜单"（23 个文件）。

**影响**：仅影响维护者。但新人读代码会以为这是两个功能。

**建议**：代码注释统一为"附加菜单（中键唤出）"，一次 `grep` 替换即可，无行为影响。

### 7.4 P2：标点与语气

抽查 40 条设置项说明：
- 句末有的带"。"、有的不带（同一页混用）；
- 中英混排时空格不统一（"Qbar 面板" vs "Qbar面板"）；
- 祈使句"请…"只出现在删除类操作，其它说明是陈述句 —— 这个是**对的**（破坏性操作才用"请"），保持。

**建议**：定三条硬规则写进 `docs/UI-TEXT.md`：① 说明句一律不加句号（标题/短语），完整句子加；② 中英之间加半角空格；③ 破坏性操作用"请"，其余不用。

---

## 八、响应式断点表现

### 8.1 现状

- 16 个设置页视图**全部**有 `ScrollViewer` —— 纵向溢出处理是完整的（好）；
- `TextTrimming` 覆盖 28 个文件 —— 长文本截断基本有（好）；
- 但**没有断点概念**：窗口变窄时，横向排列的控件不换行、不折叠，只会被压扁或裁切。

### 8.2 具体风险点

| 位置 | 现象 | 影响 |
|---|---|---|
| `MainWindow.xaml:6-7` | 1240×800 / Min 980×620 | 1366×768@125% 下初始宽度超屏 |
| `QbarWindow.xaml:2` | 固定 760 宽 | 1024 宽屏占 74%；超宽屏显得空 |
| `FileDialogBarWindow.xaml:7` | 固定 720×44 | 对话框比 720 窄时，浮层比对话框宽（会盖住两侧） |
| `GestureMenusWindow` / `LuaScriptsWindow` | 980×680 / Min 780×480 | 两者一致（好），但与 MainWindow 的 980 最小宽重复定义 |
| 设置页两栏布局 | 无 `Grid` 断点 | 窄窗下右栏被压到 200px 以下，标签换行成三行 |

**建议**
1. **最小宽度统一**：主窗口与三个大窗口统一 `MinWidth=980`，把数字收进一个 `Layout.xaml` 资源（`Size.WindowMinWidth`）。
2. **Qbar 宽度自适应**：`Width = Math.Min(760, workArea.Width * 0.6)`，在 `QbarWindow.xaml.cs` 的定位逻辑里算（那里已经在算屏幕与 DPI）。
3. **浮层宽度夹到对话框宽度**：`FileDialogBarWindow.ApplyPosition` 里已拿到 `target` 的宽，加一句 `Width = Math.Min(720, target.Width - 16)` 即可（现有代码已经有夹取逻辑，补一条下限）。
4. **两栏设置页**加一个 `VisualStateManager` 或简单的 `SizeChanged` 判断：宽度 < 900 时切成单栏（`Grid` 的第二列 `Width=0`，内容下移）。WPF 没有 CSS 断点，最省事的是 `Grid` + `SharedSize` + 代码里切 `ColumnDefinitions`。

---

## 九、建议的令牌表（可直接落地）

```xml
<!-- 字号：把 20 个值收敛到 6 档 -->
<sys:Double x:Key="Size.Display">26</sys:Double>
<sys:Double x:Key="Size.Title">17</sys:Double>
<sys:Double x:Key="Size.Body">13.5</sys:Double>
<sys:Double x:Key="Size.BodySmall">12</sys:Double>
<sys:Double x:Key="Size.Caption">11</sys:Double>
<sys:Double x:Key="Size.Input">21</sys:Double>   <!-- Qbar 输入框特例，仅此一处 -->

<!-- 间距：4 的倍数 -->
<Thickness x:Key="Space.Inline">8,0,0,0</Thickness>
<Thickness x:Key="Space.Stack">0,8,0,0</Thickness>
<Thickness x:Key="Space.Section">0,16,0,0</Thickness>

<!-- 圆角：分级而不是“一个 12 打天下、偶尔写 8” -->
<CornerRadius x:Key="Radius.Panel">12</CornerRadius>
<CornerRadius x:Key="Radius.Card">12</CornerRadius>
<CornerRadius x:Key="Radius.Control">6</CornerRadius>

<!-- 图标字体 -->
<FontFamily x:Key="Font.Icon">Segoe Fluent Icons, Segoe MDL2 Assets</FontFamily>
```

---

## 十、落地顺序（按"改动小、收益大"排）

| 批次 | 内容 | 预计改动 | 风险 | 验收 |
|---|---|---|---|---|
| 1 | 术语统一（搜索面板→Qbar、浮条→浮层）+ 三处焦点态 | 文案替换 + 3 个 Trigger | 低 | 设置页逐页点一遍；Tab 走一遍开关 |
| 2 | `Font.Icon` 令牌（74 处机械替换） | 纯替换 | 低 | 逐窗口截图对比字形 |
| 3 | 字号收敛到 6 档（按页面分批） | 中（视觉会变 0.5–1px） | 中 | `--render` 出图逐页比对 |
| 4 | 圆角/阴影令牌化 + 面板 8→12 | 小 | 低 | Qbar、浮条、OSD 三处截图 |
| 5 | 响应式：MinWidth 统一、Qbar 宽度自适应、浮层夹宽、两栏折叠 | 中 | 中 | 1366×768@125% 与 4K@200% 各跑一次 |

**不建议动的部分**

- `Light.xaml`/`Dark.xaml` 的 74 键对称结构：这是本套 UI 最健康的一层，不要为了"重构"去合并/改名；
- 卡片"不用阴影、用 1px 描边"的约定：这是在内存与清晰度之间做过取舍的结论（`Controls.xaml:85` 有注释），改了会让 4K 下文字发虚；
- `Radius.Pill = 999`：这是实现"胶囊"的标准写法，不是魔数。
