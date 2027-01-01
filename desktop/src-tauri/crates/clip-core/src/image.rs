//! 图片编码 / 解码 / 文件名（对齐 C# `ImageCodec.cs`）。
//!
//! - Auto：任意像素 alpha < 255 → PNG，否则 JPEG。
//! - JPEG：白底合成，quality 夹取到 40..=100。
//! - 最大边 `max_dimension`（0 = 不缩放）：只缩不放，按最长边等比、四舍五入、端点至少 1。
//! - PNG 输出 RGBA8；JPEG 输出 RGB8（白底）。

use crate::model::{EncodedImage, EncodedImageFormat, ImageEncoding, ImagePayload, RgbaImage};
use crate::settings::AppSettings;
use chrono::{DateTime, Local};
use image::codecs::jpeg::JpegEncoder;
use image::codecs::png::{CompressionType, FilterType as PngFilterType, PngEncoder};
use image::imageops::FilterType;
use image::{ExtendedColorType, ImageEncoder};
use thiserror::Error;

#[derive(Debug, Clone, PartialEq, Eq, Error)]
pub enum ImageError {
    #[error("图片像素数据无效（{width}×{height}，数据长度 {len} 字节）")]
    InvalidPixels { width: u32, height: u32, len: usize },
    #[error("图片尺寸为 0（{0}×{1}）")]
    ZeroDimension(u32, u32),
    #[error("图片数据为空")]
    Empty,
    #[error("图片解码失败：{0}")]
    Decode(String),
    #[error("图片编码失败：{0}")]
    Encode(String),
    #[error("不支持的图片格式")]
    UnsupportedFormat,
}

/// 是否包含任意 alpha < 255 的像素（C# `HasTransparentPixels` 的 RGBA 等价物）。
pub fn has_transparent_pixels(pixels: &RgbaImage) -> bool {
    pixels.data.chunks_exact(4).any(|px| px[3] < 255)
}

/// `EncodedImageFormat` → 文件扩展名（不含点）。
pub fn extension_for_format(format: EncodedImageFormat) -> &'static str {
    match format {
        EncodedImageFormat::Png => "png",
        EncodedImageFormat::Jpeg => "jpg",
        EncodedImageFormat::Tiff => "tiff",
        EncodedImageFormat::Bmp => "bmp",
        EncodedImageFormat::Gif => "gif",
        EncodedImageFormat::Webp => "webp",
        EncodedImageFormat::Other => "bin",
    }
}

fn to_image_buffer(pixels: &RgbaImage) -> Result<image::RgbaImage, ImageError> {
    if pixels.width == 0 || pixels.height == 0 {
        return Err(ImageError::ZeroDimension(pixels.width, pixels.height));
    }
    if !pixels.is_valid() {
        return Err(ImageError::InvalidPixels {
            width: pixels.width,
            height: pixels.height,
            len: pixels.data.len(),
        });
    }
    image::RgbaImage::from_raw(pixels.width, pixels.height, pixels.data.clone()).ok_or(
        ImageError::InvalidPixels {
            width: pixels.width,
            height: pixels.height,
            len: pixels.data.len(),
        },
    )
}

/// 计算缩放后的目标尺寸（C# `Encode` 内算法）。`max_dimension == 0` → 原尺寸。
pub fn scaled_dimensions(width: u32, height: u32, max_dimension: u32) -> (u32, u32) {
    if width == 0 || height == 0 || max_dimension == 0 {
        return (width, height);
    }
    let longest = width.max(height);
    if longest <= max_dimension {
        return (width, height);
    }
    let scale = max_dimension as f64 / longest as f64;
    let w = ((width as f64 * scale).round() as i64).clamp(1, max_dimension as i64) as u32;
    let h = ((height as f64 * scale).round() as i64).clamp(1, max_dimension as i64) as u32;
    (w, h)
}

