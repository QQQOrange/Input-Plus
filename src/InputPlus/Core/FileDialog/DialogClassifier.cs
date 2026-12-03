using System;
using System.Collections.Generic;
using System.Linq;

namespace InputPlus.Core.FileDialog;

/// <summary>
/// 判型：只按「窗口类名 + 子控件类名组合」判定，**绝不看 exe 名**。
///
/// 为什么必须这样：同一个程序会用不同家族的对话框（微信 4.x 用 Vista 对话框、
/// 老版下载工具用 comdlg32），而同一家族的对话框会被成百上千个程序共用。
/// 按 exe 写分支的结果是"每支持一个程序就要发一次版"。
///
/// 判定顺序命中即停，顺序本身是有意义的：
///   a) Vista 文件对话框 —— 有 DirectUIHWND / SHELLDLL_DefView
///   b) 老式文件对话框 —— ComboBoxEx32 + Edit
///   c) 文件夹对话框   —— ShellNameSpace Control / SysTreeView32
///   d) 资源管理器窗口 —— CabinetWClass / ExploreWClass + SHELLDLL_DefView
///   e) 其它           —— Unknown，不挂任何东西
/// </summary>
public static class DialogClassifier
{
    public static DialogClassification Classify(string className, IReadOnlyList<DialogChild> children)
    {
        className ??= "";
        children ??= Array.Empty<DialogChild>();

        bool isDialogClass = string.Equals(className, DialogProbe.DialogClass, StringComparison.OrdinalIgnoreCase);

        if (isDialogClass)
        {
            /* a) Vista+ IFileDialog：DirectUIHWND 是 DirectUI 的宿主，
             *    SHELLDLL_DefView 是文件列表视图（部分版本只有后者）。
             *
             * ⚠ v1.7.14 加严：光有 DirectUIHWND **不够**。
             * 现场（用户报的）：报错窗口上也会冒出这条浮层，可它没有选文件的功能。
             * 原因是 TaskDialog / 某些现代消息框同样是 `#32770 + DirectUIHWND`
             * （实测 WinForms 的 MessageBox 只有 Button+Static，不会误判；
             * 出错的是 DirectUI 画的那一类任务对话框）。
             *
             * 真正的文件对话框一定还带这几样**只有它才有**的控件（实测 Win11 23H2 的
             * IFileDialog 子控件：DUIViewWndClassName / DirectUIHWND / CtrlNotifySink ×4 /
             * NamespaceTreeControl / SysTreeView32 / Shell Preview Extension Host /
             * SHELLDLL_DefView / Static「文件名(&N):」）：
             *   · CtrlNotifySink      —— 导航栏/工具栏的通知汇
             *   · SHELLDLL_DefView    —— 文件列表
             *   · DUIViewWndClassName —— DirectUI 视图壳
             * 这三样都没有、只有 DirectUIHWND 的，一律按"任务对话框/消息框"处理。 */
            bool hasDirectUi = DialogProbe.HasClass(children, "DirectUIHWND");
            bool hasShellView = DialogProbe.HasClass(children, "SHELLDLL_DefView");
            bool hasNotifySink = DialogProbe.HasClass(children, "CtrlNotifySink");
            bool hasDuiView = DialogProbe.HasClass(children, "DUIViewWndClassName");

            /* ★ 2026-12-02：再加一道闸 —— **必须真的有一个文件名输入框**。
             *
             * 现场（用户报的）：浮层跑到别的窗口上。那些窗口是 DirectUI 画的任务框 /
             * 安装器提示 / 某些程序的"确认"面板，同样带 DirectUIHWND + CtrlNotifySink，
             * 光看视图类分不出来。而真正的文件对话框一定有：
             *   Edit  id=0x047C（文件名输入框）
             *   Static id=0x0442 文本「文件名(&N):」
             * 本机 Win11 24H2 的 IFileDialog 实测两样都在（--dialogprobe 可以看到）。
             *
             * 不满足就**往下掉**，不在这里 return：文件夹选择器（IFileOpenDialog +
             * FOS_PICKFOLDERS）也是 DirectUI + SHELLDLL_DefView，但没有文件名框 ——
             * 它应该由下面 c) 的 SysTreeView32/ShellNameSpace 分支接住。 */
            bool hasFileNameBox =
                children.Any(c => string.Equals(c.ClassName, "Edit", StringComparison.OrdinalIgnoreCase) && c.Visible)
                || children.Any(c => string.Equals(c.ClassName, "Static", StringComparison.OrdinalIgnoreCase)
                                     && (c.ControlId == 0x0442 || (c.Text ?? "").Contains("文件名")));

            if (hasFileNameBox && (hasDirectUi || hasShellView) && (hasNotifySink || hasShellView || hasDuiView))
            {
                string which = hasNotifySink ? "CtrlNotifySink"
                    : (hasShellView ? "SHELLDLL_DefView" : "DUIViewWndClassName");
                return new DialogClassification(DialogKind.FileDialog, DialogFamily.VistaDialog,
                    $"#32770 且含 DirectUIHWND + {which} + 文件名框（Vista+ 通用文件对话框）");
            }

            if (hasDirectUi && !hasFileNameBox && !DialogProbe.HasClass(children, "ShellNameSpace Control", "SysTreeView32"))
            {
                /* 只有 DirectUIHWND、没有文件名框、也没有导航树：DirectUI 画的任务对话框、
                 * 错误框、安装器提示。**绝不能挂浮层** —— 它没有文件名输入框，回填无处可去。
                 * （文件夹选择器同样是 DirectUI 但没有文件名框，它靠下面的导航树分支接住，
                 *   所以这里必须把它排除掉，否则文件夹选择器会变成 Unknown。） */
                return new DialogClassification(DialogKind.Unknown, DialogFamily.Unknown,
                    "#32770 + DirectUIHWND 但没有文件名框（任务对话框或消息框，不挂浮层）");
            }

            // b) 老式 GetOpenFileName：文件名组合框（ComboBoxEx32）里套一个 Edit。
            //    只要这两者同时存在就按老式处理 —— 老式对话框没有 DirectUIHWND，
            //    所以不会和 a) 抢。
            if (DialogProbe.HasClass(children, "ComboBoxEx32") && DialogProbe.HasClass(children, "Edit"))
            {
                return new DialogClassification(DialogKind.FileDialog, DialogFamily.LegacyDialog,
                    "#32770 且含 ComboBoxEx32 + Edit（老式 comdlg32 对话框）");
            }

            // c) 文件夹选择对话框：ShellNameSpace Control 或 SysTreeView32。
            //    注意 SHBrowseForFolder 的树是 SysTreeView32；新版文件夹选择器是 ShellNameSpace。
            //
            //    ★ 2026-12-03 收紧：光有导航树**不算**，必须同时有一个可见的确认按钮。
            //    现场：geek64.exe 1.5.3.170 的「正在扫描残留…／未发现残留痕迹。」是 #32770，
            //    自带一个 SysTreeView32 用来列残留项，于是被这条判据当成文件夹选择器挂了浮层。
            //    实测两个真家族都带 IDOK：
            //      SHBrowseForFolder  = SysTreeView32 id=0x0064 + Button id=1「确定」+ Button id=2「取消」
            //      Vista 选择文件夹    = DirectUIHWND + Static 0x0442「文件夹:」+ Button id=1「选择文件夹」
            //    而 Geek 这个框 = SysTreeView32 id=0x0472 + Button id=3「完成」(隐藏) + Button 0x04C7「关闭」。
            if (DialogProbe.HasClass(children, "ShellNameSpace Control", "SysTreeView32"))
            {
                string which = DialogProbe.HasClass(children, "ShellNameSpace Control")
                    ? "ShellNameSpace Control" : "SysTreeView32";

                if (!HasConfirmButton(children))
                {
                    return new DialogClassification(DialogKind.Unknown, DialogFamily.Unknown,
                        $"#32770 且含 {which} 但没有确认按钮（扫描/结果框之类，不是文件夹选择器，不挂浮层）");
                }

                return new DialogClassification(DialogKind.FolderDialog, DialogFamily.FolderPicker,
                    $"#32770 且含 {which} + 确认按钮（文件夹选择对话框）");
            }
        }

        // d) 资源管理器窗口：本次只占位，不挂 Bar。
        if (DialogProbe.ExplorerClasses.Contains(className, StringComparer.OrdinalIgnoreCase))
        {
            if (DialogProbe.HasClass(children, "SHELLDLL_DefView"))
                return new DialogClassification(DialogKind.ExplorerWindow, DialogFamily.Explorer,
                    $"{className} 且含 SHELLDLL_DefView（资源管理器窗口）");

            return new DialogClassification(DialogKind.Unknown, DialogFamily.Unknown,
                $"{className} 但没有 SHELLDLL_DefView（可能是别的窗口壳）");
        }

        return DialogClassification.Unknown with { Reason = $"类名 {className} 未命中任何判据" };
    }

