using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Imaging;
using System.IO;
using System.Linq;
using System.Text;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Threading;
using InputPlus.Core;
using InputPlus.Core.Interop;
using InputPlus.Core.Scripting;
using InputPlus.UI.Windows;

namespace InputPlus.UI;

/// <summary>
/// `--menu-diag`：附加菜单**画没画出来、点了会不会动、能不能一层层往下开** —— 一条命令钉死。
///
/// 为什么要有（2026-11-30）：用户报"附加菜单几乎完全失效"，而"没反应"至少有三种来源 ——
/// 窗口没上屏 / 上屏了但采不到 / 采到了但点是另一回事。外部截图在 200% DPI 下
/// `GetWindowRect`（虚拟化坐标）和 `BitBlt`（物理像素）不在一个坐标空间，结论会完全跑偏；
/// 所以这里在**程序自己进程里**建真窗口、采自己那块屏、再按真实判定跑一遍。
///
/// 判定那部分走窗口自己的测试钩子（`ClickForTest` / `HoverForTest`），不依赖真鼠标 ——
/// 这台机器上别的程序会把光标夹住（ClipCursor / 热角抢前台），移光标测交互必然飘。
///
/// 输出：`%TEMP%\inputplus-menu-diag\report.txt` + 每个变体一张 PNG。
/// </summary>
internal static class MenuPaintDiag
{
    private static readonly StringBuilder Log = new();
    private static string _dir = "";
    private static int _frames;

    internal static void Start()
    {
        _dir = Path.Combine(Path.GetTempPath(), "inputplus-menu-diag");
        try { Directory.CreateDirectory(_dir); } catch { }

        Log.AppendLine($"附加菜单上屏诊断  {DateTime.Now:yyyy-MM-dd HH:mm:ss}");
        Log.AppendLine($"虚拟屏幕 {SystemParameters.VirtualScreenWidth:0}x{SystemParameters.VirtualScreenHeight:0} " +
                       $"@({SystemParameters.VirtualScreenLeft:0},{SystemParameters.VirtualScreenTop:0})");
        Log.AppendLine($"主屏 {SystemParameters.PrimaryScreenWidth:0}x{SystemParameters.PrimaryScreenHeight:0} " +
                       $"ClientAreaAnimation={SystemParameters.ClientAreaAnimation} " +
                       $"RenderTier={RenderCapability.Tier >> 16}");

        RunFlat(() => RunOpenLevel1(() => RunTree(Finish)));
    }

    /// <summary>
    /// `--menu-live-test`：**实机**验收"点菜单外面就收"（v1.7.51）。
    ///
    /// 和 `--menu-diag` 的区别：这个模式走的是**完整宿主**（App.Host 已启动），
    /// 所以能走真实路径 —— `InvokeAction("attachMenu")` → `MiddleMenuOpen` →
    /// 会话 + 会话级钩子 + 监视线程；然后用一个不带 InjectionTag 的原始点击打在卡片外，
    /// 三条一起判：窗口没了 / 会话关了 / 诊断里多了一行 `outside`。
    ///
    /// 为什么必须单独一个入口：`--menu-diag` 故意不建宿主（见 App.xaml.cs 那段注释），
    /// 它测的是"窗口画没画出来"，测不到"点了会不会收"。
    /// </summary>
    internal static void StartLive()
    {
        _dir = Path.Combine(Path.GetTempPath(), "inputplus-menu-diag");
        try { Directory.CreateDirectory(_dir); } catch { }

        Log.AppendLine($"附加菜单实机验收  {DateTime.Now:yyyy-MM-dd HH:mm:ss}");
        RunOutside(() => RunMiddleToggle(() => RunReveal(Finish)));
    }

