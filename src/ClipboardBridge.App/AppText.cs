using System;
using System.Globalization;
using System.Windows.Forms;
using ClipboardBridge.Native;

namespace ClipboardBridge.App
{
    /// <summary>托盘气泡回调。所有实现都必须吞掉自身异常，绝不向上抛。</summary>
    internal delegate void BalloonCallback(string text, ToolTipIcon icon = ToolTipIcon.Info, int timeoutMs = 3000);

    /// <summary>热键相关的 UI 层规则（至少含 Ctrl / Alt / Win 之一；可捕获的按键范围）。</summary>
    internal static class HotkeyRules
    {
        public const string DefaultText = "Ctrl+Alt+V";

        public static bool HasRequiredModifier(HotkeyGesture gesture)
        {
            return gesture != null &&
                   (gesture.Modifiers & (HotkeyModifiers.Control | HotkeyModifiers.Alt | HotkeyModifiers.Windows)) != 0;
        }

        /// <summary>只接受字母、数字、小键盘数字与 F1-F24，保证 ToString/Parse 往返稳定。</summary>
        public static bool IsAllowedCaptureKey(Keys key)
        {
            if (key >= Keys.A && key <= Keys.Z)
            {
                return true;
            }

            if (key >= Keys.D0 && key <= Keys.D9)
            {
                return true;
            }

            if (key >= Keys.NumPad0 && key <= Keys.NumPad9)
            {
                return true;
            }

            int value = (int)key;
            return value >= (int)Keys.F1 && value <= (int)Keys.F24;
        }

        public static bool IsModifierKey(Keys key)
        {
            switch (key)
            {
                case Keys.ShiftKey:
                case Keys.ControlKey:
                case Keys.Menu:
                case Keys.LWin:
                case Keys.RWin:
                case Keys.LShiftKey:
                case Keys.RShiftKey:
                case Keys.LControlKey:
                case Keys.RControlKey:
                case Keys.LMenu:
                case Keys.RMenu:
                    return true;
                default:
                    return false;
            }
        }
    }

    /// <summary>纯展示用的格式化，不涉及任何剪贴板正文。</summary>
    internal static class Formatting
    {
        public static string Bytes(long bytes)
        {
            if (bytes < 0)
            {
                bytes = 0;
            }

            if (bytes < 1024)
            {
                return bytes.ToString(CultureInfo.InvariantCulture) + " B";
            }

            double kb = bytes / 1024.0;
            if (kb < 1024)
            {
                return kb.ToString("0.#", CultureInfo.InvariantCulture) + " KB";
            }

            double mb = kb / 1024.0;
            if (mb < 1024)
            {
                return mb.ToString("0.#", CultureInfo.InvariantCulture) + " MB";
            }

            return (mb / 1024.0).ToString("0.##", CultureInfo.InvariantCulture) + " GB";
        }

        /// <summary>信封“KB”按字符数向上取整（至少 1）。</summary>
        public static long KiloFromChars(long chars)
        {
            return Math.Max(1L, (chars + 1023L) / 1024L);
        }

        /// <summary>气泡文本限制在 250 字符内，避免 ShowBalloonTip 因超长抛异常。</summary>
        public static string Clamp(string text, int maxLength = 250)
        {
            if (text == null)
            {
                return string.Empty;
            }

            if (text.Length <= maxLength)
            {
                return text;
            }

            return text.Substring(0, Math.Max(0, maxLength - 1)) + "…";
        }
    }
}
