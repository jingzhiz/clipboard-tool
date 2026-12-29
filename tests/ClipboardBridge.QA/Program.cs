using System;
using System.Text;

namespace ClipboardBridge.QA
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
            catch
            {
                // 某些宿主不允许改控制台编码；不影响测试逻辑。
            }

            // 真实端到端辅助入口：不跑单元测试、不创建 QA 临时数据目录。
            if (args != null && args.Length > 0)
            {
                if (string.Equals(args[0], "--helper", StringComparison.Ordinal))
                {
                    return E2eHelper.Run(args);
                }

                if (string.Equals(args[0], "--e2e-target", StringComparison.Ordinal))
                {
                    return E2eTarget.Run(args);
                }
            }

            try
            {
                QaEnv.Init();
                Console.WriteLine("==================================================");
                Console.WriteLine("ClipboardBridge.QA 验收测试");
                Console.WriteLine("CLR " + Environment.Version + " | 进程 " + (IntPtr.Size == 8 ? "x64" : "x86"));
                Console.WriteLine("数据目录: " + QaEnv.DataDir);
                Console.WriteLine("==================================================");

                var runner = new TestRunner();

                // ---------------- 发送端（假剪贴板 + SenderEngine） ----------------
                runner.Run("Sender.FilesRoundTripAndNativePreserved", SenderTests.FilesRoundTripAndNativePreserved);
                runner.Run("Sender.SingleFolderNameAndEmptyDirectory", SenderTests.SingleFolderNameAndEmptyDirectory);
                runner.Run("Sender.OpaqueImageAutoJpegRoundTrip", SenderTests.OpaqueImageAutoJpegRoundTrip);
                runner.Run("Sender.TransparentImageAutoPngAndExplicitEncodings", SenderTests.TransparentImageAutoPngAndExplicitEncodings);
                runner.Run("Sender.DisabledTypesAndPlainTextAreNeverRewritten", SenderTests.DisabledTypesAndPlainTextAreNeverRewritten);
                runner.Run("Sender.RichContentSkipsImageWithBalloon", SenderTests.RichContentSkipsImageWithBalloon);
                runner.Run("Sender.SizeLimitsSkipWithBalloon", SenderTests.SizeLimitsSkipWithBalloon);
                runner.Run("Sender.ChunkedSendOrderAssemblyAndSingleBubble", SenderTests.ChunkedSendOrderAssemblyAndSingleBubble);
                runner.Run("Sender.ChunkedSendStopsOnExternalCopy", SenderTests.ChunkedSendStopsOnExternalCopy);
                runner.Run("Sender.ChunkedSendCancelStopsImmediately", SenderTests.ChunkedSendCancelStopsImmediately);
                runner.Run("Sender.ChunkWriteFailureStopsAndReports", SenderTests.ChunkWriteFailureStopsAndReports);
                runner.Run("Sender.ReceiverModeIgnoresClipboardCompletely", SenderTests.ReceiverModeIgnoresClipboardCompletely);
                runner.Run("Sender.EdgeCasesAndReadPhaseExceptions", SenderTests.EdgeCasesAndReadPhaseExceptions);
                runner.Run("Sender.WriteFailureIsReportedNotThrown", SenderTests.WriteFailureIsReportedNotThrown);
                runner.Run("Sender.ReadPhaseThenSequenceChangedAbortsWrite", SenderTests.ReadPhaseThenSequenceChangedAbortsWrite);

                // ---------------- 接收端（假剪贴板 + 假输入 + ReceiverEngine） ----------------
                runner.Run("Receiver.FilesMultiChunkOutOfOrderDuplicateMissing", ReceiverTests.FilesMultiChunkOutOfOrderDuplicateMissing);
                runner.Run("Receiver.SinglePartEnvelopeCompletesImmediately", ReceiverTests.SinglePartEnvelopeCompletesImmediately);
                runner.Run("Receiver.ImageNamesAreSanitizedAndPasteRestores", ReceiverTests.ImageNamesAreSanitizedAndPasteRestores);
                runner.Run("Receiver.TextEnvelopeUtf8PasteAndRestore", ReceiverTests.TextEnvelopeUtf8PasteAndRestore);
                runner.Run("Receiver.ExecutablePackagesAreNotAutoPastedByDefault", ReceiverTests.ExecutablePackagesAreNotAutoPastedByDefault);
                runner.Run("Receiver.RiskyNamesWithTrailingDotOrSpace", ReceiverTests.RiskyNamesWithTrailingDotOrSpace);
                runner.Run("Receiver.InjectionWaitsWhileModifiersHeldThenTimesOut", ReceiverTests.InjectionWaitsWhileModifiersHeldThenTimesOut);
                runner.Run("Receiver.InjectionTimesOutEvenIfReleasedDuringUiStall", ReceiverTests.InjectionTimesOutEvenIfModifiersReleasedDuringUiStall);
                runner.Run("Receiver.InjectionHappensAfterModifiersReleased", ReceiverTests.InjectionHappensAfterModifiersReleased);
                runner.Run("Receiver.InjectionCancelledWhenForegroundChanges", ReceiverTests.InjectionCancelledWhenForegroundChanges);
                runner.Run("Receiver.SendCtrlVFailureKeepsNativeClipboard", ReceiverTests.SendCtrlVFailureKeepsNativeClipboard);
                runner.Run("Receiver.PasteWithoutReceiptAndLatestSelection", ReceiverTests.PasteWithoutReceiptAndLatestSelection);
                runner.Run("Receiver.SenderModeIgnoresPasteLatest", ReceiverTests.SenderModeIgnoresPasteLatest);
                runner.Run("Receiver.CorruptAndNonEnvelopeTextIsHandledSafely", ReceiverTests.CorruptAndNonEnvelopeTextIsHandledSafely);
                runner.Run("Receiver.CleanupRemovesOnlyExpiredUnusedDirectories", ReceiverTests.CleanupRemovesOnlyExpiredUnusedDirectories);

                // ---------------- Snipaste 兼容 ----------------
                runner.Run("Snipaste.ImageFormatsAreNotTreatedAsRichContent", SnipasteCompatTests.SnipasteImageFormatsAreNotTreatedAsRichContent);
                runner.Run("Snipaste.SenderWriteKeepsBitmap", SnipasteCompatTests.SenderWriteKeepsBitmapForSnipaste);
                runner.Run("Snipaste.PngOnlyClipboardIsPackedForBothCarriers", SnipasteCompatTests.PngOnlyClipboardIsPackedForBothCarriers);
                runner.Run("Snipaste.PngOnlyRespectsRichSkipToggleAndCorruption", SnipasteCompatTests.PngOnlyRespectsRichSkipToggleAndCorruption);
                runner.Run("Snipaste.PngOnlyEnvelopeRestoresImageAndPastesBitmap", SnipasteCompatTests.PngOnlyEnvelopeRestoresImageOnReceiverAndPastesBitmap);
                runner.Run("Snipaste.DefaultHotkeyDoesNotUseF1F3", SnipasteCompatTests.DefaultHotkeyDoesNotUseSnipasteF1F3);
                runner.Run("Snipaste.NoCtrlVInterceptionOrKeyboardHooks", SnipasteCompatTests.NoCtrlVInterceptionOrKeyboardHooks);

                // ---------------- ApplicationContext 层 ----------------
                runner.Run("Context.SettingsFileGeneratedAndConstructRepeatable", ContextTests.SettingsFileGeneratedAtStartupAndConstructIsRepeatable);
                runner.Run("Context.StartupWithOccupiedHotkeyDegradesGracefully", ContextTests.StartupWithOccupiedHotkeyDegradesGracefully);
                runner.Run("Context.SenderAutoPacksAndIgnoresOwnWrites", ContextTests.SenderAutoPacksOnNotificationAndIgnoresOwnWrites);
                runner.Run("Context.SenderAbortsWhenSequenceChangesDuringPacking", ContextTests.SenderAbortsWhenSequenceChangesDuringPacking);
                runner.Run("Context.SenderReadRetriesOnExternalException", ContextTests.SenderReadRetriesOnExternalException);
                runner.Run("Context.ReceiverHandlesEnvelopeAndIgnoresOwnWrites", ContextTests.ReceiverHandlesEnvelopeAndIgnoresOwnWrites);
                runner.Run("Context.ReceiverReadRetriesOnExternalException", ContextTests.ReceiverReadRetriesOnExternalException);
                runner.Run("Context.ModeSwitchRegistersAndUnregistersHotkey", ContextTests.ModeSwitchRegistersAndUnregistersHotkey);
                runner.Run("Context.ApplyingSettingsPersistsInSenderMode", ContextTests.ApplyingSettingsPersistsInSenderMode);
                runner.Run("Context.PacksPngOnlySnipasteClipboard", ContextTests.ContextPacksPngOnlySnipasteClipboard);

                return runner.Summarize();
            }
            catch (Exception ex)
            {
                Console.WriteLine("[FATAL] " + ex.GetType().Name + ": " + ex.Message);
                Console.WriteLine(ex.StackTrace);
                return 1;
            }
            finally
            {
                QaEnv.Cleanup();
            }
        }
    }
}
