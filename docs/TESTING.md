# 测试与验收

本文只列当前的测试入口、覆盖范围和已知空缺。实现说明见 [ARCHITECTURE](ARCHITECTURE.md)；历史运行记录与旧版证据从 Git 提交记录查询，不在工作树里重复保存。

## 自动化测试

在 `desktop/` 下运行：

```powershell
npm ci
npm test                    # Vitest：前端纯逻辑 18 项
npm run build               # tsc --noEmit + Vite 生产构建
cd src-tauri
cargo fmt --all -- --check
cargo test --workspace --offline
```

当前 Rust 工作区共 **168 项**通过：`clip-core` 99 项单测 + 4 项 golden 集成测试、`clip-desktop` 7 项、`clip-platform-macos` 24 项、`clip-platform-windows` 34 项；另有 2 个文档示例标记 ignored。测试在 Windows 上不启动 macOS 的 AppKit 代码路径。

覆盖重点：

- **协议与组装**：单块 / 多块 / 中文与 emoji 名称、乱序与交错会话、重复块与冲突、尾比特与截断 gzip、SHA-256 与大小校验、会话和内存上限。
- **文件与安全**：ZIP 打包、重名覆盖、符号链接、解压穿越 / 保留设备名 / 路径约束、风险扩展名识别与默认不写回。
- **设置**：默认值、边界归一、旧 JSON 迁移与字段兼容、平台托管的剪贴板开关、损坏文件备份、原子保存和 revision 冲突保护。
- **发送引擎**：后台准备不改剪贴板、外部复制丢弃旧任务、超限仍可粘贴、分块与停止、延迟信封首次读取后 600 ms 还原、多块每块交接、无人读取 1500 ms 保底、纯文本不打包。
- **接收引擎**：组装进度、落盘与仅保存、文本不落盘、最近接收三类状态与再次粘贴、停滞缺块提示，以及 4 秒晚到覆盖保护（修复同一传输信封 / 空内容，给用户新内容或另一传输让路）。最近接收覆盖 `recent.json` 跨进程持久化、重启不冒报「已写回」、旧版 `Received/` 目录（含 36 位 UUID）重建、损坏记录回退、可执行包默认拦截及拒绝越界顶层路径；文本正文与信封不入盘。
- **界面逻辑**：校验与提示、设置草稿与保存结果、分块进度、模板文案与方向顺序、版本显示、保留期下拉模板。

冻结 golden 夹具位于 `crates/clip-core/tests/fixtures/`，由 `tests/golden.rs` 读取。它们来自已移出当前树的 1.0.0 旧实现，用来防止线格式退化；不要为了让当前实现通过而重写夹具。Rust 侧有意采用的严格化差异记录在测试断言与 Git 历史中。

## CI

`.github/workflows/ci.yml` 在 `push main`、`v*` tag、PR 和手动触发时运行：

- **Windows**：Node 22 安装依赖 → `npm test` → `npm run build` → `cargo fmt --all -- --check` → `cargo test --workspace` → 构建 `qa_oracle` → 以 `tauri/custom-protocol` 构建 release exe → 输出 `ClipboardBridge_<x.y.z>_x64.exe` 和 SHA-256 artifact。
- **macOS**：前端测试 → `clip-core` 与 macOS 纯逻辑测试 → universal `.app` / `.dmg` → 输出 `ClipboardBridge_<x.y.z>_universal.dmg` 和 SHA-256 artifact。产物未签名。

CI 不运行交互桌面上的剪贴板 E2E，也不替代 macOS 真机验收。当前发布版本为 `2.0.2`；Windows、macOS jobs 均运行通过。

## Windows 真剪贴板 E2E

脚本：`qa/e2e-tauri.ps1`。它在已解锁的 Windows 交互桌面里用 Windows Forms 独立读写剪贴板、启动被测应用，并读取进程日志、落盘目录和实际剪贴板值。全程会改动剪贴板，开始时快照、结束时尽力恢复；运行期间不要操作键盘鼠标或复制内容。不需要 .NET SDK 或旧 C# 产物。

前置：

- Rust stable、MSVC Build Tools、Node.js 22+（仅构建前端）、WebView2 Runtime；
- 被测应用：默认 `desktop/src-tauri/target/debug/clipboardbridge.exe`，或用 `-Exe` 指向隔离目录里的 release / staged 可执行文件；
- 协议适配器：先构建 `cargo build -p clip-core --example qa_oracle --offline`（默认 `desktop/src-tauri/target/debug/examples/qa_oracle.exe`）。

运行（完整的可用参数在脚本头部注释；默认 6 项，加 `-IncludeImage` 两项、加 `-IncludeChunked` 一项，全开 9 项）：

```powershell
powershell.exe -NoProfile -ExecutionPolicy Bypass -STA -File qa\e2e-tauri.ps1 `
  -Exe <可执行文件> -OracleExe <qa_oracle.exe> `
  -DataDir <空目录> -KeepData -IncludeImage -IncludeChunked
```

