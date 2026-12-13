using System;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using InputPlus.Core.Glass;
using InputPlus.UI.Windows;

namespace InputPlus;

/// <summary>
/// 自检：亮度横条的**磨砂底**（v1.9.16）。
///
/// 背景：用户要求「横条背景用 qbar 弹窗那套默认背景，也就是 Windows 自己的磨砂接口」，
/// 并且「跟随系统白夜间切换颜色」。但横条的两个宿主都是**分层窗口**
/// （AllowsTransparency / WS_EX_LAYERED），系统亚克力在分层窗口上完全不生效，
/// 所以改成自己按同一套配方合成：抓屏 → 高斯模糊 → ThinAcrylic 的亮度层。
///
/// 这一组验**能被断言的部分**：尺寸、亮度层取值、模糊是否真的抹开了硬边、
/// 缓存分代、兜底优先级。其中"模糊生效"用硬边假抓屏量化
/// （输入相邻列亮度差 255，输出必须远小于它）—— 比肉眼看截图更硬。
/// 「观感像不像 Windows 亚克力」才靠屏上截图（INPUTPLUS_RENDER_OSD_ONSCREEN=1）。
///
/// ⚠ 自检**不真抓屏**：CI / 无人值守 / 锁屏的机器上抓屏会失败，那样测到的
/// 就不是渲染逻辑而是环境。抓屏走 <see cref="OsdBackdrop.CaptureOverrideForTest"/>
/// 注入的假位图，另外单独断言"抓屏失败时返回 null 且不抛"。
/// </summary>
public static partial class SelfTest
{
    private static void TestOsdGlassBackdrop()
    {
        if (Application.Current == null)
        {
            Skip("亮度横条磨砂底", "没有 WPF Application（需要渲染上下文才能合成位图）");
            return;
        }

        try
        {
            TestBackdropSizeAndFailure();
            TestBackdropLuminosity();
            TestBackdropBlurVisible();
            TestBackdropCacheByTheme();
            TestCardBackdropPrecedence();
        }
        finally
        {
            // 自检不能把假抓屏留给运行时：漏在这里的话真按下亮度键会贴一张纯白玻璃
            OsdBackdrop.CaptureOverrideForTest = null;
            OsdBackdrop.Bust();
        }
    }

    /// <summary>
    /// 自检 1：位图尺寸就是卡片像素尺寸；抓屏失败时必须返回 null 且**不抛**。
    ///
    /// 尺寸错了的后果不是"图小一点"：ImageBrush 是 Fill 铺满卡片的，
    /// 尺寸不对会把磨砂层拉伸/裁掉，圆角和卡片就对不齐。
    /// </summary>
    private static void TestBackdropSizeAndFailure()
    {
        OsdBackdrop.CaptureOverrideForTest = (x, y, w, h) => SolidShot(w, h, Colors.White);
        OsdBackdrop.Bust();

        BitmapSource? made = OsdBackdrop.TryRender(100, 200, 120, 60, 12, dark: false);

        Check("磨砂底的尺寸 == 传入的卡片像素尺寸",
            made != null && made.PixelWidth == 120 && made.PixelHeight == 60,
            made == null ? "TryRender 返回了 null" : $"{made.PixelWidth}×{made.PixelHeight}");

        /* 抓屏失败（锁屏、远程桌面、DRM 全屏）：必须安静地返回 null，
         * 让上层退回实心卡片色。抛出去的话整条亮度键路径就断了。 */
        OsdBackdrop.CaptureOverrideForTest = (x, y, w, h) => null;
        OsdBackdrop.Bust();

        bool threw = false;
        BitmapSource? none = null;
        try { none = OsdBackdrop.TryRender(100, 200, 120, 60, 12, dark: true); }
        catch (Exception) { threw = true; }

        Check("抓屏失败时返回 null 且不抛异常",
            none == null && !threw,
            threw ? "抛出异常了" : "返回了非 null");
    }

