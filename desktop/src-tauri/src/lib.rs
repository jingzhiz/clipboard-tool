//! ClipboardBridge（剪贴桥）Tauri 2 app shell.
//!
//! Responsibilities (see docs/tauri/TECH_PLAN.md §4/§5 and docs/tauri/APP_IPC.md):
//! - create the three hidden windows, the tray icon and its native menu;
//! - spawn the engine actor thread (clip-core engines + clipboard platform + settings store);
//! - bridge engine events to Tauri events / windows / tray tooltip;
//! - expose the IPC commands, single-instance, autostart and exit handling.

mod actor;
mod commands;
mod ipc;
mod logging;
mod tray;
mod windows;

use std::sync::atomic::Ordering;
use std::sync::mpsc;

use tauri::{Listener, Manager};

use actor::{ActorMsg, AppCtl};

fn autostart_plugin() -> tauri::plugin::TauriPlugin<tauri::Wry> {
    let builder = tauri_plugin_autostart::Builder::new()
        .app_name("ClipboardBridge")
        .args(["--startup"]);
    #[cfg(target_os = "macos")]
    let builder = builder.macos_launcher(tauri_plugin_autostart::MacosLauncher::LaunchAgent);
    builder.build()
}

pub fn run() {
    let app = tauri::Builder::default()
        // The single-instance plugin must be registered first.
        .plugin(tauri_plugin_single_instance::init(|app, argv, _cwd| {
            // `--startup` second instances stay silent; normal second launches bring the
            // settings window to the front.
            if argv.iter().any(|arg| arg == "--startup") {
                logging::info("single-instance", "second instance with --startup ignored");
                return;
            }
            logging::info("single-instance", "second instance: showing settings");
            windows::show_settings(app);
        }))
        .plugin(autostart_plugin())
        .plugin(tauri_plugin_opener::init())
        .setup(|app| {
            let handle = app.handle().clone();

            // Data dirs + logging first, so every later failure is on record.
            let ensure_result = clip_core::ensure_directories();
            logging::init(&clip_core::log_path());
            logging::info(
                "app",
                &format!(
                    "ClipboardBridge {} starting (platform={}, pid={})",
                    env!("CARGO_PKG_VERSION"),
                    ipc::platform_name(),
                    std::process::id()
                ),
            );
            if let Err(e) = ensure_result {
                logging::error("app", &format!("ensure_directories failed: {e}"));
            }

            // Load settings (creates/normalizes settings.json when missing or corrupt).
            let store = clip_core::SettingsStore::new(clip_core::settings_path());
            let first_install =
                store.load_report().status == clip_core::SettingsLoadStatus::Missing;
            let settings = store.load_or_init();
            logging::info(
                "app",
                &format!(
                    "settings loaded (mode={}, autoStart={})",
                    settings.mode, settings.auto_start
                ),
            );

            // Engine actor channel. Subscribe to the webviews' `frontend-ready` handshake
            // before creating any window: a hidden toast window can finish loading very
            // quickly, and its first emit must not race the listener registration (the
            // startup hint and the "latest live toast" replay both depend on it).
            let (tx, rx) = mpsc::channel::<ActorMsg>();
            // Commands may arrive as soon as the first webview starts loading. Register the
            // managed state before creating windows; pending requests simply queue on `tx`
            // until the actor thread starts a few lines below.
            app.manage(AppCtl::new(tx.clone()));
            {
                let tx = tx.clone();
                app.listen("frontend-ready", move |event| {
                    let payload = event.payload();
                    let window = serde_json::from_str::<serde_json::Value>(payload)
                        .ok()
                        .and_then(|value| {
                            value
                                .get("window")
                                .and_then(|w| w.as_str())
                                .map(str::to_string)
                        });
                    if let Some(window) = window {
                        let _ = tx.send(ActorMsg::FrontendReady(window));
                    }
                });
            }

            // All windows are created from Rust, hidden initially; no main window exists.
            windows::create_all(&handle).map_err(std::io::Error::other)?;

            // Engine actor (owns engines, settings and platform handles).
            let bundle =
                actor::create_platform(&handle, tx.clone()).map_err(std::io::Error::other)?;
            // A normal launch is user-initiated and gets a startup hint; logon autostart
            // (`--startup`) stays silent. The second-instance callback above handles re-launch.
            let manual_launch = !std::env::args_os().any(|arg| arg == "--startup");
            let first_run = first_install && manual_launch;
            let join = actor::spawn_actor(
                handle.clone(),
                tx.clone(),
                rx,
                store,
                settings,
                bundle,
                manual_launch && !first_run,
                first_run,
            );
            app.state::<AppCtl>().set_join(join);

            // Tray icon + native menu.
            tray::create(&handle, tx.clone()).map_err(std::io::Error::other)?;

            // Tray exists now: let the actor paint the real mode/tooltip/menu state.
            let _ = tx.send(ActorMsg::RefreshTray);
            logging::info("app", "setup complete");
            Ok(())
        })
        .on_window_event(|window, event| {
            if window.label() != windows::SETTINGS {
                return;
            }
            if let tauri::WindowEvent::CloseRequested { api, .. } = event {
                let quitting = window
                    .app_handle()
                    .state::<AppCtl>()
                    .quit
                    .load(Ordering::SeqCst);
                if !quitting {
                    // Close button only hides the settings window; the tray keeps running.
                    api.prevent_close();
                    let _ = window.hide();
                    logging::info("window", "settings close requested: hidden");
                }
            }
        })
        .invoke_handler(tauri::generate_handler![
            commands::get_settings,
            commands::save_settings,
            commands::get_state,
            commands::open_dir,
            commands::open_notification_settings,
            commands::dismiss_progress,
            commands::dismiss_toast,
            commands::stop_sending,
            commands::paste_received,
            commands::complete_first_run,
            commands::open_settings,
            commands::open_received,
            commands::resize_toast,
            commands::set_settings_title
        ])
        .build(tauri::generate_context!())
        .expect("error while building ClipboardBridge");

    app.run(|app_handle, event| match event {
        tauri::RunEvent::ExitRequested { code, api, .. } => {
            // Only the explicit tray "quit" (or system-requested exit) may end the process.
            let quitting = app_handle.state::<AppCtl>().quit.load(Ordering::SeqCst);
            if code.is_none() && !quitting {
                api.prevent_exit();
            }
        }
        tauri::RunEvent::Exit => {
            logging::info("app", "exit: stopping actor");
            app_handle.state::<AppCtl>().shutdown_and_join();
            logging::info("app", "exit complete");
        }
        _ => {}
    });
}