- `-DataDir` 必须为空；脚本拒绝真实用户数据目录、仓库目录和符号链接。`-KeepData` 保留数据与报告，`-CleanDataDir` 允许清空后重跑。`-StopExisting` 才允许停止同名进程；`-SkipIfMissing` 仅用于缺依赖的 CI 占位，exit 0 不算通过。
- 覆盖：纯文本复制不改写；单文件 / 多文件发送与文件列表还原；位图发送；强制 3 块的分块发送；多块文本、文件包、文件包多文件、PNG 图片的接收、落盘与原生写回。发送输出会交给 `qa_oracle inspect` 用同一 `clip-core` 公共 API 重新组装并比对（报告 `coreRoundtrip=OK`）。这是集成往返自检，不是独立的第二套协议实现。
- 报告位于 `<DataDir>\e2e-tauri-report.txt`；日志在 `<DataDir>\logs\bridge.log`。失败时先看报告与日志末尾，常见原因是锁屏 / 剪贴板被占用、已有同名实例、`-DataDir` 非空或未构建 oracle。
- 在特殊低完整性工作区（例如某些代理沙箱）里，直接从仓库工作区启动应用可能因 WebView2 无法写 LocalAppData 而失败；把同一 exe 复制到 `%LOCALAPPDATA%` 下的普通目录再测，不要修改整个工作区的 ACL。
- **重要状态**：脚本最近一次全开 9/9 的记录在 UX V3 之前（该轮是旧版即时发送行为）；UX V3 的延迟渲染交接、新首启和托盘菜单尚未完整融入脚本或重新验收。不能把旧的 9/9 当作当前交付基线。当前引擎级行为由上面的自动化测试和独立的真机验证覆盖。

## 真机验证记录与待验收项

- **已实测（Windows）**：UX V3 后以正式构建验证过延迟信封在桌面云通道中被读取（首次可见文本为 `@@XCB1|`，通道读取 Unicode 文本并解压同步，约 0.6 秒后本机剪贴板回到原生格式）；也验证过安装版首启、方向切换、接收后自动粘贴，以及接收保护对晚到覆盖的修复。内网测试确认 Toast 能正常提示，手动再次粘贴可恢复；4 秒保护用于处理首次粘贴被通道事务覆盖的情况。具体提交和运行细节见 Git 提交记录。
- **仍需真机 / 人工验收**：不同真实机器和通道上的大文件、多块、跨平台传输；新版 E2E 脚本适配；安装、卸载、SmartScreen / 代码签名；macOS 的运行时。

## macOS Beta 验收边界

当前没有 Mac 真机验证记录：`clip-platform-macos` 只经过 Windows 主机上的纯逻辑测试、目标条件编译检查，以及 CI 的 universal 构建。任何 `NSPasteboard`、`UNUserNotificationCenter`、Tauri 主线程调度、菜单栏图标或登录项行为都应以真机结果为准。

真机验收至少覆盖：

1. 启动后剪贴板轮询不卡主线程、无 “NSPasteboard accessed off main thread” 日志；主线程误调用返回可读错误而不是死锁。
2. 文本往返（中文、emoji、多行、空串、超长）；Finder 复制单个 / 多个文件、文件夹、Unicode / 空格 / 百分号编码文件名，验证 `FileList` 顺序与路径；图片（PNG / TIFF、透明与不透明、截图工具实际格式）读取和写回，以及向备忘录、微信、Finder、浏览器等目标粘贴。
3. 通知首次不自动弹窗、请求授权、拒绝后的设置入口、通知点击与前台展示；须在签名后的 `.app` 上验证 bundle 标识与通知归属。
4. 截图/图片写入、信封与原生并存、菜单栏图标、`changeCount` 顺序以及高写入频率下的重试；`--startup`、登录项、单实例、关闭窗口后常驻与真正退出。
5. **跨平台文件名**：macOS 合法但 Windows 非法的文件名（`: ? * < > | "`、控制字符、段尾空格/点、`CON` 等保留设备名）目前不能保证互通；反斜杠会被当成路径分隔符，大小写不同的同名条目也可能在 Windows 合并，符号链接目录被跳过。macOS 发送端到 Windows 接收端的真机互传必须专门覆盖这些情况；未修复前不应宣称跨平台文件互传已验收。相关代码在 `clip-core/src/archive.rs`。

## 测试维护约定

- 改协议、默认参数或剪贴板交接时序时，同时更新前后端默认值与对应单测；golden 夹具只在协议有意升级并同步版本化时新增，不覆盖旧夹具。
- 真机证据写入提交信息或 issue / PR 评论，而不是把日志、截图、原型 HTML 再复制进 `docs/`。当前树只保留仍能指导开发与验证的文档。
- 一次 `-SkipIfMissing` 的 exit 0、只有构建成功的 CI，或测试数量增加，都不等于跨机、安装或 macOS 验收通过。
