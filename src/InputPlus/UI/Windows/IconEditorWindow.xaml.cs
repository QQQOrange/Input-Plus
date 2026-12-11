using System;
using System.Collections.Generic;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media.Imaging;
using InputPlus.Core;
using InputPlus.Core.Bar;
using InputPlus.Core.Qa;
using InputPlus.Core.Settings;

namespace InputPlus.UI.Windows;

/// <summary>
/// 图标编辑器：给某一个引擎换图标（选图 / 预览两档尺寸 / 内缩 / 圆角 / 去背景 / 恢复默认）。
///
/// ## 为什么同时持有"页面草稿"和"活配置"两个 <see cref="BarSettings"/>
///
/// 设置页从 v1.8 起改成"整页编辑副本，点了保存才写回活对象"（<c>_draft</c>），
/// 而图标这一件事**必须当场生效**：用户点「保存」，横条上那一格就应该立刻换掉，
/// 否则他会以为没生效而反复点（这也正是派单里点名的那条坑）。
///
/// 两个对象又不完全等价：
///   · 只写活对象 → 用户在设置页接着点「保存」，那一页的草稿会把整个
///     <see cref="AppSettings.Bar"/> 顶掉，刚换的图标**又变回去**了；
///   · 只写草稿 → 横条此刻还在用活对象，图标不换，用户看不到任何变化。
///
/// 所以两边都写：活对象立即生效 + 落盘，草稿同步一份防回退。
/// 这是这条链路上唯一一处"两个对象都要动"的地方，注释写在这里省得以后有人"顺手"删掉一半。
///
/// ## 为什么不把处理结果存成临时文件再交给 <see cref="BarIcons.SaveIcon(BarSettings, string?, string?, out string)"/>
///
/// 那会多出一个临时文件的生命周期（谁删、什么时候删、被强杀后谁清）。
/// 编辑器里的图**全程在内存里**（<see cref="_baseImage"/>），只有最后保存那一下才落盘。
/// </summary>
public partial class IconEditorWindow : Window
{
    private readonly AppHost _host;
    private readonly BarSettings _draft;
    private readonly BarSettings _live;

    /// <summary>
    /// 当前编辑的那一格，**值是 token**（<see cref="BarSettings.Items"/> 里的原样：
    /// 内置 = 名字、自建 = <c>c:slug</c>、直达 = <c>g:xxxx</c>）。
    /// 空 = 还没选，保存按钮灰着。覆盖表 / 内缩表 / 图标缓存都按它取键
    /// （见 <see cref="BarEngineItem.Key"/>）。
    /// </summary>
    private string _engineName = "";

    /// <summary>未加工的原图（只受"去背景"影响，不受内缩/圆角影响）。</summary>
    /// <remarks>
    /// 圆角每次都在这个**基准图**上重算，而不是在上一帧的结果上再圆一次 ——
    /// 否则拖滑块时圆角会一层层叠加，拖到最右再拖回来边缘已经糊成毛刺。
    /// </remarks>
    private BitmapSource? _baseImage;

    /// <summary>这张图是从哪来的（显示用；空 = 还没选图）。</summary>
    private string _sourceLabel = "";

    public IconEditorWindow(AppHost host, BarSettings draft, string? engineName)
    {
        _host = host ?? throw new ArgumentNullException(nameof(host));
        _draft = draft ?? throw new ArgumentNullException(nameof(draft));
        _live = host.Settings?.Bar ?? draft;

        InitializeComponent();

        Title = BarStrings.IconEditorTitle;
        FillEngines(engineName);
        UpdatePreview();
    }

    // ── 引擎下拉 ──

    /// <summary>
    /// 下拉里放**横条上现有的引擎**（<see cref="BarSettings.Items"/>）。
    ///
    /// 为什么不放 777 条全部：图标编辑器是"给横条上那几格换图标"的工具，
    /// 摆 777 条让人先滚十分钟找一个 —— 真要在横条里加引擎，那是设置页勾选框的活。
    /// 万一 <see cref="BarSettings.Items"/> 是空的（用户清空过），退回全部引擎，
    /// 否则这个窗口会变成一个只有空白下拉的废窗口。
    /// </summary>
    private void FillEngines(string? preselect)
    {
        IReadOnlyList<string> names = _draft.Items.Count > 0
            ? (IReadOnlyList<string>)_draft.Items
            : BarCatalog.DefaultItems;

        EngineBox.Items.Clear();
        foreach (string name in names) EngineBox.Items.Add(name);

        if (names.Count == 0) return;

        int index = 0;
        if (!string.IsNullOrEmpty(preselect))
        {
            for (int i = 0; i < names.Count; i++)
            {
                if (string.Equals(names[i], preselect, StringComparison.Ordinal)) { index = i; break; }
            }
        }
        EngineBox.SelectedIndex = index;
    }

