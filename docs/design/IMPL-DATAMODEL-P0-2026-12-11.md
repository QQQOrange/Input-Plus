# 数据模型层 + P0 七条：实现级任务拆解

- 日期：2026-12-11
- 路线：**A′（IP 原生）** —— UI 继续 WPF/XAML，内核继续用 `src/ipqa` 的 C ABI；**不引入 WebView2、不做双壳、不拆 qa-core**
- 范围：数据模型层 + P0-1 ~ P0-7。**P0-8（AI 抠图）本次不做**，现有闭式抠图 `ipqa_matte` 一行不动
- 仓库：`D:\Local AI\git\Input-Plus源代码`，主工程 `src/InputPlus`（.NET 10 / WPF / net10.0-windows）
- 语义参照：`D:\Local AI\git\Quick Achieve 源代码`（**只读，不复制任何代码进来**）
- 本文件性质：**只描述要改什么、怎么改、怎么验**。不含任何 `.cs/.xaml/.csproj` 改动。

> 所有路径都已用 Glob/Read 核实存在（见附录 B）。凡标「需工程师现场确认」的，是我没能从代码里得出结论的地方，**不要猜**。

---

## 0. 摘要（先看这一段）

| 项 | 值 |
|---|---|
| 任务数 | **5 个**（T01~T05）。T04 内部再分 3 个可独立提交/回退的工作项 |
| 总人日 | **约 25 人日**（3.5 + 4.5 + 3.5 + 7.5 + 6.0） |
| 第一批 | **只有 T01**：数据模型 + 迁移 + 存取 + 自检。不碰任何 UI，做完项目可编译、全量自检绿 |
| 落地进度（2026-12-11） | T01 `70d03f0` ✅ / T02 `a0eed76` ✅ / T04 `b5f811d`+`688c448`+`59f7f8a` ✅ / T03 `47e638b` ✅ / T05 `3bfc5f1`+`76b297e`+`84c4717`+`48b898d` ✅ / 收尾 `3d6a5f8`（固定项六处 `Value`→`Target`）。自检 9455 → **10130**，0 失败。**P0-7 条全部落地，P0-8（AI 抠图）明确不做** | |
| 顶层设计决定 | **不改变 `BarSettings.Items` 的类型**（保留 `List<string>`），把它重载为"稳定 id 列表"；新增三张强类型语义表；运行时由一个解析器合成。理由见 §1.1 |
| 最可能翻车 ① | `MergeKeepingSeparators` + `BarEnginePicker.SelectedNames()` 的组合会把 `c:`/`g:` 条目**静默抹掉**（改一次透明度，自定义引擎和直达条目集体消失） |
| 最可能翻车 ② | 26 条 hotkey 里 `win+.` 与 `win+plus` 在 `KeyName.VkOf` 里解析不出 → `CustomKeyRunner.ResolveCombo` 返回 `vk=0` → `SendCombo` 直接 `return`，**点了没反应且零日志** |

### 0.1 勘误（2026-12-11，T01~T03 落地后由架构师只读核查得出）

本文档写在动手之前，下面 8 条已被代码证伪。**按本文档施工前先读这一段**，否则会照着不存在的字段/入口做。

| # | 原文说法 | 实际情况 |
|---|---|---|
| 1 | T03「依赖 T01 的 `GridPage` 5 个新字段」 | 假。T01 没碰 `GridPage`，字段由 T03 自己加（`47e638b`） |
| 2 | T05「依赖 T01 给 `QEntry` 加的 6 个字段」 | 假。T01 没碰 `QEntry`，字段由 T05 自己加 |
| 3 | 隐含前提「T01 后横条与网格页都走 `BarEntries.Resolve`」 | 假。网格页建源是 `BarCatalog.Everything` + `names.Contains(item.Name)`，页里放不进 `c:`/`g:`（T03 已修） |
| 4 | P0-3 措辞「网格页是独立弹窗」 | 半假。独立 HWND 是真的，但入口唯一（横条 ≡）、定位依赖横条矩形、生命周期挂在横条 hold 计数上 |
| 5 | §3「把尺寸参数落到页上」 | 前提为假。编辑器无任何行列控件、`GridPage` 无承载字段（T03 已补） |
| 6 | 验收点 3「用 `--grid-pages-shot` 对比」 | 工具存在但只拍**编辑器**；格子那一屏要用 `--bar-grid-shot` |
| 7 | P0-7 富媒体「收藏已能挂图片/富文本」 | 假。无 blob 目录、无内容哈希去重、无富文本落地 |
| 8 | 「收藏有层级分组」 | 假。`Group` 是单级 `string`，设置页是平表 4 列，没有树 |

另有一条**工具层**的坑，不属本文档范围但会误导验收：`--grid-pages-shot` / `--bar-grid-shot` 结束时走
`Environment.Exit`，跳过正常收尾，于是**下一次**启动会写一份 `crash-context-*.log` 说"上次运行没有正常退出"。
连跑两次即可复现（第一次 rc=0 无文件，第二次 rc=0 却有一份）。看到它不等于程序崩了。

---

## 1. 数据模型设计（本次核心）

### 1.1 为什么**不**把 `Items` 改成 `List<BarEntry>`（这是本设计最关键的一次取舍）

候选方案 A：`Items` 从 `List<string>` 改成 `List<BarEntry>`，配一个多态 `JsonConverter`（读时既认字符串也认对象）。

**否掉，三条硬理由：**

1. **数据丢失面**。`docs/DATA-LOSS-POSTMORTEM-2026-11-17.md` 那一课的核心是"配置在往返里被悄悄改写"。一个多态 converter 的写侧一旦把"纯引擎名"写成对象（或写回时少了某个字段），用户的横条布局就在一次无关的保存里被重写。**JSON 形状不变才是最强的兼容承诺**。
2. **改动面**。`BarSettings.Items` 的消费点有 12 处以上（`BarAppRules.ItemsFor` / `BarService.OnReordered` / `BarCatalog.Resolve` / `BarEnginePicker.SelectedNames` / `SelectionView` / `GridPage` / `BarGridWindow.Pages|Panel` / `BarDemo` / `SelfTest.Bar*` / `Clone`）。类型一改，这些全部同时改，**中间态一定编译不过**，违反"每一步之后项目都能编译"。
3. **`Items` 本来就不是"引擎"列表**。它从 QA 迁过来的语义是"一格内容的**键**"，`"|"`（分隔线）已经在里面了，`BarCatalog.SeparatorName` 就是先例。它缺的只是"键的种类"，不是"键的容器"。

所以本设计的结构是 **三层**：

```
存储层（形状不变，只加语法）
  bar.Items : List<string>          // 元素 = 稳定 id
      "文字识别"                     → 内置引擎（= bar-engines.json 的 name，或三个动作名）  ← 旧数据 100% 落这一档
      "|"                           → 分隔线（已有，BarCatalog.SeparatorName）
      "c:baidu-map"                 → 自定义引擎（指向 bar.CustomEngines[].Id）
      "g:1a2b3c4d"                  → 智能直达（指向 bar.GoEntries[].Id）

语义层（新增，全部强类型）
  bar.CustomEngines : List<EngineDef>
  bar.GoEntries     : List<GoEntry>
  bar.EntryPeers    : Dictionary<string, List<string>>   // 键 = 上面的 id

运行时层（唯一出口）
  BarEntries.Resolve(bar, ids) -> List<BarEngineItem>
      内置  → BarCatalog.Find(id)（原样，不改任何行为）
      自定义 → 由 EngineDef 合成一个 BarEngineItem（Kind = search|open|hotkey）
      直达  → 合成一个 BarEngineItem（Kind = "goto"，带 Go 载荷）
      分隔线 → BarCatalog.Separator（原样）
      查不到 → 跳过 + 记一次日志（与今天"未知名字直接丢掉"完全一致）
```

**"零签名变更"原则**（必须遵守）：`IBarSurface.ShowBar(...IReadOnlyList<BarEngineItem>...)`、`BarExecutor.Execute(BarEngineItem, string)`、`BarEnginePicker`、`SelectionBarWindow` 的签名**一律不改**。新条目类型通过 `BarEngineItem` 上新增的字段 + 新增的 `Kind` 值承载。这样七个 P0 里没有一条需要动渲染管线的接口。

### 1.2 类型定义（可直接照抄进代码）