    /// <summary>
    /// 场景 3：点「打开文件所在位置」——**不建宿主窗口**，让前台保持原样
    /// （用户在 DeepSeekRuntime / 编辑器里唤出菜单就是这种状态）。
    ///
    /// 判定：菜单关掉、界面线程 5 秒内还能回 ping、动作队列没死。
    /// 这一条对应的现场：点完这一行之后整机键鼠失效、文件位置也没打开。
    /// </summary>
    private static void RunReveal(Action done)
    {
        bool finished = false;
        void Finish(Action next)
        {
            if (finished) return;
            finished = true;
            next();
        }

        try
        {
            if (App.Host == null)
            {
                Log.AppendLine("[reveal] App.Host 为空 → 结果=FAIL");
                Finish(done);
                return;
            }

            /* 光标放在屏幕中间（不改前台）：菜单会出现在这里。 */
            SetCursorPos((int)(SystemParameters.PrimaryScreenWidth * 0.5),
                         (int)(SystemParameters.PrimaryScreenHeight * 0.5));

            // attachMenu 这个动作不吃参数（ActionCatalog.cs:169 的 handler 是 `_ => …`）。
            // InvokeAction 的形参是非空 string，这里以前传 null（CS8625）；改成空串语义
            // 完全一样：InvokeAction 内部只用 IsNullOrEmpty 判过一次，别处只是把它透传给
            // handler 和日志，而 attachMenu 的 handler 连看都不看。
            App.Host.InvokeAction("attachMenu", "");

            Pump(700, () =>
            {
                try
                {
                    if (!GestureMenuWindow.TryGetOpenMenu(out GestureMenuWindow? win) || win == null)
                    {
                        Log.AppendLine("[reveal] 菜单没弹出来 → 结果=FAIL");
                        Finish(done);
                        return;
                    }

                    /* 找到「打开文件所在位置」那一行（一级里按动作 id 找）。 */
                    int index = -1;
                    for (int i = 0; i < 12; i++)
                    {
                        GestureMenuEntry? e = win.EntryForTest(0, i);
                        if (e == null) break;
                        if (string.Equals(e.Item.Action, "revealForegroundFile", StringComparison.OrdinalIgnoreCase))
                        {
                            index = i;
                            break;
                        }
                    }
                    if (index < 0)
                    {
                        Log.AppendLine("[reveal] 一级里没有「打开文件所在位置」这一行（这版菜单没给）→ SKIP");
                        Finish(done);
                        return;
                    }

                    if (!RowCenter(win, 0, index, out System.Windows.Point p))
                    {
                        Log.AppendLine("[reveal] 取不到那一行的屏幕坐标 → 结果=FAIL");
                        Finish(done);
                        return;
                    }

                    var sw = System.Diagnostics.Stopwatch.StartNew();
                    RawClick((int)p.X, (int)p.Y);
                    Log.AppendLine($"[reveal] 点「打开文件所在位置」({p.X:0},{p.Y:0}) idx={index}");

                    Pump(4000, () =>
                    {
                        /* 界面线程现在还能跑（这个回调本身就是证据）；再问一次窗口状态。 */
                        bool menuClosed = !win.IsVisible;
                        Log.AppendLine($"[reveal] 4 秒后：菜单已关={menuClosed} 会话={MenuSession.IsOpen} " +
                                       $"耗时={sw.ElapsedMilliseconds}ms " +
                                       $"结果={(menuClosed ? "PASS" : "FAIL")}");
                        Finish(done);
                    });
                }
                catch (Exception ex)
                {
                    Log.AppendLine("[reveal] 异常：" + ex.GetType().Name + " " + ex.Message);
                    Finish(done);
                }
            });
        }
        catch (Exception ex)
        {
            Log.AppendLine("[reveal] 外层异常：" + ex.GetType().Name + " " + ex.Message);
            Finish(done);
        }
    }

