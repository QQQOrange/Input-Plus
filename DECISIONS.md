# DECISIONS

本文件记录两个功能的每一个技术选择与理由。格式：**决定 / 理由 / 备选与放弃原因**。
时间顺序追加，不回头改写已落地的决定（改主意就追加一条「推翻」）。

---

## 一、工程勘察结论（2026-11-21）

### 1. 技术栈
- **语言/框架**：C# / WPF（.NET），`src/InputPlus/InputPlus.csproj` 多目标 `net10.0-windows;net7.0-windows`，
  `UseWPF + UseWindowsForms`，`WinExe`，`PublishSingleFile`，RID `win-x64`。
- **依赖**：Interop.UIAutomationClient 10.16299.0（UIA 已有）、System.Management、TinyPinyin.Net、MoonSharp。
- **构建**：SDK 10.0.402；`dotnet build src/InputPlus/InputPlus.csproj -c Debug -f net10.0-windows` 基线 0 警告 0 错误。
- **DPI**：app.manifest 已声明 PerMonitorV2，新增窗口不需要再动清单。

### 2. qbar 窗口怎么创建
- `UI/Windows/QbarWindow.xaml(.cs)`（约 3400 行），`WindowStyle=None`、`AllowsTransparency=True`、
  `ShowInTaskbar=False`、`Topmost=True`、`SizeToContent=Height`；根 `Grid Margin=18`，
  内部 `Border x:Name="Panel" CornerRadius=18`，画刷走 `Brush.OverlayCard/OverlayBorder/OverlayText`，
  字体 `StaticResource Font.Ui`。
- 入口：`Open(string?)` / `OpenFileSearch` / `OpenDictionary` / `HideQbar` / `ResetPosition` / `InvalidateStyle`。
- 服务层 `Core/Qbar/QbarService.cs:87 QbarService`，由 `UI/AppHost.cs:116` 装配：
  `Qbar = new QbarService(() => Settings, () => Clipboard.History, () => Actions.Items)`；
  `ShowQbar` 在 `UI/AppHost.Windows.cs:114`，`EnsureQbar` 在 `:196`。

### 3. 现有文件搜索入口
- 内核：`Core/Qbar/Search/QbarSearchEngine.cs`。
  `FromSettings(AppSettings)`（:206）建 `QbarQueryContext`，`Run(context, input, limit)`（:219）返回
  `QbarSearchOutcome { Hits, Translation, RawCount, HiddenIgnored, ... }`，`QbarSearchHit(Path, IsDir, Score, Tier, SizeBytes, Day)`。
- 选项 `QbarSearchOptions`（`Core/Qbar/Search/QbarSearchModels.cs:90`）：
  `MaxCandidates=2000`、`PreferEverything`、`PinyinEnabled`、`DebounceMs=45`、`QueryTimeoutMs=1200` 等。
- 空态入口唯一：`QbarService.cs:708 DefaultResults(AppSettings)` —— 只有一个地方要接「建议」。
- Everything：已有封装（`--everything-status` 可自检），搜索内核内部按 `PreferEverything` 走，**不新起进程、不建第二份索引**。

### 4. 全局热键与窗口监听
- 热键：`UI/GestureService.cs:956` 一带 `RegisterHotKey(_hotkeySource.Handle, id, mods, vk)` + `HwndSource.Hook`。
- 窗口监听：`Core/Windows/ForegroundWatcher.cs:23` 已有 `SetWinEventHook(EVENT_SYSTEM_FOREGROUND, OUTOFCONTEXT|SKIPOWNPROCESS)`，
  可直接照抄其「委托保活 + 钩子卸载」写法；`ProcessNameOf` / `TitleOf` 已封装跨进程读取。
- 输入合成：`Core/Input/InputSender.cs`（Tap/Chord/Ctrl/Text）、`Core/Text/ThreadKeyboardSender.cs`（AttachThreadInput + 键盘状态）。
- 剪贴板：`Core/Text/ClipboardBackup.cs`（Capture/Restore，带文本守卫与序号校验）。

### 5. 风险点（决定实现取舍）
| 风险 | 结论 |
| --- | --- |
| 跨进程 `WM_SETTEXT` 写控件文本 | 不可靠（Vista 对话框是 DirectUI 自绘，老式的会校验内部状态）→ 只走 UIA ValuePattern 或键盘+剪贴板 |
| 抢前台被系统拒绝 | 前台锁 `SetForegroundWindow` 会失败 → 必须做 5 级降级阶梯，失败只记日志 |
| 常驻键盘钩子 | 会拖慢整机输入、易被杀软标记 → 只在第 4 级临时装、立刻卸 |
| 目标提权（UIPI） | 未提权进程拿不到 UIA/按键通道 → 判定不可用并记日志，不做任何绕过 |
| 目录枚举阻塞 UI | 建议来源必须在专用后台线程，首屏先出缓存 |
| 老配置缺字段 | 新选项默认值同时写在属性初始值上，反序列化缺字段即取默认 |
| 单元测试依赖真实桌面 | 判型/策略/合并/排序全部做成纯函数，真实窗口只做少量烟雾测试 |

---

## 二、Task 1：文件对话框搜索栏

### D1-01 五层拆分，每层只暴露一个窄接口
- **决定**：`FileDialogWatcher`（发现）→ `DialogClassifier`（判型，纯函数）→ `FileDialogBarWindow`（浮层）
  → `DialogBackfill`（回填）→ `DialogRecorder`（记录），由 `FileDialogBarService` 编排。
- **理由**：判型和策略是纯函数，能穷举自检；Win32 细节只在 Watcher/Backfill；Bar 不认识 Win32 句柄操作，
  回填不认识 UI。三层互相替换不影响其他层（例如 Bar 换成 WinUI 也不用碰回填）。
- **放弃**：一个 `FileDialogBarManager` 包干 —— 判型、定位、注入、剪贴板全糊在一起，没法单测。

### D1-02 判型按「类名 + 子控件组合」，绝不为 exe 写分支
- **决定**：`DialogClassifier.Classify(className, children)` 按 a→e 顺序命中即停。
- **理由**：同一程序会用不同家族的对话框（微信 4.x 用 Vista 对话框，老下载工具用 comdlg32），
  而同一家族被成百上千程序共用；按 exe 写分支等于每支持一个程序发一次版。
- **实测佐证**：WinForms `SaveFileDialog` 的窗口是 `#32770`，含 `DirectUIHWND` + `SHELLDLL_DefView`，
  文件名框是 `Edit id=0x03E9`（=1001，与 UIA AutomationId 一致），同时**还藏着**一个不可见的
  `ComboBoxEx32/ComboBox/Edit id=0xA205`（地址栏）。所以规则顺序必须是 a 先于 b，否则会把 Vista 对话框误判成老式。

### D1-03 Watcher 只用 OUTOFCONTEXT 钩子，不注入
- **决定**：`SetWinEventHook(EVENT_OBJECT_CREATE..LOCATIONCHANGE, WINEVENT_OUTOFCONTEXT|WINEVENT_SKIPOWNPROCESS)`，
  只处理 `idObject=0 && idChild=0`。
- **理由**：OUTOFCONTEXT 的回调由系统投递到安装线程的消息循环，目标进程完全不被碰；SKIPOWNPROCESS 保证
  不会把自己的 WPF 对话框当成候选（否则自己套自己）。
- **放弃**：`SetWindowsHookEx(WH_CBT)` 全局钩子 —— 要注入所有进程，崩溃风险与红线冲突。

### D1-04 去抖 500ms + 销毁清理，兜底用 300ms 顶层枚举
- **决定**：同 HWND 500ms 内只处理一次；`Forget` 从跟踪表移除；`PollOnce()` 只枚举**顶层** `#32770`。
- **理由**：CREATE 与 SHOW 前后脚到达，不去抖会建两次浮层并互相覆盖状态；SHOW 事件在远程桌面/跨会话会丢，
  低频枚举是唯一不依赖注入的补偿手段。轮询里递归子窗口会卡 UI，明确禁止。

### D1-05 判型阶段短路开关，不先建窗口再隐藏
- **决定**：`DialogPolicy.ShouldAttach(info, classification, masterEnabled, typeEnabled, disabledProcesses, out reason)`
  在判定阶段返回 false，并在日志里写清理由（总开关/类型开关/进程禁用/Unknown）。
- **理由**：先建后隐会留下 WPF 窗口与句柄，验收用例 18/19 要求「禁用后不再出现」且「无后台轮询残留」。

### D1-06 新增 `--dialogprobe` 诊断入口
- **决定**：`InputPlus.exe --dialogprobe` 打印所有顶层 `#32770` 的子控件清单与判型结论，写 `logs\dialog-probe.txt`，
  **不弹窗**。
- **理由**：M1 的验收就是「对任意对话框正确打印类型与子控件」；探针必须能在真实第三方对话框上跑，
  且红线禁止用模态框打断用户。实测已跑通（见 ACCEPTANCE.md M1）。

---

### D1-07 浮层只有一套，owner 指向对话框，NOACTIVATE 起步
- **决定**：`FileDialogBarWindow` 一套 XAML；`ShowFor` 里用 `SetWindowLongPtr(GWLP_HWNDPARENT, dialog)` 认 owner，
  加 `WS_EX_TOOLWINDOW | WS_EX_NOACTIVATE`，`Topmost=False`。
- **理由**：owner 关系让浮层永远压在对话框之上、跟着对话框最小化，且不进 Alt+Tab；
  不用 Topmost 是因为红线明确禁止"覆盖所有窗口"的 always-on-top。
  先 NOACTIVATE 保证不抢对话框的输入，只有走到焦点阶梯才尝试取键盘。
  （这一句在 1.7.107 被反转，见 D1-20。）

### D1-08 取键盘做五级阶梯，最后一级才临时装钩子
- **决定**：`DialogFocusLadder.TryTakeKeyboard`：SetForegroundWindow → AttachThreadInput 重试 →
  模拟 Alt 解锁 → 返回 `NeedsKeyboardHook`（由 Bar 装 `WH_KEYBOARD_LL` 把字符重定向进输入框，
  状态栏显示"输入中"，15 秒无输入或失焦即卸）。
- **理由**：Windows 的前台锁不是"能不能抢"的二元问题，逐级降级能把绝大多数场景留在前三级（无钩子）；
  钩子只在第 4 级、且用完立即卸载，满足红线"不常驻全局键盘钩子"。

### D1-20 浮层出现即接管键盘（推翻 D1-07 的"NOACTIVATE 起步"）
- **决定**：新增 `FileDialogBar.TakeKeyboardOnShow`（默认 true）。自动显示（`AttachAndShow`）、
  补显示重试、前台回归重显示三条路径都按它传 `takeKeyboard`；`ShowFor` 抢不到键盘时
  **不再 HideBar**，退回"只显示"并在脚注行写「没抢到键盘：点一下搜索栏就能打字」。
- **理由**：D1-07 当时担心"抢焦点打断用户在对话框里的输入"，但真实使用顺序相反 ——
  对话框刚弹出时用户还没开始打字，浮层先出现；于是"浮层在眼前、字却进了下面的「文件名」框"
  成了常态，用户必须回头点一下鼠标才能开始搜索（2026-12-08 报的正是这个）。
- **代价与出口**：极少数场景（想在对话框里直接改名字、或用键盘操作对话框本身）会被接管打断，
  所以留了开关；关掉即回到 D1-07 的行为。
- **红线不变**：抢的是**前台 + 焦点**（焦点阶梯），不是全局键盘钩子；钩子仍只在第 4 级临时装、15 秒自动卸。
  （1.7.108 补：只看前台远远不够，见 D1-21。）
- **放弃**：一上来就装钩子 —— 会拖慢整机输入，且被杀软重点关照。

### D1-21 抢键盘的判据是「前台队列是我们」+「队列焦点是浮层」，两个都要
- **决定**：`DialogFocusLadder` 每一级都要 `SetForegroundWindow` + `SetActiveWindow` + `SetFocus`
  三件套，并用两条判据复核：① `GetForegroundWindow()` 的线程是本线程；②
  `GetGUIThreadInfo(本线程).hwndFocus` 是浮层（或其子窗口的根）。缺一条这一级不算成功，继续降级。
  抢到之后再加一层焦点看守（120ms × 8 拍）：被顶回就重抢一次，还被顶就转键盘直通。
- **理由**：D1-20 上线后用户实测仍"字进文件名框"，而现场日志三次全是
  `浮层已显示：SetForegroundWindow（…）` —— **判据错了**。浮层是对话框的 owned window，
  `GetForegroundWindow()` 返回浮层，键盘焦点却还留在对话框线程的输入队列里，于是"前台是我、
  键盘不是我"。三件事是分开的：全局前台窗口 / 线程激活窗口 / 输入队列焦点窗口。
- **补第二刀（1.7.109）**：反过来也有一半 —— `SetForegroundWindow` 被前台锁挡住时
  `SetFocus` 照样会成功（窗口是我们自己线程建的），于是 `hwndFocus` 显示"是我们"、
  输入队列却不在前台，键盘仍然送进对话框。所以必须同时校验"队列在前台"和"队列焦点在我们"。
- **代价**：每次显示多两次 `GetForegroundWindow`/`GetGUIThreadInfo`（微秒级）与最长 80ms 的轮询；
  看守期间会重抢一次，极少数情况下用户能感到 ~100ms 的焦点抖动。
- **出口**：三级全败就装临时钩子（原按键被吞、由程序送进搜索框），用户至少不再"打了字进对话框"；
  钩子装不上才退回只显示，并在状态栏明说「没抢到键盘」。
- **放弃**：用 `GetForegroundWindow() == 浮层` 当成功标志（1.7.107），或只看 `hwndFocus`（1.7.108）——
  两者各自漏一半，都已证伪。
- **红线不变**：焦点看守只在抢到键盘后的 1 秒内、且用户还没开始打字时工作；不动系统设置。

### D1-22 回填成功不收起浮层：收起来之后就再没有谁能把它拉回来
- **决定**：`AfterSubmit` 的成功分支只在**对话框已经关闭**时 `HideBar`；对话框还活着就留着，
  状态行写「已写入：文件名」（4 秒后自动清），并把键盘（前台 + 焦点 + 临时直通钩子）
  还给对话框（新增 `FileDialogBarWindow.GiveKeyboardBack()`）。判定抽成
  `KeepBarAfterSubmit(dialogAlive)` 一行，好让自检盯住语义。
- **理由**：现场（用户 2026-12-08）——「浮条使用一次之后它要消失了，除非我把文件名的这个
  编辑框点击一下，它才会再次弹出来」。原来的成功分支是写死的 `HideBar("回填成功")`，
  而回填恰好发生在"对话框就是前台"的时刻：收起之后既不会有新的 `EVENT_SYSTEM_FOREGROUND`，
  `ShowBar` 的另外两条路（`ScheduleAppearRetry` / `StartReShowTimer`）也都只在前台事件里被排上，
  于是浮层再也不会自己回来；用户点一下对话框里的编辑框，恰好凑出一个前台事件，它才跟着弹回来。
- **对齐**：`AfterNavigate` 一直是「只有对话框没了才收」，提交这条是唯一的例外，现在拉平。
- **为什么不改成"收起之后延迟重显示"**：那等于"收了又自己弹出来"，跟用户按 Esc 的意图冲突，
  而且每次写入都会闪一下。要留就一开始别收。
- **键盘必须换手**：浮层留着却还吃着键盘的话，用户下一步在对话框里点「打开」、按方向键，
  键全落进浮层输入框 —— 是同一个坑的另一个方向。`GiveKeyboardBack()` 撤直通钩子、
  停焦点看守、退回 `WS_EX_NOACTIVATE`、`SetForegroundWindow(对话框)`；唯独不隐藏窗口、
  不清输入框、不解绑 owner，所以点一下浮层还能接着搜。
- **代价**：写入后浮层仍在，会多占一块屏幕；靠"对话框关掉 / 用户 Esc"退出，不再自动消失。
- **自检**：`TestDialogBarSubmitKeepsBar` 钉住四件事 —— 语义函数只看对话框是否存活、
  交还键盘后 `IsOpen` 仍为真、`KeyboardTaken` 与 `UsingKeyboardHook` 都归零、关键词没被清掉。

### D1-09 回填三条路线，全部收在 DialogBackfill 里
- **决定**：Vista 家族先 UIA `ValuePattern.SetValue`；失败退"聚焦 + Ctrl+A + 剪贴板粘贴 + 提交"；
  老式家族从"编辑器/键盘"起步；文件目标回车提交，文件夹目标回车进目录后点/Invoke「选择文件夹」。
