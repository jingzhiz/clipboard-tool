using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text;

namespace ClipboardBridge.Core.Tests
{
    internal static class EnvelopeTests
    {
        public static void TextRoundTrip()
        {
            string text = "你好，剪贴桥！\r\n第二行\tTab\r\nEmoji: 😀🚀\nEnglish & symbols | = @@XCB1|";
            var package = new TransferPackage
            {
                Kind = TransferKind.Text,
                Name = "",
                Payload = Encoding.UTF8.GetBytes(text)
            };

            List<string> envelopes = EnvelopeCodec.EncodeParts(package, 0);
            Assert.Equal(1, envelopes.Count);
            string envelope = envelopes[0];
            Assert.True(envelope.StartsWith(EnvelopeCodec.Prefix, StringComparison.Ordinal), "prefix missing");
            Assert.False(envelope.IndexOf(' ') >= 0, "envelope must not contain spaces");
            Assert.False(envelope.IndexOf('\n') >= 0, "envelope must not contain newlines");
            Assert.False(envelope.IndexOf('\r') >= 0, "envelope must not contain CR");
            Assert.False(envelope.IndexOf('\t') >= 0, "envelope must not contain tabs");
            Assert.True(TestUtil.IsAscii(envelope), "envelope must be pure ASCII");

            EnvelopePart part = TestUtil.ParseOne(envelope);
            Assert.Equal(16, part.Id.Length);
            Assert.True(part.Id == part.Id.ToLowerInvariant(), "ID must be lowercase");
            Assert.Matches("^[0-9a-f]{16}$", part.Id);
            Assert.Equal(1, part.Index);
            Assert.Equal(1, part.Total);
            Assert.Equal(TransferKind.Text, part.Kind);
            Assert.Equal("", part.Name);
            Assert.Matches("^[0-9a-f]{64}$", part.PayloadHash);
            Assert.Equal(package.Payload.LongLength, part.OriginalSize);
            Assert.True(part.Data.Length > 0, "data is empty");
            Assert.Matches("^[A-Za-z0-9_-]+$", part.Data);
            Assert.Equal(envelope, part.Raw);

            var assembler = new EnvelopeAssembler();
            Assert.Equal(0, assembler.SessionCount);
            AssemblyResult result = assembler.AddPart(part);
            Assert.True(result.Complete);
            Assert.False(result.DuplicatePart);
            Assert.Equal(1, result.ReceivedParts);
            Assert.Equal(1, result.TotalParts);
            Assert.Equal(part.Id, result.Id);
            Assert.NotNull(result.Package);
            Assert.Equal(TransferKind.Text, result.Package.Kind);
            Assert.Equal("", result.Package.Name);
            Assert.SequenceEqual(package.Payload, result.Package.Payload);
            Assert.Equal(0, assembler.SessionCount);
        }

        public static void ImageRoundTrip()
        {
            byte[] payload = TestUtil.RandomBytes(5000, 11);
            var package = new TransferPackage
            {
                Kind = TransferKind.Image,
                Name = "截图_20240102_030405.jpg",
                Payload = payload
            };

            TransferPackage result = TestUtil.RoundTripPackage(package, 0);
            Assert.Equal(TransferKind.Image, result.Kind);
            Assert.Equal(package.Name, result.Name);
            Assert.SequenceEqual(payload, result.Payload);
        }

        public static void FilesRoundTrip()
        {
            using (var temp = new TempDirectory("env-files"))
            {
                Directory.CreateDirectory(temp.Combine("pack"));
                TestUtil.WriteText(temp.Combine("pack\\a.txt"), "hello");
                TestUtil.WriteText(temp.Combine("pack\\sub\\b.txt"), "world");

                TransferPackage packed = ArchiveHelper.PackPaths(new List<string> { temp.Combine("pack") });
                Assert.Equal(TransferKind.Files, packed.Kind);
                Assert.Equal("pack", packed.Name);

                TransferPackage result = TestUtil.RoundTripPackage(packed, 0);
                Assert.Equal(TransferKind.Files, result.Kind);
                Assert.Equal("pack", result.Name);
                Assert.SequenceEqual(packed.Payload, result.Payload);
            }
        }

