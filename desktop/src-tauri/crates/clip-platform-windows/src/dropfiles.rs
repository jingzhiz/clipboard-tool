//! CF_HDROP 的 DROPFILES 结构构造与解析（纯逻辑，可单测）。
//!
//! 读取剪贴板时实际走 `DragQueryFileW`（见 worker.rs）；本模块只用于写入时构造 HGLOBAL
//! 字节以及在单测里验证构造结果。布局：
//!
//! ```text
//! DROPFILES { DWORD pFiles = 20; POINT pt = {0,0}; BOOL fNC = FALSE; BOOL fWide = TRUE; }
//! 之后：每个路径的 UTF-16LE 码元 + 0x0000，最后一个路径之后再加一个额外的 0x0000（双 NUL 结尾）。
//! ```
//!
//! 不写 `Preferred DropEffect`（剪切意图）；收到 CF_HDROP 时也从不读/解释它，剪切一律按复制处理。

#[cfg(test)]
use std::ffi::OsString;
use std::os::windows::ffi::OsStrExt;
#[cfg(test)]
use std::os::windows::ffi::OsStringExt;
use std::path::PathBuf;

pub(crate) const DROPFILES_HEADER_LEN: usize = 20;

/// 构造 CF_HDROP 的 HGLOBAL 内容（宽字符、双 NUL 结尾、绝对路径原样写入）。
pub(crate) fn build_dropfiles(paths: &[PathBuf]) -> Result<Vec<u8>, String> {
    let mut units: Vec<u16> = Vec::new();
    for path in paths {
        let wide: Vec<u16> = path.as_os_str().encode_wide().collect();
        if wide.contains(&0) {
            return Err("文件路径包含内嵌 NUL，无法写入 CF_HDROP".to_string());
        }
        units.extend_from_slice(&wide);
        units.push(0);
    }
    // 列表结束：额外的 0（即使 paths 为空也保留双 NUL）。
    units.push(0);

    let total = DROPFILES_HEADER_LEN
        .checked_add(units.len() * 2)
        .ok_or_else(|| "CF_HDROP 数据过大".to_string())?;
    let mut out = Vec::new();
    out.try_reserve_exact(total)
        .map_err(|_| "CF_HDROP 数据过大，内存分配失败".to_string())?;
    out.resize(DROPFILES_HEADER_LEN, 0u8);

    // DROPFILES { pFiles=20, pt.x=0, pt.y=0, fNC=0, fWide=1 }
    out[0..4].copy_from_slice(&(DROPFILES_HEADER_LEN as u32).to_le_bytes());
    out[16..20].copy_from_slice(&1u32.to_le_bytes());

    for unit in &units {
        out.extend_from_slice(&unit.to_le_bytes());
    }
    Ok(out)
}

