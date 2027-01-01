//! 展示格式化工具（对齐 C# `AppText.cs` 的 `Formatting`）。

fn trim_decimal(mut s: String) -> String {
    if s.contains('.') {
        while s.ends_with('0') {
            s.pop();
        }
        if s.ends_with('.') {
            s.pop();
        }
    }
    s
}

/// `0.#` / `0.##` 风格：最多 `decimals` 位小数，去掉无意义的尾随 0。
pub fn format_decimal(value: f64, decimals: usize) -> String {
    if !value.is_finite() {
        return value.to_string();
    }
    let decimals = decimals.min(6);
    let factor = 10f64.powi(decimals as i32);
    let scaled = value * factor;
    // .NET 的自定义数值格式（"0.#"）在中点处远离零舍入；Rust 的 `format!` 是
    // round-half-to-even，直接用会得到 1.25 → "1.2"、781.25 → "781.2"，
    // 与 C# `AppText.FormatBytes/FormatDecimal` 不一致。
    let rounded = if scaled >= 0.0 {
        (scaled + 0.5).floor()
    } else {
        (scaled - 0.5).ceil()
    };
    let rounded = if rounded == 0.0 { 0.0 } else { rounded };
    trim_decimal(format!("{:.*}", decimals, rounded / factor))
}

/// 字节数：`<1024 → "N B"`，`<1024 KB → "0.# KB"`，`<1024 MB → "0.# MB"`，否则 `"0.## GB"`。
pub fn format_bytes(bytes: u64) -> String {
    format_bytes_f64(bytes as f64)
}

fn format_bytes_f64(bytes: f64) -> String {
    if bytes < 1024.0 {
        return format!("{} B", bytes as u64);
    }
    let kb = bytes / 1024.0;
    if kb < 1024.0 {
        return format!("{} KB", format_decimal(kb, 1));
    }
    let mb = kb / 1024.0;
    if mb < 1024.0 {
        return format!("{} MB", format_decimal(mb, 1));
    }
    let gb = mb / 1024.0;
    format!("{} GB", format_decimal(gb, 2))
}

/// C# `Formatting.KiloFromChars`：`(chars + 1023) / 1024`，至少 1。
pub fn kilo_from_chars(chars: u64) -> u64 {
    std::cmp::max(1, chars.saturating_add(1023) / 1024)
}

/// 信封大小（按字符）：`>= 1 MiB → "0.# MB"`，否则 `"N KB"`（N 来自 `kilo_from_chars`）。
pub fn envelope_size(chars: u64) -> String {
    const MIB: u64 = 1024 * 1024;
    if chars >= MIB {
        format!("{} MB", format_decimal(chars as f64 / MIB as f64, 1))
    } else {
        format!("{} KB", kilo_from_chars(chars))
    }
}

/// 截断到最多 `max_chars` 个字符（Unicode 标量）；超长取前 `max_chars - 1` 个字符后加 `…`。
pub fn clamp_text(text: &str, max_chars: usize) -> String {
    let chars: Vec<char> = text.chars().collect();
    if chars.len() <= max_chars {
        return text.to_string();
    }
    let keep = max_chars.saturating_sub(1);
    let mut out: String = chars[..keep].iter().collect();
    out.push('…');
    out
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn bytes_formatting() {
        assert_eq!(format_bytes(0), "0 B");
        assert_eq!(format_bytes(1023), "1023 B");
        assert_eq!(format_bytes(1024), "1 KB");
        assert_eq!(format_bytes(1536), "1.5 KB");
        assert_eq!(format_bytes(1024 * 1024), "1 MB");
        assert_eq!(format_bytes(1024 * 1024 + 512 * 1024), "1.5 MB");
        assert_eq!(format_bytes(1024 * 1024 * 1024), "1 GB");
        assert_eq!(
            format_bytes(1024 * 1024 * 1024 + 1024 * 1024 * 100),
            "1.1 GB"
        );
        assert_eq!(format_bytes(800_000), "781.3 KB");
    }

    #[test]
    fn envelope_size_and_kilo() {
        assert_eq!(kilo_from_chars(0), 1);
        assert_eq!(kilo_from_chars(1), 1);
        assert_eq!(kilo_from_chars(1024), 1);
        assert_eq!(kilo_from_chars(1025), 2);
        assert_eq!(envelope_size(1), "1 KB");
        assert_eq!(envelope_size(1024), "1 KB");
        assert_eq!(envelope_size(1024 * 1024 - 1), "1024 KB");
        assert_eq!(envelope_size(1024 * 1024), "1 MB");
        assert_eq!(envelope_size(1024 * 1024 + 200_000), "1.2 MB");
    }

    #[test]
    fn clamp_text_works() {
        assert_eq!(clamp_text("abc", 3), "abc");
        assert_eq!(clamp_text("abcd", 3), "ab…");
        assert_eq!(clamp_text("中文名字测试", 4), "中文名…");
        assert_eq!(clamp_text("", 0), "");
        assert_eq!(clamp_text("x", 0), "…");
    }

    #[test]
    fn decimal_formatting() {
        assert_eq!(format_decimal(1.0, 1), "1");
        assert_eq!(format_decimal(1.25, 1), "1.3");
        assert_eq!(format_decimal(1.20, 2), "1.2");
        assert_eq!(format_decimal(1.2345, 2), "1.23");
    }
}