- **理由**：UIA 最稳（不动剪贴板、不受输入法影响），但不是每个对话框都给 ValuePattern；
  键盘路线是通用兜底。文件夹目标的回车语义是"导航"而非"确认"，必须再按确认按钮。
- **放弃**：跨进程 `WM_SETTEXT` —— DirectUI 自绘控件不认，老式对话框还会校验内部状态。

### D1-10 成功判据看"对话框的反应"，不看"框里的字"
- **决定**：`Verify` 在 2 秒内接受三种证据之一：对话框已销毁 / 对话框上弹出了确认框 /
  文件夹框内容已被清空（说明已进入该目录）。否则失败。
- **理由**：写完 ValuePattern 再读回来等于同义反复 —— 值本来就是自己写进去的。
  用户视角的"被接受"只有对话框真的响应。实测中这条判据把"写完没提交"和"真的成功"分开了。

### D1-11 剪贴板备份/还原直接复用 ClipboardPaster
- **决定**：不另写剪贴板逻辑，`DialogBackfill` 调 `ClipboardPaster.TryPaste`（内部 Capture → SetText →
  Ctrl+V → Restore，带文本守卫与序号校验）。
- **理由**：这套逻辑已在 qbar 的粘贴路径上跑了很久，重复实现只会多一份 bug；
  红线要求"剪贴板必须备份恢复"，集中在一处才能保证每条路线都遵守。

### D1-12 记录用 JSONL，只记路径与来源
- **决定**：`DialogRecorder` 追加 `DataDir\dialog-history.jsonl`，一行一条
  `{ts, surface:"file_dialog:<exe>", path, kind, route}`，内存保留最近 200 条。
- **理由**：追加写不会因为半行损坏整个文件；排查"某程序为什么失败"时 surface 直接指向进程。
  只记路径/类型/路线，不碰文件内容，符合红线。

### D1-13 文件夹选择框靠 UIA 文案识别，而不是只靠判型
- **决定**：`DialogUia.IsFolderPicker` 检查是否存在 Name 含"文件夹/Folder"的 Edit；
  `DialogBackfill` 把"选中的是文件夹 + 该窗口是文件夹选择框"也当作 folderTarget。
- **理由**：Win11 的 `FolderBrowserDialog` 实际是 Vista 家族（DirectUIHWND + SHELLDLL_DefView），
  五条判型规则只会判成 FileDialog；两者提交动作不同（回车 vs 选择文件夹），只靠判型会点错。
  实测：识别后 e2e 的文件夹用例从 FAIL 变 PASS（返回 `...\ip-filedialog-e2e`）。

### D1-14 用 `--filedialog-e2e` 跑真对话框矩阵
- **决定**：命令行入口起 5 个真对话框（Vista 保存 ×2、老式、文件夹选择、超长路径），
  每个用例以"对话框自己返回的路径"为判据，报告写 `logs\filedialog-e2e.txt`。
- **理由**：回填是唯一真的操作别人窗口的一段，单测只能覆盖路径推算；
  矩阵跑在 STA 线程里、不装浮层、不进托盘，可随时回归。
- **踩坑**：用例之间必须等对话框真的消失（`CloseAndWait`），否则下一个用例会抓到上一个残留窗口；
  超长路径用例还会先弹系统确认框，一条 WM_CLOSE 只关确认框。

---

## 三、Task 2：搜索前建议（Suggestions）

### D2-01 六层单向依赖：Sources → Item → Merger → Rules → Blacklist → Presenter
- **决定**：`IRecommendationSource` 只产出 `RecItem`；`RecMerger` 只做去重/排序；
  `RecRules` 只做过滤；黑名单在 Service 层落盘后重放；Presenter 就是 `QbarService.DefaultResults`。
- **理由**：每层都能单独喂数据自检（77 条断言里大部分是纯函数），加来源不用碰排序，改规则不用碰 UI。
- **放弃**：一个 `SuggestionManager` 全包 —— 目录枚举和 WPF 列表混在一起，没法在无 UI 的进程里测。

