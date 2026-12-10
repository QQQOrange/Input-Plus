using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using System.Windows.Media.Imaging;
using InputPlus.Core;

namespace InputPlus.Core.Qa;

/// <summary>
/// ipqa.dll（Rust cdylib，见 <c>src/ipqa</c>）的 P/Invoke 层 —— **唯一**知道这套 C ABI 形状的地方。
///
/// 覆盖全部 14 个导出：初始化、版本、三张引擎注册表、识别/翻译/识图、二维码解码、
/// Quick Achieve 数据迁移、图片转 PNG、两种释放。分两类包装：
///   · <b>字节/路径型</b>（<see cref="DecodeToPng"/>）：出参是 <c>uint8_t**</c> + <c>size_t*</c>；
///   · <b>JSON 型</b>（<see cref="Ocr"/> / <see cref="Translate"/> / <see cref="ImgSearch"/> /
///     <see cref="QrDecode"/> / <see cref="QaImport"/>）：进出一律是 <c>char*</c> 的 UTF-8 JSON，信封
///     <c>{"ok":true,"data":…}</c> / <c>{"ok":false,"error":"人话"}</c>。
///
/// ⚠ 三个执行函数（Ocr / Translate / ImgSearch）**全部同步阻塞**
/// （本地识别 15 秒硬超时、网络 60 秒）。**一次都不许在 UI 线程上调** ——
/// 调用方一律 <c>Task.Run</c> 包起来（见 <c>UI/Windows/OcrResultWindow</c> 的写法）。
///
/// 三条约定照抄 <see cref="InputPlus.Core.Qbar.Search.TantivyApi"/>：
///   一、路径/文本一律 UTF-8 + NUL 结尾（Rust 侧签名是 <c>*const c_char</c>）。
///       绝不能走 <c>MarshalAs(LPStr)</c> —— 那会按 ANSI 代码页编，中文路径变问号。
///   二、谁分配谁释放：字符串用 <see cref="NativeFree"/>，字节用
///       <see cref="BytesFree"/>。**绝不能用 <c>Marshal.FreeHGlobal</c>** ——
///       那块内存是 Rust 的 allocator 分配的，用 Windows 堆去 free 是未定义行为，
///       轻则堆损坏、重则在用户机器上随机崩。
///   三、dll 不在时不抛异常，只是 <see cref="Available"/> 为假 ——
///       横条的图标退化成字母徽标、三个动作记一行日志说"内核不可用"，
///       而不是让整个程序起不来。
/// </summary>
internal static class QaNative
{
    /// <summary>DllImport 的名字。csproj 把 <c>src/ipqa/target/release/ipqa.dll</c>
    /// 拷到输出目录，单文件发布时由 <c>IncludeNativeLibrariesForSelfExtract</c> 一起打包。</summary>
    private const string Dll = "ipqa";

    /* ipqa_matte 的错误码，与 src/ipqa/src/lib.rs 的 MATTE_ERR_* / MATTE_NO_BACKGROUND
     * 严格一一对应。改一个必须改两个。 */
    internal const int MatteErrArg = -1;
    internal const int MatteErrDecode = -2;
    internal const int MatteErrSolve = -3;
    internal const int MatteErrEncode = -4;

    /// <summary>
    /// 主体顶满四边 / 没有可靠的背景样本。**不是失败**：图照样给（原图未动）。
    ///
    /// <para>
    /// 单独拎出来当一个常量，是为了让调用方能说"这张图可能没有背景"，
    /// 而不是把"抠了个寂寞"混进"抠图失败"里 —— 用户看到后者会以为是软件的 bug。
    /// </para>
    /// </summary>
    internal const int MatteNoBackground = -5;

    internal const int MatteErrPanic = -90;

    private static bool _probed;
    private static bool _available;
    private static string _status = "未探测";
    private static string _version = "";

    /// <summary>初始化只做一次。锁保护的是"两个线程同时第一次用图标"这种启动期竞争。</summary>
    private static readonly object InitLock = new();
    private static bool _initTried;
    private static bool _initOk;
    private static string _dataDir = "";
    private static string _initError = "";

    /// <summary>dll 能不能用。第一次读会真的调一次 <c>ipqa_version</c>（不是只看文件在不在）。</summary>
    internal static bool Available
    {
        get { Probe(); return _available; }
    }

    /// <summary>状态的一句话说明（日志与设置页用）。</summary>
    internal static string StatusText
    {
        get { Probe(); return _status; }
    }

    /// <summary>内核版本串（例如 <c>0.1.0 (Quick Achieve 内核 3.0.8)</c>）。不可用时为空。</summary>
    internal static string VersionText
    {
        get { Probe(); return _version; }
    }

