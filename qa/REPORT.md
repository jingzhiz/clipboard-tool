# ClipboardBridge（剪贴桥）验收报告（v2：阈值分块 / 单遍发送 / 接收自动写回剪贴板 / 无热键）

- 验收对象：`artifacts\ClipboardBridge.exe`（单文件，约 222 KB，net48）。
- 验收环境：Windows 10/11 x64，交互式桌面，.NET SDK 8.0.428（仅构建）。
- 验收方式：全量 `build.ps1`（Core + Native + QA 模拟测试 + standalone 产物）+ 真实桌面脚本 `qa\e2e-real.ps1` + `qa\smoke-standalone.ps1`。全部结论基于本次实测输出。

## 1. 结论

**通过（PASS）**。

| 验证项 | 结果 |
| --- | --- |
| Core 单元测试 | **55 / 55 PASS** |
| Native 测试 | **3 PASS / 4 SKIP**（跳过项需要真实交互桌面，非交互构建会话中自动跳过） |
| QA 模拟测试（假剪贴板） | **51 / 51 PASS**（发送端 20、接收端 13、Snipaste 6、ApplicationContext 11、SettingsForm 1），用时约 64–76 s |
| `build.ps1` 全量构建（restore → build → 三轮测试 → standalone → artifacts/release） | **成功，ALL DONE**，产物 222 KB |
| standalone 冒烟（`qa\smoke-standalone.ps1`：隔离目录、`--startup`、第二实例、设置未被改写） | **20 / 20 PASS** |
| 真实桌面端到端（`qa\e2e-real.ps1`，真实剪贴板 + 自动写回，不注入按键） | **41 / 41 PASS** |

## 2. 本版行为变更（与旧版报告的差异）

1. **不再注册全局热键、不再模拟按键**：接收端完成拼装后直接把原生内容写回剪贴板（文件 → FileDrop，图片 → Bitmap + 落盘图片文件，文本 → UnicodeText），由用户自己按 `Ctrl+V`。`HotkeyGesture/HotkeyManager/InputSimulator` 等已从 Native/App 移除。
2. **分块改为“超过阈值才分块”**：发送端信封超过 `ChunkThresholdMegabytes`（默认 10 MB，可调 1–100）才按 `ChunkPayloadChars`（默认 3 MB，可调 1–20）切块；未超过阈值一次整份写入。超过阈值但每块大小足以容纳整份载荷时，至少拆成两块。
3. **单遍发送，不再循环重发**：删除轮数设置与“暂停后继续”逻辑。分块期间检测到新的复制操作（剪贴板序列号变化）→ 立即中断并弹出警告气泡（显示已发块数），保留为“上次发送”，不覆盖用户新内容；托盘 `重发上一个文件` 可手动再发一遍。写入连续失败 3 次也停止并提示。
4. **发送后还原本地剪贴板**：`TextOnlyClipboardWrite=true` 且 `RestoreNativeAfterSend=true`（默认）时，信封写完约 1.5 秒后，若剪贴板仍是自己的写入，把原始文件/截图写回剪贴板。
5. **接收端**：新增接收进度浮窗 `ReceiveProgressPopup`；`AutoRestoreOnReceive` 默认开启；`ReceiveRetentionDays`（3 / 7 / 30 天，默认 3）控制接收目录清理。
6. **设置面板**：单列卡片按模式显示（接收端：接收端 + 通用；发送端：发送端 + 分块发送 + 通用），说明文字自动换行不截断；不再有热键、块间隔毫秒、重发轮数控件。窗口启用 `WS_EX_COMPOSITED` 整窗离屏合成，切换模式/卡片显隐/窗口改高度时用 `WM_SETREDRAW` 挂起重绘并在一次布局完成后同步重绘，消除布局过程中子控件重绘露底的“空洞”感。

## 3. 设置字段（当前）

| 字段 | 默认 | 范围 / 说明 |
| --- | --- | --- |
| `mode` | `receiver` | `sender` / `receiver` |
| `autoPackFiles` / `autoPackImages` | `true` | 纯文本始终不打包 |
| `imageEncoding` / `jpegQuality` / `maxImageDimension` | `auto` / 90 / 0 | 40–100 / 0–16384 |
| `maxAutoPackMegabytes` | 50 | 1–100 |
| `chunkingEnabled` | `true` | 旧文件自动升级 |
| `chunkThresholdMegabytes` | 10 | 1–100；超过才分块 |
| `chunkPayloadChars` | 3 MB | 10000..20 MB；旧默认自动迁移为 3 MB |
| `chunkIntervalMs` | 300 | 200–5000；界面不可见；旧默认 500/800 迁移为 300 |
| `textOnlyClipboardWrite` | `true` | 只写 UnicodeText 信封 |
| `restoreNativeAfterSend` | `true` | 纯文本模式写完后约 1.5 s 还原本地内容 |
| `autoRestoreOnReceive` | `true` | 收完自动写回剪贴板 |
| `receiveRetentionDays` | 3 | 3 / 7 / 30 |
| `autoStart` | `false` | HKCU Run |
| `allowExecutablePaste` | `false` | 含可执行文件包默认只落盘、不写回剪贴板 |

