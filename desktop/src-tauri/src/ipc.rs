//! Serializable payloads shared by IPC commands and Tauri events (all camelCase on the wire).

use clip_core::model::{ToastAction, ToastLevel};
use clip_core::{AppSettings, ReceiveProgress, RecentEntry, SendProgress};
use serde::Serialize;

/// `SettingsView` returned by `get_settings` and inside `SaveOutcome.view`.
#[derive(Clone, Debug, Serialize)]
#[serde(rename_all = "camelCase")]
pub struct SettingsView {
    pub revision: u64,
    pub settings: AppSettings,
    pub received_dir: String,
    pub data_dir: String,
    pub log_path: String,
    pub platform: String,
    pub autostart_effective: bool,
    pub notification_status: String,
    pub first_run: bool,
}

impl SettingsView {
    pub fn build(
        revision: u64,
        settings: &AppSettings,
        autostart_effective: bool,
        notification_status: &str,
        first_run: bool,
    ) -> Self {
        Self {
            revision,
            settings: settings.clone(),
            received_dir: clip_core::received_dir().to_string_lossy().into_owned(),
            data_dir: clip_core::data_dir().to_string_lossy().into_owned(),
            log_path: clip_core::log_path().to_string_lossy().into_owned(),
            platform: platform_name().to_string(),
            autostart_effective,
            notification_status: notification_status.to_string(),
            first_run,
        }
    }
}

/// Compile-time platform identifier used by the frontend (`"windows"` / `"macos"`).
pub fn platform_name() -> &'static str {
    if cfg!(target_os = "macos") {
        "macos"
    } else {
        "windows"
    }
}

/// `RuntimeView` returned by `get_state` and emitted via `state-changed`.
#[derive(Clone, Debug, Serialize)]
#[serde(rename_all = "camelCase")]
pub struct RuntimeView {
    pub mode: String,
    pub sending: bool,
    pub has_last_job: bool,
    pub autostart_effective: bool,
    pub notification_status: String,
    pub revision: u64,
    pub preparing: bool,
    pub recent: Vec<RecentEntry>,
}

#[derive(Clone, Debug, Serialize)]
pub struct ApiError {
    pub code: String,
    pub message: String,
}

#[derive(Clone, Debug, Serialize)]
#[serde(rename_all = "camelCase")]
pub struct SaveOutcome {
    pub ok: bool,
    pub view: SettingsView,
    #[serde(skip_serializing_if = "Option::is_none")]
    pub error: Option<ApiError>,
}

impl SaveOutcome {
    pub fn ok(view: SettingsView) -> Self {
        Self {
            ok: true,
            view,
            error: None,
        }
    }

    pub fn err(view: SettingsView, code: &str, message: impl Into<String>) -> Self {
        Self {
            ok: false,
            view,
            error: Some(ApiError {
                code: code.to_string(),
                message: message.into(),
            }),
        }
    }
}

/// `toast` event payload (UX V3 structured toast; no end-name/branding meta).
#[derive(Clone, Debug, Serialize)]
#[serde(rename_all = "camelCase")]
pub struct ToastEvent {
    pub token: u64,
    /// `"sender"` (orange) | `"receiver"` (blue).
    pub kind: String,
    pub level: ToastLevel,
    /// info | loading | prepared | progress | stopped | warning | success
    pub variant: String,
    pub title: String,
    pub body: String,
    pub note: String,
    pub index: Option<u32>,
    pub total: Option<u32>,
    pub action: Option<ToastAction>,
    pub duration_ms: u32,
    pub update: bool,
}

/// `send-progress` event payload: `{visible:false}` or `{visible:true,name,index,total}`.
#[derive(Clone, Debug, Serialize)]
#[serde(rename_all = "camelCase")]
pub struct SendProgressEvent {
    pub visible: bool,
    #[serde(skip_serializing_if = "Option::is_none")]
    pub name: Option<String>,
    #[serde(skip_serializing_if = "Option::is_none")]
    pub index: Option<u32>,
    #[serde(skip_serializing_if = "Option::is_none")]
    pub total: Option<u32>,
}

impl SendProgressEvent {
    pub fn hidden() -> Self {
        Self {
            visible: false,
            name: None,
            index: None,
            total: None,
        }
    }

    pub fn visible(p: &SendProgress) -> Self {
        Self {
            visible: true,
            name: Some(p.name.clone()),
            index: Some(p.index),
            total: Some(p.total),
        }
    }
}

/// `receive-progress` event payload:
/// `{visible:false}` or `{visible:true,id,name,received,total,missing,stalled}`.
#[derive(Clone, Debug, Serialize)]
#[serde(rename_all = "camelCase")]
pub struct ReceiveProgressEvent {
    pub visible: bool,
    #[serde(skip_serializing_if = "Option::is_none")]
    pub id: Option<String>,
    #[serde(skip_serializing_if = "Option::is_none")]
    pub name: Option<String>,
    #[serde(skip_serializing_if = "Option::is_none")]
    pub received: Option<u32>,
    #[serde(skip_serializing_if = "Option::is_none")]
    pub total: Option<u32>,
    #[serde(skip_serializing_if = "Option::is_none")]
    pub missing: Option<Vec<u32>>,
    #[serde(skip_serializing_if = "Option::is_none")]
    pub stalled: Option<bool>,
}

impl ReceiveProgressEvent {
    pub fn hidden() -> Self {
        Self {
            visible: false,
            id: None,
            name: None,
            received: None,
            total: None,
            missing: None,
            stalled: None,
        }
    }

    pub fn visible(p: &ReceiveProgress) -> Self {
        Self {
            visible: true,
            id: Some(p.id.clone()),
            name: Some(p.name.clone()),
            received: Some(p.received),
            total: Some(p.total),
            missing: Some(p.missing.clone()),
            stalled: Some(p.stalled),
        }
    }
}
