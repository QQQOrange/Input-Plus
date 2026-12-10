using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using InputPlus.Core;
using InputPlus.Core.Bar;
using InputPlus.Core.Input;
using InputPlus.Core.Qa;
using InputPlus.Core.Text;

namespace InputPlus;

/// <summary>
/// 自检：主动取词通道（第四段 A）+ 图标编辑器与本地抠图（第四段 B）。
///
/// ## 一条硬规矩：**绝不真的发按键、绝不真的投窗口消息**
///
/// 跑自检的人此刻可能正在打字。如果这里真发一次 Ctrl+C，他正在写的文档会被
/// 选中/替换；真投一次 WM_COPY，他当前前台窗口会被翻一遍剪贴板。
/// 所以这一组用例全部走三条缝：
///   · <c>InputSender.DryRun</c> + <c>BeforeSendBatchForTest</c>（看得到真的 INPUT，
///     但一个键都不进系统）；
///   · <c>WindowMessageCopier.SendCopySyncForTest</c>（假装投了 N 个窗口）；
///   · <c>SelectionWatcher.ControlDownForTest</c>（假装 Ctrl 按着）。
/// 三条缝都只用于自检，生产路径上传 null 就是真实行为。
///
/// ## 剪贴板一律用内存后端
///
/// <c>ClipboardAccess.UseMemory()</c> 之后所有读写都在内存里，不碰系统剪贴板
/// （<c>SelfTest.RunAll</c> 默认就是这么起的，这里再显式写一次，免得将来有人
/// 调整了全局顺序，导致这组用例把用户真实剪贴板换掉）。
/// </summary>
public static partial class SelfTest
{
    /// <summary>
    /// 主动取词的按键侧：**发了几批、顺序对不对、带没带注入标记**。
    ///
    /// 这三条合起来才证明"我们发的是 Ctrl+C"：只数批次证明不了顺序
    /// （发成 C 先按下、Ctrl 后按下，目标程序不会复制），
    /// 只证明顺序又证明不了"带没带标记" —— 标记丢了，我们自己的被动通道
    /// 会把这次注入当成用户复制，横条闪两下，而 <c>Suppressed</c> 拦不住它。
    /// </summary>
    private static void TestSelectionCaptureChord()
    {
        ClipboardAccess.UseMemory();
        ClipboardAccess.SetText(GuardText);
        SelectionCapture.ResetLastForTest();

        bool oldDry = InputSender.DryRun;
        int oldGap = InputSender.ChordGapMs;
        var sent = new List<(int Vk, bool Up, int Level)>();
        string? captured = null;

        try
        {
            InputSender.DryRun = true;       // 不进系统
            InputSender.ChordGapMs = 0;      // 每条之间不睡，用例快
            InputSender.BeforeSendBatchForTest = batch =>
            {
                foreach (var one in batch)
                {
                    int vk = one.U.ki.wVk;
                    bool up = (one.U.ki.dwFlags & 2) != 0;       // KEYEVENTF_KEYUP
                    sent.Add((vk, up, InputSender.LevelOf(one.U.ki.dwExtraInfo)));

                    /* 假装目标程序收到 Ctrl+C 之后把选区写进了剪贴板 ——
                     * 这是"复制成功"在真实世界里唯一的可见信号。 */
                    if (vk == 0x43 && !up) ClipboardAccess.SetText(CapturedText);
                }
            };

            captured = SelectionCapture.TryCapture(settleMs: 0, pollMs: 1, waitMs: 400);
        }
        finally
        {
            InputSender.BeforeSendBatchForTest = null;
            InputSender.DryRun = oldDry;
            InputSender.ChordGapMs = oldGap;
        }

        Check("主动取词拿到了文字", captured == CapturedText, captured ?? "(null)");
        CheckEqual("一共发了四条按键（MOD down / key down / key up / MOD up）", sent.Count, 4);
        if (sent.Count == 4)
        {
            CheckEqual("① 修饰键按下", sent[0], (0x11, false, InputSender.SendLevel));
            CheckEqual("② C 按下", sent[1], (0x43, false, InputSender.SendLevel));
            CheckEqual("③ C 抬起", sent[2], (0x43, true, InputSender.SendLevel));
            CheckEqual("④ 修饰键抬起（漏了用户会觉得一直按着 Ctrl）",
                sent[3], (0x11, true, InputSender.SendLevel));
        }
        Check("每次按键都带注入标记（LevelOf 不为 -1）", sent.TrueForAll(x => x.Level >= 0));

        CheckEqual("通道记成 SendInput", SelectionCapture.LastChannel, "SendInput");
        Check("耗时被记下来了", SelectionCapture.LastElapsedMs >= 0);

        /* ★ 还原：哨兵原文必须回来（用户只是选段字想搜一下，不该把剪贴板换掉）。 */
        CheckEqual("原剪贴板被还回去了", ClipboardAccess.GetText(), GuardText);
    }

