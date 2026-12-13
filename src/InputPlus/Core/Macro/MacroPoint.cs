using System.Globalization;
using InputPlus.Core.Interop;
using InputPlus.Core.Localization;
using InputPlus.Core.Settings;

namespace InputPlus.Core.Macro;

/// <summary>
/// 虚拟桌面几何：原点 + 尺寸，单位是屏幕像素。
///
/// 为什么不是"主屏尺寸"：多显示器时主屏只有左上那一块，
/// 副屏在主屏左边时原点 X 是**负数**。任何把它当成 (0,0,W,H) 的算法
/// 都会把副屏上的点落回主屏（这正是 <see cref="MacroPoint.ToAbsolute"/>
/// 必须用 SM_XVIRTUALSCREEN 那四个值的原因）。
/// </summary>
public readonly record struct ScreenGeometry(int X, int Y, int W, int H)
{
    /// <summary>宽高都 ≥ 2 才算能用 —— 归一化要除以 (W-1)，1 会除零。</summary>
    public bool IsValid => W >= 2 && H >= 2;
}

/// <summary>
/// 鼠标位置的坐标换算与动作定义（纯函数，无副作用，自检直接调）。
///
/// <para><b>为什么存屏幕绝对坐标</b></para>
///
/// 记点时用户看到的是"屏幕上那个十字"；窗口会移动、会被重建、会被换成新实例，
/// 存"相对于某个窗口的偏移"必须在播放时重新找回那个窗口 —— 找不回就整步失效，
/// 而用户说的"这个位置"本来指的就是屏幕位置。所以：
///   · <see cref="MacroStep.X"/> / <see cref="MacroStep.Y"/> 是记录那一刻的屏幕坐标；
///   · <see cref="MacroStep.ScreenX"/> … <see cref="MacroStep.ScreenH"/> 是那一刻的
///     虚拟桌面几何，只用于**后来换了分辨率 / 插拔了副屏**时把老点按比例搬过去。
///
/// <para><b>为什么换算要钳到 0..65535</b></para>
///
/// SendInput 的 ABSOLUTE 坐标是 16 位定点数，0 = 桌面最左/最上，65535 = 最右/最下。
/// 记录后用户把分辨率改小、点又落在老坐标的右下角时，按比例换算可能算出 65536 以上，
/// 不钳的话 SendInput 会把它当成**溢出**（有的驱动表现为光标飞到屏幕角落），
/// 钳住至少落在边缘 —— 行为可预期，日志里也能看出是被钳过。
/// </summary>
public static class MacroPoint
{
    /* ---- 动作 id ----
     * 与 MacroStep.PointAction 一一对应。存字符串的理由同 MacroStep.Source：
     * 老配置里没有这个字段时反序列化出来是空串，天然等于"没配"。 */

    public const string ActionLeft = "left";
    public const string ActionRight = "right";
    public const string ActionMiddle = "middle";
    public const string ActionDouble = "double";

    /// <summary>步骤类型：按一下 / 只移过去。</summary>
    public const string KindClick = "pointClick";
    public const string KindMove = "pointMove";

    /// <summary>界面上可选的动作（顺序就是下拉框顺序）。</summary>
    public static readonly string[] Actions = { ActionLeft, ActionRight, ActionMiddle, ActionDouble };

    /// <summary>一次点击里"按下 → 抬起"之间留多久（毫秒）。</summary>
    ///
    /// 与 <c>InputSender.TapMouseWithHold</c> 的默认值一致：真实的鼠标点击从按下到抬起
    /// 通常 40~150ms，同一批 SendInput 里发完的点击会被 Explorer 桌面 / Chromium
    /// 当成合成事件、跳过默认动作（右键不弹菜单就是这么来的）。
    public const int ClickHoldMs = 40;

    /// <summary>双击的两次点击之间留多久（毫秒）。系统默认双击间隔是 500ms，这里取一半出头一点。</summary>
    public const int DoubleGapMs = 80;