        public static void UnicodeAndEmptyNames()
        {
            string[] names = { "", "报告 2024 📦.zip", "a|b=c&d e", "line\nbreak.txt", "  空格开头和结尾  " };
            for (int i = 0; i < names.Length; i++)
            {
                var package = new TransferPackage
                {
                    Kind = TransferKind.Image,
                    Name = names[i],
                    Payload = TestUtil.RandomBytes(300 + i, 20 + i)
                };

                List<string> envelopes = EnvelopeCodec.EncodeParts(package, 0);
                Assert.Equal(1, envelopes.Count);
                Assert.True(TestUtil.IsAscii(envelopes[0]), "name must be base64url encoded");
                EnvelopePart part = TestUtil.ParseOne(envelopes[0]);
                Assert.Equal(names[i], part.Name, "name roundtrip #" + i);
                Assert.Equal(envelopes[0], part.Raw);

                TransferPackage result = TestUtil.RoundTripPackage(package, 0);
                Assert.Equal(names[i], result.Name, "decoded name #" + i);
                Assert.SequenceEqual(package.Payload, result.Payload);
            }

            var nullName = new TransferPackage { Kind = TransferKind.Text, Name = null, Payload = Encoding.UTF8.GetBytes("x") };
            TransferPackage nullNameResult = TestUtil.RoundTripPackage(nullName, 0);
            Assert.Equal("", nullNameResult.Name);
            Assert.Null(nullName.Name, "EncodeParts must not modify the package");
        }

        public static void EmptyPayload()
        {
            var package = new TransferPackage { Kind = TransferKind.Text, Name = "", Payload = new byte[0] };
            List<string> envelopes = EnvelopeCodec.EncodeParts(package, 0);
            Assert.Equal(1, envelopes.Count);
            EnvelopePart part = TestUtil.ParseOne(envelopes[0]);
            Assert.Equal(0L, part.OriginalSize);

            TransferPackage result = TestUtil.RoundTripPackage(package, 0);
            Assert.Equal(0, result.Payload.Length);
            Assert.Equal(TransferKind.Text, result.Kind);
        }

        public static void EncodePartsDoesNotModifyInput()
        {
            byte[] payload = TestUtil.RandomBytes(2000, 33);
            var package = new TransferPackage { Kind = TransferKind.Files, Name = "原始名称", Payload = payload };

            List<string> first = EnvelopeCodec.EncodeParts(package, 0);
            List<string> second = EnvelopeCodec.EncodeParts(package, 0);
            Assert.True(ReferenceEquals(payload, package.Payload), "payload reference changed");
            Assert.Equal("原始名称", package.Name);
            Assert.Equal(TransferKind.Files, package.Kind);
            Assert.SequenceEqual(TestUtil.RandomBytes(2000, 33), payload);
            Assert.Equal(1, first.Count);
            Assert.Equal(1, second.Count);
        }

        public static void SingleBlockWhenMaxPayloadCharsNonPositive()
        {
            byte[] payload = TestUtil.RandomBytes(100000, 44);
            var package = new TransferPackage { Kind = TransferKind.Image, Name = "big.png", Payload = payload };

            int[] limits = { 0, -1, -100, int.MaxValue };
            foreach (int limit in limits)
            {
                int count;
                TransferPackage result = TestUtil.RoundTripPackage(package, limit, out count);
                Assert.Equal(1, count, "limit " + limit);
                Assert.SequenceEqual(payload, result.Payload);

                EnvelopePart part = TestUtil.ParseOne(EnvelopeCodec.EncodeParts(package, limit)[0]);
                Assert.Equal(1, part.Total, "limit " + limit);
                Assert.Equal(1, part.Index, "limit " + limit);
            }
        }

