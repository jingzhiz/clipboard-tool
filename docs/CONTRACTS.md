# ClipboardBridge（剪贴桥）契约与分工 v1

本文件是并行开发的唯一接口契约。任何一方需要调整公共 API / 信封格式 / 设置字段，必须先告知 lead，不要自行改动并期望其他人同步。

## 0. 目标与硬约束

- 产品名：剪贴桥（ClipboardBridge），Windows 桌面托盘小程序，无主窗口，不得抢占焦点。
- 两种模式（全局生效，用户无需打开工具窗口）：
  - **发送端（sender，外网侧）**：后台监听系统剪贴板。复制文件/文件夹（Explorer）或图片/截图（截图工具、纯图片复制）时，自动把内容压缩编码成带前缀的**纯文本信封**写入剪贴板，供用户 Ctrl+V 粘进跨网文本通道。必须尽量保留原始文件/图片格式，让发送端本机 Ctrl+V 仍是原生粘贴。纯文本不自动改写（文字本来就能过通道，且改写会破坏本机粘贴）。
  - **接收端（receiver，内网侧）**：普通 Ctrl+C / Ctrl+V 完全不干预。当剪贴板文本是信封时，后台累积分块；用户按全局热键（默认 `Ctrl+Alt+V`）后，后台解码、落盘，并把内容以**系统原生剪贴板格式**（文件=CF_HDROP、图片=Bitmap、文本=UnicodeText）放回剪贴板，然后按需模拟 Ctrl+V，把内容直接“粘贴”进当前前台应用（资源管理器 / Word / 聊天窗口 / 编辑器等）。全程不弹主窗口、不抢焦点。
- 发送端/接收端都可以由用户通过托盘菜单即时切换，模式持久化；默认模式是 **receiver**（更安全，不会意外把本机内容编码）。
- 运行环境：Windows 10/11 x64，系统自带 .NET Framework 4.8。程序必须能以 **net48** 构建，最终产物不要求安装 .NET 8 运行时。只允许使用 .NET Framework 4.8 自带程序集（System.Windows.Forms、System.Drawing、System.IO.Compression、System.Runtime.Serialization 等），不引入任何运行时 NuGet 依赖。
- 后台常驻、单实例、无主窗口。托盘图标 + 气泡通知 + 设置窗口（按需打开）是唯一 UI。
- 所有 UI 文案用简体中文。

## 1. 构建环境

- 工作区：`D:\DeepSeek Harness\clipboard-tools`
- 本地 .NET SDK：`.tools\dotnet\dotnet.exe`（仅构建用；不要把 .tools 提交进 git）。
- 公共属性在根目录 `Directory.Build.props`（LangVersion latest、Nullable disable）。
- 每个 net48 工程需要自己引用：
  ```xml
  <PackageReference Include="Microsoft.NETFramework.ReferenceAssemblies" Version="1.0.3" PrivateAssets="all" />
  ```
- 构建命令示例：`& '.tools\dotnet\dotnet.exe' build <csproj> -c Release`。首次 restore 需要联网下载 reference assemblies。
- 工程/目录归属（不要越界改别人的文件）：
  - `src/ClipboardBridge.Core/`、`tests/ClipboardBridge.Core.Tests/` → **core-dev**
  - `src/ClipboardBridge.Native/`、`tests/ClipboardBridge.Native.Tests/` → **native-dev**
  - `src/ClipboardBridge.App/` → **ui-dev**
  - `ClipboardBridge.sln`、`build.ps1`、`README.md`、`docs/`、`tools/` → **lead**
  - `tests/ClipboardBridge.QA/`、`qa/` → **qa**
- 不要做 git 操作（lead 统一管理）；不要动 `.dsh-meow/`、`.tools/`。
- 代码风格：C# 现代语法可用（SDK 是 Roslyn），但目标框架 net48；避免 `record` / `init` 等依赖新运行时类型的特性。不要用顶层语句（STAThread 入口需要 `[STAThread] static void Main`）。

## 2. 信封线格式（Core 负责，Native/UI 不得自行解析）

单行、纯 ASCII、无空格。前缀固定：`@@XCB1|`。字段用 `|` 分隔，键值用 `=`：

```
@@XCB1|ID=<16位小写hex>|P=<1..N>|N=<总块数>|T=<F|I|T>|NM=<base64url(UTF-8名称)>|SM=<sha256hex(未压缩payload)>|SZ=<未压缩字节数>|Z=G|D=<base64url(本块的gzip字节片段)>
```

