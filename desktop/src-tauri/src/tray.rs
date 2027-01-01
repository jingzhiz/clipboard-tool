//! System tray icon + native menu.

use std::sync::mpsc::Sender;

use clip_core::SendProgress;
use tauri::menu::{IsMenuItem, Menu, MenuItem, PredefinedMenuItem};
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

const ID_PASTE_LATEST: &str = "paste_latest";
const ID_RESEND: &str = "resend_last";
const ID_OPEN_RECEIVED: &str = "open_received";
const ID_SETTINGS: &str = "settings";
const ID_QUIT: &str = "quit";

const TRAY_SENDER_RGBA: &[u8] = include_bytes!("../icons/tray-sender.rgba");
const TRAY_RECEIVER_RGBA: &[u8] = include_bytes!("../icons/tray-receiver.rgba");
const TRAY_ICON_SIZE: u32 = 32;

fn mode_icon(mode: &str) -> tauri::image::Image<'static> {
    let rgba = if mode == "sender" {
        TRAY_SENDER_RGBA
    } else {
        TRAY_RECEIVER_RGBA
    };
    tauri::image::Image::new(rgba, TRAY_ICON_SIZE, TRAY_ICON_SIZE)
}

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
        "ClipboardBridge · 发送端".to_string()
    } else {
        "ClipboardBridge · 接收端".to_string()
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
    let open_received =
        MenuItem::with_id(app, ID_OPEN_RECEIVED, "打开接收目录", true, None::<&str>)
            .map_err(|e| e.to_string())?;
    let settings = MenuItem::with_id(app, ID_SETTINGS, "设置…", true, None::<&str>)
        .map_err(|e| e.to_string())?;
    let sep2 = PredefinedMenuItem::separator(app).map_err(|e| e.to_string())?;
    let quit = MenuItem::with_id(app, ID_QUIT, "退出剪贴桥", true, None::<&str>)
        .map_err(|e| e.to_string())?;

    if sender_checked {
        let resend_text = match state.last_job_name.as_deref() {
            Some(name) if !name.is_empty() => {
                format!("重发「{}」", ellipsize(name, MAX_MENU_NAME_CHARS))
            }
            _ => "重发上一个文件".to_string(),
        };
        let resend = MenuItem::with_id(
            app,
            ID_RESEND,
            resend_text,
            state.has_last_job && !state.sending,
            None::<&str>,
        )
        .map_err(|e| e.to_string())?;
        // V3: never show disabled/unrelated actions. Resend only exists when there is a job.
        let mut items: Vec<&dyn IsMenuItem<tauri::Wry>> =
            vec![&open_received, &settings, &sep2, &quit];
        if state.has_last_job && !state.sending {
            items.insert(0, &resend);
        }
        Menu::with_items(app, &items).map_err(|e| e.to_string())
    } else {
        let paste = MenuItem::with_id(app, ID_PASTE_LATEST, "粘贴最近接收", true, None::<&str>)
            .map_err(|e| e.to_string())?;
        let mut items: Vec<&dyn IsMenuItem<tauri::Wry>> =
            vec![&open_received, &settings, &sep2, &quit];
        if state.has_latest_received {
            items.insert(0, &paste);
        }
        Menu::with_items(app, &items).map_err(|e| e.to_string())
    }
}

/// Create the tray icon (id `"main"`). The menu is refreshed by the actor as soon as it starts.
pub fn create(app: &AppHandle, tx: Sender<ActorMsg>) -> Result<(), String> {
    let state = TrayMenuState {
        mode: "receiver".to_string(),
        ..Default::default()
    };
    let menu = build_menu(app, &state)?;
    let menu_tx = tx.clone();
    let builder = TrayIconBuilder::with_id(TRAY_ID);
    // All platforms use the logo plus its colored mode dot: orange = sender, blue = receiver.
    let builder = builder.icon(mode_icon("receiver"));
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

/// Replace the native tray menu and the mode-colored icon.
pub fn update_menu(app: &AppHandle, state: &TrayMenuState) {
    match build_menu(app, state) {
        Ok(menu) => {
            if let Some(tray) = app.tray_by_id(TRAY_ID) {
                if let Err(e) = tray.set_menu(Some(menu)) {
                    logging::warn("tray", &format!("set_menu failed: {e}"));
                }
                if let Err(e) = tray.set_icon(Some(mode_icon(&state.mode))) {
                    logging::warn("tray", &format!("set_icon failed: {e}"));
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

    #[test]
    fn mode_icons_are_distinct_32px_rgba_images() {
        let sender = mode_icon("sender");
        let receiver = mode_icon("receiver");
        assert_eq!(sender.width(), 32);
        assert_eq!(sender.height(), 32);
        assert_eq!(sender.rgba().len(), 32 * 32 * 4);
        assert_ne!(sender.rgba(), receiver.rgba());
        assert_eq!(receiver.rgba(), mode_icon("").rgba());
    }
}
