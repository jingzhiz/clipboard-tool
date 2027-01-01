//! 发送端状态机（UX V3：本机优先、后台准备）。
//!
//! 重活（ZIP、图片编码、gzip、base64url）在线程里完成；剪贴板在准备期间保持原样。
//! 准备完成后回主线程核对“仍是当初那次复制”，再一次性写入信封文本 + 原生文件/图片。
//! 用户在本机始终可以立即 Ctrl+V 原文件；跨网通道读取 CF_UNICODETEXT 得到信封。
//! 旧的“只写纯文本 → 1.5 秒后还原”保留为隐藏兼容开关。

use std::collections::VecDeque;
use std::path::{Path, PathBuf};
use std::sync::mpsc::{self, Receiver, TryRecvError};
use std::sync::Arc;
use std::time::{Duration, Instant};

use crate::archive::{pack_paths, paths_total_size};
use crate::envelope::{encode_parts, encode_parts_with_threshold, TransferKind, TransferPackage};
use crate::format::format_bytes;
use crate::image::{build_image_name, encode_payload, extension_for_format};
use crate::model::{
    ClipboardContent, ClipboardPlatform, ClipboardSnapshot, ClipboardWrite, Clock, EngineEvent,
    EventSink, NativeClipboard, SettingsHandle, ToastAction, ToastLevel, ToastSpec,
};
use crate::settings::{AppSettings, MODE_SENDER};

/// 发送完成后还原原生内容的延迟（仅旧版纯文本兼容模式）。
pub const NATIVE_RESTORE_DELAY_MS: u64 = 1500;
/// After a reader materializes the deferred envelope, keep the text on the clipboard long
/// enough for a clipboard-sync channel to acknowledge the change and issue its own read.
///
/// The first reader is not necessarily the channel: clipboard-history and phone-continuity
/// monitors often read immediately and materialize the delayed format. A separate channel
/// reader (for example HDPClient) then needs roughly 130–180 ms from materialization to
/// complete its change-ack/read handshake on this fleet. Restoring after 100 ms made that
/// handshake fail with "format 13 is not available" and sent an empty clipboard to the
/// remote desktop. Keep a safety margin for loaded machines; this is also the upper bound
/// for the local handoff window when a background monitor was the first reader.
pub const DEFERRED_RESTORE_GRACE_MS: u64 = 600;
/// 分块写入连续失败次数上限。
pub const MAX_CONSECUTIVE_WRITE_FAILURES: u32 = 3;
/// 加载态最短展示时间；完成结果在同一 Toast 原地更新。
pub const PREP_MIN_LOADING_MS: u64 = 500;
const MIN_INTERVAL_MS: i32 = 200;
const MAX_INTERVAL_MS: i32 = 5000;

#[derive(Debug)]
struct JobPlan {
    parts: Vec<String>,
    native: Option<NativeClipboard>,
    display_name: String,
    kind: TransferKind,
}

#[derive(Clone, Debug)]
struct SendJob {
    plan: Arc<JobPlan>,
    base_interval_ms: u32,
}

enum PrepResult {
    Ready {
        package: TransferPackage,
        parts: Vec<String>,
        native: NativeClipboard,
    },
    TooLarge {
        name: String,
        size: u64,
        limit_mb: u32,
    },
    Failed(String),
}

struct PendingPrep {
    id: u64,
    sequence: u64,
    started_at: Instant,
    rx: Receiver<PrepResult>,
    result: Option<PrepResult>,
}

/// 发送端状态机。
pub struct SenderEngine {
    platform: Arc<dyn ClipboardPlatform>,
    settings: Arc<dyn SettingsHandle>,
    clock: Arc<dyn Clock>,
    events: EventSink,
    data_dir: Option<PathBuf>,
    queue: VecDeque<SendJob>,
    current: Option<SendJob>,
    last_job: Option<SendJob>,
    next_index: usize,
    consecutive_failures: u32,
    restore_job: Option<SendJob>,
    restore_deadline: Option<Instant>,
    /// Whether the most recent deferred text write was already materialized by a reader.
    last_write_materialized: bool,
    sending: bool,
    chunk_due: Option<Instant>,
    last_own_sequence: Option<u64>,
    prep_counter: u64,
    prep: Option<PendingPrep>,
}

impl SenderEngine {
    pub fn new(
        platform: Arc<dyn ClipboardPlatform>,
        settings: Arc<dyn SettingsHandle>,
        clock: Arc<dyn Clock>,
        events: EventSink,
    ) -> Self {
        Self {
            platform,
            settings,
            clock,
            events,
            data_dir: None,
            queue: VecDeque::new(),
            current: None,
            last_job: None,
            next_index: 0,
            consecutive_failures: 0,
            restore_job: None,
            restore_deadline: None,
            last_write_materialized: false,
            sending: false,
            chunk_due: None,
            last_own_sequence: None,
            prep_counter: 0,
            prep: None,
        }
    }

    pub fn with_data_dir(
        platform: Arc<dyn ClipboardPlatform>,
        settings: Arc<dyn SettingsHandle>,
        clock: Arc<dyn Clock>,
        events: EventSink,
        data_dir: PathBuf,
    ) -> Self {
        let mut e = Self::new(platform, settings, clock, events);
        e.data_dir = Some(data_dir);
        e
    }

    pub fn data_dir(&self) -> Option<&Path> {
        self.data_dir.as_deref()
    }

    pub fn last_own_sequence(&self) -> Option<u64> {
        self.last_own_sequence
    }

    /// The deferred `CF_UNICODETEXT` envelope was read and materialized by a consumer.
    /// That write is ours: adopt its sequence and shorten the native-restore wait.
    pub fn on_deferred_render(&mut self, sequence: u64) {
        self.last_own_sequence = Some(sequence);
        self.last_write_materialized = true;
        if self.restore_job.is_none() {
            return;
        }
        let grace_deadline = self.clock.now() + Duration::from_millis(DEFERRED_RESTORE_GRACE_MS);
        if self
            .restore_deadline
            .is_none_or(|deadline| grace_deadline < deadline)
        {
            self.restore_deadline = Some(grace_deadline);
        }
    }

