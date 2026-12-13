using System.Drawing;
using System.Windows;
using System.Windows.Forms;
using InputPlus.Core;
using InputPlus.Core.Input;
using InputPlus.Core.Localization;
using InputPlus.Core.Settings;
using InputPlus.UI.Theme;
using Application = System.Windows.Application;
using MenuItem = System.Windows.Forms.ToolStripMenuItem;

namespace InputPlus.UI;

/// <summary>系统托盘图标与右键菜单（用 WinForms NotifyIcon，稳定且支持 Win11 通知区域）。</summary>
public sealed class TrayIcon : IDisposable
{
    private readonly NotifyIcon _icon;
    private readonly AppHost _host;
    private readonly ContextMenuStrip _menu;
    private readonly ToolStripMenuItem _menuTitle;
    private readonly ToolStripMenuItem _enabledItem;
    private readonly ToolStripMenuItem _capsStateItem;
    private readonly ToolStripMenuItem _gestureItem;
    private readonly ToolStripMenuItem _scrollItem;
    private readonly ToolStripMenuItem _holdDragItem;
    private readonly ToolStripMenuItem _openItem;
    private readonly ToolStripMenuItem _qbarItem;
    private readonly ToolStripMenuItem _mathItem;
    private readonly ToolStripMenuItem _aliasesItem;
    private readonly ToolStripMenuItem _helpItem;
    private readonly ToolStripMenuItem _githubItem;
    private readonly ToolStripMenuItem _reloadItem;
    private readonly ToolStripMenuItem _exitItem;
    private Icon? _customIcon;

    /// <summary>
    /// 双击托盘图标落到哪一页。
    ///
    /// 以前双击只是 `ShowMainWindow()` —— 打开的是**上次停留的页面**，
    /// 用户从托盘里点进来多半是想改设置，结果停在别的页还得自己找。
    /// 现在固定进「设置」。
    /// </summary>
    internal const string DoubleClickPage = "settings";

