using System.Collections.Generic;
using InputPlus.Core.Localization;
using InputPlus.Core.Qbar.Content;

namespace InputPlus.UI;

/// <summary>
/// 正文索引状态的**界面文案**（v1.9.10）。
///
/// ── 这个文件存在的理由 ────────────────────────────────────────────
///
/// 以前设置页直接把 <c>ContentIndex.Status</c> 塞进 <c>TextBlock</c>，而那是一串
/// 硬编码中文。中文界面看不出问题；英文界面里，进度条上那半句永远是
/// 「正在抽取正文 1.4 万/6.7 万」—— 计数是本次实测值，整句查字典也匹配不上。
///
/// 试过、也**明确否决**的两种写法：
///   · 在 UI 侧对中文串做 `switch` / `Contains` 映射 —— 文案改一个字就静默失效，
///     界面退回中文而且没有任何报错，比现在更难查；
///   · 「加一份英文字典按整句匹配」—— 这些串带计数（`13742/67123`），匹配不上。
///
/// 所以句子一律从 <see cref="ContentIndex.CurrentPhase"/>（枚举）**重新拼**：
/// 状态词走语言包，计数走 <see cref="ContentIndex.FormatCount"/>（跟着语言切
/// 「1.4 万」/「14,000」）。日志那侧继续用中文 <c>ContentIndex.Status</c>，两边都从
/// 同一个枚举派生，不会各写各的漂移。
/// </summary>
internal static class ContentPhaseText
{
    /// <summary>分隔符。`·` 是符号不是词，跟着语言翻译反而会变成两个字符宽窄不一。</summary>
    private const string Sep = " · ";

    /// <summary>
    /// 状态词本身（一句短语，不带计数）—— 进度行的前半句、通知里那一句都用它。
    ///
    /// 走 <see cref="ContentIndex.PhaseKey"/> 拿中文原句当语言包的键：英文包里没有这条
    /// 就显示中文原文（不会冒出 `content.phase.ready` 这种 ID）；自检会盯着每个枚举值
    /// 在英文包里都有条目。
    /// </summary>
    internal static string Short(ContentIndex.ContentPhase phase)
        => Loc.T(ContentIndex.PhaseKey(phase));

    /// <summary>
    /// 进度行的完整一句话：状态 + 百分比（有的话）+ 已入库条数。
    ///
    /// <paramref name="percent"/> 为负 = "不知道百分比"（扫描阶段按目录项走，算不出比例），
    /// 这时候**不写**百分比，也不写 0% —— 那是在撒谎。
    /// </summary>
    internal static string Progress(ContentIndex.ContentPhase phase, int percent, long docs)
    {
        var parts = new List<string> { Short(phase) };
        if (percent >= 0) parts.Add(Loc.F("（{0}%）", percent));
        parts.Add(Loc.F(" · 已入库 {0} 条", ContentIndex.FormatCount(docs)));
        return string.Concat(parts);
    }

    /// <summary>
    /// 正文索引那张卡顶上的一行（原来的 <c>ContentIndex.Describe()</c>）。
    ///
    /// 这是**界面**文案，所以它搬到了 UI 侧：Core 里那条中文串已经被删掉了
    /// （留着就总会有人再把它塞进 TextBlock —— 这正是 v1.9.10 的病根）。
    /// </summary>
    internal static string Describe()
    {
        if (!ContentIndex.Enabled) return Loc.T("正文索引：已关闭");

        var parts = new List<string>
        {
            Loc.F("正文索引：{0} 条", ContentIndex.FormatCount(ContentIndex.Docs)),
        };
        if (ContentIndex.Bytes > 0) parts.Add(ContentIndex.FormatSize(ContentIndex.Bytes));

        if (ContentIndex.Building)
        {
            int percent = ContentIndex.Progress;
            parts.Add(percent >= 0 ? Loc.F("建立中 {0}%", percent) : Loc.T("建立中"));
        }
        else if (ContentIndex.Ready)
        {
            parts.Add(Loc.F("上次提交 {0} ms", ContentIndex.LastCommitMs));
        }

        if (ContentIndex.Failed > 0) parts.Add(Loc.F("抽取失败 {0}", ContentIndex.Failed));
        /* 失败原因原样贴（`Cleanup.txt` 那句"哪个目录删不掉"必须是原文，
         * 翻译会把路径和下一步动作磨掉）。 */
        if (ContentIndex.Problem.Length > 0) parts.Add(Loc.F("问题：{0}", ContentIndex.Problem));

        return string.Join(Sep, parts);
    }
}
