//! 接收端同步状态机（对齐 C# `ReceiverEngine.cs`）。
//!
//! 由 app 的 actor 线程调用；不内部加锁。`tick(now)` 负责：自动还原的 2 秒安静期、
//! 进度浮窗/停滞警告（15 秒无新块只警告一次，5 分钟收起进度窗）。

use std::collections::{HashMap, HashSet, VecDeque};
use std::fs;
use std::io::Write as IoWrite;
use std::path::{Component, Path, PathBuf};
use std::sync::Arc;
use std::time::{Duration, Instant, SystemTime, UNIX_EPOCH};

use serde::{Deserialize, Serialize};

use crate::archive::{
    contains_executable_entries, contains_executable_paths, extract_zip, ExtractLimits,
};
use crate::envelope::{
    envelope_char_len, looks_like_envelope, try_parse, TransferKind, TransferPackage,
};
use crate::format::envelope_size;
use crate::image::{decode_image, sanitize_image_file_name, sniff_image_extension};
use crate::model::{
    ClipboardContent, ClipboardPlatform, ClipboardSnapshot, ClipboardWrite, Clock,
    CompletedSummary, EngineEvent, EventSink, NativeClipboard, ReceiveProgress, SettingsHandle,
    ToastAction, ToastLevel, ToastSpec,
};
use crate::settings::{normalize_retention_days, AppSettings, MODE_RECEIVER};

pub const MAX_RECENT_TRANSFERS: usize = 10;
pub const MAX_COMPLETED_IDS: usize = 64;
pub const DEFAULT_STALL_WARN_MS: u64 = 15_000;
pub const STALE_PROGRESS_HIDE_MS: u64 = 300_000;
pub const AUTO_RESTORE_QUIET_MS: u64 = 2_000;
/// After writing native clipboard data, keep checking briefly for a clipboard transaction
/// (such as a remote-desktop bridge) that lands late and clears our write.
pub const NATIVE_GUARD_WINDOW_MS: u64 = 4_000;
pub const NATIVE_GUARD_INTERVAL_MS: u64 = 350;
pub const CLEANUP_INTERVAL_SECS: u64 = 600;
pub const RECEIVED_DIR_NAME: &str = "Received";
pub const RECENT_HISTORY_FILE: &str = "recent.json";
const RECENT_HISTORY_VERSION: u32 = 1;

/// On-disk shape of the receiver history. Only metadata for disk-backed transfers is
/// stored: never clipboard text, envelopes, image bytes or file contents.
#[derive(Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
struct RecentHistoryFile {
    version: u32,
    entries: Vec<PersistedCompletedTransfer>,
}

#[derive(Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
struct PersistedCompletedTransfer {
    id: String,
    kind: String,
    name: String,
    size_bytes: u64,
    completed_at_ms: u64,
    top_level_names: Vec<String>,
}

/// 最近接收的一条记录（内存最多保留 10 条；不保留文件/图片的 payload 字节以限制内存）。
#[derive(Clone, Debug)]
pub struct CompletedTransfer {
    pub id: String,
    pub kind: TransferKind,
    /// 显示名（空名已替换为 "文件包"/"文本"；图片为清洗后的落盘文件名）。
    pub name: String,
    /// 落盘目录（仅 Files/Image；Text 为 None）。
    pub stage_directory: Option<PathBuf>,
    /// 顶层路径（Files：解压返回的顶层绝对路径；Image：落盘文件；Text：空）。
    pub top_level_paths: Vec<PathBuf>,
    /// 触发完成的最后一块信封原文。
    pub envelope_text: String,
    pub size_bytes: u64,
    /// 完成时刻（注入 Clock）。
    pub completed_at: Instant,
    /// 完成时的挂钟时间，用于跨重启显示年龄与持久化历史。
    pub completed_at_wall: SystemTime,
    pub contains_executable: bool,
    pub text_content: Option<String>,
    /// Whether the latest write into the clipboard succeeded (drives "已写回").
    pub restored: bool,
}

/// Serializable row for the receiver's UX V3 “最近接收” card.
#[derive(Clone, Debug, Serialize)]
#[serde(rename_all = "camelCase")]
pub struct RecentEntry {
    pub id: String,
    pub name: String,
    pub kind: String,
    /// `restored` | `saved` | `blocked` | `missing`
    pub status: String,
    pub size_bytes: u64,
    pub age_seconds: u64,
    pub received: u32,
    pub total: u32,
    pub missing_count: u32,
    pub stalled: bool,
}

#[derive(Default)]
struct StagedTransfer {
    kind: Option<TransferKind>,
    display_name: String,
    stage_directory: Option<PathBuf>,
    top_level_paths: Vec<PathBuf>,
    size_bytes: u64,
    contains_executable: bool,
    text_content: Option<String>,
}

struct NativeGuard {
    transfer_id: String,
    next_check: Instant,
    until: Instant,
}

/// C# `IsSafeId`：非空、≤64、全为小写 hex（0-9a-f）。
pub fn is_safe_transfer_id(id: &str) -> bool {
    !id.is_empty()
        && id.len() <= 64
        && id
            .bytes()
            .all(|b| b.is_ascii_digit() || (b'a'..=b'f').contains(&b))
}

/// 清理时认可的目录名：16 位十六进制 ID，或旧版 36 位 UUID 形状（8-4-4-4-12）。
/// 其它名字的目录一律不碰。
pub fn is_received_dir_name(name: &str) -> bool {
    let bytes = name.as_bytes();
    if bytes.len() == 16 {
        return bytes.iter().all(|b| b.is_ascii_hexdigit());
    }
    if bytes.len() != 36 {
        return false;
    }
    for (i, b) in bytes.iter().enumerate() {
        if matches!(i, 8 | 13 | 18 | 23) {
            if *b != b'-' {
                return false;
            }
        } else if !b.is_ascii_hexdigit() {
            return false;
        }
    }
    true
}

fn progress_eq(a: &Option<ReceiveProgress>, b: &Option<ReceiveProgress>) -> bool {
    match (a, b) {
        (None, None) => true,
        (Some(x), Some(y)) => {
            x.id == y.id
                && x.name == y.name
                && x.received == y.received
                && x.total == y.total
                && x.missing == y.missing
                && x.stalled == y.stalled
        }
        _ => false,
    }
}

fn path_size(path: &Path) -> u64 {
    let md = match fs::symlink_metadata(path) {
        Ok(m) => m,
        Err(_) => return 0,
    };
    if md.file_type().is_symlink() {
        return 0;
    }
    if md.is_file() {
        return md.len();
    }
    if !md.is_dir() {
        return 0;
    }
    let mut total = 0u64;
    if let Ok(rd) = fs::read_dir(path) {
        for e in rd.flatten() {
            total = total.saturating_add(path_size(&e.path()));
        }
    }
    total
}

fn is_single_normal_name(name: &str) -> bool {
    if name.is_empty() {
        return false;
    }
    let mut components = Path::new(name).components();
    matches!(
        (components.next(), components.next()),
        (Some(Component::Normal(_)), None)
    )
}

/// Convert top-level paths into relative single-segment names safe to persist and later
/// re-join under `<data>/Received/<id>`.
fn top_level_names(stage: &Path, paths: &[PathBuf]) -> Option<Vec<String>> {
    if paths.is_empty() {
        return None;
    }
    let mut names = Vec::new();
    for path in paths {
        let relative = path.strip_prefix(stage).ok()?;
        let mut components = relative.components();
        let Some(Component::Normal(name)) = components.next() else {
            return None;
        };
        if components.next().is_some() {
            return None;
        }
        let name = name.to_string_lossy().into_owned();
        if !is_single_normal_name(&name) {
            return None;
        }
        if !names.contains(&name) {
            names.push(name);
        }
    }
    Some(names)
}

fn unix_millis(time: SystemTime) -> u64 {
    time.duration_since(UNIX_EPOCH)
        .map(|d| u64::try_from(d.as_millis()).unwrap_or(u64::MAX))
        .unwrap_or(0)
}

/// 接收端状态机。
pub struct ReceiverEngine {
    platform: Arc<dyn ClipboardPlatform>,
    settings: Arc<dyn SettingsHandle>,
    clock: Arc<dyn Clock>,
    events: EventSink,
    data_dir: PathBuf,
    assembler: crate::assembler::EnvelopeAssembler,
    recent: VecDeque<CompletedTransfer>,
    completed_order: VecDeque<String>,
    completed_set: HashSet<String>,
    stall_warned: HashSet<String>,
    session_activity: HashMap<String, Instant>,
    last_progress_published: Option<ReceiveProgress>,
    stall_warn_ms: u64,
    auto_restore_deadline: Option<Instant>,
    native_guard: Option<NativeGuard>,
    last_cleanup_at: Option<Instant>,
    last_own_sequence: Option<u64>,
    wall_anchor: SystemTime,
    clock_anchor: Instant,
}

