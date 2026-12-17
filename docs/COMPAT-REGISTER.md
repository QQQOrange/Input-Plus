# 兼容层清单与到期条件（COMPAT-REGISTER）

> 版本：v1.0（Wave M · M11）｜ 2026-12-17
> 作用：兼容层（「读旧写新」的隔离代码）的唯一总账 —— 6 个隔离文件、命名空间、职责、写路径承诺、约定与到期条件。
> 机检口径：`python tools/audit_capslock_surface.py --dry` 的 `verdict 隔离（兼容层）` 行；逐文件判定见 `docs/PROVENANCE-AUDIT.csv`。
> 相关约定：`src/InputPlus/Compat/CapsLock/README.md`（只管 `Compat/CapsLock` 命名空间）。

## 1. 六个隔离文件

| # | 隔离文件 | 命名空间 | 职责（读旧） | 写路径承诺 |
| --- | --- | --- | --- | --- |
| 1 | `src/InputPlus/Compat/CapsLock/LegacyIniImporter.cs` | `InputPlus.Compat.CapsLock` | 旧 `settings.ini` → `AppSettings`（`keyFunc_*` 动作映射、`[QSearch]/[QRun]/[QWeb]/[TabHotString]/[QStyle]` 段） | 读旧写新：产出新模型，不落旧键 |
| 2 | `src/InputPlus/Compat/CapsLock/LegacyIniReader.cs` | `InputPlus.Compat.CapsLock` | 旧 `[Input]/[Performance]/[Blacklist]` 段 → `DragTuning` / `SnapTuning` / `Blacklist` | 同上：只产出新模型 |
| 3 | `src/InputPlus/Compat/CapsLock/LegacyProductNames.cs` | `InputPlus.Compat.CapsLock` | 旧产品名 / 环境变量名 / 自启值名 / 备份前缀 / 数据目录名常量 | 只作读旧探测时的匹配值，不写回旧名 |
| 4 | `src/InputPlus/Compat/LegacyConfig/DragSettings.LegacyKeys.cs` | `InputPlus.Core.HoldDrag`（`partial class DragSettings`） | 按住拖拽旧 JSON 键名（36 个 set-only 属性）→ 新属性 | 只读不写：属性只有 setter，保存只写新键 |
| 5 | `src/InputPlus/Compat/LegacyConfig/ScrollOptions.LegacyKeys.cs` | `InputPlus.Core.Settings`（`partial class ScrollOptions`） | 平滑滚动旧 JSON 键名（11 + 2 个 set-only 属性，整数项带宽容读转换器） | 只读不写，同上 |
| 6 | `src/InputPlus/Compat/Wg/LegacyImportPaths.cs` | `InputPlus.Compat.Wg` | 旧手势目录（`%APPDATA%\WGestures2`）探测 / 旧占位条目判定 | 只读探测，不写旧目录 |

> 第 4、5 项的命名空间按 C# 语法约束落在宿主类型的命名空间（`partial class` 必须与主定义同命名空间），
> 物理位置与审计口径仍归 `Compat/LegacyConfig/`（`audit_capslock_surface.py` 按路径 `/Compat/` 判定隔离）。

**同一到期口径、但不在 `Compat/` 目录的一处**：手势阈值 3 个旧 wire 键的只读常量住在共享库
`src/InputPlus.Gestures/GestureOptionsWire.cs`（`LegacyThresholdKey` / `LegacyImmediateThresholdKey` /
`LegacyTieMarginKey`）。共享库两仓逐字节一致、不能放 `Compat/`；`FromWire` 新键优先、旧键只做兜底，
`ToWire` 只输出新键（`AlignThreshold` / `AlignImmediateThreshold` / `AlignTieMargin`）。到期条件与下表相同。

## 2. 约定

1. **`Compat/` 是唯一允许出现旧名的目录**（`InputPlus.Compat.*` 三个命名空间 + 两个 `*.LegacyKeys.cs` partial 文件）；
   产品代码（`Core/`、`UI/`）只在旧名语义处引用这里的常量/入口，不直接写字面量。
2. **读旧写新，写路径不落旧键**：旧配置可读（旧 `settings.json` / 旧 `settings.ini` / 旧手势目录），
   保存与序列化只出现新键。自检钉住了这条（`SelfTest.W3` 的旧键夹具与 `ToWire` 断言、`SelfTest.Settings`
   的读旧写新端到端断言）。
3. **不动兼容层的映射逻辑与数据常量**：`LegacyProductNames.cs` / `LegacyImportPaths.cs` 的数据常量、
   `GestureModels.cs` 的 `[JsonPropertyName("FromWGestures")]` 读旧属性、`Compat/*` 的映射表一律原样；
   本轮（Wave M）只改了 `Compat/CapsLock/LegacyIniImporter.cs` 的 3 处**用户可见文案**与 3 处注释，逻辑一字未动。
4. **新增功能不要往兼容层加**：兼容层只减不增；新功能走自有命名。

## 3. 到期条件

- **承诺**：兼容承诺保留 **2 个大版本**（自 Wave J 的持久化键自有化 / Wave M 的阈值键改名为起点计）。
- **到期后**：整目录（`Compat/`）+ `GestureOptionsWire.Legacy*` 常量 + 相关本地化键一起删除，
  但**删前必须先做一次支持口径评估**（是否仍支持用户旧配置导入），评估结论写回本页。
- **删除时同步的账**：`docs/PROVENANCE-AUDIT.csv` 重生成（`隔离（兼容层）` 6 → 0 或对应变化）、
  `docs/PROVENANCE-LEDGER.csv` 对应行改 `DELETED_*`、`docs/GATE.md` 的 G5 行与 `GATE-RULE-W3W4` 行口径、
  `docs/COMPAT-REGISTER.md` 本节。
- **本轮（Wave M）不动兼容层**：`python tools/audit_capslock_surface.py --dry` 仍为 589 文件、
  `隔离（兼容层）` 6；`python tools/ledger_check.py` → `violations=0`。

## 4. 与 GATE 的关系

- `docs/GATE.md` 的 G5 行（灰区登记）与 `GATE-RULE-W3W4` 行（符号门禁判据）引用本页；
- G2（律师）/ G6（FTO）不因本页而改变状态：仍是「未闭合」（外部依赖）。
