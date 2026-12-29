using System;
using System.IO;
using System.Runtime.Serialization;
using System.Runtime.Serialization.Json;
using System.Text;

namespace ClipboardBridge.Core
{
    /// <summary>
    /// settings.json 的持久化：读取永不抛异常（缺失/损坏回退默认值），
    /// 保存前 Normalize 并原子写（临时文件 + 替换）。
    /// </summary>
    public sealed class SettingsStore
    {
        private const string DefaultHotkey = "Ctrl+Alt+V";
        private static readonly UTF8Encoding StrictUtf8 = new UTF8Encoding(false, true);

        private readonly string _filePath;

        public SettingsStore(string filePath)
        {
            if (string.IsNullOrWhiteSpace(filePath))
            {
                throw new ArgumentException("设置文件路径不能为空", "filePath");
            }

            _filePath = Path.GetFullPath(filePath);
        }

        /// <summary>文件缺失/损坏 → 默认值；始终 Normalize；绝不抛异常。</summary>
        public AppSettings Load()
        {
            try
            {
                if (!File.Exists(_filePath))
                {
                    return new AppSettings();
                }

                byte[] bytes = File.ReadAllBytes(_filePath);
                int offset = 0;
                if (bytes.Length >= 3 && bytes[0] == 0xEF && bytes[1] == 0xBB && bytes[2] == 0xBF)
                {
                    offset = 3; // 容忍 UTF-8 BOM
                }

                if (bytes.Length <= offset)
                {
                    return new AppSettings();
                }

                string jsonText = StrictUtf8.GetString(bytes, offset, bytes.Length - offset);
                if (!JsonSyntaxValidator.IsValid(jsonText))
                {
                    return new AppSettings();
                }

                AppSettingsDto dto;
                using (var stream = new MemoryStream(bytes, offset, bytes.Length - offset, false))
                {
                    var serializer = new DataContractJsonSerializer(typeof(AppSettingsDto));
                    dto = serializer.ReadObject(stream) as AppSettingsDto;
                }

                if (dto == null)
                {
                    return new AppSettings();
                }

                var settings = new AppSettings();
                if (dto.Mode != null)
                {
                    settings.Mode = dto.Mode;
                }

                if (dto.AutoPackFiles.HasValue)
                {
                    settings.AutoPackFiles = dto.AutoPackFiles.Value;
                }

                if (dto.AutoPackImages.HasValue)
                {
                    settings.AutoPackImages = dto.AutoPackImages.Value;
                }

                if (dto.ImageEncoding != null)
                {
                    settings.ImageEncoding = dto.ImageEncoding;
                }

                if (dto.JpegQuality.HasValue)
                {
                    settings.JpegQuality = dto.JpegQuality.Value;
                }

                if (dto.MaxImageDimension.HasValue)
                {
                    settings.MaxImageDimension = dto.MaxImageDimension.Value;
                }

                if (dto.MaxAutoPackMegabytes.HasValue)
                {
                    settings.MaxAutoPackMegabytes = dto.MaxAutoPackMegabytes.Value;
                }

                if (dto.ChunkingEnabled.HasValue)
                {
                    settings.ChunkingEnabled = dto.ChunkingEnabled.Value;
                }

                if (dto.ChunkPayloadChars.HasValue)
                {
                    settings.ChunkPayloadChars = dto.ChunkPayloadChars.Value;
                }

                if (dto.ChunkIntervalMs.HasValue)
                {
                    settings.ChunkIntervalMs = dto.ChunkIntervalMs.Value;
                }

                if (dto.ReceiverHotkey != null)
                {
                    settings.ReceiverHotkey = dto.ReceiverHotkey;
                }

                if (dto.RestoreClipboardAfterPaste.HasValue)
                {
                    settings.RestoreClipboardAfterPaste = dto.RestoreClipboardAfterPaste.Value;
                }

                if (dto.AutoStart.HasValue)
                {
                    settings.AutoStart = dto.AutoStart.Value;
                }

                if (dto.AllowExecutablePaste.HasValue)
                {
                    settings.AllowExecutablePaste = dto.AllowExecutablePaste.Value;
                }

                return Normalize(settings);
            }
            catch (Exception)
            {
                return new AppSettings();
            }
        }

