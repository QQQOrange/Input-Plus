using System;
using System.IO;
using System.Windows.Media.Imaging;

namespace InputPlus.Core.Bar;

/// <summary>
/// 自定义图标（图标编辑器的落盘侧）：文件名消毒、把任意图片写成 PNG、
/// 维护 <see cref="BarSettings.IconOverrides"/>、恢复默认。
///
/// ## 为什么文件名必须消毒
///
/// 覆盖表的值最终会被拼成 <c>&lt;数据目录&gt;\qa\icons\&lt;文件名&gt;</c> 去读，
/// 而**引擎名和文件名都是用户可控字符串**（引擎名来自 settings.json，
/// 文件名来自"浏览"选的那个文件）。把 <c>..\..\Windows\System32\x.png</c>
/// 拼进去就是一条路径穿越 —— 读还好，写就是任意位置覆盖。
///
/// 所以这里把"能进路径的东西"压成一条**只含安全字符、必定以 .png 结尾、
/// 非空**的文件名，并且调用方（<see cref="SaveIcon"/> /
/// <see cref="BarSettings.EnsureDefaults"/>）都只接受这个函数的输出。
///
/// ## 为什么保存时统一转成 PNG
///
/// 编辑器吃 png / jpg / webp / svg 四种输入，但覆盖表只指向 `.png`：
/// 解码路径只有一条（<see cref="BarCatalog.LoadImageFile"/>），出错面最小。
/// 转码本身**复用**既有的两条路（<c>SvgRenderer</c> / <c>QaNative.DecodeToPng</c>），
/// 不复制第二份 —— 那两条路上各有踩过的坑（WPF 不认 webp、svg 的尺寸换算）。
/// </summary>
public static class BarIcons
{
    /// <summary>
    /// **统一图标大小**：把图标裁到"看得见的那块"（可见内容的包围盒）。
    ///
    /// 为什么需要：这 399 个图标是从 Quick Achieve 搬来的 PNG，画布一样大（256×256），
    /// 但**主体在画布里占的比例各不相同** —— 有的顶满整块，有的四周留一圈透明。
    /// 横条按"整张图"等比缩放，于是留白多的那些看起来明显偏小，
    /// 一排图标高高低低，像没对齐。
    ///
    /// 做法：扫一遍 alpha，求出不透明像素的包围盒，裁掉外面的透明边。
    /// 裁完再交给 <c>Stretch="Uniform"</c> 等比铺满格子 —— 于是所有图标**看得见的部分**
    /// 一样大，而透明边不再占尺寸。
    ///
    /// 不放大、不拉伸、不改颜色：裁的是空边，画面本身一个像素都没动。
    /// 内容本来就顶满（宽高都 ≥92%）时直接返回原图，省一次位图分配。
    ///
    /// 缓存按**源位图实例**记（图标缓存本身就是按 引擎+尺寸 存的）：
    /// <see cref="BarCatalog.ClearIconCache"/> 会把这张表一起清掉，否则换图标之后
    /// 旧裁剪结果会一直挂着。
    /// </summary>
    internal static BitmapSource? ContentCropped(BitmapSource? src)
    {
        if (src == null) return null;

        lock (CropCache)
        {
            if (CropCache.TryGetValue(src, out BitmapSource? hit)) return hit;
        }

        BitmapSource cropped = CropToContent(src);

        lock (CropCache) CropCache[src] = cropped;
        return cropped;
    }

    /// <summary>清空裁剪缓存（跟着图标缓存一起清）。</summary>
    internal static void ClearCropCache()
    {
        lock (CropCache) CropCache.Clear();
    }

    private static readonly System.Collections.Generic.Dictionary<BitmapSource, BitmapSource> CropCache = new();

    /// <summary>低于这个 alpha 视为"透明边"。24/255 ≈ 9%，压掉抗锯齿造成的 1px 毛边。</summary>
    private const int AlphaFloor = 24;

