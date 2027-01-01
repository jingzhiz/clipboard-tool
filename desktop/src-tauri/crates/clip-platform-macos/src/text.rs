//! 通知文案的纯文本工具（跨平台编译，可在 Windows 上单测）。

/// 通知正文按 Unicode 标量值截断的默认上限（字符数）。通知中心横幅本就很短，超出部分看不到；
/// 截断避免几 MB 的信封文本被整段塞进 UNMutableNotificationContent。
pub const MAX_NOTIFICATION_BODY_CHARS: usize = 240;

/// 按 Unicode 标量值截断通知正文。
///
/// - `text` 的字符数不超过 `max_chars` 时原样返回；
/// - 超出时取前 `max_chars - 1` 个字符并追加单个 `…`（总字符数恰为 `max_chars`）；
/// - `max_chars == 0` 返回空串；`max_chars == 1` 且需要截断时返回 `…`。
pub fn truncate_notification_body(text: &str, max_chars: usize) -> String {
    if text.chars().count() <= max_chars {
        return text.to_string();
    }
    if max_chars == 0 {
        return String::new();
    }
    let mut out: String = text.chars().take(max_chars - 1).collect();
    out.push('…');
    out
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn short_text_is_unchanged() {
        assert_eq!(
            truncate_notification_body("已发送 3 个文件", 20),
            "已发送 3 个文件"
        );
        assert_eq!(truncate_notification_body("", 20), "");
    }

    #[test]
    fn long_text_is_truncated_by_chars_not_bytes() {
        let text = "剪贴桥通知正文".repeat(10); // 70 个字符
        let out = truncate_notification_body(&text, 12);
        assert_eq!(out.chars().count(), 12);
        assert!(out.ends_with('…'));
        // 12 字符截断 = 前 11 字符 + '…'；前 11 字符是重复 7 字模板的 7 + 4 字。
        assert!(out.starts_with("剪贴桥通知正文剪贴桥通"));
    }

    #[test]
    fn boundary_and_tiny_limits() {
        assert_eq!(truncate_notification_body("abcdef", 6), "abcdef");
        assert_eq!(truncate_notification_body("abcdef", 5), "abcd…");
        assert_eq!(truncate_notification_body("abcdef", 1), "…");
        assert_eq!(truncate_notification_body("abcdef", 0), "");
        assert_eq!(truncate_notification_body("", 0), "");
    }

    #[test]
    fn emoji_are_counted_as_single_scalars() {
        let text = "😀😀😀😀😀";
        let out = truncate_notification_body(text, 3);
        assert_eq!(out, "😀😀…");
        assert_eq!(out.chars().count(), 3);
    }

    #[test]
    fn default_limit_applies_to_long_envelope_like_text() {
        let text = "a".repeat(MAX_NOTIFICATION_BODY_CHARS + 100);
        let out = truncate_notification_body(&text, MAX_NOTIFICATION_BODY_CHARS);
        assert_eq!(out.chars().count(), MAX_NOTIFICATION_BODY_CHARS);
    }
}
