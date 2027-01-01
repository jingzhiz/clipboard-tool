# 剪贴桥 Tauri 2 重构技术方案

> **历史规划文档（2027-01-01 仓库清理后注）**：本文是 V2 重构前的技术提案，文中“旧 C# 保留在 `src/`、`build.ps1` 不动”、`docs/CONTRACTS.md` 及旧 C# 源码路径描述的是重构启动时的基线，**均已过时**：旧 C# 实现、构建脚本与旧契约文档已从当前代码树移除。当前可运行代码只在 `desktop/`，实际导出 API、E2E 与验收结果以 [`DEV_API.md`](DEV_API.md)、[`E2E_TAURI.md`](E2E_TAURI.md)、[`APP_IPC.md`](APP_IPC.md) 为准；文中规划项若与实现有差异，以代码和这些文档为准。

> 状态：v1 技术负责人提案（2026-12-30）。依据 `c08e888` 的源码与 `docs/CONTRACTS.md` A 节（v2）；PRD/UI/测试方案由 lead 汇合后另行对齐。本文只定方案，不写生产代码。
> 约定：`src/...`、`docs/...` 均相对仓库根；行号以 `c08e888` 为准。本文的“已确认”只表示源码如此，不冒充跨实现已实测；互通结论以 W1 的 golden 向量为准。

## 0. 结论摘要

- **Tauri 2.13.1 + Rust stable 1.101.0（edition 2021）+ 原生 TypeScript/DOM + Vite 8**；不用 React/Solid、不用 UI 框架。Node 升到 22 LTS（本机 20.18.1 不满足 Vite 8 的引擎要求；不想升 Node 就锁 Vite 6.4.6，见 §1）。
- **三 crate + app**：`clip-core`（无 Tauri；协议、压缩、归档、图片、设置、收发状态机等纯逻辑）、`clip-platform-windows`、`clip-platform-macos`，以及 `src-tauri` 根包（Tauri app，负责托盘、窗口、IPC）。旧 C# 原样保留，`build.ps1` 不动。
- **剪贴板原始字节永远不进 WebView**：读写、ZIP、PNG/JPEG 编解码、gzip/base64/SHA-256、分块发送、接收拼装全在 Rust；前端只收小 JSON（设置、进度、文案）。
- **Windows 原生反馈用 Tauri 无焦点浮窗**；**macOS 用 `UNUserNotificationCenter` 薄适配**，不用 `tauri-plugin-notification` 的默认通知路径（其桌面实现走旧通知 API，拿不到真正的授权态）；浮窗在 mac 上只作降级，不依赖系统通知权限。
- **设置窗按用户最新要求（视觉/布局由 UI 设计负责）**：约 840×600、最大不超过 900×640；左侧分类侧边栏，右侧切换内容，不新开窗；**即改即存、没有确定/取消按钮，保存失败回滚并显示原因**（§4.2、§4.4、§5.2）。
- 最大风险是 **macOS 无法在本机实测**（平台层、通知授权、签名）与**超大信封内存峰值**，不是协议本身；W4 必须真机和 CI 闭环，未闭环前不宣称 macOS 正式可用。

## 1. 技术选型、版本矩阵与依赖

### 1.1 选型结论

1. **Rust stable ≥1.94，edition 2021**。用 `rust-toolchain.toml` 锁 `1.101.0`（及 rustfmt/clippy），提交 `Cargo.lock`；MSRV 以 W0 实测为准。理由：Tauri 2 官方主推、`windows`/`objc2` 生态完整，单二进制、无 GC，适合常驻托盘。
2. **前端：Vite + TypeScript + 原生 DOM，无框架**。设置表单只有十余个字段，进度窗/toast 无路由、无深层组件复用；React/Solid 的运行时、状态模型和包体都不划算。按 Tauri 多窗口加载同一 `index.html`，以 `?win=settings|progress|toast` 选入口；TS 类型只服务 UI，不复制协议实现。Vitest 仅测纯前端小函数。
3. **Node 22 LTS（≥22.12）**。Vite 8.4.6 的 engines 为 `^20.19.0 || >=22.12.0`，本机 20.18.1 不够；CI 用 `actions/setup-node` 的 `node-version: 22`。W0 若不允许升级 Node，则退到 Vite 6.4.6 + TypeScript 5.9.3 + Vitest 3.2.4，其余不变。
4. **不引入 sidecar/额外进程**：一个 Tauri 进程内有 Tauri 主线程、引擎 actor 线程、剪贴板 I/O 线程（Win）、CPU worker 线程；显式控制，不用“每件事一个 async task”。

### 1.2 版本矩阵（2026-12-30 从 npm/crates.io 查询；W0 再以 lockfile 冻结）

| 组件 | 版本 | 用途/备注 |
| --- | --- | --- |
| Rust toolchain | stable 1.101.0；edition 2021 | `x86_64-pc-windows-msvc`、`aarch64-pc-windows-msvc` 可选、`aarch64-apple-darwin` + `x86_64-apple-darwin` |
| Tauri | `tauri` 2.13.1；`tauri-build` 2.8.1 | `tray-icon` feature；`tauri::Manager`、自定义命令、事件、窗口 |
| Tauri CLI / JS API | `@tauri-apps/cli` 2.13.1；`@tauri-apps/api` 2.13.0 | 仅 `invoke`/`event`；前端不引入任何插件 JS 包 |
| 前端构建 | Vite 8.4.6；TypeScript 5.9.3；Vitest 4.1.12 | 运行时仅 `@tauri-apps/api`；无 React/Solid/CSS 框架 |
| Node | 22 LTS（本机 20.18.1 需升级） | npm 随 Node；不新增 pnpm/yarn |
| `tauri-plugin-single-instance` | 2.5.5 | 第二实例回调；Windows 额外保留旧命名 Mutex |
| `tauri-plugin-autostart` | 2.7.0 | Win：HKCU Run；mac：LaunchAgent plist（§3） |
| `tauri-plugin-opener` | 2.7.3 | 仅 Rust 端打开接收目录/日志目录 |
| `windows` | 0.101.0 | Win32 API；features：`Win32_System_DataExchange`, `Win32_System_Memory`, `Win32_System_Ole`, `Win32_UI_WindowsAndMessaging`, `Win32_UI_Shell`, `Win32_Graphics_Gdi` |
| `objc2` / `objc2-foundation` / `objc2-app-kit` | 0.6.5 / 0.3.2 / 0.3.2 | `NSPasteboard`、`NSURL`、`NSData`、`NSString`、`NSArray` |
| `objc2-user-notifications` / `block2` | 0.3.2 / 0.6.2 | UNUserNotificationCenter 与授权回调；可选 `objc2-service-management` 0.3.2（见 D2） |
| `serde` / `serde_json` / `thiserror` | 1.0.230 / 1.0.157 / 2.0.27 | 设置与事件 DTO；core 错误类型 |
| `flate2` / `base64` / `sha2` | 1.2.0 / 0.23.1 / 0.11.3 | gzip、base64url、SHA-256；gzip 字节不承诺与 .NET 相同 |
| `image` | 0.25.10 | `default-features=false`，按需 `png/jpeg/tiff/bmp`；DIB 用 `bmp` 或手写解析 |
| `zip` / `time` | 9.10.1 / 0.3.55 | ZIP 打包/安全解压；时间戳与 `截图_yyyyMMdd_HHmmss` |

**不启用**：`tauri-plugin-notification`（§3.4）、`tauri-plugin-fs`（前端不碰文件系统，Rust 用 `std::fs`）、`tauri-plugin-dialog`（P0 无目录设置，见 §4.4 与 D3）、`tauri-plugin-clipboard-manager`、shell/http/process/global-shortcut/updater/log。Tauri 传递来的 `tokio` 只用 `sync` 做 oneshot，不单独起 runtime 逻辑。

### 1.3 工具链安装（Windows 11，无 Rust/MSVC）

- 必须：**rustup + MSVC Build Tools**。`winget install Rustlang.Rustup`；`winget install Microsoft.VisualStudio.2022.BuildTools`，在 VS Installer 勾选 “使用 C++ 的桌面开发”（MSVC v143、Windows 10/11 SDK、CMake 可选）。W0 用 rustup 安装 `stable-x86_64-pc-windows-msvc`、设为默认并加 `rustfmt`/`clippy`，约 0.5–1 人日（含下载），安装包约 2–4 GB、展开约 5–9 GB，214 GB 空闲磁盘足够。**应用运行不需要管理员权限，但 Build Tools 安装器通常需要 UAC 提权**；若公司策略禁止提权，W0 会卡住，须提前申请或用已装 VS 的机器。
- **GNU 工具链不作正式路线**：Tauri 2/`windows` crate 的官方目标与 CI 模板是 MSVC；GNU 在链接 Windows system libs、`windows-sys` 和 NSIS/WiX 打包链上易踩坑，省下的仅是 Build Tools 的体积，不值得。结论：**不推荐，标“待验证”，不要排进 W0 关键路径**。WSL2/交叉编译只能绕到 GNU 或 `xwin`，仍属非官方路径且调试/打包更绕，不选。
- 本机已验证：`cargo`/`rustc`/`rustup`/`cl`/`link`/`clang`/`vswhere` 均缺失；Node、npm、pnpm 存在；Edge 未在 PATH（按常见安装路径找）；WebView2 Runtime 159 与 WebView2Loader 由 Tauri 运行时处理。
- W0 结束必须以 `cargo tauri info`、`cargo tauri build --debug` 验证；若 `cargo tauri info` 报 WebView2/Windows SDK 缺项，先补 Build Tools 组件再写业务代码。

## 2. 仓库结构与 `clip-core`

### 2.1 目录（新增 `desktop/`；旧树不动）

```text
clipboard-tool/
├─ docs/tauri/TECH_PLAN.md                 # 本文（不改其他 docs）
├─ desktop/
│  ├─ package.json  package-lock.json  vite.config.ts  tsconfig.json  index.html
│  ├─ src/ {main.ts, settings.ts, progress.ts, toast.ts, ipc.ts, styles.css}
│  └─ src-tauri/                            # Tauri app crate（根包 clip-desktop）+ workspace root
│     ├─ Cargo.toml  Cargo.lock  tauri.conf.json  build.rs
│     ├─ capabilities/default.json  icons/  Info.plist
│     ├─ src/ {main.rs, app.rs, actor.rs, commands.rs, tray.rs, windows.rs, notify.rs, logging.rs}
│     └─ crates/
│        ├─ clip-core/src/ {lib.rs, model.rs, envelope.rs, assembler.rs, archive.rs, image.rs, settings.rs, paths.rs, platform.rs, sender.rs, receiver.rs, clock.rs}
│        ├─ clip-platform-windows/src/ {lib.rs, worker.rs, dib.rs, dropfiles.rs}
│        └─ clip-platform-macos/src/ {lib.rs, pasteboard.rs, notify.rs, autostart.rs}
├─ src/  tests/  qa/  build.ps1             # 旧 C# 与旧构建脚本原样保留，继续可构建/回退
├─ release/  artifacts/                     # 旧产物保留；新的放 desktop/target 或 artifacts/tauri/
```

旧 C# 的 **保留/归档策略**：主分支保留 `src/`、`tests/`、`build.ps1`、`release/ClipboardBridge.exe`（只读参考与回退）；Tauri 可发布时打 `legacy-winforms` tag 并在 README 标“旧实现，仅维护安全修复”。Tauri 不依赖任何 C# 程序集/进程；`release/ClipboardBridge.exe` 不被新构建覆盖，新产物用独立文件名并带版本号。Windows 专属的历史 QA 脚本不强行迁入新 CI，核心算法迁为 Rust 单测，端到端新建。

### 2.2 模块职责

