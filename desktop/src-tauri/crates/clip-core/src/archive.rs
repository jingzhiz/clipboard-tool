//! ZIP 打包 / 安全解压（对齐 C# `ArchiveHelper.cs`，并做跨平台安全超集）。
//!
//! 纯同步阻塞 API；调用方决定线程。解压失败时**可能留下部分已写文件**，
//! 接收端总是在全新 stage 目录中解压并在失败时删除整个 stage 目录。

use std::collections::HashSet;
use std::fs::{self, File};
use std::io::{self, Cursor, Read, Write};
use std::path::{Path, PathBuf};
use thiserror::Error;
use zip::write::SimpleFileOptions;
use zip::{CompressionMethod, ZipArchive, ZipWriter};

/// 解压总大小上限（512 MiB，与 C# 一致）。
pub const MAX_EXTRACT_BYTES: u64 = 512 * 1024 * 1024;
/// 单个路径段长度上限（255）。
pub const MAX_SEGMENT_LENGTH: usize = 255;
/// 解压条目数安全上限（Rust 扩展；C# 无此检查）。
pub const MAX_EXTRACT_ENTRIES: usize = 200_000;
const COPY_BUFFER_SIZE: usize = 81_920;

/// 可执行/脚本类扩展名（忽略大小写）。与 C# `ArchiveHelper.RiskyExtensionList` 完全一致（29 项）。
pub const RISKY_EXTENSIONS: &[&str] = &[
    ".exe", ".scr", ".com", ".pif", ".bat", ".cmd", ".ps1", ".psm1", ".vbs", ".vbe", ".js", ".jse",
    ".wsf", ".wsh", ".msi", ".msp", ".msu", ".lnk", ".hta", ".jar", ".reg", ".dll", ".cpl", ".scf",
    ".inf", ".url", ".docm", ".xlsm", ".pptm",
];

/// 解压限额。
#[derive(Clone, Debug, PartialEq, Eq)]
pub struct ExtractLimits {
    /// 解压后总字节上限（默认 512 MiB）。
    pub max_total_bytes: u64,
    /// 条目数上限（默认 200_000）。
    pub max_entries: usize,
    /// 单路径段长度上限（默认 255）。
    pub max_segment_length: usize,
}

impl Default for ExtractLimits {
    fn default() -> Self {
        Self {
            max_total_bytes: MAX_EXTRACT_BYTES,
            max_entries: MAX_EXTRACT_ENTRIES,
            max_segment_length: MAX_SEGMENT_LENGTH,
        }
    }
}

#[derive(Clone, Debug, PartialEq, Eq, Error)]
pub enum ArchiveError {
    #[error("没有可打包的路径")]
    NoInputPaths,
    #[error("路径不能为空")]
    BlankPath,
    #[error("路径不存在：{0}")]
    NotFound(PathBuf),
    #[error("路径无法解析为绝对路径：{0}")]
    InvalidPath(String),
    #[error("路径总大小超出范围")]
    SizeOverflow,
    #[error("压缩包条目名包含 NUL 字符")]
    EntryNameNul,
    #[error("压缩包条目名不是有效的 UTF-8")]
    EntryNameEncoding,
    #[error("压缩包条目使用绝对路径（zip-slip）：{0}")]
    AbsoluteEntry(String),
    #[error("压缩包条目包含无效路径段：{0}")]
    InvalidSegment(String),
    #[error("压缩包条目试图越出目标目录（zip-slip）：{0}")]
    PathTraversal(String),
    #[error("压缩包条目路径段包含尾部空格或点：{0}")]
    TrailingDotOrSpace(String),
    #[error("压缩包条目路径段过长（超过 {max} 字节）：{seg}")]
    SegmentTooLong { seg: String, max: usize },
    #[error("压缩包条目使用了保留的设备名：{0}")]
    ReservedDeviceName(String),
    #[error("压缩包条目名包含非法字符：{0}")]
    InvalidEntryName(String),
    #[error("解压目标目录为空")]
    EmptyDestination,
    #[error("压缩包条目已加密，拒绝解压：{0}")]
    EncryptedEntry(String),
    #[error("不支持的压缩包条目类型（如符号链接）：{0}")]
    UnsupportedEntryType(String),
    #[error("解压后总大小超过上限（{0} 字节）")]
    ExtractSizeExceeded(u64),
    #[error("压缩包条目数超过上限（{0}）")]
    TooManyEntries(usize),
    #[error("解压目标路径不安全（符号链接或非目录）：{0}")]
    UnsafeDestination(PathBuf),
    #[error("压缩包条目大小与声明不一致：{0}")]
    EntrySizeMismatch(String),
    #[error("压缩包损坏或格式错误：{0}")]
    Zip(String),
    #[error("{op}失败（{path}）：{message}")]
    Io {
        op: &'static str,
        path: PathBuf,
        message: String,
    },
}

impl ArchiveError {
    fn io(op: &'static str, path: impl Into<PathBuf>, e: io::Error) -> Self {
        ArchiveError::Io {
            op,
            path: path.into(),
            message: e.to_string(),
        }
    }
}

// ---------------------------------------------------------------------------
// 风险扩展名判断
// ---------------------------------------------------------------------------

/// 与 C# `IsRiskyName` 一致：取最后一个 `/` 或 `\` 后的文件名，去掉尾部空格/点，再取最后扩展名比较。
pub fn is_risky_file_name(name: &str) -> bool {
    let base = name
        .rsplit(|c| c == '/' || c == '\\')
        .next()
        .unwrap_or(name);
    let trimmed = base.trim_end_matches(|c| c == ' ' || c == '.');
    let ext = match trimmed.rfind('.') {
        Some(i) if i + 1 < trimmed.len() => &trimmed[i..],
        _ => return false,
    };
    RISKY_EXTENSIONS.iter().any(|e| e.eq_ignore_ascii_case(ext))
}

fn child_is_risky_in_dir(dir: &Path) -> bool {
    let entries = match fs::read_dir(dir) {
        Ok(e) => e,
        Err(_) => return false,
    };
    for entry in entries.flatten() {
        let path = entry.path();
        let ft = match entry.file_type() {
            Ok(t) => t,
            Err(_) => continue,
        };
        if ft.is_symlink() {
            // 跟随符号链接到文件则检查；链接到目录跳过（避免环）。
            if let Ok(md) = fs::metadata(&path) {
                if md.is_file() && is_risky_file_name(&entry.file_name().to_string_lossy()) {
                    return true;
                }
            }
            continue;
        }
        if ft.is_dir() {
            if child_is_risky_in_dir(&path) {
                return true;
            }
        } else if is_risky_file_name(&entry.file_name().to_string_lossy()) {
            return true;
        }
    }
    false
}

/// 路径列表（文件或目录递归）中是否含可执行扩展名。读取失败的目录跳过（与 C# 一致）。
pub fn contains_executable_paths(paths: &[PathBuf]) -> bool {
    for p in paths {
        let md = match fs::metadata(p) {
            Ok(md) => md,
            Err(_) => continue,
        };
        if md.is_dir() {
            if child_is_risky_in_dir(p) {
                return true;
            }
        } else if is_risky_file_name(
            &p.file_name()
                .map(|n| n.to_string_lossy().to_string())
                .unwrap_or_default(),
        ) {
            return true;
        }
    }
    false
}

/// 压缩包中是否含风险扩展名的**文件**条目（目录条目不算）。
pub fn contains_executable_entries(zip_bytes: &[u8]) -> Result<bool, ArchiveError> {
    let mut archive =
        ZipArchive::new(Cursor::new(zip_bytes)).map_err(|e| ArchiveError::Zip(e.to_string()))?;
    for i in 0..archive.len() {
        let entry = archive
            .by_index_raw(i)
            .map_err(|e| ArchiveError::Zip(e.to_string()))?;
        if entry.is_dir() {
            continue;
        }
        let name = String::from_utf8_lossy(entry.name_raw());
        if is_risky_file_name(&name) {
            return Ok(true);
        }
    }
    Ok(false)
}