    private void OnEngineChanged(object sender, SelectionChangedEventArgs e)
    {
        _engineName = EngineBox.SelectedItem as string ?? "";
        LoadCurrentIcon();
    }

    /// <summary>
    /// 切到这个引擎时把**它当前的图标**装进编辑器。
    ///
    /// 为什么不从空白开始：用户来改图标，多半是"这一个不太好看"，
    /// 先把现有的摆出来，他才知道自己在改哪一张；而且"恢复默认"这条按钮
    /// 的语义也需要一个"当前是什么"的参照。
    /// </summary>
    private void LoadCurrentIcon()
    {
        _baseImage = null;
        _sourceLabel = "";
        RadiusSlider.Value = 0;

        if (_engineName.Length == 0) { UpdatePreview(); return; }

        try
        {
            /* 内缩滑块读的是"这个引擎现在实际用的值"（覆盖表优先，否则数据文件默认）。
             *
             * ★ 用 BarEntries.ResolveOne 而不是 BarCatalog.Find：下拉里装的是
             * <see cref="BarSettings.Items"/> 的**原样 token**，自建引擎与直达条目是
             * c:/g: 前缀，Find 只认名字 —— 那样这两类会解析成 null，
             * 内缩永远显示 100%、预览里也没有"当前图标"可参照。 */
            BarEngineItem? item = BarEntries.ResolveOne(_engineName, _draft, null);
            double inset = BarIcons.InsetOf(_draft, item);
            InsetSlider.Value = Math.Clamp(inset * 100.0, InsetSlider.Minimum, InsetSlider.Maximum);

            /* 已经有自定义图标 → 装它；没有就把内置图标装进来当参照。 */
            string? file = null;
            if (_draft.IconOverrides != null && _draft.IconOverrides.TryGetValue(_engineName, out string? saved))
            {
                file = BarIcons.SanitizeFileName(saved);
            }

            BitmapSource? image = null;
            if (file != null)
            {
                string path = Path.Combine(BarIcons.IconsDir, file);
                if (File.Exists(path))
                {
                    image = BarCatalog.LoadImageFile(path, 256);
                    if (image != null) _sourceLabel = "当前：自定义图标（" + file + "）";
                }
            }

            if (image == null && item != null)
            {
                image = BarCatalog.IconFor(item, 128);
                if (image != null) _sourceLabel = "当前：内置图标（" + item.Name + "）";
            }

            _baseImage = image;
            StatusText.Text = BarIcons.HasOverride(_live, _engineName)
                ? "当前用的是自定义图标；点「恢复默认图标」可以退回去"
                : "";
        }
        catch (Exception ex)
        {
            CoreLog.Swallow(ex, "加载当前图标");
            StatusText.Text = "读当前图标失败：" + ex.Message;
        }

        UpdatePreview();
    }

    // ── 选文件（浏览 / 拖入）──

    private void OnBrowse(object sender, RoutedEventArgs e)
    {
        var dialog = new Microsoft.Win32.OpenFileDialog
        {
            Title = BarStrings.IconEditorTitle,
            Filter = "图片 (png / jpg / webp / svg)|*.png;*.jpg;*.jpeg;*.webp;*.svg|所有文件|*.*",
            CheckFileExists = true,
        };
        if (dialog.ShowDialog() != true) return;
        LoadFromFile(dialog.FileName);
    }

    private void OnDragOver(object sender, DragEventArgs e)
    {
        /* 只认文件拖入。**不设置 e.Effects 以外的任何东西** —— 这里没有"拒绝"
         * 之外的逻辑，判断能不能解在真正 Drop 时做（文件后缀不可信，
         * 能不能解只有解一次才知道）。 */
        e.Effects = e.Data.GetDataPresent(DataFormats.FileDrop) ? DragDropEffects.Copy : DragDropEffects.None;
        e.Handled = true;
    }

    private void OnFileDrop(object sender, DragEventArgs e)
    {
        try
        {
            if (!e.Data.GetDataPresent(DataFormats.FileDrop)) return;
            if (e.Data.GetData(DataFormats.FileDrop) is not string[] files || files.Length == 0) return;

            /* 拖一堆进来时只取第一个 —— 一个引擎只有一个图标位，
             * 取最后一个会让"拖了三个只生效一个"变成随机行为。 */
            LoadFromFile(files[0]);
        }
        catch (Exception ex)
        {
            CoreLog.Swallow(ex, "拖入图标文件");
            StatusText.Text = "拖进来的文件读不了：" + ex.Message;
        }
    }

