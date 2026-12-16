# golden 语料来源说明（README-PROVENANCE）

- `pre-tantivy-*.txt` / `pre-tantivy-*.paths.txt` / `compare-report.txt` 是 2026-11 采集的**搜索排序回归夹具**：
  采集时本机的真实文件路径与用户名，用于 `tools/qbar-golden-compare.ps1` 的逐字节比对。
- 这些文件是**被检索到的第三方文件路径样本**，不是本产品功能残留；其中出现的盘符路径与用户名不得据此认定为产品标识。
- 夹具位于 `docs/` 下，**不参与构建、不随任何发行物分发**（`tools/release.ps1` 不拷 `docs/`，已实测）。
- 保留原字节以维持回归对照价值；**脱敏随 Wave G 资产波统一执行**，届时同步更新比对基线。
