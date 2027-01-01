//! Windows 剪贴板平台实现：专用工作线程 + 隐藏顶层窗口 + 消息循环。
//!
//! 线程模型（TECH_PLAN §3.1 / §4.1）：
//! - 构造 `WindowsClipboard` 时创建一个名为 `clip-platform-windows` 的专用线程；
//! - 线程内注册窗口类、`CreateWindowExW` 建隐藏顶层窗口（`WS_EX_TOOLWINDOW`，不用 `HWND_MESSAGE`）、
//!   `AddClipboardFormatListener`、然后跑 `GetMessageW` 循环；
//! - `WM_CLIPBOARDUPDATE` → 只调用 `GetClipboardSequenceNumber()` 并 `on_change(seq)`（在本线程调用）；
//! - 所有 `read`/`write` 请求经 mpsc 发给该线程，由 `WM_APP_REQUEST` 唤醒并**串行**执行；
//!   调用线程阻塞等待每个请求的 oneshot 回复（调用方保证不在 UI 主线程调用）；
//! - `shutdown`/Drop：丢弃请求发送端、`RemoveClipboardFormatListener`、`PostMessage(WM_QUIT)`、join；
//!   可重复调用。工作线程退出前会把队列里未处理的请求回成错误，等待方不会永久阻塞。

use std::cell::{Cell, RefCell};
use std::ffi::{c_void, OsString};
use std::io;
use std::mem::size_of;
use std::os::windows::ffi::OsStringExt;
use std::path::{Path, PathBuf};
use std::ptr;
use std::sync::atomic::{AtomicBool, AtomicIsize, AtomicU64, Ordering};
use std::sync::mpsc::{self, Receiver, Sender, TryRecvError};
use std::sync::{Arc, Mutex};
use std::thread::{self, JoinHandle};
use std::time::Duration;

use clip_core::model::{
    ClipboardContent, ClipboardPlatform, ClipboardSnapshot, ClipboardWrite, EncodedImage,
    EncodedImageFormat, ImagePayload, NativeClipboard, PlatformError, ReadFlags, RgbaImage, Seq,
    WriteReceipt,
};
use image::{codecs::png::PngEncoder, ExtendedColorType, ImageEncoder};
use windows_sys::Win32::Foundation::{
    GetLastError, GlobalFree, SetLastError, ERROR_CLASS_ALREADY_EXISTS, HANDLE, HGLOBAL, HWND,
    LPARAM, LRESULT, WPARAM,
};
use windows_sys::Win32::Globalization::MultiByteToWideChar;
use windows_sys::Win32::System::Com::{CoInitializeEx, CoUninitialize, COINIT_APARTMENTTHREADED};
use windows_sys::Win32::System::DataExchange::{
    AddClipboardFormatListener, CloseClipboard, EmptyClipboard, EnumClipboardFormats,
    GetClipboardData, GetClipboardFormatNameW, GetClipboardOwner, GetClipboardSequenceNumber,
    IsClipboardFormatAvailable, OpenClipboard, RegisterClipboardFormatW,
    RemoveClipboardFormatListener, SetClipboardData,
};
use windows_sys::Win32::System::LibraryLoader::GetModuleHandleW;
use windows_sys::Win32::System::Memory::{
    GlobalAlloc, GlobalLock, GlobalSize, GlobalUnlock, VirtualQuery, GMEM_MOVEABLE,
    MEMORY_BASIC_INFORMATION, MEM_COMMIT, PAGE_EXECUTE_READ, PAGE_EXECUTE_READWRITE,
    PAGE_EXECUTE_WRITECOPY, PAGE_GUARD, PAGE_NOACCESS, PAGE_READONLY, PAGE_READWRITE,
    PAGE_WRITECOPY,
};
use windows_sys::Win32::UI::Shell::{DragQueryFileW, HDROP};
use windows_sys::Win32::UI::WindowsAndMessaging::{
    CreateWindowExW, DefWindowProcW, DestroyWindow, DispatchMessageW, GetMessageW, PostMessageW,
    RegisterClassExW, TranslateMessage, MSG, WM_APP, WM_CLIPBOARDUPDATE, WM_DESTROYCLIPBOARD,
    WM_QUIT, WM_RENDERALLFORMATS, WM_RENDERFORMAT, WNDCLASSEXW, WS_EX_TOOLWINDOW, WS_OVERLAPPED,
};

// ---------------------------------------------------------------------------
// 常量
// ---------------------------------------------------------------------------

// windows-sys 0.101 的标准剪贴板格式常量是 u16；剪贴板 API 的格式参数是 u32，这里统一转成 u32。
const CF_TEXT: u32 = windows_sys::Win32::System::Ole::CF_TEXT as u32;
const CF_UNICODETEXT: u32 = windows_sys::Win32::System::Ole::CF_UNICODETEXT as u32;
const CF_DIB: u32 = windows_sys::Win32::System::Ole::CF_DIB as u32;
const CF_DIBV5: u32 = windows_sys::Win32::System::Ole::CF_DIBV5 as u32;
const CF_HDROP: u32 = windows_sys::Win32::System::Ole::CF_HDROP as u32;

/// 待写入的 (剪贴板格式, owned 字节) 列表。
type PlannedEntries = Vec<(u32, Vec<u8>)>;

/// 自用唤醒消息：请求已入队，请工作线程处理（`WM_APP + 1`）。
const WM_APP_REQUEST: u32 = WM_APP + 1;
/// 窗口类名（同一进程内多个 worker 共享同一个类；类只注册一次，进程生命周期内不注销）。
const WINDOW_CLASS: &str = "ClipBridgeClipboardWorker";
/// 隐藏窗口标题（仅用于调试/Spy++ 识别）。
const WINDOW_TITLE: &str = "ClipBridge clipboard worker (hidden)";

/// 读：`OpenClipboard` 最多 3 次，每次间隔 50ms（TECH_PLAN §3.1）。
const READ_OPEN_ATTEMPTS: usize = 3;
/// 写：`OpenClipboard` 最多 20 次，每次间隔 50ms（TECH_PLAN §3.1）。
const WRITE_OPEN_ATTEMPTS: usize = 20;
const OPEN_RETRY_DELAY: Duration = Duration::from_millis(50);

/// PNG 文件魔数。
const PNG_SIGNATURE: [u8; 8] = [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A];
/// 从 IStream 读取 PNG 时的安全上限（避免异常流把内存吃光；正常剪贴板图片远小于此）。
const MAX_PNG_BYTES: usize = 512 * 1024 * 1024;

/// 富文本/Office 私有格式名（与旧 `SenderEngine.cs:22-31` 完全一致，不区分大小写）。
/// 命中任一 → `ClipboardSnapshot.rich_text = true`（由 core 决定跳过图片自动打包）。
const RICH_FORMAT_NAMES: [&str; 7] = [
    "Rich Text Format",
    "Embed Source",
    "Object Descriptor",
    "Link Source",
    "Link Source Descriptor",
    "Ole Private Data",
    "XML Spreadsheet",
];

thread_local! {
    /// 当前线程是否为本 crate 的剪贴板工作线程（用于避免在 on_change 回调里自等/自 join）。
    static ON_WORKER_THREAD: Cell<bool> = const { Cell::new(false) };
    /// UTF-16LE bytes of the deferred envelope. Windows asks for them in WM_RENDERFORMAT
    /// when the first consumer reads CF_UNICODETEXT.
    static DEFERRED_TEXT: RefCell<Option<Vec<u8>>> = const { RefCell::new(None) };
    /// Worker-thread handle used to publish the sequence created by that materialization.
    static DEFERRED_RENDER_SIGNAL: RefCell<Option<Arc<AtomicU64>>> = const { RefCell::new(None) };
}

fn is_on_worker_thread() -> bool {
    ON_WORKER_THREAD.with(|flag| flag.get())
}

fn current_sequence() -> Seq {
    unsafe { GetClipboardSequenceNumber() as Seq }
}

fn wide_null(s: &str) -> Vec<u16> {
    s.encode_utf16().chain(std::iter::once(0)).collect()
}

fn win32_error_text(code: u32) -> String {
    let io_err = io::Error::from_raw_os_error(code as i32);
    format!("Win32 错误 {code}（{io_err}）")
}

fn last_win32_error_text() -> String {
    let code = unsafe { GetLastError() };
    win32_error_text(code)
}

// ---------------------------------------------------------------------------
// 公共类型
// ---------------------------------------------------------------------------

/// Windows 剪贴板平台（`clip_core::ClipboardPlatform` 的 MSVC 实现）。
///
/// - `WindowsClipboard::new(on_change)` 构造即启动专用剪贴板工作线程（隐藏顶层窗口 + 消息循环 +
///   `AddClipboardFormatListener`），无需再调用 start；
/// - `Clone` 廉价：所有克隆共享同一个工作线程，最后一个克隆被释放时自动关闭；
/// - `shutdown()` 可重复调用：`RemoveClipboardFormatListener` → `PostMessage(WM_QUIT)` → join；
/// - 请勿在 UI 主线程调用会阻塞的 `read`/`write`（由调用方保证）；
/// - `on_change` 在**剪贴板工作线程**上被调用（`WM_CLIPBOARDUPDATE` 时只取序列号）。
///   我方写入同样会触发 `WM_CLIPBOARDUPDATE`，过滤自有序列号是引擎/调用方的职责；
/// - 不要在 `on_change` 回调内同步调用 `read`/`write`（请求要由同一线程处理，会死锁；代码会
///   检测此情况并直接返回错误）；`change_count()` 可直接调用。
#[derive(Clone)]
pub struct WindowsClipboard {
    inner: Arc<Inner>,
}

