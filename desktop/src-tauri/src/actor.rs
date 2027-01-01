//! Engine actor: one dedicated OS thread owns the settings store, the shared settings handle,
//! the clipboard platform handle and both clip-core engines. All engine interaction is serialized
//! through this message loop; UI commands talk to it through `std::sync::mpsc` and reply channels.

use std::sync::atomic::{AtomicBool, Ordering};
use std::sync::mpsc::{self, Receiver, RecvTimeoutError, Sender};
use std::sync::{Arc, Mutex};
use std::thread::{self, JoinHandle};
use std::time::{Duration, Instant};

use clip_core::{
    AppSettings, ClipboardContent, ClipboardPlatform, Clock, EngineEvent, EventSink, ReadFlags,
    ReceiveProgress, ReceiverEngine, SendProgress, SenderEngine, SettingsHandle, SettingsStore,
    SharedSettings, SystemClock, ToastLevel,
};
use serde::Serialize;
use serde_json::Value;
use tauri::{AppHandle, Emitter};
use tauri_plugin_autostart::ManagerExt as _;

use crate::ipc::{
    ReceiveProgressEvent, RuntimeView, SaveOutcome, SendProgressEvent, SettingsView, ToastEvent,
};
use crate::{logging, tray, windows};

pub type Reply<T> = Sender<Result<T, String>>;

const READ_DELAY: Duration = Duration::from_millis(50);
const TICK_INTERVAL: Duration = Duration::from_millis(50);
const LOOP_WAIT: Duration = Duration::from_millis(25);
#[cfg(target_os = "macos")]
const MAC_POLL_INTERVAL: Duration = Duration::from_millis(300);
const TOAST_DEFAULT_MS: u32 = 5_000;
const TOAST_MAX_MS: u32 = 60_000;
const TOAST_TEXT_MAX_CHARS: usize = 600;
const MODE_HINT_MS: u32 = 3_000;
const SHUTDOWN_WAIT: Duration = Duration::from_millis(3_000);

pub enum ActorMsg {
    /// Raw clipboard-change notification from the Windows platform worker.
    Clipboard(clip_core::Seq),
    /// Engine events re-queued so they are handled in actor order.
    EngineEvent(EngineEvent),
    GetSettings(Reply<SettingsView>),
    GetState(Reply<RuntimeView>),
    SaveSettings {
        settings: Value,
        base_revision: u64,
        reply: Reply<SaveOutcome>,
    },
    SetMode(String),
    PasteLatest,
    ResendLast,
    DismissProgress(Reply<()>),
    DismissToast {
        token: u64,
        reply: Reply<()>,
    },
    /// Event from the webview: `{ window: "settings" | "progress" | "toast" }`.
    FrontendReady(String),
    RefreshTray,
    Shutdown(Reply<()>),
}

/// Managed Tauri state shared with tray callbacks and the exit hook.
pub struct AppCtl {
    pub tx: Sender<ActorMsg>,
    pub quit: AtomicBool,
    join: Mutex<Option<JoinHandle<()>>>,
}

impl AppCtl {
    /// Managed state must exist before any webview is created: a fast first window can invoke
    /// commands while `setup` is still running. The actor thread handle is attached shortly
    /// afterwards with [`AppCtl::set_join`].
    pub fn new(tx: Sender<ActorMsg>) -> Self {
        Self {
            tx,
            quit: AtomicBool::new(false),
            join: Mutex::new(None),
        }
    }

    pub fn set_join(&self, join: JoinHandle<()>) {
        match self.join.lock() {
            Ok(mut guard) => *guard = Some(join),
            Err(poisoned) => *poisoned.into_inner() = Some(join),
        }
    }

    /// Explicit quit (tray menu / only real exit path): set the quit flag, then let Tauri exit.
    pub fn request_quit(&self, app: &AppHandle) {
        self.quit.store(true, Ordering::SeqCst);
        app.exit(0);
    }

    /// `RunEvent::Exit`: ask the actor to stop (queued after any in-flight commands) and join it.
    pub fn shutdown_and_join(&self) {
        let (reply_tx, reply_rx) = mpsc::channel();
        if self.tx.send(ActorMsg::Shutdown(reply_tx)).is_ok() {
            let _ = reply_rx.recv_timeout(SHUTDOWN_WAIT);
        }
        let handle = match self.join.lock() {
            Ok(mut guard) => guard.take(),
            Err(poisoned) => poisoned.into_inner().take(),
        };
        if let Some(handle) = handle {
            let _ = handle.join();
        }
    }
}

