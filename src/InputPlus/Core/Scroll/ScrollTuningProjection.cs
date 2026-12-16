using System;
using System.Collections.Generic;
using InputPlus.Core.Settings;
using InputPlus.Wheelflow;

namespace InputPlus.Core.Scroll;

/// <summary>
/// 持久化形状（<see cref="ScrollOptions"/> / <see cref="ScrollAppRule"/>）到引擎参数
/// （<see cref="WheelTuning"/> / <see cref="WheelRule"/>）的**唯一**投影点。
///
/// 为什么保留老对象、只做一次单向投影：
///   ① 改 JSON 键名等于把老备份整块丢掉 —— <c>ExportImport</c> 按
///      <c>nameof(AppSettings.Scroll)</c> 整块替换这份配置；
///   ② <c>SettingsStore</c> 里那组夹取（步长 10..1000、动画 40..2000…）是老用户
///      既有值域的兜底，换成新对象等于把它重写一遍；
///   ③ 新旧默认值相反（<see cref="ScrollOptions.Enabled"/> 出厂 false，
///      <see cref="WheelTuning.Enabled"/> 默认 true）。只要**永远从旧对象读、并且显式传 Enabled**，
///      这个反转就自动消失 —— 所以下面那一行 <c>Enabled = o.Enabled</c> 绝不能省。
///
/// 精度损失只有一处：旧的 3 个 double（步长 / 动画时长 / 加速间隔）在这里四舍五入成 int，
/// 差 ≤0.5px / 0.5ms，人不可感（登记为 Wave G 把持久化字段本身改 int）。
/// </summary>
public static class ScrollTuningProjection
{
    /// <summary>全局参数 → 引擎参数。缺省（null）按出厂值处理，并全部显式传入。</summary>
    public static WheelTuning ToTuning(ScrollOptions? options)
    {
        ScrollOptions o = options ?? new ScrollOptions();
        return new WheelTuning
        {
            /* ★ 显式直传、永不省略：WheelTuning.Enabled 默认 true，省略会把"出厂是关的"
             * 变成"升级后突然开始接管滚轮"。这一行就是升级安全的那条断言。 */
            Enabled = o.Enabled,
            StepSize = RoundInt(o.StepSize, 120),
            AnimationTimeMs = RoundInt(o.AnimationTime, 360),
            PulseScale = o.PulseScale,
            Acceleration = o.Acceleration,
            AccelerationDeltaMs = RoundInt(o.AccelerationDelta, 70),
            AccelerationMax = RoundInt(o.AccelerationMax, 7),
            Horizontal = o.Horizontal,
            HorizontalShift = o.HorizontalShift,
            Reverse = o.Reverse,
            IgnoreTouchpad = o.IgnoreTouchpad,
        }.Normalize();
    }

    /// <summary>
    /// 单条程序例外 → 一条引擎规则。两条语义映射：
    ///   · <c>Enabled == false</c> → 原样写 false（引擎报 <see cref="WheelReject.DisabledForApplication"/>）；
    ///   · <c>Enabled == true</c> → 写 <c>null</c>（继承全局）—— 旧实现是"全局开关先判，
    ///     关着就直接放行"，规则不能被当成"把这个程序的平滑单独打开"的开关。
    /// 可空的两项覆盖（步长 / 动画时长）按 <c>Round</c> 投影，其余保持 null（继承全局）。
    /// </summary>
    public static WheelRule? ToRule(ScrollAppRule? rule)
    {
        if (rule is null) return null;
        string pattern = (rule.AppPath ?? string.Empty).Trim();
        if (pattern.Length == 0) return null;
        return new WheelRule
        {
            Pattern = pattern,
            Enabled = rule.Enabled ? null : false,
            StepSize = OptionalInt(rule.StepSize),
            AnimationTimeMs = OptionalInt(rule.AnimationTime),
        };
    }

    /// <summary>
    /// 例外表 → 路由表（<see cref="ScrollAppRuleTable"/>）。**每条例外只投影成 1 条规则**，
    /// 顺序即优先级；同族 / WPS 套件的展开与匹配全部在表的 <see cref="WheelRoutingTable.Match"/>
    /// 里完成（Wave G 还原为老语义：规则带路径只认那一条全路径、裸名按主干、≥3 字母前缀同族、
    /// WPS 套件同 <c>\office6\</c> 根互认、列表顺序第一命中；决策见 <c>docs/GATE.md §8.1</c>）。
    /// 空表/空规则构造出的是"永不命中"的表。
    /// </summary>
    public static WheelRoutingTable BuildTable(List<ScrollAppRule>? rules)
    {
        if (rules is null || rules.Count == 0) return new ScrollAppRuleTable(Array.Empty<WheelRule>());

        var projected = new List<WheelRule>(rules.Count);
        for (int i = 0; i < rules.Count; i++)
        {
            WheelRule? rule = ToRule(rules[i]);
            if (rule is not null) projected.Add(rule);
        }
        return new ScrollAppRuleTable(projected);
    }

    /// <summary>double → int 的投影：四舍五入（远离零），NaN/无穷给缺省值。</summary>
    private static int RoundInt(double value, int fallback)
    {
        if (double.IsNaN(value) || double.IsInfinity(value)) return fallback;
        double rounded = Math.Round(value, MidpointRounding.AwayFromZero);
        if (rounded <= int.MinValue) return int.MinValue;
        if (rounded >= int.MaxValue) return int.MaxValue;
        return (int)rounded;
    }

    /// <summary>可空覆盖项：null / NaN 保持 null（继承全局），否则四舍五入成 int。</summary>
    private static int? OptionalInt(double? value)
    {
        if (value is not { } v) return null;
        if (double.IsNaN(v) || double.IsInfinity(v)) return null;
        return RoundInt(v, 0);
    }
}