/// 列出压缩包顶层名称（按首次出现顺序去重，忽略大小写）。不做安全校验（仅展示用）。
pub fn zip_top_level_names(zip_bytes: &[u8]) -> Result<Vec<String>, ArchiveError> {
    let mut archive =
        ZipArchive::new(Cursor::new(zip_bytes)).map_err(|e| ArchiveError::Zip(e.to_string()))?;
    let mut seen: HashSet<String> = HashSet::new();
    let mut out = Vec::new();
    for i in 0..archive.len() {
        let entry = archive
            .by_index_raw(i)
            .map_err(|e| ArchiveError::Zip(e.to_string()))?;
        let name = String::from_utf8_lossy(entry.name_raw()).replace('\\', "/");
        let top = name
            .split('/')
            .find(|s| !s.is_empty() && *s != ".")
            .map(str::to_string);
        if let Some(top) = top {
            let key = top.to_lowercase();
            if seen.insert(key) {
                out.push(top);
            }
        }
    }
    Ok(out)
}

/// 按中央目录声明的未压缩大小求和（不实际解压；仅用于预估/限额展示）。
pub fn estimate_zip_extract_size(zip_bytes: &[u8]) -> Result<u64, ArchiveError> {
    let mut archive =
        ZipArchive::new(Cursor::new(zip_bytes)).map_err(|e| ArchiveError::Zip(e.to_string()))?;
    let mut total: u64 = 0;
    for i in 0..archive.len() {
        let entry = archive
            .by_index_raw(i)
            .map_err(|e| ArchiveError::Zip(e.to_string()))?;
        if entry.is_dir() {
            continue;
        }
        total = total.saturating_add(entry.size());
    }
    Ok(total)
}

// ---------------------------------------------------------------------------
// 打包
// ---------------------------------------------------------------------------

/// 绝对化（不解析符号链接）。
fn absolute(path: &Path) -> Result<PathBuf, ArchiveError> {
    if path.is_absolute() {
        Ok(path.to_path_buf())
    } else {
        std::env::current_dir()
            .map(|cwd| cwd.join(path))
            .map_err(|e| ArchiveError::io("解析绝对路径", path, e))
    }
}

fn dir_entries_sorted(dir: &Path) -> Result<(Vec<PathBuf>, Vec<PathBuf>), ArchiveError> {
    // 返回（文件列表, 子目录列表），均按文件名忽略大小写排序；符号链接目录跳过。
    let rd = fs::read_dir(dir).map_err(|e| ArchiveError::io("读取目录", dir, e))?;
    let mut files: Vec<(String, PathBuf)> = Vec::new();
    let mut dirs: Vec<(String, PathBuf)> = Vec::new();
    for entry in rd {
        let entry = entry.map_err(|e| ArchiveError::io("读取目录", dir, e))?;
        let path = entry.path();
        let name = entry.file_name().to_string_lossy().to_string();
        let ft = entry
            .file_type()
            .map_err(|e| ArchiveError::io("读取目录项", &path, e))?;
        if ft.is_symlink() {
            // 链接到目录 → 视为目录（递归时再跳过 reparse point）；链接到文件 → 作为文件打包。
            match fs::metadata(&path) {
                Ok(md) if md.is_dir() => dirs.push((name, path)),
                _ => files.push((name, path)),
            }
        } else if ft.is_dir() {
            dirs.push((name, path));
        } else {
            files.push((name, path));
        }
    }
    files.sort_by(|a, b| a.0.to_lowercase().cmp(&b.0.to_lowercase()));
    dirs.sort_by(|a, b| a.0.to_lowercase().cmp(&b.0.to_lowercase()));
    Ok((
        files.into_iter().map(|(_, p)| p).collect(),
        dirs.into_iter().map(|(_, p)| p).collect(),
    ))
}

/// 与 C# `GetTotalSizeBytes` 对齐：空 → 错误；缺失 → NotFound；目录递归（跳过符号链接子目录）。
pub fn paths_total_size(paths: &[PathBuf]) -> Result<u64, ArchiveError> {
    if paths.is_empty() {
        return Err(ArchiveError::NoInputPaths);
    }
    let mut total: u64 = 0;
    for raw in paths {
        if raw.as_os_str().to_string_lossy().trim().is_empty() {
            return Err(ArchiveError::BlankPath);
        }
        let md = fs::metadata(raw).map_err(|_| ArchiveError::NotFound(raw.clone()))?;
        if md.is_dir() {
            let s = dir_total_size(raw)?;
            total = total.checked_add(s).ok_or(ArchiveError::SizeOverflow)?;
        } else if md.is_file() {
            total = total
                .checked_add(md.len())
                .ok_or(ArchiveError::SizeOverflow)?;
        } else {
            return Err(ArchiveError::NotFound(raw.clone()));
        }
    }
    Ok(total)
}

fn dir_total_size(dir: &Path) -> Result<u64, ArchiveError> {
    let (files, dirs) = dir_entries_sorted(dir)?;
    let mut total: u64 = 0;
    for f in files {
        let md = fs::metadata(&f).map_err(|e| ArchiveError::io("读取文件信息", &f, e))?;
        total = total
            .checked_add(md.len())
            .ok_or(ArchiveError::SizeOverflow)?;
    }
    for d in dirs {
        // 跳过符号链接/reparse point 目录（与 C# 一致）
        let md = match fs::symlink_metadata(&d) {
            Ok(m) => m,
            Err(_) => continue,
        };
        if md.file_type().is_symlink() {
            continue;
        }
        if md.is_dir() {
            let s = dir_total_size(&d)?;
            total = total.checked_add(s).ok_or(ArchiveError::SizeOverflow)?;
        }
    }
    Ok(total)
}

fn trim_trailing_seps(s: &str) -> &str {
    s.trim_end_matches(|c| c == '/' || c == '\\')
}

/// C# `GetBaseName`：去掉尾部分隔符；文件直接取文件名；为空则去掉 ':' 取剩余部分；仍为空 "root"。
fn base_name(full: &Path) -> String {
    let s = full.to_string_lossy().to_string();
    let trimmed = trim_trailing_seps(&s);
    let cand = trimmed
        .rsplit(|c| c == '/' || c == '\\')
        .next()
        .unwrap_or("");
    if !cand.is_empty() && cand != ":" {
        return cand.to_string();
    }
    let fallback = s.replace(':', "");
    let fallback = trim_trailing_seps(&fallback);
    let fallback = fallback
        .rsplit(|c| c == '/' || c == '\\')
        .next()
        .unwrap_or("");
    if fallback.is_empty() {
        "root".to_string()
    } else {
        fallback.to_string()
    }
}

/// 拆成 (stem, extension)；与 .NET `GetFileNameWithoutExtension`/`GetExtension` 的常见行为对齐。
fn split_extension(name: &str) -> (String, String) {
    match name.rfind('.') {
        Some(i) if i + 1 < name.len() => {
            let ext = &name[i..];
            let stem = &name[..i];
            if stem.is_empty() {
                (name.to_string(), String::new())
            } else {
                (stem.to_string(), ext.to_string())
            }
        }
        _ => (name.to_string(), String::new()),
    }
}

#[derive(Clone, Debug)]
struct UniqueName {
    used: HashSet<String>,
}

impl UniqueName {
    fn new() -> Self {
        Self {
            used: HashSet::new(),
        }
    }

    /// C#：文件拆 stem/ext 生成 `stem (n)ext`；目录直接 `name (n)`。
    fn claim(&mut self, base: &str, is_dir: bool) -> String {
        if self.used.insert(base.to_lowercase()) {
            return base.to_string();
        }
        let (stem, ext) = if is_dir {
            (base.to_string(), String::new())
        } else {
            split_extension(base)
        };
        let mut n = 2u32;
        loop {
            let candidate = format!("{} ({}){}", stem, n, ext);
            if self.used.insert(candidate.to_lowercase()) {
                return candidate;
            }
            n += 1;
        }
    }
}

/// 打包器输出的 ZIP 字节与名称元数据。
#[derive(Clone, Debug)]
pub struct PackOutput {
    /// ZIP 字节（`PK\x03\x04...`）。
    pub zip: Vec<u8>,
    /// 显示名：单项 = 基名；多项 = `"{N} 项"`（N 为项数）。
    pub display_name: String,
    /// 打包前原始总字节数（与 `paths_total_size` 同口径）。
    pub total_bytes: u64,
    /// 写入 ZIP 的顶层名称（已做 `" (2)"` 重名处理，按加入顺序）。
    pub top_level_names: Vec<String>,
}

