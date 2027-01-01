//! 应用设置：默认值、逐字段归一、旧格式升级、原子持久化、线程安全句柄。
//!
//! 对齐 C# `AppSettings.cs` / `SettingsStore.cs` 与 TECH_PLAN §5.1。
//! 持久字段共 17 个（任务描述里的“18 个”为笔误）：JSON 键严格小写 camelCase。

use crate::model::{ImageEncoding, SettingsHandle};
use serde::Serialize;
use serde_json::Value;
use std::fs::{self, OpenOptions};
use std::io::Write;
use std::path::{Path, PathBuf};
use std::sync::atomic::{AtomicU64, Ordering};
use std::sync::RwLock;
use thiserror::Error;

pub const MODE_SENDER: &str = "sender";
pub const MODE_RECEIVER: &str = "receiver";
pub const CHARS_PER_MEGABYTE: i32 = 1024 * 1024;
pub const MAX_CHUNK_PAYLOAD_CHARS: i32 = 20 * 1024 * 1024;
pub const RETENTION_CHOICES: [i32; 3] = [3, 7, 30];
pub const MIN_CHUNK_PAYLOAD_CHARS: i32 = 10_000;

/// Windows can keep a text-only envelope as a delayed-render clipboard format and
/// restore the native file/image as soon as a reader materializes it. Other platforms
/// still use the native-first coexistence branch until they have an equivalent promise.
const TEXT_ONLY_CLIPBOARD_DEFAULT: bool = cfg!(target_os = "windows");

/// 合法的保留天数（C# `AppSettings.NormalizeRetentionDays`）。
pub fn normalize_retention_days(value: i32) -> i32 {
    if RETENTION_CHOICES.contains(&value) {
        value
    } else {
        3
    }
}

/// 应用设置（17 个持久字段）。字段名 camelCase 序列化，见 [`AppSettings::default`]。
#[derive(Clone, Debug, PartialEq, Eq, Serialize)]
#[serde(rename_all = "camelCase")]
pub struct AppSettings {
    /// `"sender"` 或 `"receiver"`。
    pub mode: String,
    pub auto_pack_files: bool,
    pub auto_pack_images: bool,
    /// `"auto"` / `"png"` / `"jpeg"`。
    pub image_encoding: String,
    pub jpeg_quality: i32,
    pub max_image_dimension: i32,
    pub max_auto_pack_megabytes: i32,
    pub chunking_enabled: bool,
    pub chunk_threshold_megabytes: i32,
    pub chunk_payload_chars: i32,
    pub chunk_interval_ms: i32,
    pub text_only_clipboard_write: bool,
    pub restore_native_after_send: bool,
    pub auto_restore_on_receive: bool,
    pub receive_retention_days: i32,
    pub auto_start: bool,
    pub allow_executable_paste: bool,
}

impl Default for AppSettings {
    fn default() -> Self {
        Self {
            mode: MODE_RECEIVER.to_string(),
            auto_pack_files: true,
            auto_pack_images: true,
            image_encoding: "auto".to_string(),
            jpeg_quality: 90,
            max_image_dimension: 0,
            max_auto_pack_megabytes: 50,
            chunking_enabled: true,
            chunk_threshold_megabytes: 25,
            chunk_payload_chars: 5 * 1024 * 1024,
            chunk_interval_ms: 300,
            // Windows: the cross-network channel consumes plain text, so keep a deferred
            // text-only envelope and restore native formats when it is first materialized.
            // macOS: native-first coexistence remains the working beta path for now.
            text_only_clipboard_write: TEXT_ONLY_CLIPBOARD_DEFAULT,
            restore_native_after_send: TEXT_ONLY_CLIPBOARD_DEFAULT,
            auto_restore_on_receive: true,
            receive_retention_days: 3,
            auto_start: false,
            allow_executable_paste: false,
        }
    }
}

impl AppSettings {
    /// 逐字段归一（越界夹取、非法枚举→默认、保留天数白名单）；返回新值，不改 self。
    pub fn normalize(&self) -> Self {
        let mut s = self.clone();
        if s.mode != MODE_SENDER && s.mode != MODE_RECEIVER {
            s.mode = MODE_RECEIVER.to_string();
        }
        if s.image_encoding != "auto" && s.image_encoding != "png" && s.image_encoding != "jpeg" {
            s.image_encoding = "auto".to_string();
        }
        s.jpeg_quality = s.jpeg_quality.clamp(40, 100);
        s.max_image_dimension = s.max_image_dimension.clamp(0, 16384);
        s.max_auto_pack_megabytes = s.max_auto_pack_megabytes.clamp(1, 1024);
        s.chunk_threshold_megabytes = s.chunk_threshold_megabytes.clamp(1, 100);
        s.chunk_payload_chars = s
            .chunk_payload_chars
            .clamp(MIN_CHUNK_PAYLOAD_CHARS, MAX_CHUNK_PAYLOAD_CHARS);
        s.chunk_interval_ms = s.chunk_interval_ms.clamp(200, 5000);
        s.receive_retention_days = normalize_retention_days(s.receive_retention_days);
        s
    }

    /// 原地归一。
    pub fn normalize_in_place(&mut self) {
        *self = self.normalize();
    }

    pub fn is_sender(&self) -> bool {
        self.mode == MODE_SENDER
    }

