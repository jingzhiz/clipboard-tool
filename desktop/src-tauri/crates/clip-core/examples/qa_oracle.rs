//! V2 QA 协议适配器：用 `clip-core` 自身生成、组装并解码 E2E 测试夹具。
//!
//! 用法：
//! `qa_oracle <encode|pack-encode|inspect> <input.json> <output.json>`
//!
//! 这个工具只做 JSON 与 `clip-core` 公开 API 之间的转换，不实现第二套协议。
//! 输入/输出都用 UTF-8 文件，避免 Windows PowerShell 5.1 的管道编码差异。

use base64::engine::general_purpose::STANDARD;
use base64::Engine as _;
use clip_core::{
    encode_parts, encode_parts_with_threshold, pack_paths, try_parse, EnvelopeAssembler,
    TransferKind, TransferPackage,
};
use serde_json::{json, Value};
use std::path::PathBuf;

fn kind_from_code(code: &str) -> Result<TransferKind, String> {
    match code {
        "F" => Ok(TransferKind::Files),
        "I" => Ok(TransferKind::Image),
        "T" => Ok(TransferKind::Text),
        other => Err(format!("未知 kind {other:?}（应为 F、I 或 T）")),
    }
}

fn kind_code(kind: TransferKind) -> &'static str {
    match kind {
        TransferKind::Files => "F",
        TransferKind::Image => "I",
        TransferKind::Text => "T",
    }
}

fn str_field<'a>(value: &'a Value, key: &str) -> Result<&'a str, String> {
    value
        .get(key)
        .and_then(Value::as_str)
        .ok_or_else(|| format!("字段 {key} 缺失或不是字符串"))
}

fn usize_field(value: &Value, key: &str) -> Result<usize, String> {
    match value.get(key) {
        None | Some(Value::Null) => Ok(0),
        Some(v) => v
            .as_u64()
            .and_then(|n| usize::try_from(n).ok())
            .ok_or_else(|| format!("字段 {key} 不是有效的非负整数")),
    }
}

fn decode_payload(value: &Value, key: &str) -> Result<Vec<u8>, String> {
    let text = str_field(value, key)?;
    STANDARD
        .decode(text)
        .map_err(|e| format!("字段 {key} 不是有效的标准 base64: {e}"))
}

fn encode(package: &TransferPackage, limit: usize, threshold: usize) -> Result<Value, String> {
    let parts = if threshold > 0 {
        encode_parts_with_threshold(package, threshold, limit)
    } else {
        encode_parts(package, limit)
    }
    .map_err(|e| format!("encode 失败: {e}"))?;
    let first = parts
        .first()
        .ok_or_else(|| "encode 未返回任何信封".to_string())?;
    let parsed = try_parse(first).map_err(|e| format!("encode 结果无法解析: {e}"))?;
    Ok(json!({
        "parts": parts,
        "id": parsed.id,
        "partCount": parts.len(),
    }))
}

fn run(command: &str, req: &Value) -> Result<Value, String> {
    match command {
        "encode" => {
            let kind = kind_from_code(str_field(req, "kind")?)?;
            let name = str_field(req, "name")?.to_string();
            let payload = decode_payload(req, "payloadBase64")?;
            let limit = usize_field(req, "maxPayloadChars")?;
            let threshold = usize_field(req, "thresholdChars")?;
            encode(
                &TransferPackage {
                    kind,
                    name,
                    payload,
                },
                limit,
                threshold,
            )
        }
        "pack-encode" => {
            let paths = req
                .get("paths")
                .and_then(Value::as_array)
                .ok_or_else(|| "字段 paths 缺失或不是数组".to_string())?
                .iter()
                .map(|v| {
                    v.as_str()
                        .map(PathBuf::from)
                        .ok_or_else(|| "paths 的元素必须是字符串".to_string())
                })
                .collect::<Result<Vec<_>, _>>()?;
            let limit = usize_field(req, "maxPayloadChars")?;
            let threshold = usize_field(req, "thresholdChars")?;
            let packed = pack_paths(&paths).map_err(|e| format!("pack_paths 失败: {e}"))?;
            let package = TransferPackage {
                kind: TransferKind::Files,
                name: packed.display_name.clone(),
                payload: packed.zip,
            };
            let mut out = encode(&package, limit, threshold)?;
            out["displayName"] = json!(packed.display_name);
            out["totalBytes"] = json!(packed.total_bytes);
            out["topLevelNames"] = json!(packed.top_level_names);
            Ok(out)
        }
        "inspect" => {
            let parts = req
                .get("parts")
                .and_then(Value::as_array)
                .ok_or_else(|| "字段 parts 缺失或不是数组".to_string())?;
            let mut assembler = EnvelopeAssembler::new();
            let mut last = None;
            for (i, raw) in parts.iter().enumerate() {
                let text = raw
                    .as_str()
                    .ok_or_else(|| format!("parts[{i}] 不是字符串"))?;
                let part = try_parse(text).map_err(|e| format!("parts[{i}] 解析失败: {e}"))?;
                last = Some(
                    assembler
                        .add_part(part)
                        .map_err(|e| format!("parts[{i}] 组装失败: {e}"))?,
                );
            }
            let last = last.ok_or_else(|| "parts 为空".to_string())?;
            let package = last.package.ok_or_else(|| {
                format!("组装未完成：{}/{}", last.received_parts, last.total_parts)
            })?;
            if !last.complete {
                return Err(format!(
                    "组装未完成：{}/{}",
                    last.received_parts, last.total_parts
                ));
            }
            Ok(json!({
                "id": last.id,
                "kind": kind_code(package.kind),
                "name": package.name,
                "payloadBase64": STANDARD.encode(&package.payload),
                "receivedParts": last.received_parts,
                "totalParts": last.total_parts,
                "complete": last.complete,
            }))
        }
        other => Err(format!(
            "未知命令 {other:?}（应为 encode、pack-encode 或 inspect）"
        )),
    }
}

fn main() {
    let args: Vec<String> = std::env::args().collect();
    if args.len() != 4 {
        eprintln!("用法: qa_oracle <encode|pack-encode|inspect> <input.json> <output.json>");
        std::process::exit(2);
    }
    let run_cli = || -> Result<(), String> {
        let raw = std::fs::read_to_string(&args[2])
            .map_err(|e| format!("读取输入 {} 失败: {e}", args[2]))?;
        let raw = raw.strip_prefix('\u{feff}').unwrap_or(&raw);
        let request: Value =
            serde_json::from_str(raw).map_err(|e| format!("输入 JSON 非法: {e}"))?;
        let out = run(&args[1], &request)?;
        let text =
            serde_json::to_string_pretty(&out).map_err(|e| format!("输出序列化失败: {e}"))?;
        std::fs::write(&args[3], text.as_bytes())
            .map_err(|e| format!("写入输出 {} 失败: {e}", args[3]))?;
        Ok(())
    };
    if let Err(message) = run_cli() {
        eprintln!("qa_oracle: {message}");
        std::process::exit(1);
    }
}
