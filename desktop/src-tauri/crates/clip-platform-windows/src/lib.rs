//! ClipPlatformWindows — 剪贴桥的 Windows 剪贴板平台层。
//!
//! 公共 API 只有 [`WindowsClipboard`]（实现 [`clip_core::model::ClipboardPlatform`]）：
//!
//! ```ignore
//! use clip_core::model::ClipboardPlatform;
//! use clip_platform_windows::WindowsClipboard;
//!
//! let clipboard = WindowsClipboard::new(|seq| {
//!     // 在专用剪贴板线程上被调用：只做投递（例如塞进自己的 channel），不要阻塞。
//!     let _ = seq;
//! })?;
//! let _ = clipboard.change_count()?;
//! let _ = clipboard.read(clip_core::model::ReadFlags::ALL)?;
//! // clipboard.write(write)?;
//! // clipboard.shutdown(); // 可重复；最后一个 clone 被 Drop 时也会自动关闭。
//! # Ok::<(), clip_core::model::PlatformError>(())
//! ```
//!
//! 实现要点（TECH_PLAN §3.1 / §4.1）：
//!
//! - [`WindowsClipboard::new`] 立即启动专用工作线程：注册窗口类、`CreateWindowExW` 建隐藏顶层窗口、
//!   `AddClipboardFormatListener`，然后跑 `GetMessageW` 消息循环；
//! - `WM_CLIPBOARDUPDATE` 时只调用 `GetClipboardSequenceNumber()` 并以该序列号调用 `on_change`
//!   （**从工作线程调用**）；我方写入同样会触发通知，过滤自有序列号由引擎/调用方负责；
//! - 所有 `read`/`write` 请求都投递给同一个工作线程串行执行（mpsc + 每请求 oneshot 回复），
//!   trait 方法同步阻塞等待结果——调用方保证不在 UI 主线程调用；也不要在 `on_change` 回调中调用
//!   `read`/`write`/`shutdown`（会被检测并返回错误/跳过自 join）；
//! - [`WindowsClipboard::shutdown`]：`RemoveClipboardFormatListener`、`PostMessage(WM_QUIT)`、join；
//!   可重复调用；类型 `Clone + Send + Sync + 'static`，克隆共享同一工作线程；
//! - 读：`files` → CF_HDROP（`DragQueryFileW` 路径列表，不递归，不解释 Preferred DropEffect，剪切按复制）；
//!   `image` → CF_DIBV5 → CF_DIB → 注册格式 `"PNG"`（HGLOBAL 或尽力读 IStream），解码成 `RgbaImage`；
//!   `rich_text` 在同一磁盘事务内枚举格式名（Rich Text Format / Embed Source / Object Descriptor /
//!   Link Source / Link Source Descriptor / Ole Private Data / XML Spreadsheet）判断；
//!   `text` → CF_UNICODETEXT（回退 CF_TEXT）；都没有 → `Ok(None)`。`OpenClipboard` 最多 3×50ms，
//!   失败返回 `busy` 的 [`clip_core::model::PlatformError`]；
//! - 写：`OpenClipboard` 最多 20×50ms → `EmptyClipboard` → 逐格式 `GlobalAlloc(GMEM_MOVEABLE)` +
//!   `GlobalLock` + `SetClipboardData`（成功后所有权归系统；失败释放）→ `WriteReceipt{ sequence, wrote_native }`；
//!   文件：CF_HDROP（DROPFILES + UTF-16LE 双 NUL，不写 DROPEFFECT_MOVE）；图片：有透明写 CF_DIBV5，
//!   无透明写 CF_DIB（32bpp BI_RGB，alpha=FF），有透明时另写注册格式 `"PNG"`（原始 PNG 直接复用，
//!   否则由像素编码），`add_file` 同时写 CF_HDROP；文本：CF_UNICODETEXT。不写 CF_BITMAP。
//!
//! `Envelope { text, native: Some(Text(_)) }` 的约定：CF_UNICODETEXT 只能存一份且必须是信封文本，
//! 因此此时不写 native 文本，`wrote_native = false`；`native: Some(Files|Image)` 时原生格式与信封
//! 文本并存，`wrote_native = true`；`native: None` 为纯文本，`wrote_native = false`。
//!
//! 纯逻辑（DIB 编解码、DROPFILES 构造/解析）在 `dib`、`dropfiles` 模块中，有独立单测，不碰真实剪贴板。
#![cfg(windows)]

mod dib;
mod dropfiles;
mod worker;

pub use worker::WindowsClipboard;
