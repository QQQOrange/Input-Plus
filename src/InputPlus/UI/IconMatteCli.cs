using System;
using System.Collections.Generic;
using System.Drawing;
using System.IO;
using InputPlus.Core;
using InputPlus.Core.Qa;

namespace InputPlus.UI;

/// <summary>
/// <c>--icon-matte &lt;输入.png&gt; &lt;输出.png&gt;</c>：调内核的本地抠图（去背景）
/// 跑一张真实图片，写回 PNG，并报出尺寸、四角 alpha、中心 alpha。
///
/// ## 为什么需要这个入口
///
/// 抠图在界面上表现为「点一下按钮，图里那圈白底就没了」。这条链路的三段
/// （C# → P/Invoke → Rust 求解 → PNG 回来 → WPF 解码）**任何一段断掉都长得一样**：
/// 按钮点了没反应。而 GUI 在验收机上跑不了、也没法截图对比 —— 所以必须有一个
/// 不依赖窗口的自证入口。
///
/// 报"四角 alpha / 中心 alpha"而不是只报"文件写出来了"：一张全透明的图
/// 和一张没抠的图都能成功写出 PNG。四角 ≈0 + 中心 ≈255 才说明**像素真的变了**，
/// 而且变的方向是对的。
///
/// ## -5 的处理
///
/// 内核在"主体顶满四边 / 没有可靠背景样本"时返回 <c>-5</c>，**但仍然给出图**
/// （保守结果 = 原图未动）。这里把它当"跑通了但没什么可抠"处理：退出码 0，
/// 报告里写明原因。当作失败的话，用户拿一张纯色图来试会以为功能坏了。
/// </summary>
internal static class IconMatteCli
{
    /// <summary>alpha 判定阈值：≈0 视为透明，≈255 视为不透明。留 8 的余量给编码舍入。</summary>
    private const int AlphaTransparent = 8;
    private const int AlphaOpaque = 247;

    internal static int Run(string[] args)
    {
        var lines = new List<string>();
        try
        {
            int index = Array.FindIndex(args,
                a => a.Equals("--icon-matte", StringComparison.OrdinalIgnoreCase));
            if (index < 0) return 2;

            /* 取 --icon-matte 之后的两个非开关参数：输入、输出。
             * 到下一个 "--" 开头就停 —— 否则后面跟的别的诊断开关会被当路径。 */
            var paths = new List<string>();
            for (int i = index + 1; i < args.Length; i++)
            {
                string token = args[i];
                if (token.StartsWith("--", StringComparison.Ordinal)) break;
                paths.Add(token);
                if (paths.Count == 2) break;
            }

            if (paths.Count < 2)
            {
                lines.Add("用法：--icon-matte <输入.png> <输出.png>");
                return Report(lines, 2);
            }

            string inPath = paths[0];
            string outPath = paths[1];

            if (!File.Exists(inPath))
            {
                lines.Add("输入文件不存在：" + inPath);
                return Report(lines, 2);
            }

            byte[] source = File.ReadAllBytes(inPath);
            lines.Add($"输入：{inPath}（{source.Length} 字节）");
            lines.AddRange(DescribeSource(source));

            (byte[]? matte, bool noBackground, int code) = QaNative.MatteToPngBytes(source);
            lines.Add($"内核返回码：{code}（{QaNative.MatteErrorText(code)}）");

            if (matte == null || matte.Length == 0)
            {
                /* 只有"dll 不在 / 图片解不开 / 求解炸了"会走到这里。
                 * -5 不会：那条分支一定带着图回来。 */
                lines.Add("没有拿到抠图结果，未写输出文件。");
                return Report(lines, 2);
            }

            /* 输出目录可能不存在（用户给的是新目录）。CreateDirectory 对已存在的
             * 目录是空操作，不会抛。 */
            string? dir = Path.GetDirectoryName(Path.GetFullPath(outPath));
            if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
            File.WriteAllBytes(outPath, matte);
            lines.Add($"输出：{outPath}（{matte.Length} 字节）");

            lines.AddRange(DescribeMatte(outPath));

            if (noBackground)
            {
                lines.Add("结论：这张图**没有可信背景样本**（主体顶满四边或整张一个色），"
                          + "内核退回了保守结果（原图未动）。这不是失败。");
            }
            else
            {
                lines.Add("结论：抠图成功，背景已按 alpha 抠掉。");
            }

            return Report(lines, 0);
        }
        catch (Exception ex)
        {
            CoreLog.Error("--icon-matte 异常", ex);
            lines.Add("异常：" + ex.Message);
            return Report(lines, 2);
        }
    }

