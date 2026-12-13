using System;
using InputPlus.Core.Qbar;

namespace InputPlus;

/// <summary>
/// 自检：这一轮索引**该怎么叙述**（自愈补回 vs 真的丢了）。
///
/// ── 为什么这组用例必须存在 ────────────────────────────────────────
///
/// 2026-12-13 真机现场，`--index-status` 的原文（逐字）：
///
/// ```text
/// 状态: 索引已就绪（已达上限，索引不全） · 250,000 个文件、169,319 个目录
/// 本轮自愈: 26 次 · 最后一次 第 26 次重开+重放成功（重放 187 条）
/// 写入异常: 本轮未丢条（另有 7,284 条重放进索引：整份幂等重放，含重放前已在盘上的）
///           · 首次失败：写入索引失败：写入文档失败：An error occurred in a thread:
///           'An index writer was killed..'
/// 文档总数: 419319
/// ```
///
/// 事实是：那一轮 **26 次自愈全部成功、一条都没丢、`Done=true`、419,319 条**。
/// 可这一行以"写入异常"开头、以"失败"结尾 —— 用户只会读这两处，读到的结论是
/// "索引出问题了"，于是去查杀软、去点重建。他真正该做的事是：什么都不用做。
///
/// 这类"叙述与事实相反"的毛病没有任何东西会自己变红：索引是好是坏由
/// `RoundIncomplete` / `DroppedDocs` 判定，**判定一直是对的**，错的是措辞。
/// 所以措辞必须被断言钉住，而且钉在**生产代码用的那个纯函数**上
/// （<see cref="QbarIndex.DescribeWriteFault"/>），不是钉在一份测试专用的副本上。
///
/// ── 两个方向都要钉 ────────────────────────────────────────────────
///
/// · 自愈且未丢条 → 文案里**不许**出现"异常"/"失败"（否则这次改动等于没做）；
/// · 真的丢条 / 状态是失败族 → 文案里**必须**有丢条数和"失败"
///   （2026-12-11 那次 58% 文档静默丢失的教训就是"真故障被温和措辞藏掉"）。
///
/// 第二条比第一条更重要：只做第一条的话，最好的实现是"永远说没事"，
/// 那正好退回到事故现场。所以下面每一条"不许"都配了一条"必须"。
/// </summary>
public static partial class SelfTest
{
    /// <summary>2026-12-13 现场那句原话（`--index-status` 里逐字出现过的字符串）。</summary>
    private const string FieldWriteFault =
        "写入索引失败：写入文档失败：An error occurred in a thread: 'An index writer was killed.."
        + " A worker thread encountered an error (io::Error most likely) or panicked.";

    /// <summary>现场最后一次自愈的摘要（`HealNote` 里那一截）。</summary>
    private const string FieldLastHeal = "第 26 次重开+重放成功（重放 187 条）";

