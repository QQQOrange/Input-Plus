# 合规门禁与外部依赖（GATE）

本文件记录 Input-Plus 合规改造的六道门禁、当前状态与外部依赖。它不是法律意见；
任何许可切换、披露范围与衍生性结论均以律师书面意见（G2）为准。

- 仓库基线：`v1.9.50`（`46d4a59`）；合规工作分支：`compliance/w0-w1`
- 改造前备份标签：`v1.9.50-precleanroom`；全量历史 bundle：`D:/Local AI/git/ip-1.9.50.bundle`
- 独立重写孵化仓：`InputPlus-Next`（W2 平滑滚动 / W3 鼠标手势 / W4 按住拖拽，105 项验收测试；W2 已于批次 1 迁入主仓并接线）
- 参考目录隔离规则：[`../WORKSPACE-RULES.md`](../WORKSPACE-RULES.md)

## 1. 六门状态

| 门 | 判据 | 验证方式 | 当前状态 |
| --- | --- | --- | --- |
| **G1 无残留表达（三个 P0）** | 手势、按住拖拽、平滑滚动的新实现中不存在旧实现的标识符、常量组合与来源引述 | 孵化仓 `tools/gates/g1_residual_terms.py` 机检（74 文件、0 命中、14 条白名单）+ 人工抽查 | **孵化仓通过**；批次 1 已把 W2（平滑滚动）接入主仓并删除旧滚轮内核 5 文件 + 4 个旧自检；**Wave E 已把 W3（手势）/ W4（按住拖拽）接入 `InputPlus.{Gestures,HoldDrag,Host}` 三净室库并退役旧实现**（36 删 / 52 增 / 63 改；见 §6 与 §8.2） |
| **G2 许可可切换** | 律师 memo：无 GPL 派生面；clean-room 协议与声明有效 | 律师签字 | **未闭合（外部依赖）** |
| **G3 行为等价** | 蓝图各验收矩阵全绿 + 至少一轮真机清单 | 测试报告 + 人工签字 | 孵化仓 105/105 逻辑/数值测试通过；主仓 `--selftest` 全量：批次 1 时 10798 项，**Wave E（含 QA 修订 `7f8a935`）后 10683–10685 项通过 0 失败**（QA 修订证据跑 10683；差 1~2 条为前台焦点相关的环境依赖断言 —— 取词预览 3 条与 `SelfTest.Input.cs:737 TestCopyChordEndToEnd`，均按设计跳过 1 项，见 §8.2；QA2 F-13 后复跑仍 10685）；**真机清单未执行（外部环境）** |
| **G4 声明完整** | NOTICES 含 tantivy / liquidDX11(poncipp) / AHK 说明；发行目录含 LICENSE + NOTICES + 许可证全文 + SBOM；Cargo license 字段一致；已发布 `dist/<ver>/` 未被回填 | 解包检查 + `tools/check_dist.py` 守卫 | **本分支已完成可做部分**：NOTICES 已补；Cargo license 已修正；`dist/1.9.50` 未动，补发文本见 `dist/1.9.50+lic/`；下一版本打包脚本已接入守卫 |
| **G5 灰区登记** | 键盘钩子 Track A 完成、Track B 明确决策；`upstream/` 已处置；349 个站点图标已替换；`Wg2*` / `WGestures*` / `LiquidGlass` 命名清理 | 决策记录 + 资产清单 + 走查 | Track A 完成（见 §2）；Track B **明确决策：暂不做**（P2，非发布阻断）；`upstream/` 已加来源说明；图标已替换为自绘 monogram 并纳入脚本；`Wg2*` / `WGestures*` / `AltDrag*` / `AltSnap*` 类名已随 Wave E 退役（只留 3 个历史配置键 + 6 条互操作文案 + `%APPDATA%\WGestures2` 导入目录，见 `GATE-RULE-W3W4`）；`LiquidGlass` 命名与预设重设仍为 P2 待办 |
| **G6 FTO** | 手势 / 滚动 / 吸附相关专利检索完成并有结论 | 检索报告 | **未闭合（外部依赖）** |

> 在 G2、G3、G6 未闭合前，继续以 GPLv3 发布，不宣称「已切换许可」「已 clean room」或「零法律风险」。

## 2. W1 Track A 决策与结果（键盘钩子）

| 项 | 处置 | 状态 |
| --- | --- | --- |
| 重试环 `0..50` × `sleep(10ms)` | 改为 6 次指数退避（1/2/4/8/16/32 ms，共 63 ms），并与 `iphook_rearm_sync(timeout_ms)` 共享同一 deadline | 完成；`cargo test --offline` 13/13 |
| `hook.cpp:NNNN` / `sKeyState` / `HookSetState` 等引述 | 全部删除，技术结论按本 crate 语言重述 | 完成 |
| `SendLevel` / `KEY_IGNORE_LEVEL` 命名 | 改为 `InjectionDepth` / 注入层级语义，同步 `HotkeyEngine*.cs` 与自检 | 完成；主程序 `dotnet build` 0 警告 0 错误 |
| `src/iphook/Cargo.toml` 的 `license = "MIT"` | 删除字段并注明待法务确认 | 完成 |
| `src/ipidx/Cargo.toml` 许可 | 改为 `GPL-3.0-only`（与仓库根 LICENSE 一致） | 完成 |
| `src/ipglass/Cargo.toml` 许可 | 补 `MIT`（含 poncipp 参考来源） | 完成 |
| `src/` 文本 grep 门禁 | `hook.cpp|HookSetState|sKeyState|AutoHotkey|AHK|SendLevel` 在源码中清零（NOTICES 说明行除外） | 完成 |
| `THIRD-PARTY-NOTICES.md` AHK 说明 | grep 转绿后追加非结论性说明行，披露范围交律师 | 完成 |
| Track B（保守重写键盘钩子） | **显式决策：暂不执行**。触发条件：律师认为 Track A 不足、尽调点名、或后续功能需求需要改动该结构 | 已登记 |

## 3. W0 / W5 已完成项

- **备份**：`git tag -a v1.9.50-precleanroom`、`git bundle create ../ip-1.9.50.bundle --all`、分支 `compliance/w0-w1`。
- **声明**：`THIRD-PARTY-NOTICES.md` 只做加法补充 tantivy（含 MIT 全文与版权行）与 liquidDX11/poncipp（含 MIT 全文）。
- **文档归档**：`docs/GESTURE-WG2-PARITY.md`、`gestures-vs-wg2.md`、`wg2-settings-spec.md`、`holddrag-gaps-spec.md`、`analysis-gesture-2026-12-03.md` 迁入 `docs/archive/` 并加归档横幅（不删除历史正文）。
- **账本**：`docs/PROVENANCE-LEDGER.csv`（文件级来源、分级、处置与状态）。
- **隔离**：`WORKSPACE-RULES.md`；`upstream/README-PROVENANCE.md`。
- **图标资产**：`src/InputPlus/Assets/engine-icons/` 349 张第三方站点图标已替换为脚本生成的自绘字母 monogram（`tools/gen_engine_icons.ps1`），不再随包分发第三方标识。
- **tantivy vendored patch**：人工 diff 复核记录见 `docs/TANTIVY-PATCH-REVIEW.md`。
- **发行文本**：`tools/release.ps1` 为下一版本自动带入 `LICENSE`、`THIRD-PARTY-NOTICES.txt`、`licenses/*.txt`、`sbom.cdx.json`；`tools/check_dist.py` 做发行目录守卫；已发布 `dist/1.9.50/` 保持原样，补发文本单独放在 `dist/1.9.50+lic/`。

