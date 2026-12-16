# Compat/CapsLock —— 旧版键盘配置兼容层

本目录是**唯一**允许出现旧版键盘脚本（AutoHotkey）命名与 INI 段名的地方：
`InputPlus.Compat.CapsLock` 命名空间只做「读旧 → 写新」的一次性转换，不承载业务逻辑，
产品代码（`Core/`、`UI/`）不直接引用旧名。

| 文件 | 职责 |
|---|---|
| `LegacyIniImporter.cs` | 旧版 `settings.ini` → 新 `AppSettings`：`keyFunc_*` → 新动作 ID、`[QSearch]/[QRun]/[QWeb]/[TabHotString]/[QStyle]` → 新条目表 |
| `LegacyIniReader.cs` | 旧版 HoldDrag 配置段（`[Input]/[Performance]/[Blacklist]`）→ `DragTuning/SnapTuning/Blacklist` |

约定：

1. 这里只读旧键、写新键；新增功能不要往这里加。
2. 兼容映射表随用户旧配置的消失而退役（计划保留 2 个大版本）。
3. 文件级审计矩阵见 `docs/PROVENANCE-AUDIT.csv`（`python tools/audit_capslock_surface.py` 重生成）。
