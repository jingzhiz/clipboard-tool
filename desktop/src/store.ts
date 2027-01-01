/**
 * SettingsStore — single-flight, latest-wins save queue with server-authoritative rollback.
 *
 * Rules (see docs/ARCHITECTURE.md):
 *  - the form is `view.settings` overlaid with unconfirmed local edits;
 *  - at most one `save_settings` call is in flight; edits made meanwhile stay in
 *    `edits` and only the newest snapshot is sent once the previous call settles;
 *  - a successful response replaces the base with `outcome.view.settings` (normalised
 *    values become visible) and bumps the local revision;
 *  - a failed response rolls the whole form back to `outcome.view.settings` and keeps
 *    the failed snapshot for an explicit retry — a retry always sends a FRESH snapshot
 *    against the latest known revision, never the stale one;
 *  - `settings` events that arrive while busy are queued and applied after the flow
 *    settles (the backend is authoritative); while idle a newer revision is adopted.
 */
import {
  DEFAULTS,
  SETTINGS_KEYS,
  cloneView,
  type RuntimeView,
  type SaveError,
  type SaveOutcome,
  type Settings,
  type SettingsView,
} from "./types";

export interface SettingsBackend {
  getSettings(): Promise<SettingsView>;
  saveSettings(settings: Settings, baseRevision: number): Promise<SaveOutcome>;
  getState(): Promise<RuntimeView>;
}

export type SaveStatus = "idle" | "saving" | "saved" | "error";

export interface StoreState {
  initialized: boolean;
  view: SettingsView | null;
  form: Settings;
  status: SaveStatus;
  error: SaveError | null;
  fieldErrors: Partial<Record<keyof Settings, string>>;
  runtime: RuntimeView | null;
  busy: boolean;
  saveSeq: number;
}

export type StoreListener = (state: StoreState, reason: string) => void;

interface InFlight {
  snapshot: Settings;
  sentEdits: Partial<Settings>;
  baseRevision: number;
}

export function errorMessage(err: unknown): string {
  if (typeof err === "string") return err.trim() || "未知错误";
  if (err instanceof Error) return err.message || "未知错误";
  if (err && typeof err === "object") {
    const anyErr = err as { message?: unknown; error?: unknown };
    if (typeof anyErr.message === "string" && anyErr.message) return anyErr.message;
    if (typeof anyErr.error === "string" && anyErr.error) return anyErr.error;
    try {
      return JSON.stringify(err);
    } catch {
      /* ignore */
    }
  }
  return "未知错误";
}

function singleFieldErrors(sent: Partial<Settings>, message: string): Partial<Record<keyof Settings, string>> {
  const keys = Object.keys(sent) as (keyof Settings)[];
  if (keys.length === 1) {
    return { [keys[0]]: message } as Partial<Record<keyof Settings, string>>;
  }
  return {};
}

/** Write through a union key (Partial<Settings>[union] is not writable directly in TS). */
function putEdit(target: Partial<Settings>, key: keyof Settings, value: unknown): void {
  (target as Record<string, unknown>)[key] = value;
}

export class SettingsStore {
  private readonly backend: SettingsBackend;
  private initialized = false;
  private view: SettingsView | null = null;
  private form: Settings = { ...DEFAULTS };
  private edits: Partial<Settings> = {};
  private inFlight: InFlight | null = null;
  private failedEdits: Partial<Settings> | null = null;
  private error: SaveError | null = null;
  private fieldErrors: Partial<Record<keyof Settings, string>> = {};
  private status: SaveStatus = "idle";
  private runtime: RuntimeView | null = null;
  private candidates: SettingsView[] = [];
  private preInit: SettingsView[] = [];
  private preInitRuntime: RuntimeView | null = null;
  private waiters: Array<(r: SaveOutcome) => void> = [];
  private listeners = new Set<StoreListener>();
  private saveSeq = 0;
  private resyncing = false;

  constructor(backend: SettingsBackend) {
    this.backend = backend;
  }

