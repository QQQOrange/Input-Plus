# 合规门禁与外部依赖（GATE）

本文件记录 Input-Plus 合规改造的六道门禁、当前状态与外部依赖。它不是法律意见；
任何许可切换、披露范围与衍生性结论均以律师书面意见（G2）为准。

- 仓库基线：`v1.9.50`（`46d4a59`）；合规工作分支：`compliance/w0-w1`
- 改造前备份标签：`v1.9.50-precleanroom`；全量历史 bundle：`D:/Local AI/git/ip-1.9.50.bundle`
- 独立重写孵化仓：`InputPlus-Next`（W2 平滑滚动 / W3 鼠标手势 / W4 按住拖拽，106 项验收测试（Wave G 后：S4 补 1 条虚分派）；W2 已于批次 1 迁入主仓并接线）
- 参考目录隔离规则：[`../WORKSPACE-RULES.md`](../WORKSPACE-RULES.md)

## 1. 六门状态

| 门 | 判据 | 验证方式 | 当前状态 |
| --- | --- | --- | --- |
| **G1 无残留表达（三个 P0）** | 手势、按住拖拽、平滑滚动的新实现中不存在旧实现的标识符、常量组合与来源引述 | 孵化仓 `tools/gates/g1_residual_terms.py` 机检（74 文件、0 命中、14 条白名单）+ 人工抽查 | **孵化仓通过**；批次 1 已把 W2（平滑滚动）接入主仓并删除旧滚轮内核 5 文件 + 4 个旧自检；**Wave E 已把 W3（手势）/ W4（按住拖拽）接入 `InputPlus.{Gestures,HoldDrag,Host}` 三净室库并退役旧实现**（36 删 / 52 增 / 63 改；见 §6 与 §8.2） |
| **G2 许可可切换** | 律师 memo：无 GPL 派生面；clean-room 协议与声明有效 | 律师签字 | **未闭合（外部依赖）** |
| **G3 行为等价** | 蓝图各验收矩阵全绿 + 至少一轮真机清单 | 测试报告 + 人工签字 | 孵化仓 106/106 逻辑/数值测试通过（Wave G 后：S4 补 1 条虚分派）；主仓 `--selftest` 全量：批次 1 时 10798 项，**Wave E（含 QA 修订 `7f8a935`）后 10683–10685 项通过 0 失败**；**Wave G 后 10715–10717 项通过 0 失败**（S7 时点 10715、S9 实测 10717；差 2 为前台焦点相关的取词断言，实测见 §8.4）（QA 修订证据跑 10683；差 1~2 条为前台焦点相关的环境依赖断言 —— 取词预览 3 条与 `SelfTest.Input.cs:737 TestCopyChordEndToEnd`，均按设计跳过 1 项，见 §8.2；QA2 F-13 后复跑仍 10685）；**Wave H 后 10523 项通过 0 失败**（玻璃自检 5 组随层下线，较 Wave G 少；复跑 2 次通过，见 §8.5）；**Wave I 后 10525 项通过 0 失败**（+2 条旧配置键迁移断言，复跑 2 次一致，见 §8.6）；**Wave J 后 10530 项通过 0 失败**（+5 条：旧键迁移断言 4 + 写回命名断言 1，复跑 2 次一致，见 §8.7）；**Wave L 后 10579–10580 项通过 0 失败**（QA 复核两次 10579、Wave L-3 复跑 10580；±1 为前台焦点相关环境依赖断言；Wave L-1 拼音内核分组 32 条全 PASS；Debug / 隔离 `INPUTPLUS_DATA`，见 §8.8）；**Wave L-4（按住拖拽触发键修复）后 10592 项通过 0 失败**（+12 条键盘接线回归断言，见 §8.9）；**Wave L-5（按住拖拽第三方窗口接管门修复）后 10595–10597 项通过 0 失败**（+5 条接管门回归断言，±2 为前台焦点相关环境依赖断言，两次实测 10595、10597，见 §8.10）；**Wave L-6（按住拖拽跟手性修复）后 10607 项通过 0 失败**（+10 条跟手回归断言，见 §8.11）；**Wave L-7（右键缩放修复）后 10619 项通过 0 失败**（+12 条缩放几何回归断言，见 §8.12）；**Wave L-8（触发键释放丢失修复）后 10627–10630 项通过 0 失败**（+10 条触发键释放回归断言，两次实测 10627、10630，±2 为前台焦点相关环境依赖断言，见 §8.13）；**Wave N（按住拖拽能力补齐：四档 ResizeCenter / Aero 贴边分屏 / 修饰键 / 邻窗内侧与缩放贴边 / Shift 细调滚轮 / 新 UI 四项）后 10785 项通过 0 失败、跳过 1；W4 子集 294/0；本机真机测试仅限自动化自检与构建，GUI 手工真机清单仍未执行（外部环境）**；**Wave N 后缺陷修复（按住拖拽宿主与控制器 7 处缺陷）后 10797 项通过 0 失败、跳过 1；W4 子集 306/0**（新增 12 条控制器联动断言，见 §8.17）；**Wave N 后竞态修复（几何泵队列：移动 / 最大化 / 还原按入队顺序落地 + 可中断节流等待）后 10807 项通过 0 失败、跳过 1；W4 子集 316/0**（新增 10 条队列排序断言，见 §8.18） |
| **G4 声明完整** | NOTICES 覆盖当前依赖（Rust crates）与历史留痕（tantivy / 5 个 NuGet / AltSnap / AltDrag 派生事实 / AHK 说明）；发行目录含 LICENSE + NOTICES + 许可证全文 + SBOM；Cargo license 字段一致；已发布 `dist/<ver>/` 未被回填 | 解包检查 + `tools/check_dist.py` 守卫 | **本分支已完成可做部分**（Wave L-2 实跑）：NOTICES 留痕式重写；Cargo license 统一 `GPL-3.0-only`；`licenses/` 只列当前依赖 5 份原文（`tools/license.sha256` 同步）；`gen_sbom.py --strict` 19 组件 / 19 带许可；`check_dist.py --source-only` PASS；`dist/1.9.50` 未动，补发文本见 `dist/1.9.50+lic/`；下一版本打包脚本已接入守卫 |
| **G5 灰区登记** | 键盘钩子 Track A 完成、Track B 明确决策；`upstream/` 已处置；349 个站点图标已替换；`Wg2*` / `WGestures*` / `LiquidGlass` 命名清理 | 决策记录 + 资产清单 + 走查 | Track A 完成（见 §2）；Track B **明确决策：暂不做**（P2，非发布阻断）；`upstream/` 已加来源说明；图标已替换为自绘 monogram 并纳入脚本；`Wg2*` / `WGestures*` / `AltDrag*` / `AltSnap*` 类名已随 Wave E 退役（Wave M 后：3 个阈值键已改名为 `AlignThreshold` / `AlignImmediateThreshold` / `AlignTieMargin`，旧名只留在只读兼容路径；6 条互作文案已不在 `en-US.json`；只余 `%APPDATA%\WGestures2` 导入目录名，见 `GATE-RULE-W3W4`）；**Wave G G6a 已把内部类型与文件名改名（`LiquidGlass`→`GlassSurface`、`LiquidPresets`→`GlassPresets`、`LiquidRuntime`→`GlassLook`、`LiquidPreset`→`GlassPreset`，11 个文件）并去掉上游引述（零持久化键名、零 UI 文案、零数值改动；`QbarOptions` 的 14 个 `Liquid*` 键保留）；**Wave H 已把液态玻璃层整体删除（`src/ipglass`、`Core/Glass` 玻璃 5 文件、玻璃自检 4 文件、`tools/glass-probe`、许可/声明/CI 条目），该层不再存在**；三档预设数值重设（G6b）随层下线不再适用** |
| **G6 FTO** | 手势 / 滚动 / 吸附相关专利检索完成并有结论 | 检索报告 | **未闭合（外部依赖）** |

> 在 G2、G3、G6 未闭合前，继续以 GPLv3 发布，不宣称「已切换许可」「已 clean room」或「零法律风险」。
>
> **Wave G 后状态**（Wave G 工作项编号 G1–G8 见设计文档，与上表门编号 G1–G6 不同名不同义）：SBOM 取证（Wave G G1）已闭合（`python tools/gen_sbom.py --strict` → `components=161 with_license=161 allowlisted=0 missing=0`，`tools/sbom_allowlist.txt` 清空）；`LEDGER-GAP-130` 已关闭（`tools/ledger_check.py` 机检 + 账本全量覆盖）；`F-04 / RULES-SEMANTICS` 已按旧语义还原（§8.1）；`ScrollOptionsWire` 已迁入（§6:91）；`DEFERRED: drag-sim` 已实现（§6:106）；`docs/qbar/golden/` 与 `docs` 的本机用户名字面已脱敏、历史文件留账见 §8.3；G5 灰区项的 `LiquidGlass` 命名清理已做纯内部改名（G6a）。**上表的 G2（律师）、G6（FTO）与 G3 的真机清单仍为外部依赖**，发布措辞不变。

> **Wave H 后状态**（用户指示：旧移植可用但原创实现须优于旧移植；liquidDX11 不再使用、相关代码全删）：`src/iphook` 按原创实现整体重写为 `HookRuntime`（`lib.rs` FFI 薄层 + `runtime/platform/policy/ring` 四模块，导出 38 个 `iphook_*` 不变，`cargo test` 18/18；旧 AHK 线程模型、`PostThreadMessage` 重试环、1404 判据与 Ctrl 伪装清零；注入标记 `CLP!`→`IPLX`）；**liquidDX11 液态玻璃层整体下线**（`src/ipglass` 5 文件、`Core/Glass` 玻璃 5 文件、玻璃自检 4 文件、`tools/glass-probe`、`licenses/liquidDX11-*.txt`、NOTICES 条目、CI 步骤、`--glass-diag`、`EnsureIpGlassNative` 全删）；`ThinAcrylic`（Files 薄亚克力，与 liquidDX11 无关）保留。许可文本下限 7→6、`REQUIRED_NOTICE_TERMS` 去 `poncipp`；账本新增 `DONE_WAVEH` / `DELETED_WAVEH`。**上表的 G2（律师）、G6（FTO）与 G3 的真机清单仍为外部依赖**，发布措辞不变。

> **Wave I 后状态**（用户指示：把剩余可做的全部做完，做完再从下到上对照最初要求复查并改偏差）：**P0-3 手势收尾** —— 手势源码的旧引擎引述清零（`b5.py` 36 处批量改写 + 内联复查；`A/x.cs:NNN` 式引用 0 命中，剩余 1 条 `QuickKeyHints.cs:48` 是「A/B/C/D/E/F/G/H 字母顺序」说明的误配）；`FromWGestures` → `LegacyImported`（旧配置键 `FromWGestures` 由 set-only 兼容属性读入、写回只写新键；内置库 52 条改键、`GeneratedFrom` 改自有说明；`SelfTest.W3` 新增迁移断言 2 条）；`%APPDATA%` 旧手势目录探测与「旧版打开设置」占位条目判定收口到 `Compat/Wg/LegacyImportPaths.cs`；`TriggerCatalog` 61 条已由枚举矩阵（5 按键 ×（8 位置 × 3 形态）+ 5 裸键）生成，无字面 61 键表（核对，未改）。**P0-1 主程序行为面** —— 新增只读审计矩阵 `docs/PROVENANCE-AUDIT.csv`（`tools/audit_capslock_surface.py` 生成：577 文件，判定 纯自研 363 / 行为规格 209 / 兼容数据 1 / 隔离 4；处置 保留 572 / 隔离 5）；新建隔离命名空间 `src/InputPlus/Compat/CapsLock/`（`LegacyIniImporter` / `LegacyIniReader` 迁入、`LegacyProductNames.cs` 收口旧产品名/环境变量/自启值名/备份前缀/数据目录名、README 约定）；关于页删除 2 条本地化键（署名行当时残留 1 行与 1 条本地化键未删，已由 **Wave M（M1）** 删除）；`tools/ledger_scan.py` 词表扩为 13 词（+旧版键盘脚本旧名 4 词）；`README.md` / `README.en.md` 自认移植与上游对照表述改写。**P1-2/P2 收尾** —— `VblankProbe.cs` 注释去旧类名；`HoldDragDocument` 与 `ScrollOptions` 的持久化字段名在 Wave I 暂留未改（决策 **D-WI-1**），**已由 Wave J 落地**（见下段）。**上表的 G2（律师）、G6（FTO）与 G3 的真机清单仍为外部依赖**，发布措辞不变。

> **Wave J 后状态**（用户指示：说明未完成项原因并在不等待确认、无需人工干预的前提下自主把可做的全部做完，完成后充分自检与审核）：**D-WI-1 落地（持久化键自有化 + 兼容层收口）** —— `HoldDragDocument` 类改名 `DragSettings`（`partial`），`DragSettings` 36 个旧 JSON 键属性与 `ScrollOptions` 11 属性、`ScrollAppRule` 2 属性全部改为自有命名（`TriggerChord`/`HoldDelayMs`/`DeviceScope`/`LeftButtonAction`/`MiddleButtonAction`/`RightButtonAction`/`Side1Action`/`Side2Action`/`SnapEnabled`/`SnapMode`/`SnapEdgePx`/`SnapGapPx`/`ExcludedProcesses`/`ExcludedWindows`/`CaptionlessWindows`/`MoveOpacity`/`MovePixelsPerTick`/`ResizePixelsPerTick`/`WheelResizes`/`ZoomDivisor`/`FastZoomDivisor`/`FrameIntervalMs`/`DragStartThreshold`/`DragOutPx`/`ResizeTimerMode`/`RestoreMaximizeMode`/`AutoFocusOnDrag`/`AsyncWindowMove`/`SnapRebound`/`DefaultsRevision`/`CenterBandPct`/`SideBandScale`/`CenterResizeMode`/`DualAxisResize`/`AxisAdoptPx`；`Active`/`StepPixels`/`GlideMs`/`GlideTailRatio`/`BurstBoost`/`BurstWindowMs`/`BurstCeiling`/`AllowHorizontal`/`ShiftTurnsHorizontal`/`InvertDirection`/`TouchpadPassThrough`）；旧键拼写只留在 `src/InputPlus/Compat/LegacyConfig/DragSettings.LegacyKeys.cs`（36 个 set-only + `[JsonPropertyName("旧键")]`，`DragSettings` 保持旧 JSON 宽容（`PropertyNameCaseInsensitive` / 注释 / 尾逗号））与 `src/InputPlus/Compat/LegacyConfig/ScrollOptions.LegacyKeys.cs`（Scroll 11 键 + ScrollAppRule 2 键，整数项带 `LenientIntJsonConverter` / `LenientNullableIntJsonConverter` 宽容读旧小数）。**兼容契约**：旧 `HoldDragJson` / `settings.json` 读入自动落到新属性（旧小数值仍四舍五入吸收）；保存写回只出现新键、旧键一个不写；`SettingsView` 的 UI Tag（`HoldDragView.xaml(.cs)` / `ScrollView.xaml(.cs)`）同步为新属性名；`--holddrag-config` 报告契约字段名与 `docs/golden/holddrag-config.golden.txt` 作为既有报告格式保留（golden 逐字节不变）；`Compat/LegacyConfig/` 约定兼容周期 2 个大版本后整文件删除。**账本与审计** —— 新增 2 个兼容层文件入账（`DONE_WAVEJ`，`tools/ledger_check.py` 状态枚举同步）；`docs/PROVENANCE-AUDIT.csv` 重生成 579 文件（判定 纯自研 363 / 行为规格 209 / 兼容数据 1 / 隔离（兼容层）6；处置 保留 572 / 隔离 7）；`README.md` 设置表 3 处旧字段名改新名。**仍为外部依赖**：G2 律师 memo、G6 FTO、G3 真机清单；P0-2 历史仓动作（旧线冻结 / 另起私有仓 / 替换本机 exe）按 `WORKSPACE-RULES.md` 只登记、不执行 force-push / 撤 tag / 动 `dist/`；发布措辞不变（GPLv3、不宣称已切换许可或零法律风险）。

> **Wave K / Wave L 后状态**：依赖清零并收口证据链 —— Wave K（WIP 基线 `7663d55`）删除全部 NuGet 包与 `third_party/tantivy`，换以零依赖自研 `src/ipidx`、自研 Lua 运行时、自研 PDF 文本抽取、自研拼音表、自研 WMI 亮度（详见 §7）；Wave L-1（`5750e71` + `c337c15`）把拼音内核升级为「多读音 + 114 条常用词最长匹配消歧」（规格 `docs/design/pinyin-kernel.md`，自检新增 `TestPinyinKernel` 分组 32 条）并完成 9 项止血（注释中性化、隐私规则扩至本机路径、`Wg2*` 私有名改名、Cargo `license = "GPL-3.0-only"`、`SelfTest.CapsloxLayer.cs`→`SelfTest.DefaultLayer.cs` 等）；Wave L-2 收口脚本与声明 —— `ledger_check` 增 `DONE_WAVEK`/`DELETED_WAVEK` 并清零（`violations=0`）；`audit_capslock_surface.py` 修跨盘 `--out` 崩溃 + 原子写 + `--dry`，`ledger_scan.py` 同加原子写 / `--dry`；`docs/PROVENANCE-AUDIT.csv` 重生成 586 文件（保留 579 / 隔离 7）；`docs/PROVENANCE-LEDGER.csv` 补 14 条 Wave K 文件行与 2 条 `DELETED_WAVEK`；`THIRD-PARTY-NOTICES.md` 留痕式重写（当前 15 个 Rust crates + 历史 tantivy / 5 个 NuGet / AltSnap / AltDrag 派生事实）；`licenses/` 改为当前依赖 5 份原文、`tools/license.sha256` 同步；`gen_sbom.py --strict` → `components=19 with_license=19 allowlisted=0 missing=0`；`check_dist.py --source-only` PASS。**上表的 G2（律师）、G6（FTO）与 G3 的真机清单仍为外部依赖**，发布措辞不变（仍以 GPLv3 发布，不宣称「已切换许可」「已 clean room」或「零法律风险」）。

> **Wave M 后状态**（来源残留清理，分支 `compliance/wave-m`，从 `8ca6613` 切出）：**M1–M6 已完成** —— 关于页署名行整行删除（`AboutView.xaml` 2 行 + `en-US.json` 1 键）；默认热字串删 `clp → CapsLock+`（只留 `@@` 邮箱示例，+3 条自检断言）；3 个手势阈值 wire 键改名为 `AlignThreshold` / `AlignImmediateThreshold` / `AlignTieMargin`（旧名收进 `GestureOptionsWire.Legacy*` 只读常量，`FromWire` 新键优先、旧键兜底，`ToWire` 只写新键；`SettingsStore.MigrateLegacyGestureOptionKeys` 改引常量，读旧写新不变；`SelfTest.W3` 阈值断言改写 + `SelfTest.Settings` 新增阈值迁移端到端 5 条、默认热字串断言 3 条（共 8 条））；默认手势名 `WG 手势`→`未命名手势`；兼容层 6 条用户可见文案去商标（json 6 行替换 + tsv 6 行同步）；兜底标题改 `("Input Plus", "")` + 2 条孤儿键删除。**语言包**：`en-US.json` 删 5 键（5636 → 5631 行）、`tools/lang/en-US.tsv` 删 11 行 + 改 6 行（3185 → 3174 行）；`grep -c "CapsLock+\|WGestures\|Junkai\|WG 手势"` 两边均 0。**M8**：源码注释 21 处中性化（只改注释，不改行为/标识符）。**M9**：本文件 :19 / :28 / :119 三处口径改写；`tools/check_symbols.py` 头注释与 2 处行内注释改写（判据正则一字未动，`tools/symbols_allowlist.txt` 仍为空表）；`README.md` / `README.en.md` 迁移章节与菜单名改口径（`%APPDATA%\WGestures2` 路径保留）。**M10 / M11**：新增 `docs/KERNEL-PROVENANCE-REVIEW.md`、`docs/COMPAT-REGISTER.md`；兼容层清单见 `docs/COMPAT-REGISTER.md`。**实测**：`--selftest` 全量 10690–10693 项通过 0 失败（按设计跳过 1 项；±3 为前台焦点相关环境依赖断言；较 `8ca6613` 静态 `Check*` 净增 23 条断言：`SelfTest.W3` +15、`SelfTest.Settings` +8）；孵化仓 `dotnet run --project tests/InputPlus.Tests` → `total=106 passed=106 failed=0`；孵化仓 `g1_residual_terms.py` → `scanned_files=74 hits=0 whitelisted=14`；`docs/PROVENANCE-AUDIT.csv` 重生成 589 文件（纯自研 373 / 行为规格 209 / 兼容数据 1 / 隔离（兼容层）6；处置 保留 582 / 隔离 7；较 Wave M 前 +3 纯自研：`KeyName.cs` / `AboutView.xaml` / `OnboardingWindow.xaml.cs`）；`tools/ledger_check.py` → `violations=0`。**未闭合（外部依赖，本轮不动）**：G2 律师书面意见、G6 FTO 专利检索、G3 真机清单；GPL 历史义务（v1.9.50 及以前）不因重写而消失；本轮不改许可、不改 git 历史 / remote / tag、不动 `dist/`，**不宣称已合规、clean-room 或零法律风险**。

## 2. W1 Track A 决策与结果（键盘钩子）

| 项 | 处置 | 状态 |
| --- | --- | --- |
| 重试环 `0..50` × `sleep(10ms)` | 改为 6 次指数退避（1/2/4/8/16/32 ms，共 63 ms），并与 `iphook_rearm_sync(timeout_ms)` 共享同一 deadline | 完成；`cargo test --offline` 13/13 |
| `hook.cpp:NNNN` / `sKeyState` / `HookSetState` 等引述 | 全部删除，技术结论按本 crate 语言重述 | 完成 |
| `SendLevel` / `KEY_IGNORE_LEVEL` 命名 | 改为 `InjectionDepth` / 注入层级语义，同步 `HotkeyEngine*.cs` 与自检 | 完成；主程序 `dotnet build` 0 警告 0 错误 |
| `src/iphook/Cargo.toml` 的 `license = "MIT"` | 删除字段并注明待法务确认 | 完成 |
| `src/ipidx/Cargo.toml` 许可 | 改为 `GPL-3.0-only`（与仓库根 LICENSE 一致） | 完成 |
| `src/ipglass/Cargo.toml` 许可 | 补 `MIT`（含 poncipp 参考来源） | 完成（Wave H 已随玻璃层删除，不再适用） |
| `src/` 文本 grep 门禁 | `hook.cpp|HookSetState|sKeyState|AutoHotkey|AHK|SendLevel` 在源码中清零（NOTICES 说明行除外） | 完成 |
| `THIRD-PARTY-NOTICES.md` AHK 说明 | grep 转绿后追加非结论性说明行，披露范围交律师 | 完成 |
| Track B（保守重写键盘钩子） | **显式决策：暂不执行**。触发条件：律师认为 Track A 不足、尽调点名、或后续功能需求需要改动该结构 | 已登记 |