    /// <summary>
    /// 初始化一次 ipqa。数据目录固定为 <c>%数据目录%\qa</c>，与 Rust 侧
    /// <c>config::data_dir()</c> 的约定一致（微信 OCR 的 DLL 校验、临时文件都落在那儿）。
    ///
    /// 为什么必须"只执行一次"：Rust 侧用 <c>OnceLock</c> 承载数据目录，
    /// **第一次为准**——第二次传别的目录不会生效，只会让人以为改成功了。
    /// 所以这里也做成幂等，返回同一个结果。
    /// </summary>
    internal static bool EnsureInit()
    {
        lock (InitLock)
        {
            if (_initTried) return _initOk;
            _initTried = true;

            if (!Available)
            {
                _initError = StatusText;
                return false;
            }

            try
            {
                string dir = Path.Combine(AppPaths.DataDir, "qa");
                Directory.CreateDirectory(dir);
                _dataDir = dir;

                IntPtr p = Marshal.StringToCoTaskMemUTF8(dir);
                try
                {
                    int rc = ipqa_init(p);
                    if (rc != 0)
                    {
                        _initError = "ipqa_init 返回 " + rc;
                        CoreLog.Warn("ipqa 初始化失败：" + _initError);
                        return false;
                    }
                }
                finally
                {
                    Marshal.FreeCoTaskMem(p);
                }

                _initOk = true;
                _initError = "";
                CoreLog.Info($"ipqa 已初始化（{VersionText}），数据目录 {dir}");
                return true;
            }
            catch (Exception ex)
            {
                _initError = ex.Message;
                CoreLog.Swallow(ex, "初始化 ipqa");
                return false;
            }
        }
    }

    /// <summary>最近一次初始化失败的原因（空 = 没失败过）。</summary>
    internal static string InitError => _initError;

    /// <summary>初始化时用的数据目录（空 = 没初始化成功）。自检与日志用。</summary>
    internal static string DataDir => _dataDir;

    /// <summary>
    /// 把任意图片文件（png / jpeg / webp）解码后**重新编码成 PNG 字节**再交给 WPF。
    ///
    /// 为什么不是"直接把文件字节喂给 <c>BitmapFrame.Create</c>"：WPF 的图片解码器
    /// **不认 webp**（.NET 10 也没有内置 webp 解码），而 QA 那 220 个图标全是 webp。
    /// 由 Rust 侧统一解码+重编码，C# 这边只面对一种格式，不必为"哪个编码器缺了"
    /// 写第二套分支。
    ///
    /// 返回 null 表示解不出来（文件不在 / 不是图片 / 位数不对）—— 调用方应当
    /// 退化到字母徽标，而不是把异常抛到界面上。
    /// </summary>
    internal static BitmapSource? DecodeToPng(string path)
    {
        if (string.IsNullOrWhiteSpace(path)) return null;
        if (!EnsureInit()) return null;

        IntPtr nativePath = IntPtr.Zero;
        IntPtr buffer = IntPtr.Zero;
        nuint length = 0;
        try
        {
            nativePath = Marshal.StringToCoTaskMemUTF8(path);

            /* 出参先清零：Rust 侧失败时保证不写，但"保证"只写在它那边的注释里，
             * 这里自己再清一次，任何情况下都不会拿一个野指针去 free。 */
            buffer = IntPtr.Zero;
            length = 0;

            int rc = ipqa_image_png(nativePath, out buffer, out length);
            if (rc != 0)
            {
                /* -2 = 读文件失败（最常见：图标文件本来就没有）
                 * -3 = 解码失败（后缀标错的图标，或者根本不是图片）
                 * 这两条是**预期内**的，用 Info 级记一行就够，别刷 Warn。 */
                CoreLog.Info($"ipqa_image_png 失败（{rc}）：{path}");
                return null;
            }

            if (buffer == IntPtr.Zero || length == 0)
            {
                CoreLog.Warn("ipqa_image_png 说成功，但没给出字节：" + path);
                return null;
            }

            /* 长度是 nuint：32 位进程下也安全（图标级别不可能超过 4 GB）。
             * 强转 int 前先挡一道，免得将来有人拿它解大图。 */
            if (length > int.MaxValue)
            {
                CoreLog.Warn($"图片解出来超过 2 GB，拒绝处理：{path}");
                return null;
            }

            int n = (int)length;
            var bytes = new byte[n];
            Marshal.Copy(buffer, bytes, 0, n);

            /* 解码细节集中在 FrameFromPng（OnLoad 那条注释也在那里）。 */
            return FrameFromPng(bytes);
        }
        catch (Exception ex)
        {
            CoreLog.Swallow(ex, "解码图片 " + path);
            return null;
        }
        finally
        {
            /* 顺序不能反：先 free 字节，再 free 路径串。
             * `length` 必须**原样**回传 —— ipqa_image_png 吐出来的 cap 就是它，
             * 传别的值等于让 Rust 用错误的长度重建 Vec，会立刻 UB。 */
            if (buffer != IntPtr.Zero && length != 0) BytesFree(buffer, length);
            if (nativePath != IntPtr.Zero) Marshal.FreeCoTaskMem(nativePath);
        }
    }

