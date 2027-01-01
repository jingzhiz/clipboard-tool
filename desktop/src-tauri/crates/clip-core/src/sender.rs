//! 发送端同步状态机（对齐 C# `SenderEngine.cs` 与 TECH_PLAN §2.3）。
//!
//! 由 app 的 actor 线程调用；不内部加锁。`tick(now)` 驱动分块发送（每 interval 写一块，
//! 写失败原地重试，连续 3 次失败停止）与 1.5 秒后的原生内容还原。

use std::collections::VecDeque;
use std::path::{Path, PathBuf};
use std::sync::Arc;
use std::time::{Duration, Instant};

use crate::archive::{pack_paths, paths_total_size};
use crate::envelope::{
    encode_parts, encode_parts_with_threshold, envelope_char_len, TransferKind, TransferPackage,
};
use crate::format::{envelope_size, format_bytes};
use crate::image::{build_image_name, encode_payload, extension_for_format};
use crate::model::{
    ClipboardContent, ClipboardPlatform, ClipboardSnapshot, ClipboardWrite, Clock, EngineEvent,
    EventSink, NativeClipboard, SettingsHandle, ToastLevel,
};
use crate::settings::{AppSettings, MODE_SENDER};

/// 单块信封字符数达到该值（1 Mi）时 toast 改为“体积较大”提示。
pub const LARGE_ENVELOPE_CHARS: u64 = 1024 * 1024;
/// 发送完成后还原原生内容的延迟。
pub const NATIVE_RESTORE_DELAY_MS: u64 = 1500;
/// 分块写入连续失败次数上限。
pub const MAX_CONSECUTIVE_WRITE_FAILURES: u32 = 3;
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
    sending: bool,
    chunk_due: Option<Instant>,
    last_own_sequence: Option<u64>,
}

