using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using System.Windows;
using System.Windows.Media;
using InputPlus.Core;
using InputPlus.Core.Actions;
using InputPlus.Core.Icons;
using InputPlus.Core.Input;
using InputPlus.Core.Interop;
using InputPlus.Core.Qbar;
using InputPlus.Core.Settings;
using InputPlus.Core.Text;
using InputPlus.Core.Update;
using InputPlus.Core.Windows;

namespace InputPlus;

/// <summary>
/// 自检：不依赖界面，验证核心逻辑。
/// 用 `InputPlus.exe --selftest` 运行，退出码 0 表示全部通过。
/// </summary>
public static partial class SelfTest
{

    /* 这是一个 partial 类：按业务域拆成了 SelfTest.<域>.cs。
     * 这里只放**调度与基础设施**（Run/RunAll、断言、DoEvents…），
     * 具体用例在同名 partial 文件里。拆分的唯一目的是让单文件别再是
     * 七千多行 —— 找一个用例要先滚三屏的那种。 */

    private static int _passed;

    private static int _failed;

    /// <summary>
    /// 被闸门挡下、**按设计**没跑的用例数（不算失败）。
    ///
    /// 为什么要单独记：闸门拦下破坏性用例是它的**目的**，不是缺陷。
    /// 以前用 `Check(..., false, ...)` 表达"跳过"，于是带 `INPUTPLUS_DATA` 跑自检
    /// （便携版用户 / 部署脚本的隔离方式）会得到 21/1、进程 rc=1 —— 部署门被误红。
    /// 红了一次两次之后，这个门就会被所有人忽略，那才是真的危险。
    /// </summary>
    private static int _skipped;

    private static readonly StringBuilder Log = new();

    /// <summary>
    /// `--selftest --only=片段` 的子集过滤串。空串 = 跑全量（默认）。
    ///
    /// 为什么要它：全量自检 7000 多项，改一处索引后端要先等十几分钟才知道对不对，
    /// 一轮改造要跑几十次门槛，时间全烧在跟本次改动无关的输入法用例上。
    /// 过滤按**用例方法名**（`TestQbar*` 这种）做包含匹配，不按断言名 ——
    /// 断言名是给人读的句子，方法名才是用例的身份。
    /// </summary>
    private static string _only = "";

    /// <summary>本次过滤下实际执行的用例数（用来在报告末尾说清"这是子集，不是全量"）。</summary>
    private static int _ran;

    /// <summary>还没打印的章节名。过滤时整章一个用例都不跑，就不该留一个空标题。</summary>
    private static string _pendingSection = "";

    /// <summary>
    /// 由命令行入口在 <see cref="Run"/> 之前调用一次。
    /// </summary>
    /// <param name="only">`--only` 子集过滤串。</param>
    /// <param name="realClipboard">
    /// `--real-clipboard`：剪贴板用例改跑真机（动真的系统剪贴板）。
    ///
    /// 默认是 **false**，也就是自检全程跑内存后端。这个开关只在"要验的正是
    /// Win32 剪贴板本身"时用（例如怀疑 GetClipboardSequenceNumber 的语义变了），
    /// 平时跑自检、部署门、CI 都不该碰用户的剪贴板。
    /// </param>
    public static void Configure(string? only, bool realClipboard = false)
    {
        _only = (only ?? "").Trim();
        _realClipboard = realClipboard;
    }

    /// <summary>本次是否显式要求用真实系统剪贴板（`--real-clipboard`）。</summary>
    private static bool _realClipboard;

    /// <summary>本次是否子集模式。</summary>
    internal static bool SubsetMode => _only.Length > 0;

    public static int Run()
    {
        /* 剪贴板后端在这里定死：自检默认跑内存实现，一个字节都不进系统剪贴板。
         *
         * 为什么放在 Run 而不是 App 入口：自检的每条入口最终都走这里
         * （--only 子集也是），少一个"某个入口忘了切"的缝隙。
         *
         * 2026-11-26 的现场：部署脚本每跑一次自检，用户剪贴板就被用例道具
         * （`用户原内容-回归` / `用户原内容-改写道具`）顶掉一次，哨兵串
         * `selftest-copy-slot` 还进了剪贴板历史和 Win+V —— 他只是发现
         * "剪贴板里老是出现这一条"，功能本身没坏。 */
        Core.Text.ClipboardAccess.UseSystem();
        if (!_realClipboard) Core.Text.ClipboardAccess.UseMemory();

        /* 护栏：不管用例怎么写，真实剪贴板的内容都不许变。
         * 它挡的是"未来有人又直连 Clipboard.SetText 写用例"这一类复发 ——
         * 内存后端管不到那些人的手，但能管住自检的结论（红了就不许部署）。 */
        RealClipboardGuard? guard = _realClipboard ? null : RealClipboardGuard.Begin();

        Log.AppendLine(_realClipboard
            ? "剪贴板后端：系统剪贴板（--real-clipboard，会真的动剪贴板）"
            : "剪贴板后端：内存（不碰系统剪贴板）");

        // 整体包一层：自检里任何一步意外抛异常，也要保证写出报告并返回退出码，
        // 否则命令行会一直等（之前写 %TEMP% 失败就出现过挂死）。
        try
        {
            RunAll();
        }
        catch (Exception ex)
        {
            _failed++;
            Log.AppendLine();
            Log.AppendLine($"[FATAL] 自检中断：{ex.GetType().Name}: {ex.Message}");
            Log.AppendLine(ex.StackTrace);
            CoreLog.Error("自检中断", ex);
        }

        /* 剪贴板门禁放在所有用例之后、写报告之前：它是整轮自检的"总闸"，
         * 哪怕前面全绿，只要它红了这一轮就不许过。
         *
         * ★ 剪贴板护栏改版（v1.7.98）：三条，各管一段。
         *
         * ## 为什么"进/出快照比对"不能当门禁
         *
         * 旧门禁是"进/出快照比对真实系统剪贴板"。它有一个**机制层面**的缺陷：
         * 比对分不清"自检自己写的"和"外部进程写的"。这台机器上常驻 Chromium 和
         * 剪贴板管理器，它们在自检期间写一次真实剪贴板，门禁就红一次 —— 而自检
         * 本身一个字节都没碰它。实测形态：进=[QS-LEASE-SENTINEL-…] 出=[请核查位于
         * 某目录 …]。
         *
         * ## 为什么不能照字面"让护栏从 ClipboardAccess.Current 取后端"
         *
         * 内存模式下 `ClipboardAccess.Current` 就是 `MemoryClipboardBackend`，而自检
         * 期间**一直在写它**（SelfTest.Startup.cs:324/468/689/720 的 SetText、Clear、
         * WithUserClipboard）。护栏改成读内存后端，就变成"拿内存剪贴板跟自己比"：
         * 进和出必然不同 → **不是变绿，是确定性变红**，而且什么都抓不到。
         *
         * ## 现在守什么
         *
         * ① 门面状态（确定性门禁）：自检全程跑内存后端，因此**经由门面的任何读写
         *    都不可能落到系统剪贴板上**。锁的是成因，永不 flaky。
         *
         * ② 哨兵串（确定性门禁）：真实系统剪贴板里不许出现自检写过的道具串。
         *    它抓的是"绕过门面直连 Clipboard.SetText"这类复发 —— ① 只能证明门面
         *    本身没漏，**绕开它的人 ① 管不到**，② 直接看结果。
         *    2026-11-26 的事故就是哨兵串进了用户剪贴板和 Win+V 历史；QA 在
         *    v1.7.98 验收时又实测到一次（观测行 `出=[selftest-copy-slot]`），
         *    所以它不是理论防线。
         *
         * ③ 内容快照比对（**观测，不判失败**）：它分不清是谁写的，所以不当门禁，
         *    但排障时是线索。
         *
         * ## 三条的分工
         *
         * ① 锁成因（门面包得对不对）—— 确定性，永不 flaky。
         * ② 锁结果（有没有真的漏到系统剪贴板）—— 读得到时确定性；读不到（剪贴板
         *    被别的进程独占）时只记观测行、不判失败，避免随机假红。
         * ③ 给线索（变了什么）—— 不判失败，对外部进程免疫。
         *
         * ## 根因级补位
         *
         * ② 在运行时抓症状；**CI 里的源码级 grep 门禁**
         * （.github/workflows/build.yml）抓根因 —— 不许任何源码直连
         * System.Windows.Clipboard，确定性、零误报。两者互补：CI 拦在提交前，
         * ② 兜住 CI 没跑到的场景，以及 grep 判据边界之外的路径（`CopyTextToSystem`
         * 那类不出现 `Clipboard.` 字面量的间接路径，grep 抓不到 —— 边界写在该
         * 文件的注释里）。
         *
         * `--real-clipboard` 显式 opt-in 时三条都不做：那条模式的用途就是真的去动
         * 系统剪贴板。 */
        if (!_realClipboard)
        {
            /* ① 门面状态：确定性，锁成因，永不 flaky。 */
            Check("自检全程跑内存剪贴板后端（经门面的读写碰不到真实系统剪贴板）",
                Core.Text.ClipboardAccess.IsMemory,
                "后端不是内存实现 —— 门面会直连系统剪贴板");
        }

        if (guard != null)
        {
            /* ② 哨兵串：锁结果 —— 判据是"**本轮**有没有漏"，不是"剪贴板里现在有没有"。
             *
             * 四态（见 JudgeSentinel 的注释）：
             *   · Clean           → 判绿
             *   · LeakedThisRound → 判红（本轮真的漏了）
             *   · PreExisting     → 不判，只记观测（进入前就脏了，不是本轮漏的；
             *                       三态版本会对这种残留永久红，直到有人手动清剪贴板）
             *   · Unreadable      → 不判，只记观测（读不到 ≠ 没泄漏；当门禁只会随机假红）
             *
             * 后两态都不判红，但**都必须记一行** —— 静默吞掉等于门禁失效。 */
            RealClipboardGuard.SentinelVerdict verdict = guard.JudgeSentinel(out string? leaked);
            switch (verdict)
            {
                case RealClipboardGuard.SentinelVerdict.Clean:
                    Check("本轮自检没有把哨兵串漏进真实系统剪贴板", true);
                    break;

                case RealClipboardGuard.SentinelVerdict.LeakedThisRound:
                    /* detail 里必须提示外部污染的可能（QA #15）：本轮实测遇到过一次 ——
                     * 另一个进程的自检在同期往真实剪贴板写了哨兵串，这个门禁把它判成
                     * "本轮泄漏"（判得对，但成因不是自检自己漏的）。不写这句，排障者
                     * 会直接去查自检的写路径，而真凶在别的进程里。 */
                    Check("本轮自检没有把哨兵串漏进真实系统剪贴板", false,
                        $"本轮泄漏的串：{leaked}"
                        + "（若同期有其他进程在跑自检/写剪贴板，可能是外部污染而非自检泄漏"
                        + " —— 先确认没有并发自检，再查自检的写路径）");
                    break;

                case RealClipboardGuard.SentinelVerdict.PreExisting:
                    Log.AppendLine($"[观测] 真实剪贴板进入前已有历史残留「{leaked}」，"
                                   + "不是本轮泄漏，本次不判 —— 建议手动清一次剪贴板");
                    break;

                case RealClipboardGuard.SentinelVerdict.Unreadable:
                    Log.AppendLine("[观测] 真实系统剪贴板读不到（被别的进程独占），哨兵串这一项本次没判");
                    break;
            }

            /* ③ 内容快照比对：诊断用，不判失败。外部进程导致的差异只记一行。 */
            string detail = guard.Unchanged() ? "" : guard.Detail();
            Log.AppendLine(detail.Length == 0
                ? "[观测] 真实系统剪贴板在自检期间未变"
                : $"[观测] 真实系统剪贴板在自检期间变了（多半是外部进程，不是自检）：{detail}");
        }

        /* 夹具索引的临时目录要清（2026-12-11）。
         *
         * `PublishForTest` 每建一次夹具索引就在 %TEMP% 里开一个新目录（必须新，
         * 复用名字会撞上一轮没放干净的句柄），但以前**没人删**：本机实测攒下
         * 2,484 个、309 MB 的空壳索引。放在写报告之前，是因为报告本身也要落盘，
         * 而这一步只该动 %TEMP%；失败只记一行，不把全绿的自检变成崩溃。 */
        try
        {
            int swept = Core.Qbar.QbarIndex.CleanupFixtureDirsForTest();
            if (swept > 0) Log.AppendLine($"[观测] 已清理本轮夹具索引临时目录 {swept} 个");
        }
        catch (Exception ex)
        {
            Log.AppendLine("[观测] 清理夹具索引临时目录失败：" + ex.Message);
        }

        Log.AppendLine();
        if (SubsetMode)
            Log.AppendLine($"（子集模式 --only={_only}：执行 {_ran} 个用例方法，跳过其余）");
        Log.AppendLine($"==== 通过 {_passed} 项，失败 {_failed} 项"
                       + (_skipped > 0 ? $"，按设计跳过 {_skipped} 项" : "")
                       + " ====");
        WriteReport();
        return _failed == 0 ? 0 : 1;
    }

