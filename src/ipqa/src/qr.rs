//! 二维码**解码**（v1.8.4）。
//!
//! # 为什么需要它
//!
//! 生成那一侧在 C#（`Core/Qa/QrCode.cs` 用 QRCoder 的 `PngByteQRCode`），
//! 而那个文件的注释自己写着"**只生成、不解码**"。于是自检只钉了**形状**：
//! PNG 签名是 `89 50 4E 47`、模块数满足 `4v+17`、1200 能过 1201 不能过、
//! 每模块像素数被夹到 1..=32。这些全是"生成器没崩"的证据，
//! **一条都不证明"这张图真的能扫出来"**。
//!
//! 最典型的漏网错误是编码那一侧：`forceUtf8: false` 时中文会被换成 `'?'`，
//! 生成"成功"、PNG 完全合法、模块数完全合法，扫出来却是问号 ——
//! 这种错在形状断言下**永远绿**。
//!
//! 所以这里补一条"编进去什么、解出来就是什么"的闭环。
//!
//! # 为什么在 Rust 侧做，而不是 C#
//!
//! C# 侧加一个解码库 = 一份新依赖 + 新的托管/原生边界（QRCoder 只管生成）。
//! 这个 crate 已经是"字节进、结论出"的内核，加一个纯 Rust 的识别器代价最小，
//! 而且解码失败不会带崩 WPF 进程（[`crate::guarded`] 兜着）。
//!
//! # 依赖取舍（rqrr 会不会把 image 的默认特性带进来）
//!
//! `rqrr` 的 `image` 依赖是 `optional = true` + **`default-features = false`**，
//! 版本约束 `>= 0.24, <= 0.25`，与我们已有的 `image 0.25` 是同一份。
//! 实测（`cargo tree -e features -i image`）改前改后完全一致，只有
//! `jpeg` / `png` / `webp` 三个特性 —— **没有**带进 gif / tiff / bmp / ico / hdr / pnm。
//! 所以不需要为了"收窄"再给 image 加一堆约束。
//!
//! 唯一要留心的是**特性名**：rqrr 的默认特性叫 `img`（`default = ["img"]`，
//! `img = ["image"]`），而 `impl ImageBuffer for image::ImageBuffer<Luma<u8>,…>` 那段
//! 由 `#[cfg(feature = "img")]` 门控。写成 `features = ["image"]`（依赖名）能编译过
//! rqrr 本身，但 `PreparedImage::prepare(luma8)` 会找不到 `ImageBuffer` 实现。
//! 所以 Cargo.toml 里写的是 `default-features = false, features = ["img"]` ——
//! 效果等于默认值，但把"我们要的就是这一条"写在纸面上。
//!
//! # 只认 PNG
//!
//! 入口收的是 **PNG 字节**，不是文件路径、也不是任意图片：调用方是自检里
//! `QrCode.Encode` 刚吐出来的那串字节，形状是确定的。
//! `image::load_from_memory` 按魔数猜格式，所以顺手也认 JPEG/WebP，
//! 但"只认 PNG"是契约 —— 别指望它去解 GIF 动图。

use image::DynamicImage;