    /// <summary>
    /// ① 叙述按**结局**分类：自愈且未丢条 / 真的丢了 / 正在建。
    /// </summary>
    private static void TestQbarWriteFaultNarrative()
    {
        /* ── 现场复刻：26 次自愈、未丢条、7,284 条重放、状态 ReadyCapped ────
         *
         * 这条输入就是 2026-12-13 那一轮的真实数字。断言全部打在**同一份产出**上，
         * 所以"把标签改回写入异常"或"把原话拼回结论行"都会立刻变红。 */
        string healed = QbarIndex.DescribeWriteFault(
            droppedDocs: 0, replayedBack: 7284, healCount: 26,
            phase: QbarIndex.QbarPhase.ReadyCapped, writeFault: FieldWriteFault,
            lastHeal: FieldLastHeal);

        Check("索引叙述：自愈且未丢条时这一行必须有内容（否则用户看不到'坏过又救回来了'）",
            healed.Length > 0, healed);
        Check("索引叙述：自愈且未丢条 → 一个\"异常\"字都不许出现", healed.IndexOf("异常", StringComparison.Ordinal) < 0, healed);
        Check("索引叙述：自愈且未丢条 → 一个\"失败\"字都不许出现（原话也不许拼进来）",
            healed.IndexOf("失败", StringComparison.Ordinal) < 0, healed);
        Check("索引叙述：自愈且未丢条 → 自愈次数要看得见", healed.Contains("26"), healed);
        Check("索引叙述：自愈且未丢条 → \"未丢条\"要看得见", healed.Contains("未丢条"), healed);
        Check("索引叙述：自愈且未丢条 → 重放条数要看得见（不能因为换了措辞就把账吞掉）",
            healed.Contains("7,284"), healed);
        Check("索引叙述：自愈且未丢条 → 状态不是 Ready 也照样算好结局（ReadyCapped 是可搜的）",
            healed.StartsWith("本轮自愈", StringComparison.Ordinal), healed);

        /* 可搜族**每一个**都要能出"好结局"：ReadyCapped 是现场那一条，
         * Reused / ReadyPartial 是同一族里的另外两种 —— 少判一个就又回到老毛病。 */
        foreach (QbarIndex.QbarPhase phase in Enum.GetValues<QbarIndex.QbarPhase>())
        {
            if (!QbarIndex.SearchablePhase(phase)) continue;
            string text = QbarIndex.DescribeWriteFault(0, 7284, 26, phase, FieldWriteFault, FieldLastHeal);
            Check($"索引叙述：可搜状态 {phase} 下自愈过 → 不许说异常/失败",
                text.IndexOf("异常", StringComparison.Ordinal) < 0 && text.IndexOf("失败", StringComparison.Ordinal) < 0,
                text);
        }

        /* ── 真的丢了 135 条：措辞必须硬 ─────────────────────────────────
         *
         * 数字取的是 2026-12-11 那类现场的规模（那次是 135 条量级的一批被整批拒收）。
         * 两条硬要求：
         *   · 丢条数写在最前面（用户第一眼看到的是"少了多少"，不是解释）；
         *   · "失败"必须出现（它真的失败了）。 */
        string lost = QbarIndex.DescribeWriteFault(
            droppedDocs: 135, replayedBack: 0, healCount: 0,
            phase: QbarIndex.QbarPhase.Ready, writeFault: FieldWriteFault);
        Check("索引叙述：丢条 135 → 文案里有 135", lost.Contains("135"), lost);
        Check("索引叙述：丢条 135 → 文案里有\"失败\"", lost.Contains("失败"), lost);
        Check("索引叙述：丢条 135 → 文案里有\"异常\"（真故障不许被说成没事）", lost.Contains("异常"), lost);
        Check("索引叙述：丢条数排在说\"失败\"之前（第一眼看到的是少了多少）",
            lost.IndexOf("135", StringComparison.Ordinal) < lost.IndexOf("失败", StringComparison.Ordinal), lost);

        /* 丢过条时，状态再怎么"就绪"也不许算好结局 —— 账是单调的，不随状态漂移。 */
        foreach (QbarIndex.QbarPhase phase in Enum.GetValues<QbarIndex.QbarPhase>())
        {
            string text = QbarIndex.DescribeWriteFault(135, 0, 0, phase, FieldWriteFault);
            Check($"索引叙述：丢条 135 时状态 {phase} 也不许说好结局",
                text.Contains("135") && text.Contains("失败") && text.Contains("异常"), text);
        }

        /* ── 丢条 0 但状态是失败族：仍然要说"失败" ───────────────────────
         *
         * Phase 2 ① 的现场就是这样：writer 死在第一批之后，后续批次一条都没进过
         * writer，`DroppedDocs` 是 0（没记丢条）而索引只剩 6 万条（应有 30 万）。
         * 那种轮次停在 `Failed`，报告若只盯 `DroppedDocs == 0` 就会说"未丢条、良好"，
         * 而 `Done=false` 与"索引缺一大截"两件事一个字都看不见。 */
        string failedNoDrop = QbarIndex.DescribeWriteFault(
            droppedDocs: 0, replayedBack: 0, healCount: 0,
            phase: QbarIndex.QbarPhase.Failed, writeFault: "");
        Check("索引叙述：丢条 0 但状态 Failed → 文案里必须有\"失败\"",
            failedNoDrop.Contains("失败"), failedNoDrop);
        Check("索引叙述：丢条 0 但状态 Failed → 也要说清\"未丢条\"（别把两种毛病混成一种）",
            failedNoDrop.Contains("未丢条"), failedNoDrop);

        /* 失败族**每一个**都要落在"坏结局"里：谁加了新状态忘了归类，
         * 这条会红；而漏判的方向是"沉默"而不是"诬告"，见 `FailurePhase` 的注释。 */
        foreach (QbarIndex.QbarPhase phase in Enum.GetValues<QbarIndex.QbarPhase>())
        {
            if (!QbarIndex.FailurePhase(phase)) continue;
            string text = QbarIndex.DescribeWriteFault(0, 0, 0, phase, "");
            Check($"索引叙述：失败状态 {phase} → 文案里必须有\"失败\"", text.Contains("失败"), text);
        }

        /* ── 正在建 / 还没开始：不许下结论 ───────────────────────────────
         *
         * `--index-status` 会在建索引**当中**被跑（`等待索引: 104264 ms` 那一行
         * 就是为它准备的）。那时 `Building` / `Rebuilding` / `Rescan` 都不是可搜族，
         * 但它也**什么错都没有**：叙述层必须闭嘴，否则每一次正常建索引都会
         * 在报告里多一句"本轮写入失败（正在建立索引）"。 */
        foreach (QbarIndex.QbarPhase phase in new[]
                 {
                     QbarIndex.QbarPhase.Building, QbarIndex.QbarPhase.Rebuilding,
                     QbarIndex.QbarPhase.Rescan, QbarIndex.QbarPhase.Unknown,
                     QbarIndex.QbarPhase.NotBuilt,
                 })
        {
            string text = QbarIndex.DescribeWriteFault(0, 0, 0, phase, "");
            CheckEqual($"索引叙述：{phase}（没出过任何事）→ 一个字都不说", text, "");
        }

        /* ── 一路顺利：健康轮次不许多一行 ───────────────────────────────── */
        CheckEqual("索引叙述：健康轮次（未丢条、未自愈、无原话、已就绪）→ 不许多出一行",
            QbarIndex.DescribeWriteFault(0, 0, 0, QbarIndex.QbarPhase.Ready, ""), "");
        CheckEqual("索引叙述：撞配额但一路顺利（ReadyCapped）→ 同样不许多出一行",
            QbarIndex.DescribeWriteFault(0, 0, 0, QbarIndex.QbarPhase.ReadyCapped, ""), "");
    }