```csharp
// ─────────────────────────────────────────────────────────────────
// ① 新文件 Core/Bar/EngineDef.cs
// ─────────────────────────────────────────────────────────────────
namespace InputPlus.Core.Bar;

/// <summary>用户自建引擎。**只存自定义**；内置引擎不落盘、也不可写。</summary>
public sealed class EngineDef
{
    /// <summary>稳定 id，"c:" + slug。全仓唯一。Items 里存的就是它。</summary>
    public string Id { get; set; } = "";
    /// <summary>显示名（键帽 / 提示上的字）。**允许重名** —— 唯一性由 Id 保证。</summary>
    public string Name { get; set; } = "";
    /// <summary>search | open | hotkey（与 BarEngineItem.Kind 同一套词）。</summary>
    public string Kind { get; set; } = "search";
    /// <summary>search 必含 %s；open 是完整地址；hotkey 为空。</summary>
    public string Url { get; set; } = "";
    /// <summary>hotkey：键位文本，如 ctrl+shift+k。走 CustomKeyRunner 的规范写法。</summary>
    public string Keys { get; set; } = "";
    /// <summary>hotkey：先把这个程序拉起来再发键（空 = 直接发给当前前台窗口）。</summary>
    public string Path { get; set; } = "";
    /// <summary>&lt;数据目录&gt;\qa\icons\ 下的**文件名**（不是路径）。空 = 字母徽标。</summary>
    public string IconFile { get; set; } = "";
    /// <summary>图标内缩（0.6~1.0），语义同 BarEngineItem.Inset。</summary>
    public double Inset { get; set; } = 1.0;
    /// <summary>设置页分组标题。默认「自定义」。</summary>
    public string Category { get; set; } = "自定义";
    /// <summary>别名（搜索面板与 Qbar 用）。</summary>
    public System.Collections.Generic.List<string> Alias { get; set; } = new();

    public EngineDef Clone() => new()
    {
        Id = Id, Name = Name, Kind = Kind, Url = Url, Keys = Keys, Path = Path,
        IconFile = IconFile, Inset = Inset, Category = Category,
        Alias = new System.Collections.Generic.List<string>(Alias ?? new()),
    };
}

// ─────────────────────────────────────────────────────────────────
// ② 新文件 Core/Bar/GoEntry.cs
// ─────────────────────────────────────────────────────────────────
namespace InputPlus.Core.Bar;

/// <summary>智能直达（QA 的 @go:）：一条"点一下就去"的条目。</summary>
public sealed class GoEntry
{
    /// <summary>稳定 id，"g:" + 8 位十六进制。</summary>
    public string Id { get; set; } = "";
    /// <summary>app | url | file。</summary>
    public string Type { get; set; } = "url";
    /// <summary>app = exe 全路径；url = 完整地址；file = 文件/文件夹路径。</summary>
    public string Target { get; set; } = "";
    /// <summary>**必填**：键帽上显示的就是这个字。</summary>
    public string Name { get; set; } = "";
    /// <summary>备注（悬停提示第二行）。</summary>
    public string Note { get; set; } = "";
    /// <summary>图标文件名（qa\icons 下）。空 = 按 Type 自动取（app→exe 图标 / file→Shell 图标 / url→字母徽标）。</summary>
    public string IconFile { get; set; } = "";
    /// <summary>关键字（空格或逗号分隔），给 Qbar / 搜索面板用。</summary>
    public string Keywords { get; set; } = "";
    /// <summary>
    /// 上次探测结论："ok" / "missing" / ""（没探过）。
    /// **只用于设置页把失效目标灰掉并给一句话**；执行时一律现场重新判断
    /// （`File.Exists` / `Uri` 合法性），绝不用这个过期值阻断动作 ——
    /// 用户插回 U 盘之后那条"missing"就是错的。
    /// </summary>
    public string Probe { get; set; } = "";

    public GoEntry Clone() => new()
    {
        Id = Id, Type = Type, Target = Target, Name = Name, Note = Note,
        IconFile = IconFile, Keywords = Keywords, Probe = Probe,
    };
}

// ─────────────────────────────────────────────────────────────────
// ③ 改文件 Core/Bar/BarEngineItem.cs —— **只追加 4 个属性，不动任何既有字段**
// ─────────────────────────────────────────────────────────────────
// 追加在 Alias 之后（既有字段一个都不改名、不改类型）：
//
//   /// <summary>稳定 id。空 = 用 Name（内置条目永远为空，于是旧配置与旧图标表键完全不变）。</summary>
//   public string Id { get; set; } = "";
//   /// <summary>"" = 内置；"custom" = 自定义引擎。**运行期算出来的，不落盘**。</summary>
//   public string Source { get; set; } = "";
//   /// <summary>按格多模型：这一格要并行跑哪几家 OCR。空 = 用全局 Qa.OcrPeers。</summary>
//   public List<string> Peers { get; set; } = new();
//   /// <summary>Kind == "goto" 时的载荷。</summary>
//   public GoEntry? Go { get; set; }
//   /// <summary>是不是智能直达条目。</summary>
//   public bool IsGoto => string.Equals(Kind, "goto", StringComparison.OrdinalIgnoreCase);
//   /// <summary>图标覆盖表 / 内缩表 / 缓存用的键：有 Id 用 Id，没有用 Name。</summary>
//   public string Key => Id.Length > 0 ? Id : Name;

// ─────────────────────────────────────────────────────────────────
// ④ 改文件 Core/Bar/BarSettings.cs —— 追加 4 个字段（全部有默认值）
// ─────────────────────────────────────────────────────────────────
//   public List<EngineDef> CustomEngines { get; set; } = new();
//   public List<GoEntry>   GoEntries      { get; set; } = new();
//   public Dictionary<string, List<string>> EntryPeers { get; set; } = new(StringComparer.Ordinal);
//   public int EntriesVersion { get; set; }            // 0/缺失 = 未迁移；1 = 已迁
//   // 热键（P0-1）：
//   public bool HotkeysEnabled  { get; set; } = true;
//   public string HotkeyShowBar { get; set; } = "";              // 默认不占键
//   public string HotkeyRegion  { get; set; } = "Ctrl+Alt+O";    // QA 用户肌肉记忆
//   public string HotkeyGrid    { get; set; } = "";
//   // ⚠ 三个都**不写回默认值**（沿用 PanelWidth 那条"0 = 没设过"的纪律的反面：
//   //   这里空串就是"不注册"，是合法值，EnsureDefaults 只 Trim + 过 HotkeyCombo.Normalize）

// ─────────────────────────────────────────────────────────────────
// ⑤ 改文件 Core/Bar/GridPage.cs —— 追加 5 个字段（0 = 继承，与 PanelWidth 同一套语义）
// ─────────────────────────────────────────────────────────────────
//   public int Rows     { get; set; }   // 0 = 自动（按 Items 数量推）
//   public int Cols     { get; set; }   // 0 = 自动
//   public int CellSize { get; set; }   // 0 = 用 BarSettings.IconSize 的网格倍率
//   public int Gap      { get; set; }   // 0 = 用 BarTokens.Panel 默认间距
//   public int Corner   { get; set; }   // 0 = 用 BarSettings.Corner
//   // Items 不变（仍是 List<string> = id 列表），Clone() 要把 5 个新字段带上

// ─────────────────────────────────────────────────────────────────
// ⑥ 改文件 Core/Settings/AppSettings.cs（QEntry）—— 追加 6 个字段
// ─────────────────────────────────────────────────────────────────
//   public string Dir2      { get; set; } = "";      // 二级目录（一级**复用已有的 Group**）
//   public string Kind      { get; set; } = "text";  // text | image | richtext
//   public string ImageRef  { get; set; } = "";      // 图片文件名，落在 <数据目录>\qbar\favorites\
//   public string RichRef   { get; set; } = "";      // 富文本文件名，同一目录
//   public int    SortIndex { get; set; }            // 手动排序位次（0 = 没排过）
//   public string SortStamp { get; set; } = "";      // 排序批次戳，见 §3.4
//   // Value 对 image/richtext 只放**纯文本预览**（前 200 字），列表列宽不会被撑爆；
//   // 真实内容在 ImageRef / RichRef 指向的文件里。
```

### 1.3 `Items` 元素语法表（唯一契约，写进 `Core/Bar/BarEntries.cs` 的注释）

| 元素形态 | 含义 | 解析 | 可写 | 备注 |
|---|---|---|---|---|
| `文字识别` / `百度` | 内置引擎 | `BarCatalog.Find` | 只读 | 旧数据全部落这一档，**行为逐字节不变** |
| `\|` | 分隔线 | `BarCatalog.Separator` | 增删/移动 | 与 QA 的 `QS_SEP` 一致 |
| `c:<slug>` | 自定义引擎 | `CustomEngines` 里按 `Id` 找 | 可写 | slug = 小写英文/数字/连字符，重名加 `-2` |
| `g:<8hex>` | 智能直达 | `GoEntries` 里按 `Id` 找 | 可写 | id 一经生成**永不变**（改目标不改 id） |
| `h:<名字>` | 分组标题 | —— | —— | **本次只留语法位，不实现**，见 §6 |
| 其它 | 未知 | 跳过 + 一次日志 | —— | 与今天"未知名字丢掉"一致 |

**前缀必须小写**（`c:` / `g:`）。大小写不敏感是危险的美化：`C:` 在 Windows 路径里是盘符，将来任何"猜一下这是不是路径"的代码都可能误判。

### 1.4 迁移函数 `BarEntries.Normalize(bar)` —— 逐条语义（这是本次最需要审计的一段）

**核心结论：旧数据（只有 `List<string>` 的 `settings.json`）的迁移是恒等映射 + 打一个版本戳。老用户横条布局不变，不是"我们努力让它不变"，而是"这段代码不动它"。**

```
入口：BarSettings.EnsureDefaults() 的**最后一行**调用 BarEntries.Normalize(this)
特性：幂等（跑两次结果相同）、不抛、不读盘、不依赖 BarCatalog 加载成功

步骤（顺序不能变）：
 N1  Items ??= new()
 N2  若 EntriesVersion < 1：                      ← 只在首次升级时进这一支
       什么都不改 Items（连 Trim 都不做）
       EntriesVersion = 1
 N3  逐个 token 规整（对所有用户都跑）：
       - null → 丢
       - Trim()
       - "" → 丢
       - 前缀统一小写（只有开头的 "c:" / "g:" / "h:" 两个字符）
       - "|" → 原样保留
 N4  去重：同一个 id 只保留**第一次**出现（对齐 BarEnginePicker.SelectedNames 的"见名去重"；
       786 条目录里有 9 行同名，今天靠 SelectedNames 去重，Normalize 必须保持同一口径）
 N5  Items.Count == 0 → 灌 BarCatalog.DefaultItems（保留 EnsureDefaults 既有行为）
 N6  CustomEngines 清洗：
       - null 元素丢；Id 空 → 丢（没有 id 就没法被 Items 引用，留着只在设置页长出一行死条目）
       - Id 前缀不是 c: → 补上；Id 重复 → 只留第一个
       - Name 空 → 用 Id；Kind 不在 {search,open,hotkey} → "search"
       - search 且 Url 不含 %s → **不动**（与 BarEngineItem.CanRun 一致：灰着但可见，不静默改用户数据）
 N7  GoEntries 清洗：
       - null / Id 空 → 丢；Id 重复 → 留第一个；Id 前缀补全
       - Type 不在 {app,url,file} → "url"
       - Name 空 → 用 Target 的文件名或主机名；Target 空 → 丢
       - Probe 不在 {"", "ok", "missing"} → ""
 N8  EntryPeers 清洗：
       - 键不在当前 Items 里 → 丢（防止"每删一格就积一条"无限增长）
       - 值：去空、Trim、去重、忽略大小写
       - 值空 → 整条丢（"空 = 用全局"由**键不存在**表达，不靠空列表）
 N9  **不动** dangling：`c:`/`g:` 前缀但表里找不到的 token **保留在 Items 里**。
     理由：它可能只是"用户复制了一份没带表的配置"。保留 = 表恢复后能复活；
     删掉 = 一次误操作永久丢布局。Resolve 时跳过即可。
```

**前后对照示例（必须有自检钉住，见 §4 用例 1~4）**

```jsonc
// 迁移前（v1.8.x 老用户，settings.json 的 Bar 分区）
{ "Enabled": true, "TriggerMode": "active",
  "Items": ["文字识别", "翻译", "|", "百度", "百度", "必应"] }
// 迁移后（首次启动新版本，一次 Save 之后）
{ "Enabled": true, "TriggerMode": "active",
  "Items": ["文字识别", "翻译", "|", "百度", "必应"],   // ← 只去掉了重复的 "百度"，顺序/分隔线原样
  "CustomEngines": [], "GoEntries": [], "EntryPeers": {}, "EntriesVersion": 1 }
```