    private static BitmapSource CropToContent(BitmapSource src)
    {
        try
        {
            int w = src.PixelWidth;
            int h = src.PixelHeight;
            if (w < 8 || h < 8) return src;      // 小到没有裁的意义

            /* 统一成 Pbgra32 再扫：索引色 / Bgr32（无 alpha）也能读，
             * 后者的 alpha 恒为 255，包围盒自然是整张图 → 走"顶满"分支返回原图。 */
            BitmapSource bmp = src.Format == System.Windows.Media.PixelFormats.Pbgra32
                               || src.Format == System.Windows.Media.PixelFormats.Bgra32
                ? src
                : new FormatConvertedBitmap(src, System.Windows.Media.PixelFormats.Pbgra32, null, 0);

            int stride = w * 4;
            var pixels = new byte[stride * h];
            bmp.CopyPixels(pixels, stride, 0);

            int minX = w, minY = h, maxX = -1, maxY = -1;
            for (int y = 0; y < h; y++)
            {
                int row = y * stride;
                for (int x = 0; x < w; x++)
                {
                    if (pixels[row + x * 4 + 3] < AlphaFloor) continue;
                    if (x < minX) minX = x;
                    if (x > maxX) maxX = x;
                    if (y < minY) minY = y;
                    if (y > maxY) maxY = y;
                }
            }

            if (maxX < minX || maxY < minY) return src;   // 整张全透明：没得裁

            int cw = maxX - minX + 1;
            int ch = maxY - minY + 1;

            /* 宽高都顶满 → 裁了也是同一张图（还多一次位图分配）。 */
            if (cw >= w * 0.92 && ch >= h * 0.92) return src;

            var rect = new System.Windows.Int32Rect(minX, minY, cw, ch);
            var result = new CroppedBitmap(bmp, rect);
            result.Freeze();
            return result;
        }
        catch (Exception ex)
        {
            /* 裁失败不该让图标消失 —— 原样返回，最坏就是"这一格偏小"。 */
            CoreLog.Swallow(ex, "按可见内容裁剪图标");
            return src;
        }
    }

    /// <summary>自定义图标文件名的前缀。一眼能和 Quick Achieve 迁过来的图标区分开。</summary>
    public const string SavePrefix = "custom_";

    /// <summary>消毒之后什么都没剩下时用的名字（不含扩展名）。</summary>
    public const string FallbackStem = "custom";

    /// <summary>文件名主干最长多少字符。留足余量给路径，避免撞 MAX_PATH(260)。</summary>
    private const int MaxStemLength = 48;

    /// <summary>
    /// 内缩的下限。0.6 是"图标还能看清是什么"的临界值 —— 再小就等于把一个
    /// 28px 的图标画成 17px，一行七个的时候根本认不出来是哪个引擎。
    /// </summary>
    public const double MinInset = 0.6;

    /// <summary>路径里绝对不允许出现的字符（Windows 的非法字符集 + 两个分隔符）。</summary>
    private static readonly char[] BadChars = { '\\', '/', ':', '*', '?', '"', '<', '>', '|' };

    /// <summary>
    /// Windows 的**设备名**：即使带扩展名也不能当文件名用（`CON.png` 一样打不开）。
    /// 名单是 MSDN 那份的完整版。
    /// </summary>
    private static readonly string[] ReservedNames =
    {
        "CON", "PRN", "AUX", "NUL",
        "COM1", "COM2", "COM3", "COM4", "COM5", "COM6", "COM7", "COM8", "COM9",
        "LPT1", "LPT2", "LPT3", "LPT4", "LPT5", "LPT6", "LPT7", "LPT8", "LPT9",
    };

    /// <summary>自定义图标目录（与 Quick Achieve 迁过来的图标同一个目录）。</summary>
    public static string IconsDir => DirOverrideForTest ?? Path.Combine(AppPaths.DataDir, "qa", "icons");

