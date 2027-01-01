# C# 协议 Golden Vectors 与旧→新互操作校验（W1）

> 状态：生成器、夹具、旧 C# 校验器已完成并本地实测；Rust 端消费测试已落地于 `desktop/src-tauri/crates/clip-core/tests/golden.rs`，**2027-01-01 Windows 本地 4/4 通过，Rust 实际输出经旧 C# 校验器 19/19 通过**。macOS 上 `cargo test -p clip-core` 已在 [GitHub Actions run 53074235711](https://github.com/jingzhiz/clipboard-tool/actions/runs/53074235711) 的 macOS job 通过（记录见 [`evidence/ci-run-2027-01-01.txt`](evidence/ci-run-2027-01-01.txt)）。
> 基线：`main` / `c08e8886f19276d8e43aada70a337ee0a1342381`。未改动 `src/ClipboardBridge.Core` 的源码，也未为生成夹具注入 deterministic ID。

本文件回答三件事：夹具在哪里、字段代表什么、怎样让旧 C# 验证 Rust 真实输出的信封。

## 1. 交付物与运行方式

| 位置 | 内容 |
|---|---|
| `qa/golden/ClipboardBridge.Golden.csproj` | .NET 8 控制台工程，链接旧 Core 的 `Models.cs`、`EnvelopeCodec.cs`、`EnvelopeAssembler.cs`（设置类仅链接备用）；不下载 NuGet 包 |
| `qa/golden/GoldenGenerator.cs` | 调用旧 C# `EncodeParts` / `TryParse` / `AddPart` 生成期望；不是协议的第二套实现 |
| `qa/golden/GoldenVerifier.cs` | 只接收 Rust 导出的值，用旧 C# 重建信封并组装、比对 kind/name/payload |
| `qa/golden/GoldenModels.cs`、`Program.cs` | JSON DTO、CLI、自检 |
| `qa/golden/generated/*.json` | 源副本（与 core fixtures 逐字节相同） |
| `desktop/src-tauri/crates/clip-core/tests/fixtures/*.json` | Rust 测试直接读取的夹具副本 |

从仓库根执行（本机 SDK 路径示例；在 PATH 中有 `dotnet` 时直接替换命令名即可）：

```powershell
$dotnet = "$env:LOCALAPPDATA\Microsoft\dotnet\dotnet.exe"
& $dotnet build qa\golden\ClipboardBridge.Golden.csproj -c Release
& $dotnet qa\golden\bin\Release\net8.0\ClipboardBridge.Golden.dll self-check
& $dotnet qa\golden\bin\Release\net8.0\ClipboardBridge.Golden.dll generate
```

也可 `dotnet run --project qa/golden -c Release -- <generate|self-check|verify|verify-parts>`。`generate` 默认同时写入上表两个目录；`--out DIR`、`--mirror DIR`、`--no-mirror` 可覆盖。`bin/`、`obj/` 已被仓库忽略，不必提交。

**运行时事实**：实际执行环境为 `.NET 8.0.34`（Windows 11），工具链接旧 Core **源码**在 net8.0 运行，并非启动旧 WinForms 进程或调用 net48 可执行文件。因此 `D` 中的 gzip 字节是 .NET 8 的实产结果；协议字段逻辑来自旧源码。gzip 是标准格式，但旧 net48 实机与 Tauri 的互发仍列入 Windows 手工联调，不拿本夹具替代。

## 2. 本次实际产出

`self-check` 与 `generate` 的退出码均为 0，输出：

```text
self-check OK
  encode: 19 cases / 151 parts
  parse:  108 cases (26 accepted, 82 rejected) + 9 lookalike
  assemble: 44 cases / 326 steps
  compatibilityClass: 6 documented deviation cases
  verifier: exports 19/19; negative controls rejected
OK: encode=19, parse=108, lookalike=9, assemble=44 (326 steps)
```