- **`clip-core`**：纯逻辑，无 Tauri、无 Win32/AppKit。包含 `EnvelopeCodec`、`EnvelopeAssembler`、`ArchiveHelper`、`ImageCodec`（依赖 `image` 但无系统图形上下文）、`AppSettings`/`SettingsStore`、路径模型、`SenderEngine`/`ReceiverEngine`（注入假平台/假时钟）、`ClipboardContent` 等平台无关模型。可编译到 Windows/macOS/Linux；`cargo test -p clip-core` 是 W1 门槛。
- **`clip-platform-windows`**：`ClipboardPlatform` 的 MSVC 实现（隐藏窗口、消息循环、CF_HDROP/CF_DIB(V5)/PNG、Unicode）；不包含业务定时器和设置。
- **`clip-platform-macos`**：`ClipboardPlatform` 的 AppKit 实现（主线程 NSPasteboard 桥）、UN 通知适配（macOS 13+ 的 SMAppService 仅作 D2 可选项）；crate 用 `#[cfg(target_os = "macos")]` 隔离，Windows 本地不编译它。自启默认由 app 配置的 autostart 插件负责，不在该 crate 重复实现。
- **app crate（`src-tauri`）**：组合根；创建平台、设置 store、引擎 actor、托盘、窗口和事件桥；不含协议算法。

### 2.3 关键接口草案（W1 可微调；行为契约以此为准）

```rust
pub type Seq = u64;                       // Win GetClipboardSequenceNumber / mac changeCount；只比较
#[derive(Clone, Copy, Debug, Default)]
pub struct ReadFlags { pub files: bool, pub image: bool, pub text: bool }
#[derive(Clone, Debug)]
pub struct EncodedImage { pub format: ImageFormat, pub bytes: Vec<u8> }
#[derive(Clone, Debug)]
pub struct ImagePayload { pub pixels: image::RgbaImage, pub original: Option<EncodedImage>, pub has_alpha: bool }
#[derive(Clone, Debug)]
pub enum ClipboardContent { FileList(Vec<std::path::PathBuf>), Image(ImagePayload), Text(String) }
#[derive(Clone, Debug)]
pub struct ClipboardSnapshot { pub sequence: Seq, pub content: ClipboardContent, pub rich_text: bool }
#[derive(Clone, Debug)]
pub enum NativeClipboard {
    Files { paths: Vec<std::path::PathBuf> },
    Image { payload: ImagePayload, add_file: Option<std::path::PathBuf> }, // 接收写回：位图 + 落盘文件
    Text(String),
}
#[derive(Clone, Debug)]
pub enum ClipboardWrite { Envelope { text: String, native: Option<NativeClipboard> }, Native(NativeClipboard) }
#[derive(Clone, Copy, Debug)] pub struct WriteReceipt { pub sequence: Seq, pub wrote_native: bool }
#[derive(Clone, Debug)] pub struct PlatformError { pub message: String, pub busy: bool }

pub trait ClipboardPlatform: Send + Sync + 'static {
    fn change_count(&self) -> Result<Seq, PlatformError>;
    fn read(&self, flags: ReadFlags) -> Result<Option<ClipboardSnapshot>, PlatformError>;
    fn write(&self, write: ClipboardWrite) -> Result<WriteReceipt, PlatformError>;
}

pub enum EngineEvent {
    Toast { level: ToastLevel, text: String, duration_ms: u32 },
    SendProgress(Option<SendProgress>),       // None = 清空托盘状态
    ReceiveProgress(Option<ReceiveProgress>), // None = 收起进度窗
    ReceiveCompleted(CompletedSummary), StateChanged,
}
pub trait Clock: Send + Sync { fn now(&self) -> std::time::Instant; }
pub trait SettingsHandle: Send + Sync { fn snapshot(&self) -> AppSettings; }
pub type EventSink = Box<dyn FnMut(EngineEvent) + Send + 'static>;
```

- `read(flags)` 按调用方要求返回**当前优先级最高的一个** `ClipboardContent`：files 优先，其次 image，最后 text；files 存在但 `AutoPackFiles=false` 时 sender 直接忽略，不回退到图片（与 C# 一致）。`rich_text` 只在 Windows Office/RTF 私有格式命中时为 true，由平台预扫描格式名；mac 等价格式清单是 W4 待确认项。
- `write(Envelope{text,native:None})`：只写纯文本信封；`native:Some`：同一事务里“原格式 + 信封文本”；`write(Native(...))`：仅写回原生内容（接收还原或发送 1.5s 还原本地）。`WriteReceipt.sequence` 是**写完后的系统序列号**，引擎把它记为 `last_own_seq`；这是“自己写的”唯一判据。
- `SenderEngine` / `ReceiverEngine` 是同步状态机（由 actor 驱动），建议签名为 `SenderEngine::new(Arc<dyn ClipboardPlatform>, Arc<dyn SettingsHandle>, Arc<dyn Clock>, EventSink)`、`on_clipboard_snapshot(ClipboardSnapshot)`、`notify_external_change()`、`tick(Instant)`、`resend_last() -> bool`、`cancel()`；`ReceiverEngine::new(同上)`、`on_text_snapshot(ClipboardSnapshot)`、`tick(Instant)`、`paste_latest() -> bool`、`cleanup_old_received(bool force)`。重活不在状态机里做，见 §4。
- 平台事件入口不放进 trait：Windows 由平台 crate 暴露 `spawn_clipboard_worker(on_change: impl Fn(Seq)+Send)`；mac 由 app 的 300ms 时钟调用 `change_count()`。trait 方法内部负责线程切换（Win worker / mac main thread），上层不感知。
- C# 旧接口可对照：`Platforms.cs:16-45`（读/写/序列号）、`ClipboardAccess.cs:49-76`（写入与自有序列号）、`SenderEngine.cs:118`、`ReceiverEngine.cs:163`。旧接口把 `Image` 当系统对象持有，新接口改成拥有所有权的纯数据，避免 GDI/NSImage 生命周期跨线程。

### 2.4 线格式对照（逐项，以 `EnvelopeCodec.cs` 为准）

```text
@@XCB1|ID=<16位小写hex>|P=<1基块号>|N=<总块数>|T=<F|I|T>|NM=<base64url UTF-8名称>|SM=<64位小写hex>|SZ=<原始字节数>|Z=G|D=<base64url gzip 片段>
```

| 项 | 已确认规则（附带出处） |
| --- | --- |
| 前缀/字段 | `@@XCB1|`；顺序固定 `ID,P,N,T,NM,SM,SZ,Z,D`，不允许多余字段或尾随 `|`；见 `EnvelopeCodec.cs:13,243-254,316-347`。 |
| ID | 8 字节随机数的 16 位小写 hex；一个包只生成一次，所有块共用；`EnvelopeCodec.cs:22,91,649-658`。 |
| P/N/T | P/N 为无前导零的十进制；N∈1..128、P∈1..N；T 只能是 `F`/`I`/`T`；`EnvelopeCodec.cs:18,261-271,273,660-693`。 |
| NM | 名称按 UTF-8（编码端严格；解码端严格拒绝非法 UTF-8）取字节，再转**无填充 base64url**；空名称编码成空串；`EnvelopeCodec.cs:77-87,415-440,633-636`。 |
| SM | **原始未压缩 payload** 的 SHA-256，小写 hex，64 字符；不是 gzip 或信封的哈希；`EnvelopeCodec.cs:23,88,276-279,479-485`。 |
| SZ | 原始 payload 字节数，十进制；0..134,217,728（128 MiB）；`EnvelopeCodec.cs:19,281-285`。 |
| Z | 只接受大写 `G`，表示 gzip；`EnvelopeCodec.cs:287-290,695-718`。 |
| D | 无填充 base64url（仅 `A-Z a-z 0-9 _ -`，每块非空）；D 是**整份 `gzip(payload)` 的 base64url 字符串**按字符切片的连续子串，不是“先按字节分块再逐块 base64”；所有块按 P 拼回完整 base64url 后才解码；`EnvelopeCodec.cs:89-90,88,297-300,140-164,487-548`。 |
| 空白/解析 | 单行 ASCII 输出不含空白；解析先 `Trim()`，检查前缀后再删除内部 `' '`、`\t`、`\r`、`\n`；其他字符不宽容；解析失败返回 false/错误；`EnvelopeCodec.cs:178-237,199-221,349-383`。`LooksLikeEnvelope` 仅做 Trim+前缀判断，`EnvelopeCodec.cs:28-36`。 |
| 上限 | payload ≤128 MiB；N≤128；单个信封 ≤256 MiB 字符（`.Length`，ASCII 下等于字节）；编解码两端都查；`EnvelopeCodec.cs:18-20,69-73,115-137,166-170,194-197,281-285`。 |

**EncodeCore 的分块算法**（`EnvelopeCodec.cs:57-176`）：

1. 校验 payload 非空、非 null、≤128 MiB；Kind 必须已知。名称编码失败、哈希、gzip、base64url 失败均报错，不写剪贴板。
2. `encodedName=Base64Url(UTF8(name))`；`hash=SHA256Hex(payload)`；`encodedData=Base64Url(Gzip(payload))`；`id=randomHex(8)`。
3. `headerChars = (Prefix + "ID=" + id + "|P=1|N=1|T=" + kindChar + "|NM=" + encodedName + "|SM=" + hash + "|SZ=" + payload.Length + "|Z=G|D=").Length`。这是 UTF-16 字符数（这里全 ASCII）；阈值比较用 `headerChars + encodedData.Length`。
4. 仅当 `maxPayloadChars > 0 && thresholdChars > 0` 才走阈值：若 `headerChars + encodedData.Length <= thresholdChars`，则 `maxPayloadChars=0`（**单块整份写**，即使整份比每块大小大）；否则 `thresholdExceeded=true`，且若 `maxPayloadChars >= encodedData.Length` 则改成 `max(1, encodedData.Length/2)`。
5. `total = max(1, ceil(encodedData.Length / maxPayloadChars))`（`maxPayloadChars<=0` 时 `total=1`）；若 `total > MaxParts(128)` 抛错。若 `thresholdExceeded && total < 2`，强制 `total=2`，并令 `maxPayloadChars = min(maxPayloadChars, max(1, encodedData.Length/2))`。所以“超过阈值但每块大小足以装下整份”会至少 2 块。
6. 第 i 块（0 基）`D = encodedData[i*maxPayloadChars .. min(len, (i+1)*maxPayloadChars)]`；各块头相同，只有 `P` 为 i+1、`N=total`；每块字符串长度再查 ≤256 MiB。`maxPayloadChars<=0` 或 `thresholdChars<=0` 按旧语义单块（`EncodeParts(package,0)`）。
7. 设置到算法的映射：`ChunkThresholdMegabytes * 1,048,576` 作为 **thresholdChars**；`ChunkPayloadChars` 直接作为 **maxPayloadChars**（字段本身是字符数，默认 3,145,728 = 3 MiB）；`ChunkingEnabled=false` 时传 `(0)` 强制单块；阈值/分块大小只在 `SenderEngine.StartSend` 调用编码器时使用（`SenderEngine.cs:382-397`）。

**`EnvelopeAssembler` 的组装与校验**（`EnvelopeAssembler.cs`）：

- 以 `ID` 建会话（有序/大小写敏感比较），允许乱序、缺块、多 ID 交错；会话保存 `Total, Kind, Name, PayloadHash, OriginalSize, Chunks[]`，`Chunks` 按 `P-1` 放；空槽不参与拼接（`:15,99-233,358-369`）。
- 新块校验：ID 16 位小写 hex、N 1..128、P 范围、Kind、OriginalSize 0..128 MiB、SM 64 位小写 hex、D 非空且全 base64url 字符（`:235-276`）。
- 已有 ID 的块：Total/Kind/Name/PayloadHash/OriginalSize 任一不一致 → **丢弃整个会话**并抛错；同槽内容不同 → 丢弃会话并抛错；同槽内容相同 → 返回 `DuplicatePart=true`，不改计数（`:125-158`）。若某块本身损坏但携带已有 ID，也会先删掉会话（`:114-123`）。新块才会增加 `Received`。
- 收齐后先把该 ID 从 session map 移除，再 `FinalizeSession`：按 P 拼接全部 D → base64url 解码（总长 `%4==1` 拒绝）→ gzip 解压，逐块写出但累计输出不得超过 `declaredSize` 和 128 MiB → 解压总长必须等于 SZ → 对解压结果算 SHA-256 必须等于 SM（`:278-356`）。任何一步失败抛 `EnvelopeFormatException`，不返回 Package。gzip 的压缩字节不参与比较，**只比较解压后内容**。
- 会话本身**没有超时/上限**；`Reset()` 才清空全部会话。接收端 `ReceiverEngine` 的进度计时器只提示停滞，不删除会话（`ReceiverEngine.cs:68-78,730-790`）。Rust 版应另设总内存/会话上限（见 §7），但不得拒绝 C# 正常可达的有效消息；上限值由 W1 压测后定。