> ⚠ **去重这一条要单独确认**（需工程师现场确认）：今天的 `Items` 里如果因为历史原因已存在重复名字，去重会让横条**少一格**。这属于"修一个已知 bug"而不是"丢数据"，但**必须在自检里显式断言一次**（用例 3），并且发布说明里写一句。若产品要求"一个字都不许动"，把 N4 挪到 `Resolve` 侧做（渲染时去重，落盘保留）—— 我倾向落盘去重，因为 `MergeKeepingSeparators` 的定位逻辑依赖"同名只算一次"。

### 1.5 落盘位置 / JSON 键名 / 版本标记

`SettingsStore.JsonOptions` **没有设 `PropertyNamingPolicy`**（已核实 `Core/Settings/SettingsStore.cs:13-19`），所以键名就是属性名的 PascalCase。

| 数据 | JSON 路径（settings.json） | 默认值 | 缺失时行为 |
|---|---|---|---|
| 引擎 id 列表 | `Bar.Items` | 见 `BarCatalog.DefaultItems` | 原行为（EnsureDefaults 灌默认） |
| 自定义引擎 | `Bar.CustomEngines` | `[]` | 无自定义引擎，横条不变 |
| 智能直达 | `Bar.GoEntries` | `[]` | 无直达条目，横条不变 |
| 按格多模型 | `Bar.EntryPeers` | `{}` | 全部用全局 `Qa.OcrPeers` |
| 迁移标记 | `Bar.EntriesVersion` | `0` | 首次加载跑 N2，置 1 |
| 热键 | `Bar.HotkeysEnabled` / `Bar.HotkeyShowBar` / `Bar.HotkeyRegion` / `Bar.HotkeyGrid` | `true` / `""` / `"Ctrl+Alt+O"` / `""` | 只注册 `HotkeyRegion` |
| 网格页布局 | `Bar.GridPages[].Rows/Cols/CellSize/Gap/Corner` | `0` | 0 = 继承（观感与今天一致） |
| 收藏夹二级目录 | `Qbar.Pinned[].Dir2` | `""` | 一级分组行为不变 |
| 收藏夹类型 | `Qbar.Pinned[].Kind` | `"text"` | 全部按文本打开，行为不变 |
| 收藏夹图片 | `Qbar.Pinned[].ImageRef` | `""` | —— |
| 收藏夹富文本 | `Qbar.Pinned[].RichRef` | `""` | —— |
| 收藏夹排序 | `Qbar.Pinned[].SortIndex` / `.SortStamp` | `0` / `""` | 0 = 没排过 → 沿用 `FavoriteUsage.OrderByHeat` |

**`SchemaVersion` 保持 1，不动。** 理由直接引用 `BarSettings.TriggerModeMigrated` 那段注释：`SchemaVersion` 是"旧 exe 能不能安全回写"的总开关，为一个分区的新字段抬它，会让用户回滚版本时整份配置变成只读。分区级的迁移一律用分区自己的标记（本次 = `EntriesVersion`），这是本仓已成立的模式。

**`Clone()` 必须同步补**（`BarSettings.Clone` 里那条手写兜底路径）：`CustomEngines` / `GoEntries` / `EntryPeers` / 三个热键字段 / 5 个网格字段 / `EntriesVersion` 全部要**深拷**。漏一个的症状是"点取消之后自定义引擎全没了"——这一类 bug 在本仓已经出现过（`GridPages` 那条注释就是为它写的）。

### 1.6 内置 / 自定义引擎如何合并成"同一张可见引擎表"

- **内置**：`Assets/bar-engines.json`（`EmbeddedResource`，`LogicalName=InputPlus.Assets.bar-engines.json`，`InputPlus.csproj:120`）。777 条 / 27 分类 / toolbar 7 条。**只读，一个字节都不改**。
- **三个动作**：`BarCatalog.Actions`（文字识别/翻译/识图），刻意不在 777 里。
- **自定义**：`Bar.CustomEngines`，可写。
- **合并出口只有一个**：新增 `BarEntries.VisibleEngines(bar)`，返回
  `Actions + 内置(27 类) + 自定义(category = EngineDef.Category)`。
  - `BarEnginePicker.EnsureBuilt()` 改成遍历它（今天遍历的是 `BarCatalog.Everything`）；
  - `BarGridWindow.Panel` / `.Pages` 的建源也改成它；
  - **`BarCatalog.Everything` 保持原样**（`--bar-demo`、`BarPanelBench`、自检里"780 = 3+777"这类断言都靠它，不许动）。
- **id 稳定性**：内置项的 id **就是** `Name`（`BarEngineItem.Id` 留空，`Key => Name`）。这样 `IconOverrides` / `IconInsets` / `Recent` 三张既有的"按名字索引"的表**完全不用迁移**。自定义项 `Id = "c:slug"`，图标/内缩表用 `Id` 作键，与内置项天然不撞。

---

## 2. 任务列表

> 排序约定：**T01 之后任何一步都能单独编译、单独跑全量自检**。T02~T05 之间**互不依赖**（只依赖 T01），可以并行、可以任意跳过。

### T01 数据模型 + 迁移 + 存取（**第一批，独立可交付**）

| 项 | 内容 |
|---|---|
| 依赖 | 无 |
| 人日 | 3.5 |
| 能否独立回退 | **能**。全部是新增字段/新增文件，回退 = 删文件 + 删字段，不触碰任何 UI 与执行路径 |

**改动文件（绝对路径）**

- 新增 `D:\Local AI\git\Input-Plus源代码\src\InputPlus\Core\Bar\EngineDef.cs`
- 新增 `D:\Local AI\git\Input-Plus源代码\src\InputPlus\Core\Bar\GoEntry.cs`
- 新增 `D:\Local AI\git\Input-Plus源代码\src\InputPlus\Core\Bar\BarEntries.cs`（`Resolve` / `Normalize` / `VisibleEngines` / `NewId` / `SourceOf`）
- 改 `D:\Local AI\git\Input-Plus源代码\src\InputPlus\Core\Bar\BarEngineItem.cs`（追加 4 属性 + 2 计算属性）
- 改 `D:\Local AI\git\Input-Plus源代码\src\InputPlus\Core\Bar\BarSettings.cs`（追加 4+4 字段、`EnsureDefaults` 末尾调 `Normalize`、`Clone` 深拷）
- 改 `D:\Local AI\git\Input-Plus源代码\src\InputPlus\Core\Bar\GridPage.cs`（追加 5 字段 + `Clone`）
- 改 `D:\Local AI\git\Input-Plus源代码\src\InputPlus\Core\Settings\AppSettings.cs`（`QEntry` 追加 6 字段 + `Clone`）
- 改 `D:\Local AI\git\Input-Plus源代码\src\InputPlus\Core\Bar\BarCatalog.cs`（把 `OverrideFor` / `CacheKeyFor` / `ForgetIcon` 三处"按 `Name` 算键"改成"按 `item.Key` 算键"；**3 行改动**）
- 新增 `D:\Local AI\git\Input-Plus源代码\src\InputPlus\SelfTest.BarEntries.cs`
- 改 `D:\Local AI\git\Input-Plus源代码\src\InputPlus\SelfTest.cs`（注册新用例）

**验收点（可执行/可观察）**

1. `dotnet build` 通过（Debug + Release；Release 仍要求四个原生 dll 在位，本次**不新增** dll 依赖）。
2. `--selftest --only=Bar` 全绿，且 `Check(` 总数 ≥ 4,349 + 本次新增（**不许删、不许弱化既有断言**）。
3. 拿一份真实的 v1.8.x `settings.json`（只有 `List<string>` 的 Items）：加载后 `Items` 元素**逐元素相等**、顺序相同、`"|"` 位置不变（用例 1）。
4. 加载后立刻 `Save`，再读回来，`Items` 仍逐元素相等（幂等往返，用例 2）。
5. `GridPages` / `Qbar.Pinned` 里所有老字段值不变，新增字段为默认值。

**第一批的可观察证据**：一份 v1.8.x 配置 → 新 exe 启动 → 横条观感与旧版完全一致（`--bar-demo` 日志里 `bar shown w=` 宽度一致）。

---

### T02 输入侧：热键链路（P0-1）+ 快捷键动作注册表（P0-2）

| 项 | 内容 |
|---|---|
| 依赖 | **T01**（用 `Bar.Hotkey*` 四个字段、`BarEntries` 解析自定义 hotkey 引擎） |
| 人日 | 4.5 |
| 能否独立回退 | **能**。`BarHotkeyService.Apply()` 里 `HotkeysEnabled=false` 即整条链路静默；26 条 hotkey 引擎的回退 = 把 `BarHotkeyCatalog.Send` 换回"记一行日志返回 false"（一个函数） |

**改动文件（绝对路径）**

- 新增 `D:\Local AI\git\Input-Plus源代码\src\InputPlus\Core\Bar\BarHotkeyService.cs`（`RegisterHotKey` 三入口）
- 新增 `D:\Local AI\git\Input-Plus源代码\src\InputPlus\Core\Bar\BarHotkeyCatalog.cs`（26 条 hotkey 引擎的发送路径 + 键位别名表）
- 改 `D:\Local AI\git\Input-Plus源代码\src\InputPlus\Core\Actions\ActionCatalog.cs`（**+5 行**：3 个入口动作 + 1 个 `bar.hk:` 循环 + 分类名）
- 改 `D:\Local AI\git\Input-Plus源代码\src\InputPlus\Core\Actions\ActionContext.cs`（+3 个 `event` + 3 个 `Request*`）
- 改 `D:\Local AI\git\Input-Plus源代码\src\InputPlus\Core\Bar\BarExecutor.cs`（`IsHotkey` 分支：v1 空实现 → `BarHotkeyCatalog.Send`）
- 改 `D:\Local AI\git\Input-Plus源代码\src\InputPlus\Core\Bar\BarService.cs`（`OnMouseSeen` 里 `mode=="hotkey"` 的注释与分支语义；新增公开 `ShowAtCursor()`）
- 改 `D:\Local AI\git\Input-Plus源代码\src\InputPlus\UI\AppHost.cs`（接线 3 个 `Request*` + 构造 `BarHotkeyService` + 启停）
- 改 `D:\Local AI\git\Input-Plus源代码\src\InputPlus\UI\Controls\BarEnginePicker.cs`（**去掉** `if (item.IsHotkey) box.IsEnabled = false;` 那 4 行 —— P0-2 的"格子能勾了"）
- 改 `D:\Local AI\git\Input-Plus源代码\src\InputPlus\Core\Bar\BarStrings.cs`（新文案集中处，见 §8）
- 新增 `D:\Local AI\git\Input-Plus源代码\src\InputPlus\SelfTest.BarHotkey.cs`
- 改 `D:\Local AI\git\Input-Plus源代码\src\InputPlus\SelfTest.cs`

