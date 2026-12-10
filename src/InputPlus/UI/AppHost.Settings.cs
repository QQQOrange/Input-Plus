using System.Windows;
using System.Windows.Threading;
using InputPlus.Core;
using InputPlus.Core.Actions;
using InputPlus.Core.Gestures;
using InputPlus.Core.Input;
using InputPlus.Core.Localization;
using InputPlus.Core.Qbar;
using InputPlus.Core.Settings;
using InputPlus.Core.Update;
using InputPlus.Core.Windows;
using InputPlus.UI.Theme;
using InputPlus.UI.Windows;

namespace InputPlus.UI;

/// <summary>
/// 设置：保存/广播、启用暂停、导入导出、恢复默认、重新加载。
/// </summary>
public sealed partial class AppHost
{
    // ---------------- 设置 ----------------
    /// <summary>
    /// 保存设置并**广播变更**。
    ///
    /// 之前只写文件、不通知任何人，导致"按键映射页改完绑定，
    /// 已经打开的快捷键速查页、触发键页还显示旧内容"。
    ///
    /// 现在每次保存都触发 <see cref="SettingsChanged"/>，
    /// 各页面自行决定要不要刷新 —— 速查表因此能即时更新。
    /// </summary>
    /// <summary>
    /// 全局搜索选中某条别名时，把触发词放这儿；
    /// 别名页加载后取走并选中 —— 跨页面选中最省事的做法。
    /// </summary>
    public string? PendingAliasTrigger { get; set; }

    /// <summary>取走"待选中的别名"（取一次就清空）。</summary>
    public string? TakePendingAlias()
    {
        string? trigger = PendingAliasTrigger;
        PendingAliasTrigger = null;
        return trigger;
    }

    public void SaveSettings()
    {
        /* 浮层阴影是**唯一一种"改完立刻要看见"的投影设置**：用户点一下开关，
         * 下一次弹右键菜单就该有/没影子。放在这里 (= 两个设置入口共用的漏斗)
         * 而不是各窗口自己去通知：以后再加一个设置入口不用记得调它。
         * 幂等、只改 3 个 double，比一次设置通知还便宜。 */
        OverlayShadow.Apply(Settings.Bar.Shadow);

        /* 防抖 400ms：参数框是逐字符触发，以前每敲一个字就序列化 + 加密 + 三次磁盘操作。
         * 现在界面线程只记一笔，真正落盘由后台写线程在静默后完成。 */
        SettingsStore.RequestSave(Settings);


        /* 防抖动：打字时每次按键都会调 SaveSettings（参数框的 TextChanged），
         * 直接同步通知会让所有页面跟着重绘，卡顿明显。
         * 这里延迟到下一轮消息循环的空闲时刻再通知，
         * 一轮连续编辑只会刷新一次。 */
        _settingsNotifyPending = true;
        if (_settingsNotifyQueued) return;
        _settingsNotifyQueued = true;

        _dispatcher.BeginInvoke(new Action(() =>
        {
            _settingsNotifyQueued = false;
            if (!_settingsNotifyPending) return;
            _settingsNotifyPending = false;
            SettingsChanged?.Invoke();
        }), System.Windows.Threading.DispatcherPriority.Background);
    }

    private bool _settingsNotifyPending;
    private bool _settingsNotifyQueued;

    /// <summary>「已合并 N 条重复手势」这条提示本进程是否已经弹过（一次运行最多弹一条）。</summary>
    private bool _gestureMergeNotified;

