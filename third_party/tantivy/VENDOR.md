# tantivy（vendored）

这里是 **tantivy v0.27.0** 的副本，供 `src/ipidx` 以 `path` 依赖构建。

- 上游：https://github.com/quickwit-oss/tantivy
- 版本：`0.27.0`（见本目录 `Cargo.toml` 的 `version`）
- 许可证：MIT（见 `LICENSE`，原样保留）
- 变更记录：`CHANGELOG.md` 原样保留

## 与上游的差异

| 动作 | 路径 | 原因 |
|------|------|------|
| 删除 | `benches/gh.json`（2.3 MB） | 压测数据，构建不需要；仓库体积 |
| 删除 | `benches/hdfs.json`（22 MB） | 同上 |
| 删除 | `.github/` | 上游 CI 配置，vendored 副本不跑 |
| 删除 | `.claude/` | 上游本地工具目录 |
| **改代码** | `src/indexer/mod.rs` + `src/indexer/index_writer.rs` + `src/lib.rs` | 保留索引 worker 线程被杀时的**真实死因**（见第 1 节） |
| **改代码** | `src/directory/mmap_directory/mod.rs` + `src/directory/managed_directory.rs` + `src/indexer/segment_updater.rs` | 原子写遇「拒绝访问」做**有界重试**，并修掉"错误挂到段文件名上"的误导（见第 2 节） |

`benches/*.rs` 保留着（`Cargo.toml` 里有 `[[bench]]` 声明，删掉会让清单指向不存在的
目标）；只删了两份大的 JSON 数据文件，`cargo build` / `cargo test` 都不碰它们。

`Cargo.toml` **没有任何改动**（依赖、feature、profile 都还是上游的）。`.rs` 有两处补丁，
就是下面两节。两处都是 Input-Plus 的补丁，注释里都带 `vendored patch (Input-Plus)`。

## 第 1 节 / 保留索引线程的真实死因

**2026-12-13 加。** 在此之前本文件写着"没有修改任何 `.rs` … 编出来的行为和
crates.io 上的 `tantivy 0.27.0` 完全一致"——那句从这一刻起不再成立，改成如实记录。

### 改了什么

1. `src/indexer/mod.rs`：新增进程级的死因记录点（**没有引入任何新依赖**，只用
   `std::sync::Mutex`）：

   ```rust
   static LAST_INDEX_WORKER_ERROR: Mutex<Option<String>> = Mutex::new(None);

   pub(crate) fn note_index_worker_error(detail: impl Into<String>);   // 只保留第一条
   pub fn take_last_index_worker_error() -> Option<String>;            // 取走并清空
   pub(crate) fn describe_index_worker_error(&TantivyError) -> String; // Display + Debug
   pub(crate) fn describe_worker_panic(&(dyn Any + Send)) -> String;
   ```

   * **只保留第一条**，不是最新一条：一个 worker 死掉之后，后续每一次
     `add_document` 都会立刻以同一个 "killed" 症状失败；覆盖写会把**根因**
     换成它自己的一堆症状。
   * 锁中毒不当作错误：用 `PoisonError::into_inner()` 取回数据，
     **绝不因为记录而 panic**（这条路径在 `Drop` 里被调用）。

2. `src/indexer/index_writer.rs`，两处：

   * `fn add_indexing_worker` 的闭包体里，原来的

     ```rust
     index_documents(/* … */)?;
     ```

     改成先看返回值、`super::note_index_worker_error(...)` 之后再 `return Err(err)`。
     **语义不变**：`?` 本来也会让闭包带着 `Err` 结束、让 `IndexWriterBomb`
     在 drop 时 kill 掉 writer 状态 —— 改的只是"顺手把死因记下来"。

   * `impl Drop for IndexWriter` 里，原来的

     ```rust
     let _ = work.join();
     ```

     改成对 `join()` 的**两层**结果都做记录：

     ```rust
     match work.join() {
         Ok(Ok(())) => {}
         Ok(Err(err)) => super::note_index_worker_error(super::describe_index_worker_error(&err)),
         Err(payload) => super::note_index_worker_error(super::describe_worker_panic(payload.as_ref())),
     }
     ```

     外层 `Err` 是 worker **panic**，内层 `Err` 是闭包返回的 `TantivyError`。
     **`Drop` 的行为不变**（仍然忽略错误、仍然不 panic）。

