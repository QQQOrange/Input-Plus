using System;
using System.Diagnostics;
using System.Text;
using InputPlus.Core.Qa;

namespace InputPlus.Core.Bar;

/// <summary>
/// 把"点了某个引擎 + 这段文字"变成一次真实动作。
///
/// 分成两个方法不是洁癖：<see cref="BuildUrl"/> 是**纯函数**，自检能直接验它
/// （转义对不对、%s 有没有被吃掉）；<see cref="Execute"/> 会真的开浏览器，
/// 自检绝不能碰。把它们混在一起，这条最容易出错的逻辑就永远测不了。
/// </summary>
internal static class BarExecutor
{
    /// <summary>
    /// 三个"动作类"引擎（识别 / 翻译 / 识图）实际弹出的窗口，由 <c>AppHost</c> 在启动时注入。
    ///
    /// 为什么走接口而不是直接 <c>new</c> 窗口：本类住在 <c>Core</c> 里，不能引用 WPF 窗口类型。
    /// 为 null 时三个动作统一返回 false + 一行日志（而不是抛）——
    /// 这样"自检里没装宿主"和"宿主没起来"不会表现为崩溃。
    /// </summary>
    internal static IQaActionHost? Host { get; set; }

    /// <summary>
    /// 把选中文字填进 <c>%s</c> 占位。
    ///
    /// 为什么用 <see cref="Uri.EscapeDataString"/> 而不是 <c>HttpUtility.UrlEncode</c>：
    /// 后者把空格编成 <c>+</c>，而 <c>+</c> 只在 <c>application/x-www-form-urlencoded</c>
    /// （也就是 POST 表单）里代表空格；GET 的 query 里 <c>+</c> 是一个货真价实的加号。
    /// 用户搜「C++ 教程」时，那个 <c>+</c> 会被搜索站当成空格，结果变成搜「C  教程」。
    /// </summary>
    internal static string BuildUrl(BarEngineItem item, string? text)
    {
        if (item == null) return "";
        string placeholder = item.Url ?? "";
        if (!placeholder.Contains("%s", StringComparison.Ordinal)) return placeholder;

        /* EscapeDataString 是逐字符的：中文→%E4%B8%AD、空格→%20、&→%26、
         * %→%25，全部按 RFC 3986。它会把整段当成"数据段"，
         * 所以不会误留 `/?#` 这些在 query 里有特殊含义的字符。 */
        string escaped = Uri.EscapeDataString(text ?? "");
        return placeholder.Replace("%s", escaped, StringComparison.Ordinal);
    }