pub struct PlatformBundle {
    pub platform: Arc<dyn ClipboardPlatform>,
    #[cfg(windows)]
    windows_clipboard: clip_platform_windows::WindowsClipboard,
}

/// Create the platform layer. The Windows worker thread is started here; on macOS the
/// NSPasteboard dispatcher forwards every access to the Tauri main thread.
pub fn create_platform(app: &AppHandle, tx: Sender<ActorMsg>) -> Result<PlatformBundle, String> {
    #[cfg(windows)]
    {
        let _ = app;
        let callback_tx = tx;
        let windows_clipboard = clip_platform_windows::WindowsClipboard::new(move |seq| {
            // Called on the clipboard worker thread: only post to the actor, never block.
            let _ = callback_tx.send(ActorMsg::Clipboard(seq));
        })
        .map_err(|e| format!("clipboard platform init failed: {e}"))?;
        let platform: Arc<dyn ClipboardPlatform> = Arc::new(windows_clipboard.clone());
        Ok(PlatformBundle {
            platform,
            windows_clipboard,
        })
    }
    #[cfg(target_os = "macos")]
    {
        let _ = tx;
        let main_handle = app.clone();
        let dispatcher = move |job: Box<dyn FnOnce() + Send + 'static>| {
            let _ = main_handle.run_on_main_thread(job);
        };
        let mac_clipboard = clip_platform_macos::MacClipboard::new(dispatcher);
        let platform: Arc<dyn ClipboardPlatform> = Arc::new(mac_clipboard);
        Ok(PlatformBundle { platform })
    }
    #[cfg(not(any(windows, target_os = "macos")))]
    {
        let _ = (app, tx);
        Err("unsupported platform".to_string())
    }
}

/// Spawn the engine actor thread.
pub fn spawn_actor(
    app: AppHandle,
    tx: Sender<ActorMsg>,
    rx: Receiver<ActorMsg>,
    store: SettingsStore,
    settings: AppSettings,
    bundle: PlatformBundle,
    show_startup_hint: bool,
) -> JoinHandle<()> {
    thread::Builder::new()
        .name("clip-actor".to_string())
        .spawn(
            move || match Actor::new(app, tx, store, settings, bundle, show_startup_hint) {
                Ok(actor) => actor.run(rx),
                Err(e) => logging::error("actor", &format!("actor init failed: {e}")),
            },
        )
        .expect("failed to spawn clip-actor thread")
}

struct Actor {
    app: AppHandle,
    tx: Sender<ActorMsg>,
    platform: Arc<dyn ClipboardPlatform>,
    #[cfg(windows)]
    windows_clipboard: clip_platform_windows::WindowsClipboard,
    store: SettingsStore,
    shared: Arc<SharedSettings>,
    settings: AppSettings,
    revision: u64,
    autostart_effective: bool,
    notification_status: String,
    sender: SenderEngine,
    receiver: ReceiverEngine,
    clock: Arc<dyn Clock>,
    pending_read_at: Option<Instant>,
    next_tick: Instant,
    #[cfg(target_os = "macos")]
    last_poll: Instant,
    #[cfg(target_os = "macos")]
    poll_seq: Option<clip_core::Seq>,
    toast_token: u64,
    toast_deadline: Option<Instant>,
    toast_payload: Option<ToastEvent>,
    current_progress: Option<ReceiveProgress>,
    progress_dismissed_id: Option<String>,
    send_progress: Option<SendProgress>,
    startup_hint_pending: bool,
}

