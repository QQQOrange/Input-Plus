# 增量系统设计：横条对齐 Quick Achieve + 「更多引擎」面板重做 + 四块表面视觉统一

- 目标版本：**1.8.16**（版本号由主理人统一改，本设计**不动 csproj**）
- 对应 PRD：`docs/prd/2026-12-11-bar-align-quickachieve.md`
- 基线：`--selftest` **9375 通过 / 0 失败**；数据 `777 条 / 27 分类 / toolbar 7 条`
- 本文件只写设计与签名，**不含实现代码，不改任何源码**

---

## 0. 先拍板：PRD 留给架构的 6 件事

| # | 问题 | 结论（一句话） | 详见 |
|---|---|---|---|
| **D1** | 777 条怎么不卡 | **把"一行 N 颗格子"当成 ListBox 的一个 item**，交给 WPF 唯一的真虚拟化 `VirtualizingStackPanel`（Recycling + `ScrollUnit=Pixel`）；**图标走两段式**：先出格子（字母徽标占位）→ `BarIconPump` 按 `DispatcherTimer 16ms × 6 张` 分批填图。首屏 ≤200ms 靠"布局不等图标"，内存 ≤30MB 靠"只解看得见的那几十张"。 | §3.1 / §3.8 |
| **D2** | 面板与网格页的关系 | **同窗口两页签**（`全部引擎` / `我的页`），页签**塞进头部那一行**（不新增行、不破坏 QA 的单行头）；`GridPages` 为空时页签控件**不出现**；**默认页签 = 有页 →`我的页`、没页 →`全部引擎`**（老用户打开就是原来那一屏）。窗口默认 **560 × 532**（不是 PRD 的 620，理由见 §3.1.4：620 与"body 380"自相矛盾）。 | §3.1 |
| **D3** | 令牌层落法 | **两层，各管各的**：颜色进 `Theme/Light.xaml`+`Dark.xaml`（必须随主题换）、尺寸/字号/圆角进 `Theme/Controls.xaml`（与主题无关）、**只有 XAML 表达不了的东西**（时长、缓动、布局算式、资源键名常量）进新文件 `Core/Bar/BarTokens.cs`。任何一个值只在一处存在。 | §3.2 |
| **D4** | 大类映射 | 按 PRD §4.1 锁死 **683 / 68 / 26**（23 / 3 / 1 分类），`工具→网页`、`应用→软件` 均确认；**三个动作条目不是第 5 颗胶囊**（P0-2 硬要求"胶囊共 4 颗"），而是 `全部` 视图里一个独立的「动作」分组标题；分隔线 `\|` **不进面板**。判定走**分类名 → 大类**查表，不看 `Kind`。 | §3.3 |
| **D5** | 最近使用 | 唯一真值 `BarSettings.Recent`（`RecentMax` 默认 6，夹 1~20），**不新建列表**；把横条右键的解析抽成 `BarRecent.For(bar)`，面板与横条右键**调同一个方法**（"同一份"因此是结构性成立的，不是靠约定）。面板点击**会**写 Recent（走与横条完全相同的 `RememberRecent` + `RequestSave` 两个调用）。 | §3.6 |
| **D6** | 面板开着时横条不收起 | 现有 `SelectionBarWindow._holdOpen`（bool）换成 **`BarHoldCounter`（计数）**——现在已经有 2 个持有者（`BarService.OnGridRequested` + `BarGridWindow` ctor），bool 语义下"先放手的人把后放手的也放掉了"；顺带修掉"面板开着时横条还在按 `DimAlpha` 渐隐"的视觉 bug。`IBarSurface.HoldOpen(bool)` **签名不变**。 | §3.7 |

> 与 PRD 不一致的 4 处，逐条列在这里，避免复核时来回问：
> 1. **PRD §5.2 的 560×620 不采用**，改 **560×532**（620 与同表"body 最大高 380"加不出整，按 380 那一路算出来是 511，取 532 是因为要把 body 抬到 400 才稳过"首屏 ≥36 颗"，算式见 §3.1.4）。
> 2. **PRD §4.1/Q1 建议的"第 4 颗胶囊=动作"不采用**，因为 **P0-2 的验收句写死"胶囊共 4 颗：全部/网页/软件/快捷键"**。两条冲突时以可机械验证的 P0 为准，动作改成分组标题（§3.3.3）。
> 3. **PRD §5.2 的"分类标题 letter-spacing 0.06em"不做**：WPF `TextBlock` 没有字距属性，11px 下 0.06em = 0.66px，肉眼无差；强行做要拆字符排版，成本远大于收益（§3.2.4）。
> 4. **PRD §5.3.5 的"Esc 关闭"细化成两段式**：有搜索词先清词、再按才关（§3.5.4，列在 §8 待明确）。

---

## 1. 设计目标与非目标

### 1.1 目标

| # | 目标 | 判定方式 |
|---|---|---|
| G1 | `≡` 打开的是**图标平铺网格**，一屏 ≥36 颗，扫视而非阅读 | 出图 + 数格子（P0-1） |
| G2 | 顶部 4 颗大类胶囊 = **筛子**，不是下钻首页；默认「全部」 | 点「网页」只剩 683 条对应的 23 分类（P0-2） |
| G3 | 搜索**跨 780 条**（777 引擎 + 3 动作），清空回到原筛选 | 敲 `bili` 命中；清空后胶囊选中项不变（P0-3） |
| G4 | 「最近使用」与横条右键**同一份数据、同一顺序** | 结构上共用 `BarRecent.For`（P0-4） |
| G5 | 三种 kind 角标（搜/开/键）三色可辨、不参与命中测试 | 截图 + `IsHitTestVisible=False`（P0-5） |
| G6 | 四块表面共用一套令牌；本次改动文件里 `FontSize=`/`#RRGGBB`/裸 `CornerRadius` **新增 0 处** | `tools/check-bar-tokens.ps1`（P0-6） |
| G7 | 入场与横条同一语气：整块 150ms 淡入 + 头/身/尾 190ms 从 −7px 落位 | 时长常量全在 `BarTokens.Anim`（P0-7） |
| G8 | 首屏 ≤200ms(p95) / 换类 ≤100ms / 每字符 ≤60ms，内存增量 ≤30MB | §3.1.5 的预算表（P0-8） |
| G9 | 自检 ≥9375 通过 / 0 失败，且新增断言覆盖映射/搜索/Recent | `--selftest`（P0-9） |

### 1.2 非目标（明确不做，防扩散）

1. **不重做横条几何**。同心圆角 `corner+pad`、`gap 3` 折进 `_cellW`、`qs-bar-in` 180ms、hover −1px、可拖分隔线 —— 一行不改。横条侧本次只有两处改动，都在 `SelectionBarWindow.xaml.cs` 内部（计数化抑制位、抑制期间不渐隐），**不碰布局**。
2. **不改执行语义**：`kind` 判定、`%s` 拼 URL、模拟组合键、`NeedsText` 门槛、`Recent` 的写入时机（横条/设置页那两处）全部不动。
3. **不改 777 / 27 / 7**，不碰 `Assets/bar-engines.json`、`tools/convert-qa-engines.py`。
4. **不做收藏夹、不做 QA 的 `#q` 关键词框、不做插件市场/云同步/引擎导入**。
5. **不做全仓字号收敛**（`UI-CONSISTENCY-AUDIT-2026-12-03.md` 的 P1/P2 是另一份活）。
6. **不引入新依赖**。本设计新增 0 个 NuGet 包，全部用 BCL + WPF 既有设施。

---

## 2. 方案总览

### 2.1 分层

```
┌───────────────────────────── UI 层（WPF） ─────────────────────────────┐
│ SelectionBarWindow      BarGridWindow（=「更多引擎」面板）              │
│  · 横条（冻结）          · 页签：全部引擎 / 我的页                      │
│  · HoldOpen→计数         · BarGridWindow.Panel.cs（网格浏览器）        │
│  · ShowRecent→BarRecent  · BarGridWindow.Pages.cs（旧列表，原样搬）    │
│                          · BarCellTile（一颗格子：图标+名字+角标）      │
└───────────────────────────────┬────────────────────────────────────────┘
                                │ 只读消费
┌───────────────────────────────▼──── Core 层（可自检、无 Window 依赖）──┐
│ BarCatalog（冻结，只加 TryGetCachedIcon）                              │
│ BarGroups（27 分类 → 4 大类查表 + 计数）    BarRecent（Recent 投影）   │
│ PanelChunker（列数 + 切行，纯函数）         BarIconPump（分批解码队列） │
│ BarHoldCounter（计数信号量，纯逻辑）        BarTokens（令牌常量/键名）  │
│ BarSettings（+PanelWidth/PanelHeight）      BarService（+SurfaceHandle）│
└───────────────────────────────┬────────────────────────────────────────┘
                                │ {DynamicResource}
┌───────────────────────────────▼──────── 令牌层（XAML） ────────────────┐
│ Theme/Light.xaml + Dark.xaml（随主题换的颜色）                          │
│ Theme/Controls.xaml（与主题无关的尺寸/字号/圆角）                       │
└────────────────────────────────────────────────────────────────────────┘
```

### 2.2 组件与调用关系

