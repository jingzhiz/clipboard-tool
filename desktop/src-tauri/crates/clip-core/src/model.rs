//! 平台无关的共享数据模型与 trait（被 app 与平台 crate 共同依赖，签名由 lead 冻结）。
//! 平台共享的数据契约；收发行为由 `sender` / `receiver` 及其测试定义。

use std::path::PathBuf;
use std::time::Instant;

use serde::{Deserialize, Serialize};

/// 系统剪贴板序列号（Win `GetClipboardSequenceNumber` / mac `changeCount`）；只做相等比较。
pub type Seq = u64;

#[derive(Clone, Copy, Debug, Default, PartialEq, Eq, Serialize, Deserialize)]
#[serde(default, rename_all = "camelCase")]
pub struct ReadFlags {
    pub files: bool,
    pub image: bool,
    pub text: bool,
}

impl ReadFlags {
    pub const ALL: ReadFlags = ReadFlags {
        files: true,
        image: true,
        text: true,
    };
    pub const FILES: ReadFlags = ReadFlags {
        files: true,
        image: false,
        text: false,
    };
    pub const NONE: ReadFlags = ReadFlags {
        files: false,
        image: false,
        text: false,
    };
}

#[derive(Clone, Copy, Debug, PartialEq, Eq, Serialize, Deserialize)]
#[serde(rename_all = "lowercase")]
pub enum ImageEncoding {
    Auto,
    Png,
    Jpeg,
}

#[derive(Clone, Copy, Debug, PartialEq, Eq)]
pub enum EncodedImageFormat {
    Png,
    Jpeg,
    Tiff,
    Bmp,
    Gif,
    Webp,
    Other,
}

#[derive(Clone, Debug)]
pub struct EncodedImage {
    pub format: EncodedImageFormat,
    pub bytes: Vec<u8>,
}

/// 简单拥有的 RGBA8 图像（data 长度必须为 width*height*4，行主序）。
#[derive(Clone, Debug, PartialEq, Eq)]
pub struct RgbaImage {
    pub width: u32,
    pub height: u32,
    pub data: Vec<u8>,
}

impl RgbaImage {
    pub fn new(width: u32, height: u32, data: Vec<u8>) -> Self {
        Self {
            width,
            height,
            data,
        }
    }

    pub fn stride(&self) -> usize {
        self.width as usize * 4
    }

    pub fn is_valid(&self) -> bool {
        self.data.len() == self.width as usize * self.height as usize * 4
    }
}

#[derive(Clone, Debug)]
pub struct ImagePayload {
    pub pixels: RgbaImage,
    pub original: Option<EncodedImage>,
    pub has_alpha: bool,
}

#[derive(Clone, Debug)]
pub enum ClipboardContent {
    FileList(Vec<PathBuf>),
    Image(ImagePayload),
    Text(String),
}

#[derive(Clone, Debug)]
pub struct ClipboardSnapshot {
    pub sequence: Seq,
    pub content: ClipboardContent,
    /// Windows：命中 RTF/Office 私有格式时为 true（平台预扫描格式名）；mac 未验证恒 false。
    pub rich_text: bool,
}

#[derive(Clone, Debug)]
pub enum NativeClipboard {
    Files {
        paths: Vec<PathBuf>,
    },
    Image {
        payload: ImagePayload,
        add_file: Option<PathBuf>,
    },
    Text(String),
}

#[derive(Clone, Debug)]
pub enum ClipboardWrite {
    Envelope {
        text: String,
        native: Option<NativeClipboard>,
    },
    Native(NativeClipboard),
}

#[derive(Clone, Copy, Debug, Default, PartialEq, Eq)]
pub struct WriteReceipt {
    pub sequence: Seq,
    pub wrote_native: bool,
}

#[derive(Clone, Debug)]
pub struct PlatformError {
    pub message: String,
    pub busy: bool,
}

impl PlatformError {
    pub fn new(message: impl Into<String>) -> Self {
        Self {
            message: message.into(),
            busy: false,
        }
    }

    pub fn busy(message: impl Into<String>) -> Self {
        Self {
            message: message.into(),
            busy: true,
        }
    }
}

