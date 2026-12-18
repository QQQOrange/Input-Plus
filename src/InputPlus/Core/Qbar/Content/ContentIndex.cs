using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Text.Json;
using InputPlus.Core.Localization;
using InputPlus.Core.Qbar;
using InputPlus.Core.Qbar.Search;
using InputPlus.Core.Settings;
using InputPlus.Core.Windows;

namespace InputPlus.Core.Qbar.Content;

/// <summary>
/// 正文索引服务：把白名单文件里的文字抽出来，写进**自己那套** tantivy 索引
/// （`%Data%\file-content-tantivy`），与文件名索引完全解耦。
///
/// 为什么解耦：
///   · 正文索引体积是文件名索引的十几倍，段合并会拖慢"打两个字就出结果"的查询；
///   · 用户要能在设置里单独关掉/重建/清空它，而不牵连 67 万条文件名索引；
///   · 抽 PDF 可能卡住（损坏文件），绝不能让它把文件搜索也一起卡死。
///
/// 线程模型：
///   · 一个后台**构建**线程（首次/重建）：广度优先枚举 → 抽取 → 批量写 → 提交；
///   · 一个后台**增量**线程：吃 watcher 丢进来的路径，去抖后先删后加。
/// 两者都 BelowNormal 优先级、单消费者，宁可慢也不和前台抢 IO。
/// </summary>
internal static class ContentIndex
{
    /// <summary>与 Rust 的 `CONTENT_SCHEMA_VERSION` 必须同值；不一致就整体重建。</summary>
    internal const int SchemaVersion = 1;

    /// <summary>扫描阶段最多看多少条目录项（不是"收录多少文件"）。</summary>
    private const long MaxScanEntries = 1_500_000;

    /// <summary>扫描阶段最多花多少毫秒 —— 扫盘根时目录项可能是几百万条。</summary>
    private const int MaxScanMs = 180_000;

    /// <summary>抽取批次大小：太大提交一次要合并很久，太小段太碎。</summary>
    private const int BuildBatch = 512;

    /// <summary>增量每轮最多处理多少个文件（剩下的丢弃，等下次重建补）。</summary>
    private const int IncrementalBatch = 40;

    /// <summary>
    /// 增量提交的最小间隔。
    ///
    /// ★ 2026-12-03：原来是 1500ms。配上面"每轮最多 40 条"的上限，等价于
    /// "只要 watcher 有流量就每 1.5 秒 commit 一次"，每次产出一个 4~40 文档的微段；
    /// 而 tantivy 的 LogMergePolicy 是 min_num_segments=8 —— 段数一到 8 就合并，
    /// 于是**一直在合并**：每次 commit 还要 reader.reload() 重开全部分段读取器。
    /// 实测 meta.json 里 8 个微段分别只有 4/15/16/27/31/36/39/42 条文档，
    /// 24k 文档的索引占了 167MB，内存锯齿 ±100~200MB、CPU 常年几个核。
    ///
    /// 与文件名索引对齐到 60 秒（那边也是这么权衡的）：代价是正文搜索的新鲜度
    /// 从 1.5 秒变成最多 1 分钟，换来段不再碎、合并不再常驻。
    /// </summary>
    private const int IncrCommitIntervalMs = 60_000;

    /// <summary>
    /// 一次进度快照（界面只认这个）。
    ///
    /// <paramref name="Code"/> 是 v1.9.10 加的：界面**不许**再拿 <paramref name="Phase"/>
    /// 这串中文去比较/分支（原来 <c>info.Phase == "就绪"</c> 那种写法，改一个字就静默失效）。
    /// <paramref name="Phase"/> 保留给日志与诊断，界面一律用 <paramref name="Code"/>。
    /// </summary>
    internal readonly record struct ProgressInfo(
        bool Building, string Phase, int Percent, long Docs, long Failed, long Skipped, long Visited,
        ContentPhase Code);

    /// <summary>进度变化。界面（右下角进度条 + 设置页）订阅它；回调可能在后台线程。</summary>
    internal static event Action<ProgressInfo>? ProgressChanged;

    private static string DefaultDir => Path.Combine(AppPaths.DataDir, "file-content-tantivy");

    private static string _dir = DefaultDir;
    private static string StatePath => Path.Combine(_dir, "state.json");

    private static readonly object Gate = new();
    private static readonly object WriteGate = new();
    private static readonly ConcurrentQueue<string> Changed = new();
    private static readonly ConcurrentQueue<string> Deleted = new();

    private static int _started;
    private static int _ready;

    /* ── 按需打开 / 空闲释放（v1.7.75）─────────────────────────────
     *
     * 正文索引是最大的一块常驻开销：写缓冲（2×32MB）+ 191MB mmap + 抽正文的 CPU。
     * 用户大多数时候只按文件名搜，正文索引根本用不上 —— 那就不该常驻。
     * 现在：启动不碰它；第一次查正文时由 Search → EnsureAwake 打开；
     * 连续 15 分钟没人查就 Stop()（关 writer、放映射）。
     * 不会自动"抽全盘"：没建过时只把状态说清楚，构建留给设置页明确点击。
     */
    private static int _awake;
    private static long _lastUseTicks;
    private static int _idleTimerStarted;
    private static System.Threading.Timer? _idleTimer;
    private static readonly int IdleSleepMs =
        int.TryParse(Environment.GetEnvironmentVariable("CLP_CONTENT_IDLE_SEC"), out int idleSec) && idleSec > 0
            ? idleSec * 1000
            : 5 * 60 * 1000;

    internal static void Touch() => Interlocked.Exchange(ref _lastUseTicks, Environment.TickCount64);

    /// <summary>要查正文了：没打开就打开（不建索引、不阻塞调用方 —— 打开在调用线程上，通常几十毫秒）。</summary>
    internal static void EnsureAwake(string reason)
    {
        try
        {
            Touch();
            if (Volatile.Read(ref _ready) == 1 || Volatile.Read(ref _started) == 1) return;
            if (QbarIndex.IsSelfTestProcess()) return;
            if (!ContentNative.Available) return;

            _options = ReadOptions();
            if (!_options.Enabled) { SetPhase(ContentPhase.Disabled); return; }

            CoreLog.Info("正文索引：按需唤醒（" + reason + "）");
            StartCore(allowBuild: false);
            StartIdleTimer();
        }
        catch (Exception ex) { CoreLog.Swallow(ex, "正文索引按需唤醒"); }
    }

    private static void StartIdleTimer()
    {
        if (Interlocked.Exchange(ref _idleTimerStarted, 1) == 1) return;
        _idleTimer = new System.Threading.Timer(_ => IdleTick(), null, 30_000, 30_000);
    }

    private static void IdleTick()
    {
        try
        {
            if (Volatile.Read(ref _started) == 0 && Volatile.Read(ref _ready) == 0) return;
            long last = Interlocked.Read(ref _lastUseTicks);
            if (last == 0 || Environment.TickCount64 - last < IdleSleepMs) return;

            CoreLog.Info("正文索引：空闲 " + (IdleSleepMs / 60000) + " 分钟，关闭释放内存");
            Stop();
            Volatile.Write(ref _awake, 0);
            SetPhase(ContentPhase.Asleep);
        }
        catch (Exception ex) { CoreLog.Swallow(ex, "正文索引空闲释放"); }
    }

    /// <summary>
    /// "写锁被占用"时已经重试了几次（见 Start 里的锁分支）。
    /// 上限 3 次、间隔递增，之后保持索引原样、等下次入口再试。
    /// </summary>
    private static int _lockBusyRetries;

    /// <summary>
    /// 占用重试时要沿用的 allowBuild（1 = 允许后台抽正文）。
    ///
    /// 必须记下来：第一次打开是"用户只是查一下"（allowBuild=false）还是
    /// "设置页点了重建"（true），重试时不能一律放行建索引 ——
    /// 否则查一次正文就会在后台抽全盘。
    /// </summary>
    private static int _lockBusyAllowBuild;

    /// <summary>占用重试的定时器回调：按第一次调用时的 allowBuild 重新打开一次。</summary>
    private static void RetryAfterLockBusy()
    {
        try { StartCore(allowBuild: Volatile.Read(ref _lockBusyAllowBuild) == 1); }
        catch (Exception ex) { CoreLog.Swallow(ex, "正文索引：占用重试"); }
    }

    /// <summary>占用重试的定时器（只留一个，连续 Start 不会叠出一串）。</summary>
    private static System.Threading.Timer? _lockRetryTimer;
    private static int _building;
    private static int _incrementStarted;
    private static CancellationTokenSource? _cts;

