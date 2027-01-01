//! Minimal rotating file logger for the app shell.
//!
//! Contract (TECH_PLAN §5.2):
//! - `<data>/logs/bridge.log`, rotated to `bridge.old.log` at ~2 MiB (only one old file kept)
//! - UTF-8, no BOM, local time, format `yyyy-MM-dd HH:mm:ss.SSS [LEVEL] message`
//! - never log clipboard text / payloads / file contents; write failures are swallowed
//! - one short mutex; file handle kept open between writes

use std::fs::{self, File, OpenOptions};
use std::io::Write;
use std::path::{Path, PathBuf};
use std::sync::{Mutex, OnceLock};

use time::OffsetDateTime;

/// Rotate at ~2 MiB (TECH_PLAN: 约 2MB).
const DEFAULT_MAX_BYTES: u64 = 2 * 1024 * 1024;
/// Hard cap for one log message (characters) so a stray huge error string cannot bloat the log.
const MAX_MESSAGE_CHARS: usize = 1200;

struct Logger {
    log_path: PathBuf,
    old_path: PathBuf,
    max_bytes: u64,
    file: Mutex<Option<File>>,
}

static LOGGER: OnceLock<Logger> = OnceLock::new();

fn timestamp_local() -> String {
    // `now_local` may fail (unknown TZ, multi-threaded tests on some platforms); fall back to UTC.
    let now = OffsetDateTime::now_local().unwrap_or_else(|_| OffsetDateTime::now_utc());
    format!(
        "{:04}-{:02}-{:02} {:02}:{:02}:{:02}.{:03}",
        now.year(),
        u8::from(now.month()),
        now.day(),
        now.hour(),
        now.minute(),
        now.second(),
        now.millisecond()
    )
}

fn sanitize(message: &str) -> String {
    let mut out = String::with_capacity(message.len().min(1024));
    for (i, ch) in message.chars().enumerate() {
        if i >= MAX_MESSAGE_CHARS {
            out.push_str("…(truncated)");
            break;
        }
        match ch {
            '\r' | '\n' => out.push(' '),
            c if c.is_control() => out.push(' '),
            c => out.push(c),
        }
    }
    out
}

impl Logger {
    fn new(log_path: &Path, max_bytes: u64) -> Self {
        let old_path = log_path.with_file_name("bridge.old.log");
        Self {
            log_path: log_path.to_path_buf(),
            old_path,
            max_bytes: max_bytes.max(1024),
            file: Mutex::new(None),
        }
    }

    /// Rotate if the existing file is already over budget (called once at startup).
    fn rotate_if_oversized(&self) {
        let mut guard = match self.file.lock() {
            Ok(g) => g,
            Err(poisoned) => poisoned.into_inner(),
        };
        let len = match fs::metadata(&self.log_path) {
            Ok(m) => m.len(),
            Err(_) => return,
        };
        if len >= self.max_bytes {
            *guard = None;
            let _ = fs::remove_file(&self.old_path);
            let _ = fs::rename(&self.log_path, &self.old_path);
        }
    }

    fn write_line(&self, level: &str, target: &str, message: &str) {
        let line = format!(
            "{} [{}] {}: {}\n",
            timestamp_local(),
            level,
            target,
            sanitize(message)
        );
        self.write_raw(line.as_bytes());
    }

    fn write_raw(&self, bytes: &[u8]) {
        let mut guard = match self.file.lock() {
            Ok(g) => g,
            Err(poisoned) => poisoned.into_inner(),
        };
        // Make sure the parent directory still exists (user may have deleted logs/).
        if let Some(parent) = self.log_path.parent() {
            if !parent.as_os_str().is_empty() && !parent.exists() {
                let _ = fs::create_dir_all(parent);
            }
        }
        let current_len = guard
            .as_ref()
            .and_then(|f| f.metadata().ok())
            .map(|m| m.len())
            .unwrap_or(0);
        if current_len > 0 && current_len.saturating_add(bytes.len() as u64) > self.max_bytes {
            *guard = None;
            let _ = fs::remove_file(&self.old_path);
            let _ = fs::rename(&self.log_path, &self.old_path);
        }
        if guard.is_none() {
            *guard = OpenOptions::new()
                .create(true)
                .append(true)
                .open(&self.log_path)
                .ok();
        }
        if let Some(file) = guard.as_mut() {
            // Swallow all I/O errors: logging must never affect the app.
            let _ = file.write_all(bytes);
            let _ = file.flush();
        }
    }
}