    /// <summary>
    /// 执行一次。<paramref name="text"/> 是选中文字（<c>open</c> / 三个动作里只有翻译用得到）。
    ///
    /// 返回 true 表示"确实干了点什么"。**失败必须返回 false 而不是静默 true** ——
    /// 横条会在成功后收起，返回 true 却什么都没发生的话，用户看到的是
    /// "点了、条没了、什么也没打开"，而且日志里干干净净。
    ///
    /// 三个动作的语义（与 <see cref="BarEngineItem.IsAction"/> 一一对应）：
    ///   · <c>translate</c> — **需要文字**（翻的就是选中文字）。空文字 → false，同 search。
    ///   · <c>ocr</c>       — **不需要文字**。动作是"弹框选截图"，text 有也照样走截图 ——
    ///                        "识别选中的文字"没有意义，文字已经在剪贴板里了。
    ///   · <c>imgsearch</c> — **不需要文字**，同上。截图 → 识图 → 浏览器打开结果地址。
    /// </summary>
    internal static bool Execute(BarEngineItem item, string? text)
    {
        if (item == null) return false;

        /* 分隔线不是可执行条目：它只是横条里的一个分组标记。
         * 窗口那边已经不给它挂点击（见 HandleClick），这里再拦一道 ——
         * "沿用了列表成员"的那些路径（批量执行、拖拽松手的兜底）都可能把它带进来，
         * 拦在入口比让下面走到"这不是可执行条目"的兜底分支更准确：
         * 后者会记一条 warn，而用户什么都没做错。 */
        if (BarCatalog.IsSeparator(item)) return false;

        try
        {
            if (item.IsAction) return ExecuteAction(item, text);

            if (item.IsSearch)
            {
                /* 空文字不执行：拼出来的 URL 会是 `...?q=`，
                 * 那等于打开一个空搜索结果页 —— 看起来像功能坏了。 */
                if (string.IsNullOrWhiteSpace(text))
                {
                    CoreLog.Info($"横条：{item.Name} 是搜索类引擎，但这段文字是空的，跳过");
                    return false;
                }
                return OpenUrl(BuildUrl(item, text));
            }

            if (item.IsOpen)
            {
                if (item.Url.Length == 0)
                {
                    CoreLog.Warn($"横条：{item.Name} 没有网址（QA 表里的占位条目），跳过");
                    return false;
                }
                return OpenUrl(item.Url);
            }

            if (item.IsGo)
            {
                /* v1.9.0（T04a）：智能直达。
                 *
                 * 这一条**必须在 IsHotkey 之前**：goto 的 kind 是 "goto"，
                 * 落到下面会走到"kind 不认识"那条 warn —— 那会让"点了没反应"
                 * 看起来像数据坏了，而不是像一条能修的东西。
                 *
                 * 失败要说两句：日志（给排查）+ 右下角提示（给用户）。
                 * <see cref="BarGo.TryRun"/> 的 reason 已经写成一句人话，
                 * 这里只负责把它抬出去 —— 别在这层再拼一遍。 */
                if (BarGo.TryRun(item, out string goWhy)) return true;
                CoreLog.Warn($"横条：{item.Name} 的直达没有打开 —— {goWhy}");
                NotifyFailure(goWhy);
                return false;
            }

            if (item.IsHotkey)
            {
                /* v1.9.0（T02b）：这一档从"点了没反应 + 日志说清楚"变成**真的按一次**。
                 *
                 * 白名单（内置 26 条）与语法校验都在 <see cref="HotkeyActions"/> 里，
                 * 这里只负责把失败原因抬进日志 —— 失败必须是**可见**的：
                 * 用户点「截图」什么都没发生，唯一能指望的就是这一行。
                 * 返回值语义不变：真按下去了才 true（横条会因此收起并记"最近用过"）。 */
                if (HotkeyActions.TryRun(item, out string why)) return true;
                CoreLog.Warn($"横条：{item.Name} 的快捷键没有执行 —— {why}");
                return false;
            }

            CoreLog.Warn($"横条：{item.Name} 的 kind=\"{item.Kind}\" 不认识，跳过");
            return false;
        }
        catch (Exception ex)
        {
            CoreLog.Error($"横条执行 {item.Name} 失败", ex);
            return false;
        }
    }

    /// <summary>
    /// 三个动作的分派。**只有 translate 看文字**，ocr / imgsearch 一律当"要截一张图"。
    /// </summary>
    private static bool ExecuteAction(BarEngineItem item, string? text)
    {
        IQaActionHost? host = Host;
        if (host == null)
        {
            /* 不抛：自检里没装宿主是正常情况；真机上宿主没起来时，
             * 用户看到的是"点了没反应"，日志里必须有一条能解释它的记录。 */
            CoreLog.Warn($"横条：{item.Name} 需要界面宿主，但当前没有（AppHost 未启动或已退出）");
            return false;
        }

        if (item.IsTranslate)
        {
            if (string.IsNullOrWhiteSpace(text))
            {
                CoreLog.Info($"横条：{item.Name} 需要一段文字，但这段选区是空的，跳过");
                return false;
            }
            if (!host.RunTranslate(text!)) return false;
            NoteFeatureUsed(host, item);
            return true;
        }

        if (item.IsOcr)
        {
            /* 文字在这里**无用**：OCR 的输入是图片，而"把选中的文字再识别一遍"没有意义。
             * 所以哪怕 text 有内容也照样弹截图框 —— 这跟 search 的处理正好相反。
             *
             * 这一格的 peers 原样交出去（**空表就是空表**，不在这里回落全局）：
             * 回落是宿主的事（<c>QaActionHost.OpenOcrWindow</c> → <c>QaOcrPeers.Effective</c>），
             * 两处各判一次就会出现"执行侧以为给了、结果窗以为该回落"这种谁也不怪的错。 */
            if (!host.RunOcr(item.Peers)) return false;
            NoteFeatureUsed(host, item);
            return true;
        }

        if (item.IsImgSearch)
        {
            if (!host.RunImgSearch()) return false;
            NoteFeatureUsed(host, item);
            return true;
        }

        CoreLog.Warn($"横条：{item.Name} 的 kind=\"{item.Kind}\" 不认识，跳过");
        return false;
    }