    public TrayIcon(AppHost host)
    {
        _host = host;
        _customIcon = LoadIcon();

        /* 菜单项一律先建空壳、文字统一交给 ApplyText() 填。
         * 之前每一项都在构造时把中文写死，切语言时没法回头改 ——
         * 现在文本只在一个地方出现，Relocalize() 直接再调一次就行。 */
        _menuTitle = new ToolStripMenuItem("") { Enabled = false };
        _enabledItem = new ToolStripMenuItem("", null, (_, _) => host.ToggleEnabled()) { CheckOnClick = false };
        _capsStateItem = new ToolStripMenuItem("", null, (_, _) => ToggleCaps()) { Enabled = false };

        /* 鼠标手势的总开关。以前只有两条路：设置页里勾，或者自己绑的一个快捷键。
         * 手势突然"怎么都不出来了"的时候，用户第一反应是来托盘找开关 ——
         * 这里给一个点一下就能关/开的入口，勾选状态跟配置实时同步。 */
        _gestureItem = new ToolStripMenuItem("", null, (_, _) => ToggleGestures()) { CheckOnClick = false };

        /* 平滑滚动、按住拖拽也各给一个托盘开关。
         * 这两个功能出厂都是关的，用户报"怎么没反应"时第一反应同样是来托盘找 ——
         * 之前这里只有"鼠标手势"一个开关，另外两个得进设置页翻，
         * 而"按住拖拽"还藏在切页之后。和手势一样，勾选状态实时跟配置同步。 */
        _scrollItem = new ToolStripMenuItem("", null, (_, _) => ToggleScroll()) { CheckOnClick = false };
        _holdDragItem = new ToolStripMenuItem("", null, (_, _) => ToggleHoldDrag()) { CheckOnClick = false };

        /* 菜单项写着"打开设置…"，就必须真的落到设置页。
         * 之前这里调的是无参 ShowMainWindow()，打开的是上次停留的页面 ——
         * 名字和行为对不上，用户会以为程序记错了位置。
         * 双击和菜单现在指向同一个常量，不会各改各的。 */
        _openItem = new ToolStripMenuItem("", null, (_, _) => host.ShowMainWindow(DoubleClickPage));
        _qbarItem = new ToolStripMenuItem("", null, (_, _) => host.ShowQbar());
        _mathItem = new ToolStripMenuItem("", null, (_, _) => host.ShowMathBoard());
        _aliasesItem = new ToolStripMenuItem("", null, (_, _) => host.ShowMainWindow("hotstrings"));
        _helpItem = new ToolStripMenuItem("", null, (_, _) => host.ShowMainWindow("help"));
        /* 「访问 GitHub 页面」：托盘里以前完全没有出口指向项目主页 ——
         * 想提 issue / 看更新说明的用户得自己想起仓库地址。
         * 和「使用帮助」同组（都在"看文档/找我们"这一块），不跨到「重新加载配置」那个分隔符后面。 */
        _githubItem = new ToolStripMenuItem("", null, (_, _) => OpenGitHubPage());
        _reloadItem = new ToolStripMenuItem("", null, (_, _) => host.ReloadAll());
        _exitItem = new ToolStripMenuItem("", null, (_, _) => ExitApp());

        var context = new ContextMenuStrip
        {
            ShowImageMargin = false,
            Font = new Font(FontManager.WinFormsFamilyName, 9f),
        };
        _menu = context;
        context.Items.AddRange(new ToolStripItem[]
        {
            _menuTitle,
            new ToolStripSeparator(),
            _enabledItem,
            _capsStateItem,
            _gestureItem,
            _scrollItem,
            _holdDragItem,
            new ToolStripSeparator(),
            _openItem,
            _qbarItem,
            _mathItem,
            _aliasesItem,
            _helpItem,
            _githubItem,
            new ToolStripSeparator(),
            _reloadItem,
            _exitItem,
        });
        context.Opening += (_, _) => UpdateCapsState();

        /* 菜单配色必须跟着主题走。
         * 一直是硬编码的浅色表：深色主题下弹出菜单是"一片亮白"，
         * 和主界面像是两个程序。现在从主题资源里取色，主题变了就重刷。 */
        ApplyMenuTheme(CurrentIsDark);
        Theme.ThemeManager.ThemeChanged += OnThemeChanged;
        /* 界面字体（v1.4.3）：ContextMenuStrip 不认 WPF 的 Font.Ui 资源，
         * 字体变了要自己重建一次 Font，否则托盘菜单永远是换字体之前那套字。 */
        FontManager.Changed += OnFontChanged;

        _icon = new NotifyIcon
        {
            Icon = _customIcon ?? SystemIcons.Application,
            Text = EnabledTooltip(true),
            Visible = true,
            ContextMenuStrip = context,
        };

        ApplyText();

        /* 双击 = 直接进「设置」页。
         * 单击不做事：托盘图标单击很容易误触，真要点什么走右键菜单。 */
        _icon.DoubleClick += (_, _) => host.ShowMainWindow(DoubleClickPage);
        _icon.BalloonTipClicked += (_, _) => host.ShowMainWindow();

        /* 启动气泡的正文要跟着**实际配置**走。
         *
         * 之前写死"按住 CapsLock 试试 A/S/D/F，或按 Caps+Q 打开搜索面板"——
         * 一是还在用旧名 CapsLock，二是用户可能已经把触发键改成 F13、
         * 把打开面板的键从 Q 换掉了，那这句提示就是错的。 */
        _icon.ShowBalloonTip(1800, AppInfo.ShortName + Loc.T(" 已启动"), StartupTip(host.Settings),
            ToolTipIcon.Info);
    }

    /// <summary>
    /// 把菜单文字按**当前语言**重填一遍。切换语言后由
    /// <see cref="AppHost.NotifyLocalizedSurfaces"/> 调用。
    ///
    /// 注：菜单上的快捷键提示（"Caps+Q"）是**用户自己的绑定**，不参与翻译 ——
    /// 只有自然语言部分走 <see cref="Loc.T"/>。
    /// </summary>
    public void Relocalize()
    {
        try
        {
            ApplyText();
            UpdateCapsState();
            _icon.Text = TrayTooltip();
            _icon.Icon = _customIcon ?? SystemIcons.Application;
        }
        catch (Exception ex)
        {
            CoreLog.Warn("刷新托盘菜单文字失败：" + ex.Message);
        }
    }