    /// <summary>
    /// 合并重复手势（同签名 + 形状 ≤2%），**保留使用次数最多的那条**，然后保存。
    ///
    /// 挂在这里的原因：<see cref="GestureIdentity.RemoveDuplicates"/> 以前只在启动的
    /// <c>GestureDefaults.Ensure</c> 里跑，导入 / 恢复 / 同步 / 手势页保存都不跑 ——
    /// 所以"一次运行里后加进来的重复项"会一直留到下次完整重启，这期间用户画那条
    /// 手势永远只命中列表靠前的那条（现场：右键 ↓ 一簇四条只有一条能响）。
    ///
    /// 语义：
    /// <list type="bullet">
    ///   <item>只改内存，合并之后调 <see cref="SaveSettings"/> 落盘。落盘走的是既有
    ///         <c>SettingsStore</c> 路径 —— 它每次保存都先把上一代主文件轮换成
    ///         <c>settings.json.bak</c>，所以**合并前的状态天然有备份**，不另造一套。</item>
    ///   <item>提示只弹一条（<c>_gestureMergeNotified</c> 闸门），且只在真删了东西时弹；
    ///         <paramref name="announce"/> = false 时由调用方自己把数字拼进它那条提示里。</item>
    ///   <item>幂等：没有重复项时返回 0，不保存、不弹提示、不写噪音日志。</item>
    /// </list>
    /// </summary>
    /// <param name="reason">日志里标明这一遍是谁触发的（"启动" / "重新加载配置" / "手势页保存"）。</param>
    /// <param name="announce">true = 由本方法弹提示（一次运行最多一条）。</param>
    /// <returns>合并（删掉）的条数。</returns>
    public int MergeDuplicateGestures(string reason, bool announce = true)
    {
        /* ★ 2026-12-04（BUG-03）：**先**把合并前的整份手势表另存一份带时间戳的快照，
         * 再合并 —— 快照不参与 `.bak` 的日常轮换。
         *
         * 为什么必须在 `GestureDedupe.Merge` 之前取：Merge 是就地改
         * `Settings.Gestures` 的（`RemoveDuplicates` 结尾 `Clear` + `AddRange`），
         * 合并之后再取就只剩胜者了，撤销入口也就没意义。
         *
         * 为什么不能只靠 `.bak`：`SaveSettings()` 走 `RequestSave` = 400ms 防抖 +
         * 后台写线程，而 `WriteJsonLocked` 每次写盘都把上一代轮换成 `.bak` ——
         * 用户在界面上的**任何一次**改动（一个字符、拖一下滑杆）都会把"合并前"
         * 那一代冲掉。`announce:false` 的那条路径同样必须有撤销入口，
         * 所以这一步不看 `announce`。 */
        var before = Settings.Gestures == null
            ? null
            : new List<Core.Gestures.MouseGesture>(Settings.Gestures);

        int merged = GestureDedupe.Merge(Settings, reason);
        if (merged <= 0) return 0;

        SettingsStore.WriteGestureSnapshot(before);

        /* 先保存再提示：保存会顺带把合并前那一代轮换成 .bak，
         * 用户后悔时还有得救（.bak 就是"合并前"；真正的长期退路是上面那份快照）。 */
        SaveSettings();

        if (announce && !_gestureMergeNotified)
        {
            _gestureMergeNotified = true;
            Notify(Loc.F("已合并 {0} 条重复手势（保留使用次数最多的）", merged));
        }
        return merged;
    }

    /// <summary>把待保存的设置立刻落盘（退出、备份、切换加密前调用）。</summary>
    public void FlushSettings()
    {
        SettingsStore.FlushPending();
    }

    /// <summary>
    /// 在界面线程上把当前设置序列化成 JSON，供后台线程（备份/指纹）安全使用。
    /// 后台线程自己序列化活对象时，碰到 UI 正在增删的集合会抛"集合已修改"。
    /// </summary>
    public string SettingsJsonSnapshot()
    {
        if (_dispatcher.CheckAccess())
            return System.Text.Json.JsonSerializer.Serialize(Settings, SettingsStore.JsonOptions);

        try
        {
            /* 带超时的 Invoke：界面线程若正卡在别处，宁可 2 秒后自己退化成
             * 直接序列化，也不要让后台备份线程无限期挂着（更不会死锁退出流程）。 */
            var op = _dispatcher.InvokeAsync(() =>
                System.Text.Json.JsonSerializer.Serialize(Settings, SettingsStore.JsonOptions));

            if (op.Task.Wait(TimeSpan.FromSeconds(2)) && op.Task.IsCompletedSuccessfully)
                return op.Task.Result;

            CoreLog.Warn("界面线程 2 秒内没有交出设置快照，退化为直接序列化");
        }
        catch (Exception ex)
        {
            CoreLog.Warn("获取设置快照失败，退化为直接序列化：" + ex.Message);
        }

        return System.Text.Json.JsonSerializer.Serialize(Settings, SettingsStore.JsonOptions);
    }