    pub fn is_sending(&self) -> bool {
        self.current.is_some() || !self.queue.is_empty()
    }

    pub fn is_preparing(&self) -> bool {
        self.prep.is_some()
    }

    pub fn queued_jobs(&self) -> usize {
        self.queue.len()
    }

    pub fn has_last_job(&self) -> bool {
        self.last_job.is_some()
    }

    pub fn last_job_name(&self) -> Option<&str> {
        self.last_job.as_ref().map(|j| j.plan.display_name.as_str())
    }

    pub fn last_job_parts(&self) -> Option<usize> {
        self.last_job.as_ref().map(|j| j.plan.parts.len())
    }

    pub fn last_job_kind(&self) -> Option<TransferKind> {
        self.last_job.as_ref().map(|j| j.plan.kind)
    }

    pub fn is_restore_pending(&self) -> bool {
        self.restore_job.is_some()
    }

    pub fn current_progress(&self) -> Option<crate::model::SendProgress> {
        if !self.sending {
            return None;
        }
        let job = self.current.as_ref()?;
        Some(crate::model::SendProgress {
            name: job.plan.display_name.clone(),
            index: self.next_index.max(1) as u32,
            total: job.plan.parts.len() as u32,
        })
    }

    fn emit_toast(&mut self, spec: ToastSpec) {
        (self.events)(EngineEvent::Toast(spec));
    }

    fn emit_send_progress(&mut self, p: Option<crate::model::SendProgress>) {
        (self.events)(EngineEvent::SendProgress(p));
    }

    fn state_key(&self) -> (bool, Option<String>, usize, bool, bool) {
        (
            self.is_sending(),
            self.last_job.as_ref().map(|j| j.plan.display_name.clone()),
            self.queue.len(),
            self.restore_job.is_some(),
            self.prep.is_some(),
        )
    }

    fn emit_state_if_changed(&mut self, before: (bool, Option<String>, usize, bool, bool)) {
        if self.state_key() != before {
            (self.events)(EngineEvent::StateChanged);
        }
    }

    fn clamp_interval(ms: i32) -> u32 {
        ms.clamp(MIN_INTERVAL_MS, MAX_INTERVAL_MS) as u32
    }

    fn preparing_spec(name: &str, kind: &str) -> ToastSpec {
        ToastSpec {
            kind: kind.to_string(),
            level: ToastLevel::Info,
            variant: "loading".into(),
            title: format!("正在准备「{name}」"),
            body: "不影响本机粘贴，准备好会提示你。".into(),
            note: String::new(),
            index: None,
            total: None,
            action: None,
            duration_ms: 0,
            update: false,
        }
    }

    fn prepared_spec(name: &str, kind: &str, update: bool) -> ToastSpec {
        ToastSpec {
            kind: kind.to_string(),
            level: ToastLevel::Success,
            variant: "prepared".into(),
            title: format!("「{name}」已准备好"),
            body: "已放入剪贴板，等待通道同步；本机粘贴仍是原文件。".into(),
            note: String::new(),
            index: None,
            total: None,
            action: None,
            duration_ms: 5000,
            update,
        }
    }

    fn progress_spec(name: &str, index: u32, total: u32) -> ToastSpec {
        ToastSpec {
            kind: "sender".into(),
            level: ToastLevel::Info,
            variant: "progress".into(),
            title: format!("正在准备「{name}」"),
            body: "本机仍可照常粘贴。".into(),
            note: "完成前请先不要复制新内容。".into(),
            index: Some(index),
            total: Some(total),
            action: Some(ToastAction {
                action: "stop-sending".into(),
                label: "停止发送".into(),
                target: String::new(),
            }),
            duration_ms: 0,
            update: true,
        }
    }

    fn stopped_spec(prepared: usize, total: usize, update: bool) -> ToastSpec {
        ToastSpec {
            kind: "sender".into(),
            level: ToastLevel::Error,
            variant: "stopped".into(),
            title: "分块已停止".into(),
            body: format!("只准备了 {prepared}/{total} 块，可能缺块。请重新复制该文件再发。"),
            note: String::new(),
            index: None,
            total: None,
            action: None,
            duration_ms: 6000,
            update,
        }
    }

    fn fail_spec(title: &str, body: String, level: ToastLevel, update: bool) -> ToastSpec {
        ToastSpec {
            kind: "sender".into(),
            level,
            variant: "warning".into(),
            title: title.to_string(),
            body,
            note: String::new(),
            index: None,
            total: None,
            action: None,
            duration_ms: 5000,
            update,
        }
    }

    fn too_large_spec(name: &str, size: u64, limit_mb: u32, update: bool) -> ToastSpec {
        ToastSpec {
            kind: "sender".into(),
            level: ToastLevel::Warn,
            variant: "warning".into(),
            title: "文件太大，未准备跨网内容".into(),
            body: format!(
                "「{name}」{}，超过 {limit_mb} MB 上限。本机仍可粘贴原文件。",
                format_bytes(size)
            ),
            note: String::new(),
            index: None,
            total: None,
            action: Some(ToastAction {
                action: "open-settings".into(),
                label: "调整上限".into(),
                target: "maxAutoPackMegabytes".into(),
            }),
            duration_ms: 7000,
            update,
        }
    }

    /// 处理一次剪贴板快照（发送端模式）。纯文本永远不打包/不改写。
    pub fn on_clipboard_snapshot(&mut self, snapshot: ClipboardSnapshot) {
        let before = self.state_key();
        self.handle_snapshot(snapshot);
        self.emit_state_if_changed(before);
    }

