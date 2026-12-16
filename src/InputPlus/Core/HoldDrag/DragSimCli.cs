using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text;
using InputPlus.HoldDrag;

namespace InputPlus.Core.HoldDrag;

/// <summary>一次脚本回放的结果：成功时 <see cref="Report"/> 是完整报告，失败时 <see cref="Error"/> 说清哪一行哪里不对。</summary>
internal sealed record DragSimResult(string Report, int ExitCode, string Error);

/// <summary>
/// `--drag-sim` 的纯契约：把一段文本脚本翻译成对真实 <see cref="DragController"/> 的
/// 指针事件序列，并把每一步的相位 / 效果 / 提交矩形排成固定格式的文本。
///
/// 脚本方言（每行一个命令，空白分隔，`#` 起注释，空行忽略）：
///   screen &lt;w&gt; &lt;h&gt; &lt;dpi&gt;             合成单显示器（Bounds = WorkArea = (0,0,w,h)）
///   window &lt;x&gt; &lt;y&gt; &lt;w&gt; &lt;h&gt; [标题…]  按下用的窗口矩形（windowId 固定为 1）与可选标题
///   down &lt;x&gt; &lt;y&gt; &lt;tUs&gt;               PointerDown(1, window, (x,y), tUs, title: 当前标题)
///   move &lt;x&gt; &lt;y&gt; &lt;tUs&gt;               PointerMove((x,y), tUs)
///   tick &lt;tUs&gt;                         Tick(tUs)
///   wheel &lt;delta&gt; &lt;tUs&gt;                PointerWheel(delta, tUs)
///   up &lt;x&gt; &lt;y&gt; &lt;tUs&gt;                 PointerUp((x,y), tUs)（只返回提交矩形，效果列记 None）
///
/// 输出每行：`&lt;序号&gt; &lt;动词&gt; phase=&lt;DragPhase&gt; effects=&lt;Effect,Effect|None&gt; committed=&lt;x,y,w,h&gt;`，
/// 末尾一行 `--- drag-sim: steps=&lt;n&gt; final-phase=&lt;…&gt;`；行尾一律 CRLF（与既有 golden 同），
/// 坐标定长 1 位小数、InvariantCulture，避免浮点尾噪与区域设置差异。
/// 设置类命令（screen / window）不碰控制器，不产生输出行也不计入 steps。
/// </summary>
internal static class DragSimCliContract
{
    public const string Flag = "--drag-sim";
    public const int ExitOk = 0;
    public const int ExitBadScript = 1;
    public const int ExitUsage = 2;

    private const string NewLine = "\r\n";

