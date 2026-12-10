# 本地搜索（Qbar 索引与查询）审计 —— 2026-12-10 · v1.7.128

> 基线：`D:\Local AI\git\Input-Plus源代码`，HEAD `90103b9` / tag `v1.7.128`。
> 上游：`D:\Local AI\_归档\tantivy-main`（下列 `src/...` 未加前缀的都是上游路径）。
> 本报告**只读**产品源码，未改动 `src\` 下任何文件；每条结论后的 `文件:行号` 都是当前 HEAD 的行号。
> 标「未实测」的条目没有真机数据 —— 本机没有用户那份真实索引目录（只有 `InputPlus-旧缓存`），体积类结论只能给按字段的估算。

---

## 1. 结论

**① 与上游最关键的三条行为差异**

1. **索引层被降级成"只出候选窗口"，语义复核与唯一一份打分全在 C#**（`src/ipidx/src/lib.rs:18-21` 的第三条硬约束、`Core/Qbar/QbarNameScore.cs`、`Core/Qbar/QbarSpecFilter.cs`）。于是上游那套 BM25 / PhraseQuery / 位置打分在本项目里**整条链路都不参与最终排序**；`order_by_score` 只剩「名字命中 ×4」这一层粗序（`lib.rs:951-955`）。
2. **打开索引后强制静默 180 秒不合并**，之后才装回 `LogMergePolicy`，并按「一次只合最小的 8 段 / 间隔 45 秒 / 每会话 6 批」慢慢收（`lib.rs:112-133`、`:183-208`、`:1091`、`:1130`）。上游是 `ipidx_open` 一返回就按策略合并 —— 这条差异有 22.6 GB 工作集的真机事故背书（`lib.rs:1078-1088`），**是有意为之且方向正确**。
3. **`ReloadPolicy::Manual` + 每次 commit 显式 `reload()`**（`lib.rs:1098`、`:1442`），上游默认是 `OnCommitWithDelay` 的后台轮询。好处是「commit 返回即可搜到」是确定性的；代价是**别的进程**写进来的新段永远看不到（单写者锁已经排除了这种情形，见对照点 7）。

**② 现存最严重的 bug**：索引**没有任何"对照磁盘删除"的路径**（F1）。全仓唯一的删除入口是文件系统监控回调（`Core/Qbar/QbarIndex.cs:1985` → `:1591` → `:1661`），而盘根是**故意不挂监视**的（`QbarIndex.cs:1894-1916`）、注释说"其余靠 6 小时校准兜底"（`:1903-1904`），可 6 小时校准只 upsert、从不删除（`QbarIndex.cs:2103-2147`、`:2425`）。后果是：程序没运行时删掉的文件、被改名/移动的目录下整棵子树、盘根下（非用户目录）的任何删除，会**永久**留在索引里，搜索结果点开报"找不到"。

**③ 最值得先做的三件事**

1. 给索引加一条**按目录前缀删除**的能力并在两处接上（F1）：监控收到"目录被删/改名"、以及校准每扫完一个目录后的差集删除。这是本轮唯一的结构性正确性缺口。
2. `QbarIndexWatcher.Flush` 的"删优先"加一次 `File.Exists/Directory.Exists` 复核（F3，三行改动，回归面极小）。
3. 给 `name` 字段单独开回 fieldnorms（F2），让窗口内恢复"短名/精确名优先"——随下次 `SCHEMA_VERSION` 升级一起做，成本约 1 字节/文档。

---

## 2. 历史项复核表

| 项 | 历史结论 | 当前状态 | 证据 |
|---|---|---|---|
| T1（ngram 降 `Basic` + 关 fieldnorms） | `WithFreqsAndPositions` → `Basic`，体积降一半 | **已落地**；`SCHEMA_VERSION = 3` 与 C# 的 `SchemaVersion = 3` 一致 | `lib.rs:45-48`、`:360-369`（`Basic` + `set_fieldnorms(false)`）、`QbarIndex.cs:37`；正文同口径 `lib.rs:2024-2032` |
| T1 的论证 | "fieldnorms 在 ngram 上是纯浪费" | **对 `path`/`dir`/`pinyin` 成立，对 `name` 不成立** —— 它是窗口内唯一的"短名优先"信号（F2） | `lib.rs:354-356` 的注释 vs `:366` |
| T2（查询侧 `WithFreqs` → `Basic`） | 不再让 tantivy 算 BM25 | **一半**：`TermQuery` 已全改 `Basic`（`lib.rs:594`、`:602`、`:820`、`:879`、`:1596`），但 `assemble` 仍在套 `BoostQuery(name_only, 4.0)` 并按 score 取窗（`:952`、`:1659`） | `lib.rs:587-606`、`:935-974` |
| T3（`del_docs_ratio` 保持 1.0 + 可压缩提示） | 不按删除比例合并；把 `deleted/live_percent` 交给 UI | **已落地**；从未调用 `set_del_docs_ratio_before_merge`（保持上游默认 1.0），提示阈值为 `Deleted>=2000 && LivePercent<70` | `lib.rs:1078-1091`、`:1918-1928`、`:1881-1890`；`QbarIndex.cs:1866`；上游默认 `src/indexer/log_merge_policy.rs:15` |
| T4（doc store 缓存 100 → 256） | 段多、结果散时命中率低 | **已落地**（两套索引都改了） | `lib.rs:1099-1103`、`:2281`；上游默认 `src/store/reader.rs:25` = 100 |
| P2 #37（查询跑在 UI 线程） | 逐键输入卡顿 | **已修**：后台 `Task.Run` + 序号作废 + `DispatcherPriority 4` 回投 | `UI/Windows/QbarWindow.xaml.cs:4593`（起）、`Core/Qbar/QbarIndex.cs:1775`（`WaitReady(4_500)`） |
| "比教科书更细"①：Manual reload | 自动+手动双份 | **成立** | `lib.rs:1092-1098`、`:1442-1445` |
| "更细"②：NoMergePolicy → 180 s 装回 | 避免 open 即全量合并 | **成立**（但有跨实例瑕疵，F8） | `lib.rs:183-208`、`:1091`、`:1130`、`:2307` |
| "更细"③：2 worker × 32 MB | 8 条线程抢核 → 6 条 | **成立**；注释里还留着"64 MB/线程"的旧话（F11） | `lib.rs:1061-1070`（`num_worker_threads(2)`、`32 * 1024 * 1024`） |
| "更细"④：合并线程不降到 1 | 降到 1 会导致段数震荡 | **成立**，且已写进代码注释；内容索引取 1 | `lib.rs:1046-1052`、`:1068`（=2）、`:2265`（=1） |

---

## 3. 十一个对照点逐条结论

| # | 对照点 | Input-Plus 现状 | 上游做法 | 结论 |
|---|---|---|---|---|
| 1 | Schema / 索引选项 | ngram 字段 `Basic` + fieldnorms 全关；raw 字段 `Basic`；`size/mtime/depth` 只 FAST+STORED，`isdir` FAST\|STORED\|INDEXED | `IndexRecordOption` 默认 `WithFreqsAndPositions`，字段长度进 fieldnorms 供 BM25 | **已按 T1/T2 改到位**（`lib.rs:360-408`）。唯一遗留：`name` 上的 fieldnorms 该留（F2） |
| 2 | 分词 | 名字索引 `all_ngrams(1,2)` + `LowerCaser` + `RemoveLongFilter(64)`；正文索引 `all_ngrams(2,3)` + `(40)`；查询侧只发 2-gram，单字符退 1-gram | `NgramTokenizer` 的 `min/max` 由调用方定，position 恒 0 | **自洽**：两套索引不同档是刻意的（`lib.rs:2051-2053` 有解释）。1-gram 只服务单字查询，是体积主项（F7） |
| 3 | 查询构造 | 无 `PhraseQuery`（注释 + spike 实测）；词=Must 的 BooleanQuery；`name OR dir` 用 Should；ext 用 Should-in-Boolean；`*.ext` glob 直接译成 ext 倒排；regex 剥锚点后走 `RegexQuery(name_raw)`，自动机编不出就退"全部字面量片段 AND 预筛"；size/date 走 `FastFieldRangeQuery` | `PhraseQuery` 在 ngram 上必 0 命中（`src/tokenizer/ngram_tokenizer.rs:168`） | **优于上游常规写法**：谓词全下推 + 明确的超集保证（`lib.rs:887-930`） |
| 4 | 打分 | 索引侧只剩「名字命中 ×4」的粗序；最终序 = `QbarNameScore`（1000/850/780/640/600 − 名长 − 深度 + 12） | BM25（K1=1.2/B=0.75，需 fieldnorms） | **两套不冲突**（C# 全量重排后截窗 `QbarTantivyBackend.cs:140-150`），但**窗口成员由粗序决定**——这是 F2 的要害 |
| 5 | 合并策略 | open 挂 `NoMergePolicy`；180 s 后装 `LogMergePolicy` + 分批；`del_docs_ratio` 保持 1.0；2 worker × 32 MB；merge 2（正文 1） | `LogMergePolicy` 默认 8 段起合、`del_docs_ratio` 1.0、`num_merge_threads` 4、`memory_budget_per_thread` ≈15 MB | **有意偏离且更保守**（`lib.rs:101-133` 有两次真机事故记录）。别照抄"0.3"那条 |
| 6 | doc store 缓存 | 256 块/段 | 100 块/段（`src/store/reader.rs:25`） | **已改，方向正确**（结果页 12~50 条、段多时命中率差） |
| 7 | Reload 语义 / 多进程 | `Manual` + commit 后 reload；`-6`（写者锁忙）**不清空**索引 | 单写者靠锁文件，第二个 writer 拿 `LockError::LockBusy`（`src/directory/directory.rs:186-196`、`src/directory/error.rs:19`） | **正确**：`QbarIndex.cs:1137-1150` 只对 -4/-7 清空重建；把 -6 也清空等于删掉另一个进程正在用的索引 |
| 8 | 增量索引 | watcher：1500 ms 去抖 / 4096 条 / 64 KB 缓冲 / 句柄失效退 30 s 轮询；溢出 → 整根重扫（`QbarIndex.cs:1990-2038`）；`.bak-*` 由 `IndexHousekeeping` 按 7 天清 | 无对应物 | **只增不删**（F1），另有"删优先"丢掉重建文件（F3） |
| 9 | 索引体积 / 压缩 | 只在 `ipidx_stats` 里 `dir_size` 递归统计（`lib.rs:1916`、`:1959-1973`）；stored 字段有大量从不读回的重复 | — | **未实测**。按字段估算：stored 冗余约 130–150 MB / 67 万条（F4），1-gram 倒排是第二项（F7） |
| 10 | 查询性能（历史 #37） | 查询在后台线程；Rust 侧 `ENGINE` 一把锁贯穿整次查询（`lib.rs:1551`），搜索期间 add/delete 阻塞；fetch = min(20000, 2×window)；无关键词窗口降到 600 | — | **#37 已修**。锁粒度是"设计取舍"不是 bug（p50 ms 级）；窗口上限 2000 条 + C# 复核是当前架构的硬边界 |
| 11 | 路径与编码 | 跨边界一律 UTF-8 + 显式长度；`longPathAware` 已开（`src/InputPlus/app.manifest:48`）；根表只收用户目录 + 固定盘根、不收 UNC（`Core/Qbar/QbarRoots.cs:115`）；junction/reparse 目录枚举时跳过（`QbarIndex.cs:1351-1355`） | — | **基本自洽**。遗留一条极罕见：未配对代理项的路径会被替换成 U+FFFD（F12） |

---

## 4. 新发现的问题

### F1（P0）索引没有"对照磁盘删除"的路径，幽灵条目永久化

- **现象**：删掉的文件、改名/移动走的目录、以及程序没运行时发生的任何删除，条目会一直留在索引里；搜索结果照常列出，点开报"找不到"。用户唯一的出路是手动"重建索引"。
- **证据**：全仓唯一删除入口是监控批次——`QbarIndex.cs:1985` `Delete(batch.Deleted)` → `:1591` → `ApplyAndCommitLocked` `:1661`。盘根**不挂监视**（`:1894-1916`），注释写"其余靠 6 小时校准兜底"（`:1903-1904`），但 `Calibrate` 的文档说"把已消失的条目删掉"（`:2059`）而实现只有 `ApplyUpsert`（`:2136`、`:2146`），`CalibrateFromStamps` 同样只 upsert（`:2425`）。查询侧也没有存在性过滤：`QbarProviders.MatchFiles` 直接把命中转成结果（`QbarProviders.cs:200-212`）。
- **上游**：无对应物（tantivy 只负责存检），所以这是本项目自己的账。
- **影响**：① 用户"删了文件还能搜到"——最伤信任的一类错；② 幽灵条目占满窗口（F2 会放大这一点），把真结果挤出去；③ 目录改名会一次产生整棵子树的幽灵（Windows 只对目录本身报 RENAMED_OLD/NEW，子项不报）。
- **建议**：新增 `ipidx_delete_prefix(prefix)` —— 对 `pathid`（raw 分词、小写全路径）做词条字典前缀遍历，删掉 `prefix + "\\"` 开头的全部文档；先只在"监控收到目录删除/改名"处调用（覆盖改名与整目录删除），再把校准的差集删除接上。注意：67 万条上前缀遍历是几十毫秒级，必须留在后台线程、分批 commit。
- **优先级**：P0（静默、永久、用户可见）。

### F2（P1）窗口选择退化：同分组内完全同分，先后等于"建索引时先扫到谁"

- **现象**：常见词（截图 / 报表 / 照片）命中几万条时，返回的前 2000 条不是"最像的 2000 条"，而是扫描/插入顺序里靠前的 2000 条；短名、精确名可能一次都进不了窗，C# 的 `QbarNameScore` 根本没机会看到它。
- **证据**：`TermQuery` 在 `Basic` 布局上 `term_freq()` 恒返回预置 1（上游 `src/postings/segment_postings.rs:218-229`），fieldnorms 被关掉后 `FieldNormReader::constant(...)`（上游 `src/query/term_query/term_weight.rs`）→ 同一组 Must 命中的 BM25 分是常量；`lib.rs:951-955` 的 4 倍加权只把"名字命中"和"只在目录命中"分成两档。同分时 `TopDocs::order_by_score` 的 tie-break 是 DocAddress 升序（上游 `src/collector/top_score_collector.rs:27-28`），即段内插入顺序。
- **上游**：BM25 靠 fieldnorms 区分长短文档；这里把 fieldnorms 全关了，等于把这唯一的区分信号扔掉（`lib.rs:354-356` 的"纯浪费"判断对 `name` 不成立）。
- **影响**：P1 级召回退化 —— 不是"排得不够好"，而是"根本不在候选集里"；`FetchFactor=2`（`QbarTantivyBackend.cs:102`）只能多给一倍余量，救不了 2 万条同分里的任意取舍。
- **建议**：给 `name` 单独用一份开 fieldnorms 的 `TextOptions`（`path/dir/pinyin` 维持关）。成本 1 字节/文档（67 万条 ≈ 0.7 MB），换来"短名优先"和 `QbarNameScore` 方向一致。要随 `SCHEMA_VERSION` 升级一起做（`lib.rs:45-48` 已有先例）。
- **优先级**：P1（用户可感的"明明有却搜不到"）。

### F3（P1）同一批里"既删又增"一律按删处理，文件还在却从索引里消失

- **现象**：1500 ms 去抖窗内同一路径先删后建（安装器、`git checkout`、部分编辑器的保存方式），该路径被从索引里删掉，而文件其实在盘上；要等到下一次写事件或 6 小时校准才回来。
- **证据**：`Core/Qbar/QbarIndexWatcher.cs:273` `if (deletedSeen.Contains(path)) continue;` —— 判据只有"批次里出现过删除"，没有问一句"现在还在不在"。
- **上游**：无对应物。
- **影响**：单文件级"搜不到"，持续几小时。触发条件明确、复现容易。
- **建议**：改成"删除项先问一句存在性"——`File.Exists(path) || Directory.Exists(path)` 为真就归到 upsert 并从删除表里剔除；每个删除路径多一次 stat（批次 1.5 s 一次，可忽略）。
- **优先级**：P1（用户可见，改动三行）。

### F4（P2）stored 字段有一半从来没被读回

- **证据**：`hits_to_json` 只读 `path`/`isdir`/`size`/`mtime`（`lib.rs:1469-1479`），`ipidx_stats` 只用 `isdir` 做 Count（`:1909-1914`）；而 `write_doc` 把 `pathid`/`name`/`name_raw`/`dir`/`pinyin`/`pinyin_initials` 全写进 store（`:1190-1202`），且 `ngram_options()/raw_options()` 一律 `.set_stored()`（`:368`、`:378`）。
- **影响**：`pathid` 与 `path` 等长、`name`/`name_raw` 两份、`dir` 与路径前缀等长 —— 按路径均长 80 字符、67 万条估算约 130–150 MB 纯冗余（未实测）。
- **建议**：`raw_options()` 去掉 `.set_stored()`（`pathid`/`name_raw`/`ext` 只需 INDEXED）；`name`/`dir`/`pinyin*` 换一份不 stored 的 ngram options。同样要升 schema 版本。
- **优先级**：P2（体积，不改变行为）。

### F5（P2）`depth` 与 `dirfacet` 写而不读

- **证据**：`depth` 建在 `lib.rs:402`、写在 `:1200` 与 `:2178`，但 `build_parts`（`:778-933`）与 `content_build_query`（`:2445-2551`）从不引用；`dirfacet` 建在 `:394`、写在 `:1195`，而 `run_with_facets` 只收集 `extfacet`/`typefacet`（`:1704`、`:1711`）。
- **影响**：每文档 8 字节 fast+stored，加一次 facet 编码（facets 是逐目录一个词条，词条字典会涨到"目录数"量级）。
- **建议**：两者都从 schema 删掉；`depth` 若将来要做"浅层优先"，改成查询侧从 path 现算。
- **优先级**：P2。

### F6（P2）每次 commit 都跑一次全量 Count + 整目录 walk

- **证据**：`RefreshCounters`（`QbarIndex.cs:1814-1826`）调 `TantivyApi.Stats()` → `lib.rs:1909-1916` 对 `isdir` 做一次 `Count`（67 万条 docid 全解码）+ `dir_size` 递归（`:1959-1973`）。调用点：每次 commit（`:1475`）、校准收尾（`:2089`）、`CurrentDocCount`（`:1175`）、`LoadStats`。首建按 `CommitBatchDocs = 5000`（`:53`）切，67 万条 ≈ 134 次。
- **影响**：首建多出上百次全量 Count；`files` 这个数只有状态栏文案用得上。
- **建议**：`commit:true` 时按 10 秒节流（`deleted/live_percent` 才是 `MaybeSuggestCompact` 要的），Rust 侧不动。
- **优先级**：P2。

### F7（P2，差异而非缺陷）名字索引的 1-gram 倒排是体积主项之一

- **证据**：`lib.rs:431` `NgramTokenizer::all_ngrams(1, 2)`，对 `path`/`name`/`dir`/`pinyin`/`pinyin_initials` 全部生效；正文索引刻意用 `(2,3)` 并写明"1-gram 在正文上等于给每个汉字建一条倒排"（`:2051-2053`）——同一句话对 `path` 字段同样成立。查询侧只有单字符才发 1-gram（`:569-573`）。
- **结论**：**保留**。单字查询依赖它；要减只能改成"单字走 ext/前缀 + 放宽窗口"，那是有召回代价的产品决策，不该在审计里顺手改。

### F8（P3）`arm_merge_after` 的静默期跨索引实例失效

- **证据**：`lib.rs:183-208` 睡 180 秒后锁**全局** `ENGINE`，取"当时那个"引擎装 `LogMergePolicy`，不校验是不是当初那个实例；随后还要跑最多 6 批合并。按需模式 30 分钟释放在同一进程里换实例（`QbarIndex.cs:729`）、`OpenIndexWithRecovery` 的 close+reopen（`:1159`、`:1167`）都会制造这种情形。
- **影响**：新引擎的 180 秒静默期可能被上一轮的线程提前结束，并额外跑最多 6 批合并（纯 CPU，不会坏数据）。
- **建议**：`Engine` 加一个 `seq: u64`（`ipidx_open` 里自增），`arm_merge_after(seq)` 醒来先比 `engine.seq == seq`。

### F9（P3）内容索引的日期上限注释与代码相反

- **证据**：`lib.rs:2521-2523` 注释说"上限取 60000 …… 这样不知道修改时间的文档不会因为 `date:` 过滤被无辜剔掉"；但 `UNKNOWN_DAY = 65535`（`:471`）> 60000，未知日期的文档其实**被剔除**。
- **结论**：行为本身与名字索引（`:871` 用 `UNKNOWN_DAY - 1`）和 C# 的复核口径一致，所以**只改注释**；真要让未知日期进结果，得三处一起改，不建议。

### F10（P3）`facets=false` 时仍输出一条 `fresh: 0`

- **证据**：直方图收集器受 `spec.facets` 保护（`lib.rs:1719-1728`），但 `:1755-1757` 只判 `freshday >= 0`。A/B 测（`INPUTPLUS_QBAR_NOFACETS=1`，`QbarTantivyBackend.cs:42-43`、`:105-106`）时 UI 会多拿到一条 0 计数的桶。
- **建议**：`if spec.facets && spec.freshday >= 0`。

### F11（P3）注释漂移三处（容易被后人当依据）

- `lib.rs:1041` 写"2 个写入线程 / 每线程 64 MB"，代码是 32 MB（`:1069`，`:1054` 自己已经改正）。
- `lib.rs:1043-1045` 写"合并线程不动，走上游默认 4"，`:1063-1068` 又写"4 → 2"，最终是 2。
- `lib.rs:2258` 写"2 worker / 每线程 64 MB / 1 merge"，代码是 32 MB（`:2266`）。
- 三处都只是注释错，改注释即可。

### F12（P3）三条小观察（只记录，不建议本轮动）

- 拼音检索只下推 `ext/size/files`（`lib.rs:1586-1616`），`date:`/`negext`/`negpath`/`glob` 全靠 C# 复核 —— 不是漏洞（`QbarSpecFilter` 会拦），但会多取一截候选。
- 未配对代理项的路径在 UTF-8 边界上会被替换成 U+FFFD（`lib.rs:14-16`、`:285-291`），这类文件等于永远搜不到自己。要修得让 C# 用 `new UTF8Encoding(false, true)` 并捕获异常，收益极低。
- `run_search` 返回的 `total` 是窗口条数而非命中总数（`lib.rs:1672`），好在 C# 只拿它写调试文案（`QbarTantivyBackend.cs:152`）。

---

## 5. 可直接修的 bug 清单

| # | 位置 | 根因（一句话） | 最小改法 | 风险 |
|---|---|---|---|---|
| 1 | `Core/Qbar/QbarIndexWatcher.cs:273` | "删优先"不问盘上是否还在 | 命中 `deletedSeen` 时先 `File.Exists\|Directory.Exists`，在则改判 upsert 并从删除表剔除 | 低（每删除路径一次 stat） |
| 2 | `src/ipidx/src/lib.rs:1755` | `fresh` 桶没看 `spec.facets` | 条件改成 `spec.facets && spec.freshday >= 0` | 无 |
| 3 | `src/ipidx/src/lib.rs:2521-2523` | 注释与代码相反（60000 < 65535） | 改注释：未知日期**会**被 `date:` 过滤剔除 | 无 |
| 4 | `src/ipidx/src/lib.rs:183-208`、`:1130`、`:2307` | 合并线程不认实例，跨 open 生效 | `Engine` 加 `seq`，`arm_merge_after(seq)` 醒来先比 | 低（只影响合并时机） |
| 5 | `src/ipidx/src/lib.rs:1041`、`:1043-1045`、`:2258` | 注释里的 64 MB / merge=4 与代码不符 | 改注释为 32 MB / merge=2（正文 1） | 无 |
| 6 | `Core/Qbar/QbarIndex.cs:1814-1826` | 每次 commit 都做全量 Count + 目录 walk | `commit:true` 时按 10 秒节流 | 低（计数器最多滞后 10 秒） |
| 7 | `Core/Qbar/QbarIndex.cs:2103-2147`、`:2425` | 校准只 upsert，幽灵永不回收 | 配合新增 `ipidx_delete_prefix`，每扫完一个目录做差集删除 | 中-高（新 FFI + 写放大，需自检覆盖） |
| 8 | `src/ipidx/src/lib.rs:366`、`:1190-1202` | `name` 无 fieldnorms → 窗口同分；stored 冗余 | 拆分 ngram options（`name` 开 norms、其余关；`pathid/name_raw/ext` 不 stored）+ 升 `SCHEMA_VERSION` | 中（触发全量重建，体积需实测） |

> 1–6 是"可以直接改、回归面小"的一档；7 单列一轮做（先只接目录删除事件）；8 必须跟着一次 schema 升级走。**本报告不改任何代码。**

---

## 6. 明确不要做的

1. **不要**加 `set_del_docs_ratio_before_merge(0.3)` —— `lib.rs:1078-1088` 有 22.6 GB 工作集 / 417% CPU 的真机记录，上游默认也是 1.0（`src/indexer/log_merge_policy.rs:15`）。
2. **不要**把合并线程降到 1（名字索引侧）—— `lib.rs:1046-1052` 记着"段数 100~345 来回震荡"的回退；正文索引已经是 1，够了。
3. **不要**把 `ReloadPolicy` 改回 `OnCommitWithDelay` —— `Manual` + commit 后显式 reload 是"commit 返回即可搜到"的前提（`lib.rs:1092-1098`、`:1442`）。
4. **不要**在 ngram 上恢复 `PhraseQuery` 来表达"连续子串" —— position 恒 0，必 0 命中（`src/tokenizer/ngram_tokenizer.rs:168`、`lib.rs:560-564`）。
5. **不要**为了让索引变小把 `path` 字段改成 `raw` 分词 —— `path:` 的目录片段下推会退化成全表扫（`lib.rs:385-387` 的选择是有理由的）。
6. **不要**把 `-6` 加进"清空重建"名单 —— 那是另一个进程占着索引或权限不足（`QbarIndex.cs:1137-1139`），清空等于删用户那份还能用的索引。
7. **不要**去掉 `catch_unwind` 或给 Rust 侧加 `panic = "abort"` —— panic 穿过 FFI 就是整个输入法进程消失（`lib.rs:8-12`、`:293-315`）。