/// 编码 RGBA 像素。`encoding` 为 Auto 时按透明像素选择；返回实际选用的格式与字节。
pub fn encode_image(
    pixels: &RgbaImage,
    encoding: ImageEncoding,
    jpeg_quality: i32,
    max_dimension: u32,
) -> Result<EncodedImage, ImageError> {
    let img = to_image_buffer(pixels)?;
    let use_png = match encoding {
        ImageEncoding::Auto => has_transparent_pixels(pixels),
        ImageEncoding::Png => true,
        ImageEncoding::Jpeg => false,
    };

    let (tw, th) = scaled_dimensions(pixels.width, pixels.height, max_dimension);
    let resized: image::RgbaImage;
    let source: &image::RgbaImage = if (tw, th) != (pixels.width, pixels.height) {
        resized = image::imageops::resize(&img, tw, th, FilterType::CatmullRom);
        &resized
    } else {
        &img
    };
    let (w, h) = source.dimensions();

    let mut out: Vec<u8> = Vec::new();
    if use_png {
        let encoder = PngEncoder::new_with_quality(
            &mut out,
            CompressionType::Default,
            PngFilterType::Adaptive,
        );
        encoder
            .write_image(source.as_raw(), w, h, ExtendedColorType::Rgba8)
            .map_err(|e| ImageError::Encode(e.to_string()))?;
        Ok(EncodedImage {
            format: EncodedImageFormat::Png,
            bytes: out,
        })
    } else {
        let quality = jpeg_quality.clamp(40, 100) as u8;
        // 白底合成：(r*a + 255*(255-a) + 127) / 255，四舍五入。
        let mut rgb: Vec<u8> = Vec::with_capacity(w as usize * h as usize * 3);
        for px in source.pixels() {
            let [r, g, b, a] = px.0;
            let a16 = a as u32;
            let inv = 255 - a16;
            let comp = |c: u8| -> u8 { ((c as u32 * a16 + 255 * inv + 127) / 255).min(255) as u8 };
            rgb.push(comp(r));
            rgb.push(comp(g));
            rgb.push(comp(b));
        }
        let mut encoder = JpegEncoder::new_with_quality(&mut out, quality);
        encoder
            .encode(&rgb, w, h, ExtendedColorType::Rgb8)
            .map_err(|e| ImageError::Encode(e.to_string()))?;
        Ok(EncodedImage {
            format: EncodedImageFormat::Jpeg,
            bytes: out,
        })
    }
}

/// 对 [`ImagePayload`] 编码（忽略 `payload.original`）。
pub fn encode_payload(
    payload: &ImagePayload,
    encoding: ImageEncoding,
    jpeg_quality: i32,
    max_dimension: u32,
) -> Result<EncodedImage, ImageError> {
    encode_image(&payload.pixels, encoding, jpeg_quality, max_dimension)
}

/// 按 `settings` 编码（imageEncoding / jpegQuality / maxImageDimension）。
pub fn encode_payload_with_settings(
    payload: &ImagePayload,
    settings: &AppSettings,
) -> Result<EncodedImage, ImageError> {
    encode_payload(
        payload,
        settings.image_encoding_enum(),
        settings.jpeg_quality,
        settings.max_image_dimension.max(0) as u32,
    )
}

fn map_format(f: image::ImageFormat) -> EncodedImageFormat {
    use image::ImageFormat as F;
    match f {
        F::Png => EncodedImageFormat::Png,
        F::Jpeg => EncodedImageFormat::Jpeg,
        F::Tiff => EncodedImageFormat::Tiff,
        F::Bmp => EncodedImageFormat::Bmp,
        F::Gif => EncodedImageFormat::Gif,
        F::WebP => EncodedImageFormat::Webp,
        _ => EncodedImageFormat::Other,
    }
}

