using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;

namespace InputPlus.Host;

/// <summary>
/// Windows implementation of <see cref="IHostPlatform"/>: cursor position,
/// monitor enumeration with per-monitor DPI, foreground/window inspection,
/// window geometry writes, layered-window alpha writes, text-cell measurement
/// and process-name enumeration.  Every call is defensive: an unsupported OS,
/// an invalid handle or a failing Win32 call yields <c>false</c> or an empty
/// list instead of throwing, so the host shell can degrade gracefully.
/// </summary>
public sealed class Win32HostPlatform : IHostPlatform
{
    private const int GwlExStyle = -20;
    private const int WsExLayered = 0x00080000;
    private const uint LwaAlpha = 0x2;
    private const uint SwpNoZOrder = 0x0004;
    private const uint SwpNoActivate = 0x0010;
    private const uint SwpNoOwnerZOrder = 0x0200;
    private const int LogPixelsX = 88;
    private const int DefaultGuiFont = 17;

    public bool IsSupported => OperatingSystem.IsWindows();

    public bool TryGetCursorPosition(out PixelPoint point)
    {
        point = default;
        if (!IsSupported) return false;
        if (!GetCursorPos(out POINT native)) return false;
        point = new PixelPoint(native.X, native.Y);
        return true;
    }

    public IReadOnlyList<MonitorInfo> EnumerateMonitors()
    {
        var monitors = new List<MonitorInfo>();
        if (!IsSupported) return monitors;
        MonitorEnumProc callback = (nint hMonitor, nint hdc, ref RECT bounds, nint data) =>
        {
            var info = new MonitorInfoEx
            {
                Size = Marshal.SizeOf<MonitorInfoEx>(),
                Device = new char[32],
            };
            if (GetMonitorInfoW(hMonitor, ref info))
            {
                uint dpi = 96;
                if (hdc != nint.Zero)
                {
                    int measured = GetDeviceCaps(hdc, LogPixelsX);
                    if (measured > 0) dpi = (uint)measured;
                }
                int end = Array.IndexOf(info.Device, '\0');
                string name = new string(info.Device, 0, end >= 0 ? end : info.Device.Length);
                monitors.Add(new MonitorInfo(name, ToRect(info.Monitor), ToRect(info.Work), dpi));
            }
            return true;
        };
        EnumDisplayMonitors(nint.Zero, nint.Zero, callback, nint.Zero);
        GC.KeepAlive(callback);
        return monitors;
    }

    public bool TryGetForegroundWindow(out WindowSnapshot snapshot)
    {
        snapshot = default;
        if (!IsSupported) return false;
        nint handle = GetForegroundWindow();
        if (handle == nint.Zero) return false;
        return TryGetWindow(handle, out snapshot);
    }

    public bool TryGetWindow(nint handle, out WindowSnapshot snapshot)
    {
        snapshot = default;
        if (!IsSupported || handle == nint.Zero || !IsWindow(handle)) return false;
        GetWindowThreadProcessId(handle, out uint pid);
        if (!GetWindowRect(handle, out RECT rect)) return false;
        snapshot = new WindowSnapshot(
            handle,
            pid,
            ProcessNameOf(pid),
            ReadClassName(handle),
            ReadTitle(handle),
            ToRect(rect));
        return true;
    }

    public bool TryGetWindowRect(nint handle, out PixelRect rect)
    {
        rect = default;
        if (!IsSupported || handle == nint.Zero || !IsWindow(handle)) return false;
        if (!GetWindowRect(handle, out RECT native)) return false;
        rect = ToRect(native);
        return true;
    }

    public bool TryMoveWindow(nint handle, PixelRect rect)
    {
        if (!IsSupported || handle == nint.Zero || !IsWindow(handle)) return false;
        if (rect.Width <= 0 || rect.Height <= 0) return false;
        return SetWindowPos(
            handle,
            nint.Zero,
            rect.Left,
            rect.Top,
            rect.Width,
            rect.Height,
            SwpNoZOrder | SwpNoActivate | SwpNoOwnerZOrder);
    }

    public bool TrySetLayeredAlpha(nint handle, byte alpha)
    {
        if (!IsSupported || handle == nint.Zero || !IsWindow(handle)) return false;
        int style = GetWindowLongW(handle, GwlExStyle);
        if ((style & WsExLayered) == 0)
        {
            SetWindowLongW(handle, GwlExStyle, style | WsExLayered);
        }
        return SetLayeredWindowAttributes(handle, 0, alpha, LwaAlpha);
    }

    public bool TryMeasureCell(nint handle, out int cellWidth, out int cellHeight)
    {
        cellWidth = 0;
        cellHeight = 0;
        if (!IsSupported) return false;
        nint hdc = GetDC(handle);
        if (hdc == nint.Zero) return false;
        try
        {
            nint previous = SelectObject(hdc, GetStockObject(DefaultGuiFont));
            bool ok = GetTextMetricsW(hdc, out TextMetric metric);
            if (previous != nint.Zero) SelectObject(hdc, previous);
            if (!ok) return false;
            cellWidth = metric.AverageCharWidth;
            cellHeight = metric.Height;
            return cellWidth > 0 && cellHeight > 0;
        }
        finally
        {
            ReleaseDC(handle, hdc);
        }
    }