    /// <summary>
    /// 文件夹选择器的「确认」按钮：IDOK(1) 优先，文本兜底。
    ///
    /// 为什么要文本兜底：控件 id 有时会被模板改写（自检里就有 id=0 的合成样本），
    /// 而反过来"某些消息框的按钮 id 恰好是 1"这种极端情况由 Visible 再挡一层。
    /// 中键那条路径不读文本（见 MiddleMenuSurfaces.IsFileDialogWindow），
    /// 所以它只靠 id —— 那边必须把真实 ControlId 传进来，否则这个判据恒为 false。
    /// </summary>
    private static bool HasConfirmButton(IReadOnlyList<DialogChild> children)
    {
        foreach (DialogChild c in children)
        {
            if (!c.Visible) continue;
            if (!string.Equals(c.ClassName, "Button", StringComparison.OrdinalIgnoreCase)) continue;

            if (c.ControlId == 1) return true;      // IDOK

            string text = (c.Text ?? "").Replace("&", "").Trim();
            if (text.Length == 0) continue;
            if (text.Contains("确定") || text.Contains("选择文件夹")) return true;
            if (text.Equals("OK", StringComparison.OrdinalIgnoreCase)) return true;
            if (text.Contains("Select Folder", StringComparison.OrdinalIgnoreCase)) return true;
        }
        return false;
    }
}

