# 协议 Golden 向量与兼容性回归（冻结夹具）

> 状态（2027-01-01，V2-only 仓库清理后）：夹具与 Rust 回归测试保留；**旧 C# 生成器/校验器已从当前代码树移除**，因此历史跨语言校验结果不能在本仓库原地重跑。Rust 侧 `desktop/src-tauri/crates/clip-core/tests/golden.rs` 的 4 个集成测试仍随 `cargo test -p clip-core` 执行；GitHub Actions 的 macOS job 此前也已通过（[`evidence/ci-run-2027-01-01.txt`](evidence/ci-run-2027-01-01.txt)）。

## 1. 交付物与现状

| 位置 | 内容 |
|---|---|
| `desktop/src-tauri/crates/clip-core/tests/fixtures/*.json` | **冻结的协议向量**（`encode_cases.json`、`parse_cases.json`、`assemble_cases.json`、`manifest.json`），Rust 测试直接读取 |
| `desktop/src-tauri/crates/clip-core/tests/golden.rs` | 唯一的 golden 消费实现：验证 Rust 解析、候选识别、编码往返/旧块解码、累加器状态机 |
| `desktop/src-tauri/crates/clip-core/examples/qa_oracle.rs` | 当前 E2E 使用的 V2 协议适配器（`encode` / `pack-encode` / `inspect`）；它调用同一个 `clip-core`，用于真实桌面往返自检，不是独立 oracle |

**来源**：夹具由 1.0.0 旧 C# Core 在 2026-12-30 生成（旧源码基线 `c08e8886f19276d8e43aada70a337ee0a1342381`，.NET 8 链接旧源码执行），`manifest.json` 记录了旧源码哈希、运行时、生成时间与各文件条目数/哈希。Rust 与旧实现按同一 `@@XCB1|` 信封协议互通，但 Rust 对若干畸形输入采用更严格的安全策略（见 §5）。

**清理说明**：当时的 .NET 生成/校验工具位于 `qa/golden/`，用于生成向量及把 Rust 编码输出交给旧 C# 校验；本次仓库整理已将旧 C# 源码、测试、发布二进制、旧 QA 工具与重复的 `qa/golden/generated/` 副本一并移除，只保留 Rust 测试所需的冻结 JSON。历史实现与工具可在 Git 历史（清理前提交 `0c7c23e` 及更早）查阅。**不要为了省事手改冻结 JSON 让测试通过**；若未来需要新增协议向量，应新增独立语料/版本并说明来源，而不是改写这批历史期望。

2027-01-01 清理前的实测记录：Rust `tests/golden.rs` 4/4 通过；Rust 编码输出交给旧 C# `GoldenVerifier` 校验 19/19 通过。清理后这两项中只有 Rust 测试可在当前树复跑；跨语言校验结果作为历史交付证据保留在 Git 历史与 `CHANGELOG.md` 中。

## 2. 实际产出（冻结时）

```text
encode: 19 cases / 151 parts
parse:  108 cases (26 accepted, 82 rejected) + 9 lookalike
assemble: 44 cases / 326 steps
compatibilityClass: 6 documented deviation cases
```

`manifest.json` 的 `schema=clipboardbridge.golden.manifest.v1`，含 `files[]`、`counts`、`compatibilityNotes`、`coverageNotes`、`sourceCommit`、`runtime`；不对 manifest 自身做哈希自引用。夹具生成时故意未注入 deterministic ID，因此不要按整串信封或整文件哈希判断语义是否相同；应比较字段、payload 字节、状态与数量。

## 3. 夹具契约

所有顶层夹具都有 `schema`、`description`、`provenance`、`cases`，字段名为 camelCase，中文不转义。

### 3.1 `encode_cases.json`（`clipboardbridge.golden.encode.v1`）

每例是旧实现的编码**输入 + 固定实产输出**：

| 字段 | 含义 |
|---|---|
| `id` / `description` | 用例标识和中文说明 |
| `kind` | `F` 文件/文件夹归档载荷、`I` 图片载荷、`T` 文本载荷 |
| `name` | 包名；可为空串（空 `NM=` 合法）；含 NUL、斜杠、超长 UTF-8 的名字只在协议元数据层使用 |
| `payloadBase64` / `payloadSha256` / `payloadLength` | 原始 payload 的标准 Base64、SHA-256、字节数（不是 base64url，也不是 gzip 字节） |
| `thresholdChars` / `maxPayloadChars` | 传给旧 `EncodeParts(package, thresholdChars, maxPayloadChars)` 的原值；`0` 表示未启用 |
| `encodedDataChars` / `singleEnvelopeChars` | 旧运行时 gzip+base64url 后 `D` 的字符数、阈界组的完整单块长度，仅解释边界，不要求 Rust 产出相同长度 |
| `parts` | 旧实现实产完整信封数组；是 Rust 解码/组装测试的输入与期望 |
| `expectedAssembledPayloadSha256` | 期望组装结果的哈希 |