/// 解析一段 DROPFILES 字节（仅供单测/诊断；只支持 fWide=TRUE）。
#[cfg(test)]
pub(crate) fn parse_dropfiles(bytes: &[u8]) -> Result<Vec<PathBuf>, String> {
    if bytes.len() < DROPFILES_HEADER_LEN {
        return Err("DROPFILES 数据过短".to_string());
    }
    let p_files = u32::from_le_bytes([bytes[0], bytes[1], bytes[2], bytes[3]]) as usize;
    if p_files < DROPFILES_HEADER_LEN || p_files > bytes.len() {
        return Err(format!("DROPFILES.pFiles={p_files} 非法"));
    }
    let f_wide = u32::from_le_bytes([bytes[16], bytes[17], bytes[18], bytes[19]]);
    if f_wide == 0 {
        return Err("DROPFILES.fWide=FALSE（ANSI 列表）不受支持".to_string());
    }
    let data = &bytes[p_files..];
    if data.len() % 2 != 0 {
        return Err("DROPFILES 宽字符区长度为奇数".to_string());
    }
    let mut units: Vec<u16> = data
        .chunks_exact(2)
        .map(|c| u16::from_le_bytes([c[0], c[1]]))
        .collect();
    let mut paths = Vec::new();
    let mut start = 0usize;
    loop {
        let Some(rel_end) = units[start..].iter().position(|&u| u == 0) else {
            return Err("DROPFILES 列表缺少 NUL 结尾".to_string());
        };
        let end = start + rel_end;
        if end == start {
            // 空字符串 → 列表结束（双 NUL 的后半），要求之后没有多余数据。
            if end + 1 != units.len() {
                return Err("DROPFILES 列表结束后仍有多余数据".to_string());
            }
            break;
        }
        paths.push(PathBuf::from(OsString::from_wide(&units[start..end])));
        start = end + 1;
        if start > units.len() {
            return Err("DROPFILES 列表缺少双 NUL 结尾".to_string());
        }
    }
    units.clear();
    Ok(paths)
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn header_layout_and_double_nul() {
        let paths = vec![
            PathBuf::from(r"C:\中文 目录\a.txt"),
            PathBuf::from(r"D:\b.bin"),
        ];
        let data = build_dropfiles(&paths).expect("构造应成功");
        // 头 20 字节：pFiles=20, pt=(0,0), fNC=0, fWide=1。
        assert_eq!(&data[0..4], &20u32.to_le_bytes());
        assert_eq!(&data[4..12], &[0u8; 8]);
        assert_eq!(&data[12..16], &0u32.to_le_bytes());
        assert_eq!(&data[16..20], &1u32.to_le_bytes());
        // 宽字符区 = 每个路径 UTF-16LE + NUL，最后再补一个 NUL。
        let mut expected: Vec<u16> = Vec::new();
        for p in &paths {
            expected.extend(p.as_os_str().encode_wide());
            expected.push(0);
        }
        expected.push(0);
        let payload = &data[20..];
        assert_eq!(payload.len(), expected.len() * 2);
        assert_eq!(&payload[payload.len() - 2..], &[0, 0]);
        let decoded: Vec<u16> = payload
            .chunks_exact(2)
            .map(|c| u16::from_le_bytes([c[0], c[1]]))
            .collect();
        assert_eq!(decoded, expected);
        // 没有 Preferred DropEffect 之类的额外格式（本函数只产出 DROPFILES 本体）。
        assert_eq!(data.len(), 20 + expected.len() * 2);
    }

    #[test]
    fn roundtrip_paths_and_empty_list() {
        let paths = vec![
            PathBuf::from(r"C:\Users\测试\桌面\报告 (1).docx"),
            PathBuf::from(r"\\server\share\folder"),
            PathBuf::from(r"D:\emoji_😀.png"),
        ];
        let data = build_dropfiles(&paths).expect("构造应成功");
        assert_eq!(parse_dropfiles(&data).expect("解析应成功"), paths);

        // 空列表：头 + 两个 NUL。
        let data = build_dropfiles(&[]).expect("构造应成功");
        assert_eq!(data.len(), 20 + 2);
        assert_eq!(&data[20..], &[0, 0]);
        assert!(parse_dropfiles(&data).expect("解析应成功").is_empty());
    }

    #[test]
    fn parse_rejects_malformed() {
        assert!(parse_dropfiles(&[]).is_err());
        // fWide = FALSE。
        let mut data = build_dropfiles(&[PathBuf::from(r"C:\a.txt")]).unwrap();
        data[16..20].copy_from_slice(&0u32.to_le_bytes());
        assert!(parse_dropfiles(&data).is_err());
        // 缺少双 NUL 结尾：去掉最后一个 NUL。
        let mut data = build_dropfiles(&[PathBuf::from(r"C:\a.txt")]).unwrap();
        data.truncate(data.len() - 2);
        // 最后一个单 NUL 仍在（作为路径结尾），但列表结束符没了 → 解析应报错。
        assert!(parse_dropfiles(&data).is_err());
        // pFiles 非法。
        let mut data = build_dropfiles(&[PathBuf::from(r"C:\a.txt")]).unwrap();
        data[0..4].copy_from_slice(&4u32.to_le_bytes());
        assert!(parse_dropfiles(&data).is_err());
    }

    #[test]
    fn build_rejects_embedded_nul() {
        use std::os::windows::ffi::OsStringExt;
        let bad = PathBuf::from(OsString::from_wide(&[b'a' as u16, 0, b'b' as u16]));
        assert!(build_dropfiles(&[bad]).is_err());
    }
}