    /// <summary>
    /// 两条通道都失败时的行为：不抛、不还原、<c>LastChannel</c> 有值。
    ///
    /// "不还原"是刻意的：既然没取到东西，剪贴板本来就没变，
    /// 再去 <c>SetText(原文)</c> 只会白白推一次序号（那会让别的程序误以为剪贴板变了）。
    /// </summary>
    private static void TestSelectionCaptureFail()
    {
        ClipboardAccess.UseMemory();
        ClipboardAccess.SetText(GuardText);
        SelectionCapture.ResetLastForTest();

        bool oldDry = InputSender.DryRun;
        int oldGap = InputSender.ChordGapMs;
        int posted = 0;
        string? captured;

        try
        {
            InputSender.DryRun = true;
            InputSender.ChordGapMs = 0;
            InputSender.BeforeSendBatchForTest = _ => { };      // 什么都不复制
            WindowMessageCopier.SendCopySyncForTest = () => { posted++; return 0; };

            captured = SelectionCapture.TryCapture(settleMs: 0, pollMs: 1, waitMs: 60);
        }
        finally
        {
            InputSender.BeforeSendBatchForTest = null;
            InputSender.DryRun = oldDry;
            InputSender.ChordGapMs = oldGap;
            WindowMessageCopier.SendCopySyncForTest = null;
        }

        Check("没取到就返回 null（不抛）", captured == null);
        Check("第二条通道确实试过了（SendInput 没成就不算完）", posted == 1);
        CheckEqual("被挡的时候通道记成都没成", SelectionCapture.LastChannel, "都没成");
        CheckEqual("没取到时剪贴板原样不动", ClipboardAccess.GetText(), GuardText);
    }

    /// <summary>
    /// 原来**没有**文本时：拿到文字之后不还原（没有原文可还），也不清空。
    ///
    /// 这条钉的是"我们不会把用户剪贴板里的图片/文件列表擦掉，也不会写个空串进去" ——
    /// 清空剪贴板比留着更让人意外（用户会以为是自己手滑）。
    /// </summary>
    private static void TestSelectionCaptureNoOriginal()
    {
        ClipboardAccess.UseMemory();           // 全新内存后端：本来就没文本
        SelectionCapture.ResetLastForTest();

        bool oldDry = InputSender.DryRun;
        int oldGap = InputSender.ChordGapMs;
        string? captured;

        try
        {
            InputSender.DryRun = true;
            InputSender.ChordGapMs = 0;
            InputSender.BeforeSendBatchForTest = batch =>
            {
                foreach (var one in batch)
                {
                    if (one.U.ki.wVk == 0x43 && (one.U.ki.dwFlags & 2) == 0) ClipboardAccess.SetText(CapturedText);
                }
            };
            captured = SelectionCapture.TryCapture(settleMs: 0, pollMs: 1, waitMs: 400);
        }
        finally
        {
            InputSender.BeforeSendBatchForTest = null;
            InputSender.DryRun = oldDry;
            InputSender.ChordGapMs = oldGap;
        }

        Check("拿到了文字", captured == CapturedText, captured ?? "(null)");
        CheckEqual("本来没文本时不清空剪贴板（留着刚复制的这段）", ClipboardAccess.GetText(), CapturedText);
    }