    /// <summary>
    /// ③ 摘要那一行（`--index-status` 的 `摘要:`）：**自愈且 `Done=true` 的轮次不许说"没建完"**。
    ///
    /// 这是 team-lead 点名要钉的那一处，也是最容易在下次改动里退回去的一处：
    /// 2026-12-13 08:50 的真实现场里，同一行同时写着"250,000 个文件 / …"和
    /// "（本轮没建完：索引已达上限…）" —— 而那一轮 `Done=true` 已经写下去了，
    /// 说它"没建完"就是假话，还和 `状态: 索引已就绪（已达上限）` 直接打架。
    ///
    /// 断言的方向同样是两个：
    ///   · 没丢条 + 可搜 → 整行不许出现"没建完"/"失败"/"异常"（撞配额的提示要留着）；
    ///   · 真丢条 / 失败族 → 必须出现"没建完"和"失败"，丢条数还得看得见。
    /// </summary>
    private static void TestQbarSummaryLine()
    {
        /* 现场（2026-12-13 08:50:29）：250,000 文件 / 169,319 目录 / 135.5 MB / ReadyCapped，
         * 26 次自愈、7,284 条重放、未丢条、Done=true，`问题` 栏挂着撞配额那句。 */
        string capped = "索引已达上限（文件 250,000 / 目录 200,000），本轮枚举被截断：索引可用但不全";
        string healed = QbarIndex.DescribeSummary(
            files: 250_000, dirs: 169_319, bytes: 142_082_048,
            builtAt: new DateTime(2026, 12, 13, 8, 50, 29),
            droppedDocs: 0, replayedBack: 7284, healCount: 26,
            phase: QbarIndex.QbarPhase.ReadyCapped, problem: capped,
            writeFault: FieldWriteFault, lastHeal: FieldLastHeal);

        Check("索引摘要：自愈且已就绪 → 不许说\"没建完\"（Done=true 已经写下去了）",
            healed.IndexOf("没建完", StringComparison.Ordinal) < 0, healed);
        Check("索引摘要：自愈且已就绪 → 不许说\"失败\"", healed.IndexOf("失败", StringComparison.Ordinal) < 0, healed);
        Check("索引摘要：自愈且已就绪 → 不许说\"异常\"", healed.IndexOf("异常", StringComparison.Ordinal) < 0, healed);
        Check("索引摘要：自愈且已就绪 → 条数仍然要看得见", healed.Contains("250,000"), healed);
        Check("索引摘要：自愈且已就绪 → 自愈次数仍然要看得见", healed.Contains("本轮自愈: 26 次"), healed);
        Check("索引摘要：自愈且已就绪 → 撞配额的提示不许被吞掉（那是另一件事）",
            healed.Contains("已达上限"), healed);

        /* 真丢条：摘要必须硬。丢的是 135 条，状态再怎么"就绪"也不许说没事。 */
        string lost = QbarIndex.DescribeSummary(
            files: 250_000, dirs: 169_319, bytes: 142_082_048,
            builtAt: new DateTime(2026, 12, 13, 8, 50, 29),
            droppedDocs: 135, replayedBack: 0, healCount: 0,
            phase: QbarIndex.QbarPhase.Ready, problem: "", writeFault: FieldWriteFault);
        Check("索引摘要：丢条 135 → 必须有\"没建完\"", lost.Contains("没建完"), lost);
        Check("索引摘要：丢条 135 → 必须有丢条数", lost.Contains("135"), lost);
        Check("索引摘要：丢条 135 → 必须有\"失败\"", lost.Contains("失败"), lost);

        /* 丢条 0 但状态失败族：同样要说"没建完"（Phase 2 ① 的现场形态）。 */
        string failed = QbarIndex.DescribeSummary(
            files: 0, dirs: 0, bytes: 0, builtAt: new DateTime(2026, 12, 13, 9, 6, 20),
            droppedDocs: 0, replayedBack: 0, healCount: 0,
            phase: QbarIndex.QbarPhase.Failed, problem: "", writeFault: FieldWriteFault);
        Check("索引摘要：丢条 0 但状态 Failed → 必须有\"没建完\"", failed.Contains("没建完"), failed);
        Check("索引摘要：丢条 0 但状态 Failed → 必须有\"失败\"", failed.Contains("失败"), failed);

        /* 摘要只放短结论：整段原话（含 "An index writer was killed"）不许被搬进来 ——
         * 09:06 那份报告的摘要涨到一千多字、谁都不读，就是因为搬了两遍原话。 */
        Check("索引摘要：不许把整段原话搬进这一行（摘要要能一行读完）",
            failed.IndexOf("An index writer was killed", StringComparison.Ordinal) < 0
            && healed.IndexOf("An index writer was killed", StringComparison.Ordinal) < 0,
            failed);

        /* 一路顺利：干净的一行，什么都不许多。 */
        string clean = QbarIndex.DescribeSummary(
            files: 250_000, dirs: 169_319, bytes: 142_082_048,
            builtAt: new DateTime(2026, 12, 13, 8, 50, 29),
            droppedDocs: 0, replayedBack: 0, healCount: 0,
            phase: QbarIndex.QbarPhase.Ready, problem: "", writeFault: "");
        Check("索引摘要：一路顺利 → 不含\"没建完\"/\"失败\"/\"异常\"",
            clean.IndexOf("没建完", StringComparison.Ordinal) < 0
            && clean.IndexOf("失败", StringComparison.Ordinal) < 0
            && clean.IndexOf("异常", StringComparison.Ordinal) < 0, clean);
        Check("索引摘要：一路顺利 → 也不许凭空出现\"本轮自愈\"",
            clean.IndexOf("本轮自愈", StringComparison.Ordinal) < 0, clean);
        Check("索引摘要：一路顺利 → 仍然是一行有内容的摘要（不是空串）", clean.Length > 0, clean);
    }