    /// <summary>
    /// 自检 2：亮度层的取值来自 <see cref="ThinAcrylic"/> 的**瞬态表面**亚克力配方
    /// （浅 #FCFCFC/0.85、深 #2C2C2C/0.966），不是这里另写的一串魔数 ——
    /// 这就是 Windows 音量横条那一组数，横条必须和它对齐。
    ///
    /// 断言分两层：
    ///   ① 常数关系（alpha = 浓度 × 255）；
    ///   ② 真拿一张纯白抓屏跑一遍，量输出中心像素的灰度
    ///      —— 纯白上叠亮度层之后正好是 255×(1−浓度) + 底色×浓度，能反过来证明
    ///      "这一层真的画进去了"，而不只是"字段算对了"。
    /// </summary>
    private static void TestBackdropLuminosity()
    {
        double aDark = ThinAcrylic.TransientVeilOpacity(true);
        double aLight = ThinAcrylic.TransientVeilOpacity(false);

        Check("亮度层浓度取自 ThinAcrylic 的瞬态表面配方（深 0.966 / 浅 0.85，不另写魔数）",
            OsdBackdrop.VeilOpacityForTest(true) == aDark
            && OsdBackdrop.VeilOpacityForTest(false) == aLight,
            $"深 {OsdBackdrop.VeilOpacityForTest(true):F4}、浅 {OsdBackdrop.VeilOpacityForTest(false):F4}");

        Check("瞬态表面配方就是音量横条那一组（浅 TintLuminosityOpacity 0.85、深 0.96 + TintOpacity 0.15）",
            Math.Abs(ThinAcrylic.TransientLightLuminosity - 0.85) < 1e-9
            && Math.Abs(ThinAcrylic.TransientDarkLuminosity - 0.96) < 1e-9
            && Math.Abs(ThinAcrylic.TransientDarkTintOpacity - 0.15) < 1e-9
            && ThinAcrylic.TransientLightTint == System.Windows.Media.Color.FromRgb(0xFC, 0xFC, 0xFC)
            && ThinAcrylic.TransientDarkTint == System.Windows.Media.Color.FromRgb(0x2C, 0x2C, 0x2C),
            $"浅 {ThinAcrylic.TransientLightLuminosity}、深 {ThinAcrylic.TransientDarkLuminosity}/{ThinAcrylic.TransientDarkTintOpacity}");

        double darkAlpha = aDark * 255.0;
        double lightAlpha = aLight * 255.0;

        Check("深色亮度层 alpha ≈ 等效浓度×255（±2）",
            Math.Abs(OsdBackdrop.VeilAlphaForTest(true) - darkAlpha) <= 2.0,
            $"期望 {darkAlpha:F1}，实际 {OsdBackdrop.VeilAlphaForTest(true)}");

        Check("亮色亮度层 alpha ≈ 等效浓度×255（±2）",
            Math.Abs(OsdBackdrop.VeilAlphaForTest(false) - lightAlpha) <= 2.0,
            $"期望 {lightAlpha:F1}，实际 {OsdBackdrop.VeilAlphaForTest(false)}");

        OsdBackdrop.CaptureOverrideForTest = (x, y, w, h) => SolidShot(w, h, Colors.White);

        OsdBackdrop.Bust();
        int darkLum = CenterLuma(OsdBackdrop.TryRender(0, 0, 96, 48, 8, dark: true));

        OsdBackdrop.Bust();
        int lightLum = CenterLuma(OsdBackdrop.TryRender(0, 0, 96, 48, 8, dark: false));

        Check("纯白抓屏上叠亮度层：暗色比亮色暗（压 #2C2C2C 0.966 vs 压 #FCFCFC 0.85）",
            darkLum >= 0 && lightLum >= 0 && darkLum < lightLum,
            $"{darkLum} vs {lightLum}");

        /* 亮度层的颜色**不再是纯黑纯白**，所以期望值要按"底色 × 浓度 + 背景 × (1−浓度)"算：
         *   · 暗色层（#2C2C2C 0.966）压**白**底 → 255×0.034 + 44×0.966 ≈ 52；
         *   · 亮色层（#FCFCFC 0.85）压**黑**底 → 0×0.15 + 252×0.85 ≈ 214。
         * 反过来测（暗压黑、亮压白）永远得到接近底色和接近 255 的两个数，什么都证明不了。 */
        int expectDark = (int)Math.Round(255.0 * (1.0 - aDark) + 0x2C * aDark);
        int expectLight = (int)Math.Round(0xFC * aLight);

        Check("暗色磨砂压白底后的灰度 ≈ 255×0.034 + 44×0.966（±3）",
            Math.Abs(darkLum - expectDark) <= 3,
            $"期望 {expectDark}，实际 {darkLum}");

        OsdBackdrop.CaptureOverrideForTest = (x, y, w, h) => SolidShot(w, h, Colors.Black);
        OsdBackdrop.Bust();
        int lightOnBlack = CenterLuma(OsdBackdrop.TryRender(0, 0, 96, 48, 8, dark: false));

        Check("亮色磨砂压黑底后的灰度 ≈ 252×0.85（±3）",
            Math.Abs(lightOnBlack - expectLight) <= 3,
            $"期望 {expectLight}，实际 {lightOnBlack}");
    }

