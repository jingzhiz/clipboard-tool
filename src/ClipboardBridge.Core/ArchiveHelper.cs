using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.IO.Compression;

namespace ClipboardBridge.Core
{
    /// <summary>
    /// 文件/文件夹与 zip 负载之间的打包与安全解压。
    /// </summary>
    public static class ArchiveHelper
    {
        private const long MaxExtractBytes = 512L * 1024 * 1024;
        private const int MaxSegmentLength = 255;
        private const int CopyBufferSize = 81920;

        private static readonly string[] RiskyExtensionList =
        {
            ".exe", ".scr", ".com", ".pif", ".bat", ".cmd", ".ps1", ".psm1",
            ".vbs", ".vbe", ".js", ".jse", ".wsf", ".wsh", ".msi", ".msp", ".msu",
            ".lnk", ".hta", ".jar", ".reg", ".dll", ".cpl", ".scf", ".inf", ".url",
            ".docm", ".xlsm", ".pptm"
        };

        private static readonly HashSet<string> RiskyExtensionSet =
            new HashSet<string>(RiskyExtensionList, StringComparer.OrdinalIgnoreCase);

        private static readonly IReadOnlyCollection<string> RiskyExtensionView =
            Array.AsReadOnly(RiskyExtensionList);

        private static readonly char[] PathSeparators = { '/', '\\' };

        private static readonly HashSet<string> ReservedDeviceNames =
            new HashSet<string>(StringComparer.OrdinalIgnoreCase)
            {
                "CON", "PRN", "AUX", "NUL",
                "COM1", "COM2", "COM3", "COM4", "COM5", "COM6", "COM7", "COM8", "COM9",
                "LPT1", "LPT2", "LPT3", "LPT4", "LPT5", "LPT6", "LPT7", "LPT8", "LPT9"
            };

        public static IReadOnlyCollection<string> RiskyExtensions
        {
            get { return RiskyExtensionView; }
        }

        /// <summary>文件 + 文件夹递归求字节数；路径必须存在。</summary>
        public static long GetTotalSizeBytes(IEnumerable<string> paths)
        {
            if (paths == null)
            {
                throw new ArgumentNullException("paths");
            }

            long total = 0;
            foreach (string raw in paths)
            {
                if (string.IsNullOrWhiteSpace(raw))
                {
                    throw new ArgumentException("路径不能为空", "paths");
                }

                if (Directory.Exists(raw))
                {
                    foreach (string file in EnumerateFilesRecursive(raw))
                    {
                        total = AddChecked(total, new FileInfo(file).Length);
                    }
                }
                else if (File.Exists(raw))
                {
                    total = AddChecked(total, new FileInfo(raw).Length);
                }
                else
                {
                    throw new FileNotFoundException("路径不存在：" + raw, raw);
                }
            }

            return total;
        }

        /// <summary>把文件/文件夹列表打成 zip 传输包。顶层重名自动追加 " (2)"、" (3)"…</summary>
        public static TransferPackage PackPaths(IList<string> paths)
        {
            if (paths == null)
            {
                throw new ArgumentNullException("paths");
            }

            if (paths.Count == 0)
            {
                throw new ArgumentException("没有可打包的路径", "paths");
            }

            var items = new List<PackItem>(paths.Count);
            foreach (string raw in paths)
            {
                if (string.IsNullOrWhiteSpace(raw))
                {
                    throw new ArgumentException("路径不能为空", "paths");
                }

                string full;
                try
                {
                    full = Path.GetFullPath(raw);
                }
                catch (Exception ex)
                {
                    throw new ArgumentException("无效的路径：" + raw + "（" + ex.Message + "）", "paths");
                }

                bool isDirectory = Directory.Exists(full);
                if (!isDirectory && !File.Exists(full))
                {
                    throw new FileNotFoundException("路径不存在：" + raw, raw);
                }

                items.Add(new PackItem
                {
                    FullPath = full,
                    IsDirectory = isDirectory,
                    BaseName = GetBaseName(full, isDirectory)
                });
            }

            var usedNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (PackItem item in items)
            {
                item.EntryName = MakeUniqueName(item.BaseName, item.IsDirectory, usedNames);
            }

            string displayName = items.Count == 1
                ? items[0].BaseName
                : items.Count.ToString(CultureInfo.InvariantCulture) + " 项";

            using (var output = new MemoryStream())
            {
                using (var zip = new ZipArchive(output, ZipArchiveMode.Create, true))
                {
                    foreach (PackItem item in items)
                    {
                        if (item.IsDirectory)
                        {
                            AddDirectory(zip, item.FullPath, item.EntryName);
                        }
                        else
                        {
                            AddFile(zip, item.FullPath, item.EntryName);
                        }
                    }
                }

                return new TransferPackage
                {
                    Kind = TransferKind.Files,
                    Name = displayName,
                    Payload = output.ToArray()
                };
            }
        }