    /// <summary>菜单文字的**唯一**出处。改文案只改这里，别再散回构造函数。</summary>
    private void ApplyText()
    {
        _menuTitle.Text = AppInfo.ProductName;

        _openItem.Text = Loc.T("打开设置…");
        /* 这一项只表示"能打开 Qbar"，**不报快捷键**。
         *
         * 以前写的是 Loc.F("打开 Qbar  (Caps+{0})", Loc.T("Q"))：出厂 Q 已经改成
         * 「打开设置」（2026-12-13），Qbar 一颗键都没占 —— 括号里那个 Caps+Q
         * 按下去弹出的是设置页。托盘菜单是给"懒得翻设置"的人看的，最不该说假话。
         * 想按一下开 Qbar 的用户，去「按键映射」自己绑「Qbar 快速启动」。 */
        _qbarItem.Text = Loc.T("打开 Qbar");
        _aliasesItem.Text = Loc.T("别名替换");
        _helpItem.Text = Loc.T("使用帮助");
        _githubItem.Text = Loc.T("访问 GitHub 页面");
        _exitItem.Text = Loc.T("退出");

        /* 计算器 / 重新加载配置 这两项**带键位**，括号里那半句必须现算 ——
         * 2026-12-13 之前写死 "Caps+F2" / "Caps+F5"：用户把触发键换成 F13、
         * 或者把 mathBoard 改绑到别的键，托盘照旧报 Caps+F2（和上一条
         * "打开 Qbar (Caps+Q)" 是同一种病）。键位算不出来就整个括号都不写，
         * 宁可少说一句，也不指一颗按不出东西的键。
         *
         * 放在 UpdateCapsState 那条路上（菜单每次打开都会跑），
         * 所以改完绑定不用重启，下次右键就是对的。 */
        UpdateShortcutLabels();

        // 这几项的文字还取决于引擎/大写/手势开关等运行状态，交给 UpdateCapsState 统一算
        UpdateCapsState();
    }

    /// <summary>
    /// 根据当前配置生成一句**真实**的启动提示。
    ///
    /// 之前的实现里写死了"试试 A / S / D / F" —— 默认方案确实是这四个键，
    /// 但用户改过绑定后这句就是错的，而提示是最不该说错话的地方。
    /// 现在示例键从第 1 层的**实际绑定**里取（最多四个、只取无修饰键的），
    /// 一个都没绑时退回"按住即可使用层内绑定"，不再猜。
    ///
    /// 抽成只依赖 <see cref="AppSettings"/> 的静态方法，自检可以直接构造配置验。
    /// </summary>
    internal static string StartupTip(AppSettings s)
    {
        try
        {
            var trigger = s.Triggers
                .Where(t => t.Enabled)
                .OrderBy(t => t.LayerId)
                .FirstOrDefault();

            string keyName = trigger != null ? KeyName.Display(trigger.Key) : Loc.T("触发键");

            var keys = s.Layers.FirstOrDefault(l => l.Id == 1)?.Keys ?? new List<KeyBinding>();

            /* 示例键：取前四个"真的绑了东西"的单键。
             * 带修饰键的组合读起来太长（"Ctrl+K"塞进气泡会换行），跳过。 */
            var samples = new List<string>();
            foreach (var k in keys)
            {
                if (!k.IsBound) continue;
                if (KeyName.ParseCombo(k.Combo) is not { } parsed) continue;
                if (parsed.Mods != KeyModifiers.None) continue;

                string label = KeyName.Display(parsed.Key);
                if (!samples.Contains(label, StringComparer.OrdinalIgnoreCase))
                    samples.Add(label);
                if (samples.Count >= 4) break;
            }

            // "打开搜索面板"这个示例同样按真实绑定取
            string example = "";
            var qbarBinding = keys.FirstOrDefault(k => k.Action == "qbar" && k.IsBound);
            if (qbarBinding != null
                && KeyName.ParseCombo(qbarBinding.Combo) is { } qp
                && qp.Mods == KeyModifiers.None)
            {
                example = Loc.F("，或按 {0}+{1} 打开搜索面板", keyName, KeyName.Display(qp.Key));
            }

            if (samples.Count == 0)
                return Loc.F("按住 {0} 即可使用层内绑定{1}。", keyName, example);

            return Loc.F("按住 {0} 试试 {1}{2}。", keyName, string.Join(" / ", samples), example);
        }
        catch
        {
            return Loc.T("按住触发键即可使用全部功能。");
        }
    }

    private static void ToggleCaps()
    {
        Core.Input.HotkeyEngine.ToggleCapsLock();
    }