impl ReceiverEngine {
    pub fn new(
        platform: Arc<dyn ClipboardPlatform>,
        settings: Arc<dyn SettingsHandle>,
        clock: Arc<dyn Clock>,
        events: EventSink,
        data_dir: PathBuf,
    ) -> Self {
        let clock_anchor = clock.now();
        let mut engine = Self {
            platform,
            settings,
            clock,
            events,
            data_dir,
            assembler: crate::assembler::EnvelopeAssembler::new(),
            recent: VecDeque::new(),
            completed_order: VecDeque::new(),
            completed_set: HashSet::new(),
            stall_warned: HashSet::new(),
            session_activity: HashMap::new(),
            last_progress_published: None,
            stall_warn_ms: DEFAULT_STALL_WARN_MS,
            auto_restore_deadline: None,
            native_guard: None,
            last_cleanup_at: None,
            last_own_sequence: None,
            wall_anchor: SystemTime::now(),
            clock_anchor,
        };
        engine.load_recent_history();
        engine
    }

    /// 测试/调参用：停滞警告阈值（毫秒），默认 15000。范围 [1, 3_600_000]。
    pub fn set_stall_warn_ms(&mut self, ms: u64) {
        self.stall_warn_ms = ms.clamp(1, 3_600_000);
    }

    pub fn stall_warn_ms(&self) -> u64 {
        self.stall_warn_ms
    }

    /// `<data_dir>/Received`（按构造时传入的 data_dir）。
    pub fn received_dir(&self) -> PathBuf {
        self.data_dir.join(RECEIVED_DIR_NAME)
    }

    fn recent_history_path(&self) -> PathBuf {
        self.data_dir.join(RECENT_HISTORY_FILE)
    }

    fn wall_time_for(&self, now: Instant) -> SystemTime {
        let elapsed = now.saturating_duration_since(self.clock_anchor);
        self.wall_anchor
            .checked_add(elapsed)
            .unwrap_or(self.wall_anchor)
    }

    /// Atomically persist metadata for the disk-backed recent transfers. This is a
    /// best-effort cache: if it cannot be written, the received files stay intact and the
    /// next launch rebuilds what it can from `Received/`.
    fn persist_recent(&self) {
        let entries: Vec<PersistedCompletedTransfer> = self
            .recent
            .iter()
            .filter_map(|t| {
                if t.kind == TransferKind::Text {
                    return None;
                }
                let stage = t.stage_directory.as_ref()?;
                if !is_received_dir_name(&t.id) || stage != &self.received_dir().join(&t.id) {
                    return None;
                }
                let names = top_level_names(stage, &t.top_level_paths)?;
                Some(PersistedCompletedTransfer {
                    id: t.id.clone(),
                    kind: t.kind.as_str().to_string(),
                    name: t.name.clone(),
                    size_bytes: t.size_bytes,
                    completed_at_ms: unix_millis(t.completed_at_wall),
                    top_level_names: names,
                })
            })
            .collect();
        let history = RecentHistoryFile {
            version: RECENT_HISTORY_VERSION,
            entries,
        };
        let Ok(bytes) = serde_json::to_vec(&history) else {
            return;
        };
        if fs::create_dir_all(&self.data_dir).is_err() {
            return;
        }
        let nonce = SystemTime::now()
            .duration_since(UNIX_EPOCH)
            .map(|d| d.as_nanos())
            .unwrap_or(0);
        let temp = self.data_dir.join(format!(
            ".{}.{}.{}.tmp",
            RECENT_HISTORY_FILE,
            std::process::id(),
            nonce
        ));
        let Ok(mut file) = fs::OpenOptions::new()
            .write(true)
            .create_new(true)
            .open(&temp)
        else {
            return;
        };
        let written = file.write_all(&bytes).and_then(|_| file.sync_all()).is_ok();
        drop(file);
        if !written || fs::rename(&temp, self.recent_history_path()).is_err() {
            let _ = fs::remove_file(&temp);
        }
    }

    /// Load persisted disk-backed history. If there is no readable history file (first run
    /// after upgrading from a version that only kept history in memory), recover the newest
    /// valid `Received/<id>/` directories from disk instead.
    fn load_recent_history(&mut self) {
        let path = self.recent_history_path();
        let existed = fs::metadata(&path).is_ok();
        if let Ok(bytes) = fs::read(&path) {
            if let Ok(history) = serde_json::from_slice::<RecentHistoryFile>(&bytes) {
                if history.version == RECENT_HISTORY_VERSION {
                    let skip = history.entries.len().saturating_sub(MAX_RECENT_TRANSFERS);
                    for persisted in history.entries.into_iter().skip(skip) {
                        if let Some(transfer) = self.rehydrate_persisted(persisted) {
                            let id = transfer.id.clone();
                            self.recent.push_back(transfer);
                            self.mark_completed(&id);
                        }
                    }
                    self.persist_recent();
                    return;
                }
            }
        }
        self.recover_legacy_recent_from_disk();
        if existed || !self.recent.is_empty() {
            self.persist_recent();
        }
    }

    fn rehydrate_persisted(
        &self,
        persisted: PersistedCompletedTransfer,
    ) -> Option<CompletedTransfer> {
        if !is_received_dir_name(&persisted.id) || persisted.completed_at_ms == 0 {
            return None;
        }
        let kind = match persisted.kind.as_str() {
            "files" => TransferKind::Files,
            "image" => TransferKind::Image,
            _ => return None,
        };
        let completed_at_wall =
            UNIX_EPOCH.checked_add(Duration::from_millis(persisted.completed_at_ms))?;
        let stage = self.received_dir().join(&persisted.id);
        let stage_meta = fs::symlink_metadata(&stage).ok()?;
        if stage_meta.file_type().is_symlink() || !stage_meta.is_dir() {
            return None;
        }
        let mut paths = Vec::new();
        for name in &persisted.top_level_names {
            if !is_single_normal_name(name) {
                continue;
            }
            let path = stage.join(name);
            let Ok(meta) = fs::symlink_metadata(&path) else {
                continue;
            };
            if meta.file_type().is_symlink() {
                continue;
            }
            paths.push(path);
        }
        if paths.is_empty() {
            return None;
        }
        if kind == TransferKind::Image {
            if paths.len() != 1
                || !fs::metadata(&paths[0])
                    .map(|m| m.is_file())
                    .unwrap_or(false)
            {
                return None;
            }
        }
        let computed_size = paths
            .iter()
            .fold(0u64, |total, p| total.saturating_add(path_size(p)));
        let name = if persisted.name.trim().is_empty() {
            match kind {
                TransferKind::Image => "图片".to_string(),
                _ => "文件包".to_string(),
            }
        } else {
            persisted.name
        };
        let contains_executable = contains_executable_paths(&paths);
        Some(CompletedTransfer {
            id: persisted.id,
            kind,
            name,
            stage_directory: Some(stage),
            top_level_paths: paths,
            envelope_text: String::new(),
            size_bytes: if computed_size == 0 {
                persisted.size_bytes
            } else {
                computed_size
            },
            completed_at: self.clock_anchor,
            completed_at_wall,
            contains_executable,
            text_content: None,
            // A fresh process has not written these back to the clipboard yet. Do not
            // claim "已写回" until the user chooses "再次粘贴" in this session.
            restored: false,
        })
    }

