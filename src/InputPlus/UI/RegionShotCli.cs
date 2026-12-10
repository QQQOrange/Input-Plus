using System;
using System.Collections.Generic;
using System.Drawing;
using System.IO;
using InputPlus.Core;
using InputPlus.UI.Windows;

namespace InputPlus.UI;

/// <summary>
/// <c>--region-shot [x y w h] &lt;输出.png&gt;</c>：不弹窗，抓主屏上的一块写进 PNG，
/// 并报出尺寸与若干像素抽样。
///
/// ## 为什么需要这个入口
///
/// 系统级截屏在无人值守环境里会被安全策略挡掉（远程桌面断连、UAC 安全桌面、
/// 某些沙箱），于是"框选窗"那条路在验收机上跑不了。但真正容易错的是**后半段**：
/// 截屏 → 裁剪 → PNG 编码 → 再喂给 OCR。这一段必须能自证，尤其是
/// <c>CopyFromScreen</c> 的物理像素坐标 —— 150% 缩放的屏上差一半像素，
/// 表现是"识别结果莫名其妙少了半行字"。
///
/// ## 像素抽样是干嘛的
///
/// 一张全黑 PNG 也可能是"成功写出来"的（编码没问题、尺寸也对）。
/// 全黑通常意味着**截到的是安全桌面**或者窗口自己那层灰 —— 那是两个完全不同的
/// 根因，而只看"文件大小非零"永远区分不出来。所以这里额外报：
/// 中心点颜色、四角颜色、以及不同颜色的个数（整张纯色 = 1）。
/// </summary>
internal static class RegionShotCli
{
    /// <summary>默认矩形：主屏左上 400×200（够装一行字，也小到不会误拍到隐私）。</summary>
    private const int DefaultX = 0;
    private const int DefaultY = 0;
    private const int DefaultW = 400;
    private const int DefaultH = 200;

    internal static int Run(string[] args)
    {
        var lines = new List<string>();
        try
        {
            int index = Array.FindIndex(args,
                a => a.Equals("--region-shot", StringComparison.OrdinalIgnoreCase));
            if (index < 0) return 2;

            /* 参数形状两种都认：
             *   --region-shot 输出.png                → 用默认矩形
             *   --region-shot 10 20 300 120 输出.png  → 指定矩形
             * 判据是"前四个能不能都解析成整数"，而不是数个数 —— 路径本身
             * 也可能长得像数字（少见但确实会），按"前四个是坐标"解更可预期。 */
            var numbers = new List<int>();
            string path = "";
            for (int i = index + 1; i < args.Length; i++)
            {
                string token = args[i];
                if (token.StartsWith("--", StringComparison.Ordinal)) break;   // 下一个开关，停
                if (numbers.Count < 4 && int.TryParse(token, out int number))
                {
                    numbers.Add(number);
                    continue;
                }
                path = token;
            }

            int x = numbers.Count == 4 ? numbers[0] : DefaultX;
            int y = numbers.Count == 4 ? numbers[1] : DefaultY;
            int w = numbers.Count == 4 ? numbers[2] : DefaultW;
            int h = numbers.Count == 4 ? numbers[3] : DefaultH;

            if (path.Length == 0)
            {
                path = Path.Combine(AppPaths.DataDir, "region-shot.png");
                lines.Add("没给输出路径，写到默认位置：" + path);
            }

            lines.Add($"矩形：x={x} y={y} w={w} h={h}（物理像素）");
            bool ok = RegionCaptureWindow.ShotRectToFile(x, y, w, h, path, out string detail);
            lines.Add(ok ? $"截屏成功：{detail}" : $"截屏失败：{detail}");

            if (ok)
            {
                lines.AddRange(SamplePixels(path));
                lines.Add("文件：" + path);
            }

            foreach (string line in lines) CoreLog.Info("region-shot: " + line);
            CoreLog.Flush();

            CliOutput.Report("Input Plus · 框选截图自检", "region-shot.txt",
                string.Join(Environment.NewLine, lines));
            return ok ? 0 : 2;
        }
        catch (Exception ex)
        {
            CoreLog.Error("--region-shot 异常", ex);
            CliOutput.Report("Input Plus · 框选截图自检", "region-shot.txt",
                "异常：" + ex + Environment.NewLine + string.Join(Environment.NewLine, lines));
            return 2;
        }
    }

    /// <summary>
    /// 像素抽样：中心 + 四角，再粗扫 200 个点统计颜色种类。
    ///
    /// 用 <see cref="Bitmap.GetPixel"/> 而不是 <c>LockBits</c> + 指针：
    /// 这里只要两百来个点，GetPixel 每次 ~1µs，总共不到 1 毫秒；
    /// 而指针那条路要给整个项目开 <c>AllowUnsafeBlocks</c>，
    /// 为了一次诊断命令把整个程序集变成"可以写 unsafe"不值得。
    /// </summary>
    private static List<string> SamplePixels(string path)
    {
        var lines = new List<string>();
        try
        {
            using var bmp = new Bitmap(path);
            lines.Add($"PNG 尺寸：{bmp.Width}×{bmp.Height}，{new FileInfo(path).Length} 字节");

            var points = new (string Name, int X, int Y)[]
            {
                ("左上", 0, 0),
                ("右上", Math.Max(0, bmp.Width - 1), 0),
                ("中心", bmp.Width / 2, bmp.Height / 2),
                ("左下", 0, Math.Max(0, bmp.Height - 1)),
                ("右下", Math.Max(0, bmp.Width - 1), Math.Max(0, bmp.Height - 1)),
            };

            var distinct = new HashSet<int>();
            foreach ((string name, int px, int py) in points)
            {
                int rgb = bmp.GetPixel(px, py).ToArgb() & 0xFFFFFF;
                distinct.Add(rgb);
                lines.Add($"  {name}({px},{py}) = #{rgb:X6}");
            }

            /* 粗扫：用两个互质的乘数走一遍，采样点分布比"每隔 N 像素"均匀。
             * 目的只是区分"整张纯色"和"有内容"，不需要精确统计。 */
            int sampled = 0;
            for (int i = 0; i < 200; i++)
            {
                int px = (int)((long)i * 7919 % Math.Max(1, bmp.Width));
                int py = (int)((long)i * 104729 % Math.Max(1, bmp.Height));
                distinct.Add(bmp.GetPixel(px, py).ToArgb() & 0xFFFFFF);
                sampled++;
            }

            lines.Add($"采样 {sampled} 个点，颜色种类 {distinct.Count}"
                      + "（1 = 整张纯色，通常是拍到了安全桌面/自己那层遮罩）");
        }
        catch (Exception ex)
        {
            lines.Add("像素抽样失败：" + ex.Message);
        }
        return lines;
    }
}
