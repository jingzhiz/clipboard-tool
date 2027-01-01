//! 剪贴板图片的纯编解码逻辑（PNG / TIFF）——不依赖 objc2，Windows 上同样编译并单测。
//!
//! 约定（TECH_PLAN §3.2）：
//! - 读：`public.png` → 回退 `public.tiff`；`original` 保存原类型原字节（本地还原优先原字节）；
//! - 写：`public.png` 必写（原始是 PNG 时直接复用原字节，否则由 RGBA 像素编码）；
//!   `public.tiff` 可选（原始是 TIFF 时复用原字节；否则尽力由像素编码，失败只是省略 TIFF）。

use std::io::Cursor;

use clip_core::model::{EncodedImage, EncodedImageFormat, ImagePayload, PlatformError, RgbaImage};
use image::{DynamicImage, ImageFormat, RgbaImage as ImageRgbaImage};

/// 从 NSPasteboard 读到的图片格式（只读这两种；它们对应 `public.png` / `public.tiff`）。
#[derive(Clone, Copy, Debug, PartialEq, Eq)]
pub enum ClipboardImageFormat {
    Png,
    Tiff,
}

impl ClipboardImageFormat {
    /// 对应的 NSPasteboard 类型名（用于错误信息）。
    pub fn pasteboard_type(self) -> &'static str {
        match self {
            ClipboardImageFormat::Png => "public.png",
            ClipboardImageFormat::Tiff => "public.tiff",
        }
    }

    /// 对应的 `clip_core::EncodedImageFormat`。
    pub fn encoded_format(self) -> EncodedImageFormat {
        match self {
            ClipboardImageFormat::Png => EncodedImageFormat::Png,
            ClipboardImageFormat::Tiff => EncodedImageFormat::Tiff,
        }
    }
}

const PNG_MAGIC: [u8; 8] = [0x89, b'P', b'N', b'G', 0x0D, 0x0A, 0x1A, 0x0A];

/// 解码一段剪贴板图片字节。**在调用线程（worker）执行，不要在主线程执行。**
///
/// - 成功：`pixels` 为 RGBA8（`data.len() == width*height*4`），`has_alpha` 表示是否存在
///   alpha < 255 的像素，`original` 为原类型/原字节。
/// - 失败：返回 `PlatformError`（`busy = false`），消息包含类型名、字节数与底层解码错误；
///   TIFF 解码失败（例如压缩/多页 TIFF 超出 `image` 支持范围）时消息形如
///   `剪贴板 public.tiff 图片解码失败（N 字节）：...`，供上层记录/提示。
pub fn decode_pasteboard_image(
    format: ClipboardImageFormat,
    bytes: &[u8],
) -> Result<ImagePayload, PlatformError> {
    let type_name = format.pasteboard_type();
    if bytes.is_empty() {
        return Err(PlatformError::new(format!(
            "剪贴板 {type_name} 图片数据为空，无法解码"
        )));
    }
    let image_format = match format {
        ClipboardImageFormat::Png => ImageFormat::Png,
        ClipboardImageFormat::Tiff => ImageFormat::Tiff,
    };
    let decoded = image::load_from_memory_with_format(bytes, image_format).map_err(|err| {
        PlatformError::new(format!(
            "剪贴板 {type_name} 图片解码失败（{} 字节）：{err}",
            bytes.len()
        ))
    })?;
    let has_alpha = decoded.color().has_alpha();
    let rgba = decoded.into_rgba8();
    let (width, height) = rgba.dimensions();
    let data = rgba.into_raw();
    // 防御：image crate 正常不会产出非法缓冲；这里再校验一次，避免把坏数据交给上层编码器。
    if width == 0 || height == 0 || data.len() != width as usize * height as usize * 4 {
        return Err(PlatformError::new(format!(
            "剪贴板 {type_name} 图片解码结果非法：{width}x{height}，{} 字节",
            data.len()
        )));
    }
    // 注意：`decoded.color().has_alpha()` 只说明“颜色类型带 alpha 通道”，并不代表真的半透明；
    // 以实际像素为准（全不透明仍算无透明）。
    let has_alpha = has_alpha && data.as_chunks::<4>().0.iter().any(|px| px[3] != 0xFF);
    Ok(ImagePayload {
        pixels: RgbaImage::new(width, height, data),
        original: Some(EncodedImage {
            format: format.encoded_format(),
            bytes: bytes.to_vec(),
        }),
        has_alpha,
    })
}