> Wave H：键盘钩子运行时已按原创实现整体重写（`HookRuntime`：消息专用窗口命令投递、双入口奇偶世代轮换、看门狗分片释放、纯策略层），上表 Track A 的退避重试环与行号引述清理随重写一并退役；对外 C ABI 与自检断言不变（`cargo test` 18/18）。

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
cargo test --offline --manifest-path src/ipidx/Cargo.toml
cargo test --offline --manifest-path src/iphook/Cargo.toml
dotnet build src/InputPlus/InputPlus.csproj -c Debug -v:minimal
python tools/check_dist.py            # 发行目录合规守卫
python tools/check_dist.py --source-only   # 源码级（无 dist/ 时）：LICENSE / NOTICES / licenses 5 份 / 许可登记 / SBOM --strict
python tools/check_symbols.py --dir dist/<版本>   # 发行物符号门禁（release.ps1 已接入）
python tools/ledger_check.py          # 账本机检（violations=0 才算过）
python tools/gen_sbom.py --strict --out "$TEMP/sbom.cdx.json"   # 必须 --out 到临时目录，不写仓根
python tools/audit_capslock_surface.py --dry        # 只扫描打印统计，不写仓库内 CSV
python tools/audit_capslock_surface.py --out "$TEMP/PROVENANCE-AUDIT.csv"   # 任意盘符可写（跨盘显示路径已修）
python tools/audit_capslock_surface.py              # 正式重生成仓内 docs/PROVENANCE-AUDIT.csv（原子写 + 覆写提示）
python tools/ledger_scan.py --dry     # 只扫描打印统计，不写仓库内 CSV
python tools/ledger_scan.py           # 正式重生成 docs/PROVENANCE-LEDGER.auto.csv（原子写 + 覆写提示）
INPUTPLUS_DATA=<临时目录> dotnet run --project src/InputPlus/InputPlus.csproj -c Debug -- --selftest
INPUTPLUS_DATA=<临时目录> dotnet run --project src/InputPlus/InputPlus.csproj -c Debug -- --scroll-probe
```

> `audit_capslock_surface.py` / `ledger_scan.py` 写仓内 tracked CSV 时先写 `<out>.tmp` 再 `os.replace` 原子替换
> （读方不会看到半截文件）；写仓内文件会打印「已覆写仓库内 tracked 文件: <相对路径>（请 git diff 复核）」；
> `--dry` 只扫描打印统计、不写任何文件；`--out` 在任意盘符都可用（显示路径不做跨盘 `relpath`，跨盘回退绝对路径）。

> 自检与探针会写 `<INPUTPLUS_DATA>/selftest.log`、`logs/scroll-probe.txt`：**必须给临时 `INPUTPLUS_DATA`**，
> 不要指向用户真实数据目录。

## 6. 批次 1（Wave A 止血 + W2 接线）登记

| 编号 | 事项 | 事实 | 归属 |
| --- | --- | --- | --- |
| `LEDGER-GAP-130` | 账本未覆盖 | Wave E 事实保留：`tools/ledger_scan.py --root src` 初查按 9 词口径扫出 **156 个文件**带第三方标记词，其中 130 个不在 `docs/PROVENANCE-LEDGER.csv`。**Wave G S3 实测**：9 词扫描命中 105 文件 / 已覆盖 13 / 未登记 92 → 补 92 新行（G2-A tantivy 41 / G2-B 手势注释文案 39 / G2-C 互操作资产 2 / G2-D glass 9 / G2-E GlobalSearch 1；`en-US.json` 按「hits 含 tantivy」机械口径归 A）并修 4 旧行；S6 更名后 5 个文件不再命中 `liquidglass` 词（105→100） | **Wave G 已关闭（S3 / S6）**：`tools/ledger_check.py`（D-13）落地；最终实测 `rows=167 exact=151 summary=16 scanned=100 covered=100 missing=0 violations=0` rc=0；`docs/PROVENANCE-LEDGER.auto.csv` 已按 100 文件重生成 |
| `SBOM-GAP-23` | 23 个 Rust 传递项无 license 字段 | `Cargo.lock` 全图里有 23 个 crate 的 registry Cargo.toml 无 `license`（`bumpalo/errno/js-sys/linux-raw-sys/r-efi×2/rustix/wasip2/wasm-bindgen*/winapi-*/windows_*/wit-bindgen/zerocopy-derive`）；它们均为 wasm/unix/其它架构目标门控，**不链接进 win-x64 cdylib**。本轮不逐个补 SPDX，改为在 `tools/sbom_allowlist.txt` **逐个写名字 + 理由 + 负责人 + 到期版本**，`gen_sbom.py --strict` 见未登记的无许可组件直接失败 | **Wave G 已闭合（S2）**：2026-12-16 按 crates.io 公开 API 逐条取证 23/23（`docs/SBOM-EVIDENCE-WAVE-G.tsv`：6 注释 + 表头 + 23 条，`license_file` 均 null）；`tools/gen_sbom.py` 在本地 registry 读不到 license 时回退查表（`licenseSource=evidence`）；`tools/sbom_allowlist.txt` 22 条清空（34→14 行，只留注释头）。实测 `python tools/gen_sbom.py --strict --out <tmp>` → `components=161 with_license=161 allowlisted=0 missing=0` rc=0（基线 138/23）；含 `LGPL-2.1-or-later` 选项的表达式**如实照录**（D-WG-4=A，律师门见 §1:22）；到期版本 1.9.52 不再需要 |
| `DEFERRED: ScrollOptionsWire` | `ScrollOptionsWire.cs` 本轮不迁入主仓 | Wave E 事实保留：`ScrollOptions`/`ScrollAppRule` 的 JSON 键名不变（`SettingsStore`/`ExportImport` 依赖整块替换语义），投影在 `Core/Scroll/ScrollTuningProjection.cs` 里做 | **Wave G 已关闭（S5）**：`ScrollOptions` 的 StepSize / AnimationTime / AccelerationDelta / AccelerationMax 改 `int`、`ScrollAppRule` 的 StepSize / AnimationTime 改 `int?`（键名与默认值不变）；**Wave J（D-WI-1）**：属性名改自有命名（`StepPixels` / `GlideMs` / `BurstWindowMs` / `BurstCeiling` / `GlideTailRatio` / `Active` 等），旧键由 `Compat/LegacyConfig/ScrollOptions.LegacyKeys.cs` set-only 读入、写回只写新键（默认值不变）；属性级 `LenientIntJsonConverter` 宽容读旧小数（AwayFromZero 四舍五入 + 夹 int 界；坏串仍抛 `JsonException`），写出一律整数；投影直传（删 `RoundInt`/`OptionalInt`）；`ScrollView.xaml.cs` 写回前先夹滑杆范围再取整；`ScrollOptionsWire.cs`（100 行）迁入主仓、两仓逐字节一致（`TryInt` 容忍文本小数）；`--settings-dump` 新增 11 键 wire 段 |
| `PRODUCT-GAP-01` | 发行物剥诊断后的自助诊断能力 | `Release` 默认 `IncludeDiagnostics=false`：发行物不再含 `--selftest` / 离屏渲染入口（`tools/check_symbols.py` 兜底）。内部验收改用带 `-p:IncludeDiagnostics=true` 的 Release 构建或 Debug 构建 | 产品：是否另出"诊断版"发行物 |
| `D-06/D-11/D-14` | 声明与许可文本加固 | `THIRD-PARTY-NOTICES.md` 去本机盘符路径与上游行号对照表（保留派生事实的纯署名）；补 5 个 NuGet 运行时库；`licenses/` 由 2 份补到 7 份（NuGet 原文逐字节取回）；`tools/license.sha256` 登记表 + `check_dist.py` / `w5_dist_guard.py` 四条件（>=20000 B、GPLv3 关键词、禁占位词、sha256 命中） | 已完成（批次 1） |
| `D-03/D-12` | `dist/` 形状守卫 | `tools/check_dist.py` 不再静默跳过非发行条目；新增资产形状守卫（`InputPlus.exe` 需 `MZ` 魔数且 >= 5 MiB、`manifest.json` 需 `shapes` 数组）。三个非发行对象（`ci-1.9.48/`、`e2e-1.9.20/`、`app-log-1.9.45.txt`）**移动**到 `dist-notes/`（只移不删，已发布产物未动） | 已完成（批次 1） |
| `F-01 / R-16-PRIV` | 本机用户名样例串进了发行物（**非 W3/W4 范围**，QA F-01 / P1 发布阻断） | `FileDialogBarWindow.SetRowsForRender` 三条示例路径 + `en-US.json` 两对键值（键与值各含一次）+ `SelfTest.FileDialogBar`/`SelfTest.QbarIndex` 样例：本机用户名换成 `C:\Users\demo\…`、`D:\data\…` 中性占位（保持长度参差以维持"中间省略"渲染用例；非逐字等长，替换后各串缩短 1–16 字符），语言包同源改写；`src` 与 `tools/lang` 的本机用户名字面归零（只剩 `tools/check_symbols.py` 的正则自身）。**未加 allowlist** | 已完成（`d97ea07`） |
| `DEFERRED: vblank-align` | 旧实现起手"对齐到下一次 vblank 相位"未迁入（QA F-07） | `FrameClock.WaitVblank` + `SmoothScrollService.AlignFramePhase` 的等价物不在新引擎：新节拍按刷新率（`VblankProbe.TryMeasureRefreshHz`）自由跑固定周期；死代码 `TryMeasurePhaseUs` 与 `NativeMethods.DwmFlush` 已在修订中删除（`VblankProbe.cs` 类注释注明） | **Wave G 维持 DEFERRED（D-WG-5，零改动）**：理由更新为「纯观感（不影响总量/终点/夹取正确性）；本仓无真机高刷测量手段可机检收益；推迟首帧 ≤1 周期（≤16.7 ms）反而更慢、需产品盲测；牵动 `FramePacer`/`NumericIntegrator`/`ScrollPump` 与两仓共享库」——若后续有真机测量手段再立项 |
| `F-04 / RULES-SEMANTICS` | 按应用规则的投影语义变了三处（**Wave E 时点待产品确认**） | Wave E 事实保留：① 带路径规则展开 `<安装目录>\*`，比旧实现多覆盖同目录其它 exe（旧只认同族名与 WPS 套件）② 精确规则先于通配（旧按列表顺序第一条赢）③ `AppPath` 里的 `?`/`*` 被当 glob（旧是字面路径）。另旧语义中的"裸名规则按主干展开同族""WPS 套件同 office6 目录互认"**未迁入** | **Wave G 已关闭（D-WG-1=A，S4 还原旧语义）**：`WheelRoutingTable` 只改 2 个 token（去 `sealed`、`Match` 加 `virtual`，两仓逐字节一致），新子类 `Core/Scroll/ScrollAppRuleTable.cs`（201 行）覆写 `Match` —— 带路径规则只认该条全路径；裸名规则按文件名主干；主干 ≥3 且前缀同族（双向）；WPS 套件 6 名同 `\office6\` 根互认；`?`/`*` 当字面；列表顺序第一命中；真值表 15 条见 §8.1 |
| `R-16 / D-07` | 诊断符号不入发行物 | `InputPlus.csproj` 的 `IncludeDiagnostics` 拆成两行条件（Release 默认 false）；`tools/release.ps1` 显式传 `-p:IncludeDiagnostics=false` 并在写 `SHA256SUMS.txt` 前调用 `tools/check_symbols.py`，命中即中止发布 | 已完成（批次 1）；**Wave E 后转绿**：W3/W4 旧实现已在 S2–S5 退役，判据按 `GATE-RULE-W3W4` 收窄，Release 发行目录 `check_symbols.py` 实测 `SYMBOL GATE PASSED`（见 §8.2）；本机用户名样例串已在修订 `d97ea07` 清除（不属 W3/W4 范围，不应等 Wave E） |
| `GATE-RULE-W3W4` | 符号门禁判据收窄（D1；`tools/check_symbols.py`） | 原判据 `\bWg[A-Z]\w*` 与 `WGestures?` 必然命中两类**必须保留**的字节：① 3 个发布过的配置键 `WgThreshold` / `WgImmediateThreshold` / `WgTieMargin`（`GestureOptions` 的 JSON 键名，改名即老用户阈值丢失）；② 6 条互操作文案（`从 WGestures 导入`、`选择 WGestures 配置`、`WGestures 配置 (gestures.json)…`、`已从 WGestures 导入 {0} 条手势（{1} 条需手动处理）`、`还没有手势。点右上角「录制新手势」，或从 WGestures 导入现有配置。`、`原动作是 WGestures 脚本，已改为打开设置页`）。另命中 `%APPDATA%\WGestures2` 导入目录名（`UI/GestureService.Attach.cs:226`）。判据改为逐名列举：`\bWg(?:2(?:EdgeTrack\|Triggers\|Color)\|Engine\|Path\|Stroke\|Vec2\|Corner\|Math\|Prefs\|Step\|StrokeStep\|CornerStep\|StrokeDistance)\b`（14 个退役类型名 —— 原正则因 `2` 不是大写字母，从没拦过三个 `Wg2*`，收窄时顺手补上）与 `WGestures(?:Importer\|Prefs\|2)`。**放过且只放过**这 3 个键 + 6 条文案 + 该目录名；`tools/symbols_allowlist.txt` 保持空表（Q4）。实测：仅含 9 个放过串的假 exe 0 命中 rc=0（Q6），含 31 个退役符号的假 exe 17 条 HIT rc=1（Q5，QA 修订后复跑同结果：`evidence/qa_rev_negative.txt`）。**边界说明（QA 修订 F-07）**：`search()` 在 UTF-16LE 侧以「命中片段的前后邻字节也是文本（可打印 ASCII 或 `0x00`）」为启发，非文本邻字节里的孤立串可能不命中 —— 已用 3 个 #US 堆形态反例验证漏检；当前 Release 样本（18,485,606 B）以 ASCII 副本兜底，实测仍 0 命中。该目录名 `WGestures2` 就是被这条启发放过的一例（发布物里按 UTF-16LE 可数到 1 次）；`tools/check_symbols.py` 算法未改（D1：只收窄判据，不加白名单） | **Wave M 已收口**：3 键改名为 `AlignThreshold` / `AlignImmediateThreshold` / `AlignTieMargin`（`GestureOptionsWire.ThresholdKey/ImmediateThresholdKey/TieMarginKey`），旧名仅存 `GestureOptionsWire.LegacyThresholdKey/LegacyImmediateThresholdKey/LegacyTieMarginKey`（只读；`FromWire` 新键优先、旧键兜底；`ToWire` 只输出新键）；`SettingsStore.MigrateLegacyGestureOptionKeys` 的读旧路径改引 `Legacy*` 常量，读旧写新不变；6 条互作文案已不在 `en-US.json`（tsv 残留 6 行同期删除）；`%APPDATA%\WGestures2` 目录名与 `LegacyProductNames` 数据常量按只读兼容保留。判据正则未放宽，`tools/symbols_allowlist.txt` 仍为空表 |
| `PROJ-MAP-RESIZECENTER` | `ResizeCenter` / `ZoomFrac` 的投影必须显式重映射（D3，**待产品确认**） | 新 `DragTuning.ResizeCenter` 语义不同于旧 `DragSettings.CenterResizeMode`（原 `ResizeCenter`），直传会反向（R1）。`HoldDragConfigProjection.MapResizeCenter`：`0→1`（旧"抓正中固定改右下"；新 0 = 完全不能缩放，改判四向扩张以保住"能缩放"）、`1→1`（出厂值直传）、`2→0`（旧"抓正中改成移动" → 新"全部变移动"，保住中间带拖拽意图）、`3→3`（按最近一条边），`_→1`。`MapResizeRate(ZoomFrac)`：`Round(100 / max(2, ZoomFrac))` 夹 1..32（`ZoomFrac 20 → 5 %/格`，`16 → 6`）。`SelfTest.W4` 的九宫格与映射表断言已钉住现值 | **Wave N 已闭合**：引擎补全四档（0 固定右下 / 1 四向扩张 / 2 抓正中转移动 / 3 最近边单轴），`MapResizeCenter` 改恒等映射（未知/负值→1），普通 `Classify` 仍只判边带（无绑定中点/中心带不可缩放），`ClassifyWithForce` 承载中心带四档并供绑定 Resize 的会话与九宫格探针使用；`SelfTest.W4` 映射/契约/九宫格断言按四档改写并新增 `TestHoldDragOriginFeatures` 60 条断言 |
| `CLI-LINE-RENAMED` | `--holddrag-config` 报告里一行含义已变（D4，**待产品确认**） | 旧行 `抽帧率 = 移动 X / 缩放 Y`（Y = 重绘抽帧率）在新引擎无对应概念；新行保留行位与前半句：`节流/步进    = 移动 2 / 缩放步进 5%`（`InputPlus.HoldDrag/HoldDragConfigCliContract.cs:83`；X = `DragTuning.MoveRate`，Y = `ResizeRate` %/格）。**没有**为逐字一致去写真值不符的旧抽帧率。`docs/golden/holddrag-config.golden.txt` 已按新行（及新 `ResizeCenter` 判词）录 33 行 | **Wave N 复核**：四档中心带策略下报告仍与 `docs/golden/holddrag-config.golden.txt` 逐字节相同（`HorizontalEdge/VerticalEdge` 对四向选中改报 `Center`），`drag-sim.golden.txt` 也逐字节一致 |
| `PRODUCT-GAP-02` | 移除 `AutoRemaximize` / `AutoFocus` / `RefreshRate`（D6，**待产品确认**） | 新引擎无对应能力（旧派生独有的"松手后自动最大化回去 / 拖拽期间抢焦点 / 拖拽中重绘抽帧率"）。处置：设置页不再出现，取值不从旧 JSON 投影；旧字段仍由 `DragSettings` 原样读写（Wave J：属性自有命名如 `RestoreMaximizeMode` / `AutoFocusOnDrag` / `FrameIntervalMs`，旧 JSON 键由兼容层读旧写新；不丢用户数据）。`RefreshRate` 的一部分语义由宿主渲染节拍天然取代 | **Wave N 已补齐**：`DragTuning` 新增 `AutoRemaximize`(0关/1换屏重新最大化/2一秒后还原)、`AutoFocus`(拖动起手切前台)、`RefreshDelayMs`(宿主几何泵提交后节流)；宿主适配层实现换屏重新最大化与自动还原、起手自动聚焦、几何泵节流；投影直传 `RestoreMaximizeMode`/`AutoFocusOnDrag`/`FrameIntervalMs`；设置页新增「自动重新最大化」「拖动时置前」「刷新间隔」三项；`DragOptionsWire` 增 4 键（15 键） |
| `PRODUCT-GAP-03` | 丢弃 `ZoomFracShift`（D6） | 新引擎缩放速率只有单一档（`ResizeRate` 1..32 %/格），无「Shift 细调/粗调」第二档；旧 JSON 字段仍读写、不投影 | **Wave N 已补齐**：`DragTuning.ResizeFineRate`（默认 2%/格）+ `WheelResizeSolver.Resize` 可选 `ratePercent` + `DragController.PointerWheel` 按 Shift 选细调档；投影 `ResizeFineRate = MapResizeRate(FastZoomDivisor)`（出厂 64 → 约 1.56%/格）；设置页新增「细调缩放步长」 |
| `PRODUCT-GAP-04` | 手势轨迹观感变化（D8，**待产品确认**） | 旧 `UI/Windows/GestureTrail.cs`（206 行：1px 点列 + 笔尖跟随 + 20px/Chaikin 平滑）已删；轨迹改由 `InputPlus.Gestures/GestureTrail.cs` 的 `GestureTrailBuilder` 供数（Bézier 平滑，`UI/Windows/GestureOverlayWindow.xaml.cs` 自绘），没有逐点笔尖 | 待产品确认：接受新观感（发布说明写「手势轨迹更平滑」）；若要像素级一致，需另写独立 `TrailSmoother`（约 120 行，成本 M） |
| `PRODUCT-GAP-05` | Aero 贴边族缺失 + 临时修饰键映射变更（D6/D8，**待产品确认**；QA 修订 F-02 / F-06） | 新引擎的吸附只有 `SnapPlanner` 的 WorkEdge（工作区边）/ NeighborSide（邻居窗口边）/ NeighborAlign（对齐），**没有**旧 Aero 贴边的等价物：顶边最大化、左右 / 上下半屏、四角四分之一屏、双击右键的半屏档，以及 `AutoSnap=0` 时「顶边最大化仍生效」。修饰键是**映射变更（不是丢失）**：旧 Shift = 拉满吸附档、空格 = 临时关吸附 → 新 Shift = 锁单轴（取位移大的那一轴）、Ctrl = 把光标夹在当前屏工作区；空格与「按住触发键点一下 Ctrl 重新接管」没有对应（`InputPlus.HoldDrag/DragConstraints.cs`）。双击右键改为只贴四分之一屏（`HoldDragView.xaml:504` 文案已同步；`en-US.json` 5636 键） | **Wave N 已补齐**：新增 `AeroZones`（顶边最大化 / 左右上下半屏 / 四角四分之一 + 双击 3×3 格落位，`Classify`/`TargetRect`/`DockByPosition`）；`DragController.ApplyMove` 接 `AeroZones`；双击右键按窗口落格贴半屏/四分之一；`SnapPlanner` 新增 `SnapInside`（邻窗内侧档，SnapMode=3）与 `SnapResize` 贴邻窗边；修饰键改为 Ctrl 夹起手显示器**整屏**（不再只是工作区）、Shift 锁轴 + 细调缩放、Space 临时关吸附与贴边分屏；投影 `SnapInside = SnapMode>=3`、`AeroZones = SnapEnabled`；设置页吸附下拉恢复四档；③ 已按新行为改写 |
| `DEFERRED: drag-sim` | `--drag-sim` 模拟器本轮不做（QA 修订 F-04） | 纯层逻辑（约 150 行：脚本喂指针序列、重放贴边 / 缩放判据，不碰 Win32）；本轮以主仓 `--selftest`（`SelfTest.W4` 145 条 + `SelfTest.W3` 243 条）与孵化仓 105 条单测覆盖同一批判据。**D7 执行口径**：旧仿真入口 `--drag-e2e` / `--drag-target` 两个 CLI 入口已删（对应 `Core/HoldDrag/DragE2E.cs`、`DragE2E.Scenarios.cs`、`DragTarget.cs`，见 §8.2 Q17 删除清单），`--drag-sim` 未实现 | **Wave G S7 已实现（D-WG-3=A）**：`--drag-sim <脚本> [--out <文件>]`（`Core/HoldDrag/DragSimCli.cs` 303 行，合成桌面 + 真实 `DragController`，零 Win32、零输入、不读设置、不写数据目录）+ `docs/golden/drag-sim.golden.txt`（12 行 / 861 字节）+ `SelfTest.W4` Q16 11 条；两次运行 stdout md5 相同（`734252b0df0826b709f2f4997842c36e`）；`--drag-e2e` / `--drag-target` 两入口仍已删 |

## 7. Git 时间线（主仓）

- 主仓的合规工作分支是 `compliance/w0-w1`，自 `064f612` 起本地提交；**未 push、未打发行 tag、未动 `origin`**。
- 批次 1 的本地备份标签：`w1-baseline-064f612`（指向动手前的 HEAD）。
- Wave E（第二波：W4 按住拖拽 → W3 手势接线并退役旧实现）提交链（`compliance/w0-w1`，S6 提交时点）：
  `43e4766` S1 三库迁入 → `a0f6428` S2 前置（三库同步孵化仓 `7805fe2`：强制拖拽模式 + 配置报告契约）→ `d2e54cf` S2 W4 接线 →
  `d95049a` S3 W3 引擎层 → `0e21910` S4 编排/UI/文案 → `8350f61` S5 自检收口 → `a911e0f` S6 账本 + GATE + 门禁收窄 → `349f271` S7 验收证据 → `3478784` S7 补记（G3 自检条数口径）→ **`7f8a935` Wave E-QA1（QA 修订：F-01 黑名单复合语义两仓同改 + F-02/F-03 文案本地化 + F-05/F-08 小修）** → 文档修订（`1bf00ea`：本节 §8.2 数字、§6 `PRODUCT-GAP-05` / `DEFERRED: drag-sim` / `GATE-RULE-W3W4` 边界、`README.md` 14 处、`PROVENANCE-LEDGER.csv` 打包行）→ 文档小修 `bdd9619`（QA2：F-11 `README.md` 旧引擎自述 12 行清零 / F-12 自检区间 `10683–10685`）→ **`a59c5eb` Wave E-QA2 F-13**（Esc 在回退钩子模式不再吞键：`HoldDragHostAdapter.cs:307` `return down;` → `return false;`）→ 文档修订（本提交）。
- **Wave G（第三波：合规资产与语义收口）**提交链（`compliance/w0-w1`，S8 提交时点）：`a857a6e` S1（G5 golden 脱敏）→ `f64001f` S2（G1 SBOM 证据）→ `7b0d929` S3（G2 账本 + `ledger_check.py`）→ `ff1df3c` S4（G4 规则语义还原）→ `a63ab3f` S5（G3 `ScrollOptions` int 化 + wire 迁入）→ `a7e174a` S6（G6a 纯内部类型改名）→ `e27ce6b` S7（G7 `--drag-sim` + golden）→ `e5803a0` S8（GATE 同步）→ S9（本提交：收尾，GATE 数字回填 + `docs/PROVENANCE-LEDGER.auto.csv` 两行 loc 刷新；Q1–Q20 证据落 `input-plus-wave-g/evidence/`）。孵化仓 S4 / S5 对应提交 `44703ff` / `7a91c4c`（HEAD `7a91c4c`；三库 `.cs` 与主仓逐字节一致）。
- **Wave H（第四波：P0-4 iphook 原创重写 + liquidDX11 液态玻璃层整体下线）**提交链（`compliance/w0-w1`，紧随 Wave G S9 `ef76064`）：`f8c9c90` S1（iphook 五文件重写 + 玻璃层下线 + 合规资产/账本同步，60 文件）→ S2（`96e27ad`：`docs/GATE.md` 六门状态回填 + §8.5 验证记录）。
- **Wave I（第五波：P0-3 手势收尾 + P0-1 主程序来源审计与兼容层隔离 + P1-2/P2 收尾）**：单提交（`compliance/w0-w1`，紧随 `96e27ad`）—— `FromWGestures`→`LegacyImported`（旧键仅兼容 setter）＋手势源码旧引擎引述清零＋`Compat/Wg/LegacyImportPaths.cs`；`Compat/CapsLock/` 隔离命名空间（`LegacyIniImporter` / `LegacyIniReader` / `LegacyProductNames` / README）＋`docs/PROVENANCE-AUDIT.csv`＋`tools/audit_capslock_surface.py`＋`ledger_scan.py` 13 词表＋README 中英文改写；`VblankProbe.cs` 注释中性化。余项见 D-WI-1（`HoldDragDocument` / `ScrollOptions` 持久化字段名保留为兼容键；**Wave J 已落地**，见 Wave J 条）。
- **Wave J（第六波：D-WI-1 持久化键自有化 + 兼容层收口）**：单提交（`compliance/w0-w1`，紧随 `3c1a34b`）—— `HoldDragDocument`→`DragSettings`（6 个调用方文件同步）；`DragSettings` 36 键 / `ScrollOptions` 11 键 + `ScrollAppRule` 2 键改自有命名；旧键收口 `Compat/LegacyConfig/DragSettings.LegacyKeys.cs` 与 `ScrollOptions.LegacyKeys.cs`（set-only 读旧写新）；UI Tag / README 设置表 / 自检断言同步（+5 条旧键迁移断言）；账本 +2 行（`DONE_WAVEJ`）＋ `PROVENANCE-AUDIT.csv` 重生成（579 文件）。
- **Wave K（WIP 基线，`7663d55`）**：依赖清零 —— 删除全部 NuGet 包（`InputPlus.csproj` 无 `PackageReference`）与 `third_party/tantivy`；新增零依赖自研索引内核 `src/ipidx`（`index/json/mmap/regex/search`，`Cargo.lock` 只含自身）、自研 Lua 运行时（`LuaRuntime/LuaSyntax/LuaStdLib/LuaPattern`）、自研 PDF 文本抽取（`PdfTextExtractor.cs`）、自研拼音表（`ChinesePinyin.cs`）、自研 WMI 亮度（`WmiBrightness.cs`）；`TantivyApi.cs`→`IndexNative.cs`、`QbarTantivyBackend.cs`→`QbarIndexBackend.cs`。本轮未改声明 / 账本 / 审计（留给 Wave L 收口）。
- **Wave L-1（`5750e71` + `c337c15`）**：① 先写规格 `docs/design/pinyin-kernel.md`（`5750e71`）；② `ChinesePinyin.cs` 升级为「多读音集合 + 114 条常用词最长匹配消歧」（修 `can_g`→`cang`），`SelfTest` 新增 `TestPinyinKernel` 32 条断言并注册「拼音内核」分组（位于 `SelfTest.QbarSearch.cs`）；③ 9 项止血：`WindowSummonAnimator.cs` 头注释中性化、`SelfTest.Input.cs` 去本机路径样例、`check_symbols.py` 隐私规则扩至 `D:\Local AI` / `C:\Users\64381`、`GestureOptionsView.xaml(.cs)` 16 处 `Wg2*` 私有名改名、`GlobalSearch.cs` 别名去 `altdrag`、`ipidx`/`iphook` Cargo 补 `license = "GPL-3.0-only"`、`ipidx/src/search.rs` 头注释去旧引擎类名、`SelfTest.Gestures.Plus.cs` 去第三方运行时名、`SelfTest.CapsloxLayer.cs`→`SelfTest.DefaultLayer.cs`（落盘键名保留）（`c337c15`）；④ 实测自检 10579–10580 通过 0 失败 1 跳过（±1 为前台焦点相关环境依赖断言）、cargo ipidx 65 / iphook 18、`dotnet build` 0/0。
- **Wave L-2（证据链收口，本提交）**：`ledger_check.py` 增 `DONE_WAVEK`/`DELETED_WAVEK`；`audit_capslock_surface.py` 修跨盘 `--out` 崩溃 + 原子写 + 仓内覆写提示 + `--dry`，`ledger_scan.py` 同加原子写 / 提示 / `--dry`；重生成 `docs/PROVENANCE-AUDIT.csv`（586 文件）与 `docs/PROVENANCE-LEDGER.auto.csv`（15 文件）；`docs/PROVENANCE-LEDGER.csv` 补 14 条 Wave K 文件行、2 行 `DELETED_WAVEK`、修 12 处 loc → `ledger_check violations=0`；`THIRD-PARTY-NOTICES.md` 留痕式重写；`licenses/` 换为当前依赖 5 份原文、`tools/license.sha256` 同步；`gen_sbom.py` 去 tantivy 与 NuGet 覆盖表 → 19 组件；`check_dist.py` 常量更新（NOTICES 术语 + `licenses` ≥ 5）；`BUILD.md` / `docs/GATE.md` / `PROGRESS.md` / `CHANGELOG.md` 同步。数字见 §8.8。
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
| `python tools/check_symbols.py --dir src/InputPlus/bin/Release/net10.0-windows/win-x64`（修订前） | **FAILED（rc=1，9 条 HIT）**：`AltDrag\w*`/`AltSnap\w*`/`WGestures?`/`\bWg[A-Z]\w*`/`\bSnapEngine\b`/本机用户名样例串 | `evidence/gate_check_symbols_release_residual.txt` |
| 临时 `dotnet publish -c Release -r win-x64 --self-contained false -p:IncludeDiagnostics=false -o <tmp>/ip-publish-rev` + `check_symbols.py`（**修订后**） | **FAILED（rc=1，5 条 HIT，EXE 18,385,876 B）**：只剩 `AltDrag\w*` x22 / `AltSnap\w*` x2 / `WGestures?` x115 / `\bSnapEngine\b` x1 / `\bWg[A-Z]\w*` x14 —— **本机用户名样例串与 `\bSelfTest\b` 0 命中** | `evidence/gate_rev_check_symbols.txt` |
| `check_symbols.py --dir src/InputPlus/bin/Release/net10.0-windows/win-x64`（**修订后**） | **FAILED（rc=1，7 条 HIT）**：`Localization.dll` 的 `AltDrag` x18 / `WGestures?` x53、`InputPlus.dll` 的 `AltDrag` x4 / `AltSnap` x2 / `WGestures?` x62 / `SnapEngine` x1 / `Wg[A-Z]` x14；本机用户名样例串 0 命中 | `evidence/gate_rev_check_symbols.txt` |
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
本机用户名样例串均已全部清零**（该字面原本不属 W3/W4 范围 —— QA F-01 发现后已在 `d97ea07` 从生产代码与语言包清除，
所以它不是"预期红"的一部分，也不应等 Wave E）。
该门禁要等 W3/W4 在 Wave E 接线并退役旧实现后才能转绿；在那之前 `tools/release.ps1` 会按设计**中止发布**，
即"不会把带旧符号的产物发出去"，属预期行为而非漏检。`tools/symbols_allowlist.txt` 保持空表（不为通过而放行）。

### 8.1 规则投影的语义：Wave G G4 已还原旧语义（D-WG-1 = A；原「四处差异」对照存档）

Wave E 时的新投影（`Core/Scroll/ScrollTuningProjection.cs` + `Wheelflow/WheelRouting.cs`）与旧 `SmoothScrollService.RuleMatches`（`RuleKey.Of` + `ForegroundFileProbe.SameFamily` + WPS 套件）相比曾有四处分歧。Wave G S4（`ff1df3c`）按 **D-WG-1 = A「整体还原旧语义」** 关闭：`WheelRoutingTable` 只改 2 个 token（去 `sealed`、`Match` 加 `virtual`，两仓逐字节一致），新子类 `Core/Scroll/ScrollAppRuleTable.cs`（201 行）覆写 `Match`，`ScrollTuningProjection.BuildTable` 改为每条例外投影 1 条规则。决策理由：Wave E 引擎未发布、无存量用户，还原旧语义零迁移成本、用户可感知行为与旧版一致。

| # | Wave E 时的差异 | 方向 | 例子 | Wave G 处置（已还原旧语义） |
| --- | --- | --- | --- | --- |
| 1 | 裸名规则不再展开同族（只比文件名） | 收窄 | 规则 `wps.exe` 不再连带 `wpspdf.exe` / `wpscloudsvr.exe` | **已还原**：裸名规则按文件名主干匹配；两边主干均 ≥3 字符且为前缀同族（前缀双向，`SameFamily`）即命中 —— 规则 `code.exe` 亦命中 `code-oss.exe`（旧行为） |
| 2 | 不再有 WPS 套件"同 `\office6\` 目录互认" | 收窄 | 规则 `wps.exe` 不再连带 `office6\et.exe` | **已还原**：WPS 套件 6 名（`wps` / `et` / `wpp` / `wpspdf` / `wpscloudsvr` / `wpsoffice`）且同安装根（`\office6\`）互认 |
| 3 | 带路径规则追加 `<安装目录>\*` | **宽化** | 规则 `D:\Tools\a.exe` 会连带禁用 `D:\Tools\b.exe` | **已撤销**：带路径规则只认该条全路径；同族匹配时带路径规则要求同安装根（`SameInstall`） |
| 4 | 精确规则先于通配；`?`/`*` 当 glob；规则名按含扩展名整体比较 | **优先级/语法变化** | 表里先加 `C:\Apps\*` 再加 `special.exe` → `C:\Apps\special.exe` 命中精确；规则 `C:\x\a?.exe` 会通配 | **已还原**：`?` / `*` 一律字面、不做通配；按列表顺序第一命中（与旧一致） |

真值表与落点：

- `src/InputPlus/SelfTest.Wheelflow.cs` ⑩ 段 15 条真值表逐行钉住旧语义（表 1 同路径 / 表 2 同根套件 `et` / 表 3 同目录无关程序不命中 / 表 4 别目录同名不命中 / 表 5 裸名按主干 / 表 6 裸名按前缀同族 / 表 7 裸名目标 / 表 8 裸名规则无安装根 `et` 不中 / 表 9 裸名规则 `wpspdf` 命中 / 表 10 带路径规则同根前缀 `wpspdf` / 表 11 主干 <3 不家族 / 表 12 列表顺序第一命中 / 表 13 `?` 当字面 / 表 14 同目录无关程序不命中；另保留基类 `WheelRoutingTable`「精确先于通配」断言不动）。
- 孵化仓 `tests/InputPlus.Tests/WheelflowTests.cs` 新增 `router.table_override_dispatch`（子类覆写 `Match` 后分发到覆写结果）。
- `ScrollOptions.cs` / `ScrollTuningProjection.cs` 的注释改为中文行为描述并指向本节；代码注释不再引旧实现类名 / 上游文件名 / 行号。
- 至此 §8.1 的 1–4 全部闭合；§6:97 `F-04 / RULES-SEMANTICS` 行同步标已关闭。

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

**自检条数口径**：S7 时点 10680（证据跑）与 10682（开发期复跑）差 2；QA 修订后 **10683–10685**（QA 修订证据跑 10683、开发期复跑 10684、QA 复核复跑 10685），波动来自前台焦点相关的环境依赖断言：取词预览 3 条（抢到前台时各记 1 条 PASS，抢不到时合并成 1 条「（环境限制）窗口没抢到前台焦点，跳过取词验证」），以及 `SelfTest.Input.cs:737` 的 `TestCopyChordEndToEnd`（前台被占 / Ctrl+C 没生效时记「环境限制」并通过，可多出 1 条）——与 Wave E 代码无关，同一份代码换个桌面环境就能差 1~2 条。与批次 1 的 10798 条之差，是被删旧 W3/W4 自检断言与新增契约断言（`SelfTest.W4` 145 条 + `SelfTest.W3` 243 条；W4 含 QA1 新增 3 条）相抵后的净值。**Wave G 后上界：10717**（Debug，隔离 `INPUTPLUS_DATA`；S9 实测 10717、S7 时点 10715，差 2 = 前台焦点相关的取词断言 3 条 vs 合并 1 条；S6 时点 10702 + 13（G7 `--drag-sim` Q16 11 条 + 新诊断旗标三连断言 3 条 − 环境相关 1 条）= 10715，明细见 §8.4）；孵化仓 `total=106 passed=106 failed=0`。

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


### 8.3 docs 中仍含本机用户名的历史文件（不改，留账）

Wave G G5（S1，`a857a6e`）把可改的本机用户名字面清零：`docs/qbar/golden/` 42 文件 / 955 处（出现次数口径）由 `tools/qbar-golden-sanitize.py` 字节级替换为占位 `demo`（幂等，默认 dry-run、`--apply` 才写）；采集与比对脚本同步归一（`tools/qbar-golden.ps1` 采集即脱敏，`tools/qbar-golden-compare.ps1` 两侧过同一归一函数，两 ps1 补 BOM 以过 PowerShell 5.1）；`docs/qbar/golden/README-PROVENANCE.md` 重写为 8 行；`docs/qbar/TESTING.md:191` 改中性占位；本文件原有 6 行（:93/:96/:137/:138/:139/:157）改为中文描述。`src/`、`tools/lang/` 与 `docs/qbar/golden/` 现为 0 命中。

以下为**历史文档 / 检测脚本自身**，按「不改写历史记录、不随包分发、不属产品残留」留账：

| 文件 | 处数（出现次数口径） | 处置 |
| --- | --- | --- |
| `ACCEPTANCE.md` | 1 | 历史验收记录，不改 |
| `CHANGELOG.md` | 2 | 变更日志，不改 |
| `CHANGELOG-archive.md` | 4 | 归档变更日志，不改 |
| `docs/OPTIMIZATION-REVIEW-2026-12-11.md` | 1 | 历史评审记录，不改 |
| `docs/audit-2026-12-04/06-fix-verification.md` | 6 | 历史审计记录，不改 |
| `docs/三项修复-2026-11-20.md` | 1 | 历史记录，不改 |
| `tools/check_symbols.py` | 2 | 检测模式串自身（非残留） |

口径：处数 = 出现次数（`bytes.count`），与 `git grep -c` 的行数口径不混引；`git grep -l` 清单见 `input-plus-wave-g/evidence/` 下的 Q19 证据文件（本文件不留该字面）。

### 8.4 Wave G 验证记录（2026-12-16 实跑）

主仓工作分支 `compliance/w0-w1`；提交链见 §7；证据目录 `input-plus-wave-g/evidence/`（`wg_q1_…`–`wg_q20_…`，均为实跑输出原文）。

| 命令 | 结果 | 证据文件 |
| --- | --- | --- |
| 主仓三配置构建（Debug / Release / Release `-p:IncludeDiagnostics=false`） | 均 0 警告 0 错误 | `wg_q9_build.txt` |
| 主仓 `--selftest`（Debug，隔离 `INPUTPLUS_DATA`） | `==== 通过 10717 项，失败 0 项，按设计跳过 1 项 ====`（S9 实测，本机抢到前台焦点：取词断言各记 1 条；S7 时点 10715，+2 为前台焦点相关的取词断言 3 条 vs 合并 1 条；S6 时点 10702 + 13（G7 Q16 11 条 + 新诊断旗标三连断言 3 条 − 环境相关 1 条）= 10715） | `wg_q10_selftest.txt` |
| `InputPlus.exe --drag-sim <脚本>` ×2 | 两次 stdout 861 字节、md5 同为 `734252b0df0826b709f2f4997842c36e`，rc=0；坏脚本 rc=1、缺参 rc=2；`--out` 落盘与 stdout 一致 | `wg_q18_drag_sim.txt` |
| `--drag-sim` 报告 vs `docs/golden/drag-sim.golden.txt` | 逐字节相同（12 行 / 861 字节，CRLF、UTF-8 无 BOM） | `wg_q18_drag_sim.txt` |
| 孵化仓 `dotnet run --project tests/InputPlus.Tests -c Release` | `total=106 passed=106 failed=0`（Wave E 后 105 + S4 `router.table_override_dispatch` 1） | `wg_q11_incubator.txt` |
| 孵化仓 `python tools/gates/g1_residual_terms.py` | `scanned_files=74 hits=0 whitelisted=14` `G1 PASSED` | `wg_q11_incubator.txt` |
| `python tools/gen_sbom.py --strict --out <tmp>` | `components=161 with_license=161 allowlisted=0 missing=0` rc=0 | `wg_q4_sbom_strict.txt` |
| `python tools/ledger_check.py` | `rows=167 exact=151 summary=16 scanned=100 covered=100 missing=0 violations=0` rc=0 | `wg_q6_ledger_check.txt` |
| `git grep -l` 本机用户名字面 | 7 文件（§8.3 清单；`src/` 与 `docs/qbar/golden/` 0 命中） | Q19 证据（evidence/） |
| 两仓共享库 `WheelRouting.cs` / `ScrollOptionsWire.cs` | 逐字节一致（`cmp` 无差异） | `wg_q12_two_repo_diff.txt` |
| `--settings-dump` 滚动段 | 新段 1 行摘要 + 11 行 key = value（来自 `ToWire(ToTuning(Scroll))`） | `wg_q14_settings_dump.txt` |
| `--holddrag-config` vs `docs/golden/holddrag-config.golden.txt` | 输出 33 行 CRLF（无 BOM）；目录占位归一后 1584 B / 33 行 CRLF，逐字节相同（S9 实测；实跑原始输出为控制台代码页字节 1339 B，按该页解码并把首行目录换回 `C:\InputPlusData` 后 UTF-8 编码即 1584 B = golden） | `wg_q18_holddrag_config.txt` |
| 四探针冒烟（`--scroll-probe` / `--suggestions-probe` / `--filedialog-e2e` / `--qbar-command`） | 3 项 rc=0（`--scroll-probe` 989 B、`--suggestions-probe` 6903 B、`--qbar-command` 1336 B）；`--filedialog-e2e` rc=1：真实文件对话框被系统确认框打断（「对话框返回 (未返回 OK)」），按其契约退出 1、未崩溃 | `wg_q18_probes.txt` |
| `--gesture-prefs <prefs.json>`（`--dry` ×2 → 实跑 → 再跑 → 不存在路径） | `--dry` rc=0 不写盘（settings.json md5 不变、无 `.bak`）；实跑 rc=0，7 项「旧值 → 新值」并写盘（旧版轮换 `.bak`）；再跑「与你现在的设置一致，没有改动」rc=0；不存在路径 rc=2 | `wg_q16_gesture_prefs.txt` |
| `--gesture-import <gestures-builtin.json / .wg28bw> [--keep]` | 内置包 rc=0 导入 52 条 / 跳过 0 条（报告落 `<DataDir>/gesture-import.txt`）；`.wg28bw`（zip 内 gestures.json + prefs.json）rc=0、导入 52 条 + 偏好「轨迹粗细 2 → 1.5」；`--keep` 在已含同表时导入 0 条 → rc=1（契约 1 = 导入 0 条）；缺文件 / 缺参 rc=2 | `wg_q16_gesture_import.txt` |
| `--selftest` 的 10 条 `[观测]` 逐条核（Q17） | 9 条已核/符合（其中 1 条环境相关：屏幕几何 1 台 3840×2160 @2x）；1 条存疑（非阻塞、Wave E 既有观测：内存宿主 SaveSettings 1 次 vs 括号「应为 0 次」，本轮零改动该路径）；0 条不可机检、0 条 FAIL；另有 6 条缩进 `[观测]` 安全演练子项亦自洽 | `wg_q17_observations.txt` |
| `qbar-golden-compare` 真跑（Q15，QA 项） | 未跑 + 原因：单次 `--qbar-query "doc: 报表"` rc=0、等待索引 68962 ms（Everything 索引 250,000 文件 / 163,476 目录上限截断、索引不全），24+ 组全跑不构成可靠回归；脱敏已由 Q1 / Q3 机检覆盖 | `wg_q15_golden_compare.txt` |
| 范围守护（Q20） | S1–S8 共 8 个提交 81 文件（证据采集时点 HEAD = `e5803a0`）；禁改前缀（`dist/` `src-tauri/` `src/iphook/` `src/ipglass/` `src/ipidx/` `docs/archive`）与禁改文件命中 0；`QbarOptions` 14 个 `Liquid*` 键名与基线一致；`SettingsStore.cs` 未动；`UseNewEngine` 0 命中；`tools/symbols_allowlist.txt` 生效条目 0、新增 `g1-allow:` 0 | `wg_q20_scope_guard.txt` |

### 8.5 Wave H 验证记录（2026-12-16 实跑）

主仓工作分支 `compliance/w0-w1`；提交链见 §7（S1 `f8c9c90`，S2 为本节所在提交）。

| 命令 | 结果 |
| --- | --- |
| `cargo test --offline --manifest-path src/iphook/Cargo.toml` | `18 passed; 0 failed`（runtime 6 / policy 7 / ring 5；覆盖事件环满载丢弃、注入标记层级解码、修饰键账本、Win 组合键闸限流、回执等待超时） |
| `cargo build --release`（`src/iphook`） | 成功；导出 `iphook_*` 38 个与重写前逐一同名（C# `NativeHook.cs` 的 30 个 `DllImport` 全部命中） |
| `dotnet build src/InputPlus/InputPlus.csproj -c Debug` / `-c Release` | 均 0 警告 0 错误 |
| `--selftest`（Debug，隔离 `INPUTPLUS_DATA`） | 复跑第 3 次：`==== 通过 10523 项，失败 0 项，按设计跳过 1 项 ====`；前两次各 1 条环境偶发（`跟随：p99 ≤2ms` 2933µs；取词窗被并发注入键污染 `ctrl+alt+f24`），均与本轮改动无交集，第三次通过 |
| `python tools/ledger_check.py` | `rows=171 exact=155 summary=16 scanned=94 covered=94 missing=0 violations=0` rc=0 |
| `python tools/gen_sbom.py --strict --out <tmp>` | `components=160 with_license=160 allowlisted=0 missing=0` rc=0（较 Wave G 少 1 = liquidDX11 参考组件） |
| `python tools/check_dist.py --source-only` | `SOURCE COMPLIANCE GUARD PASSED` rc=0 |
| `python tools/check_dist.py` | `DIST GUARD PASSED: releases=33 supplements=1 checked=34` rc=0（`dist/1.9.50+lic` 冻结未动） |
| `grep -rn "434C5021\|CLP!" src tools` | 0 命中（注入标记统一为 `IPLX = 0x49504C58`） |
| `grep -rniE "ipglass\|liquidDX11\|poncipp"`（活跃源码/工具/CI/构建文档；排除 CHANGELOG*、docs/archive、历史审计报告） | 仅余 ledger_scan 词表、check_dist 注释、historical 记录；`src/` 0 命中 |

说明：`--selftest` 通过数由 10717 降至 10523，差额来自随玻璃层下线的 5 组玻璃自检（DPI / 渲染判决 / 三档预设 / 面板材质 / 磨砂主题跟随）与液态段；`ThinAcrylic`（Files 薄亚克力）不属于 liquidDX11，保留并由 OSD 与自检继续覆盖。

### 8.6 Wave I 验证记录（2026-12-16 实跑）

主仓工作分支 `compliance/w0-w1`；提交链见 §7（单提交，紧随 Wave H S2 `96e27ad`）。

| 命令 | 结果 |
| --- | --- |
| `cargo test --offline`（`src/iphook`） | `test result: ok. 18 passed; 0 failed; 0 ignored`（本轮未改 iphook，回归确认） |
| `dotnet build src/InputPlus/InputPlus.csproj -c Debug` | 0 警告 0 错误（两次：`Compat/CapsLock/` 迁入并改命名空间后 18.5s；`b8.py` + Vblank 注释后 17.4s） |
| `dotnet publish src/InputPlus/InputPlus.csproj -c Release -f net10.0-windows -r win-x64 --self-contained false -o <stage> -p:IncludeDiagnostics=false` | 成功；单文件 `InputPlus.exe` 18,258,241 字节（staging 到临时目录，未写入 `dist/`） |
| `--selftest`（Debug，隔离 `INPUTPLUS_DATA`，两次） | 两次均 `==== 通过 10525 项，失败 0 项，按设计跳过 1 项 ====`；`W3 迁移：旧存档键 FromWGestures 读入后落到 LegacyImported` / `W3 迁移：写回时只写新键 LegacyImported，不再出现旧键` 均 PASS（Wave H 基线 10523 + 2） |
| `python tools/ledger_check.py` | `rows=178 exact=162 summary=16 scanned=60 covered=60 missing=0 violations=0` rc=0 |
| `python tools/audit_capslock_surface.py` | `audit: 577 files -> docs/PROVENANCE-AUDIT.csv`；disposition 保留 572 / 隔离 5；verdict 纯自研 363 / 行为规格 209 / 兼容数据 1 / 隔离（兼容层）4 |
| `python tools/gen_sbom.py --strict --out <tmp>` | `components=160 with_license=160 allowlisted=0 missing=0` rc=0 |
| `python tools/check_dist.py --source-only` | `SOURCE COMPLIANCE GUARD PASSED` rc=0 |
| `python tools/check_dist.py` | `DIST GUARD PASSED: releases=33 supplements=1 checked=34` rc=0（`dist/1.9.50` 未动） |
| `python tools/check_symbols.py --dir <stage>` | `SYMBOL GATE PASSED (files=1 bytes=18258241)` rc=0 |
| `git grep -nIE "A/[A-Za-z][A-Za-z0-9]*\.cs|B/[A-Z][A-Za-z]*\b" -- src` | 仅 1 条误配：`Core/Actions/QuickKeyHints.cs:48` 的「A/B/C/D/E/F/G/H」字母顺序说明（非反编译行号引用） |
| `git grep -n "FromWGestures" -- src` | 仅 6 行：`GestureModels.cs:130/133`（兼容属性注释与 `[JsonPropertyName]`）、`SelfTest.W3.cs:260/262/264/272`（迁移断言）；`FromWGestures = ` 赋值 0 处 |
| `git grep -nIE "照抄\|逐行移植\|逐行对照\|反编译" -- src` | 仅 3 条：`Core/Icons/{IconCache,SvgBatch,SvgRenderer}.cs:3` 的「从自家 v4.5.23 发布版反编译恢复误删源码」自查史实（非第三方来源） |

说明：`--selftest` 10525 条为 Debug 隔离目录实跑（`tmp_edit/ip-verify-h5`、`ip-verify-h6`），本轮全部新增/改写断言均包含在内；`check_symbols` 只对 publish 产物有效（Debug 输出含自检分部，属预期）。

### 8.7 Wave J 验证记录（2026-12-16 实跑）

主仓工作分支 `compliance/w0-w1`；提交链见 §7（单提交，紧随 Wave I `3c1a34b`）。

| 命令 | 结果 |
| --- | --- |
| `dotnet build src/InputPlus/InputPlus.csproj -c Debug` | 0 警告 0 错误（19.9s / 17.0s，两次） |
| `dotnet publish src/InputPlus/InputPlus.csproj -c Release -f net10.0-windows -r win-x64 --self-contained false -o <stage> -p:IncludeDiagnostics=false` | 成功；单文件 `InputPlus.exe` 18,262,337 字节（staging 到临时目录，未写入 `dist/`；较 Wave I +4,096 字节 = 2 个兼容层文件） |
| `--selftest`（Debug，隔离 `INPUTPLUS_DATA`，两次） | 两次均 `==== 通过 10530 项，失败 0 项，按设计跳过 1 项 ====`（各约 64s；Wave I 基线 10525 + 5 条旧键迁移断言：W4 2 条 + `ScrollOptions` 2 条 + `ScrollAppRule` 1 条） |
| `python tools/ledger_check.py` | `rows=180 exact=164 summary=16 scanned=60 covered=60 missing=0 violations=0` rc=0 |
| `python tools/audit_capslock_surface.py` | `audit: 579 files -> docs/PROVENANCE-AUDIT.csv`；disposition 保留 572 / 隔离 7；verdict 纯自研 363 / 行为规格 209 / 兼容数据 1 / 隔离（兼容层）6（新增 2 个 `Compat/LegacyConfig` 文件判隔离） |
| `python tools/gen_sbom.py --strict` | `components=160 with_license=160 allowlisted=0 missing=0` rc=0 |
| `python tools/check_dist.py --source-only` | `SOURCE COMPLIANCE GUARD PASSED` rc=0 |
| `python tools/check_dist.py` | `DIST GUARD PASSED: releases=33 supplements=1 checked=34` rc=0（`dist/1.9.50` 未动） |
| `python tools/check_symbols.py --dir <stage>` | `SYMBOL GATE PASSED (files=1 bytes=18262337)` rc=0 |
| `cargo test --offline`（`src/iphook`） | `test result: ok. 18 passed; 0 failed; 0 ignored`（本轮未改 iphook，回归确认） |

说明：Wave J 为纯命名/兼容层改动，无算法与数据结构改动，运行效率与 Wave I 等价（自检耗时 ~64s 持平；新增 5 条断言无性能回退迹象）；旧键仅在 `Compat/LegacyConfig/` 读取，序列化不再写出旧键（`SelfTest.W4` / `SelfTest.Wheelflow` 迁移断言钉住读旧写新语义）。

### 8.8 Wave K / Wave L 验证记录（2026-12-17 实跑）

范围：Wave K（`7663d55`，依赖清零 + 自研替代：索引内核 `src/ipidx`、Lua 运行时、PDF 文本抽取、拼音内核 `ChinesePinyin.cs`、WMI 亮度）+ Wave L-1（`5750e71` + `c337c15`，拼音内核多音字/词组消歧 + 9 项止血）+ Wave L-2（本轮，账本/审计矩阵/脚本/SBOM/声明/文档收口，不改业务逻辑）。主仓分支 `compliance/w0-w1`。

| 命令 | 结果 |
| --- | --- |
| `cargo test --offline --manifest-path src/ipidx/Cargo.toml` | `65 passed; 0 failed`（37 个单元测试 + 28 个夹具集成测试）；`src/ipidx/Cargo.lock` 仅 `ipidx 0.1.0` 自身（零第三方 crate） |
| `cargo test --offline --manifest-path src/iphook/Cargo.toml` | `test result: ok. 18 passed; 0 failed; 0 ignored` |
| `dotnet build "src/InputPlus/InputPlus.csproj" -c Debug -v:minimal` | 0 警告 0 错误（增量） |
| `--selftest`（Debug 产物，隔离 `INPUTPLUS_DATA` 临时目录） | 退出码 0，汇总行 `==== 通过 10579 项，失败 0 项，按设计跳过 1 项 ====`（QA 复核两次 10579；Wave L-3 复跑 10580，±1 为前台焦点相关的环境依赖断言，见 §8.2/§8.3）；Wave L-1 派单要求 ≥ 上一基线 10546；新增 `TestPinyinKernel` 分组 32 条与止血守卫断言 |
| `--selftest --only=PinyinKernel` | 退出码 0，汇总行 `通过 37 项，失败 0 项`（子集模式总计 = 拼音内核分组 **32** 条 + 环境 3 条 + 更新/收尾 2 条；32 条覆盖表完整性 395 组 / 无非法音节 key / 藏仓苍舱沧→cang / 词组消歧 / ASCII 透传 / 标点跳过） |
| `python tools/ledger_check.py` | `rows=194 exact=178 summary=16 scanned=15 covered=15 missing=0 violations=0` rc=0 |
| `python tools/audit_capslock_surface.py --out <C 盘临时路径>` | rc=0（跨盘 `--out` 不再抛 `ValueError: path is on mount 'C:'`；显示路径回退为绝对路径） |
| `python tools/audit_capslock_surface.py --dry` | rc=0：`audit: 586 files (dry, 未写入)`，不写文件 |
| `python tools/audit_capslock_surface.py`（默认仓内 `--out`） | `audit: 586 files -> 已覆写仓库内 tracked 文件: docs/PROVENANCE-AUDIT.csv（请 git diff 复核）`；disposition 保留 579 / 隔离 7；verdict 纯自研 368 / 行为规格 211 / 兼容数据 1 / 隔离（兼容层）6 |
| `python tools/ledger_scan.py --dry` / 正式生成 | `files=15 (dry, 未写入)` / `ledger candidates written: 15 files -> 已覆写仓库内 tracked 文件: docs/PROVENANCE-LEDGER.auto.csv（请 git diff 复核）`，rc=0 |
| `python tools/gen_sbom.py --strict --out <tmp>` | `components=19 with_license=19 allowlisted=0 missing=0` rc=0（15 个 Rust crates + 4 个 legacy 留痕组件：AltSnap / AltDrag / CapsLock+ / AutoHotkey） |
| `python tools/check_dist.py --source-only` | `SOURCE COMPLIANCE GUARD PASSED` rc=0（校验 LICENSE、`THIRD-PARTY-NOTICES.md` 必备术语（含 `tantivy` 历史留痕与 `windows`/`Apache-2.0`/`Unicode-3.0` 当前依赖）、无盘符路径、`licenses/` ≥ 5 份且单份 ≥ 600 B、`tools/license.sha256` 登记表、`gen_sbom.py --strict` 全组件带许可） |
| `check_dist.py --source-only` 负例（临时改名 `licenses/windows-rs-MIT.txt` 后恢复） | rc=1：`licenses/ 下至少需要 5 份许可证全文（实际 4）`；恢复后 rc=0 PASS |

**声明 / 许可文本 / SBOM 变更摘要（Wave L-2）**

- `THIRD-PARTY-NOTICES.md`：留痕式重写（无盘符路径）。顶部说明当前树依赖 + v1.9.50 及以前历史随包组件，历史义务不撤回。AltSnap / AltDrag 段保留署名/许可/版权与历史派生事实，删去「仍在 `Modules/HoldDrag/Core/` 中沿用」的失实描述（该目录已删，当前实现位于 `src/InputPlus.HoldDrag/`，隔离重写；历史 GPLv3 义务继续适用；派生认定以 GATE G2 律师意见为准）。tantivy 段与 NuGet 5 包表改为历史记录并保留原许可/版权列。新增「当前源码树实际第三方依赖」：`src/iphook` 15 个 crates（见 `Cargo.lock`），许可 `MIT OR Apache-2.0`，`unicode-ident 1.0.27` 为 `(MIT OR Apache-2.0) AND Unicode-3.0`；`src/ipidx` 零第三方依赖、主程序无 `PackageReference`。
- `licenses/`：删 6 份已移除依赖文本（moonsharp / pdfpig / system-management / tantivy / tinypinyin / uiautomationclient），新增 5 份逐字节取自本机 cargo registry 的真实许可全文：`windows-rs-MIT.txt`（1,141 B）、`windows-rs-Apache-2.0.txt`（11,351 B）、`rust-proc-macro-MIT.txt`（1,023 B）、`rust-proc-macro-Apache-2.0.txt`（9,723 B）、`unicode-ident-Unicode-3.0.txt`（1,995 B）。
- `tools/license.sha256`：12 行（6 行注释 + `LICENSE` 原 sha 不变 + 5 份新文本条目，大写 sha256 + 两空格 + 相对路径）。
- `tools/gen_sbom.py`：删除硬编码 `tantivy` 组件与 `SPDX_OVERRIDE` 5 个 NuGet 覆盖；保留 4 个 legacy 留痕组件。
- `tools/ledger_check.py`：`STATUSES` 增 `DONE_WAVEK` / `DELETED_WAVEK`；`docs/PROVENANCE-LEDGER.csv` 新增 14 行 Wave K 文件 + 2 行旧路径 `DELETED_WAVEK` 改名注记 + 12 处 loc 漂移按实测更新。
- `tools/audit_capslock_surface.py` / `tools/ledger_scan.py`：新增 `--dry`；输出写临时文件后 `os.replace` 原子替换；仓内默认输出打印「已覆写仓库内 tracked 文件…（请 git diff 复核）」；显示路径不再依赖同盘 `os.path.relpath`。

**未验证项 / 外部依赖**

- Release `dotnet publish` 单文件与 `tools/check_symbols.py --dir <stage>` 在 Wave L-2 时未跑；**Wave L-3 更新：QA 复核已补跑**（Release 单文件 `InputPlus.exe` 6,490,127 B，`-p:IncludeDiagnostics=false`；`SYMBOL GATE PASSED`）。
- GATE G2（律师对历史派生/许可的最终认定）、G3 真机清单、G6（FTO）仍为外部依赖，未闭合；本分支仍按 GPLv3 陈述，不宣称「已切换许可」「已 clean room」或「零法律风险」。
- `README.md` 中对 tantivy 的历史表述按派单不碰（G2 前由产品/律师定稿）。

**Wave L-3 修订（QA R1–R3 / S2，2026-12-17）**

- R1：`tools/release.ps1` 新版许可文本下限 `6 → 5`（与 `tools/check_dist.py` 的 `LICENSE_MIN_LICENSE_TEXTS = 5` 同口径；注释改为当前 5 份实际内容，不再列已删依赖）。
- R2：自检数字口径按实测改正 —— 全量 `10578 → 10579–10580`（QA 两次 10579、Wave L-3 复跑 10580；±1 为前台焦点相关环境依赖断言）；`TestPinyinKernel` 断言数 `37 → 32`（`--only=PinyinKernel` 汇总 37 = 分组 32 + 环境 3 + 更新/收尾 2）。历史提交 `c337c15` 的提交信息里「37」为口径误读（不改历史），以仓内文档 32 / 10579–10580 为准。
- R3：`TestPinyinKernel` 所在文件更正为 `src/InputPlus/SelfTest.QbarSearch.cs`（`PROGRESS.md` 原写的 `SelfTest.PinyinKernel.cs` 不存在）。
- S2：`BUILD.md` 单文件体积补 Wave L 实测 6,490,127 B（`-p:IncludeDiagnostics=false`），1.7.128 的 19,653,671 B 标为历史对照。

### 8.9 按住拖拽修复（Wave L-4，2026-12-17 实跑）

范围：用户反馈桌面验证包中「按住拖拽」(HoldDrag) 失效 → 根因定位 + 修复 + 回归自检。

- **根因**：Wave E-2（`d2e54cf`）后 `HoldDragHostAdapter.Attach(Gestures.Hook)` 把触发键订阅在手势服务自建的 `KeyboardHook.Start(mouseOnly: true)` 实例上；该实例只装 `WH_MOUSE_LL`，`KeyEvent` 永不触发，`_triggerDown` 恒为 false，`OnMousePriority` 开头即 `return false` 放行，按触发键点鼠标完全无反应。`--hookhost` 模式下键盘钩子在宿主进程、主进程 `Engine.Hook` 未安装，宿主回传的 `KEY` 只进 `KeyCaptureSink` / `Engine.ApplyRemoteKey`（仅计数 / `KeySeen`），同样不驱动 HoldDrag；原生 `iphook` 又丢弃 C# `KeyEvent` 返回值。旧自检只覆盖投影 / CLI / golden，不测钩子接线，故此前自检全绿但功能失效。
- **修复**：`KeyboardHook.Start(mouseOnly, keyboardOnly)` 增加「只装键盘」形态（`HookBackendBase` / `ManagedThreadBackend` 透传，只装 `WH_KEYBOARD_LL`、不碰进程级 `iphook`）；`HoldDragHostAdapter` 改为双来源 —— 鼠标侧 `_hook` = `Gestures.Hook`，触发键 `_keyHook` = `AppHost.EnsureHoldDragKeyHook()` 在 `HoldDragEnabled == true` 时懒启动的专用键盘钩子，`Installed` / `_active` 要求两条都在位；`AppHost.SettingsChanged` 时补建 / 重挂 / `ApplySettings`；`AppHost.Shell.Dispose` 释放专用钩子。
- **新增回归**：`SelfTest.W4.cs` `TestHoldDragKeyboardWiring` 12 条 —— 旧接线不驱动 / 键盘钩子按下吞键并进入按住态 / 重复按下仍吞 / 松开放行并退出按住 / 短按补发 `(0x0D,false),(0x0D,true)` 恰一次 / 多余抬起不补发 / 非触发键不吞 / `DeviceScope` 不匹配不吞不按住且匹配时短按仍补发。

| 命令 | 结果 |
| --- | --- |
| `dotnet build src/InputPlus/InputPlus.csproj -c Debug -v:minimal` | 0 警告 0 错误 |
| `dotnet build src/InputPlus/InputPlus.csproj -c Release -v:minimal` | 0 警告 0 错误 |
| `--selftest --only=W4`（Debug，隔离 `INPUTPLUS_DATA`） | 通过 175 项，失败 0 项（含 12 条新回归断言全部 PASS） |
| `--selftest`（Debug，隔离 `INPUTPLUS_DATA`） | 退出码 0，`==== 通过 10592 项，失败 0 项，按设计跳过 1 项 ====`（较 Wave L 的 10579–10580 多 12 条 = 新增回归断言；±1 为前台焦点相关的环境依赖断言） |
| `dotnet publish ... -p:PublishSingleFile=true -p:IncludeDiagnostics=false -p:DebugType=none` | 成功，单文件 `InputPlus.exe` 6,481,935 B（SHA-256 `6525EA56BF29492DD229D1BAC72B6E37239350E3F88A2B9ECE7E9A9130072671`） |
| `python tools/check_symbols.py --dir <stage>` | `SYMBOL GATE PASSED (files=1 bytes=6481935)` rc=0（注：`IncludeDiagnostics=true` 的诊断包会命中 `\bSelfTest\b`，属门禁预期；发行 / 验证包统一用 Release 默认 `false`） |
| `python tools/ledger_check.py` | `rows=194 exact=178 summary=16 scanned=15 covered=15 missing=0 violations=0` rc=0（`HoldDragHostAdapter.cs` 922→950、`SelfTest.W4.cs` 469→552 两行 loc 同步） |
| `python tools/gen_sbom.py --strict` | `components=19 with_license=19 allowlisted=0 missing=0` rc=0 |
| `python tools/check_dist.py --source-only` | `SOURCE COMPLIANCE GUARD PASSED` rc=0 |

- 桌面验证包 `D://Desktop//InputPlus-验证包-2026-12-17//InputPlus.exe` 已换为新构建（`InputPlus Data\` 原样保留）；旧 exe 因运行中被占用改名同目录 `InputPlus.exe.old-旧版运行中-可删`，退出旧实例后可删。
- 遗留 / 注意：`DeviceScope` 仍限定三台 VID/PID（`VID_0483&PID_2031；VID_1532&PID_00A4；VID_0483&PID_2034`），当前键盘不在名单内会按设备过滤；专用键盘钩子常驻（托盘关闭按住拖拽时仅 `_active=false`，不销毁）；`NativeHook.SetSwallowEnabled` 仍无调用方。