        public static void MultiBlockRoundTripAndChunkSizes()
        {
            byte[] payload = TestUtil.RandomBytes(300000, 55);
            var package = new TransferPackage { Kind = TransferKind.Image, Name = "分块 测试.png", Payload = payload };

            List<string> envelopes = EnvelopeCodec.EncodeParts(package, 4000);
            Assert.True(envelopes.Count > 1, "expected multiple chunks");
            Assert.True(envelopes.Count <= EnvelopeCodec.MaxParts, "too many chunks: " + envelopes.Count);

            List<EnvelopePart> parts = TestUtil.ParseAll(envelopes);
            string expectedSingleD = TestUtil.GetD(EnvelopeCodec.EncodeParts(package, 0)[0]);
            var concatenated = new StringBuilder();
            for (int i = 0; i < parts.Count; i++)
            {
                EnvelopePart part = parts[i];
                Assert.Equal(parts[0].Id, part.Id);
                Assert.Equal(i + 1, part.Index);
                Assert.Equal(parts.Count, part.Total);
                Assert.Equal(TransferKind.Image, part.Kind);
                Assert.Equal(package.Name, part.Name);
                Assert.Equal(payload.LongLength, part.OriginalSize);
                Assert.Equal(parts[0].PayloadHash, part.PayloadHash);
                Assert.True(part.Data.Length > 0 && part.Data.Length <= 4000, "chunk D length out of range: " + part.Data.Length);
                Assert.Matches("^[A-Za-z0-9_-]+$", part.Data);
                Assert.Equal(envelopes[i], part.Raw);
                concatenated.Append(part.Data);
            }

            Assert.Equal(expectedSingleD, concatenated.ToString(), "chunk D concatenation must equal the single-block D");

            var assembler = new EnvelopeAssembler();
            AssemblyResult last = null;
            foreach (EnvelopePart part in parts)
            {
                last = assembler.AddPart(part);
                if (last.Complete)
                {
                    Assert.Equal(parts.Count, last.ReceivedParts);
                }
            }

            Assert.True(last.Complete);
            Assert.Equal(TransferKind.Image, last.Package.Kind);
            Assert.Equal(package.Name, last.Package.Name);
            Assert.SequenceEqual(payload, last.Package.Payload);
            Assert.Equal(0, assembler.SessionCount);
        }

        public static void MultiBlockTooManyPartsThrows()
        {
            byte[] payload = TestUtil.RandomBytes(1500000, 66);
            var package = new TransferPackage { Kind = TransferKind.Image, Name = "huge.png", Payload = payload };
            EnvelopeFormatException ex = Assert.Throws<EnvelopeFormatException>(() => EnvelopeCodec.EncodeParts(package, 2000));
            Assert.Contains("上限", ex.Message);
            Assert.Equal(1, EnvelopeCodec.EncodeParts(package, 0).Count, "single block should still work");
        }

        public static void ThresholdOverloadChunksOnlyAboveThreshold()
        {
            byte[] payload = TestUtil.RandomBytes(100000, 77);
            var package = new TransferPackage { Kind = TransferKind.Image, Name = "阈值.png", Payload = payload };
            string single = EnvelopeCodec.EncodeParts(package, 0)[0];
            int singleLength = single.Length;
            Assert.True(singleLength > 1000, "single envelope should be big enough to split");

            // 阈值刚好等于整份信封长度 → 不超过，单块写入，且与不带阈值的单块一致
            List<string> atThreshold = EnvelopeCodec.EncodeParts(package, singleLength, 4000);
            Assert.Equal(1, atThreshold.Count);
            Assert.Equal(TestUtil.GetD(single), TestUtil.GetD(atThreshold[0]), "ID differs per encode; D must be identical");

            // 阈值比整份信封小 1 → 超过，按每块 ≤ 4000 分块
            List<string> above = EnvelopeCodec.EncodeParts(package, singleLength - 1, 4000);
            Assert.True(above.Count > 1, "expected chunking once the envelope exceeds the threshold");
            EnvelopePart first = TestUtil.ParseOne(above[0]);
            Assert.Equal(above.Count, first.Total);
            Assert.True(first.Data.Length <= 4000, "chunk D length out of range: " + first.Data.Length);
            var joined = new StringBuilder();
            foreach (string envelope in above)
            {
                joined.Append(TestUtil.GetD(envelope));
            }
            Assert.Equal(TestUtil.GetD(single), joined.ToString(), "chunk D concatenation must equal the single-block D");

            // 阈值 ≤ 0 或每块 ≤ 0 时退化为原语义（阈值无效 → 只要给了每块大小就分块）
            Assert.Equal(1, EnvelopeCodec.EncodeParts(package, 0, 0).Count);
            Assert.Equal(1, EnvelopeCodec.EncodeParts(package, singleLength, 0).Count);
            Assert.True(EnvelopeCodec.EncodeParts(package, 0, 4000).Count > 1);
            Assert.True(EnvelopeCodec.EncodeParts(package, -5, 4000).Count > 1);
        }

