// 液态磨砂「参数真的改画面了吗」探针。
//
// 做法：造一块有竖条 + 文字的背板窗口，把 ipglass 玻璃层盖在它上面，
// 每换一组材质参数就 render 若干帧、从屏幕上 BitBlt 回像素，和基线逐像素比。
// 输出每条参数的平均绝对差（0 = 画面上完全没变）以及三种材质的相互差异。
//
// 运行：先 cargo build --release（src/ipglass），再把 ipglass.dll 拷到本程序输出目录。
using System;
using System.Collections.Generic;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;

internal static class Program
{
    private const string Dll = "ipglass.dll";

    // ---------------- ipglass ----------------

    /// <summary>字段顺序**必须**和 src/ipglass/src/lib.rs 的 MaterialDesc 完全一致（末尾对齐）。</summary>
    [StructLayout(LayoutKind.Sequential)]
    private struct MaterialDesc
    {
        public float TintR, TintG, TintB, TintOpacity;
        public float Blur, Frost, RadiusPx, Saturation;
        public float Brightness, Contrast, Grain, RefrStrength;
        public float RefrBand, Chroma, Highlight, InnerShadow;
        public float BorderIntensity, BorderWidth, Bevel, FresnelExp;
        public float Sheen, LightX, LightY, Liquid;
        public float Opacity, Adapt, AdaptTh, AdaptW;
        public float ShadowStrength, ShadowRadius, ShadowOffsetY;
        public float LensAmount, ShadowOffsetX, BevelTilt, SatPop;
        public float SquirclePower, EdgeShadow, FrontSpread, BackSpread;
        public float FrontAmt, BackAmt, SpecularExp, SpecularAmt;
        public float Lip, AmbientRim, Light2AngleDeg, Light2Amt;
        public float PanelRimAngle, PanelBrSpread, PanelBrSmooth, CursorGlow;
        public float GlowWeight, GlowPhase, GlowEdge0, GlowEdge1, GlowBias, GlowAnim;
        public float Light1Amt, LightHeight, GrainAmt, SheenAmt;
        public float TblFill, LensPower, LensA, LensB, LensC, LensD, CursorSize, SmoothRefr;
    }

    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
    private static extern IntPtr ipglass_create();
    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
    private static extern void ipglass_destroy(IntPtr g);
    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
    private static extern void ipglass_set_rect(IntPtr g, int x, int y, uint w, uint h);
    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
    private static extern void ipglass_set_visible(IntPtr g, int visible);
    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
    private static extern void ipglass_set_material(IntPtr g, ref MaterialDesc d);
    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
    private static extern int ipglass_render(IntPtr g);
    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
    private static extern IntPtr ipglass_last_error(IntPtr g);
    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
    private static extern int ipglass_debug_save_bmp(IntPtr g, [MarshalAs(UnmanagedType.LPUTF8Str)] string path);

    // ---------------- Win32 ----------------

    private delegate IntPtr WndProc(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam);

    [StructLayout(LayoutKind.Sequential)]
    private struct RECT { public int Left, Top, Right, Bottom; }