    pub fn is_receiver(&self) -> bool {
        self.mode == MODE_RECEIVER
    }

    /// 与旧 `ParseImageEncoding` 一致（忽略大小写；未知 → Auto）。
    pub fn image_encoding_enum(&self) -> ImageEncoding {
        if self.image_encoding.eq_ignore_ascii_case("png") {
            ImageEncoding::Png
        } else if self.image_encoding.eq_ignore_ascii_case("jpeg") {
            ImageEncoding::Jpeg
        } else {
            ImageEncoding::Auto
        }
    }

    /// 规范化后的紧凑 JSON（UTF-8，无 BOM，只含当前 17 个字段）。
    pub fn to_json_string(&self) -> String {
        serde_json::to_string(&self.normalize()).expect("AppSettings 序列化不会失败")
    }
}

/// 解析设置 JSON 的结构性错误（文件内容整体不可用 → 全部默认）。
#[derive(Debug, Clone, PartialEq, Eq, Error)]
pub enum SettingsParseError {
    #[error("设置文件不是有效的 UTF-8")]
    InvalidUtf8,
    #[error("设置文件不是有效的 JSON：{0}")]
    InvalidJson(String),
    #[error("设置文件的 JSON 根必须是对象")]
    NotObject,
}

type Obj = serde_json::Map<String, Value>;

fn get_string(obj: &Obj, key: &str) -> Option<String> {
    obj.get(key).and_then(Value::as_str).map(str::to_string)
}

fn get_bool(obj: &Obj, key: &str) -> Option<bool> {
    match obj.get(key)? {
        Value::Bool(b) => Some(*b),
        // .NET `DataContractJsonSerializer` 读取 bool 时接受 JSON 数字 0/1（C# 自己始终写 true/false）。
        // 手改或旧工具写出的 `"chunkingEnabled":0` 在 C# 里是 false，这里保持一致。
        Value::Number(n) => match n.as_i64() {
            Some(0) => Some(false),
            Some(1) => Some(true),
            _ => None,
        },
        _ => None,
    }
}

/// 仅接受整数值（不接受小数/字符串/布尔）；超出 i64 整数范围的数饱和到 i64::MIN/MAX。
fn get_int(obj: &Obj, key: &str) -> Option<i64> {
    match obj.get(key)? {
        Value::Number(n) => {
            if let Some(i) = n.as_i64() {
                Some(i)
            } else {
                n.as_u64()
                    .map(|u| i64::try_from(u).unwrap_or(i64::MAX))
                    .or_else(|| {
                        // 超出 u64 的整数字面量会被 serde_json 表示为 f64（例如 99999999999999999999）。
                        // 只接受数值上仍是整数的数，之后由 Normalize 夹取；90.5 这类真小数仍按类型错误处理。
                        n.as_f64()
                            .filter(|f| f.is_finite() && f.fract() == 0.0)
                            .map(|f| f as i64)
                    })
            }
        }
        _ => None,
    }
}

fn i32_sat(v: i64) -> i32 {
    v.clamp(i32::MIN as i64, i32::MAX as i64) as i32
}