    /// <summary>
    /// 把第 1 层（基础层）的按键恢复成所选方案的默认值，其它层不动。
    ///
    /// 具体规则与"为什么必须就地改 List"见
    /// <see cref="DefaultSettings.ResetLayerOne"/> —— 抽成静态是为了让自检
    /// 能直接验，不必为了一个纯数据操作起一整套宿主。
    /// </summary>
    /// <summary>
    /// 以普通权限重启（**只在用户明确点击时**调用）。
    ///
    /// 为什么需要：管理员权限下，部分机器（安全软件 / UIPI）会让键盘钩子收不到任何按键，
    /// 热键整体失效。这是权限边界，程序内部修不了 —— 只能回到普通权限。
    ///
    /// 为什么必须走 explorer：从提权进程直接 Process.Start 出来的子进程会**继承**提权令牌，
    /// 只有让已经在普通权限下的 explorer 去拉起，才是真正的降权。
    /// </summary>
    public bool RestartUnelevated()
    {
        bool previousRunAsAdmin = Settings.Global.RunAsAdmin;
        string? exe = Environment.ProcessPath;

        try
        {
            if (string.IsNullOrEmpty(exe))
            {
                Notify(Loc.T("重启失败：找不到当前程序路径"));
                return false;
            }

            Settings.Global.RunAsAdmin = false;   // 否则新实例又会自己提权回来
            SaveSettings();

            try { SingleInstance.Release(); } catch { }

            /* 必须是"借 explorer 之手"：从提权进程直接 CreateProcess 出来的子进程
             * 继承的是提升令牌，用户以为降权了、其实还是管理员（而且这次还关掉了
             * RunAsAdmin，下次启动也会静静地把管理员身份带回来）。
             *
             * 但 explorer **不转发参数**：以前给 `--noelevate` 会被它当成"要打开的
             * 另一个路径"，解析不出来就打开「文档」文件夹，程序没起来（2026-11-29 现场）。
             * 现在改成落地一次性标记，新进程启动时自己读（见 ElevationHelper）。 */
            Core.ElevationHelper.RequestMediumRestartOnce();
            if (!Core.App.HookHostLauncher.TryLaunchViaExplorer(exe, out string detail))
            {
                Core.ElevationHelper.CancelMediumRestartOnce();
                CoreLog.Warn("以普通权限重启失败：" + detail);
                ReviveAfterFailedRestart(previousRunAsAdmin);
                Notify(Loc.T("以普通权限重启失败：") + detail);
                return false;
            }

            /* 用户已经明确要离开管理员模式：下次再提权时重新提示一遍边界。 */
            Core.App.ElevationNotice.ResetForTest();
            CoreLog.Warn("用户选择以普通权限重启（" + detail + "）");

            /* 等到新进程真拿到单实例锁再退。理由和 RestartSelfForHookRecovery 一样：
             * 我们的退出链（网盘同步 / 索引 / UIA·COM）要 4~7 秒，新进程等不到就会
             * 自己退掉，接着我们也退完 —— 用户看到的是"点了重启，程序就没了"。
             * 2026-11-30 14:05 的自动退出就是这个形状。 */
            if (!WaitHandover(TimeSpan.FromSeconds(25)))
            {
                Core.ElevationHelper.CancelMediumRestartOnce();
                CoreLog.Warn("新进程没有接手（25 秒内没拿到单实例锁）：取消这次重启，继续以当前权限运行");
                ReviveAfterFailedRestart(previousRunAsAdmin);
                Notify(Loc.T("重启没成功，已取消：程序继续运行"));
                return false;
            }
            CoreLog.Info("新进程已接手单实例锁，旧进程退出");

            _dispatcher.BeginInvoke(() => ExitApp());
            return true;
        }
        catch (Exception ex)
        {
            ReviveAfterFailedRestart(previousRunAsAdmin);
            Notify(Loc.T("重启失败：") + ex.Message);
            return false;
        }
    }

