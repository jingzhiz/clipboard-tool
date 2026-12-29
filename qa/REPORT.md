# ClipboardBridge（剪贴桥）QA / 独立验收报告

- 验收角色：独立 QA（qa），不采信开发者口头报告，全部结论基于本人重跑与代码审查。
- 验收时间：2026-12-30（北京时间）00:00 起（约 32 分钟）。
- 验收环境：Windows 10/11 x64，本地 SDK `.tools\dotnet\dotnet.exe`，net48。
  - 00:14 之前会话处于锁屏（前台 LockApp），只做逻辑级验收（假剪贴板/假输入/可注入构造）。
  - 00:14 之后会话解锁，另行完成真实剪贴板、真实全局热键、真实 SendInput 注入的真实端到端验收（见 §6）。
- 验收对象：`artifacts\ClipboardBridge.exe`（单文件，最终 216 KB，含本报告 §5 的修复与 lead/ui-dev 的最终改动）。
- 工作区 `D:\DeepSeek Harness\clipboard-tools`；**未执行任何 git 操作**。

## 1. 结论

**通过（PASS）**。锁屏逻辑级与解锁真实环境两阶段均完成；发现并修复 3 个真实缺陷（见 §5），无已知阻断性问题、无未处理的真实环境失败项。

| 验证项 | 结果 |
| --- | --- |
| Core 现有测试 | **53 / 53 PASS** |
| Native 现有测试 | **16 / 16 PASS，0 SKIP**（解锁后真实剪贴板 3 项转 PASS） |
| 新增 QA 永久测试（`tests\ClipboardBridge.QA`） | **47 / 47 PASS**（发送端 15、接收端 15、Snipaste 7、ApplicationContext 10） |
| `build.ps1` 全量构建（含 Core/Native/QA 测试 + 单文件 standalone） | **成功，0 error / 0 warning，artifact 216 KB** |
| standalone 冒烟（隔离目录、`--startup`、第二实例） | **16 / 16 PASS** |
| 真实端到端（`qa\e2e-real.ps1`，真实剪贴板 + 真实热键 + 真实注入，最终 artifact） | **47 / 47 PASS** |

## 2. 测试方法

- 隔离数据目录：测试入口在首次使用 `BridgePaths` 之前设置 `CLIPBOARD_BRIDGE_DATA=.tmp\qa-*`，结束清理。
- 逻辑级：`FakeClipboardPlatform`（写入时快照、`copy=true` 语义、独立 Bitmap 副本、每次写/外部复制递增序列号、可注入占用故障与“读取期间外部复制”钩子）+ `FakeInputPlatform`（修饰键/前台 hwnd/SendCtrlV 返回值与计数）；`Application.DoEvents()` 泵 WinForms Timer。
- 真实级：
  - 被测 App：真实 `artifacts\ClipboardBridge.exe`，真实 NotifyIcon / ClipboardWatcher / RegisterHotKey / SendInput。
  - 剪贴板写入方：`ClipboardBridge.QA.exe --helper set-files|set-image|set-png-only|set-text-file|dump|snapshot|restore|make-envelope|make-png|send-hotkey`（独立 STA 进程，模拟用户复制/通道同步；不打印正文）。
  - 粘贴目标：`--e2e-target <result.json> --send-hotkey Ctrl+Alt+Shift+F11 --timeout 15`，一个可见 Form + 探针 TextBox；收到 `WM_PASTE` 时记录当时剪贴板真实格式/文本/文件/Bitmap 并写 JSON。**热键由目标窗口自己在保持前台时用 `keybd_event` 发送**，避免额外进程抢前台。
  - 剪贴板原始内容（用户的一张 1417x926 图片）用 `snapshot` 备份、结束时 `restore` 恢复。
- 真实环境干扰说明：测试期间剪贴板间歇被 **`MiPcContinuity`（小米跨屏协作，PID 19528）** 短暂占用，导致 helper 写入约 12 次中 4 次、另一次 15 次中 2 次抛 `CLIPBRD_E_CANT_OPEN`；**不是 Snipaste**（占用诊断用 `GetOpenClipboardWindow` + 进程名确认）。E2E 脚本对 helper 写入加了进程级重试（实测文本场景重试 3 次后成功），产品 App 自身的写入全部成功。见 §8 残余风险。

## 3. 覆盖矩阵（对照委托的 14 项验收场景）