    /// <summary>
    /// 本地抠图（去背景）。纯算法（Closed-Form Matting），**不联网、不要 onnxruntime**。
    ///
    /// <para>
    /// 返回两个东西：<c>Image</c> 是抠好的图（已经是 PNG 解码成的 <see cref="BitmapSource"/>），
    /// <c>NoBackground</c> 表示"这张图**没有可信背景样本**"（主体顶满四边 / 整张一个色）——
    /// 此时 <c>Image</c> **照样有值**，是 Rust 侧退回的保守结果（原图未动）。
    /// </para>
    ///
    /// <para>
    /// <b>为什么 <c>-5</c> 不能按失败丢弃</b>：它是唯一"又给码又给图"的分支。
    /// <c>out_ptr/out_len</c> 里那块内存是 Rust 用 <c>Box::into_raw</c> 吐出来的，
    /// 必须用 <c>ipqa_bytes_free(buf, len)</c> 还回去；"非 0 就当失败、直接 return"
    /// 的写法会把它漏掉 —— 每点一次「去掉背景」漏一张图的量，用户点几十次就能在
    /// 任务管理器里看出来。所以这里的顺序是：**先看 rc，-5 照样接手，读到字节之后再释放**。
    /// </para>
    ///
    /// <para>dll 不在 / 参数为空 / 解码失败，一律返回 <c>(null, false)</c> 且**不抛**。</para>
    /// </summary>
    internal static (BitmapSource? Image, bool NoBackground) MatteToPng(byte[] png)
    {
        (byte[]? bytes, bool noBackground, _) = MatteToPngBytes(png);
        return (bytes == null ? null : FrameFromPng(bytes), noBackground);
    }

    /// <summary>
    /// 抠图的"字节版"：返回抠好的 **PNG 字节** + 是否没有可信背景 + 原始返回码。
    ///
    /// <para>
    /// 为什么要单独有这一层：命令行 <c>--icon-matte</c> 要的是**文件**，不是
    /// <see cref="BitmapSource"/>（它没法直接写出 PNG，还得再转一手）；
    /// 而界面要的是能画的东西。两条路共用同一个 P/Invoke 包装，避免
    /// "CLI 与界面调的不是同一段逻辑"这种最难查的不一致。
    /// </para>
    ///
    /// <para><c>Code</c> 原样带回 Rust 的返回码，<c>--icon-matte</c> 要把它打进报告里。</para>
    /// </summary>
    internal static (byte[]? Png, bool NoBackground, int Code) MatteToPngBytes(byte[] png)
    {
        if (png == null || png.Length == 0) return (null, false, MatteErrArg);
        if (!EnsureInit()) return (null, false, MatteErrArg);

        GCHandle pinned = default;
        IntPtr buffer = IntPtr.Zero;
        nuint length = 0;
        try
        {
            pinned = GCHandle.Alloc(png, GCHandleType.Pinned);
            IntPtr dataPtr = pinned.AddrOfPinnedObject();

            /* 出参先清零：Rust 侧保证失败时不写，但这里自己也清一次，
             * 任何情况下都不会拿一个野指针去 free。 */
            buffer = IntPtr.Zero;
            length = 0;

            int rc = ipqa_matte(dataPtr, (nuint)png.Length, out buffer, out length);

            /* -5 = 「没有可信背景」。**不是失败**：图照样给了，接着往下走。 */
            bool noBackground = rc == MatteNoBackground;
            if (rc != 0 && !noBackground)
            {
                CoreLog.Info($"ipqa_matte 失败（{rc} {MatteErrorText(rc)}）");
                return (null, false, rc);
            }

            if (buffer == IntPtr.Zero || length == 0)
            {
                /* 只有 -5 会走到这里还带 null（此时 Rust 也确实没东西可给），
                 * 其余情况说明 dll 那边"说成功但没给字节"，值得一条 Warn。 */
                if (!noBackground) CoreLog.Warn("ipqa_matte 说成功，但没给出字节");
                return (null, noBackground, rc);
            }

            if (length > int.MaxValue)
            {
                CoreLog.Warn("抠图结果超过 2 GB，拒绝处理");
                return (null, noBackground, rc);
            }

            int n = (int)length;
            var bytes = new byte[n];
            Marshal.Copy(buffer, bytes, 0, n);
            return (bytes, noBackground, rc);
        }
        catch (Exception ex)
        {
            CoreLog.Swallow(ex, "ipqa 抠图");
            return (null, false, MatteErrArg);
        }
        finally
        {
            /* 顺序：先解 pin，再还字节。`length` **原样**回传 —— 见 DecodeToPng。 */
            if (pinned.IsAllocated) pinned.Free();
            if (buffer != IntPtr.Zero && length != 0) BytesFree(buffer, length);
        }
    }

    /// <summary>
    /// 内存里的 PNG 字节 → 冻结的 <see cref="BitmapSource"/>，解不开返回 null（不抛）。
    ///
    /// 给"手上只有字节、没有文件路径"的地方用（图标编辑器抠完图、CLI 读输出图）。
    /// </summary>
    internal static BitmapSource? FrameFromBytes(byte[]? bytes)
    {
        if (bytes == null || bytes.Length == 0) return null;
        try
        {
            return FrameFromPng(bytes);
        }
        catch (Exception ex)
        {
            CoreLog.Swallow(ex, "解码 PNG 字节");
            return null;
        }
    }