    /// <summary>
    /// 场景 2：菜单开着时**再按一次中键**必须关掉，而且不能被抬起重新打开。
    ///
    /// 现场（12-01 实测）：关菜单时没清 `_middleTap`，抬起那一刻
    /// `MiddleMenuOnSwallowedUp` 拿着旧记录又把菜单打开了 —— 用户体感"中键关不掉"。
    /// </summary>
    private static void RunMiddleToggle(Action done)
    {
        Window? host = null;
        bool finished = false;
        void Finish(Action next)
        {
            if (finished) return;
            finished = true;
            try { host?.Close(); } catch { }
            next();
        }

        try
        {
            Rect wa = SystemParameters.WorkArea;
            host = new Window
            {
                WindowStyle = WindowStyle.None,
                ResizeMode = ResizeMode.NoResize,
                Width = 760,
                Height = 560,
                Left = wa.Left + 40,
                Top = wa.Top + 40,
                Background = System.Windows.Media.Brushes.DimGray,
                ShowInTaskbar = false,
            };
            host.Show();
            host.UpdateLayout();
            Dispatcher.CurrentDispatcher.Invoke(() => { }, DispatcherPriority.Loaded);

            System.Windows.Point center = host.PointToScreen(
                new System.Windows.Point(host.ActualWidth / 2, host.ActualHeight / 2));
            SetCursorPos((int)center.X, (int)center.Y);

            if (App.Host == null)
            {
                Log.AppendLine("[toggle] App.Host 为空 → 结果=FAIL");
                Finish(done);
                return;
            }
            // 同上：attachMenu 不吃参数，空串等同原来的 null（CS8625）。
            App.Host.InvokeAction("attachMenu", "");

            Pump(800, () =>
            {
                try
                {
                    if (!GestureMenuWindow.TryGetOpenMenu(out GestureMenuWindow? win) || win == null)
                    {
                        Log.AppendLine("[toggle] 菜单没弹出来 → 结果=FAIL");
                        Finish(done);
                        return;
                    }

                    FrameworkElement card = win.LevelCardForTest(0);
                    System.Windows.Point c = card.PointToScreen(
                        new System.Windows.Point(card.ActualWidth / 2, card.ActualHeight / 2));
                    RawClickMiddle((int)c.X, (int)c.Y);

                    Pump(600, () =>
                    {
                        bool closed = !win.IsVisible;
                        /* 再等一拍：确认不是"关了又被抬起打开"（老 bug 就是这个）。 */
                        Pump(400, () =>
                        {
                            bool stillClosed = !win.IsVisible;
                            bool reopenedOther = GestureMenuWindow.TryGetOpenMenu(out GestureMenuWindow? again)
                                                 && !ReferenceEquals(again, win);
                            Log.AppendLine($"[toggle] 卡片中心中键({c.X:0},{c.Y:0}) 关掉={closed} " +
                                           $"抬起后仍关着={stillClosed} 另开了新的={reopenedOther} " +
                                           $"结果={(closed && stillClosed && !reopenedOther ? "PASS" : "FAIL")}");
                            Finish(done);
                        });
                    });
                }
                catch (Exception ex)
                {
                    Log.AppendLine("[toggle] 异常：" + ex.GetType().Name + " " + ex.Message);
                    Finish(done);
                }
            });
        }
        catch (Exception ex)
        {
            Log.AppendLine("[toggle] 外层异常：" + ex.GetType().Name + " " + ex.Message);
            Finish(done);
        }
    }

    // ── 用例 1：上屏 + 真鼠标点一行 ─────────────────────────────────

    private static void RunFlat(Action done)
    {
        _frames = 0;
        var def = new GestureMenuDef { HideTitle = true };
        def.Items.Add(new GestureMenuItem
        {
            Title = "打开文件所在位置",
            Glyph = "\uE838",
            Action = "revealForegroundFile",
            Enabled = true,
        });
        def.Items.Add(new GestureMenuItem { Title = "打开设置", Action = "openSettings" });

        GestureMenuWindow? win = null;
        try
        {
            win = Make(def);
            win.AnimationsEnabledForTest = true;
            CompositionTarget.Rendering += OnFrame;
            win.Show();
            Dispatcher.CurrentDispatcher.Invoke(() => { }, DispatcherPriority.Loaded);
            Pump(700, () =>
            {
                CompositionTarget.Rendering -= OnFrame;
                Measure("flat", win!);
                ClickRow("flat", win!, () =>
                {
                    try { win!.StayOpenForTest = false; win.Close(); } catch { }
                    Pump(150, done);
                });
            });
        }
        catch (Exception ex)
        {
            Log.AppendLine("[flat] 异常：" + ex.GetType().Name + " " + ex.Message);
            try { CompositionTarget.Rendering -= OnFrame; } catch { }
            try { win?.Close(); } catch { }
            done();
        }
    }

    // ── 用例 2：点一级目录行 → 打开资源管理器 ───────────────────────