impl Actor {
    fn new(
        app: AppHandle,
        tx: Sender<ActorMsg>,
        store: SettingsStore,
        settings: AppSettings,
        bundle: PlatformBundle,
        show_startup_hint: bool,
    ) -> Result<Self, String> {
        let notification_status: String = if cfg!(target_os = "macos") {
            // TODO(mac): UNUserNotificationCenter authorization status is not wired in this
            // build; macOS falls back to the toast window and reports "unknown".
            "unknown".to_string()
        } else {
            "not_supported".to_string()
        };

        // Startup autostart sync: settings is the source of truth; registry state is diagnostic.
        let mut autostart_effective = app.autolaunch().is_enabled().unwrap_or(false);
        if settings.auto_start {
            if let Err(e) = app.autolaunch().enable() {
                logging::warn("autostart", &format!("startup enable failed: {e}"));
            }
        } else if autostart_effective {
            if let Err(e) = app.autolaunch().disable() {
                logging::warn("autostart", &format!("startup disable failed: {e}"));
            }
        }
        autostart_effective = app.autolaunch().is_enabled().unwrap_or(autostart_effective);
        logging::info(
            "autostart",
            &format!(
                "startup sync: settings.autoStart={} effective={}",
                settings.auto_start, autostart_effective
            ),
        );

        let shared = Arc::new(SharedSettings::new(settings.clone()));
        let handle: Arc<dyn SettingsHandle> = shared.clone();
        let clock: Arc<dyn Clock> = Arc::new(SystemClock);

        let sink_tx = tx.clone();
        let sink_sender: EventSink = Box::new(move |event| {
            let _ = sink_tx.send(ActorMsg::EngineEvent(event));
        });
        let sink_tx2 = tx.clone();
        let sink_receiver: EventSink = Box::new(move |event| {
            let _ = sink_tx2.send(ActorMsg::EngineEvent(event));
        });

        let sender = SenderEngine::new(
            bundle.platform.clone(),
            handle.clone(),
            clock.clone(),
            sink_sender,
        );
        let receiver = ReceiverEngine::new(
            bundle.platform.clone(),
            handle,
            clock.clone(),
            sink_receiver,
            // ReceiverEngine::new 接收数据目录本身，并自行追加 `Received/`。
            // 不能传 received_dir()，否则会写成 `<data>/Received/Received/<ID>`。
            clip_core::data_dir(),
        );

        #[cfg(target_os = "macos")]
        let (last_poll, poll_seq) = (Instant::now(), bundle.platform.change_count().ok());

        let mut actor = Self {
            app,
            tx,
            platform: bundle.platform,
            #[cfg(windows)]
            windows_clipboard: bundle.windows_clipboard,
            store,
            shared,
            settings,
            revision: 1,
            autostart_effective,
            notification_status,
            sender,
            receiver,
            clock,
            pending_read_at: None,
            next_tick: Instant::now(),
            #[cfg(target_os = "macos")]
            last_poll,
            #[cfg(target_os = "macos")]
            poll_seq,
            toast_token: 0,
            toast_deadline: None,
            toast_payload: None,
            current_progress: None,
            progress_dismissed_id: None,
            send_progress: None,
            startup_hint_pending: show_startup_hint,
        };
        actor.refresh_tray();
        actor.emit_settings_and_state();
        Ok(actor)
    }

    fn run(mut self, rx: Receiver<ActorMsg>) {
        logging::info("actor", "actor loop started");
        loop {
            self.periodic();
            match rx.recv_timeout(LOOP_WAIT) {
                Ok(msg) => {
                    if self.handle_message(msg) {
                        break;
                    }
                }
                Err(RecvTimeoutError::Timeout) => {}
                Err(RecvTimeoutError::Disconnected) => {
                    logging::warn("actor", "actor channel disconnected");
                    break;
                }
            }
        }
        self.shutdown();
        logging::info("actor", "actor loop stopped");
    }

    fn periodic(&mut self) {
        let now = Instant::now();

        if let Some(due) = self.pending_read_at {
            if now >= due {
                self.pending_read_at = None;
                self.read_snapshot_and_feed();
            }
        }

        if now >= self.next_tick {
            self.next_tick = now + TICK_INTERVAL;
            let t = self.clock.now();
            self.sender.tick(t);
            self.receiver.tick(t);
        }

        if let Some(deadline) = self.toast_deadline {
            if Instant::now() >= deadline {
                // The deadline belongs to the current toast only (reset on every new toast).
                self.toast_deadline = None;
                self.toast_payload = None;
                windows::hide_toast(&self.app);
            }
        }

        #[cfg(target_os = "macos")]
        {
            if now.duration_since(self.last_poll) >= MAC_POLL_INTERVAL {
                self.last_poll = now;
                self.poll_macos();
            }
        }
    }

