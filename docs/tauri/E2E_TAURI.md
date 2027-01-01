# Tauri V2 Windows 真剪贴板 E2E（`qa/e2e-tauri.ps1`）

> 更新：2027-01-01（V2-only 仓库清理、启动/切换提示修复后）。本文说明真实桌面 E2E 的前置条件、用法、覆盖矩阵与最近实测。静态设计/测试优先级见 [`TEST_PLAN.md`](TEST_PLAN.md)，冻结协议向量回归见 [`GOLDEN.md`](GOLDEN.md)。
>
> **UX V3 注意**：文中的最近实测均为 **UX V3 进入生产之前** 的 V2 证据。UX V3 为后台异步准备、Windows 延迟渲染纯文本信封并在首次读取后 600 ms 宽限写回原生（无人读取时 1500 ms 保底；macOS Beta 仍为原生＋文本并存），接收端写回后另有 4 秒晚到覆盖保护，并新增首启页与托盘菜单；脚本尚未按新行为重跑或更新断言，旧的「发送后还原」措辞只作历史步骤说明。UX V3 当前自动化与真剪贴板实测见 [`UX_V3_DRAFT.md`](UX_V3_DRAFT.md) §5；跨机桌面云通道已有真机日志证据，但不在本自动化脚本的覆盖范围内。

## 1. 它测什么、不测什么

