# 参考目录与实际实现之间的隔离规则

本文件记录 Input-Plus 在合规改造期间的工程隔离规则。它不是法律意见；涉及披露范围与许可结论的事项，
以律师意见（G2）为准。

## 1. 参考目录（只读、禁入实现环境）

以下位置的旧实现、反编译产物与第三方参考副本**只用于核对事实与行为**，不得被产品源码、测试或构建脚本引用：

| 路径 | 内容 | 处理 |
| --- | --- | --- |
| `D:\Local AI\_归档\`（含 WG2 反编译源码、SmoothScroll 参考包、liquidDX11 副本等） | 旧实现与第三方参考 | 仅律师/合规负责人可访问的只读介质；实现人员禁读 |
| `D:\Downloads\Compressed\AltSnap-main`、`altdrag-master` | 旧版 HoldDrag 的来源副本 | 同上 |
| 仓库内 `upstream/` | CapsLock+ 未修改副本（GPL-2.0-only） | 仅行为对照，不参与构建、不随发行包分发，说明见 `upstream/README-PROVENANCE.md` |
| 仓库内 `docs/archive/` | 旧实现对照与施工文档 | 仅历史记录，不随发行包分发，说明见 `docs/archive/README.md` |

## 2. 工程规则

1. **构建隔离**：`InputPlus.csproj` 与各 `Cargo.toml` 不得引用 `upstream/`、`docs/archive/` 或上述参考目录；
   `third_party/tantivy` 是唯一允许随构建使用的 vendored 第三方源码，保留 `LICENSE`、`CHANGELOG.md` 与 `VENDOR.md`。
2. **不得回填**：新实现（`InputPlus-Next` 孵化仓）不复制主仓旧实现文件，主仓也不把新实现回填进旧文件来冒充清理。
3. **不得以旧实现作在线 oracle**：验收只对比外部可观测输入/输出清单（JSON/行为契据），不共享进程、不互调代码。
4. **发布物不带参考内容**：发行目录不含 `upstream/`、`docs/archive/`、参考目录文件与第三方站点图标集。
5. **变更留痕**：对旧实现的清理只做删除引用/重述/改名等可审计改动；对照文档归档而非删除。

## 3. 备份与不可撤销义务

- `v1.9.50` 标签与 `v1.9.50-precleanroom` 标签固定指向改造前基线（`46d4a59`）。
- 全量历史 bundle：`D:/Local AI/git/ip-1.9.50.bundle`（离线留存）。
- v1.9.50 及更早版本继续按 GPLv3 承担义务；任何新版本只覆盖新表达，不宣称历史版本从未使用 GPL。