    /// <summary>
    /// 托盘上直接开关鼠标手势。
    ///
    /// 手势服务每个事件都读 <see cref="Core.Gestures.GestureOptions.Enabled"/>，
    /// 所以改完配置立刻生效，不需要重新挂钩子（正在画的那一笔会被丢弃）。
    /// </summary>
    private void ToggleGestures()
    {
        try
        {
            var opts = _host.Settings.GestureOptions;
            opts.Enabled = !opts.Enabled;
            _host.SaveSettings();
            UpdateGestureState();
            _host.Notify(opts.Enabled ? Loc.T("鼠标手势已开启") : Loc.T("鼠标手势已关闭"));
        }
        catch (Exception ex)
        {
            CoreLog.Warn("切换鼠标手势失败：" + ex.Message);
        }
    }

    /// <summary>把菜单上的手势开关拨到**配置里的真实状态**。菜单每次打开都会调。</summary>
    private void UpdateGestureState()
    {
        try
        {
            bool on = _host.Settings.GestureOptions.Enabled;
            _gestureItem.Checked = on;
            _gestureItem.Text = on ? Loc.T("鼠标手势：已开启") : Loc.T("鼠标手势：已关闭");
        }
        catch (Exception ex)
        {
            CoreLog.Warn("刷新手势开关状态失败：" + ex.Message);
        }
    }

    /// <summary>
    /// 托盘上直接开关平滑滚动。
    ///
    /// <see cref="Core.Scroll.SmoothScrollService"/> 每次滚轮都现读
    /// <see cref="Core.Settings.ScrollOptions.Enabled"/>，所以改完立刻生效；
    /// <see cref="AppHost.SettingsChanged"/> 还会让服务把"滚到一半的余量"补完。
    /// </summary>
    private void ToggleScroll()
    {
        try
        {
            var scroll = _host.Settings.Scroll ??= new ScrollOptions();
            scroll.Enabled = !scroll.Enabled;
            _host.SaveSettings();
            UpdateScrollState();
            _host.Notify(scroll.Enabled ? Loc.T("平滑滚动已开启") : Loc.T("平滑滚动已关闭"));
        }
        catch (Exception ex)
        {
            CoreLog.Warn("切换平滑滚动失败：" + ex.Message);
        }
    }

    /// <summary>把菜单上的平滑滚动开关拨到配置里的真实状态。</summary>
    private void UpdateScrollState()
    {
        try
        {
            bool on = _host.Settings.Scroll?.Enabled == true;
            _scrollItem.Checked = on;
            _scrollItem.Text = on ? Loc.T("平滑滚动：已开启") : Loc.T("平滑滚动：已关闭");
        }
        catch (Exception ex)
        {
            CoreLog.Warn("刷新平滑滚动开关状态失败：" + ex.Message);
        }
    }

    /// <summary>
    /// 托盘上直接开关按住拖拽。
    ///
    /// 这个开关改的是 <see cref="AppSettings.HoldDragEnabled"/> ——
    /// 与设置页「按住拖拽」那张卡的开关是同一个值；
    /// <see cref="AppHost.SettingsChanged"/> 会调到 <see cref="Core.HoldDrag.HoldDragService.ApplySettings"/>
    /// 装上或卸下引擎，不用重启程序。
    /// </summary>
    private void ToggleHoldDrag()
    {
        try
        {
            bool on = !_host.Settings.HoldDragEnabled;
            _host.Settings.HoldDragEnabled = on;
            _host.SaveSettings();
            UpdateHoldDragState();
            _host.Notify(on ? Loc.T("按住拖拽已开启") : Loc.T("按住拖拽已关闭"));
        }
        catch (Exception ex)
        {
            CoreLog.Warn("切换按住拖拽失败：" + ex.Message);
        }
    }

    /// <summary>把菜单上的按住拖拽开关拨到配置里的真实状态。</summary>
    private void UpdateHoldDragState()
    {
        try
        {
            bool on = _host.Settings.HoldDragEnabled;
            _holdDragItem.Checked = on;
            _holdDragItem.Text = on ? Loc.T("按住拖拽：已开启") : Loc.T("按住拖拽：已关闭");
        }
        catch (Exception ex)
        {
            CoreLog.Warn("刷新按住拖拽开关状态失败：" + ex.Message);
        }
    }

