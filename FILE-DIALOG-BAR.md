# FILE-DIALOG-BAR

在**任意第三方程序**的「打开 / 保存」对话框下沿浮出一条与 qbar 同风格的搜索栏：
输入关键词 → 选中文件 → 回车，文件被这个对话框接受，对话框照常返回。

- 代码根：src/InputPlus/Core/FileDialog/、src/InputPlus/UI/Windows/FileDialogBarWindow.xaml(.cs)
- 设置页：Qbar 面板 →「文件对话框浮层」
- 诊断：--dialogprobe（控件清单 + 判型）、--filedialog-e2e（真对话框回填矩阵）、
  --dialog-search（只跑搜索链路：索引开没开、为什么 0 条）、--selftest

---

## 1. 非目标

- 只处理文件/文件夹对话框；资源管理器窗口（CabinetWClass）只判型、不挂浮层。
- 不做 QuickSwitch / 在资源管理器里跳目录。
- 不常驻全局键盘钩子（只在焦点阶梯第 4 级临时装，15 秒无输入即卸）。
- 不注入第三方进程（UIA 走跨进程 COM，键盘走 SendInput）。

## 2. 五层与数据流

~~~
 WinEventHook(OUTOFCONTEXT|SKIPOWNPROCESS)        300ms 顶层枚举（兜底）
        │                                               │
        └──────────────► FileDialogWatcher ◄────────────┘
                         │ Appeared / BoundsChanged / Destroyed（同 HWND 500ms 去抖）
                         ▼
                    DialogProbe.Children ──► DialogClassifier.Classify   （纯函数，a→e 命中即停）
                         │                          │
                         │                          ▼
                         │                 DialogPolicy.ShouldAttach   （总开关/类型/进程禁用，判定阶段短路）
                         ▼                          │
                 DialogSearchProvider               │ 允许
                  （QbarSearchEngine）               ▼
                         ▲                 FileDialogBarWindow（唯一一套浮层）
                         │                   · owner=对话框，TOOLWINDOW|NOACTIVATE
                         │                   · 钉在对话框下沿外侧、16ms 合帧跟随、40–48px
                         │                   · 焦点阶梯 5 级、Esc 只隐藏
                         │                          │ 用户回车/点击
                         │                          ▼
                         │                 DialogBackfill.Submit（STA 线程）
                         │                   · UIA ValuePattern → 键盘+剪贴板
                         │                   · 提交 → 2s 内校验对话框反应 → 最多重试 1 次
                         │                          │
                         └──────── 记录 ◄───────────┘
                              DialogRecorder（JSONL，surface=file_dialog:<exe>）
~~~

层间约定：

| 层 | 对外唯一接口 | 不认识什么 |
| --- | --- | --- |
| Watcher | FileDialogWatcher.Appeared/Destroyed/BoundsChanged | 判型、UI、回填 |
| Classifier | DialogClassifier.Classify(className, children)、DialogPolicy.ShouldAttach(...) | 窗口创建、输入 |
| Bar | FileDialogBarWindow.ShowFor/UpdateBounds/SetRows/HideBar | Win32 子控件、回填 |
| Backfill | DialogBackfill.Submit(dialog, classification, item, options) | 搜索、浮层 |
| Recorder | DialogRecorder.Record/RecentSelections | 其它一切 |

编排在 FileDialogBarService（AppHost.FileDialogBar）：订阅 Watcher、开关与热键、把 Bar 的
QueryChanged/CommitRequested/Dismissed 接到搜索与回填。

## 3. 判型表（禁止按 exe 名写分支）

| 顺序 | 条件 | 结果 |
| --- | --- | --- |
| a | 类名 #32770 + 子窗口含 DirectUIHWND 或 SHELLDLL_DefView | **FileDialog / VistaDialog**（IFileDialog） |
| b | 类名 #32770 + ComboBoxEx32 + Edit | FileDialog / LegacyDialog（GetOpenFileName） |
| c | 类名 #32770 + ShellNameSpace Control 或 SysTreeView32 | FolderDialog / FolderPicker |
| d | CabinetWClass / ExploreWClass + SHELLDLL_DefView | ExplorerWindow（占位，不挂 Bar） |
| e | 其它 | Unknown（放弃） |

**顺序不能换**。实测 WinForms「另存为」同时有可见的 DirectUIHWND 和**不可见**的
ComboBoxEx32/ComboBox/Edit id=0xA205（地址栏），b 先判会把 Vista 对话框认成老式。

实测控件（--dialogprobe 输出，Win11 24H2 / 96dpi）：