impl std::fmt::Debug for WindowsClipboard {
    fn fmt(&self, f: &mut std::fmt::Formatter<'_>) -> std::fmt::Result {
        f.debug_struct("WindowsClipboard")
            .field("hwnd", &self.inner.hwnd.load(Ordering::SeqCst))
            .field("closed", &self.inner.closed.load(Ordering::SeqCst))
            .finish()
    }
}

struct Inner {
    /// 请求发送端；关闭时置 None（丢弃后工作线程退出前仍会把已入队请求回成错误）。
    requests: Mutex<Option<Sender<Request>>>,
    /// 工作线程 join 句柄；`shutdown` 在持锁状态下 join，保证并发/重复关闭调用都等到线程结束。
    thread: Mutex<Option<JoinHandle<()>>>,
    /// 隐藏窗口句柄（`isize` 存储；关闭后不置 0，重复关闭靠 `closed` 标志避免重复投递）。
    hwnd: AtomicIsize,
    closed: AtomicBool,
    /// Sequence of the last deferred text materialization; 0 means none pending.
    deferred_render_seq: Arc<AtomicU64>,
}

impl Inner {
    fn shutdown(&self) {
        let first = !self.closed.swap(true, Ordering::SeqCst);
        if first {
            // 先丢弃发送端：此后不会再有新请求进入队列；已入队的请求由工作线程退出前统一回错。
            let sender = self
                .requests
                .lock()
                .unwrap_or_else(|poisoned| poisoned.into_inner())
                .take();
            drop(sender);
            let hwnd = self.hwnd.load(Ordering::SeqCst) as HWND;
            if !hwnd.is_null() {
                // 向拥有该窗口的工作线程投递 WM_QUIT：GetMessageW 返回 0，消息循环退出。
                unsafe {
                    PostMessageW(hwnd, WM_QUIT, 0, 0);
                }
            }
        }
        if is_on_worker_thread() {
            // 在 on_change 回调里调用 shutdown：不能 join 自己；线程马上退出，JoinHandle 留给
            // 之后的 shutdown/Drop（或在线程结束时被游弃）。
            return;
        }
        self.join_worker();
    }

    fn join_worker(&self) {
        // 持有 thread 锁直到 join 返回：并发调用 shutdown 的第二个线程会等第一个 join 完再看到 None。
        let mut guard = self
            .thread
            .lock()
            .unwrap_or_else(|poisoned| poisoned.into_inner());
        if let Some(handle) = guard.take() {
            let _ = handle.join();
        }
    }

    /// 把请求投递给工作线程并同步等待回复。
    fn submit(
        &self,
        make_request: impl FnOnce(Sender<Reply>) -> Request,
    ) -> Result<Reply, PlatformError> {
        if is_on_worker_thread() {
            return Err(PlatformError::new(
                "不能在剪贴板工作线程的 on_change 回调内同步调用 read/write（会自等死锁）",
            ));
        }
        if self.closed.load(Ordering::SeqCst) {
            return Err(PlatformError::new("剪贴板平台已关闭"));
        }
        let (reply_tx, reply_rx) = mpsc::channel::<Reply>();
        let request = make_request(reply_tx);
        {
            let guard = self
                .requests
                .lock()
                .unwrap_or_else(|poisoned| poisoned.into_inner());
            let sender = guard
                .as_ref()
                .ok_or_else(|| PlatformError::new("剪贴板平台已关闭"))?;
            sender
                .send(request)
                .map_err(|_| PlatformError::new("剪贴板工作线程已退出"))?;
        }
        let hwnd = self.hwnd.load(Ordering::SeqCst) as HWND;
        if !hwnd.is_null() {
            // 唤醒阻塞在 GetMessageW 的工作线程。即使这里投递失败（例如并发 shutdown 已销毁窗口），
            // 工作线程退出前也会处理队列中的请求并回错误，`reply_rx.recv()` 不会永久阻塞。
            unsafe {
                PostMessageW(hwnd, WM_APP_REQUEST, 0, 0);
            }
        }
        reply_rx
            .recv()
            .map_err(|_| PlatformError::new("剪贴板工作线程在回复前退出"))
    }
}

impl Drop for Inner {
    fn drop(&mut self) {
        self.shutdown();
    }
}

enum Request {
    Read {
        flags: ReadFlags,
        reply: Sender<Reply>,
    },
    Write {
        write: ClipboardWrite,
        reply: Sender<Reply>,
    },
}

enum Reply {
    Read(Result<Option<ClipboardSnapshot>, PlatformError>),
    Write(Result<WriteReceipt, PlatformError>),
}

impl WindowsClipboard {
    /// 创建平台实例并立即启动专用工作线程（注册窗口类 → 隐藏顶层窗口 → 监听剪贴板 → 消息循环）。
    ///
    /// `on_change` 在剪贴板工作线程上被调用（参数为 `GetClipboardSequenceNumber()`）；
    /// 回调必须快速返回（通常只是往通道里发个消息），不要在其中同步调用 `read`/`write`/`shutdown`。
    pub fn new<F>(on_change: F) -> Result<Self, PlatformError>
    where
        F: Fn(Seq) + Send + 'static,
    {
        let (request_tx, request_rx) = mpsc::channel::<Request>();
        let (ready_tx, ready_rx) = mpsc::channel::<Result<isize, PlatformError>>();
        let deferred_render_seq = Arc::new(AtomicU64::new(0));
        let render_signal = deferred_render_seq.clone();
        let handle = thread::Builder::new()
            .name("clip-platform-windows".to_string())
            .spawn(move || worker_main(request_rx, ready_tx, Box::new(on_change), render_signal))
            .map_err(|err| PlatformError::new(format!("创建剪贴板工作线程失败：{err}")))?;

        match ready_rx.recv() {
            Ok(Ok(hwnd)) => Ok(Self {
                inner: Arc::new(Inner {
                    requests: Mutex::new(Some(request_tx)),
                    thread: Mutex::new(Some(handle)),
                    hwnd: AtomicIsize::new(hwnd),
                    closed: AtomicBool::new(false),
                    deferred_render_seq,
                }),
            }),
            Ok(Err(err)) => {
                // 工作线程在发送启动错误后立即返回，join 不会阻塞。
                let _ = handle.join();
                Err(err)
            }
            Err(_) => {
                let _ = handle.join();
                Err(PlatformError::new("剪贴板工作线程在启动阶段异常退出"))
            }
        }
    }

    /// 当前系统剪贴板序列号（直接调用 `GetClipboardSequenceNumber`，线程安全；不经过工作线程）。
    pub fn change_count(&self) -> Result<Seq, PlatformError> {
        Ok(current_sequence())
    }

    /// 取走最近一次延迟渲染产生的序列号（读取即清空）。
    pub fn take_deferred_render_seq(&self) -> Option<Seq> {
        let seq = self.inner.deferred_render_seq.swap(0, Ordering::SeqCst);
        (seq != 0).then_some(seq)
    }

    /// 读取剪贴板（阻塞直到工作线程完成；不得在 UI 主线程或 `on_change` 回调内调用）。
    ///
    /// 优先级（仅考虑 flags 允许的类型）：文件（CF_HDROP）→ 图片（CF_DIBV5 → CF_DIB → 注册格式 "PNG"）
    /// → 文本（CF_UNICODETEXT → CF_TEXT）。都没有 → `Ok(None)`。
    pub fn read(&self, flags: ReadFlags) -> Result<Option<ClipboardSnapshot>, PlatformError> {
        match self.inner.submit(|reply| Request::Read { flags, reply })? {
            Reply::Read(result) => result,
            Reply::Write(_) => Err(PlatformError::new("剪贴板工作线程返回了不匹配的回复")),
        }
    }

    /// 写入剪贴板（阻塞直到工作线程完成；不得在 UI 主线程或 `on_change` 回调内调用）。
    ///
    /// 整个写事务在工作线程上串行执行：`OpenClipboard`（20×50ms 重试）→ `EmptyClipboard` →
    /// 逐格式 `GlobalAlloc(GMEM_MOVEABLE)+GlobalLock+SetClipboardData` → `CloseClipboard`。
    /// 单次失败直接返回错误（是否重试由 core/引擎决定）。
    pub fn write(&self, write: ClipboardWrite) -> Result<WriteReceipt, PlatformError> {
        match self.inner.submit(|reply| Request::Write { write, reply })? {
            Reply::Write(result) => result,
            Reply::Read(_) => Err(PlatformError::new("剪贴板工作线程返回了不匹配的回复")),
        }
    }

