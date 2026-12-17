using System.Text.Json;
using System.Text.RegularExpressions;
using InputPlus.Core.Input;
using InputPlus.HoldDrag;
using Loc = InputPlus.Core.Localization.Loc;

namespace InputPlus.Core.HoldDrag;

/// <summary>按住拖拽可绑的鼠标动作（沿用旧配置里的英文 id，不改名）。</summary>
internal enum HoldDragAction
{
    Nothing = 0,
    Move,
    Resize,
    Close,
    Minimize,
    Lower,
    AlwaysOnTop,
    Center,
}

/// <summary>动作 id 文本 &lt;-&gt; 枚举、界面上的名字。</summary>
internal static class HoldDragActions
{
    public const string Nothing = "Nothing";
    public const string Move = "Move";
    public const string Resize = "Resize";
    public const string Close = "Close";
    public const string Minimize = "Minimize";
    public const string Lower = "Lower";
    public const string AlwaysOnTop = "AlwaysOnTop";
    public const string Center = "Center";

    public static readonly string[] All =
    {
        Move, Resize, Close, Minimize, Lower, AlwaysOnTop, Center, Nothing,
    };

    /// <summary>把配置里的动作 id 规整成字号表里的一个（认不出来的一律 Nothing）。</summary>
    public static string Normalize(string? id)
    {
        if (string.IsNullOrWhiteSpace(id)) return Nothing;
        string trimmed = id.Trim();
        foreach (string known in All)
        {
            if (string.Equals(known, trimmed, StringComparison.OrdinalIgnoreCase)) return known;
        }
        return Nothing;
    }

    public static HoldDragAction ToAction(string? id) => Normalize(id) switch
    {
        Move => HoldDragAction.Move,
        Resize => HoldDragAction.Resize,
        Close => HoldDragAction.Close,
        Minimize => HoldDragAction.Minimize,
        Lower => HoldDragAction.Lower,
        AlwaysOnTop => HoldDragAction.AlwaysOnTop,
        Center => HoldDragAction.Center,
        _ => HoldDragAction.Nothing,
    };

    public static string DisplayName(string id) => Normalize(id) switch
    {
        Move => Loc.T("移动窗口"),
        Resize => Loc.T("改窗口大小"),
        Close => Loc.T("关闭窗口"),
        Minimize => Loc.T("最小化"),
        Lower => Loc.T("放到最下层"),
        AlwaysOnTop => Loc.T("置顶 / 取消置顶"),
        Center => Loc.T("居中"),
        _ => Loc.T("什么都不做"),
    };
}

