using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Text.Json;
using System.Threading;
using InputPlus.Core.Qbar.Content;
using InputPlus.Core.Qbar.Search;

namespace InputPlus.Core.Qbar;

/// <summary>
/// Qbar 的文件索引服务：进程内 tantivy 索引的**全生命周期**（建、增、查、诊断）。
///
/// 为什么是这个形状：
///   · 索引在**本进程**里。用户机器上没装任何外部程序、也不启动外部进程，
///     "有没有索引、索引了多少、什么时候建的"由我们自己说了算。
///   · 查询只读（Rust 侧 searcher 缓存复用，靠 commit 后的 reload 刷新），
///     写入只在单 writer 线程上做 —— 输入框每敲一个字都在查，不能有锁挡在查询前面。
///   · 任何入口都不许把异常抛给调用方：搜不到、索引坏了、盘被拔了，
///     都只是一次"没有结果"或一句状态提示，不能让输入法跟着崩。
///   · 索引未就绪时**明确提示，不静默换源**。旧版有一条"降级到内存快照"的路，
///     两个索引覆盖面差一个量级，静默降级会让用户以为"文件不存在"。
///
/// 写入策略：单 writer；攒够 <see cref="CommitBatchDocs"/> 条或满 <see cref="CommitIntervalMs"/>
/// 毫秒就 commit 一次。commit 失败**不许在原地重试**——那一批文档已经被 writer 取走，
/// 而且同一个 writer 在失败之后再 commit 会"成功却什么都没写进去"（见
/// <see cref="IsWriterKilledError"/> 那段现场）；正确做法是关掉、重开一个新的 writer、
/// 把没确认落盘的文档重放一遍（见 <see cref="ReopenAndReplayLocked"/>）。
/// </summary>
internal static class QbarIndex
{
    /// <summary>
    /// 落盘布局版本。布局一变就加一，老索引整体重建。
    /// 2 = 加了 extfacet / 	ypefacet 两个分面字段（F9 分面直出）；
    /// 必须与 src/ipidx/src/lib.rs 的 SCHEMA_VERSION 同值，否则
    /// state.json 会认为旧索引还能沿用，而 Rust 打开时会按新 schema 读旧段。
    /// </summary>
    internal const int SchemaVersion = 3;

    /// <summary>
    /// 文件条数上限。到了就停止枚举，索引仍然可用，只是不全。
    ///
    /// 从 80 万收到 25 万：真机上 80 万的预算意味着一次全量重建要连续烧半小时以上
    /// （实测 56% 一个核、常驻 368 MB），而用户真正会搜的文档远远不到这个数 ——
    /// 超出部分基本都是构建产物与包缓存。配合 QbarRoots.SkipDirNames 里新增的
    /// build/obj/target/.gradle 等跳过项，这个上限已经足够覆盖日常使用，
    /// 同时把重建时间和常驻内存压回可接受范围。
    /// </summary>
    internal const int MaxFiles = 250000;

    /// <summary>目录条数上限。</summary>
    internal const int MaxDirs = 200000;

    private const int CommitBatchDocs = 5000;

    /// <summary>
    /// 全量建索引时的批大小（比增量大 4 倍）。
    ///
    /// 为什么分开：增量要的是"2 秒内能看到新文件"，批小一点反应快；而全量建索引时
    /// 每次 commit 都要合并段 —— 67 万条按 5000 一批是 135 次合并，实测这一段的耗时
    /// 与 add_document 相当。批放大到 2 万之后段更大、合并次数少一个量级，
    /// 既快又压得更紧（实测建索引 23.1 s → 16 s，体积涨幅从 +9% 收到 +3%）。
    /// </summary>
    private const int BuildBatchDocs = 20000;
    /* 提交间隔 2s → 15s，并给"按时间提交"配一个最小批闸。
     *
     * 为什么：每次 commit 都要**合并段**，而合并是纯 CPU 的。原来只要索引里有流量
     * （任何目录在写文件），就每 2 秒提交一次 —— 段永远在合并，主进程常驻 1.5 个核
     * 以上，钩子回调和滚动帧定时器只能排队，用户看到的就是"整个软件都卡"。
     * 索引不是实时视图：新文件晚 15 秒能被搜到完全可以接受，CPU 被打满不可以。
     *
     * 15s → 60s（2026-12-02 真机复现）：上面这条推理对**单次** commit 成立，
     * 但漏了"段"这一层。每次 commit 都会在索引里多出一个段，而
     * `LogMergePolicy` 的 `min_num_segments` 默认是 8 —— 只要 watcher 持续有
     * 事件（全盘 C:\ + D:\ 上任何程序写文件都算），15 秒一个段，两分钟就攒够
     * 8 个段，合并线程从头到尾不停。实测常驻实例 CPU 呈周期性尖峰
     * （0% → 5.4 个核 → 0%，约 30 秒一轮），段数在 14~20 之间震荡，永远收敛不了。
     * 60 秒一个段把段的产生速率压到四分之一，合并才追得上写入。
     * 代价：新文件最晚 1 分钟可搜（原 15 秒）。拿"晚 45 秒"换"不再周期性吃 5 个核"。 */
    private const int CommitIntervalMs = 60000;

    /// <summary>按时间提交时至少要有这么多条待提交，否则继续攒（防止空转提交）。</summary>
    private const int MinDocsForTimedCommit = 200;

    /// <summary>校准周期：每 6 小时把索引与磁盘对一遍（watcher 漏掉的、休眠期间产生的）。</summary>
    private static readonly TimeSpan CalibrateInterval = TimeSpan.FromHours(6);

    /// <summary>watcher 不可用时（权限/句柄）的兜底轮询周期。</summary>
    private static readonly TimeSpan PollInterval = TimeSpan.FromSeconds(30);

    /// <summary>索引目录：&lt;数据目录&gt;\file-index-tantivy。</summary>
    internal static string IndexDir => Path.Combine(AppPaths.DataDir, "file-index-tantivy");

    /// <summary>改造前的内存快照目录（names.bin / dirs.bin）。迁移完成后删除。</summary>
    internal static string LegacyDir => Path.Combine(AppPaths.DataDir, "file-index");

    private static string StatePath => Path.Combine(IndexDir, "state.json");

    private static readonly object Gate = new();
    private static readonly object WriteGate = new();

    /// <summary>
    /// 此刻**真正活着**的索引线程数（<see cref="Worker"/> 第一行 +1，finally 里 −1）。
    ///
    /// 为什么需要它：点「重建索引」时新 worker 是"先 <see cref="OpenIndexWithRecovery"/>、
    /// 后 <c>TantivyApi.Close()</c>"，而 tantivy 同一份索引目录**只允许一个 IndexWriter**
    /// （连同一进程内都不行，抢不到锁就是 <c>IoError(Os { code: 5, PermissionDenied })</c>，
    /// 经 <c>ipidx_open</c> 变成返回码 -6）。GUI 里 writer 是**常驻**的 —— 重建与沿用两条路
    /// 最后都进 <see cref="CalibrateLoop"/>，老 worker 一直攥着 writer，只有 <see cref="Stop"/>
    /// 才关 —— 所以新 worker 那一跳必然撞锁，界面显示「索引打开失败」（现场故障 2026-12-12）。
    ///
    /// 要修就得先"等老线程真的退出 → 关掉 writer → 再开门"，而**判断老线程退干净了没有**
    /// 需要一盏现成的灯，可现有的两盏都答不了这个问题：
    /// <list type="bullet">
    /// <item><c>_started</c> 在 <see cref="CancelAndAbandonWorkerSlot"/> 里被**主动**清成 0，
    ///   它答的是"槽位有没有人占"，不是"线程还在不在跑"；</item>
    /// <item><c>_building</c> 只在扫描阶段为 1，而老 worker 恰恰是留在
    ///   <see cref="CalibrateLoop"/> 里 —— 那时候它早被清成 0 了，这正是现场的形状。</item>
    /// </list>
    /// 所以单独记一本"活体线程"的账，只由 worker 自己加减，见 <see cref="WaitLiveWorkersExit"/>。
    /// </summary>
    private static int _liveWorkers;

    private static int _started;
    private static int _building;
    private static int _starting;
    private static int _ready;

    /// <summary>
    /// 这一轮全量建索引的写入通道是否已经彻底死了（Tantivy 的 writer 线程被 kill）。
    ///
    /// 为什么需要单独一个标志：<see cref="FlushBatch"/> 只能看到"这一批失败了"，
    /// 分不出"偶发一次 IO 错误"和"writer 没了、后面每一批都必然失败"。
    ///
    /// **注意：`TantivyApi.CurrentDir` 变空不是可靠信号。** 最初就是这么写的，后来查实
    /// `AddDocsBinary` 失败只 `return -1`、并不 `Close()`，而 `CurrentDir` 只在
    /// `OpenEx` / `Close()` 里清空 —— 于是 writer 被杀之后它一直是满的，判死永不触发。
    /// 真正的判据是"连续失败批数"，见 <see cref="WriterDeadOnFailure"/>。
    ///
    /// 有了它，收尾那一处才敢做判断：**writer 死了就绝不许写 Done=true 的 state.json** ——
    /// 那会让下一次启动认为"索引已建完"从而跳过全量扫描，索引永久空着，
    /// 而状态页一路报"就绪"。0 = 正常，1 = 已死。
    ///
    /// ★ 2026-12-11 补正：这个标志**一开始是只写不读的**。收尾判定把
    /// `CurrentDir.Length == 0` 当成"通道没了"传了进去，而 `_writerDead` 立起来之后
    /// 没有任何人读它 —— 于是"writer 中途死掉、后面又被重开救活"的那一轮照样写
    /// `Done=true`。真机日志（`ip-fault-run2`）把这个现场留得很完整：
    /// `写入索引失败：… An index writer was killed.` → 后面 commit 成功把
    /// `_writeFailStreak` 清零 → 收尾只看"最后一次提交成功" → 307,200 条的盘上
    /// 只落了 127,873 条，`state.json` 却写着 `Done: true, Completed: [C:\, D:\]`。
    /// 现在它被 <see cref="RoundIncomplete"/> 直接读，这一类残缺再也过不去。
    /// </summary>
    private static int _writerDead;

    /// <summary>
    /// 本轮**枚举**了多少目录 / 文件（配额判据用）。
    ///
    /// 为什么不用 `_dirs` / `_files`：那两个是"**索引里现在有多少**"，由
    /// `RefreshCounters` 在每次 commit 后从原生 `Stats()` 刷进来。拿它和本轮
    /// 扫描本地计数相加来判配额，等于把两个不同口径的量混算 —— 结果要么配额被提前
    /// 用光（扫描中 `_dirs` 一路涨），要么凭空少掉十几万（整根重扫时 `_dirs` 是
    /// 上一轮的存量）。两种都会让枚举**静默**停在一个随机目录上，后面的子树全丢。
    /// </summary>
    private static int _roundDirs;
    private static int _roundFiles;

    /// <summary>本轮是否撞到 <see cref="MaxFiles"/> / <see cref="MaxDirs"/> 配额（撞到就说明索引不全）。</summary>
    private static int _scanCapped;

    /// <summary>
    /// 自检夹具索引开过的临时目录（2026-12-11 补）。
    ///
    /// 为什么要有这本账：<see cref="PublishForTest"/> 每次都给夹具索引开一个**新**的
    /// `%TEMP%\inputplus-qbar-idx-&lt;guid&gt;` —— 必须新，复用同一个名字会和上一轮没放干净的
    /// 句柄打架（火绒会瞬时捏住段文件，`OpenEx` 直接 PermissionDenied）。
    /// 但开完从来没人删：本机实测攒下 **2,484 个、309 MB**，全是自检留下的空壳索引。
    /// 现在开的时候记一笔，`SelfTest.Run` 收尾时统一删（见 <see cref="CleanupFixtureDirsForTest"/>）。
    /// </summary>
    private static readonly List<string> _fixtureDirs = new();

    /// <summary>夹具索引目录的固定前缀。<see cref="IsFixtureDir"/> 的唯一判据。</summary>
    internal const string FixtureDirPrefix = "inputplus-qbar-idx-";

    /// <summary>本轮最后一次写入成功的时间戳（<see cref="Environment.TickCount64"/>）。</summary>
    private static long _lastWriteOkMs;

    /// <summary>
    /// writer 判死之后，还要等这么久没写进去任何一批，才停掉扫描。
    ///
    /// 为什么不是"判死即停"：这台机器上真实现场是 **transient kill** ——
    /// 同一轮里 280 批被拒、却仍有十二万条落了盘。立刻停扫会把"能搜到十二万条"
    /// 换成"一条都没有"，而用户只是在搜文件。改成"连续 10 秒一条都没写进去"
    /// 才停：真正死透的通道照样几秒内收工，时好时坏的通道则尽量把能写的写进去
    /// （反正这一轮已经注定不写完成标记，下次启动会重扫，多写进去的都是纯收益）。
    /// </summary>
    internal const int WriterDeadGraceMs = 10_000;

    /// <summary>本轮被配额截断过没有（`--index-status` 与状态行据此说实话）。</summary>
    internal static bool ScanCapped => Volatile.Read(ref _scanCapped) == 1;

    /// <summary>
    /// 连续写失败了多少批（成功一批就清零）。<see cref="WriterDeadOnFailure"/> 的输入。
    ///
    /// 为什么用整型计数而不是布尔：单次失败是常态（杀软瞬时捏住 `.store`），
    /// 只有"批批都失败"才说明通道没了。计数让两者可区分，也让日志里能看出严重程度。
    /// </summary>
    private static int _writeFailStreak;

    /// <summary>
    /// 本轮被 writer **整批拒收**的文档数（`AddDocsBinary` 返回负数时那一批）。
    ///
    /// 为什么不能只靠 `_writeFailStreak`：它是"连续失败"计数，成功一批就清零，
    /// 用来判"通道还在不在"；而丢掉的文档**永远不会回来**。今天真机那一轮
    /// （见上一段的 127,873 / 307,200）就是同一个盲点：中途丢了三十万条，
    /// 之后通道被重开救活、计数清零，收尾只看"最后一次提交成功"，于是判定"建完了"。
    /// 现在只要这一轮丢过一条，就绝不许写完成标记。
    /// </summary>
    private static long _droppedDocs;

    /// <summary>
    /// "删除没删掉"留在索引里的条数 —— 方向与 <see cref="_droppedDocs"/> **相反**（多，不是少）。
    ///
    /// ## 为什么要单独一本账
    ///
    /// 删除失败的后果是盘上**还留着一条旧条目**：watcher 报过的删除没生效（已删的文件仍搜得到），
    /// 而 upsert 里"先删后加"的删除失败更糟 —— tantivy 是 append-only，同一路径会变成**两条文档**
    /// （搜索结果里两条一模一样的条目、`stats().docs` 虚高、索引体积一路涨）。
    ///
    /// 这两种都不是"丢条"。记进 `_droppedDocs` 会同时踩三个坑：恒等式
    /// `盘上 + 丢条 <= 计划` 被撑破、`Done` 被写成 false、下次启动整盘重扫 ——
    /// 而真正的毛病（重复条目）一条都没被说清。所以它单独记，
    /// **不参与** <see cref="RoundIncomplete"/>，只影响 `--index-status` 的"可能残留"一行。
    ///
    /// ## 为什么要重试队列（只记账等于"知道脏了但什么都不做"）
    ///
    /// 杀软 / 同步盘的占用是**瞬时**的（本机现场：`PermissionDenied` 出现在一秒内，
    /// 下一批就好了），所以删不掉的路径排进 <see cref="_retryDeletes"/>，
    /// 下一次写入前**在 add 之前**再删一遍。位置是硬要求：`delete_term` 只吃它**之前**的 add
    /// （src/ipidx/src/lib.rs 的 opstamp 语义），排到 add 之后就等于把刚写进去的一起删掉。
    /// </summary>
    private static int _staleQueued;

    /// <summary>失删队列满了之后仍删不掉的条数（不再排队的那些）。见 <see cref="RetryDeleteMax"/>。</summary>
    private static long _staleOverflow;

    /// <summary>等待重试的删除路径（去重，Windows 路径不分大小写）。只在 <see cref="WriteGate"/> 里增删。</summary>
    private static readonly HashSet<string> _retryDeletes = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// 失删队列的上限。满了之后不再排队，只把条数记进 <see cref="_staleOverflow"/> ——
    /// 队列必须有上界：删不掉如果是**系统性**的（索引目录被永久占住），
    /// 一个能有内存上限的队列比"跟着删除次数一直长"好。
    /// </summary>
    internal const int RetryDeleteMax = 4096;

    /// <summary>最后一次删除失败的原话（注入的那次也有话说，见 <see cref="SetDeleteFaultForTest"/>）。</summary>
    private static string _deleteError = "";

    /// <summary>
    /// 等待重试的**目录前缀**删除（去重，Windows 路径不分大小写）。只在 <see cref="WriteGate"/> 里增删。
    ///
    /// 为什么单独一本账，而不是塞进 <see cref="_retryDeletes"/>：那条账的重试动作是
    /// `ipidx_delete_paths`（**精确**匹配）。把一个目录前缀当路径发过去只会删掉目录自己那条记录，
    /// 子树一条不动，然后被当作"删成功"清账 —— 意图（清整棵子树）就静默丢了。
    ///
    /// 为什么不并进 <see cref="StaleLeftDocs"/> 的两个计数器：那个数字的含义是"可能残留 N 条旧条目"，
    /// 而一条前缀背后是**未知条数**（一次改名可能是几千条）。写 +1 会把"几千条残留"报成 1，
    /// 那是比不报更坏的账。所以前缀残留单独留在日志与 <c>--index-status</c> 的写故障行里，
    /// 数字上不假装精确。
    /// </summary>
    private static readonly HashSet<string> _retryPrefixes = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// 自检注入：接下来还有几次删除会被强制失败（0 = 不注入）。生产路径从不写它。
    ///
    /// 为什么要有它：这一轮修的是"删除失败 ⇒ 同一路径两条"，而**删除失败本身**在健康机器上
    /// 一次都不会发生 —— 没有注入就只能靠杀软偶然捏一下来碰，30 轮碰不到一次。
    /// 有了它，那条不变式（删不掉就不许 add）每次跑自检都被真的走一遍。
    ///
    /// 前缀删除共用同一个注入计数器：它要钉的是同一件事（删不掉时的记账与清理），
    /// 另开一个计数器只会让自检里"到底注入了几次"变成两本账。
    /// </summary>
    private static int _deleteFaultLeft;

    /// <summary>
    /// 当前"可能残留"了多少条旧条目（<see cref="_staleQueued"/> + <see cref="_staleOverflow"/>）。
    ///
    /// 两个都是 `Interlocked` 读，`--index-status` 的原生层卡死时也读得到（同 `DroppedDocs`）。
    /// **故意不并进 `DroppedDocs`**：那会让 `Done` 与退出码在这条"方向相反"的毛病上说谎。
    /// </summary>
    internal static long StaleLeftDocs
        => Volatile.Read(ref _staleQueued) + Interlocked.Read(ref _staleOverflow);

    /// <summary>
    /// 本轮"一度没算准、后来确认已经落盘"的条数（QA 2026-12-12 ③）。
    ///
    /// ## 为什么需要这本账
    ///
    /// 现场（QA 复测）：`文档总数 386,775 + 丢条 32,087 = 418,862`，而这一轮计划的
    /// 条数是 `413,847` —— 多出 **5,015**。这 5,015 条被记进了丢条，可它们其实
    /// **已经在盘上**：`ReopenAndReplayLocked` 三次重放都失败之后按"整份清单"记丢条，
    /// 而清单里有一部分早已被 `Close()` 内部那句 `writer.commit()`
    /// （src/ipidx/src/lib.rs:1144）顺手落了盘。
    ///
    /// 记账一旦重叠，用户看到的两个数字互相矛盾（"丢了 32,087 条"却又"盘上有 386,775 条"，
    /// 加起来超过文件总数），任何以它为依据的判断都不可信。所以这本账只装
    /// "**曾经可能丢、后来实测补回来了**"的条数，专门用来把口径说清
    /// （见 <see cref="ReplayedBackDocs"/> 与 `--index-status` 的"另有 M 条重放进索引"）。
    ///
    /// ★ 1.9.3：`skip` 取消之后这本账是**上界**而不是实测 —— 每次自愈都整份重放，
    /// 重放前就已经在盘上的那些也会被算进 `M`。所以状态页的文案从"已重放补回"改成
    /// "重放进索引：整份幂等重放，含重放前已在盘上的"。宁可啰嗦，也不许把上界读成"救回了这么多"。
    ///
    /// 它**不参与** <see cref="RoundIncomplete"/> / `Done=true` 的判定：那些文档确实在索引里，
    /// 拿它去抵丢条等于给"少了一截"开后门。只有在展示层面，丢条才减得掉它。
    /// </summary>
    private static long _replayedBack;

    /// <summary>
    /// 已被 writer 接收、但**没进留底清单**的 add 条数（重放预算满时那一批）。
    ///
    /// 这批文档能不能落盘取决于**下一次提交**：提交成功就随 writer 一起落盘（不该算丢），
    /// writer 被换掉就确定没了（该算丢）。所以先挂在这里，等下一步的结果再记账 ——
    /// 记早了会重复计数（提交成功时"盘上有 + 丢条也有"），记晚了会静默少记。
    /// </summary>
    private static long _provisionalAdds;

    /// <summary>
    /// 本轮**开始扫**时盘上已有多少条（可信基线，不受"这一轮提交过没有"影响）。
    ///
    /// 为什么要它：判断"重放失败那次到底有多少条真的落了盘"要拿盘上条数和基线做差，
    /// 而 `_docs` 只在**提交成功**时才刷新 —— 一个从没提交成功过的 round 里 `_docs`
    /// 是 0，"比基线多了多少"就无从算起，于是只能整份记丢条（正是 QA ③ 那 5,015 条重叠）。
    /// </summary>
    private static long _docsAtRoundStart;

    /// <summary>
    /// 连续**补开**（<see cref="EnsureOpenLocked"/> / 重开重放）失败了多少次。任何一次打开成功即清零。
    ///
    /// ## 为什么不能复用 `_commitFailStreak`
    ///
    /// QA 2026-12-12 ① 的现场：目录被永久拒写时**只有 1 次 commit 失败** —— 之后 writer 判死、
    /// 索引停在"未打开"，后续批次在 <see cref="TantivyApi.AddDocsBinary"/> 就失败，
    /// `Commit` 再也不会被调用，于是 `_commitFailStreak` 永远停在 1，那道"3 次失败才熔断"
    /// 的闸**永远不合上**。而 <see cref="EnsureOpenLocked"/> 每一批都来问一次，
    /// 2.6 秒里发了 1,377 次 `OpenEx`、写了 1,377 行日志（占 app.log 的 67%）、
    /// CPU 单核均值 135.6%。所以补开必须自己记一本账，而且口径要短
    /// （<see cref="OpenBlockMs"/> = 3 秒，不是 5 分钟）：补开是廉价的探测，
    /// 熔断是昂贵的止损，两者不该共用一个时长。
    /// </summary>
    private static int _openFailStreak;

    /// <summary>补开暂停到期时刻（TickCount64）。见 <see cref="_openFailStreak"/>。</summary>
    private static long _openBlockedUntil;

    /// <summary>"补开暂停"这句话只打一次，恢复后复位。</summary>
    private static int _openBlockedNoticed;

    /// <summary>
    /// 查询侧下一次允许尝试补开的时刻（TickCount64），**1 秒**节流。
    ///
    /// 只有查询侧用它，写侧用的是 <see cref="_openBlockedUntil"/>（<see cref="OpenBlockMs"/>）。
    /// 两者不能合并：查询是用户/诊断驱动的、每次最多打一次 `OpenEx`，而可用性要求它
    /// "拒写一结束就能读到盘上已有的条数"；写侧则会被扫描批次每秒问几百次。
    /// </summary>
    private static long _queryOpenRetryAt;

    /// <summary>
    /// 本轮**第一次**写入/提交失败的原话，整轮不清。
    ///
    /// 为什么不用 <see cref="_problem"/>：`CommitLocked` 成功时会把它清空
    /// （那是对的 —— "现在没有问题"）。于是"中途炸过、后来恢复了"的一轮里，
    /// 诊断报告会显示"无问题"，而索引其实缺了一大截。这里留一份不会被覆盖的现场。
    /// </summary>
    private static string _writeFault = "";

    /// <summary>
    /// 写入失败之后的判死规则（纯函数，`--selftest` 钉住）。
    ///
    /// ## 为什么不能只看 `CurrentDir`
    ///
    /// 最初的写法是"`TantivyApi.CurrentDir` 变空 = writer 死了"。**那条判据在真实现场不成立**：
    /// `AddDocsBinary` 失败时只是 `return -1`（见 <c>TantivyApi.cs:296-300</c>），
    /// 并不调 <c>Close()</c>；而 `CurrentDir` 只在 `OpenEx` / `Close()` 里被清空。
    /// 于是 Rust 侧 writer 线程被 kill 之后，`CurrentDir` 一直是满的 ——
    /// 判死永不触发，`ready` 不清、`Done=true` 照写，修复等于没做。
    ///
    /// ## 所以改成"连续失败"
    ///
    /// 单次失败是常态（杀软瞬时捏住 `.store`），下一批照常能写，不该判死；
    /// 而 writer 真的没了的时候**每一批都失败**，连续 <see cref="WriteFailureStreakForDead"/> 批
    /// 足以区分两者。`writerClosed`（CurrentDir 变空）作为快路径保留：
    /// 那种情况是确定死了，不必再等三批。
    /// </summary>
    internal const int WriteFailureStreakForDead = 3;

    /// <summary>连续写失败这么多批（或 writer 已被显式关闭）就判死。见上面的说明。</summary>
    internal static bool WriterDeadOnFailure(int consecutiveFailures, bool writerClosed)
        => writerClosed || consecutiveFailures >= WriteFailureStreakForDead;

    /// <summary>
    /// 连续补开失败这么多批就不再问（见 <see cref="_openFailStreak"/>）。
    /// 取 3 与 <see cref="WriteFailureStreakForDead"/> 对齐：单次 `OpenEx` 失败在这台机器上是
    /// 常态（杀软瞬时捏住 meta.json），三次连续失败才说明门确实锁上了。
    /// </summary>
    internal const int OpenFailStreakForBlock = 3;

    /// <summary>
    /// 补开暂停时长（3 秒）。**故意比 <see cref="NoteCommitFailure"/> 那 5 分钟短得多。**
    ///
    /// ## 为什么不是 QA 建议的 30 秒
    ///
    /// 30 秒会让 Phase 2 ① 的验收退回原样：6 秒拒写那一轮，重开重放的三次失败正好落在
    /// 拒写窗口里，暂停会一直挂到 30 秒之后 —— 而扫描线程自己的停扫判据是
    /// `_writerDead && 距最后写成功 > WriterDeadGraceMs(10 秒)`，它会先停，
    /// 于是"拒写一结束立刻补开、把剩下的文件接着写进去"（那一轮 386,775 条就是这么来的）
    /// 变成"永远没机会补开"。可用性倒退是 QA 上一轮就判定过的缺陷，不能为了消噪声换回来。
    ///
    /// 3 秒的依据是**次数预算**：永久拒写的一轮进程只活 11~15 秒，而
    ///   · 重开重放本身会连发 3 次 `OpenEx`（那是自愈路径，该试）；
    ///   · 之后每 3 秒只允许**一次**探测。
    /// 15 秒内合计 ≤ 3 + 5 = 8 次，落在 QA 的"≤ 10 次"之内；日志 ≤ 10 行，远低于 50 行。
    /// 而拒写一结束，最多 3 秒后就能补开成功 —— 这个延迟短于扫描线程的 10 秒停扫宽限。
    /// </summary>
    internal const int OpenBlockMs = 3_000;

    /// <summary>
    /// 现在**该不该再去试一次补开**（纯函数，`--selftest` 钉住）。QA 2026-12-12 ①。
    ///
    /// 两个"别再问"的理由，任一成立就短路：
    ///   · <paramref name="writerDead"/> 且距最后一次写成功已超过 <paramref name="graceMs"/>：
    ///     通道已经判死、而且十几秒没写进去任何一条 —— 补开也不会让这一批进去，
    ///     只会白白烧一次 `OpenEx`（492 MB 索引目录上就是一次完整的 meta 读取）。
    ///     这与 `ScanRoot` 里"writer 死了且超宽限就停扫"是同一条判据，两处必须一致，
    ///     否则会出现"扫描停了、补开还在每批问一次"的半截状态；
    ///   · <paramref name="openFailStreak"/> 到 <see cref="OpenFailStreakForBlock"/>：
    ///     门确定锁着 —— 直到有东西证明它打开了（任何一次打开成功会把这个计数清零）
    ///     之前，一次都不该再发。
    ///
    /// 宽限期内仍然要试：那次判死可能只是瞬时拒写，而"能搜到旧文档"比"省一次 OpenEx"值钱得多
    /// （QA ① 的原始症状就是索引停在未打开、`文档总数 0`）。
    /// </summary>
    /// <param name="lastWriteOkMs">本轮最后一次写成功的时间（TickCount64）；&lt;= 0 = 没有基线。</param>
    /// <param name="nowMs">当前时间（TickCount64）。</param>
    internal static bool ShouldTryReopen(bool writerDead, long lastWriteOkMs, long nowMs,
                                        int graceMs, int openFailStreak)
    {
        if (openFailStreak >= OpenFailStreakForBlock) return false;
        if (!writerDead) return true;
        /* 没有基线（这一轮一条都没写成功过）就当作"刚判死"：先试，让 GraceMs 重新起算。
         * 反过来（无基线 = 超宽限 = 不试）会让"从未成功过的通道"直接放弃补开。 */
        if (lastWriteOkMs <= 0) return true;
        long idle = nowMs > lastWriteOkMs ? nowMs - lastWriteOkMs : 0;
        return idle < graceMs;
    }

    /// <summary>
    /// add 失败之后**要不要走自愈**（纯函数，`--selftest` 钉住）。
    ///
    /// 三条判据，顺序有意义：
    ///   · 错误原话是 "index writer was killed" → 立刻换 writer。同一个 writer 之后每一批
    ///     都会被拒，等三批只是白丢两批文档；
    ///   · 连续失败到 <see cref="WriteFailureStreakForDead"/> → 先换 writer 再判，
    ///     因为真实故障多为"段文件被反复捏住"，换完往往就好了；
    ///   · 只是零星一次 `PermissionDenied` 且没到阈值 → **不自愈**。这类失败下一批通常自己就好了，
    ///     而一次自愈 = 关索引 + 重开 492 MB + 重放一整批，代价比丢掉那一批高得多。
    /// </summary>
    internal static bool ShouldHealOnAddFailure(int streak, string? error)
    {
        if (IsWriterKilledError(error)) return true;
        return streak >= WriteFailureStreakForDead;
    }


    /* ── 写入通道自愈（2026-12-12）─────────────────────────────────────
     *
     * 现场（真机日志，1.9.1）：一次 `commit` 因 PermissionDenied 失败之后，
     * 同一个 writer 再 commit 会**"成功"却什么都没写进去** —— tantivy 的 writer 线程
     * 一旦因 IO 错误 panic 就被标记为 killed，之后所有 add/commit 都被它拒收。
     *
     *   13:21:18 [WARN] 提交索引失败：commit 失败：PermissionDenied … .store
     *   13:56:24 [WARN] 增量写入失败：… An index writer was killed.
     *
     *   15:29:56 写入索引失败：… An index writer was killed.
     *   15:30:35 提交索引失败：PermissionDenied "拒绝访问。"  (.fieldnorm)
     *   15:30:47 索引写入器已判定不可用（连续 3 批失败），本轮建索引就此作废
     *
     * 那一轮只落了 127,873 条 / 应有 307,200 条（41.6%），而且后面每一批都喂给同一个
     * 死掉的 writer。1.9.0 的对照轮里 280 批被拒、却仍有 129,853 条落盘 —— 说明真实故障
     * 是**短暂**的（杀软实时扫描 / 同步盘 / 备份工具瞬时捏住段文件），换掉 writer 就能继续。
     *
     * 所以修法不是"重试同一个 writer"，而是：关掉 → 重开 → 把没落盘的那批**重放**一遍。
     * 下面三个纯函数是这条路径的判据，全部由 `--selftest --only=LogThrottle` 钉住。
     */

    /// <summary>
    /// 这条错误原话是不是"writer 线程已经被杀了"（这类错误下原地重试**必然假成功**）。
    ///
    /// 判据卡在 tantivy 的原始文案上而不是错误码：Rust 侧把 panic 包成
    /// `TantivyError::SystemError`，跨 FFI 只剩一句文本，没有可判的种类位。
    /// 大小写不敏感 —— 真机日志里同时出现过 "An index writer was killed." 与
    /// "an index writer was killed"，后者来自库内部 `format!` 的拼接路径。
    /// </summary>
    internal static bool IsWriterKilledError(string? error)
        => !string.IsNullOrEmpty(error)
           && error.Contains("index writer was killed", StringComparison.OrdinalIgnoreCase);

    /// <summary>自愈时最多换几个 writer（含第一次）。</summary>
    internal const int ReopenAttempts = 3;

    /// <summary>
    /// 第 <paramref name="attempt"/> 次重放失败之后，等多久再换下一个 writer（毫秒）。
    ///
    /// 为什么要有退避：失败几乎都是"段文件被外部**短暂**占住"（杀软扫描刚写出来的
    /// `.term` / `.idx`、同步盘、备份工具），立刻重开撞上的往往还是同一堵墙。
    /// 200 / 500 / 1200 ms 覆盖这类占用的典型时长；再长就没意义了 —— 真被长期占着时
    /// 该由熔断接手（见 <see cref="_commitBlockedUntil"/>），不是让扫描线程一路干等。
    /// 约定"最后一次之后不再等"，所以调用点只在 `attempt < ReopenAttempts` 时睡。
    ///
    /// 纯函数：自检钉住"单调递增 + 有上限 + attempt 0 / 负数不抛异常"。
    /// </summary>
    internal static int BackoffDelayMs(int attempt)
    {
        if (attempt <= 1) return 200;
        if (attempt == 2) return 500;
        return 1200;
    }

    /// <summary>
    /// 重放留底最多留多少条文档：**一个扫描批 + 一点余量**。
    ///
    /// 为什么必须有上限：留底里是"已经交给 writer、但还没确认 commit"的那部分。健康状态
    /// 下它最多只装一个批次（<see cref="BuildBatchDocs"/> = 20000，add 完立刻满足提交条件），
    /// 每次 commit 成功就清空；可是索引目录被占住、commit 连续失败时会跟着扫描一路涨 ——
    /// 2026-11-25 那次工作集冲到 5 GB，就是"失败时还继续攒、失败也不清"造成的。
    ///
    /// 为什么是"一个批 + 4000"而不是正好一个批：留底装的是一个**还没提交**的批次，
    /// 而这段窗口里 watcher / 校准的增量批次会插进来（它们各自只有几条到几百条）。
    /// 卡在 20000 上，那个批次的留底就会把增量批次挤掉 —— 明明是大好局面，
    /// 却被记成"丢条"、整轮判成没建成。多留 4000 条（实测增量批次远小于这个数）
    /// 就把这段窗口抹平了，同时把内存钉死在 24,000 条。
    ///
    /// 一个 <see cref="IndexDoc"/> 实测约 500 B（路径 ~80 字符 + 中文全拼串 + 对象头），
    /// 24,000 条约 12 MB，最坏（长中文路径 + 全拼）约 36 MB。超了就不再留底：这一批按
    /// "放弃重放"处理并如实记账（见 <see cref="RetainForReplayLocked"/>），
    /// 内存绝不跟着目录树涨。
    /// </summary>
    internal const int PendingDocsMax = BuildBatchDocs + 4_000;

    /// <summary>
    /// 再加 <paramref name="incoming"/> 条会不会超出重放缓冲预算（纯函数，自检钉住边界）。
    ///
    /// 写成 `retained &gt; Max - incoming` 而不是 `retained + incoming &gt; Max`：后者在
    /// incoming 很大时会整型溢出回绕成负数，于是"明显超了"被判成"没超" ——
    /// 这一条正好是内存防线，不能有能绕过去的输入。
    /// </summary>
    internal static bool ReplayBudgetExceeded(int retained, int incoming)
        => incoming > 0 && retained > PendingDocsMax - incoming;

    /// <summary>
    /// 重放**短收的缺口**（纯函数，自检钉住七个边界）。QA 2026-12-12 第三轮.
    ///
    /// ## 为什么需要它：`AddDocsBinary` 返回的是"接收条数"，不是"成功与否"
    ///
    /// 磁盘被持续捏住时它会短收：`0 &lt;= got &lt; docs.Count`。旧代码在
    /// <see cref="ReplayOps"/> 里只判 `<![CDATA[got < 0]]>`，短收被当成写成功，
    /// 于是 `commit` 之后走 `HealResult.Replayed` 分支 —— "自愈成功 ⇒ 一条都不丢"
    /// 这条核心承诺出现了**唯一的口子**：QA 现场两次"重放 400 条成功"，
    /// 盘上实际只多了 201 / 2 条，而那 199 / 398 条**没有任何一本账记得**。
    ///
    /// 主路（<see cref="FlushBatch"/> 的 `NotAccepted`）一直是对的，这条只是把重放路对齐。
    ///
    /// 边界：全收（0 缺口）；短收（差值）；一条都没收（等于提交数）；
    /// 没有提交（0）；ABI 异常回负值（按全丢 —— 负值不能变成"负缺口"去抵别的账）；
    /// 回多于提交数（按 0 记 —— 多记会让 `盘上 + 丢条` 越过计划条数）；非法输入不抛。
    /// </summary>
    internal static int ReplayShortfall(int submitted, int accepted)
    {
        if (submitted <= 0) return 0;
        if (accepted <= 0) return submitted;
        if (accepted >= submitted) return 0;
        return submitted - accepted;
    }

    /// <summary>
    /// 重放的**落盘缺口**（纯函数，自检钉住六个边界）。QA 2026-12-12 第四轮.
    ///
    /// ## 为什么"接收了"不等于"落盘了"
    ///
    /// 上一轮补的 <see cref="ReplayShortfall"/> 量的是 `submitted − accepted`，
    /// 它接不住真实现场，因为 `add_docs_common`（src/ipidx/src/lib.rs:1348-1376）
    /// **从不短收**：只有空路径 `continue`，其余写失败一律 `return -5`（整批失败）。
    /// 也就是说磁盘被捏住时看到的是"**全接收了、只落了一部分**" ——
    /// 缺口长在 `accepted − landed` 这一格，`submitted − accepted` 永远是 0。
    ///
    /// QA 现场（3/3 复现）：日志"重放 400 条成功"、盘上只多 201，`ReplayShortfall` 算出 0、
    /// `CountDroppedLocked` 一次没调 —— 那 199 条没有任何一本账记得。
    ///
    /// 所以"成功"必须定义成"**落盘验证过的成功**"：`Commit()` 返回 0 只是"没报错"，
    /// 数一遍盘上真多了几条才是事实（见 <see cref="ReopenAndReplayLocked"/> ③）。
    ///
    /// 边界与 <see cref="ReplayShortfall"/> 一致（同一套取舍）：
    /// 落全（0）；落一部分（差值）；一条没落（等于计划数）；
    /// 没有计划（0）；盘上多于计划（0 —— 多记会把 `盘上 + 丢条` 顶过计划条数）；
    /// 非法输入不抛也不越界。
    /// `landed` 是 `long`：<see cref="CurrentDocCount"/> 给的是 `long`，
    /// 这里收窄成 `int` 返回正好把"条数"这个量级钉在计划数上。
    /// </summary>
    internal static int ReplayLandedShort(int planned, long landed)
    {
        if (planned <= 0) return 0;
        if (landed <= 0) return planned;
        if (landed >= planned) return 0;
        return planned - (int)landed;
    }

    /// <summary>
    /// 重放成功分支**该记多少丢条**（纯函数，自检钉住 12 个边界）。QA 2026-12-12 第四轮 ④.
    ///
    /// ## 为什么这一格升级成"`Done` 的唯一信号源"
    ///
    /// 只要这里回了 &gt; 0，调用方就会走 <see cref="CountDroppedLocked"/>，
    /// 而 `RoundIncomplete` 的第一条判据就是 `droppedDocs &gt; 0` —— 于是 `Done=true`
    /// 不会被写出去，下一轮还会重扫。反过来：**这一格回 0，就再也没有第二个人去核对
    /// "重放报成功的那些是不是真落盘了"**。
    ///
    /// 所以它必须覆盖两条来源，且不双计：
    ///   · <paramref name="shortfall"/>：writer **接收**的缺口（`submitted − accepted`）；
    ///   · `landedShort`：盘上**落盘**的缺口（`planned − landed`）；
    ///   · 接收缺口是落盘缺口的子集 ⇒ 取 `max`；
    ///   · 上限 `planned`：超过提交数会让 `盘上 + 丢条 &lt;= 计划` 撑破。
    ///
    /// <paramref name="measurable"/> = false（`Stats()` 读不到、测不出落盘数）时**只记接收缺口**：
    /// 测不出还硬按"盘上一动不动"记，会凭空记出"丢了 N 条"把另一本账顶破；
    /// 而接收缺口是客观已知的，照记。
    ///
    /// 这一格**不存在**"测不出缺口却写 `Done=true`"的风险，所以不许改成"记满 `planned`"：
    /// `Stats()` 读不到 ⇒ 索引门没开 ⇒ `TantivyApi.CurrentDir.Length == 0` ⇒
    /// `RoundIncomplete` 的 `writerClosed` 那一条**已经为真**，`Done` 本来就写不出去。
    /// 反过来"记满"会重演 2026-12-12 那 5,015 条那一课：盘上可能真有文档、只是读不到，
    /// 记满就是 `盘上 + 丢条 > 计划`。这一格的语义就是"不知道"，别在记账那端把"不知道"
    /// 掰成"全丢"（第三态 <see cref="DocsIfKnown"/> 的 -1 就是为了这个）。
    ///
    /// ★ QA 第五轮（2026-12-12）：第三个参数收的是**已经算好的落盘缺口**（不是净增），
    /// 由调用方按 `ExpectedGrow` 这个下界算出来 —— 触发验证与记账因此共用同一个分母，
    /// 不可能再出现"一边放过、一边记满"。
    ///
    /// 边界：全落全收（0）；短收（接收缺口）；落盘缺口（按落盘记）；
    /// 没有计划（0）；盘上多于期望（0，绝不回负数去抵别的账）；
    /// 测不出落盘（只记接收缺口，不猜）；缺口大于计划数时截到计划数。
    /// </summary>
    internal static int ReplayBooked(int planned, int shortfall, int landedShort, bool measurable)
    {
        if (planned <= 0) return 0;
        int byReceive = shortfall > 0 ? Math.Min(shortfall, planned) : 0;
        if (!measurable) return byReceive;
        int byLanded = landedShort > 0 ? Math.Min(landedShort, planned) : 0;
        return Math.Min(planned, Math.Max(byReceive, byLanded));
    }


    /// <summary>
    /// 自愈日志该不该落一条（纯函数，自检钉住四种情形）。
    ///
    /// 为什么不能用 <see cref="CoreLog.WarnOnce"/>：它是**每进程一次**。QA 那轮 16:58:02
    /// 的第二次自愈一行日志都没有 —— 用户报"索引少了一截"时，日志里只有第一次，
    /// 会被引到错误的方向（"只坏过一次"）。
    ///
    /// 所以改成"计数变化 + 时间窗口"：计数一变就必须留痕（自愈是稀有事件，一次一行不算多）；
    /// 计数没变时按窗口周期性提醒（状态还在，用户随时能看到最新一次）。
    /// 时间回拨也要放行 —— 宁可多一条，不能因为一条回拨就把日志永久卡死
    /// （同 <see cref="CoreLog.WarnOnceDue"/> 的取舍）。
    /// </summary>
    internal static bool HealLogDue(int healCount, int loggedCount, long lastMs, long nowMs, int windowMs)
    {
        if (nowMs < lastMs) return true;
        if (healCount > loggedCount) return true;
        return nowMs - lastMs >= windowMs;
    }

    /// <summary>
    /// 这一轮全量建索引是不是**没建成**（= 绝不许写 Done=true 的 state.json）。
    ///
    /// ## 四个判据，每一个都能独立导致"没建成"
    ///
    /// · <paramref name="lastFlushOk"/> = false → 最后一批没落盘
    /// · <paramref name="writerDead"/> → writer 在本轮**任一时点**死过
    /// · <paramref name="droppedDocs"/> &gt; 0 → 本轮丢过文档（丢掉的不会回来）
    /// · 连续失败到阈值 / writer 已关闭 → 通道现在就是没了
    ///
    /// ## 为什么后两条必须单列（而不是靠"连续失败"兜住）
    ///
    /// `_writeFailStreak` 是**连续**计数，成功一批就清零 —— 这对"通道还在不在"
    /// 是对的，对"这一轮有没有丢过东西"是错的。真机现场（2026-12-11 `ip-fault-run2`）：
    ///
    /// ```text
    /// 15:29:56 [WARN] 写入索引失败：写入文档失败：… An index writer was killed.
    /// 15:30:35 [WARN] 提交索引失败：commit 失败：PermissionDenied … "拒绝访问。"
    /// 15:30:47 收尾：Flush(force:true) 成功 → 连续失败清零 → 判定"建完了"
    /// ```
    ///
    /// 结果：`Done: true, Completed: [C:\, D:\]`，盘上 127,873 条、应有 307,200 条。
    /// 收尾看到的是"最后一批成功、通道现在活着"，而这一轮实际丢了 58% 的文档。
    /// 所以"丢过"必须是**单调**的（死过就是死过、丢过就是丢过），不能只看当下的状态。
    /// </summary>
    internal static bool RoundIncomplete(bool lastFlushOk, int consecutiveFailures, bool writerClosed,
                                         bool writerDead, long droppedDocs)
        => !lastFlushOk
           || writerDead
           || droppedDocs > 0
           || WriterDeadOnFailure(consecutiveFailures, writerClosed);

    /// <summary>本轮被整批拒收的文档数（诊断用，`--index-status` 里单列一行）。</summary>
    internal static long DroppedDocs => Interlocked.Read(ref _droppedDocs);

    /// <summary>
    /// 本轮**重放成功补回**的条数（QA 2026-12-12 ③ 的口径字段）。
    ///
    /// 与 <see cref="DroppedDocs"/> 互斥：这些文档一度在 writer 里"没确认"，是靠
    /// "关掉 → 换 writer → 重放"救回来的，**从来没进过丢条账**。单列出来只为一件事：
    /// 用户看到"本轮丢条 0 条"时，也能看到"另有 5,134 条已重放补回"，
    /// 从而知道这一轮中途出过事、但没缺——而不是以为一路顺利。
    /// </summary>
    internal static long ReplayedBackDocs => Interlocked.Read(ref _replayedBack);


    /// <summary>本轮第一次写入/提交失败的原话（整轮不清；没有失败就是空串）。</summary>
    internal static string WriteFaultNote => _writeFault;

    /// <summary>最后一次自愈的摘要（`第 26 次重开+重放成功（重放 187 条）`；没自愈过就是空串）。</summary>
    internal static string LastHealText => _lastHealText;

    /// <summary>
    /// 这个状态算不算"索引**可搜**"族（<see cref="WriteFaultIsRealLoss"/> 的一半判据）。
    ///
    /// ## 为什么不能只认 <see cref="QbarPhase.Ready"/>
    ///
    /// 2026-12-13 真机现场（`--index-status` 原文，逐字）：
    ///
    /// ```text
    /// 状态: 索引已就绪（已达上限，索引不全） · 250,000 个文件、169,319 个目录
    /// 本轮自愈: 26 次 · 最后一次 第 26 次重开+重放成功（重放 187 条）
    /// 写入异常: 本轮未丢条（另有 7,284 条重放进索引…） · 首次失败：写入索引失败：…
    ///           An error occurred in a thread: 'An index writer was killed..'
    /// 文档总数: 419319
    /// ```
    ///
    /// 那一轮**一条都没丢**（`Done=true`、419,319 条、26 次自愈全部成功），
    /// 只是文件数撞了配额上限所以状态停在 `ReadyCapped`。把"可搜族"窄化成
    /// `Ready` 一个值，就会把这种完全成功的轮次重新叙述成故障 —— 用户读到的
    /// 观感是"索引有问题"，而他要做的事其实一件都没有。
    ///
    /// `Reused`（本次没重扫、沿用上次建好的索引）同理：索引能搜，只是这一轮没动它。
    /// `ReadyPartial`（本轮没建完但盘上已有内容、已恢复可搜）也归这一族 ——
    /// 那种轮次里"丢没丢条"由 <see cref="DroppedDocs"/> 说，不靠状态串说；
    /// 状态串只负责"能不能搜"。两件事分开判，才不会又出现"用叙述代替判定"的老毛病。
    /// </summary>
    internal static bool SearchablePhase(QbarPhase phase) => phase switch
    {
        QbarPhase.Ready => true,
        QbarPhase.ReadyCapped => true,
        QbarPhase.Reused => true,
        QbarPhase.ReadyPartial => true,
        _ => false,
    };

    /// <summary>
    /// 这个状态是不是"这一轮**出了结论**，而且结论是不好的"（失败族）。
    ///
    /// ## 为什么不写成"不在可搜族里就算失败"
    ///
    /// 那会把**正在干活**的那些状态一起算进去：`Building` / `Rescan` / `Rebuilding`
    /// 三条都不在可搜族里，可它们的意思是"还没跑完"，不是"坏了"。
    /// `--index-status` 正好会在建索引当中被跑（等待索引那一行就是为它准备的），
    /// 按"不可搜=失败"判，报告会在**完全正常**的建索引途中打出
    /// `写入异常: 本轮写入失败（正在建立索引）` —— 又是一个"把没事说成出事"。
    ///
    /// 所以失败族是**枚举出来的**，不靠补集推。以后谁加了新状态没想清楚归哪边，
    /// 会落在"既不是失败、也不可搜"这一档里（叙述层保持沉默，除非真的丢过条），
    /// 而不是被静默当成故障 —— 两种错法里，沉默比诬告安全。
    /// </summary>
    internal static bool FailurePhase(QbarPhase phase) => phase switch
    {
        QbarPhase.StartFailed => true,
        QbarPhase.OpenFailed => true,
        QbarPhase.ClearBlocked => true,
        QbarPhase.Interrupted => true,
        QbarPhase.Failed => true,
        QbarPhase.WriteFailed => true,
        QbarPhase.RescanFailed => true,
        _ => false,
    };

    /// <summary>
    /// 这一轮**真的亏了没有** —— 报告措辞的唯一分流判据（纯函数，`--selftest` 钉住）。
    ///
    /// ## 为什么判据是这两条，而不是"有没有发生过报错"
    ///
    /// 2026-12-13 那一轮报错 **26 次**，但每一次都被"关掉 writer → 换新的 → 整份重放"
    /// 完整救回，`DroppedDocs == 0`。把"发生过报错"当失败，等于把
    /// **一次完全成功的建索引**判成故障 —— 这正是要修的那件事。
    ///
    /// 反过来，判据也不能只看 `DroppedDocs == 0`：Phase 2 ① 的现场里 writer 死在
    /// 第一批之后，后续批次**一条都没进过 writer**，`DroppedDocs` 是 0 而索引里
    /// 只剩 6 万条（应有 30 万）—— 那种轮次停在 `Failed` / `OpenFailed`，
    /// 一条都不能算成功。所以：
    ///
    ///   · `droppedDocs &gt; 0` → 真的少了文档，账是单调的（见 <see cref="DroppedDocs"/>）；
    ///   · 状态落在失败族（见 <see cref="FailurePhase"/>）→ 这一轮没跑出好结论。
    ///
    /// **故意不看 <see cref="HealCount"/>**：自愈次数是"出过几次事"的证据，不是
    /// "亏没亏"的证据。自愈过 26 次且一条没丢，与自愈 0 次且一条没丢，
    /// 对用户是同一个结论（可以放心搜），差别只在排障时要不要看原话。
    ///
    /// **这是叙述判据，不是判定**：`Done=true` 能不能写仍然只由
    /// <see cref="RoundIncomplete"/> 决定，两边故意不共用同一套条件 ——
    /// 叙述判错了顶多让报告难看，判定判错了会让下一轮启动跳过整盘重扫。
    /// </summary>
    internal static bool WriteFaultIsRealLoss(long droppedDocs, QbarPhase phase)
        => droppedDocs > 0 || FailurePhase(phase);

    /// <summary>
    /// 这一轮该怎么**叙述**写入这件事（纯函数，输入只有计数/状态/原话，`--selftest` 钉住）。
    ///
    /// ## 为什么要有它
    ///
    /// 2026-12-13 现场那一行（逐字）：
    ///
    /// ```text
    /// 写入异常: 本轮未丢条（另有 7,284 条重放进索引：整份幂等重放，含重放前已在盘上的） · 首次失败：写入索引失败：写入文档失败：An error occurred in a thread: 'An index writer was killed..'
    /// ```
    ///
    /// 这一轮事实上**建成功了、一条都没丢**（26 次自愈、最后一次成功、419,319 条、
    /// `索引已就绪`）。可这一行的开头是"写入异常"，结尾是"失败" —— 用户只会读开头
    /// 和结尾，读到的结论是"索引出问题了"。而它真正要说的是"中途坏过 26 次，
    /// 每次都被自己救回来了，一条没丢"。
    ///
    /// 所以叙述**按结局分类**，不按"有没有发生过报错"分类：
    ///
    ///   · 结局是好的（没丢条 + 状态可搜）→ 一行"本轮自愈: N 次（已全部重放补回，
    ///     未丢条）"，**一个字都不许出现"异常"/"失败"**。用户要做的事是"什么都不用做"，
    ///     文案就不该让他去查杀软。
    ///   · 结局是坏的（丢过条 / 状态不可搜）→ 保留"异常"叙述，且**丢条数写在最前面**。
    ///     2026-12-11 那次 58% 文档静默丢失的教训是"真故障被藏起来"，
    ///     这条分支绝不许因为上一条而变温柔。
    ///
    /// ## 为什么原话不在这个函数里
    ///
    /// 失败原话本身**必然**含"失败"二字（原文就是 `写入索引失败：写入文档失败：…`）。
    /// 把它拼进"结局是好的"那一行，等于把刚分好的类又糊回去 —— 自检里那条
    /// "自愈且未丢条的行不许含失败"就永远过不去。所以这里只出**结论**，
    /// 原话由调用方（`--index-status` / 设置页）单独一行/单独提示呈现，
    /// 排障信息一条不少，结论行干干净净。
    ///
    /// 返回空串 = 什么都不用说（既没报错、也没自愈、也没丢条）：健康轮次的报告
    /// 不该多出一行"什么都没发生"。
    /// </summary>
    /// <param name="droppedDocs">本轮丢条数（<see cref="DroppedDocs"/>，单调）。</param>
    /// <param name="replayedBack">本轮重放补回条数（<see cref="ReplayedBackDocs"/>，是上界）。</param>
    /// <param name="healCount">本轮自愈成功次数（<see cref="HealCount"/>）。</param>
    /// <param name="phase">当前状态（<see cref="CurrentPhase"/>）。</param>
    /// <param name="writeFault">本轮第一次报错的原话（<see cref="WriteFaultNote"/>，整轮不清）。</param>
    /// <param name="lastHeal">最后一次自愈的摘要（<see cref="LastHealText"/>；纯展示，可省）。</param>
    internal static string DescribeWriteFault(long droppedDocs, long replayedBack, int healCount,
                                             QbarPhase phase, string writeFault,
                                             string lastHeal = "")
    {
        writeFault ??= "";
        lastHeal ??= "";
        bool lost = droppedDocs > 0;
        bool badEnd = lost || FailurePhase(phase);
        bool hasFault = writeFault.Length > 0;

        /* 什么都没发生过：健康轮次、以及"正在建、还没结论"的轮次都不许多一行。
         * `replayedBack` 也进这个判据：理论上它一定伴随 `healCount > 0`，但万一某条
         * 记账路径只加了补回、没加自愈次数，"有 7,284 条被重放"这件事不能被吞掉。 */
        if (!badEnd && healCount <= 0 && !hasFault && replayedBack <= 0) return "";

        if (!badEnd)
        {
            /* ── 结局是好的 ────────────────────────────────────────────────
             * 只用"自愈/恢复/未丢条"这类词。**不许**出现"异常"/"失败"
             * （`--selftest` 的 `TestQbarWriteFaultNarrative` 逐字钉住）。 */
            string good = healCount > 0
                ? "本轮自愈: " + healCount + " 次（已全部重放补回，未丢条）"
                : "本轮自愈: 写入报过一次错，已自行恢复（未丢条）";
            if (healCount > 0 && lastHeal.Length > 0) good += " · 最后一次 " + lastHeal;
            if (replayedBack > 0)
            {
                /* ★ 1.9.3 的口径：整份幂等重放，重放前已经在盘上的也会被算进这个数，
                 * 所以它是**上界**而不是"救回了这么多"。宁可啰嗦，也不许把上界读成实测。 */
                good += " · 另有 " + replayedBack.ToString("N0")
                        + " 条已重放进索引（整份幂等重放，含重放前已在盘上的）";
            }
            if (hasFault) good += " · 首次报错原话已留档（仅供排查，不影响本轮结论）";
            return good;
        }

        /* ── 结局是坏的 ────────────────────────────────────────────────────
         * 保留"异常"叙述，并且**丢条数写在最前面**：这一行要能在报告里第一眼看见，
         * 而不是被埋在"整份幂等重放"那段解释后面（2026-12-11 的 58% 静默丢失
         * 就是被"最后一次提交成功"这类温和措辞藏掉的）。 */
        string bad = lost
            ? "写入异常: 本轮丢条 " + droppedDocs.ToString("N0") + " 条（写入通道失败过，这部分补不回来）"
            : "写入异常: 本轮写入失败（" + StatusZh(phase) + "），本轮未丢条";
        if (!lost && !SearchablePhase(phase) && !hasFault)
            bad += " · 索引现在不可搜，下面的条数是盘上残留的那一份";
        if (healCount > 0) bad += " · 中途自愈 " + healCount + " 次（换 writer + 整份重放）";
        if (replayedBack > 0)
            bad += " · 重放进索引 " + replayedBack.ToString("N0") + " 条（含重放前已在盘上的）";
        if (lost) bad += " · 丢掉的文档不会自己回来，下次启动会重扫";
        return bad;
    }

    /// <summary>记下本轮**第一次**写入/提交失败的现场（只认第一次，后面的不再覆盖）。</summary>
    private static void NoteWriteFault(string text)
    {
        if (text.Length == 0) return;
        /* 先读后写不是原子的，但这里只要求"别把第一条冲掉"：两个扫描线程可能同时进来，
         * 最坏结果是记下后进来那条而不是先来的那条，都还是**同一轮的真实失败**，
         * 不影响收尾判定（判定读的是计数与标志，不是这段文字）。加锁不值得 ——
         * 它在写入热路径上，每批都要过。 */
        if (_writeFault.Length == 0) _writeFault = text;
    }

    /// <summary>
    /// 当前占着 <c>_started</c> 槽位的那个 worker 的 generation（0 = 槽位空着）。
    ///
    /// 为什么不能只看 <c>_generation</c>：worker 收尾时要判断"槽位是不是还归我"，
    /// 而 <see cref="Stop"/> 只自增 <c>_generation</c>、**并不接手槽位** ——
    /// 那时候老 worker 仍然该把槽位放掉，否则 <see cref="EnsureAwake"/> 会永远
    /// 以为"已经有一个 worker 在跑"，索引再也唤不醒。
    ///
    /// 读与写都在 <see cref="Gate"/> 里，与 <see cref="ClaimWorkerSlot"/> 互斥，
    /// 所以"置 _started=1"与"记下 generation"之间没有窗口。
    /// </summary>
    private static int _startedGeneration;

    /* ── 按需加载 / 空闲释放（v1.7.75）───────────────────────────────
     *
     * 现场：常驻内存 500MB~1GB，用户原话"索引怎么能放内存里，需要的时候再出来"。
     * 事实是两个 tantivy writer 的写缓冲（每进程 128MB）+ 两份索引的 mmap 页面
     * 全都常驻。用户不是一直在搜文件 —— 那就不该为此常驻。
     *
     * 现在：启动只"上膛"，第一次搜索才打开索引；连续 _idleSleepMs 没有查询就关掉
     * （Stop() 会取消 worker、停 watcher、TantivyApi.Close() 释放 writer 与映射）。
     * 代价是空闲后第一次搜索要等一次"打开 + 目录快照 diff"（通常几百毫秒，
     * 实测过冷打开 311MB 索引 ~100ms），换回来的是空闲时几乎不占内存。
     *
     * 关掉这套行为：环境变量 CLP_INDEX_EAGER=1（排查/对照用，回到旧行为）。 */
    private static int _lazy;
    private static int _awake;
    private static int _skipBootDelay;
    private static int _idleTimerStarted;
    private static System.Threading.Timer? _idleTimer;
    private static long _lastUseTicks;
    private static long _armedTicks;
    private static readonly int IdleSleepMs =
        int.TryParse(Environment.GetEnvironmentVariable("CLP_INDEX_IDLE_SEC"), out int idleSec) && idleSec > 0
            ? idleSec * 1000
            : 30 * 60 * 1000;                 // 默认 30 分钟没有查询就释放

    /* 为什么是 30 分钟、而不是"越短越省内存"（2026-12-03 复核上游后确定）：
     *
     * ipidx 的 `arm_merge_after`（src/ipidx/src/lib.rs:179）在**每次打开索引**之后
     * 都会把合并策略装回来，并最多跑 6 批合并（MERGE_MAX_STEPS_PER_SESSION）；
     * 打开本身还要 mmap + 目录快照 diff。把空闲释放压到 5 分钟，等于让"偶尔搜一下"
     * 的用户每次搜索都重新付一次合并 —— 合并的内存不受 `memory_budget_per_thread`
     * 约束（同文件里记着一次 22.6 GB 的事故），CPU 也会占满几个核。
     *
     * 所以：**单次搜索后的那点 mmap 留在内存里更划算**，让它跟着 30 分钟窗口自然释放。
     * 真正该砍的是"开机就打开"，那件事已经由按需模式解决（见 ArmLazy）。
     * 想改这个值：优先用 CLP_INDEX_IDLE_SEC 做 A/B，不要直接改默认。 */

    /// <summary>排查/对照用：CLP_INDEX_EAGER=1 → 启动就打开（旧行为）。</summary>
    private static bool EagerMode =>
        string.Equals(Environment.GetEnvironmentVariable("CLP_INDEX_EAGER"), "1", StringComparison.Ordinal);

    /// <summary>连续提交失败次数（成功一次清零）。</summary>
    private static int _commitFailStreak;

    /// <summary>熔断到期时刻（TickCount64）：这之前不再尝试写入。</summary>
    private static long _commitBlockedUntil;

    /// <summary>熔断日志只打一次，成功后再复位。</summary>
    private static int _commitBlockedNoticed;

    /// <summary>上次打"提交索引失败"警告的时刻（TickCount64）：这条按 30 秒节流。</summary>
    private static long _commitWarnAt;
    private static long _docs;
    private static long _files;
    private static long _dirs;
    private static long _builtAtTicks;
    private static long _indexBytes;
    private static int _lastCommitMs;
    private static long _enumMs;
    private static long _flushMs;
    /// <summary>造文档（拼音转换 + 路径拆分）累计耗时，单位 Stopwatch tick。</summary>
    private static long _makeDocTicks;
    private static long _scanFiles;
    private static long _scanDirs;
    private static long _buildMs;

    /* ★ NEW-01（v1.7.98）：这里以前是 `private static int _scanCancelled;`。
     * 它是**进程级**的，而"这一轮扫描被取消了"只对**一轮** Worker 有意义 ——
     * 于是被取消的上一轮 worker 的 lambda（ParallelOptions.CancellationToken 不会强杀
     * 已在跑的 lambda，它们会跑完并执行写点）可以在新一轮 ResetScanCounters() 之后
     * 把标志写成 1，新 worker 扫完整盘却在"读标志"那一行 return：
     * 不写 state.json、不挂 watcher、不置 _ready —— 正是 G-01 的原始症状。
     * 现在改成 <see cref="ScanCancelFlag"/>，每轮 Worker 各建一个（见 NewScanRound），
     * 老 lambda 手里拿的是上一轮那个对象，物理上写不到新一轮的标志。 */
    /// <summary>
    /// 文件索引的**状态机**（v1.9.10）。
    ///
    /// 和 <see cref="Content.ContentIndex.ContentPhase"/> 同一个理由：状态串原来是
    /// 二十来处各写各的中文，直接印到设置页上 —— 英文界面里那半句永远是中文。
    /// 现在状态只有一个来源（这个枚举），日志/命令行用的中文由
    /// <see cref="StatusZh"/> 派生，界面用的译文由 <see cref="StatusText"/> 从同一个枚举派生。
    ///
    /// 粒度按"用户看到的结论"分：`OpenFailed` / `ClearBlocked` / `WriteFailed`
    /// 看上去都是"没建成"，但下一句该做什么完全不同（删目录？关掉占用的程序？看日志？），
    /// 合成一个就是把可行动的信息磨掉。
    /// </summary>
    internal enum QbarPhase
    {
        /// <summary>进程刚起来，还没动过索引。</summary>
        Unknown,
        /// <summary>索引目录里没有索引（首次安装 / 被清空 / 重置过）。</summary>
        NotBuilt,
        /// <summary>自检进程：绝不扫用户的盘。</summary>
        SelfTest,
        /// <summary>诊断开关 CLP_NO_INDEX=1，整条索引链路关掉。</summary>
        Disabled,
        /// <summary>ipidx.dll 缺失/加载失败。</summary>
        Unavailable,
        /// <summary>按需模式：没有打开索引，首次搜索时再开。</summary>
        OnDemand,
        /// <summary>空闲释放，索引已关闭；下次搜索自动唤醒。</summary>
        Asleep,
        /// <summary>启动路径抛异常（兜底）。</summary>
        StartFailed,
        /// <summary>用户点了重建，正在收尾/重启 worker。</summary>
        Rebuilding,
        /// <summary>正在全量扫描建索引。</summary>
        Building,
        /// <summary>某个根目录变更过多，正在重扫它（增量维护）。</summary>
        Rescan,
        /// <summary>索引打开失败（meta 读不出来 / schema 不匹配且自愈失败）。</summary>
        OpenFailed,
        /// <summary>索引清不干净（段文件被占用），这一轮不重建；索引文件原样保留。</summary>
        ClearBlocked,
        /// <summary>本轮扫描被取消（退出/重建/关开关）。</summary>
        Interrupted,
        /// <summary>本轮建索引失败（写入通道断了 / 丢条 / 抛异常）。</summary>
        Failed,
        /// <summary>提交失败（writer 死了），索引里是上一版内容。</summary>
        WriteFailed,
        /// <summary>重扫完提交失败或丢条，索引落后一截但还能用。</summary>
        RescanFailed,
        /// <summary>索引可用。</summary>
        Ready,
        /// <summary>索引可用，但撞了配额（文件 250,000 / 目录 200,000），结果不全。</summary>
        ReadyCapped,
        /// <summary>沿用了上次建好的索引（本次没有重扫）。</summary>
        Reused,
        /// <summary>本轮没建完（被中断/失败），但盘上已有内容，索引恢复可搜。</summary>
        ReadyPartial,
    }

    /* ★ 用 int 存枚举：C# 的 volatile 不接受枚举类型，而 worker 线程写、界面线程读
     * 这件事确实需要 Volatile 的可见性保证。底层都是 int，语义完全一致。 */
    private static int _phaseCode = (int)QbarPhase.NotBuilt;

    /// <summary>状态里那句**可变的尾巴**（原因、第几个根）。中文句子由 <see cref="StatusZh"/> 拼。</summary>
    private static volatile string _statusDetail = "";

    private static volatile string _status = StatusZh(QbarPhase.NotBuilt);
    private static volatile string _problem = "";
    private static volatile string _recoveryNote = "";
    private static volatile string[] _roots = Array.Empty<string>();
    private static CancellationTokenSource? _cts;
    private static int _generation;

    /* 「这次是用户点的重建」标记（v1.7.13，见 RequestRebuild）。
     * 1 = 下一轮 Worker 必须重建、绝不许沿用旧索引。 */
    private static int _forceRebuild;

    /* 最近一次**全量**建索引跑完时对应的 generation（v1.7.13）。
     * 只有 Worker 走到"建完了"那一行才会写它 —— 「重建索引」按钮据此判断真的建完了。 */
    private static int _doneGeneration;

    private static readonly Stopwatch SinceCommit = Stopwatch.StartNew();
    private static int _pendingSinceCommit;

    /// <summary>
    /// **留底**：已经交给 writer、但还没确认 commit 的写操作，按发生顺序排。
    ///
    /// 为什么必须留：commit 一失败，writer 的内部状态就不可信了（失败之后同一个 writer
    /// 再 commit 会"成功却什么都没写进去"），唯一的出路是关掉、重开一个新的 writer、
    /// 把没落盘的部分**重放**一遍 —— 而重放要有东西可放。改造前 `FlushBatch` 在 add
    /// 成功之后就把 batch `Clear()` 掉，扫描路径**没有任何**重放的可能，
    /// 一次 commit 失败就等于这一整段文档永久缺失（1.9.1 现场：307,200 → 127,873）。
    ///
    /// 为什么存"操作"而不是只存文档：upsert 的语义是"先按路径删旧、再加新"，只重放 add
    /// 会把同一路径写成两条（tantivy 是 append-only，搜索结果里出现两个一模一样的条目）。
    /// 而 delete 又不能简单地"全部提到最前面"——`delete_term` 只吃它**之前**的 add，
    /// 顺序一乱就出现"删了又加回来"的幽灵条目。所以按发生顺序原样排。
    ///
    /// 只被持有 <see cref="WriteGate"/> 的写入路径碰；每次 commit 成功即清空，
    /// 所以健康状态下最多只装一个批次。上限与超限处理见 <see cref="PendingDocsMax"/>。
    /// </summary>
    private static readonly List<PendingWrite> _pendingOps = new();

    /// <summary>
    /// 一条"已经交给 writer、但还没确认 commit"的写操作（重放的最小单位）。
    ///
    /// 两个列表二选一：<see cref="IsDelete"/> 为真时用 <see cref="Paths"/>，
    /// 否则用 <see cref="Docs"/>。批量而不是单条，是为了重放时不必按文档粒度重排
    /// （一批删 + 一批加就是两次 FFI 调用，与原来一次写入的开销同量级）。
    /// </summary>
    private sealed class PendingWrite
    {
        internal bool IsDelete;

        /// <summary>
        /// 这一条是**按目录前缀删除**（TD-10）：删的是 <see cref="Prefixes"/> 里那些目录的
        /// 整棵子树，而不是 <see cref="Paths"/> 里那些精确路径。
        ///
        /// 为什么不用同一个列表加个标记：两者的"重试"语义完全不同 —— 精确删除重试失败只是
        /// 一条幽灵，前缀删除失败的后果是**整棵旧子树**留在索引里（正是 TD-10 那个 bug），
        /// 而且前缀绝不能被当成路径塞进 `_retryDeletes`（那条账只会按精确 `delete_term` 重发，
        /// 发了也是白发，账还会被清零）。
        /// </summary>
        internal bool IsPrefixDelete;

        /// <summary>
        /// 这一批里"没被接收"的条数（`AddDocsBinary` 短收时 &gt; 0）。
        ///
        /// 为什么要单独记：短收的尾巴**没进过 writer**。commit 一次就成时它们确定不在
        /// 索引里、也没有谁会再重放它们，必须当场补记丢条（见 CountRetainedGapsLocked）；
        /// 而如果这一批走上了重开重放并且成功，它们就真落盘了，**不许**再记。
        /// 两种情况靠这一个数区分，记账才不会多一笔或少一笔。
        /// </summary>
        internal int NotAccepted;

        internal List<IndexDoc> Docs = new();
        internal List<string> Paths = new();

        /// <summary>归一化之后的前缀（见 <see cref="NormalizePrefix"/>），只在 <see cref="IsPrefixDelete"/> 时有值。</summary>
        internal List<string> Prefixes = new();

        /// <summary>这条操作涉及多少条目 —— 预算与"丢条"记账都按这个数。</summary>
        internal int Count => IsPrefixDelete ? Prefixes.Count : (IsDelete ? Paths.Count : Docs.Count);
    }

    /// <summary>
    /// 最后一次**成功打开**过的索引目录（QA 2026-12-12 ①）。
    ///
    /// 为什么需要单独记住它：`TantivyApi.CurrentDir` 是"现在开着哪个目录"，一旦
    /// `Close()` 就清空 —— 而"索引被留在未打开状态"恰恰是我们唯一需要这个目录的时刻。
    /// 以前只能拿 <see cref="IndexDir"/> 兜底，可自检的夹具索引在
    /// `%TEMP%\inputplus-qbar-index-*` 下，拿默认目录去补开会打到另一份索引上
    /// （轻则"打开失败"，重则对着一个空目录建出新索引、让用户那份可搜的索引彻底失联）。
    /// 所以每次 `OpenEx` 成功就记一笔，补开时优先用它。
    /// </summary>
    private static volatile string _lastOpenedDir = "";

    /// <summary>
    /// 本轮自愈成功了多少次（单调，`Interlocked`）。见 <see cref="HealLogDue"/>。
    ///
    /// 为什么不用 <see cref="CoreLog.WarnOnce"/>：那是**每进程一次**。QA 那轮
    /// 16:58:02 的第二次自愈一行日志都没有 —— 用户报"索引少了一截"时，日志里只有第一次，
    /// 会把人引向"只坏过一次"的错误结论。
    /// </summary>
    private static int _healCount;

    /// <summary>上一次**落日志**时的自愈次数（和 `_healCount` 一起判"该不该再写一行"）。</summary>
    private static int _healLoggedCount;

    /// <summary>上一次落自愈日志的时刻（TickCount64）。</summary>
    private static long _healLogAtMs;

    /// <summary>最后一次自愈的摘要，形如 `第 2 次重开+重放成功（重放 5,134 条）`。</summary>
    private static volatile string _lastHealText = "";

    /// <summary>自愈日志的窗口：计数没变时按这个周期提醒（正常路径根本走不到，见 HealLogDue）。</summary>
    private static readonly int HealLogWindowMs = 30_000;

    /// <summary>
    /// "补开失败"这条日志的闸门：一次故障期只写一条，写入/提交成功后再复位。
    ///
    /// 为什么不用 <see cref="CoreLog.WarnOnce"/>：它每进程只放一条，第二次拒写窗口
    /// 就彻底静音；也不能裸 `Warn` —— 拒写窗口里每一批都会补开失败，1.9.1 实测刷了
    /// 6458 条同一句话（明文日志的 98%）。所以按"故障期"计时，成功即复位。
    /// </summary>
    private static int _reopenNoticed;

    /* 「等也没用」标记：自检进程 / CLP_NO_INDEX / 原生库缺失。
     * 界面层靠它区分"索引正在打开（等一会儿就有）"和"这条路根本不通"，
     * 免得挂一个永远不会成功重查定时器，或者让用户对着"正在打开"干等。 */
    private static int _cannotStart;

    /// <summary>索引目录里有可用索引（至少一条文件）。</summary>
    internal static bool Ready => Volatile.Read(ref _ready) == 1;

    /// <summary>索引在这个进程里**永远**不会就绪（自检 / 显式禁用 / 原生库缺失）。</summary>
    internal static bool CannotStart => Volatile.Read(ref _cannotStart) == 1;

    /// <summary>后台线程是否正在建索引。</summary>
    internal static bool Building => Volatile.Read(ref _building) == 1;

    /// <summary>
    /// 后台线程是否还在做启动前的活（打开索引、目录快照 diff、挂 watcher）。
    ///
    /// 为什么不能只看 <see cref="Building"/>：走"沿用已建好的索引"这条路时 `Building` 全程是假，
    /// 而启动早期的快照 diff 要几秒。命令行（`--index-status`）看到"没在建"就 500ms 放行，
    /// 于是它读到的是一份"还没比完"的状态、然后进程退出把后台活掐掉 —— 报告里写"索引未建立"。
    /// </summary>
    internal static bool Starting => Volatile.Read(ref _starting) == 1;

    internal static long DocCount => Interlocked.Read(ref _docs);
    internal static long FileCount => Interlocked.Read(ref _files);
    internal static long DirCount => Interlocked.Read(ref _dirs);
    internal static long IndexBytes => Interlocked.Read(ref _indexBytes);

    /// <summary>最近一次 commit 用了多少毫秒（诊断用）。</summary>
    internal static int LastCommitMs => Volatile.Read(ref _lastCommitMs);

    /// <summary>最近一次全量建索引的分段耗时（扫描/目录枚举/写索引），--index-status 用。</summary>
    internal static string BuildTimingText
    {
        get
        {
            long total = Interlocked.Read(ref _buildMs);
            if (total <= 0) return "（本次进程没有建过索引）";
            long docs = Interlocked.Read(ref _scanFiles) + Interlocked.Read(ref _scanDirs);
            double rate = docs > 0 && total > 0 ? docs * 1000.0 / total : 0;
            long makeDocMs = TicksToMs(Interlocked.Read(ref _makeDocTicks));
            long enumMs = Interlocked.Read(ref _enumMs);
            long flushMs = Interlocked.Read(ref _flushMs);
            /* 三个分段都是"各线程累计"，会超过墙钟（4 路并行扫），所以占比一律按**墙钟**算：
             * 决策规则问的是"写索引吃掉了整轮建索引的多少"，不是"占了多少 CPU"。 */
            double flushPct = total > 0 ? flushMs * 100.0 / total : 0;
            double makeDocPct = total > 0 ? makeDocMs * 100.0 / total : 0;
            return $"{total} ms（枚举 {enumMs} ms · 写索引 {flushMs} ms · 拼音 {makeDocMs} ms）"
                   + $" · {docs:N0} 条 · {rate:N0} 条/秒"
                   + $" · 占墙钟：写索引 {flushPct:0.0}% / 拼音 {makeDocPct:0.0}%";
        }
    }

    internal static string Status => _status;

    /// <summary>当前状态（枚举）。**界面一律读这个**，不要读 <see cref="Status"/>。</summary>
    internal static QbarPhase CurrentPhase => (QbarPhase)Volatile.Read(ref _phaseCode);

    /// <summary>
    /// 界面用的**已翻译**短句 —— 英文界面显示英文，中文界面显示中文原文。
    ///
    /// 只给"状态"这一句，不带诊断尾巴：尾巴里是路径和错误原文（`索引写入失败：…`），
    /// 那是 <see cref="Problem"/> 这一类**数据**，不是文案，混进译文没有意义。
    /// 设置页本来就在下一行单独显示 <see cref="Problem"/>，信息不会丢。
    /// </summary>
    internal static string StatusText => Localization.Loc.T(PhaseKey(CurrentPhase));

    /// <summary>和 <see cref="StatusText"/> 同源的**中文**原句（日志、命令行、自检诊断用）。</summary>
    internal static string PhaseKey(QbarPhase phase) => StatusZh(phase);

    /// <summary>
    /// 改状态：**唯一**的写入口（枚举 + 尾巴 + 派生的中文串，一次写完）。
    ///
    /// 分散写 `_status = "…"` 正是 v1.9.10 要治的病：漏配一次，日志和界面就说两件
    /// 不同的事，而且没有任何东西会红。
    /// </summary>
    private static void SetPhase(QbarPhase phase, string detail = "")
    {
        Volatile.Write(ref _phaseCode, (int)phase);
        _statusDetail = detail;
        _status = StatusZh(phase, detail);
    }

    /// <summary>
    /// 状态机 → 日志/命令行用的中文。<see cref="_status"/> 的唯一来源。
    ///
    /// 尾巴一律用 `" · "` 接在后面（不用中文冒号）：同一根尾巴也会被英文界面拼进
    /// 译文里，`；`/`：` 这类全角标点会让"英文界面夹中文标点"换个形式再出现。
    /// </summary>
    internal static string StatusZh(QbarPhase phase, string detail = "")
    {
        string head = base_(phase);
        return detail.Length == 0 ? head : head + " · " + detail;

        static string base_(QbarPhase p) => p switch
        {
            QbarPhase.Unknown => "未启动",
            QbarPhase.NotBuilt => "文件索引未建立",
            QbarPhase.SelfTest => "自检进程不建索引",
            QbarPhase.Disabled => "索引已禁用（CLP_NO_INDEX=1）",
            QbarPhase.Unavailable => "索引库不可用",
            QbarPhase.OnDemand => "索引按需加载（首次搜索时打开，空闲自动释放）",
            QbarPhase.Asleep => "索引已休眠（空闲释放，下次搜索自动唤醒）",
            QbarPhase.StartFailed => "索引启动失败",
            QbarPhase.Rebuilding => "正在重建索引",
            QbarPhase.Building => "正在建立索引",
            QbarPhase.Rescan => "目录变更过多，正在重扫",
            QbarPhase.OpenFailed => "索引打开失败",
            QbarPhase.ClearBlocked => "索引无法清空，本轮不重建（有文件被占用）",
            QbarPhase.Interrupted => "索引建立中断",
            QbarPhase.Failed => "索引建立失败",
            QbarPhase.WriteFailed => "索引写入失败",
            QbarPhase.RescanFailed => "索引重扫未完成",
            QbarPhase.Ready => "索引已就绪",
            QbarPhase.ReadyCapped => "索引已就绪（已达上限，索引不全）",
            QbarPhase.Reused => "沿用已建好的索引",
            QbarPhase.ReadyPartial => "本轮没建完，但索引已恢复可搜",
            _ => "未启动",
        };
    }
    internal static string Problem => _problem;

    /// <summary>本次启动有没有因为索引损坏而清空重建过（--index-status 的「问题」一行用）。</summary>
    internal static string RecoveryNote => _recoveryNote;

    /// <summary>本轮自愈成功了几次（0 = 一次都没有；诊断用）。</summary>
    internal static int HealCount => Volatile.Read(ref _healCount);

    /// <summary>
    /// 本轮自愈摘要，没有自愈过就是空串。样子：
    /// `本轮自愈: 2 次 · 最后一次 第 2 次重开+重放成功（重放 5,134 条）`。
    ///
    /// 为什么要单列一行：`问题` 那一栏只记"本轮第一次失败的原话"（诊断要它），
    /// 用户看到"写入索引失败：… writer was killed"会以为索引一直是坏的；
    /// 而事实可能是"坏过两次、两次都自己救回来了"，这两种局面的处理方式完全不同。
    /// </summary>
    internal static string HealNote
    {
        get
        {
            int count = Volatile.Read(ref _healCount);
            if (count <= 0) return "";
            string last = _lastHealText;
            return "本轮自愈: " + count + " 次" + (last.Length > 0 ? " · 最后一次 " + last : "");
        }
    }

    internal static DateTime BuiltAt
    {
        get
        {
            long ticks = Interlocked.Read(ref _builtAtTicks);
            return ticks == 0 ? DateTime.MinValue : new DateTime(ticks, DateTimeKind.Local);
        }
    }

    internal static IReadOnlyList<string> Roots => _roots;

    /// <summary>watcher 状态的一句话（--index-status 用）。</summary>
    internal static string WatcherStatus => QbarIndexWatcher.StatusText;

    // ─────────────────────────── 生命周期 ───────────────────────────

    /// <summary>
    /// 启动时调一次。幂等、非阻塞：索引已经建好就只拉起 watcher；
    /// 没建好（或根目录变了 / 上次没扫完）就在后台重建。
    /// </summary>
    internal static void Start()
    {
        try
        {
            if (!EagerMode)
            {
                /* 按需模式：Start() 的语义是"有人要用了" —— 上膛 + 唤醒。
                 * 开机那一条路径走的是 Arm()（只上膛，不开索引）。 */
                if (!Arm()) return;
                EnsureAwake("start");
                return;
            }

            if (!Arm()) return;
            StartCore();
        }
        catch (Exception ex)
        {
            CoreLog.Swallow(ex, "启动文件索引");
            SetPhase(QbarPhase.StartFailed);
            _problem = ex.Message;
        }
    }

    /// <summary>
    /// 只"上膛"：记住按需模式、起空闲检查定时器，**绝不打开索引**。
    /// 开机路径调这个；返回 false = 这台机器/这个进程根本不该建索引。
    /// </summary>
    internal static bool Arm()
    {
        /* 自检会构造大量测试数据，绝不能顺手把用户整块盘扫一遍。
         * 自检里要验真实索引时显式调 PublishForTest（它只索引给定的一棵夹具树）。 */
        if (IsSelfTestProcess())
        {
            SetPhase(QbarPhase.SelfTest);
            Volatile.Write(ref _cannotStart, 1);
            return false;
        }

        /* 诊断开关：CLP_NO_INDEX=1 时完全不碰索引（不打开、不扫、不提交）。 */
        if (Environment.GetEnvironmentVariable("CLP_NO_INDEX") == "1")
        {
            SetPhase(QbarPhase.Disabled);
            Volatile.Write(ref _cannotStart, 1);
            CoreLog.Warn("CLP_NO_INDEX=1：本次运行不建索引、不挂监视，搜索只剩非索引来源");
            return false;
        }

        if (!TantivyApi.IsAvailable)
        {
            SetPhase(QbarPhase.Unavailable);
            _problem = TantivyApi.StatusText;
            Volatile.Write(ref _cannotStart, 1);
            CoreLog.Warn("文件索引未启动：" + TantivyApi.StatusText);
            NoticeOnce("文件搜索不可用：" + TantivyApi.StatusText
                       + " · 设置 → 搜索 →「索引与后端」可查看状态");
            return false;
        }

        if (!EagerMode) ArmLazy();
        return true;
    }

    /// <summary>上膛：记下"按需模式"，起一个空闲检查定时器。绝不打开索引。</summary>
    private static void ArmLazy()
    {
        if (Interlocked.Exchange(ref _lazy, 1) == 1) return;

        _armedTicks = Environment.TickCount64;
        Interlocked.Exchange(ref _lastUseTicks, _armedTicks);
        SetPhase(QbarPhase.OnDemand);
        CoreLog.Info("文件索引：按需模式（启动不打开；空闲 "
                     + (IdleSleepMs / 60000) + " 分钟释放）");
        StartIdleTimer();

        /* 顺手打扫历史索引副本（1.09 GB 那种），只在后台做一次、只删一周没动过的。
         * 放到线程池：扫目录 + 统计大小要几十毫秒，不能占启动那几百毫秒的预算。 */
        System.Threading.Tasks.Task.Run(() =>
        {
            try { IndexHousekeeping.CleanupStaleCopies(AppPaths.DataDir); }
            catch (Exception ex) { CoreLog.Swallow(ex, "清理索引历史副本"); }
        });
    }

    private static void StartIdleTimer()
    {
        if (Interlocked.Exchange(ref _idleTimerStarted, 1) == 1) return;
        _idleTimer = new System.Threading.Timer(_ => IdleTick(), null,
            dueTime: 30_000, period: 30_000);
    }

    /// <summary>每 30 秒看一次：连续 IdleSleepMs 没有查询 → 关掉索引释放内存。</summary>
    private static void IdleTick()
    {
        try
        {
            if (Volatile.Read(ref _lazy) == 0) return;

            long last = Interlocked.Read(ref _lastUseTicks);
            if (last == 0) last = _armedTicks;
            if (Environment.TickCount64 - last < IdleSleepMs) return;

            bool open = Volatile.Read(ref _started) == 1 || Volatile.Read(ref _ready) == 1;
            if (!open) return;

            Sleep();
        }
        catch (Exception ex) { CoreLog.Swallow(ex, "索引空闲释放"); }
    }

    /// <summary>关掉索引：取消 worker、停 watcher、释放 writer 与 mmap。</summary>
    private static void Sleep()
    {
        CoreLog.Info("文件索引：空闲 "
                     + (IdleSleepMs / 60000) + " 分钟没有查询，关闭索引释放内存");
        try { Stop(); } catch (Exception ex) { CoreLog.Swallow(ex, "索引休眠"); }

        Interlocked.Exchange(ref _started, 0);
        Volatile.Write(ref _starting, 0);
        Volatile.Write(ref _ready, 0);
        Volatile.Write(ref _awake, 0);
        SetPhase(QbarPhase.Asleep);
    }

    /// <summary>
    /// 需要索引了：没打开就打开（不阻塞，后台线程干活）。
    ///
    /// 只由"真正要查/要写"的入口调用；启动路径永远不走这里。
    /// </summary>
    internal static void EnsureAwake(string reason)
    {
        try
        {
            Touch();
            if (Volatile.Read(ref _lazy) == 0)
            {
                /* 旧行为（常驻）不归唤醒管；但"索引不知怎么被留在未打开"时，
                 * 这条路上**没有别人会管它**（StartCore 只在按需模式下才被唤醒调到），
                 * 所以顺手补开一次。EnsureQueryable 只读、不看熔断、
                 * 并且会避开"worker 正在启动 / 正在跑"的时刻。 */
                if (!Ready) EnsureQueryable(reason);
                return;
            }
            if (IsSelfTestProcess()) return;
            if (Environment.GetEnvironmentVariable("CLP_NO_INDEX") == "1") return;
            if (!TantivyApi.IsAvailable) return;
            if (Ready || Starting) return;
            if (Volatile.Read(ref _started) == 1) return;        // 已经有一个 worker 在跑

            CoreLog.Info("文件索引：按需唤醒（" + reason + "）");
            Volatile.Write(ref _skipBootDelay, 1);               // 用户等着呢，别睡 15 秒
            StartCore();
        }
        catch (Exception ex) { CoreLog.Swallow(ex, "索引按需唤醒"); }
    }

    /// <summary>记一次"有人在用索引"，空闲计时从这一刻重新算。</summary>
    internal static void Touch() => Interlocked.Exchange(ref _lastUseTicks, Environment.TickCount64);

    /// <summary>等索引就绪（只在后台查询线程上调；超时就先返回空结果，下一拍再查）。</summary>
    private static void WaitReady(int timeoutMs)
    {
        long until = Environment.TickCount64 + timeoutMs;
        while (!Ready && Environment.TickCount64 < until) Thread.Sleep(15);
    }

    /// <summary>
    /// 占住 worker 槽位并分配这一轮的 generation。
    ///
    /// **记账只有这一处**：<see cref="StartCore"/> 与 <see cref="RequestRebuild"/> 都走这里，
    /// 返回值就是即将交给 <see cref="Worker"/> 的那个数 —— 调用方拿到的 generation 与
    /// Worker 写进 <c>_doneGeneration</c> 的那个数因此必然相同。
    ///
    /// 以前不是这样：<see cref="RequestRebuild"/> 自己先 <c>++_generation</c> 一次、
    /// <see cref="StartCore"/> 里又 <c>++_generation</c> 一次，于是「重建索引」按钮拿到 G+1，
    /// Worker 写下的却是 G+2，<see cref="IsRebuildDone"/> **恒假** —— 按钮永远报"还在建"，
    /// 而索引 40 秒后确实建完了。
    /// </summary>
    /// <returns>这一轮的 generation；0 = 槽位已经被别的 worker 占着，本次不起线程。</returns>
    private static int ClaimWorkerSlot()
    {
        lock (Gate)
        {
            if (Volatile.Read(ref _started) == 1) return 0;   // 已经有一个 worker 在跑

            /* ★ R2-02（v1.7.98）：换主之前必须把上一轮的 CTS **先取消**。
             *
             * 以前这里是裸的 `_cts = new CancellationTokenSource();` —— 旧 CTS 被直接覆盖丢弃，
             * 既不 Cancel 也不 Dispose。能走到这一行说明 `_started == 0`，也就是上一轮已经放掉槽位；
             * 而上一轮手里**还可能攥着这个 token**：
             *   · `ReleaseWorkerSlot`（worker 的 finally）**不碰 _cts**，所以正常收尾的 worker
             *     走的是"槽位放了、token 还活着"；
             *   · Worker 的 fire-and-forget 快照 diff（`Task.Run` + 先睡 60 秒）拿的正是这个 token。
             * 于是在旧 token 从未被取消的情况下换主，那个 Task 睡醒后
             * `!diffToken.IsCancellationRequested` 仍然为真，就会拿**旧代数**去跑
             * `CalibrateFromStamps` —— 对着新一轮的索引做 17 万目录的 diff + upsert。
             *
             * 取消是安全的：`_started == 0` 意味着上一轮已经死了，攥着旧 token 的只剩
             * 上一轮的遗留物，取消它们正是想要的。
             *
             * **故意不 Dispose**：旧 token 仍可能被在途操作持有 ——
             * `CalibrateLoop` 阻塞在 `token.WaitHandle.WaitOne(...)` 上，
             * `CalibrateFromStamps` 把 token 交给了 `Parallel.ForEach`。
             * 对在途操作 Dispose CTS 会让它们抛 ObjectDisposedException
             * （`WaitHandle` 访问 / 并行迭代），那是**新引入**的失败模式。
             * 不 Dispose 的代价只是 `WaitHandle` 那个内核句柄等到 GC 终结器才回收
             * （每次重建一个），换来的是不在热路径上制造异常 —— 这里选后者。 */
            _cts?.Cancel();
            _cts = new CancellationTokenSource();
            int generation = ++_generation;
            _startedGeneration = generation;
            Interlocked.Exchange(ref _started, 1);
            return generation;
        }
    }

    /// <summary>
    /// worker 收尾时放掉槽位 —— <see cref="Worker"/> 的 <c>finally</c> 调的就是它。
    ///
    /// 判据是"槽位是不是还归这一轮"：新 worker 接手必先经过 <see cref="ClaimWorkerSlot"/>，
    /// 它会把 <c>_startedGeneration</c> 换成自己的 generation；<see cref="Stop"/> 与
    /// <see cref="RequestRebuild"/> 则把槽位清成 0。两种情况下老 worker 都不能再动
    /// <c>_started</c> —— 否则会把刚接手的新 worker 的槽位抢掉，两个 worker 同时对
    /// 同一份索引开写。
    ///
    /// 整段在 <see cref="Gate"/> 里，与 <see cref="ClaimWorkerSlot"/> 互斥，
    /// 所以"置 _started=1"与"换 generation"之间没有可被插进来的窗口。
    /// </summary>
    private static void ReleaseWorkerSlot(int generation)
    {
        lock (Gate)
        {
            if (_startedGeneration != generation) return;   // 槽位已经换主了：不是我的，别碰
            _startedGeneration = 0;
            Interlocked.Exchange(ref _started, 0);
            /* _starting 也要一并放掉：EnsureAwake 的唤醒闸门是 `Ready || Starting`，
             * 只放 _started 的话这条闸门照样把索引卡死。 */
            Volatile.Write(ref _starting, 0);
        }
    }

    /// <summary>
    /// 在**不是** finally 的出口上把启动闸门 <c>_starting</c> 放掉 —— 但只在"没人会替我放"的时候
    /// （★ NEW-03 / v1.7.98）。
    ///
    /// 为什么需要它：<see cref="ReleaseWorkerSlot"/> 按 <c>_startedGeneration</c> 判归属，
    /// 槽位一旦**换主**（新 worker 接手）或被 <see cref="RequestRebuildCore"/> / <see cref="Stop"/>
    /// 清成 0，它就整段 return —— <c>_starting</c> 于是漏在调用方手里。
    /// <see cref="EnsureAwake"/> 的唤醒闸门是 <c>Ready || Starting</c>，<c>_starting</c> 卡在 1
    /// 就等于索引再也唤不醒，而且 <see cref="Query"/> 里每个按键都要在后台查询线程上
    /// <see cref="WaitReady"/> 白等 4.5 秒再返回空。
    ///
    /// 为什么不能无条件 <c>Volatile.Write(ref _starting, 0)</c>：槽位换主意味着**已经有新 worker
    /// 接手**，它的 <c>_starting=1</c> 会被老 worker 一把抹掉，<c>--index-status</c> 会提前放行。
    /// 所以判据是「槽位已经不属于我 **且** 还没有人接手」才清。
    ///
    /// 整段在 <see cref="Gate"/> 里，与 <see cref="ClaimWorkerSlot"/> 互斥，
    /// 所以"清 _starting"与"新 worker 接手"之间没有可被插进来的窗口。
    /// </summary>
    /// <param name="generation">调用方这一轮的 generation；0 = 调用方从没占过槽位。</param>
    private static void ReleaseStartingIfOrphaned(int generation)
    {
        lock (Gate)
        {
            if (generation > 0 && _startedGeneration == generation) return;   // 槽位还是我的 → finally 会放
            if (_startedGeneration != 0) return;                              // 有新 worker 接手 → 别碰它的
            Volatile.Write(ref _starting, 0);                                 // 没人会放 → 自己放
        }
    }

    /// <summary>真正打开索引 + 后台建/校准（旧 Start 的主体）。</summary>
    /// <returns>这一轮 worker 的 generation；0 = 本次没有起线程。</returns>
    private static int StartCore()
    {
        int generation = 0;
        try
        {
            if (Volatile.Read(ref _started) == 1) return 0;   // 便宜的早退（真正的判据在 Gate 里）

            string[] roots = QbarRoots.Compute();
            generation = ClaimWorkerSlot();
            if (generation == 0) return 0;
            _roots = roots;

            /* ★ 传**局部变量** generation，不是再读一次 Volatile.Read(ref _generation)：
             * 两次读之间可能有另一个 StartCore 插进来又自增一次，那样这个线程拿到的
             * 就不是它自己那一轮的 generation，槽位归属与记账会错位。 */
            var thread = new Thread(() => Worker(roots, generation))
            {
                IsBackground = true,
                Name = "qbar-file-index",
                Priority = ThreadPriority.BelowNormal,
            };
            thread.Start();

            /* ★ v1.7.75：正文索引**不再跟着文件名索引一起启动**。
             *
             * 它是最大的一块常驻开销（写缓冲 + 191MB mmap + 抽正文的 CPU），
             * 而用户大多数时候只按文件名搜。现在由 ContentIndex.EnsureAwake()
             * 在"真的要查正文"或用户点「重建正文索引」时才打开。 */
            return generation;
        }
        catch (Exception ex)
        {
            CoreLog.Swallow(ex, "启动文件索引");
            if (generation > 0) ReleaseWorkerSlot(generation);
            /* ★ NEW-03（v1.7.98）：generation==0 说明 QbarRoots.Compute() 抛了、这次根本没占到槽位
             * （典型现场：RequestRebuildCore 刚把老槽位清成 0，这里又起不来）。
             * 那时老 worker 走的是"被取消"出口、finally 的 ReleaseWorkerSlot 又按归属 return，
             * _starting 没人放 —— 索引从此再也唤不醒。这里无条件兜一刀（按归属判，不会抹掉别人的）。 */
            ReleaseStartingIfOrphaned(generation);
            SetPhase(QbarPhase.StartFailed);
            _problem = ex.Message;
            return 0;
        }
    }

    /// <summary>丢弃索引并重建（设置页「重建索引」按钮）。</summary>
    /// <returns>这一轮重建的 generation；调用方拿它问 <see cref="IsRebuildDone"/>。</returns>
    internal static int RequestRebuild() => RequestRebuildCore(dryRun: false);

    /// <summary>
    /// <see cref="RequestRebuild"/> 的实现。抽成带 <paramref name="dryRun"/> 的一个方法，
    /// 是为了让自检能走**同一段记账代码**（放槽位 + <see cref="ClaimWorkerSlot"/>），
    /// 而不必真删 state.json、真起一个扫全盘的 worker —— 自检不能花 40 秒满核扫盘。
    /// </summary>
    private static int RequestRebuildCore(bool dryRun)
    {
        int generation = 0;
        try
        {
            CancelAndAbandonWorkerSlot();
            /* 纯内存的这几个字段先立起来：界面要在**点下去那一拍**就看到进度条，
             * 而不是先干等（接班最多 3 秒）再变。它们没有落盘副作用，位置可挪。 */
            Interlocked.Exchange(ref _ready, 0);
            SetPhase(QbarPhase.Rebuilding);
            _problem = "";
            /* 用户点的重建 = 明确的需求：直接起 worker，不要走"按需上膛"那条路，
             * 也不要睡启动那 15 秒。 */
            Volatile.Write(ref _skipBootDelay, 1);

            /* ── 先接班，再开门（2026-12-12 现场故障）────────────────────────
             *
             * ① 撞锁的是**同一进程内的老 writer**。<see cref="Worker"/> 里的顺序是
             *    "先 <see cref="OpenIndexWithRecovery"/>（内部 index.writer_with_options）
             *    、后 <c>TantivyApi.Close()</c>"，而 tantivy 同一份索引目录只允许一个
             *    IndexWriter —— 抢不到锁返回
             *    `IoError(Os { code: 5, PermissionDenied })`，ipidx_open 于是返回 -6。
             *    Windows 上同进程内一样不行，tantivy 的错误原文就写着
             *    "in this process or in a different process"。
             *
             * ② 旧顺序注定了第一跳必撞锁：GUI 里 writer 是常驻的（重建/沿用两条路最后都进
             *    <see cref="CalibrateLoop"/>，只有 <see cref="Stop"/> 才关），所以用户点
             *    「重建索引」时**必然**已经有一个 writer 在手，新 worker 那一跳永远失败 →
             *    状态跳到 <see cref="QbarPhase.OpenFailed"/> → 界面「索引打开失败」，
             *    而进度条判据看到 OpenFailed 提前 return 放掉 _starting，条子立刻折叠。
             *
             * ③ 这里**先等老线程退出、再关 writer、最后才 StartCore 开门**，顺序与正文索引
             *    <see cref="ContentIndex.RequestRebuild"/>（2026-12-11 同型修复）一致。
             *    等待有界（3 秒）且超时也继续往下走：真卡住的老 worker 只能靠关掉 writer 让
             *    它那一跳失败退出，在这里 fail-fast 等于把用户这次点击作废。
             *    放在 SetPhase(Rebuilding) **之后**是有意的：界面在看到进度条的同时开始等待，
             *    而不是先干等 3 秒再变。
             *
             * 只有真重建才动 writer：自检走 dryRun 时不许碰真实索引（否则一条用例就能把
             * 用户那份索引的 writer 关掉）。 */
            if (!dryRun)
            {
                WaitLiveWorkersExit(3000);
                /* 一定要在 lock 里 Close()：老 worker 可能正抱着 <see cref="WriteGate"/>
                 * 提交最后一批，lock 本身就把"它还没出临界区"这段时间等掉了。 */
                lock (WriteGate) { TantivyApi.Close(); }
            }

            /* ── 删 state.json 排在"接班"之后（顺序是刻意的）──────────────────
             *
             * 必须把 state.json 一起删掉：Worker 复用旧索引的判断依据就是它
             * （Done=true 且根目录一致）。只清 _ready 不删状态文件的话，
             * "重建"会变成"再打开一次已经建好的索引"，按钮点了没反应。
             *
             * 但它**必须**排在"等老线程退出 + 关 writer"之后。删这个文件是
             * **不可回滚的副作用**，而上面那两行是唯一还可能失败的一步：
             * 以前"先删再起 worker"，一旦 worker 在第一跳就撞锁失败（-6），
             * 索引数据一条没少，却把「可沿用」这个标记弄丢了 —— 下一次冷启动
             * 只能整份清空重扫（现场 131 MB / 41 万条，见 2026-12-12 故障）。
             * 现在的顺序下，失败就失败在"什么都没动过"的状态上。 */
            if (!dryRun)
            {
                try { if (File.Exists(StatePath)) File.Delete(StatePath); }
                catch (Exception ex) { CoreLog.Swallow(ex, "删除索引状态"); }
            }

            generation = dryRun ? ClaimWorkerSlot() : StartCore();
        }
        catch (Exception ex)
        {
            CoreLog.Swallow(ex, "重建文件索引");
        }
        return generation;
    }

    /// <summary>
    /// 「点了重建」的第一步：取消在跑的 worker 并把槽位放掉（★ v1.7.98 抽成方法，
    /// 自检通过 <c>AbandonWorkerSlotForTest</c> 打的是同一段代码）。
    ///
    /// 整段在 <see cref="Gate"/> 里，与 <see cref="ClaimWorkerSlot"/> / <see cref="ReleaseWorkerSlot"/>
    /// 互斥。**故意不碰 <c>_starting</c>** —— 那盏灯归老 worker 自己按归属放
    /// （见 <see cref="ReleaseStartingIfOrphaned"/>）；在这里替它放掉会抹掉
    /// 刚接手的新 worker 的灯。
    /// </summary>
    private static void CancelAndAbandonWorkerSlot()
    {
        lock (Gate)
        {
            _cts?.Cancel();
            /* ★ 「点了重建却什么都没重建」的第二个口子（v1.7.13）：
             * 下面删 state.json 可能失败（索引目录被占用 / 杀软捏住），
             * 而 Worker 判定"能不能沿用旧索引"的依据就是这个文件 ——
             * 删不掉就等于没重建，它会把老索引重新打开、几百毫秒后置就绪，
             * 用户看到的是"点了一下，弹了句已就绪，什么都没发生"。
             * 所以再立一个一次性的强制标记：Worker 看到它就绝不走沿用那条路。 */
            Volatile.Write(ref _forceRebuild, 1);
            /* 槽位先放掉，老 worker 收到取消就会退出；它的 finally 看到槽位已经
             * 不归它（_startedGeneration 被清成 0）就不会再碰 _started。
             * 注意这里**不**再自增 _generation —— 自增只在 ClaimWorkerSlot 里发生一次，
             * 口径统一之后 RequestRebuild 的返回值才等于 Worker 写下的那个数。 */
            _startedGeneration = 0;
            Interlocked.Exchange(ref _started, 0);
        }
    }

    /// <summary>
    /// 有界等待：等**所有**活着的索引线程退出（100 ms 一次轮询 <see cref="_liveWorkers"/>，
    /// 最多 <paramref name="maxMs"/> 毫秒）。
    ///
    /// 为什么只轮询一个计数、不用 <c>Thread.Join</c>：线程句柄根本没保存 ——
    /// <see cref="StartCore"/> 里那个 <c>Thread</c> 是个 fire-and-forget 的局部变量。
    /// 而这里要等的正是"上一轮那个还留在 <see cref="CalibrateLoop"/> 里打转的线程"，
    /// 它才是攥着 writer 的那一个，没有句柄可用就只能靠计数认它。
    /// 风格照 <see cref="ContentIndex.WaitBuildingExit"/>（正文索引 2026-12-11 同型修法）。
    ///
    /// 超时**也继续往下走**：真卡住的老 worker 只能靠关掉 writer 让它下一跳失败退出；
    /// 在这里 fail-fast 等于把用户这次点击作废 —— 他要的是重建，不是一句"另一个线程还在忙"。
    /// </summary>
    /// <returns>true = 计数已经归零；false = 等到超时仍有人活着（已记日志说明）。</returns>
    private static bool WaitLiveWorkersExit(int maxMs)
    {
        int waited = 0;
        while (Interlocked.CompareExchange(ref _liveWorkers, 0, 0) > 0 && waited < maxMs)
        {
            Thread.Sleep(100);
            waited += 100;
        }
        int alive = Interlocked.CompareExchange(ref _liveWorkers, 0, 0);
        if (alive > 0)
        {
            CoreLog.Warn($"重建文件索引：等上一轮索引线程退出已超过 {maxMs}ms（仍活着 {alive} 个），"
                         + "继续下一步：关掉 writer 会让它那一跳失败退出，本轮重建照常进行");
            return false;
        }
        return true;
    }

    /// <summary>
    /// 这一轮重建建完了没有（v1.7.13）。
    ///
    /// 为什么不能用 <see cref="Ready"/> 判：`_ready` 是"索引里有文档"这个**缓存事实**，
    /// 重建过程中任何一次打开/统计都可能把它重新置 1，于是"刚点了重建"会立刻被读成
    /// "已经就绪" —— 用户看到的就是"点了一下就提示已就绪，但什么都没重建"。
    /// 这里改成按 **generation** 对账：只有 Worker 跑完一轮**全量**建索引才会写下
    /// 这个 generation，别的路径不会碰它。
    /// </summary>
    internal static bool IsRebuildDone(int generation)
        => generation > 0 && Volatile.Read(ref _doneGeneration) == generation;

    /// <summary>最近一次全量建索引完成的 generation（0 = 本次进程还没建过）。</summary>
    internal static int DoneGeneration => Volatile.Read(ref _doneGeneration);

    /// <summary>正在建索引时已经扫过多少个文件（进度用，v1.7.13）。</summary>
    internal static long ScannedFiles => Interlocked.Read(ref _scanFiles);

    /// <summary>正在建索引时已经扫过多少个目录（进度用，v1.7.13）。</summary>
    internal static long ScannedDirs => Interlocked.Read(ref _scanDirs);

    /// <summary>
    /// 这一轮重建还在跑吗（v1.7.13，「重建索引」按钮用它决定要不要继续等）。
    ///
    /// 三种"没在跑"要分开，不能一律等到超时：
    ///   ① 建完了（<see cref="IsRebuildDone"/>）；
    ///   ② 建失败了（<see cref="Problem"/> 有内容）；
    ///   ③ 请求根本没生效（既不在建、也不在准备，而且已经过了宽限）。
    /// 宽限 3 秒是给"Worker 线程刚被唤起、两个标记都还是 0"那几毫秒留的 ——
    /// 否则点下去的下一拍就会被判成"没在跑"，又变成"点了没反应"。
    /// 纯函数：自检可以直接喂时间戳，不需要真建一遍索引。
    /// </summary>
    internal static bool RebuildStillRunning(int generation, long nowTick, long requestedAtTick)
    {
        if (IsRebuildDone(generation)) return false;
        if (Problem.Length > 0) return false;
        if (Building || Starting) return true;
        return nowTick - requestedAtTick < 3000;
    }

    internal static void Stop()
    {
        try
        {
            lock (Gate)
            {
                _cts?.Cancel();
                _generation++;
                /* ★ 槽位一并放掉（v1.7.97）。
                 * 以前这里只自增 _generation，_started 一直留着 1 —— 只有走 Sleep()
                 * 那条路才会被清。直接调 Stop()（退出、异常收尾）之后 _started 永远停在 1，
                 * EnsureAwake 的 `if (_started == 1) return;` 就把索引彻底锁死，再也唤不醒。
                 * 放掉之后老 worker 的 finally 看到 _startedGeneration 不归它，也不会再碰。 */
                _startedGeneration = 0;
                Interlocked.Exchange(ref _started, 0);
                /* ★ NEW-03（v1.7.98）：_starting 也要放。
                 * 槽位被清成 0 之后，老 worker 的 finally 走 ReleaseWorkerSlot 会直接 return，
                 * _starting 于是永久停在 1 —— EnsureAwake 的 `Ready || Starting` 闸门从此命中。
                 * 这里与 _started 在同一个 Gate 临界区里一起放，没有可被插进来的窗口。 */
                Volatile.Write(ref _starting, 0);
            }
            QbarIndexWatcher.StopAll();
            /* ★ 2026-12-12：关闭 writer 会丢掉所有没提交的文档，留底清单跟着一起作废 ——
             * 留着它只会在下一次打开索引之后被当成"待重放"重新塞进去，
             * 而那些文档要么已经被重扫补上（重复），要么属于上一轮的旧目录树（幽灵）。 */
            lock (WriteGate) { TantivyApi.Close(); ForgetPendingReplayLocked(); }
        }
        catch (Exception ex) { CoreLog.Swallow(ex, "停止文件索引"); }
    }

    // ─────────────────────────── 后台建索引 ───────────────────────────

    /// <summary>
    /// 一轮全量扫描的「这一轮被取消了」标志（★ NEW-01 / v1.7.98）。
    ///
    /// 为什么必须是**每轮一个对象**而不是一个进程级 static：
    /// <c>ParallelOptions.CancellationToken</c> 只会阻止**新的**迭代启动，**不会**强杀已经在跑的
    /// lambda —— 它们会跑完，并且在跑完之后执行写点。所以"连点两次重建索引"时，上一轮被取消的
    /// worker 的 lambda 完全可能在新一轮 <see cref="ResetScanCounters"/> **之后**才落写。
    /// 标志一旦是进程级的，那个迟到的写就会污染新一轮：新 worker 扫完整盘，却在
    /// "读标志"那一行 return —— 不写 state.json、不挂 watcher、不置 <c>_ready</c>，
    /// 用户看到的就是"重建转了几分钟然后说没建起来"。
    ///
    /// 现在每轮 Worker 在 <see cref="NewScanRound"/> 里各 new 一个，lambda 与 Worker 读点
    /// 拿到的是**同一个对象引用**；上一轮的 lambda 手里是上一轮那个对象，物理上写不到新一轮。
    /// 标志因此不再需要"复位"—— 新的一轮本来就是干净的。
    /// </summary>
    internal sealed class ScanCancelFlag
    {
        private int _marked;

        /// <summary>某个根没扫完（被取消 / generation 变了）：这一轮作废。</summary>
        internal void Mark() => Volatile.Write(ref _marked, 1);

        /// <summary>这一轮是否已经作废。</summary>
        internal bool IsMarked => Volatile.Read(ref _marked) == 1;
    }

    /// <summary>
    /// 开一轮新的全量扫描：返回这一轮**独占**的取消标志。
    /// 生产路径只有 <see cref="Worker"/> 调它；自检通过 <c>NewScanRoundForTest</c> 调同一个方法。
    /// </summary>
    private static ScanCancelFlag NewScanRound() => new ScanCancelFlag();

    /// <summary>
    /// 一个根扫完之后的记账（★ NEW-01：把 lambda 里的写点提成方法，自检打的是同一段代码）。
    /// </summary>
    /// <param name="round">这一轮独占的取消标志。</param>
    /// <param name="root">刚扫完的根。</param>
    /// <param name="ok"><see cref="ScanRoot"/> 的返回值。</param>
    /// <param name="completedBag">扫完的根收进这里。</param>
    private static void RecordScanRootResult(
        ScanCancelFlag round,
        string root,
        bool ok,
        System.Collections.Concurrent.ConcurrentBag<string> completedBag)
    {
        if (ok) completedBag.Add(root);
        else round.Mark();
    }

    /// <summary>
    /// 这一轮全量扫描要不要作废（★ NEW-01：读点同样提成方法，自检打的是同一段代码）。
    /// </summary>
    /// <param name="cancelled"><c>Parallel.ForEach</c> 是否抛了 <see cref="OperationCanceledException"/>。</param>
    /// <param name="round">这一轮独占的取消标志。</param>
    private static bool IsRoundCancelled(bool cancelled, ScanCancelFlag round) => cancelled || round.IsMarked;

    /// <summary>
    /// 这一轮是不是**已经过期**（token 被取消，或者代数已经被换掉）。
    ///
    /// ★ NEW-01 补完（v1.7.98）：这一条以前在六个地方各写一遍
    /// （<c>token.IsCancellationRequested || generation != Volatile.Read(ref _generation)</c>），
    /// 而其中只有两处（循环顶、<c>MarkDirtyAndRescan</c> 排队前）判了代次 ——
    /// <c>ScanRoot</c> 里"枚举回来之后"和"逐条 entry"这两处只判 token，
    /// 于是被取消的上一轮能把批次 Flush 进**新一轮**的索引（重建后同一文件搜出两条）。
    ///
    /// 收敛成一处之后自检打的就是这段真实生产代码（不是复制的逻辑）。
    /// </summary>
    /// <param name="token">这一轮自己的取消令牌。</param>
    /// <param name="generation">这一轮自己的代数（由 <c>ClaimWorkerSlot</c> 唯一自增）。</param>
    private static bool IsRoundStale(CancellationToken token, int generation)
        => token.IsCancellationRequested || generation != Volatile.Read(ref _generation);

    /// <summary>
    /// 每轮全量重建开始时把扫描计数器清零。
    ///
    /// ★ v1.7.97 这里还要复位进程级的 <c>_scanCancelled</c>（它以前只写 1、从不写 0，
    /// 于是任何一次被取消的扫描之后**此后每一轮重建**都会在读标志那一行立刻 return）。
    /// ★ v1.7.98（NEW-01）改成 <see cref="ScanCancelFlag"/> 之后**这里不需要复位任何东西**：
    /// 新的一轮在 <see cref="NewScanRound"/> 里拿到的是一个全新对象，天然是干净的。
    /// 反过来，这里也**不能**再去碰上一轮的标志 —— 那正是跨代污染的入口。
    /// </summary>
    private static void ResetScanCounters()
    {
        Interlocked.Exchange(ref _scanFiles, 0);
        Interlocked.Exchange(ref _scanDirs, 0);
        Interlocked.Exchange(ref _enumMs, 0);
        Interlocked.Exchange(ref _flushMs, 0);
        Interlocked.Exchange(ref _makeDocTicks, 0);
    }

    private static void Worker(string[] roots, int generation)
    {
        Volatile.Write(ref _starting, 1);
        /* 活体线程账的加法点：**必须在 try 之外、第一句之后**。
         * 放进 try 里的话，before-try 那几行（含 Volatile.Write 本身）抛异常就漏了 −1，
         * 计数永久偏高，<see cref="WaitLiveWorkersExit"/> 从此每一跳都白等 3 秒。 */
        Interlocked.Increment(ref _liveWorkers);
        try
        {
            /* ★ 启动后先让 15 秒 —— **只在开机自启那一轮让**。
             *
             * 索引起来就要吃 2~6 个核 + 10MB/s 磁盘（校准 + tantivy 段合并），
             * 而钩子、托盘、首屏、Qbar 都在启动那几秒初始化 —— 撞在一起用户的第一印象
             * 就是"这软件一开就卡"（2026-12-02 现场）。晚 15 秒开始，搜索晚 15 秒可用，
             * 但这 15 秒里前台是干净的。
             *
             * v1.7.75：用户点了搜索/重建时（_skipBootDelay=1）**一秒都不等** ——
             * 他正等着结果，这时候让 15 秒等于"搜了没反应"。 */
            bool demand = Interlocked.Exchange(ref _skipBootDelay, 0) == 1;
            if (!demand)
            {
                var tokenEarly = Volatile.Read(ref _cts)?.Token ?? CancellationToken.None;
                for (int i = 0; i < 150 && !tokenEarly.IsCancellationRequested; i++) Thread.Sleep(100);
                if (tokenEarly.IsCancellationRequested)
                {
                    /* ★ NEW-03：以前这里无条件清 _starting —— 槽位已经换主时会抹掉新 worker 的。
                     * 现在按归属判（槽位还是我的就交给 finally）。 */
                    ReleaseStartingIfOrphaned(generation);
                    return;
                }
            }

            var token = Volatile.Read(ref _cts)?.Token ?? CancellationToken.None;
            IndexState? state = ReadState();
            bool stateOk = state != null
                           && state.Version == SchemaVersion
                           && SameRoots(state.Roots, roots)
                           && Directory.Exists(IndexDir);

            /* ── 判据看三样，不再只看 state.Done ────────────────────────
             *
             * 以前：`Done == true` 就沿用，`false` 就"清空重建"。问题在于 Done=true
             * **并不等于索引真的能用** —— state.json 是独立于索引目录的一个小文件，
             * 索引目录被清空 / 段文件被杀软删掉之后，它照样在那里说 Done=true，
             * 于是程序"沿用"了一份空索引：状态页写着"N 个文件"，搜索永远没结果。
             *
             * 现在多两道验证：meta 能打开（OpenEx 的返回码，它内部已经把读 meta /
             * 校验 schema / 建 writer+reader 全做完了，不用我们再解一遍 JSON）
             * + 真的有内容（docs > 0）。
             *
             * 【明确不做"续扫"】Done=false 说明上次没扫完，一律清空重建。
             * 曾经试过用 state.Completed 记"哪些根已经整棵入库"、启动时只补没扫完的根，
             * 但那条路（idempotent:true，每批先 delete_term 再 add）在"上次留下几十个段"
             * 的情况下会把工作集打到 4.7 GB 以上（隔离环境 100% 复现，第 40 秒炸开），
             * 根因在段合并那一层、还没定位。在那之前用"删掉重建"换确定性：
             * 全量重建扫完整盘只要 40 秒、峰值 537 MB，比一次不可预测的内存爆炸便宜。 */
            int rc = OpenIndexWithRecovery(IndexDir, out bool healed);
            if (rc != 0)
            {
                SetPhase(QbarPhase.OpenFailed);
                _problem = OpenFailText(rc);
                /* ★ NEW-03：同 boot delay 出口，按归属放 _starting。 */
                ReleaseStartingIfOrphaned(generation);
                return;
            }

            long docs = CurrentDocCount();
            /* 用户点了「重建索引」→ 这一轮绝不许沿用（v1.7.13）。
             * 光靠删 state.json 不够：那个文件删不掉（被占用/杀软）的时候，
             * reusable 会算成真，Worker 把老索引重新打开、几百毫秒后置就绪 ——
             * 用户点的"重建"就变成了"什么都没发生，还告诉我已就绪"。 */
            bool force = Interlocked.Exchange(ref _forceRebuild, 0) == 1;
            bool reusable = !force && stateOk && !healed && docs > 0 && state!.Done;

            /* 走到这里才是"真的用不了"：清空重建。
             * 顺序仍然必须是**先 Close 再删**——反过来（先 Open 拿到含旧段的 meta、
             * 再删文件、再 commit）会写出一份 meta 里仍引用已删除段文件的索引，
             * 下一个进程打开时直接 `FileDoesNotExist("*.term")`。748k 条那轮踩过。 */
            if (!reusable)
            {
                TantivyApi.Close();
                /* ★ 2026-12-11：清不干净就**不要**在残骸上重建。
                 * 真机实测：段文件删不掉时重建能"成功"收尾，条数只有 4,802 / 171,352，
                 * 还写 Done=true。那比直接失败更坏 —— 用户看到"索引已就绪"，
                 * 从此搜索只覆盖 3% 的文件，而且再也不会重扫。
                 * 现在这一轮就地说实话、退出，下次启动重试（持有文件的程序一走就能好）。 */
                if (!TryClearIndex())
                {
                    SetPhase(QbarPhase.ClearBlocked);
                    _problem = "清空索引目录失败：仍有段文件/ meta.json 删不掉";
                    CoreLog.WarnOnce("索引无法清空", _problem);
                    Volatile.Write(ref _starting, 0);
                    ReleaseStartingIfOrphaned(generation);
                    return;
                }
                rc = OpenIndexWithRecovery(IndexDir, out healed);
                if (rc != 0)
                {
                    SetPhase(QbarPhase.OpenFailed);
                    _problem = OpenFailText(rc);
                    Volatile.Write(ref _starting, 0);
                    return;
                }
            }

            if (reusable)
            {
                /* 上次退出时可能有一批没提交的增量、以及**程序没运行期间**发生的增删：
                 * 前者 watcher 补不了，后者更没有别人管。要跑一次目录快照 diff
                 * （只重扫 mtime/条数变过的目录一层），再挂 watcher 接住之后的实时变化。
                 *
                 * ★ v1.7.75：顺序反过来 —— **先挂 watcher + 置就绪，diff 放后台**。
                 * 按需模式下索引是刚被一次搜索唤醒的，用户正等着结果；
                 * 17 万个目录的 diff 实测要几十秒（冷缓存更久），挡在就绪前面
                 * 等于"第一次搜文件 47 秒没结果"。先就绪再 diff 的代价只是
                 * 这几十秒里"刚新增的文件"可能还没进索引，而 watcher 已经挂在
                 * 用户目录上，新增会实时补进来；离线期间漏掉的那些由后台 diff 补。 */
                StartWatchers(roots, token, generation);
                LoadStats(QbarPhase.Reused);

                var diffToken = token;
                _ = System.Threading.Tasks.Task.Run(() =>
                {
                    try
                    {
                        /* ★ v1.7.79：**先让 60 秒**再做快照 diff。
                         *
                         * 现场（12-03 10:11）：按需唤醒后 6 秒内就开始跑 17 万目录的
                         * 快照 diff + upsert，同一时刻键盘钩子漏了 37 颗物理按键 ——
                         * 用户看到的是"刚点开搜索，键鼠失灵几秒"。
                         * diff 不是紧急的事：watcher 已经挂上，新增会实时补；离线期间的
                         * 变化晚一分钟补进去没人感觉得到，但和用户的第一下输入抢资源
                         * 会直接毁掉手感。 */
                        for (int i = 0; i < 60 && !diffToken.IsCancellationRequested; i++)
                            Thread.Sleep(1000);
                        if (!diffToken.IsCancellationRequested) CalibrateFromStamps(diffToken, generation);
                    }
                    catch (OperationCanceledException) { }
                    catch (Exception ex) { CoreLog.Swallow(ex, "后台快照 diff"); }
                }, diffToken);

                CalibrateLoop(generation, token);
                return;
            }

            SetPhase(QbarPhase.Building);
            Volatile.Write(ref _building, 1);

            WriteState(new IndexState
            {
                Version = SchemaVersion,
                Done = false,
                Roots = roots,
                StartedAt = DateTime.Now,
                Generation = Guid.NewGuid().ToString("N"),
            });

            var completed = new List<string>();
            long files = 0, dirs = 0;
            bool cancelled = false;

            /* 多个根并行扫：这些根不重叠（QbarRoots 已经把包含关系折叠掉了），
             * 枚举本身是 I/O 等待，串行扫等于把 CPU 和磁盘都晾着。
             * 4 路并行在机械盘上也不会抖 —— 瓶颈是目录项数量，不是随机寻道。 */
            var completedBag = new System.Collections.Concurrent.ConcurrentBag<string>();
            ResetScanCounters();
            /* ★ NEW-01（v1.7.98）：这一轮**独占**的取消标志。
             * lambda 写点与下面的读点拿的是同一个对象；上一轮被取消的 worker 的 lambda
             * 手里是上一轮那个对象，迟到的写落不到这里。 */
            /* 新一轮开始：把"writer 已死"的标记与连续失败计数一起清掉。
             * 它们只描述**本轮**的写入通道 —— 上一轮死掉、这一轮 RequestRebuild 换了个
             * 新 writer（OpenIndexWithRecovery 会重新 OpenEx），不清就会把这一轮也判死。 */
            Interlocked.Exchange(ref _writerDead, 0);
            Interlocked.Exchange(ref _writeFailStreak, 0);
            /* 丢条计数与失败现场同样是"本轮"的账，一起清零 ——
             * 它们现在是单调量（丢过就不许写完成标记），不清就会把上一轮的账
             * 记到这一轮头上，让本该成功的一轮永远判"没建成"。 */
            Interlocked.Exchange(ref _droppedDocs, 0);
            /* ★ QA ③（2026-12-12）：口径账与待定账同样是"本轮"的账。
             * `_docsAtRoundStart` 是"重放失败那次到底落了多少"的**可信基线** ——
             * 这一轮刚把索引清空重开，所以它在这里通常就是 0；但一定要**现数一次**
             * 而不是写死 0：清不干净的残骸（段文件被占用）会让盘上留下几条旧文档，
             * 拿 0 当基线会把这几个算成"这次落盘的"，丢条就少记了。 */
            Interlocked.Exchange(ref _replayedBack, 0);
            Interlocked.Exchange(ref _provisionalAdds, 0);
            Volatile.Write(ref _docsAtRoundStart, CurrentDocCount());
            /* 补开的账也随轮清零：上一轮门锁着，不代表这一轮也锁着。 */
            Interlocked.Exchange(ref _openFailStreak, 0);
            Volatile.Write(ref _openBlockedUntil, 0);
            Volatile.Write(ref _openBlockedNoticed, 0);
            Volatile.Write(ref _queryOpenRetryAt, 0);
            _writeFault = "";
            /* ★ QA ②（2026-12-12）：自愈计数同样是"本轮"的账，随轮清零。
             * `_lastHealText` 必须一起清 —— 否则新一轮会挂着上一轮那句
             * "最后一次 第 2 次…"，而 `本轮自愈: 0 次` 又不会显示它，
             * 两个字段自相矛盾，以后谁读都得先猜哪一个是准的。
             * `_reopenNoticed` 也得复位：新一轮的第一次补开失败要能再留一条痕。 */
            Interlocked.Exchange(ref _healCount, 0);
            Interlocked.Exchange(ref _healLoggedCount, 0);
            Interlocked.Exchange(ref _healLogAtMs, 0);
            _lastHealText = "";
            Interlocked.Exchange(ref _reopenNoticed, 0);
            /* ★ 2026-12-12：留底清单是"这一轮还没落盘的那几批"，同样随轮作废 ——
             * 上一轮丢下的批次属于上一轮的目录树，重放进这一轮的索引只会变成幽灵条目
             * （这一轮会自己重扫一遍，该有的都会有）。 */
            lock (WriteGate) { ForgetPendingReplayLocked(); }
            /* 配额是"这一轮枚举了多少"，必须随轮清零 —— 不清的话第二轮一开始
             * 就已经超过上限，一个条目都不会再进索引。 */
            Interlocked.Exchange(ref _roundDirs, 0);
            Interlocked.Exchange(ref _roundFiles, 0);
            Volatile.Write(ref _scanCapped, 0);
            Volatile.Write(ref _lastWriteOkMs, Environment.TickCount64);

            ScanCancelFlag round = NewScanRound();
            DropStampSink();
            EnsureStampSink();
            var indexWatch = Stopwatch.StartNew();

            var parallelOptions = new ParallelOptions
            {
                /* 4 → 2：每个扫描线程都会被 ScanPacer 压到约 50% 占空比，
                 * 4 路并行合计就是 2 个核（实测 219%）；而枚举本来是 I/O 等待型，
                 * 2 路足够喂满磁盘。目标是把"建索引"的峰值压到 1 个核上下，
                 * 前台永远还有余量。 */
                MaxDegreeOfParallelism = Math.Min(2, Math.Max(1, roots.Length)),
                CancellationToken = token,
            };
            int done = 0;
            try
            {
                Parallel.ForEach(roots, parallelOptions, root =>
                {
                    /* 扫描线程降到 BelowNormal。
                     *
                     * 为什么必须做：索引线程和"钩子回调 / 手势 8 ms 采样 / 滚动帧定时器"
                     * 在同一个进程里抢 CPU。全量重建是纯 CPU+I/O 的连续活，按普通优先级
                     * 跑满 4 个线程时，钩子回调会被排到队尾 —— LowLevelHooksTimeout 一到
                     * 整个鼠标/键盘功能就跟着抖，用户看到的是"手势卡、菜单不灵"。
                     * 降一级之后重建只是慢一点，前台交互不再被抢。
                     * 线程池线程的优先级会被还回来，所以这里 finally 里复位。 */
                    var prio = Thread.CurrentThread.Priority;
                    try
                    {
                        Thread.CurrentThread.Priority = ThreadPriority.BelowNormal;
                        int n = Interlocked.Increment(ref done);
                        SetPhase(QbarPhase.Building, $"{n}/{roots.Length} · {root}");
                        long f = 0, d = 0;
                        bool ok = ScanRoot(root, ref f, ref d, token, generation);
                        Interlocked.Add(ref _scanFiles, f);
                        Interlocked.Add(ref _scanDirs, d);
                        RecordScanRootResult(round, root, ok, completedBag);
                    }
                    finally { Thread.CurrentThread.Priority = prio; }
                });
            }
            catch (OperationCanceledException)
            {
                cancelled = true;
            }

            if (IsRoundCancelled(cancelled, round))
            {
                /* 这一轮被取消：_started / _starting 由下面的 finally 统一放掉
                 * （以前这条出口两个都不放，索引从此再也唤不醒）。
                 * ★ NEW-03（v1.7.98）：finally 走的是 ReleaseWorkerSlot，它按
                 * _startedGeneration 判归属 —— 槽位一旦换主（或被 RequestRebuild / Stop
                 * 清成 0）就整段 return，_starting 会漏在这里。所以这条出口自己补一刀，
                 * 但必须带归属判据（见 ReleaseStartingIfOrphaned）：槽位已经有新 worker
                 * 接手时不能抹掉人家的 _starting。 */
                /* ★ 2026-12-11：writer 中途死掉也会从这条出口走（ScanRoot 见到
                 * `_writerDead` 就提前返回 false，省掉几分钟白扫）。那种情况**不是**
                 * 用户取消，状态行必须说清是写入通道断了 —— 否则用户看到的是
                 * "索引已取消"这种听上去像他自己点了取消的话。 */
                if (Volatile.Read(ref _writerDead) == 1)
                {
                    string why = _writeFault.Length > 0 ? _writeFault : _problem;
                    SetPhase(QbarPhase.Interrupted, why);
                    CoreLog.WarnOnce("索引本轮作废", _status + "（writer 已死，本轮未写入完成标记）");
                    /* 同"建立失败"那条出口：已落盘的部分仍然可搜，把 ready 按真实条数恢复。 */
                    RefreshCounters(commit: false);
                }
                Volatile.Write(ref _building, 0);
                ReleaseStartingIfOrphaned(generation);
                return;
            }

            /* ★ R2-03（v1.7.98）：记账污染的最后一道窗口。
             *
             * 上面 IsRoundCancelled 判的是"这一轮有没有根没扫完"，它**不直接判代次**。
             * 于是存在这样一个窗口：最后一个 lambda 刚返回（round 没被标记）、
             * 走到这里之前，generation 被换掉了 —— 下面却照样 Flush(force:true)、
             * 写 state.json、把 _doneGeneration 写成**过期值**。
             * IsRebuildDone(新 generation) 于是恒假：用户点了重建，索引确实建完了，
             * 按钮却一直转。
             *
             * 这是**记账污染**而非数据污染（Flush 写的是这一轮自己扫出来的批次，
             * 不含上一轮的），但症状一样难看，所以照被取消出口同样收尾。
             *
             * 判据必须显式写，不能靠"改 generation 的路径都会先 Cancel token"
             * 这条隐式约束兜底 —— CalibrateFromStamps 已经被挪进 Task.Run 过了，
             * 那正是"有人会这么改"的先例。 */
            if (IsRoundStale(token, generation))
            {
                Volatile.Write(ref _building, 0);
                ReleaseStartingIfOrphaned(generation);
                return;
            }

            foreach (string root in roots)
            {
                if (completedBag.Contains(root)) completed.Add(root);
            }
            files = Interlocked.Read(ref _scanFiles);
            dirs = Interlocked.Read(ref _scanDirs);
            indexWatch.Stop();
            Volatile.Write(ref _buildMs, indexWatch.ElapsedMilliseconds);

            /* 最后一批必须**真的提交成功**，这一轮才算建完。
             *
             * ★ 2026-12-11（真机故障注入查出）：这行的返回值以前是直接丢掉的。
             * 于是"停在最后一两万条上"的场景 —— 进程被杀、杀软正好捏住 `.store`
             * 那一秒 —— Flush 失败把 pending 原样回滚，索引少一截，而下面照样写
             * `Done=true`，下一次启动读到它就再也不补扫了。和"writer 中途死掉"
             * 是同一个结局，只是从另一扇门进去。
             *
             * 为什么只判返回值就够：CommitLocked 失败时会把这一批的条数重新加回
             * pending，所以"最终 flush 成功"等价于"这一轮 add 进去的文档全部落了盘"。 */
            bool flushed = Flush(force: true);

            /* ★ 2026-12-11：这一轮没建成 → **绝不写 Done=true 的 state.json**。
             *
             * 为什么这条比日志噪声重要得多：那次扫描一条都没落进索引，可 state.json
             * 一旦写上 `Done=true` + 根目录列表，下一次启动读到它就会认为"这棵子树已经
             * 建完了"，**直接跳过全量扫描**。索引从此永久空着，而 `--index-status`
             * 一路上报"索引已就绪" —— 用户唯一的自救办法是手动点「重建索引」。
             *
             * 同理不写目录快照（WriteDirStamps）：快照是"这些目录已经比对过"的依据，
             * 留着它下一次启动的 mtime diff 也不会补扫。
             *
             * 停在"这一轮作废"的出口上：writer 已死时 ready 已在 FlushBatch 里清 0；
             * 只是最后一批没落盘时**不动 ready** —— 旧索引仍然可搜，把 ready 打掉
             * 会把"缺了几千条"升级成"什么都搜不到"。状态行说实话，下次启动重扫。 */
            if (RoundIncomplete(flushed, Volatile.Read(ref _writeFailStreak),
                                TantivyApi.CurrentDir.Length == 0,
                                Volatile.Read(ref _writerDead) == 1,
                                Interlocked.Read(ref _droppedDocs)))
            {
                /* 原因优先用整轮留痕的 `_writeFault`：`_problem` 会被后来成功的 commit
                 * 清空，那时它会只剩一句"索引建立失败："。 */
                string why = _writeFault.Length > 0 ? _writeFault : _problem;
                long lost = Interlocked.Read(ref _droppedDocs);
                SetPhase(QbarPhase.Failed, why + (lost > 0 ? $"（本轮丢条 {lost:N0}）" : ""));
                CoreLog.WarnOnce("索引本轮未建成",
                    _status + "（未写入完成标记：下次启动会重扫，期间搜索只覆盖旧索引）");
                /* ★ 2026-12-11：**已经落盘的文档仍然可搜**，所以这里要按真实条数
                 * 把 ready 恢复回来。FlushBatch 判死那一刻清过 ready（防止状态页谎报
                 * "一切正常"），但那条清法在"只缺一截"的现场会把可用性一起打掉 ——
                 * 用户会从"少搜到一些文件"直接掉到"什么都搜不到"，而搜索框背后
                 * 明明还有十几万条索引好的记录。状态行已经说了"建立失败 + 丢条 N"，
                 * 谎报问题已经解决，不需要再牺牲可用性。 */
                RefreshCounters(commit: false);
                Volatile.Write(ref _building, 0);
                ReleaseStartingIfOrphaned(generation);
                return;
            }

            WriteState(new IndexState
            {
                Version = SchemaVersion,
                Done = true,
                Roots = roots,
                Completed = completed,
                StartedAt = DateTime.Now,
                FinishedAt = DateTime.Now,
                Generation = Guid.NewGuid().ToString("N"),
            });

            /* 全量重建成功之后才重写快照：半份索引配一份"最新"快照，下次启动会以为
             * 那些目录已经比过了，于是永远补不上。快照要排 13 万个目录 + 落 2~6 MB，
             * 所以它排在"置就绪"**之前** —— 否则 --index-status 会看到"就绪但 watcher 未启动"，
             * 紧接着的增量实测就在没有 watcher 的情况下跑，结论是假的。 */
            WriteDirStamps(roots);
            DropStampSink();
            Volatile.Write(ref _building, 0);
            DeleteLegacySnapshot();
            StartWatchers(roots, token, generation);
            /* 到这里这一轮**全量**建索引才算真的建完（v1.7.13）：
             * 「重建索引」按钮等的就是这一行，而不是 `_ready` 那个缓存事实。 */
            Volatile.Write(ref _doneGeneration, generation);
            /* 配额截断是**有意**的上限（防跑飞），但它意味着"索引不全"，
             * 所以状态行必须写出来 —— 以前撞上限之后照样只说"索引已就绪：N 个文件"，
             * 用户看到的是一个随机的、每年都在变小的数字，却没有任何提示。 */
            if (ScanCapped)
            {
                _problem = $"索引已达上限（文件 {MaxFiles:N0} / 目录 {MaxDirs:N0}），本轮枚举被截断：索引可用但不全";
                CoreLog.WarnOnce("索引被配额截断", _problem);
            }
            LoadStats(ScanCapped ? QbarPhase.ReadyCapped : QbarPhase.Ready);
            CalibrateLoop(generation, token);
        }
        catch (OperationCanceledException)
        {
            Volatile.Write(ref _building, 0);
            Volatile.Write(ref _starting, 0);
            SetPhase(QbarPhase.Interrupted);
        }
        catch (Exception ex)
        {
            Volatile.Write(ref _building, 0);
            Volatile.Write(ref _starting, 0);
            CoreLog.Error("建立文件索引失败", ex);
            SetPhase(QbarPhase.Failed);
            _problem = ex.Message;
        }
        finally
        {
            /* 活体线程账的减法点：放在 finally 的**第一步**。
             *
             * 为什么是第一步：走到这里的线程已经不再碰 writer 了（Writer 的每一处使用都在
             * try 体内），所以这一刻正是"可以安全 Close writer"的时刻；把减法压在
             * <see cref="ReleaseWorkerSlot"/> 后面的话，它内部要进 <see cref="Gate"/> 排队，
             * 排多久不确定，<see cref="WaitLiveWorkersExit"/> 就会多等一段与 writer 无关的时间。
             */
            Interlocked.Decrement(ref _liveWorkers);
            /* ★ G-02：worker 的**每一个**出口都要把槽位放掉（v1.7.97）。
             *
             * 以前这里没有 finally，而失败/取消出口有 6 个（:567 boot delay 被取消、
             * :599 / :624 索引打开失败、:741 扫描被取消、以及两个 catch）——
             * 它们全都只复位 _starting、不复位 _started。后果三级放大：
             *   ① EnsureAwake 的 `if (_started == 1) return;` 永远命中 → 索引再也唤不醒；
             *   ② Query 里每个按键都在后台查询线程上 WaitReady(4500) 白等 4.5 秒再返回空；
             *   ③ Delete / Upsert 的休眠闸门（`_lazy && _started == 0`）永久失效。
             *
             * 判据必须带 generation：成功路径以 CalibrateLoop(generation, token) 收尾，
             * 它**阻塞到 token 取消或 generation 变化**，这期间 _started 必须保持 1
             * （"已经有一个 worker 在跑"）。无条件 finally 会把成功路径也废掉。
             * ReleaseWorkerSlot 内部按 _startedGeneration 判归属，两种情况都覆盖。 */
            ReleaseWorkerSlot(generation);
        }
    }

    /// <summary>
    /// 打开索引；**只在索引真的坏了的时候**清空目录再打开一次。
    ///
    /// 为什么需要自愈：段文件被杀软/同步盘删掉之后（实测会出现
    /// `FileDoesNotExist("...term")`），`ipidx_open` 直接失败，而旧实现只是把状态设成
    /// "索引打开失败"就 return —— 程序此后**永远**停在这个状态，只能靠用户手动删目录。
    ///
    /// 判定必须严：只有 -4（目录/元数据坏了）与 -7（段文件缺失）才清空。
    /// -6 是"创建写入器失败"，更可能是**另一个进程正占着索引**或权限不足 ——
    /// 这两种情况下清空目录等于删掉用户那份还能用的索引。
    ///
    /// 返回 0 = 打开成功；其它 = 失败（<see cref="TantivyApi.LastError"/> 有原因）。
    /// <paramref name="healed"/> 为真表示这次是"清空重建"救回来的 —— 调用方必须
    /// 当成"没有可沿用的索引"，走全量重建。
    /// </summary>
    internal static int OpenIndexWithRecovery(string dir, out bool healed)
    {
        healed = false;
        int rc = TantivyApi.OpenEx(dir);
        if (rc == 0) { RememberOpen(dir); return 0; }
        if (rc != -4 && rc != -7) return rc;

        string reason = TantivyApi.LastError;
        CoreLog.Warn("索引损坏，已清空重建：" + reason);

        /* 留痕：--index-status 的「问题」一行要能看出"这次启动重建过"，
         * 否则用户只会看到"索引已就绪"，而索引其实是空的（正在重建）。 */
        _recoveryNote = "本次启动因索引损坏重建过（清空原因：" + reason + "）";

        TantivyApi.Close();
        TryClearIndex(dir);
        if (string.Equals(dir, IndexDir, StringComparison.OrdinalIgnoreCase))
        {
            try { if (File.Exists(StatePath)) File.Delete(StatePath); }
            catch (Exception ex) { CoreLog.Swallow(ex, "删除损坏索引的状态文件"); }
        }

        rc = TantivyApi.OpenEx(dir);
        healed = rc == 0;
        if (healed) RememberOpen(dir);
        return rc;
    }

    /// <summary>
    /// 把 ipidx 的返回码翻成**用户能照着动作**的一句话，原生原话附在末尾。
    ///
    /// 为什么单独翻 -6：现场（2026-12-12）用户只看到「索引打开失败」，而原生原话是
    /// `创建写入器失败：Failed to acquire Lockfile … Os { code: 5, PermissionDenied }` ——
    /// 对着这句话他既不知道是谁占着，也不知道下一步该做什么。这里给出唯一能动手的
    /// 那两件事（关掉多余进程 / 再点一次重建），原生原话留在末尾给排查用（它包含
    /// "到底是谁的锁"这一层信息，翻译掉就没了）。
    ///
    /// 其它返回码原样返回 <see cref="TantivyApi.LastError"/>：-4（坏索引）/ -7（缺段）
    /// 自带清楚的原因，再包一层反而是噪音。
    /// </summary>
    /// <param name="rc"><see cref="TantivyApi.OpenEx"/> 的返回码。</param>
    private static string OpenFailText(int rc)
    {
        if (rc == -6)
        {
            return "索引写入器被占用（同一份索引同时只能有一个写入器）：多半是另一个 Input Plus 进程"
                   + "正开着它，或上一轮索引线程还没退干净。关掉多余的那个进程，再点一次「重建索引」。"
                   + "原生原话：" + TantivyApi.LastError;
        }
        return TantivyApi.LastError;
    }

    /// <summary>当前索引里有多少条文档（读不到就当 0）。</summary>
    private static long CurrentDocCount()
    {
        IndexStats stats = TantivyApi.Stats();
        return stats.Ok ? stats.Docs : 0;
    }

    /// <summary>
    /// 枚举节流器：按**实测速度**自适应，把索引线程压到大约一半的占空比。
    ///
    /// 为什么按时间而不是按条数：目录枚举的速度在不同机器上差一个量级
    /// （SSD/机械盘/网络盘、单层一万个文件 vs 几百个）。按"干满 40ms 就歇 40ms"
    /// 自适应，慢盘上几乎不额外拖慢，快盘上也不会把一整核吃干净。
    /// 索引晚建一会儿没关系，前台输入不能被抢 —— 用户的体感取决于后者。
    /// </summary>
    private sealed class ScanPacer
    {
        private readonly Stopwatch _work = Stopwatch.StartNew();
        private int _steps;

        internal void Step(CancellationToken token)
        {
            if ((++_steps & 255) != 0) return;
            long ms = _work.ElapsedMilliseconds;
            if (ms < 40) return;
            _work.Restart();
            if (token.IsCancellationRequested) return;
            Thread.Sleep((int)Math.Min(40, ms));
        }
    }
    /// <summary>扫一个根。返回 false 表示被取消。</summary>
    /// <param name="idempotent">
    /// 索引里**已经有**这个根的内容时传 true：每一批都走"先删后加"。
    /// 全量重建（索引目录刚被清空）时传 false，省掉几十万次无用删除。
    /// 这个参数是必须的：整根重扫（watcher 溢出 / 快照里目录消失）跑在同一条路径上，
    /// 只加不删就会把整棵子树写成两份 —— 用户看到的是"每个文件都出现两遍"。
    /// </param>
    private static bool ScanRoot(string root, ref long files, ref long dirs, CancellationToken token, int generation,
        bool idempotent = false)
    {
        var batch = new List<IndexDoc>(BuildBatchDocs);
        var pacer = new ScanPacer();
        var stack = new Stack<(string Path, int Depth, long Mtime)>();
        long rootMtime = DirMtimeTicks(root);
        stack.Push((root, 0, rootMtime));
        var enumWatch = new Stopwatch();

        while (stack.Count > 0)
        {
            if (IsRoundStale(token, generation)) return false;

            /* ★ 2026-12-11：writer 判死之后再看"是不是真的写不进去了"。
             *
             * 真机现场：writer 在第 15 秒被判死，之后**仍有批次写进去**（同一轮 280 批被拒、
             * 十二万条落盘）。那种情况继续扫是有收益的 —— 这一轮反正不会写完成标记，
             * 多写进去的每一条下次搜索都能用上。所以停扫的判据不是"判死过"，
             * 而是"判死过，且已经 WriterDeadGraceMs 没写进去任何一批"。
             *
             * 只读托管字段，不碰原生调用 —— 它在扫描热路径上，每个目录都要过一次。 */
            if (Volatile.Read(ref _writerDead) == 1
                && Environment.TickCount64 - Volatile.Read(ref _lastWriteOkMs) > WriterDeadGraceMs)
                return false;

            (string dir, int depth, long dirMtime) = stack.Pop();

            /* 用 EnumerateFileSystemInfos 而不是 EnumerateFileSystemEntries + FileInfo：
             * 后者每一条都要再发一次 stat（大小 / 修改时间 / 是不是目录），
             * 几十万条就是几十万次额外系统调用。FileSystemInfo 的属性是目录枚举时
             * 由 WIN32_FIND_DATA 一并带回来的。 */
            List<FileSystemInfo>? children;
            enumWatch.Restart();
            try { children = EnumerateInfos(dir); }
            catch (Exception ex) { CoreLog.Swallow(ex, "枚举目录"); continue; }
            finally { AddMs(ref _enumMs, enumWatch.ElapsedMilliseconds); }
            if (children == null) continue;

            /* ★ NEW-01 补完（v1.7.98）：枚举**回来之后**必须再核一次代次。
             * EnumerateInfos 是一次不可中断的调用，在大目录上能阻塞几秒到几十秒 ——
             * 这段时间里用户完全可能点「重建索引」把这一轮取消并换主。
             * 循环顶上那道检查只在"弹出下一个目录之前"生效，于是被取消的这一轮
             * 会在新一轮已经开始（甚至已经 TryClearIndex 完）之后继续往下走，
             * 把上一轮的批次 FlushBatch 进**新一轮的索引**里 ——
             * 症状是重建后同一个文件搜出两条。 */
            if (IsRoundStale(token, generation)) return false;

            /* 目录快照：只记"真的枚举过、且 children > 0"的目录（空目录的 mtime 变化
             * 对索引没有意义 —— 它下面没有任何条目要补）。 */
            NoteStamp(dir, dirMtime, children.Count);

            foreach (FileSystemInfo entry in children)
            {
                /* ★ NEW-01 补完（v1.7.98）：这一道也必须看代次，不能只看 token。
                 * 一个目录里可能有几十万条 entry，这一趟 foreach 本身就要跑几百毫秒到
                 * 几秒（每 512 条还要 FlushBatchTimed 一次、pacer 每 256 条最多睡 40 ms）。
                 * 只判 token 的话，用户在 foreach 中途点「重建索引」换主之后，这一轮
                 * 还会把剩下的批次一批批 FlushBatch 进**新一轮**的索引 ——
                 * 症状同样是"重建后同一个文件搜出两条"。
                 * 代价：多一次 Volatile.Read（x86 上就是一条 mov），相对后面的
                 * MakeDoc 分配 + 属性读取可以忽略。 */
                if (IsRoundStale(token, generation)) return false;

                string path = entry.FullName;
                bool isDir;
                long size = 0;
                int day = -1;
                long childMtime = 0;
                try
                {
                    isDir = (entry.Attributes & FileAttributes.Directory) != 0;
                    if (!isDir) size = ((FileInfo)entry).Length;
                    if (!isDir) day = QbarSyntaxValues.ToDay(entry.LastWriteTime);
                    else childMtime = entry.LastWriteTimeUtc.Ticks;
                }
                catch { continue; }

                if (isDir)
                {
                    if (QbarRoots.Skip(entry.Name)) continue;
                    /* 自己的数据目录（日志/段文件/settings）永远不进索引：
                     * 否则索引自己的写入会立刻变成 watcher 事件，形成自激回路。 */
                    if (QbarRoots.IsOwnData(path)) continue;
                    /* ★ 2026-12-11：配额判据改成**只看本轮**（以前是
                     * `Interlocked.Read(ref _dirs) + dirs`，把"索引里已有的目录数"
                     * 和"这一轮这根扫到的目录数"加在一起 —— 两个口径不同的量）。
                     *
                     * 那个加法会有两种读法，两种都错：
                     *   · 若 `_dirs` 跟着每次 commit 涨（它确实会，RefreshCounters 就在
                     *     每次 commit 后刷它），判据等于"2 × 已扫目录数"，上限 200,000
                     *     在扫到十万个目录时就被提前用光；
                     *   · 若此刻 `_dirs` 还是上一轮留下的数（整根重扫、增量重扫都会这样），
                     *     配额直接少掉十几万个。
                     * 两种读法都会让枚举**静默**停在一个随机的目录上，后面的整棵子树
                     * 连文件带目录一起消失 —— 现场就是"重建成功、Done=true，但只有
                     * 136k 里的 89k 个目录"。配额本身是对的（防跑飞），错的只是它的口径。 */
                    if (Interlocked.Increment(ref _roundDirs) > MaxDirs)
                    {
                        Volatile.Write(ref _scanCapped, 1);
                        continue;
                    }
                    dirs++;
                    stack.Push((path, depth + 1, childMtime));
                    long docTick = Stopwatch.GetTimestamp();
                    batch.Add(MakeDoc(path, true, 0, 0, depth + 1, entry.Name));
                    Interlocked.Add(ref _makeDocTicks, Stopwatch.GetTimestamp() - docTick);
                }
                else
                {
                    /* 自己的数据目录里的**文件**也必须跳过。
                     *
                     * 目录那一支早就有这道闸（见上面 isDir 分支），文件这一支一直漏着 ——
                     * 于是 `InputPlus Data\file-index-tantivy\*.idx / *.term / *.store`
                     * 这些段文件被写进了索引本身。而它们每 commit 一次都会改 mtime，
                     * 下一次校准的 mtime diff 就认为"D 盘变了" → 重扫 → 重写索引 →
                     * 段文件又变 …… **自激回路**：实测稳定吃满 4 个核、段数在 54~198
                     * 之间来回震荡、`Done=true` 之后 CPU 还在涨，用户看到的是"开了索引
                     * 整个软件就卡"。watcher 那条路有 `IsOwnData` 过滤，扫描/校准这条
                     * 路的文件分支没有，两边不对称才是这个 bug 的根。
                     *
                     * 放在尺寸判断之前：`MaxFiles` 的配额不该被自己的段文件占掉。 */
                    if (QbarRoots.IsOwnData(path)) continue;
                    /* 同目录那一支的说明：配额只算本轮，不把索引里的存量叠进来。 */
                    if (Interlocked.Increment(ref _roundFiles) > MaxFiles)
                    {
                        Volatile.Write(ref _scanCapped, 1);
                        continue;
                    }
                    files++;
                    long docTick = Stopwatch.GetTimestamp();
                    batch.Add(MakeDoc(path, false, size, day, depth + 1, entry.Name));
                    Interlocked.Add(ref _makeDocTicks, Stopwatch.GetTimestamp() - docTick);
                }

                if (batch.Count >= BuildBatchDocs) FlushBatchTimed(batch, idempotent);
                pacer.Step(token);
            }

            if (batch.Count > 0) FlushBatchTimed(batch, idempotent);
        }

        /* 这里**不强制 commit**：多根并行扫的时候每个根强制提交一次，
         * 就是 9 个段 + 9 次合并，合并本身比写还贵。提交交给 "5000 条 / 2 秒"
         * 的常规节奏，最后全部扫完再统一提交一次。 */

        /* ★ NEW-01 补完（v1.7.98）：这一刀是这条链上最后一处缺口。
         * while 循环只在"弹出下一个目录之前"判代次，所以它正常退出（栈空）之后、
         * 走到这里之前，代数仍然可能已经被换掉。Flush 会把上一轮残留的批次提交进
         * 新一轮的索引。返回 false 与被取消等价：Worker 那一侧会记成"这一轮作废"
         * 并走干净的收尾（见 RecordScanRootResult / IsRoundCancelled）。 */
        if (IsRoundStale(token, generation)) return false;

        Flush(force: false);
        return true;
    }

    private static void FlushBatchTimed(List<IndexDoc> batch, bool idempotent)
    {
        var watch = Stopwatch.StartNew();
        if (idempotent) ApplyUpsertDocs(batch);
        else FlushBatch(batch);
        AddMs(ref _flushMs, watch.ElapsedMilliseconds);
    }

    private static void AddMs(ref long target, long ms) => Interlocked.Add(ref target, ms);

    private static long TicksToMs(long ticks)
        => ticks <= 0 ? 0 : ticks * 1000L / Stopwatch.Frequency;

    private static List<FileSystemInfo>? EnumerateInfos(string dir)
    {
        var list = new List<FileSystemInfo>(32);
        try
        {
            var info = new DirectoryInfo(dir);
            if ((info.Attributes & FileAttributes.ReparsePoint) != 0 && (info.Attributes & FileAttributes.Directory) != 0)
            {
                // 符号链接 / OneDrive 占位目录：跟进去会绕圈或者把内容拖到本地。
                // 只有带 ReparsePoint 的才跳过，普通目录照扫。
                if ((info.Attributes & FileAttributes.Offline) != 0) return list;
            }
            foreach (FileSystemInfo entry in info.EnumerateFileSystemInfos())
                list.Add(entry);
        }
        catch (UnauthorizedAccessException) { return list; }
        catch (IOException) { return list; }
        catch (Exception ex) { CoreLog.Swallow(ex, "枚举目录"); return list; }
        return list;
    }

    private static IndexDoc MakeDoc(string path, bool isDir, long size, int day, int depth, string? name = null)
    {
        string leaf = name ?? Path.GetFileName(path);
        string pinyin = "";
        string initials = "";
        if (QbarPinyin.HasCjk(leaf))
        {
            pinyin = QbarPinyin.Full(leaf);
            initials = QbarPinyin.Initials(leaf);
        }
        return new IndexDoc
        {
            Path = path,
            IsDir = isDir ? 1 : 0,
            Size = size,
            Day = day,
            Depth = depth > 0 ? depth : QbarNameScore.DepthOf(path),
            Pinyin = pinyin,
            PinyinInitials = initials,
        };
    }

    // ─────────────────────────── 写入 ───────────────────────────

    /// <summary>记下"现在打开的是哪个目录"，`Close()` 之后就靠它补开（见 <see cref="EnsureOpenLocked"/>）。</summary>
    private static void RememberOpen(string dir)
    {
        if (dir.Length > 0) _lastOpenedDir = dir;

        /* ★ QA 2026-12-12 ①：打开成功 = 门开了，补开失败的三本账一起归零
         * （计数、暂停到期时刻、暂停提示的一次性标志）。任何一个漏掉，
         * 下一次真故障都会被上一轮遗留的"暂停中"或"已经报过了"给吃掉。 */
        Interlocked.Exchange(ref _openFailStreak, 0);
        Volatile.Write(ref _openBlockedUntil, 0);
        Volatile.Write(ref _openBlockedNoticed, 0);
        Volatile.Write(ref _queryOpenRetryAt, 0);
        /* 补开失败那行日志的故障期闸门也复位：下一次故障必须能再留一条痕。 */
        Interlocked.Exchange(ref _reopenNoticed, 0);
    }

    /// <summary>
    /// 记一次补开失败：计数 +1、按故障期节流留一条痕、连续失败到阈值就暂停补开
    /// （<see cref="OpenBlockMs"/>）。
    ///
    /// **注意日志来源**：`TantivyApi.OpenEx` 自己在失败时也会 `CoreLog.Warn`
    /// （TantivyApi.cs:176），而那一行是**每次调用都写**的 —— QA ① 的 1,377 行噪声就是它，
    /// 不是这里的 Warn。所以这里压日志只是补充说明；真正止住风暴靠
    /// <see cref="ShouldTryReopen"/> 让调用点**根本不发** `OpenEx`。
    /// </summary>
    private static void NoteOpenFailure(int rc, string reason)
    {
        int streak = Interlocked.Increment(ref _openFailStreak);

        if (Interlocked.Exchange(ref _reopenNoticed, 1) == 0)
        {
            CoreLog.Warn($"索引仍是未打开状态，补开失败（{reason}，rc={rc}，连续 {streak} 次）："
                         + TantivyApi.LastError);
        }

        if (streak >= OpenFailStreakForBlock)
        {
            Volatile.Write(ref _openBlockedUntil, Environment.TickCount64 + OpenBlockMs);
            if (Interlocked.CompareExchange(ref _openBlockedNoticed, 1, 0) == 0)
            {
                CoreLog.Warn($"连续 {streak} 次补不开索引，{OpenBlockMs / 1000} 秒内不再尝试"
                             + "（盘上索引保持原样、查询照旧，只是这一轮的新文档写不进去）。"
                             + "最后一条错误：" + TantivyApi.LastError);
            }
        }
    }


    /// <summary>
    /// 补开时该用哪个目录：优先最后一次成功打开的那个；没有就退回默认目录 ——
    /// 而且**只在默认目录真的存在时**才退回。
    ///
    /// 为什么不让 `OpenEx` 去创建一个不存在的目录：那是"凭空建一份空索引"，
    /// 界面会立刻蹦出一条误导人的"索引打开失败"，索引目录还会出现在用户根本
    /// 没建过索引的位置。宁可什么都不做，等下一轮 worker 正常建。
    /// </summary>
    private static string LastKnownIndexDir
    {
        get
        {
            string dir = _lastOpenedDir;
            if (dir.Length > 0) return dir;
            return Directory.Exists(IndexDir) ? IndexDir : "";
        }
    }

    /// <summary>
    /// 索引被留在"未打开"状态时补开一次（QA 2026-12-12 ①）。<b>调用方必须持有 <see cref="WriteGate"/>。</b>
    ///
    /// 现场：6 秒拒写那一轮，<see cref="ReopenAndReplayLocked"/> 三次重放失败后的收尾
    /// `OpenEx` 正落在拒写窗口里 → 索引停在"未打开"，之后每一批都撞"索引未打开"，
    /// `--index-status` 读到 `文档总数: 0`。而 1.9.1 在同一个现场还留着 83,578 条可搜 ——
    /// 这是纯粹的可用性倒退：**新文档写不进去，不等于连旧文档都不能搜**。
    ///
    /// 凭什么不会死循环、不会把 CPU 烧掉：
    ///   · 只在 `CurrentDir` 为空时试**一次**；成功就进正常写入，失败也不原地重试；
    ///   · 熔断期内**一次 `OpenEx` 都不发**（`_commitBlockedUntil` 是
    ///     <see cref="NoteCommitFailure"/> 在连续 3 次失败后设下的 5 分钟闸）。写线程
    ///     每一批都会走到这里，没有这道闸，目录被永久拒写时就变成"每秒重开一次
    ///     492 MB 索引"—— 1.9.0 那个"手势和拖拽都失效"的现场就是它；
    ///   · 失败日志按**故障期**节流（<see cref="_reopenNoticed"/>，成功写入后复位），
    ///     既不像裸 `Warn` 那样刷 6458 条，也不像 `WarnOnce` 那样第二个窗口就彻底静音。
    ///
    /// ## ★ QA 2026-12-12 ①：**开不起来就别再问**
    ///
    /// 上面那段"熔断期内一次 `OpenEx` 都不发"只在 `_commitFailStreak >= 3` 时成立，
    /// 而**永久拒写下只会发生 1 次 commit 失败**：writer 判死之后，后续批次在
    /// <see cref="TantivyApi.AddDocsBinary"/> 就失败，`Commit` 再也不被调用，
    /// 熔断永远不合上。于是这里每批都发一次 `OpenEx`（它自己每次都会 `CoreLog.Warn`）：
    /// 实测 2.6 秒 1,377 次、日志 67% 是这条、CPU 单核均值 135.6%。
    ///
    /// 现在入口有三道短路，全部在**调用 `OpenEx` 之前**（判据是纯函数
    /// <see cref="ShouldTryReopen"/>，`--selftest` 钉了四个边界）：
    ///   1. 熔断期内（提交级，5 分钟，见 <see cref="NoteCommitFailure"/>）；
    ///   2. 补开暂停期内（补开级，<see cref="OpenBlockMs"/>，见 <see cref="_openFailStreak"/>）；
    ///   3. writer 已判死且距最后一次写成功超过 <see cref="WriterDeadGraceMs"/> ——
    ///      与 `ScanRoot` 的停扫判据同形，扫描都不再产批次了，也就没有"补开让它写进去"
    ///      这回事了（宽限期内仍然试：那次判死可能只是瞬时拒写）。
    ///
    /// **故意不动 `_writerDead`**：那是"这一轮到底建成了没有"的单调账。补开成功只说明
    /// "现在能写"，不说明"这一轮没丢过东西"。清它等于伪造完成标记
    /// （<see cref="RoundIncomplete"/> 读它，`Done=true` 要不要写也看它）。
    /// </summary>
    private static bool EnsureOpenLocked(string reason)
    {
        if (TantivyApi.CurrentDir.Length > 0) return true;
        if (!TantivyApi.IsAvailable) return false;

        long now = Environment.TickCount64;

        /* ① 提交级熔断。pending 不动，熔断结束后还要提交。 */
        if (now < Volatile.Read(ref _commitBlockedUntil)) return false;

        /* ② 补开级暂停。**排在 OpenEx 之前**——这是消掉风暴的那一行：
         * 永久拒写下：重开重放那 3 次之后计数到阈值，这里每次探测失败都会把暂停
         * 再往后推 <see cref="OpenBlockMs"/> —— 一个 15 秒的进程总共只发 ≤ 8 次 `OpenEx`。 */
        if (now < Volatile.Read(ref _openBlockedUntil)) return false;

        /* ③ writer 判死且已超宽限 / 补开连续失败到阈值 → 直接放弃，不发 OpenEx。 */
        if (!ShouldTryReopen(Volatile.Read(ref _writerDead) == 1,
                             Interlocked.Read(ref _lastWriteOkMs),
                             now, WriterDeadGraceMs, Volatile.Read(ref _openFailStreak)))
        {
            return false;
        }

        string dir = LastKnownIndexDir;
        /* `ipidx_open` 里有一句 `create_dir_all`（src/ipidx/src/lib.rs:1018）：
         * 拿一个**已经被删掉**的目录去补开，等于在原地造一份空索引 —— 之后的写入
         * 全进黑洞，而状态页看着一切正常。补开只认"此刻真的还在"的目录。 */
        if (dir.Length == 0 || !Directory.Exists(dir)) return false;

        int rc = TantivyApi.OpenEx(dir);
        if (rc != 0)
        {
            NoteOpenFailure(rc, reason);
            return false;
        }

        RememberOpen(dir);
        RefreshCounters(commit: false);
        CoreLog.Warn($"索引已补开（{reason}）：{dir} · 盘上现有 {FileCount:N0} 个文件 / {DirCount:N0} 个目录");
        return true;
    }

    /// <summary>
    /// 查询 / 诊断侧的补开（QA 2026-12-12 ①）。和写侧只差一件事：**不看写侧那两道闸**
    /// （提交级熔断 `_commitBlockedUntil` 与补开暂停 `_openBlockedUntil`）。
    /// 查询只用 1 秒节流（`_queryOpenRetryAt`）：它每次最多发一个 `OpenEx`，不会成灾，
    /// 而"拒写一结束就能搜到旧文档"是可用性的底线（见 <see cref="EnsureQueryable"/> 里的说明）。
    ///
    /// 熔断管的是"别写坏、别拿重开去烧 CPU"；这里只是把盘上**已有的**索引打开来读，
    /// 用户正等着搜索结果，让他看到 0 条是最糟的答案。成功之后：
    ///   · <see cref="RefreshCounters"/> 把真实条数读回来；
    ///   · 按**真实条数**把 `_ready` 恢复成 1 —— 一条都没有就不恢复，空的仍然算"没建好"，
    ///     不能让状态页对着空索引报"就绪"；
    ///   · 状态行同时说清"这一轮没建成"和"已有 N 条可搜"（`问题` 栏保留当时失败的原话）。
    /// </summary>
    /// <returns>true = 索引现在打开着。</returns>
    internal static bool EnsureQueryable(string reason)
    {
        if (!TantivyApi.IsAvailable) return false;
        if (Environment.GetEnvironmentVariable("CLP_NO_INDEX") == "1") return false;
        /* 自检进程里索引是夹具、由用例自己 PublishForTest，查询侧不许偷偷换回上一个目录：
         * 有断言就是"ResetForTest 之后不再是就绪态"，被这里一补开就染红了。 */
        if (IsSelfTestProcess()) return false;
        if (TantivyApi.CurrentDir.Length > 0) return true;
        /* worker 在跑（或正在启动）时**不许抢着开**：它自己会 `OpenEx`，而 `OpenEx`
         * 不会先关掉已经打开的索引 —— 两边同时开同一个目录，轻则撞上 writer 锁
         * （rc=-6，日志里留一条假的"打开失败"），重则写出两份 writer 抢同一份 meta。 */
        if (Starting || Volatile.Read(ref _started) == 1) return false;

        lock (WriteGate)
        {
            if (TantivyApi.CurrentDir.Length > 0) return true;

            /* ★ QA ①（2026-12-12）：查询侧**只做 1 秒节流**，不跟写侧共用 `_openBlockedUntil`。
             *
             * 为什么不能共用：Phase 2 ① 的验收就是"6 秒拒写结束后，同进程里
             * `--index-status` 还能读到盘上 386,775 条" —— 那 386,775 条是拒写之前
             * 已经提交的，全部要靠这次补开才读得到。而拒写期间重开重放的三次失败
             * 会把写侧的暂停推后，拿同一个闸去挡查询，那一条就会退回
             * `文档总数 0`，可用性倒退原样复现。
             *
             * 查询侧本来也不会成灾：它是用户/诊断驱动的（每按一次键最多一次），
             * 不像扫描批次那样每秒几百次。1 秒节流足够把最坏情况压到"每秒一行日志"。 */
            long now = Environment.TickCount64;
            if (now < Interlocked.Read(ref _queryOpenRetryAt)) return false;

            string dir = LastKnownIndexDir;
            /* 同 EnsureOpenLocked：`OpenEx` 会顺手 create_dir_all，绝不拿一个已经
             * 不存在的目录去补开（那是在原地造一份空索引）。 */
            if (dir.Length == 0 || !Directory.Exists(dir)) return false;

            int rc = TantivyApi.OpenEx(dir);
            if (rc != 0)
            {
                Interlocked.Exchange(ref _queryOpenRetryAt, Environment.TickCount64 + 1_000);
                NoteOpenFailure(rc, reason);
                return false;
            }

            RememberOpen(dir);
            RefreshCounters(commit: false);
            Volatile.Write(ref _awake, 1);
            if (FileCount > 0)
            {
                Interlocked.Exchange(ref _ready, 1);
                SetStatusFromCounts(QbarPhase.ReadyPartial);
            }
            CoreLog.Warn($"索引已补开（{reason}）：{dir} · 盘上现有 {FileCount:N0} 个文件 / {DirCount:N0} 个目录");
            return true;
        }
    }

    /// <summary>
    /// **唯一**的"记丢条"入口（QA 2026-12-12 ③）。所有丢条都从这一行加，
    /// 为了能一眼看清这本账到底有哪几个写入点，以及它们与"重放补回"的互斥关系：
    ///   · <see cref="FlushBatch"/> 的 add 直接失败 → 那批**从没进过 writer**，确定丢；
    ///   · <see cref="CountRetainedGapsLocked"/> → 短收的尾巴在**提交成功**那一刻结算，
    ///     而提交成功之后同一批的留底清单在同一步被放掉，没人会再重放它；
    ///   · <see cref="ReopenAndReplayLocked"/> 三次全败 → 只记"实测差值"
    ///     （`atRisk - landed`），已经落盘的那一截先减掉。
    ///
    /// 三处互斥的依据：同一批 add 要么在留底清单里（由第 2 或第 3 处结算**一次**），
    /// 要么压根没进 writer（由第 1 处结算**一次**）；清单在每次结算之后立即
    /// <see cref="ForgetPendingReplayLocked"/>，所以同一批不会走到两次结算。
    /// 只收 **add 条数**：删除没落盘的后果是"盘上留着一条旧条目"，不是少一条文档。
    /// </summary>
    private static void CountDroppedLocked(long addDocs)
    {
        if (addDocs <= 0) return;
        Interlocked.Add(ref _droppedDocs, addDocs);
    }

    /// <summary>
    /// 把留底里"短收的尾巴"（<see cref="PendingWrite.NotAccepted"/>）记进丢条。
    /// <b>只在 commit 成功那一刻调用</b>：这时它们确定没在索引里，也不会再有重放来救；
    /// 反过来重放成功了就不许记（<see cref="ReopenAndReplayLocked"/> 会整份清单重放）。
    /// </summary>
    private static void CountRetainedGapsLocked()
    {
        long gap = 0;
        foreach (PendingWrite op in _pendingOps)
            if (!op.IsDelete) gap += op.NotAccepted;
        if (gap <= 0) return;
        CountDroppedLocked(gap);
        NoteWriteFault($"写入索引短收：{gap:N0} 条没进索引（同批提交已成功，这部分补不回来）");
    }

    /// <summary>
    /// 记一次自愈成功：计数 +1、更新摘要、**按 <see cref="HealLogDue"/> 决定要不要落日志**。
    ///
    /// 为什么不再用 `WarnOnce("索引已自愈", …)`：那是每进程一次。QA 那轮 16:58:02 的
    /// 第二次自愈一行日志都没有，用户报"索引少了一截"时日志里只有第一次，会把排查
    /// 引到"只坏过一次"。自愈是稀有事件（一轮里通常 0~2 次），一次一行不算噪声；
    /// 而 30 秒窗口那一支是给"计数没变却还在反复问"的调用点兜底的
    /// （见 <see cref="HealLogDue"/> 的注释）。
    ///
    /// ★ QA 第三轮（2026-12-12）：**日志必须打"实际接收"**。旧文案只打 `replayed`
    /// （= 提交条数），而短收时"重放 400 条"这句话是误导读者的 —— QA 就是被它骗的
    /// （现场两次"重放 400 条成功"，盘上只多 201 / 2 条）。
    /// 没有短收时措辞**一个字都不改**（那是绝大多数正常轮的日志，不要动）；
    /// 有短收才补两句，且三个数自洽：`实际接收 + 记丢条 = 重放`。
    ///
    /// ★ 1.9.3：`skipped` 这个参数已经删掉 —— 重放不再有"跳过"这个动作，
    /// 所以"重放 N 条"现在就是**真的提交了 N 条**，不需要再用另一半数字去解释它。
    /// </summary>
    /// <param name="attempt">第几次重开尝试成的（1..3）。</param>
    /// <param name="replayed">这次提交的写操作条数（add + delete）。</param>
    /// <param name="accepted">
    /// 真正进了索引的条数（= <paramref name="replayed"/> - <paramref name="shortfall"/>）。
    /// </param>
    /// <param name="shortfall">短收或落盘不足、已经记进丢条的条数（0 = 一条不少）。</param>
    /// <param name="detail">
    /// 记了丢条时才带的五个数：`提交 / 接收 / 删除 / 期望净增 / 实测净增`（空串 = 一条没丢）。
    /// ★ QA 第五轮：上一轮那个"接收 == 提交却记了整批丢条"是靠**人肉比对日志形状**才发现的；
    /// 把这五个数打在一起，同类问题一眼就能看出来，不用再推理。
    /// </param>
    private static void NoteHeal(int attempt, int replayed, int accepted, int shortfall,
                                string detail = "")
    {
        int count = Interlocked.Increment(ref _healCount);
        /* 拼后缀而不是拼整句：`shortfall == 0` 时必须与旧文案**逐字一致**
         * （那是绝大多数正常轮的日志，QA 还有一条 1:1 断言的钉子钉着它）。
         * ★ 1.9.3：`跳过 N 条` 那一句随 `skip` 一起删掉 —— 它再也不会发生，
         * 留着一条永远不会成立的分支只是让人以为"有时候会跳过"。 */
        string tail = "";
        if (shortfall > 0) tail += $"，实际接收 {accepted:N0} 条，{shortfall:N0} 条记丢条";
        if (detail.Length > 0) tail += detail;
        _lastHealText = $"第 {count} 次重开+重放成功（重放 {replayed:N0} 条{tail}）";

        long now = Environment.TickCount64;
        if (!HealLogDue(count, Volatile.Read(ref _healLoggedCount), Interlocked.Read(ref _healLogAtMs),
                        now, HealLogWindowMs))
        {
            return;
        }
        Interlocked.Exchange(ref _healLoggedCount, count);
        Interlocked.Exchange(ref _healLogAtMs, now);
        CoreLog.Warn($"索引已自愈：{_lastHealText}（第 {attempt} 次重开尝试）。"
                     + $"本轮第一次失败的原话：{_writeFault}");
    }

    private static void FlushBatch(List<IndexDoc> batch)
    {
        if (batch.Count == 0) return;
        lock (WriteGate)
        {
            /* ★ QA ①（2026-12-12）：**进写之前先看索引还在不在**。上一轮写坏时
             * ReopenAndReplayLocked 的收尾 OpenEx 可能正落在拒写窗口里，索引就停在
             * "未打开"；不补开的话这里每一批都撞"索引未打开"，连旧文档也一起搜不到。
             * 熔断期内它一次 OpenEx 都不发，所以不会变成"每秒重开一次索引"。 */
            EnsureOpenLocked("扫描批次写入前");

            /* 建索引的热路径：走二进制入口（JSON 那条留给夹具与调试，见 D68）。 */
            int n = TantivyApi.AddDocsBinary(batch);
            if (n < 0)
            {
                // 写不进去就整批丢掉并记问题：静默丢会让"索引少了一部分"永远查不出来。
                _problem = "写入索引失败：" + TantivyApi.LastError;
                NoteWriteFault(_problem);

                /* 节流：writer 死了以后**每一批都会失败**。以前这里是裸 Warn，
                 * 实测一次会话刷了 6458 条同一句话（明文日志的 98%），
                 * 把 app.log 顶到 2 MB 轮转线 —— 而轮转是 File.Delete，
                 * 于是真正的历史日志被这条噪声删干净了。 */
                CoreLog.WarnOnce("索引写入失败", _problem);

                /* 先记这一笔失败，再判死。顺序不能反：判据要读到**含本次**的连续失败数。
                 *
                 * 为什么不能只看 `CurrentDir`：`AddDocsBinary` 失败只 `return -1`，
                 * 不 `Close()`，`CurrentDir` 因此一直是满的 —— 拿它判死，这条修复在
                 * 真实现场永远不会生效（只有日志节流那半起作用）。 */
                int streak = Interlocked.Increment(ref _writeFailStreak);

                /* ★ 2026-12-12：writer 死了要**换一个新的**，不是在原地宣布整块功能死亡。
                 *
                 * 判据两个：
                 *   · 错误原话是 "index writer was killed" → 同一个 writer 之后每一批
                 *     都会被拒（1.9.1 现场：判死之后剩下的 58% 一条都没进去）；
                 *   · 连续失败到阈值 → 也可能只是段文件被反复捏住，先换 writer 再判，
                 *     换完重放还是失败，才真的判死。
                 *
                 * 自愈成功时**一条都不记丢**：这批文档已经在重放里落盘了，
                 * 而 `_writeFailStreak` 已在重开那条路里清零。
                 * `_writeFault` 保留（那是"本轮第一次失败的原话"，诊断要它）。 */
                if (ShouldHealOnAddFailure(streak, TantivyApi.LastError))
                {
                    HealResult heal = ReopenAndReplayLocked(batch, jsonLegacy: false);
                    if (heal == HealResult.Replayed)
                    {
                        /* 自愈成功 = 现在没有问题了：把 `_problem` 清掉，否则状态页 /
                         * --index-status 会一直挂着一条已经不复存在的"写入索引失败"。
                         * `_writeFault` 不清 —— 那是"本轮第一次失败的原话"，诊断要用。 */
                        _problem = "";
                        batch.Clear();
                        return;
                    }
                    if (heal == HealResult.FailedAndCounted)
                    {
                        /* 换 writer 也没救回来 —— 这时候才真的判死。这一批与缓冲里那批的
                         * 条数已经在重开那条路上如实记过（记在 `_droppedDocs`），
                         * 这里只补标志位：清 ready（状态页别继续报"一切正常"）、
                         * 立起 `_writerDead`（收尾处据此拒绝写 Done=true）。 */
                        Interlocked.Exchange(ref _ready, 0);
                        Interlocked.Exchange(ref _writerDead, 1);
                        batch.Clear();
                        return;
                    }
                    /* NotAttempted：从没打开过索引，或正在熔断期内 —— writer 还是原来那个，
                     * 缓冲也没动过，往下走原来那条"整批丢掉记账"的路。 */
                }

                /* 这一批文档**真的没了**（batch 下面就被 Clear 掉）。
                 * 必须单独记账：连续失败计数会被后面任意一次成功清零，
                 * 而丢掉的文档不会回来 —— 收尾判定读的就是这个单调计数。
                 * 这一批从没进过 writer，所以是全账里唯一"不用实测"就能确定的损失。 */
                CountDroppedLocked(batch.Count);

                if (WriterDeadOnFailure(streak, TantivyApi.CurrentDir.Length == 0))
                {
                    Interlocked.Exchange(ref _ready, 0);
                    Interlocked.Exchange(ref _writerDead, 1);
                }

                batch.Clear();
                return;
            }
            /* 这一批写进去了 → 通道是活的，连续失败清零。
             * 不清的话"一天里零星失败三次"会被误判成 writer 已死（过度修复）。 */
            Interlocked.Exchange(ref _writeFailStreak, 0);
            /* 补开日志的闸门也跟着复位：下一次故障期该重新留一条痕。 */
            Interlocked.Exchange(ref _reopenNoticed, 0);
            /* 短收（n < batch.Count）**不算成功**：Rust 侧那个循环里
             * 空路径会被 `continue` 跳过，C# 这边虽然不会产生空路径，但"条数对不上"
             * 就是丢条，必须留痕 —— 否则又是一处"静默少一截"。
             *
             * ★ QA ③（2026-12-12）：尾巴（第 n 条之后那些）现在要**留底待重放**，
             * 所以不能当场记丢条。当场记会错两次：重放救回来时账上还挂着"丢了"
             * （这一轮明明完整却被判成没建成），重放也失败时又会被
             * ReopenAndReplayLocked 再记一遍（一笔损失记成两笔）。
             * 记账推迟到"确定没人会再写它"的那一刻：
             *   · commit 成功 → CountRetainedGapsLocked（尾巴确定没进索引）；
             *   · 重放失败 → ReopenAndReplayLocked 按整份清单记（含尾巴）。 */
            if (n < batch.Count)
                NoteWriteFault($"写入索引短收：提交 {batch.Count} 条、接收 {n} 条");
            /* ★ 2026-12-12：**留底**才能重放。放 Clear() 之前，之后就没东西可放了。
             * 这不只是"以防万一"：commit 是下一步的事，而它一旦失败，writer 里这一批
             * 就跟着作废（见 CommitLocked 失败分支）。
             *
             * 整批都留（包含 `n` 条已被接收的）：重开那一步的 `Close()` 可能把它们
             * 落盘、也可能没有，只有重开之后数一遍才知道该从第几条开始重放
             * （见 ReplayOps 的先删后加：重放幂等，落过的再放一遍也不会写重）。`n` 只用来记
             * "有多少条压根没进过 writer"，供 commit 一次就成时补记丢条。 */
            RetainForReplayLocked(batch, null, n);
            _pendingSinceCommit += n;
            if (n > 0) Volatile.Write(ref _lastWriteOkMs, Environment.TickCount64);
        }
        batch.Clear();
        MaybeCommit();
    }

    private static void MaybeCommit()
    {
        if (!ShouldCommit(Volatile.Read(ref _pendingSinceCommit), incremental: false)) return;
        Flush(force: false);
    }

    /// <summary>
    /// 攒够了没有（攒够 = 该提交了）。真正的提交由调用方做。
    /// </summary>
    /// <param name="incremental">
    /// true = watcher 的增量批次，false = 全量扫描的批次。
    ///
    /// 两者只差一条：**增量路径不设"最少 200 条"那道闸**。
    ///
    /// 为什么分开：`MinDocsForTimedCommit` 本来是给扫描路径防"空转提交"的 ——
    /// 建索引时每秒几千条，15 秒闸形同虚设，加一道 200 条的下限能省掉小批合并。
    /// 但 watcher 的典型批次只有几条：改一个文件 → pending=1，条数闸永远过不去，
    /// 那一条就要一直等到后面另有一次 200 条以上的流量 —— 用户改完文件名搜不到，
    /// 而且看起来和"索引坏了"一模一样。增量这一侧有 15 秒的时间闸兜着，
    /// 一秒不会提交多次，不需要条数下限。
    /// </param>
    private static bool ShouldCommit(int pending, bool incremental)
    {
        if (pending <= 0) return false;
        /* 自检进程：每次写都立刻提交。
         *
         * 断言是"写完立刻能搜到"，让它等 15 秒既拖时间又不确定；更重要的是
         * 自检里那道"commit 失败 → 关掉重开 → 重放这一批"的自愈链路（现在在
         * CommitLocked 里，两条写路径共用），只有每次都真提交才会被走到。
         * 这个分支在正常运行（含全部生产写路径）里**恒为假**。 */
        if (IsSelfTestProcess()) return true;
        if (pending >= CommitBatchDocs) return true;                     // 攒够了：立刻提交
        if (SinceCommit.ElapsedMilliseconds < CommitIntervalMs) return false;   // 还没到点
        return incremental || pending >= MinDocsForTimedCommit;          // 到点了
    }

    /// <summary>
    /// 真的提交一次。<b>调用方必须已经持有 <see cref="WriteGate"/>。</b>
    ///
    /// 为什么要求持锁：pending 有两个写入方（扫描批次、watcher 增量批次），
    /// "谁清零、谁提交"必须原子。锁外 Exchange(0) 会出现这种情况：
    /// 增量线程刚把文档 add 进 writer、还没到提交条件，另一个线程的 Flush
    /// 在锁外把 pending 清成 0 —— 那批文档要再等一整个 15 秒窗口才可能被提交。
    ///
    /// ★ 2026-12-12：失败之后的自愈也收在这里，两条写路径（扫描批次 / 增量 upsert）
    /// 因此共用同一份"换 writer + 重放"的实现。在此之前只有增量那一侧有这段逻辑，
    /// 扫描批次路径一次 commit 失败就等于整轮作废（1.9.1 现场）。
    /// </summary>
    /// <param name="jsonLegacy">
    /// true = 重放时走 JSON 入口（`ipidx_add_docs`）。只有夹具构建用得到它：
    /// 那条 ABI 必须留着且被真实用到，重放跟着走同一条才对得上。
    /// </param>
    private static bool CommitLocked(bool jsonLegacy = false)
    {
        /* 熔断期内不提交、也不重开。这一段跑在写线程上，撞同一堵墙每秒一轮就能稳定
         * 烧掉 60% 一个核，而钩子回调、手势 8 ms 采样、拖拽看门狗全在等 CPU ——
         * 1.9.0 现场用户的原话是"手势和拖拽都失效"。pending 不动，熔断结束后还要提交。 */
        if (Environment.TickCount64 < Volatile.Read(ref _commitBlockedUntil)) return false;

        int pending = Interlocked.Exchange(ref _pendingSinceCommit, 0);
        var watch = Stopwatch.StartNew();
        bool ok = TantivyApi.Commit();
        watch.Stop();
        Volatile.Write(ref _lastCommitMs, (int)watch.ElapsedMilliseconds);
        /* commit（含段合并）本质上是"写索引"的一部分：只算 add_document 会漏掉
         * 建索引时最贵的那一段，分段数字就会自相矛盾（各段之和远小于墙钟）。 */
        if (Volatile.Read(ref _building) == 1) AddMs(ref _flushMs, watch.ElapsedMilliseconds);
        if (ok)
        {
            _problem = "";
            /* 只有"一次就成"才把失败计数清零。靠重开重放救回来的那批仍然说明索引目录
             * 有问题 —— 清了熔断就永远不触发，于是每批都"失败一次 + 重开一次 492 MB 索引"，
             * CPU 一直被这个循环吃掉（见 ReopenAndReplayLocked 里的现场）。 */
            Interlocked.Exchange(ref _commitFailStreak, 0);
            Volatile.Write(ref _commitBlockedNoticed, 0);
            Interlocked.Exchange(ref _reopenNoticed, 0);
            /* ★ QA ①（2026-12-12）：提交成功也是"门开着"的证据，补开那本账一起归零 ——
             * 否则一次历史失败留下的"补开暂停"会把之后真需要的补开挡在门外。 */
            Interlocked.Exchange(ref _openFailStreak, 0);
            Volatile.Write(ref _openBlockedUntil, 0);
            Volatile.Write(ref _openBlockedNoticed, 0);
            Volatile.Write(ref _queryOpenRetryAt, 0);
            /* ★ QA ③（2026-12-12）：这批"没进留底清单的 add"（重放预算满时挂起的）
             * 这次提交**已经落盘了** —— 从待定账上放掉，绝不能算丢条。 */
            Interlocked.Exchange(ref _provisionalAdds, 0);
            /* ★ QA ③：短收的尾巴在此之前一直是"待重放"，而这次提交成功了 ——
             * 它们确定没进索引，也没有谁会再写它们，必须在**这一刻**补记丢条
             * （放到 Clear() 之后就找不到它们了）。 */
            CountRetainedGapsLocked();
            /* ★ 2026-12-12：提交成功 = 留底清单里的东西**真的落盘了**，立刻放掉。
             * 健康状态下这个清单只活一个批次的时间（add 完立刻提交），不会常驻。 */
            ForgetPendingReplayLocked();
            Interlocked.Exchange(ref _builtAtTicks, DateTime.Now.Ticks);
            SinceCommit.Restart();
            RefreshCounters(commit: true);
            return true;
        }

        _problem = "提交索引失败：" + TantivyApi.LastError;
        NoteWriteFault(_problem);
        CoreLog.WarnOnce("索引提交失败", _problem);
        NoteCommitFailure();

        /* ★ 2026-12-12：不是原地重试，而是**关掉、换一个 writer、把没落盘的这批重放一遍**。
         *
         * 为什么不能重试同一个 writer：本机实测过，commit 失败之后同一个 writer 再 commit
         * 会返回成功却什么都没写进去 —— 表面全绿、索引缺一大截。而扫描批次路径原来在这里
         * 只做"设 _problem + 把条数加回 pending + 返回 false"，于是后面每一批都喂给那个
         * 死掉的 writer，整轮作废（1.9.1 现场：307,200 条只落 127,873 条）。 */
        if (ReopenAndReplayLocked(null, jsonLegacy) == HealResult.Replayed)
        {
            _problem = "";
            return true;
        }
        Interlocked.Add(ref _pendingSinceCommit, pending);
        return false;
    }

    /// <summary>
    /// 记一次提交失败：30 秒节流的警告 + 连续失败计数 + 熔断。<b>调用方必须持有 <see cref="WriteGate"/>。</b>
    ///
    /// 熔断的现场依据（原样保留，别删）：真机数据目录上每批 commit 都 PermissionDenied
    /// （段文件被外部占用），"失败 → 重开 → 重放"每秒跑一轮，进程稳定烧掉 60% 一个核，
    /// 用户看到的就是"手势和拖拽都失效"。失败 3 次就闭嘴 5 分钟：这期间的批次直接丢
    /// （本来也写不进去），索引保持打开、查询照旧可用。
    /// </summary>
    private static void NoteCommitFailure()
    {
        long now = Environment.TickCount64;
        if (now - Interlocked.Read(ref _commitWarnAt) >= 30000)
        {
            Interlocked.Exchange(ref _commitWarnAt, now);
            CoreLog.Warn("提交索引失败，重开索引后重放这一批：" + TantivyApi.LastError);
        }

        if (Interlocked.Increment(ref _commitFailStreak) >= 3)
        {
            Volatile.Write(ref _commitBlockedUntil, Environment.TickCount64 + 5 * 60 * 1000);
            if (Interlocked.CompareExchange(ref _commitBlockedNoticed, 1, 0) == 0)
            {
                CoreLog.Warn("索引写入连续失败 3 次：暂停写入 5 分钟（查询不受影响），"
                             + "先排查索引目录是不是被杀软/同步盘占着。最后一条错误：" + TantivyApi.LastError);
            }
        }
    }

    /// <summary>
    /// 重开重放的结果。三个值各有**不同的记账义务**，所以不能用一个 bool 表示：
    ///   · <see cref="Replayed"/> —— 这批文档已经落盘。调用方**不许**再记"丢条"；
    ///   · <see cref="NotAttempted"/> —— 根本没去重开（从没打开过索引 / 熔断期内）。
    ///     writer 还是原来那个，留底清单也没动，调用方按原逻辑处理；
    ///   · <see cref="FailedAndCounted"/> —— writer 确实换掉了，但重放没成，清单里那批
    ///     **确定**不在索引里。条数已经在这个方法里如实记进 `_droppedDocs`，
    ///     调用方再加一次就成了重复计数。
    /// </summary>
    private enum HealResult
    {
        Replayed,
        NotAttempted,
        FailedAndCounted,
    }

    /// <summary>
    /// 把现在的 writer 换成一个干净的，再把"没确认落盘的那批"按原顺序重放一遍。
    /// <b>调用方必须已经持有 <see cref="WriteGate"/>。</b>
    ///
    /// 为什么必须换 writer 而不是原地重试：见 <see cref="IsWriterKilledError"/> 上面那段
    /// 现场 —— 死掉的 writer 再 commit 会"成功却什么都没写进去"，表面全绿、索引缺一大截。
    ///
    /// 为什么每次重放都要带上**整个**留底清单而不只是触发这一次的那批：`ipidx_open`
    /// 换掉 writer 时，旧 writer 里所有待提交的文档一起没了。只重放"这一批"等于把之前
    /// 攒的十几批静默扔掉。
    /// </summary>
    /// <param name="extra">
    /// 还没进过 writer 的一批（`FlushBatch` 里 add 直接失败的那批）。已经 add 成功的
    /// 调用方传 null —— 它们已经在留底清单里了。
    /// </param>
    private static HealResult ReopenAndReplayLocked(List<IndexDoc>? extra, bool jsonLegacy)
    {
        /* 熔断期内不重开：见 NoteCommitFailure。 */
        if (Environment.TickCount64 < Volatile.Read(ref _commitBlockedUntil)) return HealResult.NotAttempted;

        /* ★ QA ①（2026-12-12）：补开暂停期内也不重开。这条以前没有，于是永久拒写下
         * 每次 add 失败都会一路走到这里、连发 3 次 `OpenEx` + 收尾 1 次 ——
         * 风暴的另一半在这里（QA 数的 1,377 行里有一部分是这 4 行 × 批数）。
         *
         * **这里只认"门锁着"这一本账，故意不认 `_writerDead`**：重开重放本身就是
         * "换一个 writer"的动作，而 `_writerDead` 是"这一轮建成了没有"的结论 ——
         * 拿结论去挡唯一的出路，会让批次永远停在 pending 上（自检里"并发写入后条目数正确"
         * 就是这么短的：同一个用例方法里前一个断言把 `_writerDead` 立起来，
         * 之后距最后一次写成功又过了 10 秒宽限，于是一次普通的瞬时 commit 失败
         * 不再被重放，200 条留在 pending 里没落盘）。 */
        long now = Environment.TickCount64;
        if (now < Volatile.Read(ref _openBlockedUntil)) return HealResult.NotAttempted;

        /* 从没打开过索引（CLP_NO_INDEX / 原生库缺失 / 夹具还没发布）：没有目录可重开。
         * 别去 OpenEx("") —— 那是一定失败的，只会白写一条误导人的日志。 */
        string dir = TantivyApi.CurrentDir;
        if (dir.Length == 0) return HealResult.NotAttempted;

        /* 快照一份再重放：重放期间 `_pendingOps` 可能被新批次追加（扫描线程在等 WriteGate，
         * 正常情况下等不到，但别把正确性押在"谁先进锁"上）。 */
        var ops = new List<PendingWrite>(_pendingOps.Count + 1);
        ops.AddRange(_pendingOps);
        if (extra != null && extra.Count > 0)
            ops.Add(new PendingWrite { Docs = new List<IndexDoc>(extra) });

        int total = 0;
        foreach (PendingWrite op in ops) total += op.Count;
        int totalAdds = 0;
        foreach (PendingWrite op in ops)
            if (!op.IsDelete) totalAdds += op.Count;
        /* ★ 1.9.3：这里原来有一个 `committedDocs = _docs`（"上一次成功提交时盘上有多少条"），
         * 被当成落盘验证的基线。它有两个毛病：
         *   · `_docs` 只在 `Stats()` 成功时刷新，并发轮里可能停在**别的线程那一批提交之前**；
         *   · 它答的是"上次提交时多少条"，而我们要问的是"**这次 Close 之前**多少条"。
         * 现在基线一律在 `Close()` 之前现场数（见下面的 `landedBase`），这个变量已无用。 */

        string trace = "";
        /* 门已经确定锁着的时候（连续开不起来 ≥ OpenFailStreakForBlock），每轮只**探一次**，
         * 不再连发三次：三次连发是给"第一次开门失败、第二次就好"的瞬时故障留的余量，
         * 而门被占着的时候它只会把 `OpenEx` 次数按三倍烧掉（QA ① 的 1,377 次里
         * 有一大半是这么来的）。只探一次也就把"永久拒写的一轮 ≤ 8 次"钉死了。 */
        int attempts = Volatile.Read(ref _openFailStreak) >= OpenFailStreakForBlock ? 1 : ReopenAttempts;
        /* ★ QA 第四轮（2026-12-12）：落盘不足时**整份再放一遍**，但全局只许一次 ——
         * 这属于"同一批文档的再一次尝试"，不额外烧 `OpenEx`（复用已打开的那个 writer，
         * 重放是"先删后加"幂等的，删了再加不会重）。放开这个闸就等于把重放变成死循环。 */
        bool forcedFullReplay = false;
        /* 删除操作在清单里占的条数：提交它们会让盘上条数**变少**，
         * 落盘验证的下界必须把这部分扣掉（见下面 `expectedGrow` 的推导）。 */
        long deleteOps = Math.Max(0, (long)total - totalAdds);
        /* 每次尝试在 `Close()` 之前现场数一遍的基线（`-1` = 读不到）：只用来量**这一次尝试**的落盘增量。 */
        long landedBase = -1;
        /* ★ QA 复核（1.9.3）：失败分支必须用**第一次尝试之前**的基线，不能用 `landedBase`。
         * 后者是"最后一次尝试 Close 前"的数，已经把前几次 Close 落盘的条数算进去了；
         * 而失败分支的 `atRisk` 是整份 `totalAdds`。两者一配，就会出现
         * "第 1 次 Close 已落 200、后面几次 ReplayOps 失败而 OpenEx 仍成功" ⇒ `grew = 0` ⇒
         * 把已经在盘上的 200 条记成丢条（`盘上 + 丢条 > 计划`，且误写 `Done=false`）。
         * 只会记多不会丢文档，但那是 1.9.1 那个"假丢 ⇒ 整盘重扫"的病，反着犯也不行。 */
        long firstBase = -1;

        for (int attempt = 1; attempt <= attempts; attempt++)
        {
            /* ★ QA 第三轮：重放的"计划 / 实际接收"必须带出来记账（见 ReplayShortfall）。
             * 声明在 if 之前是因为下面用 `&&` 短路串了两次调用，out 参数不能就地声明。 */
            int plannedAdds = 0, acceptedAdds = 0;
            /* ★ 1.9.3（1.9.2 发版后 30 轮压测抓到的静默丢条）：落盘验证的基线必须
             * **在 Close 之前现场数一遍**，不能再借 `_docs`（"上一次成功提交时多少条"）：
             * 那本账在并发轮里可能刚好停在"另一个线程那一批提交之前"，于是
             * `Close()` 落盘的那个 200 会被算成"这批落盘的"。现场数没有这个时间差。
             * 读不到（`-1`）就不许当基线 —— 那样这一轮的落盘验证一律 `measurable = false`。 */
            landedBase = DocsIfKnown();
            /* 只认第一次：即使那次读不到（-1）也不在后几次补，否则会把前一次 Close 的落盘算进去。 */
            if (attempt == 1) firstBase = landedBase;
            TantivyApi.Close();
            int rc = TantivyApi.OpenEx(dir);
            if (rc != 0)
            {
                /* 重开失败本身就说明目录还被占着，直接进下一轮退避。
                 * 记进补开那本账：连续 3 次就暂停补开（<see cref="OpenBlockMs"/>），
                 * 把后续批次的 `OpenEx` 全挡掉
                 * （QA ① 的风暴有一半就发生在这一格）。 */
                NoteOpenFailure(rc, "重开重放");
                trace += $"第{attempt}次重开失败(rc={rc}) ";
                if (attempt < ReopenAttempts) Thread.Sleep(BackoffDelayMs(attempt));
                continue;
            }

            /* ★ 1.9.3：**`skip` 整个取消**（这是 1.9.2 那个静默丢口的正解）。
             *
             * 1.9.2 里这里是 `skip = ReplaySkipAdds(totalAdds, 盘上增量, 基线)`，
             * 判据是"盘上多出来的条数 >= 清单里的 add 条数 ⇒ 整份都在盘上 ⇒ 可以整份跳过"。
             * 30 轮压测第 12 轮的现场把这句判据打穿了：
             *
             * ```
             * 20 → 220（期望 +400，丢条 0 · Done 会写成 true）
             * 最后一次 第 1 次重开+重放成功（重放 400 条，跳过 200 条，实际接收 200 条
             *   〔跳过分母：清单 add 200 · 删除 200 · 基线 220 · 实测增量 200〕）
             * ```
             *
             * `Close()` 确实把那 200 条落了盘（基线 220 → 重开后 420，"实测增量 200"是真的），
             * 于是"整份都在盘上"成立、200 条 add 被整份跳过。**但清单里紧挨着还有 200 条
             * delete**（upsert 的"先删后加"，见 ApplyUpsert 与 RetainForReplayLocked），
             * 而 `ReplayOps` 对 delete 是**无条件执行**的：删掉刚被 Close 落盘的那 200 条，
             * 再把手里的 add 跳过去 —— 净 −200，一条账都没有。
             *
             * 换句话说：`skip` 的前提"这批 add 已经 durable"在 upsert 批次里**永远不成立**，
             * 因为让它们 durable 的那个动作会被同一次重放的 delete 撤销。判据不是不够严，
             * 是**方向错了** —— 它数的是"盘上多了几条"，而重放的动作既有加也有删。
             *
             * 代价换法：`skip = 0` 只是把这 200 条 delete + 200 条 add 重放一遍（重放是
             * 先删后加、幂等的，不会写重），代价是几百次 I/O；跳错一次是静默丢文档、
             * 而且没人会再重放它们。自愈本来就是稀有事件，这点 I/O 不值得为它冒一次静默丢失。 */

            /* 落盘验证的基线与"实测增量"都相对 `landedBase` 算（`-1` = 读不到）。 */
            if (!ReplayOps(ops, jsonLegacy, out plannedAdds, out acceptedAdds, out string stop)
                || !TantivyApi.Commit())
            {
                /* ★ 1.9.4：`stop` 是"删不掉所以没写"这类**带原因**的失败原话（见 ReplayOps）。
                 * 没有原因时（走到这里只是因为 commit 失败）沿用原来的话 ——
                 * 日志里必须能看出这一次到底是"写不进去"还是"删不掉所以不写"。 */
                trace += stop.Length > 0 ? stop : $"第{attempt}次重放未成 ";
                if (attempt < ReopenAttempts) Thread.Sleep(BackoffDelayMs(attempt));
                continue;
            }

            /* ★ QA 第五轮（2026-12-12）：**触发验证与记账必须用同一个分母**。
             *
             * 上一版这里有两个：触发用 `totalAdds − shortfall − deleteOps`，
             * 记账用 `landedOnHeal − skipAdds`（净增）。清单里 delete 条数 ≥ 净增时
             * （watcher 删除、upsert 先删后加都会），前一个归零、后一个仍按整批算缺口 ——
             * "接收 400 / 提交 400"的一轮被记了 400 条丢条（11 轮里 4 次）。
             * 那是**多记**：不藏文档，但 `RoundIncomplete` 拿到假信号，
             * 主路径上就是 `Done=false` + 下次启动整盘重扫 + 状态页写"本轮丢条 400 条"。
             * 与 1.9.1 "什么都没丢却说 Done=true" 是同一个病、反着犯。
             *
             * 现在统一成 `ExpectedGrow = accepted − deleteOps`（下界），
             * 并且**不再**拿 `landedOnHeal − skipAdds` 当净增：被 skip 的文档在
             * `landedBase` 里就已经算进去了（它们本来就 durable），既不在 `submitted` 里
             * 也不在这次 growth 里 —— 减一次是双重惩罚。
             * ★ 1.9.3：`skipAdds` 这个变量已经不存在（`skip` 整个取消，见上面的长注释），
             * 上面两句留作历史；现在的净增口径就是 `landedOnHeal` 本身。
             *
             * 为什么必须数：`add_docs_common`（src/ipidx/src/lib.rs:1348-1376）只在空路径上
             * `continue`，写失败一律 `return -5`（整批失败），所以它**从不短收**；
             * 磁盘被捏住时看到的是"全接收了、只落了一部分"，缺口在 `accepted − landed`，
             * 而 `ReplayShortfall` 量的是 `submitted − accepted` —— 那一格永远是 0。 */
            int shortfall = ReplayShortfall(plannedAdds, acceptedAdds);
            long docsNow = DocsIfKnown();
            /* 测不出（`Stats()` 失败）时 `measurable = false`：这时候既不能验证落盘、
             * 也不能按"盘上一动不动"去记丢条 —— 只记客观已知的接收缺口。 */
            /* ★ 1.9.3：基线读不到（`-1`）时**一律不许测** —— 拿 `0` 当基线会把
             * "盘上**本来就有**的那些条"算成这一轮的落盘增量，直接放过真缺口。 */
            bool measurable = docsNow >= 0 && landedBase >= 0;
            long landedOnHeal = measurable && docsNow > landedBase ? docsNow - landedBase : 0;
            long expectedGrow = ExpectedGrow(plannedAdds, shortfall, deleteOps);

            /* ★ QA 第四轮 ③：**不认这次成功**。这些条还在留底清单里 ——
             * 重放一次就真救得回来。"能救回来却选择记丢了"和"救不回来如实记丢"
             * 是两种性质，前者是 bug，后者才是诚实。
             * 整份再放一遍（幂等，删了再加不会重）。 */
            if (measurable && landedOnHeal < expectedGrow && !forcedFullReplay)
            {
                forcedFullReplay = true;
                int plannedAgain = 0, acceptedAgain = 0;
                if (ReplayOps(ops, jsonLegacy, out plannedAgain, out acceptedAgain, out string stopAgain)
                    && TantivyApi.Commit())
                {
                    plannedAdds = plannedAgain;
                    acceptedAdds = acceptedAgain;
                    shortfall = ReplayShortfall(plannedAdds, acceptedAdds);
                    docsNow = DocsIfKnown();
                    measurable = docsNow >= 0 && landedBase >= 0;
                    landedOnHeal = measurable && docsNow > landedBase ? docsNow - landedBase : 0;
                    expectedGrow = ExpectedGrow(plannedAdds, shortfall, deleteOps);
                }
                /* ★ 1.9.4：整份再放也没成时把原因带出来（删不掉 ⇒ 不写那条）。
                 * 它和下面"落盘不足"是两种原因，日志里必须分得开。 */
                else if (stopAgain.Length > 0) trace += stopAgain;
            }
            if (measurable && landedOnHeal < expectedGrow)
            {
                /* 整份重放也落不全 —— 这时候**真的救不回来了**。不认这次成功，
                 * 把这批留在留底清单里，交给下面的失败分支按"实测差值"（`atRisk - landed`）
                 * 如实记账。那条口径已经是对的，不要动它。
                 * ★ 这一支**也必须落到 CountDroppedLocked**（失败分支里那一句）：
                 * "账记对了、`Done` 照写"是比记账缺口更难的洞 ——
                 * 用户看到的每个字都是"正常"。 */
                trace += $"第{attempt}次落盘不足(应落 {expectedGrow:N0}，实落 {landedOnHeal:N0}) ";
                break;
            }

            RememberOpen(dir);
            Interlocked.Exchange(ref _pendingSinceCommit, 0);
            ForgetPendingReplayLocked();
            /* ★ 第四轮 ④（第五轮统一分母）：成功分支的丢条**按落盘算**。
             *
             * `landedShort` 是"按 `expectedGrow` 这个下界算出来的落盘缺口" ——
             * 触发验证与记账是**同一个数**，所以不可能一边放过、一边记满。
             * `ReplayBooked` 负责把"接收缺口"与"落盘缺口"取 `max`（不双计）
             * 并截到 `plannedAdds`（不许撑破 `盘上 + 丢条 <= 计划`）。 */
            /* ★ QA 第六轮（2026-12-12）：`measurable == false`（`Stats()` 读不到）时
             * **不许算落盘缺口**。那一格 `landedOnHeal` 恒为 0（见上面
             * `measurable && docsNow > landedBase ? … : 0`），于是
             * `ReplayLandedShort(expectedGrow, 0)` 恰好等于 `expectedGrow` ——
             * 「提交 400 · 接收 350 · 删除 0」就会被下面的文案判成"落盘不足"，
             * 打出「应落 350 条、**盘上只多 0 条**」。可那一格压根没读到盘：
             * `0` 是"不知道"被写成了"量出来是 0"。
             * 记账本身不受影响（`ReplayBooked` 在 `!measurable` 时只认接收缺口，
             * 传什么进去都一样），但**日志先撒了个谎** —— 这五个数刚加上就报假数，
             * 比没有这五个数更坏：仪器说谎会把人引到错误的方向。
             * 所以把"不知道"原样传下去：缺口按 0 算，文案落到"短收"那一支，
             * 并在报文里明说"盘上条数读不到"。
             * `landedBranch` 显式带上 `measurable`：以后谁再动上面那句三元，
             * 也不至于让文案自己漂回"盘上只多 0 条"。 */
            int landedShort = measurable
                ? ReplayLandedShort((int)Math.Min(expectedGrow, int.MaxValue), landedOnHeal)
                : 0;
            bool landedBranch = measurable && landedShort > shortfall;
            int booked = ReplayBooked(plannedAdds, shortfall, landedShort, measurable);
            if (booked > 0)
            {
                CountDroppedLocked(booked);
                /* 消息分开写：接收已经满了还说"只接收 N 条"会把人引到错的方向
                 * （QA 第五轮就是靠"接收 == 提交却记了整批"这个形状才发现问题的）。
                 * 测不出时只说客观已知的那一半（接收缺口），落盘那一半一个字都不许编。 */
                NoteWriteFault(landedBranch
                    ? $"索引重放落盘不足：应落 {expectedGrow:N0} 条、盘上只多 {landedOnHeal:N0} 条，"
                      + $"{booked:N0} 条记丢条"
                    : $"索引重放短收：提交 {plannedAdds:N0} 条、只接收 {acceptedAdds:N0} 条，"
                      + $"{booked:N0} 条记丢条"
                      + (measurable ? "" : "（盘上条数基线读不到，只记接收缺口）"));
            }
            /* ★ QA ③（2026-12-12）：这些文档从来没进过丢条账（它们在 writer 里"没确认"时
             * 只挂在留底清单上），所以这里**不加** `_droppedDocs`，只把"救回来多少"
             * 记进口径账，供 `--index-status` 说清"本轮丢条 0 条，另有 M 条已重放补回"。
             * 口径账只算**真的进了索引**的那些：`totalAdds - booked`。 */
            Interlocked.Add(ref _replayedBack, totalAdds - booked);
            Interlocked.Exchange(ref _writeFailStreak, 0);
            Interlocked.Exchange(ref _reopenNoticed, 0);
            Volatile.Write(ref _lastWriteOkMs, Environment.TickCount64);
            Interlocked.Exchange(ref _builtAtTicks, DateTime.Now.Ticks);
            SinceCommit.Restart();
            RefreshCounters(commit: true);
            /* ★ QA ③（2026-12-12）：换 writer 时旧的那批"没进留底清单的 add"
             * （重放预算满时登记的 `_provisionalAdds`）**不在**重放清单里 ——
             * 它们只有"被那次 `Close()` 的 commit 顺手落盘"这一条活路。
             * 所以既不默认丢掉、也不默认救回来，**量一遍**：重放之后再数盘上条数，
             * 超出 `totalAdds` 的那一截才是它们真的落盘的部分，剩下的才记丢条。
             * 这样"补记丢条"与"重放补回"两本账不会同时命中同一批文档。
             * 复用上面那次实测（同一个基线，不再多打一次原生调用）。 */
            long beyondReplay = landedOnHeal > totalAdds ? landedOnHeal - totalAdds : 0;
            long stagedOnHeal = Interlocked.Exchange(ref _provisionalAdds, 0);
            long lostOnHeal = stagedOnHeal > beyondReplay ? stagedOnHeal - beyondReplay : 0;
            if (lostOnHeal > 0)
            {
                CountDroppedLocked(lostOnHeal);
                NoteWriteFault($"索引写入器已换新：另有 {lostOnHeal:N0} 条没进重放清单，且盘上确认没有");
            }
            /* 一次自愈一行（带计数与窗口，见 NoteHeal）：别每个重放步骤打一行 ——
             * 1.9.1 实测一次会话刷了 6458 条同一句话，把 app.log 顶到轮转线，
             * 而轮转是 File.Delete，真正的历史日志被这条噪声删干净了。
             * 第几次尝试、重放了多少、跳过多少、本轮第一次错在哪，这一行里全有。 */
            /* ★ QA 第五轮：**记了丢条就把五个数打在一起**。
             * 「重放 400 条，实际接收 400 条，400 条记丢条」这个形状上一轮是靠
             * 人肉比对两行日志才发现的 —— 把提交 / 接收 / 删除 / 期望净增 / 实测净增
             * 并排打出来，同一个病再犯时一眼就能看出来，不用再反推分母。
             * `booked == 0` 时 `detail` 为空串，成功文案与历史逐字一致。 */
            /* ★ QA 第六轮：`实测净增` 只在**真的量过**时才有数。
             * `measurable == false` 时那个 0 不是"盘上一动不动"，是"读不到"——
             * 打成 `实测净增 0` 等于替日志撒谎（同 `landedShort` 那一处，同一个病）。
             * 打「未测」：不知道就说不知道，这一个字比假数字值钱。 */
            string landedText = measurable ? landedOnHeal.ToString("N0") : "未测";
            string healDetail = booked > 0
                ? $"，（提交 {plannedAdds:N0} · 接收 {acceptedAdds:N0} · 删除 {deleteOps:N0}"
                  + $" · 期望净增 {expectedGrow:N0} · 实测净增 {landedText}）"
                : "";
            NoteHeal(attempt, total - booked, total - booked, booked, healDetail);
            return HealResult.Replayed;
        }

        /* 三次都没成。先把 writer 关掉再重开一个干净的：最后一次可能停在"add 成功、
         * commit 失败"那一格，那个 writer 的待提交内容不可信（见 IsWriterKilledError）。
         * 重开的目的是让后面的写入不至于全变成"索引未打开"——
         * 一个坏批次不该让整块功能停摆。 */
        TantivyApi.Close();
        /* 收尾这次重开也要过**同一道闸**（ShouldTryReopen + 补开暂停）：连续开不起来的时候
         * 再发一次只是多一行噪声。真需要打开时，EnsureOpenLocked / EnsureQueryable 会在
         * 暂停期结束后自己补开（它们看的是同一本账）。 */
        bool tryFinalReopen = Environment.TickCount64 >= Volatile.Read(ref _openBlockedUntil)
                              && ShouldTryReopen(writerDead: false, lastWriteOkMs: 0,
                                                 Environment.TickCount64, WriterDeadGraceMs,
                                                 Volatile.Read(ref _openFailStreak));
        int reopen = tryFinalReopen ? TantivyApi.OpenEx(dir) : -1;
        if (reopen != 0 && tryFinalReopen)
        {
            /* 打不开就退一步，别把索引永久留在"未打开"：目录已经记在
             * `_lastOpenedDir` 里，写路径（EnsureOpenLocked）与查询路径
             * （EnsureQueryable）之后会自己补开 —— QA ① 那轮就是卡在这一格：
             * 这里放弃之后索引一直"未打开"，连原本可搜的 83,578 条也读不到了。 */
            NoteOpenFailure(reopen, "重开重放收尾");
            CoreLog.WarnOnce("索引重开失败",
                "索引重开重放失败后仍打不开索引（rc=" + reopen + "）：" + TantivyApi.LastError
                + "。索引暂时停在未打开，下次写入 / 查询时用 " + dir + " 补开");
        }
        else if (reopen == 0)
        {
            RememberOpen(dir);
            RefreshCounters(commit: false);
        }

        /* ★ QA ③（2026-12-12）：**只记"确定没进盘"的那些**。
         *
         * 原来是按整份清单记 `total`，理由是"宁可多记"。QA 复测证明多记会自相矛盾：
         * `文档总数 386,775 + 丢条 32,087 = 418,862 > 计划 413,847`，多出 **5,015** ——
         * 那 5,015 条被记进了丢条，可它们其实已经被 `Close()` 里那句 `writer.commit()`
         * （src/ipidx/src/lib.rs:1144）落了盘。用户看到"丢了 32,087 条"却又"盘上有 386,775 条"，
         * 两个数字加起来超过文件总数，之后所有基于它们的判断都不可信。
         *
         * 现在按实测差值记账：
         *   · `baseDocs` = 本轮可信基线。★ 1.9.3 起用"每一次尝试在 `Close()` 之前
         *     **现场数**的那个数"（`landedBase`）—— 原来优先 `_docs`（"上一次成功提交时
         *     多少条"），而它在并发轮里可能停在别的线程提交之前，把**别人**刚落盘的条数
         *     算成这一批的（1.9.2 的 200 条静默丢失就是这么被误判成"都落了"）。
         *     现场数不到（`-1`）才退回 `_docsAtRoundStart`；
         *   · `landed` = 重开之后盘上比基线多出来的条数 = 这次真的落了多少；
         *   · `atRisk` = 留在旧 writer 里、没确认落盘的 add 总数（留底清单里的
         *     `totalAdds` + 没进清单的 `_provisionalAdds`）；
         *   · 只有 `atRisk - landed` 才是**确定没进盘**的，记丢条。
         *
         * 恒等式由此成立：`盘上条数 + 丢条 <= 计划条数`（同一批文档只会落在一边）。
         * delete 不并进这本账：删除没落盘的后果是"盘上留着一条旧条目"，
         * 不是"少了一条文档"，记进丢条会把恒等式撑破（它由 <see cref="WriteFaultNote"/> 交代）。
         *
         * 必须现在记账并清空：
         *   · 不记 → 收尾看到"丢条 0、最后一批也成功"，写 Done=true，索引永久缺这一截；
         *   · 不清 → 下一批失败时这批会被再算一次，条数越滚越大（重复计数）。
         * 两步都在 WriteGate 里，中间态不会被收尾读到。 */
        long baseDocs = firstBase >= 0 ? firstBase : Interlocked.Read(ref _docsAtRoundStart);
        long nowDocs = CurrentDocCount();
        long grew = nowDocs > baseDocs ? nowDocs - baseDocs : 0;
        long staged = Interlocked.Exchange(ref _provisionalAdds, 0);
        long atRisk = atRiskIsOverflow(totalAdds, staged);
        long landed = grew > atRisk ? atRisk : grew;
        long lostAdds = atRisk - landed;
        if (lostAdds > 0)
        {
            CountDroppedLocked(lostAdds);
            NoteWriteFault($"索引写入器已换新但重放失败：{lostAdds:N0} 条没落盘（{trace.Trim()}）");
        }
        ForgetPendingReplayLocked();
        CoreLog.WarnOnce("索引重开重放失败",
            $"索引写入器换了 {attempts} 次都没救回来：{trace.Trim()}"
            + (lostAdds > 0 ? $"，{lostAdds:N0} 条记入丢条"
                            : (atRisk > 0 ? "，但盘上条数显示它们已经落盘，不记丢条" : "")));
        return HealResult.FailedAndCounted;
    }

    /// <summary>`totalAdds + staged`（不溢出）。收尾记账用，见 <see cref="ReopenAndReplayLocked"/>。</summary>
    private static long atRiskIsOverflow(int totalAdds, long staged)
        => totalAdds + Math.Max(0, Math.Min(staged, long.MaxValue - totalAdds));

    /// <summary>
    /// 重放这批 add **本该换来多少净增**（纯函数口径，见 <see cref="ReopenAndReplayLocked"/>）。
    ///
    /// QA 2026-12-12 第五轮：这里以前有两个分母 —— 触发落盘验证用
    /// `totalAdds − shortfall − deleteOps`，记账用 `landedOnHeal − skipAdds`（净增）。
    /// 清单里 delete 条数 ≥ 净增时（watcher 删除、upsert 先删后加都会）前者归零、
    /// 后者仍按整批算缺口，于是"接收 400 / 提交 400"的一轮被记了 **400 条丢条**
    /// （11 轮里出现 4 次，`171/0` 全过、`20 → 420` 也对 —— 纯粹是假丢）。
    ///
    /// 现在两边共用一个量：`accepted − deleteOps`。取**下界**：
    /// delete 实际没删掉东西时真实 growth 会大于它，那时不报缺口。
    /// 宁可少记一笔，也不许再假丢 —— 假丢的代价是 `Done=false` + 整盘重扫 + 状态页撒谎。
    ///
    /// ## 为什么"取 0 不取负数"（QA 第六轮补钉子）
    ///
    /// 这个量直接进 `landedOnHeal < expectedGrow` 这个触发条件。回负数时
    /// `0 < -5` 为假 ⇒ 放过（这一步恰好是对的），但它同时会被拿去算
    /// `ReplayLandedShort(expectedGrow, landed)` —— 那里 `planned &lt;= 0` 回 0，
    /// 于是"删除吞掉全部净增"的一轮会走到"没有应落的"那一格。两个坑都不许踩：
    /// 负数会让 `盘上 + 丢条 &lt;= 计划` 的恒等式失去意义（负数抵账），
    /// 而 `deleteOps &gt; accepted`（清单里删得比加得多）在被草稿成 `long` 之前
    /// 就是 `accepted − deleteOps &lt; 0`。归零是唯一同时安全的选择。
    ///
    /// 三条钉子（`--only=LogThrottle` ⑰）把这三格钉住：
    /// `(400, 0, 0) = 400`、`(400, 0, 400) = 0`、`(400, 0, 500) = 0`。
    /// 参数是 `plannedAdds / shortfall / deleteOps`（`accepted = planned − shortfall`）：
    /// team-lead 那张表里的 `(400, 400)` 在这里写作 `(400, 0, 400)`。
    /// 之所以 `internal` 而不是 `private`：自检要能钉住它（见 `SelfTest.LogThrottle.cs`）——
    /// 上一轮它只在 `ReplayBooked` 的四格里被**间接**兜住，没人直接量过它。
    /// </summary>
    internal static long ExpectedGrow(int plannedAdds, int shortfall, long deleteOps)
    {
        long accepted = (long)plannedAdds - shortfall;
        if (accepted <= 0) return 0;
        return accepted > deleteOps ? accepted - deleteOps : 0;
    }

    /// <summary>
    /// 盘上到底有多少条 —— **测不出时回 -1**（<see cref="CurrentDocCount"/> 回 0，
    /// 而 0 和"索引是空的"长得一模一样，不能用来做落盘验证）。
    ///
    /// 为什么非要这个区分：落盘验证的结论会直接变成丢条数，进而决定 `Done` 写不写。
    /// 把"读不到"当成"一条都没有"，会凭空记出"丢了整批"；把它当成"都落了"，
    /// 又会把真实的缺口咽下去。两条都不许，所以第三个状态必须存在。
    ///
    /// ★ 1.9.3：它曾经有一个"同源但用途相反"的兄弟（`DurableAddsLocked`，答"能不能跳过"），
    /// 那个兄弟已经被删掉 —— "盘上多了 N 条"既不能证明"清单前 N 条在盘上"，
    /// 也不能证明"后 201 条没落盘"，拿它做跳过判据时 200 条就是这样静默没的（见 ReopenAndReplayLocked）。
    /// </summary>
    private static long DocsIfKnown()
    {
        IndexStats stats = TantivyApi.Stats();
        return stats.Ok ? stats.Docs : -1;
    }

    /// <summary>
    /// 唯一的删除出口：删干净回 true，删不掉回 false（原话留在 <see cref="_deleteError"/>）。
    ///
    /// 为什么把"删不掉"做成一个**必须被处理**的返回值，而不是像 1.9.3 那样
    /// `if (&lt; 0) WarnOnce(...)` 就继续：删除失败之后继续 add，append-only 的索引里就是
    /// **同一路径两条** —— 搜索结果两条一模一样、`stats().docs` 虚高、索引体积一路涨，
    /// 而那是**永久**的（没有哪一步会回头把它合掉）。这条风险在 1.9.3 的交付说明里
    /// 只写成了文档待办，用户原话："那这个问题为什么不修呢？一起修啊！"
    ///
    /// 重试 <paramref name="attempts"/> 次是廉价的一半对策：杀软/同步盘的占用是瞬时的，
    /// 同一批里再发一次往往就过了（本机现场 `PermissionDenied` 一秒内自愈）。
    /// 剩下的一半由调用方决定（重放里"不写"、纯删除里"排进重试队列"）。
    /// </summary>
    private static bool TryDeletePaths(IReadOnlyList<string> paths, int attempts = 2)
    {
        if (paths == null || paths.Count == 0) return true;
        int tries = attempts < 1 ? 1 : attempts;
        for (int i = 0; i < tries; i++)
        {
            /* 自检注入：只影响自检进程，生产路径从不写 `_deleteFaultLeft`。
             * 注入也算一次"尝试"—— 这样 `attempts = 2` 的语义（连试两次）不会被注入改写。 */
            if (Volatile.Read(ref _deleteFaultLeft) > 0)
            {
                Interlocked.Decrement(ref _deleteFaultLeft);
                _deleteError = "注入的删除失败（自检）";
                continue;
            }
            if (TantivyApi.DeletePaths(paths) >= 0)
            {
                _deleteError = "";
                return true;
            }
            _deleteError = TantivyApi.LastError;
            if (_deleteError.Length == 0) _deleteError = "ipidx_delete 返回失败但没有原话";
        }
        return false;
    }

    /// <summary>
    /// 把删不掉的路径排进重试队列（下一次写入前**在 add 之前**再删一遍）。
    /// <b>调用方必须持有 <see cref="WriteGate"/>。</b>
    ///
    /// 只用于**纯删除**：upsert 里那条删除绝对不能排队 —— 排队意味着"以后把它删掉"，
    /// 而 upsert 的 add 已经放弃了，删掉旧条目之后这个路径就**一条都不剩**（文档消失），
    /// 那比留着旧版本糟得多。
    /// </summary>
    private static void QueueRetryDelete(IReadOnlyList<string> paths)
    {
        int added = 0;
        foreach (string path in paths)
        {
            if (string.IsNullOrEmpty(path)) continue;
            if (_retryDeletes.Contains(path)) continue;                  // 已经在队列里，不重复记
            if (_retryDeletes.Count >= RetryDeleteMax)
            {
                Interlocked.Increment(ref _staleOverflow);
                continue;
            }
            if (_retryDeletes.Add(path)) added++;
        }
        if (added > 0) Interlocked.Add(ref _staleQueued, added);
    }

    /// <summary>
    /// 重试队列：把上一次删不掉的路径再删一遍。成功就清账，失败就原样留着。
    /// <b>调用方必须持有 <see cref="WriteGate"/>，且必须排在本次写入的任何 add 之前。</b>
    ///
    /// "排在 add 之前"是 tantivy 的语义要求（`delete_term` 只吃它之前的 add）。
    /// 一次只试一遍：这一段在写热路径上，不能为了几条幽灵条目把每批写入都拖成两倍。
    ///
    /// ## 为什么"删掉了就立刻清账"，而不是等提交成功再清
    ///
    /// 两个坏处都真实存在，只能选轻的那个：
    ///   · 现在这样（删除**被 writer 接收**就清）：万一接下来那次提交失败，
    ///     这条删除可能没落盘，幽灵再活一轮、账上却是 0。它最坏只是"多一条搜得到
    ///     的旧条目"，而且下一次真正的 upsert / 重扫 / 重建都会再清一遍；
    ///   · 留在队列里等下一次：队列会在**每次**写入前重发同一批删除，而一条
    ///     迟到的 `delete_term` 会把它之后 add 进去的同路径文档一起删掉 ——
    ///     那是**文档消失**，比幽灵重得多。
    /// 所以清账宁可早、不可晚；没清干净的部分交给 `Close()`（它内部会 commit）与重扫。
    /// </summary>
    private static void DrainRetryDeletes()
    {
        if (_retryDeletes.Count == 0) return;
        var paths = new List<string>(_retryDeletes);
        if (!TryDeletePaths(paths, attempts: 1)) return;      // 还是删不掉：账不清零，下次再来
        _retryDeletes.Clear();
        Volatile.Write(ref _staleQueued, 0);
    }

    // ─────────────────── 按目录前缀删除（TD-10）───────────────────
    //
    // 缺陷现场：把一个文件夹改名（或者删掉一个非空目录）之后，`ReadDirectoryChangesW` 只报
    // **目录那一条**记录。旧代码想用"在旧路径上枚举子树"把它补齐 —— 而旧路径那时已经不存在了，
    // 枚举恒为空。结果：目录自己那条记录被删掉，底下**所有文件**的记录留在索引里、
    // 路径还是旧的 —— 用户搜得到这些文件，点开是"文件不存在"，直到 6 小时校准或整根重扫。
    //
    // 现在换一条不需要磁盘的路：`pathid` 是 raw 文本字段、值就是**小写全路径**
    // （src/ipidx/src/lib.rs:1215），所以"整棵子树"在词条字典上就是一个字典序区间，
    // Rust 侧 `ipidx_delete_prefix` 一次 `RangeQuery` 删干净。

    /// <summary>
    /// 目录前缀的归一化：**去空白 → 分隔符统一成 '\' → 去掉尾部所有 '\' → 补回恰好一个 '\' → 小写**。
    /// 纯函数，自检逐格钉住（<c>D:\a</c> / <c>D:\a\</c> / <c>D:\a\\</c> / 大小写混写 / 空串）。
    ///
    /// 为什么必须补尾部分隔符：`pathid` 存的是完整路径，`d:\a` 既是目录 `a` 自己那条记录，
    /// 又是 `d:\ab\...` 的字面前缀。不补分隔符，改 `D:\a` 的名会把 `D:\ab\` 整棵树一起删掉。
    ///
    /// 返回 null = 这条输入**不该**做前缀删除：
    ///   · 空串 / 只有分隔符 —— 空前缀在词条字典上等于"整个索引"，一次误传就是清库；
    ///   · 盘根（<c>D:</c> 归一化之后就是它）—— 一次能删掉几十万条，而 watcher 永远报不出
    ///     盘根本身（根目录的变更不在自己的监视范围里）。真要整盘清，那是整根重扫的场景。
    /// Rust 侧 `prefix_key` 有同一道闸（判据是同一份，不是"两边各写一个"）。
    /// </summary>
    internal static string? NormalizePrefix(string? dir)
    {
        if (string.IsNullOrWhiteSpace(dir)) return null;
        string p = dir.Trim().Replace('/', '\\').TrimEnd('\\');
        if (p.Length == 0) return null;
        if (p.Length == 2 && p[1] == ':' && char.IsLetter(p[0])) return null;   // 盘根
        return p.ToLowerInvariant() + "\\";
    }

    /// <summary>
    /// 归一化前缀的**紧**上界（Rust 侧 `RangeQuery` 的 <c>Bound::Excluded</c>）。纯函数，自检钉格。
    ///
    /// 为什么是"最后一个字符 +1"而不是拼一个 <c>'\u{10FFFF}'</c>：归一化保证了前缀以
    /// <c>'\'</c>(U+005C) 结尾，+1 就是 <c>']'</c>(U+005D)，这个上界**紧得不能再紧** ——
    /// 以 prefix 开头的字符串一定 `<` 它，不以 prefix 开头的字符串一定 `>=` 它。
    /// 拼 U+10FFFF 的写法会对"名字里真的含 U+10FFFF"的路径漏删，而紧上界不依赖这个假设。
    ///
    /// C# 这一份**不参与生产写入**（生产只把前缀交给 Rust，上界在 Rust 里算）。
    /// 留在这里是因为它是这条删除的判据本身，必须在自检里逐格可见、可断 ——
    /// 两边写错任何一格都会表现成"改名之后旧文件搜得到"或"隔壁目录整棵消失"。
    /// </summary>
    internal static string PrefixUpperBound(string prefix)
    {
        if (string.IsNullOrEmpty(prefix)) return "";
        char last = prefix[prefix.Length - 1];
        /* 走不到（归一化保证结尾是 '\'）：留着是为了"万一将来有人放宽归一化"也不抛异常、
         * 也不返回一个比 lower 还小的上界（那会把区间变成空的，删除静默失效）。 */
        if (char.IsSurrogate(last) || last == char.MaxValue) return prefix + '\uFFFF';
        return prefix.Substring(0, prefix.Length - 1) + (char)(last + 1);
    }

    /// <summary>
    /// <paramref name="path"/> 是不是在 <paramref name="prefix"/> 这棵子树**里面**（不含目录自己那条记录）。
    /// <b><paramref name="prefix"/> 必须是 <see cref="NormalizePrefix"/> 的结果。</b>
    ///
    /// "不含自己"是刻意的：`d:\a` 这条目录记录不带尾部分隔符，它不落在 `d:\a\` 这个区间里 ——
    /// 所以删一个目录时**必须"精确删 + 前缀删"两条都发**，缺一条就留下一条指向旧路径的目录记录。
    /// </summary>
    internal static bool IsUnderPrefix(string path, string prefix)
        => path.Length > prefix.Length && path.StartsWith(prefix, StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// 按目录前缀删整棵旧子树（唯一出口）。删干净回 true，删不掉回 false（原话留在 <see cref="_deleteError"/>）。
    ///
    /// 与 <see cref="TryDeletePaths"/> 同一套纪律：注入也算一次尝试、失败重试
    /// <paramref name="attempts"/> 次、失败原话进 <see cref="_deleteError"/>。
    /// 为什么也必须"重试 + 必须被处理"：删不掉的前缀背后是**整棵**幽灵子树，
    /// 那不是"少一条"，而是用户改完名之后搜出来一堆打不开的文件（TD-10 的症状本身）。
    /// </summary>
    private static bool TryDeletePrefix(string prefix, int attempts = 2)
    {
        if (string.IsNullOrEmpty(prefix)) return true;
        int tries = attempts < 1 ? 1 : attempts;
        byte[] json = System.Text.Encoding.UTF8.GetBytes(JsonSerializer.Serialize(new[] { prefix }));
        for (int i = 0; i < tries; i++)
        {
            /* 自检注入：与 TryDeletePaths 共用同一个计数器（见 _deleteFaultLeft 的注释）。 */
            if (Volatile.Read(ref _deleteFaultLeft) > 0)
            {
                Interlocked.Decrement(ref _deleteFaultLeft);
                _deleteError = "注入的删除失败（自检）";
                continue;
            }
            /* 边界情况要挡住：dll 还没跟着换（旧构建里没有 `ipidx_delete_prefix`）时
             * P/Invoke 会抛 `EntryPointNotFoundException`。那不能让监视线程带着异常走掉，
             * 也不能假装删成功 —— 记成删除失败，走重试账与日志（下一次换上新 dll 就好了）。 */
            try
            {
                if (NativeDeletePrefix(json, (nuint)json.Length) >= 0)
                {
                    _deleteError = "";
                    return true;
                }
                _deleteError = TantivyApi.LastError;
            }
            catch (Exception ex)
            {
                _deleteError = "ipidx_delete_prefix 调用失败：" + ex.Message;
                CoreLog.WarnOnce("索引前缀删除不可用", _deleteError);
            }
            if (_deleteError.Length == 0) _deleteError = "ipidx_delete_prefix 返回失败但没有原话";
        }
        return false;
    }

    /// <summary>
    /// 把删不掉的目录前缀排进重试队列（下一次写入前**在 add 之前**再删一遍）。
    /// <b>调用方必须持有 <see cref="WriteGate"/>。</b>
    ///
    /// "排在 add 之前"在这里比精确删除更硬：一条迟到的前缀删除会把这期间**新增**到该目录下的
    /// 文档一起吃掉（`delete_query` 只吃它之前的 add）。所以清账纪律与
    /// <see cref="DrainRetryDeletes"/> 完全一致：**被 writer 接收就立刻清账**，宁可早、不可晚。
    /// </summary>
    private static void QueueRetryPrefix(string prefix)
    {
        if (string.IsNullOrEmpty(prefix)) return;
        if (_retryPrefixes.Contains(prefix)) return;
        /* 队列必须有上界（与 _retryDeletes 同一条理由：系统性失败时不能跟着次数一直长）。
         * 溢出的那一条不排队 —— 它有日志与写故障行，剩下的交给 6 小时校准 / 整根重扫。 */
        if (_retryPrefixes.Count >= RetryDeleteMax) return;
        _retryPrefixes.Add(prefix);
    }

    /// <summary>
    /// 前缀重试队列：把上一次删不掉的前缀再删一遍。成功就清账，失败就原样留着。
    /// <b>调用方必须持有 <see cref="WriteGate"/>，且必须排在本次写入的任何 add 之前。</b>
    /// 一次只试一遍（理由同 <see cref="DrainRetryDeletes"/>：这一段在写热路径上）。
    /// </summary>
    private static void DrainRetryPrefixes()
    {
        if (_retryPrefixes.Count == 0) return;
        var prefixes = new List<string>(_retryPrefixes);
        var still = new List<string>(prefixes.Count);
        foreach (string prefix in prefixes)
            if (!TryDeletePrefix(prefix, attempts: 1)) still.Add(prefix);
        /* 只把还删不掉的留下：这一轮删成功的必须清账，否则它们会在**每一次**写入前重发一遍，
         * 而迟到的前缀删除会吃掉那时候才新增进来的文件（见 QueueRetryPrefix）。 */
        _retryPrefixes.Clear();
        foreach (string prefix in still) _retryPrefixes.Add(prefix);
    }

    /// <summary>
    /// 按原顺序把一批写操作重放到**当前** writer 上。任一步失败就停（后面的顺序已经不可信）。
    ///
    /// 每个 add 之前都先按路径删一遍：这一步让重放**幂等**。没有它，重放就有了一个
    /// 无法回避的两难 —— `Close()` 里的 `writer.commit()` 可能已经把待提交的文档落盘，
    /// 整份重放就写重（append-only，搜索里两条一样的）；不整份重放又会在
    /// "Close 也没救回来"时丢一整批。先删后加两头都对：真落过盘的被删掉再补一次，
    /// 没落盘的删不到东西、照常加进去。这与 upsert 的"先删后加"是同一个道理
    /// （见 <see cref="ApplyUpsert"/>：那不是优化，是正确性）。
    ///
    /// ## ★ 1.9.4：那个"删除失败不算致命"的说法是**错的**，已删掉
    ///
    /// 1.9.3 这里写的是"删除失败不算致命：最多多出一条同路径的旧条目"，
    /// 然后 `WarnOnce` 一句就照加。两件事都不成立：
    ///   · "最多多出一条"里那个"多"是**永久**的 —— append-only，没有任何一步会合掉它；
    ///   · 它不是"一条旧条目"那么无害：同一路径两条意味着每次搜索都看到重复项，
    ///     而且**没有任何一本账**记录这件事（`--index-status` 全绿、`Done=true`）。
    ///
    /// 现在删不掉就**不 add**，本次尝试立刻失败（<paramref name="stop"/> 带回原话）。
    /// 为什么选"少"而不是"多"：
    ///   · "少"这一侧**有账** —— 调用方走失败分支，按 `atRisk - landed` 的实测差值记丢条
    ///     （见 <see cref="ReopenAndReplayLocked"/>），恒等式 `盘上 + 丢条 <= 计划` 照样成立；
    ///   · "少"这一侧**有修** —— `droppedDocs > 0` ⇒ `Done=false` ⇒ 下次启动重扫；
    ///   · "多"那一侧两个都没有：账上是干净的，盘上是脏的，而且永远不会自己好。
    ///
    /// 单条 delete op 删不掉则**不中断**整份清单（后面没有 add 依赖它，中断只会让
    /// 后面的文档也无谓地丢）：排进重试队列 + 记进"可能残留"那本账。
    ///
    /// ## ★ QA 2026-12-12（第三轮）：短收不是成功
    ///
    /// `AddDocsBinary` / `AddDocs` 返回的是**接收条数**。旧写法只判 `&lt; 0`：
    /// 磁盘被持续捏住时它短收（`0 &lt;= got &lt; docs.Count`），这里却继续写后面的 op、
    /// 照样 `return true`，调用方于是宣布"重放成功" —— QA 现场两次"重放 400 条成功"，
    /// 盘上只多 201 / 2 条，那 199 / 398 条连账都没有。
    ///
    /// 所以现在通过 <paramref name="plannedAdds"/> / <paramref name="acceptedAdds"/>
    /// 把"计划 / 实际接收"如实回报给调用方**去记账**。
    /// **故意不在这里记丢条**：`return false` 之后调用方会走失败分支，那里用
    /// "盘上实测差值"（`atRisk - landed`）把同一批算了一遍；两处都记就双计，
    /// `盘上 + 丢条 <= 计划` 立刻破。
    /// `got &lt; 0` 仍然立刻 `return false`（它之后那个 op 的顺序已经不可信）。
    /// </summary>
    /// <param name="ops">留底清单的快照（按发生顺序）。</param>
    /// <param name="jsonLegacy">true = 走 JSON 入口（`ipidx_add_docs`），只有夹具构建用得到。</param>
    /// <param name="plannedAdds">这次真正提交给 writer 的 add 条数。</param>
    /// <param name="acceptedAdds">writer 实际接收的 add 条数（短收时小于 <paramref name="plannedAdds"/>）。</param>
    /// <param name="stop">没走完时的原话（进了 <c>trace</c>，最终落进日志与 `_writeFault`）。</param>
    private static bool ReplayOps(List<PendingWrite> ops, bool jsonLegacy,
                                  out int plannedAdds, out int acceptedAdds, out string stop)
    {
        plannedAdds = 0;
        acceptedAdds = 0;
        stop = "";
        /* 上一次删不掉的旧条目先补删 —— 必须排在整个清单之前（见 DrainRetryDeletes）。 */
        DrainRetryDeletes();
        /* TD-10：前缀重试账同样排在清单之前（见 DrainRetryPrefixes / QueueRetryPrefix）。 */
        DrainRetryPrefixes();

        /* 这份清单里所有 add 的路径。删不掉时**这些路径不许进重试队列** ——
         * 队列只删不加（见 QueueRetryDelete）：upsert 批次里 delete 与 add 是同一批路径，
         * 排队等于"过一会儿把它们删掉、但没人再加回来"，那个文件就从索引里彻底消失，
         * 比留着旧版本糟得多。它们由"整份重放"和失败分支的实测差值兜着。 */
        HashSet<string>? addPaths = null;
        foreach (PendingWrite op in ops)
        {
            if (op.IsDelete) continue;
            addPaths ??= new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (IndexDoc doc in op.Docs) addPaths.Add(doc.Path);
        }

        foreach (PendingWrite op in ops)
        {
            if (op.Count == 0) continue;
            if (op.IsPrefixDelete)
            {
                /* 前缀删除的重放：同样是"删不掉方向为多"。后面没有 add 依赖它（这些前缀
                 * 底下的文档这一批本来就不该出现），所以不中断清单，排进前缀重试账。 */
                foreach (string prefix in op.Prefixes)
                {
                    if (TryDeletePrefix(prefix)) continue;
                    QueueRetryPrefix(prefix);
                    NoteWriteFault($"重放前缀删除失败（{_deleteError}）：{prefix} 下的旧条目还在索引里，"
                                   + "已排进重试队列（这些路径可能仍搜得到）");
                    CoreLog.WarnOnce("索引重放前缀删除失败",
                        "重放前缀删除失败：" + _deleteError + "，下一次写入前再删一遍");
                }
                continue;
            }
            if (op.IsDelete)
            {
                /* 删不掉 = 这条旧条目还在索引里（方向是"多"，不是"少"）。
                 * 后面没有 add 依赖它，所以不中断清单；能排队的排队，让下一次写入前再删。 */
                if (!TryDeletePaths(op.Paths))
                {
                    var toRetry = new List<string>(op.Paths.Count);
                    foreach (string path in op.Paths)
                        if (addPaths == null || !addPaths.Contains(path)) toRetry.Add(path);

                    if (toRetry.Count > 0) QueueRetryDelete(toRetry);
                    NoteWriteFault(toRetry.Count > 0
                        ? $"重放删除失败（{_deleteError}）：{toRetry.Count:N0} 条旧条目还在索引里，"
                          + "已排进重试队列（这几个路径可能仍搜得到）"
                        : $"重放删除失败（{_deleteError}）：{op.Paths.Count:N0} 条旧条目还在索引里，"
                          + "清单里还要 add 回来，不排队（由整份重放兜着）");
                    CoreLog.WarnOnce("索引重放删除失败",
                        "重放删除失败：" + _deleteError + "，下一次写入前再删一遍");
                }
                continue;
            }

            List<IndexDoc> docs = op.Docs;

            var paths = new List<string>(docs.Count);
            foreach (IndexDoc doc in docs) paths.Add(doc.Path);

            /* ★ 1.9.4：删不掉就**不许 add**（理由见方法头那段）。 */
            if (!TryDeletePaths(paths))
            {
                stop = $"第{op.Count}条 add 前的删除失败（{_deleteError}）：宁可不写也不写重 ";
                return false;
            }

            int got = AddBatch(docs, jsonLegacy);
            if (got < 0) return false;

            /* 先记账再判短收：短收的这批**顺序没坏**（writer 收了前 got 条），
             * 所以不中断，继续写后面的 op —— 中断只会让后面的文档也无谓地丢。 */
            plannedAdds += docs.Count;
            acceptedAdds += Math.Min(got, docs.Count);
        }
        return true;
    }

    /// <summary>
    /// 把一批刚交给 writer 的写操作记进留底清单（commit 成功后才清）。
    /// <b>调用方必须持有 <see cref="WriteGate"/>。</b>
    ///
    /// 超预算时**这一批直接放弃留底**并如实记账，而不是继续攒：一旦要重开，它就注定
    /// 回不来。宁可现在就把它记成"丢条"（收尾会因此拒绝写 Done=true、下次启动重扫），
    /// 也不能等到重放时才发现少了一截却没账。内存上限的取值依据见 <see cref="PendingDocsMax"/>。
    /// </summary>
    /// <param name="acceptedAdds">
    /// 这一批里 `AddDocsBinary` 实际接收了多少条（`n &lt; 0` 时调用方根本不会走到这里）。
    /// **整批都要留底**：重开那一步的 `Close()` 可能把待提交的文档落盘、也可能没落，
    /// 只有重开之后数一遍才知道它们落没落盘。
    /// 这个数只用来记"有多少条压根没进过 writer"（<see cref="PendingWrite.NotAccepted"/>），
    /// 供 commit 一次就成时补记丢条。传 &lt; 0 = 全部都被接收。
    /// </param>
    private static void RetainForReplayLocked(List<IndexDoc>? adds, List<string>? deletes, int acceptedAdds = -1)
    {
        int retained = 0;
        foreach (PendingWrite op in _pendingOps) retained += op.Count;
        int incoming = (adds?.Count ?? 0) + (deletes?.Count ?? 0);
        if (incoming == 0) return;

        if (ReplayBudgetExceeded(retained, incoming))
        {
            /* ★ QA ③（2026-12-12）：这一批的 add **已经进了 writer**（调用方是在 add 成功之后
             * 才来留底的），能不能落盘取决于**下一次提交**，所以此刻还不能记丢条 ——
             * 记早了会和"提交成功"重复命中同一批文档（盘上有、丢条也有），
             * 恒等式 `盘上 + 丢条 <= 计划` 立刻破掉。
             * 先挂在 `_provisionalAdds` 上，由两个结算点收口：
             *   · 提交成功 → 放掉（确实落盘了）；
             *   · 重开重放 → 按实测差值结算（见 ReopenAndReplayLocked 的失败分支）。
             * delete 不并进这本账：删除没落盘的后果是"盘上留着一条旧条目"，不是少一条文档。 */
            int unstaged = adds?.Count ?? 0;
            if (unstaged > 0) Interlocked.Add(ref _provisionalAdds, unstaged);
            NoteWriteFault($"索引重放缓冲已满（{retained:N0}/{PendingDocsMax:N0}）："
                           + $"这一批 {unstaged:N0} 条没留底，能否落盘看下一次提交"
                           + (deletes != null && deletes.Count > 0
                               ? $"，另有 {deletes.Count:N0} 条删除同样没留底" : ""));
            CoreLog.WarnOnce("索引重放缓冲已满",
                $"重放缓冲已满（{retained:N0}/{PendingDocsMax:N0} 条），新批次不再留底："
                + $"{unstaged:N0} 条 add 先挂起，等下一次提交确认是否真的落盘");
            return;
        }

        if (deletes != null && deletes.Count > 0)
        {
            /* 删除必须排在它对应的 add 之前 —— 这就是 upsert 的原语义，
             * 也是 `delete_term` 的 opstamp 语义要求（只吃它之前 add 进去的文档）。 */
            _pendingOps.Add(new PendingWrite { IsDelete = true, Paths = new List<string>(deletes) });
        }
        if (adds != null && adds.Count > 0)
        {
            int notAccepted = acceptedAdds < 0 ? 0 : Math.Max(0, adds.Count - acceptedAdds);
            _pendingOps.Add(new PendingWrite
            {
                Docs = new List<IndexDoc>(adds),
                NotAccepted = notAccepted,
            });
        }
    }

    /// <summary>放掉留底清单。<b>调用方必须持有 <see cref="WriteGate"/>。</b></summary>
    private static void ForgetPendingReplayLocked() => _pendingOps.Clear();

    /// <summary>
    /// 提交。失败时**换一个 writer**、把没落盘的那批重放一遍（见 <see cref="CommitLocked"/>）——
    /// 直接重试同一个 writer 会"返回成功却什么都没写进去"，这是 Windows 上杀软瞬时占住
    /// `.store` 时最容易踩的坑。
    /// </summary>
    internal static bool Flush(bool force)
    {
        lock (WriteGate)
        {
            if (Volatile.Read(ref _pendingSinceCommit) == 0 && !force) return true;
            return CommitLocked();
        }
    }

    /// <summary>删掉路径（watcher 报删除时用）。</summary>
    internal static void Delete(IReadOnlyList<string> paths)
    {
        Touch();
        /* 休眠时不写：watcher 已经停了，这些路径会在下次唤醒的目录快照 diff 里补上。 */
        if (Volatile.Read(ref _lazy) == 1 && Volatile.Read(ref _started) == 0) return;
        ApplyDelete(paths);
    }

    /// <summary>
    /// 删掉一个目录**底下所有**已索引条目（TD-10：改名 / 删目录之后清整棵旧子树）。
    ///
    /// 谁调它：<see cref="QbarIndexWatcher"/> 见到 `FILE_ACTION_REMOVED` /
    /// `FILE_ACTION_RENAMED_OLD_NAME` 时。**目录自己那条记录不在这里删** —— 它不带尾部分隔符，
    /// 不落在前缀区间里（见 <see cref="IsUnderPrefix"/>），由同批次的精确删除负责。
    /// 两条必须成对出现，缺一条就留下一堆指向旧路径的条目。
    ///
    /// 休眠/未启动时直接跳过，与 <see cref="Delete"/> 同一条纪律：那时 watcher 已经停了，
    /// 这些条目会在下一次唤醒的目录快照 diff / 整根重扫里被处理掉。
    /// </summary>
    internal static void DeletePrefix(string dir)
    {
        Touch();
        if (Volatile.Read(ref _lazy) == 1 && Volatile.Read(ref _started) == 0) return;
        ApplyDeletePrefix(dir);
    }

    internal static void Upsert(IReadOnlyList<string> paths)
    {
        Touch();
        if (Volatile.Read(ref _lazy) == 1 && Volatile.Read(ref _started) == 0) return;
        ApplyUpsert(paths);
    }

    /// <summary>
    /// **唯一**的写入入口：给定一批路径 → 去重 → 收集文档 → 在**同一次** <see cref="WriteGate"/>
    /// 里先按 `pathid` 删旧条目、再 add 新文档。
    ///
    /// 为什么 delete 与 add 必须同锁：它们分成两次 `lock` 的时候，watcher 线程与校准线程
    /// 可以正好插在中间 —— 结果是"删了又加、加完又被删"，索引里留下一条幽灵或者干脆少一条。
    /// tantivy 是 append-only：同一路径 add 两次就是**两条文档**（搜索结果里出现两条一样的、
    /// `stats().files` 虚高、索引体积一路涨），所以"先删后加"不是优化，是正确性。
    ///
    /// 为什么必须去重：`ReadDirectoryChangesW` 对一次写操作会同时报 ADDED 与 MODIFIED；
    /// 目录被整棵搬入时 <see cref="QbarIndexWatcher"/> 补出来的子树也会与批次里已有的条目重叠。
    /// 同一路径在批次里出现两次 → 两次 delete + 两次 add → 两条同路径文档。
    /// 去重用 <see cref="StringComparer.OrdinalIgnoreCase"/>：Windows 路径不分大小写。
    ///
    /// 返回写入条数（0 = 没有一条是有效路径）。
    /// </summary>
    private static int ApplyUpsert(IReadOnlyList<string> paths)
    {
        if (paths == null || paths.Count == 0) return 0;

        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var docs = new List<IndexDoc>(paths.Count);
        var stale = new List<string>(paths.Count);
        foreach (string path in paths)
        {
            if (string.IsNullOrEmpty(path)) continue;
            if (!seen.Add(path)) continue;
            try
            {
                bool isDir = Directory.Exists(path);
                var info = new FileInfo(path);
                if (!isDir && !info.Exists) continue;
                if (isDir && QbarRoots.Skip(Path.GetFileName(path))) continue;
                long size = isDir ? 0 : info.Length;
                int day = isDir ? 0 : QbarSyntaxValues.ToDay(info.LastWriteTime);
                stale.Add(path);
                docs.Add(MakeDoc(path, isDir, size, day, 0));
            }
            catch (Exception ex) { CoreLog.Swallow(ex, "增量写入索引"); }
        }
        if (docs.Count == 0) return 0;

        bool ok;
        lock (WriteGate) { ok = ApplyAndCommitLocked(docs, stale); }
        if (!ok)
        {
            _problem = "增量写入失败：" + TantivyApi.LastError;
            CoreLog.WarnOnce("索引增量写入失败", _problem);
            /* 提交失败、重开也失败时，writer 已经被 Close() 掉了（CurrentDir 变空）。
             * 这时 _ready 仍是 1：Describe()/--index-status 照旧报"N 个文件、建索引于 …"一切正常，
             * 而之后每一批写入都会失败、每次搜索都回"索引未打开" —— 用户看到的是
             * "搜索突然什么都搜不到，但状态页说索引好好的"。把 ready 清掉，让状态说实话，
             * 也让下一次启动走 OpenIndexWithRecovery 的自愈分支。 */
            if (TantivyApi.CurrentDir.Length == 0)
                Interlocked.Exchange(ref _ready, 0);
            return 0;
        }
        /* 这里**不再**刷新 builtAt / 计数：这一批可能还没提交（ApplyAndCommitLocked
         * 只在攒够时才提交），统计要在真正 commit 之后才准。刷新挪进了 CommitLocked。 */
        /* 正文索引跟着文件名索引的增量走：同一个文件变了，两边都要更新。
         * 放这里而不是 watcher 里，是因为校准 / 整根重扫 / 快照 diff 也走这条入口，
         * 只在 watcher 挂一次会漏掉"停机期间改过的文件"。 */
        ContentIndex.NotifyChanged(stale);
        return docs.Count;
    }

    /// <summary>**唯一**的删除入口：去重后在一次 <see cref="WriteGate"/> 里删完并提交。</summary>
    private static int ApplyDelete(IReadOnlyList<string> paths)
    {
        if (paths == null || paths.Count == 0) return 0;

        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var unique = new List<string>(paths.Count);
        foreach (string path in paths)
        {
            if (string.IsNullOrEmpty(path)) continue;
            if (!seen.Add(path)) continue;
            unique.Add(path);
        }
        if (unique.Count == 0) return 0;

        bool ok;
        lock (WriteGate) { ok = ApplyAndCommitLocked(new List<IndexDoc>(0), unique); }
        if (!ok)
        {
            _problem = "删除索引条目失败：" + TantivyApi.LastError;
            CoreLog.WarnOnce("索引删除失败", _problem);
            return 0;
        }
        ContentIndex.NotifyDeleted(unique);
        return unique.Count;
    }

    /// <summary>
    /// 前缀删除的入口层：归一化 → 在同一次 <see cref="WriteGate"/> 里删完（**不一定**当场提交，
    /// 判据与 <see cref="ApplyDelete"/> 一样交给 <see cref="ShouldCommit"/>）。
    ///
    /// 返回 1 = 这条前缀被接受、0 = 归一化拒了它 / 删除失败（原话已经进 <see cref="_problem"/> 与日志）。
    /// 为什么返回值这么粗：前缀删除删掉多少条在 commit 之前根本不可知（见 Rust 侧注释），
    /// 编一个数字出来只会让上层错以为它有精确的条数。
    /// </summary>
    private static int ApplyDeletePrefix(string dir)
    {
        string? prefix = NormalizePrefix(dir);
        if (prefix == null) return 0;

        bool ok;
        lock (WriteGate) { ok = ApplyDeletePrefixLocked(prefix); }
        if (!ok)
        {
            _problem = "按目录前缀删除失败：" + _deleteError;
            CoreLog.WarnOnce("索引按目录前缀删除失败", _problem);
            return 0;
        }
        /* 正文索引这一侧**不动**：它按路径精确删除（ContentIndex.NotifyDeleted 的队列形状），
         * 没有前缀删除能力。这是本轮修完之后仍然存在的残留缺口，已写进交付说明 ——
         * 不在这里假装通知它一条"前缀"（那会被当成一个文件路径，什么也删不掉）。 */
        return 1;
    }

    /// <summary>
    /// 在**已经持有** <see cref="WriteGate"/> 的前提下删掉一棵旧子树。
    ///
    /// 顺序与 <see cref="ApplyAndCommitLocked"/> 严格一致，三处都必须一样：
    ///   1. 熔断期内直接放弃（这一段跑在写线程上，撞同一堵墙只会烧 CPU）；
    ///   2. 先看索引还在不在（`EnsureOpenLocked`），watcher 的批次是最容易碰上
    ///      "上一轮写坏、索引停在未打开"的那条路；
    ///   3. **两个重试账都排在这次删除之前**（它们都是删除，没有依赖后面 add 的东西）。
    ///
    /// 失败时的处置与纯删除一样（不是 upsert 那种"不写"）：排进前缀重试队列 + 记写故障。
    /// 理由同 <see cref="QueueRetryDelete"/>：这里没有 add 要保护，"不写"什么都保护不了，
    /// 而留着不删的后果正是 TD-10 那个症状（整棵幽灵子树）。
    /// </summary>
    private static bool ApplyDeletePrefixLocked(string prefix)
    {
        if (Environment.TickCount64 < Volatile.Read(ref _commitBlockedUntil)) return false;

        EnsureOpenLocked("按目录前缀删除前");

        /* ★ tantivy 的 opstamp 语义：`delete_query` 只吃它**之前**的 add。
         * 两个重试账里都是删除，把它们排在这里不会误伤谁；
         * 而排到本次写入之后就会被这一批新加的文档吃掉。 */
        DrainRetryDeletes();
        DrainRetryPrefixes();

        if (!TryDeletePrefix(prefix))
        {
            NoteWriteFault($"按目录前缀删除失败（{_deleteError}）：{prefix} 下的旧条目还在索引里，已排进重试队列");
            QueueRetryPrefix(prefix);
            return false;
        }

        /* 留底：重开重放时这条前缀删除必须跟着重放。不留的话，一次 commit 失败换 writer
         * 就会把这次清理整份丢掉 —— 旧子树在索引里复活，而账上一切正常。 */
        RetainPrefixForReplayLocked(prefix);

        int pending = Interlocked.Add(ref _pendingSinceCommit, 1);
        if (!ShouldCommit(pending, incremental: true)) return true;
        return CommitLocked();
    }

    /// <summary>
    /// 把一条前缀删除记进留底清单。<b>调用方必须持有 <see cref="WriteGate"/>。</b>
    ///
    /// 预算口径与 <see cref="RetainForReplayLocked"/> 同一套（<see cref="ReplayBudgetExceeded"/>）：
    /// 超预算就如实记一笔写故障，不硬塞。**不记"丢条"**：前缀删除没留底最坏的后果是
    /// "旧子树还在索引里"（方向是"多"），不是"少了一条文档" —— 记进丢条会让
    /// `盘上 + 丢条 <= 计划` 这条恒等式与 `Done` 一起说谎。
    /// </summary>
    private static void RetainPrefixForReplayLocked(string prefix)
    {
        int retained = 0;
        foreach (PendingWrite op in _pendingOps) retained += op.Count;
        if (ReplayBudgetExceeded(retained, 1))
        {
            NoteWriteFault($"索引重放缓冲已满（{retained:N0}/{PendingDocsMax:N0}）："
                           + $"前缀删除「{prefix}」没留底，重开重放时这条清理会丢（旧子树可能还在索引里）");
            CoreLog.WarnOnce("索引重放缓冲已满",
                $"重放缓冲已满（{retained:N0}/{PendingDocsMax:N0} 条），前缀删除不再留底："
                + "若这一批走上重开重放，旧子树可能留在索引里，等下一次校准 / 重扫清理");
            return;
        }
        _pendingOps.Add(new PendingWrite
        {
            IsPrefixDelete = true,
            Prefixes = new List<string> { prefix },
        });
    }

    /// <summary>
    /// 已经有文档在手（不必再 stat 一遍）时的幂等写入：按路径删旧条目 + 加新文档 + 提交。
    /// 整根重扫走这条；全量重建不走（索引目录刚清空，删是白费）。
    /// </summary>
    private static void ApplyUpsertDocs(List<IndexDoc> docs, bool jsonLegacy = false)
    {
        if (docs.Count == 0) return;
        var stale = new List<string>(docs.Count);
        foreach (IndexDoc doc in docs) stale.Add(doc.Path);

        bool ok;
        lock (WriteGate) { ok = ApplyAndCommitLocked(docs, stale, jsonLegacy); }

        /* **先清空，再判成败** —— 顺序不能反。
         *
         * 以前 `docs.Clear()` 写在 `if (!ok) return;` 之后，于是写入失败时这一批
         * 就留在列表里不清：调用方 `ScanRoot` 继续往同一个 batch 里塞，下一次
         * `batch.Count >= BuildBatchDocs` 又调进来、又失败、又不清 …… 批次越滚越大。
         * 计数路径上表现不出来（每次只多 2 万条），但一旦进入"commit 连续失败 →
         * 熔断 5 分钟"的状态，这 5 分钟里每一批都失败、每一批都不清，
         * 列表跟着目录树一起长 —— 2026-11-25 那次工作集冲到 5 GB 就是这么来的。
         *
         * 清空的语义是对的：失败时这批文档本来就已经丢了（`_problem` 记了原因），
         * 留着它们不会让数据回来，只会让内存跟着目录树涨。 */
        docs.Clear();

        if (!ok)
        {
            _problem = "重扫写入失败：" + TantivyApi.LastError;
            CoreLog.WarnOnce("索引重扫写入失败", _problem);
            return;
        }
        ContentIndex.NotifyChanged(stale);
    }

    /// <summary>
    /// 在**已经持有** <see cref="WriteGate"/> 的前提下：删旧条目 → 加新文档 →
    /// **攒够才**提交（判据见 <see cref="ShouldCommit"/>）。
    ///
    /// 为什么 commit 必须留在锁里：commit 一旦失败，writer 里待提交的文档就已经被取走了
    /// （D62）。如果锁只包到 add，另一个线程的 commit 会把**我的**这一批一起取走 ——
    /// 它成功了、我这边却什么都没提交上，于是"两个线程各写 200 条"最后只有 200 条。
    /// 把提交收进锁里，这一批的"删 + 加 + 提交"才是原子的。
    ///
    /// 为什么可以不再每批提交：见方法体里那段（上游 commit = 关 channel + join 全部
    /// worker + 重开；删除是 opstamp 语义，同批内 d2 能正确吃掉 a1）。
    ///
    /// commit 失败时把这一批重新 add 一遍再提交一次：还持有原始文档的正是这一层，
    /// 重试的责任在这里（Rust 层重试只会提交出一个空索引）。
    /// </summary>
    /// <param name="jsonLegacy">
    /// true = 走 JSON 入口（ipidx_add_docs）。只有夹具构建用它：
    /// 那条 ABI 必须留着且被真实用到，否则它坏了没人知道。
    /// </param>
    private static bool ApplyAndCommitLocked(List<IndexDoc> docs, List<string> stale, bool jsonLegacy = false)
    {
        /* 熔断期内直接丢批次：这一段在写线程上，不能让它一直烧 CPU 去撞同一堵墙。 */
        if (Environment.TickCount64 < Volatile.Read(ref _commitBlockedUntil)) return false;

        /* ★ QA ①（2026-12-12）：进写之前先看索引还在不在（同 FlushBatch）。
         * watcher 的增量批次是最容易碰上"上一轮写坏、索引停在未打开"的那条路：
         * 它每 1.5 秒就来一次，不补开的话用户改个文件名永远搜不到。 */
        EnsureOpenLocked("增量写入前");

        /* ★ 1.9.4：上一次删不掉的旧条目先补删。必须排在下面所有 add 之前 ——
         * tantivy 的 `delete_term` 只吃它之前的 add，排到后面会把这一批刚加的一起删掉。 */
        DrainRetryDeletes();
        /* ★ TD-10：前缀删除的重试账同理，而且更硬 —— 一条迟到的前缀删除会吃掉这期间
         * 新增到该目录下的**所有**文档（见 QueueRetryPrefix）。位置一样：所有 add 之前。 */
        DrainRetryPrefixes();

        if (stale.Count > 0 && !TryDeletePaths(stale))
        {
            /* ★ 1.9.4：删不掉旧条目就**不许 add**。
             *
             * 1.9.3 这里写的是"删不掉最多是同一路径两条，写不进去才是没有 —— 留痕后继续"。
             * 前半句说反了主次：`add` 出去的那一条会和旧条目**永久**并存（append-only，
             * 没有任何一步会回头合掉），用户看到"每个文件都出现两遍"，而账上全绿；
             * 而"这一批没写进去"是有账（`_problem` → `--index-status` 退出码 1）、
             * 也有下一次的（watcher 再报一次 / 校准 / 重扫都会重走这里，那时删除通常已经能过）。
             *
             * 纯删除（`docs` 为空）走另一条路：没有 add 要保护，"不写"保护不了什么，
             * 该做的是**排进重试队列**，见 QueueRetryDelete 里那句"为什么 upsert 不能排队"。 */
            NoteWriteFault(docs.Count == 0
                ? $"删除索引条目失败（{_deleteError}）：{stale.Count:N0} 条旧条目还在索引里，已排进重试队列"
                : $"删除旧索引条目失败（{_deleteError}）：这一批 {docs.Count:N0} 条没写"
                  + "（写下去就会和旧条目同时存在、搜出两条），下一次写入再试");
            CoreLog.WarnOnce("删除旧索引条目失败",
                "删除旧索引条目失败：" + _deleteError + (docs.Count == 0 ? "，已排进重试队列" : "，这一批不写"));
            if (docs.Count == 0) QueueRetryDelete(stale);
            return false;
        }
        int added = 0;
        if (docs.Count > 0)
        {
            added = AddBatch(docs, jsonLegacy);
            if (added < 0) return false;
        }
        /* ★ 2026-12-12：留底。"删旧 + 加新"都已经进了 writer，但还没落盘 —— commit
         * 一旦失败，writer 会被整个换掉（见 ReopenAndReplayLocked），没留底就等于把
         * 这一批静默扔掉。delete 排在前、add 排在后，与 upsert 的原语义一致。
         *
         * ★ QA ③：整批都留（`added` 条也已接收），`added` 只用来记"有多少条没进过
         * writer"。为什么不能只留尾巴：重开那一步的 `Close()` 内部会 `writer.commit()`
         * （src/ipidx/src/lib.rs:1144），它可能把这一批真的落了盘、也可能没落 ——
         * 只留尾巴等于赌"它一定落了盘"，赌输一次就是整批消失。重放侧改成
         * "先按路径删一遍再 add"（幂等），所以留整批不会写重。 */
        RetainForReplayLocked(docs, stale, added);

        /* ── 攒着，不再每批提交 ────────────────────────────────────────
         *
         * 上游的 `commit` 不是"刷一下缓冲区"：它是
         * `prepare_commit` → 关掉文档 channel → **join 全部索引 worker**
         * → 再逐个 `add_indexing_worker()` 重开（index_writer.rs:620-651），
         * 然后才落 meta。watcher 每 1500 ms 出一批，改造前每批一次 commit
         * = 每 1.5 秒把整组 worker 拆了重建一遍，反过来又保证不了"批内原子"。
         *
         * 现在 delete_term / add_document 只入队，提交节流统一交给
         * `ShouldCommit`（CommitBatchDocs / CommitIntervalMs / MinDocsForTimedCommit
         * 三个常量，和扫描路径共用同一套）。
         *
         * 放宽到"攒够再提"仍然是对的，因为 tantivy 的删除是 opstamp 语义：
         * `delete_term` 只影响它**之前**的 add（index_writer.rs:686-700）。
         * 同一路径在一个窗口里 upsert 两次 → d1,a1,d2,a2，d2 会吃掉同批里的 a1，
         * 最后只剩 a2；结果和"每批一提交"完全一致。 */
        int pending = Interlocked.Add(ref _pendingSinceCommit, Math.Max(added, 0) + stale.Count);
        if (!ShouldCommit(pending, incremental: true)) return true;

        /* ★ 2026-12-12：提交与自愈都收进 CommitLocked 了。
         *
         * 以前这里自己写了一段"失败 → 关掉 → 重开 → 重放这一批"的循环，而扫描批次路径
         * （CommitLocked 的唯一另一个调用方）**没有**对应的逻辑 —— 同一次故障，增量路径
         * 能自愈、扫描路径整轮作废。现在两条路走同一份实现：换 writer、按原顺序重放
         * 留底清单、成功才返回 true（失败计数只在"一次就成"时清零，熔断照旧）。 */
        if (CommitLocked(jsonLegacy)) return true;

        /* 走到这里 = 自愈也没救回来（CommitLocked 里已经重开重放最多三次）。留痕就够了：
         *   · 熔断期内 → 这批本来也写不进去；
         *   · writer 已换新但重放失败 → 条数已在 ReopenAndReplayLocked 里如实记过；
         *   · 从没打开过索引 → 没东西可重放。
         * 这里**不许**再补一笔丢条：重复记账会让"自愈成功"的一轮被判成"丢过条"。 */
        return false;
    }

    /// <summary>一批文档写进去：默认二进制，夹具构建要 JSON 时传 true。</summary>
    private static int AddBatch(List<IndexDoc> docs, bool jsonLegacy)
        => jsonLegacy ? TantivyApi.AddDocs(docs) : TantivyApi.AddDocsBinary(docs);

    // ─────────────────────────── 查询 ───────────────────────────

    /* ★ v1.7.75：查询入口统一先"唤醒"。
     *
     * 按需模式下索引在空闲时是关着的；用户一敲字就走这里：记一次使用时间，
     * 没就绪就唤醒 + 最多等 1.2 秒。等待发生在**后台查询线程**上（Qbar 用 Task.Run
     * 调这里），不会卡界面。等不到就先返回空 —— 下一拍（用户还在打字）索引已经打开，
     * 结果自然出来，不会出现"永远搜不到"。
     */
    private static IndexSearchResult Query(Func<IndexSearchResult> run)
    {
        Touch();
        if (!Ready)
        {
            EnsureAwake("search");
            /* 冷打开一次要几秒（打开 300MB 索引 + 目录快照 diff）。等在这里的
             * 是 Qbar 的后台查询线程，不是界面线程；等到了就能一次给出结果，
             * 否则用户会看到"第一次搜没结果、再打一个字才出来"。 */
            WaitReady(4_500);
            /* ★ QA ①（2026-12-12）：唤醒之后仍然是"不就绪"，说明这一轮建索引没成、
             * 索引被留在了"未打开"（worker 已退出，没人会再来开它）。这时候用户敲字
             * 看到的是 0 条 —— 而盘上那份索引其实还在。查询侧自己补开一次：
             * 只读、不看熔断、不动 `_writerDead`，自检进程里是空操作。 */
            if (!Ready) EnsureQueryable("查询前");
        }
        return TantivyApi.IsAvailable ? run() : Unavailable();
    }

    internal static IndexSearchResult Search(IndexQuery query, int limit)
        => Query(() => TantivyApi.Search(query, limit));

    internal static IndexSearchResult PinyinSearch(IndexQuery query, int limit)
        => Query(() => TantivyApi.PinyinSearch(query, limit));

    internal static IndexSearchResult FuzzySearch(IndexQuery query, int limit)
        => Query(() => TantivyApi.FuzzySearch(query, limit));

    private static IndexSearchResult Unavailable()
        => new() { Ok = false, Error = TantivyApi.StatusText };

    // ─────────────────────────── 统计 / 状态 ───────────────────────────

    private static void LoadStats(QbarPhase phase)
    {
        RefreshCounters(commit: false);
        Volatile.Write(ref _starting, 0);
        Interlocked.Exchange(ref _builtAtTicks, DateTime.Now.Ticks);
        Volatile.Write(ref _ready, 1);
        Volatile.Write(ref _awake, 1);       // 按需模式：从这一刻起算"醒着"
        Touch();
        SetStatusFromCounts(phase);
    }

    private static void RefreshCounters(bool commit)
    {
        IndexStats stats = TantivyApi.Stats();
        if (stats.Ok)
        {
            Interlocked.Exchange(ref _docs, stats.Docs);
            Interlocked.Exchange(ref _files, stats.Files);
            Interlocked.Exchange(ref _dirs, stats.Dirs);
            Interlocked.Exchange(ref _indexBytes, stats.Bytes);
            if (!commit) Volatile.Write(ref _ready, stats.Files > 0 ? 1 : 0);
            MaybeSuggestCompact(stats);
        }
    }

    /// <summary>
    /// "已就绪"这一类状态的尾巴：条数。**数字走 Loc.Culture**，
    /// 否则英文界面上会同时出现 `1,234 files` 和 `1,234 个文件` 两种写法。
    /// </summary>
    private static void SetStatusFromCounts(QbarPhase phase)
    {
        long files = Interlocked.Read(ref _files);
        long dirs = Interlocked.Read(ref _dirs);
        SetPhase(phase, files > 0
            ? Localization.Loc.F("{0} 个文件、{1} 个目录",
                files.ToString("N0", Localization.Loc.Culture),
                dirs.ToString("N0", Localization.Loc.Culture))
            : Localization.Loc.T("还没有可搜的文件"));
    }

    /// <summary>
    /// 一次性界面提示的出口（App 启动时挂到 <c>AppHost.Notify</c>）。
    /// null = 没有界面（命令行 --index-status / 自检进程），此时只留日志。
    /// </summary>
    internal static Action<string>? NotifySink { get; set; }

    private static int _noticeShown;

    /// <summary>同一个问题只提示一次：启动路径上 Start() 会被多个入口调到，重复弹是噪音。</summary>
    private static void NoticeOnce(string message)
    {
        if (Interlocked.Exchange(ref _noticeShown, 1) != 0) return;
        try { NotifySink?.Invoke(message); }
        catch (Exception ex) { CoreLog.Swallow(ex, "提示文件索引不可用"); }
    }

    private static int _compactHintShown;

    /// <summary>
    /// 「索引可压缩」提示（T3，2026-12-03）。
    ///
    /// 背景：删掉的文档只有段合并才会真正从磁盘上消失，而本项目为了避开合并内存爆掉，
    /// 把 `del_docs_ratio_before_merge` 留在 1.0（不按删除比例触发合并）。
    /// 两者叠加就是"删了很多文件，索引目录一点也不变小"，用户完全看不出来 ——
    /// 索引层不告诉界面，界面就没有任何话可讲。
    ///
    /// 现在 `ipidx_stats` 直接给 `deleted` / `live_percent`，这里只在"删除占比够高、
    /// 绝对量也够多"时提示一次（不是每次启动都弹）。
    /// </summary>
    private static void MaybeSuggestCompact(IndexStats stats)
    {
        if (!stats.Ok || !stats.ShouldSuggestCompact) return;
        if (Interlocked.Exchange(ref _compactHintShown, 1) != 0) return;

        string message = $"文件索引里有 {stats.Deleted:N0} 条已删除记录（存活 {stats.LivePercent}%），"
                       + $"占用 {stats.Bytes / 1024.0 / 1024.0:0} MB。可在设置里重建索引来释放空间。";
        CoreLog.Info("[索引] " + message);
        try { NotifySink?.Invoke(message); }
        catch (Exception ex) { CoreLog.Swallow(ex, "提示索引可压缩"); }
    }

    /// <summary>查询诊断用的一行摘要。</summary>
    internal static string Describe()
    {
        if (!TantivyApi.IsAvailable) return "索引库不可用（" + TantivyApi.StatusText + "）";
        if (Building) return _status;

        /* 自愈过就要说出来：`问题` 那一栏记的是"本轮第一次失败的原话"，
         * 只看它的话用户会以为索引一直是坏的（见 HealNote）。 */
        string heal = HealNote;

        /* ★ 2026-12-13：叙述一律走 <see cref="DescribeWriteFault"/>（纯函数，自检钉住）。
         * 以前这里 `unfinished = Problem.Length > 0 ? Problem : WriteFaultNote;` ——
         * 只要**报过一次错**就说"本轮没建完"，而 2026-12-13 那一轮报错 26 次、
         * 每次都自愈、一条没丢、`Done=true`：摘要里却写着
         * `（本轮没建完：写入索引失败：… An index writer was killed.）`。
         * 那一句话是假的，而且它和状态行"索引已就绪"直接打架。 */
        string verdict = DescribeWriteFault(DroppedDocs, ReplayedBackDocs, HealCount,
                                           CurrentPhase, WriteFaultNote, LastHealText);

        if (!Ready)
            return _status + (Problem.Length == 0 ? "" : "（" + Problem + "）")
                   + (heal.Length == 0 ? "" : " · " + heal)
                   + (verdict.Length == 0 ? "" : " · " + verdict);

        /* 正文交给纯函数：那一行是"用户读到的唯一一句总结"，自检要能拿固定输入钉住它，
         * 不能只能靠"跑一遍真索引再看"来验（那验不出措辞回退）。 */
        return DescribeSummary(FileCount, DirCount, IndexBytes, BuiltAt,
                               DroppedDocs, ReplayedBackDocs, HealCount, CurrentPhase,
                               Problem, WriteFaultNote, LastHealText);
    }

    /// <summary>
    /// 索引摘要那一行的**纯函数**部分（`--index-status` 的 `摘要:` / 自检钉住的那一句）。
    ///
    /// ## 为什么必须拆成纯函数
    ///
    /// ★ 2026-12-13（team-lead 复述的隐患）：这一行最容易在两个方向退回去 ——
    ///   · 自愈且 `Done=true` 的轮次又被写成"本轮没建完"（08:50 现场就是这样，
    ///     一边"索引已就绪"一边"本轮没建完：索引已达上限…"，自相矛盾）；
    ///   · 真丢条/真没建成时反过来被抹平成"索引可用"（2026-12-11 的 58% 静默丢失）。
    /// 两种退化的共同点是**只有跑真索引才看得见**，而真索引要等 100 秒、还要撞配额、
    /// 还要看杀软脸色 —— 靠人眼守不住。所以把这一行变成"输入 → 文本"的纯函数，
    /// 自检拿现场那批数字直接钉（见 `TestQbarSummaryLine`）。
    ///
    /// ## 措辞的两条硬规矩
    ///
    /// 1. "本轮没建完"这三个字**只给真的没建成**（丢过条 / 状态在失败族）。`Done=true`
    ///    已经写下去的轮次，哪怕中途自愈 26 次、哪怕撞了配额，都不许用这三个字 ——
    ///    撞配额那种"索引不全"如实写在括号里，但不冒充"没建完"。
    /// 2. 摘要里只放**短结论**（`索引建立失败` / `本轮丢条 N 条`），不搬整段原话：
    ///    原话已经在 `问题:` / `首次报错原话:` 那两行逐字写过了，摘要是"一行读完"的地方，
    ///    再搬一遍只会让这一行涨到一千多字、谁都不读（2026-12-13 09:06 那份报告就是这样）。
    /// </summary>
    internal static string DescribeSummary(long files, long dirs, long bytes, DateTime builtAt,
                                           long droppedDocs, long replayedBack, int healCount,
                                           QbarPhase phase, string problem, string writeFault,
                                           string lastHeal = "")
    {
        problem ??= "";
        string counts = $"{files:N0} 个文件 / {dirs:N0} 个目录 · {bytes / 1024.0 / 1024.0:0.0} MB · "
                        + "建索引于 " + builtAt.ToString("yyyy-MM-dd HH:mm:ss");

        /* ★ QA ①（2026-12-12）：**就绪 ≠ 这一轮建成过**。写坏之后被补开的那一份，
         * 盘上还有 N 条可搜，但这一轮确实没建完（丢过条 / 状态不可搜）。
         * 两件事必须同时出现在一行里：只报"就绪"会让用户以为一切都好（下次启动
         * 发现又少一截），只报"失败"又会让他以为搜不到了。
         *
         * ★ 2026-12-13：判据从"有没有原话"改成 <see cref="WriteFaultIsRealLoss"/>
         * ——「报过错」与「真的亏了」是两件事，混用会把完全成功的轮次说成没建完。
         * `写坏过但补回来了` 那种轮次仍然要说出来，只是交给 `DescribeWriteFault`
         * 的结论（自愈叙述），不再冒充"没建完"。 */
        if (WriteFaultIsRealLoss(droppedDocs, phase))
        {
            string why = droppedDocs > 0
                ? "本轮丢条 " + droppedDocs.ToString("N0") + " 条"
                : StatusZh(phase);
            counts += "（本轮没建完：" + why + "）";
        }
        else if (problem.Length > 0)
        {
            /* 撞配额 / 索引不全：提示照旧出现，但**不许**套"本轮没建完"——
             * 这一轮 `Done=true` 确实写下去了，说自己没建完就是假话。 */
            counts += "（" + problem + "）";
        }

        string verdict = DescribeWriteFault(droppedDocs, replayedBack, healCount, phase,
                                           writeFault, lastHeal);
        if (verdict.Length > 0) counts += " · " + verdict;
        return counts;
    }

    // ─────────────────────────── 校准 / watcher ───────────────────────────

    private static void StartWatchers(string[] roots, CancellationToken token, int generation)
    {
        try
        {
            /* 盘根（C:\ / D:\）**不整盘挂监视**，只挂用户真正会动的那些目录。
             *
             * 为什么：QbarRoots 会把包含关系折叠掉，所以本机的 roots 实际只剩
             * `C:\` 和 `D:\` 两条 —— 等于"监视整台机器的每一次文件写入"。
             * 实测（本机）：主进程稳定 1.4~1.8 个核、索引段每几秒合并一轮，
             * 而事件里绝大多数是编译中间产物、Temp、日志、浏览器缓存这些
             * 用户根本不会去搜的东西。这些噪声还会把钩子回调和滚动帧定时器一起拖慢，
             * 用户体感就是"整个软件都卡"。
             *
             * 覆盖面不受影响：盘根的内容首次建索引时已经全量入库，之后每 6 小时的
             * 校准会把漏掉的补上；日常真正会变的那几个目录仍然实时监视。 */
            var watch = new List<string>(roots.Length + 8);
            bool hasDriveRoot = false;

            foreach (string root in roots)
            {
                bool isDriveRoot;
                try { isDriveRoot = string.Equals(Path.GetPathRoot(root), root, StringComparison.OrdinalIgnoreCase); }
                catch { isDriveRoot = false; }

                if (isDriveRoot) { hasDriveRoot = true; continue; }   // 盘根本身不挂
                watch.Add(root);
            }

            if (hasDriveRoot)
            {
                /* 用户目录与 shell 文件夹：这些才是"日常会变、而且用户会去搜"的地方。 */
                foreach (string? candidate in UserishDirs())
                {
                    if (string.IsNullOrEmpty(candidate)) continue;
                    try { if (Directory.Exists(candidate)) watch.Add(candidate); } catch { }
                }
            }

            /* 去重 + 去掉被其它目录包含的那些（同一片子树挂两遍会双份事件）。 */
            var final = new List<string>(watch.Count);
            foreach (string dir in watch)
            {
                bool covered = false;
                foreach (string exist in final)
                {
                    if (QbarRoots.IsSameOrUnder(dir, exist)) { covered = true; break; }
                }
                if (!covered) final.Add(dir);
            }
            if (hasDriveRoot)
                CoreLog.Info($"索引监视：盘根不整盘挂监视，改挂 {final.Count} 个用户目录（其余靠 6 小时校准兜底）");

            /* ★ G-04：onDirty 必须捕获**本轮自己的** token 与 generation（v1.7.97）。
             *
             * 以前 MarkDirtyAndRescan 是直接传方法组进去的，它在真正跑起来之后才去读
             * `Volatile.Read(ref _cts)` —— 重建期间 StartCore 已经换过 _cts，于是
             * "上一轮遗留的脏目录重扫"会拿着**新一轮**的 token 继续 Flush(force:true)，
             * 与 TryClearIndex 删段文件并发 → 留下一份 meta 引用已删段文件的半删目录。
             * 在闭包里捕获就锁死了"这一趟重扫属于哪一轮"。 */
            QbarIndexWatcher.Start(final.ToArray(), token, OnWatcherBatch,
                root => MarkDirtyAndRescan(root, token, generation));
        }
        catch (Exception ex)
        {
            CoreLog.Swallow(ex, "启动目录监视");
            _problem = "目录监视启动失败：" + ex.Message;
        }
    }

    /// <summary>用户会真正会动的那些目录（用户目录、桌面、文档、下载、图片、视频、Public）。</summary>
    private static IEnumerable<string?> UserishDirs()
    {
        yield return Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        yield return Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory);
        yield return Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments);
        yield return Environment.GetFolderPath(Environment.SpecialFolder.MyPictures);
        yield return Environment.GetFolderPath(Environment.SpecialFolder.MyVideos);
        string profile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        if (profile.Length > 0)
        {
            yield return Path.Combine(profile, "Downloads");
            string? parent = Path.GetDirectoryName(profile);
            if (!string.IsNullOrEmpty(parent)) yield return Path.Combine(parent, "Public");
        }
        yield return Environment.GetEnvironmentVariable("PUBLIC");
    }

    private static void OnWatcherBatch(WatcherBatch batch)
    {
        try
        {
            /* 顺序是"先加后删"：两批里出现同一路径时，以删为准 ——
             * watcher 的 Flush 已经把这类冲突从 Upserted 里剔掉了，这里再保一道，
             * 免得别的调用方（diagnostics / 未来的重放工具）拿一份没洗过的批次进来。
             *
             * ★ TD-10：前缀删除排在**最后**。它与精确删除删的是不相交的两组条目
             * （目录自己那条 vs 它底下所有条目），顺序其实不影响结果；放在最后只是让
             * "先精确、再子树"这个阅读顺序和 Unlock 之外的心智模型对齐。 */
            if (batch.Upserted.Count > 0) Upsert(batch.Upserted);
            if (batch.Deleted.Count > 0) Delete(batch.Deleted);
            foreach (string prefix in batch.DeletedPrefixes) DeletePrefix(prefix);
        }
        catch (Exception ex) { CoreLog.Swallow(ex, "处理目录变更"); }
    }

    /// <summary>watcher 溢出 / 句柄失效：把那个根整棵重扫一遍（不阻塞，串行）。</summary>
    private static int _rescanActive;

    /// <summary>自检专用：等后台整根重扫跑完（否则后续写入会和它抢同一个 writer）。</summary>
    internal static bool WaitRescansForTest(int timeoutMs)
    {
        var end = DateTime.Now.AddMilliseconds(timeoutMs);
        while (DateTime.Now < end)
        {
            if (Volatile.Read(ref _rescanActive) == 0) return true;
            Thread.Sleep(20);
        }
        return Volatile.Read(ref _rescanActive) == 0;
    }

    private static void MarkDirtyAndRescan(string root, CancellationToken token, int generation)
    {
        try
        {
            Interlocked.Increment(ref _rescanActive);
            ThreadPool.QueueUserWorkItem(_ =>
            {
                try
                {
                    /* ★ G-04：用**本轮自己的** token / generation，不用最新的 _cts（v1.7.97）。
                     *
                     * 这一趟重扫是 watcher 在"上一轮"里排进来的。重建一开始，StartCore 就换了
                     * _cts 并自增 _generation —— 如果这里读最新的 _cts，就会拿着新一轮的 token
                     * 继续往正在被 TryClearIndex 清空的目录里 Flush(force:true)。
                     * 现在两处都判：排队时已经过期就直接放弃，扫完再判一次（扫描期间可能刚好
                     * 被取消），绝不在新一轮的索引上提交上一轮的数据。 */
                    if (IsRoundStale(token, generation)) return;

                    SetPhase(QbarPhase.Rescan, root);
                    long files = 0, dirs = 0;
                    /* 索引里已经有这个根的内容了：必须走幂等路径（先删后加），
                     * 否则一次重扫就把整棵子树写成两份 —— 这正是"每个文件都被重复写一遍"的来源。 */
                    ScanRoot(root, ref files, ref dirs, token, generation, idempotent: true);
                    if (IsRoundStale(token, generation)) return;
                    /* ★ 2026-12-11：提交没成功就不许说"就绪"（同全量收尾那条）。
                     * 但**不动 ready** —— 旧内容都还在索引里，搜索仍然可用；
                     * 掉 ready 会把"稍微落后"变成"完全搜不到"，那是更重的伤害。 */
                    if (!Flush(force: true))
                    {
                        SetPhase(QbarPhase.WriteFailed, _writeFault.Length > 0 ? _writeFault : _problem);
                        CoreLog.WarnOnce("索引重扫后写入失败", _status);
                        return;
                    }
                    /* 重扫这条路径同样不能用"最后一次提交成功"当全部证据：
                     * 中途丢过条（writer 死过一次、之后被重开救活）时，
                     * 索引缺的那一截不会自己回来，状态也不能说"已就绪"。 */
                    if (Volatile.Read(ref _writerDead) == 1 || Interlocked.Read(ref _droppedDocs) > 0)
                    {
                        SetPhase(QbarPhase.RescanFailed, _writeFault.Length > 0 ? _writeFault : _problem);
                        CoreLog.WarnOnce("索引重扫有丢条", _status);
                        return;
                    }
                    Volatile.Write(ref _ready, 1);
                    SetStatusFromCounts(QbarPhase.Ready);
                }
                catch (Exception ex) { CoreLog.Swallow(ex, "重扫目录"); }
                finally { Interlocked.Decrement(ref _rescanActive); }
            });
        }
        catch (Exception ex) { CoreLog.Swallow(ex, "排重扫"); }
    }

    private static void CalibrateLoop(int generation, CancellationToken token)
    {
        try
        {
            /* 这两处以前是 `!token.IsCancellationRequested && generation == Volatile.Read(ref _generation)`
             * 与裸的 `token.IsCancellationRequested` —— 与 IsRoundStale 是同一个判据的两种写法，
             * 收敛过来（★ R2-01）：WaitOne 睡的是 6 小时，这期间代数完全可能被换掉，
             * 醒来只判 token 的话会白跑一趟 Calibrate（好在 Calibrate 自己入口也判）。 */
            while (!IsRoundStale(token, generation))
            {
                if (token.WaitHandle.WaitOne(CalibrateInterval)) return;
                if (IsRoundStale(token, generation)) return;
                Calibrate(token, generation);
            }
        }
        catch (Exception ex) { CoreLog.Swallow(ex, "索引校准"); }
    }

    /// <summary>
    /// 与磁盘对一遍：把已消失的条目删掉、把新出现的补进来。
    /// 不做全量重建 —— 用户开着程序用了一整天，重建会把 CPU 打满。
    ///
    /// **这条路上唯一的写入口是 <see cref="ApplyUpsert"/>**：它先按 `pathid` 删旧条目再 add。
    /// 早期版本在这里直接 `AddDocs`，于是每次校准（启动后 6 小时）都会把每个文件**再写一遍** ——
    /// tantivy 是 append-only，同一路径变成两条文档：结果里出现两条一模一样的、
    /// `stats().files` 虚高、索引体积一路涨。校准的第一要务是"幂等"，不是"快"。
    /// </summary>
    internal static int Calibrate(CancellationToken token, int generation)
    {
        int changed = 0;
        try
        {
            foreach (string root in _roots)
            {
                if (IsRoundStale(token, generation)) break;
                changed += ScanRootForCalibration(root, token, generation);
            }
            /* ★ R2-04（v1.7.98）：收尾的 RefreshCounters 之前也补一刀。
             *
             * 上面那道 break 只保护"下一个根"，管不到这里。
             *
             * 定级 P4 而不是 P3：RefreshCounters（:1799）**不写索引** —— 只读
             * TantivyApi.Stats() 刷四个计数器 + MaybeSuggestCompact 最多弹一次提示
             * （有 _compactHintShown 单飞）。所以过期时的后果上限只有两条：
             *   ① 读一次**当前**索引的真实 stats（不是脏值，Stats() 是现读的）；
             *   ② 可能提前消耗掉那一次性的压缩提示机会。
             * 没有数据污染，不阻塞发布 —— 但补上它顺手还躲开一件事：
             * 过期时 Stats() 可能正好撞上新一轮的 TantivyApi.Close()/TryClearIndex()，
             * 那是一次没有 WriteGate 保护的原生调用。 */
            if (changed > 0 && !IsRoundStale(token, generation)) RefreshCounters(commit: true);
        }
        catch (Exception ex) { CoreLog.Swallow(ex, "校准索引"); }
        return changed;
    }

    /// <summary>校准用的一轮扫描：枚举整棵树，每攒够一批就走 <see cref="ApplyUpsert"/>。</summary>
    /// <param name="generation">
    /// 这一轮校准所属的代数（★ R2-01 / v1.7.98）。
    /// 以前这个签名里没有 generation，于是整棵树扫下来只判 token ——
    /// 校准一趟能跑几十秒到几分钟，这期间代数完全可能被换掉
    /// （<see cref="ClaimWorkerSlot"/> 是唯一自增点），而 <see cref="ApplyUpsert"/>
    /// 会把上一轮的条目写进**新一轮**的索引里。
    /// </param>
    private static int ScanRootForCalibration(string root, CancellationToken token, int generation)
    {
        int changed = 0;
        var pacer = new ScanPacer();
        var stack = new Stack<string>();
        stack.Push(root);
        /* 一批 5000 条（原来是 512）：每批都会 delete+add+**commit**，
         * 而每次 commit 都要合并段 —— 25 万个文件按 512 一批是 488 次合并，
         * 实测这一段的耗时和 add_document 本身相当。放大到 5000 之后提交次数少一个量级。 */
        var batch = new List<string>(5000);
        while (stack.Count > 0)
        {
            if (IsRoundStale(token, generation)) break;
            string dir = stack.Pop();
            var children = EnumerateInfos(dir);
            if (children == null) continue;
            foreach (FileSystemInfo entry in children)
            {
                if (IsRoundStale(token, generation)) break;
                string path = entry.FullName;
                bool isDir;
                try { isDir = (entry.Attributes & FileAttributes.Directory) != 0; }
                catch { continue; }

                if (isDir)
                {
                    if (QbarRoots.Skip(entry.Name)) continue;
                    if (QbarRoots.IsOwnData(path)) continue;
                    stack.Push(path);
                }
                batch.Add(path);
                if (batch.Count >= 5000)
                {
                    changed += ApplyUpsert(batch);
                    batch.Clear();
                    pacer.Step(token);
                }
            }
        }
        /* ★ R2-01：收尾这一批同样不许跨代写。
         * 上面两道 break 只管"别再往下扫"，管不到这里已经攒下的那 5000 条 ——
         * 与 <see cref="ScanRoot"/> 在 <c>Flush(force:false)</c> 之前那一刀同理。 */
        if (IsRoundStale(token, generation)) return changed;
        if (batch.Count > 0) changed += ApplyUpsert(batch);
        return changed;
    }

    // ─────────────────────────── 目录快照（覆盖"程序没运行期间"的增删） ───────────────────────────

    /// <summary>
    /// 快照条数上限。超了按"层数浅优先 + 最近 mtime 优先"截断。
    ///
    /// 为什么要有上限：这是"每个目录一行"的字典，几百 GB 的盘上目录数量没有上界；
    /// 而它只是启动时的一次 diff，不是索引本体 —— 让它无界增长就是把内存交给用户的磁盘布局。
    /// 截断是**有损**的（被截掉的目录这次比不到），所以截断事实必须能被 --index-status 看到。
    /// </summary>
    private const int MaxDirStamps = 200000;

    /// <summary>一次快照 diff 最多展开多少个目录（新出现的目录会继续往下走一层）。</summary>
    private const int MaxStampDiffDirs = 20000;

    private static System.Collections.Concurrent.ConcurrentDictionary<string, DirStamp>? _stampSink;

    private static volatile string _stampStatus = "（本次进程还没有读到快照）";

    /// <summary>快照条数与截断情况的一句话（--index-status 用）。</summary>
    internal static string StampStatus => _stampStatus;

    /// <summary>快照文件路径：跟索引目录放一起（独立文件，避免打断 state.json 的半写）。</summary>
    private static string StampsPathFor(string dir) => Path.Combine(dir, "dirstamps.json");

    private static long DirMtimeTicks(string dir)
    {
        try { return Directory.GetLastWriteTimeUtc(dir).Ticks; }
        catch { return 0; }
    }

    /// <summary>一次系统调用同时拿到"在不在"与 mtime（启动 diff 的 5 万次探测走这条）。</summary>
    private static bool ProbeDir(string dir, out long mtime)
    {
        mtime = 0;
        try
        {
            var info = new DirectoryInfo(dir);
            if (!info.Exists) return false;
            mtime = info.LastWriteTimeUtc.Ticks;
            return true;
        }
        catch { return false; }
    }

    /// <summary>扫描时顺手记一条快照（只有 children &gt; 0 的目录才记）。</summary>
    private static void NoteStamp(string dir, long mtime, int children)
    {
        System.Collections.Concurrent.ConcurrentDictionary<string, DirStamp>? sink = _stampSink;
        if (sink == null || children <= 0) return;
        sink[dir] = new DirStamp { Mtime = mtime, Children = children };
    }

    private static void EnsureStampSink()
        => Interlocked.CompareExchange(ref _stampSink, new(StringComparer.OrdinalIgnoreCase), null);

    private static void DropStampSink() => Volatile.Write(ref _stampSink, null);

    /// <summary>把这一轮扫出来的快照（截断后）落到 dirstamps.json。</summary>
    private static void WriteDirStamps(string[] roots)
    {
        try
        {
            System.Collections.Concurrent.ConcurrentDictionary<string, DirStamp>? sink = _stampSink;
            if (sink == null) return;

            string dir = string.IsNullOrEmpty(TantivyApi.CurrentDir) ? IndexDir : TantivyApi.CurrentDir;
            Directory.CreateDirectory(dir);

            /* 截断规则：层数浅优先（浅层的目录更容易被用户直接看到），同层按 mtime 新到旧。 */
            var all = new List<KeyValuePair<string, DirStamp>>(sink);
            all.Sort((a, b) =>
            {
                int byDepth = QbarNameScore.DepthOf(a.Key).CompareTo(QbarNameScore.DepthOf(b.Key));
                if (byDepth != 0) return byDepth;
                return b.Value.Mtime.CompareTo(a.Value.Mtime);
            });
            int keep = Math.Min(MaxDirStamps, all.Count);
            int dropped = all.Count - keep;
            var file = new DirStampFile { Version = 1, Roots = roots, Truncated = dropped };
            for (int i = 0; i < keep; i++) file.Dirs[all[i].Key] = all[i].Value;

            string text = JsonSerializer.Serialize(file, StampJson);
            string temp = StampsPathFor(dir) + ".tmp";
            File.WriteAllText(temp, text);
            string target = StampsPathFor(dir);
            if (File.Exists(target)) File.Delete(target);
            File.Move(temp, target);

            _stampStatus = keep.ToString("N0") + " 个目录" + (dropped > 0 ? "（快照已截断 " + dropped.ToString("N0") + " 个目录）" : "");
        }
        catch (Exception ex)
        {
            CoreLog.Swallow(ex, "写出目录快照");
            _stampStatus = "写出失败：" + ex.Message;
        }
    }

    private static DirStampFile? ReadDirStamps()
    {
        try
        {
            string dir = string.IsNullOrEmpty(TantivyApi.CurrentDir) ? IndexDir : TantivyApi.CurrentDir;
            string path = StampsPathFor(dir);
            if (!File.Exists(path)) return null;
            var file = JsonSerializer.Deserialize<DirStampFile>(File.ReadAllText(path), StampJson);
            if (file == null) return null;
            return file;
        }
        catch (Exception ex)
        {
            CoreLog.Swallow(ex, "读取目录快照");
            return null;
        }
    }

    /// <summary>
    /// 启动时与快照对一遍：**只补"程序没运行期间"发生的变化**。
    ///
    /// 做法是"目录 mtime + 条目数"的 diff，不做 USN Journal（那要卷句柄和提权，P2 明确不做）：
    ///   · mtime 或 children 变了 → 只重扫该目录**一层**，产出 upsert 批次走 <see cref="ApplyUpsert"/>；
    ///   · 快照里记着、磁盘上已经没有的目录 → **该根整体重扫**。按前缀删除需要的路径范围查询
    ///     在 `pathid`(raw) 上做不了，硬做等于引入第二套删除逻辑；
    ///   · 磁盘上新出现的目录 → 该目录一层 upsert + 记进快照（下次启动自然会比到更深一层）。
    ///
    /// 返回补进去的路径条数。
    /// </summary>
    internal static int CalibrateFromStamps(CancellationToken token)
        => CalibrateFromStamps(token, Volatile.Read(ref _generation));

    /// <summary>
    /// 同上，但显式带上"这一轮"的 generation。
    ///
    /// ★ G-04：整根重扫（<see cref="MarkDirtyAndRescan"/>）必须知道自己属于哪一轮（v1.7.97）。
    /// 生产路径由 <see cref="Worker"/> 的后台 diff 传入它自己那一轮的 generation；
    /// 自检那个不带 generation 的重载取当前值（自检里 generation 不会变）。
    /// </summary>
    internal static int CalibrateFromStamps(CancellationToken token, int generation)
    {
        int changed = 0;
        var watch = Stopwatch.StartNew();
        int scanned = 0;
        try
        {
            /* ★ R2-01（v1.7.98）：进来先判一次代次。
             * 这个方法会被 Worker 那个 fire-and-forget 的 Task.Run 调用（先睡 60 秒再跑），
             * 睡醒的时候这一轮**很可能已经换主了**。以前这里完全没有判据，
             * 于是旧那一轮会对着新一轮的索引做 17 万目录的 diff + upsert。 */
            if (IsRoundStale(token, generation)) return 0;

            DirStampFile? file = ReadDirStamps();
            if (file == null || file.Dirs.Count == 0)
            {
                _stampStatus = "（没有快照，跳过启动 diff）";
                return 0;
            }

            string[] roots = file.Roots.Length > 0 ? file.Roots : _roots;
            _stampStatus = file.Dirs.Count.ToString("N0") + " 个目录"
                           + (file.Truncated > 0 ? "（快照已截断 " + file.Truncated.ToString("N0") + " 个目录）" : "");

            /* diff 过程中会补新条目，也可能要截断：一律先灌进同一个 sink，
             * 最后统一走 WriteDirStamps（截断规则与落盘只有一份实现）。 */
            DropStampSink();
            EnsureStampSink();
            System.Collections.Concurrent.ConcurrentDictionary<string, DirStamp> sink = _stampSink!;
            foreach (KeyValuePair<string, DirStamp> pair in file.Dirs) sink[pair.Key] = pair.Value;

            /* ① 一次遍历同时算出"哪些目录没了"与"哪些目录变了"。
             *
             * 为什么要合成一次：这是启动路径上唯一的 O(快照条数) 扫描，每条只做**一次**
             * 系统调用（`DirectoryInfo` 的 Exists 与 LastWriteTimeUtc 共用同一次 FindFirstFile），
             * 4 路并行。分开两次遍历 + 两条 syscall 的版本实测慢一倍以上。
             *
             * 判定只用 **mtime**：NTFS 上增删一个子项一定会更新父目录的 mtime，
             * 所以它是"这一层可能变了"的充分信号。快照里还存着 children 计数，
             * 但**不拿它做逐目录比对** —— 那意味着对 5 万个没变的目录各做一次
             * `GetFileSystemEntries`，实测每次启动多花 7 秒，只为了兜住一个
             * NTFS 上不会发生的场景（改内容不改父目录 mtime 是"文件内容"的问题，
             * 那种情况本来也不影响"能不能搜到"，见 TANTIVY-MIGRATION 的已知限制）。 */
            var missingDirs = new System.Collections.Concurrent.ConcurrentBag<string>();
            var changedDirs = new System.Collections.Concurrent.ConcurrentBag<string>();
            ParallelOptions opts = new()
            {
                MaxDegreeOfParallelism = 4,
                CancellationToken = token,
            };
            try
            {
                Parallel.ForEach(file.Dirs, opts, pair =>
                {
                    /* ★ R2-01（v1.7.98）：`opts.CancellationToken` 只挡"新迭代启动"，
                     * 已经在跑的 lambda 会跑完 —— 与 NEW-01 里 Worker 那条
                     * `Parallel.ForEach` 完全是同一个坑。17 万个目录、4 路并行，
                     * 足够把一次换主整个吞掉。 */
                    if (IsRoundStale(token, generation)) return;

                    /* 自己的数据目录**整个不参与 diff**。
                     *
                     * 这是那条自激回路的最后一环：`InputPlus Data` 下面是
                     * app.log（每秒都在追加）、keys、settings.json、
                     * 以及 `file-index-tantivy\*`（每次 commit 都重写段 +
                     * 连 dirstamps.json 自己也写在这里）。它们每变一次，
                     * 父目录 mtime 就变一次 —— 于是每次启动的 diff 都判定
                     * "这个目录变了" → 重扫 → 写索引 → mtime 又变 → 下次再扫。
                     *
                     * 实测（2026-11-25）：进程稳定吃满 4 个核、段数在 54~198
                     * 之间反复震荡、`Done=true` 之后 CPU 还在涨；`CLP_NO_INDEX=1`
                     * 起同一个 exe，40 秒只烧 4 秒 CPU —— 差值全在索引这一侧。
                     *
                     * 扫目录那一侧（`ScanRoot`）的目录分支和文件分支都已有这道闸，
                     * 唯独 diff 这一侧的遍历漏了，三处不对称才是 bug 的根。 */
                    if (QbarRoots.IsOwnData(pair.Key)) return;
                    if (!ProbeDir(pair.Key, out long mtime)) { missingDirs.Add(pair.Key); return; }
                    if (mtime != pair.Value.Mtime) changedDirs.Add(pair.Key);
                });
            }
            catch (OperationCanceledException) { }

            /* ② 一个根整个没了，它下面的逐目录 diff 全都没有意义 → 该根整体重扫。
             *
             * ★ v1.7.75 修：以前是"只要这个根下面有**任何**一个目录不在，
             * 就把整根标成重扫"。而 17 万个目录的快照里，临时目录、卸载的虚拟盘、
             * 云占位目录随时会少几个 —— 于是**每次启动**都判定 C:\ 与 D:\ 整根重扫：
             * 双双全盘扫一遍（40 秒、峰值 537MB、几个核），用户看到的"一开机就卡、
             * 内存几百兆"有一半来自这里。
             * 现在只有**根本身**不存在才算"整根没了"；某个子目录消失是日常，
             * 交给 6 小时校准慢慢收。 */
            var rescanRoots = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (string gone in missingDirs)
            {
                string root = RootOf(gone, roots);
                if (root.Length == 0) continue;
                if (!string.Equals(gone.TrimEnd('\\'), root.TrimEnd('\\'), StringComparison.OrdinalIgnoreCase))
                    continue;
                rescanRoots.Add(root);
            }

            /* ③ 变化目录 → 一层 upsert。新出现的子目录继续走一层（"递归点"）。 */
            var work = new Stack<string>();
            foreach (string dir in changedDirs)
            {
                if (rescanRoots.Count > 0 && rescanRoots.Contains(RootOf(dir, roots))) continue;
                work.Push(dir);
            }

            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            int expanded = 0;
            while (work.Count > 0 && expanded < MaxStampDiffDirs)
            {
                if (IsRoundStale(token, generation)) break;
                string dir = work.Pop();
                if (!seen.Add(dir)) continue;
                expanded++;
                scanned++;

                List<FileSystemInfo>? children = EnumerateInfos(dir);
                if (children == null) continue;
                NoteStamp(dir, DirMtimeTicks(dir), children.Count);

                var paths = new List<string>(children.Count);
                foreach (FileSystemInfo entry in children)
                {
                    bool isDir;
                    try { isDir = (entry.Attributes & FileAttributes.Directory) != 0; }
                    catch { continue; }
                    if (isDir && QbarRoots.Skip(entry.Name)) continue;
                    paths.Add(entry.FullName);
                    /* 盘上新增的目录：记下它的 mtime / 条数，并且**这一轮也往下走一层** ——
                     * 用户刚拷进来一个文件夹，里面的文件这一轮就该能搜到，而不是等下一次启动。 */
                    if (isDir && !file.Dirs.ContainsKey(entry.FullName))
                    {
                        NoteStamp(entry.FullName, DirMtimeTicks(entry.FullName), CountChildren(entry.FullName));
                        work.Push(entry.FullName);
                    }
                }
                if (paths.Count > 0) changed += ApplyUpsert(paths);
            }

            /* ③ 没了整根的：整棵重扫（不在这里同步扫，交给后台，别把启动卡住）。 */
            foreach (string root in rescanRoots)
            {
                CoreLog.Warn("快照里的目录已不存在，整根重扫：" + root);
                MarkDirtyAndRescan(root, token, generation);
                changed++;
            }

            /* ★ R2-01（v1.7.98）：这一刀是这条链上最后一处缺口。
             * WriteDirStamps 会把整份目录快照落盘 —— 上面那些 break 只管"别再往下扫"，
             * 管不到这里已经攒下的结果。过期就不落盘，但 sink 仍然必须放掉。 */
            if (IsRoundStale(token, generation))
            {
                DropStampSink();
                return changed;
            }
            if (expanded > 0 || rescanRoots.Count > 0) WriteDirStamps(roots);
            DropStampSink();
            watch.Stop();
            _stampStatus = _stampStatus + " · 本次 diff " + watch.ElapsedMilliseconds + " ms / 重扫 "
                           + scanned + " 个目录 / 补入 " + changed + " 条";
        }
        catch (Exception ex)
        {
            CoreLog.Swallow(ex, "启动快照 diff");
        }
        return changed;
    }

    /// <summary>path 属于哪个根（最长前缀匹配）；找不到返回空串。</summary>
    private static string RootOf(string path, string[] roots)
    {
        string best = "";
        foreach (string root in roots)
        {
            if (!QbarRoots.IsSameOrUnder(path, root)) continue;
            if (root.Length > best.Length) best = root;
        }
        return best;
    }

    private static int CountChildren(string dir)
    {
        try { return Directory.GetFileSystemEntries(dir).Length; }
        catch { return -1; }
    }

    private sealed class DirStampFile
    {
        public int Version { get; set; } = 1;
        public string[] Roots { get; set; } = Array.Empty<string>();
        public int Truncated { get; set; }
        public Dictionary<string, DirStamp> Dirs { get; set; } = new(StringComparer.OrdinalIgnoreCase);
    }

    private sealed class DirStamp
    {
        public long Mtime { get; set; }
        public int Children { get; set; }
    }

    private static readonly JsonSerializerOptions StampJson = new() { WriteIndented = false };

    /// <summary>自检专用：往当前索引目录的快照里塞一条"磁盘上并不存在"的目录。</summary>
    internal static void InjectStampForTest(string dir)
    {
        DirStampFile file = ReadDirStamps() ?? new DirStampFile();
        if (file.Roots.Length == 0) file.Roots = _roots;
        file.Dirs[dir] = new DirStamp { Mtime = 1, Children = 1 };
        string baseDir = string.IsNullOrEmpty(TantivyApi.CurrentDir) ? IndexDir : TantivyApi.CurrentDir;
        Directory.CreateDirectory(baseDir);
        File.WriteAllText(StampsPathFor(baseDir), JsonSerializer.Serialize(file, StampJson));
    }

    // ─────────────────────────── 测试钩子 ───────────────────────────

    /// <summary>本进程是不是在跑 `--selftest`。</summary>
    internal static bool IsSelfTestProcess()
    {
        try
        {
            string[] args = Environment.GetCommandLineArgs();
            for (int i = 0; i < args.Length; i++)
            {
                if (string.Equals(args[i], "--selftest", StringComparison.OrdinalIgnoreCase)) return true;
            }
            return false;
        }
        catch { return false; }
    }

    /// <summary>
    /// 自检专用：把给定的一棵夹具树建成索引并**发布成当前索引**。
    ///
    /// 为什么需要这个入口：引擎、拼音检索、模糊兜底走的都是进程级的这一份索引，
    /// 而自检要的是"确定的那几棵树、确定的那些文件"。没有它，那几组用例只能去查
    /// 用户的真实磁盘，断言就得跟着机器内容漂。
    ///
    /// 返回写入的文件数；0 表示没建成（这时上层断言会立刻看出来）。
    /// </summary>
    internal static int PublishForTest(string root)
    {
        try
        {
            if (!TantivyApi.IsAvailable) return 0;

            string dir = Path.Combine(Path.GetTempPath(), FixtureDirPrefix + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(dir);
            lock (_fixtureDirs) _fixtureDirs.Add(dir);

            lock (WriteGate)
            {
                TantivyApi.Close();
                /* 换到夹具目录了：上一个索引里没提交的文档与这棵夹具树无关，别带过去 —
                 * 自检之间必须互不污染，否则一条用例的残留会让另一条"多出一条命中"。 */
                ForgetPendingReplayLocked();
                if (!TantivyApi.Open(dir))
                {
                    _problem = "夹具索引打不开：" + TantivyApi.LastError;
                    return 0;
                }
                /* 夹具目录也要记账：自检里"补开"走的是这条目录，不是默认索引目录。 */
                RememberOpen(dir);

                var docs = new List<IndexDoc>(256);
                var stack = new Stack<string>();
                stack.Push(root);
                int files = 0;
                DropStampSink();
                EnsureStampSink();
                while (stack.Count > 0)
                {
                    string current = stack.Pop();
                    string[] children;
                    try { children = Directory.GetFileSystemEntries(current); }
                    catch { continue; }
                    NoteStamp(current, DirMtimeTicks(current), children.Length);
                    foreach (string child in children)
                    {
                        bool isDir = Directory.Exists(child);
                        docs.Add(MakeDoc(child, isDir, isDir ? 0 : new FileInfo(child).Length,
                            isDir ? 0 : QbarSyntaxValues.ToDay(File.GetLastWriteTime(child)), 0));
                        if (isDir) stack.Push(child);
                        else files++;
                    }
                }

                /* 走**统一的写入口**（删旧 + 加新 + 提交，提交失败会重开索引重放这一批），
                 * 不在这里另写一份 add+commit：火绒会在刚建好的目录上瞬时捏住 .store，
                 * 裸 commit 失败一次就等于整套夹具索引没发布出去，后面几十条断言全废。 */
                ApplyUpsertDocs(docs, jsonLegacy: true);

                IndexStats fixtureStats = TantivyApi.Stats();
                if (!fixtureStats.Ok || fixtureStats.Docs <= 0)
                {
                    _problem = "夹具索引写入失败：" + (fixtureStats.Error.Length > 0
                        ? fixtureStats.Error
                        : TantivyApi.LastError);
                    return 0;
                }
                Interlocked.Exchange(ref _pendingSinceCommit, 0);
                Interlocked.Exchange(ref _ready, 1);
                Interlocked.Exchange(ref _builtAtTicks, DateTime.Now.Ticks);
                /* 根目录也要跟着换成这棵夹具树：校准（Calibrate / CalibrateFromStamps）
                 * 走的是 `_roots`，不换的话自检里调校准等于对着空列表空转。 */
                _roots = new[] { root };
                WriteDirStamps(_roots);
                DropStampSink();
                RefreshCounters(commit: false);
                SetStatusFromCounts(QbarPhase.Ready);
                return files;
            }
        }
        catch (Exception ex)
        {
            CoreLog.Swallow(ex, "建立夹具索引");
            _problem = ex.Message;
            return 0;
        }
    }

    /// <summary>
    /// 这个路径是不是<b>我们自己建</b>的夹具索引目录。
    ///
    /// 单独抽成纯函数是因为清理动作**会删目录树**：判据错一次的后果不是"少删一个"，
    /// 而是"删掉别人的目录"。所以判据要能被断言钉住（见 `SelfTest.QbarIndex`），
    /// 而不是散落在 `if (dir.StartsWith(...))` 里靠肉眼保证。
    ///
    /// 只认**最后一段目录名**的前缀，不做任何路径规范化/去尾斜杠的宽容处理：
    /// 传进来的是 `Path.Combine` 出来的目录路径，带尾斜杠就说明调用方拿错了东西。
    /// </summary>
    internal static bool IsFixtureDir(string? path)
    {
        if (string.IsNullOrEmpty(path)) return false;
        string name = Path.GetFileName(path);
        if (name.Length <= FixtureDirPrefix.Length) return false;
        return name.StartsWith(FixtureDirPrefix, StringComparison.Ordinal);
    }

    /// <summary>自检夹具索引还留着几个临时目录（收尾前后各读一次就能证明没漏）。</summary>
    internal static int FixtureDirCountForTest
    {
        get { lock (_fixtureDirs) return _fixtureDirs.Count; }
    }

    /// <summary>
    /// 删掉本轮自检开过的夹具索引目录，返回真正删掉的个数。
    ///
    /// 由 `SelfTest.Run` 在写报告**之前**调一次。为什么是"本轮记过账的那些"而不是
    /// 去 `%TEMP%` 里按前缀扫：扫前缀会把**另一个正在跑的自检进程**的目录一起删掉
    /// （两个进程同时自检时真的会发生，那时对方正拿着 writer 在写），
    /// 而名单里的每一个都是本进程自己建的、此刻必然没有别的进程在用。
    ///
    /// 还开着的那个要先 <see cref="TantivyApi.Close"/>：Windows 上段文件被 writer 持有，
    /// 直接删会留下半个目录（这比不删更糟，下次 `OpenEx` 会读到残缺索引）。
    /// 删失败只记日志不抛：收尾清理不该把一次本来全绿的自检变成崩溃。
    /// </summary>
    internal static int CleanupFixtureDirsForTest()
    {
        string[] dirs;
        lock (_fixtureDirs)
        {
            if (_fixtureDirs.Count == 0) return 0;
            dirs = _fixtureDirs.ToArray();
            _fixtureDirs.Clear();
        }

        int deleted = 0;
        foreach (string dir in dirs)
        {
            /* 名单也可能被污染（比如将来有人往里塞了别的路径）：再判一次前缀。 */
            if (!IsFixtureDir(dir)) continue;
            try
            {
                if (string.Equals(TantivyApi.CurrentDir, dir, StringComparison.OrdinalIgnoreCase))
                {
                    lock (WriteGate) { TantivyApi.Close(); }
                }
                if (Directory.Exists(dir))
                {
                    Directory.Delete(dir, recursive: true);
                    deleted++;
                }
            }
            catch (Exception ex)
            {
                CoreLog.Swallow(ex, "删除夹具索引目录");
            }
        }
        return deleted;
    }

    /// <summary>自检专用：直接喂一个 watcher 批次给写入路径（不依赖真实文件系统事件）。</summary>
    internal static void OnWatcherBatchForTest(WatcherBatch batch) => OnWatcherBatch(batch);

    /// <summary>自检专用：走一次唯一写入口并返回真正写进去的条数。</summary>
    internal static int UpsertForTest(IReadOnlyList<string> paths) => ApplyUpsert(paths);

    /// <summary>自检专用：走一次唯一的删除入口（不依赖 watcher，也不看空闲状态）。</summary>
    internal static int DeleteForTest(IReadOnlyList<string> paths) => ApplyDelete(paths);

    /// <summary>自检专用：走一次前缀删除入口（TD-10，不依赖 watcher，也不看空闲状态）。</summary>
    internal static int DeletePrefixForTest(string dir) => ApplyDeletePrefix(dir);

    /// <summary>自检专用：前缀重试账上还有几个待补删的前缀（0 = 干净）。</summary>
    internal static int PrefixRetriesPendingForTest
    {
        get { lock (WriteGate) return _retryPrefixes.Count; }
    }

    /// <summary>
    /// 自检专用：接下来 <paramref name="count"/> 次删除强制失败（0 = 关掉）。
    ///
    /// "删除失败"在健康机器上一次都不发生，不注入就只能等杀软偶然捏一下 ——
    /// 而这一轮要钉的不变式（**删不掉就不许 add**）必须每次跑自检都被真的走一遍。
    /// </summary>
    internal static void SetDeleteFaultForTest(int count)
        => Interlocked.Exchange(ref _deleteFaultLeft, Math.Max(0, count));

    /// <summary>
    /// 自检专用：直接重放一份"先删后加"清单 —— 打的就是自愈那一步真正调用的
    /// <see cref="ReplayOps"/>（含它里面的删除守卫与提交）。
    ///
    /// 为什么不从这里真造一次 commit 失败来触发：那要靠 `icacls` 卡住 `.store`，
    /// 时好时坏、还会被杀软顺手救活，断言就成了"有时红有时绿"。清单是重放的**全部**输入，
    /// 直接喂给它，测的仍然是生产代码本身。
    /// </summary>
    internal static bool ReplayForTest(IReadOnlyList<string> stale, IReadOnlyList<string> paths,
                                       out int planned, out int accepted, out string stop)
    {
        var ops = new List<PendingWrite>();
        if (stale.Count > 0)
            ops.Add(new PendingWrite { IsDelete = true, Paths = new List<string>(stale) });

        var docs = new List<IndexDoc>(paths.Count);
        foreach (string path in paths)
        {
            try
            {
                var info = new FileInfo(path);
                if (!info.Exists) continue;
                docs.Add(MakeDoc(path, false, info.Length, QbarSyntaxValues.ToDay(info.LastWriteTime), 0));
            }
            catch (Exception ex) { CoreLog.Swallow(ex, "自检重放取文档"); }
        }
        if (docs.Count > 0) ops.Add(new PendingWrite { Docs = docs });

        lock (WriteGate)
        {
            bool ok = ReplayOps(ops, false, out planned, out accepted, out stop);
            if (ok && !TantivyApi.Commit()) { ok = false; stop = "重放提交失败：" + TantivyApi.LastError; }
            if (ok) RefreshCounters(commit: true);
            return ok;
        }
    }

    /// <summary>自检专用：把当前索引从全局状态里摘掉（下一次再用要重新 Open）。</summary>
    internal static void ResetForTest()
    {
        /* 生命周期那一本账走 Gate：_started / _startedGeneration / _starting 与
         * ClaimWorkerSlot / ReleaseWorkerSlot 互斥，才不会和"正在收尾的 worker"打架。
         * 两把锁**不嵌套**（先 Gate 后 WriteGate，各自独立的一段），避免与
         * TryClearIndex（只持 WriteGate）形成交叉。 */
        lock (Gate)
        {
            _startedGeneration = 0;
            Interlocked.Exchange(ref _started, 0);
            Interlocked.Exchange(ref _starting, 0);
            Interlocked.Exchange(ref _building, 0);
            /* v1.7.13 的两本账也要清：不清的话，自检里"重建"那一轮会看到
             * 上一轮留下的 doneGeneration，于是第一拍就判"建完了"。 */
            Interlocked.Exchange(ref _doneGeneration, 0);
            Interlocked.Exchange(ref _forceRebuild, 0);
            /* 2026-12-11：writer 死亡标记与连续失败计数也归零，否则一条把 _writerDead
             * 立起来的自检会把它后面的"收尾不许写 Done"断言连带染红/染绿。 */
            Interlocked.Exchange(ref _writerDead, 0);
            Interlocked.Exchange(ref _writeFailStreak, 0);
            Interlocked.Exchange(ref _droppedDocs, 0);
            _writeFault = "";
            /* ★ QA ②：自愈计数与摘要也是"本轮"的账（同 Worker 那一处）。 */
            Interlocked.Exchange(ref _healCount, 0);
            Interlocked.Exchange(ref _healLoggedCount, 0);
            Interlocked.Exchange(ref _healLogAtMs, 0);
            _lastHealText = "";
            Interlocked.Exchange(ref _reopenNoticed, 0);
            /* ★ QA ③（2026-12-12）：口径账 / 待定账 / 补开账同样归零（同 Worker 那一处）。
             * 不归零的话，前一个用例把补开计数推到阈值，后面那条"该不该补开"的断言会假红。 */
            Interlocked.Exchange(ref _replayedBack, 0);
            Interlocked.Exchange(ref _provisionalAdds, 0);
            Volatile.Write(ref _docsAtRoundStart, 0);
            Interlocked.Exchange(ref _openFailStreak, 0);
            Volatile.Write(ref _openBlockedUntil, 0);
            Volatile.Write(ref _openBlockedNoticed, 0);
            Volatile.Write(ref _queryOpenRetryAt, 0);
            Interlocked.Exchange(ref _roundDirs, 0);
            Interlocked.Exchange(ref _roundFiles, 0);
            Volatile.Write(ref _scanCapped, 0);
            Volatile.Write(ref _lastWriteOkMs, Environment.TickCount64);
            /* ★ NEW-01（v1.7.98）：这里以前还要清进程级的 _scanCancelled。
             * 现在取消标志改成每轮一个 ScanCancelFlag 对象，自检之间不存在共享状态，
             * 也就没有什么脏标记需要清 —— 反而是"在这里清上一轮的标志"这件事本身
             * 才是跨代污染的入口。 */
        }
        lock (WriteGate)
        {
            TantivyApi.Close();
            /* ★ 2026-12-12：自检之间不许通过留底清单串味 —— 一条用例把 writer 关掉之后
             * 留下的"待重放"如果被下一条用例偷偷重放进去，它的断言就会看到别人的文档。 */
            ForgetPendingReplayLocked();
            /* ★ 1.9.4：失删队列与注入计数同理 —— 一条用例故意让删除失败之后，
             * 下一条用例的第一次写入会顺手把它补删掉，于是那条"可能残留"的断言假红。
             * 注入计数必须在这里归零：留在 1 会让**下一条用例**的第一次删除无辜失败。 */
            _retryDeletes.Clear();
            Volatile.Write(ref _staleQueued, 0);
            Interlocked.Exchange(ref _staleOverflow, 0);
            Interlocked.Exchange(ref _deleteFaultLeft, 0);
            _deleteError = "";
            /* TD-10：前缀重试账同理 —— 留着会让下一条用例的第一次写入顺手补删一条
             * 它根本没准备过的目录前缀（那等于删掉别人的夹具子树）。 */
            _retryPrefixes.Clear();
            Interlocked.Exchange(ref _ready, 0);
            Interlocked.Exchange(ref _docs, 0);
            Interlocked.Exchange(ref _files, 0);
            Interlocked.Exchange(ref _dirs, 0);
            SetPhase(QbarPhase.NotBuilt);
            _roots = Array.Empty<string>();
        }
    }

    // ── 自检专用 seam（只包**真实**字段与**真实**方法，不复制逻辑）──────────────
    //
    // 为什么需要它们：G-01 / G-02 / G-03 全是"状态标志不复位 / 记账口径不一致"类缺陷，
    // 而自检不能真起一个扫全盘的 worker（40 秒满核）。所以这里暴露的每一个 seam 要么
    // 直接读写真实字段，要么直接调用 Worker / RequestRebuild 真正执行的那个方法 ——
    // 断言打的是生产代码本身，不是它的副本。

    /// <summary>
    /// 自检专用：开一轮新的全量扫描 —— 打的就是 <see cref="Worker"/> 里真正执行的那句
    /// <see cref="NewScanRound"/>。
    /// </summary>
    internal static ScanCancelFlag NewScanRoundForTest() => NewScanRound();

    /// <summary>
    /// 自检专用：模拟"某个根扫完了 / 没扫完" —— 打的就是 lambda 里真正执行的那句
    /// <see cref="RecordScanRootResult"/>（<c>ScanRoot</c> 返回 false 的那个迟到写点）。
    /// </summary>
    internal static void RecordScanRootResultForTest(
        ScanCancelFlag round,
        string root,
        bool ok,
        System.Collections.Concurrent.ConcurrentBag<string> completedBag)
        => RecordScanRootResult(round, root, ok, completedBag);

    /// <summary>
    /// 自检专用：这一轮要不要作废 —— 打的就是 <see cref="Worker"/> 里真正执行的那句
    /// <see cref="IsRoundCancelled"/>。
    /// </summary>
    internal static bool IsRoundCancelledForTest(bool cancelled, ScanCancelFlag round)
        => IsRoundCancelled(cancelled, round);

    /// <summary>
    /// 自检专用：这一轮是不是已经过期 —— 打的就是 <see cref="ScanRoot"/> /
    /// <see cref="MarkDirtyAndRescan"/> / <see cref="Calibrate"/> 里真正执行的那句
    /// <see cref="IsRoundStale"/>。
    ///
    /// <paramref name="generation"/> 由调用方显式传，自检拿它和**当前真实**的
    /// <c>_generation</c> 比 —— 这样既能造出"同代（不过期）"，也能造出
    /// "换主了（过期）"，而不用真的去起一轮重建。
    /// </summary>
    internal static bool IsRoundStaleForTest(CancellationToken token, int generation)
        => IsRoundStale(token, generation);

    /// <summary>自检专用：当前真实的代数（<c>ClaimWorkerSlot</c> 是唯一自增点）。</summary>
    internal static int CurrentGenerationForTest => Volatile.Read(ref _generation);

    /// <summary>
    /// 自检专用：跑一遍 Worker 每轮全量重建开始时**真正执行**的那段复位
    /// （<see cref="ResetScanCounters"/>），返回复位之后 <paramref name="round"/> 的标志**是否还在**。
    ///
    /// 期望是 <c>true</c>：复位计数器这件事**不允许**碰任何一轮的取消标志 ——
    /// v1.7.97 的实现正是靠"在这里复位进程级标志"来修 G-01 的，而那个复位恰恰是
    /// NEW-01 跨代污染的入口（老 lambda 的迟到写落在复位之后）。
    /// </summary>
    internal static bool ResetScanCountersKeepsRoundFlagForTest(ScanCancelFlag round)
    {
        ResetScanCounters();
        return round.IsMarked;
    }

    /// <summary>
    /// 自检专用：<see cref="ReleaseStartingIfOrphaned"/> 的直调（<see cref="Worker"/> 的
    /// "这一轮被取消"出口与 <see cref="StartCore"/> 的 catch 走的就是它）。
    /// </summary>
    internal static void ReleaseStartingIfOrphanedForTest(int generation)
        => ReleaseStartingIfOrphaned(generation);

    /// <summary>自检专用：<c>_starting</c> 当前是否为 1（EnsureAwake 的唤醒闸门）。</summary>
    internal static bool StartingForTest => Volatile.Read(ref _starting) == 1;

    /// <summary>自检专用：让某个 generation 的 worker 占住槽位（等价于 ClaimWorkerSlot 的记账结果）。</summary>
    internal static void ClaimWorkerSlotForTest(int generation)
    {
        lock (Gate)
        {
            _generation = generation;
            _startedGeneration = generation;
            Interlocked.Exchange(ref _started, 1);
            Volatile.Write(ref _starting, 1);
        }
    }

    /// <summary>自检专用：worker 收尾**真正走的那段**（<see cref="Worker"/> 的 finally 就是它）。</summary>
    internal static void ReleaseWorkerSlotForTest(int generation) => ReleaseWorkerSlot(generation);

    /// <summary>
    /// 自检专用：打**真正的** <see cref="ClaimWorkerSlot"/>（★ R2-02）。
    ///
    /// 上面那个 <see cref="ClaimWorkerSlotForTest"/> 是手工记账、**完全不碰 <c>_cts</c>**，
    /// 验不了"换主时旧 CTS 必须先取消"这一条 —— 那句只在真方法里。
    /// </summary>
    internal static int ClaimWorkerSlotRealForTest() => ClaimWorkerSlot();

    /// <summary>自检专用：当前这一轮的 token（<c>_cts</c> 的那个）。</summary>
    internal static CancellationToken CurrentTokenForTest
        => Volatile.Read(ref _cts)?.Token ?? CancellationToken.None;

    /// <summary>
    /// 自检专用：「点了重建」**真正走的那段**（<see cref="RequestRebuildCore"/> 的第一步）。
    /// 它把槽位清成 0 但**不碰 <c>_starting</c>** —— 这正是 NEW-03 的现场。
    /// </summary>
    internal static void AbandonWorkerSlotForTest() => CancelAndAbandonWorkerSlot();

    /// <summary>自检专用：槽位是否被占（<c>_started</c>）。</summary>
    internal static bool WorkerSlotHeldForTest => Volatile.Read(ref _started) == 1;

    /// <summary>自检专用：当前占着槽位的 generation（0 = 空）。</summary>
    internal static int WorkerSlotGenerationForTest
    {
        get { lock (Gate) return _startedGeneration; }
    }

    /// <summary>
    /// 自检专用：按 <see cref="RequestRebuild"/> 的**真实记账**起一轮重建
    /// （放槽位 + <see cref="ClaimWorkerSlot"/>），但不删 state.json、不起 Worker 线程。
    /// </summary>
    internal static int RequestRebuildForTest() => RequestRebuildCore(dryRun: true);

    /// <summary>
    /// 自检专用：包住 <see cref="RequestRebuildCore"/> 里"先接班、再开门"的那两行
    /// （<see cref="WaitLiveWorkersExit"/> + <c>lock (WriteGate) { TantivyApi.Close(); }</c>），
    /// 只包、不复制逻辑 —— 改生产代码那两行，这里跟着变。
    ///
    /// 为什么需要它：现场故障的可执行判据是"不关 writer 再开一次必然 -6、经过接班之后
    /// 必须能开"（见自检 <c>TestQbarRebuildOpen</c> 的 r2 与第三组）。这条断言如果打在
    /// 测试自己写的副本上，把生产代码里那两行删掉它照样绿 —— 而真实的重建就又回到
    /// 「索引打开失败」了。
    /// </summary>
    internal static void QuiesceWriterForTest()
    {
        WaitLiveWorkersExit(3000);
        lock (WriteGate) { TantivyApi.Close(); }
    }

    /// <summary>自检专用：Worker 走到"这一轮全量建完了"那一行时真正执行的那句。</summary>
    internal static void MarkRebuildDoneForTest(int generation)
        => Volatile.Write(ref _doneGeneration, generation);

    // ─────────────────────────── 落盘状态 ───────────────────────────

    private sealed class IndexState
    {
        public int Version { get; set; }
        public bool Done { get; set; }
        public string[] Roots { get; set; } = Array.Empty<string>();
        public List<string> Completed { get; set; } = new();
        public DateTime StartedAt { get; set; }
        public DateTime FinishedAt { get; set; }
        public string Generation { get; set; } = "";
    }

    private static readonly JsonSerializerOptions StateJson = new() { WriteIndented = true };

    private static IndexState? ReadState()
    {
        try
        {
            if (!File.Exists(StatePath)) return null;
            return JsonSerializer.Deserialize<IndexState>(File.ReadAllText(StatePath), StateJson);
        }
        catch (Exception ex)
        {
            CoreLog.Swallow(ex, "读取索引状态");
            return null;
        }
    }

    private static void WriteState(IndexState state)
    {
        try
        {
            Directory.CreateDirectory(IndexDir);
            string temp = StatePath + ".tmp";
            File.WriteAllText(temp, JsonSerializer.Serialize(state, StateJson));
            if (File.Exists(StatePath)) File.Delete(StatePath);
            File.Move(temp, StatePath);
        }
        catch (Exception ex) { CoreLog.Swallow(ex, "写出索引状态"); }
    }

    private static bool SameRoots(string[] a, string[] b)
    {
        if (a.Length != b.Length) return false;
        for (int i = 0; i < a.Length; i++)
        {
            if (!string.Equals(a[i], b[i], StringComparison.OrdinalIgnoreCase)) return false;
        }
        return true;
    }

    private static bool TryClearIndex() => TryClearIndex(IndexDir);

    /// <summary>
    /// 索引目录里还有没有**索引本体**（段文件或 meta.json）。
    ///
    /// 为什么不看整个目录空不空：`state.json` / `dirstamps.json` 也住在同一个目录里，
    /// 它们在"清空索引"之后本来就该继续存在（前者马上要被重写，后者是快照）。
    /// 判据只认 tantivy 的产物 —— 少认一个都等于把"没清干净"当成"清干净了"。
    /// </summary>
    internal static bool HasIndexArtifacts(string dir)
    {
        try
        {
            if (!Directory.Exists(dir)) return false;
            if (File.Exists(Path.Combine(dir, "meta.json"))) return true;
            foreach (string file in Directory.EnumerateFiles(dir))
            {
                string ext = Path.GetExtension(file);
                if (ext.Equals(".store", StringComparison.OrdinalIgnoreCase)
                    || ext.Equals(".idx", StringComparison.OrdinalIgnoreCase)
                    || ext.Equals(".term", StringComparison.OrdinalIgnoreCase)
                    || ext.Equals(".pos", StringComparison.OrdinalIgnoreCase)
                    || ext.Equals(".fast", StringComparison.OrdinalIgnoreCase)
                    || ext.Equals(".fieldnorm", StringComparison.OrdinalIgnoreCase))
                    return true;
            }
        }
        catch (Exception ex)
        {
            /* 连枚举都失败（目录被拒访问）→ 当成"没清干净"。这里不能乐观：
             * 乐观的后果是在一份读不清的目录上继续重建。 */
            CoreLog.Swallow(ex, "检查索引残留");
            return true;
        }
        return false;
    }

    /// <summary>
    /// 清空索引目录（删掉所有段文件与子目录）。
    ///
    /// ★ G-04：**删段文件必须持 <see cref="WriteGate"/>**（v1.7.97）。
    ///
    /// 以前这里裸删，而同一时刻可能有别的线程正持着 WriteGate 提交：
    ///   · watcher 线程 —— <c>QbarIndexWatcher.Watcher.Stop()</c> 只 <c>Join(500)</c>，
    ///     超时后线程**可能还在跑** <c>Flush()</c> → <c>OnWatcherBatch</c> → 提交；
    ///   · 后台整根重扫（<see cref="MarkDirtyAndRescan"/>）—— 它在**线程池**上跑并
    ///     <c>Flush(force:true)</c>，StopAll 根本等不到它。
    /// 提交与删除并发会留下一份"meta 仍引用已删段文件"的半删目录，下一个进程打开直接
    /// <c>FileDoesNotExist("*.term")</c>。持锁之后删除与所有写入/提交严格串行。
    ///
    /// 调用方都**没有**已经持有 WriteGate（Worker :618 与 OpenIndexWithRecovery），
    /// 所以这里直接加锁不会重入。
    /// </summary>
    /// ★ 2026-12-11（真机故障注入）：这段以前是"尽力而为且静默" —— 逐个 `File.Delete`、
    /// 每个都 `catch { }`、最后**不检查到底删掉了没有**。于是"一次提交失败之后用户点
    /// 「重建索引」"会安静地失败：段文件删不掉（映射没释放 / 杀软捏着），重建落在一份
    /// 半删目录上跑完，实测产出 **4,802 条**（同一台机器正常是 171,352 条）的索引，
    /// 并且照常写 `Done=true`、状态页写"索引已就绪"。
    ///
    /// 清空是"重建"的前提。前提不成立就必须让这一轮**失败**，而不是产出一份假索引 ——
    /// 所以这里改成返回"确实清干净了没有"，调用方据此决定要不要往下走。
    /// </summary>
    private static bool TryClearIndex(string dir)
    {
        lock (WriteGate)
        {
            try
            {
                /* ★ 2026-12-12：目录都要清空了，留底清单一起放掉。否则重建过程中一旦
                 * 触发自愈，上一份索引里没提交的文档会被重放进新索引 —— 那些路径可能
                 * 根本不在本次扫描的根里，重扫永远补不掉它们（真正的幽灵条目）。 */
                ForgetPendingReplayLocked();
                if (!Directory.Exists(dir)) { Directory.CreateDirectory(dir); return true; }
                foreach (string file in Directory.EnumerateFiles(dir))
                {
                    try { File.Delete(file); } catch (Exception ex) { CoreLog.Swallow(ex, "删除索引文件"); }
                }
                foreach (string sub in Directory.EnumerateDirectories(dir))
                {
                    try { Directory.Delete(sub, true); } catch (Exception ex) { CoreLog.Swallow(ex, "删除索引子目录"); }
                }
                return !HasIndexArtifacts(dir);
            }
            catch (Exception ex) { CoreLog.Swallow(ex, "清空索引目录"); return false; }
        }
    }

    /// <summary>老的 names.bin / dirs.bin 快照挪走：迁移完成后它没有任何用途，留着只会误导。</summary>
    private static void DeleteLegacySnapshot()
    {
        try
        {
            if (!Directory.Exists(LegacyDir)) return;
            Directory.Delete(LegacyDir, true);
            CoreLog.Info("已删除旧的内存快照目录：" + LegacyDir);
        }
        catch (Exception ex) { CoreLog.Swallow(ex, "删除旧索引快照"); }
    }

    // ─────────────────────────── P/Invoke ───────────────────────────

    /// <summary>
    /// `ipidx_delete_prefix` 的原始导入（TD-10）。
    ///
    /// 为什么这条导入在这里，而不是在 `TantivyApi`（那一层的规矩是所有 FFI 都在它一个文件里）：
    /// 它只有**这一个**调用点（<see cref="TryDeletePrefix"/>），参数形状也与 `DeletePaths`
    /// 不同（一组**目录前缀**，不是一组路径）。放这里，读到前缀删除的人在同一屏里就能看到
    /// ABI 边界在哪；`TantivyApi` 那边也就不用为一个方法开一个新形状。
    /// </summary>
    [System.Runtime.InteropServices.DllImport("ipidx", EntryPoint = "ipidx_delete_prefix",
        CallingConvention = System.Runtime.InteropServices.CallingConvention.Cdecl)]
    private static extern long NativeDeletePrefix(byte[] json, nuint len);
}

/// <summary>一次目录变更批次。</summary>
internal sealed class WatcherBatch
{
    public List<string> Deleted { get; } = new();
    public List<string> Upserted { get; } = new();

    /// <summary>
    /// 要**按目录前缀**删整棵子树的路径（TD-10）。
    ///
    /// 为什么单开一个列表而不是混进 <see cref="Deleted"/>：两条列表的下游语义不同 ——
    /// <see cref="Deleted"/> 是"这些精确路径的条目该没了"（走 `ipidx_delete_paths`，
    /// 还带一本精确删除的重试账），而这里每一项是"这棵子树里的条目都该没了"
    /// （走 `ipidx_delete_prefix`）。混在一起就得在下游每次都判"这一项到底是路径还是前缀"，
    /// 而判错的代价是"要么删不掉子树、要么把一整棵误删"。
    ///
    /// 同一个路径**两条都要有**：目录自己那条记录不带尾部分隔符，不在前缀区间里。
    /// </summary>
    public List<string> DeletedPrefixes { get; } = new();
}

internal static class FileInfoExtensions
{
    /// <summary>取最后修改时间；取不到就返回 Unix epoch（ToDay 会把它夹到合法范围）。</summary>
    public static DateTime WriteTime(this FileInfo info)
    {
        try { return info.LastWriteTime; }
        catch { return DateTime.UnixEpoch; }
    }
}
