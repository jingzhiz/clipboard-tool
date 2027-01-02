# 架构

ClipboardBridge 是把剪贴板内容变成文本信封、穿过只允许文本的跨网通道，再在另一端还原为原生剪贴板的桌面工具。当前实现基于 Tauri 2：一个桌面进程、一个 Rust 引擎线程，三个按需显示的 WebView 窗口。行为规范见 [UX](UX.md)，验证方式见 [TESTING](TESTING.md)。

## 代码分层

| 位置 | 职责 |
| --- | --- |
| `desktop/src/` | TypeScript + Vite + 原生 DOM。设置窗、进度浮窗、Toast 的呈现；设置草稿与自动保存；不含业务规则或协议解析。入口是 `main.ts`，Tauri 调用集中在 `ipc.ts`。 |
| `desktop/src-tauri/src/` | Tauri 壳层。`lib.rs` 负责启动装配；`actor.rs` 独占引擎、设置和平台状态；`windows.rs` / `tray.rs` 管理窗口、托盘和模式图标；`commands.rs` / `ipc.rs` 是 WebView 契约；`logging.rs` 写轮转日志。 |
| `desktop/src-tauri/crates/clip-core/` | 平台无关的纯 Rust 核心：`envelope`（XCB1 编解码）、`assembler`（多块多会话组装）、`archive`（ZIP 打包与安全解压）、`image`（图片编解码）、`settings`（默认值、归一、迁移、原子存储）、`paths`、`format`，以及同步状态机 `sender` / `receiver`。 |
| `desktop/src-tauri/crates/clip-platform-windows/` | `windows-sys` 实现的 Win32 剪贴板读写、格式监听、自绘浮层需要的 worker，以及 Windows 延迟渲染（deferred rendering）交接。 |
| `desktop/src-tauri/crates/clip-platform-macos/` | `objc2` 实现的 macOS 剪贴板与通知适配套件。目前是 **Beta**：纯逻辑有测试、CI 能交叉构建，真机剪贴板与通知未验收。 |
| `desktop/scripts/collect-release.mjs` | 从 Tauri 构建目录收集带版本号的 Windows 产物到 `release/` 并生成校验文件。 |
| `qa/e2e-tauri.ps1` | Windows 交互桌面上的真剪贴板 E2E 脚本；通过 `clip-core` 的 `qa_oracle` 示例对照协议。 |

运行时的关键边界是：WebView 不直接碰剪贴板或文件系统；Rust 壳层在单线程 actor 上串行处理剪贴板变化、引擎事件、设置保存和 IPC，再通过 Tauri 事件或命令返回值更新界面。

## 进程与窗口

- 单实例由 Tauri single-instance 插件保证。普通方式再次启动会唤起并聚焦设置窗；带 `--startup` 的登录自启实例保持静默。
- 启动时先准备数据目录和日志，再读取/修复设置、注册托管状态、创建隐藏窗口，最后启动 actor 线程。WebView 就绪握手与待发通知都在启动路径中排队，避免第一个 Toast 在监听器注册前丢失。
- `settings`：900×640 可调整大小，关闭只隐藏，不退出；`progress`：360×180 无边框置顶进度浮窗；`toast`：412 逻辑像素宽的浮层，外扩阴影区域。浮层位于主显示器工作区右下角，进度浮窗与 Toast 自动错开。
- 托盘图标带橙 / 蓝模式点。设置窗、首次启动和反馈 Toast 的视觉与文案以 [UX](UX.md) 为准。

## 协议与数据格式

信封是一行 ASCII 文本，无空格：

```text
@@XCB1|ID=<16位hex>|P=<第几块>|N=<总块数>|T=<F|I|T>|NM=<base64url名称>|SM=<sha256>|SZ=<原始字节数>|Z=G|D=<base64url的gzip片段>
```