    /// <summary>
    /// 正文索引的**状态机**（v1.9.10）。
    ///
    /// ── 为什么要有这个枚举 ────────────────────────────────────────
    ///
    /// 以前 <see cref="_status"/> 是二十来处 `_status = "……"` 各写各的中文，
    /// 而设置页把它**原样**塞进界面。中文界面看不出问题，英文界面里那半句永远是中文
    /// （"正在抽取正文 1.4 万/6.7 万" 直接印在英文进度条上）。
    ///
    /// 试过在 UI 侧按中文串做 switch / Contains 映射 —— **明确放弃**：
    /// 文案改一个字，映射就静默失效，界面退回中文而且没有任何报错，比现在更难查。
    /// 也试过"整句查字典"，同样不行：这些串带计数（`正在抽取正文 13742/67123`），
    /// 整句匹配不上。
    ///
    /// 所以状态**只有一个来源**：这个枚举。日志里的中文由
    /// <see cref="StatusZh"/> 从枚举派生，界面里的译文由 UI 侧从同一个枚举派生，
    /// 两边不会各写各的漂移。加一个新状态而忘了配文案，自检会红
    /// （见 <c>SelfTest.TestIndexStatusText</c>）。
    ///
    /// ── 枚举值的粒度 ─────────────────────────────────────────────
    ///
    /// 按"用户看到的结论"分，不按代码分支分。`OpenFailed` / `StaleSchema` /
    /// `StartFailed` 看上去都是"打不开"，但设置页要显示的下一句话完全不同
    /// （换版本？删目录？看日志？），合成一个就等于把可行动的信息磨掉。
    /// </summary>
    internal enum ContentPhase
    {
        /// <summary>进程刚起来，还什么都没做。</summary>
        Unknown,
        /// <summary>用户在设置里关掉了正文索引。</summary>
        Disabled,
        /// <summary>自检进程：绝不碰用户的索引。</summary>
        SelfTest,
        /// <summary>ipidx.dll 缺失/加载失败，正文索引这条路整条不通。</summary>
        Unavailable,
        /// <summary>空闲太久，已释放内存；下次查询自动唤醒。</summary>
        Asleep,
        /// <summary>索引目录里没有可沿用的索引，而本次又不允许建（运行时按需唤醒）。</summary>
        NotBuilt,
        /// <summary>tantivy 写锁被另一个实例占着，正在/已经放弃重试；索引文件一个字节没动。</summary>
        LockBusy,
        /// <summary>用户点了重建，但旧索引目录删不掉（杀软/同步盘/残留句柄）。</summary>
        RebuildFailed,
        /// <summary>用户点了重建，正在收尾/重启构建。</summary>
        Rebuilding,
        /// <summary>扫描阶段（枚举文件、按预算截断）。</summary>
        Scanning,
        /// <summary>抽取阶段（逐个文件抽正文、分批提交）。</summary>
        Extracting,
        /// <summary>索引可用。</summary>
        Ready,
        /// <summary>用户清空了正文索引（保留索引目录）。</summary>
        Cleared,
        /// <summary>本轮构建被取消（退出/重建/关开关），下次启动继续。</summary>
        Interrupted,
        /// <summary>本轮构建失败（写入通道断了 / 抽取抛异常）。</summary>
        Failed,
        /// <summary>索引目录打不开（不是锁的问题，清目录重建之后仍然失败）。</summary>
        OpenFailed,
        /// <summary>索引是旧版本程序建的，schema 不匹配，而自动清除也失败了。</summary>
        StaleSchema,
        /// <summary>启动路径抛了异常（兜底，正常不该出现）。</summary>
        StartFailed,
    }

    /* ★ 用 int 存枚举而不是 `volatile ContentPhase`：C# 的 volatile 不允许枚举类型，
     * 而这里确实需要"后台抽取线程写、界面线程读"的可见性保证。
     * 枚举的底层类型是 int，Volatile.Read/Write 读写它和读一个 int 完全一样。 */
    private static int _phaseCode = (int)ContentPhase.Unknown;

    /// <summary>
    /// 状态里那句**可变的尾巴**（计数、路径、错误原因）。
    ///
    /// 拆出来的理由：中文句子由 <see cref="StatusZh"/> 从枚举拼，而"1.4 万/6.7 万"
    /// 这种数字必须留在外面 —— 它不是文案的一部分，是这一次的实测值。
    /// UI 侧用它自己的模板重新拼（见 <c>UI.IndexStatusText.ContentPhaseText</c>）。
    /// </summary>
    private static volatile string _statusDetail = "";

    private static volatile string _status = StatusZh(ContentPhase.Unknown);
    private static volatile string _problem = "";
    private static long _docs;
    private static long _bytes;
    private static long _failed;
    private static long _skipped;
    private static long _addedThisRun;
    private static int _lastCommitMs;
    private static int _progress;      // 0-100，-1 = 不确定
    private static volatile string _phase = "空闲";
    private static long _visited;
    private static long _lastPublishTick;

    private static QbarContentOptions _options = new();

    /// <summary>本次构建用的根目录（诊断/命令行用）。</summary>
    private static string[] _roots = Array.Empty<string>();

    internal static IReadOnlyList<string> Roots => _roots;

    // ─────────────────────────── 对外状态 ───────────────────────────

    internal static string IndexDir => _dir;

    internal static bool Enabled
    {
        get { lock (Gate) return _options.Enabled; }
    }

    internal static bool Ready => Volatile.Read(ref _ready) == 1;

    internal static bool Building => Volatile.Read(ref _building) == 1;

    internal static string Status => _status;

    /// <summary>
    /// 当前状态（枚举）。**界面一律读这个**，不要读 <see cref="Status"/> ——
    /// 那串中文是给日志和命令行看的。
    /// </summary>
    internal static ContentPhase CurrentPhase => (ContentPhase)Volatile.Read(ref _phaseCode);

    /// <summary>状态尾巴里那句实测值（计数/路径/原因），可能为空。</summary>
    internal static string StatusDetail => _statusDetail;

    /// <summary>
    /// 改状态：**唯一**的写入口。
    ///
    /// 三件事一次做完 —— 记住枚举、记住尾巴、把 <see cref="_status"/> 从枚举派生出来。
    /// 分散成 `_status = "…"` 那种写法正是 v1.9.10 要修的病根：
    /// 只要有人漏配一次，日志和界面就会说两件不同的事，而且没人会发现。
    /// </summary>
    private static void SetPhase(ContentPhase phase, string detail = "")
    {
        Volatile.Write(ref _phaseCode, (int)phase);
        _statusDetail = detail;
        _status = StatusZh(phase, detail);
    }

    /// <summary>
    /// 把状态机翻译成**日志/命令行**用的中文。
    ///
    /// 这个函数是 <see cref="_status"/> 的唯一来源，也是界面译文所依据的
    /// <see cref="PhaseKey"/> 的同一份真源。加新枚举值必须在这里给出中文，
    /// 否则自检红（`SelfTest.TestIndexStatusText`）。
    /// </summary>
    internal static string StatusZh(ContentPhase phase, string detail = "")
        => phase switch
        {
            ContentPhase.Unknown => "未启动",
            ContentPhase.Disabled => "正文索引已关闭",
            ContentPhase.SelfTest => "自检进程不建正文索引",
            ContentPhase.Unavailable => "正文索引不可用",
            ContentPhase.Asleep => "正文索引已休眠（空闲释放，下次查询自动唤醒）",
            ContentPhase.NotBuilt => "正文索引还没建立（设置 → 搜索 →「重建正文索引」）",
            /* 重试那几次要走一句带秒数的（见 StartCore 的锁分支），尾巴就是那句话。 */
            ContentPhase.LockBusy => detail.Length > 0
                ? detail
                : "正文索引正被另一个实例占用，本次跳过（索引文件保留）",
            ContentPhase.RebuildFailed => "重建正文索引失败：旧索引目录删不掉",
            ContentPhase.Rebuilding => "正在重建正文索引",
            ContentPhase.Scanning => detail.Length > 0 ? detail : "正在扫描文件",
            ContentPhase.Extracting => detail.Length > 0 ? detail : "正在抽取正文",
            ContentPhase.Ready => "正文索引就绪",
            ContentPhase.Cleared => "正文索引已清空",
            ContentPhase.Interrupted => "正文索引建立被中断",
            /* 写入失败时尾巴就是 <see cref="_problem"/> 原文（"写入正文失败：…"），
             * 那才是能排查的那一句；没有尾巴才退回一句概括。 */
            ContentPhase.Failed => detail.Length > 0 ? detail : "建立正文索引失败",
            /* 清目录只删掉一半时那句更具体的实话也走这条（尾巴 = 整句）。 */
            ContentPhase.OpenFailed => detail.Length > 0 ? detail : "打开正文索引失败",
            ContentPhase.StaleSchema => "正文索引版本过旧，自动清除失败",
            ContentPhase.StartFailed => "正文索引启动失败",
            _ => "未启动",
        };