- `ID`：8 字节随机数的 16 位小写 hex。
- `T`：`F`=文件/文件夹包（payload=zip 字节）；`I`=图片（payload=png 或 jpeg 字节）；`T`=文本（payload=UTF-8）。
- `NM`：base64url 无填充。可空。文件包为展示名（单条=名称，多条=`N 项`）；图片为 `截图_yyyyMMdd_HHmmss.jpg|png`；文本为空。
- `SM`：未压缩 payload 的 SHA-256 hex（小写）。`SZ`：未压缩 payload 字节数。`Z` 恒为 `G`（gzip）。
- 压缩是整个 payload 做一次 gzip；`D` 是该压缩字节的 base64url（无 `=`、`+`、`/`）文本按字符切块。所有块的 `D` 按 P 升序拼接后再 base64url 解码、gunzip 还原 payload。
- 解析时：先 trim，必须以前缀开头；再移除所有空白字符（空格、\t、\r、\n），以容忍通道折行/加换行。剩余内容必须完全符合格式（不允许尾部多余字符）；`D` 只允许 `[A-Za-z0-9_-]`。
- 发送端默认不分块（除非设置开启且给出阈值）；接收端必须支持 1..N 块、乱序到达、重复块、缺块。
- 安全限制：总块数 ≤128；payload 解压后 ≤128MB；单条信封文本 ≤256M 字符；解码时按声明大小限制输出防 zip 炸弹；任何校验失败抛 `EnvelopeFormatException`。

### Core API（必须完全按此签名/语义实现）

命名空间 `ClipboardBridge.Core`：

```csharp
public enum TransferKind { Files, Image, Text }

public sealed class TransferPackage
{
    public TransferKind Kind { get; set; }
    public string Name { get; set; }       // 可空
    public byte[] Payload { get; set; }
}

public sealed class EnvelopePart
{
    public string Id { get; set; }
    public int Index { get; set; }         // 1-based
    public int Total { get; set; }
    public TransferKind Kind { get; set; }
    public string Name { get; set; }
    public string PayloadHash { get; set; } // sha256 hex of uncompressed payload
    public long OriginalSize { get; set; }
    public string Data { get; set; }        // base64url chunk
    public string Raw { get; set; }         // original envelope text
}

public static class EnvelopeCodec
{
    public const string Prefix = "@@XCB1|";
    public const int MaxParts = 128;
    public const long MaxPayloadBytes = 128L * 1024 * 1024;
    public const long MaxEnvelopeChars = 256L * 1024 * 1024;

    public static bool LooksLikeEnvelope(string text);
    public static List<string> EncodeParts(TransferPackage package, int maxPayloadChars);
    // maxPayloadChars <= 0 => 单块（但单块总长度不得超过 MaxEnvelopeChars，否则抛异常）
    // maxPayloadChars > 0 => 每块 D 的字符数不超过该值；块数不得超过 MaxParts；返回的每个字符串都是完整信封。
    // 参数非法/过大抛 EnvelopeFormatException；输入 package 不被修改。
    public static bool TryParse(string text, out EnvelopePart part, out string error);
}

public sealed class AssemblyResult
{
    public string Id { get; set; }
    public bool Complete { get; set; }
    public bool DuplicatePart { get; set; }
    public int ReceivedParts { get; set; }
    public int TotalParts { get; set; }
    public TransferPackage Package { get; set; } // 仅 Complete 时非空
}

public sealed class EnvelopeAssembler
{
    public EnvelopeAssembler();
    public AssemblyResult AddPart(EnvelopePart part);
    public int SessionCount { get; }
    public void Reset();
    // 校验 id/index/total/字段一致；重复同内容块 => DuplicatePart=true；同 index 不同内容 => 抛异常。
    // 组装完整时校验 gzip、SZ、SHA-256 后返回 Package（Kind/Name 来自信封）；完成后移除此 session。
    // 错误（元数据不一致/损坏/超限）抛 EnvelopeFormatException；损坏的 session 应被移除。
}

public sealed class EnvelopeFormatException : Exception { /* 提供 message 与 inner 构造函数 */ }
```

`ClipboardBridge.Core` 还提供以下工具（同命名空间，签名固定）：