    /// <summary>
    /// 自检 2.5：**模糊真的生效**。
    ///
    /// 这是整个改造里唯一"看不太出来"的一步：抓屏 + 叠亮度层之后，
    /// 哪怕完全忘了加 BlurEffect，横条看上去也只是一块带点桌面颜色的半透明板
    /// —— 用户要的"磨砂"却根本不在。所以这里用一张**左黑右白**的硬边假抓屏，
    /// 量输出中间一行上相邻两列的亮度跳变：
    ///   · 没模糊 → 跳变就是 255（亮度层只压对比度，压掉之后仍有 ~140）；
    ///   · 糊过之后 → 边被摊到几十个像素上，跳变只有个位数。
    /// 断言用的是"远小于 255"，比拿眼睛看截图可靠。
    /// </summary>
    private static void TestBackdropBlurVisible()
    {
        const int wPx = 240;
        const int hPx = 60;

        OsdBackdrop.CaptureOverrideForTest = (x, y, w, h) => HardEdgeShot(w, h);
        OsdBackdrop.Bust();

        BitmapSource? made = OsdBackdrop.TryRender(0, 0, wPx, hPx, 8, dark: true);

        if (made == null)
        {
            Check("高斯模糊把硬边抹开（相邻列最大亮度跳变 ≪ 255）", false,
                "TryRender 返回 null");
            return;
        }

        // 参考值：同一张硬边图的原始跳变（必然是 255），用来对照输出的衰减程度
        int rawStep = MaxNeighbourStep(HardEdgeShot(wPx, hPx));
        int blurredStep = MaxNeighbourStep(made);

        Check("高斯模糊把硬边抹开（相邻列最大亮度跳变 ≪ 255）",
            blurredStep >= 1 && blurredStep <= 48 && blurredStep * 4 < rawStep,
            $"输入跳变 {rawStep}，输出跳变 {blurredStep}（上限 48）");
    }

