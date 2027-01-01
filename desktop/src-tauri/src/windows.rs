//! Window creation, show/hide and overlay positioning (all windows are created from Rust).

use tauri::{
    AppHandle, Manager, PhysicalPosition, WebviewUrl, WebviewWindow, WebviewWindowBuilder,
};

pub const SETTINGS: &str = "settings";
pub const PROGRESS: &str = "progress";
pub const TOAST: &str = "toast";

pub const SETTINGS_WIDTH: f64 = 900.0;
pub const SETTINGS_HEIGHT: f64 = 640.0;
pub const SETTINGS_MIN_WIDTH: f64 = 880.0;
pub const SETTINGS_MIN_HEIGHT: f64 = 620.0;
pub const PROGRESS_WIDTH: f64 = 360.0;
pub const PROGRESS_HEIGHT: f64 = 180.0;
pub const TOAST_WIDTH: f64 = 412.0;
pub const TOAST_HEIGHT: f64 = 116.0;

/// Logical margin from the primary monitor's work-area edges.
const OVERLAY_MARGIN: f64 = 16.0;
/// Extra gap when the toast has to sit above a visible progress window.
const TOAST_STACK_GAP: f64 = 12.0;

const INIT_SETTINGS: &str = "window.__WIN__ = 'settings';";
const INIT_PROGRESS: &str = "window.__WIN__ = 'progress';";
const INIT_TOAST: &str = "window.__WIN__ = 'toast';";

fn app_url(win: &str) -> WebviewUrl {
    WebviewUrl::App(format!("index.html?win={win}").into())
}

/// Create the three webviews hidden. Must be called on the main thread (from `setup`).
pub fn create_all(app: &AppHandle) -> Result<(), String> {
    create_settings(app)?;
    create_progress(app)?;
    create_toast(app)?;
    Ok(())
}

fn create_settings(app: &AppHandle) -> Result<(), String> {
    WebviewWindowBuilder::new(app, SETTINGS, app_url(SETTINGS))
        .title("剪贴桥")
        .inner_size(SETTINGS_WIDTH, SETTINGS_HEIGHT)
        .min_inner_size(SETTINGS_MIN_WIDTH, SETTINGS_MIN_HEIGHT)
        .resizable(true)
        .center()
        .visible(false)
        .initialization_script(INIT_SETTINGS)
        .build()
        .map(|_| ())
        .map_err(|e| format!("create settings window: {e}"))
}

fn create_progress(app: &AppHandle) -> Result<(), String> {
    WebviewWindowBuilder::new(app, PROGRESS, app_url(PROGRESS))
        .title("剪贴桥 · 接收进度")
        .inner_size(PROGRESS_WIDTH, PROGRESS_HEIGHT)
        .decorations(false)
        .always_on_top(true)
        .skip_taskbar(true)
        .focused(false)
        .focusable(false)
        .transparent(true)
        .resizable(false)
        .maximizable(false)
        .minimizable(false)
        .closable(false)
        .shadow(false)
        .visible(false)
        .initialization_script(INIT_PROGRESS)
        .build()
        .map(|_| ())
        .map_err(|e| format!("create progress window: {e}"))
}

fn create_toast(app: &AppHandle) -> Result<(), String> {
    let win = WebviewWindowBuilder::new(app, TOAST, app_url(TOAST))
        .title("剪贴桥 · 通知")
        .inner_size(TOAST_WIDTH, TOAST_HEIGHT)
        .decorations(false)
        .always_on_top(true)
        .skip_taskbar(true)
        .focused(false)
        .focusable(false)
        .transparent(true)
        .resizable(false)
        .maximizable(false)
        .minimizable(false)
        .closable(false)
        .shadow(false)
        .visible(false)
        .initialization_script(INIT_TOAST)
        .build()
        .map_err(|e| format!("create toast window: {e}"))?;
    // Click-through: the toast must never steal clicks from whatever is underneath.
    if let Err(e) = win.set_ignore_cursor_events(true) {
        crate::logging::warn(
            "window",
            &format!("set_ignore_cursor_events(toast) failed: {e}"),
        );
    }
    Ok(())
}

