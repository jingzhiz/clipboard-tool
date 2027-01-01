//! # clip-platform-macos — 剪贴桥的 macOS 平台层（**beta，尚未在 Mac 真机验证**）
//!
//! 本 crate 实现 [`clip_core::ClipboardPlatform`] 的 macOS 版本（`NSPasteboard`），
//! 并提供 `UNUserNotificationCenter` 的薄封装。设计依据：`docs/tauri/TECH_PLAN.md` §3.2 / §2.3–2.4 / §4.1。
//!
//! > **验证状态**：开发机是 Windows，无 Mac 真机/模拟器。本 crate 只做到
//! > `cargo check --target aarch64-apple-darwin` 与 Windows 空壳编译/纯逻辑单测通过；
//! > 所有涉及 AppKit / UserNotifications 的**运行时行为一律标 beta**，需 W4 在真 Mac 上验收
//! > （详见 `MACOS_BETA_NOTES.md`）。
//!
//! ## 平台条件编译
//!
//! - 真正调用 objc2 / NSPasteboard 的模块（`clipboard`、`notify`）只在 `target_os = "macos"` 下编译，
//!   相关依赖只放在 `[target.'cfg(target_os = "macos")'.dependencies]`；
//! - Windows（及 Linux）上本 crate 是“空壳”：只编译不依赖 objc2 的纯逻辑模块
//!   （`image_io` PNG/TIFF 编解码、`plan` 写入计划、`raw` 快照转换、`text` 通知文案截断），
//!   它们同时被单测覆盖。**Windows 上不存在 `MacClipboard` 类型**（本 crate 也不被 Windows 目标依赖）。
//!
//! ## 公共 API（macOS）
//!
//! - [`MacClipboard`]：实现 `ClipboardPlatform`，`Clone + Send + Sync + 'static`。
//!   - 构造：`MacClipboard::new(dispatch)`，其中
//!     `dispatch: Fn(Box<dyn FnOnce() + Send + 'static>) + Send + Sync + 'static`。
//!     app 侧传入 `AppHandle::run_on_main_thread` 的包装：
//!
//!     ```ignore
//!     use clip_platform_macos::MacClipboard;
//!     use std::sync::Arc;
//!
//!     let handle = app_handle.clone();
//!     let clipboard: Arc<dyn clip_core::ClipboardPlatform> = Arc::new(MacClipboard::new(move |job| {
//!         // job 的类型就是 run_on_main_thread 的参数类型；Err（事件循环已退出）时 job 被 drop，
//!         // 等待中的 trait 调用会立刻收到 PlatformError。
//!         let _ = handle.run_on_main_thread(job);
//!     }));
//!     ```
//!
//!   - **不自己起轮询线程**：macOS 没有剪贴板变更通知，由 app 的 actor 每约 300ms 调用一次
//!     `change_count()`（TECH_PLAN §2.3 / §3.2）；本 crate 只提供 `change_count/read/write`。
//!   - **调用线程约定**：`change_count()` / `read()` / `write()` 是同步阻塞方法，内部把
//!     NSPasteboard 操作派发到主线程并等待结果；**只能在 actor / worker 等非主线程调用**。
//!     如果从主线程直接调用，会立刻返回可读的 `PlatformError`（不排队、不阻塞、不死锁）。
//!     Tauri 命令/托盘回调请只向 actor 发消息（async + oneshot），不要在主线程等 actor。
//!   - **重活位置**：主线程闭包只做 NSPasteboard 访问与 raw bytes/string 拷贝；
//!     图片解码（`read`）与 PNG/TIFF 编码（`write`）在调用线程（worker）完成。
//!   - **关闭**：没有 `shutdown`；直接 drop 最后一个 `Arc<MacClipboard>` 即可（可 `Clone`）。
//!     已排队但未执行的主线程闭包若被丢弃，等待方会立刻收到错误而不是挂死。
//!   - **读**：优先级 `flags.files`（`public.file-url`，只接受 `isFileURL`，取 `NSURL.path`，
//!     支持多文件/文件夹/Unicode，不递归）→ `flags.image`（`public.png`，回退 `public.tiff`；原类型
//!     原字节存 `original`）→ `flags.text`（`NSPasteboardTypeString`）。无内容/空 flags → `Ok(None)`。
//!     `rich_text` 在剪贴板声明 `public.rtf` / `public.rtfd` / `public.html` 时为 true。
//!     读前/读后 `changeCount` 不一致会重试，3 次仍不稳定返回 `busy` 的 `PlatformError`。
//!     图片解码失败返回可读错误（不会回退到文本）。
//!   - **写**：每次 `clearContents()` 后 `writeObjects:`（见 `plan` 模块）：
//!     - `Envelope{text, native:None}` / `Native(Text)` / `Envelope{…, Some(Text)}`（信封文本覆盖 native）
//!       → 一个只带 `NSPasteboardTypeString` 的 item；
//!     - Files → 每个路径一个 `NSURL(fileURLWithPath:)`；信封带 native 时再追加一个纯文本 item；
//!     - Image → 一个 item 写 `public.png`（原始 PNG 直接复用，否则用 RGBA 像素编码）与可选
//!       `public.tiff`（原 TIFF 直接复用，否则尽量编码、失败省略）；`add_file` 另加一个文件 URL item；
//!       信封带 native 时同一图片 item 再带 `NSPasteboardTypeString`；
//!     - `receipt.sequence` = 写完后主线程读到的 `changeCount`；`wrote_native` 语义与 Windows 平台层一致
//!       （`Envelope{Some(Text)}` 为 false，其余 `Some(Files|Image)`/`Native(_)` 为 true）。
//! - [`notify`] 模块：`authorization_status`（不弹窗）/ `request_authorization`（alert+sound）/
//!   `send_notification`（标题“剪贴桥”，正文按 240 字符截断，1s 触发）/ `open_notification_settings`。
//!   全部为回调式（UN 的 completion handler 在系统队列执行，不保证主线程）。**beta**。
//!
//! 错误约定：所有可预期失败返回 `PlatformError`（不 panic、不 unwrap 系统调用）；`busy = true` 只用于
//! “剪贴板在读取期间持续变化”。
//!
//! 不在本 crate：开机自启（交给 `tauri-plugin-autostart` 的 LaunchAgent 实现）、Accessibility、
//! 剪贴板轮询定时器、UI/窗口逻辑。

pub mod image_io;
pub mod plan;
pub mod raw;
pub mod text;

#[cfg(target_os = "macos")]
pub mod clipboard;
#[cfg(target_os = "macos")]
pub mod notify;

#[cfg(target_os = "macos")]
pub use clipboard::MacClipboard;