## 4. 未闭合事项（需外部资源）

| 事项 | 依赖 | 说明 |
| --- | --- | --- |
| G2 律师 memo | 律师 | 含 clean-room 有效性、GPLv2-only（CapsLock+）与 GPLv3 可组合性、`iphook` 许可字段最终写法、NOTICES 中 AHK 披露程度、已发布版本补发文本形态 |
| G6 FTO | 专利检索机构 | 手势模板匹配、滚动缓动、边角吸附相关专利 |
| G3 真机验收 | 真实 Windows 桌面 / 多屏 DPI / 输入注入环境 | 逻辑与数值测试已在孵化仓通过；真机清单待执行 |
| 主仓新实现接线 | — | **W2 已完成（批次 1）**：新引擎接进 `ScrollPump`，旧滚轮内核与旧自检已删。**W3（手势）/ W4（按住拖拽）已完成（Wave E）**：三净室库 `InputPlus.{HoldDrag,Gestures,Host}` 迁入并接线（S1–S4），旧派生实现与旧自检退役（S2–S5）；迁移取舍见 §6 的 `GATE-RULE-W3W4` / `PROJ-MAP-RESIZECENTER` / `CLI-LINE-RENAMED` / `PRODUCT-GAP-02/03/04/05` / `DEFERRED: drag-sim` |
| golden / 真人语料 / SSIM | 外部采集 | 需在真实环境采集黑盒输入输出清单与像素基线 |
| Track B（可选） | 决策 | 已登记为「暂不做」，非发布阻断 |

## 5. 守卫命令

```bash
# 孵化仓
python tools/gates/g1_residual_terms.py
python tools/sbom/gen_sbom.py
dotnet run --project tests/InputPlus.Tests

# 主仓（本分支）
cargo test --offline --manifest-path src/iphook/Cargo.toml
dotnet build src/InputPlus/InputPlus.csproj
python tools/check_dist.py            # 发行目录合规守卫
python tools/check_dist.py --source-only   # 源码级（无 dist/ 时）
python tools/check_symbols.py --dir dist/<版本>   # 发行物符号门禁（release.ps1 已接入）
python tools/gen_sbom.py --strict     # 无许可组件必须落在 tools/sbom_allowlist.txt
python tools/ledger_scan.py           # 账本候选生成（只读，不改账本本体）
INPUTPLUS_DATA=<临时目录> dotnet run --project src/InputPlus/InputPlus.csproj -c Debug -- --selftest
INPUTPLUS_DATA=<临时目录> dotnet run --project src/InputPlus/InputPlus.csproj -c Debug -- --scroll-probe
```

> 自检与探针会写 `<INPUTPLUS_DATA>/selftest.log`、`logs/scroll-probe.txt`：**必须给临时 `INPUTPLUS_DATA`**，
> 不要指向用户真实数据目录。

## 6. 批次 1（Wave A 止血 + W2 接线）登记

