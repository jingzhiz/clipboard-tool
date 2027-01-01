//! CF_DIB / CF_DIBV5 的纯逻辑解析与构造（不触碰任何 Win32 句柄，可单测）。
//!
//! 读取规则（TECH_PLAN §3.1）：
//! - 支持 BITMAPCOREHEADER(12)、BITMAPINFOHEADER(40)、V2(52)、V3(56)、V4(108)、V5(124) 头；
//! - 支持 1/4/8/16/24/32 bpp；压缩只支持 BI_RGB / BI_BITFIELDS / BI_ALPHABITFIELDS；
//! - 负高度表示 top-down，行按 4 字节对齐；
//! - 32bpp 的 alpha 只有在头里显式给出非零 alpha mask（V3/V4/V5 头的 AlphaMask 字段，或
//!   BI_ALPHABITFIELDS 的第 4 个 mask）时才生效；40 字节头 BI_RGB/BI_BITFIELDS 的高字节
//!   一律按不透明处理（这是 Windows 剪贴板 CF_DIB 的常见情况，高字节常是垃圾）；
//! - `has_alpha` = 解码结果中至少一个像素的 alpha < 255（真正有透明像素）。
//!
//! 写入规则：
//! - 有透明：`encode_dib_v5` → 124 字节 BITMAPV5HEADER + 32bpp BI_BITFIELDS + straight BGRA；
//! - 无透明：`encode_dib_bgrx` → 40 字节 BITMAPINFOHEADER + 32bpp BI_RGB + BGRA（alpha 恒 0xFF）；
//! - 均采用 bottom-up、正高度、行 stride = width*4。

use clip_core::model::RgbaImage;

pub(crate) const BI_RGB: u32 = 0;
pub(crate) const BI_BITFIELDS: u32 = 3;
/// WinCE 时代的 BI_ALPHABITFIELDS；头里 4 个 mask（含 alpha）。wingdi.h 仍定义，值为 6。
pub(crate) const BI_ALPHABITFIELDS: u32 = 6;

/// `LCS_SRGB`（wingdi.h：0x73524742）。
const LCS_SRGB: u32 = 0x7352_4742;
/// `LCS_GM_IMAGES`（wingdi.h：4）。
const LCS_GM_IMAGES: u32 = 4;

pub(crate) const HEADER_INFO: usize = 40;
pub(crate) const HEADER_V5: usize = 124;

/// 解码后的 DIB（RGBA8，top-down 行主序）。
#[derive(Debug, Clone, PartialEq, Eq)]
pub(crate) struct DecodedDib {
    pub pixels: RgbaImage,
    pub has_alpha: bool,
}

// ---------------------------------------------------------------------------
// 小端读写辅助
// ---------------------------------------------------------------------------

fn read_u16(bytes: &[u8], offset: usize) -> Result<u16, String> {
    let end = offset
        .checked_add(2)
        .ok_or_else(|| "DIB 偏移溢出".to_string())?;
    let s = bytes
        .get(offset..end)
        .ok_or_else(|| format!("DIB 数据在偏移 {offset} 处被截断"))?;
    Ok(u16::from_le_bytes([s[0], s[1]]))
}

fn read_u32(bytes: &[u8], offset: usize) -> Result<u32, String> {
    let end = offset
        .checked_add(4)
        .ok_or_else(|| "DIB 偏移溢出".to_string())?;
    let s = bytes
        .get(offset..end)
        .ok_or_else(|| format!("DIB 数据在偏移 {offset} 处被截断"))?;
    Ok(u32::from_le_bytes([s[0], s[1], s[2], s[3]]))
}

fn read_i32(bytes: &[u8], offset: usize) -> Result<i32, String> {
    Ok(read_u32(bytes, offset)? as i32)
}

fn write_u16(out: &mut [u8], offset: usize, value: u16) {
    out[offset..offset + 2].copy_from_slice(&value.to_le_bytes());
}

fn write_u32(out: &mut [u8], offset: usize, value: u32) {
    out[offset..offset + 4].copy_from_slice(&value.to_le_bytes());
}

fn write_i32(out: &mut [u8], offset: usize, value: i32) {
    out[offset..offset + 4].copy_from_slice(&value.to_le_bytes());
}

/// 从按 bit mask 指定的通道提取 8 位值（mask 假定为连续位；缩放取整）。
fn extract_channel(value: u32, mask: u32) -> u8 {
    if mask == 0 {
        return 0;
    }
    let shift = mask.trailing_zeros();
    let bits = mask.count_ones();
    let raw = (value & mask) >> shift;
    if bits >= 8 {
        // 取最高 8 位（例如 10-10-10-2 或 11-11-10 之类）。
        (raw >> (bits - 8)) as u8
    } else {
        let max = (1u32 << bits) - 1;
        ((raw * 255 + max / 2) / max) as u8
    }
}