| # | 验收点 | 测试资产（`ClipboardBridge.QA` 内） | 结果 |
| --- | --- | --- | --- |
| 1 | 文件/多文件/嵌套/Unicode 复制→信封、内容一致、长度/分块、原生 FileDrop 保留、LastOwnSequence/序列号 | `Sender.FilesRoundTripAndNativePreserved`、`Sender.SingleFolderNameAndEmptyDirectory`；真实：E2E 发送端文件复制 | PASS（单块 P=1,N=1,T=F；FileDrop 原路径保留；另在真实剪贴板验证） |
| 2 | 不透明图 Auto→JPEG；透明图→PNG；原图不被修改；载荷可解码 | `Sender.OpaqueImageAutoJpegRoundTrip`、`Sender.TransparentImageAutoPngAndExplicitEncodings`（另含显式 jpeg 白底/png） | PASS |
| 3 | AutoPackFiles/AutoPackImages=false 不改写；纯文本永不改写；富格式+图片跳过并气泡；仅 HTML 不跳过 | `Sender.DisabledTypesAndPlainTextAreNeverRewritten`、`Sender.RichContentSkipsImageWithBalloon` | PASS（11 种富格式大小写/前缀；文件优先关闭时不回退图片） |
| 4 | 超过 MaxAutoPackMegabytes 不改写且有提示 | `Sender.SizeLimitsSkipWithBalloon`（1.2MB 文件 + >1MB 的 900x900 噪声 PNG） | PASS |
| 5 | 分块发送：顺序/合法信封/拼接还原/不逐块气泡；外部复制立即终止且不覆盖新内容；取消与写入失败 | `Sender.ChunkedSendOrderAssemblyAndSingleBubble`、`ChunkedSendStopsOnExternalCopy`、`ChunkedSendCancelStopsImmediately`、`ChunkWriteFailureStopsAndReports`；真实：E2E 接收端多块 | PASS（200ms 间隔、10000 字符块；仅开头一个气泡；外部复制后零覆盖） |
| 6 | 发送端模式=receiver 时不做任何事；空列表/缺失路径/写入失败不把异常抛给调用方；读取阶段 ExternalException 按契约上抛 | `Sender.ReceiverModeIgnoresClipboardCompletely`、`Sender.EdgeCasesAndReadPhaseExceptions`、`Sender.WriteFailureIsReportedNotThrown`、`Sender.ReadPhaseThenSequenceChangedAbortsWrite` | PASS（缺失路径→“打包失败”气泡；读取阶段 ExternalException 明确向上抛由 Context 重试） |
| 7 | 接收端多块/乱序/重复/缺块；完整才 CompletedTransfer；文件/嵌套/Unicode 正确；重复完整信封不重复落盘/气泡；损坏/截断不崩 | `Receiver.FilesMultiChunkOutOfOrderDuplicateMissing`、`Receiver.SinglePartEnvelopeCompletesImmediately`、`Receiver.CorruptAndNonEnvelopeTextIsHandledSafely`；真实：E2E 多块文件（2 块） | PASS（缺块无完成、无气泡、无目录；重复完整信封不新增记录/气泡/不改 mtime） |
| 8 | 图片文件名清理（`..\..\evil.png` 不逃逸、保留扩展名、非法/保留名回退）；PasteLatest 放 Bitmap、SendCtrlV、按 Restore 恢复 | `Receiver.ImageNamesAreSanitizedAndPasteRestores`（12 种名称）、`Snipaste.PngOnlyEnvelopeRestoresImageAndPastesBitmap`；真实：E2E 图片信封 | PASS（`evil.png`/`evil2.png`/`evil3.png`/`_CON.png`/`_nul.png`/`image.png`/`bc.png` 等；Restore=true/false 两路） |
| 9 | 文本信封 UTF-8 中文/emoji；UnicodeText、注入、恢复；非法 UTF-8 替换 | `Receiver.TextEnvelopeUtf8PasteAndRestore`；真实：E2E 文本信封 | PASS（中文+emoji+ZWJ 家庭 emoji 原样粘出，真实目标窗口收到 WM_PASTE 并恢复信封） |
| 10 | 可执行文件拦截（.exe/.lnk/.docm、大小写、嵌套、末尾点/空格）；默认不设剪贴板/不 SendCtrlV/气泡；Allow=true 放行；安全包正常 | `Receiver.ExecutablePackagesAreNotAutoPastedByDefault`、`Receiver.RiskyNamesWithTrailingDotOrSpace`；真实：E2E 含 Evil.exe 包 | PASS（真实环境：默认未注入、剪贴板保持信封文本；末尾点/空格见 §5 说明） |
| 11 | 注入等待：一直按住→超时不注入仅提示；按住后松开→松开后注入；前台变化→不注入；SendCtrlV=false→提示不崩保留原生 | `Receiver.InjectionWaitsWhileModifiersHeldThenTimesOut`、`InjectionTimesOutEvenIfReleasedDuringUiStall`、`InjectionHappensAfterModifiersReleased`、`InjectionCancelledWhenForegroundChanges`、`SendCtrlVFailureKeepsNativeClipboard`；真实：E2E 松开后注入 | PASS（短计时 10ms/300–900ms；真实热键路径亦通过；超时边界缺陷见 BUG-3） |
| 12 | 无接收 PasteLatest 提示不崩；多次接收用最近一个、最多 10 条；接收端不拦截普通 Ctrl+C/V | `Receiver.PasteWithoutReceiptAndLatestSelection`、`Receiver.SenderModeIgnoresPasteLatest`、`Context.ReceiverHandlesEnvelopeAndIgnoresOwnWrites`、`Snipaste.NoCtrlVInterceptionOrKeyboardHooks`；真实：E2E 目标窗口 | PASS（反射/静态检查 App+Native 无 SetWindowsHookEx/CallNextHookEx/keybd_event/mouse_event；SendInput 仅封装在 InputSimulator；真实热键入口与菜单入口均走通） |
| 13 | ApplicationContext：构造生成 settings.json/设置正确、重复构造/Dispose 不崩、无可见主窗口；通知触达发送/接收、自有序列忽略；去抖/重试；模式切换热键注销/注册；热键失败路径 | `Context.*` 共 10 项（见 §4）；真实：standalone 冒烟 + E2E（真实 NotifyIcon/ClipboardWatcher/HotkeyManager） | PASS（`MainForm==null` 且 EnumWindows 可见顶层窗口=0；NotifyIcon 可见；热键失败只设启动告警不弹模态框；`SwitchMode` 成功路径用真实 RegisterHotKey 验证） |
| 14 | 代码审查找其他真实 bug（边界、泄漏、race、气泡/菜单、恢复、异常） | §5/§8 | 已修复 3 个；其余以观察项/残余风险记录 |