    /// <summary>
    /// 真实剪贴板的进/出快照。**v1.7.98 起内容比对降级为观测**（见 Run() 里的护栏说明）：
    /// 它比对的是真实系统剪贴板，而外部进程（Chromium、剪贴板管理器）随时可能写它，
    /// 这种差异它分不清是不是自检造成的，拿来判失败只会随机红。
    ///
    /// 判据只认"内容"（文字 + 格式名集合），不认"序号"：序号只能证明"有人写过"，
    /// 而这台机器上本来就常驻着剪贴板工具（它会不停写），拿序号判会天天误红。
    ///
    /// 它现在承担两件事：
    ///   · <see cref="RealClipboardGuard.JudgeSentinel"/> —— **门禁**：判"本轮有没有把
    ///     哨兵串漏进真实剪贴板"。四态（Clean / LeakedThisRound / PreExisting /
    ///     Unreadable）里只有 LeakedThisRound 判红 —— 历史残留与读不到都不判，
    ///     否则门禁会长期假红直到有人手动清剪贴板。
    ///   · <see cref="RealClipboardGuard.Unchanged"/> / <see cref="RealClipboardGuard.Detail"/>
    ///     —— **观测**：内容变没变只写日志。
    /// 门禁的另一半在 <see cref="Core.Text.ClipboardAccess.IsMemory"/>（运行时锁成因）
    /// 与 .github/workflows/build.yml 的源码级 grep（锁根因）。
    /// </summary>
    private sealed class RealClipboardGuard
    {
        /// <summary>
        /// <see cref="RealClipboardGuard.JudgeSentinel"/> 的四态结果。
        /// </summary>
        public enum SentinelVerdict
        {
            /// <summary>读到了，进出都不含哨兵串 —— 判绿。</summary>
            Clean,

            /// <summary>进入时不含、退出时含 —— **本轮泄漏，判红**。</summary>
            LeakedThisRound,

            /// <summary>进入时就已含 —— 历史残留，不判红，只记观测。</summary>
            PreExisting,

            /// <summary>读不到（剪贴板被别的进程独占）—— 本次没判，不能当"没泄漏"。</summary>
            Unreadable,
        }

        /* 自检往剪贴板写过的全部道具串（出处见 SelfTest.Startup.cs）。
         *
         * 收录标准：**自检自己造出来的字面量**，不是"任何像测试的词"。
         * 一条都不许收会误红的 —— 宁可少覆盖一个 fixture，也不牺牲确定性：
         * 门禁一旦随机红，团队就会开始忽略它，那比没有更糟。
         *
         * 刻意**不收**的两条：
         *   · `QS-LEASE-SENTINEL-` —— 只在 SelfTest.cs 的注释里出现过，**不是本自检
         *     写出去的串**。实测在真实剪贴板里见过它（外部工具留在那里的），
         *     收进来会被那个外部工具误红。
         *   · `中转内容`（SelfTest.Startup.cs:542）—— 真实中文词，用户剪贴板里完全
         *     可能出现，同样会误红。
         *
         * `selftest-copy-slot` 覆盖 4 处（:575 CopyTextToSystem、:641/695/732 lease.WriteText）；
         * 它同时也是 `「selftest-copy-slot」 · 来自剪贴板管理器`（:702）的子串，
         * 所以那处不必单列。
         *
         * 行号是 2026-12-04 实测核过的。**它们会随 SelfTest.Startup.cs 增删而漂移** ——
         * 核对的办法是 grep 那几个字面量，而不是相信这里的数字。 */
        private static readonly string[] Sentinels =
        {
            "selftest-copy-slot",   // :575 / :641 / :695 / :732（:702 含它）
            "原始文字A",             // :421
            "中转文字B",             // :428
            "中转文字C",             // :468
            "中转文字D",             // :516
            "用户原内容",             // :539
            "用户后来复制",           // :542 / :737
            "用户原内容-回归",        // :635
            "用户原内容-改写道具",     // :689
            "用户进入用例前的剪贴板",  // :728
        };

        private readonly SystemClipboardBackend _real = new();
        private readonly string _text;
        private readonly string _formats;

        private RealClipboardGuard(string text, string formats)
        {
            _text = text;
            _formats = formats;
        }

        public static RealClipboardGuard? Begin()
        {
            try
            {
                var real = new SystemClipboardBackend();
                return new RealClipboardGuard(
                    real.ContainsText() ? real.GetText() : "",
                    DescribeFormats(real));
            }
            catch
            {
                /* 剪贴板被占用读不到：不设护栏，但也别因此判失败。 */
                return null;
            }
        }