~~~
#32770  title="InputPlus DialogProbe Test"
  DUIViewWndClassName
  DirectUIHWND            (多个)
  SHELLDLL_DefView        id=0x0461
  Edit                    id=0x03E9  ← 文件名框（=1001，UIA AutomationId 1001）
  NamespaceTreeControl / SysTreeView32 id=0x0064   ← 导航窗格
  Button                  id=0x0001  text="&Save"
  Button                  id=0x0002  text="Cancel"
  ToolbarWindow32         id=0x03E9  text="Address: ..."
  ComboBoxEx32/ComboBox/Edit id=0xA205  visible=False  ← 地址栏，判型时必须忽略
  → FileDialog / VistaDialog
~~~

选文件夹模式（Win11 FolderBrowserDialog）与保存对话框的控件结构**完全一样**，
区别只在 UIA：编辑框 Name 是「文件夹:」、AutomationId 1152。DialogUia.IsFolderPicker
负责这个区分，回填据此选「回车」还是「选择文件夹」。

## 4. 回填：三条路线

### 4.1 Vista 家族（UIA 优先）

1. DialogUia.TrySetValue：按 AutomationId 1001（+100）、Name 含「文件名/File name」（+60）、
   文件夹模式含「文件夹/Folder」（+60）、排除「搜索/地址」（-80/-40）打分选编辑框，
   ValuePattern.SetValue(完整路径)。
2. 聚焦：TryFocus → 失败 ClickEdit（GetWindowRect 中心 → SetCursorPos → 点击；物理像素）。
3. 提交：文件目标回车；文件夹目标回车进目录 → UIA 按名字 Invoke「选择文件夹」→ 失败点 ControlId=1 的按钮。
4. 校验：2 秒内「对话框已关闭」/「弹出了确认框」/「文件夹框内容被清空」→ 成功，否则退键盘路线。

### 4.2 键盘 + 剪贴板（所有路线的兜底）

FocusEdit → Ctrl+A → ClipboardPaster.TryPaste(path)（内部备份/还原+序号守卫）→ 等 150ms →
提交 → 校验。失败等 120ms 重试 **1 次**，不再多按回车（多按会被当成「取消/重复提交」）。

### 4.3 老式 comdlg32 与 FolderDialog

老式走 editor 路线（edt1=0x0480、cmb13=0x047C 仅作兜底），文件夹走键盘路线 +
「选择文件夹」。**不做跨进程 WM_SETTEXT**：DirectUI 自绘控件不认，老式对话框还会校验内部状态。

### 4.4 用户可见行为（1.3.5）

- 自动显示：宽度是对话框的 **3/5**（面板本体，窗口含左右阴影略宽），水平居中；**始终贴住对话框下端**。
  下方空间够时在下方（输入在上、列表向下）；不够时收进对话框内侧底部（输入在下、列表向上），不会翻到上方。
  接触边 **gap=0、直角**，外侧两角圆角；不挡输入框，列表/浮层最大高度 320px。
- 右侧三个按钮（收藏/历史/菜单）与推荐文件夹 chip 的语义见 [QUICK-SWITCH-BUTTONS.md](QUICK-SWITCH-BUTTONS.md)。
- 结果行显示**资源管理器同款图标**（shell 图标 + 快捷方式叠加箭头），异步加载，未到时先显示通用字形。
- 出现就接管键盘（v1.7.107 起默认）：浮层一显示就走焦点阶梯把键盘接过来并聚焦输入框，
  键盘打的字直接落进搜索栏。
  抢不到键盘时**不隐藏浮层**，退回带 `WS_EX_NOACTIVATE` 的"只显示"，脚注行写
  「没抢到键盘：点一下搜索栏就能打字」。
  想先在对话框里改文件名的用户，可以在设置里取消「浮层出现就接管键盘」。
  （1.3.5–1.7.106 是反过来的：固定 `WS_EX_NOACTIVATE` 起步，必须先用鼠标点一下输入框。）
- Enter = 写入对话框；Alt+Enter = 不碰对话框，直接在资源管理器里选中；回填失败自动定位文件所在文件夹。
- **写入成功不收起浮层**（1.7.111）：对话框还开着就留着，状态行写「已写入：文件名」，
  4 秒后自动让位给快捷键提示；同时把键盘**还给对话框**（浮层退回"只显示"），
  用户可以直接去点「打开 / 保存」或自己改文件名，点一下浮层还能接着搜下一个。
  只有对话框真的关掉了才收起。
  （1.7.110 及以前是写成功就无条件收起。而回填恰好发生在"对话框就是前台"的时刻，
  收起之后不会再有新的 `EVENT_SYSTEM_FOREGROUND`、也没有别的触发器，
  浮层就再也不回来 —— 用户看到的是「用一次就消失，除非点一下文件名框」。）