`manifest.json` 记录旧 Core 源路径及 SHA-256、运行时、UTC 生成时间、每个夹具的字节数/哈希/条目数。`generated/` 与 core fixtures 的四个文件哈希一致。

## 3. 夹具契约

所有顶层夹具都有 `schema`、`description`、`provenance`、`cases`。C# 属性按 camelCase 序列化，中文不转义。**ID 每次生成随机，不要按整串信封相等断言，也不要按文件哈希判断“语义应该没变”**；应比较字段值、payload 字节和数量。各文件按类别列在下面。

### 3.1 `encode_cases.json`（`clipboardbridge.golden.encode.v1`）

每一例是一次旧 C# 编码的**输入 + 固定实产输出**：

| 字段 | 含义 |
|---|---|
| `id`、`description` | 用例标识和中文说明 |
| `kind` | 单字符 `F`（文件/文件夹归档载荷）/`I`（图片载荷）/`T`（文本载荷） |
| `name` | 包名；可为空串（空 `NM=` 合法，不等于缺少字段）；含 NUL、斜杠、超长 UTF-8 的名字只在协议元数据层使用，不可直接当文件路径 |
| `payloadBase64` | **原始 payload 的标准 Base64**（不是 base64url，也不是 gzip 字节）；可能为空 |
| `payloadSha256`、`payloadLength` | 原始 payload 的 SHA-256、字节数 |
| `thresholdChars`、`maxPayloadChars` | 传给 `EncodeParts(package, thresholdChars, maxPayloadChars)` 的原值；`0` 表示该参数未启用 |
| `encodedDataChars` | 旧 C# 运行时 gzip+base64url 后整段 `D` 的字符数（非 Rust 保证值） |
| `singleEnvelopeChars` | 仅阈值组记录完整单块信封长度 `L`（含头），供解释边界 |
| `parts` | C# 实产完整信封数组，**固定 ID、固定 gzip 字节**；是 Rust 解码/组装测试的输入与期望 |
| `expectedAssembledPayloadSha256` | 期望组装结果哈希，与 `payloadSha256` 相同，便于直接断言 |

覆盖的 19 例：

- 文本：小 ASCII、多语言（中文/emoji/CRLF/Tab）、**空 payload**、重复文本高压缩比（9472 B→D 170 字符）。
- 文件载荷：随机 4 KiB、全零 8 KiB、空文件名、`资料 包（终版）📦.zip`、90 个汉字+emoji+空格超长名、`a/b\c:d\0..\t.txt` 元数据字符；名字覆盖 ASCII、中文、emoji、空格、超长、空、特殊字符。
- 图片：真实 **1×1 RGBA 透明 PNG（70 B）**、真实 **1×1 RGB JPEG（631 B）**。
- 阈值组（同一 128 B 随机载荷，`D=202` 字符，完整单块 `L=349`）：`base-single`（单块）、`equal`（threshold=349，max=64→仍单块）、`plus-one`（350→单块）、`minus-one`（348→分块，实际 4 块）、`force-two-max-covers-data`（348，max=202=D.Length→C# 把 max 降为 `D.Length/2=101`→2 块）、`two-parts-explicit-max`（1，max=101→2 块）。这里特意选 `D` 为偶数，因此旧源码的 `/2` 取整确实得两块；奇数 `D` 时同一分支可能得 3 块，不应误以为协议承诺永远 2 块。
- 块数上限：`enc.multi.n128-max` 用 169 B 随机 payload 搜索到 `D=256`，threshold=1、max=2，**实产 128 块**；未截断任何输出。

不是“Rust 编码器必须逐字符产出这些 `parts`”。Rust 的 gzip 压缩实现/版本可产生不同 `D` 长度；固定向量用于证明 Rust 能解旧端，Rust 编码器正确性用协议不变量、Rust 自身往返、以及第 4 节旧 C# 校验器证明。

### 3.2 `parse_cases.json`（`clipboardbridge.golden.parse.v1`）

`cases[]`：`id`、`description`、`text`（可为 JSON `null`）、`expect`、可选 `compatibilityClass`。