        /// <summary>
        /// 本轮自检有没有把哨兵串漏进真实系统剪贴板。
        /// </summary>
        /// <param name="leaked">命中的哨兵串；没有命中时为 <c>null</c>。</param>
        /// <returns>
        /// 四态，调用方按态分别处理：
        /// <list type="bullet">
        /// <item><see cref="SentinelVerdict.Clean"/> —— 读到了，进出都不含哨兵串 → 判绿。</item>
        /// <item><see cref="SentinelVerdict.LeakedThisRound"/> —— 进入时不含、退出时含
        ///       → **本轮泄漏，判红**。</item>
        /// <item><see cref="SentinelVerdict.PreExisting"/> —— 进入时 <c>_text</c> 就已含该串
        ///       → 历史残留，**不判红**，只记观测。</item>
        /// <item><see cref="SentinelVerdict.Unreadable"/> —— 读不到（OpenClipboard 被别的
        ///       进程独占）→ 本次没判，**不能当"没泄漏"**。</item>
        /// </list>
        /// </returns>
        /// <remarks>
        /// 为什么要第四态（PreExisting）：2026-12-04 14:26:39 那轮实测出现过
        /// 「哨兵串 FAIL」与「内容快照未变」**同时成立** —— 进出都含
        /// `selftest-copy-slot`，说明自检开始前剪贴板里就已经有它了（历史残留，
        /// 不是本轮泄漏）。三态版本会对这种残留**永久红**，直到有人手动清剪贴板；
        /// 而门禁一旦长期红，团队就会开始忽略它，那比没有更糟。
        ///
        /// 语义因此从"剪贴板里现在有没有"改成"**本轮有没有漏**"：
        /// 进入时不含、退出时含才算泄漏。判据确定，不引入新的随机性。
        ///
        /// 前三态的理由（读不到 ≠ 没泄漏）仍然成立：早先的单态版本在 catch 里直接
        /// <c>return null</c>，把"读不到"和"没泄漏"混成同一个结果，真泄漏会被静默吞掉。
        /// </remarks>
        public SentinelVerdict JudgeSentinel(out string? leaked)
        {
            string now;
            try
            {
                now = _real.ContainsText() ? _real.GetText() : "";
            }
            catch
            {
                leaked = null;
                return SentinelVerdict.Unreadable;   /* 读不到 ≠ 没泄漏 */
            }

            foreach (string sentinel in Sentinels)
            {
                if (!now.Contains(sentinel, StringComparison.Ordinal)) continue;

                /* 进入时就已经有这一串 → 历史残留，不是本轮漏的。
                 * 继续扫：可能还有别的串是本轮新漏的，那种必须判红。 */
                if (_text.Contains(sentinel, StringComparison.Ordinal)) continue;

                leaked = sentinel;
                return SentinelVerdict.LeakedThisRound;
            }

            /* 退出时含、进入时也含 → 报出是哪一条残留，供人清理。 */
            foreach (string sentinel in Sentinels)
            {
                if (now.Contains(sentinel, StringComparison.Ordinal))
                {
                    leaked = sentinel;
                    return SentinelVerdict.PreExisting;
                }
            }

            leaked = null;
            return SentinelVerdict.Clean;
        }

        public bool Unchanged()
        {
            try
            {
                string now = _real.ContainsText() ? _real.GetText() : "";
                return string.Equals(now, _text, StringComparison.Ordinal)
                       && DescribeFormats(_real) == _formats;
            }
            catch
            {
                return true;   /* 读不到 ≠ 被我们改了 */
            }
        }

        public string Detail()
        {
            string nowText;
            try { nowText = _real.ContainsText() ? _real.GetText() : "(空)"; }
            catch { nowText = "(读不到)"; }
            return $"进=[{Clip(_text)}] 出=[{Clip(nowText)}] 格式 {_formats} → {DescribeFormats(_real)}";
        }

        private static string Clip(string text)
            => text.Length <= 40 ? text : text[..40] + "…";

        private static string DescribeFormats(SystemClipboardBackend real)
        {
            try
            {
                IDataObject? data = real.GetDataObject();
                if (data == null) return "(空)";
                string[] formats = data.GetFormats(autoConvert: false);
                Array.Sort(formats, StringComparer.Ordinal);
                return string.Join(",", formats);
            }
            catch
            {
                return "(读不到)";
            }
        }
    }