/// 解析设置 JSON 字节：容忍 UTF-8 BOM；类型错误的字段回退该字段默认；未知字段忽略；
/// 依次执行 C# 的旧格式升级，再 `normalize()`。
pub fn parse_settings_bytes(bytes: &[u8]) -> Result<AppSettings, SettingsParseError> {
    let bytes = bytes.strip_prefix(&[0xEF, 0xBB, 0xBF]).unwrap_or(bytes);
    let text = std::str::from_utf8(bytes).map_err(|_| SettingsParseError::InvalidUtf8)?;
    let value: Value =
        serde_json::from_str(text).map_err(|e| SettingsParseError::InvalidJson(e.to_string()))?;
    let Value::Object(obj) = value else {
        return Err(SettingsParseError::NotObject);
    };

    let mut s = AppSettings::default();
    if let Some(v) = get_string(&obj, "mode") {
        s.mode = v;
    }
    if let Some(v) = get_bool(&obj, "autoPackFiles") {
        s.auto_pack_files = v;
    }
    if let Some(v) = get_bool(&obj, "autoPackImages") {
        s.auto_pack_images = v;
    }
    if let Some(v) = get_string(&obj, "imageEncoding") {
        s.image_encoding = v;
    }
    if let Some(v) = get_int(&obj, "jpegQuality") {
        s.jpeg_quality = i32_sat(v);
    }
    if let Some(v) = get_int(&obj, "maxImageDimension") {
        s.max_image_dimension = i32_sat(v);
    }
    if let Some(v) = get_int(&obj, "maxAutoPackMegabytes") {
        s.max_auto_pack_megabytes = i32_sat(v);
    }
    if let Some(v) = get_bool(&obj, "chunkingEnabled") {
        s.chunking_enabled = v;
    }
    if let Some(v) = get_int(&obj, "chunkThresholdMegabytes") {
        s.chunk_threshold_megabytes = i32_sat(v);
    }
    if let Some(v) = get_int(&obj, "chunkPayloadChars") {
        s.chunk_payload_chars = i32_sat(v);
    }
    if let Some(v) = get_int(&obj, "chunkIntervalMs") {
        s.chunk_interval_ms = i32_sat(v);
    }
    // These two internal flags were briefly persisted by experimental UX V3 builds.
    // Windows cannot serve arbitrary local paste targets and a text-only cross-network
    // channel reliably from one coexistence write, so its deferred text-only path is
    // authoritative. Keep macOS's native-first beta path independent of persisted values;
    // neither flag is shown in the settings UI.
    s.text_only_clipboard_write = TEXT_ONLY_CLIPBOARD_DEFAULT;
    s.restore_native_after_send = TEXT_ONLY_CLIPBOARD_DEFAULT;
    if let Some(v) = get_bool(&obj, "autoRestoreOnReceive") {
        s.auto_restore_on_receive = v;
    }
    if let Some(v) = get_int(&obj, "receiveRetentionDays") {
        s.receive_retention_days = i32_sat(v);
    }
    if let Some(v) = get_bool(&obj, "autoStart") {
        s.auto_start = v;
    }
    if let Some(v) = get_bool(&obj, "allowExecutablePaste") {
        s.allow_executable_paste = v;
    }

    // ---- 旧格式升级（顺序/条件与 C# SettingsStore.Load 一致）----
    // 只读后丢弃：chunkRepeatRounds / receiverHotkey / restoreClipboardAfterPaste。
    let chunk_threshold_raw = get_int(&obj, "chunkThresholdMegabytes");
    let chunk_repeat_raw = get_int(&obj, "chunkRepeatRounds");
    let chunk_payload_raw = get_int(&obj, "chunkPayloadChars");
    let chunk_interval_raw = get_int(&obj, "chunkIntervalMs");
    let chunking_enabled_raw = get_bool(&obj, "chunkingEnabled");

    let current_format = chunk_threshold_raw.is_some();
    let modern_file = current_format || chunk_repeat_raw.is_some();

    // 旧文件默认开启分块（除非显式写了 chunkingEnabled=true）。
    if !modern_file && chunking_enabled_raw != Some(true) {
        s.chunking_enabled = true;
    }
    // 旧默认每块字符数 → 新默认 5MiB。
    if !current_format
        && matches!(
            chunk_payload_raw,
            Some(5_242_880) | Some(1_000_000) | Some(300_000)
        )
    {
        s.chunk_payload_chars = 5 * 1024 * 1024;
    }
    // 旧的 500/800ms 间隔 → 300ms（新旧文件都升级）。
    if matches!(chunk_interval_raw, Some(500) | Some(800)) {
        s.chunk_interval_ms = 300;
    }

    Ok(s.normalize())
}

// ---------------------------------------------------------------------------
// SettingsStore
// ---------------------------------------------------------------------------

#[derive(Debug, Error)]
pub enum SettingsError {
    #[error("序列化设置失败：{0}")]
    Serialize(String),
    #[error("设置文件路径无效：{0}")]
    InvalidPath(String),
    #[error("创建设置目录失败（{path}）：{source}")]
    CreateDir {
        path: PathBuf,
        #[source]
        source: std::io::Error,
    },
    #[error("写入临时设置文件失败（{path}）：{source}")]
    WriteTemp {
        path: PathBuf,
        #[source]
        source: std::io::Error,
    },
    #[error("替换设置文件失败（{path}）：{source}")]
    Replace {
        path: PathBuf,
        #[source]
        source: std::io::Error,
    },
}

/// `load_report` 的结果状态。
#[derive(Clone, Debug, PartialEq, Eq)]
pub enum SettingsLoadStatus {
    /// 文件存在且是合法 JSON 对象（可能已归一/升级，但不会自动回写）。
    Loaded,
    /// 文件不存在。
    Missing,
    /// 文件存在但不可用（读失败/非 UTF-8/损坏 JSON/根非对象）。
    Corrupt,
}

/// `load_report` / 详细加载结果。
#[derive(Clone, Debug)]
pub struct SettingsLoad {
    pub settings: AppSettings,
    pub status: SettingsLoadStatus,
    pub error: Option<String>,
}

static TEMP_COUNTER: AtomicU64 = AtomicU64::new(0);

/// 设置文件读写（原子保存）。
#[derive(Clone, Debug)]
pub struct SettingsStore {
    path: PathBuf,
}

impl SettingsStore {
    pub fn new(path: impl Into<PathBuf>) -> Self {
        Self { path: path.into() }
    }

    /// 默认路径：`paths::settings_path()`（每次构造时解析）。
    pub fn with_default_path() -> Self {
        Self::new(crate::paths::settings_path())
    }

    pub fn path(&self) -> &Path {
        &self.path
    }

    /// 读取设置并归一（任何失败回退默认，不写盘）。合法 JSON 中的旧字段/未知字段不会回写。
    pub fn load(&self) -> AppSettings {
        self.load_report().settings
    }

    /// 读取并报告状态；供 app 在损坏时备份原文件。
    pub fn load_report(&self) -> SettingsLoad {
        match fs::read(&self.path) {
            Ok(bytes) => match parse_settings_bytes(&bytes) {
                Ok(settings) => SettingsLoad {
                    settings,
                    status: SettingsLoadStatus::Loaded,
                    error: None,
                },
                Err(e) => SettingsLoad {
                    settings: AppSettings::default(),
                    status: SettingsLoadStatus::Corrupt,
                    error: Some(e.to_string()),
                },
            },
            Err(e) if e.kind() == std::io::ErrorKind::NotFound => SettingsLoad {
                settings: AppSettings::default(),
                status: SettingsLoadStatus::Missing,
                error: None,
            },
            Err(e) => SettingsLoad {
                settings: AppSettings::default(),
                status: SettingsLoadStatus::Corrupt,
                error: Some(format!("读取设置文件失败：{e}")),
            },
        }
    }