```mermaid
graph TD
    subgraph 入口
        BAR["SelectionBarWindow<br/>≡ GridCell.MouseLeftButtonUp"]
        HOST["AppHost.Windows.ShowBarGrid"]
        SHOT["RenderTools.RunBarGrid<br/>--bar-grid-shot"]
    end

    subgraph 面板
        WIN["BarGridWindow<br/>页签 + 尺寸记忆 + Esc"]
        PNL["BarGridWindow.Panel.cs<br/>网格浏览器"]
        PGS["BarGridWindow.Pages.cs<br/>旧竖列表（原样）"]
        TILE["BarCellTile<br/>图标20 + 名字 + 角标"]
    end

    subgraph Core
        CAT["BarCatalog<br/>Everything=780"]
        GRP["BarGroups<br/>分类→大类"]
        CHK["PanelChunker<br/>ColumnsFor / Chunk"]
        PUMP["BarIconPump<br/>16ms × 6 张"]
        REC["BarRecent.For"]
        HOLD["BarHoldCounter"]
        SVC["BarService"]
        SET["BarSettings<br/>Items/Recent/PanelW/H"]
    end

    BAR -- "GridRequested" --> SVC
    SVC -- "_openGrid(this)" --> HOST
    HOST -- "new BarGridWindow(host,text)" --> WIN
    SHOT -- "new BarGridWindow(host,text,clone)" --> WIN
    WIN -- "HoldBarOpen(true) 一次" --> SVC
    SVC -- "HoldOpen(bool)" --> HOLD
    WIN --> PNL
    WIN --> PGS
    PNL -- "ItemsSource=blocks" --> TILE
    PNL -- "读 780 条" --> CAT
    PNL -- "分组/筛选" --> GRP
    PNL -- "切行" --> CHK
    PNL -- "图标请求" --> PUMP
    PUMP -- "IconFor(item,20)" --> CAT
    PNL -- "最近使用" --> REC
    REC -- "读 Recent" --> SET
    PGS -- "右键改 Items / 页" --> SET
    WIN -- "Closed 释放一次" --> SVC
```

### 2.3 关键调用时序（打开 → 首屏 → 填图标）

```mermaid
sequenceDiagram
    participant U as 用户
    participant B as SelectionBarWindow
    participant S as BarService
    participant H as AppHost
    participant W as BarGridWindow
    participant P as Panel(partial)
    participant C as BarCatalog
    participant K as BarIconPump

    U->>B: 点 ≡
    B->>S: GridRequested
    S->>H: _openGrid(this)
    H->>W: new BarGridWindow(host, text)
    W->>S: HoldBarOpen(true) 计数 +1
    W->>W: InitTabs() → 默认页签
    W->>P: BuildSource() 780 个 PanelCell，0 次读盘
    P->>C: BarCatalog.Everything
    P->>P: Filter(全部, "") → 780
    P->>P: Chunk(cols=4) → 195 行 + 4 标题 + 最近使用
    W->>W: Show() + 入场动画(150/190ms)
    Note over W: 此刻首屏已可见（格子=字母徽标），≈0 次图标解码
    P->>K: Enqueue(前 2 行 + 可见行)
    loop 每 16ms，最多 6 张
        K->>C: IconFor(item, 20)
        C-->>K: BitmapSource（命中 IconCache 则 0 成本）
        K->>P: cell.SetIcon(bmp) → 模板换成 Image
    end
    U->>W: Esc / 关闭
    W->>S: HoldBarOpen(false) 计数 -1，回到 0 才恢复 IdleHideSecs
```

---

## 3. 逐项设计

### 3.1 面板窗口（R2 主体）

#### 3.1.1 窗口形态

| 项 | 取值 | 理由 |
|---|---|---|
| `WindowStyle` | `None` | QA 没有标题栏 |
| `AllowsTransparency` | `True` + `Background=Transparent` | **与横条同一套**（`SelectionBarWindow` 也是 `AllowsTransparency=True`）。`False` 时窗口矩形仍是方的，12 圆角外会露出底色，Win10 没有 DWM 圆角兜底 |
| `ResizeMode` | `NoResize` + 自绘右下角 12×12 抓手 | 透明窗口 + 系统 resize 边框会抖；自绘抓手只改 `Width/Height` 两个属性，P1-1 的尺寸记忆只需要这两个数 |
| `ShowInTaskbar` | `False` | 沿用现状 |
| `SizeToContent` | `Manual` | **必须**。QA 的教训：本体带 transform 时量 `getBoundingClientRect` 会量到中间态被裁边。我们干脆不量内容——尺寸来自令牌 + 记忆值 |
| 激活性质 | 普通激活窗口 | 搜索框要收键盘；**不能**沿用横条的 `NOACTIVATE` |
| 点面板外 | 不关闭 | PRD §5.3.5。禁止写 `Deactivated += Close` |
| 位置 | 默认贴横条下方；下方放不下翻上方；夹进当前显示器工作区 | P1-2，用 `BarService.TryGetSurfaceRect` 取横条矩形 |

#### 3.1.2 XAML 结构（`BarGridWindow.xaml` 重写）

```
Window (Width/Height 来自 BarTokens + 记忆值)
└ Border x:Name="PanelRoot"                     ← 唯一圆角来源 Radius.Panel
    Background=Brush.OverlayCard  BorderBrush=Brush.OverlayBorder  BorderThickness=1
    Padding=BarTokens.Panel.Padding(12)
  └ Grid  RowDefinitions: Auto(头32) / Auto(筛24) / *(身) / Auto(尾22)
      ├ [0] Grid x:Name="Head"  Height=Bar.Cell.Height(32)  Margin=0,0,0,10
      │     Columns: *(搜索) / Auto(页签) / Auto(二维码) / Auto(关闭)
      │     ├ TextBox x:Name="SearchBox"  MinWidth=140  Height=32
      │     │     Style={StaticResource TextBox.Base}  Padding=0,0,12,0
      │     │     TextChanged="OnSearchChanged"   GotFocus/LostFocus="OnSearchFocus"
      │     ├ Border x:Name="TabStrip"  Visibility=Collapsed   ← GridPages 非空才显示
      │     │     Border={DynamicResource Radius.Pill}  Background=Brush.OverlayRowHover
      │     │   └ 两个 RadioButton 外观的 Button：全部引擎 / 我的页
      │     ├ Button x:Name="QrButton"   Width=28 Height=28  Style={StaticResource Button.Icon}
      │     └ Button x:Name="CloseButton" Width=28 Height=28 Style={StaticResource Button.Icon}
      ├ [1] Grid x:Name="FilterRow"  Height=Bar.Pill.Height(24)  Margin=0,0,0,10
      │     ├ ItemsControl x:Name="PillHost"  → 4 颗胶囊（全部/网页/软件/快捷键）
      │     └ StackPanel x:Name="PageBar"  Visibility=Collapsed   ← 我的页 页签用
      │           TextBlock(页) + ComboBox x:Name="PageBox" Height=24 + TextBlock x:Name="PageHint"
      ├ [2] Grid x:Name="Body"  MinHeight=BarTokens.Panel.BodyMinHeight
      │     ├ ListBox x:Name="BlockList"   ← 全部引擎：虚拟化块列表
      │     │     VirtualizingPanel.IsVirtualizing=True
      │     │     VirtualizingPanel.VirtualizationMode=Recycling
      │     │     VirtualizingPanel.ScrollUnit=Pixel
      │     │     VirtualizingPanel.CacheLength=2,2  CacheLengthUnit=Item
      │     │     ScrollViewer.CanContentScroll=True
      │     │     ScrollViewer.HorizontalScrollBarVisibility=Disabled
      │     │     ItemTemplateSelector: TitleBlock / RowBlock / EmptyBlock
      │     ├ ListBox x:Name="ItemList"   ← 我的页：旧竖列表原样搬过来
      │     └ Border x:Name="EmptyHost"   ← 「没找到」占位，搜到 0 条时显示
      ├ [3] Grid x:Name="Foot"  Margin=0,9,0,0
      │     StatusText（左） / HintText（右）  FontSize={DynamicResource Size.Caption}
      └ Border x:Name="ResizeGrip"  Grid.RowSpan=4  Width=12 Height=12
            HorizontalAlignment=Right VerticalAlignment=Bottom Cursor=SizeNWSE   ← P1-1 自绘抓手
```

> 三段（`Head` / `Body` / `Foot`）各自持有一个 `TranslateTransform` 用于入场位移；`PanelRoot` **不持任何 transform**（P0-7 硬约束，也是 QA 那个裁边坑）。

#### 3.1.3 虚拟化策略（D1 的技术答案）

**结论：A 方案 —— 行即 item。**

`VirtualizingStackPanel` 是 WPF 里**唯一**真虚拟化的 panel（`WrapPanel` 不虚拟化，自写 `VirtualizingPanel` + `IScrollInfo` 约 400 行、无测试覆盖、回收逻辑一错就是"滚两下白屏"）。所以：

- 一行（≤4 颗格子）包装成一个 `PanelRowBlock` 对象，塞进 `ListBox`；
- `ItemTemplate` 是 `UniformGrid Columns={Binding Columns}` + 4 个 `BarCellTile`；
- 视觉对象数量上限 = `可见行(11) + 缓存(2+2) + 标题` ≈ **70 个容器**，与总数 195 行无关；
- 列数变化（拖宽度 520→720，4 列→5 列）时**重新切行**（195 个纯对象，无视觉对象，≈0ms）。

**为什么不是 B（首屏 + 增量懒建）**：B 的视觉对象数随滚动**单调增长**到 780×N，布局成本跟着涨（正是今天注释里"一次建 780 个视觉对象卡 300ms+"的成因）；而且"滚动到未建区补齐 <100ms"是比"永远只摆 70 个"更难守的承诺。

**为什么不是 C（分页/分段）**：PRD §6.2 已判"与平铺扫视的产品意图冲突"，且会让某条引擎藏在褶皱后面 —— 直接违背红线 5「不得靠少显示条目达标」。

**复用既有资产（不重新发明）**：`BarCatalog.IconCache`（键 `iconFile|size`）继续当唯一图标缓存；四档解析顺序一行不动；面板只是**换了个 size=20**，因此与横条的 28、旧网格的 40 各占一套缓存条目，互不污染。