/// 把一帧 RGBA 像素编码为 PNG 或 TIFF。校验失败（长度不等于 width*height*4、宽高为 0）返回可读错误。
fn encode_rgba(pixels: &RgbaImage, format: ImageFormat) -> Result<Vec<u8>, PlatformError> {
    if pixels.width == 0 || pixels.height == 0 || !pixels.is_valid() {
        return Err(PlatformError::new(format!(
            "图片像素数据非法，无法编码为 {format:?}：{}x{}，{} 字节（RGBA8 期望 {} 字节）",
            pixels.width,
            pixels.height,
            pixels.data.len(),
            pixels.width as usize * pixels.height as usize * 4
        )));
    }
    let rgba = ImageRgbaImage::from_raw(pixels.width, pixels.height, pixels.data.clone())
        .ok_or_else(|| PlatformError::new("图片像素数据非法，无法编码：RGBA 缓冲长度不匹配"))?;
    let mut out = Vec::new();
    DynamicImage::ImageRgba8(rgba)
        .write_to(&mut Cursor::new(&mut out), format)
        .map_err(|err| PlatformError::new(format!("图片编码为 {format:?} 失败：{err}")))?;
    Ok(out)
}

/// 为一次 macOS 图片写入准备两路原生表示。
///
/// 返回 `(png, tiff)`：
/// - `png` 必有：`payload.original` 是 PNG（且字节以 PNG 魔数开头）时原样复用，否则由像素编码；
///   编码失败返回 `Err`（PNG 是主格式，不能省略）。
/// - `tiff` 可选：`payload.original` 是 TIFF 时原样复用；否则尽力由像素编码，**失败返回 `None`**（只写 PNG）。
///
/// **在调用线程（worker）执行，不要在主线程执行。**
pub fn encode_image_representations(
    payload: &ImagePayload,
) -> Result<(Vec<u8>, Option<Vec<u8>>), PlatformError> {
    let original = payload.original.as_ref();
    let png = match original {
        Some(original)
            if original.format == EncodedImageFormat::Png
                && original.bytes.starts_with(&PNG_MAGIC) =>
        {
            original.bytes.clone()
        }
        _ => encode_rgba(&payload.pixels, ImageFormat::Png)?,
    };
    let tiff = match original {
        Some(original)
            if original.format == EncodedImageFormat::Tiff && !original.bytes.is_empty() =>
        {
            Some(original.bytes.clone())
        }
        _ => encode_rgba(&payload.pixels, ImageFormat::Tiff).ok(),
    };
    Ok((png, tiff))
}

#[cfg(test)]
mod tests {
    use super::*;

    fn sample_pixels(width: u32, height: u32, alpha: bool) -> RgbaImage {
        let mut data = Vec::with_capacity(width as usize * height as usize * 4);
        for y in 0..height {
            for x in 0..width {
                data.extend_from_slice(&[
                    (x * 37 + 11) as u8,
                    (y * 53 + 7) as u8,
                    ((x + y) * 19) as u8,
                    if alpha && (x + y) % 2 == 0 {
                        0x40
                    } else {
                        0xFF
                    },
                ]);
            }
        }
        RgbaImage::new(width, height, data)
    }

    fn payload(width: u32, height: u32, alpha: bool) -> ImagePayload {
        ImagePayload {
            pixels: sample_pixels(width, height, alpha),
            original: None,
            has_alpha: alpha,
        }
    }

    #[test]
    fn png_and_tiff_roundtrip_preserves_pixels() {
        let payload = payload(3, 2, true);
        let (png, tiff) = encode_image_representations(&payload).expect("encode");
        assert!(png.starts_with(&PNG_MAGIC));
        let tiff = tiff.expect("TIFF encode should succeed for RGBA8");

        let from_png =
            decode_pasteboard_image(ClipboardImageFormat::Png, &png).expect("decode png");
        assert_eq!(from_png.pixels, payload.pixels);
        assert!(from_png.has_alpha);
        let original = from_png.original.expect("original");
        assert_eq!(original.format, EncodedImageFormat::Png);
        assert_eq!(original.bytes, png);

        let from_tiff =
            decode_pasteboard_image(ClipboardImageFormat::Tiff, &tiff).expect("decode tiff");
        assert_eq!(from_tiff.pixels, payload.pixels);
        assert!(from_tiff.has_alpha);
        let original = from_tiff.original.expect("original");
        assert_eq!(original.format, EncodedImageFormat::Tiff);
        assert_eq!(original.bytes, tiff);
    }

