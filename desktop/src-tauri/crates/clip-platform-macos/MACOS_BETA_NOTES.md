# clip-platform-macos — beta 验证说明与风险清单

> **状态：beta。** 本 crate 在 Windows 开发机上完成，没有在 Mac 真机/模拟器上运行过任何一行。
> 已做的只是**编译层面**的验证与**平台无关纯逻辑**的单测；所有 `NSPasteboard` / `UNUserNotificationCenter`
> 的运行时行为都**未实测**，需 W4 在真 Mac 上按本清单验收后才能宣称 macOS 支持。

## 已做 / 未做

以下检查均已在**真实 workspace**（`clipboard-tool/desktop/src-tauri`）对最终落盘代码通过（`clip-platform-macos` 自身 0 warning；输出里仅 `clip-core` 的 3 个 dead_code warning）；此前还在隔离 scratch workspace（精确拷贝的 `clip-core` `model.rs`）复验过同一份源码。

| 项目 | 状态 |
| --- | --- |
| Windows host `cargo check -p clip-platform-macos`（空壳：只编译 `image_io/plan/raw/text`） | ✅ 通过（exit 0） |
| Windows host `cargo test -p clip-platform-macos`（24 个纯逻辑单测） | ✅ 24 passed / 0 failed（另 1 个 ignore 的文档示例） |
| `cargo check -p clip-platform-macos --target aarch64-apple-darwin`（含 `clipboard.rs` + `notify.rs` 全部 objc2 代码） | ✅ 通过（exit 0；仅类型检查，不链接、不运行） |
| `cargo clippy`（host + aarch64-apple-darwin，均带 `-p clip-platform-macos`） | ✅ 两端 exit 0、本 crate 0 warning |
| x86_64-apple-darwin cross `cargo check`（scratch 中对同一份源码） | ✅ 通过（exit 0，仅类型检查） |
| Mac 真机运行（NSPasteboard 读写、通知、Tauri 主线程调度） | ❌ **未做**（无 Mac 环境） |
| x86_64-apple-darwin / universal 构建 | ❌ 未验证（代码无架构相关分支，预期一致） |
| WKWebView / Tauri 集成后整机验收 | ❌ 未做（属 app-dev / W4） |

## 依赖与条件编译

- `objc2 0.6.5` / `objc2-foundation 0.3.2` / `objc2-app-kit 0.3.2` / `objc2-user-notifications 0.3.2` / `block2 0.6.2`，
  全部放在 `[target.'cfg(target_os = "macos")'.dependencies]`；顶层依赖只有 `clip-core`（path）与
  `image 0.25`（`png/jpeg/tiff`）。Windows 编译产物不含任何 objc2 代码。
- Windows 上本 crate 是空壳（没有 `MacClipboard`、`notify` 类型）；app 侧按 target 条件依赖/条件调用。

## 未实测项 / 风险（按影响排序）

1. **Tauri 主线程调度（高）**：`MacClipboard::new(dispatch)` 约定 `dispatch` 把闭包异步排队到主线程。
   app 用 `AppHandle::run_on_main_thread(job)`。若事件循环未启动/已退出，闭包被丢弃 → 等待方立刻收到
   `PlatformError`（不会挂死）。**从主线程调用 trait 方法会返回可读的 `PlatformError`**（检测
   `MainThreadMarker::new()`；这是防死锁的硬约束，不是 bug）。W4 要验证：托盘/快捷键/命令路径是否都
   只向 actor 发消息、没有在主线程同步调用 `read/write/change_count`。
2. **`NSPasteboard` 线程限制（高）**：objc2-app-kit 0.3.2 的 `NSPasteboard` 未标 `MainThreadOnly`，但
   AppKit 文档要求在主线程访问；本 crate 一律 dispatch 到主线程，并在闭包里 `require_main_thread()`
   做防御检查（dispatch 实现错误会得到可读错误，而不是 UB 行为）。真机需确认无 AppKit 警告/崩溃。
3. **Files 读取（中）**：对 `pasteboardItems` 逐项 `stringForType:NSPasteboardTypeFileURL`，回退
   `dataForType:` UTF-8 → `NSURL::URLWithString:` → `isFileURL` → `NSURL.path`；顶层 `stringForType:`
   兜底。风险：部分 App（如 Finder 复制多文件、从沙盒 App 拖放）的 file-url 表示可能是 `NSData`
   或 URL 带 NUL 结尾（已 `trim_matches('\0')`）；URL 解析失败/非 file URL 会被跳过并回退到图片/文本。
   未验证：Finder 复制多选文件/文件夹/Unicode 文件名/带 `%20` 的路径、图片文件在 Finder 里复制时的
   **files 优先**行为（应返回 `FileList` 而非 `Image`）。
4. **Image 读取（中）**：`public.png` → 回退 `public.tiff`，`NSData` 拷贝后调用线程解码（`image` crate
   的 TIFF 解码器对某些压缩变体如 JPEG-in-TIFF / 旧式 PackBits 可能不支持）。**TIFF 解码失败会返回
   可读错误**（不会回退到文本；按设计“图片类代表存在但解不开”应报错而非静默丢图）。空字节按“类型
   不存在”处理并回退。未验证：预览/截图工具写 TIFF 的实际格式、大图（4K 截图）解码耗时与主线程占用。
   `has_alpha` 以实际像素 alpha 为准（全不透明则 false），与原图颜色类型带 alpha 的差别需产品确认。