    /// 关闭监听并 join 工作线程；可重复调用（并发调用也安全）。最后一个 `Clone` 被 Drop 时同样会调用。
    pub fn shutdown(&self) {
        self.inner.shutdown();
    }
}

impl ClipboardPlatform for WindowsClipboard {
    fn change_count(&self) -> Result<Seq, PlatformError> {
        WindowsClipboard::change_count(self)
    }

    fn read(&self, flags: ReadFlags) -> Result<Option<ClipboardSnapshot>, PlatformError> {
        WindowsClipboard::read(self, flags)
    }

    fn write(&self, write: ClipboardWrite) -> Result<WriteReceipt, PlatformError> {
        WindowsClipboard::write(self, write)
    }

    fn take_deferred_render_seq(&self) -> Option<Seq> {
        WindowsClipboard::take_deferred_render_seq(self)
    }
}

// ---------------------------------------------------------------------------
// 工作线程：窗口、消息循环、请求分发
// ---------------------------------------------------------------------------

fn worker_main(
    request_rx: Receiver<Request>,
    ready_tx: Sender<Result<isize, PlatformError>>,
    on_change: Box<dyn Fn(Seq) + Send>,
    render_signal: Arc<AtomicU64>,
) {
    ON_WORKER_THREAD.with(|flag| flag.set(true));
    DEFERRED_RENDER_SIGNAL.with(|slot| {
        *slot.borrow_mut() = Some(render_signal);
    });

    // 初始化 COM（STA）：为了读取以 OLE `TYMED_ISTREAM` 放进注册格式 "PNG" 的图片流。
    // 普通 HGLOBAL 读取不依赖 COM；初始化失败不阻止平台工作（IStream 回退随后失败而已）。
    let com_initialized = unsafe {
        let hr = CoInitializeEx(ptr::null(), COINIT_APARTMENTTHREADED as u32);
        hr >= 0
    };

    let (hwnd, png_format) = match setup_worker() {
        Ok(pair) => pair,
        Err(err) => {
            let _ = ready_tx.send(Err(err));
            if com_initialized {
                unsafe { CoUninitialize() };
            }
            return;
        }
    };

    if ready_tx.send(Ok(hwnd as isize)).is_err() {
        // 构造方已不再等待（进程正在退出等）：直接清理退出。
        cleanup_window(hwnd);
        if com_initialized {
            unsafe { CoUninitialize() };
        }
        return;
    }
    drop(ready_tx);

    let ctx = ClipboardIo { hwnd, png_format };
    let mut msg: MSG = unsafe { std::mem::zeroed() };
    loop {
        let ret = unsafe { GetMessageW(&mut msg, ptr::null_mut(), 0, 0) };
        if ret == 0 {
            // WM_QUIT：正常关闭。
            break;
        }
        if ret == -1 {
            // GetMessageW 出错（罕见的窗口/队列异常）：退出并让后续请求拿到错误。
            break;
        }
        match msg.message {
            WM_CLIPBOARDUPDATE => {
                // TECH_PLAN §3.1：收到更新时只取序列号并交给回调（不在这里读内容）。
                let seq = current_sequence();
                on_change(seq);
            }
            WM_APP_REQUEST => {
                process_pending_requests(&ctx, &request_rx);
            }
            _ => unsafe {
                TranslateMessage(&msg);
                DispatchMessageW(&msg);
            },
        }
    }

    cleanup_window(hwnd);
    // 队列中可能还有未被 WM_APP_REQUEST 处理的请求：逐个回“已关闭”错误，避免调用方永久等待。
    process_pending_requests_on_shutdown(&request_rx);
    if com_initialized {
        unsafe { CoUninitialize() };
    }
    // on_change 在此（工作线程）析构；ON_WORKER_THREAD 保持 true 直到线程退出，
    // 这样即使闭包捕获了最后一个 WindowsClipboard clone，其 Drop 也不会尝试 join 自己。
}

fn setup_worker() -> Result<(HWND, u32), PlatformError> {
    let hinstance = unsafe { GetModuleHandleW(ptr::null()) };
    if hinstance.is_null() {
        return Err(PlatformError::new(format!(
            "GetModuleHandleW(NULL) 失败：{}",
            last_win32_error_text()
        )));
    }

    let class_name = wide_null(WINDOW_CLASS);
    let mut wc: WNDCLASSEXW = unsafe { std::mem::zeroed() };
    wc.cbSize = size_of::<WNDCLASSEXW>() as u32;
    wc.style = 0;
    wc.lpfnWndProc = Some(wnd_proc);
    wc.hInstance = hinstance;
    wc.lpszClassName = class_name.as_ptr();

    let atom = unsafe { RegisterClassExW(&wc) };
    if atom == 0 {
        let code = unsafe { GetLastError() };
        if code != ERROR_CLASS_ALREADY_EXISTS {
            return Err(PlatformError::new(format!(
                "RegisterClassExW 失败：{}",
                win32_error_text(code)
            )));
        }
        // 已注册过（同进程内的另一个 worker）：类只注册一次，复用即可。
    }

    let window_name = wide_null(WINDOW_TITLE);
    // 隐藏顶层窗口：WS_OVERLAPPED（0）且从不 ShowWindow；WS_EX_TOOLWINDOW 不进任务栏/Alt+Tab。
    // 不用 HWND_MESSAGE（message-only 窗口是否可作剪贴板监听器未验证，TECH_PLAN §3.1 明确不用）。
    let hwnd = unsafe {
        CreateWindowExW(
            WS_EX_TOOLWINDOW,
            class_name.as_ptr(),
            window_name.as_ptr(),
            WS_OVERLAPPED,
            0,
            0,
            0,
            0,
            ptr::null_mut(),
            ptr::null_mut(),
            hinstance,
            ptr::null(),
        )
    };
    if hwnd.is_null() {
        return Err(PlatformError::new(format!(
            "CreateWindowExW 失败：{}",
            last_win32_error_text()
        )));
    }

    if unsafe { AddClipboardFormatListener(hwnd) } == 0 {
        let code = unsafe { GetLastError() };
        unsafe {
            DestroyWindow(hwnd);
        }
        return Err(PlatformError::new(format!(
            "AddClipboardFormatListener 失败：{}",
            win32_error_text(code)
        )));
    }

    let png_format = register_clipboard_format("PNG");
    if png_format == 0 {
        let code = unsafe { GetLastError() };
        cleanup_window(hwnd);
        return Err(PlatformError::new(format!(
            "RegisterClipboardFormatW(\"PNG\") 失败：{}",
            win32_error_text(code)
        )));
    }

    Ok((hwnd, png_format))
}

fn cleanup_window(hwnd: HWND) {
    unsafe {
        RemoveClipboardFormatListener(hwnd);
        DestroyWindow(hwnd);
    }
}

unsafe extern "system" fn wnd_proc(
    hwnd: HWND,
    msg: u32,
    wparam: WPARAM,
    lparam: LPARAM,
) -> LRESULT {
    // 业务消息（WM_CLIPBOARDUPDATE / WM_APP_REQUEST）在 GetMessageW 循环里直接处理，不经过这里；
    // 延迟渲染是同步回调，必须由窗口过程处理。其余消息交给默认窗口过程。
    match msg {
        WM_RENDERFORMAT => {
            if wparam as u32 == CF_UNICODETEXT {
                render_deferred_text();
                0
            } else {
                unsafe { DefWindowProcW(hwnd, msg, wparam, lparam) }
            }
        }
        WM_RENDERALLFORMATS => {
            // Unlike WM_RENDERFORMAT, this message requires opening the clipboard and
            // checking that another process has not taken ownership since it was queued.
            if unsafe { OpenClipboard(hwnd) } != 0 {
                if unsafe { GetClipboardOwner() } == hwnd {
                    render_deferred_text();
                }
                unsafe {
                    CloseClipboard();
                }
            }
            0
        }
        WM_DESTROYCLIPBOARD => {
            // Clipboard was emptied/replaced: the deferred payload is no longer ours to serve.
            DEFERRED_TEXT.with(|slot| {
                *slot.borrow_mut() = None;
            });
            0
        }
        _ => unsafe { DefWindowProcW(hwnd, msg, wparam, lparam) },
    }
}

/// Materialize the deferred envelope in response to WM_RENDERFORMAT. We are the clipboard
/// owner here, so SetClipboardData is called without OpenClipboard (as the API requires).
/// The resulting sequence is published to the actor so it is treated as our own write.
fn render_deferred_text() -> bool {
    let Some(bytes) = DEFERRED_TEXT.with(|slot| slot.borrow_mut().take()) else {
        return false;
    };
    let hglobal = match alloc_and_fill(CF_UNICODETEXT, &bytes) {
        Ok(handle) => handle,
        Err(_) => {
            DEFERRED_TEXT.with(|slot| {
                *slot.borrow_mut() = Some(bytes);
            });
            return false;
        }
    };
    let previous = unsafe { SetClipboardData(CF_UNICODETEXT, hglobal) };
    if previous.is_null() {
        unsafe {
            GlobalFree(hglobal);
        }
        DEFERRED_TEXT.with(|slot| {
            *slot.borrow_mut() = Some(bytes);
        });
        return false;
    }
    let sequence = current_sequence();
    DEFERRED_RENDER_SIGNAL.with(|slot| {
        if let Some(signal) = slot.borrow().as_ref() {
            signal.store(sequence, Ordering::SeqCst);
        }
    });
    true
}

