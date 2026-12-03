# Input Plus 产品体验审查（UI / 交互 / 信息架构）

- 审查人：许清楚（产品经理）
- 日期：2026-12-03
- 代码基线：`D:\Local AI\git\Input-Plus源代码`，v1.5.8.2 / 1.7.87（`dist/1.7.87`）
- 方法：只读审查。静态阅读 56 个 XAML、`UI/Views` 16 个视图、`UI/Windows` 32 个窗口的 XAML + code-behind，配合 `grep` 全量计数与脚本比对（翻译覆盖率、术语变体、长度膨胀）；**未运行 `InputPlus.exe`**，未修改任何产品源码。
- 与前序审查的关系：`docs/UI-CONSISTENCY-AUDIT-2026-12-03.md` 已记录的 23 处（焦点可视化、字号 20 种、图标字体 74 处、四种蓝、圆角/阴影档位、Qbar/搜索面板三名称等）**本文不重复罗列**，只在第十一节核验"是否仍存在"。本文只写它**没覆盖**的部分：上手路径、信息架构、发现性、交互语义、可访问性余项、反馈与等待、英文质量、文档债、产品机会。

---

## 零、结论摘要

按「用户影响面 × 修复成本」排序。影响面 = 会踩到的用户比例 × 踩到后的后果严重度。

| # | 优先级 | 问题 | 影响面 | 修复成本 | 一句话 |
|---|---|---|---|---|---|
| UX-01 | **P0** | 内置 52 条手势**默认全开且全局生效**（41 条绑右键），首次上手引导一个字都没提 | 几乎 100% 新用户；后果 = 误触发复制/粘贴/Ctrl+W 关标签，或强杀未保存文档 | S（改默认值）/ M（加安全模式） | 装完第一次右键拖动就被"执行了一个动作"，这是卸载第一理由 |
| UX-02 | **P0** | 引导页「跳过」和 Esc **不是跳过，是接受默认值并落盘**（含"开机自启=开"） | 所有想先看看的用户；后果 = 不知情下写入开机启动项 | S | "取消"变成了"同意" |
| UX-23 | **P0** | 英文界面残留 **≥640 处中文**：XAML 245 条 + C# `Loc.T` 254 条缺译 + 硬编码 86 处 + 52 条手势名 + 文件对话框浮层 10 处 | 100% 英文用户，且分布在本产品最常看到的表面（保存对话框浮条、Qbar 设置页、索引进度条、手势浮标） | M（补译） | 英文版不是"翻得不好"，是"没翻" |
| UX-24 | **P0** | 自检只校验"英文包里没有汉字"，**不校验"界面用到的键是否都有译文"**，所以这 640 条永远发现不了 | 影响所有后续版本；后果 = 缺失只增不减 | S | 缺一道护栏，等于没有质量门 |
| UX-05 | **P0** | 「文件对话框浮层」是独立功能（默认开、Ctrl+Alt+F、每个保存对话框都出现），设置却埋在「Qbar 面板」页第 1050 行，导航里没有入口 | 所有用保存对话框的人都会看到它，但找不到怎么关 | S（加导航项）/ M（拆页） | 最常被看见的功能，最找不到设置 |
| UX-08 | **P0** | 同一个功能又新增 3 组别名：**别名替换 / 文本片段 / 热字串**；**文件对话框浮层 / 浮条 / 文件搜索** | 所有用户；新手以为这是两个功能 | S | 已记录的 P0 是"Qbar 三名"，这次又多三组 |
| UX-03 | **P1** | 首次上手 5 步、其中 2 步在程序外（装 .NET 10 运行时、UAC）；**没有运行时双击零反应、零提示** | 所有没装运行时的新用户 | M | 第一条门槛在程序之外，且失败无解释 |
| UX-04 | **P1** | 引导第 3 步「试一下」是静态文字，**不验证按键是否真的生效**；钩子失效只有日志和侧栏小字 | 钩子被安全软件拦下的用户 | S | 引导讲完了，但从没确认过"它现在能用" |
| UX-06 | **P1** | 6 个搜索入口，回车行为各不相同（执行 / 跳转 / 绑定 / 过滤 / 填框）；帮助页自己写成"四个搜索框" | 所有用户；后果 = 只用记住的那一个 | M | 搜索框长得一样，结果完全不同 |
| UX-07 | **P1** | 16 个视图 / 15 个导航项**按模块排**，不按用户意图；「触发键与层」（自述"理解全部快捷键的钥匙"）排第 7；「设置」页混装外观/按键行为/数据维护 | 所有需要找设置的用户 | M | 找得到功能的人只有作者 |
| UX-09 | **P1** | 「按键映射」页会**自动把窗口撑大**，离开再缩回；键帽文字 6.5/8.5 DIP 且外层 Viewbox 无缩放下限 | 1366 笔记本 + 125% 缩放用户；有效字号可低到 4–6 DIP | M | 最核心的页面，字最小、窗口还会自己跳 |
| UX-10 | **P1** | 「重新加载配置」的副作用没告知（**会顺手解除"暂停"**）；「清空统计」**无确认** | 想排障的用户；后果 = 以为暂停还在 / 统计找不回 | S | 与全产品"破坏性操作必确认"的纪律自相矛盾 |
| UX-16 | **P2** | 同步（测试/上传）**按钮不变忙**，连点会看到"已有同步在进行"的报错；且**无进度**（并发本身有 `SemaphoreSlim` 保护，不会真发两份） | 用 WebDAV 的用户；后果 = 误以为出错 / 不知道还要等多久 | S | 索引有进度条、更新有进度条，只有同步没有 |
| UX-17 | **P1** | 索引进度条 4 条中文硬编码（`IndexProgressToast.cs:43-48`），英文用户在最需要理解的时刻看到中文 | 英文用户 + 首次建索引（几分钟） | S | 唯一"会停留几分钟"的提示没翻译 |
| UX-13 | **P1** | `AutomationProperties` 在核心页几乎为零（**KeysView 1 处、QbarWindow 0 处**），而次要页有 8–10 处 | 屏幕阅读器用户；核心功能不可用 | M | 键盘工具却是无障碍洼地 |
| UX-14 | **P1** | 高对比度模式完全不响应（74 个画刷全自绘，`SystemColors` 用量 0） | 低视力用户 | L | 需要高对比度的人恰好看不清这个工具 |
| UX-22 | **P1** | README 1304 行 / 109 KB / 22 节 / 无目录 / 单行最长 943 字符；英文版**缺「平滑滚动」「按住拖拽」两整节** | 所有新用户与英文用户 | M | 从"说明书"退化成"变更史" |
| UX-11 | **P2** | Esc 语义三种实现并存（窗口内 / 全局钩子吞 / 魔法数字 13），且引导页 Esc 会写配置 | 全部用户（低频但困惑） | S | 同一个键，三种身份 |
| UX-21 | **P2** | Toast 单槽覆盖：失败提示可能被紧随的成功提示顶掉（`ToastQueue` 只留最新一条） | 低（需连续触发）；后果 = 关键失败被吃掉 | S | 反馈通道没有优先级概念 |
| UX-20 | **P2** | 英文比中文长 2–5 倍，固定宽度控件（180/168/44px 高）没有"按语言给宽度"策略 | 英文用户 | M | 英文界面会截断 |
| UX-19 | **P2** | 句子由片段拼接，英文语序必然破损（`只保留最近 [60] 份 清掉 [30] 天前的`） | 英文用户 | M | 逐词翻译救不了语序 |

未进上表但正文有完整条目：UX-12（主题按钮三态循环）、UX-15（色弱，结论是"合规，别在重构时丢掉文字冗余"）、UX-18（英文术语分裂：Qbar 53 次 vs search panel 6 次）。

> 先说做得好的，避免"全盘否定"：破坏性操作的确认文案（`SettingsView.xaml.cs:1685`、`KeysView.CustomKey.cs:444`、`BackupView.xaml.cs:708`）逐条写清"丢什么/留什么/能不能撤销"，比大多数商业软件扎实；空态覆盖 61 处；Toast 用单槽覆盖而不是排队（`ToastQueue.cs:4-14` 有正确取舍）；音量刻意**不**自绘横条以免和系统横条打架（`ActionContext.Audio.cs:190` 注释）；设置页 5 个维护按钮里有 4 个都有明确的 Toast 反馈；引导页与首屏的键帽文字全部来自当前配置（`GuideView.xaml:204-217`），改了触发键不会对不上。

