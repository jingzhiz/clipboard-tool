# 剪贴桥 ClipboardBridge

常驻托盘的跨内外网剪贴板工具：**外网复制，内网直接粘贴**。

它把截图、图片、文件或文件夹压缩编码成一段以 `@@XCB1|` 开头的文本信封，走现有的跨网文本通道；内网侧识别信封后解码落盘，并把原生内容（图片 / 文件 / 文本）写回剪贴板，直接 `Ctrl+V` 即可。无需打开主窗口，不注册全局热键，也不模拟按键。

![剪贴桥 UX V3 发送端设置窗口](docs/tauri/screenshots/ux-v3-settings-sender.png)

## 功能

- **发送端 / 接收端** 双模式，在设置里用「方向」下拉切换，不绑定网络；托盘图标右下角**橙点=发送端、蓝点=接收端**，托盘菜单不切方向。
- **本机优先**：发送端复制文件/文件夹后先在后台准备，期间剪贴板保持原样、本机照常粘贴。准备好后，Windows 先登记一份**延迟渲染**的 `@@XCB1|` 纯文本信封供跨网通道读取；通道首次读取后给予 600 ms 宽限，再把原始文件/图片写回剪贴板（桌面云通道实测约 0.6 秒），无人读取时 1.5 秒保底还原。若通道一直未读取，或本机粘贴在准备完成后的交接窗口内抢先成为首个读取者，本次粘贴会得到信封文本；之后剪贴板会自动还原。纯文本不改写、不打包。macOS Beta 暂保留原生内容与信封并存。
- 自动把**文件、文件夹**（ZIP）与截图、图片编码成信封。默认打包上限 50 MB（可调 1–1024 MB）；超过阈值 25 MB 自动**分块发送**，每块默认 5 MiB、间隔 300 ms，每一块都走延迟信封交接，全部完成或停止后还原本机原生内容。接收端自动拼接、校验 SHA-256；缺块时提示重发，发送端托盘可在有上次任务时「重发『文件名』」。
- 接收端自动**写回原生剪贴板**：文件 → 文件列表，图片 → 位图 + 图片文件，文本 → 文本。写入后的 4 秒内会防止刚结束的通道事务把原生内容覆盖为空或旧信封，同时不打断用户新复制的内容。
- 含可执行文件等风险扩展名的文件包只保存、不写回（可在设置里允许）。
- 图片编码自动处理，不再要求选择格式 / 质量 / 最大边；发送端设置只保留「文件与文件夹」「图片与截图」开关与打包分块策略。
- **即改即存**的设置窗口：900×640，单个方向下拉、发送端「准备内容 / 打包与分块」与接收端「收到后 / 最近接收」等高双卡、贴底通栏「通用」、签名「Powered by jingzhi」；无「确定 / 取消」，保存失败自动回滚。
- **反馈清楚可恢复**：准备中 / 已准备好共用一条 Toast 原地更新（加载态至少 500 ms），分块显示「x/y 块」可停止；超限仍可本机粘贴；已就绪只说等待通道同步，没有回执不说已送达。接收端「最近接收」展示已写回 / 仅保存 / 缺块，可再次粘贴或打开位置。
- **首次启动**显示「这台电脑怎么用？」两卡选择方向；之后普通手动启动仍有约 3 秒模式提示，登录自启 `--startup` 保持静默。
- 开机自启、单实例（再次启动唤起设置窗）、接收文件保留期清理、日志轮转。
- 保持 `@@XCB1|` 文本信封协议兼容（用于与 1.0.0 等既有实现互通）。

## 技术栈

- **桌面壳**：Tauri 2（Rust 1.94+）
- **前端**：TypeScript + Vite，原生 DOM（无 UI 框架）
- **核心**：`clip-core` 纯 Rust 库（信封、组装、ZIP、图片、设置、收发引擎）
- **平台层**：Windows Win32 剪贴板 API（`windows-sys`）/ macOS AppKit `NSPasteboard`（`objc2`，Beta）
- **打包**：Windows NSIS（含离线 WebView2 安装器）；macOS `.app` / `.dmg`（Beta，未签名）

仓库当前包含 **Tauri 2 实现（UX V3）**。1.0.0 的 C# / WinForms 源码、二进制、构建脚本及旧 QA 工具已从当前树移除，仅保留于 Git 历史与 [`CHANGELOG.md`](CHANGELOG.md)；历史协议向量仍保存在 `clip-core` 测试夹具中用于回归。

## 使用指引

### 模式