    /// <summary>自检用：把图标目录指到临时目录（否则用例会往用户真实数据目录里写 png）。</summary>
    internal static string? DirOverrideForTest { get; set; }

    /// <summary>
    /// 把任意字符串压成一个**安全的文件名主干**（不含扩展名、不含分隔符、非空）。
    ///
    /// 规则（顺序有讲究）：
    ///   ① 空 → 回退 <see cref="FallbackStem"/>；
    ///   ② 有路径分隔符时**只取最后一段**（`a/b` → `b`，`..\..\evil` → `evil`）——
    ///      取最后一段而不是整串拒绝，是因为用户从"浏览"里选文件时，
    ///      编辑器本来就会传文件名进来，多一道宽容没有坏处；
    ///   ③ 逐字符去掉非法字符与控制字符；
    ///   ④ 去掉所有 `..`（这是路径穿越真正靠的那件东西）；
    ///   ⑤ 去掉首尾的空白与点（`...` / ` .png ` 这类都会让 Windows 生成怪名字）；
    ///   ⑥ 命中设备名 → 回退 <see cref="FallbackStem"/>；
    ///   ⑦ 仍然为空 → 回退；最后截断到 <see cref="MaxStemLength"/>。
    /// </summary>
    public static string SanitizeStem(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return FallbackStem;

        string text = raw.Trim();

        // ② 只保留最后一段（两个分隔符都认：用户可能从别的程序里复制了正斜杠路径）
        int cut = text.LastIndexOfAny(new[] { '\\', '/' });
        if (cut >= 0 && cut + 1 < text.Length) text = text[(cut + 1)..];

        // ③ 非法字符与控制字符
        var sb = new System.Text.StringBuilder(text.Length);
        foreach (char c in text)
        {
            if (char.IsControl(c)) continue;
            if (Array.IndexOf(BadChars, c) >= 0) continue;
            sb.Append(c);
        }
        text = sb.ToString();

        // ④ 去掉 `..`（替换成空：`a..b` → `ab`，而不是把整串拒绝）
        text = text.Replace("..", "", StringComparison.Ordinal);

        // ⑤ 首尾空白与点
        text = text.Trim().Trim('.');

        // 去掉扩展名（保存时统一成 .png；不先去掉会得到 `a.png.png`）
        try
        {
            string nameOnly = Path.GetFileNameWithoutExtension(text);
            if (nameOnly.Length > 0) text = nameOnly;
        }
        catch (ArgumentException)
        {
            /* 到这一步理论上不会有非法字符了；万一有，用当前文本继续 */
        }

        // ⑥ 设备名（大小写不敏感，且**带扩展名也算**）
        foreach (string reserved in ReservedNames)
        {
            if (string.Equals(text, reserved, StringComparison.OrdinalIgnoreCase))
            {
                text = FallbackStem;
                break;
            }
        }

        // ⑦ 空 / 超长
        if (text.Length == 0) text = FallbackStem;
        if (text.Length > MaxStemLength) text = text[..MaxStemLength];
        return text;
    }

    /// <summary>安全文件名：主干 + <c>.png</c>。**覆盖表里存的就是它**。</summary>
    public static string SanitizeFileName(string? raw) => SanitizeStem(raw) + ".png";

    /// <summary>
    /// 某个引擎自定义图标该落到的文件名（保存时用）。
    ///
    /// 用**引擎名**消毒后加前缀：两个引擎名消毒后撞成同一个文件时，
    /// 后保存的那个会覆盖前一个 —— 这是已知且可接受的（它们本来就是同一个图标位）。
    /// </summary>
    public static string SaveFileName(string? engineName) => SavePrefix + SanitizeStem(engineName) + ".png";

    /// <summary>某个引擎自定义图标的完整路径（不保证文件存在）。</summary>
    public static string SavePath(string? engineName)
    {
        try { return Path.Combine(IconsDir, SaveFileName(engineName)); }
        catch (ArgumentException) { return ""; }
    }