/// <summary>
/// 按住拖拽的持久化文档：<see cref="Core.Settings.AppSettings.HoldDragJson"/> 里那份 JSON 的内存形态。
///
/// 属性名就是新配置键（自有命名）；旧版 JSON 的旧键拼写集中在
/// <c>Compat/LegacyConfig/DragSettings.LegacyKeys.cs</c> 的 set-only 兼容属性里（读旧写新）。
/// 属性默认值取的是**新引擎的出厂值**
/// （长按 150 ms、吸附 14 px、留缝 10 px、缩放每格 5%），老用户盘上那份 JSON 里显式写着
/// 旧值（200 / 20 / 0 / ZoomFrac 16），所以升级后手感不漂；新装用户没存过 JSON，直接吃新出厂值。
/// </summary>
internal sealed partial class DragSettings
{
    public const string NoDevice = "none";
    public const int DefaultCenterFraction = 24;
    public const int SnapGapMin = -128;
    public const int SnapGapMax = 127;
    public const int RefreshRateMaxMs = 255;
    public const string LegacyDefaultWindowBlacklist =
        "*|MultitaskingViewFrame,Volume Control|Windows.UI.Core.CoreWindow,*|TaskSwitcherWnd,*|TaskSwitcherOverlayWnd,|#32770";
    public const string LegacyDefaultSnapList =
        "*|BaseWindow_RootWnd,*|SkinWnd,*|ChatSkinWnd,*|SpotifyMainWindow,*|USurface_33202";

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = false,
        PropertyNameCaseInsensitive = true,
        AllowTrailingCommas = true,
        ReadCommentHandling = JsonCommentHandling.Skip,
    };

    // ---- 触发与设备 ----
    public string TriggerChord { get; set; } = HoldDragKeyText.DefaultTrigger;
    public bool ConsumeTrigger { get; set; }
    public int HoldDelayMs { get; set; } = 150;
    public string DeviceScope { get; set; } = "";
    public string LeftButtonAction { get; set; } = HoldDragActions.Move;
    public string MiddleButtonAction { get; set; } = HoldDragActions.Resize;
    public string RightButtonAction { get; set; } = HoldDragActions.Resize;
    public string Side1Action { get; set; } = HoldDragActions.Nothing;
    public string Side2Action { get; set; } = HoldDragActions.Nothing;

    // ---- 吸附 ----
    public bool SnapEnabled { get; set; } = true;
    public int SnapMode { get; set; } = 3;
    public int SnapEdgePx { get; set; } = 14;
    public int SnapGapPx { get; set; } = 10;
    public string ExcludedProcesses { get; set; } = "";
    public string ExcludedWindows { get; set; } = LegacyDefaultWindowBlacklist;
    public string CaptionlessWindows { get; set; } = LegacyDefaultSnapList;

    // ---- 拖动观感 / 节流 ----
    public int MoveOpacity { get; set; } = 255;
    public int MovePixelsPerTick { get; set; } = 2;
    // 仅读写保留，不参与投影（投影取 ZoomDivisor）。
    public int ResizePixelsPerTick { get; set; } = 5;
    public bool WheelResizes { get; set; } = true;
    public int ZoomDivisor { get; set; } = 20;
    public int FastZoomDivisor { get; set; } = 64;
    public int FrameIntervalMs { get; set; }
    public int DragStartThreshold { get; set; } = 1;
    public int DragOutPx { get; set; } = 20;
    public int ResizeTimerMode { get; set; }
    public int RestoreMaximizeMode { get; set; } = 1;
    public bool AutoFocusOnDrag { get; set; }
    public bool AsyncWindowMove { get; set; }
    public bool SnapRebound { get; set; } = true;
    public int DefaultsRevision { get; set; } = 2;

    // ---- 几何 ----
    public int CenterBandPct { get; set; } = DefaultCenterFraction;
    public int SideBandScale { get; set; } = 255;
    public int CenterResizeMode { get; set; } = 1;
    public bool DualAxisResize { get; set; } = true;
    public int AxisAdoptPx { get; set; } = 60;

    public static DragSettings Parse(string? json)
    {
        DragSettings doc = new();
        if (!string.IsNullOrWhiteSpace(json))
        {
            try
            {
                doc = JsonSerializer.Deserialize<DragSettings>(json!, JsonOptions) ?? new DragSettings();
            }
            catch (JsonException)
            {
                doc = new DragSettings();
            }
            catch (NotSupportedException)
            {
                doc = new DragSettings();
            }
        }
        doc.Normalize();
        return doc;
    }

    public string Serialize() => JsonSerializer.Serialize(this, JsonOptions);

    public DragSettings Clone() => Parse(Serialize());

    /// <summary>把每项夹回旧版本认可的区间（配置文件是可以手改的，越界值不许流进引擎）。</summary>
    public void Normalize()
    {
        if (string.IsNullOrWhiteSpace(TriggerChord)) TriggerChord = HoldDragKeyText.DefaultTrigger;
        else TriggerChord = TriggerChord.Trim();

        HoldDelayMs = Math.Clamp(HoldDelayMs, 0, 2000);
        DeviceScope = HoldDragDeviceScope.Join(HoldDragDeviceScope.Split(DeviceScope));
        LeftButtonAction = HoldDragActions.Normalize(LeftButtonAction);
        MiddleButtonAction = HoldDragActions.Normalize(MiddleButtonAction);
        RightButtonAction = HoldDragActions.Normalize(RightButtonAction);
        Side1Action = HoldDragActions.Normalize(Side1Action);
        Side2Action = HoldDragActions.Normalize(Side2Action);

        SnapMode = Math.Clamp(SnapMode, 0, 3);
        SnapEdgePx = Math.Clamp(SnapEdgePx, 0, 200);
        SnapGapPx = Math.Clamp(SnapGapPx, SnapGapMin, SnapGapMax);
        MoveOpacity = Math.Clamp(MoveOpacity, 0, 255);
        MovePixelsPerTick = Math.Clamp(MovePixelsPerTick <= 0 ? 1 : MovePixelsPerTick, 1, 8);
        ResizePixelsPerTick = Math.Clamp(ResizePixelsPerTick <= 0 ? 1 : ResizePixelsPerTick, 1, 8);
        FrameIntervalMs = Math.Clamp(FrameIntervalMs, 0, RefreshRateMaxMs);
        ZoomDivisor = Math.Clamp(ZoomDivisor, 2, 255);
        FastZoomDivisor = Math.Clamp(FastZoomDivisor, 2, 255);
        DragStartThreshold = Math.Clamp(DragStartThreshold, 0, 3);
        DragOutPx = Math.Clamp(DragOutPx, 0, 200);
        ResizeTimerMode = ResizeTimerMode is 0 or 1 or 3 ? ResizeTimerMode : 0;
        RestoreMaximizeMode = Math.Clamp(RestoreMaximizeMode, 0, 2);

        CenterBandPct = Math.Clamp(CenterBandPct, 0, 100);
        SideBandScale = Math.Clamp(SideBandScale, 0, 255);
        CenterResizeMode = Math.Clamp(CenterResizeMode, 0, 3);
        AxisAdoptPx = Math.Clamp(AxisAdoptPx, 0, 400);

        ExcludedProcesses ??= "";
        ExcludedWindows ??= "";
        CaptionlessWindows ??= "";
        DeviceScope ??= "";
    }

    /// <summary>某个鼠标键（虚拟键码）被配成了哪个动作。</summary>
    public string ActionFor(int vk) => vk switch
    {
        0x01 => LeftButtonAction,
        0x02 => RightButtonAction,
        0x04 => MiddleButtonAction,
        0x05 => Side1Action,
        0x06 => Side2Action,
        _ => HoldDragActions.Nothing,
    };
}

