using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Windows;
using System.Windows.Threading;

using InputPlus.Core;
using InputPlus.Core.Bar;
using InputPlus.UI.Controls;
using InputPlus.UI.Windows;

namespace InputPlus.UI;

/// <summary>
/// 「更多引擎」面板的性能基准（v1.8.16 / PRD P0-8 / 设计 §6.4）。
///
/// ## 为什么必须是一个可复现的入口，而不是一次人工计时
///
/// P0-8 的四条红线（首屏 ≤200ms / 换类 ≤100ms / 每字符 ≤60ms / 内存 ≤30MB）如果
/// 只在一台机器上被人掐着表看过一次，那它下个版本就会悄悄退回去 ——
/// 面板是**最容易被"多加一行装饰"拖慢**的那种界面：一屏四十多颗格子、
/// 每颗三个绑定、图标还要分几批解。
///
/// 所以这里做成命令行入口：<c>InputPlus.exe --panel-bench 12</c>。
/// 数字不达标时**如实打印不达标的项**，不改验收线，也不靠"少显示几条"达标 ——
/// 后者是最容易做、也最自欺的那种"优化"。
///
/// ## 四项数字分别怎么量
///
/// <list type="number">
///   <item><b>冷开首屏</b>：每次 <c>new BarGridWindow</c> → <c>Show()</c> →
///     <c>UpdateLayout()</c> → 排空 <see cref="DispatcherPriority.Render"/>。
///     量的是"条子弹出来、第一口气看得见"的那一段；图标是两段式的，
///     不在这一段里（设计 §3.1.2）。</item>
///   <item><b>切大类</b>：走真实的胶囊点击路径（<c>OnPillClick</c>），
///     含筛选 + 重切行 + 列表重建 + 布局。</item>
///   <item><b>逐字符搜索</b>：往搜索框写 1~8 个字符，每个字符都含
///     <c>TextChanged → ApplyPanelFilter → UpdateLayout</c>。</item>
///   <item><b>常驻内存</b>：面板开着、图标全部解完之后 强制 GC，
///     取 <c>WorkingSet64</c> 相对"面板没开"的增量。</item>
/// </list>
///
/// 前两项报 p50 / p95（中位数看手感、p95 看守门狗），逐字符报每个长度的最大值
/// （打字卡顿是"最慢的那一下"被感知到的，不是平均值）。
/// </summary>
internal static class BarPanelBench
{
    /// <summary>首屏 p95 上限（毫秒）。PRD P0-8。</summary>
    private const double ColdOpenP95Ms = 200;

    /// <summary>切大类 p95 上限（毫秒）。</summary>
    private const double SwitchGroupP95Ms = 100;

    /// <summary>每个字符的上限（毫秒）。</summary>
    private const double PerCharMs = 60;

    /// <summary>GC 之后工作集增量的上限（MB）。</summary>
    private const double MemoryMb = 30;

    /// <summary>内存那项采几轮（噪声最大的一项，单次采样不足以下结论）。</summary>
    private const int MemoryRounds = 3;