    /// Returns true when the actor should stop.
    fn handle_message(&mut self, msg: ActorMsg) -> bool {
        match msg {
            ActorMsg::Clipboard(seq) => self.on_platform_change(seq),
            ActorMsg::EngineEvent(event) => self.on_engine_event(event),
            ActorMsg::GetSettings(reply) => {
                let _ = reply.send(Ok(self.settings_view()));
            }
            ActorMsg::GetState(reply) => {
                let _ = reply.send(Ok(self.runtime_view()));
            }
            ActorMsg::SaveSettings {
                settings,
                base_revision,
                reply,
            } => {
                let outcome = self.save_from_json(settings, base_revision);
                let _ = reply.send(Ok(outcome));
            }
            ActorMsg::SetMode(mode) => self.set_mode(mode),
            ActorMsg::PasteLatest => {
                let ok = self.receiver.paste_latest();
                logging::info("actor", &format!("paste latest requested: ok={ok}"));
                self.refresh_tray();
            }
            ActorMsg::ResendLast => {
                let ok = self.sender.resend_last();
                logging::info("actor", &format!("resend last requested: ok={ok}"));
                self.refresh_tray();
            }
            ActorMsg::DismissProgress(reply) => {
                self.dismiss_progress();
                let _ = reply.send(Ok(()));
            }
            ActorMsg::DismissToast { token, reply } => {
                self.dismiss_toast(token);
                let _ = reply.send(Ok(()));
            }
            ActorMsg::FrontendReady(window) => self.on_frontend_ready(&window),
            ActorMsg::RefreshTray => self.refresh_tray(),
            ActorMsg::Shutdown(reply) => {
                let _ = reply.send(Ok(()));
                return true;
            }
        }
        false
    }

    // ------------------------------------------------------------------ clipboard flow

    fn on_platform_change(&mut self, fallback_seq: clip_core::Seq) {
        let seq = self.platform.change_count().unwrap_or(fallback_seq);
        if self.is_own_sequence(seq) {
            logging::debug(
                "actor",
                &format!("clipboard change seq={seq} is own write; ignored"),
            );
            return;
        }
        // An external change is pending: tell the sender immediately (it may cancel chunked
        // sending); the actual read happens ~50 ms later to debounce clipboard bursts.
        self.sender.notify_external_change();
        self.pending_read_at = Some(Instant::now() + READ_DELAY);
        logging::debug(
            "actor",
            &format!("external clipboard change seq={seq}; read scheduled"),
        );
    }

    fn is_own_sequence(&self, seq: clip_core::Seq) -> bool {
        self.sender.last_own_sequence() == Some(seq)
            || self.receiver.last_own_sequence() == Some(seq)
    }

    fn read_snapshot_and_feed(&mut self) {
        let snapshot = match self.platform.read(ReadFlags::ALL) {
            Ok(Some(snapshot)) => snapshot,
            Ok(None) => return,
            Err(e) => {
                logging::warn(
                    "actor",
                    &format!("clipboard read failed busy={}: {}", e.busy, e.message),
                );
                return;
            }
        };
        let seq = snapshot.sequence;
        if self.is_own_sequence(seq) {
            logging::debug(
                "actor",
                &format!("snapshot seq={seq} is own write; ignored"),
            );
            return;
        }
        let kind = match &snapshot.content {
            ClipboardContent::FileList(paths) => format!("files({})", paths.len()),
            ClipboardContent::Image(_) => "image".to_string(),
            ClipboardContent::Text(_) => "text".to_string(),
        };
        logging::debug(
            "actor",
            &format!(
                "snapshot seq={seq} kind={kind} rich_text={}",
                snapshot.rich_text
            ),
        );
        if self.settings.is_sender() {
            self.sender.on_clipboard_snapshot(snapshot);
        } else if matches!(snapshot.content, ClipboardContent::Text(_)) {
            self.receiver.on_text_snapshot(snapshot);
        }
    }

