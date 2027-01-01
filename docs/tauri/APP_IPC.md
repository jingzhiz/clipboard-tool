# 剪贴桥 Tauri 2 · App 壳层 IPC 契约（APP_IPC）

> 归属：app-dev（`desktop/src-tauri/src/**`）。状态：**2027-01-01 UX V3 生产契约**（与 `desktop/src-tauri/src/**`、`desktop/src/ipc.ts`、`desktop/src/types.ts` 对齐；设计见 [`UX_V3_DRAFT.md`](UX_V3_DRAFT.md)，有差异以代码为准）。
> 相关：`TECH_PLAN.md` §4、§5；`UI_DESIGN.md` §2、§4、§6、§7；`DEV_API.md`（clip-core 导出）。

## 1. 窗口（全部 Rust 侧创建，`visible(false)` 起步）

三个 webview 均加载同一 `index.html`，通过 query 区分：

| label | URL | 初始 inner 尺寸 | 样式/行为 |
| --- | --- | --- | --- |
| `settings` | `index.html?win=settings` | **900×640**（可缩放，最小 880×620） | 原生标题栏/窗控，标题「剪贴桥」；`CloseRequested` → `prevent_close()` + `hide()`，不销毁、不退出；显示用 `show()+set_focus()`（Windows 最小化则先 `unminimize`） |
| `progress` | `index.html?win=progress` | **360×180** | 无边框、透明、置顶、跳过任务栏、不可聚焦、不可缩放、无阴影；显示时定位到主显示器**工作区右下角**（右/下各 16 logical px，避开任务栏）；初始隐藏 |
| `toast` | `index.html?win=toast` | **412×116** | 无边框、透明、置顶、跳过任务栏、不可聚焦、不可缩放、无阴影、**点击穿透**（`ignore_cursor_events(true)`）；显示时定位到主显示器工作区**右下角**（右/下 16 logical px）；若进度浮窗当时可见则上移让位；初始隐藏 |

约定：

- query 保留已实测可用（Tauri 2 用 `Url::join` 保留 query），除此之外 Rust 还在每个 webview 里注入初始化脚本 `window.__WIN__ = "settings" | "progress" | "toast"` 作为兜底。前端请用
  `new URLSearchParams(location.search).get("win") ?? window.__WIN__` 判断窗口。
- 三个窗口页面根元素背景必须透明（`html,body{background:transparent}`，透明窗内由页面自绘卡片/圆角/阴影），toast/progress 内容应正好铺满窗口尺寸（窗口大小固定）。
- `toast` 窗口是**点击穿透**的：页面里可画的「关闭」按钮不可点击（TECH_PLAN §4.2 要求），toast 的消失只由 Rust 的 `durationMs` 定时或新 toast 覆盖控制。
- `progress` 窗口不抢焦点；页面「收起 ×」→ `invoke("dismiss_progress")`。收起后**同一传输 id 的后续进度不再重新弹窗**（后台继续接收），直到新 id 或进度清空。
- 窗口创建、显示/隐藏、定位、托盘 tooltip 全在 Rust 侧；前端不需要 `window` 权限（`capabilities/default.json` 只给 `core:default` + `core:event:default`）。
- **就绪握手 `frontend-ready`（前端 → Rust，经 `emit("frontend-ready", { window: "settings" | "progress" | "toast" })`）**：前端注册完 `listen` 之后必须发一次。Rust 在 **创建任何 webview 之前**注册该监听，并在同一阶段 `manage(AppCtl)`（actor 线程随后启动，早期命令请求先在通道排队），确保隐藏窗口快速初始化时既不会丢掉首次握手，也不会遇到 `get_settings` 的 `state not managed`。actor 收到后：`settings` → 重发 `settings` + `state-changed`；`progress` → 若当前有未收起的进度则 `show` 进度窗并重发 `receive-progress`；`toast` → 若当前 toast 仍在其 `durationMs` 内则 `show` toast 窗并重发 `toast`；若没有仍有效的实时 toast 且存在待显示的启动提示，则显示启动提示（3 s）。用于兜住「事件早于前端监听」的启动竞态。

## 2. IPC 命令（`invoke`，Tauri 2 默认把 Rust 参数名的 snake_case 映射为 JS **camelCase**）

