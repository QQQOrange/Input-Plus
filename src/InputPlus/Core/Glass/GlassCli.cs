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
        sb.AppendLine("ipglass 可用: " + GlassSurface.Available);
        if (!GlassSurface.Available)
        {
            sb.AppendLine("结论: 找不到 ipglass.dll —— 发布包里没带上它。");
            Write(sb);
            return 1;
        }

        IntPtr g = GlassSurface.Create();
        sb.AppendLine("创建玻璃层: " + (g == IntPtr.Zero ? "失败：" + GlassSurface.LastError(IntPtr.Zero) : "成功"));
        if (g == IntPtr.Zero)
        {
            Write(sb);
            return 2;
        }

        int code = 0;
        try
        {
            /* 位置随便挑一块屏幕中间；面板 600×180，四周是投影边距（80 逻辑像素 × DPI）。 */
            GlassSurface.SetRect(g, 260, 300, 600, 180);
            GlassSurface.SetVisible(g, true);

            uint a = RenderOnce(g, Mat(0.0f, 0.0f, 1.0f), out int rca);
            uint b = RenderOnce(g, Mat(0.9f, 0.9f, 3.0f), out int rcb);

            sb.AppendLine($"渲染 A（不染色/不磨砂/模糊1.0）: rc={rca} 中心像素=0x{a:X8}");
            sb.AppendLine($"渲染 B（染色90%/磨砂90%/模糊3.0）: rc={rcb} 中心像素=0x{b:X8}");

            /* ★ TD-09（2026-12-05）：设备代次 + 最近一次丢失原因。
             *
             * 为什么要打印这一行：设备丢失之后画面会**自己恢复**（原生侧重建设备上下文），
             * 日志里除了一条 note 没有别的痕迹 —— "玻璃刚才黑了一下又好了"和
             * "玻璃一直是好的"在观感上分不出来。代次 > 1 就说明**就在这次诊断期间**
             * 发生过设备重建，也就是这台机器的图形栈确实不稳
             * （驱动升级 / TDR / 休眠唤醒 / 远程桌面接管），值得写进报告而不是当成偶发。
             *
             * 正常情况下这一行应该是「设备代次=1 最近一次丢失原因=无」：
             * 一台健康机器跑一次诊断，设备只建一次、没有丢失。
             * 代次 ≥ 2 时下面会额外给一条结论，免得被忽略。 */
            int gen = GlassSurface.DeviceGeneration(g);
            int lost = GlassSurface.DeviceLostReason(g);
            sb.AppendLine($"设备代次={gen} 最近一次丢失原因={GlassSurface.DescribeDeviceLost(lost)}");

            if (rca < 0 || rcb < 0)
            {
                sb.AppendLine("结论: 出图失败（" + GlassSurface.LastError(g) + "）");
                code = 3;
            }
            else if (a == b)
            {
                sb.AppendLine("结论: 参数没有改变画面 —— 材质没进着色器。");
                code = 4;
            }
            else if (gen > 1)
            {
                sb.AppendLine(
                    $"结论: 画面正常，但诊断期间设备被重建过 {gen - 1} 次 —— " +
                    "这台机器的图形栈不稳（驱动升级 / TDR / 远程桌面接管都会这样），" +
                    "玻璃的观感会随之中断一帧。");
            }
            else
            {
                sb.AppendLine("结论: 正常（参数确实改变了画面）。");
            }
        }
        finally
        {
            GlassSurface.SetVisible(g, false);
            GlassSurface.Destroy(g);
        }

        Write(sb);
        return code;
    }

    private static uint RenderOnce(IntPtr g, in GlassSurface.MaterialDesc mat, out int rc)
    {
        var copy = mat;
        GlassSurface.SetMaterial(g, in copy);
        rc = -1;
        /* 第一帧要等桌面复制给出画面（-2 = 还没抓到位），之后再出两帧让参数定下来。
         * ★ TD-09：这里改用 `Classify` 判"这一拍算不算完"——
         * `1`（不需要合成）也是"这一拍没别的事可做了"，不能当失败继续空等。 */
        for (int i = 0; i < 60; i++)
        {
            rc = GlassSurface.Render(g);
            if (GlassSurface.Classify(rc) != GlassSurface.GlassFrameVerdict.Failed) break;
            System.Threading.Thread.Sleep(20);
        }
        for (int i = 0; i < 3; i++)
        {
            GlassSurface.Render(g);
            System.Threading.Thread.Sleep(20);
        }
        return GlassSurface.DebugPixel(g);
    }

    private static GlassSurface.MaterialDesc Mat(float tint, float frost, float blur) => new()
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
        /* 体检按 1x 跑：探针数值与改 DPI 归一之前逐字节相同（回归基线不能动）。 */
        DpiScale = 1f,
    };

    private static void Write(StringBuilder sb)
    {
        string path = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "clp-glass-diag.txt");
        try { System.IO.File.WriteAllText(path, sb.ToString(), new UTF8Encoding(false)); } catch { }
        Console.Write(sb.ToString());
        Console.WriteLine("（同样内容写入 " + path + "）");
    }
}