**接收端行为（与协议相关的部分）**：

- `LooksLikeEnvelope` 为真才进入 `HandleEnvelopeText`；解析失败/截断只提示、不落盘、不写回。`_completedSet` 命中直接忽略（并重排自动还原计时器），这是跨会话的重复包去重；`_completedSet` 只保留最近 64 个完成的 ID，`_recent` 只保留最近 10 个传输，都在内存，**不持久化**（`ReceiverEngine.cs:65-66,163-240,626-639`）。重启后同 ID 重放会再次处理（风险；先保真，见 §7）。
- 只有 `TransferKind.Files` 写盘：在 `Received/<ID>/` 安全解压 ZIP；`Image` 在该目录写单文件并用魔数嗅探扩展名（不是盲信 NM）；`Text` 解成 UTF-8 文本仅留内存（宽松 UTF-8），不落盘；随后按设置 `TryAutoRestore` 写回剪贴板（`ReceiverEngine.cs:246-424,457-567`）。
- 含可执行/脚本风险扩展名的文件包默认**只保存不写回**，除非 `AllowExecutablePaste=true`（`ReceiverEngine.cs:428-433,465-469`）。
- 写入回剪贴板：Files → `CF_HDROP`/file URL 列表；Image → 位图 + 落盘文件列表（Windows 资源管理器/聊天窗口分别识别）；Text → UnicodeText（`ReceiverEngine.cs:475-534`）。
- 自动还原后，发送端重发的重复块会再次把信封写到剪贴板：接收端等 2s 安静后，仅在当前仍为信封文本或自己的内容时才再写回一次原生内容（`ReceiverEngine.cs:77-78,569-624`）。

**归档、图片与风险清单（配套语义）**：

- 文件包是 ZIP：顶层重名按 `" (2)"` 递增（不区分大小写）；单路径显示名=基名，多路径显示名=`"N 项"`；递归跳过 reparse point/符号链接目录；条目只写文件名/目录结构/内容，不显式保留权限、时间戳等属性（`ArchiveHelper.cs:83-162,420-483,373-402`；`SenderEngine.cs:350-374` 先按原始总大小与 `MaxAutoPackMegabytes` 比较，超限不打包）。
- 解压上限 512 MiB；逐条拒绝绝对路径、`..`、盘符/ADS `':'`、非法文件名、保留设备名（CON/PRN/AUX/NUL/COM1..9/LPT1..9）、尾随空格/点、段长 >255；最终路径必须位于目标目录内；总分目录大小超限中止。目录条目跳过或创建；同路径已存在可覆盖（`ArchiveHelper.cs:14-40,168-269,338-359,490-571`）。W1 应把该规则做成**跨平台超集**（即使跑在 macOS 也按 Windows 规则禁止），否则同一恶意 ZIP 在 mac 上放宽。
- 图片：Auto 时“存在任何 alpha<255 的像素→PNG，否则 JPEG”；PNG/JPEG 显式选项；JPEG 白底、质量 40..100、最大边 0..16384；尺寸只缩不放，按最长边等比、四舍五入（端点至少 1）；输出名 `截图_yyyyMMdd_HHmmss.<ext>`（本地时间）；`ImageCodec.cs:29-131,166-240,242-264`。C# 用 `System.Drawing`/GDI+，Rust `image` 的缩放/JPEG 编码、alpha 判定、sRGB/ICC 处理不可能逐字节相同；**协议只要求解出的 PNG/JPEG/TIFF 可被对端解码且语义接近**，不要求像素逐值或字节一致。golden 图片向量需用容差或只断言“可解码、宽高/颜色模式正确”。
- Windows 发送端读图优先级：原生 CF_DIB/CF_BITMAP 能取到就用；取不到时回退读注册格式 `"PNG"`（Snipaste 关闭 Bitmap 输出时）；命中富文本/Office 私有格式名（RTF、Embed Source、Object Descriptor、Link Source、Link Source Descriptor、Ole Private Data、XML Spreadsheet）则跳过图片打包（`SenderEngine.cs:22-31,160-200,861-947`）。

### 2.5 W1 golden 向量（必须由 lead/QA 产出；这里只列规格）

- **生成方式**：以 C# Core 为参考实现（可写临时生成器或 `qa/` 下脚本，待 lead 定地点），提交小而稳定的 fixture 到仓库供 `cargo test -p clip-core` 只读使用；大文件/大图在 CI 同 job 由旧实现生成再交叉验证，不把几十 MB base64 塞进 Git（与 `docs/tauri/TEST_PLAN.md:59-83` 一致）。
- **必须覆盖**：F/I/T 三 Kind；中文/Emoji/空格/超长文件名；空名称；空 text payload；单块；阈值精确等于/小于/大于；`headerChars+encodedData.Length == thresholdChars` 的单块边界与 `+1` 强制分块；`maxPayloadChars >= encodedData.Length` 的强制两块；N=2、N=128 与 129 拒绝；P 乱序、跳块、重复、同槽冲突、元数据冲突；base64url 总长 `%4==1` 拒绝；gzip 损坏、SZ 偏小/偏大、SM 篡改、非 gzip 尾随数据；信封超 256 MiB 的边界（用元数据/短路径单测，不真分配）；字段缺/多/顺序错/非法空白；至少 1 张真实透明 PNG、1 张不透明 JPEG、1 组含中文名/多层目录/重名/危险扩展名的 ZIP。
- **判定方式**：从 C# 生成的 fixture 在 Rust 中解析/组装后比对 `Kind/Name/Payload 原字节/SZ/SM`；从 Rust 编出的每条信封回送 C# `TryParse`+`AddPart`，比对解码后 Package；不要断言信封字符串逐字节相等（ID 随机、gzip 头/压缩器不同）。gzip 的 mtime、OS 字节、压缩级别差异属实现细节。
- **待确认（源码已确认但跨实现未验证）**：.NET `GZipStream` 对非空 payload 的具体输出头与 Rust `flate2` 的兼容（我方已按 RFC 1952 读）；`zip` crate 与 .NET `ZipArchive` 的 UTF-8 文件名/目录条目兼容（尤其非 ASCII、重名、无显式目录条目）；`image` 的 TIFF/PNG/JPEG 解码范围与 GDI+ 的差异；.NET `DataContractJsonSerializer` 对 Rust `serde_json` 输出（空白、键顺序、转义、大整数）的容忍度；C# 解码器对非规范 base64url 尾比特的容忍是否要一比一复制（建议 Rust 严格 canonical，异常输入用 golden 标出差集，别为互通而放宽安全）；2GB/? 号长路径在 `zip`/`std::fs` 上的行为。以上由 lead 组织 golden 实测确认，**在测完前不把“互操作已验证”写进验收证据**。

## 3. 平台适配设计

### 3.1 Windows

- **监听与线程**：`clip-platform-windows` 内起一个专用线程，`CreateWindowExW` 建隐藏顶层窗口（`WS_OVERLAPPED` 不显示、`WS_EX_TOOLWINDOW`；不用 `HWND_MESSAGE`，是否可作 listener 未在 W0 验证，不把未验证点写进设计），`AddClipboardFormatListener(hwnd)` 后跑 `GetMessageW` 循环。`WM_CLIPBOARDUPDATE` 到达时只读 `GetClipboardSequenceNumber()` 并把 `Seq` 通过通道发给 app actor；**读取/写入命令也由该线程串行执行**（STA/OpenClipboard 亲和）。释放时 `RemoveClipboardFormatListener`、`PostMessage(WM_QUIT)`、join；关停可重复。不要 subclass Tauri/tao 的 HWND，不要在主线程 `BlockingWait`，也不要把 Win32 消息循环塞进 tokio task。现有 C# 结构可直接映射：`ClipboardWatcher.cs:20-87`、`HiddenMessageWindow.cs`、`ClipboardSequence.cs:4-9`。
- **去抖/重试/自有写入抑制（引擎层保留）**：收到更新后检查 `writing`（写入事务期间收到的一律丢弃）；若 `seq == last_own_seq` 丢弃；若 `seq == pending_seq` 丢弃；否则记为 pending 并通知 sender 可能的外部复制，约 50ms 后由 actor 读。读取时若 `seq` 已变则改追最新值，不处理陈旧快照；读被占用最多重试 3 次（每次约 50ms）。C# 的 `BridgeApplicationContext.cs:650-794` 是行为参考；mac 无消息通知，用 300ms 轮询近似（§3.2）。
- **写入**：`OpenClipboard(hwnd)` 重试 20×50ms；成功后先 `EmptyClipboard`，再对每格式 `GlobalAlloc(GMEM_MOVEABLE)`→填→`SetClipboardData`（成功后所有权归系统，不 `GlobalFree`；失败才释放）；全部放入后 `CloseClipboard`。副本/`copy=true` 语义由“分配独立 HGLOBAL+立即 Close”实现。短暂占用由平台写入口的 20×50ms Open 重试吸收；**单块写失败一次即放弃**并返回错误，多块时由引擎在后续 tick 重试，连续失败 3 次停任务（`SenderEngine.cs:45,649-658,462-474`）；恢复信封文本另有 10×50ms（`ClipboardAccess.cs:86-112`）。Open 失败统一归 `PlatformError{busy:true}`，不 panic、不只 `unwrap`。
- **CF_HDROP 读取**：`IsClipboardFormatAvailable(CF_HDROP)`→`GetClipboardData(CF_HDROP)`→`DragQueryFileW(hDrop, 0xFFFFFFFF,..)` 取数量，逐项先取长度再取宽字符路径；取出后立即关闭剪贴板。Unicode/中文路径走 UTF-16 API，不经过 ANSI `DragQueryFileA`；由宽字符直接构造 `OsString`，不做编码页猜测。数据句柄不释放。CF_HDROP 里的文件夹**不递归拷贝**：平台层只返回原始路径列表；是否 ZIP/递归由 `clip-core ArchiveHelper` 在 CPU worker 里做。剪贴板里的“剪切”意图（`Preferred DropEffect`）**不解释为移动**：只读取路径并打包，从不删除/移动源文件。
- **CF_HDROP 写入**：构造一个 HGLOBAL：`DROPFILES{ pFiles=20, pt={0,0}, fNC=FALSE, fWide=TRUE }` + 每个路径 UTF-16LE + `\0` + 列表末尾额外 `\0`（总双 NUL）。用绝对路径，不在写入前检查/改写路径。**不写** `Preferred DropEffect= DROPEFFECT_MOVE`（或显式写 `DROPEFFECT_COPY`），保证剪切按复制处理。若还原本地时源文件已被移动/删除，资源管理器粘贴会失败；这不影响信封已经发出，也不要偷偷改成别的格式。
- **文字**：读取用 `CF_UNICODETEXT`（缺失时可退 `CF_TEXT` 后按 ACP 转换，但 UTF-16 优先；与 C# 的 `UnicodeText/Text` 双查询一致）；写入 `CF_UNICODETEXT`，分配含结尾 NUL 的 UTF-16LE，并建议同时提供 `CF_TEXT` 兼容旧程序（纯文本信封为 ASCII，转换安全）。几十 MB 文本的 `GlobalAlloc`/拷贝需用 `GlobalLock` 指针直接写，避免额外 `Vec<u16>` 复制。读取 `GetClipboardData` 后立即复制到拥有的 `String`（严格/宽松 UTF-8 由 Kind 语义决定：信封/名称严格，接收文本按宽松），再关剪贴板。
- **图片读取**：格式存在性检查顺序：`CF_DIBV5`、`CF_DIB`、`"PNG"`（也可读 `CF_BITMAP` 转 DIB 作兼容兜底，但首选 DIB 系列）。`GetClipboardData` 的 DIB 句柄在 `GlobalLock` 后按 bitfields/ BI_RGB 解析：`BITMAPINFOHEADER`/`BITMAPV4HEADER`/`BITMAPV5HEADER`，支持 1/4/8/16/24/32 bpp、BI_BITFIELDS、压缩 BI_RGB/BI_BITFIELDS（其他压缩回退 PNG 或不打包并提示）；top-down 负高度、行 4 字节对齐、32bpp 有 alpha 只有 V5 明确时才当透明；DIBv5 `bV5AlphaMask`。需要转换为 `RgbaImage` 供 `image` 编码，同时保留原始字节/格式用于还原本地。PNG 注册格式：`RegisterClipboardFormatW("PNG")`；仅当无原生 DIB 可读时回退解码（`SenderEngine.cs:165-195`）；PNG 流可以是 `IStream` 或 HGLOBAL，W2 用实际 Snipaste 样本确认，两种都尝试。**所有 `GetClipboardData`/`GlobalLock` 在关闭剪贴板前复制**；`GlobalUnlock` 后不 `GlobalFree`（系统所有）。解码/编码在关闭后做。
- **图片写入**：本地还原优先用原始字节（PNG-only 原始内容就写 `"PNG"`；若还要让只认位图的程序可用，补一份 CF_DIB/DIBV5；原始 DIB 就回写 DIB）。接收回写构建 32bpp BI_RGB/BITFIELDS DIB；有透明→`CF_DIBV5`（V5 头 + alpha mask，BITMAPV5HEADER 124 字节）+ 可选 `"PNG"`；无透明→`CF_DIB`（32 或 24bpp 均可，32bpp 时 alpha 字节须全 FF）。为避免 GDI 句柄生命周期/leak，**不写 CF_BITMAP**；如某目标程序（Word/聊天软件）实测只认 CF_BITMAP，再在 W2 增加 DIB→HBITMAP 转换并把句柄交给系统，不占我们的 GDI 表。接受风险：少数老程序只接受 CF_BITMAP；用真实目标软件验收。
- **开机自启**：`tauri-plugin-autostart` 2.7.0（Win 后端写 HKCU Run），`app_name="ClipboardBridge"`、`.arg("--startup")`、不启用 `macos_launcher`；值名 `ClipboardBridge`、命令目标 `"\"exe\" --startup"`（参考 `AutoStartManager.cs:6-63`）。开关的事实来源是 `settings.json.autoStart`；注册表实际状态只作 `autostart_effective` 诊断。**启动时同步**：settings=true→`enable` 重写为当前 exe（修复移动/旧路径）；settings=false 但仍有旧 Run 值→`disable` 清理；失败只记日志、不改 settings，设置窗显示未生效及原因。**设置保存时**：仅 `autoStart` 变更才调插件；`enable/disable` 失败则本次保存整体回滚并返回错误/权威视图（旧 C# 只提示仍保存，`BridgeApplicationContext.cs:600-625`，按新 UX 收紧），此前已成功保存的其他设置不变；若回滚也失败，显式报告 `autostart_effective` 不一致，不声称成功。手动写 Run 值不是 P0 路线，仅当 W3 测得插件缺陷时才回退。
- **单实例**：由 `tauri-plugin-single-instance` 协调 Tauri 新实例：首实例注册监听；正常二次启动把 argv 发给首实例后退出，回调收到 `--startup` 静默忽略，否则 `show+focus` 设置窗；启动竞态由插件处理。**不再抢旧 C# 的 `Local\ClipboardBridge.SingleInstance` 互斥体**（`Program.cs:11,28-45`），因为新旧两套机制不能互相唤醒；同时运行旧版会互不知情（迁移风险见 §7）。W3 验“双击二次→唤起设置”“`--startup` 二次→无窗口”“关闭设置窗后二次→重新显示”。
- **托盘**：`TrayIconBuilder`，`icon_as_template(false)`（Windows 彩色 `.ico`）；`on_tray_icon_event`：Windows **只处理 `DoubleClick`** 打开设置，不处理单个左键 `Click`，避免一次双击触发两次；`show_menu_on_left_click(false)` 使左键也不弹菜单、右键正常弹；Windows 用户习惯双击托盘→设置。菜单项：发送端/接收端（选中态）、粘贴最近接收、重发上一个文件、打开接收目录、设置…、关闭剪贴桥（退出）；`on_menu_event` 分发到 actor。`TrayIcon.set_tooltip` 显示 `发送「名」i/N`；Win tooltip ≤127 字符，文案截断。托盘图标资源随 app 打包。Explorer 重启时 `TaskbarCreated` 由 tao/tray-icon 处理，但 W3 必须做一次 `Explorer.exe` 重启实测。
- **通知**：不用系统 toast，用 Tauri **toast 浮窗**（§4.3）。原因：不依赖安装器/AppUserModelID/通知权限，文案与样式可控，也不受 Focus Assist 折叠。旧 C# 用托盘 `ShowBalloonTip` 的系统气泡，受系统通知设置影响；这里明确替换为自绘浮窗。写失败/忙碌等情况仍发 toast，不阻塞。

