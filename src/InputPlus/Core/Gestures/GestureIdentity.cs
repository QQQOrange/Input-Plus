using System;
using System.Collections.Generic;
using System.Linq;

namespace InputPlus.Core.Gestures;

/// <summary>
/// 手势的身份（去重用）。
///
/// 同一条手势 = 同一个作用目标 + 同一种触发方式 + 同一颗起始键/组合键 +
/// 同一个笔画/角落/边缘。动作、名称、备注不参与比较：它们是要被改的东西，
/// 不能拿来区分“这是不是同一条手势”。
/// </summary>
public static class GestureIdentity
{
    public static string Signature(MouseGesture g)
    {
        string app = (g.AppPath ?? "").Trim().ToLowerInvariant();
        string kind = (g.Kind ?? "stroke").Trim().ToLowerInvariant();
        string button = (g.Button ?? "").Trim().ToLowerInvariant();
        string chord = (g.Chord ?? "").Trim().ToLowerInvariant();

        // 笔画优先用方向串；老配置没有方向串时退回扁平点列，至少不会把
        // “两个都没方向串”的完全不同笔画误判成同一条。
        string trigger;
        if (kind == "stroke")
        {
            g.EnsurePattern();
            /* 普通笔画不再有“边缘限制”：同方向串就是同一条手势。
             * Edge 只对贴边滚轮（edgewheel）有意义。 */
            trigger = !string.IsNullOrWhiteSpace(g.Pattern)
                ? $"p:{g.Pattern.Trim()}"
                : "d:" + string.Join(",", g.Path ?? new List<int>());
        }
        else if (kind == "wheel")
        {
            trigger = $"w:{g.Corner}:{g.Wheel}";
        }
        else if (kind == "edgewheel")
        {
            trigger = $"e:{g.Edge}:{g.Wheel}";
        }
        else if (kind is "corner" or "hotcorner")
        {
            trigger = $"c:{g.Corner}";
        }
        else
        {
            trigger = $"x:{g.Corner}:{g.Edge}:{g.Wheel}";
        }

        return $"{app}|{kind}|{button}|{chord}|{trigger}";
    }

