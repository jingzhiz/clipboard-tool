//! C# 旧版协议实现的 golden vectors 消费测试。
//!
//! 夹具来自 `qa/golden/generated`，由旧 C# Core 源码在 .NET 8 下实产；本文件不拥有期望值，
//! 只把同一份 JSON 当作 Rust 解析器 / 累加器 / 编码器的输入与对照。
//! 说明见 `docs/tauri/GOLDEN.md`。

use base64::engine::general_purpose::STANDARD;
use base64::Engine as _;
use clip_core::{
    encode_parts_with_threshold, looks_like_envelope, try_parse, AssemblyResult, EnvelopeAssembler,
    EnvelopePart, TransferKind, TransferPackage, MAX_PARTS,
};
use serde_json::Value;
use sha2::{Digest, Sha256};
use std::path::PathBuf;

const STRICT_COMPAT: &str = "csharp_accepts_strict_rust_may_reject";

/// 已知且有意的“C# 宽松接受、Rust 严格拒绝”解析偏差。Rust 在 `try_parse` 阶段只检查 D 的
/// 字母表/非空，所以 `D=AA`、`D=A` 会被接受（留给累加器校验）；`NM=AB` 由严格 base64 解码拒绝。
const PARSE_STRICT_REJECTIONS: &[&str] = &["parse.valid.name-noncanonical-tail"];

/// 已知且有意的累加器严格偏差（见 GOLDEN.md §5）：非规范 base64 尾比特、gzip 尾随垃圾、
/// 缺 ISIZE 的截断 gzip。C# 宽松接受，Rust 的严格解码/解压实现拒绝。
const ASSEMBLE_STRICT_REJECTIONS: &[&str] = &[
    "assemble.data.base64-noncanonical-tail-bits",
    "assemble.data.gzip-trailing-bytes",
    "assemble.data.gzip-truncated-trailer",
];

fn fixture(name: &str) -> Value {
    let path: PathBuf = PathBuf::from(env!("CARGO_MANIFEST_DIR"))
        .join("tests")
        .join("fixtures")
        .join(name);
    let text = std::fs::read_to_string(&path)
        .unwrap_or_else(|e| panic!("无法读取夹具 {}: {e}", path.display()));
    serde_json::from_str(&text)
        .unwrap_or_else(|e| panic!("夹具 {} 不是合法 JSON: {e}", path.display()))
}

fn cases<'a>(fixture: &'a Value, id: &str) -> &'a [Value] {
    fixture
        .get("cases")
        .and_then(Value::as_array)
        .unwrap_or_else(|| panic!("{id} 缺少 cases 数组"))
}

fn str_at<'a>(value: &'a Value, key: &str) -> &'a str {
    value
        .get(key)
        .and_then(Value::as_str)
        .unwrap_or_else(|| panic!("字段 {key} 缺失或不是字符串: {value}"))
}

fn u64_at(value: &Value, key: &str) -> u64 {
    value
        .get(key)
        .and_then(Value::as_u64)
        .unwrap_or_else(|| panic!("字段 {key} 缺失或不是非负整数: {value}"))
}

fn bool_at(value: &Value, key: &str) -> bool {
    value
        .get(key)
        .and_then(Value::as_bool)
        .unwrap_or_else(|| panic!("字段 {key} 缺失或不是布尔: {value}"))
}

fn kind_from_code(code: &str) -> TransferKind {
    let mut chars = code.chars();
    let first = chars.next().unwrap_or_else(|| panic!("空 kind"));
    assert!(chars.next().is_none(), "kind 应为单字符: {code:?}");
    TransferKind::from_code(first).unwrap_or_else(|| panic!("未知 kind: {code:?}"))
}

fn sha256_hex(data: &[u8]) -> String {
    use std::fmt::Write as _;
    let digest = Sha256::digest(data);
    let mut out = String::with_capacity(64);
    for b in digest {
        let _ = write!(out, "{b:02x}");
    }
    out
}

