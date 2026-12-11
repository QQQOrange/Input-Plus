using System;
using System.Collections.Generic;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using InputPlus.Core;
using InputPlus.Core.Bar;
using InputPlus.Core.Qa;

namespace InputPlus.UI.Windows;

/// <summary>
/// 一格的「按格多模型」（P0-5 / T04b）：勾上哪几家，识别时**并行**跑哪几家。
///
/// <h3>这一页为什么只给"其它"引擎</h3>
/// 主引擎（<see cref="QaSettings.OcrEngine"/>）**总是**会跑，不在这张清单里选 ——
/// 它列出来只是带上「主引擎（总会跑）」角标，让用户知道"我最信任的那家不会被这里改掉"。
/// 如果允许在这里取消主引擎，那就得再发明一套"主引擎也能被格子覆盖"的语义，
/// 而真正想要的（换主引擎）在识别设置页里已经有一个专门的旋钮。
///
/// <h3>空选择 = 删键，不是空列表</h3>
/// 写配置的规则收在 <see cref="BarEntries.SetPeers"/> 里（空 → 删键）。
/// 这里只负责把"用户勾了什么"原样交出去 —— 窗口不碰 <see cref="BarSettings"/>，
/// 免得"哪个宿主、哪份副本"的知识漏进来。
/// </summary>
public partial class EntryPeersWindow : Window
{
    /// <summary>确定后的选择（取消 / 关窗为 null）。空表 = 用全局。</summary>
    public List<string>? Selected { get; private set; }

    /// <summary>勾选框（引擎 id → 控件），确定时按它收集。</summary>
    private readonly List<KeyValuePair<string, CheckBox>> _boxes = new();

    /// <param name="itemName">这一格显示的名字（只用于标题与说明）。</param>
    /// <param name="primaryId">主引擎 id（打角标用；它总会跑，不参与勾选）。</param>
    /// <param name="selected">这一格现在配的 peers（空 = 用全局）。</param>
    public EntryPeersWindow(string itemName, string primaryId, IReadOnlyList<string>? selected)
    {
        InitializeComponent();

        Theme.WindowChrome.AttachTo(this);

        string name = (itemName ?? "").Trim();
        Title = name.Length == 0
            ? "按格多模型"
            : string.Format(BarStrings.PeersTitleFormat, name);
        HeaderText.Text = Title;

        var chosen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (selected != null)
        {
            foreach (string? id in selected)
            {
                if (!string.IsNullOrWhiteSpace(id)) chosen.Add(id.Trim());
            }
        }

        Fill(primaryId ?? "", chosen);

        Loaded += (_, _) =>
        {
            /* 没有可勾的东西时（内核不可用）只留「取消」能用的观感 —— 确定仍然可用，
             * 因为它等价于"不改"（选定值 == 传进来的那份）。 */
            if (_boxes.Count == 0) return;
            _boxes[0].Value.Focus();
        };
    }

    private void Fill(string primaryId, HashSet<string> chosen)
    {
        List<QaEngineInfo> engines = QaNative.GetOcrEngines();

        if (engines.Count == 0)
        {
            ListHost.Children.Add(new TextBlock
            {
                Text = BarStrings.PeersNoEngine,
                FontSize = 11.5,
                TextWrapping = TextWrapping.Wrap,
                Margin = new Thickness(2, 4, 2, 4),
                Foreground = Res("Brush.TextTertiary", Color.FromRgb(0x8A, 0x90, 0x9A)),
            });
            return;
        }

        foreach (QaEngineInfo info in engines)
        {
            string id = (info.Id ?? "").Trim();
            if (id.Length == 0) continue;

            string label = (info.Name ?? "").Trim();
            if (label.Length == 0) label = id;

            bool isPrimary = string.Equals(id, primaryId, StringComparison.OrdinalIgnoreCase);

            var row = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 2, 0, 2) };

            var box = new CheckBox
            {
                Content = label,
                FontSize = 12,
                VerticalAlignment = VerticalAlignment.Center,
                IsChecked = chosen.Contains(id),
                Tag = id,
                Foreground = Res("Brush.TextPrimary", Colors.Black),
            };
            row.Children.Add(box);

            /* 主引擎：打角标 + 不参与勾选（它总跑）。灰掉比"能勾但没意义"诚实。 */
            if (isPrimary)
            {
                box.IsEnabled = false;
                box.IsChecked = false;
                box.ToolTip = BarStrings.PeersPrimaryBadge;
                box.Content = label + " · " + BarStrings.PeersPrimaryBadge;
            }
            else
            {
                /* 需要 Key 的那几家勾上去也会失败（设置页里没填），提前说一句，
                 * 免得用户勾完发现"这一家永远显示失败"却不知道为什么。 */
                if (info.NeedKey) row.Children.Add(Badge(BarStrings.PeersNeedKeyBadge));

                row.Children.Add(new TextBlock
                {
                    Text = id,
                    FontSize = 10.5,
                    Margin = new Thickness(6, 0, 0, 0),
                    VerticalAlignment = VerticalAlignment.Center,
                    Foreground = Res("Brush.TextTertiary", Color.FromRgb(0x8A, 0x90, 0x9A)),
                });

                _boxes.Add(new KeyValuePair<string, CheckBox>(id, box));
            }

            if (info.NeedSecret) row.Children.Add(Badge("需要 Secret"));

            ListHost.Children.Add(row);
        }
    }

    private TextBlock Badge(string text) => new()
    {
        Text = text,
        FontSize = 10,
        Margin = new Thickness(6, 0, 0, 0),
        VerticalAlignment = VerticalAlignment.Center,
        Foreground = Res("Brush.TextTertiary", Color.FromRgb(0x8A, 0x90, 0x9A)),
    };

    private void OnUseGlobal(object sender, RoutedEventArgs e)
    {
        foreach (KeyValuePair<string, CheckBox> pair in _boxes) pair.Value.IsChecked = false;
    }

    private void OnOk(object sender, RoutedEventArgs e)
    {
        var picked = new List<string>();
        foreach (KeyValuePair<string, CheckBox> pair in _boxes)
        {
            if (pair.Value.IsChecked == true) picked.Add(pair.Key);
        }

        Selected = picked;   // 空表 = 用全局（落盘时由 BarEntries.SetPeers 删键）
        DialogResult = true;
        Close();
    }

    private void OnCancel(object sender, RoutedEventArgs e)
    {
        Selected = null;
        // DialogResult 由按钮的 IsCancel 设；这里只关窗（再设一次会抛 InvalidOperationException）
        Close();
    }

    /// <summary>取主题画刷；取不到就退回硬编码色（窗口可能在资源字典还没装上时构造）。</summary>
    private Brush Res(string key, Color fallback)
    {
        try { if (TryFindResource(key) is Brush b) return b; }
        catch (Exception ex) { CoreLog.Swallow(ex, "取主题画刷 " + key); }
        var solid = new SolidColorBrush(fallback);
        solid.Freeze();
        return solid;
    }
}
