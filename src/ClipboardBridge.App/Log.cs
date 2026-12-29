using System;
using System.IO;
using System.Text;
using ClipboardBridge.Core;

namespace ClipboardBridge.App
{
    /// <summary>
    /// 极简线程安全日志：追加写 BridgePaths.LogPath，单文件超过约 2MB 滚动为 bridge.old.log（只留 1 个旧文件）。
    /// 日志中绝不写入剪贴板正文、文本内容或文件内容，只记录类型、大小、名称与错误摘要。
    /// </summary>
    internal static class Log
    {
        private const long MaxBytes = 2L * 1024 * 1024;
        private static readonly object Sync = new object();
        private static readonly UTF8Encoding Utf8NoBom = new UTF8Encoding(false);

        public static void Info(string message)
        {
            Write("INFO", message, null);
        }

        public static void Warn(string message)
        {
            Write("WARN", message, null);
        }

        public static void Error(string message, Exception exception = null)
        {
            Write("ERROR", message, exception);
        }

        private static void Write(string level, string message, Exception exception)
        {
            try
            {
                lock (Sync)
                {
                    string path = BridgePaths.LogPath;
                    string directory = Path.GetDirectoryName(path);
                    if (!string.IsNullOrEmpty(directory))
                    {
                        Directory.CreateDirectory(directory);
                    }

                    RollIfNeeded(path);

                    var builder = new StringBuilder(256);
                    builder.Append(DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss.fff")).Append(" [").Append(level).Append("] ");
                    builder.Append(message ?? string.Empty);
                    if (exception != null)
                    {
                        builder.Append(" | ").Append(exception.GetType().Name).Append(": ").Append(exception.Message);
                        if (!string.IsNullOrEmpty(exception.StackTrace))
                        {
                            builder.AppendLine();
                            builder.Append(exception.StackTrace);
                        }
                    }

                    builder.AppendLine();
                    File.AppendAllText(path, builder.ToString(), Utf8NoBom);
                }
            }
            catch
            {
                // 写日志失败绝不能影响主流程。
            }
        }

        private static void RollIfNeeded(string path)
        {
            try
            {
                var info = new FileInfo(path);
                if (!info.Exists || info.Length < MaxBytes)
                {
                    return;
                }

                string oldPath = Path.Combine(info.DirectoryName ?? string.Empty, "bridge.old.log");
                try
                {
                    if (File.Exists(oldPath))
                    {
                        File.Delete(oldPath);
                    }

                    File.Move(path, oldPath);
                }
                catch
                {
                    // 滚动失败（例如旧文件被占用）时继续往原文件追加，不影响功能。
                }
            }
            catch
            {
                // 同上。
            }
        }
    }
}
