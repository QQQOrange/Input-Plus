using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using InputPlus.Core.FileDialog;

namespace InputPlus;

public static partial class SelfTest
{
    /* 文件对话框浮层（FileDialogBar）的自检。
     *
     * 判型是这套东西的地基：一旦把"保存对话框"认成"文件夹对话框"，
     * 回填就会往文件名框里塞目录，用户看到的是"文件没保存成功"。
     * 所以判型规则按 a~e 五条逐条断言，顺序错一条就会串型。
     *
     * 真实窗口部分：用 CreateWindowExW 造一个 #32770 + 若干子控件，
     * 不显示、不进 Z 序，探针读到的内容和真对话框同源（同一套 EnumChildWindows）。 */

    private static void TestFileDialogBar()
    {
        TestDialogClassifyRules();
        TestDialogPolicySwitches();
        TestDialogProbeRealWindow();
        TestDialogWatcherDebounce();
        TestDialogSearchQueryPlan();
        TestDialogRecorder();
        TestDialogSearchProvider();
        TestDialogHotkeyValidation();
        TestQuickSwitchHistory();
        TestQuickSwitchCatalog();
        TestDialogBarMenuActions();
        TestDialogBarKeyboardContract();
        TestDialogBarSubmitKeepsBar();
        TestDialogBarFollow();
        TestDialogBarAnchorGeometry();
        TestDialogBarContactOffset();
        TestDialogClassifySnapshot();
    }

    /// <summary>
    /// 判型是"窗口**此刻**长什么样"的快照 —— 同一个对话框，子控件没建完时判 Unknown、
    /// 建完之后判 FileDialog。
    ///
    /// 这就是"浮层有时出现、有时不出现"的根因：SHOW 事件常常早于文件对话框的
    /// 文件名框（Edit / Static 0x0442）几十毫秒，那一刻只能判成 Unknown。
    /// 服务层现在对 Unknown 做 150ms × 4 的重试（<c>FileDialogBarService.ScheduleClassifyRetry</c>），
    /// 这条用例钉住的正是"重试是必要的"这个前提 —— 单次判定不可信。
    /// </summary>
    private static void TestDialogClassifySnapshot()
    {
        static DialogChild C(string cls, int id = 0, string text = "")
            => new DialogChild(0, cls, id, text, Visible: true);

        // 半成品：只有 DirectUI 宿主 + 通知汇，文件名框还没建出来 → 不能挂浮层。
        var partial = new[] { C("DirectUIHWND"), C("CtrlNotifySink") };
        DialogClassification early = DialogClassifier.Classify("#32770", partial);
        CheckEqual("判型快照：还没建完时是 Unknown", early.Kind, DialogKind.Unknown);

        // 建完之后：多了文件名框和文件列表 → 真正的 Vista 文件对话框。
        var complete = new[]
        {
            C("DirectUIHWND"), C("CtrlNotifySink"),
            C("Edit", 0x047C), C("Static", 0x0442, "文件名(&N):"),
            C("SHELLDLL_DefView"),
        };
        DialogClassification late = DialogClassifier.Classify("#32770", complete);
        CheckEqual("判型快照：建完之后是文件对话框", late.Kind, DialogKind.FileDialog);
        Check("判型快照：同一个窗口两种结论 → 单次判定不可信，必须短重试",
            early.Kind != late.Kind);
        Check("判型快照：早期结论不要求挂浮层、建完后要求挂浮层",
            !early.WantsBar && late.WantsBar);
    }

    /// <summary>
    /// 浮层顶边：Below / Above **都只压 2px**，上方不许再额外加 8px。
    ///
    /// 现场（用户报的「浮层位置不对」）：翻到对话框上方时，整条浮层被压进对话框 8px，
    /// 正好盖住它的顶部那条（地址栏 / 标题）。原因是 ApplyPosition 里给上方多加了一个
    /// "外侧阴影留白 8px"，而 ApplyOrientation 早已把**上方接触边**的边距改成 0 了 ——
    /// 两边各说各话。这条用例钉住"对称"这件事：偏移量两个方向必须一样。
    /// </summary>
    private static void TestDialogBarContactOffset()
    {
        // 例：对话框 100..900 / 100..700，浮层 480x44。上方时 target.Top = 700-44 = 656。
        var above = new DialogRect(210, 656, 690, 700);
        var below = new DialogRect(210, 700, 690, 744);

        CheckEqual("浮层：下方贴合只压 2px", UI.Windows.FileDialogBarWindow.BarTopFor(below, BarPlacement.Below, 2), 698);
        CheckEqual("浮层：上方贴合只压 2px（不再加 8px 外侧留白）",
            UI.Windows.FileDialogBarWindow.BarTopFor(above, BarPlacement.Above, 2), 658);
        CheckEqual("浮层：上下两个方向对称", above.Top - 658, 698 - below.Top);
        CheckEqual("浮层：零重叠时就是算出来的矩形顶边",
            UI.Windows.FileDialogBarWindow.BarTopFor(above, BarPlacement.Above, 0), above.Top);
    }