**验收点**

1. 设 `HotkeyRegion="Ctrl+Alt+O"` → 任意程序里按 → 弹框选 → 识别 → 结果窗（与从横条点「文字识别」完全同一路径）。
2. 热键被占用时：启动不失败、日志一条 warn、设置页能显示"已被占用"（需 UI 读取 `BarHotkeyService.Status`）。
3. 26 条 hotkey 引擎：`--selftest` 断言 **26 条全部能被 `CustomKeyRunner.TryNormalize` 规整且 `ResolveCombo` 得到 `vk != 0`**（今天有 2 条会失败，见 §3.2）。
4. 点横条上的「截图」→ 真的进截图（`win+shift+s` 生效）。
5. 按住 CapsLock（触发键）再按 `Ctrl+Alt+O` → **热键不触发**，该组合归层绑定（这是设计，不是 bug，写进注释与自检注释）。

---

### T03 网格页独立弹层 + 行列/尺寸可配（P0-3）

| 项 | 内容 |
|---|---|
| 依赖 | ~~**T01**（`GridPage` 的 5 个新字段）~~ **勘误 2026-12-11**：T01 只动了横条分区，`GridPage` 一个字没碰；5 个字段由 **T03 自己加**（已随 `47e638b` 完成）。另外 T03 还多背了一条本文档没写的跨依赖：`BarGridWindow.Pages.cs` 建「我的页」时用的是 `BarCatalog.Everything` + `names.Contains(item.Name)`，**页里根本放不进 `c:`/`g:`**，必须一起改成按 token 判 |
| 人日 | 3.5 |
| 能否独立回退 | **能**。删新窗口 + 把三个入口指回 `BarGridWindow`，`GridPage` 的 5 个字段留着不读即可 |

**改动文件（绝对路径）**

- 新增 `D:\Local AI\git\Input-Plus源代码\src\InputPlus\UI\Windows\GridPageWindow.xaml`
- 新增 `D:\Local AI\git\Input-Plus源代码\src\InputPlus\UI\Windows\GridPageWindow.xaml.cs`（**分层窗口**，见 §3.3）
- 新增 `D:\Local AI\git\Input-Plus源代码\src\InputPlus\Core\Bar\GridPageLayout.cs`（纯函数：`items + Rows/Cols/CellSize/Gap/Corner + BarSettings` → 单元格矩形列表，自检可证）
- 改 `D:\Local AI\git\Input-Plus源代码\src\InputPlus\UI\AppHost.Windows.cs`（新增 `ShowGridPage(string? pageName)`；仿 `ShowBarGrid` 的 `HwndSource`/`SetExtraWindow` 三步）
- 改 `D:\Local AI\git\Input-Plus源代码\src\InputPlus\UI\Windows\GridPagesWindow.xaml`（+.cs：编辑器里加 5 个数字框 + "预览"按钮）
- 改 `D:\Local AI\git\Input-Plus源代码\src\InputPlus\Core\Bar\BarStrings.cs`
- 新增 `D:\Local AI\git\Input-Plus源代码\src\InputPlus\SelfTest.BarGridLayer.cs`
- 改 `D:\Local AI\git\Input-Plus源代码\src\InputPlus\SelfTest.cs`

**验收点**

1. 网格页能**不经过横条**打开（热键 / 动作 / 托盘三选一，见 §3.3）。
2. 改 `Rows/Cols/CellSize/Gap/Corner` 后立即生效，且 `0` 时观感与今天一致。
3. 老配置（5 个字段全缺）打开网格页：与 v1.8.16 逐像素一致（`--grid-pages-shot` 对比）。
4. `GridPageLayout` 纯函数自检：给定 `Items.Count=10, Cols=4` → 3 行、最后一格宽不足时不留空洞。

---

### T04 条目类型：智能直达（P0-4）+ 按格多模型（P0-5）+ 自定义引擎（P0-6）

| 项 | 内容 |
|---|---|
| 依赖 | **T01**。**不依赖 T02 / T03** |
| 人日 | 7.5（4 项字面拆分见下） |
| 能否独立回退 | **能，且必须按工作项分三次提交**：T04a / T04b / T04c 各自只碰自己的文件 |

**三个工作项（建议三个独立 commit，可分别回退）**

| 工作项 | P0 | 主要文件（绝对路径） |
|---|---|---|
| **T04a 智能直达** | P0-4 | 新增 `Core\Bar\BarGo.cs`（执行：app/url/file 三分派）；改 `Core\Bar\BarExecutor.cs`（`IsGoto` 分支）；新增 `UI\Windows\GoEntryEditorWindow.xaml(.cs)`；改 `UI\Controls\BarEnginePicker.cs`（"＋ 添加直达…"）；改 `Core\Bar\BarStrings.cs` |
| **T04b 按格多模型** | P0-5 | 改 `Core\Qa\IQaActionHost.cs`（`RunOcr(IReadOnlyList<string>? peers = null)`）；改 `UI\QaActionHost.cs`；改 `UI\Windows\OcrResultWindow.xaml.cs`（peers 参数替代直接读全局）；新增 `UI\Windows\EntryPeersWindow.xaml(.cs)`；改 `Core\Bar\BarExecutor.cs`（传 `item.Peers`）；改 `UI\Views\SelectionView.xaml(.cs)`（每格一个"模型…"按钮） |
| **T04c 自定义引擎** | P0-6 | 新增 `UI\Windows\EngineEditorWindow.xaml(.cs)`（三张表单）；改 `UI\Controls\BarEnginePicker.cs`（"＋ 新建引擎…" + 遍历 `BarEntries.VisibleEngines`）；改 `UI\Windows\BarGridWindow.Panel.cs` / `.Pages.cs`（建源换成 `VisibleEngines`）；改 `Core\Bar\BarStrings.cs` |

**验收点**

1. 新建一条 `search` 自定义引擎（`https://example.com/s?q=%s`）→ 出现在设置页「自定义」分组 → 勾上 → 横条上多一格 → 点它真的用选中文字搜。
2. 新建一条 `hotkey` 自定义引擎（`ctrl+shift+t`，不绑程序）→ 点它 → 当前窗口真的重开标签页。
3. 新建一条直达（type=app，指向 `notepad.exe`）→ 横条一格 → 点它拉记事本；把 exe 改名 → 设置页显示"目标不存在"，点它给一句提示而不是静默无反应。
4. 给「文字识别」这一格配 2 家 peer → 点它 → 结果窗顶部出现 3 格（主引擎 + 2 peers）；把 `EntryPeers` 里这条删掉 → 回落到全局 `Qa.OcrPeers`。
5. **`Qa.OcrPeers` 的既有语义一个字节不变**（老用户的全局多引擎仍然生效）。
6. 自定义引擎 / 直达条目在**改一次无关设置（如透明度）并保存后仍然存在**（这条是 §5 风险 ① 的守门断言）。

---

### T05 收藏夹扩容（P0-7）

| 项 | 内容 |
|---|---|
| 依赖 | ~~**T01**（`QEntry` 的 6 个新字段）~~ **勘误 2026-12-11**：T01 没碰 `QEntry`，6 个字段由 **T05 自己加**。并且 T05 的第 0 步不是加字段，是先修一个既有 bug：`AppSettings.cs:497` 的 `QEntry.Clone()` 漏拷 `Group` 和 `Enabled`（注释特意解释 `Source/UseCount/LastUsed` 为什么必须带，却始终没带这两个）。不先修，新加的 6 个字段会在同一条往返里一起丢。不依赖 T02/T03/T04 |
| 人日 | 6.0 |
| 能否独立回退 | **能**。新字段全有默认值；回退 = UI 不再画树 + 忽略新字段，老数据完好 |

**改动文件（绝对路径）**

- 新增 `D:\Local AI\git\Input-Plus源代码\src\InputPlus\Core\Qbar\FavoriteStore.cs`（图片/富文本的落盘：`<数据目录>\qbar\favorites\<sha1>.<ext>`，含去重与清理）
- 新增 `D:\Local AI\git\Input-Plus源代码\src\InputPlus\UI\Controls\FavoriteTree.xaml`（+.cs：两级 `TreeView` + 拖拽）
- 改 `D:\Local AI\git\Input-Plus源代码\src\InputPlus\UI\Views\QbarSettingsView.xaml`（+.cs：固定项那一栏由 `ListView` 换成 `FavoriteTree`）
- 改 `D:\Local AI\git\Input-Plus源代码\src\InputPlus\UI\Windows\FavoriteCaptureWindow.xaml`（+.cs：捕获"截屏一张图/一段富文本"两种新类型）
- 改 `D:\Local AI\git\Input-Plus源代码\src\InputPlus\Core\Qbar\FavoriteUsage.cs`（手动排序优先于热度，见 §3.4）
- 改 `D:\Local AI\git\Input-Plus源代码\src\InputPlus\Core\Bar\BarStrings.cs`
- 新增 `D:\Local AI\git\Input-Plus源代码\src\InputPlus\SelfTest.FavoritesTree.cs`
- 改 `D:\Local AI\git\Input-Plus源代码\src\InputPlus\SelfTest.cs`

**验收点**

1. 两级目录：`工作 / 服务器 / xxx`，设置页显示成树；老数据（只有 `Group`）显示成一级，**一个都不掉**。
2. 收藏一张图片 → 打开能看图；`settings.json` 里只出现 `ImageRef` 文件名，**不出现绝对路径**（数据目录搬家后仍可用）。
3. 拖拽排序后关掉程序再开，顺序不变（`SortIndex` 落盘）。
4. 手动排过序的目录里，"最近常用"的**不再插队**（热度只用于从没手动排过的目录）。
5. 图/富文本文件被用户手动删掉 → 那一格显示"内容缺失"并可删除，**不崩、不吞整棵树**。

---

## 3. 每条 P0 的具体改法

### 3.1 P0-1 全局热键整条链路