- `expect.accepted=true`：`expect.part` 是旧 C# 解析后的字段值：`id`、`partIndex`、`partTotal`、`kind`、`name`、`nameBytes`、`payloadHash`、`originalSize`、`data`。Rust 应逐字段相等（`data` 是 `D` 原串，不是解码后的字节）。
- `expect.accepted=false`：`expect.error` 是旧 C# 返回的错误文本，**只用于定位，不作逐字对比**。
- `lookalikeCases[]`：`id`、`text`、`expectedLooksLikeEnvelope`、`description`。这是候选检测，不是完整解析：例如只有 `@@XCB1|` 或截断字段时旧 C# 仍返回 `true`；错误版本、小写、前缀前有文字等返回 `false`。

分布：26 accepted = 19 个编码例的首块 + 7 个额外接受例（含首尾/内部空白被清除、带空白 PNG、多块第 2 块，以及 3 个宽松/分层差异例）；82 rejected 覆盖 null/空、前缀/版本/大小写、尾随垃圾、缺字段（9 种）、改序/重复/未知字段/空 token/缺等号、ID/SM 格式、P/N/T/Z/SZ/名称边界、D 的字母表错误与空值。9 个 lookalike 中 2 个为 `true`、7 个为 `false`。

`N=129` 在 `TryParse` 即被拒绝；它同时列在 `parse_cases` 和 `assemble.limit.total-129`，避免误认为 Rust 必须把非法块交给累加器才报错。

### 3.3 `assemble_cases.json`（`clipboardbridge.golden.assemble.v1`）

每例：`id`、`description`、可选 `sourceEncodeId`、可选 `compatibilityClass`/`compatibilityNote`、`steps[]`、`finalSessionCount`。每个 step 有 `label`、`text`（完整信封）、`expect`：

- `expect.parseAccepted=false`：仅验证解析拒绝，不需要调用 `AddPart`；`parseError` 为参考文案。
- `expect.parseAccepted=true` 且 `expect.addOutcome="ok"`：与 `expect.result` 对比：`id`、`complete`、`duplicatePart`、`receivedParts`、`totalParts`，完成时比较 `package.kind/name/payloadBase64/payloadSha256/payloadLength`。
- `expect.parseAccepted=true` 且 `expect.addOutcome="exception"`：Rust 应返回错误（panic 不算通过）；`exceptionType`、`message` 是旧 C# 诊断信息，只作定位，不要求跨语言逐字相同。
- `finalSessionCount`：整串步骤结束后的旧 C# `SessionCount`；`ok` 步的结果按顺序累计，异常是否清会话同时由后续步骤和该值体现。

44 例/326 步包括：

- 19 个编码例按原顺序完整组装（含 128 块）。
- 顺序/重复/多 ID：两块逆序（2→1）；完成前重复槽 1（`duplicatePart=true`、计数不增）；乱序 2→2→1；完成后重发单块会新建会话；完整重放 [1,2,1,2] 两次都完成；单块重发两次都完成；两个不同 ID 交错到达各自独立累计；N=128 全部逆序补齐。
- 冲突：3 块以上会话未完成时，同 `P` 槽不同 `D` 抛错并清除该 ID 会话（随后合法 `P2` 可重新开新会话，`finalSessionCount=1`）；`T/NM/SM/SZ/N` 分别与已有会话不一致，5 例均抛错且 `finalSessionCount=0`。
- 数据失败：单块 `D=A`（%4==1）；非 gzip 数据；翻转 gzip 体中段字节；两块各自字母表合法但拼接后长度 %4==1；`SZ` 声明 2048（实际解压 4096，超声明立即失败）；`SZ` 声明 4196（实际 4096，大小不一致）；`SM` 与 payload 不符。失败后会话计数为 0（多块例在最后补齐失败后清除）。
- 宽松差异：详见第 5 节，带 `compatibilityClass` 的 6 个用例及 C# 实测结果。

### 3.4 `manifest.json`