/// 解码 PNG/JPEG/TIFF/BMP/GIF/WebP 等原始字节为 RGBA + 原编码 + `has_alpha`（任意像素 alpha<255）。
/// 解码带有宽松上限（最长边 65535、单张 ≤ 512 MiB 分配），避免明显的内存炸弹。
pub fn decode_image(bytes: &[u8]) -> Result<ImagePayload, ImageError> {
    if bytes.is_empty() {
        return Err(ImageError::Empty);
    }
    let mut reader = image::ImageReader::new(std::io::Cursor::new(bytes))
        .with_guessed_format()
        .map_err(|e| ImageError::Decode(e.to_string()))?;
    let format = reader.format().ok_or(ImageError::UnsupportedFormat)?;
    let mut limits = image::Limits::default();
    limits.max_image_width = Some(65_535);
    limits.max_image_height = Some(65_535);
    limits.max_alloc = Some(512 * 1024 * 1024);
    reader.limits(limits);
    let decoded = reader
        .decode()
        .map_err(|e| ImageError::Decode(e.to_string()))?;
    let rgba = decoded.to_rgba8();
    let (width, height) = rgba.dimensions();
    let data = rgba.into_raw();
    let pixels = RgbaImage::new(width, height, data);
    let has_alpha = has_transparent_pixels(&pixels);
    Ok(ImagePayload {
        pixels,
        original: Some(EncodedImage {
            format: map_format(format),
            bytes: bytes.to_vec(),
        }),
        has_alpha,
    })
}

// ---------------------------------------------------------------------------
// 文件名
// ---------------------------------------------------------------------------

fn is_invalid_filename_char(c: char) -> bool {
    matches!(c, '<' | '>' | ':' | '"' | '/' | '\\' | '|' | '?' | '*')
        || (c as u32) < 0x20
        || c == '\u{7f}'
}

fn is_reserved_device_name_for_file(name: &str) -> bool {
    // Windows 设备名按**第一个**点前的基名判定：`NUL.tar.gz` 与 `NUL.txt` 一样保留给 NUL 设备。
    // C# `Path.GetFileNameWithoutExtension` 只去掉最后一段扩展名，会漏掉多点形式；这里按 Win32 规则收紧。
    let stem = name.split('.').next().unwrap_or(name).trim_end_matches(' ');
    let upper = stem.to_ascii_uppercase();
    matches!(upper.as_str(), "CON" | "PRN" | "AUX" | "NUL")
        || (upper.len() == 4
            && (upper.starts_with("COM") || upper.starts_with("LPT"))
            && matches!(upper.as_bytes()[3], b'1'..=b'9'))
}

fn has_extension(name: &str) -> bool {
    match name.rfind('.') {
        Some(i) => i + 1 < name.len(),
        None => false,
    }
}

/// 清洗图片文件名（C# `SanitizeImageFileName`）。`extension` 为 `"png"` / `"jpg"`（不含点）。
/// 规则：取基名（去掉 `/`、`\` 前目录）；删除控制字符与 Windows 非法字符；Trim 并去掉尾部点/空格；
/// 空/`.`/`..` → `image.<ext>`；保留设备名加 `_` 前缀；无扩展名补 `.<ext>`；超 180 字符截断。
pub fn sanitize_image_file_name(name: &str, extension: &str) -> String {
    let ext = extension.trim().trim_start_matches('.').to_lowercase();
    let ext = if ext.is_empty() {
        "png".to_string()
    } else {
        ext
    };
    let fallback = format!("image.{}", ext);
    if name.trim().is_empty() {
        return fallback;
    }
    let base = name.rsplit(|c| c == '/' || c == '\\').next().unwrap_or("");
    if base.is_empty() {
        return fallback;
    }
    let filtered: String = base
        .chars()
        .filter(|c| !is_invalid_filename_char(*c))
        .collect();
    let mut cleaned = filtered
        .trim()
        .trim_end_matches(|c| c == '.' || c == ' ')
        .to_string();
    if cleaned.is_empty() || cleaned == "." || cleaned == ".." {
        return fallback;
    }
    if is_reserved_device_name_for_file(&cleaned) {
        cleaned = format!("_{}", cleaned);
    }
    if !has_extension(&cleaned) {
        cleaned.push('.');
        cleaned.push_str(&ext);
    }
    let chars: Vec<char> = cleaned.chars().collect();
    if chars.len() > 180 {
        let last_dot = chars.iter().rposition(|c| *c == '.');
        let mut ext_part: String = match last_dot {
            Some(i) if i + 1 < chars.len() => chars[i..].iter().collect(),
            _ => String::new(),
        };
        if ext_part.chars().count() > 16 {
            ext_part = format!(".{}", ext);
        }
        let ext_len = ext_part.chars().count();
        let max_stem = 180usize.saturating_sub(ext_len);
        let stem_len = last_dot.unwrap_or(chars.len());
        let kept_stem: String = chars[..stem_len.min(max_stem)].iter().collect();
        cleaned = format!("{}{}", kept_stem, ext_part);
    }
    cleaned
}