    /// <summary>
    /// PNG 字节 → 冻结的 <see cref="BitmapSource"/>。
    ///
    /// <para>
    /// 全项目**只有这一个地方**把内存里的 PNG 变成 WPF 能画的东西
    /// （<see cref="DecodeToPng"/> 与 <see cref="MatteToPng"/> 共用）。
    /// 两处各写一遍的话，<c>BitmapCacheOption.OnLoad</c> 这种"少写一次就悬垂指针"的
    /// 细节迟早有一边漏掉。
    /// </para>
    /// </summary>
    private static BitmapSource FrameFromPng(byte[] bytes)
    {
        using var ms = new MemoryStream(bytes, 0, bytes.Length, writable: false);
        /* PreservePixelFormat + OnLoad：一次性把像素读进内存，
         * 这样流可以立刻关掉（调用方随后就会释放非托管内存）。
         * 不加 OnLoad 的话 BitmapFrame 会延迟解码，等它真要画的时候
         * 那块非托管内存已经还给 Rust 了 —— 那是一次必崩的悬垂指针。 */
        var frame = BitmapFrame.Create(
            ms, BitmapCreateOptions.PreservePixelFormat, BitmapCacheOption.OnLoad);
        frame.Freeze();     // 冻结后可以跨线程用、也能进字典缓存
        return frame;
    }

    /// <summary>把 <c>ipqa_matte</c> 的错误码翻成人话（日志与设置页提示用）。</summary>
    internal static string MatteErrorText(int rc) => rc switch
    {
        0 => "成功",
        MatteErrArg => "参数不对",
        MatteErrDecode => "图片解不开",
        MatteErrSolve => "求解失败",
        MatteErrEncode => "PNG 编码失败",
        MatteNoBackground => "没有可信背景",
        MatteErrPanic => "内核内部错误",
        _ => "未知错误",
    };

    // ── 引擎注册表（三张表共用一个形状） ──

    /// <summary>识别引擎注册表。<c>windows</c> / <c>wechat</c> 是本地引擎，不要凭据。</summary>
    internal static List<QaEngineInfo> GetOcrEngines() => GetEngines("识别", ipqa_ocr_engines);

    /// <summary>翻译引擎注册表。</summary>
    internal static List<QaEngineInfo> GetTransEngines() => GetEngines("翻译", ipqa_trans_engines);

    /// <summary>识图引擎注册表。这里的 <c>kind</c> 是走法（upload / page / url），语义与识别那边不同。</summary>
    internal static List<QaEngineInfo> GetImgSearchEngines() => GetEngines("识图", ipqa_imgsearch_engines);

    /// <summary>
    /// 拉一张注册表。dll 不可用 / 解析失败都返回**空表**（不抛）——
    /// 调用方拿到空表就退化成"只能手填引擎 id"，而不是让设置页打不开。
    /// </summary>
    private static List<QaEngineInfo> GetEngines(string label, Func<IntPtr> call)
    {
        var result = new List<QaEngineInfo>();
        try
        {
            if (!EnsureInit()) return result;

            QaReply reply = QaReply.Parse(TakeAndFreeString(call()));
            if (!reply.Ok)
            {
                CoreLog.Warn($"ipqa {label}引擎注册表读取失败：" + reply.Error);
                return result;
            }
            if (!reply.DataIsArray)
            {
                CoreLog.Warn($"ipqa {label}引擎注册表的 data 不是数组");
                return result;
            }

            foreach (JsonElement row in reply.Data.EnumerateArray())
            {
                var info = row.Deserialize<QaEngineInfo>(QaJson.Options);
                if (info != null && info.Id.Length > 0) result.Add(info);
            }
        }
        catch (Exception ex)
        {
            CoreLog.Swallow(ex, "读取 ipqa " + label + "引擎注册表");
        }
        return result;
    }

    // ── 三个执行函数（同步阻塞，调用方必须 Task.Run） ──

    /// <summary>
    /// 识别一张图（PNG / JPEG / BMP / WebP 都认）。
    ///
    /// ⚠ **同步阻塞**：本地识别最长 15 秒、网络最长 60 秒。调用方必须 <c>Task.Run</c>。
    /// </summary>
    internal static OcrOutcome Ocr(byte[] png, OcrReq req)
    {
        try
        {
            if (!EnsureInit()) return OcrOutcome.Fail("ipqa 内核不可用：" + StatusText);
            if (png == null || png.Length == 0) return OcrOutcome.Fail("没有图片内容");

            string reqJson = QaJson.ToJson(req);
            string raw = InvokeWithPinnedBytes(png, reqJson, (ptr, len, reqPtr) => ipqa_ocr(ptr, len, reqPtr));
            QaReply reply = QaReply.Parse(raw);
            if (!reply.Ok) return OcrOutcome.Fail(reply.Error);

            return new OcrOutcome
            {
                Ok = true,
                /* data 里的 "text" 可能是空串（图上真没文字）—— 那是**成功**，不是失败。 */
                Text = TidyOcrText(reply.GetString("text")),
                /* engine 是 id、engine_name 是显示名 —— 两个字段别混：
                 * 前者用来把下拉框选回去，后者用来在结果窗那行标注上显示。 */
                EngineId = reply.GetString("engine"),
                EngineName = reply.GetString("engine_name"),
            };
        }
        catch (Exception ex)
        {
            CoreLog.Swallow(ex, "ipqa 识别");
            return OcrOutcome.Fail("识别时出错：" + ex.Message);
        }
    }