fn register_clipboard_format(name: &str) -> u32 {
    let wide = wide_null(name);
    unsafe { RegisterClipboardFormatW(wide.as_ptr()) }
}

fn process_pending_requests(ctx: &ClipboardIo, request_rx: &Receiver<Request>) {
    loop {
        match request_rx.try_recv() {
            Ok(Request::Read { flags, reply }) => {
                let result = ctx.read(flags);
                let _ = reply.send(Reply::Read(result));
            }
            Ok(Request::Write { write, reply }) => {
                let result = ctx.write(write);
                let _ = reply.send(Reply::Write(result));
            }
            Err(TryRecvError::Empty) => break,
            Err(TryRecvError::Disconnected) => break,
        }
    }
}

fn process_pending_requests_on_shutdown(request_rx: &Receiver<Request>) {
    loop {
        match request_rx.try_recv() {
            Ok(Request::Read { reply, .. }) => {
                let _ = reply.send(Reply::Read(Err(PlatformError::new(
                    "剪贴板平台正在关闭，读取请求未执行",
                ))));
            }
            Ok(Request::Write { reply, .. }) => {
                let _ = reply.send(Reply::Write(Err(PlatformError::new(
                    "剪贴板平台正在关闭，写入请求未执行",
                ))));
            }
            Err(TryRecvError::Empty) | Err(TryRecvError::Disconnected) => break,
        }
    }
}

// ---------------------------------------------------------------------------
// 剪贴板 I/O（只在工作线程上调用）
// ---------------------------------------------------------------------------

struct ClipboardIo {
    hwnd: HWND,
    png_format: u32,
}

/// `OpenClipboard` 成功的 RAII 守卫：Drop 时无条件 `CloseClipboard`。
struct ClipboardSession;

impl Drop for ClipboardSession {
    fn drop(&mut self) {
        unsafe {
            CloseClipboard();
        }
    }
}

fn open_clipboard(hwnd: HWND, attempts: usize) -> Result<ClipboardSession, PlatformError> {
    for attempt in 0..attempts {
        if unsafe { OpenClipboard(hwnd) } != 0 {
            return Ok(ClipboardSession);
        }
        if attempt + 1 < attempts {
            thread::sleep(OPEN_RETRY_DELAY);
        }
    }
    let code = unsafe { GetLastError() };
    Err(PlatformError::busy(format!(
        "剪贴板被其他程序占用（OpenClipboard 重试 {attempts} 次仍失败）：{}",
        win32_error_text(code)
    )))
}

/// 图片候选格式拷贝结果：NotFound 表示该格式不在剪贴板上，继续尝试下一个候选。
enum CopyError {
    NotFound,
    Failed(PlatformError),
}

impl ClipboardIo {
    fn read(&self, flags: ReadFlags) -> Result<Option<ClipboardSnapshot>, PlatformError> {
        // ---- 1. 文件优先（CF_HDROP）----
        if flags.files {
            let session = open_clipboard(self.hwnd, READ_OPEN_ATTEMPTS)?;
            if unsafe { IsClipboardFormatAvailable(CF_HDROP) } != 0 {
                let paths = self.read_file_list()?;
                if !paths.is_empty() {
                    // 旧 C# 行为：CF_HDROP 存在但列表为空 → 继续按图片/文本判断。
                    let rich_text = scan_rich_text();
                    let sequence = current_sequence();
                    drop(session);
                    return Ok(Some(ClipboardSnapshot {
                        sequence,
                        content: ClipboardContent::FileList(paths),
                        rich_text,
                    }));
                }
            }
            // session 在此 Drop → CloseClipboard。
        }

        // ---- 2. 图片：CF_DIBV5 → CF_DIB → 注册 "PNG" ----
        if flags.image {
            let candidates = [CF_DIBV5, CF_DIB, self.png_format];
            let mut saw_image_format = false;
            let mut last_error: Option<String> = None;
            for format in candidates {
                let session = open_clipboard(self.hwnd, READ_OPEN_ATTEMPTS)?;
                let is_png = format == self.png_format;
                let copied = if is_png {
                    copy_png_data(format)
                } else {
                    copy_hglobal_data(format)
                };
                let raw = match copied {
                    Ok(bytes) => bytes,
                    Err(CopyError::NotFound) => {
                        // GetClipboardData 返回 NULL：通常表示该格式不在剪贴板上（继续尝试下一个）。
                        // 但如果 IsClipboardFormatAvailable 说它存在，则属于读取失败，不能悄悄当作“没有”。
                        if unsafe { IsClipboardFormatAvailable(format) } != 0 {
                            saw_image_format = true;
                            last_error = Some(format!(
                                "GetClipboardData(格式 {format}) 返回空，但 IsClipboardFormatAvailable 为真"
                            ));
                        }
                        continue; // session Drop → CloseClipboard
                    }
                    Err(CopyError::Failed(err)) => {
                        saw_image_format = true;
                        last_error = Some(err.message);
                        continue;
                    }
                };
                saw_image_format = true;
                // 仍在剪贴板打开期间：预扫描富文本格式、取序列号；随后先关闭剪贴板再解码。
                let rich_text = scan_rich_text();
                let sequence = current_sequence();
                drop(session);

                let decoded = if is_png {
                    decode_png_payload(raw)
                } else {
                    decode_dib_payload(raw)
                };
                match decoded {
                    Ok(payload) => {
                        return Ok(Some(ClipboardSnapshot {
                            sequence,
                            content: ClipboardContent::Image(payload),
                            rich_text,
                        }));
                    }
                    Err(message) => last_error = Some(message),
                }
            }
            if saw_image_format {
                // 有图片格式但全都解析失败：报错（不要再悄悄回退去读文本）。
                return Err(PlatformError::new(
                    last_error.unwrap_or_else(|| "剪贴板中的图片格式无法解码".to_string()),
                ));
            }
        }

        // ---- 3. 文本：CF_UNICODETEXT → CF_TEXT ----
        if flags.text {
            let session = open_clipboard(self.hwnd, READ_OPEN_ATTEMPTS)?;
            if let Some(text) = read_text()? {
                let rich_text = scan_rich_text();
                let sequence = current_sequence();
                drop(session);
                return Ok(Some(ClipboardSnapshot {
                    sequence,
                    content: ClipboardContent::Text(text),
                    rich_text,
                }));
            }
        }

        Ok(None)
    }

    /// 读取 CF_HDROP 路径列表（宽字符，`DragQueryFileW`；不递归、不访问文件系统、不解释剪切意图）。
    /// 调用方必须已打开剪贴板。
    fn read_file_list(&self) -> Result<Vec<PathBuf>, PlatformError> {
        let handle = unsafe { GetClipboardData(CF_HDROP) };
        if handle.is_null() {
            return Err(PlatformError::new(format!(
                "GetClipboardData(CF_HDROP) 失败：{}",
                last_win32_error_text()
            )));
        }
        let hdrop = handle as HDROP;
        let count = unsafe { DragQueryFileW(hdrop, u32::MAX, ptr::null_mut(), 0) };
        let mut paths = Vec::with_capacity(count as usize);
        for index in 0..count {
            // 先取长度（不含结尾 NUL），再按长度取宽字符。
            let len = unsafe { DragQueryFileW(hdrop, index, ptr::null_mut(), 0) };
            if len == 0 {
                continue;
            }
            let mut buf = vec![0u16; len as usize + 1];
            let copied =
                unsafe { DragQueryFileW(hdrop, index, buf.as_mut_ptr(), buf.len() as u32) };
            if copied == 0 {
                continue;
            }
            buf.truncate(copied as usize);
            let os: OsString = OsString::from_wide(&buf);
            if !os.is_empty() {
                paths.push(PathBuf::from(os));
            }
        }
        Ok(paths)
    }