| 编号 | 事项 | 事实 | 归属 |
| --- | --- | --- | --- |
| `LEDGER-GAP-130` | 账本未覆盖 | `tools/ledger_scan.py --root src` 按 9 词口径扫出 **156 个文件**带第三方标记词，其中 130 个不在 `docs/PROVENANCE-LEDGER.csv`。本轮只登记"动过 / 新产生 / 已清"约 25 行，**没有**逐条手抄 130 个 | Wave E：用 `docs/PROVENANCE-LEDGER.auto.csv` 补 `grade`/`disposition` 后合并；`ledger_check.py` 同期落地（D-13） |
| `SBOM-GAP-23` | 23 个 Rust 传递项无 license 字段 | `Cargo.lock` 全图里有 23 个 crate 的 registry Cargo.toml 无 `license`（`bumpalo/errno/js-sys/linux-raw-sys/r-efi×2/rustix/wasip2/wasm-bindgen*/winapi-*/windows_*/wit-bindgen/zerocopy-derive`）；它们均为 wasm/unix/其它架构目标门控，**不链接进 win-x64 cdylib**。本轮不逐个补 SPDX，改为在 `tools/sbom_allowlist.txt` **逐个写名字 + 理由 + 负责人 + 到期版本**，`gen_sbom.py --strict` 见未登记的无许可组件直接失败 | Wave G：许可取证 + SPDX 全表补录；到期版本 1.9.52 |
| `DEFERRED: ScrollOptionsWire` | `ScrollOptionsWire.cs` 本轮不迁入主仓 | 本轮**不改** `ScrollOptions`/`ScrollAppRule` 的 JSON 键名（`SettingsStore`/`ExportImport` 依赖整块替换语义），投影在 `Core/Scroll/ScrollTuningProjection.cs` 里做，`ScrollOptionsWire.cs` 无处可用；留在孵化仓作为 Wave G（把 `double` 字段改 `int` 并同步 SettingsStore）的起点 | Wave G |
| `PRODUCT-GAP-01` | 发行物剥诊断后的自助诊断能力 | `Release` 默认 `IncludeDiagnostics=false`：发行物不再含 `--selftest` / 离屏渲染入口（`tools/check_symbols.py` 兜底）。内部验收改用带 `-p:IncludeDiagnostics=true` 的 Release 构建或 Debug 构建 | 产品：是否另出"诊断版"发行物 |
| `D-06/D-11/D-14` | 声明与许可文本加固 | `THIRD-PARTY-NOTICES.md` 去本机盘符路径与上游行号对照表（保留派生事实的纯署名）；补 5 个 NuGet 运行时库；`licenses/` 由 2 份补到 7 份（NuGet 原文逐字节取回）；`tools/license.sha256` 登记表 + `check_dist.py` / `w5_dist_guard.py` 四条件（>=20000 B、GPLv3 关键词、禁占位词、sha256 命中） | 已完成（批次 1） |
| `D-03/D-12` | `dist/` 形状守卫 | `tools/check_dist.py` 不再静默跳过非发行条目；新增资产形状守卫（`InputPlus.exe` 需 `MZ` 魔数且 >= 5 MiB、`manifest.json` 需 `shapes` 数组）。三个非发行对象（`ci-1.9.48/`、`e2e-1.9.20/`、`app-log-1.9.45.txt`）**移动**到 `dist-notes/`（只移不删，已发布产物未动） | 已完成（批次 1） |
| `F-01 / R-16-PRIV` | `64381` 隐私样例串进了发行物（**非 W3/W4 范围**，QA F-01 / P1 发布阻断） | `FileDialogBarWindow.SetRowsForRender` 三条示例路径 + `en-US.json` 两对键值（键与值各含一次）+ `SelfTest.FileDialogBar`/`SelfTest.QbarIndex` 样例：本机用户名换成 `C:\Users\demo\…`、`D:\data\…` 中性占位（保持长度参差以维持"中间省略"渲染用例；非逐字等长，替换后各串缩短 1–16 字符），语言包同源改写；`src` 与 `tools/lang` 的 `64381` 归零（只剩 `tools/check_symbols.py` 的正则自身）。**未加 allowlist** | 已完成（`d97ea07`） |
| `DEFERRED: vblank-align` | 旧实现起手"对齐到下一次 vblank 相位"未迁入（QA F-07） | `FrameClock.WaitVblank` + `SmoothScrollService.AlignFramePhase` 的等价物不在新引擎：新节拍按刷新率（`VblankProbe.TryMeasureRefreshHz`）自由跑固定周期；死代码 `TryMeasurePhaseUs` 与 `NativeMethods.DwmFlush` 已在修订中删除（`VblankProbe.cs` 类注释注明） | Wave E/后续：要恢复观感对齐就在首帧 `Tick` 里调一次相位对齐（非功能正确性问题） |
| `F-04 / RULES-SEMANTICS` | 按应用规则的投影语义变了三处（**待产品确认**） | ① 带路径规则展开 `<安装目录>\*`，比旧实现多覆盖同目录其它 exe（旧只认同族名与 WPS 套件）② 精确规则先于通配（旧按列表顺序第一条赢）③ `AppPath` 里的 `?`/`*` 被当 glob（旧是字面路径）。另旧语义中的"裸名规则按主干展开同族""WPS 套件同 office6 目录互认"**未迁入** | 产品确认后 Wave E 决定：是否加同族映射表 / 是否只对裸名规则不展开目录通配 |
| `R-16 / D-07` | 诊断符号不入发行物 | `InputPlus.csproj` 的 `IncludeDiagnostics` 拆成两行条件（Release 默认 false）；`tools/release.ps1` 显式传 `-p:IncludeDiagnostics=false` 并在写 `SHA256SUMS.txt` 前调用 `tools/check_symbols.py`，命中即中止发布 | 已完成（批次 1）；**Wave E 后转绿**：W3/W4 旧实现已在 S2–S5 退役，判据按 `GATE-RULE-W3W4` 收窄，Release 发行目录 `check_symbols.py` 实测 `SYMBOL GATE PASSED`（见 §8.2）；本机路径样例串（`64381`）已在修订 `d97ea07` 清除（不属 W3/W4 范围，不应等 Wave E） |
| `GATE-RULE-W3W4` | 符号门禁判据收窄（D1；`tools/check_symbols.py`） | 原判据 `\bWg[A-Z]\w*` 与 `WGestures?` 必然命中两类**必须保留**的字节：① 3 个发布过的配置键 `WgThreshold` / `WgImmediateThreshold` / `WgTieMargin`（`GestureOptions` 的 JSON 键名，改名即老用户阈值丢失）；② 6 条互操作文案（`从 WGestures 导入`、`选择 WGestures 配置`、`WGestures 配置 (gestures.json)…`、`已从 WGestures 导入 {0} 条手势（{1} 条需手动处理）`、`还没有手势。点右上角「录制新手势」，或从 WGestures 导入现有配置。`、`原动作是 WGestures 脚本，已改为打开设置页`）。另命中 `%APPDATA%\WGestures2` 导入目录名（`UI/GestureService.Attach.cs:226`）。判据改为逐名列举：`\bWg(?:2(?:EdgeTrack\|Triggers\|Color)\|Engine\|Path\|Stroke\|Vec2\|Corner\|Math\|Prefs\|Step\|StrokeStep\|CornerStep\|StrokeDistance)\b`（14 个退役类型名 —— 原正则因 `2` 不是大写字母，从没拦过三个 `Wg2*`，收窄时顺手补上）与 `WGestures(?:Importer\|Prefs\|2)`。**放过且只放过**这 3 个键 + 6 条文案 + 该目录名；`tools/symbols_allowlist.txt` 保持空表（Q4）。实测：仅含 9 个放过串的假 exe 0 命中 rc=0（Q6），含 31 个退役符号的假 exe 17 条 HIT rc=1（Q5，QA 修订后复跑同结果：`evidence/qa_rev_negative.txt`）。**边界说明（QA 修订 F-07）**：`search()` 在 UTF-16LE 侧以「命中片段的前后邻字节也是文本（可打印 ASCII 或 `0x00`）」为启发，非文本邻字节里的孤立串可能不命中 —— 已用 3 个 #US 堆形态反例验证漏检；当前 Release 样本（18,485,606 B）以 ASCII 副本兜底，实测仍 0 命中。该目录名 `WGestures2` 就是被这条启发放过的一例（发布物里按 UTF-16LE 可数到 1 次）；`tools/check_symbols.py` 算法未改（D1：只收窄判据，不加白名单） | 收口条件：**下次配置迁移时改名**（键改自有名 + 一次"读旧写新"）；互作文案随"不再直读第三方配置目录"一并退场。负责人：合规改造组 |
| `PROJ-MAP-RESIZECENTER` | `ResizeCenter` / `ZoomFrac` 的投影必须显式重映射（D3，**待产品确认**） | 新 `DragTuning.ResizeCenter` 语义不同于旧 `HoldDragDocument.ResizeCenter`，直传会反向（R1）。`HoldDragConfigProjection.MapResizeCenter`：`0→1`（旧"抓正中固定改右下"；新 0 = 完全不能缩放，改判四向扩张以保住"能缩放"）、`1→1`（出厂值直传）、`2→0`（旧"抓正中改成移动" → 新"全部变移动"，保住中间带拖拽意图）、`3→3`（按最近一条边），`_→1`。`MapResizeRate(ZoomFrac)`：`Round(100 / max(2, ZoomFrac))` 夹 1..32（`ZoomFrac 20 → 5 %/格`，`16 → 6`）。`SelfTest.W4` 的九宫格与映射表断言已钉住现值 | 待产品确认：若要保留旧 0/2 的精确观感，需引擎补两种中心档 |
| `CLI-LINE-RENAMED` | `--holddrag-config` 报告里一行含义已变（D4，**待产品确认**） | 旧行 `抽帧率 = 移动 X / 缩放 Y`（Y = 重绘抽帧率）在新引擎无对应概念；新行保留行位与前半句：`节流/步进    = 移动 2 / 缩放步进 5%`（`InputPlus.HoldDrag/HoldDragConfigCliContract.cs:83`；X = `DragTuning.MoveRate`，Y = `ResizeRate` %/格）。**没有**为逐字一致去写真值不符的旧抽帧率。`docs/golden/holddrag-config.golden.txt` 已按新行（及新 `ResizeCenter` 判词）录 33 行 | 待产品确认：接受改名后的行；若要逐字一致，需另议该行措辞 |
| `PRODUCT-GAP-02` | 移除 `AutoRemaximize` / `AutoFocus` / `RefreshRate`（D6，**待产品确认**） | 新引擎无对应能力（旧派生独有的"松手后自动最大化回去 / 拖拽期间抢焦点 / 拖拽中重绘抽帧率"）。处置：设置页不再出现，取值不从旧 JSON 投影；旧字段仍由 `HoldDragDocument` 原样读写（不删键名、不丢用户数据）。`RefreshRate` 的一部分语义由宿主渲染节拍天然取代 | 待产品确认：是否在新引擎补这三项能力 |
| `PRODUCT-GAP-03` | 丢弃 `ZoomFracShift`（D6） | 新引擎缩放速率只有单一档（`ResizeRate` 1..32 %/格），无「Shift 细调/粗调」第二档；旧 JSON 字段仍读写、不投影 | 待产品确认：是否补第二档 |
| `PRODUCT-GAP-04` | 手势轨迹观感变化（D8，**待产品确认**） | 旧 `UI/Windows/GestureTrail.cs`（206 行：1px 点列 + 笔尖跟随 + 20px/Chaikin 平滑）已删；轨迹改由 `InputPlus.Gestures/GestureTrail.cs` 的 `GestureTrailBuilder` 供数（Bézier 平滑，`UI/Windows/GestureOverlayWindow.xaml.cs` 自绘），没有逐点笔尖 | 待产品确认：接受新观感（发布说明写「手势轨迹更平滑」）；若要像素级一致，需另写独立 `TrailSmoother`（约 120 行，成本 M） |
| `PRODUCT-GAP-05` | Aero 贴边族缺失 + 临时修饰键映射变更（D6/D8，**待产品确认**；QA 修订 F-02 / F-06） | 新引擎的吸附只有 `SnapPlanner` 的 WorkEdge（工作区边）/ NeighborSide（邻居窗口边）/ NeighborAlign（对齐），**没有**旧 Aero 贴边的等价物：顶边最大化、左右 / 上下半屏、四角四分之一屏、双击右键的半屏档，以及 `AutoSnap=0` 时「顶边最大化仍生效」。修饰键是**映射变更（不是丢失）**：旧 Shift = 拉满吸附档、空格 = 临时关吸附 → 新 Shift = 锁单轴（取位移大的那一轴）、Ctrl = 把光标夹在当前屏工作区；空格与「按住触发键点一下 Ctrl 重新接管」没有对应（`InputPlus.HoldDrag/DragConstraints.cs`）。双击右键改为只贴四分之一屏（`HoldDragView.xaml:504` 文案已同步；`en-US.json` 5636 键） | 待产品确认：① 半屏 / 顶边最大化要不要补（`SnapPlanner` 扩判据，另开单）；② 要不要回旧的 Shift / 空格 绑定；③ `README.md` 14 处过时描述（:57/:882/:884/:888/:893/:899/:900/:901/:902/:903/:904/:906/:908/:910）已按新行为改写，`DOC-GAP-README14` 以「改写」关闭、不留文档债 |
| `DEFERRED: drag-sim` | `--drag-sim` 模拟器本轮不做（QA 修订 F-04） | 纯层逻辑（约 150 行：脚本喂指针序列、重放贴边 / 缩放判据，不碰 Win32）；本轮以主仓 `--selftest`（`SelfTest.W4` 145 条 + `SelfTest.W3` 243 条）与孵化仓 105 条单测覆盖同一批判据。**D7 执行口径**：旧仿真入口 `--drag-e2e` / `--drag-target` 两个 CLI 入口已删（对应 `Core/HoldDrag/DragE2E.cs`、`DragE2E.Scenarios.cs`、`DragTarget.cs`，见 §8.2 Q17 删除清单），`--drag-sim` 未实现 | 另开单（Wave F 候选） |