/// 文件 / 目录列表打包为 ZIP。
///
/// - 顶层重名（忽略大小写）→ 文件 `stem (2)ext`，目录 `name (2)`。
/// - 目录条目先写（Stored），随后文件按名称忽略大小写排序写入（Deflated），再递归子目录。
/// - 递归跳过符号链接 / reparse point 子目录；符号链接**文件**按内容打包。
/// - 不在此函数中检查 `MaxAutoPackMegabytes`（发送端用 `paths_total_size` 在打包前比较）。
pub fn pack_paths(paths: &[PathBuf]) -> Result<PackOutput, ArchiveError> {
    if paths.is_empty() {
        return Err(ArchiveError::NoInputPaths);
    }
    struct Item {
        full: PathBuf,
        is_dir: bool,
        base: String,
    }
    let mut items = Vec::with_capacity(paths.len());
    let mut total_bytes: u64 = 0;
    for raw in paths {
        if raw.as_os_str().to_string_lossy().trim().is_empty() {
            return Err(ArchiveError::BlankPath);
        }
        let full = absolute(raw)?;
        let md = fs::metadata(&full).map_err(|_| ArchiveError::NotFound(raw.clone()))?;
        let is_dir = md.is_dir();
        if !is_dir && !md.is_file() {
            return Err(ArchiveError::NotFound(raw.clone()));
        }
        if is_dir {
            let s = dir_total_size(&full)?;
            total_bytes = total_bytes
                .checked_add(s)
                .ok_or(ArchiveError::SizeOverflow)?;
        } else {
            total_bytes = total_bytes
                .checked_add(md.len())
                .ok_or(ArchiveError::SizeOverflow)?;
        }
        items.push(Item {
            base: base_name(&full),
            full,
            is_dir,
        });
    }
    let display_name = if items.len() == 1 {
        items[0].base.clone()
    } else {
        format!("{} 项", items.len())
    };

    let mut unique = UniqueName::new();
    let mut out_names: Vec<String> = Vec::with_capacity(items.len());
    // 预先确定顶层名称（保持传入顺序）；随后写入 ZIP 时使用对应名称。
    let mut assigned = Vec::with_capacity(items.len());
    for it in &items {
        let name = unique.claim(&it.base, it.is_dir);
        out_names.push(name.clone());
        assigned.push(name);
    }

    let mut writer = ZipWriter::new(Cursor::new(Vec::new()));
    let dir_opts = SimpleFileOptions::default()
        .compression_method(CompressionMethod::Stored)
        .last_modified_time(zip::DateTime::default());
    let file_opts = SimpleFileOptions::default()
        .compression_method(CompressionMethod::Deflated)
        .last_modified_time(zip::DateTime::default());

    let zw_err = |e: zip::result::ZipError| ArchiveError::Zip(e.to_string());

    fn add_file(
        writer: &mut ZipWriter<Cursor<Vec<u8>>>,
        entry_name: &str,
        path: &Path,
        opts: SimpleFileOptions,
    ) -> Result<(), ArchiveError> {
        let mut f = File::open(path).map_err(|e| ArchiveError::io("读取文件", path, e))?;
        writer
            .start_file(entry_name, opts)
            .map_err(|e| ArchiveError::Zip(e.to_string()))?;
        io::copy(&mut f, writer).map_err(|e| ArchiveError::io("写入压缩包", path, e))?;
        Ok(())
    }

    fn add_dir(
        writer: &mut ZipWriter<Cursor<Vec<u8>>>,
        entry_prefix: &str,
        dir: &Path,
        dir_opts: SimpleFileOptions,
        file_opts: SimpleFileOptions,
    ) -> Result<(), ArchiveError> {
        // 先列目录（排序、跳过/分类符号链接）
        let (files, dirs) = dir_entries_sorted(dir)?;
        for f in &files {
            let name = f
                .file_name()
                .map(|n| n.to_string_lossy().to_string())
                .unwrap_or_default();
            let entry = format!("{}{}", entry_prefix, name);
            add_file(writer, &entry, f, file_opts)?;
        }
        for d in &dirs {
            let md = match fs::symlink_metadata(d) {
                Ok(m) => m,
                Err(_) => continue,
            };
            if md.file_type().is_symlink() {
                // 符号链接 / reparse point 目录：跳过（与 C# 一致）
                continue;
            }
            let name = d
                .file_name()
                .map(|n| n.to_string_lossy().to_string())
                .unwrap_or_default();
            let child_prefix = format!("{}{}/", entry_prefix, name);
            writer
                .add_directory(child_prefix.clone(), dir_opts)
                .map_err(|e| ArchiveError::Zip(e.to_string()))?;
            add_dir(writer, &child_prefix, d, dir_opts, file_opts)?;
        }
        Ok(())
    }

    for (it, name) in items.iter().zip(assigned.iter()) {
        if it.is_dir {
            let root_prefix = format!("{}/", name);
            writer
                .add_directory(root_prefix.clone(), dir_opts)
                .map_err(zw_err)?;
            add_dir(&mut writer, &root_prefix, &it.full, dir_opts, file_opts)?;
        } else {
            add_file(&mut writer, name, &it.full, file_opts)?;
        }
    }
    let cursor = writer.finish().map_err(zw_err)?;
    Ok(PackOutput {
        zip: cursor.into_inner(),
        display_name,
        total_bytes,
        top_level_names: out_names,
    })
}

// ---------------------------------------------------------------------------
// 安全解压
// ---------------------------------------------------------------------------

/// 规范化后的相对条目路径。
#[derive(Clone, Debug, PartialEq, Eq)]
pub struct NormalizedEntry {
    /// 规范化相对路径（`/` 分隔，无首尾斜杠）。
    pub rel: String,
    /// 路径段（已校验）。
    pub segments: Vec<String>,
    pub is_dir: bool,
}

fn is_invalid_windows_name_char(c: char) -> bool {
    matches!(c, '<' | '>' | ':' | '"' | '|' | '?' | '*') || (c as u32) < 0x20
}

fn is_reserved_device_name(segment: &str) -> bool {
    let stem = segment
        .split('.')
        .next()
        .unwrap_or(segment)
        .trim_end_matches(' ');
    let upper = stem.to_ascii_uppercase();
    matches!(upper.as_str(), "CON" | "PRN" | "AUX" | "NUL")
        || (upper.len() == 4
            && (upper.starts_with("COM") || upper.starts_with("LPT"))
            && matches!(upper.as_bytes()[3], b'1'..=b'9'))
}

/// 按 Windows 规则（跨平台超集）校验并规范化 ZIP 条目路径。
/// 返回 `Ok(None)` 表示该条目规范化后为空（如 `./`），C# 会跳过。
pub fn normalize_entry_path(
    raw: &str,
    limits: &ExtractLimits,
) -> Result<Option<NormalizedEntry>, ArchiveError> {
    if raw.contains('\0') {
        return Err(ArchiveError::EntryNameNul);
    }
    let s = raw.replace('\\', "/");
    if s.starts_with('/') {
        return Err(ArchiveError::AbsoluteEntry(raw.to_string()));
    }
    let is_dir = s.ends_with('/');
    let mut segments = Vec::new();
    for seg in s.split('/') {
        if seg.is_empty() || seg == "." {
            continue;
        }
        // 盘符 / ADS：段内出现 ':'（"C:"、"file.txt:evil"；"C:\\x" 变成 "C:/x" 的 "C:"）
        if seg.contains(':') {
            return Err(ArchiveError::InvalidEntryName(seg.to_string()));
        }
        if seg == ".." {
            return Err(ArchiveError::PathTraversal(raw.to_string()));
        }
        let canonical = seg.trim_end_matches(|c| c == ' ' || c == '.');
        if canonical.is_empty() {
            return Err(ArchiveError::InvalidSegment(seg.to_string()));
        }
        if canonical == ".." {
            return Err(ArchiveError::PathTraversal(raw.to_string()));
        }
        if canonical.len() > limits.max_segment_length {
            return Err(ArchiveError::SegmentTooLong {
                seg: seg.to_string(),
                max: limits.max_segment_length,
            });
        }
        if seg.chars().any(is_invalid_windows_name_char) {
            return Err(ArchiveError::InvalidEntryName(seg.to_string()));
        }
        if canonical != seg {
            return Err(ArchiveError::TrailingDotOrSpace(seg.to_string()));
        }
        if is_reserved_device_name(seg) {
            return Err(ArchiveError::ReservedDeviceName(seg.to_string()));
        }
        segments.push(seg.to_string());
    }
    if segments.is_empty() {
        return Ok(None);
    }
    Ok(Some(NormalizedEntry {
        rel: segments.join("/"),
        segments,
        is_dir,
    }))
}