    /// <summary>
    /// 跑完四项、打印数字、返回退出码。
    ///
    /// ## 退出码（v1.8.16 第三轮改：它现在是**门禁**，不是报告）
    ///
    /// <b>0 = 四项全在线内</b>；<b>1 = 有项超线</b>；<b>2 = 量不出来</b>（抛异常）。
    ///
    /// 以前无论达不达标都退 0，理由是"这条命令的职责是让人读到数字"。
    /// QA 指出这等于红线进不了 CI：脚本无法用它当门禁，跑红了也照样绿。
    /// 数字仍然**一个不少**地打印（也照样落盘），只是"不达标"正式变成一个失败信号。
    /// </summary>
    /// <param name="host">应用宿主（拿配置与目录）。</param>
    /// <param name="rounds">每项测量次数，小于 10 时按 10 取（p95 少于 10 个点没有意义）。</param>
    /// <returns>0 / 1 / 2。</returns>
    public static int Run(AppHost host, int rounds)
    {
        if (rounds < 10) rounds = 10;

        var log = new List<string>();
        void Line(string s)
        {
            log.Add(s);
            /* 两处都要写：Console 是"人跑一次看得见"，日志是"事后还能复读"。
             * 只写日志的话，命令行跑完是一片空白 —— 第一版就是这样，数字全在
             * app.log 里，而 app.log 是密文（CLP2: 开头），等于没写。 */
            try { Console.Out.WriteLine(s); } catch { }
            CoreLog.Info("[panel-bench] " + s);
        }

        try
        {
            Line("== 更多引擎面板基准（v1.8.16 / P0-8）==");
            Line("次数 " + rounds + " / 主题 " + Theme.ThemeManager.Current + " / 引擎 " + BarCatalog.Everything.Count + " 条");

            /* ── 1. 冷开首屏 ── */
            /* 前两次只热 JIT 与 BAML：真实会话里第二次开面板本来就复用了这两样，
             * 把第一次的 100ms 级 JIT 算进 p50 会让这条线永远红，而那并不是用户的问题。 */
            for (int i = 0; i < 2; i++)
            {
                BarGridWindow warm = OpenWindow(host);
                warm.Close();
            }

            var coldOpen = new List<double>(rounds);
            for (int i = 0; i < rounds; i++)
            {
                var sw = Stopwatch.StartNew();
                BarGridWindow coldWin = new BarGridWindow(host, "基准用的选中文字");
                coldWin.WindowStartupLocation = WindowStartupLocation.Manual;
                coldWin.Left = -32000;
                coldWin.Top = -32000;
                coldWin.ShowInTaskbar = false;
                coldWin.Show();
                coldWin.UpdateLayout();
                FlushRender();
                sw.Stop();
                coldOpen.Add(sw.Elapsed.TotalMilliseconds);
                coldWin.Close();
            }

            /* ── 2. 切大类 + 3. 逐字符搜索（同一个窗口，免得把建窗成本混进去）── */
            var switchGroup = new List<double>(rounds * 4);
            var perChar = new List<double>(8);
            int minHits = int.MaxValue;
            string probe = LongestName();

            BarGridWindow win = OpenWindow(host);
            try
            {
                /* 先划一遍 4 个大类，把"第一次切到某一类"的懒惰成本走掉（真实用户
                 * 第二下点胶囊时遇到的就不再是冷启动）。 */
                BarEngineGroup?[] groups =
                {
                    BarEngineGroup.Web, BarEngineGroup.App, BarEngineGroup.Hotkey, null,
                };
                foreach (BarEngineGroup? g in groups)
                {
                    win.BenchSelectGroup(g);
                    win.UpdateLayout();
                }

                for (int i = 0; i < rounds; i++)
                {
                    foreach (BarEngineGroup? g in groups)
                    {
                        var sw = Stopwatch.StartNew();
                        win.BenchSelectGroup(g);
                        win.UpdateLayout();
                        FlushRender();
                        sw.Stop();
                        switchGroup.Add(sw.Elapsed.TotalMilliseconds);
                        if (win.BenchViewCount < minHits) minHits = win.BenchViewCount;
                    }
                }

                /* 探针用的是**最长的那条引擎名**的前 8 个字：短名字凑不到 8 个字符，
                 * 而换成"aa"这种无命中词会让筛选走一条几乎不建行的快路径 ——
                 * 那样的数字好看但没用（PRD 红线 5：不许靠少显示条目达标）。 */
                int usable = Math.Min(8, probe.Length);
                if (usable <= 0)
                {
                    Line("!! 目录里没有可用的引擎名，逐字符搜索跳过");
                }
                else
                {
                    for (int k = 1; k <= usable; k++)
                    {
                        string q = probe.Substring(0, k);

                        /* 每个长度量 rounds 次取最大值：打字卡顿是"最慢那一下"
                         * 被人感觉到的，平均值会把一次 80ms 的抖动摊平掉。 */
                        double worst = 0;
                        for (int i = 0; i < rounds; i++)
                        {
                            var sw = Stopwatch.StartNew();
                            win.BenchSetQuery(q);
                            win.UpdateLayout();
                            FlushRender();
                            sw.Stop();
                            if (sw.Elapsed.TotalMilliseconds > worst) worst = sw.Elapsed.TotalMilliseconds;
                        }
                        perChar.Add(worst);
                        Line("  字符 " + k + "「" + q + "」 最慢 " + F1(worst) + " ms / 命中 " + win.BenchViewCount);
                    }

                    /* ── 归因：把"最慢那一下"拆开看它到底新建了什么 ──
                     * 光有毫秒数定不了责：可能是模板把行内容提前建全（数据侧），
                     * 也可能是 ItemsSource 整体替换触发了全量重测 + GC（布局侧）。
                     * 两者的改法完全不同，所以这里把三样东西数出来。 */
                    DiagnoseFirstChar(win, probe, Line);
                }
            }
            finally
            {
                win.Close();
            }

            /* ── 4. 常驻内存 ──
             *
             * 量 3 轮而不是 1 轮：这一项的噪声比前三项大一个量级（QA 实测跨运行
             * −3.9 / +0.5 / +17.2），单次采样既可能把红的量成绿、也可能把绿的量成红。
             * 判定按**本轮最坏值**，同时把三次都打出来，让波动自己可见 ——
             * 只报最好那次就是另一种"看不见的筛子"。
             *
             * 每轮都是完整的一开一关：GC → 取基线 → 开窗 → 等图标 → GC → 取峰值 → 关窗。
             * 图标在第二轮之后基本都进了 BarCatalog 的缓存，pending 会立刻归零。 */
            var memDeltas = new List<double>(MemoryRounds);
            double baselineWs = 0;
            double panelWs = 0;
            for (int round = 0; round < MemoryRounds; round++)
            {
                Gc();
                double before = WorkingSetMb();

                double during;
                BarGridWindow memWin = OpenWindow(host);
                try
                {
                    /* 等图标全部解完再量：那才是"面板开着"的常驻状态。
                     * 上限 4 秒 —— 图标解不出来（沙箱里没图）时不能卡住基准。 */
                    var wait = Stopwatch.StartNew();
                    while (memWin.BenchPendingIcons > 0 && wait.ElapsedMilliseconds < 4000)
                    {
                        FlushInput();
                        System.Threading.Thread.Sleep(16);
                    }
                    if (round == 0 && memWin.BenchPendingIcons > 0)
                    {
                        Line("  （图标仍有 " + memWin.BenchPendingIcons + " 张没解出来，内存数字偏小，如实记录）");
                    }
                    memWin.UpdateLayout();
                    Gc();
                    during = WorkingSetMb();
                }
                finally
                {
                    memWin.Close();
                }

                if (round == 0) { baselineWs = before; panelWs = during; }
                memDeltas.Add(during - before);
            }

            double memDelta = memDeltas[0];
            double memWorst = memDelta;
            foreach (double d in memDeltas) if (d > memWorst) memWorst = d;

            /* ── 打印 ── */
            Line("");
            double coldP50 = Percentile(coldOpen, 0.50);
            double coldP95 = Percentile(coldOpen, 0.95);
            Line("1) 冷开首屏    p50 " + F1(coldP50) + " ms   p95 " + F1(coldP95) + " ms   （目标 ≤" + ColdOpenP95Ms + " ms）");

            double switchP50 = Percentile(switchGroup, 0.50);
            double switchP95 = Percentile(switchGroup, 0.95);
            Line("2) 切大类      p50 " + F1(switchP50) + " ms   p95 " + F1(switchP95) + " ms   （目标 ≤" + SwitchGroupP95Ms + " ms）");

            double charMax = 0;
            foreach (double d in perChar) if (d > charMax) charMax = d;
            Line("3) 逐字符搜索  最慢 " + F1(charMax) + " ms   （" + perChar.Count + " 档，目标 ≤" + PerCharMs + " ms/字符）");

            Line("4) 常驻内存    GC 后工作集 " + Signed(memDelta) + " MB（" + F1(baselineWs) + " → " + F1(panelWs) + "）   （目标 ≤" + MemoryMb + " MB）");

            /* 三次采样与最坏值一起打 —— 判定按最坏值。 */
            var memText = new List<string>(memDeltas.Count);
            foreach (double d in memDeltas) memText.Add(Signed(d));
            Line("     " + MemoryRounds + " 轮增量 " + string.Join(" / ", memText)
                 + " MB，最坏 " + Signed(memWorst) + " MB（判定按最坏值）");

            /* 负数不是笔误：v1.8.16 第三轮把格子做成池化复用之后，开面板不再需要
             * 新造 48 颗可视树（那批内存在"上一次关窗 + GC"之后还在池子里，
             * 已经被算进基线了），于是面板的增量可以小于两次 GC 之间的噪声。
             * 这种情况读作「≈0」—— 写清楚，免得复核的人拿负数去查一个不存在的 bug。 */
            if (memWorst < 0)
            {
                Line("     （负值 = 面板的增量被格子池与 GC 回收盖住，读作「≈ 0」；见下面池子那颗数）");
            }
            Line("     （格子池此刻 " + BarCellPool.Count + " 颗 / 上限 128：复用池就是" +
                 "「开面板不再新造可视树」的兑现方式）");

            /* 性能不能靠"少显示条目"换 —— 顺便把这个前提也打出来。 */
            Line("   换类时最少命中 " + (minHits == int.MaxValue ? "n/a" : minHits.ToString()) + " 条（必须 > 0：性能不是靠少显示换的）");

            var fails = new List<string>();
            if (coldP95 > ColdOpenP95Ms)
                fails.Add("冷开首屏 p95 " + F1(coldP95) + " ms > " + F1(ColdOpenP95Ms) + " ms");
            if (switchP95 > SwitchGroupP95Ms)
                fails.Add("切大类 p95 " + F1(switchP95) + " ms > " + F1(SwitchGroupP95Ms) + " ms");
            if (charMax > PerCharMs)
            {
                int worstIndex = 0;
                for (int i = 0; i < perChar.Count; i++) if (perChar[i] > perChar[worstIndex]) worstIndex = i;
                fails.Add("逐字符搜索（字符 " + (worstIndex + 1) + "「" + probe.Substring(0, Math.Min(worstIndex + 1, probe.Length))
                          + "」）" + F1(charMax) + " ms > " + F1(PerCharMs) + " ms");
            }
            if (memWorst > MemoryMb)
                fails.Add("常驻内存 最坏 " + Signed(memWorst) + " MB > " + F1(MemoryMb) + " MB");
            if (minHits == 0) fails.Add("换类命中 0 条（性能不合法：靠少显示达标）");
            if (perChar.Count < 8) fails.Add("逐字符档数不足 8（探针名太短，" + perChar.Count + " 档）");

            Line("");
            if (fails.Count == 0)
            {
                Line("结论: 四项全在线内。");
                WriteReport(log);
                return 0;
            }

            Line("结论: 未达标 " + fails.Count + " 项 —— " + string.Join(" / ", fails));
            /* 失败摘要单独再打一遍：CI 日志里通常只截末尾几行，
             * "哪几项、实测多少、线是多少"必须能在最后几行里读到。 */
            Line("");
            Line("!! 未达标明细（实测 vs 验收线）：");
            foreach (string f in fails) Line("   · " + f);
            Line("（验收线不因结果而改；这一段的数字就是结论。退出码 1 = 有项超线。）");
            WriteReport(log);
            return 1;
        }
        catch (Exception ex)
        {
            CoreLog.Error("panel-bench 失败", ex);
            return 2;
        }
    }