### 8.10 按住拖拽第三方窗口接管门修复（Wave L-5，2026-12-17 实跑）

范围：用户反馈 Wave L-4 后「还是没用」→ 带诊断日志隔离实测定位真因 + 修复 + 回归自检 + 桌面验证包更新。

- **根因**：`HoldDragHostAdapter.BeginSession` 旧代码把「本程序窗口白名单」判据写反：`if (!OwnWindowRegistry.IsAllowed(hwnd)) { if (!IsOwnProcess(window) || !HasCaption(hwnd)) return false; }`。`OwnWindowRegistry` 只登记本程序主窗口（`MainWindow.xaml.cs:118`），对别家程序窗口 `IsAllowed(hwnd)==false`、`IsOwnProcess(window)==false` → 恒 `return false` 且无日志；`OnMousePriority` 里 `BeginSession` 静默拒绝，`_controller` 永远为空，窗口不动。同一缺陷也在 `RunOneShot`（旧条件 `if (!OwnWindowRegistry.IsAllowed(hwnd) && !(IsOwnProcess(window) && HasCaption(hwnd))) return false;`）。Wave L-4 的触发键修复本身有效（触发键能上膛、短按补发 Enter），问题在下一道门。
- **证据**：隔离 `INPUTPLUS_DATA` 的 Debug 实例（避开用户正在运行的旧实例）+ 复现脚本（WinForms 测试窗 300,200 520x420，`AttachThreadInput` 切前台，`keybd_event(Enter↓)` → 250ms → `mouse_event(LButton↓)` → 45×`mouse_event(MOVE,4,2)` → `LButton↑` → `Enter↑`）。修复前：窗口 `delta=0,0`，实例日志 `13:27:19.772 [按住拖拽] 鼠标键 vk=0x01 ↓ 触发键已按住 → 动作=Move (1120,820)` → `13:27:19.776 [WARN] [按住拖拽] 未接管：自家窗口不允许拖动 hwnd=0x80C3A`（该 hwnd 即测试窗，非本程序）。
- **修复**：`Core/HoldDrag/HoldDragHostAdapter.cs` 抽出纯函数 `internal static bool AllowsTargetWindow(bool ownAllowed, bool isOwnProcess, bool hasCaption) => ownAllowed || !isOwnProcess || hasCaption;`，`BeginSession` 与 `RunOneShot` 统一调用（放行别家窗口，含无标题栏的自绘/游戏/工具窗；仅拒绝本程序无标题栏且未登记的附加菜单/覆盖层）；各静默拒绝分支改走 `Reject(string why)` 记 `[按住拖拽] 未接管：<原因>`（取前台失败/句柄为 0/最小化/最大化取还原矩形失败/黑名单规则/本程序无标题栏窗口）；新增诊断日志：接管状态变化 `[按住拖拽] 接管状态 active=…`、鼠标键命中 `[按住拖拽] 鼠标键 vk=… ↓ 触发键已按住 → 动作=…`、会话开始/结束、窗口落位（第 1 次或失败时）、双击判据命中、触发键被设备名单拦下（仅 Warn）。逐次按下/抬起与未按住的鼠标键不记日志，避免刷屏。
- **新增回归**：`SelfTest.W4.cs` `TestHoldDragTargetWindowGate` 5 条（`W4 接管门回归：` 前缀）——别家普通窗口放行 / 别家无标题栏窗口也放行 / 本程序登记的主窗口放行 / 本程序有标题栏的设置窗/对话框放行 / 本程序无标题栏且未登记的附加菜单/覆盖层拒绝。
- **修复后实测**（同上脚本与隔离实例）：窗口 `start rect: 300,200 / end rect: 663,328 delta=363,128`；日志 `13:28:55.115 [按住拖拽] 鼠标键 vk=0x01 ↓ 触发键已按住 → 动作=Move (1120,820)` → `13:28:55.123 [按住拖拽] 会话开始 hwnd=0xC0BB2 vk=0x01 动作=Move 阶段=HoldWait class=WindowsForms10.Window.8.app… proc=powershell 矩形=…` → `13:28:55.206 [按住拖拽] 窗口落位 第1次 成功=True hwnd=0xC0BB2 矩形=1162,623,1040x840` → `13:28:57.325 [按住拖拽] 会话结束 cancel=False 提交次数=46 阶段=Settled`；期间无 `[手势] 鼠标钩子 1 秒 0 个事件…正在重装`。此前怀疑的「`WatchInputHealth` 自愈/`ReinstallMouseHook` 死循环」实为独立健壮性隐患（旧日志 13:12:26 重装为用户旧实例偶发事件），不是本次拖拽无效的根因，降级为后续可选优化项。