- 热键被别的程序占用时自动尝试 `Ctrl+Shift+Alt+F` / `Ctrl+Alt+Shift+F` / `Ctrl+Alt+D`，失败只记日志（不影响自动显示）。

### 4.5 红线相关

- UIPI：InputSender.IsForegroundHigherIntegrity() 为真 → 直接记失败日志，不尝试任何绕过。
- 剪贴板：只走 ClipboardPaster，它保证备份/还原；还原失败只写日志。
- 失败：一律 BackfillOutcome.Fail + 日志 + 浮层状态行，不弹模态框。

## 5. 焦点阶梯

**判据是"焦点在不在浮层"，不是"我是不是前台窗口"**（1.7.108 起）。
两者会分家：浮层是对话框的 owned window 时，`SetForegroundWindow` 往往只把前台/激活
带到 owner 链上，`GetForegroundWindow()` 返回浮层，键盘焦点却仍留在对话框线程的输入队列里 ——
用户看到的就是「前台明明是这个搜索栏，打出来的字全进了下面的文件名框」。
所以每一级都必须补 `SetFocus` 并用 `GetGUIThreadInfo(本线程).hwndFocus` 复核，
焦点不在浮层这一级就不算成功。

**还不够**（1.7.109）：`SetFocus` 只改"本队列里谁收键"，改不了"键盘送到哪个队列"。
判据必须是两条同时成立：

| 条件 | 判据 | 管什么 |
| --- | --- | --- |
| ① | `GetForegroundWindow()` 的线程 == 本线程 | 键盘被送进**哪个**输入队列 |
| ② | `GetGUIThreadInfo(本线程).hwndFocus` 是浮层 | 队列里**谁**收键 |

只查 ② 会在"`SetForegroundWindow` 被前台锁挡住、但 `SetFocus` 照旧成功"时误判成功 ——
那正是用户看到的现象。缺任何一条都继续降级。

| 级 | 动作 | 结果 |
| --- | --- | --- |
| 1 | `SetForegroundWindow` + `SetActiveWindow` + `SetFocus`(浮层)，10ms × 8 拍轮询复核焦点 | Foreground |
| 2 | `AttachThreadInput(前台线程, 本线程)` 后重做第 1 级，再 detach | AttachThreadInput |
| 3 | `InputSender.Tap(VK.Menu)` 模拟 Alt 解锁前台限制后重做第 1 级 | AltTap |
| 4 | 临时 WH_KEYBOARD_LL：字符/退格/回车/Esc 重定向进 Bar（**return 1 吞掉原按键**，不会再漏进对话框），状态栏「已接管键盘：直接输入关键词」；15s 无输入自动卸 | NeedsKeyboardHook |
| 5 | 仍失败：去掉 NOACTIVATE 后仍拿不到焦点 → **退回只显示**，脚注行写「没抢到键盘：点一下搜索栏就能打字」，浮层不隐藏 | （降级成功，不是失败） |

抢到之后还有一层**焦点看守**（`ArmFocusGuard`，120ms × 8 拍 ≈ 1 秒）：对话框常在显示后
把自己的输入框重新设成焦点，把刚抢到的顶回去。看守发现焦点被顶走 → 前两拍重抢一次 →
仍不行就转第 4 级直通。用户一开始打字（输入框非空）立即停手。

**抢了要还**：`HideBar()` 里若这次确实抢过键盘，会用 `SetForegroundWindow(_dialog)`
把前台还给对话框（1.7.109）。不还的话，按 Esc 关掉浮层后前台会落到 z 序里的下一个窗口
（实测有时直接是 0），用户接着在对话框里打字就打给了别人。


## 6. 配置（AppSettings.FileDialogBar）

| 键 | 默认 | 说明 |
| --- | --- | --- |
| Enabled | true | 总开关；关掉即卸载 watcher/热键/定时器/浮层 |
| ShowOnAppear | true | 对话框一出现就显示（1.3.5 起默认开；老配置迁移一次） |
| TakeKeyboardOnShow | true | 浮层出现就把键盘接过来（1.7.107 起默认开，直接打字搜索）；关掉 = 只显示，点一下输入框才打字 |
| ShowOnHotkey | true | 按热键显示（默认，避免打扰） |
| Hotkey | Ctrl+Alt+F | 空串 = 关闭热键 |
| Types | FileDialog=true / FolderDialog=true / ExplorerWindow=false | 按类型开关 |
| DisabledProcesses | 空 | 进程名（小写 exe）禁用 |
| UiaBackfill | true | Vista 家族先走 UIA |
| InjectCom | false | COM 注入备选路线开关（见限制） |
| MaxResults | 200 | 结果上限（虚拟化列表） |
| BarHeight | 44 | 40–48 |
| PollFallbackMs | 300 | 顶层枚举兜底间隔；0 = 关闭 |

