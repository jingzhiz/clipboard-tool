using System.Runtime.Serialization;

namespace ClipboardBridge.Core
{
    [DataContract]
    public sealed class AppSettings
    {
        public AppSettings()
        {
            Mode = BridgeModes.Receiver;
            AutoPackFiles = true;
            AutoPackImages = true;
            ImageEncoding = "auto";
            JpegQuality = 90;
            MaxImageDimension = 0;
            // 面向“双击即用”的默认值：信封超过阈值（10 MB）才按每块 3 MB 分块，依次写入一次；用户无需进设置。
            MaxAutoPackMegabytes = 50;
            ChunkingEnabled = true;
            ChunkThresholdMegabytes = DefaultChunkThresholdMegabytes;
            ChunkPayloadChars = DefaultChunkPayloadChars;
            ChunkIntervalMs = DefaultChunkIntervalMs;
            TextOnlyClipboardWrite = true;
            RestoreNativeAfterSend = true;
            AutoRestoreOnReceive = true;
            ReceiveRetentionDays = 3;
            AutoStart = false;
            AllowExecutablePaste = false;
        }

        /// <summary>设置界面里“每块大小”按 MB 填写，内部换算成字符数（信封是纯 ASCII 文本，1 字符 = 1 字节）。</summary>
        public const int CharsPerMegabyte = 1024 * 1024;

        /// <summary>信封总长（按字符）超过该值才开始分块；不超过时整份信封一次写入。</summary>
        public const int DefaultChunkThresholdMegabytes = 10;

        public const int DefaultChunkPayloadChars = 3 * CharsPerMegabyte;

        public const int MaxChunkPayloadChars = 20 * CharsPerMegabyte;

        /// <summary>分块发送的内置节奏：相邻两块之间留给跨网通道读取的时间；不再提供设置。</summary>
        public const int DefaultChunkIntervalMs = 300;

        /// <summary>接收目录保留期的三个可选项（天）：默认 3 天，可选 1 周、1 个月。</summary>
        public static readonly int[] RetentionChoices = { 3, 7, 30 };

        public const int DefaultRetentionDays = 3;

        [DataMember(Name = "mode")]
        public string Mode { get; set; }

        [DataMember(Name = "autoPackFiles")]
        public bool AutoPackFiles { get; set; }

        [DataMember(Name = "autoPackImages")]
        public bool AutoPackImages { get; set; }

        [DataMember(Name = "imageEncoding")]
        public string ImageEncoding { get; set; }

        [DataMember(Name = "jpegQuality")]
        public int JpegQuality { get; set; }

        [DataMember(Name = "maxImageDimension")]
        public int MaxImageDimension { get; set; }

        [DataMember(Name = "maxAutoPackMegabytes")]
        public int MaxAutoPackMegabytes { get; set; }

        [DataMember(Name = "chunkingEnabled")]
        public bool ChunkingEnabled { get; set; }

        /// <summary>分块阈值（MB）：信封超过它才分块；范围 1..100。</summary>
        [DataMember(Name = "chunkThresholdMegabytes")]
        public int ChunkThresholdMegabytes { get; set; }

        [DataMember(Name = "chunkPayloadChars")]
        public int ChunkPayloadChars { get; set; }

        [DataMember(Name = "chunkIntervalMs")]
        public int ChunkIntervalMs { get; set; }

        /// <summary>
        /// 写入信封时只放纯文本（不附带原始 FileDrop/Bitmap）。实测有的跨网通道只转发纯文本剪贴板，
        /// 带文件/图片格式的 DataObject 会被当作“文件传输”丢弃；开启后本机粘贴得到的是信封文本。
        /// </summary>
        [DataMember(Name = "textOnlyClipboardWrite")]
        public bool TextOnlyClipboardWrite { get; set; }

        /// <summary>
        /// 只写纯文本信封时，写完后稍等片刻（让跨网通道读走）再把原始文件/图片写回剪贴板，
        /// 这样外网本机 Ctrl+V 粘出来的仍是截图/文件而不是信封文本。手动粘贴文本框的通道请关闭。
        /// </summary>
        [DataMember(Name = "restoreNativeAfterSend")]
        public bool RestoreNativeAfterSend { get; set; }

        /// <summary>
        /// 接收完成后立即把原生内容（文件/图片/文本）写回剪贴板，用户直接 Ctrl+V 即可，不必按热键。
        /// 发送端手动重发时会再次覆盖剪贴板，接收端在重发完成后同样自动还原。
        /// </summary>
        [DataMember(Name = "autoRestoreOnReceive")]
        public bool AutoRestoreOnReceive { get; set; }

        /// <summary>接收目录保留期（天），只能是 <see cref="RetentionChoices"/> 之一；更早的接收目录会在启动与每次接收后清理。</summary>
        [DataMember(Name = "receiveRetentionDays")]
        public int ReceiveRetentionDays { get; set; }

        [DataMember(Name = "autoStart")]
        public bool AutoStart { get; set; }

        [DataMember(Name = "allowExecutablePaste")]
        public bool AllowExecutablePaste { get; set; }

        public AppSettings Clone()
        {
            return new AppSettings
            {
                Mode = Mode,
                AutoPackFiles = AutoPackFiles,
                AutoPackImages = AutoPackImages,
                ImageEncoding = ImageEncoding,
                JpegQuality = JpegQuality,
                MaxImageDimension = MaxImageDimension,
                MaxAutoPackMegabytes = MaxAutoPackMegabytes,
                ChunkingEnabled = ChunkingEnabled,
                ChunkThresholdMegabytes = ChunkThresholdMegabytes,
                ChunkPayloadChars = ChunkPayloadChars,
                ChunkIntervalMs = ChunkIntervalMs,
                TextOnlyClipboardWrite = TextOnlyClipboardWrite,
                RestoreNativeAfterSend = RestoreNativeAfterSend,
                AutoRestoreOnReceive = AutoRestoreOnReceive,
                ReceiveRetentionDays = ReceiveRetentionDays,
                AutoStart = AutoStart,
                AllowExecutablePaste = AllowExecutablePaste
            };
        }

        /// <summary>把任意值归一到三个保留期选项之一：命中即保留，否则回落到默认 3 天。</summary>
        public static int NormalizeRetentionDays(int days)
        {
            foreach (int choice in RetentionChoices)
            {
                if (days == choice)
                {
                    return days;
                }
            }

            return DefaultRetentionDays;
        }
    }
}
