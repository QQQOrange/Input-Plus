using System;
using System.Collections.Generic;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using InputPlus.Core.Settings;

namespace InputPlus.Core.Qbar;

/// <summary>
/// 收藏内容的落盘目录（T05）：<c>&lt;数据目录&gt;\qbar\favorites\</c>。
///
/// <para>
/// <b>为什么需要它</b>：固定项原来只能收"路径 / 网址"，图片和富文本没有地方放 ——
/// 塞进 settings.json 会让配置文件变成几 MB 的 base64，而且每保存一次设置
/// （设置页每敲一个字都保存）就重写一遍所有图片。
/// </para>
///
/// <para>
/// <b>三条硬约束</b>（都是"用户会踩到"的）：
/// <list type="number">
///   <item><b>条目里只存文件名</b>。数据目录会跟着软件搬家（便携版换盘、整个目录拷走），
///         存绝对路径等于把这些收藏全打断；文件名是内容哈希，搬完仍然对得上。</item>
///   <item><b>同一份内容只占一份</b>。哈希同名 → 直接复用，不重复写。</item>
///   <item><b>先写临时文件再改名</b>。写一半崩掉只会留下 <c>.tmp-xxx</c>，
///         不会出现"半个 PNG 占着正式名字"—— 那种文件下次会因为"名字已存在"
///         被判成已入库，然后永远读不出来。</item>
/// </list>
/// </para>
///
/// <para>
/// <b>孤儿清理只在用户显式触发时做</b>（设置页那个按钮）。不放进保存路径：
/// 一次误删的代价是用户的图片永久消失，而"清理"这件事没有任何时间压力。
/// </para>
/// </summary>
public static class FavoriteStore
{
    /// <summary>目录名（数据目录下的一层）。</summary>
    public const string FolderName = "favorites";

    /// <summary>单个内容的上限。超过就当"存不进去"处理，不去吃满用户的磁盘。</summary>
    public const int MaxBytes = 32 * 1024 * 1024;

    /// <summary>临时文件的前缀标记（清理时连它一起扫）。</summary>
    private const string TempMark = ".tmp-";

    /// <summary>
    /// 自检用：把目录指到临时目录。null = 用真实数据目录。
    ///
    /// 和 <see cref="FavoriteUsage.PathOverride"/> 同一个套路 —— 自检绝不能在
    /// 用户真实的数据目录里写文件、更不可能删文件。
    /// </summary>
    public static string? DirOverride { get; set; }

    /// <summary>内容目录。</summary>
    public static string Dir => DirOverride ?? Path.Combine(AppPaths.DataDir, "qbar", FolderName);

    /// <summary>
    /// 存一段内容，返回文件名（<c>&lt;sha1&gt;&lt;扩展名&gt;</c>）。
    ///
    /// 失败（空内容 / 太大 / 没权限 / 磁盘满）返回空串 —— 调用方据此告诉用户
    /// "这条存不进去"，而不是把半条记录写进配置。
    /// </summary>
    public static string Save(byte[]? content, string? extension)
    {
        if (content == null || content.Length == 0) return "";
        if (content.Length > MaxBytes) return "";

        string ext = NormalizeExtension(extension);
        string name;
        try
        {
            name = Convert.ToHexString(SHA1.HashData(content)).ToLowerInvariant() + ext;
        }
        catch (Exception ex)
        {
            CoreLog.Swallow(ex, "收藏内容：算哈希");
            return "";
        }

        try
        {
            Directory.CreateDirectory(Dir);
            string target = Path.Combine(Dir, name);

            /* 内容一样 = 同一份，直接复用。这就是"同一张图只占一份"：
               两次收藏同一张图算出来的名字相同，第二次什么都不写。 */
            if (File.Exists(target)) return name;

            string temp = Path.Combine(Dir, name + TempMark + Guid.NewGuid().ToString("N"));
            File.WriteAllBytes(temp, content);
            try
            {
                File.Move(temp, target, overwrite: false);
            }
            catch (IOException)
            {
                /* 另一个线程刚好写了同名文件：谁写进去都一样（内容哈希相同），
                   把自己的临时文件删掉即可。 */
                try { File.Delete(temp); } catch (Exception ex) { CoreLog.Swallow(ex, "收藏内容：删临时文件"); }
                if (!File.Exists(target)) throw;
            }
            return name;
        }
        catch (Exception ex)
        {
            CoreLog.Swallow(ex, "收藏内容：落盘");
            return "";
        }
    }