#[derive(Clone, Copy, PartialEq, Eq)]
enum OverlaySlot {
    Progress,
    Toast,
}

/// Position an overlay in the bottom-right corner of the primary monitor's work area
/// (already excludes the taskbar / Dock / menu bar). All arithmetic is in physical pixels.
fn position_overlay(win: &WebviewWindow, slot: OverlaySlot, stack_above_progress: bool) {
    let scale = win.scale_factor().unwrap_or(1.0);
    let (logical_w, logical_h) = match slot {
        OverlaySlot::Progress => (PROGRESS_WIDTH, PROGRESS_HEIGHT),
        OverlaySlot::Toast => (TOAST_WIDTH, TOAST_HEIGHT),
    };
    let (w, h) = (
        (logical_w * scale).round() as i32,
        (logical_h * scale).round() as i32,
    );
    let monitor = win
        .primary_monitor()
        .ok()
        .flatten()
        .or_else(|| win.current_monitor().ok().flatten());
    let Some(monitor) = monitor else {
        crate::logging::warn("window", "position overlay: no monitor available");
        return;
    };
    let work = monitor.work_area();
    let margin = (OVERLAY_MARGIN * scale).round() as i32;
    let lift = if stack_above_progress {
        ((PROGRESS_HEIGHT + TOAST_STACK_GAP) * scale).round() as i32
    } else {
        0
    };
    let min_x = work.position.x;
    let min_y = work.position.y;
    let max_x = work.position.x + work.size.width as i32;
    let max_y = work.position.y + work.size.height as i32;
    let x = (max_x - w - margin).max(min_x);
    let y = (max_y - h - margin - lift).max(min_y);
    if let Err(e) = win.set_position(PhysicalPosition::new(x, y)) {
        crate::logging::warn("window", &format!("set_position overlay failed: {e}"));
    }
}

/// Show the settings window and bring it to the foreground (restores if minimized).
pub fn show_settings(app: &AppHandle) {
    let Some(win) = app.get_webview_window(SETTINGS) else {
        crate::logging::warn("window", "settings window not found");
        return;
    };
    if win.is_minimized().unwrap_or(false) {
        let _ = win.unminimize();
    }
    if let Err(e) = win.show() {
        crate::logging::warn("window", &format!("show settings failed: {e}"));
        return;
    }
    if let Err(e) = win.set_focus() {
        crate::logging::warn("window", &format!("focus settings failed: {e}"));
    }
}

/// Hide the settings window (close button semantics: hide, never destroy).
#[allow(dead_code)]
pub fn hide_settings(app: &AppHandle) {
    if let Some(win) = app.get_webview_window(SETTINGS) {
        let _ = win.hide();
    }
}

pub fn show_progress(app: &AppHandle) {
    let Some(win) = app.get_webview_window(PROGRESS) else {
        return;
    };
    position_overlay(&win, OverlaySlot::Progress, false);
    if let Err(e) = win.show() {
        crate::logging::warn("window", &format!("show progress failed: {e}"));
    }
}

pub fn hide_progress(app: &AppHandle) {
    if let Some(win) = app.get_webview_window(PROGRESS) {
        let _ = win.hide();
    }
}

pub fn progress_visible(app: &AppHandle) -> bool {
    app.get_webview_window(PROGRESS)
        .and_then(|w| w.is_visible().ok())
        .unwrap_or(false)
}

pub fn show_toast(app: &AppHandle) {
    let Some(win) = app.get_webview_window(TOAST) else {
        return;
    };
    // Keep the toast above a visible progress window so the two never overlap.
    position_overlay(&win, OverlaySlot::Toast, progress_visible(app));
    if let Err(e) = win.show() {
        crate::logging::warn("window", &format!("show toast failed: {e}"));
    }
}

pub fn hide_toast(app: &AppHandle) {
    if let Some(win) = app.get_webview_window(TOAST) {
        let _ = win.hide();
    }
}