        public static void ChunkBoundariesAtArbitraryPositions()
        {
            byte[] payload = TestUtil.RandomBytes(5000, 104);
            var package = new TransferPackage { Kind = TransferKind.Image, Name = "misaligned.png", Payload = payload };

            foreach (int limit in new[] { 3333, 777, 100 })
            {
                List<string> envelopes = EnvelopeCodec.EncodeParts(package, limit);
                Assert.True(envelopes.Count > 1 && envelopes.Count <= EnvelopeCodec.MaxParts, "unexpected chunk count for limit " + limit + ": " + envelopes.Count);
                foreach (EnvelopePart part in TestUtil.ParseAll(envelopes))
                {
                    Assert.True(part.Data.Length > 0 && part.Data.Length <= limit, "D length exceeds limit " + limit + ": " + part.Data.Length);
                }

                TransferPackage result = TestUtil.RoundTripPackage(package, limit);
                Assert.SequenceEqual(payload, result.Payload, "roundtrip failed for limit " + limit);
            }

            // 每块只有 1 个字符：块边界会落在 base64url 的任意位置
            byte[] tiny = TestUtil.RandomBytes(8, 105);
            var tinyPackage = new TransferPackage { Kind = TransferKind.Text, Name = "", Payload = tiny };
            List<string> singleCharParts = EnvelopeCodec.EncodeParts(tinyPackage, 1);
            Assert.True(singleCharParts.Count > 1 && singleCharParts.Count <= EnvelopeCodec.MaxParts, "unexpected count: " + singleCharParts.Count);
            foreach (EnvelopePart part in TestUtil.ParseAll(singleCharParts))
            {
                Assert.Equal(1, part.Data.Length);
            }

            Assert.SequenceEqual(tiny, TestUtil.RoundTripPackage(tinyPackage, 1).Payload);
        }

        public static void EncodePartsRejectsInvalidArguments()
        {
            Assert.Throws<EnvelopeFormatException>(() => EnvelopeCodec.EncodeParts(null, 0));
            Assert.Throws<EnvelopeFormatException>(() => EnvelopeCodec.EncodeParts(new TransferPackage { Kind = TransferKind.Text, Payload = null }, 0));
            Assert.Throws<EnvelopeFormatException>(() => EnvelopeCodec.EncodeParts(
                new TransferPackage { Kind = (TransferKind)99, Name = "", Payload = new byte[] { 1 } }, 0));
        }

        public static void ParseMaxPartsBoundaries()
        {
            string id = "0123456789abcdef";
            string sm = new string('a', 64);
            string data = "AAAA";

            Func<int, int, string> build = (p, n) =>
                EnvelopeCodec.Prefix + "ID=" + id + "|P=" + p.ToString(CultureInfo.InvariantCulture) +
                "|N=" + n.ToString(CultureInfo.InvariantCulture) + "|T=T|NM=|SM=" + sm + "|SZ=0|Z=G|D=" + data;

            EnvelopePart part;
            string error;

            Assert.True(EnvelopeCodec.TryParse(build(128, 128), out part, out error), "P=128 N=128 should parse: " + error);
            Assert.Equal(128, part.Index);
            Assert.Equal(128, part.Total);

            string[] rejected =
            {
                build(1, 129),
                build(1, 0),
                build(0, 1),
                build(2, 1),
                build(129, 128),
                build(128, 127)
            };
            foreach (string candidate in rejected)
            {
                Assert.False(EnvelopeCodec.TryParse(candidate, out part, out error), "should reject: " + candidate);
                Assert.Null(part);
                Assert.True(!string.IsNullOrEmpty(error));
            }
        }