    /// <summary>
    /// 从文件装一张图。**解码走 <see cref="BarCatalog.LoadImageFile"/>**（png/jpg/webp/svg 四档都在里面），
    /// 这里不自己判断后缀、也不自己调 SvgRenderer / QaNative ——
    /// 那两条路各有踩过的坑（WPF 不认 webp、svg 的尺寸换算），复制第二份迟早只修一边。
    /// </summary>
    private void LoadFromFile(string path)
    {
        try
        {
            if (!File.Exists(path)) { StatusText.Text = "文件不存在：" + path; return; }

            BitmapSource? image = BarCatalog.LoadImageFile(path, 256);
            if (image == null)
            {
                StatusText.Text = "这张图解不开（支持 png / jpg / webp / svg）";
                return;
            }

            _baseImage = image;
            _sourceLabel = Path.GetFileName(path);
            if (RadiusSlider != null) RadiusSlider.Value = 0;
            StatusText.Text = "";
            UpdatePreview();
        }
        catch (Exception ex)
        {
            CoreLog.Swallow(ex, "读取图标文件 " + path);
            StatusText.Text = "读文件失败：" + ex.Message;
        }
    }

    // ── 三个操作 ──

    private void OnMatte(object sender, RoutedEventArgs e)
    {
        if (_baseImage == null) { StatusText.Text = BarStrings.IconNoFile; return; }

        try
        {
            /* 内核走的是 PNG 字节：手上是 BitmapSource，先编码一次。
             * 这一步的失败面很小（我们自己生成的图），失败就当"没拿到"。 */
            byte[]? png = BarIcons.EncodePng(_baseImage);
            if (png == null) { StatusText.Text = "这张图编码不出 PNG，没法抠"; return; }

            (byte[]? matte, bool noBackground, int code) = QaNative.MatteToPngBytes(png);
            if (matte == null)
            {
                /* dll 不在时 MatteToPngBytes 也返回 null —— 但那条路给的是 -1，
                 * 和"解码失败"分不清，所以这里再问一次内核在不在，好给一句准话。 */
                StatusText.Text = QaNative.Available
                    ? "抠图没成功（" + QaNative.MatteErrorText(code) + "）"
                    : BarStrings.IconMatteUnavailable;
                CoreLog.Info($"[图标编辑器] 抠图返回 {code}（{QaNative.MatteErrorText(code)}）");
                return;
            }

            BitmapSource? result = QaNative.FrameFromBytes(matte);
            if (result == null) { StatusText.Text = "抠图结果解不开"; return; }

            _baseImage = result;
            if (noBackground)
            {
                /* 不是失败：内核退回了原图。要让用户知道"为什么看起来没变"，
                 * 否则他会以为按钮坏了、一直点。 */
                StatusText.Text = BarStrings.IconMatteNoBackground;
            }
            else
            {
                StatusText.Text = "已去掉背景（预览里深灰底上透明的地方就是抠掉的）";
            }
            UpdatePreview();
        }
        catch (Exception ex)
        {
            CoreLog.Error("[图标编辑器] 抠图异常", ex);
            StatusText.Text = "抠图出错：" + ex.Message;
        }
    }

