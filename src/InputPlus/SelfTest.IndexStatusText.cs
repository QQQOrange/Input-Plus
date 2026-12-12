using System;
using System.IO;
using InputPlus.Core.Localization;
using InputPlus.Core.Qbar;
using InputPlus.Core.Qbar.Content;

namespace InputPlus;

/// <summary>
/// 索引状态文案的自检（v1.9.10）。
///
/// ── 为什么这组用例必须存在 ────────────────────────────────────────
///
/// 这一版修的是"英文界面里夹中文"：状态串原来是二十来处硬编码中文，直接印到界面上。
/// 改法是把状态收进一个枚举（<see cref="ContentIndex.ContentPhase"/> /
/// <see cref="QbarIndex.QbarPhase"/>），日志和界面都从那一个枚举派生。
///
/// 这种"单一真源"的重构有个典型退化方式：**以后有人加了新枚举值，忘了配文案**。
/// 那时 <c>StatusZh</c> 的 `_ =>` 兜底会返回上一个/默认句子，界面显示一句
/// 与真实状态无关的话，而且没有任何东西会红 —— 比原来的硬编码中文更难查。
///
/// 所以这里的断言一律用 `Enum.GetValues<T>()` 遍历**全部**枚举值：
/// 谁加了新值没配文案，这里立刻红，不用记得回来改用例。
///
/// 断言都写成**可判定**的形式（非空 / 不等于原文 / 语言包里真有条目），
/// 没有那种"永远为真"的形状。
/// </summary>
public static partial class SelfTest
{
    /// <summary>
    /// 每个状态都必须能同时得到：非空中文 + 英文包里真有这条 + 译文里没有汉字。
    /// </summary>
    internal static void TestIndexStatusText()
    {
        string original = Loc.Language;
        try
        {
            TestOneStatusTable(
                "正文索引",
                Enum.GetValues<ContentIndex.ContentPhase>(),
                ContentIndex.PhaseKey,
                ContentIndex.StatusZh,
                p => UI.ContentPhaseText.Short(p));

            TestOneStatusTable(
                "文件索引",
                Enum.GetValues<QbarIndex.QbarPhase>(),
                QbarIndex.PhaseKey,
                QbarIndex.StatusZh,
                p => Loc.T(QbarIndex.PhaseKey(p)));

            TestExitGuardKeysExist();
            TestPhaseFollowsRebuildFailure();
        }
        finally
        {
            /* 这组用例会真的切到英文，必须切回去：后面所有断言（按键名、菜单文案）
             * 都在中文状态里跑，留下来的话失败原因会变得莫名其妙。 */
            Loc.Apply(original);
        }

        Check("索引状态文案：跑完语言已还原", Loc.Language == original,
            $"期望 {original}，实际 {Loc.Language}");
    }

    /// <summary>一张状态表的四项体检（两张表共用同一段判据，避免两边判得不一样）。</summary>
    private static void TestOneStatusTable<TPhase>(
        string what, TPhase[] phases, Func<TPhase, string> key, Func<TPhase, string, string> zh,
        Func<TPhase, string> shortText)
        where TPhase : struct, Enum
    {
        Check($"{what}：状态枚举不是空的", phases.Length > 0, $"只有 {phases.Length} 个值");

        var missingZh = new System.Collections.Generic.List<string>();
        var enumNameLeak = new System.Collections.Generic.List<string>();
        var missingKey = new System.Collections.Generic.List<string>();
        var cjkInEnglish = new System.Collections.Generic.List<string>();
        var untranslated = new System.Collections.Generic.List<string>();

        Loc.Apply("en-US");

        foreach (TPhase phase in phases)
        {
            string k = key(phase);
            string cn = zh(phase, "");

            if (string.IsNullOrWhiteSpace(cn)) missingZh.Add(phase.ToString());
            /* 中文句子不能等于枚举名 —— `Ready` 这种英文词出现在中文日志里
             * 就是"忘了配文案"最典型的样子。 */
            if (string.Equals(cn, phase.ToString(), StringComparison.Ordinal)) enumNameLeak.Add(phase.ToString());
            if (string.IsNullOrWhiteSpace(k)) missingKey.Add(phase.ToString());

            string? en = string.IsNullOrWhiteSpace(k) ? null : Loc.LookupInForTest("en-US", k);
            if (en == null) { missingKey.Add(phase + " → " + k); continue; }
            if (CjkInValue.IsMatch(en)) cjkInEnglish.Add(phase + " → " + en);

            /* 英文界面下 Short() 必须真的变英文。这一条把"UI 到底读没读枚举"
             * 也钉住了：如果哪天真有人把 UI 改回读中文 Status，这里立刻红。 */
            string shown = shortText(phase);
            if (string.Equals(shown, k, StringComparison.Ordinal)) untranslated.Add(phase + " → " + shown);
        }

        Check($"{what}：每个状态都有中文文案", missingZh.Count == 0, Join5(missingZh));
        Check($"{what}：中文文案不是枚举名", enumNameLeak.Count == 0, Join5(enumNameLeak));
        Check($"{what}：每个状态在英文包里都有条目", missingKey.Count == 0, Join5(missingKey));
        Check($"{what}：英文译文里没有残留汉字", cjkInEnglish.Count == 0, Join5(cjkInEnglish));
        Check($"{what}：英文界面下状态词真的变成英文", untranslated.Count == 0, Join5(untranslated));
    }