/// 清洗图片文件扩展名（内部用）：Trim → 去前导 '.' → 小写 → 过滤非法字符/空格/'.' → 空则 "png"。
fn sanitize_image_extension(extension: &str) -> String {
    let e: String = extension
        .trim()
        .trim_start_matches('.')
        .to_lowercase()
        .chars()
        .filter(|c| *c != '.' && *c != ' ' && !is_invalid_filename_char(*c))
        .collect();
    if e.is_empty() {
        "png".to_string()
    } else {
        e
    }
}

/// 生成 `截图_yyyyMMdd_HHmmss.<ext>`（本地时间 now）。
pub fn build_image_name(extension: &str) -> String {
    build_image_name_at(extension, Local::now())
}

/// 同上，使用指定本地时间（测试用）。
pub fn build_image_name_at(extension: &str, local_time: DateTime<Local>) -> String {
    let ext = sanitize_image_extension(extension);
    format!("截图_{}.{}", local_time.format("%Y%m%d_%H%M%S"), ext)
}

/// 图片字节嗅探扩展名（C# `SniffImageExtension`）：PNG 魔数 → "png"，JPEG FF D8 FF → "jpg"，默认 "png"。
pub fn sniff_image_extension(bytes: &[u8]) -> &'static str {
    const PNG_MAGIC: [u8; 8] = [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A];
    if bytes.len() >= 8 && bytes[..8] == PNG_MAGIC {
        "png"
    } else if bytes.len() >= 3 && bytes[..3] == [0xFF, 0xD8, 0xFF] {
        "jpg"
    } else {
        "png"
    }
}

#[cfg(test)]
mod tests {
    use super::*;
    use chrono::TimeZone;

    fn solid(width: u32, height: u32, rgba: [u8; 4]) -> RgbaImage {
        let mut data = Vec::with_capacity((width * height * 4) as usize);
        for _ in 0..width * height {
            data.extend_from_slice(&rgba);
        }
        RgbaImage::new(width, height, data)
    }

    fn payload(pixels: RgbaImage) -> ImagePayload {
        ImagePayload {
            pixels,
            original: None,
            has_alpha: false,
        }
    }

    fn decode_dimensions(bytes: &[u8]) -> (u32, u32) {
        let img = image::load_from_memory(bytes).unwrap();
        (img.width(), img.height())
    }