    /// <summary>
    /// 把"敲第 1 个字符"那一下拆成三样可数的东西 + 两段耗时。
    ///
    /// 为什么非拆不可：同样是 135ms，<b>原因完全不同改法也完全不同</b> ——
    /// <list type="bullet">
    ///   <item>格子实例数 ≈ 命中数（203）：说明行内容在数据侧或模板里被提前建全了，
    ///     虚拟化只虚拟化了"行"这一层。改法是让行只持数据、格子交给模板按需建。</item>
    ///   <item>格子实例数 ≈ 可见行 × 列（十几行 × 4）：那时间在别处 ——
    ///     <c>ItemsSource</c> 整体替换（null 再挂新集合）会把容器与格子全拆了重建，
    ///     外加一次全量重测与可能的 GC。改法是"一次挂、只改集合内容"。</item>
    /// </list>
    /// 这段只读不动任何状态（末尾把搜索框清回空），放在计时循环之后跑，
    /// 不会污染上面那些已经采到的毫秒数。
    /// </summary>
    /// <param name="win">已经开着的面板窗口。</param>
    /// <param name="probe">探针名（取第 1 个字符）。</param>
    /// <param name="line">报告的写入口（Console + 日志 + 落盘由调用方统一）。</param>
    private static void DiagnoseFirstChar(BarGridWindow win, string probe, Action<string> line)
    {
        if (probe.Length < 1) return;

        /* 回到"面板刚开、什么都没筛"的干净状态：不清回空，量到的就是"从上一版
         * 结果切过来"，跟用户敲第一个字符的真实起点（空搜索）不是一回事。 */
        win.BenchSetQuery("");
        win.UpdateLayout();
        FlushRender();

        string q = probe.Substring(0, 1);
        BarCellTile.ResetCreated();
        PanelRowBlock.ResetCreated();
        int srcBefore = win.BenchItemsSourceSets;

        var swData = Stopwatch.StartNew();
        /* 这一句里发生的事全是同步的：TextChanged → ApplyPanelFilter →
         * 筛选 780 条 + 切行 + ItemsSource = null → 新集合 + ScrollIntoView。 */
        win.BenchSetQuery(q);
        swData.Stop();

        var swLayout = Stopwatch.StartNew();
        win.UpdateLayout();
        FlushRender();
        swLayout.Stop();

        line("");
        line("── 归因：敲下第 1 个字符「" + q + "」时到底建了什么 ──");
        line("  命中 " + win.BenchViewCount + " 条 → 行对象新建 " + PanelRowBlock.Created + " 个");
        line("  BarCellTile 新建 " + BarCellTile.Created + " 颗（应该 ≈ 可见行 × 列）");
        line("  BlockList.ItemsSource 整体替换 " + (win.BenchItemsSourceSets - srcBefore) + " 次（一次筛选正常是 2）");
        line("  列表容器已建 " + win.RealizedContainers() + " 个 / 视口 " + win.ViewportInfo());
        line("  数据侧（筛选 + 切行 + 挂源） " + F1(swData.Elapsed.TotalMilliseconds) + " ms");
        line("  布局 + 渲染                 " + F1(swLayout.Elapsed.TotalMilliseconds) + " ms");

        /* 第二层归因：把"数据侧"这 70~80ms 再拆成五段 —— 筛选 / 切行 / 拆旧源 /
         * 挂新源 / 回顶部。哪一段大，改哪一段；不然只能猜。 */
        BarGridWindow.FilterTiming t = win.LastTiming;
        line("  明细: 筛选 " + F1(t.FilterMs) + " / 切行 " + F1(t.BuildMs)
             + " / 拆旧源 " + F1(t.DetachMs) + " / 挂新源 " + F1(t.AttachMs)
             + " / 回顶部 " + F1(t.ScrollMs) + " ms");

        /* 收尾：把搜索框清空，别让后面量内存的那个窗从"带着搜索词"的状态开始。 */
        win.BenchSetQuery("");
        win.UpdateLayout();
    }