### 3.2 macOS

- **平台前提**：min macOS 12.0（PRD M1 目标；Tauri 2 官方最低更低，但本产品不承诺 12 以下；若 lead 要覆盖 11，需逐项验证，不建议）。无 Mac 真机的开发只能保证 `cargo check --target` 与模板生成，**平台行为一律标 beta 直到 W4 Mac 实测**。
- **Pasteboard 访问线程**：NSPasteboard 所有读写必须在主线程。`clip-platform-macos` 的 trait 方法在调用线程（actor/worker）发起请求，把闭包经 `AppHandle::run_on_main_thread` 派发到主线程执行；主线程只做 raw bytes 的 `dataForType`/`setData` 拷贝，结果用通道回传，调用线程等待期间**不得持有主线程命令正在等待的同一把 actor 锁**。**Tauri 同步/异步命令与托盘回调禁止在主线程阻塞等 actor 再等主线程（会死锁）**；命令用 async + oneshot，托盘回调只发消息。解码/编码/gzip/ZIP 全在 worker。mac 没有剪贴板变更通知，actor 用约 **300ms** 的周期 tick 轮询 `changeCount`（不要每 300ms 解码内容）。
- **changeCount 与“自己写的”**：同 Windows：`writing` 时忽略；`count==last_own_seq` 忽略；`count==pending/seen` 忽略；否则是外部变化→engine 的 `notify_external_change()` + 延迟一次读取。每次写入（信封/原生）都调用 `clearContents`（使 changeCount+1）再 `setData`/`writeObjects`；写事务完成后读 `changeCount` 存 `last_own_seq`，receipt 返回该值。NSPasteboard 可能因同一复制产生两次 changeCount（逐项写入），所以轮询只在稳定值上触发，或把同一轮询间隔内的变化合并；**不要把每一个 changeCount 自增都当作外部复制**。清空剪贴板发生在写事务内，绝不由读路径调用。自带写入被我们自己的写事务标志覆盖；若别的程序在同一刻写，最终 last_own_seq 可能不等于实际内容，下一次轮询会看到差异并作为外部内容读取，行为安全（不会覆盖别人）。
- **读文件列表**：用 `NSPasteboard.readObjectsForClasses:[NSURL]` 读取 `public.file-url`（或对每个 `NSPasteboardItem` 取 file-url 再解析成 `NSURL`），只接受 `isFileURL`，忽略 http 链接；取 `NSURL.path` 得到绝对路径，不手写百分号解码，支持多文件、文件夹和 Unicode。对目录不在平台层递归，交给 `ArchiveHelper`。若同时有图片+文件 URL（例如从 Finder 复制文件、Snipaste 等），与 Windows 同优先级 files 优先。剪切的 Finder 意图一律当复制，原始文件不动。
- **写文件列表**：主线程 `DeclareTypes/clearContents` → `writeObjects` 一个 `NSArray<NSURL>`（由绝对路径构造 `fileURLWithPath:`，每个顶层路径一项）；顶层多文件保持原顺序。不在 Pasteboard 里携带 move/cut 标记；接收写回也一样。目录 URL 写入可让 Finder 接受，W4 真机测“复制文件夹→QQ/Finder 粘贴”是否保留为文件夹。
- **文字**：接收端读 `NSPasteboardTypeString`；信封在剪贴板里可能是 macOS 把换行规范成 LF 的文本，解析器已容忍 `\r\n/\n` 全部删除。写信封用 `NSPasteboardTypeString`，不附带文件/图片；本地还原时写原来的 files/image（或 text）。Receiver 收到文本包时 `NSPasteboardTypeString` 写回。
- **图片读写**：读时优先 `public.png`，回退 `public.tiff`（截图工具常写 TIFF）依次 `GetData` 拷成 owned `Vec<u8>`；`image` 解码 PNG/JPEG/TIFF，有透明→PNG、无透明→JPEG（Auto 规则一致）。保留原始类型/字节用于本地还原；本地还原优先原字节（TIFF→same TIFF；PNG→same PNG），否则用编码后的 PNG。写回时 `NSPasteboardItem::setData_forType` 写入 `public.png`（主）和可选 `public.tiff`（若 TIFF 编码失败则只 PNG），接收写回图片还额外 `NSURL` 文件项（对应 C# 的 bitmap+file 双格式，`ReceiverEngine.cs:505-526`）；以 `writeObjects` 提交。`NSPasteboardItem` 的 data 必须在写入调用期间有效，写后即释放；不依赖惰性 data provider。
- **托盘/窗口行为**：`LSUIElement=true`（Info.plist）+ `app.set_activation_policy(Accessory)` 隐藏 Dock 图标；Tauri `TrayIconBuilder` 使用 `icon_as_template(true)`（纯黑 + alpha 的 template PNG，25/50 尺寸或 @2x）。mac 上 `show_menu_on_left_click(true)` 是默认且正确行为：左键点击状态栏图标弹菜单，不要求右键；双击/左键不打开设置，菜单里“设置…”仍是入口。设置窗显示时用常规 app 激活（可聚焦）以编辑；关闭仅 `hide`，不退出（无主窗，`tauri::RunEvent::ExitRequested` 只在显式 quit 时放行，窗口 close 事件设 hide）。第二次启动经 single-instance 回调把设置窗 bring-to-front。Dock 不显示所以不需要 `Reopen`；mac 的 menu bar 默认 app 菜单可保留最小化/隐藏/退出，`quit` 菜单显式执行 actor.shutdown。
- **登录项**：`tauri-plugin-autostart` 的 macOS 实现写 `~/Library/LaunchAgents/<app_name>.plist`（Label=app_name，ProgramArguments 是 app 可执行路径 + 我们配置的 `--startup`，RunAtLoad），并 `launchctl bootstrap gui/$UID`；关闭时 bootout 并删文件。推荐沿用插件，因为本机无 Mac 时它最少自研代码，PRD 也允许“旧方式”。限制：需 app 位于稳定路径（用户拖到 `/Applications` 就固定）；未签名的 ad-hoc 构建在 LaunchAgent 首次加载可能触发隐私提示，W4 实测。若产品坚持 PRD 的“首选 SMAppService”：用 `objc2-service-management` 的 `SMAppService.mainApp` 在 macOS 13+ 调用 `registerAndReturnError`，12.x 回退 LaunchAgent；SMAppService 不在 `/Applications` 下也可用但用户需在“系统设置→登录项”允许，需另写状态读取，列为 D2。
- **通知（UNUserNotificationCenter）**：`tauri-plugin-notification` 2.8.1 的桌面层不提供真实授权流程且走旧通知 API，**不用它**；在 `notify.rs` 里薄封装 `UNUserNotificationCenter`：
  - 启动时先 `notificationSettingsWithCompletionHandler:` 读取 authorizationStatus（不弹窗）；`NotDetermined` 时**不自动弹**，等第一次需要发通知/首次打开设置时用一处 UI 说明后调用 `requestAuthorizationWithOptions:completionHandler:`（alert+sound；不要 badge）。用户拒绝→权限状态变 Denied，不再请求，托盘 tooltip / 设置窗状态提示“通知已关闭”，并给 `open_notification_settings` 深链 `x-apple.systempreferences:com.apple.preference.notifications`（mac 13+ 的设置扩展）。
  - 已授权→`UNMutableNotificationContent`（title“剪贴桥”，body 截断）、`UNTimeIntervalNotificationTrigger`（如 1s）或 `nil`，`UNNotificationRequest` + `addNotificationRequest`。前台/锁屏/焦点模式是否显示由系统决定；若应用在前台不显示 banner，接受并在有设置窗时用设置窗内 toast 补足；不要为了这个加授权外代码。
  - **bundle id（建议 `com.jingzhiz.clipbridge`，最终以产品确认的正式 ID 为准）+ 有效签名是必需的**：本地通知权限按 app 的 bundle id/签名主体授予；`cargo tauri dev` 的未打包二进制行为不可靠，W4 必须用 `.app` 实测。ad-hoc 签名每次构建 CDHash 变，TCC 记录可能失效→用户重新授权；用固定自签证书（Keychain 导入）签名可稳定本地身份，不需要 Apple $99。Windows 无此权限，统一发自定义 toast。
  - 失败（未打包、无权限、请求报错）只记日志并降级：Windows 用 toast 浮窗；mac 上进度用浮窗、结果用 tray tooltip/设置窗口内状态 + `open_notification_settings`，**不要声称已发系统通知**。
