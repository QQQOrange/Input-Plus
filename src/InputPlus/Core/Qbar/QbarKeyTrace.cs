using System;
using System.Collections.Generic;
using System.Text;
using InputPlus.Core.Input;

namespace InputPlus.Core.Qbar;

/// <summary>
/// Qbar 搜索框的**物理键痕迹**：最近按下的那几颗"会产字符的键"，以及每颗键按下那一刻的屏幕状态。
///
/// ## 为什么必须记"三样"而不是"一串字符"
///
/// 2026-12-12 的探针（独立 WPF 宿主、真实 VK 注入、微软拼音自己组字）录到的现场：
/// 用户敲 `；ipdv` 五下键，屏幕上落的是 `；IP地址` —— 输入法把字母改写成了汉字。
/// 于是"屏幕上属于触发词的那一段有几个字符"**不是**触发词长度、也**不是**键数：
///   · `;ipdv` 五键 → 屏幕上 `；IP地址` 五个字（巧合相等）；
///   · `nihao` 五键 → 屏幕上 `你好` 两个字（差三个）。
/// 任何"按键数换算字符数"的推法在真机上都会错位，而错位的表现是**删进用户正文**。
///
/// 所以每按一颗键记三样，且**三样严格同长**（一起进、一起出，见 <see cref="Push"/>）：
///   · 折叠后的键字符（一个键一个字符，喂给 <see cref="SnippetMatcher.MatchSpan"/>）；
///   · 按下这颗键**之前**控件里有几个字符（快照 —— "删几个字"的唯一来源）；
///   · 按下这颗键**时**输入法是否在组字（第一个键就在组字 ⇒ 那一段不属于我们，
///     见 <see cref="QbarPhysicalExpand"/> 的 <see cref="PhysicalExpandReason.ComposingAtFirstKey"/>）。
///
/// ## 为什么是一个类而不是三个 List 散在窗口里
///
/// 三条记录"同长"是全部正确性的前提，而散着放的时候，任何一处 `Add` 少了配对都
/// 不会编译报错 —— 只会让快照与键错位一格，然后静默地删错位置。收进一个类里，
/// "同长"成为构造性质；而且它是纯数据（无 UI、无 IO），`--selftest` 能逐格钉住。
///
/// 容量与引擎的缓冲窗口同一个上限（<see cref="SnippetMatcher.MaxBuffer"/>）：
/// 匹配时能看见的键最多就这么多，留着更早的既没用，又会让"倒数第 k 颗"的语义难说清。
/// </summary>
public sealed class QbarKeyTrace
{
    /// <summary>
    /// 键字符（**已折叠**，见 <see cref="SnippetMatcher.Fold(char)"/>）。
    ///
    /// 存折叠值而不是原文：一个键一个字符，"键数"才等于"字符数"，
    /// <see cref="SnippetMatcher.MatchSpan"/> 给出的 <c>ConsumedLength</c> 才能同时
    /// 解释成"用掉几个键"。再折一遍是幂等的，不影响匹配器自己也会折。
    /// </summary>
    private readonly List<char> _keys = new(SnippetMatcher.MaxBuffer);

    /// <summary>与 <see cref="_keys"/> 同长：按下该键**之前**控件里的字符数。</summary>
    private readonly List<int> _lens = new(SnippetMatcher.MaxBuffer);

    /// <summary>与 <see cref="_keys"/> 同长：按下该键**时**输入法是否在组字。</summary>
    private readonly List<bool> _composing = new(SnippetMatcher.MaxBuffer);

    private int _generation;

    /// <summary>现在留下了几颗键（≤ <see cref="SnippetMatcher.MaxBuffer"/>）。</summary>
    public int Count => _keys.Count;

    /// <summary>
    /// 每次 <see cref="Push"/> / <see cref="PopBack"/> / <see cref="Clear"/> 都 +1。
    ///
    /// 用途：`Plan` 把当时的值抄进计划，落盘前比对 —— 两者不等说明"计划立好之后
    /// 键流又动过"，那个计划描述的位置不再可信，必须丢掉（见
    /// <see cref="PhysicalPlan.TraceGeneration"/>）。没有它就只能靠"再判一次"来兜，
    /// 而"再判一次"正是这一轮拆掉的那种东西。
    /// </summary>
    public int Generation => _generation;

