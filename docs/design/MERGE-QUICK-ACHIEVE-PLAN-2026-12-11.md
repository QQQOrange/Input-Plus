# 把 Quick Achieve 全部功能并入 Input-Plus：架构方案与迁移路线

- 日期：2026-12-11
- 作者：高见远（架构师）
- 状态：**待评审（已过红队审查，见 §14）**——§1–§13 为原方案（F），§14 是对它的对抗性复核与修正（F′），**冲突时以 §14 为准**。本文只探讨方案，不含实现；未改动任何 `.cs/.rs/.xaml/.js/.csproj`
- **F′ 相对 F 的实质变更（一句话）**：Q3 前置到第 0 天、阶段 0.5 升为默认路线、6 项能力权威源判回 IP、砍 2 个不该迁的窗口、内核抽取上调至 23–35（依据只取 `build()` 语义，不取命令数量）、数据迁移独立成 11–19 人日。详见 §14.0；数字勘误见 §14.10
- 评审对象：Input-Plus `v1.8.16`（`src/InputPlus/InputPlus.csproj:31`） / Quick Achieve `v3.0.8`（`Cargo.toml:6`）
- 证据约定：**[已核实]** = 本次读过源码/量过文件，附 `路径:行号`；**[推断]** = 由已核实事实外推，给出推导链；**[需实验]** = 必须在本机跑一条命令看结果才能定论，附验证方法

---

## 零、结论先行（200 字内）

**推荐：方案 F「共享产物 + 双壳」** = 方案 C（Rust 内核下沉 `qa-core`，一条 JSON 命令通道）⊕ 方案 B（内容型界面用 WebView2 原样复用 QA 的 45,881 行前端）。
**一句话理由**：QA 值钱的是"内核踩坑记录 + 前端三年迭代"这两件**产物**，不是它的 exe；把产物做成单一来源、让两个壳去消费，「每版付 1–2 人日」才能变成「**后端 0 行 / 内容页 0 行 / 原生表面按需**」（三栏口径，§4.五）。
**第一阶段三件事**：① 修掉 `convert-qa-engines.py` 的硬编码路径，并在 CI 加「重生成后 diff 必须为空」的漂移门；② 建 `qa-core` 与单一 `qa_call` ABI；③ 立规矩——**QA 的新功能不许再用 C# 重写**。
**但不要等 F 做完才用**：先走**阶段 0.5**（E-headless 桥 + Web 表面，10–15 人日），用户在第 **13–20 人日**就拿到「QA 全功能」，且这批上层产出在转 F 时**零作废**（§4.E′、§7）。
**两个边界先说死**：① 横条/网格页/Qbar **永久 WPF**，不分层窗口当不了 WebHost（§8.3）；② 设置页**一个现有 View 都不网化**，只**新增 2 屏 Web**（`engines`/`extras`，IP 今天根本没有），所以改造面是 **2–3 人日**而不是 20–30（§5.3）。

---

## 一、先把话说清楚：什么叫"糟糕"

用户的原话是「并入方式非常糟糕」。这句话可以被翻译成一个可检验的判断：

> **同一份产品能力，在两个仓库里各有一套实现，而两套实现之间没有任何机械化的同步机制。**

现有并入方式（下称**方案 A**）的本质是：**逐功能把 QA 的 Rust 逻辑用 C# 重写一遍，只在"纯计算、无 UI"的部分保留 Rust 内核（cdylib）**。这不荒谬——`src/ipqa/src/lib.rs:1-60` 那段模块注释把理由写得很清楚（"用 C# 重写一遍等于把这些踩坑记录清零重踩一次"），IP 也确实靠这个把 OCR/翻译/识图/抠图/二维码这块最脏的活省下来了。

问题在于：**这条原则只覆盖了 QA 的 15%，另外 85% 走的是反面做法。**

| QA 资产 | 体量 | 现并入方式 | 结果 |
|---|---|---|---|
| Rust 内核（识图/翻译/OCR/抠图/二维码/编码/加解密） | 14,097 行（`src/ipqa/src/*.rs` 15 文件，其中约 1.6k 是封装层 `lib.rs`；对应 QA 原模块约 11.5k 行） | ✅ 编成 `ipqa.dll` 复用 | 这一块是**对的**，14 个导出全部用上（`Core/Qa/QaNative.cs:14`） |
| Rust 其余模块（bar/grid/clip/fav/icon/selection/settings/webdav/update…） | 约 **62,000 行**（74,111 减去已搬运的内核） | ❌ 用 C# 重写 | 双实现漂移 |
| 前端（settings/bar/ocr/trans/iconedit/region/gridpreview/qr…） | **45,881 行**（`ui/*.js|html|css`，24 文件；其中 **HTML/JS 38,200 行**，CSS 7,681 行） | ❌ 用 XAML 重画 | 双实现漂移 × 两套设计语言 |
| 引擎表 / 图标 | 777 条 / 399 图标 | ⚠ 一次性脚本搬进 `Assets/` | 静默过期 |

一句话：**内核被复用了，界面和行为被复制了。** 复用的那部分零成本，复制的那部分永久收税。

> **配套文档**：逐功能的事实基线见 `docs/design/QA-FEATURE-MATRIX-2026-12-11.md`（产品，325 行，一行一个用户可感知功能点，状态 ✅/◐/❌ + 并入码【W】/【K】/【D】/【N】）。本文**不重复**那张表；相反，§7 阶段 0 的「覆盖矩阵脚本」应当**从那张表生成**，而不是另写一份——两份手工维护的矩阵必然立刻发散。

---

## 二、现状基线（全部实测量过，供后面所有估算用）

### 2.1 Input-Plus（宿主）

| 指标 | 数值 | 证据 |
|---|---|---|
| 版本 / TFM | 1.8.16 / `net10.0-windows`（TargetPlatformVersion=7.0） | `InputPlus.csproj:22,31` [已核实] |
| 发布形态 | `PublishSingleFile=true` + `SelfContained=false` + `IncludeNativeLibrariesForSelfExtract` | `csproj:79,84,96` [已核实] |
| 产物 | `dist/1.8.16/InputPlus.exe` = **24,184,431 B（23.06 MiB）** | `ls -la` [已核实] |
| C# | **531 个文件 / 232,942 行** | 脚本统计 [已核实] |
| XAML | 68 个文件 / 16,837 行 | 同上 [已核实] |
| 窗口 | `UI/Windows` **100 个文件 / 42 个 `.xaml`**（28,530 行 C# + 5,847 行 XAML）；`UI/Views` **43 个文件 / 17 个 `.xaml`**（24,672 行 C# + 8,927 行 XAML） | `ls`+统计 [已核实] |
| 自检 | **66 个 `SelfTest.*.cs` / 40,208 行 = 全仓 17.3%**；`Check(` 出现 **4,349** 次（README 写"4429 项左右"） | 脚本统计 + `README.md:1182` [已核实] |
| 原生库 | `ipidx` 2,991 / `ipglass` 2,492 / `iphook` 1,339 / `ipqa` 14,097 行 | 脚本统计 [已核实] |
| 冷启动 | **中位数 718 ms**（ReadyToRun 关掉：718→716，无收益但省 2.06 MB） | `csproj:70-77` [已核实] |
| Release 硬拦 | 四个 dll 缺任何一个直接 `<Error>` | `csproj:201,210,220,230` [已核实] |
| 内存姿态 | `System.GC.ConserveMemory = 5` | `csproj:241` [已核实] |
| 多进程 | 已有「钩子宿主」独立进程（命名管道 IPC） | `UI/AppHost.HookHost.cs:388-448` [已核实] |
| **无 WebView2** | 刻意不带平台版本，避免 25.7 MB WinRT 投影 | `csproj:5-13` [已核实] |

### 2.2 Quick Achieve（被并入方）

| 指标 | 数值 | 证据 |
|---|---|---|
| 版本 / 栈 | 3.0.8 / Rust + `wry 0.57` + `tao 0.37`（**不用 Tauri**） | `Cargo.toml:5,32-35` [已核实] |
| 产物 | `QuickAchieve.exe` = **7,657,984 B（7.30 MiB）** | `ls -la` [已核实] |
| Rust | 60 个模块 / **74,111 行**；`main.rs` **19,684**、`config.rs` 9,100、`win.rs` 5,554、`t.rs` 2,879 | 脚本统计 [已核实] |
| 前端 | **45,881 行** / 24 文件（HTML/JS **38,200** + CSS 7,681）；`settings.js` 13,332、`bar.js` 7,160、`settings.css` 4,567、`settings.html` 4,492、`ocr.html` 2,442 | 脚本统计 [已核实] |
| 命令面 | `generate_handler![…]` 里 **146 条命令** | `src/main.rs:14414` [已核实] |
| 建窗点 | **15 处** `WebviewWindowBuilder::new`，label：`bar/settings/ocr/trans/region/iconedit/qr/qrgen/picker/toast/update/lock/probe` | 全仓 grep [已核实] |
| 前端契约 | 全站只依赖 3 个 API：`invoke` / `listen` / `getCurrentWindow` | `src/bridge.js:1-20` [已核实] |
| 内置服务 | `qs://` 自定义协议，内嵌 HashMap 优先、磁盘 `ui/` 兜底 | `src/t.rs:1786-1845` [已核实] |
| 输入钩子 | 同时装 `WH_MOUSE_LL` + `WH_KEYBOARD_LL` | `src/hook.rs:846-847` [已核实] |
| 自启 | 注册表 Run + **计划任务 `ONLOGON` + `HIGHEST`**（提权路径） | `src/autostart.rs:23,63` [已核实] |
| 自更新 | `MoveFileEx` 改名 → 替换 → 回滚 三段舞 | `src/update.rs:32-41` [已核实] |
| 性能基线 | 启动到托盘 **827 ms** / 工作集 43.6 MB / 私有 12.3 MB / 24 线程 / 455 句柄 | `tools/perf-baseline.json` [已核实] |
| 发布史 | CHANGELOG 里 **158 个版本** | `grep -c "^## " CHANGELOG.md` [已核实] |

### 2.3 两边的节奏（这是全部经济账的前提）

| | 最近窗口 | 版本数 | 折合 |
|---|---|---|---|
| QA | 2026-12-03 → 12-08（6 天） | 11 个（v3.0.1→v3.0.8） | **≈ 1.8 版/天** |
| IP | 2026-12-10 → 12-11（约 30 小时） | 12 个（v1.8.5→v1.8.16） | **≈ 10 版/天** |

**同一个人，两条产品线，一天几十次提交。** 在这个节奏下，"每发一版手工同步一次"在算术上就不成立——这不是勤快能解决的问题，是结构问题。

---

## 三、现有并入方式"糟"在哪：八条，逐条量化

### 3.1 双实现漂移面：同一件东西写了两遍

| 能力 | QA 实现 | IP 实现 | 重复量 |
|---|---|---|---|
| 划词横条 | `ui/bar.js` 7,160 + `bar_geo/bar_items/bar_lifecycle/bar_show` | `Core/Bar` **24 文件 / 5,599 行** + `UI/Windows/BarGridWindow*`、`SelectionBarWindow` | 双方各 ~7k | 
| 搜索/启动器 | `ui/index.html` + `grid_cmds` + `engines.rs` | `Core/Qbar` **25 文件 / 15,985 行** | IP 侧尤其重 |
| 设置面板 | `settings.html` 4,492 + `settings.js` 13,332 + `settings.css` 4,567 | `UI/Views` 43 文件 / 24,672 行 C# + 8,927 行 XAML（17 个 `.xaml` 分节页 + `SettingsView` 外壳） | **~23k vs ~33k** |
| OCR 结果页 | `ocr.html` 2,442 | `OcrResultWindow.xaml(.cs)` | 小 |
| 翻译页 | `trans.html` 888 | `TranslateWindow` | 小 |
| 图标编辑 | `iconedit.html` 1,211 | `IconEditorWindow` | 小 |
| 网格页 | `gridpreview.html` 458 | `GridPagesWindow` + `BarGridWindow.Pages.cs` | 小 |
| 二维码 | `qr.html` 478 + `qrgen.html` 360 | `QrWindow` | 小 |

**这不是"重复"，这是"两份各自演进的产品"。** 硬证据：用户为了让横条"看起来像 QA"，用了 **v1.8.12 → v1.8.16 四个版本**（`docs/prd/2026-12-11-bar-align-quickachieve.md:1`；`git log`：v1.8.12 22:48 / v1.8.13 23:06 / v1.8.14 23:24 / v1.8.15 00:13 / v1.8.16 02:31）来追平一个面板的观感。**这 4 个版本就是"漂移税"的发票。**

### 3.2 资产搬运：一次性脚本 + 无溯源 + 无门禁

```
src/InputPlus/tools/convert-qa-engines.py:13-14
SRC = r"D:/Local AI/git/Quick Achieve 源代码/ui/data/engines.json"
DST = r"D:/Local AI/git/Input-Plus源代码/src/InputPlus/Assets/bar-engines.json"
```
[已核实] 三个致命点：
1. **写死开发机绝对路径**——和 csproj 里记录的那次事故是同一类：*"此前它靠一条写死的开发机路径（`D:\Local AI\git\Quick Achieve 源代码\...`）兜底，在发布版上必然落空，表现是横条图标全变成字母徽标，而且一个字都不报"*（`csproj:105-112` 附近注释）。
2. **产物 `Assets/bar-engines.json`（184,567 B）被提交进仓库**，没有源提交号、没有 sha256、没有版本戳。[已核实] 头部只有 `{"version":1,...}`。
3. **CI 从不运行它**。`.github/workflows/build.yml` 里没有任何 `bar-engines` / `qa-icons` 字样 [已核实]。所以 QA 加一条引擎 → IP 那份**永远不变**，而且不会有人知道。

同类问题：`tools/pack-qa-icons.ps1` 把 399 个图标打进 `qa-icons.zip`（774,135 B），因为文件名含中文与全角括号（`csproj:122-128`）。这个理由成立，但代价是——**图标集合被冻结在打包那一刻**。QA 换一个图标，IP 永远显示旧图标或退化成字母徽标，且静默。

### 3.3 UI 交互与视觉的必然漂移（且不可自动检测）

两套设计语言的原子不同：
- QA：CSS 变量令牌（`ui/theme.css` 210 行 + `settings.css` 4,567），改一个变量全站变。
- IP：WPF `Theme/*.xaml`，令牌要靠 `Theme/Controls.xaml`（1,351+ 行）与 `ThemeMetrics.cs` 映射。

同一条需求（"胶囊高度 26px、激活态换色"）在两边是两份实现、两个可验证面。IP 有离屏渲染截图自检（`UI/RenderTools.cs`），QA 有 jsdom 断言（`tools/test-ui.js`）——**两套断言永远测不到对方。**

### 3.4 体积与启动：两个 exe 都在付重复的钱

| | 现在 | 说明 |
|---|---|---|
| 用户磁盘占用 | 23.06 + 7.30 = **30.36 MiB** | 两个 exe，功能重叠约 70% |
| IP 内被"搬进来"的 QA 资产 | `ipqa.dll` ~2.8 MB + `qa-icons.zip` 0.77 MB + `bar-engines.json` 0.18 MB ≈ **3.7 MB** | 这些资产**只能靠发一次 IP 版本才能更新** |
| 启动 | IP 718 ms / QA 827 ms | 量级相同，说明两边的启动钱花在类似的地方（WPF 初始化 vs WebView 初始化） |

### 3.5 QA 的后续迭代无法回流（这是最贵的一条）

用 git 实测最近 7 个版本，看**每次发布到底改了什么**：

| 版本 | UI 改动（行/文件） | Rust 改动（行） |
|---|---|---|
| v3.0.7→v3.0.8 | 78 / 1 | 239 |
| v3.0.6→v3.0.7 | **0 / 0** | 123 |
| v3.0.5→v3.0.6 | **0 / 0** | 197 |
| v3.0.4→v3.0.5 | 387 / 11 | 4,389 |
| v3.0.3→v3.0.4 | **0 / 0** | 271 |
| v3.0.2→v3.0.3 | **0 / 0** | 23,050（t.rs 大重构） |
| v3.0.1→v3.0.2 | 52 / 1 | 133 |

[已核实] **稳态版本（去掉两次重构）是"Rust 130–270 行 / UI 0–80 行"**，而且**7 个版本里有 4 个完全没碰 UI**。

结论很锋利：
- 这些版本里 90% 是**后端 bug 修复与边界处理**（超时、脱敏、验签、路径校验、异步化）。
- 在方案 A 下，这 130–270 行每一行都得由人**读懂 → 判断 IP 是否有对应位置 → 用 C# 重写 → 补自检**。
- 在方案 C 下，这些版本 IP 改 **0 行**。

**一次修复，两个产品：修在 QA 里的那个 bug，在 IP 里仍然是活的。** 这是"糟糕"最实在的形态。

### 3.6 两套 bug / 两套修复 / 两套自检

| | QA | IP |
|---|---|---|
| 单测 | `cargo test`（Rust）+ `tools/test-ui.js` / `test-shared.js` / `test-pages.js`（jsdom） | `--selftest` 4,349 条 `Check(` |
| 门禁 | `tools/check-all.js`（`.github/workflows/ci.yml:86`） | `build.yml` 剪贴板门面守卫 + selftest job |
| 已知缺陷举例 | 同步命令跑主线程 → 文件对话框把 reply 堵死（`src/bridge.js` 长注释） | 同类问题在 C# 侧是另一套（`DispatcherTimer` 187 处） |

更尖锐的一点：**`ipqa` 不得不用 Rust 单测重新断言 C# 侧看不到的事实**——`ipqa/src/lib.rs` 的 `mod tests` 里钉着"OCR 引擎不少于 15 家"、`guarded` 的 `{"ok":false}` 信封形状。因为跨 FFI 之后，C# 的自检看不到 Rust 的注册表。

### 3.7 发布流水线割裂：两本发版手册

| | IP | QA |
|---|---|---|
| 手册 | `BUILD.md` + `tools/release.ps1` + `publish-release.py` | `tools/release.ps1`（7 步顺序，注释写"顺序本身有讲究"） |
| 前置产物 | **4 个 cdylib 必须先在各自目录 `cargo build --release`**，否则 Release 直接红 | 一次 `cargo build` 全含 |
| CI | `build.yml` + `release.yml`（tag 触发） | `ci.yml`（3 套测试）+ `release.yml` |
| 更新器 | `UpdateService`（读 `Assembly.GetName().Version`，`csproj:33-35`） | `update.rs` 自己改名自己、自己回滚 |
| 自动更新产物 | 一个 exe + `SHA256SUMS.txt` + `manifest.json` | 一个 exe + `docs/RELEASE-v<ver>.md` 里的 SHA256 行 |
| 备份格式 | `SettingsStore` + `CryptoBox` + `WebDavClient`（`Core/Sync` 7 文件） | AES-256-GCM + Argon2id 信封 + DPAPI 封的 `backup.key`（`crypto.rs` 560 行） |
| 自启 | `Core/Settings/StartupTask.cs`（注册表） | 注册表 **+ 计划任务 HIGHEST**（`autostart.rs:23`） |

**四个 cdylib 的构建纪律**本身也已经是负担：`csproj:201-240` 四条 `Ensure*Native` 是**用红构建换来的**（历史事故：CI 漏编 ipqa，16 家识别静默失效，自检全绿）。方案 C 会把 dll 数从 4 变成 5，然后把 QA 的 60 个模块全部压到这一条纪律下——**必须提前设计好"怎么让这条纪律不爆炸"**（见 §7.2）。

### 3.8 "每 QA 发一版，IP 要付多少人工"：估算模型

定义参数（每个参数都标了口径）：

| 参数 | 取值 | 口径 |
|---|---|---|
| `L_rust` | 稳态 **200 行/版** | git 实测中位数，去掉两次重构 [已核实] |
| `L_ui` | 稳态 **40 行/版**（含 0 的长尾） | git 实测 [已核实] |
| `α` 覆盖比例 | 现状 **0.35** | QA 60k 行未复用模块里，IP 已用 C# 重实现约 35%（bar/grid/clip/fav/icon/export/webdav 有，aimatte/img_tools/custom_engines/autotheme/localanswer 无）[推断] |
| `β` Rust→C# 翻译倍率 | **1.3** | C# 比 Rust 略啰嗦（属性、空检查、XAML 绑定）[推断] |
| `γ` UI 重设计倍率 | **8** | 1 行 JS 的交互 → 布局 + 样式 + 动画 + 主题两套，经验值 [推断] |
| `P` 有效产出行/人日 | **400 行**（含自检与手工双端对比） | [推断] |

> ⚠ **取数窗口的口径警告**：QA 的 `CHANGELOG.md` 最新只到 **v3.0.2（2026-12-03）**，而 `Cargo.toml:6` 是 **3.0.8** —— **3.0.3–3.0.8 六个版本没有写记录** [已核实]。所以 `L_rust`/`L_ui` **只能用 `git log`/`git diff` 对 tag 实测**，`CHANGELOG` 会把最近 6 版的改动量算成 0。本节两个值均来自 `git diff v3.0.1..v3.0.8` 逐版统计，不来自 CHANGELOG。

**公式**

```
人工(人日/版) = [ α × (β·L_rust + γ·L_ui) ] / P + 0.3(固定回归成本)
```

**代入稳态**：`[0.35 × (1.3×200 + 8×40)] / 400 + 0.3 = [0.35 × (260 + 320)] / 400 + 0.3 = 0.51 + 0.3 ≈ 0.8 人日/版`

**代入 UI 版本**（`L_ui=387`，如 v3.0.5）：`[0.35 × (1.3×240 + 8×387)]/400 + 0.3 ≈ [0.35 × (312+3096)]/400 + 0.3 ≈ 3.3 人日/版`

**代入"新增功能"版本**（QA 新增一屏，如 AI 抠图 1,636+632 行 + 一页 UI）：**10–40 人日/次**。

| 场景 | 方案 A 成本 | 方案 F 成本 |
|---|---|---|
| QA 修一个后端 bug（最常见，约占 4/5 版本） | **0.8 人日** | **≈ 0.05 人日**（改一行 pin 的 commit + 跑漂移门） |
| QA 改一屏 UI | **3.3 人日** | **0.05 人日**（重打包前端） |
| QA 新增一个功能 | 10–40 人日 | 0.05 人日（若落在共享面）；**1–3 人日**（若新增一个原生表面，需壳侧决策） |
| QA 保持 1.8 版/天 | **≈ 1.4 人日/天**（不可持续） | ≈ 0.1 人日/天 |

**这就是答案：现状下，把 QA 的新版本同步进 IP 需要一份全职人力，而且这个人还必须是同时懂 WPF + Rust + 两套设计语言的那个人——也就是只有作者自己。** 方案 F 把它压到"每周几分钟"。

---

## 四、方案空间：六个候选，每个都回答"以后 QA 发新版，IP 改多少"

> 统一评价口径：**复用率**（QA 现值多少能直接拿来）/ **改造面**（要动 IP 多少已有代码）/ **风险**（翻车点数量）/ **体积增量**（exe）/ **启动增量**（冷启动）/ **迁移成本**（人日）/ **每版税**（QA 发一版 IP 改多少）。

---

### 方案 A：沿用现状（逐功能 C# 翻译 + 纯计算内核复用）

