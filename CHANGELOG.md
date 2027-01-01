# Changelog

本项目的显著变更记录在此。格式参考 [Keep a Changelog](https://keepachangelog.com/zh-CN/1.1.0/)。

## [Unreleased] — 2.0.1（Tauri 2 重构）

### Added

- 全新桌面实现（`desktop/`）：Tauri 2 壳层 + 纯 Rust 核心 `clip-core` + Windows / macOS 平台层。
- 新设置界面：900×640 紧凑窗口，左侧分类切换发送端 / 接收端，两模式同高；控件改动即保存（无「确定 / 取消」），保存失败自动回滚并提示；「恢复默认」需二次确认。
- macOS 支持（目标 macOS 12+，Beta，未签名构建）。
- 自绘 toast 浮窗与接收进度浮窗；托盘 tooltip 显示发送进度。
- 设置 revision 校验（多窗口 / 托盘并发保存冲突保护）。
- 设置文件损坏时先备份再回退默认；首次迁移前备份旧 `settings.json`。
- 冻结协议 golden 向量与 4 项 Rust golden 集成测试：夹具位于 `desktop/src-tauri/crates/clip-core/tests/fixtures/`，来自 1.0.0 旧实现的真实输出，用于长期兼容性回归。
- 第二次启动改为唤起已运行实例并打开设置窗口（不再弹「已在运行」提示框）。
- 普通手动启动后右下角保留模式提示（首次安装改为引导选择方向）：按实际自动打包开关说明能力与本机粘贴；`--startup` 登录自启保持静默，已有真实 toast 时优先保留真实通知。提示采用 UX V3 的无品牌、无端名紧凑样式。
- 壳层新增启动/模式切换提示文案单测（`clip-desktop` 5 → 7 项，工作区共 155 项）：覆盖接收端粘贴快捷键、发送端文件/图片开关四种组合、关闭自动打包时不虚假承诺，以及模式切换文案。
- 开发文档：[`docs/tauri/DEV_API.md`](docs/tauri/DEV_API.md)（核心 API / 平台 trait）与 [`docs/tauri/E2E_TAURI.md`](docs/tauri/E2E_TAURI.md)（Windows 真桌面 E2E 用法与结果）。
- **UX V3 进入生产**，设计口径与实现清单见 [`docs/tauri/UX_V3_DRAFT.md`](docs/tauri/UX_V3_DRAFT.md)：发送端默认「本机优先」，后台异步准备期间不改剪贴板；Windows 完成后以延迟渲染纯文本信封交接，首次读取材料化后约 600 ms 宽限写回原生（详见 Fixed）；隐藏开关仅保留在引擎/设置 JSON 并由平台托管。同 token 的加载→就绪原地更新与 500 ms 最短 loading、停止分块、超限、接收可执行包、最近接收再次粘贴等反馈统一为八类 V3 Toast。设置窗 900×640 改为单个方向下拉、发送端「准备内容 / 打包与分块」与接收端「收到后 / 最近接收」等高双卡、贴底通栏「通用」、首启方向选择页与「Powered by jingzhi」签名；去掉图片格式/质量/最大边与兼容模式界面。全部平台图标换为「双端一线」，托盘菜单去掉方向项，托盘图标以右下角橙/蓝点区分当前方向。
- **2.0.1**：设置页右上角、首次启动页页脚显示当前应用版本（`v<x.y.z>`，直接读取 Tauri 配置，避免界面与安装包版本不一致）；接收端「最近接收」滚动区由三行增高至四行，更多记录在卡内滚动。
- 测试：前端 Vitest 18 项纯逻辑单测；`clip-core` 96 项单测 + 4 项 C# golden 集成测试；平台与壳层纯逻辑单测共 65 项，工作区合计 165 项。新增覆盖延迟渲染材料化后的原生还原、多块延迟交接与停止还原、最短 loading、外部复制丢弃旧准备、接收最近列表与停滞刷新、平台托管设置、托盘双模式图标、接收端晚到覆盖保护。
- GitHub Actions CI：Windows 运行前端测试/构建、Rust 格式检查与工作区测试、构建 release exe；macOS runner 运行核心/平台单测并构建 universal `.app` + `.dmg`（Beta，未签名）。真实剪贴板 E2E 只在交互式 Windows 桌面本地/验收机执行。
- Windows 真桌面 E2E 证据：debug 与 release 可执行文件均以隔离数据目录全开 9/9 通过（文件/图片/多块收发与原生剪贴板恢复），报告收录于 `docs/tauri/evidence/`。
- V2-only 仓库清理后的 E2E：新增 `clip-core` 的 `qa_oracle` 示例作为协议适配器与夹具生成器，去掉脚本对 .NET / 旧 C# DLL 的依赖；以 release exe 复跑全开 **9/9** 通过，报告见 `docs/tauri/evidence/windows-e2e-v2-oracle-2027-01-01.txt`。
- Windows NSIS 安装包（含离线 WebView2，未签名）已用 `tauri build --bundles nsis` 成功构建；安装/卸载与签名尚需干净验收机手测。
- GitHub Actions CI 在提交 `2dd3cb4` 上双 job 通过：Windows 前端/格式/工作区测试 + release exe artifact，macOS 前端/核心与平台单测 + universal `.app`/`.dmg` artifact。
- V2-only 清理提交 `1b0aa22` 的 GitHub Actions run [`53083126802`](https://github.com/jingzhiz/clipboard-tool/actions/runs/53083126802) 双 job 全步骤通过：Windows 运行前端测试/构建、Rust fmt 与工作区 153 项测试、构建 `qa_oracle` 示例及 release exe artifact；macOS 运行前端/核心与平台纯逻辑测试并产出 universal `.app`/`.dmg` artifact。证据见 [`docs/tauri/evidence/ci-run-2027-01-01-v2-only.txt`](docs/tauri/evidence/ci-run-2027-01-01-v2-only.txt)。
- 启动/切换提示修复提交 `3ce917e` 的 GitHub Actions run [`53097836693`](https://github.com/jingzhiz/clipboard-tool/actions/runs/53097836693) 双 job 全部成功：Windows 通过 155 项测试并以 `tauri/custom-protocol` 成功构建 release exe，macOS 通过纯逻辑测试并打包 universal `.app`/`.dmg`；本地正式静态 release 启动提示/双向切换提示与 `--startup` 静默实测、真剪贴板 E2E **9/9** 通过。证据见 [`docs/tauri/evidence/windows-startup-hint-2027-01-01.txt`](docs/tauri/evidence/windows-startup-hint-2027-01-01.txt)、[`docs/tauri/evidence/windows-e2e-release-v2-oracle-2027-01-01.txt`](docs/tauri/evidence/windows-e2e-release-v2-oracle-2027-01-01.txt) 与 [`docs/tauri/evidence/ci-run-2027-01-01-startup-hint.txt`](docs/tauri/evidence/ci-run-2027-01-01-startup-hint.txt)。

### Changed

- 按产品评审调整分块与自动打包默认参数：封装上限默认仍 50 MB，可调范围上限由 100 MB 扩至 **1024 MB**；自动分块阈值默认 10 MB → **25 MB**、每块默认 3 MiB → **5 MiB（5,242,880 字符）**。前端 `DEFAULTS`、`validation.ts`、`templates.ts` 与 Rust `AppSettings::default()`/`normalize()` 同步；旧格式每块历史默认值迁移到 5 MiB，当前格式的自定义值保留。前端测试增至 16 项，工作区 155 项全通过。
- 托盘通知从系统气泡改为自绘 toast（Windows）。
- 设置项不变，与旧版 `settings.json` 兼容（旧字段自动升级，未知字段忽略）。
- 数据目录沿用 `%LOCALAPPDATA%\ClipboardBridge`（可用 `CLIPBOARD_BRIDGE_DATA` 覆盖）；macOS 使用 `~/Library/Application Support/ClipboardBridge`。
- 打包由 .NET 单文件 exe 改为 Tauri NSIS 安装包（含离线 WebView2 安装器）；macOS 使用 GitHub Actions 构建 `.app` / `.dmg`。
- `qa/e2e-tauri.ps1` 改用 `clip-core` 的 `qa_oracle`（`encode` / `pack-encode` / `inspect`）生成接收夹具并回读发送信封；报告字段由旧 C# 交叉校验改为 `coreRoundtrip=OK`，只要求 Windows PowerShell 5.1，不再需要 .NET SDK 或旧 C# 产物。
- 今后所有分发产物文件名都带 `x.y.z` 版本号：Windows 独立可执行文件 `ClipboardBridge_<x.y.z>_x64.exe`、NSIS 安装包 `ClipboardBridge_<x.y.z>_x64-setup.exe`、macOS 镜像 `ClipboardBridge_<x.y.z>_universal.dmg`。本机 `npm run release:collect`（或 `release:build`）只保留当前版本产物；GitHub Actions 的 Windows 与 macOS artifact 也按同一规则命名，并在校验文件中记录带版本的文件名。`release/` 为本地产物、已忽略不入库。

### Fixed

- UX V3 收尾修正：方向下拉的点击层置于侧栏占位之上，发送端/接收端可正常切换；接收端左卡调整为「收到后 → 自动放入剪贴板 → 允许写回可执行文件包 → 预览 → 安全提示」；预览恢复为标题在上、文件/文件夹/图片标签与 `Ctrl+V` 在下且不再互相压叠；接收保留期由原生 `<select>` 改为自绘下拉；Toast 窗口增加四周 12 px 透明阴影留边并按气泡外框高度调整，修复顶部被裁平与圆角丢失。前端测试增至 18 项。
- Windows 发送端剪贴板交付改为**延迟渲染纯文本信封**：后台准备不改剪贴板；完成后登记 `CF_UNICODETEXT` 延迟格式，首个读取触发 `WM_RENDERFORMAT` 实物化并产生序列号，发送端在 600 ms 宽限后写回原始 FileDrop/Bitmap；无人读取时 1500 ms 保底还原，分块最后一块或「停止发送」也会还原。桌面云通道实测：首次读取后约 0.6–0.7 秒剪贴板只剩原始 `FileDrop`，云通道日志确认读取 `0xD` 格式、解压并完成交接。
- **修复接收端首次自动粘贴被通道晚到写入覆盖**：真机日志显示原生文件写回成功约 312 ms 后，桌面云仍有外部剪贴板写入，导致 Toast 正常但第一次 `Ctrl+V` 无内容，手动「再次粘贴」才成功。接收端现于写完后的 4 秒内每 350 ms 复核：若仍为同一传输的信封或被清空则再次写回原生；若用户复制了新内容或另一传输信封则立即让路。
- 修正 base64url 字母表映射（`-`→62、`_`→63）与尾块未使用低位清零校验，修复旧 C# 实产多块信封解压/解码失败；严格拒绝非规范尾比特、gzip 尾随垃圾与缺 ISIZE 的截断 gzip（旧 C# 的宽松接受与 Rust 实际选择见 `docs/tauri/GOLDEN.md` §5.1）。
- Windows 接收文件后写回剪贴板的路径改为普通绝对路径，去掉 `fs::canonicalize` 的 `\\?\` verbatim 前缀；修复资源管理器/Office/.NET `Clipboard.GetFileDropList()` 读到空文件列表的问题。
- 富文本预扫描不再把 WinForms/OLE 自动附带的 `DataObject` + `Ole Private Data` 包装误判为富文本/Office 内容，并补齐 `Art::`、`Microsoft Office` 前缀识别；修复截图/位图与纯文本被错误跳过自动打包的问题。
- 设置 JSON 解析兼容 0/1 布尔数值与无小数整数值浮点；toast 字节数格式化改为与 .NET 自定义格式一致的 half-away-from-zero 舍入；图片文件名净化避开保留设备名与扩展名伪装。
- 修复 Rust 测试夹具中的误断言并补齐 ZIP 重名覆盖、符号链接条目、base64url 尾比特与组装边界用例；清理 3 个 dead_code 编译警告。
- 修复启动初始化竞态：把 Rust 侧 `frontend-ready` 监听与 `AppCtl` 托管状态都提前到创建 webview 之前（actor 线程随后启动，早期 IPC 请求在通道内排队），避免 toast 窗口就绪过早导致启动提示/「最新 live toast 重放」丢失，以及设置窗刚加载时 `get_settings` 报 `state not managed for field ctl`。已在无 Vite 开发服务的正式静态 release 上实测。
- 修复 Windows 发布构建未启用 `tauri/custom-protocol` 的问题：本地文档/收集脚本改以 Tauri CLI 或显式特性构建；CI 的 Windows release exe 构建同步加 `--features tauri/custom-protocol`，避免产出依赖 Vite 开发服务器的 exe。

### Removed

- **旧版 C# / WinForms（1.0.0）实现整包移出当前代码树**：`src/`、`tests/`、`ClipboardBridge.sln`、`ClipboardBridge.Standalone.csproj`、`Directory.Build.props`、`build.ps1`、`release/`（含旧 exe）、`tools/make-icons.ps1`。
- 移除旧 C# QA 资产与工具：`qa/golden/`（.NET 生成器/校验器及重复 generated 输出）、`qa/e2e-real.ps1`、`qa/smoke-standalone.ps1`、`qa/REPORT.md`；Rust 回归所需的冻结夹具保留在 `clip-core/tests/fixtures/`。
- 移除旧 `docs/CONTRACTS.md`、旧 WinForms 界面截图 `docs/screenshots/` 及不再使用的 .NET/VS 忽略规则；1.0.0 实现可从 Git 历史（如 `0c7c23e`）查阅。

## [1.0.0] — 旧版（C# / WinForms）

### Added

- 发送端 / 接收端双模式、托盘菜单与 WinForms 设置窗口。
- 文件 / 文件夹 ZIP 打包、图片编码（自动 / PNG / JPEG）、`@@XCB1|` 信封、阈值触发的单遍分块与自动组装校验。
- 接收端自动写回剪贴板、风险扩展名拦截、接收目录保留期清理。
- 发送后自动还原本地剪贴板、开机自启、单实例、日志与 `CLIPBOARD_BRIDGE_DATA` 环境变量。
- 单文件 `ClipboardBridge.exe` 发布与 QA 测试套件。