    /// <summary>
    /// 降权重启失败后的回退：把设置改回"以管理员身份运行"，并把单实例锁抢回来。
    ///
    /// 为什么要回滚：<see cref="RestartUnelevated"/> 一开始就把 RunAsAdmin 写成
    /// false 并落了盘（否则新实例会自己提权回来）。拉不起来时如果不改回来，
    /// 用户下次启动会**悄悄**变成普通权限 —— 与他点的按钮意图相反。
    /// </summary>
    private void ReviveAfterFailedRestart(bool previousRunAsAdmin)
    {
        try
        {
            Settings.Global.RunAsAdmin = previousRunAsAdmin;
            SaveSettings();
        }
        catch (Exception ex) { CoreLog.Swallow(ex, "回滚以管理员身份运行设置"); }

        /* Release() 已经把互斥体放掉了；不抢回来，用户可以再开一个实例，
         * 两个实例会互相抢钩子。抢不回来也不算错误（最坏是下次启动才发现）。 */
        try { SingleInstance.TryAcquire(out _, 0); } catch { }
    }

    /// <summary>
    /// 把工作集还给系统（内存"瘦身"）。
    ///
    /// .NET 启动后保留着大量已经用不到的页面；托盘常驻程序动辄 150 MB 看着不体面。
    /// 这里只做**一次**主动回收（空闲 60 秒 + 最小化到托盘时），
    /// 不做定时回收 —— 那会造成反复缺页，反而更卡。
    /// </summary>
    public void TrimWorkingSet()
    {
        /* ★ v1.7.79：**不再收缩工作集**。
         *
         * 现场（12-03 10:11）：索引刚按需打开，私有内存 732MB；启动 60 秒的定时器
         * 把工作集打到 3MB（日志"732 MB → 3 MB"）。紧接着的输入全部要硬缺页，
         * 而磁盘正被索引写满 —— 键盘钩子 37 颗物理按键被系统摘掉，
         * 附加菜单里的点击也丢了。用户看到的就是"点收藏卡住 + 键鼠失灵几秒"。
         *
         * 现在真正的内存回收是"索引空闲释放"（关 writer、放映射），
         * 那是把内存真的还给系统；这里这种"把活页换出去"只会制造缺页风暴。
         * 保留方法只为兼容调用点，实际什么都不做。 */
        CoreLog.Info("工作集收缩已停用（会制造缺页风暴，内存交给索引空闲释放）");
    }

    /// <summary>把指定层恢复成默认（按键映射页的「恢复本页默认设置」用它）。</summary>
    public void ResetLayer(int layerId)
    {
        DefaultSettings.ResetLayer(Settings, layerId, Settings.Global.HotkeyScheme);
        SaveSettings();
    }

    public void ApplyHotkeyScheme(string scheme)
    {
        DefaultSettings.ResetLayerOne(Settings, scheme);
        SaveSettings();
    }

    /// <summary>
    /// 清理"只选了『自定义按键』分类、但从没设置过"的绑定。
    ///
    /// 这类绑定的动作是 customKey，但既没有要发送的键、也没有目标程序 ——
    /// 按下去什么都不会发生。以前它会被原样保存，重启后那个键还显示「自定义按键」，
    /// 用户看到的就是"我没设置成功，它怎么记住了"。
    ///
    /// 现在开机统一改回「无操作」，并写一条日志（可追溯，不会静默改数据）。
    /// </summary>
    internal static int ResetIncompleteCustomKeys(Core.Settings.AppSettings s)
    {
        int fixedCount = 0;
        try
        {
            foreach (var layer in s.Layers)
            {
                foreach (var b in layer.Keys)
                {
                    if (!IsIncompleteAction(b)) continue;

                    b.Action = "doNothing";
                    b.Arg = "";
                    fixedCount++;
                }
            }

            if (fixedCount > 0)
                CoreLog.Warn($"清理了 {fixedCount} 个未完成的自定义按键绑定（没有设过要发送的键），已恢复为「无操作」");
        }
        catch (Exception ex) { CoreLog.Swallow(ex, "清理未完成的自定义按键"); }
        return fixedCount;
    }

