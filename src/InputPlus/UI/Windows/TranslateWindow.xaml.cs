using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;
using InputPlus.Core;
using InputPlus.Core.Qa;
using InputPlus.Core.Text;

namespace InputPlus.UI.Windows;

/// <summary>
/// 翻译窗：上方只读原文、下方可编辑译文、中间一行忙碌态 + 取消。
///
/// ## 「进度」是怎么来的：**分段，不是流式**
///
/// ABI 里只有阻塞式的 <c>ipqa_translate</c>（全段翻完才返回），没有 SSE / 增量回调。
/// 所以这里**不做**逐字滚出来的假动画 —— 伪造流式只会让用户以为"翻译是实时的"，
/// 然后在网络慢时对着半句话等半天。
///
/// 真正做的事情是 <see cref="TranslateSegments"/> 那套：长文按**空行 → 句末标点 → 硬切**
/// 切段，逐段请求，每段回来就追加，顶部显示「第 3/7 段」。
/// 这不是伪造：7 段就是 7 次真请求，第 3 段的译文是真的翻完了。
///
/// ## 失败了怎么办：**保留原文 + 标红，其余照常**
///
/// 一段失败就整篇丢弃是最糟的选择 —— 用户等了两分钟，只得到一句"失败"，
/// 而那 6 段本来已经好了。所以：
///   · 单段**重试一次**（网络抖动很常见），仍失败才标红；
///   · 失败的那一段把**原文**留在原位、红色，用户能看出"这段没翻"而不是"这段翻成了中文"；
///   · 其余段照常追加，最终状态里写清"几段没翻成"。
///
/// ## 「取消」的语义
///
/// 它**只是不再请求后续段**：当前那次 HTTP 请求断不掉（Rust 侧没有取消通道），
/// 请求会自己跑完、结果被丢掉。**已经翻好的段留在窗口里**，不擦掉 ——
/// 用户点取消是为了"别等了"，不是为了"把已经拿到的也扔掉"。
/// 靠 <see cref="_round"/> 自增让回来的那次结果作废。
/// </summary>
public partial class TranslateWindow : Window
{
    private readonly AppHost _host;
    private readonly string _source;

    /// <summary>
    /// 轮次号。取消 / 重新翻译之后，旧那次的 <c>await</c> 回来时轮次号已经变了，
    /// 于是它的结果被丢弃 —— 这是**没有真取消通道时唯一正确的做法**。
    /// </summary>
    private int _round;

    private bool _busy;

    /// <summary>失败段的颜色（暖红，在深色卡片上不刺眼但一眼能认出"这段不一样"）。</summary>
    private static readonly Brush FailBrush = CreateFailBrush();

    /// <summary>译文文档里那唯一一个段落（分段译文是往它里面追加 Run，不是每段一个段落）。</summary>
    private Paragraph? _resultParagraph;

    /// <summary>目标语言下拉项（代码 → 显示名）。</summary>
    private static readonly (string Code, string Label)[] Languages =
    {
        ("zh", "中文"),
        ("en", "英语"),
        ("ja", "日语"),
        ("ko", "韩语"),
        ("fr", "法语"),
        ("de", "德语"),
        ("ru", "俄语"),
        ("es", "西班牙语"),
    };

    public TranslateWindow(AppHost host, string text)
    {
        _host = host ?? throw new ArgumentNullException(nameof(host));
        _source = text ?? "";
        InitializeComponent();

        SourceText.Text = _source;
        ResetResult();
        PreviewKeyDown += OnPreviewKeyDown;
        Loaded += (_, _) => _ = RunAsync();
    }

    private QaSettings Settings => _host.Settings.Qa;

    private static Brush CreateFailBrush()
    {
        var brush = new SolidColorBrush(Color.FromRgb(0xFF, 0x7A, 0x7A));
        brush.Freeze();   /* 冻结：跨线程/跨次重绘都安全，也不用每次新建 */
        return brush;
    }

    // ── 主流程 ──

