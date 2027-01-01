//! 信封组装器：按 ID 多会话、乱序/交错收块、冲突丢弃、安全解压与校验。
//!
//! 逐条对齐 C# `EnvelopeAssembler.cs`。Rust 侧扩展（TECH_PLAN §7）：可配置的
//! 会话数/缓冲字符上限，超出时按“最久未更新”淘汰未完成会话（不会淘汰当前来块所属会话）。

use crate::envelope::{
    is_envelope_id, is_sha256_hex, EnvelopeError, EnvelopePart, TransferKind, TransferPackage,
    MAX_PAYLOAD_BYTES,
};
use std::collections::HashMap;
use std::io::Read;
use std::time::Instant;

/// 组装器资源上限（默认足够容纳 C# 正常可达的最大消息：单封 128MiB payload 的
/// base64url 约 179M 字符；默认总量 512MiB 可同时容纳两封以上）。
#[derive(Clone, Debug, PartialEq, Eq)]
pub struct AssemblerLimits {
    pub max_sessions: usize,
    pub max_total_data_chars: usize,
}

impl Default for AssemblerLimits {
    fn default() -> Self {
        Self {
            max_sessions: 64,
            max_total_data_chars: 512 * 1024 * 1024,
        }
    }
}

/// 进行中会话的进度快照。
#[derive(Clone, Debug, PartialEq, Eq)]
pub struct AssemblyProgress {
    pub id: String,
    pub name: String,
    pub received_parts: u32,
    pub total_parts: u32,
    /// 缺失的块序号（1 基，升序）。
    pub missing_parts: Vec<u32>,
    /// 该会话最后一次收到新块的时间（仅为排序/调试；接收端停滞检测用注入 Clock 的独立时间）。
    pub last_update: Instant,
}

impl AssemblyProgress {
    /// `"1,3"` 形式；完整时为空串。
    pub fn missing_text(&self) -> String {
        self.missing_parts
            .iter()
            .map(u32::to_string)
            .collect::<Vec<_>>()
            .join(",")
    }

    pub fn is_stalled_at(&self, now: Instant, stall_warn_ms: u64) -> bool {
        now.saturating_duration_since(self.last_update)
            >= std::time::Duration::from_millis(stall_warn_ms)
    }
}

/// `add_part` 的结果；`package` 仅在 `complete == true` 时为 `Some`。
#[derive(Clone, Debug)]
pub struct AssemblyResult {
    pub id: String,
    pub complete: bool,
    /// 同槽重复（内容相同）：不做任何变更，不触发完成。
    pub duplicate_part: bool,
    pub received_parts: u32,
    pub total_parts: u32,
    pub package: Option<TransferPackage>,
}

#[derive(Clone, Debug)]
struct Session {
    total: u32,
    kind: TransferKind,
    name: String,
    payload_hash: String,
    original_size: u64,
    chunks: Vec<Option<String>>,
    filled: Vec<bool>,
    received: u32,
    last_update: Instant,
}

impl Session {
    fn buffered_chars(&self) -> usize {
        self.chunks
            .iter()
            .filter_map(|c| c.as_ref())
            .map(String::len)
            .sum()
    }

    fn progress(&self, id: &str) -> AssemblyProgress {
        let mut missing = Vec::new();
        for (i, filled) in self.filled.iter().enumerate() {
            if !filled {
                missing.push((i + 1) as u32);
            }
        }
        AssemblyProgress {
            id: id.to_string(),
            name: self.name.clone(),
            received_parts: self.received,
            total_parts: self.total,
            missing_parts: missing,
            last_update: self.last_update,
        }
    }
}

/// 信封组装状态机（同步；不含内部锁，由调用方单线程使用）。
#[derive(Debug)]
pub struct EnvelopeAssembler {
    sessions: HashMap<String, Session>,
    buffered_chars: usize,
    limits: AssemblerLimits,
}

impl Default for EnvelopeAssembler {
    fn default() -> Self {
        Self::new()
    }
}

fn validate_part(part: &EnvelopePart) -> Result<(), EnvelopeError> {
    if !is_envelope_id(&part.id) {
        return Err(EnvelopeError::PartInvalidId);
    }
    if part.total < 1 || part.total > crate::envelope::MAX_PARTS {
        return Err(EnvelopeError::PartTotalOutOfRange);
    }
    if part.index < 1 || part.index > part.total {
        return Err(EnvelopeError::PartIndexOutOfRange);
    }
    if part.original_size > MAX_PAYLOAD_BYTES {
        return Err(EnvelopeError::PartDeclaredSizeTooLarge);
    }
    if !is_sha256_hex(&part.payload_hash) {
        return Err(EnvelopeError::PartInvalidHash);
    }
    if part.data.is_empty() {
        return Err(EnvelopeError::PartEmptyData);
    }
    if !part
        .data
        .bytes()
        .all(|b| b.is_ascii_alphanumeric() || b == b'_' || b == b'-')
    {
        return Err(EnvelopeError::PartInvalidDataChars);
    }
    Ok(())
}

fn b64_value(b: u8) -> Option<u32> {
    match b {
        b'A'..=b'Z' => Some((b - b'A') as u32),
        b'a'..=b'z' => Some((b - b'a') as u32 + 26),
        b'0'..=b'9' => Some((b - b'0') as u32 + 52),
        b'-' => Some(62),
        b'_' => Some(63),
        _ => None,
    }
}