3. `src/lib.rs`：`pub use crate::indexer::take_last_index_worker_error;`
   ——`indexer` 是 `pub mod`，但 `index_writer` 是 `pub(crate) mod`，所以记录点
   放在 `mod.rs` 里、从 crate 根再导出一次，`ipidx` 才调得到。

### 为什么改

上游把唯一的证据丢掉了：

* `send_add_documents_batch` 在 `IndexWriterStatus::is_alive()` 为 false 或通道
  已断时返回 `error_in_index_worker_thread("An index writer was killed.")`
  —— 这只是**症状**；
* 状态被 kill 的唯一途径是 `IndexWriterBomb` 被 drop 时执行 `Inner::kill()`，
  而 bomb 只在闭包走"没有更多文档"这条干净路径时才 `defuse()`；
* 闭包里的 `?` 带着 `Err` 结束 → bomb 没 defuse → 下一条 `add_document` 报
  "killed"；
* 真正的原因（`index_documents` 里那个 `io::Error`）只存在于 worker 线程的
  返回值里，而 `impl Drop for IndexWriter` 是 `let _ = work.join();`：`JoinHandle`
  的 `Result` 被直接丢掉，**永远不会落地**。

结果是现场日志里只能看到 `An error occurred in a thread: 'An index writer was killed.'`，
没法判断是杀软/Windows Search 短暂占住段文件、还是我们自己的句柄泄漏。
Windows 上这两种情况的原文分别是「拒绝访问。」（os error 5）和
「另一个程序正在使用此文件。」（os error 32）—— 恰恰是要拿到才能定性的那一句。

### 补丁抓到的东西（2026-12-13，本机实跑两轮）

原文（`--index-status --rebuild`，隔离目录，逐字）：

```
An error occurred in a thread: 'An index writer was killed.. A worker thread encountered
an error (io::Error most likely) or panicked.'（索引线程底层原因：
Failed to open file for write: 'IoError { io_error: Os { code: 5, kind: PermissionDenied,
message: "拒绝访问。" }, filepath: "6abeff8358d24f8dbf4acf7fdb857a18.pos" }'
[OpenWriteError(IoError { ... filepath: "6abeff8358d24f8dbf4acf7fdb857a18.pos" })]）
```

另一轮同一位置换成 `…a6255218bea77869.fast`。两轮自愈 17 / 23 次，都没丢条。

**`.pos` / `.fast` / `.fieldnorm` / `.store` 都出现过，说明不是某一种段文件的问题。**
上游这里有一处**路径误导**值得记住：

* `ManagedDirectory::open_write` 先调 `register_file_as_managed(path)`，失败时用
  `OpenWriteError::wrap_io_error(io_error, path)` —— `path` 是**正要打开的那个段文件**；
* 而 `register_file_as_managed` 内部会 `save_managed_paths` → `atomic_write(".managed.json")`
  （同目录建随机名临时文件 + `sync_data` + `rename` 覆盖）；
* 于是 `.managed.json` 这一次 rename 失败，会被报成「`xxx.pos` 打不开」。

换句话说：报错里的文件名**不一定是真正失败的那次文件操作**。要分清这两处，最省的办法是
在 `managed_directory.rs` 的 `open_write` 里把「哪一步失败」注进 io::Error 的文案
（本次没做，只做到「底层原因可读」这一步）。

### 不犯错时的行为

完全不变：`take_last_index_worker_error()` 返回 `None`，不写任何日志、
不影响任何返回码、不改变任何时序。唯一对外可见的差别是 `ipidx` 在自己原有的
错误串后面多拼一句「（索引线程底层原因：…）」，而且只在失败路径上拼。

## 第 2 节 / 原子写遇「拒绝访问」做有界重试（真修复）

**2026-12-13 加，紧接第 1 节。** 第 1 节把死因抓出来之后，位置就指到了
`atomic_write`（同目录临时文件 + `rename` 覆盖已存在文件）。这一节是**修复**。

### 改了什么

