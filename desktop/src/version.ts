declare const __APP_VERSION__: string;

/** Injected from src-tauri/tauri.conf.json by Vite so the UI matches the bundle. */
export const APP_VERSION = typeof __APP_VERSION__ === "string" ? __APP_VERSION__ : "0.0.0";

export function versionBadgeHtml(): string {
  return `<span class="app-version" data-testid="app-version" data-version="${APP_VERSION}" title="ClipboardBridge 版本" aria-label="版本 ${APP_VERSION}">v${APP_VERSION}</span>`;
}
