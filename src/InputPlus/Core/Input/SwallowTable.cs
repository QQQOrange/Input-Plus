using System;
using System.Collections.Generic;

namespace InputPlus.Core.Input;

/// <summary>
/// 吞键表（vk → 16 位修饰键掩码）的**唯一一份状态**。
///
/// 为什么要有这个类：这张表在系统里其实有三份 ——
///   ① `HotkeyEngine` 按"绑定 / 层"算出来的**想要的那一份**；
///   ② `NativeHook.LastMask[256]`：上一次真正推下去的**差分缓存**；
///   ③ iphook 里的 `SWALLOW_MODS[64]`：真正决定吞不吞的那一份。
///
/// 三份各自都对，错的是**它们之间没有对账**：差分缓存一旦与真实状态脱节
/// （漏写、写失败但缓存已更新、`iphook_swallow_clear` 之后缓存没清），
/// 下一次全量推表就会把那个 vk 当"已对齐"跳过 —— 结果是
/// **某个键永远不再被吞**，而界面、日志、自检全都正常。
/// 这类缺陷的现场描述通常是"层里这个键有时候能用有时候不能用"，
/// 查起来只能靠人肉比对三份状态。
///
/// 所以这里把 ① 和 ② 收进一个对象，只留 iphook 那一份在外面，并且把
/// "该写哪几个 vk"变成一个**纯函数**（<see cref="PendingWrites"/>）——
/// 自检可以直接喂一组想要的值，断言"第一次推 N 条、第二次推 0 条"、
/// "清表之后 256 个全要重写"。这三条正是上面那种脱节的三个入口。
///
/// ⚠ 本类**不发任何系统调用**：只算账。真正的写入在
/// <see cref="NativeHook"/>（`iphook_swallow_set_mods`）。
/// 这么分是为了让"算账"能在自检里跑（原生库在自检进程里通常没启动）。
/// </summary>
internal sealed class SwallowTable
{
    /// <summary>vk 的取值范围：低级键盘钩子只有 8 位虚拟键码。</summary>
    internal const int VkCount = 256;

    /// <summary>掩码的有效位数（bit1=Ctrl bit2=Shift bit4=Alt bit8=Win）。</summary>
    internal const int MaskBits = 0xFFFF;

    /// <summary>想要的那一份：每个 vk 应该被吞成什么样（0 = 不吞）。</summary>
    private readonly int[] _wanted = new int[VkCount];

    /// <summary>已经推下去的那一份（差分缓存）。0 也可能是"真的推了 0"。</summary>
    private readonly int[] _pushed = new int[VkCount];

    /// <summary>
    /// 总闸。注意它**不是**"表里有没有东西"：层内切子层时表不变、只关总闸，
    /// 所以这个状态必须单独记（见 <see cref="NativeHook.SetSwallowEnabled"/>）。
    /// </summary>
    internal bool Enabled { get; private set; }

    /// <summary>想要这个 vk 被吞成什么掩码（0 = 不吞）。</summary>
    internal int WantedMaskOf(int vk) => vk is >= 0 and < VkCount ? _wanted[vk] : 0;

    /// <summary>上一次真正推下去的掩码（0 可能表示"推过 0"，也可能表示"没推过"）。</summary>
    internal int PushedMaskOf(int vk) => vk is >= 0 and < VkCount ? _pushed[vk] : 0;

    /// <summary>改一个 vk 的期望值（不推下去，只是算账）。</summary>
    internal void Want(int vk, int mask)
    {
        if (vk is < 0 or >= VkCount) return;
        _wanted[vk] = mask & MaskBits;
    }

    /// <summary>
    /// 用一张"vk → 掩码"表整体替换期望值：**不在表里的 vk 一律清零**。
    ///
    /// 必须清零而不是"只覆盖出现的键"：退层之后上一层的键要恢复成"不吞"，
    /// 漏掉这一步就是"退出层了快捷键还没了"。
    /// </summary>
    internal void WantAll(IReadOnlyDictionary<int, int>? vkMasks)
    {
        for (int vk = 0; vk < VkCount; vk++)
        {
            int want = 0;
            if (vkMasks != null && vkMasks.TryGetValue(vk, out int m)) want = m & MaskBits;
            _wanted[vk] = want;
        }
    }

    /// <summary>
    /// 当前**需要写下去**的 (vk, 掩码)：期望值与已推值不同的那些。
    ///
    /// 纯函数（不依赖时间、不依赖原生库），自检逐格钉住。返回的列表按 vk 升序，
    /// 调用方可以边写边 <see cref="MarkPushed"/>。
    /// </summary>
    internal List<(int Vk, int Mask)> PendingWrites()
    {
        var list = new List<(int Vk, int Mask)>();
        for (int vk = 0; vk < VkCount; vk++)
        {
            if (_wanted[vk] == _pushed[vk]) continue;
            list.Add((vk, _wanted[vk]));
        }
        return list;
    }

    /// <summary>记下"这个 vk 已经按这个掩码推下去了"。写完一个调一次。</summary>
    internal void MarkPushed(int vk, int mask)
    {
        if (vk is < 0 or >= VkCount) return;
        _pushed[vk] = mask & MaskBits;
    }

    /// <summary>
    /// 认账全丢：缓存清零，下次全量推表会把 256 个 vk 全部重写一遍。
    ///
    /// 用在两处：① `iphook_swallow_clear()` 之后（原生表真空了，缓存不能还留着）；
    /// ② 推表抛异常时 fail-open（宁可少吞一个键，也不能让键盘卡住）。
    /// 不清的话，原生表空了而缓存还写着"已对齐"—— 那是**最坏**的一种脱节：
    /// 界面显示层已生效，一个键都不吞。
    /// </summary>
    internal void ResetPushed()
    {
        Array.Clear(_pushed);
        Enabled = false;
    }

    /// <summary>只改总闸（不动表内容）。</summary>
    internal void SetEnabled(bool enable) => Enabled = enable;

    /// <summary>
    /// 诊断用：缓存与期望值不一致的 vk 个数。
    ///
    /// 正常应当恒为 0（每次推表都会把差量写完）。长期 &gt; 0 说明写入一直在失败，
    /// 而 `<see cref="ResetPushed"/>` 没有把缓存清掉 —— 把它挂到钩子自检的
    /// 输出里就能一眼看出"表没推下去"。
    /// </summary>
    internal int DriftCount => PendingWrites().Count;
}