/// <summary>
/// 判定阶段的开关/黑名单短路。
///
/// 单独拆出来是为了让"要不要管这个窗口"变成一个纯函数：
/// 自检可以穷举组合，服务层只负责按结果建/不建 Bar。
/// **命中禁用就在判定阶段返回 false，绝不先建窗口再隐藏。**
/// </summary>
public static class DialogPolicy
{
    public static bool ShouldAttach(
        DialogWindowInfo info,
        DialogClassification classification,
        bool masterEnabled,
        IReadOnlyDictionary<string, bool>? typeEnabled,
        IReadOnlyCollection<string>? disabledProcesses,
        out string reason)
    {
        reason = "";

        if (!masterEnabled)
        {
            reason = "总开关关闭";
            return false;
        }

        if (!classification.WantsBar)
        {
            reason = $"类型 {classification.Kind} 不挂浮层";
            return false;
        }

        string key = DialogTypeKeys.Of(classification.Kind);
        if (typeEnabled != null && typeEnabled.TryGetValue(key, out bool on) && !on)
        {
            reason = $"类型开关关闭：{key}";
            return false;
        }

        string exe = info.ProcessName;
        if (!string.IsNullOrEmpty(exe) && disabledProcesses != null)
        {
            foreach (string blocked in disabledProcesses)
            {
                if (string.Equals(blocked?.Trim(), exe, StringComparison.OrdinalIgnoreCase) ||
                    string.Equals(blocked?.Trim(), Path.GetFileNameWithoutExtension(exe), StringComparison.OrdinalIgnoreCase))
                {
                    reason = $"进程被禁用：{exe}";
                    return false;
                }
            }
        }

        return true;
    }
}