    /// <summary>
    /// 把报告落成**明文**文件：<c>&lt;数据目录&gt;\panel-bench.txt</c>。
    ///
    /// 为什么光靠 Console 不够：本程序是 WinExe，重定向输出时 <c>Console.Out</c>
    /// 并不总能拿到可用的句柄（第一版跑完 stdout 是空的，而 app.log 是 CLP2 密文）。
    /// 一份明文本文件既能让命令行跑完之后读，也能直接贴进报告。
    /// </summary>
    /// <param name="log">已经攒好的报告行。</param>
    private static void WriteReport(List<string> log)
    {
        try
        {
            string path = System.IO.Path.Combine(AppPaths.DataDir, "panel-bench.txt");
            System.IO.File.WriteAllLines(path, log, new System.Text.UTF8Encoding(false));
            string say = "报告文件: " + path;
            try { Console.Out.WriteLine(say); } catch { }
            CoreLog.Info("[panel-bench] " + say);
        }
        catch (Exception ex)
        {
            CoreLog.Swallow(ex, "panel-bench 写报告");
        }
    }

    /// <summary>建一个开在屏幕外、不进任务栏的面板窗口（出图工具用的是同一套摆位）。</summary>
    private static BarGridWindow OpenWindow(AppHost host)
    {
        var win = new BarGridWindow(host, "基准用的选中文字")
        {
            WindowStartupLocation = WindowStartupLocation.Manual,
            Left = -32000,
            Top = -32000,
            ShowInTaskbar = false,
        };
        win.Show();
        return win;
    }

