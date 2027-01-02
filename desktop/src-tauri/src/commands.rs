//! Tauri IPC commands. All actor round-trips run on `spawn_blocking`; the UI thread never blocks.

use std::sync::mpsc::{self, Sender};
use std::time::Duration;

use serde_json::Value;
use tauri::{AppHandle, Emitter, State};
use tauri_plugin_opener::OpenerExt;

use crate::actor::{ActorMsg, AppCtl, Reply};
use crate::ipc::{RuntimeView, SaveOutcome, SettingsView};

/// Actor round-trip budget. Saves may do autostart + fsync, so allow a few seconds.
const ACTOR_TIMEOUT: Duration = Duration::from_secs(10);

async fn request<T: Send + 'static>(
    tx: Sender<ActorMsg>,
    build: impl FnOnce(Reply<T>) -> ActorMsg + Send + 'static,
) -> Result<T, String> {
    let (reply_tx, reply_rx) = mpsc::channel::<Result<T, String>>();
    tx.send(build(reply_tx))
        .map_err(|_| "actor_unavailable".to_string())?;
    tauri::async_runtime::spawn_blocking(move || {
        reply_rx
            .recv_timeout(ACTOR_TIMEOUT)
            .map_err(|_| "actor_timeout".to_string())?
    })
    .await
    .map_err(|e| format!("actor_task_failed: {e}"))?
}

#[tauri::command]
pub async fn get_settings(ctl: State<'_, AppCtl>) -> Result<SettingsView, String> {
    let tx = ctl.tx.clone();
    request(tx, ActorMsg::GetSettings).await
}

/// JS: `invoke("save_settings", { settings, baseRevision })`.
/// `settings` is accepted as raw JSON and parsed by clip-core (per-field fallback + normalize).
#[tauri::command]
pub async fn save_settings(
    settings: Value,
    base_revision: u64,
    ctl: State<'_, AppCtl>,
) -> Result<SaveOutcome, String> {
    let tx = ctl.tx.clone();
    request(tx, move |reply| ActorMsg::SaveSettings {
        settings,
        base_revision,
        reply,
    })
    .await
}

#[tauri::command]
pub async fn get_state(ctl: State<'_, AppCtl>) -> Result<RuntimeView, String> {
    let tx = ctl.tx.clone();
    request(tx, ActorMsg::GetState).await
}

/// Open one of the fixed, whitelisted directories. `kind`: `"received" | "data" | "logs"`.
pub fn open_known_dir(app: &AppHandle, kind: &str) -> Result<(), String> {
    let path = match kind {
        "received" => clip_core::received_dir(),
        "data" => clip_core::data_dir(),
        "logs" => clip_core::log_path()
            .parent()
            .map(|p| p.to_path_buf())
            .unwrap_or_else(clip_core::logs_dir),
        _ => return Err("invalid_kind".to_string()),
    };
    // Make sure the directory exists before handing it to the OS.
    let _ = std::fs::create_dir_all(&path);
    app.opener()
        .open_path(path.to_string_lossy().into_owned(), None::<&str>)
        .map_err(|e| format!("open_failed: {e}"))
}

#[tauri::command]
pub async fn open_dir(app: AppHandle, kind: String) -> Result<(), String> {
    open_known_dir(&app, &kind)
}

#[tauri::command]
pub async fn open_notification_settings() -> Result<(), String> {
    #[cfg(target_os = "macos")]
    {
        std::process::Command::new("open")
            .arg("x-apple.systempreferences:com.apple.preference.notifications")
            .spawn()
            .map(|_| ())
            .map_err(|e| format!("open_failed: {e}"))
    }
    #[cfg(not(target_os = "macos"))]
    {
        Err("unsupported".to_string())
    }
}

#[tauri::command]
pub async fn dismiss_progress(ctl: State<'_, AppCtl>) -> Result<(), String> {
    let tx = ctl.tx.clone();
    request(tx, ActorMsg::DismissProgress).await
}

#[tauri::command]
pub async fn dismiss_toast(token: u64, ctl: State<'_, AppCtl>) -> Result<(), String> {
    let tx = ctl.tx.clone();
    request(tx, move |reply| ActorMsg::DismissToast { token, reply }).await
}

#[tauri::command]
pub async fn stop_sending(ctl: State<'_, AppCtl>) -> Result<bool, String> {
    let tx = ctl.tx.clone();
    request(tx, ActorMsg::StopSending).await
}

#[tauri::command]
pub async fn paste_received(id: String, ctl: State<'_, AppCtl>) -> Result<bool, String> {
    let tx = ctl.tx.clone();
    request(tx, move |reply| ActorMsg::PasteReceived { id, reply }).await
}

#[tauri::command]
pub async fn complete_first_run(mode: String, ctl: State<'_, AppCtl>) -> Result<(), String> {
    let tx = ctl.tx.clone();
    request(tx, move |reply| ActorMsg::CompleteFirstRun { mode, reply }).await
}

/// Open settings, optionally focusing a specific numeric control (e.g. maxAutoPackMegabytes).
#[tauri::command]
pub async fn open_settings(app: AppHandle, focus: Option<String>) -> Result<(), String> {
    crate::windows::show_settings(&app);
    let focus = focus.unwrap_or_default();
    app.emit("settings-focus", serde_json::json!({ "focus": focus }))
        .map_err(|e| format!("emit_failed: {e}"))
}

/// Open a received row's location. Only a validated ID below Received/ (or Received/ itself)
/// can ever be passed to the OS opener.
#[tauri::command]
pub async fn open_received(app: AppHandle, id: Option<String>) -> Result<(), String> {
    let root = clip_core::received_dir();
    let path = match id.filter(|v| clip_core::receiver::is_received_dir_name(v)) {
        Some(id) => {
            let candidate = root.join(id);
            if candidate.exists() {
                candidate
            } else {
                root
            }
        }
        None => root,
    };
    let _ = std::fs::create_dir_all(&path);
    app.opener()
        .open_path(path.to_string_lossy().into_owned(), None::<&str>)
        .map_err(|e| format!("open_failed: {e}"))
}

#[tauri::command]
pub async fn resize_toast(app: AppHandle, height: f64) -> Result<(), String> {
    crate::windows::resize_toast(&app, height);
    Ok(())
}

#[tauri::command]
pub async fn set_settings_title(app: AppHandle, first_run: bool) -> Result<(), String> {
    crate::windows::set_settings_title(&app, first_run);
    Ok(())
}
