# tantivy vendored 补丁人工复核记录（W5）

- 复核日期：2026-12-16
- 复核对象：`third_party/tantivy`（tantivy 0.27.0，MIT，原样副本 + Input-Plus 2 组补丁）
- 依据：`third_party/tantivy/VENDOR.md`、源码中 `vendored patch (Input-Plus)` 标记（共 7 处，6 个文件）
- 复核方式：逐处阅读补丁代码与上下文，核对对上游 API/行为的影响面与许可义务；不依赖外部上游仓库在线 diff

## 1. 补丁清单与逐项结论

| # | 文件 | 位置 | 改动性质 | 行为影响 | 结论 |
| --- | --- | --- | --- | --- | --- |
| 1 | `src/indexer/mod.rs` | L52 起 | 新增进程级 `Mutex<Option<String>>` 死因槽与 `note_index_worker_error` / `take_last_index_worker_error` / `describe_index_worker_error` / `describe_worker_panic` | 仅在失败路径写入；`None` 时不改变任何返回值和日志；锁中毒用 `PoisonError::into_inner` 恢复，不在 `Drop` 中 panic | 通过：无新依赖，无公开 API 破坏 |
| 2 | `src/indexer/index_writer.rs` | L451 起 | worker 闭包把 `index_documents(...)?` 展开为先 `note_index_worker_error` 再 `Err` | 语义等价于 `?`（线程仍以 `Err` 结束），只多记录根因 | 通过 |
| 3 | `src/indexer/index_writer.rs` | L835 起 | `Drop` 中 `let _ = work.join();` 改为分别记录 `Ok(Err)` 与 panic payload | 不改变 Drop 语义；仅保留第一条根因 | 通过 |
| 4 | `src/lib.rs` | L236 起 | 重导出 `take_last_index_worker_error` | 纯增量导出 | 通过 |
| 5 | `src/directory/mmap_directory/mod.rs` | L363 起 | `atomic_write` 拆为 `atomic_write_attempt` + 有界重试循环（8 次，退避 15/30/60/120/240/480/960 ms，合计约 1.9 s） | 仅对 `PermissionDenied` / os error 5 / os error 32 重试；其它错误立即返回；耗尽后原样返回最后一次错误；每次尝试重建临时文件句柄；重试成功最多打印 50 行 stderr 诊断 | 通过：无死循环、无无限退避；临时文件与原文件同目录保证 rename 原子性 |
| 6 | `src/directory/managed_directory.rs` | L286 起 | `open_write` 给 `register_file_as_managed` 的错误追加“重写 .managed.json 失败（正在打开 …）”文案 | 仅错误文案变化，错误类型/传播路径不变 | 通过 |
| 7 | `src/indexer/segment_updater.rs` | L48 起 | `save_metas` 的 `atomic_write` 错误追加“commit 期重写 meta.json 失败”文案 | 仅错误文案变化 | 通过 |

## 2. 许可与合规核对

- `third_party/tantivy/LICENSE`（MIT 原文）、`AUTHORS`、`CHANGELOG.md` 均为原样保留，未改写；
- MIT 允许修改与再分发，义务为保留版权与许可声明：已在 `THIRD-PARTY-NOTICES.md` 增加 tantivy 条目（含 `Copyright (c) 2018 by the project authors, as listed in the AUTHORS file.` 与 MIT 全文），发行目录随附 `licenses/tantivy-MIT.txt`；
- 补丁未引入任何新 crate 依赖（仅用 `std`），不存在供应链许可扩散；
- `VENDOR.md` 已如实记录删除项（两个压测 JSON、`.github/`、`.claude/`）与两组补丁；`Cargo.toml` 未改动。

## 3. 残余风险与升级约定

- **风险**：重试最多增加约 1.9 s 阻塞（仅当 Windows 文件占用冲突持续时）；`AtomicU64`/`Mutex` 诊断为进程级全局，不影响索引正确性。
- **索引格式**：`INDEX_FORMAT_VERSION` 未改，旧索引可直接读取；无 schema/tokenizer 变化。
- **升级步骤**（与 `VENDOR.md` 一致）：解压新版本覆盖 → 重做删减 → 逐处重打本表 7 个 hunk（若上游已修 `work.join()` 或 `atomic_write` 冲突，则删除对应补丁并在 `VENDOR.md` 记录“上游已修”）→ `cargo test` → 更新 `VENDOR.md` 版本与差异表 → 重跑 `tools/check_dist.py` 与 SBOM 生成。
- 本记录只做工程复核，不构成法律意见；tantivy 的许可义务以 MIT 原文为准。