    fn handle_snapshot(&mut self, snapshot: ClipboardSnapshot) {
        let settings = self.settings.snapshot().normalize();
        if settings.mode != MODE_SENDER {
            return;
        }
        // 新一次复制取代旧的准备结果；正在分块时由外部变更通知先中断。
        self.prep = None;
        let seq = snapshot.sequence;
        let rich_text = snapshot.rich_text;
        match snapshot.content {
            ClipboardContent::FileList(paths) => {
                let paths: Vec<PathBuf> = paths
                    .into_iter()
                    .filter(|p| !p.as_os_str().to_string_lossy().trim().is_empty())
                    .collect();
                if paths.is_empty() || !settings.auto_pack_files {
                    return;
                }
                let name = paths
                    .first()
                    .and_then(|p| p.file_name())
                    .map(|n| n.to_string_lossy().into_owned())
                    .unwrap_or_else(|| "文件".into());
                self.start_file_prep(paths, seq, name, settings);
            }
            ClipboardContent::Image(payload) => {
                if !settings.auto_pack_images {
                    return;
                }
                if rich_text {
                    let mut spec = Self::fail_spec(
                        "已跳过图片准备",
                        "检测到富文本/Office 内容，未改动剪贴板。".into(),
                        ToastLevel::Info,
                        false,
                    );
                    spec.variant = "info".into();
                    self.emit_toast(spec);
                    return;
                }
                self.start_image_prep(payload, seq, settings);
            }
            ClipboardContent::Text(_) => {}
        }
    }

    fn push_prep(&mut self, sequence: u64, rx: Receiver<PrepResult>, loading: ToastSpec) {
        self.prep_counter = self.prep_counter.wrapping_add(1);
        let id = self.prep_counter;
        self.prep = Some(PendingPrep {
            id,
            sequence,
            started_at: self.clock.now(),
            rx,
            result: None,
        });
        self.emit_toast(loading);
    }

    fn encode_for_settings(
        package: TransferPackage,
        settings: &AppSettings,
    ) -> Result<Vec<String>, String> {
        let parts = if settings.chunking_enabled {
            encode_parts_with_threshold(
                &package,
                settings.chunk_threshold_megabytes.max(0) as usize * 1024 * 1024,
                settings.chunk_payload_chars.max(0) as usize,
            )
        } else {
            encode_parts(&package, 0)
        }
        .map_err(|e| e.to_string())?;
        if parts.is_empty() {
            return Err("信封编码结果为空".into());
        }
        Ok(parts)
    }

    fn start_file_prep(
        &mut self,
        paths: Vec<PathBuf>,
        seq: u64,
        name: String,
        settings: AppSettings,
    ) {
        let limit_mb = settings.max_auto_pack_megabytes as u32;
        let limit = limit_mb as u64 * 1024 * 1024;
        let (tx, rx) = mpsc::channel();
        let worker_name = name.clone();
        let spawn = std::thread::Builder::new()
            .name("clip-sender-prep".into())
            .spawn(move || {
                let result = (|| -> PrepResult {
                    let total = match paths_total_size(&paths) {
                        Ok(total) => total,
                        Err(e) => return PrepResult::Failed(format!("打包失败：{e}")),
                    };
                    if total > limit {
                        return PrepResult::TooLarge {
                            name: worker_name.clone(),
                            size: total,
                            limit_mb,
                        };
                    }
                    let out = match pack_paths(&paths) {
                        Ok(out) => out,
                        Err(e) => return PrepResult::Failed(format!("打包失败：{e}")),
                    };
                    let package = TransferPackage {
                        kind: TransferKind::Files,
                        name: out.display_name,
                        payload: out.zip,
                    };
                    let parts = match Self::encode_for_settings(package.clone(), &settings) {
                        Ok(parts) => parts,
                        Err(e) => return PrepResult::Failed(format!("打包失败：{e}")),
                    };
                    PrepResult::Ready {
                        package,
                        parts,
                        native: NativeClipboard::Files { paths },
                    }
                })();
                let _ = tx.send(result);
            });
        if let Err(e) = spawn {
            self.emit_toast(Self::fail_spec(
                "未能准备跨网内容",
                format!("后台准备启动失败：{e}"),
                ToastLevel::Error,
                false,
            ));
            return;
        }
        let loading = Self::preparing_spec(&name, "sender");
        self.push_prep(seq, rx, loading);
    }

    fn start_image_prep(
        &mut self,
        payload: crate::model::ImagePayload,
        seq: u64,
        settings: AppSettings,
    ) {
        let limit_mb = settings.max_auto_pack_megabytes as u32;
        let limit = limit_mb as u64 * 1024 * 1024;
        let (tx, rx) = mpsc::channel();
        let spawn = std::thread::Builder::new()
            .name("clip-sender-prep".into())
            .spawn(move || {
                let result = (|| -> PrepResult {
                    let encoded = match encode_payload(
                        &payload,
                        settings.image_encoding_enum(),
                        settings.jpeg_quality,
                        settings.max_image_dimension.max(0) as u32,
                    ) {
                        Ok(e) => e,
                        Err(e) => return PrepResult::Failed(format!("打包失败：{e}")),
                    };
                    if encoded.bytes.is_empty() {
                        return PrepResult::Failed("图片编码结果为空".into());
                    }
                    if encoded.bytes.len() as u64 > limit {
                        return PrepResult::TooLarge {
                            name: "图片".into(),
                            size: encoded.bytes.len() as u64,
                            limit_mb,
                        };
                    }
                    let name = build_image_name(extension_for_format(encoded.format));
                    let package = TransferPackage {
                        kind: TransferKind::Image,
                        name,
                        payload: encoded.bytes,
                    };
                    let parts = match Self::encode_for_settings(package.clone(), &settings) {
                        Ok(parts) => parts,
                        Err(e) => return PrepResult::Failed(format!("打包失败：{e}")),
                    };
                    // 本机粘贴保留原始位图，不是重新编码后的 JPEG/PNG。
                    PrepResult::Ready {
                        package,
                        parts,
                        native: NativeClipboard::Image {
                            payload,
                            add_file: None,
                        },
                    }
                })();
                let _ = tx.send(result);
            });
        if let Err(e) = spawn {
            self.emit_toast(Self::fail_spec(
                "未能准备跨网内容",
                format!("后台准备启动失败：{e}"),
                ToastLevel::Error,
                false,
            ));
            return;
        }
        let loading = Self::preparing_spec("图片", "sender");
        self.push_prep(seq, rx, loading);
    }