    /// <summary>
    /// ② 分流判据本身（`WriteFaultIsRealLoss`）：四条边界 + 全枚举覆盖。
    ///
    /// 叙述对不对，先取决于分流对不对。这条判据被两处读（报告文案、设置页的红点），
    /// 判错一次就是"真故障画成绿点"或"完全成功画成红点"，两边都是用户直接看到的。
    /// </summary>
    private static void TestQbarWriteFaultLoss()
    {
        CheckEqual("索引亏没亏：丢条 0 + 索引已就绪 → 没亏",
            QbarIndex.WriteFaultIsRealLoss(0, QbarIndex.QbarPhase.Ready), false);
        CheckEqual("索引亏没亏：丢条 0 + 撞配额（可搜）→ 没亏",
            QbarIndex.WriteFaultIsRealLoss(0, QbarIndex.QbarPhase.ReadyCapped), false);
        CheckEqual("索引亏没亏：丢条 0 + 本轮没建完但已恢复可搜 → 没亏（丢没丢由 DroppedDocs 说）",
            QbarIndex.WriteFaultIsRealLoss(0, QbarIndex.QbarPhase.ReadyPartial), false);
        CheckEqual("索引亏没亏：丢条 1 + 索引已就绪 → 亏了（就绪不等于没丢）",
            QbarIndex.WriteFaultIsRealLoss(1, QbarIndex.QbarPhase.Ready), true);
        CheckEqual("索引亏没亏：丢条 0 + 建立失败 → 亏了（一条没进索引也是亏）",
            QbarIndex.WriteFaultIsRealLoss(0, QbarIndex.QbarPhase.Failed), true);
        CheckEqual("索引亏没亏：丢条 0 + 打开失败 → 亏了",
            QbarIndex.WriteFaultIsRealLoss(0, QbarIndex.QbarPhase.OpenFailed), true);
        CheckEqual("索引亏没亏：丢条 0 + 正在建立 → **没下结论**（不许在正常建索引途中报亏）",
            QbarIndex.WriteFaultIsRealLoss(0, QbarIndex.QbarPhase.Building), false);

        /* 全枚举：可搜族与失败族必须**没有交集**、也不许有遗漏（谁加了新状态又不归类，
         * 这里会红 —— 那条新状态会既不算好也不算坏，落在"沉默"那一档）。 */
        int searchable = 0, failure = 0;
        foreach (QbarIndex.QbarPhase phase in Enum.GetValues<QbarIndex.QbarPhase>())
        {
            bool isSearchable = QbarIndex.SearchablePhase(phase);
            bool isFailure = QbarIndex.FailurePhase(phase);
            Check($"索引状态分类：{phase} 不能既算可搜又算失败", !(isSearchable && isFailure));
            if (isSearchable) searchable++;
            if (isFailure) failure++;
            CheckEqual($"索引状态分类：{phase} 的分流与 FailurePhase 一致",
                QbarIndex.WriteFaultIsRealLoss(0, phase), isFailure);
            Check($"索引状态分类：{phase} 下丢过条一定算亏",
                QbarIndex.WriteFaultIsRealLoss(1, phase));
        }
        Check("索引状态分类：可搜族不止 Ready 一个（ReadyCapped / Reused / ReadyPartial 都在）",
            searchable >= 4, "可搜族 " + searchable + " 个");
        Check("索引状态分类：失败族不止 Failed 一个（打开失败 / 写坏 / 中断都算）",
            failure >= 4, "失败族 " + failure + " 个");
    }
}
