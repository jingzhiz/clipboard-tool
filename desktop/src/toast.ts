/**
 * Toast bubble window (412×116 transparent, borderless, click-through).
 * Rust owns visibility; this module renders exactly one `toast` payload at a time:
 *   {token, kind:"sender"|"receiver", level:"info"|"success"|"warn"|"error", text, durationMs}
 *
 * `text` is ONE plain single-line string from the engine (APP_IPC: no newlines; it may use
 * a full-width "｜" / ASCII "|" separator). We never split on newlines: segments separated
 * by "｜" become the bold title (first) and one wrapping body paragraph (rest); a string
 * without a separator is shown whole as the title. `kind` picks the meta line + dot colour,
 * `level` the icon / palette / ARIA role.
 */
import { getBackend, isTauri } from "./ipc";
import type { ToastEvent, ToastKind, ToastLevel } from "./types";
import { $, icon, richText, type IconName } from "./dom";

const LEVELS: Record<ToastLevel, { cls: string; icon: IconName; role: "status" | "alert" }> = {
  info: { cls: "toast--info", icon: "i-info", role: "status" },
  success: { cls: "toast--success", icon: "i-check", role: "status" },
  warn: { cls: "toast--warning", icon: "i-alert", role: "alert" },
  error: { cls: "toast--error", icon: "i-alert", role: "alert" },
};

function normalizeLevel(raw: unknown): ToastLevel {
  if (raw === "success" || raw === "warn" || raw === "error" || raw === "info") return raw;
  if (raw === "warning") return "warn";
  return "info";
}

/** Browser preview placeholders (one per visual state; 真实一次只显示一条). */
export const TOAST_DEMOS: Record<string, ToastEvent> = {
  success: {
    token: 0,
    kind: "sender",
    level: "success",
    durationMs: 5000,
    text: "已打包：设计稿-首页.png｜信封 286 KB（按字符）｜Ctrl+V 粘进跨网通道",
  },
  info: {
    token: 0,
    kind: "sender",
    level: "info",
    durationMs: 6000,
    text: "分块发送完成｜「产品演示.mp4」共 18 块｜内网若提示缺块，右键托盘 →“重发上一个文件”",
  },
  warning: {
    token: 0,
    kind: "sender",
    level: "warn",
    durationMs: 6000,
    text: "发送已中断｜检测到新的复制操作（「产品演示.mp4」已发 7/18 块）｜需要时右键托盘 →“重发上一个文件”",
  },
  receive: {
    token: 0,
    kind: "receiver",
    level: "success",
    durationMs: 4000,
    text: "已收到 产品演示.mp4｜12.4 MB｜剪贴板已还原，直接 Ctrl+V 粘贴",
  },
  error: {
    token: 0,
    kind: "receiver",
    level: "error",
    durationMs: 6000,
    text: "接收失败｜信封校验失败，没有写入接收目录。请让对方重发上一个文件。",
  },
};

/**
 * Engine toasts are a single plain line that may use "｜" as a separator:
 *   "已打包：设计稿-首页.png｜信封 286 KB（按字符）｜Ctrl+V 粘进跨网通道"
 * First segment = bold title, the remainder = one wrapping body paragraph.
 * No separator → the whole string is the title (wrapped, clamped by CSS).
 */
export function splitToastText(text: string): { title: string; body: string } {
  const raw = String(text ?? "").replace(/\r?\n+/g, " ").trim();
  if (raw.length === 0) return { title: "剪贴桥", body: "" };
  const segments = raw.split(/\s*[｜|]\s*/).map((s) => s.trim()).filter((s) => s.length > 0);
  if (segments.length <= 1) return { title: raw, body: "" };
  return { title: segments[0], body: segments.slice(1).join("｜") };
}