- **权限**：不需要 Accessibility、Input Monitoring、Screen Recording、Full Disk Access、管理员权限；因为不注入按键、不模拟 Ctrl+V、不截屏。需要用户目录读写（默认 `~/Library/Application Support/ClipboardBridge`、下载/桌面等用户选的文件、LaunchAgents 写）与通知权限；macOS 12+ 首次访问桌面/文稿/下载可能触发 TCC 提示，代码要捕获失败并显示原因。App Sandbox 不启用（会限制任意路径文件读写/LaunchAgent；本产品内部分发不需要）。
- **macOS 特定风险**：NSPasteboard 在锁屏/无交互 session 不可用；非主线程访问会崩溃或未定义；`public.tiff` 可能是压缩/多页 TIFF（`image` 支持的压缩子集有限），回退 NSBitmapImageRep 转 PNG 属 W4 实验；Finder 里“拷贝文件夹”的 Promise/惰性文件 URL 可能需强制 materialize；不签名时 LaunchAgent/xattr/首次打开提示均需真机走查。

### 3.3 平台差异与协议无关的公共决定

- 两端都用 `ArchiveHelper` 的跨平台安全规则；`ImageEncoding`、阈值、自动还原等策略只在 `clip-core` 判断，平台层不认识设置。
- Windows 保留“富文本/Office 私有格式跳过图片打包”，mac 只对明确的 RTF/HTML/RTFD 等价类做同一策略并在 W4 清单化（这是 mac 行为差异，不影响线上格式）。
- 旧 C# 和新 Tauri 在迁移窗口不要同时运行：两个程序都写 `settings.json` 且都监听剪贴板，会互相回写成信封/原始内容。W5 的验收包含一次“卸载旧 exe / 退出旧实例→装 Tauri”的迁移演练；不强制卸载但文档要求退出旧版。 

### 3.4 Tauri 插件取舍表

| 插件 | 版本 | 结论与原因 |
| --- | --- | --- |
| single-instance | 2.5.5 | **用**。跨平台回调在第二实例启动时执行；`--startup` 时忽略，否则 `show_settings`。Windows 额外 Mutex 仅作旧实现/极早期启动竞态兜底（见 §3.1）。 |
| autostart | 2.7.0 | **用（默认）**。Win HKCU Run + `--startup`；mac LaunchAgent plist（§3.2）。`AutoStart` 存设置，启动/保存时同步实际状态；保存时若启停失败，仅回滚本次保存（含 AutoStart 字段），之前已保存的其他设置不受影响，错误写日志并返回。 |
| opener | 2.7.3 | **用（仅 Rust）**。`open_dir(kind)` 打开接收目录/数据目录/日志目录；传绝对路径并校验，不接受前端任意 URL。 |
| notification | 2.8.1 | **不用**。桌面端不暴露真实权限状态、走旧通知 API；mac 用 §3.2 的 UN 适配，Windows 用自绘 toast。 |
| dialog | 2.9.0 | **P0 不引入**。设置里没有可变目录，`pick_folder` 不注册（§4.4、D3）；将来若加“选择本次发送的文件夹/导出目录”，只在 Rust 侧调用此插件，不落进旧 settings.json。 |
| fs | 2.8.0 | **不用**。前端无文件系统权限；接收/清理/ZIP 全由 Rust `std::fs` 做。 |
| clipboard-manager | 不适用 | **不用**。它只适合前端文本/图片快捷粘贴，既没有文件列表、富文本/PNG 注册格式与 changeCount 通知，又要求数据经过 WebView 序列化；对几十 MB 信封是错误抽象。所有 raw 格式由 `ClipboardPlatform` 直接读写。 |
| shell/http/process/global-shortcut/updater | 不适用 | 不用。无网络、无热键/按键注入、无自动更新；进程内无 sidecar。 |

## 4. 进程模型与 IPC

### 4.1 单进程、四个执行角色

| 角色 | 内容 | 禁止 |
| --- | --- | --- |
| Tauri 主线程/事件循环 | tao/Tauri 窗口、托盘、菜单、命令分发、mac NSPasteboard 实际调用；Windows 下即主 UI 线程 | 不做压缩/哈希/大图解码；不在回调里同步等 actor 长任务 |
| 引擎 actor（一个 OS 线程） | 拥有 `SenderEngine`/`ReceiverEngine`/`AppSettings`/平台句柄；处理消息、50ms 去抖、300ms 分块、1.5s/2s 还原、15s 停滞、5min 隐藏、10min 清理节流；发事件 | 不阻塞于 ZIP/gzip/图片编码；这些送 CPU worker，结果回 actor |
| CPU worker（串行，1 个） | ZIP 打包/安全解压、gzip+base64+SHA、PNG/JPEG/TIFF/DIB 编解码、写盘/清理等重活 | 不碰剪贴板/窗口；不直接改引擎状态；带 job id，剪贴板已变或任务已取消就丢弃过期结果 |
| 剪贴板 I/O 线程（Win） | 隐藏窗口、消息循环、Open/Get/Set/Close、复制字节 | 不做业务决策/网络/重编码；结果回 actor。mac 无此线程（用主线程派发+300ms 轮询） |

actor 用有界/背压的通道收消息：`ClipboardEvent(Seq)`、`ReadResult`、`WriteResult`、`Tick`、`UiCommand{...oneshot reply}`、`HeavyResult{job_id,...}`。所有 `EngineEvent` 由 actor 收到后转成 `AppHandle::emit`；worker 完成才改变状态，不让 UI 直接触发并行写。大任务排队/合并策略：发送中的新复制在 Windows 触发取消（若正在分块），新内容照常入队；接收端的中途任务可并行组包，但**CPU worker 串行**，避免 2 个 128 MiB 解压同时爆炸。UI 线程绝不 `block_on` worker 结果；需要等 actor 的命令用 async command + oneshot。**锁顺序固定为“主线程只发消息不等待；actor 可等待主线程粘贴板调用”；主线程发起的等待一律 async，禁止形成“主线程→actor→主线程”阻塞环**（§3.2）。

### 4.2 窗口清单（全部在 Rust 侧创建/管理）

| 窗口 | label | 配置/生命周期 |
| --- | --- | --- |
| 设置窗（单例） | `settings` | 不随启动显示；托盘/第二次启动时 `show`+`set_focus`（Windows 若已最小化恢复）。**紧凑窗：默认约 840×600，`maxWidth=900`、`maxHeight=640`，具体最小尺寸/侧栏宽度/间距由 UI 设计定**。左侧分类侧边栏、右侧内容区；切分类只换右侧前端组件，不新开窗口、不改变窗口大小。打开时前端 `get_settings` 拉权威 `SettingsView`（含 revision）。关闭按钮拦截→`hide`，不销毁（保留前端状态；`CloseRequested` prevent_close）。只有显式“退出”才真关。 |
| 接收进度浮窗 | `progress` | 启动时建但不显示；`always_on_top`、无边框、无任务栏按钮、`focusable(false)`、可 `transparent`；位置/样式由 UI 规范定（默认桌面右下工作区附近、避开任务栏）；不用系统通知，纯显示 `已收 k/N` / 停滞警告；每块进度由 actor 发小事件驱动；无任务时隐藏。mac 上 `focusable(false)` 由 tao 支持，W4 确认显示时不抢 Finder 键盘焦点，否则切 `orderFrontRegardless`。 |
| 发送端 toast | `toast` | Windows 用；小、置顶、无边框、不抢焦点、不占任务栏、点击穿透（`ignore_cursor_events(true)`）；位置一般屏幕上方或右下（由 UI 定），最多同时 1 条，排队/合并并限频；`duration_ms` 后由 Rust 隐藏。优先 `WS_EX_NOACTIVATE|WS_EX_TOOLWINDOW` + `SW_SHOWNOACTIVATE`，避免任何 `set_focus`。mac 不用此窗承载系统 toast，UN 失败时可有降级窗。 |
| 主窗 | — | **没有**。`tauri.conf.json` 初始 `windows: []`；托盘菜单是入口。`RunEvent::ExitRequested` 非显式 quit 时 `prevent_exit`；`Exit` 才清理线程。 |

`capabilities/default.json` 仅授核心事件/窗口最小权限给三个窗口；不给 fs/http/shell/clipboard 权限。所有窗口 `visible:false` 起步；加载同一 `index.html?win=...`，各自只监听需要的频道。 

### 4.3 事件与 toast

- 事件名/载荷（小 JSON；预算各 <1 KiB，缺块列表最多 128 个整数）：`settings`（打开设置时拉取/变更后用）、`state-changed`（载荷同 `RuntimeView`，任务开始/结束、托盘改模式时同步；也可 `invoke("get_state")` 补拉）、`send-progress`（`{visible, name, index, total}`→托盘 tooltip）、`receive-progress`（`{visible, id, name, received, total, missing, stalled}`；`visible=false` 收起）、`toast`（`{kind, level, text, duration_ms}`）。
- 发送进度/托盘状态由 actor→Rust 侧直接 `tray.set_tooltip`，不需要前端参与；接收进度/结果、toast 才 emit。`ReceiveCompleted` 也给设置窗/日志用；正文、路径列表、payload 永不出现在事件里。
- toast 文案生成在 Rust（与 C# `SenderEngine`/`ReceiverEngine` 同样：已打包/已收到/超过上限/信封损坏等）；UI 只渲染。超过长度截断在 Rust 做；队列规则：同一类快速重复只保留最新（如“已收到”），错误类不丢，最多积压 5 条；全部丢弃旧条以避免无限增长。Windows 的 toast 不入系统通知中心，不依赖 Focus Assist 设置；若用户把窗口藏到托盘之外，托盘 tooltip 仍可显示最近状态。
- mac：进度→浮窗；一般结果→UN 通知（授权后）；失败/拒绝→托盘 tooltip + 设置窗内状态条。`open_notification_settings` 仅 mac 注册；前端按平台显示“通知权限：已授权/已拒绝/未决定”。 

### 4.4 最小 IPC 契约（命令全部 Rust `#[tauri::command]`）

| 命令 | 参数 | 返回/说明 |
| --- | --- | --- |
| `get_settings` | 无 | `SettingsView { revision: u64, settings: Settings, received_dir, data_dir, log_path, platform, autostart_effective, notification_status }`；只读、小对象。`revision` 每次成功保存/托盘改设置递增 |
| `save_settings` | `{ settings: Settings, base_revision: u64 }` | 返回 `SaveOutcome { ok, view: SettingsView, error?: { code, message } }`；所有路径都带**权威的 `view`**。actor 串行处理：先校验/归一化与 `base_revision`（陈旧→conflict，不改任何状态）→若 `autoStart` 变化先应用 autostart（记住旧值）→原子写 `settings.json` →成功才提交 actor 状态、更新托盘/窗口并 emit；**autostart 或写盘任一步失败都回滚本次改动（含已应用的 autostart）、保留旧设置、返回 `ok=false` + 权威 view**。陈旧表单不能覆盖新状态 |
| `get_state` | 无 | `RuntimeView { mode, sending, has_last_job, autostart_effective, notification_status, revision }`；前端 mount/重连/窗口 show 时同步，避免错过事件 |
| `open_dir` | `kind: "received" \| "data" \| "logs"` | **只接受枚举**，Rust 解析固定路径后 opener 打开；返回 `Result<(), String>`；不接受任意路径 |
| `open_notification_settings` | 无 | 仅 macOS 编译；打开系统通知设置；其他平台返回 unsupported |
| `pick_folder`（**预留，不注册**） | `purpose: "send"` | 见下；P0 无入口，不编译进 invoke_handler |

