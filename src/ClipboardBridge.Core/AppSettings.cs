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
            MaxAutoPackMegabytes = 10;
            ChunkingEnabled = false;
            ChunkPayloadChars = 300000;
            ChunkIntervalMs = 800;
            ReceiverHotkey = "Ctrl+Alt+V";
            RestoreClipboardAfterPaste = true;
            AutoStart = false;
            AllowExecutablePaste = false;
        }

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

        [DataMember(Name = "chunkPayloadChars")]
        public int ChunkPayloadChars { get; set; }

        [DataMember(Name = "chunkIntervalMs")]
        public int ChunkIntervalMs { get; set; }

        [DataMember(Name = "receiverHotkey")]
        public string ReceiverHotkey { get; set; }

        [DataMember(Name = "restoreClipboardAfterPaste")]
        public bool RestoreClipboardAfterPaste { get; set; }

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
                ChunkPayloadChars = ChunkPayloadChars,
                ChunkIntervalMs = ChunkIntervalMs,
                ReceiverHotkey = ReceiverHotkey,
                RestoreClipboardAfterPaste = RestoreClipboardAfterPaste,
                AutoStart = AutoStart,
                AllowExecutablePaste = AllowExecutablePaste
            };
        }
    }
}