    /// 在剪贴板仍打开时把全部格式编码成 owned 字节，然后关闭剪贴板、按计划写入。
    fn write(&self, write: ClipboardWrite) -> Result<WriteReceipt, PlatformError> {
        // 先在剪贴板之外完成所有校验与构建（DIB / DROPFILES / UTF-16 / PNG）。这样格式不支持、
        // 图像非法、内存分配失败等都不会清空用户当前的剪贴板。
        let (entries, wrote_native) = self.plan_write(&write)?;
        // A pure-text envelope is deferred so its first consumer notifies us via
        // WM_RENDERFORMAT. The sender can then put the native formats back right away.
        let defer_envelope_text = matches!(write, ClipboardWrite::Envelope { .. }) && !wrote_native;

        let session = open_clipboard(self.hwnd, WRITE_OPEN_ATTEMPTS)?;
        if unsafe { EmptyClipboard() } == 0 {
            let code = unsafe { GetLastError() };
            return Err(PlatformError::new(format!(
                "EmptyClipboard 失败：{}",
                win32_error_text(code)
            )));
        }
        // EmptyClipboard normally sends WM_DESTROYCLIPBOARD, but clear explicitly so a
        // deferred payload can never leak across writes even if that notification is absent.
        DEFERRED_TEXT.with(|slot| {
            *slot.borrow_mut() = None;
        });
        DEFERRED_RENDER_SIGNAL.with(|slot| {
            if let Some(signal) = slot.borrow().as_ref() {
                signal.store(0, Ordering::SeqCst);
            }
        });
        // 非延迟路径保持原顺序：原生格式先入、信封文本最后；失败一次即中止并返回错误。
        for (format, bytes) in entries {
            if defer_envelope_text && format == CF_UNICODETEXT {
                DEFERRED_TEXT.with(|slot| {
                    *slot.borrow_mut() = Some(bytes);
                });
                // A NULL handle marks the format as delayed until its owner renders it.
                // SetClipboardData returns NULL on success for delayed rendering, so the
                // documented way to distinguish failure is a non-zero last error.
                unsafe { SetLastError(0) };
                let previous = unsafe { SetClipboardData(format, ptr::null_mut()) };
                let error = unsafe { GetLastError() };
                if previous.is_null() && error != 0 {
                    DEFERRED_TEXT.with(|slot| {
                        *slot.borrow_mut() = None;
                    });
                    return Err(PlatformError::new(format!(
                        "SetClipboardData(延迟格式 {format}) 失败：{}",
                        win32_error_text(error)
                    )));
                }
                continue;
            }
            let hglobal = alloc_and_fill(format, &bytes)?;
            let previous = unsafe { SetClipboardData(format, hglobal) };
            if previous.is_null() {
                let code = unsafe { GetLastError() };
                // 失败：所有权没有转移，释放我们分配的 HGLOBAL。成功后所有权归系统，绝不 GlobalFree。
                unsafe {
                    GlobalFree(hglobal);
                }
                return Err(PlatformError::new(format!(
                    "SetClipboardData(格式 {format}) 失败：{}",
                    win32_error_text(code)
                )));
            }
        }
        drop(session); // CloseClipboard
        let sequence = current_sequence();
        Ok(WriteReceipt {
            sequence,
            wrote_native,
        })
    }

    /// 把 `ClipboardWrite` 展开成 [(剪贴板格式, 字节)] 与 `wrote_native`。
    ///
    /// `wrote_native` 语义：
    /// - `Native(_)` → true（写了原生内容；`Native(Text)` 写了 CF_UNICODETEXT）；
    /// - `Envelope { native: Some(Files | Image) }` → true（原生格式与信封文本并存）；
    /// - `Envelope { native: None }` → false；
    /// - `Envelope { text, native: Some(Text(_)) }` → false：CF_UNICODETEXT 只能存一份，按契约必须是
    ///   信封文本，native 文本无法同时存在（此时引擎仍应把信封视为纯文本并在之后还原本地内容）。
    fn plan_write(&self, write: &ClipboardWrite) -> Result<(PlannedEntries, bool), PlatformError> {
        let mut entries: PlannedEntries = Vec::new();
        let mut wrote_native = false;
        match write {
            ClipboardWrite::Envelope { text, native } => {
                if let Some(native) = native {
                    match native {
                        NativeClipboard::Files { paths } => {
                            entries.push((
                                CF_HDROP,
                                crate::dropfiles::build_dropfiles(paths)
                                    .map_err(PlatformError::new)?,
                            ));
                            wrote_native = true;
                        }
                        NativeClipboard::Image { payload, add_file } => {
                            self.push_image_entries(payload, add_file.as_deref(), &mut entries)?;
                            wrote_native = true;
                        }
                        NativeClipboard::Text(_) => {
                            // 见函数文档：与信封文本冲突，无法并存，wrote_native 保持 false。
                        }
                    }
                }
                entries.push((CF_UNICODETEXT, encode_utf16_text(text)?));
            }
            ClipboardWrite::Native(native) => match native {
                NativeClipboard::Files { paths } => {
                    entries.push((
                        CF_HDROP,
                        crate::dropfiles::build_dropfiles(paths).map_err(PlatformError::new)?,
                    ));
                    wrote_native = true;
                }
                NativeClipboard::Image { payload, add_file } => {
                    self.push_image_entries(payload, add_file.as_deref(), &mut entries)?;
                    wrote_native = true;
                }
                NativeClipboard::Text(text) => {
                    entries.push((CF_UNICODETEXT, encode_utf16_text(text)?));
                    wrote_native = true;
                }
            },
        }
        if entries.is_empty() {
            return Err(PlatformError::new("ClipboardWrite 没有任何可写入的内容"));
        }
        Ok((entries, wrote_native))
    }

    /// 追加图片原生格式（不写 CF_BITMAP，TECH_PLAN §3.1）：
    /// - 有透明（`payload.has_alpha` 或像素中确有 alpha<255）→ CF_DIBV5（V5 头 + alpha mask）；
    /// - 无透明 → CF_DIB（32bpp BI_RGB，alpha 字节全 0xFF）；
    /// - 可选 PNG：原始是 PNG 时直接复用原字节；有透明但原始不是 PNG 时从像素编码（失败只省略 PNG）；
    /// - `add_file` 非空时另写 CF_HDROP（单个文件），让资源管理器/聊天窗口能识别成文件。
    fn push_image_entries(
        &self,
        payload: &ImagePayload,
        add_file: Option<&Path>,
        entries: &mut PlannedEntries,
    ) -> Result<(), PlatformError> {
        let pixels = &payload.pixels;
        let has_transparency = payload.has_alpha
            || pixels
                .data
                .as_chunks::<4>()
                .0
                .iter()
                .any(|pixel| pixel[3] != 0xFF);
        if has_transparency {
            let dib = crate::dib::encode_dib_v5(pixels).map_err(PlatformError::new)?;
            entries.push((CF_DIBV5, dib));
        } else {
            let dib = crate::dib::encode_dib_bgrx(pixels).map_err(PlatformError::new)?;
            entries.push((CF_DIB, dib));
        }

        let original_png = payload.original.as_ref().and_then(|original| {
            if original.format == EncodedImageFormat::Png
                && original.bytes.starts_with(&PNG_SIGNATURE)
            {
                Some(original.bytes.clone())
            } else {
                None
            }
        });
        let png_bytes = match original_png {
            Some(bytes) => Some(bytes),
            None if has_transparency => encode_png(pixels),
            None => None,
        };
        if let Some(png_bytes) = png_bytes {
            entries.push((self.png_format, png_bytes));
        }

        if let Some(path) = add_file {
            entries.push((
                CF_HDROP,
                crate::dropfiles::build_dropfiles(&[path.to_path_buf()])
                    .map_err(PlatformError::new)?,
            ));
        }
        Ok(())
    }
}

// ---------------------------------------------------------------------------
// 剪贴板数据拷贝 / 解码辅助
// ---------------------------------------------------------------------------

/// 从剪贴板格式句柄复制全部字节（`GlobalLock` → `GlobalSize` → owned Vec → `GlobalUnlock`）。
/// 调用方必须已打开剪贴板；系统拥有的句柄绝不 `GlobalFree`。
fn copy_hglobal_handle(handle: HANDLE) -> Result<Vec<u8>, PlatformError> {
    let hglobal = handle as HGLOBAL;
    let ptr = unsafe { GlobalLock(hglobal) };
    if ptr.is_null() {
        return Err(PlatformError::new(format!(
            "GlobalLock 剪贴板数据失败：{}",
            last_win32_error_text()
        )));
    }
    let size = unsafe { GlobalSize(hglobal) };
    // 防御：GlobalSize 失败返回 0；也避免 size 异常时 from_raw_parts 的过大切片。
    if size == 0 {
        unsafe {
            GlobalUnlock(hglobal);
        }
        return Err(PlatformError::new("剪贴板数据为空（GlobalSize=0）"));
    }
    let bytes = unsafe { std::slice::from_raw_parts(ptr as *const u8, size) }.to_vec();
    unsafe {
        GlobalUnlock(hglobal);
    }
    Ok(bytes)
}

fn copy_hglobal_data(format: u32) -> Result<Vec<u8>, CopyError> {
    let handle = unsafe { GetClipboardData(format) };
    if handle.is_null() {
        return Err(CopyError::NotFound);
    }
    copy_hglobal_handle(handle).map_err(CopyError::Failed)
}

/// 读取注册格式 "PNG"：先按 HGLOBAL 处理；`GlobalLock` 失败时再尝试把句柄当作 OLE `IStream*`。
fn copy_png_data(format: u32) -> Result<Vec<u8>, CopyError> {
    let handle = unsafe { GetClipboardData(format) };
    if handle.is_null() {
        return Err(CopyError::NotFound);
    }
    let hglobal = handle as HGLOBAL;
    let ptr = unsafe { GlobalLock(hglobal) };
    if !ptr.is_null() {
        let size = unsafe { GlobalSize(hglobal) };
        if size == 0 {
            unsafe {
                GlobalUnlock(hglobal);
            }
            return Err(CopyError::Failed(PlatformError::new(
                "剪贴板 \"PNG\" 格式数据为空（GlobalSize=0）",
            )));
        }
        let bytes = unsafe { std::slice::from_raw_parts(ptr as *const u8, size) }.to_vec();
        unsafe {
            GlobalUnlock(hglobal);
        }
        return Ok(bytes);
    }

    // 不是可锁定的 HGLOBAL：部分程序（OLE 剪贴板）把 "PNG" 作为 TYMED_ISTREAM 写入，
    // 此时 GetClipboardData 返回的句柄就是 IStream*。尽力读取；失败则返回错误由上层继续尝试别的。
    if let Some(bytes) = read_png_from_istream(handle) {
        return Ok(bytes);
    }
    Err(CopyError::Failed(PlatformError::new(
        "剪贴板 \"PNG\" 格式既不是 PNG HGLOBAL，也不是可读取的 IStream",
    )))
}