---

## 一、首次上手（TTFV）

### UX-01（P0）内置手势默认全开，且引导从不提手势

**位置**
- `Assets/gestures-builtin.json`：52 条，`Enabled` 全为 `true`；按触发键分布 **right 41 / middle 9 / x1 2**
- `Core/Gestures/GestureModels.cs:316`：`public bool Enabled { get; set; } = true;`
- `Core/Gestures/BuiltinGestures.cs:60`：`g.Enabled = true;`（读内置库时强制开）
- `Core/Gestures/GestureDefaults.cs:67`：只在手势表为空时铺入（全新安装必然为空）
- `Core/Gestures/GestureModels.cs:363`：`DisabledTargets = new()` → 默认空 = 所有程序生效
- `UI/Windows/OnboardingWindow.xaml:78-144`：三步内容 = 选按键方案 / 是否开机自启 / "试一下"（三行静态演示），**没有一处提到鼠标手势**

**现象**：全新安装后，用户在任意程序里按住右键拖一下（Excel 的右键拖动复制、Photoshop 的右键调画笔、浏览器右键拖拽手势、CAD 平移），会触发一条内置手势。其中 `关闭` 的动作是 `Ctrl+W`、`退出` 是 `Alt+F4`、`强制退出` 是 `killApp`（`gestures-builtin.json` 对应条目）。

**用户感受**："我只是拖了一下，标签页就没了。" 这类不可预期比"功能少"严重得多——用户无法建立心智模型，只能卸载。

**加重项**：`退出`（Alt+F4）与 `强制退出`（killApp）的轨迹**完全相同**（`[0,0,0,1000,-1000,1000]`），而 `GestureIdentity.IsDuplicate` 的 2% 同形判据（`GestureIdentity.cs:147-153`）在铺入内置库时**没有执行**（`GestureDefaults.cs:55` 的去重发生在铺入之前，`BuiltinGestures.Create` 只按 `Id` 去重）。结果：这两条只能命中其一（按匹配顺序通常是最先命中的 `退出`），另一条永远用不上；而它俩一个是"关程序"、一个是"强杀进程（不提示保存）"，属于同一笔画下的两种后果。

**建议**
1. 内置手势**出厂关闭**，改为在手势页首屏给"3 条推荐（复制/粘贴/关闭）+ 一键启用"。
2. 或保留默认开，但限定生效范围：仅 `explorer.exe` / 浏览器（`DisabledTargets` 反向白名单），其余程序需用户显式开启。
3. 铺入内置库时补一次 `GestureIdentity.RemoveDuplicates`，并删掉 `强制退出` 这条默认项（它属于"用户自己想开才开"的危险动作）。
4. 引导加第 4 步「画一笔试试」：给一条虚线模板 + 实时显示识别结果，成功即完成。

**验收标准**
- 全新安装（删 `InputPlus Data`）后，在 Excel / Photoshop / 记事本里右键拖动**不触发**任何动作。
- 手势页首屏能一手看到"推荐 3 条"与总开关状态。
- 内置库无同形重复（自检加一条断言：`BuiltinGestures.Create()` 内任意两条 `IsDuplicate` 为 false）。

---

### UX-02（P0）引导页的「跳过」和 Esc 会写入开机自启

**位置**
- `UI/Windows/OnboardingWindow.xaml:104`：`StartupOn` 默认 `IsChecked="True"`
- `UI/Windows/OnboardingWindow.xaml.cs:19`：`PreviewKeyDown += (_, e) => { if (e.Key == Key.Escape) OnSkip(this, e); }`
- `UI/Windows/OnboardingWindow.xaml.cs:67-86`：`OnSkip → Finish()`；`Finish()` 里 `Settings.Global.StartWithWindows = StartupOn.IsChecked == true;` + `StartupManager.Sync(...)` + `OnboardingDone = true` + `SaveSettings()`

**现象**：在第 1 步按 Esc（或点「跳过」），程序会**照默认值落盘**：开机自启 = 开（因为 `StartupOn` 默认勾选），并写入注册表 Run 键或计划任务。

**用户感受**：用户以为"跳过 = 什么都没发生，下次再看"，实际是"同意并启用开机启动"。这类差异一旦被发现，信任直接归零；没发现的话，用户会在下次开机看到一个自己没同意过的常驻程序。

**建议**
- 「跳过」和 Esc 一律**不落盘任何选择**，只写 `OnboardingDone = true`（甚至不写，下次启动再问一次，但最多两次）。
- 若担心用户永远不设自启，把自启做成"跳过后的第二次提示"，而不是替用户选。
- 文案把后果写在按钮旁：「跳过（之后可在设置里改）」。

**验收标准**
- 全新安装 → 第 1 步按 Esc → `settings.json` 的 `StartWithWindows` 仍为 `false`，注册表/计划任务无新增项。
- 点「下一步」到第 3 步再「开始使用」→ 才按所选值写入。

---

### UX-03（P1）TTFV 是 5 步，其中 2 步不受程序控制

**位置**
- `src/InputPlus/InputPlus.csproj:84`：`<SelfContained>false</SelfContained>`；`README.md:15-24` 自己写着"没有它双击**不会有任何反应**，也不会报错"
- `App.xaml.cs`（启动即请求提权）+ `App.xaml.cs:1077`：`else if (!startHidden && (OpenWindowOnStartup || !OnboardingDone)) → ShowMainWindow()`
- `MainWindow.xaml.cs:123-126`：首启自动停在「快速上手」页

**现象**：新用户实际路径 = ①去微软官网装 .NET 10 桌面运行时 → ②双击 exe（弹 UAC）→ ③主窗口 + 三步引导 → ④"试一下"三行静态文字 → ⑤关掉窗口后不知道下一步。其中 ①②在程序之外/不受控，且失败时没有任何程序内解释（因为程序根本没起来）。

**用户感受**：没有运行时的用户双击**毫无反应**，判定"这是个坏文件/病毒"，不会去 GitHub 读 README 第 15 行那条加粗警告。

**建议**：发一个 self-contained 变体（约 70 MB）作为"免安装完整版"，或做一个 ~200 KB 的 native 启动器：检测 `Microsoft.WindowsDesktop.App 10.x` 缺失 → 弹窗给下载链接。

**验收标准**：无运行时双击 → 出现中文/英文提示框，含下载链接（不再静默）。

---

### UX-04（P1）引导不验证"它现在能不能用"，钩子失效只有日志

**位置**
- `UI/Windows/OnboardingWindow.xaml:119-145`：第 3 步「试一下」是**三行静态键帽**（Caps+S / Caps+Q / Caps+F2 + 文字说明），没有任何输入检测
- `MainWindow.xaml.cs:566`：钩子失效只在侧栏状态卡显示一行小字 `键盘钩子未生效`（228px 宽的侧栏底部，要打开主窗口才看得到）
- `Core/Input/HotkeyEngine.cs:668`：钩子没装上时**只写日志** `⚠ 键盘钩子没有启动成功：所有组合键与宏录制都不会收到按键`

**现象**：引导讲完"按 Caps+S 光标左移"，用户照做，如果钩子没装上（安全软件拦截、管理员模式 UIPI、钩子宿主异常），屏幕上什么都不会发生，程序也不说一句话。用户没有任何办法在当时当地知道"是软件坏了"还是"我按错了"。

**用户感受**："装了个假的。"——这是所有桌面工具最致命的第一印象，且本产品完全有能力在 1 秒内自证（`KeySeen` 通道已存在，`HotkeyEngine.KeyEvents.cs:182`）。

**建议**
1. 引导第 3 步改成**可验证的**：显示"请按一下 Caps+S"，用 `KeySeen` 判定，成功 → 打勾并播一个成功态；失败 → 给三条处置（关掉安全软件再试 / 以普通权限重启 / 打开「按键测试」页）。
2. 钩子失效时**主动弹一次** Toast + 托盘图标变红点，而不是等人翻到侧栏。
3. 把 `--hooktest`（`README.md:1188` 已有）做成「按键测试」页的一个按钮，让用户自助。

