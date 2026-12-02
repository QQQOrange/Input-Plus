using System;
using System.Text;

namespace InputPlus.Core.Glass;

/// <summary>
/// `--glass-diag`：「液态磨砂」这一层到底能不能跑起来的一次性体检。
///
/// 为什么需要：这一层是**单独编译的 Rust dll**（src/ipglass），发布时靠
/// `IncludeNativeLibrariesForSelfExtract` 打进单文件 exe。只要打包那一步漏了它，
/// 程序照样启动、Qbar 照样弹 —— 只是面板没有背景、设置里每一个液态参数都"没反应"。
/// 2026-12-02 现场就是这个：dist 里没有 ipglass.dll，用户看到的是"三档材质一模一样"。
///
/// 这条命令做四件事，任何一步失败都能直接定位：
///   1. DllImport 能不能解析到 ipglass.dll；
///   2. D3D11 设备 / 桌面复制能不能建起来；
///   3. 能不能真的出图（render 返回 0）；
///   4. 换一组参数，中心像素变不变（不变 = 参数没进着色器）。
/// 结果同时写 %TEMP%\clp-glass-diag.txt。
/// </summary>
internal static class GlassCli
{
    public static int Run()
    {
        var sb = new StringBuilder();
        sb.AppendLine("=== 液态磨砂诊断 ===");
        sb.AppendLine("时间: " + DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss"));
        sb.AppendLine("进程: " + Environment.ProcessPath);
        sb.AppendLine("ipglass 可用: " + LiquidGlass.Available);
        if (!LiquidGlass.Available)
        {
            sb.AppendLine("结论: 找不到 ipglass.dll —— 发布包里没带上它。");
            Write(sb);
            return 1;
        }

        IntPtr g = LiquidGlass.Create();
        sb.AppendLine("创建玻璃层: " + (g == IntPtr.Zero ? "失败：" + LiquidGlass.LastError(IntPtr.Zero) : "成功"));
        if (g == IntPtr.Zero)
        {
            Write(sb);
            return 2;
        }

        int code = 0;
        try
        {
            /* 位置随便挑一块屏幕中间；面板 600×180，四周 64px 是投影边距。 */
            LiquidGlass.SetRect(g, 260, 300, 600, 180);
            LiquidGlass.SetVisible(g, true);

            uint a = RenderOnce(g, Mat(0.0f, 0.0f, 1.0f), out int rca);
            uint b = RenderOnce(g, Mat(0.9f, 0.9f, 3.0f), out int rcb);

            sb.AppendLine($"渲染 A（不染色/不磨砂/模糊1.0）: rc={rca} 中心像素=0x{a:X8}");
            sb.AppendLine($"渲染 B（染色90%/磨砂90%/模糊3.0）: rc={rcb} 中心像素=0x{b:X8}");
            if (rca < 0 || rcb < 0)
            {
                sb.AppendLine("结论: 出图失败（" + LiquidGlass.LastError(g) + "）");
                code = 3;
            }
            else if (a == b)
            {
                sb.AppendLine("结论: 参数没有改变画面 —— 材质没进着色器。");
                code = 4;
            }
            else
            {
                sb.AppendLine("结论: 正常（参数确实改变了画面）。");
            }
        }
        finally
        {
            LiquidGlass.SetVisible(g, false);
            LiquidGlass.Destroy(g);
        }

        Write(sb);
        return code;
    }

    private static uint RenderOnce(IntPtr g, in LiquidGlass.MaterialDesc mat, out int rc)
    {
        var copy = mat;
        LiquidGlass.SetMaterial(g, in copy);
        rc = -1;
        /* 第一帧要等桌面复制给出画面（-2 = 还没抓到位），之后再出两帧让参数定下来。 */
        for (int i = 0; i < 60; i++)
        {
            rc = LiquidGlass.Render(g);
            if (rc == 0) break;
            System.Threading.Thread.Sleep(20);
        }
        for (int i = 0; i < 3; i++)
        {
            LiquidGlass.Render(g);
            System.Threading.Thread.Sleep(20);
        }
        return LiquidGlass.DebugPixel(g);
    }

    private static LiquidGlass.MaterialDesc Mat(float tint, float frost, float blur) => new()
    {
        TintR = 0.17f, TintG = 0.17f, TintB = 0.21f, TintOpacity = tint,
        Blur = blur, Frost = frost, RadiusPx = 12f, Saturation = 1.0f,
        Brightness = 0.05f, Contrast = 1.04f, Grain = 0.010f, RefrStrength = 40f,
        RefrBand = 40f, Chroma = 6f, Highlight = 1.0f, InnerShadow = 0.14f,
        BorderIntensity = 0.20f, BorderWidth = 1.4f, Bevel = 0.6f, FresnelExp = 2.5f,
        Sheen = 0.40f, LightX = 0.9455f, LightY = -0.3256f, Liquid = 0f,
        Opacity = 1.0f, Adapt = 0f, AdaptTh = 0.55f, AdaptW = 0.25f,
        ShadowStrength = 0.6f, ShadowRadius = 46f, ShadowOffsetY = 16f, LensAmount = 0f,
        /* 参考实现 GlassEdgeConfig 的默认值 —— 体检要按"正式长相"跑 */
        ShadowOffsetX = 0f, BevelTilt = 2.6f, SatPop = 1.4f,
        SquirclePower = 2.0f, EdgeShadow = 0.45f, FrontSpread = 1f, BackSpread = 1f,
        FrontAmt = 1f, BackAmt = 0.85f, SpecularExp = 40f, SpecularAmt = 1.05f,
        Lip = 0.16f, AmbientRim = 0.55f, Light2AngleDeg = 161f, Light2Amt = 0f,
        PanelRimAngle = 135f, PanelBrSpread = 1f, PanelBrSmooth = 1f, CursorGlow = 0f,
        GlowWeight = 0f, GlowPhase = 0.5f, GlowEdge0 = 0.5f, GlowEdge1 = -0.5f, GlowBias = 0f, GlowAnim = 0f,
    };

    private static void Write(StringBuilder sb)
    {
        string path = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "clp-glass-diag.txt");
        try { System.IO.File.WriteAllText(path, sb.ToString(), new UTF8Encoding(false)); } catch { }
        Console.Write(sb.ToString());
        Console.WriteLine("（同样内容写入 " + path + "）");
    }
}