    private async Task RunAsync()
    {
        if (_busy) return;
        int round = ++_round;
        _busy = true;

        try
        {
            FillCombosIfNeeded();
            ResetResult();
            SetBusy(true, "翻译中…");

            List<TranslateSegment> segments = TranslateSegments.Split(_source);
            if (segments.Count == 0)
            {
                SetStatus("没有要翻译的文字");
                return;
            }

            /* 计时器在这里起：它量的是"用户点下去到全部回来"的整段体验。
             * 分段之后单段耗时已经不能代表用户的等待了（7 段就是 7 次网络往返）。 */
            var total = Stopwatch.StartNew();
            int ok = 0;
            int failed = 0;
            int outChars = 0;

            for (int i = 0; i < segments.Count; i++)
            {
                if (round != _round)
                {
                    CoreLog.Info($"翻译：已取消，停在分段 {i}/{segments.Count}");
                    return;
                }

                TranslateSegment segment = segments[i];
                if (segments.Count > 1) SetStatus($"第 {i + 1}/{segments.Count} 段 · 翻译中…");

                TransOutcome outcome = await TranslateOnceAsync(segment.Text).ConfigureAwait(true);
                if (round != _round) return;      // 期间被取消/重跑了，这次结果作废

                if (!outcome.Ok)
                {
                    /* 单段重试一次：网络抖动、引擎偶发 5xx 很常见，而重试一段的代价
                     * 远小于让用户自己再点一次「重新翻译」（那会把前面翻好的全丢）。 */
                    CoreLog.Info($"翻译：第 {i + 1}/{segments.Count} 段失败，重试一次（{outcome.Error}）");
                    outcome = await TranslateOnceAsync(segment.Text).ConfigureAwait(true);
                    if (round != _round) return;
                }

                if (outcome.Ok)
                {
                    AppendResult(outcome.Text, null);
                    ok++;
                    outChars += outcome.Text.Length;
                }
                else
                {
                    /* 失败段保留**原文**并标红：用户要能一眼看出"这段没翻"，
                     * 而不是把原文当译文读走。 */
                    AppendResult(segment.Text, FailBrush);
                    failed++;
                    outChars += segment.Text.Length;
                }
                AppendBreak(segment.Tail);
            }

            total.Stop();
            string secs = (total.ElapsedMilliseconds / 1000.0).ToString("0.0");

            if (failed == 0)
            {
                SetStatus(segments.Count > 1
                    ? $"完成 · {segments.Count} 段 · {secs}s · {outChars} 字"
                    : $"完成 · {secs}s · {outChars} 字");
            }
            else
            {
                SetStatus($"完成（{failed} 段没翻成，已保留原文并标红）· "
                          + $"{segments.Count} 段 · {secs}s");
            }

            /* 日志只记引擎 / 段数 / 字数 / 耗时，**不记原文、不记译文**：
             * 用户翻的可能是合同、私人邮件。 */
            CoreLog.Info(segments.Count > 1
                ? $"翻译完成：{Settings.TransEngine} → {Settings.TransTo} / "
                  + $"分段 {segments.Count} 段、成功 {ok}、失败 {failed} / {outChars} 字 / "
                  + $"{total.ElapsedMilliseconds}ms"
                : $"翻译完成：{Settings.TransEngine} → {Settings.TransTo} / "
                  + $"{outChars} 字 / {total.ElapsedMilliseconds}ms");
        }
        catch (Exception ex)
        {
            CoreLog.Error("翻译执行失败", ex);
            if (round == _round) SetStatus("翻译失败：" + ex.Message);
        }
        finally
        {
            _busy = false;
            if (round == _round) SetBusy(false, null);
        }
    }

    /// <summary>
    /// 翻一段。**同步阻塞的调用必须在后台线程** —— 一次网络翻译几百毫秒到几秒，
    /// 在 UI 线程上就是整个窗口卡住（连"取消"都点不到）。
    /// </summary>
    private Task<TransOutcome> TranslateOnceAsync(string text)
        => Task.Run(() => QaNative.Translate(text, Settings.BuildTransReq()));

    // ── 译文文档 ──

    /// <summary>
    /// 清空译文并建好那唯一一个段落。
    /// 为什么不是每段一个 <see cref="Paragraph"/>：段落之间会固定带行距，
    /// 而"同一段话被切成两句"的两段译文之间**不该有**行距 —— 版式会散。
    /// 所以整篇只有一个段落，段与段之间靠 <see cref="AppendBreak"/> 追加分隔。
    /// </summary>
    private void ResetResult()
    {
        ResultText.Document.Blocks.Clear();
        _resultParagraph = new Paragraph { Margin = new Thickness(0) };
        ResultText.Document.Blocks.Add(_resultParagraph);
    }

