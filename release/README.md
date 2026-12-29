# 剪贴桥 ClipboardBridge

一个常驻托盘、全局生效的内外网剪贴板小工具：**外网复制，内网直接粘贴**。

它把跨网文本通道当成“线缆”，把截图、图片和文件自动压缩编码成一串信封文本；内网侧识别信封后，在后台还原成系统原生剪贴板格式，并在当前光标位置完成一次原生粘贴。全程不需要打开工具窗口，也不需要切换焦点。

![剪贴桥设置界面](docs/screenshots/settings.png)

```
外网电脑（发送端）                                   内网电脑（接收端）
┌──────────────────────────┐                        ┌────────────────────────────┐
│ 复制截图 / 图片 / 文件    │                        │ 剪贴板里出现信封文本        │
│        ↓ 自动              │                        │        ↓ 按 Ctrl+Alt+V      │
│ 保留原格式 + 写入信封文本  │ ──► 跨网文本通道 ──►   │ 解码、落盘、还原成原生格式  │
│ Ctrl+V 粘进通道            │                        │ 自动 Ctrl+V 到当前应用      │
└──────────────────────────┘                        └────────────────────────────┘
```

## 两种模式

程序只有托盘图标，没有主窗口。托盘菜单里切换模式：

| 模式 | 复制 | 粘贴 | 适用位置 |
| --- | --- | --- | --- |
| **发送端（外网）** | 复制图片/截图、文件/文件夹时，自动压缩并生成带前缀的信封文本写入剪贴板；本机仍保留原文件/图片格式，原生粘贴不受影响 | 原生粘贴 | 外网电脑 |
| **接收端（内网）** | 原生复制 | 普通 Ctrl+V 完全不拦截；按全局热键（默认 `Ctrl+Alt+V`）才把信封还原并直接粘贴 | 内网电脑 |

- 首次启动默认 **接收端**（更安全，不会把本机内容自动编码送出）。
- 纯文本复制**不会**被自动改写——文字本来就能通过跨网文本通道传递；也避免把本机 Ctrl+V 变成粘出一串编码。
- 模式只是行为模式，不绑定网络；需要反向传文件时把两端模式对调即可。

## 快速开始

0. 直接下载 [`release/ClipboardBridge.exe`](release/ClipboardBridge.exe)（约 220 KB 的单文件，无需安装；也可以从源码构建）。
1. 两台 Windows 电脑分别运行 `ClipboardBridge.exe`（同一份文件，无需安装）。
2. **外网电脑**托盘右键 → `发送端（外网）`；**内网电脑**托盘右键 → `接收端（内网）`。
3. 外网正常复制截图/图片或资源管理器里的文件/文件夹（Ctrl+C）。托盘提示“已打包”后，剪贴板里同时有原内容和一个以 `@@XCB1|` 开头的信封文本。
4. 按平时的方式把剪贴板内容粘进跨网文本通道（或自动同步），让文本到达内网电脑的剪贴板。
5. 内网弹出“已收到 …”气泡后，在要粘贴的目标窗口/文件夹里按 `Ctrl+Alt+V`：文件直接出现在当前资源管理器文件夹，图片直接粘进 Word/聊天窗口，文本直接粘进光标处。

接收端普通 Ctrl+C / Ctrl+V 保持系统原生行为，不会偷偷转换。

## 设置

托盘右键 → `设置...`（或双击托盘图标）：

- **模式**：发送端 / 接收端。
- **自动打包**：文件/文件夹、图片/截图 两个开关。纯文本始终不自动打包。
- **图片**：`自动（无透明转 JPEG）` / `PNG（无损）` / `JPEG`；JPEG 质量 40–100；最大边（像素，0=不缩放）。
- **自动打包上限（MB）**：默认 10 MB。发送端复制内容超过上限时不会改写剪贴板，只弹气泡提示；需要时请走原来的文件上传通道，或在设置里调高上限。
- **分块发送**：默认关闭。跨网通道自动同步剪贴板且单条文本有大小限制时再开启；手动粘贴文本框的通道不要开启。接收端始终支持多块累积还原。
- **接收热键**：默认 `Ctrl+Alt+V`，可在设置里按新的组合键（至少包含 Ctrl、Alt、Win 之一；不允许仅 Shift 或单键，避免吞掉大写字母和正常输入）。
- **还原粘贴后恢复原剪贴板内容**：默认开启。粘贴完成后把信封文本放回剪贴板，既不留下内网明文，也方便再次按热键粘贴。
- **允许自动粘贴可执行文件（不推荐）**：默认关闭。文件包含 `.exe`、`.lnk`、`.bat`、`.ps1`、`.docm` 等风险扩展名时，只还原到接收目录，不自动注入粘贴。
- **开机自动启动**：写入当前用户注册表 Run 项，无需管理员权限。