fn assert_part_matches_fixture(case_id: &str, part: &EnvelopePart, expected: &Value) {
    assert_eq!(part.id, str_at(expected, "id"), "{case_id}: ID");
    assert_eq!(
        part.index as u64,
        u64_at(expected, "partIndex"),
        "{case_id}: P"
    );
    assert_eq!(
        part.total as u64,
        u64_at(expected, "partTotal"),
        "{case_id}: N"
    );
    assert_eq!(
        part.kind,
        kind_from_code(str_at(expected, "kind")),
        "{case_id}: kind"
    );
    assert_eq!(part.name, str_at(expected, "name"), "{case_id}: name");
    assert_eq!(
        part.name.as_bytes().len() as u64,
        u64_at(expected, "nameBytes"),
        "{case_id}: nameBytes"
    );
    assert_eq!(
        part.payload_hash,
        str_at(expected, "payloadHash"),
        "{case_id}: SM"
    );
    assert_eq!(
        part.original_size,
        u64_at(expected, "originalSize"),
        "{case_id}: SZ"
    );
    assert_eq!(part.data, str_at(expected, "data"), "{case_id}: D");
}

#[test]
fn parse_cases_match_csharp_with_documented_strict_deviations() {
    let root = fixture("parse_cases.json");
    assert_eq!(
        root.get("schema").and_then(Value::as_str),
        Some("clipboardbridge.golden.parse.v1")
    );
    let all = cases(&root, "parse_cases");
    assert_eq!(all.len(), 108, "golden parse case count");

    let mut accepted = 0usize;
    let mut rejected = 0usize;
    let mut strict_rejections = Vec::new();

    for case in all {
        let id = str_at(case, "id");
        let expect = case
            .get("expect")
            .unwrap_or_else(|| panic!("{id}: 缺少 expect"));
        let expect_accepted = bool_at(expect, "accepted");
        let compat = case.get("compatibilityClass").and_then(Value::as_str) == Some(STRICT_COMPAT);

        // JSON null 表示旧 C# 的 text=null，必然拒绝；Rust API 接受 &str，用空串语义等价（Empty）。
        let text = case.get("text").and_then(Value::as_str).unwrap_or("");
        let parsed = try_parse(text);

        if expect_accepted {
            accepted += 1;
            let expected_part = expect
                .get("part")
                .unwrap_or_else(|| panic!("{id}: accepted 但缺少 expect.part"));
            match parsed {
                Ok(part) => assert_part_matches_fixture(id, &part, expected_part),
                Err(err) if compat => {
                    // 只允许文档列出的严格化；每个偏差必须落入白名单并最终精确核对。
                    eprintln!("[golden][compat] {id}: Rust 严格拒绝 → {err}");
                    strict_rejections.push(id.to_string());
                }
                Err(err) => panic!("{id}: C# 接受但 Rust 拒绝: {err:?}"),
            }
        } else {
            rejected += 1;
            assert!(
                parsed.is_err(),
                "{id}: C# 拒绝但 Rust 接受: {parsed:?}（compat={compat}）"
            );
        }
    }

    assert_eq!(accepted, 26);
    assert_eq!(rejected, 82);
    strict_rejections.sort();
    assert_eq!(
        strict_rejections, PARSE_STRICT_REJECTIONS,
        "应与 docs/tauri/GOLDEN.md 记录的解析严格化偏差一致"
    );
}

#[test]
fn parse_lookalike_cases_match_csharp() {
    let root = fixture("parse_cases.json");
    let lookalikes = root
        .get("lookalikeCases")
        .and_then(Value::as_array)
        .expect("lookalikeCases");
    assert_eq!(lookalikes.len(), 9);
    let mut true_count = 0usize;
    for case in lookalikes {
        let id = str_at(case, "id");
        let text = case
            .get("text")
            .and_then(Value::as_str)
            .unwrap_or_else(|| panic!("{id}: text 应为字符串"));
        let expected = bool_at(case, "expectedLooksLikeEnvelope");
        assert_eq!(looks_like_envelope(text), expected, "{id}");
        if expected {
            true_count += 1;
        }
    }
    assert_eq!(true_count, 2);
}