| 命令 | JS 参数 | 返回（JSON，camelCase） | 说明 |
| --- | --- | --- | --- |
| `get_settings` | 无 | `SettingsView` | 只读；可随时调用 |
| `save_settings` | `{ settings: Settings, baseRevision: number }` | `SaveOutcome` | 即改即存；`settings` 必须是完整 17 字段对象；`baseRevision` 必须等于当前 `view.revision` |
| `get_state` | 无 | `RuntimeView` | 启动/重连/窗口显示时同步 |
| `open_dir` | `{ kind: "received" \| "data" \| "logs" }` | `null` 或错误字符串 | 仅白名单枚举，Rust 解析固定绝对路径后用 opener 打开 |
| `open_notification_settings` | 无 | `null` 或错误字符串 | 仅 macOS 打开系统通知设置；其它平台返回错误 `"unsupported"` |
| `dismiss_progress` | 无 | `null` 或错误字符串 | × 收起进度浮窗（不中断接收）；同一 id 后续进度不重弹 |
| `dismiss_toast` | `{ token: number }` | `null` 或错误字符串 | 仅当 `token` 是当前 toast 时隐藏；不匹配则忽略并成功返回（防旧定时器/旧按钮关掉新 toast） |
| `stop_sending` | 无 | `boolean` | 停止当前发送分块并保留可重发任务（「停止发送」按钮） |
| `paste_received` | `{ id: string }` | `boolean` | 「最近接收」的再次粘贴：恢复对应记录并返回是否成功 |
| `complete_first_run` | `{ mode: "sender" \| "receiver" }` | `null` 或错误字符串 | 首次启动选择方向：保存模式、置 `firstRun=false`、切回正式标题 |
| `open_settings` | `{ focus?: string \| null }` | `null` 或错误字符串 | 显示并聚焦设置窗；`focus="maxAutoPackMegabytes"` 定位打包上限，`"sender"` 定位方向下拉 |
| `open_received` | `{ id?: string \| null }` | `null` 或错误字符串 | 打开接收目录；带最近记录 `id` 时尽量定位到该条 |
| `resize_toast` | `{ height: number }` | `null` 或错误字符串 | 根据当前 toast 内容高度调整浮窗（夹取到安全范围） |
| `set_settings_title` | `{ firstRun: boolean }` | `null` 或错误字符串 | 按是否首次启动更新原生标题（`ClipboardBridge / 开始使用` 或 `/ 设置`） |

（`pick_folder` 不注册、不实现。）

### 2.1 数据结构

```ts
type Mode = "sender" | "receiver";
type ImageEncoding = "auto" | "png" | "jpeg";
type ToastLevel = "info" | "success" | "warn" | "error";

interface Settings {            // 与 settings.json 完全同形（clip-core::settings::AppSettings）
  mode: Mode;
  autoPackFiles: boolean;
  autoPackImages: boolean;
  imageEncoding: ImageEncoding;
  jpegQuality: number;          // 40..100
  maxImageDimension: number;    // 0..16384
  maxAutoPackMegabytes: number; // 1..1024（默认 50）
  chunkingEnabled: boolean;
  chunkThresholdMegabytes: number; // 1..100（默认 25）
  chunkPayloadChars: number;    // 10000..20971520（默认 5*1048576 = 5242880）
  chunkIntervalMs: number;      // 200..5000（界面不暴露）
  textOnlyClipboardWrite: boolean;
  restoreNativeAfterSend: boolean;
  autoRestoreOnReceive: boolean;
  allowExecutablePaste: boolean;
  receiveRetentionDays: 3 | 7 | 30;
  autoStart: boolean;
}

interface SettingsView {
  revision: number;             // u64；每次成功且有变化的保存 +1（含托盘切模式）
  settings: Settings;           // 权威值（normalise 夹取后）
  receivedDir: string;          // 绝对路径
  dataDir: string;              // 绝对路径
  logPath: string;              // 绝对路径（<data>/logs/bridge.log）
  platform: "windows" | "macos";
  autostartEffective: boolean;  // 插件 is_enabled() 的实际值
  notificationStatus: "granted" | "denied" | "not_determined" | "unknown" | "not_supported";
  firstRun: boolean;           // 首次安装且手动启动、尚未完成方向选择
}

interface RuntimeView {
  mode: Mode;
  sending: boolean;             // 发送任务进行中
  hasLastJob: boolean;          // 可「重发上一个文件」
  autostartEffective: boolean;
  notificationStatus: string;
  revision: number;
  preparing: boolean;          // 发送端后台正在准备（不阻塞本机粘贴）
  recent: RecentEntry[];       // 最近接收读模型，见下
}

interface RecentEntry {
  id: string;
  name: string;
  kind: string;
  status: "restored" | "saved" | "blocked" | "missing";
  sizeBytes: number;
  ageSeconds: number;
  received: number;            // 缺块行：已收到块数；完成行 0
  total: number;
  missingCount: number;
  stalled: boolean;
}

interface SaveOutcome {
  ok: boolean;
  view: SettingsView;           // 任何路径都带权威视图（失败时是回滚后的旧设置 + 实际 autostart 状态）
  error?: { code: string; message: string };  // ok=false 时必有；ok=true 时无此字段
}
```