**实测依据（决定"要不要动图标解码"）**：`ui/data/icons` 共 399 个文件 / 1.7MB，220 个 webp 的尺寸分布是 `32²`×62、`16²`×51、`64²`×21、`48²`×20、`180²`~`256²`×17，**平均 2.7KB/张**。据此估算全表 780 条解完约 **8~15MB**，在"≤30MB"红线内 —— 所以**不改 `LoadBitmapFile` 的解码尺寸**（那会动到图标编辑器与横条，收益不值得风险）。若将来图标变大，第一步是给 `IconCache` 加 LRU，而不是改解码。

#### 3.1.4 尺寸（算式摆出来，别猜）

```
Panel.Padding      12   (上下左右)
Head               32
HeadGap            10
PillRow            24
HeadGap            10
Body              400
FootGap             9
Foot               22
────────────────────────
窗口高 = 24+32+10+24+10+400+9+22 = 531 → 取 532
窗口宽 = 560
```

**为什么 body 是 400 而不是 PRD 的 380**：首屏必须 ≥36 颗（P0-1）。「最近使用」非空时它会占掉约 56px（标题 18 + 行 32 + 间距 6），380−56 = 324 → `324/36 = 9` 行 × 4 列 = **36 颗**，正好卡在线上、没有任何余量。抬到 400 后是 9.5 行 → **36 颗**（最近使用在时）/ `400/36 = 11` 行 → **44 颗**（不在时）。宁可高 20px，不要卡线。

**列数**：`inner = 560 − 12×2 − 8(滚动条) = 528`；`4×120 + 3×4 = 492 ≤ 528` ✓，`5×120 + 4×4 = 616 > 528` ✗ → **4 列**。
**Max 720 时**：`inner = 720−24−8 = 688`；`5×120+16 = 616 ≤ 688` ✓ → **5 列**。

| 项 | 默认 | Min | Max |
|---|---|---|---|
| 宽 | 560 | 520 | 720 |
| 高 | 532 | 420（body 288 → 8 行 → 32 颗，用户自己拖小不追责） | `工作区高 × 0.8` |

工作区高 < 720 的屏幕（老笔记本）按 `min(532, 工作区高 × 0.8)` 夹一次再显示。

#### 3.1.5 性能预算（把 200ms 拆开）

| 阶段 | 内容 | 预算 | 保障手段 |
|---|---|---|---|
| ① 建源 | 780 个 `PanelCell` + 分组 + 角标字符串 | ≤5ms | 纯对象，0 次读盘、0 次正则 |
| ② 切行 | 195 行 + 4 标题 + 最近使用块 | ≤2ms | 纯数组装箱，无视觉对象 |
| ③ 首次布局 | `ListBox` 实现 11 行 × 4 颗 + 标题 | ≤40ms | 虚拟化；`BarCellTile` 是 `UserControl`（≈12 个元素），不是嵌套模板 |
| ④ 图标 | **异步**，不阻塞首屏 | 0ms（首屏口径） | 两段式：`Icon == null` → 模板画字母徽标；`BarIconPump` 每 16ms 解 ≤6 张 |
| ⑤ 入场动画 | 150 / 190ms | 不计入"可见" | 首帧即 100% 不透明开始淡入 |
| **合计** | | **≤50ms（远低于 200ms p95）** | 冷启动（`IconCache` 空）也走同一条路，只是图标晚 100~200ms 填满 |

| 红线 | 预算 |
|---|---|
| 换大类胶囊 ≤100ms | 只重算 filter（780 次 `Contains`，≈16µs）+ 重新切行（≤2ms）+ 重新绑定（复用已解码图标，≈10ms） |
| 每字符 ≤60ms | 同上；若实测超 40ms，加 40ms 防抖 `DispatcherTimer`（**不是**先加，先量） |
| 内存 ≤30MB | 只解可见行图标；一轮开→关约 60~150 张 × 平均 10KB ≈ 1.5MB |

#### 3.1.6 数据流

```
BarCatalog.Everything(780)
   │  BuildSource()（每次开窗一次；static 缓存 PanelSource，进程内只建一次）
   ▼
PanelCell[780]  { Item, Group, Badge("搜"/"开"/"键"/""), Initial, Runnable, InBar }
   │  ApplyFilter(group, query)
   ▼
PanelCell[n]  （搜索有词时忽略 group，跨 780 过滤）
   │  PanelChunker.Chunk(cells, cols)
   ▼
PanelBlock[]  =  [RecentTitle?][RecentRow?][Title(动作)?][Row×1][Title(网页)][Row×52]…
   │  BlockList.ItemsSource = blocks
   ▼
BarCellTile（可见的 ~44 颗） ──Icon==null──> BarIconPump.Enqueue → SetIcon → 模板换 Image
```

### 3.2 令牌层（R3 的落地内容，D3 的答案）

#### 3.2.1 三层分工（每个值只在一处）

| 层 | 文件 | 放什么 | 为什么不能放别处 |
|---|---|---|---|
| 主题色 | `Theme/Light.xaml`、`Theme/Dark.xaml` | 随主题变的 `SolidColorBrush` | 主题切换 = 换这两份字典（`Theme.Light.xaml` 合并 `Light.xaml`+`Controls.xaml`），放别处切主题不跟着变 |
| 尺寸/字号/圆角 | `Theme/Controls.xaml` | 与主题无关的 `sys:Double` / `CornerRadius` | 与主题无关，放主题色文件里会被复制两份，迟早分叉 |
| 代码侧常量 | **新增** `Core/Bar/BarTokens.cs` | 时长、缓动、布局算式、**资源键名常量** | XAML 表达不了 `DoubleAnimation` 的毫秒数；C# 又要用同一批键名去 `TryFindResource`，键名必须是常量（写错字符串是静默失效） |

`BarTokens` **不重复声明任何 XAML 已拥有的值** —— 它只持键名 + 代码独占的数值。这条是这套方案能长期不腐化的唯一保证。

#### 3.2.2 新增令牌清单

**`Theme/Light.xaml` + `Theme/Dark.xaml`（各 7 个，键名相同、值不同）**

| 令牌 | 语义 | 浅色 | 深色 |
|---|---|---|---|
| `Brush.OverlayRowActive` | 按下底（P1-3，四块表面共用） | `#1A000000` | `#33FFFFFF` |
| `Brush.KindSearchFg` | 角标「搜」前景 | `#5A6478` | `#9FB4D8` |
| `Brush.KindSearchBg` | 角标「搜」底 | `#17000000` | `#22FFFFFF` |
| `Brush.KindOpenFg` | 角标「开」前景 | `#0E8A6D` | `#3ECFA5` |
| `Brush.KindOpenBg` | 角标「开」底 | `#260E8A6D` | `#293ECFA5` |
| `Brush.KindHotkeyFg` | 角标「键」前景 | `#B45309` | `#FBBF24` |
| `Brush.KindHotkeyBg` | 角标「键」底 | `#29D97706` | `#2EFBBF24` |

> 「开/键」的 fg 直接沿用 QA 的 `#0E8A6D / #3ECFA5 / #B45309 / #FBBF24` —— 那是已经调过的对比度，重调一次只会更差。「搜」用 `OverlayTextSecondary` 同值（中性、不抢图标）。

**`Theme/Controls.xaml`（12 个，与主题无关）**

| 令牌 | 类型 | 值 | 语义 |
|---|---|---|---|
| `Radius.Panel` | CornerRadius | 12 | 面板外框（= 现有 `Radius.All`，但语义独立，将来能分开调） |
| `Radius.Cell` | CornerRadius | 8 | 格子/控件（= 现有 `Radius.Qbar`，同上） |
| `Size.Caption` | Double | 11 | 角标、分类标题、底栏、胶囊 |
| `Size.BodySmall` | Double | 12 | 格子名字 |
| `Space.1` | Double | 4 | 网格 gap / 胶囊 gap |
| `Space.2` | Double | 8 | 图标与名字的 gap / 头部 gap |
| `Space.3` | Double | 12 | 面板内边距 |
| `Bar.Cell.Height` | Double | 32 | 格子高 |
| `Bar.Cell.Icon` | Double | 20 | 图标容器边长 |
| `Bar.Cell.MinWidth` | Double | 120 | `minmax(120px,1fr)` 的 120 |
| `Bar.Pill.Height` | Double | 24 | 胶囊行高 |
| `Bar.Badge.Height` | Double | 15 | 角标高 |

**`BarTokens.cs`（代码独占）**：`Anim.*`（150/190/10/20ms、−7px、`QuinticEase EaseOut`）、`Panel.*`（560/532/520/720/400/288/32/24/22/12/10/9）、`Pump.*`（6 张 / 16ms）、`Cell.*`（32/20/120/4/6/8）、`Badge.*`（15/15/2/3）、`Keys.*`（上面 19 个资源键名的字符串常量）。

#### 3.2.3 缓动

QA 是 `cubic-bezier(.22, 1, .36, 1)`。WPF 的对应物取 **`QuinticEase { EasingMode = EaseOut }`**（= `cubic-bezier(.23,1,.32,1)`，与目标差 0.01/0.04，肉眼无差）。不用 `CubicEase EaseOut`（= `.215,.61,.355,1`，中段明显偏慢，"落位"感不足）。

#### 3.2.4 已知偏差（写下来，免得被当成漏做）

- **不做 `letter-spacing: 0.06em`**：WPF `TextBlock` 无字距属性；11px × 0.06 = 0.66px。要做只能拆字符或用 `GlyphRun`，成本远大于收益。
- **面板底色不跟横条的 `Alpha` 滑块**：QA 的注释已经写明理由（面板里有引擎名和搜索框，降到 30% 就读不了）。我们用 `Brush.OverlayCard` 的固定透明度（浅 `#F7FFFFFF` / 深 `#F21C1F27`）。

#### 3.2.5 一致性红线（可机械验证）