#[test]
fn encode_cases_decode_with_rust_and_rust_encoder_roundtrips() {
    let root = fixture("encode_cases.json");
    assert_eq!(
        root.get("schema").and_then(Value::as_str),
        Some("clipboardbridge.golden.encode.v1")
    );
    let all = cases(&root, "encode_cases");
    assert_eq!(all.len(), 19, "golden encode case count");
    let mut total_fixture_parts = 0usize;

    for case in all {
        let id = str_at(case, "id");
        let payload = STANDARD
            .decode(str_at(case, "payloadBase64"))
            .unwrap_or_else(|e| panic!("{id}: payloadBase64 非法: {e}"));
        let kind = kind_from_code(str_at(case, "kind"));
        let name = str_at(case, "name");
        let hash = str_at(case, "payloadSha256");
        assert_eq!(
            payload.len() as u64,
            u64_at(case, "payloadLength"),
            "{id}: fixture payloadLength"
        );
        assert_eq!(sha256_hex(&payload), hash, "{id}: fixture payloadSha256");
        assert_eq!(
            str_at(case, "expectedAssembledPayloadSha256"),
            hash,
            "{id}: fixture expectedAssembledPayloadSha256"
        );
        let package = TransferPackage {
            kind,
            name: name.to_string(),
            payload: payload.clone(),
        };

        // ---- 方向 1：Rust 必须能解旧 C# 实产的全部块，并能组装出原始 payload（正序 + 逆序）。
        let fixture_parts = case
            .get("parts")
            .and_then(Value::as_array)
            .unwrap_or_else(|| panic!("{id}: parts"));
        assert!(!fixture_parts.is_empty());
        total_fixture_parts += fixture_parts.len();
        let max_chars = u64_at(case, "maxPayloadChars");
        let threshold = u64_at(case, "thresholdChars");
        let mut parsed_fixture_parts = Vec::with_capacity(fixture_parts.len());
        let mut common_id: Option<String> = None;
        for (i, raw) in fixture_parts.iter().enumerate() {
            let text = raw
                .as_str()
                .unwrap_or_else(|| panic!("{id}: parts[{i}] 非字符串"));
            let part = try_parse(text)
                .unwrap_or_else(|e| panic!("{id}: 旧 C# 实产第 {i} 块 Rust 解析失败: {e:?}"));
            assert_eq!(part.index as usize, i + 1, "{id}: fixture P 顺序");
            assert_eq!(part.total as usize, fixture_parts.len(), "{id}: fixture N");
            assert_eq!(part.kind, kind, "{id}: kind");
            assert_eq!(part.name, name, "{id}: name");
            assert_eq!(part.payload_hash, hash, "{id}: SM");
            assert_eq!(part.original_size, payload.len() as u64, "{id}: SZ");
            assert!(!part.data.is_empty(), "{id}: D 非空");
            if fixture_parts.len() > 1 && max_chars > 0 {
                assert!(
                    part.data.len() as u64 <= max_chars,
                    "{id}: 第 {i} 块 D 长度 {} 超过 maxPayloadChars={max_chars}",
                    part.data.len()
                );
            }
            match &common_id {
                Some(existing) => assert_eq!(&part.id, existing, "{id}: 同组信封必须共享 ID"),
                None => common_id = Some(part.id.clone()),
            }
            parsed_fixture_parts.push(part);
        }
        for reverse in [false, true] {
            let mut asm = EnvelopeAssembler::new();
            let mut order: Vec<&EnvelopePart> = parsed_fixture_parts.iter().collect();
            if reverse {
                order.reverse();
            }
            let mut last: Option<AssemblyResult> = None;
            for part in order {
                last = Some(asm.add_part(part.clone()).unwrap_or_else(|e| {
                    panic!("{id}: 组装旧 C# 块失败（reverse={reverse}）: {e:?}")
                }));
            }
            let result = last.expect("parts 非空");
            assert!(
                result.complete,
                "{id}: 组装旧 C# 块未完成（reverse={reverse}）"
            );
            assert_eq!(
                result.package.as_ref().map(|p| p.kind),
                Some(kind),
                "{id}: 组装 kind"
            );
            assert_eq!(
                result.package.as_ref().map(|p| p.name.as_str()),
                Some(name),
                "{id}: 组装 name"
            );
            assert_eq!(
                result.package.as_ref().map(|p| p.payload.as_slice()),
                Some(payload.as_slice()),
                "{id}: 组装 payload（reverse={reverse}）"
            );
            assert_eq!(result.id, common_id.clone().unwrap(), "{id}: 组装结果 ID");
            assert_eq!(asm.session_count(), 0, "{id}: 完成后不应残留会话");
        }

        // ---- 方向 2：Rust 编码此输入语料。不比较 gzip 字节 / D 长度 / 块数（实现可不同），
        // 只核对协议不变量 + Rust 自身可完整还原 + 分块长度约束；跨语言验证由 example 导出后
        // 交给旧 C# GoldenVerifier 完成。
        let rust_parts =
            encode_parts_with_threshold(&package, threshold as usize, max_chars as usize)
                .unwrap_or_else(|e| panic!("{id}: Rust 编码失败: {e:?}"));
        assert!(!rust_parts.is_empty(), "{id}: Rust 输出至少 1 块");
        assert!(
            rust_parts.len() <= MAX_PARTS as usize,
            "{id}: Rust 输出超过 128 块"
        );
        let mut parsed_rust_parts = Vec::with_capacity(rust_parts.len());
        let mut rust_common_id: Option<String> = None;
        for (i, text) in rust_parts.iter().enumerate() {
            let part = try_parse(text)
                .unwrap_or_else(|e| panic!("{id}: Rust 自产第 {i} 块无法解析: {e:?}\n{text}"));
            assert_eq!(part.index as usize, i + 1, "{id}: Rust P");
            assert_eq!(part.total as usize, rust_parts.len(), "{id}: Rust N");
            assert_eq!(part.kind, kind, "{id}: Rust kind");
            assert_eq!(part.name, name, "{id}: Rust name");
            assert_eq!(part.payload_hash, hash, "{id}: Rust SM");
            assert_eq!(part.original_size, payload.len() as u64, "{id}: Rust SZ");
            assert!(
                part.data
                    .bytes()
                    .all(|b| b.is_ascii_alphanumeric() || b == b'-' || b == b'_'),
                "{id}: Rust D 仅含 base64url 字母表"
            );
            assert_eq!(
                part.raw, *text,
                "{id}: 编码器输出应已是规范无空白的规范 form"
            );
            if rust_parts.len() > 1 && max_chars > 0 {
                assert!(
                    part.data.len() as u64 <= max_chars,
                    "{id}: Rust 分块 D 长度 {} 超过 maxPayloadChars={max_chars}",
                    part.data.len()
                );
            }
            match &rust_common_id {
                Some(existing) => assert_eq!(&part.id, existing, "{id}: Rust 同组 ID"),
                None => rust_common_id = Some(part.id.clone()),
            }
            parsed_rust_parts.push(part);
        }
        for reverse in [false, true] {
            let mut asm = EnvelopeAssembler::new();
            let mut order: Vec<&EnvelopePart> = parsed_rust_parts.iter().collect();
            if reverse {
                order.reverse();
            }
            let mut last: Option<AssemblyResult> = None;
            for part in order {
                last = Some(
                    asm.add_part(part.clone())
                        .unwrap_or_else(|e| panic!("{id}: 组装 Rust 自产块失败: {e:?}")),
                );
            }
            let result = last.expect("Rust 输出非空");
            assert!(
                result.complete,
                "{id}: Rust 自产块未完成（reverse={reverse}）"
            );
            let pkg = result.package.expect("complete 必有 package");
            assert_eq!(pkg, package, "{id}: Rust 往返 payload/kind/name 不一致");
            assert_eq!(asm.session_count(), 0, "{id}: Rust 往返后会话未清空");
        }
    }

    assert_eq!(total_fixture_parts, 151, "旧 C# golden 总块数");
}