`notificationStatus` 约定（首版）：Windows 恒为 `"not_supported"`（Windows 用自绘 toast 浮窗，不用系统通知）；macOS 在系统通知能力未接通前为 `"unknown"`（后续若接入 UNUserNotificationCenter 再改为 granted/denied/not_determined）。

### 2.2 `save_settings` 语义

1. actor 串行处理；`baseRevision != 当前 revision` → `ok:false, error.code="conflict"`，不改任何状态。
2. 归一化（夹取/非法枚举回落）；若归一化后与当前设置完全一致 → `ok:true`，当前 `view`（revision 不变、不落盘、不 emit）。
3. 若 `autoStart` 变化：先调 autostart 插件 enable/disable；失败 → 不写盘、不改状态，查一次实际 `autostartEffective`，返回 `ok:false, error.code="autostart_failed"` + 旧设置权威 view。
4. 原子写 `settings.json`；失败 → 回滚 autostart（按旧设置重新 enable/disable），保留旧 settings，返回 `ok:false, error.code="save_failed"` + 权威 view（含回滚后的实际 `autostartEffective`）。
5. 成功才提交：`revision+1`、更新托盘图标/菜单/窗口、取消/清理受影响的进行中任务（模式变化取消发送并收起进度）、必要时 `cleanup_old_received(true)`；随后 `emit("settings", SettingsView)` 与 `emit("state-changed", RuntimeView)`。若 `mode` 实际变化，额外发出一条采用 V3 无品牌紧凑样式的 Info toast，说明新模式的用途与能力。
6. 前端单飞串行 + latest-pending（见 TECH_PLAN §4.4）：失败/conflict 一律以 `outcome.view.settings` 回填表单。
7. 错误码：`conflict`、`autostart_failed`、`save_failed`、`invalid_settings`（设置 JSON 缺失/类型错误/解析失败）、`internal`（actor 超时/已退出等）。
8. 会取消/清理进行中任务的白名单：`mode` 改变、`autoPackFiles`、`autoPackImages`、`chunkingEnabled`、`textOnlyClipboardWrite` 任一变化 → `sender.cancel()` 并清空发送进度/tooltip；`mode` 改变另外收起进度窗并清空接收进度。`receiveRetentionDays` 改变 → `receiver.cleanup_old_received(true)`。成功保存后总是重建托盘菜单、更新 tooltip、emit `settings` 与 `state-changed`。
9. `settings` 参数按 **JSON 值** 传给 actor，由 actor 用 `clip_core::parse_settings_bytes` 校验/解析（`AppSettings` 只实现 `Serialize`，不实现 `Deserialize`）；前端仍必须传完整对象。

## 3. 事件（Rust → 前端，`listen(name, cb)`；载荷字段全部 camelCase）

