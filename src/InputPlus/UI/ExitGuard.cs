using System;
using System.Collections.Generic;
using InputPlus.Core;
using InputPlus.Core.Qbar;
using InputPlus.Core.Qbar.Content;
using InputPlus.UI.Windows;

namespace InputPlus.UI;

/// <summary>
/// 退出前的最后一道确认：**正在重建索引时**，退出会掐掉这一轮（文件索引要重扫、
/// 正文索引要重抽），所以必须先问一句。
///
/// ## 判据为什么只用 Building，绝不用 Ready
///
/// <c>Ready</c> 只是"索引里有文档"这个**缓存事实**，不是"这一轮建完了"。
/// 重建期间任何一次打开/统计都会把它重新置 1 —— 于是"点了重建，几百毫秒后就提示已就绪"。
/// 这个坑在 <c>QbarSettingsView.OnRebuildIndex</c> 上踩过一次（v1.7.13，靠
/// <c>QbarIndex.IsRebuildDone</c> 的 generation 对账才修好）。
/// 这里不需要那么精细：只问"现在有没有线程在干活"，<c>Building</c> 就是那个事实。
///
/// ## 零打扰
///
/// 两个索引都不在建的时候**一次弹窗都不弹** —— 正常退出是每天都要做的事，
/// 多一次点击都是净损失。
/// </summary>
internal static class ExitGuard
{
    /// <summary>
    /// 索引正在重建时弹一个确认框：返回 true 表示"可以退出"，false 表示"继续重建"。
    /// </summary>
    internal static bool ConfirmExitWhileIndexing()
    {
        try
        {
            bool fileBuilding = QbarIndex.Building;
            bool contentBuilding = ContentIndex.Building;

            // 都不在建：直接放行，不弹任何东西
            if (!fileBuilding && !contentBuilding) return true;

            var body = new List<string>();
            if (fileBuilding)
            {
                body.Add(Loc.F("文件索引正在重建（已扫 {0} 个文件），现在退出会中断这一轮，下次启动要重新扫。",
                    QbarIndex.ScannedFiles.ToString("N0")));
            }
            if (contentBuilding)
            {
                /* Progress = -1 是"不知道百分比"（扫描阶段按目录项走，算不出比例）。
                 * 这时候不硬塞一个 "-1%"，换一句不带百分比的实话。 */
                int percent = ContentIndex.Progress;
                body.Add(percent >= 0
                    ? Loc.F("正文索引正在抽取（已入库 {0} 条，{1}%），现在退出会中断抽取，下次启动会接着抽。",
                        ContentIndex.FormatCount(ContentIndex.Docs), percent)
                    : Loc.F("正文索引正在抽取（已入库 {0} 条），现在退出会中断抽取，下次启动会接着抽。",
                        ContentIndex.FormatCount(ContentIndex.Docs)));
            }

            /* 主按钮「继续重建」（默认按钮：回车落在这一支）= 不退出。
             * 另一个按钮「退出」= 放行。
             * 注意返回值语义：Confirm 返回"用户是否点了主按钮"，而主按钮是**继续重建**，
             * 所以这里要取反 —— 写反了会让"点继续重建"变成退出。 */
            bool keepBuilding = AppDialog.Confirm(
                null, string.Join("\n\n", body), "正在重建索引",
                DialogKind.Question, okText: "继续重建", cancelText: "退出");
            return !keepBuilding;
        }
        catch (Exception ex)
        {
            /* 弹窗失败**不能**让人退不出去：这是退出路径上的一环，
             * 它出错时唯一正确的选择是放行（并留下日志）。 */
            CoreLog.Swallow(ex, "退出前确认索引重建");
            return true;
        }
    }
}