    #[cfg(target_os = "macos")]
    fn poll_macos(&mut self) {
        // macOS has no clipboard-change notification: poll changeCount every ~300 ms and only
        // read the pasteboard when it actually changed.
        let seq = match self.platform.change_count() {
            Ok(seq) => seq,
            Err(_) => return,
        };
        if self.poll_seq == Some(seq) {
            return;
        }
        self.poll_seq = Some(seq);
        if self.is_own_sequence(seq) {
            return;
        }
        self.sender.notify_external_change();
        self.pending_read_at = Some(Instant::now() + READ_DELAY);
        logging::debug(
            "actor",
            &format!("macOS external clipboard change seq={seq}"),
        );
    }

    // ------------------------------------------------------------------ settings

    fn save_from_json(&mut self, settings: Value, base_revision: u64) -> SaveOutcome {
        if base_revision != self.revision {
            return SaveOutcome::err(
                self.settings_view(),
                "conflict",
                "设置已被其他操作更新，请使用最新视图重试",
            );
        }
        let bytes = match serde_json::to_vec(&settings) {
            Ok(bytes) => bytes,
            Err(e) => {
                return SaveOutcome::err(
                    self.settings_view(),
                    "invalid_settings",
                    format!("设置格式无效：{e}"),
                );
            }
        };
        match clip_core::parse_settings_bytes(&bytes) {
            Ok(parsed) => self.apply_settings(parsed, base_revision),
            Err(e) => SaveOutcome::err(
                self.settings_view(),
                "invalid_settings",
                format!("设置格式无效：{e}"),
            ),
        }
    }

    fn set_mode(&mut self, mode: String) {
        if self.settings.mode == mode {
            return;
        }
        let mut next = self.settings.clone();
        next.mode = mode;
        let revision = self.revision;
        let outcome = self.apply_settings(next, revision);
        if !outcome.ok {
            let message = outcome
                .error
                .as_ref()
                .map(|e| e.message.clone())
                .unwrap_or_else(|| "保存失败".to_string());
            let _ = self.tx.send(ActorMsg::EngineEvent(EngineEvent::Toast {
                level: ToastLevel::Error,
                text: format!("切换模式失败：{message}"),
                duration_ms: 5_000,
            }));
        }
    }

    fn apply_settings(&mut self, candidate: AppSettings, base_revision: u64) -> SaveOutcome {
        if base_revision != self.revision {
            return SaveOutcome::err(
                self.settings_view(),
                "conflict",
                "设置已被其他操作更新，请使用最新视图重试",
            );
        }
        let normalized = candidate.normalize();
        if normalized == self.settings {
            return SaveOutcome::ok(self.settings_view());
        }
        let old = self.settings.clone();
        let auto_changed = normalized.auto_start != old.auto_start;

        if auto_changed {
            let enable = normalized.auto_start;
            let result = if enable {
                self.app.autolaunch().enable()
            } else {
                self.app.autolaunch().disable()
            };
            if let Err(e) = result {
                logging::warn(
                    "settings",
                    &format!(
                        "autostart {} failed: {e}",
                        if enable { "enable" } else { "disable" }
                    ),
                );
                self.autostart_effective = self.query_autostart();
                return SaveOutcome::err(
                    self.settings_view(),
                    "autostart_failed",
                    format!(
                        "{}开机自动启动失败：{e}",
                        if enable { "启用" } else { "关闭" }
                    ),
                );
            }
            self.autostart_effective = self.query_autostart();
        }

        match self.store.save(&normalized) {
            Ok(saved) => {
                let old_mode = old.mode.clone();
                self.settings = saved.clone();
                self.shared.update(saved);
                self.revision = self.revision.saturating_add(1);

                let mode_changed = old_mode != self.settings.mode;
                let send_affected = mode_changed
                    || old.auto_pack_files != self.settings.auto_pack_files
                    || old.auto_pack_images != self.settings.auto_pack_images
                    || old.chunking_enabled != self.settings.chunking_enabled
                    || old.text_only_clipboard_write != self.settings.text_only_clipboard_write;
                if send_affected {
                    self.sender.cancel();
                    self.clear_send_ui();
                }
                if mode_changed {
                    self.clear_progress_ui();
                }
                if old.receive_retention_days != self.settings.receive_retention_days {
                    self.receiver.cleanup_old_received(true);
                }

                logging::info(
                    "settings",
                    &format!(
                        "saved settings revision={} mode={} autoStart={}",
                        self.revision, self.settings.mode, self.settings.auto_start
                    ),
                );
                self.refresh_tray();
                self.emit_settings_and_state();
                if mode_changed {
                    self.show_mode_switch_hint();
                }
                SaveOutcome::ok(self.settings_view())
            }
            Err(e) => {
                logging::error("settings", &format!("save settings.json failed: {e}"));
                if auto_changed {
                    let rollback = if old.auto_start {
                        self.app.autolaunch().enable()
                    } else {
                        self.app.autolaunch().disable()
                    };
                    if let Err(re) = rollback {
                        logging::error("settings", &format!("autostart rollback failed: {re}"));
                    }
                    self.autostart_effective = self.query_autostart();
                }
                SaveOutcome::err(
                    self.settings_view(),
                    "save_failed",
                    format!("保存设置失败：{e}"),
                )
            }
        }
    }