/// 确保 `dest/segments...` 每一级已存在的父目录都是真实目录而非符号链接；不存在则创建。
fn ensure_safe_dirs(dest_abs: &Path, segments: &[String]) -> Result<PathBuf, ArchiveError> {
    let mut cur = dest_abs.to_path_buf();
    for seg in segments {
        cur.push(seg);
        match fs::symlink_metadata(&cur) {
            Ok(md) => {
                if md.file_type().is_symlink() {
                    return Err(ArchiveError::UnsafeDestination(cur));
                }
                if !md.is_dir() {
                    return Err(ArchiveError::UnsafeDestination(cur));
                }
            }
            Err(e) if e.kind() == io::ErrorKind::NotFound => {
                fs::create_dir(&cur).map_err(|e| ArchiveError::io("创建目录", &cur, e))?;
            }
            Err(e) => return Err(ArchiveError::io("检查目录", &cur, e)),
        }
    }
    Ok(cur)
}

/// 解压结果。
#[derive(Clone, Debug, Default)]
pub struct ExtractResult {
    /// 去重后的顶层绝对路径（文件或目录，保留首次出现的大小写；忽略大小写去重）。
    pub top_level_paths: Vec<PathBuf>,
    /// 实际写出的文件字节总数。
    pub total_bytes: u64,
    /// 处理的条目数（含目录，不含被跳过的空路径条目）。
    pub entry_count: usize,
}

/// 安全解压 ZIP 到 `dest_dir`（不存在则创建；同路径文件可覆盖；目录条目会创建目录）。
///
/// 拒绝：绝对路径、`..`、盘符/ADS 冒号、Windows 非法字符、保留设备名、段尾空格/点、
/// 超长路径段（默认 >255 字节）、符号链接/非普通文件条目、加密条目、条目数/总大小超限。
/// Rust 侧超集：拒绝写穿目标目录中已存在的符号链接。
///
/// 注意：失败时可能留下部分文件；调用方应使用全新目录并在出错时整目录清理。
pub fn extract_zip(
    zip_bytes: &[u8],
    dest_dir: &Path,
    limits: &ExtractLimits,
) -> Result<ExtractResult, ArchiveError> {
    if dest_dir.as_os_str().is_empty() {
        return Err(ArchiveError::EmptyDestination);
    }
    fs::create_dir_all(dest_dir).map_err(|e| ArchiveError::io("创建目标目录", dest_dir, e))?;
    let dest_abs =
        fs::canonicalize(dest_dir).map_err(|e| ArchiveError::io("解析目标目录", dest_dir, e))?;
    let mut archive =
        ZipArchive::new(Cursor::new(zip_bytes)).map_err(|e| ArchiveError::Zip(e.to_string()))?;
    if archive.len() > limits.max_entries {
        return Err(ArchiveError::TooManyEntries(limits.max_entries));
    }

    let mut result = ExtractResult::default();
    let mut total_declared: u64 = 0;
    let mut total_written: u64 = 0;
    let mut top_seen: HashSet<String> = HashSet::new();
    let mut buf = vec![0u8; COPY_BUFFER_SIZE];

    for i in 0..archive.len() {
        let mut entry = archive
            .by_index(i)
            .map_err(|e| ArchiveError::Zip(e.to_string()))?;
        let raw_name = String::from_utf8(entry.name_raw().to_vec())
            .map_err(|_| ArchiveError::EntryNameEncoding)?;
        let norm = match normalize_entry_path(&raw_name, limits)? {
            Some(n) => n,
            None => continue,
        };
        if entry.encrypted() {
            return Err(ArchiveError::EncryptedEntry(raw_name));
        }
        // 文件类型检查：仅允许普通文件/目录；符号链接、设备、FIFO 等一律拒绝。
        if let Some(mode) = entry.unix_mode() {
            let kind = mode & 0o170000;
            if kind == 0o120000 {
                return Err(ArchiveError::UnsupportedEntryType(format!(
                    "符号链接：{raw_name}"
                )));
            }
            if kind != 0 && kind != 0o100000 && kind != 0o040000 {
                return Err(ArchiveError::UnsupportedEntryType(format!(
                    "非普通文件条目：{raw_name}"
                )));
            }
        }
        result.entry_count += 1;

        // 顶层路径（去重，忽略大小写）
        let top_key = norm.segments[0].to_lowercase();
        if top_seen.insert(top_key) {
            // `canonicalize` 在 Windows 上返回 `\\?\` verbatim 路径；它只用于下面的安全校验与落盘。
            // 对外返回的顶层路径会显示在 UI 并写入剪贴板 FileDropList，必须是普通绝对路径：
            // .NET `Clipboard.GetFileDropList` 等 Windows 接口不接受 verbatim 前缀（会读到空列表）。
            result
                .top_level_paths
                .push(plain_absolute_path(&dest_abs.join(&norm.segments[0])));
        }

        // 最终路径必须位于目标目录内（所有段均已校验，不含 .. / 根；双保险 starts_with）
        let out_path = dest_abs.join(&norm.rel);
        if !out_path.starts_with(&dest_abs) {
            return Err(ArchiveError::PathTraversal(raw_name));
        }

        if norm.is_dir {
            ensure_safe_dirs(&dest_abs, &norm.segments)?;
            continue;
        }

        // 先校验/创建父目录（防止写穿预置符号链接）
        let parent = ensure_safe_dirs(&dest_abs, &norm.segments[..norm.segments.len() - 1])?;
        let _ = parent;
        // 目标位置若已是符号链接或目录 → 拒绝
        match fs::symlink_metadata(&out_path) {
            Ok(md) => {
                if md.file_type().is_symlink() {
                    return Err(ArchiveError::UnsafeDestination(out_path));
                }
                if md.is_dir() {
                    return Err(ArchiveError::UnsafeDestination(out_path));
                }
            }
            Err(e) if e.kind() == io::ErrorKind::NotFound => {}
            Err(e) => return Err(ArchiveError::io("检查目标文件", &out_path, e)),
        }

        let declared = entry.size();
        if declared > limits.max_total_bytes
            || total_declared.saturating_add(declared) > limits.max_total_bytes
        {
            return Err(ArchiveError::ExtractSizeExceeded(limits.max_total_bytes));
        }
        total_declared += declared;

        let mut out =
            File::create(&out_path).map_err(|e| ArchiveError::io("创建文件", &out_path, e))?;
        let mut written: u64 = 0;
        loop {
            let n = entry
                .read(&mut buf)
                .map_err(|e| ArchiveError::Zip(format!("读取条目 {raw_name} 失败：{e}")))?;
            if n == 0 {
                break;
            }
            written += n as u64;
            total_written += n as u64;
            if total_written > limits.max_total_bytes {
                return Err(ArchiveError::ExtractSizeExceeded(limits.max_total_bytes));
            }
            if written > declared {
                return Err(ArchiveError::EntrySizeMismatch(raw_name));
            }
            out.write_all(&buf[..n])
                .map_err(|e| ArchiveError::io("写入文件", &out_path, e))?;
        }
        drop(out);
        if written != declared {
            return Err(ArchiveError::EntrySizeMismatch(raw_name));
        }
    }
    result.total_bytes = total_written;
    Ok(result)
}

/// 把 Windows `fs::canonicalize` 产生的 verbatim 前缀还原为普通绝对路径
/// （`\\?\C:\...` → `C:\...`，`\\?\UNC\server\share` → `\\server\share`）。
/// 其他平台及没有该前缀的路径原样返回。
#[cfg(windows)]
fn plain_absolute_path(path: &Path) -> PathBuf {
    use std::ffi::OsString;
    use std::os::windows::ffi::{OsStrExt, OsStringExt};

    let wide: Vec<u16> = path.as_os_str().encode_wide().collect();
    let starts_with =
        |prefix: &[u16]| wide.len() >= prefix.len() && wide[..prefix.len()] == *prefix;
    let slash = b'\\' as u16;

    let unc_prefix: Vec<u16> = r"\\?\UNC\".encode_utf16().collect();
    if starts_with(&unc_prefix) {
        let mut normal = Vec::with_capacity(wide.len() - 4);
        normal.extend_from_slice(&[slash, slash]);
        normal.extend_from_slice(&wide[unc_prefix.len()..]);
        return PathBuf::from(OsString::from_wide(&normal));
    }
    let prefix: Vec<u16> = r"\\?\".encode_utf16().collect();
    if starts_with(&prefix) {
        return PathBuf::from(OsString::from_wide(&wide[prefix.len()..]));
    }
    path.to_path_buf()
}