## 7. 已知限制（如实记录）

1. **老式 comdlg32 家族在 Win11 上无法复现**：即使 AutoUpgradeEnabled=false，系统仍给出 Vista 对话框。
   判型规则 b 与 editor 路线已实现并有自检，但没有真机证据。
2. **>260 字符路径**：本机未启用长路径策略，系统弹确认框后拒绝。浮层已给出路径并提交，
   是否接受取决于目标程序与系统策略，属于系统行为。
3. **COM 注入备选路线未实现**：InjectCom 只是开关占位。理由：UIA 路线已覆盖实测的全部
   Vista 对话框；注入要编 x86/x64 两个 DLL + 两个宿主进程，风险/收益不划算（参考实现也把它当兜底）。
4. **跨会话/远程桌面**：WinEventHook 在跨会话时可能丢事件，靠 300ms 顶层枚举兜底；
   但跨会话 UIA/输入不可用，按失败记日志。
5. **提权目标**：遵守 UIPI，直接判定不可用，不绕过。
6. **浮层可见性未自动化**：见 ACCEPTANCE.md 的 11–17，附手工步骤。

## 8. 实测兼容性清单

| 程序 / 对话框 | 家族 | 结果 | 证据 |
| --- | --- | --- | --- |
| WinForms SaveFileDialog（PowerShell 独立进程） | Vista | 通过：判型 + 探测 | --dialogprobe，logs\dialog-probe.txt |
| WinForms 保存对话框 + UIA | Vista | 通过：返回目标路径（含中文/空格/括号/emoji） | --filedialog-e2e 用例 1 |
| WinForms 保存对话框 + 键盘（UIA 关闭） | Vista | 通过：返回目标路径 | 用例 2 |
| AutoUpgradeEnabled=false 保存 | 仍 Vista | 通过：返回目标路径 | 用例 3 |
| WinForms FolderBrowserDialog | Vista + 文件夹模式 | 通过：返回目录 | 用例 4（修 IsFolderPicker 后） |
| 记事本「另存为」（真机、非 e2e） | Vista | 通过：浮层自动出现在下沿、输入 test 出 200 条结果、不挡保存按钮 | 1.3.5 真机截图与 app.log |
| >260 字符路径 | Vista | 预期内失败：系统拒绝 | 用例 5 |
| 微信 / 企业微信 / Edge / 记事本 / IDM | — | 未在本机自动实测 | 手工步骤见 ACCEPTANCE.md 1–5 |

> 这些程序用的都是同一套系统对话框（#32770 + DirectUIHWND 或 comdlg32），
> 判型与回填路径不依赖 exe 名；但「没跑过就是没跑过」，验收表里按未实测记。

## 9. 诊断与复现

~~~powershell
# 1) 打开任意程序的「另存为」，然后：
InputPlus.exe --dialogprobe          # 控制台 + 数据目录\logs\dialog-probe.txt

# 2) 回填矩阵（会真的操作 5 个对话框；不需要浮层）
InputPlus.exe --filedialog-e2e       # logs\filedialog-e2e.txt，退出码 0 = 全通过

# 3) 只跑搜索链路（不建浮层、不开对话框）：索引开没开、这次为什么 0 条
InputPlus.exe --dialog-search "报表"          # %TEMP%\clp-dialog-search.txt，退出码 0 = 有结果
InputPlus.exe --dialog-search "src" --folders

# 4) 自检（含判型/策略/记录/搜索/热键校验）
InputPlus.exe --selftest
~~~

搜索层有一个**不属于"搜索结果"的前置条件**：文件索引是**按需打开**的
（启动只 `QbarIndex.Arm()` 上膛，状态写"索引按需加载"）。浮层必须在第一次非空查询时
自己 `QbarIndex.Start()`，否则 `Ready` 恒为 false、`Backend="off"`、结果恒 0 条 ——
v1.7.106 之前就是这样，用户看到的是"输入什么都没反应"。
打开是后台的：浮层用一个 250ms 的短定时器等 `Ready` 后拿**输入框里现在这句话**重查，
不许在界面线程上阻塞（那条线程的预算只有 80ms）。

设置页复现：Qbar 面板 → 右栏最下方「文件对话框浮层」。