### 额外 Snipaste 兼容验收（lead 追加）

| 项 | 测试 | 结果 |
| --- | --- | --- |
| 1) 富格式跳过名单不误判 Snipaste 截图格式（DIB/DIBV5/PNG/HTML Format/私有 "Snipaste"） | `Snipaste.ImageFormatsAreNotTreatedAsRichContent`（4 种组合逐一断言不被跳过且正常打包）；`Context.PacksPngOnlySnipasteClipboard` | PASS |
| 2) 发送端写入后本机仍是可用图片；接收端 PasteLatest 输出 Bitmap，可供 Snipaste F3/普通 Ctrl+V | `Snipaste.SenderWriteKeepsBitmap`、`Snipaste.PngOnlyEnvelopeRestoresImageAndPastesBitmap`（写入记录格式含 Bitmap、像素/尺寸一致）；**真实**：E2E 中发送端 Bitmap/PNG-only 与接收端图片还原后，剪贴板实际提供 `Bitmap`（目标窗口读到的 formats） | PASS（真实格式级；实际 Snipaste F3 见 §7/§8） |
| 3) 不占用 Snipaste 默认 F1/F3；默认热键 Ctrl+Alt+V 且只在接收端注册 | `Snipaste.DefaultHotkeyDoesNotUseF1F3`、`Context.StartupWithOccupiedHotkeyDegradesGracefully`、`Context.ModeSwitchRegistersAndUnregistersHotkey`（真实注册的组合均非 F1/F3；发送端注册数=0） | PASS |
| 4) 剪贴板被占用重试/序列号逻辑可容忍其他监听者（含 Snipaste） | `Context.SenderReadRetriesOnExternalException`（读失败 2 次→成功；持续占用→4 次后放弃，不崩）、`Context.ReceiverReadRetriesOnExternalException`、`Context.SenderAutoPacksAndIgnoresOwnWrites`、真实 E2E（Snipaste 运行中完成全部收发与注入） | PASS（实测占用者为 MiPcContinuity，非 Snipaste；读写序列号抑制在真实环境亦正确） |

## 4. QA 测试清单（47 项，全部 PASS）

- 发送端（15）：`FilesRoundTripAndNativePreserved`、`SingleFolderNameAndEmptyDirectory`、`OpaqueImageAutoJpegRoundTrip`、`TransparentImageAutoPngAndExplicitEncodings`、`DisabledTypesAndPlainTextAreNeverRewritten`、`RichContentSkipsImageWithBalloon`、`SizeLimitsSkipWithBalloon`、`ChunkedSendOrderAssemblyAndSingleBubble`、`ChunkedSendStopsOnExternalCopy`、`ChunkedSendCancelStopsImmediately`、`ChunkWriteFailureStopsAndReports`、`ReceiverModeIgnoresClipboardCompletely`、`EdgeCasesAndReadPhaseExceptions`、`WriteFailureIsReportedNotThrown`、`ReadPhaseThenSequenceChangedAbortsWrite`
- 接收端（15）：`FilesMultiChunkOutOfOrderDuplicateMissing`、`SinglePartEnvelopeCompletesImmediately`、`ImageNamesAreSanitizedAndPasteRestores`、`TextEnvelopeUtf8PasteAndRestore`、`ExecutablePackagesAreNotAutoPastedByDefault`、`RiskyNamesWithTrailingDotOrSpace`、`InjectionWaitsWhileModifiersHeldThenTimesOut`、`InjectionTimesOutEvenIfReleasedDuringUiStall`、`InjectionHappensAfterModifiersReleased`、`InjectionCancelledWhenForegroundChanges`、`SendCtrlVFailureKeepsNativeClipboard`、`PasteWithoutReceiptAndLatestSelection`、`SenderModeIgnoresPasteLatest`、`CorruptAndNonEnvelopeTextIsHandledSafely`、`CleanupRemovesOnlyExpiredUnusedDirectories`
- Snipaste（7）：`ImageFormatsAreNotTreatedAsRichContent`、`SenderWriteKeepsBitmap`、`PngOnlyClipboardIsPackedForBothCarriers`、`PngOnlyRespectsRichSkipToggleAndCorruption`、`PngOnlyEnvelopeRestoresImageAndPastesBitmap`、`DefaultHotkeyDoesNotUseF1F3`、`NoCtrlVInterceptionOrKeyboardHooks`
- ApplicationContext（10）：`SettingsFileGeneratedAndConstructRepeatable`、`StartupWithOccupiedHotkeyDegradesGracefully`、`SenderAutoPacksAndIgnoresOwnWrites`、`SenderAbortsWhenSequenceChangesDuringPacking`、`SenderReadRetriesOnExternalException`、`ReceiverHandlesEnvelopeAndIgnoresOwnWrites`、`ReceiverReadRetriesOnExternalException`、`ModeSwitchRegistersAndUnregistersHotkey`、`ApplyingSettingsPersistsInSenderMode`、`PacksPngOnlySnipasteClipboard`

