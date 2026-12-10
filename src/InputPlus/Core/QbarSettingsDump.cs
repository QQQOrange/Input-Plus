using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using InputPlus.Core.Qbar.Search;
using InputPlus.Core.Settings;

namespace InputPlus.Core;

/// <summary>
/// 设置诊断：--settings-dump。
///
/// 为什么需要：真机上「过滤器关键字不生效」「命令不见了」这类问题，从界面看只能看到
/// 结果不对 —— 可能是设置没读出来（加密没解开）、可能是过滤器的扩展名表被覆盖成空、
/// 也可能是内置项被同名用户项盖掉了。这三种在界面上长得一模一样，只能把「读到了什么」摊开看。
///</summary>
internal static class QbarSettingsDump
{
    public static int Run(string[]? args = null)
    {
        try { Console.OutputEncoding = Encoding.UTF8; } catch (IOException) { }

        var sb = new StringBuilder();
        sb.AppendLine("=== 设置诊断 ===");
        sb.AppendLine("时间: " + DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss"));
        sb.AppendLine("数据目录: " + AppPaths.DataDir);
        sb.AppendLine("设置文件: " + AppPaths.SettingsFile);
        sb.AppendLine("  存在: " + File.Exists(AppPaths.SettingsFile)
                      + " / 大小: " + (File.Exists(AppPaths.SettingsFile) ? new FileInfo(AppPaths.SettingsFile).Length : 0) + " B");
        sb.AppendLine("加密: " + (DataVault.IsEnabled ? "已启用" : "未启用") + " / 已解锁: " + DataVault.IsUnlocked);
        sb.AppendLine("缓存解锁: " + DataVault.TryUnlockCached());
        sb.AppendLine("当前进程是管理员: " + (ElevationHelper.IsElevated ? "是" : "否"));

        AppSettings s = SettingsStore.Load();
        sb.AppendLine("加载失败: " + (string.IsNullOrEmpty(SettingsStore.LoadFailure) ? "(无)" : SettingsStore.LoadFailure));
        sb.AppendLine();

        sb.AppendLine("--- 设置里的过滤器（用户层）: " + s.Qbar.Filters.Count + " 条 ---");
        foreach (QbarFilter f in s.Qbar.Filters ?? new List<QbarFilter>())
        {
            sb.AppendLine("  " + f.Id + " | 关键字=" + f.Keyword + " | 名称=" + f.Name
                          + " | ext=" + (f.Extensions ?? "").Length + " 字符"
                          + " | 文件=" + f.SearchForFiles + " 目录=" + f.SearchForFolders
                          + " | enabled=" + f.Enabled);
        }

        QbarFilterCatalog catalog = QbarFilterCatalog.Create(s.Qbar.Filters);
        sb.AppendLine();
        sb.AppendLine("--- 合并后的过滤器（内置 + 用户）: " + catalog.All.Count + " 条 ---");
        foreach (QbarFilter f in catalog.All)
        {
            sb.AppendLine("  " + f.Keyword + " → ext=" + (f.Extensions ?? "").Length + " 字符"
                          + " / 文件=" + f.SearchForFiles + " / 目录=" + f.SearchForFolders
                          + " / 附加=\"" + (f.ExtraQuery ?? "") + "\" / 范围=\"" + (f.SearchInFolders ?? "") + "\"");
        }

        sb.AppendLine();
        sb.AppendLine("--- 命令: " + s.Qbar.Commands.Count + " 条 ---");
        foreach (QbarCommand c in s.Qbar.Commands ?? new List<QbarCommand>())
        {
            sb.AppendLine("  " + c.Keyword + " | " + c.Title + " | path=" + (c.Path ?? "(空)")
                          + " | 参数=" + (c.Parameter ?? "") + " | 内部动作=" + QbarCommandStore.IsInternalAction(c.Id));
        }

        sb.AppendLine();
        sb.AppendLine("--- 优先级规则: " + s.Qbar.Priority.Count + " 条 ---");
        foreach (QbarPriorityRule r in s.Qbar.Priority ?? new List<QbarPriorityRule>())
        {
            sb.AppendLine("  " + r.Level + " | " + (string.IsNullOrEmpty(r.FolderPath) ? "(任意目录)" : r.FolderPath)
                          + " | 正则=" + (r.NameRegex ?? "") + " | enabled=" + r.Enabled);
        }

        QbarSearchOptions o = s.Qbar.Search ?? new QbarSearchOptions();
        sb.AppendLine();
        sb.AppendLine("--- 选项 ---");
        sb.AppendLine("  MaxCandidates=" + o.MaxCandidates + " / RulesEnabled=" + o.RulesEnabled
                      + " / BuiltinRulesEnabled=" + o.BuiltinRulesEnabled
                      + " / Backend=" + o.Backend
                      + " / FuzzyWhenSparse=" + o.FuzzyWhenSparse + " / PinyinEnabled=" + o.PinyinEnabled);

        /* ── 划词搜索（Bar）──
         *
         * 这个分区以前**完全不 dump**，而这个命令恰恰是"某个功能不好使"时第一个被
         * 拿来跑的东西。于是最可疑的那块配置（横条到底开没开）在诊断结果里是一行空白，
         * 只能去 `settings.json` 里翻 —— 而那份文件是 CLP2 密文，翻出来也是乱码。
         * "横条从来不出现"这类问题因此只能靠猜，猜的方向还往往是"功能没实现"。
         *
         * 这里把**决定它弹不弹**的四项摊开：总开关、触发方式、主动取词、引擎数。
         * 少一项就仍然答不上"为什么没反应"：
         *   · Enabled=false      → 观察回调挂上了也不会取词；
         *   · TriggerMode=select → 只认**用户自己按过 Ctrl+C** 的文字；
         *   · TriggerMode=active 但 ActiveCapture=false → 按被动走，等于上一条；
         *   · Items 为空         → 弹出来也是一条空条。 */
        InputPlus.Core.Bar.BarSettings bar = s.Bar ?? new InputPlus.Core.Bar.BarSettings();
        sb.AppendLine();
        sb.AppendLine("--- 划词搜索 ---");
        sb.AppendLine("  总开关 Enabled=" + bar.Enabled
                      + " ← 为 false 时**任何取词都不会发生**（观察回调仍挂着，但进门就返回）");
        sb.AppendLine("  触发方式 TriggerMode=" + (bar.TriggerMode ?? "(空)")
                      + " / 主动取词 ActiveCapture=" + bar.ActiveCapture);
        sb.AppendLine("  生效判定: " + DescribeBarTrigger(bar));
        sb.AppendLine("  引擎 " + bar.Items.Count + " 个: " + string.Join(", ", bar.Items));
        sb.AppendLine("  按应用例外 " + bar.PerApp.Count + " 条 / 图标 " + bar.IconSize + "px"
                      + " / 不透明度 " + bar.Alpha + "% / 长按 " + bar.LongPressMs + "ms");
        /* 外观与收起策略：这几项决定"弹出来长什么样、什么时候消失"，
         * 而它们是密文 settings.json 读不到的部分 —— 用户报"横条一闪就没"时，
         * 这里必须能一眼看出 IdleHide / AwayHide 到底是 5 秒还是 0（不收起）。 */
        sb.AppendLine("  外观: 内边距 " + bar.Padding + "px / 圆角 " + bar.Corner
                      + "px / 悬停前透明度 " + bar.DimAlpha + "% / 渐隐延迟 " + bar.DimDelayMs
                      + "ms / 动画 " + (bar.Animations ? "开" : "关")
                      + " / 位置 " + bar.Position + "（below=鼠标下方）"
                      + " / 统一图标 " + (bar.UnifyIcons ? "开" : "关"));
        sb.AppendLine("  收起策略: 出现延迟 " + bar.ShowDelayMs + "ms / 无操作 " + bar.IdleHideSecs
                      + " 秒（0=不收起） / 移远 " + bar.AwayHidePx + "px（0=不收起）"
                      + " / 需要文字 " + bar.NeedsText);
        sb.AppendLine("  框选: 可调整 " + (bar.RegionAdjust ? "开（松手停下，可换用途）" : "关（松手立刻执行）"));
        /* 浮层阴影：关闭时"横条投影强度"这一项恒为 0 —— 两个数放一行，
         * 免得用户以为「投影」滑杆坏了（滑杆值照样存着，只是被总开关压住）。 */
        sb.AppendLine("  浮层阴影: " + (bar.Shadow
                          ? "开（横条按「投影」滑杆 " + s.Qbar.LiquidShadow + "%，纯 WPF 浮层有影）"
                          : "关（横条与右键菜单/搜索面板全无影，「投影」滑杆不生效）"));
        sb.AppendLine("  提示: 右下角「已使用」" + (bar.NotifyFeature ? "开" : "关")
                      + " / 停留 " + bar.NotifySeconds + " 秒");

        /* 网格页（v1.8.12）：页名 + 每页条数 + 默认页 + 绑定条数。
         * 这几项决定了"点 ≡ 之后看到哪一页"，而页名是主键 ——
         * 用户报"我在 chrome 里看到的页不对"时，要能一眼核对
         * "绑定写的是什么、那一页还在不在"。 */
        if (bar.GridPages == null || bar.GridPages.Count == 0)
        {
            sb.AppendLine("  网格页: 没建过（点 ≡ 看到的是横条那份内容）");
        }
        else
        {
            var pages = new System.Collections.Generic.List<string>();
            foreach (InputPlus.Core.Bar.GridPage page in bar.GridPages)
            {
                if (page == null) continue;
                pages.Add(page.Name + "(" + (page.Items?.Count ?? 0) + ")");
            }
            sb.AppendLine("  网格页 " + pages.Count + " 页: " + string.Join(", ", pages)
                          + " / 默认 " + (string.IsNullOrEmpty(bar.GridDefault) ? "(空)" : bar.GridDefault)
                          + " / 按应用 " + (bar.GridPerApp?.Count ?? 0) + " 条");
        }
        sb.AppendLine("  图标目录: " + InputPlus.Core.Bar.BarCatalog.IconsRoot
                      + "（空=全部退化字母徽标）");
        sb.AppendLine("  引擎目录: " + InputPlus.Core.Bar.BarCatalog.All.Count + " 条 / "
                      + InputPlus.Core.Bar.BarCatalog.Categories.Count + " 分类");

        /* ── 取词能力（QA 内核）──
         * 横条能弹、但点引擎没反应，和"引擎根本没接上"在界面上长得一样。
         * ipqa.dll 的状态行是唯一能把这两件事分开的东西。 */
        sb.AppendLine();
        sb.AppendLine("--- 取词内核 ---");
        sb.AppendLine("  ipqa: " + InputPlus.Core.Qa.QaNative.StatusText);
        sb.AppendLine("  上一次取词通道: " + InputPlus.Core.Text.SelectionCapture.LastChannel
                      + " / " + InputPlus.Core.Text.SelectionCapture.LastElapsedMs + " ms");

        string text = sb.ToString();
        string path = "";
        foreach (string dir in new[] { Path.GetTempPath(), AppPaths.DataDir })
        {
            try
            {
                if (string.IsNullOrEmpty(dir)) continue;
                Directory.CreateDirectory(dir);
                path = Path.Combine(dir, "clp-settings-dump.txt");
                File.WriteAllText(path, text, Encoding.UTF8);
                break;
            }
            catch { /* 目录不可写就换下一个 */ }
        }
        Console.Out.WriteLine(text);
        if (path.Length > 0) Console.Out.WriteLine("（结果也写到 " + path + "）");
        return 0;
    }

    /// <summary>
    /// 一句话说清"按当前这四项，横条究竟会不会弹"。
    ///
    /// 为什么不让读的人自己拼：`TriggerMode` 与 `ActiveCapture` 是**与**关系，
    /// 而两者不一致时程序会静默降级（只打一条 Warn）。把结论直接写出来，
    /// 才能一眼看出"我明明选了主动取词，为什么它不取"。
    /// </summary>
    private static string DescribeBarTrigger(InputPlus.Core.Bar.BarSettings bar)
    {
        if (!bar.Enabled) return "不会弹（总开关是关的）";

        string mode = bar.TriggerMode ?? "";
        if (string.Equals(mode, "active", StringComparison.OrdinalIgnoreCase))
        {
            return bar.ActiveCapture
                ? "松手即弹（主动取词，会在前台程序里发一次 Ctrl+C）"
                : "退化为被动：只认用户自己复制过的文字（TriggerMode=active 但 ActiveCapture=false）";
        }
        if (string.Equals(mode, "ctrl", StringComparison.OrdinalIgnoreCase))
            return "按住 Ctrl 左键抬起才弹（仍需先复制过文字）";
        if (string.Equals(mode, "hotkey", StringComparison.OrdinalIgnoreCase))
            return "只认热键，鼠标一律不弹（v1 尚未接热键表 → 实际不会弹）";

        return "被动：只认用户自己按过 Ctrl+C 的文字，再点左键才弹";
    }
}