    /// <summary>
    /// 跟随链路（2.7 a–d）：真 #32770 + 真浮层窗口，连挪 60 次（每次 +3px）。
    ///
    /// 四条断言对应规格里的四条：
    ///   a) 相对位置误差 ≤1px；
    ///   b) "事件 → SetWindowPos 返回" p99 ≤2ms；
    ///   c) 拖动过程中浮层窗口 Width/Height 零变化；
    ///   d) _inApply 期间没有再排几何（自激计数 0），且拖动中一次几何重算都没有。
    /// </summary>
    private static void TestDialogBarFollow()
    {
        nint hwnd = 0;
        UI.Windows.FileDialogBarWindow? bar = null;
        try
        {
            hwnd = CreateWindowExW(0, "#32770", "inputplus-fdb-follow", 0x80000000u /*WS_POPUP*/,
                240, 220, 620, 420, 0, 0, 0, 0);
            if (hwnd == 0)
            {
                Check("跟随：自检对话框建不出来（跳过）", true, "CreateWindowEx 返回 0");
                return;
            }

            bar = new UI.Windows.FileDialogBarWindow();
            DialogRect bounds = DialogNative.FrameBounds(hwnd);
            /* 预热：离屏显示一次再藏起来。第一次预热会建句柄（0 → 有），
             * 之后重复预热不得重建窗口，且结束时必须是隐藏的。
             * 放在 AttachForTest 之前：预热会改窗口尺寸（600x60 离屏），
             * 之后 AttachForTest 会按几何重新摆好，免得被"拖动中尺寸不变"误判。 */
            bar.WarmUp();
            nint warm1 = new System.Windows.Interop.WindowInteropHelper(bar).Handle;
            bar.WarmUp();
            nint warm2 = new System.Windows.Interop.WindowInteropHelper(bar).Handle;
            Check("浮条：预热建出窗口且不重建（句柄稳定）", warm1 != 0 && warm1 == warm2,
                $"0x{warm1:X} → 0x{warm2:X}");
            Check("浮条：预热后保持隐藏", !bar.IsVisible);

            bar.AttachForTest(hwnd, bounds);
            bar.ResetFollowMetricsForTest();

            /* 窗口形态与空态高度：分层窗口（圆角 + 外侧阴影，接触边直角）；
             * 空态 = 输入行 44 + 上下各 1px 边框 + 外侧 8px 阴影边距 = 54 DIP
             * （旧版还多留 20px 的"安全余量"，那才是"什么都没搜也胖一圈"的来由）。 */
            Check("浮条：分层窗口（圆角 + 外侧阴影）", bar.AllowsTransparency);
            Check("浮条：空态高度 = 输入行 + 边框 + 阴影边距", Math.Abs(bar.Height - 54) <= 1, $"{bar.Height:0.#} DIP");

            nint bh = new System.Windows.Interop.WindowInteropHelper(bar).Handle;
            DialogNative.GetWindowRect(bh, out DialogNative.RECT before);
            int width0 = before.Right - before.Left, height0 = before.Bottom - before.Top;

            double worst = 0;
            const int moves = 60;
            for (int i = 0; i < moves; i++)
            {
                DialogNative.SetWindowPos(hwnd, 0, 240 + i * 3, 220, 0, 0,
                    DialogNative.SWP_NOSIZE | DialogNative.SWP_NOZORDER | DialogNative.SWP_NOACTIVATE);
                DialogRect b = DialogNative.FrameBounds(hwnd);
                bar.UpdateBounds(b);

                DialogNative.GetWindowRect(bh, out DialogNative.RECT br);
                int expectedTop = b.Bottom - 2;              // Below：接触边重叠 2px
                double err = Math.Abs(br.Top - expectedTop);
                if (err > worst) worst = err;
            }

            DialogNative.GetWindowRect(bh, out DialogNative.RECT after);
            int width1 = after.Right - after.Left, height1 = after.Bottom - after.Top;

            Check($"跟随：{moves} 次移动相对误差 ≤1px", worst <= 1, $"最大 {worst:0.##}px");
            Check("跟随：p99 ≤2ms", bar.LatencyP99Us <= 2000, $"p99 {bar.LatencyP99Us:0}µs / 应用 {bar.AppliedCount} 次");
            Check("跟随：拖动中窗口尺寸零变化",
                width0 == width1 && height0 == height1,
                $"{width0}x{height0} → {width1}x{height1}");
            Check("跟随：拖动中没有再算几何", bar.GeometryCount == 0, $"几何重算 {bar.GeometryCount} 次");
            Check("跟随：_inApply 期间没有排跟随", bar.FollowScheduledInApply == 0, $"{bar.FollowScheduledInApply} 次");

            /* 「搜一次撑一次」的回归：结果列表上来之后，浮层宽度一个像素都不该变。
             * 旧实现拿 OuterGrid.DesiredSize 量"内容最小宽度"，行里的长路径会把
             * DesiredSize 一路顶大 —— 每搜一次浮层就左右各撑开一截。 */
            double widthBeforeRows = bar.Width;
            string longPath = @"D:\software\图吧工具箱202601\data\" + new string('长', 60) + @"\文件夹说明.txt";
            bar.SetRows(new[]
            {
                new InputPlus.Core.FileDialog.DialogSelection(longPath, false, "文件夹说明.txt", "Ctrl+1"),
                new InputPlus.Core.FileDialog.DialogSelection(@"C:\Users\64381\OneDrive\桌面\简历文件", true, "简历文件", "Ctrl+5"),
            });
            bar.UpdateLayout();
            Check("跟随：结果再长也不改浮层宽度",
                Math.Abs(bar.Width - widthBeforeRows) <= 0.5,
                $"{widthBeforeRows:0.#} → {bar.Width:0.#} DIP");

            /* 推荐文件夹 chip 也不能改宽度：它以前是"内容最小宽度"里最活跃的一项，
             * 一出现就把浮层撑宽一截 —— 同一个对话框里宽度来回跳的元凶之一。 */
            double widthBeforeChip = bar.Width;
            bar.SetFolderChip(@"D:\video");
            bar.UpdateLayout();
            Check("跟随：推荐文件夹 chip 不改浮层宽度",
                Math.Abs(bar.Width - widthBeforeChip) <= 0.5,
                $"{widthBeforeChip:0.#} → {bar.Width:0.#} DIP");
            bar.SetFolderChip(null);

            /* Ctrl+1..6：一次最多 6 条，行尾编号与按键必须一一对应（看到什么就按什么）。 */
            bar.SetRows(System.Linq.Enumerable.Range(1, 10).Select(i =>
                new InputPlus.Core.FileDialog.DialogSelection($@"C:\Temp\第{i}个.txt", false, $"第{i}个.txt"))
                .ToList());
            bar.UpdateLayout();
            Check("浮层：一次最多 6 条结果", bar.ResultRowCountForTest == 6, $"{bar.ResultRowCountForTest} 条");
            string badges = string.Join(",", bar.RowBadgesForTest);
            Check("浮层：行尾快捷键就是 Ctrl+1..6", badges == "Ctrl+1,Ctrl+2,Ctrl+3,Ctrl+4,Ctrl+5,Ctrl+6", badges);
            Check("浮层：Ctrl+数字解析（主键盘 / 小键盘 / 非数字）",
                UI.Windows.FileDialogBarWindow.DigitSlotForTest(System.Windows.Input.Key.D3) == 3
                && UI.Windows.FileDialogBarWindow.DigitSlotForTest(System.Windows.Input.Key.NumPad5) == 5
                && UI.Windows.FileDialogBarWindow.DigitSlotForTest(System.Windows.Input.Key.A) == 0,
                "D3→3 NumPad5→5 A→0");

            /* ── 空态文案必须真的画出来（v1.7.106）──────────────────────────
             * 以前 SetRows(items, "没有匹配的结果") 和 SetStatus("正在写入对话框…")
             * 都只写进私有字段，界面上一行都不显示（只有 ToolTip）。
             * 于是"搜不到"和"搜不了"在眼睛里完全一样 —— 这正是用户报的那个现象。 */
            bar.SetRows(Array.Empty<InputPlus.Core.FileDialog.DialogSelection>(), "没有匹配的结果");
            bar.UpdateLayout();
            Check("浮层：空态文案真的画出来了",
                bar.HintVisibleForTest && bar.HintForTest == "没有匹配的结果",
                $"visible={bar.HintVisibleForTest} text=「{bar.HintForTest}」");
            Check("浮层：空态时脚注行是可见的", bar.FooterVisibleForTest, bar.FooterVisibleForTest.ToString());

            bar.SetStatus("正在打开文件索引");
            bar.UpdateLayout();
            Check("浮层：状态消息与空态共用同一行",
                bar.HintVisibleForTest && bar.HintForTest == "正在打开文件索引", bar.HintForTest);

            bar.SetRows(new[]
            {
                new InputPlus.Core.FileDialog.DialogSelection(@"C:\Temp\甲.txt", false, "甲.txt"),
            }, "没有匹配的结果");
            bar.UpdateLayout();
            Check("浮层：有结果时不让空态文案占住这一行", !bar.HintVisibleForTest, bar.HintForTest);

            /* 把数字写进日志（PASS 行不带明细），交付报告直接引用这几行。 */
            double p50 = bar.LatencyP50Us, p99 = bar.LatencyP99Us;
            InputPlus.Core.CoreLog.Info($"[跟随度量] 新路径：{moves} 次移动 p50={p50:0}µs p99={p99:0}µs "
                         + $"误差max={worst:0.##}px 尺寸 {width0}x{height0}→{width1}x{height1} "
                         + $"几何重算={bar.GeometryCount} 自激={bar.FollowScheduledInApply}");

            /* 旧路径的"一帧成本"：每个 16ms tick 都跑的那套重排（Measure×2 + UpdateLayout×2 +
             * 改 Width/MaxHeight）。这里单独量它的耗时，用来解释 16.7ms 的量化延迟之外还叠了多少。 */
            var sw = System.Diagnostics.Stopwatch.StartNew();
            for (int i = 0; i < 20; i++)
            {
                bar.MeasureHeavyForTest();
            }
            sw.Stop();
            InputPlus.Core.CoreLog.Info($"[跟随度量] 旧路径单 tick 的重排成本（20 次均值）：{sw.Elapsed.TotalMilliseconds / 20:0.000}ms；"
                         + "旧路径量化延迟 ≈16.7ms（p50）/33ms（p99）");
        }
        catch (Exception ex)
        {
            Check("跟随：60 次移动不抛异常", false, ex.Message);
        }
        finally
        {
            try { bar?.Close(); } catch { }
            if (hwnd != 0) DestroyWindow(hwnd);
        }
    }