    private static void RunAll()
    {
        Section("环境");
        Check("Windows 版本 >= 10", Environment.OSVersion.Version.Major >= 10);
        // 早期只有 x64 一条线，这里断言"必须是 64 位进程"。位宽本身不再是正确性标准 ——
        // 改成信息性断言：真出现"构建与进程位宽不符"这类灵异事件时，detail 一眼可见。
        Check("进程位宽与 IntPtr 一致",
            Environment.Is64BitProcess == (IntPtr.Size == 8),
            $"IntPtr.Size={IntPtr.Size}, Is64BitProcess={Environment.Is64BitProcess}");
        Check("数据目录可创建", TryCreateDataDir());

        Section("按键模型");
        T(nameof(TestKeyNames), TestKeyNames);

        /* 按住拖拽（Wave E-2 改用新引擎）：旧 378 条内部断言随旧派生实现退役，
           这里只钉两件用户看得见的事 —— 升级后手感不漂、--holddrag-config 报告不变。 */
        T(nameof(TestW4Contracts), TestW4Contracts);

        Section("鼠标手势");
        T(nameof(TestGestures), TestGestures);
        /* 混合 DPI：每台显示器一个覆盖窗口（TD-08）。判据 `PickMonitor`/`LocalizePoint`
           是纯函数，另有 4 条**接线**断言（`SurfaceFactoryForTest` 造两块假表面，
           证明点真的进了对应那一块、跨屏那一拍两边的补点顺序对）。 */
        T(nameof(TestGestureOverlayPerMonitor), TestGestureOverlayPerMonitor);
        T(nameof(TestCornerSingleBinding), TestCornerSingleBinding);
        T(nameof(TestGestureHold), TestGestureHold);
        T(nameof(TestGestureMoveRing), TestGestureMoveRing);
        T(nameof(TestGestureChordIdentity), TestGestureChordIdentity);
        T(nameof(TestGestureEngine), TestGestureEngine);
        T(nameof(TestGesturePathReuse), TestGesturePathReuse);
        T(nameof(TestGestureSmoothnessGuard), TestGestureSmoothnessGuard);
        T(nameof(TestGestureTrailSmooth), TestGestureTrailSmooth);
        T(nameof(TestGestureMargin), TestGestureMargin);
        /* 旧引擎内部结构断言（SelfTest.Gestures.WG.cs）已随旧引擎退役，
           行为断言在 SelfTest.W3.cs 的 W3 契约节里重写。 */
        /* 手势菜单（v1.9.38）—— 三件事性质不同，故意拆成三条：
         *   · 「导入」是真 bug：`TranslateCommand` 少一个 `Menu` 分支 = 静默死条目，会吞手势；
         *   · 「列数」是外观追平：`Columns == 1` 必须**一个字节都不变**，所以判据抽成了纯函数；
         *   · 「网格」是窗口结构：只验 ItemsPanel 换没换，像素只能人眼看。
         * 夹具与助手都在 `SelfTest.Menu.cs`。 */
        Section("手势菜单：导入与列数");
        T(nameof(TestWgImportMenu), TestWgImportMenu);
        T(nameof(TestMenuColumns), TestMenuColumns);
        T(nameof(TestMenuGridLayout), TestMenuGridLayout);
        /* 起手位置约束（原 TestStartConstraint）与判拖拽（原 TestDragTimeout）的
           旧断言随旧引擎退役，行为断言在 SelfTest.W3.cs 重写。 */
        T(nameof(TestCornerLeaveAndTap), TestCornerLeaveAndTap);
        T(nameof(TestGestureLabelLook), TestGestureLabelLook);
        /* 录制窗实时预览（v1.9.37）：排名 → 同源 → 并列不拒判 → 候选过滤 → 通配 → 节流 → 界面结构。
         * 拆成七条是为了失败时一眼看出坏在哪一层；它们共用 SelfTest.LivePreview.cs 里的造数助手。 */
        T(nameof(TestLivePreviewRanking), TestLivePreviewRanking);
        T(nameof(TestLivePreviewConsistency), TestLivePreviewConsistency);
        T(nameof(TestLivePreviewAmbiguity), TestLivePreviewAmbiguity);
        T(nameof(TestLivePreviewCandidates), TestLivePreviewCandidates);
        T(nameof(TestLivePreviewWildcard), TestLivePreviewWildcard);
        T(nameof(TestLivePreviewThrottle), TestLivePreviewThrottle);
        T(nameof(TestLivePreviewWindow), TestLivePreviewWindow);
        T(nameof(TestGestureCornerBorrow), TestGestureCornerBorrow);
        T(nameof(TestGestureScopeOrder), TestGestureScopeOrder);
        T(nameof(TestW3Contracts), TestW3Contracts);
        /* Wave L-9（2026-12-17）：自家窗口前台时触发键抬起被 Raw 丢弃 → 幽灵层吞鼠标左右键。
         * 单跑：--only=W9RawReconcile */
        T(nameof(TestW9RawReconcile), TestW9RawReconcile);
        /* Wave L-10（2026-12-17）：换包后旧实例仍在运行 → 新 exe 被单实例静默唤醒吞掉。
         * 单跑：--only=W10StaleInstanceGuard */
        T(nameof(TestW10StaleInstanceGuard), TestW10StaleInstanceGuard);
        T(nameof(TestTrailNightColor), TestTrailNightColor);
        /* v1.9.13：名称框跟着轨迹一起压暗（"以相同的程度" = 同一个 DefaultFactor）。 */
        T(nameof(TestGestureLabelNight), TestGestureLabelNight);
        /* v1.9.14：点「重建索引」直接报「索引打开失败」（2026-12-12 现场）。
         * 它属于索引不属于手势，按本次修复指定的位置登记在这一段；
         * 自检过滤按方法名匹配，单跑用 --only=QbarRebuildOpen，与位置无关。 */
        T(nameof(TestQbarRebuildOpen), TestQbarRebuildOpen);
        T(nameof(TestGestureExtras), TestGestureExtras);
        T(nameof(TestGestureListOrder), TestGestureListOrder);
        /* 后台线程改手势列表 + 钩子线程预判：遍历活集合会抛"集合已修改"（2026-12-03）。 */
        T(nameof(TestGestureCandidatesSnapshot), TestGestureCandidatesSnapshot);

        /* 滚轮手势（v1.5.9.1）在 300382d 那一版还不存在 —— 回滚手势代码时
         * 连同它的自测一起摘掉了，这里不留空洞。 */

        Section("中键菜单");
        T(nameof(TestMiddleMenu), TestMiddleMenu);
        T(nameof(TestWeChatMedia), TestWeChatMedia);
        T(nameof(TestRevealFallback), TestRevealFallback);
        T(nameof(TestAttachMenuLayout), TestAttachMenuLayout);
        T(nameof(TestAttachMenuSession), TestAttachMenuSession);
        T(nameof(TestMiddleMenuFavoriteStar), TestMiddleMenuFavoriteStar);
        T(nameof(TestMiddleMenuSupervisor), TestMiddleMenuSupervisor);
        T(nameof(TestMiddleMenuGate), TestMiddleMenuGate);
        T(nameof(TestAttachMenuLifecycle), TestAttachMenuLifecycle);
        T(nameof(TestFolderCascade), TestFolderCascade);
        T(nameof(TestFolderOpenPaths), TestFolderOpenPaths);
        T(nameof(TestThinScrollBars), TestThinScrollBars);
        T(nameof(TestFavorites), TestFavorites);

        Section("收藏当前文件");
        T(nameof(TestFavoriteFile), TestFavoriteFile);

        Section("笔画平滑");

        T(nameof(TestQbarIndex), TestQbarIndex);
        T(nameof(TestQbarIndexButtons), TestQbarIndexButtons);
        T(nameof(TestQbarIndexQuery), TestQbarIndexQuery);
        T(nameof(TestQbarIndexLifecycle), TestQbarIndexLifecycle);
        /* 读变更失败之后该怎么处置：溢出（1022）不许让监视线程退出、句柄失效要重开、
           说不清的错误退避 1s→30s、连续 5 次才认输（以前溢出一次就 return，状态还写"全部实时"）。 */
        T(nameof(TestQbarWatcherRecovery), TestQbarWatcherRecovery);
        /* v1.9.48 F02：停止请求要能**叫醒**卡在内核里的目录读（overlapped + io 事件 +
           WaitForMultipleObjects），线程退出时自己结清那一票"降级"（Stop 不再替它调 Recover）。 */
        T(nameof(TestQbarWatcherStop), TestQbarWatcherStop);
        /* v1.9.48 F06：Flush 不再在监视线程上同步调 _onBatch —— 入单消费者写队列
           （FIFO 保序 + 代次过滤 + 溢出丢最旧 + 失败限流 + 空闲不常驻）。 */
        T(nameof(TestQbarWriteQueue), TestQbarWriteQueue);
        /* 索引「按前缀删除」（TD-10）：目录改名/递归删除之后，旧路径底下的整棵子树
           必须一次清掉。以前 `case 4` 靠 `ExpandChildren` —— 而旧路径已经不在磁盘上，
           `Directory.Exists` 恒假、恒返回空表，于是"改名一个文件夹"留下一整棵脏子树。 */
        T(nameof(TestQbarIndexPrefixDelete), TestQbarIndexPrefixDelete);

        /* 2026-12-13：这一轮索引**该怎么叙述**。现场是"26 次自愈、一条没丢、
         * 419,319 条、索引就绪"，而报告写着"写入异常 … 失败" —— 判定一直是对的，
         * 错的是措辞。措辞没有任何东西会自己变红，所以必须被断言钉住
         * （`--only=QbarWriteFault` 可单跑）。 */
        Section("索引叙述（自愈 vs 真失败）");
        T(nameof(TestQbarWriteFaultNarrative), TestQbarWriteFaultNarrative);
        T(nameof(TestQbarWriteFaultLoss), TestQbarWriteFaultLoss);
        /* 摘要那一行单独一条：它是用户唯一会读的那一句，"自愈且 Done=true 却说没建完"
         * 是这里最容易退回去的毛病（`--only=QbarSummaryLine` 可单跑）。 */
        T(nameof(TestQbarSummaryLine), TestQbarSummaryLine);

        /* v1.9.40：到点提交（CommitIntervalMs 时间闸的兑现）与「待提交 N 条 · 最多再等 S 秒」文案。
           定时器本体在自检进程里永远不武装（ShouldCommit 自检恒 true），所以这一组钉的是
           两个纯函数：CommitTimerDelay（该不该武装、多久）与 DescribePendingCommit（怎么老实说）。 */
        Section("索引：到点提交");
        T(nameof(TestQbarCommitTimerDelay), TestQbarCommitTimerDelay);
        T(nameof(TestQbarPendingCommitText), TestQbarPendingCommitText);

        /* v1.9.41：「建索引于 …」这一行。沿用旧索引那条路以前用"现在"记账，于是上周建好的
           索引每次重启都被说成今天这次开机建的；不知道时还会摆出 0001-01-01。这里钉住取值
           顺序（FinishedAt 优先）、时钟钳制、以及"不知道就写未知"。 */
        Section("索引：建索引时间");
        T(nameof(TestQbarBuiltAt), TestQbarBuiltAt);

        /* 2026-12-12：正文抽取的格式覆盖 + "支持哪些"与"默认抽哪些"并成同一个真源
         * （`--only=QbarContent`）。抽不出字**不会报错**，只会静默搜不到内容，
         * 所以这一组必须是"造夹具 → 真抽一遍"的实跑，不能只看名单长度。 */
        Section("正文抽取格式");
        T(nameof(TestQbarContentFormats), TestQbarContentFormats);
        T(nameof(TestQbarContentEpub), TestQbarContentEpub);
        T(nameof(TestQbarContentRtf), TestQbarContentRtf);
        T(nameof(TestQbarContentVisio), TestQbarContentVisio);
        T(nameof(TestQbarContentOfficeExtras), TestQbarContentOfficeExtras);
        T(nameof(TestQbarContentPdf), TestQbarContentPdf);
        T(nameof(TestQbarContentWhitelistSource), TestQbarContentWhitelistSource);
        T(nameof(TestQbarContentMigration), TestQbarContentMigration);

        /* 2026-12-11：「重建正文索引」删不掉旧目录时**不许假装成功**。
         * 现场就是这条链路——空 catch 吞掉删除失败、照样 Start()、在旧 schema 上重开，
         * 用户看到"报失败 + 卡住"却没有任何可行动的信息。 */
        T(nameof(TestQbarContentRebuildFailure), TestQbarContentRebuildFailure);

        Section("告警节流与失败收尾");
        /* 2026-12-11：告警节流 + "写入失败之后怎么收尾"（实测那条刷了 6458 次的日志）。 */
        T(nameof(TestLogThrottle), TestLogThrottle);

        Section("轨迹校正");
        T(nameof(TestGestureCanonical), TestGestureCanonical);

        Section("搜索引擎");
        T(nameof(TestSearchEngines), TestSearchEngines);
        T(nameof(TestEngineMigration), TestEngineMigration);

        Section("Qbar 图标");
        T(nameof(TestLegacyIconPathRevival), TestLegacyIconPathRevival);
        T(nameof(TestSearchSiteDedupe), TestSearchSiteDedupe);

        Section("联想解析");
        T(nameof(TestLenientSuggestParser), TestLenientSuggestParser);

        Section("收藏排序与兜底");
        T(nameof(TestFavoriteHeat), TestFavoriteHeat);
        T(nameof(TestFavoriteDraftNeverBlank), TestFavoriteDraftNeverBlank);

        Section("内存与回收");
        T(nameof(TestIdleReclaimer), TestIdleReclaimer);
        T(nameof(TestLruCache), TestLruCache);
        T(nameof(TestIndexHousekeeping), TestIndexHousekeeping);

        Section("表达式求值");
        T(nameof(TestEvaluator), TestEvaluator);

        Section("Qbar 检索");
        T(nameof(TestQbar), TestQbar);
        T(nameof(TestCloudPlaceholderSkip), TestCloudPlaceholderSkip);

        Section("Qbar 标签");
        T(nameof(TestChips), TestChips);

        Section("Qbar 语义层");
        T(nameof(TestQbarSemantics), TestQbarSemantics);

        /* 拼音内核（数据自维护）：表完整性 + 多音字读音集合 + 常用词消歧 + 老口径不退化。
         * 与「Qbar 语义层」分开一节，方便单独跑 `--only=Pinyin`。 */
        Section("拼音内核");
        T(nameof(TestPinyinKernel), TestPinyinKernel);

        Section("Qbar 展开窗口");
        T(nameof(TestQbarExpandSort), TestQbarExpandSort);
        T(nameof(TestQbarTitleSegments), TestQbarTitleSegments);
        // v1.9.33：搜索行换成统一 SearchField + 顺手修掉"开窗跑两遍全盘搜索"
        T(nameof(TestQbarExpandQueryField), TestQbarExpandQueryField);

        Section("设置存取");
        T(nameof(TestSettings), TestSettings);
        T(nameof(TestNotificationStyle), TestNotificationStyle);
        T(nameof(TestDataLocationAndEncryptedExport), TestDataLocationAndEncryptedExport);
        T(nameof(TestStartupLoadsOnce), TestStartupLoadsOnce);
        // v1.9.48 F04：更新健康校验 —— pending 标记 + 启动最早期决策（None/Confirm/Rollback/GiveUp）
        // + 回滚只一次（防回环）+ 摘要硬要求 + ApplyAndRestartCore/CleanupLeftoversIn 隔离目录真实 IO。
        T(nameof(TestUpdatePendingRollback), TestUpdatePendingRollback);

        Section("开机自启");
        T(nameof(TestStartupModeDecision), TestStartupModeDecision);
        T(nameof(TestStartupTaskXml), TestStartupTaskXml);
        T(nameof(TestStartupTaskRepairDecision), TestStartupTaskRepairDecision);
        T(nameof(TestStartupTaskNotFoundPredicate), TestStartupTaskNotFoundPredicate);
        T(nameof(TestStartupTaskCommands), TestStartupTaskCommands);

        Section("取词代理");
        T(nameof(TestSelectionProxyArgs), TestSelectionProxyArgs);
        T(nameof(TestUiaReaderTimeout), TestUiaReaderTimeout);

        Section("剪贴板快照");
        T(nameof(TestClipboardBackup), TestClipboardBackup);
        T(nameof(TestSelfTestDoesNotLeakSentinel), TestSelfTestDoesNotLeakSentinel);
        T(nameof(TestLeaseYieldsToUserCopy), TestLeaseYieldsToUserCopy);
        T(nameof(TestLeaseSurvivesManagerRewrite), TestLeaseSurvivesManagerRewrite);

        Section("失败通知");
        T(nameof(TestActionFailureText), TestActionFailureText);

        Section("基础改键");
        T(nameof(TestBaseRemap), TestBaseRemap);

        Section("使用统计");
        T(nameof(TestUsageStats), TestUsageStats);

        Section("按应用层");
        T(nameof(TestAppLayerOverlay), TestAppLayerOverlay);

        Section("双击动作");
        T(nameof(TestDoubleTapGesture), TestDoubleTapGesture);

        Section("文本片段");
        T(nameof(TestSnippets), TestSnippets);
        T(nameof(TestAliasListSearch), TestAliasListSearch);

        Section("组合键");

        Section("Qbar 搜动作");
        T(nameof(TestQbarActionSearch), TestQbarActionSearch);


        Section("片段可编辑性");
        T(nameof(TestEditableTargetRule), TestEditableTargetRule);

        Section("宏的流程控制");
        T(nameof(TestMacroFlow), TestMacroFlow);

        Section("宏的等待与重试");
        T(nameof(TestMacroWaitAndRetry), TestMacroWaitAndRetry);

        Section("宏的变量与循环计数");
        T(nameof(TestMacroVars), TestMacroVars);
        Section("宏的动作步骤");
        T(nameof(TestMacroActionStep), TestMacroActionStep);
        Section("宏的工作流步骤");
        T(nameof(TestMacroWorkflowSteps), TestMacroWorkflowSteps);

        Section("鼠标位置的坐标换算");
        T(nameof(TestMacroPointMath), TestMacroPointMath);
        T(nameof(TestMacroPointManual), TestMacroPointManual);
        T(nameof(TestMacroPointPlayback), TestMacroPointPlayback);


        Section("键盘设备");
        T(nameof(TestKeyboardDevices), TestKeyboardDevices);

        Section("按设备改键");
        T(nameof(TestDeviceRemap), TestDeviceRemap);

        Section("设备方案");
        T(nameof(TestDeviceProfiles), TestDeviceProfiles);
        T(nameof(TestDeviceAliasAndDefaults), TestDeviceAliasAndDefaults);

        Section("原键替换层");
        T(nameof(TestReplacementLayer), TestReplacementLayer);

        Section("动作分类");
        T(nameof(TestKeyAndMouseCategories), TestKeyAndMouseCategories);

        Section("别名前缀与找回");
        T(nameof(TestSnippetPrefixes), TestSnippetPrefixes);
        T(nameof(TestSnippetFullWidthIme), TestSnippetFullWidthIme);
        T(nameof(TestHotstringGroupRules), TestHotstringGroupRules);

        /* 剪贴板 → 别名（任务 A）与流式尾部匹配（任务 B）。
         * 两个都要能单独跑：--only=SnippetDraft / --only=SnippetBuffer / --only=SnippetSpan */
        Section("剪贴板转别名");
        T(nameof(TestSnippetDraft), TestSnippetDraft);

        Section("别名流式匹配");
        T(nameof(TestSnippetBuffer), TestSnippetBuffer);
        T(nameof(TestSnippetSpan), TestSnippetSpan);
        T(nameof(TestSnippetStreamEngine), TestSnippetStreamEngine);

        /* 2026-12-03 这一批：别名大小写不敏感 + "屏幕上到底删几个字"。
         * 与上面三组分开命名，是为了能单独跑 `--only=Alias`。 */
        T(nameof(TestAliasCase), TestAliasCase);
        T(nameof(TestAliasDeletePlan), TestAliasDeletePlan);
        T(nameof(TestAliasSpaceSwallow), TestAliasSpaceSwallow);
        T(nameof(TestSnippetSpaceArmRules), TestSnippetSpaceArmRules);
        T(nameof(TestSnippetLeftoverHeal), TestSnippetLeftoverHeal);

        /* 2026-12-03 第三次返工：Qbar 弹窗里用别名。
         * 就地展开 + "引擎让出片段展开"那道闸门（`--only=QbarSnippet`）。 */
        Section("Qbar 里用别名");
        T(nameof(TestQbarSnippetScopeGate), TestQbarSnippetScopeGate);
        /* 2026-12-12 改名：旧名 `TestQbarSnippetInlineExpand` 指的是已删的 `SnippetInlineExpand`，
         * 而这个方法现在测的是"按键流判据下的匹配规则"（现场序列 + 40 多条按键流断言）。 */
        T(nameof(TestQbarSnippetPhysicalMatch), TestQbarSnippetPhysicalMatch);
        T(nameof(TestQbarSnippetEngineYield), TestQbarSnippetEngineYield);
        /* 2026-12-13：按**物理键流**判触发（`--only=QbarPhysical`）。
         * 键痕三件套（折叠键 / 按键前的屏幕长度快照 / 当时是否组字）+ 计划 + 落盘，
         * 三个纯函数分开钉：`QbarKeyTrace` / `QbarPhysicalExpand.Plan` / `QbarPhysicalExpand.Commit`。 */
        Section("按键流触发别名");
        T(nameof(TestQbarPhysicalTrace), TestQbarPhysicalTrace);
        T(nameof(TestQbarPhysicalPlan), TestQbarPhysicalPlan);
        T(nameof(TestQbarPhysicalCommit), TestQbarPhysicalCommit);
        T(nameof(TestQbarPhysicalTextUnchanged), TestQbarPhysicalTextUnchanged);
        /* 2026-12-12：`CLP_QBTEXT` 文本流日志的**读取端**（`原因=` / `命中=` 口径的解析）。
         * 只钉解析，不钉规则 —— 规则在上面三组。 */
        T(nameof(TestQbarTextLogHelpers), TestQbarTextLogHelpers);
        /* 2026-12-11：钩子在宿主进程时，闸门要靠 SNIPSCOPE 命令递过去（真正的根因）。 */
        T(nameof(TestQbarSnippetHostScopeBridge), TestQbarSnippetHostScopeBridge);

        Section("启动密码");
        T(nameof(TestStartupPassword), TestStartupPassword);

        Section("旧版 ini 迁移");
        T(nameof(TestLegacyImport), TestLegacyImport);

        Section("动作目录");
        T(nameof(TestActionCatalog), TestActionCatalog);

        Section("录键窗口");
        T(nameof(TestKeyCaptureMouseGuard), TestKeyCaptureMouseGuard);

        Section("帮助页");
        T(nameof(TestHelpActionLine), TestHelpActionLine);

        /* 「快速上手」页那 8 个组合的取数规则（以前是写死的文案，
         * 用户改完按键映射它不跟着变）。 */
        Section("快速上手页");
        T(nameof(TestGuideQuickKeys), TestGuideQuickKeys);
        T(nameof(TestGuideBannerKeycaps), TestGuideBannerKeycaps);

        Section("窗口绑定");
        T(nameof(TestWindowBindings), TestWindowBindings);
        T(nameof(TestDefaultLayer), TestDefaultLayer);
        T(nameof(TestScreenPlacement), TestScreenPlacement);
        T(nameof(TestQbarDipFirstOpen), TestQbarDipFirstOpen);
        T(nameof(TestWindowSearchCache), TestWindowSearchCache);
        T(nameof(TestCloseBehavior), TestCloseBehavior);

        Section("打开文件夹");
        T(nameof(TestFolderLeafName), TestFolderLeafName);

        /* 外部程序的工作目录（2026-11-26 wb2api 事故的回归守卫）：
         * 子进程默认继承父进程的当前目录，忘了给就会把配置写到 InputPlus 脚边。 */
        Section("外部程序启动");
        T(nameof(TestExternalLaunch), TestExternalLaunch);

        Section("窗口激活与最小化");
        T(nameof(TestWindowActivateAndMinimize), TestWindowActivateAndMinimize);

        Section("主题");
        T(nameof(TestTheme), TestTheme);

        Section("界面字体");
        T(nameof(TestFonts), TestFonts);

        Section("界面文案");
        T(nameof(TestUiText), TestUiText);
        T(nameof(TestQbarMaterial), TestQbarMaterial);
        T(nameof(TestThemeMetrics), TestThemeMetrics);
        T(nameof(TestKeyboardFit), TestKeyboardFit);

        Section("界面语言");
        T(nameof(TestLocalization), TestLocalization);

        /* v1.9.10：索引状态串的译文。跟"界面语言"分开一节，因为它的判据不是
         * "语言包齐不齐"，而是"**状态机**里每个值都有文案、且界面真的读了状态机"。 */
        Section("索引状态文案");
        T(nameof(TestIndexStatusText), TestIndexStatusText);

        Section("关于页 · GitHub 令牌");
        T(nameof(TestAboutTokenUi), TestAboutTokenUi);

        Section("Qbar 引擎过滤");
        T(nameof(TestQbarEntryFilter), TestQbarEntryFilter);

        Section("触发键配置");
        T(nameof(TestTriggerConfig), TestTriggerConfig);

        Section("按键名表");
        T(nameof(TestKeyNameTable), TestKeyNameTable);

        Section("组合键往返");
        T(nameof(TestComboRoundTrip), TestComboRoundTrip);
        T(nameof(TestHoldOnOtherKey), TestHoldOnOtherKey);
        T(nameof(TestModifierTracker), TestModifierTracker);

        Section("触发键展示");
        T(nameof(TestTriggerDisplayProps), TestTriggerDisplayProps);

        Section("提权");
        T(nameof(TestElevation), TestElevation);
        T(nameof(TestElevationRoute), TestElevationRoute);
        T(nameof(TestElevatedHookPlacement), TestElevatedHookPlacement);

        Section("提权取词");
        T(nameof(TestSelectionElevated), TestSelectionElevated);

        Section("手势·shell 浮层");
        T(nameof(TestShellOverlay), TestShellOverlay);

        Section("热路径缓存");
        T(nameof(TestHotPathCaching), TestHotPathCaching);

        Section("宏与速查表展示");
        T(nameof(TestMacroDisplayProps), TestMacroDisplayProps);
        T(nameof(TestMacroVarUi), TestMacroVarUi);
        T(nameof(TestMacroInsertGroups), TestMacroInsertGroups);
        T(nameof(TestHelpCoversAllLayers), TestHelpCoversAllLayers);

        Section("动作分类与全局搜索分类（v1.9.23 / v1.9.24）");
        /* 「先分类、后搜索」两处界面共用的纯函数 + 两个面板的组成 + 搜索框一致性守卫。 */
        T(nameof(TestActionCategoryPure), TestActionCategoryPure);
        T(nameof(TestGlobalSearchKind), TestGlobalSearchKind);
        T(nameof(TestMacroActionPanel), TestMacroActionPanel);
        T(nameof(TestSearchPanel), TestSearchPanel);
        T(nameof(TestUnifiedSearchBoxes), TestUnifiedSearchBoxes);

        Section("鼠标位置备注（v1.9.24）");
        /* 备注默认留空：取点按钮就在本软件里，"取点前的前台窗口标题"永远是 Input Plus 自己。 */
        T(nameof(TestMacroPointNoteDefault), TestMacroPointNoteDefault);

        Section("自定义按键录制（v1.9.25）");
        /* 录出来的键怎么归一化、怎么进 Arg、改键为什么不会冲掉绑定的应用。 */
        T(nameof(TestMacroCustomKeyArg), TestMacroCustomKeyArg);

        Section("全局面板的退出方式（v1.9.24）");
        /* 无边框浮层没有系统 ✕；失活即退出靠 _autoClose，出图时必须关掉它否则截空图。 */
        T(nameof(TestSearchPaletteShell), TestSearchPaletteShell);

        Section("宏绑定与 keepKey");
        T(nameof(TestMacroBindableInKeysView), TestMacroBindableInKeysView);
        T(nameof(TestKeepKeyTapAction), TestKeepKeyTapAction);
        T(nameof(TestQbarEngineActions), TestQbarEngineActions);
        T(nameof(TestFilterActions), TestFilterActions);
        T(nameof(TestDictionaryActions), TestDictionaryActions);
        T(nameof(TestTriggerKeyPosition), TestTriggerKeyPosition);
        T(nameof(TestKeyboardLayoutGeometry), TestKeyboardLayoutGeometry);
        T(nameof(TestEditorDensity), TestEditorDensity);
        T(nameof(TestEditorButtonWidths), TestEditorButtonWidths);
        T(nameof(TestResetLayerOne), TestResetLayerOne);
        T(nameof(TestArbitraryWindowBinding), TestArbitraryWindowBinding);
        T(nameof(TestWinBindRestoreLogic), TestWinBindRestoreLogic);
        T(nameof(TestWebPageCategory), TestWebPageCategory);
        T(nameof(TestSmartOpen), TestSmartOpen);
        T(nameof(TestKeycapVisualStates), TestKeycapVisualStates);
        T(nameof(TestProductIdentity), TestProductIdentity);
        T(nameof(TestWebTitleExtract), TestWebTitleExtract);
        T(nameof(TestNoDuplicateKeycaps), TestNoDuplicateKeycaps);
        T(nameof(TestKeycapShortTitles), TestKeycapShortTitles);
        T(nameof(TestWinBindCustomName), TestWinBindCustomName);
        T(nameof(TestQbarThemeContrast), TestQbarThemeContrast);
        T(nameof(TestQbarThemeChanged), TestQbarThemeChanged);
        /* v1.9.50 判据：默认外观走原生亚克力（Attr=19 / state=4）+ 合成底透明 + DWM 圆角，
           且 Show() 前定位不提前建 HWND（Wave H 曾误删合成底透明那一行导致面板发暗）。 */
        T(nameof(TestQbarDefaultAppearanceGuard), TestQbarDefaultAppearanceGuard);
        T(nameof(TestQbarChipTextContrast), TestQbarChipTextContrast);
        T(nameof(TestQbarTabContrast), TestQbarTabContrast);
        T(nameof(TestQbarNativeIndex), TestQbarNativeIndex);
        T(nameof(TestQbarRecentTargets), TestQbarRecentTargets);
        T(nameof(TestQbarOutsideClick), TestQbarOutsideClick);
        T(nameof(TestComplexTriggerKey), TestComplexTriggerKey);
        T(nameof(TestTriggerBadgeFollowsLayer), TestTriggerBadgeFollowsLayer);
        T(nameof(TestSubLayers), TestSubLayers);
        T(nameof(TestSubLayerCombos), TestSubLayerCombos);
        T(nameof(TestSubLayerRepeatAndState), TestSubLayerRepeatAndState);
        T(nameof(TestSubLayerKeyEntersLayerBeforeHold), TestSubLayerKeyEntersLayerBeforeHold);
        T(nameof(TestHoldThresholdWithoutUiTimer), TestHoldThresholdWithoutUiTimer);
        T(nameof(TestOrphanKeyUpIsSwallowed), TestOrphanKeyUpIsSwallowed);
        T(nameof(TestHoldNotMistakenAsTap), TestHoldNotMistakenAsTap);
        T(nameof(TestTriggerTapHoldSemantics), TestTriggerTapHoldSemantics);
        T(nameof(TestErrorFailClosedPolicy), TestErrorFailClosedPolicy);
        T(nameof(TestDirectSearch), TestDirectSearch);
        T(nameof(TestCommandSearchAction), TestCommandSearchAction);
        T(nameof(TestTypeTextAction), TestTypeTextAction);
        T(nameof(TestImeGuard), TestImeGuard);
        T(nameof(TestQbarImeSwitch), TestQbarImeSwitch);
        T(nameof(TestClipboardPaste), TestClipboardPaste);

        Section("自定义按键");
        T(nameof(TestCustomKey), TestCustomKey);

        Section("音量与亮度");
        T(nameof(TestVolumeCore), TestVolumeCore);
        T(nameof(TestBrightnessMath), TestBrightnessMath);
        T(nameof(TestBrightnessPumpStarts), TestBrightnessPumpStarts);
        T(nameof(TestOsdAndTextInput), TestOsdAndTextInput);
        T(nameof(TestOsdAlwaysOnTop), TestOsdAlwaysOnTop);
        T(nameof(TestOsdIconFollowsBrightness), TestOsdIconFollowsBrightness);
        T(nameof(TestOsdIconAnimates), TestOsdIconAnimates);
        T(nameof(TestOsdAboveShellMenu), TestOsdAboveShellMenu);
        T(nameof(TestOsdScalesAcrossDisplays), TestOsdScalesAcrossDisplays);
        T(nameof(TestOsdGlassBackdrop), TestOsdGlassBackdrop);
        /* TD-03：按键映射页顶部搜索的范围必须跟分类下拉是同一个真值
         * （v1.9.31 之前是两个分类下拉各管各的，选着这一类能搜出那一类）。 */
        T(nameof(TestKeysSearchFollowsCategory), TestKeysSearchFollowsCategory);

        /* TD-04：宏动作面板的筛词按步骤记忆（以前切一步就清空，连改几步要重打 N 遍词）。 */
        T(nameof(TestMacroStepFilterMemory), TestMacroStepFilterMemory);

        /* TD-06：MacrosView 的两条铁律（写配置第一行必须问 SelectedStepOrNull、
           切分类绝不写 ActionId）以前只能"靠代码结构保证"——因为它们依赖 AppHost
           那 9 个成员的宽口径，测不了。把宿主收窄成 IMacrosHost 之后就能塞替身了。 */
        T(nameof(TestMacrosViewNeverWritesOnCategorySwitch), TestMacrosViewNeverWritesOnCategorySwitch);

        /* W2 接线：平滑滚动内核迁到 InputPlus.Wheelflow（纯托管），宿主适配层改名 ScrollPump。
           这组断言钉的是引擎的六条硬约束（总量守恒 / 段内不回跳 / 换轴结算 / 反向结算 /
           关闭即冲刷 / 七种路由拒绝）以及持久化 → 引擎参数的投影（出厂 Enabled=false 不许被
           WheelTuning 的默认 true 覆盖）。旧平滑滚动 / 帧节拍 / 判定梯子的断言随旧内核退役。 */
        T(nameof(TestWheelflowPump), TestWheelflowPump);

        /* v1.9.43：滚轮注入失败只关滚轮（不许喂大手势熔断），以及"横向事件只问横向组合"。
           前者是"闸门问错了对象"的真身：一帧一条 INJECT 的失败账记到了整套鼠标手势头上。
           锁屏那条分支自检覆盖不到（IsAvailable 在自检里恒真），文件头已写明。
           本轮的"横向只问横向"改钉 ScrollPump.BindingQuery（纯静态接缝，不再过旧 WheelGate）。 */
        T(nameof(TestWheelInjection), TestWheelInjection);

        /* v1.9.44：注入部分落地必须补抬 —— SendInput 从第 0 条起连续插入 + 批里 down 在前
           ⇒ 部分落地 = 抬起丢了，而鼠标键没有兜底。用 SendInputForTest 缝固定返回值走同一条路径。 */
        T(nameof(TestInjectPartialLanding), TestInjectPartialLanding);

        /* v1.9.45：崩溃现场必须可读 —— 以前 SaveContext 把已经解好的明文又加密了一次，
           数据目录里 5 份 crash-context 全是一行 CLP2:，连自己都没入口读回来。 */
        T(nameof(TestCrashSnapshots), TestCrashSnapshots);

        /* 2026-12-15：「指针在哪台屏 / 这台屏的矩形 / 这台屏的 DPI」收成一处真值。
           TD-08 的 P0 就是同一个概念两份实现、在双屏上给出不同答案。 */
        T(nameof(TestMonitorGeometry), TestMonitorGeometry);

        Section("托盘");
        T(nameof(TestTrayDoubleClick), TestTrayDoubleClick);

        T(nameof(TestToastCoalescing), TestToastCoalescing);
        T(nameof(TestDirectSearchCoversAllEngines), TestDirectSearchCoversAllEngines);
        T(nameof(TestCopyChordEndToEnd), TestCopyChordEndToEnd);
        T(nameof(TestSelectionWatcher), TestSelectionWatcher);
        T(nameof(TestContextHasSelectionWatcher), TestContextHasSelectionWatcher);

        Section("审计修复");
        T(nameof(TestAuditFindings), TestAuditFindings);

        Section("引擎复查修复");
        T(nameof(TestEngineAuditFixes), TestEngineAuditFixes);

        Section("引擎回归（第二轮）");
        T(nameof(TestEngineRegressions2), TestEngineRegressions2);
        T(nameof(TestAuditFixes), TestAuditFixes);
        Section("本地文件加密");
        T(nameof(TestLocalEncryption), TestLocalEncryption);
        T(nameof(TestVaultRecovery), TestVaultRecovery);

        Section("密码库进备份载荷");
        T(nameof(TestVaultInBackup), TestVaultInBackup);
        T(nameof(TestVaultMachineMoveDrill), TestVaultMachineMoveDrill);

        Section("宏可绑定");
        T(nameof(TestMacroIsBindable), TestMacroIsBindable);
        T(nameof(TestActionCategories), TestActionCategories);

        Section("窗口绑定未启动时先启动");
        T(nameof(TestWindowBindingLaunch), TestWindowBindingLaunch);

        Section("窗口点选");
        T(nameof(TestWindowPreview), TestWindowPreview);
        T(nameof(TestPickerWithOverlayVisible), TestPickerWithOverlayVisible);
        T(nameof(TestPickerCommitKeepsResult), TestPickerCommitKeepsResult);

        Section("文字度量");
        T(nameof(TestTextMetrics), TestTextMetrics);

        Section("Qbar 网址与路径");
        T(nameof(TestQbarUrlAndPath), TestQbarUrlAndPath);

        Section("键盘层");
        T(nameof(TestLayers), TestLayers);
        T(nameof(TestLayerIsolation), TestLayerIsolation);
        T(nameof(TestHoldThreshold), TestHoldThreshold);
        T(nameof(TestLayerSurvivesIdle), TestLayerSurvivesIdle);
        T(nameof(TestModifierOnlyBinding), TestModifierOnlyBinding);
        T(nameof(TestModifierTriggerWithRepeat), TestModifierTriggerWithRepeat);
        T(nameof(TestLayerTriggerModifierMask), TestLayerTriggerModifierMask);
        T(nameof(TestContinuousVolumeRepeat), TestContinuousVolumeRepeat);
        T(nameof(TestRepeatSurvivesPhysicalJitter), TestRepeatSurvivesPhysicalJitter);
        T(nameof(TestTwoContinuousKeysIndependent), TestTwoContinuousKeysIndependent);
        T(nameof(TestTriggerRecovery), TestTriggerRecovery);
        T(nameof(TestSubLayerWindowLayout), TestSubLayerWindowLayout);
        T(nameof(TestPopupInputGate), TestPopupInputGate);

        Section("宏");
        T(nameof(TestMacroRecorder), TestMacroRecorder);
        T(nameof(TestMacroLiveRecording), TestMacroLiveRecording);
        /* 自检探针的 F24 一次都不该进宏（v1.9.18：用户报"没按 F24 却录出 F24"）。 */
        T(nameof(TestMacroSelfTestProbeHidden), TestMacroSelfTestProbeHidden);
        /* 同一颗物理按键被两条投喂路径各记一遍（v1.9.19：用户按 521521，录出 55 22 11 …）。 */
        T(nameof(TestMacroDedupTwoSources), TestMacroDedupTwoSources);
        /* v1.9.20：去重凭据从「80ms 时间窗」换成「物理事件身份 + 来源」——
         * 精确编号消灭"两路差 > 80ms 多记一颗"，同源不折叠恢复长按自动重复，
         * 账本按时间裁剪让锚点不会被挤出。 */
        T(nameof(TestMacroDedupExactIdentity), TestMacroDedupExactIdentity);
        /* v1.9.20：宏里录了「双击 Caps」，回放要能唤出 Qbar —— 注入的键进不了热键判定，
         * 所以由播放器自己认手势（见 MacroGestureReplay / MacroPlayer.TryReplayDoubleTap）。 */
        T(nameof(TestMacroReplayDoubleTap), TestMacroReplayDoubleTap);
        T(nameof(TestComboCapture), TestComboCapture);
        T(nameof(TestExtendedCombos), TestExtendedCombos);
        T(nameof(TestMacroStepEditing), TestMacroStepEditing);

        Section("备份加密");
        T(nameof(TestCrypto), TestCrypto);

        Section("导入导出");
        T(nameof(TestExportGroups), TestExportGroups);
        T(nameof(TestExportRoundTrip), TestExportRoundTrip);
        T(nameof(TestExportImport), TestExportImport);
        T(nameof(TestExportImportOnDisk), TestExportImportOnDisk);

        Section("WebDAV");
        T(nameof(TestWebDav), TestWebDav);

        Section("同步载荷");
        T(nameof(TestSyncPayload), TestSyncPayload);
        T(nameof(TestTokenInBackup), TestTokenInBackup);

        Section("备份策略");
        T(nameof(TestBackupPolicy), TestBackupPolicy);
        T(nameof(TestBackupCleanup), TestBackupCleanup);

        Section("窗口与进程");
        T(nameof(TestWindows), TestWindows);

        Section("Qbar 结果行外观");
        T(nameof(TestQbarRowChrome), TestQbarRowChrome);

        Section("对话框外观");
        /* 全仓 17 处 MessageBox 都换成了 AppDialog，按钮红在哪颗、Esc 落在哪颗
         * 是全域行为；v1.9.8 在这里错过一次（危险次按钮不红 + Esc 直接退出），
         * v1.9.9 补上并钉住新旧两种形状。 */
        T(nameof(TestAppDialogShapes), TestAppDialogShapes);

        Section("输入注入");
        T(nameof(TestInput), TestInput);
        /* 真实按键「只落地一部分」不许报成功：以前 `Send()` 的返回值被丢掉、
           收尾恒 `return true` —— 全失败时静默无字且跳过 Unicode 兜底，
           部分落地时 Shift↓ 已发 Shift↑ 没发，修饰键在前台卡住。 */
        T(nameof(TestTextAsKeysLanding), TestTextAsKeysLanding);

        Section("输入文本标签与本地加密");
        T(nameof(TestTypeTextAndVault), TestTypeTextAndVault);

        Section("单实例");
        T(nameof(TestSingleInstance), TestSingleInstance);

        Section("键盘钩子");
        T(nameof(TestHook), TestHook);
        /* 钩子在谁手里 → 该不该喂 Raw Input / 该让谁重装（2026-12-03 Qbar 别名失联）。 */
        T(nameof(TestHookHostGate), TestHookHostGate);
        /* 等宿主 READY 的结束判据（v1.9.5）：READY 最优先 / 宿主死立刻放手 / 预算到才认输。 */
        T(nameof(TestHookHostWait), TestHookHostWait);
        /* 跨进程状态"以可观察事实为准"（P0-2）：STATE 往返、幂等、断线补发、闸门兜底真值表。 */
        T(nameof(TestHostState), TestHostState);
        /* 补喂的有界 + 幂等、重装限频（写错一次就是"打 3 个字出现 6 个"）。 */
        T(nameof(TestRawReplayPolicy), TestRawReplayPolicy);
        /* 「探针没回声」是钩子死了还是泵死了（v1.9.18：泵一死，Rearm 一万次也没用）。 */
        T(nameof(TestHookPumpVerdict), TestHookPumpVerdict);
        /* 泵卡死的 E2E 故障注入状态机（P0-3）：默认关零行为变更，
         * 开时绑定新代次 → 起新泵 → 复验 → 失败 notify+backoff（fake 驱动，不碰全局钩子）。 */
        T(nameof(TestHookPumpFault), TestHookPumpFault);
        /* 重装额度是「每 10 分钟两次」而不是一辈子两次；录制中优先挂起；「句柄在但投递停」与
           「句柄失效」必须分开说（v1.9.20：现场句柄在、投递停，却被报成"被摘/正常"）。 */
        T(nameof(TestHookHygiene), TestHookHygiene);
        T(nameof(TestHookHotPath), TestHookHotPath);
        /* 旧钩子线程退出不许改新一代的生命周期（Stop 的 Join 超时后两条线程共存：
           以前旧线程无条件写 `_running=false; _threadId=0`，把新一代直接打死）。 */
        T(nameof(TestHookRunGeneration), TestHookRunGeneration);
        /* 钩子线程退出不许一律记成故障（v1.9.46：正常退出程序也会留一条
           「ERROR … 从此不再收到任何按键」，5 条全对得上部署重启的时间点）。 */
        T(nameof(TestHookExitClassification), TestHookExitClassification);
        /* 物理修饰键位图：原生 PHYS_MODS 与托管 `_physMods` **必须**同一套位布局
           （分叉那天"Ctrl+滚轮放行"会在两条拓扑上给出不同答案）。 */
        T(nameof(TestPhysicalModifierBits), TestPhysicalModifierBits);
        /* 吞键表三份副本的对账：期望值 / 已推值 / 原生表。脱节的表现是「某个键
           有时候吞有时候不吞」而界面与日志全绿（`iphook_swallow_clear` 之后缓存
           还留着「已对齐」，全量推表就一条都不写）。 */
        T(nameof(TestSwallowTable), TestSwallowTable);
        /* 录键只认手按的键：注入键（宏回放 / 第三方 SendInput）与自检探针不许顶掉刚录的组合
           （2026-12-15 现场 `ctrl+alt+z` 被另一条脚本敲的 5 顶成 `ctrl+alt+5`）。 */
        T(nameof(TestCaptureKeyHygiene), TestCaptureKeyHygiene);

        Section("组合键引擎");
        T(nameof(TestEngine), TestEngine);

        Section("文件对话框");
        T(nameof(TestFileDialogBar), TestFileDialogBar);
        T(nameof(TestDialogClassifier), TestDialogClassifier);

        Section("搜索前建议");
        T(nameof(TestSuggestions), TestSuggestions);
        T(nameof(TestSuggestionFolderExpand), TestSuggestionFolderExpand);

        Section("更新");
        T(nameof(TestUpdateDigest), TestUpdateDigest);
        T(nameof(TestUpdateAssetPick), TestUpdateAssetPick);
        T(nameof(TestUpdateCancellation), TestUpdateCancellation);
        T(nameof(TestGitHubToken), TestGitHubToken);
    }