impl std::fmt::Display for PlatformError {
    fn fmt(&self, f: &mut std::fmt::Formatter<'_>) -> std::fmt::Result {
        f.write_str(&self.message)
    }
}

impl std::error::Error for PlatformError {}

pub trait ClipboardPlatform: Send + Sync + 'static {
    fn change_count(&self) -> Result<Seq, PlatformError>;
    fn read(&self, flags: ReadFlags) -> Result<Option<ClipboardSnapshot>, PlatformError>;
    fn write(&self, write: ClipboardWrite) -> Result<WriteReceipt, PlatformError>;

    /// Take the sequence number produced when a deferred envelope representation was
    /// materialized by its first reader. Windows uses delayed rendering so the sender can
    /// restore the native clipboard right after the cross-network channel has read it.
    fn take_deferred_render_seq(&self) -> Option<Seq> {
        None
    }
}

#[derive(Clone, Copy, Debug, PartialEq, Eq, Serialize, Deserialize)]
#[serde(rename_all = "lowercase")]
pub enum ToastLevel {
    Info,
    Success,
    Warn,
    Error,
}

/// 发送端托盘 tooltip 用的进度（`Option` 的 `None` 表示清空）。
#[derive(Clone, Debug, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct SendProgress {
    pub name: String,
    pub index: u32,
    pub total: u32,
}

/// 接收进度浮窗载荷。
#[derive(Clone, Debug, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct ReceiveProgress {
    pub id: String,
    pub name: String,
    pub received: u32,
    pub total: u32,
    pub missing: Vec<u32>,
    pub stalled: bool,
}

/// 一个接收包完成后的摘要（仅发事件用，不含正文/路径列表）。
#[derive(Clone, Debug, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct CompletedSummary {
    pub id: String,
    pub name: String,
    /// "files" | "image" | "text"
    pub kind: String,
    pub saved: bool,
    pub restored: bool,
}

#[derive(Clone, Debug, Serialize, Deserialize, PartialEq, Eq)]
#[serde(rename_all = "camelCase")]
pub struct ToastAction {
    /// `stop-sending` | `open-settings` | `open-position` | `paste-received`
    pub action: String,
    pub label: String,
    pub target: String,
}

/// UX V3 structured toast. It contains no branding or end-name meta: the window itself
/// carries the sender/receiver colour. `update` asks the actor to reuse the current token so
/// "preparing → prepared / stopped" happens in place without a close-and-reopen flicker.
#[derive(Clone, Debug)]
pub struct ToastSpec {
    pub kind: String,
    pub level: ToastLevel,
    /// info | loading | prepared | progress | stopped | warning | success
    pub variant: String,
    pub title: String,
    pub body: String,
    pub note: String,
    pub index: Option<u32>,
    pub total: Option<u32>,
    pub action: Option<ToastAction>,
    pub duration_ms: u32,
    pub update: bool,
}

impl ToastSpec {
    /// A plain informational toast for the receiver (blue) window.
    pub fn info(title: impl Into<String>, body: impl Into<String>, duration_ms: u32) -> Self {
        Self {
            kind: "receiver".into(),
            level: ToastLevel::Info,
            variant: "info".into(),
            title: title.into(),
            body: body.into(),
            note: String::new(),
            index: None,
            total: None,
            action: None,
            duration_ms,
            update: false,
        }
    }
}

#[derive(Clone, Debug)]
pub enum EngineEvent {
    Toast(ToastSpec),
    /// None = 清空托盘状态
    SendProgress(Option<SendProgress>),
    /// None = 收起进度窗
    ReceiveProgress(Option<ReceiveProgress>),
    ReceiveCompleted(CompletedSummary),
    StateChanged,
}

pub trait Clock: Send + Sync {
    fn now(&self) -> Instant;
}

#[derive(Debug, Default)]
pub struct SystemClock;

impl Clock for SystemClock {
    fn now(&self) -> Instant {
        Instant::now()
    }
}

pub trait SettingsHandle: Send + Sync {
    fn snapshot(&self) -> crate::settings::AppSettings;
}

pub type EventSink = Box<dyn FnMut(EngineEvent) + Send + 'static>;
