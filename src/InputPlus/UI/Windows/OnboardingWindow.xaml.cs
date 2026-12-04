using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using InputPlus.Core.Settings;

namespace InputPlus.UI.Windows;

/// <summary>首次运行引导：四步完成基本配置。</summary>
public partial class OnboardingWindow : Window
{
    /// <summary>总步数（0 起算，所以最后一页是 3）。</summary>
    private const int LastStep = 3;

    private readonly AppHost _host;
    private int _step;

    public OnboardingWindow(AppHost host)
    {
        _host = host;
        InitializeComponent();

        Theme.WindowChrome.AttachTo(this);   // 标题栏跟随主题

        /* Esc 只关窗，**一个设置都不写**（T5）。
         *
         * 以前这里绑的是 OnSkip → Finish()，而 Finish() 会照着
         * StartupOn.IsChecked（XAML 里 IsChecked="True"）写开机自启 ——
         * 用户按 Esc 想关掉引导页，结果是"静默开了开机自启"。
         * Esc 是"算了"的语义，不是"确认"，所以它不许落任何盘。 */
        PreviewKeyDown += (_, e) =>
        {
            if (e.Key != Key.Escape) return;
            e.Handled = true;
            Close();
        };

        /* 引导页开着的时候，手势只识别、不执行（见 GestureService.PracticeMode）。
         * 内置手势里右键 ↓← = alt+f4 / killApp，不挡住的话「试一试」这一笔
         * 就把引导页自己关了。Closed 里统一收尾：不管走的是 Esc、关窗还是
         * Finish()，练习模式和事件订阅都必须摘掉，否则用户装完软件手势全废。 */
        _host.Gestures.PracticeMode = true;
        _host.Gestures.GestureRecognized += OnGestureRecognized;
        Closed += (_, _) =>
        {
            _host.Gestures.GestureRecognized -= OnGestureRecognized;
            _host.Gestures.PracticeMode = false;
        };

        ShowStep(0);
    }

    private void ShowStep(int step)
    {
        _step = Math.Clamp(step, 0, LastStep);
        Step1.Visibility = _step == 0 ? Visibility.Visible : Visibility.Collapsed;
        Step2.Visibility = _step == 1 ? Visibility.Visible : Visibility.Collapsed;
        Step3.Visibility = _step == 2 ? Visibility.Visible : Visibility.Collapsed;
        Step4.Visibility = _step == 3 ? Visibility.Visible : Visibility.Collapsed;

        (StepTitle.Text, StepSubtitle.Text) = _step switch
        {
            /* 这里是**本程序**的欢迎页，不是上游 CapsLock+ 的：
             * 标题以前写的是"欢迎使用 CapsLock+"，第一次打开的用户会以为装错了软件。 */
            0 => (Loc.F("欢迎使用 {0}", Core.AppInfo.ProductName),
                  Loc.T("花一分钟做几个选择，之后就能一直用了。")),
            1 => (Loc.T("启动方式"), Loc.T("让它在你需要的时候一定在。")),
            2 => (Loc.T("鼠标手势"), Loc.T("按住鼠标键画一笔就能触发动作。")),
            _ => (Loc.T("可以开始用了"), Loc.T("试试这几个组合，感受一下差别。")),
        };
        StepDots.Text = string.Join(" ", Enumerable.Range(0, LastStep + 1).Select(i => i == _step ? "●" : "○"));
        BackButton.Visibility = _step > 0 ? Visibility.Visible : Visibility.Collapsed;
        NextButton.Content = _step == LastStep ? Loc.T("开始使用") : Loc.T("下一步");
        SkipButton.Visibility = _step == LastStep ? Visibility.Collapsed : Visibility.Visible;
        SyncGestureIntroText();
        SyncGestureTryRow();
    }

    /// <summary>
    /// 第 4 步那一行「试画」显示什么，取决于第 3 步选了开还是关。
    /// 选了「先不开」还让用户去画，画的这一笔不会得到任何反馈（引擎在
    /// Enabled=false 时压根不接管），用户只会以为手势坏了。
    ///
    /// 除了单选框，还要看**当前生效**的 <c>GestureOptions.Enabled</c>：
    /// Finish() 要到最后才写它，而引擎每个事件都现读这个值。引导页是
    /// 「首次运行」才弹的，正常情况下它是默认的 true；但老配置里手势可能
    /// 已经被关掉了 —— 那时即使这里选了「开启」，引擎同样不接管，
    /// 试画那一行照样会变成一句空承诺。两种情况都归到「不试」。 </summary>
    private void SyncGestureTryRow()
    {
        bool on = GestureOn.IsChecked == true;
        bool live = _host.Settings.GestureOptions.Enabled;
        bool show = on && live;
        GestureTryPanel.Visibility = show ? Visibility.Visible : Visibility.Collapsed;
        GestureOffNote.Visibility = show ? Visibility.Collapsed : Visibility.Visible;
        if (!show) return;
        /* 回到这一页时把上一轮的 ✓ 收掉：否则用户改主意重画，看到的还是旧的勾。 */
        GestureTryMark.Visibility = Visibility.Collapsed;
        GestureTryName.Visibility = Visibility.Collapsed;
    }