    public IReadOnlyList<string> EnumerateProcessNames()
    {
        var names = new List<string>();
        if (!IsSupported) return names;
        try
        {
            foreach (Process process in Process.GetProcesses())
            {
                try
                {
                    string name = process.ProcessName;
                    if (!string.IsNullOrEmpty(name)) names.Add(name);
                }
                catch (InvalidOperationException)
                {
                }
                catch (Win32Exception)
                {
                }
                finally
                {
                    process.Dispose();
                }
            }
        }
        catch (InvalidOperationException)
        {
        }
        catch (Win32Exception)
        {
        }
        catch (NotSupportedException)
        {
        }
        return names;
    }

    private static string ProcessNameOf(uint pid)
    {
        if (pid == 0) return string.Empty;
        try
        {
            using Process process = Process.GetProcessById((int)pid);
            return process.ProcessName;
        }
        catch (ArgumentException)
        {
            return string.Empty;
        }
        catch (InvalidOperationException)
        {
            return string.Empty;
        }
        catch (Win32Exception)
        {
            return string.Empty;
        }
    }

    private static string ReadClassName(nint handle)
    {
        var buffer = new StringBuilder(256);
        int length = GetClassNameW(handle, buffer, buffer.Capacity);
        return length > 0 ? buffer.ToString(0, length) : string.Empty;
    }

    private static string ReadTitle(nint handle)
    {
        var buffer = new StringBuilder(512);
        int length = GetWindowTextW(handle, buffer, buffer.Capacity);
        return length > 0 ? buffer.ToString(0, length) : string.Empty;
    }

    private static PixelRect ToRect(RECT rect) => new(rect.Left, rect.Top, rect.Right, rect.Bottom);

    private delegate bool MonitorEnumProc(nint hMonitor, nint hdc, ref RECT lprcMonitor, nint lParam);

    [StructLayout(LayoutKind.Sequential)]
    private struct POINT
    {
        public int X;
        public int Y;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct RECT
    {
        public int Left;
        public int Top;
        public int Right;
        public int Bottom;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct MonitorInfoEx
    {
        public int Size;
        public RECT Monitor;
        public RECT Work;
        public uint Flags;
        [MarshalAs(UnmanagedType.ByValArray, SizeConst = 32)]
        public char[] Device;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct TextMetric
    {
        public int Height;
        public int Ascent;
        public int Descent;
        public int InternalLeading;
        public int ExternalLeading;
        public int AverageCharWidth;
        public int MaxCharWidth;
        public int Weight;
        public int Overhang;
        public int DigitizedAspectX;
        public int DigitizedAspectY;
        public char FirstChar;
        public char LastChar;
        public char DefaultChar;
        public char BreakChar;
        public byte Italic;
        public byte Underlined;
        public byte StruckOut;
        public byte PitchAndFamily;
        public byte CharSetId;
    }

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool GetCursorPos(out POINT lpPoint);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool EnumDisplayMonitors(nint hdc, nint lprcClip, MonitorEnumProc lpfnEnum, nint dwData);

    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool GetMonitorInfoW(nint hMonitor, ref MonitorInfoEx lpmi);

    [DllImport("gdi32.dll")]
    private static extern int GetDeviceCaps(nint hdc, int index);

    [DllImport("user32.dll")]
    private static extern nint GetForegroundWindow();

    [DllImport("user32.dll")]
    private static extern bool IsWindow(nint hWnd);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern uint GetWindowThreadProcessId(nint hWnd, out uint lpdwProcessId);

    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern int GetClassNameW(nint hWnd, StringBuilder lpClassName, int nMaxCount);

    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern int GetWindowTextW(nint hWnd, StringBuilder lpString, int nMaxCount);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool GetWindowRect(nint hWnd, out RECT lpRect);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool SetWindowPos(nint hWnd, nint hWndInsertAfter, int X, int Y, int cx, int cy, uint uFlags);

    [DllImport("user32.dll", EntryPoint = "GetWindowLongW", SetLastError = true)]
    private static extern int GetWindowLongW(nint hWnd, int nIndex);

    [DllImport("user32.dll", EntryPoint = "SetWindowLongW", SetLastError = true)]
    private static extern int SetWindowLongW(nint hWnd, int nIndex, int dwNewLong);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool SetLayeredWindowAttributes(nint hwnd, uint crKey, byte bAlpha, uint dwFlags);

    [DllImport("user32.dll")]
    private static extern nint GetDC(nint hWnd);

    [DllImport("user32.dll")]
    private static extern int ReleaseDC(nint hWnd, nint hDC);

    [DllImport("gdi32.dll")]
    private static extern nint SelectObject(nint hdc, nint h);

    [DllImport("gdi32.dll")]
    private static extern nint GetStockObject(int i);

    [DllImport("gdi32.dll", CharSet = CharSet.Unicode)]
    private static extern bool GetTextMetricsW(nint hdc, out TextMetric lptm);
}