#[cfg(not(windows))]
fn plain_absolute_path(path: &Path) -> PathBuf {
    path.to_path_buf()
}

// ---------------------------------------------------------------------------
// 测试
// ---------------------------------------------------------------------------

#[cfg(test)]
mod tests {
    use super::*;
    use std::sync::atomic::{AtomicUsize, Ordering};

    static COUNTER: AtomicUsize = AtomicUsize::new(0);

    fn fresh_dir(tag: &str) -> PathBuf {
        let n = COUNTER.fetch_add(1, Ordering::Relaxed);
        let dir = std::env::temp_dir().join(format!(
            "clip_core_archive_test_{}_{}_{}",
            std::process::id(),
            tag,
            n
        ));
        let _ = fs::remove_dir_all(&dir);
        fs::create_dir_all(&dir).unwrap();
        dir
    }

    #[cfg(windows)]
    #[test]
    fn plain_absolute_path_strips_windows_verbatim_prefix() {
        assert_eq!(
            plain_absolute_path(Path::new(r"\\?\C:\Users\测试\a b.txt")),
            PathBuf::from(r"C:\Users\测试\a b.txt")
        );
        assert_eq!(
            plain_absolute_path(Path::new(r"\\?\UNC\server\share\a.txt")),
            PathBuf::from(r"\\server\share\a.txt")
        );
        assert_eq!(
            plain_absolute_path(Path::new(r"C:\Users\测试\a b.txt")),
            PathBuf::from(r"C:\Users\测试\a b.txt")
        );
    }

