/**
 * Static DOM templates for the settings window (UX V3 / 本机优先).
 * All dynamic labels, records and validation messages are patched by settings.ts.
 */
import { icon, type IconName } from "./dom";
import { versionBadgeHtml } from "./version";

function err(key: string): string {
  return `<span class="field-error" id="err-${key}" data-error-for="${key}" role="alert" hidden></span>`;
}

function switchControl(opts: {
  id?: string;
  setting: string;
  testid: string;
  label?: string;
  labelledby?: string;
  describedby?: string;
}): string {
  const attrs = [
    opts.id ? `id="${opts.id}"` : "",
    `data-setting="${opts.setting}"`,
    `data-testid="${opts.testid}"`,
    opts.label ? `aria-label="${opts.label}"` : "",
    opts.labelledby ? `aria-labelledby="${opts.labelledby}"` : "",
    opts.describedby ? `aria-describedby="${opts.describedby}"` : "",
  ]
    .filter(Boolean)
    .join(" ");
  return `<label class="switch"><input type="checkbox" ${attrs}><span class="switch-track"><span class="switch-thumb"></span></span></label>`;
}

function numberField(opts: {
  id: string;
  label: string;
  hint: string;
  unit: string;
  field: string;
  testid: string;
  settingKey: string;
  min: string;
  max: string;
  step: string;
  inputmode: string;
}): string {
  return `
              <div class="field" data-field="${opts.field}">
                <label class="field-label" for="${opts.id}">${opts.label}<em>${opts.hint}</em></label>
                <div class="input-shell"><input id="${opts.id}" type="number" inputmode="${opts.inputmode}" min="${opts.min}" max="${opts.max}" step="${opts.step}" value="" data-num="${opts.field}" data-testid="${opts.testid}" aria-describedby="err-${opts.settingKey}"><span class="unit">${opts.unit}</span></div>
                ${err(opts.settingKey)}
              </div>`;
}

export function makerSignature(extra = ""): string {
  return `<div class="maker-signature ${extra}" aria-label="Powered by jingzhi">
    <span class="maker-mark" aria-hidden="true">JZ</span>
    <span class="maker-copy" aria-hidden="true"><span class="maker-kicker">Powered by</span><span class="maker-name">jingzhi</span></span>
  </div>`;
}

function generalCardHtml(): string {
  return `
          <article class="card general-card" id="general" data-testid="card-general" aria-labelledby="general-title">
            <header class="card-head">
              <span class="card-ico card-ico--slate" aria-hidden="true">${icon("i-sliders")}</span>
              <h2 id="general-title">通用</h2>
              <span class="scope-tag" title="应用级设置，不受方向影响">全局</span>
              <span class="scope-rule" aria-hidden="true"></span>
            </header>

            <div class="general-bar">
              <div class="general-inline general-inline--start">
                <span class="general-label" id="autostart-label">开机自动启动</span>
                ${switchControl({ id: "autostart-toggle", setting: "autoStart", testid: "toggle-autoStart", labelledby: "autostart-label" })}
              </div>
              <span class="v-sep" aria-hidden="true"></span>
              <div class="general-inline general-inline--retention">
                <span class="general-label" id="retention-label">接收文件保留</span>
                <details class="retention-picker" data-retention-picker>
                  <summary class="retention-trigger" aria-labelledby="retention-label retention-value" aria-haspopup="listbox" aria-controls="retention-menu" data-testid="select-receiveRetentionDays">
                    <span class="retention-value" id="retention-value" data-retention-value>3 天</span>
                    <span class="retention-chevron" aria-hidden="true">${icon("i-chevron")}</span>
                  </summary>
                  <div class="retention-menu" id="retention-menu" role="listbox" aria-labelledby="retention-label">
                    <button class="retention-option" type="button" role="option" data-retention-days="3" aria-selected="true"><span>3 天</span>${icon("i-check", "retention-check")}</button>
                    <button class="retention-option" type="button" role="option" data-retention-days="7" aria-selected="false"><span>1 周</span>${icon("i-check", "retention-check")}</button>
                    <button class="retention-option" type="button" role="option" data-retention-days="30" aria-selected="false"><span>1 个月</span>${icon("i-check", "retention-check")}</button>
                  </div>
                </details>
              </div>
            </div>
            <div class="general-errors">${err("autoStart")}${err("receiveRetentionDays")}</div>

            <div class="general-row--dir">
              ${icon("i-folder", "general-dir-icon")}
              <label class="general-label" for="receive-directory">接收目录</label>
              <input class="path-field" id="receive-directory" data-testid="input-receivedDir" type="text" readonly value="" title="接收目录">
              <button class="btn-open" type="button" data-action="open-dir" data-kind="received" data-testid="btn-open-received-dir" aria-label="打开接收目录">${icon("i-folder")}打开</button>
            </div>
            <span class="field-error dir-open-error" data-dir-error role="alert" hidden></span>

            <div class="mac-notify-row" data-testid="mac-notify-row" hidden>
              ${icon("i-bell")}
              <span class="general-label">系统通知权限</span>
              <span class="mac-notify-status" data-notify-status data-testid="notification-status">未知</span>
              <span class="mac-notify-spacer"></span>
              <button class="mac-notify-btn" type="button" data-action="open-notification-settings" data-testid="btn-open-notification-settings">打开系统通知设置</button>
              <span class="field-error mac-notify-error" data-notify-error role="alert" hidden></span>
            </div>
          </article>`;
}