## 7. Git 时间线（主仓）

- 主仓的合规工作分支是 `compliance/w0-w1`，自 `064f612` 起本地提交；**未 push、未打发行 tag、未动 `origin`**。
- 批次 1 的本地备份标签：`w1-baseline-064f612`（指向动手前的 HEAD）。
- Wave E（第二波：W4 按住拖拽 → W3 手势接线并退役旧实现）提交链（`compliance/w0-w1`，S6 提交时点）：
  `43e4766` S1 三库迁入 → `a0f6428` S2 前置（三库同步孵化仓 `7805fe2`：强制拖拽模式 + 配置报告契约）→ `d2e54cf` S2 W4 接线 →
  `d95049a` S3 W3 引擎层 → `0e21910` S4 编排/UI/文案 → `8350f61` S5 自检收口 → `a911e0f` S6 账本 + GATE + 门禁收窄 → `349f271` S7 验收证据 → `3478784` S7 补记（G3 自检条数口径）→ **`7f8a935` Wave E-QA1（QA 修订：F-01 黑名单复合语义两仓同改 + F-02/F-03 文案本地化 + F-05/F-08 小修）** → 文档修订（`1bf00ea`：本节 §8.2 数字、§6 `PRODUCT-GAP-05` / `DEFERRED: drag-sim` / `GATE-RULE-W3W4` 边界、`README.md` 14 处、`PROVENANCE-LEDGER.csv` 打包行）→ 文档小修 `bdd9619`（QA2：F-11 `README.md` 旧引擎自述 12 行清零 / F-12 自检区间 `10683–10685`）→ **`a59c5eb` Wave E-QA2 F-13**（Esc 在回退钩子模式不再吞键：`HoldDragHostAdapter.cs:307` `return down;` → `return false;`）→ 文档修订（本提交）。
- 孵化仓 `InputPlus-Next` 在 Wave E 施工期间的 HEAD 为 `7805fe2`（干净）；主干（`src/InputPlus.{HoldDrag,Gestures,Host}`）与孵化仓三库源码逐字节一致（S1 迁入时除 csproj 外）- 孵化仓 `InputPlus-Next`（已移到 `D:/Local AI/git/InputPlus-Next`）的 git 历史**始于 2026-12-16**，晚于其代码写作时间；详见该仓 `docs/GATE.md` 的 `## Git 时间线`。不要把本仓或被仓的 commit 日期当作隔离/先后的证据。


## 8. 批次 1 验证记录（2026-12-16 实跑）

主仓工作分支 `compliance/w0-w1`，基线 `064f612`（tag `w1-baseline-064f612`）。