/// <summary>「只认这几台键盘」的名单语法（<c>;</c> 分隔、忽略大小写、<c>none</c> = 一台都不认）。</summary>
internal static class HoldDragDeviceScope
{
    public static string[] Split(string? configured)
    {
        if (string.IsNullOrWhiteSpace(configured)) return Array.Empty<string>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var list = new List<string>();
        foreach (string part in configured.Split(';'))
        {
            string item = part.Trim();
            if (item.Length == 0) continue;
            if (seen.Add(item)) list.Add(item);
        }
        return list.ToArray();
    }

    public static string Join(IEnumerable<string>? keys)
    {
        if (keys == null) return "";
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var list = new List<string>();
        foreach (string raw in keys)
        {
            string item = raw.Trim();
            if (item.Length == 0) continue;
            if (seen.Add(item)) list.Add(item);
        }
        return string.Join(";", list);
    }

    public static bool IsNone(string? configured) =>
        string.Equals((configured ?? "").Trim(), DragSettings.NoDevice, StringComparison.OrdinalIgnoreCase);

    public static bool IsAll(string? configured) => !IsNone(configured) && Split(configured).Length == 0;

    /// <summary>这台设备（主题 id 或空）在不在名单里。</summary>
    public static bool Allows(string? configured, string? deviceId)
    {
        if (IsNone(configured)) return false;
        string[] keys = Split(configured);
        if (keys.Length == 0) return true;
        if (string.IsNullOrEmpty(deviceId)) return true;
        foreach (string key in keys)
        {
            if (string.Equals(key, deviceId, StringComparison.OrdinalIgnoreCase)) return true;
        }
        return false;
    }

    public static string Label(string? configured)
    {
        if (IsNone(configured)) return Loc.T("未勾选任何键盘");
        string[] keys = Split(configured);
        return keys.Length == 0 ? Loc.T("所有键盘") : string.Join("；", keys);
    }

    /// <summary>
    /// 名称表里打勾 / 取消一个设备之后的新名单。空 id 代表最上面那行「所有键盘」：
    /// 勾上 = 清空名单（谁按都算），取消 = <c>none</c>（一台都不认）。
    /// </summary>
    public static string Toggle(string? configured, string id, bool on, IReadOnlyList<string> present)
    {
        if (id.Length == 0)
        {
            return on ? "" : DragSettings.NoDevice;
        }
        if (IsNone(configured))
        {
            return on ? id : DragSettings.NoDevice;
        }
        var keys = new List<string>(Split(configured));
        bool isAll = keys.Count == 0;
        if (isAll)
        {
            if (on) return "";
            keys.AddRange(present.Where(p => !string.Equals(p, id, StringComparison.OrdinalIgnoreCase)));
        }
        else if (on)
        {
            if (!keys.Exists(k => string.Equals(k, id, StringComparison.OrdinalIgnoreCase))) keys.Add(id);
        }
        else
        {
            keys.RemoveAll(k => string.Equals(k, id, StringComparison.OrdinalIgnoreCase));
        }
        return keys.Count == 0 ? DragSettings.NoDevice : Join(keys);
    }
}