| 事件名 | 载荷 | 触发时机 |
| --- | --- | --- |
| `settings` | `SettingsView` | `save_settings` 成功且有变化；托盘切换模式成功；actor 启动后；收到 `frontend-ready{window:"settings"}` 时 |
| `state-changed` | `RuntimeView` | 上述保存/切模式后；发送开始/结束、进入准备、最近接收或停滞状态变化；任何 actor 判定运行态变化 |
| `send-progress` | `{ visible: true, name: string, index: number, total: number } \| { visible: false }` | 发送进度变化；`hidden` 只含 `visible:false` |
| `receive-progress` | `{ visible: true, id: string, name: string, received: number, total: number, missing: number[], stalled: boolean } \| { visible: false }` | 接收进度/停滞状态变化；`hidden` 只含 `visible:false`；`dismiss_progress` 后也会 emit `{visible:false}` |
| `receive-completed` | `{ id: string, name, kind: "files"\|"image"\|"text", saved, restored }`（`CompletedSummary`） | 引擎 `ReceiveCompleted` 时（不保证含正文/路径） |
| `toast` | `ToastEvent`：`{ token, kind: "sender"\|"receiver", level, variant: "info"\|"loading"\|"prepared"\|"progress"\|"stopped"\|"warning"\|"success", title, body, note, index?, total?, action?, durationMs, update? }` | 收到 `EngineEvent::Toast`、手动启动提示或模式切换提示时；`token` 标识一条 toast，`update:true` 表示同 token 原地改写（loading→prepared/progress/stopped），不是先关再弹；`durationMs` 后 Rust 隐藏 toast 窗口 |
| `frontend-ready`（前端 → Rust） | `{ window: "settings" \| "progress" \| "toast" }` | 前端监听器挂载完成；Rust 在创建窗口前监听，见 §1 握手说明 |

说明：

- 广播事件（`app.emit`）会发给所有窗口；各窗口只监听自己需要的频道即可。
- 所有载荷 < 1 KiB：不含剪贴板正文、文件内容、路径列表。`name`/`id` 为引擎给的文件名/传输 ID。
- UX V3 toast 由引擎生成结构化 `ToastSpec`：标题/正文/补充行与可选动作（`action: "stop-sending" \| "open-settings" \| "open-position" \| "paste-received"` + `label` + `target`），前端 `toast.ts` 负责图标、模式色、进度线和按钮，不再显示品牌/端名/内外网；无回执的文案只说“等待通道同步”。loading 有 500 ms 最短展示，结果可同 token 原地更新；新 toast 覆盖时重置隐藏期限（旧期限不会隐藏新 toast）。
- 托盘 tooltip 更新不需要前端参与；`send-progress` 仅作为前端状态同步（设置窗也可显示发送状态）。

## 4. 托盘菜单

主菜单（原生 `TrayIconBuilder`，id `"main"`，**不再包含方向切换项**）：

1. 发送端且任务可重发时：`重发「<文件名>」`；接收端且有最近接收时：`粘贴最近接收`。无对应任务时**整个菜单项不出现**，不显示灰置占位。
2. `打开接收目录`
3. `设置…`（显示并聚焦设置窗）
4. ── 分隔
5. `退出剪贴桥`（唯一真正退出入口；置 quit 标志 → 通知 actor 收尾 → `app.exit(0)`）

方向由托盘图标右下角色点表达：橙点=发送端、蓝点=接收端。各平台使用 `desktop/src-tauri/icons/tray-{sender,receiver}.rgba` 的 32px 蓝底双端标志，`update_menu` 随模式调用 `tray.set_icon`（macOS 不再使用单色 template 图标；真机菜单栏观感待验证）。平台差异：Windows 左键不弹菜单，只响应左键 **DoubleClick** 打开设置；macOS 左键弹菜单，`ActivationPolicy::Accessory`。系统原生菜单宽度由 OS 绘制，原型 260 px 仅作视觉参考；菜单在模式/可用性变化时重建。

## 5. 启动 / 单实例 / 自启 / 退出

