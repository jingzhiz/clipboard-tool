using System;
using System.Globalization;
using System.Windows.Forms;

namespace ClipboardBridge.App
{
    /// <summary>托盘气泡回调。所有实现都必须吞掉自身异常，绝不向上抛。</summary>
    internal delegate void BalloonCallback(string text, ToolTipIcon icon = ToolTipIcon.Info, int timeoutMs = 3000);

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

        /// <summary>信封体积（按字符数）：≥ 1 MB 显示一位小数的 MB，否则显示整数 KB。用于气泡与日志。</summary>
        public static string EnvelopeSize(long chars)
        {
            if (chars < 0)
            {
                chars = 0;
            }

            const long oneMegabyte = 1024L * 1024L;
            if (chars >= oneMegabyte)
            {
                return (chars / (double)oneMegabyte).ToString("0.#", CultureInfo.InvariantCulture) + " MB";
            }

            return KiloFromChars(chars).ToString(CultureInfo.InvariantCulture) + " KB";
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