> 以上清单与 `tests\ClipboardBridge.QA\Program.cs` 中注册的 47 项一致。

## 5. 缺陷与修复（只改了 3 个源文件；UI 文件未动）

### BUG-1（阻断级，已修）PNG-only 剪贴板（Snipaste 取消“以 Windows Bitmap 格式复制图片”）被发送端完全跳过

- 位置：`src\ClipboardBridge.App\SenderEngine.cs`（改后 117–152 行读取路径，529–615 行辅助方法）。
- 根因：旧逻辑先 `if (!_platform.ContainsImage()) return;`。Snipaste 在“首选项→输出→剪贴板”取消“以 Windows Bitmap 格式复制图片”后，剪贴板可能只有 `PNG` 格式（无 Bitmap/CF_DIB/CF_DIBV5），`ContainsImage()` 为 false，直接不打包。这是用户明确要求修复的 Snipaste 兼容缺陷。
- 修复（最小改动、保持原 Bitmap 路径优先）：
  1. 读取阶段取 `GetDataObject()` 与 `GetFormats(false)`；无原生图片时检查 `GetDataPresent("PNG", false)`，仍受 `AutoPackImages` 与富格式跳过规则约束；
  2. 新增 `TryReadPngImage`：兼容 `MemoryStream`/任意 `Stream`/`byte[]`，经 `MemoryStream`+`new Bitmap(stream)` 克隆为独立 Bitmap（不持有剪贴板流）；`ExternalException` 仍上抛供上层重试，损坏/空/不支持类型只记日志并跳过（不崩溃、不重试）；
  3. 之后与普通图片共用 `ImageCodec`、大小上限、`StartSend` 路径；写入剪贴板时仍以 `SetImage(原始 Bitmap)+信封文本` 保留本机原生粘贴。写入后本机格式为 Bitmap（不保留原 PNG 格式，见 §8 建议）。
- 验证：
  - `Snipaste.PngOnlyClipboardIsPackedForBothCarriers`（MemoryStream 与 byte[] 两种载体；带 DIB/DIBV5/HTML/Snipaste 附加格式）PASS；`PngOnlyRespectsRichSkipToggleAndCorruption`（AutoPackImages=false、PNG+Rich Text Format 跳过、损坏 PNG 不崩）PASS；
  - **真实剪贴板**：`set-png-only`（仅 PNG）后 App 重启处理→信封 `T=I`、原 72x52 尺寸/透明通道保留，写入后剪贴板实际提供 Bitmap；见 §6。
  - 说明：App 运行时剪贴板被改写很快（约 50ms 去抖后），因此 PNG-only 夹具的“仅 PNG”确认是在 App 暂停时做的，随后重启 App 并重新触发；见 E2E 脚本。
- 风险：低。PNG 解码失败仅记日志（不气泡）；与文档“复制图片自动打包”一致。若剪贴板有大量非图片纯文本，会多一次 `GetDataObject` 读取（可忽略；被占用时按既有重试策略处理）。

### BUG-2（功能缺口，已修）首次启动不生成 `settings.json`

- 位置：`src\ClipboardBridge.App\BridgeApplicationContext.cs`（改后 97–106 行）。
- 根因：构造函数仅 `SettingsStore.Load()`，该实现对缺失文件返回默认值但不落盘；设置文件只有切模式/点确定才写。与验收要求“构造后在隔离目录生成 settings.json、设置正确”及 README 的设置路径描述不一致。
- 修复：`BridgePaths.EnsureDirectories()` 后 `_store.Save(_settings)`，失败只 `Log.Error` 不影响启动；规范化值启动即落盘（`mode=receiver`、`receiverHotkey=Ctrl+Alt+V` 等）。
- 验证：`Context.SettingsFileGeneratedAndConstructRepeatable`（检查 JSON camelCase 字段与默认值，随后重复构造/重复 Dispose 不崩、无主窗口、托盘可见）PASS；standalone 冒烟检查 settings.json 存在且未被改写 PASS；真实 E2E 的 sender/receiver 设置均正常加载。
- 风险：低。每次启动会重写 settings.json（丢弃未知的额外字段）；写失败仅记日志。

### BUG-3（边界/契约偏差，已修）UI 线程卡顿跨过总超时后、若修饰键已松开会在超时后误注入 Ctrl+V