### D2-02 路径规范化 + 权重胜者去重，徽标合并
- **决定**：`RecItem.NormalizeKey`：Trim、`/`→`\`、去掉尾部 `\`（盘根保留）、`ToLowerInvariant`；
  同 key 保留 `SourceWeight` 最高者，其余来源并入 `MergedSources`，`Badges` 去重合并。
- **理由**：同一文件常同时出现在"下载"和"Windows 最近"，不去重会出现两行；
  只保留权重高的那条，徽标显示"下载·最近"，用户仍知道它是多条来源命中的。

### D2-03 八个来源、固定权重，不做"猜你喜欢"
- **决定**：downloads 70 / desktop 65 / wechat 80 / wecom 75 / feishu 75 / windows-recent 90 /
  dialog-history 100 / app-history 110；排序主键 `Modified` 倒序，次键权重。
- **理由**：用户能理解"最近改过的排前面"；权重只用于同一时间戳的次序与去重取舍。
  引入模型会让排序不可解释，也违背参考实现"不引入猜你喜欢"。

### D2-04 探测只查目录是否存在，枚举在后台线程懒加载
- **决定**：`Probe` 只做 `Directory.Exists`（毫秒级）；`Collect` 在专用 STA 后台线程，
  `SuggestionBudget` 限制条目数与耗时，`DirectoryScan.Newest` 逐层枚举、边枚举边看预算。
- **理由**：启动器唤出路径上不能有磁盘 IO；某来源目录不存在时直接计 0，不报错。
  线程 `Priority=BelowNormal`，不影响前台输入。

### D2-05 采集线程设 STA
- **决定**：`SuggestionsService` 的采集线程 `SetApartmentState(ApartmentState.STA)`。
- **理由**：`IShellLink`/`IPersistFile` 是 apartment-threaded COM，MTA 线程上 `Load` 行为不稳定；
  STA 是解析 .lnk 的最低成本正确做法。

### D2-06 ShellLinkReader 用 StringBuilder 而不是 char[]
- **决定**：`IShellLinkW.GetPath` 等接口的缓冲区参数统一用 `StringBuilder`（1024），`SLGP_RAWPATH`。
- **理由**：实测 `[Out, MarshalAs(UnmanagedType.LPWStr)] char[]` 在 .NET 10 上封送不回收，
  228 个 .lnk 全部解析成 null；换 StringBuilder 后 windows-recent 从 0 条变 77 条。
  新增 `TryTargetOf(..., out error)` 让失败原因可见，而不是静默 0。

### D2-07 合并排序：Modified 倒序 → 权重 → 名称长度
- **决定**：`OrderByDescending(Modified).ThenByDescending(SourceWeight).ThenBy(DisplayName.Length).ThenBy(DisplayName)`；
  候选硬上限 2000，展示 20。
- **理由**：名称长度作为最后的稳定键，让短名（更像用户想找的）在同刻同权重时靠前；
  2000 上限防止大目录把采集线程拖死（验收 17）。

### D2-08 规则顺序：空路径 → 黑名单 → 系统目录 → 扩展名 → 白名单
- **决定**：`RecRules.IsExcluded` 按上述顺序返回第一个命中理由；系统目录用**目录边界**比较。
- **理由**：黑名单优先于系统目录，用户手动隐藏的项永远不出现；
  边界比较避免 `C:\WindowsApps` 被 `C:\Windows` 误伤（自检有专门用例）。

### D2-09 配置用 delta 增量落盘，默认值写在代码里
- **决定**：`suggestions.delta.json` 存 `{version, ops:[{op,key,value,ts}]}`，
  超过 200 条时按 key 压缩成最后一条；启动时 `Replay` 到 `SuggestionsOptions` 上。
- **理由**：设置项会越来越多，整份快照写盘容易把旧版本字段覆盖掉；delta 只表达"用户改了什么"。
  默认值硬编码在属性初始值，旧配置缺字段即取默认，红线 8（无配置时行为不变）自然成立。

### D2-10 来源开关的持久化语义是"禁用列表"
- **决定**：`SuggestionsOptions.DisabledSources`；`Sources` 保留为兼容字段，空 = 全开。
  设置页勾选状态 = 全部来源 − DisabledSources。
- **理由**：一开始把"勾了哪些"写进 `Sources`，结果关掉一个来源重启后失效（空列表被当成全开）。
  改成禁用列表后，新增第 9 个来源在旧配置里默认启用 —— 这是"来源集合会增长"的正确默认。

### D2-11 首屏先缓存后采集，缓存连来源计数一起存
- **决定**：`suggestions-cache.json` 存最多 40 条 + `CollectMs` + `SourceCounts` + `Failures`；
  `Start()` 先 `LoadCache` 再 `Rebuild`，后台线程采集完再 `Changed`。
- **理由**：红线要求唤出到建议可见 ≤80ms。实测缓存命中时 `FirstScreen` 0.3ms、20 条；
  冷启动 `Start()` 51ms、首屏 0 条、297ms 后台补上。计数一起缓存让设置页统计行在温启动时也有内容。

### D2-12 建议与搜索结果共用同一个 ListBox，靠分组标题切换
- **决定**：不新增第二个列表；`QbarService.EmptyStateGroup` 只在"本次空态真的带建议"时非空，
  QbarWindow 用它显示"最近文件"标题；`QueryInternal` 入口无条件清空它。
- **理由**：红线 6 要求两套列表互斥 —— 同一个 ListBox 从结构上就不可能同时出现。
  踩过的坑：只在空态路径重置标题，导致先空态再输入时标题粘在搜索结果上，已修。

### D2-13 建议行徽标用来源徽标，不用 KindLabel
- **决定**：`QbarRow` 构造时，若 `result.Suggestion` 非空且 `Badge` 非空，徽标用 `result.Badge`
  （下载 / 桌面 / 下载·最近）。
- **理由**：否则所有建议行都显示"文件"，用户看不出"这是最近用过的"。

### D2-14 已知文件夹（下载）读注册表而不是拼路径
- **决定**：`KnownFolders.Downloads()` 读
  `HKCU\Software\Microsoft\Windows\CurrentVersion\Explorer\User Shell Folders` 的
  `{374DE290-123F-4565-9164-39C4925E467B}`，展开环境变量，失败退回 `%UserProfile%\Downloads`。
- **理由**：本机 Downloads 被重定向到 `D:\Downloads`，硬拼 `%UserProfile%\Downloads` 恒为 0 条。
  只读注册表，不写任何系统配置。

### D2-15 自检 + 探针两条腿
- **决定**：`SelfTest.Suggestions.cs` 覆盖纯函数与降级（77 条）；
  `--suggestions-probe` 打真实首屏/采集耗时与各来源条数，报告写 `logs\suggestions-probe.txt`。
- **理由**：纯函数自检能穷举边界，但"这台机器上到底有几个来源有数据"只能实测；
  探针不弹窗、不启动 UI，退出码 0/2/3 可脚本化。


### D1-15 1.3.5：浮层默认显示与位置（用户反馈修正）
- **决定**：`ShowOnAppear` 默认改为 true，老配置用 `DefaultsVersion` 迁移一次；位置改为钉在对话框下沿**外侧**，列表向下展开并按物理工作区封顶；自动显示带 `WS_EX_NOACTIVATE`，鼠标按下时才去掉并聚焦输入框；Alt+Enter 在资源管理器定位，回填失败也自动定位。
- **理由**：1.3.4 默认 false 让用户打开「另存为」看不到任何东西；"放不下就翻到上方"在列表展开时会把浮层顶到屏幕顶部；NOACTIVATE 窗口点上去不激活，不显式聚焦就永远打不了字。
- **备选**：贴在对话框内部底边 —— 会盖住「保存 / 取消」和文件名框，放弃。

### D2-16 1.3.5：建议设置放进「文件搜索」页
- **决定**：新增页内目录「搜索前建议」，卡里放来源表（启用 + 权重 + 上次采集状态）、空态条数、候选上限、采集预算、白名单/排除扩展名、隐藏热键、已隐藏列表、立即重采。
- **理由**：用户原话"应该在文件搜索下面的子目录里面得到体现"；它和过滤器/优先级同属"搜什么、怎么排"，右栏放不下且信息架构不对。


### D1-16 1.3.6：浮层宽度取对话框 1/3、左下对齐
- **决定**：`widthPx = dialogW / 3`，`x = dialog.Left`（减阴影边距让面板左缘贴住），`y = dialog.Bottom` 下方展开；列表向下，空间不够向上。
- **理由**：用户明确要"左下角下面的一条"，铺满整宽会挡住对话框底部的文件名/按钮，也不像 qbar。

### D2-17 1.3.6：来源顺序
- **决定**：`Suggestions.SourceOrder` 保存 id 顺序；Merge 在顺序非空时先按来源 rank 分组、组内 modified 倒序；空顺序保持全局 modified 倒序。
- **理由**：用户要求"设置里排好，Qbar 就按这个顺序展示"；保留空顺序的旧行为，避免升级后排序突变。UI 用独立"来源顺序"列表 + 上移/下移/恢复默认，不动态重排来源表。


### D1-17 1.3.7：浮层居中 + 真实 shell 图标
- **决定**：宽度仍 1/3，`x = dialog.Left + (dialogW - widthPx) / 2` 水平居中；结果行用 `IconCache.FromFileAsync`（底层 SHGetFileInfo/系统图像列表）取 18px 图标，只给前 60 行排队。
- **理由**：用户要求回到中间；图标必须和资源管理器一致，不能再用通用字形。前 60 行限制避免一次 200 条结果把 shell 图标线程打满。

### D2-18 1.3.7：拖拽排序取代独立排序区
- **决定**：来源表改成 `ItemsControl` + `ObservableCollection<SuggestionSourceRow>`；行本身是拖拽手柄（复选框以外区域），拖完 `Move` 集合并写入 `SourceOrder`。删除「来源顺序」列表、上移/下移/恢复默认按钮。
- **理由**：用户明确"直接在来源这里面拖，不要又搞一个排序窗口/按钮/特殊标志"；集合顺序即 UI 顺序，单一数据源，避免两套顺序不同步。


### D1-18 1.3.9：QuickSwitch 布局与导航
- **决定**：宽度 3/5、水平居中，始终贴对话框下端；下方空间 <120px 时收进内侧底部（输入在下、列表向上），绝不翻到上方。接触边 0 透明缝、直角。导航优先 SetFolder（需 IFileDialog 指针），无注入时用 UIA 写文件名框 + Enter，老式键盘+剪贴板，导航后不关对话框。
- **理由**：用户两次强调"紧贴最下端、不要最上端"；不注入进程就拿不到 COM 指针，回退路径是唯一不越红线的方式。

### D2-19 1.3.9：QuickSwitch 数据与隐藏
- **决定**：收藏放 FileDialogBar.Favorites；历史只读 RecentTargets 聚合成本地缓存，清空不删源；菜单隐藏分仅本次（HWND）/按进程/全局开关三种，全部即时持久化。
- **理由**：不新造第二套历史；清空必须可恢复原始数据；隐藏语义要和用户预期一致。

### D1-19 1.3.13：浮层为什么还是分层窗口 / 跟随为什么改成事件驱动
- **决定**：保留 `AllowsTransparency`（分层窗口）；拖动中只 `SetWindowPos(SWP_NOSIZE | SWP_NOZORDER)`，几何（宽度/列表高/翻转/圆角）只在对话框尺寸变化、内容变化、停手 200ms、DPI 变化或设置变化时重算。
- **理由**：① 去掉分层窗口就拿不到窗口外那圈柔和阴影和 12px 圆角（Win10 没有 DWMWCP_ROUND；Win11 的系统圆角也只对带边框的窗口生效），浮层会变成一块硬边白条，视觉上直接退化；② 实测旧路径每个 16ms tick 的重排成本 4.4ms，而拖动掉帧的主因是"每帧改尺寸 → 整窗重合成"，不是"移动"本身。尺寸恒定后一次移动只要 0.35ms（60 次连挪 p99 1.01ms），没必要为了省这点开销牺牲外观。
- **代价**：拖动过程中窗口仍是分层表面，DWM 每次移动要重定位一次图层（实测无掉帧、无拖影）；列表不再随可用空间"平滑长大"，改为停手 200ms 后一次到位。
- **回退**：若以后必须去掉分层窗口，把 `AllowsTransparency` 关掉、阴影改成外侧九宫格窗口即可 —— 跟随路径已经和窗口形态解耦（`ApplyPosition` 只认几何 + 矩形）。

---

## 十一、Task 3：中键在空白处弹菜单（v1.3.16，2026-11-22）

### D3-01 复用 `GestureMenuWindow`，不新建菜单窗口
- **决定**：中键菜单就是用 `new GestureMenuWindow(def, ActionCatalog.TitleOf)` 弹出来的；条目仍然是一个普通的「动作 id + 参数」，选中后走 `AppHost.InvokeAction`，和绑键、手势菜单完全同一条执行路径。
- **理由**：那个窗口已经解决了一串不好重写的问题 —— Topmost + `AllowsTransparency` 自绘卡片、光标处定位 + 贴边翻转 + 多屏 DPI 物理像素换算（`PlaceAtCursor`）、1..9 快选、↑↓ 绕回、Enter / Esc、`Deactivated` 自动收起、`ShowActivated` 拿键盘焦点、列表项 `PreviewMouseLeftButtonUp` 才执行。复制一份 Window 等于把这七件事重做一遍，还多一份要跟着主题 / DPI 改的 XAML。
- **备选与放弃**：① 复制一份 `MiddleMenuWindow` —— 只多一个入口，却要长期维护两套弹窗；② 用 WPF `ContextMenu` —— 做不了 1..9 快选，也没有自己的激活状态（点别处收起得靠全局钩子）；③ 把 `GestureMenuDef` 改成可变对象再往运行时塞条目 —— 会污染存盘结构，造一个临时实例（`Id = "middle.runtime"`，不落盘）就够了。

### D3-02 非模态 `Show()`，不用 `Pick()` 的模态 `ShowDialog()`
- **决定**：`GestureService.MiddleMenuOpen` 自己 `new` + `Show()`，`Closed` 里读 `Selected` 再执行动作；`GestureMenuWindow.Pick` 保持原样（手势菜单那条路径还在用）。
- **理由**：模态会开一个嵌套消息循环 —— 菜单开着时再按中键会**重入**，弹出第二个菜单；而"再按中键关掉"正是这个功能明确要的行为。非模态下 `Accept()` 里 `DialogResult = true` 会抛 `InvalidOperationException`，那里本来就有 `catch → Close()`，一行键盘交互都不用改。
- **备选与放弃**：给窗口加一个 `bool modal` 开关 —— 那就动了现有类，而现有类跑得好好的。

### D3-03 命中判定放在**按下**，抬起零等待
- **决定**：`MiddleMenuArm` 在按下时算一次命中并记进 `_middleTap`；抬起（路径 A）或 `Finish()` 的「没成笔」分支（路径 B）只读结论，不再做任何跨进程查询。
- **理由**：抬起路径一旦要等 UIA，菜单就会晚几十毫秒才出现，而且那是在钩子回调里等 —— 低级钩子超时（`LowLevelHooksTimeout`，默认 300ms）被摘掉的风险跟着来。按下时用户还按着，几十毫秒完全无感。两条路径共用同一次判定，以**按下点**为准。
- **代价**：路径 B（用户配了中键手势）每次按下多花一次判定（桌面 <1ms，资源管理器 5~30ms）。首帧菜单仍是 WPF 首次建窗成本，但那部分和手势菜单完全一样，不是这次新增的。

### D3-04 桌面走 `LVM_HITTEST`，资源管理器走 UIA，两条通道都判"问不出来 = 不弹"
- **决定**：桌面图标列表是真 `SysListView32`，跨进程发 `LVM_HITTEST`（远程分配 + `SendMessageTimeout` 25ms，`iItem == -1` 才算空白）；Win10/11 资源管理器是 DirectUI，用 `AutomationElement.FromPoint` 往上找三层看是否为列表项。返回 `Unknown`（超时 / `OpenProcess` 被拒 / 跨位数）一律按"非空白"处理。
- **理由**：能问控件就直接问，别自己算图标网格（字号、缩放、对齐方式全都会让它失准）；问不出来时"这次不弹"是唯一不会误伤的行为。
- **跨位数是硬门**：≥ `WM_USER` 的带指针消息不做跨位数封送，32 位进程往 64 位 Explorer 发 `LVM_HITTEST`，对方会解引用野地址。所以 x86 版（Win7 专线）在 64 位桌面上就是**没有**这个功能 —— 比让 Explorer 崩掉好。

### D3-05 UIA 跑在常驻 STA 线程上，带超时 + 30 秒冷却
- **决定**：`BlankHit.UiaWorker` 一条 `IsBackground` + `SetApartmentState(STA)` 的常驻线程，调用方 `Monitor.Wait(timeout)`；忙（上一次还没回来）就直接放弃、不排队；超时过的窗口句柄进 30 秒冷却，这期间直接判 `Unknown`。
- **理由**：UIA 是跨进程 COM，目标卡住会一直阻塞；每次新开线程又要重新初始化 COM（首次 50~150ms）。常驻解决"慢"，不排队解决"卡"，冷却解决"反复卡同一个窗口"。
- **备选与放弃**：把 UIA 丢线程池 —— 线程池线程是 MTA，`AutomationElement` 在 MTA 上会抛（必须在 STA 上创建 / 使用）。

### D3-06 菜单独立于「鼠标手势」总开关；出厂关闭
- **决定**：`GestureOptions.Enabled = false`（关掉全部鼠标手势）时中键菜单**照样能用**；菜单自己只有 `MiddleClickMenuEnabled` 一个开关，出厂 false。
- **理由**：① 两者是不同需求 —— 有人嫌手势容易误触，但乐于在桌面点一下就要一个常用入口；② 出厂关：中键在浏览器里是自动滚动、资源管理器里能开新标签、CAD/3D 里是平移，默认接管等于悄悄改掉一颗全系统都在用的键；③ 关着时老配置升级上来**零行为变化**，不需要迁移。
- **代价**：两个开关的语义要在设置页写清楚（卡片说明里已写）。

### D3-07 菜单内容：`MiddleClickMenuId` 空 = 内置动态菜单，非空 = 手势菜单里那一份
- **决定**：空串 → 每次现拼「收藏文件夹 ≤4 / 最近打开 ≤4 / 自定义命令 ≤3 / 打开设置 1」（正好 12 = `GestureMenuDef.MaxItems`）；非空 → 用 `Settings.GestureMenus` 里那个 Id 的**克隆**；指向的菜单被删了就回落到内置，不报错、不弹空窗。
- **理由**：这是两种真实需求 —— "随手点一下，给我常去的地方"和"我配好的一份固定菜单"。存空串而不是 null：缺字段、写 null、写空都落到同一个默认。克隆是硬要求：菜单窗绝不能让用户在里面改坏设置里的那一份。
- **自定义命令为什么走 `runProgram`**：`QbarCommandStore.Execute` 是 Qbar 面板内部语义（关键字 + 尾串），中键菜单没有输入框；`runProgram` 则是绑键用的同一条动作管线。代价是命令的 RunAsAdmin / Silent / 工作目录不生效 —— 需要这些的人应该把那条命令绑到键上。

### D3-08 范围存字符串、对外给枚举
- **决定**：`AppSettings.MiddleClickMenuScope` 是 `string`（`"desktop"` / `"desktopExplorer"`），代码里用 `MiddleClickMenuScope` 枚举 + `MiddleMenuScope.ToScope/ToStorage` 互转，解析失败回落 `DesktopAndExplorer`。
- **理由**：和 `GestureOptions.TargetMode` 同一条约定 —— `SettingsStore.JsonOptions` 没挂 `JsonStringEnumConverter`，用真枚举一旦遇到脏字符串就会抛，`Load()` 会走进"读取失败 → 回退默认设置"，用户看到的是"设置全丢了"。字符串只让**这一个字段**回默认，代价小得多。
- **备选与放弃**：给枚举挂 `[JsonConverter(typeof(JsonStringEnumConverter))]` —— 未知值照样抛，问题没解决。

### D3-09 慢按（起始超时）也算一次点击
- **决定**：`OnPoll` 的 `startTimedOut` 分支在 `ResetActive()` 之前问一次菜单（`MiddleMenuOnSilentCancel`）。
- **理由**：那条分支本来就会 `ResetActive()` + 吞掉抬起。不接这一刀，用户的观感是"按住中键稍久一点松手 → 菜单没弹、原生中键也没了"，是最难解释的一种行为。
- **顺带**：`ResetActive()` 现在会清 `_middleTap`，抬起丢失（安全桌面 / 锁屏）后不会把上一次的命中结论带进下一笔。

### D3-10 菜单内容整体换成"Qbar 驱动"（固定项 / 历史记录 / 命令）
- **决定**：一级条目 = 勾了「中键」的固定项 + 「历史记录 ▸」+「命令 ▸」+ 打开设置。原来那版（收藏文件夹 / 最近目标）整体删掉。
- **理由**：这三个数据源本来就在 Qbar 里维护，用户改完立刻反映到菜单；而"收藏/最近"是另一套数据，两边都要维护等于两套真相。
  另外每个条目自己能勾，解决了"固定项里混着常用和备查"这个真实问题。
- **配额**：一级 12 条（`GestureMenuDef.MaxItems`），固定项最多占 9 条，**永远给历史/命令/设置各留一格** ——
  菜单最后一条是"打开设置"，被固定项挤掉等于把用户关在菜单里。

### D3-11 二级菜单用悬停展开的 Popup，且离开父项不立刻收
- **决定**：`GestureMenuWindow` 里一个 `Popup`（Placement=Right），行 `MouseEnter` 打开/关闭；`→`/`←` 键盘也能开合。
- **理由**：指针从父项挪到右侧子项必然经过一次 `MouseLeave`，收早了根本点不到子项。
  所以收起只由"进入别的行 / Esc / 菜单关闭"触发，不由 `MouseLeave` 触发。
- **不做三级**：菜单是拿来快速点的，三层点起来比直接打字还慢。

### D3-12 图标与备注：文件用 shell 图标，网址用 favicon + 后台抓标题
- **决定**：`GestureMenuItem` 加 `IconPath` / `Note` / `Children`；窗口按 `IconPath` 解析成 `ImageSource`
  （网址走 `IconCache.GetWebIcon`，其余走 `IconCache.FromFile/FromExecutable`）。
  网址标题在**后台**抓、缓存进内存，菜单当次先不显示标题，下次打开就在了。
- **理由**：抓标题是一次网络往返，放在弹菜单的路径上就是"点一下中键卡半秒"，与"点了就出来"直接冲突。
  解析失败一律回落到字形/序号 —— 菜单不能因为一个图标没取到就缺一块。

### D3-13 设置搬到 Qbar 面板；菜单位置钉在光标且不可移动
- **决定**：三个开关（总开关 / 用哪份 / 范围）独立成 Qbar 设置里的一页「中键菜单」；`PlaceAtCursor` 改成"左上角离光标 2px"，无标题栏、`ResizeMode=NoResize`。
- **理由**：菜单内容全部在 Qbar 里配，设置跟内容放一起才找得到（手势页留着只会让人在两处找同一个开关）。
  2px 而不是 0：正好压在指针上会盖住光标，看着像菜单卡在鼠标下面；2px 又小到看不出偏移。
---

## 五、Task 2：收藏当前文件 / 打开文件所在位置（v1.5.1）

### D2-01 用 ProcessHandleInformation 单进程快照，不用 SystemHandleInformation
- **决定**：`GetForegroundWindow → PID → OpenProcess(QUERY_INFORMATION|DUP_HANDLE) →
  NtQueryInformationProcess(ProcessHandleInformation /*51*/)`，只处理这一个进程的句柄。
- **理由**：`NtQuerySystemInformation(SystemHandleInformation / ExtendedHandleInformation)`
  在 **Win11 24H2 之后非管理员调用直接返回 STATUS_ACCESS_DENIED(0xC0000022)** ——
  Process Explorer 现在要求提权就是这条。单进程快照没有这个限制，代价是对每个进程开一次句柄。
- **代价与收口**：扫 Chrome 主进程要处理几千个句柄，所以有 4096 个 File 句柄的上限 +
  每 128 个查一次取消与 800ms 预算；到点带着已有候选收工。
- **放弃**：为了"一次看全系统"去要管理员权限或装驱动 —— 一个收藏按钮不值。

### D2-02 纯数字 token 与版本词不参与首字母
- **决定**：分词后跳过纯数字（`2024`、`01`）与版本词（`版`、`版本`、`ver`、`version`）。
  `v2` 不是纯数字，仍取 `v`。
- **理由**：年份/版本号不是用户的检索锚点 —— 用户记得的是「Q3 报告」不是「2024」。
  `2024 Q3 Report-v2` 得到 `qrv` 比 `2qr` 好按也好认。
- **实测缺口**：`测试1.2版` 按"中文段逐字取首字母"会得到 `csb`，而验收口径要 `cs` ，
  多的那个"版"正是版本后缀；把它和纯数字归为同一类，规则才自洽。
- **放弃**：按"词性/位置"判断版本号（第一个 token 才跳、最后一个才跳）——
  规则越细越难解释，用户手改一次就得重新理解。

### D2-03 打开位置用 SHOpenFolderAndSelectItems，explorer /select 只做退路
- **决定**：未提权时先 in-proc 调 `SHParseDisplayName + SHOpenFolderAndSelectItems`；
  失败才退 `explorer.exe /select,"完整路径"`；两者都失败再 `SideBySide` 打开父目录。
- **理由**：`SHOpenFolderAndSelectItems` 能**复用已打开的同名文件夹窗口**（不闪新窗）、
  自带选中、对库文件夹与网络位置的处理由 shell 负责、路径里的逗号空格完全安全。
- **实测**：真机上它把已经开着的 `%TEMP%` 窗口导航到了目标子目录并保持前台，没有开第二个窗口。
- **放弃**：`Process.Start(文件路径)` / `ShellExecute(文件路径)` —— 那是**执行**文件，
  不是打开文件夹；提权之后还会变成"用管理员身份打开这个文档"。

### D2-04 不启用 SeDebugPrivilege；提权时"借 shell 之手"优先于 in-proc 选中
- **决定**：识别失败的错误码 5 一律静默降级，绝不提权、不弹 UAC；
  `--foreground-file` 与 `RevealStrategy.Plan(elevated)` 是唯一按身份分叉的两处。
- **理由**：`OpenProcess` 的权限方向是单向的 —— 提权进程能开普通进程（所以提权后识别更准），
  普通进程开提权进程会被拒。启用 `SeDebugPrivilege` 能让 SYSTEM 进程也可读，
  但那等于把全机器的进程句柄都交到这个功能手里；为收藏一个文件不值。
  打开位置在提权时先走 `Shell.Application`（out-of-proc，medium IL）而不是 in-proc 选中，
  是为了**先保证不越权**：高完整性客户端驱动 shell 时，`SHOpenFolderAndSelectItems`
  可能被拒，而一个被拒绝的"选中"比一个正常的"打开"更让人困惑。
- **放弃**：给这个功能加"以管理员身份重启"按钮 —— 用户会以为我们在拿权限换功能。

### D2-05 缓存与锚点是两个时钟：结果 800ms，锚点 5s
- **决定**：识别结果按「前台窗口句柄 + PID」缓存 800ms；菜单弹出**之前**抓的那个窗口
  作为锚点，存活 5 秒，点击时按锚点扫，绝不重新 `GetForegroundWindow`。
- **理由**：附加菜单一 `Show()` 就会 `ForceForeground`，前台立刻变成我们自己的菜单窗口 ——
  点击瞬间再问"前台是哪个程序"只会问出 InputPlus.exe，然后收藏到我们自己的 exe。
  两个时间也量的是不同的事：800ms 是结果新鲜度，5s 是"菜单还开着"。
- **放弃**：点击时才抓前台再"猜"上一个窗口 —— 猜错就是把别人的文件收进来。

### D2-06 降级链第 3 条用本模块的内存历史，不动 RecentTargets
- **决定**：`ForegroundFiles` 自己按进程名记最多 5 条"上次识别成功"（只放内存，64 个进程上限）。
- **理由**：`RecentTargets` 记的是"我们替用户打开过什么"，**没有进程维度**，
  拿它当"哪个程序打开了哪个文件"会得到错误答案。而跨启动之后"当时开着哪个文件"
  早就过期了，写盘只有坏处。
- **放弃**：解析 JumpLists / `%APPDATA%\Microsoft\Windows\Recent` —— 那是另一件事的工程量，
  且同样回答不了"此刻这个进程开着哪个文件"。
### D2-07 星标里的"收藏当前文件"是**额外一条**，不替换原来的收藏目标
- **决定**：点星标弹出的对话框，字段与「收藏」按钮的含义一个字没改；只是在顶部多一条
  「它正在打开：xxx」+「收藏这个文件」，识别不到就整条不显示。
- **理由**：星标原来的语义是"把眼前这个**位置**收起来"（网页 / 文件夹 / 程序），
  用户在这个动作上已经形成预期。把目标悄悄换成"它打开的文件"，
  等于让同一个按钮在两个场合做两件不同的事 —— 这类改动最容易让人失去信任。
  多一条、由用户自己点，才是"丰富"而不是"替换"。
- **实现上的一处坑**：识别必须在界面线程**同步**发起
  （`GetOrRefreshAsync` 在锁里就把菜单锚点读走了），否则锚点被清掉之后
  问出来的前台是我们自己的菜单窗口，认到的文件永远是 InputPlus 自己的。
- **放弃**：让星标自己判断"有文件就收文件、没文件就收位置" —— 看起来更聪明，
  但用户没法预测按下之后会得到什么。
### D2-08 收藏按钮的判定顺序：网址 > 文件夹 > 文件 > 程序
- **决定**：星标点下去收哪个，由 `FavoriteResolver.PreferFile(source, resolvedTarget, hasFile)` 决定；
  "文件"只在网址与文件夹都不成立时才顶上来。
- **理由**（用户口径）：浏览器里的**网页地址**比它顺带下载到本地的文件更接近"用户在看的东西"；
  资源管理器窗口根本没有"打开的文件"这回事；而"程序"是最弱的兜底 ——
  用户说"收藏这个"时，他要的是正在编辑的那个文档，不是 `wps.exe`。
- **细节**：浏览器地址是 `file:///…` 时按本地文件处理（那不是网页）；
  地址读不到时也让位给文件（否则一个本地 PDF 在浏览器里就永远收不进来）。