        /// <summary>
        /// 安全解压到目标目录（覆盖已存在文件），返回去重后的顶层绝对路径（文件或目录）。
        /// 拒绝 zip-slip / 绝对路径 / 非法段；解压后总大小不得超过 512MB。
        /// </summary>
        public static IReadOnlyList<string> ExtractToDirectory(byte[] zipBytes, string destinationDirectory)
        {
            if (zipBytes == null)
            {
                throw new ArgumentNullException("zipBytes");
            }

            if (string.IsNullOrWhiteSpace(destinationDirectory))
            {
                throw new ArgumentException("解压目标目录不能为空", "destinationDirectory");
            }

            string destinationFull = Path.GetFullPath(destinationDirectory);
            Directory.CreateDirectory(destinationFull);
            string destinationPrefix = destinationFull.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)
                + Path.DirectorySeparatorChar;

            var topLevel = new List<string>();
            var topSeen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            long totalDeclared = 0;
            long totalWritten = 0;

            using (var input = new MemoryStream(zipBytes, false))
            using (var zip = new ZipArchive(input, ZipArchiveMode.Read))
            {
                foreach (ZipArchiveEntry entry in zip.Entries)
                {
                    string normalized = NormalizeEntryPath(entry.FullName);
                    if (normalized.Length == 0)
                    {
                        continue;
                    }

                    bool isDirectoryEntry = normalized.EndsWith("/", StringComparison.Ordinal);
                    string trimmed = normalized.TrimEnd('/');
                    string relativeOsPath = trimmed.Replace('/', Path.DirectorySeparatorChar);

                    string fullPath;
                    try
                    {
                        fullPath = Path.GetFullPath(Path.Combine(destinationFull, relativeOsPath));
                    }
                    catch (Exception ex)
                    {
                        throw new InvalidDataException("压缩包条目路径无效：" + ex.Message, ex);
                    }

                    if (!fullPath.StartsWith(destinationPrefix, StringComparison.OrdinalIgnoreCase))
                    {
                        throw new InvalidDataException("压缩包条目试图越出目标目录（zip-slip）：" + entry.FullName);
                    }

                    if (isDirectoryEntry)
                    {
                        Directory.CreateDirectory(fullPath);
                    }
                    else
                    {
                        if (entry.Length < 0 || entry.Length > MaxExtractBytes ||
                            totalDeclared > MaxExtractBytes - entry.Length)
                        {
                            throw new InvalidDataException("解压后总大小超过 512MB 上限");
                        }

                        totalDeclared += entry.Length;

                        string parent = Path.GetDirectoryName(fullPath);
                        if (!string.IsNullOrEmpty(parent))
                        {
                            Directory.CreateDirectory(parent);
                        }

                        using (Stream entryStream = entry.Open())
                        using (var fileStream = new FileStream(fullPath, FileMode.Create, FileAccess.Write, FileShare.None))
                        {
                            byte[] buffer = new byte[CopyBufferSize];
                            int read;
                            while ((read = entryStream.Read(buffer, 0, buffer.Length)) > 0)
                            {
                                totalWritten += read;
                                if (totalWritten > MaxExtractBytes)
                                {
                                    throw new InvalidDataException("解压后总大小超过 512MB 上限");
                                }

                                fileStream.Write(buffer, 0, read);
                            }
                        }
                    }

                    int firstSeparator = trimmed.IndexOf('/');
                    string firstSegment = firstSeparator < 0 ? trimmed : trimmed.Substring(0, firstSeparator);
                    string topPath = Path.GetFullPath(Path.Combine(destinationFull, firstSegment));
                    if (topSeen.Add(topPath))
                    {
                        topLevel.Add(topPath);
                    }
                }
            }

            return topLevel.AsReadOnly();
        }

