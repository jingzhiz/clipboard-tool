using System;
using System.Collections.Generic;
using System.Text;

namespace ClipboardBridge.Core.Tests
{
    internal static class AssemblerTests
    {
        public static void SinglePartCompletesImmediately()
        {
            var package = new TransferPackage { Kind = TransferKind.Text, Name = "", Payload = Encoding.UTF8.GetBytes("single") };
            EnvelopePart part = TestUtil.ParseOne(EnvelopeCodec.EncodeParts(package, 0)[0]);
            var assembler = new EnvelopeAssembler();
            Assert.Equal(0, assembler.SessionCount);
            AssemblyResult result = assembler.AddPart(part);
            Assert.True(result.Complete);
            Assert.False(result.DuplicatePart);
            Assert.Equal(1, result.ReceivedParts);
            Assert.Equal(1, result.TotalParts);
            Assert.Equal(part.Id, result.Id);
            Assert.NotNull(result.Package);
            Assert.SequenceEqual(package.Payload, result.Package.Payload);
            Assert.Equal(0, assembler.SessionCount);
        }

        public static void OutOfOrderCompletion()
        {
            byte[] payload = TestUtil.RandomBytes(200000, 7);
            var package = new TransferPackage { Kind = TransferKind.Image, Name = "多块 测试.png", Payload = payload };
            List<EnvelopePart> parts = TestUtil.ParseAll(EnvelopeCodec.EncodeParts(package, 3000));
            Assert.True(parts.Count > 1, "need multiple parts");

            var order = new List<int>();
            for (int i = 0; i < parts.Count; i++)
            {
                order.Add(i);
            }

            var random = new Random(42);
            for (int i = order.Count - 1; i > 0; i--)
            {
                int j = random.Next(i + 1);
                int temp = order[i];
                order[i] = order[j];
                order[j] = temp;
            }

            var assembler = new EnvelopeAssembler();
            int received = 0;
            for (int k = 0; k < order.Count; k++)
            {
                AssemblyResult result = assembler.AddPart(parts[order[k]]);
                received++;
                Assert.Equal(parts[0].Id, result.Id);
                Assert.Equal(received, result.ReceivedParts);
                Assert.Equal(parts.Count, result.TotalParts);
                Assert.False(result.DuplicatePart, "no duplicate expected");
                if (received < parts.Count)
                {
                    Assert.False(result.Complete, "should not complete early");
                    Assert.Null(result.Package, "package must be null until complete");
                    Assert.Equal(1, assembler.SessionCount);
                }
                else
                {
                    Assert.True(result.Complete);
                    Assert.NotNull(result.Package);
                    Assert.Equal(0, assembler.SessionCount);
                    Assert.Equal(TransferKind.Image, result.Package.Kind);
                    Assert.Equal(package.Name, result.Package.Name);
                    Assert.SequenceEqual(payload, result.Package.Payload);
                }
            }
        }

        public static void DuplicatePartsAreReported()
        {
            byte[] payload = TestUtil.RandomBytes(90000, 8);
            var package = new TransferPackage { Kind = TransferKind.Files, Name = "dup.zip", Payload = payload };
            List<EnvelopePart> parts = TestUtil.ParseAll(EnvelopeCodec.EncodeParts(package, 2000));
            Assert.True(parts.Count > 2);

            var assembler = new EnvelopeAssembler();
            AssemblyResult first = assembler.AddPart(parts[0]);
            Assert.False(first.Complete);
            Assert.Equal(1, first.ReceivedParts);

            AssemblyResult second = assembler.AddPart(parts[1]);
            Assert.False(second.DuplicatePart);
            Assert.Equal(2, second.ReceivedParts);

            AssemblyResult duplicate = assembler.AddPart(parts[1]);
            Assert.True(duplicate.DuplicatePart, "duplicate part must be flagged");
            Assert.False(duplicate.Complete);
            Assert.Equal(2, duplicate.ReceivedParts);
            Assert.Equal(parts.Count, duplicate.TotalParts);
            Assert.Null(duplicate.Package);
            Assert.Equal(1, assembler.SessionCount);

            AssemblyResult last = null;
            for (int i = 2; i < parts.Count; i++)
            {
                last = assembler.AddPart(parts[i]);
            }

            Assert.NotNull(last);
            Assert.True(last.Complete);
            Assert.False(last.DuplicatePart);
            Assert.Equal(parts.Count, last.ReceivedParts);
            Assert.SequenceEqual(payload, last.Package.Payload);
            Assert.Equal(0, assembler.SessionCount);
        }