## 接收文件在哪里

还原出的内容放在 `%LOCALAPPDATA%\ClipboardBridge\Received\<信封Id>\`。托盘菜单 `打开接收目录` 可直接打开。最近 10 次接收保存在内存里，可反复按热键粘贴；程序重启后历史清空，但落盘目录保留。旧的接收目录会在启动/接收时按 7 天清理。

设置与日志：

- 设置：`%LOCALAPPDATA%\ClipboardBridge\settings.json`
- 日志：`%LOCALAPPDATA%\ClipboardBridge\logs\bridge.log`（约 2 MB 滚动，不记录剪贴板正文）

可用环境变量 `CLIPBOARD_BRIDGE_DATA` 覆盖数据目录（便携/测试用）。

## 重要说明与限制

- **与 Snipaste 共存**：本工具不注册 F1/F3、也不注入按键，不会抢占 Snipaste 的截图/贴图热键；默认接收热键是 `Ctrl+Alt+V`。Snipaste 截图复制默认写入 DIB / Bitmap / DIBV5，本工具会识别并自动打包，同时把图像保留在剪贴板；即使你在 Snipaste 首选项→输出→剪贴板里关闭“以 Windows Bitmap 格式复制图片”、只留 PNG，本工具也能识别 PNG-only 剪贴板。按 Snipaste 的贴图判定顺序（图像优先于文字/路径），附加的信封文本不会抢走 F3 贴图；本工具还针对 Snipaste、小米跨屏协作等会短暂占用剪贴板的程序加了写入重试。已知限制：Snipaste 专业版若开启“复制图片时同时复制图像内容和图片文件”，当前会把该剪贴板按文件包处理（zip）。
- **信封是明文，不是加密**。Base64/gzip 只做编码和压缩，跨网通道及其审计能看到内容（包括文件内容）。请按公司数据安全规定使用，本工具不用于绕过任何审计或管控。
- **大文件走原文件上传/下载通道更合适**。文本通道再大也受剪贴板和网闸限制；文件包是 zip + base64，会膨胀约 1/3。
- **手动文本框通道不要开启分块发送**：自动轮换写入剪贴板的各块会被下一块覆盖，人工只会粘到最后一块。接收端会累积块，但发送端逐块写入要求通道每次剪贴板变化都能自动同步。
- **提权窗口**：程序以普通权限运行。目标窗口若“以管理员身份运行”，Windows 会拒绝模拟 Ctrl+V；此时内容仍已还原到剪贴板，手动按一下 `Ctrl+V` 即可。
- **富文本/Office 复合内容**：从 Word/Excel 等复制、且携带 `Rich Text Format`、`Embed Source`、`Object Descriptor` 等私有格式时，发送端会跳过图片自动打包并提示，避免破坏本机格式。截屏工具、资源管理器文件、纯图片复制不受影响。
- **不是所有复制图片都自动打包**：浏览器“复制图片”通常带 HTML 但无私有富格式，仍会打包；若某些应用附带其他私有格式，请改用截图工具或把图片保存为文件后复制文件。
- 纯文本完全保持原生，不做改写或压缩（文字本来就能通过文本通道传递）；长文本压缩不在当前版本范围内。
- 如果跨网通道把剪贴板同步做成双向的，接收端还原出的明文在粘贴前会短暂出现在剪贴板；默认粘贴后会自动恢复信封。仍请确认通道方向符合单位规定。
- 挂锁/锁屏桌面、部分游戏或安全软件可能忽略模拟按键；托盘程序被 EDR 拦截时请按公司流程加白名单或签名。

## 系统要求

- Windows 10 / 11 x64。
- 系统自带 .NET Framework 4.8（Windows 10 1903+、Windows 11 默认包含）。
- 无需管理员权限、无需安装、无需联网。

## 构建

开发机需要 .NET SDK 8（仅用于编译；产物运行在 .NET Framework 4.8 上）。首次 restore 需要访问 NuGet 下载 .NET Framework 引用程序集。

```powershell
# 使用工作区内的本地 SDK（若没有，可直接用系统 dotnet）
& '.\.tools\dotnet\dotnet.exe' build .\ClipboardBridge.sln -c Release
& '.\.tools\dotnet\dotnet.exe' run --project .\tests\ClipboardBridge.Core.Tests\ClipboardBridge.Core.Tests.csproj -c Release
& '.\.tools\dotnet\dotnet.exe' run --project .\tests\ClipboardBridge.Native.Tests\ClipboardBridge.Native.Tests.csproj -c Release

