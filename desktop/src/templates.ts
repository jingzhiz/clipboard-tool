/**
 * Static DOM templates for the settings window (Paper Bridge / 方向 A).
 * Markup mirrors the frozen prototypes (settings-sender.html / settings-receiver.html)
 * with the design-workbench chrome removed and test hooks + error slots added.
 * All dynamic text/state is patched by settings.ts from the authoritative store state.
 */
import { icon, type IconName } from "./dom";

/** error slot: one per setting key, shown next to the related control when a save fails. */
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

function generalCardHtml(): string {
  return `
          <article class="card general-card" id="general" data-testid="card-general" aria-labelledby="general-title">
            <header class="card-head">
              <span class="card-ico card-ico--slate" aria-hidden="true">${icon("i-sliders")}</span>
              <div><h2 id="general-title">通用</h2><p>启动与存储</p></div>
            </header>

            <div class="general-bar">
              <div class="general-inline general-inline--start">
                <span class="general-label" id="autostart-label">开机自动启动</span>
                ${switchControl({ id: "autostart-toggle", setting: "autoStart", testid: "toggle-autoStart", labelledby: "autostart-label" })}
              </div>
              <span class="v-sep" aria-hidden="true"></span>
              <div class="general-inline general-inline--retention">
                <label class="general-label" for="retention-period">接收文件保留</label>
                <div class="select-wrap select-wrap--compact">
                  <select id="retention-period" data-setting="receiveRetentionDays" data-testid="select-receiveRetentionDays" aria-describedby="err-receiveRetentionDays">
                    <option value="3">3 天</option>
                    <option value="7">1 周</option>
                    <option value="30">1 个月</option>
                  </select>
                  ${icon("i-chevron", "select-chevron")}
                </div>
              </div>
            </div>
            <div class="general-errors">${err("autoStart")}${err("receiveRetentionDays")}</div>

            <div class="general-row--dir">
              ${icon("i-folder")}
              <label class="general-label" for="receive-directory">接收目录</label>
              <input class="path-field" id="receive-directory" data-testid="input-receivedDir" type="text" readonly value="" title="接收目录">
              <button class="btn-open" type="button" data-action="open-dir" data-kind="received" data-testid="btn-open-received-dir">${icon("i-folder")}打开接收目录</button>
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

/** Sender tab body: 发送内容 + 分块发送 + 通用. */
export function senderPageHtml(): string {
  return `
          <div class="two-col">
            <article class="card" id="send" data-testid="card-send" aria-labelledby="send-title">
              <header class="card-head">
                <span class="card-ico" aria-hidden="true">${icon("i-upload")}</span>
                <div><h2 id="send-title">发送内容</h2><p>复制后自动打包成信封</p></div>
              </header>

              <div class="switch-list">
                <div class="check-row">
                  <div class="check-copy"><strong>自动打包文件/文件夹</strong><small>复制的文件或文件夹自动打包</small>${err("autoPackFiles")}</div>
                  ${switchControl({ setting: "autoPackFiles", testid: "toggle-autoPackFiles", label: "自动打包文件/文件夹" })}
                </div>
                <div class="hairline" aria-hidden="true"></div>
                <div class="check-row">
                  <div class="check-copy"><strong>自动打包图片/截图</strong><small>复制的图片或截图自动打包</small>${err("autoPackImages")}</div>
                  ${switchControl({ setting: "autoPackImages", testid: "toggle-autoPackImages", label: "自动打包图片/截图" })}
                </div>
              </div>

              <div class="fields fields--send">
                <div class="field field--wide">
                  <label class="field-label" for="send-format">图片格式<em>自动：透明用 PNG</em></label>
                  <div class="select-wrap">
                    <select id="send-format" data-setting="imageEncoding" data-testid="select-imageEncoding" aria-describedby="err-imageEncoding">
                      <option value="auto">自动（无透明转 JPEG）</option>
                      <option value="png">PNG（无损）</option>
                      <option value="jpeg">JPEG</option>
                    </select>
                    ${icon("i-chevron", "select-chevron")}
                  </div>
                  ${err("imageEncoding")}
                </div>${numberField({ id: "send-quality", label: "JPEG 质量", hint: "40–100", unit: "%", field: "jpegQuality", testid: "input-jpegQuality", settingKey: "jpegQuality", min: "40", max: "100", step: "1", inputmode: "numeric" })}${numberField({ id: "send-max-edge", label: "最大边", hint: "0 不缩放", unit: "px", field: "maxImageDimension", testid: "input-maxImageDimension", settingKey: "maxImageDimension", min: "0", max: "16384", step: "64", inputmode: "numeric" })}${numberField({ id: "send-max-mb", label: "自动打包上限", hint: "超限不改写", unit: "MB", field: "maxAutoPackMegabytes", testid: "input-maxAutoPackMegabytes", settingKey: "maxAutoPackMegabytes", min: "1", max: "1024", step: "1", inputmode: "numeric" })}
              </div>

              <p class="inline-note">${icon("i-info")}超过上限时保持原生剪贴板，不改写。</p>
            </article>

            <article class="card" id="chunking" data-testid="card-chunking" aria-labelledby="chunk-title">
              <header class="card-head">
                <span class="card-ico card-ico--violet" aria-hidden="true">${icon("i-layers")}</span>
                <div><h2 id="chunk-title">分块发送</h2><p>大文件才拆分，减少通道截断</p></div>
              </header>

              <div class="switch-list">
                <div class="check-row">
                  <div class="check-copy"><strong>自动分块发送</strong><small>超过阈值才分块，期间请勿再复制</small>${err("chunkingEnabled")}</div>
                  ${switchControl({ setting: "chunkingEnabled", testid: "toggle-chunkingEnabled", label: "自动分块发送" })}
                </div>
              </div>

              <div class="fields fields--two">${numberField({ id: "chunk-threshold", label: "分块阈值", hint: "1–100", unit: "MB", field: "chunkThresholdMegabytes", testid: "input-chunkThresholdMegabytes", settingKey: "chunkThresholdMegabytes", min: "1", max: "100", step: "1", inputmode: "numeric" })}${numberField({ id: "chunk-size", label: "每块大小", hint: "1–20", unit: "MB", field: "chunkPayloadMb", testid: "input-chunkSizeMb", settingKey: "chunkPayloadChars", min: "1", max: "20", step: "0.1", inputmode: "decimal" })}
              </div>
              ${err("chunkPayloadChars")}

              <div class="rule-preview" role="status" aria-live="polite" data-testid="rule-preview"><span class="rule-tag" data-rule-tag>当前规则</span><span data-rule-text></span></div>

              <div class="switch-list">
                <div class="hairline hairline--tight" aria-hidden="true"></div>
                <div class="check-row check-row--tight">
                  <span class="check-title" id="text-only-label">只写纯文本信封</span>
                  ${switchControl({ setting: "textOnlyClipboardWrite", testid: "toggle-textOnlyClipboardWrite", labelledby: "text-only-label" })}
                </div>
                <div class="check-row check-row--tight">
                  <span class="check-title" id="restore-native-label">发送后还原本地剪贴板内容</span>
                  ${switchControl({ setting: "restoreNativeAfterSend", testid: "toggle-restoreNativeAfterSend", labelledby: "restore-native-label" })}
                </div>
              </div>
              ${err("textOnlyClipboardWrite")}${err("restoreNativeAfterSend")}

              <p class="inline-note">${icon("i-info")}分块间隔约 300 ms 由程序控制，无需设置。</p>
            </article>
          </div>
${generalCardHtml()}`;
}

/** Receiver tab body: 接收行为 + 收到信封之后 + 通用. */
export function receiverPageHtml(): string {
  return `
          <div class="two-col">
            <article class="card" id="receive" data-testid="card-receive" aria-labelledby="receive-title">
              <header class="card-head">
                <span class="card-ico" aria-hidden="true">${icon("i-download")}</span>
                <div><h2 id="receive-title">接收行为</h2><p>完整信封到齐后触发</p></div>
              </header>

              <div class="switch-list">
                <div class="check-row">
                  <div class="check-copy"><strong>收到后自动写回剪贴板</strong><small>完整还原后直接粘贴，不用再找文件</small>${err("autoRestoreOnReceive")}</div>
                  ${switchControl({ setting: "autoRestoreOnReceive", testid: "toggle-autoRestoreOnReceive", label: "收到后自动写回剪贴板" })}
                </div>
                <div class="hairline" aria-hidden="true"></div>
                <div class="check-row">
                  <div class="check-copy"><strong>允许自动写回含可执行文件的文件包</strong><small><span class="badge badge-warning">不推荐</span>默认仅保存到接收目录，不写回</small>${err("allowExecutablePaste")}</div>
                  ${switchControl({ setting: "allowExecutablePaste", testid: "toggle-allowExecutablePaste", label: "允许自动写回含可执行文件的文件包", describedby: "exec-note" })}
                </div>
              </div>

              <div class="paste-preview" role="note" data-testid="paste-preview" aria-label="自动写回后恢复为原生剪贴板内容，可直接粘贴">
                <div class="paste-preview-main">
                  <div class="paste-preview-title">${icon("i-clipboard")}<span data-paste-title>自动写回后，直接粘贴</span></div>
                  <div class="paste-chips">
                    <span class="paste-chip">${icon("i-file")}文件</span>
                    <span class="paste-chip">${icon("i-folder")}文件夹</span>
                    <span class="paste-chip">${icon("i-image")}图片</span>
                  </div>
                </div>
                <div class="paste-keys" aria-hidden="true" data-keys-win><kbd>Ctrl</kbd><span>+</span><kbd>V</kbd></div>
                <div class="paste-keys" aria-hidden="true" data-keys-mac><kbd>⌘</kbd><kbd>V</kbd></div>
                <span class="paste-saved-flag">${icon("i-folder")}只保存到接收目录</span>
              </div>

              <div class="safety-box" role="note" data-testid="safety-box">
                ${icon("i-shield")}
                <div>
                  <strong data-safety-title>可执行文件包默认只保存</strong>
                  <p id="exec-note" data-safety-text>如 .exe、.bat、.ps1，确认来源可信后再开启自动写回，避免误粘贴运行。</p>
                </div>
              </div>
            </article>

            <article class="card" id="flow" data-testid="card-flow" aria-labelledby="flow-title">
              <header class="card-head">
                <span class="card-ico card-ico--violet" aria-hidden="true">${icon("i-layers")}</span>
                <div><h2 id="flow-title">收到信封之后</h2><p>默认三步，无需手动操作</p></div>
              </header>

              <ol class="flow-steps">
                <li class="flow-row">
                  <span class="flow-num" aria-hidden="true">01</span>
                  <div class="flow-copy"><strong>接收并归位分块</strong><small>乱序、重复到达也会按序号累计</small></div>
                </li>
                <li class="flow-row">
                  <span class="flow-num" aria-hidden="true">02</span>
                  <div class="flow-copy"><strong>拼回并校验</strong><small>校验失败不落盘，也不会写回</small></div>
                </li>
                <li class="flow-row">
                  <span class="flow-num" aria-hidden="true">03</span>
                  <div class="flow-copy"><strong>写回原生内容</strong><small>关闭自动写回时，只保存到接收目录</small></div>
                </li>
              </ol>

              <div class="flow-hint">
                ${icon("i-info")}
                <span>缺块时，在外网托盘「重发上一个文件」。</span>
              </div>
            </article>
          </div>
${generalCardHtml()}`;
}

/** Full settings window shell (sidebar is static; the right page body is swapped by mode). */
export function appShellHtml(): string {
  return `
    <div class="win-shell" data-testid="settings-shell">
      <aside class="side" aria-label="设置导航">
        <div class="side-label">工作模式<small>全局切换</small></div>
        <nav class="mode-list" aria-label="工作模式">
          <button class="mode-card" type="button" data-mode="sender" data-testid="mode-sender" aria-pressed="false">
            <span class="mode-ico" aria-hidden="true">${icon("i-upload")}</span>
            <span class="mode-copy"><strong>发送端</strong><small>外网 · 复制即打包</small></span>
            <span class="mode-mark" aria-hidden="true"></span>
          </button>
          <button class="mode-card" type="button" data-mode="receiver" data-testid="mode-receiver" aria-pressed="false">
            <span class="mode-ico" aria-hidden="true">${icon("i-download")}</span>
            <span class="mode-copy"><strong>接收端</strong><small>内网 · 自动写回</small></span>
            <span class="mode-mark" aria-hidden="true"></span>
          </button>
        </nav>
        <div class="field-error mode-error" data-error-for="mode" role="alert" hidden></div>

        <div class="side-spacer"></div>
        <button class="reset-link" type="button" data-action="reset-defaults" data-testid="btn-restore-defaults" title="恢复默认前会先请你确认">${icon("i-refresh")}恢复默认</button>
        <div class="side-foot" data-testid="tray-status" role="status" aria-live="polite">
          <span class="side-foot-dot" aria-hidden="true"></span>
          <div><strong data-tray-title>剪贴桥在托盘运行</strong><p data-tray-detail>即改即存 · 关闭不退出</p></div>
        </div>
      </aside>

      <main class="main">
        <div class="content" data-testid="settings-content">
          <header class="page-head">
            <div>
              <div class="eyebrow" data-page-eyebrow>当前模式 · 内网这一端</div>
              <h1 data-page-title>接收端设置</h1>
              <p data-page-desc>普通复制粘贴不受影响；完整信封拼回后按开关写回，直接 Ctrl+V。</p>
            </div>
            <div class="save-state is-hidden" role="status" aria-live="polite" data-testid="save-state" data-state="idle" data-key="" title="修改立即生效并自动保存">
              <svg class="icon" width="12" height="12" aria-hidden="true"><use href="#i-check"></use></svg>
              <span data-save-text>已保存</span>
              <button class="save-retry" type="button" data-action="retry-save" data-testid="save-retry" hidden>重试</button>
            </div>
          </header>
          <div class="page-alert" role="alert" data-save-alert data-testid="save-error" hidden>${icon("i-alert")}<span data-save-alert-text></span></div>
          <div class="page-body" data-page-body></div>
        </div>
      </main>
    </div>`;
}

export type { IconName };