    /// <summary>
    /// <c>Suppressed</c> 期间被动观察者必须闭嘴 —— 否则一次松手弹两条横条
    /// （第二条还是我们自己模拟的那次复制），用户看到的是"它闪了两下"。
    ///
    /// <c>NotifyKey</c> 里那条延时任务要等 180ms，所以这条用例真的会睡两次 400ms。
    /// 值得：这是"不闪两下"唯一的可回归证据。
    /// </summary>
    private static void TestSelectionWatcherSuppressed()
    {
        ClipboardAccess.UseMemory();
        ClipboardAccess.SetText("起点");
        SelectionCapture.ResetLastForTest();
        SelectionCapture.Suppressed = false;

        var watcher = new SelectionWatcher();
        bool fired = false;
        string last = "";
        watcher.Captured += text => { fired = true; last = text; };

        try
        {
            watcher.Start();
            SelectionWatcher.ControlDownForTest = () => true;   // 假装 Ctrl 按着

            /* ① 抑制期间：我们自己发的 Ctrl+C 落到观察者面前，它必须直接返回。 */
            SelectionCapture.Suppressed = true;
            watcher.NotifyKey(0x43, down: true);
            ClipboardAccess.SetText("被抑制的那一段");
            Thread.Sleep(400);
            Check("抑制期间观察者不触发", !fired);

            /* ② 放开之后正常路径还能用（证明上一条不是"整体坏了"造成的假绿）。 */
            SelectionCapture.Suppressed = false;
            watcher.NotifyKey(0x43, down: true);
            ClipboardAccess.SetText("应该捕获的那一段");
            Thread.Sleep(400);
            Check("不抑制时观察者正常触发", fired);
            CheckEqual("捕获到的就是新内容", last, "应该捕获的那一段");
        }
        finally
        {
            SelectionCapture.Suppressed = false;
            SelectionWatcher.ControlDownForTest = null;
            try { watcher.Stop(); } catch (Exception ex) { CoreLog.Swallow(ex, "停止选区监听"); }
            watcher.Dispose();
        }
    }

    /// <summary>
    /// 文件名消毒：**这是安全边界，不是美化**。
    ///
    /// 引擎名与文件名都是用户可控字符串（settings.json / 浏览对话框），
    /// 直接拼成 <c>&lt;数据目录&gt;\qa\icons\&lt;名字&gt;</c> 就是一条路径穿越。
    /// 五个恶意输入全部来自"用户真的会这么写"的形状。
    /// </summary>
    private static void TestBarIconSanitize()
    {
        var hostile = new (string Input, string Expect)[]
        {
            (@"..\..\evil", "evil"),      // 经典穿越
            ("a/b", "b"),                  // 正斜杠也是分隔符
            ("CON", BarIcons.FallbackStem),// Windows 设备名
            ("...", BarIcons.FallbackStem),// 全是点
            ("   ", BarIcons.FallbackStem),// 空白
        };

        int badSeparator = 0, badEdge = 0, badName = 0;
        foreach ((string input, string expect) in hostile)
        {
            string file = BarIcons.SanitizeFileName(input);
            if (file.IndexOfAny(new[] { '\\', '/', ':', '*', '?', '"', '<', '>', '|' }) >= 0) badSeparator++;
            if (file.StartsWith('.') || file.EndsWith('.')) badEdge++;
            if (!file.EndsWith(".png", StringComparison.OrdinalIgnoreCase)) badName++;
        }

        CheckEqual("消毒结果里没有分隔符/非法字符", badSeparator, 0);
        CheckEqual("消毒结果不以点开头或结尾", badEdge, 0);
        CheckEqual("消毒结果一律以 .png 结尾", badName, 0);

        CheckEqual("穿越串只留最后一段", BarIcons.SanitizeStem(@"..\..\evil"), "evil");
        CheckEqual("正斜杠路径只留末段", BarIcons.SanitizeStem("a/b"), "b");
        CheckEqual("设备名回退", BarIcons.SanitizeStem("CON"), BarIcons.FallbackStem);
        CheckEqual("全是点回退", BarIcons.SanitizeStem("..."), BarIcons.FallbackStem);
        CheckEqual("空串回退", BarIcons.SanitizeStem(""), BarIcons.FallbackStem);

        /* 保存名带前缀：一眼能和"迁移过来的 QA 图标"区分开，也不会误覆盖别人的文件。 */
        string saved = BarIcons.SaveFileName(@"..\..\evil");
        Check("保存名带 custom_ 前缀", saved.StartsWith(BarIcons.SavePrefix, StringComparison.Ordinal), saved);
        Check("保存名不含分隔符", saved.IndexOfAny(new[] { '\\', '/' }) < 0, saved);
        Check("保存名不重名到裁剪后的原图标", !saved.Contains("..", StringComparison.Ordinal), saved);
    }