- **单实例**：`tauri-plugin-single-instance`（最先注册）。第二实例 argv 含 `--startup` → 静默忽略；否则首实例显示并聚焦设置窗。随后第二实例退出。
- **自启**：`tauri-plugin-autostart`，参数 `--startup`，app 名 `ClipboardBridge`。启动同步：`settings.autoStart == true` → `enable()`（重写为当前 exe）；`false` 且 `is_enabled()` → `disable()`；失败只记日志不改 settings，`autostartEffective` 反映实际值。保存时仅 `autoStart` 变化才调插件（见 §2.2）。
- **退出**：`RunEvent::ExitRequested` 且非显式 quit 时 `api.prevent_exit()`；托盘「关闭剪贴桥（退出）」置 quit 标志并 `app.exit(0)`；`RunEvent::Exit` 中向 actor 发 Shutdown（队列 FIFO，先做完在途命令）并 join，停下 Windows 平台 worker（`WindowsClipboard::shutdown()`）、释放两个引擎与设置句柄，日志每行即时 flush。
- **首次启动**：设置文件为 `Missing` 且手动启动时 `firstRun=true`，隐藏设置窗并显示两个结果卡（发送端 / 接收端），选择后经 `complete_first_run` 保存模式并回到设置界面。`--startup` 登录自启静默；已有实例收到普通第二实例只打开设置窗。
- **普通启动反馈**：非首次的手动启动仍会设置一次性 `startup_hint_pending`；toast 前端就绪后，若没有正在显示的实时 toast，则由 actor 显示约 3 s 的 V3 样式模式提示（无品牌/端名/内外网元信息），之后只驻留托盘。`--startup` 登录自启完全不显示设置窗或 toast。

## 6. 路径 / 日志 / 通知

- 数据目录：`CLIPBOARD_BRIDGE_DATA`（非空）优先；Windows `%LOCALAPPDATA%\ClipboardBridge`；macOS `~/Library/Application Support/ClipboardBridge`。启动创建 `<data>`、`<data>/logs`、`<data>/Received`。
- 日志：`<data>/logs/bridge.log`，约 2 MiB 轮转到 `bridge.old.log`（只留 1 个旧文件）；UTF-8 无 BOM；格式 `yyyy-MM-dd HH:mm:ss.SSS [LEVEL] message`（本地时间）；写失败吞掉；**永不记录剪贴板正文/payload/文件内容**。
- 通知：Windows 统一用自绘 `toast` 浮窗（不依赖系统通知/权限），`notificationStatus="not_supported"`；macOS 首版**降级**为同一 `toast` 浮窗，`notificationStatus="unknown"`，系统 `UNUserNotificationCenter` 集成仍是 TODO。`open_notification_settings` 在 macOS 上用 `/usr/bin/open "x-apple.systempreferences:com.apple.preference.notifications"` 做**尽力而为**的深链（beta，未在真机验证）；其它平台返回 `Err("unsupported")`。
- 平台接入：Windows `WindowsClipboard::new(|seq| tx.send(ActorMsg::Clipboard(seq)))`（worker 线程回调，只投递消息不阻塞）；macOS `MacClipboard::new(|job| app_handle.run_on_main_thread(job))`。平台变化：`seq == change_count().unwrap_or(回调 seq)`，若等于 `sender.last_own_sequence()` 或 `receiver.last_own_sequence()` 则**忽略**（不通知引擎、不读快照）；否则立即 `sender.notify_external_change()`，约 50 ms 后 `platform.read(ReadFlags::ALL)`，若快照 `sequence` 仍是自己写入的 seq 则丢弃；发送模式 → `sender.on_clipboard_snapshot(snapshot)`；接收模式且 `ClipboardContent::Text` → `receiver.on_text_snapshot(snapshot)`。两引擎每 50 ms `tick(clock.now())`。macOS 因无变化通知，由 actor 每 300 ms 轮询 `change_count`，变化时走同一路径（读取走注入的主线程 dispatcher）。

## 7. 已知 TODO / 待对接

- [x] clip-core API 见 [`DEV_API.md`](DEV_API.md)（2027-01-01 对齐源码）；actor 封装在 `actor.rs`，若 core 导出名变化只改适配层。
- [ ] macOS（beta，未真机编译/验证）：`MacClipboard` dispatcher 注入、300 ms `change_count` 轮询已接入；UNUserNotificationCenter 系统通知未集成（降级 toast 窗，`notificationStatus="unknown"`）；`Info.plist` LSUIElement / 无 Dock 图标未接线。
- [ ] 托盘菜单「粘贴最近接收」只反映**本次进程内**的完整接收记录（`receiver.has_completed()`），重启后为禁用；「重发上一个文件」反映 `sender.has_last_job()`，发送中禁用。
- [x] 前端在 mount 时自行用 `get_settings`/`get_state` 同步，并在监听器挂载后发送 `frontend-ready`；Rust 在创建窗口前订阅该握手，启动提示与最新 live toast 重放不再受首次 emit 竞态影响。
