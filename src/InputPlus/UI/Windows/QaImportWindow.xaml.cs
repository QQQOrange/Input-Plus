using System;
using System.Collections.Generic;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using InputPlus.Core;
using InputPlus.Core.Qa;
using InputPlus.Core.Settings;

namespace InputPlus.UI.Windows;

/// <summary>
/// Quick Achieve 迁移的预览窗：列出"能搬什么"，让用户逐项勾选，再执行。
///
/// ## 为什么必须有这一步
///
/// 迁移会写设置、会往磁盘上拷目录（图标 / 微信 OCR 组件），而且是**不可逆**的
/// 覆盖风险。直接一键搬的话，用户既不知道搬了几家引擎，也不知道本机已有的 Key
/// 会不会被旧 Key 冲掉 —— 而"迁移之后某家引擎突然报 401"是没法自己查的。
///
/// ## 这一窗里**没有**任何凭据值
///
/// 只有"哪几家有凭据 / 本机是否已配置"。哪怕打码的前四位也不显示：
/// 截图、录屏、贴群里的时候没人会去打码。
///
/// ## 默认勾选规则
///
/// 本机已经填过同 id 的不勾（<see cref="QaCredRow.AlreadySet"/>），
/// 其余都勾。用户想覆盖就自己点一下 —— 那是明确意图。
/// </summary>
public partial class QaImportWindow : Window
{
    private readonly AppHost _host;

    /// <summary>勾选框 ↔ 那一行凭据。按列表顺序存，应用时按这个顺序读回勾选状态。</summary>
    private readonly List<(QaCredRow Row, CheckBox Box)> _boxes = new();

    private QaImportPreview? _preview;

    public QaImportWindow(AppHost host)
    {
        _host = host ?? throw new ArgumentNullException(nameof(host));
        InitializeComponent();

        ApplyButton.IsEnabled = false;
        SummaryText.Text = "正在读取 Quick Achieve 的数据…";
        Loaded += (_, _) => LoadPreview();
    }

    private QaSettings Settings => _host.Settings.Qa;

    private void LoadPreview()
    {
        try
        {
            QaImportPreview preview = QaImport.Preview(QaImport.DefaultSourceDir, Settings);
            _preview = preview;

            if (!preview.Ok)
            {
                SummaryText.Text = preview.Error;
                StatusText.Text = "找不到源数据，没法迁移。装过 Quick Achieve 的机器上它应该在 "
                                  + QaImport.DefaultSourceDir;
                CoreLog.Info("迁移预览失败：" + preview.Error);
                return;
            }

            SummaryText.Text = "源目录：" + preview.SourceDir;
            BuildRows(preview);

            InfoText.Text = $"图标 {preview.IconCount} 个"
                            + (preview.HasWechatOcr ? "；微信 OCR 组件在（会一起搬过来）" : "；没有微信 OCR 组件")
                            + (preview.SourceHasPassword ? "；源配置里有备份密码 —— 那是 Quick Achieve 自己的密码，**不迁移**" : "");

            ApplyButton.IsEnabled = _boxes.Count > 0 || preview.IconCount > 0 || preview.HasWechatOcr;
            if (!ApplyButton.IsEnabled)
            {
                StatusText.Text = "没有可迁移的内容（源配置里没有凭据、没有图标、也没有微信 OCR 组件）";
            }

            CoreLog.Info("迁移预览：" + preview.Summary());
        }
        catch (Exception ex)
        {
            CoreLog.Error("读取迁移预览失败", ex);
            SummaryText.Text = "读取失败：" + ex.Message;
        }
    }

    private void BuildRows(QaImportPreview preview)
    {
        CredHost.Children.Clear();
        _boxes.Clear();

        AddGroup("识别引擎");
        foreach (QaCredRow row in preview.OcrCredentials) AddRow(row);

        AddGroup("翻译引擎");
        foreach (QaCredRow row in preview.TransCredentials) AddRow(row);
    }

    private void AddGroup(string title)
    {
        CredHost.Children.Add(new TextBlock
        {
            Text = title,
            FontSize = 12,
            FontWeight = FontWeights.SemiBold,
            Margin = new Thickness(0, 8, 0, 4),
            Foreground = ResBrush("Brush.OverlayTextTertiary", Color.FromRgb(0x8A, 0x90, 0x9A)),
        });
    }

    private void AddRow(QaCredRow row)
    {
        var box = new CheckBox
        {
            /* 显示名 + "本机已有/未配置"。**不显示 key 本身**，连打码的都不要。 */
            Content = row.ToString(),
            FontSize = 12,
            Margin = new Thickness(0, 2, 0, 2),
            IsChecked = row.Selected,
            Foreground = ResBrush("Brush.OverlayText", Colors.White),
            VerticalContentAlignment = VerticalAlignment.Center,
        };
        CredHost.Children.Add(box);
        _boxes.Add((row, box));
    }

    private Brush ResBrush(string key, Color fallback)
    {
        try { if (TryFindResource(key) is Brush b) return b; }
        catch (Exception ex) { CoreLog.Swallow(ex, "取主题画刷 " + key); }
        var solid = new SolidColorBrush(fallback);
        solid.Freeze();
        return solid;
    }

    private void OnApply(object sender, RoutedEventArgs e)
    {
        if (_preview == null || !_preview.Ok) return;

        try
        {
            /* 把界面上的勾选状态写回预览里的行，再交给 QaImport.Apply。
             * Apply 会**重新读一次源**（预览里刻意不存凭据值，存了就有泄漏风险）。 */
            foreach ((QaCredRow row, CheckBox box) in _boxes)
            {
                row.Selected = box.IsChecked == true;
            }

            ApplyButton.IsEnabled = false;
            StatusText.Text = "正在迁移…";

            QaImportResult result = QaImport.Apply(
                _preview, Settings, () => SettingsStore.RequestSave(_host.Settings));

            if (!result.Ok)
            {
                StatusText.Text = result.Describe();
                ApplyButton.IsEnabled = true;
                CoreLog.Warn("迁移失败：" + result.Error);
                return;
            }

            StatusText.Text = result.Describe();
            _host.Notify(result.Describe());

            /* 图标 / 微信组件刚搬进来，横条的图标缓存全是旧的吗？
             * 不 —— 但缓存里可能存着"解不出来 → 字母徽标"的结果，
             * 那是按文件名缓存的，文件现在才出现，不清就永远显示徽标。 */
            Core.Bar.BarCatalog.ClearIconCache();
            _host.RefreshBar();

            Close();
        }
        catch (Exception ex)
        {
            CoreLog.Error("应用迁移失败", ex);
            StatusText.Text = "迁移失败：" + ex.Message;
            ApplyButton.IsEnabled = true;
        }
    }

    private void OnCancel(object sender, RoutedEventArgs e) => Close();
}