    /// <summary>
    /// 覆盖表整链路：**没覆盖时解析顺序不变**（老行为不回归）、保存后**缓存立刻被清**、
    /// 恢复默认能干净退回。
    ///
    /// "缓存被清"那条用**两张尺寸不同的图**验：不清缓存的话，第二次取到的还是第一张
    /// （4×4），用户看到的就是"点了保存没反应"。这条断言原本不存在，
    /// 而它正是派单里点名要防的那件事。
    /// </summary>
    private static void TestBarIconOverrides()
    {
        string dir = Path.Combine(Path.GetTempPath(), "ipqa-icons-" + Environment.TickCount64);
        BarIcons.DirOverrideForTest = dir;

        var bar = new BarSettings();
        BarEngineItem item = BarCatalog.Find("百度") ?? BarCatalog.All[0];
        string name = item.Name;

        try
        {
            /* ① 没接线：解析顺序退化成"迁移图标 → QA 资源 → 字母徽标"。 */
            BarCatalog.SetIconOverrideSource(null);
            BarCatalog.ClearIconCache();
            BitmapSource? plain = BarCatalog.IconFor(item, 28);
            Check("没接线时也能取到图标（老行为不回归）", plain != null);

            /* ② 接上空表：结果应当和没接线时一样（空表等价于没有覆盖）。 */
            BarCatalog.SetIconOverrideSource(() => bar.IconOverrides);
            CheckEqual("空覆盖表下取到的尺寸不变", BarCatalog.IconFor(item, 28)?.PixelWidth ?? -1,
                plain?.PixelWidth ?? -2);
            Check("空覆盖表下仍然没有覆盖项", !BarIcons.HasOverride(bar, name));

            /* ③ 保存一张 4×4 纯红：覆盖表里应当出现一条**纯文件名**，并且横条立刻能取到它。 */
            Check("保存自定义图标成功", BarIcons.SaveIcon(bar, name, SolidBitmap(4, 4, 0xFFFF0000), out string error), error);
            Check("覆盖表里出现了这个引擎", bar.IconOverrides.ContainsKey(name));
            string stored = bar.IconOverrides.TryGetValue(name, out string? v) ? v ?? "" : "";
            Check("覆盖表里存的是文件名（不是路径）", stored.Length > 0 && stored.IndexOfAny(new[] { '\\', '/' }) < 0, stored);
            Check("覆盖表的值带 custom_ 前缀", stored.StartsWith(BarIcons.SavePrefix, StringComparison.Ordinal), stored);
            CheckEqual("保存后立刻取到新图（不是缓存里的旧图）",
                BarCatalog.IconFor(item, 28)?.PixelWidth ?? -1, 4);
            Check("HasOverride 认得这条", BarIcons.HasOverride(bar, name));

            /* ④ 换一张 8×8：证明 ForgetIcon 真的把那一项清了（不清就还是 4）。 */
            Check("换第二张图成功", BarIcons.SaveIcon(bar, name, SolidBitmap(8, 8, 0xFF00FF00), out string error2), error2);
            CheckEqual("换图后立刻生效（缓存按项清掉了）",
                BarCatalog.IconFor(item, 28)?.PixelWidth ?? -1, 8);

            /* ⑤ 深拷贝必须把覆盖表带走（设置页"取消"靠它回滚）。 */
            BarSettings copy = bar.Clone();
            Check("Clone 带上覆盖表", copy.IconOverrides.ContainsKey(name));
            Check("Clone 的覆盖表不是同一个字典", !ReferenceEquals(copy.IconOverrides, bar.IconOverrides));

            /* ⑥ 内缩表：默认值写回去要删键，改了才留。 */
            BarIcons.SetInset(bar, name, 0.8);
            CheckEqual("内缩写进去了", BarIcons.InsetOf(bar, item), 0.8);
            BarIcons.SetInset(bar, name, 1.0);
            Check("内缩回到默认值时不留键", !bar.IconInsets.ContainsKey(name));
            BarIcons.SetInset(bar, name, 0.1);        // 越过下限
            CheckEqual("内缩被夹到下限", BarIcons.InsetOf(bar, item), BarIcons.MinInset);

            /* ⑦ EnsureDefaults 清洗：空的键丢掉，NaN 丢掉。 */
            bar.IconInsets[""] = 0.9;
            bar.IconOverrides[""] = "x.png";
            bar.EnsureDefaults();
            Check("空引擎名的内缩被丢掉", !bar.IconInsets.ContainsKey(""));
            Check("空引擎名的覆盖项被丢掉", !bar.IconOverrides.ContainsKey(""));

            /* ⑧ 恢复默认：键删掉、文件尽力删掉，横条下一次取到的是内置图标。 */
            Check("恢复默认返回 true（确实删掉了东西）", BarIcons.RemoveOverride(bar, name));
            Check("恢复默认后覆盖表为空", bar.IconOverrides.Count == 0);
            Check("恢复默认后 HasOverride 为假", !BarIcons.HasOverride(bar, name));
            CheckEqual("恢复默认后取到的尺寸变回内置图标",
                BarCatalog.IconFor(item, 28)?.PixelWidth ?? -1, plain?.PixelWidth ?? -2);
        }
        finally
        {
            BarCatalog.SetIconOverrideSource(null);
            BarCatalog.SetIconInsetSource(null);
            BarCatalog.ClearIconCache();
            BarIcons.DirOverrideForTest = null;
            try { if (Directory.Exists(dir)) Directory.Delete(dir, recursive: true); }
            catch (Exception ex) { CoreLog.Swallow(ex, "清理图标自检临时目录"); }
        }
    }

