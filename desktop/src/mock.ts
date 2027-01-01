/**
 * Browser-preview mock backend (never used inside Tauri: `getBackend()` only picks it
 * when `window.__TAURI_INTERNALS__` is absent). Harmless standalone fallback.
 *
 * Preview helpers (browser only):
 *   ?win=settings|progress|toast   choose window
 *   &mode=sender|receiver          initial mode for the mock settings
 *   &platform=macos|windows        mock platform (shows the macOS notification row)
 *   &recent=1                      seed the receiver's three-row "最近接收" list
 *   &state=stalled                 progress preview state; &state=warning|info|error|receiver for toasts
 *
 * Console/demo API: window.__clipMock
 *   failNextSave(message?, code?), failNextOpenDir(message?), externalSet(patch),
 *   emitRuntime(patch), emitToast({text, level?, durationMs?, kind?}),
 *   emitReceiveProgress({name?, received?, total?, missing?, stalled?}), setLatency(ms)
 */
import type { Backend } from "./ipc";
import {
  DEFAULTS,
  cloneView,
  type ReceiveProgressEvent,
  type ReceiveProgressPayload,
  type RuntimeView,
  type RecentEntry,
  type SaveError,
  type SaveOutcome,
  type SendProgressEvent,
  type Settings,
  type SettingsView,
  type ToastEvent,
} from "./types";
import { normalizeSettings, settingsEqual } from "./validation";

type EventPayloads = {
  settings: SettingsView;
  state: RuntimeView;
  "send-progress": SendProgressEvent;
  "receive-progress": ReceiveProgressEvent;
  toast: ToastEvent;
};
type EventName = keyof EventPayloads;

const CHANNEL_NAME = "clipboard-bridge-mock-v1";