    #[test]
    fn alpha_detection_and_auto_format() {
        let opaque = solid(3, 3, [255, 0, 0, 255]);
        assert!(!has_transparent_pixels(&opaque));
        let e = encode_image(&opaque, ImageEncoding::Auto, 90, 0).unwrap();
        assert_eq!(e.format, EncodedImageFormat::Jpeg);
        assert_eq!(extension_for_format(e.format), "jpg");
        assert!(e.bytes.starts_with(&[0xFF, 0xD8, 0xFF]));
        // 全透明边框也算
        let mut px = opaque.clone();
        px.data[3] = 254; // 左上角 alpha
        assert!(has_transparent_pixels(&px));
        let e = encode_image(&px, ImageEncoding::Auto, 90, 0).unwrap();
        assert_eq!(e.format, EncodedImageFormat::Png);
        assert!(e
            .bytes
            .starts_with(&[0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A]));
        assert_eq!(extension_for_format(e.format), "png");
        // 显式格式覆盖 auto 判定
        let e = encode_image(&px, ImageEncoding::Jpeg, 90, 0).unwrap();
        assert_eq!(e.format, EncodedImageFormat::Jpeg);
        let e = encode_image(&opaque, ImageEncoding::Png, 90, 0).unwrap();
        assert_eq!(e.format, EncodedImageFormat::Png);
    }

    #[test]
    fn png_preserves_alpha_and_pixels() {
        let mut px = solid(2, 2, [10, 20, 30, 255]);
        px.data[0] = 200;
        px.data[1] = 100;
        px.data[2] = 50;
        px.data[3] = 0; // 全透明
        px.data[7] = 128;
        let e = encode_image(&px, ImageEncoding::Png, 90, 0).unwrap();
        let p = decode_image(&e.bytes).unwrap();
        assert_eq!(p.pixels, px);
        assert!(p.has_alpha);
        assert_eq!(p.original.as_ref().unwrap().format, EncodedImageFormat::Png);
        assert_eq!(p.original.as_ref().unwrap().bytes, e.bytes);
        // 不透明 PNG：has_alpha=false
        let opaque = solid(2, 2, [1, 2, 3, 255]);
        let e = encode_image(&opaque, ImageEncoding::Png, 90, 0).unwrap();
        let p = decode_image(&e.bytes).unwrap();
        assert!(!p.has_alpha);
    }

    #[test]
    fn jpeg_white_background_composition() {
        let px = solid(8, 8, [255, 0, 0, 0]); // 全透明红 → 白底 → 纯白
        let e = encode_image(&px, ImageEncoding::Jpeg, 100, 0).unwrap();
        assert_eq!(e.format, EncodedImageFormat::Jpeg);
        let p = decode_image(&e.bytes).unwrap();
        assert!(!p.has_alpha);
        assert_eq!((p.pixels.width, p.pixels.height), (8, 8));
        for c in p.pixels.data.chunks_exact(4) {
            assert!(
                c[0] >= 250 && c[1] >= 250 && c[2] >= 250,
                "expected white, got {:?}",
                c
            );
            assert_eq!(c[3], 255);
        }
        // 半透明黑 → 中灰
        let px = solid(8, 8, [0, 0, 0, 128]);
        let e = encode_image(&px, ImageEncoding::Jpeg, 100, 0).unwrap();
        let p = decode_image(&e.bytes).unwrap();
        let c = &p.pixels.data[..3];
        assert!(c[0] > 110 && c[0] < 145, "expected mid gray, got {:?}", c);
        // 不透明红 → 红
        let px = solid(8, 8, [255, 0, 0, 255]);
        let e = encode_image(&px, ImageEncoding::Jpeg, 100, 0).unwrap();
        let p = decode_image(&e.bytes).unwrap();
        let c = &p.pixels.data[..3];
        assert!(
            c[0] > 230 && c[1] < 30 && c[2] < 30,
            "expected red, got {:?}",
            c
        );
    }

    #[test]
    fn scaled_dimensions_rules() {
        assert_eq!(scaled_dimensions(400, 200, 0), (400, 200));
        assert_eq!(scaled_dimensions(400, 200, 500), (400, 200)); // 只缩不放
        assert_eq!(scaled_dimensions(400, 200, 400), (400, 200));
        assert_eq!(scaled_dimensions(400, 200, 100), (100, 50));
        assert_eq!(scaled_dimensions(200, 400, 100), (50, 100));
        assert_eq!(scaled_dimensions(3, 2, 2), (2, 1)); // 1.333 round → 1
        assert_eq!(scaled_dimensions(2, 3, 2), (1, 2));
        assert_eq!(scaled_dimensions(3, 3, 2), (2, 2));
        assert_eq!(scaled_dimensions(1000, 1, 1), (1, 1)); // 端点至少 1
        assert_eq!(scaled_dimensions(1, 1000, 1), (1, 1));
        assert_eq!(scaled_dimensions(1000, 3, 500), (500, 2)); // 1.5 → round 2
        assert_eq!(scaled_dimensions(1000, 1, 500), (500, 1));
        assert_eq!(scaled_dimensions(5, 5, 16384), (5, 5));
    }