- 位置：`src\ClipboardBridge.App\ReceiverEngine.cs`（改后 696–714 行，`OnInjectTimerTick`；其余注入块未改）。
- 根因：原顺序先判断“前台未变且已松键 → 注入”，再判断超时；若某次轮询因 UI 线程繁忙晚于 `injectTimeoutMs` 才到达，而用户已在此期间松键，就会在超过总超时后仍自动注入，违背“总超时约 1500ms 后不注入、只提示手动 Ctrl+V”。
- 修复：把“前台变化或已超总超时”判断移到“已松键”判断之前；超时后一律取消并气泡提示。正常按住→松开（未超时）路径、前台变化、SendCtrlV=false 路径不变。
- 验证：新增 **`Receiver.InjectionTimesOutEvenIfReleasedDuringUiStall`**（按住 60ms 后不泵消息 `Sleep(400)` 跨过 250ms 超时并松开→首个 tick 必须不注入且有手动提示）PASS；原有 4 个注入等待用例仍 PASS；真实 E2E 的“按住后松开→注入”路径 PASS。
- 风险：极低。此前“极晚到达的 tick 恰好赶上松键”会注入一次；现在按契约改为提示手动粘贴，内容仍已还原到剪贴板。

### 非缺陷 / 设计说明（记录，不改代码）

- **末尾点/空格的风险扩展名**：`ContainsExecutableEntries` 对 `evil.exe.`/`evil.exe ` 等识别为 true；但接收端 `ArchiveHelper.ExtractToDirectory` 在解压阶段就整体拒绝带尾部点/空格的条目（气泡“接收失败”、不落盘、不产生 transfer）。因此这类包不会进入“已落盘但禁止粘贴”的分支，结果更安全；`Receiver.RiskyNamesWithTrailingDotOrSpace` 记录了该行为。
- **截断信封**：若仅截掉单块信封末尾少量 base64url（只损失 gzip 尾部），但载荷仍能完整解压且 `SZ`/`SHA-256` 均匹配，组装会成功；这是靠大小+哈希保护数据完整性，不视为缺陷。实质性截断/损坏均被拒绝（`Receiver.CorruptAndNonEnvelopeTextIsHandledSafely`）。
- **`a:b*c?.png` → `bc.png`**：`Path.GetFileName` 把 `:` 当卷分隔符；结果仍安全，仅清理策略与直觉不同（测试已固定该预期）。
- **有效+缺失混合文件列表**：当前 `GetTotalSizeBytes`/`PackPaths` 只要有一条缺失即整包放弃并“打包失败”气泡（不打包其余有效项）；测试已记录，属于可接受设计。
- **图片文件名保留原扩展名**：例如图片内容但 Name 为 `x.txt` 会落盘为 `x.txt`（内容仍为图片字节）；`PasteLatest` 以 Bitmap 写入、不会以文件形式自动粘贴，风险低（见 §8 建议）。

## 6. 真实环境端到端验收记录（解锁后）

工具：`qa\e2e-real.ps1`（最终一次跑分 47/47 PASS，对最终 artifact）。隔离数据目录 `.tmp\qa-e2e-*`；原剪贴板（1417x926 图片）开始前 `snapshot`，结束后 `restore`。

**发送端（真实 `artifacts\ClipboardBridge.exe`，mode=sender）**

1. 启动存活、日志“剪贴桥已启动（模式=sender，--startup=True）”、发送端未注册热键。
2. 真实复制文件夹（`素材 目录`，含嵌套/Unicode 文件）与顶层 Unicode 文件：剪贴板出现单块信封 `P=1,N=1,T=F`，**FileDrop 原始两条路径仍保留**，日志“已打包 文件包「2 项」”，格式含 FileDrop+UnicodeText。
3. 真实复制 Bitmap 图片（72x52 PNG 源）：信封 `T=I`，剪贴板仍含 Bitmap 且 72x52。
4. 真实 PNG-only 剪贴板（先停 App 确认夹具仅 PNG、无 Bitmap；附加 DeviceIndependentBitmap/DIB/DIBV5/HTML Format/Snipaste 名称；再启动 App 并重新设置触发）：**App 自动打包为 `T=I` 的 PNG 信封**，尺寸保持 72x52，写入后剪贴板提供 Bitmap；日志“已打包 图片…png”。→ 真实环境验证 BUG-1 修复与 Snipaste 典型格式不被误跳过。
5. 停止发送端；无残留进程。

**接收端（真实 App，mode=receiver，receiverHotkey=Ctrl+Alt+Shift+F11；日志显示“已注册全局热键 Ctrl+Alt+Shift+F11（id=1）”）**

1. **可执行文件拦截（真实）**：把含 `含可执行\Evil.exe` 的文件信封放到真实剪贴板→ App 落盘并日志“含可执行文件”；真实目标窗口（前台）发送真实全局热键 → 3 秒内目标无 WM_PASTE、剪贴板仍为该信封文本且无 FileDrop，日志 WARN“含可执行…未自动粘贴”。PASS。
2. **文本（真实）**：真实剪贴板文本信封 → 日志“已接收 文本”→ 目标窗口前台、自身发送真实 Ctrl+Alt+Shift+F11 → 目标收到 WM_PASTE，剪贴板格式 `UnicodeText`，粘出内容 = 原中文/emoji 文本；约 800ms 后剪贴板恢复为原信封文本；日志“已模拟 Ctrl+V”“已恢复原剪贴板信封”。PASS。
3. **图片（真实）**：真实剪贴板图片信封 → 落盘 `Received\<Id>\图片 来源.png` → 目标收到 WM_PASTE，剪贴板格式 `Bitmap`、72x52、无信封文本（原生图像）；随后恢复为信封文本。PASS。
4. **多块文件（真实）**：两块文件信封（30000 字符/块）逐块放入真实剪贴板，间隔 350ms → App 日志先“已收 1/2 块”、完整后“已接收 文件包「2 项」”；`Received\<Id>\素材 目录\...` 与 `附加😀.dat` 的 SHA-256/文本与原文件一致；目标收到 WM_PASTE，格式 `FileDrop`，两条路径指向还原后的顶层文件夹/文件；随后剪贴板恢复为按下热键时的最后一块信封文本。PASS。
5. 全程 App 日志无 `[ERROR]`；结束后停止 App、恢复原剪贴板（恢复后为 1417x926 图像，格式 `System.Drawing.Bitmap, Bitmap`，像素与原图一致）。PASS。