**用 `RegisterHotKey`，不用 `iphook`，不用 `KeyboardHook`。**

理由（写进注释）：

- `iphook` / 托管 `KeyboardHook` 是**低级钩子**，它的返回值是"吞不吞"。挂全局热键到它上面，要么吞掉用户的真实按键，要么要在钩子里模拟状态机 —— 而这个项目**已经有**一套 Caps 触发键状态机在钩子线程上跑（`HotkeyEngine`），再加一套必然互相打架。
- `RegisterHotKey` 是系统路由：不需要管理员、不抢输入、不吞键、与钩子完全独立。
- 本仓已有**三处先例**，照抄即可：`Core/FileDialog/FileDialogBarService.cs:1240-1300`（`CreateHotkeyHost()` = `HwndSource` 消息窗 + `RegisterHotKey` + `ModNoRepeat`）、`Core/Suggestions/SuggestionsService.cs:151`、`UI/GestureService.cs:2344`。

**三个入口动作（`ActionCatalog` 只加 5 行）**

| 动作 id | 分类 | 标题 | 处理 | 落点 |
|---|---|---|---|---|
| `barShow` | 划词横条 | 显示横条 | `ctx.RequestBarShow()` | `Bar.ShowAt("", 鼠标位置)`（`BarService.ShowAt` 已是 public，`Core/Bar/BarService.cs:433`） |
| `barGrid` | 划词横条 | 打开网格页 | `ctx.RequestGridPage()` | `AppHost.ShowGridPage(null)`（T03 提供） |
| `barRegionOcr` | 划词横条 | 框选识别 | `ctx.RequestRegionOcr()` | `QaActionHost.RunOcr(null)`（复用既有 `RunOcr`，**不新写截图逻辑**） |

**为什么走 `ActionContext` 而不是直接调 `AppHost`**：`Core` 不引用 WPF 类型（本仓成型纪律，`IQaActionHost` / `IBarSurface` 的先例）。`ActionContext` 已有 20+ 条同类事件（`ScreenshotRequested` / `SettingsRequested` …），加 3 条是最小改动且自动获得"按键页 / 快捷键速查页自动出现"。

**`BarService` 的改动（2 处，都很小）**

1. `OnMouseSeen` 里 `if (mode == "hotkey") return;` —— **不删这一行**，但注释要改成"热键通道由 `BarHotkeyService` 负责，鼠标一律不弹"。这个 `return` 是 P0-1 的产品语义（"只认热键"），今天缺的只是热键那一半。
2. 新增 `public void ShowAtCursor(string? text = null)`：取 `GetCursorPos` 后 `ShowAt(text ?? "", pos)`。**必须新增而不是让 UI 自己拼**：`NativeMethods.POINT` 的取法、DIP/物理像素换算、`BarService` 里的去重窗口（`DedupeMs=800`）都在 Core 里。

**与 Caps 组合键状态机如何不打架（明确回答）**

- 两条路**物理隔离**：钩子（`HotkeyEngine`）管"按住触发键时的键位映射"，`RegisterHotKey` 管"系统级组合"。
- **按住 CapsLock 时**：`HotkeyEngine` 已经在层内接管键盘，`Ctrl+Alt+O` 被层判定消费 → 系统收不到 `WM_HOTKEY` → 热键不触发。这是**期望行为**（用户在层里的意图优先）。要写进注释，加一条自检注释引用，避免后人当 bug 修。
- **不按住时**：钩子只"观察"不吞（`KeySeen` 是纯观察事件）→ 系统正常派发 `WM_HOTKEY`。
- 唯一的真实风险：热键注册的 `HWND` 必须活在**UI 线程**，且 `WM_HOTKEY` 要在 `Dispatcher` 上 `BeginInvoke` 才能开窗。照 `FileDialogBarService.HotkeyWndProc` 的做法。

**注册失败策略**：与 `FileDialogBarService` 完全一致 —— 候选链（用户值 → 备用值），全部失败就记一条 warn，**绝不影响启动**，并把结论放进 `BarHotkeyService.Status` 让设置页显示。

### 3.2 P0-2 26 条快捷键类引擎

**动作注册表结构**：新增 `Core/Bar/BarHotkeyCatalog.cs`

```csharp
public static class BarHotkeyCatalog
{
    // 键位别名表：把 QA 表里的写法补成 KeyName 认得的名字。
    // ⚠ 这张表就是 P0-2 的"翻车点二号"，见下。
    private static readonly Dictionary<string,string> Alias = new(StringComparer.OrdinalIgnoreCase)
    {
        ["."]    = "period",   // win+.   → 表情面板
        ["plus"] = "oemplus",  // win+plus→ 放大镜
        // 其余 24 条 KeyName 直接认（s / d / e / l / tab / esc / f11 / prtsc…）
    };

    /// 把一条 hotkey 规范的键位文本发出去。返回 false = 什么都没发（并已记日志）。
    public static bool Send(string? keys, string? appPath = null);

    /// 规整 + 校验（自检与设置页共用）。vk==0 时给出"哪一段不认识"。
    public static bool TryNormalize(string? keys, out string canonical, out string bad);

    /// 26 条内置 hotkey 引擎 + N 条自定义 hotkey 引擎的**统一发送口**。
    public static bool Send(BarEngineItem item);
}
```

**按键合成走哪条路径（明确回答）**

```
BarHotkeyCatalog.Send(keys)
  → CustomKeyRunner.TryNormalize(keys)         // 已有的 public 规整（Core/Actions/CustomKeyRunner.cs:352）
  → CustomKeyRunner.Run(new CustomKeySpec { Key = canonical })
        ├─ HasApp == false（26 条内置全部落这一支）
        └─ 内部 SendCombos → SendCombo → InputSender.ChordScanned(mods, vk)
```

**必须走 `InputSender.ChordScanned`，不许用 `WithModifiers + Tap`**：`Core/Actions/CustomKeyRunner.cs:428-437` 的注释已经写明理由（Chromium / Qt 看扫描码，`wScan=0` 的合成键会被当"不完整的快捷键"丢掉）。这是既有结论，不是本次新增的风险。

**怎么避免自我触发（用 `dwExtraInfo`）**

- `InputSender.ChordScanned` → `Send(KeyInput(...))` → `KeyInput` 里 `dwExtraInfo = TagOf(SendLevel)`（`Core/Input/InputSender.cs:626/1162/1785`）。钩子侧 `KeyboardHook:900-912` 用 `InputSender.LevelOf(data.dwExtraInfo)` 认出"这是自己发的"并跳过。
- **必须补的一道兜底**：鼠标/键盘驱动常驻软件会抹掉 `dwExtraInfo` 再重发（`Core/Input/InputSender.cs:722,738` 有注释；`Core/App/InjectionBridge.cs` 是同一族问题的产物）。所以 `BarHotkeyCatalog.Send` 在调用前后要配 `InputSender.WasInjectedRecently(vk)` / `MarkInjectedEcho(vk)`（`InputSender.cs:746-846` 那组 API），让"回声"在 30ms 内被认出来。
- **26 条里 4 条会被系统自己吃掉**：`win+l`（锁屏）、`win+d`（显桌面）、`win+tab`、`win+shift+s` —— 点下去"看起来没反应"是系统换了桌面/锁了屏，**不是我们失败**。`BarHotkeyCatalog` 对这 4 条要**返回 true + 日志说明"已发出，系统接管"**，否则 `BarExecutor` 返回 false 会让横条不收，用户以为卡住。

**26 条全部可解析必须自检钉住**：

```
今天必然失败的 2 条（实测已确认，KeyName 表里没有 "." 和 "plus"）：
  win+.     → ResolveCombo 返回 vk=0 → SendCombo 直接 return → 零日志零反应
  win+plus  → 同上
```

所以 `SelfTest.BarHotkey` 里那条断言写成：遍历 `BarCatalog.All.Where(x => x.IsHotkey)`（26 条），`BarHotkeyCatalog.TryNormalize(item.Hotkey, out _, out string bad)` 必须**全部为 true**，失败时把 `bad` 打进消息里。（`SelfTest` 的 `Check` 签名支持消息参数，照 `Check("横条目录加载成功", ..., BarCatalog.LoadError)` 的写法。）

> 需工程师现场确认：`KeyName` 里放大镜那格的正确键名。Windows 的 `VK_OEM_PLUS` (0xBB) 在 `KeyName` 里叫什么，我**没能确认**（`ToVk` 是私有反查表，我只能确认 `"plus"` / `"."` 不在里面）。若 `oemplus` 也不认，就在 `BarHotkeyCatalog.Alias` 的值里直接写 `vk0xBB` —— `KeyName.VkOf` 已经原生支持 `vk0x??` 格式（`Core/Input/KeyName.cs:257-267`），这是最稳的兜底。

### 3.3 P0-3 网格页独立弹层

**新窗口，不复用 `BarGridWindow`。**

理由三条：

1. `BarGridWindow` 是**普通激活窗口**（`AllowsTransparency` 之外），它的存在意义是"收键盘、有搜索框、有页签、不自动收"。网格弹层要的正好相反：**不抢焦点、无标题、点外面收、挨着横条弹出**。把两副面孔塞进一个类，它的 hwnd 属性（建时说死）、抑制位（`BarHoldCounter` 计数）、尺寸记忆（`PanelWidth/Height`）会各自长出一半分支。
2. 它已经有三个 partial（`BarGridWindow.xaml.cs` 装配 / `.Panel.cs` 全部引擎 / `.Pages.cs` 我的页），再加一屏会超过可读上限。
3. 回退面：新窗口删掉不影响任何既有功能。

**分层还是普通窗口 → 分层（`AllowsTransparency=True`）**，建 HWND 时定死。
- 理由：这个弹层要画圆角 + 可选投影（跟 `BarSettings.Shadow`），非分层窗口在 WPF 里画不出这种透明背景。本仓的横条（`SelectionBarWindow`）与 `BarGridWindow` 都已经是分层。
- 代价：不能有子窗口、`SizeToContent` 行为要小心（`BarGridWindow` 顶部注释里那段"量内容得到中间态"的坑要照抄规避：**位移动画只挂内部三段，本体不持 transform**）。

**尺寸参数落在哪**：`GridPage.Rows/Cols/CellSize/Gap/Corner`（页级），`0 = 继承` 自 `BarSettings` 的同名项。**语义完全照抄 `PanelWidth/PanelHeight` 那条"0 = 没设过，读取侧现算默认值，绝不写回默认值"**（`Core/Bar/BarSettings.cs:267-290` 的注释）。别发明第二套。

