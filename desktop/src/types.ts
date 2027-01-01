/**
 * 剪贴桥 · shared types for the webview front-end.
 *
 * Wire contract follows docs/tauri/APP_IPC.md (camelCase on the JS side; Tauri maps
 * camelCase arguments onto Rust snake_case parameters). Settings has 17 fields.
 */

export type Mode = "sender" | "receiver";
export type ImageEncoding = "auto" | "png" | "jpeg";
export type Platform = "windows" | "macos";
export type ToastLevel = "info" | "success" | "warn" | "error";
export type ToastKind = "sender" | "receiver";
export type WindowKind = "settings" | "progress" | "toast";
export type OpenDirKind = "received" | "data" | "logs";
export type NotificationStatus = "granted" | "denied" | "not_determined" | "unknown" | "not_supported";
export type RetentionDays = 3 | 7 | 30;

export interface Settings {
  mode: Mode;
  autoPackFiles: boolean;
  autoPackImages: boolean;
  imageEncoding: ImageEncoding;
  jpegQuality: number;
  maxImageDimension: number;
  maxAutoPackMegabytes: number;
  chunkingEnabled: boolean;
  chunkThresholdMegabytes: number;
  chunkPayloadChars: number;
  chunkIntervalMs: number;
  textOnlyClipboardWrite: boolean;
  restoreNativeAfterSend: boolean;
  autoRestoreOnReceive: boolean;
  allowExecutablePaste: boolean;
  receiveRetentionDays: RetentionDays;
  autoStart: boolean;
}

export interface SettingsView {
  revision: number;
  settings: Settings;
  receivedDir: string;
  dataDir: string;
  logPath: string;
  platform: Platform;
  autostartEffective: boolean;
  notificationStatus: NotificationStatus | string;
}

export interface SaveError {
  code: string;
  message: string;
}

export interface SaveOutcome {
  ok: boolean;
  view: SettingsView;
  error?: SaveError;
}

export interface RuntimeView {
  mode: Mode;
  sending: boolean;
  hasLastJob: boolean;
  autostartEffective: boolean;
  notificationStatus: NotificationStatus | string;
  revision: number;
}

export type SendProgressEvent =
  | { visible: false; name?: string; index?: number; total?: number }
  | { visible: true; name: string; index: number; total: number };

export type ReceiveProgressPayload = {
  visible: true;
  id: number;
  name: string;
  received: number;
  total: number;
  missing: number[];
  stalled: boolean;
};

export type ReceiveProgressEvent = ReceiveProgressPayload | { visible: false; id?: number };

export type ReceiveCompletedEvent = {
  id: number;
  name: string;
  kind: string;
  saved: boolean;
  restored: boolean;
};

export interface ToastEvent {
  token: number;
  kind: ToastKind;
  level: ToastLevel;
  text: string;
  durationMs: number;
}

/** 17 fields, in the canonical order used everywhere (defaults, merging, reset). */
export const SETTINGS_KEYS = [
  "mode",
  "autoPackFiles",
  "autoPackImages",
  "imageEncoding",
  "jpegQuality",
  "maxImageDimension",
  "maxAutoPackMegabytes",
  "chunkingEnabled",
  "chunkThresholdMegabytes",
  "chunkPayloadChars",
  "chunkIntervalMs",
  "textOnlyClipboardWrite",
  "restoreNativeAfterSend",
  "autoRestoreOnReceive",
  "allowExecutablePaste",
  "receiveRetentionDays",
  "autoStart",
] as const satisfies readonly (keyof Settings)[];

export const DEFAULTS: Readonly<Settings> = Object.freeze({
  mode: "receiver",
  autoPackFiles: true,
  autoPackImages: true,
  imageEncoding: "auto",
  jpegQuality: 90,
  maxImageDimension: 0,
  maxAutoPackMegabytes: 50,
  chunkingEnabled: true,
  chunkThresholdMegabytes: 10,
  chunkPayloadChars: 3145728,
  chunkIntervalMs: 300,
  textOnlyClipboardWrite: true,
  restoreNativeAfterSend: true,
  autoRestoreOnReceive: true,
  allowExecutablePaste: false,
  receiveRetentionDays: 3,
  autoStart: false,
});

export function cloneSettings(s: Settings): Settings {
  return { ...s };
}

export function cloneView(v: SettingsView): SettingsView {
  return { ...v, settings: { ...v.settings } };
}

/** A Settings object with only the known keys, shallow copied. */
export function pickSettings(raw: Partial<Settings> | null | undefined): Settings {
  const out = { ...DEFAULTS };
  if (raw && typeof raw === "object") {
    for (const key of SETTINGS_KEYS) {
      if (raw[key] !== undefined) {
        (out as Record<string, unknown>)[key] = raw[key];
      }
    }
  }
  return out;
}

declare global {
  interface Window {
    __TAURI_INTERNALS__?: unknown;
    __WIN__?: WindowKind | string;
    __clipMock?: {
      failNextSave?: (message?: string, code?: string) => void;
      failNextOpenDir?: (message?: string) => void;
      externalSet?: (patch: Partial<Settings>) => void;
      emitRuntime?: (patch?: Partial<RuntimeView>) => void;
      emitToast?: (payload: Partial<ToastEvent> & { text: string }) => void;
      emitReceiveProgress?: (payload: Partial<ReceiveProgressPayload> & { name?: string }) => void;
      setLatency?: (ms: number) => void;
      getMockView?: () => SettingsView;
    };
  }
}