/// 从 PNG 字节里解出第一个二维码的文字，以及**成功解出**的二维码个数。
///
/// 返回值是 `(文字, 个数)`：
///   · 成功 → `Ok((text, count))`，`count >= 1`；
///   · 图里一个码都没有 / 一个都解不开 → `Err("图里没有识别到二维码")`；
///   · 图本身解不开（不是图片、字节被截断） → `Err("图片解不开：…")`。
///
/// `count` 数的是**真正解出来的**那些，不是 `detect_grids` 报的候选框数量。
/// 候选框会误报（照片里的方格纸、屏幕边框都可能被当成定位图案），
/// 把它们算进"图里有几个二维码"是错的；能解出文字的才算。
///
/// 多个码时返回**第一个**解出来的。多码的场景是"一张截图里并排放了两个码"，
/// 那时候界面上只显示一条结果本来就是将就，但"至少给出一个 + 告诉用户还有几个"
/// 比"返回空"有用得多。
///
/// # 错误串是人话
///
/// 两条错误都是直接显示给用户的中文（见 lib.rs 模块注释第三条硬约束），
/// 不许改成 `Error: E_FAIL` 那种。
pub fn decode(png: &[u8]) -> Result<(String, usize), String> {
    /* 空输入先挡：`load_from_memory` 对空切片报的是
     * "The image format could not be determined"，对用户等于没说。
     * 自检的反例（空数组）走的就是这一条。 */
    if png.is_empty() {
        return Err("图片解不开：没有收到任何字节".to_string());
    }

    let image = image::load_from_memory(png).map_err(|e| format!("图片解不开：{e}"))?;

    /* 灰度化交给 rqrr 的定位器：它内部只按亮度做二值化（`prepare` 里那套
     * 行均值阈值），彩色信息一个字节都用不上。先转成 `Luma8` 是为了让
     * `PreparedImage::prepare` 拿到它要的 `ImageBuffer`，
     * 而不是自己再写一遍 RGBA → 灰度的循环。 */
    let luma = to_luma(&image);
    let mut prepared = rqrr::PreparedImage::prepare(luma);

    /* `detect_grids` 要 `&mut self`：它会把候选框的信息缓存回去。 */
    let grids = prepared.detect_grids();

    let mut first: Option<String> = None;
    let mut count: usize = 0;
    for grid in &grids {
        /* 单个候选框解不开是**正常**的（误检），不是错误 —— 继续看下一个。
         * 只有"全部解不开"才是 `Err`。 */
        let Ok((_meta, content)) = grid.decode() else {
            continue;
        };
        count += 1;
        if first.is_none() {
            /* ★ 原样返回，**不做** trim。
             *
             * 这一条是实测出来的，不是"看起来更稳"：把 rqrr 0.11 对夹具的原始输出
             * 打出来是 `RAW="hello-ipqa-2026"` / `LEN=15` —— 正好等于编进去的 15 个
             * ASCII 字符，**没有**尾部换行。也就是说 `trim_end_matches(['\r','\n'])`
             * 在这里恒等于没做。
             *
             * 而"恒等于没做"的东西一旦加上就只剩坏处：用户完全可以编一段以 `\n`
             * 结尾的文字（比如从编辑器里复制的一整段），那个换行是**他内容的一部分**，
             * 剪掉就是篡改 —— 而判据恰恰是"解出来的必须与编进去的全等"。
             * 所以这里保持原样，把"要不要剪"的决定权留给内容本身。 */
            first = Some(content);
        }
    }

    match first {
        Some(text) => Ok((text, count)),
        None => Err("图里没有识别到二维码".to_string()),
    }
}

/// `DynamicImage` → `Luma8`，但**不消耗**调用方的 image（调用方可能还要用）。
///
/// `DynamicImage::to_luma8` 本来就有，这里包一层只是为了让"我们只做灰度化、
/// 不做别的预处理"这件事有个名字 —— 以后谁想加锐化/二值化，改这里一处即可。
fn to_luma(image: &DynamicImage) -> image::GrayImage {
    image.to_luma8()
}

#[cfg(test)]
mod tests {
    use super::*;

    /// 夹具：由 C# 侧 `QrCode.Encode("hello-ipqa-2026", ...)` 生成一次的真实二维码 PNG
    /// （ECCLevel.M / forceUtf8 / eciMode=Default / 每模块 8 像素 / 33 模块）。
    ///
    /// 用 `include_bytes!` 而不是运行时读文件：测试的当前目录随 `cargo test` 的
    /// 调用位置变（crate 根 / workspace 根都见过），读相对路径会在某一边静默失败。
    /// 编进二进制之后，夹具跟着测试二进制走，路径问题不存在。
    const FIXTURE: &[u8] = include_bytes!("../tests/fixtures/qr-hello.png");

    /// 正例：真实二维码 → 文字全等 + 只有一个。
    ///
    /// 这条是"生成器真的能产出可扫的图"的唯一证据。改生成参数（比如
    /// `forceUtf8: false`）会让它红 —— 那正是它存在的理由。
    #[test]
    fn decodes_the_real_fixture_exactly() {
        let (text, count) = decode(FIXTURE).expect("夹具必须能解出来");
        assert_eq!(text, "hello-ipqa-2026", "解出来的文字必须与编进去的逐字相同");
        assert_eq!(count, 1, "一张图里只有一个二维码");
    }

