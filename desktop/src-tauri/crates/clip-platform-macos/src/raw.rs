//! 主线程闭包读出的“原始剪贴板内容”（图片尚未解码）与 `ClipboardSnapshot` 之间的纯转换。

use std::path::PathBuf;

use clip_core::model::{ClipboardContent, ClipboardSnapshot, PlatformError};

use crate::image_io::{decode_pasteboard_image, ClipboardImageFormat};

/// 主线程闭包从 NSPasteboard 拷出的 owned 原始内容（不跨线程引用任何 Objective-C 对象）。
#[derive(Debug)]
pub enum RawContent {
    Files(Vec<PathBuf>),
    Image {
        format: ClipboardImageFormat,
        bytes: Vec<u8>,
    },
    Text(String),
}

/// 一次读取的原始结果：`sequence` 为读取时（读取前后一致的）`changeCount`。
#[derive(Debug)]
pub struct RawSnapshot {
    pub sequence: u64,
    pub content: RawContent,
    pub rich_text: bool,
}

/// 在**调用线程**（worker，不是主线程）上把原始快照解码成最终快照。
///
/// 图片解码失败返回可读的 `PlatformError`（不会悄悄回退到文本）。
pub fn finish_snapshot(raw: RawSnapshot) -> Result<ClipboardSnapshot, PlatformError> {
    let RawSnapshot {
        sequence,
        content,
        rich_text,
    } = raw;
    let content = match content {
        RawContent::Files(paths) => ClipboardContent::FileList(paths),
        RawContent::Text(text) => ClipboardContent::Text(text),
        RawContent::Image { format, bytes } => {
            ClipboardContent::Image(decode_pasteboard_image(format, &bytes)?)
        }
    };
    Ok(ClipboardSnapshot {
        sequence,
        content,
        rich_text,
    })
}

#[cfg(test)]
mod tests {
    use super::*;
    use clip_core::model::EncodedImageFormat;

    #[test]
    fn files_pass_through_with_sequence_and_rich_flag() {
        let raw = RawSnapshot {
            sequence: 42,
            content: RawContent::Files(vec![PathBuf::from("/Users/a/桌面/报告.pdf")]),
            rich_text: true,
        };
        let snap = finish_snapshot(raw).expect("snapshot");
        assert_eq!(snap.sequence, 42);
        assert!(snap.rich_text);
        match snap.content {
            ClipboardContent::FileList(paths) => {
                assert_eq!(paths, vec![PathBuf::from("/Users/a/桌面/报告.pdf")]);
            }
            other => panic!("unexpected content: {other:?}"),
        }
    }

    #[test]
    fn text_passes_through() {
        let raw = RawSnapshot {
            sequence: 7,
            content: RawContent::Text("你好\nworld".to_string()),
            rich_text: false,
        };
        let snap = finish_snapshot(raw).expect("snapshot");
        assert_eq!(snap.sequence, 7);
        match snap.content {
            ClipboardContent::Text(text) => assert_eq!(text, "你好\nworld"),
            other => panic!("unexpected content: {other:?}"),
        }
    }

    #[test]
    fn image_is_decoded_with_original_format() {
        let pixels = clip_core::model::RgbaImage::new(1, 1, vec![10, 20, 30, 255]);
        let payload = clip_core::model::ImagePayload {
            pixels,
            original: None,
            has_alpha: false,
        };
        let (png, _) = crate::image_io::encode_image_representations(&payload).expect("encode");
        let raw = RawSnapshot {
            sequence: 99,
            content: RawContent::Image {
                format: ClipboardImageFormat::Png,
                bytes: png,
            },
            rich_text: false,
        };
        let snap = finish_snapshot(raw).expect("snapshot");
        match snap.content {
            ClipboardContent::Image(image) => {
                assert_eq!(image.pixels.data, vec![10, 20, 30, 255]);
                let original = image.original.expect("original");
                assert_eq!(original.format, EncodedImageFormat::Png);
            }
            other => panic!("unexpected content: {other:?}"),
        }
    }

    #[test]
    fn image_decode_failure_is_reported_not_swallowed() {
        let raw = RawSnapshot {
            sequence: 5,
            content: RawContent::Image {
                format: ClipboardImageFormat::Tiff,
                bytes: b"garbage".to_vec(),
            },
            rich_text: false,
        };
        let err = finish_snapshot(raw).expect_err("must fail");
        assert!(
            err.message.contains("public.tiff"),
            "message: {}",
            err.message
        );
    }
}
