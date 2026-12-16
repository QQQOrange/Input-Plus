using System.Globalization;

namespace InputPlus.Gestures;

/// <summary>
/// Screen position bit mask for a trigger: the four sides combine into the
/// four corners (Top|Left and so on).  The mask values follow the published
/// configuration format: Top=1, Right=2, Bottom=4, Left=8.
/// </summary>
[Flags]
public enum TriggerPosition
{
    None = 0,
    Top = 1,
    Right = 2,
    Bottom = 4,
    Left = 8,
}

public enum TriggerKind
{
    /// <summary>Bare mouse button anywhere on the desktop.</summary>
    MouseOnly = 0,

    /// <summary>Mouse slide that starts on an edge or corner position.</summary>
    EdgeSlide = 1,

    /// <summary>Wheel scroll while hovering an edge or corner position.</summary>
    EdgeScroll = 2,

    /// <summary>Mouse button held while hovering an edge or corner position.</summary>
    EdgeMouse = 3,
}

/// <summary>
/// One of the published trigger keys.  <see cref="MouseCode"/> is -1 when the
/// trigger carries no mouse button; mouse codes number Left=1, Right=2,
/// Middle=0, Side1=3, Side2=4.
/// </summary>
public sealed record TriggerSpec(TriggerKind Kind, TriggerPosition Position, int MouseCode)
{
    public int PositionMask => (int)Position;

    public bool HasPosition => Position != TriggerPosition.None;

    public bool HasMouse => Kind is TriggerKind.MouseOnly or TriggerKind.EdgeMouse;

    public string Key => TriggerCatalog.KeyOf(this);

    public override string ToString() => Key;
}

/// <summary>
/// The complete set of 61 published trigger keys: 5 bare mouse buttons plus
/// 8 edge/corner positions times 7 variants each (slide, slide+scroll, and
/// slide with each of the 5 mouse buttons).  Position order is top, right,
/// bottom, left, then the four corners (top-right, bottom-right, top-left,
/// bottom-left); mouse order is left, right, middle, side 1, side 2.
/// </summary>
public static class TriggerCatalog
{
    public const int EdgeTop = 1;
    public const int EdgeRight = 2;
    public const int EdgeBottom = 4;
    public const int EdgeLeft = 8;

    public static IReadOnlyList<int> Positions { get; } = new[] { EdgeTop, EdgeRight, EdgeBottom, EdgeLeft, 3, 6, 9, 12 };

    public static IReadOnlyList<int> MouseCodes { get; } = new[] { 1, 2, 0, 3, 4 };

    public static IReadOnlyList<TriggerSpec> All { get; } = BuildAll();

    public static IReadOnlyList<string> Keys { get; } = All.Select(static s => s.Key).ToArray();

    private static readonly Dictionary<string, TriggerSpec> ByKey =
        All.ToDictionary(static s => s.Key, StringComparer.Ordinal);

    public static bool IsCorner(int positionMask)
    {
        uint bits = (uint)positionMask;
        if ((bits & ~15u) != 0) return false;
        int count = 0;
        while (bits != 0)
        {
            if ((bits & 1u) != 0) count++;
            bits >>= 1;
        }
        return count == 2;
    }

    public static bool IsEdge(int positionMask)
    {
        uint bits = (uint)positionMask;
        if ((bits & ~15u) != 0) return false;
        return bits is 1u or 2u or 4u or 8u;
    }

    public static bool IsKnownMouseCode(int code) => code is 0 or 1 or 2 or 3 or 4;

    public static bool IsKnownPosition(int positionMask) => Positions.Contains(positionMask);

    public static string KeyOf(TriggerSpec spec)
    {
        ArgumentNullException.ThrowIfNull(spec);
        string mask = ((int)spec.Position).ToString(CultureInfo.InvariantCulture);
        string code = spec.MouseCode.ToString(CultureInfo.InvariantCulture);
        return spec.Kind switch
        {
            TriggerKind.MouseOnly => "mouse:" + code,
            TriggerKind.EdgeSlide => "edge:" + mask,
            TriggerKind.EdgeScroll => "edge:" + mask + ":scroll",
            TriggerKind.EdgeMouse => "edge:" + mask + ":mouse:" + code,
            _ => throw new ArgumentOutOfRangeException(nameof(spec), spec.Kind, "unknown trigger kind"),
        };
    }

    public static TriggerSpec? Find(string? key)
    {
        if (string.IsNullOrWhiteSpace(key)) return null;
        return ByKey.TryGetValue(key.Trim(), out TriggerSpec? spec) ? spec : null;
    }

