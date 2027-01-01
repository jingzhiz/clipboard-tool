//! 用 Rust `clip-core` 真实编码 `qa/golden` 的 encode 语料并导出给旧 C# `GoldenVerifier` 校验。
//!
//! 用法（在 `desktop/src-tauri` 下）：
//! `cargo run -p clip-core --example golden_export --offline -- ..\..\..\target\golden-rust-exports.json`
//! 或省略路径输出到 stdout。然后：
//! `dotnet qa/golden/bin/Release/net8.0/ClipboardBridge.Golden.dll verify <导出文件>`
//!
//! 说明：这不是第二套协议实现，只是把固定 C# 语料（kind/name/payload/threshold/maxPayloadChars）
//! 交给 Rust 编码器，得到 Rust 实产 parts。跨语言验证由旧 C# 校验器完成，见 docs/tauri/GOLDEN.md §4。

use base64::engine::general_purpose::STANDARD;
use base64::Engine as _;
use clip_core::{encode_parts_with_threshold, TransferKind, TransferPackage};
use serde_json::{json, Value};
use std::path::PathBuf;

fn s<'a>(v: &'a Value, key: &str) -> &'a str {
    v.get(key)
        .and_then(Value::as_str)
        .unwrap_or_else(|| panic!("字段 {key} 缺失或不是字符串"))
}

fn n(v: &Value, key: &str) -> usize {
    v.get(key)
        .and_then(Value::as_u64)
        .unwrap_or_else(|| panic!("字段 {key} 缺失或不是非负整数")) as usize
}

fn main() {
    let manifest_dir = PathBuf::from(env!("CARGO_MANIFEST_DIR"));
    let fixture_path = manifest_dir
        .join("tests")
        .join("fixtures")
        .join("encode_cases.json");
    let root: Value = serde_json::from_str(
        &std::fs::read_to_string(&fixture_path)
            .unwrap_or_else(|e| panic!("无法读取夹具 {}: {e}", fixture_path.display())),
    )
    .expect("encode_cases.json 非法");
    let cases = root
        .get("cases")
        .and_then(Value::as_array)
        .expect("cases 数组");

    let mut exports = Vec::new();
    for case in cases {
        let id = s(case, "id");
        let kind_code = s(case, "kind");
        let kind = match kind_code {
            "F" => TransferKind::Files,
            "I" => TransferKind::Image,
            "T" => TransferKind::Text,
            other => panic!("{id}: 未知 kind {other:?}"),
        };
        let name = s(case, "name");
        let payload = STANDARD
            .decode(s(case, "payloadBase64"))
            .unwrap_or_else(|e| panic!("{id}: payloadBase64 非法: {e}"));
        let package = TransferPackage {
            kind,
            name: name.to_string(),
            payload,
        };
        let parts = encode_parts_with_threshold(
            &package,
            n(case, "thresholdChars"),
            n(case, "maxPayloadChars"),
        )
        .unwrap_or_else(|e| panic!("{id}: Rust 编码失败: {e:?}"));
        exports.push(json!({
            "id": id,
            "kind": kind_code,
            "name": name,
            "payloadBase64": s(case, "payloadBase64"),
            "parts": parts,
        }));
    }

    let out = json!({ "exports": exports });
    let text = serde_json::to_string_pretty(&out).expect("序列化导出失败");
    match std::env::args().nth(1) {
        Some(path) => {
            let path = PathBuf::from(path);
            if let Some(parent) = path.parent() {
                std::fs::create_dir_all(parent).expect("创建导出目录失败");
            }
            std::fs::write(&path, text.as_bytes())
                .unwrap_or_else(|e| panic!("写入 {} 失败: {e}", path.display()));
            eprintln!(
                "已导出 {} 例 Rust 编码结果 → {}",
                out["exports"].as_array().unwrap().len(),
                path.display()
            );
        }
        None => println!("{text}"),
    }
}