    /// <summary>
    /// 收拾 OCR 出来的文字：只做一件事 —— 去掉**中日韩字符之间**的空格。
    ///
    /// 为什么要做：Windows 自带的 OCR（<c>windows</c> 引擎）按"每个字一个词"切，
    /// 于是「测试文字」出来是「测 试 文 字」。这句话直接拿去翻译、拿去粘贴都是废的，
    /// 用户第一反应是"识别得不准"，其实是分词策略的问题。
    ///
    /// 边界：只在**空格两侧都是中日韩字符**时才删；英文单词之间的空格、
    /// 中英混排里的空格、换行、数字与单位之间的空格全部原样保留 ——
    /// 因为英文 OCR 用的是真空格，删掉就成了 <c>helloworld</c>。
    /// </summary>
    internal static string TidyOcrText(string? text)
    {
        if (string.IsNullOrEmpty(text)) return string.Empty;

        var sb = new StringBuilder(text.Length);
        int i = 0;
        while (i < text.Length)
        {
            char c = text[i];

            /* 换行原样搬（OCR 的分行是有意义的），不吃进下面那条分支 */
            if (c == '\r' || c == '\n') { sb.Append(c); i++; continue; }

            /* 空格 / 不换行空格 / 全角空格：先看前后都是什么再决定留不留 */
            if (c == ' ' || c == '\u00A0' || c == '\u3000')
            {
                int j = i;
                while (j < text.Length && (text[j] == ' ' || text[j] == '\u00A0' || text[j] == '\u3000')) j++;

                bool hasPrev = sb.Length > 0;
                char prev = hasPrev ? sb[sb.Length - 1] : '\0';
                char next = j < text.Length ? text[j] : '\0';

                if (hasPrev && IsCjk(prev) && IsCjk(next))
                {
                    /* 汉字之间的空格是分词噪声，丢掉 */
                    i = j;
                    continue;
                }

                /* 其余位置压成一个普通空格（全角空格在译文里会被当字符数计，也一并规整） */
                sb.Append(' ');
                i = j;
                continue;
            }

            sb.Append(c);
            i++;
        }

        return sb.ToString().Trim();
    }

    /// <summary>是不是中日韩字符或全角标点（<see cref="TidyOcrText"/> 用）。</summary>
    private static bool IsCjk(char c)
        => (c >= '\u3400' && c <= '\u9FFF')      /* 扩展 A + 基本区：汉字 */
        || (c >= '\u3040' && c <= '\u30FF')      /* 平假名 / 片假名 */
        || (c >= '\uAC00' && c <= '\uD7AF')      /* 谚文音节 */
        || (c >= '\u3000' && c <= '\u303F')      /* 中日韩标点（、。「」等） */
        || (c >= '\uFF00' && c <= '\uFFEF');     /* 全角字符与标点 */

    /// <summary>翻译一段文字。**同步阻塞**（网络），调用方必须 <c>Task.Run</c>。</summary>
    internal static TransOutcome Translate(string text, TransReq req)
    {
        try
        {
            if (!EnsureInit()) return TransOutcome.Fail("ipqa 内核不可用：" + StatusText);
            if (string.IsNullOrWhiteSpace(text)) return TransOutcome.Fail("没有要翻译的文字");

            string reqJson = QaJson.ToJson(req);
            IntPtr textPtr = IntPtr.Zero;
            IntPtr reqPtr = IntPtr.Zero;
            try
            {
                textPtr = Marshal.StringToCoTaskMemUTF8(text);
                reqPtr = Marshal.StringToCoTaskMemUTF8(reqJson);
                QaReply reply = QaReply.Parse(TakeAndFreeString(ipqa_translate(textPtr, reqPtr)));
                if (!reply.Ok) return TransOutcome.Fail(reply.Error);
                return new TransOutcome { Ok = true, Text = reply.GetString("text") };
            }
            finally
            {
                if (textPtr != IntPtr.Zero) Marshal.FreeCoTaskMem(textPtr);
                if (reqPtr != IntPtr.Zero) Marshal.FreeCoTaskMem(reqPtr);
            }
        }
        catch (Exception ex)
        {
            CoreLog.Swallow(ex, "ipqa 翻译");
            return TransOutcome.Fail("翻译时出错：" + ex.Message);
        }
    }