    /// <summary>
    /// 按已有触发词**推断**前缀符号。
    ///
    /// 为什么需要：前缀从"任意符号都认"改成"只认一个"以后，默认值是 `/`，
    /// 而老用户的触发词多半是 `;mail` 这种 —— 升级后突然全都不展开了。
    /// 这里在启动时看一眼：现有触发词都以同一个符号开头、而当前前缀对不上，
    /// 就把前缀改成那个符号（并写日志），用户不用手动改。
    /// </summary>
    internal static char? InferSnippetPrefix(Core.Settings.AppSettings s)
    {
        var snippets = s.Global?.Snippets;
        if (snippets == null || snippets.Count == 0) return null;

        string prefix = s.Hotstring?.Prefix ?? "";
        if (prefix.Length > 0 && snippets.Any(x => x.Trigger?.StartsWith(prefix, StringComparison.Ordinal) == true))
            return null;                                  // 当前前缀能用，不动

        var common = snippets
            .Select(x => x.Trigger?.TrimStart() is { Length: > 0 } t ? t[0] : '\0')
            .Where(c => c != '\0' && !char.IsLetterOrDigit(c))
            .GroupBy(c => c)
            .OrderByDescending(g => g.Count())
            .FirstOrDefault();

        if (common == null) return null;
        if (common.Key.ToString() == prefix) return null;

        /* 配置里 "Hotstring": null 时（手改文件 / 旧版本导出的残缺配置）
         * 这里会直接 NRE，整个"自动识别前缀"静默失败。补一个兜底实例。 */
        (s.Hotstring ??= new Core.Settings.HotstringOptions()).Prefix = common.Key.ToString();
        return common.Key;
    }

    /// <summary>
    /// 清除一个键的绑定：动作、参数、**备注**一起清。
    ///
    /// 备注（<see cref="KeyBinding.Note"/>）是"这个绑定叫什么"的说明 ——
    /// 绑定都清了还留着备注，用户看到的就是"文字没了，备注还在"。
    /// </summary>
    internal static void ClearBinding(Core.Settings.KeyBinding b)
    {
        b.Action = "doNothing";
        b.Arg = "";
        b.Note = null;
    }

    /// <summary>
    /// 清理"没有动作却还留着备注"的绑定（历史数据：旧版「清除绑定」只清动作和参数）。
    /// </summary>
    internal static int ClearStaleNotes(Core.Settings.AppSettings s)
    {
        int cleared = 0;
        try
        {
            foreach (var layer in s.Layers)
            {
                foreach (var b in layer.Keys) if (ClearOne(b)) cleared++;
                foreach (var sub in layer.EffectiveSubLayers)
                    foreach (var b in sub.Keys) if (ClearOne(b)) cleared++;
            }

            if (cleared > 0)
                CoreLog.Warn($"清理了 {cleared} 个「没有动作却还留着备注」的绑定");
        }
        catch (Exception ex) { CoreLog.Swallow(ex, "清理残留备注"); }
        return cleared;

        static bool ClearOne(Core.Settings.KeyBinding b)
        {
            if (string.IsNullOrWhiteSpace(b.Note)) return false;
            if (b.Action is not (null or "doNothing")) return false;
            if (!string.IsNullOrWhiteSpace(b.Arg)) return false;

            b.Note = null;
            return true;
        }
    }

    /// <summary>
    /// 这个绑定是不是"选了动作、但内容没填"的空壳。
    ///
    /// 这一类动作（输入文本 / 窗口绑定 / 自定义按键 / 直达网址·直达文件）有个共同点：
    /// 光选分类不填参数，按下去什么都不会发生。而编辑器在"选分类"的那一刻就把动作写进配置了，
    /// 于是重启后那个键还显示着「自定义按键」「输入文本」……用户看到的就是
    /// "我根本没设置成功，它怎么记住了"。
    /// </summary>
    internal static bool IsIncompleteAction(Core.Settings.KeyBinding b)
    {
        switch (b.Action)
        {
            case "customKey":
                return string.IsNullOrWhiteSpace(Core.Actions.CustomKeySpec.FromArg(b.Arg).Key);
            case "typeText":
            case "winBind":
            case "webPage":
            case "openFolder":
            case "openFile":
                return string.IsNullOrWhiteSpace(b.Arg);
            default:
                return false;
        }
    }