19 例覆盖：小 ASCII 文本、中文/emoji/CRLF/Tab、空 payload、高压缩重复文本；随机/全零/空名/Unicode/超长名/特殊元数据字符文件载荷；1×1 透明 PNG 与 JPEG；6 例阈值边界（同一 128 B 载荷，单块/等于/加一/减一/强制两块/显式 max，其中 `minus-one` 实产 4 块）；以及 `enc.multi.n128-max`（`D=256`、threshold=1、max=2，实产 128 块）。

Rust 的 gzip 压缩实现/版本可能产生不同 `D` 长度与块数，所以固定向量用于证明 Rust 能解旧端与状态机一致；Rust 编码器自身用协议不变量、自身往返与严格校验覆盖。

### 3.2 `parse_cases.json`（`clipboardbridge.golden.parse.v1`）

- `expect.accepted=true`：`expect.part` 给出旧解析的 `id`、`partIndex`、`partTotal`、`kind`、`name`、`nameBytes`、`payloadHash`、`originalSize`、`data`；Rust 逐字段比较（`data` 是 `D` 原串）。
- `expect.accepted=false`：`expect.error` 只是旧错误文案参考，不逐字断言。
- `lookalikeCases[]`：`id`、`text`、`expectedLooksLikeEnvelope`，验证候选检测而非完整解析。
- 分布：26 accepted（19 个编码例首块 + 7 个额外接受例，含首尾/内部空白清除、带空白 PNG、多块第 2 块及 3 个宽松差异例）；82 rejected 覆盖空/前缀/字段缺失/改序/重复/非法字符/ID/SM/P/N/T/Z/SZ/名称边界等；9 个 lookalike 中 2 true、7 false。
- `N=129` 在解析阶段即拒绝（`parse_cases` 与 `assemble.limit.total-129` 同时覆盖）。

### 3.3 `assemble_cases.json`（`clipboardbridge.golden.assemble.v1`）

每例有 `id`、`description`、可选 `sourceEncodeId`、可选 `compatibilityClass`/`compatibilityNote`、`steps[]`、`finalSessionCount`。每个 step 有 `label`、`text`（完整信封）、`expect`：

- `expect.parseAccepted=false`：只验证解析拒绝，不调用 `AddPart`；`parseError` 仅参考。
- `parseAccepted=true` 且 `addOutcome="ok"`：比较 `id`、`complete`、`duplicatePart`、`receivedParts`、`totalParts`，完成时比较 package 的 `kind/name/payloadBase64/payloadSha256/payloadLength`。
- `parseAccepted=true` 且 `addOutcome="exception"`：Rust 只断言返回 `Err`（panic 不算通过）；`exceptionType`/`message` 仅诊断参考。
- `finalSessionCount`：整串步骤后累加器剩余会话数，同时验证失败/冲突后是否清掉会话。

44 例/326 步包括：19 个编码例完整组装（含 128 块）；乱序/重复/完成重放/交错 ID/逆序补齐；3 块以上同槽不同数据冲突清会话；`T/NM/SM/SZ/N` 五类元数据冲突；base64url 长度模 4、非 gzip、翻体字节、`SZ` 声明过大或过小、`SM` 不符等失败；以及 §5 的 6 个宽松差异例。

## 4. `tests/golden.rs` 如何消费

1. 通过 `serde_json`/`base64` 读取同 crate `tests/fixtures`；夹具是唯一期望值来源，不在测试里另写一份大表。
2. `encode_cases`：对每例，Rust 解析每个 `parts[i]`，以正序和逆序交给累加器，断言 ID、kind/name、payload 字节与 SHA-256、分块序号与字符上限；同时让 Rust 编码器在同一语料上编码并严格回读，只比较语义不比较固定 gzip 字节。
3. `parse_cases`：逐例断言接受/拒绝；接受时比较全部字段；不比较诊断文案；`lookalikeCases` 单独验证候选检测。
4. `assemble_cases`：按步骤喂给 `EnvelopeAssembler`，比较进度、完成包、重复/冲突错误与 `session_count()`；结束核对 `finalSessionCount`。
5. 当前 `qa_oracle inspect/encode` 是 E2E 的 V2 自检路径；它不替代这批冻结向量的跨版本回归。