    fn tick_prep(&mut self, now: Instant) {
        let Some(prep) = self.prep.as_mut() else {
            return;
        };
        if prep.result.is_none() {
            match prep.rx.try_recv() {
                Ok(result) => prep.result = Some(result),
                Err(TryRecvError::Empty) => return,
                Err(TryRecvError::Disconnected) => {
                    prep.result = Some(PrepResult::Failed("后台准备中断".into()))
                }
            }
        }
        let ready_at = prep.started_at + Duration::from_millis(PREP_MIN_LOADING_MS);
        if now < ready_at {
            return;
        }
        let Some(prep) = self.prep.take() else {
            return;
        };
        let _ = prep.id;
        // 准备期间剪贴板又被复制 → 丢弃旧结果，绝不覆盖新内容。
        match self.platform.change_count() {
            Ok(seq) if seq == prep.sequence => {}
            _ => return,
        }
        if self.settings.snapshot().mode != MODE_SENDER {
            return;
        }
        let Some(result) = prep.result else {
            return;
        };
        self.commit_prep(result);
    }

    fn commit_prep(&mut self, result: PrepResult) {
        match result {
            PrepResult::Failed(message) => {
                self.emit_toast(Self::fail_spec(
                    "未能准备跨网内容",
                    message,
                    ToastLevel::Error,
                    true,
                ));
            }
            PrepResult::TooLarge {
                name,
                size,
                limit_mb,
            } => {
                self.emit_toast(Self::too_large_spec(&name, size, limit_mb, true));
            }
            PrepResult::Ready {
                package,
                parts,
                native,
            } => {
                let settings = self.settings.snapshot().normalize();
                let job = SendJob {
                    plan: Arc::new(JobPlan {
                        parts,
                        native: Some(native),
                        display_name: package.name,
                        kind: package.kind,
                    }),
                    base_interval_ms: Self::clamp_interval(settings.chunk_interval_ms),
                };
                self.queue.push_back(job);
                if self.current.is_none() {
                    self.start_next_job();
                }
            }
        }
    }

    fn start_next_job(&mut self) {
        while self.current.is_none() {
            let Some(job) = self.queue.pop_front() else {
                break;
            };
            self.current = Some(job.clone());
            if job.plan.parts.len() > 1 {
                self.start_carousel(job);
                return;
            }
            match self.write_part(&job, 0) {
                Ok(()) => {
                    self.retain_as_last(job.clone());
                    self.emit_toast(Self::prepared_spec(&job.plan.display_name, "sender", true));
                    self.schedule_native_restore(&job);
                }
                Err(reason) => {
                    self.emit_toast(Self::fail_spec(
                        "未能准备跨网内容",
                        format!("写入剪贴板失败：{reason}"),
                        ToastLevel::Error,
                        true,
                    ));
                }
            }
            self.current = None;
        }
        if self.current.is_none() {
            self.chunk_due = None;
            self.sending = false;
            self.emit_send_progress(None);
        }
    }

    fn write_part(&mut self, job: &SendJob, index: usize) -> Result<(), String> {
        let Some(text) = job.plan.parts.get(index) else {
            return Err("信封分块索引越界".to_string());
        };
        let settings = self.settings.snapshot();
        let native = if settings.text_only_clipboard_write {
            None
        } else {
            match &job.plan.native {
                Some(n) => Some(n.clone()),
                None => return Err("没有可保留的原始文件或图片".to_string()),
            }
        };
        match self.platform.write(ClipboardWrite::Envelope {
            text: text.clone(),
            native,
        }) {
            Ok(receipt) => {
                self.last_own_sequence = Some(receipt.sequence);
                self.last_write_materialized = false;
                Ok(())
            }
            Err(e) => Err(e.message),
        }
    }

    fn start_carousel(&mut self, job: SendJob) {
        if let Err(reason) = self.write_part(&job, 0) {
            self.emit_toast(Self::fail_spec(
                "未能准备跨网内容",
                format!("写入剪贴板失败：{reason}"),
                ToastLevel::Error,
                true,
            ));
            self.current = None;
            self.start_next_job();
            return;
        }
        let total = job.plan.parts.len();
        self.next_index = 1;
        self.consecutive_failures = 0;
        self.sending = true;
        self.current = Some(job.clone());
        self.chunk_due =
            Some(self.clock.now() + Duration::from_millis(job.base_interval_ms as u64));
        self.emit_toast(Self::progress_spec(&job.plan.display_name, 1, total as u32));
        self.emit_send_progress(Some(crate::model::SendProgress {
            name: job.plan.display_name.clone(),
            index: 1,
            total: total as u32,
        }));
    }

    fn complete_chunks(&mut self, job: SendJob) {
        self.chunk_due = None;
        self.sending = false;
        self.current = None;
        self.emit_toast(Self::prepared_spec(&job.plan.display_name, "sender", true));
        self.retain_as_last(job.clone());
        self.schedule_native_restore(&job);
        self.start_next_job();
    }

    fn abort_for_external_copy(&mut self, job: SendJob) {
        self.chunk_due = None;
        self.sending = false;
        self.current = None;
        self.queue.clear();
        self.emit_toast(Self::stopped_spec(
            self.next_index,
            job.plan.parts.len(),
            true,
        ));
        self.next_index = 0;
        self.emit_send_progress(None);
        // 旧任务不自动恢复; 用户重新复制即可。保留为 last 以便托盘“重发”仍可用。
        self.retain_as_last(job);
        self.start_next_job();
    }

    fn retain_as_last(&mut self, job: SendJob) {
        self.last_job = Some(job);
    }

    fn schedule_native_restore(&mut self, job: &SendJob) {
        let settings = self.settings.snapshot();
        if !settings.text_only_clipboard_write || !settings.restore_native_after_send {
            return;
        }
        if !matches!(
            job.plan.native,
            Some(NativeClipboard::Files { .. }) | Some(NativeClipboard::Image { .. })
        ) {
            return;
        }
        self.restore_job = Some(job.clone());
        // Single-chunk jobs schedule this immediately after their deferred write. Chunked
        // jobs only get here after the last chunk, which a clipboard channel may already
        // have materialized while the sender was still marked busy. In that case restore
        // after the short grace rather than leaving envelope text around for the full fallback.
        let delay_ms = if self.last_write_materialized {
            DEFERRED_RESTORE_GRACE_MS
        } else {
            NATIVE_RESTORE_DELAY_MS
        };
        self.restore_deadline = Some(self.clock.now() + Duration::from_millis(delay_ms));
    }