fn decode_chunks(chunks: &[String]) -> Result<Vec<u8>, EnvelopeError> {
    let total_chars: usize = chunks.iter().map(String::len).sum();
    if total_chars % 4 == 1 {
        return Err(EnvelopeError::Base64(
            "base64url 总长度无效（长度 % 4 == 1）".into(),
        ));
    }
    let cap = total_chars / 4 * 3 + 2;
    let mut out = Vec::with_capacity(cap);
    let mut acc: u32 = 0;
    let mut bits: u32 = 0;
    for chunk in chunks {
        for b in chunk.bytes() {
            let v = b64_value(b)
                .ok_or_else(|| EnvelopeError::Base64("数据块含非法 base64url 字符".into()))?;
            acc = (acc << 6) | v;
            bits += 6;
            if bits >= 8 {
                bits -= 8;
                out.push(((acc >> bits) & 0xFF) as u8);
                // 只保留尚未消费的低位；否则 acc 中的旧位会污染后续字节。
                acc &= if bits == 0 { 0 } else { (1u32 << bits) - 1 };
            }
        }
    }
    if bits > 0 {
        let mask = (1u32 << bits) - 1;
        if acc & mask != 0 {
            return Err(EnvelopeError::Base64(
                "非规范 base64url：未使用尾比特不为零".into(),
            ));
        }
    }
    Ok(out)
}

fn inflate_bounded(compressed: &[u8], declared_size: u64) -> Result<Vec<u8>, EnvelopeError> {
    if declared_size > MAX_PAYLOAD_BYTES {
        return Err(EnvelopeError::DeclaredSizeTooLarge);
    }
    let mut decoder = flate2::bufread::GzDecoder::new(compressed);
    let initial = std::cmp::min(declared_size, 4 * 1024 * 1024) as usize;
    let mut out: Vec<u8> = Vec::with_capacity(initial);
    let mut buf = [0u8; 64 * 1024];
    let mut total: u64 = 0;
    loop {
        match decoder.read(&mut buf) {
            Ok(0) => break,
            Ok(n) => {
                total += n as u64;
                if total > declared_size || total > MAX_PAYLOAD_BYTES {
                    return Err(EnvelopeError::DecompressedTooLarge);
                }
                out.extend_from_slice(&buf[..n]);
            }
            Err(e) => return Err(EnvelopeError::Gzip(e.to_string())),
        }
    }
    let remaining = decoder.into_inner();
    if !remaining.is_empty() {
        return Err(EnvelopeError::Gzip(format!(
            "gzip 成员之后存在 {} 字节多余数据",
            remaining.len()
        )));
    }
    if total != declared_size {
        return Err(EnvelopeError::SizeMismatch);
    }
    Ok(out)
}

fn sha256_hex(data: &[u8]) -> String {
    use sha2::{Digest, Sha256};
    use std::fmt::Write as _;
    let digest = Sha256::digest(data);
    let mut s = String::with_capacity(64);
    for b in digest {
        let _ = write!(s, "{b:02x}");
    }
    s
}

fn finalize_package(
    kind: TransferKind,
    name: &str,
    payload_hash: &str,
    original_size: u64,
    chunks: Vec<String>,
) -> Result<TransferPackage, EnvelopeError> {
    let compressed = decode_chunks(&chunks).map_err(|e| match e {
        EnvelopeError::Base64(m) => EnvelopeError::Base64(m),
        other => other,
    })?;
    let payload = inflate_bounded(&compressed, original_size)?;
    if sha256_hex(&payload) != payload_hash {
        return Err(EnvelopeError::HashMismatch);
    }
    Ok(TransferPackage {
        kind,
        name: name.to_string(),
        payload,
    })
}

impl EnvelopeAssembler {
    pub fn new() -> Self {
        Self::with_limits(AssemblerLimits::default())
    }

    pub fn with_limits(limits: AssemblerLimits) -> Self {
        let limits = AssemblerLimits {
            max_sessions: std::cmp::max(1, limits.max_sessions),
            max_total_data_chars: limits.max_total_data_chars,
        };
        Self {
            sessions: HashMap::new(),
            buffered_chars: 0,
            limits,
        }
    }

    pub fn limits(&self) -> &AssemblerLimits {
        &self.limits
    }

    pub fn session_count(&self) -> usize {
        self.sessions.len()
    }

    /// 当前所有未完成会话缓冲的 D 字符总数。
    pub fn buffered_chars(&self) -> usize {
        self.buffered_chars
    }

    /// 清空全部未完成会话（不影响调用方自己的去重集合）。
    pub fn reset(&mut self) {
        self.sessions.clear();
        self.buffered_chars = 0;
    }

    pub fn try_get_progress(&self, id: &str) -> Option<AssemblyProgress> {
        self.sessions.get(id).map(|s| s.progress(id))
    }

    /// 全部进行中会话，按 `last_update` 升序（最旧在前）。
    pub fn in_progress_sessions(&self) -> Vec<AssemblyProgress> {
        let mut v: Vec<AssemblyProgress> =
            self.sessions.iter().map(|(id, s)| s.progress(id)).collect();
        v.sort_by_key(|p| p.last_update);
        v
    }

    fn remove_session(&mut self, id: &str) -> Option<Session> {
        let s = self.sessions.remove(id)?;
        self.buffered_chars = self.buffered_chars.saturating_sub(s.buffered_chars());
        Some(s)
    }