    fn query_autostart(&self) -> bool {
        self.app
            .autolaunch()
            .is_enabled()
            .unwrap_or(self.autostart_effective)
    }

    // ------------------------------------------------------------------ UI state

    fn clear_send_ui(&mut self) {
        self.send_progress = None;
        self.emit("send-progress", SendProgressEvent::hidden());
        tray::set_tooltip(&self.app, &tray::idle_tooltip(&self.settings.mode));
    }

    fn clear_progress_ui(&mut self) {
        self.current_progress = None;
        self.progress_dismissed_id = None;
        windows::hide_progress(&self.app);
        self.emit("receive-progress", ReceiveProgressEvent::hidden());
    }

    fn dismiss_progress(&mut self) {
        if let Some(progress) = &self.current_progress {
            self.progress_dismissed_id = Some(progress.id.clone());
        }
        windows::hide_progress(&self.app);
        self.emit("receive-progress", ReceiveProgressEvent::hidden());
    }

    fn dismiss_toast(&mut self, token: u64) {
        let is_current = self.toast_payload.as_ref().map(|payload| payload.token) == Some(token);
        if is_current {
            self.toast_deadline = None;
            self.toast_payload = None;
            windows::hide_toast(&self.app);
        }
    }

    fn on_frontend_ready(&mut self, window: &str) {
        match window {
            "toast" => {
                let startup_hint = std::mem::take(&mut self.startup_hint_pending);
                let live = self
                    .toast_deadline
                    .map(|deadline| Instant::now() < deadline)
                    .unwrap_or(false);
                if live {
                    if let Some(payload) = self.toast_payload.clone() {
                        windows::show_toast(&self.app);
                        self.emit("toast", payload);
                    }
                } else if startup_hint {
                    // The toast webview is ready now; show the startup hint after listeners are
                    // attached so it cannot be lost during startup. A real live toast (for
                    // example from the first clipboard read) takes priority over the hint.
                    let text = startup_hint_text(&self.settings);
                    self.show_toast(ToastLevel::Info, text, MODE_HINT_MS);
                }
            }
            "progress" => {
                if let Some(progress) = self.current_progress.clone() {
                    let dismissed =
                        self.progress_dismissed_id.as_deref() == Some(progress.id.as_str());
                    if !dismissed {
                        windows::show_progress(&self.app);
                        self.emit("receive-progress", ReceiveProgressEvent::visible(&progress));
                    }
                }
            }
            "settings" => self.emit_settings_and_state(),
            _ => {}
        }
    }