    /// <summary>
    /// 这个状态对应的**中文原句**（= 语言包里的键）。
    ///
    /// 用中文原句当键是本项目的既有约定（见 <c>Loc</c> 的注释）：英文包里没有这条就
    /// 显示原文，不会出现 `content.phase.ready` 这种 ID。
    /// </summary>
    internal static string PhaseKey(ContentPhase phase) => StatusZh(phase);

    /// <summary>
    /// 界面用的**已翻译**短句（英文界面英文、中文界面中文原文）。
    ///
    /// 只给"状态"这一句，不带计数尾巴：尾巴里是 `13742/67123` 这种实测值，
    /// 界面用 <c>UI.ContentPhaseText.Progress</c> 自己的模板重拼一次。
    /// </summary>
    internal static string StatusText => Loc.T(PhaseKey(CurrentPhase));

    internal static string Problem => _problem;

    internal static long Docs => Interlocked.Read(ref _docs);

    internal static long Bytes => Interlocked.Read(ref _bytes);

    internal static long Failed => Interlocked.Read(ref _failed);

    internal static long Skipped => Interlocked.Read(ref _skipped);

    internal static int LastCommitMs => Volatile.Read(ref _lastCommitMs);

    internal static int Progress => Volatile.Read(ref _progress);

    internal static string Phase => _phase;

    internal static long Visited => Interlocked.Read(ref _visited);

    /// <summary>发一次进度快照。节流到"百分比变了或过了 400ms"，否则扫描阶段会刷爆界面。</summary>
    private static void PublishProgress(int percent, bool force = false)
    {
        int now = Environment.TickCount;
        int last = (int)Interlocked.Read(ref _lastPublishTick);
        if (!force && percent == _progress && unchecked(now - last) < 400) return;
        Interlocked.Exchange(ref _lastPublishTick, now);
        _progress = percent;

        var handler = ProgressChanged;
        if (handler == null) return;
        try
        {
            handler(new ProgressInfo(Building, _phase, percent, Docs, Failed, Skipped, Visited, CurrentPhase));
        }
        catch (Exception ex) { CoreLog.Swallow(ex, "正文索引进度回调"); }
    }

    /// <summary>失败原因计数（诊断用）：reason → 条数。</summary>
    private static readonly ConcurrentDictionary<string, int> _failReasons = new(StringComparer.OrdinalIgnoreCase);

    internal static string FailReasons
    {
        get
        {
            if (_failReasons.IsEmpty) return "";
            var parts = _failReasons.OrderByDescending(kv => kv.Value).Take(6)
                                    .Select(kv => kv.Key + " " + kv.Value);
            return string.Join(" · ", parts);
        }
    }

    /// <summary>
    /// 人类可读的条数：中文界面「1.4 万」，其它语言「14,000」（v1.9.10）。
    ///
    /// ★ 为什么必须跟着语言走：`万` 是汉字。以前这里无条件产出「1.4 万」，
    /// 而它被塞进 <c>Loc.F(" · 已入库 {0} 条", …)</c> 这种**已翻译**的模板里 ——
    /// 英文界面上就成了 `· 14,000 indexed` 旁边挂着 `1.4 万`，同一行两个数字系统。
    ///
    /// 判据用 <see cref="Loc.Culture"/> 而不是语言代码字符串：`zh` / `ja` / `ko`
    /// 三个语种都按万进位读，其它一率千分位。日志里中文照旧（中文界面 = zh-CN）。
    /// </summary>
    internal static string FormatCount(long n)
        => n >= 10000 && UsesMyriad
            ? (n / 10000.0).ToString("0.0", Loc.Culture) + " 万"
            : n.ToString("N0", Loc.Culture);

    /// <summary>当前语言是不是按「万」进位（中日韩）。</summary>
    private static bool UsesMyriad
        => Loc.Culture.TwoLetterISOLanguageName is "zh" or "ja" or "ko";

    internal static string FormatSize(long bytes)
    {
        if (bytes >= 1024L * 1024 * 1024) return (bytes / 1024.0 / 1024 / 1024).ToString("0.00") + " GB";
        if (bytes >= 1024L * 1024) return (bytes / 1024.0 / 1024).ToString("0.0") + " MB";
        if (bytes >= 1024) return (bytes / 1024.0).ToString("0") + " KB";
        return bytes + " B";
    }

    /// <summary>
    /// 错误串是不是"索引写锁被别人占着"。
    ///
    /// tantivy 的报错是这个样子：
    ///   Failed to acquire Lockfile: LockBusy. Some("Failed to acquire index lock. …")
    /// 这种情况**绝不能删索引目录**：数据是好的，只是另一个进程（上一个实例、正在退出的实例、
    /// 或者用户同时开了便携版）持有写锁。
    /// </summary>
    private static bool LooksLikeLockBusy(string? error)
    {
        if (string.IsNullOrEmpty(error)) return false;
        return error.Contains("LockBusy", StringComparison.OrdinalIgnoreCase)
               || error.Contains("Lockfile", StringComparison.OrdinalIgnoreCase)
               || error.Contains("index lock", StringComparison.OrdinalIgnoreCase)
               || error.Contains("IndexWriter", StringComparison.OrdinalIgnoreCase);
    }

    // ─────────────────────────── 生命周期 ───────────────────────────

    /// <summary>
    /// 启动（幂等、非阻塞）。关掉开关时只关闭索引，不建任何东西。
    ///
    /// v1.7.75：启动路径不再调它；运行时由 <see cref="EnsureAwake"/> 打开，
    /// 只有 CLI / 设置页"重建"这种明确动作才走这里（允许自动建索引）。
    /// </summary>
    internal static void Start() => StartCore(allowBuild: true);