    /// 为新块腾出空间：先检查单个块是否超限，再按最久未更新淘汰**其它**会话。
    fn ensure_capacity(
        &mut self,
        current_id: Option<&str>,
        incoming: usize,
    ) -> Result<(), EnvelopeError> {
        if incoming > self.limits.max_total_data_chars {
            return Err(EnvelopeError::CapacityExceeded {
                detail: format!(
                    "单块 {} 字符超过总上限 {} 字符",
                    incoming, self.limits.max_total_data_chars
                ),
            });
        }
        let incoming_new_session = match current_id {
            Some(id) => !self.sessions.contains_key(id),
            None => true,
        };
        let max_sessions = self.limits.max_sessions;
        let need_sessions = |n: usize, add: usize| n + add > max_sessions;
        loop {
            let too_many_sessions = need_sessions(
                self.sessions.len(),
                if incoming_new_session { 1 } else { 0 },
            );
            let too_many_chars = self.buffered_chars + incoming > self.limits.max_total_data_chars;
            if !too_many_sessions && !too_many_chars {
                return Ok(());
            }
            // 选择 last_update 最早的“其它”会话
            let victim = self
                .sessions
                .iter()
                .filter(|(id, _)| Some(id.as_str()) != current_id)
                .min_by_key(|(_, s)| s.last_update)
                .map(|(id, _)| id.clone());
            match victim {
                Some(id) => {
                    self.remove_session(&id);
                }
                None => {
                    return Err(EnvelopeError::CapacityExceeded {
                        detail: format!(
                            "需要 {} 会话 / {} 字符，上限为 {} 会话 / {} 字符",
                            self.sessions.len() + if incoming_new_session { 1 } else { 0 },
                            self.buffered_chars + incoming,
                            self.limits.max_sessions,
                            self.limits.max_total_data_chars
                        ),
                    });
                }
            }
        }
    }

    /// 添加一块（已由 [`crate::envelope::try_parse`] 解析）。规则与 C# `AddPart` 一致。
    ///
    /// 错误会话处理：元数据冲突/同槽冲突/格式校验失败/完成阶段失败都会丢弃对应会话
    /// （C# 语义）；无效块若不属于任何现有会话则仅返回错误。
    pub fn add_part(&mut self, part: EnvelopePart) -> Result<AssemblyResult, EnvelopeError> {
        let has_session = self.sessions.contains_key(&part.id);
        if let Err(e) = validate_part(&part) {
            if has_session {
                self.remove_session(&part.id);
            }
            return Err(e);
        }

        if self.sessions.contains_key(&part.id) {
            // 先只读决策，再执行变更（避免同时持有不可变与可变借用）。
            enum ExistingDecision {
                MetadataConflict,
                Duplicate { received: u32, total: u32 },
                SlotConflict,
                Insert,
            }
            let slot = (part.index - 1) as usize;
            let decision = {
                let sess = self.sessions.get(&part.id).expect("session exists");
                if sess.total != part.total
                    || sess.kind != part.kind
                    || sess.name != part.name
                    || sess.payload_hash != part.payload_hash
                    || sess.original_size != part.original_size
                {
                    ExistingDecision::MetadataConflict
                } else if sess.filled[slot] {
                    if sess.chunks[slot].as_deref() == Some(part.data.as_str()) {
                        ExistingDecision::Duplicate {
                            received: sess.received,
                            total: sess.total,
                        }
                    } else {
                        ExistingDecision::SlotConflict
                    }
                } else {
                    ExistingDecision::Insert
                }
            };
            match decision {
                ExistingDecision::MetadataConflict => {
                    self.remove_session(&part.id);
                    return Err(EnvelopeError::MetadataConflict { id: part.id });
                }
                ExistingDecision::Duplicate { received, total } => {
                    return Ok(AssemblyResult {
                        id: part.id,
                        complete: false,
                        duplicate_part: true,
                        received_parts: received,
                        total_parts: total,
                        package: None,
                    });
                }
                ExistingDecision::SlotConflict => {
                    let index = part.index;
                    self.remove_session(&part.id);
                    return Err(EnvelopeError::SlotConflict { id: part.id, index });
                }
                ExistingDecision::Insert => {}
            }
            if let Err(e) = self.ensure_capacity(Some(&part.id), part.data.len()) {
                self.remove_session(&part.id);
                return Err(e);
            }
            let total_parts;
            let received_parts;
            {
                let sess = self
                    .sessions
                    .get_mut(&part.id)
                    .expect("session checked above");
                self.buffered_chars += part.data.len();
                sess.chunks[slot] = Some(part.data);
                sess.filled[slot] = true;
                sess.received += 1;
                sess.last_update = Instant::now();
                total_parts = sess.total;
                received_parts = sess.received;
            }
            if received_parts == total_parts {
                let sess = self.remove_session(&part.id).expect("session present");
                let ordered: Vec<String> = sess
                    .chunks
                    .into_iter()
                    .map(|c| c.unwrap_or_default())
                    .collect();
                let package = finalize_package(
                    sess.kind,
                    &sess.name,
                    &sess.payload_hash,
                    sess.original_size,
                    ordered,
                )?;
                return Ok(AssemblyResult {
                    id: part.id,
                    complete: true,
                    duplicate_part: false,
                    received_parts,
                    total_parts,
                    package: Some(package),
                });
            }
            return Ok(AssemblyResult {
                id: part.id,
                complete: false,
                duplicate_part: false,
                received_parts,
                total_parts,
                package: None,
            });
        }

        // 新会话
        if part.total == 1 {
            // 与 C# 相同：单块信封不驻留会话，直接完成。
            let id = part.id.clone();
            let package = finalize_package(
                part.kind,
                &part.name,
                &part.payload_hash,
                part.original_size,
                vec![part.data],
            )?;
            return Ok(AssemblyResult {
                id,
                complete: true,
                duplicate_part: false,
                received_parts: 1,
                total_parts: 1,
                package: Some(package),
            });
        }

        if let Err(e) = self.ensure_capacity(None, part.data.len()) {
            return Err(e);
        }
        let total = part.total;
        let index = (part.index - 1) as usize;
        let mut chunks = vec![None; total as usize];
        let mut filled = vec![false; total as usize];
        let data_len = part.data.len();
        chunks[index] = Some(part.data);
        filled[index] = true;
        let sess = Session {
            total,
            kind: part.kind,
            name: part.name,
            payload_hash: part.payload_hash,
            original_size: part.original_size,
            chunks,
            filled,
            received: 1,
            last_update: Instant::now(),
        };
        let id = part.id;
        self.sessions.insert(id.clone(), sess);
        self.buffered_chars += data_len;
        Ok(AssemblyResult {
            id,
            complete: false,
            duplicate_part: false,
            received_parts: 1,
            total_parts: total,
            package: None,
        })
    }

