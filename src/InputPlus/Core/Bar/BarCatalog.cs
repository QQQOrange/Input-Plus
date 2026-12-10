using System;
using System.Collections.Generic;
using System.Globalization;
using System.Reflection;
using System.Text.Json;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using InputPlus.Core.Icons;
using InputPlus.Core.Qa;

namespace InputPlus.Core.Bar;

/// <summary>一个分类标题 + 它的条目。设置页按这个分组渲染。</summary>
public sealed class BarCategory
{
    public string Title { get; init; } = "";
    public IReadOnlyList<BarEngineItem> Items { get; init; } = Array.Empty<BarEngineItem>();
}

/// <summary>
/// 横条引擎目录：读内嵌的 <c>Assets/bar-engines.json</c>（777 条 / 27 分类 / toolbar 7 条），
/// 以及"把一个引擎变成一张图"的全部退化逻辑。
///
/// 为什么是内嵌资源而不是磁盘文件：单文件发布之后磁盘上根本没有 Assets 目录，
/// 只有嵌进程序集才读得到（和 <c>gestures-builtin.json</c> 同一个理由）。
///
/// 图标解析顺序（**必须按这个顺序，不许调换**）：
///   1. <c>&lt;数据目录&gt;\qa\icons\&lt;覆盖表里的文件名&gt;</c> —— 用户在**图标编辑器**里
///      自己换过的图标（<see cref="BarSettings.IconOverrides"/>）。它排最前是因为
///      "我明确换过"的优先级高于一切自动推断；
///   2. <c>&lt;迁移图标目录&gt;\&lt;去后缀&gt;.png</c> —— Quick Achieve 用户自己换过的图标，
///      由 <c>ipqa_qa_import</c> 迁进来；
///   3. QA 资源目录里的原文件：
///      · <c>.png</c> 直接读；
///      · <c>.webp</c> 走 <see cref="QaNative.DecodeToPng"/>（WPF 自己不认 webp）；
///      · <c>.svg</c> 走项目已有的 <see cref="SvgRenderer"/>;
///   4. 都没有 → 画一个字母徽标（<see cref="BarEngineItem.Initial"/>）。
///
/// 解析结果进内存字典缓存，键是 <c>iconFile|size</c>。**不许**每次重画都去读盘：
/// 横条一次要摆 7~20 个图标，全走文件系统的话每次弹出都要多几十毫秒，
/// 而"弹出要快"正是这个功能唯一的体验指标。
/// </summary>
public static class BarCatalog
{
    /// <summary>内嵌资源名。与 csproj 里 <c>LogicalName</c> 必须逐字一致。</summary>
    private const string ResourceName = "InputPlus.Assets.bar-engines.json";

