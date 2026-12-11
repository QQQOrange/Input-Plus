using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using InputPlus.Core;
using InputPlus.Core.Qa;
using InputPlus.Core.Text;

namespace InputPlus.UI.Windows;

/// <summary>
/// 识别结果窗：顶部一行"引擎 · 字数 · 用时"，主体是可编辑的文本，
/// 底部是"复制 / 重新识别（换引擎）/ 关闭"。
///
/// ## 多引擎并行
///
/// <see cref="_peers"/> 非空时，每个引擎一格状态条，
/// **并行**跑（<c>Task.WhenAll</c>）而不是串行 —— 串行的话总耗时是所有引擎之和，
/// 而用户等的是"最快那家出结果"。单个引擎失败**不许拖垮整轮**：
/// 一个 <c>try/catch</c> 只包它自己那一格。
/// （`_peers` 是**调用方回落过**的那份：横条上哪一格点的、就用哪一格的配置，
/// 没配的格子由宿主回落到全局 <see cref="QaSettings.OcrPeers"/>。）
///
/// ## 为什么不许 async void
///
/// 事件处理器写成 <c>async void</c> 时，里面抛出的异常会被
/// <c>Dispatcher</c> 的默认处理器吞掉（进程不崩、也不报错），
/// 用户看到的就是"点了没反应"。所以这里所有异步都是
/// <c>async Task</c> 由 <c>_ = RunAsync()</c> 启动，并且 <c>RunAsync</c> 自己
/// 用 try/catch 兜住、把错误写进那一格。
/// </summary>
public partial class OcrResultWindow : Window
{
    private readonly AppHost _host;
    private readonly byte[] _png;

    /// <summary>正在跑的时候禁止再点"重新识别"（否则两次的结果会互相覆盖）。</summary>
    private bool _busy;

    /// <summary>引擎 id → 那一格的文字控件（更新状态用）。</summary>
    private readonly Dictionary<string, TextBlock> _cells = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>已注册过的引擎（<see cref="EngineCombo"/> 的项）。</summary>
    private readonly List<QaEngineInfo> _engines = new();

    /// <summary>
    /// 这一轮要并行跑的**其它**引擎（<b>已经回落过</b>：调用方给的就是最终那份）。
    ///
    /// 为什么窗口不再读 <see cref="QaSettings.OcrPeers"/>：按格多模型（P0-5）之后，
    /// "用哪份 peers"取决于**用户点的是横条上哪一格**，窗口只知道自己被叫来干活，
    /// 不知道是谁叫的。回落只在 <c>QaActionHost.OpenOcrWindow</c> 里做一次
    /// （见 <see cref="QaOcrPeers.Effective"/>），两处各判一次迟早对不上。
    /// </summary>
    private readonly List<string> _peers;

    public OcrResultWindow(AppHost host, byte[] png, IReadOnlyList<string>? peers)
    {
        _host = host ?? throw new ArgumentNullException(nameof(host));
        _png = png ?? Array.Empty<byte>();
        _peers = peers == null ? new List<string>() : new List<string>(peers);
        InitializeComponent();

        PreviewKeyDown += OnPreviewKeyDown;
        Loaded += (_, _) => _ = RunFirstRoundAsync();
    }

    private QaSettings Settings => _host.Settings.Qa;

    // ── 第一轮：默认引擎 + peers ──

    private async Task RunFirstRoundAsync()
    {
        try
        {
            _engines.Clear();
            _engines.AddRange(QaNative.GetOcrEngines());
            FillCombo();

            /* 首轮清单：主引擎 + 这一格配的 peers（去重、一家都没有时兜底）。
             * 拼法搬到了 QaOcrPeers.Compose —— 这段逻辑原来内联在这里，
             * 搬出去只为让"老用户看到的行为没变"能被自检逐字节钉住。 */
            string primary = Settings.OcrEngine;
            List<string> ids = QaOcrPeers.Compose(primary, _peers);

            await RunRoundAsync(ids, primary);
        }
        catch (Exception ex)
        {
            CoreLog.Error("OCR 首轮执行失败", ex);
            SetSummary("识别失败：" + ex.Message);
        }
    }

    private void FillCombo()
    {
        EngineCombo.Items.Clear();
        string current = Settings.OcrEngine;
        foreach (QaEngineInfo info in _engines)
        {
            var item = new ComboBoxItem
            {
                Content = info.Name.Length > 0 ? info.Name : info.Id,
                Tag = info.Id,
            };
            EngineCombo.Items.Add(item);
            if (string.Equals(info.Id, current, StringComparison.OrdinalIgnoreCase)) EngineCombo.SelectedItem = item;
        }
        if (EngineCombo.SelectedItem == null && EngineCombo.Items.Count > 0)
        {
            EngineCombo.SelectedIndex = 0;
        }
    }