    fn tick_restore(&mut self, now: Instant) {
        let Some(deadline) = self.restore_deadline else {
            return;
        };
        if now < deadline {
            return;
        }
        self.restore_deadline = None;
        let Some(job) = self.restore_job.take() else {
            return;
        };
        if self.is_sending() {
            return;
        }
        let settings = self.settings.snapshot();
        if settings.mode != MODE_SENDER {
            return;
        }
        match self.platform.change_count() {
            Ok(seq) if Some(seq) == self.last_own_sequence => {}
            _ => return,
        }
        let Some(native) = job.plan.native.clone() else {
            return;
        };
        match native {
            NativeClipboard::Files { .. } | NativeClipboard::Image { .. } => {
                if let Ok(receipt) = self.platform.write(ClipboardWrite::Native(native)) {
                    self.last_own_sequence = Some(receipt.sequence);
                    self.last_write_materialized = false;
                }
            }
            NativeClipboard::Text(_) => {}
        }
    }

    fn tick_chunks(&mut self, now: Instant) {
        if !self.sending {
            return;
        }
        let Some(due) = self.chunk_due else {
            return;
        };
        if now < due {
            return;
        }
        let settings = self.settings.snapshot();
        if settings.mode != MODE_SENDER {
            self.cancel_inner();
            return;
        }
        let Some(job) = self.current.clone() else {
            self.chunk_due = None;
            self.sending = false;
            return;
        };
        let total = job.plan.parts.len();
        match self.platform.change_count() {
            Ok(seq) if Some(seq) == self.last_own_sequence => {}
            _ => {
                self.abort_for_external_copy(job);
                return;
            }
        }
        if self.next_index >= total {
            self.complete_chunks(job);
            return;
        }
        let index = self.next_index;
        match self.write_part(&job, index) {
            Err(_reason) => {
                self.consecutive_failures += 1;
                if self.consecutive_failures >= MAX_CONSECUTIVE_WRITE_FAILURES {
                    self.emit_toast(Self::stopped_spec(self.next_index, total, true));
                    self.retain_as_last(job);
                    self.current = None;
                    self.sending = false;
                    self.chunk_due = None;
                    self.emit_send_progress(None);
                    self.start_next_job();
                } else {
                    self.chunk_due = Some(now + Duration::from_millis(job.base_interval_ms as u64));
                }
            }
            Ok(()) => {
                self.consecutive_failures = 0;
                self.next_index = index + 1;
                self.emit_send_progress(Some(crate::model::SendProgress {
                    name: job.plan.display_name.clone(),
                    index: self.next_index as u32,
                    total: total as u32,
                }));
                if self.next_index >= total {
                    self.complete_chunks(job);
                } else {
                    self.emit_toast(Self::progress_spec(
                        &job.plan.display_name,
                        self.next_index as u32,
                        total as u32,
                    ));
                    self.chunk_due = Some(now + Duration::from_millis(job.base_interval_ms as u64));
                }
            }
        }
    }

    /// 驱动定时逻辑（建议 ≤50ms 调用一次）。
    pub fn tick(&mut self, now: Instant) {
        let before = self.state_key();
        self.tick_prep(now);
        self.tick_restore(now);
        self.tick_chunks(now);
        self.emit_state_if_changed(before);
    }

    /// 外部复制通知：分块发送立即中断；进行中的后台准备直接作废。
    /// Returns whether an in-flight preparation was cancelled (its loading toast is now stale).
    pub fn notify_external_change(&mut self) -> bool {
        let before = self.state_key();
        let had_prep = self.prep.take().is_some();
        if self.sending {
            if let Some(job) = self.current.clone() {
                self.abort_for_external_copy(job);
            }
        }
        self.emit_state_if_changed(before);
        had_prep
    }

    /// 分块进度面板的「停止发送」。
    pub fn stop_sending(&mut self) -> bool {
        let before = self.state_key();
        let mut stopped = false;
        if self.sending {
            if let Some(job) = self.current.clone() {
                self.emit_toast(Self::stopped_spec(
                    self.next_index,
                    job.plan.parts.len(),
                    true,
                ));
                // Keep the interrupted job available from the tray's resend action.
                // Stopping is an explicit local action: put the original formats back too.
                self.retain_as_last(job.clone());
                self.schedule_native_restore(&job);
                stopped = true;
            }
        }
        self.chunk_due = None;
        self.sending = false;
        self.current = None;
        self.queue.clear();
        self.next_index = 0;
        self.emit_send_progress(None);
        self.emit_state_if_changed(before);
        stopped
    }

    /// 重发上一个任务。没有可重发任务或非 sender 模式 → false。
    pub fn resend_last(&mut self) -> bool {
        let before = self.state_key();
        let ok = self.resend_last_inner();
        self.emit_state_if_changed(before);
        ok
    }

    fn resend_last_inner(&mut self) -> bool {
        let settings = self.settings.snapshot();
        if settings.mode != MODE_SENDER {
            return false;
        }
        let Some(mut job) = self.last_job.take() else {
            return false;
        };
        job.base_interval_ms = Self::clamp_interval(settings.chunk_interval_ms);
        self.emit_toast(Self::preparing_spec(&job.plan.display_name, "sender"));
        self.queue.push_back(job);
        if self.current.is_none() {
            self.start_next_job();
        }
        true
    }

    fn cancel_inner(&mut self) {
        self.chunk_due = None;
        self.sending = false;
        self.current = None;
        self.queue.clear();
        self.next_index = 0;
        self.prep = None;
        self.restore_job = None;
        self.restore_deadline = None;
        self.emit_send_progress(None);
    }

    /// 取消进行中的发送、准备与队列（模式切换/敏感设置变更/退出时调用）。
    pub fn cancel(&mut self) {
        let before = self.state_key();
        self.cancel_inner();
        self.emit_state_if_changed(before);
    }