    /// <summary>
    /// 手势被识别（练习模式下不会执行动作）。事件从钩子/轮询线程上来，
    /// 界面只能在自己的线程上改。
    /// </summary>
    private void OnGestureRecognized(InputPlus.Core.Gestures.MouseGesture g)
    {
        try
        {
            Dispatcher.BeginInvoke(new Action(() =>
            {
                /* 窗口可能已经关了（Esc / Finish 都会摘订阅，但摘之前
                 * 已经排队的那一拍还会到），到点先确认自己还活着。 */
                if (!IsLoaded) return;
                GestureTryMark.Visibility = Visibility.Visible;
                GestureTryName.Text = Loc.F("认出来了：{0}", string.IsNullOrWhiteSpace(g.Name) ? "?" : g.Name);
                GestureTryName.Visibility = Visibility.Visible;
            }));
        }
        catch (Exception ex) { InputPlus.Core.CoreLog.Swallow(ex, "引导页手势识别回调"); }
    }

    private void OnSchemeChecked(object sender, RoutedEventArgs e)
    {
        if (!IsLoaded) return;
        string scheme = SchemeClassic.IsChecked == true ? "capslock_plus" : "capslox";
        if (_host.Settings.Global.HotkeyScheme != scheme)
        {
            _host.ApplyHotkeyScheme(scheme);
        }
    }

    private void OnGestureChecked(object sender, RoutedEventArgs e)
    {
        if (!IsLoaded) return;
        SyncGestureTryRow();
    }

    private void OnNext(object sender, RoutedEventArgs e)
    {
        if (_step < LastStep)
        {
            ShowStep(_step + 1);
            return;
        }
        Finish();
    }

    private void OnBack(object sender, RoutedEventArgs e) => ShowStep(_step - 1);

    /// <summary>
    /// 「跳过」= 用户明确说"我不想看引导"，但他**没有**对开机自启 / 鼠标手势做任何知情选择
    /// （★ NEW-07 / v1.7.98）。
    ///
    /// 以前这里调的是 <see cref="Finish"/>，而 Finish() 会照着
    /// <c>StartupOn.IsChecked</c> / <c>GestureOn.IsChecked</c>（XAML 里两个都是
    /// <c>IsChecked="True"</c>）静默写盘：开机自启 + 手势总开关（52 条内置手势、
    /// 41 条绑右键、含 <c>killApp</c>）+ <c>OnboardingDone</c>。
    /// 这与 Esc 那条路上我们自己定性过的缺陷是同一个（"用户按 Esc 想关掉引导页，
    /// 结果是静默开了开机自启"），只是换了个按钮；而且第 3 步存在的全部理由就是
    /// "引导页必须让用户知情地选一次" —— 「跳过」恰恰绕过了这次知情选择。
    ///
    /// 现在的语义（与 Esc 区分开）：
    /// <list type="bullet">
    ///   <item><b>跳过</b> = 明确表态"别再弹了" → 只写 <c>OnboardingDone = true</c>，
    ///         自启与手势**一个字都不碰**（保持用户当前/默认配置，交给设置页）。</item>
    ///   <item><b>Esc</b> = "算了"但不表态 → 一个设置都不写，下次启动还会再弹
    ///         （见构造函数里的 PreviewKeyDown；这条符合 T5 清单字面要求）。</item>
    /// </list>
    /// </summary>
    private void OnSkip(object sender, RoutedEventArgs e) => Skip();

    private void Skip()
    {
        _host.Settings.Global.OnboardingDone = true;
        _host.SaveSettings();
        Close();
        _host.Notify(Loc.T("已跳过引导；开机自启与鼠标手势保持原样，随时可以在设置里改"));
    }

    /// <summary>
    /// 第 3 步那句"内置了 N 条手势，其中 M 条绑在右键上"必须按**真实**内置表算
    /// （★ T5 / v1.7.98）—— 手势表随 <see cref="GestureDefaults.Version"/> 的迁移块会变，
    /// 写死 52 / 41 迟早与实际不符，而这句话恰恰是用户决定"开不开手势"的依据。
    /// </summary>
    private void SyncGestureIntroText()
    {
        try
        {
            var builtin = InputPlus.Core.Gestures.BuiltinGestures.Create();
            int total = builtin.Count;
            int rightButton = builtin.Count(g =>
                string.Equals(g.Button, "right", StringComparison.OrdinalIgnoreCase));
            GestureIntroText.Text = Loc.F(
                "按住鼠标键画一笔就能触发动作。内置了 {0} 条手势，其中 {1} 条绑在右键上。",
                total, rightButton);
        }
        catch (Exception ex)
        {
            /* 算不出来就留着 XAML 里那句不带数字的原文，绝不能让引导页因为一句文案打不开。 */
            InputPlus.Core.CoreLog.Swallow(ex, "引导页手势条数文案");
        }
    }

    private void Finish()
    {
        bool startup = StartupOn.IsChecked == true;
        _host.Settings.Global.StartWithWindows = startup;

        /* 自启载体要跟"是否管理员模式"走，和设置页用**同一个入口**。
         *
         * 以前这里调的是 StartupManager.SetEnabled（只写注册表 Run 键）：
         * 管理员模式下首次引导留下的自启项是注册表那份，登录时照样弹 UAC，
         * 与"管理员模式改计划任务、登录静默提权"的承诺不一致。 */
        StartupManager.Sync(startup, _host.Settings.Global.RunAsAdmin);

        /* 鼠标手势总开关（T5）：内置手势默认全开、其中大部分绑右键（含 killApp），
         * 引导页必须让用户知情地选一次。选了「先不开」就把总开关关掉，
         * 右键菜单照常使用 —— 手势服务每个事件都现读这个值，不用重启。
         * （条数不在这里写死：文案由 SyncGestureIntroText 按真实内置表现算。） */
        _host.Settings.GestureOptions.Enabled = GestureOn.IsChecked == true;

        _host.Settings.Global.OnboardingDone = true;
        _host.SaveSettings();
        _host.RefreshTray();
        Close();
        _host.Notify(Loc.T("设置完成，按住 CapsLock 试试吧"));
    }
}