## 5. 已记录的宽松差异与实测

以下 6 例带 `compatibilityClass="csharp_accepts_strict_rust_may_reject"`：旧实现接受，而更严格的 Rust 实现可以合法拒绝。它们不是正常旧端会产生的规范信封；Rust 的选择必须显式断言并记录，不能静默跳过。

| 用例 ID | 旧实现实测 | Rust 严格实现的处理 |
|---|---|---|
| `parse.valid.data-noncanonical-tail`（`D=AA`） | `TryParse` 接受（只查字母表） | Rust 解析层接受，留给累加器严格 base64url 解码拒绝 |
| `parse.valid.data-length-mod4-one-deferred`（`D=A`） | `TryParse` 接受 | Rust 解析层接受，组装阶段拒绝（保留分层） |
| `parse.valid.name-noncanonical-tail`（`NM=AB`） | `TryParse` 接受，名字宽松解出含 NUL 字节 | Rust 在 `try_parse` 严格拒绝非法 UTF-8/base64url |
| `assemble.data.base64-noncanonical-tail-bits` | 只改末字符未使用低位，累加器完成 | Rust 严格 base64url 拒绝 |
| `assemble.data.gzip-trailing-bytes` | 合法 gzip 后跟 4 个垃圾字节仍完成 | Rust 严格 gzip 拒绝尾随数据 |
| `assemble.data.gzip-truncated-trailer` | 截掉最后 4 字节（缺 ISIZE）仍完成 | Rust 严格解压报 EOF 并拒绝 |

对照：`assemble.data.gzip-corrupt-body`、`gzip-invalid` 等正常拒绝项在两侧一致；正常合法向量（含全部编码例、N=128、同槽冲突、5 类元数据冲突、声明解压炸弹、大小/哈希不符、长度 %4==1）没有兼容豁免。`exceptionType/message/parseError/error` 都是诊断文本，不进入跨语言逐字断言。

### 5.1 Rust 实际选择与实测（2027-01-01）

- `tests/golden.rs` 直接读取同 crate 的冻结夹具，4 个测试分别覆盖解析、候选识别、编码往返/旧块解码、累加器 326 步。
- 解析：旧实现接受 26 例、拒绝 82 例；Rust 接受 25 例，唯一严格拒绝 `parse.valid.name-noncanonical-tail`（`NM=AB` 非规范尾比特）。`data-noncanonical-tail` 与 `data-length-mod4-one-deferred` 在 `try_parse` 层接受，留给累加器严格解码拒绝。
- 组装：44 例/326 步中，旧实现的 13 个异常步 Rust 也判错；3 个兼容例 Rust 严格拒绝（非规范尾比特、gzip 尾随垃圾、截断 trailer）。这是有意的安全收紧，不修改夹具期望。
- 编码：Rust 读取全部 19 例共 151 块（含 N=128），正序与逆序组装均还原原 payload；Rust 自己的编码器也在同一语料逐例往返并通过严格解码。
- 历史跨语言校验（清理前执行，当前树不可重跑）：Rust 实产输出交旧 `ClipboardBridge.Golden verify` 19/19 通过；旧工具本体构建 0 warning/0 error，自检与负例均符合预期。相关源码与工具已从当前树移除，见 §1。

## 6. 范围边界与更新规则

- 未生成设置迁移 golden（设置迁移由 `clip-core` 设置的单元测试与迁移测试覆盖）；不包含真实 128 MiB 信封（128 MiB 上限用解析边界与伪造声明覆盖）、图片重编码/透明通道、真实剪贴板、落盘、UI；这些由 `clip-core` 单测、`qa_oracle`/E2E 与各平台测试覆盖。
- 夹具是**冻结的历史输入**：不要手改已提交 JSON；Rust 行为有意收紧时改测试中的显式判断并在 §5.1 记录，不要篡改旧期望。
- 若未来确需扩充协议向量：在 Git 历史取回旧工具或从当前 V2 规范新增独立的版本化语料，记录来源、生成命令与哈希；同时保留本批 fixtures 供旧协议回归。旧 C# 源码已不在当前树，勿重新引入为构建/运行依赖。