- `T=F` 是文件/文件夹的 ZIP 包，`T=I` 是单张图片，`T=T` 是文本。发送端不会把普通纯文本复制打包成信封。
- 多块信封的 `D` 是同一段 `base64url(gzip(payload))` 的字符切片，按 `P` 拼接后再解码、解压，并校验长度与 SHA-256。每块各自带完整头字段。
- 解析会容忍通道插入的换行与空格，但拒绝非法 ID / 尾比特、截断、校验不符与异常 gzip。接收端限制会话数、缓冲与解压体积；ZIP 路径做穿越、设备和保留名检查，解压失败清理整个 stage 目录。
- 风险扩展名（如 `.exe`、`.bat`、`.ps1`）的包默认只保存、不写回剪贴板；设置项 `allowExecutablePaste` 可放开。
- 信封只是 gzip + Base64，**不是加密**。跨网通道和审计可见内容。
- `clip-core/tests/fixtures/` 中冻结的 golden 向量来自已退出当前树的 1.0.0 实现，是线格式兼容性的回归基线；当前源码同时保留该格式。

## 发送端：本机优先与延迟交接

1. 剪贴板监视发现新内容后，`SenderEngine` 按设置筛选文件、文件夹、图片（或截图）。准备（ZIP、图片编码、gzip、Base64）在后台进行，期间不修改剪贴板。
2. 提交准备结果前再次核对剪贴板序号：若用户已复制新内容，直接丢弃旧结果，不覆盖新剪贴板。
3. Windows 默认走**延迟渲染文本信封**。`clip-platform-windows` 用 `SetClipboardData(CF_UNICODETEXT, NULL)` 登记延迟文本并暂存字节；文本通道第一次 `GetClipboardData` 时系统发送 `WM_RENDERFORMAT`，worker 才把信封物化，并把本次序列号告知引擎。
4. 首次读取后 `DEFERRED_RESTORE_GRACE_MS = 600` ms，`SenderEngine` 写回原始 FileDrop / Bitmap 等原生格式；无人读取时 `NATIVE_RESTORE_DELAY_MS = 1500` ms 保底还原。多块发送的每块分别交接；全部完成、外部复制打断或点「停止发送」都会清理并还原本机原生内容。
5. 同一个 `CF_UNICODETEXT` 不能对不同读取者返回不同内容。因此在「准备完成到通道首次读取并还原」的短窗口内，如果本机 Ctrl+V 抢先成为首个读取者，会得到信封文本，随后剪贴板自动还原。这一边界不做按键拦截或钩子注入。若通道不读取剪贴板文本，信封不会自动出现；这由实际通道决定。
6. 纯文本兼容路径（立即写信封并延后还原）和原生优先路径仍在引擎中，供无延迟 promise 的宿主或测试使用。`textOnlyClipboardWrite` / `restoreNativeAfterSend` 只为 `settings.json` 兼容保留，归一化后由平台策略托管，界面不暴露。
7. macOS Beta 没有延迟 promise：目前把原生内容与信封文本并存写入剪贴板；真实跨机通道效果未验收。

默认体积策略：打包上限 50 MB（1–1024）；自动分块开启，阈值 25 MB（1–100）、每块 5 MiB（5,242,880 字符）、块间隔 300 ms。前后端默认值、校验范围和 Rust 归一化保持一致；旧 `settings.json` 沿用历史分块默认时升级到新默认，自定义值保留。

## 接收端：组装、落盘与写回