    /// <summary>
    /// "没做成"的提示：右下角那条 <c>打开失败：…</c>。
    ///
    /// 三层判断，缺一层都会出问题：
    ///   ① 宿主在不在（自检里没有宿主是正常情况）——不在就只留日志；
    ///   ② 去重（<see cref="FeatureNotifier.ShouldShow"/>）——同一句话 60 秒只喊一次，
    ///      否则用户连点五次会看到五条一样的提示，反而以为是别的毛病；
    ///   ③ 拼句（<see cref="FeatureNotifier.ComposeFailure"/>）——"打开失败：…"。
    ///
    /// **顺序是有意的**：宿主判空必须排在记录去重时刻**之前**，
    /// 否则自检/无宿主环境下会把去重表写脏，真机上第一次失败反而被省掉。
    /// </summary>
    private static void NotifyFailure(string reason)
    {
        try
        {
            IQaActionHost? host = Host;
            if (host == null) return;

            string message = FeatureNotifier.ComposeFailure(reason);
            if (message.Length == 0) return;
            if (!FeatureNotifier.ShouldShow(message, DateTime.UtcNow)) return;

            host.NotifyFailure(message);
        }
        catch (Exception ex)
        {
            /* 提示本身失败（去重表、宿主已退出）绝不能把"这次没打开"变成一次异常冒泡。 */
            CoreLog.Swallow(ex, "提示直达打开失败");
        }
    }

    /// <summary>
    /// 「已使用：功能 · 软件」提示。**只在动作真的启动之后**调用 ——
    /// 失败时（内核不可用、用户取消了框选）不该跳一条"已使用"出来，
    /// 那会把"没做成"包装成"做成了"。
    ///
    /// 这里包一层 try：提示本身失败（去重表、取前台进程名）绝不能把
    /// "动作已经启动"这件事变成一次异常向上冒泡。
    /// </summary>
    private static void NoteFeatureUsed(IQaActionHost host, BarEngineItem item)
    {
        try
        {
            host.NotifyFeature(item.Name);
        }
        catch (Exception ex)
        {
            CoreLog.Swallow(ex, "提示已使用功能");
        }
    }

    /// <summary>
    /// 交给默认浏览器打开。<c>UseShellExecute=true</c> 是必须的 —— 那才是
    /// "交给 shell 按协议处理"（http/https 走浏览器、file:// 走资源管理器）；
    /// 配合 <c>false</c> 时它只会把 URL 当成 exe 去启动，然后抛 Win32Exception。
    ///
    /// <c>internal</c> 而不是 <c>private</c>：识图那条路（<c>UI/QaActionHost</c>）拿到
    /// <c>ipqa_imgsearch</c> 返回的 <c>url</c> 之后也要开浏览器。**别复制第二份** ——
    /// 这里踩过的 <c>UseShellExecute</c> 坑（false 会当 exe 启动）复制一份就会再踩一次。
    /// </summary>
    internal static bool OpenUrl(string url)
    {
        if (string.IsNullOrWhiteSpace(url)) return false;
        try
        {
            var psi = new ProcessStartInfo(url) { UseShellExecute = true };
            Process.Start(psi);
            return true;
        }
        catch (Exception ex)
        {
            CoreLog.Error("横条打开网址失败：" + Shorten(url), ex);
            return false;
        }
    }

    /// <summary>
    /// 日志里只留前 200 个字符。URL 里可能带着用户选中/输入的正文
    /// （搜索词、甚至一整段话），全文写进日志既没意义也不合适。
    /// </summary>
    private static string Shorten(string url)
    {
        if (url.Length <= 200) return url;
        var sb = new StringBuilder(url, 0, 200, 200 + 1);
        sb.Append('…');
        return sb.ToString();
    }
}