        /// <summary>Normalize 后原子写（先写临时文件再替换）；会创建父目录。</summary>
        public void Save(AppSettings settings)
        {
            if (settings == null)
            {
                throw new ArgumentNullException("settings");
            }

            AppSettings normalized = Normalize(settings);

            string directory = Path.GetDirectoryName(_filePath);
            if (!string.IsNullOrEmpty(directory))
            {
                Directory.CreateDirectory(directory);
            }

            byte[] data;
            using (var output = new MemoryStream())
            {
                using (var writer = JsonReaderWriterFactory.CreateJsonWriter(output, new UTF8Encoding(false), false, true))
                {
                    var serializer = new DataContractJsonSerializer(typeof(AppSettings));
                    serializer.WriteObject(writer, normalized);
                    writer.Flush();
                }

                data = output.ToArray();
            }

            string tempPath = _filePath + ".tmp";
            try
            {
                using (var stream = new FileStream(tempPath, FileMode.Create, FileAccess.Write, FileShare.None))
                {
                    stream.Write(data, 0, data.Length);
                    stream.Flush(true);
                }

                if (File.Exists(_filePath))
                {
                    try
                    {
                        File.Replace(tempPath, _filePath, null);
                    }
                    catch (IOException)
                    {
                        File.Delete(_filePath);
                        File.Move(tempPath, _filePath);
                    }
                    catch (PlatformNotSupportedException)
                    {
                        File.Delete(_filePath);
                        File.Move(tempPath, _filePath);
                    }
                }
                else
                {
                    File.Move(tempPath, _filePath);
                }
            }
            catch
            {
                try
                {
                    if (File.Exists(tempPath))
                    {
                        File.Delete(tempPath);
                    }
                }
                catch (Exception)
                {
                    // 清理失败不掩盖原始异常
                }

                throw;
            }
        }

        /// <summary>
        /// 合法性归一化并返回新对象（不修改入参，null 入参返回默认值）。
        /// </summary>
        public static AppSettings Normalize(AppSettings settings)
        {
            if (settings == null)
            {
                return new AppSettings();
            }

            string mode = settings.Mode == BridgeModes.Sender || settings.Mode == BridgeModes.Receiver
                ? settings.Mode
                : BridgeModes.Receiver;

            string imageEncoding = settings.ImageEncoding == "auto" || settings.ImageEncoding == "png" || settings.ImageEncoding == "jpeg"
                ? settings.ImageEncoding
                : "auto";

            string hotkey = string.IsNullOrWhiteSpace(settings.ReceiverHotkey)
                ? DefaultHotkey
                : settings.ReceiverHotkey.Trim();

            return new AppSettings
            {
                Mode = mode,
                AutoPackFiles = settings.AutoPackFiles,
                AutoPackImages = settings.AutoPackImages,
                ImageEncoding = imageEncoding,
                JpegQuality = Clamp(settings.JpegQuality, 40, 100),
                MaxImageDimension = Clamp(settings.MaxImageDimension, 0, 16384),
                MaxAutoPackMegabytes = Clamp(settings.MaxAutoPackMegabytes, 1, 100),
                ChunkingEnabled = settings.ChunkingEnabled,
                ChunkPayloadChars = Clamp(settings.ChunkPayloadChars, 10000, 5000000),
                ChunkIntervalMs = Clamp(settings.ChunkIntervalMs, 200, 5000),
                ReceiverHotkey = hotkey,
                RestoreClipboardAfterPaste = settings.RestoreClipboardAfterPaste,
                AutoStart = settings.AutoStart,
                AllowExecutablePaste = settings.AllowExecutablePaste
            };
        }

        private static int Clamp(int value, int minimum, int maximum)
        {
            if (value < minimum)
            {
                return minimum;
            }

            if (value > maximum)
            {
                return maximum;
            }

            return value;
        }

        /// <summary>反序列化中转：可空字段用于区分“缺失”与“显式默认值”。</summary>
        [DataContract]
        internal sealed class AppSettingsDto
        {
            [DataMember(Name = "mode")]
            public string Mode { get; set; }

            [DataMember(Name = "autoPackFiles")]
            public bool? AutoPackFiles { get; set; }

            [DataMember(Name = "autoPackImages")]
            public bool? AutoPackImages { get; set; }

            [DataMember(Name = "imageEncoding")]
            public string ImageEncoding { get; set; }

            [DataMember(Name = "jpegQuality")]
            public int? JpegQuality { get; set; }

            [DataMember(Name = "maxImageDimension")]
            public int? MaxImageDimension { get; set; }

            [DataMember(Name = "maxAutoPackMegabytes")]
            public int? MaxAutoPackMegabytes { get; set; }

            [DataMember(Name = "chunkingEnabled")]
            public bool? ChunkingEnabled { get; set; }

            [DataMember(Name = "chunkPayloadChars")]
            public int? ChunkPayloadChars { get; set; }

            [DataMember(Name = "chunkIntervalMs")]
            public int? ChunkIntervalMs { get; set; }

            [DataMember(Name = "receiverHotkey")]
            public string ReceiverHotkey { get; set; }

            [DataMember(Name = "restoreClipboardAfterPaste")]
            public bool? RestoreClipboardAfterPaste { get; set; }

            [DataMember(Name = "autoStart")]
            public bool? AutoStart { get; set; }

            [DataMember(Name = "allowExecutablePaste")]
            public bool? AllowExecutablePaste { get; set; }
        }
    }
}
