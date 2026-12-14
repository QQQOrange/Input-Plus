using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media.Animation;
using System.Windows.Threading;
using InputPlus.Core;
using InputPlus.Core.Actions;
using InputPlus.Core.Input;
using InputPlus.Core.Macro;
using InputPlus.Core.Settings;
using InputPlus.UI.Controls;
using InputPlus.UI.Windows;
using Macro = InputPlus.Core.Settings.Macro;

namespace InputPlus.UI.Views;

public partial class MacrosView : UserControl
{
    /// <summary>
    /// 宿主，但只要求 <see cref="IMacrosHost"/> 那九个成员（TD-06，v1.9.31）。
    ///
    /// 以前这里是 `AppHost?`：构造一个 AppHost 会起钩子、读设置、连 Qbar，
    /// 自检里根本造不出来，于是"切分类不许改配置"这条铁律只能靠代码结构保证。
    /// 收窄之后自检能造一个内存替身，真的跑一遍那条断言。
    /// </summary>
    private IMacrosHost? _host;

    private static readonly HashSet<string> ModifierKeyNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "ctrl", "control", "lctrl", "rctrl",
        "alt", "lalt", "ralt",
        "shift", "lshift", "rshift",
        "win", "lwin", "rwin",
    };
    private Macro? _editing;

    /// <summary>
    /// 每个步骤**各自**记住的筛词（TD-04，v1.9.31）。
    ///
    /// 以前 `BindStepEditor` 无条件把 <c>ActionSearchBox.SearchText</c> 清空。那是有理由的：
    /// 重建列表时若带着旧词，用户改完参数回来会发现下拉里只剩一条（或者是空的），
    /// 看着像"功能没了"。但这个"安全"的代价是：想筛着同一个词连改几步，每切一步
    /// 就得重打一遍词 —— 而"改宏"这个动作本身就是连着改好几步的。
    ///
    /// 所以改成**按步骤记账**：谁的词就还给谁。key 用对象本身（`MacroStep` 是可变
    /// POCO、没有 Id），所以必须在步骤被删掉时清理 —— 见 `PruneStepFilters`。
    ///
    /// ★ 有一条硬约束：记住的词**不许把这一步自己的动作挡在外面**。
    /// 否则回填时 `SelectAction(step.ActionId)` 找不到那一项，用户会看到
    /// "我的步骤换成别的动作了"。回填里有这道校验，见 BindStepEditor 的 action 分支。
    /// </summary>
    private readonly Dictionary<MacroStep, string> _stepFilters = new();

    /// <summary>清掉已经不在当前宏里的步骤的筛词（删步骤 / 换宏 / 宏被删都会走到）。</summary>
    private void PruneStepFilters(Macro? m)
    {
        if (_stepFilters.Count == 0) return;

        if (m == null) { _stepFilters.Clear(); return; }

        var live = new HashSet<MacroStep>(m.Steps);
        foreach (var dead in _stepFilters.Keys.Where(k => !live.Contains(k)).ToList())
            _stepFilters.Remove(dead);
    }

    /// <summary>程序化填充控件时置 true，避免把回填当成用户输入再存一遍。</summary>
    private bool _suppress;

    /// <summary>正在重设宏列表（此时的选中变化不是用户操作）。</summary>
    private bool _reloading;

    // 录制器放在 AppHost 上而不是这里：页面会被缓存复用，
    // 但万一被重建，本地字段就丢了，录制会"点了没反应"。

    public MacrosView()
    {
        InitializeComponent();
        LiveList.ItemsSource = _live;
        // 让控件本身可以拿焦点：录制开始后焦点不能留在按钮上，
        // 否则用户打个空格就把录制停了（Button 被聚焦时空格 = 点击）
        Focusable = true;
        Loaded += OnLoaded;
        Unloaded += OnUnloaded;
    }

    public void Initialize(AppHost host) => Initialize((IMacrosHost)host);

    /// <summary>自检用：只接窄接口，不要求宿主正体（见 <see cref="IMacrosHost"/> 的注释）。</summary>
    internal void InitializeForTest(IMacrosHost host) => Initialize(host);

    private void Initialize(IMacrosHost host)
    {
        _host = host;
        // 订阅录制事件：页面可能在 Initialize 之前 Loaded 过（_host 为空时 OnLoaded 早退），
        // 这里补上，保证实时列表能收到按键。
        host.MacroRecorder.Recorded -= OnRecorderEvent;
        host.MacroRecorder.Recorded += OnRecorderEvent;
        LoadFixedDelay();
        Reload();
    }

    /// <summary>
    /// 每次进入页面都会触发（页面是缓存的，Initialize 只跑一次）。
    ///
    /// 订阅放在这里而不是构造里：切到别的页面时 Unloaded 会退订，
    /// 录制还在后台继续，回来时必须重新接上并补回已经录下的部分。
    /// </summary>
    private void OnLoaded(object sender, RoutedEventArgs e)
    {
        if (_host == null) return;
        var rec = _host.MacroRecorder;
        rec.Recorded -= OnRecorderEvent;
        rec.Recorded += OnRecorderEvent;

        LoadFixedDelay();
        if (rec.IsRecording) ResumeLive();
        else ApplyIdleUi();
    }

    private void OnUnloaded(object sender, RoutedEventArgs e)
    {
        if (_host?.MacroRecorder is { } rec) rec.Recorded -= OnRecorderEvent;
        // 注意：定时器不停 —— 录制还在继续，悬浮条要照常刷新
    }

    private Macro? Selected => MacroList.SelectedItem as Macro;

    /// <summary>录制器（由 AppHost 持有，页面重建也不会丢）。</summary>
    private MacroRecorder Recorder => _host?.MacroRecorder ?? throw new InvalidOperationException(Loc.T("未初始化"));

    // ---------------- 列表 ----------------

    /// <summary>重新载入列表（页面再次显示时也会调用）。</summary>
    public void Reload()
    {
        if (_host == null) return;

        /* 重设 ItemsSource 会让 ListBox 先清空选择，进而触发一次
         * SelectionChanged(null) —— 早先没挡住这一下，_editing 被清成 null，
         * 于是"切走再切回宏页"右侧就空了，之前正在编辑的宏也丢了。
         * 这里用 _reloading 把重载期间的选中变化挡掉，重载完再按 ID 选回来。 */
        string? keepId = _editing?.Id;

        _reloading = true;
        MacroList.ItemsSource = null;
        MacroList.ItemsSource = _host.Settings.Macros.ToList();
        _reloading = false;

        var macros = _host.Settings.Macros;
        var target = (keepId != null ? macros.FirstOrDefault(m => m.Id == keepId) : null)
                     ?? macros.FirstOrDefault();

        EmptyHint.Visibility = macros.Count == 0 ? Visibility.Visible : Visibility.Collapsed;

        if (target != null)
        {
            // 走 OnMacroSelected 把名称/重复/步骤一起回填
            MacroList.SelectedItem = target;
        }
        else
        {
            _editing = null;
            _selectedStep = -1;
            NameBox.Text = "";
            RepeatBox.Text = "1";
            RefreshSteps();
            StatusText.Text = Loc.T("选一个工作流，或新建一个");
        }
    }

    private void OnMacroSelected(object sender, SelectionChangedEventArgs e)
    {
        if (_reloading) return;          // 列表重载引起的空选择，不是用户在点

        var m = Selected;
        _editing = m;

        NameBox.Text = m?.Name ?? "";
        RepeatBox.Text = (m?.Repeat ?? 1).ToString();
        _selectedStep = -1;
        RefreshSteps();
        StatusText.Text = m == null ? Loc.T("选一个工作流，或新建一个") : Loc.F("{0} 步 · 时长约 {1}", m.Steps.Count, m.DurationText);
    }

    private void RefreshSteps(bool keepSelection = false)
    {
        var m = _editing;

        /* 步骤被删 / 换了宏 → 它们的筛词没有主人了。不清会一直挂着（引用的是
         * 已经不在任何宏里的 POCO），宏开开关关几次就是一片僵尸条目。 */
        PruneStepFilters(m);

        if (m == null)
        {
            _stepRows = new List<StepVm>();
            StepList.ItemsSource = null;
            StepEditor.Visibility = Visibility.Collapsed;
            StepCount.Text = "";
            StepEmpty.Visibility = Visibility.Collapsed;
            return;
        }

        int want = _selectedStep;
        var rows = new List<StepVm>();
        for (int i = 0; i < m.Steps.Count; i++)
        {
            rows.Add(new StepVm(i + 1, i, Describe(m.Steps[i])));
        }

        _stepRows = rows;
        StepList.ItemsSource = rows;
        StepCount.Text = m.Steps.Count == 0 ? "" : Loc.F("共 {0} 步 · 约 {1}", m.Steps.Count, m.DurationText);
        StepEmpty.Visibility = m.Steps.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        RefreshFlowHint(m);
        StatusText.Text = m.Steps.Count == 0 ? Loc.T("还没有步骤，先录制或插入") : Loc.F("共 {0} 步", m.Steps.Count);

        if (keepSelection && want >= 0 && want < rows.Count)
        {
            StepList.SelectedIndex = want;
        }
        else if (keepSelection)
        {
            _selectedStep = -1;
            StepEditor.Visibility = Visibility.Collapsed;
        }
    }

    private string Describe(MacroStep s) => s.Kind switch
    {
        "keyDown" => Loc.F("按下 {0}", KeyName.Display(s.Key)),
        "keyUp" => Loc.F("抬起 {0}", KeyName.Display(s.Key)),
        "delay" => Loc.F("等待 {0} ms", s.DelayMs),
        "delayRandom" => Loc.F("等待 {0}~{1} ms（随机）", s.MinMs, s.MaxMs),
        "text" => Loc.F("输入「{0}」", Truncate(s.Text, 24)),

        // 流程控制：标记本身也要有可读的名字，否则列表里显示原始 id
        "if" => Loc.F("如果 {0}", MacroCondition.Describe(s.Cond, s.CondValue, s.Not)),
        "else" => Loc.T("否则"),
        "endIf" => Loc.T("结束如果"),
        "loop" => LoopText(s),
        "endLoop" => Loc.T("结束循环"),
        "waitFor" => Loc.F("等待 {0}（最多 {1} ms）",
            MacroCondition.Describe(s.Cond, s.CondValue, s.Not), s.TimeoutMs),
        "retry" => Loc.F("重试块（最多 {0} 次）", s.Count),
        "action" => string.IsNullOrWhiteSpace(s.ActionId)
            ? Loc.T("执行动作（未选择）")
            : Loc.F("执行 {0}", ActionCatalog.TitleOf(s.ActionId) ?? s.ActionId),
        "setVar" => string.IsNullOrWhiteSpace(s.VarName)
            ? Loc.T("设置变量（未命名）")
            : Loc.F("设置 {0} = 「{1}」", s.VarName, Truncate(s.VarValue, 18)),
        "endRetry" => Loc.T("结束重试"),

        /* 鼠标位置的文案由 MacroPoint 出（和取点窗口、播放器共用一份说辞），
         * 这里再拼一遍只会让"界面上写的"和"播放时做的"说法不一致。 */
        MacroPoint.KindClick or MacroPoint.KindMove => MacroPoint.Describe(s),

        "capture" => Loc.F("取值 {0} → {1}", CaptureSourceLabel(s.Source),
            string.IsNullOrWhiteSpace(s.VarName) ? "?" : s.VarName),

        MacroCalls.Kind => CallText(s),

        _ => s.Kind,
    };

    /// <summary>
    /// 「调用」那一行。
    ///
    /// 目标被删掉 / 名字改过时把**存的原文**写出来：这一行是用户唯一能看出"哪一步要改"的地方，
    /// 统一显示成「未选择」的话，他就得一步步点开找。
    /// </summary>
    private string CallText(MacroStep s)
    {
        string key = (s.Text ?? "").Trim();
        if (key.Length == 0) return Loc.T("调用工作流（未选择）");

        var target = MacroCalls.Resolve(_host?.Settings.Macros, key);
        return Loc.F("调用 {0}", target?.DisplayName ?? key);
    }

    /// <summary>循环步骤的一行描述：次数 + 计数变量（填了才显示）。</summary>
    private static string LoopText(MacroStep s)
    {
        string body = s.Count <= 0 ? Loc.T("循环（一直）") : Loc.F("循环 {0} 次", s.Count);

        /* 变量名是默认值 i 时不额外写出来：绝大多数宏只有一层循环，
         * 每行都挂一句 "· 计 i" 只会让列表变吵。 */
        return string.IsNullOrWhiteSpace(s.VarName) || s.VarName == MacroVars.DefaultLoopVar
            ? body
            : Loc.F("{0} · 计数变量 {1}", body, s.VarName);
    }

    private static string Truncate(string s, int n) =>
        string.IsNullOrEmpty(s) ? "" : (s.Length <= n ? s : s[..n] + "…");

    /// <summary>
    /// 取值来源 id → 界面文字。
    ///
    /// 清单本身读 <see cref="MacroPlayer.CaptureSources"/>（不另抄一份，免得"能选的"和"播放器认识的"漂开），
    /// 标签在这里给：id 是机器名，用户看到 "windowTitle" 只会更糊涂。
    /// 认不出的 id 原样显示 —— 以后加来源时旧界面至少还能看出是哪一条，而不是一片空白。
    /// </summary>
    private static string CaptureSourceLabel(string? id) => id switch
    {
        "clipboard" => Loc.T("剪贴板文本"),
        "selection" => Loc.T("最近选中的文字"),
        "history" => Loc.T("剪贴板历史第 N 条"),
        "windowTitle" => Loc.T("前台窗口标题"),
        "process" => Loc.T("前台进程名"),
        "path" => Loc.T("资源管理器当前路径"),
        "date" => Loc.T("今天日期"),
        "time" => Loc.T("当前时间"),
        "now" => Loc.T("当前日期时间"),
        _ => id ?? "",
    };

    // ---------------- 录制 ----------------

    /// <summary>实时列表的数据源（录制时每个按键一行）。</summary>
    private readonly ObservableCollection<LiveRow> _live = new();

    /// <summary>上一条事件的时间戳，用来判断中间要不要插"等待"行（-1 = 还没有）。</summary>
    private long _lastEventMs = -1;

    /// <summary>最近按下的键（悬浮条和统计行显示）。</summary>
    private string _lastKeyLabel = "";

    private DispatcherTimer? _tick;
    private DispatcherTimer? _playTick;

    // 播放中标志。**不能靠 StatusText.Text.StartsWith("播放中") 判断** ——
    // 英文界面下状态行是 "Playing…"，拿中文去比永远不成立，
    // 于是播放结束后状态行停在"播放中"，而且这个 bug 只在切到英文时才出现。
    private bool _playing;
    private bool _playStarting;
    private string? _recordTargetId;

    private void OnRecordClick(object sender, RoutedEventArgs e)
    {
        if (_host == null)
        {
            CoreLog.Warn("宏录制按钮被点击，但 MacrosView 尚未 Initialize（_host 为空）");
            return;
        }
        var rec = Recorder;

        // 确保实时列表订阅在位：OnLoaded 可能因初始化时序错过订阅，
        // 这里补一次，保证按键能实时显示。
        rec.Recorded -= OnRecorderEvent;
        rec.Recorded += OnRecorderEvent;

        if (rec.IsRecording)
        {
            // 一个键都没按就停止：不生成空宏（列表里堆一串"新宏 HH:mm:ss"毫无意义）
            if (rec.EventCount == 0)
            {
                rec.Abort();
                _host.SetMacroRecorder(null);
                StopTick();
                RecordingHudWindow.HideHud();
                ApplyIdleUi();
                RecordStatus.Text = Loc.T("这次没有录到按键，没有生成工作流");
                _host.Notify(Loc.T("这次没有录到按键，没有生成工作流"));
                Focus();
                return;
            }

            // 停止录制 -> 生成宏（如果当前正在编辑某个宏，就追加到它，而不是另建一条）
            var recorded = rec.Stop(Loc.T("新工作流 ") + Loc.FormatTime(DateTime.Now), FixedDelayMs);

            /* 这条对照日志是给"录不到按键"准备的定位信息：
             *   钩子增加 > 0、录制 0 个 → 事件没进录制器（挂载/实例问题）；
             *   钩子增加 == 0            → 钩子压根没收到键（被拦截 / 没起来）。 */
            CoreLog.Info($"宏录制结束：录制到 {rec.EventCount} 个事件" +
                         /* ★ 1.9.19：这两个标签以前写着"钩子 / Raw Input 补录"，但 `Record`
                          * （这里的第一格）的上游**不止低级钩子** —— 自家窗口在前台时
                          * `RawFallbackActive` 会把 Raw 键经 `FeedFromRaw` 喂进引擎，
                          * 再落到 `MacroRecorder.Record`。照着"钩子"去查会查错方向
                          * （现场那对同毫秒的同名事件就是这么被误读成"钩子记了两次"的）。
                          * 改成如实描述"谁交付的"，判定口径仍然是"哪条路先记上算哪条路"。 */
                         $"（引擎交付 {rec.HookEventCount} / Raw 直录 {rec.RawEventCount}），" +
                         $"钩子期间累计增加 {_host.Engine.KeyEventCount - _hookCountAtStart} 个" +
                         /* ★ 1.9.20：给外部脚本一个**不随中文措辞变动**的机器可读锚。
                          * 中文文案改过好几次（"钩子/Raw 补录" → "引擎交付/Raw 直录"），
                          * 任何靠中文子串解析的脚本都会静默失效。键名与顺序是契约。 */
                         $" [macro end hook={rec.HookEventCount} raw={rec.RawEventCount}]");
            _host.SetMacroRecorder(null);          // 告诉引擎：录制结束

            /* 关键修复：录制按钮不再“无条件新建宏”。
             * 用户先选中/新建了一个宏，再点录制，本意是往这个宏里加步骤；
             * 以前这里一律 Macros.Add(...)，于是编辑完就多出一条新宏，
             * 原来的绑定还指向旧宏，表现就是“触发宏没反应、测试播放也没反应”。 */
            var target = _recordTargetId != null
                ? _host.Settings.Macros.FirstOrDefault(m => m.Id == _recordTargetId)
                : null;

            if (target != null)
            {
                target.Steps.AddRange(recorded.Steps);
                _editing = target;
                SaveAndRebuild();
                Reload();
                RecordStatus.Text = Loc.F("已追加到「{0}」· 共 {1} 步 · {2}",
                    target.Name, target.Steps.Count, target.DurationText);
                _host.Notify(Loc.F("已追加 {0} 步到「{1}」", recorded.Steps.Count, target.Name));
            }
            else
            {
                _host.Settings.Macros.Add(recorded);
                _editing = recorded;
                SaveAndRebuild();
                Reload();
                RecordStatus.Text = Loc.F("已生成「{0}」· {1} 步 · {2}",
                    recorded.Name, recorded.Steps.Count, recorded.DurationText);
                _host.Notify(Loc.F("工作流已录制：{0} 步", recorded.Steps.Count));
            }

            bool hasModifier = recorded.Steps.Any(s => s.Kind == "keyDown");
            bool hasLetter = recorded.Steps.Any(s => s.Kind == "keyDown" &&
                !ModifierKeyNames.Contains(s.Key));
            if (hasModifier && !hasLetter)
                _host.Notify(Loc.T("这个工作流只录到了 Ctrl/Alt/Shift，没有字母键；快捷键工作流请把最后一个字母也录进去"));

            _recordTargetId = null;
            StopTick();
            RecordingHudWindow.HideHud();
            ApplyIdleUi();
            Focus();                       // 焦点从"停止并保存"按钮上挪开，别再被下一次敲键触发
            return;
        }

        /* 开始录制前先确认键盘钩子在活着 —— 录制吃的是**主钩子**送来的事件，
         * 钩子没起来的话，界面会进入录制态却一个键都收不到，用户看到的就是
         * "点了开始录制，完全没反应"。这里先自愈一次，再把真实状态说出来。 */
        if (!_host.Engine.IsHookAlive)
        {
            _host.Engine.RestartHook();
            for (int i = 0; i < 12 && !_host.Engine.IsHookAlive; i++) Thread.Sleep(25);
        }

        /* ★ 1.9.18：`IsHookAlive` 只看"钩子挂在链上"（_running + NativeHook.IsActive），
         * **泵线程死了它照样报正常** —— 现场那条"钩子=正常，钩子响应=正常"就是假绿，
         * 而录制里一个键都收不到（用户报的"录制过程当中键盘钩子也掉了"）。
         * 这里补一条真实判据：钩子在但泵不在，就先只重建泵（不重装钩子，没有空窗）。
         * 注意**不改** `IsHookAlive` 的既有语义 —— 别处还在用它。 */
        if (_host.Engine.IsHookAlive && !_host.Engine.HookPumpAlive)
        {
            CoreLog.Warn($"宏录制开始前：键盘钩子在、但原生泵线程已停（最后一次心跳在 " +
                         $"{_host.Engine.HookPumpStalledText}，累计心跳 {_host.Engine.HookPumpBeats}）" +
                         "—— 先重建泵线程（不重装钩子）");
            _host.Engine.EnsureHookPump("开始宏录制前");
            Thread.Sleep(60);
        }
        bool hookAlive = _host.Engine.IsHookAlive;
        bool pumpAlive = _host.Engine.HookPumpAlive;

        // 开始录制：钩子继续透传，只记录事件
        rec.Start();
        _host.SetMacroRecorder(rec);
        _recordTargetId = _editing?.Id;   // 记住这次录到哪个宏里；null = 录完新建
        _hookCountAtStart = _host.Engine.KeyEventCount;

        /* 探活：钩子"被系统摘掉"和"线程卡死"时，句柄与 IsHookAlive 都还是正常的，
         * 但从这一刻起一个键都收不到 —— 这是"点了开始录制完全没反应"最常见的原因。 */
        bool hookResponds = _host.Engine.PingHook(400);
        CoreLog.Info($"宏录制开始：钩子={(hookAlive ? "正常" : "失效")}，" +
                     $"泵={(pumpAlive ? "正常" : "已停")}，" +
                     $"钩子响应={(hookResponds ? "正常" : "无响应")}，" +
                     $"引擎={(_host.Engine.Enabled ? "启用" : "已暂停")}，" +
                     $"已挂到引擎={(ReferenceEquals(_host.Engine.MacroRecorder, rec) ? "是" : "否")}，" +
                     $"钩子累计收到={_hookCountAtStart}" +
                     (_host.Engine.HookNativeMode
                         ? $"，原生累计收到={_host.Engine.HookNativeEventCount}，泵心跳={_host.Engine.HookPumpBeats}"
                         : ""));

        /* 钩子在、泵不在 —— 这种"半个钩子"要单独说清，否则用户只会看到"点了没反应"。
         * 只提示不折腾：录制已经开始，重装钩子会打断键序。 */
        if (hookAlive && !pumpAlive)
        {
            _host.Notify(Loc.T("键盘钩子的消费线程没在跑，这次录制可能收不到按键 —— " +
                               "请先停止录制重启程序，或到「测试」页看钩子状态"));
        }

        if (!hookAlive)
        {
            _host.Notify(Loc.T("键盘钩子没在工作，这次录制收不到按键 —— 到「测试」页看钩子状态，" +
                               "或运行 InputPlus.exe --diag 查原因"));
        }
        _live.Clear();
        _lastEventMs = -1;
        _lastKeyLabel = "";
        ApplyRecordingUi();
        StartTick();
        Focus();                       // 见 ctor 注释：焦点绝不能留在按钮上
        CoreLog.Info("宏录制开始");
    }

    private void OnCancelRecordClick(object sender, RoutedEventArgs e)
    {
        if (_host == null || !Recorder.IsRecording) return;
        Recorder.Abort();
        _host.SetMacroRecorder(null);
        _recordTargetId = null;
        StopTick();
        RecordingHudWindow.HideHud();
        ApplyIdleUi();
        RecordStatus.Text = Loc.T("已取消这次录制");
        _host.Notify(Loc.T("已取消录制"));
    }

    /// <summary>
    /// 钩子线程回调：立刻把事件转交界面线程。
    /// 这里**绝不能**碰控件、也不能同步等待 —— 拖慢钩子会被系统摘钩。
    /// </summary>
    private void OnRecorderEvent(int vk, bool down, long ms)
    {
        Dispatcher.BeginInvoke(new Action(() => AppendLive(vk, down, ms)));
    }

    private void AppendLive(int vk, bool down, long ms)
    {
        // 排队期间可能已经点了停止，这种"尾巴"直接丢掉
        if (_host?.MacroRecorder is not { IsRecording: true }) return;
        AddLiveRow(vk, down, ms);
        LiveScroll.ScrollToEnd();
    }

    /// <summary>把一条事件变成实时行（必要时先补一行"等待 N ms"，和最终宏完全一致）。</summary>
    private void AddLiveRow(int vk, bool down, long ms)
    {
        if (_lastEventMs >= 0)
        {
            int gap = (int)(ms - _lastEventMs);
            if (gap >= MacroRecorder.MinDelayMs) _live.Add(LiveRow.Delay(gap));
        }
        _lastEventMs = ms;

        string name = KeyName.NameOf(vk) ?? $"vk0x{vk:X2}";
        _lastKeyLabel = KeyName.Display(name) + (down ? " ↓" : " ↑");
        _live.Add(LiveRow.Key(ms, KeyName.Display(name), down));

        // 长时间录制时限制行数：界面不需要 5000 行，内存和滚动都会受影响
        if (_live.Count > 400) _live.RemoveAt(0);
    }

    /// <summary>页面重新进入 / 被重建时，用录制器的快照把实时列表补回来。</summary>
    private void ResumeLive()
    {
        _live.Clear();
        _lastEventMs = -1;
        _lastKeyLabel = "";
        foreach (var e in Recorder.Snapshot()) AddLiveRow(e.Vk, e.Down, e.Ms);
        ApplyRecordingUi();
        StartTick();
        LiveScroll.ScrollToEnd();
    }

    private void StartTick()
    {
        if (_tick == null)
        {
            _tick = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(100) };
            _tick.Tick += OnTick;
        }
        _tick.Start();
    }

    private void StopTick() => _tick?.Stop();

    /// <summary>每 100ms 刷新一次时长/事件数，并同步悬浮条。</summary>
    private void OnTick(object? sender, EventArgs e)
    {
        var rec = _host?.MacroRecorder;
        if (rec == null || !rec.IsRecording) { StopTick(); return; }

        long ms = rec.ElapsedMs;
        int count = rec.EventCount;
        string clock = RecordingHudWindow.Format(ms);

        RecordStatus.Text = Loc.F("录制中… {0} · {1} 个事件", clock, count);

        string stuck = ZeroEventHint(_host?.Engine.IsHookAlive == true, ms);
        LiveStats.Text = count == 0
            ? (stuck.Length > 0 ? stuck : Loc.T("等待第一个按键…"))
            : Loc.F("{0} 个事件 · {1} · 停止后约 {2} 步", count, clock, _live.Count);

        RecordingHudWindow.UpdateHud(ms, count, _lastKeyLabel);

        // 主窗口在前台时没必要再浮一条（屏幕上已经有实时列表了）
        if (Window.GetWindow(this)?.IsActive == true) RecordingHudWindow.HideHud();
        else RecordingHudWindow.ShowHud();
    }

    private void ApplyRecordingUi()
    {
        RecordButton.Content = Loc.T("■ 停止并保存");
        if (TryFindResource("Button.Danger") is Style danger) RecordButton.Style = danger;
        CancelRecordButton.Visibility = Visibility.Visible;
        RecDotIdle.Visibility = Visibility.Collapsed;
        RecDotRec.Visibility = Visibility.Visible;
        RecBadgeIdle.Visibility = Visibility.Collapsed;
        RecBadgeRec.Visibility = Visibility.Visible;
        RecTitle.Text = Loc.T("正在录制");
        RecHint.Text = Loc.T("照常操作键盘即可，每按一个键会立刻出现在下面；停止后自动生成可编辑的步骤。");
        StartPulse();

        // 整块右侧换成"录制监视器"：录制时看步骤列表没有意义，
        // 而且这时候改步骤只会让人分不清"屏幕上的"和"正在录的"
        StepsCard.Visibility = Visibility.Collapsed;
        LivePanel.Visibility = Visibility.Visible;

        // 左侧也锁住：录制中"新建/删除/测试播放"都会把状态搅乱
        // （测试播放还会把自己的按键录进去）。
        // 列表用 IsHitTestVisible 而不是 IsEnabled —— 禁用态会把列表刷成系统灰白底，
        // 在深色主题里非常刺眼。
        ListActions.IsEnabled = false;
        MacroList.IsHitTestVisible = false;
        MacroList.Opacity = 0.55;

        // 录制中取点会把用户的注意力从键盘上带走，而且取点期间按的键会被录进去
        PickPointButton.IsEnabled = false;
    }

    private void ApplyIdleUi()
    {
        RecordButton.Content = Loc.T("● 开始录制");
        if (TryFindResource("Button.Primary") is Style primary) RecordButton.Style = primary;
        CancelRecordButton.Visibility = Visibility.Collapsed;
        RecDotIdle.Visibility = Visibility.Visible;
        RecDotRec.Visibility = Visibility.Collapsed;
        RecBadgeIdle.Visibility = Visibility.Visible;
        RecBadgeRec.Visibility = Visibility.Collapsed;
        RecTitle.Text = Loc.T("录制工作流");
        RecHint.Text = Loc.T("点「开始录制」后照常操作键盘，按键会立刻出现在下面。录制期间不影响正常输入。");
        StopPulse();
        LivePanel.Visibility = Visibility.Collapsed;
        StepsCard.Visibility = Visibility.Visible;
        ListActions.IsEnabled = true;
        MacroList.IsHitTestVisible = true;
        MacroList.Opacity = 1;
        PickPointButton.IsEnabled = true;
    }

    private void StartPulse()
    {
        var pulse = new DoubleAnimation(1, 0.25, TimeSpan.FromMilliseconds(620))
        {
            AutoReverse = true,
            RepeatBehavior = RepeatBehavior.Forever,
        };
        RecDotRec.BeginAnimation(OpacityProperty, pulse);
    }

    private void StopPulse()
    {
        RecDotRec.BeginAnimation(OpacityProperty, null);
        RecDotRec.Opacity = 1;
    }

    // ---------------- 增删 ----------------

    /// <summary>
    /// 保存设置并重建动作表。
    ///
    /// 宏在动作表里是以「播放宏：xxx」的形式注册的，动作表不重建的话
    /// 新建的宏不会出现在「按键映射」页的功能下拉里 —— 用户就绑不上它。
    /// 这就是"通过触发键进层后按键绑不了宏"的原因。
    /// </summary>
    private void SaveAndRebuild()
    {
        if (_host == null) return;
        _host.SaveSettings();
        _host.RebuildActions();
    }

    private void OnNewClick(object sender, RoutedEventArgs e)
    {
        if (_host == null) return;
        var m = new Macro { Name = Loc.T("新工作流"), Repeat = 1 };
        _host.Settings.Macros.Add(m);
        _editing = m;
        SaveAndRebuild();
        Reload();
        NameBox.Focus();
        NameBox.SelectAll();
    }

    private void OnDeleteClick(object sender, RoutedEventArgs e)
    {
        if (_host == null || _editing == null) return;
        string name = _editing.Name;

        if (!AppDialog.ConfirmDanger(Window.GetWindow(this),
                Loc.F("确定删除工作流「{0}」吗？\n\n这一步无法撤销。", name),
                Loc.T("删除工作流"), Loc.T("删除")))
            return;

        _host.Settings.Macros.RemoveAll(m => m.Id == _editing.Id);
        _editing = null;
        SaveAndRebuild();
        Reload();
        _host.Notify(Loc.F("已删除工作流「{0}」", name));
    }

    private async void OnTestClick(object sender, RoutedEventArgs e)
    {
        if (_host == null || _editing == null)
        {
            StatusText.Text = Loc.T("先选一个工作流");
            return;
        }
        if (_editing.Steps.Count == 0)
        {
            StatusText.Text = Loc.T("这个工作流还没有步骤");
            return;
        }
        if (_playing || _playStarting) return;

        /* 测试播放最容易“看起来没生效”的原因：用户点完按钮后，
         * 焦点还在 Input Plus 自己的窗口里，宏敲出来的键全打在了
         * 本程序界面上。先给 3 秒倒计时，让用户切到记事本/浏览器等目标窗口。
         *
         * 这段等待也让按键注入线程与前台窗口切换错开，避免前几个键
         * 落在正在失焦的窗口上。 */
        string macroId = _editing.Id;
        _playStarting = true;
        try
        {
            for (int remaining = 3; remaining > 0; remaining--)
            {
                StatusText.Text = Loc.F("{0} 秒后开始，请切到目标窗口…", remaining);
                await Task.Delay(1000);
                if (_host == null) return;
            }

            var macro = _host.Settings.Macros.FirstOrDefault(m => m.Id == macroId) ?? _editing;
            if (macro == null || macro.Steps.Count == 0)
            {
                StatusText.Text = Loc.T("这个工作流已经被删除了");
                return;
            }

            if (!_host.Playback.TryPlay(macro, null, onCompleted: () =>
                    Dispatcher.BeginInvoke(OnPlayFinished)))
            {
                // 配对错误之类：直接说清楚哪一条不对，别让用户对着不动的界面猜
                _playing = false;
                StatusText.Text = Loc.F("没能播放：{0}",
                    _host.Playback.LastError ?? Loc.T("未知原因"));
                return;
            }

            _playing = true;
            StatusText.Text = Loc.T("播放中…按 Esc 或点「停止」可中断");
            StopPlayButton.Visibility = Visibility.Visible;
            ClearCurrentMarker();
            StartPlayTick();
        }
        finally
        {
            _playStarting = false;
        }
    }

    /// <summary>停止正在播放的宏（Esc 之外的第二入口 —— 引擎被暂停时
    /// Esc 转发会失效，这里始终可用）。</summary>
    private void OnStopPlayClick(object sender, RoutedEventArgs e)
    {
        _host?.Playback.Cancel();
    }

    private void StartPlayTick()
    {
        if (_playTick == null)
        {
            _playTick = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(120) };
            _playTick.Tick += OnPlayTick;
        }
        _playTick.Start();
    }

    /// <summary>播放时高亮当前步骤 —— 光有"播放中"三个字，看不出播到哪了。</summary>
    private void OnPlayTick(object? sender, EventArgs e)
    {
        var player = _host?.Playback;
        if (player == null || !player.IsPlaying || _editing == null)
        {
            _playTick?.Stop();
            ClearCurrentMarker();
            return;
        }

        int idx = player.CurrentStep;
        for (int i = 0; i < _stepRows.Count; i++) _stepRows[i].IsCurrent = i == idx;
        if (idx >= 0 && idx < _stepRows.Count)
        {
            StatusText.Text = Loc.F("播放中… 第 {0} / {1} 步（Esc 停止）", idx + 1, _editing.Steps.Count);
            StepList.ScrollIntoView(_stepRows[idx]);
        }
    }

    private void ClearCurrentMarker()
    {
        foreach (var r in _stepRows) r.IsCurrent = false;
    }

    private void OnPlayFinished()
    {
        StopPlayButton.Visibility = Visibility.Collapsed;
        _playTick?.Stop();
        ClearCurrentMarker();
        if (_playing)
        {
            _playing = false;
            StatusText.Text = Loc.T("播放结束");
        }
    }

    // ---------------- 编辑 ----------------

    private void OnNameChanged(object sender, TextChangedEventArgs e)
    {
        if (_editing == null || NameBox.Text == _editing.Name) return;
        _editing.Name = NameBox.Text;
        // 改名要重建动作表：功能下拉里显示的就是宏名
        SaveAndRebuild();
        MacroList.Items.Refresh();
    }

    private void OnRepeatChanged(object sender, TextChangedEventArgs e)
    {
        if (_editing == null) return;
        if (int.TryParse(RepeatBox.Text, out int n))
        {
            _editing.Repeat = Math.Max(0, n);
            _host?.SaveSettings();
            MacroList.Items.Refresh();
        }
    }

    private void OnRemoveStep(object sender, RoutedEventArgs e)
    {
        if (_editing == null || sender is not Button { Tag: int index }) return;
        if (index < 0 || index >= _editing.Steps.Count) return;
        _editing.Steps.RemoveAt(index);
        if (_selectedStep >= index) _selectedStep = Math.Min(_selectedStep - 1, _editing.Steps.Count - 1);
        _host?.SaveSettings();
        RefreshSteps();
        if (_selectedStep >= 0) StepList.SelectedIndex = _selectedStep;
    }

    // ---------------- 选中步骤的编辑 ----------------

    /// <summary>当前选中步骤的下标（-1 = 没选）。</summary>
    private int _selectedStep = -1;

    /// <summary>步骤列表当前的行（播放高亮要按行改 IsCurrent）。</summary>
    private List<StepVm> _stepRows = new();

    private void OnStepSelected(object sender, SelectionChangedEventArgs e)
    {
        _selectedStep = StepList.SelectedItem is StepVm vm ? vm.Index : -1;
        InsertHint.Text = _selectedStep >= 0
            ? Loc.F("插入（插到第 {0} 步之后）", _selectedStep + 1)
            : Loc.T("插入（追加到末尾）");
        BindStepEditor();
    }

    /// <summary>把选中步骤的内容填进编辑区。</summary>
    private void BindStepEditor()
    {
        if (_editing == null || _selectedStep < 0 || _selectedStep >= _editing.Steps.Count)
        {
            StepEditor.Visibility = Visibility.Collapsed;
            return;
        }

        var step = _editing.Steps[_selectedStep];
        StepEditor.Visibility = Visibility.Visible;
        StepEditorTitle.Text = Loc.F("第 {0} 步", _selectedStep + 1);
        bool was = _suppress;
        _suppress = true;
        try
        {
            // 文本步骤的变量提示放在代码里：文案本身含花括号，写进 XAML 会被当成标记扩展
            TextVarHint.Text = Loc.T(
                "可以写 {变量}：循环里用 {i} 取当前轮次，「设置变量」写入的值也能这样引用。");

            DelayEditPanel.Visibility = step.Kind == "delay" ? Visibility.Visible : Visibility.Collapsed;
            RandomEditPanel.Visibility = step.Kind == "delayRandom" ? Visibility.Visible : Visibility.Collapsed;
            TextEditPanel.Visibility = step.Kind == "text" ? Visibility.Visible : Visibility.Collapsed;
            KeyEditPanel.Visibility = step.Kind is "keyDown" or "keyUp" ? Visibility.Visible : Visibility.Collapsed;
            CondEditPanel.Visibility = step.Kind is "if" or "waitFor" ? Visibility.Visible : Visibility.Collapsed;
            LoopEditPanel.Visibility = step.Kind == "loop" ? Visibility.Visible : Visibility.Collapsed;
            TimeoutEditPanel.Visibility = step.Kind == "waitFor" ? Visibility.Visible : Visibility.Collapsed;
            RetryEditPanel.Visibility = step.Kind == "retry" ? Visibility.Visible : Visibility.Collapsed;
            ActionEditPanel.Visibility = step.Kind == "action" ? Visibility.Visible : Visibility.Collapsed;
            VarEditPanel.Visibility = step.Kind == "setVar" ? Visibility.Visible : Visibility.Collapsed;
            PointEditPanel.Visibility = step.Kind is MacroPoint.KindClick or MacroPoint.KindMove
                ? Visibility.Visible : Visibility.Collapsed;
            CaptureEditPanel.Visibility = step.Kind == "capture" ? Visibility.Visible : Visibility.Collapsed;
            CallEditPanel.Visibility = step.Kind == MacroCalls.Kind ? Visibility.Visible : Visibility.Collapsed;

            switch (step.Kind)
            {
                case "delay":
                    DelayEditBox.Text = step.DelayMs.ToString();
                    break;
                case "delayRandom":
                    MinEditBox.Text = step.MinMs.ToString();
                    MaxEditBox.Text = step.MaxMs.ToString();
                    break;
                case "text":
                    TextEditBox.Text = step.Text;
                    break;
                case "keyDown":
                case "keyUp":
                    KeyEditLabel.Text = KeyName.Display(step.Key);
                    break;

                case "if":
                    EnsureCondKinds();
                    int kindIndex = Array.IndexOf(MacroCondition.Kinds, step.Cond);
                    CondKindBox.SelectedIndex = kindIndex >= 0 ? kindIndex : 0;
                    CondValueBox.Text = step.CondValue;
                    CondValueBox.IsEnabled = step.Cond != MacroCondition.ClipboardEmpty;
                    CondValueBox.ToolTip = CondValueHint(step.Cond);
                    CondNotBox.IsChecked = step.Not;
                    break;

                case "loop":
                    LoopCountBox.Text = step.Count.ToString();
                    LoopVarBox.Text = step.VarName;
                    break;

                case "setVar":
                    VarNameBox.Text = step.VarName;
                    VarValueBox.Text = step.VarValue;
                    VarHint.Text = Loc.T("值里也可以引用别的变量。变量在每次播放开始时清空，循环计数会自动写入。");
                    break;

                case "retry":
                    RetryCountBox.Text = step.Count.ToString();
                    break;

                case "action":
                {
                    /* 回填顺序：分类 → 清搜索 → **把分类对齐到动作所属的那一类** → 功能 → 选中 → 参数 → 参数格显隐。
                     *
                     * 第 3 步（EnsureActionVisible）是 v1.9.26 的关键：早前这里是
                     * `FillActionItems(step.ActionId)` —— 把配置里的动作**塞进**当前分类的列表里，
                     * 于是「贴左半屏」会跟着躺在「文本编辑」的分类下。
                     * 而且"回填"不只发生在用户点一步：RefreshSteps 换 ItemsSource → 清选中 →
                     * OnStepSelected → 再设 SelectedIndex → BindStepEditor，所以
                     * **改一个参数字、上移下移、插入删除、录完键刷新** 每次都会复发。
                     * 现在改成"让筛选条件跟着步骤走"：把分类挪到它所属的那一类，
                     * 它在列表里就天然存在，任何一次重建都不会再往里塞东西。
                     *
                     * UpdateArgVisibility 只摆显隐，**一行配置都不改**：用户点开一个
                     * "不需要参数、但参数栏还留着上个动作参数"的老步骤，看到的应当是原样，
                     * 而不是"我只是看了看，配置就变了"。残留参数由 OnActionStepChanged 清。
                     */
                    FillActionCategories();

                    /* 筛词不再是"一律清空"，而是**还给这一步自己的那一份**（TD-04）。
                     * 下面那一步 FillActionItems 之后还有一道校验：万一记住的词把
                     * 这一步的动作挡在了外面，就把这个词作废、退回"这一类全部"——
                     * 宁可丢记忆，也不能让用户看到自己的步骤变成了别的动作。 */
                    ActionSearchBox.SearchText = StepFilterOf(step);
                    EnsureActionVisible(step.ActionId);
                    FillActionItems();
                    if (!ActionBoxContains(step.ActionId))
                    {
                        /* 记忆的词把这一步的动作过滤掉了 → 这条记忆不能用。
                         * 只在真的发生时才作废：正常情况（词命中动作）不会有任何副作用。 */
                        _stepFilters.Remove(step);
                        ActionSearchBox.SearchText = "";
                        FillActionItems();
                    }
                    /* noticeWhenMissing: true 是必须的：动作从目录里消失
                     * （老配置里存着已删的动作）时，列表里不会、也不该有它，
                     * 这时必须让提示条说话，不能静默空着 —— 那看着像"动作丢了"。 */
                    SelectAction(step.ActionId, noticeWhenMissing: true);
                    ActionArgBox.Text = step.ActionArg;
                    UpdateArgVisibility(step, step.ActionId);
                    break;
                }

                case "waitFor":
                    EnsureCondKinds();
                    int waitIndex = Array.IndexOf(MacroCondition.Kinds, step.Cond);
                    CondKindBox.SelectedIndex = waitIndex >= 0 ? waitIndex : 0;
                    CondValueBox.Text = step.CondValue;
                    CondValueBox.IsEnabled = step.Cond != MacroCondition.ClipboardEmpty;
                    CondValueBox.ToolTip = CondValueHint(step.Cond);
                    CondNotBox.IsChecked = step.Not;
                    TimeoutEditBox.Text = step.TimeoutMs.ToString();
                    break;

                case MacroPoint.KindClick:
                case MacroPoint.KindMove:
                    BindPointCoord(step);
                    EnsurePointActions();
                    int actionIndex = Array.IndexOf(MacroPoint.Actions, step.PointAction);
                    PointActionBox.SelectedIndex = actionIndex >= 0 ? actionIndex : 0;
                    // 移动步骤没有"按哪个键"，动作下拉藏起来；备注两种步骤都用得上
                    PointActionBox.Visibility = step.Kind == MacroPoint.KindClick
                        ? Visibility.Visible : Visibility.Collapsed;
                    PointNoteBox.Text = step.PointNote;
                    break;

                case "capture":
                    EnsureCaptureSources();
                    int sourceIndex = Array.IndexOf(MacroPlayer.CaptureSources, step.Source);
                    CaptureSourceBox.SelectedIndex = sourceIndex >= 0 ? sourceIndex : 0;
                    CaptureVarBox.Text = step.VarName;
                    CaptureCountBox.Text = step.Count.ToString();
                    CaptureCountPanel.Visibility = IsHistorySource(step.Source)
                        ? Visibility.Visible : Visibility.Collapsed;
                    break;

                case MacroCalls.Kind:
                    EnsureCallTargets();
                    CallTargetBox.SelectedIndex = CallTargetIndex(step.Text);
                    break;
            }
        }
        finally { _suppress = was; }
    }

    private void OnDelayEditChanged(object sender, TextChangedEventArgs e)
    {
        if (_host == null || _suppress || _editing == null) return;
        if (_selectedStep < 0 || _selectedStep >= _editing.Steps.Count) return;
        var step = _editing.Steps[_selectedStep];
        if (step.Kind != "delay") return;
        if (!int.TryParse(DelayEditBox.Text, out int ms)) return;
        step.DelayMs = Math.Clamp(ms, 0, 600_000);
        _host.SaveSettings();
        RefreshSteps(keepSelection: true);
    }

    private void OnRandomEditChanged(object sender, TextChangedEventArgs e)
    {
        if (_host == null || _suppress || _editing == null) return;
        if (_selectedStep < 0 || _selectedStep >= _editing.Steps.Count) return;
        var step = _editing.Steps[_selectedStep];
        if (step.Kind != "delayRandom") return;
        if (int.TryParse(MinEditBox.Text, out int lo)) step.MinMs = Math.Clamp(lo, 0, 600_000);
        if (int.TryParse(MaxEditBox.Text, out int hi)) step.MaxMs = Math.Clamp(hi, 0, 600_000);
        _host.SaveSettings();
        RefreshSteps(keepSelection: true);
    }

    private void OnTextEditChanged(object sender, TextChangedEventArgs e)
    {
        if (_host == null || _suppress || _editing == null) return;
        if (_selectedStep < 0 || _selectedStep >= _editing.Steps.Count) return;
        var step = _editing.Steps[_selectedStep];
        if (step.Kind != "text") return;
        step.Text = TextEditBox.Text;
        _host.SaveSettings();
        RefreshSteps(keepSelection: true);
    }

    private void OnChangeStepKey(object sender, RoutedEventArgs e)
    {
        if (_host == null || _editing == null) return;
        if (_selectedStep < 0 || _selectedStep >= _editing.Steps.Count) return;

        KeyCaptureWindow.Capture(r =>
        {
            if (string.IsNullOrEmpty(r.Combo)) return;
            _editing.Steps[_selectedStep].Key = r.Combo!;
            _host.SaveSettings();
            BindStepEditor();
            RefreshSteps(keepSelection: true);
        });
    }

    // ---------------- 调整顺序 ----------------

    private void OnMoveStepUp(object sender, RoutedEventArgs e) => MoveStep(-1);

    private void OnMoveStepDown(object sender, RoutedEventArgs e) => MoveStep(+1);

    /// <summary>和相邻步骤交换位置（录错顺序时不用删掉重录）。</summary>
    private void MoveStep(int delta)
    {
        if (_editing == null || _selectedStep < 0) return;
        int to = _selectedStep + delta;
        if (to < 0 || to >= _editing.Steps.Count) return;

        var step = _editing.Steps[_selectedStep];
        _editing.Steps.RemoveAt(_selectedStep);
        _editing.Steps.Insert(to, step);
        _selectedStep = to;

        _host?.SaveSettings();
        RefreshSteps(keepSelection: true);
        BindStepEditor();
        if (_selectedStep >= 0 && _selectedStep < _stepRows.Count)
            StepList.ScrollIntoView(_stepRows[_selectedStep]);
    }

    // ---------------- 插入步骤 ----------------

    /// <summary>
    /// 新步骤要插到哪。选中了某一步就插到它**后面**，
    /// 否则追加到末尾 —— 这样用户能在任意两个字之间插入延迟。
    /// </summary>
    private int InsertIndex()
    {
        if (_editing == null) return 0;
        if (_selectedStep < 0 || _selectedStep >= _editing.Steps.Count)
            return _editing.Steps.Count;      // 末尾
        return _selectedStep + 1;
    }

    private void AddStep(MacroStep step)
    {
        if (_editing == null) return;
        int at = InsertIndex();
        _editing.Steps.Insert(at, step);
        _selectedStep = at;                    // 选中新插入的那一步，方便接着改
        _host?.SaveSettings();
        RefreshSteps(keepSelection: true);
        BindStepEditor();
    }

    private void OnInsertDelay(object sender, RoutedEventArgs e)
    {
        if (_editing == null) return;
        AddStep(new MacroStep { Kind = "delay", DelayMs = 200 });
    }

    private void OnInsertRandom(object sender, RoutedEventArgs e)
    {
        if (_editing == null) return;
        AddStep(new MacroStep { Kind = "delayRandom", MinMs = 80, MaxMs = 220 });
    }

    private void OnInsertText(object sender, RoutedEventArgs e)
    {
        if (_editing == null) return;
        var text = PromptText(Loc.T("要输入什么文本？"), Loc.T("插入文本步骤"));
        if (string.IsNullOrEmpty(text)) return;
        AddStep(new MacroStep { Kind = "text", Text = text });
    }

    // ---------------- 流程控制：条件与循环 ----------------

    /// <summary>
    /// 把当前选中的步骤取出来；不满足条件返回 null。
    /// 每个编辑回调都要这一串守卫，集中一次避免漏判（漏判会写坏别的那一步）。
    /// </summary>
    private MacroStep? SelectedStepOrNull()
    {
        if (_host == null || _suppress || _editing == null) return null;
        if (_selectedStep < 0 || _selectedStep >= _editing.Steps.Count) return null;
        return _editing.Steps[_selectedStep];
    }

    private void EnsureCondKinds()
    {
        if (CondKindBox.Items.Count > 0) return;

        foreach (string kind in MacroCondition.Kinds)
            CondKindBox.Items.Add(new ComboBoxItem { Content = CondKindLabel(kind), Tag = kind });
    }

    private static string CondKindLabel(string kind) => kind switch
    {
        MacroCondition.App => Loc.T("前台进程是"),
        MacroCondition.Title => Loc.T("窗口标题含"),
        MacroCondition.Clipboard => Loc.T("剪贴板含"),
        MacroCondition.ClipboardEmpty => Loc.T("剪贴板为空"),
        MacroCondition.Var => Loc.T("变量满足"),
        _ => kind,
    };

    private void OnCondKindChanged(object sender, SelectionChangedEventArgs e)
    {
        var step = SelectedStepOrNull();
        if (step == null || CondKindBox.SelectedItem is not ComboBoxItem item || item.Tag is not string kind) return;

        step.Cond = kind;
        CondValueBox.IsEnabled = kind != MacroCondition.ClipboardEmpty;
        CondValueBox.ToolTip = CondValueHint(kind);
        _host!.SaveSettings();
        RefreshSteps(keepSelection: true);
    }

    /// <summary>
    /// 比较值输入框的提示。变量条件要写表达式，和"包含某段文字"完全不同 ——
    /// 不换提示的话用户会照着旧提示填一个词，然后条件永远不成立。
    /// </summary>
    private static string CondValueHint(string kind)
        => kind == MacroCondition.Var
            ? Loc.T("写法：变量名 运算符 值，例如 i >= 3、name = 张三；只写变量名表示「有值」；值里可以写 {另一个变量}。")
            : Loc.T("包含即算命中，不区分大小写");

    private void OnCondValueChanged(object sender, TextChangedEventArgs e)
    {
        var step = SelectedStepOrNull();
        if (step == null || step.Kind is not ("if" or "waitFor")) return;

        step.CondValue = CondValueBox.Text ?? "";
        _host!.SaveSettings();
        RefreshSteps(keepSelection: true);
    }

    private void OnCondNotChanged(object sender, RoutedEventArgs e)
    {
        var step = SelectedStepOrNull();
        if (step == null || step.Kind is not ("if" or "waitFor")) return;

        step.Not = CondNotBox.IsChecked == true;
        _host!.SaveSettings();
        RefreshSteps(keepSelection: true);
    }

    private void OnLoopCountChanged(object sender, TextChangedEventArgs e)
    {
        var step = SelectedStepOrNull();
        if (step == null || step.Kind != "loop") return;
        if (!int.TryParse(LoopCountBox.Text, out int n)) return;

        step.Count = Math.Clamp(n, 0, 100_000);
        _host!.SaveSettings();
        RefreshSteps(keepSelection: true);
    }

    /// <summary>
    /// 循环计数变量名。
    ///
    /// 空串是合法值（= 用默认名 i），所以这里不拦空；
    /// 只把**格式非法**的名字挡掉，否则循环里 `{i}` 会因为变量名带空格而永远展开不出来。
    /// </summary>
    private void OnLoopVarChanged(object sender, TextChangedEventArgs e)
    {
        var step = SelectedStepOrNull();
        if (step == null || step.Kind != "loop") return;

        string name = (LoopVarBox.Text ?? "").Trim();
        if (name.Length > 0 && !MacroVars.IsValidName(name)) return;   // 非法就先不落盘，等用户改

        step.VarName = name;
        _host!.SaveSettings();
        RefreshSteps(keepSelection: true);
    }

    private void OnVarNameChanged(object sender, TextChangedEventArgs e)
    {
        var step = SelectedStepOrNull();
        if (step == null || step.Kind != "setVar") return;

        string name = (VarNameBox.Text ?? "").Trim();
        if (name.Length > 0 && !MacroVars.IsValidName(name)) return;

        step.VarName = name;
        _host!.SaveSettings();
        RefreshSteps(keepSelection: true);
    }

    private void OnVarValueChanged(object sender, TextChangedEventArgs e)
    {
        var step = SelectedStepOrNull();
        if (step == null || step.Kind != "setVar") return;

        step.VarValue = VarValueBox.Text ?? "";
        _host!.SaveSettings();
        RefreshSteps(keepSelection: true);
    }

    /// <summary>
    /// 配对状态提示。
    ///
    /// 配对错误会**阻止播放**（半播出去的按键比不播更糟），
    /// 所以必须在编辑时就看得见，而不是等用户按了快捷键才发现没反应。
    /// </summary>
    private void RefreshFlowHint(Macro m)
    {
        if (FlowHint == null) return;

        if (m.Steps.Count == 0)
        {
            FlowHint.Visibility = Visibility.Collapsed;
            return;
        }

        var flow = MacroFlow.Compile(m.Steps);
        if (!flow.Ok)
        {
            FlowHint.Text = Loc.F("配对有误：{0}", flow.Error ?? "");
            FlowHint.Visibility = Visibility.Visible;
            return;
        }

        /* 配对没错，再看变量：引用不存在的变量不会让播放失败，
         * 只会把 `{nmae}` 原样打出去 —— 不在这里说，用户就只能猜。 */
        var varProblems = MacroVars.Audit(m.Steps);
        if (varProblems.Count > 0)
        {
            FlowHint.Text = varProblems.Count == 1
                ? varProblems[0]
                : Loc.F("{0}（另有 {1} 条变量提示）", varProblems[0], varProblems.Count - 1);
            FlowHint.Visibility = Visibility.Visible;
            return;
        }

        FlowHint.Visibility = Visibility.Collapsed;
    }

    private void OnTimeoutChanged(object sender, TextChangedEventArgs e)
    {
        var step = SelectedStepOrNull();
        if (step == null || step.Kind != "waitFor") return;
        if (!int.TryParse(TimeoutEditBox.Text, out int ms)) return;

        step.TimeoutMs = Math.Clamp(ms, 0, 600_000);
        _host!.SaveSettings();
        RefreshSteps(keepSelection: true);
    }

    private void OnRetryCountChanged(object sender, TextChangedEventArgs e)
    {
        var step = SelectedStepOrNull();
        if (step == null || step.Kind != "retry") return;
        if (!int.TryParse(RetryCountBox.Text, out int n)) return;

        step.Count = Math.Clamp(n, 1, 100);   // 至少 1 次，否则这个块没有意义
        _host!.SaveSettings();
        RefreshSteps(keepSelection: true);
    }

    // ---------------- 动作步骤 ----------------
    //
    // 面板是"分类 → 搜索 → 功能"三段漏斗（参数跟在功能后面）。
    //
    // 分类**在搜索框里**（SearchField 的框内下拉），面板上没有第二个分类控件 ——
    // 两个管同一件事的下拉在程序化回填时会互相触发、状态永远对不齐。
    //
    // 三条铁律：
    //   1. **写配置的入口第一行必须是 SelectedStepOrNull()**（它在 _suppress 期间返回 null）。
    //      否则回填过程中的 SelectionChanged 会把"第一条"写进配置 —— 用户什么都没点，
    //      步骤就变了。
    //   2. **分类这一层绝不写 step.ActionId**。它只决定"功能下拉里看得见哪些"，
    //      是纯界面状态。按键映射页有过教训：光切分类就把键绑上了。
    //      ActionId 只有一个写入口：OnActionStepChanged（用户真的选了功能）。
    //   3. 参数格按需显隐（<see cref="UpdateArgVisibility"/>）：大多数动作不需要参数，
    //      常驻一个空框只会让人猜"这个框是干什么的"。

    /// <summary>
    /// 分类下拉的项：第 0 项「全部分类」（Tag = <see cref="ActionCatalog.AllCategories"/>），
    /// 后面是动作目录里的分类（<c>Label</c> 是译文、<c>Tag</c> 是中文原文）。
    ///
    /// 做成静态是因为它不需要宿主 —— 自检可以直接喂一份样例，断言
    /// "第一项是全部分类、后面的顺序与 <see cref="ActionCatalog.CategoryList"/> 一致"。
    /// </summary>
    internal static List<SearchCategory> CategoryItemsFor(IReadOnlyList<ActionInfo> items)
    {
        var list = new List<SearchCategory>
        {
            /* 出口：老配置里的 ActionId 可能是任意分类的历史值，默认"全部分类"
             * 才能无痛回填 —— 也不会把第一条可见动作当成用户的配置显示出来。 */
            new(Loc.T("全部分类"), ActionCatalog.AllCategories),
        };

        foreach (string category in ActionCatalog.CategoryList(items))
            list.Add(new SearchCategory(Loc.T(category), category));

        return list;
    }

    /// <summary>
    /// 功能下拉的项：**当前分类 ∩ 命中词**，纯筛选。
    ///
    /// 早前这里额外背了一个 <c>mustInclude</c>（把"必须挂得住"的那一条按它自己的本名
    /// 插进列表），后来发现两个语义被塞进了同一个参数：
    ///   · 回填老配置 —— 列表必须能显示配置里的动作；
    ///   · 用户主动筛选 —— 列表严格是"这一类里有什么"。
    /// 于是出现了被投诉的现象：「贴左半屏」躺在「文本编辑」的分类下。
    ///
    /// v1.9.26 起**注入这条路整条拆掉**：列表永远只有筛选结果，
    /// "配置里的动作不在列表里"由 <see cref="EnsureActionVisible"/> 把**分类**挪过去解决
    /// （让它在列表里天然存在），挪不过去才由 <see cref="SelectAction"/> 清空选中 + 亮提示。
    /// 留一个"永远只该传 false"的参数是陷阱 —— 下一个改代码的人一定会传 true，
    /// 而那正是当初的 bug。
    ///
    /// 静态的理由同 <see cref="CategoryItemsFor"/>：自检可以直接验
    /// "结果里每一项的分类都等于传入的分类"（这是本版真正的回归钉子）。
    /// </summary>
    internal static List<ComboBoxItem> ActionItemsFor(
        IReadOnlyList<ActionInfo> items, string? category, string? keyword)
    {
        var list = new List<ComboBoxItem>();

        foreach (var action in items.Where(a => ActionCatalog.Matches(a, category, keyword)))
            list.Add(new ComboBoxItem { Content = action.Title, Tag = action.Id });

        return list;
    }

    /// <summary>
    /// 「当前功能不在下拉里」那行提示的文案。
    ///
    /// 拿动作自己的标题（不是 Id）：用户认的是「贴左半屏」，不是 <c>winSnapLeft</c>。
    /// 目录里查不到（被删掉的脚本等）才退回 Id。
    ///
    /// 说的是"列表"而不是"分类"（v1.9.26）：把动作筛掉的可能是分类，也可能是上面那个
    /// 搜索词，还可能是它已经被标成 <c>Hidden</c>。写死"分类"会在后两种情况下说错原因 ——
    /// 用户看着搜索框里的词、读着"不在这个分类里"，只会更糊涂。
    ///
    /// 静态是为了让自检能验占位符与回退，不用真宿主。
    /// </summary>
    internal static string StepNoticeText(string? actionId)
        => Loc.F("当前功能「{0}」不在这个列表里；重新选一个才会替换它",
            ActionCatalog.TitleOf(actionId) ?? (actionId ?? ""));

    /// <summary>
    /// 当前选的分类（中文原文；「全部分类」是 <see cref="ActionCatalog.AllCategories"/> = 空串）。
    ///
    /// 返回值语义保持"null 或空 = 全部分类"：SearchField 在没有分类时给出 null，
    /// 而 <see cref="ActionCatalog.InCategory"/> 两种都当"不筛"。
    /// </summary>
    private string? SelectedActionCategory => ActionSearchBox.SelectedTag;

    /// <summary>
    /// 把分类装进搜索框（第 0 项恒为「全部分类」），并保持当前选择。
    ///
    /// 每次回填都重算，不再有一次性标志：动作目录在切语言（<c>AppHost.RebuildActions</c>）
    /// 和增删宏之后都会变，而上一版的 `_actionItemsBuilt` 从不复位 ——
    /// `SaveAndRebuild()` 每次都重建目录，功能下拉却一直是旧的。
    /// 十几项去重是微秒级，不值得再引入缓存。
    ///
    /// 整段包在 <c>_suppress</c> 里：<see cref="SearchField.SetCategories"/> 装填期自己不发事件，
    /// 但"从 0 项变多项时默认选中第 0 项"这一步会经 <see cref="SearchField.CategoryChanged"/>
    /// 逃出来一次 —— 那时 SelectedStepOrNull() 必须返回 null，不能顺手写配置。
    /// </summary>
    private void FillActionCategories()
    {
        if (_host == null) return;

        string? keep = SelectedActionCategory;

        bool was = _suppress;
        _suppress = true;
        try
        {
            ActionSearchBox.SetCategories(CategoryItemsFor(_host.Actions.Items).ToArray());
            SelectActionCategory(keep);
        }
        finally { _suppress = was; }
    }

    /// <summary>
    /// 按 Tag 在搜索框里选分类；"没分类"（null / 空串）一律落回「全部分类」。
    ///
    /// <see cref="SearchField.SelectCategory"/> 传 null 会**直接 return**（那一行是
    /// "没有标识就别选"的守卫），而「全部分类」的 Tag 恰恰是空串 ——
    /// 所以这里必须先把 null 换成 <see cref="ActionCatalog.AllCategories"/>，
    /// 否则"全部分类"永远选不回去，下拉会一直停在上一个分类上。
    /// 至于"这个分类已经不存在"，<see cref="SearchField.SetCategories"/> 重建后
    /// 选中项本来就是第 0 项，SelectCategory 找不到就不动，落点正好是「全部分类」。
    ///
    /// 做成 internal static 是为了让自检能在一个真 SearchField 上验这条往返，
    /// 不用真宿主。
    /// </summary>
    internal static void SelectCategoryOrAll(SearchField field, string? category)
        => field.SelectCategory(string.IsNullOrEmpty(category) ? ActionCatalog.AllCategories : category);

    private void SelectActionCategory(string? category)
    {
        bool was = _suppress;
        _suppress = true;
        try
        {
            SelectCategoryOrAll(ActionSearchBox, category);
        }
        finally { _suppress = was; }
    }

    /// <summary>
    /// 该把分类切到哪一类，才能让动作在列表里**天然存在**。
    ///
    /// 返回值：**null = 一个字不动**；非 null = 要切到的分类（中文原文，绝不为空串）。
    ///
    /// 四种情形（自检逐条验）：
    ///   · <paramref name="id"/> 为空（新建的动作步骤还没选功能）→ null，别乱跳分类；
    ///   · <paramref name="actionCategory"/> 为 null（动作已从目录里消失）→ null ——
    ///     这时没有任何分类能装下它，由 <see cref="SelectAction"/> 的
    ///     <c>noticeWhenMissing</c> 负责说话；
    ///   · <paramref name="currentCategory"/> 是「全部分类」（null / 空串）→ null，
    ///     它本来就包含一切，切了反而把用户上一次的筛选弄丢；
    ///   · 动作的分类 ≠ 当前分类 → 返回动作的分类（**这才是修 bug 的那一条**）。
    ///
    /// 这个函数就是"方向对了"的落点：以前是**把动作塞进列表**（于是「贴左半屏」
    /// 会出现在「文本编辑」的分类下，而且任何一次重建都复发），现在是**把分类挪到动作那一类**。
    /// 列表因此永远只含「当前分类 ∩ 命中词」，不变式回来了。
    ///
    /// 不在这里查目录（<see cref="ActionCatalog.CategoryOf"/> 由调用方喂进来）：
    /// 纯函数才能让自检喂任意组合验四情形，不用真宿主、也不用先建一份目录。
    /// </summary>
    internal static string? CategoryTargetFor(string? id, string? actionCategory, string? currentCategory)
    {
        if (string.IsNullOrWhiteSpace(id)) return null;
        if (string.IsNullOrWhiteSpace(actionCategory)) return null;       // 动作已消失
        if (string.IsNullOrEmpty(currentCategory)) return null;          // 全部分类 = 包含一切
        if (string.Equals(actionCategory, currentCategory, StringComparison.OrdinalIgnoreCase))
            return null;                                                 // 已经在那一类里

        return actionCategory;
    }

    /// <summary>
    /// 把分类对齐到 <paramref name="id"/> 所属的那一类，让它在列表里"天然存在"。
    ///
    /// 这是「筛选跟步骤走」的全部实现 —— 只改分类这一层（纯界面状态），
    /// **一个字都不写进配置**（见本节铁律 2）。判定逻辑全在
    /// <see cref="CategoryTargetFor"/> 里，这里只负责"查它属于哪一类"和"把决定落到控件上"。
    /// </summary>
    private void EnsureActionVisible(string? id)
    {
        string? target = CategoryTargetFor(id, ActionCatalog.CategoryOf(id), SelectedActionCategory);
        if (target == null) return;
        SelectCategoryOrAll(ActionSearchBox, target);
    }

    /// <summary>
    /// 把 <see cref="ActionItemsFor"/> 的结果装进功能下拉。
    ///
    /// 装填期一律 <c>_suppress</c>：<c>Items.Clear()</c> 会发一次
    /// SelectionChanged(null)，不挡的话落盘处理器会先被叫一次。
    /// </summary>
    /// <summary>这一步自己记住的筛词；没记过就是空串（= 这一类全部）。</summary>
    private string StepFilterOf(MacroStep step)
        => _stepFilters.TryGetValue(step, out string? v) ? v : "";

    /// <summary>功能下拉里现在有没有这个动作（回填后用来判定"记忆的词有没有把它挡住"）。</summary>
    private bool ActionBoxContains(string? actionId)
    {
        if (string.IsNullOrEmpty(actionId)) return true;    // 还没选动作，不适用
        foreach (ComboBoxItem it in ActionStepBox.Items)
            if ((it.Tag as string) == actionId) return true;
        return false;
    }

    private void FillActionItems()
    {
        if (_host == null) return;

        bool was = _suppress;
        _suppress = true;
        try
        {
            ActionStepBox.Items.Clear();
            foreach (var item in ActionItemsFor(
                         _host.Actions.Items, SelectedActionCategory, ActionSearchBox.SearchText))
                ActionStepBox.Items.Add(item);
        }
        finally { _suppress = was; }
    }

    /// <summary>
    /// 重建功能下拉并让 <paramref name="keepId"/> 继续是选中项。
    ///
    /// 全程抑制事件：不写配置，也不允许"清空 → 补选"这一下被当成用户改了功能。
    ///
    /// <paramref name="noticeWhenMissing"/> 一律为 true（<see cref="SelectAction"/> 的默认值）：
    /// 列表现在严格是筛选结果，配置里的动作可能不在里面 —— 那种情况必须让提示条说话，
    /// 不能静默空着让人以为动作丢了。
    /// </summary>
    private void RebuildActionItems(string? keepId)
    {
        bool was = _suppress;
        _suppress = true;
        try
        {
            FillActionItems();
            SelectAction(keepId, noticeWhenMissing: true);
        }
        finally { _suppress = was; }
    }

    /// <summary>
    /// 按 ActionId 选中功能下拉，并顺手清掉"当前功能不在这个分类里"那行提示。
    ///
    /// <paramref name="id"/> 为空（新建的动作步骤还没选功能）= 留空，别假装选中了第一条，
    /// 否则"下拉显示的"和"配置里存的"一开始就不一致。
    ///
    /// 找不到 = **清空选中**（<c>SelectedIndex = -1</c>），并在
    /// <paramref name="noticeWhenMissing"/> 为 true 时亮提示。不能落到第 0 项：
    /// 那等于把选中视觉换成了另一个动作，用户会以为配置被改了
    /// （其实没写，但更糟 —— 他看到的和配置里的不是一件事）。
    ///
    /// v1.9.26 起 <paramref name="noticeWhenMissing"/> 的默认值就是 true，而且两条路都传 true：
    /// 「列表必须能显示配置里的动作」这件事已经不由注入保证，
    /// 而由 <see cref="EnsureActionVisible"/> 提前把分类对齐 ——
    /// 对齐之后仍然找不到，就只剩"动作已从目录里消失"这一种可能，那必须说话。
    /// </summary>
    private void SelectAction(string? id, bool noticeWhenMissing = true)
    {
        bool was = _suppress;
        _suppress = true;
        try
        {
            ActionStepNotice.Visibility = Visibility.Collapsed;

            if (string.IsNullOrWhiteSpace(id))
            {
                ActionStepBox.SelectedIndex = -1;
                return;
            }

            for (int i = 0; i < ActionStepBox.Items.Count; i++)
            {
                if (ActionStepBox.Items[i] is ComboBoxItem item &&
                    string.Equals(item.Tag as string, id, StringComparison.OrdinalIgnoreCase))
                {
                    ActionStepBox.SelectedIndex = i;
                    return;
                }
            }

            ActionStepBox.SelectedIndex = -1;
            if (!noticeWhenMissing) return;

            ActionStepNotice.Text = StepNoticeText(id);
            ActionStepNotice.Visibility = Visibility.Visible;
        }
        finally { _suppress = was; }
    }

    /// <summary>
    /// 用户换了「分类」（框内那个下拉）。
    ///
    /// **只重建功能下拉，一个字都不写进配置**（见本节铁律 2）。
    ///
    /// 列表严格是「这一类里有什么」：配置里的动作若不在这一类，就清空选中并亮出提示，
    /// 告诉他"重新选一个才会替换它"。**绝不把它塞进列表** ——
    /// 那正是「贴左半屏」躺在「文本编辑」分类下这个 bug 的来源。
    ///
    /// 换分类时 <see cref="SearchField"/> 会连发两个事件（先 CategoryChanged、再
    /// SearchChanged，见它 <c>OnCategorySelectionChanged</c>），两次都走同一套重建，
    /// 结果一致（幂等），所以不用去重。
    /// </summary>
    private void OnActionCategoryChanged(object sender, RoutedEventArgs e)
    {
        var step = SelectedStepOrNull();
        if (step == null || step.Kind != "action") return;

        RebuildActionItems(step.ActionId);
    }

    /// <summary>
    /// 用户改了搜索词：只改"看得见哪些功能"，不写配置、不改已选动作。
    ///
    /// 守卫是 <c>_host == null</c> 而不是 SelectedStepOrNull：面板收起后搜索框仍可能
    /// 收到事件（切语言重建等），那时没有选中步骤也要能重算。
    /// 再加上 <c>_suppress</c>：程序化装填（<see cref="FillActionCategories"/>
    /// 换分类时顺带发的 SearchChanged）不该反过来重建一遍列表。
    ///
    /// 搜"贴左"时结果里不该混进一个不匹配的当前动作 —— 这也是"不注入"的一部分。
    /// </summary>
    private void OnActionSearchChanged(object sender, RoutedEventArgs e)
    {
        if (_host == null || _suppress) return;

        /* 用户自己敲的词 = 这一步当下的筛选条件，记到这一步名下（TD-04）。
         * 只记 active 步骤的：搜索框只服务编辑区里那一步，没有"当前步骤"时
         * 敲出来的词没有归属，记了也不知道该还给谁。 */
        if (SelectedStepOrNull() is { } typingInto)
            _stepFilters[typingInto] = ActionSearchBox.SearchText;

        string? keepId = SelectedStepOrNull()?.ActionId
                         ?? (ActionStepBox.SelectedItem as ComboBoxItem)?.Tag as string;
        RebuildActionItems(keepId);
    }

    private void OnActionStepChanged(object sender, SelectionChangedEventArgs e)
    {
        var step = SelectedStepOrNull();
        if (step == null || step.Kind != "action") return;
        if (ActionStepBox.SelectedItem is not ComboBoxItem item || item.Tag is not string id) return;

        /* 先记下换之前是什么：ClearStaleArg 要靠它判断"这次换动作有没有跨过 customKey"。
         * 用户重新选了功能就说明他接受了替换 —— ActionStepNotice 会在下面
         * RefreshSteps → BindStepEditor → SelectAction 里自动收起来。 */
        string previous = step.ActionId;
        step.ActionId = id;

        /* 换功能就丢掉上一个功能留下的参数：从「打开网址」换成「窗口置顶」之后，
         * 那个网址字符串没人读、却会在下次回填时显示得像用户填过。
         * 只在这一刻清 —— 点开一个老步骤看看不算"用户换了动作"，不该动它的配置。 */
        ClearStaleArg(step, id, previous);
        _host!.SaveSettings();

        /* 换了功能先把参数格摆正（要不要参数、要不要露提示行）。
         * 下面 RefreshSteps → BindStepEditor 还会再调一次，无副作用。 */
        UpdateArgVisibility(step, id);
        RefreshSteps(keepSelection: true);
    }

    private void OnActionArgChanged(object sender, TextChangedEventArgs e)
    {
        var step = SelectedStepOrNull();
        if (step == null || step.Kind != "action") return;

        /* 「自定义按键」的框里放的是**键名**（如 ctrl+c），step.ActionArg 里放的是整串
         * JSON（Key / AppPath / RunAsAdmin / BringFront / WaitAfterLaunchMs）。
         * 把显示文本写回 arg 就是拿 "ctrl+c" 覆盖 JSON —— 除 Key 之外全部丢失，
         * 一条动作当场废掉。这会毁数据的分支必须挡在最前面。 */
        if (ShowsCaptureButton(_host!.Actions.Get(step.ActionId))) return;

        step.ActionArg = ActionArgBox.Text ?? "";
        _host!.SaveSettings();
        RefreshSteps(keepSelection: true);
    }

    /// <summary>
    /// 「自定义按键」的录制按钮：抓一个组合键写进 arg 的 JSON。
    ///
    /// 形状抄手势页 <c>GesturesView.OnCaptureArgKey</c>（那边还兼管 sendKeys，
    /// 宏这边没有那个动作，所以只有 customKey 一条路）。
    ///
    /// 回调里重新查一次当前步骤，并**按引用**核对是不是点按钮时那一步：
    /// 取键窗口是非模态的，等键期间用户可能已经切走，那时把键写到另一个步骤上
    /// 是他完全没预期的事。
    ///
    /// ⚠ 只比 <c>ActionId</c> 不够：**一个宏里可以有两个 customKey 步骤**
    /// （各绑不同应用），两个的 ActionId 都是 <c>customKey</c>，相等 ——
    /// 于是键会被写进用户后来点开的第二步，顺手覆盖它的
    /// <c>AppPath</c> / <c>BringFront</c> / <c>WaitAfterLaunchMs</c>，
    /// 第一步没变，全程没有任何提示。所以必须 <see cref="object.ReferenceEquals(object, object)"/>
    /// 比**那一个步骤对象**（MacroStep 是引用类型，同一步骤就是同一个实例）。
    /// </summary>
    private void OnCaptureActionArgKey(object sender, RoutedEventArgs e)
    {
        var step = SelectedStepOrNull();
        if (step == null || step.Kind != "action") return;
        if (!ShowsCaptureButton(_host!.Actions.Get(step.ActionId))) return;

        string actionId = step.ActionId;
        string? stepTag = _editing?.Id;

        // 非模态：窗口没弹出来也不会卡死（同 InsertKey）
        KeyCaptureWindow.Capture(r =>
        {
            if (string.IsNullOrWhiteSpace(r.Combo)) return;

            var current = SelectedStepOrNull();
            if (current == null || current.Kind != "action") return;
            if (!string.Equals(_editing?.Id, stepTag, StringComparison.Ordinal)) return;
            /* 这一行是"认对人"的那道闸：必须在**任何写操作之前**。
             * 两个 customKey 步骤时 ActionId 相等，只有引用能分清是谁。 */
            if (!ReferenceEquals(current, step)) return;
            if (!string.Equals(current.ActionId, actionId, StringComparison.OrdinalIgnoreCase)) return;

            var spec = CustomKeySpec.FromArg(current.ActionArg);
            spec.Key = CustomKeyRunner.Canonical(r.Combo);
            current.ActionArg = spec.ToArg();

            _host!.SaveSettings();
            /* BindStepEditor 自己会置 _suppress，所以框里文本从 "ctrl+c" 变成
             * ComboDisplay(...) 不会经 OnActionArgChanged 写回配置。
             * 再 RefreshSteps 一次：让列表里那一步的描述跟着变。 */
            BindStepEditor();
            RefreshSteps(keepSelection: true);
        }, null, Loc.T("录制按键"));
    }

    /// <summary>
    /// 这个动作要不要参数格。
    ///
    /// <c>customKey</c> 是唯一的例外：它的 <see cref="ActionInfo.NeedsArg"/> 是 false，
    /// 但 <c>Arg</c> 里装的是"键 + 应用 + 两个开关"的序列化结果（见 ActionCatalog 里
    /// 那段注释）。把它当"无参数"处理会既藏了唯一的编辑入口，又把配置清空 ——
    /// 一处动作直接失效。判定口径与 <c>GestureService</c> 第 4143 行一致。
    ///
    /// 静态是为了让自检能直接验，不用真宿主。
    /// </summary>
    internal static bool ArgNeeded(ActionInfo? info)
        => info is { NeedsArg: true } || ShowsCaptureButton(info);

    /// <summary>
    /// 这个动作的参数格里要不要出现「录制按键」那颗按钮。
    ///
    /// 只有 <c>customKey</c>：它的 Arg 是一串 JSON，让用户直接编辑等于让他改配置格式。
    /// 手势页那边还兼管 <c>sendKeys</c>（要录"按顺序发哪几个键"），宏页没有那个动作，
    /// 所以这里只有一个条件 —— 别为了"对称"把 sendKeys 拉进来。
    /// </summary>
    internal static bool ShowsCaptureButton(ActionInfo? info)
        => string.Equals(info?.Id, "customKey", StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// 录制按钮上的字：录过键 = 「重新录制」，没录过 = 「录制按键」。
    ///
    /// 判据是 spec 里的 <see cref="CustomKeySpec.IsReady"/>（Key 非空），
    /// **不是 arg 字符串非空** —— 空 spec 序列化出来也是一串非空 JSON
    /// （<c>{"Key":"","AppPath":"",...}</c>），拿它判断会让"从没录过"显示成"重新录制"。
    /// </summary>
    internal static string CaptureButtonText(string? arg)
        => CustomKeySpec.FromArg(arg).IsReady ? Loc.T("重新录制") : Loc.T("录制按键");

    /// <summary>
    /// 换动作有没有跨过「自定义按键」这条边。
    ///
    /// <c>customKey</c> 的 Arg 是 JSON，别的动作的 Arg 是普通文本，两个方向互相都是垃圾：
    /// 从「打开网址」换过来，那串网址会被 <see cref="CustomKeySpec.FromArg"/> 当成键名
    /// 显示出来；换出去则把整串 JSON 交给「运行命令」去执行。所以跨过这条边就重置。
    ///
    /// 静态是为了让自检能直接验（这是本轮修的那个"只读框没复位"的邻居问题）。
    /// </summary>
    internal static bool CrossesCustomKey(ActionInfo? next, string? previousId)
        => ShowsCaptureButton(next)
           || string.Equals(previousId, "customKey", StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// 按当前动作决定参数格的样子（照按键映射页 <c>ShowArgPanelFor</c> 的形状）。
    ///
    /// 不需要参数时**整格 Collapsed**（不是禁用）：功能下拉要占满整行，
    /// 留一个灰框在旁边仍然会让人去猜"是不是哪里没填"。
    ///
    /// **只看显隐，一个字节都不改配置。** 残留参数由
    /// <see cref="ClearStaleArg"/> 在"用户真的换了动作"时清 —— 回填时顺手清掉
    /// 等于"我只是点开看了看，配置就变了"，这个仓库为此挨过打（见本节的铁律）。
    ///
    /// <paramref name="step"/> 不在这里用 <see cref="SelectedStepOrNull"/>，
    /// 因为回填期（<c>_suppress</c>）它返回 null，而显隐恰恰必须按配置里的动作算。
    /// </summary>
    /// <summary>
    /// 参数输入框的两种形态。
    ///
    /// 「自定义按键」那一格显示的是**键名**（<see cref="CustomKeyRunner.ComboDisplay"/>），
    /// 不是那串 JSON；而且**只读** —— 手打的文本没法验证，也容易被误当成"直接写进 Arg"。
    /// 改键只有一条路：「录制按键」。别的动作就是普通可编辑输入框。
    ///
    /// 把 <paramref name="box"/> 当参数传进来是为了让自检能拿一个真 TextBox
    /// 反复切换两种形态、断言**复位真的发生了**（"我加了一句 IsReadOnly = false"不算证据）。
    /// 复位这件事故意写在这一个函数里：分散在两处迟早会漏掉一处，
    /// 而漏掉的后果是"选过自定义按键之后，其它动作的参数框永远打不进字"。
    /// </summary>
    internal static void ApplyArgBoxMode(TextBox box, ActionInfo? info)
    {
        bool capture = ShowsCaptureButton(info);

        box.IsReadOnly = capture;
        box.IsTabStop = !capture;
        box.SetResourceReference(
            Control.ForegroundProperty, capture ? "Brush.TextSecondary" : "Brush.TextPrimary");
        box.ToolTip = capture
            ? Loc.T("点「录制按键」抓一个键；这里的键名是只读的，要改键请重新录制")
            : Loc.T("多数动作不需要参数；需要时填（如网址、文件夹）");
    }

    private void UpdateArgVisibility(MacroStep? step, string? actionId)
    {
        var info = _host == null || string.IsNullOrWhiteSpace(actionId) ? null : _host.Actions.Get(actionId!);
        bool needed = ArgNeeded(info);
        bool capture = ShowsCaptureButton(info);

        ActionArgPanel.Visibility = needed ? Visibility.Visible : Visibility.Collapsed;

        string hint = needed && !capture && !string.IsNullOrWhiteSpace(info?.ArgHint) ? Loc.T(info!.ArgHint) : "";
        ActionArgHint.Text = hint;
        ActionArgHint.Visibility = hint.Length > 0 ? Visibility.Visible : Visibility.Collapsed;

        ActionArgCaptureButton.Visibility = capture ? Visibility.Visible : Visibility.Collapsed;
        ApplyArgBoxMode(ActionArgBox, info);

        if (capture)
        {
            ActionArgCaptureButton.Content = CaptureButtonText(step?.ActionArg);

            string key = CustomKeyRunner.ComboDisplay(CustomKeySpec.FromArg(step?.ActionArg).Key);
            if (!string.Equals(ActionArgBox.Text, key, StringComparison.Ordinal))
                ActionArgBox.Text = key;
        }
        else
        {
            string text = step?.ActionArg ?? "";
            if (!string.Equals(ActionArgBox.Text, text, StringComparison.Ordinal))
                ActionArgBox.Text = text;
        }
    }

    /// <summary>
    /// 清掉"上一个动作留下来的参数"。
    ///
    /// **只在用户真的换了动作时调**（<see cref="OnActionStepChanged"/>）。
    /// 老配置里换过动作的步骤会带着上一个动作的参数字符串（从「打开网址」换成「窗口置顶」），
    /// 播放时没人读它，但下次回填又会显示出来，像用户填过什么。
    ///
    /// 清的条件是「新动作不需要参数」**或**「换动作跨过了 customKey 这条边」
    /// （见 <see cref="CrossesCustomKey"/>：一边是 JSON、一边是普通文本）。
    ///
    /// 只有 <c>info == null</c>（目录里查不到，可能是动态消失的脚本动作）时不清 ——
    /// 不知道它要不要参数，清了就是毁数据。
    /// </summary>
    private void ClearStaleArg(MacroStep? step, string? actionId, string? previousId = null)
    {
        if (step == null || step.Kind != "action" || string.IsNullOrEmpty(step.ActionArg)) return;

        var info = _host == null || string.IsNullOrWhiteSpace(actionId) ? null : _host.Actions.Get(actionId!);
        if (info == null) return;
        if (ArgNeeded(info) && !CrossesCustomKey(info, previousId)) return;

        /* 清内存 + 清框都在 _suppress 里：清框会发 TextChanged，
         * 不挡的话 OnActionArgChanged 会再存一次盘、再重建一遍列表。 */
        bool was = _suppress;
        _suppress = true;
        try
        {
            step.ActionArg = "";
            ActionArgBox.Text = "";
        }
        finally { _suppress = was; }

        _host!.SaveSettings();
    }

    private void OnInsertAction(object sender, RoutedEventArgs e)
        => AddStep(new MacroStep { Kind = "action" });

    private void OnInsertVar(object sender, RoutedEventArgs e)
        => AddStep(new MacroStep { Kind = "setVar", VarName = "n", VarValue = "" });

    private void OnInsertWaitFor(object sender, RoutedEventArgs e)
        => AddStep(new MacroStep { Kind = "waitFor", Cond = MacroCondition.App, TimeoutMs = 5000 });

    private void OnInsertRetry(object sender, RoutedEventArgs e)
        => AddStep(new MacroStep { Kind = "retry", Count = 3 });

    private void OnInsertEndRetry(object sender, RoutedEventArgs e)
        => AddStep(new MacroStep { Kind = "endRetry" });

    private void OnInsertIf(object sender, RoutedEventArgs e)
        => AddStep(new MacroStep { Kind = "if", Cond = MacroCondition.App });

    private void OnInsertElse(object sender, RoutedEventArgs e)
        => AddStep(new MacroStep { Kind = "else" });

    private void OnInsertEndIf(object sender, RoutedEventArgs e)
        => AddStep(new MacroStep { Kind = "endIf" });

    private void OnInsertLoop(object sender, RoutedEventArgs e)
        => AddStep(new MacroStep { Kind = "loop", Count = 3 });

    private void OnInsertEndLoop(object sender, RoutedEventArgs e)
        => AddStep(new MacroStep { Kind = "endLoop" });

    private void OnInsertKeyDown(object sender, RoutedEventArgs e) => InsertKey("keyDown");

    private void OnInsertKeyUp(object sender, RoutedEventArgs e) => InsertKey("keyUp");

    private void InsertKey(string kind)
    {
        if (_editing == null) return;

        // 用捕获窗口拿一个键（支持组合键），Esc 取消。非模态：窗口没弹出来也不会卡死
        KeyCaptureWindow.Capture(r =>
        {
            if (string.IsNullOrEmpty(r.Combo)) return;
            AddStep(new MacroStep { Kind = kind, Key = r.Combo! });
        });
    }

    // ---------------- 鼠标位置 / 取值 / 调用子工作流 ----------------

    /// <summary>
    /// 弹出取点窗口拿一个屏幕点；用户取消返回 false。
    ///
    /// 只出坐标，**不出备注** —— 理由见 <see cref="InsertPoint"/>。
    /// </summary>
    private bool TryPickPoint(out int x, out int y, out ScreenGeometry geometry)
        => PointPickerWindow.TryPick(Window.GetWindow(this), out x, out y, out geometry);

    /// <summary>录制条上的「记录鼠标位置」：取一个点插到当前选中步骤之后。</summary>
    private void OnPickPointClick(object sender, RoutedEventArgs e)
    {
        if (_editing == null)
        {
            StatusText.Text = Loc.T("先选一个工作流");
            return;
        }
        InsertPoint(MacroPoint.KindClick);
    }

    private void OnInsertPointClick(object sender, RoutedEventArgs e) => InsertPoint(MacroPoint.KindClick);

    private void OnInsertPointMove(object sender, RoutedEventArgs e) => InsertPoint(MacroPoint.KindMove);

    /// <summary>
    /// 取点 → 插入一步。
    ///
    /// 用户取消时**什么都不插**：先插一步 (0,0) 再让他自己去改，等于把"取消"变成"留个坑"，
    /// 而那个点会真的在播放时点到桌面左上角。
    ///
    /// 备注默认留空。原实现读"取点前的前台窗口标题"，但取点按钮（「记录鼠标位置」/
    /// 「插入鼠标位置」/「重新取点」）本身就在本软件里 —— 点下去那一刻前台必然是
    /// Input Plus 自己，所以它只会填进 "Input Plus" 这种噪声，一次都没起过作用。
    /// 要"这个点是哪个窗口的"，得让用户在取点后自己切回目标窗口，属另一个需求；
    /// 备注留给用户自己写（列表里显示，播放时不读）。
    /// </summary>
    private void InsertPoint(string kind)
    {
        if (_editing == null) return;
        if (!TryPickPoint(out int x, out int y, out var geometry)) return;

        var step = new MacroStep
        {
            Kind = kind,
            // 新步骤一律先当左键单击：右键 / 双击到编辑面板里换，取点窗口不打断用户去选
            PointAction = MacroPoint.ActionLeft,
            PointNote = "",
        };
        MacroPoint.Record(step, x, y, geometry);
        AddStep(step);
    }

    /// <summary>选中步骤的「重新取点」：只改坐标，动作与已有的备注原样保留。</summary>
    private void OnRepickPoint(object sender, RoutedEventArgs e)
    {
        var step = SelectedStepOrNull();
        if (step == null || step.Kind is not (MacroPoint.KindClick or MacroPoint.KindMove)) return;
        if (!TryPickPoint(out int x, out int y, out var geometry)) return;

        /* 只换坐标，一个字都不碰 PointNote：用户重新取点通常只是"刚才点偏了"，
         * 备注是他自己写的那一步是干什么的 —— 平白补一条没有任何意义
         * （这正是"重新取点后冒出一条备注"的老问题）。 */
        MacroPoint.Record(step, x, y, geometry);

        _host!.SaveSettings();
        BindStepEditor();
        RefreshSteps(keepSelection: true);
    }

    private bool _pointActionsBuilt;

    /// <summary>把步骤里的坐标回填到两个输入框（只碰这两格，不重建整个编辑区）。</summary>
    private void BindPointCoord(MacroStep step)
    {
        /* 只在值真的不一样时赋文本：赋值本身不触发 TextChanged，
         * 但会把光标推到末尾 —— 用户点进 X 框改一个数字、按回车，光标不该先跳走。 */
        string x = step.X.ToString(CultureInfo.InvariantCulture);
        string y = step.Y.ToString(CultureInfo.InvariantCulture);
        if (PointXBox.Text != x) PointXBox.Text = x;
        if (PointYBox.Text != y) PointYBox.Text = y;
    }

    /// <summary>坐标框里按回车：当场生效，不用先点别处。</summary>
    private void OnPointCoordKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.Enter) return;
        e.Handled = true;
        CommitPointCoord();
    }

    /// <summary>
    /// 坐标框失焦也算一次提交：输完直接切到别的步骤、或去点「重新取点」，不该把刚敲的数字丢掉。
    /// </summary>
    private void OnPointCoordCommit(object sender, RoutedEventArgs e) => CommitPointCoord();

    /// <summary>
    /// 手填坐标写回步骤。
    ///
    /// 三种结果：
    ///   · 两格都能读成整数 → 写入，并把手填按**当前**桌面尺寸记账（<see cref="MacroPoint.ApplyManual"/>）；
    ///   · 有一格读不出（空 / 只有负号 / 带小数点）→ 一个字都不改，只把两格恢复成步骤里的真值；
    ///   · 值没变 → 只归一显示，不存盘、不重建列表（每次切换步骤都会走这里，白重建一遍很吵）。
    /// </summary>
    private void CommitPointCoord()
    {
        var step = SelectedStepOrNull();
        if (step == null || step.Kind is not (MacroPoint.KindClick or MacroPoint.KindMove)) return;

        int oldX = step.X, oldY = step.Y;
        if (!MacroPoint.ApplyManual(step, PointXBox.Text, PointYBox.Text, MacroPoint.Current()))
        {
            BindPointCoord(step);
            return;
        }

        BindPointCoord(step);                       // 归一显示：去空格、去前导零、超范围钳位后的值
        if (step.X == oldX && step.Y == oldY) return;

        _host?.SaveSettings();
        RefreshSteps(keepSelection: true);
        StatusText.Text = Loc.F("坐标已改为 ({0}, {1})", step.X, step.Y);
    }

    /// <summary>动作下拉只建一次：四条固定的动作，重建没有意义。</summary>
    private void EnsurePointActions()
    {
        if (_pointActionsBuilt) return;

        PointActionBox.Items.Clear();
        foreach (string action in MacroPoint.Actions)
            PointActionBox.Items.Add(new ComboBoxItem { Content = MacroPoint.ActionLabel(action), Tag = action });

        _pointActionsBuilt = true;
    }

    private void OnPointActionChanged(object sender, SelectionChangedEventArgs e)
    {
        var step = SelectedStepOrNull();
        if (step == null || step.Kind != MacroPoint.KindClick) return;
        if (PointActionBox.SelectedItem is not ComboBoxItem item || item.Tag is not string action) return;

        step.PointAction = action;
        _host!.SaveSettings();
        RefreshSteps(keepSelection: true);
    }

    private void OnPointNoteChanged(object sender, TextChangedEventArgs e)
    {
        var step = SelectedStepOrNull();
        if (step == null || step.Kind is not (MacroPoint.KindClick or MacroPoint.KindMove)) return;

        step.PointNote = PointNoteBox.Text ?? "";
        _host!.SaveSettings();
        RefreshSteps(keepSelection: true);
    }

    private bool _captureSourcesBuilt;

    /// <summary>来源下拉：清单读播放器那一份，标签用 <see cref="CaptureSourceLabel"/>。</summary>
    private void EnsureCaptureSources()
    {
        if (_captureSourcesBuilt) return;

        CaptureSourceBox.Items.Clear();
        foreach (string id in MacroPlayer.CaptureSources)
            CaptureSourceBox.Items.Add(new ComboBoxItem { Content = CaptureSourceLabel(id), Tag = id });

        _captureSourcesBuilt = true;
    }

    private static bool IsHistorySource(string? source)
        => string.Equals((source ?? "").Trim(), "history", StringComparison.OrdinalIgnoreCase);

    private void OnInsertCapture(object sender, RoutedEventArgs e)
        => AddStep(new MacroStep { Kind = "capture", Source = "clipboard", VarName = "text", Count = 1 });

    private void OnCaptureSourceChanged(object sender, SelectionChangedEventArgs e)
    {
        var step = SelectedStepOrNull();
        if (step == null || step.Kind != "capture") return;
        if (CaptureSourceBox.SelectedItem is not ComboBoxItem item || item.Tag is not string source) return;

        step.Source = source;

        // 切到「历史」时把序号兜到合法值：Count 的默认值是 3，"取第 3 条"不是用户刚说的意思
        if (IsHistorySource(source) && step.Count < 1) step.Count = 1;

        // 「第几条」跟着来源显隐：留在旁边不动，用户会以为换了来源也还能填
        CaptureCountPanel.Visibility = IsHistorySource(source) ? Visibility.Visible : Visibility.Collapsed;
        _host!.SaveSettings();
        RefreshSteps(keepSelection: true);
    }

    private void OnCaptureVarChanged(object sender, TextChangedEventArgs e)
    {
        var step = SelectedStepOrNull();
        if (step == null || step.Kind != "capture") return;

        string name = (CaptureVarBox.Text ?? "").Trim();
        // 非法名字先不落盘（播放时这一步会直接判失败），等用户在输入框里改对
        if (name.Length > 0 && !MacroVars.IsValidName(name)) return;

        step.VarName = name;
        _host!.SaveSettings();
        RefreshSteps(keepSelection: true);
    }

    private void OnCaptureCountChanged(object sender, TextChangedEventArgs e)
    {
        var step = SelectedStepOrNull();
        if (step == null || step.Kind != "capture") return;
        if (!int.TryParse(CaptureCountBox.Text, out int n)) return;

        step.Count = Math.Clamp(n, 1, 500);   // 第 0 条没有意义，上限只是防手滑
        _host!.SaveSettings();
        RefreshSteps(keepSelection: true);
    }

    /// <summary>
    /// 「目标工作流」下拉。
    ///
    /// 每次绑定都重建、不缓存：工作流随时会被新建 / 改名 / 删除，
    /// 缓存一份就会列出已经不存在的目标，选中它等于让这一步播放时必然失败。
    /// 工作流数量是个位到几十条，重建的代价可以忽略。
    /// </summary>
    private void EnsureCallTargets()
    {
        if (_host == null) return;

        CallTargetBox.Items.Clear();
        // 第 0 项是"清空"：选了子工作流又想变回没选时，否则只能删掉这一步重插
        CallTargetBox.Items.Add(new ComboBoxItem { Content = Loc.T("（未选择）"), Tag = "" });
        foreach (var m in _host.Settings.Macros)
            CallTargetBox.Items.Add(new ComboBoxItem { Content = m.DisplayName, Tag = m.Id });
    }

    /// <summary>
    /// 目标在存盘里可能写的是 id，也可能是**名字**（手写 JSON / 早期配置过）。
    /// <see cref="MacroCalls.Resolve"/> 两种都认，这里跟着它走 ——
    /// 只按 id 找的话，界面上会显示"未选择"，可播放时其实找得到那个工作流。
    /// 目标已经不在了就退回第 0 项，别让下拉显示成另一个工作流。
    /// </summary>
    private int CallTargetIndex(string? target)
    {
        string key = (target ?? "").Trim();
        if (key.Length == 0) return 0;

        for (int i = 0; i < CallTargetBox.Items.Count; i++)
        {
            if (CallTargetBox.Items[i] is ComboBoxItem it && (it.Tag as string) == key) return i;
        }

        var resolved = MacroCalls.Resolve(_host?.Settings.Macros, key);
        if (resolved != null)
        {
            for (int i = 0; i < CallTargetBox.Items.Count; i++)
            {
                if (CallTargetBox.Items[i] is ComboBoxItem it && (it.Tag as string) == resolved.Id) return i;
            }
        }

        return 0;
    }

    private void OnInsertCall(object sender, RoutedEventArgs e)
        => AddStep(new MacroStep { Kind = MacroCalls.Kind, Text = "" });

    private void OnCallTargetChanged(object sender, SelectionChangedEventArgs e)
    {
        var step = SelectedStepOrNull();
        if (step == null || step.Kind != MacroCalls.Kind) return;
        if (CallTargetBox.SelectedItem is not ComboBoxItem item || item.Tag is not string id) return;

        // 存 id 而不是下拉里那个名字：用户之后给子工作流改名，这一步还得指向它
        step.Text = id;
        _host!.SaveSettings();
        RefreshSteps(keepSelection: true);
    }

    // ---------------- 简单输入框 ----------------

    private static string? PromptText(string message, string title)
    {
        var win = new Window
        {
            Title = title,
            Width = 360,
            SizeToContent = SizeToContent.Height,
            WindowStyle = WindowStyle.ToolWindow,
            WindowStartupLocation = WindowStartupLocation.CenterScreen,
            ResizeMode = ResizeMode.NoResize,
        };
        var panel = new StackPanel { Margin = new Thickness(16) };
        panel.Children.Add(new TextBlock { Text = message, Margin = new Thickness(0, 0, 0, 8) });
        var box = new TextBox { MinHeight = 28 };
        panel.Children.Add(box);
        var ok = new Button { Content = Loc.T("确定"), IsDefault = true, Margin = new Thickness(0, 10, 0, 0),
                              HorizontalAlignment = HorizontalAlignment.Right, Padding = new Thickness(16, 5, 16, 5) };
        ok.Click += (_, _) => win.DialogResult = true;
        panel.Children.Add(ok);
        win.Content = panel;
        return win.ShowDialog() == true ? box.Text : null;
    }

    // ---------------- 视图模型 ----------------

    /// <summary>
    /// 仅供离屏渲染：把页面摆成"正在录制、已经录到几个键"的样子。
    /// 和 RenderTools 里窗口绑定面板的做法一致 —— 平时不常驻的状态也得能被截图确认。
    /// </summary>
    internal bool ShowRecordingForRender()
    {
        if (_host == null) return false;

        _live.Clear();
        _lastEventMs = -1;
        _lastKeyLabel = "";

        // 一串"按下 A、Ctrl+C、再打字"的典型轨迹（含两次停顿）
        (int Vk, bool Down, long Ms)[] seq =
        {
            (0xA2, true, 0), (0x41, true, 130), (0x41, false, 190), (0xA2, false, 240),
            (0xA2, true, 700), (0x43, true, 860), (0x43, false, 930), (0xA2, false, 980),
            (0x48, true, 1240), (0x48, false, 1320), (0x49, true, 1400), (0x49, false, 1480),
        };
        foreach (var (vk, down, ms) in seq) AddLiveRow(vk, down, ms);

        ApplyRecordingUi();
        LiveStats.Text = Loc.T("12 个事件 · 0:01.4 · 停止后约 22 步");
        RecordStatus.Text = Loc.T("录制中… 0:01.4 · 12 个事件");
        return true;
    }

    internal void ResetRenderState()
    {
        StopTick();
        RecordingHudWindow.HideHud();
        ApplyIdleUi();
        RecordStatus.Text = "";
    }

    // ---------------- 固定延迟 ----------------

    /// <summary>
    /// 固定延迟的有效值：勾选了就用输入框里的数字（夹在 20~5000），否则 0（按真实间隔）。
    /// </summary>
    internal int FixedDelayMs
    {
        get
        {
            if (FixedDelayBox?.IsChecked != true) return 0;
            int ms = 0;
            int.TryParse((FixedDelayTextBox?.Text ?? "").Trim(), out ms);
            return Math.Clamp(ms, 20, 5000);
        }
    }

    /// <summary>把设置里的值灌进控件（页面载入 / 重载配置时调用）。</summary>
    private void LoadFixedDelay()
    {
        if (FixedDelayBox == null || _host == null) return;
        int ms = _host.Settings.Global.MacroFixedDelayMs;
        FixedDelayBox.IsChecked = ms > 0;
        FixedDelayTextBox.Text = (ms > 0 ? ms : 120).ToString();
        FixedDelayTextBox.IsEnabled = ms > 0;
        UpdateFixedDelayHint();
    }

    /// <summary>保存到设置（勾选与输入都算修改）。</summary>
    private void SaveFixedDelay()
    {
        if (_host == null) return;
        _host.Settings.Global.MacroFixedDelayMs = FixedDelayMs;
        _host.SaveSettings();
    }

    private void OnFixedDelayChanged(object sender, RoutedEventArgs e)
    {
        if (FixedDelayTextBox != null) FixedDelayTextBox.IsEnabled = FixedDelayBox.IsChecked == true;
        UpdateFixedDelayHint();
        SaveFixedDelay();
    }

    private void OnFixedDelayTextChanged(object sender, TextChangedEventArgs e)
    {
        UpdateFixedDelayHint();
        if (FixedDelayBox?.IsChecked == true) SaveFixedDelay();
    }

    private void UpdateFixedDelayHint()
    {
        if (FixedDelayHint == null) return;
        if (FixedDelayBox?.IsChecked != true)
        {
            FixedDelayHint.Text = Loc.T("不勾：按你真实按下的间隔录（会带点手抖）。");
            return;
        }
        int ms = FixedDelayMs;
        FixedDelayHint.Text = Loc.F("勾上：每个键之间都等 {0} 毫秒（回放节奏均匀）。", ms);
    }

    /// <summary>
    /// 录制超过 3 秒还一个键都没收到时的提示；不需要提示时返回空串。
    ///
    /// 为什么要专门提示：这个状态下界面看起来"一切正常"，只是数字停在 0 —— 用户会以为
    /// 录制没生效。真正常见的原因只有两个：钩子没在工作（收不到任何按键），
    /// 或者**用户压根没敲键盘**（在等界面出东西）。两种情况给的话不一样。
    /// </summary>
    internal static string ZeroEventHint(bool hookAlive, long elapsedMs)
    {
        if (elapsedMs < 3000) return "";
        return hookAlive
            ? Loc.T("还没收到按键 —— 直接敲键盘就会出现在这里。用远程桌面（向日葵 / ToDesk）时，按键走的是 Raw Input 那一路。")
            : Loc.T("还没收到按键，而且键盘钩子没在工作：这次录制收不到任何键，请运行 --diag 查原因。");
    }

    /// <summary>录制开始时钩子累计收到的事件数（停止时对比，判断断在钩子还是录制器）。</summary>
    private long _hookCountAtStart;

    /// <summary>步骤列表当前的行数（自检用）。</summary>
    internal int StepRowCountForTest => _stepRows.Count;

    /// <summary>实时列表当前的行数（自检用）。</summary>
    internal int LiveRowCountForTest => _live.Count;

    /// <summary>界面是否已经切到"录制态"（步骤卡片让位给实时监视器）。</summary>
    internal bool IsRecordingUiForTest =>
        LivePanel.Visibility == Visibility.Visible && StepsCard.Visibility == Visibility.Collapsed;

    /// <summary>自检用：直接在两种界面状态间切换（不依赖 AppHost）。</summary>
    internal void ToggleRecordingUiForTest(bool recording)
    {
        if (recording) ApplyRecordingUi();
        else ApplyIdleUi();
    }

    /// <summary>把一条按键喂进实时列表 —— 自检里代替真实钩子事件。</summary>
    internal void FeedLiveForTest(int vk, bool down, long ms) => AddLiveRow(vk, down, ms);

    /// <summary>步骤列表的一行。<c>IsCurrent</c> 会变，所以要实现 INotifyPropertyChanged。</summary>
    private sealed class StepVm : INotifyPropertyChanged
    {
        private bool _isCurrent;

        public StepVm(int order, int index, string label)
        {
            Order = order;
            Index = index;
            Label = label;
        }

        public int Order { get; }
        public int Index { get; }
        public string Label { get; }

        public bool IsCurrent
        {
            get => _isCurrent;
            set
            {
                if (_isCurrent == value) return;
                _isCurrent = value;
                PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(IsCurrent)));
            }
        }

        public event PropertyChangedEventHandler? PropertyChanged;
    }

    /// <summary>实时列表的一行：一个按键，或一段等待。</summary>
    private sealed class LiveRow
    {
        public string Time { get; private init; } = "";
        public string Text { get; private init; } = "";
        public string Tag { get; private init; } = "";
        public bool IsUp { get; private init; }
        public bool IsDelay { get; private init; }

        public static LiveRow Key(long ms, string name, bool down) => new()
        {
            Time = $"{ms / 1000.0:0.00}s",
            Text = name,
            Tag = down ? Loc.T("按下") : Loc.T("抬起"),
            IsUp = !down,
        };

        public static LiveRow Delay(int gapMs) => new()
        {
            Time = "",
            Text = Loc.F("等待 {0} ms", gapMs),
            IsDelay = true,
        };
    }
}