    /// Rebuild history for packages left by versions that did not persist recent metadata.
    fn recover_legacy_recent_from_disk(&mut self) {
        let root = self.received_dir();
        let Ok(entries) = fs::read_dir(&root) else {
            return;
        };
        let mut candidates: Vec<(SystemTime, String, PathBuf)> = Vec::new();
        for entry in entries.flatten() {
            let id = entry.file_name().to_string_lossy().into_owned();
            if !is_received_dir_name(&id) {
                continue;
            }
            let stage = entry.path();
            let Ok(meta) = fs::symlink_metadata(&stage) else {
                continue;
            };
            if meta.file_type().is_symlink() || !meta.is_dir() {
                continue;
            }
            let modified = meta.modified().unwrap_or(UNIX_EPOCH);
            candidates.push((modified, id, stage));
        }
        // Newest directory first, so only the ten newest valid packages are recovered.
        candidates.sort_by(|a, b| b.0.cmp(&a.0));
        let mut recovered = Vec::new();
        for (modified, id, stage) in candidates {
            if recovered.len() >= MAX_RECENT_TRANSFERS {
                break;
            }
            let Ok(children) = fs::read_dir(&stage) else {
                continue;
            };
            let mut paths: Vec<PathBuf> = children
                .flatten()
                .filter_map(|child| {
                    let Ok(meta) = child.metadata() else {
                        return None;
                    };
                    if meta.file_type().is_symlink() {
                        return None;
                    }
                    Some(child.path())
                })
                .collect();
            if paths.is_empty() {
                continue;
            }
            paths.sort();
            let single_file = paths.len() == 1
                && fs::metadata(&paths[0])
                    .map(|meta| meta.is_file() && meta.len() <= 16 * 1024 * 1024)
                    .unwrap_or(false);
            let kind = if single_file
                && fs::read(&paths[0])
                    .ok()
                    .and_then(|bytes| decode_image(&bytes).ok())
                    .is_some()
            {
                TransferKind::Image
            } else {
                TransferKind::Files
            };
            let name = if paths.len() == 1 {
                paths[0]
                    .file_name()
                    .map(|n| n.to_string_lossy().into_owned())
                    .unwrap_or_else(|| "文件包".to_string())
            } else {
                format!("文件包（{} 项）", paths.len())
            };
            let size_bytes = paths
                .iter()
                .fold(0u64, |total, p| total.saturating_add(path_size(p)));
            recovered.push(CompletedTransfer {
                id,
                kind,
                name,
                stage_directory: Some(stage),
                contains_executable: contains_executable_paths(&paths),
                top_level_paths: paths,
                envelope_text: String::new(),
                size_bytes,
                completed_at: self.clock_anchor,
                completed_at_wall: modified,
                text_content: None,
                restored: false,
            });
        }
        for transfer in recovered.into_iter().rev() {
            let id = transfer.id.clone();
            self.recent.push_back(transfer);
            self.mark_completed(&id);
        }
    }

    pub fn is_restore_pending(&self) -> bool {
        self.auto_restore_deadline.is_some()
    }

    pub fn last_own_sequence(&self) -> Option<u64> {
        self.last_own_sequence
    }

    pub fn last_cleanup_at(&self) -> Option<Instant> {
        self.last_cleanup_at
    }

    pub fn has_completed(&self) -> bool {
        !self.recent.is_empty()
    }

    /// 最近一次完成的接收。
    pub fn latest(&self) -> Option<&CompletedTransfer> {
        self.recent.back()
    }

    /// 最近接收（旧→新，最多 10 条）。
    pub fn recent_transfers(&self) -> &VecDeque<CompletedTransfer> {
        &self.recent
    }

    /// Newest completed rows first, followed by incomplete sessions. Pure read model used by
    /// settings state and tray actions; ages are derived from the injected clock.
    pub fn recent_entries(&self) -> Vec<RecentEntry> {
        let settings = self.settings.snapshot();
        let now = self.clock.now();
        let mut rows: Vec<RecentEntry> = self
            .recent
            .iter()
            .rev()
            .map(|t| {
                let blocked = t.contains_executable && !settings.allow_executable_paste;
                let status = if t.restored {
                    "restored"
                } else if blocked {
                    "blocked"
                } else {
                    "saved"
                };
                RecentEntry {
                    id: t.id.clone(),
                    name: t.name.clone(),
                    kind: t.kind.as_str().to_string(),
                    status: status.to_string(),
                    size_bytes: t.size_bytes,
                    age_seconds: self
                        .wall_time_for(now)
                        .duration_since(t.completed_at_wall)
                        .unwrap_or(Duration::ZERO)
                        .as_secs(),
                    received: 0,
                    total: 0,
                    missing_count: 0,
                    stalled: false,
                }
            })
            .collect();
        let mut sessions = self.assembler.in_progress_sessions();
        sessions.sort_by_key(|s| std::cmp::Reverse(s.last_update));
        for s in sessions {
            // An active transfer belongs to the progress surface; only surface an
            // incomplete session in "最近接收" once the stall warning has fired.
            if !self.stall_warned.contains(&s.id) {
                continue;
            }
            rows.push(RecentEntry {
                id: s.id.clone(),
                name: if s.name.trim().is_empty() {
                    "未命名文件".to_string()
                } else {
                    s.name.clone()
                },
                kind: "files".into(),
                status: "missing".into(),
                size_bytes: 0,
                age_seconds: now.saturating_duration_since(s.last_update).as_secs(),
                received: s.received_parts,
                total: s.total_parts,
                missing_count: s.missing_parts.len() as u32,
                stalled: true,
            });
        }
        rows
    }

    pub fn has_in_progress(&self) -> bool {
        self.assembler.session_count() > 0
    }

    /// 当前进行中会话（内部按 last_update 升序）。
    pub fn in_progress_sessions(&self) -> Vec<crate::assembler::AssemblyProgress> {
        self.assembler.in_progress_sessions()
    }

    pub fn progress_for(&self, id: &str) -> Option<crate::assembler::AssemblyProgress> {
        self.assembler.try_get_progress(id)
    }

    /// 当前对外发布的进度（None = 进度窗隐藏）。
    pub fn published_progress(&self) -> Option<&ReceiveProgress> {
        self.last_progress_published.as_ref()
    }

    fn toast_spec(&mut self, spec: ToastSpec) {
        (self.events)(EngineEvent::Toast(spec));
    }

    fn toast(&mut self, level: ToastLevel, title: &str, body: String, duration_ms: u32) {
        let variant = match level {
            ToastLevel::Error => "warning",
            ToastLevel::Warn => "warning",
            _ => "info",
        };
        self.toast_spec(ToastSpec {
            kind: "receiver".into(),
            level,
            variant: variant.into(),
            title: title.to_string(),
            body,
            note: String::new(),
            index: None,
            total: None,
            action: None,
            duration_ms,
            update: false,
        });
    }

    fn state_key(&self) -> String {
        let restored = self.recent.iter().filter(|t| t.restored).count();
        let sessions = self
            .assembler
            .in_progress_sessions()
            .iter()
            .map(|s| {
                format!(
                    "{}:{}:{}:{}",
                    s.id,
                    s.received_parts,
                    s.total_parts,
                    self.stall_warned.contains(&s.id)
                )
            })
            .collect::<Vec<_>>()
            .join(",");
        format!(
            "{}|{}|{}|{}|{}",
            self.recent.len(),
            self.recent.back().map(|t| t.id.as_str()).unwrap_or(""),
            restored,
            self.assembler.session_count(),
            sessions
        )
    }

    fn emit_state_if_changed(&mut self, before: String) {
        if self.state_key() != before {
            (self.events)(EngineEvent::StateChanged);
        }
    }

    fn publish_progress(&mut self, info: Option<ReceiveProgress>) {
        if progress_eq(&self.last_progress_published, &info) {
            return;
        }
        self.last_progress_published = info.clone();
        (self.events)(EngineEvent::ReceiveProgress(info));
    }

    /// 剪贴板文本快照入口：只有 `ClipboardContent::Text` 且 receiver 模式才处理。
    pub fn on_text_snapshot(&mut self, snapshot: ClipboardSnapshot) {
        let before = self.state_key();
        self.handle_text_snapshot(snapshot);
        self.emit_state_if_changed(before);
    }

    fn handle_text_snapshot(&mut self, snapshot: ClipboardSnapshot) {
        let settings = self.settings.snapshot();
        if settings.mode != MODE_RECEIVER {
            return;
        }
        let ClipboardContent::Text(text) = snapshot.content else {
            return;
        };
        self.handle_envelope_text(&text, &settings);
    }

    fn received_size_suffix(text: &str) -> String {
        format!(
            "（收到 {}，按字符）",
            envelope_size(envelope_char_len(text))
        )
    }

    fn envelope_error_toast(&mut self, reason: &str, text: &str) {
        let msg = format!("{reason}{}", Self::received_size_suffix(text));
        self.toast(ToastLevel::Warn, "信封损坏或通道截断", msg, 5000);
    }

    fn handle_envelope_text(&mut self, text: &str, settings: &AppSettings) {
        if text.is_empty() || !looks_like_envelope(text) {
            return;
        }
        let part = match try_parse(text) {
            Ok(p) => p,
            Err(e) => {
                self.envelope_error_toast(&e.to_string(), text);
                return;
            }
        };
        let id = part.id.clone();
        if self.completed_set.contains(&id) {
            self.schedule_auto_restore(settings);
            return;
        }
        let result = match self.assembler.add_part(part) {
            Ok(r) => r,
            Err(e) => {
                self.session_activity.remove(&id);
                self.stall_warned.remove(&id);
                self.envelope_error_toast(&e.to_string(), text);
                return;
            }
        };
        if !result.complete {
            if !result.duplicate_part {
                self.report_receive_progress(&id);
            }
            return;
        }
        if self.completed_set.contains(&result.id) {
            return;
        }
        let Some(package) = result.package else {
            self.envelope_error_toast("组装完成但内容为空", text);
            return;
        };
        self.session_activity.remove(&result.id);
        self.stall_warned.remove(&result.id);
        self.complete_transfer(&result.id, package, text.to_string(), settings);
    }