// ---------------------------------------------------------------------------
// 解码
// ---------------------------------------------------------------------------

/// 解析并解码一段 `CF_DIB` / `CF_DIBV5` 字节（BITMAPINFOHEADER 起，不含 BITMAPFILEHEADER）。
///
/// 返回 owned 的 RGBA 像素与 `has_alpha`；错误为可读的中文诊断信息（不 panic、不 unwrap）。
pub(crate) fn decode_dib(bytes: &[u8]) -> Result<DecodedDib, String> {
    if bytes.len() < 12 {
        return Err(format!("DIB 数据过短（{} 字节）", bytes.len()));
    }
    let header_size_u32 = read_u32(bytes, 0)?;
    let header_size = usize::try_from(header_size_u32).map_err(|_| "DIB 头长度非法".to_string())?;
    if header_size < 12 || header_size > bytes.len() {
        return Err(format!(
            "DIB 头长度 {header_size} 非法或超出数据长度 {}",
            bytes.len()
        ));
    }
    let known_header = matches!(header_size, 12 | 40 | 52 | 56 | 108 | 124);
    if !known_header && header_size < HEADER_V5 {
        return Err(format!("不支持的 DIB 头长度 {header_size}"));
    }

    let core_header = header_size == 12;
    let (width, height, bpp, compression, clr_used) = if core_header {
        let w = read_u16(bytes, 4)? as i32;
        let h = read_u16(bytes, 6)? as i32;
        let bits = read_u16(bytes, 10)?;
        (w, h, bits, BI_RGB, 0u32)
    } else {
        (
            read_i32(bytes, 4)?,
            read_i32(bytes, 8)?,
            read_u16(bytes, 14)?,
            read_u32(bytes, 16)?,
            read_u32(bytes, 32)?,
        )
    };

    if width <= 0 {
        return Err(format!("DIB 宽度非法：{width}"));
    }
    if height == 0 || height == i32::MIN {
        return Err(format!("DIB 高度非法：{height}"));
    }
    let top_down = height < 0;
    let width_u = width as u32;
    let height_u = height.unsigned_abs();
    let w = width_u as usize;
    let h = height_u as usize;

    if !matches!(bpp, 1 | 4 | 8 | 16 | 24 | 32) {
        return Err(format!("不支持的 DIB 位深：{bpp} bpp"));
    }
    if !matches!(compression, BI_RGB | BI_BITFIELDS | BI_ALPHABITFIELDS) {
        return Err(format!(
            "不支持的 DIB 压缩方式 {compression}（仅支持 BI_RGB/BI_BITFIELDS/BI_ALPHABITFIELDS；RLE/JPEG/PNG 压缩的 DIB 无法直接解析）"
        ));
    }
    let is_bitfields = compression == BI_BITFIELDS || compression == BI_ALPHABITFIELDS;
    if is_bitfields && !matches!(bpp, 16 | 32) {
        return Err(format!("BI_BITFIELDS 仅支持 16/32 bpp，实际 {bpp} bpp"));
    }
    if core_header && bpp < 24 && !matches!(bpp, 1 | 4 | 8) {
        return Err(format!("不支持的 DIB 位深：{bpp} bpp"));
    }

    // ---- 颜色 mask ----
    // V3(56)/V4(108)/V5(124) 及更长头的 40..56 偏移是 R/G/B/A mask；
    // V2(52) 只有 RGB；40 字节头的 BI_BITFIELDS/BI_ALPHABITFIELDS 的 mask 跟在头后。
    let mut red_mask = 0u32;
    let mut green_mask = 0u32;
    let mut blue_mask = 0u32;
    let mut alpha_mask = 0u32;
    let mut extra_masks_len = 0usize;
    if header_size >= 56 {
        red_mask = read_u32(bytes, 40)?;
        green_mask = read_u32(bytes, 44)?;
        blue_mask = read_u32(bytes, 48)?;
        alpha_mask = read_u32(bytes, 52)?;
    } else if header_size == 52 {
        red_mask = read_u32(bytes, 40)?;
        green_mask = read_u32(bytes, 44)?;
        blue_mask = read_u32(bytes, 48)?;
    } else if header_size == 40 && is_bitfields {
        red_mask = read_u32(bytes, 40)?;
        green_mask = read_u32(bytes, 44)?;
        blue_mask = read_u32(bytes, 48)?;
        extra_masks_len = 12;
        if compression == BI_ALPHABITFIELDS {
            alpha_mask = read_u32(bytes, 52)?;
            extra_masks_len = 16;
        }
    }

    if is_bitfields {
        if red_mask == 0 && green_mask == 0 && blue_mask == 0 {
            return Err("BI_BITFIELDS 的 R/G/B mask 全为 0".to_string());
        }
    } else {
        // BI_RGB：16bpp 固定 X1R5G5B5，32bpp 固定 BGRX。
        match bpp {
            16 => {
                red_mask = 0x7C00;
                green_mask = 0x03E0;
                blue_mask = 0x001F;
            }
            32 => {
                red_mask = 0x00FF_0000;
                green_mask = 0x0000_FF00;
                blue_mask = 0x0000_00FF;
            }
            _ => {}
        }
    }
    // alpha 仅对 16/32bpp 且 mask 显式非零时生效（V3+/BI_ALPHABITFIELDS）。40 字节头 BI_RGB 的高字节忽略。
    let alpha_explicit = alpha_mask != 0 && matches!(bpp, 16 | 32);

    // ---- 调色板与像素偏移 ----
    let palette_entry_size = if core_header { 3usize } else { 4usize };
    let masks_end = header_size
        .checked_add(extra_masks_len)
        .ok_or_else(|| "DIB 头偏移溢出".to_string())?;
    if masks_end > bytes.len() {
        return Err("DIB 的 BITFIELDS mask 数据被截断".to_string());
    }
    let mut palette_count = 0usize;
    let mut pixel_offset = masks_end;
    if bpp <= 8 {
        let max_colors = 1usize << bpp;
        palette_count = if clr_used == 0 {
            max_colors
        } else {
            (clr_used as usize).min(max_colors)
        };
        let palette_bytes = palette_count
            .checked_mul(palette_entry_size)
            .ok_or_else(|| "DIB 调色板大小溢出".to_string())?;
        pixel_offset = masks_end
            .checked_add(palette_bytes)
            .ok_or_else(|| "DIB 调色板偏移溢出".to_string())?;
        if pixel_offset > bytes.len() {
            return Err(format!(
                "DIB 调色板数据被截断（需要 {palette_count} 项，每项 {palette_entry_size} 字节）"
            ));
        }
    }
    if pixel_offset > bytes.len() {
        return Err("DIB 像素数据偏移超出数据长度".to_string());
    }
    // 调色板元素统一存成 [R,G,B]；RGBQUAD 与 RGBTRIPLE 在磁盘上的前三字节都是 B,G,R。
    let mut palette: Vec<[u8; 3]> = Vec::new();
    if bpp <= 8 {
        palette.reserve_exact(palette_count);
        for i in 0..palette_count {
            let base = masks_end + i * palette_entry_size;
            palette.push([bytes[base + 2], bytes[base + 1], bytes[base]]);
        }
    }

    // ---- 行与像素 ----
    let row_bits = w
        .checked_mul(bpp as usize)
        .ok_or_else(|| "DIB 行宽溢出".to_string())?;
    let stride = row_bits
        .checked_add(31)
        .ok_or_else(|| "DIB 行宽溢出".to_string())?
        / 32
        * 4;
    let pixel_data_len = stride
        .checked_mul(h)
        .ok_or_else(|| "DIB 像素数据大小溢出".to_string())?;
    let pixel_end = pixel_offset
        .checked_add(pixel_data_len)
        .ok_or_else(|| "DIB 像素数据偏移溢出".to_string())?;
    if pixel_end > bytes.len() {
        return Err(format!(
            "DIB 像素数据被截断（需要 {pixel_data_len} 字节，实际只有 {} 字节）",
            bytes.len().saturating_sub(pixel_offset)
        ));
    }
    let pixel_count = w
        .checked_mul(h)
        .ok_or_else(|| "DIB 像素数溢出".to_string())?;
    let rgba_len = pixel_count
        .checked_mul(4)
        .ok_or_else(|| "DIB 像素缓冲大小溢出".to_string())?;
    let mut out: Vec<u8> = Vec::new();
    out.try_reserve_exact(rgba_len)
        .map_err(|_| format!("DIB 像素缓冲分配失败（{width_u}x{height_u}）"))?;

    let mut any_alpha = false;
    for y in 0..h {
        let src_row = if top_down { y } else { h - 1 - y };
        let row_start = pixel_offset + src_row * stride;
        let row = &bytes[row_start..row_start + stride];
        match bpp {
            1 | 4 | 8 => {
                for x in 0..w {
                    let idx = match bpp {
                        8 => row[x] as usize,
                        4 => {
                            let b = row[x / 2];
                            if x % 2 == 0 {
                                (b >> 4) as usize
                            } else {
                                (b & 0x0F) as usize
                            }
                        }
                        _ => {
                            let b = row[x / 8];
                            ((b >> (7 - (x % 8))) & 1) as usize
                        }
                    };
                    let rgb = palette.get(idx).ok_or_else(|| {
                        format!("DIB 调色板索引越界：{idx}（调色板只有 {palette_count} 项）")
                    })?;
                    out.extend_from_slice(&[rgb[0], rgb[1], rgb[2], 0xFF]);
                }
            }
            24 => {
                for x in 0..w {
                    let p = &row[x * 3..x * 3 + 3];
                    out.extend_from_slice(&[p[2], p[1], p[0], 0xFF]);
                }
            }
            16 | 32 => {
                let bytes_per_pixel = (bpp / 8) as usize;
                for x in 0..w {
                    let p = &row[x * bytes_per_pixel..x * bytes_per_pixel + bytes_per_pixel];
                    let value = if bpp == 16 {
                        u16::from_le_bytes([p[0], p[1]]) as u32
                    } else {
                        u32::from_le_bytes([p[0], p[1], p[2], p[3]])
                    };
                    let r = extract_channel(value, red_mask);
                    let g = extract_channel(value, green_mask);
                    let b = extract_channel(value, blue_mask);
                    let a = if alpha_explicit {
                        extract_channel(value, alpha_mask)
                    } else {
                        0xFF
                    };
                    if a != 0xFF {
                        any_alpha = true;
                    }
                    out.extend_from_slice(&[r, g, b, a]);
                }
            }
            _ => unreachable!("bpp 已在前文校验"),
        }
    }

    Ok(DecodedDib {
        pixels: RgbaImage::new(width_u, height_u, out),
        has_alpha: any_alpha,
    })
}