```mermaid
graph TB
  subgraph QA["Quick Achieve 仓库 v3.0.8"]
    QK["Rust 60 模块 74,111 行"]
    QU["前端 45,881 行"]
    QB["bin: QuickAchieve.exe 7.30 MiB"]
    QK --> QB
    QU --> QB
  end
  subgraph IP["Input-Plus 仓库 v1.8.16"]
    IK["Rust 4 cdylib<br/>ipidx/ipglass/iphook/ipqa<br/>20,919 行"]
    IC["C# 232,942 行<br/>531 文件"]
    IX["XAML 16,837 行<br/>68 文件"]
    IB["InputPlus.exe 23.06 MiB"]
    IK --> IB
    IC --> IB
    IX --> IB
  end
  QK -- "人工挑出纯计算部分<br/>14 个导出" --> IK
  QU -. "人工用 XAML 重画<br/>（45,881 → ~20,000 XAML+cs）" .-> IX
  QK -. "人工用 C# 重写<br/>（62,000 行，已覆盖 35%）" .-> IC
  classDef bad fill:#ffe0e0,stroke:#c00
  class QU,QK bad
```

| 项 | 结论 |
|---|---|
| 复用率 | Rust 约 **11.5k / 74,111 ≈ 15%**（`ipqa` 的 14,097 行里含 1.6k 封装层，按"搬过来的 QA 逻辑"算）；前端 **0%** |
| 改造面 | 每加一个功能都要动 `Core/*` + `UI/Windows/*` + `SelfTest.*` |
| 体积 | 30.36 MiB（两个 exe），IP 侧还背着 3.7 MB 无法独立更新的 QA 资产 |
| 启动 | 不变（718/827 ms） |
| 迁移成本 | 0（现状），但**未并入的 4.7k 行 Rust + 对应前端仍需 30–60 人日** |
| **每版税** | **0.8–3.3 人日/版** ← 不可接受 |

**方案 A 的边界（这是它唯一有价值的地方——当代谢规则用）**

| 适用 | 判据 | 例子 | 判决 |
|---|---|---|---|
| ✅ 应当复用 Rust | 导出 ≤5、无窗口、无跨调用状态、结果可 JSON 化 | `ipqa_ocr` / `ipqa_translate` / `ipqa_matte` / `ipqa_qr_decode`、`ipidx` tantivy、`ipglass`、`iphook` | 现状判断正确，继续 |
| ❌ 绝不该翻译 | ≥1 个窗口 + 状态机 + 动画 + 与宿主焦点/Z-order 纠缠 | bar / grid / settings / iconedit / ocr / trans / region / picker / toast / lock | 现状做法，必须改道 |

---

### 方案 B：WebView 混合宿主（QA 前端原样复用）

```mermaid
graph TB
  subgraph IP["Input-Plus.exe（单进程）"]
    W["WPF 壳 + 系统集成<br/>手势/OSD/滚动/钩子/托盘"]
    H["HwndHost / WebView2 子窗口"]
    K["ipqa.dll（Rust 内核）"]
    W --> H
    W --> K
  end
  subgraph WEB["qa-ui.zip（内嵌）"]
    J["settings.html + settings.js 等<br/>45,881 行，零改动"]
    B["bridge.js + 10 行 shim"]
    J --> B
  end
  subgraph SRC["Quick Achieve 仓库"]
    R["Rust 60 模块"]
  end
  H --> WEB
  B -- "chrome.webview.postMessage<br/>{id,cmd,args}" --> W
  W -- "qa_call(cmd,json)" --> K
  R -- "同步" --> K
  classDef good fill:#e0ffe0,stroke:#090
  class J,B good
```

| 项 | 结论 |
|---|---|
| 复用率 | 前端 **95%+**（仅 `window.ipc` → `chrome.webview` 的 shim + `__QS_LABEL__` 注入）[已核实 `bridge.js:1-20`] |
| 改造面 | 大：新增 WebView2 宿主层；每个表面要决定"web 还是 WPF"；`window.__TAURI__.window.*` 的 12 个窗口操作要映射到 WPF |
| 体积 | **+0.80 MB**（[已核实] `Microsoft.Web.WebView2.Core.dll` 589,376 + `.Wpf.dll` 83,016 + `WebView2Loader.dll` x64 165,440 = 837,832 B）+ `qa-ui.zip` 约 **+1.8 MB**（QA 的 4.36 MB 压缩到 1.8 MB，`Cargo.toml` 注释）→ 净约 **+2.6 MB**（若同步退役部分 XAML，实际更少） |
| 启动 | 常驻路径 **+0**（不许在启动路径上创建 WebView）；首次打开设置页 `+100~300 ms` [需实验] |
| 迁移成本 | 15–25 人日（宿主 + shim + 窗口操作映射 + 资源服务 + 打包） |
| **每版税** | **UI 版本 0 行**；前端只需重新打包 |
| **致命限制** | **分层窗口（`AllowsTransparency=True`）里放不进 WebView2 子窗口** → 横条 / `BarGridWindow` / `QbarWindow` / `FileDialogBarWindow` / 手势覆盖层**全部用不了**（`BarGridWindow.xaml:9`、`FileDialogBarWindow.xaml:12`、`QbarWindow.xaml.cs:794`）[已核实] |
| WinRT 投影 | **不需要**。[已核实] 本机 nuget 缓存里 `microsoft.web.webview2/1.0.2792.45` 的 `.nuspec` 非 UAP 目标**零依赖**；`netcoreapp3.0` 那套是纯 COM interop，`Core.Projection.dll`（597,056 B，CsWinRT 版）在 `lib_manual/net6.0-windows10.0.17763.0` 下，**只有显式指定平台版本才会被选中** |

**每版税**：QA 发新版 → IP 只需重打 `qa-ui.zip`（+ 若改了内核则重新编 dll）。**约 0.05 人日，可脚本化。**

---

### 方案 C：Rust 内核统一 + 双壳（C ABI 下沉）

```mermaid
graph TB
  subgraph CORE["qa-core crate（单一来源）"]
    C1["OCR 16 家 / 翻译 11 家 / 识图 10 家"]
    C2["抠图 Levin + ONNX + 模型下载"]
    C3["引擎表 / 自定义引擎 / 编码 / 加解密 / WebDAV"]
    D["qa_call(cmd, argsJson) -> json"]
    C1 --> D
    C2 --> D
    C3 --> D
  end
  subgraph IP["InputPlus.exe（WPF 壳）"]
    I1["QaKernel.cs 一个 DllImport"]
    I2["WPF 界面（保持不变）"]
    I1 --> I2
  end
  subgraph QA["QuickAchieve.exe（wry 壳）"]
    Q1["t.rs / main.rs 的 146 条命令"]
    Q2["WebView 前端"]
    Q1 --> Q2
  end
  CORE -- "cdylib: qa.dll" --> I1
  CORE -- "rlib" --> Q1
  classDef good fill:#e0ffe0,stroke:#090
  class CORE,D good
```

| 项 | 结论 |
|---|---|
| 复用率 | Rust 逻辑 **100%**（非 UI 部分约 37k 行）；UI **0%** |
| 改造面 | **QA 侧最大**：`main.rs` 19,684 行必须拆成模块；`config.rs` 9,100 行的落盘职责要剥离（配置由壳注入）；15 个建窗点要从内核里拔掉 |
| C ABI 面 | **不做 146 个导出**。用 **1 条** `qa_call(cmd, json)`——因为 QA 已经有统一的 invoker 签名 `fn(&Ctx, &Value) -> Result<Value, String>`（`qa-macros/src/lib.rs:9-13`），`generate_handler!` 天然就是一张 `名字 → invoker` 表。**146 → 3 个导出**（`qa_init` / `qa_call` / `qa_events`） |
| 流式/多引擎状态 | 走 `qa_set_event_sink(cb)`，但**回调里只入无锁环、不回调进 C#**——照抄 `iphook` 已验证的做法（`iphook/src/lib.rs:14-27`：零分配、零锁、`iphook_drain` 拉取） |
| 体积 | dll 从 2.8 MB → 约 **5–7 MB**（多进 ONNX 加载器、WebDAV、引擎编辑；`ort` 是 `load-dynamic`，运行时才拉 dll，`Cargo.toml` 的 `ort` 特性）[推断，需实验] |
| 启动 | `qa_init` 目前已在启动链上（`EnsureInit`），增量主要是 `ort` 动态加载延迟 → **+0~50 ms** [需实验] |
| 迁移成本 | **20–30 人日**（拆 `main.rs` 是大头） |
| **每版税** | **0 行**（后端全部） |

---

### 方案 D：反向收敛 / 单进程双模态

```mermaid
graph TB
  subgraph One["一个 exe，两套 UI（切换时整套换）"]
    M["模式开关：Enhanced / QuickAchieve"]
    W["WPF 模态：手势/滚动/拖拽"]
    V["WebView 模态：QA 的 20 个页面"]
    S["共享：内核 + 钩子 + 托盘 + 配置"]
    M --> W
    M --> V
    W --> S
    V --> S
  end
```

| 项 | 结论 |
|---|---|
| 复用率 | 前端 95% + Rust 100%，但要**同时**养两套 UI |
| 改造面 | **最大**：两套 UI  coexist，配置模型两套强行合并 |
| 风险 | **训练用户"切换模态"是产品灾难**：手势要在两个模态都可用，横条在两个模态都在，用户分不清"我现在在哪" |
| 体积 | 23.06 + 1.8 + 0.8 ≈ **25.7 MB**（单 exe），但两套 UI 的代码都在 |
| 启动 | 若模态延迟加载，只多一个开关判断 |
| 迁移成本 | 40–60 人日 |
| **每版税** | UI 0 行、内核 0 行，**但"模式语义"的维护是永久的** |
| 判决 | ❌ 不推荐。它把"两个进程"的问题变成了"一个进程里两个产品"的问题，问题没消失只是搬了地方 |

---

### 方案 E：独立进程 + 进程间协议

```mermaid
graph TB
  subgraph IP["InputPlus.exe"]
    W["WPF UI"]
    P["命名管道 / 本地 HTTP 客户端"]
    W --> P
  end
  subgraph QA["QuickAchieve.exe --backend"]
    S["本地服务端口"]
    K["qa-core 全量"]
    S --> K
  end
  P <-->|"pipe: qa_call(cmd,json)"| S
  subgraph OS["系统层冲突面"]
    H1["IP: WH_MOUSE_LL + iphook"]
    H2["QA: WH_MOUSE_LL + WH_KEYBOARD_LL"]
    T1["IP: 托盘/自启/热键"]
    T2["QA: 托盘/自启(计划任务)/热键"]
  end
```

| 项 | 结论 |
|---|---|
| 复用率 | Rust 100%，UI **可**由 QA 自己画（但那就变成"IP 里嵌一个别的产品的窗口"，体验割裂） |
| 关键好处 | **崩溃隔离**（OCR/ONNX/网页渲染崩了不带走 IP）、**权限隔离**（QA 已有提权路径）、**可独立发版**（QA 更新不影响 IP 本体） |
| 关键代价 | ① **启动**：IP 已经因为「钩子宿主」二次进程冷启动吃过苦（`docs/AUDIT-2026-12-03-ROADMAP.md:68`：`WaitAny(2500)` 把 UI 线程挂住，718→200–300 ms 的优化项至今挂着）；再加一个后端进程 = 第三条 Python 式依赖链；② **钩子叠加**：两个进程各装一套 `WH_MOUSE_LL`（`KeyboardHook.cs:550` vs `hook.rs:846`），系统链上挂两条，300 ms 预算翻倍，双击/中键可能双触发；③ **内存**：43.6 MB（QA）+ 233–386 MB（IP，见 `iphook/src/lib.rs:8-12` 记录的实测）；④ **自启两条链**：注册表 vs 注册表+计划任务；⑤ **单实例**：两套单实例检查互相看不见 |
| 体积 | 30.36 MB（两 exe） |
| 迁移成本 | **8–12 人日**（最快能落地的一个） |
| **每版税** | **0 行**，但协议面要跟着 146 条命令演进 |
| 判决 | ✅ **值得保留为"过渡期骨架"与"崩溃隔离逃生口"**，但不作为终局：它没有解决"两份 UI"的根本问题，只是让两份 UI 各自活在一个进程里 |

> 值得强调：IP **已经**有一套自己的多进程实践（钩子宿主 + 命名管道 + `REHOOK` 命令，`UI/AppHost.HookHost.cs:346-448`）。方案 E 在 IP 里不是新范式，是现成范式。

#### 4.E′ 方案 E 的可行性重估：headless 后端 + 阶段 0.5

上一节把 E 的代价列成"启动 +0.5~1.5 s / 钩子叠加 / 自启两条链"，其中**启动那一条被高估了**：IP 是开机自启的托盘常驻程序，用户对启动快慢几乎无感（`README` 自己的卖点是"启动后静默驻留"）。真正卡住 E 的不是启动，是**两套壳并存时的行为冲突**。

那么把"两套壳"减成"一个壳"呢？——

**E-headless：IP 拉起 QA，但 QA 不建任何 UI、不装任何钩子、不挂托盘。**

QA 侧要拆掉的东西（都有明确的行数，都是"壳"不是"核"）：

| 要拆 | 模块 | 行数 | 拆法 |
|---|---|---|---|
| 托盘 | `trayhost.rs` + `tray_cmds.rs` | 572 + ？ | `--headless` 下不初始化 |
| 横条 / 网格页窗口 | `bar_show.rs` / `bar_lifecycle.rs` / `grid_cmds.rs` | ？ | 命令保留、建窗分支删掉 |
| 低级钩子 | `hook.rs` | 906 | 不装（由 IP 的 `iphook` 独占） |
| 自动更新 | `update.rs` / `update_cmds.rs` | 2,177 + ？ | 不启动（由 IP `UpdateService` 独占） |
| 开机自启 | `autostart.rs` | 898 | 不注册（由 IP `StartupTask` 独占） |
| 单实例 | `win.rs` 内 | — | `--headless` 走独立判据（"同一用户只允许一个后端"） |
| 窗口操作命令 | `t.rs` 的 `__qs_window_op` + 15 个建窗点 | — | 直接返回 `{"ok":false,"error":"headless 不支持窗口操作"}`，由 IP 的 Web 宿主接管 |

新增的只有一件事：**一条命名管道服务**，把 `generate_handler!` 那张表原样挂上去（请求 `{id,cmd,args}` / 响应 `{id,ok,data|error}` / 事件 `{ev,payload}`）。IP 侧已有同样的管道范式可以照抄（`AppHost.HookHost.cs:346-448` 的 `SendHookHostCommand` + 派发循环）。

| 项 | 估算 | 依据 |
|---|---|---|
| QA `--headless` 开关 + 拆壳 | 2–3 人日 | 都是"跳过初始化"，不是重写 |
| 命名管道服务 + 编解码 + 事件推送 | 3–5 人日 | 照抄 IP 的 HookHost；单机单用户，无需鉴权协议 |
| IP 侧客户端 + 生命周期（拉起/握手/退出/崩溃重拉） | 2–3 人日 | IP 已有同型代码 |
| **合计** | **7–11 人日** | 比原估的 8–12 更省，因为**不搬 UI** |

**headless 之后，冲突面消掉了 5 个中的 4 个**：

| 冲突 | 双壳并存 | headless |
|---|---|---|
| 两套 `WH_MOUSE_LL` | ❌ 必然叠加 | ✅ QA 不装钩子 |
| 两个托盘图标 | ❌ | ✅ 无 |
| 两条自启链路（含计划任务提权） | ❌ | ✅ 无 |
| 两个自动更新器（各改自己的 exe） | ❌ | ✅ 无 |
| 两套快捷键表 | ⚠️ | ⚠️ 仍需合并一张表 + 冲突检测（**唯一剩下的**） |

**结论（这是我上一版漏掉的判断）**：**E-headless 不是 F 的替代方案，而是 F 的中间态。**

因为 F 的分层是「上层（Web 前端 + `QaRouter`）→ 下层（命令执行）」，而行 E-headless 的分层是「上层（IP 的 Web 前端 + 同一个 `QaRouter`）→ 下层（**管道** → QA 进程里的命令执行）」。**两者的上层完全相同，只有 `QaRouter` 的下半段实现不同**：一个是 `qa_call` P/Invoke，一个是管道写读。

这意味着：

- 用 E-headless 先跑，**产出的 UI 层一行都不会因为后来换成 F 而作废**——阶段 1 只是把 `QaRouter` 的下半段从"管道"换成"dll"，上层零改动；
- 而它的成本只有 7–11 人日，**换来的是"用户从第 13–20 人日就能用上 QA 的全部功能"**（含今天完全缺失的 AI 抠图 / 图片工具 / 本地答案 / 自定义引擎 / 自动主题）；
- 对照：纯 F 路线要 45–68 人日之后才有第一个"功能齐全"的版本，而且这段时间里功能缺口会一直催着走。

**所以推荐路线改成「先 0.5、再 F」**（§7）。这也是本方案唯一一处"两条路都要走"的地方——不是折中，是**顺序**。

**红线（写进 `DECISIONS.md`）**：`--headless` 的 QA **不许**有托盘 / 钩子 / 自启 / 更新 / 单实例建窗，任何一项复活都会让"双份行为"回来。这条要有自检（`qa_headless_selftest()` 返回被禁用的能力清单，C# 侧断言全绿）。

---

### 方案 F（推荐）：共享产物 + 双壳 = C ⊕ B

```mermaid
graph TB
  subgraph SHARED["共享产物（单一来源）"]
    K["qa-core crate<br/>纯逻辑 37k 行<br/>3 个 C ABI 导出"]
    U["qa-ui.zip<br/>45,881 行前端<br/>bridge.js + shim"]
    A["qa-assets<br/>777 引擎 / 399 图标<br/>由 qa-core 构建期生成"]
  end
  subgraph IPSHELL["InputPlus.exe（宿主 · 唯一长期产品）"]
    N["原生表面（WPF 独占）<br/>横条 / 网格页 / Qbar / 手势覆盖<br/>OSD / 滚动 / 拖拽 / 区域截图"]
    V["内容表面（WebView2）<br/>设置 / OCR / 翻译 / 识图<br/>图标编辑 / 剪贴板 / 二维码"]
    L["QaKernel.cs（1 个 DllImport）"]
    N --> L
    V --> L
  end
  subgraph QASHELL["QuickAchieve.exe（金丝雀 / 迁移源）"]
    Q["wry 壳 + 同一份 qa-ui.zip"]
    Q --> K
  end
  K --> L
  U --> V
  U --> Q
  A --> N
  A --> V
  classDef core fill:#dff,stroke:#069
  class K,U,A core
```

| 项 | 结论 |
|---|---|
| 复用率 | **内核 100% + 前端 95%**（合起来是 QA 全部资产的 96%） |
| 改造面 | 中：IP 加 WebView2 宿主（一层）；QA 拆 `main.rs`（一次）；两边的"表面归属"表格冻结 |
| 体积 | 23.06 + 0.80（WebView2）+ 1.8（ui.zip）− 退役结果类窗口（≈2.5k 行，估 0.1–0.3）= **25.4–25.6 MB**（§5.3 修正后退役面比原估小很多，所以体积基本是"加法"） |
| 启动 | 常驻 **不变**（718 ms，不许在启动路径建 WebView） |
| 迁移成本 | **关键路径 45–68 人日**（T01→T03→T04→T05，T02 与 T03 并行）；总投入 55–83 人日。**但"功能齐全的版本"在第 13–20 人日就能出**（走 §4.E′ 的 0.5 段） |
| **每版税 · 后端逻辑** | **0 行**。实测最近 7 个版本**全部**动了 Rust（其中 4 个只动 Rust）→ 这一栏覆盖 100% 的版本 |
| **每版税 · 内容页 UI** | **0 行**（前端重打包即可）。实测 UI 改动 0–387 行/版 |
| **每版税 · 原生表面** | **按需，不可消除**（见 §5.2 与下面这行估算）。若某版大改 `bar.js`（7,160 行里动 20% ≈ 1,400 行），用 WPF 追平 ≈ 1,400 × 8 ÷ 400 ≈ **28 人日**，且只追平这一版、不产生任何复用。**这是把横条判给 WPF 的代价，必须明说，不能拿"≈0"糊过去** |

**为什么 F 比 B 或 C 单独更强**：B 只解决 UI 漂移，C 只解决逻辑漂移。实测数据是：最近 7 个版本里 **4 个完全没碰 UI**（纯逻辑漂移），而 **7 个全都动了 Rust**（100% 逻辑漂移）——**两者都必须解决，缺一个就还有税**。

---

### 四·五、六个方案横向对比

| | 复用率 | 改造面 | 风险 | 体积 | 启动 | 迁移人日 | **每版税** | 判决 |
|---|---|---|---|---|---|---|---|---|
| A 现状 | 19% | 0 | 中（慢性） | 30.4 MB | — | 0 | **0.8–3.3 人日** | ❌ |
| B WebView | 前端 95% | 大 | **高**（分层窗口死路） | +2.6 MB | 0（常驻） | 15–25 | UI 0 | ⚠ 半个 |
| C 内核 | 逻辑 100% | 中（QA 侧大） | 中（C ABI 纪律） | +2~4 MB | +0~50 ms | 20–30 | 后端 0 | ⚠ 半个 |
| D 双模态 | 96% | **最大** | **最高**（产品语义） | 25.7 MB | 0 | 40–60 | 0，但永久语义债 | ❌ |
| E 独立进程 | 100%* | 小 | 中（钩子/自启/内存）；**改 headless 后 4/5 消掉** | 30.4 MB | 常驻场景无感 | **7–11**（headless） | 0 | ✅ **做，作为 0.5 段**（§4.E′） |
| **F 共享产物+双壳** | **96%** | 中（设置只 Web 化 2 屏，见 §5.3） | 中 | **25.5 MB** | 0 | **45–68** | 后端 0 / 内容页 0 / 原生表面按需 | ✅ **推荐（与 E-headless 组合成 0.5→F）** |

---

## 五、推荐方案与决策理由

### 5.1 为什么是 F

三条事实决定了只有 F：

1. **不能反向选宿主。** IP 有 232,942 行 C# + 4,349 条自检 + 全部原生输入能力；QA 有 7.30 MiB 的 wry 壳。把 IP 搬进 Rust = 扔掉三年。**宿主必须是 IP。**（这排除"QA 当宿主"的所有变体）
2. **UI 不能靠翻译。** 45,881 行前端 × γ=8 倍率 ≈ 370,000 行等价工作量——**比整个 IP 现有代码还多**。方案 A 在 UI 上永远追不平，这不是努力问题。
3. **原生表面不能用 Web。** 横条是 `NOACTIVATE` + 分层 + DXGI 磨砂 + 零延迟输入（`ipglass/src/lib.rs:1-16` 自述"自己开一个无激活的置顶窗口，排在 Qbar 窗口正下方一档"），WebView2 在这条路上是死路（§8.3）。所以**"全部 Web 化"这个诱人的统一方案必须被明确否掉**——这也是本方案最重要的取舍。

**取舍清单（明确"不做"）**

| 不做 | 理由 |
|---|---|
| ❌ 把横条/网格页/Qbar 改成 WebView | 分层窗口 + HwndHost 不可组合（§8.3）；且这块刚用 4 个版本打磨完 |
| ❌ 把 IP 的手势/滚动/拖拽搬进 QA | 输入延迟与钩子纪律是 IP 的核心资产 |
| ❌ 追求"一个 exe 里同时有两套 UI" | 方案 D 的语义债 |
| ❌ 让 146 条命令变成 146 个 C 导出 | C ABI 纪律爆炸，`catch_unwind`/UTF-8/所有权三条硬约束（`ipqa/src/lib.rs:13-30`）会被稀释 |
| ❌ 合并两边配置文件的**格式** | 两套加密信封 + 两套 DPAPI 用法，合并格式的收益不抵风险。改为"内核收 JSON、壳负责落盘" |