    /// 便捷方法：解析文本再收块（失败文本或组装错误都返回统一错误）。
    pub fn add_envelope_text(&mut self, text: &str) -> Result<AssemblyResult, EnvelopeError> {
        let part = crate::envelope::try_parse(text)?;
        self.add_part(part)
    }
}

#[cfg(test)]
mod tests {
    use super::*;
    use crate::envelope::{encode_parts, try_parse, EnvelopeError, EnvelopePart, TransferKind};

    fn package(kind: TransferKind, name: &str, payload: &[u8]) -> TransferPackage {
        TransferPackage {
            kind,
            name: name.to_string(),
            payload: payload.to_vec(),
        }
    }

    fn big_payload(n: usize) -> Vec<u8> {
        let mut state = 0x9e37_79b9_7f4a_7c15u64;
        (0..n)
            .map(|i| {
                state = state
                    .wrapping_mul(6364136223846793005)
                    .wrapping_add(i as u64 + 1);
                (state >> 33) as u8
            })
            .collect()
    }

    fn parts_for(payload: &[u8], max_chars: usize) -> Vec<EnvelopePart> {
        let p = package(TransferKind::Files, "数据 包.bin", payload);
        encode_parts(&p, max_chars)
            .unwrap()
            .iter()
            .map(|t| try_parse(t).unwrap())
            .collect()
    }

    #[test]
    fn single_part_roundtrip() {
        let mut a = EnvelopeAssembler::new();
        let payload = b"hello \x00\xff binary";
        let p = package(TransferKind::Text, "", payload);
        let text = encode_parts(&p, 0).unwrap().remove(0);
        let r = a.add_envelope_text(&text).unwrap();
        assert!(r.complete);
        assert!(!r.duplicate_part);
        assert_eq!(r.received_parts, 1);
        assert_eq!(r.total_parts, 1);
        let pkg = r.package.unwrap();
        assert_eq!(pkg.kind, TransferKind::Text);
        assert_eq!(pkg.name, "");
        assert_eq!(pkg.payload, payload);
        assert_eq!(a.session_count(), 0);
        assert_eq!(a.buffered_chars(), 0);
    }

    #[test]
    fn out_of_order_duplicates_and_progress() {
        let payload = big_payload(9000);
        let parts = parts_for(&payload, 500);
        let n = parts.len();
        assert!(n >= 5, "n={n}");
        let mut a = EnvelopeAssembler::new();
        let id = parts[0].id.clone();
        // 倒序收块，重复最早收到的块
        let order: Vec<usize> = (0..n).rev().collect();
        for (k, &i) in order.iter().enumerate() {
            let r = a.add_part(parts[i].clone()).unwrap();
            assert_eq!(r.id, id);
            assert!(!r.duplicate_part);
            assert_eq!(r.received_parts as usize, k + 1);
            assert_eq!(r.total_parts as usize, n);
            if k + 1 < n {
                assert!(!r.complete);
                let prog = a.try_get_progress(&id).unwrap();
                assert_eq!(prog.received_parts as usize, k + 1);
                assert_eq!(prog.total_parts as usize, n);
                assert_eq!(prog.name, "数据 包.bin");
                let mut expected_missing: Vec<u32> = (0..n)
                    .filter(|j| !order[..=k].contains(j))
                    .map(|j| (j + 1) as u32)
                    .collect();
                expected_missing.sort();
                assert_eq!(prog.missing_parts, expected_missing);
                // 重复块：不报完成、不改进度
                let dup = a.add_part(parts[i].clone()).unwrap();
                assert!(dup.duplicate_part);
                assert!(!dup.complete);
                assert!(dup.package.is_none());
                assert_eq!(dup.received_parts as usize, k + 1);
                assert_eq!(
                    a.try_get_progress(&id).unwrap().missing_parts,
                    expected_missing
                );
            } else {
                // 最后一块收齐：本次返回完成并移除会话，不能再查进度。
                assert!(r.complete);
                assert!(r.package.is_some());
                assert_eq!(r.received_parts as usize, n);
                assert_eq!(a.session_count(), 0);
                assert_eq!(a.buffered_chars(), 0);
                assert!(a.try_get_progress(&id).is_none());
            }
        }
        // 所有块都已收齐：上面的最后一块会完成并移除会话
        assert_eq!(a.session_count(), 0);
    }