```csharp
public static class ArchiveHelper
{
    public static long GetTotalSizeBytes(IEnumerable<string> paths);     // 文件+文件夹递归求和；路径必须存在
    public static TransferPackage PackPaths(IList<string> paths);        // Kind=Files；zip；Name=单个名称或 "N 项"；顶层重名自动加 " (2)"
    public static IReadOnlyList<string> ExtractToDirectory(byte[] zipBytes, string destinationDirectory);
    // 解压到目标目录，返回去重后的顶层绝对路径（文件或目录）；防 zip-slip、防超限（≤512MB）；覆盖已存在文件
    public static bool ContainsExecutableEntries(byte[] zipBytes);       // 见风险扩展名
    public static bool ContainsExecutablePaths(IEnumerable<string> paths);
    public static IReadOnlyCollection<string> RiskyExtensions { get; }
}

public enum ImageEncoding { Auto, Png, Jpeg }

public sealed class ImageEncodeResult
{
    public byte[] Bytes { get; set; }
    public string Extension { get; set; }  // "png" 或 "jpg"
    public string Format { get; set; }     // "png" 或 "jpeg"
}

public static class ImageCodec
{
    public static ImageEncodeResult Encode(System.Drawing.Bitmap source, ImageEncoding encoding, int jpegQuality, int maxDimension);
    // Auto：无透明像素→JPEG，有透明→PNG。JPEG 白底。maxDimension>0 时等比缩小到最长边不超过它。不 dispose source。
    public static bool HasTransparentPixels(System.Drawing.Bitmap bitmap);
    public static string BuildImageName(string extension); // 截图_yyyyMMdd_HHmmss.<ext>（本地时间）
}

public static class BridgeModes { public const string Sender = "sender"; public const string Receiver = "receiver"; }

[DataContract] public sealed class AppSettings
{
    // JSON 字段名用 camelCase，可自行用 DataContract/DataMember 或手写
    public string Mode { get; set; }                    // 默认 "receiver"
    public bool AutoPackFiles { get; set; }             // true
    public bool AutoPackImages { get; set; }            // true
    public string ImageEncoding { get; set; }           // "auto" | "png" | "jpeg"，默认 "auto"
    public int JpegQuality { get; set; }                 // 90，范围 40..100
    public int MaxImageDimension { get; set; }          // 0（不缩放），范围 0..16384
    public int MaxAutoPackMegabytes { get; set; }       // 10，范围 1..100
    public bool ChunkingEnabled { get; set; }           // false
    public int ChunkPayloadChars { get; set; }          // 300000，范围 10000..5000000
    public int ChunkIntervalMs { get; set; }            // 800，范围 200..5000
    public string ReceiverHotkey { get; set; }          // "Ctrl+Alt+V"
    public bool RestoreClipboardAfterPaste { get; set; } // true
    public bool AutoStart { get; set; }                 // false
    public bool AllowExecutablePaste { get; set; }      // false（安全保护）
    public AppSettings Clone();                         // 深拷贝
}

public sealed class SettingsStore
{
    public SettingsStore(string filePath);
    public AppSettings Load();                          // 文件缺失/损坏 → 默认值；始终 Normalize；绝不抛
    public void Save(AppSettings settings);             // Normalize 后原子写（先写临时文件再替换）；会创建父目录
    public static AppSettings Normalize(AppSettings settings);
    // Normalize：Mode 仅接受 sender/receiver（否则 receiver）；ImageEncoding 仅 auto/png/jpeg（否则 auto）；
    // 数值夹到范围；ReceiverHotkey 空 → "Ctrl+Alt+V"；null 引用字段补齐；不修改入参？可返回新对象。
}

public static class BridgePaths
{
    public static string DataDirectory { get; }         // 环境变量 CLIPBOARD_BRIDGE_DATA 可覆盖；默认 %LOCALAPPDATA%\ClipboardBridge
    public static string SettingsPath { get; }          // DataDirectory\settings.json
    public static string ReceivedDirectory { get; }     // DataDirectory\Received
    public static string LogPath { get; }               // DataDirectory\logs\bridge.log
    public static void EnsureDirectories();
}
```

风险扩展名（`RiskyExtensions`，大小写不敏感）：`.exe .scr .com .pif .bat .cmd .ps1 .psm1 .vbs .vbe .js .jse .wsf .wsh .msi .msp .msu .lnk .hta .jar .reg .dll .cpl .scf .inf .url .docm .xlsm .pptm`。

## 3. Native 层契约

命名空间 `ClipboardBridge.Native`，工程引用 `System.Windows.Forms`（`<UseWindowsForms>true</UseWindowsForms>`），并引用 Core（如果不需要 Core 可以不引用；按签名不要引用 Core 也行）。可在 UI 线程（有 WinForms 消息循环）创建以下需要窗口的对象。

