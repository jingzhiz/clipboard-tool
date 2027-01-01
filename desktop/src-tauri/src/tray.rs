//! System tray icon + native menu.

use std::sync::mpsc::Sender;

use clip_core::SendProgress;
use tauri::menu::{CheckMenuItem, Menu, MenuItem, PredefinedMenuItem};
use tauri::tray::TrayIconBuilder;
use tauri::{AppHandle, Manager};

use crate::actor::ActorMsg;
use crate::logging;
use crate::windows;

pub const TRAY_ID: &str = "main";
/// Windows NOTIFYICON tooltip limit is 127 characters (excluding NUL).
const MAX_TOOLTIP_CHARS: usize = 127;
const MAX_NAME_CHARS: usize = 80;
const MAX_MENU_NAME_CHARS: usize = 24;

const ID_SENDER: &str = "mode_sender";
const ID_RECEIVER: &str = "mode_receiver";
const ID_PASTE_LATEST: &str = "paste_latest";
const ID_RESEND: &str = "resend_last";
const ID_OPEN_RECEIVED: &str = "open_received";
const ID_SETTINGS: &str = "settings";
const ID_QUIT: &str = "quit";

#[derive(Clone, Debug, Default)]
pub struct TrayMenuState {
    pub mode: String,
    pub has_last_job: bool,
    pub last_job_name: Option<String>,
    pub has_latest_received: bool,
    pub sending: bool,
}

pub fn ellipsize(text: &str, max_chars: usize) -> String {
    if text.chars().count() <= max_chars {
        return text.to_string();
    }
    let take = max_chars.saturating_sub(1);
    let mut out: String = text.chars().take(take).collect();
    out.push('…');
    out
}

pub fn idle_tooltip(mode: &str) -> String {
    if mode == "sender" {
        "剪贴桥 · 发送端（外网）".to_string()
    } else {
        "剪贴桥 · 接收端（内网）".to_string()
    }
}

pub fn send_tooltip(p: &SendProgress) -> String {
    let name = ellipsize(&p.name, MAX_NAME_CHARS);
    ellipsize(
        &format!("发送「{}」{}/{}", name, p.index, p.total),
        MAX_TOOLTIP_CHARS,
    )
}

fn build_menu(app: &AppHandle, state: &TrayMenuState) -> Result<Menu<tauri::Wry>, String> {
    let sender_checked = state.mode == "sender";
    let receiver_checked = state.mode == "receiver";
    let sender = CheckMenuItem::with_id(
        app,
        ID_SENDER,
        "发送端（外网）",
        true,
        sender_checked,
        None::<&str>,
    )
    .map_err(|e| e.to_string())?;
    let receiver = CheckMenuItem::with_id(
        app,
        ID_RECEIVER,
        "接收端（内网）",
        true,
        receiver_checked,
        None::<&str>,
    )
    .map_err(|e| e.to_string())?;
    let sep1 = PredefinedMenuItem::separator(app).map_err(|e| e.to_string())?;

    let paste_enabled = receiver_checked && state.has_latest_received;
    let paste_latest = MenuItem::with_id(
        app,
        ID_PASTE_LATEST,
        "粘贴最近接收",
        paste_enabled,
        None::<&str>,
    )
    .map_err(|e| e.to_string())?;

    let resend_enabled = sender_checked && state.has_last_job && !state.sending;
    let resend_text = match state.last_job_name.as_deref() {
        Some(name) if !name.is_empty() => {
            format!("重发上一个文件（{}）", ellipsize(name, MAX_MENU_NAME_CHARS))
        }
        _ => "重发上一个文件".to_string(),
    };
    let resend = MenuItem::with_id(app, ID_RESEND, resend_text, resend_enabled, None::<&str>)
        .map_err(|e| e.to_string())?;

    let open_received =
        MenuItem::with_id(app, ID_OPEN_RECEIVED, "打开接收目录", true, None::<&str>)
            .map_err(|e| e.to_string())?;
    let settings = MenuItem::with_id(app, ID_SETTINGS, "设置…", true, None::<&str>)
        .map_err(|e| e.to_string())?;
    let sep2 = PredefinedMenuItem::separator(app).map_err(|e| e.to_string())?;
    let quit = MenuItem::with_id(app, ID_QUIT, "关闭剪贴桥（退出）", true, None::<&str>)
        .map_err(|e| e.to_string())?;

    Menu::with_items(
        app,
        &[
            &sender,
            &receiver,
            &sep1,
            &paste_latest,
            &resend,
            &open_received,
            &settings,
            &sep2,
            &quit,
        ],
    )
    .map_err(|e| e.to_string())
}

