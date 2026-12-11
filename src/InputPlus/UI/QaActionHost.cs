using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using InputPlus.Core;
using InputPlus.Core.Bar;
using InputPlus.Core.Qa;
using InputPlus.UI.Windows;

namespace InputPlus.UI;

/// <summary>
/// <see cref="IQaActionHost"/> 的界面侧实现：三个动作真正弹什么窗口、什么时候开浏览器。
///
/// 这一层的存在理由只有一条：<c>Core/Bar/BarExecutor</c> 住在 <c>Core</c> 里，
/// 而 <c>Core</c> 不引用 WPF 窗口类型（项目一直在守的线，同一个理由让横条走了
/// <c>IBarSurface</c>）。所以"分派语义"留在 Core，"怎么弹"留在这里。
///
/// ## 线程模型（三个动作都一样）
///
/// 框选截图必须在 **UI 线程**（要建窗口、要拿键盘焦点、要 <c>PointToScreen</c>）；
/// 而 <c>ipqa_ocr</c> / <c>ipqa_imgsearch</c> **同步阻塞**（本地 15 秒、网络 60 秒），
/// 一次都不许在 UI 线程上调 —— 那会让整个程序（含托盘、热键）卡死几十秒。
/// 所以分工固定是：
///   · UI 线程：框选 → 拿到 PNG 字节；
///   · <c>Task.Run</c>：把字节喂给 dll，等结果；
///   · <c>await ... .ConfigureAwait(true)</c> 回到 UI 线程：开窗口 / 开浏览器。
///
/// 返回给 <see cref="BarExecutor"/> 的 bool 语义是"**动作启动了**"，不是"识别成功了"。
/// 用户按 Esc 取消框选返回 false（横条该收起，日志里也不该说"失败"）；
/// 真正的识别结果由窗口自己异步给出。
/// </summary>
internal sealed class QaActionHost : IQaActionHost
{
    private readonly AppHost _host;

    internal QaActionHost(AppHost host)
        => _host = host ?? throw new ArgumentNullException(nameof(host));

    private QaSettings Settings => _host.Settings.Qa;

    /// <summary>横条那份设置 —— 「框选后可调整」这一档住在 <see cref="BarSettings"/> 里，
    /// 与「没取到文字就不弹」同一组（都属于"框选行为"，不属于引擎配置）。</summary>
    private BarSettings Bar => _host.Settings.Bar;

    // ── 识别 ──

    /// <summary>
    /// 识别：框选 → <c>ipqa_ocr</c> → 结果窗。
    ///
    /// **不看文字**：OCR 的输入是图片，"把已经选中的文字再识别一遍"没有任何意义。
    /// 结果窗自己负责并行跑多引擎、负责把文字填进可编辑框。
    /// </summary>
    /// <param name="peers">
    /// 这一格的按格多模型（<see cref="BarEngineItem.Peers"/>）。null / 空 = 用全局
    /// <see cref="QaSettings.OcrPeers"/>，回落只在 <see cref="OpenOcrWindow"/> 里做一次。
    /// </param>
    public bool RunOcr(IReadOnlyList<string>? peers = null)
    {
        try
        {
            if (!QaNative.EnsureInit())
            {
                /* 内核不可用是**预期状态**之一（精简发布没带 dll、杀软隔离了它）。
                 * 说人话，别让用户对着"点了没反应"猜。 */
                CoreLog.Warn("识别：ipqa 内核不可用 —— " + QaNative.StatusText);
                _host.Notify("识别功能不可用：" + QaNative.StatusText);
                return false;
            }

            RegionCaptureResult? shot = RegionCaptureWindow.Capture(Bar.RegionAdjust, RegionAction.Ocr);
            /* null = 用户按 Esc / 右键取消，或者框太小被当成误触。
             * 这两种都不是"失败"，日志里也不该出现错误字样。 */
            if (shot == null || shot.Png.Length == 0)
            {
                CoreLog.Info("识别：没有取到截图（用户取消或框太小），本次不执行");
                return false;
            }

            return Dispatch(shot, peers);
        }
        catch (Exception ex)
        {
            CoreLog.Error("识别动作启动失败", ex);
            return false;
        }
    }

    // ── 框选之后按「动作」分流 ──