    #[cfg(test)]
    fn prep_result_ready_for_test(&self) -> bool {
        self.prep
            .as_ref()
            .is_some_and(|pending| pending.result.is_some())
    }
}

#[cfg(test)]
mod tests {
    use super::*;
    use crate::model::{PlatformError, ReadFlags, WriteReceipt};
    use std::sync::Mutex;

    struct TestClock {
        now: Mutex<Instant>,
    }

    impl TestClock {
        fn new() -> Self {
            Self {
                now: Mutex::new(Instant::now()),
            }
        }

        fn set(&self, now: Instant) {
            *self.now.lock().unwrap() = now;
        }
    }

    impl Clock for TestClock {
        fn now(&self) -> Instant {
            *self.now.lock().unwrap()
        }
    }

    struct TestPlatform {
        sequence: Mutex<u64>,
        writes: Mutex<Vec<ClipboardWrite>>,
    }

    impl TestPlatform {
        fn new() -> Self {
            Self {
                sequence: Mutex::new(1),
                writes: Mutex::new(Vec::new()),
            }
        }

        fn writes(&self) -> Vec<ClipboardWrite> {
            self.writes.lock().unwrap().clone()
        }
    }

    impl ClipboardPlatform for TestPlatform {
        fn change_count(&self) -> Result<u64, PlatformError> {
            Ok(*self.sequence.lock().unwrap())
        }

        fn read(&self, _flags: ReadFlags) -> Result<Option<ClipboardSnapshot>, PlatformError> {
            Ok(None)
        }

        fn write(&self, write: ClipboardWrite) -> Result<WriteReceipt, PlatformError> {
            let mut sequence = self.sequence.lock().unwrap();
            *sequence += 1;
            let wrote_native = matches!(
                write,
                ClipboardWrite::Native(_)
                    | ClipboardWrite::Envelope {
                        native: Some(NativeClipboard::Files { .. } | NativeClipboard::Image { .. }),
                        ..
                    }
            );
            self.writes.lock().unwrap().push(write);
            Ok(WriteReceipt {
                sequence: *sequence,
                wrote_native,
            })
        }
    }

    struct TestSettings(Mutex<AppSettings>);

    impl SettingsHandle for TestSettings {
        fn snapshot(&self) -> AppSettings {
            self.0.lock().unwrap().clone()
        }
    }

    fn fixture(
        settings: AppSettings,
    ) -> (
        SenderEngine,
        Arc<TestPlatform>,
        Arc<TestClock>,
        Arc<Mutex<Vec<ToastSpec>>>,
    ) {
        let platform = Arc::new(TestPlatform::new());
        let clock = Arc::new(TestClock::new());
        let toasts = Arc::new(Mutex::new(Vec::new()));
        let sink_toasts = toasts.clone();
        let sink: EventSink = Box::new(move |event| {
            if let EngineEvent::Toast(spec) = event {
                sink_toasts.lock().unwrap().push(spec);
            }
        });
        let platform_port: Arc<dyn ClipboardPlatform> = platform.clone();
        let clock_port: Arc<dyn Clock> = clock.clone();
        let engine = SenderEngine::new(
            platform_port,
            Arc::new(TestSettings(Mutex::new(settings))),
            clock_port,
            sink,
        );
        (engine, platform, clock, toasts)
    }

    fn sender_settings() -> AppSettings {
        let mut settings = AppSettings::default();
        settings.mode = MODE_SENDER.to_string();
        // These older tests exercise the experimental local-first coexistence branch.
        settings.text_only_clipboard_write = false;
        settings.restore_native_after_send = false;
        settings
    }

    fn temp_dir(name: &str) -> PathBuf {
        let dir = std::env::temp_dir().join(format!(
            "clipboard-bridge-ux-v3-{}-{name}",
            std::process::id()
        ));
        let _ = std::fs::remove_dir_all(&dir);
        std::fs::create_dir_all(&dir).unwrap();
        dir
    }

    fn file_snapshot(path: &Path, sequence: u64) -> ClipboardSnapshot {
        ClipboardSnapshot {
            sequence,
            content: ClipboardContent::FileList(vec![path.to_path_buf()]),
            rich_text: false,
        }
    }

    /// Advance the engine while the clipboard must stay untouched, until the worker has
    /// handed its result to the main thread (still inside the 500 ms loading window).
    fn wait_for_worker(engine: &mut SenderEngine, base: Instant) {
        let deadline = Instant::now() + Duration::from_secs(15);
        loop {
            engine.tick(base);
            if engine.prep_result_ready_for_test() {
                return;
            }
            assert!(Instant::now() < deadline, "后台准备在 15 秒内没有完成");
            std::thread::sleep(Duration::from_millis(5));
        }
    }

    #[test]
    fn local_first_commit_keeps_native_and_waits_for_minimum_loading() {
        let dir = temp_dir("single-part");
        let file = dir.join("sample.txt");
        std::fs::write(&file, b"local-first clipboard".repeat(64)).unwrap();
        let (mut engine, platform, clock, toasts) = fixture(sender_settings());
        let base = clock.now();

        engine.on_clipboard_snapshot(file_snapshot(&file, 1));
        assert!(engine.is_preparing());
        assert!(
            platform.writes().is_empty(),
            "后台准备期间剪贴板必须保持原样"
        );
        {
            let shown = toasts.lock().unwrap();
            assert_eq!(shown.len(), 1);
            assert_eq!(shown[0].variant, "loading");
            assert_eq!(shown[0].kind, "sender");
            assert_eq!(shown[0].duration_ms, 0);
            assert!(shown[0].title.starts_with("正在准备「"));
            assert!(shown[0].title.ends_with("」"));
        }

        wait_for_worker(&mut engine, base);
        assert!(platform.writes().is_empty());
        engine.tick(base + Duration::from_millis(PREP_MIN_LOADING_MS - 1));
        assert!(
            platform.writes().is_empty(),
            "加载态不足 500 ms 时不得提前写入"
        );
        engine.tick(base + Duration::from_millis(PREP_MIN_LOADING_MS));

        let writes = platform.writes();
        assert_eq!(writes.len(), 1, "信封文本与原生格式应在一次写入中并存");
        match &writes[0] {
            ClipboardWrite::Envelope {
                text,
                native: Some(NativeClipboard::Files { paths }),
            } => {
                assert!(text.starts_with("@@XCB1"));
                assert_eq!(paths, &vec![file.clone()]);
            }
            other => panic!("应写入带原文件的信封，而不是纯文本：{other:?}"),
        }
        assert_eq!(engine.last_own_sequence(), Some(2));
        assert!(!engine.is_restore_pending(), "本机优先路径不应安排定时还原");
        assert_eq!(engine.last_job_parts(), Some(1));

        {
            let shown = toasts.lock().unwrap();
            assert_eq!(shown.len(), 2);
            assert_eq!(shown[1].variant, "prepared");
            assert!(shown[1].update, "完成态应原地更新同一条 Toast");
            assert!(shown[1].duration_ms > 0);
            let inner = shown[0].title.trim_start_matches("正在准备").to_string();
            assert_eq!(shown[1].title, format!("{inner}已准备好"));
        }

        // Well past the legacy 1.5 s restore point there is still only the one write.
        engine.tick(base + Duration::from_millis(3_000));
        assert_eq!(platform.writes().len(), 1);
        assert!(!engine.is_restore_pending());
        let _ = std::fs::remove_dir_all(dir);
    }

