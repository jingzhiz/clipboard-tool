# 剪贴桥 Tauri 2 · 核心开发 API（DEV_API）

> 状态：2027-01-01 与 `desktop/src-tauri/crates/clip-core/src/**`、`clip-platform-*/src/**` 的实现对齐（含 UX V3 异步准备、Windows 延迟渲染信封与读取后原生还原、可停止分块与最近接收读模型；口径见 [`UX_V3_DRAFT.md`](UX_V3_DRAFT.md)）。本文是 `clip-core` 稳定导出面的索引；逐字段文档以源码注释与 `cargo doc -p clip-core --no-deps` 为准。壳层只通过 `clip_core::*` 与 `clip_desktop_lib` 内部适配层交互。

## 1. Crate 分层与职责

| crate | 位置 | 职责 | 平台依赖 |
| --- | --- | --- | --- |
| `clip-core` | `desktop/src-tauri/crates/clip-core` | 协议编解码、组装校验、ZIP 安全解压/打包、图片编解码、设置、路径、格式化、收发状态机、平台 trait | 无（可在 Windows/macOS/Linux 编译测试） |
| `clip-platform-windows` | `desktop/src-tauri/crates/clip-platform-windows` | Win32 隐藏窗口剪贴板监听、CF_HDROP / CF_DIB(V5) / PNG / CF_UNICODETEXT 读写、富文本格式预扫描 | `cfg(windows)` 下 `windows-sys 0.101`；其他平台空壳 |
| `clip-platform-macos` | `desktop/src-tauri/crates/clip-platform-macos` | AppKit `NSPasteboard` 主线程桥、图片/文本/文件计划、通知封装；**Beta，仅类型检查过，无真机证据** | `objc2*` 仅 macOS；图像/计划纯逻辑可跨平台单测 |
| `clip-desktop` | `desktop/src-tauri` | Tauri 2 壳层：三窗口、托盘、`actor` 引擎线程、IPC、日志、单实例、自启、退出 | 仅通过 `ClipboardPlatform` 接入平台层 |

依赖方向：`clip-platform-* → clip-core`；`clip-desktop → clip-core + 当前目标的 clip-platform-*`。`clip-core` **不依赖 Tauri**，测试不要求桌面或剪贴板。

## 2. 对外导出总览

`clip_core::*` 重导出 `lib.rs` 中的以下类型/函数；子模块保持公开，可按 `clip_core::archive::…` 等路径访问额外项目（例如 `image::scaled_dimensions`、`paths::APP_DIR_NAME`、`settings::MIN_CHUNK_PAYLOAD_CHARS`）。

### 2.1 模型与平台接入（`model`）

- `ClipboardPlatform: Send + Sync + 'static`
  - `fn change_count(&self) -> Result<Seq, PlatformError>`
  - `fn read(&self, flags: ReadFlags) -> Result<Option<ClipboardSnapshot>, PlatformError>`
  - `fn write(&self, write: ClipboardWrite) -> Result<WriteReceipt, PlatformError>`
- `ClipboardSnapshot { sequence: Seq, content: ClipboardContent, rich_text: bool }`；`ClipboardContent::{FileList(Vec<PathBuf>), Image(ImagePayload), Text(String)}`。
- `ClipboardWrite::{Envelope { text, native: Option<NativeClipboard> }, Native(NativeClipboard)}`；`NativeClipboard::{Files { paths }, Image { payload, add_file }, Text(String)}`。
- `WriteReceipt { sequence: Seq, wrote_native: bool }`；`PlatformError { message, busy }`（`busy=true` 表示可重试的剪贴板占用/竞争）。
- `ImagePayload { pixels: RgbaImage, original: Option<EncodedImage>, has_alpha: bool }`；`RgbaImage::new(width, height, data)` 要求 `data.len() == width*height*4`，`is_valid()` 可检查。
- `ImageEncoding::{Auto, Png, Jpeg}`；`EncodedImageFormat::{Png, Jpeg, Tiff, Bmp, Gif, Webp, Other}`；`EncodedImage { format, bytes }`。
- 引擎事件/接口：`Clock`（`now() -> Instant`）、`SystemClock`、`SettingsHandle: Send + Sync`（`snapshot()/update()`，`SharedSettings` 实现）、`EventSink = Box<dyn FnMut(EngineEvent) + Send>`、`SendProgress`、`ReceiveProgress`、`CompletedSummary`、`EngineEvent`、`ToastLevel`。