`schema=clipboardbridge.golden.manifest.v1`，包含 `files[]`（name/schemaVersion/cases/bytes/sha256）、`counts`（`encodeCases`、`encodeParts`、`parseCases`、`parseAccepted`、`parseRejected`、`parseLookalikeCases`、`assembleCases`、`assembleSteps`、`compatibilityClassCases`）、`compatibilityNotes`、`coverageNotes`、`sourceCommit`、`runtime`。夹具不对 manifest 自身的哈希做自引用。

## 4. 旧 C# 校验 Rust 输出

`GoldenVerifier` **不调用 C# 编码器**。它把 Rust 输出的 `parts` 逐条送进旧 `EnvelopeCodec.TryParse` 和 `EnvelopeAssembler.AddPart`，检查最终 `Complete`、kind/name、原始字节、残留会话数。

### 4.1 批量 JSON：`verify`

```powershell
& $dotnet qa\golden\bin\Release\net8.0\ClipboardBridge.Golden.dll verify <FILE>
# 也接受 "-" 或省略 FILE 从 stdin 读 UTF-8 JSON
```

输入格式：

```json
{
  "exports": [
    {
      "id": "enc.text.small-ascii",
      "kind": "T",
      "name": "",
      "payloadBase64": "aGVsbG8sIGNsaXBib2FyZCBicmlkZ2UK",
      "parts": ["@@XCB1|ID=…|P=1|N=1|T=T|NM=|SM=…|SZ=…|Z=G|D=…"]
    }
  ]
}
```

（示例里的 `parts` 是占位，必须替换为真实信封。）顶层还可以直接是数组，或 `{"cases":[...]}` / `{"items":[...]}`，或单条带 `parts` 的对象。每项：

- `kind` 必填：`F|I|T`（也容忍大小写及 `Files/Image/Text` 名称）。
- `name` 可省略，默认空串；有名字时必须逐字符相等。
- `payloadBase64`（推荐，任意字节）或 `payloadText`（按 UTF-8 编码）二选一，必填。
- `parts`：完整信封字符串数组，按 Rust 输出顺序传入；乱序也可，由 `P` 槽位重组。`id` 可选，仅日志标签。

退出码：`0` 全部通过；`2` 至少一条失败（stderr 逐条 `FAIL [...]`）；`1` 用法/内部错误。对每条失败均会继续检查后续项。输出里的 `payloadBytes` 不参与校验，不要用它替代 `payloadBase64`。

### 4.2 单组信封：`verify-parts`

```powershell
& $dotnet qa\golden\bin\Release\net8.0\ClipboardBridge.Golden.dll verify-parts out.txt `
  --kind F --name "资料 包（终版）📦.zip" --payload-base64 "<原始 payload 的标准 base64>"