        public static void ParseToleratesWhitespace()
        {
            byte[] payload = TestUtil.RandomBytes(5000, 77);
            var package = new TransferPackage { Kind = TransferKind.Text, Name = "名称", Payload = payload };
            string envelope = EnvelopeCodec.EncodeParts(package, 0)[0];
            EnvelopePart original = TestUtil.ParseOne(envelope);

            var decorated = new StringBuilder();
            decorated.Append(" \r\n\t");
            decorated.Append(EnvelopeCodec.Prefix);
            for (int i = EnvelopeCodec.Prefix.Length; i < envelope.Length; i++)
            {
                decorated.Append(envelope[i]);
                if (i % 23 == 0)
                {
                    decorated.Append("\r\n");
                }
                else if (i % 17 == 0)
                {
                    decorated.Append(' ');
                }
                else if (i % 31 == 0)
                {
                    decorated.Append('\t');
                }
            }

            decorated.Append("\n\t ");
            string wrapped = decorated.ToString();

            EnvelopePart part;
            string error;
            Assert.True(EnvelopeCodec.TryParse(wrapped, out part, out error), "whitespace-decorated envelope should parse: " + error);
            Assert.Equal(original.Id, part.Id);
            Assert.Equal(original.Index, part.Index);
            Assert.Equal(original.Total, part.Total);
            Assert.Equal(original.Kind, part.Kind);
            Assert.Equal(original.Name, part.Name);
            Assert.Equal(original.PayloadHash, part.PayloadHash);
            Assert.Equal(original.OriginalSize, part.OriginalSize);
            Assert.Equal(original.Data, part.Data);
            Assert.Equal(wrapped, part.Raw);
        }