平台层实现者需保证：回调/轮询只投递 `ActorMsg`，不在 UI 线程同步等待；`write` 返回的 `sequence` 是该次自写后的剪贴板计数，引擎据此忽略自身回声。Windows 的内部 OLE 包装格式见 §7；macOS 的 `MacClipboard` 需注入主线程 dispatcher（由 `clip-desktop` 的 `actor.rs` 完成）。

### 2.2 信封协议（`envelope`）

常量：`ENVELOPE_PREFIX = "@@XCB1|"`、`MAX_PARTS = 128`、`MAX_PAYLOAD_BYTES = 128 MiB`、`MAX_ENVELOPE_CHARS = 256 MiB`。

```rust
pub enum TransferKind { Files, Image, Text }
pub struct TransferPackage { pub kind: TransferKind, pub name: String, pub payload: Vec<u8> }
pub struct EnvelopePart {
    pub id: String, pub index: u32, pub total: u32, pub kind: TransferKind,
    pub name: String, pub payload_hash: String, pub original_size: u64,
    pub data: String, pub raw: String,
}
pub fn try_parse(text: &str) -> Result<EnvelopePart, EnvelopeError>;
pub fn looks_like_envelope(text: &str) -> bool;
pub fn encode_parts(package: &TransferPackage, max_payload_chars: usize) -> Result<Vec<String>, EnvelopeError>;
pub fn encode_parts_with_threshold(package: &TransferPackage, threshold_chars: usize, max_payload_chars: usize) -> Result<Vec<String>, EnvelopeError>;
pub fn encode_parts_with_id(package: &TransferPackage, id: &str, threshold_chars: usize, max_payload_chars: usize) -> Result<Vec<String>, EnvelopeError>;
```

- 编码：payload 先 gzip，再 base64url（无填充）分块；`T` 为 `F/I/T`，`SM` 是未压缩 payload 的小写 SHA-256，`SZ` 是未压缩字节数。`threshold_chars` 是触发分块的单块信封字符阈值（0 表示不分块）；`max_payload_chars` 限制每块 `D` 的字符数（0 表示不限）。返回按 `P=1..N` 排列的完整 ASCII 单行信封。
- 解析：容忍通道插入的空白（删除 ASCII 空格/Tab/CR/LF 后解析）；严格校验字段顺序、前缀、ID（16 位小写 hex）、SHA-256 形式、数字、base64url 字母表和大小限制。`data` 的规范尾比特、gzip 完整性与长度/哈希在累加器完成阶段严格校验；与 1.0.0 旧协议的严格化差异见 `GOLDEN.md` §5.1。
- `is_envelope_id`、`validate_id`、`new_transfer_id`、`is_sha256_hex`、`envelope_char_len`、`EnvelopeError::is_format_error()` 为辅助接口。

### 2.3 组装与限长解压（`assembler`）

```rust
pub struct AssemblerLimits { pub max_sessions: usize, pub max_total_data_chars: usize }
pub struct AssemblyProgress {
    pub id: String, pub name: String, pub received_parts: u32, pub total_parts: u32,
    pub missing_parts: Vec<u32>, pub last_update: Instant,
}
pub struct AssemblyResult {
    pub id: String, pub complete: bool, pub duplicate_part: bool,
    pub received_parts: u32, pub total_parts: u32, pub package: Option<TransferPackage>,
}
pub struct EnvelopeAssembler { /* private */ }
impl EnvelopeAssembler {
    pub fn new() -> Self;
    pub fn with_limits(limits: AssemblerLimits) -> Self;
    pub fn add_part(&mut self, part: EnvelopePart) -> Result<AssemblyResult, EnvelopeError>;
    pub fn add_envelope_text(&mut self, text: &str) -> Result<AssemblyResult, EnvelopeError>;
    pub fn try_get_progress(&self, id: &str) -> Option<AssemblyProgress>;
    pub fn in_progress_sessions(&self) -> Vec<AssemblyProgress>;
    pub fn session_count(&self) -> usize;
    pub fn buffered_chars(&self) -> usize;
    pub fn reset(&mut self);
}
```