    fn on_engine_event(&mut self, event: EngineEvent) {
        match event {
            EngineEvent::Toast {
                level,
                text,
                duration_ms,
            } => self.show_toast(level, text, duration_ms),
            EngineEvent::SendProgress(progress) => match progress {
                Some(progress) => {
                    self.send_progress = Some(progress.clone());
                    self.emit("send-progress", SendProgressEvent::visible(&progress));
                    self.refresh_tray();
                }
                None => {
                    self.send_progress = None;
                    self.emit("send-progress", SendProgressEvent::hidden());
                    self.refresh_tray();
                }
            },
            EngineEvent::ReceiveProgress(progress) => match progress {
                Some(progress) => {
                    let dismissed =
                        self.progress_dismissed_id.as_deref() == Some(progress.id.as_str());
                    self.current_progress = Some(progress.clone());
                    if !dismissed {
                        self.progress_dismissed_id = None;
                        windows::show_progress(&self.app);
                        self.emit("receive-progress", ReceiveProgressEvent::visible(&progress));
                    }
                }
                None => {
                    self.current_progress = None;
                    self.progress_dismissed_id = None;
                    windows::hide_progress(&self.app);
                    self.emit("receive-progress", ReceiveProgressEvent::hidden());
                }
            },
            EngineEvent::ReceiveCompleted(summary) => {
                logging::info(
                    "receive",
                    &format!(
                        "completed id={} kind={} saved={} restored={}",
                        summary.id, summary.kind, summary.saved, summary.restored
                    ),
                );
                self.emit("receive-completed", summary);
                self.refresh_tray();
                self.emit_state_changed();
            }
            EngineEvent::StateChanged => {
                self.refresh_tray();
                self.emit_state_changed();
            }
        }
    }

    fn show_toast(&mut self, level: ToastLevel, text: String, duration_ms: u32) {
        self.toast_token = self.toast_token.wrapping_add(1);
        let token = self.toast_token;
        let duration = if duration_ms == 0 {
            TOAST_DEFAULT_MS
        } else {
            duration_ms.clamp(500, TOAST_MAX_MS)
        };
        let payload = ToastEvent {
            token,
            kind: self.settings.mode.clone(),
            level,
            text: clip_text(&text, TOAST_TEXT_MAX_CHARS),
            duration_ms: duration,
        };
        self.toast_payload = Some(payload.clone());
        self.toast_deadline = Some(Instant::now() + Duration::from_millis(duration as u64));
        windows::show_toast(&self.app);
        self.emit("toast", payload);
        logging::info(
            "toast",
            &format!("toast shown token={token} level={level:?} duration_ms={duration}"),
        );
    }

    fn show_mode_switch_hint(&mut self) {
        let text = mode_switch_hint_text(&self.settings);
        self.show_toast(ToastLevel::Info, text, MODE_HINT_MS);
    }

    fn refresh_tray(&mut self) {
        let state = tray::TrayMenuState {
            mode: self.settings.mode.clone(),
            has_last_job: self.sender.has_last_job(),
            last_job_name: self.sender.last_job_name().map(|s| s.to_string()),
            has_latest_received: self.receiver.has_completed(),
            sending: self.sender.is_sending(),
        };
        tray::update_menu(&self.app, &state);
        let tooltip = match &self.send_progress {
            Some(progress) => tray::send_tooltip(progress),
            None => tray::idle_tooltip(&self.settings.mode),
        };
        tray::set_tooltip(&self.app, &tooltip);
    }

    fn emit<S: Serialize + Clone>(&self, event: &str, payload: S) {
        if let Err(e) = self.app.emit(event, payload) {
            logging::warn("ipc", &format!("emit {event} failed: {e}"));
        }
    }

    fn settings_view(&self) -> SettingsView {
        SettingsView::build(
            self.revision,
            &self.settings,
            self.autostart_effective,
            &self.notification_status,
        )
    }

    fn runtime_view(&self) -> RuntimeView {
        RuntimeView {
            mode: self.settings.mode.clone(),
            sending: self.sender.is_sending(),
            has_last_job: self.sender.has_last_job(),
            autostart_effective: self.autostart_effective,
            notification_status: self.notification_status.clone(),
            revision: self.revision,
        }
    }

    fn emit_state_changed(&self) {
        self.emit("state-changed", self.runtime_view());
    }

    fn emit_settings_and_state(&self) {
        self.emit("settings", self.settings_view());
        self.emit_state_changed();
    }

    fn shutdown(&mut self) {
        #[cfg(windows)]
        {
            self.windows_clipboard.shutdown();
        }
        // Engines are dropped when `self` goes out of scope; on macOS this drops the last
        // platform Arc. Logging flushes every line synchronously.
        logging::info("actor", "platform worker stopped; engines released");
    }
}

fn clip_text(text: &str, max_chars: usize) -> String {
    if text.chars().count() <= max_chars {
        return text.to_string();
    }
    let mut out: String = text.chars().take(max_chars.saturating_sub(1)).collect();
    out.push('…');
    out
}