**说明与真实性边界**

- E2E 的全局热键用的是设置里的 `Ctrl+Alt+Shift+F11`（避开用户可能占用的组合），注册为真实 `RegisterHotKey`（id=1），按键为目标窗口在保持前台时用真实 `keybd_event` 发出的系统级组合键；不是默认 `Ctrl+Alt+V`。默认热键的解析/默认值/README 一致性由 `Snipaste.DefaultHotkeyDoesNotUseF1F3` 与 Context 测试覆盖，默认组合的真实按键 E2E 未单独跑。
- 模式切换 E2E 通过“停 sender→写 receiver 设置→重启 App”完成；**托盘右键菜单的真实鼠标点击未自动化**；`SwitchMode` 的注册/注销/保存由 Context 测试用真实 `HotkeyManager` 验证，`TryApplySettings` 以 sender 模式真实落盘验证。
- E2E 期间 MiPcContinuity 间歇占用剪贴板，helper 写入重试后全部成功（最终轮文本场景重试 3 次）；App 自身写入/读取在该轮全部成功。
- 未在真实环境发送真实按键到用户正在使用的应用；SendInput 的 Ctrl+V 只注入到 QA 临时目标窗口。

## 7. Snipaste 兼容专项结论

已确认（逻辑+真实剪贴板格式级）：

- 发送端富格式名单（Rich Text Format / Embed Source / Object Descriptor / Link Source / Link Source Descriptor / Ole Private Data / XML Spreadsheet / `Art::*` / `Microsoft Office*`）**不包含** `DeviceIndependentBitmap`、`DIB`、`DIBV5`、`PNG`、`HTML Format`、私有 `Snipaste`。真实 PNG-only 及 fake 的 4 种组合均正常打包、不出现“跳过自动打包”气泡。
- 发送端写入后真实剪贴板格式 = `FileDrop` 或 `Bitmap` + `UnicodeText`（信封）；接收端 `PasteLatest` 写入图片后真实格式 = `Bitmap`（无信封文本）。Windows 会按需从位图合成 CF_DIB/CF_DIBV5，满足 Snipaste/普通 Ctrl+V 的图片粘贴格式前提。
- 默认热键 `Ctrl+Alt+V`（非 F1/F3）；真实 Context 测试中接收端只注册 `id=1` 的配置组合、发送端注册数为 0；无任何低级键盘钩子，Ctrl+C/V 不被拦截。
- 剪贴板占用重试与序列号抑制：见 §3 #6/#11/额外项 4；真实 E2E 在 Snipaste 常驻运行下全部通过。

需要解锁后人工确认（本报告不声称已实测）：

- Snipaste **F1 截图复制**（尤其“首选项→输出→剪贴板→以 Windows Bitmap 格式复制图片”取消勾选）→ 我们自动打包后，再用 Snipaste **F3 贴图**是否能直接贴出图像。我们的真实 PNG-only 测试证明剪贴板出现信封后本机已是 Bitmap；Snipaste 的 F3 判定顺序（图像 > 颜色 > 文字/HTML > 文件路径）据其官方 wiki 应优先图像，但未在本机自动化驱动 Snipaste 界面验证。
- Snipaste 专业版“复制图片时同时复制图像内容和图片文件”场景：剪贴板同时有 FileDrop + Bitmap 时，发送端按**文件优先**打成 zip 文件包（信封 T=F），本机保留 FileDrop（不保留 Bitmap 语义）。这是已知限制，按 lead 要求未改协议/SenderEngine。若用户需要“图片语义”，关闭该选项或把图片保存成文件后复制文件即可。
- 未触碰 Snipaste 进程/设置；验收期间 Snipaste（PID 22428）一直存活。

## 8. 未修复问题与残余风险