export async function mountToast(app: HTMLElement): Promise<void> {
  const backend = getBackend();
  app.innerHTML = `
    <div class="overlay-root">
      <div class="toast" role="status" aria-live="polite" data-testid="toast" hidden>
        <span class="toast-icon" aria-hidden="true"><svg class="icon"><use data-toast-icon href="#i-check"></use></svg></span>
        <div class="toast-content">
          <div class="toast-meta"><span class="toast-meta-dot" data-toast-dot></span><span data-toast-meta data-testid="toast-meta"></span></div>
          <strong class="toast-title" data-toast-title data-testid="toast-title"></strong>
          <div class="toast-bodies" data-toast-bodies data-testid="toast-text"></div>
        </div>
        <button class="toast-close" type="button" tabindex="-1" aria-label="关闭通知" data-testid="btn-dismiss-toast">${icon("i-x")}</button>
      </div>
    </div>`;

  const toast = $<HTMLElement>('[data-testid="toast"]', app);
  const closeBtn = $<HTMLButtonElement>('[data-testid="btn-dismiss-toast"]', app);
  if (!toast || !closeBtn) throw new Error("通知气泡模板加载失败");
  const iconUse = toast.querySelector<SVGUseElement>("[data-toast-icon]");
  const dotEl = toast.querySelector<HTMLElement>("[data-toast-dot]");
  const metaEl = $("[data-toast-meta]", toast);
  const titleEl = $("[data-toast-title]", toast);
  const bodiesEl = $("[data-toast-bodies]", toast);

  let hideTimer: number | undefined;
  let leaveTimer: number | undefined;
  let current: ToastEvent | null = null;

  function clearTimers(): void {
    if (hideTimer !== undefined) {
      window.clearTimeout(hideTimer);
      hideTimer = undefined;
    }
    if (leaveTimer !== undefined) {
      window.clearTimeout(leaveTimer);
      leaveTimer = undefined;
    }
  }

  function hideAnimated(): void {
    if (toast!.hidden) return;
    clearTimers();
    toast!.classList.add("is-leaving");
    leaveTimer = window.setTimeout(() => {
      toast!.hidden = true;
      toast!.classList.remove("is-leaving");
      current = null;
      leaveTimer = undefined;
    }, 180);
  }

  function show(ev: ToastEvent, opts: { autoHide: boolean }): void {
    clearTimers();
    current = { ...ev };
    const level = normalizeLevel(ev.level);
    const conf = LEVELS[level];
    const kind: ToastKind = ev.kind === "receiver" ? "receiver" : "sender";

    toast!.className = `toast ${conf.cls}`;
    toast!.setAttribute("role", conf.role);
    toast!.setAttribute("aria-live", conf.role === "alert" ? "assertive" : "polite");
    toast!.dataset.level = level;
    toast!.dataset.kind = kind;
    toast!.dataset.token = String(ev.token ?? 0);
    iconUse?.setAttribute("href", `#${conf.icon}`);
    dotEl?.classList.toggle("toast-meta-dot--sender", kind === "sender");
    if (metaEl) metaEl.textContent = kind === "sender" ? "剪贴桥 · 发送端（外网）" : "剪贴桥 · 接收端（内网）";
    const { title, body } = splitToastText(ev.text);
    if (titleEl) titleEl.innerHTML = richText(title);
    if (bodiesEl) bodiesEl.innerHTML = body ? `<p class="toast-body">${richText(body)}</p>` : "";
    toast!.classList.toggle("toast--title-only", body.length === 0);

    toast!.hidden = false;
    // restart the entrance animation when a new toast replaces the previous one
    toast!.style.animation = "none";
    void toast!.offsetWidth;
    toast!.style.animation = "";

    if (opts.autoHide) {
      const ms = Number.isFinite(ev.durationMs) && ev.durationMs > 0 ? Math.max(400, ev.durationMs) : 5000;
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

  await backend.onToast((ev) => {
    if (!ev) return;
    // In Tauri the Rust side hides the window after durationMs; in the mock we animate out ourselves.
    show(ev, { autoHide: !isTauri });
  });
  backend.emitReady("toast");

  if (!isTauri) {
    const raw = new URLSearchParams(location.search).get("state") ?? "";
    const key = raw === "warn" ? "warning" : raw;
    const demo = TOAST_DEMOS[key] ?? TOAST_DEMOS.success;
    show(demo, { autoHide: false });
  }
}