```csharp
public static class ClipboardSequence { public static uint Get(); } // GetClipboardSequenceNumber

public sealed class ClipboardWatcher : IDisposable
{
    public event EventHandler ClipboardChanged;  // 在创建它的消息循环线程触发；收到 WM_CLIPBOARDUPDATE
    public ClipboardWatcher();                    // 创建隐藏消息窗口并 AddClipboardFormatListener
    public void Dispose();                        // RemoveClipboardFormatListener + 销毁窗口
}

[Flags] public enum HotkeyModifiers { None = 0, Alt = 1, Control = 2, Shift = 4, Windows = 8 }

public sealed class HotkeyGesture : IEquatable<HotkeyGesture>
{
    public HotkeyModifiers Modifiers { get; }
    public System.Windows.Forms.Keys Key { get; }
    public HotkeyGesture(HotkeyModifiers modifiers, System.Windows.Forms.Keys key);
    public static HotkeyGesture Parse(string text);            // "Ctrl+Alt+V"；大小写/空白不敏感；至少一个修饰键；失败抛 FormatException
    public static bool TryParse(string text, out HotkeyGesture gesture);
    public override string ToString();                         // 固定顺序 "Ctrl+Alt+Shift+Win+Key"
    public override bool Equals(object obj); public override int GetHashCode();
}

public sealed class HotkeyPressedEventArgs : EventArgs { public int Id { get; } }

public sealed class HotkeyManager : IDisposable
{
    public event EventHandler<HotkeyPressedEventArgs> HotkeyPressed;
    public HotkeyManager();                                    // 隐藏消息窗口
    public bool TryRegister(int id, HotkeyGesture gesture);    // RegisterHotKey；失败返回 false（不抛，可记录 last error）；MOD_NOREPEAT
    public void Unregister(int id);
    public void UnregisterAll();
    public void Dispose();
}

public static class InputSimulator
{
    public static bool AreModifiersDown();                     // Ctrl/Alt/Shift/Win 任一物理按住（GetAsyncKeyState）
    public static IntPtr GetForegroundWindow();
    public static bool SendCtrlV();                            // SendInput 注入 Ctrl+V；四个事件全部成功才 true
}

public static class AutoStartManager
{
    public const string DefaultValueName = "ClipboardBridge";
    public static bool IsEnabled(string valueName = DefaultValueName);
    public static void SetEnabled(bool enabled, string executablePath, string valueName = DefaultValueName);
    // HKCU\Software\Microsoft\Windows\CurrentVersion\Run；值 = "\"exe\" --startup"；异常向上抛
}

public sealed class SingleInstance : IDisposable
{
    public SingleInstance(string mutexName);                   // 例如 @"Local\ClipboardBridge.SingleInstance"
    public bool IsFirstInstance { get; }
    public void Dispose();
}
```

要点：
- `ClipboardWatcher` / `HotkeyManager` 的隐藏窗口用 `System.Windows.Forms.NativeWindow`（CreateHandle + WndProc）或等价方式；必须是消息循环线程创建。不要用可见 Form，不能抢焦点、不能出现在任务栏。
- WM_CLIPBOARDUPDATE = 0x031D，WM_HOTKEY = 0x0312。
- Hotkey 解析支持：Ctrl/Control、Alt、Shift、Win/Windows + 最后一段按键名（A-Z、0-9、F1-F24 及其他 Keys 名，拒绝修饰键本身、拒绝无修饰键的组合）。
- 热键测试只能在有消息循环的 STA 线程里进行。
- `InputSimulator.SendCtrlV` 在 x64 下必须用正确的 `INPUT` 结构大小/union 布局。
- 不实现 UI 逻辑；不引用 Core 的业务类型。

## 4. App 层行为契约（ui-dev）

工程 `ClipboardBridge.App`：WinExe，net48，`<UseWindowsForms>true</UseWindowsForms>`，引用 Core + Native。入口 `[STAThread] static void Main(string[] args)`。

### 4.1 启动与单实例
- 使用 `new SingleInstance(@"Local\ClipboardBridge.SingleInstance")`。不是首个实例时：若 `args` 包含 `--startup` 则静默退出；否则 MessageBox 提示“剪贴桥已在运行（见系统托盘）”，然后退出。
- 加载设置（`BridgePaths.SettingsPath`），确保目录存在；不做主窗口。用 `Application.Run(new BridgeApplicationContext(...))`。
- 全局异常处理：`Application.ThreadException` / `AppDomain.UnhandledException` 写日志；不要因异常退出托盘。
- 启动后托盘气泡一句当前模式（2-3 秒）：发送端说明“复制图片/文件会自动打包成信封”，接收端说明“普通复制粘贴不变，按 <热键> 还原并粘贴”。
- 若设置 AutoStart=true，启动时确保注册表值与当前 exe 路径一致（exe 移动后自动修正）；失败只日志，不弹窗。

### 4.2 托盘（NotifyIcon）
- 唯一常驻界面；图标建议按模式区分（`Assets\sender.ico` / `receiver.ico`，嵌入资源；加载失败回退 `SystemIcons.Application`）；Text 简短含模式。
- 右键菜单（中文）：
  - `发送端（外网）`（勾选状态）
  - `接收端（内网）`（勾选状态）
  - 分隔线
  - `粘贴最近接收 (Ctrl+Alt+V)`（仅接收端且已有完整接收时启用；显示当前热键）
  - `打开接收目录`
  - `设置...`
  - 分隔线
  - `退出`
- 双击托盘图标打开设置。切换模式立即保存设置并更新图标/菜单/气泡；切换时取消进行中的分块发送。
- 托盘气泡统一用 `ShowBalloonTip`，标题“剪贴桥”。不要弹模态窗口（设置/单实例提示除外）。