/// `IStream` 前 4 个 vtable 槽（IUnknown 的 3 个 + IStream::Read）；后面槽位不需要。
#[repr(C)]
struct IStreamVtblPrefix {
    query_interface: usize,
    add_ref: usize,
    release: Option<unsafe extern "system" fn(*mut c_void) -> u32>,
    read: Option<unsafe extern "system" fn(*mut c_void, *mut c_void, u32, *mut u32) -> i32>,
}

/// 读取 `[address, address+len)` 是否全部位于已提交且可读的内存区域（`VirtualQuery` 检查）。
/// 只用于在把未知句柄当 `IStream*` 解引用前降低野指针崩溃风险，不保证类型正确。
fn is_readable_range(address: *const c_void, len: usize) -> bool {
    if address.is_null() || len == 0 {
        return false;
    }
    let Some(end) = (address as usize).checked_add(len) else {
        return false;
    };
    let mut cursor = address as usize;
    while cursor < end {
        let mut info: MEMORY_BASIC_INFORMATION = unsafe { std::mem::zeroed() };
        let got = unsafe {
            VirtualQuery(
                cursor as *const c_void,
                &mut info,
                size_of::<MEMORY_BASIC_INFORMATION>(),
            )
        };
        if got == 0 || info.State != MEM_COMMIT {
            return false;
        }
        let protect = info.Protect;
        if protect == PAGE_NOACCESS || (protect & PAGE_GUARD) != 0 {
            return false;
        }
        let readable = matches!(
            protect & 0xFF,
            PAGE_READONLY
                | PAGE_READWRITE
                | PAGE_WRITECOPY
                | PAGE_EXECUTE_READ
                | PAGE_EXECUTE_READWRITE
                | PAGE_EXECUTE_WRITECOPY
        );
        if !readable {
            return false;
        }
        let Some(region_end) = (info.BaseAddress as usize).checked_add(info.RegionSize) else {
            return false;
        };
        if region_end <= cursor {
            return false;
        }
        cursor = region_end.min(end);
    }
    true
}

/// 尝试把剪贴板句柄当作 `IStream*` 读取 PNG 字节。读完（或失败）调用一次 `Release`。
fn read_png_from_istream(handle: HANDLE) -> Option<Vec<u8>> {
    let stream = handle;
    if !is_readable_range(stream as *const c_void, size_of::<usize>()) {
        return None;
    }
    let vtbl = unsafe { *(stream as *const *const IStreamVtblPrefix) };
    if vtbl.is_null() || !is_readable_range(vtbl as *const c_void, size_of::<IStreamVtblPrefix>()) {
        return None;
    }
    let read_fn = unsafe { (*vtbl).read }?;
    let release_fn = unsafe { (*vtbl).release }?;

    let mut out: Vec<u8> = Vec::new();
    let mut buf = vec![0u8; 64 * 1024];
    let mut failed = false;
    loop {
        let mut got: u32 = 0;
        let hr = unsafe {
            read_fn(
                stream,
                buf.as_mut_ptr() as *mut c_void,
                buf.len() as u32,
                &mut got,
            )
        };
        if hr < 0 || got == 0 {
            break;
        }
        if got as usize > buf.len() {
            failed = true;
            break;
        }
        out.extend_from_slice(&buf[..got as usize]);
        if out.len() > MAX_PNG_BYTES {
            failed = true;
            break;
        }
        if hr != 0 {
            // S_FALSE：读到的字节少于请求数 → 已到流末尾。
            break;
        }
    }
    unsafe {
        release_fn(stream);
    }
    if failed || out.is_empty() || !out.starts_with(&PNG_SIGNATURE) {
        None
    } else {
        Some(out)
    }
}

fn decode_dib_payload(bytes: Vec<u8>) -> Result<ImagePayload, String> {
    let decoded = crate::dib::decode_dib(&bytes)?;
    Ok(ImagePayload {
        pixels: decoded.pixels,
        // 剪贴板里的 DIB 不是文件式 BMP（没有 BITMAPFILEHEADER），用 Other 如实标记；
        // 仍保留原始 DIB 字节，供 core 需要时还原本地内容。
        original: Some(EncodedImage {
            format: EncodedImageFormat::Other,
            bytes,
        }),
        has_alpha: decoded.has_alpha,
    })
}

fn decode_png_payload(bytes: Vec<u8>) -> Result<ImagePayload, String> {
    let image = image::load_from_memory_with_format(&bytes, image::ImageFormat::Png)
        .map_err(|err| format!("PNG 解码失败：{err}"))?;
    let rgba = image.to_rgba8();
    let (width, height) = rgba.dimensions();
    let data = rgba.into_raw();
    let has_alpha = data.as_chunks::<4>().0.iter().any(|pixel| pixel[3] != 0xFF);
    Ok(ImagePayload {
        pixels: RgbaImage::new(width, height, data),
        original: Some(EncodedImage {
            format: EncodedImageFormat::Png,
            bytes,
        }),
        has_alpha,
    })
}

/// 把 RGBA 像素编码成 PNG（Fast 压缩；仅用于有透明但原始不是 PNG 时的可选 "PNG" 格式）。
fn encode_png(pixels: &RgbaImage) -> Option<Vec<u8>> {
    if pixels.width == 0 || pixels.height == 0 {
        return None;
    }
    let expected = (pixels.width as usize)
        .checked_mul(pixels.height as usize)?
        .checked_mul(4)?;
    if pixels.data.len() != expected {
        return None;
    }
    let mut out: Vec<u8> = Vec::new();
    let encoder = PngEncoder::new_with_quality(
        &mut out,
        image::codecs::png::CompressionType::Fast,
        image::codecs::png::FilterType::Adaptive,
    );
    encoder
        .write_image(
            &pixels.data,
            pixels.width,
            pixels.height,
            ExtendedColorType::Rgba8,
        )
        .ok()?;
    Some(out)
}

fn encode_utf16_text(text: &str) -> Result<Vec<u8>, PlatformError> {
    let units = text.encode_utf16().count() + 1;
    let bytes_len = units
        .checked_mul(2)
        .ok_or_else(|| PlatformError::new("文本过大：UTF-16 字节数溢出"))?;
    let mut out: Vec<u8> = Vec::new();
    out.try_reserve_exact(bytes_len)
        .map_err(|_| PlatformError::new("文本过大：内存分配失败"))?;
    for unit in text.encode_utf16() {
        out.extend_from_slice(&unit.to_le_bytes());
    }
    out.extend_from_slice(&0u16.to_le_bytes());
    Ok(out)
}

/// 在剪贴板打开期间读取文本：CF_UNICODETEXT 优先，缺失时回退 CF_TEXT（经 ACP → UTF-16 转换）。
fn read_text() -> Result<Option<String>, PlatformError> {
    if unsafe { IsClipboardFormatAvailable(CF_UNICODETEXT) } != 0 {
        let handle = unsafe { GetClipboardData(CF_UNICODETEXT) };
        if handle.is_null() {
            return Err(PlatformError::new(format!(
                "GetClipboardData(CF_UNICODETEXT) 失败：{}",
                last_win32_error_text()
            )));
        }
        let hglobal = handle as HGLOBAL;
        let ptr = unsafe { GlobalLock(hglobal) };
        if ptr.is_null() {
            return Err(PlatformError::new(format!(
                "GlobalLock(CF_UNICODETEXT) 失败：{}",
                last_win32_error_text()
            )));
        }
        let size = unsafe { GlobalSize(hglobal) };
        let units = size / 2;
        let base = ptr as *const u16;
        let mut len = 0usize;
        unsafe {
            while len < units {
                if *base.add(len) == 0 {
                    break;
                }
                len += 1;
            }
        }
        // 在 GlobalUnlock 之前拷贝成 owned String（from_utf16_lossy 容忍孤立代理项）。
        let text = unsafe { String::from_utf16_lossy(std::slice::from_raw_parts(base, len)) };
        unsafe {
            GlobalUnlock(hglobal);
        }
        return Ok(Some(text));
    }

    if unsafe { IsClipboardFormatAvailable(CF_TEXT) } != 0 {
        let handle = unsafe { GetClipboardData(CF_TEXT) };
        if handle.is_null() {
            return Err(PlatformError::new(format!(
                "GetClipboardData(CF_TEXT) 失败：{}",
                last_win32_error_text()
            )));
        }
        let hglobal = handle as HGLOBAL;
        let ptr = unsafe { GlobalLock(hglobal) };
        if ptr.is_null() {
            return Err(PlatformError::new(format!(
                "GlobalLock(CF_TEXT) 失败：{}",
                last_win32_error_text()
            )));
        }
        let size = unsafe { GlobalSize(hglobal) };
        let mut ansi: Vec<u8> = Vec::new();
        if size > 0 {
            let slice = unsafe { std::slice::from_raw_parts(ptr as *const u8, size) };
            let len = slice.iter().position(|&b| b == 0).unwrap_or(slice.len());
            ansi.extend_from_slice(&slice[..len]);
        }
        unsafe {
            GlobalUnlock(hglobal);
        }
        return Ok(Some(ansi_bytes_to_string(&ansi)));
    }

    Ok(None)
}