/** Sender tab: 准备内容 + 打包与分块 + 通用. */
export function senderPageHtml(): string {
  return `
          <div class="two-col">
            <article class="card" id="send" data-testid="card-send" aria-labelledby="send-title">
              <header class="card-head">
                <span class="card-ico" aria-hidden="true">${icon("i-upload")}</span>
                <h2 id="send-title">准备内容</h2>
              </header>

              <div class="switch-list">
                <div class="check-row">
                  <div class="check-copy"><strong class="check-title-lg">文件与文件夹</strong><small>复制后自动准备，原文件不改动</small>${err("autoPackFiles")}</div>
                  ${switchControl({ setting: "autoPackFiles", testid: "toggle-autoPackFiles", label: "自动准备文件与文件夹" })}
                </div>
                <div class="hairline" aria-hidden="true"></div>
                <div class="check-row">
                  <div class="check-copy"><strong class="check-title-lg">图片与截图</strong><small>截图保持原样，不用选格式</small>${err("autoPackImages")}</div>
                  ${switchControl({ setting: "autoPackImages", testid: "toggle-autoPackImages", label: "自动准备图片与截图" })}
                </div>
              </div>
            </article>

            <article class="card" id="chunking" data-testid="card-chunking" aria-labelledby="chunk-title">
              <header class="card-head">
                <span class="card-ico card-ico--violet" aria-hidden="true">${icon("i-layers")}</span>
                <h2 id="chunk-title">打包与分块</h2>
              </header>

              <div class="fields size-limit">
                ${numberField({ id: "send-max-mb", label: "打包上限", hint: "1–1024", unit: "MB", field: "maxAutoPackMegabytes", testid: "input-maxAutoPackMegabytes", settingKey: "maxAutoPackMegabytes", min: "1", max: "1024", step: "1", inputmode: "numeric" })}
                <p class="size-limit-note">${icon("i-info")}文件、文件夹和图片共用；超限仍可粘贴原文件。</p>
              </div>
              <div class="hairline hairline--size" aria-hidden="true"></div>

              <div class="switch-list">
                <div class="check-row">
                  <strong class="check-title-lg" id="chunking-label">自动分块</strong>
                  ${switchControl({ setting: "chunkingEnabled", testid: "toggle-chunkingEnabled", labelledby: "chunking-label" })}
                </div>
              </div>

              <div class="fields fields--two">
                ${numberField({ id: "chunk-threshold", label: "阈值", hint: "1–100", unit: "MB", field: "chunkThresholdMegabytes", testid: "input-chunkThresholdMegabytes", settingKey: "chunkThresholdMegabytes", min: "1", max: "100", step: "1", inputmode: "numeric" })}
                ${numberField({ id: "chunk-size", label: "每块大小", hint: "1–20", unit: "MB", field: "chunkPayloadMb", testid: "input-chunkSizeMb", settingKey: "chunkPayloadChars", min: "1", max: "20", step: "1", inputmode: "decimal" })}
              </div>
              ${err("chunkPayloadChars")}

              <div class="rule-preview" role="status" aria-live="polite" data-testid="rule-preview"><span data-rule-text></span></div>
            </article>
          </div>
${generalCardHtml()}`;
}

