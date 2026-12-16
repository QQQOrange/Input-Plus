# dist-notes —— 从 `dist/` 移出的**非发行物**归档

本目录保存 2026-12-16 从 `dist/` 中移出的三个对象。它们**不是发行物**，
过去却与发行目录混在一起，且因为目录名不匹配发行命名规则而被 `tools/check_dist.py` 静默跳过。

| 对象 | 大小 | 来源 / 是什么 | 发现时间 | 处置 |
|---|---|---|---|---|
| `ci-1.9.48/` | 16 KB | 2026-11 的 CI 探测残留：`InputPlus.exe` 仅 1,639 B，内容是 GitHub API JSON | 2026-12-16 | 移到本目录，不得回填 `dist/` |
| `e2e-1.9.20/` | 20 MB | 旧 E2E 构建产物（`InputPlus.exe` 19,948,069 B），非正式发布 | 2026-12-16 | 移到本目录，不得回填 `dist/` |
| `app-log-1.9.45.txt` | 792 KB | 历史运行日志（含用户数据目录路径），非发行物 | 2026-12-16 | 移到本目录，不得回填 `dist/` |

约定：

- **只移不删**：这三个对象是历史证据，不做内容修改，也不脱敏（脱敏随 Wave G 资产波统一处理）。
- **不得回填** `dist/`：`dist/` 的语义是"可上传的发行物"。`tools/check_dist.py` 现在对
  `dist/` 下的非发行目录/文件直接报错，不再静默跳过。
- 本目录**不参与主检查**（`python tools/check_dist.py` 默认只看 `dist/`）；
  可用 `python tools/check_dist.py --root dist-notes` 单独核对归档目录的形状。
- 版本库默认只跟踪本 README 与 `ci-1.9.48/`；`e2e-1.9.20/` 与 `app-log-1.9.45.txt`
  在 `.gitignore` 里排除（20 MB 旧二进制与含本机路径的运行日志不入 git），
  但它们在 `docs/PROVENANCE-LEDGER.csv` 有登记行。
