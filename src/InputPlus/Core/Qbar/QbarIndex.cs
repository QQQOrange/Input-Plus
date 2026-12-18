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
internal static partial class QbarIndex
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
     * 代价：新文件最晚 CommitIntervalMs（60 秒）+ 定时器回调的调度抖动可搜（原 15 秒）。
     * 拿"晚 45 秒"换"不再周期性吃 5 个核"。
     *
     * ★ v1.9.40：上面那句"最晚 1 分钟可搜"曾经是假的 —— 60 秒这道时间闸只有
     * ShouldCommit 在读，而它的全部调用点都是"判 false 就直接 return"，没有任何定时器
     * 会在到点时回来看一眼。磁盘上没有后续 watcher 事件时，pending=1 的那条要等到
     * "下一次无关的写事件"才顺带被提交（用户刚新建/改名的文件长时间搜不到）。
     * 现在由纯函数 <see cref="CommitTimerDelay"/> 给出延迟、<see cref="CommitTick"/>
     * 到点调 Flush 兑现它；<see cref="Stop"/> 也会先尽力把剩余 pending 落盘而不是静默丢弃。 */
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

    /* volatile：写方在删除 worker / 删除线程（QbarIndex.Delete.cs），读方在界面线程拼错误消息
     * （QbarIndex.Api.cs）。不加的话界面线程可能读到**上一次**删除留下的旧原话，
     * 把一条错的失败原因报给用户。 */
    /// <summary>最后一次删除失败的原话（注入的那次也有话说，见 <see cref="SetDeleteFaultForTest"/>）。</summary>
    private static volatile string _deleteError = "";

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
    /// 超预算的**原因**，给日志用（纯函数，自检钉住两种情形）。QA 2026-12-14.
    ///
    /// ## 为什么需要它：`已满（0/24,000 条）` 是自相矛盾的
    ///
    /// 判据有两个完全不同的触发口径，改造前共用一句"重放缓冲已满（retained/Max）"：
    ///   · **攒满了**：留底已经接近上限，再来一小批就超 —— retained 大，incoming 小；
    ///   · **一批就超**：留底是空的，但这一批自己就比整个预算还大（整棵子树重扫，
    ///     实测 39,286 条 > 24,000）—— retained 是 0。
    ///
    /// 后者照原样打出来就是 `重放缓冲已满（0/24,000 条）`：缓冲明明是空的，
    /// 日志却说它满了，读的人只会怀疑是打印错了。2026-12-11~14 共 191 条这种记录，
    /// 其中相当一部分 `retained=0`。两种原因对应的处置也不同（一个是"等下一次提交腾空"，
    /// 一个是"这批本来就不该指望留底、该减小批次"），文案必须先分清。
    /// </summary>
    internal static string ReplayBudgetReason(int retained, int incoming)
    {
        if (incoming > PendingDocsMax)
        {
            return $"本批 {incoming:N0} 条本身就超出重放预算 {PendingDocsMax:N0} 条"
                   + $"（当前留底 {retained:N0} 条）";
        }
        return $"留底已有 {retained:N0} 条，再加本批 {incoming:N0} 条会超出预算 {PendingDocsMax:N0} 条";
    }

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

    /// <summary>
    /// v1.9.41：<see cref="LoadStats"/> 记「建索引于」时该用的 ticks —— 传了"这份索引建完的时刻"
    /// 就用它，没传（<c>default</c>，即这一轮刚建完）才用"现在"。
    ///
    /// 拆成纯函数只为一件事：让自检能钉住"这个参数真的被采用了"。LoadStats 是 private，
    /// 而且会置就绪、刷计数器、改状态相位 —— 自检不该为了看一个 ticks 去动全局状态。
    /// </summary>
    internal static long BuiltAtTicksOr(DateTime builtAt)
        => builtAt == default ? DateTime.Now.Ticks : builtAt.Ticks;

    /// <summary>
    /// 打开/复用索引之后把统计量读进来并置就绪。
    ///
    /// ★ v1.9.41：<paramref name="builtAt"/> 是"这份索引建完的时刻"。以前这里一律写
    /// <c>DateTime.Now</c>，于是**复用旧索引**那条路（<c>QbarIndex.Build.cs</c> 的
    /// <c>LoadStats(QbarPhase.Reused)</c>）把"上周建好的索引"说成"今天这次开机时建的" ——
    /// 设置页那一行「建索引于 …」每次重启都在撒谎。复用方现在把 state.json 里的时刻传进来。
    /// 不传（<c>default</c>）= 这一轮刚建完，用"现在"是对的。
    /// </summary>
    private static void LoadStats(QbarPhase phase, DateTime builtAt = default)
    {
        RefreshCounters(commit: false);
        Volatile.Write(ref _starting, 0);
        Interlocked.Exchange(ref _builtAtTicks, BuiltAtTicksOr(builtAt));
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

    /// <summary>
    /// 此刻还攒着没提交的条数（v1.9.40）。设置页的轮询与 <c>--index-status</c> 用它
    /// 决定还要不要把「待提交 N 条 · 最多再等 S 秒」显示出来 / 继续刷新。
    /// </summary>
    internal static int PendingCommits => Volatile.Read(ref _pendingSinceCommit);

    /// <summary>距上一次成功提交过了多少毫秒（v1.9.40）。</summary>
    internal static long MsSinceCommit => SinceCommit.ElapsedMilliseconds;

    /// <summary>
    /// 「待提交 N 条 · 最多再等 S 秒」那一行。<b>纯函数</b>（自检钉住，见 SelfTest.QbarCommit.cs）。
    ///
    /// 为什么必须有这一行：这道时间闸的 bug 形状是"状态全绿 + 刚建的文件搜不到" ——
    /// 只有把 pending 和剩余时间摆到台面上，状态才不再撒谎。
    /// </summary>
    /// <returns>没有待提交时返回空串（调用方据此决定加不加这一行）。</returns>
    internal static string DescribePendingCommit(int pending, long elapsedMs)
    {
        if (pending <= 0) return "";
        long remaining = CommitIntervalMs - elapsedMs;
        /* 上限一个整周期：elapsedMs 为负这种异常输入也不许报出超过 60 秒的等待。 */
        if (remaining > CommitIntervalMs) remaining = CommitIntervalMs;
        if (remaining <= 0) return $"待提交 {pending} 条 · 下一拍就落盘";
        long seconds = (remaining + 999) / 1000;   // 向上取整：还剩 1 ms 也要说"再等 1 秒"
        return $"待提交 {pending} 条 · 最多再等 {seconds} 秒";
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
                               Problem, WriteFaultNote, LastHealText,
                               PendingCommits, MsSinceCommit);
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
                                           string lastHeal = "",
                                           /* ★ v1.9.40：只许在末尾追加可选参数，默认值必须让既有文本逐字不变
                                            * （SelfTest.QbarReport.cs 的 4 处调用把措辞钉死了）。
                                            * 有待提交时在"索引可用"这一支的尾巴接「 · 待提交 N 条 · 最多再等 S 秒」。 */
                                           int pendingCommit = 0, long msSinceCommit = 0)
    {
        problem ??= "";
        /* ★ v1.9.41：不知道建索引时间时不许把 `0001-01-01 00:00:00` 摆给用户看。
         * builtAt 为 MinValue 只有一个来源 —— `BuiltAt` 在 `_builtAtTicks == 0`
         * （这一轮还没建完/没打开过索引）时的返回值；那是"不知道"，不是"公元 1 年"。
         * 真实日期走原样格式化，措辞逐字不变（SelfTest.QbarReport.cs 的 4 处调用钉着）。 */
        string builtAtText = builtAt == DateTime.MinValue ? "未知" : builtAt.ToString("yyyy-MM-dd HH:mm:ss");
        string counts = $"{files:N0} 个文件 / {dirs:N0} 个目录 · {bytes / 1024.0 / 1024.0:0.0} MB · "
                        + "建索引于 " + builtAtText;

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
        /* ★ v1.9.40：待提交文案为空（pending <= 0 / 没传）时一个字符都不加。 */
        string pendingText = DescribePendingCommit(pendingCommit, msSinceCommit);
        if (pendingText.Length > 0) counts += " · " + pendingText;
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
            QbarIndexWatcher.Start(final.ToArray(), token,
                (batch) => OnWatcherBatch(batch, token, generation),
                root => MarkDirtyAndRescan(root, token, generation), generation);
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

    /// <summary>
    /// F02：watcher 批次落库 —— 带**代次闸**。
    ///
    /// onDirty 早就捕获了本轮自己的 token/generation（见 StartWatchers 的注释 G-04），
    /// 而 onBatch 以前是裸方法组传进来的（不认代次）：上一轮残余的批次会被写进新一轮的索引，
    /// 重建后同一个文件能搜出两条。批次入的是 <see cref="WatcherWriteQueue"/> 的单消费队列，
    /// 队列出队时已经按代次判过一次（<see cref="IsRoundStale"/>），这里是第二道闸
    /// （队列线程与直接调用两条路都要挡住）。
    /// </summary>
    private static void OnWatcherBatch(WatcherBatch batch, CancellationToken token, int generation)
    {
        if (IsRoundStale(token, generation)) return;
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