    /// <summary>读当前虚拟桌面几何。取不到时返回一个 <see cref="ScreenGeometry.IsValid"/> 为 false 的值。</summary>
    public static ScreenGeometry Current()
    {
        try
        {
            return new ScreenGeometry(
                NativeMethods.GetSystemMetrics(76),   // SM_XVIRTUALSCREEN
                NativeMethods.GetSystemMetrics(77),   // SM_YVIRTUALSCREEN
                NativeMethods.GetSystemMetrics(78),   // SM_CXVIRTUALSCREEN
                NativeMethods.GetSystemMetrics(79));  // SM_CYVIRTUALSCREEN
        }
        catch (Exception ex)
        {
            CoreLog.Swallow(ex, "读虚拟桌面几何");
            return default;
        }
    }

    /// <summary>
    /// 屏幕坐标 → SendInput 的绝对坐标（0..65535）。
    ///
    /// 分母是 <c>W - 1</c>：65535 对应"最后一个像素"。用 W 会把右下角一列/一行
    /// 映射到 65535 之外，缩到边缘时表现为"点总是差一个像素"。
    /// 几何无效时返回 (-1,-1)，调用方据此判定"这次别带坐标"。
    /// </summary>
    public static (int Dx, int Dy) ToAbsolute(int screenX, int screenY, ScreenGeometry g)
    {
        if (!g.IsValid) return (-1, -1);

        /* 用 double 再取整，不用整数除法：整数除法会把整块副屏压到同一个值上
         * （例如 65535/3840 = 17，相邻两个像素算出来一模一样），
         * 表现是"副屏上点哪里都差几个像素"。 */
        double dx = (screenX - g.X) * 65535.0 / (g.W - 1);
        double dy = (screenY - g.Y) * 65535.0 / (g.H - 1);

        return (Clamp65535(dx), Clamp65535(dy));
    }

    private static int Clamp65535(double v)
    {
        if (double.IsNaN(v)) return 0;
        if (v <= 0) return 0;
        if (v >= 65535) return 65535;
        return (int)Math.Round(v);
    }

    /// <summary>
    /// 把"记录时的点"搬到"现在的桌面"上。
    ///
    /// 三种情况：
    ///   · 几何相同（绝大多数情况）→ **原样返回**，不做任何浮点运算，绝不引入 1px 漂移；
    ///   · 记录时没存几何（老配置 / 存的时候取不到）→ 原样返回，宁可偏也不瞎缩放；
    ///   · 几何变了 → 按归一化位置等比搬过去（换了分辨率、插了副屏、拔了副屏都走这条）。
    ///
    /// 归一化而不是简单乘比例：副屏插在主屏左边时，桌面原点从 0 变成 -1920，
    /// 只乘比例会把所有点整体右移一屏。
    /// </summary>
    public static (int X, int Y) Remap(int screenX, int screenY, ScreenGeometry from, ScreenGeometry to)
    {
        if (!from.IsValid || !to.IsValid) return (screenX, screenY);
        if (from == to) return (screenX, screenY);

        double u = (screenX - from.X) / (double)(from.W - 1);
        double v = (screenY - from.Y) / (double)(from.H - 1);

        /* 钳到 0..1：分辨率变小后老点可能落在新桌面之外，
         * 钳住至少还落在边缘（能点到一个"差不多对"的地方），
         * 不钳则会算出桌面外的坐标，SendInput 那边同样只能靠钳位兜底。 */
        u = Math.Clamp(u, 0.0, 1.0);
        v = Math.Clamp(v, 0.0, 1.0);

        return (to.X + (int)Math.Round(u * (to.W - 1)),
                to.Y + (int)Math.Round(v * (to.H - 1)));
    }

    /// <summary>按"记录时的几何"算出这一步实际要落到的屏幕坐标（播放与界面预览共用）。</summary>
    public static (int X, int Y) Resolve(MacroStep step, ScreenGeometry now)
        => Remap(step.X, step.Y,
                 new ScreenGeometry(step.ScreenX, step.ScreenY, step.ScreenW, step.ScreenH),
                 now);

    /// <summary>把一个屏幕点写进步骤（含记录时的几何）。供记点窗口 / 自检使用。</summary>
    public static void Record(MacroStep step, int screenX, int screenY, ScreenGeometry g)
    {
        step.X = screenX;
        step.Y = screenY;
        step.ScreenX = g.X;
        step.ScreenY = g.Y;
        step.ScreenW = g.W;
        step.ScreenH = g.H;
    }

