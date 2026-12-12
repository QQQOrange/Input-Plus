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
///
/// ## 对话框的"安全答案"在哪颗按钮上（v1.9.9）
///
/// 主按钮「继续重建」＝安全答案，回车与 **Esc** 都落在它身上；
/// 次按钮「退出」＝唯一的放行口，而且是红色危险样式。
/// 点标题栏 ×、Alt+F4 关掉对话框都算"什么都没确认"，一律不放行 ——
/// 见 <see cref="AppDialog.ConfirmSecondary"/> 的注释（那里记着 v1.9.8 的坑）。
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

            /* 无界面环境（自检 / 命令行）：问不了人，只能放行。
             * 退出路径上，"没有界面"不该变成"退不出去"。 */
            if (System.Windows.Application.Current == null)
            {
                CoreLog.Info("无界面环境：跳过「正在重建索引」确认，放行退出");
                return true;
            }

            /* 主按钮「继续重建」= 不退出（安全答案，IsDefault + IsCancel 都在它身上：
             * 回车、Esc 都落这里）；次按钮「退出」= 放行，而且是**红色危险样式**。
             *
             * 用 ConfirmSecondary 而不是 Confirm + 取反：
             * 它返回 true 只代表"用户真的点了次按钮"。点标题栏 × / Alt+F4 关掉对话框
             * 都是"什么都没确认"，一律按主按钮处理（不退出）。
             *
             * v1.9.8 这里是 `Confirm(...)` 再取反 —— 而 × 关闭时 _accepted 天然是 false，
             * 取反就变成"点 × 反而放行退出"，正是本版修掉的坑。 */
            return AppDialog.ConfirmSecondary(
                null, string.Join("\n\n", body), "正在重建索引",
                DialogKind.Question, Loc.T("继续重建"), Loc.T("退出"));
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