    /// <summary>
    /// 菜单里两句带键位的文案（「计算器」「重新加载配置」）按**当前配置**重算。
    ///
    /// 括号里那半句是用户在**他自己机器上**要按的组合键：触发键取自第 1 层的实际触发键
    /// （用户把 CapsLock 换成 F13 就写 F13），键名取自第 1 层里绑这个动作的那颗键。
    /// 算不出来（第 1 层没触发键 / 这个动作没绑在任何键上）就整句去掉括号 ——
    /// 见 <see cref="ShortcutLabelOf"/>。
    /// </summary>
    private void UpdateShortcutLabels()
    {
        try
        {
            var s = _host.Settings;

            string math = ShortcutLabelOf(s, "mathBoard");
            _mathItem.Text = math.Length == 0
                ? Loc.T("计算器")
                : Loc.F("计算器  ({0})", math);

            string reload = ShortcutLabelOf(s, "reload");
            _reloadItem.Text = reload.Length == 0
                ? Loc.T("重新加载配置")
                : Loc.F("重新加载配置  ({0})", reload);
        }
        catch (Exception ex)
        {
            CoreLog.Warn("刷新托盘菜单键位失败：" + ex.Message);
        }
    }

    /// <summary>
    /// "这个动作在用户配置里怎么按" —— 例如 <c>Caps+F2</c>、<c>F13+F5</c>、<c>Caps+Ctrl+K</c>。
    ///
    /// 返回空串表示**说不准**：第 1 层没有启用的触发键（没有触发键就没有"按住 X"这层前缀），
    /// 或者这个动作压根没绑在第 1 层的任何一颗键上。调用方据此把整个括号去掉 ——
    /// 宁可少说，也不能像以前那样写死一个 `Caps+F2` 骗人。
    ///
    /// 纯函数（只吃 <see cref="AppSettings"/>），自检可以直接构造配置验，不必驱动托盘。
    /// </summary>
    internal static string ShortcutLabelOf(AppSettings? s, string actionId)
    {
        if (s == null || string.IsNullOrWhiteSpace(actionId)) return "";

        try
        {
            /* 触发键取法照 StartupTip / GuideView.TriggerLabelOf：
             * 第 1 层里优先"启用的"那一颗，没有启用就看同一层有没有配了键（只是被停用）。
             * 两者都没有 → 这一层根本没有触发键，任何 "X+键" 的说法都是编的。 */
            var trigger = s.Triggers?.FirstOrDefault(t => t.LayerId == 1 && t.Enabled)
                          ?? s.Triggers?.FirstOrDefault(t => t.LayerId == 1);
            string triggerKey = (trigger?.Key ?? "").Trim();
            if (triggerKey.Length == 0) return "";

            /* 键帽文字复用「快速上手」那一套查找（含无修饰键 / 带修饰键的写法），
             * 保证托盘说的和那一页显示的**是同一颗键**。 */
            var keys = s.Layers?.FirstOrDefault(l => l.Id == 1)?.Keys;
            string? keycap = Core.Actions.QuickKeyHints.FindKeycap(
                keys, a => string.Equals((a ?? "").Trim(), actionId, StringComparison.OrdinalIgnoreCase));
            if (string.IsNullOrWhiteSpace(keycap)) return "";

            string triggerLabel = string.Equals(triggerKey, "capslock", StringComparison.OrdinalIgnoreCase)
                ? "Caps"
                : KeyName.Display(triggerKey);

            return triggerLabel + "+" + keycap!.Trim();
        }
        catch
        {
            return "";
        }
    }

    private void UpdateCapsState()
    {
        UpdateShortcutLabels();     // 键位跟着配置走，菜单每次打开都要重算
        _enabledItem.Text = _host.Engine.Enabled
            ? Loc.F("暂停 {0}", AppInfo.ShortName)
            : Loc.F("恢复 {0}", AppInfo.ShortName);
        _capsStateItem.Text = Core.Input.HotkeyEngine.CapsLockOn ? Loc.T("大写锁定：开") : Loc.T("大写锁定：关");
        UpdateGestureState();
        UpdateScrollState();
        UpdateHoldDragState();
        _icon.Icon = _customIcon ?? SystemIcons.Application;
    }

    public void SetEnabled(bool enabled)
    {
        try
        {
            _enabledItem.Text = enabled
                ? Loc.F("暂停 {0}", AppInfo.ShortName)
                : Loc.F("恢复 {0}", AppInfo.ShortName);
            _icon.Text = EnabledTooltip(enabled);
        }
        catch { }   /* 预期内：探测/重试型，失败即视为无结果 */
    }

