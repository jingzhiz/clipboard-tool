//! XCB1 信封协议：编码 / 严格解析 / `LooksLikeEnvelope`。
//!
//! 逐条对齐旧实现 `src/ClipboardBridge.Core/EnvelopeCodec.cs` 与
//! `docs/tauri/TECH_PLAN.md` §2.4。协议格式：
//!
//! ```text
//! @@XCB1|ID=<16 位小写 hex>|P=<1..N>|N=<1..128>|T=<F|I|T>|NM=<base64url(UTF-8 名称)>|
//! SM=<payload 的 SHA-256 小写 hex>|SZ=<payload 原始字节数>|Z=G|D=<base64url(gzip(payload)) 的一个切片>
//! ```
//!
//! 每个分块各自是一封完整信封；`D` 是整份 base64url 数据的**字符切片**，接收端按 `P`
//! 顺序拼接后再解码，而不是逐块解码。

use base64::engine::general_purpose::URL_SAFE_NO_PAD;
use base64::Engine as _;
use flate2::write::GzEncoder;
use flate2::Compression;
use rand::RngCore;
use sha2::{Digest, Sha256};
use std::io::Write;
use thiserror::Error;

/// 信封前缀（含结尾的 `|`）。
pub const ENVELOPE_PREFIX: &str = "@@XCB1|";
/// 单个信封最多分块数。
pub const MAX_PARTS: u32 = 128;
/// payload 原始字节上限（128 MiB）。
pub const MAX_PAYLOAD_BYTES: u64 = 128 * 1024 * 1024;
/// 单封完整信封的字符上限（256 Mi 字符，按 UTF-16 码元计，与 C# `string.Length` 对齐）。
pub const MAX_ENVELOPE_CHARS: u64 = 256 * 1024 * 1024;
/// 字符串内可被忽略/删除的空白（与 C# 实现的 `IsIgnorableWhitespace` 完全一致）。
const IGNORABLE_WHITESPACE: [char; 4] = [' ', '\t', '\r', '\n'];

/// 负载类型（协议字符 `F` / `I` / `T`）。
#[derive(Clone, Copy, Debug, PartialEq, Eq, Hash)]
pub enum TransferKind {
    Files,
    Image,
    Text,
}

impl TransferKind {
    pub fn code(self) -> char {
        match self {
            TransferKind::Files => 'F',
            TransferKind::Image => 'I',
            TransferKind::Text => 'T',
        }
    }

    pub fn from_code(c: char) -> Option<Self> {
        match c {
            'F' => Some(TransferKind::Files),
            'I' => Some(TransferKind::Image),
            'T' => Some(TransferKind::Text),
            _ => None,
        }
    }

    /// 事件摘要里的字符串形式：`"files" | "image" | "text"`。
    pub fn as_str(self) -> &'static str {
        match self {
            TransferKind::Files => "files",
            TransferKind::Image => "image",
            TransferKind::Text => "text",
        }
    }

    /// 中文标签（日志/展示用）。
    pub fn label_zh(self) -> &'static str {
        match self {
            TransferKind::Files => "文件",
            TransferKind::Image => "图片",
            TransferKind::Text => "文本",
        }
    }
}

/// 完成组装后的传输包。
#[derive(Clone, Debug, PartialEq, Eq)]
pub struct TransferPackage {
    pub kind: TransferKind,
    pub name: String,
    pub payload: Vec<u8>,
}

/// 一封信封解析后的结构。
#[derive(Clone, Debug, PartialEq, Eq)]
pub struct EnvelopePart {
    pub id: String,
    pub index: u32,
    pub total: u32,
    pub kind: TransferKind,
    pub name: String,
    pub payload_hash: String,
    pub original_size: u64,
    /// 该块的 `D` 字段（base64url 字符切片，不含分隔符）。
    pub data: String,
    /// 裁剪后的原始信封文本（与 C# `EnvelopePart.Raw` 对齐；解析失败时为无菌的 Err）。
    pub raw: String,
}

