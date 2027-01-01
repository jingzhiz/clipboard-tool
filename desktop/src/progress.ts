/**
 * Receive progress floating window (360×180 transparent, borderless, non-focusable).
 * Rust owns visibility/positioning; this module only renders `receive-progress` payloads.
 *   {visible:true, id, name, received, total, missing:number[], stalled:boolean} → render
 *   {visible:false} → clear/hide
 */
import { getBackend, isTauri } from "./ipc";
import type { ReceiveProgressEvent, ReceiveProgressPayload } from "./types";
import { $, icon } from "./dom";

function demoPayload(stalled: boolean): ReceiveProgressPayload {
  return stalled
    ? { visible: true, id: 0, name: "产品演示.mp4", received: 12, total: 18, missing: [4, 11, 13, 14, 16, 17], stalled: true }
    : { visible: true, id: 0, name: "产品演示.mp4", received: 7, total: 18, missing: [], stalled: false };
}

/** 缺块列表：最多列出前 5 个，其余以「等 N 块」收尾（见设计标注）。 */
export function describeMissing(missing: number[]): string {
  if (!missing || missing.length === 0) return "";
  const list = missing.slice(0, 5).join("、");
  return missing.length <= 5 ? `第 ${list} 块` : `第 ${list} 等 ${missing.length} 块`;
}

export function normalizeMissing(raw: unknown): number[] {
  if (!Array.isArray(raw)) return [];
  const set = new Set<number>();
  for (const n of raw) {
    const v = typeof n === "number" ? n : Number(n);
    if (Number.isFinite(v) && v > 0) set.add(Math.floor(v));
  }
  return Array.from(set).sort((a, b) => a - b);
}