    /// <summary>
    /// 把任意图片（png / jpg / webp / svg）转成 PNG 落盘，并写进覆盖表。
    ///
    /// 返回 true 表示成功；失败时 <paramref name="error"/> 是给人看的一句话
    /// （"这个文件解不开""写文件失败"），由界面直接显示 —— 图标编辑器的失败
    /// 必须是**用户能读懂**的，不能只在日志里留一行。
    /// </summary>
    public static bool SaveIcon(BarSettings bar, string? engineName, string? sourcePath, out string error)
    {
        error = "";
        if (bar == null) { error = "没有配置对象"; return false; }

        string name = (engineName ?? "").Trim();
        if (name.Length == 0) { error = "没有指定引擎"; return false; }
        if (string.IsNullOrWhiteSpace(sourcePath)) { error = "没有选择图片文件"; return false; }

        try
        {
            /* 解码复用同一条路（svg / webp / png 三档，见 BarCatalog.LoadImageFile）：
             * 这里**不自己判断后缀** —— "这个后缀到底是不是真图片"只有真的解一次才知道。 */
            BitmapSource? image = BarCatalog.LoadImageFile(sourcePath!, 256);
            if (image == null) { error = "这张图解不开（支持 png / jpg / webp / svg）"; return false; }
            return SaveIcon(bar, name, image, out error);
        }
        catch (Exception ex)
        {
            CoreLog.Warn("[图标编辑器] 保存图标失败：" + ex.Message);
            error = "写文件失败：" + ex.Message;
            return false;
        }
    }

    /// <summary>
    /// 同一件事的**内存版**：图片已经在手上（编辑器里可能刚抠过背景、刚圆过角，
    /// 它没有一个"源文件路径"可传）。
    ///
    /// <para>
    /// 为什么不让调用方先存成临时 PNG 再走上面那条路：那会多出一个临时文件的生命周期
    /// （谁删、什么时候删、杀进程后谁清），而这条链上唯一的落盘点是最终图标文件。
    /// </para>
    /// </summary>
    public static bool SaveIcon(BarSettings bar, string? engineName, BitmapSource? image, out string error)
    {
        error = "";
        if (bar == null) { error = "没有配置对象"; return false; }

        string name = (engineName ?? "").Trim();
        if (name.Length == 0) { error = "没有指定引擎"; return false; }
        if (image == null) { error = "还没有选图"; return false; }

        try
        {
            Directory.CreateDirectory(IconsDir);
            string target = SavePath(name);
            if (target.Length == 0) { error = "图标目录不可用"; return false; }

            /* 先写 .tmp 再 Move：直接写到目标文件上，横条那边此刻正好在解码
             * 就会读到半张图（PNG 解码器报错、或者画出一个只有上半截的图标）。 */
            string tmp = target + ".tmp";
            var encoder = new PngBitmapEncoder();
            encoder.Frames.Add(BitmapFrame.Create(image));
            using (var fs = new FileStream(tmp, FileMode.Create, FileAccess.Write, FileShare.None))
            {
                encoder.Save(fs);
            }
            File.Move(tmp, target, overwrite: true);

            bar.IconOverrides ??= new System.Collections.Generic.Dictionary<string, string>(StringComparer.Ordinal);
            bar.IconOverrides[name] = SaveFileName(name);

            /* ★ 保存之后必须让横条**重新取图标**：缓存里那一项还是旧图，
             * 不清的话用户看到的是"点了保存没反应"（这是这条功能唯一的
             * "看起来没生效"的坑）。 */
            BarCatalog.ForgetIcon(name);
            return true;
        }
        catch (Exception ex)
        {
            CoreLog.Warn("[图标编辑器] 保存图标失败：" + ex.Message);
            error = "写文件失败：" + ex.Message;
            return false;
        }
    }