- `add_part` 对同一 ID 的多块累加（允许乱序、重复、冲突检测）；`complete` 只有在完成全部 `N` 块且 gzip/base64/SHA-256/`SZ` 校验全部通过后才为 `true`，此时 `package` 含原始 payload。完成后重复投递原块不重复产出。进度结构可用 `missing_text()` / `is_stalled_at(now, stall_warn_ms)` 生成提示。
- `AssemblerLimits` 默认最多 64 个并发会话、总 `D` 缓冲 512 MiB（`max_total_data_chars`）；超限返回错误而不是静默截断；解压输出另有 gzip 校验与 `SZ` 上限保护。

### 2.4 ZIP 打包与安全解压（`archive`）

```rust
pub const MAX_EXTRACT_BYTES: u64 = 512 * 1024 * 1024;
pub const MAX_EXTRACT_ENTRIES: usize = 200_000;
pub const MAX_SEGMENT_LENGTH: usize = 255;
pub const RISKY_EXTENSIONS: &[&str]; // 与 1.0.0 协议相同的 29 项

pub struct ExtractLimits { pub max_total_bytes: u64, pub max_entries: usize, pub max_segment_length: usize }
pub struct PackOutput { pub zip: Vec<u8>, pub display_name: String, pub total_bytes: u64, pub top_level_names: Vec<String> }
pub struct ExtractResult { pub top_level_paths: Vec<PathBuf>, pub total_bytes: u64, pub entry_count: usize }

pub fn pack_paths(paths: &[PathBuf]) -> Result<PackOutput, ArchiveError>;
pub fn extract_zip(zip_bytes: &[u8], dest_dir: &Path, limits: &ExtractLimits) -> Result<ExtractResult, ArchiveError>;
pub fn normalize_entry_path(raw: &str, limits: &ExtractLimits) -> Result<Option<NormalizedEntry>, ArchiveError>;
pub fn is_risky_file_name(name: &str) -> bool;
pub fn contains_executable_paths(paths: &[PathBuf]) -> bool;
pub fn contains_executable_entries(zip_bytes: &[u8]) -> Result<bool, ArchiveError>;
pub fn zip_top_level_names(zip_bytes: &[u8]) -> Result<Vec<String>, ArchiveError>;
pub fn estimate_zip_extract_size(zip_bytes: &[u8]) -> Result<u64, ArchiveError>;
pub fn paths_total_size(paths: &[PathBuf]) -> Result<u64, ArchiveError>;
```