# 单文件便携版（把 Core/Native/App 合并进一个 exe）
& '.\.tools\dotnet\dotnet.exe' build .\ClipboardBridge.Standalone.csproj -c Release
```

`build.ps1` 会串起构建与测试，并产出 `artifacts\ClipboardBridge.exe`。

`build.ps1` 默认依次运行 Core 53 项、Native 16 项和 QA 47 项测试，并生成单文件 `artifacts\ClipboardBridge.exe`（同时复制到 `release\`）。额外脚本：

```powershell
# 真实桌面端到端（需要已解锁的交互式桌面；会独占剪贴板并在结束后恢复）
powershell -ExecutionPolicy Bypass -File .\qa\e2e-real.ps1

# standalone 启动/单实例冒烟
powershell -ExecutionPolicy Bypass -File .\qa\smoke-standalone.ps1
```

## 项目结构

```
src/ClipboardBridge.Core/     信封编码/分块/组装、zip 文件包、图片编码、设置模型与存储
src/ClipboardBridge.Native/   Win32 剪贴板监听、全局热键、SendInput、开机自启、单实例
src/ClipboardBridge.App/      托盘、现代设置窗口（自绘控件）、发送端/接收端调度
tests/                        Core / Native / QA 测试（QA 含可注入假剪贴板/假输入的模拟测试）
qa/                           QA 报告与真实桌面端到端脚本
release/                      可直接使用的单文件 exe
docs/CONTRACTS.md             并行开发用的接口契约与行为规格
ClipboardBridge.Standalone.csproj   单文件发布工程
```

## 信封格式（`@@XCB1|`）

单行 ASCII，无空格：

```
@@XCB1|ID=<16位hex>|P=<第几块>|N=<总块数>|T=<F|I|T>|NM=<base64url名称>|SM=<sha256>|SZ=<原始字节数>|Z=G|D=<base64url的gzip片段>
```

- `T`：`F` 文件/文件夹包（zip）、`I` 图片、`T` 文本。
- `D` 是 gzip 压缩后的 payload 的 base64url 片段；多块按 `P` 拼接后解码、解压并校验 SHA-256。
- 解析时容忍通道插入的换行/空格；任何截断、篡改、校验失败都会拒绝并提示，不会落盘或粘贴。
- 风险扩展名、zip-slip、解压大小和内存都有上限保护。

## 开发与测试

- 详细行为与 API 见 [`docs/CONTRACTS.md`](docs/CONTRACTS.md)。
- 核心单元测试覆盖信封往返/乱序/重复/篡改、zip-slip、风险扩展名、图片透明与缩放、设置回滚等。
- QA 的模拟测试覆盖发送/接收全链路、分块、可执行文件拦截、热键注入等待、恢复剪贴板与 Snipaste 格式组合。
- 真实端到端脚本 `qa/e2e-real.ps1` 会启动真实 exe，用真实剪贴板、真实全局热键和真实 SendInput 验证双模式、自动打包、热键还原与粘贴注入；需要已解锁的桌面，不要在有重要剪贴板内容时运行。完整验收结果见 [`qa/REPORT.md`](qa/REPORT.md)。
