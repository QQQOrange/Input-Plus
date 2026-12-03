using InputPlus.Core.Settings;

namespace InputPlus.Core.Input;

/// <summary>
/// 文本片段的匹配规则（纯函数，便于自检）。
///
/// ## 为什么规则定得这么"小气"
///
/// 片段展开是**不可逆的输入副作用**：一旦在正常打字时误触发，
/// 用户看到的是一段话被替换成别的东西，比"没反应"糟糕得多。
/// 所以宁可少匹配，也不要错匹配：
///
///   ① 触发词必须落在**词边界**上 —— 前一个字符不能是字母/数字，
///      于是 `email` 不会在 `myemail` 里被触发；
///   ② 只认**非字母数字开头**的触发词（`;mail`、`/sig`）——
///      正常打字几乎不会出现这种前缀；
///   ③ 字母大小写**不**敏感（2026-12-03 起）—— `;IPDV` 能触发 `;ipdv`。
///
///      ⚠ 这一条是**行为变更，不是修回退**。从 4.5.41 初版到 2026-12-03，
///      这里一直是"完全大小写敏感"（原注释写的是「`;Mail` 和 `;mail` 是两条不同的片段」，
///      `git log -S "OrdinalIgnoreCase" -- SnippetMatcher.cs` 在该文件历史上零命中）。
///      用户现在要求"大写也能触发"，所以语义改成不敏感；为了不把老配置里
///      真的并存的大小写两条变成"看运气"，同时定下取舍顺序（见 <see cref="MatchSpan"/>）：
///        · 最长优先（更具体的触发词赢）；
///        · 等长时**大小写完全一致**的那条优先；
///        · 仍然并列 → 配置列表里靠前的。
///      长度不受影响（ASCII 大小写折叠是 1:1），所以"删几个字符"的算法一个字都没动。
/// </summary>
public static class SnippetMatcher
{
    /// <summary>缓冲区最多记多少字符（够放几个触发词，也防止无限增长）。</summary>
    public const int MaxBuffer = 64;

    /// <summary>
    /// 这个字符算"词字符"吗（ASCII 字母 / 数字 / 下划线）。
    ///
    /// 刻意**只认 ASCII**：中文别名（「中文」「地址」这种）在钩子层是打不出来的，
    /// 所以它们从"编辑框里的真实文本"匹配（见 TextMirror）。若把汉字也算词字符，
    /// 这些触发词会被 IsValidTrigger 直接判非法、保存后永远不生效 —— 用户看到
    /// 的就是"别名只能设英文"。
    /// </summary>
    public static bool IsWordChar(char c)
        => c is >= 'a' and <= 'z' or >= 'A' and <= 'Z' or >= '0' and <= '9' or '_';

    /// <summary>
    /// 把全角/中文标点折成它对应的半角 ASCII。
    ///
    /// 为什么必须折：击键钩子只能看到**物理键**。中文输入法下打 `、`
    /// 按的是 `\` 键，缓冲区里记的也是 `\`；而用户在别名里写的触发词是
    /// `、mail` —— 不折就永远匹配不上，表现就是"改成 `、` 之后不触发了"。
    ///
    /// 折叠是 1:1 的（一个字符换一个字符），所以下标运算不用改。
    ///
    /// ★ 2026-11-29：表里的 40 多个符号**不够**。输入法从"符号面板 / 软键盘"
    /// 打出来的字符并不总是 U+FF01–U+FF5E 那一段全角形式 —— 微软拼音送 `；`、
    /// 有的输入法送 `﹔`(U+FE54)、`︓`(U+FE13) 这类"兼容形式"，还有人在全角模式下
    /// 打出 `ｍａｉｌ`。这些表里一个都没有，于是"用输入法打符号触发别名"时
    /// 缓冲区与触发词永远对不上 —— 用户看到的就是"这条功能没了"。
    ///
    /// 所以表后面再补一层 **Unicode NFKC**：它把"兼容形式 / 全角字母数字 / 全角标点"
    /// 一律折成半角标准形式，覆盖整段 U+FF00 与 U+FE30–U+FE6F。
    /// 只接受**折完仍然是单字符**的结果（保持 1:1，下标才能直接当删除数用）；
    /// 折成多字符的（`㎡` → `m2`）原样返回，宁可对不上也不改长度。
    /// </summary>
    public static char Fold(char c)
    {
        /* ASCII 一条快路：每个键都会走这里（缓冲区逐字符折），别为它分配字符串。
         * 表里也不会有 ASCII 的映射，所以先返回是等价的。 */
        if (c < 0x80) return c;

        char mapped = FoldTable(c);
        if (mapped != c) return mapped;

        /* 表里没有、又不是 ASCII：试 NFKC（只有这种"输入法打出来的怪字符"才会走到）。 */
        return FoldCompat(c);
    }