- **放弃**：让用户在三者之间选（多一步）。判定顺序确定时，默认值就该是最可能的那个，
  字段都能改，选错了改一下就行。

### D2-09 识别链四级 + 云缓存路径不算"用户的文件"
- **决定**：① 窗口进程句柄 → ② 窗口进程命令行 → ③ 同族进程（子优先）的命令行/句柄 →
  ④ 窗口标题里的文件名 → 最近文档；`cachedata` / `INetCache` / `Temporary Internet Files`
  这类缓存目录里的路径**不作为识别结果**。
- **理由**（真机实测，2026-11-23）：
  · WPS 打开 xlsx 时，窗口进程 `wps.exe` 里 91 个文件句柄**一个都不是**那个表格；
    真正的句柄在子进程 `et.exe` 里，而且指向
    `…\WPS Cloud Files\.362964933\cachedata\<hash>\xxx.xlsx` —— 云缓存副本；
  · 该 WPS 是从开始菜单启动的，命令行里也没有路径；
  · Edge 打开本地 PDF 时，十几个子进程里没有任何一个持有它（走的是流式/内存），
    但系统「最近使用的文件」里有同名 `.lnk`，标题第一段又正好是文件名 —— 一级就够。
- **代价**：多两级枚举（Toolhelp32 快照几十微秒；最近文档最多几十个 .lnk），
  仍在 800ms 预算内，且只在前面几级失败时才发生。
- **放弃**：读 WPS 自己的最近列表（`qing.db` / 私有注册表）—— 版本一变就废，
  而且那是别人的私有格式。

---

## 六、Task 3：中键手势与"附加菜单作用范围"解耦（v1.5）

### D4-01 「范围」只回答"菜单能不能弹"，不回答"这颗键归不归我们"
- **决定**：`MiddleMenuPolicy.Decide` 里 `InScope` 下移到"没配手势"那条路。
  配了中键（或侧键）手势时，按下在任何窗口都 `StartGesture`；`InScope && Takeable`
  只决定"松手没成笔时弹菜单，还是补发原生中键"。
- **理由**：v1.5.0 把两件事合成一条 if，`OnButton` 里那句
  `!MiddleMenuInScope() → return false` 排在手势引擎之前，于是 WPS / Edge / Electron
  程序里中键**连手势都开始不了**（现场日志已确认：`hasGesture=True` 紧跟"原样放行"）。
  范围是用来保护别的程序的原生中键的，不是用来决定这颗键属谁；
  真配了手势的用户，要的就是"在哪儿都能画"。
- **代价**：范围外的一次中键点击会走"吞掉 → 40ms 后补发"，理论上存在极短的自动滚动闪一下；
  换来的是手势能用、单击不丢。补发发不出去时 `InjectionBlocked` 会整体 fail-open。
- **放弃**：给"范围外是否接管中键"再加一个设置开关 —— 用户要的是"手势在哪都能用"，
  多一个开关只会多一种"为什么我这里不生效"。

### D4-02 "吞了不还"的三条收尾一律补发，中键不再例外
- **决定**：起始超时、划动太多、抬起丢失这三条，中键与右键走同一条
  "菜单没接手就 `QueueReplayTap`"；`MiddleMenuOnSilentCancel` 返回 bool 表示菜单是否接手。
- **理由**：以前这三条都写 `if (!IsMenuButton(vk))`，等于中键"按下被吞、抬起被吞、什么都不发"，
  表现出来就是"慢按一下中键，全世界都没反应"，是最难解释的一种。
- **代价**：菜单真的接手时**不能**再补发（否则菜单 + 自动滚动一起出现），
  所以判据必须是"菜单接手了没有"，而不是"是不是中键"。

### D4-03 顶部入口的"能不能点"= 有没有认出文件，不再等于"前台不是桌面"
- **决定**：`MiddleMenuPolicy.Build` 里 `Enabled = actionable && FileName.Length > 0`；
  预热（识别）回来无论成败都回写一次（`MarkForegroundFile(fileName, favorited, hasFile)`）；
  动作层删掉"识别不到就弹手动选择"这条兜底。
- **理由**：`actionable` 只回答"前台不是桌面 / 资源管理器 / 任务栏"，它对 Electron、浏览器
  一律返回 true —— 而那些进程的句柄表里根本没有用户文件（现场：98 个文件句柄、NoCandidate）。
  于是那一条永远亮着，点下去识别失败，再"贴心"地弹一个「选择要定位的文件」。
  用户要的是"没有文件就灰"，而不是"点了以后再问我要哪个文件"。
- **实现上的两个硬约束**：
  ① 行样式必须绑**带通知**的属性（`GestureMenuEntry.IsEnabled`）—— 菜单已经上屏，
     绑普通属性 `Item.Enabled` 刷不出来，用户会看到"灰着却是亮的"；
  ② `SetEnabled` 必须同时改 `Item.Enabled`：外观和点击判据（`Accept`）不能分家，
     否则会出现"看着灰、点下去却执行"。
- **代价**：菜单刚弹出的一两百毫秒里那一条是灰的（识别还没回来）。换来的是它永远不会
  指向一个不存在的东西 —— 这个交换是用户明确要的。
- **放弃**：保留手动选择兜底、只在识别失败时提示"没找到，要不要自己选" ——
  那正是用户这次报上来的那一幕。

---

## 七、Task 4：杀软误报（v1.5.2）

### D5-01 内嵌的第三方二进制一律压成 .gz 再进程序集
- **决定**：`Assets\Everything` 的三份 PE（Everything.exe / 64.dll / 32.dll）由
  `tools/pack-everything.ps1` 压成 `.gz` 再 `EmbeddedResource`，运行期
  `EverythingBundle` 解压到数据目录；释放判据用 `.bundle` 戳记（程序集版本 + 三份资源长度）。
- **理由**（2026-11-23 真机）：火绒把编译中间产物 `obj\...\InputPlus.dll` 判成
  `Trojan/Bladabindi.c`（病毒ID `3AA5B68CC265BEFE`，操作进程 `VBCSCompiler.exe`）并删除，
  编译直接断。程序集里原本躺着三份**完整 PE**，而"托管程序夹带可执行体"正是通用
  .NET 引擎的头号特征；这个程序本身又有键盘钩子 / 截屏 / 剪贴板 / 开机自启 / 句柄枚举，
  等于把 RAT 画像凑齐了。
- **实测**：`PE\0\0` 从 11 处降到 1 处（只剩自己的 PE 头），程序集 8.37→7.47 MB（Debug）、
  单文件 exe 9.95→8.48 MB；`--everything-status` 仍显示 SDK 可用、`ext:exe` 查询 7.7 ms 命中。
- **代价**：启动首次用到 Everything 时多一次 gzip 解压（< 20 ms，且只在资源变化时发生）。
- **放弃**：索性不内置 Everything（让用户自己装）—— 那会把"搜出来永远是空的"这个
  已经被修好的坑重新挖回来；也放弃改签名/加壳（那才是真往恶意软件画像上靠）。
- **补一句**：签名误报最终要靠**信任区 + 上报**，代码只能把"看起来像木马"的部分减到最少。
## 索引内核从进程外换成进程内 tantivy（v1.6.0）

本轮与文件索引相关的自决项共 10 条（D56–D65），逐条背景/决定/被否方案写在
`docs/qbar/DECISIONS.md`。这里只留索引：范围是"文件搜索的索引与检索"，
不涉及手势、剪贴板、更新模块。

## 八、Qbar 磨砂对齐 liquiddx11 运行期（v1.6.6）

参照物是 `D:\Downloads\Compressed\liquidDX11-main`（MIT）。原则：**能抄的数值一律照抄运行期那套**
（`glass_config.inc` → `SetGlobalMaterial` → `main.cpp:380-398` 的 GlassEdgeConfig），
只有和"用户明确要求"冲突时才偏离，并且要在代码里写清楚怎么改回去。

### D6-01 tint 归 liquiddx11：0.306 + 深蓝灰，不归 Files 的 0.44 / 0.64
- **决定**：喂给 `PS_Glass` 的 `tint_opacity = 0.306 × 面板不透明度倍率`，`tint_color` 取
  `kMaterials[Thin].tint_rgb {0.17,0.17,0.21}`；亮色主题用 `SetAppearance(1)` 的
  `{0.95,0.96,0.99}` + `brightness 0.34`。Files 的 0.44 / 0.64 只留在"GPU 起不来"的自绘兜底。
- **理由**：v1.6.5 把两套口径接在了一起 —— 颜色分层按 Files（暗 0.64），模糊按 liquiddx11，
  于是 shader 拿到的 tint 是 `0.64 × 0.96 = 0.6144`：在模糊上又盖了六成纯黑。
  "面板里看不出底下在动"就是这么来的，不是 shader 抄错了。
- **代价**：透光多了，浅色壁纸/白底网页上白字对比度掉一档（原项目同样是这个透光度）。
  「面板不透明度」上限因此放到 200%（≈0.61，= 老观感），给"嫌太透"留回旋。
- **放弃**：继续叠 Files 的亮度层 —— 那正是这一轮要修的东西。

### D6-02 边缘光恢复运行期强度，但描边仍然不画
- **决定**：`highlight 0.485` / `ambient_rim 2.0` / `tbl_fill 2.0` / `sheen 0.45` /
  `sheen_amt 1.056` / 呼吸光带 `0.388` 默认全开（`SurfaceEdgeGlow = 100`）；
  `border_intensity` 恒 0。
- **理由**：v1.6.5 把这一族全压成 0，玻璃只剩"糊 + 色散"，看着像磨砂塑料；
  而 1.4px 一圈实线描边是用户前后提过三次"不要"的东西 —— 这一条压过"逐字复刻原项目"。
- **代价**：深色壁纸上，面板轮廓基本只剩投影在定形。
- **放弃**：连描边一起复刻。想复原只改一行（`AcrylicMaterial.Create` 里 `0.18f * t`）。

### D6-03 合成跟 WPF 合成节拍，抓屏 30Hz 上限
- **决定**：`DispatcherTimer(33ms)` → `CompositionTarget.Rendering`（用 `RenderingTime` 去重）；
  抓屏 ≥33ms 一次，且只在新桌面帧上跑那 13 趟模糊。
- **理由**：定时器会拍在 DWM 合成的中间，颗粒/呼吸光一顿一顿；原项目是 `Present(1,0)`、
  每帧都跑合成。抓屏 10Hz 是原项目的 `blurFps`，但 100ms 的采样延迟在"跟手"上是能看出来的。
- **代价**：UI 线程每帧多一次合成调用（4K 实测 0.2–0.4 ms）；桌面在动时抓屏从 10 次/秒涨到 30 次/秒。
- **放弃**：抓屏也拉到 60Hz —— 4K 上 13 趟 pass 纯烧 GPU，观感没有对应收益。

### D6-04 输出画布 = 面板 + 投影余量，不再开整块显示器
- **决定**：D3D9Ex 共享纹理按"面板 + 2×24 DIP"分配，1.25 倍 + 128 对齐、**只增不减**；
  shader 的 `window_size` / `window_origin` / `widget_center` 换成画布口径
  （= 原项目 `main.cpp:299-308 BeginFrame(cw, ch, origin_x, origin_y, …)`）。
- **理由**：原来开的是整块显示器（4K = 8.3M px），每帧清屏、WPF 采样、`AddDirtyRect`
  全按 4K 走，而真正出图只有 1424×544；原项目这块本来就是它自己的 backbuffer。
- **代价**：面板尺寸跨档时重建一次纹理（~10 ms，一次唤出最多一两次），靠 1.25 倍冗余摊薄。
- **放弃**：按精确尺寸分配 —— `SizeToContent` 一次唤出会改十几次高度，每次重建会看见闪。

### D6-05 排查工具：INPUTPLUS_GLASS_DUMP 导出画布
- **决定**：设了 `INPUTPLUS_GLASS_DUMP=<目录>` 就把第 30/60/90 拍的画布倒成 PNG
  （预乘 alpha 先除回直通 alpha）。
- **理由**：面板开着时整块窗口带 `WDA_EXCLUDEFROMCAPTURE`，任何截图/录屏都拍不到它，
  "改完到底长什么样"否则只能靠猜。
- **代价**：不设变量时一行都不跑。
- **放弃**：临时关掉捕获排除再截屏 —— 自反馈会把面板糊成万花筒，判断不了材质。

## 九、推翻 D6-01～D6-05：撤掉自建 GPU 玻璃（v1.6.6）

用户在真机上看过之后判定"不如 15:20 那版"，要求把源码和程序都退回那个构建。
**这一节推翻第八节的全部决定**，第八节保留作历史记录，别再照着它改回去。

### D7-01 模糊交回操作系统，源码里不再有自建抓屏
- **决定**：删除 `Core/Glass/GlassBackdrop.cs`、`GlassSurface.cs`、`SpringEase.cs`；
  移除 `Vortice.Direct3D11 / Direct3D9 / D3DCompiler`；`QbarWindow` 里整段玻璃底
  （StartGlass / PumpGlass / 画布重建 / 抓屏排除 / WM_NCHITTEST 穿透）一并删除。
  面板回到「Files 的底 + 亮度层 + 颗粒」+ 系统亚克力（`SystemAcrylic.cs`）。
- **理由**：15:20 那个构建就是这个形态，用户明确要它。系统亚克力本身就是实时合成的，
  "跟着桌面变"这件事它天然满足；自建链路带来的额外收益（可调半径、边缘折射）
  在 712×140 的横条上没有兑现成观感。
- **代价**：模糊半径/质量不再可调；面板失去 GPU 投影，只剩圆角 + 半透明边界。
  面板开着时**重新可以被截图/录屏拍到**（不再设 `WDA_EXCLUDEFROMCAPTURE`）。
- **放弃**：在自建玻璃上继续调参 —— 已经调过一轮（v1.6.5 → v1.6.6 第一次尝试），
  用户看完成品直接否掉，说明问题不在参数。

## 十、外部程序启动：工作目录统一走 ExternalLaunch（2026-11-26）

**起因**：把 `wb2api.exe` 绑到按键上启动，它读不到自己目录里的 `config.json`；
在资源管理器里双击同一个 exe 却一切正常。盘上留下的现场：