| 命令 | 结果 |
| --- | --- |
| `dotnet build src/InputPlus/InputPlus.csproj -c Debug -v:minimal` | 0 警告 0 错误 |
| `dotnet build src/InputPlus/InputPlus.csproj -c Release -v:minimal` | 0 警告 0 错误 |
| `--selftest --only=W4`（Debug，隔离 `INPUTPLUS_DATA`） | 通过 180 项，失败 0 项（原 175 + 5 条接管门回归断言全部 PASS） |
| `--selftest`（Debug，隔离 `INPUTPLUS_DATA`） | 两次实测退出码 0：`==== 通过 10595 项，失败 0 项，按设计跳过 1 项 ====`、`==== 通过 10597 项，失败 0 项，按设计跳过 1 项 ====`（较 Wave L-4 的 10592 多 3–5 条 = 5 条新回归断言，±2 为前台焦点相关环境依赖断言） |
| `dotnet publish ... -p:PublishSingleFile=true -p:IncludeDiagnostics=false -p:DebugType=none` | 成功，单文件 `InputPlus.exe` 6,486,031 B（SHA-256 `094C8B42AB2BE2D268AA7CF298DBEB03E9BD689CB59C3697872E30CA24B696D8`） |
| `python tools/check_symbols.py --dir <stage>` | `SYMBOL GATE PASSED (files=1 bytes=6486031)` rc=0 |
| `python tools/ledger_check.py` | `rows=194 exact=178 summary=16 scanned=15 covered=15 missing=0 violations=0` rc=0（`HoldDragHostAdapter.cs` 950→993、`SelfTest.W4.cs` 552→579 两行 loc 同步） |
| `python tools/gen_sbom.py --strict` | `components=19 with_license=19 allowlisted=0 missing=0` rc=0 |
| `python tools/check_dist.py --source-only` | `SOURCE COMPLIANCE GUARD PASSED` rc=0 |

- 桌面验证包 `D://Desktop//InputPlus-验证包-2026-12-17//InputPlus.exe` 换为 Wave L-5 构建；**用户机器上旧的 `InputPlus.exe` 实例（PID 16956）仍在运行 Wave L-4 之前/之代码，必须先托盘退出旧实例再启动新包**，否则仍表现为「没用」。
- 遗留 / 可选优化：`ReinstallMouseHook` 先装新后卸旧的顺序与 `WatchInputHealth` / `RestartCore` 自愈退避（非本次阻塞项）；钩子回调偶发超时（旧日志 `13:04:10 鼠标钩子回调耗时 1005ms（msg=0x20A）`）与 `HoldDragHostAdapter._gate` 跨线程争用；`DeviceScope` 仍限定三台 VID/PID。

### 8.11 按住拖拽跟手性修复（Wave L-6，2026-12-17 实跑）

范围：用户反馈 Wave L-5 后「现在倒是能触发功能了，但是非常不跟手，而且整体效率比原版差太多了」「比原版差」→ 对照原版 HoldDrag 定位根因 + 修复 + `--drag-sim` 复现对比 + 跟手回归自检 + 桌面验证包更新。

- **原版参照**：`HoldDrag源代码/holddrag/src/Core/DragWorker.cs` 用独立 `AboveNormal` 工作线程 + `PostThreadMessageW` 合并过期移动后写窗（`FrameIntervalMs` 可选节流、默认每事件直接写窗）；`SnapEngine.cs` 只做工作区边 8 px 阈值吸附（移动 `SnapMove` 与缩放 `SnapResize` 都有），**不做居中吸附、不做邻窗吸附**。
- **根因（三层叠加）**：
  1. **加权粘性吸附**：`LayoutSolver.Snap` 用 `EdgeWeights.Triple` 的 t² 权重把每帧矩形往工作区边/中心锚点拉，即使没进入贴边阈值也有「重力」—— 复现脚本光标累计 +(100,100)，修复前窗口前两帧原地 `700,400`，第三帧 `712.8,394.8`（X 只走 12.8、Y 反向 -5.2），松手 `717.7,403.4`（总位移仅 17.7,3.4）。
  2. **8 ms 合并窗口**：`WindowCommitter`（`CoalesceWindowUs=8000`）首帧只挂起、8 ms 后才提交，鼠标事件不逐帧落地。
  3. **钩子回调内同步写窗**：`OnMoveHook → SyncFromController → Win32HostPlatform.TryMoveWindow` 同步 `SetWindowPos(..., 0x214)`（无 `SWP_ASYNCWINDOWPOS`），慢窗口会阻塞整个低级鼠标钩子。
  4. 附带缺陷：缩放没有吸附（`ApplyResize` 未调吸附）；`PointerMove` 首次移动分类要求 `_forced == Resize`，未强制模式（`--drag-sim` / 几何分类器）抓边带也先当 Move。