| 步 | 主仓提交 | 标题 |
| --- | --- | --- |
| S1 | `42d9146` | 清除 QuickAchieve 残留：删 MacroRepair 与 `--repair-quickachieve-macro` 入口；语言包同步 |
| S2 | `3ce5751` | 发行链止血：Release 默认剥诊断、符号门禁、dist 守卫不再静默跳过非发行项 |
| S3 | `9e8e8b1` | 声明与账本纠错：NOTICES 去本机路径、补 5 个 NuGet 许可全文、SBOM 严格模式、账本 LOC/状态订正 |
| S4 | 孵化仓 `f1efa27`→`0d7fb62`→`d1c3e68`→`51106fd` | 孵化仓入 git（W2/W3/W4 全量）+ W2 横向轴入口与 103 项测试 |
| S5 | `c63fbc9` | W2 接线：平滑滚动改用 `InputPlus.Wheelflow` 引擎，旧滚轮内核与旧自检退役（39 files changed, +3166 / -3590） |
| S6 | `a9ab693` | 账本 loc 落定（`wc -l` 口径）+ `docs/GATE.md` 记 `LEDGER-GAP-130` / `SBOM-GAP-23` / `DEFERRED: ScrollOptionsWire` / 验证证据 |
| 修订 R1 | `d97ea07` | QA 修订：F-01 隐私串清零、F-02 账本 LOC 对齐（5 条）、F-03 触摸板闸限定竖向 + 2 条自检、F-07/F-08 删死代码 |

| 命令 | 结果 | 证据文件 |
| --- | --- | --- |
| `dotnet build src/InputPlus.Wheelflow/InputPlus.Wheelflow.csproj -c Release` | 0 警告 0 错误 | `evidence/build_all.txt` |
| `dotnet build src/InputPlus/InputPlus.csproj -c Debug` | 0 警告 0 错误 | `evidence/build_all.txt` |
| `dotnet build src/InputPlus/InputPlus.csproj -c Release -p:IncludeDiagnostics=false` | 0 警告 0 错误 | `evidence/build_all.txt` |
| `python tools/check_symbols.py --dir src/InputPlus.Wheelflow/bin/Release/net10.0` | `SYMBOL GATE PASSED (files=1 bytes=50176)` rc=0 | `evidence/gate_main_positive.txt` |
| 假 exe（`MZ` + `SmoothScroll`）跑 `check_symbols.py` | `SYMBOL GATE FAILED: HIT InputPlus.exe SmoothScroll [old-engine] x1` rc=1 | `evidence/gate_main_negative.txt` |
| `python tools/check_symbols.py --dir src/InputPlus/bin/Release/net10.0-windows/win-x64`（修订前） | **FAILED（rc=1，9 条 HIT）**：`AltDrag\w*`/`AltSnap\w*`/`WGestures?`/`\bWg[A-Z]\w*`/`\bSnapEngine\b`/`\b64381\b` | `evidence/gate_check_symbols_release_residual.txt` |
| 临时 `dotnet publish -c Release -r win-x64 --self-contained false -p:IncludeDiagnostics=false -o <tmp>/ip-publish-rev` + `check_symbols.py`（**修订后**） | **FAILED（rc=1，5 条 HIT，EXE 18,385,876 B）**：只剩 `AltDrag\w*` x22 / `AltSnap\w*` x2 / `WGestures?` x115 / `\bSnapEngine\b` x1 / `\bWg[A-Z]\w*` x14 —— **`\b64381\b` 与 `\bSelfTest\b` 0 命中** | `evidence/gate_rev_check_symbols.txt` |
| `check_symbols.py --dir src/InputPlus/bin/Release/net10.0-windows/win-x64`（**修订后**） | **FAILED（rc=1，7 条 HIT）**：`Localization.dll` 的 `AltDrag` x18 / `WGestures?` x53、`InputPlus.dll` 的 `AltDrag` x4 / `AltSnap` x2 / `WGestures?` x62 / `SnapEngine` x1 / `Wg[A-Z]` x14；`64381` 0 命中 | `evidence/gate_rev_check_symbols.txt` |
| `python tools/check_dist.py` | `DIST GUARD PASSED: releases=33 supplements=1 checked=34` rc=0 | `evidence/gate_main_positive.txt` |
| `python tools/check_dist.py --source-only` | `SOURCE COMPLIANCE GUARD PASSED` rc=0 | `evidence/gate_main_positive.txt` |
| 反例：`dist/xyz/` | `DIST GUARD FAILED: xyz: dist/ 下出现非发行目录` rc=1 | `evidence/gate_main_negative.txt` |
| 反例：1.9.99 占位 LICENSE（25 B） | `DIST GUARD FAILED` 10 条（太小 / 缺 GPLv3 关键词 / 含 PLACEHOLDER·TODO / 哈希不一致 / 缺 exe·manifest） rc=1 | `evidence/gate_main_negative.txt` |
| `python tools/gen_sbom.py --version 1.9.50 --out <tmp> --strict` | `SBOM written: (version=1.9.50, components=161, with_license=138, allowlisted=23, missing=0)` rc=0 | `evidence/gate_main_positive.txt` |
| 孵化仓 `dotnet run --project tests/InputPlus.Tests -c Release` | `total=103 passed=103 failed=0` | `evidence/gate_incubator_tests_103.txt` |
| 孵化仓 `python tools/gates/g1_residual_terms.py` | `scanned_files=74 hits=0 whitelisted=14` / `G1 PASSED` rc=0 | `evidence/gate_incubator_g1_sbom.txt` |
| 孵化仓 `python tools/sbom/gen_sbom.py --strict` | `wrote sbom.cdx.json: projects=5 external=0` rc=0 | `evidence/gate_incubator_g1_sbom.txt` |
| 孵化仓 `stage_host.py` + `w5_dist_guard.py`（真 GPLv3 文本） | `W5 guard passed: files=5 components=5 external=0` rc=0 | `evidence/gate_incubator_w5.txt` |
| 孵化仓反例：50 B 占位 LICENSE | 4 条 `FAIL`（too small / 缺两处 GPLv3 文本 / 含 PLACEHOLDER）rc=1 | `evidence/gate_incubator_w5.txt` |
| 主仓 `--selftest`（Debug，独立 `INPUTPLUS_DATA`，修订前） | `==== 通过 10796 项，失败 0 项，按设计跳过 1 项 ====`，含 W2 三节 + 注入语义一节 | `evidence/gate_selftest_full.log` |
| 主仓 `--selftest`（Debug，独立 `INPUTPLUS_DATA`，**修订后**） | exit=0；`==== 通过 10798 项，失败 0 项，按设计跳过 1 项 ====`（+2 条 F-03 断言，日志第 9242/9243 行） | `evidence/gate_rev_selftest.log` |
| 主仓 `--scroll-probe`（Debug，独立 `INPUTPLUS_DATA`） | 退出码 0；报告见右（"钩子收到滚轮 129 / 带上游标记 121 / 结论：链路正常"） | `evidence/gate_scroll_probe_report.txt` |

**"预期红"说明（`check_symbols.py` 对主仓 Release 产物）**：修订后命中只剩 **W3/W4 未退役模块的五组**
（`AltDrag*` / `AltSnap*` / `WGestures` / `Wg[A-Z]*` / `SnapEngine`），
**W2 相关符号（`SmoothScroll`/`ScrollMath`/`ScrollPulse`/`FrameClock`/`WheelGate`/`WheelVerdict`/`SelfTest`）与
`64381` 隐私串均已全部清零**（`64381` 原本不属 W3/W4 范围 —— QA F-01 发现后已在 `d97ea07` 从生产代码与语言包清除，
所以它不是"预期红"的一部分，也不应等 Wave E）。
该门禁要等 W3/W4 在 Wave E 接线并退役旧实现后才能转绿；在那之前 `tools/release.ps1` 会按设计**中止发布**，
即"不会把带旧符号的产物发出去"，属预期行为而非漏检。`tools/symbols_allowlist.txt` 保持空表（不为通过而放行）。