### 5.2 表面归属表（这是本方案的操作核心，需签字确认）

| 表面 | 归属 | 唯一实现 | 依据 |
|---|---|---|---|
| 横条 `SelectionBarWindow` / `BarGridWindow` / `QbarWindow` / `QbarExpandWindow` / `FileDialogBarWindow` | **IP 原生（WPF）** | IP | 分层窗口 + 磨砂 + `NOACTIVATE` |
| 手势覆盖层 / OSD / 滚动指示 / 区域截图 / 拖拽提示 | **IP 原生（WPF）** | IP | 全屏覆盖、低延迟、GDI/D3D |
| 设置面板 · **IP 现有 17 个 View 全部** | **IP 原生（WPF）** | IP `UI/Views` | 其中 11 个（按键/手势/手势选项/图层/宏/软键/滚动/拖拽/按键测试/指南/帮助）QA **完全没有**；另 4 个（横条外观/网格页/备份/关于）两边都有，**退役 QA 那份**。见 §5.3 |
| 设置面板 · **新增 2 屏**（`引擎库` / `附加功能`） | **WebView2** | QA `settings.html` 的 `engines` / `extras` 两个分节 | 这两屏在 IP 里**今天根本不存在**（`custom_engines`/`aimatte`/`img_tools`/`localanswer`/`autotheme` grep 零命中）→ 用 QA 的现成 HTML，而不是把 XAML 翻译成 HTML |
| 设置主页 · 分组导航容器（同一窗口内切 WPF 页 / Web 页） | **IP 原生（WPF）** | 新增 | 避免出现"两套设置窗口"的割裂感 |
| OCR/翻译/识图结果、二维码、图标编辑、剪贴板历史、更多引擎"我的页" | **WebView2** | QA 对应 html | 内容型 |
| Onboarding / 更新提示 / Toast | **IP 原生** | IP | 与系统集成紧耦合、`ToastWindow` 有 DWM 特判 |
| OCR/翻译/识图/抠图/引擎表/编码/加解密/WebDAV | **qa-core** | Rust 单一来源 | 纯计算 |
| 手势识别 / 平滑滚动 / 按住拖拽 / 键盘层 | **IP 原生（Rust cdylib + C#）** | IP | 与 QA 无重叠 |

> **只有 4 个表面留在"IP 独占"，其余全部收敛成单一实现。** 这就是 F 与 A 的差别：A 是"每个表面两份"，F 是"每个表面一份，来源明确"。

### 5.3 设置项归属细分表（比窗口级归属更细，直接决定改造量）

上一版我把「设置面板」当成一个整体判给 WebView，这是个**硬伤**：IP 的 17 个 View 与 QA 的 9 个设置分页**不是同一组东西**。逐节核过之后，结论比原来**更省**——不是要把 17 页 XAML 翻译成 HTML，而是要给 IP 加 2 屏今天根本不存在的东西。

**QA 侧 9 个分节 × IP 侧对应物**

| # | QA 分节（`ui/settings.html` `data-tab`） | QA 里有什么 | IP 里有什么 | 归属 | 依据 |
|---|---|---|---|---|---|
| 1 | `general` 通用 | 划词触发方式 / 开机自启 / 语言 | `SelectionView`（触发四档）+ `SettingsView`（语言）+ `StartupTask` | **WPF（IP）** | 语义重叠，IP 的实现更细（四档触发 vs QA 二档） |
| 2 | `look` 横条外观 | 9 项：尺寸/内边距/圆角/底板透明度/悬停前淡出/动画/阴影/上下方位/主题取色 | `BarSettings.cs` 的 `IconSize/Alpha/Padding/Corner/DimAlpha/DimDelayMs/Animations/Shadow/Position` + `QbarSettingsView` + `BarSettingsWindow` | **WPF（IP）** | IP 多一项 `DimDelayMs`，且这块刚用 v1.8.12–1.8.16 打磨过 |
| 3 | `grid` 网格页 | 网格热键 / 尺寸 / 每页格数 | `GridPagesWindow` + `BarGridWindow` | **WPF（IP）**，但**要补独立热键** | `BarService.cs:241` `mode=="hotkey"` 直接 `return` —— 热键通道是空实现；这正好是 QA 有而 IP 缺的入口 |
| 4 | `appbind` 按应用 | 按应用绑定引擎 | `Core/Bar/BarAppRules.cs` + `GridPerApp` | **WPF（IP）** | 语义一一对应 |
| 5 | `scope` 范围 | 排除的应用 / 窗口 | `SelectionView`（排除范围） | **WPF（IP）** | 同上 |
| 6 | `engines` 引擎 | **777 条引擎库 + 自定义引擎 + 快捷键录制 + 别名** | **无**（只有横条右键"加入/移出"与面板勾选；`custom_engines` grep 零命中） | **WebView2（QA）** | IP 缺一整屏。QA 的 `engines` 分节 + `sec-lib/sec-custom/sec-bar` 卡片（`settings.html:1114-1218`）直接可用 |
| 7 | `extras` 附加功能 | **AI 抠图（ONNX 模型下载）/ 图片工具 / 本地答案 / 自动主题** | **全无**（`aimatte`/`aimodels`/`img_tools`/`localanswer`/`autotheme` grep 零命中） | **WebView2（QA）** | 同上，`aiMatteCard`（`settings.html:1594`）等卡片直接可用 |
| 8 | `data` 数据 | 备份 / 恢复 / WebDAV / 导出 / 导入 | `BackupView` + `Core/Sync`（7 文件：`WebDavClient`/`SyncService`/`BackupMerge`/`ExportImport`…） | **WPF（IP）**，但要能**读 QA 的旧备份** | `Core/Qa/QaImport.cs` 已能解 QA 的加密信封（`ipqa_qa_import`） |
| 9 | `about` 关于 | 版本 / 更新 / 诊断 | `AboutView` + `UpdateService` + 诊断导出 | **WPF（IP）** | IP 带自更新器与 `--selftest` 入口 |

**IP 独有、QA 侧零对应的 View（必须 WPF，连"翻译"都无从谈起）**

`KeysView`（最大一页）、`GesturesView`、`GestureOptionsView`、`LayersView`、`MacrosView`、`HotstringView`、`ScrollView`、`HoldDragView`、`KeyTestView`、`GuideView`、`HelpView`、`ClipboardView`（QA 也剪贴板历史，但 IP 这份独立）——**共 12 个**。实测 QA `settings.js` 里 `手势 / 图层 / 宏 / Lua / keymap / gesture / layer / macro` 命中数**全为 0**（`滚动 / 拖拽 / 按键` 那几十处指的是它自己的列表滚动、横条行重排、快捷键类引擎录制，与 IP 的平滑滚动 / 按住拖拽 / 键盘层无关）。

**结论（比上一版省，不是更贵）**

| 项 | 上一版（错） | 本版（对） |
|---|---|---|
| 设置页要 Web 化的范围 | 17 个分节页整体 | **0 个现有 View**；只**新增** 2 屏 Web（`engines` / `extras`） |
| 工作量 | 等于"XAML → HTML 翻译一轮"（20–30 人日，且会破坏已打磨的体验） | **2–3 人日**（2 屏接入 + 1 个分组导航容器） |
| F 的总迁移人日 | 48–75 | **45–68** |

> ⚠ 这一条正是"方案 A 的错误最容易重犯的地方"：把"我们有这个东西"当成"两边都是同一个东西"。**判断归属的唯一依据是"另一侧有没有对应实现"，不是"名字像不像"。**

### 5.4 信息架构重叠与收敛（不解决这个，功能并得再干净用户也觉得乱）

合并后 IP 会同时存在**三个弹出面板**，而 QA 自己还有一套横条 + 网格页。逐个数清楚：

| 面板 | 谁在用 | 怎么唤起（证据） | 内容 | 与谁重叠 |
|---|---|---|---|---|
| `QbarWindow` | IP：**键盘入口**。输入式检索（本地文件索引 tantivy + 意图/表达式 + 计算 + 片段） | `Caps+Q`（`AppSettings.cs:891`"Caps 按住后马上按 Q 就能触发组合键"）；双击 `CapsLock` 默认动作（`AppSettings.cs:745`） | 你**输入**什么 → 找文件/算数/展开片段 | 与横条同为"找东西然后执行"，但**输入源不同** |
| `SelectionBarWindow` | IP：**鼠标入口**。选中文本 → 横条引擎（777 条） | 左键抬起（`BarService.cs:235`）+ `TriggerMode` 四档（`select`/`ctrl`/`active`/`hotkey`） | 你**选中**什么 → 送哪个引擎 | QA 的横条是**同一件事** |
| `BarGridWindow` | IP：横条右端 `≡` 打开；**没有独立热键**（`BarService.cs:241` 空实现） | 只能从横条进 | 777 条引擎全表 + 我的页 | QA 有独立热键（默认 `Ctrl+Shift+G`）的网格页，是**同一件事** |

**收敛裁决（建议签字）**

| # | 裁决 | 理由 |
|---|---|---|
| 1 | **横条：保留 IP `SelectionBarWindow`，QA 的横条退役** | 引擎表/外观/行为已并入 `Core/Bar`；IP 有分层 + 磨砂 + `NOACTIVATE`，QA 是 Web 窗 |
| 2 | **网格页：保留 IP `BarGridWindow`，并补上独立热键（默认 `Ctrl+Shift+G`，可改）** | 这是"补功能"不是"搬家"：`mode=="hotkey"` 是空实现（`BarService.cs:241`），而 QA 早就有这个入口。补齐它，QA 的网格页就没有存在理由 |
| 3 | **`QbarWindow` 保留，且与横条共用同一个执行器** | 两者都是"选中/输入一段东西 → 交给某个引擎"。执行语义只能有一份（`Core/Bar/BarExecutor.cs`），**不许**给 Qbar 再写一套引擎执行 |
| 4 | **设置只有一个窗口** | 现 17 个 WPF 页 + 新增 2 屏 Web，全部挂在**同一个**设置窗口的分组导航下（§5.3 第三行） |
| 5 | **退役清单**：QA 的 `index.html`（横条前端）、`gridpreview.html`（网格页）、`settings.html` 里 `general/look/grid/appbind/scope/data/about` 七个分节 | 它们的 IP 对应物已在用，且更细 |

**最终键位表（合并后）**

| 键 | 出什么 | 归属 | 状态 |
|---|---|---|---|
| `Caps+Q` | Qbar 输入检索 | IP 现有 | 不变 |
| 双击 `CapsLock` | Qbar（默认动作，可改成任意动作） | IP 现有（`AppSettings.cs:745`） | 不变 |
| 选中文字后松开左键 / 按住 `Ctrl` 再选 | 横条 | IP 现有（`BarService.cs:235-245`） | 不变 |
| `Ctrl+Shift+G`（默认，可改） | 网格页（777 引擎全表） | **新增**（补 `mode=="hotkey"` 空实现） | 阶段 0.5 |
| 横条右端 `≡` | 网格页 | IP 现有 | 不变 |

> 一句话：**三个面板不是三个产品，是"键盘 / 鼠标 / 全表"三种入口**。收敛的原则是"**入口可以多，执行必须一**"——所有入口最终都走 `BarExecutor`，绝不允许第二套引擎执行逻辑。

---

## 六、目标架构：接口与调用流

### 6.1 组件图（目标态）

```mermaid
graph LR
  subgraph CORE["qa-core（Rust，单一来源）"]
    D1["commands/ 146 条 → 收敛到 ~120"]
    D2["ocr/trans/imgsearch/matting/qr"]
    D3["engines/custom_engines/aimodels"]
    D4["qr/decode + crypto + webdav 纯逻辑"]
    D1 --> D2
    D1 --> D3
    D1 --> D4
  end
  subgraph IP["InputPlus.exe"]
    R["QaKernel.cs<br/>qa_init / qa_call / qa_events"]
    VH["WebSurfaceHost<br/>WebView2 + 资源服务"]
    RT["QaRouter<br/>UI 命令 → WPF"]
    WPF["原生表面"]
    R --> RT
    VH --> R
    RT --> WPF
  end
  CORE -->|"cdylib: qa.dll"| R
  CORE -->|"rlib"| QABIN["QuickAchieve.exe（wry）"]
  UI["qa-ui.zip"] --> VH
  UI --> QABIN
```

### 6.2 接口签名示意（≤20 行，非实现）

```csharp
// src/InputPlus/Core/Qa/QaKernel.cs —— 全仓唯一知道 qa-core C ABI 的地方
[DllImport("qa", CallingConvention = CallingConvention.Cdecl)]
static extern int  qa_init(byte* dataDirUtf8, delegate* unmanaged[Cdecl]<byte*, void*, void> sink, void* user);
[DllImport("qa", CallingConvention = CallingConvention.Cdecl)]
static extern IntPtr qa_call(byte* cmdUtf8, byte* argsJsonUtf8);   // → {"ok":true,"data":…} | {"ok":false,"error":"人话"}
[DllImport("qa", CallingConvention = CallingConvention.Cdecl)]
static extern void qa_free(IntPtr p);
[DllImport("qa", CallingConvention = CallingConvention.Cdecl)]
static extern int  qa_events(byte* buf, int capBytes);            // 无锁环拉取，返回写入字节数（0=空）

// 线程纪律（写成断言，不是注释）：
//   · qa_call 一律在 Task.Run 里，绝不在 Dispatcher 线程上（OCR 15s / 网络 60s）
//   · sink 回调里只 Enqueue，绝不碰 WPF（照 iphook 那条已验证的路）
//   · DispatcherTimer(100ms) 拉 qa_events → 再分发给前端/窗口
```

### 6.3 关键调用流：一次命令往返

```mermaid
sequenceDiagram
  participant JS as 前端 settings.js
  participant CH as chrome.webview
  participant VH as WebSurfaceHost
  participant RT as QaRouter
  participant K as qa-core
  participant DP as WPF Dispatcher
  JS->>CH: postMessage（id, cmd=ocr_run, args）
  CH->>VH: WebMessageReceived（WPF 线程）
  VH->>RT: 分派
  alt UI 类命令（__qs_window_op / layout_bar）
    RT->>DP: BeginInvoke（禁止 Wait）
    DP-->>RT: 结果
  else 内核类命令（ocr / trans / matting）
    RT->>K: Task.Run 后 qa_call（ocr_run, json）
    K-->>RT: ok true（后台线程）
    Note over K,RT: 流式与多引擎进度走事件环
    loop DispatcherTimer 100ms
      RT->>K: qa_events（buf, cap）
      K-->>RT: 事件批次
      RT->>VH: PostWebMessageAsJson 事件
    end
  end
  VH->>CH: PostWebMessageAsJson（id, ok, payload）
  CH->>JS: __qsIpc.resolve（id, ok, v）
  Note over JS: bridge.js 一行不改
```

**这张图里藏着一个大红利**：QA 现在把回复走 `eval_in`（`t.rs:2497`），而 `eval_in` 要投递到**主线程**——所以同步命令一阻塞主线程，回复就送不回来（这是 `bridge.js` 里那段长注释记录的、文件对话框"用户选完文件看到 30 秒前就弹出的超时错误"的真实成因）。**WebView2 的原生 `PostWebMessageAsJson` 是异步消息，天然没有这个坑。** 换成方案 F，是顺手修掉一个 QA 的已知缺陷。

### 6.4 边界类型

```mermaid
classDiagram
  class QaKernel {
    +bool Available
    +string Version
    +Init(string dataDir)
    +Result Call(string cmd, string argsJson)
    +List~Event~ DrainEvents()
  }
  class QaCommandTable {
    +int Count
    +Handler Resolve(string cmd)
    +List~string~ AllNames()
  }
  class QaRouter {
    +Dispatch(string cmd, Json args) Task~Result~
    +bool IsUiCommand(string cmd)
  }
  class WebSurfaceHost {
    +Create(label, htmlPath, bridgeLabel)
    +ServeResource(request) Response
    +PostEvent(payload)
  }
  class SurfaceRegistry {
    +SurfaceKind Of(string surface)
  }
  class NativeSurface {
    +Show()
    +Close()
  }
  QaKernel --> QaCommandTable
  QaRouter --> QaKernel
  QaRouter --> NativeSurface
  WebSurfaceHost --> QaRouter
  WebSurfaceHost --> SurfaceRegistry
```

---

## 七、分阶段迁移路线（每阶段含可回退点）

```mermaid
graph LR
  P0["阶段 0 · 止血<br/>3–5 人日"] --> P05["阶段 0.5 · 功能补齐<br/>E-headless + Web 表面<br/>10–15 人日"]
  P0 --> P1["阶段 1 · 内核统一<br/>20–30 人日"]
  P05 --> P2["阶段 2 · 剩余内容表面 + 内核落地<br/>12–18 人日"]
  P1 --> P2
  P2 --> P3["阶段 3 · 收敛与退役<br/>10–15 人日"]
  P0 -.-> R0{{"回退点 A<br/>删掉漂移门"}}
  P05 -.-> R05{{"回退点 A5<br/>关掉 Web 表面即回纯 WPF"}}
  P1 -.-> R1{{"回退点 B<br/>管道 / dll 两条腿"}}
  P2 -.-> R2{{"回退点 C<br/>每个表面一个开关"}}
```

### 阶段 0：止血（3–5 人日，**今天就能做，零架构风险**）

| # | 动作 | 验收 |
|---|---|---|
| 0-1 | `convert-qa-engines.py` 的 `SRC`/`DST` 改成仓库相对 + `IP_QA_REPO` 环境变量；`pack-qa-icons.ps1` 同 | 在任意目录 `python tools/convert-qa-engines.py` 通过；产物字节数不变 |
| 0-2 | 产物加溯源戳：`bar-engines.json` 头加 `{"src":{"repo":"…","commit":"<sha>","generatedAt":"…","sha256":"…"}}` | 头部能看到 QA 的 commit |
| 0-3 | **漂移门**：CI 建一步「重生成 → `git diff --exit-code`」，非空即红 | 故意改 QA 一条引擎 → CI 变红 |
| 0-4 | **覆盖矩阵**：146 条 QA 命令 × IP 状态（`shared` / `reimplemented` / `missing` / `n/a`）机器可读表，**由脚本从 `generate_handler!` + 产品那份 `QA-FEATURE-MATRIX-2026-12-11.md` 生成**（不手工维护第二份） | `tools/qa-coverage.ps1` 输出 `missing: N`；放进 CI 摘要；产品表与之核对差异 |
| 0-5 | **立规矩（写进 `DECISIONS.md`）**：QA 的新功能此后**只允许**走三条路之一——① 下沉 `qa-core`；② 内容型 → 共享前端；③ 必须原生的 → 才在 WPF 新写，且要在覆盖矩阵里标 `native-only` 并写理由 | 下一次 PR 就能对照 |

**回退点 A**：删掉 CI 那一步、`git checkout` 两个脚本即可，无产品行为变化。

> 阶段 0 的收益不是"架构变好"，而是**让后续所有阶段变得可测量**——没有覆盖矩阵，你永远不知道"还差多少功能"。

### 阶段 0.5：功能补齐（10–15 人日，**用户第一次拿到"QA 全功能"**）

目标不是"结构变好"，而是**把功能缺口先填平**，让后面的结构改造不再被"这个功能还没有"催着走。

> **人日怎么来的**：headless 桥 **7–11**（§4.E′ 表）+ Web 宿主与两屏 **3–5**，两条线**可并行**（前者只动 QA，后者只动 IP，代码不重叠），所以墙钟 **10–15 人日**。这两个数字和阶段 1/2 的估算**不重复计入**：0.5-3 的 Web 宿主本来就是阶段 2 的前置，只是提前做了。

| # | 动作 | 验收 |
|---|---|---|
| 0.5-1 | QA 加 `--headless`：跳过托盘 / 横条 / 网格窗 / 钩子 / 自启 / 更新 / 单实例建窗（清单见 §4.E′） | `QA.exe --headless` 启动后**没有**托盘图标、**没有**任何钩子、任务管理器里只有一项进程且 CPU 空闲 < 0.1% |
| 0.5-2 | QA 加命名管道服务，把 `generate_handler!` 原样挂上（`{id,cmd,args}` → `{id,ok,data|error}`，事件 `{ev,payload}`） | IP 侧能 `qa_call("get_config")` 拿回 JSON；错误是人话 |
| 0.5-3 | IP 加 `WebSurfaceHost`（`CoreWebView2Environment` 单例 + `WebResourceRequested` 从 `qa-ui.zip` 内存直出 + `bridge.js` 注入 + `window.ipc = window.chrome.webview` 的 10 行 shim） | 一个"空白页 + invoke 往返"探针通过 |
| 0.5-4 | IP 设置窗口加**分组导航**，把 QA 的 `engines` / `extras` 两个分节作为两个新屏挂进去 | 用户能在 IP 设置里看到 777 引擎库、自定义引擎、AI 抠图、图片工具、本地答案、自动主题 |
| 0.5-5 | `QaRouter` 落地：**UI 类命令（`__qs_window_op` 等）在 IP 本地处理，内核类命令转管道给 QA** | 两个方向都不死锁（禁止同步等待 Dispatcher） |
| 0.5-6 | 补网格页独立热键（默认 `Ctrl+Shift+G`），修掉 `mode=="hotkey"` 的空实现 | 不划词也能直接出网格页 |

**回退点 A5**：`Settings.Ui.WebSurfaces = false` → 两个新屏隐藏、设置窗口回到纯 WPF；`--headless` 不启动 → 回到今天的 IP。**产品行为可以一键回到"没有 QA"的状态。**

> 这一段的产出**不会因为阶段 1 而作废**：阶段 1 只把 `QaRouter` 的下半段从"管道"换成"dll"，上层（Web 前端 + 路由 + 两个新屏）一行不改。

### 阶段 1：内核统一（20–30 人日）

| # | 动作 | 说明 |
|---|---|---|
| 1-1 | 从 QA 仓库抽出 `qa-core` crate（`src/` 去掉 `main.rs`/`t.rs`/`bridge.js`/窗口相关） | 目标：不依赖 `wry`/`tao`/`window` 三件套 |
| 1-2 | `main.rs` 的 146 条命令按域拆到 `commands/*.rs`（保留 `#[command]` 宏与 `generate_handler!` 表） | 这张表就是 `qa_call` 的注册表，**不重写命令体** |
| 1-3 | `config.rs`(9,100 行) 拆成「纯逻辑」+「落盘」两半；落盘由壳注入 | 这是本阶段最脏的一块，也是能不能"零改动复用"的关键 |
| 1-4 | 暴露 3 个 C ABI：`qa_init` / `qa_call` / `qa_events`（+ `qa_free`）；每条入口照旧走 `catch_unwind` + UTF-8 + 人话错误 | 复用 `ipqa/src/lib.rs:747` 的 `guarded` 范式 |
| 1-5 | IP 侧 `QaKernel.cs` 取代 `QaNative.cs` 的 14 个散装包装；`ipqa.dll` 与 `qa.dll` 并存一个版本周期 | 可回退 |
| 1-6 | **确认 4.7k 行未并入功能已随 `qa-core` 自动进入 ABI**：`localanswer`(775)、`aimatte`(632)、`aimodels`(1,636)、`img_tools`(621)、`custom_engines`(409)、`autotheme`(329)、`iconedit_ai`(327)。⚠ 这 7 个模块**不需要单独移植**（它们本来就在 QA 的 Rust 里，拆 crate 时自动跟着走）；0.5 段已通过**管道**把它们供给了 IP 的两屏 Web，本步只是把下半段换成 `qa_call` 后**逐条回归行为不变**（约 1 人日） | 避免把"回收"误读成"重写"——这正是方案 A 会干的事 |