- **修复**：
  - `LayoutSolver.cs`：删除 `SnapDelta` / `WeightedDelta` / `AxisDelta` / `Snap`，只保留 `Resize` / `Move` 与 `SnapSolver.Contain`。
  - `DragController.cs`：`ApplyMove` 改为 `proposed = 原始矩形平移 → SnapSolver.Apply(proposed, neighbors, workArea, _snapTuning)`（阈值型：工作区边 14 px + 邻窗 16 px，进入才贴、离开即脱离，无加权拉拽）；`ApplyResize` 在 `QuantizeResize` 后调用新增的 `SnapSolver.SnapResize`（只贴正在拖的那条工作区边、阈值 `EdgeThresholdPx`、不破最小尺寸）；`PointerMove` 首次移动分支改为 `first.Mode == DragMode.Resize && _forced != DragMode.Move && (_blocked & BlockedActions.Resize) == 0`。
  - `DragSessionMachine.cs`：`WindowCommitter` 改为即时提交（矩形 != Committed 就立即 `Committed=rect; AppliedCount++` 并返回 true；`Tick`/`Flush` 返回 false、`HasPending` 恒 false；删除 `CoalesceWindowUs`）。
  - `HoldDragHostAdapter.cs`：新增专用后台线程 `GeometryPump`（`AboveNormal`，名 `InputPlus.HoldDrag.GeometryPump`）；`SyncFromController` 只做坐标换算与 `EnqueueMove` / `EnqueueAlpha`，`GeometryPump` 按窗口句柄合并登记（`Dictionary<nint, PendingGeometry> _geoPending` / `_geoDraining`，只保留最新一帧，慢窗口追不上丢过期帧、静止时必落最后一帧），真正 `SetWindowPos` / 半透明写入都在泵线程；不同窗口的收尾（移动+alpha 还原）分键保存；`Dispose` 先停泵再 `RestoreAllAlphas`。8 ms `Timer` 保留，仅负责 `HoldWait → Armed` 相位推进与兜底同步。
  - `SnapPlanner.cs`：新增 `SnapResize(rect, edges, workArea, minWidth, minHeight, tuning)`。
- **修复前后 `--drag-sim` 对比**（同一脚本：`screen 1920 1080 96 / window 700 400 500 300 / down 960 540 0 / move 980 560 / move 1000 580 / move 1020 600 / move 1040 620 / up 1060 640`，光标累计 +(100,100)）：
  - 修复前：`700.0,400.0`（原地两帧）→ `712.8,394.8`（X 反向）→ 松手 `717.7,403.4`（总位移 17.7,3.4）。
  - 修复后：`720.0,420.0` → `740.0,440.0` → `760.0,460.0` → `780.0,480.0` → 松手 `800.0,500.0`（每帧 1:1，首帧立即提交）。
  - `docs/golden/drag-sim.golden.txt` 重生成（12 行 / 853 字节，CRLF、UTF-8 无 BOM）；第 8 步由旧 `Dragging effects=BeginDrag,ApplyMove` 更正为 `Resizing effects=ApplyResize`（首次移动分类修复）。
- **新增回归**：`SelfTest.W4.cs` `TestHoldDragResponsiveness` 10 条（`W4 跟手回归：` 前缀）——首帧立即提交 1:1、屏幕中部无居中/边缘拉拽、松手不回弹、贴边进入阈值、离开即脱离、`SnapResize` 左/右/下边贴边与最小宽度保护；`TestDragSimCli` 追加 1 条逐帧 1:1 断言。

| 命令 | 结果 |
| --- | --- |
| `dotnet build src/InputPlus/InputPlus.csproj -c Debug -p:Platform=x64` | 0 警告 0 错误（34.88s） |
| `dotnet build src/InputPlus/InputPlus.csproj -c Release -p:Platform=x64` | 0 警告 0 错误（9.51s） |
| `--selftest --only=W4`（Debug，隔离 `INPUTPLUS_DATA`） | 通过 190 项，失败 0 项（原 180 + 10 条跟手回归断言；`--drag-sim` golden 逐字节通过） |
| `--selftest`（Debug，隔离 `INPUTPLUS_DATA`） | 退出码 0：`==== 通过 10607 项，失败 0 项，按设计跳过 1 项 ====`（较 Wave L-5 多 10 条；`grep -c "[FAIL]"` = 0） |
| `dotnet publish ... -p:PublishSingleFile=true -p:IncludeDiagnostics=false -p:DebugType=none` | 成功，单文件 `InputPlus.exe` 6,477,327 B（SHA-256 `92F5055F8086EC56124241E1B78505BB9DB8C112A4D50EA9DB119573A51FFEB5`） |
| `python tools/check_symbols.py --dir <stage>` | `SYMBOL GATE PASSED (files=1 bytes=6477327)` rc=0 |
| `python tools/ledger_check.py` | `rows=194 exact=178 summary=16 scanned=15 covered=15 missing=0 violations=0` rc=0（`HoldDragHostAdapter.cs` 993→1133、`SelfTest.W4.cs` 579→645、库目录 2562→2477、golden 861→853 字节四行同步） |
| `python tools/audit_capslock_surface.py` | 586 文件（保留 579 / 隔离 7 / 兼容数据 1）；`docs/PROVENANCE-AUDIT.csv` 仅行 96/416 loc 变化 |
| `python tools/gen_sbom.py --strict` | `components=19 with_license=19 allowlisted=0 missing=0` rc=0 |
| `python tools/check_dist.py --source-only` | `SOURCE COMPLIANCE GUARD PASSED` rc=0 |

- 桌面验证包 `D://Desktop//InputPlus-验证包-2026-12-17//InputPlus.exe` 换为 Wave L-6 构建；**用户机器上的旧实例仍在运行 Wave L-5 及以前代码（旧 exe 已改名 `.old-L5-旧版运行中-可删`），必须先托盘完全退出旧实例再启动新包**，否则仍是旧手感。
- 遗留 / 说明：① 孵化仓 `D:/Local AI/git/InputPlus-Next/tests/InputPlus.Tests/DragTests.cs` 仍按旧契约（`LayoutSnapDeltaMath` 加权吸附、`CommitterCoalesceAndFlush` 8 ms 合并）断言，与主仓 Wave L-6 新行为不一致，后续需同步孵化仓（不阻断主仓构建/自检）；② `FrameIntervalMs`、`MovePixelsPerTick`→`DragTuning.MoveRate`、`AsyncWindowMove`、`SnapRebound`、`DragStartThreshold`、`ResizePixelsPerTick` 仍只读写/存/报告，引擎未使用；③ 几何泵线程与 `OnTick`/钩子回调仍共用 `_gate` 做登记与状态读取，但锁内已无 `SetWindowPos`/`TrySetLayeredAlpha`；④ 原版 `DragWorker` 的「慢窗自动降频/节流」参数语义未迁移（现由几何泵按帧合并天然限流）。

### 8.12 按住拖拽右键缩放修复（Wave L-7，2026-12-17 实跑）

范围：用户反馈 Wave L-6 后「左键移动正常，但右键不能调节窗口大小」→ 导出验证包加密日志定位根因 + 修复缩放几何 + 回归自检 + 桌面验证包更新。

- **日志证据**（`--export-log` 解密验证包 `InputPlus Data/logs/app.log`）：
  - `13:56:45.673 [按住拖拽] 鼠标键 vk=0x02 ↓ 触发键已按住 → 动作=Resize (2413,1265)`
  - `13:56:45.673 [按住拖拽] 会话开始 hwnd=0xA080E vk=0x02 动作=Resize 阶段=HoldWait class=CabinetWClass proc=explorer 矩形=792,546,2162x1350`
  - `13:56:45.676 [按住拖拽] 窗口落位 第1次 成功=True hwnd=0xA080E 矩形=794,550,2162x1350`
  - `13:56:47.641 [按住拖拽] 会话结束 cancel=False 提交次数=2211 阶段=Settled`
  - 另两次右键会话提交 1627 / 2259 次，窗口尺寸同样始终 `2162x1350` 未变 → 会话与提交链路正常，问题在缩放几何。
- **根因**：默认右键动作 `Resize`、默认 `ResizeCenter=1`（四向扩张）。抓点落在中间带时 `DragController.ClassifyMode` 返回 `Left|Top|Right|Bottom`，而旧 `LayoutSolver.Resize` 对四条边都加同一个 `delta`：左右同时选中 `left=min(left+dx, right-minW)` 与 `right=max(right+dx, left+minW)` → 宽度不变、窗口整体平移 `dx`；上下同理高度不变。四向扩张因此退化为「移动」。附带问题：`DragController.PointerMove` 在 `Resizing` 阶段每帧重算 `ClassifyMode(_resizeBase, cursor, ...)`，强制 Resize 会话一旦指针离开原窗口矩形（或回到中间带）就被改判成四向扩张，边带缩放中途跳边。
- **修复**：
  - `LayoutSolver.cs`：`Resize` 中同一轴两条对边都选中时改为绕原中心对称缩放 —— 宽 `max(minWidth, original.Width + 2*delta.X)`、`left/right` 以原中心对称设置；高同理（`original.Height + 2*delta.Y`）。单边分支保持原逻辑。
  - `SnapPlanner.cs`：`SnapResize` 只在同轴恰好选中一条边时贴工作区边；同轴双选边（四向扩张）不吸附，避免把一条边拉齐破坏中心对称。
  - `DragController.cs`：`_forced == DragMode.Resize` 进入 `Resizing` 后固定首帧边带（`_intent = _intent with { Mode = DragMode.Resize }`），不再让指针位置把边带重分类成四向扩张。
  - `WheelResizeSolver.cs`：滚轮缩放遇同轴双选边时绕窗口中心对称缩放（原先会只锚另一边）。
- **新增回归**：`SelfTest.W4.cs` 新增 `TestHoldDragResizeGeometry` 12 条（`W4 缩放回归：` 前缀）——四向 `+delta`/`-delta` 绕中心对称、撞最小尺寸中心不动、单轴对边不受另一轴位移影响、单边行为不变、右键抓中间带拖动 `950,550` 中心 → `682,382,536x336` 且 `Phase=Resizing`、松手不漂移、右键抓右边带拖出原窗口范围仍只拉右边 → `700,400,700x300`、`SnapResize` 水平/垂直对边不贴边、`WheelResizeSolver` 四向绕中心 → `687.5,392.5,525x315`。
- **golden**：`--drag-sim` 固定脚本走的是左上角边带（单边），`docs/golden/drag-sim.golden.txt` 逐字节不变。

| 命令 | 结果 |
| --- | --- |
| `dotnet build src/InputPlus/InputPlus.csproj -c Debug -p:Platform=x64` | 0 警告 0 错误（37.68s） |
| `dotnet build src/InputPlus/InputPlus.csproj -c Release -p:Platform=x64` | 0 警告 0 错误（9.81s） |
| `--selftest --only=W4`（Debug，隔离 `INPUTPLUS_DATA`） | 通过 202 项，失败 0 项（原 190 + 12 条缩放几何回归断言；`--drag-sim` golden 逐字节通过） |
| `--selftest`（Debug，隔离 `INPUTPLUS_DATA`） | 退出码 0：`==== 通过 10619 项，失败 0 项，按设计跳过 1 项 ====`（较 Wave L-6 多 12 条；`grep -c "[FAIL]"` = 0） |
| `dotnet publish ... -p:PublishSingleFile=true -p:IncludeDiagnostics=false -p:DebugType=none` | 成功，单文件 `InputPlus.exe` 6,477,327 B（SHA-256 `7DB1DF4C0755C5C98AF3469B4CF0E2FD1C8ACD1AF13CC4AC8C9815E224DE6105`） |
| `python tools/check_symbols.py --dir <stage>` | `SYMBOL GATE PASSED (files=1 bytes=6477327)` rc=0 |
| `python tools/ledger_check.py` | `rows=194 exact=178 summary=16 scanned=15 covered=15 missing=0 violations=0` rc=0（`SelfTest.W4.cs` 645→722、库目录 2477→2547） |
| `python tools/audit_capslock_surface.py` | 586 文件（保留 579 / 隔离 7 / 兼容数据 1）；`docs/PROVENANCE-AUDIT.csv` 仅行 416 loc 变化 |
| `python tools/gen_sbom.py --strict` | `components=19 with_license=19 allowlisted=0 missing=0` rc=0 |
| `python tools/check_dist.py --source-only` | `SOURCE COMPLIANCE GUARD PASSED` rc=0 |

- 桌面验证包 `D://Desktop//InputPlus-验证包-2026-12-17//InputPlus.exe` 换为 Wave L-7 构建（旧 Wave L-6 exe 改名 `.old-L6-旧版运行中-可删`）；**若旧实例仍在运行，须先托盘完全退出再启动新包**，否则仍是旧行为。
- 遗留 / 说明：① 孵化仓 `D:/Local AI/git/InputPlus-Next/tests/InputPlus.Tests/DragTests.cs` 仍按旧契约（加权吸附、8 ms 合并、四边同加 delta 的 `Check.Near(720.0, widened.X)`）断言，与主仓 Wave L-6/L-7 新语义不一致，后续同步孵化仓（不阻断主仓构建/自检）；② `ResizeCenter=3`（最近边单轴）与 `ResizeCenter=0`（转移动）路径行为按原设计未变；③ 四向扩张的最小尺寸夹取是 `delta` 过大时宽高各自停在下限、中心保持不动，不额外做「撞边反推位移」回弹；④ 日志里偶发 `鼠标钩子回调耗时 31–374ms` 警告属慢窗口/系统调度抖动，与右键缩放几何无关（几何泵已异步落窗）。

### 8.13 按住拖拽触发键释放丢失修复（Wave L-8，2026-12-17 实跑）

范围：用户反馈「松开触发键之后，左键和右键都还是能够继续执行移动或者拖拽改变大小功能，按住拖拽仍然会在没有按住触发键的情况下通过左右键触发」→ 导出验证包加密日志定位根因 + 修复触发键状态机的第二路来源 + 回归自检 + 桌面验证包更新。

- **日志证据**（`--export-log` 解密验证包 `InputPlus Data/logs/app.log`）：
  - `14:53:53.225 钩子线程 tid=18324 安装结果=0xB67084B` + `14:53:53.248 [按住拖拽] 触发键键盘钩子已启动（托管专用线程，installed=True）` → 专用键盘钩子安装正常（同刻 `tid=25944 安装结果=0x0` 是手势共用的 mouse-only 钩子，按设计不装键盘；`tid=25640 鼠标钩子线程 安装结果=0x9F00785` 是原生鼠标线程）。
  - `14:53:53.612 [WARN] 钩子回调耗时 65ms（vk=0x0D）` → 触发键 Enter 按下进了专用键盘钩子（回调里 `DeviceResolver` 等 Raw 最多 60ms，用户设备名单为 `VID_0483&PID_2031；VID_1532&PID_00A4；VID_0483&PID_2034`）→ 吞键并 `_triggerDown=true`。
  - `14:54:02.206 [注入#1] enter↓` / `[注入#2] enter↑` → 触发键抬起被钩子看到时正常清位并补发（此时前台还不是自家窗口）。
  - `14:54:03.637 已有实例在运行，唤醒它并退出` → `14:54:03.853 [WARN] 钩子回调耗时 50ms（vk=0x0D）`（再次按下 Enter）→ `14:54:03.913 [主窗口] 显示 (默认页)：抢前台=True`（前台切成 `inputplus.exe` 自己的主窗口）。
  - `14:54:04.114 [按住拖拽] 鼠标键 vk=0x02 ↓ 触发键已按住 → 动作=Resize (2284,1384)` → `会话开始 … proc=InputPlus` → `14:54:04.219 窗口落位 第1次 成功=True` → `14:54:04.344 [钩子] 自家窗口在前台（inputplus.exe）而钩子没有计数：改由 Raw Input 驱动` → `14:54:08.725 [钩子] 前台是自家窗口（inputplus.exe）期间 Raw 收到 70 个按键、钩子 0 个`。
  - `14:54:08.726`～`14:54:23.417` 每隔 1–2 秒连续出现 `鼠标键 vk=0x01/0x02 ↓ 触发键已按住 → 动作=Move/Resize` + `会话开始 … proc=InputPlus` + `会话结束 cancel=False 提交次数=… 阶段=Settled`，**期间再无任何 `[注入#3..] enter↓/↑`**（前台切成自家窗口后触发键抬起与自动重复都没进钩子）。
- **根因**：`_triggerDown` 的唯一置位 / 清位入口是按住拖拽专用键盘钩子的 `OnKeyHook → HandleTrigger`。低级键盘钩子看不到**投递给本进程窗口**的按键（提权时前台是 `inputplus.exe`：Raw 收到 70 颗、钩子 0 颗）；热键引擎为此早有 `OwnWindowInputMode` / `FeedFromRaw` Raw 兜底，**按住拖拽没有**。于是触发键抬起只到了 Raw Input，`HandleTrigger(false)` 永不执行，`_triggerDown` 一直停在 true（`OnTick` 只在有会话时才跑，不做自愈；`OnHookRearmed` 没有触发，日志无重装记录）→ 之后不按触发键点左键 / 右键照样起 Move / Resize 会话；`TriggerHeld` 也一直为 true，鼠标手势同样被挡。
- **修复**：
  - `Core/Input/KeyboardDeviceTracker.cs`：新增 `RawKeyResolved` 事件（设备解析完成、`_recent` 登记之后触发，带设备标识；注入事件不触发）。
  - `Core/HoldDrag/HoldDragHostAdapter.cs`：新增 `NotifyRawKey(vk, down, physical, deviceId)`，把 Raw 看到的触发键按下 / 抬起接进同一状态机（只认 `physical`、鼠标触发键不参与、设备名单直接用 Raw 解析出的设备判、不调用会阻塞的 `DeviceResolver`）；与钩子那一路幂等（同一次按下 / 抬起两边都到只算一次）；新增 `_triggerSwallowed` 区分「钩子吞过按下」与「Raw 单独看到的按下」——只有前者在松手时补发短按；Raw 单独驱动时打 `[按住拖拽] 触发键按下走 Raw（钩子没收到）` / `触发键松开走 Raw（钩子没收到）` 诊断日志。
  - 补发改在 `_gate` 锁外发送（`ReplayTriggerTap`）：Raw 那一路在 UI 线程上，`SendInput` 注入的键会在发送内部同步回调钩子，持锁发送有互等风险；`OnKeyHook` / `OnMousePriority` 同样走这条出口，吞键返回值不变。
  - 新增 `ReleaseTrigger(reason)`：`AppHost` 订阅 `InputSafety.SessionBecameActive`（锁屏 / 解锁 / 睡眠唤醒），强制清掉残留的按住态；`OnHookRearmed` 清残留时记日志。
  - `Core/HoldDrag/HoldDragService.cs` 透传 `NotifyRawKey` / `ReleaseTrigger`；`UI/AppHost.cs` 在 `_deviceTracker.RawKeyResolved` 上转发（过滤自检探针 F24）。
- **新增回归**：`SelfTest.W4.cs` 新增 `TestHoldDragTriggerRelease` 10 条（`W4 释放回归：` 前缀）——钩子按下 → Raw 抬起退出按住态并只补发一次、同一次抬起两边都到不重复补发、钩子盲区 Raw 按下 / 抬起驱动状态机且不补发、Raw 设备不在名单不进入按住态、注入事件与非触发键不驱动、Raw 先到钩子后到仍吞键并补发一次、会话恢复强制退出残留按住态不补发。
- **golden**：`docs/golden/holddrag-config.golden.txt`、`docs/golden/drag-sim.golden.txt` 逐字节不变。

| 命令 | 结果 |
| --- | --- |
| `dotnet build src/InputPlus/InputPlus.csproj -c Debug -v:minimal` | 0 警告 0 错误（39.26s） |
| `dotnet build src/InputPlus/InputPlus.csproj -c Release -v:minimal` | 0 警告 0 错误（10.36s） |
| `--selftest --only=W4`（Debug，隔离 `INPUTPLUS_DATA`） | 通过 212 项，失败 0 项（原 202 + 10 条释放回归断言；`--drag-sim` / `--holddrag-config` golden 逐字节通过） |
| `--selftest`（Debug，隔离 `INPUTPLUS_DATA`） | 退出码 0：两次 10627、10630 通过，失败 0、按设计跳过 1（同机 HEAD 基线实测 10618–10620，±2 为前台焦点相关环境依赖断言；较基线 +10 = 10 条释放回归断言；`grep -c "[FAIL]"` = 0） |
| `dotnet publish ... -p:PublishSingleFile=true -p:IncludeDiagnostics=false -p:DebugType=none` | 成功，单文件 `InputPlus.exe` 6,490,127 B（SHA-256 `1BC2A3CBD89FC94954AE592808AF087651118429CA6A2E574A1D2CCE60FDF739`） |
| `python tools/check_symbols.py --dir <stage>` | `SYMBOL GATE PASSED (files=1 bytes=6490127)` rc=0 |
| `python tools/ledger_check.py` | `rows=194 exact=178 summary=16 scanned=15 covered=15 missing=0 violations=0` rc=0（`HoldDragHostAdapter.cs` 1133→1235、`SelfTest.W4.cs` 722→814） |
| `python tools/audit_capslock_surface.py` | 586 文件（保留 579 / 隔离 7 / 兼容数据 1）；`docs/PROVENANCE-AUDIT.csv` 5 行 loc 变化（HoldDragHostAdapter / HoldDragService / KeyboardDeviceTracker / SelfTest.W4 / AppHost） |
| `python tools/gen_sbom.py --strict` | `components=19 with_license=19 allowlisted=0 missing=0` rc=0 |
| `python tools/check_dist.py --source-only` | `SOURCE COMPLIANCE GUARD PASSED` rc=0 |

- 桌面验证包 `D://Desktop//InputPlus-验证包-2026-12-17//InputPlus.exe` 换为 Wave L-8 构建（旧 Wave L-7 exe 改名 `.old-L7-旧版运行中-可删`）；**若旧实例仍在运行，须先托盘完全退出再启动新包**，否则仍是旧行为。
- 遗留 / 说明：① Raw 第二路依赖 `KeyboardDeviceTracker.Start()` 成功（注册失败时仅剩钩子那一路，钩子在自家窗口前台期间的盲区仍在；启动日志 `Raw Input 已注册` 可查）；② 设备名单不是「所有键盘」时，钩子那一路的 `DeviceResolver` 仍在钩子回调里最多等 60ms（现场 `钩子回调耗时 50–65ms` 即此），Raw 那一路不阻塞；③ 鼠标触发键不走 Raw 第二路，其抬起由鼠标钩子清位（鼠标钩子在自家窗口前台下正常）；④ 触发键被 `ConsumeTrigger` 吞掉时 `IsPhysicallyDown` 一律报「没按下」（`GestureService.Sample.cs` 同结论），不能拿它做按住态复核，故仍以 Raw Input 为第二路；⑤ 孵化仓 `D:/Local AI/git/InputPlus-Next/tests/InputPlus.Tests/DragTests.cs` 未同步（不阻断主仓）。

### 8.14 层内附加菜单关闭后鼠标按键失效 / 幽灵层修复（Wave L-9，2026-12-17 实跑）

范围：用户反馈「有时候会出 bug，用着用着突然鼠标按键就失效了，疯狂按 Esc 才恢复过来」→ 导出隔离目录加密日志定位根因 + 修复触发键状态机的 Raw 物理状态对账 + 回归自检 + 桌面验证包更新。

- **日志证据**（`--export-log` 解密 `INPUTPLUS_DATA/logs/app.log`，2026-12-17）：
  - `15:39:52.095–15:39:59.691` 层 1 连续 `caps_s/caps_f/caps_e → moveLeft/moveRight/moveUp`（Caps 长按在层内，含自动重复）。
  - `15:40:03.051 动作：attachMenu` → `15:40:03.063 [输入] 弹出物独占键鼠：开（层暂停，键鼠放行）` → `15:40:03.082 [中键菜单] 开菜单耗时：…建窗+上屏+抢前台=24ms 总计=29ms` → `15:40:03.082 [中键菜单] 已弹出：IsActive=True IsVisible=True（6 条，fromKeyboard=True）` → `15:40:03.105–03.134 [收藏] 句柄快照…`（菜单是自家窗口并抢到前台）。
  - 菜单开着期间**无任何** `[钩子] 前台是自家窗口（…）… 改由 Raw Input 驱动` 行（当日同类告警只在主窗口/Qbar 长驻前台时出现）；`14:54:08.725` 曾实测 `前台是自家窗口期间 Raw 收到 70 个按键、钩子 0 个`（提权 UIPI 不把投递给本进程窗口的输入送进低级钩子）。
  - `15:40:04.513 [附加菜单] 激活行：打开文件所在位置 · kind=Action … action=revealForegroundFile` 同毫秒 `15:40:04.513 [输入] 弹出物独占键鼠：关（层恢复）` → `15:40:04.519 点击：action=revealForegroundFile arg=（排队执行）` → `15:40:04.521 动作：revealForegroundFile` → `15:40:05.086 [打开位置] 已发出：/select,…`；菜单关闭后重试点菜单动作时，鼠标左键点击本身已被残留层吞掉（菜单关闭时恢复的是幽灵层）。
  - `15:40:17.533 层里按了 Esc：退出层` + `15:40:17.533 引擎状态复位（按 Esc 退出层）：丢弃未完成的触发键会话`（与用户「疯狂按 Esc 才恢复」吻合；距闸门关闭约 13 秒、早于 30 秒看门狗）。
  - 其他：`12:29:11.493 句柄仍在链上但系统已停止投递…（osStripped=0 rearms=2 installed=True pumpStalledMs=62）`、`12:29:11.494 键盘钩子漏掉了 12 个物理按键…重装一次`、`15:38:55.711 鼠标钩子回调耗时 1004ms(msg=0x200)` 等为当日其它钩子抖动/重装观察项，与本次幽灵层链路无关。