    /// <summary>
    /// 托盘提示：除了"运行中"，还要写出**当前生效的改键**。
    ///
    /// 用户开了「Ctrl ↔ Alt（左）」之后，Ctrl+C 会变成 Alt+C —— 这是预设语义，
    /// 但界面上没有任何地方告诉他"现在 Ctrl 是 Alt"，只能凭"复制不好使"猜。
    /// 悬停托盘就能看到，至少不用再猜。
    /// </summary>
    private string TrayTooltip()
    {
        string text = EnabledTooltip(_host.Engine.Enabled);

        try
        {
            var remaps = _host.Settings.Global.BaseRemaps;
            if (remaps.Count > 0)
            {
                string pairs = string.Join("、", remaps.Take(2).Select(r => $"{KeyNameOf(r.From)}→{KeyNameOf(r.To)}"));
                if (remaps.Count > 2) pairs += "…";
                text += Environment.NewLine + Loc.F("改键生效：{0}", pairs);
            }

            /* 设备专属改键不进全局表（这正是不想"换个键盘还在改"的原因），
             * 所以托盘这里得单独提一句，否则用户会以为规则丢了。 */
            int deviceRules = _host.Settings.Profiles.Where(p => !p.Shared).Sum(p => p.Remaps.Count);
            if (deviceRules > 0)
                text += Environment.NewLine + Loc.F("另有 {0} 条设备专属改键", deviceRules);
        }
        catch { }

        /* NotifyIcon.Text 有长度上限（127），超了会直接抛。 */
        return text.Length <= 120 ? text : text[..119] + "…";
    }

    private static string KeyNameOf(string? key)
    {
        if (string.IsNullOrWhiteSpace(key)) return "?";
        return key!.Trim().ToLowerInvariant() switch
        {
            "capslock" => "Caps",
            "lctrl" or "ctrl" => "Ctrl",
            "rctrl" => "RCtrl",
            "lalt" or "alt" => "Alt",
            "ralt" => "RAlt",
            "lshift" or "shift" => "Shift",
            "rshift" => "RShift",
            "lwin" or "win" => "Win",
            "rwin" => "RWin",
            _ => key!,
        };
    }

    /// <summary>
    /// 托盘提示文字。必须带上"双击打开设置" —— 托盘图标没有任何可见提示，
    /// 不写出来没人知道能双击。
    /// </summary>
    internal static string EnabledTooltip(bool enabled)
        => enabled
            ? Loc.F("{0}（双击打开设置）", AppInfo.ProductName)
            : Loc.F("{0} 已暂停（双击打开设置）", AppInfo.ShortName);

    private static Icon? LoadIcon()
    {
        try
        {
            var uri = new Uri("pack://application:,,,/Assets/app.ico", UriKind.Absolute);
            using var stream = System.Windows.Application.GetResourceStream(uri)?.Stream;
            return stream == null ? null : new Icon(stream);
        }
        catch (Exception ex)
        {
            CoreLog.Warn("加载托盘图标失败：" + ex.Message);
            return null;
        }
    }

    private void ExitApp()
    {
        /* 重建索引的时候退出要先问一句（v1.7.99）：退出会掐掉这一轮，
         * 下次启动还得从头扫/从头抽。判据只用 Building —— 为什么不能用 Ready
         * 见 ExitGuard 里的注释。 */
        try
        {
            if (!ExitGuard.ConfirmExitWhileIndexing()) return;
        }
        catch (Exception ex)
        {
            /* 弹窗自己出问题不该让人退不出去（ExitGuard 内部已经兜过一层，
             * 这里是双保险：它是退出路径上的一环，绝不能成为新的退出障碍）。 */
            CoreLog.Swallow(ex, "退出前确认索引重建");
        }

        /* 托盘菜单的回调跑在 WinForms 的消息线程上：从这里抛出去的异常会被
         * 那边的消息循环吞掉，用户看到的就是"图标没了、程序还在任务管理器里"。
         * 所以整个退出动作必须自己兜住，并在兜底时保证进程真的结束。 */
        try
        {
            _icon.Visible = false;
            _host.ExitApp();
        }
        catch (Exception ex)
        {
            CoreLog.Error("托盘退出失败，强制结束进程", ex);
            try { CoreLog.Flush(); } catch { }
            Environment.Exit(0);
        }
    }