    fn to_info(p: &crate::assembler::AssemblyProgress, stalled: bool) -> ReceiveProgress {
        ReceiveProgress {
            id: p.id.clone(),
            name: p.name.clone(),
            received: p.received_parts,
            total: p.total_parts,
            missing: p.missing_parts.clone(),
            stalled,
        }
    }

    fn report_receive_progress(&mut self, id: &str) {
        let Some(progress) = self.assembler.try_get_progress(id) else {
            return;
        };
        let now = self.clock.now();
        self.session_activity.insert(id.to_string(), now);
        self.stall_warned.remove(id);
        let info = Self::to_info(&progress, false);
        self.publish_progress(Some(info));
    }

    /// 发布“最近更新的进行中会话”的进度；无会话或最旧已超过 5 分钟 → 隐藏。
    fn report_current_progress_or_hide(&mut self) {
        let sessions = self.assembler.in_progress_sessions();
        if sessions.is_empty() {
            self.publish_progress(None);
            return;
        }
        let now = self.clock.now();
        let mut latest_idx = 0usize;
        let mut latest_act = self
            .session_activity
            .get(&sessions[0].id)
            .copied()
            .unwrap_or(sessions[0].last_update);
        for (i, s) in sessions.iter().enumerate().skip(1) {
            let act = self
                .session_activity
                .get(&s.id)
                .copied()
                .unwrap_or(s.last_update);
            if act >= latest_act {
                latest_idx = i;
                latest_act = act;
            }
        }
        if now.saturating_duration_since(latest_act)
            >= Duration::from_millis(STALE_PROGRESS_HIDE_MS)
        {
            self.publish_progress(None);
            return;
        }
        let s = &sessions[latest_idx];
        let stalled = self.stall_warned.contains(&s.id);
        let info = Self::to_info(s, stalled);
        self.publish_progress(Some(info));
    }

    /// 周期检查：停滞 15 秒警告（每个会话只一次）、刷新/收起进度窗。
    fn check_progress_and_stalls(&mut self, now: Instant) {
        let settings = self.settings.snapshot();
        if settings.mode != MODE_RECEIVER {
            self.auto_restore_deadline = None;
            if self.last_progress_published.is_some() {
                self.publish_progress(None);
            }
            return;
        }
        let sessions = self.assembler.in_progress_sessions();
        if sessions.is_empty() {
            self.session_activity.clear();
            self.stall_warned.clear();
            if self.last_progress_published.is_some() {
                self.publish_progress(None);
            }
            return;
        }
        for s in &sessions {
            let act = self
                .session_activity
                .get(&s.id)
                .copied()
                .unwrap_or(s.last_update);
            let idle_ms = now.saturating_duration_since(act).as_millis() as u64;
            if idle_ms >= self.stall_warn_ms && !self.stall_warned.contains(&s.id) {
                self.stall_warned.insert(s.id.clone());
                let display = if s.name.trim().is_empty() {
                    format!("信封 {}", s.id)
                } else {
                    format!("「{}」", s.name)
                };
                let mut missing = s.missing_text();
                if missing.is_empty() {
                    missing = s.total_parts.saturating_sub(s.received_parts).to_string();
                }
                self.toast(
                    ToastLevel::Warn,
                    "接收不完整",
                    format!("{display}缺 {missing} 块。请让发送方重发。"),
                    8000,
                );
            }
        }
        self.report_current_progress_or_hide();
    }

    fn add_recent(&mut self, t: CompletedTransfer) {
        self.recent.push_back(t);
        while self.recent.len() > MAX_RECENT_TRANSFERS {
            self.recent.pop_front();
        }
        self.persist_recent();
    }

    fn mark_completed(&mut self, id: &str) {
        self.stall_warned.remove(id);
        if self.completed_set.insert(id.to_string()) {
            self.completed_order.push_back(id.to_string());
            while self.completed_order.len() > MAX_COMPLETED_IDS {
                if let Some(old) = self.completed_order.pop_front() {
                    self.completed_set.remove(&old);
                }
            }
        }
    }

    fn schedule_auto_restore(&mut self, settings: &AppSettings) {
        if settings.mode != MODE_RECEIVER || !settings.auto_restore_on_receive {
            return;
        }
        if self.recent.is_empty() {
            return;
        }
        self.auto_restore_deadline =
            Some(self.clock.now() + Duration::from_millis(AUTO_RESTORE_QUIET_MS));
    }

    /// 把最近接收写回剪贴板。成功（含写回）返回 true。
    fn try_auto_restore(&mut self, transfer: &CompletedTransfer, settings: &AppSettings) -> bool {
        if settings.mode != MODE_RECEIVER {
            return false;
        }
        if transfer.contains_executable && !settings.allow_executable_paste {
            return false;
        }
        let native = match transfer.kind {
            TransferKind::Files => {
                let paths: Vec<PathBuf> = transfer
                    .top_level_paths
                    .iter()
                    .filter(|p| p.exists())
                    .cloned()
                    .collect();
                if paths.is_empty() {
                    return false;
                }
                NativeClipboard::Files { paths }
            }
            TransferKind::Image => {
                let Some(path) = transfer.top_level_paths.first() else {
                    return false;
                };
                if !path.exists() {
                    return false;
                }
                let Ok(bytes) = fs::read(path) else {
                    return false;
                };
                let Ok(payload) = decode_image(&bytes) else {
                    return false;
                };
                NativeClipboard::Image {
                    payload,
                    add_file: Some(path.clone()),
                }
            }
            TransferKind::Text => {
                NativeClipboard::Text(transfer.text_content.clone().unwrap_or_default())
            }
        };
        match self.platform.write(ClipboardWrite::Native(native)) {
            Ok(receipt) => {
                self.last_own_sequence = Some(receipt.sequence);
                true
            }
            Err(_) => false,
        }
    }

    /// Write native clipboard data and, after success, watch it for a short while. Some
    /// remote-desktop bridges still finish their own clipboard transaction a few hundred
    /// milliseconds after handing over the text. Without this guard that late write can
    /// replace the just-restored file list with an empty or stale envelope clipboard.
    fn restore_native_with_guard(
        &mut self,
        transfer: &CompletedTransfer,
        settings: &AppSettings,
    ) -> bool {
        if !self.try_auto_restore(transfer, settings) {
            return false;
        }
        let now = self.clock.now();
        self.native_guard = Some(NativeGuard {
            transfer_id: transfer.id.clone(),
            next_check: now + Duration::from_millis(NATIVE_GUARD_INTERVAL_MS),
            until: now + Duration::from_millis(NATIVE_GUARD_WINDOW_MS),
        });
        true
    }

    fn defer_native_guard(&mut self, now: Instant) {
        let Some(guard) = self.native_guard.as_mut() else {
            return;
        };
        let next = now + Duration::from_millis(NATIVE_GUARD_INTERVAL_MS);
        if next < guard.until {
            guard.next_check = next;
        } else {
            self.native_guard = None;
        }
    }

    /// Re-assert a just-restored native clipboard if the bridge overwrote it with nothing or
    /// the same transfer's envelope. Any other clipboard content belongs to the user and
    /// cancels the guard. A different envelope is a new incoming transfer and is left alone.
    fn tick_native_guard(&mut self, now: Instant) {
        let Some(guard) = self.native_guard.as_ref() else {
            return;
        };
        if now < guard.next_check {
            return;
        }
        if now >= guard.until {
            self.native_guard = None;
            return;
        }
        let settings = self.settings.snapshot();
        if settings.mode != MODE_RECEIVER || !settings.auto_restore_on_receive {
            self.native_guard = None;
            return;
        }
        let transfer_id = guard.transfer_id.clone();
        let Some(transfer) = self.recent.iter().find(|t| t.id == transfer_id).cloned() else {
            self.native_guard = None;
            return;
        };
        match self.platform.change_count() {
            Ok(seq) if Some(seq) == self.last_own_sequence => {
                self.defer_native_guard(now);
                return;
            }
            Err(_) => {
                self.defer_native_guard(now);
                return;
            }
            _ => {}
        }
        let should_reassert = match self.platform.read(crate::model::ReadFlags::ALL) {
            Ok(None) => true,
            Ok(Some(snap)) => match snap.content {
                ClipboardContent::Text(text) if text.is_empty() => true,
                ClipboardContent::Text(text) => try_parse(&text)
                    .map(|part| part.id == transfer.id)
                    .unwrap_or(false),
                ClipboardContent::FileList(_) | ClipboardContent::Image(_) => false,
            },
            Err(_) => {
                self.defer_native_guard(now);
                return;
            }
        };
        if should_reassert && self.try_auto_restore(&transfer, &settings) {
            if let Some(t) = self.recent.iter_mut().find(|t| t.id == transfer.id) {
                t.restored = true;
            }
            self.persist_recent();
            self.defer_native_guard(now);
        } else if should_reassert {
            // The clipboard may still be busy with the bridge; retry before the window ends.
            self.defer_native_guard(now);
        } else {
            self.native_guard = None;
        }
    }