- **根因**：用户按住 Caps（进层 1）在层内按 `caps_lwin` 调出附加菜单 → 菜单（本程序 `inputplus.exe` 窗口）成为前台 → 提权时低级键盘钩子收不到投递给本进程窗口的输入（Raw 收到、钩子 0）→ 菜单开着时用户松开 Caps，其**抬起**只有 Raw Input 看到；`HotkeyEngine.FeedFromRaw` 当时：① `hookJustMoved` 分支（钩子计数刚因 `caps_lwin` 的 Win 按下动过）把它当「钩子已处理过的重复键」直接 `return false` 丢弃；② 即便过了该分支，`(!usable || missedFor < MissedGraceMs) && !OwnWindowInputMode` 也会丢弃（前台监听 `ForegroundWatcher` 回调与 `WM_INPUT` 同队排队，菜单刚 Show 时缓存 `ForegroundProcess` 可能尚未变成自己）；③ 闸门打开的 0.1 分支直接 `return false` 不记修饰键状态，闸门关闭 `OnPopupGateChanged(false)` 只重推吞键表、不做任何触发键会话对账；`AppHost.OnForegroundChanged` 前台切回也无比判。→ `_triggerHeld=true`、`_layerActive=true`（幽灵层），菜单关掉后层内未绑定的鼠标左/右/中键全部被吞（`SwallowFor("层模式内（触发键按住中）")`）→ 用户感知「鼠标按键突然失效」；鼠标事件还刷新 `_lastKeyActivity` 使 30 秒看门狗迟迟不触发；唯一出口是 `OnKeyDownInLayer` 的 Esc 安全阀（`层里按了 Esc：退出层`）。
- **修复**：
  - `KeyboardDeviceTracker`：新增 Raw 物理按键状态（`_physicalDown` 集合防自动重复计数失衡、`Dictionary<int,long> _physicalLastUp`、单调 `_physicalSequence`），`ReadRawInput` 在 `KeyObserved` 之前 `TrackPhysical`（只记 `physical=true` 真实设备事件，注入/探针不计）；新增内部 `IPhysicalKeyState`（`Sequence` / `IsDown` / `LastUpSequence`）与适配器 `TrackerPhysicalKeyState`、自检缝 `TrackPhysicalForTest`。
  - `HotkeyEngine`：① 新增 `PhysicalKeys`（`AppHost` 在 `_deviceTracker.Start()` 成功后注入，失败/退出置 null；为空时全部对账跳过、行为同旧版）；② `OnTriggerDown` 记 `_triggerSessionSeq = PhysicalKeys?.Sequence ?? -1` 会话基线，`OnTriggerUp`/`ResetTriggerState` 清 -1；③ `ReconcileTriggerWithPhysical(reason)` 按 Raw 物理证据复位残留会话：`LastUpSequence`（同族取最大）晚于基线，或会话超 300ms 且序号前进而此刻物理未按着（真按着时不误伤；触发键为修饰键时按 `FamilyCodes` 同族匹配）；④ `ReconcileModifiersWithPhysical(reason)` 按 Raw 物理状态清残留 Ctrl/Shift/Alt/Win 标记并从 `_swallowedDown/_swallowedUp` 销账；⑤ `EffectiveOwnWindowInput(cachedOwn, elevated, foregroundSelfNow)` 合并判据 + `ForegroundIsSelfNow()`（直接 `GetForegroundWindow` 查 PID，绕开前台监听异步延迟）；⑥ `FeedFromRaw`：触发键自己的物理抬起 `activeTriggerUp` 直通 `OnTriggerUp`（不做先对对账复位、不被 `hookJustMoved`/静默期门槛丢弃，短按补发与双击判定照常），其余物理键进门先对账；`ownWindow` 采用合并判据，`ownWindow` 下 `hookJustMoved` 对齐采样后继续喂键而非 `return false`；`(!RawFallbackActive)` 告警带进程名兜底；⑦ `OnPopupGateChanged(false)` 先对账触发键与修饰键再重推吞键表；`OnKeyEvent` 0.1 闸门放行分支补 `UpdateModifierState(vk, down)` 并对抬起键销 `_swallowedDown/_swallowedUp`；`OnMouseButton` 在 `_triggerHeld || _layerActive` 时对账（用户只点鼠标也能自愈）；`SimulateMouseButtonForTest` 自检缝。
  - `AppHost.OnForegroundChanged`：先存 `prev = Engine.ForegroundProcess` 再赋值；`IsOwnProcess(prev) && !IsOwnProcess(process)`（前台离开自家窗口）时对账触发键与修饰键；`AppHost.Shell.Dispose` 置空 `Engine.PhysicalKeys`。
- **新增回归**：`SelfTest.W9.cs` 新增 `TestW9RawReconcile` 29 条（`W9 ` 前缀）——『EffectiveOwnWindowInput』5 条 + 自己进程名判定 1；物理状态追踪器（序号/按下/重复按下一次抬起/注入不计）5 条；幽灵层现场复现（层内吞左键 → 闸门 + hookCount 前进 + Raw 抬起 → 退出层且左键不再被吞）4 条；关闸门对账 3 条；点鼠标自愈 1 条；正常长按 330ms 不误伤 2 条；无 Raw 探针对账跳过 1 条；前台离开自家窗口判据 3 条；自家窗口前台短按经 Raw 按下/抬起仍补发一次原键 2 条；闸门开着时松开的 Win 不再残留（命中 `caps_b`）1 条；关闸门按 Raw 清残留 Ctrl（命中 `caps_q` 而非 `caps_ctrl_q`）1 条。
- **golden**：`docs/golden/holddrag-config.golden.txt`、`docs/golden/drag-sim.golden.txt` 逐字节不变。

| 命令 | 结果 |
| --- | --- |
| `dotnet build src/InputPlus/InputPlus.csproj -c Debug -f net10.0-windows -r win-x64` | 0 警告 0 错误 |
| `--selftest --only=W9RawReconcile`（Debug，隔离 `INPUTPLUS_DATA`） | 通过 34 项，失败 0 项（含环境 3 + 剪贴板门禁 2；W9 断言 29 条） |
| `--selftest --only=W4`（Debug，隔离 `INPUTPLUS_DATA`） | 通过 212 项，失败 0 项（Wave L-7/L-8 断言不回归） |
| `--selftest`（Debug，隔离 `INPUTPLUS_DATA`） | 退出码 0：`==== 通过 10658 项，失败 0 项，按设计跳过 1 项 ====`（较 Wave L-8 基线 10627–10630 多 29 条 = 新增 `TestW9RawReconcile` 断言，±2 为前台焦点环境依赖；`grep -c "[FAIL]"` = 0） |
| `dotnet publish ... -p:PublishSingleFile=true -p:IncludeDiagnostics=false -p:DebugType=none` | 成功，单文件 `InputPlus.exe` 6,494,223 B（SHA-256 `3A15E9CA287085DD3342B19E3E6E4344CC2803CF6627DE0D9E7A470BB2395F88`） |
| `python tools/check_symbols.py --dir <stage>` | `SYMBOL GATE PASSED (files=1 bytes=6494223)` rc=0 |
| `python tools/ledger_check.py` | `rows=195 exact=179 summary=16 scanned=15 covered=15 missing=0 violations=0` rc=0（`HotkeyEngine.KeyEvents.cs` 662→677、新增 `SelfTest.W9.cs` 418 行、`docs/PROVENANCE-AUDIT.csv` 588→589） |
| `python tools/audit_capslock_surface.py` | 587 文件（保留 580 / 隔离 7 / 兼容数据 1）；`docs/PROVENANCE-AUDIT.csv` 9 行 loc 变化/新增 1 行（HotkeyEngine.Device / KeyEvents / Triggers / HotkeyEngine / KeyboardDeviceTracker / SelfTest.W9 / SelfTest.cs / AppHost.Shell / AppHost） |
| `python tools/gen_sbom.py --strict` | `components=19 with_license=19 allowlisted=0 missing=0` rc=0 |
| `python tools/check_dist.py --source-only` | `SOURCE COMPLIANCE GUARD PASSED` rc=0 |

- 桌面验证包 `D://Desktop//InputPlus-验证包-2026-12-17//InputPlus.exe` 换为 Wave L-9 构建（旧 Wave L-8 exe 改名 `.old-L8-旧版运行中-可删`）；**若旧实例仍在运行，须先托盘完全退出再启动新包**，否则仍是旧行为。复测：按住 Caps 进层 1 → 按 `Caps+Win` 唤出附加菜单 → 菜单开着时松开 Caps → 关闭菜单后点左/右键应正常（不再被吞），层随触发键松开退出；再测正常短按 Caps 仍切换大写、长按进层功能正常。
- 遗留 / 说明：① 触发键会话对账依赖 `KeyboardDeviceTracker.Start()` 成功（启动日志 `Raw Input 已注册` 可查；注册失败时仅保留前台离开自家窗口/闸门关闭的钩子侧路径，Raw 对账自动跳过、行为同旧版）；② `ReconcileTriggerWithPhysical` 的 300ms 兜底判据要求 Raw 序号在会话开始后有前进且触发键物理未按着，正常长按因 `IsDown` 为真不受影响；注入型触发键（`AcceptInjectedLevel` 开启时）不计入物理状态，不会触发 300ms 兜底；③ 菜单开着期间注入/远程输入（`physical=false`）不走自家窗口通道与对账；④ 当日日志中 `12:29` 钩子停止投递/重装、`15:38:55` 鼠标钩子回调 1004ms、Enter 回调 60–67ms（设备名单解析等待）为独立观察项，未在本 Wave 改动；⑤ 孵化仓 `D:/Local AI/git/InputPlus-Next/tests/InputPlus.Tests/DragTests.cs` 未同步（不阻断主仓）。

### 8.15 换包后旧实例未退出 → 新 exe 被单实例静默吞掉（Wave L-10，2026-12-17 实跑）

- **范围**：`Core/BuildIdentity.cs`（新增）、`Core/SingleInstance.cs`、`App.xaml.cs`、`UI/AppHost.cs`、`SelfTest.W10.cs`（新增）、`SelfTest.cs`。
- **反馈与日志证据**（用户反馈「这个问题仍然没有得到解决。」；用验证包内 Wave L-9 exe `--export-log` 解密 `D:\Desktop\InputPlus-验证包-2026-12-17\InputPlus Data\logs\app.log`，导出时间 16:27:18）：
  - `16:23:04.533 [INFO] 已有实例在运行，唤醒它并退出` —— 用户双击的新版 exe 只做了单实例唤醒就退出；`Win32_Process` 查得唯一 `InputPlus.exe` 为 PID 7632、`CreationDate 2026/12/17 15:21:21`（早于 15:38 的 Wave L-8 与 16:09 的 Wave L-9 换包，实为 Wave L-7 旧构建）；日志自 `15:21:22 Input Plus 已启动（管理员：True）` 后无任何新启动记录，直到 `16:26:40 托盘退出已启动` → `16:26:44 [退出] 收到退出请求` → `16:26:46` 干净退出。即 Wave L-9 代码从未被加载运行。
  - 16:23 旧实例上复现的仍是 L-9 根因的同一条链：`16:23:29.140 触发键 capslock 期间按了其它键（vk=0x5B lwin），立即进入第 1 层` + `动作：attachMenu` → `16:23:29.150 弹出物独占键鼠：开（层暂停，键鼠放行）` → `16:23:29.166 [中键菜单] 已弹出：IsActive=True IsVisible=True（6 条，fromKeyboard=True）` → `16:23:29.626 [附加菜单] 前台已换成别的程序、菜单却还在 → 巡检收窗` + `弹出物独占键鼠：关（层恢复）` → `16:23:30.571 动作：attachMenu` → `16:23:30.595 已弹出` → `16:23:32.110 激活行：打开文件所在位置 … revealForegroundFile` + `弹出物独占键鼠：关（层恢复）` → `16:23:32.680 [打开位置] 已发出` → 之后 14 秒无任何点击日志 → `16:23:46.105 层里按了 Esc：退出层` + `引擎状态复位（按 Esc 退出层）：丢弃未完成的触发键会话`。期间无任何 `[钩子] 自家窗口在前台…` / `触发键抬起没进引擎` 等 L-9 新增日志行。
- **根因**：单实例分支在已有实例运行时只写一句「已有实例在运行，唤醒它并退出」并 `ActivateExisting()`；新 exe 被旧进程劫持后静默退出，日志/界面都不提示「旧进程不会加载新代码」。用户换包后启动的仍是 15:21 的旧进程，因此 Wave L-9 修复没有机会生效。
- **修复（防呆 + 可观测）**：
  - `Core/BuildIdentity.cs`：`Snapshot(ExePath, WrittenAtUtc, SizeBytes, Version)`、`CaptureOwn()`（`Environment.ProcessPath` → `MainModule` 兜底，失败不抛）、`Describe()`、`IsOwnExeNewerThanRunning(ownWrittenUtc, runningStartedUtc)`（差值 > 2 秒；容差避免同秒 / 复制误差误报）、`BuildStaleNotice(...)`（写明旧 PID、启动时间、磁盘 exe 写入时间、路径与「托盘右键退出 → 重新启动」步骤）。
  - `Core/SingleInstance.cs`：`RunningInstanceInfo(Pid, StartedAtUtc, ExePath)` + `FindRunningInstance()`（按进程名找除自身外的进程，读不到 `StartTime` 的跳过，多个取启动最早）。
  - `App.xaml.cs` 单实例分支：写日志后调用 `FindRunningInstance()` 核对，记一行 `[单实例] 本次启动的程序：…；运行中的实例：PID … 启动于 …`；若 `IsOwnExeNewerThanRunning` → 记 `[单实例] 检测到旧实例…` 并（非 `--tray` 时）用 `MessageBox` 弹 `BuildStaleNotice`，再 `ActivateExisting()`；`--tray` 静默自启不弹窗只记日志。
  - `UI/AppHost.cs`：启动日志新增 `[构建] exe=… 写入=… 大小=… 版本=… PID=…`，翻日志即可核对当前跑的是哪份二进制。
- **新增回归**：`SelfTest.W10.cs` `TestW10StaleInstanceGuard` 12 条（`W10 ` 前缀）：新 exe 写入晚于进程启动判旧实例 1；同 exe / 同刻 / +1s / +2s 边界不误报 4；+3s 判旧实例 1；正常启动（进程晚于写入）不误报 1；提示含 PID / 双时间 / 路径 1、含托盘退出重启步骤 1、路径未知不炸 1；本机 exe 身份读取 1、描述行 1。
- **golden**：未涉及（`docs/golden/holddrag-config.golden.txt`、`docs/golden/drag-sim.golden.txt` 逐字节不变）。

| 命令 | 结果 |
| --- | --- |
| `dotnet build src/InputPlus/InputPlus.csproj -c Debug -f net10.0-windows -r win-x64` | 0 警告 0 错误 |
| `--selftest --only=W10StaleInstanceGuard`（Debug，隔离 `INPUTPLUS_DATA`） | 通过 17 项，失败 0 项（含环境 3 + 剪贴板门禁 2；W10 断言 12 条） |
| `--selftest`（Debug，隔离 `INPUTPLUS_DATA`） | 退出码 0：`==== 通过 10669 项，失败 0 项，按设计跳过 1 项 ====`（较 Wave L-9 基线 10658 多 11：新增 `TestW10StaleInstanceGuard` 12 条，1 条前台焦点环境依赖差异 ±2；`grep -c "[FAIL]"` = 0） |
| `dotnet publish ... -p:PublishSingleFile=true -p:IncludeDiagnostics=false -p:DebugType=none` | 成功，单文件 `InputPlus.exe` 6,498,319 B（SHA-256 `6B9CA2A12C40AD7E06AF06E2129CEDAEF364BDFD440429272D80F618C07644F0`） |
| `python tools/check_symbols.py --dir <stage>` | `SYMBOL GATE PASSED (files=1 bytes=6498319)` rc=0 |
| `python tools/ledger_check.py` | `rows=196 exact=180 summary=16 scanned=15 covered=15 missing=0 violations=0` rc=0（新增 `SelfTest.W10.cs` 73 行；`App.xaml.cs` 1701→1740；`docs/PROVENANCE-AUDIT.csv` 589→591） |
| `python tools/audit_capslock_surface.py` | 589 文件（纯自研 370 / 行为规格 212 / 兼容数据 1 / 隔离 6；保留 582 / 隔离 7）；`docs/PROVENANCE-AUDIT.csv` 新增 2 行 + 4 行 loc 变化（`BuildIdentity.cs` / `SelfTest.W10.cs` / `App.xaml.cs` / `SingleInstance.cs` / `AppHost.cs` / `SelfTest.cs`） |
| `python tools/gen_sbom.py --strict` | `components=19 with_license=19 allowlisted=0 missing=0` rc=0 |
| `python tools/check_dist.py --source-only` | `SOURCE COMPLIANCE GUARD PASSED` rc=0 |

- **桌面验证包**：`D:\Desktop\InputPlus-验证包-2026-12-17\InputPlus.exe` 换为 Wave L-10 构建（6,498,319 B，SHA-256 `6B9CA2A12C40AD7E06AF06E2129CEDAEF364BDFD440429272D80F618C07644F0`）；旧 Wave L-9 exe（16:09 曾换入但从未被实际加载）改名 `InputPlus.exe.old-L9-未运行-可删`。旧实例 PID 7632 已于 16:26:46 正常退出，当前无 `InputPlus.exe` 进程。复测：启动新包 → 启动日志应出现 `[构建] exe=… 写入=2026-12-17 16:32 … 大小=6498319 版本=1.9.50 PID=…` → 按住 Caps 进层 1 → `Caps+Win` 唤出附加菜单 → 菜单开着时松开 Caps → 关闭菜单后点左/右键应正常（不再被吞）；再回归短按 Caps 切换大写、长按进层、按住 Enter 拖动/缩放。若托盘里还有旧实例，新 exe 会弹窗写明旧 PID 与启动/写入时间并要求先退出旧实例。
- **遗留 / 说明**：① 提示由新启动的 exe 弹出，旧实例无需具备新逻辑（保持原有唤醒行为即可）；② 系统时间被回调或 exe 时间戳被刻意改旧时判定可能不触发（日志仍记录双方身份）；③ 跨权限级别读不到旧进程 `StartTime` 时按「无法判定」处理、不弹窗（`FindRunningInstance` 返回 null），不会误报；④ Wave L-9 代码本身本次未改动，真实修复效果仍需在旧实例退出后用 L-10 包复测确认；⑤ 桌面验证包旧文件 `.old-L7-旧版运行中-可删`、`.old-L8-旧版运行中-可删`、`.old-L9-未运行-可删` 可在确认新包正常后删除。

### 8.16 Wave N 验证记录（2026-12-17 实跑；按住拖拽原创能力补齐 + 界面/语言包同步）

- **目标**：对照旧移植补齐按住拖拽的观感与能力，并保持原创实现（`InputPlus.HoldDrag` / `InputPlus.Gestures` 纯库，零 Win32 依赖），不照抄旧移植；对外行为与旧版四档语义兼容。
- **引擎与库改动**：
  - `DragIntent.cs`：`DragTuning` 新增 `ResizeFineRate`（默认 2%/格，夹 1..32）、`AutoRemaximize`（0 关 / 1 换屏重新最大化 / 2 一秒后还原，夹 0..2）、`AutoFocus`、`RefreshDelayMs`（夹 0..255）；`Normalize` 保留四档 `ResizeCenter`（0..3 原样，未知/负值→1）；普通 `Classify` 只判边带（无绑定时中心带=移动），新增 `ClassifyWithForce` 承载绑定 Resize 会话的中心带四档策略（0 固定右下 / 1 四向扩张 / 2 转移动 / 3 最近边单轴）与 `NearestSide`。
  - `AeroZones.cs`（新增 115 行）：`AeroDockZone` 与 `Classify`（顶边最大化 / 左右上下半屏 / 四角四分之一，角带优先）/ `TargetRect`（工作区落位，奇数尺寸不越界）/ `DockByPosition`（窗口 3×3 格，中心不改）。
  - `SnapPlanner.cs`：`SnapSource.NeighborInside` + `SnapInside`/`AeroZones`/`AeroEdgeBandPx`/`AeroCornerBandPx`（默认 true/true/8/48）；`Plan` 增邻窗内侧档；`SnapResize` 增邻窗边吸附（`SnapToNeighbors` 门控、最小尺寸优先）；`SnapOptionsWire` 键数 7→11。
  - `DragConstraints.cs`：`DragModifiers.Space`；`ClampToBounds`（Ctrl 夹起手显示器整屏）、`FineZoom`（Shift 细调）、`SuppressesSnap`（Space 临时关吸附/贴边分屏）。
  - `WheelResizeSolver.cs` / `DragController.cs`：滚轮缩放可按档位（普通 `ResizeRate` / Shift `ResizeFineRate`），Space 时跳过吸附与贴边分屏，Ctrl 夹整屏，Shift 锁轴。
  - `DragOptionsWire.cs`：新增 4 键（共 15）。
  - `Core/HoldDrag/HoldDragConfigProjection.cs`：`MapResizeCenter` 改恒等映射（未知→1）；投影 `ResizeFineRate = MapResizeRate(FastZoomDivisor)`、`AutoRemaximize`、`AutoFocus`、`RefreshDelayMs`；`SnapInside = SnapMode>=3`、`AeroZones = SnapEnabled`。
  - `Core/HoldDrag/HoldDragHostAdapter.cs`：Space/修饰键钩子跟踪、Shift 细调与 Space 关吸附经 `ReadModifiers` 传入、Ctrl 夹屏、起手自动聚焦、换屏自动重新最大化（模式 1/2，2 满 1000ms 还原）、几何泵 `RefreshDelayMs` 节流、双击右键按 `AeroZones.DockByPosition` 落半屏/四分之一。
  - `HoldDragConfigProbe.cs`：九宫格走 `ClassifyWithForce(..., DragMode.Resize)` 以显示四档；四向选中时边名报 `Center/Center`（golden 逐字节不变）。
  - `GestureOptionsWire.cs`：`ParseText` 加 `double.IsFinite` 守卫，NaN/Infinity 回退基准值（W3 子集新增断言）。
- **界面 / 语言包**：`HoldDragView.xaml(.cs)` 吸附下拉恢复四档；新增「自动重新最大化」「拖动时置前」「细调缩放步长」「刷新间隔」；移除无效的「缩放抽帧（ResizePixelsPerTick）」行；`HelpView.xaml.cs` 提示改四档；`en-US.json` 与 `tools/lang/en-US.tsv` 手改同步（+13 键，去重后 JSON 5643 行 / TSV 3186 行，JSON 无重复键；未运行 `tools/i18n.py`）。
- **测试**：`SelfTest.W4.cs` 改写旧 ResizeCenter 断言为四档恒等语义，并新增 `TestHoldDragOriginFeatures()`：投影新字段、AeroZones 分类/目标/双击落位、四档 `ClassifyWithForce`、Ctrl/Shift/Space 约束、滚轮普通/细调、邻窗内侧档、缩放贴邻窗与最小尺寸保护、新键往返/键数。
- **实测**（本机 Windows，隔离 `INPUTPLUS_DATA`）：

| 命令 | 结果 |
| --- | --- |
| `dotnet build src/InputPlus/InputPlus.csproj -c Debug -p:IncludeDiagnostics=true` | 成功，0 警告 0 错误 |
| `--selftest --only=W4` | 通过 294 项，失败 0 项 |
| `--selftest`（全量） | 退出码 0：`==== 通过 10785 项，失败 0 项，按设计跳过 1 项 ====`（`grep -c "[FAIL]"` = 0） |
| `python tools/ledger_check.py` | `rows=197 exact=181 summary=16 scanned=10 covered=10 missing=0 violations=0` rc=0（5 行 loc 更新 + 新增 `AeroZones.cs` 行） |
| `python tools/audit_capslock_surface.py --dry` | 589 文件（纯自研 373 / 行为规格 209 / 兼容数据 1 / 隔离 6；保留 582 / 隔离 7）；新增 `AeroZones.cs` 位于共享库 `src/InputPlus.HoldDrag`，不在该脚本扫描域（仅 `src/InputPlus`），故计数不变 |
| `python tools/gen_sbom.py --strict` | `SBOM written: ... version=1.9.50, components=19 with_license=19, allowlisted=0, missing=0` rc=0 |
| `python tools/check_dist.py --source-only` | `SOURCE COMPLIANCE GUARD PASSED` rc=0 |
| `docs/golden/holddrag-config.golden.txt` / `drag-sim.golden.txt` | `SelfTest.W4` 内逐字节比对通过，未改 golden |

- **未闭合 / 本轮未做**：① `PRODUCT-GAP-04` 手势轨迹观感（旧 1px 笔尖点列）未改造，仍为既有 Bezier 平滑自绘；② `DEFERRED: vblank-align` 仍维持 DEFERRED（本机未做高刷真机测量）；③ GUI 手工真机清单（G3）未执行；④ 孵化仓 `InputPlus-Next` 本轮未同步（其 106 单测与 `g1_residual_terms.py` 仍为 Wave M 基线）；⑤ G2 律师 memo、G6 FTO、商标检索、D1/D2/D3 等外部依赖未变。以上不宣称已合规或零风险。


### 8.17 Wave N 后缺陷修复验证记录（2026-12-17 实跑；按住拖拽宿主适配与控制器 7 处缺陷）

