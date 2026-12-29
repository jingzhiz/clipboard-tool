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