        public static void ParseRejectsGarbage()
        {
            byte[] payload = TestUtil.RandomBytes(3000, 88);
            var package = new TransferPackage { Kind = TransferKind.Image, Name = "n.png", Payload = payload };
            string envelope = EnvelopeCodec.EncodeParts(package, 0)[0];
            EnvelopePart parsed = TestUtil.ParseOne(envelope);
            string originalId = parsed.Id;

            int lastField = envelope.LastIndexOf("|D=", StringComparison.Ordinal);
            var cases = new List<KeyValuePair<string, string>>
            {
                Case("null", null),
                Case("empty", ""),
                Case("whitespace only", "   \r\n\t"),
                Case("plain text", "hello world"),
                Case("trailing garbage", envelope + "}"),
                Case("leading garbage", "x" + envelope),
                Case("trailing field", envelope + "|X=1"),
                Case("trailing pipe", envelope + "|"),
                Case("unknown prefix", envelope.Replace("@@XCB1|", "@@XCB2|")),
                Case("prefix no separator", envelope.Substring(0, envelope.IndexOf('|')) + envelope.Substring(envelope.IndexOf('|') + 1)),
                Case("ID uppercase", TestUtil.ReplaceField(envelope, "ID", "0123456789ABCDEF")),
                Case("ID short", TestUtil.ReplaceField(envelope, "ID", "0123456789abcde")),
                Case("ID non-hex", TestUtil.ReplaceField(envelope, "ID", "0123456789abcdeg")),
                Case("SM uppercase", TestUtil.ReplaceField(envelope, "SM", new string('A', 64))),
                Case("SM short", TestUtil.ReplaceField(envelope, "SM", new string('a', 63))),
                Case("kind unknown", TestUtil.ReplaceField(envelope, "T", "X")),
                Case("kind double", TestUtil.ReplaceField(envelope, "T", "TT")),
                Case("compression unknown", TestUtil.ReplaceField(envelope, "Z", "X")),
                Case("compression empty", TestUtil.ReplaceField(envelope, "Z", "")),
                Case("index zero", TestUtil.ReplaceField(envelope, "P", "0")),
                Case("index above total", TestUtil.ReplaceField(envelope, "P", "2")),
                Case("total zero", TestUtil.ReplaceField(envelope, "N", "0")),
                Case("total too large", TestUtil.ReplaceField(envelope, "N", "129")),
                Case("size negative", TestUtil.ReplaceField(envelope, "SZ", "-1")),
                Case("size not numeric", TestUtil.ReplaceField(envelope, "SZ", "12x")),
                Case("size above max", TestUtil.ReplaceField(envelope, "SZ", "134217729")),
                Case("size leading zero", TestUtil.ReplaceField(envelope, "SZ", "0" + parsed.OriginalSize.ToString(CultureInfo.InvariantCulture))),
                Case("index leading zero", TestUtil.ReplaceField(envelope, "P", "01")),
                Case("data with equals", envelope + "="),
                Case("data with plus", envelope + "+"),
                Case("data with slash", envelope + "/"),
                Case("data with bang", envelope + "!"),
                Case("data empty", TestUtil.WithD(envelope, "")),
                Case("missing total field", envelope.Replace("|N=1|", "|")),
                Case("missing data field", envelope.Substring(0, lastField)),
                Case("reordered P and N", envelope.Replace("|P=1|N=1|", "|N=1|P=1|")),
                Case("extra equals in P", TestUtil.ReplaceField(envelope, "P", "1=1")),
                Case("bad base64 name", TestUtil.ReplaceField(envelope, "NM", "!!!!")),
                Case("bad base64 name length", TestUtil.ReplaceField(envelope, "NM", "A")),
                Case("N overflow", TestUtil.ReplaceField(envelope, "N", "999999999999999999999999")),
                Case("duplicated field", envelope.Replace("|T=I|", "|T=I|T=I|")),
            };

            Assert.Equal(16, originalId.Length);

            foreach (KeyValuePair<string, string> item in cases)
            {
                EnvelopePart part;
                string error;
                bool ok;
                try
                {
                    ok = EnvelopeCodec.TryParse(item.Value, out part, out error);
                }
                catch (Exception ex)
                {
                    throw new AssertException("TryParse threw for case '" + item.Key + "': " + ex.GetType().Name + ": " + ex.Message);
                }

                Assert.False(ok, "should reject case: " + item.Key);
                Assert.Null(part, "part should be null for case: " + item.Key);
                Assert.True(!string.IsNullOrEmpty(error), "error should be non-empty for case: " + item.Key);
            }
        }

        public static void LooksLikeEnvelopeChecks()
        {
            var package = new TransferPackage { Kind = TransferKind.Text, Name = "", Payload = Encoding.UTF8.GetBytes("abc") };
            string envelope = EnvelopeCodec.EncodeParts(package, 0)[0];

            Assert.False(EnvelopeCodec.LooksLikeEnvelope(null));
            Assert.False(EnvelopeCodec.LooksLikeEnvelope(""));
            Assert.False(EnvelopeCodec.LooksLikeEnvelope("   "));
            Assert.False(EnvelopeCodec.LooksLikeEnvelope("plain text"));
            Assert.False(EnvelopeCodec.LooksLikeEnvelope("x" + envelope));
            Assert.False(EnvelopeCodec.LooksLikeEnvelope(envelope.Replace("@@XCB1|", "@@XCB2|")));
            Assert.True(EnvelopeCodec.LooksLikeEnvelope(envelope));
            Assert.True(EnvelopeCodec.LooksLikeEnvelope(" \r\n\t" + envelope + " \n"));
            Assert.True(EnvelopeCodec.LooksLikeEnvelope(envelope.Insert(10, "\r\n ")));
            Assert.True(EnvelopeCodec.LooksLikeEnvelope(envelope + "trailing"));
            Assert.True(EnvelopeCodec.LooksLikeEnvelope("@@XCB1|"));
        }

        private static KeyValuePair<string, string> Case(string name, string value)
        {
            return new KeyValuePair<string, string>(name, value);
        }
    }
}
