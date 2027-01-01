//! `UNUserNotificationCenter` 薄封装（macOS 12+；**beta，未在真机验证**）。
//!
//! 对应 TECH_PLAN §3.2 通知设计：
//! - [`authorization_status`] 只读取授权状态（`getNotificationSettingsWithCompletionHandler:`），
//!   **不弹窗、不请求**；
//! - `NotDetermined` 时**不自动请求**：等第一次需要发通知 / 首次打开设置时，由 app 在一处说明 UI 后
//!   调用 [`request_authorization`]（只申请 Alert + Sound，不申请 Badge）；
//! - 用户拒绝（`Denied`）后不再请求；app 用托盘 tooltip / 设置窗提示“通知已关闭”，并提供
//!   [`open_notification_settings`] 深链；
//! - 已授权 → [`send_notification`]：`UNMutableNotificationContent`（title 固定 [`NOTIFICATION_TITLE`]，
//!   body 按 [`MAX_NOTIFICATION_BODY_CHARS`] 截断）、`UNTimeIntervalNotificationTrigger`（1s）、
//!   `UNNotificationRequest` + `addNotificationRequest:withCompletionHandler:`；
//! - 任何失败都通过回调里的错误文本返回，由 app 记日志并降级（浮窗 / tray tooltip / 设置窗状态），
//!   **不要声称已发系统通知**。
//!
//! 回调线程：UN 的 completion handler 在系统内部队列上执行（**不保证主线程**）。回调里如需操作
//! AppKit / 窗口，请自行切回主线程或使用线程安全 API。每个回调只会被调用一次（`Mutex<Option<F>>`
//! 取出后置空；即使 UN 违约重入也不会二次调用）。
//!
//! 注意：本地通知权限按 app 的 bundle id / 签名主体授予；`cargo tauri dev` 的未打包二进制行为
//! 不可靠，必须在签名后的 `.app` 上做 W4 真机验收（TECH_PLAN §3.2）。

use std::ptr::NonNull;
use std::sync::Mutex;

use block2::RcBlock;
use objc2::runtime::Bool;
use objc2_foundation::{NSError, NSString};
use objc2_user_notifications::{
    UNAuthorizationOptions, UNAuthorizationStatus, UNMutableNotificationContent,
    UNNotificationRequest, UNNotificationSettings, UNNotificationSound,
    UNTimeIntervalNotificationTrigger, UNUserNotificationCenter,
};

use clip_core::model::PlatformError;

use crate::text::{truncate_notification_body, MAX_NOTIFICATION_BODY_CHARS};

/// 通知标题（TECH_PLAN §3.2：title 固定“剪贴桥”）。
pub const NOTIFICATION_TITLE: &str = "剪贴桥";

/// 通知延迟触发的秒数。`UNTimeIntervalNotificationTrigger` 要求间隔 > 0；取 1s 让发送端先完成
/// 自身状态更新，也避免与设置窗内的 toast 同时闪现。
pub const NOTIFICATION_DELAY_SECS: f64 = 1.0;

/// 打开“系统设置 → 通知”的深链（TECH_PLAN §3.2；macOS 13+ 定位到通知设置，12.x 可能只打开
/// 系统设置首页——W4 真机走查）。
pub const NOTIFICATION_SETTINGS_URL: &str =
    "x-apple.systempreferences:com.apple.preference.notifications";

/// 通知请求的固定 identifier（同一 identifier 的新请求会替换未展示的旧请求）。
pub const NOTIFICATION_REQUEST_ID: &str = "clipbridge.local-notification";

/// 通知授权状态（`UNAuthorizationStatus` 的稳定封装，不把 objc2 类型暴露给 app）。
#[derive(Clone, Copy, Debug, PartialEq, Eq)]
pub enum NotificationAuthorization {
    /// 尚未询问（app 不应自动弹窗；在说明 UI 后调用 [`request_authorization`]）。
    NotDetermined,
    /// 用户已拒绝（不要再请求；提示“通知已关闭”）。
    Denied,
    /// 已授权。
    Authorized,
    /// 临时授权（静默通知到通知中心）。
    Provisional,
    /// App Clip 等临时授权。
    Ephemeral,
    /// 未知的枚举值（系统新增状态时的前向兼容）。
    Unknown,
}

