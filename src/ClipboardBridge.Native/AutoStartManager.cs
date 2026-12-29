using System;
using Microsoft.Win32;

namespace ClipboardBridge.Native
{
    /// <summary>HKCU\Software\Microsoft\Windows\CurrentVersion\Run 开机启动项的读写。</summary>
    public static class AutoStartManager
    {
        public const string DefaultValueName = "ClipboardBridge";

        private const string RunKeyPath = @"Software\Microsoft\Windows\CurrentVersion\Run";
        private const string StartupArgument = " --startup";

        /// <summary>启动项是否存在且为非空字符串。</summary>
        public static bool IsEnabled(string valueName = DefaultValueName)
        {
            ValidateValueName(valueName);

            using (RegistryKey key = Registry.CurrentUser.OpenSubKey(RunKeyPath, false))
            {
                if (key == null)
                {
                    return false;
                }

                object value = key.GetValue(valueName, null, RegistryValueOptions.DoNotExpandEnvironmentNames);
                string text = value as string;
                return !string.IsNullOrWhiteSpace(text);
            }
        }

        /// <summary>
        /// 启用时写入值 "\"exe\" --startup"；停用时删除该值。异常向上抛出。
        /// executablePath 首尾若带双引号会先去掉；停用时不要求提供路径。
        /// </summary>
        public static void SetEnabled(bool enabled, string executablePath, string valueName = DefaultValueName)
        {
            ValidateValueName(valueName);

            if (!enabled)
            {
                using (RegistryKey key = Registry.CurrentUser.OpenSubKey(RunKeyPath, true))
                {
                    if (key != null)
                    {
                        key.DeleteValue(valueName, false);
                    }
                }
                return;
            }

            string path = NormalizeExecutablePath(executablePath);
            string command = "\"" + path + "\"" + StartupArgument;

            using (RegistryKey key = Registry.CurrentUser.CreateSubKey(RunKeyPath, true))
            {
                if (key == null)
                {
                    throw new InvalidOperationException("无法打开开机启动注册表项。");
                }
                key.SetValue(valueName, command, RegistryValueKind.String);
            }
        }

        private static void ValidateValueName(string valueName)
        {
            if (string.IsNullOrEmpty(valueName))
            {
                throw new ArgumentException("启动项值名称不能为空。", nameof(valueName));
            }
        }

        private static string NormalizeExecutablePath(string executablePath)
        {
            string path = (executablePath ?? string.Empty).Trim();
            if (path.Length >= 2 && path[0] == '"' && path[path.Length - 1] == '"')
            {
                path = path.Substring(1, path.Length - 2).Trim();
            }
            if (path.Length == 0)
            {
                throw new ArgumentException("启用开机启动时必须提供可执行文件路径。", nameof(executablePath));
            }
            if (path.IndexOf('"') >= 0)
            {
                throw new ArgumentException("可执行文件路径不能包含双引号。", nameof(executablePath));
            }
            return path;
        }
    }
}
