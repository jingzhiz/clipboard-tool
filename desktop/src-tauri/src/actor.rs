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
    SharedSettings, SystemClock, ToastLevel, ToastSpec,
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
const TOAST_MAX_MS: u32 = 60_000;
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
    PasteLatest,
    PasteReceived {
        id: String,
        reply: Reply<bool>,
    },
    StopSending(Reply<bool>),
    CompleteFirstRun {
        mode: String,
        reply: Reply<()>,
    },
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
    first_run: bool,
) -> JoinHandle<()> {
    thread::Builder::new()
        .name("clip-actor".to_string())
        .spawn(move || {
            match Actor::new(
                app,
                tx,
                store,
                settings,
                bundle,
                show_startup_hint,
                first_run,
            ) {
                Ok(actor) => actor.run(rx),
                Err(e) => logging::error("actor", &format!("actor init failed: {e}")),
            }
        })
        .expect("failed to spawn clip-actor thread")
}

struct Actor {
    app: AppHandle,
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
    first_run: bool,
}

impl Actor {
    fn new(
        app: AppHandle,
        tx: Sender<ActorMsg>,
        store: SettingsStore,
        settings: AppSettings,
        bundle: PlatformBundle,
        show_startup_hint: bool,
        first_run: bool,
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
            first_run,
        };
        actor.refresh_tray();
        actor.emit_settings_and_state();
        if actor.first_run {
            windows::show_settings(&actor.app);
            windows::set_settings_title(&actor.app, true);
        }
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
        self.collect_deferred_render();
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
            ActorMsg::PasteLatest => {
                let ok = self.receiver.paste_latest();
                logging::info("actor", &format!("paste latest requested: ok={ok}"));
                self.refresh_tray();
            }
            ActorMsg::PasteReceived { id, reply } => {
                let ok = self.receiver.paste_received(&id);
                logging::info("actor", &format!("paste received id={id}: ok={ok}"));
                self.refresh_tray();
                let _ = reply.send(Ok(ok));
            }
            ActorMsg::StopSending(reply) => {
                let stopped = self.sender.stop_sending();
                logging::info(
                    "actor",
                    &format!("stop sending requested: stopped={stopped}"),
                );
                self.refresh_tray();
                let _ = reply.send(Ok(stopped));
            }
            ActorMsg::CompleteFirstRun { mode, reply } => {
                let _ = reply.send(self.complete_first_run(mode));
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

    /// A deferred envelope was read by a clipboard consumer; adopt the materialization as
    /// our own write so the sender can restore the native formats after the short grace.
    fn collect_deferred_render(&mut self) {
        if let Some(seq) = self.platform.take_deferred_render_seq() {
            logging::debug(
                "actor",
                &format!("deferred envelope read; materialized seq={seq}"),
            );
            self.sender.on_deferred_render(seq);
        }
    }

    fn on_platform_change(&mut self, fallback_seq: clip_core::Seq) {
        self.collect_deferred_render();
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
        if self.sender.notify_external_change() {
            self.dismiss_sender_work_toast();
        }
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
        // Reading may itself have materialized our deferred envelope (same thread callback).
        self.collect_deferred_render();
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
        if self.sender.notify_external_change() {
            self.dismiss_sender_work_toast();
        }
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
                    self.dismiss_sender_work_toast();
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

    fn complete_first_run(&mut self, mode: String) -> Result<(), String> {
        if mode != clip_core::MODE_SENDER && mode != clip_core::MODE_RECEIVER {
            return Err("invalid_mode".into());
        }
        let mut next = self.settings.clone();
        next.mode = mode.clone();
        let revision = self.revision;
        let outcome = self.apply_settings(next, revision);
        if !outcome.ok {
            return Err(outcome
                .error
                .map(|e| e.message)
                .unwrap_or_else(|| "保存失败".into()));
        }
        if self.first_run {
            self.first_run = false;
            self.emit_settings_and_state();
        }
        windows::set_settings_title(&self.app, false);
        logging::info("onboarding", &format!("completed with mode={mode}"));
        Ok(())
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

    /// The engine dropped an in-flight preparation/progress without a replacement toast.
    /// Dismiss the stale loading/progress surface, while leaving any result toast untouched.
    fn dismiss_sender_work_toast(&mut self) {
        let token = self
            .toast_payload
            .as_ref()
            .filter(|p| p.kind == "sender" && (p.variant == "loading" || p.variant == "progress"))
            .map(|p| p.token);
        if let Some(token) = token {
            self.dismiss_toast(token);
        }
    }

    fn on_frontend_ready(&mut self, window: &str) {
        match window {
            "toast" => {
                let startup_hint = std::mem::take(&mut self.startup_hint_pending);
                let live = self.toast_payload.is_some()
                    && self
                        .toast_deadline
                        .map(|deadline| Instant::now() < deadline)
                        .unwrap_or(true);
                if live {
                    if let Some(payload) = self.toast_payload.clone() {
                        windows::show_toast(&self.app);
                        self.emit("toast", payload);
                    }
                } else if startup_hint {
                    // The toast webview is ready now; show the startup hint after listeners are
                    // attached so it cannot be lost during startup. A real live toast (for
                    // example from the first clipboard read) takes priority over the hint.
                    let spec = startup_hint_spec(&self.settings);
                    self.show_toast(spec);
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
            EngineEvent::Toast(spec) => self.show_toast(spec),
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

    fn show_toast(&mut self, spec: ToastSpec) {
        let reuse = spec.update
            && self
                .toast_payload
                .as_ref()
                .map(|p| p.kind == spec.kind)
                .unwrap_or(false);
        let token = if reuse {
            self.toast_payload.as_ref().map(|p| p.token).unwrap_or(0)
        } else {
            self.toast_token = self.toast_token.wrapping_add(1);
            self.toast_token
        };
        let duration = if spec.duration_ms == 0 {
            0
        } else {
            spec.duration_ms.clamp(500, TOAST_MAX_MS)
        };
        let clip = |s: String, max: usize| clip_text(&s, max);
        let variant_label = spec.variant.clone();
        let payload = ToastEvent {
            token,
            kind: if spec.kind.is_empty() {
                self.settings.mode.clone()
            } else {
                spec.kind
            },
            level: spec.level,
            variant: spec.variant,
            title: clip(spec.title, 120),
            body: clip(spec.body, 320),
            note: clip(spec.note, 240),
            index: spec.index,
            total: spec.total,
            action: spec.action,
            duration_ms: duration,
            update: reuse,
        };
        self.toast_payload = Some(payload.clone());
        self.toast_deadline = if duration == 0 {
            None
        } else {
            Some(Instant::now() + Duration::from_millis(duration as u64))
        };
        windows::show_toast(&self.app);
        self.emit("toast", payload);
        logging::info(
            "toast",
            &format!("toast shown token={token} variant={variant_label} duration_ms={duration} update={reuse}"),
        );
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
            self.first_run,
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
            preparing: self.sender.is_preparing(),
            recent: self.receiver.recent_entries(),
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

/// Initial toast after a user-initiated launch (never for `--startup`).
/// UX V3: title + short body only — no branding, end names, or inner/outer-net meta.
fn startup_hint_spec(settings: &AppSettings) -> ToastSpec {
    let sender = settings.mode == clip_core::MODE_SENDER;
    ToastSpec {
        kind: if sender { "sender" } else { "receiver" }.into(),
        level: ToastLevel::Info,
        variant: "info".into(),
        title: "已准备好在后台运行".into(),
        body: if sender {
            "复制文件或图片后照常粘贴，后台会准备跨网内容。"
        } else {
            "收到内容并拼回后，会自动放进剪贴板。"
        }
        .into(),
        note: String::new(),
        index: None,
        total: None,
        action: None,
        duration_ms: MODE_HINT_MS,
        update: false,
    }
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
    fn startup_hint_is_mode_coloured_without_legacy_meta() {
        let mut settings = AppSettings::default();
        let receiver = startup_hint_spec(&settings);
        assert_eq!(receiver.kind, "receiver");
        assert_eq!(receiver.title, "已准备好在后台运行");
        assert!(!receiver.body.contains("剪贴桥"));
        assert!(!receiver.body.contains("内网"));

        settings.mode = clip_core::MODE_SENDER.to_string();
        let sender = startup_hint_spec(&settings);
        assert_eq!(sender.kind, "sender");
        assert!(sender.body.contains("后台会准备跨网内容"));
    }
}
