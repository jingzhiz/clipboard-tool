/**
 * Feedback toast (V3): one compact, branded-by-colour surface for sender/receiver states.
 * Rust owns window visibility/deadlines and replaces in place when `update` is true.
 * No brand name, endpoint label, legacy meta line, or signature lives in this window.
 */
import { getBackend, isTauri } from "./ipc";
import type { ToastEvent, ToastEventAction, ToastLevel, ToastVariant } from "./types";
import { $, escapeHtml, icon, richText, type IconName } from "./dom";

const VARIANTS: Record<ToastVariant, { cls: string; icon: IconName; role: "status" | "alert" }> = {
  info: { cls: "", icon: "i-info", role: "status" },
  loading: { cls: "toast--loading toast--progress", icon: "i-refresh", role: "status" },
  prepared: { cls: "toast--prepared", icon: "i-check", role: "status" },
  progress: { cls: "toast--progress-panel", icon: "i-layers", role: "status" },
  stopped: { cls: "toast--danger", icon: "i-alert", role: "alert" },
  warning: { cls: "toast--warning", icon: "i-alert", role: "alert" },
  success: { cls: "toast--success", icon: "i-check", role: "status" },
};

function demo(patch: Partial<ToastEvent>): ToastEvent {
  return {
    token: 0,
    kind: "sender",
    level: "info",
    variant: "info",
    title: "提示",
    body: "",
    note: "",
    action: null,
    durationMs: 5000,
    ...patch,
  };
}

/** Browser preview placeholders, one per V3 feedback state. */
export const TOAST_DEMOS: Record<string, ToastEvent> = {
  loading: demo({
    kind: "sender", level: "info", variant: "loading",
    title: "正在准备「产品演示.mp4」", body: "不影响本机粘贴，准备好会提示你。",
  }),
  prepared: demo({
    kind: "sender", level: "success", variant: "prepared",
    title: "「设计稿.zip」已准备好", body: "已放入剪贴板，等待通道同步；本机粘贴仍是原文件。",
  }),
  progress: demo({
    kind: "sender", level: "info", variant: "progress",
    title: "正在准备「产品演示.mp4」", body: "本机仍可照常粘贴。",
    index: 3, total: 8, note: "完成前请先不要复制新内容。",
    action: { action: "stop-sending", label: "停止发送", target: "" },
  }),
  stopped: demo({
    kind: "sender", level: "error", variant: "stopped",
    title: "分块已停止", body: "「产品演示.mp4」只准备了 3/8 块，可能缺块。请重新复制该文件再发。",
  }),
  warning: demo({
    kind: "sender", level: "warn", variant: "warning",
    title: "文件太大，未准备跨网内容",
    body: "「release.zip」292 MB，超过 50 MB 上限。本机仍可粘贴原文件。",
    action: { action: "open-settings", label: "调整上限", target: "maxAutoPackMegabytes" },
  }),
  receive: demo({
    kind: "receiver", level: "success", variant: "success",
    title: "已收到「产品演示.mp4」", body: "已放进剪贴板，直接粘贴。",
  }),
  "receive-blocked": demo({
    kind: "receiver", level: "warn", variant: "warning",
    title: "已保存，未写回剪贴板",
    body: "「安装工具.exe」含可执行文件，已存入接收目录。",
    action: { action: "open-position", label: "打开位置", target: "demo-id" },
  }),
  replay: demo({
    kind: "receiver", level: "success", variant: "success",
    title: "已重新放入剪贴板", body: "「设计稿.zip」可以直接粘贴。",
  }),
  error: demo({
    kind: "receiver", level: "error", variant: "stopped",
    title: "接收失败", body: "信封校验失败，没有写入接收目录。",
  }),
};

function normalizeVariant(ev: ToastEvent): ToastVariant {
  const v = String(ev.variant ?? "");
  if (v in VARIANTS) return v as ToastVariant;
  if (ev.level === "error") return "stopped";
  if (ev.level === "warn") return "warning";
  if (ev.level === "success") return "success";
  return "info";
}

function levelOf(variant: ToastVariant, raw: unknown): ToastLevel {
  if (raw === "success" || raw === "warn" || raw === "error" || raw === "info") return raw;
  if (variant === "stopped") return "error";
  if (variant === "warning") return "warn";
  if (variant === "prepared" || variant === "success") return "success";
  return "info";
}