    #[test]
    fn every_chunk_carries_the_native_file_until_the_final_update() {
        let dir = temp_dir("multi-part");
        let file = dir.join("large.bin");
        let mut random = 0x9e37_79b9u32;
        let mut bytes = Vec::with_capacity(1_500_000);
        for _ in 0..1_500_000 {
            random ^= random << 13;
            random ^= random >> 17;
            random ^= random << 5;
            bytes.push((random & 0xff) as u8);
        }
        std::fs::write(&file, bytes).unwrap();

        let mut settings = sender_settings();
        settings.chunking_enabled = true;
        settings.chunk_threshold_megabytes = 1;
        settings.chunk_payload_chars = 1_000_000;
        settings.chunk_interval_ms = 300;
        let (mut engine, platform, clock, toasts) = fixture(settings);
        let base = clock.now();

        engine.on_clipboard_snapshot(file_snapshot(&file, 1));
        wait_for_worker(&mut engine, base);
        let mut now = base + Duration::from_millis(PREP_MIN_LOADING_MS);
        clock.set(now);
        engine.tick(now);
        assert_eq!(platform.writes().len(), 1);
        let total = {
            let shown = toasts.lock().unwrap();
            let progress = shown
                .iter()
                .rev()
                .find(|toast| toast.variant == "progress")
                .expect("多块任务应显示进度 Toast")
                .clone();
            assert_eq!(progress.index, Some(1));
            assert_eq!(progress.update, true);
            assert!(progress.action.is_some());
            progress.total.unwrap() as usize
        };
        assert!(total >= 2, "测试文件应触发至少两块");

        for _ in 0..(total * 3 + 10) {
            if !engine.is_sending() {
                break;
            }
            now += Duration::from_millis(300);
            clock.set(now);
            engine.tick(now);
        }
        assert!(!engine.is_sending(), "全部块写完后应结束发送");
        let writes = platform.writes();
        assert_eq!(writes.len(), total, "每一块只写一次");
        for (index, write) in writes.iter().enumerate() {
            match write {
                ClipboardWrite::Envelope {
                    text,
                    native: Some(NativeClipboard::Files { paths }),
                } => {
                    assert!(text.starts_with("@@XCB1"), "第 {index} 块不是信封文本");
                    assert_eq!(paths, &vec![file.clone()], "第 {index} 块缺少原生文件");
                }
                other => panic!("第 {index} 块没有同时带原生格式：{other:?}"),
            }
        }
        let shown = toasts.lock().unwrap();
        let final_toast = shown.last().unwrap();
        assert_eq!(final_toast.variant, "prepared");
        assert!(final_toast.update, "全部块结束后原位更新为已准备好");
        assert!(!engine.is_restore_pending());
        let _ = std::fs::remove_dir_all(dir);
    }

    #[test]
    fn external_copy_discards_an_inflight_preparation() {
        let dir = temp_dir("external-copy");
        let file = dir.join("sample.txt");
        std::fs::write(&file, b"cancel me".repeat(128)).unwrap();
        let (mut engine, platform, clock, toasts) = fixture(sender_settings());
        let base = clock.now();

        engine.on_clipboard_snapshot(file_snapshot(&file, 1));
        wait_for_worker(&mut engine, base);
        assert!(engine.notify_external_change(), "应报告取消了一个加载态");
        assert!(!engine.is_preparing());
        engine.tick(base + Duration::from_millis(PREP_MIN_LOADING_MS + 100));
        assert!(
            platform.writes().is_empty(),
            "旧准备结果不得覆盖新复制的内容"
        );
        let shown = toasts.lock().unwrap();
        assert_eq!(
            shown
                .iter()
                .map(|toast| toast.variant.as_str())
                .collect::<Vec<_>>(),
            vec!["loading"]
        );
        assert!(
            !engine.notify_external_change(),
            "已取消的准备不应重复触发 Toast 清理"
        );
        let _ = std::fs::remove_dir_all(dir);
    }