PRD 的原话是"**新增**数 = 0"，不是"现存数 = 0"—— 这条区别很关键，因为现有 XAML 里已经有裸数字（`SelectionBarWindow.xaml` 有 `CornerRadius="16"/"8"/"6"` 与 `FontSize="12"`，`Controls.xaml` 有 13 处 hex / 2 处 `FontSize=` / 2 处 `CornerRadius=`）。按"现存数=0"做等于顺手重写横条与全部控件样式，直接违背"横条几何冻结"。

所以 `tools/check-bar-tokens.ps1` 分两档：

| 档 | 范围 | 规则 |
|---|---|---|
| **整文件**（本次完全拥有） | `UI/Windows/BarGridWindow.xaml`（T3 整体重写）、`UI/Controls/BarCellTile.xaml`（新增） | 三个模式命中数必须 = **0** |
| **新增行**（其余 XAML） | `git diff -U0 -- '*.xaml'` 的 `+` 行 | 同样三个模式命中数必须 = **0**（既有行自动豁免） |

模式：`FontSize="[0-9]` / `#[0-9A-Fa-f]{6,8}` / `CornerRadius="[0-9]`。命中就打印 `文件:行号:内容` 并 `exit 1`。

脚本**不接进自检**：`--selftest` 跑在发布后的单文件 exe 里，源码不在旁边，硬接只会变成一条"永远跳过"的假绿。它只在验收清单里当一步。

> 横条的几何全部在 `SelectionBarWindow.xaml.cs` 的 `ApplyLook()` 里算（`Root.CornerRadius = new CornerRadius(corner + pad)`、`Root.Padding = ...`），XAML 里那几个数字只是设计期占位、运行时被覆盖。所以令牌化对横条是**零改动**，几何冻结与 P0-6 不冲突。

### 3.3 大类与角标（D4 的答案）

#### 3.3.1 映射表（锁死）

| 大类 | 分类（27 切片） | 分类数 | 条目数 |
|---|---|---|---|
| **网页** | 网页 35、AI 工具 38、知识 35、开发 69、翻译 21、地图 13、图片 45、音乐 27、视频 39、购物 45、游戏 32、网盘 8、学术 41、社交 34、新闻 35、词典 23、财经 19、学习 26、阅读 21、汽车 12、生活 22、**工具 31**、邮箱 12 | 23 | **683** |
| **软件** | **应用 22**、软件搜索 3、常用软件 43 | 3 | **68** |
| **快捷键** | 快捷键 26 | 1 | **26** |
| 合计 | — | **27** | **777** |
| （动作，不在 777 内） | `BarCatalog.Actions` 三条：文字识别 / 翻译 / 识图 | — | 3 |

**三处归属判断的裁决**：
1. `工具`(31) → **网页**。理由：这 31 条是"在线工具"（时间戳转换、短链、图床…），点下去是跳浏览器，和"软件"（本机 exe）不是一类。用户的判断依据是"点下去会不会离开当前程序"，不是"它是不是工具"。
2. `应用`(22) → **软件**。理由：`kind` 在这里是 `appsearch/appopen` 语义（本机应用搜索/直达），PRD §4.1 已把它归软件且计数吻合。
3. 三个动作 → **不是胶囊**（见 3.3.3）。

**判定口径**：查表，不看 `Kind`。
- 网页类里既有 `search`（344 全在这里面的大部分）也有 `open`；软件类里 `appsearch`/`appopen` 也是两回事。**只有分类名能唯一决定大类**。
- 反例备忘：若按 `kind` 判，`open`(407) 会被判成"网页"，而 `应用` 那 22 条 `appopen` 也是 `open` → 它们会跑进网页类，683 立刻变 705，自检当场红。

**查表实现**：`BarGroups.Map` = `Dictionary<string, BarEngineGroup>`，27 个键写死。找不到 → `Unknown`。`Unknown` 在运行时**只出现在「全部」视图**（不静默塞进网页），同时自检断言 `Unknown == 0` —— 将来数据一改，断言先红（PRD P0-9 的原话）。

#### 3.3.2 角标（P0-5）

| `kind` | 角标 | 令牌 |
|---|---|---|
| `search` | 搜 | `Brush.KindSearchFg` / `Brush.KindSearchBg` |
| `open` | 开 | `Brush.KindOpenFg` / `Brush.KindOpenBg` |
| `hotkey` | 键 | `Brush.KindHotkeyFg` / `Brush.KindHotkeyBg` |
| `ocr`/`translate`/`imgsearch` | **无角标** | — |
| `sep`（分隔线） | **不进面板** | — |

- 位置 `Top=2 Right=3`、高 15、`MinWidth=15`、`FontSize={DynamicResource Size.Caption}`、`Radius.Cell`（8 → 在 15 高上被 WPF 压成小圆角，视觉等同 QA 的 `radius-xs`）。
- **`IsHitTestVisible="False"`**：点角标 = 点格子（P0-5 硬要求）。这一条也顺手解决了"角标盖住名字右端导致点不动"的问题。
- 三个动作**不给角标**：P0-5 只要三种；给第四种就要第四套颜色令牌，而"动作"本来靠图标（几何绘制）就能认出。

#### 3.3.3 胶囊与「动作」的落法（推翻 PRD Q1 的建议）

**P0-2 的验收句写死"胶囊共 4 颗、同一行、默认全部"**，而 Q1 建议第 4 颗是「动作」—— 两者不能同时满足（那会变成 5 颗）。裁决：**4 颗胶囊（全部/网页/软件/快捷键），动作做成 `全部` 视图里的一个分组标题**。

于是 `全部` 视图的块序列是：

```
[最近使用]  ← 仅当 Recent 非空
[动作]      ← 3 颗（文字识别/翻译/识图），仅当有动作
[网页]      ← 683 条 / 171 行
[软件]      ← 68 条 / 17 行
[快捷键]    ← 26 条 / 7 行
```

- 点「网页」→ 只剩 `网页` 一节（标题 + 171 行），动作与另两类消失。
- 搜索有词 → 忽略大类，平铺命中项，**不显示分组标题**（跨类结果按"全部"顺序排，标题会割裂视线）。
- 动作 3 条在搜索里可达（搜索范围 = 780），满足红线 5。

#### 3.3.4 分隔线 `|`

**不进面板**：它是横条列表的布局成员（`BarCatalog.SeparatorName`），不是引擎，`IconFor` 对它返回 `null`。它继续只在「设置页 → 添加到横条」和横条里出现。

### 3.4 面板头部与筛子行

| 控件 | 尺寸 | 令牌/样式 |
|---|---|---|
| 搜索框 | `MinWidth 140`、`Height 32`、`Padding 0,0,12,0` | `TextBox.Base`；聚焦时 `Width→180`（`DoubleAnimation 120ms`）+ `BorderBrush=Brush.Accent` |
| 页签条 | 高 32 内嵌 26 高两段 | `Radius.Pill` 外壳 + `Brush.OverlayRowHover` 底；选中段 `Brush.AccentSoft` + `Brush.Accent` 字 |
| 二维码 | 28×28 | `Button.Icon`（**保留既有功能**，不是新增） |
| 关闭 | 28×28 | `Button.Icon` |
| 胶囊 | 高 24、`Padding 0,10`、`Radius.Pill`、`Size.Caption`、gap 4 | 未选中：`Brush.OverlayTextSecondary` 字 + 透明底；选中：`Brush.AccentSoft` 底 + `Brush.AccentSoftBorder` 边 + `Brush.Accent` 字 |
| 分类标题 | `Size.Caption` / `FontWeight=600` / `Brush.OverlayTextTertiary` / `Margin 9,2,6` | 无字距（§3.2.4） |
| 「最近使用」标题 | 同分类标题 + `Brush.AccentSoft` 胶囊底 + 🕘 + 右侧 `Size.Caption` 小字（"共 N 个"） | `Radius.Pill` |

**胶囊不是下钻首页**（PRD 用户故事 3）：点胶囊只改 filter，**不换页、不重置搜索框**、不产生"返回上一级"。

### 3.5 搜索

#### 3.5.1 匹配口径（沿用现有 `BarGridRow.Matches` 的三段，不扩不改）

`Name.Contains(q, OrdinalIgnoreCase)` ∨ 任一 `Alias.Contains` ∨ `Category.Contains`。**不加拼音、不加 fuzzy**：拼音要一张表（新数据），fuzzy 会让"敲 bili 出来一堆"—— 与"我是来找那一个"的意图相反。

#### 3.5.2 搜索与筛选的关系（硬规则）

```
if (query.Length > 0)  → 忽略 group，跨 780 平铺；胶囊保持"全部"高亮但**不改选中项**
else                   → 用 group 过滤
清空 query             → 回到进入搜索前的 group（因为 group 从未被改写，天然成立）
```

**实现要点**：`_activeGroup` 是唯一状态，搜索**不写它**。QA 的 r53 教训（只复位一层会变成"看不见的筛子"）在两层结构下等价于"搜索不碰筛选状态"，所以不需要任何"复位"代码 —— 这是比 QA 更稳的做法。

#### 3.5.3 0 命中

`EmptyHost`（一块居中的占位：`Size.BodySmall` 一行字「没找到「{0}」」+ `Size.Caption` 一行「换个词，或点「全部」看全部 780 个引擎」）。**不是空白板子**（P0-3）。

#### 3.5.4 Esc（两段式）

```
Esc: 搜索框有字 → 清空（停在原大类）
     搜索框无字 → 关窗
```
理由：面板里唯一会输入的东西就是搜索框，Esc 在输入场景的第一语义是"撤销这一串输入"。PRD §5.3.5 的"Esc 关闭"在两段式下仍然成立（第二次按即关）。列在 §8 待明确。

### 3.6 最近使用（D5 的答案）

