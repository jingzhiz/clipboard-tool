//! 接收端同步状态机（对齐 C# `ReceiverEngine.cs` 与 TECH_PLAN §2.3）。
//!
//! 由 app 的 actor 线程调用；不内部加锁。`tick(now)` 负责：自动还原的 2 秒安静期、
//! 进度浮窗/停滞警告（15 秒无新块只警告一次，5 分钟收起进度窗）。

use std::collections::{HashMap, HashSet, VecDeque};
use std::fs;
use std::path::{Component, Path, PathBuf};
use std::sync::Arc;
use std::time::{Duration, Instant, SystemTime};

use crate::archive::{contains_executable_entries, extract_zip, ExtractLimits};
use crate::envelope::{
    envelope_char_len, looks_like_envelope, try_parse, TransferKind, TransferPackage,
};
use crate::format::{envelope_size, format_bytes};
use crate::image::{decode_image, sanitize_image_file_name, sniff_image_extension};
use crate::model::{
    ClipboardContent, ClipboardPlatform, ClipboardSnapshot, ClipboardWrite, Clock,
    CompletedSummary, EngineEvent, EventSink, NativeClipboard, ReceiveProgress, SettingsHandle,
    ToastLevel,
};
use crate::settings::{normalize_retention_days, AppSettings, MODE_RECEIVER};

pub const MAX_RECENT_TRANSFERS: usize = 10;
pub const MAX_COMPLETED_IDS: usize = 64;
pub const DEFAULT_STALL_WARN_MS: u64 = 15_000;
pub const STALE_PROGRESS_HIDE_MS: u64 = 300_000;
pub const AUTO_RESTORE_QUIET_MS: u64 = 2_000;
pub const CLEANUP_INTERVAL_SECS: u64 = 600;
pub const RECEIVED_DIR_NAME: &str = "Received";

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
    pub contains_executable: bool,
    pub text_content: Option<String>,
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
        Self {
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
            last_cleanup_at: None,
            last_own_sequence: None,
            wall_anchor: SystemTime::now(),
            clock_anchor,
        }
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

    fn toast(&mut self, level: ToastLevel, text: String, duration_ms: u32) {
        (self.events)(EngineEvent::Toast {
            level,
            text,
            duration_ms,
        });
    }

    fn state_key(&self) -> (usize, Option<String>, usize) {
        (
            self.recent.len(),
            self.recent.back().map(|t| t.id.clone()),
            self.assembler.session_count(),
        )
    }

    fn emit_state_if_changed(&mut self, before: (usize, Option<String>, usize)) {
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
        let msg = format!(
            "信封损坏或通道截断：{reason}{}",
            Self::received_size_suffix(text)
        );
        self.toast(ToastLevel::Warn, msg, 5000);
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
                    format!("接收不完整：{display}缺 {missing} 块｜请在外网电脑右键托盘 →“重发上一个文件”"),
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
        let _ = self.try_auto_restore(&transfer, &settings);
    }

    /// 驱动定时逻辑（`now` 传 `clock.now()`；建议 ≤50ms 调用一次）。
    pub fn tick(&mut self, now: Instant) {
        let before = self.state_key();
        self.tick_auto_restore(now);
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
            self.toast(ToastLevel::Info, "还没有收到可还原的外网数据".into(), 3000);
            return false;
        };
        if transfer.contains_executable && !settings.allow_executable_paste {
            self.toast(
                ToastLevel::Warn,
                "收到含可执行文件的文件包，已保存在接收目录，未写入剪贴板。可在托盘「打开接收目录」中处理。".into(),
                7000,
            );
            return false;
        }
        if self.try_auto_restore(&transfer, &settings) {
            self.toast(
                ToastLevel::Info,
                format!("已写回剪贴板：{}｜直接 Ctrl+V 粘贴", transfer.name),
                3000,
            );
            true
        } else {
            self.toast(
                ToastLevel::Error,
                format!("写回剪贴板失败：{}", transfer.name),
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
        let staged = match self.stage_transfer(id, &package) {
            Ok(s) => s,
            Err(msg) => {
                // 外层 catch：清理 stage 目录并报“接收失败：…”
                if package.kind != TransferKind::Text && is_safe_transfer_id(id) {
                    let _ = fs::remove_dir_all(self.received_dir().join(id));
                }
                self.toast(ToastLevel::Error, format!("接收失败：{msg}"), 5000);
                return;
            }
        };
        let kind = staged.kind.unwrap_or(TransferKind::Text);
        let transfer = CompletedTransfer {
            id: id.to_string(),
            kind,
            name: staged.display_name,
            stage_directory: staged.stage_directory,
            top_level_paths: staged.top_level_paths,
            envelope_text,
            size_bytes: staged.size_bytes,
            completed_at: self.clock.now(),
            contains_executable: staged.contains_executable,
            text_content: staged.text_content,
        };
        self.add_recent(transfer.clone());
        self.mark_completed(id);
        let restored = if settings.auto_restore_on_receive {
            self.try_auto_restore(&transfer, settings)
        } else {
            false
        };
        self.report_current_progress_or_hide();
        (self.events)(EngineEvent::ReceiveCompleted(CompletedSummary {
            id: transfer.id.clone(),
            name: transfer.name.clone(),
            kind: transfer.kind.as_str().to_string(),
            // files/image 已落盘；text 只在内存/剪贴板
            saved: transfer.kind != TransferKind::Text,
            restored,
        }));
        let how = if restored {
            "｜剪贴板已还原，直接 Ctrl+V 粘贴".to_string()
        } else if transfer.contains_executable && !settings.allow_executable_paste {
            "｜含可执行文件，已保存到接收目录，未写入剪贴板".to_string()
        } else if !settings.auto_restore_on_receive {
            "｜已保存到接收目录，可右键托盘 →“粘贴最近接收”".to_string()
        } else {
            "｜写入剪贴板失败，可右键托盘 →“粘贴最近接收”".to_string()
        };
        let size = format_bytes(transfer.size_bytes);
        let msg = match transfer.kind {
            TransferKind::Files => format!("已收到 {}（{size}）{how}", transfer.name),
            TransferKind::Image => format!("已收到图片 {}（{size}）{how}", transfer.name),
            TransferKind::Text => format!("已收到文本（{size}）{how}"),
        };
        self.toast(ToastLevel::Info, msg, 4000);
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
