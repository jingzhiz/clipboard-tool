//! 剪贴桥（clipboard-tool）平台无关核心库。
//!
//! 模块：
//! - [`model`]：被 app / 平台 crate 共享的数据模型与 trait（lead 冻结）。
//! - [`envelope`]：XCB1 信封协议编解码。
//! - [`assembler`]：多会话信封组装、限长解压与 SHA-256 校验。
//! - [`archive`]：ZIP 打包 / 安全解压 / 可执行扩展名判断。
//! - [`image`]：图片编码（auto/png/jpeg）、解码、文件名。
//! - [`settings`]：设置默认值/归一/升级/原子存储/线程安全句柄。
//! - [`paths`]：数据目录与派生路径。
//! - [`format`]：toast 文案用格式化工具。
//! - [`sender`] / [`receiver`]：发送端 / 接收端同步状态机。
//!
//! 分层与运行方式见 `docs/ARCHITECTURE.md`；对外签名和用法以本 crate 的公开导出与测试为准。

pub mod model;
pub use model::*;

pub mod archive;
pub mod assembler;
pub mod envelope;
pub mod format;
pub mod image;
pub mod paths;
pub mod receiver;
pub mod sender;
pub mod settings;

pub use archive::{
    contains_executable_entries, contains_executable_paths, estimate_zip_extract_size, extract_zip,
    is_risky_file_name, normalize_entry_path, pack_paths, paths_total_size, zip_top_level_names,
    ArchiveError, ExtractLimits, ExtractResult, NormalizedEntry, PackOutput, RISKY_EXTENSIONS,
};
pub use assembler::{AssemblerLimits, AssemblyProgress, AssemblyResult, EnvelopeAssembler};
pub use envelope::{
    encode_parts, encode_parts_with_id, encode_parts_with_threshold, envelope_char_len,
    is_envelope_id, is_sha256_hex, looks_like_envelope, new_transfer_id, try_parse, validate_id,
    EnvelopeError, EnvelopePart, TransferKind, TransferPackage, ENVELOPE_PREFIX,
    MAX_ENVELOPE_CHARS, MAX_PARTS, MAX_PAYLOAD_BYTES,
};
pub use format::{clamp_text, envelope_size, format_bytes, format_decimal, kilo_from_chars};
pub use image::{
    build_image_name, build_image_name_at, decode_image, encode_image, encode_payload,
    encode_payload_with_settings, extension_for_format, has_transparent_pixels,
    sanitize_image_file_name, sniff_image_extension, ImageError,
};
pub use paths::{
    data_dir, data_dir_from_override, default_data_dir, ensure_directories, ensure_directories_in,
    log_path, log_path_in, logs_dir, logs_dir_in, received_dir, received_dir_in, settings_path,
    settings_path_in, DATA_DIR_ENV,
};
pub use receiver::{CompletedTransfer, ReceiverEngine, RecentEntry};
pub use sender::SenderEngine;
pub use settings::{
    normalize_retention_days, parse_settings_bytes, AppSettings, SettingsError, SettingsLoad,
    SettingsLoadStatus, SettingsParseError, SettingsStore, SharedSettings, CHARS_PER_MEGABYTE,
    MAX_CHUNK_PAYLOAD_CHARS, MODE_RECEIVER, MODE_SENDER, RETENTION_CHOICES,
};

#[cfg(test)]
mod engine_tests;
#[cfg(test)]
mod test_support;