    /// <summary>启动时清理，并在真的改动过时落盘。</summary>
    private void ResetIncompleteCustomKeys()
    {
        if (ResetIncompleteCustomKeys(Settings) > 0) SettingsStore.RequestSave(Settings);
    }

    public void ReloadAll()
    {
        Settings = SettingsStore.Load();
        ResetIncompleteCustomKeys();
        /* 恢复备份 / 云端同步 / 「重新加载配置」都会走到这里 —— 这几条路径以前
         * 完全不碰 <see cref="GestureIdentity.RemoveDuplicates"/>，于是"恢复一份带
         * 重复项的旧配置"之后，重复项会陪跑一整个会话。在这里收拾，并且必须在
         * 下面刷新界面之前（各页面按此刻的列表建模）。
         * announce:false —— 结果拼进最后那条「配置已重新加载」，不弹两条。 */
        int mergedGestures = MergeDuplicateGestures("重新加载配置", announce: false);
        ThemeManager.Apply(ThemeManager.Parse(Settings.Global.Theme));
        /* 字体跟主题一样是"改一项、全软件跟着变"的全局外观，重新载入配置时
         * 必须一起刷回应用级资源，否则「重新加载配置」会把用户选的字体丢掉。 */
        FontManager.Apply(Settings.Global.UiFont, Settings.Global.UiFontMono);
        // 主题一变就作废 Qbar 的样式缓存，否则已打开的面板还留着旧配色
        _qbar?.InvalidateStyle();
        Context.Clipboard.ClipboardFeatureOn = Settings.Global.AllowClipboard;
        Context.Mouse.Speed = Settings.Global.MouseSpeed;
        /* 平滑滚动的设置是"每次滚轮现读"的，唯一需要收拾的是关掉开关这一下：
         * 手上这段还没滚完的余量得补完，否则会停在半路。 */
        Scroll.ApplySettings();
        try { HoldDrag.ApplySettings(); } catch (Exception ex) { CoreLog.Swallow(ex, "重新加载按住拖拽设置"); }
        Context.Mouse.Step = Settings.Global.MouseMoveStep;
        Engine.Suspended = false;
        /* 暂停状态要**一起**复位，三个功能一个都不能漏。
         *
         * 以前只复位 Engine：用户点过"暂停"之后再点"重新加载配置"，引擎活了，
         * 但手势/平滑滚动/按住拖拽的 Suspended 还挂在 true —— 界面上开关显示"已开启"，
         * 实际永远不工作，只有重启程序才好。这是"功能莫名全没了"的一大来源。 */
        try { Gestures.Suspended = false; } catch (Exception ex) { CoreLog.Swallow(ex, "复位手势暂停"); }
        try { Scroll.Suspended = false; } catch (Exception ex) { CoreLog.Swallow(ex, "复位滚动暂停"); }
        if (_hookHostReady)
        {
            SendHookHostCommand("SUSPEND 0");
            SendHookHostCommand(Engine.Enabled ? "ENABLED 1" : "ENABLED 0");
        }
        RebuildActions();
        ApplyStartupSetting();
        // 选区监听器在 Start() 里已启动；RebuildActions 会重建 Context，
        // 这里只需把引用补回去，否则取词会退回主动取词那条不可靠的路。
        if (_selectionWatcher != null) Context.SelectionWatcher = _selectionWatcher;

        _tray?.SetEnabled(Engine.Enabled);
        _qbar?.InvalidateStyle();
        _main?.ReloadFromSettings();
        SettingsChanged?.Invoke();
        /* 合并过就把数字说出来：这条提示是用户唯一的"我哪条手势没了"的告知渠道
         * （细节在 logs\app.log 的「[手势] 去重：删…留…」行里）。 */
        Notify(mergedGestures > 0
            ? Loc.F("配置已重新加载，已合并 {0} 条重复手势（保留使用次数最多的）", mergedGestures)
            : "配置已重新加载");
    }

}