/// CF_TEXT 的 ANSI 字节按系统 ACP（`CP_ACP = 0`）转成 UTF-16 再转 String（容错替换非法序列）。
fn ansi_bytes_to_string(bytes: &[u8]) -> String {
    if bytes.is_empty() {
        return String::new();
    }
    let Ok(len) = i32::try_from(bytes.len()) else {
        return String::from_utf8_lossy(bytes).into_owned();
    };
    let needed = unsafe { MultiByteToWideChar(0, 0, bytes.as_ptr(), len, ptr::null_mut(), 0) };
    if needed <= 0 {
        return String::from_utf8_lossy(bytes).into_owned();
    }
    let mut wide = vec![0u16; needed as usize];
    let written =
        unsafe { MultiByteToWideChar(0, 0, bytes.as_ptr(), len, wide.as_mut_ptr(), needed) };
    if written <= 0 {
        return String::from_utf8_lossy(bytes).into_owned();
    }
    wide.truncate(written as usize);
    String::from_utf16_lossy(&wide)
}

/// 枚举剪贴板上的格式名，命中 RTF/Office 私有格式之一则返回 true（不区分大小写）。
/// 调用方必须已打开剪贴板。
fn scan_rich_text() -> bool {
    let mut names = Vec::new();
    let mut format = 0u32;
    loop {
        format = unsafe { EnumClipboardFormats(format) };
        if format == 0 {
            break;
        }
        let mut buf = [0u16; 128];
        let len = unsafe { GetClipboardFormatNameW(format, buf.as_mut_ptr(), buf.len() as i32) };
        if len <= 0 {
            continue; // 标准（预定义）格式没有名字
        }
        let name = String::from_utf16_lossy(&buf[..(len as usize).min(buf.len())]);
        names.push(name);
    }
    is_rich_format_names(&names)
}

/// 判断原始剪贴板格式名列表是否命中 C# `SenderEngine.IsRichContent` 的富文本集合。
///
/// 差异说明：Win32 `EnumClipboardFormats` 会列出 OLE 内部持久化格式 `Ole Private Data`，
/// 而 C# 使用的是 WinForms `Clipboard.GetDataObject().GetFormats(false)`；后者在通过
/// `DataObject` 写入时会隐藏该内部格式（连同 `DataObject` 包装标记）。.NET
/// `Clipboard.SetImage` / `SetText` 产生的原始格式恰好同时包含二者，若一律把
/// `Ole Private Data` 当富文本，会导致 WinForms 设置的**普通图片**也被误判跳过（实测 S-I1）。
/// 因此：存在 `DataObject` 包装标记时忽略内部的 `Ole Private Data`；其余 RTF/Office
/// 精确名以及 `Art::`、`Microsoft Office` 前缀规则保持与 C# 一致。
fn is_rich_format_names(names: &[String]) -> bool {
    let has_data_object_wrapper = names
        .iter()
        .any(|name| name.eq_ignore_ascii_case("DataObject"));
    names.iter().any(|name| {
        if has_data_object_wrapper && name.eq_ignore_ascii_case("Ole Private Data") {
            return false;
        }
        RICH_FORMAT_NAMES
            .iter()
            .any(|rich| rich.eq_ignore_ascii_case(name))
            || ascii_prefix_matches(name, "Art::")
            || ascii_prefix_matches(name, "Microsoft Office")
    })
}

fn ascii_prefix_matches(name: &str, prefix: &str) -> bool {
    name.get(..prefix.len())
        .is_some_and(|head| head.eq_ignore_ascii_case(prefix))
}

/// 分配 `GMEM_MOVEABLE` HGLOBAL、`GlobalLock` 复制字节、`GlobalUnlock`；失败时释放已分配句柄。
/// 成功返回的句柄由调用方负责：`SetClipboardData` 成功即归系统所有，失败则 `GlobalFree`。
fn alloc_and_fill(format: u32, bytes: &[u8]) -> Result<HGLOBAL, PlatformError> {
    let alloc_len = bytes.len().max(1);
    let hglobal = unsafe { GlobalAlloc(GMEM_MOVEABLE, alloc_len) };
    if hglobal.is_null() {
        return Err(PlatformError::new(format!(
            "GlobalAlloc(格式 {format}，{} 字节) 失败：{}",
            bytes.len(),
            last_win32_error_text()
        )));
    }
    let ptr = unsafe { GlobalLock(hglobal) };
    if ptr.is_null() {
        let code = unsafe { GetLastError() };
        unsafe {
            GlobalFree(hglobal);
        }
        return Err(PlatformError::new(format!(
            "GlobalLock(格式 {format}) 失败：{}",
            win32_error_text(code)
        )));
    }
    if !bytes.is_empty() {
        unsafe {
            ptr::copy_nonoverlapping(bytes.as_ptr(), ptr as *mut u8, bytes.len());
        }
    }
    unsafe {
        GlobalUnlock(hglobal);
    }
    Ok(hglobal)
}

#[cfg(test)]
mod tests {
    //! 纯逻辑单测：不触碰剪贴板、不创建窗口（`ClipboardIo.hwnd` 为 NULL，只在 plan_write 里不会用到）。
    use super::*;

    const FAKE_PNG_FORMAT: u32 = 0xC100;

    fn io() -> ClipboardIo {
        ClipboardIo {
            hwnd: ptr::null_mut(),
            png_format: FAKE_PNG_FORMAT,
        }
    }

    fn rgba(w: u32, h: u32, data: Vec<u8>) -> RgbaImage {
        RgbaImage::new(w, h, data)
    }

    fn png_bytes_from_entries(entries: &[(u32, Vec<u8>)]) -> Vec<u8> {
        entries
            .iter()
            .find(|(format, _)| *format == FAKE_PNG_FORMAT)
            .map(|(_, bytes)| bytes.clone())
            .expect("PNG entry")
    }

    fn decode_utf16_entry(bytes: &[u8]) -> String {
        let units: Vec<u16> = bytes
            .chunks_exact(2)
            .map(|chunk| u16::from_le_bytes([chunk[0], chunk[1]]))
            .take_while(|&unit| unit != 0)
            .collect();
        String::from_utf16(&units).expect("valid UTF-16")
    }

    #[test]
    fn utf16_text_is_nul_terminated_little_endian() {
        let bytes = encode_utf16_text("A中😀").unwrap();
        let mut expected = Vec::new();
        for unit in "A中😀".encode_utf16() {
            expected.extend_from_slice(&unit.to_le_bytes());
        }
        expected.extend_from_slice(&[0, 0]);
        assert_eq!(bytes, expected);
        // 代理对保持原样：😀 = D83D DE00。
        assert_eq!(&bytes[4..8], &[0x3D, 0xD8, 0x00, 0xDE]);
        assert_eq!(encode_utf16_text("").unwrap(), vec![0, 0]);
    }

    #[test]
    fn png_encode_decode_roundtrip_keeps_alpha_and_original() {
        let img = rgba(
            2,
            2,
            vec![
                255, 0, 0, 0, 0, 255, 0, 128, 0, 0, 255, 255, 255, 255, 255, 255,
            ],
        );
        let png = encode_png(&img).expect("encode png");
        assert!(png.starts_with(&PNG_SIGNATURE));
        let payload = decode_png_payload(png.clone()).expect("decode png");
        assert_eq!(payload.pixels, img);
        assert!(payload.has_alpha);
        let original = payload.original.expect("original");
        assert_eq!(original.format, EncodedImageFormat::Png);
        assert_eq!(original.bytes, png);
    }

    #[test]
    fn png_encode_decode_opaque_sets_has_alpha_false() {
        let img = rgba(1, 1, vec![1, 2, 3, 255]);
        let png = encode_png(&img).unwrap();
        let payload = decode_png_payload(png).unwrap();
        assert_eq!(payload.pixels, img);
        assert!(!payload.has_alpha);
        assert_eq!(payload.original.unwrap().format, EncodedImageFormat::Png);
    }

    #[test]
    fn png_decode_rejects_garbage_and_truncated() {
        assert!(decode_png_payload(vec![0, 1, 2, 3]).is_err());
        let png = encode_png(&rgba(2, 2, vec![0; 16])).unwrap();
        assert!(decode_png_payload(png[..png.len() / 2].to_vec()).is_err());
    }

    #[test]
    fn encode_png_rejects_invalid_pixels() {
        assert!(encode_png(&rgba(0, 1, vec![])).is_none());
        assert!(encode_png(&rgba(2, 1, vec![0; 4])).is_none()); // 数据长度与尺寸不符
    }

