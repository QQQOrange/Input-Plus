using System;
using System.Collections.Generic;
using System.Linq;
using InputPlus.Core.Qbar;
using InputPlus.Core.Settings;

namespace InputPlus;

/// <summary>
/// 自检：收藏夹扩容（T05）—— 两级目录 / 图片与富文本落盘 / 手动排序。
///
/// <para>
/// 这一组盯的是"用户能看见、而且一定会碰"的五件事：
/// <list type="number">
///   <item><b>老数据不掉</b> —— 只有 <c>Group</c> 的条目录入之后一条都不能少；</item>
///   <item><b>Clone 不再吃字段</b> —— <c>QEntry.Clone</c> 漏拷 <c>Group</c>/<c>Enabled</c>
///         曾经让"取消一次设置"把分组和启停状态一起抹掉，这一条不许再犯；</item>
///   <item><b>没排过的目录顺序与今天一致</b> —— 手动排序是**加法**，不是换一套排序；</item>
///   <item><b>图片只存文件名</b> —— 数据目录搬家之后收藏还能用；同一张图只占一份；</item>
///   <item><b>文件被手删不崩</b> —— 缺内容的那一格显示"内容缺失"，不是抛异常、也不是整棵树消失。</item>
/// </list>
/// </para>
///
/// 全部离线：不建窗口、读写临时目录、不碰真实 settings.json。
/// </summary>
public static partial class SelfTest
{
    /// <summary>
    /// <c>QEntry.Clone()</c> 必须把每一个可写字段都带过去。
    ///
    /// 这条用例的存在理由：漏拷不是"少一个字段"这种局部问题 —— 它是**静默回退**。
    /// 备份恢复、跨机同步、设置页"取消"全都走 Clone，任何一个往返都会把漏掉的字段
    /// 抹回默认值，而用户那边的表现是"我明明分好组了，怎么又回去了"。
    /// </summary>
    private static void TestFavoriteEntryClone()
    {
        var source = new QEntry
        {
            Key = "work",
            Value = @"D:\项目",
            Comment = "项目目录",
            Group = "工作",
            Enabled = false,
            IconPath = @"D:\a.ico",
            EngineIcon = "bing",
            RunAsAdmin = true,
            Arguments = "-x",
            ShowInMiddleMenu = true,
            Source = "explorer",
            UseCount = 7,
            LastUsed = new DateTime(2026, 12, 11, 9, 30, 0, DateTimeKind.Local),
        };

        QEntry copy = source.Clone();

        CheckEqual("Clone：分组带过去", copy.Group, "工作");
        CheckEqual("Clone：启停状态带过去", copy.Enabled, false);
        CheckEqual("Clone：关键字带过去", copy.Key, "work");
        CheckEqual("Clone：内容带过去", copy.Value, @"D:\项目");
        CheckEqual("Clone：来源带过去", copy.Source, "explorer");
        CheckEqual("Clone：使用次数带过去", copy.UseCount, 7);
        Check("Clone：最近使用时间带过去", copy.LastUsed == source.LastUsed,
            copy.LastUsed?.ToString("O") ?? "(null)");

        copy.Group = "生活";
        copy.Enabled = true;
        CheckEqual("Clone：改副本不影响原件（分组）", source.Group, "工作");
        CheckEqual("Clone：改副本不影响原件（启停）", source.Enabled, false);
    }
}
