/**
 * IPC boundary. Inside Tauri this is a thin typed wrapper around
 * `@tauri-apps/api` invoke/listen; outside Tauri (browser preview) it falls back
 * to the in-memory mock backend.
 *
 * Contract: docs/tauri/APP_IPC.md — commands get_settings, save_settings,
 * get_state, open_dir, open_notification_settings, dismiss_progress,
 * dismiss_toast; events settings, state-changed, send-progress,
 * receive-progress, receive-completed, toast (+ frontend-ready emitted by us).
 */
import { invoke } from "@tauri-apps/api/core";
import { emit, listen } from "@tauri-apps/api/event";
import { createMockBackend } from "./mock";
import type {
  OpenDirKind,
  ReceiveCompletedEvent,
  ReceiveProgressEvent,
  RuntimeView,
  SaveOutcome,
  SendProgressEvent,
  Settings,
  SettingsView,
  ToastEvent,
  WindowKind,
} from "./types";

export interface Backend {
  readonly kind: "tauri" | "mock";
  getSettings(): Promise<SettingsView>;
  saveSettings(settings: Settings, baseRevision: number): Promise<SaveOutcome>;
  getState(): Promise<RuntimeView>;
  openDir(kind: OpenDirKind): Promise<void>;
  openNotificationSettings(): Promise<void>;
  dismissProgress(): Promise<void>;
  dismissToast(token: number): Promise<void>;
  onSettings(cb: (v: SettingsView) => void): Promise<() => void>;
  onState(cb: (v: RuntimeView) => void): Promise<() => void>;
  onSendProgress(cb: (p: SendProgressEvent) => void): Promise<() => void>;
  onReceiveProgress(cb: (p: ReceiveProgressEvent) => void): Promise<() => void>;
  onToast(cb: (t: ToastEvent) => void): Promise<() => void>;
  /** Tells the Rust shell the listeners are attached (it republishes the latest toast/progress). */
  emitReady(kind: WindowKind): void;
}

export const isTauri: boolean =
  typeof window !== "undefined" && typeof window.__TAURI_INTERNALS__ !== "undefined" && window.__TAURI_INTERNALS__ !== null;

/** Some commands are documented to return `null` OR an error string instead of rejecting. */
function ensureOk(res: unknown): void {
  if (typeof res === "string" && res.length > 0) {
    throw new Error(res);
  }
}

function createTauriBackend(): Backend {
  return {
    kind: "tauri",
    getSettings: () => invoke<SettingsView>("get_settings"),
    saveSettings: (settings, baseRevision) =>
      invoke<SaveOutcome>("save_settings", { settings, baseRevision }),
    getState: () => invoke<RuntimeView>("get_state"),
    async openDir(kind) {
      ensureOk(await invoke<unknown>("open_dir", { kind }));
    },
    async openNotificationSettings() {
      ensureOk(await invoke<unknown>("open_notification_settings"));
    },
    async dismissProgress() {
      ensureOk(await invoke<unknown>("dismiss_progress"));
    },
    async dismissToast(token) {
      ensureOk(await invoke<unknown>("dismiss_toast", { token }));
    },
    onSettings: (cb) => listen<SettingsView>("settings", (e) => cb(e.payload)),
    onState: (cb) => listen<RuntimeView>("state-changed", (e) => cb(e.payload)),
    onSendProgress: (cb) => listen<SendProgressEvent>("send-progress", (e) => cb(e.payload)),
    onReceiveProgress: (cb) => listen<ReceiveProgressEvent>("receive-progress", (e) => cb(e.payload)),
    onToast: (cb) => listen<ToastEvent>("toast", (e) => cb(e.payload)),
    emitReady(kind) {
      void emit("frontend-ready", { window: kind }).catch((err) => {
        console.warn("[clipboard-tool] frontend-ready emit failed", err);
      });
    },
  };
}

let singleton: Backend | null = null;

export function getBackend(): Backend {
  if (!singleton) {
    singleton = isTauri ? createTauriBackend() : createMockBackend();
  }
  return singleton;
}

/** Optional passive listener for receive-completed (only used for logging/coordination right now). */
export async function onReceiveCompleted(cb: (e: ReceiveCompletedEvent) => void): Promise<() => void> {
  if (!isTauri) return () => {};
  return listen<ReceiveCompletedEvent>("receive-completed", (e) => cb(e.payload));
}