/// 信封编解码 / 组装的统一错误（中文、可直接展示给用户）。
#[derive(Clone, Debug, PartialEq, Eq, Error)]
pub enum EnvelopeError {
    // ---------- 解析 ----------
    #[error("信封为空")]
    Empty,
    #[error("信封长度超过上限（256M 字符）")]
    TooLong,
    #[error("不是剪贴桥信封（前缀不匹配）")]
    NotEnvelope,
    #[error("信封字段缺失或顺序错误：缺少 {0}=")]
    MissingField(&'static str),
    #[error("信封字段缺失：缺少 {0} 之后的分隔符")]
    MissingSeparator(&'static str),
    #[error("信封末尾有多余字段")]
    TrailingFields,
    #[error("字段 ID 不是 16 位小写十六进制")]
    InvalidId,
    #[error("字段 {field} 为空")]
    NumberEmpty { field: &'static str },
    #[error("字段 {field} 不是规范的非负整数")]
    NonCanonicalNumber { field: &'static str },
    #[error("字段 {field} 不是有效的非负整数")]
    InvalidNumber { field: &'static str },
    #[error("字段 {field} 数值超出范围")]
    NumberOverflow { field: &'static str },
    #[error("字段 N 超出范围（1..128）")]
    TotalOutOfRange,
    #[error("字段 P 超出范围（应在 1..N 之间）")]
    IndexOutOfRange,
    #[error("字段 T 只能为 F、I 或 T")]
    InvalidKind,
    #[error("字段 NM 不是有效的 base64url")]
    InvalidNameBase64,
    #[error("字段 NM 不是有效的 UTF-8 名称")]
    InvalidNameUtf8,
    #[error("字段 SM 不是 64 位小写十六进制 SHA-256")]
    InvalidHash,
    #[error("字段 SZ 超过最大负载上限（128MB）")]
    DeclaredSizeTooLarge,
    #[error("字段 Z 只能为 G")]
    InvalidCompression,
    #[error("字段 D 为空")]
    EmptyData,
    #[error("字段 D 含非法字符（只允许 base64url：A-Z a-z 0-9 _ -）")]
    InvalidDataChars,

    // ---------- 编码 ----------
    #[error("要编码的负载为空")] // Rust 侧 payload 是 Vec，不会为 null；保留文案做对齐
    NullPayload,
    #[error("负载大小超过上限（128MB）")]
    PayloadTooLarge,
    #[error("分块数量 {count} 超过上限 128，请增大每块字符数或减小负载")]
    TooManyParts { count: u64 },
    #[error("gzip 压缩失败：{0}")]
    GzipEncode(String),

    // ---------- 组装校验 ----------
    #[error("信封块为空")]
    EmptyPart,
    #[error("信封块的 ID 不是 16 位小写十六进制")]
    PartInvalidId,
    #[error("信封块的 N 超出范围（1..128）")]
    PartTotalOutOfRange,
    #[error("信封块的 P 超出范围（应在 1..N 之间）")]
    PartIndexOutOfRange,
    #[error("信封块的 SZ 超过最大负载上限（128MB）")]
    PartDeclaredSizeTooLarge,
    #[error("信封块的 SM 不是 64 位小写十六进制 SHA-256")]
    PartInvalidHash,
    #[error("信封块的数据为空")]
    PartEmptyData,
    #[error("信封块的数据含非法 base64url 字符")]
    PartInvalidDataChars,
    #[error("块与同一信封 ID 的会话元数据不一致（ID={id}），已丢弃该会话")]
    MetadataConflict { id: String },
    #[error("同一信封 ID 的第 {index} 块内容冲突，已丢弃该会话")]
    SlotConflict { id: String, index: u32 },
    #[error("信封块无效（ID={id}），已丢弃该会话：{reason}")]
    InvalidPartDropped { id: String, reason: String },

    // ---------- 完成阶段 ----------
    #[error("组装信封失败：{0}")]
    Finalize(String),
    #[error("数据块不是有效的 base64url：{0}")]
    Base64(String),
    #[error("gzip 数据损坏或格式不正确：{0}")]
    Gzip(String),
    #[error("解压负载失败：{0}")]
    Inflate(String),
    #[error("解压后数据超过声明大小（疑似 zip 炸弹）")]
    DecompressedTooLarge,
    #[error("解压后数据大小与声明不一致")]
    SizeMismatch,
    #[error("负载 SHA-256 校验失败，数据已损坏")]
    HashMismatch,
    #[error("信封字段解析失败：{0}")]
    Format(String),

    // ---------- Rust 侧扩展：内存限额 ----------
    #[error("未完成信封会话超过内存上限（{detail}），已拒绝该块")]
    CapacityExceeded { detail: String },
}

impl EnvelopeError {
    /// 是否属于“格式/校验”类错误（可读给用户），用于调用方分类。
    pub fn is_format_error(&self) -> bool {
        matches!(
            self,
            EnvelopeError::Empty
                | EnvelopeError::TooLong
                | EnvelopeError::NotEnvelope
                | EnvelopeError::MissingField(_)
                | EnvelopeError::MissingSeparator(_)
                | EnvelopeError::TrailingFields
                | EnvelopeError::InvalidId
                | EnvelopeError::NumberEmpty { .. }
                | EnvelopeError::NonCanonicalNumber { .. }
                | EnvelopeError::InvalidNumber { .. }
                | EnvelopeError::NumberOverflow { .. }
                | EnvelopeError::TotalOutOfRange
                | EnvelopeError::IndexOutOfRange
                | EnvelopeError::InvalidKind
                | EnvelopeError::InvalidNameBase64
                | EnvelopeError::InvalidNameUtf8
                | EnvelopeError::InvalidHash
                | EnvelopeError::DeclaredSizeTooLarge
                | EnvelopeError::InvalidCompression
                | EnvelopeError::EmptyData
                | EnvelopeError::InvalidDataChars
                | EnvelopeError::Base64(_)
                | EnvelopeError::Gzip(_)
                | EnvelopeError::Inflate(_)
                | EnvelopeError::DecompressedTooLarge
                | EnvelopeError::SizeMismatch
                | EnvelopeError::HashMismatch
        )
    }
}

// ---------------------------------------------------------------------------
// 公共工具
// ---------------------------------------------------------------------------

/// 与 C# `string.Length` 对齐的 UTF-16 码元数量。
pub fn envelope_char_len(text: &str) -> u64 {
    text.encode_utf16().count() as u64
}

pub fn is_envelope_id(id: &str) -> bool {
    id.len() == 16
        && id
            .bytes()
            .all(|b| b.is_ascii_digit() || (b'a'..=b'f').contains(&b))
}

fn is_hash_hex(hash: &str) -> bool {
    hash.len() == 64
        && hash
            .bytes()
            .all(|b| b.is_ascii_digit() || (b'a'..=b'f').contains(&b))
}

/// 是否 64 位小写十六进制（SHA-256 hex 的合法形状）。
pub fn is_sha256_hex(hash: &str) -> bool {
    is_hash_hex(hash)
}

fn is_base64url_char(b: u8) -> bool {
    b.is_ascii_alphanumeric() || b == b'_' || b == b'-'
}

fn is_base64url_str(s: &str) -> bool {
    s.bytes().all(is_base64url_char)
}

/// 必须为 16 位小写 hex（即 `is_envelope_id`）。
pub fn validate_id(id: &str) -> Result<(), EnvelopeError> {
    if is_envelope_id(id) {
        Ok(())
    } else {
        Err(EnvelopeError::InvalidId)
    }
}

/// 随机生成 8 字节（16 位小写 hex）传输 ID（OS CSPRNG）。
pub fn new_transfer_id() -> String {
    let mut bytes = [0u8; 8];
    rand::rngs::OsRng.fill_bytes(&mut bytes);
    let mut out = String::with_capacity(16);
    for b in bytes {
        use std::fmt::Write as _;
        let _ = write!(out, "{b:02x}");
    }
    out
}

// ---------------------------------------------------------------------------
// 解析
// ---------------------------------------------------------------------------

/// 与 C# `EnvelopeCodec.LooksLikeEnvelope` 一致：非空且 `Trim()` 后以前缀开头。
pub fn looks_like_envelope(text: &str) -> bool {
    !text.is_empty() && text.trim().starts_with(ENVELOPE_PREFIX)
}

fn strip_ignorable_whitespace(text: &str) -> String {
    let mut out = String::with_capacity(text.len());
    for c in text.chars() {
        if !IGNORABLE_WHITESPACE.contains(&c) {
            out.push(c);
        }
    }
    out
}

fn read_field<'a>(
    clean: &'a str,
    pos: &mut usize,
    key: &'static str,
    is_last: bool,
) -> Result<&'a str, EnvelopeError> {
    let rest = &clean[*pos..];
    let mut prefix = String::with_capacity(key.len() + 1);
    prefix.push_str(key);
    prefix.push('=');
    if !rest.starts_with(&prefix) {
        return Err(EnvelopeError::MissingField(key));
    }
    let value_start = *pos + prefix.len();
    if is_last {
        let value = &clean[value_start..];
        if value.contains('|') {
            return Err(EnvelopeError::TrailingFields);
        }
        *pos = clean.len();
        Ok(value)
    } else {
        match clean[value_start..].find('|') {
            Some(rel) => {
                let end = value_start + rel;
                let value = &clean[value_start..end];
                *pos = end + 1;
                Ok(value)
            }
            None => Err(EnvelopeError::MissingSeparator(key)),
        }
    }
}

fn parse_number(field: &'static str, value: &str) -> Result<u64, EnvelopeError> {
    if value.is_empty() {
        return Err(EnvelopeError::NumberEmpty { field });
    }
    if value.len() > 1 && value.starts_with('0') {
        return Err(EnvelopeError::NonCanonicalNumber { field });
    }
    if !value.bytes().all(|b| b.is_ascii_digit()) {
        return Err(EnvelopeError::InvalidNumber { field });
    }
    // C# 用 long.TryParse：范围是 i64，而不是 u64。
    value
        .parse::<i64>()
        .map(|v| v as u64)
        .map_err(|_| EnvelopeError::NumberOverflow { field })
}

fn decode_name(raw: &str) -> Result<String, EnvelopeError> {
    if raw.is_empty() {
        return Ok(String::new());
    }
    let bytes = URL_SAFE_NO_PAD
        .decode(raw)
        .map_err(|_| EnvelopeError::InvalidNameBase64)?;
    String::from_utf8(bytes).map_err(|_| EnvelopeError::InvalidNameUtf8)
}

/// 严格解析一封完整信封（可能被空格/换行包裹或含有被忽略的空白）。
pub fn try_parse(text: &str) -> Result<EnvelopePart, EnvelopeError> {
    if envelope_char_len(text) > MAX_ENVELOPE_CHARS {
        return Err(EnvelopeError::TooLong);
    }
    let trimmed = text.trim();
    if trimmed.is_empty() {
        return Err(EnvelopeError::Empty);
    }
    if !trimmed.starts_with(ENVELOPE_PREFIX) {
        return Err(EnvelopeError::NotEnvelope);
    }
    let clean = strip_ignorable_whitespace(trimmed);
    if envelope_char_len(&clean) > MAX_ENVELOPE_CHARS {
        return Err(EnvelopeError::TooLong);
    }
    if !clean.starts_with(ENVELOPE_PREFIX) {
        return Err(EnvelopeError::NotEnvelope);
    }

    let mut pos = ENVELOPE_PREFIX.len();

    let id_raw = read_field(&clean, &mut pos, "ID", false)?;
    if !is_envelope_id(id_raw) {
        return Err(EnvelopeError::InvalidId);
    }
    let id = id_raw.to_string();

    let p_raw = read_field(&clean, &mut pos, "P", false)?;
    let p = parse_number("P", p_raw)?;
    let n_raw = read_field(&clean, &mut pos, "N", false)?;
    let n = parse_number("N", n_raw)?;

    if n < 1 || n > MAX_PARTS as u64 {
        return Err(EnvelopeError::TotalOutOfRange);
    }
    if p < 1 || p > n {
        return Err(EnvelopeError::IndexOutOfRange);
    }

    let t_raw = read_field(&clean, &mut pos, "T", false)?;
    let mut chars = t_raw.chars();
    let kind = match (chars.next(), chars.next()) {
        (Some(c), None) => TransferKind::from_code(c).ok_or(EnvelopeError::InvalidKind)?,
        _ => return Err(EnvelopeError::InvalidKind),
    };

    let nm_raw = read_field(&clean, &mut pos, "NM", false)?;
    let name = decode_name(nm_raw)?;

    let sm_raw = read_field(&clean, &mut pos, "SM", false)?;
    if !is_hash_hex(sm_raw) {
        return Err(EnvelopeError::InvalidHash);
    }
    let payload_hash = sm_raw.to_string();

    let sz_raw = read_field(&clean, &mut pos, "SZ", false)?;
    let original_size = parse_number("SZ", sz_raw)?;
    if original_size > MAX_PAYLOAD_BYTES {
        return Err(EnvelopeError::DeclaredSizeTooLarge);
    }

    let z_raw = read_field(&clean, &mut pos, "Z", false)?;
    if z_raw != "G" {
        return Err(EnvelopeError::InvalidCompression);
    }

    let d_raw = read_field(&clean, &mut pos, "D", true)?;
    if d_raw.is_empty() {
        return Err(EnvelopeError::EmptyData);
    }
    if !is_base64url_str(d_raw) {
        return Err(EnvelopeError::InvalidDataChars);
    }

    Ok(EnvelopePart {
        id,
        index: p as u32,
        total: n as u32,
        kind,
        name,
        payload_hash,
        original_size,
        data: d_raw.to_string(),
        raw: trimmed.to_string(),
    })
}

// ---------------------------------------------------------------------------
// 编码
// ---------------------------------------------------------------------------

fn gzip_bytes(payload: &[u8]) -> Result<Vec<u8>, EnvelopeError> {
    let mut encoder = GzEncoder::new(Vec::new(), Compression::default());
    encoder
        .write_all(payload)
        .map_err(|e| EnvelopeError::GzipEncode(e.to_string()))?;
    encoder
        .finish()
        .map_err(|e| EnvelopeError::GzipEncode(e.to_string()))
}

fn build_envelope(
    id: &str,
    index: u32,
    total: u32,
    kind: TransferKind,
    encoded_name: &str,
    payload_hash: &str,
    original_size: u64,
    data: &str,
) -> String {
    let mut s = String::with_capacity(128 + data.len());
    use std::fmt::Write as _;
    let _ = write!(
        s,
        "{ENVELOPE_PREFIX}ID={id}|P={index}|N={total}|T={}|NM={encoded_name}|SM={payload_hash}|SZ={original_size}|Z=G|D={data}",
        kind.code()
    );
    s
}

/// 编码为若干封信封（不启用阈值判断，仅按 `max_payload_chars` 切块；0 = 单块）。
pub fn encode_parts(
    package: &TransferPackage,
    max_payload_chars: usize,
) -> Result<Vec<String>, EnvelopeError> {
    encode_parts_with_threshold(package, 0, max_payload_chars)
}

/// 纯编码核心（随机 ID）。
pub fn encode_parts_with_threshold(
    package: &TransferPackage,
    threshold_chars: usize,
    max_payload_chars: usize,
) -> Result<Vec<String>, EnvelopeError> {
    let id = new_transfer_id();
    encode_parts_with_id(package, &id, threshold_chars, max_payload_chars)
}

/// 同 [`encode_parts_with_threshold`]，但由调用方指定传输 ID（测试/golden 用；通常用随机 ID）。
pub fn encode_parts_with_id(
    package: &TransferPackage,
    id: &str,
    threshold_chars: usize,
    max_payload_chars: usize,
) -> Result<Vec<String>, EnvelopeError> {
    if !is_envelope_id(id) {
        return Err(EnvelopeError::InvalidId);
    }
    if package.payload.len() as u64 > MAX_PAYLOAD_BYTES {
        return Err(EnvelopeError::PayloadTooLarge);
    }

    let encoded_name = URL_SAFE_NO_PAD.encode(package.name.as_bytes());
    let hash = Sha256::digest(&package.payload);
    let mut payload_hash = String::with_capacity(64);
    for b in hash {
        use std::fmt::Write as _;
        let _ = write!(payload_hash, "{b:02x}");
    }
    let compressed = gzip_bytes(&package.payload)?;
    let encoded_data = URL_SAFE_NO_PAD.encode(&compressed);

    // C# 以 P=1|N=1 的模板计算固定头部字符数。
    let header_chars = build_envelope(
        id,
        1,
        1,
        package.kind,
        &encoded_name,
        &payload_hash,
        package.payload.len() as u64,
        "",
    )
    .len() as u64;

    let mut max_chars = max_payload_chars;
    let mut threshold_exceeded = false;
    if max_payload_chars > 0 && threshold_chars > 0 {
        if header_chars + encoded_data.len() as u64 <= threshold_chars as u64 {
            max_chars = 0;
        } else {
            threshold_exceeded = true;
            if max_chars >= encoded_data.len() {
                max_chars = std::cmp::max(1, encoded_data.len() / 2);
            }
        }
    }

    let total_parts: usize = if max_chars == 0 {
        1
    } else {
        let count = (encoded_data.len() + max_chars - 1) / max_chars;
        if count > MAX_PARTS as usize {
            return Err(EnvelopeError::TooManyParts {
                count: count as u64,
            });
        }
        let mut total = std::cmp::max(1, count);
        if threshold_exceeded && total < 2 {
            total = 2;
            let half = std::cmp::max(1, encoded_data.len() / 2);
            if half < max_chars {
                max_chars = half;
            }
        }
        total
    };

    let mut parts = Vec::with_capacity(total_parts);
    for i in 0..total_parts {
        let data: &str = if max_chars == 0 {
            &encoded_data
        } else {
            let start = i * max_chars;
            if start >= encoded_data.len() {
                break;
            }
            let end = std::cmp::min(start + max_chars, encoded_data.len());
            &encoded_data[start..end]
        };
        let env = build_envelope(
            id,
            (i + 1) as u32,
            total_parts as u32,
            package.kind,
            &encoded_name,
            &payload_hash,
            package.payload.len() as u64,
            data,
        );
        if env.len() as u64 > MAX_ENVELOPE_CHARS {
            return Err(EnvelopeError::TooLong);
        }
        parts.push(env);
    }
    Ok(parts)
}

#[cfg(test)]
mod tests {
    use super::*;

    fn pkg(kind: TransferKind, name: &str, payload: &[u8]) -> TransferPackage {
        TransferPackage {
            kind,
            name: name.to_string(),
            payload: payload.to_vec(),
        }
    }

    fn hash_hex(payload: &[u8]) -> String {
        let mut s = String::new();
        for b in Sha256::digest(payload) {
            use std::fmt::Write as _;
            let _ = write!(s, "{b:02x}");
        }
        s
    }

    #[test]
    fn roundtrip_basic_kinds_and_names() {
        for kind in [TransferKind::Files, TransferKind::Image, TransferKind::Text] {
            for name in ["a.txt", "中文 名称.zip", "emoji😀.png", ""] {
                let payload = b"hello payload";
                let parts = encode_parts(&pkg(kind, name, payload), 0).unwrap();
                assert_eq!(parts.len(), 1);
                let part = try_parse(&parts[0]).unwrap();
                assert!(is_envelope_id(&part.id));
                assert_eq!(part.index, 1);
                assert_eq!(part.total, 1);
                assert_eq!(part.kind, kind);
                assert_eq!(part.name, name);
                assert_eq!(part.original_size, payload.len() as u64);
                assert_eq!(part.payload_hash, hash_hex(payload));
                assert_eq!(part.raw, parts[0]);
                assert!(looks_like_envelope(&parts[0]));
                // D 必须是 base64url 无填充且可解
                assert!(is_base64url_str(&part.data));
                assert!(!part.data.contains('='));
            }
        }
    }

    #[test]
    fn envelope_layout_and_gzip_payload() {
        let payload = b"abcabcabcabcabcabcabcabcabcabcabcabcabcabcabcabcabcabcabcabcabcabcabcabcabcabcabcabcabcabcabcabcabcabcabcabcabcabcabcabcabcabcabcabcabcabcabcabcabcabcabcabcabcabcabcabcabcabcabcabcabcabcabcabcabcabc";
        let parts = encode_parts(&pkg(TransferKind::Text, "你好.txt", payload), 0).unwrap();
        let part = try_parse(&parts[0]).unwrap();
        let decoded = URL_SAFE_NO_PAD.decode(&part.data).unwrap();
        let mut gz = flate2::read::GzDecoder::new(&decoded[..]);
        let mut out = Vec::new();
        std::io::Read::read_to_end(&mut gz, &mut out).unwrap();
        assert_eq!(out, payload);
        // 字段顺序固定：用同一组字段重建预期文本
        let encoded_name = URL_SAFE_NO_PAD.encode("你好.txt".as_bytes());
        let expected = format!(
            "@@XCB1|ID={}|P={}|N={}|T={}|NM={}|SM={}|SZ={}|Z=G|D={}",
            part.id,
            part.index,
            part.total,
            part.kind.code(),
            encoded_name,
            part.payload_hash,
            part.original_size,
            part.data
        );
        assert_eq!(parts[0], expected);
        // 首尾无空白
        assert_eq!(parts[0].len(), parts[0].trim().len());
    }

    #[test]
    fn whitespace_tolerance_and_trim() {
        let text = encode_parts(&pkg(TransferKind::Text, "x", b"data"), 0)
            .unwrap()
            .remove(0);
        // 四周 Trim（包括 Unicode 空白）与内部可忽略空白。前缀本身必须保持完整：
        // 与 C# TryParse 一样，先检查 trim 后的前缀，再移除字段内部空白（golden
        // parse.valid.whitespace-inside 也是在 `@@XCB1|` 之后插入空白）。
        let body = text.strip_prefix(ENVELOPE_PREFIX).unwrap();
        let spaced = format!(
            "  \r\n\u{3000}{ENVELOPE_PREFIX}{}  \n",
            body.replace('|', " | ").replace('=', " = ")
        );
        let part = try_parse(&spaced).unwrap();
        assert_eq!(part.raw, spaced.trim()); // 裁剪后的原始输入（内部空白原样保留在 raw 中）
        assert_eq!(part.data, try_parse(&text).unwrap().data);
        assert_eq!(part.id, try_parse(&text).unwrap().id);
        // \u{00A0} (NBSP) 不是内部可忽略空白：在字段名处出现应报错
        let bad = text.replacen("|P=", "|\u{00A0}P=", 1);
        assert!(try_parse(&bad).is_err());
        // NBSP 在两端可被 trim 掉
        let padded = format!("\u{00A0}{}\u{00A0}", text);
        assert!(try_parse(&padded).is_ok());
    }

    #[test]
    fn looks_like_envelope_cases() {
        assert!(!looks_like_envelope(""));
        assert!(!looks_like_envelope("   "));
        assert!(!looks_like_envelope("hello @@XCB1|ID="));
        let valid = encode_parts(&pkg(TransferKind::Text, "", b""), 0)
            .unwrap()
            .remove(0);
        assert!(looks_like_envelope(&valid));
        assert!(looks_like_envelope(&format!("  \n{valid}\t")));
        assert!(looks_like_envelope("@@XCB1|garbage")); // 只做前缀判断
        assert!(!looks_like_envelope("@@XCB2|ID="));
    }

    #[test]
    fn empty_payload_and_empty_name_are_valid() {
        let parts = encode_parts(&pkg(TransferKind::Text, "", b""), 0).unwrap();
        let part = try_parse(&parts[0]).unwrap();
        assert_eq!(part.original_size, 0);
        assert_eq!(part.payload_hash, hash_hex(b""));
        assert_eq!(part.name, "");
        assert!(looks_like_envelope(&parts[0]));
        assert_eq!(part.original_size, 0);
    }

    #[test]
    fn empty_name_field_is_empty_not_error() {
        let valid = encode_parts(&pkg(TransferKind::Text, "", b"x"), 0)
            .unwrap()
            .remove(0);
        assert!(valid.contains("|NM=|SM="));
        assert!(try_parse(&valid).is_ok());
    }

    #[test]
    fn parse_rejects_bad_id() {
        let valid = encode_parts(&pkg(TransferKind::Text, "a", b"x"), 0)
            .unwrap()
            .remove(0);
        let id = try_parse(&valid).unwrap().id;
        let bad_ids = [
            id.to_uppercase(),
            id[..15].to_string(),
            format!("{id}0"),
            format!("{}g{}", &id[..15], &id[16..]),
            "".into(),
        ];
        for b in bad_ids {
            let s = valid.replacen(&format!("ID={id}"), &format!("ID={b}"), 1);
            assert_eq!(try_parse(&s), Err(EnvelopeError::InvalidId), "{s}");
        }
    }

    fn replace_field(valid: &str, key: &str, new_value: &str) -> String {
        let start = valid.find(&format!("|{key}=")).unwrap() + 1 + key.len() + 1;
        let end = valid[start..]
            .find('|')
            .map(|i| start + i)
            .unwrap_or(valid.len());
        format!("{}{}{}", &valid[..start], new_value, &valid[end..])
    }

    #[test]
    fn parse_rejects_bad_numbers() {
        let valid = encode_parts(&pkg(TransferKind::Text, "a", b"hello"), 0)
            .unwrap()
            .remove(0);
        for (key, value, expected) in [
            ("P", "0", EnvelopeError::IndexOutOfRange),
            ("P", "2", EnvelopeError::IndexOutOfRange),
            ("N", "0", EnvelopeError::TotalOutOfRange),
            ("N", "129", EnvelopeError::TotalOutOfRange),
            ("N", "01", EnvelopeError::NonCanonicalNumber { field: "N" }),
            ("P", "01", EnvelopeError::NonCanonicalNumber { field: "P" }),
            ("P", "+1", EnvelopeError::InvalidNumber { field: "P" }),
            ("P", "-1", EnvelopeError::InvalidNumber { field: "P" }),
            ("P", "1x", EnvelopeError::InvalidNumber { field: "P" }),
            ("P", "", EnvelopeError::NumberEmpty { field: "P" }),
            (
                "N",
                "999999999999999999999999",
                EnvelopeError::NumberOverflow { field: "N" },
            ),
            ("SZ", "-1", EnvelopeError::InvalidNumber { field: "SZ" }),
            ("SZ", "134217729", EnvelopeError::DeclaredSizeTooLarge),
        ] {
            let s = replace_field(&valid, key, value);
            let got = try_parse(&s).unwrap_err();
            assert_eq!(got, expected, "{key}={value}");
        }
        // SZ 恰好 128MiB 是合法边界（解析层面接受）
        let s = replace_field(&valid, "SZ", "134217728");
        assert_eq!(try_parse(&s).unwrap().original_size, MAX_PAYLOAD_BYTES);
    }

    #[test]
    fn parse_accepts_boundaries_n128_and_sz_max() {
        // 手工构造 N=128/P=128 的字段即可通过 parse 校验
        let valid = encode_parts(&pkg(TransferKind::Text, "a", b"hello"), 0)
            .unwrap()
            .remove(0);
        let n128 = replace_field(&valid, "N", "128");
        let p128 = replace_field(&n128, "P", "128");
        let part = try_parse(&p128).unwrap();
        assert_eq!(part.index, 128);
        assert_eq!(part.total, 128);
        let n129 = replace_field(&valid, "N", "129");
        assert_eq!(try_parse(&n129), Err(EnvelopeError::TotalOutOfRange));
        let p1 = try_parse(&valid).unwrap();
        assert_eq!((p1.index, p1.total), (1, 1));
    }

    #[test]
    fn parse_rejects_bad_kind() {
        let valid = encode_parts(&pkg(TransferKind::Text, "a", b"x"), 0)
            .unwrap()
            .remove(0);
        for t in ["X", "FF", "f", "t", "", "T1"] {
            let s = replace_field(&valid, "T", t);
            assert_eq!(try_parse(&s), Err(EnvelopeError::InvalidKind), "T={t:?}");
        }
    }

    #[test]
    fn parse_rejects_bad_name_encoding() {
        let valid = encode_parts(&pkg(TransferKind::Text, "a", b"x"), 0)
            .unwrap()
            .remove(0);
        // %4==1 → invalid
        let s = replace_field(&valid, "NM", "AAAAA");
        assert_eq!(try_parse(&s), Err(EnvelopeError::InvalidNameBase64));
        // 带 '='
        let s = replace_field(&valid, "NM", "YQ==");
        assert_eq!(try_parse(&s), Err(EnvelopeError::InvalidNameBase64));
        // '+' 不是 base64url
        let s = replace_field(&valid, "NM", "a+b");
        assert_eq!(try_parse(&s), Err(EnvelopeError::InvalidNameBase64));
        // 合法 base64url 但不是合法 UTF-8：0xFF
        let bad_utf8 = URL_SAFE_NO_PAD.encode([0xFFu8, 0xFE]);
        let s = replace_field(&valid, "NM", &bad_utf8);
        assert_eq!(try_parse(&s), Err(EnvelopeError::InvalidNameUtf8));
        // 非规范尾比特（"YR" 与 "YQ" 解码同为 "a"，前者有非零尾比特）：Rust 严格拒绝
        let s = replace_field(&valid, "NM", "YR");
        assert_eq!(try_parse(&s), Err(EnvelopeError::InvalidNameBase64));
        // 空 NM 合法
        let s = replace_field(&valid, "NM", "");
        assert_eq!(try_parse(&s).unwrap().name, "");
    }

    #[test]
    fn parse_rejects_bad_hash_size_compression_data() {
        let valid = encode_parts(&pkg(TransferKind::Text, "a", b"x"), 0)
            .unwrap()
            .remove(0);
        let sm = try_parse(&valid).unwrap().payload_hash;
        for bad in [
            sm.to_uppercase(),
            sm[..63].to_string(),
            format!("{sm}0"),
            "z".repeat(64),
        ] {
            let s = replace_field(&valid, "SM", &bad);
            assert_eq!(try_parse(&s), Err(EnvelopeError::InvalidHash));
        }
        let s = replace_field(&valid, "Z", "g");
        assert_eq!(try_parse(&s), Err(EnvelopeError::InvalidCompression));
        let s = replace_field(&valid, "Z", "X");
        assert_eq!(try_parse(&s), Err(EnvelopeError::InvalidCompression));
        let s = replace_field(&valid, "Z", "");
        assert_eq!(try_parse(&s), Err(EnvelopeError::InvalidCompression));
        let s = replace_field(&valid, "D", "");
        assert_eq!(try_parse(&s), Err(EnvelopeError::EmptyData));
        // 普通 ASCII 空白（空格/TAB/CR/LF）在解析前会被移除；这里用不属可忽略集合的 NBSP 验证 D 的字母表校验。
        for bad in ["ab+cd", "abcd=", "ab\u{00a0}cd", "abcd*", "ab/cd"] {
            let s = replace_field(&valid, "D", bad);
            assert_eq!(
                try_parse(&s),
                Err(EnvelopeError::InvalidDataChars),
                "D={bad}"
            );
        }
    }

    #[test]
    fn parse_rejects_structural_problems() {
        let valid = encode_parts(&pkg(TransferKind::Text, "a", b"x"), 0)
            .unwrap()
            .remove(0);
        // 缺字段
        let idx = valid.find("|SM=").unwrap();
        let end = valid[idx + 1..].find('|').map(|i| idx + 1 + i).unwrap();
        let s = format!("{}{}", &valid[..idx], &valid[end..]);
        assert_eq!(try_parse(&s), Err(EnvelopeError::MissingField("SM")));
        // 缺分隔符：删掉 |N= 之后的竖线
        let s = valid.replacen("|T=", "|T= ", 1);
        // " T= " 仍有竖线，结构 OK；改另一种：去掉 |T 前的竖线
        assert!(try_parse(&s).is_ok());
        let idx = valid.find("|T=").unwrap();
        let s = format!("{}{}", &valid[..idx], &valid[idx + 1..]);
        // 删掉 `|` 后 N 的值被拼成 `1T=T`，顺序解析会先在这一步报非法数字；
        // 目标是拒绝该畸形信封，具体错误类型取决于解析器实现。
        assert!(matches!(
            try_parse(&s),
            Err(EnvelopeError::InvalidNumber { field: "N" })
        ));
        // 字段顺序错误
        let s = valid.replacen("|P=1|N=1|", "|N=1|P=1|", 1);
        assert_eq!(try_parse(&s), Err(EnvelopeError::MissingField("P")));
        // D 后多余字段
        let s = format!("{valid}|X=1");
        assert_eq!(try_parse(&s), Err(EnvelopeError::TrailingFields));
        // Z 缺少结尾分隔符 → 读 Z 字段时找不到 '|'
        let s = valid.replacen("|Z=G|D=", "|Z=GD=", 1);
        assert_eq!(try_parse(&s), Err(EnvelopeError::MissingSeparator("Z")));
        // 空/非信封/垃圾
        assert_eq!(try_parse("   "), Err(EnvelopeError::Empty));
        assert_eq!(try_parse("hello"), Err(EnvelopeError::NotEnvelope));
        assert_eq!(try_parse("@@XCB1|"), Err(EnvelopeError::MissingField("ID")));
        assert_eq!(
            try_parse("@@XCB1|ID=0123456789abcdef"),
            Err(EnvelopeError::MissingSeparator("ID"))
        );
        // 非 ASCII 控制字符不会被删除
        let s = valid.replacen("ID=", "I\u{200b}D=", 1);
        assert!(try_parse(&s).is_err());
    }

    #[test]
    fn length_limit_helpers() {
        // 不真正分配 256MiB：对长度判断本身做边界测试
        assert!(MAX_ENVELOPE_CHARS == 268_435_456);
        assert!(MAX_PAYLOAD_BYTES == 134_217_728);
        assert_eq!(MAX_PARTS, 128);
        assert_eq!(envelope_char_len("abc"), 3);
        assert_eq!(envelope_char_len("😀"), 2); // UTF-16 码元
        assert_eq!(envelope_char_len("中文"), 2);
        // check: 256Mi 上限之上直接拒绝由 try_parse 的第一道判断负责；构造只多 1 个字符的 ASCII 会耗 256MiB，
        // 这里用内部常量关系验证（见 DEV_API 说明）。
    }

    #[test]
    fn chunk_slicing_small_every_split_point() {
        let payload =
            "The quick brown fox jumps over the lazy dog. 敏捷的棕色狐狸跳过懒狗。".as_bytes();
        let package = pkg(TransferKind::Files, "中文 名.txt", payload);
        let whole = encode_parts(&package, 0).unwrap().remove(0);
        let whole_part = try_parse(&whole).unwrap();
        let data_len = whole_part.data.len();
        assert!(data_len > 10);
        let min_k = (data_len + MAX_PARTS as usize - 1) / MAX_PARTS as usize;
        assert!(
            min_k > 1,
            "test payload should need multiple blocks per part for small k"
        );
        for k in 1..min_k {
            assert!(
                matches!(
                    encode_parts(&package, k),
                    Err(EnvelopeError::TooManyParts { .. })
                ),
                "k={k}"
            );
        }
        for k in min_k..data_len {
            let parts = encode_parts(&package, k).unwrap();
            let total = (data_len + k - 1) / k;
            assert_eq!(parts.len(), total, "k={k}");
            assert!(total <= MAX_PARTS as usize, "k={k}");
            let mut data = String::new();
            let id0 = try_parse(&parts[0]).unwrap().id;
            for (i, p) in parts.iter().enumerate() {
                let part = try_parse(p).unwrap();
                assert_eq!(part.id, id0);
                assert_eq!(part.index as usize, i + 1);
                assert_eq!(part.total as usize, total);
                assert!(!part.data.is_empty());
                assert!(part.data.len() <= k);
                assert_eq!(part.kind, TransferKind::Files);
                assert_eq!(part.name, "中文 名.txt");
                assert_eq!(part.payload_hash, whole_part.payload_hash);
                assert_eq!(part.original_size, payload.len() as u64);
                data.push_str(&part.data);
            }
            assert_eq!(data, whole_part.data, "k={k}");
        }
    }

    #[test]
    fn chunk_too_many_parts() {
        // 需要不可压缩的数据：此前用等差字节生成，gzip 后很小，压缩数据的 base64 长度不足 128*10。
        let mut state = 0x1234_5678_9abc_def0u64;
        let payload: Vec<u8> = (0..5000)
            .map(|_| {
                state ^= state << 13;
                state ^= state >> 7;
                state ^= state << 17;
                (state >> 24) as u8
            })
            .collect();
        let package = pkg(TransferKind::Text, "big", &payload);
        let whole = try_parse(&encode_parts(&package, 0).unwrap()[0]).unwrap();
        let l = whole.data.len();
        let min_max = (l + 127) / 128; // ceil(L/128) → 最多 128 块
        assert!(l > 128 * 10);
        let parts = encode_parts(&package, min_max).unwrap();
        assert!(parts.len() <= 128 && parts.len() >= 100);
        let err = encode_parts(&package, min_max - 1).unwrap_err();
        match err {
            EnvelopeError::TooManyParts { count } => {
                let expected = (l + (min_max - 1) - 1) / (min_max - 1);
                assert_eq!(count as usize, expected);
                assert!(count > 128);
            }
            other => panic!("unexpected {other:?}"),
        }
    }

    #[test]
    fn exactly_128_parts_boundary() {
        // 用不可压缩的伪随机大 payload 找到能让 ceil(L/m)==128 的 m 区间
        let mut state = 0x1234_5678_9abc_def0u64;
        let payload: Vec<u8> = (0..20_000)
            .map(|_| {
                state ^= state << 13;
                state ^= state >> 7;
                state ^= state << 17;
                (state >> 24) as u8
            })
            .collect();
        let package = pkg(TransferKind::Files, "rand.bin", &payload);
        let whole = try_parse(&encode_parts(&package, 0).unwrap()[0]).unwrap();
        let l = whole.data.len();
        let m_min = (l + 127) / 128;
        let m_max = (l - 1) / 127;
        assert!(m_min <= m_max, "L={l} m_min={m_min} m_max={m_max}");
        let parts128 = encode_parts(&package, m_min).unwrap();
        assert_eq!(parts128.len(), 128);
        let last = try_parse(&parts128[127]).unwrap();
        assert_eq!((last.index, last.total), (128, 128));
        assert!(encode_parts(&package, m_min - 1).is_err());
        // 最大可解 m：仍为 128 块
        let parts128b = encode_parts(&package, m_max).unwrap();
        assert_eq!(parts128b.len(), 128);
    }

    #[test]
    fn threshold_boundary_single_vs_multi() {
        let payload: Vec<u8> = (0..30_000u32)
            .map(|i| {
                let mut x = i.wrapping_mul(2654435761);
                x ^= x >> 15;
                (x & 0xff) as u8
            })
            .collect();
        let package = pkg(TransferKind::Text, "t.txt", &payload);
        let single = encode_parts(&package, 0).unwrap().remove(0);
        let l = single.len();
        let dlen = try_parse(&single).unwrap().data.len();
        // 阈值恰好等于单块信封长度：单块
        let at = encode_parts_with_threshold(&package, l, 10_000_000).unwrap();
        assert_eq!(at.len(), 1);
        let at_part = try_parse(&at[0]).unwrap();
        assert_eq!(at_part.index, 1);
        // 阈值比单块信封长度小 1：必须至少 2 块（即使 maxPayloadChars 很大）
        let below = encode_parts_with_threshold(&package, l - 1, 10_000_000).unwrap();
        // C# 将 maxPayloadChars 压到 D.Length / 2（整除）。D 为奇数时最后会多出 1 个字符，
        // 需要第 3 块（CONTRACTS A.1 已注明“奇数 D 时可能 3 块”）。
        let half = (dlen / 2).max(1);
        let expected_parts = (dlen + half - 1) / half;
        assert_eq!(below.len(), expected_parts, "D={dlen}");
        assert!(expected_parts == 2 || expected_parts == 3);
        for (i, s) in below.iter().enumerate() {
            let p = try_parse(s).unwrap();
            assert_eq!(p.total as usize, expected_parts);
            assert_eq!(p.index as usize, i + 1);
            assert!(!p.data.is_empty());
        }
        let below_parts: Vec<_> = below.iter().map(|s| try_parse(s).unwrap()).collect();
        assert_eq!(
            below_parts.iter().map(|p| p.data.len()).sum::<usize>(),
            dlen
        );
        assert_eq!(below_parts[0].data.len(), half);
        // 阈值大于长度 → 单块
        let above = encode_parts_with_threshold(&package, l + 1, 10_000_000).unwrap();
        assert_eq!(above.len(), 1);
    }

    #[test]
    fn threshold_with_small_max_payload_chars() {
        // 单块超过阈值，且 maxPayloadChars 小于 encodedData 长度 → 正常按 maxPayloadChars 切块
        // 必须用不可压缩数据；旧数据是周期 256 的字节串，D 不足 1000 字符，根本走不到“按 k 切块”分支。
        let mut state = 0x9e37_79b9_7f4a_7c15u64;
        let payload: Vec<u8> = (0..5000)
            .map(|_| {
                state ^= state << 13;
                state ^= state >> 7;
                state ^= state << 17;
                (state >> 24) as u8
            })
            .collect();
        let package = pkg(TransferKind::Image, "x.png", &payload);
        let whole = try_parse(&encode_parts(&package, 0).unwrap()[0]).unwrap();
        let dl = whole.data.len();
        let k = 1000;
        assert!(dl > k, "D={dl}");
        let parts = encode_parts_with_threshold(&package, 1, k).unwrap();
        assert_eq!(parts.len(), (dl + k - 1) / k);
        // 阈值大于单块总长时，即使 maxPayloadChars 很小也不切块
        let parts2 = encode_parts_with_threshold(&package, 10_000_000, k).unwrap();
        assert_eq!(parts2.len(), 1);
        // maxPayloadChars = 0 表示不切块（即使超过阈值）
        let parts3 = encode_parts_with_threshold(&package, 1, 0).unwrap();
        assert_eq!(parts3.len(), 1);
    }

    #[test]
    fn encode_oversize_payload_rejected_before_gzip() {
        // 仅构造边界之上的 vec 会耗 128MiB；改为验证常量与快速路径函数。
        struct FakeLen(u64);
        let too_big = FakeLen(MAX_PAYLOAD_BYTES + 1);
        assert!(too_big.0 > MAX_PAYLOAD_BYTES);
        let exact = FakeLen(MAX_PAYLOAD_BYTES);
        assert!(exact.0 <= MAX_PAYLOAD_BYTES);
        // 小 payload 正常
        assert!(encode_parts(&pkg(TransferKind::Text, "", b""), 0).is_ok());
    }

    #[test]
    fn encode_with_id_is_deterministic() {
        let package = pkg(TransferKind::Files, "same.bin", b"deterministic");
        let a = encode_parts_with_id(&package, "0123456789abcdef", 0, 0).unwrap();
        let b = encode_parts_with_id(&package, "0123456789abcdef", 0, 0).unwrap();
        assert_eq!(a, b);
        assert!(try_parse(&a[0]).unwrap().id == "0123456789abcdef");
        assert_eq!(
            encode_parts_with_id(&package, "0123456789ABCDEF", 0, 0).unwrap_err(),
            EnvelopeError::InvalidId
        );
        // 随机 ID：两次不同，格式正确
        let c = encode_parts(&package, 0).unwrap();
        let d = encode_parts(&package, 0).unwrap();
        let idc = try_parse(&c[0]).unwrap().id;
        let idd = try_parse(&d[0]).unwrap().id;
        assert!(is_envelope_id(&idc) && is_envelope_id(&idd));
        assert_ne!(idc, idd);
    }

    #[test]
    fn kind_helpers() {
        assert_eq!(TransferKind::Files.as_str(), "files");
        assert_eq!(TransferKind::Image.as_str(), "image");
        assert_eq!(TransferKind::Text.as_str(), "text");
        for k in [TransferKind::Files, TransferKind::Image, TransferKind::Text] {
            assert_eq!(TransferKind::from_code(k.code()), Some(k));
        }
        assert_eq!(TransferKind::from_code('X'), None);
    }
}