        public static void ConflictingDuplicateAtSameIndexThrowsAndDropsSession()
        {
            byte[] payload = TestUtil.RandomBytes(60000, 9);
            var package = new TransferPackage { Kind = TransferKind.Image, Name = "conflict.png", Payload = payload };
            List<EnvelopePart> parts = TestUtil.ParseAll(EnvelopeCodec.EncodeParts(package, 2000));
            Assert.True(parts.Count > 1);

            var assembler = new EnvelopeAssembler();
            AssemblyResult first = assembler.AddPart(parts[0]);
            Assert.Equal(1, first.ReceivedParts);
            Assert.Equal(1, assembler.SessionCount);

            EnvelopePart conflicting = TestUtil.ClonePart(parts[0]);
            char[] data = conflicting.Data.ToCharArray();
            data[data.Length / 2] = data[data.Length / 2] == 'A' ? 'B' : 'A';
            conflicting.Data = new string(data);

            Assert.Throws<EnvelopeFormatException>(() => assembler.AddPart(conflicting));
            Assert.Equal(0, assembler.SessionCount, "corrupted session must be removed");

            AssemblyResult restart = assembler.AddPart(parts[0]);
            Assert.False(restart.Complete);
            Assert.Equal(1, restart.ReceivedParts);
            Assert.Equal(1, assembler.SessionCount);
        }

        public static void MetadataMismatchThrowsAndDropsSession()
        {
            byte[] payload = TestUtil.RandomBytes(60000, 10);
            var package = new TransferPackage { Kind = TransferKind.Image, Name = "meta.png", Payload = payload };
            List<EnvelopePart> parts = TestUtil.ParseAll(EnvelopeCodec.EncodeParts(package, 2000));
            Assert.True(parts.Count >= 2);

            var mutations = new List<KeyValuePair<string, Action<EnvelopePart>>>
            {
                Pair("total", p => p.Total = p.Total - 1),
                Pair("kind", p => p.Kind = TransferKind.Text),
                Pair("name", p => p.Name = p.Name + "x"),
                Pair("hash", p => p.PayloadHash = FlipFirstHex(p.PayloadHash)),
                Pair("original size", p => p.OriginalSize = p.OriginalSize + 1)
            };

            foreach (KeyValuePair<string, Action<EnvelopePart>> mutation in mutations)
            {
                var assembler = new EnvelopeAssembler();
                AssemblyResult first = assembler.AddPart(parts[0]);
                Assert.Equal(1, first.ReceivedParts, "setup " + mutation.Key);
                Assert.Equal(1, assembler.SessionCount, "setup " + mutation.Key);

                EnvelopePart bad = TestUtil.ClonePart(parts[0]);
                mutation.Value(bad);
                Assert.Throws<EnvelopeFormatException>(() => assembler.AddPart(bad), "metadata mismatch: " + mutation.Key);
                Assert.Equal(0, assembler.SessionCount, "session must be removed after mismatch: " + mutation.Key);
            }
        }