    /// <summary>
    /// 存一张图片：按魔数定扩展名（不信任调用方给的文件名 ——
    /// 用户把 .png 改成 .jpg 很常见，扩展名和行为不一致时双击就打不开）。
    /// </summary>
    public static string SaveImage(byte[]? content) => Save(content, ExtensionFor(content));

    /// <summary>存富文本：<b>原始 RTF 字节原样存</b>，不做任何解析（本包不自绘富文本编辑器）。</summary>
    public static string SaveRichText(byte[]? content) => Save(content, ".rtf");

    /// <summary>把一段字符串当 RTF 存（UTF-8）。</summary>
    public static string SaveRichText(string? rtf)
        => Save(Encoding.UTF8.GetBytes(rtf ?? ""), ".rtf");

    /// <summary>
    /// 文件名 → 绝对路径。名字非法 / 为空 / 文件不在 → null。
    ///
    /// <para>
    /// 这里挡的是**配置被手改**：settings.json 里出现 <c>..\..\Windows\System32\...</c>
    /// 时，绝不能让我们去打开（更别说删）数据目录之外的东西。
    /// </para>
    /// </summary>
    public static string? Resolve(string? name)
    {
        string clean = (name ?? "").Trim();
        if (clean.Length == 0) return null;
        if (clean == "." || clean == "..") return null;
        if (clean.IndexOf('\\') >= 0 || clean.IndexOf('/') >= 0) return null;
        if (clean.IndexOf(':') >= 0) return null;
        if (clean.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0) return null;

        try
        {
            string path = Path.Combine(Dir, clean);
            return File.Exists(path) ? path : null;
        }
        catch (Exception ex)
        {
            CoreLog.Swallow(ex, "收藏内容：解析路径");
            return null;
        }
    }

    /// <summary>读回内容（预览 / 打开用）。读不到就是 null。</summary>
    public static byte[]? Read(string? name)
    {
        string? path = Resolve(name);
        if (path == null) return null;
        try { return File.ReadAllBytes(path); }
        catch (Exception ex)
        {
            CoreLog.Swallow(ex, "收藏内容：读取");
            return null;
        }
    }

    /// <summary>
    /// 一条收藏该用哪个文件名（文本条目没有 blob，返回空串）。
    ///
    /// 注意：**不做存在性检查** —— 这个函数是"配置里写的名字"，
    /// "文件在不在"是 <see cref="Resolve"/> 的事。两者分开，
    /// 才能让"文件名空着"和"文件名有但文件没了"在界面上显示成同一句「内容缺失」。
    /// </summary>
    public static string NameOf(QEntry? entry)
    {
        if (entry == null) return "";
        string kind = FavoriteKinds.Normalize(entry.Kind);
        if (!FavoriteKinds.IsStored(kind)) return "";
        return (kind == FavoriteKinds.Image ? entry.ImageRef : entry.RichRef)?.Trim() ?? "";
    }