    /// <summary>往译文里追加一段文字（<paramref name="brush"/> 非空时用它着色）。</summary>
    private void AppendResult(string text, Brush? brush)
    {
        if (_resultParagraph == null) ResetResult();
        var run = new Run(text ?? "");
        if (brush != null) run.Foreground = brush;
        _resultParagraph!.Inlines.Add(run);
    }

    /// <summary>追加段间分隔。空行用两个换行，行内换行用一个（见 <see cref="SegmentBreak"/>）。</summary>
    private void AppendBreak(SegmentBreak tail)
    {
        switch (tail)
        {
            case SegmentBreak.Paragraph:
                AppendResult("\n\n", null);
                break;
            case SegmentBreak.Line:
                AppendResult("\n", null);
                break;
            default:
                break;   /* None：什么都不加，句子直接接上 */
        }
    }

    /// <summary>取出整篇译文的纯文本（复制、替换原文、生成二维码都用它）。</summary>
    private string GetResultText()
    {
        var range = new TextRange(ResultText.Document.ContentStart, ResultText.Document.ContentEnd);
        /* WPF 的 TextRange 把换行给成 "\r\n"，末尾还总多一个 —— 复制出去时
         * 那一个多余的空行会让用户以为"复制多了"。统一成 "\n" 并去掉尾部空行。 */
        return (range.Text ?? "").Replace("\r\n", "\n").TrimEnd('\n');
    }

    private bool _combosFilled;

    private void FillCombosIfNeeded()
    {
        if (_combosFilled) return;
        _combosFilled = true;

        // 引擎：注册表里那几家；注册表读不到（dll 缺失）时至少留当前选中项。
        List<QaEngineInfo> engines = QaNative.GetTransEngines();
        EngineCombo.Items.Clear();
        string current = Settings.TransEngine;
        foreach (QaEngineInfo info in engines)
        {
            var item = new ComboBoxItem
            {
                Content = info.Name.Length > 0 ? info.Name : info.Id,
                Tag = info.Id,
            };
            EngineCombo.Items.Add(item);
            if (string.Equals(info.Id, current, StringComparison.OrdinalIgnoreCase)) EngineCombo.SelectedItem = item;
        }
        if (EngineCombo.Items.Count == 0)
        {
            EngineCombo.Items.Add(new ComboBoxItem { Content = current, Tag = current });
        }
        if (EngineCombo.SelectedItem == null) EngineCombo.SelectedIndex = 0;

        // 目标语言
        LangCombo.Items.Clear();
        foreach ((string code, string label) in Languages)
        {
            var item = new ComboBoxItem { Content = label, Tag = code };
            LangCombo.Items.Add(item);
            if (string.Equals(code, Settings.TransTo, StringComparison.OrdinalIgnoreCase)) LangCombo.SelectedItem = item;
        }
        if (LangCombo.SelectedItem == null && LangCombo.Items.Count > 0) LangCombo.SelectedIndex = 0;

        /* 用户在下拉框里改的**立刻写回设置**：翻译窗是一次性的、关掉就没了，
         * 不在关窗时统一保存 —— 那样用户改完直接关窗，改动就丢了（而且没有任何提示）。 */
        EngineCombo.SelectionChanged += (_, _) =>
        {
            if (EngineCombo.SelectedItem is ComboBoxItem it && it.Tag is string id && id.Length > 0)
            {
                Settings.TransEngine = id;
                _host.SaveSettings();
            }
        };
        LangCombo.SelectionChanged += (_, _) =>
        {
            if (LangCombo.SelectedItem is ComboBoxItem it && it.Tag is string code && code.Length > 0)
            {
                Settings.TransTo = code;
                _host.SaveSettings();
            }
        };
    }

    private void SetBusy(bool busy, string? status)
    {
        CancelButton.Visibility = busy ? Visibility.Visible : Visibility.Collapsed;
        BusyDot.Visibility = busy ? Visibility.Visible : Visibility.Collapsed;

        if (busy)
        {
            /* 转圈：让 8px 的点做透明度呼吸。用 Storyboard 而不是 DispatcherTimer ——
             * 动画跑在合成线程上，主线程忙（比如在一次同步翻译里）它也不会卡住。 */
            var blink = new DoubleAnimation(0.25, 1.0, TimeSpan.FromMilliseconds(700))
            {
                AutoReverse = true,
                RepeatBehavior = RepeatBehavior.Forever,
            };
            BusyDot.BeginAnimation(OpacityProperty, blink);
        }
        else
        {
            BusyDot.BeginAnimation(OpacityProperty, null);
            BusyDot.Opacity = 1;
        }

        if (status != null) SetStatus(status);
    }