        public static void MissingPartsAndInterleavedSessions()
        {
            byte[] payloadA = TestUtil.RandomBytes(60000, 21);
            byte[] payloadB = TestUtil.RandomBytes(50000, 22);
            var packageA = new TransferPackage { Kind = TransferKind.Image, Name = "A.png", Payload = payloadA };
            var packageB = new TransferPackage { Kind = TransferKind.Text, Name = "B", Payload = payloadB };
            List<EnvelopePart> partsA = TestUtil.ParseAll(EnvelopeCodec.EncodeParts(packageA, 2500));
            List<EnvelopePart> partsB = TestUtil.ParseAll(EnvelopeCodec.EncodeParts(packageB, 2500));
            Assert.True(partsA.Count > 2 && partsB.Count > 2);
            Assert.NotEqual(partsA[0].Id, partsB[0].Id);

            var assembler = new EnvelopeAssembler();
            for (int i = 0; i < partsA.Count - 1; i++)
            {
                AssemblyResult r = assembler.AddPart(partsA[i]);
                Assert.False(r.Complete, "A must stay incomplete");
                Assert.Null(r.Package);
            }

            Assert.Equal(1, assembler.SessionCount, "only A session expected");
            AssemblyResult aPartial = assembler.AddPart(partsA[0]);
            Assert.True(aPartial.DuplicatePart);
            Assert.False(aPartial.Complete);

            AssemblyResult lastB = null;
            for (int i = partsB.Count - 1; i >= 0; i--)
            {
                AssemblyResult r = assembler.AddPart(partsB[i]);
                Assert.Equal(partsB[0].Id, r.Id);
                if (r.Complete)
                {
                    lastB = r;
                    Assert.Equal(partsB.Count, r.ReceivedParts, "B should complete with all its parts");
                    Assert.Equal(1, assembler.SessionCount, "A session must remain after B completes");
                }
                else
                {
                    Assert.Equal(2, assembler.SessionCount, "two sessions expected while both pending");
                }
            }

            Assert.NotNull(lastB);
            Assert.True(lastB.Complete);
            Assert.Equal(TransferKind.Text, lastB.Package.Kind);
            Assert.Equal("B", lastB.Package.Name);
            Assert.SequenceEqual(payloadB, lastB.Package.Payload);

            AssemblyResult aFinal = assembler.AddPart(partsA[partsA.Count - 1]);
            Assert.True(aFinal.Complete);
            Assert.Equal(partsA.Count, aFinal.ReceivedParts);
            Assert.Equal(packageA.Name, aFinal.Package.Name);
            Assert.SequenceEqual(payloadA, aFinal.Package.Payload);
            Assert.Equal(0, assembler.SessionCount);
        }

        public static void ResetClearsSessions()
        {
            byte[] payload = TestUtil.RandomBytes(60000, 23);
            List<EnvelopePart> parts = TestUtil.ParseAll(
                EnvelopeCodec.EncodeParts(new TransferPackage { Kind = TransferKind.Image, Name = "r.png", Payload = payload }, 2000));
            Assert.True(parts.Count > 1);

            var assembler = new EnvelopeAssembler();
            AssemblyResult first = assembler.AddPart(parts[0]);
            Assert.False(first.Complete);
            Assert.Equal(1, assembler.SessionCount);
            assembler.Reset();
            Assert.Equal(0, assembler.SessionCount);

            AssemblyResult again = assembler.AddPart(parts[0]);
            Assert.False(again.Complete);
            Assert.Equal(1, again.ReceivedParts, "session should have been reset");
            Assert.Equal(1, assembler.SessionCount);
        }

