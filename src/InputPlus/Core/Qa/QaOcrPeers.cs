using System;
using System.Collections.Generic;

namespace InputPlus.Core.Qa;

/// <summary>
/// 「这一轮识别到底跑哪几家」的**唯一判定**（按格多模型 P0-5）。
///
/// <h3>为什么单独抽出来</h3>
/// 这条规则要同时被三处遵守：执行器（<c>BarExecutor</c> 传不传这一格的 peers）、
/// 宿主（<c>QaActionHost</c> 决定回落）、结果窗（<c>OcrResultWindow</c> 拼首轮清单）。
/// 三处各写一遍的结果不是"重复代码"，而是**三种行为**：最典型的坏结果是
/// "这一格配了 peers，结果窗还在读全局"——配了不生效，而界面上看不出任何异常。
///
/// <h3>回落语义（老配置一个字都不许变）</h3>
/// <see cref="Effective"/> 的规则只有一条：<b><c>peers</c> 为空/null 就用全局
/// <c>QaSettings.OcrPeers</c></b>。所以老用户（从来没配过 <c>EntryPeers</c>）走的
/// 与 T04 之前**完全同一条**路：全局列表原样进 <see cref="Compose"/>。
///
/// 复制一份而不是把全局那个 <c>List</c> 直接往下传：结果窗是异步跑的，
/// 而设置页随时可能改掉全局列表（用户点了别处）——同一轮里前后两半看到两份不同的
/// 数据会很难查。这里只做一次浅拷贝，元素顺序与内容原样保留。
/// </summary>
internal static class QaOcrPeers
{
    /// <summary>一家都没有时退回的引擎 id。本地识别、零凭据（与 <see cref="QaSettings.OcrEngine"/> 出厂值一致）。</summary>
    internal const string FallbackEngine = "windows";

    /// <summary>
    /// 这一格实际要用的 peers：<paramref name="peers"/> 非空就用它，
    /// 否则回落 <paramref name="global"/>（<see cref="QaSettings.OcrPeers"/>）。
    ///
    /// 只做浅拷贝，**不 Trim、不去重**：这两件事是 <see cref="Compose"/> 的活，
    /// 而"回落"这一层如果也动手，"同一个 id 在两处被规整成不同形态"就会冒出来。
    /// </summary>
    internal static List<string> Effective(IReadOnlyList<string>? peers, IReadOnlyList<string>? global)
    {
        IReadOnlyList<string>? source = peers != null && peers.Count > 0 ? peers : global;

        var result = new List<string>();
        if (source == null) return result;

        foreach (string? peer in source)
        {
            /* null 跳过：手改过的 json 里 "OcrPeers": [null] 是可能的，
             * 原窗口那句 `peer.Length == 0` 会在 null 上抛 —— 一次 NRE 会被
             * 首轮的 try/catch 收成"识别失败"，而真正的原因（配置里有个 null）
             * 在界面上永远看不出来。 */
            if (string.IsNullOrEmpty(peer)) continue;
            result.Add(peer);
        }
        return result;
    }

    /// <summary>
    /// 首轮要跑的那串引擎 id：主引擎在前 + peers 去重（忽略大小写）+ 一家都没有时兜底。
    ///
    /// 这段逻辑**逐字搬自** <c>OcrResultWindow.RunFirstRoundAsync</c> 的旧实现
    /// （T04b 之前那里是内联的），搬出来只为让"老用户看到的行为没变"能被自检钉住。
    /// 改这里之前先看 <c>SelfTest.Qa</c> 里那几条逐字节断言。
    /// </summary>
    /// <param name="primary">主引擎 id（<see cref="QaSettings.OcrEngine"/>）。空串 = 没有主引擎。</param>
    /// <param name="peers">其余引擎（已经过 <see cref="Effective"/>）。可以为 null。</param>
    internal static List<string> Compose(string? primary, IReadOnlyList<string>? peers)
    {
        var ids = new List<string>();

        string first = primary ?? "";
        if (first.Length > 0) ids.Add(first);

        if (peers != null)
        {
            foreach (string? peer in peers)
            {
                if (string.IsNullOrEmpty(peer)) continue;
                if (ids.Exists(x => string.Equals(x, peer, StringComparison.OrdinalIgnoreCase))) continue;
                ids.Add(peer);
            }
        }

        if (ids.Count == 0) ids.Add(FallbackEngine);
        return ids;
    }
}