    /// <summary>
    /// "浮层一出来，键盘打的字就该落进搜索栏"的契约（v1.7.107）。
    ///
    /// 用户报的是：浮层明明就在眼前，一打关键词全进了下面对话框的「文件名」框，
    /// 还得先用鼠标点一下搜索栏才认得字。根因不在焦点阶梯，而在**自动显示那条路径
    /// 写死了 takeKeyboard: false** —— 窗口带 WS_EX_NOACTIVATE 起步 = 只显示不抢焦点，
    /// 而这条路径（<c>AttachAndShow</c> → <c>ShowBar</c>）正是"打开另存为"走的那条。
    ///
    /// 这里钉三件事：
    ///   1. 设置默认就是"抢键盘"；
    ///   2. 老配置文件里**没有**这一条时也按默认抢（新增字段不能因为缺失而当成 false）；
    ///   3. 抢不到键盘**不许把浮层藏掉** —— 以前 ShowFor 的失败分支是 HideBar + 返回 false，
    ///      于是在提升进程（微信 4.x 那种）或前台被锁死的机器上，浮层连同"点一下就能打字"
    ///      的退路一起消失，表现出来的就是"这功能有时候有、有时候没有"。
    /// </summary>
    private static void TestDialogBarKeyboardContract()
    {
        try
        {
            var d = new InputPlus.Core.Settings.FileDialogBarOptions();
            Check("浮层：默认出现就接管键盘", d.TakeKeyboardOnShow);

            var old = System.Text.Json.JsonSerializer.Deserialize<InputPlus.Core.Settings.FileDialogBarOptions>(
                "{\"Enabled\":true,\"ShowOnAppear\":true,\"ShowOnHotkey\":true,\"Hotkey\":\"Ctrl+Alt+F\"}");
            Check("浮层：老配置缺这一条时也按默认接管键盘",
                old != null && old.TakeKeyboardOnShow,
                old == null ? "反序列化返回 null" : "TakeKeyboardOnShow=" + old.TakeKeyboardOnShow);

            string json = System.Text.Json.JsonSerializer.Serialize(
                new InputPlus.Core.Settings.FileDialogBarOptions { TakeKeyboardOnShow = false });
            var back = System.Text.Json.JsonSerializer.Deserialize<InputPlus.Core.Settings.FileDialogBarOptions>(json);
            Check("浮层：关掉接管键盘能存下来", back != null && !back.TakeKeyboardOnShow,
                json.Length > 160 ? json.Substring(0, 160) + "…" : json);

            /* P/Invoke 的入口点只在**调用那一刻**解析 —— 写错 DLL 名时，
             * 第 1 级（SetForegroundWindow）成功的机器上永远看不出来，
             * 第 1 级被挡住的机器上第 2 级直接抛 EntryPointNotFoundException，
             * 整条焦点阶梯崩掉、浮层不显示。这里在"最便宜的地方"把它钉死。 */
            Check("浮层：GetCurrentThreadId 能从 kernel32 解析（不是 user32）",
                InputPlus.Core.FileDialog.DialogNative.GetCurrentThreadId() != 0, "调用未抛入口点异常");

            var tid = typeof(InputPlus.Core.Text.ThreadKeyboardSender)
                .GetMethod("GetCurrentThreadId",
                    System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static);
            string tidDll = tid?.GetCustomAttributes(typeof(System.Runtime.InteropServices.DllImportAttribute), false)
                .OfType<System.Runtime.InteropServices.DllImportAttribute>()
                .Select(a => a.Value).FirstOrDefault() ?? "(没有 DllImport)";
            Check("线程级注入：GetCurrentThreadId 也绑定 kernel32",
                tidDll.StartsWith("kernel32", StringComparison.OrdinalIgnoreCase), tidDll);
        }
        catch (Exception ex)
        {
            Check("浮层：设置项的默认值与存档往返不抛异常", false, ex.Message);
        }

        // ── 抢键盘失败也必须显示 ───────────────────────────────────────────
        nint hwnd = 0;
        UI.Windows.FileDialogBarWindow? bar = null;
        try
        {
            hwnd = CreateWindowExW(0, "#32770", "inputplus-fdb-keyboard", 0x80000000u /*WS_POPUP*/,
                240, 220, 560, 380, 0, 0, 0, 0);
            if (hwnd == 0)
            {
                Check("浮层：抢键盘自检对话框建不出来（跳过）", true, "CreateWindowEx 返回 0");
                return;
            }

            bar = new UI.Windows.FileDialogBarWindow();
            bar.WarmUp();

            var info = new InputPlus.Core.FileDialog.DialogWindowInfo
            {
                Hwnd = hwnd,
                ProcessId = (uint)Environment.ProcessId,
                ProcessName = "selftest",
                ClassName = DialogProbe.DialogClass,
                Title = "inputplus-fdb-keyboard",
            };
            DialogRect bounds = DialogNative.FrameBounds(hwnd);

            bool shown = bar.ShowFor(info, bounds, takeKeyboard: true, out string detail);
            nint barHwnd = new System.Windows.Interop.WindowInteropHelper(bar).Handle;
            bool focusOurs = DialogFocusLadder.FocusIsOurs(barHwnd);
            InputPlus.Core.CoreLog.Info($"[浮层键盘] 要键盘：shown={shown} open={bar.IsOpen} "
                         + $"KeyboardTaken={bar.KeyboardTaken} 焦点在浮层={focusOurs} "
                         + $"直通={bar.UsingKeyboardHook} 原因=「{detail}」");
            /* 主日志是加密的，自检又只在 PASS 行留名字 —— 这一条单独落到数据目录的
             * 明文文件里，交付报告与复盘才有"这次到底走了哪一级"的硬证据。 */
            try
            {
                System.IO.File.AppendAllText(
                    System.IO.Path.Combine(InputPlus.Core.AppPaths.DataDir, "bar-focus-probe.txt"),
                    $"shown={shown} open={bar.IsOpen} KeyboardTaken={bar.KeyboardTaken} "
                    + $"焦点在浮层={focusOurs} 直通={bar.UsingKeyboardHook} 原因=「{detail}」"
                    + Environment.NewLine);
            }
            catch { /* 自检诊断写不进去就算了 */ }
            Check("浮层：要键盘时一定显示（抢不到也不许藏）", shown && bar.IsOpen,
                $"shown={shown} open={bar.IsOpen} 抢键盘={bar.KeyboardTaken} 原因={detail}");
            Check("浮层：显示后就能打字或给出替代通道",
                bar.KeyboardTaken || detail.Contains("退回只显示"),
                $"KeyboardTaken={bar.KeyboardTaken} detail=「{detail}」");
            /* **这条是本版的关键**：以前判据是"我是不是前台"，于是"前台是浮层、焦点在对话框"
             * 也算成功（用户现场：字全进了文件名框）。现在只要 It's taken，就必须真的拿到焦点
             * 或明确改用直通，二者必居其一。 */
            Check("浮层：接管键盘后焦点必须真的在浮层上（或已启用直通）",
                !bar.KeyboardTaken || focusOurs || bar.UsingKeyboardHook,
                $"KeyboardTaken={bar.KeyboardTaken} 焦点在浮层={focusOurs} 直通={bar.UsingKeyboardHook} 原因=「{detail}」");

            /* 关掉"接管键盘"这条（设置里取消勾选）时，只显示不抢焦点仍然要能显示。 */
            bar.HideBar();
            bool shown2 = bar.ShowFor(info, bounds, takeKeyboard: false, out string detail2);
            Check("浮层：不接管键盘时照样显示", shown2 && bar.IsOpen && !bar.KeyboardTaken,
                $"shown={shown2} open={bar.IsOpen} 抢键盘={bar.KeyboardTaken} 原因={detail2}");
        }
        catch (Exception ex)
        {
            Check("浮层：抢键盘契约不抛异常", false, ex.Message);
        }
        finally
        {
            try { bar?.Close(); } catch { }
            if (hwnd != 0) DestroyWindow(hwnd);
        }
    }

