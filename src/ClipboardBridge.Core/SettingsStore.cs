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

                if (dto.ChunkThresholdMegabytes.HasValue)
                {
                    settings.ChunkThresholdMegabytes = dto.ChunkThresholdMegabytes.Value;
                }

                if (dto.ChunkPayloadChars.HasValue)
                {
                    settings.ChunkPayloadChars = dto.ChunkPayloadChars.Value;
                }

                if (dto.ChunkIntervalMs.HasValue)
                {
                    settings.ChunkIntervalMs = dto.ChunkIntervalMs.Value;
                }

                // chunkRepeatRounds 已废弃（分块改为只发一遍，丢块靠托盘“重发上一个文件”补），旧值读取后丢弃；
                // 它只作为“上一版文件”的标志：有它（或本版的 chunkThresholdMegabytes）时尊重用户显式关闭分块的选择。
                bool currentFormat = dto.ChunkThresholdMegabytes.HasValue;
                bool modernFile = currentFormat || dto.ChunkRepeatRounds.HasValue;

                if (!modernFile)
                {
                    // 旧版本把“分块发送”默认关闭；新版本改为默认自动分块，升级时一次性打开，免得老用户还得手动进设置。
                    if (!dto.ChunkingEnabled.HasValue || !dto.ChunkingEnabled.Value)
                    {
                        settings.ChunkingEnabled = true;
                    }
                }

                if (!currentFormat)
                {
                    // 旧版本把默认值原样写进了设置文件（5 MB / 100 万字符，更早是 30 万），分块又碎又慢。
                    // 值仍等于旧默认值时视为“用户没改过”，一次性升级到新默认；用户自己填过的其他值不动。
                    if (dto.ChunkPayloadChars.HasValue
                        && (dto.ChunkPayloadChars.Value == 5 * AppSettings.CharsPerMegabyte
                            || dto.ChunkPayloadChars.Value == 1000000
                            || dto.ChunkPayloadChars.Value == 300000))
                    {
                        settings.ChunkPayloadChars = AppSettings.DefaultChunkPayloadChars;
                    }
                }

                // 旧版本把默认值原样写进了设置文件（5 MB / 100 万字符 / 500 ms，更早是 30 万 / 800 ms），分块又碎又慢。
                // 块间隔不再提供设置，旧默认值（500 / 800 ms）同样视为没改过。
                if (dto.ChunkIntervalMs.HasValue
                    && (dto.ChunkIntervalMs.Value == 500 || dto.ChunkIntervalMs.Value == 800))
                {
                    settings.ChunkIntervalMs = AppSettings.DefaultChunkIntervalMs;
                }

                if (dto.TextOnlyClipboardWrite.HasValue)
                {
                    settings.TextOnlyClipboardWrite = dto.TextOnlyClipboardWrite.Value;
                }

                if (dto.RestoreNativeAfterSend.HasValue)
                {
                    settings.RestoreNativeAfterSend = dto.RestoreNativeAfterSend.Value;
                }

                // receiverHotkey / restoreClipboardAfterPaste：接收端热键已移除，旧文件里的这两个值读取后直接丢弃。

                if (dto.AutoRestoreOnReceive.HasValue)
                {
                    settings.AutoRestoreOnReceive = dto.AutoRestoreOnReceive.Value;
                }

                if (dto.ReceiveRetentionDays.HasValue)
                {
                    settings.ReceiveRetentionDays = dto.ReceiveRetentionDays.Value;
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

            int retentionDays = AppSettings.NormalizeRetentionDays(settings.ReceiveRetentionDays);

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
                ChunkThresholdMegabytes = Clamp(settings.ChunkThresholdMegabytes, 1, 100),
                ChunkPayloadChars = Clamp(settings.ChunkPayloadChars, 10000, AppSettings.MaxChunkPayloadChars),
                ChunkIntervalMs = Clamp(settings.ChunkIntervalMs, 200, 5000),
                TextOnlyClipboardWrite = settings.TextOnlyClipboardWrite,
                RestoreNativeAfterSend = settings.RestoreNativeAfterSend,
                AutoRestoreOnReceive = settings.AutoRestoreOnReceive,
                ReceiveRetentionDays = retentionDays,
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

            [DataMember(Name = "chunkThresholdMegabytes")]
            public int? ChunkThresholdMegabytes { get; set; }

            [DataMember(Name = "chunkPayloadChars")]
            public int? ChunkPayloadChars { get; set; }

            [DataMember(Name = "chunkIntervalMs")]
            public int? ChunkIntervalMs { get; set; }

            /// <summary>已废弃（分块不再循环重发）；只用来识别上一版设置文件，读取后丢弃。</summary>
            [DataMember(Name = "chunkRepeatRounds")]
            public int? ChunkRepeatRounds { get; set; }

            [DataMember(Name = "textOnlyClipboardWrite")]
            public bool? TextOnlyClipboardWrite { get; set; }

            [DataMember(Name = "restoreNativeAfterSend")]
            public bool? RestoreNativeAfterSend { get; set; }

            [DataMember(Name = "autoRestoreOnReceive")]
            public bool? AutoRestoreOnReceive { get; set; }

            [DataMember(Name = "receiveRetentionDays")]
            public int? ReceiveRetentionDays { get; set; }

            // 已废弃：接收端热键与“粘贴后恢复信封”已移除，仅为兼容旧 settings.json 保留（读取后忽略）。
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