// ---------------------------------------------------------------------------
// 编码
// ---------------------------------------------------------------------------

fn validate_for_encode(pixels: &RgbaImage) -> Result<usize, String> {
    if pixels.width == 0 || pixels.height == 0 {
        return Err("图像尺寸为 0，无法构造 DIB".to_string());
    }
    if pixels.width > i32::MAX as u32 || pixels.height > i32::MAX as u32 {
        return Err("图像尺寸超出 DIB 可表示范围".to_string());
    }
    let expected = (pixels.width as usize)
        .checked_mul(pixels.height as usize)
        .and_then(|n| n.checked_mul(4))
        .ok_or_else(|| "图像尺寸溢出".to_string())?;
    if pixels.data.len() != expected {
        return Err(format!(
            "RGBA 像素数据长度 {} 与 {}x{} 不符",
            pixels.data.len(),
            pixels.width,
            pixels.height
        ));
    }
    let bytes = expected;
    if bytes > u32::MAX as usize {
        return Err("图像过大，超出 DIB 的 32 位大小字段".to_string());
    }
    Ok(bytes)
}

/// 把 RGBA 像素按 bottom-up、BGRA 顺序写入 `dst`（每行 `width*4` 字节）。
fn write_bgra_rows(dst: &mut [u8], pixels: &RgbaImage, force_opaque: bool) {
    let w = pixels.width as usize;
    let h = pixels.height as usize;
    let stride = w * 4;
    for y in 0..h {
        let src = &pixels.data[y * stride..(y + 1) * stride];
        let dst_start = (h - 1 - y) * stride;
        let row = &mut dst[dst_start..dst_start + stride];
        for x in 0..w {
            let s = &src[x * 4..x * 4 + 4];
            row[x * 4] = s[2];
            row[x * 4 + 1] = s[1];
            row[x * 4 + 2] = s[0];
            row[x * 4 + 3] = if force_opaque { 0xFF } else { s[3] };
        }
    }
}

