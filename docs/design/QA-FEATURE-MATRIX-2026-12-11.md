# Quick Achieve → Input-Plus 功能对照与缺口矩阵

- 版本：2026-12-11
- 作者：许清楚（产品）
- 用途：**事实基线**。本文件只做对照、计数、缺口与风险，**不出方案**（方案由架构师出）。
- 口径：一行 = 一个用户可感知的功能点；状态只有三档（✅ 已实现 / ◐ 部分实现 / ❌ 未实现）；
  并入方式只有四个码（【W】WPF 重写 /【K】复用 ipqa 内核 /【D】搬数据资源 /【N】未做）。
  混合实现的行取**主手段**记码，另在表内注明依赖。
- 全部结论均已到代码里核过；核不实的集中在 §7「未核实清单」，不做推测。

## 0. 两边基线快照（先对齐事实）

| 项 | Quick Achieve（被并入） | Input-Plus（宿主） |
|---|---|---|
| 版本 | `Cargo.toml:6` = **3.0.8**；`CHANGELOG.md` 最新只记到 **v3.0.2（2026-12-03）**，**3.0.3–3.0.8 六个版本无记录**，故任何以 CHANGELOG 为窗口的改动量统计都会低估 | csproj / 文档口径 **v1.8.16** |
| 技术栈 | Rust + wry/tao（`Cargo.toml:35-36` **tao 0.37 / wry 0.57**，`Cargo.lock` 为 tao 0.37.2 / wry 0.57.1，与 README 一致；`windows` 0.62 / `webview2-com` 0.39 是 Win32 与 WebView2 绑定版本，**别与 wry 混淆**）+ 系统 WebView2；UI = 20 个 HTML/JS | .NET 10 + WPF（net10.0-windows）；UI = 全 XAML；系统能力全 P/Invoke；四个 Rust cdylib（ipidx / ipglass / iphook / **ipqa**） |
| 界面载体 | `ui/*.js`+`ui/*.html` **38 200 行**，另有 `ui/*.css` **7 681 行**（合计 45 881；`settings.css` 4 567 + `bar.css` 2 904 + `theme.css` 210），由 `build.rs` 压包进 exe | `UI/Views` 43 个文件（其中 **17** 个 `.xaml`）+ `UI/Windows` 100 个文件（其中 **42** 个 `.xaml`） |
| 引擎数据 | `ui/data/engines.json`：**777 条 / 27 类 / 661 条带别名 / kind 分布 open 407 · search 344 · hotkey 26 / toolbar 7 条**；`ui/data/icons` **399** 张 | `Assets/bar-engines.json` 同 777/27/661/407/344/26/7；`Assets/qa-icons.zip` 399 张（由 `tools/convert-qa-engines.py`、`tools/pack-qa-icons.ps1` 生成） |
| 内核 | `src/*.rs` 60 个，74 108 行（main.rs 19 684 / config.rs 9 100 / win.rs 5 554 / t.rs 2 879） | `src/ipqa/src/*.rs` **15 个，14 096 行**，只覆盖 ocr / trans / imgsearch / matting / qr / wechat_ocr / crypto / config(部分) / net / win(部分) |

> 结论先行：**"并入"目前只完成了三层**——① 引擎数据 + 图标（数据搬运，done）；② OCR/翻译/识图/二维码/抠图/微信 OCR（Rust 内核复用，done）；③ 划词横条本体（WPF 重写，done 度高）。
> **没有并入**的是 QA 的整层应用逻辑（main.rs + config.rs 共 28 700 行）：网格页、收藏夹、智能直达、自定义引擎、快捷键引擎、图标编辑器 AI、备份/同步/更新/自启的**业务规则**，IP 侧或另有自研等价物、或完全空缺。

---

## 1. 功能对照表

### 1.1 触发与横条本体（13 项）

| # | 功能点 | Quick Achieve 实现方式 | Input-Plus 现状 | IP 实现方式 | 证据 | 缺口说明 |
|---|---|---|---|---|---|---|
| A1 | 选中文字自动弹条（松手即弹） | 低级钩子看鼠标抬起 → 取选区 → 弹 `bar` 窗 | ✅ 已实现 | 【W】 | `Core/Bar/BarService.cs:40-52`（触发链路注释）；`BarSettings.cs:31 Enabled` / `:46 TriggerMode="active"` | 无 |
| A2 | 按住 Ctrl 才弹（与 A1 互斥、改完立即生效） | `triggerMode` 二选一 | ✅ 已实现 | 【W】 | `BarSettings.cs:46`（select/ctrl/active/hotkey 四档）+ `:76 TriggerModeMigrated` 老配置迁移 | 无 |
| A3 | 没取到文字就不弹（可关，给识图/识别用空条） | `needsText` | ✅ 已实现 | 【W】 | `BarSettings.cs:331 NeedsText` | 无 |
| A4 | 横条空白处右键「最近用过」≤6 条 | `recent_engines` + 右键菜单 | ✅ 已实现 | 【W】 | `Core/Bar/BarRecent.cs`；`BarSettings.cs:150 RecentMax=6 / :153 Recent`；`SelectionBarWindow.xaml.cs:1301`（与面板共用同一投影） | 无 |
| A5 | 悬停 0.16 s 自绘名称提示 | 自绘 tooltip 小窗 | ✅ 已实现 | 【W】 | `SelectionBarWindow.xaml.cs:155`（160 ms 常量）、`:751 ShowTooltip` | 无 |
| A6 | 长按 ~0.3 s 拖走重排（其余格子让位、松手即存） | `bar.js` 长按拖拽（v2.13.2） | ✅ 已实现（阈值默认 400 ms，250–900 可调） | 【W】 | `Core/Bar/BarDrag.cs`（`CancelDistance`/`Move`/`TargetIndex`）；`BarSettings.cs:131 LongPressMs=400` | 出厂值比 QA 的 0.3 s 略长，属可调参数，不算缺口 |
| A7 | 分隔线是列表成员，可拖、位置会被记住 | `bar_list` 里的 `\|` 哨兵 | ✅ 已实现 | 【W】 | `BarCatalog.cs:141 SeparatorName="\|"`、`:163`（勾选合并时保住分隔线与相对位置） | 无 |
| A8 | 拖出横条松手 = 移出这一颗（移出前先变红） | `bar.js` 拖出判定 + 红框 | ❌ 未实现 | 【N】 | `SelectionBarWindow.xaml.cs:937 SetEdgeHighlight(BarDrag.AtEdge(...))` 只做**边缘高亮**；`BarDrag.cs` 只有 `Move`，无 remove；`Reordered` 事件只回传顺序 | 只能靠面板右键「移出」或设置页取消勾选移除，操作路径变长 |
| A9 | Shift 打勾多选、普通点一次合并执行 | `shiftKey` 打勾（`bar.js:5553`） | ✅ 已实现（另加**上限 8 条**） | 【W】 | `Core/Bar/BarSelection.cs:24 MaxCount=8`；`SelectionBarWindow.xaml.cs:1137-1178` | IP 多一条"一次最多 8 个"的硬限，QA 没有 |
| A10 | 悬停不收 / 空闲才收 / 走远就收 | 三条收起规则 | ✅ 已实现 | 【W】 | `BarSettings.cs:172 IdleHideSecs=5 / :180 AwayHidePx=400 / :188 ShowDelayMs`；`BarHoldCounter.cs`（面板打开时计数式抑制） | 无 |
| A11 | 设置 →「横条上的引擎」把引擎**行拖进**横条 | `settings.js` HTML5/自绘拖放（`settings.js:5189/5270`） | ❌ 未实现 | 【N】 | `UI/Windows/BarSettingsWindow.xaml.cs` 无 drag 相关代码；面板侧只有右键「加入/移出」（`BarGridWindow.Panel.cs:520`） | 配置横条要"进面板右键"或"设置页勾选"，比 QA 多一步 |
| A12 | 右下角「已使用：功能 · 软件」提示（同功能 60 s 去重） | `s-notifyFeature` / `s-notifySeconds` | ✅ 已实现 | 【W】 | `Core/Bar/FeatureNotifier.cs:17 DedupSeconds=60`；`BarSettings.cs:305 NotifyFeature / :322 NotifySeconds=3` | 无 |
| A13 | 横条外观细项：图标尺寸 / 内边距 / 圆角 / 底板不透明度 / 悬停前淡出 / 动画 / 阴影 / 上下方位 | 设置 →「横条外观」9 项 | ✅ 已实现（QA 这 9 项里除「主题底色取色」外都有对应项，见 F5；另多一项 DimDelayMs） | 【W】 | `BarSettings.cs:134 IconSize / :137 Alpha / :205 Padding / :215 Corner / :224 DimAlpha / :233 DimDelayMs / :241 Animations / :256 Shadow / :265 Position` | 无 |

### 1.2 双弹层与网格页（9 项）