/// <summary>旧黑名单文本里的通配（只有 <c>*</c> 和 <c>?</c>）。</summary>
internal static class HoldDragGlob
{
    public static bool IsMatch(string? pattern, string? value)
    {
        string p = (pattern ?? "").Trim();
        if (p.Length == 0 || p == "*") return true;
        string v = value ?? "";
        if (p.IndexOf('*') < 0 && p.IndexOf('?') < 0)
        {
            return string.Equals(p, v, StringComparison.OrdinalIgnoreCase);
        }
        string regex = "^" + Regex.Escape(p).Replace("\\*", ".*").Replace("\\?", ".") + "$";
        return Regex.IsMatch(v, regex, RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    }

    public static IEnumerable<string> Rows(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) yield break;
        foreach (string raw in text.Split('\n', '\r', ',', ';'))
        {
            string row = raw.Trim();
            if (row.Length > 0) yield return row;
        }
    }
}

/// <summary>一次投影的结果：引擎用的两份 tuning + 黑名单，加上宿主自己要用的那几项。</summary>
internal sealed class HoldDragEffective
{
    public required DragSettings Document { get; init; }
    public required DragTuning Tuning { get; init; }
    public required SnapTuning Snap { get; init; }
    public required Blacklist Blacklist { get; init; }
    public required int TriggerVk { get; init; }
    public required bool TriggerIsMouse { get; init; }
    public required List<string> CaptionlessSnapClasses { get; init; }
}

/// <summary>
/// 把 <see cref="DragSettings"/> 投影成引擎要的 <see cref="DragTuning"/> / <see cref="SnapTuning"/> /
/// <see cref="Blacklist"/>。这里是**唯一**知道"旧字段某个值在新引擎里是什么意思"的地方，
/// 每条非恒等映射都在注释里写明所以然。
/// </summary>
internal static class HoldDragConfigProjection
{
    /// <summary>
    /// 旧值 → 新值的 ResizeCenter 映射。新引擎四档语义与旧版逐一对应，所以是恒等映射：
    /// 0 固定改右下 / 1 四向扩张 / 2 抓正中转移动 / 3 按最近一条边单轴；未知值归四向扩张。
    /// </summary>
    public static int MapResizeCenter(int legacy) => legacy switch
    {
        0 => 0,
        1 => 1,
        2 => 2,
        3 => 3,
        _ => 1,
    };

    /// <summary>缩放分母（<c>ZoomDivisor</c>，16 = 每格 6.25%）→ 每格缩放百分比（1..32）。</summary>
    public static int MapResizeRate(int zoomDivisor)
    {
        int divisor = Math.Max(2, zoomDivisor);
        return Math.Clamp((int)Math.Round(100.0 / divisor, MidpointRounding.AwayFromZero), 1, 32);
    }

    public static HoldDragEffective Project(string? holdDragJson)
    {
        DragSettings doc = DragSettings.Parse(holdDragJson);

        DragTuning tuning = new DragTuning
        {
            CenterFraction = doc.CenterBandPct,
            SidesFraction = doc.SideBandScale,
            MoveTrans = doc.MoveOpacity,
            MoveRate = doc.MovePixelsPerTick,
            ResizeRate = MapResizeRate(doc.ZoomDivisor),
            ResizeFineRate = MapResizeRate(doc.FastZoomDivisor),
            ResizeCenter = MapResizeCenter(doc.CenterResizeMode),
            ResizeBothAxes = doc.DualAxisResize,
            ResizeAxesThreshold = doc.AxisAdoptPx,
            HoldDelayMs = Math.Clamp(doc.HoldDelayMs, 0, 2000),
            AutoRemaximize = doc.RestoreMaximizeMode,
            AutoFocus = doc.AutoFocusOnDrag,
            RefreshDelayMs = doc.FrameIntervalMs,
        }.Normalize();

        // 吸附档位：0 = 关；1 = 只贴屏幕边；2 = 再加别的窗口外侧/对齐；3 = 再加窗口内侧。
        // AeroSnap（贴边分屏族）在界面里并进了「吸附」总闸：它关掉时既没磁吸也没贴边分屏；
        // AutoSnap=0 只关磁吸，贴边分屏仍按 AeroSnap/总闸走。
        bool snapToNeighbors = doc.SnapMode >= 2;
        bool snapInside = doc.SnapMode >= 3;
        bool snapToWorkArea = doc.SnapEnabled && doc.SnapMode >= 1;
        SnapTuning snap = new SnapTuning
        {
            EdgeThresholdPx = doc.SnapEdgePx,
            GapPx = Math.Max(0, doc.SnapGapPx),
            SnapToWorkArea = snapToWorkArea,
            SnapToNeighbors = snapToNeighbors,
            SnapInside = snapInside,
            AeroZones = doc.SnapEnabled,
        }.Normalize();

        var captionless = new List<string>();
        foreach (string row in HoldDragGlob.Rows(doc.CaptionlessWindows))
        {
            int bar = row.IndexOf('|');
            string right = bar >= 0 ? row[(bar + 1)..].Trim() : row;
            if (right.Length > 0) captionless.Add(right);
        }

        int triggerVk = ResolveTrigger(doc.TriggerChord, out bool triggerIsMouse);

        return new HoldDragEffective
        {
            Document = doc,
            Tuning = tuning,
            Snap = snap,
            Blacklist = BuildBlacklist(doc),
            TriggerVk = triggerVk,
            TriggerIsMouse = triggerIsMouse,
            CaptionlessSnapClasses = captionless,
        };
    }