    fn tick_auto_restore(&mut self, now: Instant) {
        let Some(deadline) = self.auto_restore_deadline else {
            return;
        };
        if now < deadline {
            return;
        }
        self.auto_restore_deadline = None;
        let settings = self.settings.snapshot();
        if settings.mode != MODE_RECEIVER || !settings.auto_restore_on_receive {
            return;
        }
        let Some(transfer) = self.recent.back().cloned() else {
            return;
        };
        // 剪贴板仍是本程序刚写入的原生内容 → 不动
        match self.platform.change_count() {
            Ok(seq) if Some(seq) == self.last_own_sequence => return,
            Err(_) => return,
            _ => {}
        }
        // 用户已复制非信封内容（文本/文件/图片）→ 让路；仍是信封文本或空 → 继续。
        match self.platform.read(crate::model::ReadFlags::ALL) {
            Ok(None) => {}
            Ok(Some(snap)) => match snap.content {
                ClipboardContent::Text(t) => {
                    if !t.is_empty() && !looks_like_envelope(&t) {
                        return;
                    }
                }
                ClipboardContent::FileList(_) | ClipboardContent::Image(_) => return,
            },
            Err(_) => return,
        }
        if self.restore_native_with_guard(&transfer, &settings) {
            if let Some(t) = self.recent.iter_mut().find(|t| t.id == transfer.id) {
                t.restored = true;
            }
        }
    }

    /// 驱动定时逻辑（`now` 传 `clock.now()`；建议 ≤50ms 调用一次）。
    pub fn tick(&mut self, now: Instant) {
        let before = self.state_key();
        self.tick_auto_restore(now);
        self.tick_native_guard(now);
        self.check_progress_and_stalls(now);
        self.emit_state_if_changed(before);
    }

    /// 把最近一次接收写回剪贴板（托盘“粘贴最近接收”）。成功写回 true。
    pub fn paste_latest(&mut self) -> bool {
        let before = self.state_key();
        let ok = self.paste_latest_inner();
        self.emit_state_if_changed(before);
        ok
    }

    fn paste_latest_inner(&mut self) -> bool {
        let settings = self.settings.snapshot();
        if settings.mode != MODE_RECEIVER {
            return false;
        }
        let Some(transfer) = self.recent.back().cloned() else {
            self.toast(
                ToastLevel::Info,
                "还没有收到可粘贴的内容",
                "收到文件包或图片后会显示在这里。".into(),
                3000,
            );
            return false;
        };
        self.paste_received_inner(&transfer.id, &settings)
    }

    /// 把最近记录中的指定一条重新写入剪贴板（“最近接收”行的再次粘贴）。
    pub fn paste_received(&mut self, id: &str) -> bool {
        let before = self.state_key();
        let settings = self.settings.snapshot();
        let ok = if settings.mode == MODE_RECEIVER && is_received_dir_name(id) {
            self.paste_received_inner(id, &settings)
        } else {
            false
        };
        self.emit_state_if_changed(before);
        ok
    }

    fn paste_received_inner(&mut self, id: &str, settings: &AppSettings) -> bool {
        let Some(transfer) = self.recent.iter().find(|t| t.id == id).cloned() else {
            return false;
        };
        if transfer.contains_executable && !settings.allow_executable_paste {
            self.toast_spec(ToastSpec {
                kind: "receiver".into(),
                level: ToastLevel::Warn,
                variant: "warning".into(),
                title: "已保存，未写回剪贴板".into(),
                body: format!("「{}」含可执行文件，已存入接收目录。", transfer.name),
                note: String::new(),
                index: None,
                total: None,
                action: Some(ToastAction {
                    action: "open-position".into(),
                    label: "打开位置".into(),
                    target: transfer.id.clone(),
                }),
                duration_ms: 7000,
                update: false,
            });
            return false;
        }
        if self.restore_native_with_guard(&transfer, &settings) {
            if let Some(t) = self.recent.iter_mut().find(|t| t.id == transfer.id) {
                t.restored = true;
            }
            self.persist_recent();
            self.toast_spec(ToastSpec {
                kind: "receiver".into(),
                level: ToastLevel::Success,
                variant: "success".into(),
                title: "已重新放入剪贴板".into(),
                body: format!("「{}」可以直接粘贴。", transfer.name),
                note: String::new(),
                index: None,
                total: None,
                action: None,
                duration_ms: 4000,
                update: false,
            });
            true
        } else {
            self.toast(
                ToastLevel::Error,
                "写回剪贴板失败",
                format!("未能放入「{}」，请稍后再试。", transfer.name),
                5000,
            );
            false
        }
    }

    fn stage_transfer(
        &self,
        id: &str,
        package: &TransferPackage,
    ) -> Result<StagedTransfer, String> {
        if !is_safe_transfer_id(id) {
            return Err("信封 Id 非法".into());
        }
        let root = self.received_dir();
        match package.kind {
            TransferKind::Files => {
                fs::create_dir_all(&root).map_err(|e| format!("创建接收目录失败：{e}"))?;
                let stage = root.join(id);
                if stage.exists() {
                    fs::remove_dir_all(&stage).map_err(|e| format!("清理旧接收目录失败：{e}"))?;
                }
                let extracted = extract_zip(&package.payload, &stage, &ExtractLimits::default())
                    .map_err(|e| e.to_string())?;
                if extracted.top_level_paths.is_empty() {
                    let _ = fs::remove_dir_all(&stage);
                    return Err("文件包为空或已损坏".into());
                }
                let contains_executable =
                    contains_executable_entries(&package.payload).map_err(|e| e.to_string())?;
                let display_name = if package.name.trim().is_empty() {
                    "文件包".to_string()
                } else {
                    package.name.clone()
                };
                let mut size_bytes = 0u64;
                for p in &extracted.top_level_paths {
                    size_bytes = size_bytes.saturating_add(path_size(p));
                }
                if size_bytes == 0 {
                    size_bytes = package.payload.len() as u64;
                }
                Ok(StagedTransfer {
                    kind: Some(TransferKind::Files),
                    display_name,
                    stage_directory: Some(stage),
                    top_level_paths: extracted.top_level_paths,
                    size_bytes,
                    contains_executable,
                    text_content: None,
                })
            }
            TransferKind::Image => {
                fs::create_dir_all(&root).map_err(|e| format!("创建接收目录失败：{e}"))?;
                let stage = root.join(id);
                if stage.exists() {
                    fs::remove_dir_all(&stage).map_err(|e| format!("清理旧接收目录失败：{e}"))?;
                }
                fs::create_dir_all(&stage).map_err(|e| format!("创建接收目录失败：{e}"))?;
                let extension = sniff_image_extension(&package.payload);
                let file_name = sanitize_image_file_name(&package.name, extension);
                // 双保险：文件名必须是单个普通路径段，不能是绝对路径/含分隔符/./..
                let path = Path::new(&file_name);
                let mut comps = path.components();
                let single_normal = matches!(
                    (comps.next(), comps.next()),
                    (Some(Component::Normal(_)), None)
                );
                if !single_normal {
                    let _ = fs::remove_dir_all(&stage);
                    return Err("图片名称非法".into());
                }
                let file_path = stage.join(&file_name);
                if !file_path.starts_with(&stage) {
                    let _ = fs::remove_dir_all(&stage);
                    return Err("图片名称非法".into());
                }
                fs::write(&file_path, &package.payload)
                    .map_err(|e| format!("写入图片文件失败：{e}"))?;
                Ok(StagedTransfer {
                    kind: Some(TransferKind::Image),
                    display_name: file_name,
                    stage_directory: Some(stage),
                    top_level_paths: vec![file_path],
                    size_bytes: package.payload.len() as u64,
                    contains_executable: false,
                    text_content: None,
                })
            }
            TransferKind::Text => {
                let text = String::from_utf8_lossy(&package.payload).into_owned();
                let display_name = if package.name.trim().is_empty() {
                    "文本".to_string()
                } else {
                    package.name.clone()
                };
                Ok(StagedTransfer {
                    kind: Some(TransferKind::Text),
                    display_name,
                    stage_directory: None,
                    top_level_paths: Vec::new(),
                    size_bytes: package.payload.len() as u64,
                    contains_executable: false,
                    text_content: Some(text),
                })
            }
        }
    }