export async function mountToast(app: HTMLElement): Promise<void> {
  const backend = getBackend();
  app.innerHTML = `
    <div class="overlay-root">
      <div class="toast" role="status" aria-live="polite" data-testid="toast" hidden>
        <span class="toast-icon" aria-hidden="true"><svg class="icon"><use data-toast-icon href="#i-check"></use></svg></span>
        <div class="toast-content">
          <div class="toast-head"><strong class="toast-title" data-toast-title data-testid="toast-title"></strong><span class="send-count" data-toast-count hidden></span></div>
          <p class="toast-body" data-toast-body data-testid="toast-text"></p>
          <div class="toast-progress" data-toast-progress aria-hidden="true" hidden><span></span></div>
          <div class="send-meter" data-send-meter role="progressbar" hidden><span data-send-bar></span></div>
          <p class="send-note" data-send-note hidden>${icon("i-info")}<span data-send-note-text></span></p>
          <div class="toast-action-row" data-toast-actions hidden><button class="toast-link-btn" type="button" tabindex="-1" data-toast-action></button></div>
        </div>
        <button class="toast-close" type="button" tabindex="-1" aria-label="关闭通知" data-testid="btn-dismiss-toast">${icon("i-x")}</button>
      </div>
    </div>`;

  const toast = $<HTMLElement>('[data-testid="toast"]', app);
  const closeBtn = $<HTMLButtonElement>('[data-testid="btn-dismiss-toast"]', app);
  if (!toast || !closeBtn) throw new Error("通知气泡模板加载失败");
  const iconUse = toast.querySelector<SVGUseElement>("[data-toast-icon]");
  const titleEl = $<HTMLElement>("[data-toast-title]", toast);
  const bodyEl = $<HTMLElement>("[data-toast-body]", toast);
  const countEl = $<HTMLElement>("[data-toast-count]", toast);
  const progressEl = $<HTMLElement>("[data-toast-progress]", toast);
  const meterEl = $<HTMLElement>("[data-send-meter]", toast);
  const barEl = $<HTMLElement>("[data-send-bar]", toast);
  const noteEl = $<HTMLElement>("[data-send-note]", toast);
  const noteTextEl = $<HTMLElement>("[data-send-note-text]", toast);
  const actionsEl = $<HTMLElement>("[data-toast-actions]", toast);
  const actionBtn = $<HTMLButtonElement>("[data-toast-action]", toast);

  let hideTimer: number | undefined;
  let leaveTimer: number | undefined;
  let current: ToastEvent | null = null;
  let renderedToken: number | null = null;

  function clearTimers(): void {
    if (hideTimer !== undefined) window.clearTimeout(hideTimer);
    if (leaveTimer !== undefined) window.clearTimeout(leaveTimer);
    hideTimer = undefined;
    leaveTimer = undefined;
  }

  function hideAnimated(): void {
    if (toast!.hidden) return;
    clearTimers();
    toast!.classList.add("is-leaving");
    leaveTimer = window.setTimeout(() => {
      toast!.hidden = true;
      toast!.classList.remove("is-leaving");
      current = null;
      renderedToken = null;
      leaveTimer = undefined;
    }, 180);
  }

  function show(ev: ToastEvent, opts: { autoHide: boolean }): void {
    clearTimers();
    const updating = ev.update === true && renderedToken !== null && renderedToken === ev.token && !toast!.hidden;
    current = { ...ev };
    const variant = normalizeVariant(ev);
    const conf = VARIANTS[variant];
    const level = levelOf(variant, ev.level);
    const kind = ev.kind === "receiver" ? "receiver" : "sender";

    toast!.className = `toast ${variant === "stopped" ? "toast--danger toast--error" : ""} ${conf.cls} ${level === "warn" ? "toast--warning" : ""}`.replace(/\s+/g, " ").trim();
    if (variant === "warning") toast!.classList.add("toast--warning");
    toast!.setAttribute("role", conf.role);
    toast!.setAttribute("aria-live", conf.role === "alert" ? "assertive" : "polite");
    toast!.dataset.level = level;
    toast!.dataset.kind = kind;
    toast!.dataset.variant = variant;
    toast!.dataset.token = String(ev.token ?? 0);
    iconUse?.setAttribute("href", `#${conf.icon}`);

    if (titleEl) titleEl.innerHTML = richText(ev.title ?? "");
    if (bodyEl) {
      bodyEl.innerHTML = richText(ev.body ?? "");
      bodyEl.hidden = !(ev.body ?? "").trim();
    }

    const isProgress = variant === "progress";
    const hasCount = isProgress && typeof ev.index === "number" && typeof ev.total === "number" && ev.total > 0;
    if (countEl) {
      countEl.hidden = !hasCount;
      countEl.textContent = hasCount ? `${ev.index} / ${ev.total} 块` : "";
    }
    if (progressEl) progressEl.hidden = variant !== "loading";
    if (meterEl) {
      meterEl.hidden = !isProgress;
      if (isProgress) {
        const total = Math.max(1, Number(ev.total) || 1);
        const idx = Math.max(0, Math.min(total, Number(ev.index) || 0));
        meterEl.setAttribute("aria-valuemin", "0");
        meterEl.setAttribute("aria-valuemax", String(total));
        meterEl.setAttribute("aria-valuenow", String(idx));
        meterEl.setAttribute("aria-label", `已准备 ${idx} 块，共 ${total} 块`);
        if (barEl) barEl.style.width = `${Math.max(4, (idx / total) * 100)}%`;
      }
    }
    if (noteEl && noteTextEl) {
      noteEl.hidden = !isProgress || !(ev.note ?? "").trim();
      noteTextEl.textContent = ev.note ?? "";
    }
    const action = ev.action ?? null;
    if (actionsEl && actionBtn) {
      actionsEl.hidden = !action;
      if (action) {
        actionBtn.dataset.action = action.action;
        actionBtn.innerHTML = `${action.action === "open-position" ? icon("i-folder") : ""}${escapeHtml(action.label)}`;
        actionBtn.setAttribute("aria-label", action.label);
      }
    }

    toast!.hidden = false;
    renderedToken = ev.update && updating ? renderedToken : (ev.token ?? 0);
    if (!updating) {
      toast!.style.animation = "none";
      void toast!.offsetWidth;
      toast!.style.animation = "";
    }
    if (isTauri) {
      // The Rust window starts at 116px. Let content define its real height and keep the
      // bottom edge pinned; allows the split-send panel and the one-action warning rows.
      requestAnimationFrame(() => {
        if (toast!.hidden) return;
        // offsetHeight includes the 1px top and bottom borders (scrollHeight does not),
        // and is unaffected by the entrance transform. Rust adds the transparent shadow pad.
        const height = toast!.offsetHeight;
        if (height > 0) void backend.resizeToast(height).catch(() => undefined);
      });
    }

    if (opts.autoHide) {
      const ms = Number.isFinite(ev.durationMs) && ev.durationMs > 0 ? Math.max(150, ev.durationMs) : 5000;
      hideTimer = window.setTimeout(() => {
        hideTimer = undefined;
        hideAnimated();
      }, ms);
    }
  }

  closeBtn.addEventListener("click", () => {
    const shown = current;
    if (!shown) return;
    if (isTauri) {
      void backend.dismissToast(shown.token).catch((err) => console.warn("[clipboard-tool] dismiss_toast failed", err));
    } else {
      hideAnimated();
    }
  });

  actionBtn?.addEventListener("click", async () => {
    const shown = current;
    const action: ToastEventAction | null = shown?.action ?? null;
    if (!shown || !action) return;
    actionBtn.disabled = true;
    try {
      if (action.action === "stop-sending") await backend.stopSending();
      else if (action.action === "open-settings") {
        await backend.openSettings(action.target || "maxAutoPackMegabytes");
        await backend.dismissToast(shown.token);
      } else if (action.action === "open-position") {
        await backend.openReceived(action.target || undefined);
        await backend.dismissToast(shown.token);
      } else if (action.action === "paste-received") await backend.pasteReceived(action.target);
    } catch (err) {
      console.warn("[clipboard-tool] toast action failed", err);
    } finally {
      actionBtn.disabled = false;
    }
  });

  await backend.onToast((ev) => {
    if (!ev) return;
    show(ev, { autoHide: !isTauri });
  });
  backend.emitReady("toast");

  if (!isTauri) {
    const raw = new URLSearchParams(location.search).get("state") ?? "";
    const demoEvent = TOAST_DEMOS[raw] ?? TOAST_DEMOS.prepared;
    show(demoEvent, { autoHide: false });
  }
}