    private static int ResolveTrigger(string triggerKey, out bool isMouse)
    {
        isMouse = false;
        if (string.IsNullOrWhiteSpace(triggerKey)) return 0x0D;
        string id = triggerKey.Trim();
        if (id.StartsWith("M:", StringComparison.OrdinalIgnoreCase)) isMouse = true;
        return KeyName.TryParseLegacy(id, out int vk) ? vk : 0x0D;
    }

    /// <summary>
    /// 旧的两份文本名单（进程名 / "左边|窗口类"）+ 新引擎黑名单并成一份规则表。
    ///
    /// 窗口例外的旧语义（基线 <c>AppRules.MatchesWindows</c>）：左边对**进程名、去掉 .exe
    /// 的进程名或窗口标题**三者 OR，右边对窗口类名，**两边同时命中**才拦；左右任意一侧
    /// 为空或 <c>*</c> 都是"任意"。所以这里必须投影成 <see cref="BlacklistRule"/> 的
    /// 复合规则（<c>ClassPattern</c> 非 null），不能把 `左|右` 拆成两条独立规则 ——
    /// 那样默认名册里的 `Volume Control|Windows.UI.Core.CoreWindow` 会变成
    /// "拦一切 UWP 类窗口"。
    ///
    /// 默认窗口名册沿用旧版那串（<see cref="DragSettings.LegacyDefaultWindowBlacklist"/>），
    /// 不换成新库自带的那 6 条 —— 用户升级后默认被排除的窗口必须一模一样。
    /// </summary>
    private static Blacklist BuildBlacklist(DragSettings doc)
    {
        var rules = new List<BlacklistRule>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        void AddSimple(string pattern, string reason)
        {
            string p = pattern.Trim();
            if (p.Length == 0) return;
            // `*` 是"任意窗口"，照旧生效，不能整行丢掉。
            if (seen.Add("s:" + p)) rules.Add(new BlacklistRule(p, BlockedActions.Both, reason));
        }

        void AddWindow(string left, string right, string reason)
        {
            string l = left.Trim();
            string r = right.Trim();
            // 左边空 / * = 任何进程或标题；右边空 / * = 任何窗口类。两侧都空就是"任意窗口全拦"
            // （旧实现里写 `*` 或 `|` 就是这个意思），同样不能丢。
            if (seen.Add("c:" + l + "|" + r))
            {
                rules.Add(new BlacklistRule(l, BlockedActions.Both, reason, r));
            }
        }

        foreach (string row in HoldDragGlob.Rows(doc.ExcludedProcesses))
        {
            AddSimple(row, "程序例外");
            // 平台报的进程名没有 .exe，而旧名单里用户习惯写 game*.exe —— 两种写法都收。
            if (row.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
            {
                AddSimple(row[..^4], "程序例外");
            }
        }

        foreach (string row in HoldDragGlob.Rows(doc.ExcludedWindows))
        {
            int bar = row.IndexOf('|');
            if (bar < 0)
            {
                // 没有 `|` 的旧条目只按左段（进程 / 去 .exe / 标题）匹配，类名一侧为"任意"。
                AddWindow(row, "", "窗口例外");
                continue;
            }
            AddWindow(row[..bar], row[(bar + 1)..], "窗口例外");
        }

        return new Blacklist(rules);
    }
}