**回退点 B**：`qa.dll` 与 `ipqa.dll` 并存；`QaKernel.Call` 内部可以路由回旧 `QaNative` 的 14 个导出。**任何一个命令出问题，单独切回 C# 实现即可。**

### 阶段 2：剩余内容表面 + 内核落地（12–18 人日）

Web 宿主在 0.5 段已经建好，这一段只做两件事：**换掉下半段实现** + **补齐剩下的内容页**。

| # | 动作 | 说明 |
|---|---|---|
| 2-1 | `QaRouter` 下半段从"命名管道"换成 `qa_call`（P/Invoke 到 `qa-core`） | **上层零改动**；回退 = 切回管道 |
| 2-2 | 迁 OCR 结果 / 翻译 / 二维码 / 剪贴板历史（对应 QA 的 `ocr.html` / `trans.html` / `qr.html` / 剪贴板页） | 这四个是"今天 IP 用 XAML 重画过一遍"的，迁过去 = 消掉一份重复 |
| 2-3 | 迁 图标编辑 / 更多引擎"我的页"（`iconedit.html` / `gridpreview.html`） | 图标编辑 invoke 密集，要压并发（`PENDING_MAX=128` 的上限在 `bridge.js` 里） |
| 2-4 | **WebView2 缺失时的降级路径**：启动探测 `GetAvailableCoreWebView2BrowserVersionString`，缺失则自动回 WPF 表面 | 这是 §10 Q2 的落地 |
| 2-5 | 旧窗口保留一版 + 每表面一个开关 | 回退点 C |

**回退点 C**：每个表面一个开关；关掉即回 WPF 实现。**建议开关保留到下一个大版本。**

### 阶段 3：收敛与退役（10–15 人日）

| # | 动作 |
|---|---|
| 3-1 | 删掉被 web 取代的**结果类窗口**：`OcrResultWindow`(465) / `TranslateWindow`(601) / `QrWindow`(264) / `IconEditorWindow`(666) / `ClipboardHistoryWindow`(171) / `BarGridWindow.Pages`(385) ≈ **2,552 行**。⚠ **17 个设置 View 一个都不删**（§5.3：它们没有 QA 对应物）。自检里对应用例改测 web 表面（jsdom 套件并入） |
| 3-2 | 横条/网格页/原生表面**冻结边界**：写进 `DECISIONS.md`，附 §5.2 归属表 |
| 3-3 | 四条 `Ensure*Native` 扩到 `qa.dll`，并把"资产溯源戳校验"也做成构建期断言 |
| 3-4 | 双门禁：`--selftest`（原生）+ `tools/test-ui.js`（web），两条都在 CI |
| 3-5 | 终局二选一（用户拍板，见 §10 Q5）：QA 归档 / QA 保留为金丝雀 |

---

## 八、跨栈技术难点：逐条给结论

### 8.1 wry 与 WPF 共存（`build_as_child` / 消息循环归属 / tao 与 Dispatcher）

| 子问题 | 结论 | 证据 |
|---|---|---|
| wry 能否挂到外部 HWND 上 | ✅ **能**。`build_as_child<W: HasWindowHandle>` 接受任何实现了 `raw-window-handle 0.6` 的对象，内部建 `WS_CHILD | WS_CLIPCHILDREN` 容器窗口 | `wry-0.57.1/src/lib.rs:1571`、`wry-0.57.1/src/webview2/mod.rs:238` [已核实] |
| 是否要求 STA | ✅ 它自己 `CoInitializeEx(COINIT_APARTMENTTHREADED)` | `wry/src/webview2/mod.rs:121` [已核实] |
| **tao EventLoop 与 WPF Dispatcher 能否同进程** | ❌ **不能**。`tao::EventLoop::run()` 会接管线程消息循环，`Dispatcher.Run()` 也就再也拿不到泵；反过来 WPF 的泵会抢 tao 的 `GetMessage`。**两个消息泵只能有一个。** | `t.rs:2287` 的事件循环 + `App.xaml.cs` 的 `Dispatcher` [推断（机制确定，需实验确认症状：窗口无响应/事件不来）] |
| 所以能不能"用 wry 但不跑 tao" | ⚠️ **理论可行、实际不推荐**。你还是得自己建 HWND、自己管 `WebView` 生命周期，而 `WebView` 不是 `Send`（`t.rs:19-21`），必须 thread_local；同时 wry 的回复走 `eval_in` → 需要主线程泵 → 又回到 §6.3 那个坑 | 反推荐理由充分 |
| **正确做法** | IP 侧**不用 wry/tao**，直接用 `Microsoft.Web.WebView2`（官方 COM 封装，`WebView2` WPF 控件基于 `HwndHost`）+ WPF 自家 Dispatcher。wry 留在 QA 仓库。**共享的是前端与内核，不是宿主。** | — |

### 8.2 WebView2 是否必须引 WinRT 投影

**结论：不需要。+0.80 MB。[已核实]**