impl NotificationAuthorization {
    fn from_raw(raw: UNAuthorizationStatus) -> Self {
        if raw == UNAuthorizationStatus::NotDetermined {
            Self::NotDetermined
        } else if raw == UNAuthorizationStatus::Denied {
            Self::Denied
        } else if raw == UNAuthorizationStatus::Authorized {
            Self::Authorized
        } else if raw == UNAuthorizationStatus::Provisional {
            Self::Provisional
        } else if raw == UNAuthorizationStatus::Ephemeral {
            Self::Ephemeral
        } else {
            Self::Unknown
        }
    }

    /// 稳定的字符串形式（写日志 / 供设置窗 `notification_status` 展示用）。
    pub fn as_str(self) -> &'static str {
        match self {
            Self::NotDetermined => "notDetermined",
            Self::Denied => "denied",
            Self::Authorized => "authorized",
            Self::Provisional => "provisional",
            Self::Ephemeral => "ephemeral",
            Self::Unknown => "unknown",
        }
    }

    /// 是否能期望系统展示通知（`Provisional` 静默投递到通知中心，`Ephemeral` 为 App Clip 临时授权）。
    pub fn is_authorized(self) -> bool {
        matches!(self, Self::Authorized | Self::Provisional | Self::Ephemeral)
    }
}

/// [`request_authorization`] 的结果。`error` 非空表示系统调用报错（例如 dev 未打包环境），
/// 此时 `granted` 为 false，app 应按失败降级。
#[derive(Clone, Debug, PartialEq, Eq)]
pub struct AuthorizationResult {
    pub granted: bool,
    pub error: Option<String>,
}

/// 把 `*mut NSError` 转成可读文本（`None` 指针 = 无错误）。
///
/// # Safety
/// `error` 必须是 `NULL` 或在调用期间有效的 `NSError` 指针（UN completion handler 的入参满足）。
unsafe fn error_description(error: *mut NSError) -> Option<String> {
    // SAFETY: 由调用方保证指针有效；只读访问，不延长引用生命周期。
    let error = unsafe { error.as_ref()? };
    Some(format!(
        "{} (NSError code {})",
        error.localizedDescription(),
        error.code()
    ))
}

/// 读取当前通知授权状态；**不弹窗、不请求权限**。回调在系统内部队列执行（不保证主线程）。
pub fn authorization_status<F>(callback: F)
where
    F: FnOnce(NotificationAuthorization) + Send + 'static,
{
    let center = UNUserNotificationCenter::currentNotificationCenter();
    let slot: Mutex<Option<F>> = Mutex::new(Some(callback));
    let block = RcBlock::new(move |settings: NonNull<UNNotificationSettings>| {
        // SAFETY: UN 保证回调期间 settings 指针有效；只读取 authorizationStatus。
        let raw = unsafe { settings.as_ref() }.authorizationStatus();
        let status = NotificationAuthorization::from_raw(raw);
        // 若锁中毒（回调已 panic 过）则忽略，不让 panic 跨过 FFI 边界。
        if let Ok(mut slot) = slot.lock() {
            if let Some(callback) = slot.take() {
                callback(status);
            }
        }
    });
    center.getNotificationSettingsWithCompletionHandler(&block);
}

/// 请求通知授权（`UNAuthorizationOptions::Alert | Sound`，不申请 Badge）。
///
/// **只在 `NotDetermined` 且 UI 已向用户说明后调用**；用户拒绝后系统不会再次弹窗，直接回调
/// `granted = false`。回调在系统内部队列执行（不保证主线程）。
pub fn request_authorization<F>(callback: F)
where
    F: FnOnce(AuthorizationResult) + Send + 'static,
{
    let center = UNUserNotificationCenter::currentNotificationCenter();
    let slot: Mutex<Option<F>> = Mutex::new(Some(callback));
    let block = RcBlock::new(move |granted: Bool, error: *mut NSError| {
        // SAFETY: UN 保证 error 在回调期间为 NULL 或有效 NSError。
        let result = AuthorizationResult {
            granted: granted.as_bool(),
            error: unsafe { error_description(error) },
        };
        if let Ok(mut slot) = slot.lock() {
            if let Some(callback) = slot.take() {
                callback(result);
            }
        }
    });
    center.requestAuthorizationWithOptions_completionHandler(
        UNAuthorizationOptions::Alert | UNAuthorizationOptions::Sound,
        &block,
    );
}

