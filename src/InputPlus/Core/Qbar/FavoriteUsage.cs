using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using InputPlus.Core.Security;

namespace InputPlus.Core.Qbar;

/// <summary>
/// 收藏项的**使用热度**：让附加菜单里的收藏按"常用的在前"排，而不是死按添加顺序。
///
/// 为什么需要：
///   收藏是"越用越准"的功能。现在新收藏插到最前，三条之后就变成"最近加的在前"——
///   用户实际最常点的那个反而被挤到后面，每次都要多看一眼。这里给每条记一个分数：
///
///     score = 次数 × 10 + 最近使用加成（7 天内用过 +20，30 天内 +10）
///
///   次数是主项（用得多就是重要），时间只是"同等次数时更新鲜的优先"。
///   没有记录的条目 score = 0，保持它们在设置里的原始顺序（List.Sort 不稳定，
///   所以排序时把原始下标带进去做次要键）。
///
/// 存哪里：
///   单独一个 <c>favorites-usage.json</c>，**不进 settings.json**。
///   理由：这是"统计"不是"配置"——不该被备份/云同步带着走，也不该让设置文件再多长一截；
///   换机器后从零开始累计是合理的。
///
/// 性能：
///   只在菜单弹出时读一次（内存字典），点中一条时累加；
///   每 10 次变化才落盘一次，退出时由 <see cref="Flush"/> 补写。
/// </summary>
public static class FavoriteUsage
{
    private const int FlushEvery = 10;

    /// <summary>自检用：把落盘路径指到临时目录，别污染真实数据。</summary>
    internal static string? PathOverride { get; set; }

    private sealed class Stat
    {
        public int Count { get; set; }
        public long LastTicks { get; set; }
    }

    private static readonly object Gate = new();
    private static readonly Dictionary<string, Stat> Map = new(StringComparer.OrdinalIgnoreCase);
    private static bool _loaded;
    private static int _dirty;

    private static string FilePath
    {
        get
        {
            string dir = PathOverride ?? AppPaths.DataDir;
            return Path.Combine(dir, "favorites-usage.json");
        }
    }

    /// <summary>记一次"用户点了这一条"。<paramref name="target"/> 就是条目的 Value（路径/网址）。</summary>
    public static void Record(string? target)
    {
        string key = Normalize(target);
        if (key.Length == 0) return;

        lock (Gate)
        {
            EnsureLoaded();
            if (!Map.TryGetValue(key, out Stat? stat))
            {
                stat = new Stat();
                Map[key] = stat;
            }
            stat.Count++;
            stat.LastTicks = DateTime.UtcNow.Ticks;

            if (++_dirty >= FlushEvery) SaveLocked();
        }
    }

    /// <summary>热度分。没记录过 = 0；分数只用于排序，不对外展示。</summary>
    public static int Score(string? target)
    {
        string key = Normalize(target);
        if (key.Length == 0) return 0;

        lock (Gate)
        {
            EnsureLoaded();
            if (!Map.TryGetValue(key, out Stat? stat)) return 0;

            int score = stat.Count * 10;
            double days = stat.LastTicks <= 0
                ? double.MaxValue
                : (DateTime.UtcNow - new DateTime(stat.LastTicks, DateTimeKind.Utc)).TotalDays;
            if (days <= 7) score += 20;
            else if (days <= 30) score += 10;
            return score;
        }
    }

    /// <summary>
    /// 按热度稳定排序：分数高的在前，同分保持调用方给的原始顺序。
    ///
    /// 为什么要"稳定"：收藏是用户自己排过的，同分时不能因为排序算法把顺序打乱 ——
    /// 那会让菜单看起来"每次都不一样"。
    /// </summary>
    public static List<T> OrderByHeat<T>(IEnumerable<T> items, Func<T, string?> targetOf)
    {
        var list = items.ToList();
        if (list.Count <= 1) return list;

        /* 先取分数（一次锁），再排序：排序比较器里不要反复进锁。 */
        var scored = new List<(T Item, int Score, int Index)>(list.Count);
        for (int i = 0; i < list.Count; i++) scored.Add((list[i], Score(targetOf(list[i])), i));

        scored.Sort((a, b) =>
        {
            int byScore = b.Score.CompareTo(a.Score);
            return byScore != 0 ? byScore : a.Index.CompareTo(b.Index);
        });

        return scored.Select(x => x.Item).ToList();
    }

    /// <summary>把内存里的计数落盘（退出/切换设置时调）。</summary>
    public static void Flush()
    {
        lock (Gate)
        {
            if (_dirty == 0) return;
            SaveLocked();
        }
    }

    private static void SaveLocked()
    {
        try
        {
            /* 只留最近用过的 200 条：收藏本身不会超过这个量级，
             * 超出说明用户删过条目，旧记录留着只是垃圾。 */
            var trimmed = Map.OrderByDescending(kv => kv.Value.LastTicks).Take(200)
                             .ToDictionary(kv => kv.Key, kv => kv.Value);
            string json = JsonSerializer.Serialize(trimmed);
            SecureFile.WriteAllText(FilePath, json);
            _dirty = 0;
        }
        catch (Exception ex)
        {
            CoreLog.Swallow(ex, "收藏热度落盘");
        }
    }

    private static void EnsureLoaded()
    {
        if (_loaded) return;
        _loaded = true;

        try
        {
            if (!File.Exists(FilePath)) return;
            string json = SecureFile.ReadAllText(FilePath);
            var data = JsonSerializer.Deserialize<Dictionary<string, Stat>>(json);
            if (data == null) return;
            foreach (var kv in data)
            {
                if (string.IsNullOrWhiteSpace(kv.Key) || kv.Value == null) continue;
                Map[Normalize(kv.Key)] = kv.Value;
            }
        }
        catch (Exception ex)
        {
            /* 统计文件坏了不影响功能：从空开始。 */
            CoreLog.Swallow(ex, "读取收藏热度");
        }
    }

    /// <summary>统一 key 形态：去空白、去引号、路径大小写不敏感。</summary>
    private static string Normalize(string? target)
        => (target ?? "").Trim().Trim('"');
}