    private static void RunOpenLevel1(Action done)
    {
        string root = Path.Combine(Path.GetTempPath(), "ip-menu-diag-folder");
        try
        {
            Directory.CreateDirectory(root);
            Directory.CreateDirectory(Path.Combine(root, "子目录A"));
            Directory.CreateDirectory(Path.Combine(root, "子目录B"));
        }
        catch { }

        var def = new GestureMenuDef { HideTitle = true };
        def.Items.Add(new GestureMenuItem { Title = "打开设置", Action = "openSettings" });
        def.Items.Add(new GestureMenuItem { Title = "临时目录", Action = "openFile", Arg = root });

        string? launched = null;
        Core.Actions.FolderOpen.InterceptForTest = p => { launched = p; Log.AppendLine("[open1] 拦截：" + p); };

        GestureMenuWindow? win = null;
        try
        {
            win = Make(def);
            win.Show();
            Dispatcher.CurrentDispatcher.Invoke(() => { }, DispatcherPriority.Loaded);
            Pump(400, () =>
            {
                try { win!.ClickForTest(0, 1); }
                catch (Exception ex) { Log.AppendLine("[open1] 执行异常 " + ex.Message); }
                Pump(600, () =>
                {
                    string expect = Core.Actions.FolderOpen.Normalize(root) ?? root;
                    Log.AppendLine($"[open1] 点一级目录行：launched={launched ?? "null"} 期望={expect} " +
                                   $"visible={win!.IsVisible} " +
                                   $"结果={(launched != null ? (launched == expect ? "PASS" : "路径不符") : "FAIL")}");
                    Core.Actions.FolderOpen.InterceptForTest = null;
                    try { win.StayOpenForTest = false; win.Close(); } catch { }
                    Pump(150, done);
                });
            });
        }
        catch (Exception ex)
        {
            Log.AppendLine("[open1] 异常：" + ex.GetType().Name + " " + ex.Message);
            Core.Actions.FolderOpen.InterceptForTest = null;
            try { win?.Close(); } catch { }
            done();
        }
    }

    // ── 用例 3：横向级联（每级在旁边新开一张卡片）────────────────────

    private static void RunTree(Action done)
    {
        string root = Path.Combine(Path.GetTempPath(), "ip-menu-diag-tree");
        try
        {
            Directory.CreateDirectory(Path.Combine(root, "子目录A", "三级A", "四级A"));
            Directory.CreateDirectory(Path.Combine(root, "子目录B"));
        }
        catch (Exception ex) { Log.AppendLine("[tree] 建目录失败：" + ex.Message); }

        var def = new GestureMenuDef { HideTitle = true };
        def.Items.Add(new GestureMenuItem { Title = "打开设置", Action = "openSettings" });
        def.Items.Add(new GestureMenuItem { Title = "临时目录", Action = "openFile", Arg = root });

        string? launched = null;
        Core.Actions.FolderOpen.InterceptForTest = p => { launched = p; Log.AppendLine("[tree] FolderOpen 拦截：" + p); };

        GestureMenuWindow? win = null;
        try
        {
            win = Make(def);
            win.Show();
            Dispatcher.CurrentDispatcher.Invoke(() => { }, DispatcherPriority.Loaded);

            /* 一级"这一项是不是文件夹"是后台探的，先等它回来再悬停。 */
            Pump(1500, () =>
            {
                var e1 = win!.EntryForTest(0, 1);
                Log.AppendLine($"[tree] 项 1：Kind={e1?.Kind} CanExpand={e1?.CanExpand} Folder={e1?.FolderPath ?? "null"} Children={e1?.Children.Count}");
                win!.HoverForTest(0, 1);
                Pump(500, () =>
                {
                    win!.HoverForTest(0, 1);     // 第一次可能赶在探测之前，补一次
                    Pump(900, () =>
                    {
                        Log.AppendLine("[tree] ① 悬停一级文件夹：" + Describe(win!));

                        int a = IndexOfLevel(win!, 1, "子目录A");
                        Log.AppendLine($"[tree] ② 悬停二级「子目录A」（idx={a}）→ 应该在旁边再开一张");
                        win!.HoverForTest(1, a);
                        Pump(900, () =>
                        {
                            Log.AppendLine("[tree] ③ 级联后：" + Describe(win!));

                            int b = IndexOfLevel(win!, 2, "三级A");
                            Log.AppendLine($"[tree] ④ 悬停三级「三级A」（idx={b}）");
                            win!.HoverForTest(2, b);
                            Pump(900, () =>
                            {
                                Log.AppendLine("[tree] ⑤ 级联后：" + Describe(win!));

                                int leaf = IndexOfLevel(win!, 3, "四级A");
                                Log.AppendLine($"[tree] ⑥ 悬停叶子「四级A」（idx={leaf}）—— 到没有子目录为止");
                                win!.HoverForTest(3, leaf);
                                Pump(700, () =>
                                {
                                    Log.AppendLine("[tree] ⑦ 叶子之后：" + Describe(win!) +
                                                   $"（级数={win!.LevelCountForTest}，不该再多一级）");

                                    int b2 = IndexOfLevel(win!, 1, "子目录B");
                                    Log.AppendLine($"[tree] ⑧ 点二级目录行「子目录B」（idx={b2}）→ 打开资源管理器");
                                    win!.ClickForTest(1, b2);
                                    Pump(900, () =>
                                    {
                                        string expect = Core.Actions.FolderOpen.Normalize(
                                            Path.Combine(root, "子目录B")) ?? "";
                                        Log.AppendLine($"[tree] ⑨ launched={launched ?? "null"} 期望={expect} " +
                                                       $"visible={win!.IsVisible} " +
                                                       $"结果={(launched != null ? (launched == expect ? "PASS" : "路径不符") : "FAIL")}");
                                        Core.Actions.FolderOpen.InterceptForTest = null;
                                        try { win.StayOpenForTest = false; win.Close(); } catch { }
                                        Pump(150, done);
                                    });
                                });
                            });
                        });
                    });
                });
            });
        }
        catch (Exception ex)
        {
            Log.AppendLine("[tree] 异常：" + ex.GetType().Name + " " + ex.Message);
            Core.Actions.FolderOpen.InterceptForTest = null;
            try { win?.Close(); } catch { }
            done();
        }
    }