  // ------------------------------------------------------------------ read side

  getState(): StoreState {
    return {
      initialized: this.initialized,
      view: this.view,
      form: this.form,
      status: this.status,
      error: this.error,
      fieldErrors: this.fieldErrors,
      runtime: this.runtime,
      busy: this.inFlight !== null || Object.keys(this.edits).length > 0,
      saveSeq: this.saveSeq,
    };
  }

  subscribe(fn: StoreListener): () => void {
    this.listeners.add(fn);
    return () => {
      this.listeners.delete(fn);
    };
  }

  private emit(reason: string): void {
    const state = this.getState();
    for (const fn of [...this.listeners]) {
      try {
        fn(state, reason);
      } catch (err) {
        console.error("[clipboard-tool] store listener failed", err);
      }
    }
  }

  // ------------------------------------------------------------------ lifecycle

  async init(): Promise<void> {
    if (this.initialized) return;
    const fetched = await this.backend.getSettings();
    let best = fetched;
    for (const ev of this.preInit) {
      if (ev && ev.revision > best.revision) best = ev;
    }
    this.preInit = [];
    this.view = cloneView(best);
    this.form = { ...this.view.settings };
    this.initialized = true;
    this.status = "idle";
    let st: RuntimeView | null = this.preInitRuntime;
    this.preInitRuntime = null;
    try {
      const fromBackend = await this.backend.getState();
      if (fromBackend && (!st || fromBackend.revision >= st.revision)) st = fromBackend;
    } catch (err) {
      console.warn("[clipboard-tool] get_state failed", err);
    }
    if (st) this.applyRuntime(st, false);
    this.emit("init");
    if (st && this.view && st.revision > this.view.revision) this.requestResync();
  }

  /** Re-read both snapshots (window focused/shown). Never throws. */
  async syncFromBackend(): Promise<void> {
    if (!this.initialized) return;
    const [s, st] = await Promise.allSettled([this.backend.getSettings(), this.backend.getState()]);
    if (st.status === "fulfilled") this.handleRuntimeState(st.value);
    if (s.status === "fulfilled") this.handleSettingsEvent(s.value);
  }

  private requestResync(): void {
    if (this.resyncing || !this.initialized) return;
    this.resyncing = true;
    this.backend.getSettings().then(
      (v) => {
        this.resyncing = false;
        this.handleSettingsEvent(v);
      },
      () => {
        this.resyncing = false;
      },
    );
  }

  // ------------------------------------------------------------------ runtime state

  handleRuntimeState(state: RuntimeView): void {
    if (!state) return;
    if (!this.initialized || !this.view) {
      this.preInitRuntime = state;
      return;
    }
    this.applyRuntime(state, true);
  }

  private applyRuntime(state: RuntimeView, notify: boolean): void {
    const v = this.view;
    if (!v) return;
    this.runtime = state;
    if (state.revision >= v.revision) {
      if (v.autostartEffective !== state.autostartEffective || v.notificationStatus !== state.notificationStatus) {
        this.view = { ...v, autostartEffective: state.autostartEffective, notificationStatus: state.notificationStatus };
      }
    }
    if (notify) this.emit("runtime");
    if (state.revision > v.revision) this.requestResync();
  }

  // ------------------------------------------------------------------ external settings events

  handleSettingsEvent(incoming: SettingsView): void {
    if (!incoming) return;
    if (!this.initialized || !this.view) {
      this.preInit.push(incoming);
      return;
    }
    if (this.inFlight || Object.keys(this.edits).length > 0) {
      this.candidates.push(incoming);
      return;
    }
    const current = this.view;
    if (incoming.revision > current.revision) {
      this.view = cloneView(incoming);
      this.form = { ...this.view.settings };
      this.edits = {};
      this.failedEdits = null;
      this.fieldErrors = {};
      this.error = null;
      if (this.status !== "saving") this.status = "idle";
      this.emit("external");
    } else if (incoming.revision === current.revision) {
      const metaChanged =
        current.receivedDir !== incoming.receivedDir ||
        current.dataDir !== incoming.dataDir ||
        current.logPath !== incoming.logPath ||
        current.platform !== incoming.platform ||
        current.autostartEffective !== incoming.autostartEffective ||
        current.notificationStatus !== incoming.notificationStatus ||
        current.firstRun !== incoming.firstRun;
      if (metaChanged) {
        this.view = { ...incoming, settings: current.settings };
        this.emit("meta");
      }
    }
    // older revision: stale, ignore
  }

