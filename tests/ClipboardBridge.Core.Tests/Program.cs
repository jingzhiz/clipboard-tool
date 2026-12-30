using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Text;

namespace ClipboardBridge.Core.Tests
{
    internal static class Program
    {
        [STAThread]
        private static int Main(string[] args)
        {
            try
            {
                Console.OutputEncoding = new UTF8Encoding(false);
            }
            catch (Exception)
            {
                // 某些宿主没有控制台，忽略
            }

            var tests = new List<KeyValuePair<string, Action>>
            {
                Test("Envelope.TextRoundTrip", EnvelopeTests.TextRoundTrip),
                Test("Envelope.ImageRoundTrip", EnvelopeTests.ImageRoundTrip),
                Test("Envelope.FilesRoundTrip", EnvelopeTests.FilesRoundTrip),
                Test("Envelope.UnicodeAndEmptyNames", EnvelopeTests.UnicodeAndEmptyNames),
                Test("Envelope.EmptyPayload", EnvelopeTests.EmptyPayload),
                Test("Envelope.EncodePartsDoesNotModifyInput", EnvelopeTests.EncodePartsDoesNotModifyInput),
                Test("Envelope.SingleBlockWhenMaxPayloadCharsNonPositive", EnvelopeTests.SingleBlockWhenMaxPayloadCharsNonPositive),
                Test("Envelope.MultiBlockRoundTripAndChunkSizes", EnvelopeTests.MultiBlockRoundTripAndChunkSizes),
                Test("Envelope.MultiBlockTooManyPartsThrows", EnvelopeTests.MultiBlockTooManyPartsThrows),
                Test("Envelope.ThresholdOverloadChunksOnlyAboveThreshold", EnvelopeTests.ThresholdOverloadChunksOnlyAboveThreshold),
                Test("Envelope.ChunkBoundariesAtArbitraryPositions", EnvelopeTests.ChunkBoundariesAtArbitraryPositions),
                Test("Envelope.EncodePartsRejectsInvalidArguments", EnvelopeTests.EncodePartsRejectsInvalidArguments),
                Test("Envelope.ParseMaxPartsBoundaries", EnvelopeTests.ParseMaxPartsBoundaries),
                Test("Envelope.ParseToleratesWhitespace", EnvelopeTests.ParseToleratesWhitespace),
                Test("Envelope.ParseRejectsGarbage", EnvelopeTests.ParseRejectsGarbage),
                Test("Envelope.LooksLikeEnvelopeChecks", EnvelopeTests.LooksLikeEnvelopeChecks),

                Test("Assembler.SinglePartCompletesImmediately", AssemblerTests.SinglePartCompletesImmediately),
                Test("Assembler.OutOfOrderCompletion", AssemblerTests.OutOfOrderCompletion),
                Test("Assembler.DuplicatePartsAreReported", AssemblerTests.DuplicatePartsAreReported),
                Test("Assembler.ConflictingDuplicateAtSameIndexThrowsAndDropsSession", AssemblerTests.ConflictingDuplicateAtSameIndexThrowsAndDropsSession),
                Test("Assembler.MetadataMismatchThrowsAndDropsSession", AssemblerTests.MetadataMismatchThrowsAndDropsSession),
                Test("Assembler.MissingPartsAndInterleavedSessions", AssemblerTests.MissingPartsAndInterleavedSessions),
                Test("Assembler.ResetClearsSessions", AssemblerTests.ResetClearsSessions),
                Test("Assembler.ProgressReportsMissingParts", AssemblerTests.ProgressReportsMissingParts),
                Test("Assembler.CorruptedOrTruncatedPayloadIsRejected", AssemblerTests.CorruptedOrTruncatedPayloadIsRejected),
                Test("Assembler.DeclaredSizeGuardBlocksDecompressionBomb", AssemblerTests.DeclaredSizeGuardBlocksDecompressionBomb),
                Test("Assembler.ManualInvalidPartsThrowAndDoNotCorruptState", AssemblerTests.ManualInvalidPartsThrowAndDoNotCorruptState),
                Test("Assembler.InvalidPartWithExistingIdDropsSessionOnlyForThatId", AssemblerTests.InvalidPartWithExistingIdDropsSessionOnlyForThatId),

                Test("Archive.PackAndExtractDirectory", ArchiveTests.PackAndExtractDirectory),
                Test("Archive.MultiTopLevelPackName", ArchiveTests.MultiTopLevelPackName),
                Test("Archive.DuplicateTopLevelNamesAreRenamed", ArchiveTests.DuplicateTopLevelNamesAreRenamed),
                Test("Archive.ExtractImpliedTopDirectoryAndEmptyZip", ArchiveTests.ExtractImpliedTopDirectoryAndEmptyZip),
                Test("Archive.ZipSlipAndUnsafeEntriesAreRejected", ArchiveTests.ZipSlipAndUnsafeEntriesAreRejected),
                Test("Archive.ExecutableEntriesDetection", ArchiveTests.ExecutableEntriesDetection),
                Test("Archive.ExecutablePathsDetection", ArchiveTests.ExecutablePathsDetection),
                Test("Archive.TotalSizeBytesCalculation", ArchiveTests.TotalSizeBytesCalculation),
                Test("Archive.PackPathsValidationAndSingleFile", ArchiveTests.PackPathsValidationAndSingleFile),
                Test("Archive.RiskyExtensionsContract", ArchiveTests.RiskyExtensionsContract),

                Test("Image.AutoOpaqueBitmapBecomesJpeg", ImageTests.AutoOpaqueBitmapBecomesJpeg),
                Test("Image.AutoTransparentBitmapBecomesPng", ImageTests.AutoTransparentBitmapBecomesPng),
                Test("Image.ExplicitEncodingsAndWhiteBackground", ImageTests.ExplicitEncodingsAndWhiteBackground),
                Test("Image.MaxDimensionScalesProportionally", ImageTests.MaxDimensionScalesProportionally),
                Test("Image.ScaledTransparentImageKeepsAlpha", ImageTests.ScaledTransparentImageKeepsAlpha),
                Test("Image.SourceBitmapIsNotDisposedOrModified", ImageTests.SourceBitmapIsNotDisposedOrModified),
                Test("Image.HasTransparentPixelsChecks", ImageTests.HasTransparentPixelsChecks),
                Test("Image.BuildImageNameFormat", ImageTests.BuildImageNameFormat),
                Test("Image.JpegQualityAndClamping", ImageTests.JpegQualityAndClamping),
                Test("Image.EncodeRejectsNullSource", ImageTests.EncodeRejectsNullSource),

                Test("Settings.DefaultsMatchContract", SettingsTests.DefaultsMatchContract),
                Test("Settings.SaveLoadRoundTrip", SettingsTests.SaveLoadRoundTrip),
                Test("Settings.MissingCorruptAndPartialFiles", SettingsTests.MissingCorruptAndPartialFiles),
                Test("Settings.NormalizeClampsAndFillsDefaults", SettingsTests.NormalizeClampsAndFillsDefaults),
                Test("Settings.CloneIsDeepCopy", SettingsTests.CloneIsDeepCopy),
                Test("Settings.SaveNormalizesCreatesDirectoriesAndRejectsNull", SettingsTests.SaveNormalizesCreatesDirectoriesAndRejectsNull),
                Test("Settings.BridgePathsEnvironmentOverride", SettingsTests.BridgePathsEnvironmentOverride)
            };

            int passed = 0;
            int failed = 0;
            foreach (KeyValuePair<string, Action> test in tests)
            {
                var stopwatch = Stopwatch.StartNew();
                try
                {
                    test.Value();
                    stopwatch.Stop();
                    passed++;
                    Console.WriteLine("[PASS] " + test.Key + " (" + stopwatch.ElapsedMilliseconds + " ms)");
                }
                catch (Exception ex)
                {
                    stopwatch.Stop();
                    failed++;
                    Console.WriteLine("[FAIL] " + test.Key + " (" + stopwatch.ElapsedMilliseconds + " ms): " + ex.GetType().Name + ": " + ex.Message);
                    if (!(ex is AssertException))
                    {
                        Console.WriteLine(ex.StackTrace);
                    }
                }
            }

            Console.WriteLine();
            Console.WriteLine("汇总: 通过 " + passed + "，失败 " + failed + "，共 " + (passed + failed) + " 项");
            return failed == 0 ? 0 : 1;
        }

        private static KeyValuePair<string, Action> Test(string name, Action action)
        {
            return new KeyValuePair<string, Action>(name, action);
        }
    }
}