    /// <summary>
    /// 自检 3：缓存按"矩形 + 圆角 + 明暗 + 代次"分键。
    ///
    ///   · 同一键必须命中（图标补间每 16ms 重渲一次位图，每帧抓屏会把渲染线程拖死）；
    ///   · 明暗不同必须换图（亮/暗是两张不同的玻璃）；
    ///   · <see cref="OsdBackdrop.Bust"/> 之后必须重做（明暗切换作废缓存就靠这一下）。
    /// </summary>
    private static void TestBackdropCacheByTheme()
    {
        OsdBackdrop.CaptureOverrideForTest = (x, y, w, h) => SolidShot(w, h, Colors.White);

        OsdBackdrop.Bust();
        BitmapSource? first = OsdBackdrop.TryRender(0, 0, 120, 60, 12, dark: false);
        BitmapSource? again = OsdBackdrop.TryRender(0, 0, 120, 60, 12, dark: false);

        Check("同矩形同明暗 → 命中缓存（复用同一张图，不重复抓屏）",
            first != null && ReferenceEquals(first, again),
            first == null ? "第一次就返回 null" : "两次拿到的是不同的位图");

        BitmapSource? dark = OsdBackdrop.TryRender(0, 0, 120, 60, 12, dark: true);

        Check("明暗不同 → 不是同一张图（缓存按明暗区分）",
            dark != null && !ReferenceEquals(first, dark),
            dark == null ? "暗色返回 null" : "明暗不同却复用了同一张");

        OsdBackdrop.Bust();
        BitmapSource? afterBust = OsdBackdrop.TryRender(0, 0, 120, 60, 12, dark: false);

        Check("Bust() 之后同键也会重做（系统明暗切换作废磨砂缓存靠它）",
            afterBust != null && !ReferenceEquals(first, afterBust),
            afterBust == null ? "Bust 之后返回 null" : "Bust 之后仍然复用了旧图");
    }

    /// <summary>
    /// 自检 4：<see cref="OsdCard"/> 的兜底优先级。
    ///
    /// 「有图用图、无图落实心色」这一条如果被 SetPalette 覆盖掉，
    /// 表现就是"磨砂随机失效、横条又变回一块实心色板"——而 ApplyPalette
    /// 每次按键都会调 SetPalette，所以这条必须钉住。
    /// </summary>
    private static void TestCardBackdropPrecedence()
    {
        var cardColor = Color.FromArgb(0xFF, 0x2D, 0x2D, 0x2D);
        var accent = Color.FromRgb(0x4C, 0xC2, 0xFF);

        var card = new OsdCard();
        card.SetPalette(cardColor, Colors.White, Colors.White, accent);

        BitmapSource shot = SolidShot(120, 60, Colors.White);
        card.SetBackdrop(shot, cardColor);

        Check("有磨砂图：Glass 可见且是 ImageBrush，卡片底透明（磨砂能透出来）",
            card.GlassVisibleForTest
            && card.GlassBrushForTest is ImageBrush
            && IsFullyTransparent(card.CardBackgroundForTest),
            $"visible={card.GlassVisibleForTest} brush={card.GlassBrushForTest?.GetType().Name}"
            + $" card={DescribeBrush(card.CardBackgroundForTest)}");

        Check("磨砂层圆角 == 卡片圆角（不一致会在四角露方块）",
            Math.Abs(card.GlassRadiusForTest - card.Radius) < 1e-6,
            $"Glass={card.GlassRadiusForTest}，Card={card.Radius}");

        /* 关键回归：ApplyPalette 每次按键都会调 SetPalette —— 它不许把图盖掉 */
        card.SetPalette(cardColor, Colors.White, Colors.White, accent);

        Check("SetPalette 不会把磨砂图覆盖成实心底色",
            card.GlassVisibleForTest && IsFullyTransparent(card.CardBackgroundForTest),
            $"visible={card.GlassVisibleForTest} card={DescribeBrush(card.CardBackgroundForTest)}");

        card.SetBackdrop(null, cardColor);

        Check("没有磨砂图（抓屏失败）：Glass 收起、卡片底回到实心色（不是透明）",
            !card.GlassVisibleForTest
            && card.CardBackgroundForTest is SolidColorBrush solid
            && solid.Color.A == 0xFF,
            $"visible={card.GlassVisibleForTest} card={DescribeBrush(card.CardBackgroundForTest)}");
    }

    /* ---------------- 小工具 ---------------- */