    /// <summary>目录里最长的那条引擎名（逐字符搜索的探针）。</summary>
    private static string LongestName()
    {
        string best = "";
        foreach (BarEngineItem item in BarCatalog.Everything)
        {
            string name = item.Name ?? "";
            if (name.Length > best.Length) best = name;
        }
        return best;
    }

    /// <summary>
    /// 排空一次渲染优先级的队列。
    ///
    /// 只 <c>UpdateLayout()</c> 是不够的：它只把 measure/arrange 走完，
    /// 而列表容器的生成与绑定在 Render 优先级上还有一截活。少了这一步，
    /// 量出来的数字会比用户感觉到的那一下**偏小**。
    /// </summary>
    private static void FlushRender()
    {
        var frame = new DispatcherFrame();
        Dispatcher.CurrentDispatcher.BeginInvoke(DispatcherPriority.Render, new Action(() => frame.Continue = false));
        Dispatcher.PushFrame(frame);
    }

    /// <summary>排空一次输入优先级的队列（等 DispatcherTimer 的那批图标解完）。</summary>
    private static void FlushInput()
    {
        var frame = new DispatcherFrame();
        Dispatcher.CurrentDispatcher.BeginInvoke(DispatcherPriority.Input, new Action(() => frame.Continue = false));
        Dispatcher.PushFrame(frame);
    }