    /// <summary>手写表：NFKC 不处理的那些（`、` `。` `「」` 之类的中文标点在这里定）。</summary>
    private static char FoldTable(char c) => c switch
    {
        '、' => '\\',
        '。' => '.',
        '，' => ',',
        '；' => ';',
        '：' => ':',
        '？' => '?',
        '！' => '!',
        '／' => '/',
        '．' => '.',
        '－' => '-',
        '＿' => '_',
        '＋' => '+',
        '＝' => '=',
        '＠' => '@',
        '＃' => '#',
        '＄' => '$',
        '％' => '%',
        '＆' => '&',
        '＊' => '*',
        '（' => '(',
        '）' => ')',
        '［' => '[',
        '］' => ']',
        '｛' => '{',
        '｝' => '}',
        '＜' => '<',
        '＞' => '>',
        '｜' => '|',
        '～' => '~',
        '＾' => '^',
        '｀' => '`',
        '＼' => '\\',
        '＂' => '"',
        '＇' => '\'',
        '　' => ' ',
        '“' => '"',
        '”' => '"',
        '‘' => '\'',
        '’' => '\'',
        '【' => '[',
        '】' => ']',
        '「' => '[',
        '」' => ']',
        '『' => '[',
        '』' => ']',
        '《' => '<',
        '》' => '>',
        _ => c,
    };

    /// <summary>
    /// 兼容形式 → 标准形式（NFKC），只接受**单字符**结果。
    ///
    /// 带一个小缓存：Fold 在每次按键上都会跑几十次（缓冲区 + 每条触发词），
    /// NFKC 本身要分配字符串，同一批字符反复折不值得重复算。
    /// 缓存只增不减，但键是"用户实际打出来的非 ASCII 字符"，量级是个位数。
    /// </summary>
    private static char FoldCompat(char c)
    {
        if (CompatCache.TryGetValue(c, out char hit)) return hit;

        char result = c;
        try
        {
            string s = c.ToString().Normalize(System.Text.NormalizationForm.FormKC);
            /* 1:1 才收：折成两个字符的（`㎡` → `m2`）会让"删几个字符"算错。 */
            if (s.Length == 1) result = s[0];
        }
        catch { /* 归一化失败就原样返回：宁可对不上，也不能抛在钩子线程里 */ }

        CompatCache[c] = result;
        return result;
    }

    private static readonly System.Collections.Concurrent.ConcurrentDictionary<char, char> CompatCache = new();

    /// <summary>整串折叠（见 <see cref="Fold(char)"/>）。</summary>
    public static string Fold(string? s)
    {
        if (string.IsNullOrEmpty(s)) return "";
        var sb = new System.Text.StringBuilder(s.Length);
        foreach (char c in s) sb.Append(Fold(c));
        return sb.ToString();
    }