- `ReceiverEngine` 只处理看起来像完整信封的剪贴板文本；`EnvelopeAssembler` 按传输 ID 并行累积乱序分块，校验完整后调用解压与解码。缺块会显示「已收到 x/y 块」，停滞超时后进入最近接收的缺块行，新块到达可恢复。
- 文件类落到 `<data>/Received/<ID>/`：非风险包写回普通绝对路径文件列表；风险包默认仅保存。图片保存为 `Received/<ID>/...` 并写回位图（附带图片文件）；文本不落盘，直接写回。
- 原生写入成功后的 4 秒是**晚到覆盖保护窗**（每 350 ms 复核一次）。若通道事务紧接着把剪贴板覆盖为同一传输的信封或清空，就再写回原生内容；若用户复制了新内容或另一个传输的信封，立即让路。没有这个保护时，首次自动写回会被晚到文本覆盖，表现为 Toast 正常但第一次粘贴为空。
- 「最近接收」包含最近 10 条已完成记录（文件/图片落盘，文本仅在当前进程内）与停滞的缺块会话，提供再次粘贴或打开位置。已完成记录的最小元数据（ID、类型、显示名、大小、完成挂钟时间、顶层条目名）原子写入 `<data>/recent.json`；不保存正文、信封或内容字节。重启后恢复行并统一显示为「已保存」/「仅保存」，不会把上个进程的写回当成当前剪贴板；用户再次粘贴成功后才在当前进程标为「已写回」。缺少元数据文件（首次升级）或文件损坏时，从 `Received/` 最近修改的 10 个合法目录重建记录，旧 36 位 UUID 目录也可展示与再次粘贴。加载时只接受落在该 ID 目录下的单段顶层名，缺失条目跳过。接收目录按保留天数清理。

## 设置、数据与日志

- 数据目录：Windows 为 `%LOCALAPPDATA%\ClipboardBridge`，macOS 为 `~/Library/Application Support/ClipboardBridge`；环境变量 `CLIPBOARD_BRIDGE_DATA` 可覆盖（便携/测试）。目录包含 `settings.json`、`recent.json`、`Received/`、`logs/`。
- 设置修改即保存；保存按 revision 做并发保护，失败时界面回滚到后端值。损坏的设置文件先备份再回默认；未知字段忽略，旧字段兼容。
- 首次启动在设置文件缺失且普通手动启动时询问方向；完成后写回设置。
- `logs/bridge.log` 约 2 MiB 轮转到 `bridge.old.log`，日志不记录剪贴板正文。
- 开机自启使用 `tauri-plugin-autostart`，登录启动参数为 `--startup`。

## 构建与发布

当前版本号为 `2.0.2`，以 `desktop/src-tauri/tauri.conf.json` 为产物收集和前端显示的来源；升级时同时同步 `package.json`、各 Cargo 清单与锁文件。前端通过 Vite define 注入版本，设置页和首次启动页显示 `v<版本>`。

```powershell
cd desktop
npm ci
npm run tauri dev       # 开发
npm run release:build   # 正式构建 + 收集到仓库根 release/
```

- 发布必须使用 Tauri CLI 或显式启用 `tauri/custom-protocol`。裸 `cargo build --release` 不会嵌入前端资源，产物仍指向开发服务器。
- Windows 分发：`ClipboardBridge_<x.y.z>_x64.exe`（独立可执行文件）、`ClipboardBridge_<x.y.z>_x64-setup.exe`（NSIS，含 WebView2 离线安装器，按当前用户安装）及 `SHA256SUMS.txt`。`release/` 被 Git 忽略，只是本地构建产物。
- macOS 由 CI 构建 universal `.app` / `.dmg`，artifact 中命名为 `ClipboardBridge_<x.y.z>_universal.dmg`；未签名，Beta。
- CI 见 `.github/workflows/ci.yml`：Windows 跑前端测试/构建、Rust 格式与工作区测试、构建 oracle 和 release exe；macOS 跑前端与核心/平台纯逻辑测试并打包。真实交互桌面的剪贴板 E2E 不在 CI 内。

## 兼容性与边界

- 协议兼容目标是与已退出的 1.0.0 版本互通；旧版实现只保留在 Git 历史。当前树不保留旧源码、旧产物、旧原型或验收记录，历史由提交记录与标签查询。
- Windows 的延迟渲染、原生格式与接收保护已有真剪贴板和跨机桌面云通道验证；完整验收矩阵、已知缺口与 Mac 真机清单见 [TESTING](TESTING.md)。
- macOS 仍有未验收的运行时行为、通知授权、跨平台文件名等风险。不要把交叉编译通过或纯逻辑测试通过等同于 macOS 可用。