    private void OnInsetChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (InsetText != null) InsetText.Text = (int)Math.Round(InsetSlider.Value) + "%";
        UpdatePreview();
    }

    private void OnRadiusChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (RadiusText != null) RadiusText.Text = (int)Math.Round(RadiusSlider.Value) + "%";
        UpdatePreview();
    }

    /// <summary>
    /// 刷新两档预览。
    ///
    /// 40px 那一档还带上内缩（<c>Width = 40 × inset</c>）：内缩这个概念就是
    /// "图标在格子里占多大"，只有在这一档能看出来。128 那一档不带内缩 ——
    /// 它是"我选的图对不对"，跟着缩就没法判断边缘。
    /// </summary>
    private void UpdatePreview()
    {
        try
        {
            SourceText.Text = _sourceLabel.Length > 0 ? _sourceLabel : BarStrings.IconNoFile;

            if (_baseImage == null)
            {
                PreviewLarge.Source = null;
                PreviewSmall.Source = null;
                return;
            }

            BitmapSource rounded = BarIcons.RoundCorners(_baseImage, RadiusSlider.Value) ?? _baseImage;
            PreviewLarge.Source = rounded;
            PreviewSmall.Source = rounded;

            double inset = Math.Clamp(InsetSlider.Value / 100.0, BarIcons.MinInset, 1.0);
            double small = Math.Max(8, 40 * inset);
            PreviewSmall.Width = small;
            PreviewSmall.Height = small;

            if (SaveButton != null) SaveButton.IsEnabled = _engineName.Length > 0;
        }
        catch (Exception ex)
        {
            CoreLog.Swallow(ex, "刷新图标预览");
        }
    }

    // ── 保存 / 恢复默认 / 关闭 ──

    private void OnSave(object sender, RoutedEventArgs e)
    {
        if (_engineName.Length == 0) { StatusText.Text = "先选一个引擎"; return; }
        if (_baseImage == null) { StatusText.Text = BarStrings.IconNoFile; return; }

        try
        {
            /* 圆角是**烤进 PNG** 的（横条那边只按 bitmap 画，不认识"圆角"这个参数）；
             * 内缩**不烤** —— 它是渲染参数，横条每次按 <see cref="BarCatalog.InsetFor"/>
             * 现算，这样以后改内缩不用重新导出图片。 */
            BitmapSource? final = BarIcons.RoundCorners(_baseImage, RadiusSlider.Value) ?? _baseImage;

            if (!BarIcons.SaveIcon(_live, _engineName, final, out string error))
            {
                StatusText.Text = BarStrings.IconSaveFailed + error;
                return;
            }

            /* 内缩写进"内缩表"。两边都写：活对象立即生效，草稿防回退（见类注释）。 */
            double inset = Math.Clamp(InsetSlider.Value / 100.0, BarIcons.MinInset, 1.0);
            BarIcons.SetInset(_live, _engineName, inset);
            BarIcons.SetInset(_draft, _engineName, inset);

            SyncDraftFromLive();

            SettingsStore.RequestSave(_host.Settings);
            /* 横条正在显示的话立刻重取一次图标（RefreshBar 会 Hide 再 Show，
             * 用户看到的是"图标换了一下"，正是我们要的反馈）。 */
            _host.RefreshBar();

            StatusText.Text = BarStrings.IconSaved;
            CoreLog.Info($"[图标编辑器] 已保存图标：{_engineName} → {BarIcons.SaveFileName(_engineName)}，内缩 {inset:0.00}");
        }
        catch (Exception ex)
        {
            CoreLog.Error("[图标编辑器] 保存失败", ex);
            StatusText.Text = BarStrings.IconSaveFailed + ex.Message;
        }
    }

    /// <summary>
    /// 把活对象上的图标相关字段同步到页面草稿。
    ///
    /// 只同步这两个字段，**不整页同步** —— 设置页上其它没保存的改动
    /// （勾选了哪些引擎、滑块拖到哪）不能被这里吞掉。
    /// </summary>
    private void SyncDraftFromLive()
    {
        try
        {
            if (_draft.IconOverrides == null)
            {
                _draft.IconOverrides = new Dictionary<string, string>(StringComparer.Ordinal);
            }
            _draft.IconOverrides[_engineName] = BarIcons.SaveFileName(_engineName);

            if (_live.IconInsets != null && _live.IconInsets.TryGetValue(_engineName, out double value))
            {
                _draft.IconInsets ??= new Dictionary<string, double>(StringComparer.Ordinal);
                _draft.IconInsets[_engineName] = value;
            }
            else
            {
                _draft.IconInsets?.Remove(_engineName);
            }
        }
        catch (Exception ex)
        {
            CoreLog.Swallow(ex, "同步图标改动到设置页草稿");
        }
    }

    /// <summary>
    /// 恢复默认图标：删覆盖项 + 删文件，并把内缩也恢复成数据文件的默认值。
    ///
    /// 内缩一起恢复，是因为"自定义图标时把内缩调小了"只对那张自定义图有意义；
    /// 换回内置图还留着旧内缩，表现是"我恢复了默认，图标怎么还是小一号"。
    /// </summary>
    private void OnReset(object sender, RoutedEventArgs e)
    {
        if (_engineName.Length == 0) return;

        try
        {
            bool had = BarIcons.RemoveOverride(_live, _engineName);
            BarIcons.RemoveOverride(_draft, _engineName);

            _live.IconInsets?.Remove(_engineName);
            _draft.IconInsets?.Remove(_engineName);
            SyncDraftFromLive();

            SettingsStore.RequestSave(_host.Settings);
            BarCatalog.ForgetIcon(_engineName);
            _host.RefreshBar();

            StatusText.Text = had ? "已恢复默认图标" : BarStrings.IconNoOverride;
            LoadCurrentIcon();
        }
        catch (Exception ex)
        {
            CoreLog.Error("[图标编辑器] 恢复默认图标失败", ex);
            StatusText.Text = "恢复默认失败：" + ex.Message;
        }
    }

    private void OnClose(object sender, RoutedEventArgs e)
    {
        /* 不调 Close() 之外的东西：这个窗口没有"未保存的草稿"这类状态 ——
         * 所有改动在点保存那一刻就已经落盘了。点关闭 = 只是关窗。 */
        Close();
    }
}
