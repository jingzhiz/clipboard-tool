//! macOS 剪贴板实现：所有 NSPasteboard 访问都在主线程闭包内完成（TECH_PLAN §3.2 / §4.1）。
//!
//! 线程模型：
//! - trait 方法（`change_count` / `read` / `write`）可在任意 **非主线程** 调用（actor / worker）；
//! - 每次调用把一个只做“拷贝 NSData/NSString、读写 NSPasteboard”的闭包交给构造时传入的
//!   `dispatch`（app 侧用 `AppHandle::run_on_main_thread`），然后通过 `sync_channel(1)` 等待结果；
//! - 图片解码（read）与 PNG/TIFF 编码（write）都在**调用线程**完成，主线程只接触 AppKit 对象；
//! - 主线程绝不等待 actor：本类型不持有任何锁，也不回调上层。
#![cfg(target_os = "macos")]

use std::path::{Path, PathBuf};
use std::sync::mpsc::{self, SyncSender};
use std::sync::Arc;

use clip_core::model::{
    ClipboardPlatform, ClipboardSnapshot, ClipboardWrite, PlatformError, ReadFlags, Seq,
    WriteReceipt,
};
use objc2::rc::{autoreleasepool, Retained};
use objc2::runtime::ProtocolObject;
use objc2::MainThreadMarker;
use objc2_app_kit::{
    NSPasteboard, NSPasteboardItem, NSPasteboardType, NSPasteboardTypeFileURL,
    NSPasteboardTypeHTML, NSPasteboardTypePNG, NSPasteboardTypeRTF, NSPasteboardTypeRTFD,
    NSPasteboardTypeString, NSPasteboardTypeTIFF, NSPasteboardWriting,
};
use objc2_foundation::{NSArray, NSData, NSString, NSURL};

use crate::image_io::{encode_image_representations, ClipboardImageFormat};
use crate::plan::{plan_write, WritePlan};
use crate::raw::{finish_snapshot, RawContent, RawSnapshot};

// 关于下面出现的 `unsafe { NSPasteboardType* }`：objc2-app-kit 0.3 把 AppKit 导出的
// `NSPasteboardType*` 常量声明为 `extern "C" static`，按 Rust 规则读取 extern static 需要
// unsafe 块。它们是 AppKit 在进程加载时即初始化、之后只读的常量 NSString 指针，访问总是安全；
// 这里的 unsafe 仅用于读取这些常量，不涉及其他不变量。

/// app 传入的主线程调度器类型：把闭包送到主线程执行并尽快返回（不等待闭包完成）。
/// Tauri 的 `AppHandle::run_on_main_thread` 的参数正是 `Box<dyn FnOnce() + Send + 'static>`。
type DispatchFn = dyn Fn(Box<dyn FnOnce() + Send + 'static>) + Send + Sync + 'static;

/// 剪贴桥的 macOS 剪贴板平台层（beta，尚未在 Mac 真机验证）。
///
/// 构造见 [`MacClipboard::new`]；实现了 [`clip_core::ClipboardPlatform`]。
/// 类型 `Clone + Send + Sync + 'static`，克隆共享同一个调度器。
#[derive(Clone)]
pub struct MacClipboard {
    inner: Arc<Inner>,
}

struct Inner {
    dispatch: Box<DispatchFn>,
}

impl MacClipboard {
    /// 用 app 的主线程调度器构造。
    ///
    /// `dispatch` 必须把闭包**异步排队到主线程**执行（不能直接在当前线程调用）；
    /// 标准用法：
    ///
    /// ```ignore
    /// use clip_platform_macos::MacClipboard;
    /// let handle = app_handle.clone();
    /// let clipboard = MacClipboard::new(move |job| {
    ///     // job: Box<dyn FnOnce() + Send + 'static>
    ///     let _ = handle.run_on_main_thread(job);
    /// });
    /// let clipboard: std::sync::Arc<dyn clip_core::ClipboardPlatform> = std::sync::Arc::new(clipboard);
    /// ```
    ///
    /// 若 `dispatch` 丢弃闭包（例如 Tauri 事件循环已退出、`run_on_main_thread` 返回 Err），
    /// 等待结果的方法会立刻返回 `PlatformError`，不会永远挂起。
    pub fn new<F>(dispatch: F) -> Self
    where
        F: Fn(Box<dyn FnOnce() + Send + 'static>) + Send + Sync + 'static,
    {
        Self {
            inner: Arc::new(Inner {
                dispatch: Box::new(dispatch),
            }),
        }
    }

    /// 把 `job` 送到主线程执行并同步等待其 `Result`。
    ///
    /// - **调用线程不能是主线程**：主线程阻塞等待只能在主线程运行的任务必然死锁，这里提前检测并
    ///   直接返回可读的 `PlatformError`（不排队、不阻塞）；
    /// - 任务在主线程 panic 或调度器丢弃任务时，通道发送端被丢弃，`recv()` 返回 `Err`，
    ///   转化为 `PlatformError`（不会挂死）；
    /// - 本函数不持有任何会被主线程任务或上层 actor 等待的锁。
    fn run_on_main<T, F>(&self, job: F) -> Result<T, PlatformError>
    where
        T: Send + 'static,
        F: FnOnce() -> Result<T, PlatformError> + Send + 'static,
    {
        if MainThreadMarker::new().is_some() {
            return Err(PlatformError::new(
                "MacClipboard 的 trait 方法是阻塞调用，会等待主线程执行 NSPasteboard 操作；不能在主线程调用（会死锁）。请在 actor/worker 线程调用，主线程上的命令请用 async + 把请求发给 actor",
            ));
        }
        let (tx, rx): (SyncSender<Result<T, PlatformError>>, _) = mpsc::sync_channel(1);
        let task: Box<dyn FnOnce() + Send + 'static> = Box::new(move || {
            // 显式 autorelease pool：Tauri 的事件循环回调里创建的 autoreleased 临时对象
            // 在闭包结束时即释放，不依赖外层 runloop 何时 drain。
            let result = autoreleasepool(|_pool| job());
            // 接收方此刻一定仍在 recv 上等待（它没有超时）；发送失败只可能发生在极端情况下，忽略。
            let _ = tx.send(result);
        });
        (self.inner.dispatch)(task);
        rx.recv().map_err(|_| {
            PlatformError::new(
                "调度到主线程的剪贴板任务已被丢弃（应用/事件循环可能已退出），未得到结果",
            )
        })?
    }
}