    /// <summary>
    /// 跑一轮：<paramref name="ids"/> 里每个引擎并行识别，结果按
    /// <paramref name="primary"/> 那家的文本填进编辑框（它失败就退到第一个成功的）。
    /// </summary>
    private async Task RunRoundAsync(IReadOnlyList<string> ids, string primary)
    {
        if (_busy) return;
        _busy = true;
        CopyButton.IsEnabled = false;

        try
        {
            _cells.Clear();
            PeerHost.Children.Clear();
            PeerBar.Visibility = ids.Count > 1 ? Visibility.Visible : Visibility.Collapsed;

            /* 先把所有格子摆成"排队"，再逐格改状态 —— 这样用户一进来就能看到
             * "哦，它要跑好几家"，而不是盯着一个空白窗猜。 */
            foreach (string id in ids)
            {
                _cells[id] = AddCell(DisplayName(id), "排队");
            }

            var tasks = new List<Task<(string id, bool ok, string text, string engineName, string error, long ms)>>();
            foreach (string id in ids)
            {
                string engineId = id;
                tasks.Add(Task.Run(() =>
                {
                    /* 注意作用域：lambda 里必须用局部副本，否则循环变量在
                     * 所有任务之间共享（C# 5 之后 foreach 变量每轮新建，
                     * 但 string engineId = id; 这一行是为了让意图明确、也防重构）。 */
                    var sw = Stopwatch.StartNew();
                    OcrOutcome outcome = QaNative.Ocr(_png, Settings.BuildOcrReq(engineId));
                    sw.Stop();
                    return (engineId, outcome.Ok, outcome.Text, outcome.EngineName, outcome.Error, sw.ElapsedMilliseconds);
                }));
            }

            var results = await Task.WhenAll(tasks).ConfigureAwait(true);

            string? chosen = null;
            string chosenEngineName = "";
            long chosenMs = 0;

            foreach (var r in results)
            {
                if (r.ok)
                {
                    SetCell(r.id, $"完成 · {r.ms / 1000.0:0.0}s");
                    /* primary 成功就用它；否则第一个成功的顶上。
                     * 顺序由 ids 决定，而 ids 的 first 就是 primary。 */
                    if (chosen == null || string.Equals(r.id, primary, StringComparison.OrdinalIgnoreCase))
                    {
                        chosen = r.text;
                        chosenEngineName = r.engineName.Length > 0 ? r.engineName : DisplayName(r.id);
                        chosenMs = r.ms;
                    }
                }
                else
                {
                    /* 失败那格 hover 出错误原文：Rust 给的就是中文人话
                     * （「「百度云」需要填 API Key」），**不要**加 "Error:" 前缀 ——
                     * 那会让一句本来能读的话变成日志腔。 */
                    SetCell(r.id, "失败", r.error);
                }
            }

            if (chosen == null)
            {
                OcrText.Text = "";
                string firstError = results.Length > 0 ? results[0].error : "没有可用的识别引擎";
                SetSummary("识别失败：" + firstError);
                CoreLog.Info($"OCR 全部引擎失败：{firstError}");
            }
            else
            {
                OcrText.Text = chosen;
                int chars = chosen.Length;
                SetSummary($"{chosenEngineName} · {chars} 字 · {chosenMs / 1000.0:0.0}s"
                           + (ids.Count > 1 ? $"（并行 {ids.Count} 家）" : ""));
                /* 只记引擎 / 字数 / 耗时 —— **绝不记识别出来的文字**。
                 * 用户截图里是身份证、聊天记录、合同，日志里出现原文就是事故。 */
                CoreLog.Info($"OCR 完成：{chosenEngineName} / {chars} 字 / {chosenMs}ms（并行 {ids.Count} 家）");
            }
        }
        catch (Exception ex)
        {
            CoreLog.Error("OCR 轮次执行失败", ex);
            SetSummary("识别失败：" + ex.Message);
        }
        finally
        {
            _busy = false;
            CopyButton.IsEnabled = true;
        }
    }

    // ── 状态条 ──