    private static void StartCore(bool allowBuild)
    {
        try
        {
            if (Interlocked.CompareExchange(ref _started, 1, 0) != 0) return;

            Touch();
            StartIdleTimer();

            if (QbarIndex.IsSelfTestProcess())
            {
                SetPhase(ContentPhase.SelfTest);
                return;
            }

            _options = ReadOptions();
            if (!_options.Enabled)
            {
                SetPhase(ContentPhase.Disabled);
                Interlocked.Exchange(ref _started, 0);
                return;
            }
            if (!ContentNative.Available)
            {
                _problem = ContentNative.Available ? "" : TantivyApi.StatusText;
                SetPhase(ContentPhase.Unavailable);
                CoreLog.Warn("正文索引未启动：" + _problem);
                return;
            }

            _dir = string.IsNullOrWhiteSpace(_options.IndexDir) ? DefaultDir : _options.IndexDir!.Trim();
            Directory.CreateDirectory(_dir);

            int rc = ContentNative.Open(_dir);
            if (rc != 0)
            {
                /* ★ 2026-12-03：**锁被占 ≠ 索引坏了**。
                 *
                 * 现场：每次开机/重启都能在 app.log 里看到
                 *   Failed to acquire Lockfile: LockBusy …；清掉索引目录重建一次
                 * 然后是几十秒到几分钟的满核重建（用户报的"内存三百多兆、风扇响"）。
                 * 真实原因往往只是**上一个实例/正在退出的实例还持有 tantivy 的写锁**，
                 * 或者上一次被强杀留下了锁文件 —— 索引本身是好的。
                 * 把 475MB 的索引整个删掉重建，既费 CPU/内存，又让正文搜索在这段时间里不可用。
                 *
                 * 这里先认锁：命中就**只跳过本次启动**（文件一个都不动），
                 * 后面 Qbar 搜索 / 设置页「重建」入口还能再调 Start()。
                 * 只有"锁不忙、却还是打不开"才走清目录重建那条路。 */
                _problem = ContentNative.LastError;
                if (LooksLikeLockBusy(_problem))
                {
                    /* 上一个实例/正在退出的实例还持有写锁：等它退干净再来。
                     * 常见于"退出后立刻重开"和"登录时两个实例抢同一份数据"。
                     * 绝不动索引文件 —— 那 475MB 重建一次要几分钟满核。 */
                    int attempt = Interlocked.Increment(ref _lockBusyRetries);
                    Interlocked.Exchange(ref _started, 0);
                    if (attempt <= 3)
                    {
                        /* ★ v1.7.80：**重试必须沿用这一次的 allowBuild**。
                         *
                         * 这里原来一律调 Start()（= allowBuild:true）。于是一个
                         * 最普通的场景会变成"用户只是打了一个词，程序在后台抽全盘"：
                         *   查正文 → EnsureAwake（allowBuild:false，明确不许抽全盘）
                         *   → 索引刚好被上一个实例占着 → 2 秒后重试 → Start() 放行建索引
                         *   → 几十万文件的正文抽取 + 段合并跑几分钟，风扇起飞。
                         * 用户那边只是滚动了一下结果列表，而设置页里「重建正文索引」
                         * 一次都没点过 —— 与下面 423 行那条"绝不在用户打字时突然开始抽全盘"
                         * 直接矛盾。所以把 allowBuild 记下来，重试时原样带过去。 */
                        _lockBusyAllowBuild = allowBuild ? 1 : 0;
                        int delay = 2000 * attempt;
                        SetPhase(ContentPhase.LockBusy,
                                  $"正文索引被占用，{delay / 1000.0:0.#} 秒后重试（索引文件保留）");
                        CoreLog.Warn($"正文索引被占用（第 {attempt}/3 次）：{delay}ms 后重试，不删索引"
                                     + (allowBuild ? "（本次允许建索引）" : "（仅打开，不建索引）"));
                        var timer = new System.Threading.Timer(_ => RetryAfterLockBusy(), null, delay, System.Threading.Timeout.Infinite);
                        _lockRetryTimer?.Dispose();
                        _lockRetryTimer = timer;
                        return;
                    }

                    SetPhase(ContentPhase.LockBusy);
                    CoreLog.Warn("正文索引被占用且重试 3 次仍失败，本次不重建：" + _problem);
                    return;
                }

                /* 索引目录坏了（段文件被杀软/同步盘删掉、commit 中断留下半截 meta）：
                 * 文件名索引那边遇到 -4/-7 是"清目录重建"的。这里对齐。
                 * 注意：走到这里说明**不是锁的问题**，删目录是最后手段。 */
                CoreLog.Warn($"打开正文索引失败（{rc}）：{_problem}；清掉索引目录重建一次");
                ContentNative.Close();
                /* ★ G-05：清目录必须**真的清掉**（v1.7.97）。
                 *
                 * 以前这里三句全是空 catch —— 删不掉（另一个实例占着 / 杀软捏住 / 权限）
                 * 也当删掉了，接着 CreateDirectory + Open：在一份**残缺目录**上重开，
                 * 索引看着"打开了"其实缺段，搜索结果随机缺文件，而且再也不会自愈。
                 * 这与 QbarIndex.OpenIndexWithRecovery 的严格判据不对称 ——
                 * 那边的清空失败会被后续 OpenEx 的返回码暴露出来。
                 *
                 * 现在区分"本来就不存在"（已经是想要的状态 = 成功）与"删不掉"（失败）：
                 * 后者**不能**当成功，直接放弃本次启动，索引文件一个都不动。
                 * state.json 就在 _dir 里（StatePath = Path.Combine(_dir, "state.json")），
                 * 目录清干净了它自然也没了。 */
                if (!TryClearIndexDir(_dir, out string clearError))
                {
                    /* ★ NEW-05（v1.7.98）：文案不能再说「原文件已保留」。
                     * TryClearIndexDir 是**逐个**删文件/子目录的 —— 删到第 N 个失败时，
                     * 前 N-1 个已经真的删掉了。「原文件已保留」会让现场排查以为目录
                     * 原封不动，从而把问题误判成"权限/占用"而不是"已经删了一半"。
                     * 行为本身没变（不重开、不在残缺目录上继续），只是把文案改成
                     * 与实际一致。 */
                    _problem = "清掉正文索引目录失败：" + clearError;
                    SetPhase(ContentPhase.OpenFailed,
                              "打开正文索引失败（索引目录只删了一部分，剩下删不掉）");
                    CoreLog.Warn(_problem + "；本次不重开、不在残缺目录上继续；"
                                 + "已删掉的文件无法从本程序恢复（清空前没有快照）");
                    Interlocked.Exchange(ref _started, 0);
                    return;
                }
                rc = ContentNative.Open(_dir);
            }
            if (rc != 0)
            {
                _problem = ContentNative.LastError;
                if (_problem.Contains("schema does not match", StringComparison.OrdinalIgnoreCase))
                {
                    /* ★ 说人话：tantivy 的原文是
                     *   Schema error: 'An index exists but the schema does not match.'
                     * 对用户零信息量 —— 他会以为"正文索引坏了"，却不知道该删什么。
                     * 真正发生的是：这份索引是**旧版本程序**建的，当前版本的字段定义和它对不上；
                     * 而且走到这里说明上面那次"清掉重建"也**没清掉**（清掉就重开成功了）。
                     * 所以这句话必须同时给出"是什么"和"自动处理失败了"，
                     * 并落到设置页上 —— 只写日志等于没说。其它错误文案保持原样。 */
                    _problem = "正文索引是旧版本建的，当前程序打不开，且自动清除失败：" + _problem;
                    SetPhase(ContentPhase.StaleSchema);
                }
                else
                {
                    SetPhase(ContentPhase.OpenFailed);
                }
                CoreLog.Warn("重建之后仍然打不开正文索引：" + _problem);
                /* 复位后下一次 Start() 还能再试，不至于一轮失败就永久关死。 */
                Interlocked.Exchange(ref _started, 0);
                return;
            }

            /* 打开成功：占用的重试计数与定时器都可以收掉了。 */
            Interlocked.Exchange(ref _lockBusyRetries, 0);
            try { _lockRetryTimer?.Dispose(); } catch { }
            _lockRetryTimer = null;

            lock (Gate)
            {
                _cts = new CancellationTokenSource();
            }

            var state = ReadState();
            string[] roots = BuildRoots();
            _roots = roots;
            bool reusable = state != null
                            && state.Version == SchemaVersion
                            && state.Done
                            && SameRoots(state.Roots, roots)
                            && Directory.Exists(_dir)
                            && state.BuiltAtTicks > 0;

            if (reusable)
            {
                LoadStats(ContentPhase.Ready);
                Volatile.Write(ref _ready, 1);
                Volatile.Write(ref _awake, 1);
                StartIncremental();
                return;
            }

            /* 没有可沿用的索引：
             *   · CLI / 设置页「重建」→ allowBuild=true，照旧后台抽正文（可能几十分钟）；
             *   · 运行时第一次查正文 → allowBuild=false，**绝不在用户打字时突然开始抽全盘**，
             *     只把状态说清楚（设置页有「重建正文索引」）。 */
            if (!allowBuild)
            {
                SetPhase(ContentPhase.NotBuilt);
                _problem = "";
                Interlocked.Exchange(ref _started, 0);
                CoreLog.Info("正文索引未建立：本次按需唤醒不自动构建");
                return;
            }

            StartBuild(roots, clearFirst: true);
        }
        catch (Exception ex)
        {
            CoreLog.Swallow(ex, "启动正文索引");
            _problem = ex.Message;
            SetPhase(ContentPhase.StartFailed);
            Interlocked.Exchange(ref _started, 0);
        }
    }

    internal static void Stop()
    {
        try
        {
            lock (Gate)
            {
                _cts?.Cancel();
            }
            ContentNative.Close();
            Volatile.Write(ref _ready, 0);
            Interlocked.Exchange(ref _started, 0);
        }
        catch (Exception ex) { CoreLog.Swallow(ex, "停止正文索引"); }
    }