impl ClipboardPlatform for MacClipboard {
    /// 在任意（非主线程）调用；内部 dispatch 到主线程读 `NSPasteboard.changeCount`。
    fn change_count(&self) -> Result<Seq, PlatformError> {
        self.run_on_main(|| {
            require_main_thread()?;
            let pasteboard = NSPasteboard::generalPasteboard();
            Ok(seq_from_change_count(pasteboard.changeCount()))
        })
    }

    /// 读当前剪贴板（files → image → text，按 `flags` 启用并按此优先级取第一个非空项）。
    ///
    /// 主线程闭包只做 raw 拷贝（`NSData`/`NSString`/`NSURL` 转 owned Rust 数据）；图片解码在
    /// 调用线程完成。读前/读后各取一次 `changeCount`，不一致则重试，最多 3 次；仍不稳定返回
    /// `busy` 错误（本次读取放弃，等下次轮询）。
    fn read(&self, flags: ReadFlags) -> Result<Option<ClipboardSnapshot>, PlatformError> {
        if !flags.files && !flags.image && !flags.text {
            return Ok(None);
        }
        let raw = self.run_on_main(move || read_raw_on_main(flags))?;
        match raw {
            None => Ok(None),
            Some(raw) => finish_snapshot(raw).map(Some),
        }
    }

    /// 写剪贴板：每次事务都是“先在调用线程准备好所有字节 → 主线程闭包内建 `NSPasteboardItem` /
    /// `NSURL` → `clearContents()` → `writeObjects:` → 读取 `changeCount` 作为 receipt.sequence”。
    ///
    /// 编码/校验失败发生在 `clearContents()` 之前，不会清空用户当前剪贴板。
    fn write(&self, write: ClipboardWrite) -> Result<WriteReceipt, PlatformError> {
        let planned = plan_write(write);
        let wrote_native = planned.wrote_native;
        let sequence = match planned.plan {
            WritePlan::Text { text } => self.run_on_main(move || write_text_on_main(text))?,
            WritePlan::Files { paths, text } => {
                // 路径 → UTF-8 字符串在调用线程完成；非 UTF-8 路径直接报错，不清剪贴板。
                let paths: Vec<String> = paths
                    .iter()
                    .map(|path| path_to_utf8(path))
                    .collect::<Result<_, _>>()?;
                self.run_on_main(move || write_files_on_main(paths, text))?
            }
            WritePlan::Image {
                payload,
                add_file,
                text,
            } => {
                // 重活（PNG/TIFF 编码）在调用线程（worker）完成，主线程只做 NSData 拷贝和写入。
                let (png, tiff) = encode_image_representations(&payload)?;
                let add_file = match add_file.as_deref() {
                    Some(path) => Some(path_to_utf8(path)?),
                    None => None,
                };
                self.run_on_main(move || write_image_on_main(png, tiff, add_file, text))?
            }
        };
        Ok(WriteReceipt {
            sequence,
            wrote_native,
        })
    }
}