    /// <summary>
    /// 写入一次之后，浮层**不许消失**。
    ///
    /// 现场（用户 2026-12-08）：「浮条使用一次之后它要消失了，除非我把文件名的这个
    /// 编辑框点击一下，它才会再次弹出来。」
    /// 根因在 <c>FileDialogBarService.AfterSubmit</c> 的成功分支：无条件
    /// <c>HideBar("回填成功")</c>。而回填恰好发生在"对话框就是前台"的时刻 ——
    /// 收起之后再不会有新的 EVENT_SYSTEM_FOREGROUND，也就没有人把浮层拉回来，
    /// 只能等用户去点一下对话框、凑出一个前台事件（就是他那句"点一下编辑框才回来"）。
    ///
    /// 这里钉三件事：
    ///   1. 判定"留不留"看的是**对话框是否还活着**，而不是"提交完成了"；
    ///   2. 交还键盘这件事本身不许把窗口收掉；
    ///   3. 交还键盘不许顺手清掉关键词（用户可能还要接着搜下一个）。
    /// </summary>
    private static void TestDialogBarSubmitKeepsBar()
    {
        Check("回填成功：对话框还开着 → 浮层留着（用完不消失）",
            FileDialogBarService.KeepBarAfterSubmit(true));
        Check("回填成功：对话框已关闭 → 浮层才收起",
            !FileDialogBarService.KeepBarAfterSubmit(false));

        nint hwnd = 0;
        UI.Windows.FileDialogBarWindow? bar = null;
        try
        {
            hwnd = CreateWindowExW(0, "#32770", "inputplus-fdb-submit", 0x80000000u /*WS_POPUP*/,
                260, 240, 560, 380, 0, 0, 0, 0);
            if (hwnd == 0)
            {
                Check("回填成功：自检对话框建不出来（跳过）", true, "CreateWindowEx 返回 0");
                return;
            }

            bar = new UI.Windows.FileDialogBarWindow();
            bar.WarmUp();
            var info = new DialogWindowInfo
            {
                Hwnd = hwnd,
                ProcessId = (uint)Environment.ProcessId,
                ProcessName = "selftest",
                ClassName = DialogProbe.DialogClass,
                Title = "inputplus-fdb-submit",
            };

            DialogRect bounds = DialogNative.FrameBounds(hwnd);
            bool shown = bar.ShowFor(info, bounds, takeKeyboard: true, out string detail);
            bar.SetQuery("报告");
            bar.GiveKeyboardBack();

            Check("回填成功：交还键盘之后浮层仍在屏幕上",
                shown && bar.IsOpen, $"shown={shown} open={bar.IsOpen}（{detail}）");
            Check("回填成功：交还键盘之后键盘不再归浮层",
                !bar.KeyboardTaken && !bar.UsingKeyboardHook,
                $"抢键盘={bar.KeyboardTaken} 直通={bar.UsingKeyboardHook}");
            Check("回填成功：交还键盘不清掉已经输入的关键词",
                bar.QueryText == "报告", $"「{bar.QueryText}」");
        }
        catch (Exception ex)
        {
            Check("回填成功：浮层保留契约不抛异常", false, ex.Message);
        }
        finally
        {
            try { bar?.Close(); } catch { }
            if (hwnd != 0) DestroyWindow(hwnd);
        }
    }