    /// <summary>
    /// 报输入图的基本情况：尺寸 + 是否本来就带透明通道。
    ///
    /// 为什么要报"本来就透明"：已经抠过的图再抠一次，内核会直接返回成功
    /// （它认得出"已经有 alpha"），四角当然是 0 —— 不看这条的话，
    /// 一次"什么都没干的成功"会被当成"抠图很准"。
    /// </summary>
    private static List<string> DescribeSource(byte[] source)
    {
        var lines = new List<string>();
        try
        {
            using var ms = new MemoryStream(source, writable: false);
            using var bmp = new Bitmap(ms);
            lines.Add($"输入尺寸：{bmp.Width}×{bmp.Height}，像素格式 {bmp.PixelFormat}");

            bool anyTransparent = false;
            for (int y = 0; y < bmp.Height && !anyTransparent; y += Math.Max(1, bmp.Height / 16))
            {
                for (int x = 0; x < bmp.Width; x += Math.Max(1, bmp.Width / 16))
                {
                    if (bmp.GetPixel(x, y).A < AlphaOpaque) { anyTransparent = true; break; }
                }
            }
            lines.Add(anyTransparent
                ? "输入本来就有半透明/透明像素（可能已经抠过）"
                : "输入是完全不透明的（四边都是实体像素 → 有背景可抠）");
        }
        catch (Exception ex)
        {
            lines.Add("读输入图失败：" + ex.Message + "（继续尝试抠图）");
        }
        return lines;
    }

    /// <summary>
    /// 报输出图的 alpha 分布：尺寸、四角、中心、整图的透明占比。
    ///
    /// 用 <see cref="Bitmap.GetPixel"/> 而不是 <c>LockBits</c>：这里只有几十个点 +
    /// 一次粗扫，微秒级；而指针那条路要给整个程序集开 <c>AllowUnsafeBlocks</c>。
    /// </summary>
    private static List<string> DescribeMatte(string path)
    {
        var lines = new List<string>();
        try
        {
            using var bmp = new Bitmap(path);
            lines.Add($"输出尺寸：{bmp.Width}×{bmp.Height}，像素格式 {bmp.PixelFormat}");

            int right = Math.Max(0, bmp.Width - 1);
            int bottom = Math.Max(0, bmp.Height - 1);
            var corners = new (string Name, int X, int Y)[]
            {
                ("左上", 0, 0),
                ("右上", right, 0),
                ("左下", 0, bottom),
                ("右下", right, bottom),
            };

            int transparentCorners = 0;
            foreach ((string name, int px, int py) in corners)
            {
                int alpha = bmp.GetPixel(px, py).A;
                if (alpha <= AlphaTransparent) transparentCorners++;
                lines.Add($"  {name} alpha = {alpha}");
            }

            int center = bmp.GetPixel(bmp.Width / 2, bmp.Height / 2).A;
            lines.Add($"  中心 alpha = {center}");

            /* 粗扫：两个互质乘数撒点，统计"被抠掉的比例"。
             * 目的是区分"只抠掉了四角"（比例接近 0，多半没抠动）和
             * "整圈背景都掉了"（比例明显 > 0）。 */
            int sampled = 0, transparent = 0;
            for (int i = 0; i < 400; i++)
            {
                int px = (int)((long)i * 7919 % Math.Max(1, bmp.Width));
                int py = (int)((long)i * 104729 % Math.Max(1, bmp.Height));
                if (bmp.GetPixel(px, py).A <= AlphaTransparent) transparent++;
                sampled++;
            }
            lines.Add($"粗扫 {sampled} 点，alpha≈0 的占 {transparent}/{sampled}"
                      + $"（{transparent * 100.0 / Math.Max(1, sampled):0.0}%）");

            if (transparentCorners == 0 && center > AlphaOpaque)
            {
                lines.Add("  ⚠ 四角都不透明且中心不透明 —— 这张图基本没被改动");
            }
            else if (transparentCorners == 4 && center <= AlphaTransparent)
            {
                lines.Add("  ⚠ 连中心都透明了 —— 主体跟着背景一起被抠掉了");
            }
        }
        catch (Exception ex)
        {
            lines.Add("读输出图失败：" + ex.Message);
        }
        return lines;
    }

    /// <summary>把报告同时写进日志与 <c>icon-matte.txt</c>，返回进程退出码。</summary>
    private static int Report(List<string> lines, int exitCode)
    {
        foreach (string line in lines) CoreLog.Info("icon-matte: " + line);
        CoreLog.Flush();
        CliOutput.Report("Input Plus · 图标抠图自检", "icon-matte.txt",
            string.Join(Environment.NewLine, lines));
        return exitCode;
    }
}