/// 构造不透明 CF_DIB：40 字节 BITMAPINFOHEADER、32bpp BI_RGB、bottom-up，alpha 字节恒 0xFF。
pub(crate) fn encode_dib_bgrx(pixels: &RgbaImage) -> Result<Vec<u8>, String> {
    let image_bytes = validate_for_encode(pixels)?;
    let mut out = vec![0u8; HEADER_INFO + image_bytes];
    write_u32(&mut out, 0, HEADER_INFO as u32);
    write_i32(&mut out, 4, pixels.width as i32);
    write_i32(&mut out, 8, pixels.height as i32); // 正高度 = bottom-up
    write_u16(&mut out, 12, 1);
    write_u16(&mut out, 14, 32);
    write_u32(&mut out, 16, BI_RGB);
    write_u32(&mut out, 20, image_bytes as u32);
    write_bgra_rows(&mut out[HEADER_INFO..], pixels, true);
    Ok(out)
}

/// 构造带 alpha 的 CF_DIBV5：124 字节 BITMAPV5HEADER、32bpp BI_BITFIELDS、bottom-up、straight alpha。
pub(crate) fn encode_dib_v5(pixels: &RgbaImage) -> Result<Vec<u8>, String> {
    let image_bytes = validate_for_encode(pixels)?;
    let mut out = vec![0u8; HEADER_V5 + image_bytes];
    write_u32(&mut out, 0, HEADER_V5 as u32);
    write_i32(&mut out, 4, pixels.width as i32);
    write_i32(&mut out, 8, pixels.height as i32);
    write_u16(&mut out, 12, 1);
    write_u16(&mut out, 14, 32);
    write_u32(&mut out, 16, BI_BITFIELDS);
    write_u32(&mut out, 20, image_bytes as u32);
    write_u32(&mut out, 40, 0x00FF_0000); // bV5RedMask
    write_u32(&mut out, 44, 0x0000_FF00); // bV5GreenMask
    write_u32(&mut out, 48, 0x0000_00FF); // bV5BlueMask
    write_u32(&mut out, 52, 0xFF00_0000); // bV5AlphaMask
    write_u32(&mut out, 56, LCS_SRGB); // bV5CSType
                                       // bV5Endpoints(60..96)、Gamma(96..108) 保持 0（LCS_SRGB 时端点被忽略）。
    write_u32(&mut out, 108, LCS_GM_IMAGES); // bV5Intent
                                             // bV5ProfileData/bV5ProfileSize/bV5Reserved 保持 0。
    write_bgra_rows(&mut out[HEADER_V5..], pixels, false);
    Ok(out)
}