export function createMockBackend(): Backend {
  const params = new URLSearchParams(typeof location !== "undefined" ? location.search : "");
  const isMac = params.get("platform") === "macos";
  const initialSettings = normalizeSettings({
    ...DEFAULTS,
    mode: params.get("mode") === "sender" ? "sender" : DEFAULTS.mode,
  });

  let view: SettingsView = {
    revision: 1,
    settings: initialSettings,
    receivedDir: isMac
      ? "/Users/clipbridge/Library/Application Support/ClipboardBridge/Received"
      : "C:\\Users\\62329\\AppData\\Local\\ClipboardBridge\\Received",
    dataDir: isMac
      ? "/Users/clipbridge/Library/Application Support/ClipboardBridge"
      : "C:\\Users\\62329\\AppData\\Local\\ClipboardBridge",
    logPath: isMac
      ? "/Users/clipbridge/Library/Logs/ClipboardBridge/bridge.log"
      : "C:\\Users\\62329\\AppData\\Local\\ClipboardBridge\\logs\\bridge.log",
    platform: isMac ? "macos" : "windows",
    autostartEffective: initialSettings.autoStart,
    notificationStatus: isMac ? "unknown" : "not_supported",
    firstRun: params.get("firstRun") === "1",
  };
  const recentSeed: RecentEntry[] =
    params.get("recent") === "1"
      ? [
          {
            id: "mock-restored",
            name: "设计稿.zip",
            kind: "files",
            status: "restored",
            sizeBytes: 28_101_837,
            ageSeconds: 0,
            received: 1,
            total: 1,
            missingCount: 0,
            stalled: false,
          },
          {
            id: "mock-blocked",
            name: "安装工具.exe",
            kind: "files",
            status: "blocked",
            sizeBytes: 19_083_418,
            ageSeconds: 150,
            received: 1,
            total: 1,
            missingCount: 0,
            stalled: false,
          },
          {
            id: "mock-missing",
            name: "产品演示.mp4",
            kind: "files",
            status: "missing",
            sizeBytes: 52_428_800,
            ageSeconds: 420,
            received: 12,
            total: 16,
            missingCount: 4,
            stalled: true,
          },
        ]
      : [];
  let runtime: RuntimeView = {
    mode: initialSettings.mode,
    sending: false,
    hasLastJob: false,
    autostartEffective: initialSettings.autoStart,
    notificationStatus: view.notificationStatus,
    revision: view.revision,
    preparing: false,
    recent: recentSeed,
  };

  let latency = 160;
  let nextSaveError: SaveError | null = null;
  let nextOpenError: string | null = null;
  let toastToken = 0;
  let progressId = 0;

  // ---- tiny event bus (+ BroadcastChannel so separately opened preview windows talk) ----
  const local: { [K in EventName]: Set<(p: EventPayloads[K]) => void> } = {
    settings: new Set(),
    state: new Set(),
    "send-progress": new Set(),
    "receive-progress": new Set(),
    toast: new Set(),
  };
  const deliver = <K extends EventName>(type: K, payload: EventPayloads[K]): void => {
    for (const cb of [...local[type]]) {
      try {
        cb(payload);
      } catch (err) {
        console.error("[clipboard-tool mock] listener failed", err);
      }
    }
  };
  const channel = typeof BroadcastChannel !== "undefined" ? new BroadcastChannel(CHANNEL_NAME) : null;
  if (channel) {
    channel.addEventListener("message", (ev: MessageEvent) => {
      const msg = ev.data as { type?: EventName; payload?: unknown } | null;
      if (!msg || typeof msg !== "object" || !msg.type) return;
      if (msg.type === "settings") {
        const incoming = msg.payload as SettingsView;
        if (incoming && incoming.revision > view.revision) {
          view = cloneView(incoming);
          runtime = {
            ...runtime,
            revision: incoming.revision,
            mode: incoming.settings.mode,
            autostartEffective: incoming.autostartEffective,
            notificationStatus: incoming.notificationStatus,
          };
        }
      } else if (msg.type === "state") {
        const incoming = msg.payload as RuntimeView;
        if (incoming && incoming.revision >= runtime.revision) runtime = { ...incoming };
      }
      deliver(msg.type, msg.payload as never);
    });
  }
  const publish = <K extends EventName>(type: K, payload: EventPayloads[K]): void => {
    deliver(type, payload);
    try {
      channel?.postMessage({ type, payload });
    } catch {
      /* structured-clone failure is not fatal in the mock */
    }
  };

  const sleep = (ms: number): Promise<void> => new Promise((resolve) => setTimeout(resolve, ms));

  const backend: Backend = {
    kind: "mock",

    async getSettings(): Promise<SettingsView> {
      await sleep(10);
      return cloneView(view);
    },

    async getState(): Promise<RuntimeView> {
      return { ...runtime };
    },

    saveSettings(settings: Settings, baseRevision: number): Promise<SaveOutcome> {
      return new Promise<SaveOutcome>((resolve) => {
        setTimeout(() => {
          if (baseRevision !== view.revision) {
            resolve({
              ok: false,
              view: cloneView(view),
              error: { code: "conflict", message: "设置已在别处更新，已恢复为最新值，请重试。" },
            });
            return;
          }
          if (nextSaveError) {
            const err = nextSaveError;
            nextSaveError = null;
            resolve({ ok: false, view: cloneView(view), error: { ...err } });
            return;
          }
          const normalized = normalizeSettings(settings);
          if (settingsEqual(normalized, view.settings)) {
            resolve({ ok: true, view: cloneView(view) });
            return;
          }
          view = {
            ...view,
            revision: view.revision + 1,
            settings: normalized,
            autostartEffective: normalized.autoStart,
          };
          runtime = {
            ...runtime,
            revision: view.revision,
            mode: normalized.mode,
            autostartEffective: view.autostartEffective,
          };
          // Mimic the backend's ordering: events are emitted before the response arrives.
          publish("settings", cloneView(view));
          publish("state", { ...runtime });
          resolve({ ok: true, view: cloneView(view) });
        }, latency);
      });
    },

    async openDir(_kind): Promise<void> {
      await sleep(24);
      if (nextOpenError) {
        const msg = nextOpenError;
        nextOpenError = null;
        throw new Error(msg);
      }
      // In a plain browser there is nothing to open; pretend it worked.
      console.info("[clipboard-tool mock] open_dir", _kind);
    },

    async openNotificationSettings(): Promise<void> {
      await sleep(24);
      throw new Error(
        view.platform === "macos"
          ? "系统通知设置尚未接通（当前预览为模拟环境）。"
          : "当前平台不支持打开系统通知设置。",
      );
    },

    async dismissProgress(): Promise<void> {
      publish("receive-progress", { visible: false });
    },

    async dismissToast(_token: number): Promise<void> {
      // The toast window is click-through in Tauri; the mock just resolves.
    },

    async stopSending(): Promise<boolean> {
      runtime = { ...runtime, sending: false };
      publish("state", { ...runtime });
      return true;
    },

    async pasteReceived(_id: string): Promise<boolean> {
      const row = runtime.recent.find((r) => r.id === _id);
      if (!row) return false;
      row.status = "restored";
      publish("state", { ...runtime });
      return true;
    },

    async completeFirstRun(mode): Promise<void> {
      view = {
        ...view,
        firstRun: false,
        revision: view.revision + 1,
        settings: normalizeSettings({ ...view.settings, mode }),
      };
      runtime = { ...runtime, mode, revision: view.revision };
      publish("settings", cloneView(view));
      publish("state", { ...runtime });
    },

    async openSettings(focus?: string): Promise<void> {
      console.info("[clipboard-tool mock] open_settings", focus ?? "");
    },

    async openReceived(_id?: string): Promise<void> {
      console.info("[clipboard-tool mock] open_received", _id);
    },

    async resizeToast(_height: number): Promise<void> {
      /* browser preview: no OS window to resize */
    },

    async setSettingsTitle(_firstRun: boolean): Promise<void> {
      /* browser preview: document.title is handled by settings.ts */
    },

    async onSettings(cb) {
      local.settings.add(cb);
      return () => {
        local.settings.delete(cb);
      };
    },
    async onState(cb) {
      local.state.add(cb);
      return () => {
        local.state.delete(cb);
      };
    },
    async onSendProgress(cb) {
      local["send-progress"].add(cb);
      return () => {
        local["send-progress"].delete(cb);
      };
    },
    async onReceiveProgress(cb) {
      local["receive-progress"].add(cb);
      return () => {
        local["receive-progress"].delete(cb);
      };
    },
    async onToast(cb) {
      local.toast.add(cb);
      return () => {
        local.toast.delete(cb);
      };
    },
    async onSettingsFocus() {
      return () => {};
    },

    emitReady(_kind) {
      /* no-op in the browser preview */
    },
  };

  window.__clipMock = {
    failNextSave(message = "磁盘写入失败，设置未保存。", code = "save_failed") {
      nextSaveError = { code, message };
    },
    failNextOpenDir(message = "无法打开接收目录：目录不存在或没有权限。") {
      nextOpenError = message;
    },
    externalSet(patch: Partial<Settings>) {
      const merged = normalizeSettings({ ...view.settings, ...patch });
      if (settingsEqual(merged, view.settings)) return;
      view = {
        ...view,
        revision: view.revision + 1,
        settings: merged,
        autostartEffective: merged.autoStart,
      };
      runtime = {
        ...runtime,
        revision: view.revision,
        mode: merged.mode,
        autostartEffective: view.autostartEffective,
      };
      publish("settings", cloneView(view));
      publish("state", { ...runtime });
    },
    emitRuntime(patch: Partial<RuntimeView> = {}) {
      runtime = { ...runtime, ...patch };
      publish("state", { ...runtime });
    },
    emitToast(payload) {
      const ev: ToastEvent = {
        token: ++toastToken,
        kind: view.settings.mode,
        level: "info",
        variant: "info",
        body: "",
        note: "",
        durationMs: 5000,
        ...payload,
        title: payload.title ?? "提示",
      };
      publish("toast", ev);
    },
    emitReceiveProgress(payload) {
      const ev: ReceiveProgressPayload = {
        visible: true,
        id: ++progressId,
        name: "产品演示.mp4",
        received: 7,
        total: 18,
        missing: [],
        stalled: false,
        ...payload,
      } as ReceiveProgressPayload;
      publish("receive-progress", ev);
    },
    setLatency(ms: number) {
      latency = Math.max(0, Number(ms) || 0);
    },
    getMockView() {
      return cloneView(view);
    },
  };

  return backend;
}