        public static void ProgressReportsMissingParts()
        {
            byte[] payload = TestUtil.RandomBytes(40000, 24);
            var package = new TransferPackage { Kind = TransferKind.Image, Name = "p.png", Payload = payload };
            List<EnvelopePart> parts = TestUtil.ParseAll(EnvelopeCodec.EncodeParts(package, 3000));
            Assert.True(parts.Count >= 5, "need several parts to exercise missing-part reporting");

            var assembler = new EnvelopeAssembler();
            AssemblyProgress progress;
            Assert.False(assembler.TryGetProgress("nope", out progress), "unknown id must not report progress");
            Assert.Equal(0, assembler.GetInProgressSessions().Count);

            assembler.AddPart(parts[0]);
            DateTime firstSeen = DateTime.UtcNow;
            Assert.True(assembler.TryGetProgress(parts[0].Id, out progress));
            Assert.Equal(parts[0].Id, progress.Id);
            Assert.Equal("p.png", progress.Name);
            Assert.Equal(1, progress.ReceivedParts);
            Assert.Equal(parts.Count, progress.TotalParts);
            Assert.Equal(parts.Count - 1, progress.MissingParts.Length, "all but the first part are missing");
            Assert.Equal(2, progress.MissingParts[0], "missing parts are 1-based");
            Assert.Equal(parts.Count, progress.MissingParts[parts.Count - 2]);
            Assert.Equal("2,3,4,5", progress.MissingText.Substring(0, 7), "missing text is a comma list in ascending order");
            Assert.True((DateTime.UtcNow - progress.LastUpdateUtc).TotalSeconds < 5, "LastUpdateUtc should be fresh");

            // 乱序收块：缺失列表随之更新，LastUpdateUtc 前进
            System.Threading.Thread.Sleep(15);
            assembler.AddPart(parts[3]);
            Assert.True(assembler.TryGetProgress(parts[0].Id, out progress));
            Assert.Equal(2, progress.ReceivedParts);
            // 第 4 块（索引 3）已收：缺失列表从 5 开始
            Assert.Equal("2,3," + MissingTail(parts.Count, 5), progress.MissingText);
            Assert.True(progress.LastUpdateUtc >= firstSeen, "LastUpdateUtc must advance on accepted parts");

            IList<AssemblyProgress> inProgress = assembler.GetInProgressSessions();
            Assert.Equal(1, inProgress.Count);
            Assert.Equal(parts[0].Id, inProgress[0].Id);
            Assert.Equal(2, inProgress[0].ReceivedParts);

            // 重复块不改变进度
            AssemblyResult dup = assembler.AddPart(parts[3]);
            Assert.True(dup.DuplicatePart);
            Assert.True(assembler.TryGetProgress(parts[0].Id, out progress));
            Assert.Equal(2, progress.ReceivedParts);

            // 收齐后不再处于进行中
            for (int i = 0; i < parts.Count; i++)
            {
                if (i == 0 || i == 3)
                {
                    continue;
                }

                assembler.AddPart(parts[i]);
            }

            Assert.Equal(0, assembler.GetInProgressSessions().Count);
            Assert.False(assembler.TryGetProgress(parts[0].Id, out progress), "completed session must not report progress");
        }

        private static string MissingTail(int total, int firstMissing)
        {
            var sb = new System.Text.StringBuilder();
            for (int i = firstMissing; i <= total; i++)
            {
                if (sb.Length > 0)
                {
                    sb.Append(',');
                }

                sb.Append(i);
            }

            return sb.ToString();
        }