    /// <summary>
    /// 浮条菜单的「点了有没有反应」：行 → ActionRequested 这条链必须真的通。
    ///
    /// 用户报「浮条设置里那个打开…对话框设置，点了没反应」时，第一步要分清是
    /// 点击没到行、还是动作没接到宿主。这条用例把窗口建出来（不显示）、
    /// 把菜单填进去、按序号激活第二行，断言发出来的确实是 OpenSettings。
    /// </summary>
    private static void TestDialogBarMenuActions()
    {
        try
        {
            var bar = new UI.Windows.FileDialogBarWindow();
            var fired = new List<QuickSwitchAction>();
            bar.ActionRequested += a => fired.Add(a);

            bar.ShowMenuOverlay();
            Check("浮条菜单：四行都在", bar.OverlayRowCount == 4, bar.OverlayRowCount.ToString());
            CheckEqual("浮条菜单：第一行是切换文件夹", bar.OverlayRowTitleForTest(0),
                QuickSwitchCatalog.Menu()[0].Title);
            CheckEqual("浮条菜单：第二行是设置", bar.OverlayRowTitleForTest(1), QuickSwitchCatalog.Menu()[1].Title);

            bool activated = bar.ActivateOverlayRowForTest(1);
            Check("浮条菜单：第二行能被激活", activated);
            Check("浮条菜单：设置行发出 OpenSettings",
                fired.Count == 1 && fired[0] == QuickSwitchAction.OpenSettings,
                fired.Count == 0 ? "什么都没发出来" : string.Join(",", fired));

            /* 隐藏子菜单也要能走通（「隐藏此搜索栏」的第二级）。 */
            fired.Clear();
            bar.ShowHideOverlay();
            Check("浮条隐藏菜单：三行都在", bar.OverlayRowCount == 3, bar.OverlayRowCount.ToString());
            Check("浮条隐藏菜单：第一行能激活并发出 HideSession",
                bar.ActivateOverlayRowForTest(0) && fired.Count == 1 && fired[0] == QuickSwitchAction.HideSession,
                fired.Count == 0 ? "什么都没发出来" : string.Join(",", fired));

            bar.CloseOverlay(focusInput: false);
        }
        catch (Exception ex)
        {
            Check("浮条菜单：行 → 动作链路", false, ex.Message);
        }
    }

    private static void TestDialogBarAnchorGeometry()
    {
        var work = new DialogRect(0, 0, 1920, 1080);
        var frame = new DialogRect(100, 100, 900, 700);
        DialogRect below = DialogBarAnchor.GetTargetRect(frame, work, 480, 44, out BarPlacement p1);
        CheckEqual("锚点：下方够时贴下沿", p1, BarPlacement.Below);
        CheckEqual("锚点：零间隙", below.Top, frame.Bottom);
        CheckEqual("锚点：居中", below.Left, 100 + (800 - 480) / 2);

        var low = new DialogRect(100, 800, 900, 1070);
        DialogRect above = DialogBarAnchor.GetTargetRect(low, work, 480, 44, out BarPlacement p2);
        CheckEqual("锚点：下方不够时翻上方", p2, BarPlacement.Above);
        CheckEqual("锚点：上方零间隙", above.Bottom, low.Top);

        var left = new DialogRect(-100, 100, 300, 700);
        DialogRect clamped = DialogBarAnchor.GetTargetRect(left, work, 800, 44, out _);
        CheckEqual("锚点：负坐标夹到工作区", clamped.Left, 0);

        var wideFrame = new DialogRect(0, 100, 4000, 700);
        DialogRect wide = DialogBarAnchor.GetTargetRect(wideFrame, work, 1200, 44, out _);
        Check("锚点：超宽不越界", wide.Right <= work.Right && wide.Left >= work.Left);

        var dpiFrame = new DialogRect(300, 200, 1300, 1200);
        var dpiWork = new DialogRect(0, 0, 2560, 1440);
        DialogRect dpi = DialogBarAnchor.GetTargetRect(dpiFrame, dpiWork, 600, 88, out BarPlacement p3);
        CheckEqual("锚点：高 DPI 尺寸/翻转仍按物理像素", p3, BarPlacement.Below);
        CheckEqual("锚点：高 DPI 零间隙", dpi.Top, dpiFrame.Bottom);
    }

    private static void TestQuickSwitchCatalog()
    {
        string dir = Path.Combine(Path.GetTempPath(), "ip-qs-catalog-" + Environment.ProcessId);
        try
        {
            string folder = Directory.CreateDirectory(Path.Combine(dir, "收藏 目录")).FullName;
            var options = new InputPlus.Core.Settings.FileDialogBarOptions();

            Check("QuickSwitch 收藏：新增成功", QuickSwitchCatalog.AddFavorite(options, folder, out string error), error);
            Check("QuickSwitch 收藏：重复目录被拒绝", !QuickSwitchCatalog.AddFavorite(options, folder, out _));
            Check("QuickSwitch 收藏：列表有一条", QuickSwitchCatalog.Favorites(options.Favorites).Count == 1);
            Check("QuickSwitch 收藏：名称取目录名", options.Favorites[0].Name.Length > 0);

            var menu = QuickSwitchCatalog.Menu();
            Check("QuickSwitch 菜单：四个入口", menu.Count == 4);
            Check("QuickSwitch 菜单：含切换文件夹", menu.Any(r => r.Action == QuickSwitchAction.RevealExplorerFolder));
            Check("QuickSwitch 菜单：含设置", menu.Any(r => r.Action == QuickSwitchAction.OpenSettings));
            Check("QuickSwitch 菜单：含隐藏子菜单", menu.Any(r => r.Action == QuickSwitchAction.ShowHideMenu));
            Check("QuickSwitch 菜单：含关闭", menu.Any(r => r.Action == QuickSwitchAction.CloseBar));

            var hide = QuickSwitchCatalog.HideMenu();
            Check("QuickSwitch 隐藏：三种语义", hide.Count == 3
                && hide.Any(r => r.Action == QuickSwitchAction.HideSession)
                && hide.Any(r => r.Action == QuickSwitchAction.HideProcess)
                && hide.Any(r => r.Action == QuickSwitchAction.HideGlobal));
        }
        finally
        {
            try { Directory.Delete(dir, true); } catch (Exception ex) { InputPlus.Core.CoreLog.Swallow(ex, "清理 QuickSwitch 目录自检"); }
        }
    }

    private static void TestQuickSwitchHistory()
    {
        string dir = Path.Combine(Path.GetTempPath(), "ip-qs-history-" + Environment.ProcessId);
        try
        {
            Directory.CreateDirectory(dir);
            string a = Directory.CreateDirectory(Path.Combine(dir, "a")).FullName;
            string b = Directory.CreateDirectory(Path.Combine(dir, "b")).FullName;

            QuickSwitchHistory.ResetForTest();
            QuickSwitchHistory.StorePathForTest = Path.Combine(dir, "history.json");
            QuickSwitchHistory.Clear();
            Check("QuickSwitch 历史：清空后为空", QuickSwitchHistory.Top(20).Count == 0);

            QuickSwitchHistory.Record(a);
            QuickSwitchHistory.Record(a);
            var one = QuickSwitchHistory.Top(20);
            Check("QuickSwitch 历史：重复目录只保留一条", one.Count == 1);
            Check("QuickSwitch 历史：频次累计", one.Count == 1 && one[0].Uses >= 2);
            Check("QuickSwitch 历史：路径正确", one.Count == 1 && string.Equals(one[0].Path, a.TrimEnd('\\'), StringComparison.OrdinalIgnoreCase));

            QuickSwitchHistory.Record(b);
            var two = QuickSwitchHistory.Top(20);
            Check("QuickSwitch 历史：最新目录排第一", two.Count == 2 && string.Equals(two[0].Path, b.TrimEnd('\\'), StringComparison.OrdinalIgnoreCase));

            QuickSwitchHistory.Clear();
            Check("QuickSwitch 历史：清空只清展示缓存", QuickSwitchHistory.Top(20).Count == 0);
            Check("QuickSwitch 历史：缓存文件写入", File.Exists(Path.Combine(dir, "history.json")));
        }
        finally
        {
            QuickSwitchHistory.ResetForTest();
            try { Directory.Delete(dir, true); } catch (Exception ex) { InputPlus.Core.CoreLog.Swallow(ex, "清理 QuickSwitch 历史自检"); }
        }
    }

