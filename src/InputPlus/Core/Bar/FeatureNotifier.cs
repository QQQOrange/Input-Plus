using System;
using System.Collections.Generic;

namespace InputPlus.Core.Bar;

/// <summary>
/// 右下角那条「已使用：功能 · 软件」的**判定**部分：该不该弹、弹什么字。
///
/// 为什么判定与"弹"分开：弹窗是 <c>UI</c> 层的事（<see cref="UI.Windows.ToastWindow"/>），
/// 而"同一功能 60 秒内只提示一次"这条规则**必须能被自检直接验**——
/// 它一旦写错，症状是"点一次识别弹了三条提示"或"第二条永远不弹"，两种都很难在真机上复现。
/// 所以去重表留在这里（<c>Core</c>，不引用 WPF），界面层只负责把返回的那句话显示出来。
///
/// 规则照搬 Quick Achieve（v2.6.7 引入、v2.6.8 收窄）：只在**真正用了一项功能**时弹，
/// 且同一功能 60 秒内只弹一次；不同功能各算各的（识别完再翻译，两条都该看得见）。
/// </summary>
internal static class FeatureNotifier
{
    /// <summary>同一功能的提示间隔（秒）。</summary>
    internal const int DedupSeconds = 60;

    private static readonly object Gate = new();

    /// <summary>功能名 → 上次提示的时刻（UTC）。</summary>
    private static readonly Dictionary<string, DateTime> Last = new(StringComparer.Ordinal);

    /// <summary>清空去重表。仅供自检使用 —— 真机上这一表本来就该跨调用累积。</summary>
    internal static void ResetForTest()
    {
        lock (Gate) Last.Clear();
    }

    /// <summary>
    /// 这次该不该弹？<b>返回 true 时同时记下时刻</b>（所以同一个 feature 不能连问两次还都返回 true，
    /// 这是有意的：判定与记账必须是一件事，分开写迟早会出现"问了没记 → 弹了无数次"）。
    ///
    /// <paramref name="now"/> 由调用方传入而不是内部取 <c>DateTime.UtcNow</c>：
    /// 自检要验"59 秒内不弹、61 秒后弹"，不能靠真的等 60 秒。
    /// </summary>
    internal static bool ShouldShow(string feature, DateTime now)
    {
        string key = (feature ?? "").Trim();
        if (key.Length == 0) return false;

        lock (Gate)
        {
            if (Last.TryGetValue(key, out DateTime prev))
            {
                /* now 比 prev 早（时钟被改回去 / 用了不同来源的钟）时**不弹**。
                 * 看起来反直觉，但另一条路（弹）会让"时间回拨"变成"一连串提示"，
                 * 而这条路的代价只是"那一刻少一条提示"—— 两害相权。 */
                if (now - prev < TimeSpan.FromSeconds(DedupSeconds)) return false;
            }

            Last[key] = now;
            return true;
        }
    }

    /// <summary>
    /// 拼出要显示的那句话：<c>已使用：文字识别 · chrome.exe</c>。
    ///
    /// 拿不到前台应用名时**只省掉后半段**，不写"未知应用"——
    /// 那种占位符看起来像出了故障，而实际情况只是那个进程不让查（见
    /// <see cref="BarAppRules.CurrentAppName"/> 的注释）。
    /// </summary>
    internal static string Compose(string feature, string? app)
    {
        string name = (feature ?? "").Trim();
        if (name.Length == 0) return "";

        string who = (app ?? "").Trim();
        return who.Length == 0 ? "已使用：" + name : "已使用：" + name + " · " + who;
    }
}