    /// 读取；缺失或损坏时回退默认并尝试原子写一份规范化文件。写盘失败被忽略（返回值仍是可用设置）。
    pub fn load_or_init(&self) -> AppSettings {
        match self.initialize() {
            Ok(load) => load.settings,
            Err(_) => self.load_report().settings,
        }
    }

    /// 与 `load_or_init` 相同，但把“初始化写盘失败”作为 Err 返回，并带状态信息。
    pub fn initialize(&self) -> Result<SettingsLoad, SettingsError> {
        let load = self.load_report();
        match load.status {
            SettingsLoadStatus::Loaded => Ok(load),
            SettingsLoadStatus::Missing | SettingsLoadStatus::Corrupt => {
                self.save(&load.settings)?;
                Ok(load)
            }
        }
    }

    /// 原子保存：规范化 → 序列化（紧凑 JSON、UTF-8 无 BOM、仅当前 17 字段）→
    /// 同目录唯一临时文件 → `sync_all` → `rename` 覆盖（Windows 上 Rust 使用
    /// ReplaceExisting；**不先删除旧文件**）。任何失败都会清理临时文件并保留旧文件。
    /// 返回实际写入的规范化设置。
    pub fn save(&self, settings: &AppSettings) -> Result<AppSettings, SettingsError> {
        let normalized = settings.normalize();
        let bytes =
            serde_json::to_vec(&normalized).map_err(|e| SettingsError::Serialize(e.to_string()))?;

        let file_name = self
            .path
            .file_name()
            .ok_or_else(|| SettingsError::InvalidPath(self.path.display().to_string()))?
            .to_os_string();
        let parent = self
            .path
            .parent()
            .filter(|p| !p.as_os_str().is_empty())
            .map(Path::to_path_buf)
            .unwrap_or_else(|| PathBuf::from("."));
        fs::create_dir_all(&parent).map_err(|source| SettingsError::CreateDir {
            path: parent.clone(),
            source,
        })?;

        let mut temp: Option<PathBuf> = None;
        let mut last_err: Option<std::io::Error> = None;
        for _ in 0..32 {
            let n = TEMP_COUNTER.fetch_add(1, Ordering::Relaxed);
            let mut name = file_name.clone();
            name.push(format!(".{}.{}.tmp", std::process::id(), n));
            let candidate = parent.join(&name);
            match OpenOptions::new()
                .write(true)
                .create_new(true)
                .open(&candidate)
            {
                Ok(mut f) => {
                    let write_res = f.write_all(&bytes).and_then(|_| f.sync_all());
                    drop(f);
                    if let Err(e) = write_res {
                        let _ = fs::remove_file(&candidate);
                        return Err(SettingsError::WriteTemp {
                            path: candidate,
                            source: e,
                        });
                    }
                    temp = Some(candidate);
                    break;
                }
                Err(e) if e.kind() == std::io::ErrorKind::AlreadyExists => {
                    last_err = Some(e);
                    continue;
                }
                Err(e) => {
                    return Err(SettingsError::WriteTemp {
                        path: candidate,
                        source: e,
                    });
                }
            }
        }
        let temp = match temp {
            Some(t) => t,
            None => {
                return Err(SettingsError::WriteTemp {
                    path: self.path.clone(),
                    source: last_err
                        .unwrap_or_else(|| std::io::Error::other("无法创建唯一临时设置文件")),
                });
            }
        };

        if let Err(e) = fs::rename(&temp, &self.path) {
            let _ = fs::remove_file(&temp);
            return Err(SettingsError::Replace {
                path: self.path.clone(),
                source: e,
            });
        }
        Ok(normalized)
    }
}

/// 线程安全设置句柄：实现 [`SettingsHandle`]，供 app 注入引擎；`update` 归一后替换。
#[derive(Debug)]
pub struct SharedSettings {
    inner: RwLock<AppSettings>,
}

impl Default for SharedSettings {
    fn default() -> Self {
        Self::new(AppSettings::default())
    }
}

impl SharedSettings {
    pub fn new(settings: AppSettings) -> Self {
        Self {
            inner: RwLock::new(settings.normalize()),
        }
    }

    /// 当前快照（克隆）。
    pub fn snapshot(&self) -> AppSettings {
        self.inner.read().unwrap_or_else(|e| e.into_inner()).clone()
    }

    /// 归一后替换当前值，返回实际生效的快照。
    pub fn update(&self, settings: AppSettings) -> AppSettings {
        let normalized = settings.normalize();
        *self.inner.write().unwrap_or_else(|e| e.into_inner()) = normalized.clone();
        normalized
    }
}