| 项 | 结论 |
|---|---|
| 数据源 | `BarSettings.Recent`（**唯一真值**），顺序即"最新在前" |
| 上限 | `RecentMax`，默认 6，`EnsureDefaults` 夹 1~20（现状不动） |
| 解析 | 新增 `BarRecent.For(bar)`：按 `Recent` 顺序 `BarCatalog.Find(name)`，**跳过解析不到的**（配置里可能留着已删的引擎名）、跳过分隔线、`Take(RecentMax)` |
| 与横条右键的关系 | `SelectionBarWindow.ShowRecent()` 改为调 `BarRecent.For(_settings)` —— 两处**同一段代码**，"同一份数据"变成结构性事实（P0-9 的第 ③ 条断言就断它） |
| 写入点 | 横条：`BarService.OnPickedMany` → `RememberRecent` + `_save()`（**不动**）。面板：新增一处，调用**完全相同**的两个 API（`bar.RememberRecent(name)` + `SettingsStore.RequestSave(host.Settings)`），**不**走 `OnPickedMany`（那会把横条收掉，违背"面板开着横条在"） |
| 空态 | `Recent.Count == 0` → **整块不出现**（不显示空标题，P0-4） |
| 位置 | body 滚动内容的最顶部（第一个 block）。**不做 sticky**：sticky 要吃掉 56px 固定高度，直接把"首屏 ≥36 颗"顶到线下（§3.1.4 的算式） |

### 3.7 横条侧的抑制位（D6 的答案）

**现状（问题）**：`SelectionBarWindow._holdOpen` 是 `bool`，而持有者已有两个：

| 持有者 | 位置 | 配对 |
|---|---|---|
| `BarService.OnGridRequested` | `BarService.cs:519` | 无（靠下面两个之一释放） |
| `BarGridWindow` ctor | `BarGridWindow.xaml.cs:74` | `Closed` → `HoldBarOpen(false)`（:78） |
| `OnPickedMany` finally | `BarService.cs:584` | — |
| `AppHost.Windows.ShowBarGrid` catch | `:381` | — |

bool 语义下这四处是**互相踩**的：`OnGridRequested` 和 ctor 各 acquire 一次，`Closed` 只 release 一次 → 用计数的话会漏 1。而今天之所以没炸，纯粹是因为 bool 幂等（多 acquire 一次看不出来）。

**目标**：

1. `bool _holdOpen` → `readonly BarHoldCounter _hold = new()`；`HoldOpen(bool)` 改为 `hold ? _hold.Acquire() : _hold.Release()`；`RestartAutoHide()` / `CheckPointerAway()` 判 `_hold.IsHeld`。**`IBarSurface.HoldOpen(bool)` 签名不变**（4 个调用点零改动）。
2. **acquire/release 收敛到"窗口实例一对"**：删掉 `BarService.OnGridRequested` 里的 `HoldOpen(true)` 和两条 `HoldOpen(false)`（成功路径的释放由窗口 `Closed` 负责，失败路径不需要释放因为没 acquire）。安全性依据：`OnGridRequested → _openGrid → new BarGridWindow(...)` 是**同一个 dispatcher 帧内的同步调用链**，`_autoHideTimer` 不可能在中间 tick。
3. `BarGridWindow` 加 `_holdTaken` 一次性守卫：ctor 成功后 `_holdTaken = true`，`Closed` 里 `if (_holdTaken) { _holdTaken = false; HoldBarOpen(false); }` —— 防 `Show()` 抛异常导致漏释放。
4. **抑制期间不渐隐**：`_awayTimer.Tick` 里的 `UpdateDim()` 增加 `if (_hold.IsHeld) return;`。现状 bug：面板打开后指针在面板上、不在横条上，200ms 巡检会把横条按 `DimAlpha`（用户可能设 45）淡下去 —— 用户会以为"点开面板把横条点没了"。
5. `AppHost.Windows.ShowBarGrid` 的 catch 里那句 `service.HoldBarOpen(false)` **保留**（防 `Show()` 抛异常），计数下限夹 0，多余的一次 release 无害。

**对老用户配置的影响**：无。`_holdOpen` 不落盘。

### 3.8 入场动画（P0-7）

| 对象 | 属性 | 时长 | 延迟 | 起止 |
|---|---|---|---|---|
| `PanelRoot` | `Opacity` | 150ms | 0 | 0 → 1（**只有淡入，无 transform**） |
| `Head` | `Opacity` + `TranslateTransform.Y` | 190ms | 0 | (0, −7) → (1, 0) |
| `Body` | 同上 | 190ms | **10ms** | 同上 |
| `Foot` | 同上 | 190ms | **20ms** | 同上 |

- 缓动：`BarTokens.Anim.Ease()`（`QuinticEase EaseOut`）。
- 总时长 `max(150, 20+190) = 210ms ≤ 220ms` ✓
- 关闭条件（两个都开才播）：`BarSettings.Animations`（既有用户开关）**且** `SystemParameters.ClientAreaAnimation`（WPF 侧的"减少动态效果"，项目里 `GestureMenuWindow.Cascade.cs:385` 已有同款用法）。
- **面板内部重画不重播**：动画只在 `Show()` 后的第一次 `Loaded` 触发；换类/打字只改 `ItemsSource`，不碰这三段的 transform（QA 那句"每敲一个字就抖一下"的对应防御）。

---

## 4. 文件清单

### 4.1 新增（12）

| # | 路径 | 一句话职责 |
|---|---|---|
| N1 | `src/InputPlus/Core/Bar/BarTokens.cs` | 代码侧令牌：动画时长/缓动、面板与格子几何算式、泵批量、19 个资源键名常量 |
| N2 | `src/InputPlus/Core/Bar/BarGroups.cs` | `BarEngineGroup` 枚举 + 27 分类→大类查表 + 四类计数（`Unknown` 兜底） |
| N3 | `src/InputPlus/Core/Bar/BarRecent.cs` | `Recent` 列表 → 可显示的 `BarEngineItem` 序列（跳未知/跳分隔线/夹 `RecentMax`） |
| N4 | `src/InputPlus/Core/Bar/BarHoldCounter.cs` | 计数式抑制位（Acquire/Release/IsHeld，下限 0），纯逻辑可自检 |
| N5 | `src/InputPlus/Core/Bar/BarIconPump.cs` | `DispatcherTimer` 分批图标解码队列（16ms × 6 张，去重、可清空） |
| N6 | `src/InputPlus/Core/Bar/PanelChunker.cs` | 纯函数：`ColumnsFor(innerWidth)` + `Chunk<T>(items, cols)` 切行 |
| N7 | `src/InputPlus/UI/Controls/BarCellTile.xaml` | 一颗格子：20px 图标 + 12px 名字（单行省略）+ 右上角角标 + 悬停/按下态 |
| N8 | `src/InputPlus/UI/Controls/BarCellTile.xaml.cs` | 格子的 DependencyProperty（`Cell`）与图标到位后的换图逻辑 |
| N9 | `src/InputPlus/UI/Windows/BarGridWindow.Panel.cs` | 面板 partial：建源、筛选、切行、图标泵接线、右键/单击、`DescribePanel()` |
| N10 | `src/InputPlus/UI/Windows/BarGridWindow.Pages.cs` | 旧竖列表 partial：原 `BuildRows`/`ApplyFilter`/`ToggleRow`/页选择器整体搬家 |
| N11 | `src/InputPlus/SelfTest.BarPanel.cs` | 新增断言：映射 683/68/26/777、23/3/1/27、搜索命中 780、Recent 同一实例、抑制位计数 |
| N12 | `tools/check-bar-tokens.ps1` | 两档扫：`BarGridWindow.xaml`/`BarCellTile.xaml` 整文件 + 其余 XAML 只看 `git diff` 新增行；`FontSize=`/`#RRGGBB`/裸 `CornerRadius` 命中即 fail |

### 4.2 修改（13）

| # | 路径 | 一句话职责 |
|---|---|---|
| M1 | `src/InputPlus/Theme/Light.xaml` | +7 个浅色令牌（`OverlayRowActive`、`Kind*Fg/Bg`） |
| M2 | `src/InputPlus/Theme/Dark.xaml` | +7 个深色同名令牌 |
| M3 | `src/InputPlus/Theme/Controls.xaml` | +12 个与主题无关的尺寸/字号/圆角令牌 |
| M4 | `src/InputPlus/Core/Bar/BarStrings.cs` | +面板文案（全部/网页/软件/快捷键/动作/最近使用/没找到/共 N 个/全部引擎/我的页） |
| M5 | `src/InputPlus/Core/Bar/BarSettings.cs` | +`PanelWidth`/`PanelHeight`（**0 = 没设过**）、`EnsureDefaults` 只夹非 0、`Clone` 手写兜底补两行 |
| M6 | `src/InputPlus/Core/Bar/BarCatalog.cs` | **只加** `TryGetCachedIcon(item,size,out icon)` 只读辅助（解析四档一行不动） |
| M7 | `src/InputPlus/Core/Bar/BarService.cs` | +`SurfaceHandle` / `TryGetSurfaceRect`；`OnGridRequested` 去掉重复的 HoldOpen 一对 |
| M8 | `src/InputPlus/UI/Windows/BarGridWindow.xaml` | 整体重写：无边框圆角窗 + 头/筛/身/尾四行 + 页签 + 抓手 + 两个宿主（块列表 / 旧列表） |
| M9 | `src/InputPlus/UI/Windows/BarGridWindow.xaml.cs` | 页签装配、默认页签裁决、Esc、尺寸记忆读写、定位翻转、`DescribePages()` 扩成 `DescribePanel()` |
| M10 | `src/InputPlus/UI/Windows/SelectionBarWindow.xaml.cs` | `_holdOpen`→`BarHoldCounter`、抑制期间不渐隐、`ShowRecent()` 改调 `BarRecent.For` |
| M11 | `src/InputPlus/UI/RenderTools.cs` | `RunBarGrid` 支持 `INPUTPLUS_PANEL_TAB=grid|pages` 指定出图页签；日志改打 `DescribePanel()` |
| M12 | `src/InputPlus/SelfTest.cs` | 注册 `TestBarPanel*` 共 5 个用例 |
| M13 | `CHANGELOG.md` | 1.8.16 条目：面板重做、四块表面令牌、两处行为变化（单击执行、页签默认） |

