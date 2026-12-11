using System;
using System.Collections.Generic;

namespace InputPlus.Core.Bar;

/// <summary>
/// 智能直达（P0-4 的<b>数据</b>那一半）：一条"点一下就去"的条目。
/// 对应 Quick Achieve 面板里的 <c>@go:</c>。
///
/// <para>
/// 与 <see cref="EngineDef"/> 是两种东西，刻意不合并：
/// 引擎回答"拿这段文字去哪儿搜"，直达回答"去哪个程序/网址/文件"。
/// 后者<b>不需要选中文字</b>，所以能在"没取到字"的横条上工作 ——
/// 这正是"用户想放几个常用程序到横条上"的诉求。
/// </para>
///
/// <para>
/// <see cref="Probe"/> 是<b>观测</b>不是判据：执行时一律现场重新判断
/// （<c>File.Exists</c> / URI 合法性），绝不用它阻断动作 ——
/// 用户把 U 盘插回来之后，那条"missing"就是错的。
/// </para>
/// </summary>
public sealed class GoEntry
{
    /// <summary>稳定 id，形如 <c>g:1a2b3c4d</c>（见 <see cref="BarEntries.NewGoId"/>）。改目标不改 id。</summary>
    public string Id { get; set; } = "";

    /// <summary><c>app</c>（exe）/ <c>url</c>（网址）/ <c>file</c>（文件或文件夹）。</summary>
    public string Type { get; set; } = "url";

    /// <summary>按 <see cref="Type"/> 解释的目标：exe 全路径 / 完整地址 / 文件或文件夹路径。</summary>
    public string Target { get; set; } = "";

    /// <summary><b>必填</b>：键帽上显示的就是这个字（空名条目在清洗时被丢掉）。</summary>
    public string Name { get; set; } = "";

    /// <summary>备注（悬停提示第二行）。</summary>
    public string Note { get; set; } = "";

    /// <summary>
    /// 图标文件名（<c>qa\icons</c> 下）。空 = 按 <see cref="Type"/> 自动取
    /// （app → exe 图标 / file → Shell 图标 / url → 字母徽标）。
    /// </summary>
    public string IconFile { get; set; } = "";

    /// <summary>关键字（空格或逗号分隔），给 Qbar / 搜索面板用。</summary>
    public string Keywords { get; set; } = "";

    /// <summary>
    /// 上次探测结论：<c>ok</c> / <c>missing</c> / <c>""</c>（没探过）。
    /// 只用于设置页把失效目标灰掉并给一句话；见类型注释里"观测不是判据"那一段。
    /// </summary>
    public string Probe { get; set; } = "";

    /// <summary>深拷贝（理由同 <see cref="EngineDef.Clone"/>）。</summary>
    public GoEntry Clone() => new()
    {
        Id = Id ?? "",
        Type = Type ?? "url",
        Target = Target ?? "",
        Name = Name ?? "",
        Note = Note ?? "",
        IconFile = IconFile ?? "",
        Keywords = Keywords ?? "",
        Probe = Probe ?? "",
    };

    public override string ToString() => Name;

    /// <summary>Type 是否属于 {app, url, file}。</summary>
    internal static bool IsKnownType(string? type) => type is "app" or "url" or "file";

    /// <summary>Type 归一：不认识的一律当 <c>url</c>（写错一个字母不该让整条消失）。</summary>
    internal static string NormalizeType(string? type) => IsKnownType(type) ? type! : "url";

    /// <summary>Probe 白名单：只认三种取值，其余一律清空（"没探过"）。</summary>
    internal static string NormalizeProbe(string? probe)
        => probe is "ok" or "missing" ? probe! : "";

    /// <summary>
    /// 名字为空时的兜底：网址取主机名，路径取文件名/末级目录名，全空返回空串
    /// （空名字的条目在清洗时被丢掉）。
    /// </summary>
    internal static string FallbackName(string? type, string? target)
    {
        string t = (target ?? "").Trim();
        if (t.Length == 0) return "";

        if (string.Equals(type, "url", StringComparison.Ordinal))
        {
            try
            {
                if (Uri.TryCreate(t, UriKind.Absolute, out Uri? uri) && uri.Host.Length > 0) return uri.Host;
            }
            catch (Exception ex)
            {
                CoreLog.Swallow(ex, "取直达网址的主机名 " + t);
            }
            return t;
        }

        try
        {
            string trimmed = t.TrimEnd('\\', '/');
            string leaf = System.IO.Path.GetFileName(trimmed);
            return leaf.Length > 0 ? leaf : trimmed;
        }
        catch (Exception ex)
        {
            CoreLog.Swallow(ex, "取直达目标的文件名 " + t);
            return t;
        }
    }

    /// <summary>关键字拆分（空格 / 逗号 / 分号都算分隔符）。空串 → 空表。</summary>
    public static List<string> SplitKeywords(string? keywords)
    {
        var result = new List<string>();
        if (string.IsNullOrWhiteSpace(keywords)) return result;

        foreach (string part in keywords.Split(new[] { ' ', ',', '，', ';', '；', '\t' },
                                               StringSplitOptions.RemoveEmptyEntries))
        {
            string trimmed = part.Trim();
            if (trimmed.Length > 0) result.Add(trimmed);
        }
        return result;
    }
}