**验收标准**
- 引导第 3 步能在 1 秒内判定"按键已收到 / 未收到"，未收到时给出可执行动作。
- 钩子失效的首次发生能产生一条用户可见通知（可用 `--selftest` 注入失败路径验证）。
- 正常安装的用户走完引导后，"按键已确认可用"这条状态被持久化，不会每次启动重复问。

---

## 二、信息架构

### UX-05（P0）文件对话框浮层的设置被埋在 Qbar 页里

**位置**
- `UI/Views/QbarSettingsView.xaml:1050`：`<TextBlock Text="{loc:T '文件对话框浮层'}" Style="{StaticResource Text.H3}" />`（第 12 个分区，位于 1492 行文件的第 1050 行）
- `UI/Windows/MainWindow.xaml.cs:223-234`：`ScrollToFileDialogSettings()`，注释原文：*"滚到「Qbar 面板 → 文件对话框浮层」那张卡"*
- `Core/Settings/AppSettings.cs:1635-1670`：`FileDialogBarOptions.Enabled = true`、`ShowOnAppear = true`、`Hotkey = "Ctrl+Alt+F"` → 默认开启，且**在每个文件对话框上方浮出**
- `MainWindow.xaml:62-196`：15 个导航项，无「文件对话框」

**现象**：这是全产品**曝光次数最高**的界面（用户每次"另存为"都会看到），但它的设置藏在另一个功能的页面里，靠向下滚动 1000 多行才能找到；唯一的"快捷入口"是浮条自己的菜单 →「设置」，而用户想关掉它的时候恰恰是嫌它烦的时候。

**用户感受**："这条东西是哪来的？怎么关？" → 找不到 → 去设置里逐页翻 → 放弃 → 卸载或长期忍着。

**建议**：拆成独立页「文件对话框」（见第三节导航树），Qbar 页只留一行指路链接（`→ 在「文件对话框」页设置`）。

**验收标准**：从侧栏 1 次点击 + 页内 0 次滚动即可看到「启用文件对话框浮层」开关。

---

### UX-07（P1）导航按"我有什么模块"排，不按"我要它做什么"

**位置**：`MainWindow.xaml:62-196`（导航项顺序）；`MainWindow.xaml.cs:339-356`（页标题与徽标）

现状顺序：快速上手 → 按键映射 → 别名替换 → Qbar 面板 → 剪贴板 → 宏 → 触发键与层 → 鼠标手势 → 平滑滚动 → 按住拖拽 → 同步与备份 → 设置 → 测试 → 快捷键速查 → 关于。

**三个具体问题**
1. **「触发键与层」在第 7 位**，而 `README.md:124-126` 称之为"理解全部快捷键的钥匙"。新手要先理解它，再理解按键映射；现在顺序反了。
2. **「设置」是杂物抽屉**：`SettingsView.xaml` 一个文件里混了「启动与运行」「**按键行为**」（输入文本方式/连按触发/鼠标速度/音量步长/亮度步长）「外观」「提示条」「数据与维护」五类。其中"按键行为"属于输入增强，放在"设置"里既找不到也不好想。
3. **「测试」和「关于」混在功能区末尾**：测试是排障入口（应靠近速查/帮助），关于是元信息（应收到最低优先级或侧栏底部）。

**建议导航树（4 组 17 项，可按组折叠）**

```
总览
  快速上手            ← 保留（首启落点）
  状态与体检          ← 新增：钩子/权限/索引/同步 四个灯 + 一键修复（见产品机会 P2）
输入增强
  按键映射            ← KeysView
  触发键与层          ← LayersView（上移到第 2 位，与"钥匙"定位一致）
  别名替换            ← HotstringView（更名见第四节目录）
  宏与脚本            ← MacrosView + LuaScriptsWindow 入口合并
鼠标增强
  鼠标手势            ← GesturesView（齿轮里的"手势设置"保留为子页）
  平滑滚动            ← ScrollView
  按住拖拽            ← HoldDragView
搜索与发现
  Qbar                ← QbarSettingsView（去掉文件对话框那张卡）
  文件对话框          ← 新增，从 QbarSettingsView 拆出
  剪贴板              ← ClipboardView
数据与外观
  同步与备份          ← BackupView
  设置                ← SettingsView（拆成"常规 / 外观 / 数据"三段 Tab）
  关于                ← AboutView
帮助
  快捷键速查          ← HelpView
  按键测试            ← KeyTestView（从"测试"改名，明确它测什么）
```

**验收标准**：新用户在不看文档的情况下，被要求"关掉开机启动""关掉保存对话框上的搜索条""改 Caps+S 的功能""让滚轮变顺滑"四件事时，平均首次点击命中率 ≥ 75%（可用 5 人可用性测试，各 1 分钟）。

---

### UX-06（P1）六个搜索入口，六种行为

**位置**：`UI/Views/HelpView.xaml.cs:254`（自述"⑩ 找东西：**四个**搜索框"）——实际是 6 个：
| 入口 | 行为 | 位置 |
|---|---|---|
| Qbar | 搜索 / 启动 / 计算 / 打开网址，**回车执行** | `QbarWindow.xaml:46` |
| Ctrl+K 全局搜索 | 只**导航**，明确不执行（`SearchPaletteWindow.xaml.cs:13`：*"只做导航，不执行动作"*） | `SearchPaletteWindow.xaml.cs:17` |
| 按键映射右侧 | 搜绑定 + 搜动作，点中直接绑定 | `KeysView.Search.cs` |
| 快捷键速查筛选 | 过滤表格 | `HelpView.xaml:41` |
| Qbar 设置页筛选 | 过滤引擎/网址/程序 | `QbarSettingsView.xaml` |
| 文件对话框浮层 | 搜文件，回车填入对话框 | `FileDialogBarWindow.xaml` |

**现象**：同样的放大镜图标、"搜索"字样，回车的结果完全不同（执行 / 跳转 / 绑定 / 过滤 / 填框）。帮助页把这件事写在第 10 节，但帮助页本身要先找到。

**用户感受**："我到底该用哪个框？" → 只用记住的那一个 → 其余功能等于不存在。

**建议**（也是产品机会 P3）
- Qbar 加前缀语义：空输入 + `>` = 命令/设置跳转；空输入 + `@` = 只搜设置项；`?` = 帮助。让"执行"和"跳转"合并到一个入口，Ctrl+K 退化为"打开 Qbar 并聚焦到 `>` 模式"。
- Qbar 空态显示一行：`输入 > 可跳转到任意设置（Ctrl+K）`。

**验收标准**：Ctrl+K 与 Qbar 的组合键在帮助页/引导页只出现一次说明；用户在 Qbar 里输入 `>手势` 能直达手势页。

---

### UX-09（P1）核心页面会自己改窗口尺寸，且字最小

**位置**
- `MainWindow.xaml.cs:493-520` `ApplyPageMinimum`：进入「按键映射」时按 `RequiredWindowSize()` 把窗口**撑大**并改 `MinWidth/MinHeight`，离开时还原（`_grownForKeys`）
- `KeysView.xaml.cs:306-313` `FitToWidth`：可用宽度不足时**无下限**等比压缩（`scale = available / wantWidth`）
- `KeysView.Layers.cs:257`、`:270`、`:284`：分类 6.5 DIP、功能名 8.5 DIP、键名 6.5 DIP
- `Core/Settings/KeyboardSizePreset.cs:37`：默认档 `large`，注释写着"不用最小档做默认：第一次打开就给人看一屏小字……宁可窗口宽一点"——但 `FitToWidth` 会把这句话抵消

**现象**
1. 点侧栏「按键映射」，窗口突然变大（用户不改设置，窗口却动了）；切走又变小。
2. 键帽上的功能名设计值 8.5 DIP，再乘 `FitToWidth` 的缩放。1366×768@125%（工作区 ≈ 1093×614 DIP）时，键盘可用宽度只有约 500–600 DIP，而自然宽度 `92/4×46 = 1058`，缩放约 0.5 → **有效字号 4.3 DIP**，功能名不可读。
3. `KeyboardSizePreset` 选「特大」在小屏上也会被同样压回去，档位形同虚设。

**用户感受**："这页的字我看不清"，且没有任何办法放大（下拉档位无效、Ctrl+滚轮也没做）。

**建议**
1. `FitToWidth` 加最小缩放（如 0.8）；低于下限时改为**页内横向滚动**（键盘保持 1:1），而不是继续缩字。
2. 键帽功能名字号下限 10 DIP，超出用省略号 + ToolTip（现在已有 `KeycapTitleOf` 做 ToolTip）。
3. 不再改主窗口几何；改为页内滚动/缩放，避免"点导航窗口跳大小"的意外。

