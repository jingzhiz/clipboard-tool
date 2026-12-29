using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.IO.Compression;
using System.Text;
using System.Text.RegularExpressions;

namespace ClipboardBridge.Core.Tests
{
    internal sealed class AssertException : Exception
    {
        public AssertException(string message)
            : base(message)
        {
        }
    }

    internal static class Assert
    {
        public static void True(bool condition, string message = null)
        {
            if (!condition)
            {
                throw new AssertException(message ?? "expected true but was false");
            }
        }

        public static void False(bool condition, string message = null)
        {
            if (condition)
            {
                throw new AssertException(message ?? "expected false but was true");
            }
        }

        public static void Equal<T>(T expected, T actual, string message = null)
        {
            if (!EqualityComparer<T>.Default.Equals(expected, actual))
            {
                throw new AssertException(
                    (message == null ? string.Empty : message + " | ") +
                    "expected <" + Format(expected) + "> but was <" + Format(actual) + ">");
            }
        }

        public static void NotEqual<T>(T notExpected, T actual, string message = null)
        {
            if (EqualityComparer<T>.Default.Equals(notExpected, actual))
            {
                throw new AssertException(
                    (message == null ? string.Empty : message + " | ") +
                    "did not expect <" + Format(actual) + ">");
            }
        }

        public static void Null(object value, string message = null)
        {
            if (value != null)
            {
                throw new AssertException((message == null ? string.Empty : message + " | ") + "expected null but was <" + Format(value) + ">");
            }
        }

        public static void NotNull(object value, string message = null)
        {
            if (value == null)
            {
                throw new AssertException((message == null ? string.Empty : message + " | ") + "expected non-null value");
            }
        }

        public static void SequenceEqual(byte[] expected, byte[] actual, string message = null)
        {
            string prefix = message == null ? string.Empty : message + " | ";
            if (ReferenceEquals(expected, actual))
            {
                return;
            }

            if (expected == null || actual == null)
            {
                throw new AssertException(prefix + "byte arrays differ: one is null");
            }

            if (expected.Length != actual.Length)
            {
                throw new AssertException(prefix + "byte lengths differ: expected " + expected.Length + " but was " + actual.Length);
            }

            for (int i = 0; i < expected.Length; i++)
            {
                if (expected[i] != actual[i])
                {
                    throw new AssertException(prefix + "byte arrays differ at index " + i + ": expected " + expected[i] + " but was " + actual[i]);
                }
            }
        }

        public static void Contains(string expectedSubstring, string text, string message = null)
        {
            if (text == null || text.IndexOf(expectedSubstring, StringComparison.Ordinal) < 0)
            {
                throw new AssertException(
                    (message == null ? string.Empty : message + " | ") +
                    "expected to contain <" + expectedSubstring + "> but was <" + Format(text) + ">");
            }
        }

        public static void Matches(string pattern, string text, string message = null)
        {
            if (text == null || !Regex.IsMatch(text, pattern, RegexOptions.CultureInvariant))
            {
                throw new AssertException(
                    (message == null ? string.Empty : message + " | ") +
                    "expected to match <" + pattern + "> but was <" + Format(text) + ">");
            }
        }

        public static T Throws<T>(Action action, string message = null) where T : Exception
        {
            if (action == null)
            {
                throw new ArgumentNullException("action");
            }

            string prefix = message == null ? string.Empty : message + " | ";
            try
            {
                action();
            }
            catch (T ex)
            {
                return ex;
            }
            catch (Exception ex)
            {
                throw new AssertException(prefix + "expected " + typeof(T).Name + " but got " + ex.GetType().Name + ": " + ex.Message);
            }

            throw new AssertException(prefix + "expected " + typeof(T).Name + " but no exception was thrown");
        }

        public static Exception ThrowsAny(Action action, string message = null)
        {
            if (action == null)
            {
                throw new ArgumentNullException("action");
            }

            string prefix = message == null ? string.Empty : message + " | ";
            try
            {
                action();
            }
            catch (Exception ex)
            {
                return ex;
            }

            throw new AssertException(prefix + "expected an exception but none was thrown");
        }

        private static string Format(object value)
        {
            if (value == null)
            {
                return "(null)";
            }

            string text = value is string ? (string)value : Convert.ToString(value, CultureInfo.InvariantCulture);
            if (text.Length > 200)
            {
                text = text.Substring(0, 200) + "...";
            }

            return text;
        }
    }

    internal sealed class TempDirectory : IDisposable
    {
        public string FullPath { get; private set; }

        public TempDirectory(string prefix)
        {
            FullPath = Path.Combine(
                Path.GetTempPath(),
                "ClipboardBridgeCoreTests",
                (prefix ?? "test") + "-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(FullPath);
        }

        public string Combine(string relativePath)
        {
            return Path.Combine(FullPath, relativePath);
        }

        public void Dispose()
        {
            try
            {
                if (Directory.Exists(FullPath))
                {
                    Directory.Delete(FullPath, true);
                }
            }
            catch (Exception)
            {
                // 清理失败不影响测试结果
            }
        }
    }