    /// <summary>造一张纯色位图当"抓屏结果"（Pbgra32，不透明）。</summary>
    private static BitmapSource SolidShot(int width, int height, Color color)
    {
        int w = Math.Max(1, width);
        int h = Math.Max(1, height);
        int stride = w * 4;

        var pixels = new byte[stride * h];
        for (int i = 0; i < pixels.Length; i += 4)
        {
            pixels[i] = color.B;
            pixels[i + 1] = color.G;
            pixels[i + 2] = color.R;
            pixels[i + 3] = 0xFF;          // 抓屏抓到的像素永远是不透明的
        }

        BitmapSource bmp = BitmapSource.Create(
            w, h, 96, 96, PixelFormats.Pbgra32, null, pixels, stride);
        bmp.Freeze();
        return bmp;
    }

    /// <summary>
    /// 造一张**左黑右白**的硬边位图当"抓屏结果"。
    ///
    /// 用硬边而不是渐变，是因为要证明的恰恰是"边被抹开了"：
    /// 渐变图糊过之后还是渐变，量不出差别。
    /// </summary>
    private static BitmapSource HardEdgeShot(int width, int height)
    {
        int w = Math.Max(2, width);
        int h = Math.Max(1, height);
        int stride = w * 4;
        int edge = w / 2;

        var pixels = new byte[stride * h];
        for (int y = 0; y < h; y++)
        {
            int rowBase = y * stride;
            for (int x = 0; x < w; x++)
            {
                byte value = (byte)(x < edge ? 0x00 : 0xFF);
                int i = rowBase + x * 4;
                pixels[i] = value;
                pixels[i + 1] = value;
                pixels[i + 2] = value;
                pixels[i + 3] = 0xFF;
            }
        }

        BitmapSource bmp = BitmapSource.Create(
            w, h, 96, 96, PixelFormats.Pbgra32, null, pixels, stride);
        bmp.Freeze();
        return bmp;
    }

    /// <summary>
    /// 中间一行上**相邻两列**亮度差的最大值。
    /// 硬边是 255；高斯模糊之后这个值会掉到个位数（边缘被摊到几十列上）。
    /// </summary>
    private static int MaxNeighbourStep(BitmapSource? bmp)
    {
        if (bmp == null || bmp.PixelWidth < 2 || bmp.PixelHeight < 1) return -1;

        int y = bmp.PixelHeight / 2;
        int stride = bmp.PixelWidth * 4;
        var row = new byte[stride];
        bmp.CopyPixels(new Int32Rect(0, y, bmp.PixelWidth, 1), row, stride, 0);

        int max = 0;
        int previous = Luma(row, 0);
        for (int x = 1; x < bmp.PixelWidth; x++)
        {
            int current = Luma(row, x);
            int delta = Math.Abs(current - previous);
            if (delta > max) max = delta;
            previous = current;
        }

        return max;
    }

    /// <summary>从 Pbgra32 的行缓冲里取第 x 个像素的亮度（0~255）。</summary>
    private static int Luma(byte[] row, int x)
    {
        int i = x * 4;
        return (row[i + 2] * 299 + row[i + 1] * 587 + row[i] * 114) / 1000;
    }

    /// <summary>取中心像素的亮度（0~255）。抓屏图不透明，不用反预乘。</summary>
    private static int CenterLuma(BitmapSource? bmp)
    {
        if (bmp == null || bmp.PixelWidth <= 0 || bmp.PixelHeight <= 0) return -1;

        var px = new byte[4];
        bmp.CopyPixels(
            new Int32Rect(bmp.PixelWidth / 2, bmp.PixelHeight / 2, 1, 1), px, 4, 0);

        return (px[2] * 299 + px[1] * 587 + px[0] * 114) / 1000;
    }

    /// <summary>画刷是不是"全透明"（磨砂生效时卡片底必须是它）。</summary>
    private static bool IsFullyTransparent(Brush? brush) =>
        brush is SolidColorBrush s && s.Color.A == 0;

    private static string DescribeBrush(Brush? brush) =>
        brush is SolidColorBrush s ? $"#{s.Color.A:X2}{s.Color.R:X2}{s.Color.G:X2}{s.Color.B:X2}"
                                   : (brush?.GetType().Name ?? "(null)");
}