/// 发送一条本地通知（标题固定 [`NOTIFICATION_TITLE`]，正文按字符截断到
/// [`MAX_NOTIFICATION_BODY_CHARS`]，1 秒后触发，默认提示音）。
///
/// 调用前 app 应已确认授权状态为 [`NotificationAuthorization::is_authorized`]；本函数**不检查授权**
/// （由系统决定是否展示），也不弹授权框。回调 `Ok(())` 仅表示 `addNotificationRequest` 未报错，
/// **不保证**通知已在屏幕上展示（前台/专注模式/锁屏由系统决定）。回调在系统内部队列执行。
pub fn send_notification<F>(body: &str, callback: F)
where
    F: FnOnce(Result<(), String>) + Send + 'static,
{
    let center = UNUserNotificationCenter::currentNotificationCenter();

    let content = UNMutableNotificationContent::new();
    content.setTitle(&NSString::from_str(NOTIFICATION_TITLE));
    let body = truncate_notification_body(body, MAX_NOTIFICATION_BODY_CHARS);
    content.setBody(&NSString::from_str(&body));
    content.setSound(Some(&UNNotificationSound::defaultSound()));

    let trigger = UNTimeIntervalNotificationTrigger::triggerWithTimeInterval_repeats(
        NOTIFICATION_DELAY_SECS,
        false,
    );
    let identifier = NSString::from_str(NOTIFICATION_REQUEST_ID);
    let request = UNNotificationRequest::requestWithIdentifier_content_trigger(
        &identifier,
        &content,
        Some(&trigger),
    );

    let slot: Mutex<Option<F>> = Mutex::new(Some(callback));
    let block = RcBlock::new(move |error: *mut NSError| {
        // SAFETY: UN 保证 error 在回调期间为 NULL 或有效 NSError。
        let result = match unsafe { error_description(error) } {
            Some(message) => Err(format!("addNotificationRequest 失败：{message}")),
            None => Ok(()),
        };
        if let Ok(mut slot) = slot.lock() {
            if let Some(callback) = slot.take() {
                callback(result);
            }
        }
    });
    center.addNotificationRequest_withCompletionHandler(&request, Some(&block));
}

/// 用 `/usr/bin/open` 打开系统设置的通知页（[`NOTIFICATION_SETTINGS_URL`] 深链）。
///
/// 不依赖 AppKit 主线程/激活策略：只 spawn `open` 进程并立即返回（不等待它退出）。
/// 失败时返回可读的 `PlatformError`（例如 `open` 不存在）。实际打开到的页面（macOS 13+ 通知页、
/// 12.x 可能只是系统设置首页）需 W4 真机确认。
pub fn open_notification_settings() -> Result<(), PlatformError> {
    std::process::Command::new("/usr/bin/open")
        .arg(NOTIFICATION_SETTINGS_URL)
        .spawn()
        .map(|_child| ())
        .map_err(|err| PlatformError::new(format!("打开系统通知设置失败：{err}")))
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn authorization_status_strings_are_stable() {
        assert_eq!(
            NotificationAuthorization::NotDetermined.as_str(),
            "notDetermined"
        );
        assert_eq!(NotificationAuthorization::Denied.as_str(), "denied");
        assert_eq!(NotificationAuthorization::Authorized.as_str(), "authorized");
        assert_eq!(NotificationAuthorization::Unknown.as_str(), "unknown");
        assert!(NotificationAuthorization::Authorized.is_authorized());
        assert!(NotificationAuthorization::Provisional.is_authorized());
        assert!(NotificationAuthorization::Ephemeral.is_authorized());
        assert!(!NotificationAuthorization::Denied.is_authorized());
        assert!(!NotificationAuthorization::NotDetermined.is_authorized());
        assert!(!NotificationAuthorization::Unknown.is_authorized());
    }

    #[test]
    fn notification_constants_match_tech_plan() {
        assert_eq!(NOTIFICATION_TITLE, "剪贴桥");
        assert_eq!(NOTIFICATION_DELAY_SECS, 1.0);
        assert!(NOTIFICATION_SETTINGS_URL.starts_with("x-apple.systempreferences:"));
        assert!(NOTIFICATION_SETTINGS_URL.contains("notifications"));
        assert_eq!(MAX_NOTIFICATION_BODY_CHARS, 240);
    }
}