    /// <summary>
    /// 只把 ASCII 大写字母折成小写，**别的字符一个都不碰**。
    ///
    /// 为什么不直接把大小写不敏感塞进 <see cref="Fold(char)"/>：
    /// Fold 同时被前缀判定、显示、以及 `<see cref="Fold(string)"/>` 的长度假设用着
    /// （`ConsumedLength` 就是它的长度）。在那里改语义会波及其他三条路径，
    /// 而这件需求只是"比较时不分大小写" —— 所以单独一个函数，只在比较处用。
    ///
    /// 只做 ASCII：`Ä`/`ä`、`İ`/`i` 这类要按文化规则折，折不好反而会把
    /// 两条本来不同的触发词并成一条；触发词的前缀必须是半角符号，
    /// 实际会走到这里的只有 `[A-Za-z]`。
    /// </summary>
    public static char LowerAscii(char c) => c is >= 'A' and <= 'Z' ? (char)(c + 32) : c;

    /// <summary>整串 ASCII 小写（见 <see cref="LowerAscii(char)"/>）。长度恒等于入参长度。</summary>
    public static string LowerAscii(string? s)
    {
        if (string.IsNullOrEmpty(s)) return "";
        var sb = new System.Text.StringBuilder(s.Length);
        foreach (char c in s) sb.Append(LowerAscii(c));
        return sb.ToString();
    }

    /// <summary>
    /// 触发词的**判重键**：全角折叠 + ASCII 小写。
    ///
    /// 这个键只能用来判"是不是同一条触发词"，**不能**用来显示或算长度以外的运算。
    /// 匹配层和"新建别名时判撞名"必须用同一个键，否则会漂移成两套判据 ——
    /// 那种漂移的表现是"界面允许你建这条，但打出来永远命中另一条"（死条目）。
    /// </summary>
    public static string TriggerKey(string? trigger) => LowerAscii(Fold(trigger));

    /// <summary>
    /// 两条触发词算不算"同一条"（对用户来说是同一个输入）。
    ///
    /// 2026-12-03 起匹配层大小写不敏感，所以 `;mail` 与 `;Mail` 在**输入上等价**：
    /// 同时存在时只有一条能命中（等长取"大小写完全一致"的那条，见 MatchSpan）。
    /// 因此判撞名也必须用这个函数 —— 否则界面会允许创建一条永远轮不到的别名。
    /// </summary>
    public static bool SameTrigger(string? a, string? b)
        => string.Equals(TriggerKey(a), TriggerKey(b), StringComparison.Ordinal);

    /// <summary>
    /// 触发词是否以任一前缀开头（折叠后比较）。
    /// 前缀列表为空 = 没配前缀，任何触发词都算通过。
    /// </summary>
    public static bool StartsWithAnyPrefix(string? trigger, IReadOnlyList<string>? prefixes)
    {
        if (prefixes == null || prefixes.Count == 0) return true;
        string t = Fold(trigger);
        foreach (string p in prefixes)
        {
            string fp = Fold(p);
            if (fp.Length > 0 && t.StartsWith(fp, StringComparison.Ordinal)) return true;
        }
        return false;
    }

    /// <summary>配置的触发词是否合法（非空、以非字母数字开头、且不纯空白）。</summary>
    public static bool IsValidTrigger(string? trigger)
    {
        if (string.IsNullOrEmpty(trigger)) return false;
        if (trigger.Any(char.IsWhiteSpace)) return false;
        return !IsWordChar(Fold(trigger[0]));
    }

    /// <summary>
    /// 触发词折完之后是不是**纯 ASCII**（`;mail`、`；mail`、`/sig`、`、tel`）。
    ///
    /// 这个判断决定空格命中之后走哪条展开路径（见 <c>HotkeyEngine.ObserveSnippet</c> 的 ⑤）：
    ///   · **纯 ASCII** → 屏幕上那串字符就是键盘上敲出来的字符，一个 Backspace 吃一个，
    ///     和 v1.5.8.1 的做法完全一致。不管输入法有没有把字母收进组字串，
    ///     删够触发词长度之后屏幕上一定干净；
    ///   · **含汉字** → 屏幕上的字是输入法"造"出来的，敲了几个键和删几个字对不上，
    ///     只能用回读控件文本 / ImmGetCompositionString 那一套判定。
    ///
    /// 这条判据是 v1.7.33 回退的依据：v1.6 之后所有触发词都被那套组字判定管着，
    /// 而它在中文输入法里有一条"处理不了就放弃"的出口，`；mail` 就死在那里。
    /// </summary>
    public static bool IsAsciiOnly(string? trigger)
    {
        string folded = Fold(trigger);
        if (folded.Length == 0) return false;
        foreach (char c in folded)
            if (c > 0x7F) return false;
        return true;
    }

