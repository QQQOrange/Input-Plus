using System;
using System.Collections.Generic;
using System.Reflection;
using InputPlus.Core.Settings;

namespace InputPlus;

/// <summary>
/// 自检：宏动作面板的筛词**按步骤记忆**（TD-04，2026-12-14）。
///
/// 改之前的行为：`BindStepEditor` 无条件 `ActionSearchBox.SearchText = ""`。
/// 每次改参数 / 上移下移 / 插入删除 / 录完键都会重建列表，于是
/// "筛着同一个词连改几个步骤"要重打 N 遍词。用户真正的用法恰恰是连着改几步。
///
/// 改之后：`_stepFilters` 按步骤对象记账，回填时把词还给那一步。
///
/// 这一组验的是**记账本身的判据**（能被纯函数 / 单方法断言的那部分）：
///   · 没记过的步骤给空串（= 这一类全部，不是"上一步的词"）；
///   · 步骤被删 / 换宏 / 宏被删之后，它的条目必须消失（否则是一片僵尸引用）；
///   · 记忆的词**不许**把这一步自己的动作挡在下拉外面 —— 那条校验在
///     `BindStepEditor` 里靠 `ActionBoxContains`，这里只验 `ActionBoxContains`
///     对"还没选动作"这一档不误伤。
/// </summary>
public static partial class SelfTest
{
    private static void TestMacroStepFilterMemory()
    {
        Section("宏动作面板：筛词按步骤记忆");

        const BindingFlags F = BindingFlags.Instance | BindingFlags.NonPublic;

        var view = new UI.Views.MacrosView();

        var filtersField = typeof(UI.Views.MacrosView).GetField("_stepFilters", F);
        var filterOf = typeof(UI.Views.MacrosView).GetMethod("StepFilterOf", F);
        var prune = typeof(UI.Views.MacrosView).GetMethod("PruneStepFilters", F);
        var contains = typeof(UI.Views.MacrosView).GetMethod("ActionBoxContains", F);

        Check("宏动作面板：有 _stepFilters 账本", filtersField != null);
        Check("宏动作面板：有 StepFilterOf / PruneStepFilters / ActionBoxContains",
            filterOf != null && prune != null && contains != null);
        if (filtersField == null || filterOf == null || prune == null || contains == null) return;

        var ledger = filtersField.GetValue(view) as Dictionary<MacroStep, string>;
        Check("宏动作面板：账本是 Dictionary<MacroStep,string>", ledger != null);
        if (ledger == null) return;

        // ---- 1. 没记过 = 空串（不是 null，也不许串到别的步骤） ----
        var a = new MacroStep { Kind = "action", ActionId = "copy" };
        var b = new MacroStep { Kind = "action", ActionId = "paste" };
        var c = new MacroStep { Kind = "delay" };

        CheckEqual("宏动作面板：没记过的步骤拿到空串（= 这一类全部）",
            filterOf.Invoke(view, new object[] { a }) as string, "");

        // ---- 2. 记了之后谁的就是谁的 ----
        ledger[a] = "贴左";
        ledger[b] = "粘贴";
        CheckEqual("宏动作面板：a 的筛词只还给 a",
            filterOf.Invoke(view, new object[] { a }) as string, "贴左");
        CheckEqual("宏动作面板：b 的筛词只还给 b",
            filterOf.Invoke(view, new object[] { b }) as string, "粘贴");

        // ---- 3. 步骤被删 → 条目消失，活着的步骤不受影响 ----
        var macro = new Macro();
        macro.Steps.Add(a);
        macro.Steps.Add(c);          // b 不在这个宏里了（等价于它被删掉）

        prune.Invoke(view, new object?[] { macro });
        Check("宏动作面板：删掉的步骤的筛词被清掉", !ledger.ContainsKey(b));
        Check("宏动作面板：还在宏里的步骤保留自己的筛词",
            ledger.TryGetValue(a, out string? kept) && kept == "贴左");

        // ---- 4. 换宏 / 宏被删 → 全清 ----
        prune.Invoke(view, new object?[] { null });
        Check("宏动作面板：没有在编辑的宏时账本清空", ledger.Count == 0);

        // ---- 5. 还没选动作的步骤不许被"挡在外面"的校验误伤 ----
        /* ActionBoxContains(null / "") 必须返回 true：新建的动作步骤还没选功能，
         * 这时"这一步的动作在不在下拉里"这个问题没有意义，答 false 会让回填
         * 白清一次筛词（用户刚打好的词没了）。 */
        Check("宏动作面板：还没选动作时不判\"被挡住\"",
            (bool)contains.Invoke(view, new object?[] { null })!
            && (bool)contains.Invoke(view, new object?[] { "" })!);

        Log.AppendLine("[观测] 筛词记忆按 MacroStep 对象记账，"
                       + "步骤删除 / 换宏时由 RefreshSteps 的 PruneStepFilters 清理");
    }
}