    #[test]
    fn encode_shrinks_longest_edge() {
        let px = solid(400, 200, [0, 200, 0, 255]);
        let e = encode_image(&px, ImageEncoding::Png, 90, 100).unwrap();
        assert_eq!(decode_dimensions(&e.bytes), (100, 50));
        let e = encode_image(&px, ImageEncoding::Jpeg, 80, 100).unwrap();
        assert_eq!(decode_dimensions(&e.bytes), (100, 50));
        assert_eq!(decode_image(&e.bytes).unwrap().pixels.width, 100);
        // 正方形 & 奇数比例
        let px = solid(3, 2, [0, 0, 255, 255]);
        let e = encode_image(&px, ImageEncoding::Png, 90, 2).unwrap();
        assert_eq!(decode_dimensions(&e.bytes), (2, 1));
        // 不放大
        let px = solid(3, 2, [0, 0, 255, 255]);
        let e = encode_image(&px, ImageEncoding::Png, 90, 100).unwrap();
        assert_eq!(decode_dimensions(&e.bytes), (3, 2));
    }

    #[test]
    fn quality_clamped() {
        let mut px = solid(32, 32, [0, 0, 0, 255]);
        for (i, c) in px.data.chunks_exact_mut(4).enumerate() {
            c[0] = (i * 7 % 256) as u8;
            c[1] = (i * 13 % 256) as u8;
            c[2] = (i * 29 % 256) as u8;
        }
        let low = encode_image(&px, ImageEncoding::Jpeg, 1, 0).unwrap(); // clamp 到 40
        let at40 = encode_image(&px, ImageEncoding::Jpeg, 40, 0).unwrap();
        let high = encode_image(&px, ImageEncoding::Jpeg, 500, 0).unwrap(); // clamp 到 100
        let at100 = encode_image(&px, ImageEncoding::Jpeg, 100, 0).unwrap();
        assert_eq!(low.bytes, at40.bytes);
        assert_eq!(high.bytes, at100.bytes);
        assert!(high.bytes.len() >= low.bytes.len());
        assert!(decode_image(&low.bytes).is_ok());
    }

    #[test]
    fn invalid_pixels_rejected() {
        let bad = RgbaImage::new(2, 2, vec![0, 0, 0]);
        assert!(matches!(
            encode_image(&bad, ImageEncoding::Png, 90, 0).unwrap_err(),
            ImageError::InvalidPixels { .. }
        ));
        let zero = RgbaImage::new(0, 0, vec![]);
        assert!(matches!(
            encode_image(&zero, ImageEncoding::Png, 90, 0).unwrap_err(),
            ImageError::ZeroDimension(0, 0)
        ));
        let px = solid(1, 1, [0, 0, 0, 255]);
        let p = ImagePayload {
            pixels: px,
            original: None,
            has_alpha: false,
        };
        let e = encode_payload(&p, ImageEncoding::Auto, 90, 0).unwrap();
        assert_eq!(e.format, EncodedImageFormat::Jpeg);
    }

