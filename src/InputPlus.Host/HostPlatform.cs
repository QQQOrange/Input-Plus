namespace InputPlus.Host;

/// <summary>Pixel-space point in virtual-screen coordinates.</summary>
public readonly record struct PixelPoint(int X, int Y);

/// <summary>Pixel-space rectangle with exclusive right/bottom edges.</summary>
public readonly record struct PixelRect(int Left, int Top, int Right, int Bottom)
{
    public int Width => Right - Left;

    public int Height => Bottom - Top;

    public bool Contains(PixelPoint point) =>
        point.X >= Left && point.X < Right && point.Y >= Top && point.Y < Bottom;
}

/// <summary>One display monitor: full bounds, work area and effective DPI.</summary>
public readonly record struct MonitorInfo(string DeviceName, PixelRect Bounds, PixelRect WorkArea, uint Dpi)
{
    public double Scale => Dpi / 96.0;
}

/// <summary>Read-only snapshot of a top-level window.</summary>
public readonly record struct WindowSnapshot(
    nint Handle,
    uint ProcessId,
    string ProcessName,
    string ClassName,
    string Title,
    PixelRect Bounds);

/// <summary>
/// Host-side platform boundary.  The three product libraries stay pure managed
/// code; every operating-system call the host shell needs goes through this
/// interface so the shell can be exercised with a fake on non-Windows hosts.
/// </summary>
public interface IHostPlatform
{
    bool IsSupported { get; }

    bool TryGetCursorPosition(out PixelPoint point);

    IReadOnlyList<MonitorInfo> EnumerateMonitors();

    bool TryGetForegroundWindow(out WindowSnapshot snapshot);

    bool TryGetWindow(nint handle, out WindowSnapshot snapshot);

    bool TryGetWindowRect(nint handle, out PixelRect rect);

    bool TryMoveWindow(nint handle, PixelRect rect);

    bool TrySetLayeredAlpha(nint handle, byte alpha);

    bool TryMeasureCell(nint handle, out int cellWidth, out int cellHeight);

    IReadOnlyList<string> EnumerateProcessNames();
}

/// <summary>Pure geometry helpers shared by every platform adapter.</summary>
public static class Win32Geometry
{
    public static double ToLogical(int physical, uint dpi) =>
        dpi == 0 ? physical : physical * 96.0 / dpi;

    public static int ToPhysical(double logical, uint dpi) =>
        dpi == 0 ? (int)Math.Round(logical) : (int)Math.Round(logical * dpi / 96.0);

    public static MonitorInfo? MonitorAt(IReadOnlyList<MonitorInfo> monitors, PixelPoint point)
    {
        ArgumentNullException.ThrowIfNull(monitors);
        for (int i = 0; i < monitors.Count; i++)
        {
            if (monitors[i].Bounds.Contains(point)) return monitors[i];
        }
        return null;
    }

    /// <summary>
    /// Shrinks a rectangle to the work area when it is larger and clamps its
    /// origin so the whole rectangle stays inside the work area.
    /// </summary>
    public static PixelRect ClampToWorkArea(PixelRect rect, PixelRect workArea)
    {
        int width = Math.Clamp(rect.Width, 0, Math.Max(workArea.Width, 0));
        int height = Math.Clamp(rect.Height, 0, Math.Max(workArea.Height, 0));
        int left = Math.Clamp(rect.Left, workArea.Left, workArea.Right - width);
        int top = Math.Clamp(rect.Top, workArea.Top, workArea.Bottom - height);
        return new PixelRect(left, top, left + width, top + height);
    }
}