    /// <summary>
    /// 一块框好的区域到底走哪条路。
    ///
    /// 以前这里是**两段各自写死**的代码（<see cref="RunOcr"/> 里必然识别、
    /// <see cref="RunImgSearch"/> 里必然搜图）。打开「框选后可调整」之后，
    /// 同一个框可能被用户临时改成别的用途，所以分流必须收在一处 ——
    /// 分成两段迟早出现"从识图进来、换成了识别，却仍然去搜图"。
    /// </summary>
    private bool Dispatch(RegionCaptureResult shot, IReadOnlyList<string>? peers = null)
    {
        CoreLog.Info($"框选：{shot.Width}×{shot.Height} / {RegionActions.Describe(shot.Action)}"
                     + $" / PNG {shot.Png.Length} 字节");

        switch (shot.Action)
        {
            case RegionAction.CopyImage:
                return CopyImage(shot);

            case RegionAction.Translate:
                /* 截图翻译 = 先认字再翻。两步都异步，返回 true 表示"已经启动了"。 */
                _ = TranslateShotAsync(shot.Png);
                return true;

            case RegionAction.ImgSearch:
                _ = RunImgSearchAsync(shot.Png);
                return true;

            default:
                return OpenOcrWindow(shot, peers);
        }
    }

    /// <param name="peers">
    /// 用户在框选窗里可能把动作改成别的（那两条分派不看 peers），只有走识别时才用到它。
    /// </param>
    private bool OpenOcrWindow(RegionCaptureResult shot, IReadOnlyList<string>? peers)
    {
        /* 回落**只在这一处**做：结果窗自己不读 QaSettings.OcrPeers，
         * 否则"这一格配了 peers"和"没配"会有两份判断，迟早对不上。
         * 这一份是浅拷贝 —— 结果窗是异步跑的，全局列表随时可能被设置页改掉。 */
        List<string> effective = QaOcrPeers.Effective(peers, _host.Settings.Qa.OcrPeers);

        var win = new OcrResultWindow(_host, shot.Png, effective);
        /* 非模态 Show：用户可能想一边看识别结果一边回原程序复制别的东西。
         * 但必须 Activate —— 它要能接键盘（Esc 关闭、Ctrl+Enter 复制），
         * 和横条那种"绝不抢焦点"的窗口正好相反。 */
        win.Show();
        win.Activate();
        CoreLog.Info("识别：结果窗已打开");
        /* 单独一行说明用的是哪份 peers：排查"这一格怎么没跑我配的那几家"时，
         * 一眼就能看出是配置没读到（这里显示全局）还是结果窗没按它跑。 */
        CoreLog.Info($"识别：这一轮用 {(peers != null && peers.Count > 0 ? "这一格的" : "全局的")} peers"
                     + $"（{effective.Count} 家：{(effective.Count == 0 ? "无" : string.Join(",", effective))}）");
        return true;
    }

    /// <summary>
    /// 复制图片：把框出来的那块直接放进剪贴板。
    ///
    /// <b>唯一不需要 ipqa 内核的动作</b> —— 用户只是想截一块图贴到别处时，
    /// 这条不该因为"识别引擎没配好"而不可用。
    /// </summary>
    private bool CopyImage(RegionCaptureResult shot)
    {
        try
        {
            if (shot.Image == null)
            {
                CoreLog.Warn("复制图片：截图里没有位图");
                _host.Notify("没拿到图片，没法复制");
                return false;
            }

            /* 走 ClipboardAccess 门面，不直接碰 System.Windows.Clipboard：
             * 自检跑的是内存后端，直接调系统剪贴板会把哨兵串写进真实剪贴板。 */
            Core.Text.ClipboardAccess.SetImage(shot.Image);
            _host.Notify("已复制图片");
            CoreLog.Info($"复制图片：{shot.Width}×{shot.Height} px → 剪贴板");
            return true;
        }
        catch (Exception ex)
        {
            CoreLog.Error("复制图片失败", ex);
            _host.Notify("复制图片失败：" + ex.Message);
            return false;
        }
    }

    /// <summary>
    /// 截图翻译的后半段：先 <c>ipqa_ocr</c> 认出文字，再交给翻译窗。
    ///
    /// 只跑**主引擎一家**（不跑 peers）：翻译要的是一段确定的原文，
    /// 并行几家再挑一个会让"上次翻的和这次翻的不一样"。
    /// </summary>
    private async Task TranslateShotAsync(byte[] png)
    {
        try
        {
            OcrOutcome ocr = await Task.Run(() => QaNative.Ocr(png, Settings.BuildOcrReq()))
                                       .ConfigureAwait(true);

            if (!ocr.Ok)
            {
                CoreLog.Info("截图翻译：识别失败 —— " + ocr.Error);
                _host.Notify("截图里没认出文字，没法翻译：" + ocr.Error);
                return;
            }

            string text = ocr.Text.Trim();
            if (text.Length == 0)
            {
                CoreLog.Info("截图翻译：相册里没有文字");
                _host.Notify("截图里没有文字，没法翻译");
                return;
            }

            CoreLog.Info($"截图翻译：识别到 {text.Length} 字，转交翻译窗");
            RunTranslate(text);
        }
        catch (Exception ex)
        {
            CoreLog.Error("截图翻译失败", ex);
            _host.Notify("截图翻译出错了：" + ex.Message);
        }
    }