- 本机 nuget 缓存里 `microsoft.web.webview2/1.0.2792.45` 的 `.nuspec`：非 UAP 目标**依赖组为空** → 不拉 `Microsoft.Windows.SDK.NET.Ref`，不拉 `WinRT.Runtime.dll`。
- 三个必进产物的实测字节：`Microsoft.Web.WebView2.Core.dll` **589,376** + `Microsoft.Web.WebView2.Wpf.dll` **83,016** + `runtimes/win-x64/native/WebView2Loader.dll` **165,440** = **837,832 B**。
- 那套 `Microsoft.Web.WebView2.Core.Projection.dll`（597,056 B）住在 `lib_manual/net6.0-windows10.0.17763.0/` 下，**只有当 TFM 带平台版本（`net10.0-windows10.0.x`，也就是 IP 刻意避开的那个 25.7 MB）才会被选中**。IP 现在是 `net10.0-windows`（`csproj:22`）→ 走 `lib_manual/netcoreapp3.0` 的纯 COM interop。
- **仍需实验的一次确认**：`dotnet add package Microsoft.Web.WebView2` → `dotnet publish` → 检查输出目录**没有** `WinRT.Runtime.dll` / `Microsoft.Windows.SDK.NET.dll`，并对比 exe 字节增量是否落在 +0.8 MB 量级。
- **运行时依赖**：本机已装 `158.0.4370.61`（859 MB，系统共享，`C:\Program Files (x86)\Microsoft\EdgeWebView\Application\`）。Win10 1809 裸装环境可能没有 → 需要在启动时 `GetAvailableCoreWebView2BrowserVersionString` 探测，缺失则**降级回 WPF 表面**（而不是弹错误）。这是 §10 Q2 的决策依据。

### 8.3 与 ipglass 的叠加顺序（最可能翻车点 #1）

**结论：分层窗口 + WebView2 子窗口 = 不可行。**

推理链 [已核实]：
1. `ipglass` 是**独立的原生窗口**，不是 WPF 里的控件：*"自己开一个无激活的置顶窗口，排在 Qbar 窗口正下方一档（`SetWindowPos` 的 `hWndInsertAfter` 直接给 Qbar 的 hwnd）……出图方式：渲染到离屏纹理 → staging 回读 → GDI `StretchDIBits` 贴到窗口 DC"*（`ipglass/src/lib.rs:1-16`）。
2. 所以"磨砂"这件事发生在 **WPF 窗口之外的另一个 HWND** 上；WPF 那层必须**真的透**才能看见它。
3. WPF 要"真的透"只有 `AllowsTransparency="True"`（= `WS_EX_LAYERED`）这一条路——IP 明确这么做了：`BarGridWindow.xaml:9`、`FileDialogBarWindow.xaml:12`、`QbarWindow.xaml.cs:794`（*"「液态磨砂」主题必须走分层窗口"*），且注释记着分层/非分层是**建 HWND 时定死**、运行期改不了（`UI/AppHost.Windows.cs:259,295`）。
4. `HwndHost`（以及 WebView2 WPF 控件）在 `WS_EX_LAYERED` 父窗口里**不参与分层合成**：子 HWND 的画面被当作不透明矩形贴上去，alpha 全丢。

**所以**：
- 横条 / `BarGridWindow` / `QbarWindow` / `FileDialogBarWindow` / 手势覆盖层 → **永久 WPF**，不进 WebView。这不是懒惰，是平台限制。
- 若将来非要在磨砂面板里放 web 内容，只有一条路：改用 **`WebView2CompositionController`（DirectComposition 宿主）+ 自己画圆角/阴影/染色**，等于把 `ipglass` 那 2,492 行重做一遍，且要放弃 `AllowsTransparency`。**明确不做。**
- **需实验**（确认症状，用于写进文档警示后人）：建一个 `AllowsTransparency=True` 的 WPF 窗口 + `HwndHost` → 放一张半透明位图 → 看子窗口区域是否被填成不透明矩形。

### 8.4 IPC 面：146 条命令 + 流式 + 多引擎状态

| 子问题 | 结论 |
|---|---|
| 146 → C 导出会不会爆 | **不导出 146 个**。`qa_call(cmd, json)` 一条通道；`generate_handler!` 的注册表直接当查找表（`qa-macros/src/lib.rs` 生成的 invoker 统一签名 `fn(&Ctx,&Value)->Result<Value,String>`）[已核实] |
| `Ctx`（"谁在调我"）怎么过边界 | QA 用 `Ctx` 做脱敏（`get_config` 按 label 决定给不给密钥，`qa-macros/src/lib.rs:31-43`）。IP 侧把 `Ctx` 换成 `{caller:"settings"|"ocr"|"bar", elevated:bool}` 由壳填入 —— **这是必须保留的安全语义，不能丢** |
| 流式（翻译逐字） | 事件环 + `DispatcherTimer(100ms)` 拉取。**不要在 Rust 回调里直接进 C#**（`iphook` 已经用血写过这条规则：300 ms `LowLevelHooksTimeout`、零分配零锁）[已核实 `iphook/src/lib.rs:14-27`] |
| 多引擎状态（OCR 逐引擎） | 同上，事件携带 `{cmdId, stage, engine, ok, detail}` |
| 同步阻塞命令 | 统一 `Task.Run`。且**新规矩**：`qa-core` 里所有命令默认被视为异步（QA 现在的"同步跑主线程"必须死） |

### 8.5 线程模型冲突：谁拥有主线程

**结论：WPF 拥有主线程。且 qa-core 从此不许创建窗口。**

- QA 现在的三条铁律是"同步命令跑主线程 / 建窗改窗只在主线程 / 窗口存 thread_local"（`t.rs:14-21`）。合并后**第 2、3 条作废**：qa-core 里不再有窗口，窗口全在壳里。
- 这需要改 QA 的 **15 个 `WebviewWindowBuilder::new` 点 + `__qs_window_op`**：把"建窗"改成"返回一个意图"，由壳执行。**这是阶段 1 里最容易被低估的工作量**（每个建窗点背后都有 DPI/尺寸上下限/定位计算，见 `t.rs:1202-1340` 的 `build()` 全流程，含 `WebViewBuilder::new_with_web_context` 于 `t.rs:1301`）。
- **硬规矩**：任何需要 Dispatcher 的命令一律 `BeginInvoke`，**禁止 `.Invoke()` 同步等待**。理由就是 QA 已有的那条事故：主线程被文件对话框占住 → `reply()` 送不回来 → 用户看到"30 秒前就弹出来的超时错误"（`bridge.js` 长注释）。

### 8.6 单实例 / 钩子 / 快捷键 / 托盘 / 自启

| 面 | 现状冲突 | 结论 |
|---|---|---|
| 低级鼠标钩子 | IP `WH_MOUSE_LL`（`KeyboardHook.cs:550`）+ QA `WH_MOUSE_LL`（`hook.rs:846`） | **单进程只有一个钩子链**：合并后必须只留 `iphook` 一家（它有无锁环 + 时间预算纪律）。**若走方案 E（双进程）则必然叠加**——系统链上两条 `WH_MOUSE_LL`，每次鼠标事件过两遍，双击/中键可能双触发 |
| 键盘钩子 | IP `iphook`（原生，独立宿主进程）+ QA `WH_KEYBOARD_LL`（`hook.rs:846`） | 同上，只留 `iphook`。QA 的"按键触发引擎（26 条 hotkey）"改成向 `iphook` 注册 |
| 快捷键独占 | 两套 `RegisterHotKey` 表 | 合并成一张表 + 冲突检测自检（启动时检测并报人话） |
| 托盘 | 两边各一个 | 单进程只能有一个 → 用 IP 的 `TrayIcon.cs` |
| 自启 | IP `StartupTask.cs`（注册表）vs QA 注册表 **+ 计划任务 HIGHEST**（`autostart.rs:23,63`） | **必须重新设计"提权"语义**：IP 已有"钩子宿主提权"这套（`AppHost.HookHost.cs:432-448`）。QA 的"登录即以管理员启动"是个**安全姿态选择**，不该被顺手继承 |
| 单实例 | 两套互不可见 | 合并后一套；过渡期若双进程并存，需在协议层做"我在跑"的握手 |

### 8.7 配置模型合并

| | QA | IP |
|---|---|---|
| 文件 | `config.json`（可能是 `{"qsEnc":1,"kdf":"argon2id",…}` 信封） | `settings.json`（315–415 KB 量级） |
| 加密 | AES-256-GCM + Argon2id，密码在 `backup.key`（DPAPI 封） | `CryptoBox` + `SettingsStore` |
| 同步 | `webdav.rs` 1,103 行 + `backupdiff.rs` | `Core/Sync`（`WebDavClient` / `SyncService` / `BackupMerge`） |
| 迁移 | `ipqa_qa_import` 只读不解密写回（`ipqa/src/lib.rs:58-62`） | `Core/Qa/QaImport.cs` 433 行 |

**结论：不合并格式。** 改为"qa-core 接受壳注入的配置 JSON，自己不再落盘"。理由：两套信封都已上线，用户机器上都有真实数据，合并格式的收益（省一个文件）远小于风险（解密失败=全量配置丢失，而 IP 的 `SettingsStore.cs:193,559,1807` 已经有三处"配置坏了怎么办"的血泪注释）。

**必须处理的一件事**：QA 的密钥类字段（OCR/翻译 Key、WebDAV 密码、GitHub token）在合并后进入 IP 的 `settings.json` → **IP 的 415 KB 明文配置里会多出一堆密钥**。要么进 `CryptoBox`，要么沿用 QA 的 DPAPI 封存。这是 §10 Q4。

### 8.8 资源资产：从"一次性脚本"到"自动跟上"

| 现状 | 目标 |
|---|---|
| 184,567 B `bar-engines.json` 是**手工脚本产物**，提交入库，无溯源 | 构建期从 `qa-core` 的 `engines.rs` 生成（它已经有 `build.rs::build_engines_gz`，`engines.rs:36-57`），产物带 `commit + sha256` |
| 774,135 B `qa-icons.zip` 冻结在打包时刻 | 同上，构建期重打 |
| 无 CI 校验 | CI：重生成 → `git diff --exit-code` 必须为空 |
| 缺图标 → 静默退化成字母徽标 | 自检断言：`BarCatalog.All` 里每个 `iconFile` 都能在 zip 里找到；缺失即 FAIL（而不是 SKIP） |

**成本**：2–3 人日。**收益**：从此"QA 改了引擎表，IP 自动跟上"，且**不会静默**。

### 8.9 体积与启动回归预算

| 项 | 数值 | 状态 |
|---|---|---|
| WebView2 托管三件套 | +837,832 B | [已核实] |
| `qa-ui.zip`（前端 4.36 MB → deflate） | 约 +1.8 MB | [已核实 `Cargo.toml` 注释] |
| 退役被 web 取代的结果类窗口（≈2,552 行，见 §7 阶段 3-1；**17 个设置 View 一个都不删**） | −0.1~−0.3 MB | [推断] |
| **净** | **25.4 – 25.6 MB** | 建议红线 **≤ 26 MB**（余量只剩 0.4 MB，所以这条红线要写进 CI） |
| 冷启动 | **不变 718 ms**（前提：**启动路径上不许创建任何 WebView**；首屏设置页按需创建） | [推断，需实验] |
| 首次开设置页 | +100~300 ms（`CreateCoreWebView2EnvironmentWithOptions` + 首帧） | [需实验] |
| 常驻内存 | **不变**（当前 233–386 MB，见 `iphook/src/lib.rs:8-12`）；WebView 只在页面开着时存在，关闭须确认 renderer 真的退出 | [需实验] |
| 若退化回 WPF 表面 | 加 0 ms | 降级路径必须实现 |

**验证方法（具体到命令）**：
```powershell
# 启动：5 轮取中位数，与 718 ms 基线比
python tools/bench_start.py dist\1.8.16\InputPlus.exe <新版本exe> 5
# 常驻内存：开/关设置页各采样 10 次私有内存与 WebView2 子进程数
Get-Process InputPlus,msedgewebview2 | Select ProcessName,Id,WorkingSet64,PrivateMemorySize64
```

### 8.10 自检覆盖的迁移（一条容易忽略的债）

- IP 的自检能覆盖 WPF，是因为它有**离屏渲染**（`UI/RenderTools.cs`：2,485 行，`AllowsTransparency` + 离屏 + 像素比对），能真的把界面画出来量像素。
- **WebView 表面画不出来**。所以「设置页第 7 个开关的位置对不对」这类断言，在 web 化之后必须换成 jsdom 断言（QA 的 `tools/test-ui.js` / `test-shared.js` / `test-pages.js`）。
- 结论：**接受"双门禁"**（`--selftest` 管原生 + jsdom 管 web），并在 CI 里都跑。不要幻想"一套自检管两个世界"——那正是现在 `ipqa` 被迫在 Rust 里重写断言的痛。

---

## 九、"可进一步优化的地方"（按 影响面 × 成本 排序）

> 说明：`docs/AUDIT-2026-12-03-ROADMAP.md` 已有 30+ 条带证据的技术债清单（版本真相、CI 必红、进程边界、可观测性、i18n 缺译 640 处…）。**本节不重复它**，只写与"并入 QA"这条线强相关、或审计之后新增长出来的。

| # | 优化点 | 证据 | 影响面 | 成本 | 建议 |
|---|---|---|---|---|---|
| 1 | **`Core/Qbar`(15,985 行/25 文件) 与 `Core/Bar`(5,599 行/24 文件) 的边界重叠**：两者都在做"名字匹配 + 拼音 + 别名 + 最近使用 + 收藏"。`QbarPinyin` / `QbarNameScore` / `QbarDictionary` vs `BarStrings` / `BarCatalog` / `BarRecent` | `ls Core/Qbar Core/Bar` [已核实] | ★★★★★ | 中 | **合并成一个 `Core/Launcher`**：`NameMatch` / `Pinyin` / `Aliases` / `Recency` 各一份。QA 的 `bar_items.rs` + `engines.rs` + `favquick.rs` 正好是同一组概念——**趁阶段 1 一起做，否则 qa-core 会把第三份实现带进来** |
| 2 | **资产流水线一次性脚本**（§3.2） | `convert-qa-engines.py:13-14` | ★★★★★ | **低（2–3 人日）** | 阶段 0 |
| 3 | **四个 cdylib 的 C ABI 纪律没有机械化**：`catch_unwind` / UTF-8 / 人话错误 / 谁分配谁释放 四条约定只写在注释里 | `ipqa/src/lib.rs:13-30`、`QaNative.cs:30-40` | ★★★★ | 低 | 加一条"ABI 门禁"：Rust 侧导出一个 `qa_abi_selftest()` 返回自检结果；C# 启动时（自检模式下）调它并断言 ≥ N 项 |
| 4 | **自检 40,208 行（17.3%）的维护成本**：`Check(` 4,349 处，且 `ipqa` 还要跨 FFI 重写断言 | 统计 + `ipqa/src/lib.rs:1155+` | ★★★★ | 中 | ① 把"跨边界断言"下沉到 `qa-core` 自己的 `cargo test`，C# 只断言"通道能通"；② `SKIP` 必须显式计数并在 CI 里设上限（历史事故：ipqa 缺失导致 `EnsureInit` 走 SKIP，全量自检一片绿） |
| 5 | **`Settings` 巨型化**（`Core/Settings` 21 文件 / 10,749 行 + 415 KB `settings.json` 启动加载 2 次） | `ls Core/Settings`；审计 #5 | ★★★★ | 中 | 阶段 1 之前先做"单次加载"（审计已列为两周项）；`qa-core` 的配置注入要求"一份配置只读一次"，两者的动机一致 |
| 6 | **42 个 Window `.xaml` 的重复样板**：`Theme/WindowChrome.cs` 243 行注释在讲"分层窗口的边缘不抗锯齿"，每个窗口各自处理 `AllowsTransparency`/阴影/入场动画 | `ls UI/Windows/*.xaml`（42）、`BarGridWindow.xaml.cs:38-46`、`AppHost.Windows.cs:259-300` | ★★★ | 中 | 抽 `LayeredWindowBase` / `ChromeWindowBase` 两个基类；**在阶段 2/3 退役视图之前做，收益最大** |
| 7 | **启动链无耗时埋点**（审计 #32 已提） | `AUDIT-2026-12-03-ROADMAP.md:97` | ★★★ | **低** | 阶段 2 必须做——不埋点就量不出 WebView 的启动增量 |
| 8 | **`ipqa` 的 `wechat_ocr.rs` 2,673 行是全仓最长的单文件 Rust** | `wc -l` | ★★ | 中 | 不动（它是踩坑记录，动它的风险大于收益）；只在阶段 1 拆模块时保持原样搬 |
| 9 | **`iphook` 的"可选降级"仍会静默**：缺 dll 时退回托管钩子，而四项修复只在原生层 | `csproj:220-228` 注释 | ★★★ | **低** | 加一条自检：`iphook_is_running()==1` 否则 FAIL（今天只是日志） |
| 10 | **无 `LibraryImport`（0/483 个 `DllImport`）** | 审计 #P/Invoke | ★★ | 低 | .NET 10 下 `LibraryImport` 免 marshalling 开销；但**不要在这次合并里顺手做**（会把 diff 搅浑）。列进下个独立批次 |

---

## 十、必须由用户拍板的决策点

> 每条给选项 + 推荐。**Q1、Q5 决定整个方案走向**，其余可在阶段内再定。

### Q1. UI 层是否允许引入 WebView？

| 选项 | 含义 | 代价 |
|---|---|---|
| A. 不允许（继续全 WPF） | 前端 45,881 行永久放弃复用 | 每版税保持 0.8–3.3 人日；设置页永远两套 |
| B. 只允许在**非分层**内容窗口用 | 设置/OCR/翻译/图标编辑/剪贴板/二维码 | +0.8 MB；**横条仍是两份** |
| **C. 允许（推荐）= B** | 同上 | 同上 |

**推荐 B**。理由：分层窗口这条死路（§8.3）让"全 Web 化"不成立；而**设置页 + 内容页**恰好是重复量最大（~23k vs ~33k 行）、性能最不敏感的部分。横条那一份重复用"QA 最终停止独立发版"来消除，而不是用 WebView 消除。

### Q2. 能否接受多一个 WebView2 运行时依赖？

| 选项 | 说明 |
|---|---|
| A. 不接受 | 方案 B/F 作废，回到方案 C（只共享内核） |
| **B. 接受，但必须可降级（推荐）** | 启动探测 `GetAvailableCoreWebView2BrowserVersionString`，缺失则**自动回 WPF 表面**（不弹错误、不阻止启动） |
| C. 接受，硬依赖 | 简单，但会让 Win10 LTSC / 精简版用户直接不能用设置页 |

**推荐 B**。成本：约 1 人日（写降级路径 + 一条自检）。收益：把"新增系统依赖"从"产品风险"降成"体验降级"。

### Q3. 是否愿意让 QA 停止独立发版？

| 选项 | 影响 |
|---|---|
| A. 立刻停 | 迁移期失去"金丝雀"与"迁移源"；一旦 IP 侧出问题没有对照 |
| **B. 保留到阶段 3 结束（推荐）** | QA 继续发版，正好用来验证"共享产物"是否真能做到 0 改动 |
| C. 永久保留双产品 | 共享产物长期维护，横条永远两份（税=0.8 人日/版里那一小部分） |

**推荐 B**。它让"每版税"这件事变成可测的实验：阶段 1 之后，QA 发 5 个版本，数 IP 改了几行。**如果答案是 0，方案就被证明了；如果不是 0，正好暴露漏掉的耦合面。**

### Q4. 合并后的密钥放哪？

| 选项 | 说明 |
|---|---|
| A. 直接进 IP 的 `settings.json` | 简单，但 415 KB 明文配置里会出现各家 API Key |
| **B. 沿用 QA 的信封（Argon2id + AES-GCM + DPAPI 封的 key）（推荐）** | 已有 560 行实现（`crypto.rs`），迁过来即可；用户已经习惯"备份要密码" |
| C. 进 IP 的 `CryptoBox` | 两套加密并存，心智负担 |

**推荐 B**。注意：选了 B 就意味着"备份/恢复"要能处理两套格式——这条要写进自检。

### Q5. 终局是"一个产品"还是"两个产品共享内核+前端"？

| 选项 | 构造差别 | 建议 |
|---|---|---|
| **A. 一个产品（IP），QA 在阶段 3 后归档（推荐）** | 横条那一份重复最终消失；税→0 | 若 QA 还有独立用户群，需要一次"迁移公告 + 数据导入"（`QaImport.cs` 已经能读 QA 的加密配置） |
| B. 双产品长期共存 | 共享产物永久维护；横条永远两份 | 只有在"QA 有独立用户/独立定位"时才选 |

**推荐 A**，但**不要求在阶段 0 就承诺**——阶段 0/1 的产物对两种终局都是共用的，等阶段 2 结束、拿到真实数字（每版税、WebView 稳定性、用户反馈）再定。

---

## 十一、任务分解（≤5 个任务，按依赖排序）

### 11.1 需要的包 / 依赖

```
# IP 侧新增（前端）
- Microsoft.Web.WebView2@1.0.2792.45   # COM 封装，非 WinRT；+0.80 MB（Core 589KB + Wpf 83KB + Loader 165KB）
- 系统依赖：Edge WebView2 Runtime（Evergreen，Win11 预装；本机已装 158.0.4370.61）

# qa-core 侧新增（Rust）
- serde / serde_json / ureq(native-tls, 已 vendor) / image / ort(load-dynamic) / aes-gcm / argon2 / sha2 / hmac
  （全部沿用 QA 现有版本，不引入新 crate）

# 构建/校验（仓库内已有，不新增）
- python（tools/*.py）、pwsh（tools/*.ps1）、node（QA 的 jsdom 套件）
```

### 11.2 任务表

| ID | 任务 | 主要文件（规划路径） | 依赖 | 人日 | 优先级 |
|---|---|---|---|---|---|
| **T01** | **基础设施与止血**（= 阶段 0）：资产流水线去硬编码 + 溯源戳 + CI 漂移门 + 覆盖矩阵脚本（**输入＝产品文档 §2.4 机器可读块**）+ `DECISIONS.md` 规矩 | `src/InputPlus/tools/convert-qa-engines.py`、`tools/pack-qa-icons.ps1`、`tools/qa-coverage.ps1`、`.github/workflows/build.yml`、`DECISIONS.md`、`docs/design/SURFACE-OWNERSHIP.md` | — | 3–5 | **P0** |
| **T02** | **qa-core 抽取 + 单一 ABI**（= 阶段 1）：拆 `main.rs` 成 `commands/*`、剥 `config.rs` 落盘、3 个导出（`qa_init/qa_call/qa_events`）+ 事件环、`qa.dll` 与 `ipqa.dll` 并存、确认 7 个未并入模块随 crate 自动进 ABI | `Quick Achieve/src/qa-core/{lib.rs,abi.rs,events.rs,commands/*.rs}`、`InputPlus/src/InputPlus/Core/Qa/QaKernel.cs`、`Core/Qa/QaAbiSelfTest.cs` | T01 | 20–30 | **P0** |
| **T03** | **功能补齐快车道**（= 阶段 0.5）：QA `--headless` 拆壳 + 命名管道服务 + `WebSurfaceHost` + 设置**分组导航 + 2 屏新 Web** + `QaRouter`（管道态）+ 网格页独立热键。**这一段就让用户拿到「QA 全功能」** | `Quick Achieve/src/{main.rs,ipc_pipe.rs,headless.rs}`、`Core/Web/{WebSurfaceHost.cs,QaUiPack.cs,BridgeScript.cs}`、`Core/Qa/QaRouter.cs`、`UI/Windows/SettingsWebHost.*`、`Core/Bar/BarService.cs`（`:241` 空实现） | T01 | 10–15 | **P0** |
| **T04** | **剩余内容表面 + 内核落地**（= 阶段 2）：`QaRouter` 下半段从管道换成 `qa_call`（**上层零改动**）+ 迁 OCR/翻译/二维码/剪贴板历史/图标编辑/更多引擎"我的页" + WebView2 缺失降级 + 每表面一个开关 | `Core/Web/QaUiPack.cs`、`UI/Windows/{OcrResultWindow,TranslateWindow,QrWindow,IconEditorWindow,ClipboardHistoryWindow}.*`（改造）、`Core/Deploy/WebView2Probe.cs`、`SelfTest.Web.cs` | T02,T03 | 12–18 | P1 |
| **T05** | **收敛与退役**（= 阶段 3）：**退役 5 个结果类窗口 ≈2,552 行（17 个设置 View 一个都不删）**、表面边界冻结、`EnsureQaNative` + 资产溯源戳断言、双门禁进 CI | `docs/design/SURFACE-OWNERSHIP.md`、`.github/workflows/{build,release}.yml`、`InputPlus.csproj`（新增 `EnsureQaNative`）、`UI/Windows` 5 个结果类窗口（删）、`tools/test-ui.js`（接入） | T04 | 10–15 | P2 |

> **任务↔阶段是一一对应的**（T01=0 / T03=0.5 / T02=1 / T04=2 / T05=3），只是为了把"能并行"的两条线拆成两个任务（T02 只动 Rust、T03 只动壳），所以**编号顺序 ≠ 执行顺序**：T02 与 T03 在 T01 之后**并行开工**。
>
> **人日口径（三句话，避免各章数字打架）**：
> 1. **F 本体 = T01+T02+T04+T05 = 45–68 人日**（= 阶段 0+1+2+3）。⚠ 这个数**已经借用了 0.5 段的 Web 宿主产出（3–5 人日）**——阶段 2 的 12–18 是按"宿主已存在"估的。**若整段跳过 0.5**，宿主得在 T04 自带，则为 **48–73 人日**，且"功能齐全"要等到阶段 3 结束。
> 2. **含 T03 快车道 = 55–83 人日**（多花那 10 人日买的是"时间"不是"功能"）。
> 3. **用户能感知的里程碑**：第 **13–20 人日**（T01+T03 完成）＝「QA 全部功能都能用」；第 55–83 人日＝「只有一份实现」。

### 11.3 共享知识（跨任务的约定，写进 T01 的 `DECISIONS.md`）

1. **命令信封统一**：`{"ok":true,"data":…}` / `{"ok":false,"error":"中文人话"}`，UTF-8，谁分配谁释放（`qa_free`）。
2. **`qa_call` 一律不在 Dispatcher 线程调用**；需要 Dispatcher 的命令用 `BeginInvoke`，**禁止同步等待**。
3. **Rust 回调不进 C#**：事件只入无锁环，C# 用 `DispatcherTimer(100ms)` 拉。单批 ≤ 64 条，单条 ≤ 4 KB。
4. **qa-core 不建窗口、不落盘、不装钩子**。窗口归壳、配置归壳、钩子归 `iphook`。
5. **表面归属以 `SURFACE-OWNERSHIP.md` 为唯一裁决**；新增表面必须先在表里落一行（`native` / `web` / `kernel`）再写代码。
6. **`Ensure*Native` 纪律延续**：Release 缺任何一个 dll 直接红；新增 `qa.dll` 时同步加一条，且**资产溯源戳校验**也做构建期断言。
7. **双门禁**：`--selftest`（原生）+ `tools/test-ui.js`（web），两条都在 CI，任一红即拦合并。

### 11.4 任务依赖图

```mermaid
graph LR
  T01["T01 基础设施与止血<br/>阶段 0 · P0 · 3–5 人日"] --> T03["T03 功能补齐快车道<br/>阶段 0.5 · P0 · 10–15 人日<br/>★ 用户在此拿到全功能"]
  T01 --> T02["T02 qa-core + 单一 ABI<br/>阶段 1 · P0 · 20–30 人日"]
  T03 --> T04["T04 剩余内容表面 + 内核落地<br/>阶段 2 · P1 · 12–18 人日"]
  T02 --> T04
  T04 --> T05["T05 收敛与退役<br/>阶段 3 · P2 · 10–15 人日"]
```

**关键路径**：`T01 → T02 → T04 → T05` = **45–68 人日**（F 本体）。`T03` 与 `T02` **并行**，不占关键路径，但它是**用户感知的第一条线**：
- **第 13–20 人日**（T01+T03）：功能齐了（此时 `T02` 才做了约 1/3）；
- **第 55–68 人日**（T01+T02+T04+T05）：单一实现收口。

⚠ `T04` 依赖 `T03` 只依赖其中**一件东西**：`WebSurfaceHost`。所以若跳过阶段 0.5，`T04` 要自带宿主（+3–5 人日，关键路径变 48–73）；若做了阶段 0.5，`T04` 复用它、一行不改。

---

## 十二、我认为最可能翻车的两个技术点

1. **分层窗口与 WebView2 的不可组合性（§8.3）**。它会把"统一到 Web 前端"这个最省力的想法，强行砍成"只有内容页能 Web 化"。如果团队没有在第一天就接受这个约束，很容易在横条上试两周再退回——**建议：阶段 2 的第一天就把"横条不进 WebView"写进文档并冻结。**
2. **主线程归属 + 同步命令（§8.5）**。QA 的 146 条命令里有相当一批默认"跑在主线程上、可以阻塞"（文件对话框、`recv_timeout(300s)`、ONNX 下载 1800s）。把它们搬进 WPF 的 Dispatcher 线程，**症状会从"WebView 页面转圈"变成"整个 IP 界面卡死"**——后者严重得多，而且是用户天天在用的托盘程序。**建议：阶段 1 就把"命令默认异步 + 禁止同步等待 Dispatcher"写成 CI 可检的门禁（扫 `Dispatcher.Invoke(` 与 `Wait(`），而不是靠 review。**

---

## 十三、修订记录（本文 v2 相对 v1 的改动，供评审对照）

| # | 改了什么 | 为什么必须改 | 结论有没有变 |
|---|---|---|---|
| 1 | §5.2 拆成"原生表面 / 新增 2 屏 Web / 网关导航"三行，**删掉"17 个分节页 → WebView2"**；新增 §5.3 逐分节表 | v1 把 IP 的 17 个 View 与 QA 的 9 个分页当成同一组东西。实测 QA `settings.js` 里 `手势/图层/宏/Lua/keymap/gesture/layer/macro` 命中**全为 0** → 交叉只发生在 `general/look/grid/appbind/scope/data/about` 七个分节，而 `engines`/`extras` 两屏 IP **今天不存在** | **没变（还是 F），但改造面变小**：设置页 20–30 → **2–3 人日**；F 总迁移 48–75 → **45–68** |
| 2 | §5.2/§4/§4.五 的"每版税 ≈ 0"拆成**三栏**：后端 0 行 / 内容页 UI 0 行 / 原生表面按需 | v1 自相矛盾：同一段既说 0，又说原生表面要手工 | 没变，但补了**估算**：QA 大改 `bar.js`（按 20% ≈ 1,400 行）→ IP 侧 ≈ **1,400×8/400 ≈ 28 人日**（这就是"横条永久 WPF"的真实价格，用户必须知情） |
| 3 | 新增 §4.E′ + 阶段 0.5 + 回退点 A5；阶段 2 改名并降到 12–18 | v1 把 E 直接否掉，漏了"E 改 headless"这条路 | 没变（F 仍推荐），但**路线变了**：先 0.5 再 F。E-headless **7–11 人日**、上层产出零作废 |
| 4 | 新增 §5.4 三面板收敛 + 最终键位表 | 合并后 Qbar/横条/网格页 + QA 横条/网格页 = 同一件事两套语义，v1 完全没写 | 新增判断：保留三个 IP 面板、**补 `Ctrl+Shift+G`**（修 `BarService.cs:241` 空实现）、QA 横条与网格页退役 |
| 5 | §11 任务表与依赖图对齐阶段表 | v1 的 T03/T04 与 §5.3、阶段 0.5 已经对不上（T04 还写着"迁设置"、T05 还写着删 `UI/Views/*`） | 任务数仍 5 个，**编号顺序 ≠ 执行顺序**（T02/T03 并行） |
| 6 | §3.8 加"取数窗口"警告 | QA `CHANGELOG.md` 停在 **v3.0.2**，而代码是 **3.0.8** → 最近 6 版无记录，用 CHANGELOG 算每版税会把改动量算成 0 | 没变（`L_rust`/`L_ui` 本来就取自 `git diff`） |

**与产品文档（`QA-FEATURE-MATRIX-2026-12-11.md`）的对接口径**（阶段 0-4 的覆盖矩阵以它为准）：

- **输入用 §2.4 机器可读块**（`功能点ID|状态|主并入方式|名称`，70 行），不要正则扫 §1 的表——§1 第 5 列有 8 行是**复合码**（`【D】+【W】` 等），直接 `== "【W】"` 会漏 8 项。§2.4 已统一取首个码。
- **矩阵判据是"功能可用性"，不是"代码复用性"**。所以 `F4`（主题）/`F15`（本地答案）判 ✅ 是对的：IP 确有自研等价物，用户能感知。但它们**没有复用 QA 代码**（`autotheme.rs` 329 / `localanswer.rs` 775 grep 零命中），所以在本文里算**双实现**，记进 §3.1 的漂移面，而不是算进"已复用"。
- `C13` 是 IP 独有功能，剔除；`§2.2` 的 `W45/K7/D3/N15` 与 §2.4 一致。

---

## 十四、红队审查与 F′ 修正（对本文 §1–§13 的对抗性复核）

> 本节是**自我攻击**，不是补充论证。§1–§13 一律保留原样以便追溯；凡是本节判定为错的地方，以本节为准。
> 触发原因：用户问"这真的是最好的方案吗？还有优化空间吗？考虑周到吗？"。交付总监独立提出 10 条刺（C1–C10），我逐条处置，并自补 1 条（R11）。
> 本节已过一轮**自我复核（v2）**：初版自报的四个数字里有两处被判为"用数量冒充语义"，已撤回并重算工期。**所有勘误、差异来源与逐行清单集中在 §14.10，不在正文里偷偷改。**

### 14.0 F′ 相对 F 的实质变更（先给结论，细节见后）

**一句话**：F 把「QA 停不停版」放到最后才问、却让前四个阶段都按"双仓双壳"设计；F′ 把这个问题提到第 0 天，把「先让功能齐（目标 A）」定为**默认路线**，把「单一实现（目标 B）」降级为**受触发条件约束的期权**；同时改判 6 项能力的权威源、砍掉 2 个不该迁的窗口、上调内核抽取、并把"规矩"换成 4 道机械闸。

九条实质变更：

| # | 变更 | 类型 |
|---|---|---|
| 1 | **Q3（QA 是否停版）前置到阶段 0**；答案决定阶段 0.5 是否存在 | 决策顺序 |
| 2 | 阶段 0.5 从"快车道"升为**默认路线**；阶段 1/2/3 变成**条件路线**（见 §14.7 的「停靠点」与 §14.8） | 路线 |
| 3 | **权威源改判**：WebDAV / 备份 / 导出导入 / 更新 / 自启提权 / 路径便携 **判回 IP**；qa-core 只保留"算法与厂商适配" | 表面归属 |
| 4 | 阶段 2 **砍掉二维码（qr+qrgen）与剪贴板历史**两个表面 → 12–18 降为 **9–14** | 工作量 |
| 5 | 阶段 1 由 20–30 **上调到 23–35**：`build()` 的同步契约在壳侧化后有**时序空洞**（语义论据，§14.10 里有勘误：原先那条"命令数"论据已撤回） | 工作量 |
| 6 | **数据迁移独立成轨 11–19 人日**，其中 P0（4–6）进阶段 0.5 | 新增工作 |
| 7 | **内存红线**进预算：稳态基线是 **私有 ~60 MB**（不是 233–386 MB），加 Web 后的红线要单独定 | 新增红线 |
| 8 | "反漂移靠规矩"换成 **4 道机械闸**（含 LOC 棘轮），并指出 **IP 的 `--selftest` 今天根本不拦合并** | 防退化 |
| 9 | 方案 C 重评后**仍不选**，但理由从"半个方案"改为"**被 E-headless 严格占优**"；并新增一条 F 未发现的结构性漏洞 R11 | 结论修正 |

**关于「QA 命令面到底几条」（已勘误，以 §14.10 为准）**：本节的初版写"实测 234 条、F 的 146 低估 60%"，并把 ×1.6 当成阶段 1 涨价的依据之一。评审复核后这条论据**撤回**，理由不是数字错了，而是**这个数字根本不驱动成本**——`generate_handler!` 是宏，注册表多 87 项不会多出人日。数字本身仍然是 234（见 §14.10 的复现命令与"为什么另一种数法会得到 145"），但它**不再支撑任何工期结论**。

**F 真正必须认的硬错是另一条**：§11.3-7 写「双门禁：`--selftest` + `tools/test-ui.js`，两条都在 CI，**任一红即拦合并**」——实测 `build.yml:37,139` 把 selftest job 设成了 `continue-on-error`，注释原文「它是**提醒性检查，不拦合并**」。**这个门禁今天不存在**（C8/C9 详述）。

---

### 14.1 十条刺的逐条处置

**总账：接受 8 条（C1 C2 C4 C5 C6 C7 C8 C9）、部分接受 1 条（C3：接受风险、反驳证据与算术）、反驳 1 条（C10：结论不选 C，但理由换成更强的）。**

---

#### C1｜目标错位 —— **接受（这是十条里最要命的一条）**

**刺的原话**：用户要的是"功能齐"（目标 A），F 花 45–68 人日追的是"单一实现"（目标 B），B 是从"并入方式非常糟糕"半句话推断出来的。

**我的处置：接受，并给出可量化的理由。** F 的立论基础是"每版税 0.8–3.3 人日/版，一人全职也跟不上"。这个数字没错，但它解释的是一个**我们从未观察到的事故**。我们**观察到**的事故是另一个：

| 观察 | 数字 | 出处 |
|---|---|---|
| QA 已发版本数 | **158 个** | `grep -c "^## " CHANGELOG.md` |
| 这些版本之后，IP 的功能覆盖率 | **41/70 = 58.6% ✅**，**15 项 ❌**，14 项 ◐ | 产品矩阵 §2.1 |
| 真正复用了 QA 内核的功能 | **7 项（10.0%）** | 产品矩阵 §2.3 |
| 15 项 ❌ 里卡在"IP 没有对应数据结构"的 | **11 项（73%）** | 产品矩阵 §6.1 |

**即：双实现的实际损失形态不是"我每天花 3 小时同步"，而是"这些功能永远没到用户手里"。** 前者是**尚未发生**的人力损耗（可以用"以后会省多少"来论证），后者是**已经发生**的产品损失（70 项里 15 项空着，而且空的多是用户最先摸到的：全局热键、26 个点了没反应的快捷键引擎、网格页、智能直达、收藏夹）。

**F 拿未来的、假设的成本，去换当下的、已确认的损失 —— 优先级反了。**

**目标 A 的最小可行解（A-min）**

| 组成 | 人日 | 依据 |
|---|---|---|
| 阶段 0 的止血三件（0-1/0-2/0-3） | 2–3 | 与 F 同 |
| E-headless 桥（QA 加 `--headless` + 命名管道 + IP 侧客户端） | 7–11 | §4.E′ 原估，实测支持（见 C3：所有耦合都收在 `t.rs` 垫层，headless 只是"跳过初始化"） |
| Web 宿主 + 设置分组导航 + 2 屏新 Web（`engines`/`extras`） | 3–5 | §5.3 原估 |
| 数据迁移 P0（横条成员/网格页/外观/图标键映射） | 4–6 | 见 C7 |
| **合计（人日，不是墙钟）** | **16–25 人日** | |

**⚠ 一处必须更正的算术（顺带批评 F 与本文 §7 的一个共同幻觉）**

F 说阶段 0.5「两条线**可并行**（前者只动 QA，后者只动 IP，代码不重叠），所以墙钟 10–15 人日」。这话在**两个人**手里成立，在**一个人**手里不成立——而本文 §3.8 自己写的判断是"只有作者自己懂两边"（"**同一个人，两条产品线，一天几十次提交**"）。

- **两个人并行**：`max(7–11, 3–5 + 4–6) + 2–3 = 9–14` → 与 F 的 10–15 量级一致。
- **一个人做（现实）**：`2–3 + 7–11 + 3–5 + 4–6 = **16–25**`。

**所以目标 A 的口径是：1 个人依次做 = 16–25 人日；2 个人并行 = 墙钟 9–14 人日。** 这是一个 1.7 倍的差距，比大多数"优化"的收益都大——**它说明"谁来做"比"怎么做"更影响工期**。下文凡出现区间数字，一律按**人日**读（单人直读），不再拿并行当默认。

**F 比 A-min 多花的 29–43 人日买到了什么**

| 买到的东西 | 值不值 |
|---|---|
| 每版税 0.8–3.3 人日 → 0.05 人日 | **只在"你真的会去同步"时才值**。而实测证据是"你不去同步"——所以今天这笔税的真实缴纳方式是"功能不落地"，而不是"花掉工时"。换个说法：**F 是给一个当前没有在付的账单买保险。** |
| 12 项 ❌ 获得归属 | ⚠ **F 并没有做到这件事**（见 §14.2 R11 与那张"9 项无主"表）。这是 F 最需要补的地方，而且它与"是否拆 crate"无关 —— 用 headless 一样能补。 |
| 单一实现 | 值，但**它是目标 B**，需要用户明确签字确认要 B。 |

**F′ 的处理**：把 A-min 定为主线（= F′ 阶段 0 + 0.5），把 F 的 1/2/3 变成**带触发条件**的期权。触发条件只有两条，写进 `DECISIONS.md`：① Q3 的答案是"要继续发版/要单一实现"（用户签字）；② 阶段 0.5 跑满一个月后，实测"每版税"仍 > 0.5 人日/版。**两条都不满足就停在 0.5。**（见 §14.8）

---

#### C2｜决策顺序反了 —— **接受（并且比刺指出的更严重）**

刺的判断是对的：Q3 是**最影响架构**的决策，却排在最后。

**为什么它最影响架构（补足论证）**

| Q3 的答案 | 阶段 0.5（E-headless + 管道） | 阶段 1（qa-core + C ABI） | 终局 |
|---|---|---|---|
| **QA 停版** | ❌ **整段不需要**（省 7–11 人日，直接进阶段 1） | 只需供**一个**壳：不必导 `rlib`、不必为"跨进程/跨仓库"设计 `Ctx` 传递、不必担心两边的 `tao` 版本 | QA 归档 |
| **QA 继续发版** | ✅ **必须做**，否则功能缺口一直催 | 必须同时供 `cdylib`（IP）和 `rlib`（QA），`t.rs` 的壳侧化要在**两种宿主**下都成立 | 金丝雀 |

**所以 F 的成本结构是"押注 Q3=B（继续发版）"的产物。** 如果用户其实选 A（停版），F 里大约 **10–15 人日的 0.5 段 + 阶段 1 里"双壳兼容"那部分**是白设计的。这不是浪费得起的误差。

**反过来还有一个 F 完全没写的副作用**：若 Q3=A（停版），**方案本身会变简单一档**——
- 不需要命名管道 + headless（省 7–11）
- 不需要"C ABI 同时服务两种宿主"，`t.rs` 的壳侧化只需面对 WPF 一种 Dispatcher 语义（少一类并发 bug）
- 不需要"金丝雀验证实验"
- 但**代价**是：功能齐的时间点从第 **19–29 人日**推到第 **35–51 人日**（因为要先拆 crate），而且**迁移期没有可对照的实现**——一旦 `qa-core` 里某个命令行为变了，你没有旧版可以 diff。

**F′ 的处理**：**阶段 0 第一件事就是问 Q3**，并把答案写进 `DECISIONS.md`；两条路的分叉点就在阶段 0 出口。这是本节对原文档最大的一处结构改动。

> 附一条反直觉的观察，供用户拍板时参考：**"停版"不等于"停用"**。QA v3.0.8 的二进制可以永久留着当对照实现（离线、不发版、不更新），用来在迁移期做逐命令行为 diff。所以"停版"的真实代价只有"失去金丝雀自动验证"，不是"失去对照物"。

---

#### C3｜`qa-core` 拆 crate 的可行性被严重低估 —— **部分接受：接受风险，反驳证据链与算术**

这是十条里唯一我**不完全接受**的，因为它对代码结构的模型是错的。但它指向的**风险**是真的，而且它没点中真正的那个。

**（1）先说结论：刺对代码结构的模型是错的，但它要求的"上调工期"我接受——因为真正的风险在语义，不在数量。**（数量那一版论据已在 §14.10 撤回。）

**（2）签名层面的实测**（这一层刺说对了方向，但把占比估高了）：

| 测点 | 实测值 | 命令 |
|---|---|---|
| 签名里带 `AppHandle` 的命令 | **18 条** | 扫全部 `#[crate::t::command]` 的 `fn` 签名 |
| 签名里带 `Ctx` 的命令 | **1 条**（`get_config`） | 同上（`Ctx` 是 v3.0.5 才加的，只有脱敏那一处用） |
| 签名全是普通 serde 参数的命令 | **216 条** | 同上 |
| **有显式句柄参数的占比** | **19 / 235 = 8.1%** | |

那 18 条也集中在**文件对话框与模型下载**（`pick_icon`/`pick_backup_dir`/`pick_app_file`/`ai_cutout_pick`/`ai_model_dir_pick`/`trans_list_models`…）——它们要 `AppHandle` 只是为了给对话框一个父窗口，是最容易适配的一类。

**（3）真正的耦合面是一个垫层模块 `t.rs`，以及它对外暴露的 12 类窗口 API：**

| 耦合面 | 实测 | 证据 |
|---|---|---|
| **`t.rs` = 一整套 Tauri 兼容垫层** | **2,879 行**；其中 `impl WebviewWindow` 325 行、`WebviewWindowBuilder` impl ≈401 行、`drive()` 事件泵 + 主循环 ≈236 行（合计 ≈962 行窗口/循环代码） | `src/t.rs:551,1100,2265` |
| 进程级全局句柄 | `static APP: OnceLock<AppHandle>`，`APP.get()` **52 处** | `src/t.rs:1415`、`src/main.rs:322` |
| `t.rs` 之外，12 类窗口 API 共 **≈286 个**调用点 | `get_webview_window(` 62、`.emit_to(` 63、`run_on_main_thread` 52、`.set_focus()` 27、`.show()` 23、`.is_visible()` 13、`.emit(` 13、**`.hwnd()` 11**、`.hide()` 5、`.set_position(` 2、`.eval(` 2、**`WebviewWindowBuilder::new` 13（实调用点）** | `grep -rn` 全仓，排除 `t.rs`；hwnd 的 11 行逐行清单见 §14.10 |
| 其中**真正建窗** | **13 个调用点** = `main.rs` 8（bar / region / trans / ocr / qr / qrgen / lock / probe）+ `icon_cmds`(iconedit) / `img_tools`(picker) / `settings_misc`(settings) / `toast` / `update_cmds` 各 1 | `grep -rn "WebviewWindowBuilder::new"`；项目自己的扫描自检断言 `sites.len() >= 8`（`main.rs:19471`） |

> ⚠ 上表两处已按复核修正：`.hwnd()` 是 **11**、`WebviewWindowBuilder::new` 是 **13 个实调用点**（另有 2 处出现在自检 `window_building_must_be_off_command_stack` 的**源码扫描字符串**里，不算调用点；含进就是 15）。此前初版写的"44 条命令会建窗"是用调用图推的**传递闭包**，属于软件估算、且把"名字撞车"也算了进去——**撤回，不作论据**。项目自己的自检把建窗点数在 8 这一量级（`main.rs:19471`），这是最客观的旁证。

**（4）数量不是成本，语义才是。真正的问题是 `build()` 的返回契约。**

`WebviewWindowBuilder::build()`（`t.rs:1202`）与上面那些方法**不是一类东西**：

```
pub fn build(self) -> Result<WebviewWindow>   // 同步返回一个"可用的"窗口
  ├─ 带 BUILDING.swap(true) 重入闸（拒绝嵌套建窗）
  ├─ 直接 tao::WindowBuilder::build(target) 建真 HWND
  ├─ 里面 wry 建 WebView2 时会泵消息（注释自述 wait_with_pump）
  └─ 失败模式：RPC_E_DISCONNECTED，把外层内层一起弄死（t.rs:1203-1216 的血泪注释）
```

壳侧化之后 `build()` **无法同步返回真 HWND**：

- 方案 ①「同步阻塞等 WPF Dispatcher 建完」→ 就是本文 §6.3/§12 自己列的头号翻车点（主线程被占 → 死锁）；
- 方案 ②「投递 + 立刻返回占位」→ 返回的 `WebviewWindow.hwnd()` 会读到 `WinState.hwnd == 0`，报"窗口还没有句柄"（`t.rs:598-600`）。

**这条风险只由"调用点的用法"决定，与调用点有多少个无关。** 而用法上有一处是硬的：

- `main.rs:14693` `if let Some(w) = app.get_webview_window("bar")` 拿到横条窗后，**`main.rs:14726` 立刻 `if let Ok(h) = w.hwnd()`**，把 hwnd 存进 `BAR_HWND`（`:14728`）并 `win::make_overlay(hwnd)`（`:14731`）。
  ⚠ 这里我初版写成「`build_bar_window` 里、`main.rs:14732-14746`」——**两处都错了**：正确的归属是 **`.setup()` 闭包**（`build_bar_window` 在 `main.rs:13540`，它自己建窗后并不读 hwnd），正确的行号是 **`main.rs:14726-14737`**。详见 §14.10 勘误。
- 这条链是"建窗 → 立刻要句柄 → 立刻装磨砂"，中间没有可插入等待的位置。方案 ② 会在这里直接断。

**（5）所以阶段 1 的修正依据只有一条**

不是"234 条命令""44 个建窗"这类数量，而是：**壳侧化后必须新增一套"建窗意图 + 完成回执"的 ABI 语义**（因为 `build()` 的同步契约在壳侧不成立），并让 11 处 `.hwnd()` 读取容忍"还没建好"或等回执，其中横条那条是硬顺序依赖。

拆开估：
- 回执机制设计 + ABI 加一类事件：**1–2 人日**
- 13 个建窗点改走"投递 + 回执"：**1–2 人日**
- 11 处 `.hwnd()` 的语义改造（含横条磨砂那条硬链）：**2–3 人日**
- E4 实验（验证"能不能同步"到底成不成立）：**3 人日**（可复用，不算额外）

**F′ 的修正：阶段 1 由 20–30 → 23–35 人日**（+3~5，全部来自上面这条语义账，不含任何数量论据）。E4 放阶段 1 的**第一天**。
**最坏情形要一起报**：若 E4 证明 `build()` 必须彻底异步、13 个建窗点的调用风格都得改，则 **35–48 人日**（见 §14.5 Q-C）。

---

#### C4｜"单一来源 ≠ 一律选 QA 那一份" —— **接受（并给出比刺更狠的数字）**

**刺的判断是对的，而且证据比它给的更强。** 我按能力重新判了一遍，实测对照：

| 能力 | QA 侧 | IP 侧 | 谁更强（实测口径） | 改判 |
|---|---|---|---|---|
| **WebDAV 同步** | `webdav.rs` **1,103 行** + `backupdiff.rs` 70 行 = **1,173 行**；**无自检** | `Core/Sync` **7 文件 3,334 行**（`WebDavClient.cs` 560、`SyncService.cs`、`BackupMerge.cs`、`ExportImport.cs`、**`WebDavSelfTest.cs` 125 行自带自检**），恢复有 `Overwrite`/`Merge` 双模式 | **IP** | **判回 IP** |
| **备份 / 恢复 / 轮转** | `crypto.rs` 信封 + `<数据目录>\back\` 保留 10 份 | `SyncService` 本地备份 + `CryptoBox` + 三处"配置坏了怎么办"的历史修复（`SettingsStore.cs:193,559,1807`） | **IP**（但需读 QA 旧格式） | **判回 IP** |
| **导出 / 导入（按分组勾选）** | `export.rs` 1,034 + `export_cmds.rs` | `ExportImport.cs`（`ExportGroup{Id,Name,Keys,Private,DefaultChecked}`） | 各有长短，**IP 有 UI 挂载点** | **判回 IP**，不迁 |
| **自动更新** | `update.rs` 2,177（MoveFileEx 三段舞） | `UpdateService`（SHA256 + `ApplyAndRestart`） | **IP**（已上线、有产物链） | **判回 IP** |
| **开机自启 / 提权** | 注册表 + **计划任务 `ONLOGON`+`HIGHEST`**（`autostart.rs:23,63`） | `StartupManager` 注册表+计划任务 + 读回校验 + 自修复 | IP，且**QA 的"登录即管理员"是安全姿态，不该被继承**（§8.6 已说） | **判回 IP** |
| **路径 / 便携模式** | `PORTABLE_FLAG = portable.flag` | `portable.txt` | 语义相同，IP 实现更完整 | **判回 IP**（但需双认文件名，1 行） |
| **加解密** | `crypto.rs` **560 行 Argon2id + AES-256-GCM**（两代信封 `qsEnc:1/2`） | `CryptoBox.cs` **PBKDF2-HMAC-SHA256** + AES-GCM（1 代信封） | **代码层：QA 与 `ipqa/src/crypto.rs` 逐字节一致（diff = 0）** → 代码归属无争议，**已共享** | 见下 |
| **OCR / 翻译 / 识图 / 抠图 / 二维码 / 引擎表 / 自定义引擎** | 各家踩坑记录（`wechat_ocr.rs` 2,622、`ocr_engines.rs` 2,045…） | `ipqa` 里是**选择性 fork**（8 个重叠文件已分叉 310 行） | **QA** | **判给 qa-core** ✅（F 原判正确） |

**加密这条要单独说一下，因为 F 和刺都在"强弱"上跑偏了。**

- 刺说"IP 侧用 PBKDF2，较弱"。**严格说这个表述不成立**：`CryptoBox.cs:18-20` 自己的注释写明了取舍——".NET 没内置 Argon2，引第三方包会带来供应链风险和额外体积；PBKDF2 是 FIPS 认可的标准算法，配合足够大的迭代次数同样安全"（`:32` 注释引用 OWASP 推荐量级）。对**本地密码保护备份信封**这个场景，Argon2id 相对 PBKDF2 的优势主要在**抗 GPU/ASIC 离线爆破**，不是"能不能被打开"。
- **真正的问题不是强弱，是两种信封互不开**（`qsEnc:1`/`qsEnc:2` vs `CLP2:`），而且这个项目已经因此**真的丢过数据**（`docs/DATA-LOSS-POSTMORTEM-2026-11-17.md`，81 字节空壳那次）。
- 所以归属判据不该是"哪个更强"，而是"**哪个是前进格式 + 谁写转换器**"。

**F′ 的裁决**：
1. **前进格式 = IP 的 `CLP2:` 信封**（因为宿主是 IP，用户群在 IP，`CryptoBox` 已被 `SettingsStore`/备份/导入三条链复用）。
2. **QA 的两个信封按"只读导入"处理**：`qsEnc:1`（口令）与 `qsEnc:2`（DPAPI）各写一条一次性读取路径，走已有的 `ipqa_qa_import`（`ipqa/src/lib.rs:404-418` 已经能派生出源目录口令）。工作量 **2–3 人日**，进阶段 0.5 的数据迁移批。
3. **把"KDF 降级"记成显式接受的技术债**，并给一条后路：信封版本号留 `CLP2:` → 将来若要上 Argon2id，加 `CLP3:` 版本号即可，不必现在动。

**F′ 的"权威源归属表"（替换 §5.2 最后那一行笼统的"→ qa-core"）**

| # | 能力 | 权威源 | 理由（一句话） | 迁移动作 |
|---|---|---|---|---|
| 1 | OCR（本地/在线/微信） | **qa-core** | 踩坑记录只此一份，IP 那份已分叉 151 行 | 反哺 IP 的加固（UA 改名 + `net::redact` 打码）回 qa-core |
| 2 | 翻译（含流式） | **qa-core** | `trans.rs:284 translate_stream` IP 侧 ABI 没暴露（D5） | 新增 `qa_events` 的 delta 事件 |
| 3 | 识图（10 家厂商适配） | **qa-core** | 厂商适配是纯知识 | — |
| 4 | 抠图（闭式 + AI/ONNX） | **qa-core** | IP 只有闭式，AI 整层缺失 | 模型下载链 + SHA256 校验 |
| 5 | 二维码 | **qa-core** | 纯算法，两边一致 | — |
| 6 | 引擎表 / 图标资产 | **qa-core 构建期生成** | 单一数据源 + 溯源戳 | 已有 `build.rs::build_engines_gz` |
| 7 | 自定义引擎**定义** | **qa-core（数据）+ IP（视图）** | 见 R11：IP 横条读的是内嵌只读资源，必须补 IP 侧可写模型 | **新增 IP 侧工作**，F 完全没算 |
| 8 | 加解密**算法** | **qa-core**（已与 ipqa 一致） | 代码已共享 | — |
| 9 | 加密**信封格式** | **IP（`CLP2:`）** | 宿主是 IP、用户群在 IP | QA 两种信封写只读导入（2–3 人日） |
| 10 | WebDAV 同步 | **IP** | 3,334 行 vs 1,173 行，且 IP 自带自检 | 不迁 |
| 11 | 备份 / 恢复 / 轮转 | **IP** | 同上 | 不迁 |
| 12 | 导出 / 导入 | **IP** | 有 UI 挂载点与分组模型 | 不迁 |
| 13 | 自动更新 | **IP** | 已上线、有产物链与回滚 | 不迁 |
| 14 | 开机自启 / 提权 | **IP** | QA 的 `HIGHEST` 计划任务是安全姿态，不该继承 | 不迁 |
| 15 | 路径 / 便携模式 | **IP** | 实现更完整 | 双认 `portable.flag`（1 行） |
| 16 | 文本处理 12 对 / 本地答案 5 类 | **qa-core** | 纯函数，`text_ops.rs` 1,301 行、`localanswer.rs` 775 行，IP 的等价物只覆盖一小半 | 进 ABI 即可（F14/F15） |
| 17 | 收藏夹（两级/图片/富文本/拖排） | **未定 → 缺口 G** | 两边模型不同（`QEntry` vs `fav_items`），且 QA 侧收藏内容可达数 MB 塞不进 IP 的 `settings.json` | **见 R11：F 未分配归属** |
| 18 | 智能直达 `Shortcut[]` | **未定 → 缺口 G** | IP 的等价物落点不同（Qbar 固定项，不是横条条目） | 同上 |

**这张表的意义**：F 原来那句"OCR/翻译/识图/抠图/引擎表/编码/加解密/WebDAV → qa-core（纯计算）"把 6 项该留 IP 的东西（含一个 3,334 行的子系统）判出去，又把 3 项该有归属的（自定义引擎视图、收藏夹、直达）漏成空白。**"单一来源"的正确读法是"每项能力只有一个权威源"，不是"全部下沉 qa-core"。**

---

#### C5｜缺逐窗口 ROI 排序 —— **接受，砍 2 个表面**

**实测改动频率（这是判 ROI 的唯一硬输入）**

近 60 天（2026-10-12 起，共 502 次提交）：

| 前端文件 | 提交次数 | 增/删行 | 最后一次改动 | 解读 |
|---|---|---|---|---|
| `ui/bar.js` | **71** | **+21,070 / −13,910** | 2026-12-08 | 横条在**高强度迭代**，F"横条永久 WPF"的代价是真实的 |
| `ui/settings.js` | 98 | — | 2026-12-04 | 设置页同步高频（但 IP 只取 `engines`/`extras` 两屏，成本被摊薄） |
| `ui/ocr.html` | **17** | **+4,520 / −2,078** | 2026-12-04 | 内容页里改动最多 |
| `ui/iconedit.html` | 4 | +1,245 / −34 | **2026-11-03（冻 5 周）** | 改动集中在 AI 抠图那一批，之后不动 |
| `ui/trans.html` | 7 | +927 / −39 | 2026-12-04 | 中 |
| `ui/gridpreview.html` | 6 | +874 / −416 | 2026-11-03 | 中（但网格页已是 IP 原生） |
| `ui/qr.html` | **4** | +483 / −5 | **2026-11-03（冻 5 周）** | 低 |
| `ui/qrgen.html` | 3 | +368 / −8 | **2026-11-03（冻 5 周）** | 低 |

另外从 tag 维度看：**最近 21 个发布版本里只有 5 个动过 `ui/`**，合计 **421 行**（`git diff --numstat` 逐 tag）→ **实测 `L_ui` ≈ 20 行/版，不是 F 用的 40**。§3.8 的毎版税公式里 `L_ui` 应减半（这不改结论，因为成本的主项是 `L_rust`）。

**逐窗口 ROI（ROI = QA 改动频率 × IP 现有缺口 ÷ 迁移风险）**

| 表面 | QA 改动频率 | IP 现有实现 | 迁移收益 | 风险 | **判决** |
|---|---|---|---|---|---|
| **OCR 结果** | **高**（17 次 / +4,520） | `OcrResultWindow` 357 行；有 `SelfTest.Qa.cs`（Ocr 命中 51） | ① 消掉一份重复 ② 拿到 D5 流式 ③ 与 QA 引擎状态条一致 | 中（invoke 密集） | ✅ **迁（第 1 优先）** |
| **图标编辑** | 低（4 次，已冻 5 周） | `IconEditorWindow` 449 行；**E3/E4/E5 三项全缺** | **不是"跟漂移"，是"拿能力"**：AI 抠图 / 涂抹 / 导出 | 中（ONNX + 画布） | ✅ **迁，但理由改成"拿 E3/E4/E5"** |
| **翻译** | 中（7 次 / +927） | `TranslateWindow` 471 行；D5 流式缺 | 主要是 D5 | 低 | ✅ **迁**（与 OCR 同批，共享流式通道） |
| **二维码**（`qr.html`+`qrgen.html`） | **极低**（4+3 次，**冻 5 周**） | `QrWindow` 141 行 + **有 `SelfTest.Qr.cs`（Qr 命中 35）** | ≈ 0（QA 不动它，IP 也能用） | 低但**纯回归风险** | ❌ **砍，保留 WPF** |
| **剪贴板历史** | **N/A —— QA 根本没有独立页面** | `ClipboardHistoryWindow` 104 行 | **0**（QA 侧是 `ui/settings-cliphist.js`，一个设置分节，不是窗口） | 中 | ❌ **砍，保留 WPF** |

**纠正刺里的一处事实**：刺说"`QrWindow`、`ClipboardHistoryWindow`、`TranslateWindow` 已经能用且**有自检覆盖**"。实测：
- `QrWindow` → 有（`SelfTest.Qr.cs`，35 处命中）✅
- `TranslateWindow` → 有部分（Tran 命中 84，含 `TranslateSegments`）✅
- **`ClipboardHistoryWindow` → 全仓 `SelfTest*.cs` 里 `ClipHist` 命中 0** ❌。所以剪贴板历史是**既无自检、又要迁**的最差组合 —— 更该砍。而"迁过去反而能获得 jsdom 覆盖"这个论点不足以支撑迁移，因为它换不来任何漂移收益。

**F′ 的修正：阶段 2 由 12–18 → 9–14 人日**（砍掉 qr/qrgen + 剪贴板历史两个表面；OCR 与翻译合批共享流式通道反而省一点）。

---

#### C6｜没算内存账 —— **接受。F 这条整段是错的，而且两个方向都错**

**F 原文（§8.9）**：「常驻内存 **不变**（当前 233–386 MB，见 `iphook/src/lib.rs:8-12`）；WebView 只在页面开着时存在，关闭须确认 renderer 真的退出」。

**两处错：**

1. **233–386 MB 不是稳态，是事故现场。** `iphook/src/lib.rs:8-12` 的原文是"**2026-12-02 现场：文件索引重建时主进程 170%~320% CPU、68 线程、工作集在 233MB 和 386MB 之间抖**"。把一次索引重建的抖动当成常驻基线，**高估了 4–6 倍**。
2. **真正的基线在 README 里**：`README.md:1277` 「托盘常驻内存 **私有约 60 MB**」。所以 F 一边说"内存不变"，一边写了一个比真实值高 4 倍的数——**两个数都不可用，红线也就无从谈起**。

**F′ 补的账（口径 + 红线 + 实验）**

| 项 | 数值 | 状态 |
|---|---|---|
| IP 稳态私有内存（无 Web 表面） | **~60 MB** | [已核实] `README.md:1277` |
| 内存姿态约束 | `System.GC.ConserveMemory = 5` | [已核实] `csproj:241` —— **与"注入 100+ MB 的 Chromium"在姿态上直接矛盾，必须显式接受** |
| WebView2 单进程实测参考 | **~74 MB / 进程**（本机 33 个 `msedgewebview2`，私有合计 **2.45 GB**） | [已核实] `Get-Process msedgewebview2` |
| 单页 WebView2 的进程组 | 典型 3–5 个进程（browser + GPU + network utility + ≥1 renderer）→ **+120–180 MB** | [推断，需实验 E3] |
| 关屏后残留（环境没释放） | **+40–70 MB**（browser/GPU 进程常驻） | [推断，需实验 E3] |
| **QA 的 perf 基线不能当反证** | `tools/perf-baseline.json` 写"私有 12.3 MB"——**它只统计主 exe，不含 `msedgewebview2` 进程**，所以这个数完全不能用来证明"WebView2 很省" | [已核实] `tools/perf-baseline.json` |

**红线（进 CI/上线检查，与体积红线并列）**

1. 无 Web 表面打开时：**私有 ≤ 110 MB**（60 基线 + 50 常驻 browser/GPU）。
2. 开一屏内容页时：**私有 ≤ 250 MB**（60 + 180 上限）。
3. **关闭表面后 5 s 内，`msedgewebview2` 进程数必须回到"无表面"时的基线**；不回去 = 泄漏，判红。
4. 常驻路径上**不许创建任何 WebView**（这条 F 已有，保留）。

**并且必须加一条设计约束**：内容表面**用完即毁**（`CoreWebView2Environment` 保留、`WebView2` 控件销毁），不允许"预创建隐藏 WebView 加速下次打开"——后者是常见的性能优化，在这里是内存红线杀手。

---

#### C7｜数据迁移被一句话带过 —— **接受。这是 F 最大的一处"一句话带过"，而且这个项目有前科**

**先坐实缺口**：`Core/Qa/QaImport.cs` **433 行**，全文件对 `bar_list` / `grid_pages` / `fav_items` / `custom_engines` / `Shortcut` 的 grep **全部零命中**。产品矩阵 §5.2 的结论我复核通过：目前只迁"凭据 + 图标 + 微信 OCR"三类（约 5 类），而"迁了要重新建模"的六类一律没碰。

**为什么这条不能轻描淡写**：`docs/DATA-LOSS-POSTMORTEM-2026-11-17.md`（125 行）记录的是"**每次发版都丢用户数据**"——44 个 `settings.json.broken-*` 全是 81 字节空壳，根因是 `--selftest` 在真实数据目录里跑破坏性用例 + 原子替换失败 + 恢复没写回。更关键的是它的**共同特征：全程静默**（"一个字都不报"是这个仓库的惯犯症状，见 §3.2 的图标徽标退化）。

**而用户本人就是 QA 用户。** 他升级到 IP 的第一天，横条成员、网格页、收藏夹、直达条目、自定义引擎、外观全会消失——**且不会报错**。这比"某个功能还没做"严重一个量级。

**完整迁移的独立工期**

| 批 | 迁什么 | 目标落地 | 人日 | 依据 |
|---|---|---|---|---|
| **P0** | 横条成员与顺序（`bar_list`，含 `\|` 分隔线与 `@go:`/`@app:` 哨兵） | `BarSettings.Items`（`List<string>`） | 1–2 | 映射为主；哨兵要降级成"该引擎当前不存在 → 记入丢弃报告" |
| **P0** | 网格页（`grid_pages` / 页名 / 默认页 / 按应用绑定） | `BarSettings.GridPages` + `GridPerApp` | 1–1.5 | `GridPage.cs` 已有 `Name`+`Items` |
| **P0** | 外观（横条底色/不透明度/圆角/尺寸等 9 项） | `BarSettings` 9 个字段 | 0.5–1 | 字段几乎一一对应 |
| **P0** | 图标覆盖的**键映射**（`@app:<id>`/`@go:<id>` ↔ IP 的引擎显示名） | `BarSettings.IconOverrides` | 1–1.5 | 必须经 `engines.json` + `custom_engines` 反查；**对不上的要报告，不许静默丢** |
| **P0 小计** | | | **4–6** | → 进阶段 0.5 |
| **P1** | 收藏夹（`fav_items`：两级 `children`、图片 dataURL、富文本 html） | **需要先扩 IP 数据模型**（`QEntry` 只有 Key/Value/Comment/IconPath/EngineIcon） | 3–5 | 且 QA 侧收藏内容可达数 MB，`settings.json` 塞不进 → 要独立存储 |
| **P1** | 智能直达（`Shortcut{kind,target,name,note,icon}` + `@go:<id>`） | **IP 没有对应条目类型**（`FavoriteCapture` 落在 Qbar，不在横条） | 2–4 | |
| **P1** | 自定义引擎（`custom_engines` / `ExternalApp[]`） | **见 R11：横条读内嵌只读资源，必须先补可写模型** | 2–4 | |
| **P1 小计** | | | **7–13** | → 落后于数据模型工作，可与阶段 1/2 并行 |
| **合计** | | | **11–19** | |

**验收铁律（对齐那份复盘的教训，写进 `DECISIONS.md`）**

1. **幂等**：同一份 QA 配置迁移两次，结果必须逐字节一致。
2. **预览先行**：复用已有的 `QaImportWindow` 预览态，**绝不"直接应用"**。
3. **不破坏源**：只读 QA 数据目录（`ipqa_qa_import` 已经是只读），迁移失败不得留下半成品。
4. **丢弃必须出声**：输出机器可读的 `migration-report.json`（`{item, reason, suggestion}`），并在 UI 里给一屏"有 N 项没能迁过来，点这里看"。
5. **自检必须覆盖**：每类数据一条 `Check(`，且用**临时目录**（复盘根因就是"在真实数据目录跑测试"）。

**F′ 的修正**：数据迁移从"工作量几乎为零"变成**独立成轨 11–19 人日，P0（4–6）进阶段 0.5**。这也直接改变了 F′ 阶段 0.5 的定义：它交付的不再是"功能齐"，而是"**功能齐 + 我的东西还在**"——后者才是用户真正会验收的。

---

#### C8｜测试体系双份的成本没量化 —— **接受（并纠正 F 的一个硬错）**

**先量化**

| | IP | QA |
|---|---|---|
| 原生/后端 | `--selftest`，**66 文件 / 4,349 条 `Check(`** | `cargo test` |
| 前端 | **无**（WebView 画不出来，离屏渲染 `UI/RenderTools.cs` 只覆盖 WPF） | `tools/test-ui.js` **5,565 行** + `test-shared.js` 159 + `test-pages.js` 521 = **6,245 行**；**170 个 `test(`** 用例、**886 条断言**（`ok(` 722 + `eq(` 164） |

**工作量**

| 项 | 人日 | 归属 |
|---|---|---|
| 从 6,245 行里切出"IP 会承载的页面"那部分（`engines`/`extras`/`ocr`/`trans`/`iconedit`），丢掉不迁的（`index.html` 横条、`gridpreview`、`lock`、`update`） | 1–2 | **阶段 2** |
| 把 `window.__TAURI__.invoke` 桩换成 IP 的 `chrome.webview` shim，让同一批用例在 IP 宿主语义下跑 | 1–2 | **阶段 2** |
| 接进 IP CI（node + jsdom 就位、失败归因、跟 `--selftest` 并行） | 1 | **阶段 2** |
| **一次性合计** | **3–5** | |
| **每版税** | **0.3–0.5 人日/版** | 持续 |

**归属阶段**：**阶段 2**，不是 F 写的阶段 3-1 那句附注。理由：阶段 2 一迁完表面，旧断言当场失效；等到阶段 3 才补，中间那段时间是"没有任何断言"的盲区——而这个项目的历史事故（`ipqa` 缺失 → `EnsureInit` 走 SKIP → 全量自检一片绿）说明**"绿但没测"比"红"更危险**。

**同时纠正 F 的一个硬错**：F §11.3-7 写「双门禁：`--selftest`（原生）+ `tools/test-ui.js`（web），两条都在 CI，**任一红即拦合并**」。

实测：`.github/workflows/build.yml` 里的 `selftest` job 是 **`continue-on-error`**，文件自己的注释写着「它是**提醒性检查，不拦合并**」（`build.yml:37`；job 定义在 `:133`，`:139` 又重复了一遍）。**所以今天这个门禁是假的。** 把它变真本身要 **1–2 人日**（含把 selftest 从真实数据目录隔离出来——那正是复盘记录的事故），必须单独列任务，不能假设"已经在 CI 里了"。

---

#### C9｜防线靠"规矩"而不是"门禁" —— **接受。这是 F 最弱的一环**

F 的反漂移手段只有两条：`DECISIONS.md` 里的规矩 + 「资产重生成 diff 必须为空」。前者是**靠自觉**，后者只防**数据**漂移、不防**代码**漂移。而且 F 自己列的头号风险（§12-2「命令默认异步 + 禁止同步等待 Dispatcher」）也只写了"建议写成 CI 可检的门禁"——**没有落到任务表里**。

**F′ 的 4 道机械闸（全部进阶段 0，共 2–3 人日）**

> **重要发现（写完本节复核时撞上的，直接降低了 C9 的成本）**：这个项目**已经有了一道源码扫描闸的雏形**——`main.rs:19434` 的 `#[test] fn window_building_must_be_off_command_stack()`，它 `include_str!("main.rs")` 拿自己的源码，扫出所有 `WebviewWindowBuilder::new`，`assert!(sites.len() >= 8)`，维护一份 `EXEMPT` 白名单（`build_bar_window` / `main`），并逐点断言"这个建窗点必须在 spawn 出来的线程里"。代码注释自己写着「这条坑**极易复发**……所以这里用源码扫描把它**钉死**」（`main.rs:19426-19432`）。
> **所以 G1/G4 不需要从零设计，只要把这类自检从"测试里的一条断言"升级成"CI 阻断项"**——而它今天恰好卡在 `continue-on-error` 上（§14.1-C8）。这一条把 C9 的成本从"设计 4 道闸"降成"**扩 1 道 + 把已有的挂到红线**"。

| # | 闸 | 机械判据 | 拦住什么 |
|---|---|---|---|
| **G1 窗口清单闸** | `docs/design/WINDOW-INVENTORY.txt` 逐行 `<相对路径>\|<kind>\|<理由>`；CI 断言：① 每个 `UI/Windows/*.xaml`、`UI/Views/*.xaml` 都有行（当前 **42 + 17 = 59 个**）；② `kind=native` 的**行数不得增加**（除非同一 PR 里有等量 `kind=web` 转正）；③ `kind=web` 的行必须在 `qa-ui.zip` 里有对应条目。**骨架直接照抄 `main.rs:19434` 那个自检的写法**（扫源码 + 白名单 + 逐条断言） | "新功能顺手又写了一个 XAML 窗口" |
| **G2 命令覆盖闸** | `tools/qa-coverage.ps1` 把 QA 的命令逐条标 `shared`/`web`/`native-only`/`missing`；CI 断言 `missing == 0`，且每个 `native-only` 必须带 ≥20 字的理由串（数量见 §14.10，**这条闸的价值不依赖那个数字**） | "QA 加了新命令，IP 假装没看见"（今天正是这个状态：15 项 ❌） |
| **G3 LOC 棘轮** | 提交 `Core/Bar` + `Core/Qbar` 的 `LOC-BASELINE.json`；CI 断言两者行数**不得上升**（当前 `Core/Bar` 5,599 / `Core/Qbar` 15,985） | "规矩第一批被破"——因为**任何新增都得先删掉等量旧代码**，这是唯一不靠自觉的防漂移手段 |
| **G4 死锁闸** | 把 `main.rs:19434` 那套"源码扫描 + 断言"的写法复用：扫新增/修改的 `.cs`，出现 `Dispatcher.Invoke(`、`.Wait(`、`.Result`、`.GetAwaiter().GetResult()` 则红（白名单文件除外） | F §12-2 自己认定的头号翻车点，今天只写在建议里 |

> G3 是这四条里最反直觉也最有效的：它把"不许再写一份"从**意图**变成**预算**。规矩管不住人，预算管得住。

---

#### C10｜"不合并、只共享内核"被顺手排除 —— **反驳（但接受方法论批评，理由换成更强的）**

刺要求把方案 C 当真正候选重评，并倾向于"如果用户不愿让 QA 停版、且接受两套 UI，C 优于 F"。我重评了，**结论仍不选 C**，但理由不是 F 写的"半个方案"，而是：

> **C 被 E-headless 严格占优。** 同样的"逻辑单一来源"，E-headless 用 **7–11 人日**拿到，C 要 **23–35 人日**（按 C3 修正）——因为 C 要"能被当库用"就必须拆 crate，而 E-headless 只要"跳过初始化"，**零源码改动、可一键回退**。

三方案在三个目标下的支配关系（这才是 F 该给而没给的表）：

| 目标 | E-headless | **C（内核统一 + 双壳）** | F′ |
|---|---|---|---|
| **A 功能齐** | **19–29** ✅ 最便宜 | **42–66** ❌（还差一件事：E3/E4/E5 的**界面**仍要在 WPF 里写，+15–25） | 19–29（= E，同一段） |
| **B 单一实现** | ❌ 两份 UI + QA 壳还在 | ⚠ 逻辑单源，UI 双份 | ✅ **最彻底** |
| 数据不丢 | +4–6（P0） | +4–6 | +4–6 |
| 可回退 | ✅ 一键（关开关） | ⚠ 中（dll 与旧实现并存） | ⚠ 每表面一个开关 |
| 新增风险 | 无（不碰源码） | **C ABI 纪律 + `build()` 时序**（C3） | 同 C |

**C 只在下面这个组合里最优**：用户①接受"两套 UI 各自为政"②拒绝常驻第二个 exe ③**同时**拒绝在 IP 里补 E3/E4/E5 的 WPF 界面。这三个条件凑在一起我没法证明存在——**条件是自相矛盾的**：②要求单进程你就得把 QA 的 UI 也搬进来（那就是 F），③要求不搬 UI 你就得在 WPF 里补（那就没有"只共享内核"这个便宜可占）。

**F′ 的处理**：不推荐 C，但**把 E-headless 的终态显式命名为一个合法的停靠点**——"F′.0：停在阶段 0.5"。这是 C10 真正的价值：它逼出了一个 F 从没写过的选项，即**"走完 A-min 就停，永不追 B"**。这个选项对用户来说是合法且便宜的，F′ 必须把它摆到台面上（代价见 §14.4）。

---

### 14.2 我自补的第 11 条刺：R11 —— F 有一个结构性漏洞：横条读的是编译期内嵌只读资源，自定义引擎/直达条目**进不了横条**

**这条不是交付总监提的，是我在核 C4/C5 时撞上的，而且它会让 F 的核心承诺落空。**

实测：

| 事实 | 证据 |
|---|---|
| 横条的引擎表**只从内嵌资源读** | `BarCatalog.cs:47` `ResourceName = "InputPlus.Assets.bar-engines.json"`，`:824 GetManifestResourceStream`；`InputPlus.csproj:120` `EmbeddedResource` + 写死 `LogicalName` |
| 横条成员的存储**只有名字** | `BarSettings.cs:91` `public List<string> Items { get; set; }`（`List<string>`，不是引擎定义） |
| IP 全库**没有可写的"引擎定义"集合** | 产品矩阵 C6 已核实：`custom_engines` grep 零命中 |

**这导致的后果**：F §5.2 把"自定义引擎"判给 **WebView2（QA 的 `engines` 屏）**。但那一屏写的是 **qa-core 的 `custom_engines` 配置**；而横条渲染走的是 **IP 的 `BarCatalog`（内嵌只读）**。

> **两个数据模型之间没有桥。** 用户在 F 的 `engines` 新屏里新建一个自定义引擎，**它不会出现在横条上**——因为横条根本读不到它。

同理：智能直达（`@go:<id>`，产品矩阵 C7）是"钉进横条的条目类型"，而横条不认这种条目。

**所以 F §0 的承诺"第 13–20 人日就拿到「QA 全功能」"是不成立的**。第 13–20 人日能拿到的是"QA 的**命令**都能被调用"，不是"QA 的**功能**都能在 IP 的 UI 里用"。差的那一段就是 R11 + 收藏夹（C10/C11/C12）+ 横条/网格页的 6 项 ❌（A8/A11/B2/B6/B7/F17）。

**更严重的是：这 9 项 ❌ 在 F 的 §5.2 表面归属表里一个都没有主人。**

| 产品矩阵的 ❌ 项 | F 里有没有归属 |
|---|---|
| A8 拖出横条=移除 | ❌ 无 |
| A11 把引擎行拖进横条 | ❌ 无 |
| B2 网格页行列/尺寸可配 | ❌ 无（网格页判给 WPF，但 QA 的尺寸配置没下落） |
| B6 网格页长按拖拽 | ❌ 无 |
| B7 拖到边缘送相邻页 | ❌ 无 |
| C5 26 条快捷键引擎点了没反应 | ❌ 无（横条是 WPF，谁发按键没人写） |
| C6 自定义引擎 | ⚠ 名义上有（engines 屏），但按 R11 **实际到不了横条** |
| C10/C11/C12 收藏夹两级/图片富文本/拖排 | ❌ 无 |
| F17 全局热键（横条/框选/网格） | ⚠ 只有 0.5-6 的"网格页热键"一项，横条与框选的热键通道（`BarService.cs:244` 空实现）没排 |
| D5 流式 | ✅ 有（web trans + qa_events） |
| E3/E4/E5 AI 抠图/涂抹/导出 | ✅ 有（extras + iconedit） |

**15 项 ❌ 里，9 项在 F 的计划里没有主人。** 这不影响 F 的架构判断（该共享的还得共享），但它彻底改变了 F 的**工期承诺**：功能齐不是"13–20 人日"，而是 **16–25 人日 + 缺口补齐（G，18–30）**。

**F′ 的修正**：新增一个**缺口补齐批 G**，作为独立立项（不塞进 1/2/3），粗估 **18–30 人日**（9 项，其中收藏夹 3 项 8–12、横条/网格 5 项 6–10、热键链 3–5、C5 快捷键引擎 1–2、R11 数据模型打通 1–2）。**在 G 立项之前，任何"QA 全功能"的说法都必须改口径为"QA 的全部命令可用"。**

---

### 14.3 Q-A｜只有 20 人日时，怎么排

**答案：能。20 人日可以做到"QA 功能基本可用 + 数据不丢"，而且这证明 F 的 45–68 对目标 A 是过度设计。**

| 周 | 做什么 | 人日 | 交付 |
|---|---|---|---|
| 1 | 阶段 0 的止血三件（资产脚本去硬编码 + 溯源戳 + diff 漂移门）——**不做 4 道闸**（那条是给目标 B 用的） | 2–3 | 从此"QA 改引擎表"能被 CI 发现 |
| 1–2 | **QA `--headless` + 命名管道**（拆托盘/钩子/自启/更新/单实例建窗）+ IP 侧客户端与生命周期 | 7–11 | IP 能调 QA 的**全部命令**（根数与两种数法的差异见 §14.10） |
| 2–3 | **Web 宿主 + 设置分组导航 + 2 屏新 Web**（`engines` / `extras`） | 3–5 | 777 引擎库、自定义引擎表单、AI 抠图、图片工具、本地答案、自动主题**第一次出现在 IP 里** |
| 3 | **迁移 P0（4–6）**：横条成员/网格页/外观/图标键映射 + 丢弃报告 | 4–6 | 用户升级后"我的横条还是我的横条" |
| 3 | 补网格页独立热键（修 `BarService.cs:244` 空实现） | 0.5–1 | 不划词也能出网格页 |
| **合计** |（上面 5 项相加） | **16–25**（2 人并行墙钟 9–14） | **功能齐 + 数据不丢** |

**这个答案把 F 的优先级问题照出来了**：F 的 45–68 里，**只有 16–25 花在"用户能感知的功能"上**（2 人并行则 9–14 墙钟），其余 29–43 花在"把已有的两份实现合成一份"。而那 29–43 有一个前置条件：**用户先得承认他要的是"一份"，不是"能用"**。而这个承认，F 安排在第 55–83 人日才问。

> **如果客户只有 20 人日**，我会照上表做，然后在第 20 天交一份"现在有两份实现、但用户已经能用到 QA 的全部命令与数据"的版本，并把"是否继续追单一实现"作为一个带价格标签的选择题交给用户：**再投 29–43 人日，换未来每版省 0.8–3.3 人日**。这笔账用户自己会算。

---

### 14.4 Q-B｜没有最好的方案，只有代价不同的方案

**先直接回答提问本身：不存在"最好的方案"。** 存在的是"在某个目标下、某组约束下，代价最小的方案"。本节的 10 条刺之所以能成立，全部是因为 F 没有把"目标"写死就给了答案——一旦目标换成 A，F 立刻变成过度设计；一旦目标是 B，F 大体是对的（但要按 C3/C4/C8 修正）。

**F′ 的三个不可消除的代价（无论怎么优化都要付，用户必须知道自己在买什么）**

| # | 代价 | 量化 | 为什么消除不了 |
|---|---|---|---|
| 1 | **横条永远是第二份实现** | `ui/bar.js` 近 60 天 **71 次提交 / +21,070 −13,910 行**。极端情形（某版大改 20% ≈ 1,400 行）用 WPF 追平 ≈ **28 人日/版**；现实情形是**选择不追**，于是横条的观感会缓慢落后 | 分层窗口（`AllowsTransparency` + `WS_EX_LAYERED`）+ `ipglass` 磨砂 + `NOACTIVATE` 与 WebView2 的 `HwndHost` **在平台上不可组合**（§8.3）。这不是实现选择，是 Win32 合成规则。**只要磨砂还在，横条就进不了 Web。** |
| 2 | **常驻内存姿态的反转** | 私有 **60 MB → 开一屏 +120–180 MB**（关屏后仍残留 +40–70 MB）。而 `csproj:241` 已经把 `ConserveMemory=5` 写进产品姿态 | WebView2 = 一个 Chromium。你可以限制进程数、可以"用完即毁"，但**不可能让一个 Chromium 只占 20 MB**。对一个开机自启的托盘程序，这是一次**定位层面的取舍**：从"极轻常驻工具"变成"带浏览器的桌面应用"。 |
| 3 | **可观测性断层（永久）** | 原生走得靠 `--selftest` 4,349 条 + 离屏渲染像素比对；Web 走得靠 jsdom 886 条断言。**一条 WebView 内部的白屏/绑定错，`--selftest` 永远看不见**，只能靠用户报"设置页空白" | 两个渲染世界、两套断言，没有任何工具能同时看见两边。这个项目已经被同型问题咬过（`ipqa` 缺失 → 自检全绿；见 §3.2 的静默退化）。**双门禁能减轻它，不能消除它。** |

**第四项要给用户的"隐性代价"（不是技术的，是产品的）**：

> **并进 IP 之后，QA 原本"一小时一版"的迭代速度会被 IP 的发布纪律（单文件打包 + 4 个 cdylib 必须先编 + SHA256SUMS + 自动更新回滚）拖慢。** `Cargo.toml` 一次 `cargo build` 全含 vs IP 的 `Ensure*Native` 四条红构建纪律——QA 拖着 IP 走，等于放弃了它的速度优势。这一点 F 完全没写，但它是"两个产品合成一个"最容易被忽略的代价。

---

### 14.5 Q-C｜如果只允许说一个"我可能错了"的地方

**是我的 C3 判断：我说"`t.rs` 之外那 ≈286 个窗口 API 调用点可以原样编译"。**

它依赖一个很强的假设：**垫层 `t.rs` 的签名不变、只换后端**。而 `WebviewWindowBuilder::build()` 恰恰是"签名不变、语义必须变"的那一个：

- 它的契约是**同步**返回一个**立即可用**的 `WebviewWindow`；
- 壳侧做不到同步（阻塞等 WPF Dispatcher = 本方案自己认定的头号翻车点；异步返回占位 = `hwnd()` 报"窗口还没有句柄"）；
- 而横条那条链是硬的：`main.rs:14693` 取窗 → **`main.rs:14726` 立刻读 hwnd** → `:14728` 存进 `BAR_HWND` → `:14731` `win::make_overlay(hwnd)`，中间没有可插入等待的位置（在 `.setup()` 闭包里，**不在** `build_bar_window`；后者在 `main.rs:13540`）。

**如果这条契约必须改，那么 13 个建窗点的调用方式就要动，我的 23–35 会向 35–48 漂**，而且 §4 里"阶段 1 不重写命令体"这句话就变成半真半假（命令体本身不用改，但**建窗那几行的调用风格**要改）。

**所以这是全案最该先花钱验证的一件事**：一个 **3 人日的实验 E4**（用一个只有 `create/move/hide` 三个动作的桩壳，驱动 bar/region/toast 三个真实建窗路径，看时序空洞到底多深），必须在阶段 1 立项前跑完。**在 E4 出结果之前，阶段 1 的 23–35 只能当"下限已知、上限未知"读（上限 35–48）。**

（其余我把握较大：`t.rs` 是唯一耦合面、WebDAV/备份该判回 IP、QR/剪贴板该砍、迁移被漏掉、selftest 不拦合并——这些都是 grep 得出的，不是推断。而"命令有多少条"这条我曾当作论据的，已在 §14.10 撤回。）

---

### 14.6 F′ 的人日总账（与 F 对照）

| 阶段 | F | **F′** | 差异原因 |
|---|---|---|---|
| 阶段 0 · 止血 | 3–5 | **5–7** | +2：4 道机械闸（C9） |
| 阶段 0.5 · 功能齐 + 数据不丢 | 10–15 | **14–22** | +4–6：迁移 P0（C7）；两条线并行是"人日"口径，不是墙钟（见 C1 的算术更正） |
| 阶段 1 · 内核统一 | 20–30 | **23–35**（最坏 35–48） | +3~5：**只来自 `build()` 的同步契约要加回执机制**（语义论据；数量论据已撤回，见 §14.10） |
| 阶段 2 · 剩余内容表面 | 12–18 | **9–14** | −3~−4：砍 qr/qrgen + 剪贴板历史（C5）；+3–5 测试并轨（C8） |
| 阶段 3 · 收敛与退役 | 10–15 | **8–12** | 测试并轨移出到阶段 2；不删 17 个设置 View（F 已如此） |
| 迁移 P1（收藏/直达/自定义引擎数据） | 0 | **7–13** | 新增（C7） |
| **缺口补齐 G（9 项 ❌ 无主）** | **0（未识别）** | **18–30（需独立立项）** | 新增（R11 + §14.2 表） |
| **目标 A 落地（0 + 0.5）** | "13–20"（墙钟，不含迁移） | **19–29 人日**（含数据不丢；2 人并行墙钟约 12–18） | F 的 13–20 **不含迁移 P0**，且**不含 R11 的 9 项缺口** |
| **F 本体（0+1+2+3，不含 0.5）** | 45–68 | **45–68** | **修正互相抵消，落回原值**：阶段 1 +3~5 被阶段 2 −3~−4、阶段 3 −2~−3 吃掉 |
| **全量（含 0.5）** | 55–83 | **59–90** | +4~7 |
| 全量 + 迁移 P1 + 缺口 G | （未计） | **84–133** | 这才是"QA 功能在 IP 里**全部**可用且只有一份"的真实价格 |

> **口径说明（避免这组数字再被打架）**：本表的单位是**人日**，不是墙钟。若两个人并行做阶段 0.5 的两条线，墙钟可压到 `max(7–11, 3–5+4–6)` 量级；若只有作者一个人（本文 §3.8 的既有判断），**人日直读**。

**这张表最该被看见的两行**：目标 A 落地 **19–29 人日**（而 F 承诺的是"13–20 就有全功能"——少算的正是迁移 4–6 与那 9 项缺口）；全量 **59–90**（不含缺口 G）。**F 从来没有把这两件事分开说过，这是它最容易被误读的地方。**

---

### 14.7 F′ 的阶段重排（只列与 F 不同的部分）

```
阶段 0（5–7）· 止血 + 定 Q3 + 4 道闸
  ├─ 0-1/0-2/0-3  与 F 同（脚本去硬编码 / 溯源戳 / diff 漂移门）
  ├─ 0-4          覆盖矩阵脚本（输入改 §2.4 机器可读块，逐条命令；根数见 §14.10）
  ├─ 0-5 ★新增★   **Q3 决策**：QA 是否在 X 日之后停版？答案写进 DECISIONS.md
  │                  A=停版  → 阶段 0.5 取消，直接进阶段 1；功能齐推到 35–51（要先拆 crate）
  │                  B=续版  → 阶段 0.5 为默认路线
  ├─ 0-6 ★新增★   G1 窗口清单闸 / G2 命令覆盖闸 / G3 LOC 棘轮 / G4 死锁闸
  └─ 0-7 ★新增★   规矩文本从"不许"改为"预算"（LOC 棘轮 + 理由串）
  ↓
阶段 0.5（14–22 人日）· 功能齐 + 数据不丢   ← **F′ 的默认交付**
  ├─ 0.5-1..6     与 F 同（headless / 管道 / Web 宿主 / 2 屏 / QaRouter / 网格热键）
  └─ 0.5-7 ★新增★  数据迁移 P0（4–6）+ migration-report.json
  ↓ 【★ 合法的停靠点：F′.0 = 做到这里就停 ★】
  ↓ 【★ 继续往下需要用户签字确认"我要目标 B"★】
阶段 1（23–35，最坏 35–48）· 内核统一
  ├─ 1-0 ★新增★   **E4 时序实验**（3 人日，先跑，专验一件事：`build()` 壳侧化后还能不能同步返回可用 HWND）
  ├─ 1-1..6        与 F 同（注册表逐条对齐，根数见 §14.10）
  └─ 1-7 ★改判★   权威源按 §14.1-C4 的表执行；WebDAV/备份/导出/更新/自启**不进 qa-core**
阶段 2（9–14）· 剩余内容表面
  ├─ 2-1/2-4/2-5   与 F 同
  ├─ 2-2 ★收缩★    只迁 OCR 结果 + 翻译（共享流式通道）
  ├─ 2-3 ★改理由★  迁图标编辑，理由是"拿 E3/E4/E5 能力"（它已 5 周未改）
  ├─ 2-6 ★砍★      不再迁 qr/qrgen、剪贴板历史（保留 WPF）
  └─ 2-7 ★新增★    测试并轨（jsdom 子集接入 IP CI，3–5 人日）
阶段 3（8–12）· 收敛与退役
  ├─ 3-1 ★收缩★    只退役 OcrResultWindow / TranslateWindow / IconEditorWindow（3 个，不是 5 个）
  ├─ 3-2..3-4      与 F 同
  └─ 3-5 ★前提★    终局二选一**改为**：先看"阶段 1 之后 QA 发 5 个版本、IP 改了几行"的真实数字
```

**红线新增（与体积红线并列）**：§14.1-C6 的四条内存红线。

---

### 14.8 一句话交给用户

> **F 不是一个错的方案，它是一个"没有把两个目标分开标价"的方案。**
> 它把「让 QA 的功能在 IP 里可用 + 我的配置还在」（**16–25 人日**、当期价值确定）和「让全仓只有一份实现」（再 **29–43 人日**、价值取决于你以后会不会真的去同步）打成了一个 45–68 的包。
> **F′ 的建议是：先买第一件（16–25），做到第 0.5 段结束时把第二件的报价单交给你，由你决定买不买。** 而在你签字之前，我会先花 3 天做 E4——因为在那个时序问题搞清楚之前，第二件的真实价格我还不敢报。

---

### 14.9 本节实测清单（可复现）

| # | 事实 | 命令 / 文件 |
|---|---|---|
| 1 | QA 命令注册表逐条展开 **234** 项（其中裸标识符 147、带模块路径 87）；`#[crate::t::command]` 属性 **236** 处（`main.rs` 148 + 其余模块 88）。**为什么另有一种数法会得到 145，见 §14.10** | `python` 括号匹配 `src/main.rs:14414-14682`；`grep -rc "#\[crate::t::command\]" src/*.rs` |
| 2 | 签名带 `AppHandle` **18** 条、带 `Ctx` **1** 条（`get_config`）、纯参数 **216** 条 | 扫 235 个命令 fn 签名 |
| 3 | `t.rs` **2,879** 行；`impl WebviewWindow` 325 / `Builder` impl ≈401 / `drive()`+泵 ≈236 | `wc -l src/t.rs`；`sed -n '551,880p;1100,1500p;2265,2500p'` |
| 4 | `APP.get()` **52** 处；`static APP: OnceLock<AppHandle>` | `grep -rn "APP\.get()" src/`；`src/t.rs:1415` |
| 5 | `t.rs` 之外，12 类窗口 API 共 **≈286 个**调用点（明细见 §14.1-C3 表）。**这是描述性数字，不作工期论据** | `grep -rn "<api>" src/ --include=*.rs \| grep -v "^src/t.rs"` |
| 6 | `build()` 同步 + `BUILDING` 重入闸 + wry `wait_with_pump` 自述 | `src/t.rs:1202-1216` |
| 7 | 建窗**实调用点 13 处**（main 8 + 5 个模块各 1；grep 到 15 是因为有 2 处在自检的扫描字符串里）；`.hwnd()` 读取 **11 处** | `grep -rn "WebviewWindowBuilder::new"`、`grep -rn "\.hwnd()"`；逐行清单见 §14.10 |
| 7b | 横条建窗后**立刻**读 hwnd 并装磨砂：`main.rs:14693` 取窗 → `:14726` 读 hwnd → `:14728` 存 `BAR_HWND` → `:14731` `win::make_overlay`（在 `.setup()` 闭包里，**不在** `build_bar_window`，后者在 `:13540`） | `sed -n '14690,14740p' src/main.rs` |
| 8 | 近 60 天：`bar.js` 71 次/+21,070−13,910；`ocr.html` 17/+4,520；`iconedit` 4/+1,245；`trans` 7/+927；`qr` 4/+483；总提交 502 | `git log --since="2026-10-12" --numstat --format="" -- ui/<f>` |
| 9 | 近 21 个 tag 只有 5 个动过 `ui/`，合计 421 行 → `L_ui`≈20 行/版 | `git diff --numstat <tag>^ <tag> -- ui/` |
| 10 | QA **无独立剪贴板历史页**（在 `ui/settings-cliphist.js`） | `grep -rn "clip_hist_list" ui/` |
| 11 | IP 自检对五窗口：`Qr` 35 命中（有 `SelfTest.Qr.cs`）、`Tran` 84、`Ocr` 51、`Icon` 238、**`ClipHist` 0** | `grep -rc` `src/InputPlus/SelfTest*.cs` |
| 12 | IP `Core/Sync` **7 文件 3,334 行**（`WebDavClient` 560、`WebDavSelfTest` 125）；QA `webdav.rs` 1,103 + `backupdiff.rs` 70 | `wc -l` 两侧 |
| 13 | QA `crypto.rs` 560 行 Argon2id+AES-GCM；IP `CryptoBox` PBKDF2（注释自陈供应链取舍） | `grep -n "argon2\|Pbkdf2" 两侧` |
| 14 | IP 稳态私有内存 **~60 MB**（`README.md:1277`）；`iphook/src/lib.rs:8-12` 的 233–386 MB 是 2026-12-02 事故现场 | 读原文 |
| 15 | 本机 `msedgewebview2` **33 进程 / 私有合计 2.45 GB ≈ 74 MB/进程** | `Get-Process msedgewebview2` |
| 16 | QA jsdom **6,245 行 / 170 个 `test(` / 886 条断言**（`ok(`722+`eq(`164） | `wc -l tools/test-*.js`；`grep -oE` |
| 17 | IP CI 的 `selftest` job 是 **`continue-on-error`，不拦合并** | `.github/workflows/build.yml:37,133,139` |
| 18 | `QaImport.cs` 433 行，`bar_list`/`grid_pages`/`fav_items`/`custom_engines`/`Shortcut` **零命中** | `grep -n` 上述关键词 |
| 19 | 横条引擎表**只读内嵌资源**；`BarSettings.Items` 是 `List<string>` | `BarCatalog.cs:47,824`；`BarSettings.cs:91`；`InputPlus.csproj:120` |
| 20 | 窗口基数 **42（Windows）+ 17（Views）= 59 个 `.xaml`**（G1 闸的基线） | `ls | wc -l` |

---

### 14.10 红队阶段的自我更正（勘误表 + 修订记录）

> 保留痕迹，不偷偷改。本节记录 §14 初版里被复核推翻的每一处，以及复核**没能**推翻、反而被证明的一处。

#### 14.10.1 勘误表

| # | 初版说法 | 复核结果 | 处置 |
|---|---|---|---|
| E-1 | 「QA 命令面 **234** 条，F 写 146 是**低估 60%**」 | **数字仍是 234，但"低估 60%"这个论断撤回。** 理由不是数错了，而是**这个数不驱动成本**：`generate_handler!` 是宏，注册表是机械展开，多 87 项不多人日。用它当阶段 1 涨价的依据是**用数量冒充语义**。 | 数字保留（§14.10.2 有复现），**论据撤回**；§14.0 与 C3 的涨价依据已全部改为 `build()` 语义 |
| E-2 | 「会**建窗**的命令 **44 / 234 = 18.8%**」 | **撤回。** 44 是调用图**传递闭包**算出来的，混进了同名函数碰撞；项目自己的扫描自检把建窗点断言在 `sites.len() >= 8`（`main.rs:19471`），这才是客观量级。**实测实调用点 13 处。** | 全部改为 **13**；"44"不再出现在任何论证里 |
| E-3 | 「`.hwnd()` 读取 **11** 处」 | **成立，维持 11。** 逐行清单见 §14.10.3。（另一份复核数出 8，差异是把 `win.rs:3956`、`toast.rs:118/125` 这类"窗口模块内部"的读取排除在外；两种口径都对，只是范围不同，且**对结论无影响**。） | 维持 11，并注明口径 |
| E-4 | 「`build_bar_window` 建完立刻读 hwnd，`main.rs:14732-14746`」 | **两处都错，已改**：归属是 `.setup()` 闭包（`build_bar_window` 在 `main.rs:13540`，它自己建窗后不读 hwnd），正确行号 **`main.rs:14726-14737`**（`14693` 取窗 → `14726` 读 hwnd → `14728` 存 `BAR_HWND` → `14731` `make_overlay`）。 | 已按实测改正（C3 与 §14.9 两处） |
| E-5 | 「`APP.get()` **52** 处」 | **成立** | 不变 |
| E-6 | 「阶段 1 **26–38**」 | **下调为 23–35。** 原来的 +6~8 里含有 E-1/E-2 的数量论据；删掉后只剩 `build()` 语义账（回执机制 + 13 个建窗点 + 11 处 hwnd 语义 + E4），合计 **+3~5**。最坏情形 35–48 保留。 | 全文档已改（§14.0 / C3 / C10 / §14.6 / §14.7） |

**顺带的一处自我更正（不是数字，是建议质量）**：C9 初版把 4 道闸都当成"要新设计"。复核时发现 `main.rs:19434` **已经有一道**——`window_building_must_be_off_command_stack()` 用 `include_str!("main.rs")` 扫源码、断言建窗点 ≥8、维护 `EXEMPT` 白名单、逐点要求"在 spawned 线程里"。所以 C9 的正确建议不是"设计门禁"，而是"**把这个已有的自检从 continue-on-error 里捞出来当红线，再照它的写法扩 3 道**"。
**注意成本没变**（仍是 2–3 人日）：G4 要扫的是 `.cs`、G1 要新建 59 行的窗口清单、G2/G3 是新的——**可抄的是"源码扫描 + 白名单 + 逐条断言"这个写法，不是代码**。变的是**风险**：这套写法已经在本仓被验证过（连注释都写了"这条坑极易复发，所以用源码扫描钉死"），不需要摸着石头过河。

#### 14.10.2 为什么"命令到底几条"会有两个答案（234 vs 145）

复现命令（`python`，逐行 strip + 括号匹配定位 `generate_handler![` 到 `])`）：

```
起点 src/main.rs:14414   .invoke_handler(crate::t::generate_handler![
终点 src/main.rs:14682   ])
区间 267 行，其中注释 34 行，有效条目行 233 行
逐条展开（有一行写了两条：`set_fav_pinned,            open_search`）→ 234 条
去重后仍 234，无重复项，无非法项
```

**234 = 147 个裸标识符 + 87 个带模块路径的条目**（`icon_cmds::pick_app`、`img_tools::reset_icon`、`shortcuts::add_app`、`ai_matting_cmds::…`、`settings_misc::…`、`bar_items::…`、`custom_engines::…`、`export_cmds::…`、`fav_cmds::…`、`update_cmds::…`）。

**另一份复核得到 145，差异来源已定位**：若用"逐行 `^[A-Za-z_][A-Za-z0-9_]*$`"这种正则数，
- 会把**全部 87 条带 `::` 的条目判为非法**丢掉（但它们都是命令，`qa-macros` 的 `generate_handler!` 从 v3.0.3 起就专门支持整条路径，见 `qa-macros/src/lib.rs` 里 `shortcuts::shortcut_add → shortcuts::__qs_reg_shortcut_add` 的注释）；
- 还会因为 `set_fav_pinned,            open_search` 这一行是**两条**而整行不匹配，再丢 2 条（147 − 2 = **145**）。

同源的一处：「`#[crate::t::command]` **148** 处」是 **`main.rs` 单文件的数**；全仓合计 **236** 处（`main.rs` 148 + 其余模块 88）。

**但学术清楚不等于有用——这条已按 E-1 撤回当论据。** 唯一还被这条事实支撑的结论是：**"命令表是宏生成的、机械展开的"，所以命令数多少不构成人日**。这一条恰好反过来支持"阶段 1 只按 `build()` 语义涨价"，也就是最终采用的算法。

#### 14.10.3 `.hwnd()` 的 11 个读取点（逐行）

```
src/main.rs:3237   .and_then(|w| w.hwnd().ok())
src/main.rs:3593   let Ok(hwnd) = w.hwnd() else {
src/main.rs:3916   .and_then(|w| w.hwnd().ok())
src/main.rs:7299   if let Ok(h) = w.hwnd() {
src/main.rs:7402   if let Ok(h) = w.hwnd() {
src/main.rs:7428   if let Ok(h) = w.hwnd() {
src/main.rs:14726  if let Ok(h) = w.hwnd() {          ← 横条：紧接着存 BAR_HWND + 装磨砂
src/main.rs:14754  ... w.hwnd().map(|h| h.0)          ← 调试探针窗
src/toast.rs:118   if let Ok(h) = w.hwnd() {
src/toast.rs:125   let Ok(h) = w.hwnd() else { return };
src/win.rs:3956    let Ok(hwnd) = w.hwnd() else { return false };
```

其中**只有 3 处是"建完立刻要、且后面紧接着做副作用"**（`14726` 磨砂、`toast.rs:118/125` 定位、`win.rs:3956` 判定），这 3 处必须在"建窗回执"协议里被显式处理；其余 8 处都是"窗口已存在时顺手拿一下"，容忍"暂时拿不到"。**这才是阶段 1 +3~5 的真实落点。**

#### 14.10.4 修订记录（§14 之内）

| 轮次 | 改了什么 | 触发 |
|---|---|---|
| §14 v1（首版） | 落 10 条刺 + 自补 R11；阶段 1 由 20–30 上调 26–38（依据含"命令数 ×1.6"） | 交付总监 10 条刺 |
| **§14 v2（本轮）** | 撤回"命令数"论据（E-1）、撤回"44 个建窗"（E-2）、改正 `build_bar_window` 的归属与行号（E-4）、阶段 1 下调 **26–38 → 23–35**（依据只剩 `build()` 语义）、C9 改为"复用已有扫描自检"（**风险下降，成本仍 2–3 人日**）、新增本节 | 评审复核：自报数字有误 |

**v2 之后，全文依赖的工期论据只剩三类**：① `build()` 的同步契约（语义，`t.rs:1202`）；② 实测的改动频率（`git log --numstat`，C5）；③ 实测的规模对比（`wc -l`，C4）。**不再有任何"数了多少个"当论据的地方。**

---

## 附录 A：本次核实的清单（可复现）

| # | 事实 | 命令 / 文件 |
|---|---|---|
| 1 | IP 23.06 MiB / QA 7.30 MiB | `ls -la dist/1.8.16/InputPlus.exe /d/software/myself/QuickAchieve.exe` |
| 2 | IP 531 .cs / 232,942 行；68 .xaml / 16,837 行 | `os.walk` 统计脚本 |
| 3 | 自检 66 文件 / 40,208 行；`Check(` 4,349 | `grep -c "Check(" src/InputPlus/SelfTest*.cs` |
| 4 | QA 146 条命令 | `src/main.rs:14414` 起的 `generate_handler![…]` 解析 |
| 5 | QA 60 模块 / 74,111 行；main.rs 19,684 | `wc -l src/*.rs` |
| 6 | QA 前端 45,881 行（HTML/JS 38,200 + CSS 7,681）/ 24 文件 | `wc -l ui/*.js ui/*.html ui/*.css` |
| 7 | 最近 7 版 UI/Rust 改动量 | `git diff --numstat v3.0.1..v3.0.8` |
| 8 | WebView2 三件套 837,832 B、nuspec 零依赖 | `~/.nuget/packages/microsoft.web.webview2/1.0.2792.45` |
| 9 | wry `build_as_child` / `WS_CHILD` / `CoInitializeEx` / 透明实现 | `wry-0.57.1/src/lib.rs:1571`、`src/webview2/mod.rs:121,238,467-474` |
| 10 | 转换脚本硬编码绝对路径 | `src/InputPlus/tools/convert-qa-engines.py:13-14` |
| 11 | 分层窗口清单 | `BarGridWindow.xaml:9`、`FileDialogBarWindow.xaml:12`、`QbarWindow.xaml.cs:794`、`AppHost.Windows.cs:259,295` |
| 12 | 双鼠标钩子 | `KeyboardHook.cs:550` vs `hook.rs:846` |
| 13 | QA 自启计划任务 HIGHEST | `src/autostart.rs:23,63` |
| 14 | WebView2 运行时已装 158.0.4370.61（859 MB） | `ls "/c/Program Files (x86)/Microsoft/EdgeWebView/Application"` |
| 15 | QA 代码版本 3.0.8，但 `CHANGELOG` 只到 v3.0.2（→ 3.0.3–3.0.8 六版无记录） | `Cargo.toml:6`（`[package]` 段第 3 行）；`head -20 CHANGELOG.md` |
| 16 | QA 最近 7 版（v3.0.2–v3.0.8）确实都可 diff | `git tag --sort=-creatordate`、`git log --oneline -12` |

## 附录 B：立即可做的三个"小实验"（各 ≤30 分钟，用于把 [需实验] 变成 [已核实]）

| 实验 | 命令 | 看什么 |
|---|---|---|
| **E1** 分层窗口 + HwndHost | 新建一个 `AllowsTransparency=True` 的 WPF 窗口，`HwndHost` 里贴一张 50% alpha 的位图 | 子窗口区域是否变成不透明矩形（预期：是 → 结论成立） |
| **E2** WebView2 是否引 WinRT | 在临时副本里 `dotnet add package Microsoft.Web.WebView2` + `dotnet publish` | 输出目录有没有 `WinRT.Runtime.dll`；exe 增量是否 ≈ +0.8 MB |
| **E3** WebView 首帧与内存 | 造一个只有 `one.html` 的宿主，打开/关闭 20 次，同时 `Get-Process msedgewebview2` | 首帧 p50/p95；关窗后 renderer 进程是否退干净（残留=内存债） |