    #[test]
    fn out_of_order_completes_once_and_removes_session() {
        let payload = big_payload(9000);
        let parts = parts_for(&payload, 500);
        let n = parts.len();
        assert!(n >= 3);
        let mut a = EnvelopeAssembler::new();
        for i in [1usize, 0] {
            let r = a.add_part(parts[i].clone()).unwrap();
            assert!(!r.complete);
        }
        let mut last = None;
        for i in 2..n - 1 {
            last = Some(a.add_part(parts[i].clone()).unwrap());
        }
        assert_eq!(a.session_count(), 1);
        let r = a.add_part(parts[n - 1].clone()).unwrap();
        assert!(r.complete, "{last:?}");
        let pkg = r.package.unwrap();
        assert_eq!(pkg.kind, TransferKind::Files);
        assert_eq!(pkg.name, "数据 包.bin");
        assert_eq!(pkg.payload, payload);
        assert_eq!(a.session_count(), 0);
        assert!(a.try_get_progress(&parts[0].id).is_none());
        // C# 行为：完成后再发同一块会新建会话（去重由 Receiver 的 completedSet 负责）
        let replay = a.add_part(parts[0].clone()).unwrap();
        assert!(!replay.complete);
        assert!(!replay.duplicate_part);
        assert_eq!(replay.received_parts, 1);
        assert_eq!(a.session_count(), 1);
    }

    #[test]
    fn interleaved_ids() {
        let pa = big_payload(6000);
        let pb: Vec<u8> = big_payload(5000).into_iter().rev().collect();
        let a_parts = parts_for(&pa, 400);
        let mut b_pkg = package(TransferKind::Text, "B 包", &pb);
        b_pkg.kind = TransferKind::Text;
        let b_parts: Vec<EnvelopePart> = encode_parts(&b_pkg, 450)
            .unwrap()
            .iter()
            .map(|t| try_parse(t).unwrap())
            .collect();
        assert_ne!(a_parts[0].id, b_parts[0].id);
        let mut asm = EnvelopeAssembler::new();
        let mut pa_done = None;
        let mut pb_done = None;
        let max_len = a_parts.len().max(b_parts.len());
        for i in 0..max_len {
            if i < a_parts.len() {
                let r = asm.add_part(a_parts[i].clone()).unwrap();
                if r.complete {
                    pa_done = r.package;
                }
            }
            if i < b_parts.len() {
                let r = asm.add_part(b_parts[i].clone()).unwrap();
                if r.complete {
                    pb_done = r.package;
                }
            }
        }
        assert_eq!(pa_done.unwrap().payload, pa);
        let b = pb_done.unwrap();
        assert_eq!(b.payload, pb);
        assert_eq!(b.name, "B 包");
        assert_eq!(b.kind, TransferKind::Text);
        assert_eq!(asm.session_count(), 0);
    }

    #[test]
    fn metadata_conflict_drops_only_that_session() {
        let payload = big_payload(4000);
        let parts = parts_for(&payload, 300);
        assert!(parts.len() >= 3);
        let other = parts_for(&big_payload(3000), 300);
        let mut a = EnvelopeAssembler::new();
        a.add_part(parts[0].clone()).unwrap();
        a.add_part(other[0].clone()).unwrap();
        assert_eq!(a.session_count(), 2);
        let id = parts[0].id.clone();
        // 每个元数据字段各自冲突
        let mut bad = parts[1].clone();
        bad.total = bad.total + 1;
        assert_eq!(
            a.add_part(bad).unwrap_err(),
            EnvelopeError::MetadataConflict { id: id.clone() }
        );
        assert_eq!(a.session_count(), 1);
        assert!(a.try_get_progress(&id).is_none());
        assert!(a.try_get_progress(&other[0].id).is_some());
        // 其它会话仍可完成
        let mut done = None;
        for p in other.iter().skip(1) {
            let r = a.add_part(p.clone()).unwrap();
            if r.complete {
                done = r.package;
            }
        }
        assert_eq!(done.unwrap().payload.len(), 3000);
    }

    #[test]
    fn metadata_conflict_variants() {
        let payload = big_payload(2500);
        let base = parts_for(&payload, 300);
        assert!(base.len() >= 2);
        let variants: Vec<fn(&mut EnvelopePart)> = vec![
            |p| p.total += 1,
            |p| {
                p.kind = if p.kind == TransferKind::Text {
                    TransferKind::Files
                } else {
                    TransferKind::Text
                }
            },
            |p| p.name.push_str("x"),
            |p| p.payload_hash = "0".repeat(64),
            |p| p.original_size += 1,
        ];
        for f in variants {
            let mut a = EnvelopeAssembler::new();
            a.add_part(base[0].clone()).unwrap();
            let mut bad = base[1].clone();
            f(&mut bad);
            let err = a.add_part(bad).unwrap_err();
            assert!(
                matches!(err, EnvelopeError::MetadataConflict { .. }),
                "{err:?}"
            );
            assert_eq!(a.session_count(), 0);
            assert_eq!(a.buffered_chars(), 0);
        }
    }

    #[test]
    fn same_slot_same_is_duplicate_different_is_conflict() {
        let payload = big_payload(2500);
        let parts = parts_for(&payload, 300);
        assert!(parts.len() >= 2);
        let mut a = EnvelopeAssembler::new();
        a.add_part(parts[0].clone()).unwrap();
        let dup = a.add_part(parts[0].clone()).unwrap();
        assert!(dup.duplicate_part && !dup.complete);
        assert_eq!(dup.received_parts, 1);
        let mut conflict = parts[0].clone();
        // 同长度不同内容
        let last = conflict.data.pop().unwrap();
        conflict.data.push(if last == 'A' { 'B' } else { 'A' });
        let err = a.add_part(conflict).unwrap_err();
        assert_eq!(
            err,
            EnvelopeError::SlotConflict {
                id: parts[0].id.clone(),
                index: 1
            }
        );
        assert_eq!(a.session_count(), 0);
        assert_eq!(a.buffered_chars(), 0);
    }