    /// <summary>写出自检报告（数据目录 + 控制台可用时也打印）。</summary>
    private static void WriteReport()
    {
        string report = Log.ToString();
        try
        {
            Directory.CreateDirectory(AppPaths.DataDir);
            File.WriteAllText(Path.Combine(AppPaths.DataDir, "selftest.log"), report);
        }
        catch (Exception ex)
        {
            CoreLog.Warn("写自检报告失败：" + ex.Message);
        }

        try
        {
            if (NativeConsoleAvailable()) Console.WriteLine(report);
        }
        catch { }
    }

    [System.Runtime.InteropServices.DllImport("kernel32.dll")]
    private static extern IntPtr GetConsoleWindow();

    private static bool NativeConsoleAvailable() => GetConsoleWindow() != IntPtr.Zero;

    private static void Section(string name)
    {
        _pendingSection = name;
    }

    /// <summary>
    /// 跑一个用例方法。过滤串非空时，方法名不含过滤串就整个跳过 ——
    /// 连用例体一起跳过，不是"跑了再丢结果"：这些用例会真起窗口、真装钩子、
    /// 真扫盘，跳过结果但不跳过执行等于一点时间都没省。
    /// </summary>
    private static void T(string name, Action body)
    {
        if (_only.Length > 0 &&
            name.IndexOf(_only, StringComparison.OrdinalIgnoreCase) < 0)
            return;

        _ran++;
        FlushSection();
        body();
    }