    #[test]
    fn encode_with_settings_rules() {
        let px = solid(10, 5, [255, 255, 255, 255]);
        let mut s = AppSettings::default();
        s.image_encoding = "png".into();
        s.max_image_dimension = 4;
        s.jpeg_quality = 50;
        let e = encode_payload_with_settings(&payload(px.clone()), &s).unwrap();
        assert_eq!(e.format, EncodedImageFormat::Png);
        assert_eq!(decode_dimensions(&e.bytes), (4, 2));
        s.image_encoding = "jpeg".into();
        let e = encode_payload_with_settings(&payload(px), &s).unwrap();
        assert_eq!(e.format, EncodedImageFormat::Jpeg);
        assert_eq!(decode_dimensions(&e.bytes), (4, 2));
    }

    #[test]
    fn decode_formats() {
        let px = solid(2, 3, [10, 20, 30, 255]);
        let rgba = to_image_buffer(&px).unwrap();
        let dynimg = image::DynamicImage::ImageRgba8(rgba);
        for (fmt, expected) in [
            (image::ImageFormat::Png, EncodedImageFormat::Png),
            (image::ImageFormat::Jpeg, EncodedImageFormat::Jpeg),
            (image::ImageFormat::Bmp, EncodedImageFormat::Bmp),
            (image::ImageFormat::Tiff, EncodedImageFormat::Tiff),
            (image::ImageFormat::Gif, EncodedImageFormat::Gif),
        ] {
            let mut buf = std::io::Cursor::new(Vec::new());
            dynimg.write_to(&mut buf, fmt).unwrap();
            let bytes = buf.into_inner();
            let p = decode_image(&bytes).unwrap();
            assert_eq!((p.pixels.width, p.pixels.height), (2, 3), "{fmt:?}");
            let orig = p.original.unwrap();
            assert_eq!(orig.format, expected, "{fmt:?}");
            assert_eq!(orig.bytes, bytes);
            if fmt == image::ImageFormat::Png {
                assert_eq!(p.pixels, px);
                assert!(!p.has_alpha);
            }
        }
        // 无效数据
        assert!(matches!(decode_image(b"").unwrap_err(), ImageError::Empty));
        assert!(decode_image(b"not an image").is_err());
        assert!(decode_image(&[1, 2, 3]).is_err());
    }

    #[test]
    fn file_name_generation() {
        let t = Local
            .with_ymd_and_hms(2026, 12, 30, 20, 42, 51)
            .single()
            .unwrap();
        assert_eq!(build_image_name_at("png", t), "截图_20261230_204251.png");
        assert_eq!(build_image_name_at(".JPG", t), "截图_20261230_204251.jpg");
        assert_eq!(
            build_image_name_at("..JPEG", t),
            "截图_20261230_204251.jpeg"
        );
        assert_eq!(build_image_name_at("", t), "截图_20261230_204251.png");
        assert_eq!(build_image_name_at("   ", t), "截图_20261230_204251.png");
        assert_eq!(build_image_name_at("p n/g", t), "截图_20261230_204251.png");
        assert_eq!(build_image_name_at("jpeg", t), "截图_20261230_204251.jpeg");
        let now_name = build_image_name("png");
        assert!(now_name.starts_with("截图_"));
        assert!(now_name.ends_with(".png"));
        assert_eq!(now_name.chars().filter(|c| *c == '_').count(), 2);
        assert_eq!(
            now_name.chars().count(),
            "截图_YYYYMMDD_HHMMSS.png".chars().count()
        );
    }

