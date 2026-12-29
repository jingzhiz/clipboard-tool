using System;
using System.IO;

namespace ClipboardBridge.Core
{
    public static class BridgePaths
    {
        private const string DataDirectoryEnvironmentVariable = "CLIPBOARD_BRIDGE_DATA";

        /// <summary>
        /// 每次调用都读取环境变量 CLIPBOARD_BRIDGE_DATA（非空时覆盖）；
        /// 默认 %LOCALAPPDATA%\ClipboardBridge。
        /// </summary>
        public static string DataDirectory
        {
            get
            {
                string overridden = Environment.GetEnvironmentVariable(DataDirectoryEnvironmentVariable);
                if (!string.IsNullOrWhiteSpace(overridden))
                {
                    return overridden.Trim();
                }

                return Path.Combine(
                    Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                    "ClipboardBridge");
            }
        }

        public static string SettingsPath
        {
            get { return Path.Combine(DataDirectory, "settings.json"); }
        }

        public static string ReceivedDirectory
        {
            get { return Path.Combine(DataDirectory, "Received"); }
        }

        public static string LogPath
        {
            get { return Path.Combine(DataDirectory, "logs", "bridge.log"); }
        }

        public static void EnsureDirectories()
        {
            Directory.CreateDirectory(DataDirectory);
            Directory.CreateDirectory(ReceivedDirectory);
            string logDirectory = Path.GetDirectoryName(LogPath);
            if (!string.IsNullOrEmpty(logDirectory))
            {
                Directory.CreateDirectory(logDirectory);
            }
        }
    }
}