# payload 为文本时用 --payload-text "..."；FILE 省略/"-" 读 stdin；FILE 可为每行一条，或 JSON 字符串数组
```

会打印通过/失败、块数，退出码同上。多块按行输入；`verify` 与 `verify-parts` 共享同一校验实现。

### 4.3 建议的 Rust 测试消费方式

1. 用 `serde_json` / `base64` 读取同 crate `tests/fixtures`（编译期 `include_str!` 或 `CARGO_MANIFEST_DIR`），不要复制到别处手工维护。
2. **Rust 解码器**：对 `encode_cases` 每例，Rust 解析每个 `parts[i]`；组包后断言 `kind/name/payload bytes` 与 fixture 的 `kind/name/payloadBase64` 一致，ID 一致，`payloadSha256` 一致；若有分块，校验 `P` 为 1..N 且 D 字符数不超过 `maxPayloadChars`（当参数>0 时）。也可把 `parts` 逆序喂给 Rust assembler，验证完整性与容忍度。
3. **Rust 解析器**：直接逐例喂 `parse_cases`；`accepted` 必相符，接受时字段逐个比较；`error` 文案不比较。`lookalikeCases` 单独测候选检测。
4. **Rust 累加器**：按 `assemble_cases` 顺序逐 step；核对 `ReceivedParts/TotalParts`、完成后 `Package` 和总 `SessionCount`；异常步只用 `Result::Err` 判定，不比较旧 C# 中文错误文案。重复、冲突、完成后重放等语义按 fixture 实现。
5. **Rust 编码器**：把 `payloadBase64/kind/name/thresholdChars/maxPayloadChars` 当输入语料。**不要**直接拿 C# 的 `encodedDataChars`、`singleEnvelopeChars`、`parts.Count` 断言 Rust 编码器（gzip 字节长度可能不同）。阈值边界测试先让 Rust 生成自己的单块信封并量其长度 `L_rust`，再把 threshold 设为 `L_rust-1 / L_rust / L_rust+1` 验证；固定 C# 的 `L=349` 只证明旧 C# 行为且供解码器使用。
6. **真正跨语言验证**：Rust 测试把每例输出成上面 `exports` JSON，保存到临时文件或 stdout；用本工具 `verify`。每例应单独知道自身的 `kind/name/原始 payload bytes`（不要把期望值误填成 Rust 自己的输出）；成功则旧 C# 确实可解。`verify-parts` 适合调试一组。

## 5. 已记录的宽松差异与本轮实测发现

以下 6 例带 `compatibilityClass="csharp_accepts_strict_rust_may_reject"`，表示**旧 C# 实际接受，而更严格的 Rust 实现可以合法拒绝**。这些不应算作 Rust 解码器“不能兼容正常旧端”的失败；但必须被有意识地记录/在 Rust 测试中允许两种策略（最好记录选择与理由，避免静默跳过）。

| 用例 ID | 旧 C# 实测 | Rust 严格实现的建议处理 |
|---|---|---|
| `parse.valid.data-noncanonical-tail`（`D=AA`） | TryParse 接受（只查字母表） | 可在解析阶段以非规范 base64url 拒绝；若 Rust 解析器不求值则应接受，留到组装再拒绝 |
| `parse.valid.data-length-mod4-one-deferred`（`D=A`） | TryParse 接受 | 严格解码器可提前拒绝，也可保留 C# 的分层在组装时拒绝；两者需显式选一 |
| `parse.valid.name-noncanonical-tail`（`NM=AB`） | TryParse 接受，宽松解码名字为含 NUL 的一字节串 | 严格 UTF-8/base64url 解析可拒绝；正常名字不触发 |
| `assemble.data.base64-noncanonical-tail-bits` | 只改末字符未使用低位比特，解码字节相同；AddPart **完成** | 严格 base64url 可拒绝；正常规范编码不触发 |
| `assemble.data.gzip-trailing-bytes` | 合法 gzip 后接 4 个垃圾字节，GZipStream 忽略尾随数据并**完成** | 严格 gzip 可拒绝 |
| `assemble.data.gzip-truncated-trailer` | 截掉最后 4 字节（缺 ISIZE）仍**完成** | 严格 gzip 通常报 EOF；可拒绝。注意这是本轮实测意外发现，不是猜测 |

对比：`assemble.data.gzip-corrupt-body`（翻体中段字节）、`gzip-invalid`（非 gzip）旧 C# 均抛 `EnvelopeFormatException`；正常合法向量（包括所有编码例、N=128 逆序、同槽冲突、5 类元数据冲突、zip 炸弹声明显小、大小/哈希不符、%4==1）没有兼容豁免。

此外，`exceptionType/message/parseError`、全部 `error` 文案都属于诊断信息；旧 C# 这里几乎统一 `EnvelopeFormatException`，Rust 可用不同错误类型。诊断文本不应进入快照断言。

### 5.1 Rust 实际选择与本次实测（2027-01-01）

- `tests/golden.rs` 直接读取同 crate 的 `tests/fixtures/*.json`（与 `qa/golden/generated/` 同哈希），四个测试分别覆盖解析、候选识别、编码往返/旧块解码、累加器 326 步。
- 解析：C# 接受 26 例、拒绝 82 例；Rust 接受其中 25 例，唯一严格拒绝 `parse.valid.name-noncanonical-tail`（`NM=AB` 尾比特非规范）。`data-noncanonical-tail` 与 `data-length-mod4-one-deferred` 在 `try_parse` 层接受，留给累加器的严格 base64url 解码拒绝（与旧实现的分层一致）。
- 组装：44 例 / 326 步中，13 个旧 C# 异常步 Rust 也判错；3 个兼容类例 Rust 严格拒绝：`assemble.data.base64-noncanonical-tail-bits`、`assemble.data.gzip-trailing-bytes`、`assemble.data.gzip-truncated-trailer`。这些输入不是规范旧端会生成的正常信封；记录为有意的安全收紧，不修改夹具期望。
- 编码：Rust 读取全部 19 个旧 C# 编码例的全部块（总计 151 块，含 N=128），正序与逆序组装均还原原 payload；Rust 自己的编码器也在同一语料上逐例往返并通过严格解码。另将 Rust 实测输出写到临时 `exports`，交给旧 `ClipboardBridge.Golden` 的 `verify`：**19/19 通过**。
- Rust 断言刻意不比较 gzip 压缩字节数/块数，只比较语义；详细说明见 `desktop/src-tauri/crates/clip-core/tests/golden.rs` 顶部注释。

## 6. 已做验证与未做事项

已实测（C# 工具，命令行）：

- `build -c Release`：0 warning / 0 error。
- `self-check`：JSON 往返条目数一致；把 19 个编码结果组成 `exports` 给 `verify` 入口，19/19 通过；对每个编码例直接调用 `VerifyParts` 均通过；错误 payload、错误 name、坏 JSON、附加非法字符的篡改信封全部判失败。
- `verify` 从文件与 stdin 各跑一次 19/19；`verify-parts` 用中文/emoji/空格文件名通过；两块逆序输入通过（顺序无关）；错误 payload 和篡改 manifest 返回退出码 2。
- `generated/` 与 core fixtures 的 4 个 JSON 哈希相同。

已实测（Rust `clip-core`，2027-01-01 Windows 本地）：

- `cargo test -p clip-core --offline`：`tests/golden.rs` 4 passed / 0 failed；库内单测 86 passed / 0 failed。上面的解析/组装严格差异均逐项断言，不是跳过。
- 用临时导出文件 `exports` 交给旧 C# 校验器 `verify`：`OK: 19/19 个 Rust 输出通过旧 C# 解码、组装、kind/name/payload 比对`。

未做/不在本工具范围：

- 未生成设置迁移 golden（本轮协议 W1；设置单测/Windows 升级由测试计划其它项覆盖）。
- 未放真实 128 MiB 大信封（仓库/内存成本）；128 MiB 上限用 SZ 解析边界与 4 KiB 伪造声明测试，不能替代上层大文件 E2E。
- 不覆盖图片重编码/透明通道、剪贴板、落盘、会话跨重启、UI；这些属于平台层与应用层测试。
- 本工具使用 .NET 8 链接旧源码，未验证旧 net48 可执行文件实际跑动；见第 1 节说明。

## 7. 重新生成规则

- 夹具是生成物，不手改已提交 JSON；改协议覆盖就改 `GoldenGenerator.cs`，重跑 `self-check` 和 `generate`，把 core fixtures 与 `generated/` 一并更新。
- 旧 C# Core 源码若改变，更新 `GoldenGenerator.SourceCommit` 并重新生成；`manifest.json` 的源码哈希能发现遗漏。当前生成器故意**不用 deterministic ID**，因为那需要改动旧实现；因此每次生成的 JSON 整文件哈希会变，评审看 `counts`、用例说明与关键语义即可，测试不要依赖固定 ID。
- `generate` 会覆盖两个目标目录的四个 JSON，并清理目标目录中不属于本工具的旧 `*.json`；不要手写额外 JSON 放进这两个目录。
