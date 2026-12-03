using System;
using System.Collections.Generic;

namespace InputPlus.Core.Caching;

/// <summary>
/// 定长 LRU 缓存（最久未用先淘汰）。
///
/// 为什么不用 <c>Dictionary + 到顶就 Clear()</c>：
///   旧实现是"数量超过上限就整表清空"。它有两个毛病：
///     1. 清空的那一帧之后，界面上所有图标同时变成"未命中"，
///        要重新解码/重新问 Shell —— 用户看到的是"用着用着卡一下、图标闪一下"；
///     2. 峰值永远压不住：清空前的那一瞬间，表里还是 256 张全尺寸位图。
///   LRU 只淘汰"确实最久没被用过"的那一张，容量是硬上限，且不会造成整屏重解码。
///
/// 线程模型：
///   本类**不带锁**——所有调用方都必须在自己已有的锁里用它
///   （<c>IconCache</c> 用的是 <c>Gate</c>）。这样做的原因是热点路径
///   （每次绘制查图标）不该再付一次锁的开销；也避免"两层锁 + 回调"带来的死锁面。
///
/// 复杂度：查/插/删都是 O(1)（Dictionary 定位节点 + 双向链表调顺序）。
/// </summary>
/// <typeparam name="TKey">键。调用方给的比较器决定大小写/规范化规则。</typeparam>
/// <typeparam name="TValue">值。允许为 null（图标"查过但没有"也要记住，避免反复重试）。</typeparam>
public sealed class LruCache<TKey, TValue> where TKey : notnull
{
    /// <summary>链表节点里存的就是这一对键值，省掉按 key 回查字典。</summary>
    private sealed class Entry
    {
        public TKey Key = default!;
        public TValue Value = default!;
    }

    private readonly int _capacity;
    private readonly Dictionary<TKey, LinkedListNode<Entry>> _map;
    /// <summary>头部 = 最近用过，尾部 = 最久没用（淘汰从这里取）。</summary>
    private readonly LinkedList<Entry> _order = new();

    /// <param name="capacity">上限，必须 ≥ 1。</param>
    /// <param name="comparer">键比较器；传 <c>StringComparer.OrdinalIgnoreCase</c> 可做大小写不敏感。</param>
    public LruCache(int capacity, IEqualityComparer<TKey>? comparer = null)
    {
        if (capacity < 1) throw new ArgumentOutOfRangeException(nameof(capacity), "容量至少为 1");
        _capacity = capacity;
        _map = new Dictionary<TKey, LinkedListNode<Entry>>(capacity, comparer);
    }

    /// <summary>当前条目数（≤ 容量）。</summary>
    public int Count => _map.Count;

    /// <summary>容量上限。</summary>
    public int Capacity => _capacity;

    /// <summary>
    /// 查一次；命中时把该条目提到"最近使用"。
    ///
    /// 注意：即使值是 null，命中也算命中（用于缓存"确实没有图标"这个结论）。
    /// </summary>
    public bool TryGet(TKey key, out TValue value)
    {
        if (_map.TryGetValue(key, out LinkedListNode<Entry>? node))
        {
            if (!ReferenceEquals(_order.First, node))
            {
                _order.Remove(node);
                _order.AddFirst(node);
            }
            value = node.Value.Value;
            return true;
        }
        value = default!;
        return false;
    }

    /// <summary>写入（已存在则更新并提到最前）；超出容量时淘汰最久未用的那一条。</summary>
    public void Set(TKey key, TValue value)
    {
        if (_map.TryGetValue(key, out LinkedListNode<Entry>? node))
        {
            node.Value.Value = value;
            _order.Remove(node);
            _order.AddFirst(node);
            return;
        }

        var entry = new Entry { Key = key, Value = value };
        LinkedListNode<Entry> added = _order.AddFirst(entry);
        _map[key] = added;

        while (_map.Count > _capacity && _order.Last is { } last)
        {
            _order.RemoveLast();
            _map.Remove(last.Value.Key);
        }
    }

    /// <summary>清空（"重建图标缓存"用）。</summary>
    public void Clear()
    {
        _map.Clear();
        _order.Clear();
    }

    /// <summary>
    /// 当前键的排列（最近使用 → 最久未用）。**只给自检用**：
    /// 生产代码不需要知道顺序，暴露它只是为了能把"淘汰顺序"写成断言。
    /// </summary>
    public IReadOnlyList<TKey> KeysForTest()
    {
        var keys = new List<TKey>(_order.Count);
        foreach (Entry entry in _order) keys.Add(entry.Key);
        return keys;
    }
}
