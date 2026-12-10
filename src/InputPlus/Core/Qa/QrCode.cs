using System;
using QRCoder;

namespace InputPlus.Core.Qa;

/// <summary>
/// 二维码生成（v1.8.0）。**只生成、不解码** —— 解码要一条摄像头/图库链路，而用户的诉求
/// 一直是「把这段话变成能扫的图」，反方向（把图里的码读出来）从来没有出现过。
///
/// ## 为什么用 PngByteQRCode 而不是 QRCoder 的其它渲染器
///
/// 这个类是唯一一个**直接吐 PNG 字节**的：拿到的字节既能落盘（保存 PNG）、
/// 又能交给 <see cref="QaNative.FrameFromBytes"/> 变成 <c>BitmapSource</c>（预览与复制图片）。
/// 换成 <c>QRCode</c>（System.Drawing）会多一条 GDI+ 依赖 —— 本程序是 WPF，
/// 那等于让一个 40 KB 的托管包拖进 <c>System.Drawing.Common</c> 的句柄与平台问题。
///
/// ## 上限 1200 字是"人话上限"，不是"物理上限"
///
/// 物理上限随内容变：一个汉字按 UTF-8 是 3 字节，1200 个汉字 = 3600 字节，
/// 已经超过 QR 版本 40 在最低纠错级下的容量（2953 字节）。所以这里**两道闸**：
/// 先按字符数拦一句人话（用户能理解「上限 1200 字」），再让库自己抛"装不下"，
/// 两条都翻成同一句提示。反过来，如果只按字节数拦，用户看到的是
/// 「最多 1200 字节」—— 没人知道自己的话是多少字节。
/// </summary>
internal static class QrCode
{
    /// <summary>字符数上限（按 .NET 的 char 计，即 UTF-16 码元；emoji 算两个）。</summary>
    public const int MaxChars = 1200;

    /// <summary>默认每模块像素数。8 模块下 21×21 的最小码也才 168px，缩放后仍清晰。</summary>
    public const int DefaultPixelsPerModule = 8;

    /// <summary>字数超限时的提示（**只看这一句就够用**，不要再拼错误码）。</summary>
    public const string TooLongText = "文字太长，二维码装不下（上限 1200 字）";

    /// <summary>空内容时的提示。</summary>
    public const string EmptyText = "没有要生成二维码的文字";

    /// <summary>
    /// 生成二维码的 PNG 字节。
    ///
    /// 参数顺序说明：<paramref name="error"/> 放在 <paramref name="pixelsPerModule"/> 之前，
    /// 是因为 C# 要求**可选参数必须排在所有必填参数之后**（CS1737）——
    /// 写成 <c>Encode(text, pixelsPerModule = 8, out error)</c> 编译不过。
    /// 语义不变：调用方照样可以只给文字。
    /// </summary>
    /// <returns>PNG 字节；失败时 null，原因在 <paramref name="error"/>。</returns>
    public static byte[]? Encode(string text, out string error, int pixelsPerModule = DefaultPixelsPerModule)
        => Encode(text, out error, out _, pixelsPerModule);

    /// <summary>
    /// 同上，并带出**模块数**（窗口上要显示"21×21"这类信息；
    /// 模块数 = 4 × 版本号 + 17，从矩阵边长直接读，不自己算版本）。
    /// </summary>
    public static byte[]? Encode(string text, out string error, out int modules, int pixelsPerModule = DefaultPixelsPerModule)
    {
        error = "";
        modules = 0;

        string body = text ?? "";
        if (body.Trim().Length == 0)
        {
            error = EmptyText;
            return null;
        }
        if (body.Length > MaxChars)
        {
            error = TooLongText;
            return null;
        }

        /* 每模块像素数的兜底：给 0 或负数会让 GetGraphic 抛 ArgumentException，
         * 那是"调用约定"问题不是"用户输入"问题，不该冒到界面上。
         * 上限夹 32：再大只是把同一张图放大，PNG 体积线性涨（40 版本能到 20 MB）。 */
        int ppm = Math.Clamp(pixelsPerModule, 1, 32);

        try
        {
            /* GenerateQrCode 是**静态**方法（1.9.0 起）：不需要 new 一个生成器。
             * forceUtf8：中文必须走 UTF-8。库的默认路径按 ISO-8859-1 编，
             * 中文会被替换成 '?'（生成"成功"但扫出来是问号，这种 bug 最难发现）。
             * eciMode 保持 Default：加 ECI 头会把一部分老扫码器直接劝退，
             * 而 UTF-8 的字节序列现代扫码器都能认（zxing 有启发式判定）。 */
            using QRCodeData data = QRCodeGenerator.GenerateQrCode(
                body,
                QRCodeGenerator.ECCLevel.M,
                forceUtf8: true,
                utf8BOM: false,
                eciMode: QRCodeGenerator.EciMode.Default,
                requestedVersion: -1);

            modules = data.ModuleMatrix.Count;

            var png = new PngByteQRCode(data);
            /* drawQuietZones = true（默认）：二维码四周的 4 模块静区。
             * 关掉它扫不出来 —— 静区不是装饰，是定位用的留白。 */
            byte[] bytes = png.GetGraphic(ppm);
            if (bytes.Length == 0)
            {
                error = "生成二维码失败：库没有返回图像数据";
                return null;
            }
            return bytes;
        }
        catch (Exception ex)
        {
            /* 容量超限在这一层抛出来（DataTooLongException 之类）。
             * 不逐类型 catch：库在不同版本里换过异常类型名，
             * 而这里的出口只有"一句人话"这一种形态 —— 窄 catch 只会漏掉新版。 */
            string msg = ex.Message ?? "";
            bool tooLong = msg.IndexOf("too long", StringComparison.OrdinalIgnoreCase) >= 0
                           || msg.IndexOf("length", StringComparison.OrdinalIgnoreCase) >= 0
                           || msg.IndexOf("capacity", StringComparison.OrdinalIgnoreCase) >= 0;
            error = tooLong ? TooLongText : "生成二维码失败：" + msg;
            modules = 0;
            return null;
        }
    }
}