/** Receiver tab: 收到后 + 最近接收 + 通用. */
export function receiverPageHtml(): string {
  return `
          <div class="two-col">
            <article class="card" id="receive" data-testid="card-receive" aria-labelledby="receive-title">
              <header class="card-head">
                <span class="card-ico" aria-hidden="true">${icon("i-download")}</span>
                <h2 id="receive-title">收到后</h2>
              </header>

              <div class="switch-list">
                <div class="check-row">
                  <strong class="check-title-lg" id="auto-restore-label">自动放入剪贴板</strong>
                  ${switchControl({ setting: "autoRestoreOnReceive", testid: "toggle-autoRestoreOnReceive", labelledby: "auto-restore-label" })}
                </div>

                <div class="paste-preview" role="note" data-testid="paste-preview" aria-label="写回后可直接粘贴文件、文件夹和图片">
                  <div class="paste-preview-main">
                    <div class="paste-preview-title">${icon("i-clipboard")}<span data-paste-title>写回后可直接粘贴</span></div>
                    <div class="paste-chips">
                      <span class="paste-chip">${icon("i-file")}文件</span>
                      <span class="paste-chip">${icon("i-folder")}文件夹</span>
                      <span class="paste-chip">${icon("i-image")}图片</span>
                    </div>
                  </div>
                  <div class="paste-keys" aria-hidden="true" data-keys-win><kbd>Ctrl</kbd><span>+</span><kbd>V</kbd></div>
                  <div class="paste-keys" aria-hidden="true" data-keys-mac><kbd>⌘</kbd><kbd>V</kbd></div>
                </div>

                <div class="hairline" aria-hidden="true"></div>
                <div class="check-row">
                  <div class="check-copy"><strong>允许写回可执行文件包</strong><small><span class="badge badge-warning">不推荐</span>默认只保存，不写回</small>${err("allowExecutablePaste")}</div>
                  ${switchControl({ setting: "allowExecutablePaste", testid: "toggle-allowExecutablePaste", label: "允许自动写回含可执行文件的文件包", describedby: "exec-note" })}
                </div>
              </div>
              <div class="safety-box" role="note" data-testid="safety-box">
                ${icon("i-shield")}
                <div>
                  <strong data-safety-title>可执行文件包默认只保存</strong>
                  <p id="exec-note" data-safety-text>如 .exe、.bat、.ps1，不放入剪贴板。</p>
                </div>
              </div>
            </article>

            <article class="card recent-card" id="recent" data-testid="card-recent" aria-labelledby="recent-title">
              <header class="card-head">
                <span class="card-ico card-ico--slate" aria-hidden="true">${icon("i-clock")}</span>
                <h2 id="recent-title">最近接收</h2>
              </header>
              <ul class="recent-list" data-recent-list data-testid="recent-list" aria-label="最近接收记录">
                <li class="recent-empty" data-recent-empty>还没有收到内容</li>
              </ul>
            </article>
          </div>
${generalCardHtml()}`;
}

