//! 写入计划：把 [`ClipboardWrite`] 归一成“要写哪些表示”的纯数据描述。
//!
//! 不接触 AppKit / NSPasteboard，可在任意平台单测；macOS 的 `clipboard.rs` 负责把
//! `WritePlan` 翻译成 `clearContents` + `writeObjects` 调用。

use std::path::PathBuf;

use clip_core::model::{ClipboardWrite, ImagePayload, NativeClipboard};

/// 一次写入要落到剪贴板的内容。
#[derive(Debug)]
pub enum WritePlan {
    /// 只写字符串（`NSPasteboardTypeString`）。
    Text { text: String },
    /// `writeObjects` 一组文件 `NSURL`（顺序即顶层文件顺序）；`text` 非空时追加一个纯文本项作为信封。
    Files {
        paths: Vec<PathBuf>,
        text: Option<String>,
    },
    /// 一个图片项（`public.png` 必有，`public.tiff` 可选；有信封文本时同一项再加
    /// `NSPasteboardTypeString`）+ `add_file` 时追加一个文件 URL 项。
    Image {
        payload: ImagePayload,
        add_file: Option<PathBuf>,
        text: Option<String>,
    },
}

/// [`plan_write`] 的结果。
#[derive(Debug)]
pub struct PlannedWrite {
    pub plan: WritePlan,
    pub wrote_native: bool,
}

/// 把 `ClipboardWrite` 归一成写入计划。
///
/// `wrote_native` 语义与 `clip-platform-windows`（`worker.rs::plan_write`）保持一致：
/// - `Native(_)` → `true`（含 `Native(Text)`）；
/// - `Envelope { native: Some(Files | Image) }` → `true`（原生格式与信封文本并存）；
/// - `Envelope { native: None }` → `false`；
/// - `Envelope { text, native: Some(Text(_)) }` → `false`：字符串类型只能存一份且必须是信封文本，
///   native 文本被信封文本覆盖，实际没有写入原生内容（与之相同，Windows 上也是 `false`）。
pub fn plan_write(write: ClipboardWrite) -> PlannedWrite {
    match write {
        ClipboardWrite::Envelope { text, native } => match native {
            None => PlannedWrite {
                plan: WritePlan::Text { text },
                wrote_native: false,
            },
            Some(NativeClipboard::Files { paths }) => PlannedWrite {
                plan: WritePlan::Files {
                    paths,
                    text: Some(text),
                },
                wrote_native: true,
            },
            Some(NativeClipboard::Image { payload, add_file }) => PlannedWrite {
                plan: WritePlan::Image {
                    payload,
                    add_file,
                    text: Some(text),
                },
                wrote_native: true,
            },
            Some(NativeClipboard::Text(_native_text)) => PlannedWrite {
                plan: WritePlan::Text { text },
                wrote_native: false,
            },
        },
        ClipboardWrite::Native(native) => {
            let (plan, wrote_native) = match native {
                NativeClipboard::Files { paths } => (WritePlan::Files { paths, text: None }, true),
                NativeClipboard::Image { payload, add_file } => (
                    WritePlan::Image {
                        payload,
                        add_file,
                        text: None,
                    },
                    true,
                ),
                NativeClipboard::Text(text) => (WritePlan::Text { text }, true),
            };
            PlannedWrite { plan, wrote_native }
        }
    }
}

#[cfg(test)]
mod tests {
    use super::*;
    use clip_core::model::{ImagePayload, RgbaImage};

    fn image() -> ImagePayload {
        ImagePayload {
            pixels: RgbaImage::new(1, 1, vec![1, 2, 3, 4]),
            original: None,
            has_alpha: true,
        }
    }

    #[test]
    fn envelope_without_native_writes_only_text() {
        let planned = plan_write(ClipboardWrite::Envelope {
            text: "@@XCB1|...".into(),
            native: None,
        });
        assert!(!planned.wrote_native);
        match planned.plan {
            WritePlan::Text { text } => assert_eq!(text, "@@XCB1|..."),
            other => panic!("unexpected plan: {other:?}"),
        }
    }

    #[test]
    fn envelope_with_native_files_keeps_native_and_envelope_text() {
        let paths = vec![PathBuf::from("/a/一.txt"), PathBuf::from("/a/b")];
        let planned = plan_write(ClipboardWrite::Envelope {
            text: "envelope".into(),
            native: Some(NativeClipboard::Files {
                paths: paths.clone(),
            }),
        });
        assert!(planned.wrote_native);
        match planned.plan {
            WritePlan::Files { paths: p, text } => {
                assert_eq!(p, paths);
                assert_eq!(text.as_deref(), Some("envelope"));
            }
            other => panic!("unexpected plan: {other:?}"),
        }
    }

    #[test]
    fn envelope_with_native_image_keeps_add_file_and_envelope_text() {
        let planned = plan_write(ClipboardWrite::Envelope {
            text: "envelope".into(),
            native: Some(NativeClipboard::Image {
                payload: image(),
                add_file: Some(PathBuf::from("/tmp/截图.png")),
            }),
        });
        assert!(planned.wrote_native);
        match planned.plan {
            WritePlan::Image {
                payload,
                add_file,
                text,
            } => {
                assert_eq!(payload.pixels.data, vec![1, 2, 3, 4]);
                assert_eq!(add_file, Some(PathBuf::from("/tmp/截图.png")));
                assert_eq!(text.as_deref(), Some("envelope"));
            }
            other => panic!("unexpected plan: {other:?}"),
        }
    }

    #[test]
    fn envelope_text_overrides_native_text_and_is_not_counted_as_native() {
        let planned = plan_write(ClipboardWrite::Envelope {
            text: "envelope wins".into(),
            native: Some(NativeClipboard::Text("original text".into())),
        });
        assert!(!planned.wrote_native);
        match planned.plan {
            WritePlan::Text { text } => assert_eq!(text, "envelope wins"),
            other => panic!("unexpected plan: {other:?}"),
        }
    }

    #[test]
    fn native_text_counts_as_native() {
        let planned = plan_write(ClipboardWrite::Native(NativeClipboard::Text(
            "hello".into(),
        )));
        assert!(planned.wrote_native);
        match planned.plan {
            WritePlan::Text { text } => assert_eq!(text, "hello"),
            other => panic!("unexpected plan: {other:?}"),
        }
    }

    #[test]
    fn native_files_and_native_image_have_no_text() {
        let files = plan_write(ClipboardWrite::Native(NativeClipboard::Files {
            paths: vec![PathBuf::from("/x")],
        }));
        assert!(files.wrote_native);
        match files.plan {
            WritePlan::Files { paths, text } => {
                assert_eq!(paths, vec![PathBuf::from("/x")]);
                assert_eq!(text, None);
            }
            other => panic!("unexpected plan: {other:?}"),
        }

        let img = plan_write(ClipboardWrite::Native(NativeClipboard::Image {
            payload: image(),
            add_file: None,
        }));
        assert!(img.wrote_native);
        match img.plan {
            WritePlan::Image {
                payload,
                add_file,
                text,
            } => {
                assert_eq!(payload.pixels.data, vec![1, 2, 3, 4]);
                assert_eq!(add_file, None);
                assert_eq!(text, None);
            }
            other => panic!("unexpected plan: {other:?}"),
        }
    }
}
