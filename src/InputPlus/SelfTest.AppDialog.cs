using System.Windows;
using InputPlus.UI.Windows;

namespace InputPlus;

/// <summary>
/// 自检：统一对话框（<see cref="AppDialog"/>）的**按钮形状**。
///
/// 为什么值得单独钉：
///   · 全仓 17 处 MessageBox 都换成了它，任何一处样式改动都是**全域**改动，
///     而"红不红、Esc 落在哪颗按钮"恰恰是最容易被顺手改坏的属性；
///   · v1.9.8 里把危险动作用在次按钮上：既没有红色（次按钮是 Button.Ghost），
///     Esc 又因为 IsCancel 直接走次按钮 —— 两头都错，只能用图发现；
///   · 本版（v1.9.9）给「重建索引期间退出」这种"次按钮才是破坏动作"的问法
///     加了新形状，同时必须保证老形状（17 处调用）一个字节都没变。
///
/// 这里用的是 <see cref="AppDialog.CreateForRender"/>：它 Build 但不 ShowDialog，
/// 所以可以在自检里跑 —— 自检绝不能弹模态框，那会把整轮自检卡死。
/// </summary>
public static partial class SelfTest
{
    private static void TestAppDialogShapes()
    {
        var app = System.Windows.Application.Current;
        if (app == null)
        {
            // 没有 Application 就没有样式资源，后面每条断言都会变成假红：
            // 直接一条断言说明原因，比九条"期望 Danger 实际 null"有用。
            Check("对话框外观：能拿到 Application 资源", false, "Application.Current 为空");
            return;
        }

        var danger = app.TryFindResource("Button.Danger") as Style;
        var primary = app.TryFindResource("Button.Primary") as Style;
        Check("对话框外观：资源里有 Button.Danger", danger != null);
        Check("对话框外观：资源里有 Button.Primary", primary != null);

        /* ---- 新形状：次按钮危险 + Esc 归主按钮（重建索引期间退出） ---- */
        var dlg = AppDialog.CreateForRender(
            null,
            "文件索引正在重建（已扫 12,345 个文件），现在退出会中断这一轮，下次启动要重新扫。\n\n"
            + "正文索引正在抽取（已入库 6,789 条，21%），现在退出会中断抽取，下次启动会接着抽。",
            "正在重建索引", DialogKind.Question,
            showCancel: true, okText: "继续重建", cancelText: "退出",
            dangerCancel: true, escChoosesOk: true);
        try
        {
            // 引用相等而不是"看起来红"：主题换肤时 Style 是同一份资源实例，
            // 比字符串/颜色断言稳定，也不会因为画刷微调变假红。
            Check("退出确认：次按钮的样式就是 Button.Danger",
                ReferenceEquals(dlg.CancelButton.Style, danger),
                dlg.CancelButton.Style == null ? "次按钮没有 Style" : dlg.CancelButton.Style.ToString());
            Check("退出确认：主按钮仍然是 Button.Primary（视觉上仍然是它最重）",
                ReferenceEquals(dlg.OkButton.Style, primary),
                dlg.OkButton.Style == null ? "主按钮没有 Style" : dlg.OkButton.Style.ToString());

            // Esc 不能落在「退出」上：这是 v1.9.8 那个坑的另一半
            Check("退出确认：次按钮不再吃 Esc（IsCancel = false）",
                !dlg.CancelButton.IsCancel);
            Check("退出确认：Esc 归主按钮「继续重建」（OkButton.IsCancel = true）",
                dlg.OkButton.IsCancel);
            // 回车仍然落在「继续重建」：两个"误触方向"都必须是安全答案
            Check("退出确认：回车归主按钮（OkButton.IsDefault = true）",
                dlg.OkButton.IsDefault);
            Check("退出确认：次按钮可见", dlg.CancelButton.Visibility == Visibility.Visible);
            CheckEqual("退出确认：次按钮文案是「退出」", dlg.CancelButton.Content as string, "退出");
        }
        finally
        {
            try { dlg.Close(); } catch (Exception ex) { Core.CoreLog.Warn("关闭自检对话框失败：" + ex.Message); }
        }

        /* ---- 老形状：17 处既有调用的行为必须一个字节都没变 ---- */
        var legacy = AppDialog.CreateForRender(
            null, "确定要这么做吗？", "确认", DialogKind.Question,
            showCancel: true, okText: null, cancelText: null);
        try
        {
            Check("老确认框：次按钮仍然吃 Esc（IsCancel = true）",
                legacy.CancelButton.IsCancel);
            Check("老确认框：主按钮不是 IsCancel（Esc 不会落到确定上）",
                !legacy.OkButton.IsCancel);
            Check("老确认框：次按钮不是危险样式（还是 Ghost）",
                !ReferenceEquals(legacy.CancelButton.Style, danger));
            Check("老确认框：主按钮仍然是 Button.Primary",
                ReferenceEquals(legacy.OkButton.Style, primary));
            CheckEqual("老确认框：次按钮默认文案仍是「取消」",
                legacy.CancelButton.Content as string, Core.Localization.Loc.T("取消"));
        }
        finally
        {
            try { legacy.Close(); } catch (Exception ex) { Core.CoreLog.Warn("关闭自检对话框失败：" + ex.Message); }
        }

        /* ---- ConfirmDanger 的老行为：Warn + 有次按钮 → 确定按钮变红 ----
         * 这条和新形状是**两条独立规则**（红在哪颗按钮上，取决于破坏动作是谁），
         * 所以必须各钉一条；只钉一条的话，另一条被写成"要么都不红、要么都红"也发现不了。 */
        var warnDlg = AppDialog.CreateForRender(
            null, "清理之后不能撤销。", "清理备份", DialogKind.Warn,
            showCancel: true, okText: "开始清理", cancelText: null);
        try
        {
            Check("危险确认（ConfirmDanger 形状）：确定按钮走 Button.Danger",
                ReferenceEquals(warnDlg.OkButton.Style, danger),
                warnDlg.OkButton.Style == null ? "确定按钮没有 Style" : warnDlg.OkButton.Style.ToString());
            Check("危险确认（ConfirmDanger 形状）：次按钮没有跟着变红",
                !ReferenceEquals(warnDlg.CancelButton.Style, danger));
        }
        finally
        {
            try { warnDlg.Close(); } catch (Exception ex) { Core.CoreLog.Warn("关闭自检对话框失败：" + ex.Message); }
        }
    }
}