    #[test]
    fn deferred_envelope_read_restores_native_after_short_grace() {
        let dir = temp_dir("deferred-restore");
        let file = dir.join("sample.txt");
        std::fs::write(&file, b"deferred clipboard".repeat(64)).unwrap();
        let mut settings = sender_settings();
        settings.text_only_clipboard_write = true;
        settings.restore_native_after_send = true;
        let (mut engine, platform, clock, _toasts) = fixture(settings);
        let base = clock.now();

        engine.on_clipboard_snapshot(file_snapshot(&file, 1));
        wait_for_worker(&mut engine, base);
        let mut now = base + Duration::from_millis(PREP_MIN_LOADING_MS);
        clock.set(now);
        engine.tick(now);

        let writes = platform.writes();
        assert_eq!(writes.len(), 1);
        match &writes[0] {
            ClipboardWrite::Envelope { text, native: None } => {
                assert!(text.starts_with("@@XCB1"), "应只写纯文本信封");
            }
            other => panic!("默认路径应只写信封文本：{other:?}"),
        }
        assert!(engine.is_restore_pending());
        let envelope_seq = engine.last_own_sequence().unwrap();

        // Simulate GetClipboardData materializing the delayed CF_UNICODETEXT: Windows writes
        // the actual data and advances the sequence number.
        let rendered_seq = {
            let mut sequence = platform.sequence.lock().unwrap();
            *sequence += 1;
            *sequence
        };
        assert_ne!(rendered_seq, envelope_seq);
        engine.on_deferred_render(rendered_seq);
        assert_eq!(engine.last_own_sequence(), Some(rendered_seq));

        // A history/phone-continuity monitor can be the first reader and materialize the
        // delayed format. The cross-network clipboard channel acknowledges separately and
        // reads ~130–180 ms later; it must still find the envelope text at +300 ms.
        clock.set(now + Duration::from_millis(300));
        engine.tick(now + Duration::from_millis(300));
        assert_eq!(
            platform.writes().len(),
            1,
            "后台剪贴板监视器抢先读取后，通道仍应有机会读到信封"
        );

        now += Duration::from_millis(DEFERRED_RESTORE_GRACE_MS - 1);
        clock.set(now);
        engine.tick(now);
        assert_eq!(platform.writes().len(), 1, "短暂宽限期内通道仍可读取信封");

        now += Duration::from_millis(1);
        clock.set(now);
        engine.tick(now);
        let writes = platform.writes();
        assert_eq!(writes.len(), 2);
        assert!(
            matches!(
                &writes[1],
                ClipboardWrite::Native(NativeClipboard::Files { paths })
                    if paths == &vec![file.clone()]
            ),
            "读取后应立刻还原本机原文件"
        );
        assert!(!engine.is_restore_pending());
        let _ = std::fs::remove_dir_all(dir);
    }

    fn incompressible_file(dir: &Path, name: &str) -> PathBuf {
        let file = dir.join(name);
        let mut random = 0x9e37_79b9u32;
        let mut bytes = Vec::with_capacity(1_500_000);
        for _ in 0..1_500_000 {
            random ^= random << 13;
            random ^= random >> 17;
            random ^= random << 5;
            bytes.push((random & 0xff) as u8);
        }
        std::fs::write(&file, bytes).unwrap();
        file
    }

    fn next_materialized_sequence(platform: &TestPlatform) -> u64 {
        let mut sequence = platform.sequence.lock().unwrap();
        *sequence += 1;
        *sequence
    }

    fn deferred_chunk_settings() -> AppSettings {
        let mut settings = sender_settings();
        settings.text_only_clipboard_write = true;
        settings.restore_native_after_send = true;
        settings.chunking_enabled = true;
        settings.chunk_threshold_megabytes = 1;
        settings.chunk_payload_chars = 1_000_000;
        settings.chunk_interval_ms = 300;
        settings
    }

    #[test]
    fn chunked_deferred_envelopes_restore_native_after_final_read() {
        let dir = temp_dir("deferred-chunks");
        let file = incompressible_file(&dir, "large.bin");
        let (mut engine, platform, clock, _toasts) = fixture(deferred_chunk_settings());
        let base = clock.now();
        engine.on_clipboard_snapshot(file_snapshot(&file, 1));
        wait_for_worker(&mut engine, base);
        let mut now = base + Duration::from_millis(PREP_MIN_LOADING_MS);
        clock.set(now);
        engine.tick(now);

        let total = engine.current_progress().unwrap().total as usize;
        assert!(total >= 2, "测试文件应至少分成两块");
        engine.on_deferred_render(next_materialized_sequence(&platform));
        for _ in 0..(total * 3 + 10) {
            if !engine.is_sending() {
                break;
            }
            now += Duration::from_millis(300);
            clock.set(now);
            engine.tick(now);
        }
        assert!(!engine.is_sending());
        let writes = platform.writes();
        assert_eq!(writes.len(), total, "每一块都只写一次延迟信封");
        assert!(
            writes
                .iter()
                .all(|write| matches!(write, ClipboardWrite::Envelope { native: None, .. })),
            "纯文本模式下每一块都不得同时夹带原生格式"
        );
        assert!(engine.is_restore_pending());

        // The clipboard channel can read the last chunk immediately after it is published.
        engine.on_deferred_render(next_materialized_sequence(&platform));
        now += Duration::from_millis(DEFERRED_RESTORE_GRACE_MS - 1);
        clock.set(now);
        engine.tick(now);
        assert_eq!(platform.writes().len(), total, "宽限期内不应覆盖信封");
        now += Duration::from_millis(1);
        clock.set(now);
        engine.tick(now);
        let writes = platform.writes();
        assert_eq!(writes.len(), total + 1);
        assert!(matches!(
            writes.last().unwrap(),
            ClipboardWrite::Native(NativeClipboard::Files { paths })
                if paths == &vec![file.clone()]
        ));
        let _ = std::fs::remove_dir_all(dir);
    }

    #[test]
    fn stopping_deferred_chunks_restores_native_file() {
        let dir = temp_dir("deferred-stop");
        let file = incompressible_file(&dir, "large.bin");
        let (mut engine, platform, clock, _toasts) = fixture(deferred_chunk_settings());
        let base = clock.now();
        engine.on_clipboard_snapshot(file_snapshot(&file, 1));
        wait_for_worker(&mut engine, base);
        let mut now = base + Duration::from_millis(PREP_MIN_LOADING_MS);
        clock.set(now);
        engine.tick(now);
        assert!(engine.is_sending());

        engine.on_deferred_render(next_materialized_sequence(&platform));
        assert!(engine.stop_sending());
        assert!(engine.is_restore_pending());
        now += Duration::from_millis(DEFERRED_RESTORE_GRACE_MS);
        clock.set(now);
        engine.tick(now);
        assert!(matches!(
            platform.writes().last().unwrap(),
            ClipboardWrite::Native(NativeClipboard::Files { paths })
                if paths == &vec![file.clone()]
        ));
        assert!(!engine.is_restore_pending());
        let _ = std::fs::remove_dir_all(dir);
    }
}