    #[test]
    fn invalid_part_with_existing_session_drops_it() {
        let payload = big_payload(2500);
        let parts = parts_for(&payload, 300);
        let mut a = EnvelopeAssembler::new();
        a.add_part(parts[0].clone()).unwrap();
        // 清空 data → ValidatePart 失败且已有会话 → 丢弃会话
        let mut bad = parts[1].clone();
        bad.data.clear();
        assert_eq!(a.add_part(bad).unwrap_err(), EnvelopeError::PartEmptyData);
        assert_eq!(a.session_count(), 0);
        // 无会话时非法块不创建任何东西
        let mut bad2 = parts[0].clone();
        bad2.id = "ABCDEF0123456789".into();
        assert_eq!(a.add_part(bad2).unwrap_err(), EnvelopeError::PartInvalidId);
        let mut bad3 = parts[0].clone();
        bad3.id = "1111111111111111".into();
        bad3.total = 0;
        assert_eq!(
            a.add_part(bad3).unwrap_err(),
            EnvelopeError::PartTotalOutOfRange
        );
        assert_eq!(a.session_count(), 0);
    }

    #[test]
    fn validate_part_cases() {
        let parts = parts_for(&big_payload(2500), 300);
        let good = &parts[0];
        assert!(validate_part(good).is_ok());
        let cases: Vec<(Box<dyn Fn(&mut EnvelopePart)>, EnvelopeError)> = vec![
            (
                Box::new(|p| p.id = "xyz".into()),
                EnvelopeError::PartInvalidId,
            ),
            (
                Box::new(|p| p.total = 129),
                EnvelopeError::PartTotalOutOfRange,
            ),
            (
                Box::new(|p| p.index = 0),
                EnvelopeError::PartIndexOutOfRange,
            ),
            (
                Box::new(|p| p.index = p.total + 1),
                EnvelopeError::PartIndexOutOfRange,
            ),
            (
                Box::new(|p| p.original_size = MAX_PAYLOAD_BYTES + 1),
                EnvelopeError::PartDeclaredSizeTooLarge,
            ),
            (
                Box::new(|p| p.payload_hash = "abc".into()),
                EnvelopeError::PartInvalidHash,
            ),
            (
                Box::new(|p| p.data = String::new()),
                EnvelopeError::PartEmptyData,
            ),
            (
                Box::new(|p| p.data = "ab+c".into()),
                EnvelopeError::PartInvalidDataChars,
            ),
            (
                Box::new(|p| p.data = "ab c".into()),
                EnvelopeError::PartInvalidDataChars,
            ),
            (
                Box::new(|p| p.data = "ab=".into()),
                EnvelopeError::PartInvalidDataChars,
            ),
        ];
        for (i, (f, expected)) in cases.into_iter().enumerate() {
            let mut p = good.clone();
            f(&mut p);
            assert_eq!(validate_part(&p).unwrap_err(), expected, "case {i}");
            let mut a = EnvelopeAssembler::new();
            assert_eq!(a.add_part(p).unwrap_err(), expected, "add case {i}");
            assert_eq!(a.session_count(), 0);
        }
    }

    #[test]
    fn finalize_base64_length_mod4_one() {
        let parts = parts_for(&big_payload(2500), 300);
        // 手工构造一个 2 块会话，D 拼接后长度 % 4 == 1
        let template = parts[0].clone();
        let mut p1 = template.clone();
        p1.total = 2;
        p1.index = 1;
        p1.data = "AAAA".into();
        let mut p2 = template.clone();
        p2.total = 2;
        p2.index = 2;
        p2.data = "A".into();
        let mut a2 = EnvelopeAssembler::new();
        let r = a2.add_part(p1).unwrap();
        assert!(!r.complete);
        assert_eq!(r.received_parts, 1);
        assert_eq!(r.total_parts, 2);
        let err = a2.add_part(p2).unwrap_err();
        assert!(matches!(err, EnvelopeError::Base64(_)), "{err:?}");
        assert!(err.to_string().contains("总长度无效"), "{err}");
        assert_eq!(a2.session_count(), 0);
        assert_eq!(a2.buffered_chars(), 0);
    }