    /// <summary>
    /// 在当前缓冲区里找一条可展开的片段；没有则返回 null。
    /// 命中条件是"缓冲区以触发词结尾，且触发词前面不是词字符"。
    /// </summary>
    public static Snippet? Match(IEnumerable<Snippet>? snippets, string buffer)
        => Match(snippets, buffer, null);

    /// <summary>
    /// 带前台程序的匹配。<paramref name="process"/> 为空表示"不知道前台是什么"，
    /// 此时**不做限定**（fail open）：判定不了就别拦，否则片段会在所有程序里一起失效。
    ///
    /// 这条签名保留不动（老调用方 + 老用例都指着它），实现转给 <see cref="MatchSpan"/>。
    /// </summary>
    public static Snippet? Match(IEnumerable<Snippet>? snippets, string buffer, string? process)
        => MatchSpan(snippets, buffer, process)?.Snippet;

    /// <summary>
    /// 与 <see cref="Match(IEnumerable{Snippet}?, string, string?)"/> **逐行等价**的匹配，
    /// 只是额外告诉调用方"屏幕上已经打进去多少个字符"。
    ///
    /// 为什么需要长度：展开要做的是"删掉触发词、打上内容"。删几个字符必须等于
    /// **屏幕上真的多出来的那几个字**，而这个数只由命中的触发词决定 ——
    /// 让匹配把答案一起带回来，展开那段就不用再去猜。
    ///
    /// <see cref="SnippetMatch.ConsumedLength"/> 取的是折叠后触发词的长度。
    /// 折叠是 1:1 的（见 <see cref="Fold(char)"/>），所以它恒等于 `Trigger.Length`，
    /// 精确匹配时删除数与改造前完全一致 —— 这是 R3 的来源。
    ///
    /// ★ 2026-12-03 起匹配本身**不分大小写**（`;IPDV` 命中 `;ipdv`）。
    /// ASCII 大小写折叠同样是 1:1，长度不变，所以"删几个字符"的算法不受影响。
    /// </summary>
    public static SnippetMatch? MatchSpan(IEnumerable<Snippet>? snippets, string buffer, string? process)
    {
        if (snippets == null || string.IsNullOrEmpty(buffer)) return null;

        Snippet? best = null;
        int bestLen = 0;
        bool bestExact = false;

        /* 缓冲区里是**物理键**折出来的字符，触发词是用户按屏上字符写的，
         * 两边都折一遍才能对上（中文输入法里 `、` 与 `\` 是同一个键）。
         *
         * 比大小写不敏感用的是**另一份** ASCII 小写形式（<see cref="LowerAscii(string)"/>），
         * 不动 `folded` 本身 —— 下面判"大小写完全一致"要拿原始大小写来比。 */
        string folded = Fold(buffer);
        string lower = LowerAscii(folded);

        foreach (var s in snippets)
        {
            if (s == null || !s.Enabled || !IsValidTrigger(s.Trigger)) continue;
            if (!AllowedIn(s, process)) continue;

            string ft = Fold(s.Trigger);
            if (ft.Length == 0) continue;
            if (!lower.EndsWith(LowerAscii(ft), StringComparison.Ordinal)) continue;

            int start = folded.Length - ft.Length;
            /* 词边界：触发词左边紧挨着字母/数字就**不算**（"my;mail" 是在一个词中间，
             * 不是用户想打字片段的地方）。这条行为有独立用例钉着，别顺手删。
             *
             * 注意它和"第一次不生效"不是一回事：跨输入框时缓冲里残留上一个框的尾巴，
             * 会**看起来**像词中间 —— 真正的修法是在换控件时清空缓冲
             * （见 HotkeyEngine.NoteSnippetFocus），而不是放宽这里的判据。 */
            if (start > 0 && IsWordChar(folded[start - 1])) continue;

            /* 这一条是不是"大小写完全一致"（只影响等长候选之间的取舍）。 */
            bool exact = string.CompareOrdinal(folded, start, ft, 0, ft.Length) == 0;

            /* 取舍顺序（2026-12-03 改成大小写不敏感之后必须有这一条，否则
             * 同时配了 `;mail` 与 `;Mail` 的用户会看到"谁能命中看运气"）：
             *   ① 更长的触发词优先（`;mail` 比 `;m` 具体）；
             *   ② 等长时**大小写完全一致**的那条优先 —— 用户怎么写的就命中哪条，
             *      结果可预测，而且老配置里并存的大小写两条仍然各自可达；
             *   ③ 仍然并列 → 列表里靠前的（配置顺序就是用户的心智顺序）。
             * 不写随机/哈希顺序的任何依赖：同一份配置每次必须给出同一个答案。 */
            bool better;
            if (best == null) better = true;
            else if (ft.Length != bestLen) better = ft.Length > bestLen;
            else if (exact != bestExact) better = exact;
            else better = false;                 // 同级并列：保留先遇到的那条

            if (better)
            {
                best = s;
                bestLen = ft.Length;
                bestExact = exact;
            }
        }

        /* 删除数 = 折叠后触发词的长度。折叠与 ASCII 大小写折叠都是 1:1 的
         * （见 Fold(char) / LowerAscii(char)），所以它恒等于屏幕上真实字符数 ——
         * 大小写不敏感**没有**改变"删几个字符"。 */
        return best == null ? null : new SnippetMatch(best, Fold(best.Trigger).Length);
    }