5. **Image 写入（中）**：`clearContents` 后一个 `NSPasteboardItem` 写 `public.png`（必写）+ 可选
   `public.tiff` + 可选信封文本；`add_file` 为另一个 `NSURL` item。PNG 复用 `payload.original` 的条件
   是 `original.format == Png` 且字节以 PNG 魔数开头；否则由 RGBA 像素编码。TIFF 优先复用原始 TIFF，
   否则尝试从像素编码，失败则省略（不致命）。未验证：目标 App（微信/钉钉/飞书/浏览器/备忘录）
   从 pasteboard 读回图片、`add_file` 的 NSURL 是否被识别为文件附件、`wrote_native` 语义与 Windows
   平台层是否完全一致（已对齐 win-dev 的 `worker.rs` 判定）。
6. **`changeCount` 读取（低）**：本 crate 也 dispatch 到主线程读（保守）。`read` 前后 changeCount 不一致
   时重试 3 次，仍不稳定返回 `PlatformError::busy = true`。未验证：系统自带截图/复制时的高频写入下
   重试是否足够；`sequence` 在写入后读到的值是否与 app actor 预期一致。
7. **富文本预扫描（低）**：`rich_text = 有内容 && types 中含 public.rtf / public.rtfd / public.html`。
   这是 TECH_PLAN §3.3 的 macOS 近似（Windows 侧是 Office 私有格式清单），真实应用清单需 W4 走查。
8. **通知（中，整块 beta）**：`notify.rs` 为 `UNUserNotificationCenter` 薄封装（`authorization_status`
   不弹窗 / `request_authorization` 仅 Alert+Sound / `send_notification` 标题“剪贴桥”、正文 240 字符
   截断、1s 触发、默认音 / `open_notification_settings` 用 `/usr/bin/open` 打开
   `x-apple.systempreferences:com.apple.preference.notifications`）。未验证：`cargo tauri dev` 的未打包
   二进制可能没有稳定 bundle id / 签名，通知授权可能失败或行为不一致——**必须在签名后的 `.app` 上
   验收**；深链在 macOS 12 上可能只打开系统设置首页；UN 回调在系统队列（非主线程）执行；通知前台是否
   展示受系统设置影响。`send_notification` 的 `Ok(())` 只表示 `addNotificationRequest` 未报错，不保证
   已展示。app 侧必须自行降级（toast/tray tooltip/设置窗）并在通知失败时如实提示。
9. **`NSURL::URLWithString:` 对含未转义空格/中文的 file-url 字符串**：`public.file-url` 按规范是已编码
   的 URL 字符串；若个别 App 写入未转义字符，`URLWithString:` 可能返回 nil → 该项被跳过。此为保守策略，
   未在真机验证。
10. **路径 UTF-8 假设**：写入 Files / `add_file` 时要求路径是有效 UTF-8（否则返回可读 `PlatformError`，
    且发生在 `clearContents` 之前，不会清空剪贴板）。macOS 路径通常是 UTF-8，非 UTF-8 文件名极罕见。
11. **内存/生命周期**：`NSData::with_bytes` 拷贝；`Retained<ProtocolObject<dyn NSPasteboardWriting>>`
    在 `writeObjects:` 调用期间保持存活；闭包显式 `autoreleasepool`。未测大图（如 >100MB 像素缓冲）时的
    内存峰值（read 时 `image` 解码与 `original` 字节各存一份是设计使然）。
12. **其他**：未实现开机自启（交给 `tauri-plugin-autostart`）、Accessibility（本 crate 不需要）、剪贴板
    轮询线程（app actor 负责）；未做 `shutdown`（drop `Arc<MacClipboard>` 即释放）。

## W4 真机验收清单（建议）

- [ ] 应用启动 → 300ms actor 轮询 `change_count()`，主线程无卡顿、无 “NSPasteboard accessed off main thread” 日志。
- [ ] 文本读写往返（含中文、emoji、多行、超长、空字符串）；`change_count` 写入后递增。
- [ ] Finder 复制 1 个/多个文件、文件夹、Unicode 文件名 → `FileList`（绝对路径、顺序、数量正确）；非文件 URL（http）被忽略。
- [ ] 预览复制图片 → `Image`（PNG 优先；SVG/HEIC 等 PNG 不存在时走 TIFF）；`original` 字节与类型保留；带透明/不带透明 PNG 的 `has_alpha` 正确；损坏 TIFF 报可读错误。
- [ ] 写入纯文本 / 文件列表 / 图片 / 图片+add_file+信封文本 / 信封文本覆盖 native 文本；各目标 App（备忘录、微信、Finder、浏览器）粘贴结果正确。
- [ ] 主线程直接调用 trait 方法得到可读错误而不是死锁；事件循环退出后等待方收到错误而不是挂死。
- [ ] 通知：首次不自动弹窗；请求授权；已授权收到“剪贴桥”通知（标题/正文截断/1s 延迟）；拒绝后不再请求，并显示“通知已关闭”+深链可打开设置页。
- [ ] `.app` 签名后的 bundle（Dock 名称/图标）与通知权限归属正确。