    fn complete_transfer(
        &mut self,
        id: &str,
        package: TransferPackage,
        envelope_text: String,
        settings: &AppSettings,
    ) {
        self.native_guard = None;
        let staged = match self.stage_transfer(id, &package) {
            Ok(s) => s,
            Err(msg) => {
                // 外层 catch：清理 stage 目录并报“接收失败：…”
                if package.kind != TransferKind::Text && is_safe_transfer_id(id) {
                    let _ = fs::remove_dir_all(self.received_dir().join(id));
                }
                self.toast(ToastLevel::Error, "接收失败", msg, 5000);
                return;
            }
        };
        let kind = staged.kind.unwrap_or(TransferKind::Text);
        let now = self.clock.now();
        let mut transfer = CompletedTransfer {
            id: id.to_string(),
            kind,
            name: staged.display_name,
            stage_directory: staged.stage_directory,
            top_level_paths: staged.top_level_paths,
            envelope_text,
            size_bytes: staged.size_bytes,
            completed_at: now,
            completed_at_wall: self.wall_time_for(now),
            contains_executable: staged.contains_executable,
            text_content: staged.text_content,
            restored: false,
        };
        let restored =
            settings.auto_restore_on_receive && self.restore_native_with_guard(&transfer, settings);
        transfer.restored = restored;
        self.add_recent(transfer.clone());
        self.mark_completed(id);
        self.report_current_progress_or_hide();
        (self.events)(EngineEvent::ReceiveCompleted(CompletedSummary {
            id: transfer.id.clone(),
            name: transfer.name.clone(),
            kind: transfer.kind.as_str().to_string(),
            // files/image 已落盘；text 只在内存/剪贴板
            saved: transfer.kind != TransferKind::Text,
            restored,
        }));
        let blocked = transfer.contains_executable && !settings.allow_executable_paste;
        if restored {
            self.toast_spec(ToastSpec {
                kind: "receiver".into(),
                level: ToastLevel::Success,
                variant: "success".into(),
                title: format!("已收到「{}」", transfer.name),
                body: "已放进剪贴板，直接粘贴。".into(),
                note: String::new(),
                index: None,
                total: None,
                action: None,
                duration_ms: 4000,
                update: false,
            });
        } else if blocked {
            self.toast_spec(ToastSpec {
                kind: "receiver".into(),
                level: ToastLevel::Warn,
                variant: "warning".into(),
                title: "已保存，未写回剪贴板".into(),
                body: format!("「{}」含可执行文件，已存入接收目录。", transfer.name),
                note: String::new(),
                index: None,
                total: None,
                action: Some(ToastAction {
                    action: "open-position".into(),
                    label: "打开位置".into(),
                    target: transfer.id.clone(),
                }),
                duration_ms: 7000,
                update: false,
            });
        } else if !settings.auto_restore_on_receive {
            self.toast(
                ToastLevel::Info,
                "已收到，已保存",
                format!("「{}」已存入接收目录，可稍后粘贴。", transfer.name),
                5000,
            );
        } else {
            self.toast(
                ToastLevel::Warn,
                "已收到，写回剪贴板失败",
                format!("「{}」已存入接收目录，可稍后再次粘贴。", transfer.name),
                6000,
            );
        }
        self.cleanup_old_received(false);
    }

    /// 清理 `Received/` 下超过保留期（3/7/30 天）且不在最近 10 条接收记录里的目录。
    /// - 只处理名字为 16 位 hex 或旧 36 位 UUID 形状的目录；不跟随符号链接；
    /// - 非法 `force=false` 时限流：10 分钟内只扫描一次（首次总是扫描）；`force=true` 忽略节流；
    /// - 按目录修改时间判断（与注入 Clock 对齐的挂钟时间比较）；错误全部忽略。
    pub fn cleanup_old_received(&mut self, force: bool) {
        let now = self.clock.now();
        if !force {
            if let Some(last) = self.last_cleanup_at {
                if now.saturating_duration_since(last) < Duration::from_secs(CLEANUP_INTERVAL_SECS)
                {
                    return;
                }
            }
        }
        self.last_cleanup_at = Some(now);
        let settings = self.settings.snapshot();
        let days = normalize_retention_days(settings.receive_retention_days);
        let root = self.received_dir();
        if !root.is_dir() {
            return;
        }
        let keep: HashSet<String> = self
            .recent
            .iter()
            .filter_map(|t| {
                t.stage_directory
                    .as_ref()
                    .and_then(|p| p.file_name())
                    .map(|n| n.to_string_lossy().to_lowercase())
            })
            .collect();
        let elapsed = now.saturating_duration_since(self.clock_anchor);
        let wall_now = self
            .wall_anchor
            .checked_add(elapsed)
            .unwrap_or(self.wall_anchor);
        let retention = Duration::from_secs(days as u64 * 86_400);
        let Ok(rd) = fs::read_dir(&root) else {
            return;
        };
        for entry in rd.flatten() {
            let name = entry.file_name().to_string_lossy().to_string();
            if !is_received_dir_name(&name) {
                continue;
            }
            let Ok(ft) = entry.file_type() else { continue };
            if ft.is_symlink() || !ft.is_dir() {
                continue;
            }
            if keep.contains(&name.to_lowercase()) {
                continue;
            }
            let Ok(md) = fs::metadata(entry.path()) else {
                continue;
            };
            let Ok(modified) = md.modified() else {
                continue;
            };
            let old = match wall_now.duration_since(modified) {
                Ok(age) => age > retention,
                Err(_) => false, // mtime 在未来 → 保留
            };
            if old {
                let _ = fs::remove_dir_all(entry.path());
            }
        }
    }
}

#[cfg(test)]
mod ux_v3_recent_tests {
    use super::*;
    use crate::envelope::encode_parts;
    use crate::model::{PlatformError, ReadFlags, WriteReceipt};
    use std::sync::Mutex;

    struct TestClock(Mutex<Instant>);

    impl Clock for TestClock {
        fn now(&self) -> Instant {
            *self.0.lock().unwrap()
        }
    }

    struct TestSettings(Mutex<AppSettings>);

    impl SettingsHandle for TestSettings {
        fn snapshot(&self) -> AppSettings {
            self.0.lock().unwrap().clone()
        }
    }

    struct ReadOnlyPlatform;

    impl ClipboardPlatform for ReadOnlyPlatform {
        fn change_count(&self) -> Result<u64, PlatformError> {
            Ok(1)
        }

        fn read(&self, _flags: ReadFlags) -> Result<Option<ClipboardSnapshot>, PlatformError> {
            Ok(None)
        }

        fn write(&self, _write: ClipboardWrite) -> Result<WriteReceipt, PlatformError> {
            Err(PlatformError::new("接收测试不应写剪贴板"))
        }
    }

    struct ScriptedState {
        sequence: u64,
        content: Option<ClipboardContent>,
        writes: usize,
    }

    struct ScriptedPlatform {
        state: Mutex<ScriptedState>,
    }

    impl ScriptedPlatform {
        fn new() -> Self {
            Self {
                state: Mutex::new(ScriptedState {
                    sequence: 0,
                    content: None,
                    writes: 0,
                }),
            }
        }

        /// Simulate another clipboard owner replacing our write.
        fn interrupt(&self, content: Option<ClipboardContent>) {
            let mut state = self.state.lock().unwrap();
            state.sequence += 1;
            state.content = content;
        }

        fn text(&self) -> Option<String> {
            match &self.state.lock().unwrap().content {
                Some(ClipboardContent::Text(text)) => Some(text.clone()),
                _ => None,
            }
        }

        fn writes(&self) -> usize {
            self.state.lock().unwrap().writes
        }
    }

    impl ClipboardPlatform for ScriptedPlatform {
        fn change_count(&self) -> Result<u64, PlatformError> {
            Ok(self.state.lock().unwrap().sequence)
        }

        fn read(&self, _flags: ReadFlags) -> Result<Option<ClipboardSnapshot>, PlatformError> {
            let state = self.state.lock().unwrap();
            Ok(state.content.clone().map(|content| ClipboardSnapshot {
                sequence: state.sequence,
                content,
                rich_text: false,
            }))
        }