- `pack_paths` 把文件/目录按 ZIP（deflate）打包，重名顶层项自动加 `" (2)"` 等后缀；`display_name` 单项为基名、多项为 `"{N} 项"`；`paths_total_size` 是打包前总字节数，供自动打包上限判断。
- `extract_zip` 拒绝绝对路径、`..`、盘符/ADS 冒号、Windows 非法字符/保留设备名、段尾空格或点、超长段、符号链接或非普通文件条目、加密条目、条目数/总大小超限，并拒绝写穿目标目录内已有的符号链接。同路径普通文件可覆盖。失败时可能留有部分文件，调用方应每次使用全新目标目录并在失败时清理。
- **Windows 路径约定**：`ExtractResult.top_level_paths` 及所有对外返回路径都是普通绝对路径（不带 `\\?\` 前缀）；内部 canonicalize 仅用于越界校验和落盘。修复了 verbatim 路径导致 .NET `Clipboard.GetFileDropList()` 返回空的历史问题。
- 风险扩展名按文件名末扩展名（忽略大小写，过滤末尾空格/点）匹配；`contains_executable_entries` 同时检查 zip 内条目路径。

### 2.5 图片（`image`）

```rust
pub fn encode_image(pixels: &RgbaImage, encoding: ImageEncoding, jpeg_quality: i32, max_dimension: u32) -> Result<EncodedImage, ImageError>;
pub fn encode_payload(payload: &ImagePayload, encoding: ImageEncoding, jpeg_quality: i32, max_dimension: u32) -> Result<EncodedImage, ImageError>;
pub fn encode_payload_with_settings(payload: &ImagePayload, settings: &AppSettings) -> Result<EncodedImage, ImageError>;
pub fn decode_image(bytes: &[u8]) -> Result<ImagePayload, ImageError>;
pub fn has_transparent_pixels(pixels: &RgbaImage) -> bool;
pub fn extension_for_format(format: EncodedImageFormat) -> &'static str;
pub fn sniff_image_extension(bytes: &[u8]) -> &'static str;
pub fn build_image_name(extension: &str) -> String;
pub fn build_image_name_at(extension: &str, local_time: DateTime<Local>) -> String;
pub fn sanitize_image_file_name(name: &str, extension: &str) -> String;
```

- `Auto`：有全透明像素→PNG，否则 JPEG；`Png`/`Jpeg` 强制格式。`max_dimension=0` 不缩放，否则等比缩至最长边不超过该值；JPEG 质量夹取 40–100。
- `encode_payload` 优先复用 `payload.original`（当其格式与目标一致且字节合法）；否则由 RGBA 重新编码。`decode_image` 支持 png/jpeg/tiff/bmp/gif/webp，限制尺寸 65535 与分配 512 MiB；解码结果保留原字节与 `has_alpha`。
- `build_image_name` 生成 `截图_yyyyMMdd_HHmmss.<ext>` 风格文件名；`sanitize_image_file_name` 清理非法字符、去尾点/空格并避开 Windows 保留名，保证有扩展名。

### 2.6 设置（`settings`）

- 常量：`MODE_SENDER="sender"`、`MODE_RECEIVER="receiver"`、`CHARS_PER_MEGABYTE=1_048_576`、`MAX_CHUNK_PAYLOAD_CHARS=20 MiB`、`MIN_CHUNK_PAYLOAD_CHARS=10_000`、`RETENTION_CHOICES=[3,7,30]`。
- `AppSettings`（17 字段，serde snake_case JSON）：`mode, auto_pack_files, auto_pack_images, image_encoding, jpeg_quality (40–100), max_image_dimension (0–16384), max_auto_pack_megabytes (1–1024), chunking_enabled, chunk_threshold_megabytes (1–100), chunk_payload_chars (10000–20971520), chunk_interval_ms (200–5000), text_only_clipboard_write, restore_native_after_send, auto_restore_on_receive, receive_retention_days (3/7/30), auto_start, allow_executable_paste`。默认见 `AppSettings::default()`（与前端 `DEFAULTS` 对应；`max_auto_pack_megabytes=50`、`chunk_threshold_megabytes=25`、`chunk_payload_chars=5_242_880`）。无阈值字段的旧格式文件若每块仍是历史默认（5 MiB / 1,000,000 / 300,000），迁移到当前 5 MiB；`normalize()` 将自动打包上限夹取到 1..=1024。
- `AppSettings::normalize()/normalize_in_place()` 夹取/回落非法值；`image_encoding_enum()`；`to_json_string()`。
- `parse_settings_bytes(&[u8]) -> Result<AppSettings, SettingsParseError>` 接受 UTF-8 BOM、未知字段忽略、缺字段取默认、严格类型（个别数字字段接受整数值浮点）；**不实现 `Deserialize`**，壳层经此函数解析 IPC JSON。
- `SettingsStore::new(path)`：`load()`、`load_report()`、`load_or_init()`、`initialize()`、`save(&AppSettings) -> Result<AppSettings, SettingsError>`。保存归一化后原子写（临时文件+替换）；损坏文件先备份再回退默认（`SettingsLoad` 记录状态）；首次迁移前备份旧 `settings.json`。`with_default_path()` 使用 `settings_path()`。
- `SharedSettings::new(settings)`：`snapshot()`、`update(settings)`；实现 `SettingsHandle`，供两引擎读取内存中的最新权威设置。

### 2.7 路径与格式化（`paths` / `format`）

- `data_dir()`：`CLIPBOARD_BRIDGE_DATA`（非空）优先；Windows `%LOCALAPPDATA%\ClipboardBridge`；macOS `~/Library/Application Support/ClipboardBridge`；其他平台默认 `$HOME/.local/share/ClipboardBridge`（本地测试可显式覆盖）。
- `data_dir_from_override(Option<&str>)`、`default_data_dir()`、`data_dir()`；`settings_path()` / `received_dir()` / `logs_dir()` / `log_path()` 及对应 `*_in(data_dir)`；`ensure_directories()` / `ensure_directories_in(data_dir)`。目录布局 `<data>/settings.json`、`<data>/Received/`、`<data>/logs/bridge.log`；`DATA_DIR_ENV` 为 `CLIPBOARD_BRIDGE_DATA`。
- `format_decimal(value, decimals)` 四舍五入（half away from zero，保持 1.0.0 的显示语义）；`format_bytes(bytes)`；`kilo_from_chars(chars)`；`envelope_size(chars)`；`clamp_text(text, max_chars)` 按字符截断并追加省略号。

### 2.8 收发状态机（`sender` / `receiver`）

两个引擎都是同步、确定性、可注入时钟的状态机；壳层 actor 负责驱动 `tick(now)`、读取快照、调用平台写回与转发事件。

```rust
// sender.rs
pub struct SenderEngine { /* private */ }
impl SenderEngine {
    pub fn new(platform: Arc<dyn ClipboardPlatform>, settings: Arc<dyn SettingsHandle>, clock: Arc<dyn Clock>, events: EventSink) -> Self;
    pub fn with_data_dir(platform: Arc<dyn ClipboardPlatform>, settings: Arc<dyn SettingsHandle>, clock: Arc<dyn Clock>, events: EventSink, data_dir: PathBuf) -> Self;
    pub fn on_clipboard_snapshot(&mut self, snapshot: ClipboardSnapshot);
    pub fn on_deferred_render(&mut self, sequence: u64);
    pub fn tick(&mut self, now: Instant);
    pub fn notify_external_change(&mut self) -> bool;
    pub fn resend_last(&mut self) -> bool;
    pub fn stop_sending(&mut self) -> bool;
    pub fn cancel(&mut self);
    pub fn is_sending(&self) -> bool;
    pub fn has_last_job(&self) -> bool;
    pub fn current_progress(&self) -> Option<SendProgress>;
    // 其他只读访问：last_job_name/parts/kind、last_own_sequence、is_restore_pending、queued_jobs、data_dir
}