    // ── 工具 ────────────────────────────────────────────────────────

    private static GestureMenuWindow Make(GestureMenuDef def) => new(def, InputPlus.Core.Actions.ActionCatalog.TitleOf, null)
    {
        ShowInTaskbar = false,
        WindowStartupLocation = WindowStartupLocation.Manual,
        Left = SystemParameters.WorkArea.Left + 120,
        Top = SystemParameters.WorkArea.Top + 120,
        StayOpenForTest = true,
        HoverEnabledForTest = false,   // 轮询悬停会按真实光标把刚展开的级收掉，诊断里必须关掉
    };

    private static void OnFrame(object? sender, EventArgs e) => _frames++;

    /// <summary>每一级各有哪些行。</summary>
    private static string Describe(GestureMenuWindow win)
    {
        var parts = new List<string>();
        int levels = Math.Min(win.LevelCountForTest, 6);
        for (int level = 0; level < levels; level++)
        {
            var names = new List<string>();
            try
            {
                for (int i = 0; i < 12; i++)
                {
                    GestureMenuEntry? e = win.EntryForTest(level, i);
                    if (e == null) break;
                    names.Add(e.Title);
                }
            }
            catch (Exception ex) { names.Add("异常:" + ex.Message); }
            parts.Add($"L{level + 1}=[" + string.Join("|", names) + "]");
        }
        return string.Join(" ", parts) + $" 级数={win.LevelCountForTest}";
    }

    private static int IndexOfLevel(GestureMenuWindow win, int level, string title)
    {
        try
        {
            for (int i = 0; i < 20; i++)
            {
                GestureMenuEntry? e = win.EntryForTest(level, i);
                if (e == null) break;
                if (e.Title == title) return i;
            }
        }
        catch { }
        return -1;
    }