    public static bool TryParse(string? key, out TriggerSpec spec)
    {
        TriggerSpec? found = Find(key);
        if (found is null)
        {
            spec = null!;
            return false;
        }
        spec = found;
        return true;
    }

    /// <summary>Build the trigger for an explicit position, kind and mouse code.</summary>
    public static TriggerSpec At(int positionMask, TriggerKind kind, int mouseCode = -1)
    {
        if (kind == TriggerKind.MouseOnly)
        {
            if (positionMask != 0) throw new ArgumentException("a bare mouse trigger carries no position", nameof(positionMask));
            if (!IsKnownMouseCode(mouseCode)) throw new ArgumentOutOfRangeException(nameof(mouseCode));
            return new TriggerSpec(kind, TriggerPosition.None, mouseCode);
        }

        if (!IsKnownPosition(positionMask)) throw new ArgumentOutOfRangeException(nameof(positionMask));
        if (kind == TriggerKind.EdgeMouse)
        {
            if (!IsKnownMouseCode(mouseCode)) throw new ArgumentOutOfRangeException(nameof(mouseCode));
        }
        else if (mouseCode != -1)
        {
            throw new ArgumentException("slide and scroll triggers carry no mouse code", nameof(mouseCode));
        }
        return new TriggerSpec(kind, (TriggerPosition)positionMask, mouseCode);
    }

    /// <summary>Mouse code of a primary pointer button; -1 when not a mouse button.</summary>
    public static int MouseCodeOf(PointerButton button) => button switch
    {
        PointerButton.Left => 1,
        PointerButton.Right => 2,
        PointerButton.Middle => 0,
        _ => -1,
    };

    public static int PositionMask(ScreenCorner corner) => corner switch
    {
        ScreenCorner.TopLeft => EdgeTop | EdgeLeft,
        ScreenCorner.TopRight => EdgeTop | EdgeRight,
        ScreenCorner.BottomLeft => EdgeBottom | EdgeLeft,
        ScreenCorner.BottomRight => EdgeBottom | EdgeRight,
        _ => 0,
    };

    public static int PositionMask(ScreenEdge edge) => edge switch
    {
        ScreenEdge.Top => EdgeTop,
        ScreenEdge.Right => EdgeRight,
        ScreenEdge.Bottom => EdgeBottom,
        ScreenEdge.Left => EdgeLeft,
        _ => 0,
    };

    public static string PositionName(int positionMask) => positionMask switch
    {
        EdgeTop => "屏幕上边缘",
        EdgeRight => "屏幕右边缘",
        EdgeBottom => "屏幕底边缘",
        EdgeLeft => "屏幕左边缘",
        9 => "屏幕左上角",
        3 => "屏幕右上角",
        6 => "屏幕右下角",
        12 => "屏幕左下角",
        _ => "",
    };

    public static string MouseName(int code) => code switch
    {
        1 => "鼠标左键",
        2 => "鼠标右键",
        0 => "鼠标中键",
        3 => "鼠标侧键1",
        4 => "鼠标侧键2",
        _ => "",
    };

    /// <summary>Display label for a trigger key; unknown keys are returned verbatim.</summary>
    public static string Label(string? key)
    {
        if (!TryParse(key, out TriggerSpec spec)) return key ?? "";
        if (spec.Kind == TriggerKind.MouseOnly) return MouseName(spec.MouseCode);
        string where = PositionName(spec.PositionMask);
        string what = spec.Kind switch
        {
            TriggerKind.EdgeSlide => "鼠标滑动",
            TriggerKind.EdgeScroll => "滚轮",
            _ => MouseName(spec.MouseCode),
        };
        if (what.Length == 0) return where;
        return where.Length == 0 ? what : where + " · " + what;
    }

    private static List<TriggerSpec> BuildAll()
    {
        var list = new List<TriggerSpec>(61);
        foreach (int code in MouseCodes)
        {
            list.Add(new TriggerSpec(TriggerKind.MouseOnly, TriggerPosition.None, code));
        }
        foreach (int position in Positions)
        {
            var mask = (TriggerPosition)position;
            list.Add(new TriggerSpec(TriggerKind.EdgeSlide, mask, -1));
            list.Add(new TriggerSpec(TriggerKind.EdgeScroll, mask, -1));
            foreach (int code in MouseCodes)
            {
                list.Add(new TriggerSpec(TriggerKind.EdgeMouse, mask, code));
            }
        }
        return list;
    }
}