    #[test]
    fn plan_envelope_none_is_text_only() {
        let (entries, wrote_native) = io()
            .plan_write(&ClipboardWrite::Envelope {
                text: "hi".to_string(),
                native: None,
            })
            .unwrap();
        assert!(!wrote_native);
        assert_eq!(entries.len(), 1);
        assert_eq!(entries[0].0, CF_UNICODETEXT);
        assert_eq!(entries[0].1, vec![b'h', 0, b'i', 0, 0, 0]);
    }

    #[test]
    fn plan_envelope_with_native_text_writes_only_envelope_text() {
        let (entries, wrote_native) = io()
            .plan_write(&ClipboardWrite::Envelope {
                text: "envelope".to_string(),
                native: Some(NativeClipboard::Text("native".to_string())),
            })
            .unwrap();
        assert!(!wrote_native);
        assert_eq!(entries.len(), 1);
        assert_eq!(entries[0].0, CF_UNICODETEXT);
        assert_eq!(decode_utf16_entry(&entries[0].1), "envelope");
    }

    #[test]
    fn plan_native_text_marks_wrote_native() {
        let (entries, wrote_native) = io()
            .plan_write(&ClipboardWrite::Native(NativeClipboard::Text(
                "native 文本 😀".to_string(),
            )))
            .unwrap();
        assert!(wrote_native);
        assert_eq!(entries.len(), 1);
        assert_eq!(entries[0].0, CF_UNICODETEXT);
        assert_eq!(decode_utf16_entry(&entries[0].1), "native 文本 😀");
    }

    #[test]
    fn plan_files_and_envelope_files_coexist_with_text() {
        let paths = vec![
            PathBuf::from(r"C:\a b\测试.txt"),
            PathBuf::from(r"C:\second"),
        ];
        let (entries, wrote_native) = io()
            .plan_write(&ClipboardWrite::Native(NativeClipboard::Files {
                paths: paths.clone(),
            }))
            .unwrap();
        assert!(wrote_native);
        assert_eq!(entries.len(), 1);
        assert_eq!(entries[0].0, CF_HDROP);
        let (entries, wrote_native) = io()
            .plan_write(&ClipboardWrite::Envelope {
                text: "信封".to_string(),
                native: Some(NativeClipboard::Files { paths }),
            })
            .unwrap();
        assert!(wrote_native);
        assert_eq!(
            entries
                .iter()
                .map(|(format, _)| *format)
                .collect::<Vec<_>>(),
            vec![CF_HDROP, CF_UNICODETEXT]
        );
        assert_eq!(decode_utf16_entry(&entries[1].1), "信封");
    }

    #[test]
    fn plan_transparent_image_writes_dibv5_then_png() {
        let pixels = rgba(2, 1, vec![255, 0, 0, 0, 0, 0, 255, 255]);
        let payload = ImagePayload {
            pixels: pixels.clone(),
            original: None,
            has_alpha: true,
        };
        let (entries, wrote_native) = io()
            .plan_write(&ClipboardWrite::Native(NativeClipboard::Image {
                payload,
                add_file: None,
            }))
            .unwrap();
        assert!(wrote_native);
        assert_eq!(
            entries
                .iter()
                .map(|(format, _)| *format)
                .collect::<Vec<_>>(),
            vec![CF_DIBV5, FAKE_PNG_FORMAT]
        );
        assert_eq!(
            u32::from_le_bytes(entries[0].1[0..4].try_into().unwrap()),
            124
        );
        assert!(png_bytes_from_entries(&entries).starts_with(&PNG_SIGNATURE));
        let decoded = decode_dib_payload(entries[0].1.clone()).unwrap();
        assert_eq!(decoded.pixels, pixels);
        assert!(decoded.has_alpha);
        assert_eq!(decoded.original.unwrap().format, EncodedImageFormat::Other);
    }

    #[test]
    fn plan_opaque_image_writes_dib_only_and_add_file_appends_hdrop() {
        let pixels = rgba(1, 1, vec![10, 20, 30, 255]);
        let payload = ImagePayload {
            pixels: pixels.clone(),
            original: None,
            has_alpha: false,
        };
        let (entries, wrote_native) = io()
            .plan_write(&ClipboardWrite::Native(NativeClipboard::Image {
                payload,
                add_file: None,
            }))
            .unwrap();
        assert!(wrote_native);
        assert_eq!(entries.len(), 1);
        assert_eq!(entries[0].0, CF_DIB);
        assert_eq!(
            u32::from_le_bytes(entries[0].1[0..4].try_into().unwrap()),
            40
        );

        let payload = ImagePayload {
            pixels,
            original: None,
            has_alpha: false,
        };
        let (entries, wrote_native) = io()
            .plan_write(&ClipboardWrite::Envelope {
                text: "cap".to_string(),
                native: Some(NativeClipboard::Image {
                    payload,
                    add_file: Some(PathBuf::from(r"C:\pic.png")),
                }),
            })
            .unwrap();
        assert!(wrote_native);
        assert_eq!(
            entries
                .iter()
                .map(|(format, _)| *format)
                .collect::<Vec<_>>(),
            vec![CF_DIB, CF_HDROP, CF_UNICODETEXT]
        );
    }

    #[test]
    fn plan_transparent_image_reuses_original_png_bytes() {
        let pixels = rgba(1, 1, vec![1, 2, 3, 128]);
        let mut original_png = PNG_SIGNATURE.to_vec();
        original_png.extend_from_slice(b"original-png-bytes-not-reencoded");
        let payload = ImagePayload {
            pixels,
            original: Some(EncodedImage {
                format: EncodedImageFormat::Png,
                bytes: original_png.clone(),
            }),
            has_alpha: true,
        };
        let (entries, _) = io()
            .plan_write(&ClipboardWrite::Native(NativeClipboard::Image {
                payload,
                add_file: None,
            }))
            .unwrap();
        assert_eq!(png_bytes_from_entries(&entries), original_png);
    }

    #[test]
    fn plan_transparent_image_with_non_png_original_reencodes_png() {
        let pixels = rgba(1, 1, vec![1, 2, 3, 128]);
        let payload = ImagePayload {
            pixels: pixels.clone(),
            original: Some(EncodedImage {
                format: EncodedImageFormat::Other,
                bytes: vec![1, 2, 3],
            }),
            has_alpha: true,
        };
        let (entries, _) = io()
            .plan_write(&ClipboardWrite::Native(NativeClipboard::Image {
                payload,
                add_file: None,
            }))
            .unwrap();
        assert_eq!(entries[0].0, CF_DIBV5);
        let png = png_bytes_from_entries(&entries);
        assert!(png.starts_with(&PNG_SIGNATURE));
        assert_eq!(decode_png_payload(png).unwrap().pixels, pixels);
    }

    #[test]
    fn plan_image_with_all_opaque_pixels_but_has_alpha_flag_true_still_gets_v5() {
        // has_alpha=true（信封声明有透明通道）→ 即便当前像素全不透明也走 DIBV5，保留声明。
        let payload = ImagePayload {
            pixels: rgba(1, 1, vec![1, 2, 3, 255]),
            original: None,
            has_alpha: true,
        };
        let (entries, _) = io()
            .plan_write(&ClipboardWrite::Native(NativeClipboard::Image {
                payload,
                add_file: None,
            }))
            .unwrap();
        assert_eq!(entries[0].0, CF_DIBV5);
        assert_eq!(entries[1].0, FAKE_PNG_FORMAT);
    }

    #[test]
    fn rich_format_detection_matches_rich_content_rules() {
        let names = |items: &[&str]| items.iter().map(|s| s.to_string()).collect::<Vec<_>>();

        assert!(!is_rich_format_names(&[]));
        // WinForms SetText/SetImage 的原始格式带 DataObject + Ole Private Data 包装，但不应视为富文本。
        assert!(!is_rich_format_names(&names(&[
            "DataObject",
            "Ole Private Data",
            "UnicodeText",
        ])));
        assert!(!is_rich_format_names(&names(&[
            "DataObject",
            "Ole Private Data",
            "System.Drawing.Bitmap",
            "Bitmap",
        ])));
        // 没有 DataObject 包装时，PRD 列出的 Ole Private Data 仍按富文本处理。
        assert!(is_rich_format_names(&names(&["Ole Private Data"])));
        for rich in RICH_FORMAT_NAMES {
            assert!(
                is_rich_format_names(&names(&[rich])),
                "missing exact rich format: {rich}"
            );
        }
        assert!(is_rich_format_names(&names(&["rich text format"])));
        assert!(is_rich_format_names(&names(&["art::shapes"])));
        assert!(is_rich_format_names(&names(&["Microsoft Office Word"])));
        assert!(is_rich_format_names(&names(&[
            "DataObject",
            "Ole Private Data",
            "Microsoft Office Excel",
        ])));
        assert!(!is_rich_format_names(&names(&["Microsoft Excel"])));
        assert!(!is_rich_format_names(&names(&["Artifacts"])));
        assert!(!is_rich_format_names(&names(&["my Art:: shapes"])));
    }
}
