//! 数据目录与派生路径（对齐 C# `BridgePaths.cs`）。
//!
//! 规则：
//! - 环境变量 `CLIPBOARD_BRIDGE_DATA`：每次调用读取；空白视为未设置；Trim 后非空则优先。
//! - Windows：`%LOCALAPPDATA%\ClipboardBridge`
//! - macOS：`~/Library/Application Support/ClipboardBridge`
//! - 其它平台（仅用于跨平台单测/CI）：`$XDG_DATA_HOME/ClipboardBridge` 或 `~/.local/share/ClipboardBridge`
//!
//! 所有函数都是纯路径计算，不访问文件系统（`ensure_directories*` 除外）。

use std::path::{Path, PathBuf};

pub const DATA_DIR_ENV: &str = "CLIPBOARD_BRIDGE_DATA";
pub const APP_DIR_NAME: &str = "ClipboardBridge";
pub const SETTINGS_FILE_NAME: &str = "settings.json";
pub const RECEIVED_DIR_NAME: &str = "Received";
pub const LOGS_DIR_NAME: &str = "logs";
pub const LOG_FILE_NAME: &str = "bridge.log";

fn non_empty_trimmed(value: &str) -> Option<&str> {
    let t = value.trim();
    if t.is_empty() {
        None
    } else {
        Some(t)
    }
}

/// 以给定的“环境变量值”解析数据目录（测试可注入，不读真实环境）。
pub fn data_dir_from_override(override_value: Option<&str>) -> PathBuf {
    if let Some(v) = override_value {
        if let Some(t) = non_empty_trimmed(v) {
            return PathBuf::from(t);
        }
    }
    default_data_dir()
}

/// 平台默认数据目录（不含环境变量覆盖）。
pub fn default_data_dir() -> PathBuf {
    #[cfg(target_os = "windows")]
    {
        if let Some(v) = std::env::var_os("LOCALAPPDATA") {
            let s = v.to_string_lossy();
            if let Some(t) = non_empty_trimmed(&s) {
                return PathBuf::from(t).join(APP_DIR_NAME);
            }
        }
        if let Some(v) = std::env::var_os("USERPROFILE") {
            let s = v.to_string_lossy();
            if let Some(t) = non_empty_trimmed(&s) {
                return PathBuf::from(t)
                    .join("AppData")
                    .join("Local")
                    .join(APP_DIR_NAME);
            }
        }
        std::env::temp_dir().join(APP_DIR_NAME)
    }
    #[cfg(target_os = "macos")]
    {
        if let Some(v) = std::env::var_os("HOME") {
            let s = v.to_string_lossy();
            if let Some(t) = non_empty_trimmed(&s) {
                return PathBuf::from(t)
                    .join("Library")
                    .join("Application Support")
                    .join(APP_DIR_NAME);
            }
        }
        std::env::temp_dir().join(APP_DIR_NAME)
    }
    #[cfg(not(any(target_os = "windows", target_os = "macos")))]
    {
        if let Some(v) = std::env::var_os("XDG_DATA_HOME") {
            let s = v.to_string_lossy();
            if let Some(t) = non_empty_trimmed(&s) {
                return PathBuf::from(t).join(APP_DIR_NAME);
            }
        }
        if let Some(v) = std::env::var_os("HOME") {
            let s = v.to_string_lossy();
            if let Some(t) = non_empty_trimmed(&s) {
                return PathBuf::from(t)
                    .join(".local")
                    .join("share")
                    .join(APP_DIR_NAME);
            }
        }
        std::env::temp_dir().join(APP_DIR_NAME)
    }
}

/// 当前数据目录（每次调用重新读取环境变量）。
pub fn data_dir() -> PathBuf {
    match std::env::var_os(DATA_DIR_ENV) {
        Some(v) => {
            let s = v.to_string_lossy();
            data_dir_from_override(Some(&s))
        }
        None => data_dir_from_override(None),
    }
}

pub fn settings_path_in(data_dir: &Path) -> PathBuf {
    data_dir.join(SETTINGS_FILE_NAME)
}

pub fn received_dir_in(data_dir: &Path) -> PathBuf {
    data_dir.join(RECEIVED_DIR_NAME)
}

pub fn logs_dir_in(data_dir: &Path) -> PathBuf {
    data_dir.join(LOGS_DIR_NAME)
}

pub fn log_path_in(data_dir: &Path) -> PathBuf {
    logs_dir_in(data_dir).join(LOG_FILE_NAME)
}

pub fn settings_path() -> PathBuf {
    settings_path_in(&data_dir())
}

pub fn received_dir() -> PathBuf {
    received_dir_in(&data_dir())
}

pub fn logs_dir() -> PathBuf {
    logs_dir_in(&data_dir())
}

pub fn log_path() -> PathBuf {
    log_path_in(&data_dir())
}

/// 在指定数据目录下创建 `data`、`Received`、`logs` 三个目录。
pub fn ensure_directories_in(data_dir: &Path) -> std::io::Result<()> {
    std::fs::create_dir_all(data_dir)?;
    std::fs::create_dir_all(received_dir_in(data_dir))?;
    std::fs::create_dir_all(logs_dir_in(data_dir))?;
    Ok(())
}

/// 在默认数据目录（含环境变量覆盖）下创建所需目录。
pub fn ensure_directories() -> std::io::Result<()> {
    ensure_directories_in(&data_dir())
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn env_override_rules() {
        assert_eq!(
            data_dir_from_override(Some("  D:\\custom data  ")),
            PathBuf::from("D:\\custom data")
        );
        assert_eq!(data_dir_from_override(Some("   ")), default_data_dir());
        assert_eq!(data_dir_from_override(Some("")), default_data_dir());
        assert_eq!(data_dir_from_override(None), default_data_dir());
    }

    #[test]
    fn derived_paths() {
        let dir = Path::new("X:/data");
        assert_eq!(
            settings_path_in(dir),
            PathBuf::from("X:/data/settings.json")
        );
        assert_eq!(received_dir_in(dir), PathBuf::from("X:/data/Received"));
        assert_eq!(logs_dir_in(dir), PathBuf::from("X:/data/logs"));
        assert_eq!(log_path_in(dir), PathBuf::from("X:/data/logs/bridge.log"));
    }

    #[test]
    fn ensure_directories_creates_all() {
        let tmp = tempfile::tempdir().unwrap();
        let data = tmp.path().join("ClipboardBridge");
        ensure_directories_in(&data).unwrap();
        assert!(data.is_dir());
        assert!(received_dir_in(&data).is_dir());
        assert!(logs_dir_in(&data).is_dir());
        // 再次调用幂等
        ensure_directories_in(&data).unwrap();
    }

    #[test]
    fn default_dir_has_app_name() {
        let d = default_data_dir();
        assert_eq!(d.file_name().unwrap(), APP_DIR_NAME);
        assert!(d.is_absolute());
    }
}