    #[test]
    fn finalize_errors_gzip_size_hash() {
        use base64::Engine as _;
        let template = parts_for(&big_payload(2500), 300)[0].clone();
        fn make(template: &EnvelopePart, data: String, size: u64, hash: String) -> EnvelopePart {
            let mut p = template.clone();
            // 让 add_part 直接进入 finalize_package 分支（模板来自多块载荷）。
            p.total = 1;
            p.index = 1;
            p.data = data;
            p.original_size = size;
            p.payload_hash = hash;
            p
        }
        // 1) gzip 无效（"hello" 不是 gzip）
        let b64 = base64::engine::general_purpose::URL_SAFE_NO_PAD;
        let data = b64.encode(b"hello, not gzip");
        let mut a = EnvelopeAssembler::new();
        let err = a
            .add_part(make(&template, data, 5, "a".repeat(64)))
            .unwrap_err();
        assert!(matches!(err, EnvelopeError::Gzip(_)), "{err:?}");
        assert!(err.to_string().starts_with("gzip 数据损坏或格式不正确："));
        // 2) 截断的 gzip
        let mut encoder = flate2::write::GzEncoder::new(Vec::new(), flate2::Compression::default());
        std::io::Write::write_all(&mut encoder, b"hello world").unwrap();
        let gz = encoder.finish().unwrap();
        let mut a = EnvelopeAssembler::new();
        let err = a
            .add_part(make(
                &template,
                b64.encode(&gz[..gz.len() - 4]),
                11,
                "a".repeat(64),
            ))
            .unwrap_err();
        assert!(matches!(err, EnvelopeError::Gzip(_)), "{err:?}");
        // 3) 尾随垃圾字节（严格拒绝；C# 忽略）
        let mut with_garbage = gz.clone();
        with_garbage.extend_from_slice(b"junk");
        let mut a = EnvelopeAssembler::new();
        let err = a
            .add_part(make(
                &template,
                b64.encode(&with_garbage),
                11,
                "a".repeat(64),
            ))
            .unwrap_err();
        assert!(matches!(err, EnvelopeError::Gzip(_)), "{err:?}");
        assert_eq!(a.session_count(), 0);
        // 4) SZ 偏小 → 解压时超限
        let mut a = EnvelopeAssembler::new();
        let err = a
            .add_part(make(&template, b64.encode(&gz), 5, "a".repeat(64)))
            .unwrap_err();
        assert_eq!(err, EnvelopeError::DecompressedTooLarge);
        // 5) SZ 偏大 → 长度不符
        let mut a = EnvelopeAssembler::new();
        let err = a
            .add_part(make(&template, b64.encode(&gz), 12, "a".repeat(64)))
            .unwrap_err();
        assert_eq!(err, EnvelopeError::SizeMismatch);
        // 6) SHA 不符
        let mut a = EnvelopeAssembler::new();
        let err = a
            .add_part(make(&template, b64.encode(&gz), 11, "0".repeat(64)))
            .unwrap_err();
        assert_eq!(err, EnvelopeError::HashMismatch);
        // 7) 合法 gzip + 正确 hash 完成
        let hash = sha256_hex(b"hello world");
        let mut a = EnvelopeAssembler::new();
        let r = a
            .add_part(make(&template, b64.encode(&gz), 11, hash))
            .unwrap();
        assert!(r.complete);
        assert_eq!(r.package.unwrap().payload, b"hello world");
    }

    #[test]
    fn base64_noncanonical_tail_bits_rejected() {
        use base64::Engine as _;
        let b64 = base64::engine::general_purpose::URL_SAFE_NO_PAD;
        let template = parts_for(&big_payload(2500), 300)[0].clone();
        let gz_payload = b"hello world";
        let mut encoder = flate2::write::GzEncoder::new(Vec::new(), flate2::Compression::default());
        std::io::Write::write_all(&mut encoder, gz_payload).unwrap();
        let gz = encoder.finish().unwrap();
        let mut encoded = b64.encode(&gz);
        // 把最后一个字符换成另一个具有相同高位但尾比特非零的字符（仅当长度 %4 == 2/3 时有效）。
        let rem = encoded.len() % 4;
        assert!(rem == 2 || rem == 3, "unexpected len rem {rem}");
        let last = encoded.pop().unwrap();
        let mut chars: Vec<char> = b64.encode(&gz).chars().collect();
        let alphabet = b"ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz0123456789-_";
        let idx = alphabet.iter().position(|&c| c == last as u8).unwrap();
        // 修改最低位得到非规范尾比特（同一解码高位的另一种编码）
        let noncanon = alphabet[idx ^ 1] as char;
        let last_idx = chars.len() - 1;
        chars[last_idx] = noncanon;
        let altered: String = chars.into_iter().collect();
        assert_ne!(altered, b64.encode(&gz));
        let mut p = template.clone();
        p.total = 1;
        p.index = 1;
        p.data = altered;
        p.original_size = gz_payload.len() as u64;
        p.payload_hash = sha256_hex(gz_payload);
        let mut a = EnvelopeAssembler::new();
        let err = a.add_part(p).unwrap_err();
        assert!(matches!(err, EnvelopeError::Base64(_)), "{err:?}");
    }

    #[test]
    fn decompression_bomb_bounded() {
        use base64::Engine as _;
        let b64 = base64::engine::general_purpose::URL_SAFE_NO_PAD;
        let template = parts_for(&big_payload(2500), 300)[0].clone();
        // 10 MiB 的 0，gzip 后很小；声明 1000 字节
        let big = vec![0u8; 10 * 1024 * 1024];
        let mut encoder = flate2::write::GzEncoder::new(Vec::new(), flate2::Compression::default());
        std::io::Write::write_all(&mut encoder, &big).unwrap();
        let gz = encoder.finish().unwrap();
        assert!(gz.len() < 100_000);
        let mut p = template.clone();
        p.total = 1;
        p.index = 1;
        p.data = b64.encode(&gz);
        p.original_size = 1000;
        p.payload_hash = "0".repeat(64);
        let mut a = EnvelopeAssembler::new();
        let err = a.add_part(p).unwrap_err();
        assert_eq!(err, EnvelopeError::DecompressedTooLarge);
        assert_eq!(a.session_count(), 0);
        // 声明上限之外（>128MiB）在 ValidatePart 就被拒
        let mut p = template.clone();
        p.original_size = MAX_PAYLOAD_BYTES + 1;
        let mut a = EnvelopeAssembler::new();
        assert_eq!(
            a.add_part(p).unwrap_err(),
            EnvelopeError::PartDeclaredSizeTooLarge
        );
    }

    #[test]
    fn reset_clears_sessions() {
        let parts = parts_for(&big_payload(4000), 300);
        let mut a = EnvelopeAssembler::new();
        for p in &parts[..2] {
            a.add_part(p.clone()).unwrap();
        }
        assert!(a.session_count() >= 1);
        a.reset();
        assert_eq!(a.session_count(), 0);
        assert_eq!(a.buffered_chars(), 0);
        assert!(a.in_progress_sessions().is_empty());
        // 重置后从同一块重新开始可以完整组装
        let mut done = None;
        for p in &parts {
            let r = a.add_part(p.clone()).unwrap();
            if r.complete {
                done = r.package;
            }
        }
        assert_eq!(done.unwrap().payload, big_payload(4000));
    }