> 不在清单里的文件**不许动**：`Assets/bar-engines.json`、`tools/convert-qa-engines.py`、`*.csproj`、`BarIcons.cs`、`QaNative.cs`、`BarExecutor.cs`。

---

## 5. 数据结构与接口

### 5.1 `BarTokens`（N1）

```csharp
namespace InputPlus.Core.Bar;

/// <summary>四块表面共用的代码侧令牌。XAML 拥有的值**不在这里重复声明**。</summary>
public static class BarTokens
{
    /// <summary>XAML 资源键名。C# 侧 TryFindResource 必须用这些常量，写错字符串是静默失效。</summary>
    public static class Keys
    {
        public const string OverlayRowActive = "Brush.OverlayRowActive";
        public const string KindSearchFg      = "Brush.KindSearchFg";
        public const string KindSearchBg      = "Brush.KindSearchBg";
        public const string KindOpenFg        = "Brush.KindOpenFg";
        public const string KindOpenBg        = "Brush.KindOpenBg";
        public const string KindHotkeyFg      = "Brush.KindHotkeyFg";
        public const string KindHotkeyBg      = "Brush.KindHotkeyBg";
        public const string RadiusPanel       = "Radius.Panel";
        public const string RadiusCell        = "Radius.Cell";
        public const string SizeCaption       = "Size.Caption";
        public const string SizeBodySmall     = "Size.BodySmall";
        public const string CellHeight        = "Bar.Cell.Height";
        public const string CellIcon          = "Bar.Cell.Icon";
        public const string CellMinWidth      = "Bar.Cell.MinWidth";
        public const string PillHeight        = "Bar.Pill.Height";
        public const string BadgeHeight       = "Bar.Badge.Height";
        public const string Space1            = "Space.1";
        public const string Space2            = "Space.2";
        public const string Space3            = "Space.3";
    }

    /// <summary>格子几何（DIP）。与 Theme/Controls.xaml 的 Bar.Cell.* 同值 —— 改一处必须改两处，靠 check-bar-tokens.ps1 提醒。</summary>
    public static class Cell
    {
        public const double Height   = 32;
        public const double Icon     = 20;
        public const double MinWidth = 120;
        public const double Gap      = 4;
        public const double PadLeft  = 6;
        public const double PadRight = 8;
    }

    public static class Row
    {
        /// <summary>行高 = 格子高 + 行间距。虚拟化按这个值算滚动偏移。</summary>
        public const double Height = Cell.Height + Cell.Gap;   // 36
    }

    public static class Panel
    {
        public const double Padding       = 12;
        public const double HeadHeight    = 32;
        public const double HeadGap       = 10;
        public const double PillRowHeight = 24;
        public const double BodyHeight    = 400;   // 11 行 × 4 列 = 44 颗；有最近使用时空出 56 → 9 行 = 36 颗
        public const double BodyMinHeight = 288;   // MinHeight 420 时的高度，8 行
        public const double FootGap       = 9;
        public const double FootHeight    = 22;
        public const double DefaultWidth  = 560;
        public const double DefaultHeight = Padding * 2 + HeadHeight + HeadGap + PillRowHeight
                                          + HeadGap + BodyHeight + FootGap + FootHeight;  // 532
        public const double MinWidth      = 520;
        public const double MinHeight     = 420;
        public const double MaxWidth      = 720;
        /// <summary>滚动条让位宽（Theme 的 ScrollBarWidth=7，这里留 8）。</summary>
        public const double ScrollGutter  = 8;
    }

    public static class Anim
    {
        public const int    PanelFadeMs  = 150;
        public const int    PanelRiseMs  = 190;
        public const int    BodyDelayMs  = 10;
        public const int    FootDelayMs  = 20;
        public const double RiseOffsetY  = -7;
        /// <summary>QA 的 cubic-bezier(.22,1,.36,1) 的 WPF 对应物。</summary>
        public static System.Windows.Media.Animation.IEasingFunction Ease()
            => new System.Windows.Media.Animation.QuinticEase
               { EasingMode = System.Windows.Media.Animation.EasingMode.EaseOut };
    }

    public static class Pump
    {
        public const int Batch  = 6;
        public const int TickMs = 16;
    }

    public static class Badge
    {
        public const double Height   = 15;
        public const double MinWidth = 15;
        public const double Top      = 2;
        public const double Right    = 3;
    }
}
```

### 5.2 `BarGroups`（N2）

```csharp
namespace InputPlus.Core.Bar;

/// <summary>面板的四大类。<c>Unknown</c> 只应出现在数据出错时（自检会断言它为 0）。</summary>
public enum BarEngineGroup { Web, App, Hotkey, Action, Unknown }

public static class BarGroups
{
    /// <summary>27 个分类标题 → 大类。**唯一的判定来源**，不要按 Kind 猜。</summary>
    public static IReadOnlyDictionary<string, BarEngineGroup> Map { get; }

    /// <summary>一条属于哪一类。动作按 <see cref="BarEngineItem.IsAction"/> 判，其余查 <see cref="Map"/>。</summary>
    public static BarEngineGroup Of(BarEngineItem item);

    /// <summary>胶囊文字：全部 / 网页 / 软件 / 快捷键（来自 BarStrings，便于本地化）。</summary>
    public static string PillTitle(BarEngineGroup group);

    /// <summary>某一类下有哪些分类标题（按 BarCatalog.Categories 的原顺序）。</summary>
    public static IReadOnlyList<string> CategoryTitles(BarEngineGroup group);

    /// <summary>条目计数：(网页, 软件, 快捷键, 动作, 未知)。自检断 683/68/26/3/0。</summary>
    public static (int Web, int App, int Hotkey, int Action, int Unknown) Counts();

    /// <summary>分类计数：(网页, 软件, 快捷键)。自检断 23/3/1。</summary>
    public static (int Web, int App, int Hotkey) CategoryCounts();
}
```

### 5.3 `BarRecent`（N3）

```csharp
namespace InputPlus.Core.Bar;

public static class BarRecent
{
    /// <summary>
    /// 把 <see cref="BarSettings.Recent"/> 投影成可显示的条目：保持顺序、跳过解析不到的名字与分隔线、
    /// 截断到 <paramref name="max"/>（0 = 用 <see cref="BarSettings.RecentMax"/>）。
    /// 横条右键与面板「最近使用」**必须**都调这一个方法。
    /// </summary>
    public static List<BarEngineItem> For(BarSettings? bar, int max = 0);
}
```

### 5.4 `BarHoldCounter`（N4）

```csharp
namespace InputPlus.Core.Bar;

/// <summary>
/// 计数式"钉住"信号。为什么不是 bool：持有者已经有两个（BarService 开窗、窗口自己），
/// bool 下先放手的人会把后放手的也放掉。下限 0（多余的 Release 无害）。
/// </summary>
public sealed class BarHoldCounter
{
    public int Count { get; }
    public bool IsHeld => Count > 0;
    public int Acquire();
    public int Release();
    public void Reset();
}
```

### 5.5 `BarIconPump`（N5）

```csharp
using System;
using System.Windows.Media.Imaging;
using System.Windows.Threading;

namespace InputPlus.Core.Bar;

/// <summary>
/// 分批图标解码队列。为什么需要它：面板首屏要摆 ~40 张图，而一张 webp 要走
/// Rust 解码 + PNG 重编码 + WPF 帧解码，40 张同步做必然冲破 200ms。
/// 这里把解码摊到 16ms 一档，每档最多 <see cref="BarTokens.Pump.Batch"/> 张，
/// 期间 UI 线程照常响应 —— 于是"面板可见"与"图标就绪"解耦。
/// </summary>
public sealed class BarIconPump : IDisposable
{
    public BarIconPump(Dispatcher dispatcher, int batch = BarTokens.Pump.Batch, int tickMs = BarTokens.Pump.TickMs);

    public int Pending { get; }

    /// <summary>入队。同一 key 重复入队只保留第一次；<paramref name="load"/> 在 UI 线程上跑（读盘也在 UI 线程，不引线程）。</summary>
    public void Enqueue(string key, Func<BitmapSource?> load, Action<BitmapSource?> done);

    /// <summary>清空待办（换筛选/关窗时调，避免给已经不在列表里的格子填图）。</summary>
    public void Clear();

    /// <summary>自检用：立刻排空一批（不依赖计时器）。</summary>
    internal int DrainOnceForTest(int max = int.MaxValue);

    public void Dispose();   // 停计时器 + 清队列
}
```

> 为什么**不**开后台线程：`BarCatalog.IconFor` 里含 `RenderTargetBitmap`/`FormattedText`（字母徽标），跨线程创建视觉对象是另一类坑；而 `IconCache` 已有 lock，开线程收益只有几十毫秒，不值得。

### 5.6 `PanelChunker`（N6）

```csharp
namespace InputPlus.Core.Bar;

public static class PanelChunker
{
    /// <summary>
    /// 给定 body 内可用宽，算列数：<c>floor((width + gap) / (minWidth + gap))</c>，下限 1。
    /// 528 → 4；688 → 5。
    /// </summary>
    public static int ColumnsFor(double innerWidth,
                                 double minCellWidth = BarTokens.Cell.MinWidth,
                                 double gap = BarTokens.Cell.Gap);

    /// <summary>把扁平列表按列数切成行（纯函数，自检直接喂 int 列表）。</summary>
    public static List<IReadOnlyList<T>> Chunk<T>(IReadOnlyList<T> items, int columns);
}
```