/// Create the tray icon (id `"main"`). The menu is refreshed by the actor as soon as it starts.
pub fn create(app: &AppHandle, tx: Sender<ActorMsg>) -> Result<(), String> {
    let state = TrayMenuState {
        mode: "receiver".to_string(),
        ..Default::default()
    };
    let menu = build_menu(app, &state)?;
    let icon = app
        .default_window_icon()
        .cloned()
        .ok_or_else(|| "default window icon missing".to_string())?;
    let menu_tx = tx.clone();
    let builder = TrayIconBuilder::with_id(TRAY_ID);
    // macOS draws the tray icon as a template image; Windows uses the colored icon.
    #[cfg(target_os = "macos")]
    let builder = builder.icon_templated(icon);
    #[cfg(not(target_os = "macos"))]
    let builder = builder.icon(icon);
    let builder = builder
        .menu(&menu)
        .tooltip(idle_tooltip("receiver"))
        .show_menu_on_left_click(cfg!(target_os = "macos"))
        .on_menu_event(move |app, event| {
            handle_menu_event(app, event.id().as_ref(), &menu_tx);
        })
        .on_tray_icon_event(|tray, event| {
            #[cfg(windows)]
            {
                // Windows: only left double-click opens settings; a single left click does nothing.
                if let tauri::tray::TrayIconEvent::DoubleClick {
                    button: tauri::tray::MouseButton::Left,
                    ..
                } = event
                {
                    windows::show_settings(tray.app_handle());
                }
            }
            #[cfg(not(windows))]
            {
                let _ = (tray, event);
            }
        });
    builder
        .build(app)
        .map(|_| ())
        .map_err(|e| format!("create tray icon: {e}"))
}

/// Replace the native tray menu (checked states + enabled/disabled items).
pub fn update_menu(app: &AppHandle, state: &TrayMenuState) {
    match build_menu(app, state) {
        Ok(menu) => {
            if let Some(tray) = app.tray_by_id(TRAY_ID) {
                if let Err(e) = tray.set_menu(Some(menu)) {
                    logging::warn("tray", &format!("set_menu failed: {e}"));
                }
            }
        }
        Err(e) => logging::warn("tray", &format!("build tray menu failed: {e}")),
    }
}

/// Set the tray tooltip, truncated to the Windows limit (127 chars).
pub fn set_tooltip(app: &AppHandle, text: &str) {
    if let Some(tray) = app.tray_by_id(TRAY_ID) {
        let tip = ellipsize(text, MAX_TOOLTIP_CHARS);
        if let Err(e) = tray.set_tooltip(Some(tip.as_str())) {
            logging::warn("tray", &format!("set_tooltip failed: {e}"));
        }
    }
}

fn handle_menu_event(app: &AppHandle, id: &str, tx: &Sender<ActorMsg>) {
    match id {
        ID_SENDER => {
            let _ = tx.send(ActorMsg::SetMode("sender".to_string()));
        }
        ID_RECEIVER => {
            let _ = tx.send(ActorMsg::SetMode("receiver".to_string()));
        }
        ID_PASTE_LATEST => {
            let _ = tx.send(ActorMsg::PasteLatest);
        }
        ID_RESEND => {
            let _ = tx.send(ActorMsg::ResendLast);
        }
        ID_OPEN_RECEIVED => {
            if let Err(e) = crate::commands::open_known_dir(app, "received") {
                logging::warn("tray", &format!("open received dir failed: {e}"));
            }
        }
        ID_SETTINGS => {
            windows::show_settings(app);
        }
        ID_QUIT => {
            logging::info("app", "quit requested from tray menu");
            app.state::<crate::actor::AppCtl>().request_quit(app);
        }
        _ => {}
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn tooltip_is_limited_to_127_chars() {
        let p = SendProgress {
            name: "很长的名字".repeat(60),
            index: 3,
            total: 10,
        };
        let tip = send_tooltip(&p);
        assert!(tip.chars().count() <= 127, "len={}", tip.chars().count());
        assert!(tip.starts_with("发送「"));
        assert!(tip.ends_with("3/10"), "tip={tip}");
    }

    #[test]
    fn ellipsize_bounds() {
        assert_eq!(ellipsize("abc", 5), "abc");
        let s = ellipsize("abcdefgh", 5);
        assert_eq!(s.chars().count(), 5);
        assert!(s.ends_with('…'));
    }
}
