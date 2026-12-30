using System;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Threading;
using System.Windows.Forms;
using ClipboardBridge.Native;
using Microsoft.Win32;

namespace ClipboardBridge.Native.Tests
{
    internal sealed class ClipboardSnapshot
    {
        public bool CanRestore;
        public bool WasEmpty;
        public string Text;
        public string Reason;
    }

    internal static class TestUtilities
    {
        private const string RunKeyPath = @"Software\Microsoft\Windows\CurrentVersion\Run";
        public const int ClipboardAccessTimeoutMilliseconds = 15000;

        private static readonly string[] TextFormats =
        {
            DataFormats.UnicodeText,
            DataFormats.Text,
            DataFormats.Locale,
            DataFormats.OemText,
            DataFormats.StringFormat
        };

        /// <summary>
        /// 仅在剪贴板为空或只含纯文本时才允许测试改写它：
        /// 纯文本保存文本后恢复；含图片/文件/富文本时返回 CanRestore=false，测试会跳过改写剪贴板的用例。
        /// 剪贴板暂时被占用（或会话锁屏）时最多重试 15 秒，仍打不开则返回原因并跳过真实剪贴板用例。
        /// </summary>
        public static ClipboardSnapshot CaptureClipboard()
        {
            var stopwatch = Stopwatch.StartNew();
            ExternalException lastError = null;

            while (true)
            {
                try
                {
                    IDataObject data = Clipboard.GetDataObject();
                    string[] formats = data != null ? data.GetFormats(false) : null;
                    if (formats == null || formats.Length == 0)
                    {
                        return new ClipboardSnapshot { CanRestore = true, WasEmpty = true };
                    }

                    bool onlyText = true;
                    foreach (string format in formats)
                    {
                        if (!IsPlainTextFormat(format))
                        {
                            onlyText = false;
                            break;
                        }
                    }

                    if (onlyText && Clipboard.ContainsText())
                    {
                        string text = Clipboard.GetText(TextDataFormat.UnicodeText);
                        return new ClipboardSnapshot { CanRestore = true, WasEmpty = false, Text = text ?? string.Empty };
                    }

                    return new ClipboardSnapshot
                    {
                        CanRestore = false,
                        Reason = "剪贴板当前含非纯文本格式（" + string.Join(", ", formats) + "）"
                    };
                }
                catch (ExternalException ex)
                {
                    lastError = ex;
                    if (stopwatch.ElapsedMilliseconds >= ClipboardAccessTimeoutMilliseconds)
                    {
                        break;
                    }
                    Thread.Sleep(100);
                }
            }

            return new ClipboardSnapshot
            {
                CanRestore = false,
                Reason = "剪贴板在 " + (ClipboardAccessTimeoutMilliseconds / 1000)
                    + " 秒内始终无法打开（当前会话可能处于锁屏状态，或被其他程序占用）: "
                    + (lastError != null ? lastError.Message : "未知错误")
            };
        }

        public static void RestoreClipboard(ClipboardSnapshot snapshot)
        {
            if (snapshot == null || !snapshot.CanRestore)
            {
                return;
            }

            try
            {
                if (snapshot.WasEmpty)
                {
                    for (int attempt = 0; attempt < 10; attempt++)
                    {
                        try
                        {
                            Clipboard.Clear();
                            break;
                        }
                        catch (ExternalException)
                        {
                            Thread.Sleep(50);
                        }
                    }
                }
                else
                {
                    SetClipboardText(snapshot.Text ?? string.Empty);
                }
            }
            catch (Exception ex)
            {
                Console.WriteLine("       [WARN] 恢复剪贴板失败: " + ex.Message);
            }
        }

        public static void SetClipboardText(string text)
        {
            Exception last = null;
            for (int attempt = 0; attempt < 15; attempt++)
            {
                try
                {
                    var data = new DataObject();
                    data.SetText(text ?? string.Empty, TextDataFormat.UnicodeText);
                    Clipboard.SetDataObject(data, true, 10, 50);
                    return;
                }
                catch (ExternalException ex)
                {
                    last = ex;
                    Thread.Sleep(50);
                }
            }

            throw new InvalidOperationException("无法写入剪贴板（可能被其他程序长时间占用）。", last);
        }

        public static bool PumpUntil(Func<bool> condition, int timeoutMilliseconds)
        {
            if (condition == null)
            {
                throw new ArgumentNullException(nameof(condition));
            }

            var stopwatch = Stopwatch.StartNew();
            while (stopwatch.ElapsedMilliseconds < timeoutMilliseconds)
            {
                Application.DoEvents();
                if (condition())
                {
                    return true;
                }
                Thread.Sleep(10);
            }

            Application.DoEvents();
            return condition();
        }

        public static void PumpFor(int milliseconds)
        {
            var stopwatch = Stopwatch.StartNew();
            while (stopwatch.ElapsedMilliseconds < milliseconds)
            {
                Application.DoEvents();
                Thread.Sleep(10);
            }
            Application.DoEvents();
        }

        /// <summary>
        /// 当前进程对 HKCU Run 无写权限时（如低完整性/受限令牌的沙箱会话）抛出 SkipTestException，
        /// 供依赖真实写入启动项的用例在开头调用。
        /// </summary>
        public static void SkipIfRunKeyNotWritable()
        {
            try
            {
                using (Registry.CurrentUser.OpenSubKey(RunKeyPath, true))
                {
                    // 仅探测可写打开；不写入任何值。
                }
            }
            catch (UnauthorizedAccessException ex)
            {
                Assert.Skip("当前进程无权写 HKCU Run（" + ex.Message + "）；跳过需要真实写入注册表的用例。");
            }
            catch (System.Security.SecurityException ex)
            {
                Assert.Skip("当前进程无权写 HKCU Run（" + ex.Message + "）；跳过需要真实写入注册表的用例。");
            }
        }

        /// <summary>直接删除 HKCU Run 下的测试值，作为清理的最终保险。</summary>
        public static void DeleteRunValue(string valueName)
        {
            try
            {
                using (RegistryKey key = Registry.CurrentUser.OpenSubKey(RunKeyPath, true))
                {
                    if (key != null)
                    {
                        key.DeleteValue(valueName, false);
                    }
                }
            }
            catch
            {
                // 清理尽力而为，不掩盖测试结果。
            }
        }

        public static object ReadRunValue(string valueName)
        {
            using (RegistryKey key = Registry.CurrentUser.OpenSubKey(RunKeyPath, false))
            {
                return key != null ? key.GetValue(valueName, null, RegistryValueOptions.DoNotExpandEnvironmentNames) : null;
            }
        }

        private static bool IsPlainTextFormat(string format)
        {
            for (int i = 0; i < TextFormats.Length; i++)
            {
                if (string.Equals(format, TextFormats[i], StringComparison.OrdinalIgnoreCase))
                {
                    return true;
                }
            }
            return false;
        }

        [DllImport("user32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        public static extern bool PostMessage(IntPtr hWnd, int msg, IntPtr wParam, IntPtr lParam);

        [DllImport("user32.dll")]
        [return: MarshalAs(UnmanagedType.Bool)]
        public static extern bool IsWindowVisible(IntPtr hWnd);

        [DllImport("user32.dll")]
        public static extern IntPtr GetForegroundWindow();
    }
}