| 模式 | 用途 | 放哪台电脑 |
| --- | --- | --- |
| 发送端（外网） | 复制文件 / 图片 / 截图 → 自动编码为信封文本 | 外网电脑 |
| 接收端（内网） | 收到完整信封 → 自动还原并写回剪贴板 | 内网电脑 |

### 流程

1. 外网电脑与内网电脑第一次启动时，在「这台电脑怎么用？」选 **发送端 / 接收端**；之后可在设置左侧「方向」下拉切换。默认值仍是接收端。
2. 外网正常复制（`Ctrl+C`）截图、图片、文件或文件夹：后台准备期间本机 `Ctrl+V` 仍是原内容；准备好后 Windows 以延迟渲染提供 `@@XCB1|…` 信封文本，通道首次读取后 600 ms 宽限还原原生（无人读取时 1.5 秒保底）。交接窗口内本机粘贴若抢先读取会得到信封文本，随后自动还原。大文件会按阈值分块逐块交接；进度面板可「停止发送」。
3. 用你惯用的跨网文本通道把剪贴板文本送到内网电脑。
4. 内网收到完整信封后自动把原生内容写回剪贴板，在目标窗口 `Ctrl+V` 即可。
5. 托盘菜单 **设置…** 打开设置窗口：发送端可开文件/图片自动准备、设打包上限（默认 50 MB）、自动分块阈值（默认 25 MB）与每块大小（默认 5 MB）；接收端可设收到后自动放入剪贴板、是否允许写回可执行文件包（默认只保存）、查看最近接收；底部通用卡保留开机自启动、接收保留期、接收目录与打开。改动即时生效并自动保存。

### 常用入口

- **Windows**：托盘图标右下角橙/蓝点表示发送/接收；右键菜单（不切方向）；双击托盘图标打开设置。
- **macOS**（Beta）：菜单栏图标左键弹菜单；「设置…」打开设置窗口。
- 托盘菜单按模式只显示当下可用项：接收端「粘贴最近接收」（有最近接收时）、发送端「重发『文件名』」（有上次任务且不在发送时），随后是「打开接收目录」「设置…」「退出剪贴桥」；不再显示灰置占位或方向单选项。

### 数据位置

- Windows：`%LOCALAPPDATA%\ClipboardBridge`（`settings.json`、`Received\`、`logs\bridge.log`）
- macOS：`~/Library/Application Support/ClipboardBridge`
- 可用环境变量 `CLIPBOARD_BRIDGE_DATA` 覆盖数据目录（便携 / 测试用）。

### 注意事项

- 信封是 **gzip + Base64 编码，不是加密**；跨网通道及审计能看到内容。
- 不要同时运行多个会监听剪贴板或共用同一 `settings.json` 的桥接程序。
- 接收文件默认保留 3 天（可设 7 天 / 30 天）；最近 10 次接收在进程内保留。

## 本地开发

### 环境准备

- Rust ≥ 1.94 与 Cargo（Windows 需 MSVC Build Tools；macOS 需 Xcode Command Line Tools）
- Node.js 22+ 与 npm
- Windows 需 WebView2 Runtime（Windows 11 自带；Windows 10 安装包内含离线安装器）
- macOS 需 ≥ 12.0

### 运行与打包

```powershell
cd desktop
npm install

npm run tauri dev     # 开发模式运行
npm run tauri build   # 构建发布产物（先落在 desktop/src-tauri/target/release）
npm run release:collect  # 将成品同步到仓库根目录 release/
```

Windows 本机构建后，执行 `npm run release:collect` 会把带版本号的可直接运行文件 `ClipboardBridge_<x.y.z>_x64.exe`、NSIS 安装包 `ClipboardBridge_<x.y.z>_x64-setup.exe` 和 `SHA256SUMS.txt` 复制到仓库根目录的 `release/`；也可用 `npm run release:build` 一步完成构建并收集。版本号以 `desktop/src-tauri/tauri.conf.json` 为唯一来源，旧版本的生成产物会被清理。`release/` 是本地生成的成品目录，已在 `.gitignore` 中忽略，不提交 Git。原始构建输出仍保留在 `desktop/src-tauri/target/release/`。

设置页右上角与首次启动页页脚会显示当前应用版本（`v<x.y.z>`），便于对照安装包和日志排查问题。

> **发布构建必须启用 Tauri 的自定义协议**：请使用 `npm run tauri build` / `npm run release:build`，或显式执行 `cargo build --release -p clip-desktop --features tauri/custom-protocol`。直接 `cargo build --release` 未启用该特性，产物会去加载开发服务器 `http://127.0.0.1:1420`，只能在 Vite 开发服务运行时使用，不是可分发版本。`npm run tauri dev` 与普通 debug 构建同样依赖 Vite 开发服务。