impl std::fmt::Debug for MacClipboard {
    fn fmt(&self, f: &mut std::fmt::Formatter<'_>) -> std::fmt::Result {
        f.debug_struct("MacClipboard").finish_non_exhaustive()
    }
}

// ---------------------------------------------------------------------------
// 主线程闭包内的辅助函数（只能由 dispatch 到主线程的闭包调用）
// ---------------------------------------------------------------------------

/// 防御性检查：确认当前确实在主线程（`dispatch` 实现错误时给出可读错误而不是未定义行为）。
fn require_main_thread() -> Result<(), PlatformError> {
    if MainThreadMarker::new().is_some() {
        Ok(())
    } else {
        Err(PlatformError::new(
            "NSPasteboard 只能在主线程访问：传给 MacClipboard::new 的 dispatch 没有把任务送到主线程执行",
        ))
    }
}

fn seq_from_change_count(count: isize) -> Seq {
    u64::try_from(count).unwrap_or(0)
}

/// 读并返回 `(原始内容, changeCount 是否稳定)`；连续最多 3 次读取直到前后 changeCount 一致。
fn read_raw_on_main(flags: ReadFlags) -> Result<Option<RawSnapshot>, PlatformError> {
    require_main_thread()?;
    let pasteboard = NSPasteboard::generalPasteboard();
    let mut last_sequence = seq_from_change_count(pasteboard.changeCount());
    for _attempt in 0..3 {
        let before = pasteboard.changeCount();
        let content = read_content_on_main(&pasteboard, flags);
        let after = pasteboard.changeCount();
        last_sequence = seq_from_change_count(after);
        if before == after {
            // rich_text 只在确有内容时再枚举一次格式名（代价很小，仅 NSString 比较）。
            let rich_text = content.is_some() && has_rich_text_type(&pasteboard);
            return Ok(content.map(|content| RawSnapshot {
                sequence: last_sequence,
                content,
                rich_text,
            }));
        }
    }
    Err(PlatformError::busy(format!(
        "剪贴板在读取期间持续变化（changeCount 在 3 次尝试中都不稳定，最后为 {last_sequence}），本次读取已放弃"
    )))
}

/// 按优先级取第一个可用的内容：`flags.files` 的文件 URL 列表 → `flags.image` 的 PNG/TIFF 原始字节
/// → `flags.text` 的字符串。任何一步拿不到内容就继续尝试下一优先级。
fn read_content_on_main(pasteboard: &NSPasteboard, flags: ReadFlags) -> Option<RawContent> {
    if flags.files {
        let paths = collect_file_paths(pasteboard);
        if !paths.is_empty() {
            return Some(RawContent::Files(paths));
        }
    }
    if flags.image {
        if let Some(data) = pasteboard.dataForType(unsafe { NSPasteboardTypePNG }) {
            let bytes = data.to_vec();
            // 空数据视为该类型不可用，继续回退 TIFF（避免把“声明了类型但没数据”当成损坏图片）。
            if !bytes.is_empty() {
                return Some(RawContent::Image {
                    format: ClipboardImageFormat::Png,
                    bytes,
                });
            }
        }
        if let Some(data) = pasteboard.dataForType(unsafe { NSPasteboardTypeTIFF }) {
            let bytes = data.to_vec();
            if !bytes.is_empty() {
                return Some(RawContent::Image {
                    format: ClipboardImageFormat::Tiff,
                    bytes,
                });
            }
        }
    }
    if flags.text {
        if let Some(text) = pasteboard.stringForType(unsafe { NSPasteboardTypeString }) {
            // NSString 的 Display 实现按 UTF-8 输出（非法编码替换为 U+FFFD），不会丢内容。
            return Some(RawContent::Text(text.to_string()));
        }
    }
    None
}