    /// 反例：空字节。必须是 `Err`，且错误串非空、是人话。
    #[test]
    fn empty_bytes_are_an_error_not_a_panic() {
        let err = decode(&[]).expect_err("空字节不可能解出二维码");
        assert!(!err.is_empty(), "错误串不许是空的");
        assert!(err.contains("图片解不开"), "空输入的错误串要说清是图片的问题：{err}");
    }

    /// 反例：随便几个字节（连图片都不是）。
    #[test]
    fn garbage_bytes_are_an_error_not_a_panic() {
        let err = decode(&[0x00, 0x01, 0x02, 0x03, 0x04, 0x05, 0x06, 0x07])
            .expect_err("不是图片的字节不可能解出二维码");
        assert!(!err.is_empty(), "错误串不许是空的");
        assert!(err.contains("图片解不开"), "错误串要说清是图片的问题：{err}");
    }

    /// 反例：**合法的 PNG、但不是二维码**（纯色图）。
    ///
    /// 这一条与上面两条不同：图片本身完全能解开，只是里面没有码。
    /// 它钉的是"图片解开了但没找到码"这条分支给的是另一句人话，
    /// 而且**不 panic** —— 现实里用户会喂进来一张截图，这条是最常走的路径。
    #[test]
    fn a_valid_png_without_a_qr_is_an_error() {
        let png = solid_png();
        let err = decode(&png).expect_err("纯色图里不可能有二维码");
        assert!(!err.is_empty(), "错误串不许是空的");
        assert_eq!(err, "图里没有识别到二维码", "这是「图能解开但没码」，不是「图片解不开」");
    }

    /// 反例：截断的 PNG（前 32 字节）。**必须不 panic** —— 用户拖进来的文件
    /// 可能是下载了一半的。`load_from_memory` 会返回 `Err`，我们翻成人话。
    #[test]
    fn a_truncated_png_is_an_error_not_a_panic() {
        let cut = &FIXTURE[..32.min(FIXTURE.len())];
        let err = decode(cut).expect_err("截断的 PNG 不该解出二维码");
        assert!(!err.is_empty(), "错误串不许是空的");
    }

    /// rqrr **不会**给内容补尾部换行 —— 这条把"要不要 trim"的决定钉死。
    ///
    /// 实测数据：rqrr 0.11 对上面那张夹具的原始输出是 `"hello-ipqa-2026"` / 15 字节，
    /// 与编进去的 15 个 ASCII 字符逐字相同。所以 `decode` 里**没有**做
    /// `trim_end_matches(['\r','\n'])`。
    ///
    /// 为什么要专门为"没做某件事"写一条测试：这条决定看起来像"少写一行代码"，
    /// 而将来有人看到"解码结果可能有尾部换行"的传言时，最自然的动作就是加一行 trim
    /// —— 那会把用户内容里**本来就有的**尾部换行剪掉，而判据是"解出来必须与编进去全等"。
    /// 这条测试一旦因为"内容长度变了"而红，就是有人加了 trim。
    #[test]
    fn rqrr_does_not_append_a_trailing_newline() {
        let (text, _) = decode(FIXTURE).expect("夹具必须能解出来");
        assert_eq!(text.len(), "hello-ipqa-2026".len(), "长度变了 = 有人动了 trim");
        assert!(!text.ends_with('\n'), "rqrr 不补换行，这里也不许剪/补");
        assert!(!text.ends_with('\r'), "rqrr 不补换行，这里也不许剪/补");
    }

    /// 造一张 64×64 的纯白 PNG。用 `image` 自己的编码器，避免再引一份夹具文件。
    fn solid_png() -> Vec<u8> {        let img = image::RgbImage::from_pixel(64, 64, image::Rgb([255u8, 255u8, 255u8]));
        let mut out = std::io::Cursor::new(Vec::new());
        DynamicImage::ImageRgb8(img)
            .write_to(&mut out, image::ImageFormat::Png)
            .expect("内存里编码 PNG 不该失败");
        out.into_inner()
    }
}