    /// <summary>
    /// 抠图的 C# 侧：**失败一律返回 null 且不抛**，错误码能翻成人话。
    ///
    /// 注：这一版 dll 是随程序发布的，所以"dll 不在"这条无法在自检里真造出来
    /// （要造就得先把输出目录里的 ipqa.dll 挪走，那会把同一次运行的其它用例一起搞红）。
    /// 这里能证的是另一半："参数是垃圾也不抛" —— 那正是降级到原图的前提。
    /// </summary>
    private static void TestQaMatte()
    {
        (BitmapSource? image, bool noBackground) = QaNative.MatteToPng(Array.Empty<byte>());
        Check("空字节返回 null（不抛）", image == null);
        Check("空字节不算没有背景", !noBackground);

        (byte[]? bad, bool badNoBg, int code) = QaNative.MatteToPngBytes(new byte[] { 1, 2, 3, 4 });
        Check("不是 PNG 的字节返回 null（不抛）", bad == null);
        Check("不是 PNG 的字节不算没有背景", !badNoBg);
        Check("错误码是「参数不对」或「解不开」", code == QaNative.MatteErrArg || code == QaNative.MatteErrDecode,
            code.ToString());

        Check("错误码 -5 翻成「没有可信背景」（不是失败）",
            QaNative.MatteErrorText(QaNative.MatteNoBackground) == "没有可信背景");
        Check("错误码 -5 与普通失败是两个不同的码", QaNative.MatteNoBackground != QaNative.MatteErrDecode);

        Check("日志文案里不出现用户文字（这里只验错误码表非空）",
            QaNative.MatteErrorText(0).Length > 0);
    }

    /// <summary>哨兵文本：用例结束时要断言它原样回到剪贴板。</summary>
    private const string GuardText = "哨兵-不要被换掉";

    /// <summary>假装被复制的文字。</summary>
    private const string CapturedText = "选中的那段话";

    /// <summary>
    /// 造一张纯色图（不经过任何渲染管线，任何线程都能调）。
    ///
    /// 用 <see cref="BitmapSource.Create"/> 而不是 <c>RenderTargetBitmap</c>：
    /// 后者要 Dispatcher，而自检跑在普通线程上。
    /// </summary>
    private static BitmapSource SolidBitmap(int width, int height, uint argb)
    {
        int stride = width * 4;
        var pixels = new byte[stride * height];
        for (int i = 0; i < pixels.Length; i += 4)
        {
            pixels[i + 0] = (byte)(argb & 0xFF);           // B
            pixels[i + 1] = (byte)((argb >> 8) & 0xFF);    // G
            pixels[i + 2] = (byte)((argb >> 16) & 0xFF);   // R
            pixels[i + 3] = (byte)((argb >> 24) & 0xFF);   // A
        }
        return BitmapSource.Create(width, height, 96, 96, PixelFormats.Bgra32, null, pixels, stride);
    }
}