1. **不完整信封的会话内存**：`EnvelopeAssembler` 对未完成 Id 的 session 不设过期/数量上限；持续收到缺块或恶意构造的不同 Id 首块会累积内存直到重启或 `Reset()`。本次未改（需改 Core 公共行为/TTL，超出最小修复范围）。建议：限制未完成会话数或加 TTL，在 `ReceiverEngine` 定期 `Reset()` 或由 Core 提供超时清理。
2. **剪贴板被长时间占用**：真实环境中 MiPcContinuity 间歇持锁使 helper 写入约 1/6 失败。产品写入用 `Clipboard.SetDataObject(..., true, 10, 50)`（约 500ms 重试窗）——一次真实 E2E 中 helper 需重试 3 次（>1s）才成功，说明该窗口在类似软件存在时可能偶发不足，表现为“写入剪贴板失败/还原到剪贴板失败”气泡（不崩溃、不丢数据）。建议评估把写入重试放宽（如 20–30 次×50ms）或失败后自动再试一次；读取 3 次重试基本够用（实测重试 2 次恢复）。
3. **真实 Snipaste F1/F3、托盘右键菜单点击、提权目标窗口、默认 `Ctrl+Alt+V` 真实按键**未自动化（原因见 §6/§7）；需要人工或 UI 自动化补测。
4. **图片文件名扩展名不强制与嗅探类型一致**（`SanitizeImageFileName` 按契约保留名称扩展名）：极端情况下图片内容可被落盘为 `x.exe` 之类名字；它不会被自动当作文件粘贴（`PasteLatest` 走 Bitmap），但用户双击/其他程序扫描时可能造成困惑。建议后续把扩展名统一为嗅探出的 `.png/.jpg`。
5. **`ClipboardAccess.TryWriteDataObject` 在写入成功后调用 `GetSequence()` 若抛异常**，`LastOwnSequence` 不会更新，理论上后续会把自有写入通知当外部事件（发送端可能再次打包）。当前无实测复现；建议给该调用加保护（失败时用写入后再读一次/不当作外部事件）。低风险。
6. **设置启动即重写**：每次启动重写 `settings.json`（规范化后），若未来增加版本字段或用户手工备注会被丢弃（未知字段本来就不被读取）。可接受。
7. **图片包不保留原始 PNG 格式**：PNG-only 输入打包后写入剪贴板为 Bitmap（非 PNG）；功能上 Snipaste/普通粘贴可用，但若希望 Snipaste 优先取 PNG 或在极少数仅认 PNG 的软件里更稳，可在 `SenderEngine` 写入时额外附 `SetData("PNG", stream)`（涉及 `WritePart` 与 Bitmap 生命周期，建议后续增强而非本次最小修复）。
8. **自动打包上限的提示文案**偏简略（不含“走原来的文件上传通道”），与 README 描述略有差异，见 §9。
9. `README` 声称“端到端测试（QA）会真实启动程序验证双模式……”，本次 E2E 已验证真实启动、收发、热键、注入、无焦点窗口；但上述未自动化项（真实托盘菜单切换、Snipaste F1/F3、默认热键真实按键）需在 README 或 release notes 中如实限定。

## 9. README / 构建 / 文档不一致（未改 README、sln、build.ps1）