    /// <summary>丢弃正文索引并重建（设置页按钮）。</summary>
    internal static void RequestRebuild()
    {
        try
        {
            lock (Gate)
            {
                _cts?.Cancel();
            }

            /* ★ 2026-12-11：取消之后**必须等抽取线程真的退出来**。
             *
             * 现场（用户机器）：点「重建正文索引」→ 上面这一句 Cancel → 紧跟着去删索引目录
             * → 删不掉但被空 catch 吞掉 → 照样 Start() → 在一份**根本没删掉的旧目录**上重开
             * → 老 schema 与当前程序对不上 →
             *   `Schema error: 'An index exists but the schema does not match.'`
             * 用户看到的就是"点了重建，报失败，还卡着不动"。
             *
             * 抽取线程（qbar-content-build，最低优先级）不会在 Cancel 的那一刻停：
             * 它可能正抱着 WriteGate 往 tantivy 里写批、正在 Commit，段合并动辄几百毫秒。
             * 所以这里是**有界**等待（100ms 一次轮询，最多 3 秒）。
             * 超时就继续往下走：那时删目录会如实失败，那是一个真实的结论，
             * 比在这里死等用户什么都看不到强得多。 */
            WaitBuildingExit(3000);

            ContentNative.Close();

            /* ★ 删旧索引改成**有界重试 + 严格判据**。
             *
             * 以前这里是 `Directory.Delete(recursive: true)` 包一层空 catch ——
             * 删不掉当删掉了，于是"重建"在一份旧/残缺目录上继续，最后以 schema 不匹配收场；
             * 用户看到的"失败"其实早在这两行就被注定了，而屏幕上没有任何线索。
             *
             * 现在改用 StartCore 里那条 schema 清理路径上的**同一个**判据
             * <see cref="TryClearIndexDir"/>（逐个删文件/子目录、删不掉如实返回原因）。
             * 重试 3 次、间隔 300ms：被杀软 / 同步盘 / 正在退出的抽取线程占住通常是**瞬时**的，
             * 三次都失败才算真的删不掉。
             * StatePath（state.json）就在 _dir 里，目录清干净了它自然也没了，
             * 不需要再单独删一次。 */
            if (!TryClearIndexDirWithRetry(out string clearError))
            {
                /* ★ 删不掉就**绝对不能** Start()。
                 *
                 * Start() 会 CreateDirectory + ContentNative.Open(_dir)：在一份旧/残缺目录上
                 * 重开，要么 schema 不匹配直接失败（用户现场），要么"打开了"但缺段 ——
                 * 索引看着能用，搜索结果却随机缺文件，而且再也不会自愈。
                 * 两种都比"明确失败"更糟，所以这里正常 return，把原因写进 _problem，
                 * 让设置页把那句话原样显示出来（不许只留在日志里）。 */
                _problem = "旧正文索引目录删不掉（可能被杀软、同步盘或残留句柄占着）：" + _dir
                           + "。请退出 Input Plus 后手动删掉这个目录，再点「重建正文索引」。";
                SetPhase(ContentPhase.RebuildFailed);
                Volatile.Write(ref _ready, 0);
                Interlocked.Exchange(ref _started, 0);
                /* 让界面立刻收到一次"已停"：它可能正挂着进度条等这一轮结束。 */
                PublishProgress(-1, force: true);
                CoreLog.Warn("重建正文索引中止（第三次清理仍失败：" + clearError + "）：" + _problem);
                return;
            }

            Interlocked.Exchange(ref _started, 0);
            Volatile.Write(ref _ready, 0);
            SetPhase(ContentPhase.Rebuilding);
            _problem = "";
            _docs = 0;
            _bytes = 0;
            _failed = 0;
            _skipped = 0;
            PublishProgress(0, force: true);
            Start();
        }
        catch (Exception ex) { CoreLog.Swallow(ex, "重建正文索引"); }
    }

    /// <summary>
    /// 有界等待构建线程退出：100ms 一次轮询 <see cref="_building"/>，最多 <paramref name="maxMs"/>。
    ///
    /// 只等一个标志而不是 Join 线程：构建线程退出的最后一步就是把这个标志清零
    /// （见 <see cref="BuildWorker"/> 的 finally），而线程句柄根本没保存。
    /// </summary>
    private static void WaitBuildingExit(int maxMs)
    {
        int waited = 0;
        while (Volatile.Read(ref _building) != 0 && waited < maxMs)
        {
            System.Threading.Thread.Sleep(100);
            waited += 100;
        }
        if (Volatile.Read(ref _building) != 0)
        {
            CoreLog.Warn($"重建正文索引：等抽取线程退出已超过 {maxMs}ms，继续下一步"
                         + "（旧索引目录若删不掉会如实失败，不会在一份旧目录上重开）");
        }
    }

    /// <summary>
    /// 有界重试清空索引目录：最多 3 次、间隔 300ms，每次都走严格的 <see cref="TryClearIndexDir"/>
    /// （逐文件/逐子目录删，删不掉就返回真实原因）。三次都失败时 <paramref name="error"/>
    /// 是**最后一次**的原因 —— 排查时要看的是"现在还缺什么"，不是第一次的瞬时占用。
    /// </summary>
    private static bool TryClearIndexDirWithRetry(out string error)
    {
        error = "";
        for (int attempt = 1; attempt <= 3; attempt++)
        {
            if (TryClearIndexDir(_dir, out string one))
            {
                error = "";
                return true;
            }
            error = one;
            CoreLog.Warn($"重建正文索引：清空索引目录第 {attempt}/3 次失败：{one}");
            if (attempt < 3) System.Threading.Thread.Sleep(300);
        }
        return false;
    }

    /// <summary>清空全部正文文档（保留索引目录）。</summary>
    internal static bool ClearAll()
    {
        try
        {
            lock (WriteGate)
            {
                if (!ContentNative.Clear())
                {
                    _problem = ContentNative.LastError;
                    return false;
                }
            }
            Interlocked.Exchange(ref _docs, 0);
            Interlocked.Exchange(ref _bytes, 0);
            WriteState(Array.Empty<string>(), done: false);
            Volatile.Write(ref _ready, 0);
            SetPhase(ContentPhase.Cleared);
            return true;
        }
        catch (Exception ex)
        {
            CoreLog.Swallow(ex, "清空正文索引");
            _problem = ex.Message;
            return false;
        }
    }

    // ─────────────────────────── 增量 ───────────────────────────

    /// <summary>文件名索引的 upsert 会同步投一份进来（新增/修改）。</summary>
    internal static void NotifyChanged(IEnumerable<string> paths)
    {
        if (!Ready || !_options.Enabled) return;
        /* 只收**用户目录**里的文件。
         * 文件名索引扫的是盘根（C:\、D:\），它报上来的路径里有大量程序目录、
         * 源码仓库、构建产物 —— 那些不该进正文索引（体积/耗时都会失控），
         * 也超出用户在设置页看到的那句"索引用户目录下的文档"的承诺。 */
        string[] roots = _roots;
        if (roots.Length == 0) return;
        /* 队列上限：文件名索引一次全量扫描会报上来几十万条路径，正文这边
         * 抽不完也没必要排队 —— 超过上限就丢，下一次「重建正文索引」会补上。 */
        if (Changed.Count > 20000) return;

        foreach (string p in paths)
        {
            if (string.IsNullOrEmpty(p)) continue;
            bool inside = false;
            foreach (string root in roots)
            {
                if (QbarRoots.IsSameOrUnder(p, root)) { inside = true; break; }
            }
            if (inside) Changed.Enqueue(p);
        }
    }

    /// <summary>删除事件：正文索引只删不抽。</summary>
    internal static void NotifyDeleted(IEnumerable<string> paths)
    {
        if (!_options.Enabled) return;
        foreach (string p in paths) Deleted.Enqueue(p);
    }

    private static void StartIncremental()
    {
        if (Interlocked.CompareExchange(ref _incrementStarted, 1, 0) != 0) return;
        var thread = new Thread(IncrementalLoop)
        {
            IsBackground = true,
            Name = "qbar-content-incr",
            Priority = ThreadPriority.Lowest,
        };
        thread.Start();
    }

    private static void IncrementalLoop()
    {
        while (true)
        {
            try
            {
                Thread.Sleep(600);
                if (!_options.Enabled) continue;

                var deleted = new List<string>();
                while (Deleted.TryDequeue(out string? d) && deleted.Count < 2000) deleted.Add(d);

                var changed = new List<string>();
                while (Changed.TryDequeue(out string? c) && changed.Count < IncrementalBatch) changed.Add(c);

                if (deleted.Count == 0 && changed.Count == 0) continue;

                ApplyIncremental(changed, deleted);
                /* 增量也要限速：文件名索引一次全量扫描会灌进来几万条路径，
                 * 连续抽 PDF 会把整机拖死（第一版就是这样）。剩下的留给下一轮，
                 * 队列超过上限时干脆丢弃，等用户点「重建正文索引」。 */
                Thread.Sleep(changed.Count >= IncrementalBatch ? 400 : 0);
            }
            catch (Exception ex)
            {
                CoreLog.Swallow(ex, "正文索引增量");
            }
        }
    }