// receiver.rs
pub struct ReceiverEngine { /* private */ }
impl ReceiverEngine {
    pub fn new(platform: Arc<dyn ClipboardPlatform>, settings: Arc<dyn SettingsHandle>, clock: Arc<dyn Clock>, events: EventSink, data_dir: PathBuf) -> Self;
    pub fn on_text_snapshot(&mut self, snapshot: ClipboardSnapshot);
    pub fn tick(&mut self, now: Instant);
    pub fn paste_latest(&mut self) -> bool;
    pub fn cleanup_old_received(&mut self, force: bool);
    pub fn has_in_progress(&self) -> bool;
    pub fn in_progress_sessions(&self) -> Vec<AssemblyProgress>;
    pub fn progress_for(&self, id: &str) -> Option<AssemblyProgress>;
    pub fn published_progress(&self) -> Option<&ReceiveProgress>;
    pub fn has_completed(&self) -> bool;
    pub fn latest(&self) -> Option<&CompletedTransfer>;
    pub fn recent_transfers(&self) -> &VecDeque<CompletedTransfer>;
    pub fn recent_entries(&self) -> Vec<RecentEntry>;
    pub fn received_dir(&self) -> PathBuf;
    pub fn last_own_sequence(&self) -> Option<u64>;
    pub fn is_restore_pending(&self) -> bool;
    pub fn set_stall_warn_ms(&mut self, ms: u64);
}
```

发送端关键行为：后台准备期间不改剪贴板；纯文本不改写。Windows 默认走延迟渲染纯文本信封（`ClipboardWrite::Envelope { text, native: None }`）：`ClipboardPlatform::take_deferred_render_seq()` 取得系统在首个读取材料化时产生的序列号，actor 调 `SenderEngine::on_deferred_render(sequence)`；引擎把该序号认作自己的写入，把还原期限缩短到 `DEFERRED_RESTORE_GRACE_MS=100`，到期后一次写回 `ClipboardWrite::Native(Files/Image)`，无人读取时按 `NATIVE_RESTORE_DELAY_MS=1500` 保底。多块的每一块都走该路径，最后一块完成或 `stop_sending()` 后安排还原；`notify_external_change()` 返回是否丢弃了在途准备，壳层据此只收起 loading/progress Toast。`chunk_threshold_megabytes` 触发分块，`chunk_interval_ms` 节拍写入；`stop_sending()` 保留可重发任务；连续写失败 3 次停止；`text_only_clipboard_write` / `restore_native_after_send` 仍保留在设置 JSON，但界面不暴露且加载时按平台归一：Windows `true,true`，macOS `false,false`（Beta 原生优先并存，无延迟 promise）。接收端关键行为：仅接收端处理 `T=T`/`T=I`/`T=F` 信封；组装校验后落盘/写回，风险扩展名默认拒绝自动写回；自动还原前过滤已存在文件；保留最近 10 次记录与最近 64 个已处理 ID（防重复落盘）；每 15 s 停滞告警，300 s 清理陈旧进度，600 s 清理过期接收目录；`recent_entries()` 读模型返回已写回/仅保存/缺块行（停滞前不显示活跃传输）；重复完整信封不新增目录，安静约 2 s 后允许静默还原原生内容。

### 2.9 平台层摘要

- **Windows**：`clip_platform_windows::WindowsClipboard::new(on_change)` 启动隐藏窗口/worker；`ClipboardPlatform` 实现；`shutdown()` 停止消息循环。`scan_rich_text()` 识别 RTF/Office 富文本格式；OLE/WinForms 自动附带的 `DataObject`+`Ole Private Data` 包装不算富文本（详见 `worker.rs` 与 `WINDOWS_RICH_TEXT` 注释）。支持 CF_HDROP 文件列表、CF_DIB(V5)/PNG 图片、Unicode 文本和只写文本信封。仅信封、无原生格式的写入使用延迟渲染：`SetClipboardData(CF_UNICODETEXT, NULL)`，`WM_RENDERFORMAT` 首次读取时由 `render_deferred_text()` 实物化并发布新序列号；`WM_RENDERALLFORMATS` 按系统要求先 `OpenClipboard` 并核对 owner；`WM_DESTROYCLIPBOARD` 或新写入会清掉未交付的字节。原生优先并存写入仍走立即写路径。
- **macOS（Beta）**：`clip_platform_macos::MacClipboard::new(dispatch)`，`dispatch` 必须把闭包排队到主线程（app 用 `AppHandle::run_on_main_thread`）；从主线程同步调用 trait 会返回 `PlatformError`。`notify` 封装 `UNUserNotificationCenter`，但当前 app 采用自绘 toast 降级。除纯逻辑单测外，**NSPasteboard 读写、通知权限、登录项、Dock 行为没有真机验证**；CI 仅证明能编译/打包。

## 3. 调用示例

```rust
use clip_core::{encode_parts, TransferKind, TransferPackage, try_parse, EnvelopeAssembler};
use std::sync::Arc;

