# Tauri 桌面端 Windows 真剪贴板 E2E（qa/e2e-tauri.ps1）

> 更新：2027-01-01。本文说明真实桌面 E2E 的前置条件、用法、覆盖矩阵与本次交付的实测证据。静态设计与测试优先级见 [`TEST_PLAN.md`](TEST_PLAN.md)，协议 golden 对照见 [`GOLDEN.md`](GOLDEN.md)。

## 1. 它测什么、不测什么

`qa/e2e-tauri.ps1` 在**真实 Windows 交互桌面**运行，直接调用 Windows Forms 剪贴板（独立于被测 Rust 实现）读写文本/文件/位图，启动刚构建的 Tauri 进程并核对：

- 发送端：真实文件/位图被自动打包为 `@@XCB1|` 信封、分块写入顺序与节拍、风险扩展名保护、发送后原生剪贴板还原；
- 接收端：真实信封文本（多块 `T=T`、旧 C# 实产 `F` / `I` 包）经真实剪贴板进入应用，ZIP 安全解压到 `Received\<ID>`、校验文件内容、自动写回文件列表/位图/文本；
- **旧 C# 互通**：每个发送用例产出的信封交给旧 `ClipboardBridge.Golden` 校验器（其再调用旧 `ClipboardBridge.Core`）解开、比对 kind/name/payload/SHA-256；Rust 接收的照片/文件包由旧 C# `EnvelopeAssembler` / `ArchiveHelper` 独立打包或校验；
- 应用日志、进程存活、`Received` 目录布局、Windows 剪贴板实际读回值，而不只看 UI 文案。

**不测**：NSIS 安装/卸载、托盘菜单交互、开机自启、单实例弹窗、设置窗口视觉、通知展示、macOS 平台行为、跨机网络通道的丢块/合并、超大 128 MiB 真实载荷、安装后 Gatekeeper 等。上述项目见 `TEST_PLAN.md` 的对应手测/后续项；**CI 不运行本脚本**（GitHub 托管 runner 不是交互桌面，剪贴板不可作为门禁）。

## 2. 前置条件

| 项 | 要求 / 默认位置 |
| --- | --- |
| 系统 | Windows 10/11 x64，**已解锁的交互式桌面会话**（锁屏/服务会话/RDP 断连时真实剪贴板不可用）；本脚本自身重新进入 Windows PowerShell 5.1 `-STA` |
| 桌面会话 | 会临时改写剪贴板；脚本开始时快照文本/图片/文件列表，结束时恢复。请先保存重要剪贴板内容，运行期间不要操作键鼠或复制内容 |
| 被测程序 | `desktop/src-tauri/target/debug/clipboardbridge.exe`（默认）或 `-Exe` 指定的 release/staged 可执行文件 |
| 旧 C# Core | `src\ClipboardBridge.Core\bin\Release\net48\ClipboardBridge.Core.dll`（也接受 `Debug\net48` 或 App 输出目录） |
| golden 校验器 | `qa\golden\bin\Release\net8.0\ClipboardBridge.Golden.dll`（`dotnet build qa\golden -c Release`） |
| .NET | 能运行 net8.0 的 `dotnet.exe`（PATH，或 `%LOCALAPPDATA%\Microsoft\dotnet\dotnet.exe` / `%ProgramFiles%\dotnet\dotnet.exe`） |
| 构建工具 | Node.js 22+（仅构建前端需要）、Rust stable、Visual Studio MSVC Build Tools、WebView2 Runtime（Windows 11 自带） |

构建被测程序（PowerShell）：

```powershell
cd desktop
npm ci
npm test
npm run build
cd src-tauri
cargo test --workspace
cargo build -p clip-desktop                 # 真实 E2E 用 debug；交付前另测 release
# 旧 C# 对端（只需一次；本仓库历史交付可能已有 bin 产物）
cd ..\..   # 回到 clipboard-tool 根目录
dotnet build qa\golden\ClipboardBridge.Golden.csproj -c Release
dotnet build src\ClipboardBridge.Core\ClipboardBridge.Core.csproj -c Release
```