- `D:\software\myself\config.json`（`api_key` 与真身不同）+ `D:\software\myself\data\`
  —— 孤儿配置和被写歪的日志/统计，时间戳 11-24 22:35；
- wb2api 的 README 自己写着「工作目录**就是**放 config.json 的地方」，
  而它的 `auth_dir: "./auths"`、`state_file: "./data/state.json"` 也都是相对路径；
- 拿同一个 exe、换一个空目录当工作目录跑一次，它当场打印
  「config.json 不存在，已生成推荐配置」——机制当场复现。

### D10-01 起外部进程只留一个入口，路径类目标一律带上它自己的目录
- **决定**：新增 `Core/Windows/ExternalLaunch.cs`（`ForTarget` / `ForProgram` / `WorkDirFor` /
  `IsLocalPath`），把仓库里"把路径交给系统去打开/执行"的 11 处调用点全部改走它：
  `WindowService.LaunchInForeground`、`OpenFolderInForeground`、`QbarCommandStore.Execute`、
  `QbarService.OpenFileTarget`、`QbarWindow`（OpenTarget / RunTarget / RunAsAdmin）、
  `QbarExpandWindow.OpenSelected`、`WindowBindingService.LaunchAndTrackExe`、
  `ActionContext.RunProgram`、`CustomKeyRunner.Launch`、`ElevationHelper.Relaunch`、
  `UpdateService` 起新版本、`SettingsView` 打开配置/日志。
- **理由**：不显式给 `WorkingDirectory` 时子进程**继承父进程的当前目录**，而我们是常驻程序，
  当前目录常年停在安装目录。这跟"某个程序的怪癖"无关 —— git、ffmpeg、node、各类面板
  都按工作目录找自己的东西。"被键启动"和"被双击"唯一的差别就是谁给的当前目录，
  所以修在"给当前目录"这一层，而不是给 wb2api 打特例。
- **代价**：多一层间接。反面清单必须写清，否则以后有人给网址/协议也塞工作目录：
  `http(s)://`、`ms-settings:`、`shell:…`、PATH 里的裸命令名（`notepad`）、
  以及**目录**本身，这四类一律不设（`WorkDirFor` 返回空串）。
  `.lnk` 快捷方式自带"起始位置"，shell 会用快捷方式里的值覆盖我们给的 `lpDirectory` —— 那是对的，不要纠正。
- **放弃**：只在出事的那个调用点补一行 `WorkingDirectory`。同一个坑当时还有
  `WindowBindingService` / `QbarCommandStore`（工作目录留空）/ `UpdateService` 三处敞着，
  补一处等于等下一次事故。
- **验证**：`SelfTest.ExternalLaunch.cs` 29 项（判定规则、取值、拼出的 `ProcessStartInfo`、
  以及"目标的工作目录绝不等于我们的当前目录"这条回归守卫），
  Release 构建 0 错误，`artifacts\InputPlus.exe --selftest --only=ExternalLaunch` 29/29 通过。

## 十一、自检不许碰真实剪贴板：后端可注入 + 护栏（2026-11-26）

**起因**：用户报"剪贴板里老是出现 `selftest-copy-slot`，哪来的？是 bug 吗"。

实测坐实：把剪贴板设成 `USER-REAL-TEXT-…`，跑 `--selftest --only=Lease`，
剪贴板变成 `用户原内容-改写道具`，而自检 5 项全 PASS。原因是那三条租约用例
直接在真实系统剪贴板上做实验，其中两条先 `Clipboard.SetText("用户原内容-回归")`
把用户内容顶掉（不备份、不还原），再断言"我们的哨兵没留下" —— 拿自己造的道具
当基准，所以永远绿。哨兵串还会被常驻实例的剪贴板监听和 Win+V 历史各记一条，
还原还原不了历史条目 —— 这就是"总是出现"。

### D11-01 剪贴板读写统一走 ClipboardAccess，自检进程整体换内存后端
- **决定**：新增 `Core/Text/ClipboardAccess.cs`（`IClipboardBackend` +
  `SystemClipboardBackend` + `MemoryClipboardBackend`），全仓 20 个文件、60 余处
  直连 `Clipboard.*` 的调用改走门面；`SelfTest.Run()` 默认 `UseMemory()`，
  只有 `--selftest --real-clipboard` 才用真剪贴板；三条租约用例套
  `WithUserClipboard(...)` 外框（进时 `ClipboardBackup.Capture()`，出时 `Restore()`）；
  新增护栏断言「自检没有改动真实系统剪贴板」。
- **理由**：光改用例不够 —— 只要还有一处 `Clipboard.SetText` 直连系统，下一个人
  加用例时又会踩，而"自检摸没摸用户剪贴板"这件事根本没法靠 review 保证。
  后端注入把这个进程级事实收成一个开关；护栏则把"未来有人绕过去"变成一条能拦住
  部署的红断言（它比任何注释都硬）。
- **代价**：多一层间接，剪贴板调用要记得走门面。护栏只比"内容 + 格式名"，不比序号 ——
  这台机器上常驻剪贴板工具会不停写，比序号会天天误红。
- **放弃**：① 只修那三条用例（治不了复发）；② 在每条用例里 `if (自检) return;`
  （漏一条就白干，而且用例变成永远跳过）；③ 给真机剪贴板加一个"自检期间禁用"的
  全局开关（产品和自检同进程时会把产品功能也禁掉）。
- **验证**：`--only=Lease` 6/6、`--only=Clipboard` 23/23、`--only=Text` 191/191 全过，
  且三次跑完真实剪贴板内容一字未变；`--only=Lease --real-clipboard` 5/5 过、
  剪贴板被还原成进入时的内容；全量 `--selftest` **7514 项 0 失败**，跑前跑后剪贴板一致。

## 十二、退出必须退干净：看门狗 + 全链路兜底 + 阶段日志（2026-11-26）

**起因**：用户报"托盘上退出了，但任务管理器里进程还在"。

**现场**（pid 37644）：无任何顶层窗口、托盘图标已移除、5 秒 CPU 采样增量为 0
（累计 39 分钟）、**1 个线程**停在 `Wait/Executive`；数据目录里每启动一次就多一个
`crash-context-*.log` —— 说明每次退出都没走到 `OnExit` 末尾的干净退出标记。

### D12-01 退出路径不再依赖"每一段都写对"，改成"一定会退"加证据留痕
- **决定**：① `AppHost.ExitApp` 武装 12 秒退出看门狗（后台线程到点 `Environment.Exit(0)`）；
  ② `TrayIcon.ExitApp` 整段 try/catch，异常时强退；③ `ExitApp` 内部每个收尾步骤逐个 try，
  `Application.Current` 为空 / 不在界面线程分别处理（后者 `Dispatcher.BeginInvoke` 投递
  `Shutdown`）；④ `OnExit` 里 `SingleInstance.Release()` 也包 try；⑤ 两处都加 `[退出]` 阶段日志。
- **理由**：退出链路上有三套 native 收尾（UIA/COM、Rust 索引 dll、WinForms NotifyIcon），
  以及一条 WinForms 消息线程 → WPF Dispatcher 的跨线程调用。指望"每一段都不抛、不卡"
  是把正确性押在运气上；而用户只有"托盘退出"这一个出口，卡住之后除了任务管理器没别的办法。
  看门狗把"会不会退"从概率问题变成确定问题，代价只是一个永远不醒的后台线程。
- **代价**：万一 `OnExit` 真的需要超过 12 秒（退出同步 8 秒上限 + 落盘），看门狗会提前掐断 ——
  代价是那一次同步没做完，换来的是进程一定退出。日志里会留一行"看门狗：…强制结束进程"。
- **放弃**：只给 `ExitApp` 加 try/catch。异常能兜住，但**卡住**（线程等内核对象）兜不住 ——
  现场那个进程 0 CPU 挂了几十分钟，根本不是异常形态。
- **验证**：`dotnet build` 0 错误；全量 `--selftest` 7511 项 0 失败；退出时会依次打
  `[退出] 收到退出请求` → `[退出] 调用 Application.Shutdown` → `[退出] OnExit 进入` →
  … → `[退出] 设置已落盘、干净退出标记已写`，卡在哪一段下次一眼可见。

---

## D13 钩子层：键盘下沉原生、鼠标留在 C# 专用线程（2026-12-02）

**现场**：键盘钩子下沉到 `iphook.dll` 之后，鼠标这条线反而变脆了。审计代码路径发现：
原生模式把 `SetWindowsHookEx(WH_MOUSE_LL, …)` 内联在 `TryStartNative` 里，也就是**装在调用
`Start()` 的那条线程上**，而那条是 WPF 界面线程；`_threadId` 因此恒为 0，180 秒一次的看门狗
直接 `return`，等于不存在；自愈（探针失败 → `RestartHook()`）跑在线程池线程，`Stop()+Start()`
把鼠标钩子装到一条**不会泵消息**的线程上，从此永远收不到事件。用户看到的就是"鼠标经常失灵，
重启才好"。同一轮实测：文件索引每开一次机都做一次全量合并（200 段 / 576 MB），持续吃两个核
十几分钟 —— 两件事叠在一起，就是"电脑卡顿 + 鼠标失灵"。

### D13-01 鼠标钩子装在**自己的** `TIME_CRITICAL` 线程上，不搬进 iphook
- **决定**：`KeyboardHook.StartMouseHookThread()` 单开一条线程装 `WH_MOUSE_LL`、泵消息、
  处理 `WM_APP_REARM/PING`，优先级 `THREAD_PRIORITY_TIME_CRITICAL`；`Stop()`/`Restart()` 全部
  改成"在自己线程上原地重装"；看门狗在 native 模式下也真的跑（线程死了就补一条）。
  键盘继续留在 `iphook.dll`。**鼠标不下沉**。
- **理由**：鼠标的吞不吞有三类判定是**同步 + 带上下文**的，静态表表达不了 ——
  ① 中键动作要按点击目标（`LVM_HITTEST`/UIA）决定；② 手势起点要"先吞下、识别失败再补一次单击"，
  需要会话状态；③ 平滑滚动按当前程序开关，前台一变就得生效。搬进原生层只有两条路：
  要么每次事件做一次阻塞往返（那正是这次要消掉的延迟），要么丢掉上面三项中的一项。
  AutoHotkey 能在钩子里直接判，是因为它的判定层本来就是 C++（`hook.cpp` 在回调里跑热键匹配）；
  InputPlus 的判定层在 C#，形态不同，照抄会退步。
- **代价**：鼠标回调仍是托管代码，理论上仍可能被 GC 停一下。缓解：专用线程 + TIME_CRITICAL +
  回调里只做判定/入队；实测 300 次相对移动的端到端延迟 p50 0.40 ms、max 1.84 ms（整机正在
  跑索引、CPU 190%~400% 的时候测的）。
- **放弃**：给鼠标也配一张"按消息类型 + 修饰键"的静态吞键表（键盘那套的翻版）。看着对称，
  但上面三项判定会静默失效 —— 那种"手势偶尔不触发""中键偶尔点错目标"的 bug 比现在的延迟更难查。
- **验证**：`--trace` 里能看到 `mouse hook thread tid=4360 handle=0x8F910FF`；`--hooktest`
  新增"鼠标探活：收到事件 ✓"和"原地重装 1 次后仍运行中"；主进程里三条 `BasePriority=15` 的线程
  （原生键盘 / 引擎鼠标 / 手势鼠标）；全量 `--selftest` 7727 项 0 失败。

### D13-02 吞键表加修饰键维度（vk × 16 态）
- **决定**：原生层每个 vk 存一张 16 位掩码，bit 由"当前按住哪些修饰键"索引（1=Ctrl 2=Shift
  4=Alt 8=Win）；C# 按组合键自带的修饰键算掩码下发。
- **理由**：只按 vk 判断会把"层里绑了 `a`"当成"任何情况按 `a` 都吞"，于是层里的 `Ctrl+C`、
  `Shift+方向键` 也被吃掉 —— 用户的原话是"进了层快捷键全没了"。AHK 的热键表本来就是
  vk × 修饰键 的二维表（`hook.cpp` 的 `hk[]`），这里补上同一维度。
- **代价**：下发表从 256 位变成 4096 位；仍然只翻差分位，单次下发几十微秒。
- **放弃**：整表重建（先关总闸 → 清空 → 重填 → 开总闸）。那中间每个 vk 都有一小段
  "谁都能过"的窗口，层切得勤时会偶发漏键。
- **验证**：`SelfTest.Input.cs` 新增 6 条掩码断言（裸键/Ctrl/Ctrl+Shift/LAlt/Win/解析失败兜底）
  全过；`--trace` 里能看到 `swallow-table: … vks=[0x14:0xFFFF,0x09:0xFFFF,0xA5:0xFFFF]`。

### D13-03 索引合并改"分批、可累积"
- **决定**：静默期结束后不再 `merge(&全部段)`，改成一次只合**最小的 8 段**、每批间隔 45 秒、
  一场会话最多 6 批；其余交给 `LogMergePolicy`。
- **理由**：全量合并要几分钟，用户三五分钟就退出 → 这次白干，下次开机从 200 段重新开始，
  永远收敛不了。分批合并每一批完成即落盘，进度跨会话累积。
- **代价**：段数下降变慢（一场会话 196 → 9 段，实测够用），换来的是 CPU 不再连续顶满。
- **放弃**：直接删掉 `state.json` 全量重建。那才是最贵的一条路（63 万文件要扫半小时）。
- **验证**：实测一场 196 → 9~13 段；工作集 866–935 MB → ~200 MB；启动后 CPU 从"持续 2 核
  十几分钟"变成"前 1–2 分钟有峰值、之后 ~1%"。

### D13-04 小键盘按扫描码归一（NumLock 关闭时）
- **决定**：`normalize_numpad`：不带扩展位的 `0x47~0x53` 一律按小键盘键码报给引擎，
  扩展键（`E0 47` 那种）保持 Home/方向键。
- **理由**：NumLock 一关，`numpad7` 的绑定就"失灵"（钩子收到的是 `VK_HOME`）。AHK 用 vk/sc
  双身份解决同一件事；这里用扫描码 + 扩展位就能唯一确定，不必查 NumLock 状态，也不必把
  sc 灌满整条识别链。
- **代价**：把 `home` 绑成动作的人，按**小键盘**上的 Home 位会触发 `numpad7` 的绑定。
  物理上那就是小键盘 7，与 AHK 一致。
- **验证**：`cargo test` 4 项（新增 `numpad_normalization` 6 条断言）全过。
## D14 液态磨砂第三轮：抄"运行期"，不抄源码默认表（2026-12-02）

**起因**：v1.7.68 把 `kMaterials[]` 和 `GlassEdgeConfig` 结构体默认值一项项搬完了，
用户仍然说"跟参考 demo 不像"。逐项核对的结论是**抄错了一层**。

liquidDX11 里有两层数值：

1. 静态表：`kMaterials[]`（glass.cpp:264-271）+ `GlassEdgeConfig` 的成员默认值（glass.h:130-168）；
2. 运行期配置：`app/config/glass_config.inc` 的 `GlassConfig` 默认值 —— `main.cpp:373-398`
   **每帧**用 `SetGlobalMaterial()` / `SetEdgeConfig()` 把第 1 层盖掉。

其中被覆盖的包括我们当作"参考值"的那 7 项（blur_mix / tint_opacity / saturation /
refr_strength / refr_band / chroma / highlight / shadow_strength），以及几乎全部边缘参数
（bevel_scale、lip、ambient_rim、bevel_tilt、front/back_spread、panel 角度、tbl_fill、lens…）。

### D14-01 默认值只有一个来源：`Core/Glass/LiquidRuntime.cs`
- **决定**：新增 `LiquidRuntime`，逐字段照抄 `glass_config.inc`；`LiquidPresets` 与
  `QbarWindow.RequestGlassParams` 都从它取值。原生侧 `MaterialDesc::default()` 同步改成同一套。
- **理由**：两处各写一份必然漂移；这次漂移的代价是"参数看起来全对、观感全不对"。
- **代价**：改口径要动两个文件（托管 + Rust），好在字段名一一对应。

### D14-02 三档预设 = 运行期 7 项 + kMaterials 剩下 9 项
- **决定**：Tint/Frost/Refraction/Chroma/Rim/Saturation/Shadow 三档共用运行期值；
  Brightness/Contrast/Grain/InnerShadow/BorderIntensity/BorderWidth/Sheen/ShadowRadius/
  ShadowOffsetY 仍按 Thin/Regular/Thick 各自取值。
