using System;
using System.IO;
using System.Windows;
using System.Windows.Input;
using System.Windows.Media.Imaging;
using InputPlus.Core;
using InputPlus.Core.Qa;
using InputPlus.Core.Text;

namespace InputPlus.UI.Windows;

/// <summary>
/// 二维码窗：把一段文字生成二维码，能预览、复制图片、存 PNG。
///
/// ## 三个入口共用这一个窗
///
/// 横条 / 识别结果 / 译文三处都能进来（见 <see cref="BarGridWindow"/>、
/// <see cref="OcrResultWindow"/>、<see cref="TranslateWindow"/>）。**没有**加到
/// 横条的动作格里：横条每加一格都在挤，而"把这段文字变成图"是对结果的二次处理，
/// 跟结果窗同处更自然。
///
/// ## PNG 字节只生成一次
///
/// <see cref="QrCode.Encode"/> 的字节**同时**服务三件事：预览（转 BitmapSource）、
/// 复制图片、保存文件。不重新生成 —— 重新生成会拿到第二份字节，一旦两次参数不同
/// （比如像素数被夹过），用户看到的图和存下去的图就不是同一张。
/// </summary>
public partial class QrWindow : Window
{
    private readonly string _text;

    /// <summary>生成结果的字节；null = 生成失败（此时预览空着、两个按钮都禁用）。</summary>
    private readonly byte[]? _png;

    private readonly BitmapSource? _image;

    public QrWindow(string text)
    {
        _text = text ?? "";
        InitializeComponent();

        PreviewKeyDown += OnPreviewKeyDown;

        /* 模块数取 8 像素/模块这一档：窗口预览最大 320px，8 像素/模块下
         * 40 版本的 177 模块 = 1416px，缩到 320 后每个模块还有 1.8px，
         * 屏幕上仍能扫（再小就开始糊）。 */
        _png = QrCode.Encode(_text, out string error, out int modules, QrCode.DefaultPixelsPerModule);
        _image = _png != null ? QaNative.FrameFromBytes(_png) : null;

        SourceText.Text = _text;
        CharCountText.Text = $"{_text.Length} 字";

        if (_png == null || _image == null)
        {
            /* 失败时把话说清楚：这里**不是**"程序坏了"，而是"这段文字装不下"。
             * 空串/超长都走这条（<see cref="QrCode"/> 已经把它们翻成人话）。 */
            ModuleText.Text = "没有生成";
            Preview.Visibility = Visibility.Collapsed;
            CopyImageButton.IsEnabled = false;
            SaveButton.IsEnabled = false;
            StatusText.Text = error.Length > 0 ? error : "生成失败（没有图像数据）";
            CoreLog.Info($"二维码：未生成 / {_text.Length} 字 / {error}");
            return;
        }

        Preview.Source = _image;
        ModuleText.Text = $"{modules}×{modules} 模块 · "
                          + $"{_image.PixelWidth}×{_image.PixelHeight}px";
        StatusText.Text = "扫一扫即可打开这段文字；「复制图片」可以直接粘进聊天窗口。";
        /* 只记字数与模块数 —— **不记文字**：这里可能是地址、单号、身份证号。 */
        CoreLog.Info($"二维码：已生成 / {_text.Length} 字 / {modules} 模块 / {_png.Length} 字节");
    }

    // ── 交互 ──

    private void OnPreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Escape)
        {
            e.Handled = true;
            Close();
        }
    }

    private void OnCopyImage(object sender, RoutedEventArgs e)
    {
        try
        {
            if (_image == null)
            {
                StatusText.Text = "没有可复制的图片";
                return;
            }
            /* 走项目门面，**不要**直连 System.Windows.Clipboard ——
             * 自检有一条源码级门禁专门抓这个（见 SelfTest 的剪贴板护栏）。 */
            ClipboardAccess.SetImage(_image);
            StatusText.Text = "图片已复制到剪贴板 — 到聊天窗口按 Ctrl+V 即可";
        }
        catch (Exception ex)
        {
            CoreLog.Swallow(ex, "复制二维码图片");
            StatusText.Text = "复制失败：" + ex.Message;
        }
    }

    private void OnSave(object sender, RoutedEventArgs e)
    {
        try
        {
            if (_png == null)
            {
                StatusText.Text = "没有可保存的图片";
                return;
            }

            var dialog = new Microsoft.Win32.SaveFileDialog
            {
                Title = "保存二维码",
                Filter = "PNG 图片|*.png",
                DefaultExt = ".png",
                AddExtension = true,
                FileName = "二维码.png",
            };
            if (dialog.ShowDialog(this) != true) return;

            /* 直接写生成时的字节，**不重新编码**：预览、复制、落盘必须是同一张图。
             * 也不加 .tmp 中转：这是一次性的用户文件，写到一半失败时用户会自己重存，
             * 而 .tmp + Move 那套是给"程序自己回头还要读"的文件（设置、图标覆盖表）用的。 */
            File.WriteAllBytes(dialog.FileName, _png);
            StatusText.Text = $"已保存：{dialog.FileName}（{_png.Length} 字节）";
            CoreLog.Info($"二维码：已保存 / {new FileInfo(dialog.FileName).Length} 字节");
        }
        catch (Exception ex)
        {
            CoreLog.Swallow(ex, "保存二维码");
            StatusText.Text = "保存失败：" + ex.Message;
        }
    }

    private void OnCloseClick(object sender, RoutedEventArgs e) => Close();
}