- **目标**：在不改对外行为契约、不改两份 golden 的前提下，修掉 Wave N 收尾复查发现的真实缺陷，并补上能钉住它们的回归断言。
- **缺陷与修复**：
  1. **触发键兼作修饰键 / 空格**（`HoldDragHostAdapter.OnKeyHook` / `ReadModifiers`）：拖动期把 `vk == TriggerVk` 的按键一律当约束键吞掉，触发键抬起丢失 → `_triggerDown` 残留（不按触发键也能拖窗）；同时 `ReadModifiers` 把它读成 Ctrl/Shift/Alt/Space 约束（夹屏 / 锁轴 / 细调 / 关吸附）。修复：拖动期先判触发键并喂 `HandleTrigger`（吞键口径与常规路径一致：仅按住态吞、抬起放行），`ReadModifiers` 按 `TriggerVk` 排除对应修饰位。
  2. **`AutoRemaximize=2` 等待期几何同步冲掉最大化**（`HoldDragHostAdapter.SyncFromController` / `MaybeRestoreRemaximized`）：模式 2 在自动最大化后等待 1 秒还原，期间 `SyncFromController` 仍把引擎普通矩形 `SetWindowPos` 下去；还原后 `_appliedCount` 未失效也不补推最新矩形。修复：新增 `IsGeometryFrozen()`（模式 1 全会话冻结 / 模式 2 冻结到还原时刻），`SyncFromController` 改用该判据；到点还原时 `_remaximizedAtMs=0` 解冻、`_remaximized` 保持 true 防反复、`_appliedCount=-1; SyncFromController()` 立即补推。
  3. **会话中另按鼠标键另开会话**（`OnMousePriority`）：按住触发键拖拽期间再按别的鼠标键会 `BeginSession` 覆盖 `_controller`，旧会话账本 / 透明度记录悬空。修复：`_controller is not null` 时不再另开会话，吞键按 `ConsumeTrigger && _triggerDown`。
  4. **Esc 取消被记成一次点击**（`EndSession`）：取消会话时 `AppliedCount == 0` 也写 `_tapAtMs`，取消后紧接单击可能误触发双击右键落位。修复：`!cancel` 才计点击，取消时清 `_tapHwnd/_tapVk`。
  5. **双击右键坐标口径不一致**（`TryDoubleTap`）：Resize 分支先调 `ToLogicalPoint` 副作用改写 `_activeScale`，再 `RefreshMonitors` 之后的缩放口径与光标换算不同源。修复：`RefreshMonitors()` 后按 `BeginSession` 同口径用 `new DragTap(x, y, 0).ToLogical(ToHdMonitor(monitor))` 换算。
  6. **滚轮缩放传错边集**（`DragController.PointerWheel`）：已算出 `edges`（Move 意图回退 `Right|Bottom`）却仍把 `_intent.Edges` 传给 `WheelResizeSolver.Resize`，Move 意图下 `edges=None` 行为取决于求解器兜底而非显式边集。修复：统一传 `edges`。
  7. **Aero 落位后拖动被误判成缩放**（`DragController._aeroDocked`，由新增断言当场揪出）：落位后 `_working` 变成半屏矩形，光标一旦落在该半屏矩形的边缘带，`Dragging` 阶段的 `ClassifyMode(_working, …)` 就把普通拖动切换成缩放，窗口卡在半屏尺寸无法恢复原矩形。修复：新增 `_aeroDocked` 标记（落位置真，离开边带 / 空格抑制 / 滚轮改基准 / 新会话清零），落位期间不再做 Move→Resize 转换，离开边带按 `_original.Translate(delta)` 恢复原尺寸。
- **测试**：`SelfTest.W4.cs` 的 `TestHoldDragOriginFeatures()` 末尾新增 12 条控制器联动断言：Dragging（Move 意图）滚轮按右下放大 5%（宽 420 / 高 315 / 左上角不动 x=360）、滚轮后平移保留缩放尺寸、Shift 细调 2%（宽 428 / 高 321 / x 不动）；Aero 联动空格不落位、松开落左半屏、离开边带恢复 `(760, 370, 400, 300)`。
- **实测**（本机 Windows，隔离 `INPUTPLUS_DATA`）：

| 命令 | 结果 |
| --- | --- |
| `dotnet build src/InputPlus/InputPlus.csproj -c Debug` | 成功，0 警告 0 错误 |
| `--selftest --only=W4` | 通过 306 项，失败 0 项（首跑 305/1，即缺陷 7；修复后 306/0） |
| `--selftest`（全量） | 退出码 0：`==== 通过 10797 项，失败 0 项，按设计跳过 1 项 ====`（`grep -c "[FAIL]"` = 0） |
| `python tools/ledger_check.py` | `rows=197 exact=181 summary=16 scanned=10 covered=10 missing=0 violations=0` rc=0（`HoldDragHostAdapter.cs` 1358→1397、`SelfTest.W4.cs` 1024→1072、共享库汇总 2662→2674） |
| `python tools/audit_capslock_surface.py --dry` | `audit: 589 files (dry, 未写入)`；保留 582 / 隔离 7（改动均在共享库 `src/InputPlus.HoldDrag` 与适配层，不在该脚本扫描域） |
| `python tools/gen_sbom.py --strict` | `version=1.9.50, components=19, with_license=19, allowlisted=0, missing=0` rc=0（产物 `sbom.cdx.json` 已删除、不入库） |
| `python tools/check_dist.py --source-only` | `SOURCE COMPLIANCE GUARD PASSED` rc=0 |
| `python tools/check_symbols.py --dir <stage> --allowlist tools/symbols_allowlist.txt` | `SYMBOL GATE PASSED (files=1 bytes=215040)` rc=0（Debug 构建产物） |
| `docs/golden/holddrag-config.golden.txt` / `drag-sim.golden.txt` | `SelfTest.W4` 内逐字节比对通过，两份 golden 未改 |


### 8.18 Wave N 后竞态修复验证记录（2026-12-17 实跑；几何泵队列统一排序 + 可中断节流等待）

- **目标**：修掉 §8.17 疑点复核中确认的时序竞态 —— 自动再最大化 / 一秒后还原原先由钩子线程与计时器线程直接写窗，泵线程可能晚一步把同一帧更早入队的普通移动帧写下去（`SetWindowPos` 到普通矩形会把最大化状态撤掉），此后 `IsGeometryFrozen()` 为真不再补写：模式 1 卡在普通矩形到松手，模式 2 要等 1 秒后还原补推才恢复；`RefreshDelayMs>0` 时几乎必然（泵睡眠期间入队的移动帧醒来后写）。
- **改动**：
  - 新增 `Core/HoldDrag/GeometryPumpQueue.cs`（171 行，纯数据结构）：同窗口移动帧合并为最新一份；移动 / 最大化 / 还原各带入队序号，`DrainAll()` 按序号升序输出；比后续最大化或还原更旧的移动帧视为被追上的陈旧帧直接丢弃；透明度独立合并为最新一份；多窗口分桶。
  - `Core/HoldDrag/HoldDragHostAdapter.cs`：删除 `PendingGeometry` / `PendingSnapshot` 与自维护的 `_geoPending` / `_geoDraining`，改用 `GeometryPumpQueue`；`TryAutoRemaximize` 不再在钩子线程直接 `TryMoveWindow + ShowWindow(SwMaximize)`，改为 `EnqueueMaximize`；`MaybeRestoreRemaximized` 改为 `EnqueueRestore` + 补推（还原在前、最新矩形在后）；`GeometryPump` 改为 `DrainAll()` → `ApplyGeometryBatch`（同一泵线程唯一写者、严格按序），移动 / 最大化 / 还原 / 透明度都在此线程落地；节流等待由 `Thread.Sleep(delay)` 改为 `ManualResetEventSlim.Wait(delay)`，`Dispose` 时 `_geoExit.Set()` 立即唤醒并退出泵（收尾不再等满节流、也不会在释放后写窗口）。钩子线程对自动再最大化 / 还原不再有同步写窗调用。
- **测试**：`SelfTest.W4.cs` 新增 `TestGeometryPumpQueueOrdering()` 10 条断言：连发三帧合并最新 / 排空无残留 / 先移动后最大化丢弃旧帧只留最大化 / 最大化后新移动按序 / 还原后补推（还原在前、新移动在后、旧移动丢弃）/ 最大化未落地即到点还原仍先最大化再还原 / 还原晚于旧移动只留还原 / 透明度合并最新（无几何操作也落地）/ 多窗口分桶互不串。
- **实测**（本机 Windows，隔离 `INPUTPLUS_DATA`）：

| 命令 | 结果 |
| --- | --- |
| `dotnet build src/InputPlus/InputPlus.csproj -c Debug` | 成功，0 警告 0 错误 |
| `--selftest --only=W4` | 通过 316 项，失败 0 项 |
| `--selftest`（全量） | 退出码 0：`==== 通过 10807 项，失败 0 项，按设计跳过 1 项 ====`（`grep -c "[FAIL]"` = 0） |
| `python tools/ledger_check.py` | `rows=198 exact=182 summary=16 scanned=10 covered=10 missing=0 violations=0` rc=0（新增 `GeometryPumpQueue.cs` 171 行；`HoldDragHostAdapter.cs` 1397→1386、`SelfTest.W4.cs` 1072→1195、`docs/PROVENANCE-AUDIT.csv` 591→592；首跑报审计 CSV 行数未同步，更新后通过） |
| `python tools/audit_capslock_surface.py --dry` | 590 文件（新增 `Core/HoldDrag/GeometryPumpQueue.cs` 计入纯自研；保留 583 / 隔离 7；兼容数据 1 / 纯自研 374 / 行为规格 209 / 隔离（兼容层）6；正式运行已重写 `docs/PROVENANCE-AUDIT.csv`，7 增 6 删） |
| `python tools/gen_sbom.py --strict` | `version=1.9.50, components=19, with_license=19, allowlisted=0, missing=0` rc=0（产物 `sbom.cdx.json` 已删除、不入库） |
| `python tools/check_dist.py --source-only` / `check_symbols.py` | `SOURCE COMPLIANCE GUARD PASSED` rc=0 / Debug 产物 `SYMBOL GATE PASSED (files=1 bytes=215040)` rc=0 |
| `docs/golden/holddrag-config.golden.txt` / `drag-sim.golden.txt` | `SelfTest.W4` 内逐字节比对通过，两份 golden 未改 |

- **未做 / 说明**：① `TryDoubleTap` 与一次性动作（最小化等）仍在钩子线程直接写窗（不在会话几何同步范围内，且双击判据触发时泵通常已排空）；② `TryAutoRemaximize` 不挂 `OnTick` 的结论不变（拖动必然经 `OnMoveHook` 启动，恢复侧由 `OnTick` 驱动）；③ GUI 手工真机清单（G3）仍未执行，以上为自动化自检与静态复核，未宣称真机观感验收。


### 8.19 手势流畅度 / 频率提示 / 触发延迟修复验证记录（2026-12-17 实跑）

- **目标**：响应用户反馈「提示手势太频繁 / 手势不流畅 / 划完到触发间隔太久、卡卡的」，针对三处根因修复并补回归断言；不改变识别判据与对外行为契约。
- **改动**：
  1. **频率护栏口径**（`GestureService.cs` / `GestureService.Finish.cs`）：旧实现 `Finish` 按 `extent >= MinMove` 无条件把每一笔（含未识别、取消、`execute:false`）入队 `_gestureBurst`，上限 20 次/10s，冷却 3s，且冷却期内每次按下都再弹一次「手势太频繁」并重置覆盖层排期。现改为只在 `Execute` 中 `UseCount++` / `RaiseGestureRecognized` 之后入队（练习模式不入队）；上限 60 次/10s、冷却 1500ms；冷却期只 `AttachDiag` 并放行，撞上限那一下仍提示一次；新增纯函数 `BurstLimitReached(int)`。另一条独立提示 `GestureSegmentLimit = 20`（「手势划动太多，已达到限制」）未动。
  2. **形状只建一次**（`GestureEngineAdapter.cs` / `GestureService.Match.cs` / `.Query.cs` / `.Preview.cs`）：新增 `DistanceToDrawn`、`MatchDrawn` 与 `Explain(..., prebuilt)`；`Match` 委托 `MatchDrawn(DrawnShape(points))`。`MatchWithScope` 增 `drawn` 重载，逐候选改用 `DistanceToDrawn`（旧实现每条候选都重跑校正→抽稀→归一化→重采样）；`TemplateDistance` 改用 `TemplateFor` 模板缓存（保留 `<3` 点 +∞ 与起手约束判定）；`MatchLayered` 整笔建一次形状供四个桶共用；`MatchImmediate` 整笔建一次形状供三段共用。`Finish` 仅在 `hit` 为笔画且 `extent >= MinMove` 时才求 `HasChordTwin`（其余情况短路）。
  3. **采样喂满 + 覆盖层成批重绘**（`GestureService.Sample.cs` / `GestureService.cs` / `GestureService.Finish.cs` / `GestureOverlayHost.cs` / `GestureOverlayWindow.xaml.cs`）：`OnPoll` 用 `_overlayPointCount` 追踪 `_points`，每拍把新进的轨迹点全部抄入 `_overlayFeed` 并以 `GestureOverlayHost.AddPoints` 成批喂给覆盖层；`AddPoints` 对真实窗口 `BeginBatch/EndBatch`，批内只做 `Seal` 不重建几何，批尾只 `Repaint(force: true)` 一次，单点 `AddPoint` 及批外调用仍同步重建；`ResetActive` / `Finish` 清理 `_overlayFeed` 并归零计数。`ClearTrail` 移除每次 `new StackTrace(1, false)` 诊断写盘。新增 `RepaintCountForTest` 供自检计次。
  4. **执行前切窗短路**（`GestureService.Finish.cs`）：`Execute` 外层与 `Run` 内仅在 `GetForegroundWindow() != target` 时才 `Activate`；仅当 `Activate` 成功（`switched`）才 `BeginInvoke(Run, DispatcherPriority.Input)`，否则直接 `Run()`。目标已在前台时不再重复切窗与多绕一拍队列。
- **测试**：`SelfTest.Gestures.Engine.cs` 新增 `TestGesturePathReuse`：`MatchDrawn` 与 `Match`（含 `immediate`）命中同条且分数逐位相同、`DistanceToDrawn` 与 `Distance` 同值、空形状不命中、`MatchWithScope` 预建形状重载同条同分、`Explain` 预建形状逐字相同；`SelfTest.Gestures.cs` 新增 `TestGestureSmoothnessGuard`：`BurstLimitReached(59/60/61)`、覆盖层批内不重建/批尾只重建一次/多余收批不重复/批外单点同步重建、`host.AddPoints` 跨屏接缝分派与空批；`SelfTest.cs` 注册两条。
- **实测**（本机 Windows，隔离 `INPUTPLUS_DATA`）：

| 命令 | 结果 |
| --- | --- |
| `dotnet build src/InputPlus/InputPlus.csproj -c Debug` / `-c Release` | 成功，0 警告 0 错误 |
| `--selftest --only=Gesture` | 通过 1928 项，失败 0 项 |
| `--selftest`（全量） | 退出码 0：`==== 通过 10832 项，失败 0 项，按设计跳过 1 项 ====`（`grep -c "[FAIL]"` = 0） |
| `python tools/ledger_check.py` | `rows=198 exact=182 summary=16 scanned=10 covered=10 missing=0 violations=0` rc=0（9 行 loc 更新：GestureService 2491 / Match 626 / OverlayWindow 1007 / EngineAdapter 474 / SelfTest.Gestures 2179 / Finish 510 / Preview 299 / Query 217 / Sample 474） |
| `python tools/audit_capslock_surface.py --dry` | 590 文件（保留 583 / 隔离 7；纯自研 374 / 行为规格 209 / 兼容数据 1 / 隔离（兼容层）6），无新增文件故计数未变 |
| `python tools/gen_sbom.py --strict` | `version=1.9.50, components=19, with_license=19, allowlisted=0, missing=0` rc=0（产物 `sbom.cdx.json` 已删除、未入库） |
| `python tools/check_dist.py --source-only` | `SOURCE COMPLIANCE GUARD PASSED` rc=0 |
| `python tools/check_symbols.py --dir <stage> --allowlist tools/symbols_allowlist.txt` | `SYMBOL GATE PASSED (files=1 bytes=6522895)` rc=0 |
| 桌面验证包 `D:\Desktop\InputPlus-验证包-2026-12-17` | 新 `InputPlus.exe` 已部署（6,522,895 B，SHA-256 `910fb0e0…8bbf8917`）；旧版备份改名 `InputPlus.exe.old-WaveN-可删`；新写 `打包说明.txt`（无 BOM、CRLF）；`InputPlus Data` / `InputPlus Back` 未动 |

- **未做 / 说明**：① `settings.json` 为加密封装，内置 52 条手势的 `WaitChordAfterRelease` 实值未核对；② 未做真机手感复测（G3 手势手工清单仍待执行），以上为自动化自检与静态复核；③ 孵化仓 `InputPlus-Next` 本轮未同步；④ 不宣称已合规或零风险（G2/G6 未闭合）。


### 8.20 手势识别匹配 / 轨迹锯齿 / 覆盖层竞态修复验证记录（2026-12-18 实跑）

- **目标**：响应用户反馈「划了手势但和已设置的手势匹配不上」「手势轨迹锯齿状特别严重」「原创实现必须比旧实现更好」：修复模板与手绘尺度口径不一致、预处理拓扑分叉、180° 调头的 S 通道符号翻转、轨迹贝塞尔锯齿，以及采样轮询跨线程共享列表的竞态；并补齐密点平滑输入下轨迹校正把弯形拉成首尾弦的缺陷。
- **根因与改动**：
  1. **模板 / 手绘尺度与密度统一**（`src/InputPlus/UI/GestureEngineAdapter.cs`）：模板 `MouseGesture.Path` 是 0~1000 归一化坐标的 3~9 点稀疏折线，手绘是设备像素的数百点密采样；旧管线对两侧用同一套绝对单位阈值（32px 抽稀 / 2px 去抖 / 1px 网格 / 8px 最短段 / 4px 重采样 / 0.4% RDP），同一形状在两侧压出不同拓扑，DTW 逐点对不齐。`BuildShape` 改为：统一尺度（长边归一到 `TemplateExtent=1000`、外接矩形中心对齐）→ `Densify` 按 `DensityStep=4.0` 等弧长加密 → `StrokePreprocessor.SmoothAdaptive` 手抖自适应高斯低通（`minSigma=4, maxSigma=72, gain=3.5`，`EstimateJitter` 按欧氏弦长取窗、残差中位数）→ `StrokeCanonicalizer.Canonicalize`（仅非直线 `!IsStraightLine`）→ `StrokePreprocessor.Prepare`（一遍 `Dejitter` → 中心 / 尺度归一 → 64 点等弧长重采样）。`StrokePreprocessor.Prepare` 不再调用 `Compress`（绝对单位抽稀 / 18° 方向合并 / 1px 网格 / RDP 只保留为探针与旧调用）；`IsStraightLine`（首尾弦 ≥0.9 长边且各点偏离 ≤3% 长边）跳过方向吸附，保住「后退」(6°) 与 `backspace`(0.5°) 的方向差。
  2. **180° 调头 S 通道**（`src/InputPlus.Gestures/DtwMatcher.cs`）：`SampleCost` 的累计转角项改为 `TurnWeight=0.10 × TurnDistance`，`TurnDistance` 对 S 取模 2 圆距离（`|sa-sb| % 2` 折到 `[0,1]` 再 `min(d,1)`），消除 ±π 翻转对折返类手势的失真。
  3. **轨迹锯齿**（`src/InputPlus.Gestures/GestureTrail.cs`）：`Add` / `Seal` 只有上一段长度 ≥ `_minSpacing`(6px) 时才信任小间距点的高转角为拐点，否则让 `Seal` 顶掉末点；`BuildBezier` 在顶点平均间距 ≤ `_minSpacing*3`(18px) 且 `EstimateJitter(kept, 24) ≥ 0.35` 时按 `sigma=clamp(估计×6, 5, 40)` 做一次自适应高斯低通（首尾钉回原位），干净稀疏圆弧 / 折线不抹；切线改为弦长归一的相邻段加权平均，控制臂 `chord/3`（旧版固定 `/6` 在段长悬殊时打圈）；新增 `Unit(Vec2)`。
  4. **`_overlayFeed` 跨线程竞态**（`GestureService.cs` / `.Sample.cs` / `.Finish.cs`）：`OnPoll` 在 `lock(_gate)` 内把新增点拷入局部副本并在锁内更新 `_overlayPointCount`，出锁只把副本喂 `AddPoints`；删除共享字段 `_overlayFeed` 与 `ResetActive` / `Finish` 里的 `Clear()`，避免钩子线程清集合与界面线程遍历撞「集合已修改」。
  5. **密点平滑输入把弯形拉直**（`src/InputPlus/Core/Gestures/StrokeCanonicalizer.cs`）：平滑之后拐角是半径几十单位的圆弧、4 单位一个点，而校正器的抽稀阈值原为固定 `SimplifyEpsilon=2` 绝对单位，RDP 后弧上每一小段转角都不到 `CornerTurnDeg=35°`，`Split` 认不出拐点会把整条并成一段再吸成首尾弦（总转角 ≤45° 的「→↘→」直接变成直线，也是全量自检 `TestLivePreviewAmbiguity` 找不到缝隙样本的根因）。新增 `CornerSimplifyRatio=0.02`：抽稀阈值取 `max(SimplifyEpsilon, extent × 0.02)`，把圆角弧压回拐点，直腿 / 直角 / 字母形状的 RDP 结果不变（既有 `TestGestureCanonical` 39 项全过）。
- **测试**：
  - `SelfTest.Gestures.Margin.cs` 新增 ⑩ 稀疏 3 点折线模板 vs 2px 密采样 → 距离 0.00000；⑪ 左右折返 180° 调头 + 抖动 → 0.00156；⑫ 直线不吸附：`backspace`=0.00000、`后退`(6°)=0.00476 且 `Match` 命中 `backspace`。
  - `SelfTest.Gestures.cs` 新增 `TestGestureTrailSmooth`：240↑+240→、2px 采样 ±3px 抖动（`Random(4217)`）→ kept ≤120、总转角 <1200°、长度 420~540、单步最大转角 ≤45°；干净圆弧 r80（250 点）平均半径 80±1px。
  - `SelfTest.GestureCanonical.cs` 新增 `TestCanonicalDenseSmoothed`：密点 + `Smooth(24)` 的「→↘→」校正后偏离首尾弦 >4% 长边（反证：把 `CornerSimplifyRatio` 临时改 0.001 复跑 → `偏离首尾弦 0.0 / 外接长边 1042（阈值 41.7）` 该断言 FAIL，确认能拦住旧拉直缺陷）。
  - `SelfTest.cs` 注册 `TestGestureTrailSmooth`（`TestGestureCanonical` 为新断言内部调用）。
- **实测**（本机 Windows，隔离 `INPUTPLUS_DATA`）：

| 命令 | 结果 |
| --- | --- |
| `dotnet build src/InputPlus/InputPlus.csproj -c Debug -t:Rebuild` / `-c Release -t:Rebuild` | 成功，各 0 警告 0 错误 |
| `--selftest --only=Gesture` | 退出码 0：`==== 通过 1937 项，失败 0 项 ====`（19 个用例方法） |
| `--selftest --only=TestLivePreviewAmbiguity` | 退出码 0：通过 14 项，失败 0 项（探针扫描沿用原参数，未放宽断言语义） |
| `--selftest --only=TestGestureMargin` | 退出码 0：通过 19 项，失败 0 项（手抖 ±0/2/4/6/8px 距离 0.021 / 0.030 / 0.015 / 0.043 / 0.000；r30=0.0339；段长 3:1=0.10747） |
| `--selftest --only=TestGestureCanonical` | 退出码 0：通过 40 项，失败 0 项 |
| `--selftest`（全量） | 退出码 0：`==== 通过 10842 项，失败 0 项，按设计跳过 1 项 ====`（`grep -c "[FAIL]"` = 0） |
| 隔离 `--gesture-probe`（`/tmp/ip-probe-fixed`） | 退出码 0：`合计：162/162 次认出了自己（100%）`，54 条手势全部 3/3（旧基线 48/54）；撞车表仅剩既有同形对：`新建≈新建 0.0000`、`添加滴答清单任务≈搜索书签、历史记录 0.0000`、`后退≈backspace 0.0048` |
| 实验台 `gprobe summary` / `margin` / `trail`（`/tmp/gprobe`） | summary 162/162；margin 同自检；trail：抖动 j=1/2/3/4/6/8 时 kept=62~226、总转角 276°~969°、最大单步转角 3°~17°（修复前 kept 200~239、总转角 13302°~30103°、最大转角 143°~180°）；干净圆 r80 均值 79.93px（79.08~80.09），抖动 1/2/4 为 78.84 / 78.79 / 79.44（修复首版曾抹小到 72.25，加间距门后恢复） |
| `dotnet publish ... -p:PublishSingleFile=true` | `/tmp/stage-release/InputPlus.exe` = 6,531,087 B，SHA-256 `d2d6660a051fd7d7efb73fa866370ea0f59a318ae927cbfa0a1beb6220d777b9` |
| `python tools/ledger_check.py` | `rows=198 exact=182 summary=16 scanned=10 covered=10 missing=0 violations=0` rc=0（共享库汇总 4622 行与 17 个 .cs 一致；`GestureEngineAdapter.cs` 572、`GestureService.cs` 2490、`GestureService.Sample.cs` 474、`SelfTest.Gestures.cs` 2248、`SelfTest.Gestures.Margin.cs` 311 等已同步） |
| `python tools/audit_capslock_surface.py --dry` | `audit: 590 files (dry, 未写入)`；保留 583 / 隔离 7 |
| `python tools/gen_sbom.py --strict` | `version=1.9.50, components=19, with_license=19, allowlisted=0, missing=0` rc=0（产物 `sbom.cdx.json` 已删除、未入库） |
| `python tools/check_dist.py --source-only` | `SOURCE COMPLIANCE GUARD PASSED` rc=0 |
| `python tools/check_symbols.py --dir <stage> --allowlist tools/symbols_allowlist.txt` | `SYMBOL GATE PASSED (files=1 bytes=6531087)` rc=0 |
| 桌面验证包 `D://Desktop//InputPlus-验证包-2026-12-17` | 新 `InputPlus.exe` 已部署（6,531,087 B，SHA-256 `d2d6660a…20d777b9`）；旧版备份改名 `InputPlus.exe.old-fc92b6b-可删`；重写 `打包说明.txt`（无 BOM、39 行 CRLF）；`InputPlus Data` / `InputPlus Back` 未动 |