    /// <summary>键流本体（给 <see cref="QbarPhysicalExpand.Plan"/> 转交匹配器用）。</summary>
    public IReadOnlyList<char> Keys => _keys;

    /// <summary>逐键快照（与 <see cref="Keys"/> 同长，下标一一对应）。</summary>
    public IReadOnlyList<int> TextLengths => _lens;

    /// <summary>
    /// 记下一颗键。三条记录一起进；满了先从**头部**丢一颗（保留"最近 64 颗"）。
    ///
    /// 丢头部而不是丢尾部：匹配器只看得见尾巴，而"倒数第 k 颗"这个问法
    /// （<see cref="LengthBeforeFromEnd"/>）本来就是相对尾巴数的 —— 丢头部之后
    /// 这个问法的答案不变，换来的只是更早的键不再参与匹配。
    /// </summary>
    /// <param name="foldedKey">折叠后的键字符（一个键一个字符）。</param>
    /// <param name="textLengthBeforeKey">按下这颗键那一刻、字符还没落屏时的 <c>Input.Text.Length</c>。</param>
    /// <param name="composingAtKey">按下这颗键时输入法是否在组字。</param>
    public void Push(char foldedKey, int textLengthBeforeKey, bool composingAtKey)
    {
        if (_keys.Count >= SnippetMatcher.MaxBuffer)
        {
            _keys.RemoveAt(0);
            _lens.RemoveAt(0);
            _composing.RemoveAt(0);
        }
        _keys.Add(foldedKey);
        _lens.Add(textLengthBeforeKey);
        _composing.Add(composingAtKey);
        _generation++;
    }

    /// <summary>
    /// 退格：只弹掉最后一颗。屏幕上是否**真的**少了一个字，由下一次 <see cref="Push"/>
    /// 的快照自然纠正 —— 这里不猜"退格删掉的是不是那一个字符"（输入法可能一次删两个字，
    /// 也可能只退组字串里的一个字母而屏幕没变）。
    /// </summary>
    public void PopBack()
    {
        if (_keys.Count == 0)
        {
            return;
        }
        _keys.RemoveAt(_keys.Count - 1);
        _lens.RemoveAt(_lens.Count - 1);
        _composing.RemoveAt(_composing.Count - 1);
        _generation++;
    }

    /// <summary>
    /// 整体作废。空格（token 边界）/ 展开之后 / 换一局 / 出现认出字符的键时调。
    ///
    /// 空表也照样 +1（<see cref="Generation"/> 是"动过没有"的记号，不是"里面有几颗"）。
    /// </summary>
    public void Clear()
    {
        _keys.Clear();
        _lens.Clear();
        _composing.Clear();
        _generation++;
    }

    /// <summary>交给 <see cref="SnippetMatcher.MatchSpan"/> 的键串（一个键一个字符）。</summary>
    public string Text()
    {
        if (_keys.Count == 0)
        {
            return "";
        }
        var sb = new StringBuilder(_keys.Count);
        for (int i = 0; i < _keys.Count; i++)
        {
            sb.Append(_keys[i]);
        }
        return sb.ToString();
    }

    /// <summary>
    /// 倒数第 <paramref name="k"/> 颗键按下**之前**，控件里有几个字符（k 从 1 数）。
    ///
    /// 越界返回 -1（**不是** 0 也不是抛异常）：调用方拿 -1 就知道"这条快照不存在"，
    /// 必须整体放弃 —— 返回 0 会被当成"从开头替换"，那是把用户正文整段删掉。
    /// </summary>
    public int LengthBeforeFromEnd(int k)
    {
        if (k <= 0 || k > _keys.Count)
        {
            return -1;
        }
        return _lens[_keys.Count - k];
    }

    /// <summary>倒数第 <paramref name="k"/> 颗键按下时，输入法是否在组字（越界 = false）。</summary>
    public bool ComposingAtFromEnd(int k)
        => k > 0 && k <= _composing.Count && _composing[_composing.Count - k];
}