    /// <summary>
    /// 尾巴上"确实看得见的触发词"有几个字符：取触发词最长的、又是尾巴后缀的那个前缀
    /// （0 = 尾巴根本没有触发词的一部分）。
    ///
    /// 用途：展开前先问一句"屏幕上到底有几个字属于这条触发词"。
    /// 为什么不能直接用计划值（触发词长度）：字母可能还在输入法的组字串里、
    /// 或只上屏了一半，那时屏幕上的字符数**少于**触发词长度，照计划删就会
    /// 删进用户的正文。反过来，只看这一条也绝不会多删：返回的每一个字符
    /// 都是**在尾巴上看见的**。
    ///
    /// 大小写不敏感（`;IPDV` 的残留也认），与匹配层同一套规则。
    /// </summary>
    public static int ObservedTailLength(string? foldedTail, string? foldedTrigger)
    {
        string tail = LowerAscii(foldedTail);
        string trigger = LowerAscii(foldedTrigger);
        if (tail.Length == 0 || trigger.Length == 0) return 0;

        int max = Math.Min(tail.Length, trigger.Length);
        for (int k = max; k >= 1; k--)
        {
            if (tail.EndsWith(trigger[..k], StringComparison.Ordinal)) return k;
        }
        return 0;
    }

    /// <summary>
    /// 命中的触发词后面还有没有"更长的、以它开头的"触发词。
    ///
    /// 为什么需要：触发词是**边打边判**的，缓冲一到 `;m` 就命中 `;m`——
    /// 于是同时配了 `;m` 和 `;mail` 时，`;mail` 永远没机会触发。
    /// 有这个判断，引擎就知道"先别急着展开，再等 120ms 看看"。
    /// </summary>
    public static bool HasLongerCandidate(IEnumerable<Snippet>? snippets, string buffer, string? process)
    {
        if (snippets == null || string.IsNullOrEmpty(buffer)) return false;

        /* 缓冲区可能包含普通文字（"hello ;m"）。先找出**当前命中的那个触发词**，
         * 再只比较以它为前缀的更长的触发词；直接拿整个 buffer 去 StartsWith
         * 会让前面有文字时的 ;m / ;mail 判定失效。 */
        var hit = Match(snippets, buffer, process);
        if (hit == null) return false;

        /* 大小写不敏感（2026-12-03）：`;M` 也是 `;mail` 的前缀。 */
        string fh = LowerAscii(Fold(hit.Trigger));
        int hitLen = Fold(hit.Trigger).Length;

        foreach (var s in snippets)
        {
            if (s == null || !s.Enabled || !IsValidTrigger(s.Trigger)) continue;
            if (!AllowedIn(s, process)) continue;
            string fs = Fold(s.Trigger);
            if (fs.Length <= hitLen) continue;
            if (LowerAscii(fs).StartsWith(fh, StringComparison.Ordinal)) return true;
        }
        return false;
    }