    /// <summary>
    /// 把一张图片拷进图标目录，返回它的**文件名**（供 <see cref="EngineDef.IconFile"/> 用）。
    ///
    /// <para>
    /// 与 <see cref="SaveIcon(BarSettings, string?, string?, out string)"/> 的区别：
    /// 那条写的是 <see cref="BarSettings.IconOverrides"/>（"我给某个已有引擎换了个图标"），
    /// 这条写的是 <see cref="EngineDef.IconFile"/>（"这条自建引擎自带图标"）。
    /// 两张表语义不同，不能复用同一个写入点 —— 复用会让一条自建引擎在覆盖表里
    /// 也多出一条键，之后用户在图标编辑器里"恢复默认"就会把它的图标抹掉。
    /// </para>
    ///
    /// <para>
    /// 文件名用 <c>SavePrefix + 引擎名</c>：与图标编辑器同一条命名规则，
    /// 于是"两条自建引擎重名"的后果和"两个内置引擎重名"完全一致（后保存的覆盖前一个，
    /// 它们本来就是同一个图标位）。消毒只走 <see cref="SanitizeStem"/>，不自己判后缀 ——
    /// "这个后缀到底是不是真图片"只有真的解一次才知道。
    /// </para>
    /// </summary>
    /// <param name="sourcePath">用户选的那张图（png / jpg / webp / svg）。</param>
    /// <param name="stem">文件名主干（一般传引擎名）。</param>
    public static bool ImportIconFile(string? sourcePath, string? stem,
                                      out string fileName, out string error)
    {
        fileName = "";
        error = "";

        if (string.IsNullOrWhiteSpace(sourcePath)) { error = "没有选择图片文件"; return false; }

        try
        {
            BitmapSource? image = BarCatalog.LoadImageFile(sourcePath!, 256);
            if (image == null) { error = "这张图解不开（支持 png / jpg / webp / svg）"; return false; }

            Directory.CreateDirectory(IconsDir);
            string name = SavePrefix + SanitizeStem(stem) + ".png";
            string target = Path.Combine(IconsDir, name);

            /* 先写 .tmp 再 Move：横条那边此刻可能正在解码同一个文件，
             * 直接写会读到半张图（PNG 解码器报错或画出上半截）。 */
            string tmp = target + ".tmp";
            var encoder = new PngBitmapEncoder();
            encoder.Frames.Add(BitmapFrame.Create(image));
            using (var fs = new FileStream(tmp, FileMode.Create, FileAccess.Write, FileShare.None))
            {
                encoder.Save(fs);
            }
            File.Move(tmp, target, overwrite: true);

            /* 同名文件被覆盖时缓存里那一项还是旧图 —— 不清的话用户看到的是
             * "换了图标没反应"。**这里清整表**而不是按引擎清：本方法只知道
             * 文件名主干，不知道这条引擎的 Key（<c>c:slug</c>），
             * 而按一个错的东西去清比不清更坏（会漏掉真正那一项）。
             * 这是低频动作（新建/编辑一条引擎），清整表多解十来张图可以接受。 */
            BarCatalog.ClearIconCache();

            fileName = name;
            return true;
        }
        catch (Exception ex)
        {
            CoreLog.Warn("[引擎编辑器] 拷图标失败：" + ex.Message);
            error = "写文件失败：" + ex.Message;
            return false;
        }
    }

    /// <summary>
    /// 把一张内存里的图编码成 PNG 字节（编辑器里"抠图"这一步要的是字节，
    /// 因为 <c>ipqa_matte</c> 的入参就是 PNG 字节）。
    ///
    /// 返回 null 表示编码失败（图太大 / 像素格式怪），调用方当"没拿到"处理即可。
    /// </summary>
    public static byte[]? EncodePng(BitmapSource? image)
    {
        if (image == null) return null;
        try
        {
            var encoder = new PngBitmapEncoder();
            encoder.Frames.Add(BitmapFrame.Create(image));
            using var ms = new MemoryStream();
            encoder.Save(ms);
            byte[] bytes = ms.ToArray();
            return bytes.Length == 0 ? null : bytes;
        }
        catch (Exception ex)
        {
            CoreLog.Warn("[图标编辑器] 编码 PNG 失败：" + ex.Message);
            return null;
        }
    }