**验收标准**：1366×768@125% 下，按键映射页键帽功能名实际渲染字号 ≥ 10 DIP（可用 `--render` 出图量字高）；点侧栏切页时 `Window.Width` 不变。

---

## 三、发现性

### 现状盘点（做得好的部分）

空态覆盖充分：`grep` 到 61 处"还没有 / 暂无"，且多数带下一步动作（`GesturesView.xaml:556`、`HotstringView.xaml:372`、`MacrosView.xaml:78`、`GuideView.xaml:232`、`HelpView.xaml:165`）。这比同类工具好，不需要再补"空态"。

### 真正的问题：功能级的"存在感"没有被设计

| 功能 | 默认状态 | 在引导/首屏出现吗 | 用户怎么知道它存在 |
|---|---|---|---|
| 按键映射 / 触发键 | 开 | 是（引导第 1、3 步） | 知道 |
| Qbar | 开 | 是（引导第 3 步、首屏大键帽） | 知道 |
| 鼠标手势 | **开**（52 条） | **否** | 只有侧栏文字 + 某天右键拖动被"执行"了 |
| 剪贴板 | 开 | 否 | 侧栏 |
| 宏 | 开 | 否 | 侧栏 |
| 别名替换 | 开 | 否 | 侧栏（且名字与设置页不一致） |
| 平滑滚动 | **关**（`ScrollOptions.Enabled`） | 否 | 托盘菜单一行"平滑滚动：已关闭" |
| 按住拖拽 | **关**（`AppSettings.cs:1887` `HoldDragEnabled` 默认 false） | 否 | 托盘菜单一行 |
| 文件对话框浮层 | **开** | 否 | 某天在"另存为"里看到一条浮条，不知道哪来的 |

**"用了 30 天还不知道有 X"的高概率名单（按概率排）**：① 平滑滚动（默认关 + 无入口曝光）② 按住拖拽（同上）③ 文件对话框浮层的「快捷切换按钮」（`QUICK-SWITCH-BUTTONS.md` 单独写了一篇 3.6 KB 的文档，程序里只有浮条上的 5 个图标按钮，ToolTip 还是中文硬编码）④ 宏的 Lua 脚本 ⑤ 别名替换的"作用范围/备注"字段。

**建议**
1. **能力清单卡片**（放在「快速上手」页，紧跟三步之后）：8 行，每行 = 图标 + 功能名 + 一句话 + 开关 + "试一下"。开关直接切 `Enabled`，让"发现"和"启用"是同一次点击。
2. **30 天发现性提示**：复用已有的 `UsageStats`（`SettingsView.xaml.cs:149-173` 显示"动作排行 / 最近 7 天"）。规则：每 7 天最多提示一次，文案基于数据（"你这周用了 42 次按键映射，还没试过鼠标手势——按住右键画个 ← 试试"）。可关闭。
3. 托盘菜单把三个默认关的功能从"已关闭"改成"启用平滑滚动（推荐）"，并在首次右键托盘时加一行分隔 + "还有 3 个功能没开"。

**验收标准**：全新安装后 7 天内，用户能仅凭程序内信息说出"它有鼠标手势/平滑滚动/按住拖拽"中的至少 2 项（5 人可用性测试）；`UsageStats` 里"未使用功能"可被埋点统计（当前无此埋点）。

---

## 四、一致性与命名（超出已记录的 23 处）

### UX-08（P0）又多了三组"同一功能多个名字"

已记录的：Qbar / 搜索面板 / Qbar 面板；浮条 / 浮层；附加菜单 / 中键菜单。**新增**：

| 功能 | 名字 A | 名字 B | 名字 C |
|---|---|---|---|
| 文本展开 | **别名替换**（`MainWindow.xaml:85` 导航、`MainWindow.xaml.cs:343` 页标题） | **文本片段**（`SettingsView.xaml:200-203` 设置页分区） | **热字串**（`README.md:638` 章节名）/ `Hotstring`（代码命名空间、`SettingsView.xaml.cs` 提示语） |
| 文件对话框浮层 | **文件对话框浮层**（`QbarSettingsView.xaml:1050`） | **浮条**（`QbarSettingsView.xaml:1144`，"拖动时浮条只挪位置"） | **文件搜索**（`QbarExpandWindow.xaml:2` 窗口标题） |
| 脚本类动作 | **宏**（导航） | **Lua 脚本**（`KeysView` 动作分类） | 二者都能"绑到按键上按顺序执行"，用户无法判断该用哪个 |

**用户感受**：想给 `;mail` 加一条自动展开，先要在导航里认出"别名替换"= 设置页里的"文本片段"= 帮助里的"热字串"。三次翻译成本，每次都可能放弃。

**建议**：定名并全量替换（含英文）：
- 文本展开统一 **别名替换**（英文 `Aliases`），"文本片段/热字串"只作为解释性副标题出现一次；
- 文件对话框统一 **文件对话框浮层**（英文 `File dialog bar`），删掉"浮条/文件搜索"；
- "宏"与"Lua 脚本"在动作选择器里合并为一个分组"宏与脚本"，Lua 作为其中一种"高级"类型。

**验收标准**：`grep -c` 三组弃用词在 `UI/` 与语言包中的出现次数为 0（代码注释除外）；英文包里 `Alias` 家族不再混入 `snippet/hotstring`。

---

### UX-10（P1）危险操作确认很扎实，但两处漏网且方向相反

**做得对的**（可作为规范样板）：
- `SettingsView.xaml.cs:1685-1688` 重置全部设置：列出被重置的 4 类 + "启动密码不受影响" + 按钮写"恢复默认"。
- `KeysView.CustomKey.cs:444-449`：逐条 bullet "· 这一步不能撤销。"
- `BackupView.xaml.cs:708`：明确"网盘密码与备份密码仍会剔除"。
- `AppDialog.xaml.cs:166-171`：Warn/Success/Error 默认按钮是"知道了"，Question 是"确定"；Warn + 有取消时自动套 `Button.Danger`。

**漏网一：该确认的没确认**
`SettingsView.xaml.cs:649-656` `OnUsageResetClick`：**一次点击直接 `UsageStats.Reset()`**，无确认。使用统计是"我到底省了多少时间"的唯一凭据（同页文案就在卖这个点），清掉不可恢复。

**漏网二：该说的副作用没说**
`SettingsView.xaml.cs:1680` `OnReload => _host?.ReloadAll()` → `AppHost.Settings.cs:385-425`。这一条**有** Toast 反馈（`Notify("配置已重新加载")`），到此为止是合格的；问题在 `AppHost.Settings.cs:402` 的 `Engine.Suspended = false`（注释解释是为了修"暂停后重载导致功能全哑"的旧 bug，这个修复本身是对的）。**用户不知道"重新加载配置"会同时解除暂停**：他点了"暂停"去开会，回来点一下"重新加载配置"，全部热键又活了——而且是静默的。

**建议**
1. 「清空统计」走 `AppDialog.ConfirmDanger`，文案写清"清空后无法恢复；不影响按键与设置"。
2. 「重新加载配置」：若本次操作解除了暂停，文案改成 `配置已重新加载，运行状态已恢复`（当前是 `配置已重新加载`）。
3. 顺带补一条规范：**凡是会改运行状态（启用/暂停/提权）的操作，反馈文案必须点名改了什么**，不能只说"已加载/已保存"。

**验收标准**：审计脚本可枚举 `AppDialog` 缺失的破坏性入口（当前 29 处 Confirm 调用，`okText` 覆盖 46 处，可加自检断言"名字含 清空/删除/重置 的处理函数必须调用 AppDialog"）。

---

### UX-11（P2）Esc / Enter / 点外部 的语义矩阵不齐

实测（静态）分布：`IsCancel="True"` 15 处、`IsDefault="True"` 10 处、`Key.Escape` 15 处（13 个 .cs）。整体比预期好，但有三种实现风格并存：