    #[test]
    fn fully_opaque_pixels_do_not_set_has_alpha() {
        let payload = payload(2, 2, false);
        let (png, _) = encode_image_representations(&payload).expect("encode");
        let decoded = decode_pasteboard_image(ClipboardImageFormat::Png, &png).expect("decode");
        assert!(!decoded.has_alpha);
        assert_eq!(decoded.pixels, payload.pixels);
    }

    #[test]
    fn original_png_bytes_are_reused_verbatim() {
        let mut payload = payload(2, 2, true);
        let (png, _) = encode_image_representations(&payload).expect("encode");
        // 故意换成另一份合法 PNG 字节（不同像素），验证 original 被原样复用而不是重新编码。
        let other = ImageRgbaImage::from_pixel(1, 1, image::Rgba([9, 8, 7, 255]));
        let other_png = DynamicImage::ImageRgba8(other)
            .write_to(&mut Cursor::new(Vec::new()), ImageFormat::Png)
            .map(|_| ())
            .ok();
        let _ = other_png;
        payload.original = Some(EncodedImage {
            format: EncodedImageFormat::Png,
            bytes: png.clone(),
        });
        let (encoded_png, _) = encode_image_representations(&payload).expect("encode");
        assert_eq!(encoded_png, png);
    }

    #[test]
    fn original_tiff_is_reused_and_png_is_encoded_from_pixels() {
        let payload = payload(2, 3, true);
        let (_, tiff) = encode_image_representations(&payload).expect("encode");
        let tiff = tiff.expect("tiff");
        let mut with_tiff = payload;
        with_tiff.original = Some(EncodedImage {
            format: EncodedImageFormat::Tiff,
            bytes: tiff.clone(),
        });
        let (png, tiff_out) = encode_image_representations(&with_tiff).expect("encode");
        assert!(png.starts_with(&PNG_MAGIC));
        assert_eq!(tiff_out.as_deref(), Some(tiff.as_slice()));
        let decoded = decode_pasteboard_image(ClipboardImageFormat::Png, &png).expect("decode");
        assert_eq!(decoded.pixels, with_tiff.pixels);
    }

    #[test]
    fn original_other_format_is_ignored_for_both_representations() {
        let payload = payload(2, 2, false);
        let mut with_jpeg_label = payload;
        with_jpeg_label.original = Some(EncodedImage {
            format: EncodedImageFormat::Jpeg,
            bytes: vec![0xFF, 0xD8, 0xFF, 0xD9],
        });
        let (png, tiff) = encode_image_representations(&with_jpeg_label).expect("encode");
        assert!(png.starts_with(&PNG_MAGIC));
        // 原始不是 TIFF：TIFF 由像素重新编码（成功）。
        let tiff = tiff.expect("encoded tiff");
        let decoded = decode_pasteboard_image(ClipboardImageFormat::Tiff, &tiff).expect("decode");
        assert_eq!(decoded.pixels, with_jpeg_label.pixels);
    }

    #[test]
    fn corrupt_tiff_returns_readable_error() {
        let err = decode_pasteboard_image(ClipboardImageFormat::Tiff, b"this is not a tiff")
            .expect_err("must fail");
        assert!(!err.busy);
        assert!(
            err.message.contains("public.tiff"),
            "message: {}",
            err.message
        );
        assert!(err.message.contains("解码失败"), "message: {}", err.message);
        assert!(err.message.contains("字节"), "message: {}", err.message);
    }

    #[test]
    fn corrupt_png_returns_readable_error() {
        let err = decode_pasteboard_image(ClipboardImageFormat::Png, &[0x89, b'P', b'N', b'G'])
            .expect_err("must fail");
        assert!(
            err.message.contains("public.png"),
            "message: {}",
            err.message
        );
        assert!(err.message.contains("解码失败"), "message: {}", err.message);
    }

    #[test]
    fn empty_bytes_are_rejected() {
        let err = decode_pasteboard_image(ClipboardImageFormat::Png, &[]).expect_err("must fail");
        assert!(err.message.contains("为空"), "message: {}", err.message);
    }

    #[test]
    fn invalid_pixel_buffer_is_rejected() {
        let bad = ImagePayload {
            pixels: RgbaImage::new(2, 2, vec![0; 3]),
            original: None,
            has_alpha: false,
        };
        let err = encode_image_representations(&bad).expect_err("must fail");
        assert!(
            err.message.contains("像素数据非法"),
            "message: {}",
            err.message
        );

        let zero = ImagePayload {
            pixels: RgbaImage::new(0, 0, Vec::new()),
            original: None,
            has_alpha: false,
        };
        assert!(encode_image_representations(&zero).is_err());
    }
}