fn assert_assembly_result_matches(case_id: &str, result: &AssemblyResult, expect: &Value) {
    let expected = expect
        .get("result")
        .unwrap_or_else(|| panic!("{case_id}: addOutcome=ok 但缺少 expect.result"));
    assert_eq!(result.id, str_at(expected, "id"), "{case_id}: result.id");
    assert_eq!(
        result.complete,
        bool_at(expected, "complete"),
        "{case_id}: result.complete"
    );
    assert_eq!(
        result.duplicate_part,
        bool_at(expected, "duplicatePart"),
        "{case_id}: result.duplicatePart"
    );
    assert_eq!(
        result.received_parts as u64,
        u64_at(expected, "receivedParts"),
        "{case_id}: result.receivedParts"
    );
    assert_eq!(
        result.total_parts as u64,
        u64_at(expected, "totalParts"),
        "{case_id}: result.totalParts"
    );
    match expected.get("package") {
        Some(expected_pkg) => {
            let pkg = result.package.as_ref().unwrap_or_else(|| {
                panic!("{case_id}: 期望 complete 且有 package，但 Rust package=None")
            });
            assert_eq!(
                pkg.kind.code().to_string(),
                str_at(expected_pkg, "kind"),
                "{case_id}: package.kind"
            );
            assert_eq!(
                pkg.name,
                str_at(expected_pkg, "name"),
                "{case_id}: package.name"
            );
            let expected_payload = STANDARD
                .decode(str_at(expected_pkg, "payloadBase64"))
                .unwrap_or_else(|e| panic!("{case_id}: package.payloadBase64 非法: {e}"));
            assert_eq!(
                pkg.payload, expected_payload,
                "{case_id}: package.payload bytes"
            );
            assert_eq!(
                sha256_hex(&pkg.payload),
                str_at(expected_pkg, "payloadSha256"),
                "{case_id}: package.payloadSha256"
            );
            assert_eq!(
                pkg.payload.len() as u64,
                u64_at(expected_pkg, "payloadLength"),
                "{case_id}: package.payloadLength"
            );
        }
        None => assert!(
            result.package.is_none(),
            "{case_id}: 期望无 package，但 Rust 返回了 {:?}",
            result.package
        ),
    }
}

