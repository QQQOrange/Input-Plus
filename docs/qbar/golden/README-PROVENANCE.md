# golden 语料来源说明（README-PROVENANCE）

- `pre-tantivy-*.txt` / `pre-tantivy-*.paths.txt` / `compare-report.txt` 是 2026-11 采集的**搜索排序回归夹具**：采集时本机的真实文件路径与用户名，用于 `tools/qbar-golden-compare.ps1` 的逐字节比对。
- **2026-12-16（Wave G）脱敏**：夹具里采集期本机用户名统一替换为占位 `demo`（字面 1:1 替换、其它字节不变，编码/换行/BOM 原样；共 42 文件 955 处）。`tools/qbar-golden-sanitize.py` 可复跑且幂等（再跑 0 处）。
- 比对口径：`tools/qbar-golden-compare.ps1` 把当前 `%USERNAME%` 归一为 `demo` 后与基线比（两侧过同一个归一函数，基线侧已是占位）。
- 采集口径：`tools/qbar-golden.ps1` 自 2026-12-16 起**落盘即脱敏**（写出的 `.txt` / `.paths.txt` 直接是占位 `demo`），不会再现新的本机用户名。
- 这些文件是**被检索到的第三方文件路径样本**，不是本产品功能残留；其中出现的盘符路径与用户名占位不得据此认定为产品标识。
- 夹具位于 `docs/` 下，**不参与构建、不随任何发行物分发**（`tools/release.ps1` 不拷 `docs/`，已实测）。