    /// <summary>识图。**同步阻塞**（可能要上传图片），调用方必须 <c>Task.Run</c>。</summary>
    internal static ImgOutcome ImgSearch(byte[] png, ImgReq req)
    {
        try
        {
            if (!EnsureInit()) return ImgOutcome.Fail("ipqa 内核不可用：" + StatusText);
            if (png == null || png.Length == 0) return ImgOutcome.Fail("没有图片内容");

            string reqJson = QaJson.ToJson(req);
            string raw = InvokeWithPinnedBytes(png, reqJson, (ptr, len, reqPtr) => ipqa_imgsearch(ptr, len, reqPtr));
            QaReply reply = QaReply.Parse(raw);
            if (!reply.Ok) return ImgOutcome.Fail(reply.Error);

            return new ImgOutcome
            {
                Ok = true,
                Url = reply.GetString("url"),
                File = reply.GetString("file"),
            };
        }
        catch (Exception ex)
        {
            CoreLog.Swallow(ex, "ipqa 识图");
            return ImgOutcome.Fail("识图时出错：" + ex.Message);
        }
    }

    /// <summary>
    /// 解码一张图里的二维码。**不联网、不阻塞**（纯 CPU，一张 264×264 的码是微秒级），
    /// 所以和 <see cref="Ocr"/> / <see cref="Translate"/> / <see cref="ImgSearch"/>
    /// 那三个"必须 Task.Run"的不是一类，可以直接在自检里同步调。
    ///
    /// 返回值里的 <see cref="QrDecodeOutcome.Text"/> 与 <see cref="QrCode.Encode"/>
    /// 编进去的内容**逐字相同** —— 这正是这条链路存在的意义：
    /// 只钉 PNG 形状证明不了"这张图真的能扫出来"。
    /// </summary>
    internal static QrDecodeOutcome QrDecode(byte[] png)
    {
        try
        {
            /* 注意这里**不要求** EnsureInit()：解码不用数据目录、不用凭据、
             * 不碰网络。要求初始化等于"少调一次 init 就解不出码"，
             * 而自检里那几条反例（空数组 / 1×1 PNG）本来就不该依赖初始化状态。 */
            if (!Available) return QrDecodeOutcome.Fail("ipqa 内核不可用：" + StatusText);
            if (png == null || png.Length == 0) return QrDecodeOutcome.Fail("没有图片内容");

            /* 复用识图那条的写法：GCHandle 钉住 + 零拷贝传指针。
             * `ipqa_qr_decode` 没有请求 JSON，所以传空串、让 lambda 把 reqPtr 丢掉 ——
             * 这样不必为"少一个参数"再写一个 helper，形状与其它三条保持一致。 */
            string raw = InvokeWithPinnedBytes(png, "", (ptr, len, _) => ipqa_qr_decode(ptr, len));
            QaReply reply = QaReply.Parse(raw);
            if (!reply.Ok) return QrDecodeOutcome.Fail(reply.Error);

            return new QrDecodeOutcome
            {
                Ok = true,
                Text = reply.GetString("text"),
                Count = reply.GetInt("count"),
            };
        }
        catch (Exception ex)
        {
            CoreLog.Swallow(ex, "ipqa 二维码解码");
            return QrDecodeOutcome.Fail("二维码解码时出错：" + ex.Message);
        }
    }

    /// <summary>
    /// 读 Quick Achieve 的数据目录并把配置解成明文。**只读**，不写任何文件。
    ///
    /// <paramref name="qaDataDir"/> 是**源**目录（<c>%APPDATA%\QuickAchieve</c>），
    /// 不是本库的数据目录 —— 两个别搞混。
    /// </summary>
    internal static QaImportData QaImport(string qaDataDir)
    {
        try
        {
            if (string.IsNullOrWhiteSpace(qaDataDir)) return QaImportData.Fail("没有指定 Quick Achieve 数据目录");
            if (!EnsureInit()) return QaImportData.Fail("ipqa 内核不可用：" + StatusText);

            IntPtr dirPtr = IntPtr.Zero;
            try
            {
                dirPtr = Marshal.StringToCoTaskMemUTF8(qaDataDir);
                QaReply reply = QaReply.Parse(TakeAndFreeString(ipqa_qa_import(dirPtr)));
                if (!reply.Ok) return QaImportData.Fail(reply.Error);

                return new QaImportData
                {
                    Ok = true,
                    HasPassword = reply.DataIsObject
                                  && reply.Data.TryGetProperty("has_password", out JsonElement hp)
                                  && hp.ValueKind == JsonValueKind.True,
                    IconsDir = reply.GetString("icons_dir"),
                    WechatOcrDir = reply.GetString("wechat_ocr_dir"),
                    /* config 可能不存在（老版本 QA 没这个键）：给一个 Undefined，
                     * Str()/Map() 对 Undefined 都返回空，不会抛。 */
                    Config = reply.DataIsObject && reply.Data.TryGetProperty("config", out JsonElement cfg)
                        ? cfg.Clone()
                        : default,
                };
            }
            finally
            {
                if (dirPtr != IntPtr.Zero) Marshal.FreeCoTaskMem(dirPtr);
            }
        }
        catch (Exception ex)
        {
            CoreLog.Swallow(ex, "ipqa 迁移 Quick Achieve 配置");
            return QaImportData.Fail("读取 Quick Achieve 配置失败：" + ex.Message);
        }
    }