**三个打开入口**（必须全通，否则 P0-3 的"独立"没意义）：
1. 横条右端 `≡`（保持现状：`BarService.OnGridRequested → AppHost.ShowBarGrid`）—— 改成打开**新弹层**，`BarGridWindow` 退回"全部引擎面板"单一职责（需与产品确认；若不想动 ≡，就只做 2、3 两个入口）。
2. `barGrid` 动作（T02 提供，可绑到任意键）。
3. 托盘菜单 / 设置页"预览"按钮。

**句柄登记不能漏**：`AppHost.Windows.ShowBarGrid`（第 360-380 行）那三步顺序必须照抄到 `ShowGridPage`：`Show()` → `service.SetExtraWindow(hwnd)` → 关窗时 `SetExtraWindow(Zero)`。漏了 = "点 ≡ 条没了、网格页孤零零挂着"（那段注释记的就是这个现场）。

### 3.4 P0-4 / P0-5 / P0-6 的录入 UI 放哪、分派进哪个分支

| P0 | 录入 UI 落点 | 执行分派分支 |
|---|---|---|
| **P0-4 智能直达** | 新窗 `UI/Windows/GoEntryEditorWindow.xaml`。入口：`UI/Controls/BarEnginePicker.cs` 头部第三颗按钮「＋ 添加直达…」（与「自定义图标…」「全选」同一行），**不放** `QbarSettingsView` —— 那是 Qbar 面板的设置，直达是横条条目 | `Core/Bar/BarExecutor.Execute` 里**新分支，放在 `IsAction` 判断之前**：`if (item.IsGoto) return BarGo.Run(item.Go);`<br>`BarGo.Run` 三分派：`app → CustomKeyRunner.Run(new CustomKeySpec{ AppPath = target })` 或 `Process.Start(UseShellExecute=true)`；`url → BarExecutor.OpenUrl`（**复用，不复制**，那里踩过 `UseShellExecute=false` 的坑）；`file → 目录用 `FolderOpen`，文件用 ShellExecute` |
| **P0-5 按格多模型** | 不放新页：在 `UI/Views/SelectionView.xaml`（「划词搜索」页）已有的引擎区右侧，给**每个已勾选格子**一个「模型…」小按钮 → 新窗 `UI/Windows/EntryPeersWindow.xaml`（勾选 OCR 引擎 id 列表，空 = 用全局）。理由：`EntryPeers` 的键是条目 id，只有那一页知道"当前勾了哪些" | `Core/Bar/BarExecutor.ExecuteAction` 里 `host.RunOcr(item.Peers)`（接口加**可选参数**，实现方 3 处：`UI/QaActionHost.cs` + `SelfTest.Qa` 里的假宿主）。<br>`UI/QaActionHost.RunOcr(peers)` → `OcrResultWindow(..., peers)`；`peers` 为 null/空 → 退回 `Settings.Qa.OcrPeers`（**全局那份继续作为默认值**，一行不删） |
| **P0-6 自定义引擎** | 新窗 `UI/Windows/EngineEditorWindow.xaml`（三张表单：搜索式 / 打开式 / 快捷键式，与 `EngineDef.Kind` 一一对应）。入口：`BarEnginePicker` 头部第四颗按钮「＋ 新建引擎…」；编辑已有自定义引擎 = 右键该勾选框 → 「编辑 / 删除」。**不放 `BarSettingsWindow`** —— 那一屏是"横条行为"，引擎表是"内容" | 无新分支。`BarEntries.Resolve` 已把 `EngineDef` 合成成 `Kind = search|open|hotkey` 的 `BarEngineItem`，`BarExecutor` 走既有三条路。**这是本设计最省事的地方**：P0-6 零执行代码 |

**`BarEnginePicker` 的一处硬约束**：它今天把 `Everything`（780 条）当分母渲染摘要。改成 `VisibleEngines` 之后，摘要分母要变成"去重后的可见引擎数（780 + 自定义条数）"，且 `SelectedNames()` 要改成 `SelectedIds()`（返回 `c:`/`g:` 也带着）。**这是 T04 里最容易漏的一处**，见 §5 风险 ①。

### 3.5 P0-7 收藏夹

**树形 UI：用 WPF 自带 `TreeView`，不自绘。**

- 理由：`TreeView` 自带展开/折叠/键盘导航，两级结构不值得自绘；本仓没有自绘树的先例，自绘拖拽命中判定是纯新增风险。
- **必须做的事**：`ItemContainerStyle` / `HierarchicalDataTemplate` 要跟主题走。`UI/Theme/` 下是否有现成的 `TreeView` 样式，我**没能确认** → **需工程师现场确认**；没有就照 `QbarSettingsView` 里现有 `ListView` 的样式手写一套（别引新主题键）。
- 虚拟化：`TreeView` 默认不开虚拟化，固定项一般几十条，可接受；若用户报卡，再上 `VirtualizingStackPanel`。

**拖拽排序如何持久化**

- 拖放结束时，只重算**受影响的那两个目录**（源目录 + 目标目录），把各自的条目按新顺序写 `SortIndex = 1,2,3…`，并写 `SortStamp = <本次时间戳或一个自增序号>`。然后一次 `RequestSave`。
- **不要用列表下标当序**：跨目录移动会让两个目录的下标同时变，且"删中间一条"会让后面全部错位（这个坑 `GridPage` 的注释已经写过一次："用名字而不是下标，是因为下标会在删掉中间一页时让后面所有绑定整体错位一格"）。
- **手动序 与 既有热度序（`FavoriteUsage.OrderByHeat`）的优先级必须写死一条规则**：
  ```
  同一目录内：
    若该目录里所有条目 SortIndex == 0  → 完全沿用今天的 OrderByHeat（老行为，一个字节不变）
    若该目录里存在 SortIndex > 0        → 完全按 (SortIndex, Key)，热度**不参与**
  ```
  理由：半热半手会做出"用户拖好的顺序过一会儿自己变了"这种最招人恨的体验。`SelfTest.FavoriteSort.cs` 已有热度的断言，新规则**只加不改**。

**图片/富文本存哪**