export async function mountProgress(app: HTMLElement): Promise<void> {
  const backend = getBackend();
  app.innerHTML = `
    <div class="overlay-root">
      <section class="progress-popup" role="status" aria-live="polite" data-testid="progress-popup" hidden>
        <div class="popup-head">
          <span class="popup-icon" aria-hidden="true"><svg class="icon"><use data-popup-icon href="#i-file"></use></svg></span>
          <div class="popup-copy">
            <span class="popup-eyebrow" data-popup-eyebrow data-testid="progress-eyebrow">正在接收</span>
            <div class="popup-file" data-popup-file data-testid="progress-name"></div>
          </div>
          <button class="popup-close" type="button" data-testid="btn-dismiss-progress" aria-label="收起进度浮窗，不影响接收" title="收起（不影响接收）">${icon("i-x", "icon-sm")}</button>
        </div>
        <div class="popup-status">
          <span data-popup-count data-testid="progress-count">已收 0 / 0 块</span>
          <span class="popup-percent" data-popup-percent data-testid="progress-percent">0%</span>
        </div>
        <div class="popup-progress" role="progressbar" aria-label="接收进度" aria-valuemin="0" aria-valuemax="0" aria-valuenow="0" data-popup-progress><span data-popup-bar></span></div>
        <p class="popup-missing" data-popup-missing data-testid="progress-missing" hidden><strong data-popup-missing-count></strong><span data-popup-missing-list></span></p>
        <div class="popup-hint" data-popup-hint data-testid="progress-hint" hidden>${icon("i-alert", "icon-sm")}<span>请在外网电脑右键托盘 →“重发上一个文件”</span></div>
      </section>
    </div>`;

  const popup = $<HTMLElement>('[data-testid="progress-popup"]', app);
  const closeBtn = $<HTMLButtonElement>('[data-testid="btn-dismiss-progress"]', app);
  if (!popup || !closeBtn) throw new Error("进度浮窗模板加载失败");
  const iconUse = popup.querySelector<SVGUseElement>("[data-popup-icon]");
  const eyebrow = $("[data-popup-eyebrow]", popup);
  const nameEl = $("[data-popup-file]", popup);
  const countEl = $("[data-popup-count]", popup);
  const percentEl = $("[data-popup-percent]", popup);
  const barEl = $("[data-popup-bar]", popup);
  const progressEl = $("[data-popup-progress]", popup);
  const missingEl = $("[data-popup-missing]", popup);
  const missingCountEl = $("[data-popup-missing-count]", popup);
  const missingListEl = $("[data-popup-missing-list]", popup);
  const hintEl = $("[data-popup-hint]", popup);

  let current: ReceiveProgressPayload | null = null;
  let dismissing = false;

  function hide(): void {
    current = null;
    popup!.hidden = true;
    popup!.classList.remove("is-leaving");
  }

  function render(p: ReceiveProgressPayload): void {
    current = p;
    const total = Math.max(0, Math.round(Number(p.total) || 0));
    const received = Math.max(0, Math.min(total, Math.round(Number(p.received) || 0)));
    const missing = normalizeMissing(p.missing);
    const stalled = Boolean(p.stalled);
    const pct = total > 0 ? Math.round((received / total) * 100) : 0;
    const barPct = total > 0 ? Math.max(0, Math.min(100, (received / total) * 100)) : 0;
    const name = String(p.name ?? "");

    popup!.hidden = false;
    popup!.classList.remove("is-leaving");
    popup!.classList.toggle("is-stalled", stalled);
    popup!.setAttribute("role", stalled ? "alert" : "status");
    popup!.setAttribute("aria-live", stalled ? "assertive" : "polite");
    iconUse?.setAttribute("href", stalled ? "#i-alert" : "#i-file");
    if (eyebrow) eyebrow.textContent = stalled ? "接收不完整" : "正在接收";
    if (nameEl) {
      nameEl.textContent = name;
      nameEl.title = name;
    }
    if (countEl) countEl.textContent = `已收 ${received} / ${total} 块`;
    if (percentEl) percentEl.textContent = `${pct}%`;
    if (barEl) (barEl as HTMLElement).style.width = `${barPct.toFixed(4)}%`;
    if (progressEl) {
      progressEl.setAttribute("aria-valuemax", String(total));
      progressEl.setAttribute("aria-valuenow", String(received));
      progressEl.setAttribute("aria-valuetext", `已收 ${received} / ${total} 块`);
    }

    const missingText = describeMissing(missing);
    if (missingEl && missingCountEl && missingListEl) {
      if (missingText) {
        missingEl.hidden = false;
        missingCountEl.textContent = `缺 ${missing.length} 块`;
        missingListEl.textContent = ` · ${missingText}`;
      } else {
        missingEl.hidden = true;
        missingCountEl.textContent = "";
        missingListEl.textContent = "";
      }
    }
    if (hintEl) hintEl.hidden = !stalled;

    if (stalled) {
      const details = missingText ? `缺${missingText}` : "存在缺块";
      progressEl?.setAttribute("aria-valuetext", `已收 ${received} / ${total} 块，${details}`);
      popup!.setAttribute(
        "aria-label",
        `接收不完整：${name}，已收 ${received} / ${total} 块，${details}。请在外网电脑右键托盘，选择重发上一个文件。`,
      );
    } else {
      popup!.setAttribute("aria-label", `正在接收 ${name}，已收 ${received} / ${total} 块，${pct}%`);
    }
  }

  closeBtn.addEventListener("click", async () => {
    if (dismissing || popup.hidden) return;
    dismissing = true;
    closeBtn.disabled = true;
    const snapshot = current;
    // Optimistic local hide; the Rust side hides the window and suppresses re-showing this transfer.
    hide();
    try {
      await backend.dismissProgress();
    } catch (err) {
      console.warn("[clipboard-tool] dismiss_progress failed", err);
      if (!current && snapshot) render(snapshot);
    } finally {
      dismissing = false;
      closeBtn.disabled = false;
    }
  });

  await backend.onReceiveProgress((p: ReceiveProgressEvent) => {
    if (p && p.visible) render(p as ReceiveProgressPayload);
    else hide();
  });
  backend.emitReady("progress");

  if (!isTauri) {
    const wanted = new URLSearchParams(location.search).get("state");
    render(demoPayload(wanted === "stalled"));
  }
}