#[test]
fn assemble_cases_match_csharp_with_documented_strict_deviations() {
    let root = fixture("assemble_cases.json");
    assert_eq!(
        root.get("schema").and_then(Value::as_str),
        Some("clipboardbridge.golden.assemble.v1")
    );
    let all = cases(&root, "assemble_cases");
    assert_eq!(all.len(), 44, "golden assemble case count");
    let mut total_steps = 0usize;
    let mut strict_rejections = Vec::new();
    let mut note_counts: std::collections::BTreeMap<&str, usize> =
        std::collections::BTreeMap::new();

    for case in all {
        let case_id = str_at(case, "id");
        let compat = case.get("compatibilityClass").and_then(Value::as_str) == Some(STRICT_COMPAT);
        let steps = case
            .get("steps")
            .and_then(Value::as_array)
            .unwrap_or_else(|| panic!("{case_id}: 缺少 steps"));
        let mut asm = EnvelopeAssembler::new();

        for (si, step) in steps.iter().enumerate() {
            total_steps += 1;
            let label = str_at(step, "label");
            let where_ = format!("{case_id} step[{si}] {label}");
            let expect = step
                .get("expect")
                .unwrap_or_else(|| panic!("{where_}: 缺少 expect"));
            let parse_accepted = bool_at(expect, "parseAccepted");
            let text = str_at(step, "text");
            let parsed = try_parse(text);
            if !parse_accepted {
                assert!(
                    parsed.is_err(),
                    "{where_}: C# 解析拒绝但 Rust 接受: {parsed:?}"
                );
                continue;
            }
            let part =
                parsed.unwrap_or_else(|e| panic!("{where_}: C# 可解析但 Rust 解析失败: {e:?}"));
            let outcome = expect
                .get("addOutcome")
                .and_then(Value::as_str)
                .unwrap_or_else(|| panic!("{where_}: 缺少 addOutcome"));
            match outcome {
                "ok" => {
                    match asm.add_part(part) {
                        Ok(result) => {
                            assert_assembly_result_matches(&case_id, &result, expect);
                            *note_counts.entry("ok").or_default() += 1;
                        }
                        Err(err) if compat => {
                            eprintln!("[golden][compat] {where_}: C# AddPart 完成但 Rust 严格拒绝 → {err}");
                            strict_rejections.push(case_id.to_string());
                            *note_counts.entry("compat_strict_reject").or_default() += 1;
                        }
                        Err(err) => panic!("{where_}: C# AddPart 接受但 Rust 返回错误: {err:?}"),
                    }
                }
                "exception" => match asm.add_part(part) {
                    Err(_err) => {
                        // 只要求 Err（不 panic、不比较中文错误文案/异常类型）。
                        *note_counts.entry("expected_error").or_default() += 1;
                    }
                    Ok(result) if compat => {
                        // 理论上无 compat 例走这里；若将来 fixture 增加，按“宽松接受”口径仍需比对结果。
                        assert_assembly_result_matches(&case_id, &result, expect);
                        *note_counts
                            .entry("compat_csharp_error_rust_accept")
                            .or_default() += 1;
                    }
                    Ok(result) => panic!(
                        "{where_}: C# AddPart 抛错但 Rust 成功（complete={}, got={result:?}）",
                        result.complete
                    ),
                },
                other => panic!("{where_}: 未知 addOutcome={other:?}"),
            }
        }

        assert_eq!(
            asm.session_count() as u64,
            u64_at(case, "finalSessionCount"),
            "{case_id}: 最终会话数与 C# 不一致"
        );
    }

    assert_eq!(total_steps, 326, "golden assemble 总步骤数");
    assert_eq!(note_counts.get("expected_error").copied(), Some(13));
    assert_eq!(note_counts.get("compat_strict_reject").copied(), Some(3));
    strict_rejections.sort();
    assert_eq!(
        strict_rejections, ASSEMBLE_STRICT_REJECTIONS,
        "应与 docs/tauri/GOLDEN.md 记录的累加器严格化偏差一致"
    );
}
