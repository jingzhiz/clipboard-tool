# 剪贴桥 ClipboardBridge

常驻托盘的跨内外网剪贴板工具：**外网复制，内网直接粘贴**。

它把截图、图片、文件或文件夹压缩编码成一段以 `@@XCB1|` 开头的文本信封，走现有的跨网文本通道；内网侧识别信封后解码落盘，并把原生内容（图片 / 文件 / 文本）写回剪贴板，直接 `Ctrl+V` 即可。无需打开主窗口，不注册全局热键，也不模拟按键。

![剪贴桥设置窗口](docs/tauri/screenshots/settings-sender.png)

## 功能

- **发送端 / 接收端** 双模式，托盘菜单切换，不绑定网络。
- 自动把**文件、文件夹**（ZIP）与**截图、图片**编码为文本信封；纯文本不改写、不打包。
- 超过阈值自动**分块发送**，接收端自动拼接、校验 SHA-256；缺块可托盘菜单「重发上一个文件」。
- 接收端自动**写回原生剪贴板**：文件 → 文件列表，图片 → 位图 + 图片文件，文本 → 文本。
- 含可执行文件等风险扩展名的文件包只保存、不写回（可在设置里允许）。
- 图片编码可选 **自动 / PNG / JPEG**，可设 JPEG 质量与最大边长。
- **即改即存**的设置窗口：900×640、左侧分类、发送端与接收端同高切换；无「确定 / 取消」，保存失败自动回滚。
- **启动有反馈**：普通手动启动后右下角弹出约 3 秒模式提示（当前为发送端/接收端、能做什么、托盘点哪里打开设置）；登录自启 `--startup` 保持静默；托盘或设置里切换模式成功后也会提示新模式的用途。
- 开机自启、单实例（再次启动唤起设置窗）、接收文件保留期清理、日志轮转。
- 保持 `@@XCB1|` 文本信封协议兼容（用于与 1.0.0 等既有实现互通）。

## 技术栈

- **桌面壳**：Tauri 2（Rust 1.94+）
- **前端**：TypeScript + Vite，原生 DOM（无 UI 框架）
- **核心**：`clip-core` 纯 Rust 库（信封、组装、ZIP、图片、设置、收发引擎）
- **平台层**：Windows Win32 剪贴板 API（`windows-sys`）/ macOS AppKit `NSPasteboard`（`objc2`，Beta）
- **打包**：Windows NSIS（含离线 WebView2 安装器）；macOS `.app` / `.dmg`（Beta，未签名）

仓库当前只包含 **Tauri 2 V2 实现**。1.0.0 的 C# / WinForms 源码、二进制、构建脚本及旧 QA 工具已从当前树移除，仅保留于 Git 历史与 [`CHANGELOG.md`](CHANGELOG.md)；历史协议向量仍保存在 `clip-core` 测试夹具中用于回归。

## 使用指引

### 模式

| 模式 | 用途 | 放哪台电脑 |
| --- | --- | --- |
| 发送端（外网） | 复制文件 / 图片 / 截图 → 自动编码为信封文本 | 外网电脑 |
| 接收端（内网） | 收到完整信封 → 自动还原并写回剪贴板 | 内网电脑 |

### 流程

1. 外网电脑托盘菜单选 **发送端（外网）**；内网电脑选 **接收端（内网）**（首次启动默认接收端）。
2. 外网正常复制（`Ctrl+C`）截图、图片、文件或文件夹，剪贴板里变为 `@@XCB1|…` 信封文本；大文件会按阈值分块逐块写入。
3. 用你惯用的跨网文本通道把剪贴板文本送到内网电脑。
4. 内网收到完整信封后自动把原生内容写回剪贴板，在目标窗口 `Ctrl+V` 即可。
5. 托盘菜单 **设置…** 打开设置窗口：自动打包开关、图片格式 / 质量 / 最大边、分块阈值与每块大小、只写纯文本信封、发送后还原本地剪贴板、收到后自动写回、允许写回可执行文件、开机自启动、接收文件保留期等。改动即时生效并自动保存。

### 常用入口

- **Windows**：托盘图标右键菜单；双击托盘图标打开设置。
- **macOS**（Beta）：菜单栏图标左键弹菜单；「设置…」打开设置窗口。
- 托盘菜单：切换发送端 / 接收端、粘贴最近接收、重发上一个文件、打开接收目录、设置、关闭剪贴桥（退出）。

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

Windows 本机构建后，执行 `npm run release:collect` 会把可直接运行的 `clipboardbridge.exe`、NSIS 安装包 `ClipboardBridge_<版本>_x64-setup.exe` 和 `SHA256SUMS.txt` 复制到仓库根目录的 `release/`；也可用 `npm run release:build` 一步完成构建并收集。`release/` 是本地生成的成品目录，已在 `.gitignore` 中忽略，不提交 Git。原始构建输出仍保留在 `desktop/src-tauri/target/release/`。

> **发布构建必须启用 Tauri 的自定义协议**：请使用 `npm run tauri build` / `npm run release:build`，或显式执行 `cargo build --release -p clip-desktop --features tauri/custom-protocol`。直接 `cargo build --release` 未启用该特性，产物会去加载开发服务器 `http://127.0.0.1:1420`，只能在 Vite 开发服务运行时使用，不是可分发版本。`npm run tauri dev` 与普通 debug 构建同样依赖 Vite 开发服务。

macOS 的 `.app` / `.dmg` 由 `.github/workflows/ci.yml` 在 macOS runner 上以 universal 目标构建（当前未在真机验证，Beta）。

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
- [`docs/tauri/UX_V3_DRAFT.md`](docs/tauri/UX_V3_DRAFT.md)：**待确认**的 UX V3 体验修订草案（精简文案、异步反馈、最近接收、新标志、托盘菜单、「Powered by jingzhi」签名；界面与异步交互仅原型，生产仅已同步明确要求的默认参数与上限）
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