    private static void ApplyIncremental(List<string> changed, List<string> deleted)
    {
        // 去重（大小写不敏感，Windows 路径）
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        changed = changed.Where(p => p.Length > 0 && seen.Add(p)).ToList();
        deleted = deleted.Where(p => p.Length > 0 && seen.Add(p)).ToList();

        /* 删除立即提交（少、而且不提交就等于"删了还搜得到"）。 */
        if (deleted.Count > 0)
        {
            lock (WriteGate)
            {
                ContentNative.DeletePaths(deleted);
                if (!ContentNative.Commit())
                {
                    _problem = "提交正文失败：" + ContentNative.LastError;
                    return;
                }
            }
            Interlocked.Add(ref _docs, -deleted.Count);
        }

        foreach (string path in changed)
        {
            if (TryMakeDoc(path, out ContentDoc? doc, out _)) IncrPending.Add(doc!);
        }

        /* **攒批提交**：以前每 40 条提交一次，于是 2 万条 = 500 次提交 = 500 轮段合并，
         * 整机被拖到"点什么都没反应"（用户报的卡死）。现在攒到 200 条或 1.5 秒才提交一次。 */
        long now = Environment.TickCount64;
        bool due = IncrPending.Count >= 200
                   || (IncrPending.Count > 0 && now >= Interlocked.Read(ref _incrCommitAt));
        if (!due) return;

        var docs = new List<ContentDoc>(IncrPending);
        IncrPending.Clear();
        Interlocked.Exchange(ref _incrCommitAt, now + IncrCommitIntervalMs);

        lock (WriteGate)
        {
            if (docs.Count > 0 && ContentNative.AddDocs(docs) < 0)
            {
                _problem = "写入正文失败：" + ContentNative.LastError;
                return;
            }
            var watch = Stopwatch.StartNew();
            if (!ContentNative.Commit())
            {
                _problem = "提交正文失败：" + ContentNative.LastError;
                return;
            }
            Volatile.Write(ref _lastCommitMs, (int)watch.ElapsedMilliseconds);
        }

        if (docs.Count > 0) Interlocked.Add(ref _docs, docs.Count);
        ReloadStatsQuietly();
    }

    private static readonly List<ContentDoc> IncrPending = new();
    private static long _incrCommitAt;

    // ─────────────────────────── 查询 ───────────────────────────

    internal static ContentSearchResult Search(ContentQuery query, int limit)
    {
        Touch();
        if (!Ready)
        {
            EnsureAwake("search");
            if (!Ready)
                return new ContentSearchResult { Ok = false, Error = "正文索引未就绪（" + _status + "）" };
        }
        return ContentNative.Search(query, limit);
    }

    // ─────────────────────────── 自检入口 ───────────────────────────

    /// <summary>仅供自检：这个文件会不会在**扫描阶段**成为候选（false = 被跳过）。</summary>
    internal static bool WouldEnumerateForTest(string root, string file)
    {
        foreach (string hit in EnumerateFiles(root, CancellationToken.None))
            if (string.Equals(hit, file, StringComparison.OrdinalIgnoreCase)) return true;
        return false;
    }

    /// <summary>仅供自检：单文件抽取会不会被挡下（reason=cloud 表示云占位，根本没读内容）。</summary>
    internal static bool TryMakeDocForTest(string path, out string reason)
        => TryMakeDoc(path, out _, out reason);

    /// <summary>
    /// 仅供自检：把索引目录临时指到别处，Dispose 时还原（连 _problem / _status 一起）。
    ///
    /// 为什么需要这道口子：要验「旧索引目录删不掉时不许假装重建成功」，
    /// 唯一的办法是让 <see cref="TryClearIndexDir"/> 真的失败 —— 用一个被独占打开的文件
    /// 就能稳定复现（`FileShare.None`，删不掉）。而 _dir / _problem / _status 都是进程级单例，
    /// 必须成对地借出与还回，否则自检会把真实索引路径和状态留在临时值上。
    /// </summary>
    internal static IDisposable UseIndexDirForTest(string dir) => new IndexDirScope(dir);

    private sealed class IndexDirScope : IDisposable
    {
        private readonly string _dirRestore;
        private readonly string _problemRestore;
        private readonly string _statusRestore;
        /* v1.9.10：状态拆成"枚举 + 尾巴"之后，这两样也必须成对借还 ——
         * 只还原 _status 会留下一句"中文写着就绪、枚举却还是重建失败"的鬼状态，
         * 而界面读的是枚举。 */
        private readonly int _phaseRestore;
        private readonly string _statusDetailRestore;
        private readonly int _startedRestore;
        private readonly int _readyRestore;
        private bool _disposed;