- **理由**：参考运行期就是这样 —— `SetGlobalMaterial` 把三档抹平，剩下的差异只有那 9 项。
- **代价**：三档切换现在几乎看不出差别（probe 实测面板平均差 1.2~1.5/255）。
  想要"看得出区别"，只能在那 9 项上故意拉开，那就不再是逐字复刻。

### D14-03 磨砂重新绑回边缘因子，模糊回到参考口径
- **决定**：`Frost` 滑杆改成**乘在 erUse 上的增益**（1.0 = 整条边缘带都霜）；
  `blur` 1.0 = spread 1.0 + 6 级金字塔 + 100% heavy；`spread_of` 不再乘 0.7。
- **理由**：参考的"磨砂"是 `frost = erUse`（越靠边越霜），`blur_mix` 是材质标量，
  运行期固定 1.0。我们之前把磨砂当成了整块均匀的模糊量，又让模糊滑杆去补那 0.7 的差。
- **代价**：默认背景比以前糊得多（参考本来就这样）；磨砂=0 不再等于"不糊"。

### D14-04 shader 补齐 tbl_fill / lens / light1_amt / light_height / grain_amt / sheen_amt / cursor_size / smooth_refraction
- **决定**：`shaders.rs` 按 `PS_Glass` 逐行补齐这 8 项；`ComposeParams` 加 mat12~mat14 三个 float4 槽。
- **理由**：`tbl_fill`（边缘内侧亮带）和 `lens`（透镜压缩）是参考面板"厚"的主要来源，
  之前整段没有；`light1_amt` 0.474 也让边缘光弱了一半多。
- **代价**：常量缓冲从 18 槽涨到 21 槽（336 B），仍在 D3D11 的 4096 B 限制内。

### D14-05 光方向改回 (sinθ, -cosθ)，色散上限放到 32
- **决定**：`LiquidRuntime.LightDir()` 用 θ=308.6° 算 `(sin, -cos)`；`chroma` 夹取上限 12 → 32，
  滑杆 100% = 32。
- **理由**：之前写的是 `(cosθ, sinθ)`，等于把整盏灯转了 90°（亮的是右端而不是左上）；
  色散运行期是 30，夹在 12 时滑杆拉满也只有参考的 40%。
- **代价**：色散拉满比以前刺眼（参考就是这个量级）。

### 验证（tools\glass-probe，2026-12-02 21:2x）
- 噪声底 1.03/255；`tint` 71.3、`brightness` 43.8、`opacity` 95.6、`bevel_tilt` 15.5、
  `blur 1.0→0.3` 45.9 —— 这些是"该大"的项，都大。
- 边缘类：`tbl_fill 0` 2.38、`light1 0` 3.46、`lens 关` 3.44（最大差 19~28）—— 只在边缘带，平均值天然小。
- 三档两两 1.2~1.5 —— 见 D14-02 的代价。
- `--glass-diag` rc=0，换参数中心像素会变。

## D15 手势全量对齐上游 WGestures 2（v1.7.112，2026-12-08）

用户的指令只有一句：「各个方面我都想跟上游项目一致，好好修一修。」
所以这一轮不是"修某个 bug"，是拿上游当基准逐项对照、凡不一致就按上游改 ——
只有那些**用户自己提过要求**的增强例外（逐条问过，一项保留、三项撤回）。

基准统一取 `full/Resources/prefs.json` + 反编译源码，**不看反编译出来的字段初值**
（v1.7.7 的教训：`FadeOutExecuted` 字段初值 false，出厂 prefs 是 true）。

### D15-01 名称框外观逐项对照 GestureLabelView.xaml
- **决定**：`CornerRadius` 12 → **16**；投影 `BlurRadius 16 / Opacity 0.45` →
  **`BlurRadius 8 / Opacity 0.5 / Direction -90 / ShadowDepth 0`**；去掉 `LabelText` 上那圈黑晕；
  补 `TextTrimming="CharacterEllipsis"`；删 `MinWidth=120 / MinHeight=52`。
- **理由**：上游 `GestureLabelView.xaml` 就是这组数。`MinWidth/MinHeight` 是纯增量 ——
  上游没有，短名字（「上」「右」）的框在我们这儿会凭空宽一圈。
- **⚠ 踩坑**：`ApplyLabelLook` 里有一行 `box.CornerRadius = new CornerRadius(ThemeMetrics.RadiusCard)`，
  **运行时会覆盖 XAML** —— 只改 XAML 等于没改（这一版第一遍就白改了）。
  现在圆角取 `GestureOverlayWindow.LabelCornerRadius = 16`，投影也搬进 `ApplyLabelLook`，
  于是设置页预览和真弹出来的框共用同一份，不可能再对不上。
- **代价**：名称框比之前小一圈（没有最小尺寸了），圆角比全站卡片大 4px。

### D15-02 淡出四格逐一对齐 A/T.cs:519 与 :540
- **决定**：`FadeOutTiming(exec, immediate)` 四格 ——
  `exec=true → (100,1)`（两路相同）；`exec=false → 立即执行 (250,250)、松手执行 (50,250)`。
- **理由**：上游**两处本来就写得不对称**：同一个开关，延迟一处 250、另一处 50。
  照抄这份不对称，才能说"开关一关，行为也跟上游一样"；"顺手统一"反而会分叉。
- **代价**：多一个 `immediate` 参数，从 `SettleOverlay` 透传到 `HideOverlayFading` 再到 `FadeOutLabel`。

### D15-03 删掉「立即执行后按住不收」整套机制（推翻 v1.7.11）
- **决定**：删 `_immediateHoldVk` / `_immediateHoldGesture` / `_immediateHoldX,Y` / `_immediateHoldAt`、
  `CompleteImmediateHold`、`ExpireImmediateHold`、`ImmediateHoldExpired`、`HideOverlay` 的受理门、
  `OnOverlayGuard` 里那一支。`ImmediateHit` 改成执行完就地 `SettleOverlay(immediate: true)`。
- **理由**：上游 `A/T.cs:497-527` 识别到就结算，不等松手。用户 2026-12-08 明确选了"跟上游一致"。
- **⚠ 必须保留的两样**：
  · `_swallowUpVk` —— 抬起必须吞，否则前台收到一个没有配对的 MouseUp（这是"配对"问题，与画面无关）；
  · `GestureHoldLimitMs = 8000` —— 但它现在只对**还在跟踪**的笔画生效（停手 8 秒 = 抬手丢了）。
- **代价**：按住不放时画面会先走完淡出（默认 100ms 后就没了），v1.7.11 那个诉求回到原点。
  用户是在知道这条历史的前提下重新选的。

### D15-04 轨迹两色模型退回上游（推翻 2026-12-04 晚的 T6）
- **决定**：`Begin` 铺 `NormalColor()`（PathColorNormal，出厂 #00000030 灰），
  `MarkRecognized()` 才换 `MainColor()`（PathColorRecognized，分键优先）。
- **理由**：上游 `A/T.cs:506` 的 `A_f3.A(gestureIntent != null ? c() : C())` 就是这个分工。
  T6 当时把起手挪到配置色，理由是"配置的颜色只闪一帧看不见" —— 而它只闪一帧，
  **正是因为**当时也只在结算那一拍才变色。现在识别到就换，长手势有一整段是配置色。
- **代价**：起手是 19% 的黑，白窗口上对比度低；这就是上游的观感，别再当 bug 修。

### D15-05 保留「未识别」提示（四项里唯一没退的）—— **已由 D17 推翻（v1.7.122）**
- **决定**：起手灰 → 没认出来还是灰 + 「未识别」250ms 后收起。上游是"同帧透明、一个字不留"。
- **理由**：用户 v1.7.17 明确要求过 —— v1.7.8 按上游删干净之后，他分不清"没认出来"和"根本没触发"。
  2026-12-08 的确认里他也选了保留。
- **代价**：未命中路径与上游不一致（多 250ms 的灰 + 三个字）。这是**唯一**一处主动保留的偏离，
  以后做对照表时别再当成"待修"。
- **⚠ 2026-12-09 作废**：用户改口"松手后手势没立刻消失"，要求与上游一致。
  见 D17 —— 现在未命中是**同帧清空**（`UnrecognizedHoldMs = 0`）。
  上面那段"唯一主动保留的偏离"的说法也不再成立（剩下的只有 `LabelHoldMs` 下限）。

### D15-06 删掉 `HitLabelLingerMs` 这个死常量
- **决定**：删 `GestureService.HitLabelLingerMs = 250`；自检改成断言 `FadeOutTiming` 四格
  + 真建一个覆盖层问一次 `FadeOutLabel()` 的返回值。
- **理由**：它从来没被 `SettleOverlay` 读过（那条路走 `HideOverlayFading` → `HoldOverlay(600)`），
  而自检一直在给它打包票。结果是"真实行为（100/1）一条断言没有，没人用的数字倒有断言"。
- **代价**：自检少 1 条、多 10 条（四格 + 实例返回值）。


## D16 「识别之后换色」补上真正的接线（v1.7.113，2026-12-08）

用户报：「如果未识别的是灰色，那么识别之后呢？识别之后颜色会更改，但是现在识别之后的颜色
没有做更改，在上游是有这个逻辑的。」

v1.7.112 把起手改回灰（D15-04），却漏了另一半：换色的调用点只剩 `SettleOverlay` 那一处，
而它紧接着 `keepTrail:false` 把轨迹同帧清空 —— 于是**颜色一次都没变过**：起手灰、收笔还是灰，
屏上唯一的变化是名称框底色。这一版补的就是这条接线。

### D16-01 换色回到「预览」阶段，而且两个方向都换
- **决定**：`ApplyPreviewTitle` 里恢复 `MarkRecognized()`；标题消失（继续画到不像了）时
  调 `MarkUnrecognized()` 退回灰。决策抽成纯函数 `ClassifyPreviewTitle`（Ignore / Show / RevertToPending），
  落地抽成 `ApplyPreviewStep`，自检能直接喂真覆盖层断言颜色。
- **理由**：上游 `A/T.cs:506` 是 `A_f.A_f3.A(gestureIntent != null ? c() : C())`，
  它在**每一次识别事件**里跑（`A/m.cs` 的 `A_f5?.Invoke((gestureIntent3, value2, false))`
  就在识别主循环里），不是结算时跑一次。意图来了换 `c()`、没了退回 `C()`。
- **代价**：认出来的那一刻会有一次颜色跳变。因为引擎是尺度无关的，简单手势画到
  30~60px 就可能过阈值 —— 换色因此来得比较早。这是上游的观感，不是 bug。
  真嫌早该调 `WgThreshold`（0.05），不该动配色逻辑。

### D16-02 订正 2026-12-04 那条删掉换色的理由（前提是错的）
- 原注释写「`PickStroke` 只要够 MinMove（30px）就一定给出**最像的那一条**」。
- **实测不成立**：`GestureEngine.Match` 有两道闸 —— 距离必须 ≤ 阈值
  （`bestDistance > threshold` 直接 `return (null, 1)`），且与次佳的差距要超过
  `WgTieMargin`（两条都像也不给结论）。所以"预览出名字" ⟺ "真的认出来了"，
  与上游的意图判定是同一套刻度。原注释把 `PickStroke` 的兜底（只有通配 `*` 才无脑命中）
  当成了普遍行为。
- **后果**：这行删掉之后 v1.7.98~v1.7.112 一直靠"起手铺配置色"（T6）或"全程灰"来回避，
  两版都没真正对齐上游。现在按上游改回来。

### D16-03 「名字显不显示」不再影响「认没认出来」
- **决定**：`showName = ShowGestureName && !gesture.HideLabel`，只挡名称框；换色照常。
- **理由**：上游换色那一行在 `if (A_f.D() && ...)` **外面**，关掉名称照样换色；
  名字受「显示手势名称」和手势自己的「不显示名称」两道闸。此前我们只在 `SettleOverlay`
  里认这两道闸，画的过程中无论设置如何都会弹名字 —— 顺手补掉。
- **代价**：关掉「显示手势名称」的用户，画的过程中不再看到名字（本来也不该看到）。

## D17 「未识别」同帧清空，D15-05 作废（v1.7.122，2026-12-09）

用户报：「手势在鼠标按键松开后未能立即消失」，并要求"顺带确认上游在没对齐时是不是也立刻消失"。

### D17-01 上游对「没认出来」也是同帧清空（两条证据互锁）
- **证据一**：抬起回调 `A/T.cs:492-496` 里唯一的两句是
  `A_f.A_f3.D();`（清轨迹容器，`B/x.cs:99-102` 的 `D()` 就是 `B().E()` 整条清空）
  + `A_f.e();`（停名称停留计时器）。它**在识别判断之外**，不看 `gestureIntent` 是不是 null。
- **证据二**：同处 `:509-514`，未识别时 `A_f.a((double)(!((gestureIntent == null) | flag3) ? 1 : 0))`
  → 传 0；紧接着 `A_f.A_f4.LabelText = gestureIntent?.Name.Value` → 写 null。**连字都不写。**
- **结论**：上游没有"变灰"这一帧，也没有"未识别"这三个字，更没有 250ms 的停留。
  屏幕上什么都不留是它的**唯一**行为。
- **旁证**：`A/T.cs:497-527` 的立即执行分支只调 `A_f.e()`（收名称），`A_f3.D()` 不在这里 ——
  再次说明"清轨迹"只有抬起那一处，是"松手即消失"的硬保证。

### D17-02 改法：一个常量归零，一条 IL 断言上锁
- `UnrecognizedHoldMs`（0）取代 `UnrecognizedFlashMs = 250` 与 `UnrecognizedHoldMs(opts)`；
  `Finish` 的未命中分支 `ShowUnrecognized → ShowGrayFlash → HideOverlay(250)`
  改成单句 `HideOverlay(UnrecognizedHoldMs)`。
- **「变灰 + 一句话」这套笔没删**：8 秒超时（`ShowHoldTimeout`）还在用，那是本项目独有的增量，
  上游根本没有超时概念，所以它不受这次改动影响（`HoldTimeoutLingerMs = 600` 保留）。
- **多加一道闸**：只钉常量挡不住"绕开常量直接调 `ShowGrayFlash`"，所以自检里补了一条
  IL 令牌断言 —— `Finish` 的方法体里**不许出现** `ShowGrayFlash` 的调用令牌。
- **代价**：屏幕上再也分不清"没认出来"和"根本没触发"。区分能力退回日志
  （`CoreLog.Info` 的偏差 + `GestureTrace.Write` 的未命中明细 + `GestureEngine.Explain` 的原因串），
  每次未命中的偏差、笔画长度、点数都照旧记。

### D17-03 顺手记下的第二处差异：我们比上游**早**收轨迹
- 上游立即执行时只结算**名称框**，轨迹仍要等抬起（`A_f3.D()` 只在 `:492-496`）。
- 我们是识别到就 `SettleOverlay(keepTrail:false)`，连轨迹一起收 —— 用户按着键也看不到残线。
- **不回退**：这与"松手即消失"同向（都是更干净），且不会造成二次触发或状态错位。
  `docs/GESTURE-WG2-PARITY.md` 第六节那行标 ⚠️ 记着，别再当"待修"。

## D18 角落三条面一起补完 + 轨迹留到抬起（v1.7.123，2026-12-09）

用户：「这部分还是要跟上游对齐」——把 D17-03 那处标了 ⚠️ 的（我们比上游早收轨迹）
和 `docs/GESTURE-WG2-PARITY.md` 第七节剩下的两条一起做。

### D18-01 清轨迹的时机只有一个：抬起
- **上游**：`A/T.cs:492-496` 的 `A_f3.D()` 是**唯一**清轨迹的地方；识别到意图时
  （`:497-527`）只结算名称框。
- **决定**：`SettleOverlay` 的 `keepTrail = immediate`；抬起那一拍 `ClearTrailAtUp` 清。
  松手执行那条路（`Finish`）本来就在抬起这一拍，不动。
- **代价**：立即执行后线会一直留到松手（这正是上游的观感）。兜底靠 8 秒看门狗 ——
  抬起丢了不能让线永远挂着。

### D18-02 落下时借用刚落脚的角（`A/K.cs:314-321`）
- **决定**：`BorrowCorner` + 纯判据 `BorrowedCornerVerdict`，窗口 100ms，**不看距离**（与上游同）。
  借来的角进候选，同时当起手约束（`_startZoneOverride`）。
- **理由**：没有它，"从角上滑出去再按回来"会另起一笔，角落手势永远不响。
- **代价**：按下那一刻的候选里会混进一个"你刚才离开的角"，与此刻位置无关 ——
  这是上游的行为，100ms 之外不借。