    private static void FlushSection()
    {
        string pending = _pendingSection;
        if (pending.Length == 0) return;
        _pendingSection = "";
        Log.AppendLine();
        Log.AppendLine($"── {pending} ──");
    }

    private static void Check(string name, bool ok, string? detail = null)
    {
        FlushSection();
        if (ok) { _passed++; Log.AppendLine($"  [PASS] {name}"); }
        else { _failed++; Log.AppendLine($"  [FAIL] {name}{(detail == null ? "" : "  → " + detail)}"); }
    }

    private static void CheckEqual<T>(string name, T actual, T expected)
    {
        bool ok = EqualityComparer<T>.Default.Equals(actual, expected);
        Check(name, ok, ok ? null : $"期望 {expected}，实际 {actual}");
    }

    /// <summary>
    /// 记一条"**按设计跳过**"：不计入失败，但报告里必须留下痕迹（否则读报告的人
    /// 会以为这一组用例静默消失了）。
    /// </summary>
    private static void Skip(string name, string detail)
    {
        FlushSection();
        _skipped++;
        Log.AppendLine($"  [SKIP] {name}{(detail.Length == 0 ? "" : "  → " + detail)}");
    }

    /// <summary>
    /// 浮点近似比较。磨砂那些 0.306 / 0.485 / 0.29376 都是乘出来的，
    /// 用 == 钉会因为最后一位差一个 ULP 莫名其妙变红。
    /// </summary>
    private static void CheckNear(string name, float actual, float expected, float eps = 1e-4f)
    {
        bool ok = Math.Abs(actual - expected) <= eps;
        Check(name, ok, ok ? null : $"期望 {expected}（±{eps}），实际 {actual}");
    }