impl SenderEngine {
    /// 构造发送端（不依赖数据目录）。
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
            sending: false,
            chunk_due: None,
            last_own_sequence: None,
        }
    }

    /// 与 `new` 相同，但保留一个 data_dir 供 app 对称传参（当前发送端不写盘）。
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

    /// 队列中还有任务，或正在发送（多块轮播/单块处理中）。
    pub fn is_sending(&self) -> bool {
        self.current.is_some() || !self.queue.is_empty()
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

    /// 正在等待 1.5 秒后的原生内容还原。
    pub fn is_restore_pending(&self) -> bool {
        self.restore_job.is_some()
    }

    /// 多块轮播中的当前进度（index = 已成功写入的块数；1 基计数）。非轮播时为 None。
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

    fn toast(&mut self, level: ToastLevel, text: String, duration_ms: u32) {
        (self.events)(EngineEvent::Toast {
            level,
            text,
            duration_ms,
        });
    }

    fn emit_send_progress(&mut self, p: Option<crate::model::SendProgress>) {
        (self.events)(EngineEvent::SendProgress(p));
    }

    fn state_key(&self) -> (bool, Option<String>, usize, bool) {
        (
            self.is_sending(),
            self.last_job.as_ref().map(|j| j.plan.display_name.clone()),
            self.queue.len(),
            self.restore_job.is_some(),
        )
    }

    fn emit_state_if_changed(&mut self, before: (bool, Option<String>, usize, bool)) {
        if self.state_key() != before {
            (self.events)(EngineEvent::StateChanged);
        }
    }

    fn clamp_interval(ms: i32) -> u32 {
        ms.clamp(MIN_INTERVAL_MS, MAX_INTERVAL_MS) as u32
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
        let seq = snapshot.sequence;
        match snapshot.content {
            ClipboardContent::FileList(paths) => {
                let paths: Vec<PathBuf> = paths
                    .into_iter()
                    .filter(|p| !p.as_os_str().to_string_lossy().trim().is_empty())
                    .collect();
                if paths.is_empty() || !settings.auto_pack_files {
                    return;
                }
                self.try_pack_files(paths, seq, &settings);
            }
            ClipboardContent::Image(payload) => {
                self.try_pack_image(payload, seq, snapshot.rich_text, &settings);
            }
            ClipboardContent::Text(_) => {
                // 纯文本永不打包（C# 行为）；T=T 信封只由调用方显式编码（测试/其他工具）。
            }
        }
    }

    fn auto_pack_limit(settings: &AppSettings) -> u64 {
        settings.max_auto_pack_megabytes.max(0) as u64 * 1024 * 1024
    }

    fn try_pack_files(&mut self, paths: Vec<PathBuf>, seq: u64, settings: &AppSettings) {
        let limit = Self::auto_pack_limit(settings);
        let total = match paths_total_size(&paths) {
            Ok(t) => t,
            Err(e) => {
                self.toast(ToastLevel::Error, format!("打包失败：{e}"), 5000);
                return;
            }
        };
        if total > limit {
            self.toast(
                ToastLevel::Warn,
                format!(
                    "超过自动打包上限（{} MB，本次 {}），未自动打包",
                    settings.max_auto_pack_megabytes,
                    format_bytes(total)
                ),
                4000,
            );
            return;
        }
        match pack_paths(&paths) {
            Ok(out) => {
                let package = TransferPackage {
                    kind: TransferKind::Files,
                    name: out.display_name,
                    payload: out.zip,
                };
                self.start_send(
                    package,
                    seq,
                    settings,
                    Some(NativeClipboard::Files { paths }),
                    TransferKind::Files,
                );
            }
            Err(e) => {
                self.toast(ToastLevel::Error, format!("打包失败：{e}"), 5000);
            }
        }
    }

    fn try_pack_image(
        &mut self,
        payload: crate::model::ImagePayload,
        seq: u64,
        rich_text: bool,
        settings: &AppSettings,
    ) {
        if !settings.auto_pack_images {
            return;
        }
        if rich_text {
            self.toast(
                ToastLevel::Info,
                "检测到富文本/Office 内容，已跳过自动打包".into(),
                3000,
            );
            return;
        }
        let encoded = match encode_payload(
            &payload,
            settings.image_encoding_enum(),
            settings.jpeg_quality,
            settings.max_image_dimension.max(0) as u32,
        ) {
            Ok(e) => e,
            Err(e) => {
                self.toast(ToastLevel::Error, format!("打包失败：{e}"), 5000);
                return;
            }
        };
        if encoded.bytes.is_empty() {
            return;
        }
        let limit = Self::auto_pack_limit(settings);
        if encoded.bytes.len() as u64 > limit {
            self.toast(
                ToastLevel::Warn,
                format!(
                    "超过自动打包上限（{} MB），未自动打包",
                    settings.max_auto_pack_megabytes
                ),
                4000,
            );
            return;
        }
        let name = build_image_name(extension_for_format(encoded.format));
        let package = TransferPackage {
            kind: TransferKind::Image,
            name,
            payload: encoded.bytes,
        };
        // 保留原始位图（不是重新编码后的 JPEG/PNG）用于还原与本机粘贴。
        let native = NativeClipboard::Image {
            payload,
            add_file: None,
        };
        self.start_send(package, seq, settings, Some(native), TransferKind::Image);
    }

    fn start_send(
        &mut self,
        package: TransferPackage,
        read_sequence: u64,
        settings: &AppSettings,
        native: Option<NativeClipboard>,
        kind: TransferKind,
    ) {
        let encoded = if settings.chunking_enabled {
            encode_parts_with_threshold(
                &package,
                settings.chunk_threshold_megabytes.max(0) as usize * 1024 * 1024,
                settings.chunk_payload_chars.max(0) as usize,
            )
        } else {
            encode_parts(&package, 0)
        };
        let parts = match encoded {
            Ok(p) => p,
            Err(e) => {
                self.toast(ToastLevel::Error, format!("打包失败：{e}"), 5000);
                return;
            }
        };
        if parts.is_empty() {
            self.toast(ToastLevel::Error, "打包失败：信封编码结果为空".into(), 5000);
            return;
        }
        // 空闲时校验读取期间剪贴板是否又变了；忙时（队列）不校验。
        if !self.is_sending() {
            match self.platform.change_count() {
                Ok(seq) if seq == read_sequence => {}
                _ => return, // 处理期间剪贴板内容已变化，放弃写入信封（静默）
            }
        }
        let job = SendJob {
            plan: Arc::new(JobPlan {
                parts,
                native,
                display_name: package.name,
                kind,
            }),
            base_interval_ms: Self::clamp_interval(settings.chunk_interval_ms),
        };
        if self.is_sending() {
            let ahead = self.queue.len() + usize::from(self.current.is_some());
            let name = job.plan.display_name.clone();
            self.queue.push_back(job);
            self.toast(
                ToastLevel::Info,
                format!("已打包：{name}｜排队发送（前面还有 {ahead} 个）"),
                4000,
            );
        } else {
            self.queue.push_back(job);
            self.start_next_job();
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
                    self.report_single_part_sent(&job);
                    self.retain_as_last(job);
                }
                Err(reason) => {
                    self.toast(
                        ToastLevel::Error,
                        format!("写入剪贴板失败，未生成信封：{reason}"),
                        5000,
                    );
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

    fn report_single_part_sent(&mut self, job: &SendJob) {
        let chars = envelope_char_len(&job.plan.parts[0]);
        let size_text = format!("{}（按字符）", envelope_size(chars));
        if chars >= LARGE_ENVELOPE_CHARS {
            self.toast(
                ToastLevel::Warn,
                format!(
                    "已打包：{}，信封 {size_text}。体积较大：若内网提示“信封损坏或通道截断”，请在设置中确认已开启自动分块发送（需通道自动同步剪贴板）或减小文件",
                    job.plan.display_name
                ),
                8000,
            );
        } else {
            self.toast(
                ToastLevel::Info,
                format!(
                    "已打包：{}，信封 {size_text}｜Ctrl+V 粘进跨网通道",
                    job.plan.display_name
                ),
                5000,
            );
        }
        self.schedule_native_restore(job);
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
                Ok(())
            }
            Err(e) => Err(e.message),
        }
    }

    fn start_carousel(&mut self, job: SendJob) {
        if let Err(reason) = self.write_part(&job, 0) {
            self.toast(
                ToastLevel::Error,
                format!("写入剪贴板失败，未生成信封：{reason}"),
                5000,
            );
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
        let total_chars: u64 = job.plan.parts.iter().map(|p| envelope_char_len(p)).sum();
        self.toast(
            ToastLevel::Info,
            format!(
                "已打包：{}，分块发送 1/{total}｜信封共 {}（按字符）",
                job.plan.display_name,
                envelope_size(total_chars)
            ),
            5000,
        );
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
        let total = job.plan.parts.len();
        self.toast(
            ToastLevel::Info,
            format!(
                "分块发送完成：「{}」{total} 块｜内网若提示缺块，右键托盘 →“重发上一个文件”",
                job.plan.display_name
            ),
            6000,
        );
        self.retain_as_last(job.clone());
        self.schedule_native_restore(&job);
        self.start_next_job();
    }

    fn abort_for_external_copy(&mut self, job: SendJob) {
        self.chunk_due = None;
        self.sending = false;
        self.current = None;
        let progress = format!("已发 {}/{} 块", self.next_index, job.plan.parts.len());
        self.toast(
            ToastLevel::Warn,
            format!(
                "发送已中断：检测到新的复制操作（「{}」{progress}）｜需要时右键托盘 →“重发上一个文件”",
                job.plan.display_name
            ),
            6000,
        );
        self.retain_as_last(job);
        self.emit_send_progress(None);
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
        self.restore_deadline =
            Some(self.clock.now() + Duration::from_millis(NATIVE_RESTORE_DELAY_MS));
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
        // 仍在发送/队列非空（IsSending）→ 丢弃本次还原（新任务完成时会重新排期）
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
        // 轮播期间检测外部复制：序列号不再等于我们最近一次写入 → 立即中断。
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
            Err(reason) => {
                self.consecutive_failures += 1;
                if self.consecutive_failures >= MAX_CONSECUTIVE_WRITE_FAILURES {
                    self.toast(
                        ToastLevel::Error,
                        format!(
                            "分块发送失败，已停止（第 {}/{total} 块）：{reason}",
                            index + 1
                        ),
                        5000,
                    );
                    self.current = None;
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
                    self.chunk_due = Some(now + Duration::from_millis(job.base_interval_ms as u64));
                }
            }
        }
    }

    /// 驱动定时逻辑（`now` 传 `clock.now()`；建议 ≤50ms 调用一次）。
    pub fn tick(&mut self, now: Instant) {
        let before = self.state_key();
        self.tick_restore(now);
        self.tick_chunks(now);
        self.emit_state_if_changed(before);
    }

    /// 外部复制通知：若正在轮播发送则立即中断（保留为“上一个文件”以便重发）。
    /// 注意：仅由 app 在确认是**外部**变更（seq != last_own_sequence）时调用；自己的写入不要调用。
    pub fn notify_external_change(&mut self) {
        let before = self.state_key();
        if self.sending {
            if let Some(job) = self.current.clone() {
                self.abort_for_external_copy(job);
            }
        }
        self.emit_state_if_changed(before);
    }

    /// 重发上一个任务（完成后成为新的 last_job 可再次重发）。没有可重发任务或非 sender 模式 → false。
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
        let desc = if job.plan.parts.len() > 1 {
            format!("{}（{} 块）", job.plan.display_name, job.plan.parts.len())
        } else {
            job.plan.display_name.clone()
        };
        self.queue.push_back(job);
        self.toast(ToastLevel::Info, format!("重新发送：{desc}"), 4000);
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
        // 偏差（按 PRD S-10/S-20）：取消同时放弃等待中的原生还原，避免切模式/退出后仍写剪贴板。
        self.restore_job = None;
        self.restore_deadline = None;
        self.emit_send_progress(None);
    }

    /// 取消进行中的发送并清空队列（模式切换/退出时调用）。同时清掉等待中的原生还原。
    pub fn cancel(&mut self) {
        let before = self.state_key();
        self.cancel_inner();
        self.emit_state_if_changed(before);
    }
}