    /// <summary>在同一批手势里找与 candidate 重复的那条；excludeId 用于“编辑自己”。</summary>
    public static MouseGesture? Find(IEnumerable<MouseGesture> gestures, MouseGesture candidate, string? excludeId)
    {
        string signature = Signature(candidate);
        return gestures.FirstOrDefault(g =>
            !string.Equals(g.Id, excludeId, StringComparison.OrdinalIgnoreCase) &&
            string.Equals(Signature(g), signature, StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>
    /// 找形状相近的笔画手势（不是完全相同的方向串）。
    /// 用于保存时提醒“这条和已有手势很像，识别时可能互相抢”。
    /// </summary>
    public static (MouseGesture? Similar, double Score) FindSimilar(
        IEnumerable<MouseGesture> gestures, MouseGesture candidate, double threshold, string? excludeId)
    {
        if (candidate.Kind != "stroke" || !candidate.HasPath) return (null, 1);
        var path = GestureMath.Normalize(candidate.Points());
        MouseGesture? best = null;
        double bestScore = double.MaxValue;

        foreach (var g in gestures)
        {
            if (string.Equals(g.Id, excludeId, StringComparison.OrdinalIgnoreCase)) continue;
            if (g.Kind != "stroke" || !g.HasPath) continue;
            if (!string.Equals((g.AppPath ?? "").Trim(), (candidate.AppPath ?? "").Trim(), StringComparison.OrdinalIgnoreCase)) continue;
            if (!string.Equals((g.Button ?? "").Trim(), (candidate.Button ?? "").Trim(), StringComparison.OrdinalIgnoreCase)) continue;
            if (!string.Equals((g.Chord ?? "").Trim(), (candidate.Chord ?? "").Trim(), StringComparison.OrdinalIgnoreCase)) continue;

            double score = GestureMath.Distance(path, g.Points());
            if (score < bestScore)
            {
                bestScore = score;
                best = g;
            }
        }

        return bestScore <= threshold ? (best, bestScore) : (null, bestScore);
    }

    /// <summary>
    /// 清掉历史配置里的重复项，**保留最有用的那一条**（不再"谁排前面留谁"）。
    ///
    /// 判断"重复"要两层：**触发方式相同**（签名一致）**且形状也相同**。
    /// 只看签名会误删真手势：签名里的笔画部分用的是方向串，而"↓→"这种串
    /// 只记了先往下再往右，不记比例 —— 于是「关闭」（小拐角）和「休眠」
    /// （大 L 形）会撞成一个签名，被当成重复删掉一条，用户看到的就是
    /// "导入进来的手势少了一个"。形状差得开就都留着，交给识别引擎按距离分。
    ///
    /// **排序规则（本版改动）**：同一冲突组里
    ///   ① <see cref="MouseGesture.Enabled"/> 开着的那条留下 ——
    ///      **绝不能因为去重让一条手势"从能用变成不能用"**（见方法里的 ★ 安全阀）；
    ///   ② 两条启用状态相同时，<see cref="MouseGesture.UseCount"/> 大的留下 ——
    ///      那是用户真在用的那条；
    ///   ③ 次数也相同才退回"列表靠前"（旧行为，老配置里 UseCount 全是 0 时表现不变）。
    ///
    /// 为什么改成这样：旧实现只认"列表靠前"，等于**随机**。用户实际在用的往往是
    /// 被删掉的那条（导入顺序、补回内置手势的顺序都跟使用习惯无关），症状就是
    /// "我以前明明能用，现在按了没反应，而且手势列表里它没了"。
    ///
    /// 每删一条都写一行 <c>CoreLog.Info</c>（删了谁 / 留了谁 / 各自用过几次）：
    /// 这条路径以前是静默的，用户只能看到结果、看不到原因。
    ///
    /// 返回值 = 删掉的条数（调用方语义不变：&gt;0 表示"表被改过，需要保存"）。
    /// 幂等：同一份表连跑两次，第二次返回 0。
    /// </summary>
    public static int RemoveDuplicates(List<MouseGesture> gestures)
    {
        if (gestures == null || gestures.Count < 2) return 0;

        var kept = new List<MouseGesture>(gestures.Count);
        int removed = 0;
        foreach (var g in gestures)
        {
            if (g == null) continue;

            int twinAt = kept.FindIndex(k => SameTrigger(k, g) && SameShape(k, g));
            if (twinAt < 0)
            {
                kept.Add(g);
                continue;
            }

            var twin = kept[twinAt];

            /* ★ 安全阀（2026-12-04，BUG-03）：绝不因为去重让一条手势"从能用变成不能用"。
             *
             * 两条里一条开着一条关着时，被删的**必须**是关着的那条 —— 次数不能盖过
             * 启用状态。旧规则只看 UseCount，于是「开着但次数少」的那条会被「关着但
             * 次数多」的那条挤掉：用户看到的不是"少了一条"，而是"这条手势怎么按都没
             * 反应，而且列表里找不到了" —— 而日志里只有一行 Warn，不阻止。
             *
             * 其余两条规则保持不变（次数多的留；同级并列留先遇到的那条）。 */
            bool enabledDiffers = g.Enabled != twin.Enabled;
            bool keepG;
            if (enabledDiffers) keepG = g.Enabled;                 // 启用状态说了算
            else if (g.UseCount > twin.UseCount) keepG = true;     // 次数多的留
            else keepG = false;                                    // 同级并列：保留先遇到的那条

            if (keepG)
            {
                /* 后加的那条胜出 → 换它上场，把先前留下的那条删掉。
                 * 位置也换掉（保留下标）：同一组里后面再来的条目继续和"胜者"比。 */
                kept[twinAt] = g;
                removed++;
                LogRemoval(twin, g, enabledDiffers ? "它是开着的" : "它用得更多");
            }
            else
            {
                removed++;
                LogRemoval(g, twin, enabledDiffers
                    ? "它是开着的"
                    : (g.UseCount == twin.UseCount ? "次数相同，它排在前面" : "它用得更多"));
            }
        }

        if (removed == 0) return 0;
        gestures.Clear();
        gestures.AddRange(kept);
        return removed;
    }

    /// <summary>
    /// 记一条"删了谁 / 留了谁 / 各自用过几次"。
    ///
    /// 这条去重路径会在启动、导入、恢复、手势页保存后跑；
    /// 以前只写一行"只保留排在前面的"，用户看到手势消失时日志里查不出原因。
    /// 现在每一条被删的都能对上号，包括"为什么是它被删"。
    /// </summary>
    private static void LogRemoval(MouseGesture dropped, MouseGesture kept, string why)
    {
        CoreLog.Info($"[手势] 去重：删「{dropped.Title()}」（用过 {dropped.UseCount} 次）" +
                     $"，留「{kept.Title()}」（用过 {kept.UseCount} 次）" +
                     $" —— {TriggerText(kept)}，{why}");

        /* ★ 2026-12-04（BUG-03）：这一格以前只写日志、不改行为。
         * 现在安全阀已经保证「留下的那条一定是开着的」，所以这里只会在**两条都关着**
         * 的情况下命中 —— 那时不管留哪条都不会触发，提醒一句即可。 */
        if (!kept.Enabled && dropped.Enabled)
            CoreLog.Warn($"[手势] 去重：留下的「{kept.Title()}」当前是关闭状态，被删的「{dropped.Title()}」原本是开启的 —— 这一笔现在不会触发");
    }

    /// <summary>
    /// 作用域说成人话（日志 / 导入报告用）：全局 / 桌面 / 任务栏 / 分组名 / exe 文件名。
    /// 特殊目标以前会直接印出 `special:desktop`、分组会印 `group:6f1c…`，
    /// 那是内部标识，不该见人。
    /// </summary>
    /// <param name="appPath">手势的作用域（<see cref="MouseGesture.AppPath"/>）。</param>
    /// <param name="targets">
    /// 目标清单（<see cref="GestureOptions.Targets2"/>）；只有分组作用域用得上 —— 分组名存在
    /// <see cref="GestureTarget.Name"/> 里，光凭 `group:<guid>` 是猜不出来的。
    /// 传 null 也能用（印「分组」），日志里那些拿不到设置的路径就不会因为缺名字而报错。
    /// </param>
    public static string ScopeText(string? appPath, IEnumerable<GestureTarget>? targets = null)
    {
        string path = (appPath ?? "").Trim();
        if (path.Length == 0) return "全局";
        if (path.Equals(GestureTarget.DesktopId, StringComparison.OrdinalIgnoreCase)) return "桌面";
        if (path.Equals(GestureTarget.TaskbarId, StringComparison.OrdinalIgnoreCase)) return "任务栏";

        /* ★ v1.7.126：分组作用域（WG2 的 Groups 层）。
         * 以前这里落到最后一行，`Path.GetFileNameWithoutExtension("group:…")`
         * 会把内部标识原样印出来 —— 导入报告的作用域列就出现一列 "group:6f1c1d2e-…"。
         * 现在能查到分组名就印名字，查不到（或名字是空的）印「分组」。 */
        if (path.StartsWith("group:", StringComparison.OrdinalIgnoreCase))
        {
            string? name = targets?.FirstOrDefault(t =>
                t != null && string.Equals(t.Id, path, StringComparison.OrdinalIgnoreCase))?.Name;
            return string.IsNullOrWhiteSpace(name) ? "分组" : name.Trim();
        }

        return System.IO.Path.GetFileNameWithoutExtension(path);
    }

    /// <summary>
    /// 一个分组标识 → 本软件的 `group:` 作用域（v1.7.126）。
    ///
    /// 只做一件事，但很要紧：**同一个分组每次导入必须落到同一个 Id**。
    /// WG2 落盘的是 `Guid`，序列化出来可能是 `{6f1c…}`、`6f1c…`（连字符版）
    /// 或 `6f1c…`（无连字符版）。原样拼进作用域的话，同一次备份换个写法重导
    /// 就会多出一层"看着一样、其实不是一个"的分组，手势也跟着重复一倍。
    /// 所以能解析成 Guid 就统一成 `ToString("D")`（小写、带连字符），解析不了才用去空白原文。
    ///
    /// 返回空串 = 这个标识根本不成形（空 / 全空白），调用方应当整块跳过而不是造一个 `group:`。
    /// </summary>
    public static string GroupId(string? raw)
    {
        string text = (raw ?? "").Trim();
        if (text.Length == 0) return "";
        return Guid.TryParse(text, out Guid guid)
            ? "group:" + guid.ToString("D")
            : "group:" + text;
    }

    /// <summary>把触发方式说成人话（日志 / 提示用）：<c>[全局] 笔画 right ↓</c>。</summary>
    private static string TriggerText(MouseGesture g)
    {
        string where = ScopeText(g.AppPath);
        string trigger = (g.Kind ?? "stroke").Trim().ToLowerInvariant() switch
        {
            "stroke" => $"笔画 {g.Button}{(string.IsNullOrEmpty(g.Chord) ? "" : "+" + g.Chord)} {g.Pattern}",
            "corner" => $"角落 {g.Corner}",
            "hotcorner" => $"热角 {g.Corner}",
            "wheel" => $"滚轮 {g.Wheel}",
            "edgewheel" => $"贴边滚轮 {g.Edge}/{g.Wheel}",
            /* 零笔画触发（v1.7.120 起）：位置约束与第二颗键都可能带，缺一头就少写一头。 */
            "tap" => $"按键 {g.Button}"
                     + (string.IsNullOrEmpty(g.Chord) ? "" : "+" + g.Chord)
                     + (g.Corner != 0 ? $" @角{g.Corner}" : g.Edge != 0 ? $" @边{g.Edge}" : ""),
            _ => g.Kind ?? ""
        };
        return $"[{where}] {trigger}";
    }

    /// <summary>触发方式是否完全一样（作用目标 + 类型 + 起手键 + 组合键 + 笔画方向串）。</summary>
    public static bool SameTrigger(MouseGesture a, MouseGesture b) =>
        string.Equals(Signature(a), Signature(b), StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// 两条是不是同一笔画：都记过轨迹就比形状；有一条只有方向串，才退回按串相同算重复。
    /// </summary>
    private static bool SameShape(MouseGesture a, MouseGesture b)
    {
        if (!string.Equals(a.Kind ?? "", b.Kind ?? "", StringComparison.OrdinalIgnoreCase)) return false;
        if (!string.Equals(a.Kind, "stroke", StringComparison.OrdinalIgnoreCase)) return true;

        if (a.HasPath && b.HasPath)
        {
            /* 方向串一样，就只剩"形状差多少"这一道关。
             *
             * 门槛定在 2%（1000 空间），不是 0.2%：0.2% 曾放过「关闭」和「休眠」
             * 这一对（都是右键 ↓→，形状只差 0.0071），可手画的时候这点差别根本
             * 分不出来 —— 引擎按距离随便挑一条，用户画「关闭」结果触发了「休眠」。
             * 2% 以内算"手画不出来的差别"，直接按重复收掉；超过 2% 的两条
             * （比如一条直着一拐、和一条先往下再往右的 L 形）仍然各自保留。 */
            if (SamePoints(a, b)) return true;
            return GestureMath.Distance(a.Points(), b.Points()) <= 0.02;
        }
        return true;
    }

    /// <summary>两条手势存下来的点阵是否逐点一致。</summary>
    private static bool SamePoints(MouseGesture a, MouseGesture b)
    {
        if (a.Path.Count != b.Path.Count) return false;
        for (int i = 0; i < a.Path.Count; i++)
            if (a.Path[i] != b.Path[i]) return false;
        return true;
    }
}