macOS 的 `.app` / `.dmg` 由 `.github/workflows/ci.yml` 在 macOS runner 上以 universal 目标构建（当前未在真机验证，Beta）。CI 上传的 Windows 可执行文件与 macOS 镜像统一使用带版本号的文件名：`ClipboardBridge_<x.y.z>_x64.exe`、`ClipboardBridge_<x.y.z>_universal.dmg`。

常用测试命令：

```powershell
cd desktop
npm test                # 前端纯逻辑单测（Vitest）
npm run build           # tsc 类型检查 + Vite 生产构建
cd src-tauri
cargo test --workspace  # clip-core + 平台纯逻辑 + 壳层单测
cargo test -p clip-core # 核心协议/归档/设置/收发状态机 + 冻结 golden 向量回归
```

真实 Windows 桌面 E2E（真剪贴板、V2 `qa_oracle` 往返核对、发送/接收）见 [`docs/tauri/E2E_TAURI.md`](docs/tauri/E2E_TAURI.md)。E2E 只依赖已构建的 V2 应用与 `clip-core` 的 `qa_oracle` 示例：

```powershell
cd desktop/src-tauri
cargo build -p clip-core --example qa_oracle --offline
```

### 项目结构

```
desktop/                              Tauri 2 桌面实现
  src/                                TypeScript 前端（设置窗 / 进度浮窗 / toast）
  src-tauri/src/                      Tauri 壳层（窗口、托盘、IPC、actor、日志）
  src-tauri/crates/clip-core/         平台无关核心（协议 / 归档 / 图片 / 设置 / 收发引擎）
    examples/qa_oracle.rs             E2E 使用的协议适配器（JSON ↔ clip-core 公共 API）
    tests/golden.rs + tests/fixtures/ 冻结的协议 golden 向量回归
  src-tauri/crates/clip-platform-windows/  Windows 剪贴板平台层
  src-tauri/crates/clip-platform-macos/    macOS 剪贴板平台层
docs/tauri/                           设计文档、原型、截图与验收证据
qa/e2e-tauri.ps1                      Windows 真实剪贴板桌面 E2E
.github/workflows/ci.yml              Windows / macOS 持续集成
CHANGELOG.md                          版本变更记录
```

### 进一步阅读

- [`docs/tauri/TECH_PLAN.md`](docs/tauri/TECH_PLAN.md)：架构、协议对照、平台适配、IPC 与构建（规划设计稿，实际实现以 `desktop/` 为准）
- [`docs/tauri/UI_DESIGN.md`](docs/tauri/UI_DESIGN.md) 与 [`docs/tauri/prototype/`](docs/tauri/prototype/)：界面设计与可交互原型
- [`docs/tauri/UX_V3_DRAFT.md`](docs/tauri/UX_V3_DRAFT.md)：**已进入生产**的 UX V3 体验修订口径、实现清单与自动化验证结果（本机优先异步反馈、最近接收、新标志、托盘色点、「Powered by jingzhi」签名；原型保留作设计追溯）
- [`docs/tauri/APP_IPC.md`](docs/tauri/APP_IPC.md)：壳层命令与事件契约
- [`docs/tauri/DEV_API.md`](docs/tauri/DEV_API.md)：`clip-core` 对外 API、平台 trait 与调用示例
- [`docs/tauri/GOLDEN.md`](docs/tauri/GOLDEN.md)：冻结 golden 向量、Rust 回归测试与协议兼容性差异
- [`docs/tauri/E2E_TAURI.md`](docs/tauri/E2E_TAURI.md)：Windows 真实桌面 E2E 的使用、覆盖范围与最近一次实测结果
- [`CHANGELOG.md`](CHANGELOG.md)：版本变更记录

## 信封格式（`@@XCB1|`）

单行 ASCII，无空格：

```
@@XCB1|ID=<16位hex>|P=<第几块>|N=<总块数>|T=<F|I|T>|NM=<base64url名称>|SM=<sha256>|SZ=<原始字节数>|Z=G|D=<base64url的gzip片段>
```

- `T`：`F` 文件 / 文件夹包（ZIP）、`I` 图片、`T` 文本。
- 多块的 `D` 按 `P` 拼接后 base64url 解码、gzip 解压，并校验长度与 SHA-256；任何截断、篡改、校验失败都会拒绝。
- 解析时容忍通道插入的换行与空格；zip-slip、风险扩展名、解压大小都有上限保护。