### 8.1 规则投影的语义差异（QA F-04 + 工程师报告 §8.3 合并；待产品确认）

新投影（`Core/Scroll/ScrollTuningProjection.cs` + `Wheelflow/WheelRouting.cs`）与旧 `SmoothScrollService.RuleMatches`
（`RuleKey.Of` + `ForegroundFileProbe.SameFamily` + WPS 套件）相比，**已知差异四处**：

| # | 差异 | 方向 | 例子 | 处置 |
| --- | --- | --- | --- | --- |
| 1 | 裸名规则不再展开同族（只比文件名） | 收窄 | 规则 `wps.exe` 不再连带 `wpspdf.exe` / `wpscloudsvr.exe` | 设计 §5.5 口径；待产品确认要不要同族映射表 |
| 2 | 不再有 WPS 套件"同 `\office6\` 目录互认" | 收窄 | 规则 `wps.exe` 不再连带 `office6\et.exe` | 同上 |
| 3 | 带路径规则追加 `<安装目录>\*` | **宽化** | 规则 `D:\Tools\a.exe` 会连带禁用 `D:\Tools\b.exe` | 待产品确认（若不要宽化：只对裸名规则不展开，或只对 WPS 目录生成） |
| 4 | 精确规则先于通配；`?`/`*` 当 glob；规则名按含扩展名整体比较 | **优先级/语法变化** | 表里先加 `C:\Apps\*` 再加 `special.exe` → `C:\Apps\special.exe` 命中精确；规则 `C:\x\a?.exe` 会通配 | 自检 `TestWheelflowPump` 已钉新语义；待产品确认 |

上述 1–4 不影响"全局开关关闭 / 全局开启"这一主路径；受影响的只是少数用户的**按应用例外**边界。

### 8.2 Wave E 验证记录（2026-12-16 实跑；W4 按住拖拽 → W3 手势接线并退役旧实现）

主仓工作分支 `compliance/w0-w1`，基线 `5b9cace`；孵化仓 `InputPlus-Next`（S7 时 `7805fe2`，QA 修订后 `be3f631`）。
Wave E 提交链：`43e4766` S1 → `a0f6428` S2 前置 → `d2e54cf` S2 → `d95049a` S3 → `0e21910` S4 → `8350f61` S5 → `a911e0f` S6 → `349f271` S7 → `3478784` S7 补记 → `7f8a935` **Wave E-QA1**（代码）→ `1bf00ea` QA1 文档 / 账本 → `bdd9619` **QA2 文档**（F-11 / F-12）→ `a59c5eb` **Wave E-QA2 F-13**（Esc 回退钩子不吞键）→ 文档修订（本提交，F-13 记账）。
证据目录：`input-plus-wave-e/evidence/`（全部为实跑输出原文；S7 的 8 份 `gate_wavee_*` 保留，QA 修订另出 `qa_rev_*`，见 8.2.1）。

| 命令 | 结果 | 证据文件 |
| --- | --- | --- |
| `dotnet build src/InputPlus/InputPlus.csproj -c Debug` / `-c Release` / `-c Release -p:IncludeDiagnostics=false` | 三配置均 0 警告 0 错误 | `build_all.txt` |
| 临时 `dotnet publish … -c Release -r win-x64 --self-contained false -p:IncludeDiagnostics=false -o <tmp>`（`InputPlus.exe` 18,485,606 B）+ `python tools/check_symbols.py --dir <tmp>` | `SYMBOL GATE PASSED (files=1 bytes=18485606)` rc=0 —— **Q3 转绿，0 命中** | `gate_wavee_check_symbols.txt` |
| 假 exe 正向（`fake.exe`：31 个退役符号/隐私串/清理词，UTF-16LE） | 17 条 `HIT`，rc=1：\bWg(?:…)\b x14、`WGestures(?:Importer/…/2)` x3、其余各 1 | `gate_wavee_negative.txt` |
| 假 exe 反向（`fake2.exe`：只含 3 个历史键 + 6 条互操作文案） | `SYMBOL GATE PASSED` rc=0（**0 命中**） | `gate_wavee_negative.txt` |
| `grep -c "^[^#]" tools/symbols_allowlist.txt` | 0（白名单仍空表） | `gate_wavee_negative.txt` |
| `python tools/check_dist.py` / `--source-only` | `DIST GUARD PASSED: releases=33 supplements=1 checked=34` / `SOURCE COMPLIANCE GUARD PASSED` | `gate_wavee_check_dist_sbom.txt` |
| `python tools/gen_sbom.py --version 1.9.50 --out <tmp> --strict` | `components=161, with_license=138, allowlisted=23, missing=0` rc=0 | `gate_wavee_check_dist_sbom.txt` |
| 主仓 `--selftest`（Debug，隔离 `INPUTPLUS_DATA`） | S7 时点 `==== 通过 10680 项，失败 0 项，按设计跳过 1 项 ====`（含新节「按住拖拽（W4 契约）」「鼠标手势（W3 契约）」）；**QA 修订后 10683 项**（W4 145 / W3 243，见 8.2.1） | `gate_wavee_selftest.log` |
| `INPUTPLUS_DATA=<tmp> InputPlus.exe --holddrag-config` 落盘报告 vs `docs/golden/holddrag-config.golden.txt` | S7 时点：正文剥 BOM + 临时数据目录换回 `C:\InputPlusData` 后 1584 B **逐字节相同**（`EXACT_MATCH=YES`）；**QA 修订后（F-08 无 BOM）**：不再需要剥 BOM，1616 B、CRLF×33，仅做目录归一即 `EXACT_MATCH=True`（见 8.2.1）。含「总开关 HoldDragEnabled = 」「九宫格演算（窗口 400x300 @ 100,100）」「四向扩张（宽高同时变）」「节流/步进    = 移动 2 / 缩放步进 5%」 | `gate_wavee_holddrag_config.txt` / `qa_rev_holddrag_config.txt` |
| 孵化仓 `dotnet run --project tests/InputPlus.Tests -c Release` | S7 时点 `total=104 passed=104 failed=0`（R2 强制模式 +1 条）；**QA 修订后 `total=105 passed=105 failed=0`**（新增 `W4.blacklist.composite_and_title_semantics`） | `gate_wavee_incubator_tests.txt` / `qa_rev_incubator_tests.txt` |
| 孵化仓 `python tools/gates/g1_residual_terms.py` | `scanned_files=74 hits=0 whitelisted=14` / `G1 PASSED` | `gate_wavee_incubator_tests.txt` |
| 孵化仓 `python tools/sbom/gen_sbom.py --strict` | `projects=5 external=0` rc=0 | `gate_wavee_incubator_tests.txt` |
| Q17 `git log --diff-filter=D --name-only 5b9cace..HEAD` | 36 个被删文件（W4 24 = 21 个 `Modules/HoldDrag/**` + 3 个 `Core/HoldDrag`；W3 8 = `WG/*` 4 + `GestureEngine.cs` + `WGesturesImporter.cs` + `WGesturesPrefs.cs` + `Wg2EdgeTrack.cs`；`UI/Windows/GestureTrail.cs` 1；旧自检 3）；`src/InputPlus/Modules/HoldDrag` 已不存在 | `gate_wavee_misc.txt` |
| Q18 / Q19 / Q21 | 0 行 / 0 行 / 0 行 | `gate_wavee_misc.txt` |
| Q20 `json.load(en-US.json)` + `grep -c "从 WGestures 导入"` | 合法；3 行（键本体 / 已从…导入… / …或从 WGestures 导入现有配置；基线 `5b9cace` 同为 3） | `gate_wavee_misc.txt` |
| Q22 `diff -rq` 三库（主仓 vs 孵化仓，排除 bin/obj） | 只有 3 个 `.csproj` 不同（主仓版含 Version/Product/DebugType 等发布字段）；**全部 `.cs` 逐字节相同** | `gate_wavee_misc.txt` |
| Q23 `git status --porcelain dist/` / `ls -l D:/software/myself/InputPlus.exe` | 空 / 20,378,149 B（2026-12-15 13:09，未动） | `gate_wavee_misc.txt` |
| Q24 `git log origin/main..HEAD` / `git status --porcelain` | S7 时点 16 条本地提交；QA1 代码 + 文档修订后 20 条；**QA2 文档 `bdd9619` + F-13 代码 `a59c5eb` + F-13 文档（本提交）后 23 条**（`origin/main` 仍在 `46d4a59`，未 push、本轮未打 tag）/ 空 | `gate_wavee_misc.txt` / `qa_rev_misc.txt` |

