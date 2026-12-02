using System.IO;
using System.Threading.Tasks;
using System.Windows.Threading;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using InputPlus.Core.Actions;
using InputPlus.Core.Input;
using InputPlus.UI.Windows;
using InputPlus.Core.Settings;
using KeyBinding = InputPlus.Core.Settings.KeyBinding;

namespace InputPlus.UI.Views;

public partial class KeysView : UserControl
{
// 就地状态提示、直达网页、输入文本、窗口绑定刷新，以及界面事件入口。

    // ---------------- 就地状态提示 ----------------

    /// <summary>
    /// 在编辑面板里显示一行结果（绿色=成功，红色=失败）。
    ///
    /// 为什么不只用 <see cref="AppHost.Notify"/>：那是屏幕右下角的 toast，
    /// 用户正在主窗口里点按钮，视线根本不在那儿 —— 会以为"没反应"。
    /// </summary>
    private void ShowBindStatus(string message, bool ok = true)
    {
        if (string.IsNullOrWhiteSpace(message))
        {
            BindStatusBar.Visibility = Visibility.Collapsed;
            return;
        }

        BindStatusText.Text = message;
        BindStatusBar.Background = (Brush)FindResource(ok ? "Brush.AccentSoft" : "Brush.SurfaceAlt");
        BindStatusText.Foreground = (Brush)FindResource(ok ? "Brush.Accent" : "Brush.TextSecondary");
        BindStatusBar.BorderBrush = (Brush)FindResource(ok ? "Brush.AccentSoftBorder" : "Brush.Border");
        BindStatusBar.BorderThickness = new Thickness(1);
        BindStatusBar.Visibility = Visibility.Visible;

        // 3 秒后自动淡出，避免一直占着版面
        _statusTimer?.Stop();
        _statusTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(3.5) };
        _statusTimer.Tick += (_, _) =>
        {
            _statusTimer?.Stop();
            _statusTimer = null;
            BindStatusBar.Visibility = Visibility.Collapsed;
        };
        _statusTimer.Start();
    }

    private DispatcherTimer? _statusTimer;

    // ---------------- 直达网页面板 ----------------

    // ---------------- 输入文本 ----------------

    /// <summary>把多行文本框与备注框刷成当前绑定的内容。</summary>
    private void RefreshTypeTextField()
    {
        var b = FindInCurrentLayer(CurrentCombo());

        /* 用模式匹配一次拿住"确实是 typeText 的绑定"。
         * 之前是 `bool isType = b?.Action == "typeText"` 再 `b!.Arg`，
         * 那个 ! 是在向编译器保证一个它无法验证的事实 —— 改成模式后
         * 非空是**编译器自己推出来的**，以后改逻辑也不会悄悄失效。
         * `_suppressEvents` 放进 try/finally：中途抛异常时不会把事件挂死。 */
        _suppressEvents = true;
        try
        {
            TypeTextBox.Text = b is { Action: "typeText" } arg ? arg.Arg ?? "" : "";
            TypeNoteBox.Text = b is { Action: "typeText" } note ? note.Note ?? "" : "";
        }
        finally
        {
            _suppressEvents = false;
        }
    }

    /// <summary>文本框内容变化：写进当前按键的绑定。</summary>
    private void OnTypeTextChanged(object sender, TextChangedEventArgs e)
    {
        if (_host == null || _suppressEvents) return;

        var b = FindInCurrentLayer(CurrentCombo());
        if (b == null || b.Action != "typeText") return;

        b.Arg = TypeTextBox.Text ?? "";
        _host.SaveSettings();
        BuildKeyboard();

        if (!string.IsNullOrEmpty(b.Arg))
        {
            string preview = b.Arg.Length > 12 ? b.Arg[..12] + "…" : b.Arg;
            ShowBindStatus(Loc.F("已保存要输入的文字：「{0}」", preview.Replace("\r", " ").Replace("\n", " ")));
        }
    }

    /// <summary>
    /// 备注变化：写进 <see cref="KeyBinding.Note"/>。
    ///
    /// 备注只影响**显示**（键帽文字），不参与输入 ——
    /// 用户要把一长串邮箱/地址起个短名字，键帽上才看得清。
    /// 留空即删除备注，键帽回退显示文字开头。
    /// </summary>
    private void OnTypeNoteChanged(object sender, TextChangedEventArgs e)
    {
        if (_host == null || _suppressEvents) return;

        var b = FindInCurrentLayer(CurrentCombo());
        if (b == null || b.Action != "typeText") return;

        string note = (TypeNoteBox.Text ?? "").Trim();
        b.Note = string.IsNullOrEmpty(note) ? null : note;
        _host.SaveSettings();
        BuildKeyboard();

        ShowBindStatus(string.IsNullOrEmpty(note)
            ? Loc.T("备注已清空，键帽改显示文字开头")
            : Loc.F("备注已保存：「{0}」—— 键帽上会显示这个名字", note));
    }

    /// <summary>
    /// 把「直达链接」面板刷成当前绑定的内容：
    /// 类型按钮的高亮、目标框的标签、浏览/取标题按钮的显隐，全部跟着走。
    /// </summary>
    /// <summary>
    /// 把「直达链接」面板刷成当前绑定该有的样子：目标框 / 备注回填，
    /// 再走一遍识别把徽标、说明和浏览按钮摆对。
    /// </summary>
    private void RefreshWebPageFields()
    {
        var b = FindInCurrentLayer(CurrentCombo());
        /* 绑着「运行命令」时也要把 Arg 填回来：它和直达链接共用同一个
         * 目标框，只是"怎么跑"不同。以前这里只认 link 动作，于是打开
         * 「直达链接」面板看到的是空框，而键上其实跑着一条命令。 */
        bool isTarget = IsTargetAction(b?.Action);

        _suppressEvents = true;
        WebUrlBox.Text = isTarget ? (b!.Arg ?? "") : "";
        WebNoteBox.Text = b?.Note ?? "";
        _suppressEvents = false;

        /* persist = false：只是打开面板看一眼，不能顺手把动作或配置改了。 */
        ApplyLinkDetection(isTarget ? (b!.Arg ?? "") : "", persist: false);
    }

    /// <summary>目标框里最后一次识别出的类型（决定「浏览…」直开哪个对话框）。</summary>
    private SmartKind _linkKind = SmartKind.None;

    /// <summary>「认不出类型时点浏览」弹出的两项菜单，第一次用时才建。</summary>
    private ContextMenu? _browseMenu;

    /// <summary>
    /// 唯一的「浏览…」按钮。
    ///
    /// 已经认出是文件夹 / 文件 → 直接开对应的对话框（少一次点击）；
    /// 认不出（空框、"GitHub" 这种半截文字）→ 弹菜单问一句挑文件夹还是挑文件。
    /// </summary>
    private void OnBrowseClick(object sender, RoutedEventArgs e)
    {
        switch (_linkKind)
        {
            case SmartKind.Folder or SmartKind.MissingFolder:
                OnBrowseFolder(sender, e);
                return;
            case SmartKind.File or SmartKind.MissingFile:
                OnBrowseFile(sender, e);
                return;
        }

        if (_browseMenu == null)
        {
            var folder = new MenuItem { Header = Loc.T("选择文件夹…") };
            folder.Click += OnBrowseFolder;

            var file = new MenuItem { Header = Loc.T("选择文件…") };
            file.Click += OnBrowseFile;

            _browseMenu = new ContextMenu();
            _browseMenu.Items.Add(folder);
            _browseMenu.Items.Add(file);
            BrowseButton.ContextMenu = _browseMenu;
        }

        _browseMenu.PlacementTarget = BrowseButton;
        _browseMenu.Placement = System.Windows.Controls.Primitives.PlacementMode.Bottom;
        _browseMenu.IsOpen = true;
    }

    private void OnWebUrlChanged(object sender, TextChangedEventArgs e)
    {
        if (_host == null || _suppressEvents) return;

        string text = WebUrlBox.Text.Trim();

        /* 清空目标框 ≠ 删绑定：只把 Arg 清掉，动作留在这里，
         * 用户重新填还有地方存。真正不要这个键请点「清除绑定」。 */
        if (text.Length == 0)
        {
            var old = FindInCurrentLayer(CurrentCombo());
            if (old != null && IsTargetAction(old.Action) && !string.IsNullOrEmpty(old.Arg))
            {
                old.Arg = "";
                _host.SaveSettings();
                BuildKeyboard();
                BuildMouseKeys();
            }

            ApplyLinkDetection("", persist: true);
            return;
        }

        /* 这个键还没有绑定：用户已经在打字了，就是明确要绑 ——
         *
         * 以前这里直接 return，文字只停在界面上，一个字都没进配置；
         * 接着点「确定绑定」，那边又去读**隐藏的**功能下拉（还停在上一个
         * 分类的第一项，多半是「不绑定」），于是弹出"已清除在本层的绑定"。
         * 现在边填边建，键帽也立刻跟着变。 */
        var b = FindInCurrentLayer(CurrentCombo())
                ?? AddBinding(CurrentCombo());

        /* 原来绑的是别的功能（记事本、Qbar…）时，先把动作落到「直达网址」，
         * 否则下面没地方存这段文字。识别出真实类型后会被立刻改掉
         * （命令会改成「运行命令」）。 */
        if (!IsTargetAction(b.Action)) b.Action = LinkUrlAction;

        b.Arg = text;
        ApplyLinkDetection(text, persist: true);
        _host.SaveSettings();
        BuildKeyboard();          // 键帽上要跟着变
        BuildMouseKeys();         // 鼠标那排键帽是另一套控件

        MaybeFetchTitle();        // 只有识别成网址时才真去抓（内部有判断）
    }

    /// <summary>
    /// 「直达链接」的自动类型识别：把输入框里的内容判成网址 / 文件夹 / 文件。
    ///
    /// 只做两件事，**绝不改写输入框里的文字**：
    ///   ① 决定这个键绑哪个动作（webPage / openFile）—— 也就是"怎么打开"；
    ///   ② 把徽标、说明文字、浏览按钮刷成对的样子。
    ///
    /// 为什么不改写文字：用户每敲一个字符都会走到这里，一补协议
    /// （`git` → `https://git`）光标就会跳到末尾、退格键也就失灵了。
    /// 真正打开时用的是 <see cref="SmartTarget.Target"/>，由 ActionContext 再归一。
    ///
    /// <paramref name="persist"/> 为 false 表示"只是刷新界面"（切键、切层、打开面板），
    /// 这时不动数据 —— 否则打开面板就等于替用户改了一次绑定。
    /// </summary>
    private void ApplyLinkDetection(string text, bool persist)
    {
        var hit = SmartTargetDetector.Detect(text);
        var b = FindInCurrentLayer(CurrentCombo());

        // ① 动作跟着识别结果走
        string? wanted = LinkActionFor(hit.Kind);
        if (wanted != null && b != null && IsTargetAction(b.Action) && b.Action != wanted)
        {
            b.Action = wanted;
            if (persist)
            {
                _host?.SaveSettings();
                BuildKeyboard();
            }
        }

        // ② 徽标：网址蓝 / 文件夹绿 / 文件橙 / 认不出灰
        (string name, string brushKey) = hit.Kind switch
        {
            SmartKind.Url => (Loc.T("网址"), "Brush.Accent"),
            SmartKind.Folder or SmartKind.MissingFolder => (Loc.T("文件夹"), "Brush.Success"),
            SmartKind.File or SmartKind.MissingFile => (Loc.T("文件"), "Brush.Warning"),
            SmartKind.Command => (Loc.T("命令"), "Brush.Accent"),
            _ => (Loc.T("未识别"), "Brush.TextTertiary"),
        };
        LinkKindText.Text = name;

        /* SetResourceReference 而不是直接赋画刷：它建立的是 DynamicResource 绑定，
         * 用户切浅色/深色主题时这个颜色会跟着变（赋一个实例就定死在那一刻了）。 */
        LinkKindText.SetResourceReference(TextBlock.ForegroundProperty, brushKey);

        LinkKindHint.Text = LinkHintFor(hit, text);

        /* ③ 浏览按钮：网址用不上；文件夹 / 文件各给一个写清楚的名字，
         * 认不出时保持「浏览…」，点开再选挑哪种 —— 只有一个按钮。
         * 以前这里是两个都叫「浏览…」的按钮并排显示，认不出类型时两个都在，
         * 看上去就是重复的按钮，也没人知道左边那个是挑文件夹。 */
        bool isUrl = hit.Kind == SmartKind.Url;
        /* 命令也用不上「浏览…」：它是一整行命令行，不是磁盘上的某个目标。 */
        bool noBrowse = isUrl || hit.Kind == SmartKind.Command;
        _linkKind = hit.Kind;
        BrowseButton.Visibility = noBrowse ? Visibility.Collapsed : Visibility.Visible;
        BrowseButton.Content = hit.Kind switch
        {
            SmartKind.Folder or SmartKind.MissingFolder => Loc.T("浏览文件夹…"),
            SmartKind.File or SmartKind.MissingFile => Loc.T("浏览文件…"),
            _ => Loc.T("浏览…"),
        };
        FetchTitleButton.Visibility = isUrl ? Visibility.Visible : Visibility.Collapsed;

        /* 抓标题的状态行由 StartTitleFetch 独占；换了目标就先把上一次的残句清掉。 */
        if (persist) WebFetchStatus.Text = "";
    }

    /// <summary>
    /// 识别类型 → 该绑哪个动作；认不出返回 null（保持用户原来选的，不乱改）。
    /// 抽成静态是为了让自检直接验这张对照表。
    /// </summary>
    internal static string? LinkActionFor(SmartKind kind) => kind switch
    {
        SmartKind.Url => LinkUrlAction,
        /* 文件夹也落到「直达文件」：OpenFile 先看 Directory.Exists，是目录就交给
         * 资源管理器。以前这里绑的是单独的「直达文件夹」，结果同一件事有两个入口，
         * 用户还得先判断自己填的是文件还是文件夹。 */
        SmartKind.Folder or SmartKind.MissingFolder => LinkFileAction,
        SmartKind.File or SmartKind.MissingFile => LinkFileAction,
        /* 程序 + 参数：直达链接的目标框也能填，落到「运行命令」上执行。
         * 这就是两个功能"不冲突"的关键 —— 同一行文字只有一个归属，
         * 「运行命令」只跑命令、不兼职打开文件，打开文件找「直达文件」。 */
        SmartKind.Command => RunProgramAction,
        _ => null,
    };

    /// <summary>识别结果对应的说明文字 —— 必须写清"按下去会发生什么"。</summary>
    internal static string LinkHintFor(SmartTarget hit, string input)
    {
        if (string.IsNullOrWhiteSpace(input))
            return Loc.T("网址、文件夹、文件都能填在这里，类型会自动识别，不用自己选。");

        return hit.Kind switch
        {
            SmartKind.Url => hit.Target.Length > 0 && hit.Target != input.Trim()
                ? Loc.F("识别为网址 —— 按这个键用默认浏览器打开（会打开 {0}）", hit.Target)
                : Loc.T("识别为网址 —— 按这个键用默认浏览器打开"),

            SmartKind.Folder => Loc.T("识别为文件夹，路径存在 —— 按这个键在资源管理器里打开它"),
            SmartKind.File => Loc.T("识别为文件，文件存在 —— 按这个键用系统默认程序打开（和双击一样）"),
            SmartKind.MissingFolder => Loc.T("识别为文件夹，但路径现在不存在 —— 按下去会提示「文件夹不存在」"),
            SmartKind.MissingFile => Loc.T("识别为文件，但文件现在不存在 —— 按下去会提示「文件不存在」"),

            SmartKind.Command => Loc.T("识别为命令 —— 按这个键就运行它，后面的参数原样传过去"),

            _ => Loc.T(@"看不出这是网址还是路径 —— 网址可以直接粘（github.com 也行）；") +
                 Loc.T(@"本地路径用 D:\ 开头，或点「浏览…」挑一个"),
        };
    }

    /// <summary>
    /// 抓网页标题填进备注。
    ///
    /// 时机：网址变化后**防抖 700ms** —— 用户还在敲字时不要一路请求。
    /// 只在备注为空时自动填：如果用户已经自己写过备注，绝不覆盖。
    /// </summary>
    private void MaybeFetchTitle(bool force = false)
    {
        var b = FindInCurrentLayer(CurrentCombo());
        if (b == null || b.Action != "webPage") return;
        if (string.IsNullOrWhiteSpace(b.Arg)) return;

        // 已有备注且不是手动点"重新取标题" → 不覆盖用户写的东西
        if (!force && !string.IsNullOrWhiteSpace(b.Note)) return;

        _titleTimer?.Stop();
        _titleTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(700) };
        _titleTimer.Tick += (_, _) =>
        {
            _titleTimer?.Stop();
            _titleTimer = null;
            StartTitleFetch(force);
        };
        _titleTimer.Start();
    }

    private DispatcherTimer? _titleTimer;

    /// <summary>真正发起抓取（后台线程，不卡界面）。</summary>
    private void StartTitleFetch(bool overwrite)
    {
        var b = FindInCurrentLayer(CurrentCombo());
        if (b == null || b.Action != "webPage") return;
        string url = b.Arg ?? "";
        if (string.IsNullOrWhiteSpace(url)) return;

        WebFetchStatus.Text = Loc.T("正在获取网页标题…");
        FetchTitleButton.IsEnabled = false;

        // 用 Task.Run 而不是同步调用：HttpClient 最长等 3 秒，同步会冻结界面
        Task.Run(() => Core.Actions.WebTitleFetcher.Fetch(url))
            .ContinueWith(t =>
            {
                string? title = t.IsCompletedSuccessfully ? t.Result : null;

                /* ★ 2026-11-30：同步 Invoke → BeginInvoke。
                 * 同步版本会让取标题的后台线程一直等界面画完；下面本来就会用
                 * FindInCurrentLayer(CurrentCombo()) 重新取一次当前绑定，
                 * 所以晚到/过期都不影响正确性，投递即走就行。 */
                Dispatcher.BeginInvoke(() =>
                {
                    FetchTitleButton.IsEnabled = true;

                    // 用户可能在等待期间切走了别的键，重新取一次当前绑定
                    var cur = FindInCurrentLayer(CurrentCombo());
                    if (cur == null || cur.Action != "webPage") return;

                    if (string.IsNullOrWhiteSpace(title))
                    {
                        WebFetchStatus.Text = Loc.T("没能取到标题（网站在线吗？），可以直接手写备注。");
                        return;
                    }

                    if (!overwrite && !string.IsNullOrWhiteSpace(cur.Note))
                    {
                        WebFetchStatus.Text = Loc.F("取到标题「{0}」，但你已有备注，保留你的。", title);
                        return;
                    }

                    cur.Note = title;
                    _host?.SaveSettings();
                    _suppressEvents = true;
                    WebNoteBox.Text = title;
                    _suppressEvents = false;

                    WebFetchStatus.Text = Loc.F("已取到标题：{0}（可以改）", title);
                    BuildKeyboard();
                });
            });
    }

    private void OnFetchTitleClick(object sender, RoutedEventArgs e)
    {
        var b = FindInCurrentLayer(CurrentCombo());
        if (b == null || b.Action != "webPage" || string.IsNullOrWhiteSpace(b.Arg))
        {
            ShowBindStatus(Loc.T("先填一个网址，再取标题。"), ok: false);
            return;
        }
        StartTitleFetch(overwrite: true);
    }

    private void OnWebNoteChanged(object sender, TextChangedEventArgs e)
    {
        if (_host == null || _suppressEvents) return;
        var b = FindInCurrentLayer(CurrentCombo());
        if (b == null || !IsLinkAction(b.Action)) return;

        b.Note = WebNoteBox.Text.Trim();
        _host.SaveSettings();
        BuildKeyboard();

        // 有备注了就给个确认（用户反馈"没有提示"）
        if (!string.IsNullOrWhiteSpace(b.Note))
            ShowBindStatus(Loc.F("备注已保存：「{0}」—— 键帽上会显示这个名字", b.Note));
    }

    /// <summary>当前按键已绑定的程序路径（取自绑定的 Arg）。</summary>
    private string CurrentWinBindExe()
    {
        var b = FindInCurrentLayer(CurrentCombo());
        return b?.Action == "winBind" ? (b.Arg ?? "") : "";
    }

    /// <summary>把"已选程序"区域刷新成当前绑定的样子。</summary>
    private void RefreshWinBindPanel()
    {
        string exe = CurrentWinBindExe();
        bool has = !string.IsNullOrWhiteSpace(exe) && File.Exists(exe);

        // 自定义名称（备注）回填到输入框，不覆盖用户已写的内容
        var cur = FindInCurrentLayer(CurrentCombo());
        _suppressEvents = true;
        WinBindNoteBox.Text = cur?.Action == "winBind" ? (cur.Note ?? "") : "";
        _suppressEvents = false;

        if (has)
        {
            // 显示名优先用自定义名，否则用 exe 文件名
            WinBindName.Text = string.IsNullOrWhiteSpace(cur?.Note)
                ? Path.GetFileNameWithoutExtension(exe)
                : cur!.Note!.Trim();
            WinBindPath.Text = exe;
            WinBindClearButton.Visibility = Visibility.Visible;
            WinBindHint.Text = Loc.Cat(
                Loc.T("按这个键：程序没开就自动启动；已开着就切过去；"),
                Loc.T("已经在前台时再按一次会最小化。"));
        }
        else if (!string.IsNullOrWhiteSpace(exe))
        {
            WinBindName.Text = Path.GetFileNameWithoutExtension(exe);
            WinBindPath.Text = Loc.F("{0}（文件不存在）", exe);
            WinBindClearButton.Visibility = Visibility.Visible;
            WinBindHint.Text = Loc.T("这个程序已经不在了，重新选一个吧。");
        }
        else
        {
            WinBindName.Text = Loc.T("还没选择");
            WinBindPath.Text = Loc.T("点下面任一按钮选择要绑定的程序");
            WinBindClearButton.Visibility = Visibility.Collapsed;
            WinBindHint.Text = "";
        }

        // 程序图标（取不到就不显示，不留空框）
        WinBindIcon.Source = has ? Core.Icons.IconCache.FromFile(exe) : null;
    }

    /// <summary>窗口绑定的自定义显示名（exe 名不一定是软件名）。</summary>
    private void OnWinBindNoteChanged(object sender, TextChangedEventArgs e)
    {
        if (_host == null || _suppressEvents) return;
        var b = FindInCurrentLayer(CurrentCombo());
        if (b == null || b.Action != "winBind") return;

        string note = WinBindNoteBox.Text.Trim();
        b.Note = string.IsNullOrWhiteSpace(note) ? null : note;
        _host.SaveSettings();
        BuildKeyboard();

        if (!string.IsNullOrWhiteSpace(note))
            ShowBindStatus(Loc.F("显示名称已保存：「{0}」—— 键帽上会显示这个名字", note));
    }

    /// <summary>把选好的程序写进当前按键的绑定。</summary>
    private void ApplyWinBindExe(string exePath)
    {
        if (_host == null || string.IsNullOrWhiteSpace(exePath)) return;

        string combo = CurrentCombo();
        var binding = FindInCurrentLayer(combo);
        if (binding == null)
        {
            binding = new KeyBinding { Combo = combo };
            CurrentLayerKeys.Add(binding);
        }
        binding.Action = "winBind";
        binding.Arg = exePath;

        /* 换程序时**保留**用户写的显示名 —— 他可能只是换了个安装路径。
         * 但如果新程序的 exe 名和旧备注配对不上（比如从 notepad 换成 chrome），
         * 保留旧名字反而误导，所以只在完全没备注时不动。 */

        _host.SaveSettings();

        RefreshWinBindPanel();
        BuildKeyboard();

        string name = string.IsNullOrWhiteSpace(binding.Note)
            ? Path.GetFileNameWithoutExtension(exePath)
            : binding.Note!.Trim();
        string keyLabel = KeyName.Display(_selectedKey);
        ShowBindStatus(Loc.F("{0} 已绑定「{1}」—— 按一次切过去，再按一次最小化", keyLabel, name));
        _host.Notify($"{keyLabel} → {name}");
    }

    /// <summary>入口一：选程序文件（适合还没运行的程序）。</summary>
    private void OnPickExeClick(object sender, RoutedEventArgs e)
    {
        var dlg = new Microsoft.Win32.OpenFileDialog
        {
            Title = Loc.T("选择要绑定的程序"),
            Filter = Loc.T("程序 (*.exe)|*.exe|所有文件|*.*"),
            CheckFileExists = true,
        };
        // 从已选程序所在目录打开，连着改几个程序时更省事
        string cur = CurrentWinBindExe();
        if (File.Exists(cur))
        {
            try { dlg.InitialDirectory = Path.GetDirectoryName(cur); } catch { }   /* 预期内：探测/重试型，失败即视为无结果 */
        }
        if (dlg.ShowDialog() != true) return;
        ApplyWinBindExe(dlg.FileName);
    }

    /// <summary>入口二：十字准星点选已打开的窗口，取其 exe 路径。</summary>
    private void OnPickWindowClick(object sender, RoutedEventArgs e)
    {
        var picker = new UI.Windows.WindowPickerWindow();
        if (Window.GetWindow(this) is { } owner) picker.Owner = owner;
        picker.ShowDialog();

        var h = picker.PickedWindow;
        if (h == IntPtr.Zero) return;

        var info = Core.Windows.WindowService.Describe(h);
        if (info == null || string.IsNullOrEmpty(info.ExePath))
        {
            _host?.Notify(Loc.T("取不到这个窗口的程序路径，改用「选择程序文件」试试"));
            return;
        }
        ApplyWinBindExe(info.ExePath);
    }

    /// <summary>清除这个键的程序绑定。</summary>
    private void OnWinBindClear(object sender, RoutedEventArgs e)
    {
        if (_host == null) return;
        var b = FindInCurrentLayer(CurrentCombo());
        if (b == null) return;
        InputPlus.UI.AppHost.ClearBinding(b);
        _host.SaveSettings();
        RefreshWinBindPanel();
        BuildKeyboard();
        SelectKey(_selectedKey);      // 让功能下拉也回到"不绑定"
    }

    // ---------------- 事件 ----------------


    /// <summary>层内修饰键切换后要刷新（键盘上的绑定标记会变）。</summary>
    private void SelectModifierLayer(KeyModifiers mods)
    {
        _subLayerKey = LayerKeyOf(mods);
        _layer = mods;
        SelectKey(_selectedKey);
    }



    private void OnActionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_host == null || _suppressEvents) return;
        if (ActionBox.SelectedItem is not ComboBoxItem item || item.Tag is not string actionId) return;

        /* 只预览，不落盘。
         *
         * 以前这里一选中就写配置，于是"翻一遍功能列表"等于把每个看过的功能
         * 依次绑到当前键上；加上分类切换也会写第一项，用户根本分不清自己
         * 到底绑定成功了没有。现在统一成：选＝看，点「确定绑定」＝写。 */
        var info = _host.Actions.Get(actionId);
        ActionDesc.Text = info?.Description ?? "";
        ShowArgPanelFor(actionId, info?.NeedsArg == true || IsStepArgAction(actionId));

        if (actionId == "doNothing")
            ShowBindStatus(Loc.T("点「确定绑定」＝清除这个键在本层的绑定"));
        else
            ShowBindStatus(Loc.F("已选「{0}」，点「确定绑定」才会生效", info?.Title ?? actionId));
    }

    /// <summary>「确定绑定」：把**屏幕上此刻显示的那个编辑器**里的内容写到这个键上。</summary>
    private void OnConfirmBindClick(object sender, RoutedEventArgs e)
    {
        if (_host == null) return;

        string combo = CurrentCombo();

        /* 先看当前是哪一种编辑器。
         *
         * 直达链接 / 窗口绑定 / 输入文本 / 自定义按键 这四种模式下，「功能」
         * 下拉是**隐藏的**，可它的 SelectedItem 还停在上一个分类的第一项
         * （通常是「不绑定」）。以前这里无条件先读那个下拉，于是：
         * 用户填好链接、点「确定绑定」→ 读到 doNothing → 走"清除本层绑定"
         * 分支 → 绑定没了，提示还是"已清除「A」在本层的绑定"。
         * 现在按编辑器分流，隐藏的下拉一律不参与。 */
        var mode = ModeOf(SelectedCategory);
        if (mode != EditorMode.Normal)
        {
            ConfirmEditor(mode);
            return;
        }

        if (ActionBox.SelectedItem is ComboBoxItem { Tag: string actionId })
        {
            ApplySelectedAction();

            if (actionId == "doNothing")
            {
                ShowBindStatus(Loc.F("已清除「{0}」在本层的绑定", KeyName.Display(_selectedKey)));
                return;
            }

            var info = _host.Actions.Get(actionId);
            string title = info?.Title ?? actionId;
            ShowBindStatus(Loc.F("已绑定「{0}」→ {1}", SelectedKeyLabel(), title));
            _host.Notify(Loc.F("{0} → {1}", KeyName.Display(_selectedKey), title));
            return;
        }

        var binding = FindInCurrentLayer(combo);
        if (binding == null)
        {
            ShowBindStatus(Loc.T("先选一个功能，再点「确定绑定」"));
            return;
        }

        _host.SaveSettings();
        ShowBindStatus(Loc.F("已保存 {0} 的绑定", SelectedKeyLabel()));
    }

    /// <summary>四种"专用编辑器"各自的落盘动作。</summary>
    private void ConfirmEditor(EditorMode mode)
    {
        switch (mode)
        {
            case EditorMode.WebPage: ConfirmLink(); break;
            case EditorMode.WinBind: ConfirmWinBind(); break;
            case EditorMode.TypeText: ConfirmTypeText(); break;
            case EditorMode.CustomKey: ConfirmCustomKey(); break;
        }
    }

    /// <summary>直达链接：把目标框 + 备注真正写进这个键（类型按识别结果定）。</summary>
    private void ConfirmLink()
    {
        string text = WebUrlBox.Text.Trim();
        if (text.Length == 0)
        {
            ShowBindStatus(Loc.T("目标框还是空的：填上网址、文件夹或文件路径，再点「确定绑定」"), ok: false);
            WebUrlBox.Focus();
            return;
        }

        var hit = SmartTargetDetector.Detect(text);

        /* 认不出类型时的两种处理：
         *   · 单个词（github、baidu）→ 沿用老行为，补成 https:// 打开；
         *   · 带空格的一整串（hello world、今天 天气）→ 拒绝，并说清怎么填。
         *     以前这里一律强转成「直达网址」，于是 notepad.exe D:\笔记.txt
         *     被当成网址丢给浏览器，报错还看不出原因。 */
        string? action = LinkActionFor(hit.Kind);
        if (action == null)
        {
            if (text.Any(char.IsWhiteSpace))
            {
                ShowBindStatus(Loc.T("认不出这是什么目标：带参数的命令要写成 notepad.exe D:\\笔记.txt 这样；网址、文件夹、文件直接粘路径就行。"), ok: false);
                WebUrlBox.Focus();
                return;
            }

            action = LinkUrlAction;
        }

        var binding = FindInCurrentLayer(CurrentCombo()) ?? AddBinding(CurrentCombo());
        binding.Action = action;
        binding.Arg = text;

        string note = (WebNoteBox.Text ?? "").Trim();
        binding.Note = note.Length == 0 ? null : note;

        CommitBinding(binding);

        // 徽标 / 说明 / 浏览按钮跟着最终结果刷一遍（不再落盘）
        ApplyLinkDetection(text, persist: false);

        string title = _host?.Actions.Get(action)?.Title ?? action;
        ShowBindStatus(Loc.F("已绑定「{0}」→ {1}", SelectedKeyLabel(), title));
        _host?.Notify(Loc.F("{0} → {1}", KeyName.Display(_selectedKey), title));
    }

    /// <summary>窗口绑定：程序路径已经由"选择程序 / 点选窗口"写进绑定了，这里只做校验 + 确认。</summary>
    private void ConfirmWinBind()
    {
        string exe = CurrentWinBindExe();
        if (string.IsNullOrWhiteSpace(exe))
        {
            ShowBindStatus(Loc.T("还没选程序：先点「选择程序文件」或「点选窗口」，再点「确定绑定」"), ok: false);
            return;
        }

        ApplyWinBindExe(exe);     // 内部负责落盘、刷新和"已绑定「…」"的提示
    }

    /// <summary>输入文本：把文本框里的文字写成这个键的参数。</summary>
    private void ConfirmTypeText()
    {
        string text = TypeTextBox.Text ?? "";
        if (text.Length == 0)
        {
            ShowBindStatus(Loc.T("文本框还是空的：填上要输入的文字，再点「确定绑定」"), ok: false);
            TypeTextBox.Focus();
            return;
        }

        var binding = FindInCurrentLayer(CurrentCombo()) ?? AddBinding(CurrentCombo());
        binding.Action = "typeText";
        binding.Arg = text;

        string note = (TypeNoteBox.Text ?? "").Trim();
        binding.Note = note.Length == 0 ? null : note;

        CommitBinding(binding);

        ShowBindStatus(Loc.F("已绑定「{0}」→ 输入 {1} 个字符", SelectedKeyLabel(), text.Length));
        _host?.Notify(Loc.F("{0} → {1}", KeyName.Display(_selectedKey), Loc.T("输入文本")));
    }

    /// <summary>自定义按键：参数在面板里已经落过盘，这里确认它真的配齐了。</summary>
    private void ConfirmCustomKey()
    {
        var spec = CurrentCustomSpec();
        if (!spec.IsReady)
        {
            ShowBindStatus(Loc.T("还没设「要发送的键」：先录一个键，再点「确定绑定」"), ok: false);
            return;
        }

        SaveCustomSpec(spec);     // 再存一次，保证动作是 customKey、参数是最新的

        string keyText = CustomKeyRunner.Canonical(spec.Key);
        ShowBindStatus(Loc.F("已绑定「{0}」→ 自定义按键 {1}", SelectedKeyLabel(), keyText));
        _host?.Notify(Loc.F("{0} → {1}", KeyName.Display(_selectedKey), keyText));
    }

    /// <summary>在当前层里新开一条绑定（还没落盘）。</summary>
    private KeyBinding AddBinding(string combo)
    {
        var binding = new KeyBinding { Combo = combo };
        CurrentLayerKeys.Add(binding);
        return binding;
    }

    /// <summary>
    /// 把改好的绑定落盘，并让所有缓存失效后重画键帽。
    ///
    /// 直接改已有绑定的字段不会改变列表的 Count / 引用，层绑定缓存会认成
    /// "还是老样子"，键帽上显示的仍是旧功能 —— 这也是"点了确定绑定却没反应"
    /// 的一个来源（见 <see cref="ApplySelectedAction"/> 里的同一段说明）。
    /// </summary>
    private void CommitBinding(KeyBinding binding)
    {
        DeviceProfiles.InvalidateBindings();
        if (_host?.Settings.Global != null) _host.Settings.Global.BindingsVersion++;
        _host?.SaveSettings();
        BuildKeyboard();
        BuildMouseKeys();
    }

    private void OnArgChanged(object sender, TextChangedEventArgs e)
    {
        if (_host == null || _suppressEvents) return;
        var binding = FindInCurrentLayer(CurrentCombo());
        if (binding == null) return;

        string text = ArgBox.Text.Trim();

        /* 步进类参数只收数字。
         *
         * 用户很自然会写「5%」或「5个点」，而 <c>int.TryParse</c> 认不出来 ——
         * 结果就是"我明明填了 5，按一下还是跳 10%"，看着像没保存。
         * 这里直接把非数字滤掉，顺手夹到 1~100，填什么都是有效值。 */
        if (IsStepArgAction(binding.Action) && text.Length > 0)
        {
            string digits = new(text.Where(char.IsDigit).Take(3).ToArray());

            if (digits.Length > 0 && int.TryParse(digits, out int n))
            {
                if (n > 100) digits = "100";
                else if (n == 0) digits = "1";      // 0 等于"按了不动"，没有意义
            }

            if (digits != ArgBox.Text)
            {
                _suppressEvents = true;
                try
                {
                    ArgBox.Text = digits;
                    ArgBox.CaretIndex = digits.Length;
                }
                finally { _suppressEvents = false; }
            }

            text = digits;
            UpdateStepHint(binding.Action, text);
        }

        binding.Arg = text;
        _host.SaveSettings();
    }

    /// <summary>步进框下面那行提示跟着输入变，让用户立刻看到"实际会用多少"。</summary>
    private void UpdateStepHint(string actionId, string text)
    {
        int def = DefaultStepFor(actionId);
        string unit = IsVolumeStepAction(actionId) ? Loc.T("音量") : Loc.T("亮度");

        if (string.IsNullOrEmpty(text))
        {
            ArgHint.Text = Loc.F("留空 = 用设置里的 {0}%：按一次{1}变 {2}%", def, unit, def);
            return;
        }

        if (!int.TryParse(text, out int v)) return;

        string extra = string.Empty;
        if (IsVolumeStepAction(actionId))
        {
            /* 系统音量是按档走的（通常 2%），设定值不是整数倍时要累计补偿。
             *
             * 这里**不能**去问 VolumeService.StepPercent()：那是 COM 调用，
             * 会在界面线程上把音频端点建起来，而动作队列是另一条 STA 线程 ——
             * 跨单元拿同一个接口指针会出问题。所以只做算术提示。 */
            if (v % 2 != 0)
                extra = Loc.F("（系统每档 2%，会按次数平均凑成 {0}%）", v);
        }

        ArgHint.Text = Loc.F("按一次{0}变 {1}%{2}；按住不放仍按 1% 细调", unit, v, extra);
    }

    private void OnClearClick(object sender, RoutedEventArgs e)
    {
        if (_host == null) return;
        var binding = FindInCurrentLayer(CurrentCombo());
        if (binding != null)
        {
            /* 备注也一起清 —— 备注就是"这个绑定叫什么"，
             * 绑定清了还留着它，用户看到的就是"文字没了，备注还在"。 */
            InputPlus.UI.AppHost.ClearBinding(binding);
            _host.SaveSettings();
        }
        SelectKey(_selectedKey);
        _host.Notify(Loc.F("{0} 已清除绑定", KeyName.Display(_selectedKey)));
    }

    private void OnTestClick(object sender, RoutedEventArgs e)
    {
        if (_host == null) return;
        string combo = CurrentCombo();
        var binding = FindInCurrentLayer(combo);
        if (binding == null || !binding.IsBound) { _host.Notify(Loc.T("这个按键还没有绑定功能")); return; }
        _host.InvokeAction(binding.Action, binding.Arg);
    }

    /// <summary>
    /// 自定义按键：弹出捕获窗口，用户按下的键即成为新的绑定目标。
    ///
    /// 键盘上画出来的键之外，也支持小键盘、媒体键、浏览器键等
    /// （这些键的 VK 在 WPF 键盘事件里拿不到，必须走低级键盘钩子）。
    /// </summary>
    /// <summary>
    /// 当前编辑目标对应的 combo ID。
    ///
    /// 层内修饰键（<see cref="_layer"/>）就是组合键的修饰部分 ——
    /// 自定义按键捕获到 Ctrl+Shift+K 时，直接把 `_layer` 设成 Ctrl|Shift、
    /// 把 `_selectedKey` 设成 "k"，于是这里一律用同一个公式，
    /// 不存在"捕获到的修饰键被丢掉"的可能。
    ///
    /// **非修饰键子层**（tab / f13 / capslock…）没有修饰位，靠键名前缀区分：
    /// 引擎拼的是 <c>caps_tab_q</c>（见 HotkeyEngine.ComboForSubLayer）。
    /// 以前这里不拼前缀，点了「+ Tab」之后键帽读写的还是 caps_q ——
    /// 等于在改基础层，而引擎查的 caps_tab_q 永远没人写，子层形同虚设。
    /// </summary>
    private string CurrentCombo() => ComboFor(_selectedKey);

    /// <summary>某个物理键在当前层/当前子层下的 combo ID。</summary>
    private string ComboFor(string keyId) => ComboFor(_subLayerKey, _layer, keyId);

    /// <summary>
    /// 拼 combo ID 的**唯一**规则（引擎与界面必须一致）。
    ///
    /// * 直接按：<c>caps_q</c>
    /// * 修饰键子层：<c>caps_ctrl_q</c>（修饰位由 mods 表达）
    /// * 非修饰键子层：<c>caps_tab_q</c>（子层键当前缀）
    ///
    /// 抽成静态是为了让自检能直接断言，不必去启动整个界面。
    /// </summary>
    internal static string ComboFor(string? subLayerKey, KeyModifiers mods, string keyId)
    {
        string prefix = string.IsNullOrEmpty(subLayerKey) || IsModifierOnlySubLayer(subLayerKey)
            ? ""
            : subLayerKey + "_";
        return KeyName.BuildComboEx(mods, prefix + keyId);
    }

    /// <summary>子层键是不是纯修饰键组合（ctrl / ctrl_shift / lalt…）。</summary>
    internal static bool IsModifierOnlySubLayer(string? subKey)
    {
        if (string.IsNullOrWhiteSpace(subKey)) return false;
        foreach (string part in subKey.Split('_', StringSplitOptions.RemoveEmptyEntries))
        {
            switch (part.ToLowerInvariant())
            {
                case "ctrl" or "lctrl" or "rctrl":
                case "shift" or "lshift" or "rshift":
                case "alt" or "lalt" or "ralt":
                case "win" or "lwin" or "rwin":
                    continue;
                default:
                    return false;
            }
        }
        return true;
    }

    /// <summary>层内修饰键的中文说明（界面提示用）。</summary>
    private static string ModifierText(KeyModifiers m)
    {
        if (m == KeyModifiers.None) return Loc.T("直接按");
        var parts = new List<string>();
        if (m.HasFlag(KeyModifiers.Ctrl)) parts.Add("Ctrl");
        if (m.HasFlag(KeyModifiers.Shift)) parts.Add("Shift");
        if (m.HasFlag(KeyModifiers.Alt)) parts.Add("LAlt");
        if (m.HasFlag(KeyModifiers.Win)) parts.Add("Win");
        return "+ " + string.Join(" + ", parts);
    }
}