    private TextBlock AddCell(string name, string state)
    {
        var stack = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 0, 14, 0) };
        var label = new TextBlock
        {
            Text = name + "：",
            FontSize = 12,
            VerticalAlignment = VerticalAlignment.Center,
            Foreground = ResBrush("Brush.OverlayTextSecondary", Color.FromRgb(0x9A, 0xA0, 0xAA)),
        };
        var text = new TextBlock
        {
            Text = state,
            FontSize = 12,
            VerticalAlignment = VerticalAlignment.Center,
            Foreground = ResBrush("Brush.OverlayText", Colors.White),
        };
        stack.Children.Add(label);
        stack.Children.Add(text);

        var host = new Border { Child = stack, CornerRadius = new CornerRadius(4), Padding = new Thickness(2, 0, 2, 0) };
        PeerHost.Children.Add(host);
        return text;
    }

    private void SetCell(string id, string state, string? tooltip = null)
    {
        if (!_cells.TryGetValue(id, out TextBlock? text)) return;
        text.Text = state;
        if (!string.IsNullOrEmpty(tooltip))
        {
            text.ToolTip = tooltip;
            text.Foreground = new SolidColorBrush(Color.FromRgb(0xFF, 0x9A, 0x9A));
        }
    }

    private string DisplayName(string id)
    {
        foreach (QaEngineInfo info in _engines)
        {
            if (string.Equals(info.Id, id, StringComparison.OrdinalIgnoreCase))
                return info.Name.Length > 0 ? info.Name : info.Id;
        }
        return id;
    }

    private void SetSummary(string text)
        => EngineSummaryText.Text = text;

    private Brush ResBrush(string key, Color fallback)
    {
        try { if (TryFindResource(key) is Brush b) return b; }
        catch (Exception ex) { CoreLog.Swallow(ex, "取主题画刷 " + key); }
        var solid = new SolidColorBrush(fallback);
        solid.Freeze();
        return solid;
    }

    // ── 交互 ──

    private void OnPreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Escape)
        {
            e.Handled = true;
            Close();
            return;
        }
        /* Ctrl+Enter 复制：Enter 单独按在 TextBox 里是换行，所以必须带 Ctrl
         * 才能既保留编辑能力又有快捷键。 */
        if (e.Key == Key.Enter && (Keyboard.Modifiers & ModifierKeys.Control) == ModifierKeys.Control)
        {
            e.Handled = true;
            CopyText();
        }
    }

    private void OnCopy(object sender, RoutedEventArgs e) => CopyText();

    private void CopyText()
    {
        try
        {
            string text = OcrText.Text ?? "";
            if (text.Length == 0)
            {
                SetSummary("没有可复制的文字（识别结果为空）");
                return;
            }
            /* 走项目门面，**不要**直连 System.Windows.Clipboard ——
             * 自检有一条源码级门禁专门抓这个（见 SelfTest 里的剪贴板护栏）。 */
            ClipboardAccess.SetText(text);
            SetSummary($"已复制 {text.Length} 字");
        }
        catch (Exception ex)
        {
            CoreLog.Swallow(ex, "复制 OCR 结果");
            SetSummary("复制失败：" + ex.Message);
        }
    }

    private void OnCloseClick(object sender, RoutedEventArgs e) => Close();

    /// <summary>
    /// 二维码：拿编辑框里的**当前**文字（不是第一次识别出来的那份）——
    /// 用户常常要先改掉一个错字再复制/生成，拿原始结果等于忽略了他刚做的修改。
    /// </summary>
    private void OnQr(object sender, RoutedEventArgs e)
    {
        try
        {
            string text = (OcrText.Text ?? "").Trim();
            if (text.Length == 0)
            {
                SetSummary(InputPlus.Core.Qa.QrCode.EmptyText);
                return;
            }
            var win = new QrWindow(text) { Owner = this };
            win.Show();
        }
        catch (Exception ex)
        {
            CoreLog.Error("打开二维码窗失败", ex);
            SetSummary("打开二维码窗失败：" + ex.Message);
        }
    }

    /// <summary>"重新识别"：拿下拉框选中的那一家的**显示名**去跑（id 存在 Tag 里）。</summary>
    private void OnRerun(object sender, RoutedEventArgs e)
    {
        try
        {
            if (_busy) return;
            string id = Settings.OcrEngine;
            if (EngineCombo.SelectedItem is ComboBoxItem item && item.Tag is string tag && tag.Length > 0)
            {
                id = tag;
            }
            if (id.Length == 0) return;

            _ = RunRoundAsync(new[] { id }, id);
        }
        catch (Exception ex)
        {
            CoreLog.Error("重新识别失败", ex);
        }
    }
}