        /// <summary>压缩包内是否有风险扩展名条目（大小写不敏感，含嵌套目录；忽略末尾空格/点绕过）。</summary>
        public static bool ContainsExecutableEntries(byte[] zipBytes)
        {
            if (zipBytes == null)
            {
                throw new ArgumentNullException("zipBytes");
            }

            using (var input = new MemoryStream(zipBytes, false))
            using (var zip = new ZipArchive(input, ZipArchiveMode.Read))
            {
                foreach (ZipArchiveEntry entry in zip.Entries)
                {
                    string name = entry.FullName;
                    if (name.EndsWith("/", StringComparison.Ordinal) || name.EndsWith("\\", StringComparison.Ordinal))
                    {
                        continue;
                    }

                    if (IsRiskyName(name))
                    {
                        return true;
                    }
                }
            }

            return false;
        }

        /// <summary>路径集合（含目录递归）中是否有风险扩展名的文件。</summary>
        public static bool ContainsExecutablePaths(IEnumerable<string> paths)
        {
            if (paths == null)
            {
                throw new ArgumentNullException("paths");
            }

            foreach (string raw in paths)
            {
                if (string.IsNullOrWhiteSpace(raw))
                {
                    continue;
                }

                if (Directory.Exists(raw))
                {
                    foreach (string file in EnumerateFilesRecursive(raw))
                    {
                        if (IsRiskyName(file))
                        {
                            return true;
                        }
                    }
                }
                else if (IsRiskyName(raw))
                {
                    return true;
                }
            }

            return false;
        }

        // ------------------------------------------------------------------
        // 内部实现
        // ------------------------------------------------------------------

        private static bool IsRiskyName(string name)
        {
            if (string.IsNullOrEmpty(name))
            {
                return false;
            }

            int separator = name.LastIndexOfAny(PathSeparators);
            if (separator >= 0)
            {
                name = name.Substring(separator + 1);
            }

            name = name.TrimEnd(' ', '.');
            if (name.Length == 0)
            {
                return false;
            }

            string extension = Path.GetExtension(name);
            return extension.Length > 0 && RiskyExtensionSet.Contains(extension);
        }

        private static long AddChecked(long total, long value)
        {
            try
            {
                return checked(total + value);
            }
            catch (OverflowException)
            {
                throw new InvalidOperationException("路径总大小超出可表示范围");
            }
        }

        private static IEnumerable<string> EnumerateFilesRecursive(string directory)
        {
            var stack = new Stack<string>();
            stack.Push(directory);
            while (stack.Count > 0)
            {
                string current = stack.Pop();

                string[] files = Directory.GetFiles(current);
                Array.Sort(files, StringComparer.OrdinalIgnoreCase);
                for (int i = 0; i < files.Length; i++)
                {
                    yield return files[i];
                }

                string[] directories = Directory.GetDirectories(current);
                Array.Sort(directories, StringComparer.OrdinalIgnoreCase);
                for (int i = directories.Length - 1; i >= 0; i--)
                {
                    string child = directories[i];
                    FileAttributes attributes = File.GetAttributes(child);
                    if ((attributes & FileAttributes.ReparsePoint) != 0)
                    {
                        continue; // 避免符号链接/联接点造成环路或越界
                    }

                    stack.Push(child);
                }
            }
        }