    /* ---- 手填坐标 ----
     *
     * 取点窗口解决"找得到那个点"，手填解决"我知道那个点的数字"（例如从别的工具、
     * 从设计稿、从日志里抄一个坐标）。两者写的是同一组字段，所以手填也必须走
     * <see cref="Record"/> —— 只改 X/Y 却留着旧的记录几何，播放时会拿**旧分辨率**
     * 去换算，用户填的数字就会在那台机器上被"等比搬走"。
     */

    /// <summary>手填允许的范围：远大于任何真实桌面，只用来挡住把字段敲成天文数字。</summary>
    public const int MinManualCoordinate = -1_000_000;
    public const int MaxManualCoordinate = 1_000_000;

    /// <summary>
    /// 解析一格手填坐标。空串 / 只有正负号 / 带小数点一律算没填（返回 false），
    /// 调用方据此保留旧值 —— 用户敲了一半时不该让点先跳到 (新X, 旧Y)。
    /// </summary>
    public static bool TryParseManual(string? text, out int value)
    {
        value = 0;
        if (text == null) return false;

        /* 不用 int.TryParse(text, out ...) 的宽松重载：那个会接受千位分隔符和
         * 全角数字（"1,234"、"１２３"），填进去看着对、实际位置全错。 */
        string t = text.Trim();
        if (t.Length == 0) return false;
        if (!int.TryParse(t, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out int v))
            return false;

        value = Math.Clamp(v, MinManualCoordinate, MaxManualCoordinate);
        return true;
    }

    /// <summary>
    /// 把编辑框里两格文字应用到步骤上。
    ///
    /// 返回 true = 两格都解析成功（步骤已按需写入）；false = 有一格不合法，步骤一个字没动。
    /// 无论哪种，调用方都要重新回填控件，把 "007" / " 12 " 这类写法归一成数字。
    ///
    /// <para><b>值没变就什么都不写</b></para>
    ///
    /// 编完坐标点开另一步时，两个框会失焦触发一次提交 —— 那次提交如果照写不误，
    /// 会把这一步**原本的记录几何**换成当前桌面。换了分辨率之后，老点正是靠那个
    /// 几何按比例搬位置的；被换成当前几何，等于把"按比例搬"改成"照原数字落"，
    /// 点就偏了。所以坐标没变时绝不调用 <see cref="Record"/>。
    /// </summary>
    public static bool ApplyManual(MacroStep step, string? xText, string? yText, ScreenGeometry now)
    {
        if (!TryParseManual(xText, out int x)) return false;
        if (!TryParseManual(yText, out int y)) return false;
        if (x == step.X && y == step.Y) return true;

        Record(step, x, y, now);
        return true;
    }

    /// <summary>动作 id → 要按的鼠标键（虚拟键码）。双击用左键，按两下由播放器负责。</summary>
    public static int MouseVkOf(string? action) => action switch
    {
        ActionRight => 0x02,
        ActionMiddle => 0x04,
        /* 空串 / 认不出来的值一律当左键：老配置里没有 PointAction 字段时
         * 用户要的显然就是"点一下"，报错停下反而更糟。 */
        _ => 0x01,
    };

    /// <summary>动作 id 是否合法（界面下拉与配置校验共用）。</summary>
    public static bool IsKnownAction(string? action)
        => Array.IndexOf(Actions, action ?? "") >= 0;

    /// <summary>动作 id → 界面文字（下拉框与列表共用同一份，免得两处叫法不一致）。</summary>
    public static string ActionLabel(string? action) => action switch
    {
        ActionRight => Loc.T("右键单击"),
        ActionMiddle => Loc.T("中键单击"),
        ActionDouble => Loc.T("双击"),
        _ => Loc.T("左键单击"),
    };

    /// <summary>
    /// 一步鼠标位置在列表里怎么显示（例如「左键单击 (1234, 566) — 登录按钮」）。
    ///
    /// 备注放在最后而不是只显示备注：备注是用户自己起的名字，可能重复、可能为空，
    /// 坐标才是这一步真正的身份 —— 出问题时用户要对着它去比对屏幕。
    /// </summary>
    public static string Describe(MacroStep step)
    {
        string what = step.Kind == KindMove
            ? Loc.F("移动到 ({0}, {1})", step.X, step.Y)
            : Loc.F("{0} ({1}, {2})", ActionLabel(step.PointAction), step.X, step.Y);

        return string.IsNullOrWhiteSpace(step.PointNote)
            ? what
            : Loc.F("{0} — {1}", what, step.PointNote.Trim());
    }
}