impl SettingsHandle for SharedSettings {
    fn snapshot(&self) -> AppSettings {
        SharedSettings::snapshot(self)
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn defaults_match_spec() {
        let d = AppSettings::default();
        assert_eq!(d.mode, "receiver");
        assert!(d.auto_pack_files);
        assert!(d.auto_pack_images);
        assert_eq!(d.image_encoding, "auto");
        assert_eq!(d.jpeg_quality, 90);
        assert_eq!(d.max_image_dimension, 0);
        assert_eq!(d.max_auto_pack_megabytes, 50);
        assert!(d.chunking_enabled);
        assert_eq!(d.chunk_threshold_megabytes, 25);
        assert_eq!(d.chunk_payload_chars, 5 * 1024 * 1024);
        assert_eq!(d.chunk_interval_ms, 300);
        assert_eq!(d.text_only_clipboard_write, TEXT_ONLY_CLIPBOARD_DEFAULT);
        assert_eq!(d.restore_native_after_send, TEXT_ONLY_CLIPBOARD_DEFAULT);
        assert!(d.auto_restore_on_receive);
        assert_eq!(d.receive_retention_days, 3);
        assert!(!d.auto_start);
        assert!(!d.allow_executable_paste);
        assert_eq!(d, d.normalize());
        // 序列化恰为 17 个 camelCase 字段
        let v: Value = serde_json::from_str(&d.to_json_string()).unwrap();
        let obj = v.as_object().unwrap();
        assert_eq!(obj.len(), 17);
        for key in [
            "mode",
            "autoPackFiles",
            "autoPackImages",
            "imageEncoding",
            "jpegQuality",
            "maxImageDimension",
            "maxAutoPackMegabytes",
            "chunkingEnabled",
            "chunkThresholdMegabytes",
            "chunkPayloadChars",
            "chunkIntervalMs",
            "textOnlyClipboardWrite",
            "restoreNativeAfterSend",
            "autoRestoreOnReceive",
            "receiveRetentionDays",
            "autoStart",
            "allowExecutablePaste",
        ] {
            assert!(obj.contains_key(key), "missing {key}");
        }
        assert_eq!(obj["chunkPayloadChars"], 5_242_880);
    }

    #[test]
    fn normalize_clamps_and_enums() {
        let mut s = AppSettings::default();
        s.mode = "SENDER".into();
        s.image_encoding = "gif".into();
        s.jpeg_quality = 1;
        s.max_image_dimension = -5;
        s.max_auto_pack_megabytes = 2000;
        s.chunk_threshold_megabytes = 0;
        s.chunk_payload_chars = 50;
        s.chunk_interval_ms = 99999;
        s.receive_retention_days = 4;
        let n = s.normalize();
        assert_eq!(n.mode, "receiver");
        assert_eq!(n.image_encoding, "auto");
        assert_eq!(n.jpeg_quality, 40);
        assert_eq!(n.max_image_dimension, 0);
        assert_eq!(n.max_auto_pack_megabytes, 1024);
        assert_eq!(n.chunk_threshold_megabytes, 1);
        assert_eq!(n.chunk_payload_chars, 10_000);
        assert_eq!(n.chunk_interval_ms, 5000);
        assert_eq!(n.receive_retention_days, 3);
        s.mode = "sender".into();
        s.image_encoding = "png".into();
        s.jpeg_quality = 101;
        s.max_image_dimension = 20000;
        s.max_auto_pack_megabytes = 0;
        s.chunk_threshold_megabytes = 101;
        s.chunk_payload_chars = 99_000_000;
        s.chunk_interval_ms = 10;
        s.receive_retention_days = 30;
        let n = s.normalize();
        assert_eq!(n.mode, "sender");
        assert_eq!(n.image_encoding, "png");
        assert_eq!(n.jpeg_quality, 100);
        assert_eq!(n.max_image_dimension, 16384);
        assert_eq!(n.max_auto_pack_megabytes, 1);
        assert_eq!(n.chunk_threshold_megabytes, 100);
        assert_eq!(n.chunk_payload_chars, 20_971_520);
        assert_eq!(n.chunk_interval_ms, 200);
        assert_eq!(n.receive_retention_days, 30);
        // normalize 不改原值
        assert_eq!(s.jpeg_quality, 101);
        // 边界值保持
        let mut b = AppSettings::default();
        b.jpeg_quality = 40;
        b.max_image_dimension = 16384;
        b.chunk_payload_chars = 10_000;
        b.chunk_interval_ms = 200;
        b.receive_retention_days = 7;
        assert_eq!(b.normalize(), b);
    }

    #[test]
    fn image_encoding_enum_parsing() {
        let mut s = AppSettings::default();
        assert_eq!(s.image_encoding_enum(), ImageEncoding::Auto);
        s.image_encoding = "PNG".into();
        assert_eq!(s.image_encoding_enum(), ImageEncoding::Png);
        s.image_encoding = "Jpeg".into();
        assert_eq!(s.image_encoding_enum(), ImageEncoding::Jpeg);
        s.image_encoding = "jpg".into();
        assert_eq!(s.image_encoding_enum(), ImageEncoding::Auto);
    }

    #[test]
    fn parse_partial_and_unknown_fields() {
        let json = r#"{"mode":"sender","jpegQuality":77,"unknownField":123,"autoPackFiles":false}"#;
        let s = parse_settings_bytes(json.as_bytes()).unwrap();
        assert_eq!(s.mode, "sender");
        assert_eq!(s.jpeg_quality, 77);
        assert!(!s.auto_pack_files);
        assert!(s.auto_pack_images); // 缺省默认
        assert_eq!(s.chunk_interval_ms, 300);
        assert_eq!(s.chunk_threshold_megabytes, 25);
        assert_eq!(s.chunk_payload_chars, 5 * 1024 * 1024);
        // 非法枚举 → 默认；数值越界 → 夹取
        let json = r#"{"mode":"nope","imageEncoding":"webp","jpegQuality":500,"maxImageDimension":-1,"receiveRetentionDays":5}"#;
        let s = parse_settings_bytes(json.as_bytes()).unwrap();
        assert_eq!(s.mode, "receiver");
        assert_eq!(s.image_encoding, "auto");
        assert_eq!(s.jpeg_quality, 100);
        assert_eq!(s.max_image_dimension, 0);
        assert_eq!(s.receive_retention_days, 3);
        // 类型错误 → 该字段默认，其他字段保留。
        // 注意 DataContractJsonSerializer 把 JSON 数字 0/1（甚至字符串 "0"/"1"）当作合法 bool：
        // autoPackImages:0 实际是 false（见 .NET probe），不是类型错误；未测的字符串布尔 Rust 不额外吸收。
        let json = r#"{"mode":12,"jpegQuality":"high","autoPackFiles":false,"autoPackImages":0,"chunkIntervalMs":450,"chunkingEnabled":"yes","maxAutoPackMegabytes":true}"#;
        let s = parse_settings_bytes(json.as_bytes()).unwrap();
        assert_eq!(s.mode, "receiver");
        assert_eq!(s.jpeg_quality, 90);
        assert!(!s.auto_pack_files);
        assert!(!s.auto_pack_images);
        assert_eq!(s.chunk_interval_ms, 450);
        assert!(s.chunking_enabled);
        assert_eq!(s.max_auto_pack_megabytes, 50);
        // 极大整数饱和后夹取
        let json = r#"{"jpegQuality":99999999999999999999,"maxImageDimension":18446744073709551615,"chunkPayloadChars":-18446744073709551615}"#;
        let s = parse_settings_bytes(json.as_bytes()).unwrap();
        assert_eq!(s.jpeg_quality, 100);
        assert_eq!(s.max_image_dimension, 16384);
        assert_eq!(s.chunk_payload_chars, 10_000);
        // 浮点整数按类型错误处理
        let s = parse_settings_bytes(br#"{"jpegQuality":90.5}"#).unwrap();
        assert_eq!(s.jpeg_quality, 90);
    }

    #[test]
    fn parse_structural_errors_and_bom() {
        assert_eq!(
            parse_settings_bytes(b"").unwrap_err(),
            SettingsParseError::InvalidJson("EOF while parsing a value at line 1 column 0".into())
        );
        assert_eq!(
            parse_settings_bytes(b"{bad")
                .unwrap_err()
                .to_string()
                .starts_with("设置文件不是有效的 JSON"),
            true
        );
        assert_eq!(
            parse_settings_bytes(b"[]").unwrap_err(),
            SettingsParseError::NotObject
        );
        assert_eq!(
            parse_settings_bytes(b"null").unwrap_err(),
            SettingsParseError::NotObject
        );
        assert_eq!(
            parse_settings_bytes(&[0xff, 0xfe, b'{']).unwrap_err(),
            SettingsParseError::InvalidUtf8
        );
        assert!(parse_settings_bytes(b"{\"mode\":\"sender\"} trailing").is_err());
        // BOM 容忍
        let mut with_bom = vec![0xEF, 0xBB, 0xBF];
        with_bom.extend_from_slice(br#"{"mode":"sender"}"#);
        assert_eq!(parse_settings_bytes(&with_bom).unwrap().mode, "sender");
        // 字符串里的非 ASCII 值非法 → 默认
        let s = parse_settings_bytes("{\"mode\":\"发送\"}".as_bytes()).unwrap();
        assert_eq!(s.mode, "receiver");
    }

    #[test]
    fn legacy_upgrades() {
        // 1) 很旧文件（无 threshold / 无 repeat，chunkingEnabled 缺失）→ 开启分块
        let s = parse_settings_bytes(
            br#"{"mode":"sender","chunkPayloadChars":300000,"chunkIntervalMs":800}"#,
        )
        .unwrap();
        assert!(s.chunking_enabled);
        assert_eq!(s.chunk_payload_chars, 5 * 1024 * 1024);
        assert_eq!(s.chunk_interval_ms, 300);
        // 2) 很旧文件显式 chunkingEnabled=false → 仍升级为 true
        let s = parse_settings_bytes(br#"{"chunkingEnabled":false,"chunkPayloadChars":1000000}"#)
            .unwrap();
        assert!(s.chunking_enabled);
        assert_eq!(s.chunk_payload_chars, 5 * 1024 * 1024);
        // 3) 很旧文件显式 chunkingEnabled=true 保持；自定义 payload 不升级
        let s = parse_settings_bytes(
            br#"{"chunkingEnabled":true,"chunkPayloadChars":2000000,"chunkIntervalMs":450}"#,
        )
        .unwrap();
        assert!(s.chunking_enabled);
        assert_eq!(s.chunk_payload_chars, 2_000_000);
        assert_eq!(s.chunk_interval_ms, 450);
        // 4) 有 chunkRepeatRounds（无 threshold）→ modernFile：chunkingEnabled=false 保持
        let s = parse_settings_bytes(
            br#"{"chunkRepeatRounds":2,"chunkingEnabled":false,"chunkPayloadChars":1000000}"#,
        )
        .unwrap();
        assert!(!s.chunking_enabled);
        assert_eq!(s.chunk_payload_chars, 5 * 1024 * 1024); // 仍无 threshold → 旧默认升级
                                                            // 5) 当前格式（有 threshold）：chunkingEnabled=false 保持；旧默认 payload 不升级
        let s =
            parse_settings_bytes(br#"{"chunkThresholdMegabytes":20,"chunkingEnabled":0}"#).unwrap();
        assert!(!s.chunking_enabled);
        let s = parse_settings_bytes(br#"{"chunkThresholdMegabytes":20,"chunkingEnabled":false,"chunkPayloadChars":6291456}"#).unwrap();
        assert!(!s.chunking_enabled);
        assert_eq!(s.chunk_payload_chars, 6_291_456);
        // 6) 当前格式里 chunkIntervalMs 500/800 仍然升级为 300
        for old in [500, 800] {
            let json = format!(r#"{{"chunkThresholdMegabytes":20,"chunkIntervalMs":{old}}}"#);
            let s = parse_settings_bytes(json.as_bytes()).unwrap();
            assert_eq!(s.chunk_interval_ms, 300);
        }
        // 7) 当前格式缺少 chunkingEnabled → 默认 true
        let s = parse_settings_bytes(br#"{"chunkThresholdMegabytes":5}"#).unwrap();
        assert!(s.chunking_enabled);
        // 8) 已废弃键被忽略且不参与其它逻辑
        let json = br#"{"receiverHotkey":"Ctrl+Alt+V","restoreClipboardAfterPaste":false,"chunkRepeatRounds":3}"#;
        let s = parse_settings_bytes(json).unwrap();
        let out = s.to_json_string();
        assert!(!out.contains("receiverHotkey"));
        assert!(!out.contains("restoreClipboardAfterPaste"));
        assert!(!out.contains("chunkRepeatRounds"));
        // 9) 小于 1MiB 的旧阈值夹到 1
        let s = parse_settings_bytes(br#"{"chunkThresholdMegabytes":7}"#).unwrap();
        assert_eq!(s.chunk_threshold_megabytes, 7);
        let s = parse_settings_bytes(br#"{"chunkThresholdMegabytes":0}"#).unwrap();
        assert_eq!(s.chunk_threshold_megabytes, 1);
    }

    #[test]
    fn store_load_missing_then_init() {
        let tmp = tempfile::tempdir().unwrap();
        let path = tmp.path().join("sub").join("settings.json");
        let store = SettingsStore::new(&path);
        assert_eq!(store.load(), AppSettings::default());
        assert!(!path.exists());
        let report = store.load_report();
        assert_eq!(report.status, SettingsLoadStatus::Missing);
        let s = store.load_or_init();
        assert_eq!(s, AppSettings::default());
        assert!(path.exists());
        let bytes = fs::read(&path).unwrap();
        assert!(!bytes.starts_with(&[0xEF, 0xBB, 0xBF]));
        let v: Value = serde_json::from_slice(&bytes).unwrap();
        assert_eq!(v.as_object().unwrap().len(), 17);
        assert_eq!(store.load_report().status, SettingsLoadStatus::Loaded);
    }

    #[test]
    fn store_corrupt_init_rewrites_but_valid_not_rewritten() {
        let tmp = tempfile::tempdir().unwrap();
        let path = tmp.path().join("settings.json");
        // 损坏 JSON → 默认并写规范化
        fs::write(&path, b"{not json").unwrap();
        let store = SettingsStore::new(&path);
        let report = store.load_report();
        assert_eq!(report.status, SettingsLoadStatus::Corrupt);
        assert!(report.error.is_some());
        assert_eq!(store.load_or_init(), AppSettings::default());
        assert!(parse_settings_bytes(&fs::read(&path).unwrap()).is_ok());
        // 合法但带旧字段/未知字段 → load_or_init 不回写
        let original = br#"{"mode":"sender","unknown":1,"receiverHotkey":"Ctrl+K","chunkThresholdMegabytes":20}"#;
        fs::write(&path, original).unwrap();
        let s = store.load_or_init();
        assert_eq!(s.mode, "sender");
        assert_eq!(fs::read(&path).unwrap(), original.to_vec());
        // save 后只剩 17 个字段、旧字段消失、无 BOM
        let saved = store.save(&s).unwrap();
        assert_eq!(saved, s);
        let bytes = fs::read(&path).unwrap();
        assert!(!bytes.starts_with(&[0xEF, 0xBB, 0xBF]));
        let v: Value = serde_json::from_slice(&bytes).unwrap();
        let obj = v.as_object().unwrap();
        assert_eq!(obj.len(), 17);
        assert!(!obj.contains_key("receiverHotkey"));
        assert!(!obj.contains_key("unknown"));
        // UTF-8 BOM 的合法文件也能读
        let mut bom = vec![0xEF, 0xBB, 0xBF];
        bom.extend_from_slice(br#"{"mode":"sender"}"#);
        fs::write(&path, bom).unwrap();
        assert_eq!(store.load().mode, "sender");
        // 非法 UTF-8 → 损坏
        fs::write(&path, [0xff, 0x00, 0x01]).unwrap();
        assert_eq!(store.load_report().status, SettingsLoadStatus::Corrupt);
    }

    #[test]
    fn store_save_normalizes_and_overwrites() {
        let tmp = tempfile::tempdir().unwrap();
        let path = tmp.path().join("settings.json");
        fs::write(&path, b"old-content").unwrap();
        let store = SettingsStore::new(&path);
        let mut s = AppSettings::default();
        s.jpeg_quality = 1000;
        s.mode = "sender".into();
        s.allow_executable_paste = true;
        let saved = store.save(&s).unwrap();
        assert_eq!(saved.jpeg_quality, 100);
        assert_eq!(store.load(), saved);
        let raw = fs::read_to_string(&path).unwrap();
        assert!(raw.starts_with('{'));
        assert!(raw.contains("\"jpegQuality\":100"));
        assert!(raw.contains("\"allowExecutablePaste\":true"));
        // 目录里没有残留临时文件
        let leftovers: Vec<_> = fs::read_dir(tmp.path())
            .unwrap()
            .filter_map(|e| e.ok())
            .filter(|e| e.file_name().to_string_lossy().ends_with(".tmp"))
            .collect();
        assert!(leftovers.is_empty(), "{leftovers:?}");
    }

    #[cfg(windows)]
    #[test]
    fn store_save_failure_keeps_old_file_and_cleans_temp() {
        use std::os::windows::fs::OpenOptionsExt;
        let tmp = tempfile::tempdir().unwrap();
        let path = tmp.path().join("settings.json");
        let store = SettingsStore::new(&path);
        let mut first = AppSettings::default();
        first.mode = "sender".into();
        store.save(&first).unwrap();
        let original = fs::read(&path).unwrap();
        // 以共享模式 0 打开目标文件，阻止 rename 覆盖（Windows 上会得到 sharing violation）
        let lock = OpenOptions::new()
            .read(true)
            .share_mode(0)
            .open(&path)
            .unwrap();
        let mut changed = AppSettings::default();
        changed.jpeg_quality = 55;
        let err = store.save(&changed).unwrap_err();
        assert!(matches!(err, SettingsError::Replace { .. }), "{err}");
        drop(lock);
        assert_eq!(fs::read(&path).unwrap(), original);
        let names: Vec<String> = fs::read_dir(tmp.path())
            .unwrap()
            .filter_map(|e| e.ok())
            .map(|e| e.file_name().to_string_lossy().to_string())
            .collect();
        assert_eq!(names, vec!["settings.json".to_string()], "{names:?}");
        // 解锁后可正常覆盖
        store.save(&changed).unwrap();
        assert_eq!(store.load().jpeg_quality, 55);
    }

    #[test]
    fn shared_settings_normalizes_and_updates() {
        let shared = SharedSettings::new(AppSettings::default());
        assert_eq!(shared.snapshot(), AppSettings::default());
        let mut s = AppSettings::default();
        s.mode = "sender".into();
        s.jpeg_quality = 5;
        let effective = shared.update(s);
        assert_eq!(effective.jpeg_quality, 40);
        assert_eq!(shared.snapshot().mode, "sender");
        assert_eq!(shared.snapshot().jpeg_quality, 40);
        // 作为 Arc<dyn SettingsHandle>
        let handle: std::sync::Arc<dyn SettingsHandle> =
            std::sync::Arc::new(SharedSettings::default());
        assert_eq!(handle.snapshot(), AppSettings::default());
        // 更新非法值被归一
        let h = SharedSettings::default();
        let mut bad = AppSettings::default();
        bad.mode = "x".into();
        assert_eq!(h.update(bad).mode, "receiver");
    }

    #[test]
    fn ux_v3_clipboard_flags_are_platform_managed_and_persisted_values_are_ignored() {
        let defaults = AppSettings::default();
        assert_eq!(
            defaults.text_only_clipboard_write,
            TEXT_ONLY_CLIPBOARD_DEFAULT
        );
        assert_eq!(
            defaults.restore_native_after_send,
            TEXT_ONLY_CLIPBOARD_DEFAULT
        );
        assert_eq!(defaults.max_auto_pack_megabytes, 50);
        assert_eq!(defaults.chunk_threshold_megabytes, 25);
        assert_eq!(defaults.chunk_payload_chars, 5 * 1024 * 1024);

        let legacy = parse_settings_bytes(
            br#"{"textOnlyClipboardWrite":true,"restoreNativeAfterSend":true}"#,
        )
        .unwrap();
        assert_eq!(
            legacy.text_only_clipboard_write,
            TEXT_ONLY_CLIPBOARD_DEFAULT
        );
        assert_eq!(
            legacy.restore_native_after_send,
            TEXT_ONLY_CLIPBOARD_DEFAULT
        );

        let persisted_experimental = parse_settings_bytes(
            br#"{"textOnlyClipboardWrite":false,"restoreNativeAfterSend":false}"#,
        )
        .unwrap();
        assert_eq!(
            persisted_experimental.text_only_clipboard_write,
            TEXT_ONLY_CLIPBOARD_DEFAULT
        );
        assert_eq!(
            persisted_experimental.restore_native_after_send,
            TEXT_ONLY_CLIPBOARD_DEFAULT
        );

        let ceiling = parse_settings_bytes(br#"{"maxAutoPackMegabytes":4096}"#)
            .unwrap()
            .normalize();
        assert_eq!(ceiling.max_auto_pack_megabytes, 1024);
    }
}