| # | 功能点 | Quick Achieve 实现方式 | Input-Plus 现状 | IP 实现方式 | 证据 | 缺口说明 |
|---|---|---|---|---|---|---|
| B1 | 网格页是**独立弹层**，独立热键（默认 Ctrl+Shift+G）唤出 | 第二个 WebView 窗口 + `grid_hotkey`（`config.rs` 网格命令组） | ◐ 部分实现 | 【W】 | `UI/Windows/BarGridWindow.xaml.cs:1-40`（只能由横条右端 `≡` 打开）；`Core/Bar/BarService.cs:244`（TriggerMode=="hotkey" 直接 return，热键通道是空实现） | 没有"按热键直接出网格页"的路径；必须先划词把横条弹出来 |
| B2 | 网格页**行列 / 单元格尺寸 / 间距 / 圆角**可配 | `grid_rows` `grid_cols`（`config.rs:1950/1954`）+ 前端尺寸项 | ❌ 未实现 | 【N】 | `Core/Bar/GridPage.cs` 只有 `Name` + `Items`；`BarSettings.cs:106 GridPages` 无尺寸字段；面板列数来自 `BarTokens` 常量 | 只能全局一套网格观感，无法"横条一套、网格页另一套" |
| B3 | 网格页内容与横条内容**两套真值** | `bar_list` 与 `grid_pages` | ✅ 已实现 | 【W】 | `BarSettings.cs:91 Items / :106 GridPages / :115 GridDefault`；`GridPage.cs:1-30`（注释明确"两套独立内容"） | 无 |
| B4 | 按应用绑定（横条一份列表 / 网格页指定一页，互不影响） | 应用规则表（`@app` 哨兵 + 规则） | ✅ 已实现 | 【W】 | `BarSettings.cs:97 PerApp / :122 GridPerApp`；`Core/Bar/AppPattern.cs`、`BarAppRules.cs`、`GridPageResolver.cs`；`UI/Windows/WindowPickerWindow` 取前台 exe | 无（通配、优先级、大小写都实现了） |
| B5 | 网格页编辑态：点格子不执行、只编辑 | `editMode`（`bar.js:3814`） | ◐ 部分实现 | 【W】 | 编辑发生在独立窗 `GridPagesWindow.xaml.cs`（页名/成员/默认页/绑定），弹层内无编辑态 | 用户要"就地编辑"，IP 是"进设置页编辑"，少一步但多一跳 |
| B6 | 网格页长按 0.4 s 拎起格子拖动换位（其余让位） | `bar.js:4626` 网格长按拖拽 | ❌ 未实现 | 【N】 | `BarGridWindow.Pages.cs`（385 行）无 MouseMove/长按/拖拽；全仓 `grep LongPress` 只命中横条 | 网格页顺序只能在设置页或面板里改 |
| B7 | 拖到左右边缘停 0.4 s → 送到相邻页末尾 | `bar.js` 边缘计时 | ❌ 未实现 | 【N】 | 同上，无边缘计时/跨页搬运代码 | 跨页搬条目 = 摘出来再添加到另一页 |
| B8 | 「全部引擎」面板：780 条平铺 + 搜索 + 4 颗大类胶囊 + 最近使用 | `bar.js` 面板（v1.8.16 已对齐） | ✅ 已实现 | 【W】 | `UI/Windows/BarGridWindow.Panel.cs`（924 行，`PanelTab.All` / `AddRows` / `ApplyPanelFilter` / `BarRecent` 共用）；`Core/Bar/BarGroups.cs`、`PanelChunker.cs`、`BarIconPump.cs` | 无（上一轮设计文档 `docs/design/2026-12-11-bar-align-quickachieve-design.md` 已实现） |
| B9 | 面板/网格尺寸记忆 + 右下角抓手拖拽调整 | `bar-panel` 尺寸持久化 | ✅ 已实现 | 【W】 | `BarSettings.cs:285 PanelWidth / :294 PanelHeight`；`BarGridWindow.xaml.cs:80 _gripping` 抓手 | 无 |

### 1.3 引擎、条目与收藏（13 项）

| # | 功能点 | Quick Achieve 实现方式 | Input-Plus 现状 | IP 实现方式 | 证据 | 缺口说明 |
|---|---|---|---|---|---|---|
| C1 | 内置 777 条 / 27 类引擎表 | `ui/data/engines.json` | ✅ 已实现 | 【D】 | `Assets/bar-engines.json`（同 777/27，含 `toolbar` 7 条）+ `tools/convert-qa-engines.py` | 无 |
| C2 | 经典别名（「B站」→哔哩哔哩，共 661 条带别名） | 引擎数据 `alias` 字段 + 搜索加权 | ✅ 已实现 | 【D】+【W】 | 数据：`Assets/bar-engines.json`（661 条 alias）；匹配：`BarGridWindow.Panel.cs:810 Matches`（Name/Alias/Category 三路，大小写不敏感） | 横条本体没有搜索框，别名只在面板搜索里生效（QA 也主要在面板） |
| C3 | 搜索类引擎（344 条，`%s` 拼 URL） | `kind:"search"` + 前端替换 | ✅ 已实现 | 【W】 | `Core/Bar/BarExecutor.cs:77-90`（空文字不执行）；`BarEngineItem.IsSearch` | 无 |
| C4 | 打开类引擎（407 条，直接开网址） | `kind:"open"` | ✅ 已实现 | 【W】 | `BarExecutor.cs:92-100`（空 URL 记 warn 跳过）；`BarEngineItem.IsOpen` | 无 |
| C5 | 快捷键类引擎（26 条，点了发一次组合键） | `kind:"hotkey"` + `hotkey` 字段 | ❌ 未实现 | 【N】 | `BarExecutor.cs:102-110`：**注释明确写"v1 故意不做"**，点了只记一条日志 | 26 个格子点了没反应；从 QA 迁过来的用户会直接判定"功能坏了" |
| C6 | 自定义引擎（自建网页引擎 / 软件直达 / 快捷键引擎） | `custom_engines.rs` + 设置页三个表单（含"从程序取图标"） | ❌ 未实现 | 【N】 | `BarCatalog.cs:47` 资源名 + `:824 GetManifestResourceStream`（**只读内嵌资源**；`InputPlus.csproj:120` EmbeddedResource + 写死 LogicalName）；`BarSettings.cs:91 Items` 是 `List<string>`（**只存引擎名，不是引擎定义**）；`BarSettingsWindow.xaml.cs` 无"新建引擎"入口；`grep -rn 自定义引擎` 仅命中 `Core/Qa/QaImport.cs:204` 的注释 | **根因不是缺 UI，是缺数据结构**：IP 全库没有一个可写的"引擎定义"集合——引擎表由 `tools/convert-qa-engines.py` 一次性生成、编译期打进 exe 的静态 json，用户无从新增；IP 自有的 Qbar 引擎表是另一套，不能进划词横条 |
| C7 | 智能直达：录一条地址 → 自动判类型（软件/网址/文件）→ 自动填备注与图标 → 钉到横条 | `config.rs:437 Shortcut{kind,target,name,note,icon}` + 哨兵 `@go:<id>` + `clip_open.rs` | ◐ 部分实现 | 【W】 | IP 有等价物但**落点不同**：`Core/Qbar/FavoriteCapture.cs`（自动判 Browser/Folder/Dialog/Application/File）、`Core/Qbar/PinnedFiles.cs`、`UI/Windows/FavoriteCaptureWindow.xaml.cs:15/320/348`（自动填目标+备注+关键字）、`Core/Actions/SmartTarget.cs`（网址/文件夹/文件/命令识别） | 对象是 **Qbar 固定项（中键菜单）**，不是划词横条；也没有 `@go:` 这类"钉进横条"的条目类型 |
| C8 | 一键多模型：**一格**可绑多家 OCR/识图/翻译并行 | 哨兵 `@ocr:a+b`（`main.rs:16032`，v2.13.0） | ◐ 部分实现 | 【W】 | `Core/Qa/QaSettings.cs:42 OcrPeers`（**全局一份**）；`UI/Windows/OcrResultWindow.xaml.cs:73` 只有一处消费 | 只能配"全局并行名单"，不能按格绑；多模型的粒度丢了 |
| C9 | 三个内置动作条目（识别 / 翻译 / 识图） | `@ocr` `@trans` `@img` 哨兵 | ✅ 已实现 | 【W】 | `BarCatalog.cs:96 Actions`（刻意不进 777 避免破坏数据断言）；`BarExecutor.cs:113-160 ExecuteAction` | 无 |
| C10 | 收藏夹**两级目录** | `config.rs:1904/4550`（`children` 第二级） | ❌ 未实现 | 【N】 | `Core/Settings/AppSettings.cs:410 QEntry.Group`（**单级字符串**，空=未分组） | 只能一层分组 |
| C11 | 收藏内容支持 文字 / 图片 / 富文本 | `fav_cmds.rs:100 kind=="image"`、`:126 html` 富文本（`clip::set_rich_text`） | ❌ 未实现 | 【N】 | `QEntry` 只有 `Key/Value/Comment/IconPath/EngineIcon`（纯文本+路径），`QbarOptions.Pinned`（`AppSettings.cs:1543`） | 图片/富文本收藏无处存 |
| C12 | 收藏条目拖拽排序 | 收藏面板拖拽（`bar.js` + 收藏命令） | ❌ 未实现 | 【N】 | `UI/Views/QbarSettingsView.xaml.cs:633-653` 的 ▲/▼ 是**列表列头排序**，不是条目重排；无 drag；新增固定项固定插最前（`UI/AppHost.Favorites.cs:141`） | 顺序 = 添加顺序（+ 热度排序），用户无法手动排 |
| C13 | （IP 独有，QA 无）收藏使用热度排序 | — | ✅ 已实现 | 【W】 | `Core/Qbar/FavoriteUsage.cs`（score = 次数×10 + 7/30 天加成） | 反向差异：IP 更强，非缺口 |