### 4.3 全局热键
- **只在接收端模式注册**设置里的 `ReceiverHotkey`（固定 id=1）；切到发送端时立即 `Unregister`，切回接收端时重新尝试注册。发送端模式不占用任何全局热键（避免劫持 Office 等应用的 Ctrl+Alt+V）。
- 注册失败（被占用/非法）：记录日志。启动且模式=receiver 时：托盘气泡提示“热键注册失败，请在设置中更换”；程序仍以接收端运行（只是热键不可用，气泡会告知）。设置对话框保存新热键且当前为接收端：恢复旧热键并 MessageBox 报错，不应用任何新设置。从发送端切换到接收端时注册失败：MessageBox 提示并保持发送端模式（或切换但明确告知热键不可用，二选一，推荐前者并写日志）。发送端模式下修改接收热键只保存，不注册、不报错。
- 设置窗口中的热键捕获控件：只读 TextBox，按下组合键显示规范化字符串；要求至少含 Ctrl/Alt/Win 之一（不允许仅 Shift 或裸键，避免吞掉正常输入/大写字母）；允许 F1-F24 与修饰键组合。

### 4.4 剪贴板读写与“自己写入”的抑制（关键）
- 统一用 `System.Windows.Forms.Clipboard`（STA UI 线程）读写；所有写入带重试（例如 `Clipboard.SetDataObject(obj, true, 10, 50)`），捕获 `ExternalException`。
- 每次自己写剪贴板前后：置 `_writing=true`；成功后记录 `ClipboardSequence.Get()` 到 `_lastOwnSequence`；`_writing=false`。`ClipboardWatcher.ClipboardChanged` 回调中若 `_writing` 或当前 sequence == `_lastOwnSequence`，直接忽略（自己触发的通知）。外部任何一次新复制都会产生新 sequence（不等于 _lastOwnSequence），必须处理。
- 分块发送时每次写块都更新 `_lastOwnSequence`；若外部复制发生（sequence != 当前自有值），必须终止分块循环。
- 处理复制事件时读取剪贴板前等待/重试（如 40-60ms 定时器 + 最多 3 次重试），以避开源程序尚未释放剪贴板；写入信封前校验当前 sequence 仍等于读取时的 sequence，若已变化则放弃写入（用户又复制了别的内容）。
- 不修改纯文本复制（原样放过）。若用户复制的是我们的信封文本，也因为文本不自动处理而无害。

### 4.5 发送端行为
- 触发：剪贴板通知且当前模式=sender；判断内容优先级：文件列表 > 图片 > 其他。
  - **文件/文件夹**：若 `AutoPackFiles` 且剪贴板含 FileDrop 且非空 → 走文件打包。用 `Clipboard.GetFileDropList()`；检查 `GetTotalSizeBytes(paths)` ≤ `MaxAutoPackMegabytes` MB，超过则不改剪贴板并气泡“超过自动打包上限…”。`ArchiveHelper.PackPaths(paths)` 得到 zip payload；`Name` 来自 PackPaths。
  - **图片/截图**：若无文件、`AutoPackImages` 且 `Clipboard.ContainsImage()`，并且不属于“明显富文本/Office 内容” → `Clipboard.GetImage()` 得到 Bitmap；用 `ImageCodec.Encode(bitmap, 解析 ImageEncoding, JpegQuality, MaxImageDimension)`；若图片字节数 ≤ 上限。富格式判定（跳过自动打包，气泡提示“检测到富文本/Office 内容，已跳过自动打包”）：格式列表（`Clipboard.GetDataObject().GetFormats(false)`，忽略大小写）中存在 `Rich Text Format`、`Embed Source`、`Object Descriptor`、`Link Source`、`Link Source Descriptor`、`Ole Private Data`、`XML Spreadsheet`，或任一格式以 `Art::` 或 `Microsoft Office` 开头。注意：纯 `HTML Format` 不单独作为跳过条件（浏览器复制图片可能带 HTML），但若同时存在上述富格式则跳过。无图片/无文件则忽略（纯文本不打包）。
  - 其他/富文本：忽略，不改剪贴板，不打气泡（只有“本来要打包图片但被富格式跳过”时提示）。
