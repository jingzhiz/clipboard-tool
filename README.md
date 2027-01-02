# 剪贴桥 ClipboardBridge

常驻托盘的跨内外网剪贴板工具：**外网复制，内网直接粘贴**。把文件、文件夹、截图或图片编码成 `@@XCB1|` 文本信封，走现有的跨网文本通道；内网拼回后还原为原生剪贴板内容。不打开主窗口也能用，不注册全局热键，不模拟按键。

当前是 **Tauri 2** 实现（版本 `2.0.2`）。Windows 为正式使用平台，macOS 仍是 Beta；1.0.0 的 C# / WinForms 实现只保留在 Git 历史。

## 能力

- **发送端 / 接收端**双模式，设置页用单个「方向」下拉切换；托盘图标以橙 / 蓝点表示模式，菜单不再切方向。
- **本机优先**：复制文件或图片后先在后台准备，准备期间剪贴板保持原样。Windows 准备好后以延迟渲染提供纯文本信封，通道首次读取后约 600 ms 写回原始文件 / 图片；无人读取时 1.5 秒保底还原。多块发送每块分别交接，完成或停止后都会还原本机。纯文本复制不改写、不打包。
- **安全的跨机传输**：协议兼容 `@@XCB1|`；接收端按传输 ID 拼块、校验 SHA-256 与解压边界，落盘到 `Received/<ID>/`，完整后自动写回剪贴板。缺块有提示，可停止发送或重发。
- **风险保护**：含 `.exe`、`.bat`、`.ps1` 等可执行文件的包默认只保存、不写回；接收后 4 秒内会防止通道晚到的文本把已写回的原生内容覆盖为空或旧信封，同时不抢占用户新复制的内容。
- **可操作的最近接收**：已写回可再次粘贴，仅保存可打开位置，缺块显示已收到块数与重发提示；列表卡内滚动，不撑高窗口。
- **不打断的反馈**：准备中 → 准备好共用一条 Toast 并在原地更新，加载态至少显示 500 ms；没有回执不说「已送达」；超限仍可本机粘贴；大文件分块有进度与停止按钮。
- 首次启动询问这台电脑的用途；之后支持开机自启、单实例、窗口关闭后继续托盘运行、接收保留期清理和日志轮转。
- 设置页与首次启动页显示应用版本，便于对应安装包和日志。

完整交互口径见 [体验规范](docs/UX.md)，内部实现见 [架构](docs/ARCHITECTURE.md)。

## 使用

| 模式 | 放在哪台电脑 | 做什么 |
| --- | --- | --- |
| 发送端（外网） | 外网电脑 | 复制文件 / 文件夹 / 图片 → 后台准备信封，供跨网文本通道发送 |
| 接收端（内网） | 内网电脑 | 收到完整信封 → 还原文件 / 图片 / 文本到接收目录与剪贴板 |

1. 首次启动选择「发送端」或「接收端」，或稍后在设置左侧「方向」切换。
2. 外网正常复制，等 Toast 提示准备好；在惯用的跨网文本通道里发送剪贴板文本。
3. 内网收到完整信封后会自动拼回：文件进接收目录并写回文件列表，图片写回位图，文本直接写回。到目标窗口 `Ctrl+V`。

托盘菜单只列当前可用项：接收端为「粘贴最近接收」「打开接收目录」「设置…」「退出剪贴桥」；发送端为「重发『文件名』」「打开接收目录」「设置…」「退出剪贴桥」。右键托盘可打开设置。

**数据目录**：Windows 为 `%LOCALAPPDATA%\ClipboardBridge`，macOS 为 `~/Library/Application Support/ClipboardBridge`；环境变量 `CLIPBOARD_BRIDGE_DATA` 可覆盖。目录含 `settings.json`、`Received/`、`logs/bridge.log`。

**注意**：信封只是 gzip + Base64，**不是加密**，通道与审计能看到内容。不要同时运行多个共用设置或监听剪贴板的桥接程序。接收文件默认保留 3 天（可设 7 / 30 天），最近接收列表只在本次进程内保留。

## 开发

环境：Rust ≥ 1.94（Windows 需 MSVC Build Tools，macOS 需 Xcode Command Line Tools）、Node.js 22+、npm；Windows 需 WebView2 Runtime；macOS 要求 ≥ 12.0。

```powershell
cd desktop
npm ci

npm run tauri dev         # 开发运行
npm test                  # 前端单测
npm run build             # tsc + Vite
npm run tauri build       # Windows：exe + NSIS 安装包
npm run release:build     # 正式构建并把带版本号的 Windows 产物收集到 release/
```

- 正式发布必须通过 Tauri CLI 或显式启用 `tauri/custom-protocol`；裸 `cargo build --release` 未嵌入前端资源，不能分发。
- `release/` 是本地生成的产物目录（已忽略），包含 `ClipboardBridge_<x.y.z>_x64.exe`、`ClipboardBridge_<x.y.z>_x64-setup.exe`、`SHA256SUMS.txt`。macOS CI 产物使用 `ClipboardBridge_<x.y.z>_universal.dmg`。
- 测试与真机验收入口见 [测试与验收](docs/TESTING.md)。Rust 测试在 `desktop/src-tauri/` 运行 `cargo test --workspace`；真实桌面 E2E 是 `qa/e2e-tauri.ps1`（当前未按 UX V3 全量复跑，见文档）。

### 目录

```text
desktop/                                  Tauri 2 桌面实现
  src/                                    TypeScript 前端（设置 / 进度 / Toast）
  scripts/collect-release.mjs             版本化产物收集
  src-tauri/src/                          壳层：窗口、托盘、IPC、actor、日志
  src-tauri/crates/clip-core/             平台无关核心与冻结 golden 回归
  src-tauri/crates/clip-platform-windows/ Windows 剪贴板、监听与延迟渲染
  src-tauri/crates/clip-platform-macos/   macOS Beta 平台层
docs/                                     当前架构、体验与测试文档
qa/e2e-tauri.ps1                          Windows 真剪贴板 E2E
.github/workflows/ci.yml                  Windows / macOS CI
```

### 文档

- [体验规范](docs/UX.md)：当前设置页、首启、托盘、Toast、标志与签名口径。
- [架构](docs/ARCHITECTURE.md)：分层、进程模型、信封与收发时序、设置/日志、构建和平台边界。对外类型与命令以源码为准：`clip-core/src/lib.rs` 的公开导出、`desktop/src-tauri/src/commands.rs`、`desktop/src/types.ts`。
- [测试与验收](docs/TESTING.md)：自动化基线、golden 夹具、E2E 用法、Windows 实测结论、macOS Beta 清单与跨平台已知风险。

### 版本与历史

当前版本 `2.0.2`；发布时使用 `v*` 标签（CI 已监听该类标签）。版本号同步写在 `desktop/package.json`、`desktop/src-tauri/tauri.conf.json` 与 Rust 清单 / 锁文件中；前端展示和产物收集读取 `tauri.conf.json`。

这个仓库不维护 CHANGELOG，也不在当前树保留历史设计稿、原型、截图、验收日志或旧版实现：它们由 Git 提交保留。查某个行为或版本的来历：

```powershell
git log --oneline --decorate
git log --all -- docs/tauri             # 重构前的设计、原型与证据
git show <commit>:<path>                # 查看当时的文件
```