    #[test]
    fn top_level_paths_are_plain_absolute_paths() {
        let root = fresh_dir("plain_abs");
        let zip = risky_zip(&[("a.txt", b"a"), ("dir/b.txt", b"b")]);
        let dest = root.join("out");
        let r = extract_zip(&zip, &dest, &ExtractLimits::default()).unwrap();
        let expected_root = plain_absolute_path(&fs::canonicalize(&dest).unwrap());
        assert_eq!(
            r.top_level_paths,
            vec![expected_root.join("a.txt"), expected_root.join("dir")]
        );
        for path in &r.top_level_paths {
            assert!(
                path.is_absolute(),
                "top-level path must be absolute: {path:?}"
            );
            let text = path.to_string_lossy();
            assert!(
                !text.starts_with(r"\\?\"),
                "top-level path leaked verbatim prefix: {text}"
            );
            assert!(path.exists(), "top-level path must exist: {path:?}");
        }
        fs::remove_dir_all(&root).unwrap();
    }

    fn risky_zip(entries: &[(&str, &[u8])]) -> Vec<u8> {
        let mut w = ZipWriter::new(Cursor::new(Vec::new()));
        for (name, data) in entries {
            let opts = SimpleFileOptions::default()
                .compression_method(CompressionMethod::Deflated)
                .unix_permissions(0o644);
            w.start_file(*name, opts).unwrap();
            w.write_all(data).unwrap();
        }
        w.finish().unwrap().into_inner()
    }

    /// 手工写一个仅含 STORED 条目的 ZIP，允许重名条目。
    ///
    /// `zip` crate 的 `ZipWriter` 用 HashMap 索引条目，第二次 `start_file("a/x.txt")` 会直接报
    /// `Duplicate filename`，没法用它构造“同名条目后一个覆盖前一个”的压缩包；而 .NET
    /// `ZipArchive` 以及真实接收端（按中央目录逐项 `by_index`）都允许这种归档。这里按 ZIP
    /// 规范手写本地文件头、中央目录、EOCD，只用于测试同名覆盖行为。
    fn stored_zip(entries: &[(&str, &[u8])]) -> Vec<u8> {
        fn crc32(data: &[u8]) -> u32 {
            let mut crc = 0xFFFF_FFFFu32;
            for &b in data {
                crc ^= b as u32;
                for _ in 0..8 {
                    crc = if crc & 1 != 0 {
                        (crc >> 1) ^ 0xEDB8_8320
                    } else {
                        crc >> 1
                    };
                }
            }
            !crc
        }

        assert!(entries.len() <= u16::MAX as usize);
        let mut out = Vec::new();
        let mut central = Vec::new();
        for (name, data) in entries {
            let name = name.as_bytes();
            assert!(name.len() <= u16::MAX as usize);
            assert!(data.len() <= u32::MAX as usize);
            let len = data.len() as u32;
            let crc = crc32(data);
            let offset = out.len() as u32;
            // 本地文件头
            out.extend_from_slice(&0x0403_4b50u32.to_le_bytes());
            out.extend_from_slice(&20u16.to_le_bytes()); // version needed
            out.extend_from_slice(&0x0800u16.to_le_bytes()); // bit 11：文件名 UTF-8
            out.extend_from_slice(&0u16.to_le_bytes()); // method 0 = stored
            out.extend_from_slice(&0u16.to_le_bytes()); // mod time
            out.extend_from_slice(&0u16.to_le_bytes()); // mod date
            out.extend_from_slice(&crc.to_le_bytes());
            out.extend_from_slice(&len.to_le_bytes());
            out.extend_from_slice(&len.to_le_bytes());
            out.extend_from_slice(&(name.len() as u16).to_le_bytes());
            out.extend_from_slice(&0u16.to_le_bytes()); // extra len
            out.extend_from_slice(name);
            out.extend_from_slice(data);
            // 中央目录条目
            central.extend_from_slice(&0x0201_4b50u32.to_le_bytes());
            central.extend_from_slice(&0x0314u16.to_le_bytes()); // made by: Unix(3) / 2.0
            central.extend_from_slice(&20u16.to_le_bytes());
            central.extend_from_slice(&0x0800u16.to_le_bytes());
            central.extend_from_slice(&0u16.to_le_bytes());
            central.extend_from_slice(&0u16.to_le_bytes());
            central.extend_from_slice(&0u16.to_le_bytes());
            central.extend_from_slice(&crc.to_le_bytes());
            central.extend_from_slice(&len.to_le_bytes());
            central.extend_from_slice(&len.to_le_bytes());
            central.extend_from_slice(&(name.len() as u16).to_le_bytes());
            central.extend_from_slice(&0u16.to_le_bytes()); // extra len
            central.extend_from_slice(&0u16.to_le_bytes()); // comment len
            central.extend_from_slice(&0u16.to_le_bytes()); // disk start
            central.extend_from_slice(&0u16.to_le_bytes()); // internal attrs
            central.extend_from_slice(&(0o100644u32 << 16).to_le_bytes()); // -rw-r--r--
            central.extend_from_slice(&offset.to_le_bytes());
            central.extend_from_slice(name);
        }
        let cd_offset = out.len() as u32;
        let cd_size = central.len() as u32;
        out.extend_from_slice(&central);
        out.extend_from_slice(&0x0605_4b50u32.to_le_bytes());
        out.extend_from_slice(&0u16.to_le_bytes()); // this disk
        out.extend_from_slice(&0u16.to_le_bytes()); // central dir disk
        out.extend_from_slice(&(entries.len() as u16).to_le_bytes());
        out.extend_from_slice(&(entries.len() as u16).to_le_bytes());
        out.extend_from_slice(&cd_size.to_le_bytes());
        out.extend_from_slice(&cd_offset.to_le_bytes());
        out.extend_from_slice(&0u16.to_le_bytes()); // comment len
        out
    }

    fn dir_zip(entries: &[(&str, &[u8])]) -> Vec<u8> {
        let mut w = ZipWriter::new(Cursor::new(Vec::new()));
        for (name, data) in entries {
            if name.ends_with('/') {
                w.add_directory(*name, SimpleFileOptions::default())
                    .unwrap();
            } else {
                let opts = SimpleFileOptions::default()
                    .compression_method(CompressionMethod::Deflated)
                    .unix_permissions(0o644);
                w.start_file(*name, opts).unwrap();
                w.write_all(data).unwrap();
            }
        }
        w.finish().unwrap().into_inner()
    }

    fn write_file(path: &Path, data: &[u8]) {
        if let Some(p) = path.parent() {
            fs::create_dir_all(p).unwrap();
        }
        fs::write(path, data).unwrap();
    }

    #[test]
    fn risky_extensions_list_matches_csharp() {
        assert_eq!(RISKY_EXTENSIONS.len(), 29);
        let expected = [
            ".exe", ".scr", ".com", ".pif", ".bat", ".cmd", ".ps1", ".psm1", ".vbs", ".vbe", ".js",
            ".jse", ".wsf", ".wsh", ".msi", ".msp", ".msu", ".lnk", ".hta", ".jar", ".reg", ".dll",
            ".cpl", ".scf", ".inf", ".url", ".docm", ".xlsm", ".pptm",
        ];
        assert_eq!(RISKY_EXTENSIONS, expected);
        for ext in expected {
            assert!(is_risky_file_name(&format!("file{}", ext)));
            assert!(is_risky_file_name(&format!("FILE{}", ext.to_uppercase())));
            assert!(is_risky_file_name(&format!("dir/sub/file{}", ext)));
        }
        for safe in [
            "a.txt",
            "a.png",
            "a.zip",
            "a.rs",
            "a.json",
            "file",
            "a.exe.txt",
            "a.bat1",
        ] {
            assert!(!is_risky_file_name(safe), "{safe}");
        }
        assert!(!is_risky_file_name("CON"));
        // 尾部空格/点被去掉后再看扩展名
        assert!(is_risky_file_name("evil.exe   "));
        assert!(is_risky_file_name("evil.exe."));
        assert!(is_risky_file_name("C:\\dir\\evil.EXE "));
        assert!(!is_risky_file_name("evil.txt "));
        // 目录名带 .exe 不算
        assert!(!is_risky_file_name("folder.exe/readme.txt"));
    }

    #[test]
    fn paths_total_size_cases() {
        let root = fresh_dir("total");
        write_file(&root.join("a.txt"), b"hello");
        write_file(&root.join("sub/b.bin"), &[0u8; 100]);
        fs::create_dir_all(root.join("empty")).unwrap();
        assert_eq!(paths_total_size(&[root.join("a.txt")]).unwrap(), 5);
        assert_eq!(paths_total_size(&[root.join("sub")]).unwrap(), 100);
        assert_eq!(paths_total_size(&[root.join("empty")]).unwrap(), 0);
        assert_eq!(paths_total_size(&[root.clone()]).unwrap(), 105);
        assert_eq!(
            paths_total_size(&[root.join("a.txt"), root.join("sub/b.bin")]).unwrap(),
            105
        );
        assert_eq!(
            paths_total_size(&[]).unwrap_err(),
            ArchiveError::NoInputPaths
        );
        assert_eq!(
            paths_total_size(&[root.join("missing")]).unwrap_err(),
            ArchiveError::NotFound(root.join("missing"))
        );
        assert_eq!(
            paths_total_size(&[PathBuf::from("   ")]).unwrap_err(),
            ArchiveError::BlankPath
        );
        fs::remove_dir_all(&root).unwrap();
    }

    #[test]
    fn pack_roundtrip_tree_and_names() {
        let root = fresh_dir("pack");
        let src = root.join("src");
        write_file(&src.join("a.txt"), b"alpha");
        write_file(&src.join("sub/b.txt"), b"beta");
        write_file(&src.join("sub/deep/c.txt"), b"gamma");
        write_file(&src.join("empty.txt"), b"");
        fs::create_dir_all(src.join("emptydir")).unwrap();
        fs::create_dir_all(src.join("sub/emptysub")).unwrap();
        write_file(&src.join("中文 名字.txt"), "内容".as_bytes());
        write_file(&src.join("emoji😀.bin"), &[1u8, 2, 3, 255]);

        let out = pack_paths(&[src.clone()]).unwrap();
        assert_eq!(out.display_name, "src");
        assert_eq!(out.top_level_names, vec!["src".to_string()]);
        assert_eq!(out.total_bytes, paths_total_size(&[src.clone()]).unwrap());
        assert_eq!(out.total_bytes, 5 + 4 + 5 + 0 + "内容".len() as u64 + 4);
        assert!(out.zip.starts_with(b"PK\x03\x04"));
        let names = zip_top_level_names(&out.zip).unwrap();
        assert_eq!(names, vec!["src".to_string()]);

        let dest = root.join("out");
        let r = extract_zip(&out.zip, &dest, &ExtractLimits::default()).unwrap();
        assert_eq!(
            r.top_level_paths,
            vec![plain_absolute_path(
                &fs::canonicalize(&dest).unwrap().join("src")
            )]
        );
        assert_eq!(fs::read(dest.join("src/a.txt")).unwrap(), b"alpha");
        assert_eq!(fs::read(dest.join("src/sub/b.txt")).unwrap(), b"beta");
        assert_eq!(fs::read(dest.join("src/sub/deep/c.txt")).unwrap(), b"gamma");
        assert_eq!(fs::read(dest.join("src/empty.txt")).unwrap(), b"");
        assert_eq!(
            fs::read(dest.join("src/中文 名字.txt")).unwrap(),
            "内容".as_bytes()
        );
        assert_eq!(
            fs::read(dest.join("src/emoji😀.bin")).unwrap(),
            vec![1u8, 2, 3, 255]
        );
        assert!(dest.join("src/emptydir").is_dir());
        assert!(dest.join("src/sub/emptysub").is_dir());
        assert_eq!(r.total_bytes, out.total_bytes);
        fs::remove_dir_all(&root).unwrap();
    }

    #[test]
    fn pack_top_level_duplicates_and_display_name() {
        let root = fresh_dir("dups");
        write_file(&root.join("one/foo.txt"), b"first");
        write_file(&root.join("two/foo.txt"), b"second");
        write_file(&root.join("three/FOO.TXT"), b"third");
        write_file(&root.join("four/.bashrc"), b"dot");
        write_file(&root.join("five/.bashrc"), b"dot2");
        fs::create_dir_all(root.join("dirA/Name")).unwrap();
        fs::create_dir_all(root.join("dirB/name")).unwrap();
        write_file(&root.join("dirA/Name/inner.txt"), b"x");
        write_file(&root.join("dirB/name/inner.txt"), b"y");

        let paths = vec![
            root.join("one/foo.txt"),
            root.join("two/foo.txt"),
            root.join("three/FOO.TXT"),
            root.join("four/.bashrc"),
            root.join("five/.bashrc"),
            root.join("dirA/Name"),
            root.join("dirB/name"),
        ];
        let out = pack_paths(&paths).unwrap();
        assert_eq!(out.display_name, "7 项");
        assert_eq!(
            out.top_level_names,
            vec![
                "foo.txt",
                "foo (2).txt",
                "FOO (3).TXT",
                ".bashrc",
                ".bashrc (2)",
                "Name",
                "name (2)"
            ]
        );
        let mut names = zip_top_level_names(&out.zip).unwrap();
        names.sort_by_key(|s| s.to_lowercase());
        assert_eq!(names.len(), 7);
        let dest = root.join("extract");
        let r = extract_zip(&out.zip, &dest, &ExtractLimits::default()).unwrap();
        assert_eq!(r.top_level_paths.len(), 7);
        assert_eq!(fs::read(dest.join("foo.txt")).unwrap(), b"first");
        assert_eq!(fs::read(dest.join("foo (2).txt")).unwrap(), b"second");
        assert_eq!(fs::read(dest.join("FOO (3).TXT")).unwrap(), b"third");
        assert_eq!(fs::read(dest.join(".bashrc (2)")).unwrap(), b"dot2");
        assert_eq!(fs::read(dest.join("name (2)/inner.txt")).unwrap(), b"y");
        // 单个文件的显示名 = 基名
        let single = pack_paths(&[root.join("one/foo.txt")]).unwrap();
        assert_eq!(single.display_name, "foo.txt");
        // 空
        assert_eq!(pack_paths(&[]).unwrap_err(), ArchiveError::NoInputPaths);
        fs::remove_dir_all(&root).unwrap();
    }

    #[test]
    fn pack_contains_executable_paths() {
        let root = fresh_dir("risk");
        write_file(&root.join("clean/a.txt"), b"a");
        write_file(&root.join("clean/sub/b.png"), b"b");
        assert!(!contains_executable_paths(&[root.join("clean")]));
        assert!(!contains_executable_paths(&[root.join("clean/a.txt")]));
        assert!(!contains_executable_paths(&[root.join("missing")]));
        write_file(&root.join("dirty/sub/run.BAT"), b"@echo off");
        assert!(contains_executable_paths(&[root.join("dirty")]));
        assert!(contains_executable_paths(&[root.join("dirty/sub/run.BAT")]));
        assert!(contains_executable_paths(&[
            root.join("clean"),
            root.join("dirty")
        ]));
        write_file(&root.join("dot/evil.exe. "), b"x");
        // C# IsRiskyName 先 TrimEnd(' ', '.')，把 "evil.exe. " 变成 "evil.exe" 再取扩展名；
        // Windows 写文件时尾部的点和空格也会被文件系统裁掉，落盘就是 evil.exe。因此必须判为风险。
        assert!(contains_executable_paths(&[root.join("dot")]));
        write_file(&root.join("dot2/evil.exe ."), b"x");
        assert!(contains_executable_paths(&[root.join("dot2")]));
        // 目录名带 .exe 但内部只有 txt → 不含可执行文件
        write_file(&root.join("folder.exe/inner.txt"), b"x");
        assert!(!contains_executable_paths(&[root.join("folder.exe")]));
        fs::remove_dir_all(&root).unwrap();
    }

    #[test]
    fn zip_entries_executable_detection() {
        let clean = risky_zip(&[("a.txt", b"x"), ("dir/", b""), ("dir/pic.png", b"p")]);
        assert!(!contains_executable_entries(&clean).unwrap());
        let dirty = risky_zip(&[
            ("a.txt", b"x"),
            ("deep/sub/payload.Ps1", b"x"),
            ("README.txt", b"r"),
        ]);
        assert!(contains_executable_entries(&dirty).unwrap());
        let dir_only = dir_zip(&[("folder.exe/", b""), ("folder.exe/a.txt", b"x")]);
        assert!(!contains_executable_entries(&dir_only).unwrap());
        let lnk = risky_zip(&[("shortcut.lnk", b"x")]);
        assert!(contains_executable_entries(&lnk).unwrap());
        let trailing = risky_zip(&[("evil.exe .", b"x")]);
        assert!(contains_executable_entries(&trailing).unwrap());
        assert!(contains_executable_entries(b"not a zip").is_err());
    }

    #[test]
    fn extract_roundtrip_multi_top_and_overwrite() {
        // 用允许重名条目的 stored ZIP 验证同名覆盖语义：后出现的 a/x.txt 覆盖先出现的。
        // （ZipWriter 无法写重名条目，见 stored_zip 说明。）
        let zip = stored_zip(&[
            ("a/x.txt", b"1"),
            ("a/y.txt", b"2"),
            ("b.txt", b"3"),
            ("a/x.txt", b"9"),
        ]);
        assert_eq!(
            zip_top_level_names(&zip).unwrap(),
            vec!["a".to_string(), "b.txt".to_string()]
        );
        // zip 2.6.1 的 ZipArchive 内部用 IndexMap<文件名, 元数据>：exact 同名条目在解析中央目录时
        // 保留首次出现的位置、以最后一条覆盖其元数据，因此这里可见 3 个唯一条目（最终内容为 b"9"）。
        // .NET ZipArchive 则逐个枚举原始条目（4 个，总写出 4 字节）。两者落盘的最终文件一致；
        // Rust 的 estimate/entry_count/total_bytes 只统计实际处理的唯一条目。
        assert_eq!(estimate_zip_extract_size(&zip).unwrap(), 3);
        let dest = fresh_dir("multi");
        let r = extract_zip(&zip, &dest, &ExtractLimits::default()).unwrap();
        let dest_abs = fs::canonicalize(&dest).unwrap();
        assert_eq!(
            r.top_level_paths,
            vec![
                plain_absolute_path(&dest_abs.join("a")),
                plain_absolute_path(&dest_abs.join("b.txt"))
            ]
        );
        // 后面的同名条目覆盖前面
        assert_eq!(fs::read(dest.join("a/x.txt")).unwrap(), b"9");
        assert_eq!(fs::read(dest.join("a/y.txt")).unwrap(), b"2");
        assert_eq!(fs::read(dest.join("b.txt")).unwrap(), b"3");
        assert_eq!(r.entry_count, 3);
        assert_eq!(r.total_bytes, 1 + 1 + 1);
        // zip_top_level_names / estimate
        assert_eq!(
            zip_top_level_names(&zip).unwrap(),
            vec!["a".to_string(), "b.txt".to_string()]
        );
        assert_eq!(estimate_zip_extract_size(&zip).unwrap(), 3);
        assert!(extract_zip(b"garbage", &dest, &ExtractLimits::default()).is_err());
        fs::remove_dir_all(&dest).unwrap();
    }

    #[test]
    fn extract_rejects_zip_slip_and_malicious_names() {
        let bad_names = [
            "../evil.txt",
            "..\\evil.txt",
            "a/../../evil.txt",
            "a/../evil.txt",
            "/abs.txt",
            "\\abs.txt",
            "C:\\evil.txt",
            "C:/evil.txt",
            "D:evil.txt",
            "\\\\server\\share\\x.txt",
            "file.txt:ads",
            "a.txt:evil",
            "CON",
            "con.txt",
            "NUL.txt",
            "COM1",
            "LPT9.log",
            "aux.tar.gz",
            "foo. ",
            "foo.",
            "a /b.txt",
            "a./b.txt",
            ".../x.txt",
            "bad|name.txt",
            "bad<name.txt",
            "bad>name.txt",
            "bad\"name.txt",
            "bad?name.txt",
            "bad*name.txt",
            "bad\x01name.txt",
            "x/y\x1f/z.txt",
        ];
        let outer = fresh_dir("malicious");
        for (i, name) in bad_names.iter().enumerate() {
            let zip = risky_zip(&[(name, b"evil")]);
            let dest_parent = outer.join(format!("case{i}"));
            fs::create_dir_all(&dest_parent).unwrap();
            let dest = dest_parent.join("dest");
            let err = extract_zip(&zip, &dest, &ExtractLimits::default());
            assert!(err.is_err(), "expected reject for {name:?}");
            // 目标目录外没有创建任何东西
            let outside: Vec<_> = fs::read_dir(&dest_parent)
                .unwrap()
                .filter_map(|e| e.ok())
                .map(|e| e.file_name().to_string_lossy().to_string())
                .filter(|n| n != "dest")
                .collect();
            assert!(outside.is_empty(), "{name:?} escaped: {outside:?}");
            let inside: Vec<_> = fs::read_dir(&dest)
                .map(|rd| {
                    rd.filter_map(|e| e.ok())
                        .map(|e| e.file_name().to_string_lossy().to_string())
                        .collect()
                })
                .unwrap_or_default();
            assert!(
                inside.is_empty(),
                "{name:?} wrote inside before reject: {inside:?}"
            );
        }
        // 混合：恶意条目放在合法条目之后，仍整体返回错误（合法条目已写出，但不含恶意内容）
        let mut w = ZipWriter::new(Cursor::new(Vec::new()));
        let opts = SimpleFileOptions::default().unix_permissions(0o644);
        w.start_file("ok.txt", opts).unwrap();
        w.write_all(b"ok").unwrap();
        w.start_file("sub/../../evil.txt", opts).unwrap();
        w.write_all(b"evil").unwrap();
        let zip = w.finish().unwrap().into_inner();
        let dest = outer.join("mixed/dest");
        assert!(extract_zip(&zip, &dest, &ExtractLimits::default()).is_err());
        assert!(!outer.join("mixed/evil.txt").exists());
        assert!(!outer.join("evil.txt").exists());
        fs::remove_dir_all(&outer).unwrap();
    }

    #[test]
    fn normalize_path_rules() {
        let lim = ExtractLimits::default();
        let ok = |raw: &str| normalize_entry_path(raw, &lim).unwrap().unwrap();
        assert_eq!(ok("a/b/c.txt").rel, "a/b/c.txt");
        assert!(!ok("a/b/c.txt").is_dir);
        assert_eq!(ok("a\\b\\c.txt").rel, "a/b/c.txt");
        assert!(ok("dir/").is_dir);
        assert!(ok("dir\\").is_dir);
        assert_eq!(ok("./a/./b.txt").rel, "a/b.txt");
        assert_eq!(ok("dir").segments, vec!["dir".to_string()]);
        assert!(normalize_entry_path("./", &lim).unwrap().is_none());
        assert!(normalize_entry_path("", &lim).unwrap().is_none());
        // 255 字节合法，256 拒绝
        let ok255 = "a".repeat(255);
        assert!(normalize_entry_path(&ok255, &lim).unwrap().is_some());
        let bad256 = "a".repeat(256);
        assert!(matches!(
            normalize_entry_path(&bad256, &lim).unwrap_err(),
            ArchiveError::SegmentTooLong { max: 255, .. }
        ));
        // 中文段按字节计长
        let seg = "汉".repeat(86); // 258 字节
        assert!(normalize_entry_path(&seg, &lim).is_err());
        assert_eq!(
            normalize_entry_path("a\0b", &lim).unwrap_err(),
            ArchiveError::EntryNameNul
        );
        assert_eq!(
            normalize_entry_path("/etc/passwd", &lim).unwrap_err(),
            ArchiveError::AbsoluteEntry("/etc/passwd".into())
        );
        assert_eq!(
            normalize_entry_path("a:b/c", &lim).unwrap_err(),
            ArchiveError::InvalidEntryName("a:b".into())
        );
        assert_eq!(
            normalize_entry_path("x/../y", &lim).unwrap_err(),
            ArchiveError::PathTraversal("x/../y".into())
        );
        // "..." 是尾部点；".. " 规范化后去掉尾部空格变成空段 → InvalidSegment（C# 同：
        // canonical 为空先报“无效路径段”，不会再走到 TailDotOrSpace）
        assert!(normalize_entry_path(".../x", &lim).is_err());
        assert_eq!(
            normalize_entry_path(".. /x", &lim).unwrap_err(),
            ArchiveError::InvalidSegment(".. ".into())
        );
        assert_eq!(
            normalize_entry_path("a./b", &lim).unwrap_err(),
            ArchiveError::TrailingDotOrSpace("a.".into())
        );
        assert_eq!(
            normalize_entry_path("CON.txt", &lim).unwrap_err(),
            ArchiveError::ReservedDeviceName("CON.txt".into())
        );
        // 非保留名
        for good in ["COM0", "COM10.txt", "LPT0", "CONSOLE", "cona.txt", "aux1"] {
            assert!(normalize_entry_path(good, &lim).is_ok(), "{good}");
        }
        for bad in ["COM1", "lpt9", "nul.tar.gz", "prn.txt", "COM1 .txt"] {
            assert!(normalize_entry_path(bad, &lim).is_err(), "{bad}");
        }
    }

    #[test]
    fn extract_size_limits_before_writing() {
        let zip = risky_zip(&[("a.txt", &vec![0u8; 100]), ("b.txt", &vec![1u8; 100])]);
        let dest = fresh_dir("sizelimit");
        let limits = ExtractLimits {
            max_total_bytes: 150,
            ..Default::default()
        };
        let err = extract_zip(&zip, &dest, &limits).unwrap_err();
        assert_eq!(err, ArchiveError::ExtractSizeExceeded(150));
        // 第二个条目在写之前就被拒绝（100+100>150）
        assert!(dest.join("a.txt").exists());
        assert!(!dest.join("b.txt").exists());
        // 恰好等于上限 → OK
        let limits = ExtractLimits {
            max_total_bytes: 200,
            ..Default::default()
        };
        let dest2 = dest.join("ok");
        let r = extract_zip(&zip, &dest2, &limits).unwrap();
        assert_eq!(r.total_bytes, 200);
        // 条目数上限
        let limits = ExtractLimits {
            max_entries: 1,
            ..Default::default()
        };
        assert_eq!(
            extract_zip(&zip, &dest.join("n"), &limits).unwrap_err(),
            ArchiveError::TooManyEntries(1)
        );
        fs::remove_dir_all(&dest).unwrap();
    }

    #[test]
    fn extract_bomb_declared_size_exceeds_limit() {
        // 高压缩比数据：声明解压 100KB，实际也 100KB；上限 1KB → 写入前（条目声明大小）拒绝
        let big = vec![0u8; 100 * 1024];
        let zip = risky_zip(&[("bomb.bin", &big)]);
        let dest = fresh_dir("bomb");
        let limits = ExtractLimits {
            max_total_bytes: 1024,
            ..Default::default()
        };
        assert_eq!(
            extract_zip(&zip, &dest, &limits).unwrap_err(),
            ArchiveError::ExtractSizeExceeded(1024)
        );
        assert!(!dest.join("bomb.bin").exists());
        fs::remove_dir_all(&dest).unwrap();
    }

    #[test]
    fn extract_rejects_preplanted_symlink_in_destination() {
        let root = fresh_dir("symdest");
        let zip = risky_zip(&[("link/evil.txt", b"evil")]);
        let dest = root.join("dest");
        fs::create_dir_all(&dest).unwrap();
        let outside = root.join("outside");
        fs::create_dir_all(&outside).unwrap();
        #[cfg(windows)]
        let created = std::os::windows::fs::symlink_dir(&outside, dest.join("link")).is_ok();
        #[cfg(unix)]
        let created = std::os::unix::fs::symlink(&outside, dest.join("link")).is_ok();
        #[cfg(not(any(windows, unix)))]
        let created = false;
        if created {
            let err = extract_zip(&zip, &dest, &ExtractLimits::default()).unwrap_err();
            assert!(matches!(err, ArchiveError::UnsafeDestination(_)), "{err:?}");
            assert!(!outside.join("evil.txt").exists());
        }
        fs::remove_dir_all(&root).unwrap();
    }

    #[test]
    fn extract_rejects_symlink_entry_mode() {
        // 写一个普通文件条目（Unix 权限 644），把中央目录里的外部属性改成符号链接模式。
        let zip = risky_zip(&[("link", b"target.txt")]);
        let sig = b"PK\x01\x02";
        let mut patched = zip.clone();
        let pos = patched
            .windows(4)
            .rposition(|w| w == sig)
            .expect("central directory header");
        // 中央目录头：offset 4..6 version made by（3 = Unix），38..42 external file attributes
        // 小端 u16：低字节是 version（20），高字节是 host OS（3 = Unix）。
        let made_by = u16::from_le_bytes([patched[pos + 4], patched[pos + 5]]);
        assert_eq!(
            made_by >> 8,
            3,
            "zip writer should mark Unix creator with explicit unix_permissions (version made by = {made_by:#06x})"
        );
        let mode: u32 = 0o120777;
        let attrs = (mode << 16) | 0o777;
        patched[pos + 38..pos + 42].copy_from_slice(&attrs.to_le_bytes());
        // 用 zip 自带解析确认 unix_mode 已是 symlink
        {
            let mut a = ZipArchive::new(Cursor::new(&patched[..])).unwrap();
            let e = a.by_index_raw(0).unwrap();
            assert_eq!(e.unix_mode().unwrap() & 0o170000, 0o120000);
        }
        let dest = fresh_dir("symlinkentry");
        let err = extract_zip(&patched, &dest, &ExtractLimits::default()).unwrap_err();
        assert!(
            matches!(err, ArchiveError::UnsupportedEntryType(_)),
            "{err:?}"
        );
        assert!(!dest.join("link").exists());
        fs::remove_dir_all(&dest).unwrap();
    }

    #[test]
    fn skip_empty_normalized_entries() {
        let zip = risky_zip(&[("./", b""), ("x.txt", b"1")]);
        let dest = fresh_dir("skipempty");
        let r = extract_zip(&zip, &dest, &ExtractLimits::default()).unwrap();
        assert_eq!(r.entry_count, 1);
        assert_eq!(fs::read(dest.join("x.txt")).unwrap(), b"1");
        fs::remove_dir_all(&dest).unwrap();
    }
}