    /// <summary>采屏数墨迹像素：窗口"画出来了没有"的唯一硬证据。</summary>
    private static void Measure(string name, GestureMenuWindow win)
    {
        try
        {
            IntPtr hwnd = new WindowInteropHelper(win).Handle;
            NativeMethods.GetWindowRect(hwnd, out NativeMethods.RECT r);
            int w = Math.Max(1, r.Right - r.Left), h = Math.Max(1, r.Bottom - r.Top);

            long ink = 0;
            var colors = new HashSet<uint>();
            using (var bmp = new Bitmap(w, h, System.Drawing.Imaging.PixelFormat.Format32bppArgb))
            {
                using (Graphics g = Graphics.FromImage(bmp))
                    g.CopyFromScreen(r.Left, r.Top, 0, 0, new System.Drawing.Size(w, h), CopyPixelOperation.SourceCopy);

                var data = bmp.LockBits(new System.Drawing.Rectangle(0, 0, w, h), ImageLockMode.ReadOnly,
                    System.Drawing.Imaging.PixelFormat.Format32bppArgb);
                try
                {
                    var buf = new byte[data.Stride * h];
                    System.Runtime.InteropServices.Marshal.Copy(data.Scan0, buf, 0, buf.Length);
                    for (int row = 0; row < h; row++)
                    {
                        int line = row * data.Stride;
                        for (int col = 0; col < w; col++)
                        {
                            byte b = buf[line + col * 4 + 0];
                            byte gg = buf[line + col * 4 + 1];
                            byte rr = buf[line + col * 4 + 2];
                            if (rr > 120 || gg > 120 || b > 120) ink++;
                            colors.Add((uint)((rr << 16) | (gg << 8) | b));
                        }
                    }
                }
                finally { bmp.UnlockBits(data); }

                try { bmp.Save(Path.Combine(_dir, $"case-{name}.png"), ImageFormat.Png); } catch { }
            }

            var row0 = win.LevelListForTest(0).ItemContainerGenerator.ContainerFromIndex(0) as ListBoxItem;
            object? hit = row0 == null
                ? null
                : win.InputHitTest(row0.TranslatePoint(
                    new System.Windows.Point(row0.ActualWidth / 2, row0.ActualHeight / 2), win));

            Log.AppendLine($"[{name}] 窗口 {w}x{h} rect={r.Left},{r.Top} Actual={win.ActualWidth:0}x{win.ActualHeight:0} " +
                           $"ink={ink} 颜色数={colors.Count} frames={_frames} " +
                           $"visible={win.IsVisible} active={win.IsActive} opacity={win.Opacity:0.##} " +
                           $"源={(PresentationSource.FromVisual(win) != null)} " +
                           $"命中={(hit == null ? "null" : hit.GetType().Name)}");
        }
        catch (Exception ex)
        {
            Log.AppendLine($"[{name}] 采样异常：{ex.GetType().Name} {ex.Message}");
        }
    }

    /// <summary>真注入一次左键（SendInput，本进程，同完整性级别），看这一下有没有被执行。</summary>
    private static void ClickRow(string name, GestureMenuWindow win, Action done)
    {
        try
        {
            if (!RowCenter(win, 0, 0, out System.Windows.Point p))
            {
                Log.AppendLine($"[{name}] 点击：第 0 行没生成");
                done();
                return;
            }
            _ = NativeMethods.SetCursorPos((int)Math.Round(p.X), (int)Math.Round(p.Y));
            Pump(200, () =>
            {
                if (RowCenter(win, 0, 0, out System.Windows.Point again))
                    _ = NativeMethods.SetCursorPos((int)Math.Round(again.X), (int)Math.Round(again.Y));

                NativeMethods.GetCursorPos(out NativeMethods.POINT now);
                object? under = win.InputHitTest(win.PointFromScreen(new System.Windows.Point(now.X, now.Y)));
                Log.AppendLine($"[{name}] 点击前：光标({now.X},{now.Y}) 命中={(under == null ? "null" : under.GetType().Name)}");

                bool wasActive = win.IsActive;
                try { InputPlus.Core.Windows.WindowService.ForceForeground(new WindowInteropHelper(win).Handle); }
                catch (Exception ex) { Log.AppendLine($"[{name}] 抢前台异常 {ex.Message}"); }
                Log.AppendLine($"[{name}] 点击前 active：{wasActive} → {win.IsActive}");

                try { InputPlus.Core.Input.InputSender.Click(false); }
                catch (Exception ex) { Log.AppendLine($"[{name}] 注入异常 {ex.Message}"); }

                Pump(800, () =>
                {
                    Log.AppendLine($"[{name}] 点击结果：selected={win.Selected?.Action ?? "null"} " +
                                   $"visible={win.IsVisible} " +
                                   $"注入被拦={InputPlus.Core.Input.InputSender.InjectionBlocked} " +
                                   $"错误={InputPlus.Core.Input.InputSender.LastInjectError}");
                    done();
                });
            });
        }
        catch (Exception ex)
        {
            Log.AppendLine($"[{name}] 点击异常：{ex.GetType().Name} {ex.Message}");
            done();
        }
    }

