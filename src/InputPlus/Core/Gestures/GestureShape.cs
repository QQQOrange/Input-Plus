using System;
using System.Collections.Generic;
using InputPlus.Gestures;

namespace InputPlus.Core.Gestures;

/// <summary>
/// 手势"起手约束"：屏幕边或角（<see cref="None"/> = 不限）。
/// 编号与手势数据里的 <c>StartCorner</c>(1..4) / <c>StartEdge</c>(1..4) 一一对应。
/// </summary>
public enum GestureAnchor
{
    None = 0,
    TopEdge = 1,
    RightEdge = 2,
    BottomEdge = 3,
    LeftEdge = 4,
    LeftTop = 5,
    RightTop = 6,
    LeftBottom = 7,
    RightBottom = 8,
}

/// <summary>
/// 一笔（模板或手绘）的形状：<see cref="ResampledStroke"/> 的等弧长重采样笔画 +
/// 源折点数（诊断用）。距离由 <see cref="DtwMatcher"/> 计算（同一套三通道 DTW）。
/// </summary>
public sealed class GestureShape
{
    [ThreadStatic] private static DtwMatcher? _matcher;

    private static DtwMatcher Matcher =>
        _matcher ??= new DtwMatcher(Array.Empty<GestureTemplate>(), AlignTuning.Default);

    internal GestureShape(ResampledStroke stroke, int sourcePoints)
    {
        Stroke = stroke;
        SourcePoints = sourcePoints;
    }

    public ResampledStroke Stroke { get; }

    /// <summary>建这一笔用的源折点数（RDP/合并之前）。</summary>
    public int SourcePoints { get; }

    /// <summary>采样点数（固定 64）。</summary>
    public int SampleCount => Stroke.Count;

    /// <summary>两条形状的距离；不可比（空、点数不齐）返回 +∞。</summary>
    public double DistanceTo(GestureShape? other)
    {
        if (other == null) return double.PositiveInfinity;
        if (Stroke.Count != other.Stroke.Count || Stroke.Count == 0) return double.PositiveInfinity;
        double d = Matcher.Distance(Stroke, other.Stroke);
        return double.IsNaN(d) ? double.PositiveInfinity : d;
    }
}