    [StructLayout(LayoutKind.Sequential)]
    private struct PAINTSTRUCT
    {
        public IntPtr hdc;
        public int fErase;
        public RECT rcPaint;
        public int fRestore, fIncUpdate;
        [MarshalAs(UnmanagedType.ByValArray, SizeConst = 32)] public byte[] rgbReserved;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct WNDCLASSW
    {
        public uint style;
        public IntPtr lpfnWndProc;
        public int cbClsExtra, cbWndExtra;
        public IntPtr hInstance, hIcon, hCursor, hbrBackground;
        public IntPtr lpszMenuName, lpszClassName;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct BITMAPINFOHEADER
    {
        public uint biSize;
        public int biWidth, biHeight;
        public ushort biPlanes, biBitCount;
        public uint biCompression, biSizeImage;
        public int biXPelsPerMeter, biYPelsPerMeter;
        public uint biClrUsed, biClrImportant;
    }

    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern ushort RegisterClassW(ref WNDCLASSW c);
    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr CreateWindowExW(uint exStyle, string cls, string title, uint style,
        int x, int y, int w, int h, IntPtr parent, IntPtr menu, IntPtr inst, IntPtr param);
    [DllImport("user32.dll")]
    private static extern IntPtr DefWindowProcW(IntPtr h, uint m, IntPtr w, IntPtr l);
    [DllImport("user32.dll")] private static extern bool ShowWindow(IntPtr h, int cmd);
    [DllImport("user32.dll")] private static extern bool UpdateWindow(IntPtr h);
    [DllImport("user32.dll")] private static extern bool InvalidateRect(IntPtr h, IntPtr r, bool erase);
    [DllImport("user32.dll")] private static extern IntPtr GetDC(IntPtr h);
    [DllImport("user32.dll")] private static extern int ReleaseDC(IntPtr h, IntPtr dc);
    [DllImport("user32.dll")] private static extern IntPtr BeginPaint(IntPtr h, ref PAINTSTRUCT ps);
    [DllImport("user32.dll")] private static extern bool EndPaint(IntPtr h, ref PAINTSTRUCT ps);
    [DllImport("user32.dll")] private static extern int FillRect(IntPtr dc, ref RECT r, IntPtr brush);
    [DllImport("user32.dll")] private static extern bool DestroyWindow(IntPtr h);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
    private static extern IntPtr GetModuleHandleW(string name);

    [DllImport("gdi32.dll")] private static extern IntPtr CreateSolidBrush(uint color);
    [DllImport("gdi32.dll")] private static extern IntPtr SelectObject(IntPtr dc, IntPtr obj);
    [DllImport("gdi32.dll")] private static extern bool DeleteObject(IntPtr obj);
    [DllImport("gdi32.dll", CharSet = CharSet.Unicode, EntryPoint = "TextOutW")]
    private static extern bool TextOutW(IntPtr dc, int x, int y, string s, int n);
    [DllImport("gdi32.dll")] private static extern int SetBkMode(IntPtr dc, int mode);
    [DllImport("gdi32.dll")] private static extern uint SetTextColor(IntPtr dc, uint color);
    [DllImport("gdi32.dll")] private static extern IntPtr CreateCompatibleDC(IntPtr dc);
    [DllImport("gdi32.dll")] private static extern bool DeleteDC(IntPtr dc);
    [DllImport("gdi32.dll")]
    private static extern IntPtr CreateDIBSection(IntPtr dc, ref BITMAPINFOHEADER bmi, uint usage,
        out IntPtr bits, IntPtr section, uint offset);
    [DllImport("gdi32.dll")]
    private static extern bool BitBlt(IntPtr dst, int x, int y, int w, int h, IntPtr src, int sx, int sy, uint rop);

    private const uint WM_PAINT = 0x000F;
    private const uint WM_ERASEBKGND = 0x0014;

    // ---------------- 场景 ----------------

    private const int PanelX = 240, PanelY = 260, PanelW = 640, PanelH = 180;
    private const int Pad = 64;                       // 与 ipglass::SHADOW_PAD 一致
    private const int WinX = PanelX - Pad, WinY = PanelY - Pad;
    private const int WinW = PanelW + Pad * 2, WinH = PanelH + Pad * 2;

    private static IntPtr _backdrop;
    private static WndProc _proc;                     // 防止委托被 GC
    private static int _phase;

    private static readonly uint[] Palette =
    {
        0x00203050, 0x006080C0, 0x00E0E8F0, 0x00F0C040, 0x00403070, 0x0030A080,
        0x00D05070, 0x00FFFFFF, 0x00101018, 0x00A0B0C0, 0x00FF8040, 0x004080FF,
    };

    private static IntPtr Proc(IntPtr h, uint msg, IntPtr wp, IntPtr lp)
    {
        if (msg == WM_ERASEBKGND) return (IntPtr)1;
        if (msg == WM_PAINT)
        {
            PAINTSTRUCT ps = default;
            IntPtr dc = BeginPaint(h, ref ps);
            int bands = 24;
            int bw = (WinW + bands - 1) / bands;
            for (int i = 0; i < bands; i++)
            {
                var r = new RECT { Left = i * bw, Top = 0, Right = Math.Min(WinW, (i + 1) * bw), Bottom = WinH };
                IntPtr br = CreateSolidBrush(Palette[i % Palette.Length]);
                FillRect(dc, ref r, br);
                DeleteObject(br);
            }
            for (int i = 0; i < 40; i++)
            {
                var r = new RECT { Left = (i * 17) % WinW, Top = 0, Right = (i * 17) % WinW + 2, Bottom = WinH };
                IntPtr br = CreateSolidBrush(i % 2 == 0 ? 0x00000000u : 0x00FFFFFFu);
                FillRect(dc, ref r, br);
                DeleteObject(br);
            }
            // 横向的条纹：折射/色散是沿法线方向位移的，纯竖条背景对"上下位移"完全不敏感
            // （探针第一版就栽在这上面：折射 40 vs 0 只差 3/255，其实滑杆是好的）。
            for (int y = 0; y < WinH; y += 13)
            {
                var r = new RECT { Left = 0, Top = y, Right = WinW, Bottom = Math.Min(WinH, y + 5) };
                IntPtr br = CreateSolidBrush((y / 13) % 2 == 0 ? 0x00FFF0D0u : 0x00201060u);
                FillRect(dc, ref r, br);
                DeleteObject(br);
            }
            SetBkMode(dc, 1);
            SetTextColor(dc, 0x00FFFFFF);
            TextOutW(dc, 18, 28, "液态磨砂 PROBE 0123456789", 22);
            SetTextColor(dc, 0x00000000);
            TextOutW(dc, 18, 96, "薄 / 常规 / 厚 —— must differ visibly", 34);

            // 只要桌面有新帧就行：一个 2×2 的角标按 phase 换色。
            // 以前这里是 60×50 的大方块在跑，抓到相邻两帧时像素差里全是方块位移，
            // 把"参数到底改了多少"整个淹掉（噪声底 35/255）。
            var box = new RECT { Left = WinW - 8, Top = WinH - 8, Right = WinW - 4, Bottom = WinH - 4 };
            IntPtr bb = CreateSolidBrush((_phase & 1) == 0 ? 0x000000FFu : 0x0000FF00u);
            FillRect(dc, ref box, bb);
            DeleteObject(bb);

            EndPaint(h, ref ps);
            return IntPtr.Zero;
        }
        return DefWindowProcW(h, msg, wp, lp);
    }

    private static void CreateBackdrop()
    {
        _proc = Proc;
        IntPtr inst = GetModuleHandleW(null);
        var wc = new WNDCLASSW
        {
            lpfnWndProc = Marshal.GetFunctionPointerForDelegate(_proc),
            hInstance = inst,
            lpszClassName = Marshal.StringToHGlobalUni("GlassProbeBackdrop"),
        };
        RegisterClassW(ref wc);
        /* WS_EX_TOPMOST：探针区可能正好压在别的窗口上（编辑器、设置页），
         * 不置顶的话背景就不是我们画的那块，像素差全成了"别的窗口在动"。 */
        _backdrop = CreateWindowExW(0x00000008u | 0x00000080u /*TOPMOST|TOOLWINDOW*/, "GlassProbeBackdrop", "probe",
            0x80000000u /*WS_POPUP*/,
            WinX, WinY, WinW, WinH, IntPtr.Zero, IntPtr.Zero, inst, IntPtr.Zero);
        ShowWindow(_backdrop, 5);
        UpdateWindow(_backdrop);
    }

    private static void SetPhase(int p)
    {
        _phase = p;
        InvalidateRect(_backdrop, IntPtr.Zero, false);
        UpdateWindow(_backdrop);
    }

    private static void TickBackdrop()
    {
        SetPhase(_phase + 1);
    }

    /// <summary>
    /// 换参数 → 让桌面出一帧新的（模糊链要重跑）→ 把背板钉在**同一个 phase** 上
    /// （所有变体背景完全一致，像素差才只反映材质）→ 出图 → 抓屏。
    /// </summary>
    private static byte[] RenderAndGrab(IntPtr g, MaterialDesc m)
    {
        ipglass_set_material(g, ref m);
        for (int i = 0; i < 4; i++)
        {
            SetPhase(i + 1);
            ipglass_render(g);
            System.Threading.Thread.Sleep(16);
        }
        SetPhase(5);
        ipglass_render(g);
        System.Threading.Thread.Sleep(30);
        ipglass_render(g);
        ipglass_render(g);
        System.Threading.Thread.Sleep(10);
        return Capture(g);
    }

    // ---------------- 抓屏 / BMP ----------------

    /// <summary>
    /// 取"上一帧真正贴到屏幕上的像素"：直接让原生层导出 present 用的回读缓冲。
    /// 不走屏幕 BitBlt —— 玻璃窗口带 WDA_EXCLUDEFROMCAPTURE，截图根本拍不到它；
    /// 关掉那个标记又会让模糊链吃进自己的上一帧（画面越糊越白）。
    /// </summary>
    private static byte[] Capture(IntPtr g)
    {
        string tmp = Path.Combine(Path.GetTempPath(), "ipglass-probe-frame.bmp");
        if (ipglass_debug_save_bmp(g, tmp) != 0) throw new InvalidOperationException("ipglass_debug_save_bmp 失败");
        byte[] raw = File.ReadAllBytes(tmp);
        int off = BitConverter.ToInt32(raw, 10);
        int w = BitConverter.ToInt32(raw, 18);
        int h = BitConverter.ToInt32(raw, 22);
        int bpp = BitConverter.ToInt16(raw, 28);
        if (bpp != 32) throw new InvalidOperationException("不是 32bpp BMP");
        bool bottomUp = h > 0;
        int ah = Math.Abs(h);
        var buf = new byte[w * ah * 4];
        for (int y = 0; y < ah; y++)
        {
            int srcRow = off + (bottomUp ? (ah - 1 - y) : y) * w * 4;
            Buffer.BlockCopy(raw, srcRow, buf, y * w * 4, w * 4);
        }
        return buf;
    }

    private static void SaveBmp(string path, byte[] bgra)
    {
        using var fs = new FileStream(path, FileMode.Create, FileAccess.Write);
        using var w = new BinaryWriter(fs);
        int row = WinW * 4;
        w.Write((ushort)0x4D42);
        w.Write(14 + 40 + row * WinH);
        w.Write(0); w.Write(14 + 40);
        w.Write(40); w.Write(WinW); w.Write(-WinH);
        w.Write((ushort)1); w.Write((ushort)32);
        w.Write(0); w.Write(row * WinH);
        w.Write(2835); w.Write(2835); w.Write(0); w.Write(0);
        for (int i = 0; i < bgra.Length; i += 4)
        {
            w.Write(bgra[i]); w.Write(bgra[i + 1]); w.Write(bgra[i + 2]); w.Write((byte)0);
        }
    }

    // ---- 最小 PNG 编码器（只为了能直接看图；BMP 在很多查看器里不方便） ----

    private static void SavePng(string path, byte[] bgra)
    {
        int w = WinW, h = WinH;
        using var fs = new FileStream(path, FileMode.Create, FileAccess.Write);
        fs.Write(new byte[] { 0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A });

        var ihdr = new byte[13];
        BE(ihdr, 0, w); BE(ihdr, 4, h);
        ihdr[8] = 8; ihdr[9] = 2; ihdr[10] = 0; ihdr[11] = 0; ihdr[12] = 0;
        PngChunk(fs, "IHDR", ihdr);

        var raw = new byte[h * (1 + w * 3)];
        int o = 0;
        for (int y = 0; y < h; y++)
        {
            raw[o++] = 0;
            int row = y * w * 4;
            for (int x = 0; x < w; x++)
            {
                raw[o++] = bgra[row + x * 4 + 2];
                raw[o++] = bgra[row + x * 4 + 1];
                raw[o++] = bgra[row + x * 4 + 0];
            }
        }
        PngChunk(fs, "IDAT", Zlib(raw));
        PngChunk(fs, "IEND", Array.Empty<byte>());
    }

    private static void BE(byte[] b, int at, int v)
    {
        b[at] = (byte)(v >> 24); b[at + 1] = (byte)(v >> 16); b[at + 2] = (byte)(v >> 8); b[at + 3] = (byte)v;
    }

    private static void PngChunk(Stream s, string type, byte[] data)
    {
        var len = new byte[4]; BE(len, 0, data.Length);
        s.Write(len, 0, 4);
        var t = Encoding.ASCII.GetBytes(type);
        s.Write(t, 0, 4);
        s.Write(data, 0, data.Length);
        uint crc = Crc32(t, 0xFFFFFFFF);
        crc = Crc32(data, crc) ^ 0xFFFFFFFF;
        var cb = new byte[4]; BE(cb, 0, unchecked((int)crc));
        s.Write(cb, 0, 4);
    }

    private static uint[] _crcTable;
    private static uint Crc32(byte[] data, uint crc)
    {
        if (_crcTable == null)
        {
            _crcTable = new uint[256];
            for (uint n = 0; n < 256; n++)
            {
                uint c = n;
                for (int k = 0; k < 8; k++) c = (c & 1) != 0 ? 0xEDB88320u ^ (c >> 1) : c >> 1;
                _crcTable[n] = c;
            }
        }
        foreach (byte b in data) crc = _crcTable[(crc ^ b) & 0xFF] ^ (crc >> 8);
        return crc;
    }

    private static byte[] Zlib(byte[] data)
    {
        using var ms = new MemoryStream();
        ms.WriteByte(0x78); ms.WriteByte(0x01);
        using (var ds = new System.IO.Compression.DeflateStream(ms, System.IO.Compression.CompressionLevel.Fastest, true))
            ds.Write(data, 0, data.Length);
        uint a = 1, bsum = 0;
        foreach (byte x in data) { a = (a + x) % 65521; bsum = (bsum + a) % 65521; }
        uint adler = (bsum << 16) | a;
        ms.WriteByte((byte)(adler >> 24)); ms.WriteByte((byte)(adler >> 16));
        ms.WriteByte((byte)(adler >> 8)); ms.WriteByte((byte)adler);
        return ms.ToArray();
    }

    /// <summary>差异热图：白 = 两帧一样，越红差得越多。定位"到底哪一块在动"。</summary>
    private static void SaveDiffPng(string path, byte[] a, byte[] b)
    {
        var img = new byte[WinW * WinH * 4];
        for (int i = 0; i < img.Length; i += 4)
        {
            int d = 0;
            for (int c = 0; c < 3; c++) d = Math.Max(d, Math.Abs(a[i + c] - b[i + c]));
            img[i] = 0;
            img[i + 1] = (byte)(255 - d);       // BGR
            img[i + 2] = 255;
            img[i + 3] = 255;
        }
        SavePng(path, img);
    }

    private static (double Mean, double Max) Diff(byte[] a, byte[] b, int x0, int y0, int x1, int y1, int channels = 3)
    {
        long sum = 0;
        int n = 0, max = 0;
        for (int y = y0; y < y1; y++)
        {
            int row = y * WinW * 4;
            for (int x = x0; x < x1; x++)
            {
                int i = row + x * 4;
                for (int c = 0; c < channels; c++)
                {
                    int d = Math.Abs(a[i + c] - b[i + c]);
                    sum += d; n++;
                    if (d > max) max = d;
                }
            }
        }
        return (n == 0 ? 0 : (double)sum / n, max);
    }

    // ---------------- 材质 ----------------

    /// <summary>参考**运行期**那一套（liquidDX11 glass_config.inc），与 LiquidRuntime.cs 同源。</summary>
    private static MaterialDesc Base() => new MaterialDesc
    {
        TintR = 0.16f, TintG = 0.16f, TintB = 0.20f, TintOpacity = 0.306f,
        Blur = 1.0f, Frost = 1.0f, RadiusPx = 12f, Saturation = 1.35f,
        Brightness = 0.05f, Contrast = 1.04f, Grain = 0.010f, RefrStrength = 24.49f,
        RefrBand = 24.49f, Chroma = 30f, Highlight = 0.485f, InnerShadow = 0.14f,
        BorderIntensity = 0.20f, BorderWidth = 1.4f, Bevel = 1.0f, FresnelExp = 2.551f,
        Sheen = 0.40f, LightX = -0.7826f, LightY = -0.6239f, Liquid = 0f,  // 探针里关掉液态波动：它会每帧改画面，噪声底从 1.0 涨到 1.9
        Opacity = 1.0f, Adapt = 0f, AdaptTh = 0.60f, AdaptW = 0.30f,
        ShadowStrength = 0.046f, ShadowRadius = 46f, ShadowOffsetY = 16f, LensAmount = 1.0f,
        ShadowOffsetX = 0f, BevelTilt = 0.5f, SatPop = 1.439f,
        SquirclePower = 2.0f, EdgeShadow = 2.0f, FrontSpread = 4.305f, BackSpread = 3.417f,
        FrontAmt = 1.332f, BackAmt = 2.281f, SpecularExp = 62.42f, SpecularAmt = 1.071f,
        Lip = 0.6f, AmbientRim = 2.0f, Light2AngleDeg = 130.4f, Light2Amt = 0.490f,
        PanelRimAngle = 330.6f, PanelBrSpread = 4.377f, PanelBrSmooth = 4.0f, CursorGlow = 0f,
        GlowWeight = 0.388f, GlowPhase = 1.089f, GlowEdge0 = 0.102f, GlowEdge1 = -0.571f,
        GlowBias = 0f, GlowAnim = 0.857f,
        Light1Amt = 0.474f, LightHeight = 0.2f, GrainAmt = 4.0f, SheenAmt = 1.056f,
        TblFill = 2.0f, LensPower = 4.0f, LensA = 1.505f, LensB = 2.020f,
        LensC = 2.143f, LensD = 3.214f, CursorSize = 40f, SmoothRefr = 0f,
    };

    private static MaterialDesc Thin() { MaterialDesc m = Base(); ApplyPreset(ref m, "thin"); return m; }
    private static MaterialDesc Regular() { MaterialDesc m = Base(); ApplyPreset(ref m, "regular"); return m; }
    private static MaterialDesc Thick() { MaterialDesc m = Base(); ApplyPreset(ref m, "thick"); return m; }

    /// <summary>
    /// 与 InputPlus/Core/Glass/LiquidPresets.cs 一致：7 个主参数三档共用运行期值，
    /// 只有亮度/颗粒/内阴影/描边/sheen/投影半径/偏移按 kMaterials 各走各的。
    /// </summary>
    private static void ApplyPreset(ref MaterialDesc m, string key)
    {
        m.TintOpacity = 0.31f; m.Frost = 1.0f; m.RefrStrength = 24.8f; m.RefrBand = 24.8f;
        m.Chroma = 30.08f; m.Highlight = 0.48f; m.Saturation = 1.35f; m.ShadowStrength = 0.048f;
        switch (key)
        {
            case "thin":
                m.Brightness = 0.05f; m.Grain = 0.012f; m.InnerShadow = 0.12f;
                m.BorderIntensity = 0.18f; m.Sheen = 0.45f;
                m.ShadowRadius = 28f; m.ShadowOffsetY = 9f;
                break;
            case "thick":
                m.Brightness = 0.04f; m.Grain = 0.008f; m.InnerShadow = 0.16f;
                m.BorderIntensity = 0.22f; m.Sheen = 0.50f;
                m.ShadowRadius = 52f; m.ShadowOffsetY = 20f;
                break;
            default:
                m.Brightness = 0.05f; m.Grain = 0.010f; m.InnerShadow = 0.14f;
                m.BorderIntensity = 0.20f; m.Sheen = 0.40f;
                m.ShadowRadius = 46f; m.ShadowOffsetY = 16f;
                break;
        }
    }
    // ---------------- 主流程 ----------------

    private static void Main(string[] args)
    {
        if (args.Length >= 1 && args[0] == "bench")
        {
            Bench(args.Length >= 2 ? int.Parse(args[1]) : 300);
            return;
        }
        string outDir = args.Length > 0 ? args[0] : Path.Combine(AppContext.BaseDirectory, "probe-out");
        Directory.CreateDirectory(outDir);

        // 不设 IPGLASS_ALLOW_CAPTURE：保留 WDA_EXCLUDEFROMCAPTURE，避免模糊链吃进自己
        CreateBackdrop();
        for (int i = 0; i < 5; i++) { TickBackdrop(); System.Threading.Thread.Sleep(40); }

        IntPtr g = ipglass_create();
        if (g == IntPtr.Zero)
        {
            Console.WriteLine("ipglass_create 失败");
            return;
        }
        try
        {
            ipglass_set_rect(g, PanelX, PanelY, PanelW, PanelH);
            ipglass_set_visible(g, 1);

            for (int i = 0; i < 80; i++)
            {
                TickBackdrop();
                int rc = ipglass_render(g);
                if (rc == 0) break;
                System.Threading.Thread.Sleep(25);
            }
            IntPtr err = ipglass_last_error(g);
            if (err != IntPtr.Zero)
            {
                string msg = Marshal.PtrToStringAnsi(err) ?? "";
                if (msg.Length > 0) Console.WriteLine("ipglass: " + msg);
            }

            MaterialDesc baseMat = Regular();
            byte[] baseline = RenderAndGrab(g, baseMat);
            SavePng(Path.Combine(outDir, "baseline.png"), baseline);

            var cases = new List<(string Name, MaterialDesc Mat)>
            {
                ("★ 对照（同参数重跑）", baseMat),
                ("tint 0→100", Mut(baseMat, (ref MaterialDesc m) => { m.TintOpacity = 1.0f; })),
                ("frost 关", Mut(baseMat, (ref MaterialDesc m) => { m.Frost = 0f; })),
                ("blur 1.0→3.0", Mut(baseMat, (ref MaterialDesc m) => { m.Blur = 3.0f; })),
                ("blur 1.0→0.3", Mut(baseMat, (ref MaterialDesc m) => { m.Blur = 0.3f; })),
                ("refr 80", Mut(baseMat, (ref MaterialDesc m) => { m.RefrStrength = 80f; m.RefrBand = 80f; })),
                ("opacity 100→20", Mut(baseMat, (ref MaterialDesc m) => { m.Opacity = 0.2f; })),
                ("refraction 0", Mut(baseMat, (ref MaterialDesc m) => { m.RefrStrength = 0f; m.RefrBand = 8f; })),
                ("chroma 0", Mut(baseMat, (ref MaterialDesc m) => { m.Chroma = 0f; })),
                ("rim 0", Mut(baseMat, (ref MaterialDesc m) => { m.Highlight = 0f; })),
                ("adapt 100", Mut(baseMat, (ref MaterialDesc m) => { m.Adapt = 1.0f; })),
                ("shadow 0", Mut(baseMat, (ref MaterialDesc m) => { m.ShadowStrength = 0f; })),
                ("lens 100", Mut(baseMat, (ref MaterialDesc m) => { m.LensAmount = 1.0f; })),
                ("grain 12%", Mut(baseMat, (ref MaterialDesc m) => { m.Grain = 0.12f; })),
                ("saturation 1.65", Mut(baseMat, (ref MaterialDesc m) => { m.Saturation = 1.65f; })),
                ("brightness .3", Mut(baseMat, (ref MaterialDesc m) => { m.Brightness = 0.3f; })),
                ("contrast 2.0", Mut(baseMat, (ref MaterialDesc m) => { m.Contrast = 2.0f; })),
                ("innerShadow .6", Mut(baseMat, (ref MaterialDesc m) => { m.InnerShadow = 0.6f; })),
                ("border 1.0", Mut(baseMat, (ref MaterialDesc m) => { m.BorderIntensity = 1.0f; })),
                ("bevel .5", Mut(baseMat, (ref MaterialDesc m) => { m.Bevel = 0.5f; })),
                ("fresnel 5", Mut(baseMat, (ref MaterialDesc m) => { m.FresnelExp = 5f; })),
                ("sheen 2", Mut(baseMat, (ref MaterialDesc m) => { m.Sheen = 2f; })),
                ("light dir 翻转", Mut(baseMat, (ref MaterialDesc m) => { m.LightX = -0.65f; m.LightY = 0.76f; })),
                ("radius 40", Mut(baseMat, (ref MaterialDesc m) => { m.RadiusPx = 40f; })),
                ("tbl_fill 0", Mut(baseMat, (ref MaterialDesc m) => { m.TblFill = 0f; })),
                ("light1 0", Mut(baseMat, (ref MaterialDesc m) => { m.Light1Amt = 0f; })),
                ("lens 关", Mut(baseMat, (ref MaterialDesc m) => { m.LensAmount = 0f; })),
                ("liquid 16", Mut(baseMat, (ref MaterialDesc m) => { m.Liquid = 16f; })),
                ("bevel_tilt 2.6", Mut(baseMat, (ref MaterialDesc m) => { m.BevelTilt = 2.6f; })),
                ("liquid 开", Mut(baseMat, (ref MaterialDesc m) => { m.Liquid = 1f; })),
            };

            Console.WriteLine($"{"参数",-20} {"面板平均差",10} {"面板最大差",10} {"投影区平均差",12}");
            foreach (var c in cases)
            {
                byte[] img = RenderAndGrab(g, c.Mat);
                SavePng(Path.Combine(outDir, "case-" + Sanitize(c.Name) + ".png"), img);
                if (c.Name.StartsWith("★")) SaveDiffPng(Path.Combine(outDir, "diff-control.png"), baseline, img);
                var p = Diff(baseline, img, Pad, Pad, Pad + PanelW, Pad + PanelH);
                var s = Diff(baseline, img, 0, 0, WinW, Pad, 4);
                Console.WriteLine($"{c.Name,-20} {p.Mean,10:0.00} {p.Max,10} {s.Mean,12:0.00}");
            }

            Console.WriteLine();
            var presets = new (string, MaterialDesc)[] { ("thin", Thin()), ("regular", Regular()), ("thick", Thick()) };
            var shots = new Dictionary<string, byte[]>();
            foreach (var p in presets) shots[p.Item1] = RenderAndGrab(g, p.Item2);
            for (int i = 0; i < presets.Length; i++)
            {
                for (int j = i + 1; j < presets.Length; j++)
                {
                    var d = Diff(shots[presets[i].Item1], shots[presets[j].Item1], Pad, Pad, Pad + PanelW, Pad + PanelH);
                    Console.WriteLine($"预设 {presets[i].Item1} vs {presets[j].Item1}: 平均差 {d.Mean:0.00} 最大差 {d.Max}");
                }
                SavePng(Path.Combine(outDir, "preset-" + presets[i].Item1 + ".png"), shots[presets[i].Item1]);            }
        }
        finally
        {
            ipglass_set_visible(g, 0);
            ipglass_destroy(g);
            if (_backdrop != IntPtr.Zero) DestroyWindow(_backdrop);
        }
        Console.WriteLine("BMP 输出：" + outDir);
    }

    // ---------------- 性能基准 ----------------

    /// <summary>
    /// 量"玻璃层每帧到底花多少 CPU"。
    ///
    /// 现场症状：Qbar 一开，InputPlus 进程稳定吃掉 **5~6 个核**，鼠标立刻变钝。
    /// GPU 利用率却只有 6% —— 说明不是算力不够，是 CPU 在某处空转（多半是回读同步）。
    /// 这个基准按 60fps 折算，直接把"几个核"算出来。
    /// </summary>
    private static void Bench(int frames)
    {
        CreateBackdrop();
        for (int i = 0; i < 5; i++) { SetPhase(i + 1); System.Threading.Thread.Sleep(30); }

        IntPtr g = ipglass_create();
        if (g == IntPtr.Zero) { Console.WriteLine("ipglass_create 失败"); return; }
        try
        {
            ipglass_set_rect(g, PanelX, PanelY, PanelW, PanelH);
            ipglass_set_visible(g, 1);
            MaterialDesc m = Regular();
            ipglass_set_material(g, ref m);

            for (int i = 0; i < 20; i++) { SetPhase(i + 1); ipglass_render(g); System.Threading.Thread.Sleep(10); }

            var proc = System.Diagnostics.Process.GetCurrentProcess();
            TimeSpan cpu0 = proc.TotalProcessorTime;
            var times = new List<double>();
            var sw = System.Diagnostics.Stopwatch.StartNew();
            for (int i = 0; i < frames; i++)
            {
                SetPhase(i + 1);
                long t0 = System.Diagnostics.Stopwatch.GetTimestamp();
                ipglass_render(g);
                double ms = (System.Diagnostics.Stopwatch.GetTimestamp() - t0) * 1000.0 / System.Diagnostics.Stopwatch.Frequency;
                times.Add(ms);
                System.Threading.Thread.Sleep(16);
            }
            sw.Stop();
            proc.Refresh();
            TimeSpan cpu = proc.TotalProcessorTime - cpu0;
            times.Sort();
            Console.WriteLine($"frames={frames} wall={sw.Elapsed.TotalSeconds:F2}s cpu={cpu.TotalSeconds:F2}s");
            Console.WriteLine($"每帧耗时: avg={times.Average():F2}ms p50={times[times.Count / 2]:F2}ms " +
                              $"p95={times[(int)(times.Count * 0.95)]:F2}ms max={times[times.Count - 1]:F2}ms");
            Console.WriteLine($"按 60fps 折算: {cpu.TotalSeconds * 60 / frames:F1} 个核");
        }
        finally
        {
            ipglass_set_visible(g, 0);
            ipglass_destroy(g);
            DestroyWindow(_backdrop);
        }
    }

    private delegate void Mutator(ref MaterialDesc m);

    private static MaterialDesc Mut(MaterialDesc m, Mutator edit)
    {
        edit(ref m);
        return m;
    }

    private static string Sanitize(string s)
    {
        var sb = new StringBuilder();
        foreach (char ch in s) sb.Append(char.IsLetterOrDigit(ch) ? ch : '-');
        return sb.ToString();
    }
}