`pick_folder` 为什么不在 P0：PRD 的 v2 设置只有只读接收目录，没有“发送目录”，也不支持选任意接收目录；无 UI 入口的命令就是死代码。若 W3 产品决定增加“选择本次要发送的文件夹/导出位置”，则用 `tauri-plugin-dialog` 的 Rust API 实现该命令，返回 `Option<PathBuf>`（只作用于本次操作，**不写回旧 settings.json**），并另做 UI/权限；不因此引入 fs 权限。D3 给 lead 拍板。 

**设置窗的即改即存协议（实现约束）**：

- 没有“确定/取消”，也没有整表提交事务：每个控件在产生**有效变更**后立即入队保存；侧栏分类切换只是本地导航。表单的唯一事实来源是 Rust 返回的 `SettingsView`（`revision` + normalise 后的值）。输入中的非法数字（空串、越界、未输完的小数）只在本地标红、**不发**给后端；可用值一产生即发。前端只提交完整 `Settings` 对象（未知字段丢弃），不提交局部 delta，避免重放旧快照。
- 前端做**单飞串行**：同一时刻至多一个 `save_settings` 在途；期间的新改动合并为“latest pending”快照，上一请求返回后再发。这样快速连点多个开关不会乱序覆盖，也不会因为一个旧响应把新值回滚。后端仍用 `revision` 防多窗口/托盘并发修改；返回 conflict/其他失败时，以 `view.settings` 重填表单（回滚控件值），并在字段旁显示错误原因（不要只弹一次 toast）；保留键盘焦点但不保留错误值。成功时也用 `view.settings` 回写控件（normalize 夹取后的值必须可见）。
- 托盘/菜单改模式时 actor 也走同一保存路径、递增 revision 并 emit `settings` 事件；设置窗收到后若没有在途/待发改动则应用新视图；有改动则在当前保存完成后按同样规则处理（通常以托盘动作为准，表单控件回滚到最新权威值）。切换类别/隐藏窗口不会丢挂起的保存；显式“退出”时等待在途保存（短超时）后关闭。 

前端只依赖 `@tauri-apps/api` 的 `invoke`/`listen`；不直接写剪贴板、不读文件、不构造信封、不计算进度的 Next 值。控件可即时显示用户输入，但**最终显示以权威视图为准**；保存失败必须回滚并给出可见原因。 

## 5. 设置、数据路径与生命周期

### 5.1 路径与迁移

| 项 | Windows | macOS |
| --- | --- | --- |
| 数据目录 | `%LOCALAPPDATA%\ClipboardBridge`（**不是 `%APPDATA%`/Roaming**；`BridgePaths.cs:14-28`） | `~/Library/Application Support/ClipboardBridge`（由 `HOME` 解析；测试可用 `CLIPBOARD_BRIDGE_DATA` 隔离，不依赖额外流程） |
| 覆盖 | 非空环境变量 `CLIPBOARD_BRIDGE_DATA` 每次调用时读取，优先级最高（`BridgePaths.cs:8-28`） | 同左（跨平台保留变量名，供测试/便携） |
| settings.json | `<data>\settings.json` | 同左相对数据目录 |
| 接收目录 | `<data>\Received` | 同左 |
| 日志 | `<data>\logs\bridge.log` | 同左 |

**首次加载**：Windows 新程序沿用旧版同一路径 `%LOCALAPPDATA%\ClipboardBridge`（设置了 `CLIPBOARD_BRIDGE_DATA` 则用该目录），不复制、不迁移目录；mac 没有旧版，用默认值。加载时缺字段用默认、未知字段忽略且不回写；保存只写当前 18 个字段，顺序无关。**首启若 settings.json 缺失或损坏，回退默认并立即原子写一份规范化文件**（C# 亦如此，`BridgeApplicationContext.cs:79-99`）。损坏时旧值无法恢复，按 C# 原行为处理，不尝试从旧目录或备份猜测。

**精确字段、默认值与归一化**（`AppSettings.cs:8-28,48-111`；`SettingsStore.cs:281-317`）：

```text
mode="receiver"; autoPackFiles=true; autoPackImages=true; imageEncoding="auto"; jpegQuality=90; maxImageDimension=0;
maxAutoPackMegabytes=50; chunkingEnabled=true; chunkThresholdMegabytes=10; chunkPayloadChars=3145728; chunkIntervalMs=300;
textOnlyClipboardWrite=true; restoreNativeAfterSend=true; autoRestoreOnReceive=true; receiveRetentionDays=3; autoStart=false; allowExecutablePaste=false
```

- 全部 JSON 键为**小写 camelCase**，与上列完全一致（`AppSettings.cs` 的 `DataMember(Name=...)`）；Rust serde 用 `#[serde(rename_all="camelCase", default)]` 并对每个字段单独校验，不要因一个字段类型错把整个对象 panic。文件整体非法 JSON/非 UTF-8→默认值；容忍 UTF-8 BOM；单字段缺失→该字段默认（C# DTO 可空逐个覆盖，`SettingsStore.cs:69-192`）。
- `mode∈{sender,receiver}`，否则 `receiver`；`imageEncoding∈{auto,png,jpeg}`，否则 `auto`；`jpegQuality∈[40,100]`；`maxImageDimension∈[0,16384]`；`maxAutoPackMegabytes∈[1,100]`；`chunkThresholdMegabytes∈[1,100]`；`chunkPayloadChars∈[10000, 20971520]`（20 MiB 字符）；`chunkIntervalMs∈[200,5000]`（界面不再暴露，仍读取/保存）；`receiveRetentionDays∈{3,7,30}` 否则 3；布尔项保持布尔（类型错则用默认/字段级回退，W1 用 golden 确认 C# DataContract 对类型错的实际行为，不扩大容忍）。C# 的 `Normalize` 对越界值**夹取**而非回默认（`SettingsStore.cs:298-317`）；Rust 必须照做。
- **旧格式升级**（逐行对应 `SettingsStore.cs:125-170`）：旧 `chunkRepeatRounds` 只作“上一版文件”标记，读取后**丢弃、永不写回**。`currentFormat = 有 chunkThresholdMegabytes`；`modernFile = currentFormat || 有 chunkRepeatRounds`。若 `!modernFile` **且** `chunkingEnabled` 缺失或为 false → 升级为 true（新默认自动分块）。若 `!currentFormat` 且旧 `chunkPayloadChars` 等于 `5*1048576`、`1000000` 或 `300000` → 升为 3,145,728；若 `chunkIntervalMs` 等于 500 或 800 → 升为 300。已有 threshold 字段的现代文件、或用户自定义的其他值，不改。注意顺序：升级在 Normalize 夹取之前，以旧原始值为准。旧 `receiverHotkey`、`restoreClipboardAfterPaste` 读取后忽略；新文件不写它们。 
- **保存**：`serde_json::to_vec`（无 BOM）→ 临时文件 `<path>.tmp`（create_new/独立随机后缀更好）→ `sync_all` → rename 覆盖（Windows 上 `ReplaceFileW`/先删再 rename 的兼容路径；mac rename 原子）。父目录自动创建。任何失败清临时文件并保留旧配置完整。`SettingsStore` 的读永不在缺失/损坏时抛异常；写失败向命令返回错误；不要使用 `tauri-plugin-store`（避免前端可写/不同格式）。
- `CLIPBOARD_BRIDGE_DATA` 在 macOS 测试/CI 也用同名。日志路径由数据目录派生；打开目录用绝对路径。

### 5.2 变化何时生效

- `save_settings`（即改即存，无确定/取消）：`base_revision` 校验→normalise→校验→若 `autoStart` 变化则先同步 autostart（记住旧值，失败即回滚并返回）→原子写盘（失败则把 autostart 改回旧值）→actor 提交新 settings/revision→若模式/Pack 开关变化则取消进行中的发送、清进度通知→刷新托盘/菜单/窗口→emit `state-changed` + `settings`。**任何失败都不留下半生效状态**，返回权威 `SettingsView`；前端用其回填/回滚。若 autostart 反向回滚失败，返回错误并带实际 `autostart_effective`，不声称成功。接收保留期变化后立即 `cleanup_old_received(true)`；其余打包设置下一次复制生效。旧 C# 的 `TryApplySettings`（`BridgeApplicationContext.cs:551-625`）是行为参考，但自动启动失败按新 UX 回滚，不再“保存了但提示”。
- 托盘菜单直接改模式/重发/粘贴/打开目录也走 actor，随后与设置窗同步（若设置窗开着，emit 新 `SettingsView`）；不要有两份可写设置。模式切换取消进行中的发送并收起进度窗。
- **保留期清理**：逻辑放 `clip-core::ReceiverEngine::cleanup_old_received(force)`（由 actor 在启动、接收完成、设置保存时调用）：C# 行为=早于 `now - ReceiveRetentionDays`（按目录 `LastWriteTimeUtc`）且不在“最近 10 个接收”的 `<Received>/<id>` 目录删除；10 分钟内非 force 的调用节流；任何错误只记日志（`ReceiverEngine.cs:792-856`）。注意保护最近 10 个是**本次进程内**内存集合；重启后按时间清理即可。Rust 用 `std::fs::read_dir` 只处理目录，不跟随符号链接，不删 Received 之外/非 36/16 位 ID 的未知目录；mac 上 `LastWriteTimeUtc` 等价用 `modified()` 转 UTC，时区不影响 age。清理失败不阻塞接收。 
- **日志**：保留 `<data>/logs/bridge.log`，约 2MB 轮转为 `bridge.old.log`（只留 1 个旧文件；`Log.cs:9-14,71-100`），UTF-8 无 BOM、`yyyy-MM-dd HH:mm:ss.fff [LEVEL] message`。永不记录剪贴板正文、文本内容、文件内容或大 payload；只记类型、大小、名称（名称可含用户文件名，接受与旧版一致）、ID、块号、错误摘要。Rust 写日志用独立的小日志通道/线程（或极短临界区 append）；写失败吞掉，绝不影响主流程。UI 经 `open_dir("logs")` 打开，不在设置窗里加载整个日志。

## 6. 构建与分发

### 6.1 Windows

- `cargo tauri build` 默认 MSVC + NSIS。`tauri.conf.json` 的 `bundle.targets` 先取 `["nsis"]`（不做 MSI；WiX 更大、企业部署用不上）。NSIS 默认用户级安装到 `%LOCALAPPDATA%`、无需管理员；“开机自启”由我们的设置控制，不设成安装时强制。 
- **portable**：不装 NSIS，可直接发行 `desktop/src-tauri/target/release/clip-desktop.exe`（或复制成 `ClipboardBridge.exe` 单文件）。要求目标机有 WebView2 Runtime：Win11 自带；Win10 多数有、2019 前可能没有；portable 不随身带 Installer，文档标注“Win11 推荐；Win10 缺 WebView2 请装 Evergreen Runtime 或改用安装包”。正式给 Win10 用户推荐 NSIS 包，而不是裸 exe。 
- **WebView2 策略**：`bundle.windows.webviewInstallMode` 用 `offlineInstaller`（随包 Evergreen Standalone Installer，覆盖无网/无 Runtime 的 Win10；安装包约 +130–180 MB 量级，W0 实测），还是 `embedBootstrapper`（安装包小，但装机时需联网下载）由 D4 决定。本产品是内网环境，**推荐 offlineInstaller**；若明确只支持 Win11 且可要求用户预装，可改 `skip` 并接受风险。
- **体积预期（诚实）**：当前 C# 单文件 **226,816 B = 221.5 KiB**（本机 `release/ClipboardBridge.exe` 实测，源码构建 net48 合并单文件）。Tauri 的 Windows Release exe 通常 **约 5–15 MB**（Rust 代码 + Tauri/wry + `image`/`flate2` 等；裁剪未用 features、strip 符号后还可再降），NSIS 安装包再加压缩/WebView2 安装器（online ~1–3 MB，offline 100+ MB 级）。**线上分发尺寸从 0.22MB 到安装包十几 MB/离线一百多 MB 是重写的主要成本，必须提前向用户说明**；W0 出实测数字后更新本节，不用估算充当最终验收。
- 构建命令（待 W0 实际校验）：`cd desktop && npm ci && npm run build`（`tsc --noEmit && vite build`）；`cargo tauri build` 或 `npm run tauri build`；只测 core：`cargo test -p clip-core`；跨平台检查 `cargo check -p clip-core --target x86_64-pc-windows-msvc`。DEBUG：`npm run tauri dev` 只用于开发设置窗/toast，不应交付（通知/打包行为以安装版为准）。
- 版本：`tauri.conf.json` 的 `version`、`Cargo.toml` workspace package version、`package.json` 同源（W0 设 `scripts/version.mjs` 或 Tauri 读取配置避免三处漂移）；先发 `2.0.0-techpreview` 之类，不与旧 `1.0.0.0` 混淆（具体版本号由 lead 定）。签名：NSIS 可无代码签名（SmartScreen 首次提示，内部分发可接受）；如有 Windows 代码签名证书可后加 `certificateThumbprint`/`timestampUrl`，不是 P0 阻塞项。 
- `build.ps1` 保留；新脚本 `desktop/scripts/build-windows.ps1` 或根 `build-tauri.ps1` 只做 Node/Cargo 检查、`npm ci`、test、`cargo tauri build`，不删旧 `artifacts`。CI Windows（可选）：`windows-latest` 跑 clip-core 测试 + NSIS 构建（artifact 上传）；因为签名/体积大，P0 可仅本地构建，PRD 的自动化以 macOS 为主。 