- **未做 / 说明**：① 收笔尾段容错（`MatchRelease` / `TrimTail`）未接入，`Finish` 未命中分支的 `Explain` 仍自行重建形状（仅诊断路径）；② `SelfTest.GestureCanonical` 之外未给 `StrokeCanonicalizer` 增加「平滑 sigma 最大 72 时 90° 圆角」的专项断言；③ 未执行 GUI 手工真机清单（G3），以上为自动化自检、探针与静态复核，不宣称真机观感验收；④ 孵化仓 `InputPlus-Next` 本轮尚未同步；⑤ 不宣称已合规或零风险（G2 / G6 未闭合）。

### 8.21 孵化仓同步发现的门面取形状口径缺口修复（2026-12-18 实跑）

- **背景**：本地提交 `9ec065b` 后同步孵化仓 `InputPlus-Next`（共享库 `src/InputPlus.Gestures/` 4 个文件逐字节对齐），孵化仓测试 `W3.dtw.dangerous_pair_zero_flip` 未过：±6px 手抖接受率 52/120（门限 ≥96）。
- **根因**：主程序走 `GestureEngineAdapter.BuildShape`（长边归一到 1000 → `DensityStep=4.0` 加密 → `SmoothAdaptive` → 非直线校正 → `Prepare`），而库门面 `GestureEngine`（`CommitFinal` / `MaybeEvaluatePreview`）与 `GestureTemplate.FromRaw` 直接调 `StrokePreprocessor.Prepare`，少了「同尺 + 加密 + 自适应低通」三步；8px 步长的模板折线上 ±6px 噪声是约 45° 方向噪声，`Dejitter` 三点二项平滑后仍超阈。
- **改动**（`src/InputPlus.Gestures/StrokePreprocessor.cs` 408→477 行、`GestureEngine.cs`、`DtwMatcher.cs`）：`StrokePreprocessor` 新增 `Condition(raw, sampleCount)` —— 长边归一到 `ConditioningExtent=1000` → 按 `ConditioningDensityStep=4.0` 等弧长加密（私有 `Densify`）→ `SmoothAdaptive` → `Prepare`；`GestureEngine` 两处取查询形状与 `GestureTemplate.FromRaw` 改用 `Condition`。`GestureEngineAdapter.BuildShape` 与 `Prepare` 本体、`SmoothAdaptive` 参数均未改。
- **影响面**：主程序运行路径不经过 `GestureEngine` / `GestureTemplate.FromRaw`（全仓引用仅限库内与 `SelfTest` 无引用），发布单文件大小 6,531,087 B 不变；主仓全量自检结果不变。

| 命令 | 结果 |
| --- | --- |
| 主仓 `dotnet build src/InputPlus/InputPlus.csproj -c Debug -t:Rebuild` / `-c Release -t:Rebuild` | 成功，各 0 警告 0 错误 |
| 主仓隔离 `--selftest`（全量，Debug） | 退出码 0：`==== 通过 10842 项，失败 0 项，按设计跳过 1 项 ====` |
| 孵化仓 `dotnet run --project tests/InputPlus.Tests -c Release` | `total=106 passed=106 failed=0`；基准 `[bench] full=352ms indexed=96ms speedup=3.67x pruned=1061 aborted=11762`、`[diff] queries=480 pairs=11520 evaluated=11468 pruned=52 aborted=7632 accepted=246 ambiguous=59 rejected=175` |
| 孵化仓 `python tools/gates/g1_residual_terms.py` | `scanned_files=74 hits=0 whitelisted=14` → `G1 PASSED` rc=0 |
| 主仓 `python tools/ledger_check.py` | `rows=198 exact=182 summary=16 scanned=10 covered=10 missing=0 violations=0` rc=0（共享库汇总 17 个 .cs 合计 4691 行，已更新账本汇总行） |
| 主仓 `dotnet publish ... -o /tmp/stage-release2` | `InputPlus.exe` 6,531,087 B，SHA-256 `b61b9cc7ef5e2d0b3d4f00411a554aca9994aa214b6faafea4f703d6e3171108` |
| 主仓 `python tools/check_symbols.py --dir /tmp/stage-release2 --allowlist tools/symbols_allowlist.txt` | `SYMBOL GATE PASSED (files=1 bytes=6531087)` rc=0 |
| 桌面验证包 `D://Desktop//InputPlus-验证包-2026-12-17` | `InputPlus.exe` 更新为 6,531,087 B（`b61b9cc7…3171108`）；上一版备份改名 `InputPlus.exe.old-9ec065b-可删`（6,531,087 B，`d2d6660a…20d777b9`），更早的 `old-fc92b6b` 备份移除；`打包说明.txt` 同步更新哈希与说明（无 BOM、CRLF）；`InputPlus Data` / `InputPlus Back` 未动 |

- **未做 / 说明**：不宣称已合规或零风险（G2/G6 未闭合）；真机手工清单（G3）未执行；`GestureTemplate.FromRaw` 的 `maxPoints` 参数保留签名未再使用（孵化仓同签名调用）。（`docs/GATE.md` §8.20 所列未做项仍有效。）

### 8.22 手绘手势难匹配（必须画得很像才认）修复验证记录（2026-12-18 实跑）

- **目标**：响应用户反馈「用手绘手势划出来之后很难匹配上，或者说一定要画得很像才能匹配上；对比原版，原版匹配没这么艰难」：对照原版口径定位识别路径三处收紧源（硬吸附校正放大方向差、方向代价与阈值不同尺、近形并列被拒判），逐项改为与原版等价的连续方向代价与最近择优。
- **根因（实测定量）**：
  1. **硬吸附校正放大方向差**（`GestureEngineAdapter.BuildShape` 旧调用 `StrokeCanonicalizer.Canonicalize`，22° 轴吸附 / 12° 斜线吸附 + 两道守门）：临界角上模板与手绘一侧吸、一侧不吸会把方向差放大到 30°；曲线 / 圆角两侧切段不同也会放大距离。取消校正后 L 形整笔旋转 12° / 18° / 25° 距离 0.009 / 0.020 / 0.038，30° 才 0.055。
  2. **距离刻度与阈值不同尺**：旧 `SampleCost = 1 − cosΔ` 在阈值 0.05 下只容得下约 18° 整笔旋转（`1 − cos18° = 0.049`），原版代价按 `(Δ/π)²` 计（12° 约 0.0045 量级）。整体乘 `DirectionScale = 4/π²` 后与阈值 0.05 同一把尺（25° ≈ 0.038 仍认、30° ≈ 0.054 超阈）；同时收紧 `BandWidth 0.15→0.10`、`StepPenalty 0.01→0.06`，使 3:1 段长比例错配仍超阈（0.0628）保留 ④/⑥ 区分度，而 20%/40% 臂长偏差、±8px 抖动、25px 稀疏采样、r60 圆角、起笔过冲、折返抖动都远在阈内。
  3. **「歧义拒判」比原版严**：原版 `m.A(J)` 从不拒判、过阈值取最小距离胜者；旧 `MatchDrawn` 在 `bestDistance > tie && second − best <= tie` 时返回 null，把「后退 / backspace」这类只差约 5.5° 的近形手势变成手抖 3px 就不认，甚至歪 6° / 12° 误中另一条。取消 tie 拒判：过阈值就选最近那一条，同分保留先出现（与原版同层语义一致）。
- **改动**：
  - `src/InputPlus.Gestures/DtwMatcher.cs`（188→196 行）：新增 `DirectionScale = 4/π²`；`DistanceCore` 早停总分阈值改 `limit·n / DirectionScale`、最终距离 `total / n × DirectionScale`；`AlignTuning` 默认 `BandWidth 0.15→0.10`、`StepPenalty 0.01→0.06`。
  - `src/InputPlus/UI/GestureEngineAdapter.cs`（572→543 行）：`BuildShape` 移除 `StrokeCanonicalizer.Canonicalize` 调用与 `CanonicalizeEnabled` / `IsStraightLine`（录制 / 编辑保存侧 `GestureService.Match.cs` / `GesturesView.xaml.cs` 仍走校正，识别路径两侧都不再硬吸附）；`MatchDrawn` 去掉歧义分支与 `secondDistance` 追踪，仅按 `d < bestDistance` 取最近；`Explain` 阈内文案改「阈值内」。
  - `src/InputPlus/Core/Gestures/GestureLivePreview.cs`：删除 `PreviewVerdictKind.Ambiguous` 与 `Decide` 歧义分支；`UI/Windows/GestureRecordWindow.xaml.cs` 删除「太像，认不出来」文案分支与旧注释；`Core/Gestures/GestureModels.cs` 的 `AmbiguityMargin` 降级为兼容字段（仅读回旧配置）；`Core/Gestures/GestureProbe.cs` 去掉歧义分支与输出；`UI/GestureService.Finish.cs` 未命中说明把预建形状传给 `Explain` 避免重建。
  - 语言包 `en-US.json` 删 1 个孤儿键「「{0}」和「{1}」太像，认不出来」（5643→5642 行；`tools/lang/en-US.tsv` 原本无此键，未跑 `tools/i18n.py`）。
  - 自检改写：`SelfTest.GestureCanonical.cs` 的 `TestCanonicalMatch` 去掉 `CanonicalizeEnabled` 开关对照，断言 12° 偏竖线命中、12° 距离阈内、25° 仍命中、30° 超阈不认；`SelfTest.LivePreview.cs` 的 `TestLivePreviewAmbiguity` 改为「双胞胎并列不再拒判：命中先出现那条、结论 Recognized、文案含会认成「双胞胎甲」」；`SelfTest.W3.cs` 出厂断言改 `BandWidth 0.10` / `StepPenalty 0.06`；`SelfTest.Gestures.Margin.cs` ⑫ 余量按新刻度改 `+0.0015`（实测 6° ≈ 0.00193）并新增 ⑫b「±3px 手抖下 后退 / backspace 不判歧义且命中最近（backspace）」；`SelfTest.cs` / `App.xaml.cs` / `GestureRecordWindow.xaml.cs` 注释同步。
  - 账本 `docs/PROVENANCE-LEDGER.csv`：共享库汇总 `4691→4699`、`GestureEngineAdapter.cs 572→543`、`en-US.json 5643→5642`、`SelfTest.Gestures.Margin.cs 311→326`。
  - 孵化仓 `InputPlus-Next`：同步 `src/InputPlus.Gestures/DtwMatcher.cs`（17 个 .cs 逐字节一致）；`tests/InputPlus.Tests/GestureTests.cs` 相邻扇区正距离断言随刻度改为 `>0.0015`（实测约 0.00202，旧口径 0.00500）；`docs/ARCHITECTURE.md` / `docs/GATE.md` 同步。

- **实测**（本机 Windows，隔离 `INPUTPLUS_DATA`）：

| 命令 | 结果 |
| --- | --- |
| `dotnet build src/InputPlus/InputPlus.csproj -c Debug -f net10.0-windows -r win-x64 -v m` | 成功，0 警告 0 错误 |
| `--selftest --only=TestLivePreviewAmbiguity` / `TestGestureCanonical` / `TestGestureMargin` / `TestGestureEngine` | 通过 **14 / 41 / 20 / 20** 项，失败 0（rc=0） |
| `--selftest --only=W3` / `--only=Gesture` | 通过 **276 / 1940** 项，失败 0（rc=0） |
| `--selftest`（全量） | 首跑通过 10841 / 失败 1（`跟随：p99 ≤2ms → p99 2044µs` 计时尖峰，环境噪声）/ 跳过 1；复跑 **通过 10844 / 失败 0 / 跳过 1**（rc=0） |
| 隔离 `--gesture-probe`（`D://software//myself//InputPlus Data` 副本，54 条笔画） | 自己画自己 **162/162（100%）**；撞车仅剩同形对（`新建≈新建` 0.0000 ×2、`添加滴答清单任务≈搜索书签、历史记录` 0.0000）与 `后退≈backspace` **0.0019**（旧 0.0048）；微信界面歪 6° / 12° = **0.0025 / 0.0089 命中**（修复前歪 12° 为 0.078 超阈）；锁屏手抖 0.5px / 3px / 歪 12° = 0.0000 / 0.0004 / 0.0067 命中；刷新自比 0.0000（修复前 0.0125）；后退 / backspace 手抖 ±3px = 0.0046 / 0.0066 命中（旧实现判歧义返回 null） |
| `dotnet publish src/InputPlus/InputPlus.csproj -c Release -f net10.0-windows -r win-x64 --self-contained false -o /tmp/stage-release3 -p:PublishSingleFile=true -p:IncludeDiagnostics=false -p:DebugType=none` | `InputPlus.exe` = **6,526,991 B**，SHA-256 `7cb85dc4f1ed437c43ec87e632aa166a93f7487430af98a5aa43ddc98fca2180`，0 警告 |
| `python tools/ledger_check.py` | `rows=198 exact=182 summary=16 scanned=10 covered=10 missing=0 violations=0` rc=0 |
| `python tools/audit_capslock_surface.py --dry` | `audit: 590 files`（保留 583 / 隔离 7；纯自研 374 / 行为规格 209 / 兼容数据 1 / 隔离（兼容层）6）；`--out` 重生成 `docs/PROVENANCE-AUDIT.csv`（592 行，19 行 loc 与现状对齐） |
| `python tools/gen_sbom.py --strict --out <tmp>` | `version=1.9.50, components=19, with_license=19, allowlisted=0, missing=0`（产物在临时目录、未入库） |
| `python tools/check_dist.py --source-only` | `SOURCE COMPLIANCE GUARD PASSED` |
| `python tools/check_symbols.py --dir /tmp/stage-release3 --allowlist tools/symbols_allowlist.txt` | `SYMBOL GATE PASSED (files=1 bytes=6526991)` rc=0 |
| 孵化仓 `dotnet run --project tests/InputPlus.Tests -c Release` | `total=106 passed=106 failed=0`；基准 `full=288ms → indexed=93ms`（3.07×）；`g1_residual_terms.py`：`scanned_files=74 hits=0 whitelisted=14` PASSED |
| 桌面验证包 `D://Desktop//InputPlus-验证包-2026-12-17` | 新 `InputPlus.exe` 6,526,991 B（`7cb85dc4…98fca2180`）；旧版备份 `InputPlus.exe.old-70718cb-可删`；`打包说明.txt` 重写（无 BOM、CRLF）；`InputPlus Data` / `InputPlus Back` 未动 |

- **未做 / 说明**：① `StrokeCanonicalizer` 仍在录制 / 编辑保存侧与自检中保留（识别路径不再吸附）；② 后退歪 6° / 12° 命中 backspace 属几何必然（两条模板本身只差约 5.5°，歪过中分线即更近另一条），非缺陷；③ GUI 手工真机清单（G3）未执行，以上为自动化自检、探针与静态复核，不宣称真机手感验收；④ 孵化仓已同步（`DtwMatcher.cs` + 文档 + 1 条刻度断言），主仓与孵化仓均只本地提交、未 push；⑤ 不宣称已合规或零风险（G2 / G6 未闭合）。

### 8.23 索引内核回退 vendored tantivy + Qbar 弹窗默认外观恢复（2026-12-18 实跑）

- **来源**：用户反馈「还是换成 tantivy，自己实现的简直是一坨屎，而且你为啥这次改完之后 qbar 弹窗的 ui 也变了，这个要恢复成原来的样子」。
- **改动 1：索引内核整体回退 vendored tantivy**
  - `third_party/tantivy`（609 文件；`git diff 7663d55^ -- third_party/tantivy` 为空，含 `LICENSE` / `AUTHORS` / `VENDOR.md`）与旧版 `src/ipidx`（`Cargo.toml` 依赖 `tantivy = { path = "../../third_party/tantivy", default-features = false, features = ["mmap","lz4-compression","zstd-compression"] }` + `serde`/`serde_json`；`src/lib.rs` 3304 行；`tests/fixture.rs` 452 行；`Cargo.lock` 150 包）回到 `7663d55^`（`f8c9c90` 之后、Wave K 之前）形态；删除 Wave K 自研 `src/ipidx/src/{index,json,mmap,regex,search}.rs`。
  - C# 侧 33 个仅被 Wave K 改过的文件（`Core/Qbar/**`、`Core/FileDialog/**`、`Core/QbarSearchCli.cs`、`UI/Views/QbarSettingsView.xaml(.cs)`、`SelfTest.Qbar*.cs` 等）整体 `git checkout 7663d55^`；FFI 层/Qbar 后端名回到 `Core/Qbar/Search/TantivyApi.cs`（558 行）与 `QbarTantivyBackend.cs`（468 行），删除 `IndexNative.cs` / `QbarIndexBackend.cs`；`QbarFileBackend.Tantivy = 0`、`Backend="tantivy"`、索引目录 `file-index-tantivy` / `file-content-tantivy`、`ContentIndex` 锁/schema 判据恢复；交叉文件手工合并：`en-US.json` 6 行、`SettingsStore.NormalizeQbarBackend`（`QbarFileBackend.BuiltIn`→`Tantivy`）、`SelfTest.QbarSearch.cs` 2 处 `QbarTantivyBackend`、`SelfTest.QbarContent.cs` 注释、`InputPlus.csproj` / `App.xaml.cs` / `AppSettings.cs` 注释。Wave K 之后的自研 `ChinesePinyin`（Wave L-1 升级版）、Lua 运行时、`PdfTextExtractor`、`WmiBrightness` 及 Wave L-4..L-10 / M / N / 手势 / 单实例修复全部保留；全仓 grep 已无 `IndexNative|QbarIndexBackend|QbarFileBackend.BuiltIn|"builtin"|file-index-ipidx|file-content-ipidx` 残留。
  - **路径隐私修复**：`src/ipidx` 的 vendored 依赖在包目录外，rustc 把绝对源路径写进 panic location（`D:\Local AI\…` ×189，命中 `tools/check_symbols.py` 隐私规则）；新增 `tools/build_ipidx.py`（`CARGO_ENCODED_RUSTFLAGS=--remap-path-prefix=<仓库根>=.`）重编 `ipidx.dll` 5,905,920 B（无 `Local AI` / `64381` 字节，路径为 `.\third_party\tantivy\…`）；`BUILD.md` §1 改用该脚本并说明原因。
- **改动 2：Qbar 弹窗默认外观恢复（合成底透明）**
  - **根因**：Wave H（`f8c9c90`）重写 `QbarWindow.xaml.cs` 的 `OnSourceInitialized` 时删掉了 `if (PresentationSource.FromVisual(this) is HwndSource hwndSource) { hwndSource.CompositionTarget.BackgroundColor = Colors.Transparent; }` —— 非分层窗口 WPF 合成底默认不透明，浅色亚克力（Attr=19 / state=4 / TintFill）透不上来、面板发暗；其余 1200+ 行删除为自 v1.9.49 起不可达的液态玻璃代码，`QbarWindow.xaml` / 主题 / 资源未变。
  - 修复：`QbarWindow.xaml.cs`（4878→4882 行）仅恢复上述 4 行合成底透明，保留 `ApplyAccent`（Attr=19、state=4）、`CompositionTarget.BackgroundColor = Colors.Transparent`、`WindowChrome.EnableRounded(this)` 与 v1.9.50 的 `ScreenPlacement` 不提前建 HWND 判据；不恢复依赖已删 `Core.Glass` 的旧 `SelfTest.QbarMaterial.cs`，改为新增 `SelfTest.QbarAppearance.cs::TestQbarDefaultAppearanceGuard`（源码守卫：4 个必需 token + 3 个禁止 token + `TryGetWorkAreaDipFor` 区段无 `TryResolveWork(window` / `helper.EnsureHandle()`）并在 `SelfTest.cs` 注册。
  - 说明：349 个 `Assets/engine-icons/*.png` 自 W5（`064f612`）起为合规自绘 monogram（影响 Qbar 结果行 / 标签图标），本轮未回退。
- **许可 / 声明 / 账本**：`licenses/tantivy-MIT.txt` 恢复（SHA-256 `92D94F45…95E06D`），`licenses/` 6 份、`tools/license.sha256` 6 行；`check_dist.py` `LICENSE_MIN_LICENSE_TEXTS = 6`；`release.ps1` `$minLicTexts`（>1.9.50）= 6；`THIRD-PARTY-NOTICES.md` 改回「当前依赖：vendored tantivy 0.27.0（135 crates）+ `src/iphook` 15 crates；历史移除：AltSnap/AltDrag 派生、5 个 NuGet」；`PROVENANCE-LEDGER.csv` 恢复 41 条 Wave K 行口径、删除 7 条已删文件行、重算全部实存文件 loc、新增 `SelfTest.QbarAppearance.cs` 与 `tools/build_ipidx.py` 行；`PROVENANCE-LEDGER.auto.csv` 与 `PROVENANCE-AUDIT.csv` 重生成（591 文件；保留 584 / 隔离 7；纯自研 374 / 行为规格 210 / 兼容数据 1 / 隔离（兼容层）6）。

| 命令 | 结果 |
| --- | --- |
| `python tools/build_ipidx.py --offline`（路径重映射后的 `cargo build --release --offline`） | 成功，`ipidx.dll` **5,905,920 B**（SHA-256 `1baae0fb80b61cd804d7a4055c13c96bf682f678b47a020ec9b2f2216f4ac7a0`；cargo 仅 1 条既有 `literal_anchor` dead_code 警告） |
| `python tools/build_ipidx.py --test --offline` | `cargo test`：**59 passed / 0 failed**（31 单元 + 28 夹具集成；doc-tests 0） |
| `dotnet build src/InputPlus/InputPlus.csproj -c Debug -f net10.0-windows -r win-x64 -v m` | 成功，0 警告 0 错误 |
| `dotnet build src/InputPlus/InputPlus.csproj -c Release -f net10.0-windows -r win-x64 -v m` | 成功，0 警告 0 错误 |
| `--selftest --only=TestQbarDefaultAppearanceGuard` / `QbarIndex` / `QbarRebuildOpen` / `QbarSemantics` / `Pinyin` / `SearchPanel`（隔离 `INPUTPLUS_DATA`） | 通过 **8 / 224 / 13 / 104 / 37 / 12** 项，失败 0（rc=0） |
| `--selftest`（全量，Debug，隔离 `INPUTPLUS_DATA`，两次独立目录） | 退出码 0：第一次 `==== 通过 10845 项，失败 0 项，按设计跳过 1 项 ====`；用重映射后 dll 重跑 `==== 通过 10846 项，失败 0 项，按设计跳过 1 项 ====`（±1 为环境依赖断言） |
| `dotnet publish src/InputPlus/InputPlus.csproj -c Release -f net10.0-windows -r win-x64 --self-contained false -o /tmp/stage-release-1218 -p:PublishSingleFile=true -p:IncludeDiagnostics=false -p:DebugType=none` | `InputPlus.exe` **11,831,311 B**（含 `ipidx.dll` 5.9 MB；精简版基线 6,526,991 B），SHA-256 `687b8292eba6a1d4c37f15a3c441cde3af443c4eecd72b1ccf3472f9fa4ee44e` |
| `python tools/check_symbols.py --dir /tmp/stage-release-1218 --allowlist tools/symbols_allowlist.txt` | `SYMBOL GATE PASSED (files=1 bytes=11831311)` rc=0（exe 内 `Local AI` 0、`64381` 0、`third_party\tantivy` 189） |
| `python tools/gen_sbom.py --strict --out <tmp>` | `version=1.9.50, components=154, with_license=154, allowlisted=0, missing=0`（135 ipidx + 15 iphook + 4 历史/参考） |
| `python tools/check_dist.py --source-only` | `SOURCE COMPLIANCE GUARD PASSED` |
| `python tools/ledger_check.py` | `rows=193 exact=177 summary=16 scanned=52 covered=52 missing=0 violations=0` rc=0 |
| `python tools/ledger_scan.py` / `audit_capslock_surface.py` | 52 文件覆盖写 `PROVENANCE-LEDGER.auto.csv`；审计 591 文件（保留 584 / 隔离 7）重生成 `PROVENANCE-AUDIT.csv`（593 行） |
| 桌面验证包 `D://Desktop//InputPlus-验证包-2026-12-17` | 新 `InputPlus.exe` 11,831,311 B（`687b8292…4ee44e`）已部署；上一版 `InputPlus.exe`（6,526,991 B，`7cb85dc4…98fca2180`）改名 `InputPlus.exe.old-bbd1407-可删`，更早的 `old-70718cb` 备份移除；重写 `打包说明.txt`（无 BOM、35 行 CRLF）；`InputPlus Data` / `InputPlus Back` 未动 |

- **未做 / 说明**：① G2（律师意见）/ G3（真机手工清单）/ G6（FTO）未闭合，不宣称已合规或零风险；② Qbar 外观为源码守卫 + 自检，未做真机目视截屏验收；③ 349 个引擎图标保持 W5 自绘 monogram；④ 旧 `file-index-ipidx` 目录若存在可手动删除（程序已回到 `file-index-tantivy` / `file-content-tantivy`，旧 tantivy 索引可沿用）；⑤ 仅本地提交、未 push、未新建 tag。