    private static DialogChild Child(string cls, int id = 0, string text = "")
        => new(0x1000 + id, cls, id, text, true);

    private static void TestDialogClassifyRules()
    {
        // a) Vista+ 文件对话框（2026-12-02 起必须带文件名框）
        var vista = DialogClassifier.Classify("#32770", new[]
        {
            Child("DirectUIHWND"), Child("CtrlNotifySink"), Child("Edit", 0x47C), Child("Static", 0x442, "文件名(&N):"),
        });
        CheckEqual("判型 a：DirectUIHWND → FileDialog", vista.Kind, DialogKind.FileDialog);
        CheckEqual("判型 a：家族 VistaDialog", vista.Family, DialogFamily.VistaDialog);
        Check("判型 a：要挂浮层", vista.WantsBar);

        /* ★ 2026-12-02 现场：浮层跑到别的窗口上 —— 那些是 DirectUI 任务框，
         * 同样有 DirectUIHWND + CtrlNotifySink，只是**没有文件名框**。 */
        var taskDialog = DialogClassifier.Classify("#32770", new[] { Child("DirectUIHWND"), Child("CtrlNotifySink") });
        CheckEqual("判型 a：DirectUIHWND 但没有文件名框 → Unknown", taskDialog.Kind, DialogKind.Unknown);
        Check("判型 a：任务对话框不挂浮层", !taskDialog.WantsBar);

        /* 文件夹选择器同样是 DirectUI + SHELLDLL_DefView，没有文件名框：
         * 必须掉到 c) 的文件夹分支，不能变成 Unknown。
         * ★ 2026-12-03 起 c) 还要求一个可见的确认按钮（见 Geek 现场用例）。 */
        var modernFolder = DialogClassifier.Classify("#32770",
            new[] { Child("DirectUIHWND"), Child("SHELLDLL_DefView"), Child("SysTreeView32"), Child("Button", 1, "选择文件夹") });
        CheckEqual("判型 a→c：DirectUI 文件夹选择器 → FolderDialog", modernFolder.Kind, DialogKind.FolderDialog);

        var vista2 = DialogClassifier.Classify("#32770", new[] { Child("SHELLDLL_DefView"), Child("Edit", 0x47C) });
        CheckEqual("判型 a：SHELLDLL_DefView + 文件名框也算 Vista", vista2.Family, DialogFamily.VistaDialog);

        // b) 老式 comdlg32
        var legacy = DialogClassifier.Classify("#32770", new[] { Child("ComboBoxEx32"), Child("Edit") });
        CheckEqual("判型 b：ComboBoxEx32+Edit → 老式", legacy.Family, DialogFamily.LegacyDialog);
        CheckEqual("判型 b：仍是 FileDialog", legacy.Kind, DialogKind.FileDialog);

        // c) 文件夹对话框（真家族都带可见的确认按钮 IDOK=1）
        var folder = DialogClassifier.Classify("#32770", new[] { Child("ShellNameSpace Control"), Child("Button", 1, "确定") });
        CheckEqual("判型 c：ShellNameSpace Control + 确认按钮 → FolderDialog", folder.Kind, DialogKind.FolderDialog);
        var folder2 = DialogClassifier.Classify("#32770", new[] { Child("SysTreeView32"), Child("Button", 1, "确定") });
        CheckEqual("判型 c：SysTreeView32 + 确认按钮 → FolderDialog", folder2.Family, DialogFamily.FolderPicker);

        /* ★ 2026-12-03 现场：geek64.exe 1.5.3.170 的「正在扫描残留…／未发现残留痕迹。」
         * 是 #32770 + SysTreeView32（用来列残留项）+ Button id=3「完成」(隐藏) + Button 0x04C7「关闭」。
         * 它没有任何选择文件夹的功能，以前被 c) 判成 FolderDialog 挂了浮层。 */
        var geekScan = DialogClassifier.Classify("#32770", new[]
        {
            Child("ScrollBar", 0x7FFF), Child("SysTreeView32", 0x0472),
            Child("msctls_progress32", 0x0476), Child("Button", 3, "完成"), Child("Button", 0x04C7, "关闭"),
        });
        CheckEqual("判型 c：Geek 扫描框（树但没有确认按钮）→ Unknown", geekScan.Kind, DialogKind.Unknown);
        Check("判型 c：Geek 扫描框不挂浮层", !geekScan.WantsBar, geekScan.Reason);
        Check("判型 c：理由里说清缺确认按钮", geekScan.Reason.Contains("确认按钮"), geekScan.Reason);

        // d) 资源管理器：占位，不挂
        var explorer = DialogClassifier.Classify("CabinetWClass", new[] { Child("SHELLDLL_DefView") });
        CheckEqual("判型 d：CabinetWClass → ExplorerWindow", explorer.Kind, DialogKind.ExplorerWindow);
        Check("判型 d：资源管理器不挂浮层", !explorer.WantsBar);

        // e) 其它
        var unknown = DialogClassifier.Classify("#32770", new[] { Child("Edit"), Child("Button") });
        CheckEqual("判型 e：裸 #32770 + Edit → Unknown", unknown.Kind, DialogKind.Unknown);
        Check("判型 e：Unknown 不挂浮层", !unknown.WantsBar);
        var notDialog = DialogClassifier.Classify("Notepad", Array.Empty<DialogChild>());
        CheckEqual("判型 e：非 #32770 → Unknown", notDialog.Kind, DialogKind.Unknown);

        // 顺序：同时有 SysTreeView32 与 DirectUIHWND 时必须先判文件对话框
        var both = DialogClassifier.Classify("#32770",
            new[] { Child("SysTreeView32"), Child("DirectUIHWND"), Child("CtrlNotifySink"), Child("Edit", 0x47C) });
        CheckEqual("判型顺序：Vista 优先于 Folder", both.Kind, DialogKind.FileDialog);

        // 判型不看 exe：同一组控件，进程名不同结果必须一致
        CheckEqual("判型与进程名无关：wechat.exe", DialogClassifier.Classify("#32770", new[] { Child("DirectUIHWND"), Child("CtrlNotifySink"), Child("Edit", 0x47C) }).Kind, DialogKind.FileDialog);
        CheckEqual("判型与进程名无关：notepad.exe", DialogClassifier.Classify("#32770", new[] { Child("DirectUIHWND"), Child("CtrlNotifySink"), Child("Edit", 0x47C) }).Kind, DialogKind.FileDialog);
    }