> C13 不计入覆盖率分母（它不是 QA 的功能）。

### 1.4 OCR / 翻译 / 识图 / 二维码（12 项）

| # | 功能点 | Quick Achieve 实现方式 | Input-Plus 现状 | IP 实现方式 | 证据 | 缺口说明 |
|---|---|---|---|---|---|---|
| D1 | 本地 OCR：Windows OCR + 微信 OCR（含微信 4.1 `WeChatOcr.bin` 兼容） | `ocr_engines.rs` 本地引擎 + `wechat_ocr.rs` | ✅ 已实现 | 【K】 | `ipqa/src/ocr.rs`、`ocr_engines.rs`、`wechat_ocr.rs:378-393`（4.1 兼容注释在两边都有）；`QaNative.cs:434 Ocr` | 无 |
| D2 | 在线 OCR 十几家 + Key/Secret/Base/Model 四张表 | `ocr_engines.rs` 注册表 + `config.rs` 四张 map | ✅ 已实现 | 【K】 | `ipqa/src/ocr_engines.rs`（2 062 行）；`QaSettings.cs:54-63 OcrKeys/OcrSecrets/OcrBases/OcrModels` | 无 |
| D3 | 多引擎并行 + 结果窗每家状态条（排队 / 完成·用时 / 失败） | `ocr_plan.rs` + `ocr.html` 状态条 | ✅ 已实现 | 【W】（并行编排在 C#，引擎在 K） | `UI/Windows/OcrResultWindow.xaml.cs:126 "排队" / :159 "完成 · x.xs" / :174 "失败"`；`Task.WhenAll` 并行（同文件 :21 注释） | 源码里只见「排队 → 完成·用时 / 失败」三态文案，未见到独立的"识别中"文案，可视差异极小 |
| D4 | 横条上直接翻译（不必复制粘贴） | 横条 `@trans` → 翻译窗 | ✅ 已实现 | 【K】+【W】 | `BarExecutor.cs:130-140`；`UI/Windows/TranslateWindow.xaml.cs` | 无 |
| D5 | 翻译**流式输出**（首字 300–600 ms 上屏） | `trans.rs:284 translate_stream`（SSE 逐字） | ❌ 未实现 | 【N】（内核有能力，ABI 没暴露） | `ipqa/src/lib.rs:928 ipqa_translate` 是**整段阻塞**，无 delta 回调；`TranslateWindow.xaml.cs:20-27` 明说"不做流式，用分段模拟"；`Core/Qa/TranslateSegments.cs` 分段 | 观感差异明显：长段落要等整段返回；分段只是"第 3/7 段"进度 |
| D6 | 截图识图：百度 / Yandex / SauceNAO / trace.moe / AI 视觉 6 家 / 按图片地址 2 家 | `imgsearch.rs` + `imgupload.rs` | ✅ 已实现 | 【K】 | `ipqa/src/imgsearch.rs:177-306`（yandex/baidu/saucenao/tracemoe + tracemoe-url + AI 六家）；`QaSettings.cs:87 ImgSearchEngine` | 无 |
| D7 | 框选**直接执行**（从哪个入口进就只做哪件事，框完不再问） | `@ocr`/`@img` 各自的 presets | ✅ 已实现 | 【W】 | `Core/Qa/RegionAction.cs`（枚举 + Preset 语义）；`RegionCaptureWindow.xaml.cs:79-90`（两阶段只在 RegionAdjust 打开时才有）；`BarSettings.cs:346 RegionAdjust=false` | 无 |
| D8 | 万能框选（框完挑：识别 / 翻译 / 识图 / **二维码** / 复制图片） | `@any` 哨兵（`main.rs:10146`，v2.23.3） | ◐ 部分实现 | 【W】 | `RegionAction.cs` 的 `All` = Ocr / Translate / ImgSearch / CopyImage **4 个**，缺二维码；读码能力本身在（`QaNative.QrDecode`、`OcrResultWindow` 的二维码按钮） | 动作条少一颗"二维码" |
| D9 | 二维码生成 | `qrgen.html` | ✅ 已实现 | 【W】 | `Core/Qa/QrCode.cs:48 Encode`；`UI/Windows/QrWindow.xaml.cs`（141 行） | 无 |
| D10 | 二维码读码（框选/图片） | `qr.html` | ✅ 已实现 | 【K】 | `ipqa/src/qr.rs`；`QaNative.cs:594 QrDecode` | 无 |
| D11 | 识别结果窗：复制 / 重新识别（换引擎）/ 字数 / 用时 | `ocr.html` | ✅ 已实现 | 【W】 | `OcrResultWindow.xaml.cs`（顶部"引擎 · 字数 · 用时"，底部三键） | 无 |
| D12 | 翻译窗：分段进度 / 单段重试 / 取消 / 失败段标红留原文 | `trans.html` | ✅ 已实现 | 【W】 | `TranslateWindow.xaml.cs:20-45`（分段、重试一次、轮次号作废旧结果）；`RegionAction`/`TranslateSegments.cs` | 无 |

### 1.5 图标（7 项）

| # | 功能点 | Quick Achieve 实现方式 | Input-Plus 现状 | IP 实现方式 | 证据 | 缺口说明 |
|---|---|---|---|---|---|---|
| E1 | 图标编辑器基础：选图 / 两档尺寸预览 / 内缩 / 圆角 / 保存 | `iconedit.html`（52 KB） | ✅ 已实现 | 【W】 | `UI/Windows/IconEditorWindow.xaml.cs:16`（功能清单）、`:39-56`（草稿+活配置双写） | 无 |
| E2 | 「去掉背景」（抠图） | `matting.rs` 闭式抠图 + `aimatte.rs` AI | ◐ 部分实现 | 【K】（仅闭式） | `QaNative.cs:229` 注释明确"纯算法 Closed-Form，不联网、不要 onnxruntime"；`IconEditorWindow.xaml.cs:241 OnMatte` | 只有算法抠图，复杂背景/发丝效果不如 AI |
| E3 | AI 自动抠图（可选模型） | `aimodels.rs`（1 636 行）+ onnxruntime 下载（v3.0.1 起 SHA256 校验） | ❌ 未实现 | 【N】 | `ipqa/src/` 无 `aimatte.rs`/`aimodels.rs`/`ai_matting_cmds.rs`；`ipqa/src/lib.rs` 14 个导出无一个与 onnx 相关；QA 侧入口分散在 `iconedit_ai.rs` 与 `img_tools.rs`（设置页另有一个独立抠图工具：选图 → AI 抠 → 另存） | 模型下载/推理链路整层缺失，含设置页那条独立抠图工具 |
| E4 | 涂抹修饰（笔刷修边） | `iconedit.html` 涂抹层 | ❌ 未实现 | 【N】 | `IconEditorWindow.xaml.cs` 无 brush/涂抹相关方法 | 抠坏了一个角只能重来 |
| E5 | 抠图结果**导出**成图片 | `iconedit.html` 导出 | ❌ 未实现 | 【N】 | 编辑器只写回图标覆盖表（`BarIcons.SaveIcon`），无导出路径；QA 的另存来自 `img_tools.rs` 的 `ai_cutout_save` | 做好的图拿不出去（抠一张图另存这条路整条没有） |
| E6 | 自定义图标：**任意**引擎 / OCR / 翻译 / 收藏夹条目都能换图，换版本自动继承 | `icon_cmds.rs` + `overrides` 键（含 `@app:`/`@go:` 哨兵） | ◐ 部分实现 | 【W】 | `BarSettings.cs:359 IconOverrides`（引擎名→文件名）+ `BarIcons.cs`；覆盖范围 = 横条条目（777 + 3 动作）。OCR/翻译引擎、Qbar 收藏项的图标走 `QEntry.IconPath`/`EngineIcon`，是**另一套** | 三类条目的图标不统一；"换版本自动继承"靠数据目录里的 png，未做覆盖表迁移逻辑 |
| E7 | 图标视觉统一（按可见内容统一大小、内缩比例） | `inset` 字段 + 前端裁剪 | ✅ 已实现 | 【D】+【W】 | `BarSettings.cs:314 UnifyIcons / :369 IconInsets`；`BarIcons.ContentCropped` | 无 |