    /// <summary>
    /// 把图的四角磨圆（<paramref name="percent"/> 0~50，50 = 正圆）。
    ///
    /// <para>
    /// 用 <see cref="System.Windows.Media.DrawingVisual"/> + 圆角矩形裁剪再
    /// <c>RenderTargetBitmap</c> 渲染一次，而不是自己逐像素算 alpha：
    /// 后者要处理 Pbgra32 / Bgra32 / Indexed 若干种像素格式，还要给整个程序集开
    /// <c>AllowUnsafeBlocks</c>。渲染一次是几十微秒的事，而且抗锯齿还更好看。
    /// </para>
    ///
    /// <para>
    /// <b>必须在有 Dispatcher 的线程上调用</b>（界面线程）。<c>RenderTargetBitmap</c>
    /// 依赖渲染管线，自检的纯逻辑用例里不要碰它。
    /// </para>
    ///
    /// <para>
    /// 背景是**空的**（不是白色）：<c>RenderTargetBitmap</c> 初始全透明，裁剪之外的部分
    /// 保持 alpha=0，所以圆角是真的透明，不是画了四个白角。
    /// </para>
    /// </summary>
    public static BitmapSource? RoundCorners(BitmapSource? image, double percent)
    {
        if (image == null) return null;
        double pct = Math.Clamp(percent, 0, 50);
        if (pct <= 0.01) return image;

        try
        {
            int w = image.PixelWidth;
            int h = image.PixelHeight;
            if (w <= 0 || h <= 0) return image;

            /* 半径按**短边**算：50% 时正好是半个短边 = 胶囊/正圆。
             * 按长边算的话，细长图标在 50% 时会被切掉两头。 */
            double radius = Math.Min(w, h) * (pct / 100.0);

            var visual = new System.Windows.Media.DrawingVisual();
            using (System.Windows.Media.DrawingContext dc = visual.RenderOpen())
            {
                var clip = new System.Windows.Media.RectangleGeometry(
                    new System.Windows.Rect(0, 0, w, h), radius, radius);
                dc.PushClip(clip);
                dc.DrawImage(image, new System.Windows.Rect(0, 0, w, h));
                dc.Pop();
            }

            var rtb = new System.Windows.Media.Imaging.RenderTargetBitmap(
                w, h, 96, 96, System.Windows.Media.PixelFormats.Pbgra32);
            rtb.Render(visual);
            rtb.Freeze();
            return rtb;
        }
        catch (Exception ex)
        {
            CoreLog.Warn("[图标编辑器] 圆角处理失败，用原图：" + ex.Message);
            return image;
        }
    }

    /// <summary>
    /// 引擎数据自带的默认内缩（QA 原字段，有些图标自带宽白边）。
    ///
    /// 0 或 ≥1 一律当"不缩"：数据文件里出现过 0（脚本没填）和 1.0（明确不缩）两种，
    /// 直接把 0 当真实比例会画出"看不见的图标"。
    ///
    /// <b>只有这一处定义</b>：<see cref="BarCatalog.InsetFor"/>、<see cref="InsetOf"/>、
    /// <see cref="SetInset"/> 全走它 —— 三处各写一遍的话，"0 算不算不缩"迟早有一处改漏，
    /// 表现是"某个引擎的图标在设置页和横条上不一样大"。
    /// </summary>
    public static double DefaultInsetOf(BarEngineItem? item)
        => item != null && item.Inset > 0 && item.Inset < 1 ? item.Inset : 1.0;