    private void SetStatus(string text) => StatusText.Text = text;

    // ── 交互 ──

    private void OnPreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Escape)
        {
            e.Handled = true;
            Close();
            return;
        }
        if (e.Key == Key.Enter && (Keyboard.Modifiers & ModifierKeys.Control) == ModifierKeys.Control)
        {
            e.Handled = true;
            CopyResult();
        }
    }

    /// <summary>
    /// 取消：**不再请求后续段**，底层那次 HTTP 请求断不掉（Rust 侧没有取消通道），
    /// 它会自己跑完、结果被丢弃。已经翻好的段**留在窗口里**。
    /// </summary>
    private void OnCancel(object sender, RoutedEventArgs e)
    {
        _round++;
        _busy = false;
        SetBusy(false, "已取消（已翻好的段保留，后续段不再请求）");
        CoreLog.Info("翻译：用户取消，后续分段不再请求");
    }

    private void OnRetry(object sender, RoutedEventArgs e)
    {
        try
        {
            if (_busy)
            {
                /* 正在跑的时候点重新翻译 = 放弃这次再跑一次。 */
                _round++;
                _busy = false;
            }
            _ = RunAsync();
        }
        catch (Exception ex)
        {
            CoreLog.Error("重新翻译失败", ex);
        }
    }

    private void OnCopy(object sender, RoutedEventArgs e) => CopyResult();

    private void CopyResult()
    {
        try
        {
            string text = GetResultText();
            if (text.Length == 0)
            {
                SetStatus("还没有译文可复制");
                return;
            }
            // 走项目门面（源码级门禁不许直连系统剪贴板）。
            ClipboardAccess.SetText(text);
            SetStatus($"已复制 {text.Length} 字");
        }
        catch (Exception ex)
        {
            CoreLog.Swallow(ex, "复制译文");
            SetStatus("复制失败：" + ex.Message);
        }
    }

    private void OnCloseClick(object sender, RoutedEventArgs e) => Close();

    /// <summary>
    /// 二维码：把**译文**生成二维码（v1.8.0）。
    /// 失败段是原文 + 红色，这里取的是纯文本 —— 颜色不会跟着走，
    /// 用户自己看得见红色，生成之前心里有数。
    /// </summary>
    private void OnQr(object sender, RoutedEventArgs e)
    {
        try
        {
            string text = GetResultText().Trim();
            if (text.Length == 0)
            {
                SetStatus("还没有译文可生成二维码");
                return;
            }
            var win = new QrWindow(text) { Owner = this };
            win.Show();
        }
        catch (Exception ex)
        {
            CoreLog.Error("打开二维码窗失败", ex);
            SetStatus("打开二维码窗失败：" + ex.Message);
        }
    }

    /// <summary>
    /// "用译文替换原文"：把译文放进剪贴板，并**在窗口里**把上方只读原文替换成译文。
    ///
    /// 为什么不是"自动粘贴回原程序"：那需要在别的进程里注入 Ctrl+V，
    /// 而本程序的注入通道是按"用户显式绑定的动作"设计的 —— 从翻译窗偷偷发按键，
    /// 用户很可能正在另一个窗口里做别的事（甚至正在输入密码），
    /// 这种"窗口自己动键盘"的行为比不替换糟得多。
    /// 所以这里只准备剪贴板 + 在窗内替换，按 Ctrl+V 的那一下永远由用户自己按。
    /// </summary>
    private void OnReplaceSource(object sender, RoutedEventArgs e)
    {
        try
        {
            string text = GetResultText();
            if (text.Length == 0)
            {
                SetStatus("还没有译文可替换");
                return;
            }

            ClipboardAccess.SetText(text);
            SourceText.Text = text;

            SetStatus($"译文已复制，原文框已换成译文（{text.Length} 字）— 回原程序按 Ctrl+V 覆盖");
            CoreLog.Info($"翻译：用译文替换原文（{text.Length} 字），剪贴板已更新");
        }
        catch (Exception ex)
        {
            CoreLog.Swallow(ex, "用译文替换原文");
            SetStatus("替换失败：" + ex.Message);
        }
    }
}