    #[test]
    fn limits_evict_least_recently_updated() {
        let mk = |kind: u8, id_seed: u64| -> Vec<EnvelopePart> {
            let mut payload = big_payload(1500);
            payload[0] = kind;
            let mut pkg = package(TransferKind::Files, "x.bin", &payload);
            pkg.name = format!("p{id_seed}");
            encode_parts(&pkg, 200)
                .unwrap()
                .iter()
                .map(|t| try_parse(t).unwrap())
                .collect()
        };
        let a_parts = mk(1, 1);
        let b_parts = mk(2, 2);
        let c_parts = mk(3, 3);
        assert!(a_parts.len() >= 3 && b_parts.len() >= 2 && c_parts.len() >= 2);
        let limits = AssemblerLimits {
            max_sessions: 2,
            max_total_data_chars: 1_000_000,
        };
        let mut asm = EnvelopeAssembler::with_limits(limits);
        asm.add_part(a_parts[0].clone()).unwrap();
        std::thread::sleep(std::time::Duration::from_millis(2));
        asm.add_part(b_parts[0].clone()).unwrap();
        std::thread::sleep(std::time::Duration::from_millis(2));
        // 更新 A（新块刷新其 last_update，使其成为最新）
        asm.add_part(a_parts[1].clone()).unwrap();
        assert_eq!(asm.session_count(), 2);
        // 新会话 C 超会话数 → 淘汰最旧的 B
        let r = asm.add_part(c_parts[0].clone()).unwrap();
        assert_eq!(r.total_parts, c_parts.len() as u32);
        assert_eq!(asm.session_count(), 2);
        assert!(asm.try_get_progress(&a_parts[0].id).is_some());
        assert!(asm.try_get_progress(&c_parts[0].id).is_some());
        assert!(asm.try_get_progress(&b_parts[0].id).is_none());
        // A 能完成
        for p in &a_parts[2..] {
            asm.add_part(p.clone()).unwrap();
        }
        assert!(asm.try_get_progress(&a_parts[0].id).is_none());
        // C 完成
        for p in &c_parts[1..] {
            asm.add_part(p.clone()).unwrap();
        }
        // B 被淘汰后，后续块从 1 开始重新计；等到的块不会再完成（不阻塞）
        let r = asm.add_part(b_parts[1].clone()).unwrap();
        assert!(!r.complete);
        assert_eq!(r.received_parts, 1);
    }

    #[test]
    fn limits_total_chars_and_single_part_too_big() {
        let parts = parts_for(&big_payload(3000), 300);
        let chunk_len = parts[0].data.len();
        assert!(chunk_len > 0);
        assert!(parts.len() > 1);
        for c in &parts[..parts.len() - 1] {
            assert_eq!(c.data.len(), chunk_len);
        }
        let last_len = parts.last().unwrap().data.len();
        assert!(last_len > 0 && last_len <= chunk_len, "last_len={last_len}");
        // 总字符上限：只够 1 块 + 少量
        let limits = AssemblerLimits {
            max_sessions: 8,
            max_total_data_chars: chunk_len + 10,
        };
        let other = parts_for(&big_payload(2000), 300);
        let mut asm = EnvelopeAssembler::with_limits(limits);
        asm.add_part(parts[0].clone()).unwrap();
        // 另一个会话的块放不下 → 淘汰最旧的 A 来容纳 B（LRU）
        asm.add_part(other[0].clone()).unwrap();
        assert_eq!(asm.session_count(), 1);
        assert!(asm.try_get_progress(&other[0].id).is_some());
        assert!(asm.try_get_progress(&parts[0].id).is_none());
        // 单块超过总量上限 → 直接拒绝
        let tiny = AssemblerLimits {
            max_sessions: 8,
            max_total_data_chars: 10,
        };
        let mut asm2 = EnvelopeAssembler::with_limits(tiny);
        let err = asm2.add_part(parts[0].clone()).unwrap_err();
        assert!(
            matches!(err, EnvelopeError::CapacityExceeded { .. }),
            "{err:?}"
        );
        assert_eq!(asm2.session_count(), 0);
        // 默认限额足够宽
        let d = AssemblerLimits::default();
        assert!(d.max_total_data_chars >= 400 * 1024 * 1024);
        assert!(d.max_sessions >= 32);
    }

    #[test]
    fn progress_missing_text() {
        let parts = parts_for(&big_payload(4000), 250);
        assert!(parts.len() >= 4);
        let mut a = EnvelopeAssembler::new();
        a.add_part(parts[2].clone()).unwrap();
        a.add_part(parts[0].clone()).unwrap();
        let p = a.try_get_progress(&parts[0].id).unwrap();
        let missing: Vec<u32> = (0..parts.len() as u32)
            .filter(|i| *i != 0 && *i != 2)
            .map(|i| i + 1)
            .collect();
        assert_eq!(p.missing_parts, missing);
        assert_eq!(
            p.missing_text(),
            missing
                .iter()
                .map(u32::to_string)
                .collect::<Vec<_>>()
                .join(",")
        );
        assert!(!p.is_stalled_at(p.last_update, 15000));
        assert!(p.is_stalled_at(
            p.last_update + std::time::Duration::from_millis(15000),
            15000
        ));
        let sessions = a.in_progress_sessions();
        assert_eq!(sessions.len(), 1);
        assert_eq!(sessions[0].id, parts[0].id);
    }
}
