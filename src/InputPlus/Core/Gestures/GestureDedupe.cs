using System;
using System.Collections.Generic;
using InputPlus.Core.Settings;

namespace InputPlus.Core.Gestures;

/// <summary>
/// 「重复手势合并」的调度器：把 <see cref="GestureIdentity.RemoveDuplicates"/> 挂到
/// **每一条会改变手势表的路径**上，而不是只在启动时跑一次。
///
/// 为什么需要这一层：
/// <list type="bullet">
///   <item>以前唯一的调用链是 <c>GestureService.Attach()</c> → <c>InitializeDefaults()</c>
///         （<c>ApplicationIdle</c>，启动一次）→ <c>GestureDefaults.Ensure()</c>；
///         导入 / 恢复备份 / 同步 / 手势页保存**都不跑**。</item>
///   <item>于是"一次运行里后加进来的重复项"会一直留到下次完整重启：这期间用户
///         画那条手势永远只命中列表靠前的那条，症状是"我画的是 A，它给我 B"或者
///         "我那条手势怎么按都没反应"。</item>
///   <item>现场实测：右键 <c>↓</c> 一簇四条（粘贴 / 粘贴并 Enter / 系统设置 / 刷新）
///         几乎同形，只有排第一的能响；右键 <c>←</c> 里「后退」与「backspace」冲突，
///         「后退」永不触发（证据见 <c>docs/analysis-gesture-2026-12-03.md</c> B.2）。</item>
/// </list>
///
/// 调用约定：
/// <list type="bullet">
///   <item><see cref="Merge"/> 只改内存里的 <c>settings.Gestures</c>，**不写盘**。
///         调用方负责保存（走既有的 <c>SettingsStore</c> 保存路径 —— 它每次保存都会
///         先把上一代主文件轮换成 <c>settings.json.bak</c>，所以合并前的状态天然有备份，
///         不需要另造一套）。</item>
///   <item><see cref="Merge"/> 幂等：同一份表连跑两次，第二次返回 0。</item>
///   <item><c>oncePerSnapshot</c>（默认开）额外加一道"同一份数据只跑一次"的闸门：
///         手势页每保存一次都会调它，但表没变（指纹相同）就直接返回 0，
///         不会在日志里刷出成串的"没有重复手势"，也不会重复弹提示。</item>
/// </list>
public static class GestureDedupe
{
    /// <summary>上一次跑过的那份手势表的指纹（0 = 还没跑过）。</summary>
    private static long _lastFingerprint;

    /// <summary>
    /// 合并重复手势（同签名 + 形状 ≤2%），保留 <see cref="MouseGesture.UseCount"/> 最大的那条。
    /// </summary>
    /// <param name="settings">整份设置（只改 <c>Gestures</c>）。</param>
    /// <param name="reason">日志里标明这一遍是谁触发的（"启动" / "导入" / "手势页保存"…）。</param>
    /// <param name="oncePerSnapshot">
    /// true = 同一份手势表只跑一次（按指纹判断）；false = 每次都算一遍。
    /// 导入这种"命令行跑完就退出"的场景用 false 也无所谓，结果一样。
    /// </param>
    /// <returns>删掉的条数。0 = 没有重复项（或这份表刚跑过）。</returns>
    public static int Merge(AppSettings? settings, string reason, bool oncePerSnapshot = true)
    {
        if (settings?.Gestures == null) return 0;

        long fingerprint = Fingerprint(settings.Gestures);
        if (oncePerSnapshot && _lastFingerprint != 0 && fingerprint == _lastFingerprint)
            return 0;                                   // 同一份数据，这一遍不必再算

        int merged = GestureIdentity.RemoveDuplicates(settings.Gestures);

        /* 合并之后记的是**合并后**的指纹：下一次拿着同一份（已收敛的）表再来，
         * 直接命中闸门返回 0，不会重复扫、重复写日志。 */
        _lastFingerprint = merged > 0 ? Fingerprint(settings.Gestures) : fingerprint;

        if (merged > 0)
            CoreLog.Info($"[手势] {reason}：合并 {merged} 条重复手势（同签名 + 形状 ≤2%，保留使用次数最多的那条）");

        return merged;
    }

    /// <summary>
    /// 忘记"跑过的指纹"：只在自检里用（自检会连续构造多份表，需要每次真跑）。
    /// 产品代码不该调它 —— 那样"同进程只跑一次"的闸门就失效了。
    /// </summary>
    public static void ForgetForTests() => _lastFingerprint = 0;

    /// <summary>
    /// 手势表的指纹：表一变（增删、改形状、改触发方式、次数变化）指纹就变。
    ///
    /// 只是用来判"这份数据和上次是不是同一份"，不需要抗碰撞 —— 用 FNV-1a 走一遍即可。
    /// 特意把 <see cref="MouseGesture.UseCount"/> 也算进去：次数变化会影响"留谁"，
    /// 所以它变了就该重新算一遍。
    /// </summary>
    private static long Fingerprint(List<MouseGesture> gestures)
    {
        unchecked
        {
            ulong hash = FnvOffset;
            int count = 0;

            foreach (var g in gestures)
            {
                if (g == null) continue;
                count++;
                hash = Mix(hash, g.Id);
                hash = Mix(hash, g.Kind);
                hash = Mix(hash, g.Button);
                hash = Mix(hash, g.Chord);
                hash = Mix(hash, g.AppPath);
                hash = Mix(hash, g.Pattern);
                hash = Mix(hash, g.Corner.ToString());
                hash = Mix(hash, g.Edge.ToString());
                hash = Mix(hash, g.Wheel.ToString());
                hash = Mix(hash, g.UseCount.ToString());

                /* 轨迹点阵要逐点混进去：只算个数的话，"改了形状但点数没变"就不会让指纹变，
                 * 那一遍会被闸门跳过。点数不多（一般 4~256 个整数），代价可以忽略。 */
                hash = Mix(hash, g.Path.Count.ToString());
                foreach (int v in g.Path) hash = (hash ^ (uint)v) * FnvPrime;

                /* 多步手势的步骤也是它的身份（Kind/Key/方向），一并混进去。 */
                if (g.Steps is { Count: > 0 })
                {
                    hash = Mix(hash, g.Steps.Count.ToString());
                    foreach (var step in g.Steps)
                    {
                        hash = Mix(hash, step.Kind);
                        hash = Mix(hash, step.Key);
                        hash = Mix(hash, step.Wheel.ToString());
                        hash = Mix(hash, step.Corner.ToString());
                        hash = Mix(hash, step.Edge.ToString());
                        hash = Mix(hash, step.Path.Count.ToString());
                    }
                }
            }

            hash = Mix(hash, count.ToString());
            /* 0 留给"还没跑过"这个哨兵值。 */
            return hash == 0 ? 1 : (long)hash;
        }
    }

    /// <summary>FNV-1a 的初始值。</summary>
    private const ulong FnvOffset = 14695981039346656037UL;

    /// <summary>FNV-1a 的乘数。</summary>
    private const ulong FnvPrime = 1099511628211UL;

    /// <summary>把一段文本按 FNV-1a 混进哈希（null 当成空串；结尾补一个分隔符防止拼接歧义）。</summary>
    private static ulong Mix(ulong hash, string? text)
    {
        unchecked
        {
            if (string.IsNullOrEmpty(text)) return (hash ^ 0x1F) * FnvPrime;
            foreach (char c in text!)
                hash = (hash ^ c) * FnvPrime;
            return (hash ^ 0x7C) * FnvPrime;
        }
    }
}