    // ── 以图搜图 ──

    /// <summary>
    /// 识图：框选 → <c>ipqa_imgsearch</c> → 用默认浏览器打开它给的地址。
    ///
    /// 先挡一道"这家引擎吃不吃本地截图"：<c>yandex-url</c> / <c>tracemoe-url</c> 要的是
    /// **公网能下载到的图片地址**，我们没有图床、也不会替用户把截图传到公网。
    /// 拿 <c>file://</c> 冒充公网地址只会让对方服务器拒绝，用户看到的却是一条
    /// 看不懂的英文错误 —— 不如在这里直接说清楚。
    /// </summary>
    public bool RunImgSearch()
    {
        try
        {
            if (!QaNative.EnsureInit())
            {
                CoreLog.Warn("识图：ipqa 内核不可用 —— " + QaNative.StatusText);
                _host.Notify("以图搜图不可用：" + QaNative.StatusText);
                return false;
            }

            QaEngineInfo? engine = FindEngine(QaNative.GetImgSearchEngines(), Settings.ImgSearchEngine);
            if (engine != null && !engine.CanUseWithLocalFile)
            {
                string name = engine.Name.Length > 0 ? engine.Name : engine.Id;
                CoreLog.Info($"识图：{name}（kind={engine.Kind}）需要公网图片地址，本机截图用不了，跳过");
                _host.Notify($"「{name}」只能搜公网图片地址，本机截图用不了 —— 在设置里换一家识图引擎");
                return false;
            }

            RegionCaptureResult? shot = RegionCaptureWindow.Capture(Bar.RegionAdjust, RegionAction.ImgSearch);
            if (shot == null || shot.Png.Length == 0)
            {
                CoreLog.Info("识图：没有取到截图（用户取消或框太小），本次不执行");
                return false;
            }

            return Dispatch(shot);
        }
        catch (Exception ex)
        {
            CoreLog.Error("识图动作启动失败", ex);
            return false;
        }
    }

    /// <summary>
    /// 识图的后半段（**不在 UI 线程上跑阻塞调用**）。
    ///
    /// 注意是 <c>async Task</c> 而不是 <c>async void</c>：后者抛出的异常会被
    /// <c>Dispatcher</c> 默认处理器吞掉，用户看到的是"点了没反应、日志也干净"。
    /// </summary>
    private async Task RunImgSearchAsync(byte[] png)
    {
        try
        {
            /* 先问一次注册表，是为了知道"这家要不要临时图落盘"（AI 类）。
             * 问不到（dll 读注册表失败）也不影响执行 —— 只是日志少一行。 */
            QaEngineInfo? engine = FindEngine(QaNative.GetImgSearchEngines(), Settings.ImgSearchEngine);

            /* 同步阻塞调用必须在后台线程：可能要上传几 MB 图片。 */
            ImgOutcome outcome = await Task.Run(
                () => QaNative.ImgSearch(png, Settings.BuildImgReq())).ConfigureAwait(true);

            if (!outcome.Ok)
            {
                CoreLog.Info("识图失败：" + outcome.Error);
                _host.Notify("以图搜图失败：" + outcome.Error);
                return;
            }

            /* AI 类引擎会把临时截图落盘（浏览器下载不到我们内存里的图）。 */
            if (outcome.File.Length > 0)
                CoreLog.Info("识图：已存图 " + outcome.File);

            if (outcome.Url.Length == 0)
            {
                CoreLog.Warn("识图：dll 说成功了，但没给 url");
                _host.Notify("以图搜图没有拿到结果地址");
                return;
            }

            /* 开浏览器：**复用** BarExecutor.OpenUrl，别在这里复制第二份 ——
             * 那份里踩过 UseShellExecute 的坑（false 会把 URL 当 exe 启动）。 */
            if (!BarExecutor.OpenUrl(outcome.Url))
            {
                CoreLog.Warn("识图：打开结果地址失败");
                _host.Notify("以图搜图的结果地址没打开成，详情见日志");
                return;
            }

            string name = engine == null
                ? Settings.ImgSearchEngine
                : (engine.Name.Length > 0 ? engine.Name : engine.Id);
            CoreLog.Info($"识图完成：{name} → 已在默认浏览器打开");
            _host.Notify("已用「" + name + "」搜到结果，浏览器已打开");
        }
        catch (Exception ex)
        {
            CoreLog.Error("识图执行失败", ex);
            _host.Notify("以图搜图出错了：" + ex.Message);
        }
    }

