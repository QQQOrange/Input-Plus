using System;
using System.Collections.Generic;
using System.IO;
using InputPlus.Wheelflow;

namespace InputPlus.Core.Scroll;

/// <summary>
/// 按应用例外表的**路由表实现**：把「哪条规则该套到这个程序上」的判据收在一处，
/// 生产（<see cref="ScrollPump"/> 装进引擎）与自检走同一份。
///
/// 匹配语义（Wave G 还原为老行为，登记见 <c>docs/GATE.md §8.1</c>）：
///   · 规则写了路径（含 <c>\</c> / <c>/</c> / <c>:</c>）→ 只认那一条全路径，别的目录的同名程序不命中；
///   · 规则只写了文件名 → 按**文件名主干**（去扩展名、小写）比，裸名目标也算；
///   · 同族：两边主干都 ≥3 个字符，且一方是另一方的前缀（如 <c>code</c> → <c>code-oss</c>）——
///     裸名规则不限安装目录，带路径规则还要求两边装在同一个 <c>\office6\</c> 根下；
///   · WPS 套件（<c>wps</c> / <c>et</c> / <c>wpp</c> / <c>wpspdf</c> / <c>wpscloudsvr</c> / <c>wpsoffice</c>）
///     在**同一个 <c>\office6\</c> 根**下互认（它们既不同名也不是前缀）；
///   · <c>?</c> / <c>*</c> 是字面字符，**不当通配**；
///   · 规则列表**顺序第一命中**（没有"精确先于通配"的优先级）。
///
/// 性能：每条规则的匹配键在构造时预计算（设置变更时重建表）；目标程序侧的三个键按
/// 最近一次输入做**单条 memo** —— 这个方法在滚轮钩子线程上被调用，不能每次做路径归一。
/// </summary>
internal sealed class ScrollAppRuleTable : WheelRoutingTable
{
    /// <summary>一条规则的预计算匹配键，字段含义见 <see cref="Matches"/>。</summary>
    private readonly struct Key
    {
        /// <summary>原规则（命中时原样返回，调用方按它的覆盖项改参数）。</summary>
        public readonly WheelRule Rule;

        /// <summary>规则写了路径 → 归一后的全路径；只写文件名则为空串（表示"只按主干比"）。</summary>
        public readonly string Full;

        /// <summary>文件名主干（小写、无扩展名）。</summary>
        public readonly string Stem;

        /// <summary>WPS 套件判定用的安装根（<c>…\office6\</c> 之前那一段）；拿不到为空串。</summary>
        public readonly string Root;

        public Key(WheelRule rule, string full, string stem, string root)
        {
            Rule = rule;
            Full = full;
            Stem = stem;
            Root = root;
        }
    }

    /// <summary>WPS 套件里的几个主程序名（去扩展名、小写）。</summary>
    private static readonly string[] WpsSuiteNames =
    {
        "wps", "et", "wpp", "wpspdf", "wpscloudsvr", "wpsoffice",
    };

    private readonly Key[] _keys;

    private string _lastApp = string.Empty;
    private string _lastFull = string.Empty;
    private string _lastStem = string.Empty;
    private string _lastRoot = string.Empty;

    /// <summary>
    /// 用已投影好的规则构造：规则**原样进 <see cref="WheelRoutingTable.Rules"/>**（顺序即优先级），
    /// 同时把每条规则的键算好。空集合/空规则构造出的是"永不命中"的表。
    /// </summary>
    public ScrollAppRuleTable(IEnumerable<WheelRule> rules)
    {
        ArgumentNullException.ThrowIfNull(rules);
        var keys = new List<Key>();
        foreach (WheelRule rule in rules)
        {
            if (rule is null) continue;
            Add(rule);
            string path = rule.Pattern ?? string.Empty;
            keys.Add(new Key(
                rule,
                HasPathIn(path) ? FullPathOf(path) : string.Empty,
                StemOf(path),
                InstallRootOf(path)));
        }
        _keys = keys.ToArray();
    }

    /// <summary>
    /// 这个程序命中的第一条规则；没有命中返回 null。**顺序第一命中**（不是"精确先于通配"）。
    /// </summary>
    public override WheelRule? Match(string? application)
    {
        if (string.IsNullOrEmpty(application)) return null;
        string app = application!;

        /* 钩子线程上按同一个程序连续滚动 → 单条 memo，省掉每次的路径归一。 */
        if (!string.Equals(app, _lastApp, StringComparison.Ordinal))
        {
            _lastApp = app;
            _lastFull = FullPathOf(app);
            _lastStem = StemOf(app);
            _lastRoot = InstallRootOf(app);
        }

        Key[] keys = _keys;
        for (int i = 0; i < keys.Length; i++)
        {
            if (Matches(keys[i], _lastFull, _lastStem, _lastRoot)) return keys[i].Rule;
        }
        return null;
    }