    private static string Join5(System.Collections.Generic.List<string> items)
        => items.Count == 0 ? "" : string.Join(" / ", items.Count > 5 ? items.GetRange(0, 5) : items);

    /// <summary>
    /// <c>ExitGuard</c> 里那几句正文是 <c>Loc.F</c> 的，键缺了不会报错 ——
    /// 只是英文界面上原样显示中文。这一条把用到的键逐个点名查一遍。
    /// </summary>
    private static void TestExitGuardKeysExist()
    {
        string[] keys =
        {
            "文件索引正在重建（已扫 {0} 个文件），现在退出会中断这一轮，下次启动要重新扫。",
            "正文索引正在抽取（已入库 {0} 条，{1}%），现在退出会中断抽取，下次启动会接着抽。",
            "正文索引正在抽取（已入库 {0} 条），现在退出会中断抽取，下次启动会接着抽。",
            "正在重建索引",
            "继续重建",
            "退出",
        };

        var bad = new System.Collections.Generic.List<string>();
        foreach (string k in keys)
        {
            string? v = Loc.LookupInForTest("en-US", k);
            if (v == null || CjkInValue.IsMatch(v)) bad.Add(k);
        }
        Check("退出确认框：用到的语言包键在英文包里全都存在", bad.Count == 0, Join5(bad));
    }

    /// <summary>
    /// 状态机不是摆设：真的走一条失败路径，<see cref="ContentIndex.CurrentPhase"/> 必须
    /// 落到对应那支，而且 <c>Status</c>（中文串）必须还是从同一个枚举派生出来的那句。
    ///
    /// 夹具与 <see cref="TestQbarContentRebuildFailure"/> 同一个思路：一个被
    /// <see cref="FileShare.None"/> 独占打开的文件，让清目录必然失败 —— 稳定、不要杀软。
    /// 断言"失败时状态没漂移"比断言某个固定中文串更有价值：它同时钉住了
    /// "枚举改了而 StatusZh 没跟上"和"有人又偷偷写回裸字符串"两种退化。
    /// </summary>
    private static void TestPhaseFollowsRebuildFailure()
    {
        string dir = NewContentDir();
        string locked = Path.Combine(dir, "locked.idx");
        try
        {
            using var hold = new FileStream(locked, FileMode.Create, FileAccess.Write, FileShare.None);
            using (ContentIndex.UseIndexDirForTest(dir))
            {
                ContentIndex.RequestRebuild();

                CheckEqual("正文索引状态机：旧目录删不掉 → 状态是 RebuildFailed",
                    ContentIndex.CurrentPhase, ContentIndex.ContentPhase.RebuildFailed);

                /* 关键一条：日志里那句中文必须**等于**从枚举派生出来的那句。
                 * 不相等就说明 Status 又被谁写成了自由字符串 —— 那正是本版要治的病。 */
                CheckEqual("正文索引状态机：Status 与枚举派生值一致（没有裸字符串漂移）",
                    ContentIndex.Status,
                    ContentIndex.StatusZh(ContentIndex.CurrentPhase, ContentIndex.StatusDetail));

                Check("正文索引状态机：失败态的中文文案非空且不是枚举名",
                    ContentIndex.Status.Length > 0
                    && !string.Equals(ContentIndex.Status, "RebuildFailed", StringComparison.Ordinal),
                    ContentIndex.Status);
            }
        }
        finally
        {
            DropContentDir(dir);
        }
    }
}