        private static string GetBaseName(string fullPath, bool isDirectory)
        {
            string trimmed = fullPath.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            string name = isDirectory ? Path.GetFileName(trimmed) : Path.GetFileName(fullPath);
            if (string.IsNullOrEmpty(name))
            {
                name = trimmed.Replace(":", string.Empty).Trim(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
                if (string.IsNullOrEmpty(name))
                {
                    name = "root";
                }
            }

            return name;
        }

        private static string MakeUniqueName(string baseName, bool isDirectory, HashSet<string> usedNames)
        {
            if (usedNames.Add(baseName))
            {
                return baseName;
            }

            string stem = baseName;
            string extension = string.Empty;
            if (!isDirectory)
            {
                stem = Path.GetFileNameWithoutExtension(baseName);
                extension = Path.GetExtension(baseName);
                if (string.IsNullOrEmpty(stem))
                {
                    stem = baseName;
                    extension = string.Empty;
                }
            }

            for (int n = 2; ; n++)
            {
                string candidate = stem + " (" + n.ToString(CultureInfo.InvariantCulture) + ")" + extension;
                if (usedNames.Add(candidate))
                {
                    return candidate;
                }
            }
        }

        private static void AddFile(ZipArchive zip, string sourceFile, string entryName)
        {
            ZipArchiveEntry entry = zip.CreateEntry(entryName, CompressionLevel.Optimal);
            using (Stream entryStream = entry.Open())
            using (var fileStream = new FileStream(sourceFile, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
            {
                fileStream.CopyTo(entryStream, CopyBufferSize);
            }
        }

        private static void AddDirectory(ZipArchive zip, string sourceDir, string entryPrefix)
        {
            zip.CreateEntry(entryPrefix + "/", CompressionLevel.NoCompression);

            string[] files = Directory.GetFiles(sourceDir);
            Array.Sort(files, StringComparer.OrdinalIgnoreCase);
            foreach (string file in files)
            {
                AddFile(zip, file, entryPrefix + "/" + Path.GetFileName(file));
            }

            string[] directories = Directory.GetDirectories(sourceDir);
            Array.Sort(directories, StringComparer.OrdinalIgnoreCase);
            foreach (string directory in directories)
            {
                FileAttributes attributes = File.GetAttributes(directory);
                if ((attributes & FileAttributes.ReparsePoint) != 0)
                {
                    continue;
                }

                AddDirectory(zip, directory, entryPrefix + "/" + Path.GetFileName(directory));
            }
        }

        /// <summary>
        /// 规范化 zip 条目名：统一 '/' 分隔，拒绝绝对路径、".."、盘符、ADS ':'、
        /// 非法文件名字符、保留设备名、尾部空格/点（Windows 别名绕过）。
        /// 返回 "" 表示根条目（可跳过）。
        /// </summary>
        private static string NormalizeEntryPath(string entryName)
        {
            if (entryName == null)
            {
                throw new InvalidDataException("压缩包条目名为空");
            }

            string name = entryName.Replace('\\', '/');
            if (name.IndexOf('\0') >= 0)
            {
                throw new InvalidDataException("压缩包条目名包含非法字符");
            }

            if (name.StartsWith("/", StringComparison.Ordinal))
            {
                throw new InvalidDataException("压缩包条目使用绝对路径（zip-slip）：" + entryName);
            }

            char[] invalidFileChars = Path.GetInvalidFileNameChars();
            string[] segments = name.Split('/');
            var safeSegments = new List<string>(segments.Length);
            foreach (string segment in segments)
            {
                if (segment.Length == 0 || segment == ".")
                {
                    continue;
                }

                string canonical = segment.TrimEnd(' ', '.');
                if (canonical.Length == 0)
                {
                    throw new InvalidDataException("压缩包条目名包含无效路径段：" + entryName);
                }

                if (canonical == "..")
                {
                    throw new InvalidDataException("压缩包条目试图越出目标目录（zip-slip）：" + entryName);
                }

                if (segment.Length != canonical.Length)
                {
                    throw new InvalidDataException("压缩包条目名包含尾部空格或点：" + entryName);
                }

                if (segment.Length > MaxSegmentLength)
                {
                    throw new InvalidDataException("压缩包条目名的路径段过长：" + entryName);
                }

                if (segment.IndexOf(':') >= 0 || segment.IndexOfAny(invalidFileChars) >= 0)
                {
                    throw new InvalidDataException("压缩包条目名包含非法字符：" + entryName);
                }

                string stem = canonical;
                int dot = stem.IndexOf('.');
                if (dot >= 0)
                {
                    stem = stem.Substring(0, dot);
                }

                if (ReservedDeviceNames.Contains(stem.TrimEnd(' ')))
                {
                    throw new InvalidDataException("压缩包条目名使用了保留的设备名：" + entryName);
                }

                safeSegments.Add(segment);
            }

            if (safeSegments.Count == 0)
            {
                return string.Empty;
            }

            string result = string.Join("/", safeSegments);
            if (entryName.EndsWith("/", StringComparison.Ordinal) || entryName.EndsWith("\\", StringComparison.Ordinal))
            {
                result += "/";
            }

            return result;
        }

        private sealed class PackItem
        {
            public string FullPath;
            public bool IsDirectory;
            public string BaseName;
            public string EntryName;
        }
    }
}
