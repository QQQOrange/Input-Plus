namespace InputPlus.Core.Qa;

/// <summary>
/// 三个"要在界面上弹出点什么"的动作（识别 / 翻译 / 识图）由这一层出面。
///
/// 为什么是接口而不是直接调窗口：<see cref="Bar.BarExecutor"/> 住在 <c>Core</c> 里，
/// 而 <c>Core</c> 不引用 WPF 窗口类型是项目一直在守的一条线（同一个理由让
/// 横条走了 <c>IBarSurface</c>）。实现方在 <c>UI/QaActionHost.cs</c>，
/// 由 <c>AppHost</c> 在启动时注入一次。
///
/// 有了它，自检可以塞一个假实现进来，从而在**不弹任何窗口**的前提下验证
/// "横条点 OCR / 识图 / 翻译时确实分派对了"（见 <c>SelfTest.Qa</c> 最后一条）。
/// </summary>
public interface IQaActionHost
{
    /// <summary>
    /// 识别：弹框选截图 → <c>ipqa_ocr</c> → 结果窗。
    /// **不需要文字**（文字已经在剪贴板里了，"识别选中的文字"没有意义）。
    /// 返回 true 表示"动作启动了"（不是"识别成功了"——识别是异步的）。
    /// </summary>
    /// <param name="peers">
    /// 这一格要并行跑哪几家（按格多模型 P0-5）。<b>null 或空表一律回落全局</b>
    /// <see cref="QaSettings.OcrPeers"/> —— 老配置（没有 <c>EntryPeers</c>）走的还是
    /// 原来那条路，行为一个字都不变，见 <see cref="QaOcrPeers.Effective"/>。
    ///
    /// 参数带默认值是有意的：<b>这是本接口唯一的兼容手段</b>。除横条以外的调用点
    /// （手势、快捷键、托盘菜单）都还是 <c>RunOcr()</c> 的老写法，它们拿不到"某一格"，
    /// 也就该用全局。
    /// </param>
    bool RunOcr(IReadOnlyList<string>? peers = null);

    /// <summary>识图：弹框选截图 → <c>ipqa_imgsearch</c> → 默认浏览器打开结果地址。不需要文字。</summary>
    bool RunImgSearch();

    /// <summary>翻译：拿这段文字 → <c>ipqa_translate</c> → 翻译窗。<b>需要文字</b>，空文字不启动。</summary>
    bool RunTranslate(string text);

    /// <summary>
    /// 右下角那条「已使用：功能 · 软件」提示。横条在三个动作**真的启动之后**调一次。
    ///
    /// 为什么放在这个接口上而不是让 <see cref="Bar.BarExecutor"/> 自己弹：
    /// 这条提示要去读配置（开关 / 时长）、要去查去重表、还要知道前台进程名，
    /// 三件事都在 <c>Core</c> 之外或需要宿主。接口这边已经有现成的
    /// <c>AppHost</c> 可拿，加一个方法比再引一套静态单例干净。
    ///
    /// 传的是**功能名**（引擎名，例如「文字识别」），不是拼好的整句 ——
    /// 拼句与去重放在 <see cref="Bar.FeatureNotifier"/> 里，那里能被自检直接验。
    /// </summary>
    void NotifyFeature(string feature);

    /// <summary>
    /// "没做成"的那条提示（<c>打开失败：目标不存在：D:\x\y.exe</c>）。
    ///
    /// 与 <see cref="NotifyFeature"/> 分开的两个理由：
    ///   ① 传进来的是**拼好的整句**（原因已经在里面了），宿主不该再往里塞功能名 ——
    ///      这条讲的是"哪一步没成、为什么"，主语不是"哪个功能被用了"；
    ///   ② 它不受「已使用提示」那个开关管：用户关掉"已使用"是因为嫌吵，
    ///      而"我点了没反应"这件事必须说出来，否则整条链路上没有任何提示。
    ///
    /// 仍然尊重全局「显示提示」总开关（那是"我一条提示都不想看"）。
    /// 宿主自己去重（同一句话 60 秒一次），去重表在 <see cref="Bar.FeatureNotifier"/> 里。
    /// </summary>
    void NotifyFailure(string message);
}