/** Settings shell with the single direction disclosure in the sidebar. */
export function appShellHtml(): string {
  return `
    <div class="win-shell" data-testid="settings-shell">
      <aside class="side" aria-label="设置导航">
        <div class="direction-field">
          <span class="direction-label" id="direction-label">方向</span>
          <details class="direction-picker" data-direction-picker>
            <summary class="direction-select-wrap" aria-labelledby="direction-label">
              <span class="direction-dot" aria-hidden="true"></span>
              <span class="direction-value" data-direction-value>接收端</span>
              ${icon("i-chevron", "direction-chevron")}
            </summary>
            <div class="direction-menu" role="listbox" aria-labelledby="direction-label">
              <button class="direction-option" type="button" role="option" data-mode="sender" data-testid="mode-sender" aria-selected="false">
                <span class="direction-option-dot direction-option-dot--sender" aria-hidden="true"></span><span>发送端</span>${icon("i-check", "direction-check")}
              </button>
              <button class="direction-option" type="button" role="option" data-mode="receiver" data-testid="mode-receiver" aria-selected="false">
                <span class="direction-option-dot direction-option-dot--receiver" aria-hidden="true"></span><span>接收端</span>${icon("i-check", "direction-check")}
              </button>
            </div>
          </details>
          <div class="field-error mode-error" data-error-for="mode" role="alert" hidden></div>
        </div>

        <div class="side-spacer"></div>
        <button class="reset-link" type="button" data-action="reset-defaults" data-testid="btn-restore-defaults" title="恢复默认前会先请你确认">${icon("i-refresh")}恢复默认</button>
        <div class="side-foot" data-testid="tray-status" role="status" aria-live="polite">
          <span class="side-foot-dot" aria-hidden="true"></span>
          <div><strong data-tray-title>在托盘运行</strong><p data-tray-detail>即改即存</p></div>
        </div>
        ${makerSignature("side-signature")}
      </aside>

      <main class="main">
        <div class="content" data-testid="settings-content">
          <header class="page-head">
            <div>
              <h1 data-page-title>接收端</h1>
              <p data-page-desc>完整拼回后自动放进剪贴板，直接粘贴。</p>
            </div>
            <div class="page-head-actions">
              ${versionBadgeHtml()}
              <div class="save-state is-hidden" role="status" aria-live="polite" data-testid="save-state" data-state="idle" data-key="" title="修改立即生效并自动保存">
                ${icon("i-check", "save-icon")}
                <span data-save-text>已保存</span>
                <button class="save-retry" type="button" data-action="retry-save" data-testid="save-retry" hidden>重试</button>
              </div>
            </div>
          </header>
          <div class="page-alert" role="alert" data-save-alert data-testid="save-error" hidden>${icon("i-alert")}<span data-save-alert-text></span></div>
          <div class="page-body" data-page-body></div>
        </div>
      </main>
    </div>`;
}

/** First manual launch: the choice itself is the primary action. */
export function firstRunHtml(): string {
  return `<main class="firstrun-main" data-testid="firstrun">
    <span class="firstrun-eyebrow">首次使用</span>
    <h1>这台电脑怎么用？</h1>
    <p class="firstrun-lede">之后可以在设置里随时切换。</p>
    <div class="firstrun-options">
      <button class="firstrun-choice firstrun-choice--sender" type="button" data-firstrun-mode="sender" data-testid="firstrun-sender">
        <span class="choice-ico" aria-hidden="true">${icon("i-upload")}</span>
        <span class="choice-kicker">发送端</span>
        <strong class="choice-title">把文件、图片发到内网</strong>
        <span class="choice-desc">复制后照常粘贴，后台准备跨网内容。</span>
        <span class="choice-cta">用在这一端<span aria-hidden="true">→</span></span>
      </button>
      <button class="firstrun-choice firstrun-choice--receiver" type="button" data-firstrun-mode="receiver" data-testid="firstrun-receiver">
        <span class="choice-ico" aria-hidden="true">${icon("i-download")}</span>
        <span class="choice-kicker">接收端</span>
        <strong class="choice-title">接收内网发来的内容</strong>
        <span class="choice-desc">完整拼回后，自动放进剪贴板。</span>
        <span class="choice-cta">用在这一端<span aria-hidden="true">→</span></span>
      </button>
    </div>
    <p class="firstrun-error" data-firstrun-error role="alert" hidden></p>
    <div class="firstrun-foot">
      <span>窗口关闭后继续在托盘运行。</span>
      <span class="firstrun-foot-right">
        ${versionBadgeHtml()}
        ${makerSignature("maker-signature--duo")}
      </span>
    </div>
  </main>`;
}

export type { IconName };