/// 剪贴板是否声明了富文本类型（`public.rtf` / `public.rtfd` / `public.html`）。
///
/// 对应 TECH_PLAN §3.3 的 macOS 等价类预扫描（Windows 侧是 RTF/Office 私有格式清单）；
/// 真实应用清单待 W4 在 Mac 上走查确认。
fn has_rich_text_type(pasteboard: &NSPasteboard) -> bool {
    let Some(types) = pasteboard.types() else {
        return false;
    };
    types.iter().any(|ty| {
        let ty: &NSString = &ty;
        // SAFETY: 读取 AppKit 只读常量（见文件顶部说明）。
        unsafe {
            ty == NSPasteboardTypeRTF || ty == NSPasteboardTypeRTFD || ty == NSPasteboardTypeHTML
        }
    })
}

/// 收集剪贴板里的文件 URL（忽略 http/https 等非文件 URL）。
///
/// 以 `pasteboardItems` 逐项取 `public.file-url` 的字符串（`stringForType:` → `NSURL`），
/// 只接受 `isFileURL == true` 的 URL，用 `NSURL.path` 取解码后的绝对路径（不手写百分号解码）。
/// 对个别不使用 item 的旧式写入，回退读顶层 `stringForType:NSPasteboardTypeFileURL`。
fn collect_file_paths(pasteboard: &NSPasteboard) -> Vec<PathBuf> {
    let mut paths: Vec<PathBuf> = Vec::new();
    if let Some(items) = pasteboard.pasteboardItems() {
        for item in items.iter() {
            // SAFETY: 读取 AppKit 只读常量（见文件顶部说明）。
            let file_url_type = unsafe { NSPasteboardTypeFileURL };
            let raw = match item.stringForType(file_url_type) {
                Some(text) => Some(text.to_string()),
                None => item
                    .dataForType(file_url_type)
                    .and_then(|data| String::from_utf8(data.to_vec()).ok()),
            };
            if let Some(raw) = raw {
                if let Some(path) = file_path_from_url_string(&raw) {
                    paths.push(path);
                }
            }
        }
    }
    if paths.is_empty() {
        // SAFETY: 读取 AppKit 只读常量（见文件顶部说明）。
        if let Some(text) = pasteboard.stringForType(unsafe { NSPasteboardTypeFileURL }) {
            if let Some(path) = file_path_from_url_string(&text.to_string()) {
                paths.push(path);
            }
        }
    }
    paths
}

/// 把 `public.file-url` 的字符串表示解析成绝对路径；非 `file:` URL 返回 `None`。
fn file_path_from_url_string(raw: &str) -> Option<PathBuf> {
    // file-url 是 C 字符串语义的 UTF-8；个别应用会带结尾 NUL，去掉首尾 NUL 再解析。
    let raw = raw.trim_matches('\0');
    if raw.is_empty() {
        return None;
    }
    let url_string = NSString::from_str(raw);
    let url = NSURL::URLWithString(&url_string)?;
    if !url.isFileURL() {
        return None;
    }
    let path = url.path()?;
    let path = path.to_string();
    if path.is_empty() {
        return None;
    }
    Some(PathBuf::from(path))
}

fn path_to_utf8(path: &Path) -> Result<String, PlatformError> {
    path.to_str().map(str::to_owned).ok_or_else(|| {
        PlatformError::new(format!(
            "路径不是有效的 UTF-8，无法转换为 NSURL：{}",
            path.display()
        ))
    })
}

/// 由绝对路径构造 `NSURL`（`fileURLWithPath:`，不检查文件是否存在、不改写路径）。
fn file_url_from_utf8(path: &str) -> Retained<NSURL> {
    let ns_path = NSString::from_str(path);
    NSURL::fileURLWithPath(&ns_path)
}

/// `clearContents` → `writeObjects:` 的唯一提交点；`objects` 顺序即 pasteboard items 顺序。
///
/// 注意：调用前所有 `NSPasteboardItem` / `NSURL` 必须已构建完毕（构建失败不清剪贴板）。
fn commit_writing(
    pasteboard: &NSPasteboard,
    objects: &[Retained<ProtocolObject<dyn NSPasteboardWriting>>],
) -> Result<(), PlatformError> {
    if objects.is_empty() {
        return Err(PlatformError::new("没有可写入剪贴板的内容项"));
    }
    let array = NSArray::from_retained_slice(objects);
    pasteboard.clearContents();
    if !pasteboard.writeObjects(&array) {
        return Err(PlatformError::new(
            "NSPasteboard writeObjects: 返回 false（剪贴板写入被系统拒绝）",
        ));
    }
    Ok(())
}