    private static void CheckNear(string name, System.Numerics.Vector3 actual, System.Numerics.Vector3 expected,
        float eps = 1e-4f)
    {
        bool ok = (actual - expected).Length() <= eps;
        Check(name, ok, ok ? null : $"期望 {expected}（±{eps}），实际 {actual}");
    }

    private static bool TryCreateDataDir()
    {
        try
        {
            Directory.CreateDirectory(AppPaths.DataDir);
            return true;
        }
        catch { return false; }
    }

    /// <summary>
    /// 抽空 WPF 消息队列若干毫秒。
    /// 自检跑在界面线程上，Show() 之后必须让消息循环转一会儿，
    /// Loaded 才会触发、窗口样式才真正应用。
    /// </summary>
    /// <summary>
    /// 等一个条件成立（边等边抽消息），最多等 <paramref name="timeoutMs"/>。
    ///
    /// 为什么需要：动作是投递到队列线程上执行的，**"投递完 60ms 后一定已经跑完"
    /// 这个假设只在 Debug 下偶然成立** —— Release 里 JIT 更积极、线程调度更紧，
    /// 同一份代码就会偶发失败。所以凡是"等异步结果"的断言都改用这个，
    /// 条件成立就立刻返回，整体并不会变慢。
    /// </summary>
    private static bool WaitUntil(Func<bool> condition, int timeoutMs = 2000)
    {
        var end = DateTime.Now.AddMilliseconds(timeoutMs);
        while (DateTime.Now < end)
        {
            if (condition()) return true;
            DoEvents(15);
        }
        return condition();
    }