        fn write(&self, write: ClipboardWrite) -> Result<WriteReceipt, PlatformError> {
            let mut state = self.state.lock().unwrap();
            state.sequence += 1;
            state.writes += 1;
            state.content = match write {
                ClipboardWrite::Envelope { text, .. } => Some(ClipboardContent::Text(text)),
                ClipboardWrite::Native(NativeClipboard::Text(text)) => {
                    Some(ClipboardContent::Text(text))
                }
                _ => None,
            };
            Ok(WriteReceipt {
                sequence: state.sequence,
                wrote_native: true,
            })
        }
    }

    fn guard_test_engine(
        name: &str,
    ) -> (
        ReceiverEngine,
        Arc<ScriptedPlatform>,
        Arc<TestClock>,
        std::path::PathBuf,
    ) {
        let data_dir = std::env::temp_dir().join(format!(
            "clipboard-bridge-native-guard-{}-{name}",
            std::process::id()
        ));
        let _ = fs::remove_dir_all(&data_dir);
        fs::create_dir_all(&data_dir).unwrap();
        let platform = Arc::new(ScriptedPlatform::new());
        let clock = Arc::new(TestClock(Mutex::new(Instant::now())));
        let settings: Arc<dyn SettingsHandle> =
            Arc::new(TestSettings(Mutex::new(AppSettings::default())));
        let engine = ReceiverEngine::new(
            platform.clone(),
            settings,
            clock.clone(),
            Box::new(|_| {}),
            data_dir.clone(),
        );
        (engine, platform, clock, data_dir)
    }

    #[test]
    fn native_guard_reasserts_after_late_bridge_overwrite_but_yields_to_user() {
        let (mut engine, platform, clock, data_dir) = guard_test_engine("reassert");
        let base = clock.now();
        let package = TransferPackage {
            kind: TransferKind::Text,
            name: "便笺.txt".into(),
            payload: b"local-first text".to_vec(),
        };
        let parts = encode_parts(&package, 700).unwrap();
        for part in &parts {
            engine.on_text_snapshot(ClipboardSnapshot {
                sequence: 1,
                content: ClipboardContent::Text(part.clone()),
                rich_text: false,
            });
        }
        assert_eq!(platform.writes(), 1);
        assert_eq!(platform.text().as_deref(), Some("local-first text"));

        // The bridge's still-running clipboard transaction overwrites our native write
        // with the transfer's envelope text.
        platform.interrupt(Some(ClipboardContent::Text(parts[0].clone())));
        *clock.0.lock().unwrap() = base + Duration::from_millis(NATIVE_GUARD_INTERVAL_MS);
        engine.tick(clock.now());
        assert_eq!(platform.writes(), 2, "late envelope write must be repaired");
        assert_eq!(platform.text().as_deref(), Some("local-first text"));

        // The bridge may finish by clearing the clipboard instead.
        platform.interrupt(None);
        *clock.0.lock().unwrap() = base + Duration::from_millis(NATIVE_GUARD_INTERVAL_MS * 2);
        engine.tick(clock.now());
        assert_eq!(platform.writes(), 3, "late clear must be repaired");
        assert_eq!(platform.text().as_deref(), Some("local-first text"));
        assert!(engine.native_guard.is_some());

        // Once the user copies something else, the guard must stop immediately and leave
        // the user's clipboard untouched.
        platform.interrupt(Some(ClipboardContent::Text("用户新复制的内容".into())));
        *clock.0.lock().unwrap() = base + Duration::from_millis(NATIVE_GUARD_INTERVAL_MS * 3);
        engine.tick(clock.now());
        assert_eq!(platform.writes(), 3);
        assert_eq!(platform.text().as_deref(), Some("用户新复制的内容"));
        assert!(engine.native_guard.is_none());
        drop(engine);
        let _ = fs::remove_dir_all(data_dir);
    }

    #[test]
    fn native_guard_leaves_a_different_incoming_envelope_alone() {
        let (mut engine, platform, clock, data_dir) = guard_test_engine("different-id");
        let base = clock.now();
        let first = encode_parts(
            &TransferPackage {
                kind: TransferKind::Text,
                name: "第一条.txt".into(),
                payload: b"first native text".to_vec(),
            },
            700,
        )
        .unwrap();
        engine.on_text_snapshot(ClipboardSnapshot {
            sequence: 1,
            content: ClipboardContent::Text(first[0].clone()),
            rich_text: false,
        });
        assert_eq!(platform.writes(), 1);

        // A new transfer starts within the guard window. Its envelope has another id and
        // must survive so the assembler can process it.
        let second = encode_parts(
            &TransferPackage {
                kind: TransferKind::Text,
                name: "第二条.txt".into(),
                payload: b"second native text".to_vec(),
            },
            700,
        )
        .unwrap();
        platform.interrupt(Some(ClipboardContent::Text(second[0].clone())));
        *clock.0.lock().unwrap() = base + Duration::from_millis(NATIVE_GUARD_INTERVAL_MS);
        engine.tick(clock.now());
        assert_eq!(platform.writes(), 1);
        assert_eq!(platform.text().as_deref(), Some(second[0].as_str()));
        assert!(engine.native_guard.is_none());
        drop(engine);
        let _ = fs::remove_dir_all(data_dir);
    }

    #[test]
    fn recent_list_hides_active_transfer_until_stall_warning_changes_state() {
        let data_dir = std::env::temp_dir().join(format!(
            "clipboard-bridge-ux-v3-receiver-{}",
            std::process::id()
        ));
        let _ = fs::remove_dir_all(&data_dir);
        fs::create_dir_all(&data_dir).unwrap();

        let base = Instant::now();
        let clock = Arc::new(TestClock(Mutex::new(base)));
        let state_changes = Arc::new(Mutex::new(0usize));
        let sink_changes = state_changes.clone();
        let sink: EventSink = Box::new(move |event| {
            if matches!(event, EngineEvent::StateChanged) {
                *sink_changes.lock().unwrap() += 1;
            }
        });
        let platform: Arc<dyn ClipboardPlatform> = Arc::new(ReadOnlyPlatform);
        let settings: Arc<dyn SettingsHandle> =
            Arc::new(TestSettings(Mutex::new(AppSettings::default())));
        let clock_port: Arc<dyn Clock> = clock.clone();
        let mut engine =
            ReceiverEngine::new(platform, settings, clock_port, sink, data_dir.clone());
        engine.set_stall_warn_ms(10);

        // A small, incompressible payload forced into several parts; feeding only the first
        // part leaves an active incomplete session in the assembler.
        let mut random = 0x1234_5678u32;
        let mut payload = Vec::with_capacity(2048);
        for _ in 0..2048 {
            random ^= random << 13;
            random ^= random >> 17;
            random ^= random << 5;
            payload.push((random & 0xff) as u8);
        }
        let package = TransferPackage {
            kind: TransferKind::Files,
            name: "缺块示例.bin".into(),
            payload,
        };
        let parts = encode_parts(&package, 700).unwrap();
        assert!(parts.len() > 1);
        engine.on_text_snapshot(ClipboardSnapshot {
            sequence: 1,
            content: ClipboardContent::Text(parts[0].clone()),
            rich_text: false,
        });
        assert!(
            engine.recent_entries().is_empty(),
            "正在传输的会话应留在进度浮窗，不进入最近接收"
        );

        *state_changes.lock().unwrap() = 0;
        let after_stall = base + Duration::from_millis(50);
        *clock.0.lock().unwrap() = after_stall;
        engine.tick(after_stall);

        let recent = engine.recent_entries();
        assert_eq!(recent.len(), 1);
        assert_eq!(recent[0].name, "缺块示例.bin");
        assert_eq!(recent[0].status, "missing");
        assert!(recent[0].stalled);
        assert_eq!(recent[0].received, 1);
        assert_eq!(recent[0].total, parts.len() as u32);
        assert_eq!(recent[0].missing_count, parts.len() as u32 - 1);
        assert!(
            *state_changes.lock().unwrap() > 0,
            "首次停滞警告必须发出 StateChanged，设置页才会刷新最近接收"
        );

        // A second tick with no new activity keeps the row but does not churn the UI.
        *state_changes.lock().unwrap() = 0;
        engine.tick(after_stall + Duration::from_millis(10));
        assert_eq!(engine.recent_entries().len(), 1);
        assert_eq!(*state_changes.lock().unwrap(), 0);

        drop(engine);
        let _ = fs::remove_dir_all(data_dir);
    }