已移除：`receiverHotkey`、`restoreClipboardAfterPaste`、`chunkRepeatRounds`（仅作为旧格式升级标记读取，不再写出）。

## 4. QA 模拟测试清单（51 项，全部 PASS）

- 发送端（20）：`FilesRoundTripAndNativePreserved`、`SingleFolderNameAndEmptyDirectory`、`OpaqueImageAutoJpegRoundTrip`、`TransparentImageAutoPngAndExplicitEncodings`、`DisabledTypesAndPlainTextAreNeverRewritten`、`RichContentSkipsImageWithBalloon`、`SizeLimitsSkipWithBalloon`、`ChunkedSendWritesAllPartsOnceInOrder`、`ChunkThresholdDecidesWhetherToSplit`、`ChunkedSendAbortsOnExternalCopyThenResumes`、`ChunkedSendCancelStopsImmediately`、`ChunkWriteFailureStopsAndReports`、`QueueRunsJobsBackToBack`、`TextOnlyWriteOmitsFileDrop`、`TextOnlyRestoresNativeAfterSend`、`ResendLastReplaysCarousel`、`ReceiverModeIgnoresClipboardCompletely`、`EdgeCasesAndReadPhaseExceptions`、`WriteFailureIsReportedNotThrown`、`ReadPhaseThenSequenceChangedAbortsWrite`
- 接收端（13）：`FilesMultiChunkOutOfOrderDuplicateMissing`、`SinglePartEnvelopeCompletesImmediately`、`ImageNamesAreSanitizedAndPasteRestores`、`TextEnvelopeUtf8AndInvalidUtf8`、`ExecutablePackagesAreNotAutoRestoredByDefault`、`RiskyNamesWithTrailingDotOrSpace`、`PasteWithoutReceiptAndLatestSelection`、`SenderModeIgnoresPasteLatest`、`CorruptAndNonEnvelopeTextIsHandledSafely`、`ReceiveProgressPopupAndStallWarning`、`AutoRestoreOnReceiveWritesNativeContent`、`AutoRestoreRespectsExecutableGuardAndSetting`、`CleanupRemovesOnlyExpiredUnusedDirectories`
- Snipaste（6）：`ImageFormatsAreNotTreatedAsRichContent`、`SenderWriteKeepsBitmap`、`PngOnlyClipboardIsPackedForBothCarriers`、`PngOnlyRespectsRichSkipToggleAndCorruption`、`PngOnlyEnvelopeRestoresImageAndPastesBitmap`、`NoGlobalHotkeyOrInputInjectionInApp`
- ApplicationContext（11）：`SettingsFileGeneratedAndConstructRepeatable`、`SenderAutoPacksAndIgnoresOwnWrites`、`SenderAbortsWhenSequenceChangesDuringPacking`、`ChunkedSendInterruptedByExternalCopy`、`SenderReadRetriesOnExternalException`、`ReceiverHandlesEnvelopeAndIgnoresOwnWrites`、`ReceiverAutoRestoresClipboardOnCompletion`、`ReceiverReadRetriesOnExternalException`、`ModeSwitchSavesAndUpdatesTray`、`ApplyingSettingsPersistsInSenderMode`、`PacksPngOnlySnipasteClipboard`
- SettingsForm（1）：`CardsFollowSelectedMode`（接收端只可见接收端+通用卡；运行中切到发送端只可见发送端+分块发送+通用卡；切回恢复；构造期间隐藏不得失效）

> 与 `tests\ClipboardBridge.QA\Program.cs` 注册的 51 项一致。

## 5. Core / Native 测试

- Core 55 项：信封往返/乱序/重复/篡改、zip 安全、图片编码、设置存储/升级/规范化，以及 `Envelope.ThresholdOverloadChunksOnlyAboveThreshold`（等于阈值单块；超过阈值且每块足够时仍至少 2 块；块拼回等于单块；阈值 ≤0 退化旧语义；分块每段 D 不超过 maxPayloadChars）。
- Native 7 项：ClipboardWatcher / ClipboardSequence / AutoStartManager / SingleInstance 等；其中需要真实剪贴板或消息循环的 4 项在无交互桌面的构建会话中被跳过。

## 6. 真实桌面端到端（`qa\e2e-real.ps1`，41 / 41 PASS）

脚本用真实单文件 exe 与真实系统剪贴板（开始前快照并在结束时恢复），通过 `ClipboardBridge.QA.exe --helper` 模拟用户复制与通道写入信封。发送端以兼容模式（`textOnlyClipboardWrite=false`）验证原格式保留，关闭发送后还原。