**自检条数口径**：S7 时点 10680（证据跑）与 10682（开发期复跑）差 2；QA 修订后 **10683–10685**（QA 修订证据跑 10683、开发期复跑 10684、QA 复核复跑 10685），波动来自前台焦点相关的环境依赖断言：取词预览 3 条（抢到前台时各记 1 条 PASS，抢不到时合并成 1 条「（环境限制）窗口没抢到前台焦点，跳过取词验证」），以及 `SelfTest.Input.cs:737` 的 `TestCopyChordEndToEnd`（前台被占 / Ctrl+C 没生效时记「环境限制」并通过，可多出 1 条）——与 Wave E 代码无关，同一份代码换个桌面环境就能差 1~2 条。与批次 1 的 10798 条之差，是被删旧 W3/W4 自检断言与新增契约断言（`SelfTest.W4` 145 条 + `SelfTest.W3` 243 条；W4 含 QA1 新增 3 条）相抵后的净值。

### 8.2.1 Wave E QA 修订（`7f8a935` / 孵化仓 `be3f631`）

QA 06 报告 F-01/F-02/F-03（P2）+ F-04…F-10（P3）一次性闭合；`tools/check_symbols.py` 未改、`tools/symbols_allowlist.txt` 仍空表（Q4 复跑 0 行）。证据：`input-plus-wave-e/evidence/qa_rev_*.{txt,log}`（S7 的 8 份旧证据保留）。

| 编号 | 修法（提交内事实） | 复跑结果 | 证据文件 |
| --- | --- | --- | --- |
| F-01（P2） | `InputPlus.HoldDrag/Blacklist.cs`（**两仓同改，逐字节一致**）：`BlacklistRule` 加可选 `ClassPattern`；复合规则左段 = `Pattern` 对 进程名 / 去 `.exe` 的进程名 / 窗口标题 三者 OR，右段 `ClassPattern` 对窗口类名，**两侧同时命中**才拦；空或 `*` 为任意；`IsBlocked` 增 title 重载；`FromIni` 支持 `左\|右`；`DefaultRules` 加 `Volume Control\|Windows.UI.Core.CoreWindow` 复合条（`Default.Count`=6）。`DragController` 的 `PointerDown` / `PointerDownMaximized` / `BeginRestoreDrag` 增可选 `title` 并传入 `ResolveBlocked`；`HoldDragHostAdapter` 传 `window.Title`（拖拽与一次性动作各一处，`WindowSnapshot.Title` 原已存在，未改 Host 库）。`HoldDragConfigProjection.BuildBlacklist` 不再拆 `左\|右`（默认窗口名册 5 行 → 5 条复合规则、`Count`=5，与新库自带 6 条默认互不混；`*` 不丢）。断言：`SelfTest.W4` +3 条（进程\|类名 需同时 / 标题匹配 / 默认名册不整类拦 UWP）、孵化仓 +1 条（`W4.blacklist.composite_and_title_semantics`） | 两仓构建 0/0；`--only=TestW4` 150 PASS；全量自检 10683/10684 通过 0 失败 1 跳过；孵化仓 105/105 | `qa_rev_build_all.txt` `qa_rev_selftest.log` `qa_rev_incubator_tests.txt` |
| F-02（P2） | `HoldDragView.xaml:504` 文案改为「按住触发键双击左键：窗口最大化/还原。双击右键：贴成四分之一屏（四角）。」；GATE §6 新增 `PRODUCT-GAP-05` | `--selftest` 含新文案断言全绿 | 同上 |
| F-03（P2） | 5 处中文文案补英文译文进 `en-US.json`（键名 = 中文原文；删旧 `:504` 键、补 6 条），并同步 `tools/lang/en-US.tsv` 6 行 | `json.loads` 合法，**5636 键**（原 5631）；`grep -c "从 WGestures 导入"` 仍 3 | `qa_rev_misc.txt` |
| F-04（P3） | GATE §6 新增 `DEFERRED: drag-sim`（本波不做；D7 口径：`--drag-e2e` / `--drag-target` 两入口已删） | — | 本文件 §6 |
| F-05（P3） | `HoldDragDocument.Normalize` 的 `TriggerHoldMs` 夹取 5000 → **2000**（与 `DragTuning.Normalize` 一致）；`ResizeRate` 注「仅读写保留，不参与投影（投影取 ZoomFrac）」；`SelfTest.W4` 断言改「长按夹到 2000」 | 自检全绿 | `qa_rev_selftest.log` |
| F-06（P3） | 并入 `PRODUCT-GAP-05`：旧 Shift = 拉满吸附档 / 空格 = 临时关吸附 → 新 Shift = 锁单轴 / Ctrl = 夹光标到工作区；`README.md` 14 处过时描述按新行为改写（`DOC-GAP-README14` 以改写关闭） | `git diff --stat` 14 行 | 本文件 §6 / `README.md` |
| F-07（P3） | `GATE-RULE-W3W4` 行补边界说明：UTF-16LE 侧以「邻字节也是文本」为启发，非文本邻字节里的孤立串可能漏检（3 个 #US 形态反例）；当前 Release 样本以 ASCII 副本兜底仍 0 命中；算法未改 | `SYMBOL GATE PASSED (files=1 bytes=18485606)` rc=0 | `qa_rev_check_symbols.txt` |
| F-08（P3） | `HoldDragConfigCli` 落盘改 `new UTF8Encoding(false)`（无 BOM） | 落盘 1616 B、**bom=False**、CRLF×33；目录归一后与 golden 1584 B `EXACT_MATCH=True`（不再需要剥 BOM） | `qa_rev_holddrag_config.txt` |
| F-09（P3） | 本文件：§1 G3（10683–10684，QA2 校正为 10683–10685）、§1 孵化仓 105、§8.2 表与口径、§7 提交链、§6 行；`README.md` 14 行改写 | — | 本提交 |
| F-10（P3） | `docs/PROVENANCE-LEDGER.csv` 打包行改为 20 文件口径（点名 `Core/Gestures/GestureEngine.cs`） | — | 本提交 |
| F-13（P3，QA2 代码 `a59c5eb`） | `Core/HoldDrag/HoldDragHostAdapter.cs:307`：Esc 分支 `return down;` → **`return false;`**（+1 行注释「取消归取消，键仍透传（回退钩子模式下返回值才生效）」）；按下仍 `EndSession(cancel: true)` 结束拖动，只是不吞这颗键。差异仅在回退钩子模式（`CLP_NATIVE_HOOK=0` 或原生钩子启动失败）可见 —— 此前前台（记事本 / 对话框）只收到孤立 keyup，现收到完整 down/up；与 native 路径、基线 `5b9cace:AltDragSink.cs:731-739` 的 `return false;` 及 `README.md` / 本文件「Esc 立即取消（不吞）」一致。全文复核：`HoldDragHostAdapter` 仅这一处 Esc 分支，其余 `return true` 全是触发键 / 鼠标键（`SwallowTrigger`）与一次性动作。`SelfTest.W4` 无 Esc 断言、适配层无测试缝（private `OnKeyHook` 直连 `WH_KEYBOARD_LL`），故不加断言 | 主仓 Debug / Release / Release `-p:IncludeDiagnostics=false` 均 0 警告 0 错误；`--selftest` `==== 通过 10685 项，失败 0 项，按设计跳过 1 项 ====`（总数不变）；未重跑 publish / `check_symbols.py`（未增删字符串或类型）；孵化仓未动 | `qa2_rev_f13_build_selftest.txt` `qa2_rev_f13_selftest.log` |