### 5.7 面板的 UI 模型（N7/N8/N9）

```csharp
namespace InputPlus.UI.Windows;

/// <summary>一颗格子。图标懒加载：<see cref="Icon"/> 为 null 时模板画字母徽标。</summary>
internal sealed class PanelCell : System.ComponentModel.INotifyPropertyChanged
{
    internal PanelCell(BarEngineItem item, BarEngineGroup group, bool inBar, bool hasText);

    internal BarEngineItem Item { get; }
    public string Name { get; }
    public string Initial { get; }                 // 字母徽标（Icon 未到位时显示）
    public string Badge { get; }                   // "搜" / "开" / "键" / ""
    public string BadgeKey { get; }                // Keys.KindSearchFg 等；"" = 无角标
    public System.Windows.Media.Imaging.BitmapSource? Icon { get; }
    public bool Runnable { get; }
    public double Opacity { get; }                 // Runnable ? 1 : 0.45
    public bool InBar { get; set; }
    public string InBarMark { get; }               // "●" / ""
    internal bool IconRequested { get; set; }

    internal bool Matches(string query);
    internal void RefreshRunnable(bool hasText);
    internal void SetIcon(System.Windows.Media.Imaging.BitmapSource? icon);
    public event System.ComponentModel.PropertyChangedEventHandler? PropertyChanged;
}

/// <summary>列表里的一个"块"：分组标题 / 一行格子 / 空态。</summary>
internal abstract class PanelBlock { }

internal sealed class PanelTitleBlock : PanelBlock
{
    internal PanelTitleBlock(string text, bool accent);   // accent = 「最近使用」那一块
    public string Text { get; }
    public bool Accent { get; }
}

internal sealed class PanelRowBlock : PanelBlock
{
    internal PanelRowBlock(int index, IReadOnlyList<PanelCell> cells, int columns);
    public int Index { get; }
    public IReadOnlyList<PanelCell> Cells { get; }
    public int Columns { get; }
}

internal sealed class PanelEmptyBlock : PanelBlock
{
    internal PanelEmptyBlock(string query);
    public string Query { get; }
}
```

### 5.8 面板 partial 的对外面（N9）

```csharp
public partial class BarGridWindow
{
    // ── 状态 ──
    private BarEngineGroup? _activeGroup;          // null = 全部
    private int _columns;                          // 由 body 宽算，SizeChanged 时重算
    private readonly List<PanelCell> _source = new();   // 780 条，开窗建一次
    private readonly List<PanelCell> _view = new();     // 当前筛选结果
    private readonly BarIconPump _pump;

    // ── 装配 ──
    private void BuildPanelSource();               // BarCatalog.Everything → _source
    private void BuildPills();                     // 4 颗胶囊
    private void ApplyPanelFilter();               // _view + 切行 + ItemsSource
    private void Rechunk();                        // 列数变了只重切行
    private void RequestVisibleIcons();            // 可见块 + 缓存 2 行 → _pump.Enqueue
    private void ShowEmpty(string query);          // 0 命中占位

    // ── 交互 ──
    private void OnPillClick(BarEngineGroup? group);
    private void OnCellLeftUp(PanelCell cell);     // 执行 + RememberRecent + RequestSave
    private void OnCellRightDown(PanelCell cell);  // 加入/移出 Bar.Items + RequestSave
    private void OnSearchFocus(bool got);          // 140 ↔ 180 宽度动画

    // ── 取证 ──
    internal string DescribePanel();               // 给 --bar-grid-shot 的日志
}
```

### 5.9 其余签名

```csharp
// BarCatalog（M6）—— 只读辅助，不动解析链
internal static bool TryGetCachedIcon(BarEngineItem item, int size, out BitmapSource? icon);

// BarService（M7）
internal IntPtr SurfaceHandle { get; }
internal bool TryGetSurfaceRect(out InputPlus.Core.Interop.NativeMethods.RECT rect);

// BarSettings（M5）
/// <summary>面板宽（DIP）。0 = 没设过 → 用 BarTokens.Panel.DefaultWidth。**不写回默认值**。</summary>
public int PanelWidth  { get; set; } = 0;
public int PanelHeight { get; set; } = 0;

// BarStrings（M4）新增常量
public const string PanelTabAll   = "全部引擎";
public const string PanelTabPages = "我的页";
public const string GroupWeb      = "网页";
public const string GroupApp      = "软件";
public const string GroupHotkey   = "快捷键";
public const string GroupAll      = "全部";
public const string GroupAction   = "动作";
public const string RecentTitle   = "最近使用";
public const string PanelEmptyFormat     = "没找到「{0}」";
public const string PanelEmptyHint       = "换个词，或点「全部」看全部引擎";
public const string PanelTotalFormat     = "共 {0} 个引擎";
```

---

## 6. 任务列表（有序，可直接派工）

> 依赖链：`T1 → T2 → T3 → T4 → T5`。其中 **T5 的横条侧代码只依赖 T2**，可与 T3/T4 并行；只有"端到端验收"那一步需要 T4 完成。

| ID | 任务 | 源文件 | 依赖 | 优先级 |
|---|---|---|---|---|
| **T1** | **令牌层落地**：`Light.xaml`/`Dark.xaml` 各加 7 个颜色令牌；`Controls.xaml` 加 12 个尺寸/字号/圆角令牌；新建 `BarTokens.cs`（含 19 个键名常量 + 几何/动画/泵常量）。**先做这一步**，后面三个任务的 XAML 才有东西可引用 | M1 `Theme/Light.xaml`、M2 `Theme/Dark.xaml`、M3 `Theme/Controls.xaml`、N1 `Core/Bar/BarTokens.cs` | — | P0 |
| **T2** | **Core 逻辑与配置**：`BarEngineGroup`+27 分类查表+计数；`BarRecent.For`；`BarHoldCounter`；`BarIconPump`；`PanelChunker`；`BarSettings` 加 `PanelWidth/PanelHeight`（0=没设过，`EnsureDefaults` 只夹非 0，`Clone` 手写兜底补两行）；`BarCatalog.TryGetCachedIcon`；`BarService` 加 `SurfaceHandle`/`TryGetSurfaceRect` 并删掉 `OnGridRequested` 里重复的 `HoldOpen` 一对；`BarStrings` 加 11 条面板文案 | N2 `BarGroups.cs`、N3 `BarRecent.cs`、N4 `BarHoldCounter.cs`、N5 `BarIconPump.cs`、N6 `PanelChunker.cs`、M5 `BarSettings.cs`、M6 `BarCatalog.cs`、M7 `BarService.cs`、M4 `BarStrings.cs` | T1 | P0 |
| **T3** | **面板 UI 主体**：`BarGridWindow.xaml` 整体重写（无边框圆角窗、头 32/筛 24/身 400/尾 22、页签条、自绘抓手、两个宿主 + 空态）；新建 `BarCellTile`（20px 图标 + 12px 名字单行省略 + 15px 角标 `IsHitTestVisible=False` + 悬停/按下态全走令牌）；`BarGridWindow.Panel.cs` 完成建源/筛选/切行/图标泵接线/单击执行/右键加入/0 命中占位。**此任务结束时窗口只有一个页签（网格浏览器），旧列表暂时不编译进去** | M8 `BarGridWindow.xaml`、N7 `BarCellTile.xaml`、N8 `BarCellTile.xaml.cs`、N9 `BarGridWindow.Panel.cs` | T2 | P0 |
| **T4** | **双页签 + 旧列表迁移 + 出图**：把原竖列表那一整套（`BuildRows`/`BuildCategories`/`ApplyFilter`/`ToggleRow`/`InitPages`/`OnPageChanged`/`RowAt`/`BarGridRow`）**原样搬**到 `BarGridWindow.Pages.cs`；`BarGridWindow.xaml.cs` 装配页签（`GridPages` 空 → 不显示）、裁决默认页签（有页→我的页、没页→全部引擎）、Esc 两段式、尺寸记忆读写 + 定位翻转、`DescribePanel()`；`RenderTools.RunBarGrid` 支持 `INPUTPLUS_PANEL_TAB` | M9 `BarGridWindow.xaml.cs`、N10 `BarGridWindow.Pages.cs`、M11 `RenderTools.cs` | T3 | P0 |
| **T5** | **横条抑制位 + 全链路验收**：`SelectionBarWindow` 把 `_holdOpen` 换成 `BarHoldCounter`、`_awayTimer` 里抑制期间跳过 `UpdateDim()`、`ShowRecent()` 改调 `BarRecent.For`；补 `SelfTest.BarPanel.cs` 的 5 个用例并在 `SelfTest.cs` 注册；跑 `tools/check-bar-tokens.ps1`；跑全量 `--selftest` 与 3 张出图；写 `CHANGELOG.md` | M10 `SelectionBarWindow.xaml.cs`、N11 `SelfTest.BarPanel.cs`、M12 `SelfTest.cs`、N12 `tools/check-bar-tokens.ps1`、M13 `CHANGELOG.md` | T2（横条侧）/ T4（验收） | P0 |

### 6.1 T5 要写的 5 个自检用例（验收口径）

| 用例 | 断言 |
|---|---|
| `TestBarPanelGroupMap` | 网页/软件/快捷键 = `683/68/26`，合计 `777`；分类 `23/3/1` 合计 `27`；`Unknown == 0`；每个分类标题都在 `Map` 里且 `Map.Count == 27` |
| `TestBarPanelSearchCoversAll` | 遍历 `BarCatalog.Everything`(780)，每条的 `Name` 作为 query 至少命中自己（`PanelCell.Matches` 语义）；再断言 `Actions` 三条也在范围内 |
| `TestBarPanelRecentShared` | `BarRecent.For(bar)` 与"面板拿到的那个 `bar`"是同一实例（`ReferenceEquals`）；`Recent` 里塞一个不存在的名字 → 被跳过而不是抛；`RecentMax=3` 时截到 3 |
| `TestBarHoldCounter` | 两次 Acquire → `IsHeld`；一次 Release → 仍 `IsHeld`；再 Release → 不 held；再 Release 一次 → `Count == 0` 不越界 |
| `TestBarPanelChunker` | `ColumnsFor(528)==4`、`ColumnsFor(688)==5`、`ColumnsFor(100)==1`；`Chunk(780 项, 4)` → 195 行，最后一行 4 项，总数守恒 |