    // ── 翻译 ──

    /// <summary>
    /// 翻译：拿这段文字开翻译窗。
    ///
    /// 空文字在这里**已经**被 <see cref="BarExecutor"/> 挡过一次（那一条自检也在盯），
    /// 这里再挡一次只是防御：窗口对着空白原文只会显示"没有要翻译的文字"。
    /// </summary>
    public bool RunTranslate(string text)
    {
        try
        {
            if (string.IsNullOrWhiteSpace(text))
            {
                CoreLog.Info("翻译：没有文字，本次不执行");
                return false;
            }

            /* 单次上限 20000 字（Rust 侧也是这个数）。在这里先截断并说明，
             * 比让用户等 60 秒拿到一句「单次最多 20000 字」要友好。 */
            const int MaxChars = 20000;
            string body = text;
            if (body.Length > MaxChars)
            {
                body = body[..MaxChars];
                CoreLog.Info($"翻译：原文 {text.Length} 字，超过单次上限 {MaxChars}，只翻前 {MaxChars} 字");
                _host.Notify($"这段文字有 {text.Length} 字，超过单次上限 {MaxChars} 字 —— 只翻了前 {MaxChars} 字");
            }

            var win = new TranslateWindow(_host, body);
            win.Show();
            win.Activate();

            CoreLog.Info($"翻译：{body.Length} 字 → {Settings.TransEngine} / {Settings.TransTo}");
            return true;
        }
        catch (Exception ex)
        {
            CoreLog.Error("翻译动作启动失败", ex);
            return false;
        }
    }

    /// <summary>
    /// 右下角「已使用：功能 · 软件」提示。
    ///
    /// 三层判断，缺一层都会出问题：
    ///   1. 开关（<see cref="BarSettings.NotifyFeature"/>）—— 用户明确关掉就不许弹；
    ///   2. 去重（<see cref="FeatureNotifier.ShouldShow"/>）—— 同一功能 60 秒内只一次，
    ///      不同功能各算各的（识别完再翻译，两条都该看得见）；
    ///   3. 全局提示总开关（<c>Global.ShowToast</c>，在 <c>AppHost</c> 里）——
    ///      "我一条提示都不想看"应该连这条也管住。
    ///
    /// 前台进程名拿不到时只省掉后半段（见 <see cref="FeatureNotifier.Compose"/>）。
    /// </summary>
    public void NotifyFeature(string feature)
    {
        BarSettings bar = _host.Settings.Bar;
        if (!bar.NotifyFeature) return;
        if (!FeatureNotifier.ShouldShow(feature, DateTime.UtcNow)) return;

        _host.NotifyFeatureUsed(
            FeatureNotifier.Compose(feature, BarAppRules.CurrentAppName()),
            Math.Clamp(bar.NotifySeconds, 1, 15));
    }

    /// <summary>
    /// "没做成"的那条提示（直达打不开、快捷键没执行……）。
    ///
    /// 三条与 <see cref="NotifyFeature"/> 不同的地方：
    ///   · **不看** <see cref="BarSettings.NotifyFeature"/> —— 那个开关是"别告诉我用了什么"，
    ///     不是"别告诉我失败了"。用户点了没反应却没有任何提示，是最坏的一种。
    ///   · 去重键是**整句话**（含目标的路径），所以同一个坏目标 60 秒只喊一次，
    ///     而换一个坏目标会各自喊一次。
    ///   · 时长沿用「提示显示时长」，但不读前台进程名（这句话里不需要它）。
    /// </summary>
    public void NotifyFailure(string message)
    {
        if (string.IsNullOrWhiteSpace(message)) return;
        if (!FeatureNotifier.ShouldShow(message, DateTime.UtcNow)) return;

        _host.NotifyFeatureUsed(message, Math.Clamp(_host.Settings.Bar.NotifySeconds, 1, 15));
    }

    /// <summary>在注册表里找一个引擎（大小写不敏感）。找不到返回 null（不是错误）。</summary>
    private static QaEngineInfo? FindEngine(List<QaEngineInfo> registry, string id)
    {
        if (registry == null || string.IsNullOrWhiteSpace(id)) return null;
        foreach (QaEngineInfo info in registry)
        {
            if (string.Equals(info.Id, id, StringComparison.OrdinalIgnoreCase)) return info;
        }
        return null;
    }
}
