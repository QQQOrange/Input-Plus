using System;
using System.Collections.Generic;

namespace InputPlus.Core.Qa;

/// <summary>
/// 框选之后到底要做什么。
///
/// 以前这个"用途"是**隐含**的：<c>QaActionHost.RunOcr</c> 里框完就去识别，
/// <c>RunImgSearch</c> 里框完就去搜图 —— 用途写在调用点的名字里。
/// 有了"框完停下来换用途"之后，同一个框可能走五条不同的路，
/// 所以必须把"要做什么"变成**跟着结果一起传出去的一个值**。
/// </summary>
public enum RegionAction
{
    /// <summary>识别：框选 → OCR → 结果窗。</summary>
    Ocr,

    /// <summary>翻译：框选 → OCR → 翻译窗（省掉"复制 → 开翻译 → 粘贴"）。</summary>
    Translate,

    /// <summary>识图：框选 → 以图搜图 → 浏览器。</summary>
    ImgSearch,

    /// <summary>复制图片：把框出来的那块 PNG 放进剪贴板（**唯一不需要内核的动作**）。</summary>
    CopyImage,
}

/// <summary>
/// <see cref="RegionAction"/> 的元数据：动作条上的顺序、人话名字、可持久化的 id。
///
/// 三者放一份的理由：动作条按顺序画、日志写名字、设里存 id ——
/// 分成三处之后，加一个动作就要记得改三个地方，漏一个的症状是
/// "动作条上有、日志里没有"这种不会报错但很难查的东西。
/// </summary>
public static class RegionActions
{
    /// <summary>动作条上的顺序 = Quick Achieve 的顺序（识别 / 翻译 / 识图 / 复制图片）。</summary>
    public static readonly IReadOnlyList<RegionAction> All = new[]
    {
        RegionAction.Ocr,
        RegionAction.Translate,
        RegionAction.ImgSearch,
        RegionAction.CopyImage,
    };

    /// <summary>动作条按钮、日志、提示共用的中文名。改文案只改这里。</summary>
    public static string Describe(RegionAction action) => action switch
    {
        RegionAction.Ocr => "识别",
        RegionAction.Translate => "翻译",
        RegionAction.ImgSearch => "识图",
        RegionAction.CopyImage => "复制图片",
        _ => "识别",
    };

    /// <summary>持久化用的 id（与横条目录里的 <c>ocr</c> / <c>translate</c> / <c>imgsearch</c> 同名）。</summary>
    public static string Id(RegionAction action) => action switch
    {
        RegionAction.Ocr => "ocr",
        RegionAction.Translate => "translate",
        RegionAction.ImgSearch => "imgsearch",
        RegionAction.CopyImage => "copy",
        _ => "ocr",
    };

    /// <summary>
    /// id → 动作。认不出来返回 null（配置被手改坏时不要抛，退回调用点的预设动作）。
    /// </summary>
    public static RegionAction? Parse(string? id)
    {
        if (string.IsNullOrWhiteSpace(id)) return null;
        string s = id.Trim();
        foreach (RegionAction a in All)
        {
            if (string.Equals(Id(a), s, StringComparison.OrdinalIgnoreCase)) return a;
        }
        return null;
    }

    /// <summary>这个动作要不要 ipqa 内核（只有"复制图片"不需要）。</summary>
    public static bool NeedsKernel(RegionAction action) => action != RegionAction.CopyImage;
}