### 6.2 macOS

- 目标：`universal-apple-darwin`（Xcode Command Line Tools 已含两个 Rust target 的链接环境；`rustup target add aarch64-apple-darwin x86_64-apple-darwin`），产物 `.app` + `.dmg`。若 universal 链接/包体遇到问题，退路是分架构两台/两 job：`apple-silicon`（aarch64）优先，`intel`（x86_64）可选；W4 按 CI 时间定。`tauri-action` 支持 `args: --target universal-apple-darwin`。
- GitHub Actions 草案（不存在时由 W4 新增；不把 token 写入仓库）：

```yaml
name: build-macos
on:
  workflow_dispatch:
  push: { tags: ["v*"] }
permissions: { contents: write }
jobs:
  build-macos:
    runs-on: macos-latest
    steps:
      - uses: actions/checkout@v4
      - uses: actions/setup-node@v4
        with: { node-version: 22, cache: npm, cache-dependency-path: desktop/package-lock.json }
      - uses: dtolnay/rust-toolchain@stable
        with: { targets: "aarch64-apple-darwin,x86_64-apple-darwin" }
      - run: npm ci
        working-directory: desktop
      - uses: tauri-apps/tauri-action@v0
        with:
          projectPath: desktop
          args: --target universal-apple-darwin
      - uses: actions/upload-artifact@v4
        with:
          name: clipboardbridge-macos-universal
          path: desktop/src-tauri/target/universal-apple-darwin/release/bundle/dmg/*.dmg
      - name: Draft release (tag only)
        if: github.ref_type == 'tag'
        working-directory: desktop
        env: { GH_TOKEN: "${{ secrets.GITHUB_TOKEN }}" }
        run: >-
          gh release create "$GITHUB_REF_NAME" --draft --prerelease
          --title "ClipboardBridge $GITHUB_REF_NAME"
          src-tauri/target/universal-apple-darwin/release/bundle/dmg/*.dmg
```

> 这是校验前的草案：`workflow_dispatch` 只构建并上传 `.dmg` artifact（`.app` 在 DMG 内），tag push 才用 `gh release create` 建 draft release；`permissions.contents: write` 用于 tag 发布。Tauri 2 的 bundle 路径/名称可能因配置不同，W4 第一次运行按实际上传路径校正；若 action 未出 DMG，回退为 `npm ci && npm run tauri build -- --target universal-apple-darwin` + `hdiutil create -volname ClipboardBridge -srcfolder <app> -ov -format UDZO ClipboardBridge.dmg`，再用 `gh release upload` 附加。`actions/*`、`tauri-action@v0` 和 `dtolnay/rust-toolchain@stable` 是常见主版本引用，正式发布前固定 SHA/tag；Rust 精确版本由仓库 `rust-toolchain.toml` 约束，CI 在 checkout 后以它为准。`macos-latest` 的 OS/Rust 会漂移，真正发布前固定 `runs-on: macos-14` 或 `macos-15` 并记录 `sw_vers`。公开仓库的 macOS runner 免费额度对本项目足够；私有仓库消耗分钟数，W4 留意。

- **签名与 Gatekeeper（不买 $99 开发者账号）**：不签名/adhoc 的 `.app` 从网上下载后带 quarantine，首次双击被 Gatekeeper 拦；用户去 **系统设置→隐私与安全性→仍要打开**（macOS 15+ 路径，旧版本略有差异），输入密码。命令行：`xattr -dr com.apple.quarantine /Applications/ClipboardBridge.app` 可直接解除该文件 quarantine（先确认路径；不是绕过企业 MDM，仅应用户知情操作）。**adhoc signing 可做**：`codesign --force --deep --sign - ClipboardBridge.app`，让 bundle 具备“bundle id + 可校验签名”，是本地通知/TCC 的最低前提；但 adhoc 签名能否让 `UNUserNotificationCenter` 授权在目标 macOS 上正常工作**必须在 W4 真机实测**，不保证。且 adhoc 签名每次构建身份会变（CDHash 变），系统可能把每次更新当新 app 重置通知权限；可在构建机生成自签代码签名证书并导入临时 Keychain，用 `codesign --sign "剪贴桥自签"` 固定身份，再做内部部署（把证书信任说明发给用户更麻烦，非必须）。若失败，按 §3.2 的降级路径走 tray/设置窗状态；若公司有 Apple Developer Program（$99/年），可选做 Developer ID Application 签名 + `xcrun notarytool submit --wait` + `xcrun stapler staple`，用户可直接打开；这是增强不是 P0 阻塞，PRD 也允许无签名内部分发。
- 最低 macOS：**12.0**（Monterey）写进 `tauri.conf.json/bundle.macOS.minimumSystemVersion` 与 Info.plist `LSMinimumSystemVersion`；Tauri 2 本身可更低，但 W4 仅对 12+ 验证。构建机 Xcode CLT/SDK 会随 runner 升级，设置 `MACOSX_DEPLOYMENT_TARGET=12.0` 避免默认取 runner OS 作为 min。`LSUIElement=true` 必须在 Info.plist/tauri 配置中写到 bundle（tray-only 隐藏 Dock 的最终以 W4 实测为准）。
- **CI 上做什么/不能做什么**：能 `cargo test -p clip-core --target ...`（x86_64 on Intel runner、aarch64 on Apple Silicon runner，universal 的交叉测试可用 `--target` 跑本机架构），能编译/打 DMG；**不能**验证真实 NSPasteboard 跨进程、UN 通知授权弹窗、LaunchAgent 登录、Gatekeeper、Finder 粘贴、Dock 隐藏等交互——这些只能 W4 真机人工验收。CI 可加 `cargo tauri build` 的编译冒烟；不把没有 Mac 的“本地模拟”当 mac 通过证据。

## 7. 风险清单