    private static void DoEvents(int ms)
    {
        var end = DateTime.Now.AddMilliseconds(ms);
        var frame = new System.Windows.Threading.DispatcherFrame();
        var timer = new System.Windows.Threading.DispatcherTimer(
            System.Windows.Threading.DispatcherPriority.Background)
        {
            Interval = TimeSpan.FromMilliseconds(Math.Max(20, ms)),
        };
        timer.Tick += (_, _) =>
        {
            timer.Stop();
            frame.Continue = false;
        };
        timer.Start();
        System.Windows.Threading.Dispatcher.PushFrame(frame);
    }

    private static bool IsOwnProcess(IntPtr hwnd)
    {
        WindowService.GetWindowThreadProcessIdForTest(hwnd, out uint pid);
        return pid == (uint)Environment.ProcessId;
    }

    /// <summary>"#AARRGGBB" / "#RRGGBB" → 0~1 的 RGB。</summary>
    private static (double R, double G, double B) ParseRgb(string? hex)
    {
        if (string.IsNullOrWhiteSpace(hex)) return (0, 0, 0);
        string s = hex.TrimStart('#');
        if (s.Length == 8) s = s[2..];
        if (s.Length != 6) return (0, 0, 0);
        try
        {
            return (Convert.ToInt32(s[..2], 16) / 255.0,
                    Convert.ToInt32(s.Substring(2, 2), 16) / 255.0,
                    Convert.ToInt32(s.Substring(4, 2), 16) / 255.0);
        }
        catch { return (0, 0, 0); }
    }

    /// <summary>
    /// 从 exe 所在目录逐级向上找仓库里的文件（开发产物下 bin/Release/net10.0-windows
    /// 往上 5 级就是仓库根）。找不到返回 null —— 调用方按 Skip 处理，不判失败。
    /// </summary>
    private static string? FindRepoFile(string relativePath)
    {
        try
        {
            DirectoryInfo? dir = new(AppContext.BaseDirectory);
            for (int depth = 0; depth < 12 && dir != null; depth++, dir = dir.Parent)
            {
                string candidate = Path.Combine(dir.FullName, relativePath);
                if (File.Exists(candidate)) return candidate;
            }
        }
        catch
        {
            /* 路径异常（权限 / 非法字符）就当找不到：源码守卫不该把整个自检拖红。 */
        }
        return null;
    }

}