> **当前开发机的特殊限制（已实测）**：本 DSH 沙箱工作区里由工具进程生成的文件带 Windows **Low Mandatory Level** ACL，直接启动工作区内的 `target\debug\clipboardbridge.exe` 会被系统在创建 WebView2 `LocalAppData` 目录时拒绝访问（进程 exit code 101，`WebView2` 初始化失败 `E_UNEXPECTED`）。这不是产品缺陷；将同一 exe 复制到正常的 `%LOCALAPPDATA%` 目录再运行即可，例如：
>
> ```powershell
> $stage = Join-Path $env:LOCALAPPDATA 'ClipboardBridgeE2E\bin'
> New-Item -ItemType Directory -Force $stage | Out-Null
> Copy-Item desktop\src-tauri\target\debug\clipboardbridge.exe "$stage\clipboardbridge.exe" -Force
> ```
>
> 普通开发机（非低完整性沙箱）无需复制，直接用 `-Exe desktop\src-tauri\target\debug\clipboardbridge.exe`。不要为绕过该限制而修改整个工作区 ACL。

## 3. 运行方式

Windows PowerShell 5.1 默认执行策略可能禁止未签名脚本；用 `powershell.exe -ExecutionPolicy Bypass -File` 启动（脚本若从 pwsh 7/非 STA 调用会自动转发到 powershell.exe 5.1 STA）：

```powershell
$exe = Join-Path $env:LOCALAPPDATA 'ClipboardBridgeE2E\bin\clipboardbridge.exe'   # 普通环境可换成 target\debug\clipboardbridge.exe
powershell.exe -NoProfile -ExecutionPolicy Bypass -STA -File qa\e2e-tauri.ps1 `
  -Exe $exe `
  -DataDir (Join-Path $env:TEMP 'xcb-tauri-e2e-manual') -KeepData `
  -IncludeImage -IncludeChunked
