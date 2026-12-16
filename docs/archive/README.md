# 归档目录（历史记录）

本目录保存 **v1.9.50 及更早版本**的对照、施工与诊断文档。它们描述的是已被独立实现替换的旧实现，
或记录旧实现与外部项目的对照关系；保留它们是为了不抹掉历史，而不是为了让它们继续指导现行实现。

规则：

1. **不删除、不改写历史正文**；需要说明时只在文首追加归档横幅。
2. 本目录中的文档**不随发行包分发**，也不构成对现行版本的实现说明或合规结论。
3. 现行实现与合规状态以 [`../GATE.md`](../GATE.md) 为准；尚未闭合的法务事项由律师意见决定。
4. 下列文档的原路径（迁入本目录前）保留在此，供旧提交与旧 changelog 交叉引用：
   - `docs/GESTURE-WG2-PARITY.md` → `docs/archive/GESTURE-WG2-PARITY.md`
   - `docs/gestures-vs-wg2.md` → `docs/archive/gestures-vs-wg2.md`
   - `docs/wg2-settings-spec.md` → `docs/archive/wg2-settings-spec.md`
   - `docs/holddrag-gaps-spec.md` → `docs/archive/holddrag-gaps-spec.md`
   - `docs/analysis-gesture-2026-12-03.md` → `docs/archive/analysis-gesture-2026-12-03.md`
5. **v1.9.50 及更早版本**按 GPLv3 发布，其源码可得性与许可义务不因归档或后续重写而消失：
   仓库历史、`v1.9.50` 标签与 `v1.9.50-precleanroom` 备份标签保持不动，不得 force-push 或撤标签。