    private static readonly object Gate = new();
    private static bool _loaded;
    private static string _loadError = "";
    private static List<BarEngineItem> _all = new();
    private static List<BarCategory> _categories = new();
    private static List<string> _defaultToolbar = new();
    private static Dictionary<string, BarEngineItem> _byName = new(StringComparer.Ordinal);
    private static readonly Dictionary<string, BitmapSource?> IconCache = new(StringComparer.Ordinal);

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNameCaseInsensitive = true,   // 文件里是 camelCase，模型里是 PascalCase
    };

    /// <summary>全部条目（按文件里的分类顺序展开）。加载失败时是空表，不抛。</summary>
    public static IReadOnlyList<BarEngineItem> All { get { Load(); return _all; } }

    /// <summary>分类列表（设置页分组用）。</summary>
    public static IReadOnlyList<BarCategory> Categories { get { Load(); return _categories; } }

    /// <summary>默认进横条的 7 个引擎名，顺序照 QA 的 toolbar。</summary>
    public static IReadOnlyList<string> DefaultToolbar { get { Load(); return _defaultToolbar; } }

    /// <summary>
    /// 三个"动作"条目：识别 / 翻译 / 识图。
    ///
    /// 名字是**按钮上的字**，所以刻意选短：这三条没有品牌图标，走的是字母徽标
    /// （<see cref="BarEngineItem.Initial"/> 取首字），"以图搜图"取出来是个"以"，
    /// 放在一排 28px 方块里谁也认不出是什么 —— 改成"识图"，徽标就是"识"。
    ///
    /// **刻意不放进 <see cref="All"/> / <see cref="Categories"/>**：那 777 / 27 / 7
    /// 三个数字是转换脚本的验收标准（<c>tools/convert-qa-engines.py</c> 自带断言），
    /// 往里面塞三条人工条目会让"数据是不是转对了"这件事再也测不出来。
    /// 于是动作走一条独立的集合，只在 <see cref="Find"/> / <see cref="Resolve"/>
    /// 那一层与 777 条合流 —— 横条的配置是按**名字**存的，两条路必须都能查到名字。
    /// </summary>
    public static IReadOnlyList<BarEngineItem> Actions { get; } = new List<BarEngineItem>
    {
        new() { Name = "文字识别", Kind = "ocr",        Category = "动作" },
        new() { Name = "翻译",     Kind = "translate",  Category = "动作" },
        new() { Name = "识图",     Kind = "imgsearch",  Category = "动作" },
    };

    /// <summary>
    /// 新装用户的默认横条：<b>3 个动作 + QA 的 7 个引擎 = 10 个</b>。
    ///
    /// 顺序上动作排在最前 —— 它们是"点了就有反应"的本地动作，
    /// 而 7 个引擎是"跳出去搜索"，把动作放前面才符合"先处理、再外跳"的习惯。
    /// </summary>
    public static IReadOnlyList<string> DefaultItems
    {
        get
        {
            Load();
            var names = new List<string>();
            foreach (BarEngineItem action in Actions) names.Add(action.Name);
            foreach (string name in _defaultToolbar) names.Add(name);
            return names;
        }
    }

    /// <summary>
    /// 动作 + 全部 777 条（设置页按这个顺序列、按这个顺序落盘）。
    ///
    /// 设置页保存时是"遍历目录、按勾选筛"，如果只遍历 <see cref="All"/>，
    /// 三个动作会在**每次保存**时被静默丢掉 —— 用户改一次透明度就少三个格子。
    /// </summary>
    public static IReadOnlyList<BarEngineItem> Everything
    {
        get
        {
            Load();
            var list = new List<BarEngineItem>(Actions.Count + _all.Count);
            list.AddRange(Actions);
            list.AddRange(_all);
            return list;
        }
    }

    /// <summary>加载失败的原因（空 = 正常）。自检与日志用。</summary>
    public static string LoadError { get { Load(); return _loadError; } }

    /// <summary>按名字取条目。找不到返回 null（**不要**抛：设置文件里可能留着已被删掉的引擎名）。</summary>
    public static BarEngineItem? Find(string? name)
    {
        if (string.IsNullOrEmpty(name)) return null;

        /* 先查三个动作：它们的名字是写死的，**不依赖内嵌资源加载成功** ——
         * 就算 777 条那个 JSON 坏了（或者发布时漏了资源），
         * "点识别没反应"也不该被一个数据文件的问题连坐。 */
        foreach (BarEngineItem action in Actions)
        {
            if (string.Equals(action.Name, name, StringComparison.Ordinal)) return action;
        }

        Load();
        return _byName.TryGetValue(name, out var item) ? item : null;
    }

    /// <summary>把一串引擎名解析成条目，未知名字直接丢掉（保持顺序）。</summary>
    public static List<BarEngineItem> Resolve(IEnumerable<string>? names)
    {
        var result = new List<BarEngineItem>();
        if (names == null) return result;
        foreach (string name in names)
        {
            var item = Find(name);
            if (item != null) result.Add(item);
        }
        return result;
    }

    /// <summary>
    /// 取一个引擎的图标。<paramref name="size"/> 是边长（设备无关像素）。
    /// 永远不抛：哪一步都失败时返回字母徽标；连徽标都画不出来才返回 null。
    /// </summary>
    public static BitmapSource? IconFor(BarEngineItem item, int size)
    {
        if (item == null) return null;
        int px = Math.Clamp(size, 12, 96);

        /* 覆盖表（用户自己换过的图标）排在最前，且**参与缓存键** ——
         * 换了图标文件之后必须能从键上区分开，否则 ForgetIcon 只能清整表。
         * 键里用引擎名（而不是文件名）：文件名会随每次保存变化，名字不会。 */
        string? overrideFile = OverrideFor(item.Name);

        string key = overrideFile != null
            ? "\u0000ovr|" + item.Name + "|" + px
            : item.IconFile.Length == 0
                ? "\u0000badge|" + item.Initial + "|" + px
                : item.IconFile + "|" + px;

        lock (IconCache)
        {
            if (IconCache.TryGetValue(key, out var cached)) return cached;
        }

        BitmapSource? icon = LoadOverride(overrideFile, px)
                            ?? TryLoadFromDisk(item, px)
                            ?? BuildLetterBadge(item.Initial, px);

        lock (IconCache)
        {
            /* 再查一次：两个线程同时首次请求同一个图标时，
             * 后到的那个应当直接拿到先到的结果，而不是覆盖（覆盖会把
             * 一个已经 Freeze 的实例换掉 —— 本来无害，但会让"谁被缓存了"
             * 变得不可预期，所以干脆放弃第二次写入）。 */
            if (IconCache.TryGetValue(key, out var raced)) return raced;
            IconCache[key] = icon;
        }
        return icon;
    }

    /// <summary>清空图标缓存（换主题 / 换图标目录 / 自检里替换资源时用）。</summary>
    public static void ClearIconCache()
    {
        lock (IconCache) IconCache.Clear();
    }

    // ── 图标覆盖表（用户自己换过的图标） ──

    /// <summary>
    /// 覆盖表的**只读来源**（引擎名 → 文件名）。
    ///
    /// 为什么是一条委托而不是直接读 <c>AppSettings</c>：<see cref="BarCatalog"/> 是静态类、
    /// 活在 <c>Core</c> 层，手里没有"当前设置对象"；而设置对象是 <c>AppHost</c> 持有的。
    /// 委托只接一次（<c>AppHost</c> 构造 <c>BarService</c> 那一行旁边），读的是**活对象**，
    /// 于是设置页保存之后这里立刻跟着变，不需要重新接线。
    ///
    /// 为 null（自检、<c>--bar-demo</c>、还没接线）时一律当成"没有任何覆盖" ——
    /// 解析顺序退化成 v1.7 那三档，不抛不报。
    /// </summary>
    private static Func<IReadOnlyDictionary<string, string>?>? _overrideSource;

    /// <summary>
    /// "图标内缩"表的只读来源（引擎名 → 0.6~1.0）。
    ///
    /// 与覆盖表同一条路（委托读活对象），理由也一样：静态类不持有设置对象，
    /// 而设置页保存之后横条必须**立刻**按新值排版，不然用户拖完滑块看横条没变
    /// 会以为滑块坏了。
    /// </summary>
    private static Func<IReadOnlyDictionary<string, double>?>? _insetSource;

    /// <summary>接线：横条配置里的"图标内缩"表（见 <see cref="BarSettings.IconInsets"/>）。</summary>
    public static void SetIconInsetSource(Func<IReadOnlyDictionary<string, double>?>? source)
    {
        _insetSource = source;
    }

    /// <summary>
    /// 画这个引擎的图标时该用的内缩比例。
    ///
    /// <para>
    /// 优先用用户在图标编辑器里拖的那一档（<see cref="BarSettings.IconInsets"/>），
    /// 没改过就用数据文件自带的那一档（<see cref="BarEngineItem.Inset"/>，QA 原字段：
    /// 有些图标自带宽白边，不缩一点会显得比别的"大一圈"）。
    /// </para>
    ///
    /// <para>
    /// 夹在 <see cref="BarIcons.MinInset"/>~1.0：手改 settings.json 塞个 0.01 进去，
    /// 表现是"横条上有一格图标小得看不见"，用户根本想不到是配置里的数字。
    /// </para>
    /// </summary>
    public static double InsetFor(BarEngineItem? item)
    {
        if (item == null) return 1.0;
        double fallback = BarIcons.DefaultInsetOf(item);

        try
        {
            IReadOnlyDictionary<string, double>? map = _insetSource?.Invoke();
            if (map != null && item.Name.Length > 0 && map.TryGetValue(item.Name, out double value) && value > 0)
            {
                return Math.Clamp(value, BarIcons.MinInset, 1.0);
            }
        }
        catch (Exception ex)
        {
            CoreLog.Swallow(ex, "取图标内缩");
        }
        return fallback;
    }

    /// <summary>接线：谁能提供覆盖表。传 null 等于关掉这一档（自检用）。</summary>
    public static void SetIconOverrideSource(Func<IReadOnlyDictionary<string, string>?>? source)
    {
        _overrideSource = source;
        ClearIconCache();
    }

    /// <summary>
    /// 某个引擎的覆盖文件名（已消毒）；没有覆盖时返回 null。
    ///
    /// 值来自 settings.json，手改过的内容也能进来 —— 所以**这里再过一次消毒**
    /// （<see cref="BarIcons.SanitizeFileName"/>），不只依赖"写的时候消毒过"。
    /// </summary>
    private static string? OverrideFor(string? engineName)
    {
        if (string.IsNullOrEmpty(engineName)) return null;
        Func<IReadOnlyDictionary<string, string>?>? source = _overrideSource;
        if (source == null) return null;
        try
        {
            IReadOnlyDictionary<string, string>? map = source();
            if (map == null || !map.TryGetValue(engineName, out string? file)) return null;
            if (string.IsNullOrWhiteSpace(file)) return null;
            return BarIcons.SanitizeFileName(file);
        }
        catch (Exception ex)
        {
            CoreLog.Swallow(ex, "读图标覆盖表 " + engineName);
            return null;
        }
    }

    /// <summary>
    /// 只清**这一个引擎**的图标缓存。
    ///
    /// 图标编辑器保存/恢复之后调它。为什么不清整表：横条一次摆十来个图标，
    /// 清整表会让下一次弹出把十来张图全部重新解码（多几十毫秒），
    /// 而"弹出要快"是这个功能唯一的体验指标。
    ///
    /// 覆盖项用的缓存键是 <c>"\0ovr|引擎名|px"</c>，所以按名字前缀一把清掉
    /// 全部尺寸变体（28 / 40 / 96 各有一个键）。
    /// </summary>
    internal static void ForgetIcon(string? engineName)
    {
        if (string.IsNullOrEmpty(engineName)) return;
        string prefix = "\u0000ovr|" + engineName + "|";
        lock (IconCache)
        {
            var doomed = new List<string>();
            foreach (string key in IconCache.Keys)
            {
                if (key.StartsWith(prefix, StringComparison.Ordinal)) doomed.Add(key);
            }
            foreach (string key in doomed) IconCache.Remove(key);
        }
    }

    // ── 图标：磁盘四档 ──

    /// <summary>
    /// 读覆盖表指定的那个文件（文件名已消毒）。文件不在 / 读失败返回 null，
    /// 由调用方退到下一档 —— 用户手动删掉 qa\icons 里的文件不该让图标变空白。
    /// </summary>
    private static BitmapSource? LoadOverride(string? fileName, int px)
    {
        if (string.IsNullOrEmpty(fileName)) return null;
        try
        {
            string path = Path.Combine(BarIcons.IconsDir, fileName);
            if (!File.Exists(path)) return null;
            return LoadImageFile(path, px);
        }
        catch (Exception ex)
        {
            CoreLog.Swallow(ex, "读取自定义图标 " + fileName);
            return null;
        }
    }

    /// <summary>
    /// 按后缀把**一个图片文件**读成 <see cref="BitmapSource"/>。png / jpg / webp / svg 都吃。
    ///
    /// 这条函数是"图片 → 位图"的唯一出口：横条的图标解析、图标编辑器的预览/保存
    /// 都走它。复制第二份的代价是**两条路各踩一次同样的坑**（WPF 不认 webp、
    /// svg 要按像素尺寸渲染、png 必须 OnLoad+Freeze），实测那些坑都咬过人。
    /// </summary>
    internal static BitmapSource? LoadImageFile(string path, int px)
    {
        if (string.IsNullOrWhiteSpace(path)) return null;
        try
        {
            if (!File.Exists(path)) return null;

            string ext = Path.GetExtension(path).ToLowerInvariant();
            if (ext is ".webp" or ".jpg" or ".jpeg" or ".bmp" or ".gif")
            {
                /* 统一交给 Rust 侧解并重编码成 PNG：WPF 没有 webp 解码器，
                 * 而"这个后缀到底是不是真图片"只有真的解一次才知道。 */
                return QaNative.DecodeToPng(path);
            }
            if (ext is ".png" or ".ico")
            {
                return LoadBitmapFile(path);
            }
            if (ext == ".svg")
            {
                /* SvgRenderer 返回的是 ImageSource（通常是 RenderTargetBitmap）；
                 * 缓存字典要的是 BitmapSource，能转就转，转不了就当没有（走字母徽标）。 */
                try { return SvgRenderer.Render(path, px) as BitmapSource; }
                catch (Exception ex) { CoreLog.Swallow(ex, "渲染 SVG 图标 " + path); return null; }
            }
            return null;
        }
        catch (Exception ex)
        {
            CoreLog.Swallow(ex, "读取图片 " + path);
            return null;
        }
    }

    /// <summary>
    /// 从磁盘找图标：① 迁过来的用户图标 → ② QA 资源目录 → ③ 放弃（由调用方回落字母徽标）。
    ///
    /// <c>internal</c> 而不是 <c>private</c>：<c>--bar-demo</c> 要统计"到底几个图标
    /// 是真解出来的"。只看 <see cref="IconFor"/> 返回值做不到 —— 它**永远不会返回 null**
    /// （解不出来就画字母徽标），所以"图标全挂"这件事在界面上只表现为"变难看了"，
    /// 日志里一个字都没有。
    /// </summary>
    internal static BitmapSource? TryLoadFromDisk(BarEngineItem item, int px)
    {
        if (item.IconFile.Length == 0) return null;

        // ① 用户自定义图标（去后缀换成 .png）——迁移过来的那一份优先。
        try
        {
            string migrated = Path.Combine(MigratedIconsDir, Path.GetFileNameWithoutExtension(item.IconFile) + ".png");
            if (File.Exists(migrated))
            {
                var bmp = LoadBitmapFile(migrated);
                if (bmp != null) return bmp;
            }
        }
        catch (Exception ex) { CoreLog.Swallow(ex, "读取迁移图标 " + item.IconFile); }

        // ② QA 资源目录里的原文件。
        string root = IconsRoot;
        if (root.Length == 0) return null;

        string path;
        try { path = Path.Combine(root, item.IconFile); }
        catch (Exception ex) { CoreLog.Swallow(ex, "拼图标路径 " + item.IconFile); return null; }
        return LoadImageFile(path, px);
    }

    private static BitmapSource? LoadBitmapFile(string path)
    {
        try
        {
            /* OnLoad + Freeze：文件句柄立刻关掉，图片对象可以跨线程共享。
             * 不加 OnLoad 的话 BitmapImage 会懒加载，第一次真正画的时候
             * 文件可能已经被别的进程删了（QA 图标目录是外部目录，会被更新）。 */
            var bmp = new BitmapImage();
            bmp.BeginInit();
            bmp.CacheOption = BitmapCacheOption.OnLoad;
            bmp.CreateOptions = BitmapCreateOptions.IgnoreImageCache;
            bmp.UriSource = new Uri(path, UriKind.Absolute);
            bmp.EndInit();
            bmp.Freeze();
            return bmp;
        }
        catch (Exception ex)
        {
            CoreLog.Swallow(ex, "读取图标 " + path);
            return null;
        }
    }

    /// <summary>字母徽标：圆角色块 + 首字母。全部图标都缺的时候至少还能点。</summary>
    private static BitmapSource? BuildLetterBadge(string initial, int px)
    {
        try
        {
            var visual = new DrawingVisual();
            using (DrawingContext dc = visual.RenderOpen())
            {
                /* 底色用中性深灰而不是主题色：徽标要"看得出是同一种占位"，
                 * 跟品牌蓝撞色会让用户以为那是某个引擎的图标。 */
                var fill = new SolidColorBrush(Color.FromRgb(0x4A, 0x50, 0x5C));
                fill.Freeze();
                dc.DrawRoundedRectangle(fill, null, new Rect(0, 0, px, px), px / 5.0, px / 5.0);

                var text = new FormattedText(
                    initial,
                    CultureInfo.CurrentUICulture,
                    FlowDirection.LeftToRight,
                    new Typeface("Segoe UI"),
                    px * 0.52,
                    Brushes.White,
                    1.0);
                dc.DrawText(text, new Point((px - text.Width) / 2.0, (px - text.Height) / 2.0));
            }

            var rtb = new RenderTargetBitmap(px, px, 96, 96, PixelFormats.Pbgra32);
            rtb.Render(visual);
            rtb.Freeze();
            return rtb;
        }
        catch (Exception ex)
        {
            CoreLog.Swallow(ex, "画字母徽标 " + initial);
            return null;
        }
    }

    // ── 目录位置 ──

    /// <summary>
    /// 迁移过来的图标目录（<c>ipqa_qa_import</c> 将来把 QA 用户自定义图标写这儿）。
    /// 目录不存在也没关系 —— <see cref="File.Exists"/> 会返回 false，自然退到下一档。
    /// </summary>
    private static string MigratedIconsDir => Path.Combine(AppPaths.DataDir, "qa", "icons");

    private static string? _iconsRoot;
    private static bool _iconsRootChecked;

    /// <summary>
    /// QA 图标资源目录。找不到返回空串（全体走字母徽标，**不抛异常**）。
    ///
    /// 三级兜底，顺序即优先级：
    ///   ① 环境变量 <c>IP_QA_ASSETS</c>（指向 QA 仓库根、或它的 ui/data、或 icons 本身都认）；
    ///   ② exe 同目录的 <c>qa-assets/icons</c>（发布时把图标一起拷出去的情形）；
    ///   ③ 开发机上的 QA 源码仓库路径（**只在开发机上存在**，发布版走到这里必然落空）。
    ///
    /// 为什么允许写死第 ③ 档：图标只在开发/验收时用得上，让每个开发者都去配环境变量
    /// 才是真的麻烦；写了一年多都没出问题的前提是"它排在最后、且目录不存在直接跳过"。
    /// </summary>
    public static string IconsRoot
    {
        get
        {
            if (_iconsRootChecked) return _iconsRoot ?? "";
            _iconsRootChecked = true;
            _iconsRoot = ResolveIconsRoot();
            if (_iconsRoot == null)
            {
                CoreLog.Info("未找到 Quick Achieve 图标目录，横条图标将全部使用字母徽标");
            }
            else
            {
                CoreLog.Info("横条图标目录：" + _iconsRoot);
            }
            return _iconsRoot ?? "";
        }
    }

    private static string? ResolveIconsRoot()
    {
        var candidates = new List<string>();

        string? env = Environment.GetEnvironmentVariable("IP_QA_ASSETS");
        if (!string.IsNullOrWhiteSpace(env))
        {
            candidates.Add(Path.Combine(env, "ui", "data", "icons"));
            candidates.Add(Path.Combine(env, "icons"));
            candidates.Add(env);
        }

        candidates.Add(Path.Combine(AppContext.BaseDirectory, "qa-assets", "icons"));

        candidates.Add(@"D:\Local AI\git\Quick Achieve 源代码\ui\data\icons");

        foreach (string candidate in candidates)
        {
            try
            {
                if (Directory.Exists(candidate)) return candidate;
            }
            catch (Exception ex) { CoreLog.Swallow(ex, "探测图标目录 " + candidate); }
        }
        return null;
    }

    /// <summary>自检用：把"已经探测过"这件事重置，好让测试改完环境变量再探一次。</summary>
    internal static void ResetIconsRootProbeForTest()
    {
        _iconsRootChecked = false;
        _iconsRoot = null;
    }

    // ── 加载 ──

    private sealed class CatalogFile
    {
        public int Version { get; set; }
        public List<string> Toolbar { get; set; } = new();
        public List<CatalogCategory> Categories { get; set; } = new();
    }

    private sealed class CatalogCategory
    {
        public string Title { get; set; } = "";
        public List<BarEngineItem> Items { get; set; } = new();
    }

    private static void Load()
    {
        lock (Gate)
        {
            if (_loaded) return;
            _loaded = true;

            try
            {
                using Stream? stream = Assembly.GetExecutingAssembly().GetManifestResourceStream(ResourceName);
                if (stream == null)
                {
                    _loadError = "找不到内嵌资源 " + ResourceName;
                    CoreLog.Error("横条引擎目录加载失败：" + _loadError);
                    return;
                }

                var file = JsonSerializer.Deserialize<CatalogFile>(stream, JsonOptions);
                if (file == null)
                {
                    _loadError = "内嵌资源反序列化得到 null";
                    CoreLog.Error("横条引擎目录加载失败：" + _loadError);
                    return;
                }

                var all = new List<BarEngineItem>();
                var categories = new List<BarCategory>();
                var byName = new Dictionary<string, BarEngineItem>(StringComparer.Ordinal);

                foreach (CatalogCategory cat in file.Categories)
                {
                    var items = new List<BarEngineItem>();
                    foreach (BarEngineItem item in cat.Items)
                    {
                        /* 分类字段转换脚本已经写进每一条了；这里再兜一次，
                         * 万一以后有人手改了 JSON、漏了这个字段，分组不会散架。 */
                        if (string.IsNullOrEmpty(item.Category)) item.Category = cat.Title;
                        items.Add(item);
                        all.Add(item);
                        /* 同名条目保留**第一个**：QA 表里确实有重名（不同分类下的
                         * "首页"变体），横条按名字取用时取先出现的那个，
                         * "最近用过"也就不会指向一条用户从没点过的。 */
                        byName.TryAdd(item.Name, item);
                    }
                    categories.Add(new BarCategory { Title = cat.Title, Items = items });
                }

                _all = all;
                _categories = categories;
                _byName = byName;
                _defaultToolbar = file.Toolbar;
                _loadError = "";
                CoreLog.Info($"横条引擎目录已加载：{all.Count} 条 / {categories.Count} 分类 / toolbar {file.Toolbar.Count} 条");
            }
            catch (Exception ex)
            {
                _loadError = ex.Message;
                CoreLog.Error("横条引擎目录加载失败", ex);
            }
        }
    }
}