    private static void TestDialogPolicySwitches()
    {
        var info = new DialogWindowInfo
        {
            Hwnd = 0x1234,
            ProcessName = "wechat.exe",
            ClassName = "#32770",
            Title = "打开",
        };
        var ok = DialogClassifier.Classify("#32770", new[] { Child("DirectUIHWND"), Child("CtrlNotifySink"), Child("Edit", 0x47C) });
        var types = new Dictionary<string, bool>(StringComparer.OrdinalIgnoreCase)
        {
            [DialogTypeKeys.FileDialog] = true,
        };

        Check("开关：全开时挂", DialogPolicy.ShouldAttach(info, ok, true, types, Array.Empty<string>(), out _));

        bool on = DialogPolicy.ShouldAttach(info, ok, false, types, Array.Empty<string>(), out string r1);
        Check("开关：总开关关闭 → 不挂", !on);
        Check("开关：理由写明总开关", r1.Contains("总开关"), r1);

        types[DialogTypeKeys.FileDialog] = false;
        bool byType = DialogPolicy.ShouldAttach(info, ok, true, types, Array.Empty<string>(), out string r2);
        Check("开关：类型开关关闭 → 不挂", !byType);
        Check("开关：理由写明类型", r2.Contains(DialogTypeKeys.FileDialog), r2);
        types[DialogTypeKeys.FileDialog] = true;

        bool byProc = DialogPolicy.ShouldAttach(info, ok, true, types, new[] { "WeChat.exe" }, out string r3);
        Check("开关：进程禁用（大小写不敏感）→ 不挂", !byProc);
        Check("开关：理由写明进程", r3.Contains("wechat.exe", StringComparison.OrdinalIgnoreCase), r3);

        var notepad = new DialogWindowInfo
        {
            Hwnd = info.Hwnd,
            ProcessName = "notepad.exe",
            ClassName = info.ClassName,
            Title = info.Title,
        };
        bool otherProc = DialogPolicy.ShouldAttach(notepad, ok, true, types, new[] { "wechat.exe" }, out _);
        Check("开关：禁用别的进程不影响自己", otherProc);

        bool unknown = DialogPolicy.ShouldAttach(
            info, DialogClassification.Unknown, true, types, Array.Empty<string>(), out _);
        Check("开关：Unknown 永不挂", !unknown);
    }

    /// <summary>造一个真 #32770 + Edit 子窗口，验证探针能读到类名/控件 ID/文本。</summary>
    private static void TestDialogProbeRealWindow()
    {
        nint hwnd = 0, edit = 0;
        try
        {
            hwnd = CreateWindowExW(0, "#32770", "inputplus-fdb-probe", 0x80000000u /*WS_POPUP*/,
                0, 0, 300, 200, 0, 0, 0, 0);
            if (hwnd == 0)
            {
                Check("探针：自检窗口建不出来（跳过真实窗口断言）", true, "CreateWindowEx 返回 0");
                return;
            }

            edit = CreateWindowExW(0, "Edit", "hello", 0x50000000u /*WS_CHILD|WS_VISIBLE*/,
                10, 10, 100, 20, hwnd, 0x047C, 0, 0);

            string cls = DialogNative.ClassOf(hwnd);
            CheckEqual("探针：类名读回 #32770", cls, "#32770");

            var children = DialogProbe.Children(hwnd);
            Check("探针：枚举到子窗口", children.Count >= 1, $"实际 {children.Count} 个");
            var found = children.FirstOrDefault(c => string.Equals(c.ClassName, "Edit", StringComparison.OrdinalIgnoreCase));
            Check("探针：子窗口类名为 Edit", found != null);
            CheckEqual("探针：子窗口控件 ID", found?.ControlId ?? 0, 0x047C);
            CheckEqual("探针：子窗口文本", found?.Text ?? "", "hello");

            string report = DialogProbe.Describe(hwnd);
            Check("探针：报告含类名", report.Contains("#32770"));
            Check("探针：报告含控件 ID", report.Contains("0x047C"));

            var verdict = DialogClassifier.Classify("#32770", children);
            CheckEqual("探针：裸 Edit 判为 Unknown", verdict.Kind, DialogKind.Unknown);

            string full = DialogProbe.ClassifyAndDescribe(hwnd);
            Check("探针：一键报告含判型结论", full.Contains("判型："));
        }
        catch (Exception ex)
        {
            Check("探针：真实窗口断言未抛异常", false, ex.Message);
        }
        finally
        {
            if (edit != 0) DestroyWindow(edit);
            if (hwnd != 0) DestroyWindow(hwnd);
        }
    }

    private static void TestDialogWatcherDebounce()
    {
        nint hwnd = 0;
        var w = new FileDialogWatcher();
        try
        {
            hwnd = CreateWindowExW(0, "#32770", "inputplus-fdb-watch", 0x80000000u,
                0, 0, 200, 120, 0, 0, 0, 0);
            if (hwnd == 0)
            {
                Check("监听：自检窗口建不出来（跳过去抖断言）", true);
                return;
            }

            int appeared = 0;
            w.Appeared += _ => appeared++;

            w.Track(hwnd);
            CheckEqual("监听：首次发现触发一次", appeared, 1);
            CheckEqual("监听：跟踪数 1", w.TrackedCount, 1);

            w.Track(hwnd);          // 500ms 内重复 → 必须被去抖
            CheckEqual("监听：500ms 内重复事件被去抖", appeared, 1);
            CheckEqual("监听：去抖后跟踪数仍为 1", w.TrackedCount, 1);

            var info = FileDialogWatcher.Describe(hwnd);
            Check("监听：能取到窗口信息", info != null);
            CheckEqual("监听：进程名是自身", info?.ProcessId ?? 0, (uint)Environment.ProcessId);

            w.Forget(hwnd);
            CheckEqual("监听：Forget 后跟踪归零", w.TrackedCount, 0);

            // 非 #32770 不该进来
            nint plain = CreateWindowExW(0, "STATIC", "inputplus-fdb-plain", 0x80000000u,
                0, 0, 100, 100, 0, 0, 0, 0);
            if (plain != 0)
            {
                int before = appeared;
                w.Track(plain);
                CheckEqual("监听：非 #32770 不跟踪", appeared, before);
                DestroyWindow(plain);
            }
        }
        catch (Exception ex)
        {
            Check("监听：断言未抛异常", false, ex.Message);
        }
        finally
        {
            w.Dispose();
            if (hwnd != 0) DestroyWindow(hwnd);
        }
    }

