using InputPlus.Core.Localization;
using InputPlus.Core.Settings;

namespace InputPlus.Core.Macro;

/// <summary>
/// 宏里的「调用子宏」步骤（Kind = <c>call</c>）在**播放前**就地展开。
///
/// ## 为什么是"展开"而不是"递归播放"
///
/// 子宏要能当函数用：等它做完再继续、Esc 能中断整条链、步数上限管住死循环、
/// 失败能落进调用者所在的重试块。这四条全都建立在"**一条线程、一个步骤表**"上 ——
/// 递归调用 <see cref="MacroPlayer.TryPlay"/> 会另起线程，于是：
///   · Esc 只取消最外层，子宏继续跑；
///   · 步数预算各算各的，A 调 B 一千次也拦不住；
///   · 失败变成"另一个宏失败了"，调用者的重试块收不到。
///
/// 展开成平铺列表之后，播放器完全不知道有子宏这回事：程序计数器、配对表、
/// 重试归属、步数预算都还是原来那一套，语义零改动。
///
/// ## 纯函数
///
/// 展开只吃"宏快照列表 + 目标宏"，不读设置、不碰线程，
/// 因此自检可以直接调它验证深度 / 循环引用 / 顺序，而不用真播一遍。
/// </summary>
public static class MacroCalls
{
    /// <summary>步骤类型 id。</summary>
    public const string Kind = "call";

    /// <summary>
    /// 嵌套深度上限。
    ///
    /// 8 层对"工作流串工作流"足够（用户真实配置通常是 2~3 层），
    /// 而它是**有限**的：展开是纯内存操作，没有上限时一个手滑的 A→B→C→…→A
    /// 配置会在播放前把内存吃光，表现为"按下热键程序直接消失"。
    /// </summary>
    public const int MaxDepth = 8;

    /// <summary>
    /// 这个步骤表里有没有 <c>call</c>。
    ///
    /// 绝大多数宏没有子宏：不先判一下的话，每次播放都要把整份宏列表拿来做解析，
    /// 白白多一次分配。
    /// </summary>
    public static bool HasCall(IReadOnlyList<MacroStep>? steps)
    {
        if (steps == null) return false;
        foreach (var s in steps)
        {
            if (s != null && IsCall(s.Kind)) return true;
        }
        return false;
    }

    /// <summary>
    /// 按 id（精确）或名字（忽略大小写）找子宏。找不到返回 null。
    ///
    /// 先 id 后名字：id 是机器生成的短串，撞上某个用户起的名字完全可能
    /// （用户真会起名叫 "m123" 这种），先比 id 才能让界面里那句话始终指向同一个宏。
    /// </summary>
    public static Core.Settings.Macro? Resolve(IReadOnlyList<Core.Settings.Macro>? catalog, string? idOrName)
    {
        if (catalog == null) return null;

        string key = (idOrName ?? "").Trim();
        if (key.Length == 0) return null;

        foreach (var m in catalog)
        {
            if (m == null) continue;
            if (string.Equals((m.Id ?? "").Trim(), key, StringComparison.Ordinal)) return m;
        }
        foreach (var m in catalog)
        {
            if (m == null) continue;
            if (string.Equals((m.Name ?? "").Trim(), key, StringComparison.OrdinalIgnoreCase)) return m;
        }
        return null;
    }

    /// <summary>
    /// 把 <paramref name="target"/> 里的 <c>call</c> 步骤换成子宏的步骤。
    ///
    /// 返回 false 时 <paramref name="error"/> 是给用户看的原因（子宏不存在 /
    /// 循环引用 / 嵌套太深 / 子宏自己配对错误），调用方据此**不播**。
    /// 注意：展开失败必须整条拒绝，不能"播到一半才发现子宏没了" ——
    /// 半播出去的按键（按下了 Ctrl 没抬起）比不播更糟。
    /// </summary>
    public static bool TryExpand(IReadOnlyList<Core.Settings.Macro>? catalog, Core.Settings.Macro target,
        out List<MacroStep> steps, out string? error)
    {
        steps = new List<MacroStep>();
        error = null;

        if (target == null)
        {
            error = Loc.T("没有要展开的工作流");
            return false;
        }

        var stack = new List<string>();          // 展开栈上的宏 id（根也进来）
        stack.Add((target.Id ?? "").Trim());

        return ExpandInto(catalog, target.Steps, stack, steps, out error);
    }

    /// <summary>
    /// 递归展开。栈里每一层是一个宏的 id —— 深度与循环引用都靠它判。
    /// </summary>
    private static bool ExpandInto(IReadOnlyList<Core.Settings.Macro>? catalog, IReadOnlyList<MacroStep> source,
        List<string> stack, List<MacroStep> output, out string? error)
    {
        error = null;

        foreach (var step in source)
        {
            if (step == null) continue;

            if (!IsCall(step.Kind))
            {
                /* 一律深拷贝：展开结果要脱离设置对象独立存在。
                 * 直接引用的话，播放中途用户在界面上改一步，正跑着的宏就跟着变。 */
                output.Add(step.Clone());
                continue;
            }

            string key = (step.Text ?? "").Trim();
            if (key.Length == 0)
            {
                error = Loc.T("有个「调用工作流」步骤还没选目标工作流");
                return false;
            }

            var child = Resolve(catalog, key);
            if (child == null)
            {
                error = Loc.F("工作流「{0}」不存在（可能已被删除）", key);
                return false;
            }

            string childId = (child.Id ?? "").Trim();

            if (stack.Contains(childId, StringComparer.OrdinalIgnoreCase))
            {
                /* 报出完整链条：只写"循环引用"用户还得自己顺一遍 A→B→C。
                 * 链尾重复的那一环也写上，指向才明确。 */
                var chain = new List<string>(stack) { childId };
                error = Loc.F("工作流循环调用：{0}", string.Join(" → ", chain.Select(Describe)));
                return false;
            }

            /* 8 层是"栈里已经有 8 个宏时就别再加第 9 个"：
             * 根算第 1 层，所以 A→B→…→第 8 个 允许，第 9 个被拒。 */
            if (stack.Count >= MaxDepth)
            {
                error = Loc.F("工作流嵌套太深（最多 {0} 层）：{1}",
                    MaxDepth, string.Join(" → ", stack.Select(Describe)));
                return false;
            }

            /* 子宏自己配对错误 → 在这里就报，别等合并进调用者之后才发现。
             * 合并后报错时步号是**别人的**，用户按步号去改，改的是错的那一步。 */
            var ownFlow = MacroFlow.Compile(child.Steps);
            if (!ownFlow.Ok)
            {
                error = Loc.F("被调用的工作流「{0}」自己的流程控制配对有误：{1}",
                    Describe(childId), ownFlow.Error ?? "");
                return false;
            }

            stack.Add(childId);
            bool ok = ExpandInto(catalog, child.Steps, stack, output, out error);
            stack.RemoveAt(stack.Count - 1);
            if (!ok) return false;
        }

        return true;
    }

    private static bool IsCall(string? kind)
        => string.Equals(kind, Kind, StringComparison.OrdinalIgnoreCase);

    /// <summary>链条里显示 id：id 为空时给个占位，别出现 "A →  → B"。</summary>
    private static string Describe(string id) => string.IsNullOrWhiteSpace(id) ? "?" : id;
}