    /// <summary>
    /// 目标程序有没有命中这条规则。**三步顺序判**（顺序不能改：①②③ 的先后就是
    /// "全路径/裸名 → 同族前缀 → WPS 套件"的强弱顺序）。
    /// </summary>
    private static bool Matches(in Key key, string targetFull, string targetStem, string targetRoot)
    {
        /* ① 路径 / 文件名：规则带路径就只认那一条全路径（归一化两边都做了，所以
         *    C:/a/b.exe 与 C:\a\b.exe 算同一条，D:\tools\b.exe 不算）；
         *    规则只有文件名时才比主干。 */
        if (key.Full.Length > 0)
        {
            if (targetFull.Length > 0
                && string.Equals(key.Full, targetFull, StringComparison.OrdinalIgnoreCase))
                return true;
        }
        else if (key.Stem.Length > 0
                 && string.Equals(key.Stem, targetStem, StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        /* ② 同族前缀（wps / wpspdf / wpscloudsvr 是一家；msedge / identity_helper 不是）。
         *    只对裸名规则放开，或者两者装在同一个 \office6\ 根下 —— 否则给 C:\A\wps.exe
         *    写的规则会把 D:\B\wps.exe 一起套上，等于把路径规则退化成了名字规则。 */
        if (key.Stem.Length >= 3 && targetStem.Length >= 3
            && SameFamily(key.Stem, targetStem)
            && (key.Full.Length == 0 || SameInstall(key.Root, targetRoot)))
            return true;

        /* ③ WPS 套件：wps / et / wpp / wpspdf 装在同一个 …\office6\ 下是同一份安装，
         *    它们既不同名也不是前缀（et 与 wps），所以单独判一次；
         *    要求同一个根，是为了不把别人家恰好叫 et.exe 的一起套上。 */
        return IsWpsSuiteName(key.Stem) && IsWpsSuiteName(targetStem)
            && SameInstall(key.Root, targetRoot);
    }

    /// <summary>同族：两边都 ≥3 个字符，且相等或一方是另一方的前缀（大小写不敏感）。</summary>
    private static bool SameFamily(string x, string y)
    {
        if (x.Length < 3 || y.Length < 3) return false;
        if (string.Equals(x, y, StringComparison.OrdinalIgnoreCase)) return true;
        return x.StartsWith(y, StringComparison.OrdinalIgnoreCase)
            || y.StartsWith(x, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>两个安装根都非空且相等（大小写不敏感）。</summary>
    private static bool SameInstall(string a, string b)
        => a.Length > 0 && b.Length > 0 && string.Equals(a, b, StringComparison.OrdinalIgnoreCase);

    /// <summary>这个标识里写了路径没有（而不是光一个文件名）。</summary>
    private static bool HasPathIn(string s)
        => s.IndexOf('\\') >= 0 || s.IndexOf('/') >= 0 || s.IndexOf(':') >= 0;

    /// <summary>归一成全路径；拿不到就空串（调用方按"不匹配"处理）。</summary>
    private static string FullPathOf(string? path)
    {
        if (string.IsNullOrWhiteSpace(path)) return string.Empty;
        try { return Path.GetFullPath(path!); } catch { return string.Empty; }
    }

    /// <summary>文件名主干（小写、无扩展名）。</summary>
    private static string StemOf(string? path)
    {
        if (string.IsNullOrWhiteSpace(path)) return string.Empty;
        try { return Path.GetFileNameWithoutExtension(path).ToLowerInvariant(); } catch { return string.Empty; }
    }

    /// <summary>是不是 WPS 套件的主程序名（去扩展名、小写）。</summary>
    private static bool IsWpsSuiteName(string stem)
        => stem.Length > 0 && Array.IndexOf(WpsSuiteNames, stem) >= 0;

    /// <summary>
    /// <c>…\office6\</c> 之前那一段（同一份 WPS 安装的根）。拿不到（只写了文件名、
    /// 或不是 WPS 的目录结构）返回空串 —— 宁可规则不生效，也不凭一个裸名字把别人家同名的
    /// 程序一起套上。
    /// </summary>
    private static string InstallRootOf(string? path)
    {
        if (string.IsNullOrWhiteSpace(path)) return string.Empty;
        try
        {
            string full = Path.GetFullPath(path!);
            int at = full.LastIndexOf(@"\office6\", StringComparison.OrdinalIgnoreCase);
            return at > 0 ? full[..at] : string.Empty;
        }
        catch
        {
            return string.Empty;
        }
    }
}
