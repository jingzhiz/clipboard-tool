using System;

namespace ClipboardBridge.Core
{
    public enum TransferKind
    {
        Files,
        Image,
        Text
    }

    public sealed class TransferPackage
    {
        public TransferKind Kind { get; set; }
        public string Name { get; set; }
        public byte[] Payload { get; set; }
    }

    public sealed class EnvelopePart
    {
        public string Id { get; set; }
        public int Index { get; set; }
        public int Total { get; set; }
        public TransferKind Kind { get; set; }
        public string Name { get; set; }
        public string PayloadHash { get; set; }
        public long OriginalSize { get; set; }
        public string Data { get; set; }
        public string Raw { get; set; }
    }

    public sealed class AssemblyResult
    {
        public string Id { get; set; }
        public bool Complete { get; set; }
        public bool DuplicatePart { get; set; }
        public int ReceivedParts { get; set; }
        public int TotalParts { get; set; }
        public TransferPackage Package { get; set; }
    }

    /// <summary>未完成会话的接收进度快照：供接收端展示“已收 k/N 块、缺哪几块”。</summary>
    public sealed class AssemblyProgress
    {
        public string Id { get; set; }
        public string Name { get; set; }
        public int ReceivedParts { get; set; }
        public int TotalParts { get; set; }

        /// <summary>尚未收到的块序号（1 基，升序）。</summary>
        public int[] MissingParts { get; set; }

        /// <summary>该会话最近一次收到新块的时间（UTC）。</summary>
        public DateTime LastUpdateUtc { get; set; }

        public string MissingText
        {
            get
            {
                if (MissingParts == null || MissingParts.Length == 0)
                {
                    return string.Empty;
                }

                var parts = new string[MissingParts.Length];
                for (int i = 0; i < MissingParts.Length; i++)
                {
                    parts[i] = MissingParts[i].ToString();
                }

                return string.Join(",", parts);
            }
        }
    }

    public sealed class EnvelopeFormatException : Exception
    {
        public EnvelopeFormatException(string message)
            : base(message)
        {
        }

        public EnvelopeFormatException(string message, Exception innerException)
            : base(message, innerException)
        {
        }
    }

    public static class BridgeModes
    {
        public const string Sender = "sender";
        public const string Receiver = "receiver";
    }
}