  // ------------------------------------------------------------------ editing

  setField<K extends keyof Settings>(key: K, value: Settings[K]): boolean {
    if (!this.initialized || !this.view) return false;
    if (this.form[key] === value) return false;
    putEdit(this.edits, key, value);
    delete this.fieldErrors[key];
    this.form = { ...this.view.settings, ...this.edits };
    if (this.inFlight) {
      if (this.status === "saved" || this.status === "idle") this.status = "saving";
      this.emit("edit");
    } else {
      this.send();
    }
    return true;
  }

  private send(): void {
    if (!this.view || this.inFlight) return;
    if (Object.keys(this.edits).length === 0) return;
    const snapshot: Settings = { ...this.view.settings, ...this.edits };
    const token: InFlight = { snapshot, sentEdits: { ...this.edits }, baseRevision: this.view.revision };
    this.inFlight = token;
    this.status = "saving";
    this.error = null;
    this.fieldErrors = {};
    this.failedEdits = null;
    this.emit("saving");
    let p: Promise<SaveOutcome>;
    try {
      p = Promise.resolve(this.backend.saveSettings({ ...snapshot }, token.baseRevision));
    } catch (err) {
      p = Promise.reject(err);
    }
    p.then(
      (outcome) => this.onResponse(token, outcome),
      (err) => this.onResponse(token, { ok: false, view: this.view as SettingsView, error: { code: "ipc", message: errorMessage(err) } }),
    );
  }

  private onResponse(token: InFlight, outcome: SaveOutcome | null | undefined): void {
    if (this.inFlight !== token) return; // stale callback — never expected, but harmless
    this.inFlight = null;
    const current = this.view;
    if (!current) return;

    // 1) adopt the authoritative view from the response (monotonic revision).
    if (outcome && outcome.view && typeof outcome.view.revision === "number") {
      const base = outcome.view;
      if (base.revision > current.revision) {
        this.view = cloneView(base);
      } else if (base.revision === current.revision) {
        this.view = {
          ...current,
          receivedDir: base.receivedDir ?? current.receivedDir,
          dataDir: base.dataDir ?? current.dataDir,
          logPath: base.logPath ?? current.logPath,
          platform: base.platform ?? current.platform,
          autostartEffective: base.autostartEffective ?? current.autostartEffective,
          notificationStatus: base.notificationStatus ?? current.notificationStatus,
        };
      }
    }

    // 2) external `settings` events collected while busy. The newest one wins over the
    //    response (backend authority, e.g. tray switched mode meanwhile); equal revisions
    //    are just echoes and get dropped.
    let highest: SettingsView | null = null;
    for (const c of this.candidates) {
      if (!highest || c.revision > highest.revision) highest = c;
    }
    this.candidates = [];
    if (highest && highest.revision > (this.view as SettingsView).revision) {
      this.view = cloneView(highest);
      this.form = { ...this.view.settings };
      this.edits = {};
      this.failedEdits = null;
      this.fieldErrors = {};
      this.error = null;
      this.status = "idle";
      const result: SaveOutcome = {
        ok: false,
        view: cloneView(this.view),
        error: { code: "superseded", message: "设置已被其他操作更新，已采用最新值。" },
      };
      this.finishWaiters(result);
      this.emit("external");
      return;
    }

    const v = this.view as SettingsView;
    const ok = !!(outcome && outcome.ok);
    if (ok) {
      this.error = null;
      this.fieldErrors = {};
      this.failedEdits = null;
      // keep edits that differ from what was just sent; equal ones are confirmed now.
      const remaining: Partial<Settings> = {};
      for (const key of SETTINGS_KEYS) {
        if (Object.prototype.hasOwnProperty.call(this.edits, key) && this.edits[key] !== token.snapshot[key]) {
          putEdit(remaining, key, this.edits[key]);
        }
      }
      this.edits = remaining;
      this.form = { ...v.settings, ...this.edits };
      if (Object.keys(this.edits).length > 0) {
        this.send();
        return;
      }
      this.status = "saved";
      this.saveSeq += 1;
      this.finishWaiters({ ok: true, view: cloneView(v) });
      this.emit("saved");
    } else {
      const error: SaveError = outcome && outcome.error ? outcome.error : { code: "unknown", message: "保存失败，请稍后重试。" };
      this.error = error;
      this.status = "error";
      this.failedEdits = { ...token.sentEdits };
      this.edits = {};
      this.form = { ...v.settings };
      this.fieldErrors = singleFieldErrors(token.sentEdits, error.message);
      const result: SaveOutcome = { ok: false, view: cloneView(v), error };
      this.finishWaiters(result);
      this.emit("error");
    }
  }