    /// <summary>
    /// 托盘「访问 GitHub 页面」。
    ///
    /// 地址只认 <see cref="UpdateService.GitHubUrl"/> 这一个源（和「关于」页的链接、
    /// 更新检查用的是同一个常量），绝不在菜单里写死第二份 URL ——
    /// 仓库改名/迁移时只需要改一处，不会留下一个点开是 404 的菜单项。
    /// 起进程一律走 <see cref="ExternalLaunch.ForTarget"/>：网址不是本机路径，
    /// 它不会去设工作目录（设了浏览器也不认，反而会给子进程一个我们自己的当前目录）。
    /// </summary>
    private void OpenGitHubPage()
    {
        try
        {
            System.Diagnostics.Process.Start(
                InputPlus.Core.Windows.ExternalLaunch.ForTarget(InputPlus.Core.Update.UpdateService.GitHubUrl));
        }
        catch (Exception ex)
        {
            CoreLog.Swallow(ex, "打开 GitHub 页面");
            _host?.Notify(Loc.T("打开 GitHub 页面失败，详情见日志"));
        }
    }

    public void Dispose()
    {
        try
        {
            Theme.ThemeManager.ThemeChanged -= OnThemeChanged;
            FontManager.Changed -= OnFontChanged;
            _icon.Visible = false;
            _icon.Dispose();
            _customIcon?.Dispose();
        }
        catch { }   /* 预期内：探测/重试型，失败即视为无结果 */
    }

    // ---------------- 菜单主题 ----------------

    /// <summary>当前主题是否深色（跟随系统时按系统设置判）。</summary>
    private static bool CurrentIsDark =>
        Theme.ThemeManager.Current == Theme.ThemeManager.Mode.Dark
        || (Theme.ThemeManager.Current == Theme.ThemeManager.Mode.System && Theme.ThemeManager.IsDarkSystem);

    /// <summary>
    /// 托盘菜单的字体：跟着「设置 → 外观 → 界面字体」走（v1.4.3）。
    ///
    /// 这里是一个 WinForms <c>ContextMenuStrip</c>，不在 WPF 的可视树里，
    /// 换 <c>Font.Ui</c> 资源对它没有任何影响 —— 只能自己新建一个 <c>Font</c>。
    /// 族名必须是**单个已安装**的族（见 <see cref="FontManager.WinFormsFamilyName"/>）：
    /// WinForms 不认识 "微软雅黑, Segoe UI" 这种逗号串，传进去会静默退回 Microsoft Sans Serif，
    /// 中文菜单项就变成方块了。
    /// </summary>
    private void ApplyMenuFont()
    {
        try
        {
            _menu.Font = new Font(FontManager.WinFormsFamilyName, 9f);
        }
        catch (Exception ex)
        {
            CoreLog.Swallow(ex, "托盘菜单字体");
        }
    }

    private void OnFontChanged() => ApplyMenuFont();
    private void OnThemeChanged(bool dark)
    {
        try
        {
            var app = Application.Current;
            if (app == null) { ApplyMenuTheme(dark); return; }
            app.Dispatcher.BeginInvoke(() => ApplyMenuTheme(dark));
        }
        catch (Exception ex) { CoreLog.Warn("刷新托盘菜单主题失败：" + ex.Message); }
    }

    /// <summary>
    /// 用主题资源给右键菜单上色。
    ///
    /// 以前这里是一张写死的浅色调色板（名字还叫 DarkColorTable）——
    /// 深色主题下弹出的菜单是一片亮白，和旁边的主窗口完全不是一套。
    /// 现在颜色全部从 Brush.* 里取，取不到才退回内置默认值。
    /// </summary>
    private void ApplyMenuTheme(bool dark)
    {
        try
        {
            var p = MenuPalette.Create(dark);
            _menu.BackColor = p.Background;
            _menu.ForeColor = p.Text;
            _menu.Renderer = new ThemedRenderer(p);

            foreach (ToolStripItem item in _menu.Items)
                item.ForeColor = item.Enabled ? p.Text : p.Muted;

            _menu.Invalidate();
        }
        catch (Exception ex)
        {
            CoreLog.Warn("应用托盘菜单配色失败：" + ex.Message);
        }
    }