```

最小默认运行：去掉 `-IncludeImage -IncludeChunked`，默认 6 个用例；加 `-IncludeImage` → +2（S-I1、R-I1）；加 `-IncludeChunked` → +1（S-C1）；全开 9 个。

| 参数 | 说明 |
| --- | --- |
| `-Exe <path>` | 被测 exe，默认 `desktop\src-tauri\target\debug\clipboardbridge.exe` |
| `-DataDir <dir>` | 隔离数据目录；必须不存在/为空（或加 `-CleanDataDir` 允许清空再跑）。**拒绝真实目录 `%LOCALAPPDATA%\ClipboardBridge`、盘符根、仓库根/祖先、符号链接**。未指定时在 `%TEMP%` 自动建目录，成功结束默认删除，失败自动保留 |
| `-KeepData` / `-CleanDataDir` | 保留本次数据/报告；显式清理后再跑（互斥） |
| `-IncludeImage` | 增加 S-I1 发送位图 与 R-I1 接收 PNG（+2） |
| `-IncludeChunked` | 增加 S-C1 强制多块发送（1 MB 阈值、600000 字符/块、300 ms 节奏；+1） |
| `-StepTimeoutSec <5..120>` | 单步等待上限，默认 20 s（慢机器/杀软首次扫描可调大） |
| `-StartupTimeoutSec <5..180>` | 等待应用启动日志上限，默认 40 s |
| `-StopExisting` | 若检测到已有同名 `clipboardbridge.exe` 进程，允许脚本停止它（单实例会让新进程退出，默认拒绝继续） |
| `-SkipIfMissing` | 仅用于无前置依赖的 CI 占位：缺依赖时打印 SKIP 并 exit 0；**不算通过**，真实验收不要加 |

脚本只启动被测 exe 并写入隔离 `-DataDir`，不会启动替代服务器、不修改仓库源文件。`CLIPBOARD_BRIDGE_DATA` 只在被测子进程的环境块中设置，不污染当前 shell。结束时无论成功失败都会停止自己启动的进程并尽力恢复原剪贴板（恢复失败会在报告/控制台告警）。

### 产物与排障

- 控制台实时输出；完整报告写入 `<DataDir>\e2e-tauri-report.txt`（成功退出码 0，任何失败退出码 1）。
- 应用日志 `<DataDir>\logs\bridge.log`（不记录剪贴板正文）；`<DataDir>\verify\` 为旧 C# 校验输入/输出；`<DataDir>\Received\<ID>\` 为接收落盘。
- 失败时先看报告的 `Details` 与 `bridge.log` 最后 30 行；常见原因：锁屏/剪贴板被其他程序占用（测试期间不要复制）、已有同名旧版在运行（退出旧版或 `-StopExisting`）、`-DataDir` 非空（加 `-CleanDataDir` 或换新目录）、工作区 Low integrity（见 §2 复制到 `%LOCALAPPDATA%`）。
- 复跑后剪贴板可能恢复为快照内容；若系统因故障中断而未能恢复，重新复制所需内容即可。

## 4. 覆盖矩阵（默认 6 + 可选 3 = 全开 9）

| 用例 | 开关 | 断言摘要（均针对真实进程/真实剪贴板） |
| --- | --- | --- |
| S-01 | 默认 | 发送端复制纯文本 → 约 1.3 s 内剪贴板逐字节不变、不产生 `T=T` 信封（v2：发送端不改写纯文本） |
| S-F1 | 默认 | 发送端复制单个含中文/空格文件名 `xcb-e2e single 测 试.txt` → 产出 `T=F` 信封；旧 C# `Golden` 校验通过（zip 条目、原字节、名称）；发送后原生 FileDrop 列表恢复为该文件 |
| S-F2 | 默认 | 发送端复制两个 Unicode 文件（含 emoji 名）→ 单包 `F` 信封，`name="2 项"`，zip 两个顶层条目，旧 C# 校验通过，原生拖放列表恢复两个文件 |
| S-I1 | `-IncludeImage` | WinForms 写入 96×64 不透明位图 → Tauri 自动编码为 `T=I`（auto 选 JPEG），信封可解、旧 C# 校验通过、还原 bitmap 尺寸 96×64，无多余文本信封 |
| S-C1 | `-IncludeChunked` | 1 MB 阈值/600000 字符块/300 ms 间隔下发送约 1.25 MB 文件 → 旧 C# 解出 3 块，`P=1..N` 顺序且相邻写入间隔约 300 ms，zip 完整，旧 C# 校验通过，原生文件列表恢复；证明单遍编码与分块节拍、跨实现组装 |
| R-T1 | 默认 | 向接收端投递旧 C# 生成的多块 `T=T`（4 块、810 字节、中文/emoji/换行）→ 剪贴板文本逐字节还原、**不创建** `Received` 目录、日志 `completed ... saved=false restored=true` |
| R-F1 | 默认 | 向接收端投递旧 `F` 包（单文件）→ 落到 `Received\<ID>\<原文件名>`、文件字节一致、剪贴板 FileDropList 恰为普通绝对路径的该文件且可直接粘贴、日志 `completed ... kind=files saved=true restored=true` |
| R-F2 | 默认 | 两个 Unicode 文件 `F` 包 → 解出两份扁平文件、字节正确、FileDropList 恰为两份普通绝对路径、日志 `saved=true restored=true` |
| R-I1 | `-IncludeImage` | 向接收端投递旧/已校验的 PNG `T=I` 包（96×64）→ 保存为 `Received\<ID>\xcb-e2e-image-时间戳.png`（原 PNG 字节），剪贴板同时有 96×64 bitmap 与一个 PNG 文件路径可粘贴，日志 `saved=true restored=true` |

脚本还在报告与日志中断言进程存活、隔离目录路径、ZIP 精确条目/哈希、信封头字段与组块顺序。R-F1/R-F2 的 FileDropList 回归是本轮修复的重点：修复前 Rust `fs::canonicalize` 返回的 `\\?\` verbatim 路径导致 .NET `Clipboard.GetFileDropList()` 返回空；修复后 `top_level_paths` 为普通绝对路径（见 `DEV_API.md` §2.4）。

## 5. 本次交付实测（2027-01-01）

环境：Windows 11 Home China `10.0.26300` (x64)，Windows PowerShell `5.1.26100.10248`，PowerShell 7，Node `v24.22.3`（仅前端测试/构建；项目要求 Node ≥22），Rust/Cargo stable（workspace `rust-toolchain.toml`）。

- 构建：`cargo build -p clip-desktop --offline` 成功，0 warning（清理 3 个 dead_code 后）；`cargo build --release -p clip-desktop --offline` 同样成功，0 warning，耗时 7m49s，产物 `target/release/clipboardbridge.exe` 为 13,189,632 B（SHA-256 `28098ac4bbffa86adfd4c594707e808e3d939bd6d24464db924fe3199f8c037c`）。
- **全开 E2E：`Total=9 Passed=9 Failed=0`，exit 0**。被测 debug exe 位于 `%LOCALAPPDATA%\ClipboardBridgeE2E\bin\clipboardbridge.exe`（21,594,624 B；SHA-256 `5c1b4d3567bef85bf4db6cfcf126add48cf14d2b88c10dabe032f2e78daf5d38`），数据目录为隔离临时目录。完整报告已收录：[`evidence/windows-e2e-debug-2027-01-01.txt`](evidence/windows-e2e-debug-2027-01-01.txt)。其中 R-T1/R-F1/R-F2/S-I1/S-C1/R-I1 等用例的时间戳、传输 ID 每次运行不同属正常。
- **Release exe 真剪贴板回归**：把 release 可执行文件复制到同一 staged 路径，用 `-IncludeImage -IncludeChunked -KeepData -StepTimeoutSec 45 -StartupTimeoutSec 60` 重跑，**`Total=9 Passed=9 Failed=0`，exit 0**（2027-01-01 10:01:53 +08:00）。报告见 [`evidence/windows-e2e-release-2027-01-01.txt`](evidence/windows-e2e-release-2027-01-01.txt)。
- **NSIS 安装包构建**：`tauri build --bundles nsis --ci` 成功（exit 0），生成 `desktop/src-tauri/target/release/bundle/nsis/ClipboardBridge_2.0.0_x64-setup.exe`，302,177,978 B，SHA-256 `8ac370c075bd34f6c98abc07d16300912863442da03f0e9660d53d1e0d1cee5e`；含离线 WebView2，未签名。构建记录见 [`evidence/windows-nsis-build-2027-01-01.txt`](evidence/windows-nsis-build-2027-01-01.txt)。本次未执行安装/卸载测试。
- Rust 侧：`cargo test --workspace --offline` → `clip-core` 86 + golden 4 + desktop 5 + macos 纯逻辑 24 + windows 34 = 153 passed，0 failed，2 doc examples ignored；`cargo fmt --all -- --check` 通过。
- 前端：`npm test` → 2 个文件 15 个测试通过；`npm run build`（tsc + Vite）通过。
- 旧 C# golden 对照：`tests/golden.rs` 4/4，Rust 编码输出交旧 C# `verify` 19/19 通过（详见 `GOLDEN.md` §5.1）。
- **CI 已跑通**：提交 `2dd3cb4` 的 [GitHub Actions run 53074235711](https://github.com/jingzhiz/clipboard-tool/actions/runs/53074235711) 两个 job 均 success：Windows job 通过前端测试/构建、`cargo fmt --check`、`cargo test --workspace`、release exe 构建并上传 artifact；macOS job 通过前端测试、`cargo test -p clip-core`、`cargo test -p clip-platform-macos`，并成功构建 universal `.app` + `.dmg`、上传 artifact。记录见 [`evidence/ci-run-2027-01-01.txt`](evidence/ci-run-2027-01-01.txt)。这只是 CI 编译/打包与逻辑测试结论；macOS 真机交互未因此被验证。

## 6. 未完成/需用户或后续环境验证的事项

- **macOS 端仍是 Beta**：本机无 Mac，未做真机剪贴板、通知授权、登录项、Dock 隐藏、Gatekeeper 等手测；CI 已证明 macOS universal 编译/打包与纯逻辑测试通过，但不证明真机交互。按 `TEST_PLAN.md` §7 由 Mac 同事签收前，不应宣称 macOS 正式可用。
- NSIS 安装包已本地构建成功，但安装/首次启动/卸载、SmartScreen 提示与代码签名尚未验证（也未由本脚本覆盖）；自启动、单实例、托盘菜单、设置 UI 视觉同样不在脚本范围，设置 UI 已有原型/截图与纯逻辑单测，未做真实 GUI 自动点击回归。
- 真实跨网文本通道的截断/丢块/合并不在本脚本范围（E2E 直接写剪贴板）；R-T1/S-C1 只验证协议层多块与约 300 ms 节奏。大文件 128 MiB 边界、128 块上限仅单测/伪造声明，不替代真实大文件 E2E。
- 若用于发布证据，请保留 CI run URL、产物 SHA-256、运行 OS 版本与测试签字；不要把一次 `-SkipIfMissing` 的 exit 0 当通过。