    public static DragSimResult Build(string? scriptText)
    {
        string text = (scriptText ?? string.Empty).Replace("\r\n", "\n").Replace('\r', '\n');
        string[] lines = text.Split('\n');
        StringBuilder report = new();
        DesktopSnapshot? snapshot = null;
        DragController? controller = null;
        Rect windowRect = default;
        bool hasWindow = false;
        string? title = null;
        int steps = 0;

        for (int i = 0; i < lines.Length; i++)
        {
            int lineNo = i + 1;
            string raw = lines[i];
            int comment = raw.IndexOf('#');
            if (comment >= 0) raw = raw.Substring(0, comment);
            raw = raw.Trim();
            if (raw.Length == 0) continue;

            string[] tok = raw.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
            string verb = tok[0];

            switch (verb)
            {
                case "screen":
                {
                    if (snapshot is not null || controller is not null)
                    {
                        return Bad(lineNo, "screen 只能出现一次，且必须在 down 之前");
                    }
                    if (tok.Length != 4)
                    {
                        return Bad(lineNo, "screen 需要 w h dpi 三个参数");
                    }
                    if (!TryDouble(tok[1], out double w) || !TryDouble(tok[2], out double h) || !TryInt(tok[3], out int dpi))
                    {
                        return Bad(lineNo, "screen 的参数不是数字");
                    }
                    if (w <= 0.0 || h <= 0.0 || dpi <= 0)
                    {
                        return Bad(lineNo, "screen 的宽、高与 DPI 必须大于 0");
                    }
                    Rect bounds = new(0.0, 0.0, w, h);
                    snapshot = new DesktopSnapshot(new[] { new MonitorInfo(bounds, bounds, dpi) });
                    break;
                }
                case "window":
                {
                    if (tok.Length < 5)
                    {
                        return Bad(lineNo, "window 需要 x y w h 四个参数");
                    }
                    if (!TryDouble(tok[1], out double x) || !TryDouble(tok[2], out double y)
                        || !TryDouble(tok[3], out double w) || !TryDouble(tok[4], out double h))
                    {
                        return Bad(lineNo, "window 的参数不是数字");
                    }
                    if (w <= 0.0 || h <= 0.0)
                    {
                        return Bad(lineNo, "window 的宽、高必须大于 0");
                    }
                    windowRect = new Rect(x, y, w, h);
                    hasWindow = true;
                    title = tok.Length > 5 ? string.Join(" ", tok, 5, tok.Length - 5) : null;
                    break;
                }
                case "down":
                {
                    if (snapshot is null) return Bad(lineNo, "down 之前缺 screen");
                    if (!hasWindow) return Bad(lineNo, "down 之前缺 window");
                    if (tok.Length != 4) return Bad(lineNo, "down 需要 x y tUs 三个参数");
                    if (!TryDouble(tok[1], out double x) || !TryDouble(tok[2], out double y) || !TryLong(tok[3], out long atUs))
                    {
                        return Bad(lineNo, "down 的参数不是数字");
                    }
                    controller ??= new DragController(snapshot);
                    DragStep step = controller.PointerDown(1L, windowRect, new PointD(x, y), atUs, title: title);
                    steps++;
                    AppendStep(report, steps, verb, controller.Phase, step.Effects, controller.CommittedRect);
                    break;
                }
                case "move":
                {
                    if (controller is null) return Bad(lineNo, "move 之前缺 down");
                    if (tok.Length != 4) return Bad(lineNo, "move 需要 x y tUs 三个参数");
                    if (!TryDouble(tok[1], out double x) || !TryDouble(tok[2], out double y) || !TryLong(tok[3], out long atUs))
                    {
                        return Bad(lineNo, "move 的参数不是数字");
                    }
                    DragStep step = controller.PointerMove(new PointD(x, y), atUs);
                    steps++;
                    AppendStep(report, steps, verb, controller.Phase, step.Effects, controller.CommittedRect);
                    break;
                }
                case "tick":
                {
                    if (controller is null) return Bad(lineNo, "tick 之前缺 down");
                    if (tok.Length != 2) return Bad(lineNo, "tick 需要 tUs 一个参数");
                    if (!TryLong(tok[1], out long atUs)) return Bad(lineNo, "tick 的参数不是数字");
                    DragStep step = controller.Tick(atUs);
                    steps++;
                    AppendStep(report, steps, verb, controller.Phase, step.Effects, controller.CommittedRect);
                    break;
                }
                case "wheel":
                {
                    if (controller is null) return Bad(lineNo, "wheel 之前缺 down");
                    if (tok.Length != 3) return Bad(lineNo, "wheel 需要 delta tUs 两个参数");
                    if (!TryInt(tok[1], out int delta) || !TryLong(tok[2], out long atUs))
                    {
                        return Bad(lineNo, "wheel 的参数不是数字");
                    }
                    DragStep step = controller.PointerWheel(delta, atUs);
                    steps++;
                    AppendStep(report, steps, verb, controller.Phase, step.Effects, controller.CommittedRect);
                    break;
                }
                case "up":
                {
                    if (controller is null) return Bad(lineNo, "up 之前缺 down");
                    if (tok.Length != 4) return Bad(lineNo, "up 需要 x y tUs 三个参数");
                    if (!TryDouble(tok[1], out double x) || !TryDouble(tok[2], out double y) || !TryLong(tok[3], out long atUs))
                    {
                        return Bad(lineNo, "up 的参数不是数字");
                    }
                    Rect committed = controller.PointerUp(new PointD(x, y), atUs);
                    steps++;
                    AppendStep(report, steps, verb, controller.Phase, null, committed);
                    break;
                }
                default:
                    return Bad(lineNo, $"未知动词「{verb}」");
            }
        }

        DragPhase finalPhase = controller?.Phase ?? DragPhase.Idle;
        report.Append("--- drag-sim: steps=").Append(steps.ToString(CultureInfo.InvariantCulture))
              .Append(" final-phase=").Append(finalPhase.ToString()).Append(NewLine);
        return new DragSimResult(report.ToString(), ExitOk, string.Empty);
    }

    private static DragSimResult Bad(int lineNo, string reason) =>
        new(string.Empty, ExitBadScript,
            "第 " + lineNo.ToString(CultureInfo.InvariantCulture) + " 行：" + reason);

