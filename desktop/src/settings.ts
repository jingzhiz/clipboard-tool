/**
 * Settings window (900×640 inner size, native OS title bar).
 *
 * All DOM state is derived from the SettingsStore (backend-authoritative). Controls
 * push valid changes into the store immediately; the store serialises saves and
 * feeds normalised / rolled-back values back here. No confirm/cancel, no bulk form.
 */
import { getBackend } from "./ipc";
import { SettingsStore, errorMessage, type StoreState } from "./store";
import type { Mode, OpenDirKind, Platform, RecentEntry, SendProgressEvent, Settings, SettingsView } from "./types";
import {
  CHARS_PER_MB,
  formatNumeric,
  numericToSetting,
  parseNumeric,
  parseRetention,
  settingToNumeric,
  type NumericField,
} from "./validation";
import { $, icon, type IconName } from "./dom";
import { appShellHtml, firstRunHtml, receiverPageHtml, senderPageHtml } from "./templates";

function escapeHtml(text: string): string {
  return text.replace(/[&<>"']/g, (ch) => ({ "&": "&amp;", "<": "&lt;", ">": "&gt;", '"': "&quot;", "'": "&#39;" })[ch] ?? ch);
}

function formatSize(bytes: number): string {
  if (bytes >= 1024 * 1024) return `${(bytes / (1024 * 1024)).toFixed(1)} MB`;
  if (bytes >= 1024) return `${Math.max(1, Math.round(bytes / 1024))} KB`;
  return `${bytes} B`;
}

function formatAge(seconds: number): string {
  if (seconds < 60) return "刚刚";
  if (seconds < 3600) return `${Math.floor(seconds / 60)} 分钟前`;
  if (seconds < 86400) return `${Math.floor(seconds / 3600)} 小时前`;
  return `${Math.floor(seconds / 86400)} 天前`;
}

function notifyInfo(status: string): { label: string; cls: string } {
  switch (status) {
    case "granted":
      return { label: "已授权", cls: "is-ok" };
    case "denied":
      return { label: "已拒绝", cls: "is-bad" };
    case "not_determined":
      return { label: "未决定", cls: "is-warn" };
    case "not_supported":
      return { label: "当前不可用", cls: "is-bad" };
    default:
      return { label: "未知", cls: "is-warn" };
  }
}

function describeOpenError(err: unknown, what: string): string {
  const raw = errorMessage(err).trim().replace(/[。.\s]+$/, "");
  if (!raw) return `无法${what}，请稍后重试。`;
  return /[：:]/.test(raw) ? `${raw}。` : `无法${what}：${raw}。`;
}

export async function mountSettings(app: HTMLElement): Promise<void> {
  const backend = getBackend();
  const store = new SettingsStore(backend);

  let shell: HTMLElement | null = null;
  let renderedMode: Mode | null = null;
  const localNumErrors = new Map<NumericField, string>();
  let dirErrorTimer: number | undefined;
  let notifyError: string | null = null;
  let dialogEl: HTMLElement | null = null;
  let dialogBusy = false;
  let dialogTrigger: HTMLElement | null = null;
  let resetHadFailure = false;
  let sendProgress: SendProgressEvent | null = null;
  let storeSubscribed = false;
let lastRecentKey = "";
let recentEntries: RecentEntry[] = [];
let recentSyncedAt = 0;
let firstRunBusy = false;

  // ------------------------------------------------------------------ helpers

  function pageBodyEl(): HTMLElement | null {
    return shell ? $("[data-page-body]", shell) : null;
  }

  function setText(selector: string, text: string): void {
    if (!shell) return;
    const el = $(selector, shell);
    if (el && el.textContent !== text) el.textContent = text;
  }

  function applyPlatform(platform: Platform): void {
    if (document.body.dataset.platform !== platform) document.body.dataset.platform = platform;
  }

  function syncNumberText(input: HTMLInputElement, field: NumericField, state: StoreState): void {
    const text = formatNumeric(field, settingToNumeric(field, state.form));
    input.value = text;
    input.dataset.synced = text;
  }

  // ------------------------------------------------------------------ rendering

  function updateHead(mode: Mode, _platform: Platform): void {
    const texts =
      mode === "sender"
        ? {
            title: "发送端",
            desc: "复制后照常粘贴，后台准备跨网内容。",
          }
        : {
            title: "接收端",
            desc: "完整拼回后自动放进剪贴板，直接粘贴。",
          };
    setText("[data-page-title]", texts.title);
    setText("[data-page-desc]", texts.desc);
  }

  function ensurePage(mode: Mode, platform: Platform): void {
    if (!shell || renderedMode === mode) return;
    const pageBody = pageBodyEl();
    if (!pageBody) return;
    renderedMode = mode;
    pageBody.innerHTML = mode === "sender" ? senderPageHtml() : receiverPageHtml();
    lastRecentKey = "";
    localNumErrors.clear();
    notifyError = null;
    if (dirErrorTimer !== undefined) {
      window.clearTimeout(dirErrorTimer);
      dirErrorTimer = undefined;
    }
    document.body.classList.toggle("mode-sender", mode === "sender");
    document.body.classList.toggle("mode-receiver", mode === "receiver");
    document.title = "ClipboardBridge / 设置";
    const picker = shell.querySelector<HTMLDetailsElement>("[data-direction-picker]");
    if (picker) picker.open = false;
    setText("[data-direction-value]", mode === "sender" ? "发送端" : "接收端");
    for (const option of Array.from(shell.querySelectorAll<HTMLButtonElement>(".direction-option[data-mode]"))) {
      option.setAttribute("aria-selected", option.dataset.mode === mode ? "true" : "false");
    }
    applyPlatform(platform);
  }

  function setNumberDisabled(field: NumericField, disabled: boolean): void {
    const pageBody = pageBodyEl();
    if (!pageBody) return;
    const input = pageBody.querySelector<HTMLInputElement>(`input[data-num="${field}"]`);
    if (!input) return;
    input.disabled = disabled;
    const wrapping = input.closest(".field");
    wrapping?.classList.toggle("is-disabled", disabled);
    if (disabled) localNumErrors.delete(field);
  }

  function patchControls(state: StoreState): void {
    const pageBody = pageBodyEl();
    if (!pageBody) return;
    const form = state.form;

    for (const el of Array.from(pageBody.querySelectorAll<HTMLInputElement | HTMLSelectElement>("[data-setting]"))) {
      const key = el.dataset.setting as keyof Settings;
      if (el instanceof HTMLInputElement && el.type === "checkbox") {
        const want = Boolean(form[key]);
        if (el.checked !== want) el.checked = want;
      } else if (el instanceof HTMLSelectElement) {
        const want = String(form[key]);
        if (el.value !== want) el.value = want;
      }
    }

    const retentionPicker = pageBody.querySelector<HTMLDetailsElement>("[data-retention-picker]");
    if (retentionPicker) {
      const days = form.receiveRetentionDays;
      const label = days === 7 ? "1 周" : days === 30 ? "1 个月" : "3 天";
      const valueEl = retentionPicker.querySelector<HTMLElement>("[data-retention-value]");
      if (valueEl && valueEl.textContent !== label) valueEl.textContent = label;
      for (const option of Array.from(retentionPicker.querySelectorAll<HTMLButtonElement>(".retention-option[data-retention-days]"))) {
        option.setAttribute("aria-selected", option.dataset.retentionDays === String(days) ? "true" : "false");
      }
    }

    for (const input of Array.from(pageBody.querySelectorAll<HTMLInputElement>("input[data-num]"))) {
      const field = input.dataset.num as NumericField;
      const formatted = formatNumeric(field, settingToNumeric(field, form));
      const focused = document.activeElement === input;
      const synced = input.dataset.synced ?? "";
      // While focused, never overwrite text the user is still composing; once it is
      // accepted (value === synced) or blurred, reflect the authoritative value.
      if (!focused || input.value === synced) {
        if (input.value !== formatted) input.value = formatted;
        input.dataset.synced = formatted;
      }
    }

    // dependent controls (PRD §4.3 / §4.4): disabled and dimmed, never hidden
    setNumberDisabled("chunkThresholdMegabytes", !form.chunkingEnabled);
    setNumberDisabled("chunkPayloadMb", !form.chunkingEnabled);
  }

  function patchDerived(state: StoreState): void {
    const view = state.view;
    const pageBody = pageBodyEl();
    if (!view || !pageBody) return;
    const form = state.form;

    const rule = pageBody.querySelector<HTMLElement>('[data-testid="rule-preview"]');
    if (rule) {
      const on = form.chunkingEnabled;
      rule.classList.toggle("is-off", !on);
      const text = rule.querySelector<HTMLElement>("[data-rule-text]");
      if (text) {
        text.textContent = on
          ? `超过 ${form.chunkThresholdMegabytes} MB 时，每块 ${formatNumeric("chunkPayloadMb", form.chunkPayloadChars / CHARS_PER_MB)} MB`
          : "自动分块已关闭，整份一次准备";
      }
    }

    const preview = pageBody.querySelector<HTMLElement>('[data-testid="paste-preview"]');
    if (preview) {
      const auto = form.autoRestoreOnReceive;
      preview.classList.toggle("is-save-only", !auto);
      const title = preview.querySelector<HTMLElement>("[data-paste-title]");
      if (title) title.textContent = auto ? "写回后可直接粘贴" : "已关闭自动写回，只保存文件";
      preview.setAttribute(
        "aria-label",
        auto
          ? "写回后可直接粘贴文件、文件夹和图片"
          : "已关闭自动写回：完整信封只保存到接收目录，不写入剪贴板",
      );
    }

    const safety = pageBody.querySelector<HTMLElement>('[data-testid="safety-box"]');
    if (safety) {
      const risky = form.allowExecutablePaste;
      safety.classList.toggle("is-risk", risky);
      const st = safety.querySelector<HTMLElement>("[data-safety-title]");
      const sp = safety.querySelector<HTMLElement>("[data-safety-text]");
      if (st) st.textContent = risky ? "已允许写回可执行文件包" : "可执行文件包默认只保存";
      if (sp) {
        sp.textContent = risky
          ? "当前会自动写回 .exe、.bat、.ps1 等文件包，请确认来源可信。"
          : "如 .exe、.bat、.ps1，不放入剪贴板。";
      }
    }

    const macRow = pageBody.querySelector<HTMLElement>('[data-testid="mac-notify-row"]');
    if (macRow) {
      const show = view.platform === "macos";
      macRow.hidden = !show;
      if (show) {
        const info = notifyInfo(view.notificationStatus);
        const stEl = macRow.querySelector<HTMLElement>("[data-notify-status]");
        if (stEl) {
          stEl.textContent = info.label;
          stEl.className = `mac-notify-status ${info.cls}`;
        }
        const errEl = macRow.querySelector<HTMLElement>("[data-notify-error]");
        if (errEl) {
          errEl.textContent = notifyError ?? "";
          errEl.hidden = !notifyError;
        }
      }
    }
  }

  function patchErrors(state: StoreState): void {
    if (!shell) return;
    const errors: Partial<Record<keyof Settings, string>> = { ...state.fieldErrors };
    for (const [field, message] of localNumErrors) {
      errors[numericToSetting(field, 0).key] = message;
    }
    for (const el of Array.from(shell.querySelectorAll<HTMLElement>("[data-error-for]"))) {
      const key = el.dataset.errorFor ?? "";
      const msg = (errors as Record<string, string | undefined>)[key] ?? "";
      if (el.textContent !== msg) el.textContent = msg;
      el.hidden = msg.length === 0;
    }
    const pageBody = pageBodyEl();
    if (pageBody) {
      for (const input of Array.from(pageBody.querySelectorAll<HTMLInputElement>("input[data-num]"))) {
        const field = input.dataset.num as NumericField;
        const key = numericToSetting(field, 0).key;
        const has = Boolean(errors[key]) && !input.disabled;
        input.closest(".input-shell")?.classList.toggle("is-error", has);
        if (has) input.setAttribute("aria-invalid", "true");
        else input.removeAttribute("aria-invalid");
      }
      for (const sel of Array.from(pageBody.querySelectorAll<HTMLSelectElement>("select[data-setting]"))) {
        const key = sel.dataset.setting as keyof Settings;
        const has = Boolean(errors[key]);
        sel.closest(".select-wrap")?.classList.toggle("is-error", has);
        if (has) sel.setAttribute("aria-invalid", "true");
        else sel.removeAttribute("aria-invalid");
      }
      for (const row of Array.from(pageBody.querySelectorAll<HTMLElement>(".check-row"))) {
        const input = row.querySelector<HTMLInputElement>('input[type="checkbox"][data-setting]');
        const key = input?.dataset.setting as keyof Settings | undefined;
        row.classList.toggle("has-error", Boolean(key && errors[key]));
      }
    }
    const alertEl = shell.querySelector<HTMLElement>("[data-save-alert]");
    if (alertEl) {
      const show = state.status === "error" && Boolean(state.error);
      alertEl.hidden = !show;
      const textEl = alertEl.querySelector<HTMLElement>("[data-save-alert-text]");
      if (show && textEl) {
        const m = (state.error?.message ?? "保存失败").replace(/[。.\s]+$/, "");
        textEl.textContent = `保存失败：${m}。已回滚到上次保存的设置。`;
      }
    }
  }

  function patchDirectory(view: SettingsView): void {
    if (!shell) return;
    const input = $("#receive-directory", shell);
    if (input instanceof HTMLInputElement) {
      if (input.value !== view.receivedDir) input.value = view.receivedDir;
      if (input.title !== view.receivedDir) input.title = view.receivedDir;
    }
  }

  function patchRuntime(state: StoreState): void {
    if (!shell) return;
    const foot = $(".side-foot", shell);
    if (foot) {
      foot.classList.remove("is-sending");
      const title = $("[data-tray-title]", foot);
      const detail = $("[data-tray-detail]", foot);
      if (title) title.textContent = "在托盘运行";
      if (detail) detail.textContent = "即改即存";
    }
    renderRecent(state.runtime?.recent ?? []);
  }

  function recentRowHtml(r: RecentEntry): string {
    let iconClass = "recent-ico";
    let iconName: IconName = "i-file";
    let badgeClass = "badge badge-success";
    let badgeText = "已写回";
    let metaClass = "recent-meta";
    let meta = `${formatSize(r.sizeBytes)} · ${formatAge(r.ageSeconds)}`;
    let action = "";
    const name = escapeHtml(r.name);
    if (r.status === "blocked") {
      iconClass += " recent-ico--warning";
      iconName = "i-shield";
      badgeClass = "badge badge-warning";
      badgeText = "仅保存";
      metaClass += " recent-meta--warning";
      meta = `${formatSize(r.sizeBytes)} · 含可执行文件，未写回`;
      action = `<button class="recent-action" type="button" data-action="recent-open" data-id="${escapeHtml(r.id)}" data-testid="recent-open" aria-label="打开「${name}」所在位置">${icon("i-folder")}打开位置</button>`;
    } else if (r.status === "missing") {
      iconClass += " recent-ico--warning";
      iconName = "i-alert";
      badgeClass = "badge badge-warning";
      badgeText = `缺 ${r.missingCount} 块`;
      metaClass += " recent-meta--warning";
      meta = `已收到 ${r.received}/${r.total} · 请让发送方重发`;
    } else if (r.status === "saved") {
      iconName = "i-file";
      badgeClass = "badge";
      badgeText = "已保存";
      meta = `${formatSize(r.sizeBytes)} · 未写回，可再次粘贴`;
      action = `<button class="recent-action" type="button" data-action="recent-paste" data-id="${escapeHtml(r.id)}" data-testid="recent-paste" aria-label="再次粘贴「${name}」">${icon("i-copy")}再次粘贴</button>`;
    } else {
      iconName = "i-check";
      action = `<button class="recent-action" type="button" data-action="recent-paste" data-id="${escapeHtml(r.id)}" data-testid="recent-paste" aria-label="再次粘贴「${name}」">${icon("i-copy")}再次粘贴</button>`;
    }
    return `<li class="recent-row" data-testid="recent-row" data-status="${r.status}">
      <span class="${iconClass}" aria-hidden="true">${icon(iconName)}</span>
      <div class="recent-copy">
        <div class="recent-title"><strong>${name}</strong><span class="${badgeClass}">${badgeText}</span></div>
        <div class="${metaClass}">${meta}</div>
      </div>${action}
    </li>`;
  }

  function renderRecent(entries: RecentEntry[]): void {
    const key = JSON.stringify(entries);
    if (key === lastRecentKey) return;
    lastRecentKey = key;
    recentEntries = entries;
    recentSyncedAt = Date.now();
    paintRecent(entries);
  }

  function paintRecent(entries: RecentEntry[]): void {
    const list = shell?.querySelector<HTMLElement>("[data-recent-list]");
    if (!list) return;
    if (entries.length === 0) {
      list.innerHTML = `<li class="recent-empty" data-recent-empty>还没有收到内容</li>`;
    } else {
      list.innerHTML = entries.slice(0, 30).map(recentRowHtml).join("");
    }
  }

  function patchSaveState(state: StoreState): void {
    if (!shell) return;
    const pill = $('[data-testid="save-state"]', shell);
    if (!pill) return;
    let stateAttr: "idle" | "saved" | "saving" | "error" = "idle";
    let text = "已保存";
    let iconName: IconName = "i-check";
    let title = "修改立即生效并自动保存";
    if (state.status === "saving") {
      stateAttr = "saving";
      text = "正在保存…";
      iconName = "i-refresh";
      title = "正在保存到本机配置";
    } else if (state.status === "saved") {
      stateAttr = "saved";
      text = "已保存";
      iconName = "i-check";
      title = "已保存 · 修改已生效";
    } else if (state.status === "error") {
      stateAttr = "error";
      text = "保存失败";
      iconName = "i-alert";
      title = "保存失败，已回滚。可点击「重试」再次保存。";
    }
    const key = `${stateAttr}:${state.saveSeq}:${state.status === "error" ? state.error?.code ?? "" : ""}`;
    if ((pill.dataset.key ?? "") === key) return;
    pill.dataset.key = key;
    pill.dataset.state = stateAttr;
    const textEl = $("[data-save-text]", pill);
    if (textEl) textEl.textContent = text;
    const use = pill.querySelector("use");
    if (use) use.setAttribute("href", `#${iconName}`);
    const retryBtn = $<HTMLButtonElement>(".save-retry", pill);
    if (retryBtn) retryBtn.hidden = stateAttr !== "error";
    pill.title = title;
    pill.classList.remove("is-hidden");
  }

  function render(state: StoreState, _reason: string): void {
    if (!state.view) return;
    const view = state.view;
    if (view.firstRun) {
      applyPlatform(view.platform);
      if (app.dataset.screen !== "firstrun") {
        app.dataset.screen = "firstrun";
        shell = null;
        renderedMode = null;
        app.innerHTML = firstRunHtml();
        document.title = "ClipboardBridge / 开始使用";
        void backend.setSettingsTitle(true).catch(() => undefined);
      }
      return;
    }
    if (app.dataset.screen !== "settings" || !shell) {
      app.dataset.screen = "settings";
      app.innerHTML = appShellHtml();
      shell = $('[data-testid="settings-shell"]', app) ?? $(".win-shell", app);
      if (!shell) throw new Error("设置界面模板加载失败");
      renderedMode = null;
      lastRecentKey = "";
      localNumErrors.clear();
      bindEvents();
      void backend.setSettingsTitle(false).catch(() => undefined);
    }
    ensurePage(state.form.mode, view.platform);
    applyPlatform(view.platform);
    updateHead(state.form.mode, view.platform);
    patchControls(state);
    patchDerived(state);
    patchErrors(state);
    patchDirectory(view);
    patchSaveState(state);
    patchRuntime(state);
  }

  // ------------------------------------------------------------------ interactions

  function handleSendProgress(p: SendProgressEvent): void {
    sendProgress = p && p.visible ? p : null;
  }

  async function handleOpenDir(btn: HTMLButtonElement): Promise<void> {
    if (btn.disabled) return;
    const pageBody = pageBodyEl();
    const errEl = pageBody?.querySelector<HTMLElement>("[data-dir-error]") ?? null;
    if (errEl) {
      errEl.textContent = "";
      errEl.hidden = true;
    }
    btn.disabled = true;
    btn.setAttribute("aria-busy", "true");
    try {
      const kind = (btn.dataset.kind as OpenDirKind | undefined) ?? "received";
      await backend.openDir(kind);
    } catch (err) {
      if (errEl) {
        errEl.textContent = describeOpenError(err, "打开接收目录");
        errEl.hidden = false;
        if (dirErrorTimer !== undefined) window.clearTimeout(dirErrorTimer);
        dirErrorTimer = window.setTimeout(() => {
          errEl.textContent = "";
          errEl.hidden = true;
        }, 8000);
      }
    } finally {
      btn.disabled = false;
      btn.removeAttribute("aria-busy");
    }
  }

  async function handleOpenNotify(btn: HTMLButtonElement): Promise<void> {
    if (btn.disabled) return;
    btn.disabled = true;
    notifyError = null;
    let st = store.getState();
    if (st.view) patchDerived(st);
    try {
      await backend.openNotificationSettings();
    } catch (err) {
      notifyError = describeOpenError(err, "打开系统通知设置");
      st = store.getState();
      if (st.view) patchDerived(st);
    } finally {
      btn.disabled = false;
    }
  }

  // ---------------- restore-defaults dialog ----------------

  function closeResetDialog(refocus: boolean): void {
    if (!dialogEl) return;
    dialogEl.remove();
    dialogEl = null;
    dialogBusy = false;
    resetHadFailure = false;
    const trigger = dialogTrigger;
    dialogTrigger = null;
    if (refocus && trigger && trigger.isConnected) trigger.focus();
  }

  function cancelResetDialog(): void {
    if (dialogBusy) return;
    if (resetHadFailure) {
      resetHadFailure = false;
      store.clearFailure();
    }
    closeResetDialog(true);
  }

  function onDialogKeydown(ev: KeyboardEvent): void {
    if (!dialogEl) return;
    if (ev.key === "Escape") {
      ev.preventDefault();
      ev.stopPropagation();
      cancelResetDialog();
      return;
    }
    if (ev.key === "Tab") {
      const focusables = Array.from(dialogEl.querySelectorAll<HTMLElement>("button:not([disabled])")).filter(
        (el) => !el.hidden,
      );
      if (focusables.length === 0) {
        ev.preventDefault();
        return;
      }
      const first = focusables[0];
      const last = focusables[focusables.length - 1];
      const active = document.activeElement;
      if (ev.shiftKey) {
        if (active === first || !dialogEl.contains(active)) {
          ev.preventDefault();
          last.focus();
        }
      } else if (active === last || !dialogEl.contains(active)) {
        ev.preventDefault();
        first.focus();
      }
    }
  }

  async function confirmResetDialog(): Promise<void> {
    if (!dialogEl || dialogBusy) return;
    dialogBusy = true;
    const confirmBtn = dialogEl.querySelector<HTMLButtonElement>('[data-dialog="confirm"]');
    const cancelBtn = dialogEl.querySelector<HTMLButtonElement>('[data-dialog="cancel"]');
    const errorEl = dialogEl.querySelector<HTMLElement>("[data-dialog-error]");
    if (confirmBtn) {
      confirmBtn.disabled = true;
      confirmBtn.textContent = "正在恢复…";
    }
    if (cancelBtn) cancelBtn.disabled = true;
    if (errorEl) {
      errorEl.hidden = true;
      errorEl.textContent = "";
    }
    const res = await store.restoreDefaults();
    if (!dialogEl) return;
    dialogBusy = false;
    if (confirmBtn) confirmBtn.disabled = false;
    if (cancelBtn) cancelBtn.disabled = false;
    if (res.ok) {
      closeResetDialog(true);
      return;
    }
    resetHadFailure = true;
    if (confirmBtn) {
      confirmBtn.textContent = "重试";
      confirmBtn.focus();
    }
    if (errorEl) {
      const superseded = res.error?.code === "superseded";
      const m = (res.error?.message ?? "未知错误").replace(/[。.\s]+$/, "");
      errorEl.textContent = superseded
        ? "设置刚刚在别处更新，当前显示的是最新值；没有应用默认值，请确认后再点一次「重试」。"
        : `恢复默认失败：${m}。已回滚，没有应用任何更改。`;
      errorEl.hidden = false;
    }
  }

  function openResetDialog(): void {
    if (dialogEl || !shell) return;
    // Remember what to focus after closing. Programmatic/mouse activation may leave
    // focus on <body>, in which case the "恢复默认" trigger is the sensible target.
    const active = document.activeElement;
    dialogTrigger =
      active instanceof HTMLElement && active !== document.body && active !== document.documentElement
        ? active
        : shell.querySelector<HTMLElement>('[data-testid="btn-restore-defaults"]');
    resetHadFailure = false;
    dialogBusy = false;
    const backdrop = document.createElement("div");
    backdrop.className = "dialog-backdrop";
    backdrop.dataset.testid = "restore-dialog-backdrop";
    backdrop.innerHTML = `
      <div class="dialog" role="dialog" aria-modal="true" aria-labelledby="restore-title" aria-describedby="restore-desc" data-testid="restore-dialog">
        <div class="dialog-head">
          <span class="dialog-ico" aria-hidden="true">${icon("i-refresh")}</span>
          <h2 id="restore-title">恢复默认设置？</h2>
        </div>
        <p id="restore-desc">发送端与接收端的设置都会还原为默认值，工作模式也会切回「接收端」。</p>
        <p class="dialog-detail">还原后会立即保存；如果保存失败，会回滚并保留你现在的设置。</p>
        <div class="dialog-error" role="alert" data-dialog-error hidden></div>
        <div class="dialog-actions">
          <button class="btn btn-secondary" type="button" data-dialog="cancel" data-testid="restore-cancel">取消</button>
          <button class="btn btn-danger-solid" type="button" data-dialog="confirm" data-testid="restore-confirm">恢复默认</button>
        </div>
      </div>`;
    shell.appendChild(backdrop);
    dialogEl = backdrop;
    backdrop.addEventListener("click", (ev) => {
      const t = ev.target as HTMLElement | null;
      const btn = t?.closest<HTMLElement>("[data-dialog]");
      if (!btn) {
        if (t === backdrop) cancelResetDialog();
        return;
      }
      if (btn.dataset.dialog === "cancel") cancelResetDialog();
      else if (btn.dataset.dialog === "confirm") void confirmResetDialog();
    });
    backdrop.addEventListener("keydown", onDialogKeydown);
    const cancelBtn = backdrop.querySelector<HTMLButtonElement>('[data-dialog="cancel"]');
    cancelBtn?.focus();
  }

  // ---------------- delegated events ----------------

  function bindEvents(): void {
    if (!shell) return;
    const root = shell;

    root.addEventListener("change", (ev) => {
      const t = ev.target;
      if (t instanceof HTMLInputElement && t.type === "checkbox" && t.dataset.setting) {
        store.setField(t.dataset.setting as keyof Settings, t.checked);
        return;
      }
    });

    root.addEventListener("input", (ev) => {
      const t = ev.target;
      if (!(t instanceof HTMLInputElement) || !t.dataset.num) return;
      const field = t.dataset.num as NumericField;
      const parsed = parseNumeric(field, t.value);
      if (!parsed.ok) {
        // empty / malformed / out of range / still being typed: local red only, never saved.
        localNumErrors.set(field, parsed.message);
        patchErrors(store.getState());
        return;
      }
      localNumErrors.delete(field);
      const state = store.getState();
      if (!state.view) return;
      const mapping = numericToSetting(field, parsed.value);
      t.dataset.synced = t.value;
      const changed = store.setField(mapping.key, mapping.value);
      if (!changed) {
        // same value as the form already has (e.g. "090" → 90): just refresh the visuals.
        const now = store.getState();
        syncNumberText(t, field, now);
        patchErrors(now);
      }
    });

    root.addEventListener("focusout", (ev) => {
      const t = ev.target;
      if (!(t instanceof HTMLInputElement) || !t.dataset.num) return;
      const field = t.dataset.num as NumericField;
      const state = store.getState();
      if (!state.view) return;
      // blur always refills from the trusted (authoritative-or-pending) value.
      localNumErrors.delete(field);
      syncNumberText(t, field, state);
      patchErrors(state);
    });

    root.addEventListener("keydown", (ev) => {
      const t = ev.target;
      if (!(t instanceof HTMLInputElement) || !t.dataset.num) return;
      const field = t.dataset.num as NumericField;
      const state = store.getState();
      if (!state.view) return;
      if (ev.key === "Enter") {
        ev.preventDefault();
        const parsed = parseNumeric(field, t.value);
        if (!parsed.ok) {
          // keep focus and the red hint so the user can fix the value.
          localNumErrors.set(field, parsed.message);
          patchErrors(state);
          return;
        }
        localNumErrors.delete(field);
        const mapping = numericToSetting(field, parsed.value);
        t.dataset.synced = t.value;
        const changed = store.setField(mapping.key, mapping.value);
        if (!changed) {
          const now = store.getState();
          syncNumberText(t, field, now);
          patchErrors(now);
        }
      } else if (ev.key === "Escape") {
        ev.preventDefault();
        localNumErrors.delete(field);
        syncNumberText(t, field, state);
        patchErrors(state);
      }
    });

    root.addEventListener("keydown", (ev) => {
      const option = (ev.target as HTMLElement | null)?.closest<HTMLButtonElement>(".retention-option");
      if (!option) return;
      const options = Array.from(option.parentElement?.querySelectorAll<HTMLButtonElement>(".retention-option") ?? []);
      const current = options.indexOf(option);
      if (current < 0) return;
      let next: number | null = null;
      if (ev.key === "ArrowDown") next = (current + 1) % options.length;
      else if (ev.key === "ArrowUp") next = (current - 1 + options.length) % options.length;
      else if (ev.key === "Home") next = 0;
      else if (ev.key === "End") next = options.length - 1;
      if (next !== null) {
        ev.preventDefault();
        options[next]?.focus();
      }
    });

    root.addEventListener("click", (ev) => {
      const t = ev.target as HTMLElement | null;
      if (!t) return;
      const actionEl = t.closest<HTMLElement>("[data-action]");
      if (actionEl) {
        const action = actionEl.dataset.action;
        if (action === "retry-save") {
          store.retry();
          return;
        }
        if (action === "reset-defaults") {
          openResetDialog();
          return;
        }
        if (action === "open-dir") {
          if (actionEl instanceof HTMLButtonElement) void handleOpenDir(actionEl);
          return;
        }
        if (action === "open-notification-settings") {
          if (actionEl instanceof HTMLButtonElement) void handleOpenNotify(actionEl);
          return;
        }
        if (action === "recent-paste") {
          const id = actionEl.dataset.id;
          if (id && actionEl instanceof HTMLButtonElement && !actionEl.disabled) {
            actionEl.disabled = true;
            void backend.pasteReceived(id).catch(() => false).finally(() => {
              actionEl.disabled = false;
            });
          }
          return;
        }
        if (action === "recent-open") {
          const id = actionEl.dataset.id;
          if (id && actionEl instanceof HTMLButtonElement && !actionEl.disabled) {
            actionEl.disabled = true;
            void backend.openReceived(id).catch(() => undefined).finally(() => {
              actionEl.disabled = false;
            });
          }
          return;
        }
      }
      const retentionOption = t.closest<HTMLButtonElement>(".retention-option[data-retention-days]");
      if (retentionOption) {
        const picker = retentionOption.closest<HTMLDetailsElement>("[data-retention-picker]");
        if (picker) {
          picker.open = false;
          picker.querySelector<HTMLElement>("summary")?.focus();
        }
        const days = parseRetention(retentionOption.dataset.retentionDays ?? "");
        if (days !== null) store.setField("receiveRetentionDays", days);
        return;
      }
      const option = t.closest<HTMLButtonElement>(".direction-option[data-mode]");
      if (option) {
        const mode = option.dataset.mode;
        const picker = option.closest<HTMLDetailsElement>("[data-direction-picker]");
        if (picker) picker.open = false;
        if (mode === "sender" || mode === "receiver") store.setField("mode", mode);
      }
    });
  }

  app.addEventListener("click", (ev) => {
    const t = ev.target as HTMLElement | null;
    const choice = t?.closest<HTMLButtonElement>("[data-firstrun-mode]");
    if (!choice || firstRunBusy) return;
    const mode = choice.dataset.firstrunMode;
    if (mode !== "sender" && mode !== "receiver") return;
    firstRunBusy = true;
    for (const btn of Array.from(app.querySelectorAll<HTMLButtonElement>("[data-firstrun-mode]"))) btn.disabled = true;
    choice.setAttribute("aria-busy", "true");
    void backend.completeFirstRun(mode).catch((err) => {
      const errorEl = app.querySelector<HTMLElement>("[data-firstrun-error]");
      if (errorEl) {
        errorEl.textContent = `没能保存选择：${errorMessage(err)}。请再试一次。`;
        errorEl.hidden = false;
      }
      for (const btn of Array.from(app.querySelectorAll<HTMLButtonElement>("[data-firstrun-mode]"))) btn.disabled = false;
      choice.removeAttribute("aria-busy");
    }).finally(() => {
      firstRunBusy = false;
    });
  });

  async function handleSettingsFocus(focus: string): Promise<void> {
    if (!focus) return;
    if (focus === "maxAutoPackMegabytes") {
      if (store.getState().form.mode !== "sender") store.setField("mode", "sender");
      window.setTimeout(() => {
        const input = shell?.querySelector<HTMLInputElement>("#send-max-mb");
        input?.focus();
        input?.select();
      }, 80);
      return;
    }
    window.setTimeout(() => {
      const picker = shell?.querySelector<HTMLDetailsElement>("[data-direction-picker]");
      if (picker) {
        picker.open = true;
        picker.querySelector<HTMLButtonElement>(`[data-mode="${focus === "sender" ? "sender" : "receiver"}"]`)?.focus();
      }
    }, 60);
  }

  // ------------------------------------------------------------------ boot

  function showBootError(message: string): void {
    app.innerHTML = `<div class="boot" role="alert" data-testid="boot-error"><strong>无法载入设置</strong><p data-boot-message></p><div class="boot-actions"><button type="button" class="btn btn-secondary" data-testid="boot-retry">重试</button></div></div>`;
    const msgEl = $("[data-boot-message]", app);
    if (msgEl) msgEl.textContent = `请稍后重试；如果问题持续，请查看日志了解原因。（${message}）`;
    const retry = $<HTMLButtonElement>('[data-testid="boot-retry"]', app);
    if (retry) {
      retry.addEventListener("click", () => void boot(), { once: true });
      retry.focus();
    }
  }

  async function boot(): Promise<void> {
    app.innerHTML = `<div class="boot" role="status" aria-live="polite" data-testid="boot-loading"><strong>剪贴桥</strong><p>正在载入设置…</p></div>`;
    try {
      await store.init();
    } catch (err) {
      showBootError(errorMessage(err));
      return;
    }
    if (!storeSubscribed) {
      store.subscribe((state, reason) => render(state, reason));
      storeSubscribed = true;
    }
    app.dataset.screen = "";
    render(store.getState(), "mount");
    backend.emitReady("settings");
  }

  // Listeners first (store buffers events that arrive before init resolves).
  document.addEventListener("click", (ev) => {
    const target = ev.target as Element | null;
    if (!target?.closest("[data-direction-picker]")) {
      const picker = shell?.querySelector<HTMLDetailsElement>("[data-direction-picker]");
      if (picker?.open) picker.open = false;
    }
    if (!target?.closest("[data-retention-picker]")) {
      const picker = shell?.querySelector<HTMLDetailsElement>("[data-retention-picker]");
      if (picker?.open) picker.open = false;
    }
  });
  document.addEventListener("keydown", (ev) => {
    if (ev.key !== "Escape") return;
    const picker = shell?.querySelector<HTMLDetailsElement>("[data-direction-picker]");
    if (picker?.open) {
      picker.open = false;
      picker.querySelector<HTMLElement>("summary")?.focus();
    }
    const retentionPicker = shell?.querySelector<HTMLDetailsElement>("[data-retention-picker]");
    if (retentionPicker?.open) {
      retentionPicker.open = false;
      retentionPicker.querySelector<HTMLElement>("summary")?.focus();
    }
  });

  const subscribed = await Promise.allSettled([
    backend.onSettings((v) => store.handleSettingsEvent(v)),
    backend.onState((v) => {
      if (!v.sending) sendProgress = null;
      store.handleRuntimeState(v);
    }),
    backend.onSendProgress((p) => handleSendProgress(p)),
    backend.onSettingsFocus((focus) => void handleSettingsFocus(focus)),
  ]);
  for (const r of subscribed) {
    if (r.status === "rejected") console.warn("[clipboard-tool] failed to subscribe to backend event", r.reason);
  }

  // Re-sync when the window regains focus / becomes visible again.
  let lastSync = 0;
  const softSync = (): void => {
    const now = Date.now();
    if (now - lastSync < 350) return;
    lastSync = now;
    if (store.getState().initialized) void store.syncFromBackend();
  };
  window.addEventListener("focus", softSync);
  document.addEventListener("visibilitychange", () => {
    if (document.visibilityState === "visible") softSync();
  });

  // Relative ages ("刚刚", "2 分钟前") keep moving while the window stays open.
  window.setInterval(() => {
    if (document.hidden || recentEntries.length === 0) return;
    const extra = Math.floor((Date.now() - recentSyncedAt) / 1000);
    if (extra <= 0) return;
    paintRecent(recentEntries.map((row) => ({ ...row, ageSeconds: row.ageSeconds + extra })));
  }, 15000);

  await boot();
}