        public static void CorruptedOrTruncatedPayloadIsRejected()
        {
            byte[] payload = TestUtil.RandomBytes(6000, 101);
            var package = new TransferPackage { Kind = TransferKind.Image, Name = "c.png", Payload = payload };
            string envelope = EnvelopeCodec.EncodeParts(package, 0)[0];
            EnvelopePart parsed = TestUtil.ParseOne(envelope);
            string data = parsed.Data;

            // 1. 篡改 D 的中间字符
            int mid = data.Length / 2;
            char original = data[mid];
            char replacement = original == 'A' ? 'B' : 'A';
            string tamperedD = TestUtil.WithD(envelope, data.Substring(0, mid) + replacement + data.Substring(mid + 1));
            AssertAssemblyFailsAfterParse(tamperedD, "tampered D");

            // 2. 截断 D
            string truncatedD = TestUtil.WithD(envelope, data.Substring(0, data.Length / 2));
            AssertAssemblyFailsAfterParse(truncatedD, "truncated D");

            // 3. D 总长度 mod 4 == 1（base64url 非法长度）
            int needed = (1 - (data.Length % 4) + 4) % 4;
            if (needed == 0)
            {
                needed = 4;
            }

            string badLengthD = TestUtil.WithD(envelope, data + new string('A', needed));
            Assert.Equal(1, (badLengthD.Length - badLengthD.LastIndexOf("|D=", StringComparison.Ordinal) - 3) % 4);
            AssertAssemblyFailsAfterParse(badLengthD, "D length mod 4 == 1");

            // 4. 篡改 SM（格式仍合法）
            string tamperedSm = TestUtil.ReplaceField(envelope, "SM", FlipFirstHex(parsed.PayloadHash));
            AssertAssemblyFailsAfterParse(tamperedSm, "tampered SM");

            // 5. 篡改 SZ（+1 与 -1 均合法范围）
            string largerSm = TestUtil.ReplaceField(envelope, "SZ", (parsed.OriginalSize + 1).ToString());
            AssertAssemblyFailsAfterParse(largerSm, "SZ larger than actual");
            string smallerSm = TestUtil.ReplaceField(envelope, "SZ", (parsed.OriginalSize - 1).ToString());
            AssertAssemblyFailsAfterParse(smallerSm, "SZ smaller than actual");

            // 6. D 不是 gzip 数据
            string notGzip = TestUtil.WithD(envelope, TestUtil.Base64Url(Encoding.UTF8.GetBytes("this is not gzip data")));
            AssertAssemblyFailsAfterParse(notGzip, "D is not gzip");

        }

        public static void DeclaredSizeGuardBlocksDecompressionBomb()
        {
            byte[] zeros = new byte[2 * 1024 * 1024];
            var package = new TransferPackage { Kind = TransferKind.Text, Name = "", Payload = zeros };
            List<string> envelopes = EnvelopeCodec.EncodeParts(package, 0);
            Assert.Equal(1, envelopes.Count);

            string bomb = TestUtil.ReplaceField(envelopes[0], "SZ", "1000");
            EnvelopePart part = TestUtil.ParseOne(bomb);
            var assembler = new EnvelopeAssembler();
            EnvelopeFormatException ex = Assert.Throws<EnvelopeFormatException>(() => assembler.AddPart(part));
            Assert.Contains("超过声明大小", ex.Message);
            Assert.Equal(0, assembler.SessionCount);
        }

        public static void ManualInvalidPartsThrowAndDoNotCorruptState()
        {
            byte[] payload = TestUtil.RandomBytes(1000, 102);
            var package = new TransferPackage { Kind = TransferKind.Text, Name = "", Payload = payload };
            EnvelopePart valid = TestUtil.ParseOne(EnvelopeCodec.EncodeParts(package, 0)[0]);

            var mutations = new List<KeyValuePair<string, Action<EnvelopePart>>>
            {
                Pair("id null", p => p.Id = null),
                Pair("id short", p => p.Id = "xyz"),
                Pair("id uppercase", p => p.Id = "0123456789ABCDEF"),
                Pair("index zero", p => p.Index = 0),
                Pair("index above total", p => p.Index = 2),
                Pair("total zero", p => p.Total = 0),
                Pair("total too large", p => p.Total = EnvelopeCodec.MaxParts + 1),
                Pair("kind invalid", p => p.Kind = (TransferKind)42),
                Pair("size negative", p => p.OriginalSize = -1),
                Pair("size too large", p => p.OriginalSize = EnvelopeCodec.MaxPayloadBytes + 1),
                Pair("hash null", p => p.PayloadHash = null),
                Pair("hash invalid", p => p.PayloadHash = new string('A', 64)),
                Pair("data null", p => p.Data = null),
                Pair("data empty", p => p.Data = ""),
                Pair("data invalid", p => p.Data = "AQ=A")
            };

            foreach (KeyValuePair<string, Action<EnvelopePart>> mutation in mutations)
            {
                EnvelopePart bad = TestUtil.ClonePart(valid);
                mutation.Value(bad);
                var assembler = new EnvelopeAssembler();
                Assert.Throws<EnvelopeFormatException>(() => assembler.AddPart(bad), "invalid part: " + mutation.Key);
                Assert.Equal(0, assembler.SessionCount, "no session should be created for: " + mutation.Key);
            }

            var nullAssembler = new EnvelopeAssembler();
            Assert.Throws<EnvelopeFormatException>(() => nullAssembler.AddPart(null));

            var goodAssembler = new EnvelopeAssembler();
            AssemblyResult good = goodAssembler.AddPart(valid);
            Assert.True(good.Complete);
            Assert.SequenceEqual(payload, good.Package.Payload);
        }