### 1.6 数据、系统与集成（17 项）

| # | 功能点 | Quick Achieve 实现方式 | Input-Plus 现状 | IP 实现方式 | 证据 | 缺口说明 |
|---|---|---|---|---|---|---|
| F1 | 本地加密备份 | `crypto.rs:1` **AES-256-GCM + Argon2id**（19 MiB/t=2/p=1） | ◐ 部分实现 | 【W】（IP 自研，非搬） | `Core/Sync/SyncService.cs`（本地备份/恢复）、`Core/Sync/CryptoBox.cs:18-32` **PBKDF2-HMAC-SHA256** | 算法不同 → **备份文件互不兼容**；QA 备份无法在 IP 恢复（且 KDF 弱一档） |
| F2 | WebDAV 云同步 | `webdav.rs`（1 103 行） | ✅ 已实现 | 【W】 | `Core/Sync/WebDavClient.cs`、`SyncService.cs`（`RestoreMode.Overwrite/Merge` 双模式） | 协议同（WebDAV），远端目录结构不同（不互通，只能各存一份） |
| F3 | 自动更新（检查 / 下载 / SHA256 校验 / 替换重启） | `update.rs`（2 177 行）+ `update.html` | ✅ 已实现 | 【W】 | `Core/Update/UpdateService.cs:19 Sha256 / :546 校验 / :634 ApplyAndRestart`；`UI/Windows/UpdatePromptWindow` | 无（IP 是替代实现，非同一更新源） |
| F4 | 主题：亮 / 暗 / 跟随系统 | `autotheme.rs` + `theme.css` | ✅ 已实现 | 【W】 | `AppSettings.cs:697 Theme="system"`；`src/InputPlus/Theme/{Light,Dark,Controls}.xaml` | 无（注：这是 IP 自研等价物，QA 的 `autotheme.rs` 329 行 grep 零命中、未并入，属双实现，见 §4.2 第 1 条） |
| F5 | 横条**主题底色** + 横条不透明度 | `--qs-bg-fill` + 不透明度滑杆 | ◐ 部分实现 | 【W】 | `BarSettings.cs:137 Alpha（底板不透明度）/ :224 DimAlpha`；底色只能跟主题（`Theme/*.xaml` + `BarTokens`），无取色项 | 不能单独给横条挑一个底色 |
| F6 | 启动密码（锁定页，启动先验密码） | `lock.html` + 启动密码 | ✅ 已实现 | 【W】 | `Core/Settings/StartupPassword.cs:63/74 Verify`；`UI/Windows/StartupPasswordWindow.xaml.cs`、`PasswordPromptWindow` | 无 |
| F7 | 配置导入导出（按分组勾选，含「智能直达」组） | `export.rs`（1 034 行）+ `export_cmds.rs` | ◐ 部分实现 | 【W】 | `Core/Sync/ExportImport.cs:29 ExportGroup{Id,Name,Keys,Private,DefaultChecked}` | 只导 IP 自己的 `AppSettings` 分组；QA 的引擎表/收藏/直达条目不在其内 |
| F8 | 开机自启：注册表与计划任务两条路 + 写完读回校验 + 每次启动自修复 | `autostart.rs`（898 行） | ✅ 已实现 | 【W】 | `Core/Settings/StartupManager.cs:12/22/259 NeedsRepair/329 计划任务/339 退回注册表`、`StartupTask.cs` | 无 |
| F9 | 便携模式（exe 旁放标记文件，数据回同级目录） | `portable.flag`（`config.rs:2965`） | ◐ 部分实现 | 【W】 | `Modules/HoldDrag/Platform/AppPaths.cs:56-92`：标记文件叫 **`portable.txt`**，数据落 `exe\data\` | 语义一致、文件名不同；从 QA 迁过来的便携用户把 `portable.flag` 放过去**不生效** |
| F10 | 托盘常驻 + 双击托盘进设置 + 首次运行无窗口 | `tray*` + `tray_cmds.rs` | ✅ 已实现 | 【W】 | `UI/TrayIcon.cs`（Theme 化菜单、`SetEnabled`、`Relocalize`） | 无 |
| F11 | 默认以管理员身份运行（配合计划任务避免 UAC） | 提权偏好 + 计划任务 | ✅ 已实现 | 【W】 | `Core/App/ElevationState.cs`、`ElevationHelper.cs`；`StartupManager.cs:22` 计划任务"登录时静默提权" | 无 |
| F12 | 中 / 英双语（含设置页即时切换） | `i18n.js` + `i18n.en.js`（202 KB） | ✅ 已实现 | 【W】 | `src/InputPlus.Localization/Core/Localization/Loc.cs:80`（zh-CN / en-US）、`:202`（不重启切换） | 无 |
| F13 | 剪贴板历史 | `cliphist.rs` + 设置页 | ✅ 已实现 | 【W】 | `UI/Windows/ClipboardHistoryWindow.xaml.cs`、`Core/Actions/ClipboardService.cs`、`Core/Text/ClipboardBackup.cs` | 无 |
| F14 | 文本处理：12 对符号包裹/拆包/换对 + 智能去空格 + 标点全半角 + 标题大小写 + 句首大写 + 去硬换行 | `text_ops.rs:14 WRAP_PAIRS（12 对）`、`:106 text_op_trim`、`:157 punct`、`:212 title`、`:233 sentence`、`:283 unwrap_lines` | ◐ 部分实现 | 【W】 | `Core/Text/TextActions.cs:404 WrapSelection(open,close)`、`:417 ChangeCase`；`ActionCatalog.cs:243 wrapSelection`（参数式单符号，非 12 对菜单） | 缺：智能去空格、全半角互转、句首大写、去硬换行、12 对符号的选择菜单 |
| F15 | 本地答案：算式 / 单位换算 / 日期星期 / 颜色 RGB-HSL / base64 / URL 解码 | `localanswer.rs`（775 行） | ◐ 部分实现 | 【W】 | `Core/Text/ExpressionEvaluator.cs:1-7`（只有 + - * / % ^、括号、常量、sqrt/sin/log 等函数）；`UI/Windows/MathBoardWindow` | 只有算式这一路；QA 的 `localanswer.rs`（775 行，含单位/日期/颜色/base64/URL 解码）grep 零命中、未并入，其余四类全无对应 |
| F16 | 快捷键独占：录的热键与别家撞车时只激发本软件（低级钩子截住） | `hook.rs:46-160 should_swallow_down`（v2.23.6） | ◐ 部分实现 | 【K】+【W】 | 吞键机制在：`Core/Input/KeyboardHook.cs:934-967`（`if (swallow) return new IntPtr(1)`）、`Core/Input/HotkeyEngine.Bindings.cs:276`、`src/iphook`（独立进程低级钩子） | 缺"要独占哪几个键"的登记表与开关（QA 的 `hotkeyExclusive`）；且 OCR/网格页热键本身不存在（见 B1/F17） |
| F17 | 全局热键唤出横条 / 框选识别（QA 默认 Ctrl+Alt+O）/ 网格页（Ctrl+Shift+G） | `shortcuts.rs`（1 301 行）+ `hook.rs` | ❌ 未实现 | 【N】 | `Core/Bar/BarService.cs:244`：`TriggerMode=="hotkey"` **直接 return**（`BarSettings.cs:46` 注释："只认热键…留给下一包接热键"）；`ActionCatalog.cs` 无任何 ocr/region/grid 类动作（三个动作只能从横条点） | QA 里"不划词也能按热键识别/开网格页"的整条路径缺失，IP 必须先有划词才有点击入口 |

---

## 2. 覆盖率统计

分母 = **70 项**：§1 六张表里所有带 ✅/◐/❌ 的行（A13 + B9 + C12 + D12 + E7 + F17 = 70），已剔除 C13（IP 独有功能，非 QA 功能）。
复核方式：`grep -cE '^\| [ABDEFC][0-9]+ \|' 本文件` = 71，减去 C13 = 70。

### 2.1 按实现程度

| 状态 | 条数 | 占比 | 逐条 |
|---|---|---|---|
| ✅ 完全实现 | **41** | **58.6%** | A1 A2 A3 A4 A5 A6 A7 A9 A10 A12 A13 B3 B4 B8 B9 C1 C2 C3 C4 C9 D1 D2 D3 D4 D6 D7 D9 D10 D11 D12 E1 E7 F2 F3 F4 F6 F8 F10 F11 F12 F13 |
| ◐ 部分实现 | **14** | **20.0%** | B1 B5 C7 C8 D8 E2 E6 F1 F5 F7 F9 F14 F15 F16 |
| ❌ 未实现 | **15** | **21.4%** | A8 A11 B2 B6 B7 C5 C6 C10 C11 C12 D5 E3 E4 E5 F17 |
| 合计 | **70** | 100% | |

### 2.2 按并入方式（一行只记一个**主**方式；混合实现的主方式见 §1 表内 `+` 注记；机器可读版见 §2.4）

| 并入方式 | 条数 | 占比 | 含哪些（主方式口径） |
|---|---|---|---|
| 【W】WPF 重写 | **45** | **64.3%** | 触发与横条 11、双弹层与网格页 6、引擎/条目/收藏 5、OCR·翻译·识图 6、图标 2、系统集成 15（含 12 条 ◐） |
| 【K】复用 ipqa 内核 | **7** | **10.0%** | D1 本地 OCR、D2 在线 OCR、D4 翻译、D6 识图、D10 读码、E2 闭式抠图、F16 吞键机制（其中 2 条为 ◐） |
| 【D】搬数据资源 | **3** | **4.3%** | C1 引擎表、C2 别名、E7 图标包与内缩表（3 条全 ✅） |
| 【N】未做（无并入手段） | **15** | **21.4%** | 与 §2.1 的 ❌ 15 条完全同一批（触发 2、网格 3、引擎与收藏 5、翻译 1、图标 3、热键 1） |
| 合计 | **70** | 100% | |

### 2.3 三个可以直接引用的结论

1. **真正"复用 Rust 内核"的只有 7 项（10.0%）**，且全部集中在"OCR / 翻译 / 识图 / 二维码 / 抠图 / 钩子"这一条线上；QA 的 28 700 行应用逻辑（`main.rs` 19 684 + `config.rs` 9 100）**一行未复用**。
2. **未实现的 15 项里，11 项卡在"IP 没有对应数据结构"**（A8 A11 B2 B6 B7 C5 C6 C10 C11 C12 F17），只有 4 项卡在技术（D5 流式 ABI、E3/E4/E5 依赖 onnxruntime 与画布笔刷）。
3. **部分实现的 14 项全部是"能跑，但语义/粒度被打折"**（例如 C8 多模型从"按格绑"降级成"全局一份名单"、F1 备份从 Argon2id 降级成 PBKDF2 且格式不互通）。
4. **判据边界（避免下游误读）**：状态列回答的是「**IP 今天有没有这个功能**」，**不是**「有没有复用 QA 的代码」。所以 F4 主题、F15 本地答案这类「IP 自研等价物」记 ✅/◐，而它们在 QA 侧的原文件（`autotheme.rs` 329 行 / `localanswer.rs` 775 行）**并未并入**、属双实现——复用维度记在 §4.2 与架构师方案的双实现漂移面里。**请勿据本表推断「已复用 xx%」**。

---

### 2.4 机器可读覆盖矩阵（CI 输入，脚本从 §1 生成）

用途：架构师阶段 0 用脚本生成本表做覆盖率比对，避免两份手工矩阵发散。**本节由脚本从 §1 生成，勿手改；以 §1 为唯一权威。**

格式：`功能点ID|状态|主并入方式|功能点名称`，一行一项，共 **70** 行（C13 为 IP 独有，已剔除）。
取值域：状态 ∈ `✅ ◐ ❌`；方式 ∈ `W`（WPF 重写）/ `K`（复用 ipqa 内核）/ `D`（转换脚本搬数据）/ `N`（未做）。
口径注意：§1 表第 5 列有 8 行是**复合码**（C2/E7=【D】+【W】、D4/F16=【K】+【W】、D3=【W】+注记、F1=【W】+注记、E2=【K】+注记、D5=【N】+注记）；本块统一取**首个码作主方式**，与 §2.2 统计口径一致，细节看 §1 原行。

```
A1|✅|W|选中文字自动弹条（松手即弹）
A2|✅|W|按住 Ctrl 才弹（与 A1 互斥、改完立即生效）
A3|✅|W|没取到文字就不弹（可关，给识图/识别用空条）
A4|✅|W|横条空白处右键「最近用过」≤6 条
A5|✅|W|悬停 0.16 s 自绘名称提示
A6|✅|W|长按 ~0.3 s 拖走重排（其余格子让位、松手即存）
A7|✅|W|分隔线是列表成员，可拖、位置会被记住
A8|❌|N|拖出横条松手 = 移出这一颗（移出前先变红）
A9|✅|W|Shift 打勾多选、普通点一次合并执行
A10|✅|W|悬停不收 / 空闲才收 / 走远就收
A11|❌|N|设置 →「横条上的引擎」把引擎**行拖进**横条
A12|✅|W|右下角「已使用：功能 · 软件」提示（同功能 60 s 去重）
A13|✅|W|横条外观细项：图标尺寸 / 内边距 / 圆角 / 底板不透明度 / 悬停前淡出 / 动画 / 阴影 / 上下方位
B1|◐|W|网格页是**独立弹层**，独立热键（默认 Ctrl+Shift+G）唤出
B2|❌|N|网格页**行列 / 单元格尺寸 / 间距 / 圆角**可配
B3|✅|W|网格页内容与横条内容**两套真值**
B4|✅|W|按应用绑定（横条一份列表 / 网格页指定一页，互不影响）
B5|◐|W|网格页编辑态：点格子不执行、只编辑
B6|❌|N|网格页长按 0.4 s 拎起格子拖动换位（其余让位）
B7|❌|N|拖到左右边缘停 0.4 s → 送到相邻页末尾
B8|✅|W|「全部引擎」面板：780 条平铺 + 搜索 + 4 颗大类胶囊 + 最近使用
B9|✅|W|面板/网格尺寸记忆 + 右下角抓手拖拽调整
C1|✅|D|内置 777 条 / 27 类引擎表
C2|✅|D|经典别名（「B站」→哔哩哔哩，共 661 条带别名）
C3|✅|W|搜索类引擎（344 条，`%s` 拼 URL）
C4|✅|W|打开类引擎（407 条，直接开网址）
C5|❌|N|快捷键类引擎（26 条，点了发一次组合键）
C6|❌|N|自定义引擎（自建网页引擎 / 软件直达 / 快捷键引擎）
C7|◐|W|智能直达：录一条地址 → 自动判类型（软件/网址/文件）→ 自动填备注与图标 → 钉到横条
C8|◐|W|一键多模型：**一格**可绑多家 OCR/识图/翻译并行
C9|✅|W|三个内置动作条目（识别 / 翻译 / 识图）
C10|❌|N|收藏夹**两级目录**
C11|❌|N|收藏内容支持 文字 / 图片 / 富文本
C12|❌|N|收藏条目拖拽排序
D1|✅|K|本地 OCR：Windows OCR + 微信 OCR（含微信 4.1 `WeChatOcr.bin` 兼容）
D2|✅|K|在线 OCR 十几家 + Key/Secret/Base/Model 四张表
D3|✅|W|多引擎并行 + 结果窗每家状态条（排队 / 完成·用时 / 失败）
D4|✅|K|横条上直接翻译（不必复制粘贴）
D5|❌|N|翻译**流式输出**（首字 300–600 ms 上屏）
D6|✅|K|截图识图：百度 / Yandex / SauceNAO / trace.moe / AI 视觉 6 家 / 按图片地址 2 家
D7|✅|W|框选**直接执行**（从哪个入口进就只做哪件事，框完不再问）
D8|◐|W|万能框选（框完挑：识别 / 翻译 / 识图 / **二维码** / 复制图片）
D9|✅|W|二维码生成
D10|✅|K|二维码读码（框选/图片）
D11|✅|W|识别结果窗：复制 / 重新识别（换引擎）/ 字数 / 用时
D12|✅|W|翻译窗：分段进度 / 单段重试 / 取消 / 失败段标红留原文
E1|✅|W|图标编辑器基础：选图 / 两档尺寸预览 / 内缩 / 圆角 / 保存
E2|◐|K|「去掉背景」（抠图）
E3|❌|N|AI 自动抠图（可选模型）
E4|❌|N|涂抹修饰（笔刷修边）
E5|❌|N|抠图结果**导出**成图片
E6|◐|W|自定义图标：**任意**引擎 / OCR / 翻译 / 收藏夹条目都能换图，换版本自动继承
E7|✅|D|图标视觉统一（按可见内容统一大小、内缩比例）
F1|◐|W|本地加密备份
F2|✅|W|WebDAV 云同步
F3|✅|W|自动更新（检查 / 下载 / SHA256 校验 / 替换重启）
F4|✅|W|主题：亮 / 暗 / 跟随系统
F5|◐|W|横条**主题底色** + 横条不透明度
F6|✅|W|启动密码（锁定页，启动先验密码）
F7|◐|W|配置导入导出（按分组勾选，含「智能直达」组）
F8|✅|W|开机自启：注册表与计划任务两条路 + 写完读回校验 + 每次启动自修复
F9|◐|W|便携模式（exe 旁放标记文件，数据回同级目录）
F10|✅|W|托盘常驻 + 双击托盘进设置 + 首次运行无窗口
F11|✅|W|默认以管理员身份运行（配合计划任务避免 UAC）
F12|✅|W|中 / 英双语（含设置页即时切换）
F13|✅|W|剪贴板历史
F14|◐|W|文本处理：12 对符号包裹/拆包/换对 + 智能去空格 + 标点全半角 + 标题大小写 + 句首大写 + 去硬换行
F15|◐|W|本地答案：算式 / 单位换算 / 日期星期 / 颜色 RGB-HSL / base64 / URL 解码
F16|◐|K|快捷键独占：录的热键与别家撞车时只激发本软件（低级钩子截住）
F17|❌|N|全局热键唤出横条 / 框选识别（QA 默认 Ctrl+Alt+O）/ 网格页（Ctrl+Shift+G）
```

---

## 3. 缺口清单（按「用户感知价值 × 实现难度」排序）

### P0 — 用户升级上来会立刻发现"我的功能没了"（8 条）

| # | 缺口 | 用户会怎么发现 | 难度（估） | 关联行 |
|---|---|---|---|---|
| P0-1 | **全局热键整条链路缺失**：没有"按热键出横条 / 出网格页 / 直接框选识别" | QA 用户习惯 Ctrl+Alt+O 直接框选识别；到 IP 上按了没反应，必须先在某个窗口里划一段字 | 中（`iphook`/`KeyboardHook` 有吞键与热键引擎，缺"把热键映射到 bar/grid/region 三个入口"的登记与动作） | F17、B1、F16 |
| P0-2 | **26 条快捷键类引擎点了没反应** | 横条上有格子、有图标、有名字，点下去静默无反应（日志才有解释） | 低（要一张"动作注册表"+ 合成按键；QA 的 `shortcuts.rs` 可直接对照语义） | C5 |
| P0-3 | **网格页不是独立弹层、且行列/单元格尺寸不可配** | "我的网格页呢？"——只能从横条右端 ≡ 进，且永远是一套观感 | 中（窗口 + 尺寸配置项 + 页级参数落到 `GridPage`） | B1、B2 |
| P0-4 | **智能直达（`@go:`）在横条上没有对应条目类型** | QA 横条上一半格子是直达（软件/网址/文件，自动备注+图标），迁过来全不见 | 中（数据结构 + 录入 UI + 执行分派） | C7 |
| P0-5 | **一键多模型不能按格绑定** | "这一格我配了 3 家模型一起跑"，IP 只有一份全局并行名单 | 低-中（把 peers 从全局挪到条目维度） | C8 |
| P0-6 | **自定义引擎无处落地** | 用户自建的网页/软件/快捷键引擎全丢，且新建不了 | 中（存储 + 三张表单 + 图标取用） | C6 |
| P0-7 | **收藏夹只剩单级分组、无图片/富文本、无法手动排序** | "我的收藏夹目录树没了""收藏的图打不开了" | 中-高（QEntry 模型要扩容 + 树形 UI + 拖拽） | C10、C11、C12 |
| P0-8 | **图标编辑器 AI 抠图 / 涂抹 / 导出缺失** | 打开编辑器发现只能"闭式去背景"，没有模型可选、没有笔刷、导不出图 | 高（onnxruntime + 模型下载 + 画布笔刷） | E3、E4、E5 |

### P1 — 用起来"手感不对/少了半截"（8 条）

| # | 缺口 | 难度 | 关联行 |
|---|---|---|---|
| P1-1 | 网格页长按拖动换位（0.4 s）与"拖到边缘送相邻页" | 中（横条已有 `BarDrag` 可参照） | B6、B7 |
| P1-2 | 拖出横条 = 移除（先变红） | 低（`BarDrag.AtEdge` 已经在算边缘） | A8 |
| P1-3 | 把引擎行**拖进**横条完成配置 | 中（WPF 拖放 + 落点插入） | A11 |
| P1-4 | 翻译流式输出（长段落等待感） | 中（需在 ipqa ABI 上加 delta 回调） | D5 |
| P1-5 | 万能框选动作条缺"二维码" | 低（`RegionAction` 加一枚 + `QrDecode` 已有） | D8 |
| P1-6 | 备份格式互不兼容（Argon2id vs PBKDF2）：QA 备份导不进 IP | 中（要么换 KDF 要么写转换器） | F1 |
| P1-7 | 配置导入导出不覆盖引擎/收藏/直达 | 中（`ExportGroup.Keys` 只认 `AppSettings` 属性） | F7 |
| P1-8 | 文本处理缺"去空格 / 全半角 / 句首大写 / 去硬换行 / 12 对符号菜单" | 低（纯函数，`text_ops.rs` 有现成算法可对照重写） | F14 |

### P2 — 细节与一致性（5 条）

| # | 缺口 | 难度 | 关联行 |
|---|---|---|---|
| P2-1 | 网格页没有"就地编辑态"（点格子只编辑） | 中 | B5 |
| P2-2 | 本地答案只剩算式一路（缺单位/日期/颜色/base64/URL 解码） | 低-中 | F15 |
| P2-3 | 便携模式标记文件名不同（`portable.txt` vs `portable.flag`） | 低（双认一个文件名即可） | F9 |
| P2-4 | 自定义图标不覆盖 OCR/翻译/收藏夹条目 | 中 | E6 |
| P2-5 | 横条不能单独取底色；OCR 结果窗只有三态文案（未见独立"识别中"） | 低 | F5、D3 |

---

## 4. 漂移风险清单（同时存在于 QA 与 IP 的"双份实现"）

### 4.1 直接代码副本（Rust 源在两边各一份，已量化差异）

| 文件 | QA 行数 | ipqa 行数 | 差异行数 | 漂移性质 | 风险 |
|---|---|---|---|---|---|
| `ocr.rs` | 1 366 | 1 381 | **151** | IP 侧单方面加固：UA 改名 `InputPlus/1.0`、所有错误串过 `net::redact` 打码（防 API Key 进日志/结果窗） | **高**：QA 后续若修 OCR bug，IP 不会自动获得；反之 IP 的打码修复也没回流 QA |
| `wechat_ocr.rs` | 2 622 | 2 673 | **71** | IP 侧增加数据目录兼容引擎/日志调整；4.1 `WeChatOcr.bin` 兼容两边都有 | **高**：这条链路最依赖微信版本变化，双份维护最容易岔 |
| `matting.rs` | 1 072 | 1 116 | **58** | IP 侧改造为库接口 | 中 |
| `ocr_engines.rs` | 2 045 | 2 062 | **23** | 可见性/注册表读取调整 | 中（引擎表是最常改的数据） |
| `trans.rs` | 795 | 801 | **8** | `redact` 打码 | 低-中 |
| `trans_engines.rs` | 587 | 592 | **7** | 同上 | 低-中 |
| `trans_vendor.rs` | 688 | 688 | **0** | 完全一致 | 低（但一旦改就分叉） |
| `imgsearch.rs` | 757 | 757 | **0** | 完全一致 | 低 |
| `crypto.rs` | 560 | 560 | **0** | 完全一致（这是**备份格式**的钥匙） | 低代码风险 / 高语义风险：IP 的备份根本没用它（见 F1） |
| `net.rs` / `win.rs` / `config.rs` | 115 / 5 554 / 9 100 | 411 / 342 / 176 | 302 / 5 488 / 9 276 | ipqa 只截取了所需片段（`redact` 等新增在 IP 侧） | 说明"复用"是**选择性拷贝**，不是共享库 |

> 一句话：**ipqa 不是 QA 内核的依赖，而是一次性 fork**。8 个真正重叠的文件里已有 5 个分叉（合计 310 行差异），且 QA 最近三个版本还在改其中三个（微信 OCR v2.23.127、OCR/识图 v2.23.128 的"识别结果窗选区直交横条"、v3.0.1 的密钥与 SHA256 相关链）。

### 4.2 功能级双份实现（同一功能，QA 在 JS/Rust 里一份，IP 在 WPF 里一份）

"QA 最近还在改吗"= 以 `CHANGELOG.md` 最近 12 个版本（v2.23.117 → v3.0.2）为窗口。

| # | 功能 | QA 侧文件 | IP 侧文件 | QA 最近是否还在改 | 双实现维护成本 |
|---|---|---|---|---|---|
| 1 | 横条外观/主题（底色、透明度、动画、阴影） | `ui/theme.css`、`ui/settings.js`、`ui/bar.css` | `Theme/*.xaml`、`Core/Bar/BarTokens.cs`、`SelectionBarWindow.xaml` | **是**（v3.0.0 整体摘掉玻璃/磨砂；v3.0.2 又把底色 alpha 改回 1） | **极高**：QA 三个版本连改两轮外观范式，IP 完全跟不上 |
| 2 | 横条长按拖拽重排 | `ui/bar.js:4626` 起（网格）、横条拖拽段 | `Core/Bar/BarDrag.cs` + `SelectionBarWindow.xaml.cs` | 是（v2.13.x 引入、后续修"浮起的不是长按那项"） | 高 |
| 3 | 分隔线（`\|`）语义与拖动 | `ui/bar.css:1036 .sep`、`bar.js` | `BarCatalog.cs:141`、`SelectionBarWindow.xaml.cs:798` | 偶尔 | 中 |
| 4 | Shift 多选并行 | `ui/bar.js:5553` | `Core/Bar/BarSelection.cs` | 偶尔 | 中（IP 多一条上限 8） |
| 5 | 悬停提示（160 ms 自绘） | `ui/bar.js` tooltip 段 | `SelectionBarWindow.xaml.cs:155` | 少 | 中 |
| 6 | 右键"最近用过" | `recent_engines`（`bar.js:1797/6074`） | `Core/Bar/BarRecent.cs` | 少（QA 上限是 5/10/15/20 四档，IP 是 1–20 连续） | 中：**默认值与档位语义不同**，同一用户两边看到条数不一样 |
| 7 | 双弹层 / 网格页 | `ui/bar.js` 网格段 + `gridpreview.html` | `BarGridWindow.Pages.cs` + `GridPagesWindow` + `Core/Bar/GridPage.cs` | **是**（v2.23.110 拆网格配置、v2.23.124 修"网格页点 OCR 没反应"） | **极高**：QA 正处在网格页高强度迭代期（一个月内两版动结构） |
| 8 | 引擎表 + 图标包 | `ui/data/engines.json` + `ui/data/icons`（399） | `Assets/bar-engines.json` + `qa-icons.zip`（脚本搬运） | 是（v2.23.122–128 新增"软件引擎/欧路词典"等条目类型） | 中（有机搬脚本，但新增的"软件引擎"概念 IP 没有 → 数据里 `kind` 会继续长出 IP 不认识的值） |
| 9 | 智能直达 | `clip_open.rs`、`config.rs:437` | `Core/Qbar/FavoriteCapture.cs`、`SmartTarget.cs` | **是**（v2.23.80 新增、v2.23.81 改名并接管网格页那一格） | 高（两套模型：`Shortcut` vs `QEntry`，字段与哨兵都不一样） |
| 10 | 收藏夹 | `fav_cmds.rs`、`favquick.rs` | `QbarOptions.Pinned` + `FavoriteUsage` | 是（v2.23.122 热路径去整份 Config 克隆，因收藏 dataURL 可达数 MB） | 高（QA 明说收藏内容可达数 MB → IP 的 settings.json 里塞不进同等体量） |
| 11 | OCR/翻译/识图 引擎表与执行 | `ocr_engines.rs`、`trans_engines.rs`、`imgsearch.rs` | `ipqa/src/*`（副本） | **是**（v3.0.1 改默认 OCR 为本地、v3.0.0 调整外部分组） | 极高（见 §4.1，已 310 行分叉） |
| 12 | 微信 OCR | `wechat_ocr.rs` | `ipqa/src/wechat_ocr.rs` | **是**（v2.23.127 兼容微信 4.1 `WeChatOcr.bin`） | 高（71 行已分叉） |
| 13 | 抠图 | `matting.rs` + `aimatte.rs` + `aimodels.rs` | `ipqa/src/matting.rs`（仅闭式）+ `IconEditorWindow.xaml.cs` | **是**（v3.0.1 把 onnxruntime 下载改成 SHA256 校验） | 高：QA 有 AI 那套、IP 没有；且 QA 正在改它的安全链 |
| 14 | 图标覆盖 / 自定义图标 | `icon_cmds.rs`、`iconedit.rs`、`ui/iconedit.html` | `BarSettings.IconOverrides` + `BarIcons.cs` + `IconEditorWindow` | 是（v2.23.128 "从程序取图标"、v2.23.122 图标键改成 `@app:<id>`） | 高：键的命名空间在 QA 侧正在变（`@app:` / `@go:`），IP 用的是**引擎显示名** |
| 15 | 备份加密 | `crypto.rs`（Argon2id 信封 v1 / DPAPI 信封 v2） | `CryptoBox.cs`（PBKDF2 信封） | 是（v2.23.117/121 备份轮转 10 份 + 完整度判定） | 极高：**格式不互通**，且 QA 的信封有两个版本号，IP 只能读它自己的 |
| 16 | WebDAV 同步 | `webdav.rs` | `SyncService.cs` + `WebDavClient.cs` | 是（v2.23.76 修"退出 watchdog 砍断 WebDAV 退出同步"、v2.23.117 提到同步触发轮转） | 中-高 |
| 17 | 自动更新 | `update.rs`（2 177 行）+ `update.html` | `UpdateService.cs` + `UpdatePromptWindow` | **是**（v3.0.1：无 SHA256 直接拒绝） | 中（各自更新源不同，功能重叠但互不影响） |
| 18 | 开机自启 | `autostart.rs`（898 行） | `StartupManager.cs` + `StartupTask.cs` | 是（v3.0.1 "恢复全部默认"时要关自启/提权） | 中 |
| 19 | 文本处理 / 包裹符号 | `text_ops.rs`（12 对 + 7 种操作） | `TextActions.cs` + `ActionCatalog.wrapSelection` | 是（v2.23.95 从 main 拆出） | 中 |
| 20 | 提示条（右下角"已使用"） | `ui/toast.html`、`notify_feature` | `FeatureNotifier.cs` + `ToastWindow` | 是（v2.6.7 引入、v2.6.8 收窄；v2.23.3 又加"万能框选"提示） | 中 |
| 21 | 二维码 | `ui/qr.html`、`qrgen.html`、`Core/Qa/QrCode.cs`↔`ipqa/src/qr.rs` | `QrWindow.xaml.cs` | 少 | 低-中 |
| 22 | 便携模式 | `config.rs:2965 PORTABLE_FLAG` | `AppPaths.cs`（`portable.txt`） | 是（v2.23.118 数据目录大迁移） | 中（文件名不同，语义相同） |

**漂移清单条数：22 条**（其中 §4.1 的 8 个 Rust 副本文件属于同一批功能的底层，已在 §4.2 第 11/12/13 行并入叙述；若按"文件级"计为 8 条、按"功能级"计为 22 条，两者不重叠）。

**要提请架构师判断的三条最贵双实现**（按"QA 还在高频改 × IP 已自成一套"排序）：
1. **网格页**（第 7 条）：QA 一个月内两版动结构（v2.23.110 / v2.23.124），IP 侧是一套完全不同的页签式面板。
2. **横条外观**（第 1 条）：QA 三个版本连改两轮（v3.0.0 删玻璃 → v3.0.2 回实色），IP 侧 9 个外观参数各自演算。
3. **OCR/翻译/识图内核副本**（第 11 条 + §4.1）：已 310 行分叉，且 QA 侧还在改安全与默认值。

---

## 5. 数据与配置兼容性

### 5.1 两边数据形态对照

| 项 | Quick Achieve | Input-Plus | 可否共存 / 冲突点 |
|---|---|---|---|
| 配置根 | `%APPDATA%\QuickAchieve\config.json`（便携时 `exe\Quick Achieve data\`） | `%APPDATA%\HoldDrag\settings.json`（`AppPaths.DataDir`，便携时 `exe\data\`） | **路径不冲突，可共存** |
| 配置加密 | 信封三态：明文 / `qsEnc:1`（Argon2id 密码信封）/ `qsEnc:2`（**DPAPI**，绑当前 Windows 用户）—— `crypto.rs:16-60` | `Core/Security/LocalCrypto.cs`（AES-256-GCM）+ `SettingsStore` JSON | 互不读取，不冲突 |
| 备份 | `<数据目录>\back\*.QuickAchieve`，AES-256-GCM + **Argon2id**，轮转保留 10 份 | `SyncService` 本地备份，AES-256-GCM + **PBKDF2** | **格式不互通**（F1）。同一台机器上两份备份并存但彼此打不开 |
| 云同步 | WebDAV（`webdav.rs`），配置整体上传 | WebDAV（`WebDavClient.cs`），`Overwrite`/`Merge` 两种恢复 | 同一 WebDAV 账号下**不能混放**（文件名/结构不同），否则互相看不见 |
| 图标目录 | `<数据目录>\icons\*.png|webp|svg`，覆盖键是 `overrides[引擎键]`（键含 `@app:<id>` / `@go:<id>` 哨兵） | `<数据目录>\qa\icons\*.png`，覆盖键是 `IconOverrides[引擎显示名]` | **键命名空间不同**：QA 用 id 哨兵、IP 用显示名 → 迁移只能按文件名对上，语义对不上（E6） |
| 抠图模型 | `exe\抠图模型\`（`onnxruntime.dll` + 模型，按需下载，v3.0.1 起 SHA256 校验） | **无此目录、无此链路** | IP 若将来接 AI 抠图，目录约定要重新定（E3） |
| 微信 OCR 组件 | 注册表/XPlugin 探测 + `<数据目录>\wechat-ocr\`（3.9 兼容引擎） | `<数据目录>\qa\wechat-ocr\`（`QaImport.WechatDir`）+ ipqa 同款探测 | **可共存**（IP 走自己的 `qa\` 子目录），不冲突 |
| 便携标记 | `portable.flag` | `portable.txt` | 语义相同、文件名不同（F9）→ 用户照 QA 习惯放 `portable.flag` **不生效** |

### 5.2 现有迁移通道（`QaImport`）覆盖到什么程度

实现链：`UI/Windows/QaImportWindow` → `Core/Qa/QaImport.cs`（预览 + 应用）→ `ipqa_qa_import`（Rust 解密 + 只读返回整份 config）→ `QaNative.cs:631`。

| 能搬的（已验证） | 证据 |
|---|---|
| 8 张凭据表：`ocr_keys` / `ocr_secrets` / `ocr_bases` / `ocr_models` / `trans_keys` / `trans_secrets` / `trans_bases` / `trans_models` | `QaImport.cs:276-283`、`:291-307` |
| 默认引擎与目标语言：`ocr_engine` / `trans_engine` / `trans_to`（且只在源端真填过凭据时才切，避免切到没 Key 的云端） | `QaImport.cs:312-321` |
| 用户自换图标（`*.png` 顶层，**不覆盖**本机同名） | `QaImport.cs:378-399`（目标 `<数据目录>\qa\icons`） |
| 微信 OCR 组件目录（递归、按大小判断覆盖） | `QaImport.cs:407-432`（目标 `<数据目录>\qa\wechat-ocr`） |
| 源端是否设过备份密码（**只报有/无，绝不搬密码**） | `QaImport.cs:44-47`、`:172` |
| 密码信封能不能解开 | `ipqa/src/lib.rs:404-418`（用源目录自带 `backup.key` 派生的口令去解，解不开就报人话错误） |

| 漏掉的（config.json 里其实**已经读到了**，只是没有消费者） | 影响 |
|---|---|
| 横条成员与顺序（`bar_list`，含 `\|` 分隔线与 `@go:`/`@app:` 哨兵） | 用户横条要从默认 10 个重新配（`BarCatalog.cs:135` 与 `GridPage.cs:10` 只在注释里提到这两个键，代码不读） |
| 网格页（`grid_pages` / 页名 / 默认页 / 按应用绑定） | 网格页布局全丢 |
| 收藏夹（`fav_items` 及两级 `children`、图片 dataURL、富文本 html） | 收藏夹全丢 |
| 智能直达（`Shortcut[]`：kind/target/name/note/icon） | 直达条目全丢 |
| 自定义引擎 / 外部软件（`custom_engines`、`ExternalApp[]`） | 自建引擎全丢 |
| 主题与外观（横条底色、不透明度、圆角等） | 外观回出厂 |
| 备份/WebDAV/启动密码/提权偏好 | 全部要在 IP 里重设（且密码类**有意不搬**，属于正确设计） |
| 图标覆盖的**键映射**（`@app:<id>` ↔ IP 的引擎显示名） | png 搬过来了，但没建立"哪个键用哪张图"的映射，可能一张都用不上（仅当文件名 = 引擎去后缀名时才命中，见 `BarCatalog.cs:38-60` 的解析顺序第 2 档） |
| 抠图模型目录 | 无对应落地目录（E3 未做） |

> 一句话结论：**`QaImport` 目前只覆盖"凭据 + 图标 + 微信 OCR"这三类"迁了就能用"的东西（约 5 类数据），
> 而"迁了要重新建模"的东西（横条/网格/收藏/直达/自定义引擎/外观）一律没碰——这正好是 P0-1 ~ P0-7 的同一批**。
> 换句话说，缺口的根因不在 UI 层，而在"IP 没有与 QA 对应的数据模型"。

---

## 6. 给架构师的量化输入（不含方案）

1. **缺口集中在"数据模型"而非"技术能力"**：15 条未实现里有 **11 条**（A8 A11 B2 B6 B7 C5 C6 C10 C11 C12 F17）卡在"IP 里没有对应的配置结构"，不是卡在"做不到"。
2. **"复用内核"这条路的边际收益已见底**：复用只覆盖 7 项（10.0%，另有 2 项以 WPF 为主但依赖内核），且重叠的 8 个 Rust 文件里已有 5 个分叉（合计 310 行差异）。再往下复用要面对 `config.rs`（9 100 行）/ `main.rs`（19 684 行）这种与 WebView2、wry、前端 IPC 强耦合的代码，与 WPF 宿主不兼容。
3. **每版税的主项在逻辑层，不在 UI 层**（架构师侧统计，本文未复核）：QA 最近 7 个版本里 4 个完全没碰 UI、7 个全都动了 Rust；IP 让横条对齐 QA 用了 v1.8.12→v1.8.16 四个版本（约 8 小时），这是漂移税的实测单价。
4. **双实现最贵的三处**：网格页、横条外观、OCR 内核副本——三者都处在 QA 的高频改动期（最近 12 个版本内各改 ≥2 次），继续双份维护的边际成本在上升。
5. **给用户的两句时间口径**（引自架构师方案 §0 / §11，本文不对工期负责）：**第 13–20 人日**（阶段 0 + 0.5）功能先齐；**第 55–83 人日**（五段全部）才只有一份实现。矩阵里的 ❌ 一律按「今天」记、不按计划记——阶段推进后由架构师文档的阶段-功能映射负责把 ❌ 变可用，**本文不改状态列**。

---

## 6.5 修订记录（复核后修正，避免下游误用旧值）

| 位置 | 原写法（错） | 改正（已核实） | 谁发现 |
|---|---|---|---|
| §0 技术栈 | Cargo.toml 内 wry 0.62 / tao 0.39，称 README 已不符 | **tao 0.37 / wry 0.57**（`Cargo.toml:35-36`；`Cargo.lock` = tao 0.37.2 / wry 0.57.1），README 正确；0.62 是 `windows` 绑定、0.39 是 `webview2-com` | 架构师。我原先把 `grep '^version'` 命中的依赖版本行错认成 wry/tao |
| §0 界面载体 | ui/*.html 38 200 行 | **JS/HTML 38 200 + CSS 7 681 = 45 881 行**；原值漏算 CSS，会让"用 XAML 重画"的成本低估约 17% | 架构师 |
| §0 界面载体 | UI/Views 24 个 / UI/Windows 约 60 个 | UI/Views **43 文件（17 xaml）** / UI/Windows **100 文件（42 xaml）** | 架构师 |
| §0 版本 | 只写「CHANGELOG 最新 v3.0.2」，未说差几版 | 补「**3.0.3–3.0.8 六个版本无记录**」，任何以 CHANGELOG 为窗口的改动量统计都会低估 | 架构师（我原先口头说五版，实为六版） |
| §1 C6 | 缺口写「用户自建引擎无处落地」，像缺 UI | 补根因：引擎表是编译期打进 exe 的**只读内嵌资源**（`BarCatalog.cs:47/824`、`InputPlus.csproj:120`），`BarSettings.cs:91 Items` 只存引擎**名**，IP 全库无可写的「引擎定义」集合 | 架构师（`custom_engines` 那项卡住的实质） |
| §6 标题 / 第 5 条 | 标题写「三个」但列了 4 条；无工期口径 | 标题改为「量化输入」；新增第 5 条引自架构师方案的两句时间口径（13–20 / 55–83 人日），并写明**本文状态列一律按「今天」记、不随阶段改** | 架构师（阶段 0.5 联动） |
| §2.4（新增） | （原无） | 新增机器可读覆盖矩阵块 `ID\|状态\|主方式\|名称` 70 行，供阶段 0 脚本直接消费 | 架构师（阶段 0 需求） |

> 教训：前三条都是我照任务书里的既有口径直接采信、没有自己 `grep`/`wc -l` 复核造成的（第四条是新增能力，不是纠错）。本文件其余数字均为本次实核（§2 的 70 项计数可由脚本从 §1 表反算）。

---

## 7. 未核实清单（明确不猜）

| 项 | 为什么没核 | 影响 |
|---|---|---|
| 自检总数（任务书写 4 429，`docs/design/2026-12-11-*.md` 写基线 9 375） | 本次未跑 `--selftest` | 不影响本矩阵任何结论 |
| QA「横条搜索框 / `#q` 关键词框」 | `ui/bar.js` 里 `grep '#q'` 只命中 `#qsGridEdit`，未找到该控件；上一轮设计文档提到过"不做 QA 的 #q 关键词框"，但源码未坐实 | 未计入缺口（若确有，属 P1） |
| QA「经典别名」在横条搜索里的排序加权细节 | 只核到数据字段与 IP 的匹配实现，未核 QA 的加权算法 | 不影响"C2 已实现"的判定 |
| QA 的 `localanswer` 是否在 UI 里有独立入口（横条一格？） | 只核到 `localanswer.rs` 能力表，未定位前端入口 | F15 按"能力对照"判 ◐ |
| IP 的 `--selftest` 是否覆盖横条/面板新行为 | 未跑自检，只读了 `SelfTest.Bar*.cs`/`SelfTest.Qa.cs` 存在 | 不影响矩阵 |
| QA `t.rs`（2 879 行 Tauri 兼容垫层）在 3.0.x 是否仍在用 | 未读该文件全文 | 若已成死代码，QA 的维护面比本文估计更小 |
