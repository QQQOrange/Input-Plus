using System;
using System.IO;
using System.IO.Compression;
using System.Reflection;

namespace InputPlus.Core.Bar;

/// <summary>
/// 把嵌进程序集的 <c>Assets/qa-icons.zip</c>（399 个引擎图标）解到数据目录。
///
/// ## 为什么需要它
///
/// 横条的图标在此之前靠 <see cref="BarCatalog.IconsRoot"/> 的最后一级 —— 一条写死的
/// 开发机路径 <c>D:\Local AI\git\Quick Achieve 源代码\ui\data\icons</c>。那条路径在
/// 开发机上确实存在，所以本机验收时"图标能解出 7 个"，看起来一切正常；而发布到任何
/// 别的机器上时目录不存在，**399 个图标全退化成字母徽标**，界面上只表现为"变难看了"
/// 一点，日志里除了一行 INFO 什么都没有。
///
/// 单文件发布的产物里磁盘上只有一个 exe，所以图标只能嵌进程序集、运行时再落盘。
///
/// ## 为什么落在 <c>&lt;数据目录&gt;\qa\assets\icons</c> 而不是 exe 旁边
///
/// exe 可能装在 <c>Program Files</c>（无写权限）、可能是只读介质、也可能被用户
/// 随手放到桌面上。数据目录是唯一保证可写、且已经和用户配置放在一起的地方。
/// 这也不是"用户数据"：里面全是只读资源，用户改图标走的是 <c>qa\icons</c>（另一个目录），
/// 两者刻意分开，这样"重新解包"永远不会覆盖用户自己的图标。
///
/// ## 幂等
///
/// 目标目录里放一个 <c>.pack</c> 记录条目数；数量一致就直接返回，不做任何磁盘写。
/// 版本升级导致条目数变化时才会全量重解（顺带把旧的多余文件留着 —— 它们只是没被引用，
/// 删掉反而会让"用户手动补过一张图"的情形出问题）。
/// </summary>
internal static class QaIconsPack
{
    private const string ResourceName = "InputPlus.Assets.qa-icons.zip";

    /// <summary>解包根目录：<c>&lt;数据目录&gt;\qa\assets\icons</c>。</summary>
    internal static string TargetDir =>
        Path.Combine(AppPaths.DataDir, "qa", "assets", "icons");

    private static bool _tried;

    /// <summary>
    /// 确保图标已落盘。可重复调用；<b>不抛异常</b>（失败只记日志，图标退回字母徽标）。
    /// 返回 true 表示目标目录此刻可读。
    /// </summary>
    internal static bool EnsureExtracted()
    {
        if (_tried) return Directory.Exists(TargetDir);
        _tried = true;

        try
        {
            Assembly asm = typeof(QaIconsPack).Assembly;
            using Stream? zipStream = asm.GetManifestResourceStream(ResourceName);
            if (zipStream == null)
            {
                /* 资源没嵌进来（改了 csproj 忘了重新打包是最常见的）。这一条要能搜到，
                 * 否则现象又回到"图标全变字母徽标、一个字都不报"。 */
                CoreLog.Warn("横条图标包没嵌进程序集（" + ResourceName + "），图标将使用字母徽标");
                return false;
            }

            using var zip = new ZipArchive(zipStream, ZipArchiveMode.Read);

            string dir = TargetDir;
            string stampPath = Path.Combine(dir, ".pack");
            string expect = zip.Entries.Count.ToString();

            if (Directory.Exists(dir))
            {
                try
                {
                    if (File.Exists(stampPath)
                        && File.ReadAllText(stampPath).Trim() == expect)
                    {
                        return true;      // 已经解过同一版，什么都不做
                    }
                }
                catch { /* 读不到标记就当没解过，重解一遍 */ }
            }

            Directory.CreateDirectory(dir);

            int wrote = 0, failed = 0;
            foreach (ZipArchiveEntry entry in zip.Entries)
            {
                /* 只认平铺的文件（打包时就是这么打的）。带目录分隔的条目直接跳过 ——
                 * 那是打包脚本变了的前兆，而不是这批资源的形状。 */
                if (string.IsNullOrEmpty(entry.Name)) continue;
                if (entry.Name != Path.GetFileName(entry.Name)) continue;

                try
                {
                    string dest = Path.Combine(dir, entry.Name);
                    entry.ExtractToFile(dest, overwrite: true);
                    wrote++;
                }
                catch (Exception ex)
                {
                    failed++;
                    if (failed <= 3) CoreLog.Swallow(ex, "解出横条图标 " + entry.Name);
                }
            }

            try { File.WriteAllText(stampPath, expect); } catch { }

            if (failed > 0)
                CoreLog.Warn($"横条图标解包：成功 {wrote} 个 / 失败 {failed} 个 → {dir}");
            else
                CoreLog.Info($"横条图标已解出 {wrote} 个 → {dir}");

            return Directory.Exists(dir);
        }
        catch (Exception ex)
        {
            CoreLog.Error("解出横条图标失败（图标将使用字母徽标）", ex);
            return false;
        }
    }

    /// <summary>自检用：允许再跑一次（"解过就不试"的缓存会挡住第二次探测）。</summary>
    internal static void ResetForTest() => _tried = false;
}