let pkg = TransferPackage { kind: TransferKind::Text, name: String::new(), payload: "你好".as_bytes().to_vec() };
let parts = encode_parts(&pkg, 3 * 1024 * 1024)?;
let mut asm = EnvelopeAssembler::new();
let mut result = asm.add_envelope_text(&parts[0])?;
assert!(result.complete);
let out = result.package.take().unwrap();
assert_eq!(out.payload, pkg.payload);
```

错误类型：`EnvelopeError`（格式/校验/限制）、`ArchiveError`（IO/zip/路径/限制）、`ImageError`（解码/编码/尺寸）、`SettingsError`/`SettingsParseError`、`PlatformError`；都实现 `Display + Error`，壳层统一通过 `messageOf`/日志转成用户文案，不按错误文案做分支。

## 4. 测试与契约基线

- `cargo test -p clip-core`：库内 96 个单测（含延迟渲染材料化后 600 ms 宽限还原、多块延迟交接与停止还原、原生优先并存/每块原生、外部复制丢弃旧准备、停滞最近列表、接收端原生写回保护、平台托管新旧设置）+ `tests/golden.rs` 4 个 golden 集成测试。golden 细节与严格化差异见 `GOLDEN.md` §5.1。
- `cargo test --workspace`（Windows host）：`clip-core` 94 + golden 4 + `clip-desktop` 7（含托盘模式色图标）+ `clip-platform-macos` 24（纯逻辑）+ `clip-platform-windows` 34 = **163 passed**；2 个文档示例 `ignored`。macOS 目标需在 CI/真机验证。
- `qa/e2e-tauri.ps1`：真实 Windows 桌面 E2E，覆盖发送/接收、分块、图片、文件，并通过 `clip-core` 的 `qa_oracle` 示例完成 V2 协议往返核对；使用说明与最近一次结果见 `E2E_TAURI.md`。
- 协议/设置字段/UI 行为分别以 `PRD.md`、`TECH_PLAN.md`、`APP_IPC.md`、`UI_DESIGN.md`、`TEST_PLAN.md` 为准（设计文档中的旧实现路径为历史背景，当前代码仅在 `desktop/`）；实现与旧协议有意的安全收紧仅在 `GOLDEN.md` §5.1 登记，不静默修改 golden。
