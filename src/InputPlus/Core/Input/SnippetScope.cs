using System;
using System.Threading;

namespace InputPlus.Core.Input;

/// <summary>
/// 「片段展开由弹出层自己负责」的进程级闸门（目前只有 Qbar 用它）。
///
/// ## 为什么需要它（2026-12-03 第三次返工）
///
/// 用户的诉求是「在 Qbar 弹窗里面用别名」。Qbar 的搜索框是**本程序自己的 WPF TextBox** ——
/// 也就是说，文本已经在我们手里了，展开这件事完全可以就地做一次字符串替换，
/// 不需要走「全局钩子 → 物理键缓冲 → 回删 → 剪贴板/Unicode 注入」那条链。
///
/// 但那条链还在：引擎照样在 Qbar 里跑片段判定。两条路同时活着必然打架：
///   · 钩子活着时两边都展开 → 用户看到内容被展开**两次**（第二次把第一次的正文当触发词删）；
///   · 钩子静默、靠 Raw Input 补喂时，引擎会用**过期**的键流去删 Qbar 里的正文；
///   · 就算只展开一次，"删几个字符"也是拿物理键数去猜屏幕，和就地替换的结果不一致。
///
/// 所以需要一句话能把引擎那条链**整条关掉**：闸门打开期间
/// <see cref="HotkeyEngine"/> 的片段判定在最前面就返回，一个字符都不碰。
///
/// ## 边界（改这里之前先读）
///
/// 1. **只管片段**。触发键、层、改键、手势、宏、滚轮…… 一条都不受影响 ——
///    闸门检查只出现在 `ObserveSnippet` 的第一行。用户在 Qbar 里照样能用一切快捷键。
/// 2. **纯静态、无 UI、无 IO**。引擎在钩子/泵线程上每个键读一次，
///    这里只有一次 <see cref="Volatile.Read(ref int)"/>。
/// 3. **进出成对 + 嵌套计数**。Qbar 是"每次 Open 进一层、Hide/关闭退一层"，
///    但它同时还有"淡出动画没播完又被唤出"这类重入路径 —— 计数保证
///    任何一条路径漏掉/多还一次都不会把闸门永久卡死（见 <see cref="Exit"/> 的说明）。
/// 4. **复位要能兜住崩溃**：窗口没走正常关闭路径（进程内的意外、渲染线程把窗口拆了）
///    时，<see cref="Reset"/> 是唯一出口，由宿主退出流程与自检各调一次。
///
/// ## 跨进程（2026-12-11 补齐）
///
/// 闸门本身仍是**进程内**的静态量，但钩子宿主模式（`--hookhost`，钩子在另一个进程里）
/// 下这句话现在也成立 —— 靠主程序控制管道上的一条 <c>SNIPSCOPE 1/0</c>
/// （见 <see cref="HookHost.ApplySnippetScope"/>），宿主收到后对自己的
/// <see cref="SnippetScope"/> 做同样的进出，并顺手调
/// <see cref="HotkeyEngine.YieldSnippetToPopup"/> 撤掉已经预装进原生表的那颗空格。
///
/// 为什么不能只靠"钩子不在本进程时 Qbar 收不到键"这个旧结论：
/// 那条结论（见 <see cref="HotkeyEngine.OwnWindowInputMode"/>）说的是**主进程的引擎**
/// 收不到钩子事件，可宿主的钩子是全局的、看得见 Qbar 前台时的输入。1.9.0 实测：
/// 宿主的引擎在 Qbar 里照样回删 5 个字符 + 注入正文，和 Qbar 的就地替换同时发生，
/// 搜索框里最终是 `SANDBOX-OKSANDBOX-OK`（正文贴了两遍）。
///
/// 两件配套，缺一不可：
///   · 主程序在 <c>HoldSnippetScope</c> / <c>ReleaseSnippetScope</c> 里把状态递给宿主
///     （`AppHost.NotifyHostPopupSnippetScope`，只在 `HookDelegatedToHost` 时发）；
///   · 宿主那侧有一条**不依赖管道**的兜底（<see cref="HookHost.OrphanScopeExpired"/>）：
///     闸门开着而前台连续 3 秒不是本程序 ⇒ 这条闸门没人认领，自动收回。
///     否则一条丢掉的 `SNIPSCOPE 0` 会让"关掉 Qbar 之后哪儿都不展开别名"永久成立，
///     而用户没有任何办法自己恢复。
/// </summary>
public static class SnippetScope
{
    private static int _depth;

    /// <summary>现在由弹出层自己展开片段（引擎那条链必须让开）。</summary>
    public static bool ExpandedByPopup => Volatile.Read(ref _depth) > 0;

    /// <summary>当前嵌套层数（诊断 / 自检用）。</summary>
    public static int Depth => Volatile.Read(ref _depth);

    /// <summary>开关状态变化（true = 弹出层接管）。在调用 Enter/Exit 的线程上同步触发。</summary>
    public static event Action<bool>? Changed;

    /// <summary>
    /// 进入接管态。与 <see cref="Exit"/> 成对调用。
    ///
    /// 调用方**必须**保证同一条窗口生命周期里只进一次：Qbar 用
    /// `_snippetScopeHeld` 那个 bool 兜，因为 `Open()` 会在"淡出没播完又被唤出"
    /// 这类路径上被重入（见 <see cref="HotkeyEngine.YieldSnippetToPopup"/> 的说明）。
    /// </summary>
    public static void Enter()
    {
        if (Interlocked.Increment(ref _depth) != 1) return;
        Raise(true);
    }

    /// <summary>
    /// 退出接管态。多还一次不会把计数压成负数，也不会在"其实还有一层"时提前放行。
    ///
    /// 为什么要容忍多还：Qbar 的 HideQbar / OnClosed / 异常兜底三条路都会调它，
    /// 其中至少两条会在同一次关闭里都跑一遍。宁可这里宽容，也不要让闸门卡住 ——
    /// 卡住的表现是"关掉 Qbar 之后别处再也不展开别名"，用户根本没法自己恢复。
    /// </summary>
    public static void Exit()
    {
        if (Interlocked.Decrement(ref _depth) > 0) return;
        Interlocked.Exchange(ref _depth, 0);
        Raise(false);
    }

    /// <summary>无条件清空（退出程序 / 出错兜底用）。</summary>
    public static void Reset()
    {
        if (Interlocked.Exchange(ref _depth, 0) == 0) return;
        Raise(false);
    }

    private static void Raise(bool taken)
    {
        try { Changed?.Invoke(taken); }
        catch (Exception ex) { CoreLog.Swallow(ex, "片段展开接管：通知引擎"); }
    }
}