    /// <summary>
    /// 调一个"收图片字节 + 请求 JSON"的导出。
    ///
    /// **必须把托管数组 pin 住**：调用是同步阻塞的（最长 60 秒），期间 GC 会搬动
    /// 托管数组；不 pin 就等于把一个会移动的地址交给 Rust，它在第 30 秒读到的是垃圾。
    /// 这个 bug 只在"图很大 + 恰好触发了压缩 GC + 恰好是慢请求"时出现，
    /// 开发机上几乎复现不了。
    ///
    /// 为什么不用 <c>Marshal.AllocHGlobal</c> 拷一份出来再传：那是把整张图（几 MB）
    /// 多拷一遍，还得自己记得 free；<see cref="GCHandle"/> 是零拷贝的正解。
    /// </summary>
    private static string InvokeWithPinnedBytes(
        byte[] bytes,
        string reqJson,
        Func<IntPtr, nuint, IntPtr, IntPtr> call)
    {
        GCHandle pinned = default;
        IntPtr reqPtr = IntPtr.Zero;
        try
        {
            pinned = GCHandle.Alloc(bytes, GCHandleType.Pinned);
            IntPtr dataPtr = pinned.AddrOfPinnedObject();
            reqPtr = Marshal.StringToCoTaskMemUTF8(reqJson);
            return TakeAndFreeString(call(dataPtr, (nuint)bytes.Length, reqPtr));
        }
        finally
        {
            /* 顺序：先解 pin，再释放请求串。**pin 一定要在 finally 里解** ——
             * 漏一次就是一块永久钉住的内存，用户多截几次图就会看到内存只涨不落。 */
            if (pinned.IsAllocated) pinned.Free();
            if (reqPtr != IntPtr.Zero) Marshal.FreeCoTaskMem(reqPtr);
        }
    }

    /// <summary>探测一次 dll。故意不抛：缺 dll 是**正常状态**（精简发布、杀软隔离）。</summary>
    private static void Probe()
    {
        if (_probed) return;
        _probed = true;
        try
        {
            IntPtr p = ipqa_version();
            string text = TakeAndFreeString(p);
            _version = text;

            /* ipqa_version 的返回形状是 {"ok":true,"data":"0.1.0 …"}。
             * 只做最粗的检查：能拿到非空串、且里面有 "ok" —— 真正的 JSON 解析
             * 留给需要字段的调用方，探测层不该因为多了个字段就判 dll 坏了。 */
            _available = text.Length > 0 && text.Contains("\"ok\"", StringComparison.Ordinal);
            _status = _available ? "ipqa.dll 就绪（" + Shorten(text) + "）" : "ipqa.dll 应答异常：" + Shorten(text);
        }
        catch (DllNotFoundException)
        {
            _available = false;
            _status = "找不到 ipqa.dll（随程序发布的原生 OCR/翻译/识图内核）";
        }
        catch (EntryPointNotFoundException ex)
        {
            _available = false;
            _status = "ipqa.dll 版本不匹配：" + ex.Message;
        }
        catch (BadImageFormatException ex)
        {
            _available = false;
            _status = "ipqa.dll 位数不对（需要 x64）：" + ex.Message;
        }
        catch (Exception ex)
        {
            _available = false;
            _status = "加载 ipqa.dll 失败：" + ex.Message;
        }
    }

    /// <summary>重新探测（自检里"把 dll 拷进来再看"用）。</summary>
    internal static void ResetProbe()
    {
        _probed = false;
        _available = false;
        _status = "未探测";
        _version = "";
    }

    /// <summary>把一段返回串从 dll 那里读出来并立即释放。空指针按空串算。</summary>
    private static string TakeAndFreeString(IntPtr p)
    {
        if (p == IntPtr.Zero) return "";
        try
        {
            /* Marshal.PtrToStringUTF8 会读到 NUL 为止；Rust 侧吐的就是 CString。 */
            return Marshal.PtrToStringUTF8(p) ?? "";
        }
        finally
        {
            NativeFree(p);
        }
    }

    /// <summary>状态串太长时截断：日志里只要看个大概。</summary>
    private static string Shorten(string text)
        => text.Length <= 120 ? text : text[..117] + "…";

    // ── 原始导入。签名与 src/ipqa/src/lib.rs 的导出严格一一对应，改一个必须改两个 ──

    [DllImport(Dll, EntryPoint = "ipqa_init", CallingConvention = CallingConvention.Cdecl)]
    private static extern int ipqa_init(IntPtr dataDirUtf8);

    [DllImport(Dll, EntryPoint = "ipqa_version", CallingConvention = CallingConvention.Cdecl)]
    private static extern IntPtr ipqa_version();

    /* 下面这三张注册表、三个执行函数、一个迁移入口，签名与
     * src/ipqa/src/lib.rs 的 #[no_mangle] 导出严格一一对应，改一个必须改两个。
     *
     * 返回指针一律是 Rust 里 CString 的所有权，**必须**用 ipqa_free 还
     * （见 NativeFree）。签名写成 IntPtr 而不是 string：让 string 交给
     * P/Invoke 自动 marshal 的话，它用的是 CoTaskMemFree，而那块内存来自
     * Rust 的全局分配器 —— 是 UB。 */
    [DllImport(Dll, EntryPoint = "ipqa_ocr_engines", CallingConvention = CallingConvention.Cdecl)]
    private static extern IntPtr ipqa_ocr_engines();