    internal sealed class ZipSpec
    {
        public string Name;
        public byte[] Content;

        public static ZipSpec Text(string name, string text)
        {
            return new ZipSpec { Name = name, Content = Encoding.UTF8.GetBytes(text ?? string.Empty) };
        }

        public static ZipSpec Empty(string name)
        {
            return new ZipSpec { Name = name, Content = new byte[0] };
        }
    }

    internal static class TestUtil
    {
        public static byte[] RandomBytes(int length, int seed)
        {
            var random = new Random(seed);
            var bytes = new byte[length];
            random.NextBytes(bytes);
            return bytes;
        }

        public static bool IsAscii(string text)
        {
            for (int i = 0; i < text.Length; i++)
            {
                if (text[i] > 0x7F)
                {
                    return false;
                }
            }

            return true;
        }

        public static EnvelopePart ParseOne(string envelope)
        {
            EnvelopePart part;
            string error;
            bool ok = EnvelopeCodec.TryParse(envelope, out part, out error);
            Assert.True(ok, "TryParse failed: " + error);
            Assert.NotNull(part);
            Assert.Null(error);
            return part;
        }

        public static List<EnvelopePart> ParseAll(IList<string> envelopes)
        {
            var parts = new List<EnvelopePart>(envelopes.Count);
            foreach (string envelope in envelopes)
            {
                parts.Add(ParseOne(envelope));
            }

            return parts;
        }

        /// <summary>走完整链路：EncodeParts → TryParse → 顺序 AddPart。</summary>
        public static TransferPackage RoundTripPackage(TransferPackage package, int maxPayloadChars)
        {
            int count;
            return RoundTripPackage(package, maxPayloadChars, out count);
        }

        public static TransferPackage RoundTripPackage(TransferPackage package, int maxPayloadChars, out int partCount)
        {
            List<string> envelopes = EnvelopeCodec.EncodeParts(package, maxPayloadChars);
            partCount = envelopes.Count;
            var assembler = new EnvelopeAssembler();
            AssemblyResult last = null;
            foreach (string envelope in envelopes)
            {
                EnvelopePart part = ParseOne(envelope);
                last = assembler.AddPart(part);
            }

            Assert.NotNull(last, "no assembly result");
            Assert.True(last.Complete, "assembly did not complete");
            Assert.Equal(0, assembler.SessionCount, "assembler should have no session after completion");
            return last.Package;
        }

        /// <summary>替换信封中某个键的值（按第一个 '|' 分隔字段）。</summary>
        public static string ReplaceField(string envelope, string key, string newValue)
        {
            string[] fields = envelope.Split('|');
            for (int i = 1; i < fields.Length; i++)
            {
                int equals = fields[i].IndexOf('=');
                if (equals > 0 && string.Equals(fields[i].Substring(0, equals), key, StringComparison.Ordinal))
                {
                    fields[i] = key + "=" + newValue;
                    return string.Join("|", fields);
                }
            }

            throw new AssertException("field not found in envelope: " + key);
        }

        public static string GetD(string envelope)
        {
            int index = envelope.LastIndexOf("|D=", StringComparison.Ordinal);
            return envelope.Substring(index + 3);
        }

        public static string WithD(string envelope, string data)
        {
            int index = envelope.LastIndexOf("|D=", StringComparison.Ordinal);
            return envelope.Substring(0, index + 3) + data;
        }

        public static string Base64Url(byte[] bytes)
        {
            return Convert.ToBase64String(bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_');
        }

        public static void WriteBytes(string path, byte[] bytes)
        {
            string directory = Path.GetDirectoryName(path);
            if (!string.IsNullOrEmpty(directory))
            {
                Directory.CreateDirectory(directory);
            }

            File.WriteAllBytes(path, bytes);
        }

        public static void WriteText(string path, string text)
        {
            WriteBytes(path, new UTF8Encoding(false).GetBytes(text));
        }

        public static byte[] BuildZip(params ZipSpec[] entries)
        {
            using (var output = new MemoryStream())
            {
                using (var zip = new ZipArchive(output, ZipArchiveMode.Create, true))
                {
                    foreach (ZipSpec spec in entries)
                    {
                        ZipArchiveEntry entry = zip.CreateEntry(spec.Name, CompressionLevel.Optimal);
                        using (Stream stream = entry.Open())
                        {
                            stream.Write(spec.Content, 0, spec.Content.Length);
                        }
                    }
                }

                return output.ToArray();
            }
        }

        public static EnvelopePart ClonePart(EnvelopePart source)
        {
            return new EnvelopePart
            {
                Id = source.Id,
                Index = source.Index,
                Total = source.Total,
                Kind = source.Kind,
                Name = source.Name,
                PayloadHash = source.PayloadHash,
                OriginalSize = source.OriginalSize,
                Data = source.Data,
                Raw = source.Raw
            };
        }
    }
}