    private static void AppendStep(
        StringBuilder report, int seq, string verb, DragPhase phase, IReadOnlyList<DragEffect>? effects, Rect committed)
    {
        report.Append(seq.ToString(CultureInfo.InvariantCulture)).Append(' ').Append(verb)
              .Append(" phase=").Append(phase.ToString())
              .Append(" effects=").Append(FormatEffects(effects))
              .Append(" committed=").Append(Num(committed.X)).Append(',').Append(Num(committed.Y))
              .Append(',').Append(Num(committed.Width)).Append(',').Append(Num(committed.Height))
              .Append(NewLine);
    }

    private static string FormatEffects(IReadOnlyList<DragEffect>? effects)
    {
        if (effects is null || effects.Count == 0) return "None";
        StringBuilder sb = new();
        for (int i = 0; i < effects.Count; i++)
        {
            if (i > 0) sb.Append(',');
            sb.Append(effects[i].ToString());
        }
        return sb.Length == 0 ? "None" : sb.ToString();
    }

    private static string Num(double value)
    {
        double rounded = Math.Round(value, 1, MidpointRounding.AwayFromZero);
        if (rounded == 0.0) rounded = 0.0; // 不输出 -0.0
        return rounded.ToString("0.0", CultureInfo.InvariantCulture);
    }

    private static bool TryDouble(string token, out double value) =>
        double.TryParse(token, NumberStyles.Float, CultureInfo.InvariantCulture, out value) && double.IsFinite(value);

    private static bool TryInt(string token, out int value) =>
        int.TryParse(token, NumberStyles.Integer, CultureInfo.InvariantCulture, out value);

    private static bool TryLong(string token, out long value) =>
        long.TryParse(token, NumberStyles.Integer, CultureInfo.InvariantCulture, out value);
}

/// <summary>
/// `--drag-sim` 的薄壳：解析参数（脚本路径 + 可选 `--out`）→ 读脚本 → 交给纯契约
/// <see cref="DragSimCliContract.Build"/> 排版 → 标准输出（+ 可选落盘）。
/// 不读设置、不碰 <c>AppPaths.DataDir</c>、不发输入、不建窗口。
/// </summary>
internal static class DragSimCli
{
    public static int Run(string[] args)
    {
        args ??= Array.Empty<string>();
        string? scriptPath = null;
        string? outPath = null;
        for (int i = 0; i < args.Length; i++)
        {
            string a = args[i] ?? string.Empty;
            if (a.Equals(DragSimCliContract.Flag, StringComparison.OrdinalIgnoreCase))
            {
                if (!TryNext(args, ref i, out string value)) return Usage("缺少脚本路径");
                scriptPath = value;
            }
            else if (a.Equals("--out", StringComparison.OrdinalIgnoreCase))
            {
                if (!TryNext(args, ref i, out string value)) return Usage("--out 缺少文件名");
                outPath = value;
            }
        }
        if (scriptPath is null) return Usage("缺少脚本路径");

        string scriptText;
        try
        {
            scriptText = File.ReadAllText(scriptPath, Encoding.UTF8);
        }
        catch (Exception ex)
        {
            return Usage("读不到脚本文件：" + ex.Message);
        }

        DragSimResult result = DragSimCliContract.Build(scriptText);
        if (result.ExitCode != DragSimCliContract.ExitOk)
        {
            Console.Error.WriteLine(DragSimCliContract.Flag + ": " + result.Error);
            return result.ExitCode;
        }

        Console.Out.Write(result.Report);
        if (!string.IsNullOrEmpty(outPath))
        {
            try
            {
                File.WriteAllText(outPath, result.Report, new UTF8Encoding(false));
            }
            catch
            {
                // 写不出报告文件不影响结论：标准输出已经有了。
            }
        }
        return DragSimCliContract.ExitOk;
    }

    private static bool TryNext(string[] args, ref int index, out string value)
    {
        value = string.Empty;
        if (index + 1 >= args.Length) return false;
        string next = args[index + 1] ?? string.Empty;
        if (next.Length == 0 || next.StartsWith("--", StringComparison.Ordinal)) return false;
        value = next;
        index++;
        return true;
    }

    private static int Usage(string reason)
    {
        Console.Error.WriteLine(DragSimCliContract.Flag + ": " + reason + "；用法：--drag-sim <脚本> [--out <文件>]");
        return DragSimCliContract.ExitUsage;
    }
}