| 风险 | 可能性×影响 | 缓解 |
| --- | --- | --- |
| Win32 剪贴板与 Tauri/tao 事件循环争线程：卡死、丢 `WM_CLIPBOARDUPDATE`、退出 join 挂起 | 中×高 | 独立 I/O 线程 + 隐藏窗口消息循环；主线程只收通道结果；窗口注册/反注册成对；退出用 `WM_QUIT`+超时兜底；W2 做严格 `OpenClipboard` 重试/50ms 去抖与“Explorer 重启/开启 Ditto/QQ/微信占用剪贴板”桌面实测。 |
| Tauri 2 tray 在 Win/mac 的差异：左键双击触发两次、show_menu 覆盖左键、template 图标不黑、Explorer/Tauri 更新后托盘消失 | 中×中 | 显式配置 `show_menu_on_left_click`、`icon_as_template`；双击去重；W3 `Explorer.exe` 重启/DPI 150%/多显示器；mac 左键菜单+模板图 W4；若 tray 库退化，固定可回退的 `tauri` 版本（Cargo.lock）并保留菜单打开设置的路径。 |
| macOS 通知权限/签名：`UNUserNotificationCenter` 在未签名/dev 不弹授权；adhoc 更新后重复授权；用户在专注模式看不到 → 用户以为没收到 | 高×中 | 只在 `.app` 上验证；首次使用前做一处说明再 `requestAuthorization`；未授权/失败降级到 tray tooltip + 设置窗状态，不静默失败；W4 真机验收，CI 只编译；代码按 bundle id 固定。 |
| `System.Drawing` vs `image` 图片编码差异：透明判定、色彩/ICC、缩放核、JPEG 质量曲线不同 → 跨端图片观感差异或解码器不认 | 中×中 | 协议只要求可解码，不要求字节一致；golden 用容差/可解码断言；在 Win 上用旧 C# 作为发送端与 Rust 接收端、及反向真实样图互测；源图解码失败保留原始字节回退；严重不兼容时只对本机回写保留原格式，不阻塞信封。 |
| 超大文本/大文件内存峰值：payload 128MiB + gzip + base64url + 每块字符串 + WebView/剪贴板副本同时存活，32 位程序/低配机 OOM | 高×高 | 全链路 Rust 无 JSON base64；CPU worker 串行限并发 1；按阶段 `drop` 中间 buffer（gzip 后释放 payload、base64 编码后释放 gzip；不要一次性持有全部 `Vec<String>` 块——可先算长度/压到临时文件，再**按需逐块生成**并只在写入时持有一块，语义保持与 C# `EncodeParts` 相同）；接收端解压有界输出（SZ/128MiB），最终才装配 Package；解压/编码前检查剩余内存并给出“过大，未打包/未接收”的可读错误，不 OOM panic；压测 50/100/128MiB 文本与压缩炸弹；风险上限值 W1 定并写测试。 |
| 未完成会话无限累积：恶意/故障发送端发很多 ID 各带大 D，进程内存涨到系统极限；旧 ID 内存去重重启后重放 | 中×高 | 移植时保留协议校验，同时 actor 维护**未完成会话总缓冲上限 + 会话数上限 + 最久未更新淘汰**（如 256MiB/32 会话，具体 W1 压测定）；淘汰仅影响不完整会话，不改变正常完成包；已损坏块仍按原规则删会话；持久化完成 ID 去重（至少记录最近 64 个 ID 到 `data/received-ids.json`，或按 ID 目录存在视为已处理）需 lead 拍板，作为安全增强。 |
| Unicode 文件名、长路径（>260）、mac 路径规范化（NFD/NFC）、ZIP 编码：乱码、找不到文件、解压空洞 | 中×中 | Windows 全程宽字符 API + `\\?\` 长路径前缀支持（std 自动处理需验证），mac 用 `NSURL.path` 不手写解码；ZIP 条目 UTF-8 标志比对；golden 含中文/emoji/重名/空格/长名；保留原名不强制转码；W1/W4 真机验收。对超长路径给出明确提示而非静默截断。 |
| 剪贴板被其他程序占用/拒绝打开：写失败、读失败、用户复制的新内容被我们覆盖 | 高×中 | 读写都有界重试（写 20×50ms、读 3 次、恢复文本 10×50ms）；失败返回 busy 且不改状态/不弹无限重试；自身 writing/last_own_seq/pending 去抖；写入前复检 sequence；不覆盖外部新内容；W2 用 Snipaste/微信/Office 并发复制压测；不要把重试放主线程。 |
| Rust + VS Build Tools 安装成本/失败：需要 UAC、数 GB 安装、Windows SDK 缺组件、GNU 想省事反而更慢 | 中×中 | W0 单独排工具链与 `cargo tauri info` 冒烟；用 MSVC 官方路线；文档记录 `vswhere`/组件验证和占用；确认 214GB 磁盘足够；不排 GNU 进关键路径；CI Windows 可选兜底，但不把构建完全托给 CI 才反馈给开发者。 |
| WebView2 缺失/版本过旧：Win10 用户运行 portable 白屏或安装失败 | 中×中 | Win11/已装 Runtime 由 W0 冒烟；Win10 正式发 NSIS + `offlineInstaller`（推荐）或 `embedBootstrapper`（联网）；README/发布说明写明；安装日志保留；不承诺裸 exe 在所有 Win10 可用。 |
| 迁移期新旧同跑/旧自启残留：两个监听器互相回写成信封，旧 exe 开机自启继续跑；settings 字段新写旧读不认识 | 中×中 | README/发布前要求退出旧版；启动时按 `settings.autoStart` 修复/清理旧 Run 值（§3.1）并写日志，设置窗显示实际生效状态；settings 不新增旧 C# 不认识的字段，保留现有格式兼容；W5 迁移演练与卸载检查；不持久化未知字段。 |
| mac 平台层/浮窗与主线程死锁：accessory app 的 `focusable(false)` 仍激活 Finder 当前 app；NSPasteboard 主线程调用与 actor 等待成环；TIFF/Finder 文件夹粘贴异常 | 中×高 | W4 在真 Mac 上用 `focusable(false)`/`orderFrontRegardless` 实测，必要时进度浮窗改为不显示窗口而用托盘状态；命令一律 async、托盘只发消息、主线程永不阻塞等 actor（§3.2/§4.1）；NSPasteboard/TIFF/URL 逐项真机走查；不在 Win 上模拟 mac 通过；W4 不通过就标 beta、macOS 延后发布（PRD 允许），Windows 先发。 |
| 设置“即改即存”：快速连续编辑/切换侧栏、托盘并发改模式、保存失败或 autostart 失败导致界面与磁盘/实际不一致 | 中×中 | 单窗、单飞串行、latest-wins 合并待发；后端按 revision 串行、`base_revision` 拒绝陈旧表单；写盘先于运行时生效、autostart 可回滚；所有返回都带权威 `SettingsView`，前端失败重填并**就地**显示原因；W3 必测“快速连点 10 次/保存时拔权限或占文件/托盘改模式与设置窗并发/关闭重开”，不提供确定/取消。 |
| 协议互通细节与 golden 不足：gzip/zip/图片在某类文件上不兼容，或 Rust 过于严格拒绝对端合法数据 | 中×高 | W1 以 C# 参考实现生成 golden 为主，先测再写平台层；每条规则有单测/对拍；异常输入记录差集并按安全优先；信封 ≥1MiB 的警告与缺块重发能力保留；不把“源码读过”当互通验收。 |

## 8. 实施顺序与里程碑

> 人日为“一名开发者的纯工作量”估算，不含等待用户/产品/UI 排期与外部审批；可并行项备注在验收里。**Windows 本地可完成 W0–W3 与 W1 的绝大部分；W4 的 mac 平台行为、通知授权、托盘/登录项/打包发行、以及 W5 的 mac 真机验收只能在 Mac/CI 上完成。**

| 阶段 | 工作与产出 | 估算 | 验收标准与平台限制 |
| --- | --- | --- | --- |
| **W0** 脚手架与工具链 | Node 22 LTS（降级方案锁 Vite 6）、rustup+MSVC、Tauri CLI；`desktop/` 空壳：无主窗、托盘占位、TS 构建、Tauri 编译；`cargo tauri info`、debug 运行记录；确定版本/体积初测；旧构建仍可跑 | **1–1.5 人日**（下载另计 0.5–1） | Windows 11：`cargo check`/`cargo tauri build --debug` 通过；`cargo test` 空框架通过；空壳托盘能显示/退出；WebView2 已加载；记录 `npm ci`/首编时间与磁盘占用。Mac 仅能把模板推到 CI 编译（W4）。 |
| **W1** `clip-core` + golden | 迁移 `envelope/assembler/archive/image/settings` 纯逻辑；定义 `ClipboardPlatform`/engine trait 与假实现/假时钟；C# golden 生成与 C#↔Rust 对拍；错误类型与上限；设置加载/升级/原子写测试；清理/归档安全测试；Rust 单测/属性测试 | **3–4 人日**（并行 QA/lead 生成向量可缩短） | `cargo test -p clip-core`（Win 本地）≥ 与旧 Core 55 项等价覆盖并含 §2.5 清单；双向 golden 通过；未完成会话内存上限测试；无 Tauri 依赖；golden 未通过项不得进入 W2 编码。 |
| **W2** Windows 平台层 | Win 隐藏窗+listener+专用线程；序列号/去抖；CF_HDROP 读写（DROPFILES）、DIBv5/DIB/PNG 读取与写回、Unicode 文本；写重试/自有写事务；`ImagePayload` owning 数据；接入 `SenderEngine`（纯逻辑）完成单块/分块/中断/还原；平台层单测+DIB/PNG 样本 | **4–5 人日** | Win 本地：真实桌面手动/脚本验证复制文件/文件夹/中文名、截图（含 Snipaste PNG-only）、Word/Excel 富文本跳过、粘贴回 Explorer/Word/微信；大文件分块逐块写/外部复制中断/连续失败 3 次/1.5s 还原；连续 20 次复制无崩溃/泄漏；Clipboard 占用时能恢复。 |
| **W3** UI/托盘/设置/通知窗 | Tauri 组合根/actor/CPU worker；**设置窗遵循 UI 设计：约 840×600、≤900×640、左侧分类侧栏+右侧内容；即改即存/无确定取消/失败回滚**；进度浮窗、toast 窗（事件/IPC/单例/无焦点）；托盘菜单全部状态与动态 tooltip；迁移旧设置、自动启动同步、单实例、清理/日志 | **4–5 人日**（UI 设计完成的前提下） | Win 本地：设置字段/归一化/加载升级（ChunkRepeatRounds 旧值）与 C# 一致；**每次有效改动即时持久化并生效、无确定/取消；写失败/autostart 失败时控件/运行态回滚并就地显示原因；快速连点 10 次、关闭重开、托盘并发改模式均以权威视图收敛**；紧凑窗尺寸/侧栏切换不跳尺寸（按 UI 走查）；托盘各项菜单有效、Explorer 重启仍正常；进度与 toast 不抢焦点；日志不泄正文；单实例（手动重启/`--startup`）正确；W0 的体积数字回填 §6。 |
| **W4** macOS 平台层 + CI | `clip-platform-macos`：主线程 NSPasteboard 读写（files/PNG/TIFF/文本）、300ms changeCount、原生还写；single-instance/autostart 插件配置、template tray、LSUIElement；UN 通知适配与降级；GitHub Actions macos-latest universal build → `.dmg`/`.app` artifact；Info.plist/minOS/packaging；adhoc/自签说明；如走 SMAppService 另写 D2 选项 | **5–7 人日** + CI 排队/失败重试；**需 Mac 真机/同事配合** | CI：universal .app/.dmg 构建成功并可下载；`cargo test -p clip-core` 在 macOS 通过；`cargo check -p clip-platform-macos --target aarch64-apple-darwin` 通过。真机：两台或一个真 Mac + Intel/ARM 至少各一测（或 universal 真机一项）；复制/粘贴文件、文件夹、中文名、截图（PNG/TIFF）、通知授权与拒绝、登录项重启自启、单实例、隐藏 Dock、Gatekeeper 指引全走查。**没有真机验收的项在报告中标 beta**。 |
| **W5** 联调验收 | Windows + mac 跨端矩阵（Win→Win, Win→Mac, Mac→Win, Mac→Mac；可借助文本通道/文件模拟信封传递）；旧 C# ↔ 新 Tauri 互通；分块缺块/重发；图片/文件/文本/风险包/保留期/长路径；迁移演练；文档（README、用户安装/签名/自启说明）、发布产物、回退路径验证；性能/内存/体积记录 | **3–4 人日** + 修复余量 | 全部 P0 场景过 TC；跨平台 golden/真机矩阵证据；错误提示可用；Win 安装/portable 双验证；mac 真机矩阵通过才可对外称“macOS 可用”，否则按 PRD 标 beta/后置；旧 C# 代码与 build.ps1 仍可独立构建并记录回退步骤。 |

**合计约 20–26 人日**（不含 UI 设计/QA 独立工作量）。关键路径：W0→W1→W2→W3→W4→W5；Q1 可先做“Win 单块文件+文件夹+图片真实往返”，`golden + 假平台` 不必等 mac。若时间被压缩：P0 保 W0–W3+W5-Win，mac 标 beta；不能为了赶 W4 跳过 W1/W2 的失败/内存测试。**W1 的 C# golden 生成器建议由 lead 指定由 QA 或我（技术负责人）在 W1 第一天落盘，先于平台层开发**；否则 W2 的协议行为没有可核对的基线。 

## 9. 需要 lead/用户拍板的技术决策（最多 6 条，各给推荐）

| # | 决策 | 选项与推荐 |
| --- | --- | --- |
| **D1** | 前端最小栈与 Node 版本 | A（推荐）：Vite 8.4.6 + TypeScript 5.9.3 + 原生 DOM，Node 从 20.18.1 升到 22 LTS；依赖仅 `@tauri-apps/api`。B：不升 Node，Vite 6.4.6 + TS 5.9.3 + Vitest 3.2.4（更旧但本机即用）。不选 React/Solid/UI 框架。推荐 A：Node 22 处于 LTS 维护期、与 Vite 8 当前生态匹配，升级成本小；CI 固定 22。 |
| **D2** | macOS 反馈通道与登录项 | 推荐：Windows 自绘 toast、mac 首次需要时请求 UN 通知授权 + 拒绝时降级 tray/设置窗；不启用 `tauri-plugin-notification` 桌面路径。登录项先用 `tauri-plugin-autostart` LaunchAgent（Win HKCU Run）；macOS 13+ 的 SMAppService 列为可选增强，不在 P0 强做。若 UI/PRD 坚持全平台系统通知中心语义，需接受 mac 授权弹窗/未签名 dev 不稳定和额外 W4 1–2 人日；不建议为统一而 Windows 也改用需安装器身份的系统 toast。 |
| **D3** | `pick_folder` 与目录选择 | 推荐：P0 不提供发送目录/自定义接收目录，因此不实现 `pick_folder`、不引入 `tauri-plugin-dialog`；设置窗的接收目录只读、`open_dir` 打开。若要保留命令名，作为后续“仅本次发送目录”的预留 API，不进入旧 settings.json、不成为死命令。需产品确认不存在 PRD 外的“选择发送文件夹”预期。 |
| **D4** | Windows 安装与 WebView2 体积取舍 | 推荐：Win11 为主推 portable/轻量 NSIS；面向 Win10 的正式 NSIS 包用 `offlineInstaller`（接受安装包大 100+MB，内网无网也可装）。若用户明确 Win10 不在支持范围/已有 Runtime 管理，可改 `embedBootstrapper`（联网装）或 `skip`；不可默认 `downloadBootstrapper` 却假设内网可下载。需用户确认 Win10 支持口径与可接受包体（Tauri 预期约 5–15MB exe、安装包数十至百 MB，需 W0 校准）。 |
| **D5** | 协议互通的验收方式与去重安全增强 | 推荐：W1 由 C# 参考实现生成 golden，双向语义对拍（不要求 gzip/zip/图片字节一致；只要求可解码与 payload 等值）；Rust 接收端增加“未完成会话内存/会话数上限+淘汰”和完成 ID 持久化去重（防内存耗尽/重启重放），并以 golden 确认不误拒合法数据。若不接受会改变旧 C# 边界行为的加固，则至少在 P0 保留协议等价并记录残余 DoS 风险；不可省 golden。 |
| **D6** | macOS 发布门槛与签名 | 推荐：Windows 先发；macOS 走 public repo 的 GitHub Actions macos-latest universal build + draft release，不买 $99 开发者账号，发布内测用 adhoc/不签名 + 安装说明（仍要用户“仍要打开”或 `xattr` 解除 quarantine）。mac 真机 W4/W5 通过再标“可用”，否则 beta；预算允许时再买 Developer ID/notarization 补齐 Gatekeeper 体验。需用户确认接受无签名首次安装提示与最低 macOS 12.0。 |