1. `src/directory/mmap_directory/mod.rs`：

   * 原来的 `atomic_write` 拆成"一次尝试" `atomic_write_attempt` + 外层**有界重试循环**；
     **整段重试**（不是只重试 rename），每次尝试都重建临时文件句柄（上一次已被
     `persist` 消费掉）。
   * 参数：`ATOMIC_WRITE_ATTEMPTS = 8`，退避 `15 / 30 / 60 / 120 / 240 / 480 / 960 ms`
     （合计约 **1.9 s**），成功即返回。
   * **只重试这一类**：`ErrorKind::PermissionDenied` 或 `raw_os_error()` 是 `5`
     （`ERROR_ACCESS_DENIED`）或 `32`（`ERROR_SHARING_VIOLATION`）。其它错误
     （磁盘满、只读、路径不存在）**立刻返回**——对它们重试只是让调用方白等。
   * **8 次都失败仍然原样返回 Err**（只是文案里带上"重试 8 次后仍失败"），
     上层 `QbarIndex` 的自愈照旧生效。
   * 观测点：`static ATOMIC_WRITE_RETRIES: AtomicU64` 累计次数；**每次重试成功**
     往 stderr 打一行（每进程最多 50 行，避免刷屏）：

     ```
     ipidx: 原子写重试成功 · 第 2 次 · .managed.json（累计 7 次）
     ```

     CLI（`--index-status`）会把 stderr 重定向到文件，所以验证时看得见；GUI 里没人看到，无害。
   * 最终失败时错误文案里写明**真正失败的文件**：`原子写 "…\.managed.json" 重试 8 次后
     仍失败：拒绝访问。 (os error 5)`。
2. `src/directory/managed_directory.rs`：`open_write` 里 `register_file_as_managed`
   的 `map_err` 加一步标注，文案变成
   `重写 .managed.json 失败（正在打开 "xxx.pos"）：…` —— **同时**保留"真正失败的那一步"
   和"正要打开的段文件名"。这就是第 1 节里说的"路径误导"。
3. `src/indexer/segment_updater.rs`：`save_metas` 的 `atomic_write` 加
   `commit 期重写 meta.json 失败：…` 标注。

### 为什么改

`atomic_write` 的两条调用路径正好就是两条出事路径：

| 目标文件 | 什么时候写 | 出事表现 |
|---------|-----------|---------|
| `.managed.json` | **每打开一个段文件写一次**（一轮全盘重建约 1,140 次） | 索引 worker 线程被杀 → `An index writer was killed.` → C# 关索引 + 重开 + 整批重放 |
| `meta.json` | 每次 `commit` 的 `save_metas` | `commit 失败：… PermissionDenied` |

Windows 上"替换一个正被别的进程（杀软实时监控 / 索引服务 / 备份同步）打开的文件"会拿到
`ERROR_ACCESS_DENIED(5)`，这是**暂时性**的，几十到几百毫秒就放开。不重试的后果不是"慢一点"，
而是整个 `IndexWriter` 被 `IndexWriterBomb` 杀掉、宿主必须重开索引并整份重放 ——
本机实测一轮全盘重建发生 **17 / 23 / 21 次**，每次几十到几百条。

### 不重试时的行为差异

只有"`PermissionDenied` / os error 5 / 32"这一族错误会多花最多 1.9 s 然后成功（或原样失败）。
其它错误、以及完全没出错时的路径，与本补丁之前**逐字节一致**。

## 升级怎么做

1. 把新版本上游解压到临时目录；
2. 覆盖本目录，然后重新做上表里的删减；
3. **把第 1 节与第 2 节的补丁重新打一遍**（上游若已修掉 `let _ = work.join();`，
   就删掉第 1 节、改这一节为"上游已修"并删掉 `ipidx` 侧的调用；若上游已修原子写
   的 Windows 共享冲突，就删掉第 2 节，但先确认 `atomic_write` 里确实有重试）；
4. 改 `src/ipidx/Cargo.toml` 里的特性列表（如果有变化），跑 `cargo test`；
5. 更新本文件的版本号与差异表；
6. 更新 `docs/qbar/TANTIVY-MIGRATION.md` 的 schema/tokenizer 说明（API 可能变）。

## 为什么 vendored 而不是 crates.io

正式产物是随 `InputPlus.exe` 一起走的 `ipidx.dll`。构建环境可能没网，
而"能不能离线重建出同一个 dll"直接决定发布可复现。代价是本目录多几 MB 源码。
