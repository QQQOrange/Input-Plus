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

    /// <summary>
    /// 横条列表里的「分隔线」哨兵。
    ///
    /// 值与 Quick Achieve 完全一致（QA 的 <c>window.QS_SEP = '|'</c>）：
    /// 用户从 QA 迁过来的 <c>bar_list</c> 里如果有分隔线，原样搬过来就能直接认出来，
    /// 不需要在迁移脚本里做一次替换。
    ///
    /// 分隔线是**列表成员**（可拖、可移出、可删），不是"两根固定按钮之间那个装饰"——
    /// 这是 QA 的结构，也是用户能自己把 10 个引擎分组的唯一办法。
    /// </summary>
    public const string SeparatorName = "|";

    /// <summary>分隔线条目本身。单例：它没有任何按实例变化的状态。</summary>
    private static readonly BarEngineItem _separator = new()
    {
        Name = SeparatorName,
        Kind = "sep",
        Category = "布局",
    };

    /// <summary>取那个分隔线条目（给设置页的"添加到横条"用）。</summary>
    public static BarEngineItem Separator => _separator;

    /// <summary>这一条是不是分隔线。</summary>
    public static bool IsSeparator(BarEngineItem? item)
        => item != null && string.Equals(item.Kind, "sep", StringComparison.Ordinal);

    /// <summary>这个名字是不是分隔线哨兵。</summary>
    public static bool IsSeparatorName(string? name)
        => string.Equals(name, SeparatorName, StringComparison.Ordinal);

    /// <summary>
    /// 把"设置页勾选出来的结果"与"原来那份列表"合并，**保住结构 token 及其相对位置**。
    ///
    /// 为什么必须有这一步：设置页保存走的是
    /// <c>SelectedNames()</c> —— 它遍历 <see cref="Everything"/>（动作 + 777 条引擎）
    /// 按勾选筛。分隔线**不在那份目录里**（它不是引擎，也不该出现在"全部引擎"列表里），
    /// 所以用户辛苦摆好的分组线，只要动一下任意一项设置就会被静默丢掉。
    /// 这个 bug 的特征是"我摆的分隔线过一会儿自己没了"，而日志里一个字都没有。
    ///
    /// <para>
    /// ⚠ <b>v1.9.0（T01）起名单不再只有分隔线</b>：<c>c:</c>（自定义引擎）与
    /// <c>g:</c>（智能直达）同样不在 <see cref="Everything"/> 里，同样"不会被勾选"，
    /// 同样会被这一步静默抹掉 —— 症状比丢分隔线严重得多：
    /// 用户改一次透明度，自建引擎和直达条目**集体消失**。
    /// 判据统一收在 <see cref="BarEntries.IsStructural"/>，这里不再自己数 <c>"|"</c>
    /// （两处判据必然分叉，那就是下一次漏掉新前缀的原因）。
    /// 守门用例见 <c>SelfTest.BarEntries.cs</c> 里的
    /// <c>TestBarEntriesSurvivePickerSave</c>（"保存不丢分隔线/自定义引擎/直达"三条断言）。
    /// </para>
    ///
    /// 定位规则：按**原来列表里它前面已出现在新结果中的条目数**插入。
    /// 于是"用户取消了某一项勾选"不会让结构 token 漂到别的位置 ——
    /// 它仍然紧跟在原来那个邻居后面。
    ///
    /// <para>
    /// ⚠ <b>v1.9.0（T04c）起 <c>c:</c>/<c>g:</c> 的"保住"要看定义还在不在</b>：
    /// 这两种 token 虽然仍是结构 token（不在 <see cref="Everything"/> 里，选不中也选不掉），
    /// 但定义一个自建引擎/直达条目**本来就可以被取消勾选**。旧实现无条件保住，
    /// 症状是"我在设置页取消了自建引擎，保存之后它又回来了"——
    /// 关不掉的东西最终会被当成 bug 报上来。
    ///
    /// 现在的判据只有一条 <see cref="BarEntries.IsDefined"/>：
    /// · 定义还在 + 没出现在 <paramref name="selected"/> 里 → 用户主动取消，**不补**
    /// · 定义已经没了（悬空 token）→ 照旧保住，老配置原样加载
    /// · 分隔线 <c>"|"</c> → <see cref="BarEntries.IsDefined"/> 恒为 false，永远保住
    /// </para>
    /// </summary>
    /// <param name="bar">
    /// 当前横条配置。<c>c:</c>/<c>g:</c> 的定义表就在这里；传 null（自检、还没接线）
    /// 等于"所有定义都查不到"，于是退化成旧行为（结构 token 全部保住）。
    /// </param>
    public static List<string> MergeKeepingSeparators(
        IReadOnlyList<string>? selected, IReadOnlyList<string>? before, BarSettings? bar)
    {
        var result = new List<string>(selected ?? Array.Empty<string>());
        if (before == null || before.Count == 0 || result.Count == 0) return result;

        var keep = new HashSet<string>(result, StringComparer.Ordinal);
        var counted = new HashSet<string>(StringComparer.Ordinal);
        var seenStructural = new Dictionary<string, int>(StringComparer.Ordinal);

        /* 落位游标：`placed` = 已经处理过的"进了新结果"的非结构条目数；
         * anchorBase 是"当前这个锚点在新结果里的起始下标"（-1 = 需要现算），
         * pending 是"这个锚点上已经插进去几个结构 token"。
         *
         * 为什么要 pending：同一个锚点上有两个结构 token 时（两条分隔线、
         * 或"分隔线 + 自定义引擎"），各自插到 0 会把先后顺序颠倒 ——
         * 用户在 before 里怎么摆，merge 之后就得还是怎么摆。 */
        int placed = 0;
        int anchorBase = -1;
        int pending = 0;

        foreach (string token in before)
        {
            if (string.IsNullOrEmpty(token)) continue;

            if (BarEntries.IsStructural(token))
            {
                /* 定义还在的 c:/g: 不是"要保住的结构"，而是"用户摆上去的可勾选条目"：
                 * 勾了 —— 它已经在 selected 里（result 一开始就是 selected 的拷贝），
                 * 不需要这里做任何事；没勾 —— 那是主动取消，补回去就是关不掉。
                 * 只有"定义已经没了"的悬空 token 才落到下面的保住逻辑里，
                 * 于是老配置（T01 之前写的、或者用户手改 json 写坏的）加载行为逐字节不变。 */
                if (BarEntries.IsDefined(bar, token)) continue;

                /* 同一种结构 token 在 before 里可能出现多次（两条分隔线是合法布局），
                 * 所以按"这是第 k 次出现"决定要不要补：新结果里已经有 k 个了就不补。
                 *
                 * 这一段是给 T04 的 SelectedIds() 留的余量 —— 那时 selected 里
                 * 会带着 c:/g: 条目一起回来，不判次数就会一格变两格。 */
                seenStructural.TryGetValue(token, out int seen);
                seen++;
                seenStructural[token] = seen;
                if (CountIn(result, token) >= seen) continue;

                if (anchorBase < 0) anchorBase = AnchorAfter(result, counted, placed);
                result.Insert(Math.Min(anchorBase + pending, result.Count), token);
                pending++;
                continue;
            }

            /* 只统计**真的进了新结果**的条目，且同名只算一次
             * （目录里有 9 行是重名重复，去重之后 result 里只有一条）。
             * 注意：这与 <see cref="BarSettings.Items"/> 里"不去重"不冲突 ——
             * 那条说的是**用户在横条上摆两个百度**是合法布局；这里说的是
             * "目录里两条同名引擎"只算一格。 */
            if (!keep.Contains(token) || !counted.Add(token)) continue;

            placed++;
            anchorBase = -1;   /* 锚点整体右移了一位，下个结构 token 要重算 */
            pending = 0;
        }

        return result;
    }

    /// <summary>某个 token 在这个列表里出现几次（序数比较）。</summary>
    private static int CountIn(IReadOnlyList<string> list, string token)
    {
        int n = 0;
        for (int i = 0; i < list.Count; i++)
        {
            if (string.Equals(list[i], token, StringComparison.Ordinal)) n++;
        }
        return n;
    }

    /// <summary>
    /// "已经接受了 <paramref name="acceptedCount"/> 个可选条目"这个位置在
    /// <paramref name="result"/> 里的下标（即插在第几个元素之前）。
    ///
    /// 扫的时候只数 <paramref name="accepted"/> 里的值 —— 结构 token 本身不占一个"位"，
    /// 所以它们是"插在谁后面"而不是"把谁往后推一格"。
    /// </summary>
    private static int AnchorAfter(IReadOnlyList<string> result, HashSet<string> accepted, int acceptedCount)
    {
        if (acceptedCount <= 0) return 0;

        int seen = 0;
        for (int i = 0; i < result.Count; i++)
        {
            if (!accepted.Contains(result[i])) continue;
            seen++;
            if (seen >= acceptedCount) return i + 1;
        }
        return result.Count;
    }

    /// <summary>按名字取条目。找不到返回 null（**不要**抛：设置文件里可能留着已被删掉的引擎名）。</summary>
    public static BarEngineItem? Find(string? name)
    {
        if (string.IsNullOrEmpty(name)) return null;

        /* 分隔线排在最前：它的名字是单个 `|`，不可能与任何引擎重名，
         * 但它**必须在 Load() 之前**返回 —— 引擎表加载失败（资源缺失）时，
         * 用户已经摆好的分组线不该跟着一起消失。 */
        if (string.Equals(name, SeparatorName, StringComparison.Ordinal)) return _separator;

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
    /// 缓存键。<see cref="IconFor"/> 与 <see cref="TryGetCachedIcon"/> **必须**共用它 ——
    /// 键的构造规则一旦分叉，"有没有缓存"这个问题就永远答错，
    /// 表现是面板里的图标一遍遍重新解码（首屏变慢但功能正常，最难被发现的那种退化）。
    /// </summary>
    private static string CacheKeyFor(BarEngineItem item, int px, string? overrideFile)
    {
        /* JSON 里某个字段写成 null 时反序列化会把属性设成 null（字段初始化器的 "" 不生效），
         * 而面板建源那一刻就会对 780 条逐个问"缓存里有吗" —— 一条 null 就会把整屏打掉
         * （现场是 NullReferenceException，栈顶在 item.IconFile.Length）。这里统一洗成空串，
         * 与"没有图标文件"的语义一致。 */
        string iconFile = item.IconFile ?? "";

        /* 键里用 <see cref="BarEngineItem.Key"/>（= Id 或 Name）而不是 Name：
         * 自建引擎与直达条目的 Name 只是显示名（允许重名、也可以随手改），
         * 而 Id 才是它在配置里的身份。用 Name 拼键 → 改一次名字就等于换了一张缓存，
         * 更糟的是两条同名自建引擎会共用同一张图。内置条目 Id 为空、Key == Name，
         * 所以对既有的 777 条**逐字不变**。 */
        string key = item.Key ?? "";

        return overrideFile != null
            ? "\u0000ovr|" + key + "|" + px
            : iconFile.Length == 0
                /* 动作条目（ocr / translate / imgsearch）走几何绘制，键里必须带 kind：
                 * 用 Initial 当键的话三种 action 各自的首字不同倒也罢了，但万一以后
                 * 加一个"扫描"（同样是动作、首字不同）就会撞上同一张缓存的旧图。 */
                ? (IsActionKind(item.Kind)
                    ? "\u0000kind|" + (item.Kind ?? "") + "|" + px
                    : "\u0000badge|" + item.Initial + "|" + px)
                : iconFile + "|" + px;
    }

    /// <summary>
    /// **只看缓存**：这个引擎在这个尺寸下已经有解好的图了吗。
    ///
    /// 为什么需要它：面板的图标泵要判断"这一颗还要不要排队"。直接调
    /// <see cref="IconFor"/> 做不到这件事 —— 它在未命中时会**当场解码**，
    /// 而"排队"的全部意义正是"别当场解码"。
    ///
    /// 只读、不写缓存、不读盘、不抛（覆盖表读失败时按"没有覆盖"算，
    /// 与 <see cref="IconFor"/> 的降级路径一致 —— 那次查询只是少命中一次缓存，
    /// 不影响任何渲染结果）。
    /// </summary>
    internal static bool TryGetCachedIcon(BarEngineItem? item, int size, out BitmapSource? icon)
    {
        icon = null;
        if (item == null) return false;
        if (IsSeparator(item)) return false;

        int px = Math.Clamp(size, 12, 96);
        string key = CacheKeyFor(item, px, OverrideFor(item.Key));

        lock (IconCache)
        {
            /* 值可能是 null（那次解码彻底失败、连字母徽标都画不出来）。
             * 这种情况下返回 true —— "已经试过了"，不该再排一次队。 */
            if (IconCache.TryGetValue(key, out BitmapSource? cached))
            {
                icon = cached;
                return true;
            }
        }
        return false;
    }

    /// <summary>
    /// 取一个引擎的图标。<paramref name="size"/> 是边长（设备无关像素）。
    /// 永远不抛：哪一步都失败时返回字母徽标；连徽标都画不出来才返回 null。
    /// </summary>
    public static BitmapSource? IconFor(BarEngineItem item, int size)
    {
        if (item == null) return null;
        /* 分隔线没有图标：它画出来是一根线，由窗口自己画（见 SelectionBarWindow）。
         * 这里返回 null 而不是"画个空白"，是为了让窗口那条
         * `icon != null` 的分支走 else —— 那个 else 会给字母徽标，
         * 而分隔线的 Initial 是空串，画出来是一个看不见但占位的方块。 */
        if (IsSeparator(item)) return null;
        int px = Math.Clamp(size, 12, 96);

        /* 覆盖表（用户自己换过的图标）排在最前，且**参与缓存键** ——
         * 换了图标文件之后必须能从键上区分开，否则 ForgetIcon 只能清整表。
         * 键里用 <see cref="BarEngineItem.Key"/>（而不是文件名、也不是显示名）：
         * 文件名会随每次保存变化，显示名会被用户随手改，而 Key 是这一格在配置里的身份。 */
        string? overrideFile = OverrideFor(item.Key);
        string key = CacheKeyFor(item, px, overrideFile);

        lock (IconCache)
        {
            if (IconCache.TryGetValue(key, out var cached)) return cached;
        }

        BitmapSource? icon = LoadOverride(overrideFile, px)
                            ?? TryLoadFromDisk(item, px)
                            ?? BuildKindBadge(item.Kind, px)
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
        /* 裁剪缓存按源位图实例记，图标缓存清了之后那些源位图再也不会被用到 ——
         * 不清的话这张表会一直握着已经淘汰的位图（换一次图标漏一批）。 */
        BarIcons.ClearCropCache();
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
            if (map != null && item.Key.Length > 0 && map.TryGetValue(item.Key, out double value) && value > 0)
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
    /// <paramref name="key"/> 是 <see cref="BarEngineItem.Key"/>（内置 = 名字、
    /// 自建 = <c>c:slug</c>、直达 = <c>g:xxxx</c>）—— **不是**显示名。
    /// 覆盖表 <see cref="BarSettings.IconOverrides"/> 的键与它同一口径，
    /// 于是自建引擎换的图标才真的会被读到（用显示名取的话，用户改一次名字图标就没了）。
    ///
    /// 值来自 settings.json，手改过的内容也能进来 —— 所以**这里再过一次消毒**
    /// （<see cref="BarIcons.SanitizeFileName"/>），不只依赖"写的时候消毒过"。
    /// </summary>
    private static string? OverrideFor(string? key)
    {
        if (string.IsNullOrEmpty(key)) return null;
        Func<IReadOnlyDictionary<string, string>?>? source = _overrideSource;
        if (source == null) return null;
        try
        {
            IReadOnlyDictionary<string, string>? map = source();
            if (map == null || !map.TryGetValue(key!, out string? file)) return null;
            if (string.IsNullOrWhiteSpace(file)) return null;
            return BarIcons.SanitizeFileName(file);
        }
        catch (Exception ex)
        {
            CoreLog.Swallow(ex, "读图标覆盖表 " + key);
            return null;
        }
    }

    /// <summary>
    /// 只清**这一格**的图标缓存。
    ///
    /// 图标编辑器保存/恢复之后调它。为什么不清整表：横条一次摆十来个图标，
    /// 清整表会让下一次弹出把十来张图全部重新解码（多几十毫秒），
    /// 而"弹出要快"是这个功能唯一的体验指标。
    ///
    /// 覆盖项用的缓存键是 <c>"\0ovr|Key|px"</c>，所以按 Key 前缀一把清掉
    /// 全部尺寸变体（28 / 40 / 96 各有一个键）。
    /// <paramref name="key"/> 与 <see cref="OverrideFor"/> 同一口径（<see cref="BarEngineItem.Key"/>）。
    /// </summary>
    internal static void ForgetIcon(string? key)
    {
        if (string.IsNullOrEmpty(key)) return;
        string prefix = "\u0000ovr|" + key + "|";
        lock (IconCache)
        {
            var doomed = new List<string>();
            foreach (string cacheKey in IconCache.Keys)
            {
                if (cacheKey.StartsWith(prefix, StringComparison.Ordinal)) doomed.Add(cacheKey);
            }
            foreach (string cacheKey in doomed) IconCache.Remove(cacheKey);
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
    /// <summary>
    /// 三个**动作**（文字识别 / 翻译 / 识图）的图标：几何绘制，不依赖字体或图片文件。
    ///
    /// ## 为什么需要它
    ///
    /// <see cref="Actions"/> 里那三条是没有 <c>IconFile</c> 的（它们不是 QA 目录里的
    /// 网页引擎，QA 那边这三格的图标是前端内联画的）。于是
    /// <see cref="TryLoadFromDisk"/> 第一行就 `IconFile.Length == 0 → null`，
    /// 一路落到字母徽标 —— 而它们恰好是横条**最左边三个格子**。
    ///
    /// 结果就是：横条一弹出来，前三个是「字」「翻」「识」三个灰底方块。
    /// 用户对这套功能的第一印象全在这三格上，"没做完"的观感主要来自这里。
    ///
    /// ## 为什么用画的不去打包图片
    ///
    /// 这三个是**程序自己的动作**，不是第三方品牌。给品牌图标打包是必要的
    /// （399 个，见 <see cref="QaIconsPack"/>）；给自己的三个按钮再塞三张位图，
    /// 换来的只是"换肤时要重新导出"。几何绘制跟着主题走、任意尺寸都清晰、
    /// 也不占包体。
    ///
    /// 返回 null 表示"不是动作条目"，由调用方继续往字母徽标退 —— 不抛。
    /// </summary>
    /// <summary>
    /// 三个内置动作的 kind（它们没有图标文件，图标由 <see cref="BuildKindBadge"/> 画）。
    ///
    /// <c>internal</c> 是给 <c>--bar-demo</c> 用的：那边统计"磁盘解出几个"，
    /// 而动作条目永远不会从磁盘解出 —— 不分出来就会一直报"3 个字母徽标"，
    /// 让人以为这三个还在退化成灰方块。
    /// </summary>
    internal static bool IsActionKind(string kind)
        => kind is "ocr" or "translate" or "imgsearch";

    private static BitmapSource? BuildKindBadge(string kind, int px)
    {
        if (!IsActionKind(kind)) return null;

        try
        {
            var visual = new DrawingVisual();
            using (DrawingContext dc = visual.RenderOpen())
            {
                /* 与字母徽标同一个底：三个动作和"解不出图标的引擎"应该看起来
                 * 是同一类东西（都是我们的占位），而不是三种风格。 */
                var fill = new SolidColorBrush(Color.FromRgb(0x4A, 0x50, 0x5C));
                fill.Freeze();
                dc.DrawRoundedRectangle(fill, null, new Rect(0, 0, px, px), px / 5.0, px / 5.0);

                var pen = new Pen(Brushes.White, Math.Max(1.0, px / 13.0))
                {
                    StartLineCap = PenLineCap.Round,
                    EndLineCap = PenLineCap.Round,
                };
                pen.Freeze();

                double p = px;
                switch (kind)
                {
                    case "ocr":
                        /* 一个取景框 + 里面两条文字线：扫一块区域、认出几行字。 */
                        dc.DrawRectangle(null, pen, new Rect(p * 0.20, p * 0.24, p * 0.60, p * 0.52));
                        dc.DrawLine(pen, new Point(p * 0.30, p * 0.41), new Point(p * 0.70, p * 0.41));
                        dc.DrawLine(pen, new Point(p * 0.30, p * 0.58), new Point(p * 0.58, p * 0.58));
                        break;

                    case "translate":
                        /* 一个大写 A（两条斜边 + 一横）：最不容易被误认的"翻译"符号。 */
                        dc.DrawLine(pen, new Point(p * 0.24, p * 0.74), new Point(p * 0.46, p * 0.26));
                        dc.DrawLine(pen, new Point(p * 0.46, p * 0.26), new Point(p * 0.68, p * 0.74));
                        dc.DrawLine(pen, new Point(p * 0.32, p * 0.58), new Point(p * 0.60, p * 0.58));
                        break;

                    default:
                        /* 识图：相框 + 太阳 + 一道山脊，和系统"图片"图标的读法一致。 */
                        dc.DrawRectangle(null, pen, new Rect(p * 0.20, p * 0.24, p * 0.60, p * 0.52));
                        dc.DrawEllipse(null, pen, new Point(p * 0.36, p * 0.40), p * 0.07, p * 0.07);
                        dc.DrawLine(pen, new Point(p * 0.24, p * 0.70), new Point(p * 0.46, p * 0.50));
                        dc.DrawLine(pen, new Point(p * 0.46, p * 0.50), new Point(p * 0.76, p * 0.70));
                        break;
                }
            }

            var rtb = new RenderTargetBitmap(px, px, 96, 96, PixelFormats.Pbgra32);
            rtb.Render(visual);
            rtb.Freeze();
            return rtb;
        }
        catch (Exception ex)
        {
            CoreLog.Swallow(ex, "画动作图标 " + kind);
            return null;
        }
    }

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
    /// 按优先级：
    ///   ① 环境变量 <c>IP_QA_ASSETS</c>（指向 QA 仓库根、或它的 ui/data、或 icons 本身都认）——
    ///      开发和验收时用，能直接看到"改一张图立刻生效"；
    ///   ② <c>&lt;数据目录&gt;\qa\assets\icons</c> —— **生产主路径**：程序集里嵌着一份
    ///      399 张图的 zip（见 <see cref="QaIconsPack"/>），首次需要时解到这里；
    ///   ③ exe 同目录的 <c>qa-assets/icons</c> —— 有人把图标单独拷过来的情形。
    ///
    /// ⚠ v1.8.8 之前这里还有第 ④ 档：写死的 <c>D:\Local AI\git\Quick Achieve 源代码\ui\data\icons</c>。
    /// 那条路径让**开发机**上的验收一直是绿的（图标能解出 7 个），却让任何其它机器
    /// 100% 落到字母徽标 —— 而界面上只表现为"变难看了"一点，日志里也只有一行 INFO。
    /// 开发便利不该以"发布版必然退化"为代价，所以整条删掉，改为 ①②③：
    /// 想在开发机上用原始图标，设 <c>IP_QA_ASSETS</c> 即可，这条本来就支持。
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

        /* 嵌入包解出来的那一份。EnsureExtracted 幂等：已经解过就是一次
         * File.ReadAllText 判断，不会每帧都写盘。放在这里而不是只在启动时调用，
         * 是因为 ----bar-demo / 自检这些入口根本不走 AppHost 的启动序列。 */
        try { QaIconsPack.EnsureExtracted(); } catch { }
        candidates.Add(QaIconsPack.TargetDir);

        candidates.Add(Path.Combine(AppContext.BaseDirectory, "qa-assets", "icons"));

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