| 窗口 | Esc 实现 | 行为 |
|---|---|---|
| 多数对话框 | XAML `IsCancel` 或 `Key.Escape` | 关闭 = 取消 |
| Qbar | **全局键盘钩子拦截器**（`QbarWindow.xaml.cs:1846-1878`，`_host.Engine.KeyInterceptor` 吞 VK 27） | 关闭；即使窗口没有焦点也生效 |
| QbarExpand（文件搜索） | 反编译代码里的魔法数字 `(int)e.Key == 13`（`QbarExpandWindow.xaml.cs:673`） | **先清筛选，再按一次才关闭** |
| Onboarding | `PreviewKeyDown` → `OnSkip` → `Finish()` | **保存并完成**（见 UX-02） |
| GestureMenuWindow | `case Key.Escape`（`GestureMenuWindow.xaml.cs:870`） | 返回上一级，不关闭 |

**问题不在"不统一"本身**（层级菜单返回上一级是合理的），而在：
1. **Esc 的作用域不可预期**：Qbar 用全局钩子吞 Esc，其他窗口都是窗口内。若钩子失效（安全软件/提权冲突），Qbar 里 Esc 就死了，而脚注仍写着"Esc 关闭"——用户会以为键盘坏了。
2. **Esc 的副作用不可预期**：引导里 Esc = 接受默认值落盘（UX-02）。
3. **QbarExpand 的源码是反编译产物**（`//IL_0001: Unknown result type` 等注释遍布 `OnWindowKeyDown`），魔法数字 13/6/94/46 无可读性；这也是"以后没人敢改这一页"的根因。

**建议**
1. 出一张《键盘语义规范》表（见第五节），规定：Esc = 关闭当前浮层且不保存；浮层内有"多级"，Esc 逐级返回；**任何窗口的 Esc 都不得写入配置**。
2. Qbar 的 Esc 增加窗口内兜底（`PreviewKeyDown` 同时处理），钩子只作为"窗口失焦时也能关"的增强。
3. QbarExpand 的 `OnWindowKeyDown` 用 `Key.Escape` 重写并加注释（这件事顺便解决反编译源的可维护性）。

**验收标准**：`grep "(int)e.Key ==" UI/` 为 0；规范表进入 `docs/UI-TEXT.md` 或被本报告第五节替代。

---

### UX-12（P2）主题按钮是三态循环，长得像二态

`MainWindow.xaml.cs:594-614`：点一次 浅 → 深 → 跟随系统 → 浅。图标固定 `\uE793`。

**用户感受**：想从深色回浅色，需要点两下，且第二下会变成"跟随系统"（如果系统是深色，界面看起来**没变**，用户会以为按钮坏了）。

**建议**：改成下拉（3 项带勾选）或二态（浅/深）+ 设置页里单独放"跟随系统"。至少按钮 ToolTip 要写"当前：深色 → 点击：跟随系统"。

**验收标准**：从深色回到浅色 ≤1 次点击；按钮的 `AutomationProperties.Name` 随当前状态变化（现在固定为"切换深浅色"）。

---

## 五、可访问性

### UX-13（P1）核心页面的屏幕阅读器信息为零

**位置**：`AutomationProperties` 全仓 68 处，分布 15 个 XAML 文件：

| 文件 | 数量 | 说明 |
|---|---|---|
| `HotstringView.xaml` | 10 | 列表项有名字（好） |
| `GesturesView.xaml` | 10 | 好 |
| `ClipboardView.xaml` | 8 | 好 |
| `MainWindow.xaml` | 7 | 标题栏图标按钮（好） |
| **`KeysView.xaml`** | **1** | 全产品最核心的页面 |
| **`QbarWindow.xaml`** | **0** | 全产品最核心的浮层 |
| `FileDialogBarWindow.xaml` | 1 | 每次保存都会出现 |

**现象**：按键映射页的键盘是代码生成的 `Border` + `TextBlock`（`KeysView.Layers.cs:MakeKeycap`），没有任何 `AutomationPeer`/`AutomationProperties.Name`。屏幕阅读器用户 Tab 进去只能听到一串无名元素。Qbar 同理（`QbarWindow.xaml` 全是 `Border`+`TextBlock`+`ListBox`，列表项模板里没有 Name）。

**值得注意的反差**：无障碍投入集中在"次要页面"（剪贴板 8、别名 10），核心页面 0–1。这不是资源不足，是**优先级错位**。

**建议**
1. 键帽：`AutomationProperties.Name = "S 键，当前绑定：光标左移（编辑分类）"`、`HelpText = "按 Enter 编辑绑定"`（`MakeKeycap` 里一行）。
2. Qbar 结果项：`AutomationProperties.Name = "{Title}，{Subtitle}，{Badge}"`，并在 `ListBox` 上设 `AutomationProperties.Name = "搜索结果"`。
3. 自检加一条：`KeysView`/`QbarWindow` 生成的键帽/结果项，`AutomationProperties.Name` 非空比例 100%。

**验收标准**：开 Narrator 走一遍"按 Caps+Q → 输入 calc → 回车"和"打开按键映射 → Tab 到 S 键 → 回车"，全程能听到可理解的名称。

### UX-14（P1）高对比度模式完全不响应

**位置**：`UI/Theme/Light.xaml` + `Dark.xaml` 共 74 个画刷键，全为自绘色值；全仓 `SystemColors` 出现 **1 次**（`Controls.xaml:856` 的一句注释）；无 `SystemParameters.HighContrast` 判断，无 `Theme.HighContrast.xaml`。

**现象**：Windows「高对比度」主题下，本程序仍用自己的浅/深色（WPF 不会自动把自绘画刷映射到系统色）。对需要高对比度的用户（低视力、老年用户），这个键盘工具恰好是"看不清的那个"。

**建议**（按性价比排序）
1. 最小可用：加一套 `Theme.HighContrast.xaml`（黑底/黄字/白描边），在 `ThemeManager` 里监听 `SystemParameters.StaticPropertyChanged` 的 `HighContrast` 切换。工作量集中在一个文件。
2. 增加一个"高对比度"手动选项到主题下拉（不必等系统开关）。
3. 顺手修已记录的对比度压线项（`QbarSettingsView.xaml:85` 注释自述 4.0:1）。

**验收标准**：系统开启高对比度后重启程序，界面底色为纯黑、文字为系统高对比色；浮层（Qbar/Toast/OSD）同样跟随。

### UX-15（P2）色弱：目前不违规，但不要在重构时丢掉文字冗余

- 键帽「已绑定 / 未绑定」靠深蓝 vs 浅蓝（`KeysView.Layers.cs:186-200`）区分——**但同时**已绑定的键帽上有功能名文字、未绑定只有键名，属于"颜色 + 文字"双编码，合规。
- 触发键额外有 ★（`BuildNameRow`），合规。
- 状态点（`MainWindow.xaml:205` 绿点）旁有文字"正在运行/已暂停"，合规。

**结论**：这一层不需要改。风险在于后续"简化界面"时把功能名文字去掉、只留颜色——建议在 `Controls.xaml` 的注释里把这条写死（"禁止只用颜色表达绑定状态"）。

---

## 六、反馈与等待

### 分工现状（三条通道 + 两个常驻）

| 通道 | 用途 | 时长/行为 | 位置 |
|---|---|---|---|
| `ToastWindow` | 动作反馈、复制成功、音量百分比 | 1.8s 自动消失，**单槽覆盖**（`ToastQueue.cs:4-14`） | 右下角 |
| `OsdWindow` | 音量/亮度横条 | 逐帧动画 | 屏幕中下（避开系统横条） |
| `IndexProgressToast` | 正文索引进度 | 常驻，直到完成 | 右下角 |
| `AppDialog` | 需要决策的确认/错误 | 模态 | 居中 |
| 页面状态行 | 同步（`BackupView.SyncStatus`）、索引（`MaintStatus`） | 就地更新 | 页内 |

**做得对的地方**：音量只走系统横条、不双发自绘横条（`ActionContext.Audio.cs:184-192` 有明确注释与理由）；索引进度条有独立窗口并且不抢焦点（`IndexProgressToast.cs:13-18`）。

### UX-16（P2）长操作的三态：并发有保护，但"按钮不变忙 + 没有进度"仍在

