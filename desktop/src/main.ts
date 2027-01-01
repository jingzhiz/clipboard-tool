/**
 * 剪贴桥 · webview entry point. One build, three windows:
 *   index.html?win=settings  (default) → settings.ts
 *   index.html?win=progress           → progress.ts
 *   index.html?win=toast              → toast.ts
 * `#win=...` and the Rust init-script global `window.__WIN__` are accepted too.
 * In a plain browser (no __TAURI_INTERNALS__) the mock backend is used so the UI
 * can be previewed with `vite dev` / a static preview.
 */
import "./styles/tokens.css";
import "./styles/ui.css";
import "./styles/settings.css";
import "./styles/ux-v3.css";
import "./styles/overlays.css";
import { ICON_SPRITE } from "./icons";
import { detectWindowKind, showFatal } from "./dom";
import { isTauri } from "./ipc";
import { mountSettings } from "./settings";
import { mountProgress } from "./progress";
import { mountToast } from "./toast";

const KIND = detectWindowKind();

document.documentElement.dataset.win = KIND;
document.body.classList.add(`win-${KIND}`);
if (!isTauri && KIND !== "settings") document.body.classList.add("mock-preview");

// Shared SVG sprite (settings / progress / toast icons).
document.body.insertAdjacentHTML(
  "afterbegin",
  `<svg class="svg-sprite" xmlns="http://www.w3.org/2000/svg" aria-hidden="true" focusable="false">${ICON_SPRITE}</svg>`,
);

async function start(): Promise<void> {
  const app = document.getElementById("app");
  if (!app) throw new Error("缺少 #app 容器");
  if (KIND === "progress") await mountProgress(app);
  else if (KIND === "toast") await mountToast(app);
  else await mountSettings(app);
}

void start().catch((err) => {
  console.error("[clipboard-tool] mount failed", err);
  const app = document.getElementById("app");
  if (app) showFatal(app, err);
});