### D18-03 沿边再走一步（`B/E.cs:115-134` + `A/K.cs:514-537`）
- **决定**：`SampleEdgeZone` 在"状态没变"时判沿边 20px；>250ms 时 `ResetStrokeToCornerLocked`
  把识别路径退回角步。
- **理由**：上游靠这两条让"贴边慢蹭"不算画笔画、角落手势仍然挂着。
- **代价/边界**：只退识别路径，**绝不清屏幕**（v1.7.17 的教训）。单笔角落手势在 v1.7.120
  里离开角就结算，走不到这里 —— 真正吃这条的是多步角落手势，与上游 `A_f12 == j.A` 同构。

### D18-04 「离开角时刻」的取样顺序
- 原来记在 `if (!allowFire) return;` 之后：滚轮那条路只读位置不触发，但它照样会推进
  边角状态，滚一下正好盖住"离开角"那一拍 → 借用记不到（现场表现"偶尔不借"）。
  现在提到 `allowFire` 之前，无条件记。

## D19 作用域排序按 Level、补点补三条判据（v1.7.124，2026-12-09）

用户：「能做的跟上游一致吗？」——第七节最后两条。结论：排序那条**能且值得**，
补点那条**能但只该抄一半**（抄了会退化）。

### D19-01 排序判据换成 `A/m.cs:496-533`，不再用 0.02 容差
- **上游**：每档取最优（`:501-505`）→ 按 Level 升序（`:100` 的 `A_f2`）→
  `num2 < tuple.score || min(模板距离, |Δscore|) < 0.01` 才换（`:521-525`，`C() = 0.01`）。
- **我们以前**：`d <= best + 0.02` —— 没有"两条模板之间像不像"这半个维度。
- **决定的依据**：刻度是同一把（上游 `b() = 0.05`，我们的 `WgThreshold` 默认 0.05，
  同一套 WG 引擎），所以 0.01 可以原样搬，不需要换算。
- **代价**：判定更"硬"—— 高作用域那条只要形状和最优差 0.01 以上，就不再靠档位赢。
  这正是上游的取舍：同形的走档位，不同形的走分数。

### D19-02 作用域补到四档：桌面 / 任务栏（`a.s`，Level 10000）
- **界面早就有**（「特殊目标」里的任务栏/桌面两栏，`GestureTarget.DesktopId/TaskbarId`），
  **运行期从来没认过**：`AppMatches` 只比 exe，`special:*` 永远匹配不上 → 导进来的条目是死的。
- **决定**：`ScopeRank` 加第 3 档；`AppMatches` 认 `special:desktop|taskbar`；
  `_specialDesktop/_specialTaskbar` 在按下那一拍定死（与 `_appPath` 同理由）。
- **必须贯穿所有"吞不吞"的闸**：`Candidates` / `PickStroke` / `PickSteps` / `PickEdge` /
  `MatchImmediate` / `TapMatches` / `TapChordMatches` / `TapCandidate` / 滚轮三条 / 热角。
  漏一条的表现都一样：闸门看不见手势 → 按下不吞 → 系统照常收到点击 → 手势永远不响，
  而设置页里它明明在。
- **认不出的 `special:*` 一律不匹配**：宁可这条不生效，也不要它悄悄变成第二个全局层。

### D19-03 补点抄三条、不抄两条
- **抄**（`A/D.cs:169-186`）：`dwExtraInfo == 0`（注入的移动不算用户画的）、
  一次 64 条、**锚点匹配**（先找"当前这一跳"在缓冲里的位置，只收比它更老的）。
  第三条最要紧：以前默认"缓冲第 0 个就是当前点"，系统多推一两个点时会把**未来**的点
  当成"这一跳之间"的点塞进轨迹，形状被拧一下 —— 这是"偶尔一笔认不出"的来源之一。
- **不抄**：① 触发条件（上游只在起笔那一跳问；我们有 2048 点采样环，起笔本来就不缺点，
  照抄等于对"一笔中间的合并跳"完全不补）；② 32px 栅格（引擎按弧长积分算 `(s, θ)`，
  32px 会把快甩的弧度拉直 —— 那正是 v1.7.118 之前"画快了时灵时不灵"的成因）。
- **代价**：与上游仍有这两处差异，写进 `docs/GESTURE-WG2-PARITY.md` 第七节（标"有意不跟"）。

### D19-04 取点逻辑抽成纯函数
- `SelectBackfill(buf, n, px, py, x, y, cap)`：改的是"收哪些点"，而这段以前只有真鼠标
  才能试出来（"注入的点被收进来"和"未来点被收进来"两种错都是偶发的）。
  抽出来之后自检能直接摆缓冲：锚点缺失、注入点、偏离直线、重合点、上限截断，逐条钉住。

## D20 导入侧补上特殊目标（v1.7.125，2026-12-09）

v1.7.124 只做了**运行期**认 `special:*`。收尾时发现导入侧只读 `General` + `Apps`，
于是这一层在界面上永远空着 —— 功能"做了但对导入用户等于没做"。本版补齐。

### D20-01 `Specials` 用与运行期同一个标识
- **依据**：WG2 设置根四个集合（`A/Q.cs:190-231`），`Specials` 元素是 `a.s`（Level 10000），
  具体只有 `WinDesktopTarget` / `WinTaskbarTarget`；序列化类型 id 就是类名
  （`[SerializationTypeId("WinDesktopTarget", null)]`）。
- **落盘**：`AppPath = special:desktop|taskbar` —— 与 `AppMatches`（运行期）、
  `ScopeTitle`（界面）、`ScopeRank=3`（排序）同一个字符串，不再造第二套表示。
- **理由**：三处各写一套字符串是这类"看着有、按了没反应"缺陷的常见来源。

### D20-02 `$type` 按子串认，不按全等
- **理由**：短名绑定时可能带上程序集前缀。全等写法一旦失配，整层**静默**消失 ——
  正是本版要修的那个状态，用同一个脆法去修它没有意义。
- **代价**：理论上会把名字里含 `Desktop` 的其他类型也吃掉。这个集合目前只有两个类，
  且认错的表现是"多导进几条桌面手势"，不是"到处乱触发"，风险可接受。

### D20-03 认不出的特殊目标整块跳过，绝不降级为全局
- **理由**：降级 = 「只在桌面上生效」放大成「在任何地方都生效」。用户会看到"莫名其妙
  到处乱触发"，比少几条难查得多。
- **实现**：`skipped += IntentCount(special)` —— 跳过数要算准，否则报告显示"跳过 0 条"
  而条目没了，用户无从判断是配置没写还是被吞了。

### D20-04 报告里的作用域要说人话
- `GestureIdentity.ScopeText` 统一：全局 / 桌面 / 任务栏 / exe 文件名。
  `special:desktop` 是内部标识，不该出现在用户看的导入报告里。
- 顺带补 `tap` 的描述：v1.7.120 起有这族触发，但报告里只剩一个 `tap`，
  看不出是"贴边 + 中键"还是"右键 + 左键"。

### D20-05 仍然不导的两处（已知缺口，别当成 bug 反复查）
- `Groups`（分组级手势，Level 100）：运行期认 `group:*`，导入侧只读 `Apps`。
  **已由 v1.7.126 的 D21 补齐**（要同时把 `Children` 的 Guid 还原成 exe 路径并建成 `GestureTarget`，
  确认属于另一件事，所以当时没并进 v1.7.125）。
- 各目标的 `Triggers`（「允许的触发方式」三态）：导入侧从来没搬过。**仍未做**。

## D21 导入侧补上分组层（v1.7.126，2026-12-10）

分组不是"给组另存一份手势"，是"一组程序共用一套手势"。WG2 把成员记成
`RxSet<Guid> Children`（`A/R.cs:78-110`），只存 Id，所以导入必须落成**手势 + 目标**两半。

### D21-01 Guid 先归一化再当键
- `{6f1c…}` / `6f1c…` / 无连字符三种写法在 JSON 里都出现过。原样当键的后果是
  `Children` 明明指着某个 App 却"查不到"，整组白导。落盘统一成 `group:` + `ToString("D")`
  （小写带连字符）：同一次备份换个写法重导，必须落到同一个作用域 Id。
- 解析不了才退回"去空白原文" —— 至少同一种写法两次导入能对上。

### D21-02 `Members` 为空 → 整块跳过，绝不建空目标、绝不降级为全局
- **依据**：运行期 `GestureService.AppMatches` 的 `group:` 分支是
  `if (group?.Members == null || group.Members.Count == 0) return false;` ——
  空成员**恒 false**。导进来只是让用户以为"配了却不生效"。
- 降级为全局的后果是「只在这组程序里生效」变成「到处乱响」，比少几条难查得多（同 D20-03）。
- 查不到的 `Children` 丢掉是照 WG2 自己的做法（`Q.cs:259-277` 清孤儿）。

### D21-03 目标幂等，且不冲掉用户改过的名字
- 同一个 `group:<guid>` 只该有一条 `GestureTarget`；备份连着导两次不能长出一条新的。
- 已存在时**只补缺失成员**：分组名是用户可能在设置页改过的东西，绝不拿文件里的旧名盖回去。
- 走 `GestureOptions.Targets2()` 加目标（`TargetList ??= new()` + 默认目标补齐），
  不直接往集合里塞。

### D21-04 分组名从 `TargetList` 查，不做全局注册表
- `GestureIdentity.ScopeText` 加可选第二参数 `IEnumerable<GestureTarget>? targets = null`：
  分组名只存在于 `GestureTarget.Name`，而 `ScopeText` 是纯函数、拿不到设置。
- 不做全局静态状态：那会让日志路径和设置加载顺序耦合。代价是拿不到名字时印「分组」—— 可接受。

## D22 窗口描述的缓存：类名 + 标题当指纹（v1.7.126，2026-12-10）

### D22-01 这是产品缺陷，不是自检问题
- **现场**：`skip=黑名单 class=Static`，同一行 `at=…（就是我）`。按出厂黑名单 `#32770`
  匹配不上 `STATIC`，这个组合按配置不可能出现。
- **真因**：`AppRules.Describe` 按 hwnd 缓存 `(进程名, 类名)`，而 Windows **回收句柄** ——
  先前的 `#32770` 对话框销毁后句柄被复用，缓存仍答旧类名，黑名单 `|#32770`（左边空 = 任何进程）
  当场命中 → `BeginDrag` 拒绝起手。
- **用户侧形态**：「这扇窗明明该能拖，却怎么都拖不动」，**攒够 256 条缓存自己好**。
  这种"过一会儿自己好"的毛病最难被报上来，也最容易被误判成"用户不会用"。

### D22-02 指纹用便宜的那两个，保贵的那个被缓存
- 命中缓存前先比 `ClassName` + `Title`（`GetClassNameW` / `GetWindowTextW`，本进程就能做，
  不跨进程发消息）；指纹不一致才重查 `Process.GetProcessById`（贵）。
- 已知残留：指纹**不保证唯一** —— 同 class + 同标题（尤其空标题）之间复用句柄仍可能串味；
  标题常变的窗口每次 mousedown 多一次 `ProcessNameOf`。两条都写进 CHANGELOG 的"已知残留"。

### D22-03 诊断要打出命中的那条规则原文
- 新增 `AppRules.BlacklistHit(cfg, hwnd)`，判据与 `IsBlacklisted` **逐字一致**（同一套
  `Rows` / `Wildcard` / `StripExe`），返回规则原文。两套判据是这类缺陷的温床，所以只抽读取、不抽判断。
- `_beginSkip` 在 `OnMouse` **入口**清一次：不走 `BeginDrag` 的路径（没配动作、配置为 null、
  事件不是按下、被别的分支吞掉）会留着上一轮旧值，把排查引到错误分支上。

### D22-04 环境闸门：多给一次机会，拿不回来就判红
- 闸门判据是 `WindowFromPoint(x,y) == 自己的 hwnd`，与产品 `BeginDrag` 同一个采样；
  不归自己时产品按设计本来就不接管 —— 所以它掩盖不了"起手逻辑坏了"，能掩盖的只有环境与覆盖面。
- `Skip` 单独发是**不够**的：一次跳过会让这一组后面几十条断言（缩放 / 吸附 / Esc / 最大化 /
  挤光标）本次一条不跑，报告只是通过数少一截、末尾一句"按设计跳过 N 项"，**门不会响**。
- **"跳过预算"这个设计是错的，别重新发明**：5 道闸门全在 `TestHoldDragLive` 一个方法里，
  每处失败都 `return` 出方法 → 计数取值域只有 `{0,1}`，`== 4` 是**死代码**。
  故障注入实测代价：`通过 188 项，失败 0 项，按设计跳过 1 项`、`exit=0` —— 一次跳过静默吃掉
  **54 条**断言。想让它可达就得把方法拆成 5 段（条数基线随之推翻），收尾阶段不值得。
- 现行口径：三次置顶失败后做**一次强恢复**（`AttachThreadInput` + `SetForegroundWindow` +
  等 500ms + 再顶一轮）；仍拿不回来 → `Skip`（说明"这一组剩下的断言不判"与占住像素的窗口）
  **+ `Check(false)`**（"本轮结果不可信"）。
- 定性一句话：**宁可偶发一红，不可静默丢掉几十条断言**。抓点都拿不回来，说明这一轮环境不可信，
  结论本来就不该算数 —— 这时绿是错的，红才是对的。
- **刻意接受的代价**：一扇置顶的 Chrome 压在抓点上时（`Chrome_RenderWidgetHostHWND`），
  强恢复也拿不回来 → 直接红。以前是 `Skip`。之所以不再尝试"分清环境与缺陷"：
  判 `at` 是否属于本进程会漏掉"靶窗被设成不可命中"（那时 `WindowFromPoint` 返回的是它背后的外来窗）；
  按 class/title 建豁免名单等于把 Chrome 写进白名单。只剩"拿不回抓点 ⇒ 本轮覆盖无效 ⇒ 红"这条绕不过去。
  误红成本 = 一次重跑，假绿成本 = 54 条断言永久静默消失。
- **强恢复有效**已实测：堵死前两道成功出口逼它走强恢复，日志出现
  `[观测] 强恢复（前台 + 置顶）后拿回来了` —— 不是死代码。
- **已知风险（不修）**：闸门触发时 `SetForegroundWindow` 会把自检窗拿到前台。绿路径一次都不跑；
  一旦真触发，这一组后续断言本次不判，下一组启动时的"前台是谁"可能与之前不同。
- 强恢复**不模拟按键**：不走 `DialogFocusLadder.TryTakeKeyboard`（它会"模拟一次 Alt"、
  可能装键盘钩子），自检里注入合成输入会污染真实键盘状态。
- **抢到前台，用完要还**：强恢复把自检窗设成前台之后，必须把原来的前台窗口还回去，
  否则一次层叠会连带污染后面那些依赖"前台是不是自己"的用例（`SelfTest.ElevatedPick` /
  `SelfTest.Ui` 的环境分支），方向与"宁可一红不可假绿"相反。
- **还原点不放 `finally`**：`finally` 会在 `SetForegroundWindow(h)` 之后立刻撤掉激活，
  而第二轮的置顶复查还在后面，强恢复的意义被削。挂在强恢复这段的**两个出口**上
  （成功 `return true` 前、失败 `return false` 前）。原前台取不到（`== 0`，切到别的桌面）
  就不还原。还原成功/失败各打一行 `[观测]` —— **不可观测的代码等于没验证过**。
- **回归钉子必须留在闸门之前**：`AppRules` 那两条纯函数断言在 5 个 `GrabGate` 之前，
  闸门跳过整组时它们照样跑 —— 这是 (B) 的修复不会因环境问题失去覆盖的前提。
- **钉子的边界要写清**：`Describe(hwnd).ClassName == ClassNameOf(hwnd)` 修完之后**恒真**，
  它防的是"以后有人把 `Describe` 改回返回缓存旧值"，**没有**真的模拟"同一个 hwnd 换主人"
  （那要造句柄复用，塞不进常规自检）。别把这条断言当成 bug 的完整覆盖。