/// Initialise the global logger. Creates the parent directory if needed.
/// Safe to call more than once; only the first call takes effect.
pub fn init(log_path: &Path) {
    if let Some(parent) = log_path.parent() {
        let _ = fs::create_dir_all(parent);
    }
    let logger = Logger::new(log_path, DEFAULT_MAX_BYTES);
    logger.rotate_if_oversized();
    if LOGGER.set(logger).is_err() {
        return;
    }
    info(
        "app",
        &format!("logger initialised (path={})", log_path.display()),
    );
}

fn log(level: &str, target: &str, message: &str) {
    if let Some(logger) = LOGGER.get() {
        logger.write_line(level, target, message);
    }
}

pub fn debug(target: &str, message: &str) {
    log("DEBUG", target, message);
}

pub fn info(target: &str, message: &str) {
    log("INFO", target, message);
}

pub fn warn(target: &str, message: &str) {
    log("WARN", target, message);
}

pub fn error(target: &str, message: &str) {
    log("ERROR", target, message);
}

#[cfg(test)]
mod tests {
    use super::*;
    use std::time::{SystemTime, UNIX_EPOCH};

    fn temp_log_path(tag: &str) -> PathBuf {
        let nanos = SystemTime::now()
            .duration_since(UNIX_EPOCH)
            .map(|d| d.as_nanos())
            .unwrap_or(0);
        let dir = std::env::temp_dir().join(format!(
            "clipbridge-log-test-{}-{}-{}",
            tag,
            std::process::id(),
            nanos
        ));
        let _ = fs::create_dir_all(&dir);
        dir.join("bridge.log")
    }

    #[test]
    fn writes_expected_format_without_bom() {
        let path = temp_log_path("format");
        let logger = Logger::new(&path, 1024 * 1024);
        logger.write_line("INFO", "unit", "hello world");
        let text = fs::read_to_string(&path).unwrap();
        assert!(!text.starts_with('\u{feff}'));
        assert!(text.ends_with('\n'));
        // yyyy-MM-dd HH:mm:ss.SSS [INFO] unit: hello world
        let line = text.trim_end();
        let mut parts = line.splitn(3, ' ');
        let date = parts.next().unwrap();
        let time = parts.next().unwrap();
        let rest = parts.next().unwrap();
        assert_eq!(date.len(), 10);
        assert_eq!(&date[4..5], "-");
        assert_eq!(time.len(), 12);
        assert!(time.ends_with("Z") == false);
        assert!(rest.starts_with("[INFO] unit: hello world"), "rest={rest}");
        let _ = fs::remove_dir_all(path.parent().unwrap());
    }

    #[test]
    fn sanitizes_newlines_and_rotates() {
        let path = temp_log_path("rotate");
        let logger = Logger::new(&path, 1024);
        for i in 0..200u32 {
            logger.write_line(
                "INFO",
                "unit",
                &format!("line {i} {}\nsecond", "x".repeat(20)),
            );
        }
        let current = fs::metadata(&path).unwrap().len();
        let old = path.with_file_name("bridge.old.log");
        assert!(old.exists(), "old log should exist after rotation");
        assert!(
            fs::metadata(&old).unwrap().len() <= 1024,
            "old log should be under budget"
        );
        assert!(current <= 1024, "current log should be under budget");
        let text = fs::read_to_string(&path).unwrap();
        // Every record must stay on exactly one line: an embedded newline would produce a
        // continuation line starting with "second".
        assert!(!text.contains("\nsecond"), "newlines must be flattened");
        assert!(
            text.contains("line 199 x"),
            "newest record should be in the live log"
        );
        let _ = fs::remove_dir_all(path.parent().unwrap());
    }
}