- 目录：`<AppPaths.DataDir>\qbar\favorites\`（新建），文件名 = `sha1(源字节).前16位 + 扩展名`。
- `QEntry.ImageRef` / `RichRef` **只存文件名**，理由照抄 `BarSettings.IconOverrides` 的注释："路径会随数据目录搬家失效（便携版换盘、云同步目录改名）"。
- 去重：同一张图被收藏两次 → 同一个文件名，两个 `QEntry` 指向同一个文件。删除条目时**不删文件**（另一个条目可能还在用）；清理走一个显式的"清理未引用图片"按钮（本次可不做，留 TODO）。
- 富文本：`RichRef` 指向一个 `.xaml`（`TextBlock` 的 `Inlines` 片段）或 `.rtf`。**建议 `.xaml`** —— WPF 原生、无需第三方、可直接 `XamlReader.Parse`。**但 `XamlReader.Parse` 是不安全反序列化，只允许读我们自己写出的文件，且写之前要过一遍白名单元素**（`Run`/`Bold`/`Italic`/`LineBreak`/`Hyperlink`），这条要写进 `FavoriteStore` 的注释与自检。
- `Value` 对这两种类型只放**纯文本预览**（前 200 字）：`QEntry.MatchesColumn(entry, filter, "value")` 与"内容列"宽度都依赖 `Value` 是短文本。

---

## 4. 自检用例清单（28 条）

新增文件：`SelfTest.BarEntries.cs`（T01）、`SelfTest.BarHotkey.cs`（T02）、`SelfTest.BarGridLayer.cs`（T03）、`SelfTest.FavoritesTree.cs`（T05）。T04 的用例分放在 `SelfTest.BarEntries.cs` 与 `SelfTest.Qa.cs`（**只追加，不改既有断言**）。

全部注册进 `SelfTest.cs` 的 `RunAll`（照现有 `T(nameof(TestXxx), TestXxx);` 的写法，放在对应 `Section("…")` 里）。

| # | 用例（方法名） | 落点 | 输入 | 期望 |
|---|---|---|---|---|
| 1 | `TestBarLegacyItemsIdentical` | BarEntries | 构造 `BarSettings{Items=["文字识别","翻译","\|","百度","必应"]}`，`EntriesVersion=0` | `EnsureDefaults()` 后 `Items` 逐元素相等、顺序相同、`\|` 在第 3 位 |
| 2 | `TestBarEntriesNormalizeIdempotent` | BarEntries | 同上，连续 `Normalize` 三次 | 三次结果序列化后**字符串完全相等** |
| 3 | `TestBarEntriesDedupe` | BarEntries | `Items=["百度","百度","必应"]` | 结果 `["百度","必应"]`（**显式钉住"去重会少一格"这个决定**） |
| 4 | `TestBarEntriesDanglingKept` | BarEntries | `Items=["c:nope","g:deadbeef","百度"]`，两张表都空 | `Items` 原样保留 3 条（**不删**）；`Resolve` 只返回 1 条，且不抛 |
| 5 | `TestBarEntriesVersionStamp` | BarEntries | `EntriesVersion=0` | `Normalize` 后 `==1`；再跑一次仍是 1（不重复迁移） |
| 6 | `TestBarEntriesEmptyGetsDefaults` | BarEntries | `Items=[]` | `== BarCatalog.DefaultItems`（10 条） |
| 7 | `TestBarEntriesUnknownStillDropped` | BarEntries | `Items=["不存在的东西"]` | `Resolve` 返回 0 条，`Normalize` **不动** `Items`（保留 1 条，与今天一致） |
| 8 | `TestBarEntriesResolveSeparator` | BarEntries | `Items=["\|"]` | `Resolve[0].Kind == "sep"`，`BarCatalog.IsSeparator` 为 true |
| 9 | `TestEngineDefNormalize` | BarEntries | `EngineDef{Id="", Name="x", Kind="bogus"}` | `Normalize` 后该条**被丢**（无 id 无法被引用）；`Kind` 非法在**有 id** 时回落 `search` |
| 10 | `TestEngineDefIdPrefix` | BarEntries | `EngineDef{Id="baidu-map", Name="地图"}` | `Normalize` 后 `Id == "c:baidu-map"` |
| 11 | `TestBarEntriesNewIdUnique` | BarEntries | 连续两次 `NewId(bar, "地图")` | 第二个 id ≠ 第一个，且都以 `c:` 开头、只含 `[a-z0-9-]` |
| 12 | `TestGoEntryNormalize` | BarEntries | `GoEntry{Id="", Type="ftp", Target="", Name=""}` | 整条被丢；`Type` 非法但 Target 有效时回落 `url` |
| 13 | `TestGoEntryProbeWhitelist` | BarEntries | `Probe="weird"` | `Normalize` 后 `Probe==""` |
| 14 | `TestEntryPeersPrunedToItems` | BarEntries | `EntryPeers={"c:gone":["baidu"], "文字识别":["", "baidu","baidu"]}`，`Items=["文字识别"]` | 结果只剩 `文字识别 → ["baidu"]`（去空、去重、清理游离键） |
| 15 | `TestBarSettingsCloneCarriesNew` | BarEntries | 填满 4 个新集合 + 4 个热键字段，`Clone()` | 新对象含全部值，且 `CustomEngines[0]` **不是同一个实例**（深拷） |
| 16 | `TestBarHotkeyAll26Resolvable` | BarHotkey | 遍历 `BarCatalog.All.Where(IsHotkey)`（26 条） | 每条 `TryNormalize` 为 true 且 `ResolveCombo.vk != 0`；失败时消息里带 `bad` 段 |
| 17 | `TestBarHotkeyAliases` | BarHotkey | `"win+."`、`"win+plus"` | 都能规整出非 0 vk（**P0-2 的守门用例**） |
| 18 | `TestBarHotkeyNoInjectInSelfTest` | BarHotkey | 装 `InputSender.TapAllForTest` 探针，发 `"ctrl+w"` | 探针收到 `Ctrl` down / `W` down / `W` up / `Ctrl` up **四条，顺序精确**；`InputSender.DryRun=true` 时 0 次真实注入 |
| 19 | `TestBarHotkeySystemOwned` | BarHotkey | `Send("win+l")` | 返回 **true**（"已发出，系统接管"），且日志含"系统接管"（**不能返回 false，否则横条不收**） |
| 20 | `TestBarHotkeyRejectsGarbage` | BarHotkey | `"ctrl+"`、`""`、`"ctrl+nosuchkey"` | 返回 false + 有日志；不抛 |
| 21 | `TestBarHotkeyComboParse` | BarHotkey | `HotkeyCombo.Parse("Ctrl+Alt+O")` | `Mods == ModControl\|ModAlt`，`Vk == 0x4F`（复用既有 `HotkeyCombo`，防止"两套解析器"） |
| 22 | `TestGridPageLayoutAuto` | BarGridLayer | `Rows=0, Cols=0, Items.Count=10` | 推出来的行列数使格子为正方形、总格数 ≥ 10，且末行不挤成 1 个 |
| 23 | `TestGridPageLayoutFixed` | BarGridLayer | `Cols=4, Items.Count=10` | 3 行；第 3 行 2 格；返回的矩形两两不重叠 |
| 24 | `TestGridPageLayoutZeroInherits` | BarGridLayer | 5 个字段全 0 + `BarSettings.IconSize=28` | 算出的 `CellSize` 与 v1.8.16 的观感口径一致（断言等于"按 IconSize 推出的值"，不许写回配置） |
| 25 | `TestGridPageCloneCarriesLayout` | BarGridLayer | `GridPage` 填满 5 个新字段 `Clone()` | 5 个值全部带过去（**`Clone` 漏字段是本仓反复出过的 bug**） |
| 26 | `TestFavoriteTreeTwoLevels` | FavoritesTree | 老数据 3 条（只有 `Group`）+ 新数据 3 条（`Group`+`Dir2`） | 建成 2 个一级节点，其中 1 个有 2 个二级节点；**6 条一条不少** |
| 27 | `TestFavoriteManualSortWins` | FavoritesTree | 同目录 A: `SortIndex=0/0`，B: `SortIndex=2/1` | A 走 `OrderByHeat`（原行为），B 严格按 `SortIndex` |
| 28 | `TestFavoriteStoreNoAbsolutePath` | FavoritesTree | `FavoriteStore.Put(bytes)` → 序列化该 `QEntry` | JSON 里只出现文件名，**不出现 `:\` 或 `\\`**（数据目录搬家的守门断言） |
| 29 | `TestFavoriteRichTextWhitelist` | FavoritesTree | 喂一个含 `<Image>` / `<Script>` 的 XAML 片段 | 被拒绝（返回 false），日志一条 warn，不抛 |
| 30 | `TestBarExecutorGotoDispatch` | BarEntries | 造 3 条 `GoEntry`（app/url/file），装 `BarExecutor` 的探针 | app 走启动、url 走 `OpenUrl`、file 走 `FolderOpen`；**一条 `BarExecutor` 的既有分支都没变**（对 `sep`/`search`/`open` 各跑一次回归断言） |

> 说明：上表 30 条，超出要求的 20 条。其中 **16/17/19 是本次最重要的三条**（它们直接对应 §5 的两处翻车点与"26 格点了没反应"这个原始问题）。

---

## 5. 风险与回退

### 5.1 最可能编译不过的地方

| 位置 | 症状 | 规避 |
|---|---|---|
| `IQaActionHost.RunOcr` 加可选参数 | 接口改了，`SelfTest.Qa.cs` 里的假宿主编译报 CS0535 | 加参数**必须给默认值**（`= null`），一处改完全部编译；在 T04b 的验收里明确列出"三处实现" |
| `BarEnginePicker.SelectedNames()` → `SelectedIds()` | `SelectionView.xaml.cs:210,508,573` 三处调用点同时改 | T04c 一次性完成，不留中间态 |
| `BarCatalog` 三处"按 Name 算键" → "按 `item.Key` 算键" | `TryGetCachedIcon` 是 `internal`，`SelfTest.BarPanel` 有断言依赖缓存键格式 | 只改 `CacheKeyFor/OverrideFor/ForgetIcon` 的**取值表达式**，不改键的拼接格式；`SelfTest.BarPanel` 的断言应保持绿 |
| 新增 `.xaml` | 理论上 SDK 默认 glob 收 `Page`，但本 csproj 显式列了 `Resource`/`EmbeddedResource` | **需工程师现场确认**：新增 4 个 `.xaml` 后 `dotnet build` 是否直接通过；不通过就在 csproj 里显式 `<Page Include="…"/>`（这是唯一允许改 csproj 的情形） |
| T02 让 `ActionCatalog` 遍历 `BarCatalog.All` | 构造期强制加载 `bar-engines.json`，日志顺序变化；JSON 损坏时按键页要能开 | 用 `try/catch` 包住：加载失败 → 不注册 26 个 `bar.hk:` 动作，其余动作照常 |

### 5.2 迁移可能丢数据的点（本项目最敏感，逐条写清）

| # | 点 | 后果 | 处置 |
|---|---|---|---|
| **1** | **`MergeKeepingSeparators` + `SelectedNames()` 抹掉新条目** | 用户改一次透明度 → 自定义引擎与直达条目**集体消失**，日志零字 | `MergeKeepingSeparators(selected, before)` 的定位规则是"遍历 before、只统计**真的进了新结果**的条目"。`c:`/`g:` 条目不在 `Everything` 目录里 → 不会被勾选 → 被静默丢弃。<br>**修法**：把 `bar.Items` 里所有 `c:`/`g:`/`\|` 条目当成"不可勾选但必须保留"，在 merge 里与分隔线同等待遇（加一个 `BarEntries.IsPinnedToken` + 一条 `TestBarEntriesSurvivePickerSave` 用例）。**这是 T01 的必做项，不能挪到 T04** |
| **2** | N4 去重 | 有重复名字的老配置**少一格** | 用例 3 显式钉住；发布说明写一句 |
| **3** | `Clone()` 漏新字段 | 点"取消"后自定义引擎/直达/网格布局回退 | 用例 15/25；`BarSettings.Clone` 那条手写兜底路径**逐字段补**（本仓已因它出过 `GridPages` 那次） |
| **4** | `SettingsStore.CopyInto` | `target.Bar = copy.Bar;` 已覆盖整个分区，**新字段自动跟随**（`BarSettings` 顶部注释写过这条）。`Qbar` 同理 | 不需要改 `CopyInto`；但要**读一遍那段注释**确认它仍然是整分区赋值（若有人改成逐字段，T05 必须补） |
| **5** | 收藏夹图片/富文本只在数据目录 | 用户"重置设置"后图还在但条目没了（反之亦然） | 设置备份/恢复（`InputPlus Back`）是否包含 `qbar\favorites\` —— **需工程师现场确认** `BackupView`/`RestoreWindow` 的打包范围；不包含就加进去，否则"恢复备份后收藏的图打不开" |
| **6** | `--selftest` 在真实数据目录跑 | 见 `docs/DATA-LOSS-POSTMORTEM-2026-11-17.md` | 本次新增的 4 个自检文件**一律不得读写真实 `settings.json`**（只造内存对象与临时目录）。任何需要落盘的用例必须走 `Path.Combine(Path.GetTempPath(), "ip-…-" + Guid)`，照 `SelfTest.FavoriteSort` 的写法 |

### 5.3 每个任务怎么单独回退

| 任务 | 回退动作 | 残留风险 |
|---|---|---|
| T01 | 删 3 个新文件 + 删 `BarSettings`/`GridPage`/`QEntry` 的新字段 + 删 `EnsureDefaults` 里那一行 `Normalize` + `BarCatalog` 三行改回 `item.Name` | 用户配置里多出的 `CustomEngines: []` / `EntriesVersion: 1` 等键，**旧 exe 会忽略**（`PropertyNameCaseInsensitive` + 无 `[JsonExtensionData]` 严格模式），无副作用 |
| T02 | `Bar.HotkeysEnabled = false` 即静默（无需改代码）；或删 `BarHotkeyService` 的构造与 `Apply()` 调用 | `BarHotkeyCatalog.Send` 回退成 `v1` 的空实现 + 日志 |
| T03 | 删 `GridPageWindow` + `ShowGridPage`，入口指回 `BarGridWindow` | `GridPage` 的 5 个字段留着不读，无害 |
| T04 | **按 a/b/c 分别回退**：<br>a) 删 `BarGo.cs` + `IsGoto` 分支（`Resolve` 仍会造出 `Kind="goto"` 的条目 → 落到"未知 kind"的 warn 分支，点了没反应但**不崩**）<br>b) `RunOcr` 的 `peers` 传 null（等价于今天：读全局 `OcrPeers`）<br>c) `VisibleEngines` 退回 `BarCatalog.Everything` | a) 与 c) 的残留：用户已建的自定义引擎/直达**数据仍在**，只是 UI 里看不到 —— 这是有意的（恢复后能复活） |
| T05 | UI 退回 `ListView`，忽略 6 个新字段 | 已落盘的图片文件留在 `qbar\favorites\`（不删文件，见 §3.5） |

---

## 6. 明确"本次不做"

| 排除项 | 为什么 |
|---|---|
| **P0-8 图标编辑器 AI 抠图 / 涂抹 / 导出** | 要引 `onnxruntime` + 模型下载 + 画布笔刷，与本次数据模型工作零重叠；而且会新增一个原生/二进制依赖，直接撞上 `InputPlus.csproj:201-230` 那四条 `Ensure*Native` 硬拦的纪律（本次**不新增 dll**）。现有闭式抠图 `ipqa_matte` 保持不动 |
| **横条"分组标题"条目（`h:` 语法）** | 语法位已在 §1.3 留好，但七条 P0 没有一条要求它。分隔线已经能满足"把 10 个引擎分组"的需求。做了就是超范围 |
| **`Recent` / 「最近用过」改成存 id** | 会把"设置页最近使用"的既有序列表语义换掉，属于 P1。本次 `Recent` 仍是引擎名，自定义/直达条目**不进最近列表**（可接受的功能缺口，写进发布说明） |
| **`GridPage` 溢出的翻页/滚动** | P0-3 只要"独立弹层 + 尺寸可配"。格子超过 `Rows*Cols` 时**截断 + 日志一条 warn**，不实现翻页 |
| **Qbar 面板里的收藏树** | P0-7 说的是"收藏夹目录树没了"。本次只做**设置页**的树；Qbar 空态面板里仍然平铺（`Pinned` 的读取逻辑一行不改） |
| **图片收藏的"清理未引用文件"** | 属于运维功能，留 TODO |
| **热键的"按下显示 OSD 提示"** | 属于 P2 打磨 |
| **所有 P1 / P2（产品矩阵 §4 起的条目）** | 本次范围就是 §3 的 P0-1~P0-7 |

---

## 7. 共享知识（给工程师的约定）

```
1. JSON 键名 = 属性名 PascalCase（SettingsStore.JsonOptions 没有 PropertyNamingPolicy，已核实）。
2. "0 = 没设过 / 空串 = 合法值"：任何新数值字段如果 0 有独立语义，一律沿用
   BarSettings.PanelWidth 那套（读取侧现算默认值，EnsureDefaults 只夹非 0，绝不写回默认值）。