    private static bool RowCenter(GestureMenuWindow win, int level, int index, out System.Windows.Point p)
    {
        p = default;
        try
        {
            ListBox list = win.LevelListForTest(level);
            list.UpdateLayout();
            if (list.ItemContainerGenerator.ContainerFromIndex(index) is not ListBoxItem row) return false;
            if (row.ActualWidth < 2 || row.ActualHeight < 2) return false;
            p = row.PointToScreen(new System.Windows.Point(row.ActualWidth / 2, row.ActualHeight / 2));
            return true;
        }
        catch { return false; }
    }

    private static void Pump(int ms, Action done)
    {
        var timer = new DispatcherTimer(DispatcherPriority.Send) { Interval = TimeSpan.FromMilliseconds(ms) };
        timer.Tick += (_, _) => { timer.Stop(); done(); };
        timer.Start();
    }

    // ── 用例 4：点卡片外必须收，而且这一下要落到底下（v1.7.51）───────
    //
    // 为什么必须自动化：这是用户报的那句"点非附加菜单的其他部分，菜单不会自己消失"。
    // 走的是**真实路径**：App.Host.InvokeAction("attachMenu") → MiddleMenuOpen →
    // MenuSession.Open + 会话级钩子 + 监视线程，然后用一个**不带 InjectionTag** 的
    // 原始 mouse_event 点击卡片外（在 App 眼里和真人点击一样）。
    // 判定三条：窗口没了、会话关了、诊断里多了一行 `outside`（证明是闸门判的，
    // 不是"点到了别的窗口、靠 Deactivated 收的"）。
    private static void RunOutside(Action done)
    {
        Window? host = null;
        bool finished = false;
        void Finish(Action next)
        {
            if (finished) return;
            finished = true;
            try { host?.Close(); } catch { }
            next();
        }

        try
        {
            Rect wa = SystemParameters.WorkArea;
            host = new Window
            {
                WindowStyle = WindowStyle.None,
                ResizeMode = ResizeMode.NoResize,
                Width = 760,
                Height = 560,
                Left = wa.Left + 40,
                Top = wa.Top + 40,
                Background = System.Windows.Media.Brushes.DimGray,
                ShowInTaskbar = false,
            };
            host.Show();
            host.UpdateLayout();
            Dispatcher.CurrentDispatcher.Invoke(() => { }, DispatcherPriority.Loaded);

            /* 光标放到宿主窗口中心：菜单会弹在这儿，稍后我们点它的左下角。 */
            System.Windows.Point center = host.PointToScreen(
                new System.Windows.Point(host.ActualWidth / 2, host.ActualHeight / 2));
            SetCursorPos((int)center.X, (int)center.Y);

            if (App.Host == null)
            {
                Log.AppendLine("[outside] App.Host 为空（--menu-diag 不建宿主）→ 结果=FAIL");
                Finish(done);
                return;
            }

            int outsideBefore = CountOutsideTrace();
            // 同上：attachMenu 不吃参数，空串等同原来的 null（CS8625）。
            App.Host.InvokeAction("attachMenu", "");

            Pump(800, () =>
            {
                try
                {
                    if (!GestureMenuWindow.TryGetOpenMenu(out GestureMenuWindow? win) || win == null)
                    {
                        Log.AppendLine("[outside] 菜单没弹出来 → 结果=FAIL");
                        Finish(done);
                        return;
                    }

                    /* 选一个**卡片外、但仍在宿主窗口内**的点：点坏了也只点到我们自己。 */
                    System.Windows.Point p = host.PointToScreen(
                        new System.Windows.Point(30, host.ActualHeight - 30));
                    IntPtr h = new WindowInteropHelper(win).Handle;
                    if (GetWindowRect(h, out RECT r)
                        && p.X >= r.Left && p.X <= r.Right && p.Y >= r.Top && p.Y <= r.Bottom)
                    {
                        p = host.PointToScreen(new System.Windows.Point(host.ActualWidth - 30, 30));
                    }

                    bool visibleBefore = win.IsVisible;
                    bool hitProbe = MenuSession.Hit((int)p.X, (int)p.Y);
                    Log.AppendLine($"[outside] 点({p.X:0},{p.Y:0}) 会话开={MenuSession.IsOpen} " +
                                   $"几何={MenuSession.HasGeometry} 命中={hitProbe}");
                    RawClick((int)p.X, (int)p.Y);

                    Pump(500, () =>
                    {
                        int outsideAfter = CountOutsideTrace();
                        bool closed = !win.IsVisible;
                        bool sessionClosed = !MenuSession.IsOpen;
                        int gateLines = outsideAfter - outsideBefore;
                        Log.AppendLine($"[outside] 卡片外点({p.X:0},{p.Y:0}) 之前可见={visibleBefore} " +
                                       $"之后可见={win.IsVisible} 会话还开着={MenuSession.IsOpen} " +
                                       $"闸门日志={gateLines} " +
                                       $"结果={(closed && sessionClosed && gateLines > 0 ? "PASS" : "FAIL")}");
                        Finish(done);
                    });
                }
                catch (Exception ex)
                {
                    Log.AppendLine("[outside] 异常：" + ex.GetType().Name + " " + ex.Message);
                    Finish(done);
                }
            });
        }
        catch (Exception ex)
        {
            Log.AppendLine("[outside] 外层异常：" + ex.GetType().Name + " " + ex.Message);
            Finish(done);
        }
    }