    /// <summary>
    /// 这条片段是否允许在指定程序里展开。
    ///
    /// 三种情况：
    ///   · 没配 Apps → 到处都行（旧行为）；
    ///   · 配了 Apps 但拿不到前台进程（受保护进程等）→ **放行**（fail open）；
    ///   · 配了 Apps → 按进程名比较，不区分大小写，允许写 `.exe` 或不写。
    /// </summary>
    public static bool AllowedIn(Snippet snippet, string? process)
    {
        string apps = (snippet.Apps ?? "").Trim();
        if (apps.Length == 0) return true;
        if (string.IsNullOrWhiteSpace(process)) return true;

        string current = Normalize(process);
        foreach (string raw in apps.Split(new[] { ',', ';', ' ' }, StringSplitOptions.RemoveEmptyEntries))
        {
            if (Normalize(raw) == current) return true;
        }
        return false;
    }

    /// <summary>进程名规范化：去空白、转小写、补 .exe，便于 `code` 与 `Code.exe` 互相匹配。</summary>
    public static string Normalize(string? process)
    {
        string p = (process ?? "").Trim().ToLowerInvariant();
        if (p.Length == 0) return "";
        return p.EndsWith(".exe", StringComparison.Ordinal) ? p : p + ".exe";
    }

    /// <summary>
    /// 把 <paramref name="add"/> 合并进"只在哪些程序里展开"的列表（逗号分隔）。
    ///
    /// 纯函数是为了能被自检钉住：这段逻辑错了的表现是"选了程序却没生效"，
    /// 而用户只会觉得按钮坏了。
    /// </summary>
    /// <returns>合并后的文本；<paramref name="added"/> 表示是否真的加进去了（false = 已经有了）</returns>
    public static string MergeAppList(string? existing, string? add, out bool added)
    {
        added = false;
        string name = Normalize(add);
        if (name.Length == 0) return existing ?? "";

        var parts = (existing ?? "")
            .Split(new[] { ',', ';', ' ' }, StringSplitOptions.RemoveEmptyEntries)
            .Select(x => x.Trim())
            .Where(x => x.Length > 0)
            .ToList();

        if (parts.Any(x => Normalize(x) == name)) return string.Join(", ", parts);

        parts.Add(name);
        added = true;
        return string.Join(", ", parts);
    }

    /// <summary>把缓冲区截到上限，只保留末尾部分。</summary>
    public static string Trim(string buffer)
        => buffer.Length <= MaxBuffer ? buffer : buffer[^MaxBuffer..];
}

/// <summary>
/// 一次命中：哪条片段、以及屏幕上为它打了多少个字符（= 折叠后触发词的长度）。
///
/// 用 <c>record struct</c> 而不是 class：命中在**每次按键**上都会算一遍，
/// 这是个只在栈上过一下的小值，不该顺手产生垃圾。
/// </summary>
public readonly record struct SnippetMatch(Snippet Snippet, int ConsumedLength);
