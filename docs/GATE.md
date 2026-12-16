# 合规门禁与外部依赖（GATE）

本文件记录 Input-Plus 合规改造的六道门禁、当前状态与外部依赖。它不是法律意见；
任何许可切换、披露范围与衍生性结论均以律师书面意见（G2）为准。

- 仓库基线：`v1.9.50`（`46d4a59`）；合规工作分支：`compliance/w0-w1`
- 改造前备份标签：`v1.9.50-precleanroom`；全量历史 bundle：`D:/Local AI/git/ip-1.9.50.bundle`
- 独立重写孵化仓：`InputPlus-Next`（W2 平滑滚动 / W3 鼠标手势 / W4 按住拖拽，103 项验收测试；W2 已于批次 1 迁入主仓并接线）
- 参考目录隔离规则：[`../WORKSPACE-RULES.md`](../WORKSPACE-RULES.md)

## 1. 六门状态

| 门 | 判据 | 验证方式 | 当前状态 |
| --- | --- | --- | --- |
| **G1 无残留表达（三个 P0）** | 手势、按住拖拽、平滑滚动的新实现中不存在旧实现的标识符、常量组合与来源引述 | 孵化仓 `tools/gates/g1_residual_terms.py` 机检（74 文件、0 命中、14 条白名单）+ 人工抽查 | **孵化仓通过**；批次 1 已把 W2（平滑滚动）接入主仓并删除旧滚轮内核 5 文件 + 4 个旧自检；W3/W4 旧实现仍在主仓，待 Wave E 接线后删除 |
| **G2 许可可切换** | 律师 memo：无 GPL 派生面；clean-room 协议与声明有效 | 律师签字 | **未闭合（外部依赖）** |
| **G3 行为等价** | 蓝图各验收矩阵全绿 + 至少一轮真机清单 | 测试报告 + 人工签字 | 孵化仓 103/103 逻辑/数值测试通过；主仓 `--selftest` 全量 10798 项通过 0 失败（QA 修订后；修订前 10796，见 §8）；**真机清单未执行（外部环境）** |
| **G4 声明完整** | NOTICES 含 tantivy / liquidDX11(poncipp) / AHK 说明；发行目录含 LICENSE + NOTICES + 许可证全文 + SBOM；Cargo license 字段一致；已发布 `dist/<ver>/` 未被回填 | 解包检查 + `tools/check_dist.py` 守卫 | **本分支已完成可做部分**：NOTICES 已补；Cargo license 已修正；`dist/1.9.50` 未动，补发文本见 `dist/1.9.50+lic/`；下一版本打包脚本已接入守卫 |
| **G5 灰区登记** | 键盘钩子 Track A 完成、Track B 明确决策；`upstream/` 已处置；349 个站点图标已替换；`Wg2*` / `WGestures*` / `LiquidGlass` 命名清理 | 决策记录 + 资产清单 + 走查 | Track A 完成（见 §2）；Track B **明确决策：暂不做**（P2，非发布阻断）；`upstream/` 已加来源说明；图标已替换为自绘 monogram 并纳入脚本；命名清理随新实现接线完成 |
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
| 主仓新实现接线 | 下一波次开发 | **W2 已完成（批次 1）**：新引擎接进 `ScrollPump`，旧滚轮内核与旧自检已删。W3（手势）/ W4（按住拖拽）仍在孵化仓，主仓旧实现未退役 —— 待 Wave E 接线 |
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
| `R-16 / D-07` | 诊断符号不入发行物 | `InputPlus.csproj` 的 `IncludeDiagnostics` 拆成两行条件（Release 默认 false）；`tools/release.ps1` 显式传 `-p:IncludeDiagnostics=false` 并在写 `SHA256SUMS.txt` 前调用 `tools/check_symbols.py`，命中即中止发布 | 已完成（批次 1）；**注意**：当前树上该门禁仍会红 —— W3/W4 旧实现未退役（`AltDrag*`/`AltSnap*`/`SnapEngine`/`Wg*`/`WGestures`），按设计属"待接线"而非"漏检"；本机路径样例串（`64381`）已在修订 `d97ea07` 清除（不属 W3/W4 范围，不应等 Wave E） |

## 7. Git 时间线（主仓）

- 主仓的合规工作分支是 `compliance/w0-w1`，自 `064f612` 起本地提交；**未 push、未打发行 tag、未动 `origin`**。
- 批次 1 的本地备份标签：`w1-baseline-064f612`（指向动手前的 HEAD）。
- 孵化仓 `InputPlus-Next`（已移到 `D:/Local AI/git/InputPlus-Next`）的 git 历史**始于 2026-12-16**，晚于其代码写作时间；详见该仓 `docs/GATE.md` 的 `## Git 时间线`。不要把本仓或被仓的 commit 日期当作隔离/先后的证据。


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