先把账算清（逐项核对过，不虚报）：
- 设置页「数据与维护」五个按钮里，**四个都有反馈**——`OnRescanFonts` → `Notify("字体列表已刷新：{0} 种")`（`SettingsView.xaml.cs:1434`）、`OnRefreshKeyboardsClick` → `Notify("系统认到 {0} 个键盘")`（`:166-168`）、`OnOpenLog` 失败 → `Notify("打开日志失败：…")`（`:1676`）、`OnReload` → `Notify("配置已重新加载")`（`AppHost.Settings.cs:425`）。更新下载有 `ProgressBar`（`UpdatePromptWindow.xaml:71`）。
- 同步**有并发保护**：`SyncService.cs:90` 的 `SemaphoreSlim Gate(1,1)`，第二次进入直接返回 `"已有同步在进行，稍后再试"`（`SyncService.cs:1077`）。所以"连点产生两份上传"这个担心不成立。

**剩下的真问题只有两条**

**位置**：`BackupView.xaml.cs:427-446`
```csharp
private async void OnTestClick(...)  { SyncStatus.Text = Loc.T("正在连接…"); var r = await _host.Sync.TestAsync(); ... }
private async void OnUploadClick(...) { SyncStatus.Text = Loc.T("正在上传…"); var r = await _host.RunSyncNowAsync(upload: true); ... }
```
1. **等待期间按钮不禁用**：第二次点击得到的反馈是 `✗ 已有同步在进行，稍后再试`。用户视角这是"我点了一下，它报错了"——而正确表达是"正在上传，按钮本该是灰的"。
2. **没有进度**：只有一行"正在上传…"。几 MB 的备份在慢网盘上要等 30 秒以上，无法判断"还在动"还是"卡住了"。对比：索引有常驻进度条（`IndexProgressToast`）、更新有 `ProgressBar`，**同一产品三种标准**。

**建议**
1. 抽一个 `RunBusy(Button, Func<Task>)`：进入时 `IsEnabled=false` + 文案换成"上传中…"，结束后恢复（约 10 行，一次覆盖同步/测试连接/恢复）。
2. 同步加不确定态进度条 + 已用时长（`Content-Length` 能拿到就用定量进度）。
3. 规范：**>2s 的操作 = 按钮变忙 + 进度或已用时长 + 结果 Toast**（索引/更新已做到，同步补齐）。

**验收标准**：上传期间按钮为禁用态、看不到"已有同步在进行"这类本可避免的报错；30 秒的同步过程用户能看出"在动"。

### UX-21（P2）Toast 单槽覆盖会吃掉失败提示

`ToastQueue.cs:4-14` 的取舍（只留最新）对"连按音量键"是对的，但它**不区分成功与失败**：宏执行失败 → 用户立刻按下一个键 → 成功 Toast 把失败顶掉。

**建议**：给 `Post` 加一个 `Priority`（`Error > Warn > Success`），规则：仅当新消息优先级 ≥ 当前槽位时才覆盖；失败消息保留时间延长到 4s。

**验收标准**：连续触发"失败 + 成功"两条，失败那条仍能被看到（可用 `--selftest` 里对 `ToastQueue` 直接断言）。

### UX-17（P1）长任务缺进度：索引进度条是中文硬编码

`UI/Windows/IndexProgressToast.cs:41-48`：
```csharp
_title!.Text = info.Phase switch { "扫描" => "正在扫描文件…", "抽取" => "正在建立正文索引", _ => "正文索引" };
_detail!.Text = ContentIndex.Status + (info.Visited > 0 ? " · 已扫描 " + ContentIndex.FormatCount(info.Visited) + " 项" : "");
```
4 条中文，**没有走 `Loc.T`**。这是英文界面上唯一一个"会停留几分钟"的常驻提示——英文用户在最需要理解的时刻看到的是中文。

**建议**：全部走 `Loc.T`/`Loc.F`；并把 `"扫描"`/`"抽取"` 这类**中文当协议值**的写法改成常量枚举（现在是靠中文串比对，任何翻译尝试都会让 switch 失配）。

**验收标准**：英文界面下索引期显示 `Scanning files…` / `Indexing document text`；`grep "正在建立正文索引"` 只出现在语言包里。

---

## 七、英文版质量

### UX-23（P0）覆盖率：至少 640 处中文会出现在英文界面

用脚本把 `{loc:T '...'}` 全部抽出，与 `en-US.json` 的键集合作差：

| 来源 | 唯一键 | 缺译（含中文） | 主要集中处 |
|---|---|---|---|
| XAML `{loc:T}`（含 `{loc:T 无引号}` 写法） | 1182 | **245（20.7%）** | `QbarSettingsView.xaml` **156**、`HoldDragView.xaml` 13、`GestureOptionsView.xaml` 11、`GesturesView.xaml` 8 |
| C# `Loc.T("...")` | 1478 | **254（17.2%）** | `QbarSettingsView.xaml.cs` **119**、`QbarWindow.xaml.cs` 25、`QbarExpandWindow.xaml.cs` 12 |
| XAML 硬编码中文（`Text=`/`ToolTip=`/`Content=`） | — | **10** | `FileDialogBarWindow.xaml:163,178,216,223,229,235,322`、`QbarSettingsView.xaml:1428-1430` |
| C# 硬编码用户可见中文（`Text=/Content=/Title=` 后直接中文） | — | **86** | `Core/FileDialog/QuickSwitchCatalog.cs:28,52-62`、`Core/Qbar/Search/QbarCommandStore.cs:49-95`、`Core/Actions/ActionContext.Audio.cs:155,191` |
| 内置数据里的中文 | 52 | **52 条手势名**（`Assets/gestures-builtin.json`） | 由 `MouseGesture.Title()` 直接返回（`GestureModels.cs:157-160`），未过 `Loc`；`GestureModels.cs:163-167` 的兜底"角落触发/手势"同样硬编码 |

**合计 ≥ 640 处**（去重后 >560），分布在本产品**曝光最高的四处**：Qbar 设置页、文件对话框浮条、索引进度条、手势浮标。

### UX-24（P0）为什么少 640 条没人发现：自检没有覆盖率门

`SelfTest.I18n.cs:78-115` `TestEnPackIntegrity()` 校验的是：
- 英文包条目数 > 1700（实际 4774，形同虚设）
- 关键条目抽查（保存/取消/设置/、）
- 没有空译文
- **译文里没有残留汉字**
- 占位符一致

**缺的那一条**：把界面实际用到的键与语言包取差集。注释里自己承认"界面到底有没有中文残留，自检查不出来（那要看渲染出来的像素）"——这句话只对了一半：**键级覆盖率是可以在无头环境算的**（本次审查就是纯静态算出来的）。

**建议**
1. 加一条自检 `TestLocCoverage`：扫描 XAML + `Loc.T` 字面量 → 对 `en-US` 取差集 → 断言为 0（或白名单 ≤ N 并逐条列出）。
2. CI 里跑这条；PR 新增未翻译文案会红。
3. 修 `QbarSettingsView`（275 条）这一页就能把缺口砍掉 55%。

**验收标准**：自检输出 `英文覆盖：1182/1182`；新增一条中文文案未翻译时自检失败并指名文件:行。

### UX-18（P1）英文侧术语分裂，把中文的问题复制了一遍

| 家族 | 变体（en-US.json 值内计数） |
|---|---|
| Qbar | `Qbar` 53 / **`search panel` 6** / `search box` 4 |
| 别名 | `alias` 77 / `snippet` 29 / `Snippet` 10 / **`hotstring` 4** / `Text snippet` 6 |
| 按住拖拽 | `Hold to Drag`（产品名）/ `HoldDrag` 6 / `holddrag` 1 |
| 子层 | `sub-layer` 4 / `Sub-layer` 1 / `Sublayer` 1 |

具体实例：`'快速双击 Caps（420 毫秒内）直接打开搜索面板'` → `'Double-tap Caps quickly (within 420 ms) to open the search panel'`；而页面标题是 `Qbar panel`。**中文的 P0 问题在英文里原样存在**，且更难察觉（搜索 "search panel" 找不到 Qbar 的文档）。

**建议**：术语表先行（见第五节），再批量替换 6 处 `search panel` → `Qbar`、`hotstring` → `alias`。

**验收标准**：`grep -i "search panel" en-US.json` = 0；`grep -i hotstring` = 0。

### UX-19（P1）句子由片段拼接，英文语序必然破损