        public static void InvalidPartWithExistingIdDropsSessionOnlyForThatId()
        {
            byte[] payload = TestUtil.RandomBytes(60000, 103);
            List<EnvelopePart> parts = TestUtil.ParseAll(
                EnvelopeCodec.EncodeParts(new TransferPackage { Kind = TransferKind.Image, Name = "x.png", Payload = payload }, 2000));
            Assert.True(parts.Count > 1);

            var assembler = new EnvelopeAssembler();
            AssemblyResult started = assembler.AddPart(parts[0]);
            Assert.False(started.Complete);
            Assert.Equal(1, assembler.SessionCount);

            EnvelopePart badTotal = TestUtil.ClonePart(parts[0]);
            badTotal.Total = 0;
            Assert.Throws<EnvelopeFormatException>(() => assembler.AddPart(badTotal), "invalid total with existing ID");
            Assert.Equal(0, assembler.SessionCount, "invalid part carrying the session ID must drop the session");

            started = assembler.AddPart(parts[0]);
            Assert.Equal(1, started.ReceivedParts);
            EnvelopePart badData = TestUtil.ClonePart(parts[0]);
            badData.Data = "!!!";
            Assert.Throws<EnvelopeFormatException>(() => assembler.AddPart(badData), "invalid data with existing ID");
            Assert.Equal(0, assembler.SessionCount, "invalid data part carrying the session ID must drop the session");

            started = assembler.AddPart(parts[0]);
            Assert.Equal(1, started.ReceivedParts);
            EnvelopePart badId = TestUtil.ClonePart(parts[0]);
            badId.Id = "not-an-id";
            Assert.Throws<EnvelopeFormatException>(() => assembler.AddPart(badId), "invalid id");
            Assert.Equal(1, assembler.SessionCount, "a part with an unrelated/invalid ID must not drop another session");

            for (int i = 1; i < parts.Count; i++)
            {
                AssemblyResult result = assembler.AddPart(parts[i]);
                if (i == parts.Count - 1)
                {
                    Assert.True(result.Complete);
                    Assert.SequenceEqual(payload, result.Package.Payload);
                }
            }

            Assert.Equal(0, assembler.SessionCount);
        }

        // ------------------------------------------------------------------

        private static void AssertAssemblyFailsAfterParse(string envelope, string description)
        {
            EnvelopePart part;
            string error;
            bool ok = EnvelopeCodec.TryParse(envelope, out part, out error);
            Assert.True(ok, description + ": expected TryParse to succeed but got error: " + error);
            Assert.NotNull(part, description);

            var assembler = new EnvelopeAssembler();
            Assert.Throws<EnvelopeFormatException>(() => assembler.AddPart(part), description);
            Assert.Equal(0, assembler.SessionCount, description + ": damaged session must be removed");
        }

        private static string FlipFirstHex(string hash)
        {
            char first = hash[0] == '0' ? '1' : '0';
            return first + hash.Substring(1);
        }

        private static KeyValuePair<string, Action<EnvelopePart>> Pair(string name, Action<EnvelopePart> action)
        {
            return new KeyValuePair<string, Action<EnvelopePart>>(name, action);
        }
    }
}