- **发送端（17 项）**：真实 App 启动并写启动日志；复制文件后剪贴板出现单块 Files 信封（`P=1,N=1,T=F`）且原 FileDrop 路径保留；复制 Bitmap 出现 `T=I` 信封且保留 72×52 位图；模拟 Snipaste 仅 PNG 输出时仍被打包为信封且保留 Bitmap。
- **接收端（24 项）**：
  - 含 `.exe` 的包：真实落盘、日志记录“含可执行文件，未自动还原到剪贴板”，剪贴板保持信封文本、不出现 FileDrop。
  - 文本信封：日志“已接收 文本”与“已自动还原到剪贴板（文本…”，剪贴板变为原生 UnicodeText，中文/emoji 一致，无图片/文件格式。
  - 图片信封：落盘到 `Received\<Id>\图片 来源.png`，自动写回后剪贴板含 72×52 Bitmap、无信封文本，并附带落盘图片的 FileDrop。
  - 多块文件信封（2 块逐块写入）：全部到齐后日志“已接收 文件包「2 项」”与“已自动还原到剪贴板（文件包…”，还原出嵌套/Unicode 文件且随机二进制 SHA-256 一致、文本一致；剪贴板 FileDrop 为还原后的顶层文件/文件夹，不是信封文本。
  - 关闭 `autoRestoreOnReceive` 重启后：文本信封只保存，剪贴板仍保留信封文本未被改写。
  - 全程无 `[ERROR]` 日志，结束时恢复原始剪贴板。

## 7. standalone 冒烟（`qa\smoke-standalone.ps1`，20 / 20 PASS）

隔离数据目录预置发送端模式与自定义分块设置（阈值 12 MB、每块 2 MB）后启动 `artifacts\ClipboardBridge.exe --startup`：首个实例存活、无可见主窗口/顶层窗口、生成日志与 `Received` 目录、未注册热键；`settings.json` 保持模式与自定义 `chunkThresholdMegabytes`、`chunkPayloadChars`、`autoRestoreOnReceive` 不被改写，且不再写出已废弃的 `receiverHotkey` 与 `chunkRepeatRounds`；第二实例静默退出且首个实例继续存活。

## 8. 缺陷与修复（本轮）

- **分块超阈值仍单块**：当信封超过阈值但 `maxPayloadChars` 足以容纳整份载荷时，早期实现会单块输出。已在 `EnvelopeCodec.EncodeCore` 中修复为压到约一半、保证至少 2 块，并由 Core 与 QA 测试锁定。
- **E2E 与冒烟脚本过期**：`qa\e2e-real.ps1` 仍依赖已删除的全局热键与按键注入；`qa\smoke-standalone.ps1` 仍断言已移除的 `receiverHotkey`。两者已按新行为重写并实测通过（脚本需带 UTF-8 BOM，供 Windows PowerShell 5.1 正确解析中文）。
- **设置面板模式卡片不切换**：`ShowCard` 曾用 `card.Visible == visible` 做短路判断，而 `Control.Visible` 的 getter 在窗体尚未显示时恒为 false，导致隐藏操作在构造期间被跳过、两模式都显示全部 4 张卡。已改为只判空后直接赋值，并新增 `SettingsForm.CardsFollowSelectedMode` 锁定。
- **设置面板布局时出现“空洞”看到下方窗口**：切模式/改尺寸时卡片显隐、表格重排与两次 `ClientSize` 修改各自触发同步重绘，子控件逐块绘制时中间态短暂露出桌面/下方程序。已使用 `WS_EX_COMPOSITED` + `WM_SETREDRAW` 挂起重绘，并在一次布局完成后再统一失效重绘。`docs\screenshots\settings*.png` 已按修复后的界面重新生成。

## 9. 残余风险与说明

- `.NET Framework 4.8`、net48 目标；最终产物不依赖 .NET 8 运行时。
- 跨网文本通道对单条文本长度有限制；分块单遍发送后若通道丢块，需托盘 `重发上一个文件` 手动补发。
- 发送端分块期间写入的每块都会占用剪贴板；外部复制会立即中断发送并提示，原任务需手动重发。
- 信封为明文（Base64/gzip 仅压缩编码），不用于绕过任何审计或管控。
- 真实桌面测试期间剪贴板可能被小米跨屏协作（MiPcContinuity）等程序短暂占用；helper 写入带自动重试；本次 E2E 全部通过。

## 10. 运行方式

```powershell
# 全量构建 + Core/Native/QA + standalone（工作区无 .tools\dotnet 时用系统 dotnet 8）
powershell -ExecutionPolicy Bypass -File .\build.ps1 -Configuration Release

# 真实桌面端到端（独占剪贴板，结束后恢复）
powershell -ExecutionPolicy Bypass -File .\qa\e2e-real.ps1

# standalone 冒烟（不触碰真实剪贴板）
powershell -ExecutionPolicy Bypass -File .\qa\smoke-standalone.ps1
```