典型：`BackupView.xaml:207-219` 的保留策略行——
```
[只保留最近] [60] [份]      [清掉] [30] [天前的（0 = 不按天数清）]
```
对应英文：
```
[Keep only the newest] [60] [backups]    [Remove backups older than] [30] [days (0 = no age-based cleanup)]
```
中文"清掉 30 天前的"是动词+数量+时间；英文 "Remove backups older than 30 days" 勉强成立，但 `清掉` 被译成半句（`Remove backups older than`），`天前的` 译成 `days (0 = ...)`——**"days" 后面缺了 old**，读起来是 `older than 30 days (0 = no age-based cleanup)`，语义对但语感是机翻。同类拼接在 `KeysView`、`HotstringView` 的"删除前 N 条""每 N 毫秒"等处反复出现。

**建议**：把"数字 + 单位 + 数量词"的行改成 **带占位符的整句**（`Loc.F("只保留最近 {0} 份", n)`），或在语言包里给英文单独一条完整句式（当前架构用中文当 key，不支持复数/语序变体 → 建议这类行改用 `Loc.T("保留策略.keep")` 式 ID 键）。

**验收标准**：抽查 20 条含数字的句子，英文均为完整句（主语+动词+数量），无悬空介词。

### UX-20（P2）长度溢出：没有任何"按语言给宽度"的策略

1088 处 loc 绑定的 `Content/Text` 里，英文/中文字符数比值 Top：`清掉`→`Remove backups older than`（12.5×）、`底色`→`Background colour`（8.5×）、`测连接`→`Test connection`（5.0×）、`别名替换`→`Alias substitutions`（4.75×）。

高风险固定宽度处：
- `SettingsView.xaml:415/508/554/604`：ComboBox `Width="180"`，英文 `Automatic (recommended)`、`Follow system`、`Microsoft YaHei UI` 会截断（有 `TextTrimming` 的会省略，没有的直接裁）；
- `QbarSettingsView.xaml`：多处 `Width="168"/"150"` 的表单标签；
- `FileDialogBarWindow.xaml:7-8`：**720×44** 固定尺寸，英文 ToolTip 与脚注更长；
- `KeysView.xaml:44`：设备胶囊 `MaxWidth="200"`（英文设备名更长）。

**建议**：给三个"宽度令牌"：`Width.FormLabel = 180`（随语言 ×1.6）、`Width.Field = 168`；在 `ThemeMetrics` 里按 `Loc.Language` 给一个 `UiScaleForLanguage`（en 1.15），统一乘到固定宽度上。最低要求：所有 loc 绑定的 `TextBlock` 必须有 `TextTrimming`（当前 28 个文件有，仍有缺口）。

**验收标准**：英文界面 1240 宽下，逐页截图无截断（可用 `--render --lang en-US` 出图，`README.md:1200` 提到已有 `--render` 能力）。

---

## 八、文档债

### UX-22（P1）README 已成"没人读的变更史"

实测：`README.md` 1304 行 / 109,733 字节 / 22 个二级标题 / **无目录**；单行最长 **943 字符**（`README.md:943`，一个表格单元格里塞了整段版本变更）。

典型的"信息错层"：
- 用户要的"怎么用"（第 3-15 节）与"怎么构建/自检/出图"（第 20 节，`README.md:1170-1273`）混在一个文件；
- 功能表（`README.md:38-56`）每格都是一段带 `**加粗**` 的版本史：读者找"鼠标手势怎么用"会先撞上 900 字的 v1.0→v1.6.1 变更流水；
- 单独的功能文档散在根目录：`QUICK-SWITCH-BUTTONS.md`(3.6 KB)、`FILE-DIALOG-BAR.md`(12 KB)、`docs/ATTACH-MENU-LAYOUT.md`、`docs/GESTURE-WG2-PARITY.md`、`docs/gestures-vs-wg2.md`(30 KB)、`docs/wg2-settings-spec.md`(30 KB)、`docs/三项修复-2026-11-20.md`…

**英文版差距**：`README.en.md` 741 行，章节到 20，但**缺「平滑滚动」与「按住拖拽」两整节**（中文第 13、14 节；英文 11 OSD → 12 手势 → 13 界面）。即：英文用户读完全文也不知道有两个功能。

**建议拆分**（保留 README 作为入口，正文外迁）：

| 目标文件 | 内容 | 读者 |
|---|---|---|
| `README.md` → **≤150 行** | 一句话定位 + 3 张截图 + 安装（含运行时）+ 3 分钟上手 + 三个"下一步"链接 + 版本与许可 | 首次访问者 |
| `docs/QUICKSTART.md` | 从下载到第一次成功（含无运行时的处置） | 新用户 |
| `docs/GUIDE-*.md`（4 篇） | 键盘 / 鼠标 / 搜索 / 数据（各 1 篇，替代现在 22 节平铺） | 已有用户 |
| `docs/TROUBLESHOOTING.md` | "按键没反应""热键被吞""管理员模式""索引不建" 四条主因排查树（现在的 FAQ 混了功能说明） | 排障者 |
| `docs/DEVELOPING.md` | 构建、自检、`--render`、诊断开关、目录结构 | 贡献者 |
| `docs/CHANGELOG-ARCHIVE.md` | 把 README 表格里的历史段落全部移走（CHANGELOG.md 已有 1 MB，不必再搬） | 考古者 |

**验收标准**：README 首屏（不滚动）能看到"它是什么 + 怎么装 + 怎么用第一个功能"；`README.md` 最长行 ≤ 200 字符；`README.en.md` 与中文版章节一一对应（可用脚本比对标题数量）。

---

## 九、建议的文案与交互规范

### 9.1 术语表（唯一名 + 允许的解释性副标题）

| 概念 | 统一叫法 | 允许出现一次的别名 | 禁用 |
|---|---|---|---|
| 触发键 | 触发键 | — | 引导键、修饰键、前缀键 |
| 层 | 层 / 子层 | 图层（仅帮助页标题） | 图层（设置页） |
| Qbar | Qbar | 搜索面板（仅引导页首次） | Qbar 面板、搜索框 |
| 文本展开 | 别名替换 | 文本片段（仅设置页副标题） | 热字串、hotstring、snippet |
| 鼠标手势 | 鼠标手势 | — | 手势（单用，除"手势设置"固有名） |
| 文件对话框浮层 | 文件对话框浮层 | — | 浮条、文件搜索、对话框搜索栏 |
| 提示条 / 屏幕提示 | 提示条（Toast）/ 屏幕提示（OSD） | — | 通知、气泡 |
| 宏 / 脚本 | 宏；Lua 脚本（宏的一种） | — | 自动化、动作序列 |

### 9.2 按钮与确认动词

现有 13 个动词（`okText:` 统计）：删除 5 / 导入 3 / 清空 2 / 恢复本页默认设置 2 / 重启 / 覆盖恢复 / 覆盖 / 继续导出 / 现在重启 / 替换全部 / 恢复默认 / 开启 / 修复。**这是对的，继续保持**。补三条硬规则：
1. 确认按钮**重复操作动词**（"清空统计" → 确认按钮"清空"），不用"确定"。
2. 危险动作的取消按钮写"保留"或"不删"，不写"取消"（减少误点确认）。
3. 破坏性确认必须回答三问：**丢什么 / 留什么 / 能不能撤销**（现有 4 处已达标，作为模板）。

### 9.3 反馈通道分工

| 场景 | 通道 | 时长 | 备注 |
|---|---|---|---|
| 动作成功（<200ms 完成） | 提示条 Toast | 1.8s | 单槽覆盖，仅同优先级 |
| 动作失败 | Toast（Warn/Danger 色） | 4s | **不被 Success 覆盖** |
| 需要用户决策 | `AppDialog` | 模态 | 破坏性用 `ConfirmDanger` |
| 连续可调量（音量/亮度） | OSD 或系统横条 | 逐帧 | 二者只能出现一个 |
| >2s 的后台任务 | 常驻进度卡（`IndexProgressToast` 模式） | 直到完成 | 必须有"还能继续用"的暗示 |
| 页面级状态（同步/索引） | 页内状态行 | — | 不用 Toast 重复 |

### 9.4 键盘语义表

| 键 | 语义 | 禁止 |
|---|---|---|
| Esc | 关闭当前浮层且**不写配置**；多级时逐级返回 | 保存、完成、接受默认值 |
| Enter | 执行当前主操作（`IsDefault=True`） | 在多行文本框里提交 |
| Tab | 在结果列表内**补全**（Qbar 语义），在表单内前进 | — |
| 点击浮层外部 | 关闭并丢弃未提交输入 | 静默保存 |