### 6.2 每任务完成时的自检门槛

| 任务 | 门槛 |
|---|---|
| T1 | `dotnet build` 绿；`check-bar-tokens.ps1` 绿（此时还没新 XAML，等于空跑） |
| T2 | `--selftest --only=Bar` 全绿（含新增 5 用例中与 Core 有关的 4 个） |
| T3 | `--bar-grid-shot` 出图 + 人工核对：≥4 列、角标三色、`INPUTPLUS_DATA` 沙箱 |
| T4 | 有页/无页两份配置各出一次图；页签只在有页时出现 |
| T5 | **全量 `--selftest` ≥ 9375 通过 / 0 失败**；`check-bar-tokens.ps1` 绿；3 张图目视 |

---

## 7. 风险与回滚

| # | 风险 | 触发迹象 | 缓解 | 回滚 |
|---|---|---|---|---|
| **R1** | **自检基线掉下来**（9375 → 更低）。最可能被碰红的旧断言：`TestBarClone`（断"副本 `Recent` 不是同一个 List"）、`TestBarSettingsRoundTrip`（字段往返）、`TestBarGridCell`（≡ 不占 `Items` 名额）、`TestBarSeparator` | `--selftest` 出现失败行 | 新增字段一律加进 `Clone()` 的手写兜底（那段注释已经写明"漏一个的症状是点取消之后字段回退"）；`BarGridWindow` 的公开成员（`CurrentItems`/`DescribePages`）签名保持不变 | 五个任务各自独立提交：T1/T2 是**纯增量**（只加不改语义），T3/T4 只碰一个窗口，T5 只碰一个文件。任一任务红 → `git revert` 那一个提交，其余四个仍可独立成立（T3 之前窗口还是旧的） |
| **R2** | **出图被单实例拦掉**：程序在跑时 `--bar-grid-shot` 静默返回 0、**不出图**，验收会误以为通过 | 退出码 0 但 PNG 的 mtime 没变 | 出图三步走：① 先关掉正在运行的 Input-Plus（`tasklist \| findstr InputPlus`）；② `INPUTPLUS_DATA=<沙箱目录>` 同时给；③ **必须核对 PNG 的 mtime/大小变化**，不看退出码 | 出图只是取证手段，不影响代码。取证失败时改用 `--bar-shot`（横条那条路已验证）+ 手工核对 XAML |
| **R3** | **行级虚拟化的滚动手感**：`ScrollUnit=Pixel` 下 `VirtualizingStackPanel` 的滚动偏移按"行高 36 DIP"对齐，150% DPI 时一格 = 54 物理像素，滚轮可能出现"一格一格跳" | 用户反馈"滚起来不跟手" | `CacheLengthUnit=Item` + `CacheLength=2,2` 预取两行；`ScrollUnit=Pixel` 而非默认 `Item` | 改回 `ScrollUnit=Item`（滚动手感退化但绝不卡）；再不行把 `Panel.Row.Height` 从 36 提到 40（多 4px 行距，观感差别很小） |
| **R4** | **透明窗口 + 自绘圆角在 Win10 的表现**：`AllowsTransparency=True` 走软件渲染，`PanelRoot` 的 12 圆角外是真正的透明（正确），但 40 颗格子 + 40 张小位图在软件渲染下可能掉帧 | 拖动窗口/滚动时 CPU 尖峰 | 与横条同一套（横条已经这么干了，7~20 个图标无压力）；面板只多 20 颗 | 去掉 `AllowsTransparency`，改成 `WindowStyle=None` + 直角（观感退化一档，功能全在） |
| **R5** | **图标缓存无上限**：用户把全表滚一遍 → 780 张进 `IconCache` | 常驻内存涨 | 实测平均 2.7KB/张、最大 256²（≈17 张），全量约 8~15MB，在 30MB 内；面板只解可见行 | 给 `IconCache` 加"超过 N 条清一半"的 LRU（`BarCatalog.ClearIconCache()` 已存在，是最粗暴的兜底） |
| **R6** | **`PanelWidth/PanelHeight` 写回默认值**（本项目已知坑：`settings.json` 已存在时新字段不会回写默认值） | 老用户升级后第一次保存，文件里突然出现 `"panelWidth": 560` | 字段默认 **0 = 没设过**，`EnsureDefaults` **只在非 0 时夹取**，绝不把 560 写进老用户的文件；读取侧 `w <= 0 ? DefaultWidth : w` | 无（这一条是设计约束，不是开关） |

### 7.1 两处对老用户可见的行为变化（必须写进 CHANGELOG）

| 变化 | 现状 | 目标 | 为什么必须变 |
|---|---|---|---|
| 执行方式 | 旧网格页**双击**执行 | **单击**执行（两个页签一致） | PRD §5.3.3「单击格子 = 执行（和横条一致）」；双击语义在横条上根本不存在 |
| 默认页签 | 只有一屏（页内容或横条内容） | `GridPages` 非空 → 默认「我的页」（= 老样子）；为空 → 「全部引擎」 | 老用户打开 `≡` 看到的还是原来那一屏 + 一个多出来的「全部引擎」页签；新用户直接看到新面板 |

---

## 8. 待明确（2 条，各带默认值）

| # | 问题 | 默认值（不回答就按这个做） |
|---|---|---|
| **Q1** | **面板里点格子要不要写「最近使用」？** PRD §2.2.1 说"`Recent` 写入时机保持现状"，但现状里**只有横条**会写；面板是新表面，不写的话「最近使用」这一栏永远不会因为面板的使用而变化（用户会觉得那栏是死的） | **写**。用与横条 `OnPickedMany` **完全相同**的两个调用（`bar.RememberRecent(name)` + `SettingsStore.RequestSave(host.Settings)`），但不走 `OnPickedMany`（那会把横条收掉）。理由：PRD 那条约束的原文是"不改现有写入时机"，新增一个表面按同一规则写，是"沿用"不是"改" |
| **Q2** | **Esc 是"直接关"还是"先清词再关"？** PRD §5.3.5 写"Esc 关闭面板"，P2-1 也写"Esc 关闭" | **两段式**：有搜索词 → 第一次清空（停在当前大类），无词 → 关闭。理由：面板里唯一会输入的就是搜索框，输入场景下 Esc 的第一语义是"撤销这串输入"；两段式下"Esc 能关"依然成立 |

---

## 附 A：四块表面 → 令牌对照（复核 P0-6 用）

| 语义 | 横条 | 更多引擎面板 | 网格页（我的页） | 右键菜单 + 悬停提示 |
|---|---|---|---|---|
| 外框圆角 | `corner + pad`（用户可调，冻结） | `Radius.Panel` | `Radius.Panel` | `Radius.Cell` |
| 卡片/格子圆角 | `corner`（冻结） | `Radius.Cell` | `Radius.Cell` | `Radius.Row` |
| 控件高 | `IconSize`（冻结） | `Bar.Cell.Height` 32 | `Bar.Cell.Height` 32 | 24（菜单行，冻结） |
| 浮层底 | `Alpha` × 主题底色（冻结） | `Brush.OverlayCard` | `Brush.OverlayCard` | `Brush.OverlayCard` |
| 描边 | `Brush.OverlayBorder` | `Brush.OverlayBorder` | `Brush.OverlayBorder` | `Brush.OverlayBorder` |
| 主文字 | `Brush.OverlayText` | `Brush.OverlayText` | `Brush.OverlayText` | `Brush.OverlayText` |
| 次文字 | `Brush.OverlayTextSecondary` | `Brush.OverlayTextSecondary` | `Brush.OverlayTextSecondary` | `Brush.OverlayTextSecondary` |
| 悬停 | `Brush.OverlayRowHover` | `Brush.OverlayRowHover` | `Brush.OverlayRowHover` | `Brush.OverlayRowHover` |
| 按下 | —（冻结，不加） | `Brush.OverlayRowActive` | `Brush.OverlayRowActive` | `Brush.OverlayRowActive` |
| 字号 | 不涉及 | `Size.Caption` / `Size.BodySmall` | 同 | 同 |

## 附 B：验收清单（照着打勾）

- [ ] `--selftest` ≥ **9375 通过 / 0 失败**，且 5 个新用例在列
- [ ] `tools/check-bar-tokens.ps1` 退出码 0（整文件档 2 个 + 新增行档：`FontSize=` / `#RRGGBB` / 裸 `CornerRadius` 新增 0 处）
- [ ] `INPUTPLUS_DATA=<沙箱> --bar-grid-shot out.png` 出图，且 PNG mtime 变化
- [ ] 图里：每行 ≥4 颗、首屏 ≥36 颗、角标三色可辨、最近使用在顶部（有数据时）
- [ ] 点「网页」只剩 23 分类；点回「全部」恢复；搜索 `bili` 命中且清空后胶囊不变
- [ ] 有 3 个自定义页的配置：页签出现、默认落在「我的页」、`PageBox` 与勾选语义不变
- [ ] 无页配置：页签不出现
- [ ] 面板开着时横条**不消失、不渐隐**；关掉后 `IdleHideSecs` 恢复计时
- [ ] 深浅色切换时面板颜色跟着变（不用重开）
- [ ] `CHANGELOG.md` 写了"单击执行""默认页签"两处行为变化