    #[test]
    fn sanitize_file_name_cases() {
        assert_eq!(sanitize_image_file_name("", "png"), "image.png");
        assert_eq!(sanitize_image_file_name("   ", "jpg"), "image.jpg");
        assert_eq!(sanitize_image_file_name("photo.png", "png"), "photo.png");
        assert_eq!(sanitize_image_file_name("photo", "png"), "photo.png");
        assert_eq!(sanitize_image_file_name("photo", ".WEBP"), "photo.webp");
        assert_eq!(sanitize_image_file_name("../evil.png", "png"), "evil.png");
        assert_eq!(
            sanitize_image_file_name("C:\\temp\\a:b?.png", "png"),
            "ab.png"
        );
        assert_eq!(sanitize_image_file_name("dir/", "png"), "image.png");
        assert_eq!(sanitize_image_file_name("foo.", "png"), "foo.png");
        assert_eq!(sanitize_image_file_name("foo. . ", "png"), "foo.png");
        assert_eq!(sanitize_image_file_name("..", "png"), "image.png");
        assert_eq!(sanitize_image_file_name(".", "png"), "image.png");
        assert_eq!(sanitize_image_file_name("CON", "png"), "_CON.png");
        assert_eq!(sanitize_image_file_name("con.txt", "png"), "_con.txt");
        assert_eq!(sanitize_image_file_name("COM1", "png"), "_COM1.png");
        assert_eq!(sanitize_image_file_name("NUL.tar.gz", "png"), "_NUL.tar.gz");
        assert_eq!(
            sanitize_image_file_name("CONSOLE.txt", "png"),
            "CONSOLE.txt"
        );
        assert_eq!(sanitize_image_file_name("evil.exe", "png"), "evil.exe"); // C# 保留原扩展名
        assert_eq!(
            sanitize_image_file_name("截图_20261230_204251.png", "png"),
            "截图_20261230_204251.png"
        );
        // 控制字符与 DEL 删除
        assert_eq!(
            sanitize_image_file_name("a\u{1}b\u{7f}c.png", "png"),
            "abc.png"
        );
        // 超长：保持扩展名，总长 ≤ 180
        let long = format!("{}.png", "a".repeat(300));
        let s = sanitize_image_file_name(&long, "png");
        assert_eq!(s.chars().count(), 180);
        assert!(s.ends_with(".png"));
        // 超长扩展名（>16 字符）：总长超过 180 时把扩展名替换为 .png，再截断 stem。
        // 若整体名字本来就 ≤180，扩展名保持原样（与 C# 只在 cleaned.Length > 180 分支内替换一致）。
        let short_long_ext = format!("name.{}", "x".repeat(40));
        assert!(sanitize_image_file_name(&short_long_ext, "png")
            .ends_with(&format!(".{}", "x".repeat(40))));
        let long_ext = format!("{}.{}", "a".repeat(200), "x".repeat(40));
        let s = sanitize_image_file_name(&long_ext, "png");
        assert!(s.ends_with(".png"));
        assert_eq!(s.chars().count(), 180);
        // 无扩展名 + 超长
        let long_noext = "名".repeat(250);
        let s = sanitize_image_file_name(&long_noext, "jpg");
        assert!(s.ends_with(".jpg"));
        assert_eq!(s.chars().count(), 180);
        // 清洗结果总是不含路径分隔符
        for n in ["../../x.png", "..\\..\\y.png", "a/b/c.png"] {
            let s = sanitize_image_file_name(n, "png");
            assert!(!s.contains('/') && !s.contains('\\'), "{n} -> {s}");
        }
    }

    #[test]
    fn sniff_cases() {
        let png = [0x89u8, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A, 0, 0];
        assert_eq!(sniff_image_extension(&png), "png");
        assert_eq!(sniff_image_extension(&png[..7]), "png"); // 不足 8 → 默认 png
        let jpg = [0xFFu8, 0xD8, 0xFF, 0xE0];
        assert_eq!(sniff_image_extension(&jpg), "jpg");
        let e = encode_image(&solid(1, 1, [1, 2, 3, 255]), ImageEncoding::Jpeg, 80, 0).unwrap();
        assert_eq!(sniff_image_extension(&e.bytes), "jpg");
        let e = encode_image(&solid(1, 1, [1, 2, 3, 0]), ImageEncoding::Auto, 80, 0).unwrap();
        assert_eq!(sniff_image_extension(&e.bytes), "png");
        assert_eq!(sniff_image_extension(b"garbage"), "png");
        assert_eq!(sniff_image_extension(&[]), "png");
        assert_eq!(sniff_image_extension(&[0xFF, 0xD8]), "png");
    }
}