    /// <summary>
    /// 清理没人引用的内容文件。<b>只在用户显式触发时调用。</b>
    ///
    /// <para>
    /// 判据是"遍历目录里的文件，除了当前固定项引用的那些，全删"。
    /// 所以调用方必须把**完整**的固定项列表传进来 —— 传一半就等于删掉另一半的图片。
    /// </para>
    /// </summary>
    /// <returns>删掉的文件数。</returns>
    public static int CleanupOrphans(IEnumerable<QEntry>? entries)
    {
        int removed = 0;
        try
        {
            if (!Directory.Exists(Dir)) return 0;

            var keep = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (QEntry entry in entries ?? Array.Empty<QEntry>())
            {
                string name = NameOf(entry);
                if (name.Length > 0) keep.Add(name);
            }

            foreach (string file in Directory.EnumerateFiles(Dir))
            {
                string name;
                try { name = Path.GetFileName(file); }
                catch (Exception ex) { CoreLog.Swallow(ex, "收藏内容：取文件名"); continue; }

                /* 临时文件一律算孤儿：正式文件都是改名过来的，
                   留在目录里的 .tmp- 只可能来自"写到一半就没了"。 */
                if (name.IndexOf(TempMark, StringComparison.OrdinalIgnoreCase) >= 0 || !keep.Contains(name))
                {
                    try { File.Delete(file); removed++; }
                    catch (Exception ex) { CoreLog.Swallow(ex, "收藏内容：删孤儿"); }
                }
            }
        }
        catch (Exception ex)
        {
            CoreLog.Swallow(ex, "收藏内容：清理");
        }
        return removed;
    }

    /// <summary>这批收藏一共占了多少字节（「清理无用内容」点完之后报给用户的就是它）。</summary>
    public static long TotalBytes(IEnumerable<QEntry>? entries)
    {
        long total = 0;
        try
        {
            foreach (QEntry entry in entries ?? Array.Empty<QEntry>())
            {
                string? path = Resolve(NameOf(entry));
                if (path == null) continue;
                try { total += new FileInfo(path).Length; }
                catch (Exception ex) { CoreLog.Swallow(ex, "收藏内容：算大小"); }
            }
        }
        catch (Exception ex)
        {
            CoreLog.Swallow(ex, "收藏内容：算总大小");
        }
        return total;
    }

    // ───────────────────────── 内部 ─────────────────────────

    /// <summary>扩展名归一：小写、带点、只留字母数字。</summary>
    private static string NormalizeExtension(string? extension)
    {
        string ext = (extension ?? "").Trim().ToLowerInvariant();
        if (ext.Length == 0) return ".bin";
        if (ext[0] != '.') ext = "." + ext;
        for (int i = 1; i < ext.Length; i++)
        {
            if (!char.IsLetterOrDigit(ext[i])) return ".bin";
        }
        return ext.Length > 12 ? ".bin" : ext;
    }

    /// <summary>按魔数定图片扩展名。认不出来就用 .bin（内容原样存着，不丢）。</summary>
    private static string ExtensionFor(byte[]? content)
    {
        if (content == null || content.Length < 4) return ".bin";

        // PNG: 89 50 4E 47
        if (content[0] == 0x89 && content[1] == 0x50 && content[2] == 0x4E && content[3] == 0x47) return ".png";
        // JPG: FF D8 FF
        if (content[0] == 0xFF && content[1] == 0xD8 && content[2] == 0xFF) return ".jpg";
        // GIF: 47 49 46 38
        if (content[0] == 0x47 && content[1] == 0x49 && content[2] == 0x46 && content[3] == 0x38) return ".gif";
        // BMP: 42 4D
        if (content[0] == 0x42 && content[1] == 0x4D) return ".bmp";
        // WEBP: RIFF....WEBP
        if (content.Length >= 12 && content[0] == 0x52 && content[1] == 0x49 && content[2] == 0x46 && content[3] == 0x46
            && content[8] == 0x57 && content[9] == 0x45 && content[10] == 0x42 && content[11] == 0x50) return ".webp";
        // TIFF: II*\0 或 MM\0*
        if (content[0] == 0x49 && content[1] == 0x49 && content[2] == 0x2A) return ".tiff";
        if (content[0] == 0x4D && content[1] == 0x4D && content[3] == 0x2A) return ".tiff";
        // SVG（文本开头 <svg / <?xml）：留成 .svg 系统也能预览
        string head = Encoding.ASCII.GetString(content, 0, Math.Min(content.Length, 64)).TrimStart();
        if (head.StartsWith("<svg", StringComparison.OrdinalIgnoreCase)
            || head.StartsWith("<?xml", StringComparison.OrdinalIgnoreCase)) return ".svg";
        return ".bin";
    }
}