  private finishWaiters(result: SaveOutcome): void {
    const list = this.waiters;
    this.waiters = [];
    for (const resolve of list) {
      try {
        resolve(result);
      } catch (err) {
        console.error("[clipboard-tool] waiter failed", err);
      }
    }
  }

  /** Re-send the snapshot that just failed, rebased on the latest known revision. */
  retry(): void {
    if (!this.initialized || !this.view || this.inFlight) return;
    if (!this.failedEdits || Object.keys(this.failedEdits).length === 0) return;
    this.edits = { ...this.failedEdits, ...this.edits };
    this.failedEdits = null;
    this.form = { ...this.view.settings, ...this.edits };
    if (Object.keys(this.edits).length === 0) {
      this.status = "idle";
      this.error = null;
      this.fieldErrors = {};
      this.emit("dismiss");
      return;
    }
    this.send();
  }

  /**
   * Drop a failed snapshot without retrying it (used when the user cancels out of
   * the restore-defaults dialog after that save had failed — the failed defaults
   * must not stay armed as an unconfirmed "retry" on the pill).
   */
  clearFailure(): void {
    if (this.inFlight || !this.initialized) return;
    if (this.status !== "error") return;
    this.status = "idle";
    this.error = null;
    this.failedEdits = null;
    this.fieldErrors = {};
    this.emit("dismiss");
  }

  /**
   * Restore every setting (including mode → receiver) to DEFAULTS.
   * Resolves once the whole queue chain has settled; ok=false means the form was
   * rolled back and the failed snapshot is available for retry().
   */
  restoreDefaults(): Promise<SaveOutcome> {
    const view = this.view;
    if (!this.initialized || !view) {
      return Promise.resolve({
        ok: false,
        view: view as SettingsView,
        error: { code: "not_ready", message: "设置尚未载入，请稍后重试。" },
      });
    }
    for (const key of SETTINGS_KEYS) {
      if (this.inFlight) {
        putEdit(this.edits, key, DEFAULTS[key]);
      } else if (DEFAULTS[key] !== view.settings[key]) {
        putEdit(this.edits, key, DEFAULTS[key]);
      } else {
        delete this.edits[key];
      }
    }
    this.fieldErrors = {};
    this.error = null;
    this.failedEdits = null;
    this.form = { ...view.settings, ...this.edits };
    if (!this.inFlight && Object.keys(this.edits).length === 0) {
      this.emit("edit");
      return Promise.resolve({ ok: true, view: cloneView(view) });
    }
    const result = new Promise<SaveOutcome>((resolve) => {
      this.waiters.push(resolve);
    });
    if (this.inFlight) {
      this.emit("edit");
    } else {
      this.send();
    }
    return result;
  }
}