| 复跑命令 | 结果 | 证据文件 |
| --- | --- | --- |
| 主仓三配置 + 三库 Release + 孵化仓 build | 全部 0 警告 0 错误 | `qa_rev_build_all.txt` |
| 临时 publish + `check_symbols.py` | `SYMBOL GATE PASSED (files=1 bytes=18485606)` rc=0 | `qa_rev_check_symbols.txt` |
| 假 exe 正向 / 反向（31 串 / 3 键 + 6 文案） | 17 条 HIT rc=1 / `PASSED (files=1 bytes=490)` rc=0 | `qa_rev_negative.txt` |
| `check_dist.py` / `--source-only` / `gen_sbom.py --strict` | `DIST GUARD PASSED: releases=33 supplements=1 checked=34` / `SOURCE COMPLIANCE GUARD PASSED` / `components=161, with_license=138, allowlisted=23, missing=0`（`--out` 写临时目录后删，工作区干净） | `qa_rev_check_dist_sbom.txt` |
| 主仓 `--selftest`（Debug，隔离 `INPUTPLUS_DATA`） | `==== 通过 10683 项，失败 0 项，按设计跳过 1 项 ====`（W4 145 / W3 243；开发期复跑 10684、QA 复核复跑 10685） | `qa_rev_selftest.log` |
| `--holddrag-config` 落盘 vs golden | 无 BOM、1616 B、目录归一后逐字节相同 | `qa_rev_holddrag_config.txt` |
| 孵化仓测试 / g1 / sbom / stage_host + w5 | `total=105 passed=105 failed=0` / `hits=0 G1 PASSED` / `projects=5 external=0` / `W5 guard passed: files=5 components=5 external=0` | `qa_rev_incubator_tests.txt` |
| F-13 复跑：主仓三配置构建 + 主仓 `--selftest`（Debug，隔离 `INPUTPLUS_DATA`） | 三配置均 0 警告 0 错误；`==== 通过 10685 项，失败 0 项，按设计跳过 1 项 ====`；`git diff 1bf00ea..` 仅 `HoldDragHostAdapter.cs` | `qa2_rev_f13_build_selftest.txt` `qa2_rev_f13_selftest.log` |
| Q17/Q18/Q19/Q20/Q21/Q22/Q23/Q24 | 删除 36 文件 / 0 / 0（仅留 Q19 允许的 `WGestures2` 目录名 1 处）/ `json.load` 5636 键 + 3 行 / 0 / 三库仅 csproj 差 / `dist/` 与外部 exe 未动 / 20 条本地提交、工作区空、未 push | `qa_rev_misc.txt` |

**QA2 文档小修（`bdd9619`）**：F-11 `README.md` 旧引擎自述残留清零（`:15` 状态块、`:57/:888` 去旧内核来源名、`:897` 中键默认、`:904` 节流 / 步进口径、`:916` 跟手程度改 8 ms 合并窗口 + 同步枚举邻居、`:918` 临时键改 Shift 锁单轴 / Ctrl 夹光标且不再吞空格、`:920` 窗口例外复合语义 + `Snaplist`、`:936` 截图说明、`:950` 界面页表、`:1309` 第三方署名行去旧名；`grep -nE "AltDrag|hooks\.c|抽帧率" README.md` = 0）；F-12 本文件 §1 G3 与 §8.2 口径段的自检区间改 **10683–10685**（补 `SelfTest.Input.cs:737 TestCopyChordEndToEnd` 的前台焦点依赖）。纯文档，未动代码 / 语言包 / 外部产物。

**QA2 代码小修 F-13（`a59c5eb`，本提交记入文档）**：`HoldDragHostAdapter.cs:307` 拖动中 Esc 的钩子回调由 `return down;` 改 `return false;` —— 取消照做（`EndSession(cancel: true)`），但不再吞键；只在回退钩子模式（`CLP_NATIVE_HOOK=0` 或原生钩子启动失败）生效，修前前台只收到孤立 keyup，修后与 native 路径 / 基线 `5b9cace:AltDragSink.cs:731-739` / `README.md` 与本文档「Esc 立即取消（不吞）」一致。`SelfTest.W4` 无 Esc 断言且适配层无注入缝（private `OnKeyHook` 直连 `WH_KEYBOARD_LL`），未新增断言，自检总数不变（复跑 10685 / 0 失败 / 1 跳过）。最终本地提交 23 条（`origin/main` 仍 `46d4a59`，未 push、未新 tag，tag 数 308）。