    /// <summary>搜索侧的纯逻辑：query plan（搜索词 + 目录/文件过滤）不依赖窗口。</summary>
    private static void TestDialogSearchQueryPlan()
    {
        var plan = DialogSearchQuery.Create("报表", DialogScope.All);
        Check("搜索：保留关键词", plan.Keyword == "报表");
        CheckEqual("搜索：默认不限类型", plan.Scope, DialogScope.All);

        CheckEqual("搜索：按 Tab 切到文件夹", DialogSearchQuery.NextScope(DialogScope.All), DialogScope.Folders);
        CheckEqual("搜索：再切到文件", DialogSearchQuery.NextScope(DialogScope.Folders), DialogScope.Files);
        CheckEqual("搜索：再切回全部", DialogSearchQuery.NextScope(DialogScope.Files), DialogScope.All);

        Check("搜索：文件名高亮取首个匹配", DialogSearchQuery.Highlight("季度报表.xlsx", "报表") is { Length: > 0 });
        Check("搜索：空关键词不高亮", DialogSearchQuery.Highlight("季度报表.xlsx", "") == null);
    }

    /// <summary>记录层：成功回填写一行 JSONL，空查询靠它给"最近在此类对话框选过的项"。</summary>
    private static void TestDialogRecorder()
    {
        string dir = Path.Combine(Path.GetTempPath(), "ip-fdb-recorder", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        string store = Path.Combine(dir, "dialog-history.jsonl");
        try
        {
            DialogRecorder.StorePathForTest = store;
            Check("记录：临时库路径生效", DialogRecorder.StorePath == store, DialogRecorder.StorePath);

            DialogRecorder.Record(new DialogSelection(@"C:\Temp\报表.xlsx", false, "报表.xlsx"), "WeChat.exe", BackfillRoute.Uia);
            DialogRecorder.Record(new DialogSelection(@"C:\Temp\附件", true, "附件"), "msedge.exe", BackfillRoute.Keyboard);
            DialogRecorder.Record(new DialogSelection(@"C:\Temp\附件", true, "附件"), "notepad.exe", BackfillRoute.Keyboard);

            Check("记录：文件已落盘", File.Exists(store));
            CheckEqual("记录：只留最近 200 条以内的三条", DialogRecorder.Recent(10).Count, 3);

            var recent = DialogRecorder.RecentSelections(10);
            CheckEqual("记录：空态列表按路径去重", recent.Count, 2);
            CheckEqual("记录：最新的排最前", recent[0].DisplayName, "附件");
            CheckEqual("记录：去重后保留文件夹类型", recent[0].IsFolder, true);
            Check("记录：空态项带来源标签", recent.All(r => r.Source == "最近"), string.Join(",", recent.Select(r => r.Source)));

            string line = File.ReadAllLines(store).FirstOrDefault() ?? "";
            Check("记录：JSONL 含 surface 字段", line.Contains("file_dialog:wechat.exe"), line);
            Check("记录：不记录文件内容（只有元数据字段）", !line.Contains("Content"), line);
        }
        catch (Exception ex)
        {
            Check("记录：断言未抛异常", false, ex.Message);
        }
        finally
        {
            DialogRecorder.ClearForTest();
            DialogRecorder.StorePathForTest = null;
            try { Directory.Delete(dir, true); } catch { }
        }
    }

    /// <summary>搜索提供者：空查询必须走记录层，且受条数上限约束；非空查询不能抛。</summary>
    private static void TestDialogSearchProvider()
    {
        string dir = Path.Combine(Path.GetTempPath(), "ip-fdb-provider", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        string store = Path.Combine(dir, "dialog-history.jsonl");
        try
        {
            DialogRecorder.StorePathForTest = store;
            DialogRecorder.Record(new DialogSelection(@"C:\Temp\甲.txt", false, "甲.txt"), "notepad.exe", BackfillRoute.Keyboard);
            DialogRecorder.Record(new DialogSelection(@"C:\Temp\乙.txt", false, "乙.txt"), "notepad.exe", BackfillRoute.Keyboard);

            var provider = new DialogSearchProvider(() => new InputPlus.Core.Settings.AppSettings());
            var empty = provider.Search(DialogSearchQuery.Create("", DialogScope.All), 200);
            CheckEqual("搜索提供者：空查询取记录层两条", empty.Count, 2);
            CheckEqual("搜索提供者：空查询第一条是最新项", empty.Items[0].DisplayName, "乙.txt");

            /* 空查询只读记录层：绝不能为了"最近使用"把 400MB 的索引拉起来。
             * 这一条钉的是"索引按需打开"的代价边界，不是实现细节。 */
            CheckEqual("搜索提供者：空查询不唤醒文件索引", provider.WakeCount, 0);

            var limited = provider.Search(DialogSearchQuery.Create("", DialogScope.All), 1);
            CheckEqual("搜索提供者：limit 生效", limited.Count, 1);

            var keyword = provider.Search(DialogSearchQuery.Create("不存在的关键词zzz", DialogScope.All), 20);
            Check("搜索提供者：查无结果返回空列表而不是 null", keyword.Items != null);

            /* ★ v1.7.106 的两条红线。
             * ① 非空查询必须去"叫醒"索引 —— 索引是按需打开的，不叫就恒为 0 条，
             *    浮层里搜什么都说没有（这正是用户报的那个 bug）。
             * ② 一条都没有时**必须**给一句原因：自检进程不建索引，所以这里一定是
             *    "索引没就绪"而不是"没有这个文件"。以前这句话被丢在搜索层内部，
             *    浮层只能写"没有匹配的结果"，跟真的搜不到长得一模一样。 */
            Check("搜索提供者：非空查询会唤醒文件索引", provider.WakeCount >= 1, provider.WakeCount.ToString());
            Check("搜索提供者：没结果时必须给出原因", keyword.Note.Length > 0, keyword.Note);
            Check("搜索提供者：索引没就绪时原因必须提到索引",
                  InputPlus.Core.Qbar.QbarIndex.Ready || keyword.Note.Contains("索引"), keyword.Note);
            /* 自检进程是"等也没用"那一档（QbarIndex.CannotStart）：这时不许挂重查定时器，
             * 否则每敲一个字符都要空转 10 秒。 */
            Check("搜索提供者：等也没用时不许标成待重查", !keyword.IndexPending, keyword.Note);
        }
        catch (Exception ex)
        {
            Check("搜索提供者：断言未抛异常", false, ex.Message);
        }
        finally
        {
            DialogRecorder.ClearForTest();
            DialogRecorder.StorePathForTest = null;
            try { Directory.Delete(dir, true); } catch { }
        }
    }

    private static void TestDialogHotkeyValidation()
    {
        Check("热键：Ctrl+Alt+F 合法", FileDialogBarService.TryValidateHotkey("Ctrl+Alt+F", out string normalized), normalized);
        CheckEqual("热键：写法规范化", normalized, "Ctrl+Alt+F");
        Check("热键：乱写被判非法", !FileDialogBarService.TryValidateHotkey("这不是热键", out _));
        Check("热键：空串等于关闭（不算非法）", !FileDialogBarService.TryValidateHotkey("", out _));
    }
}