/// Keyboard-paste wording for the current platform's toast hint.
fn paste_shortcut() -> &'static str {
    if cfg!(target_os = "macos") {
        "⌘V"
    } else {
        "Ctrl+V"
    }
}

/// How to find and open the resident entry from the startup hint.
fn tray_hint() -> &'static str {
    if cfg!(target_os = "macos") {
        "点菜单栏图标，在菜单中选择“设置…”"
    } else {
        "托盘图标藏在 ^ 里，双击可打开设置"
    }
}

/// Short sentence describing what the current mode does. When both automatic packing switches
/// are off, a sender must not claim that copying will automatically pack anything.
fn mode_capability_text(settings: &AppSettings) -> String {
    if settings.mode == clip_core::MODE_SENDER {
        match (settings.auto_pack_files, settings.auto_pack_images) {
            (true, true) => "复制文件/图片会自动打包成信封".to_string(),
            (true, false) => "复制文件/文件夹会自动打包成信封".to_string(),
            (false, true) => "复制图片/截图会自动打包成信封".to_string(),
            (false, false) => "自动打包已关闭，可在设置中开启".to_string(),
        }
    } else {
        format!("收到信封后写回剪贴板，{} 粘贴", paste_shortcut())
    }
}

/// Initial toast text after a user-initiated launch (never for `--startup`). The first segment
/// becomes the toast title; the rest is rendered as the body.
fn startup_hint_text(settings: &AppSettings) -> String {
    let mode_label = if settings.mode == clip_core::MODE_SENDER {
        "发送端（外网）"
    } else {
        "接收端（内网）"
    };
    format!(
        "剪贴桥已启动 · 正在后台运行｜{}：{}｜{}",
        mode_label,
        mode_capability_text(settings),
        tray_hint()
    )
}

/// Toast text after the user switches mode from the tray or settings window.
fn mode_switch_hint_text(settings: &AppSettings) -> String {
    let label = if settings.mode == clip_core::MODE_SENDER {
        "已切换到发送端（外网）"
    } else {
        "已切换到接收端（内网）"
    };
    format!("{}｜{}", label, mode_capability_text(settings))
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn clip_text_is_char_boundary_safe() {
        let s = clip_text(&"剪".repeat(20), 10);
        assert_eq!(s.chars().count(), 10);
        assert!(s.ends_with('…'));
        assert_eq!(clip_text("short", 10), "short");
    }

    #[test]
    fn startup_hint_matches_mode_and_enabled_pack_types() {
        let mut settings = AppSettings::default();
        let receiver = startup_hint_text(&settings);
        assert!(receiver.starts_with("剪贴桥已启动 · 正在后台运行｜"));
        assert!(receiver.contains("接收端（内网）"));
        assert!(receiver.contains(paste_shortcut()));
        assert!(receiver.contains(tray_hint()));

        settings.mode = clip_core::MODE_SENDER.to_string();
        assert!(startup_hint_text(&settings).contains("复制文件/图片会自动打包"));

        settings.auto_pack_images = false;
        let files_only = startup_hint_text(&settings);
        assert!(files_only.contains("复制文件/文件夹会自动打包"));
        assert!(!files_only.contains("图片"));

        settings.auto_pack_files = false;
        settings.auto_pack_images = true;
        let images_only = startup_hint_text(&settings);
        assert!(images_only.contains("复制图片/截图会自动打包"));
        assert!(!images_only.contains("文件"));

        settings.auto_pack_images = false;
        let disabled = startup_hint_text(&settings);
        assert!(disabled.contains("自动打包已关闭"));
        assert!(!disabled.contains("自动打包成信封"));
    }

    #[test]
    fn mode_switch_hint_names_the_new_mode_and_action() {
        let mut settings = AppSettings::default();
        let receiver = mode_switch_hint_text(&settings);
        assert!(receiver.starts_with("已切换到接收端（内网）｜"));
        assert!(receiver.contains(paste_shortcut()));

        settings.mode = clip_core::MODE_SENDER.to_string();
        let sender = mode_switch_hint_text(&settings);
        assert!(sender.starts_with("已切换到发送端（外网）｜"));
        assert!(sender.contains("复制文件/图片会自动打包"));
    }
}