---

## 十、产品级机会（不只打磨）

### P1（最高性价比）手势安全模式

**用户价值**：直接消灭 UX-01 这个"卸载第一理由"。新用户装完的第一周，手势处于"影子模式"：照常识别、照常显示名字，但**不执行动作**，只提示"识别到「关闭」——按 Caps+G 执行，或在手势页开启执行"。一周后或用户显式开启后转为正常模式。

**最小验证**：把 `GestureOptions` 加一个 `PreviewOnlyUntil`（日期），`GestureService` 执行前判断一次；埋点"影子期后开启率"。验证 2 周，看卸载率与手势开启率变化。改动约 1 个字段 + 1 个判断 + 1 条 Toast 文案。

### P2 状态与体检（"为什么没反应"一键答）

**用户价值**：本产品 80% 的差评会来自"按了没反应"（钩子被安全软件拦、管理员模式下 UIPI、索引未建完、同步失败）。现在这些状态分散在侧栏一行字、日志、托盘菜单。做一个「体检」页：四个灯（钩子 / 权限 / 索引 / 同步）+ 每个灯的可执行动作（"重装钩子""以普通权限重启""重建索引""测试连接"）。

**为什么现在能做**：`--selftest`（4429 项）、`--diag`、`--hooktest`、`CaptureSelfTest`、`HoldDrag.DragE2E` 全都已存在（`README.md:1178-1200`），只是没有 UI 化。

**最小验证**：先做只读版（4 个灯 + 复制诊断报告按钮），观察"打开体检页 → 复制报告"的次数；再接修复动作。

### P3 Qbar 收编所有搜索入口

**用户价值**：把 6 个搜索框变成 1 个（UX-06）。Qbar 加前缀语义（`>` 跳设置、`@` 搜设置项、`?` 帮助、默认执行），Ctrl+K 变成"打开 Qbar 的 `>` 模式"。用户只需要记一个键。

**最小验证**：先加 `>` 前缀（复用 `GlobalSearch` 数据源，`SearchPaletteWindow.xaml.cs:77` 已在用），统计前缀使用率；若 `>` 的周使用次数超过 Ctrl+K 的 50%，就把 Ctrl+K 改成别名。

### P4 配置配方（分享 / 交换）

**用户价值**：本产品真正的护城河是"别人调好的一套键位 + 手势 + Qbar 引擎"。现在只有整份 `.clpconf` 导入导出（`SettingsView.xaml` 的导入、`BackupView` 的按项导出）。做成"配方"：一个小文件（几 KB，含按键映射 + 手势 + Qbar 条目 + 说明/截图），双击导入时逐项预览"会改什么"。

**为什么现在能做**：按项导出、`.ipg` 手势导入导出（v1.5.2 曾做过又撤掉）、`GestureImport`、`SnippetPortable` 都在。

**最小验证**：先在仓库发 3 份官方配方（VSCode 开发者 / 剪辑 / 文员），README 链过去，看下载与导入次数；有数据再做应用内"配方库"。

### P5 30 天发现性运营（用已有数据）

**用户价值**：解决"用了 30 天不知道有 X"（第三节）。`UsageStats` 已经在记"动作排行 / 最近 7 天"，只需加一条规则引擎：如果某功能 14 天零使用且用户在用相邻功能，就在「快速上手」页顶部出一条"你还没试过鼠标手势"，附 20 秒的 GIF 与"开启"按钮。

**最小验证**：只对单一功能（手势）做一次，观察提示点击率。低于 10% 就说明"提示"不是解法，改回默认开启 + 安全模式（P1）。

---

## 十一、已记录问题的核验（不重复罗列，仅确认状态）

| 已记录项（`UI-CONSISTENCY-AUDIT-2026-12-03.md`） | 现在是否仍存在 | 备注 |
|---|---|---|
| 焦点可视化被 `FocusVisualStyle={x:Null}` 抹掉（10 处） | **仍存在**（10 处一处未少：`Controls.xaml:392/471/605/630/687/827/864/894/937/978`）；本次补充核验：`ToggleSwitch`/`CheckBox.Text`/`RadioButton` 三个模板的 `ControlTemplate.Triggers` 里只有 `IsChecked`/`IsMouseOver`/`IsEnabled`，**没有 `IsKeyboardFocused` 触发器**（`Controls.xaml:956-968`），即"关掉默认焦点框 + 也没补自绘"这件事完全没动 |
| 同一功能三个名字（Qbar / 搜索面板 / Qbar 面板） | **仍存在**，且**新增三组**（见 UX-08） | 英文侧同样存在（UX-18） |
| 20 种字号 / `Size.*` 使用 0 次 | **仍存在**；本次新增"6.5 DIP"档（`KeysView.Layers.cs:257`） | 已记录的 20 种未含 6.5/8.5 |
| 图标字体 74 处字面量 | 仍存在（`grep "Segoe Fluent Icons"` 仍为字面量写法） | — |
| 四种主色蓝 | 仍存在（`Light.xaml:15/53` 等） | — |
| 圆角 6/8/12/16、阴影 6 种、标题栏 46/48/56 | 仍存在（`QbarWindow.xaml:4,16` 仍为 8；`QbarExpandWindow.xaml:4` 的 `CaptionHeight="46"`、`MainWindow.xaml:230` 的 56） | 新增一例：`SearchPaletteWindow` 阴影 26 |
| `MainWindow` 1240×800 在 1366@125% 超屏 | 仍存在；且「按键映射」页会**主动把窗口撑更大**（UX-09） | — |

---

## 十二、本次审查的边界

- 未运行程序，所有"用户感受"是基于代码路径的推断，不是实测录屏；涉及动画/手感的判断（如 `OPTIMIZATION-DONE-2026-12-03.md` 里手势预判搬到线程池、Qbar 液态磨砂、OSD、滚动节拍）**不在本次结论内**——它们的收益需要真机会话验证。
- 对 `OPTIMIZATION-DONE-2026-12-03.md` 的可感知影响评估：本轮 27 项里，**只有 3 项用户能直接感知**——G1/G2（长笔画更跟手）、S3（高刷屏滚动更顺）、L3/L4/L5（Qbar 玻璃在混合显卡/HDR/竖屏上从"黑着"变成"能用"）。其余是同一手感下的 CPU/内核调用优化，用户不会说"变快了"，只会说"不卡了"。因此**不建议把这一轮写成"体验提升"对外宣传**，它对留存的影响接近于零；真正影响留下来的是 UX-01/02/03。
- 本报告未覆盖：多语言 RTL、Windows 10 旧版本（1809）下的具体控件渲染、真实 DPI 混合多屏。

---

## 附录：本次审查用到的可复现命令

```bash
# 翻译覆盖率（XAML 侧；同时覆盖 {loc:T '带引号'} 与 {loc:T 无引号} 两种写法）
python - <<'EOF'
import json,re,glob,os
en=json.load(open('src/InputPlus.Localization/Assets/Lang/en-US.json',encoding='utf-8'))
pat=re.compile(r"\{loc:T\s+(?:'([^']*)'|\"([^\"]*)\"|([^'\"]+?))\}\s*\}?")
used={}
for p in glob.glob('src/InputPlus/**/*.xaml',recursive=True):
    if os.sep+'obj'+os.sep in p: continue
    for m in pat.finditer(open(p,encoding='utf-8-sig',errors='ignore').read()):
        k=(m.group(1) or m.group(2) or m.group(3) or '').strip()
        if k: used.setdefault(k,p)
miss=[k for k in used if k not in en]
print(len(used), len(miss))   # 1182  245
EOF

# 硬编码中文
grep -rn 'Text="[^"{]*[一-龥]' --include=*.xaml src/InputPlus/UI
grep -rn '\(Text\|Content\|Title\) *= *"[^"]*[一-龥]' --include=*.cs src/InputPlus | wc -l

# 无障碍
grep -rn "AutomationProperties" --include=*.xaml src/InputPlus/UI | cut -d: -f1 | sort | uniq -c

# 手势默认值
python -c "import json;from collections import Counter;d=json.load(open('src/InputPlus/Assets/gestures-builtin.json',encoding='utf-8-sig'))['Gestures'];print(len(d),Counter(x['Button'] for x in d),Counter(x['Enabled'] for x in d))"
```