| 项 | README 说法 | 实际 | 建议 |
| --- | --- | --- | --- |
| 自动打包超限提示 | “超过上限时不改写剪贴板，提示走原来的文件上传通道”（L47） | 气泡为“超过自动打包上限（N MB），未自动打包”（文件包还带“本次 xx”），未提上传通道 | 改 README 或补全气泡文案（选一） |
| 纯文本 | “普通纯文本自动透传”（L73） | 程序对纯文本**完全不读写**（由用户/通道自己同步）；不改写是刻意的 | 改成“纯文本始终保持原生、不会被改写”，避免“自动透传”被误解为程序会代为同步 |
| QA 端到端范围 | “端到端测试（QA）会真实启动程序验证双模式、自动打包、热键还原、粘贴注入与无焦点窗口。”（L127） | 现在有 `qa\e2e-real.ps1` 与 `qa\smoke-standalone.ps1`；已真实验证上述能力，但托盘菜单真实点击、Snipaste F1/F3、默认热键真实按键未自动化；E2E 需已解锁桌面 | README 增加 QA 脚本说明、要求与边界；把 `tests\ClipboardBridge.QA`、`qa\` 写入项目结构与构建命令 |
| QA 在 sln 中 | 未提及 | `ClipboardBridge.sln` 目前**不含** QA 项目；`build.ps1` 先 `dotnet build .sln`，随后对 QA 用 `dotnet run --no-build` | **请把 `tests\ClipboardBridge.QA\ClipboardBridge.QA.csproj` 加入 sln**，否则干净检出执行 build.ps1 时 QA 尚未构建会失败（本次我手动先构建 QA 后再跑 build.ps1） |
| 设置文件存在性 | 设置文件路径（L60） | 修复前首次启动不存在；BUG-2 修复后启动即生成 | README 无需改（修复后一致），修复说明见 §5 |
| 名称/格式大小写 | L115 `ID=<16位hex>`、`NM=` 等示意 | 实际 `ID` 为 16 位小写 hex、`NM` base64url、字段顺序固定，信封示例与实现一致 | 无需改 |
| 构建命令 | README 只列 Core/Native 测试 | 新增 QA 后应列出 `dotnet run --project tests\ClipboardBridge.QA\ClipboardBridge.QA.csproj -c Release`（或说明 build.ps1 已自动运行） | 建议补一行 |

其他 README 声明经核对一致：只托盘无主窗口、默认 receiver、纯文本不改写、热键默认 Ctrl+Alt+V 且仅接收端注册、风险扩展名清单与拦截行为、接收目录/最近 10 条/7 天清理、设置项与默认值、图标嵌入与回退、单文件构建、`CLIPBOARD_BRIDGE_DATA` 覆盖、`--startup` 第二实例静默退出、约 2MB 日志滚动（代码审查，未做 2MB 实测）。

## 10. 对 lead 的建议（按优先级）

1. 把 `tests\ClipboardBridge.QA\ClipboardBridge.QA.csproj` 加入 `ClipboardBridge.sln`（或让 build.ps1 在 `dotnet run --no-build` 前单独 build QA）。
2. README 按 §9 更新：QA 脚本/测试项、构建命令、超限与纯文本措辞、QA 的“需解锁桌面/未自动化项”边界。
3. 评估放宽写入重试（如 20–30×50ms）：真实环境有 MiPcContinuity 这类周期性占用剪贴板的软件，写入偶发失败会以气泡呈现；放宽可提升健壮性。
4. 评估 Core 未完成会话 TTL/上限；以及 `ClipboardAccess.TryWriteDataObject` 中 `GetSequence()` 的异常保护。
5. 发布前人工确认：Snipaste（Bitmap 输出开启/关闭）F1 截图→本机打包→F3 贴图；托盘菜单模式切换；默认 Ctrl+Alt+V；提权记事本/Word 注入失败提示。
6. 可选增强：PNG-only 打包后在本机剪贴板同时保留 `PNG` 格式（而非仅 Bitmap）；图片落盘扩展名以嗅探类型为准。两者均超出本次最小修复，不改协议。

## 11. 测试资产与运行方式

- `tests\ClipboardBridge.QA\`（AssemblyName=`ClipboardBridge.QA`，net48 Exe，`[STAThread]`）：
  - `TestFramework.cs`（最小断言、PASS/FAIL、汇总、失败退出码 1）、`TestSupport.cs`、`Fakes.cs`
  - `SenderTests.cs`(15)、`ReceiverTests.cs`(15)、`SnipasteCompatTests.cs`(7)、`ContextTests.cs`(10)、`Program.cs`
  - `E2eHelper.cs` / `E2eTarget.cs`：真实 E2E 辅助（`--helper ...` / `--e2e-target ...`），不参与默认测试运行
  - 运行：`& .\.tools\dotnet\dotnet.exe run --project .\tests\ClipboardBridge.QA\ClipboardBridge.QA.csproj -c Release`
  - 测试自动隔离 `CLIPBOARD_BRIDGE_DATA` 到 `.tmp\qa-*` 并清理；不读写真实剪贴板（Context 测试用假平台，但会创建真实 NotifyIcon/注册真实热键并清理）。
- `qa\smoke-standalone.ps1`：隔离目录启动 `artifacts\ClipboardBridge.exe --startup` 3 秒存活、无可见主窗口（MainWindowHandle=0 + EnumWindows 可见窗口=0）、日志启动记录、第二实例 8 秒内静默退出、结束清理；16 项检查。
- `qa\e2e-real.ps1`：真实剪贴板/热键/注入 E2E（需解锁桌面；独占剪贴板；开始快照、结束恢复；helper 写入带重试；目标窗口自发热键）。47 项检查。
- 两个脚本保存为 **UTF-8 with BOM**（工具环境为 Windows PowerShell 5.1，无 BOM 会按 ANSI 解析中文）；运行：`& .\qa\e2e-real.ps1`、`& .\qa\smoke-standalone.ps1`。

## 12. 清理与残留确认

- 结束后进程：仅 `snipaste`（PID 22428，未触碰）与用户原有 DeepSeek Harness 等；无 `ClipboardBridge` / `ClipboardBridge.App` / `ClipboardBridge.QA`（含目标窗口）残留。真实 App 实例均由脚本按 PID 启动/结束。
- 热键：所有被测实例已退出，`Ctrl+Alt+Shift+F11` / `Ctrl+Alt+V` 注册已随进程释放；未新增注册表 Run 项（未测试/未修改真实 AutoStart 值）。
- 剪贴板：已恢复为验收前的 1417x926 图片（恢复后格式为 `System.Drawing.Bitmap, Bitmap`，像素/尺寸与原图一致；原格式 `DeviceIndependentBitmap/Bitmap/Format17` 未逐格式还原，属“尽量恢复”）。
- 临时文件：本次 `.tmp\qa-*`（含保留目录/日志/探针）、`clipboard-snapshot` 等已清理；纠错过程中误写到 `D:\DeepSeek`、`D:\DeepSeek.ready`、`D:\DeepSeek.ready.boot` 的 QA 探针文件已删除；未删除 lead/ui-dev 的 `.tmp` 文件（`clipboard-backup.png`、`ui-modern\`、`probe\` 等保留）。
- 源码改动仅：`src\ClipboardBridge.App\SenderEngine.cs`、`src\ClipboardBridge.App\ReceiverEngine.cs`、`src\ClipboardBridge.App\BridgeApplicationContext.cs`；未改任何 UI 文件（`SettingsForm.cs`、`HotkeyTextBox.cs`、`AppText.cs`、新建 `Ui*.cs`）、README、docs、build.ps1、sln、release、standalone csproj、`.tools`、`.gitignore`、`.dsh-meow`。未做 git 操作。
