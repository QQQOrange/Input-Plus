using System;
using System.Collections.Generic;

namespace InputPlus.Core.Bar;

/// <summary>
/// Shift 多选的**状态**：哪些引擎被划上了、还能不能再划一个、执行时按什么顺序来。
///
/// 为什么状态也放在 Core 而不是窗口里：窗口只 Hide 不 Close，状态天然会活到下一次弹出 ——
/// "上次 Shift 选中的那几个，下次弹出来还亮着"这种 bug 极难察觉（用户以为程序记住了他的选择，
/// 其实是我们忘了清）。把状态做成一个可清空、可断言的小对象，
/// 收起时调一次 <see cref="Clear"/>，自检也能直接验"清完是 0 个"。
/// </summary>
internal sealed class BarSelection
{
    /// <summary>
    /// 一次最多并行执行几个。**8 不是拍脑袋**：连续 8 次 <c>Process.Start</c>
    /// 在 4GB 内存的老机器上已经把浏览器顶到"开始转圈"了；再多就是替用户
    /// 把机器拖死 —— 而这个动作是他"顺手划了 30 个"造成的，不是他真想开 30 个标签。
    /// </summary>
    internal const int MaxCount = 8;

    private readonly HashSet<string> _names = new(StringComparer.Ordinal);

    /// <summary>已选条数。</summary>
    internal int Count => _names.Count;

    /// <summary>已选的名字（快照，外部改不到内部集合）。</summary>
    internal IReadOnlyCollection<string> Names => new List<string>(_names);

    /// <summary>某条是否已选。</summary>
    internal bool Contains(string? name) => name != null && _names.Contains(name);

    /// <summary>
    /// 切换选中。返回 false 表示**被上限挡住了**（调用方据此提示"一次最多 8 个"）。
    /// 取消选中永远成功（不受上限影响）。
    /// </summary>
    internal bool Toggle(string? name)
    {
        if (string.IsNullOrEmpty(name)) return true;

        if (_names.Contains(name))
        {
            _names.Remove(name);
            return true;
        }

        if (_names.Count >= MaxCount) return false;
        _names.Add(name);
        return true;
    }

    /// <summary>清空（横条收起时调）。</summary>
    internal void Clear() => _names.Clear();
}

/// <summary>
/// 一次多选执行的结果。
///
/// 用记录而不是直接返回 int：调用方既要"执行了几个"（决定记不记最近用过），
/// 也要"为什么一个都没执行"（要能提示用户，而不是静默什么也不发生）。
/// </summary>
internal readonly struct BarBatchResult
{
    internal BarBatchResult(int attempted, int succeeded, IReadOnlyList<string> successNames, string error)
    {
        Attempted = attempted;
        Succeeded = succeeded;
        SuccessNames = successNames ?? Array.Empty<string>();
        Error = error ?? "";
    }

    /// <summary>本来要执行几个。</summary>
    internal int Attempted { get; }

    /// <summary>真的执行成功几个（<see cref="BarExecutor.Execute"/> 返回 true 的）。</summary>
    internal int Succeeded { get; }

    /// <summary>成功的那几条名字（横条据此记"最近用过"）。</summary>
    internal IReadOnlyList<string> SuccessNames { get; }

    /// <summary>被拒/部分失败的原因，空串 = 没事。</summary>
    internal string Error { get; }

    /// <summary>是不是被上限整批拒了（一个都没跑）。</summary>
    internal bool Rejected => Attempted > BarSelection.MaxCount;
}

/// <summary>
/// 多选执行：把"选中的那几个（没选就只算被点的那个）"排成一列，依次交给执行器。
///
/// **并行**在这里就是"依次连续调用"：<c>Process.Start</c> 本身就是同步返回、
/// 把"浏览器正在启动"这件事丢给系统去办，所以连调 8 次的实际效果就是 8 个浏览器
/// 同时在起。**不要**再包一层 <c>Task.WhenAll</c>：那需要把 <c>Process.Start</c>
/// 塞进 Task，日志顺序会变成"谁先跑完谁先记"，出问题时看日志根本对不上用户点了几下。
/// </summary>
internal static class BarMultiSelect
{
    /// <summary>
    /// 算出这一次要执行哪些条目。
    ///
    /// 规则（与用户的心智模型一致）：
    ///   · 有选中项 → **只执行选中的那些**，被点的那个不算（用户点它是为了"执行选择"，
    ///     或者只是随便点一下空白处想把条收起来）；
    ///   · 没有选中项 → 执行被点的那个（老行为）。
    /// 顺序按名字在 <paramref name="catalog"/> 里查，查不到的直接丢掉（配置里改名过的旧条目）。
    /// </summary>
    internal static List<BarEngineItem> Plan(
        IReadOnlyCollection<string>? selectedNames,
        BarEngineItem? clicked,
        Func<string, BarEngineItem?>? find = null)
    {
        var plan = new List<BarEngineItem>();

        if (selectedNames != null && selectedNames.Count > 0)
        {
            Func<string, BarEngineItem?> lookup = find ?? (name => BarCatalog.Find(name));
            foreach (string name in selectedNames)
            {
                BarEngineItem? item = lookup(name);
                if (item != null) plan.Add(item);
            }
            return plan;
        }

        if (clicked != null) plan.Add(clicked);
        return plan;
    }

    /// <summary>
    /// 依次执行。<paramref name="execute"/> 由调用方注入（真机是
    /// <see cref="BarExecutor.Execute"/>，自检是计数用的假执行器）——
    /// 这样这条最容易出错的逻辑（上限、顺序、部分失败）能离线验，而不用真开浏览器。
    /// </summary>
    internal static BarBatchResult Run(
        IReadOnlyList<BarEngineItem>? plan,
        string? text,
        Func<BarEngineItem, string?, bool> execute)
    {
        if (plan == null || plan.Count == 0)
            return new BarBatchResult(0, 0, Array.Empty<string>(), "没有可执行的条目");

        if (plan.Count > BarSelection.MaxCount)
        {
            /* 整批拒掉，而不是"跑前 8 个"。跑一半的话用户看到的是
             * "我选了 9 个，怎么只开了 8 个" —— 比直接拒绝更让人困惑。 */
            return new BarBatchResult(plan.Count, 0, Array.Empty<string>(),
                "一次最多 " + BarSelection.MaxCount + " 个");
        }

        var ok = new List<string>(plan.Count);
        foreach (BarEngineItem item in plan)
        {
            bool done;
            try { done = execute(item, text); }
            catch (Exception ex)
            {
                /* 单个失败不影响后面的：用户选中的是一批"动作"，
                 * 一个动作自己出问题不该把剩下 7 个也一起取消。 */
                CoreLog.Swallow(ex, "横条批量执行 " + item.Name);
                done = false;
            }
            if (done) ok.Add(item.Name);
        }

        string error = ok.Count == plan.Count ? "" : ("有 " + (plan.Count - ok.Count) + " 个没执行成功");
        return new BarBatchResult(plan.Count, ok.Count, ok, error);
    }
}
