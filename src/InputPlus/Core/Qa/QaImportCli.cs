using System;
using System.Collections.Generic;
using InputPlus.Core.Settings;

namespace InputPlus.Core.Qa;

/// <summary>
/// <c>--qa-import [--apply]</c>：命令行版的 Quick Achieve 迁移。
///
/// 不带 <c>--apply</c> 时**只打印预览就退出**（只读，一个字都不写）——
/// 这一条是刻意设计的：脚本/验收想先看清"能搬几家、几个图标"再决定，
/// 而迁移是不可逆的覆盖风险，不该由一条命令默默做完。
///
/// ## 报告里绝不出现凭据值
///
/// 只报"识别 3 家凭据（百度云、腾讯云、有道）"这种。理由和 <see cref="QaImport"/> 一样：
/// 报告会进日志、会被贴进 issue，而 API Key 一旦出现在那里就只能去重新申请。
///
/// ## 为什么不传 <c>qa</c> 给预览
///
/// 预览那一步用当前设置来判断"本机已经配过哪几家"（已配的不默认勾选）。
/// 所以 <c>--apply</c> 时会先 <see cref="SettingsStore.Load"/> 再预览；
/// 只打印预览时也照样读一次设置 —— 否则报出来的"要不要迁"和真实应用时的
/// 选择会不一致，而这正是用户最容易误判的地方。
/// </summary>
public static class QaImportCli
{
    /// <summary>入口。<paramref name="args"/> 是完整命令行（不含 exe 名）。</summary>
    public static int Run(string[] args)
    {
        bool apply = CliFlags.Has(args, "--apply");
        /* 也认 `--qa-import=<目录>`：换机器/测试时源目录不一定在默认位置。 */
        string sourceDir = CliFlags.ValueOf(args, "--qa-import") ?? "";

        var lines = new List<string>();
        try
        {
            AppSettings settings = SettingsStore.Load();

            QaImportPreview preview = QaImport.Preview(sourceDir, settings.Qa);
            lines.Add("=== 预览 ===");
            lines.Add(preview.Summary());
            lines.Add("");
            lines.Add($"识别引擎：{preview.OcrCredentials.Count} 家有凭据");
            foreach (QaCredRow row in preview.OcrCredentials)
            {
                lines.Add($"  · {row.EngineName}（{(row.AlreadySet ? "本机已配置，默认不覆盖" : "未配置")}）");
            }
            lines.Add($"翻译引擎：{preview.TransCredentials.Count} 家有凭据");
            foreach (QaCredRow row in preview.TransCredentials)
            {
                lines.Add($"  · {row.EngineName}（{(row.AlreadySet ? "本机已配置，默认不覆盖" : "未配置")}）");
            }
            lines.Add($"图标：{preview.IconCount} 个" + (preview.IconsDir.Length > 0 ? "（" + preview.IconsDir + "）" : ""));
            lines.Add(preview.HasWechatOcr
                ? $"微信 OCR 组件：在（{preview.WechatOcrDir}）"
                : "微信 OCR 组件：不在（识别中文截图最准的那家会不可用）");
            lines.Add(preview.SourceHasPassword
                ? "源配置里有备份密码 —— 那是 Quick Achieve 自己的密码，**不迁移**"
                : "源配置里没有备份密码");

            if (!preview.Ok)
            {
                CoreLog.Warn("--qa-import 预览失败：" + preview.Error);
                Report(lines);
                return 2;
            }

            if (!apply)
            {
                lines.Add("");
                lines.Add("（只预览：没有写任何文件。要真正迁移，加 --apply）");
                CoreLog.Info("--qa-import 预览完成（未应用）");
                Report(lines);
                return 0;
            }

            /* 应用：默认勾选规则来自预览（本机已配置的不勾）—— 命令行没有逐项勾选
             * 的交互，所以"不动已配置的那些"就是最安全的默认。 */
            QaImportResult result = QaImport.Apply(preview, settings.Qa,
                () => SettingsStore.Save(settings));

            lines.Add("");
            lines.Add("=== 结果 ===");
            lines.Add(result.Describe());
            if (result.Ok)
            {
                CoreLog.Info("--qa-import 已应用：" + result.Describe());
                Report(lines);
                return 0;
            }

            CoreLog.Warn("--qa-import 应用失败：" + result.Error);
            Report(lines);
            return 2;
        }
        catch (Exception ex)
        {
            CoreLog.Error("--qa-import 异常", ex);
            lines.Add("异常：" + ex.Message);
            Report(lines);
            return 2;
        }
    }

    private static void Report(List<string> lines)
    {
        string text = string.Join(Environment.NewLine, lines);
        foreach (string line in lines) CoreLog.Info("qa-import: " + line);
        CoreLog.Flush();
        CliOutput.Report("Input Plus · Quick Achieve 迁移", "qa-import.txt", text);
    }
}