    #[test]
    fn recent_history_persists_across_restart_and_rebuilds_legacy_dirs() {
        let data_dir = std::env::temp_dir().join(format!(
            "clipboard-bridge-recent-history-persist-{}",
            std::process::id()
        ));
        let _ = fs::remove_dir_all(&data_dir);
        let id = "0123456789abcdef";
        let stage = data_dir.join("Received").join(id);
        fs::create_dir_all(&stage).unwrap();
        fs::write(stage.join("设计稿.txt"), b"persisted file body").unwrap();

        let platform = Arc::new(ScriptedPlatform::new());
        let clock = Arc::new(TestClock(Mutex::new(Instant::now())));
        let mut settings = AppSettings::default();
        settings.mode = MODE_RECEIVER.to_string();
        let settings = Arc::new(TestSettings(Mutex::new(settings)));
        let clock_port: Arc<dyn Clock> = clock.clone();
        let settings_port: Arc<dyn SettingsHandle> = settings.clone();
        let mut engine = ReceiverEngine::new(
            platform.clone(),
            settings_port.clone(),
            clock_port.clone(),
            Box::new(|_| {}),
            data_dir.clone(),
        );

        let rows = engine.recent_entries();
        assert_eq!(
            rows.len(),
            1,
            "a fresh history file must recover old Received dirs"
        );
        assert_eq!(rows[0].name, "设计稿.txt");
        assert_eq!(rows[0].status, "saved");
        assert_eq!(rows[0].size_bytes, 19);
        assert!(data_dir.join(RECENT_HISTORY_FILE).is_file());

        // Simulate a completed write-back and an old package, then persist.
        {
            let transfer = engine.recent.back_mut().unwrap();
            transfer.restored = true;
            transfer.completed_at_wall = SystemTime::now() - Duration::from_secs(86_400);
        }
        engine.persist_recent();
        let raw = fs::read_to_string(data_dir.join(RECENT_HISTORY_FILE)).unwrap();
        assert!(raw.contains("completedAtMs"));
        assert!(!raw.contains("envelopeText"));
        assert!(!raw.contains("persisted file body"));
        assert!(engine.paste_received(id));
        assert_eq!(platform.writes(), 1);
        assert_eq!(engine.recent_entries()[0].status, "restored");
        drop(engine);

        // A fresh process restores the row from recent.json, but must not claim that the
        // previous process's clipboard write is still active.
        let mut engine = ReceiverEngine::new(
            platform.clone(),
            settings_port,
            clock_port,
            Box::new(|_| {}),
            data_dir.clone(),
        );
        let rows = engine.recent_entries();
        assert_eq!(rows.len(), 1);
        assert_eq!(rows[0].name, "设计稿.txt");
        assert_eq!(rows[0].status, "saved");
        assert!(
            rows[0].age_seconds >= 86_400,
            "age must use persisted wall-clock time, got {}",
            rows[0].age_seconds
        );
        assert_eq!(
            engine.recent_transfers()[0].top_level_paths,
            vec![stage.join("设计稿.txt")]
        );
        drop(engine);
        let _ = fs::remove_dir_all(data_dir);
    }

    #[test]
    fn legacy_received_dirs_recover_newest_metadata_and_executable_is_blocked() {
        let data_dir = std::env::temp_dir().join(format!(
            "clipboard-bridge-recent-history-legacy-{}",
            std::process::id()
        ));
        let _ = fs::remove_dir_all(&data_dir);
        let root = data_dir.join("Received");
        let plain_id = "1111111111111111";
        let exe_id = "2222222222222222";
        let uuid_id = "123e4567-e89b-12d3-a456-426614174000";
        for (id, files) in [
            (plain_id, vec![("报告.txt", "plain report")]),
            (exe_id, vec![("安装工具.exe", "not really executable")]),
            (uuid_id, vec![("一.txt", "one"), ("二.txt", "two")]),
        ] {
            let stage = root.join(id);
            fs::create_dir_all(&stage).unwrap();
            for (name, body) in files {
                fs::write(stage.join(name), body).unwrap();
            }
        }
        fs::create_dir_all(root.join("not-a-transfer-id")).unwrap();
        fs::create_dir_all(root.join("3333333333333333")).unwrap();
        fs::write(data_dir.join(RECENT_HISTORY_FILE), b"{broken json").unwrap();

        let platform = Arc::new(ScriptedPlatform::new());
        let clock = Arc::new(TestClock(Mutex::new(Instant::now())));
        let settings: Arc<dyn SettingsHandle> =
            Arc::new(TestSettings(Mutex::new(AppSettings::default())));
        let mut engine = ReceiverEngine::new(
            platform,
            settings,
            clock,
            Box::new(|_| {}),
            data_dir.clone(),
        );

        let rows = engine.recent_entries();
        assert_eq!(
            rows.len(),
            3,
            "valid legacy dirs win, junk/empty dirs are ignored"
        );
        let plain = rows.iter().find(|r| r.id == plain_id).unwrap();
        assert_eq!(plain.name, "报告.txt");
        assert_eq!(plain.status, "saved");
        let blocked = rows.iter().find(|r| r.id == exe_id).unwrap();
        assert_eq!(blocked.status, "blocked");
        assert_eq!(blocked.name, "安装工具.exe");
        let multi = rows.iter().find(|r| r.id == uuid_id).unwrap();
        assert_eq!(multi.name, "文件包（2 项）");
        assert_eq!(multi.status, "saved");
        assert!(rows.iter().all(|r| r.age_seconds < 60));

        // A valid repair replaces corrupt metadata so a later restart does not rescan junk.
        let repaired: serde_json::Value =
            serde_json::from_slice(&fs::read(data_dir.join(RECENT_HISTORY_FILE)).unwrap()).unwrap();
        assert_eq!(repaired["version"], RECENT_HISTORY_VERSION);
        assert_eq!(repaired["entries"].as_array().unwrap().len(), 3);

        // Text bodies and envelopes are memory-only and must never enter recent.json.
        engine.add_recent(CompletedTransfer {
            id: "text-entry".to_string(),
            kind: TransferKind::Text,
            name: "敏感文本.txt".to_string(),
            stage_directory: None,
            top_level_paths: Vec::new(),
            envelope_text: "ENVELOPE_SECRET".to_string(),
            size_bytes: 4,
            completed_at: Instant::now(),
            completed_at_wall: SystemTime::now(),
            contains_executable: false,
            text_content: Some("TEXT_SECRET".to_string()),
            restored: true,
        });
        let raw = fs::read_to_string(data_dir.join(RECENT_HISTORY_FILE)).unwrap();
        assert!(!raw.contains("敏感文本"));
        assert!(!raw.contains("ENVELOPE_SECRET"));
        assert!(!raw.contains("TEXT_SECRET"));
        assert_eq!(engine.recent_transfers().len(), 4);

        drop(engine);
        let _ = fs::remove_dir_all(data_dir);
    }

    #[test]
    fn persisted_history_rejects_escaping_paths_and_unsupported_entries() {
        let data_dir = std::env::temp_dir().join(format!(
            "clipboard-bridge-recent-history-validate-{}",
            std::process::id()
        ));
        let _ = fs::remove_dir_all(&data_dir);
        let id = "abcdef0123456789";
        let stage = data_dir.join("Received").join(id);
        fs::create_dir_all(&stage).unwrap();
        fs::write(stage.join("真实文件.txt"), b"real").unwrap();
        fs::write(data_dir.join("outside.txt"), b"outside").unwrap();
        let history = serde_json::json!({
            "version": 1,
            "entries": [
                {
                    "id": id,
                    "kind": "files",
                    "name": "escape",
                    "sizeBytes": 1,
                    "completedAtMs": 1_700_000_000_000u64,
                    "topLevelNames": ["../outside.txt"]
                },
                {
                    "id": "fedcba9876543210",
                    "kind": "text",
                    "name": "memory only",
                    "sizeBytes": 1,
                    "completedAtMs": 1_700_000_000_000u64,
                    "topLevelNames": []
                }
            ]
        });
        fs::write(
            data_dir.join(RECENT_HISTORY_FILE),
            serde_json::to_vec(&history).unwrap(),
        )
        .unwrap();
        let platform: Arc<dyn ClipboardPlatform> = Arc::new(ReadOnlyPlatform);
        let clock: Arc<dyn Clock> = Arc::new(TestClock(Mutex::new(Instant::now())));
        let settings: Arc<dyn SettingsHandle> =
            Arc::new(TestSettings(Mutex::new(AppSettings::default())));
        let engine = ReceiverEngine::new(
            platform,
            settings,
            clock,
            Box::new(|_| {}),
            data_dir.clone(),
        );
        assert!(engine.recent_transfers().is_empty());
        // A readable but empty history stays authoritative; the untouched legacy dir is not
        // silently resurrected after it has been deliberately filtered out.
        let rewritten: RecentHistoryFile =
            serde_json::from_slice(&fs::read(data_dir.join(RECENT_HISTORY_FILE)).unwrap()).unwrap();
        assert!(rewritten.entries.is_empty());
        drop(engine);
        let _ = fs::remove_dir_all(data_dir);
    }
}