    /// <summary>
    /// 某个引擎当前的图标内缩比例（覆盖表里有就用它，否则用引擎数据自带的）。
    ///
    /// 表键用 <see cref="BarEngineItem.Key"/>（内置 = 名字、自建 = <c>c:slug</c>）——
    /// 与 <see cref="BarCatalog.InsetFor"/> 同一口径。用显示名取的话，
    /// 自建引擎拖过的内缩永远读不回来（症状是"拖一下，重启又变回默认"）。
    /// </summary>
    public static double InsetOf(BarSettings? bar, BarEngineItem? item)
    {
        double fallback = DefaultInsetOf(item);
        if (item == null) return fallback;

        System.Collections.Generic.IReadOnlyDictionary<string, double>? map = bar?.IconInsets;
        if (map == null) return fallback;
        string key = item.Key;
        return key.Length > 0 && map.TryGetValue(key, out double value) && value > 0
            ? Math.Clamp(value, MinInset, 1.0)
            : fallback;
    }

    /// <summary>
    /// 写一条内缩比例。**与默认值相同就删键** —— 否则用户拖一下又拖回来，
    /// settings.json 里会永久多一条"和原值一样"的记录，以后想判断"这个引擎被改过吗"就没法判。
    ///
    /// <paramref name="key"/> 是 <see cref="BarEngineItem.Key"/>（不是显示名）。
    /// "默认值"那一步走 <see cref="BarEntries.ResolveOne"/> 解析，于是自建引擎的
    /// 数据文件默认内缩（<see cref="EngineDef.Inset"/>）也能算进来 ——
    /// 用 <see cref="BarCatalog.Find"/> 的话它只认名字，自建引擎会一律落到 1.0。
    /// </summary>
    public static void SetInset(BarSettings? bar, string? key, double value)
    {
        string name = (key ?? "").Trim();
        if (bar == null || name.Length == 0) return;

        bar.IconInsets ??= new System.Collections.Generic.Dictionary<string, double>(StringComparer.Ordinal);
        double fallback = DefaultInsetOf(BarEntries.ResolveOne(name, bar, null));
        double clamped = Math.Clamp(value, MinInset, 1.0);

        if (Math.Abs(clamped - fallback) < 0.001) bar.IconInsets.Remove(name);
        else bar.IconInsets[name] = clamped;
    }

    /// <summary>
    /// 恢复默认图标：从覆盖表删键 + 删文件。
    ///
    /// **删文件失败也删键** —— 否则用户看到的是"点了恢复默认，图标还是那个自定义的"，
    /// 而原因（文件被占用）只在日志里，谁也想不到。文件留着最多占几十 KB。
    /// </summary>
    public static bool RemoveOverride(BarSettings bar, string? engineName)
    {
        string name = (engineName ?? "").Trim();
        if (bar == null || name.Length == 0) return false;

        bool changed = false;
        try
        {
            if (bar.IconOverrides != null && bar.IconOverrides.Remove(name)) changed = true;
        }
        catch (Exception ex) { CoreLog.Swallow(ex, "恢复默认图标：删覆盖项"); }

        try
        {
            string path = SavePath(name);
            if (path.Length > 0 && File.Exists(path)) File.Delete(path);
        }
        catch (Exception ex) { CoreLog.Warn("[图标编辑器] 删除自定义图标失败（键已删）：" + ex.Message); }

        BarCatalog.ForgetIcon(name);
        return changed;
    }

    /// <summary>某个引擎是否已经有自定义图标（覆盖表里有它，且文件真的在）。</summary>
    public static bool HasOverride(BarSettings? bar, string? engineName)
    {
        string name = (engineName ?? "").Trim();
        if (bar?.IconOverrides == null || name.Length == 0) return false;
        if (!bar.IconOverrides.TryGetValue(name, out string? file) || string.IsNullOrWhiteSpace(file)) return false;
        try
        {
            string path = Path.Combine(IconsDir, SanitizeFileName(file));
            return File.Exists(path);
        }
        catch (ArgumentException) { return false; }
    }
}