- 打包：构造 `TransferPackage{Kind=Files 或 Image, Name, Payload}`；`parts = EnvelopeCodec.EncodeParts(pkg, settings.ChunkingEnabled ? settings.ChunkPayloadChars : 0)`。捕获所有异常：不改剪贴板，气泡“打包失败：…”，写日志。
- 写回剪贴板（追加信封文本并保留原格式，保证本机原生粘贴）：
  - 文件：新建 `DataObject`，`SetFileDropList(原文件列表)` + `SetText(part1, UnicodeText)`；调用 `Clipboard.SetDataObject(dataObject, true, ...)`。
  - 图片：新建 `DataObject`，`SetImage(原始 Bitmap)`（不是编码后的 JPEG，要保留原图质量/透明）+ `SetText(part1, UnicodeText)`；设置后 dispose 我们创建的临时对象（DataObject 持有 copy）。
  - 写入成功后 `_lastOwnSequence` 更新，气泡“已打包：<名称>，信封 xxx KB｜Ctrl+V 粘进跨网通道”（KB 以信封字符数或字节数展示均可，需说明）；写日志。
  - 若 `parts.Count > 1`（分块）：先写第 1 块，再用 WinForms Timer 每 `ChunkIntervalMs` 写下一块（同样保留原格式+对应块文本）；全部发完结束；期间外部复制（sequence 变化）立即终止循环；不显示每块气泡，只在开头气泡提示“分块发送 i/N”。每个块写入后都更新 `_lastOwnSequence`。若写某块失败则停止并气泡。
- 本机粘贴：因为保留了 FileDrop/Bitmap，资源管理器/Word 等仍走原生；不要尝试模拟按键。纯文本从不改写。

### 4.6 接收端行为
- 触发：剪贴板通知且当前模式=receiver，且剪贴板含文本，文本满足 `EnvelopeCodec.LooksLikeEnvelope`。若 `TryParse` 失败：气泡“信封损坏或通道截断：<error>”，写日志；不崩溃。解析成功：`EnvelopeAssembler.AddPart(part)`。
  - 重复块/重复完整信封：若该 Id 已成功处理过（保持一个已完成 Id 集合，限制长度），静默忽略，不重复气泡/落盘。
  - 未完成：写日志即可（可更新托盘菜单状态）；不气泡每块，避免刷屏。
  - 完成：进入“落盘”步骤。