    /// <summary>两次回收 + 等终结器：拿到的才是"稳定态"占用，不是上一帧的垃圾。</summary>
    private static void Gc()
    {
        GC.Collect();
        GC.WaitForPendingFinalizers();
        GC.Collect();
        GC.WaitForPendingFinalizers();
    }

    /// <summary>当前进程工作集（MB）。<c>Refresh</c> 不能省 —— 不刷新拿到的是缓存值。</summary>
    private static double WorkingSetMb()
    {
        using (Process p = Process.GetCurrentProcess())
        {
            p.Refresh();
            return p.WorkingSet64 / (1024.0 * 1024.0);
        }
    }

    /// <summary>最近秩百分位（样本少时比线性插值更稳，不会给出比最大值更大的数）。</summary>
    private static double Percentile(List<double> values, double q)
    {
        if (values.Count == 0) return 0;
        var sorted = new List<double>(values);
        sorted.Sort();
        int rank = (int)Math.Ceiling(q * sorted.Count);
        if (rank < 1) rank = 1;
        if (rank > sorted.Count) rank = sorted.Count;
        return sorted[rank - 1];
    }

    /// <summary>一位小数。统一格式，方便两次运行 diff。</summary>
    private static string F1(double v) => v.ToString("0.0", System.Globalization.CultureInfo.InvariantCulture);

    /// <summary>带符号的一位小数（内存增量可能是负的，"+"/"−" 要能一眼分辨）。</summary>
    private static string Signed(double v) => (v >= 0 ? "+" : "") + F1(v);
}