    /// <summary>诊断文件里有多少行是闸门判的"点在外面"。</summary>
    private static int CountOutsideTrace()
    {
        try
        {
            if (!File.Exists(InputPlus.Core.Windows.MenuTrace.Path)) return 0;
            int n = 0;
            foreach (string line in File.ReadLines(InputPlus.Core.Windows.MenuTrace.Path))
                if (line.Contains("outside", StringComparison.Ordinal)) n++;
            return n;
        }
        catch { return 0; }
    }

    /* 原始鼠标点击：**不带 InjectionTag** —— App 会把它当成真人输入。
     * 只给诊断用（生产路径的注入一律走 InputSender，带标记）。 */
    [System.Runtime.InteropServices.DllImport("user32.dll")]
    private static extern bool SetCursorPos(int x, int y);

    [System.Runtime.InteropServices.DllImport("user32.dll")]
    private static extern void mouse_event(uint flags, int dx, int dy, uint data, IntPtr extra);

    [System.Runtime.InteropServices.DllImport("user32.dll")]
    private static extern bool GetWindowRect(IntPtr hwnd, out RECT rect);

    [System.Runtime.InteropServices.StructLayout(System.Runtime.InteropServices.LayoutKind.Sequential)]
    private struct RECT { public int Left, Top, Right, Bottom; }

    private const uint MOUSEEVENTF_LEFTDOWN = 0x0002;
    private const uint MOUSEEVENTF_LEFTUP = 0x0004;

    private static void RawClick(int x, int y)
    {
        SetCursorPos(x, y);
        System.Threading.Thread.Sleep(60);
        mouse_event(MOUSEEVENTF_LEFTDOWN, 0, 0, 0, IntPtr.Zero);
        System.Threading.Thread.Sleep(50);
        mouse_event(MOUSEEVENTF_LEFTUP, 0, 0, 0, IntPtr.Zero);
    }

    private const uint MOUSEEVENTF_MIDDLEDOWN = 0x0020;
    private const uint MOUSEEVENTF_MIDDLEUP = 0x0040;

    private static void RawClickMiddle(int x, int y)
    {
        SetCursorPos(x, y);
        System.Threading.Thread.Sleep(60);
        mouse_event(MOUSEEVENTF_MIDDLEDOWN, 0, 0, 0, IntPtr.Zero);
        System.Threading.Thread.Sleep(50);
        mouse_event(MOUSEEVENTF_MIDDLEUP, 0, 0, 0, IntPtr.Zero);
    }

    private static void Finish()
    {
        string path = Path.Combine(_dir, "report.txt");
        bool failed = Log.ToString().Contains("结果=FAIL", StringComparison.Ordinal);
        try
        {
            File.WriteAllText(path, Log.ToString(), new UTF8Encoding(false));
            Console.WriteLine(Log.ToString());
            Console.WriteLine("报告：" + path);
        }
        catch { }
        Application.Current.Shutdown(failed ? 1 : 0);
    }
}




