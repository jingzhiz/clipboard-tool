import type { WindowKind } from "./types";

export type IconName =
  | "i-upload"
  | "i-download"
  | "i-layers"
  | "i-sliders"
  | "i-info"
  | "i-bell"
  | "i-check"
  | "i-refresh"
  | "i-chevron"
  | "i-folder"
  | "i-shield"
  | "i-clipboard"
  | "i-file"
  | "i-image"
  | "i-alert"
  | "i-x"
  | "i-clock"
  | "i-copy";

export function icon(name: IconName, cls = ""): string {
  return `<svg class="icon${cls ? " " + cls : ""}" aria-hidden="true"><use href="#${name}"></use></svg>`;
}

export function $<T extends HTMLElement = HTMLElement>(selector: string, root: ParentNode = document): T | null {
  return root.querySelector<T>(selector);
}

export function escapeHtml(text: string): string {
  return String(text).replace(/[&<>"']/g, (ch) => {
    switch (ch) {
      case "&":
        return "&amp;";
      case "<":
        return "&lt;";
      case ">":
        return "&gt;";
      case '"':
        return "&quot;";
      default:
        return "&#39;";
    }
  });
}

/**
 * Escape untrusted text, then wrap paste shortcuts in <kbd> (prototype style).
 * Only the fixed shortcut tokens are turned into markup.
 */
export function richText(text: string): string {
  return escapeHtml(text).replace(/Ctrl\s*\+\s*[VC]|⌘\s*[VC]/g, (m) => `<kbd>${m.replace(/\s+/g, "")}</kbd>`);
}

export function messageOf(err: unknown): string {
  if (typeof err === "string") return err;
  if (err instanceof Error) return err.message;
  if (err && typeof err === "object" && "message" in err && typeof (err as { message?: unknown }).message === "string") {
    return (err as { message: string }).message;
  }
  return String(err ?? "未知错误");
}

/**
 * Which window is this webview? `?win=` wins, then `#win=`, then the Rust init
 * script `window.__WIN__`; anything unknown falls back to the settings window.
 */
export function detectWindowKind(): WindowKind {
  let value = "";
  try {
    const q = new URLSearchParams(location.search).get("win");
    const h = new URLSearchParams(location.hash.replace(/^#\/?/, "")).get("win");
    value = q ?? h ?? (typeof window.__WIN__ === "string" ? window.__WIN__ : "");
  } catch {
    value = "";
  }
  const v = String(value).toLowerCase();
  return v === "progress" || v === "toast" ? v : "settings";
}

/** Minimal fatal error panel (used only if mounting throws). */
export function showFatal(app: HTMLElement, err: unknown): void {
  const msg = typeof err === "string" ? err : err instanceof Error ? err.message : String(err);
  app.innerHTML = `<div class="boot" role="alert" style="color:#33495f"><strong>剪贴桥</strong><p>${escapeHtml(msg)}</p></div>`;
}