`qa/e2e-tauri.ps1` 在**真实 Windows 交互桌面**运行，直接调用 Windows Forms 剪贴板 (independent of the app's clipboard code) 读写文本/文件/位图，启动刚构建的 Tauri V2 进程并核对：

- 发送端：真实文件/位图被自动打包为 `@@XCB1|` 信封、分块写入顺序与节拍、风险扩展名保护、发送后原生剪贴板还原；
- 接收端：真实信封文本（多块 `T=T`、`F` 文件包、`I` 图片包）经真实剪贴板进入应用，ZIP 安全解压到 `Received\<ID>`、校验文件内容、自动写回文件列表/位图/文本；
- **V2 协议往返自检**：当前 E2E 通过 `clip-core` 的 `qa_oracle` 示例（`desktop/src-tauri/crates/clip-core/examples/qa_oracle.rs`）生成接收端夹具（`encode` / `pack-encode`），并用 `inspect` 把发送端真实产出的信封逐条交给 **同一个 `clip-core` 公共 API**（`try_parse` + `EnvelopeAssembler::add_part`）重新组装，比对 ID、kind、name、payload 字节、ZIP 条目与原始文件。报告中的 `coreRoundtrip=OK` 指这条 V2 往返链路；
- 应用日志、进程存活、`Received` 目录布局、Windows 剪贴板实际读回值，而不只看 UI 文案。

**关于独立性**：`qa_oracle` 与 Tauri 应用使用同一份 `clip-core` 源码，因此它是 V2 端到端集成/往返自检，不是第二套协议实现，不能替代跨版本兼容证据。来自 1.0.0 旧实现的冻结 golden 向量与 Rust `tests/golden.rs` 仍由 `cargo test -p clip-core` 覆盖（历史核验结论见 [`GOLDEN.md`](GOLDEN.md)）；脚本本身不再依赖任何 C# 代码、DLL 或 `dotnet`。

**不测**：NSIS 安装/卸载、托盘菜单交互、开机自启、单实例弹窗、设置窗口视觉、通知展示、macOS 平台行为、跨机网络通道的丢块/合并、超大 128 MiB 真实载荷、安装后 Gatekeeper 等。上述项目见 `TEST_PLAN.md`；**CI 不运行本脚本**（GitHub 托管 runner 不是交互桌面，剪贴板不可作为门禁）。

## 2. 前置条件

| 项 | 要求 / 默认位置 |
| --- | --- |
| 系统 | Windows 10/11 x64，**已解锁的交互式桌面会话**（锁屏/服务会话/RDP 断连时真实剪贴板不可用）；本脚本自身重新进入 Windows PowerShell 5.1 `-STA` |
| 桌面会话 | 会临时改写剪贴板；脚本开始时快照文本/图片/文件列表，结束时恢复。请先保存重要剪贴板内容，运行期间不要操作键鼠或复制内容 |
| 被测程序 | `desktop/src-tauri/target/debug/clipboardbridge.exe`（默认）或 `-Exe` 指定的 release/staged 可执行文件 |
| 协议适配器 | `desktop/src-tauri/target/debug/examples/qa_oracle.exe`（默认）或 `-OracleExe` 指定；由下方的 `cargo build --example qa_oracle` 生成 |
| 构建工具 | Node.js 22+（仅构建前端需要）、Rust stable、Visual Studio MSVC Build Tools、WebView2 Runtime（Windows 11 自带） |

当前脚本**只需要 Windows PowerShell 5.1 与上面两个 V2 可执行文件**，不再需要 .NET SDK、旧 `ClipboardBridge.Core.dll` 或 `qa/golden`。

构建被测程序与协议适配器（PowerShell）：

```powershell
cd desktop
npm ci
npm test
npm run build
cd src-tauri
cargo test --workspace
cargo build -p clip-desktop --offline                 # 真实剪贴板 E2E 可用 debug（默认绑定 devUrl，看界面需 npm run dev）；交付用下方正式 release
cargo build --release -p clip-desktop --features tauri/custom-protocol   # 或直接 npm run release:build（含内嵌静态资源与 NSIS）
cargo build -p clip-core --example qa_oracle --offline
```

> **发布构建必须启用 `tauri/custom-protocol`**：裸 `cargo build --release` 会保留 `devUrl=http://127.0.0.1:1420`，只能配合 Vite 开发服务，不能作为分发包。请用 `npm run release:build` / `npm run tauri build` 或上面的显式特性命令。

> **当前开发机的特殊限制（已实测）**：本 DSH 沙箱工作区里由工具进程生成的文件带 Windows **Low Mandatory Level** ACL，直接启动工作区内的 `target\debug\clipboardbridge.exe` 会被系统在创建 WebView2 `LocalAppData` 目录时拒绝访问（进程 exit code 101，`WebView2` 初始化失败 `E_UNEXPECTED`）。这不是产品缺陷；将同一 exe 复制到正常的 `%LOCALAPPDATA%` 目录再运行即可，例如：
>
> ```powershell
> $stage = Join-Path $env:LOCALAPPDATA 'ClipboardBridgeE2E\bin'
> New-Item -ItemType Directory -Force $stage | Out-Null
> Copy-Item desktop\src-tauri\target\release\clipboardbridge.exe "$stage\clipboardbridge.exe" -Force
> ```
>
> 普通开发机（非低完整性沙箱）无需复制，直接用 `-Exe desktop\src-tauri\target\debug\clipboardbridge.exe`。`qa_oracle.exe` 是普通控制台程序，直接从 `target\debug\examples\` 运行即可。不要为绕过该限制而修改整个工作区 ACL。

## 3. 运行方式

Windows PowerShell 5.1 默认执行策略可能禁止未签名脚本；用 `powershell.exe -ExecutionPolicy Bypass -File` 启动（脚本若从 pwsh 7/非 STA 调用会自动转发到 powershell.exe 5.1 STA）：

```powershell
$exe = Join-Path $env:LOCALAPPDATA 'ClipboardBridgeE2E\bin\clipboardbridge.exe'   # 普通环境可换成 target\debug\clipboardbridge.exe
$oracle = 'desktop\src-tauri\target\debug\examples\qa_oracle.exe'                # 默认值，可省略
powershell.exe -NoProfile -ExecutionPolicy Bypass -STA -File qa\e2e-tauri.ps1 `
  -Exe $exe -OracleExe $oracle `
  -DataDir (Join-Path $env:TEMP 'xcb-tauri-e2e-manual') -KeepData `
  -IncludeImage -IncludeChunked
```

最小默认运行：去掉 `-IncludeImage -IncludeChunked`，默认 6 个用例；加 `-IncludeImage` → +2（S-I1、R-I1）；加 `-IncludeChunked` → +1（S-C1）；全开 9 个。

| 参数 | 说明 |
| --- | --- |
| `-Exe <path>` | 被测 exe，默认 `desktop\src-tauri\target\debug\clipboardbridge.exe` |
| `-OracleExe <path>` | V2 `qa_oracle.exe`，默认 `desktop\src-tauri\target\debug\examples\qa_oracle.exe` |
| `-DataDir <dir>` | 隔离数据目录；必须不存在/为空（或加 `-CleanDataDir` 允许清空再跑）。**拒绝真实目录 `%LOCALAPPDATA%\ClipboardBridge`、盘符根、仓库根/祖先、符号链接**。未指定时在 `%TEMP%` 自动建目录，成功结束默认删除，失败自动保留 |
| `-KeepData` / `-CleanDataDir` | 保留本次数据/报告；显式清理后再跑（互斥） |
| `-IncludeImage` | 增加 S-I1 发送位图 与 R-I1 接收 PNG（+2） |
| `-IncludeChunked` | 增加 S-C1 强制多块发送（1 MB 阈值、600000 字符/块、300 ms 节奏；+1） |
| `-StepTimeoutSec <5..120>` | 单步等待上限，默认 20 s（慢机器/杀软首次扫描可调大） |
| `-StartupTimeoutSec <5..180>` | 等待应用启动日志上限，默认 40 s |
| `-StopExisting` | 若检测到已有同名 `clipboardbridge.exe` 进程，允许脚本停止它（单实例会让新进程退出，默认拒绝继续） |
| `-SkipIfMissing` | 仅用于无前置依赖的 CI 占位：缺依赖时打印 SKIP 并 exit 0；**不算通过**，真实验收不要加 |

脚本只启动被测 exe 与 `qa_oracle.exe`，并写入隔离 `-DataDir`，不会启动替代服务器、不修改仓库源文件。`CLIPBOARD_BRIDGE_DATA` 只在被测子进程的环境块中设置，不污染当前 shell。结束时无论成功失败都会停止自己启动的进程并尽力恢复原剪贴板（恢复失败会在报告/控制台告警）。

### 产物与排障

- 控制台实时输出；完整报告写入 `<DataDir>\e2e-tauri-report.txt`（成功退出码 0，任何失败退出码 1）。报告头列出 `Exe`、`OracleExe`、`DataDir` 与 Oracle 说明。
- 应用日志 `<DataDir>\logs\bridge.log`（不记录剪贴板正文）；`<DataDir>\verify\` 保存 `qa_oracle` 的请求/响应 JSON 与临时 ZIP；`<DataDir>\Received\<ID>\` 为接收落盘。
- 失败时先看报告的 `Details` 与 `bridge.log` 最后 30 行；常见原因：锁屏/剪贴板被其他程序占用（测试期间不要复制）、已有同名桥接程序在运行（退出它或 `-StopExisting`）、`-DataDir` 非空（加 `-CleanDataDir` 或换新目录）、未构建 `qa_oracle.exe`、工作区 Low integrity（见 §2 复制到 `%LOCALAPPDATA%`）。
- 复跑后剪贴板可能恢复为快照内容；若系统因故障中断而未能恢复，重新复制所需内容即可。

## 4. 覆盖矩阵（默认 6 + 可选 3 = 全开 9）

| 用例 | 开关 | 断言摘要（均针对真实进程/真实剪贴板） |
| --- | --- | --- |
| S-01 | 默认 | 发送端复制纯文本 → 约 1.3 s 内剪贴板逐字节不变、不产生 `T=T` 信封（V2：发送端不改写纯文本） |
| S-F1 | 默认 | 发送端复制单个含中文/空格文件名 `xcb-e2e single 测 试.txt` → 产出 `T=F` 信封；`qa_oracle inspect` 重新组装得到 kind=F、原 name、1 个 ZIP 条目且原字节一致；发送后原生 FileDrop 列表恢复为该文件 |
| S-F2 | 默认 | 发送端复制两个 Unicode 文件（含 emoji 名）→ 单包 `F` 信封，`name="2 项"`，ZIP 两个顶层条目、字节一致，`qa_oracle inspect` 重组通过，原生拖放列表恢复两个文件 |
| S-I1 | `-IncludeImage` | WinForms 写入 96×64 不透明位图 → Tauri 自动编码为 `T=I`（auto 选 JPEG 3175 B），`qa_oracle inspect` 解出有效 JPEG、尺寸仍为 96×64，发送端还原原生 bitmap，无多余文本信封 |
| S-C1 | `-IncludeChunked` | 1 MB 阈值/600000 字符块/300 ms 间隔下发送约 1.25 MB 文件 → 发送端写出 3 块，`P=1..N` 顺序且相邻写入间隔约 300 ms，`qa_oracle inspect` 重组得到完整 ZIP 且匹配源文件，原生文件列表恢复；证明单遍编码与分块节拍 |
| R-T1 | 默认 | 向接收端投递 `qa_oracle encode` 生成的多块 `T=T`（4 块、810 字节、中文/emoji/换行）→ 剪贴板文本逐字节还原、**不创建** `Received` 目录、日志 `completed ... saved=false restored=true` |
| R-F1 | 默认 | 向接收端投递 `qa_oracle pack-encode` 生成的单文件 `F` 包 → 落到 `Received\<ID>\<原文件名>`、文件字节一致、剪贴板 FileDropList 恰为普通绝对路径的该文件且可直接粘贴、日志 `completed ... kind=files saved=true restored=true` |
| R-F2 | 默认 | 两个 Unicode 文件的 `F` 包 → 解出两份扁平文件、字节正确、FileDropList 恰为两份普通绝对路径、日志 `saved=true restored=true` |
| R-I1 | `-IncludeImage` | 向接收端投递 `qa_oracle encode` 生成的 PNG `T=I` 包（96×64）→ 保存为 `Received\<ID>\xcb-e2e-image-时间戳.png`（原 PNG 字节 619 B），剪贴板同时有 96×64 bitmap 与一个 PNG 文件路径可粘贴，日志 `saved=true restored=true` |

脚本还在报告与日志中断言进程存活、隔离目录路径、ZIP 精确条目/哈希、信封头字段与组块顺序。发送端报告中的 `coreRoundtrip=OK` 来自 `qa_oracle inspect`。R-F1/R-F2 的 FileDropList 回归源于本轮修复：Rust `fs::canonicalize` 曾返回 `\\?\` verbatim 路径，导致 .NET `Clipboard.GetFileDropList()` 返回空；修复后 `top_level_paths` 为普通绝对路径（见 `DEV_API.md` §2.4）。

## 5. 最近实测（2027-01-01，V2-only 清理后）

- **仓库状态**：旧 C# 源码/测试/构建脚本/二进制及 `qa/golden` 工具已移除；`qa/e2e-tauri.ps1` 只依赖 Tauri V2 应用 + `clip-core` 的 `qa_oracle` 示例。
- **构建**：2027-01-01 13:55:31 +08:00 以 `npm run release:build`（tsc + Vite + Tauri CLI + NSIS + collect）重新构建成功，exit 0；正式 release `release/clipboardbridge.exe` 为 13,221,376 B（SHA-256 `b48e50c9842274535b2d10c37ffb0a6fab61be8ac2068751c8dc407e7d2c0d0d`），新 NSIS 安装包 302,164,077 B（SHA-256 `6f3c0bb0fc2160046ffa03740a8c29d0d4f6e4cfebe2b033c980cbacc5466f47`）。将该 exe 原样复制到 `%LOCALAPPDATA%\ClipboardBridgeE2E\bin\clipboardbridge.exe` 作为被测 exe；`qa_oracle.exe` 仍来自 `target\debug\examples\`。此前清理提交的 release 为 13,189,632 B（SHA-256 `28098ac4…037c`），已被本次修复构建取代。
- **全开 E2E（本轮最终构建）**：Windows PowerShell `5.1`，`-IncludeImage -IncludeChunked -KeepData`，报告 `GeneratedLocal=2027-01-01 13:59:18 +08:00`，结果 **`Total=9 Passed=9 Failed=0`，exit 0**。摘要：S-F1 `blocks=1 zip=2203B entries=1 coreRoundtrip=OK`；S-F2 `name='2 项' entries=2`；S-I1 `image=jpeg 96x64 payload=3175B`；S-C1 `blocks=3 gapsMs=[317,361] zip=1250332B`；R-T1 `kind=T parts=4 bytes=810`；R-F1/R-F2 `extracted=1/2`；R-I1 `savedFile=...png bytes=619 clipboardBitmap=96x64`。完整报告：[`evidence/windows-e2e-release-v2-oracle-2027-01-01.txt`](evidence/windows-e2e-release-v2-oracle-2027-01-01.txt)（SHA-256 `54946594036f688dfdf43d7c006ced5e11f57fdcc889aaca57a3caa48eb977b3`）。传输 ID、时间戳、临时路径随运行变化属正常。
- **测试**：本轮 `cargo fmt --all -- --check` 与 `cargo test --workspace --offline` 通过：`clip-core` 86 + golden 4 + desktop 7 + `clip-platform-macos` 24 + `clip-platform-windows` 34 = **155 passed / 0 failed**，2 个文档示例 ignored；前端 `npm test`（2 文件 15 项）与 `npm run build`（tsc + Vite）通过。
- **启动/切换提示真 GUI 冒烟（非脚本自动用例）**：在无 Vite 的正式静态 release + 隔离数据目录上实测，日志显示普通手动启动 `toast shown token=1 duration_ms=3000`，截图右下角提示「剪贴桥已启动 · 正在后台运行」及接收端能力/托盘入口；WebView2 CDP 读到设置页正常载入真实设置，无 `state not managed`。通过真实设置页点击切换到发送端：`saved settings revision=2 mode=sender`、`toast shown token=2`，toast 标题「已切换到发送端（外网）」；再切回接收端：`revision=3 mode=receiver`、`token=3`，标题「已切换到接收端（内网）」。带 `--startup` 启动时日志无任何 `toast shown`、toast DOM 为空且屏幕无提示。完整日志摘录、产物哈希与截图校验见 [`evidence/windows-startup-hint-2027-01-01.txt`](evidence/windows-startup-hint-2027-01-01.txt)；截图：[`windows-startup-hint-2027-01-01.png`](evidence/windows-startup-hint-2027-01-01.png)、[`windows-mode-switch-2027-01-01.png`](evidence/windows-mode-switch-2027-01-01.png)。这是本次发布前的一次性人工/CDP 冒烟，未纳入 E2E 脚本的自动断言。
- **清理提交 CI**：GitHub Actions run [`53083126802`](https://github.com/jingzhiz/clipboard-tool/actions/runs/53083126802)（run #4）在提交 `1b0aa22` 上为 `completed/success`，Windows、macOS 两个 job 的全部步骤均成功。Windows（16 步）除前端测试/构建、Rust 格式与工作区测试外，也通过 `Build V2 QA oracle example` 并上传 release exe artifact（`clipboardbridge-windows-release`，4,433,741 B，GitHub artifact zip digest `sha256:a1280c1c39de735bdef316044a21a5197d6bf19e0daff7fbe482184e63697c61`）；macOS（13 步）通过前端、核心/平台纯逻辑测试并上传 universal `.app`/`.dmg` artifact（`clipboardbridge-macos-universal`，8,470,716 B，zip digest `sha256:e8e16461445c0a0cd00ab77a22d33151c81218f69ad15fcc88228217f903ebb5`）。记录见 [`evidence/ci-run-2027-01-01-v2-only.txt`](evidence/ci-run-2027-01-01-v2-only.txt)。CI 仍不代替真实剪贴板 E2E、NSIS 安装/卸载或 macOS 真机验收。
- **启动/切换提示修复 CI**：GitHub Actions run [`53097836693`](https://github.com/jingzhiz/clipboard-tool/actions/runs/53097836693)（run #7）在提交 `3ce917e` 上为 `completed/success`（更新于 2027-01-01T06:11:55Z），Windows、macOS 两个 job 的全部步骤成功。Windows（16 步）运行前端测试/构建、Rust 格式与工作区 155 项测试，并以 `--features tauri/custom-protocol` 成功完成 `Build Windows release executable`，artifact `clipboardbridge-windows-release` 4,450,165 B（GitHub artifact zip digest `sha256:75b2931dd9920b853fb2746b9923ad187c64b0b38d3ad9c9a7024f4874e88c6b`）；macOS（13 步）运行前端与核心/平台纯逻辑测试并上传 `clipboardbridge-macos-universal` 8,487,990 B（digest `sha256:37526aee09025d2e1d60990814a0ecbaa555b06d5814614850ab611367dd4646`）。记录见 [`evidence/ci-run-2027-01-01-startup-hint.txt`](evidence/ci-run-2027-01-01-startup-hint.txt)。CI 仍不代替真实剪贴板 E2E、NSIS 安装/卸载或 macOS 真机验收。
- **环境**：Windows 11 Home China `10.0.26300` (x64)，Windows PowerShell 5.1，Node v24.22.3（仅前端），Rust/Cargo stable（workspace `rust-toolchain.toml`）。

**归档的历史证据（清理前/清理提交）**：[`evidence/windows-e2e-debug-2027-01-01.txt`](evidence/windows-e2e-debug-2027-01-01.txt) 与 [`evidence/windows-e2e-release-2027-01-01.txt`](evidence/windows-e2e-release-2027-01-01.txt) 记录旧版 E2E（当时发送输出还交给旧 C# `ClipboardBridge.Golden`/`ClipboardBridge.Core` 交叉校验，报告含 `GoldenDll/CoreDll` 与 `csharpGolden=OK`）；[`evidence/windows-e2e-v2-oracle-2027-01-01.txt`](evidence/windows-e2e-v2-oracle-2027-01-01.txt) 记录清理后、启动提示修复前的 9/9。它们属于历史证据，其中 C# 工具已不在当前仓库、不可原地重跑。`evidence/windows-nsis-build-2027-01-01.txt` 记录更早一次本地 NSIS 构建（302,177,978 B）；本轮启动/切换提示修复后已重新正式构建出上面的新 exe 与新 NSIS 安装包，但尚未在干净机器执行安装/卸载。macOS 只有 CI 交叉构建与纯逻辑测试结论（清理前 run `53074235711`、`53075617282` 成功；清理后提交的 run `53083126802`、本轮修复提交的 run `53097836693` 也成功），仍无真机交互验证。

## 6. 未完成 / 需后续环境验证

- **macOS 端仍是 Beta**：本机无 Mac，未做真机剪贴板、通知授权、登录项、Dock 隐藏、Gatekeeper 等手测；CI 编译/打包与纯逻辑测试通过不代表真机交互通过。按 `TEST_PLAN.md` §7 由 Mac 同事签收前，不应宣称 macOS 正式可用。
- NSIS 安装包构建成功过，但安装/首次启动/卸载、SmartScreen 提示与代码签名尚未验证（也未由本脚本覆盖）；自启动、单实例、托盘菜单、设置 UI 视觉同样不在脚本范围，设置 UI 已有原型/截图与纯逻辑单测，未做真实 GUI 自动点击回归。
- 真实跨网文本通道的截断/丢块/合并不在本脚本范围（E2E 直接写剪贴板）；R-T1/S-C1 只验证协议层多块与约 300 ms 节奏。大文件 128 MiB 边界、128 块上限仅单测/伪造声明，不替代真实大文件 E2E。
- 若用于发布证据，请保留 CI run URL、产物 SHA-256、运行 OS 版本与测试签字；不要把一次 `-SkipIfMissing` 的 exit 0 当通过。