3. Core 不引用 WPF 类型：窗口一律走接口（IQaActionHost / IBarSurface）或 ActionContext 事件。
4. 新增动作只在 Core/Actions/ActionCatalog.cs 加行；文案进 Core/Bar/BarStrings.cs
   （不碰 src/InputPlus.Localization —— 那里有别人未提交的活，且自检断言"横条窗口里不出现裸露中文"）。
5. 自检按业务域拆 SelfTest.<域>.cs，挂 SelfTest partial；既有 4,349 条 Check( 不许删、不许弱化。
6. 自检绝不读写真实数据目录（DATA-LOSS-POSTMORTEM 那一课）。
7. 分层/非分层在建 HWND 时定死：新窗口必须在类注释里写明选了哪种 + 理由。
8. 收发按键一律带 dwExtraInfo（InputSender.TagOf / LevelOf），并且要防"驱动抹标记"的重发回声。
9. 用户可控字符串进路径之前必须过消毒（BarIcons.SanitizeFileName 是既有实现）。
10. 日志里不写 URL 全文（用 BarExecutor.Shorten 的 200 字口径）、不写凭据（QaSettings 的硬约束）。
```

---

## 8. 需工程师现场确认（我没能下结论的，别猜）

1. **`KeyName` 里放大镜键（`VK_OEM_PLUS`=0xBB）的名字**。fallback 用 `vk0xBB`（`KeyName.VkOf` 原生支持）。
2. **新增 4 个 `.xaml` 是否需要显式 `<Page Include>`**（本 csproj 显式列了 Resource/EmbeddedResource，Page 是隐式 glob）。
3. **`UI/Theme/` 下有没有可复用的 `TreeView` 样式**（`FavoriteTree` 要跟主题）。
4. **设置备份（`InputPlus Back`）是否已包含 `<数据目录>\qbar\`**（决定要不要把收藏的图一起打包）。
5. **≡ 按钮是否改成打开新的网格弹层**（产品决定；不改的话 P0-3 只做热键/动作两个入口）。
6. **`EnsureDefaults` 里 N4 去重**是否允许"横条可能少一格"（我主张允许 + 发布说明；若不允许，去重挪到 `Resolve` 侧）。
7. **`win+l` / `win+d` / `win+tab` / `win+shift+s` 四条**在 Remote Desktop / 非交互会话下的行为（`RegisterHotKey` 与 `SendInput` 都可能被策略拦）。
8. **`ActionCatalog` 构造期强制加载 `bar-engines.json`** 是否影响启动耗时预算（`BarCatalog.Load` 会读一次内嵌资源并反序列化 777 条）。

---

## 附录 A：任务依赖图

```mermaid
graph TD
    T01["T01 数据模型+迁移+存取<br/>3.5d · 第一批"]
    T02["T02 输入侧 P0-1+P0-2<br/>4.5d"]
    T03["T03 网格弹层 P0-3<br/>3.5d"]
    T04["T04 条目类型 P0-4/5/6<br/>7.5d（a/b/c 三次提交）"]
    T05["T05 收藏夹 P0-7<br/>6.0d"]

    T01 --> T02
    T01 --> T03
    T01 --> T04
    T01 --> T05
```

**关键性质**：`T02 / T03 / T04 / T05` 两两之间**没有依赖**，可并行、可任意减项交付。唯一的硬前置是 T01。

## 附录 B：已被核实存在的文件（本设计引用的全部落点）

```
src\InputPlus\Core\Bar\BarSettings.cs              686 行   已核实
src\InputPlus\Core\Bar\BarCatalog.cs               876 行   已核实（Assets/bar-engines.json 内嵌，csproj:120）
src\InputPlus\Core\Bar\BarEngineItem.cs            108 行   已核实
src\InputPlus\Core\Bar\GridPage.cs                  59 行   已核实（含 GridAppRule）
src\InputPlus\Core\Bar\BarExecutor.cs             219 行   已核实（hotkey 空实现在 102-110 行）
src\InputPlus\Core\Bar\BarService.cs              640 行   已核实（ShowAt 在 433 行；mode=="hotkey" return 在 244 行）
src\InputPlus\Core\Bar\BarAppRule.cs                       已核实
src\InputPlus\Core\Bar\BarAppRules.cs                      已核实（ItemsFor 在 133-141 行）
src\InputPlus\Core\Bar\GridPageResolver.cs                 已核实
src\InputPlus\Core\Bar\BarStrings.cs                       已核实
src\InputPlus\Core\Bar\BarIcons.cs                503 行   已核实（IconsDir 在 160 行）
src\InputPlus\Core\Bar\BarCellKind.cs            112 行   已核实
src\InputPlus\Core\Bar\IBarSurface.cs                      已核实
src\InputPlus\Core\Actions\ActionCatalog.cs       945 行   已核实（Add 在 130 行，qbar: 循环是既有先例）
src\InputPlus\Core\Actions\ActionContext.cs                已核实
src\InputPlus\Core\Actions\CustomKeyRunner.cs               已核实（TryNormalize/ResolveCombo/ChordScanned 路径）
src\InputPlus\Core\Actions\CustomKeySpec.cs                 已核实
src\InputPlus\Core\Input\InputSender.cs          2011 行   已核实（ChordScanned 在 1367 行；dwExtraInfo 在 626/1162/1785）
src\InputPlus\Core\Input\KeyName.cs                        已核实（VkOf 在 251 行；vk0x 兜底在 257-267）
src\InputPlus\Core\HotkeyCombo.cs                   75 行   已核实
src\InputPlus\Core\Settings\AppSettings.cs       2092 行   已核实（QEntry 在 340 行；SchemaVersion 在 1735）
src\InputPlus\Core\Settings\SettingsStore.cs     3241 行   已核实（JsonOptions 13-19；CopyInto 80-115）
src\InputPlus\Core\Qa\QaSettings.cs               203 行   已核实（OcrPeers 在 42 行）
src\InputPlus\Core\Qa\IQaActionHost.cs                     已核实
src\InputPlus\Core\FileDialog\FileDialogBarService.cs      已核实（RegisterHotKey 先例 1240-1300）
src\InputPlus\UI\Controls\BarEnginePicker.cs      325 行   已核实（hotkey 灰掉在 265-269 行）
src\InputPlus\UI\Views\SelectionView.xaml.cs               已核实（merge 在 210；PerApp 在 573）
src\InputPlus\UI\Windows\BarSettingsWindow.xaml(.cs)       已核实
src\InputPlus\UI\Windows\GridPagesWindow.xaml(.cs)         已核实
src\InputPlus\UI\Windows\BarGridWindow.xaml.cs    514 行   已核实（.Pages.cs 385 / .Panel.cs 924）
src\InputPlus\UI\AppHost.cs / AppHost.Windows.cs  517 行   已核实（ShowBarGrid 在 368）
src\InputPlus\UI\QaActionHost.cs                 380 行   已核实
src\InputPlus\UI\Windows\OcrResultWindow.xaml.cs           已核实（OcrPeers 在 73 行）
src\InputPlus\UI\Windows\FavoriteCaptureWindow.xaml(.cs)   已核实
src\InputPlus\UI\Views\QbarSettingsView.xaml(.cs) 1495/4427 行 已核实
src\InputPlus\SelfTest.cs                                  已核实（RunAll 注册表，Bar 组在 530 行起）
src\InputPlus\SelfTest.Bar.cs / .BarPanel.cs / .Qa.cs / .Favorites.cs / .FavoriteSort.cs  已核实
src\InputPlus\Assets\bar-engines.json                      已核实（777 = open 407 / search 344 / hotkey 26）
src\InputPlus\InputPlus.csproj                    已核实（内嵌资源 120 行；四条 Ensure*Native 201-230）
docs\DATA-LOSS-POSTMORTEM-2026-11-17.md                    已核实
docs\design\QA-FEATURE-MATRIX-2026-12-11.md                 已核实（P0 表在 255-262 行）
```