    [DllImport(Dll, EntryPoint = "ipqa_trans_engines", CallingConvention = CallingConvention.Cdecl)]
    private static extern IntPtr ipqa_trans_engines();

    [DllImport(Dll, EntryPoint = "ipqa_imgsearch_engines", CallingConvention = CallingConvention.Cdecl)]
    private static extern IntPtr ipqa_imgsearch_engines();

    /// <summary>Rust：<c>char* ipqa_ocr(const uint8_t* png, size_t len, const char* req_json)</c>。</summary>
    [DllImport(Dll, EntryPoint = "ipqa_ocr", CallingConvention = CallingConvention.Cdecl)]
    private static extern IntPtr ipqa_ocr(IntPtr png, nuint len, IntPtr reqJson);

    /// <summary>Rust：<c>char* ipqa_translate(const char* text, const char* req_json)</c>。</summary>
    [DllImport(Dll, EntryPoint = "ipqa_translate", CallingConvention = CallingConvention.Cdecl)]
    private static extern IntPtr ipqa_translate(IntPtr textUtf8, IntPtr reqJson);

    /// <summary>Rust：<c>char* ipqa_imgsearch(const uint8_t* png, size_t len, const char* req_json)</c>。</summary>
    [DllImport(Dll, EntryPoint = "ipqa_imgsearch", CallingConvention = CallingConvention.Cdecl)]
    private static extern IntPtr ipqa_imgsearch(IntPtr png, nuint len, IntPtr reqJson);

    /// <summary>
    /// Rust：<c>char* ipqa_qr_decode(const uint8_t* png, size_t len)</c>。
    /// 返回 <c>{"ok":true,"data":{"text":"…","count":N}}</c>。**没有请求 JSON** ——
    /// 解码不需要任何参数（不像识别/翻译要挑引擎），所以签名比上面三条少一个指针。
    /// </summary>
    [DllImport(Dll, EntryPoint = "ipqa_qr_decode", CallingConvention = CallingConvention.Cdecl)]
    private static extern IntPtr ipqa_qr_decode(IntPtr png, nuint len);

    /// <summary>Rust：<c>char* ipqa_qa_import(const char* qa_data_dir_utf8)</c>。只读 + 解密。</summary>
    [DllImport(Dll, EntryPoint = "ipqa_qa_import", CallingConvention = CallingConvention.Cdecl)]
    private static extern IntPtr ipqa_qa_import(IntPtr qaDataDirUtf8);

    /// <summary>
    /// Rust 侧：<c>int32_t ipqa_image_png(const char* path, uint8_t** out, size_t* len)</c>。
    /// 0 = 成功；负数是错误码（-1 参数 / -2 读文件 / -3 解码 / -4 编码 / -90 panic）。
    /// 失败时保证 out 是 null、len 是 0。
    /// </summary>
    [DllImport(Dll, EntryPoint = "ipqa_image_png", CallingConvention = CallingConvention.Cdecl)]
    private static extern int ipqa_image_png(IntPtr pathUtf8, out IntPtr ptr, out nuint len);

    /// <summary>
    /// Rust 侧：<c>int32_t ipqa_matte(const uint8_t* png, size_t len,
    /// uint8_t** out, size_t* len)</c>。
    /// 0 = 成功；-1 参数 / -2 解码 / -3 求解 / -4 编码 / -5 **没有可信背景（仍给图）** /
    /// -90 panic。除 -5 之外失败时保证 out 是 null、len 是 0。
    /// </summary>
    [DllImport(Dll, EntryPoint = "ipqa_matte", CallingConvention = CallingConvention.Cdecl)]
    private static extern int ipqa_matte(IntPtr png, nuint len, out IntPtr ptr, out nuint outLen);

    [DllImport(Dll, EntryPoint = "ipqa_bytes_free", CallingConvention = CallingConvention.Cdecl)]
    private static extern void ipqa_bytes_free(IntPtr p, nuint len);

    [DllImport(Dll, EntryPoint = "ipqa_free", CallingConvention = CallingConvention.Cdecl)]
    private static extern void ipqa_free(IntPtr p);

    /// <summary>释放 dll 给回来的字节缓冲。长度必须与 <see cref="ipqa_image_png"/> 吐出的一致。</summary>
    private static void BytesFree(IntPtr p, nuint len)
    {
        try { ipqa_bytes_free(p, len); }
        catch (Exception ex) { CoreLog.Swallow(ex, "释放 ipqa 图片缓冲"); }
    }

    /// <summary>释放 dll 给回来的字符串。</summary>
    private static void NativeFree(IntPtr p)
    {
        try { ipqa_free(p); }
        catch (Exception ex) { CoreLog.Swallow(ex, "释放 ipqa 字符串"); }
    }
}