        internal IndexDirScope(string dir)
        {
            _dirRestore = _dir;
            _problemRestore = _problem;
            _statusRestore = _status;
            _phaseRestore = Volatile.Read(ref _phaseCode);
            _statusDetailRestore = _statusDetail;
            _startedRestore = Volatile.Read(ref _started);
            _readyRestore = Volatile.Read(ref _ready);
            _dir = dir;
        }

        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;
            _dir = _dirRestore;
            _problem = _problemRestore;
            _status = _statusRestore;
            Volatile.Write(ref _phaseCode, _phaseRestore);
            _statusDetail = _statusDetailRestore;
            /* _started 也一起还原：自检进程里 StartCore 会把它置 1 之后立刻
             * 从"自检进程不建正文索引"那一支 return（不还原的话，这个进程后续
             * 所有 Start() / EnsureAwake() 都会被"已启动"挡掉，后面的用例全乱）。 */
            Interlocked.Exchange(ref _started, _startedRestore);
            Volatile.Write(ref _ready, _readyRestore);
        }
    }

    // ─────────────────────────── 构建 ───────────────────────────

    private static void StartBuild(string[] roots, bool clearFirst)
    {
        Volatile.Write(ref _building, 1);
        Interlocked.Exchange(ref _addedThisRun, 0);
        Interlocked.Exchange(ref _visited, 0);
        _failReasons.Clear();
        _phase = "扫描";
        SetPhase(ContentPhase.Scanning);
        Volatile.Write(ref _progress, -1);

        var token = _cts?.Token ?? CancellationToken.None;
        var thread = new Thread(() => BuildWorker(roots, clearFirst, token))
        {
            IsBackground = true,
            Name = "qbar-content-build",
            /* 最低优先级：这一步会把整机拖慢（用户报的"卡死"就是这么来的），
             * 宁可慢一点，也不能让前台打字卡。 */
            Priority = ThreadPriority.Lowest,
        };
        thread.Start();
        PublishProgress(-1, force: true);
    }

    private static void BuildWorker(string[] roots, bool clearFirst, CancellationToken token)
    {
        var watch = Stopwatch.StartNew();
        var docs = new List<ContentDoc>(BuildBatch);
        long added = 0, failed = 0, skipped = 0, visited = 0;

        /* 写入通道是否已经死了（见下面 FlushBatch 失败的那两处）。
         * 它决定收尾时**能不能写 done=true 的状态文件**：写了就等于告诉下一次启动
         * "正文索引已经建完了、别扫了"，索引永久空着而状态页一路报"就绪"。 */
        bool writeFailed = false;

        try
        {
            if (clearFirst)
            {
                lock (WriteGate) ContentNative.Clear();
            }

            /* ---- ① 扫描阶段 ----
             * 这里必须**有预算**：用户选了 C:\ 之后目录项是几百万条，
             * 第一版只限制"收录多少个候选文件"，于是扫描阶段能跑十几分钟、
             * 界面上永远是 0%（第一版的事故）。现在按"看过的目录项"和"墙钟"双上限，
             * 而且每 1024 条就往界面报一次"扫描到哪儿了"。 */
            _phase = "扫描";
            SetPhase(ContentPhase.Scanning);
            Volatile.Write(ref _progress, -1);
            PublishProgress(-1, force: true);

            var scanWatch = Stopwatch.StartNew();
            var files = new List<(string Path, string Ext)>();
            bool budgetHit = false;

            foreach (string root in roots)
            {
                foreach (string file in EnumerateFiles(root, token))
                {
                    if (token.IsCancellationRequested) break;

                    visited++;
                    if ((visited & 0x3FF) == 0)
                    {
                        Interlocked.Exchange(ref _visited, visited);
                        SetPhase(ContentPhase.Scanning,
                                 "正在扫描：" + FormatCount(visited) + " 项 · 候选 "
                                 + FormatCount(files.Count));
                        PublishProgress(-1);
                        if (visited >= MaxScanEntries || scanWatch.ElapsedMilliseconds >= MaxScanMs)
                        {
                            budgetHit = true;
                            break;
                        }
                    }

                    if (files.Count >= _options.MaxFiles) { budgetHit = true; break; }

                    string ext = Path.GetExtension(file).TrimStart('.').ToLowerInvariant();
                    if (!TextExtractor.Supports(ext)) { skipped++; continue; }
                    if (!ExtAllowed(ext)) { skipped++; continue; }
                    files.Add((file, ext));
                }
                if (token.IsCancellationRequested || budgetHit || files.Count >= _options.MaxFiles) break;
            }

            Interlocked.Exchange(ref _visited, visited);
            if (budgetHit)
            {
                /* 命中预算 = 这一轮只索引一部分。状态里写明，设置页也显示，
                 * 用户才知道"不是全盘都进来了"，可以改范围再重建。 */
                _problem = "扫描达到上限（" + FormatCount(visited) + " 项 / "
                           + (int)scanWatch.Elapsed.TotalSeconds + " s），本轮只索引已收集的 "
                           + FormatCount(files.Count) + " 个文件";
                CoreLog.Warn("正文索引：" + _problem);
            }

            /* ---- ② 抽取阶段 ---- */
            _phase = "抽取";
            int total = Math.Max(1, files.Count);
            int done = 0;
            Volatile.Write(ref _progress, 0);
            SetPhase(ContentPhase.Extracting, "正在抽取正文 0/" + FormatCount(total));
            PublishProgress(0, force: true);

            foreach (var (path, ext) in files)
            {
                if (token.IsCancellationRequested) break;
                done++;

                if (done % 8 == 0)
                {
                    int pct = (int)Math.Min(99, done * 100L / total);
                    SetPhase(ContentPhase.Extracting,
                             "正在抽取正文 " + FormatCount(done) + "/" + FormatCount(total));
                    PublishProgress(pct);
                }

                if (!TryMakeDoc(path, ext, out ContentDoc? doc, out string why))
                {
                    failed++;
                    _failReasons.AddOrUpdate(why, 1, (_, n) => n + 1);
                    continue;
                }
                docs.Add(doc!);

                if (docs.Count >= BuildBatch)
                {
                    if (!FlushBatch(docs, out string error))
                    {
                        _problem = error;
                        writeFailed = true;
                        break;
                    }
                    added += BuildBatch;
                    docs.Clear();
                    /* 批次之间让一下 IO：合并段是这里最贵的一段，
                     * 连续跑会把整机拖到"点什么都没反应"（用户报的卡死就是这样）。 */
                    System.Threading.Thread.Sleep(8);
                }
            }

            if (docs.Count > 0 && !token.IsCancellationRequested)
            {
                if (!FlushBatch(docs, out string error)) { _problem = error; writeFailed = true; }
                else added += docs.Count;
            }

            Interlocked.Exchange(ref _docs, added);
            Interlocked.Exchange(ref _failed, failed);
            Interlocked.Exchange(ref _skipped, skipped);
            Volatile.Write(ref _lastCommitMs, (int)watch.ElapsedMilliseconds);
            ReloadStatsQuietly();

            if (writeFailed)
            {
                /* ★ 2026-12-11：写入失败**不许**写 done=true（同 QbarIndex 那一处）。
                 * 状态要能看出来是"失败了"，而不是"就绪"；ready 保持 0，
                 * 下一次启动会重新建。 */
                _phase = "失败";
                SetPhase(ContentPhase.Failed, _problem);
                Volatile.Write(ref _ready, 0);
                CoreLog.WarnOnce("正文索引本轮未建成",
                    "正文索引建立失败：" + _problem + "（未写入完成标记：下次启动会重扫）");
            }
            else if (!token.IsCancellationRequested)
            {
                WriteState(roots, done: true);
                Volatile.Write(ref _ready, 1);
                Volatile.Write(ref _progress, 100);
                _phase = "就绪";
                SetPhase(ContentPhase.Ready);
                StartIncremental();
            }
            else
            {
                _phase = "已中断";
                SetPhase(ContentPhase.Interrupted);
            }
        }
        catch (OperationCanceledException)
        {
            _phase = "已中断";
            SetPhase(ContentPhase.Interrupted);
        }
        catch (Exception ex)
        {
            CoreLog.Swallow(ex, "建立正文索引");
            _problem = ex.Message;
            _phase = "失败";
            SetPhase(ContentPhase.Failed);
        }
        finally
        {
            Volatile.Write(ref _building, 0);
            /* 收尾一定要报一次：界面据此关掉右下角那条常驻进度、弹"已完成"。
             * 中断/失败也算收尾，否则进度条会永远挂在那儿。 */
            PublishProgress(token.IsCancellationRequested ? -1 : 100, force: true);
        }
    }

    private static bool FlushBatch(List<ContentDoc> docs, out string error)
    {
        error = "";
        lock (WriteGate)
        {
            if (ContentNative.AddDocs(docs) < 0)
            {
                error = "写入正文失败：" + ContentNative.LastError;
                return false;
            }
            var watch = Stopwatch.StartNew();
            if (!ContentNative.Commit())
            {
                error = "提交正文失败：" + ContentNative.LastError;
                return false;
            }
            Volatile.Write(ref _lastCommitMs, (int)watch.ElapsedMilliseconds);
        }
        return true;
    }

    /// <summary>一条文件 → 一条正文文档；抽不出来返回 false（不写空文档，避免每轮重抽）。</summary>
    private static bool TryMakeDoc(string path, out ContentDoc? doc, out string reason)
    {
        doc = null;
        reason = "";
        try
        {
            string ext = Path.GetExtension(path).TrimStart('.').ToLowerInvariant();
            return TryMakeDoc(path, ext, out doc, out reason);
        }
        catch { return false; }
    }

    private static bool TryMakeDoc(string path, string ext, out ContentDoc? doc, out string reason)
    {
        doc = null;
        reason = "";
        try
        {
            var info = new FileInfo(path);
            if (!info.Exists) { reason = "missing"; return false; }
            if (info.Length > _options.MaxFileBytes) { reason = "too-large"; return false; }

            /* 云占位文件（OneDrive"仅在线"/按需文件、"释放空间"过的文件）：
             * 抽一次正文 = 把整个文件从云端拉下来。用户只是开了全文搜索，
             * 不应该变成"OneDrive 在后台疯狂下载"，所以这一条必须挡在抽取之前。
             * 读属性不触发下载，只有读内容才会。 */
            if (CloudPlaceholder.IsPlaceholder(info.Attributes))
            {
                reason = "cloud";
                return false;
            }

            if ((info.Attributes & (FileAttributes.System | FileAttributes.Temporary)) != 0 && !_options.IncludeHidden)
            {
                reason = "system";
                return false;
            }

            if (!TextExtractor.TryExtract(path, ext, _options.MaxFileBytes, _options.MaxPdfPages,
                                          out string text, out reason))
                return false;

            doc = new ContentDoc
            {
                Path = path,
                Ext = ext,
                IsDir = 0,
                Size = info.Length,
                Day = QbarSyntaxValues.ToDay(info.LastWriteTime),
                Depth = QbarNameScore.DepthOf(path),
                Content = text,
            };
            return true;
        }
        catch (Exception ex)
        {
            reason = ex.GetType().Name;
            return false;
        }
    }

    // ─────────────────────────── 根目录 / 枚举 ───────────────────────────

    /// <summary>
    /// 清空正文索引目录。**必须区分"本来就不存在"与"删不掉"**（G-05）：
    /// 前者返回 true（已经是想要的状态），后者返回 false 并在 <paramref name="error"/> 里给出原因。
    ///
    /// 为什么不能像以前那样三个空 catch 了事：删不掉却继续往下走，就会在一份残缺目录上
    /// 重开索引 —— 状态显示"就绪"、搜索结果随机缺文件，而且再也没有任何一条路径会自愈。
    /// </summary>
    private static bool TryClearIndexDir(string dir, out string error)
    {
        error = "";
        try
        {
            if (!Directory.Exists(dir)) { Directory.CreateDirectory(dir); return true; }

            foreach (string file in Directory.EnumerateFiles(dir))
            {
                try { File.Delete(file); }
                catch (FileNotFoundException) { }          // 本来就没有：已经是想要的状态
                catch (DirectoryNotFoundException) { }
                catch (Exception ex) { error = file + "：" + ex.Message; return false; }
            }

            foreach (string sub in Directory.EnumerateDirectories(dir))
            {
                try { Directory.Delete(sub, recursive: true); }
                catch (DirectoryNotFoundException) { }
                catch (Exception ex) { error = sub + "：" + ex.Message; return false; }
            }

            return true;
        }
        catch (Exception ex)
        {
            error = ex.Message;
            return false;
        }
    }

    /// <summary>
    /// 正文索引的根：只用**用户目录**，不碰盘根。
    ///
    /// 注意不能拿 <see cref="QbarRoots.Compute"/> 的结果再过滤：那一份为了文件名索引
    /// 会把用户目录**折叠进盘根**（"C:\ 已经覆盖 C:\Users\x"），于是过滤掉盘根之后
    /// 一个根都不剩 —— 第一版就是这么踩的（构建 0 条、状态却"就绪"）。
    /// 所以这里自己列：用户目录 + 被 OneDrive 重定向的那几个。
    /// </summary>
    private static string[] BuildRoots()
    {
        var list = new List<string>();

        void Consider(string? path, bool allowDriveRoot)
        {
            if (string.IsNullOrWhiteSpace(path)) return;
            string full;
            try { full = Path.GetFullPath(path); } catch { return; }
            if (!allowDriveRoot && full.Length <= 3) return;   // "C:\" 这种盘根
            if (!Directory.Exists(full)) return;
            foreach (string existing in list)
            {
                if (QbarRoots.IsSameOrUnder(full, existing)) return;   // 已被更上层覆盖
            }
            string normalized = full.EndsWith(":\\", StringComparison.Ordinal)
                ? full                          // 盘根保留 "D:\" 形式（去掉斜杠会变成 "D:"，语义不同）
                : full.TrimEnd('\\');
            list.Add(normalized);
        }

        /* 用户在设置页选过范围：**完全按他选的来**（盘根也允许 —— 那是明确的选择）。
         * 没选过才退回"用户目录"，这样默认行为不会在升级后突然开始扫整块盘。 */
        if (_options.Roots != null && _options.Roots.Count > 0)
        {
            foreach (string root in _options.Roots) Consider(root, allowDriveRoot: true);
            return list.ToArray();
        }

        string profile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile) ?? "";
        Consider(profile, allowDriveRoot: false);
        Consider(Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory), allowDriveRoot: false);
        Consider(Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments), allowDriveRoot: false);
        if (profile.Length > 0) Consider(Path.Combine(profile, "Downloads"), allowDriveRoot: false);
        Consider(Environment.GetFolderPath(Environment.SpecialFolder.MyPictures), allowDriveRoot: false);
        Consider(Environment.GetFolderPath(Environment.SpecialFolder.MyVideos), allowDriveRoot: false);

        return list.ToArray();
    }

    private static readonly HashSet<string> SkipDirs = new(StringComparer.OrdinalIgnoreCase)
    {
        "Windows", "WinSxS", "$Recycle.Bin", "System Volume Information", "servicing",
        "$SysReset", "Recovery", "MSOCache", "Config.Msi", "PerfLogs", "Windows.old",
        "node_modules", ".git", ".svn", "obj", "bin", "Debug", "Release",
        "AppData", "Application Data", "ProgramData", "Program Files", "Program Files (x86)",
        "Temp", "tmp", "cache", "Cache", "Caches", "packages", "NuGet", ".nuget",
        ".venv", "venv", "__pycache__", ".gradle", ".m2", ".cargo", ".rustup",
        "target", "dist", "build", "out", "vendor", "OneDriveTemp",
        "file-index-tantivy", "file-content-tantivy",
    };

    private static IEnumerable<string> EnumerateFiles(string root, CancellationToken token)
    {
        var stack = new Stack<string>();
        stack.Push(root);
        while (stack.Count > 0)
        {
            if (token.IsCancellationRequested) yield break;
            string dir = stack.Pop();
            FileSystemInfo[] entries;
            try { entries = new DirectoryInfo(dir).GetFileSystemInfos(); }
            catch { continue; }

            foreach (FileSystemInfo e in entries)
            {
                if ((e.Attributes & FileAttributes.ReparsePoint) != 0) continue;
                if (e is DirectoryInfo d)
                {
                    if (SkipDirs.Contains(d.Name)) continue;
                    stack.Push(d.FullName);
                }
                else if (e is FileInfo f)
                {
                    /* 云占位文件在**枚举阶段**就跳过（属性来自目录元数据，零成本、不触发下载）。
                     * 这样连"候选"都不算，后面的抽取更不会去碰它 —— 双保险：
                     * 增量线程按路径送进来的那些，还会在 TryMakeDoc 里再判一次。 */
                    if (CloudPlaceholder.IsPlaceholder(f.Attributes)) continue;
                    yield return f.FullName;
                }
            }
        }
    }

    private static bool ExtAllowed(string ext)
    {
        if (_options.Extensions == null) return false;
        foreach (string raw in _options.Extensions.Split(new[] { ';', ',', ' ' }, StringSplitOptions.RemoveEmptyEntries))
        {
            if (raw.Trim().TrimStart('.').Equals(ext, StringComparison.OrdinalIgnoreCase)) return true;
        }
        return false;
    }

    // ─────────────────────────── 状态 / 统计 ───────────────────────────

    private sealed class ContentState
    {
        public int Version { get; set; }
        public bool Done { get; set; }
        public string[] Roots { get; set; } = Array.Empty<string>();
        public long BuiltAtTicks { get; set; }
    }

    private static ContentState? ReadState()
    {
        try
        {
            if (!File.Exists(StatePath)) return null;
            return JsonSerializer.Deserialize<ContentState>(File.ReadAllText(StatePath));
        }
        catch { return null; }
    }

    private static void WriteState(string[] roots, bool done)
    {
        try
        {
            var state = new ContentState
            {
                Version = SchemaVersion,
                Done = done,
                Roots = roots,
                BuiltAtTicks = done ? DateTime.Now.Ticks : 0,
            };
            File.WriteAllText(StatePath, JsonSerializer.Serialize(state));
        }
        catch (Exception ex) { CoreLog.Swallow(ex, "写正文索引状态"); }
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

    private static void ReloadStatsQuietly()
    {
        try
        {
            ContentStats stats = ContentNative.Stats();
            if (!stats.Ok) return;
            Interlocked.Exchange(ref _docs, stats.Docs);
            Interlocked.Exchange(ref _bytes, stats.Bytes);
        }
        catch { /* 统计失败不影响索引本身 */ }
    }

    private static void LoadStats(ContentPhase phase)
    {
        ReloadStatsQuietly();
        SetPhase(phase);
    }

    private static QbarContentOptions ReadOptions()
    {
        try
        {
            QbarContentOptions opt = SettingsStore.Load().Qbar.Content ?? new QbarContentOptions();

            /* 三个环境变量只用于诊断/自检（和 INPUTPLUS_QBAR_NOFACETS 同类）：
             * 让"只抽 300 个 txt 看看链路通不通"这种验证不必去改用户的设置文件。 */
            string? envExts = Environment.GetEnvironmentVariable("INPUTPLUS_CONTENT_EXTS");
            if (!string.IsNullOrWhiteSpace(envExts)) opt.Extensions = envExts;

            string? envMax = Environment.GetEnvironmentVariable("INPUTPLUS_CONTENT_MAXFILES");
            if (int.TryParse(envMax, out int maxFiles) && maxFiles > 0) opt.MaxFiles = maxFiles;

            string? envMb = Environment.GetEnvironmentVariable("INPUTPLUS_CONTENT_MAXMB");
            if (int.TryParse(envMb, out int maxMb) && maxMb > 0) opt.MaxFileBytes = maxMb * 1024 * 1024;

            /* 逃生开关：索引把机器拖住时，用 INPUTPLUS_CONTENT_DISABLE=1 启动一次，
             * 不进正文索引也能用文件名搜索。比让用户去设置页点开关更可靠。 */
            if (Environment.GetEnvironmentVariable("INPUTPLUS_CONTENT_DISABLE") == "1") opt.Enabled = false;

            return opt;
        }
        catch (Exception ex)
        {
            CoreLog.Swallow(ex, "读取正文索引设置");
            return new QbarContentOptions();
        }
    }
}