- 落盘（按 Kind）：
  - Files：目录 `<ReceivedDirectory>\<Id>\`；若已存在先删除重建；`ArchiveHelper.ExtractToDirectory(payload, dir)` 得顶层路径列表。若为空 → 视为损坏，气泡错误。
  - Image：目录同上；名称取信封 Name（先做文件名清理：去掉路径分隔符和非法字符，空则默认 `image.<ext>`；防止 `..` 等），写入图片字节。
  - Text：文本内容（UTF-8 解码，失败则替换字符）保存在内存，不落盘（可选写 `<dir>\message.txt`）。
  - 保存 `CompletedTransfer`：Id、Kind、Name、Payload、StageDirectory、TopLevelPaths、EnvelopeText（当前剪贴板信封原文，若可用）、SizeBytes、CompletedAtUtc、ContainsExecutable（Files 时 = `ArchiveHelper.ContainsExecutableEntries(payload)`，其他 false）。保留最近 10 个（内存队列），并维护已完成 Id 集合（最多 64 个）。
  - 清理：启动/完成时可删除 `Received` 下早于 7 天的旧目录（不要删当前保留的），容忍失败。
  - 完成气泡：Files → `已收到 <Name>（<大小>）｜按 <热键> 粘贴`；Image → `已收到图片 <Name>（<大小>）｜按 <热键> 粘贴`；Text → `已收到文本（<大小>）｜按 <热键> 粘贴`。
- 全局热键 / 托盘“粘贴最近接收”：
  - 仅接收端生效。若无任何 CompletedTransfer：气泡“还没有收到可还原的外网数据”。
  - 选择最近完成的 transfer（不再关心当前剪贴板是哪个）。若 `ContainsExecutable && !settings.AllowExecutablePaste`：不设置剪贴板、不模拟按键，气泡“收到含可执行文件的文件包，已还原到接收目录，未自动粘贴。可在托盘「打开接收目录」中处理。”，记日志。
  - 记录当前前台窗口 hwnd（`InputSimulator.GetForegroundWindow()`）与当前剪贴板文本（若看起来是信封，作为 `_restoreEnvelopeText`）。构造原生剪贴板内容：
    - Files：`DataObject.SetFileDropList(new StringCollection(topLevelPaths))`，`Clipboard.SetDataObject(obj, true, 10, 50)`。
    - Image：从 staging 文件/字节加载 Bitmap（用 MemoryStream + new Bitmap(stream)，克隆成独立 Bitmap 后 dispose 原对象/流），`DataObject.SetImage(bitmap)` 写剪贴板。
    - Text：`DataObject.SetText(text, UnicodeText)`。
    写入成功记录 `_lastOwnSequence`；失败气泡错误并返回。
  - 等待快捷键按键释放：用 WinForms Timer（约 25ms）轮询 `InputSimulator.AreModifiersDown()`；释放且前台窗口未变（仍等于记录 hwnd）→ `InputSimulator.SendCtrlV()`；总超时约 1500ms 或前台窗口改变 → 不注入，气泡“已还原到剪贴板，请按 Ctrl+V 粘贴”。
  - 注入后延迟约 800ms：若 `settings.RestoreClipboardAfterPaste` 且当前 sequence 仍等于本次写原生内容后的 sequence（说明剪贴板没被别的程序改过）且 `_restoreEnvelopeText` 非空 → 用 `Clipboard.SetText` 把信封文本恢复回剪贴板（同样更新 `_lastOwnSequence`）。若恢复失败只记日志。
  - 无论注入成功与否，CompletedTransfer 保留可重复使用（可多次按热键）。
  - 注意：用户自己按 Ctrl+V 时按契约保持原生，不做拦截/转换。
- 模式切换：切到 sender 时取消接收端待注入定时器（如果在等待），不清理最近接收记录；切到 receiver 时恢复正常。切到 sender 时若“粘贴最近接收”菜单禁用。

### 4.7 设置窗口（SettingsForm）
- 非主窗口，仅托盘菜单/双击打开；`ShowDialog`；中文；字体默认或 Microsoft YaHei UI 9pt；不要 Designer 文件，手写布局即可（TableLayoutPanel/FlowLayoutPanel）。
- 控件（保存到 AppSettings）：
  1. 模式：RadioButton `发送端（外网）` / `接收端（内网）`（默认当前）。
  2. 发送端自动打包：CheckBox `文件/文件夹`（AutoPackFiles）、`图片/截图`（AutoPackImages）；说明纯文本保持原生。
  3. 图片：ComboBox `自动（无透明转 JPEG）` / `PNG（无损）` / `JPEG` → auto/png/jpeg；NumericUpDown `JPEG 质量` 40-100；NumericUpDown `最大边（像素，0=原始）` 0-16384（步长 64 或 128）。
  4. NumericUpDown `自动打包上限（MB）` 1-100。
  5. 高级/分块：CheckBox `分块发送（仅当跨网通道自动同步剪贴板时启用）`；NumericUpDown `每块字符数` 10000-5000000（步长 10000）；NumericUpDown `块间隔（毫秒）` 200-5000（步长 100）。说明默认不分块，单条信封适用手动粘贴文本通道。
  6. 接收端：热键捕获控件（初始值 ReceiverHotkey）+ 说明“普通 Ctrl+C / Ctrl+V 保持不变”；CheckBox `还原粘贴后恢复原剪贴板内容`（RestoreClipboardAfterPaste）；CheckBox `允许自动粘贴可执行文件（不推荐）`（AllowExecutablePaste）。
  7. 通用：CheckBox `开机自动启动`（AutoStart）。
  8. 底部显示数据目录（`BridgePaths.ReceivedDirectory`），按钮 `打开接收目录`。
  9. 按钮 `恢复默认`（只重置表单为默认 AppSettings，不直接关闭）、`确定`、`取消`。
- 确定：先校验热键（`HotkeyGesture.TryParse` 且含 Ctrl/Alt/Win），不通过 MessageBox + 保持窗口打开；随后 `DialogResult=OK`，由 ApplicationContext 应用设置（保存、热键重注册、开机启动注册表、AutoStart 失败只提示气泡/日志）；若热键注册失败，ApplicationContext 拒绝应用并弹 MessageBox，恢复旧热键与旧设置。表单返回新 `AppSettings`（Clone 后修改），不要直接改运行中的引用。
- 取消/关闭：不应用任何更改。

### 4.8 设置/路径/日志
- 持久化：`SettingsStore(BridgePaths.SettingsPath)`；每次模式切换/设置确定立即 Save。
- 日志：`BridgePaths.LogPath`；线程安全 append；单文件超过约 2MB 时滚动为 `bridge.old.log`（最多保留 1 个旧文件）；所有事件处理异常、打包/解码错误、热键注册失败、启动/模式切换/打包/接收/粘贴结果均记录，但不要记录文件内容/正文（隐私）。托盘菜单不要求“打开日志”（可省略）。
- 程序图标/资源：`Assets\app.ico`（exe 图标）、`Assets\sender.ico`、`Assets\receiver.ico`（嵌入资源，供托盘）；csproj 设 `<ApplicationIcon>Assets\app.ico</ApplicationIcon>`。若图标加载失败必须有 `SystemIcons.Application` 回退，不能崩溃。
- 清单：`app.manifest`（asInvoker，dpiAware PerMonitorV2/true，支持 Win10/11，不要求管理员）。
- 应用不自动提权；不修改系统代理/安全软件。

## 5. Core 测试（core-dev）
工程 `tests/ClipboardBridge.Core.Tests`（控制台 exe，引用 Core）。自写最小断言框架，输出每条 PASS/FAIL、末尾汇总，失败时 `Environment.Exit(1)`。至少覆盖：
- 文本/图片/文件包编码-解码往返；Unicode 名称/内容；空名称；单块与多块（乱序、重复、缺块、交错 Id）。
- 通道容错：在信封中插入 `\r\n`/空格后仍可解析；前后多余文本/尾随垃圾 → 失败。
- 篡改 D/SM/ID/索引、截断、非法 base64url、未知前缀、超限 → `TryParse` 失败或 `AddPart` 抛异常且不崩溃。
- zip：多文件/嵌套目录/空目录/重名顶层/Unicode 名；zip-slip（`../` 或绝对路径条目）必须拒绝；`ContainsExecutableEntries` 对 `.exe`/`.lnk`/`.docm` 与嵌套的大小写判断；`ExtractToDirectory` 返回的顶层路径正确；解压覆盖；`GetTotalSizeBytes`。
- ImageCodec：不透明位图 Auto→jpg；透明位图 Auto→png；显式 png/jpeg；maxDimension 等比缩放；JPEG 透明图白底；`BuildImageName` 格式；`HasTransparentPixels`。
- SettingsStore：缺失文件默认值；保存/读取往返；损坏 JSON 回退默认；Normalize 边界；Clone 深拷贝；BridgePaths 环境变量覆盖（测试前设置环境变量，测完清理）。

## 6. Native 测试（native-dev）
工程 `tests/ClipboardBridge.Native.Tests`（控制台 exe，`[STAThread]`，引用 Native；可引用 System.Windows.Forms/WinForms 启用）。自写断言，输出 PASS/FAIL，失败退出码 1。至少覆盖：
- `HotkeyGesture` 解析/ToString/Equals：`Ctrl+Alt+V`、`ctrl + shift + f12`、`Win+Shift+A`；非法：空、`V`、`Shift+V`（仅 Shift 应允许解析但 UI 禁止？——按契约 Parse 只要求至少一个修饰键，仅 Shift 可解析；非法示例：`Ctrl+`、`Ctrl+Nope`、`Control+Control`、无键）。→ 注意：仅 Shift 是否解析由 native 决定：**contract：Parse 允许仅 Shift 的任意修饰键组合**，UI 层限制至少 Ctrl/Alt/Win；测试据此。
- ClipboardWatcher：在 STA + `Application.DoEvents()` 循环中设置剪贴板文本，事件应在超时内触发；Dispose 后不再触发/不崩溃。测试结束恢复剪贴板原文本（尽量）。
- ClipboardSequence 在 SetClipboard 后变化。
- HotkeyManager：注册一个不常用组合（如 `Ctrl+Alt+Shift+F11`）返回 true；重复注册同 id 应替换/不抛；Unregister 后释放；若系统已被占用导致 false，应可接受并说明（测试环境一般独占）。不要向系统发送模拟按键。
- AutoStartManager：IsEnabled/SetEnabled 测试用独立 valueName（如 `ClipboardBridge.Test.<guid>`）并在 finally 删除，不要动真实启动项。
- SingleInstance：同名第二个实例 IsFirstInstance=false；Dispose 后重新创建可为 true。
- `InputSimulator.AreModifiersDown()` 能调用不抛；`GetForegroundWindow()` 非空（测试环境有桌面）。`SendCtrlV` 不在单元测试里盲发（由 QA 做端到端验证）。

## 7. Lead 集成 / QA
- lead：解决方案、构建脚本、最终 exe、README、Git、合并冲突处理与验收。
- qa：在 dev 完成后做独立审查与端到端验证（真实启动 app，验证发送端复制文件/截图自动生成信封、本机粘贴仍原生、接收端信封累积、热键还原并注入粘贴、设置持久化、无焦点窗口、单实例、双模式切换、失败路径）。QA 可以新增测试（`tests/ClipboardBridge.QA/`、`qa/`），发现明确 bug 可直接修复（修改时必须遵守本契约并告知 lead）。

## 8. 重要实现提醒
- 目标 net48 上 `Clipboard.SetDataObject` 只有 `SetDataObject(object, bool)` 与 `(object, bool, int, int)`；`DataObject` 可用 `SetFileDropList(StringCollection)`、`SetImage(Image)`、`SetText(string, TextDataFormat)`。`Clipboard.GetFileDropList()` 返回 `StringCollection`。
- `Clipboard.GetImage()` 返回的是副本 Bitmap，用完 dispose（我们传给 ImageCodec 后）。
- 设定 `[STAThread]`，避免后台线程碰 `Clipboard`。任何跨线程 UI 更新（气泡/菜单）都回到 UI 线程。
- .NET Framework 计时器用 `System.Windows.Forms.Timer`（UI 线程）或 `System.Threading.Timer` 后 marshal；不要在后台线程直接操作 WinForms 控件。
- 生成错误/异常日志时绝对不能记录剪贴板正文或文件内容，只记类型/大小/名称。