    private static Color BrushColor(string key, Color fallback)
    {
        try
        {
            if (System.Windows.Application.Current?.TryFindResource(key) is System.Windows.Media.SolidColorBrush b)
            {
                var c = b.Color;
                return Color.FromArgb(c.A, c.R, c.G, c.B);
            }
        }
        catch { }
        return fallback;
    }

    /// <summary>自检用：取托盘菜单在某主题下的底色，确认深色确实比浅色暗。</summary>
    internal static Color MenuBackgroundForTest(bool dark) => MenuPalette.Create(dark).Background;

    /// <summary>自检用：取托盘菜单在某主题下的文字色。</summary>
    internal static Color MenuTextForTest(bool dark) => MenuPalette.Create(dark).Text;

    private sealed class MenuPalette
    {
        public Color Background;
        public Color Border;
        public Color Selected;
        public Color Text;
        public Color Muted;

        public static MenuPalette Create(bool dark)
        {
            /* 只有"请求的主题 == 当前已装载的主题"时，资源字典里的颜色才代表这个主题；
             * 否则（例如自检里刚切过主题再回头问另一个主题的配色）会读到错的字典。
             * 这种时候用内置默认值，两份默认值本身就分浅/深。 */
            bool live = CurrentIsDark == dark;
            Color C(string key, Color fallback) => live ? BrushColor(key, fallback) : fallback;

            if (dark)
            {
                return new MenuPalette
                {
                    Background = C("Brush.Surface", Color.FromArgb(30, 36, 48)),
                    Border = C("Brush.Border", Color.FromArgb(47, 55, 70)),
                    Selected = C("Brush.Selected", Color.FromArgb(42, 51, 65)),
                    Text = C("Brush.TextPrimary", Color.FromArgb(232, 237, 246)),
                    Muted = C("Brush.TextTertiary", Color.FromArgb(154, 167, 188)),
                };
            }

            return new MenuPalette
            {
                Background = C("Brush.Surface", Color.FromArgb(255, 255, 255)),
                Border = C("Brush.Border", Color.FromArgb(227, 231, 239)),
                Selected = C("Brush.Selected", Color.FromArgb(239, 243, 251)),
                Text = C("Brush.TextPrimary", Color.FromArgb(27, 34, 48)),
                Muted = C("Brush.TextTertiary", Color.FromArgb(122, 133, 152)),
            };
        }
    }

    private sealed class ThemedColorTable : ProfessionalColorTable
    {
        private readonly MenuPalette _p;
        public ThemedColorTable(MenuPalette p) => _p = p;

        public override Color ToolStripDropDownBackground => _p.Background;
        public override Color ImageMarginGradientBegin => _p.Background;
        public override Color ImageMarginGradientMiddle => _p.Background;
        public override Color ImageMarginGradientEnd => _p.Background;
        public override Color MenuBorder => _p.Border;
        public override Color MenuItemBorder => _p.Selected;
        public override Color MenuItemSelected => _p.Selected;
        public override Color MenuItemSelectedGradientBegin => _p.Selected;
        public override Color MenuItemSelectedGradientEnd => _p.Selected;
        public override Color MenuItemPressedGradientBegin => _p.Selected;
        public override Color MenuItemPressedGradientEnd => _p.Selected;
        public override Color SeparatorDark => _p.Border;
        public override Color SeparatorLight => _p.Background;
        public override Color ToolStripBorder => _p.Border;
    }

    private sealed class ThemedRenderer : ToolStripProfessionalRenderer
    {
        private readonly MenuPalette _p;
        public ThemedRenderer(MenuPalette p) : base(new ThemedColorTable(p))
        {
            _p = p;
            RoundedEdges = false;
        }

        protected override void OnRenderItemText(ToolStripItemTextRenderEventArgs e)
        {
            if (e.Item is { Enabled: false }) e.TextColor = _p.Muted;
            else if (!e.Item.Selected) e.TextColor = _p.Text;
            base.OnRenderItemText(e);
        }

        protected override void OnRenderToolStripBorder(ToolStripRenderEventArgs e)
        {
            using var pen = new Pen(_p.Border);
            var r = e.ToolStrip.ClientRectangle;
            r.Width -= 1;
            r.Height -= 1;
            e.Graphics.DrawRectangle(pen, r);
        }
    }
}