/// 写纯文本（信封无 native / 文本原生内容还原）。只写 `NSPasteboardTypeString`，不附带其他类型。
fn write_text_on_main(text: String) -> Result<Seq, PlatformError> {
    require_main_thread()?;
    let pasteboard = NSPasteboard::generalPasteboard();
    let item = NSPasteboardItem::new();
    let ns_text = NSString::from_str(&text);
    // SAFETY: 读取 AppKit 只读常量（见文件顶部说明）。
    if !item.setString_forType(&ns_text, unsafe { NSPasteboardTypeString }) {
        return Err(PlatformError::new(
            "NSPasteboardItem 写入 NSPasteboardTypeString 失败",
        ));
    }
    let objects = vec![ProtocolObject::from_retained(item)];
    commit_writing(&pasteboard, &objects)?;
    Ok(seq_from_change_count(pasteboard.changeCount()))
}

/// 写文件 URL 列表（`writeObjects:@[NSURL...]`）；有信封文本时在其后追加一个纯文本 item。
fn write_files_on_main(paths: Vec<String>, text: Option<String>) -> Result<Seq, PlatformError> {
    require_main_thread()?;
    let pasteboard = NSPasteboard::generalPasteboard();
    let mut objects: Vec<Retained<ProtocolObject<dyn NSPasteboardWriting>>> =
        Vec::with_capacity(paths.len() + usize::from(text.is_some()));
    for path in &paths {
        let url = file_url_from_utf8(path);
        objects.push(ProtocolObject::from_retained(url));
    }
    if let Some(text) = text {
        let item = NSPasteboardItem::new();
        let ns_text = NSString::from_str(&text);
        // SAFETY: 读取 AppKit 只读常量（见文件顶部说明）。
        if !item.setString_forType(&ns_text, unsafe { NSPasteboardTypeString }) {
            return Err(PlatformError::new(
                "NSPasteboardItem 写入信封文本（NSPasteboardTypeString）失败",
            ));
        }
        objects.push(ProtocolObject::from_retained(item));
    }
    commit_writing(&pasteboard, &objects)?;
    Ok(seq_from_change_count(pasteboard.changeCount()))
}

/// 写图片：一个 `NSPasteboardItem` 携带 `public.png`（必写）与可选 `public.tiff`；
/// 有信封文本时同一 item 再写 `NSPasteboardTypeString`；`add_file` 非空时再加一个文件 URL item。
fn write_image_on_main(
    png: Vec<u8>,
    tiff: Option<Vec<u8>>,
    add_file: Option<String>,
    text: Option<String>,
) -> Result<Seq, PlatformError> {
    require_main_thread()?;
    let pasteboard = NSPasteboard::generalPasteboard();
    let item = NSPasteboardItem::new();
    let png_data = NSData::with_bytes(&png);
    // SAFETY: 读取 AppKit 只读常量（见文件顶部说明）。
    if !item.setData_forType(&png_data, unsafe { NSPasteboardTypePNG }) {
        return Err(PlatformError::new("NSPasteboardItem 写入 public.png 失败"));
    }
    if let Some(tiff) = tiff {
        let tiff_data = NSData::with_bytes(&tiff);
        // 可选 TIFF：写入失败不致命（PNG 已成功），只省略该表示。
        // SAFETY: 读取 AppKit 只读常量（见文件顶部说明）。
        let _ = item.setData_forType(&tiff_data, unsafe { NSPasteboardTypeTIFF });
    }
    if let Some(text) = text {
        let ns_text = NSString::from_str(&text);
        // SAFETY: 读取 AppKit 只读常量（见文件顶部说明）。
        if !item.setString_forType(&ns_text, unsafe { NSPasteboardTypeString }) {
            return Err(PlatformError::new(
                "NSPasteboardItem 写入信封文本（NSPasteboardTypeString）失败",
            ));
        }
    }
    let mut objects: Vec<Retained<ProtocolObject<dyn NSPasteboardWriting>>> = Vec::new();
    objects.push(ProtocolObject::from_retained(item));
    if let Some(file) = add_file {
        let url = file_url_from_utf8(&file);
        objects.push(ProtocolObject::from_retained(url));
    }
    commit_writing(&pasteboard, &objects)?;
    Ok(seq_from_change_count(pasteboard.changeCount()))
}

// `NSPasteboardType` 只在类型签名里被引用；显式使用一次避免“未使用导入”的误解。
#[allow(dead_code)]
fn _pasteboard_type_name(ty: &NSPasteboardType) -> String {
    ty.to_string()
}