/// 返回一段原始剪贴板 DIB 是否声明了显式 alpha（供诊断/测试用）。
#[allow(dead_code)]
pub(crate) fn dib_declares_alpha(bytes: &[u8]) -> bool {
    if bytes.len() < 56 {
        return false;
    }
    let header_size = read_u32(bytes, 0).unwrap_or(0) as usize;
    let compression = read_u32(bytes, 16).unwrap_or(0);
    if header_size >= 56 {
        read_u32(bytes, 52).unwrap_or(0) != 0
    } else {
        header_size == 40
            && compression == BI_ALPHABITFIELDS
            && bytes.len() >= 56
            && read_u32(bytes, 52).unwrap_or(0) != 0
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    fn hdr40(w: i32, h: i32, bpp: u16, comp: u32, size_image: u32, clr_used: u32) -> Vec<u8> {
        let mut b = vec![0u8; 40];
        write_u32(&mut b, 0, 40);
        write_i32(&mut b, 4, w);
        write_i32(&mut b, 8, h);
        write_u16(&mut b, 12, 1);
        write_u16(&mut b, 14, bpp);
        write_u32(&mut b, 16, comp);
        write_u32(&mut b, 20, size_image);
        write_u32(&mut b, 32, clr_used);
        b
    }

    fn v5_header(w: i32, h: i32, comp: u32) -> Vec<u8> {
        let mut b = vec![0u8; 124];
        write_u32(&mut b, 0, 124);
        write_i32(&mut b, 4, w);
        write_i32(&mut b, 8, h);
        write_u16(&mut b, 12, 1);
        write_u16(&mut b, 14, 32);
        write_u32(&mut b, 16, comp);
        write_u32(&mut b, 20, (w.abs() * h.abs() * 4) as u32);
        write_u32(&mut b, 40, 0x00FF_0000);
        write_u32(&mut b, 44, 0x0000_FF00);
        write_u32(&mut b, 48, 0x0000_00FF);
        write_u32(&mut b, 52, 0xFF00_0000);
        write_u32(&mut b, 56, LCS_SRGB);
        write_u32(&mut b, 108, LCS_GM_IMAGES);
        b
    }

    #[test]
    fn decode_24bpp_bottom_up_with_row_padding() {
        // 2x2、24bpp、BI_RGB、bottom-up。stride = 8（6 字节像素 + 2 字节填充）。
        let mut d = hdr40(2, 2, 24, BI_RGB, 16, 0);
        // 文件里先存最下面一行：像素 (B,G,R) = (3,2,1), (30,20,10)
        d.extend_from_slice(&[3, 2, 1, 30, 20, 10, 0, 0]);
        // 再存最上面一行：(B,G,R) = (6,5,4), (60,50,40)
        d.extend_from_slice(&[6, 5, 4, 60, 50, 40, 0, 0]);
        let out = decode_dib(&d).expect("解码应成功");
        assert_eq!((out.pixels.width, out.pixels.height), (2, 2));
        assert!(!out.has_alpha);
        assert_eq!(
            out.pixels.data,
            vec![
                4, 5, 6, 255, 40, 50, 60, 255, // 顶行
                1, 2, 3, 255, 10, 20, 30, 255, // 底行
            ]
        );
    }

    #[test]
    fn decode_32bpp_bih_rgb_ignores_high_byte() {
        // 40 字节头、BI_RGB、32bpp：高字节是垃圾（这里故意给 0x00），必须按不透明处理。
        let mut d = hdr40(1, 1, 32, BI_RGB, 4, 0);
        d.extend_from_slice(&[4, 5, 6, 0]);
        let out = decode_dib(&d).expect("解码应成功");
        assert_eq!(out.pixels.data, vec![6, 5, 4, 255]);
        assert!(!out.has_alpha);
    }

    #[test]
    fn decode_v5_alpha_mask_and_top_down() {
        // 2x1、32bpp、top-down（负高度）、V5 + BI_BITFIELDS + alpha mask。
        let mut d = v5_header(2, -1, BI_BITFIELDS);
        d.extend_from_slice(&[3, 2, 1, 0, 30, 20, 10, 255]);
        let out = decode_dib(&d).expect("解码应成功");
        assert!(out.has_alpha);
        assert_eq!(out.pixels.data, vec![1, 2, 3, 0, 10, 20, 30, 255]);
    }

    #[test]
    fn decode_v5_without_alpha_mask_ignores_alpha() {
        // V5 头但 AlphaMask=0：32bpp 的高字节仍按不透明处理。
        let mut d = v5_header(1, 1, BI_BITFIELDS);
        write_u32(&mut d, 52, 0);
        d.extend_from_slice(&[4, 5, 6, 7]);
        let out = decode_dib(&d).expect("解码应成功");
        assert_eq!(out.pixels.data, vec![6, 5, 4, 255]);
        assert!(!out.has_alpha);
    }

    #[test]
    fn decode_v4_header_alpha_mask_is_respected() {
        // 108 字节 BITMAPV4HEADER 同样带 alpha mask；alpha=128 应被保留。
        let mut d = vec![0u8; 108];
        write_u32(&mut d, 0, 108);
        write_i32(&mut d, 4, 1);
        write_i32(&mut d, 8, 1);
        write_u16(&mut d, 12, 1);
        write_u16(&mut d, 14, 32);
        write_u32(&mut d, 16, BI_BITFIELDS);
        write_u32(&mut d, 40, 0x00FF_0000);
        write_u32(&mut d, 44, 0x0000_FF00);
        write_u32(&mut d, 48, 0x0000_00FF);
        write_u32(&mut d, 52, 0xFF00_0000);
        d.extend_from_slice(&[1, 2, 3, 128]);
        let out = decode_dib(&d).expect("解码应成功");
        assert!(out.has_alpha);
        assert_eq!(out.pixels.data, vec![3, 2, 1, 128]);
    }

    #[test]
    fn decode_16bpp_555_and_bitfields() {
        // BI_RGB 16bpp = X1R5G5B5。
        let mut d = hdr40(2, 1, 16, BI_RGB, 4, 0);
        d.extend_from_slice(&0x7C00u16.to_le_bytes()); // 红
        d.extend_from_slice(&0x001Fu16.to_le_bytes()); // 蓝
        let out = decode_dib(&d).expect("解码应成功");
        assert_eq!(out.pixels.data, vec![255, 0, 0, 255, 0, 0, 255, 255]);

        // 40 字节头 + BI_BITFIELDS 的 3 个 mask 跟在头后（16bpp 5-6-5 重排）。
        let mut d = hdr40(2, 1, 16, BI_BITFIELDS, 4, 0);
        d.extend_from_slice(&0xF800u32.to_le_bytes());
        d.extend_from_slice(&0x07E0u32.to_le_bytes());
        d.extend_from_slice(&0x001Fu32.to_le_bytes());
        d.extend_from_slice(&0xF800u16.to_le_bytes());
        d.extend_from_slice(&0x07E0u16.to_le_bytes());
        let out = decode_dib(&d).expect("解码应成功");
        assert_eq!(out.pixels.data, vec![255, 0, 0, 255, 0, 255, 0, 255]);
    }

    #[test]
    fn decode_8bpp_palette() {
        // 8bpp、2x2、clr_used=2（黑、白），每行 stride=4。
        let mut d = hdr40(2, 2, 8, BI_RGB, 8, 2);
        d.extend_from_slice(&[0, 0, 0, 0]); // 调色板[0] = 黑
        d.extend_from_slice(&[255, 255, 255, 0]); // 调色板[1] = 白
        d.extend_from_slice(&[0, 1, 0, 0]); // 底行
        d.extend_from_slice(&[1, 0, 0, 0]); // 顶行
        let out = decode_dib(&d).expect("解码应成功");
        assert_eq!(
            out.pixels.data,
            vec![255, 255, 255, 255, 0, 0, 0, 255, 0, 0, 0, 255, 255, 255, 255, 255]
        );
    }

    #[test]
    fn decode_4bpp_and_1bpp() {
        // 4bpp 1x1，调色板 2 项，索引 1 = 红。
        let mut d = hdr40(1, 1, 4, BI_RGB, 4, 2);
        d.extend_from_slice(&[255, 0, 0, 0]); // 索引 0 = 蓝
        d.extend_from_slice(&[0, 0, 255, 0]); // 索引 1 = 红
        d.extend_from_slice(&[0x10, 0, 0, 0]); // 高 nibble = 索引 1
        let out = decode_dib(&d).expect("解码应成功");
        assert_eq!(out.pixels.data, vec![255, 0, 0, 255]);

        // 1bpp 1x1，调色板 2 项，索引 1 = 绿。
        let mut d = hdr40(1, 1, 1, BI_RGB, 4, 2);
        d.extend_from_slice(&[0, 0, 0, 0]);
        d.extend_from_slice(&[0, 255, 0, 0]);
        d.extend_from_slice(&[0x80, 0, 0, 0]);
        let out = decode_dib(&d).expect("解码应成功");
        assert_eq!(out.pixels.data, vec![0, 255, 0, 255]);
    }

    #[test]
    fn decode_core_header_24bpp() {
        // 12 字节 BITMAPCOREHEADER：宽、高为 u16，24bpp，调色板项 3 字节（这里不需要）。
        let mut d = vec![0u8; 12];
        write_u32(&mut d, 0, 12);
        write_u16(&mut d, 4, 1);
        write_u16(&mut d, 6, 1);
        write_u16(&mut d, 8, 1);
        write_u16(&mut d, 10, 24);
        d.extend_from_slice(&[1, 2, 3, 0]); // B,G,R + 1 字节填充
        let out = decode_dib(&d).expect("解码应成功");
        assert_eq!(out.pixels.data, vec![3, 2, 1, 255]);
        assert!(!out.has_alpha);
    }

    #[test]
    fn decode_alpha_bitfields_40_header() {
        // BI_ALPHABITFIELDS(6)：40 字节头 + 4 个 mask（R,G,B,A），16bpp ARGB1555。
        let mut d = hdr40(1, 1, 16, BI_ALPHABITFIELDS, 4, 0);
        d.extend_from_slice(&0x7C00u32.to_le_bytes());
        d.extend_from_slice(&0x03E0u32.to_le_bytes());
        d.extend_from_slice(&0x001Fu32.to_le_bytes());
        d.extend_from_slice(&0x8000u32.to_le_bytes());
        // A=1,R=31,G=0,B=0；16bpp 行按 4 字节对齐，后面 2 字节是填充。
        d.extend_from_slice(&0xFC00u16.to_le_bytes());
        d.extend_from_slice(&[0, 0]);
        let out = decode_dib(&d).expect("解码应成功");
        // alpha 位为 1 → 255（不透明）；`has_alpha` 表示“至少一个像素 alpha<255”，故此处为 false。
        assert!(!out.has_alpha);
        assert_eq!(out.pixels.data, vec![255, 0, 0, 255]); // 1 位 alpha 缩放到 255

        // alpha 位为 0 → 完全透明。
        let mut d = hdr40(1, 1, 16, BI_ALPHABITFIELDS, 4, 0);
        d.extend_from_slice(&0x7C00u32.to_le_bytes());
        d.extend_from_slice(&0x03E0u32.to_le_bytes());
        d.extend_from_slice(&0x001Fu32.to_le_bytes());
        d.extend_from_slice(&0x8000u32.to_le_bytes());
        d.extend_from_slice(&0x7C00u16.to_le_bytes());
        d.extend_from_slice(&[0, 0]);
        let out = decode_dib(&d).expect("解码应成功");
        assert!(out.has_alpha);
        assert_eq!(out.pixels.data, vec![255, 0, 0, 0]);
    }

    #[test]
    fn decode_rejects_truncated_and_unsupported() {
        // 截断：头声称 2x2 24bpp，但只有 1 行像素。
        let mut d = hdr40(2, 2, 24, BI_RGB, 16, 0);
        d.extend_from_slice(&[0u8; 8]);
        assert!(decode_dib(&d).is_err());
        // RLE8 压缩不支持。
        let d = hdr40(2, 2, 8, 1, 0, 0);
        assert!(decode_dib(&d).is_err());
        // 太短。
        assert!(decode_dib(&[1, 2, 3]).is_err());
        // 宽 0。
        let d = hdr40(0, 1, 24, BI_RGB, 4, 0);
        assert!(decode_dib(&d).is_err());
        // 调色板索引越界。
        let mut d = hdr40(1, 1, 8, BI_RGB, 4, 1);
        d.extend_from_slice(&[0, 0, 0, 0]);
        d.extend_from_slice(&[5, 0, 0, 0]);
        assert!(decode_dib(&d).is_err());
    }

    fn rgba(w: u32, h: u32, data: &[u8]) -> RgbaImage {
        RgbaImage::new(w, h, data.to_vec())
    }

    #[test]
    fn encode_v5_roundtrip_with_alpha() {
        // 2x2：左上透明红，右上半透明绿，左下不透明蓝，右下全不透明白。
        let img = rgba(
            2,
            2,
            &[
                255, 0, 0, 0, 0, 255, 0, 128, 0, 0, 255, 255, 255, 255, 255, 255,
            ],
        );
        let dib = encode_dib_v5(&img).expect("编码应成功");
        assert_eq!(dib.len(), 124 + 16);
        assert_eq!(read_u32(&dib, 0).unwrap(), 124);
        assert_eq!(read_i32(&dib, 8).unwrap(), 2); // 正高度（bottom-up）
        assert_eq!(read_u32(&dib, 16).unwrap(), BI_BITFIELDS);
        assert_eq!(read_u32(&dib, 52).unwrap(), 0xFF00_0000);
        assert_eq!(read_u32(&dib, 56).unwrap(), LCS_SRGB);
        // 文件里的第一个像素应是左下角（蓝，不透明）。
        assert_eq!(&dib[124..128], &[255, 0, 0, 255]);
        let out = decode_dib(&dib).expect("解码应成功");
        assert!(out.has_alpha);
        assert_eq!(out.pixels, img);
    }

    #[test]
    fn encode_bgrx_roundtrip_forces_opaque() {
        let img = rgba(
            2,
            2,
            &[10, 20, 30, 0, 40, 50, 60, 128, 70, 80, 90, 255, 1, 2, 3, 0],
        );
        let dib = encode_dib_bgrx(&img).expect("编码应成功");
        assert_eq!(dib.len(), 40 + 16);
        assert_eq!(read_u32(&dib, 0).unwrap(), 40);
        assert_eq!(read_u32(&dib, 16).unwrap(), BI_RGB);
        let out = decode_dib(&dib).expect("解码应成功");
        assert!(!out.has_alpha);
        for (i, px) in out.pixels.data.chunks_exact(4).enumerate() {
            assert_eq!(px[3], 255, "第 {i} 个像素应被强制不透明");
            assert_eq!(&px[..3], &img.data[i * 4..i * 4 + 3]);
        }
    }

    #[test]
    fn encode_rejects_invalid_pixels() {
        // 尺寸为 0。
        assert!(encode_dib_v5(&rgba(0, 1, &[])).is_err());
        assert!(encode_dib_bgrx(&rgba(1, 0, &[])).is_err());
        // 数据长度与尺寸不符。
        assert!(encode_dib_v5(&rgba(2, 2, &[0; 8])).is_err());
        // 1x1 正常。
        assert!(encode_dib_v5(&rgba(1, 1, &[1, 2, 3, 4])).is_ok());
    }

    #[test]
    fn extract_channel_scales_small_masks() {
        assert_eq!(extract_channel(0x7C00, 0x7C00), 255);
        // 5 位通道 14 → round(14*255/31) = round(115.16) = 115。
        assert_eq!(extract_channel(0x3800, 0x7C00), 115);
        assert_eq!(extract_channel(0x00FF_0000, 0x00FF_0000), 255);
        assert_eq!(extract_channel(0x0000_0000, 0), 0);
    }
}