### D22-05 红指向谁，就是判断"环境 / 注入 / 产品"的第一手线索
- 闸门那条红的 detail 里写着 `at=… class=… title=…`，读它就能分流，不用猜：
  - `class=Static title=inputplus-holddrag-selftest` —— **我们自己的靶窗**，正常代码走不到
    （`WindowFromPoint == h` 就立刻成功返回），所以这种红只可能来自**故障注入**；
  - `Chrome_RenderWidgetHostHWND` / `TaskSwitcherWnd` / `#32770` 之类 —— 外来窗口压住抓点，
    是真层叠，关掉它重跑即可；
  - `at=(x,y)` 却没有任何窗口（class 为空）—— 靶窗根本不在那个位置，属于自检/产品一侧的问题。
- 这条判据成立的前提是"detail 里必须同时有 class 和 title"，所以两条 `Skip`/`Check` 的
  detail 都按同一格式拼，不许只写一句"跳过了"。

### D22-06（已被 D24 取代）标题不做指纹
- D22-02 留的两条残留（同 class + 同标题串味、标题常变每 mousedown 一次 `OpenProcess`）
  已在 v1.7.127 一起消掉：指纹改成 `(pid, 类名)`，标题移出缓存。见 **D24**。
- 留这一条是为了让"为什么当初用标题"可回溯：那时只想着"用两个便宜查询挡掉贵的那个"，
  没意识到**缓存里唯一的东西是进程名，而进程名是 pid 的函数** —— 钥匙本来就有现成的。

## D23 录键窗：无名字的键不许抢已定格的组合（v1.7.127，2026-12-10）

### D23-01 先把"是右键顶掉的"这条假设否掉
- 用户报的是「右键事件也不会顶掉组合键 → `ctrl+alt+vk0xFC`」，字面读像右键的锅。三处证据否掉它：
  1. `0xFC` 全源码 0 处出现（`*.cs` / `*.rs` / `*.md`）—— 不是我们造的；
  2. 鼠标键只走 `0x01`–`0x06`（`TryMouseButton` / `ReadMouse` 两个来源都只有这六个），
     而 `KeyCaptureWindow.HandleKey` 早就在鼠标分支把它们丢掉了；
  3. 历史日志里 `vk=0xFC mods=----` 出现 3 次，都在一次「片段展开 + 粘贴」之后约 90ms，
     `fg=notepad.exe` / `msedge.exe`。
- 所以「右键不顶掉组合键」那条断言**是对的、一直是绿的**。顶掉它的是系统送进来的**无名字键**
  （`0xE9`–`0xF5` 属 OEM 自定义区，厂商键 / 输入法 / 驱动都可能报）。

### D23-02 判据：三条件同时成立才判噪音，且只关"抢"这一件事
- `known == null` + `mods != None` + `CapturedCombo` 非空 → 记日志、提示、`return true` 吞掉。
- **不动** `CapturedCombo` / `CapturedMods` / `ConfirmButton.IsEnabled`：顺手禁用「确定绑定」
  是另一个 bug（用户会以为按钮坏了）。
- **单按未知键照旧定格 `vk0xXX`**：厂商键能绑是合法能力，`:630-633` 那段解释原文保留。
  理由是"真实厂商键用户多半是单按，而 `0xFC` 是在 Ctrl+Alt 按住时自己冒出来的"。
- 吞掉而不放行：放行等于把一颗前台也不认识的键丢给应用。

### D23-03 反向钉子比正向钉子更重要
- 只钉"无名字键不许顶掉组合"，最省事的作弊办法是**把未知键兜底整个删掉** —— 全绿，功能没了。
- 所以必须有第三条：松开修饰键后单独按无名字键**仍要录成 `vk0xFC`**。
  负对照实测：关掉闸 → 前两条红、第三条仍绿（正交）；删掉兜底 → 第三条红。

## D24 `Describe` 指纹改成 `(pid, 类名)`，标题移出缓存（v1.7.127，2026-12-10）

- **理由是可证明的，不是"试试看"**：缓存里唯一的东西是"进程名"，而进程名是 pid 的函数。
  所以 `pid 相同 + 类名相同 ⇒ 缓存值必然仍对`；pid 不同 ⇒ 必重查，跨进程串味从机制上关门。
- **类名仍要比**：同进程内 A 窗口句柄被同进程 B 窗口复用，pid 相同但类名可能不同。
- **标题从缓存里彻底删掉**（`Describe` 里那句 `TitleOf` 也删）：原来"标题常变的窗口每次
  mousedown 多一次 `OpenProcess`"，现在 0 次。`IsBlacklisted` / `BlacklistHit` 各自本来就会
  单独取标题，不受影响。
- 拆两层：`ProcessNameOf(nint)`（对外不变，内部 `PidOf` 一次）+ `ProcessNameOf(uint)`（干实事）；
  `Describe` 里 pid 已经取过，**不查第二遍句柄**。
- **残余（写进注释，不写满话）**：`pid` 被复用 + 同进程 + 同 class 仍可能串味，
  代价只是一次 `OpenProcess`。pid 复用是 OS 层的事，说"彻底消除"就是撒谎。
- **钉子的判法是计数式、不依赖计时**：改标题 → `ProcessNameQueries` 一次不涨 → 还原 → 仍不涨。
  负对照（`value.Pid == pid` 改 `true`，等于退回只看类名）→ 这条必红。
- `ProcessNameQueries` 留在产品类里（`internal`）：全仓只有 `SelfTest.HoldDrag` 读、不参与任何判断；
  改成反射挖缓存只会更脆。`Interlocked.Increment(ref int)` 理论可回绕 2^31，钉子只比差值，无影响。

## D25 自检公约补三条（v1.7.127，2026-12-10）

### D25-01 全量的验收线写"代码 +N"，不写绝对总数
- 本机全量 `8674`，代码面是 `8673`（`8669 + 4`）。多出来那 1 条是**环境数**：外接屏这次能读到
  DDC/CI，`亮度通道：不支持` 那条翻了分支，一换二。
- 拿绝对总数当验收线，会在"换台机器 / 插拔显示器 / 换驱动"时变成假红或假绿。**代码 +N 才是可比量。**
- 发现方式：QA 用断言名集合 `comm` 逐行比对新旧全量日志，把"新增/消失"逐条列出来 ——
  这条做法以后是标配，别只看末行的总数。

### D25-02 "跑道空"的定义是"没有自检实例"，不是"没有 InputPlus.exe"
- 用户自己那份 GUI 常驻（提权，`Stop-Process` / `taskkill` 一律拒绝访问，
  `CloseMainWindow()` 也 false，因为没有 `MainWindowHandle`）。它会占屏幕、持全局钩子。
- 所以跑道守卫按 PID 排除已知的用户实例，否则每段都要空等 240 秒。
- 但它**确实**会占像素：实测 `中键菜单：完整入口不崩` 那条的 `(4,4)` 从 `Desktop/Blank` 变成
  `Other/Occupied`。压到 `(200,150)` 就是一次白白重跑 —— 能退就退。

### D25-03 部署脚本的验证是"真跑到它自己的分支"，不是"能解析"
- `install-to-myself.ps1` 上一版因为 BOM 丢失被 PowerShell 5.1 按 ANSI 读，**整个解析不过**。
- 修好后把 `-InstallDir` 指到临时目录真执行：它跑到自己第 44 行、按设计拒绝
  （`InputPlus 还在跑，没能覆盖…`），且**中文输出渲染正常、没一个字乱码** ——
  编码、参数绑定、字符串输出整条链路都通了，这比 `[Parser]::ParseFile` 的 `Errors.Count=0` 硬一档。
- 备份/覆盖那两行由真实部署来证。**不许**为了"验证通过"去改 `-InstallDir` 指向真实安装位。

## D26 判据要分两层钉：真值表钉函数，调用点钉"有没有走它"（v1.7.128，2026-12-10）

### D26-01 背景：一条钉子的牙长错了方向
- v1.7.127 的钉子判「改标题前后 `ProcessNameQueries` 不涨」。但标题本来就不在指纹里 ⇒
  它钉的是「**标题不进指纹**」，钉不到「**pid 进指纹**」。
- 所以把 `&& value.Pid == pid` 注入成 `&& true`（等价「退回只看类名」）之后，
  `--only=TestHoldDrag` **243 条全绿**。那个 bug 能静默复活。
- 反证钉子不是空断言：把缓存整个关掉（`if (false && Cache.TryGetValue(…)`）→ `242/1`、
  `查询次数 5 → 6 → 7`。**钉子有牙，只是没咬在该咬的地方。**

### D26-02 定论：纯函数那一层不够，必须补调用点
- 抽 `CacheHit(cachedClass, cachedPid, nowClass, nowPid)` + 4 格真值表 —— 钉判据本体。
- 加 `SeedCacheForTest` + 3 条调用点 —— 钉 `Describe` 到底有没有走它。
- **理由是可证的**：把 `Describe` 的 `&& CacheHit(...)` 整段去掉，**4 格真值表照样全绿**，
  只有调用点那 2 条红。只上第一层，这个退化抓不到。
- 走调用点的三条方向相反：①塞假记录必须被采用（否则这一组变空断言）②pid 差 1 必须不认
  ③真值必须写回。②就是那个注入会打红的位置。

### D26-03 预登记红集，事后不许改口径
- 注入前把"该红哪几条"写下来：A（`cachedPid == nowPid → true`）= 3 条、B（去掉
  `&& CacheHit`）= 2 条。两个独立的人（工程 / QA）各自跑出同一组，`[FAIL]` 原文逐字一致，
  除这几条外零连带红。
- **第 3 条（写回真值）是第 2 条的结构性下游**（写回只发生在后者那次 `Describe` 里）：
  它红了不算耦合，但不红说明假记录会赖着不走 —— 两个不同缺陷共用一条链条。
- 以后凡"某条断言永不红"的怀疑，先问一句：**它有没有可区分的输入域？**
  这里 pid 那半的可区分输入是"缓存 pid ≠ 现查 pid"，而唯一的活 hwnd 的 pid 固定 ⇒
  只能手工塞一条记录。**造不出输入域的断言，等于没有。**

### D26-04 撤回过一个不成立的理由
- 我曾要求改用元组签名，理由是「扁平签名两个 `uint` 写反编译器不报，真值表抓不住」。
- **这条推理错在漏了一步**：`CacheHit` 只做相等比较，而相等对称 ——
  `cachedPid == nowPid` 与 `nowPid == cachedPid` 结果恒等。写反了**产品行为一模一样**。
  防它没有价值，反而要重跑一轮。
- 对称论证覆盖不到的是"同一个参数传两次"这类笔误，而那类由调用点第 2 条兜住
  （`pid+1` 会把"pid 没参与比较"直接照出来）。
- **教训：先问"这个缺陷有没有可观测差异"，再问"要不要加防御"。** 没有差异的防御是噪音。

## D27 跑道公约：四件"绿得假"的成因（v1.7.128，2026-12-10）

> 这一节补 D25。**这四条每一条都在同一天制造过一份看起来全绿、实际无效的数据。**

### D27-01 `--only=` 必须配 `--selftest`
- 只给 `--only=TestHoldDrag` 会按普通启动走，撞上托盘 GUI 的单实例锁 →
  **1.5 秒静默退出、`exit=0`、零日志**，读到的是上一个目录。
- 识别信号：用时 0–2 秒，或行数不是该子集应有的（`TestHoldDrag` 261、`TestAuditFindings` 278）。

### D27-02 `& $exe` 对 WinExe 不等待
- 实测 `elapsed_sec=0.01`、`$LASTEXITCODE` **为空**、新实例还在跑。
- 一律 `Start-Process -Wait -PassThru` 取 `ExitCode`，或 bash 直接起。

### D27-03 `-t:Rebuild` 带 Clean 语义，会伤到别人的进程
- 它先删输出目录再重编。实测 `TinyPinyin.dll` 被删后按**源文件时间戳**（2020-12-30）拷回，
  那 19 秒里另一份正在跑的全量走到 `TestFavorites` 懒加载 → `FileNotFoundException`、`exit=1`。
- **文件在 ≠ 不会 `FileNotFound`，取决于加载那一刻在不在。**
- 有实例在跑时只许增量 `dotnet build`。
- 更狠的一条：**这类假绿发生在别人的进程里**，自己那份日志从头到尾没异常。
  所以「起跑前核 `tasklist`」只防一半，另一半必须是**发通告 + 对方真的等**，
  且通告要发给**所有**可能动这棵树的人 —— 发一半等于没发。

### D27-04 pin 产物哈希只对"拷贝来的产物"成立
- Debug 产物把源码路径嵌进去了：同一份源码在 `%TEMP%` 副本重建是 `2848ec39`，
  工作区是 `2b76cd98`。
- 所以注入实验的前后一致性用**源码 md5** 比，别拿重建 dll 的哈希判"用错版本"。

### D27-05 子集绿 ≠ 全量绿
- 报数必须带范围前缀：`[全量] N/M` 与 `[子集 TestHoldDrag] 250/0` 分开写。
- **没走到 `TestFavorites` 的跑不许用"全量"这个词。** `TestHoldDrag` 绿 100 遍也走不到
  `SelfTest.Favorites.cs:43`，而 `TinyPinyin` 的懒加载就在那儿：那天 5 份子集全绿，
  全量一跑就崩在它上面。
- 发布形态（单文件自解压）与 Debug 是两个口径：单文件**不读 `bin\Debug`**，所以它免疫
  D27-03 那个窗口，但它绿了也**不能证明 Debug 树**。报"全量通过"必须写明形态 + 指纹。

## D28 单目标 TFM：撤掉 net7.0-windows（推翻第一节的多目标写法，2026-12-12）

- **决定**：`src/InputPlus/InputPlus.csproj` 只保留 `net10.0-windows`，不再多目标。
- **理由**：Rust 侧 tantivy 要求 1.91+ 工具链，Win7 线无法链接索引内核
  （BUILD.md 已写「Win7/Win10 与 x86 的形态已经删除」）。留一条编不过的目标
  只会让 `-f net7.0-windows` 这类命令、文档、注释一起漂移。
- **影响**：`dotnet build -f net7.0-windows` 现在报 NETSDK1005（assets 里没有该目标）。
  第一节的技术栈描述保留作历史记录，不再作为现状依据。

## D29 许可证整体改 GPLv3（2026-12-12）

- **决定**：仓库根目录 `LICENSE` 由 GPLv2 正文（338 行 / 18,383 B）换成 **GPLv3 全文**（674 行，
  文本取自 GNU 官方发布的 GPLv3，与本机 `AltSnap-main\License.txt` 逐字节一致）；
  `README.md:1303`、`README.en.md:740`、`THIRD-PARTY-NOTICES.md:39-49`、`DELIVERY.md:16` 四处表述同步；
  `upstream/` 两份副本（`LICENSE` / `license`）**保持原样**，不做任何再许可。
- **理由**：
  ① HoldDrag 里源自 AltSnap/AltDrag 的移植代码是 **GPLv3（or later）**，而 GPLv2-only 与 GPLv3 按 FSF
     的解释不能组合再分发 —— 旧状态等于拿 v2 正文去发布含 v3 代码的仓库。
  ② README 原先写"上游 Capslock+ 采用 GPL-3.0"，这是**事实错误**。实测三条依据：
     `upstream/LICENSE` 与 `upstream/license` 两份均为 18,383 B / 338 行、内容完全相同、首行
     `Version 2, June 1991`；GitHub API 对 `wo52616111/capslock-plus` 的判定为 `license.spdx_id = GPL-2.0`
     （`pushed_at` 2026-05-30，仍在维护）；`upstream/README*` 里 `GPL|General Public License|许可证`
     零命中 ⇒ 没有 "or later" 声明 ⇒ v2-only。
  ③ 仓库所有者已明确决定：**现在就换成 GPLv3，不去取得上游授权**。
- **已知风险**：上游是 **GPL-2.0-only**，本项目自认其衍生作品。本次换证**未取得上游书面许可**；
  若上游主张，只有两条路：取得书面授权，或移除全部源自 CapsLock+ 的表达（等同放弃这个项目）。
- **备选与放弃**：
  · 保留 GPLv2 —— 需移除 HoldDrag 中源自 AltSnap 的部分，功能损失不可接受，放弃；
  · GPLv2-or-later —— 我方无权代上游加 `or later`（上游文件里没有这句，加了就是替他人授权），放弃。
- **影响**：`upstream/` 仍是 GPLv2 正文，与仓根 `LICENSE` 版本不同，这是**有意的** —— 那份是上游自己的
  许可，不是本仓库的许可。`LICENSE` 由 338 行变 674 行，`git ls-files --eol` 仍是 `i/lf w/crlf`（工作区 CRLF、无 BOM）。
