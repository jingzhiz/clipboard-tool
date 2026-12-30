using System;
using System.IO;
using System.Text;

namespace ClipboardBridge.Core.Tests
{
    internal static class SettingsTests
    {
        public static void DefaultsMatchContract()
        {
            var settings = new AppSettings();
            AssertDefaults(settings);
        }

        public static void SaveLoadRoundTrip()
        {
            using (var temp = new TempDirectory("settings-roundtrip"))
            {
                string path = temp.Combine("nested\\dir\\settings.json");
                var store = new SettingsStore(path);
                var original = new AppSettings
                {
                    Mode = BridgeModes.Sender,
                    AutoPackFiles = false,
                    AutoPackImages = false,
                    ImageEncoding = "jpeg",
                    JpegQuality = 55,
                    MaxImageDimension = 1024,
                    MaxAutoPackMegabytes = 42,
                    ChunkingEnabled = true,
                    ChunkThresholdMegabytes = 7,
                    ChunkPayloadChars = 12345,
                    ChunkIntervalMs = 1000,
                    RestoreNativeAfterSend = false,
                    TextOnlyClipboardWrite = false,
                    AutoRestoreOnReceive = false,
                    ReceiveRetentionDays = 30,
                    AutoStart = true,
                    AllowExecutablePaste = true
                };

                store.Save(original);
                Assert.True(File.Exists(path), "settings file was not created");
                Assert.False(File.Exists(path + ".tmp"), "temp file left behind");

                string json = File.ReadAllText(path, Encoding.UTF8);
                string[] expectedKeys =
                {
                    "\"mode\"", "\"autoPackFiles\"", "\"autoPackImages\"", "\"imageEncoding\"", "\"jpegQuality\"",
                    "\"maxImageDimension\"", "\"maxAutoPackMegabytes\"", "\"chunkingEnabled\"", "\"chunkThresholdMegabytes\"",
                    "\"chunkPayloadChars\"", "\"chunkIntervalMs\"", "\"restoreNativeAfterSend\"", "\"receiveRetentionDays\"",
                    "\"textOnlyClipboardWrite\"", "\"autoRestoreOnReceive\"", "\"autoStart\"",
                    "\"allowExecutablePaste\""
                };
                foreach (string key in expectedKeys)
                {
                    Assert.Contains(key, json, "missing camelCase key in JSON");
                }

                Assert.False(json.Contains("\"receiverHotkey\""), "removed hotkey key must not be written anymore");
                Assert.False(json.Contains("\"restoreClipboardAfterPaste\""), "removed restore-after-paste key must not be written anymore");
                Assert.False(json.Contains("\"chunkRepeatRounds\""), "removed repeat-rounds key must not be written anymore");
                Assert.False(json.Contains("\"Mode\""), "PascalCase key found in JSON");
                Assert.False(json.Contains("\"JpegQuality\""), "PascalCase key found in JSON");

                var readonlyStore = new SettingsStore(path);
                AppSettings loaded = readonlyStore.Load();
                Assert.Equal(original.Mode, loaded.Mode);
                Assert.Equal(original.AutoPackFiles, loaded.AutoPackFiles);
                Assert.Equal(original.AutoPackImages, loaded.AutoPackImages);
                Assert.Equal(original.ImageEncoding, loaded.ImageEncoding);
                Assert.Equal(original.JpegQuality, loaded.JpegQuality);
                Assert.Equal(original.MaxImageDimension, loaded.MaxImageDimension);
                Assert.Equal(original.MaxAutoPackMegabytes, loaded.MaxAutoPackMegabytes);
                Assert.Equal(original.ChunkingEnabled, loaded.ChunkingEnabled);
                Assert.Equal(original.ChunkThresholdMegabytes, loaded.ChunkThresholdMegabytes);
                Assert.Equal(original.ChunkPayloadChars, loaded.ChunkPayloadChars);
                Assert.Equal(original.ChunkIntervalMs, loaded.ChunkIntervalMs);
                Assert.Equal(original.RestoreNativeAfterSend, loaded.RestoreNativeAfterSend);
                Assert.Equal(original.TextOnlyClipboardWrite, loaded.TextOnlyClipboardWrite);
                Assert.Equal(original.AutoRestoreOnReceive, loaded.AutoRestoreOnReceive);
                Assert.Equal(original.ReceiveRetentionDays, loaded.ReceiveRetentionDays);
                Assert.Equal(original.AutoStart, loaded.AutoStart);
                Assert.Equal(original.AllowExecutablePaste, loaded.AllowExecutablePaste);

                // 第二次保存走 File.Replace 路径
                loaded.Mode = BridgeModes.Receiver;
                loaded.JpegQuality = 77;
                store.Save(loaded);
                AppSettings reloaded = store.Load();
                Assert.Equal(BridgeModes.Receiver, reloaded.Mode);
                Assert.Equal(77, reloaded.JpegQuality);
                Assert.Equal(original.ReceiveRetentionDays, reloaded.ReceiveRetentionDays);
                Assert.False(File.Exists(path + ".tmp"), "temp file left behind after overwrite");
            }
        }

        public static void MissingCorruptAndPartialFiles()
        {
            using (var temp = new TempDirectory("settings-corrupt"))
            {
                AppSettings missing = new SettingsStore(temp.Combine("does-not-exist.json")).Load();
                Assert.NotNull(missing);
                AssertDefaults(missing);

                string[] corruptCases =
                {
                    "not json",
                    "{",
                    "",
                    "   \r\n",
                    "[]",
                    "null",
                    "\"just a string\"",
                    "{\"mode\":123}",
                    "{\"jpegQuality\":\"abc\"}",
                    "{\"mode\":\"sender\"",
                    "{\"autoPackFiles\":\"yes\"}",
                    "{\"jpegQuality\":99999999999999999999999}"
                };

                for (int i = 0; i < corruptCases.Length; i++)
                {
                    string path = temp.Combine("corrupt-" + i + ".json");
                    File.WriteAllText(path, corruptCases[i], new UTF8Encoding(false));
                    AppSettings loaded = new SettingsStore(path).Load();
                    Assert.NotNull(loaded, "Load returned null for corrupt case " + i);
                    AssertDefaults(loaded);
                }

                // 部分字段：已给出的字段生效，缺失字段使用默认值
                string partialPath = temp.Combine("partial.json");
                File.WriteAllText(partialPath, "{\"mode\":\"sender\",\"jpegQuality\":75,\"autoStart\":true}", new UTF8Encoding(false));
                AppSettings partial = new SettingsStore(partialPath).Load();
                Assert.Equal(BridgeModes.Sender, partial.Mode);
                Assert.Equal(75, partial.JpegQuality);
                Assert.True(partial.AutoStart);
                Assert.True(partial.AutoPackFiles, "missing bool should use default true");
                Assert.True(partial.AutoPackImages);
                Assert.True(partial.RestoreNativeAfterSend, "sender should restore native clipboard content after text-only writes by default");
                Assert.True(partial.TextOnlyClipboardWrite);
                Assert.True(partial.AutoRestoreOnReceive);
                Assert.Equal("auto", partial.ImageEncoding);
                Assert.Equal(0, partial.MaxImageDimension);
                Assert.Equal(50, partial.MaxAutoPackMegabytes);
                Assert.True(partial.ChunkingEnabled);
                Assert.Equal(10, partial.ChunkThresholdMegabytes, "envelopes are chunked only above 10 MB by default");
                Assert.Equal(3 * 1024 * 1024, partial.ChunkPayloadChars);
                Assert.Equal(300, partial.ChunkIntervalMs);
                Assert.Equal(3, partial.ReceiveRetentionDays, "received files should be kept for 3 days by default");
                Assert.False(partial.AllowExecutablePaste);

                // 已废弃的热键/粘贴后恢复字段：旧文件里有也直接忽略，其余按默认
                string legacyHotkeyPath = temp.Combine("legacy-hotkey.json");
                File.WriteAllText(legacyHotkeyPath, "{\"receiverHotkey\":\"Ctrl+Shift+K\",\"restoreClipboardAfterPaste\":false}", new UTF8Encoding(false));
                AssertDefaults(new SettingsStore(legacyHotkeyPath).Load());

                // 旧版设置文件（没有 chunkRepeatRounds / chunkThresholdMegabytes、分块默认关闭）→ 升级后自动开启分块
                string legacyPath = temp.Combine("legacy.json");
                File.WriteAllText(legacyPath, "{\"mode\":\"sender\",\"chunkingEnabled\":false,\"chunkPayloadChars\":200000}", new UTF8Encoding(false));
                AppSettings legacy = new SettingsStore(legacyPath).Load();
                Assert.True(legacy.ChunkingEnabled, "legacy settings without chunkThresholdMegabytes should get chunking enabled");
                Assert.Equal(10, legacy.ChunkThresholdMegabytes);
                Assert.Equal(200000, legacy.ChunkPayloadChars);

                // 旧版本把旧默认值原样写进了文件（30 万 / 800 ms，后来的 100 万 / 500 ms）→ 视为没改过，升级到新默认（3 MB / 300 ms）
                string oldDefaultAPath = temp.Combine("old-default-a.json");
                File.WriteAllText(oldDefaultAPath, "{\"chunkPayloadChars\":300000,\"chunkIntervalMs\":800}", new UTF8Encoding(false));
                AppSettings oldDefaultA = new SettingsStore(oldDefaultAPath).Load();
                Assert.Equal(3 * 1024 * 1024, oldDefaultA.ChunkPayloadChars);
                Assert.Equal(300, oldDefaultA.ChunkIntervalMs);

                string oldDefaultBPath = temp.Combine("old-default-b.json");
                File.WriteAllText(oldDefaultBPath, "{\"chunkPayloadChars\":1000000,\"chunkIntervalMs\":500,\"chunkRepeatRounds\":2}", new UTF8Encoding(false));
                AppSettings oldDefaultB = new SettingsStore(oldDefaultBPath).Load();
                Assert.Equal(3 * 1024 * 1024, oldDefaultB.ChunkPayloadChars, "previous-version default (1 MB) also upgrades to the new default");
                Assert.Equal(300, oldDefaultB.ChunkIntervalMs);
                Assert.Equal(10, oldDefaultB.ChunkThresholdMegabytes, "previous-version file gets the new threshold default");

                // 上一版的 5 MB 默认同样升级
                string oldDefaultCPath = temp.Combine("old-default-c.json");
                File.WriteAllText(oldDefaultCPath, "{\"chunkPayloadChars\":5242880,\"chunkRepeatRounds\":2}", new UTF8Encoding(false));
                Assert.Equal(3 * 1024 * 1024, new SettingsStore(oldDefaultCPath).Load().ChunkPayloadChars);

                // 只动旧默认值：用户自己填的间隔即使很接近也保留
                string customPath = temp.Combine("custom-interval.json");
                File.WriteAllText(customPath, "{\"chunkPayloadChars\":1000000,\"chunkIntervalMs\":400}", new UTF8Encoding(false));
                AppSettings custom = new SettingsStore(customPath).Load();
                Assert.Equal(3 * 1024 * 1024, custom.ChunkPayloadChars);
                Assert.Equal(400, custom.ChunkIntervalMs);

                // 上一版文件显式关闭分块（有 chunkRepeatRounds）→ 尊重用户选择
                string explicitOffPath = temp.Combine("explicit-off.json");
                File.WriteAllText(explicitOffPath, "{\"chunkingEnabled\":false,\"chunkRepeatRounds\":3}", new UTF8Encoding(false));
                AppSettings explicitOff = new SettingsStore(explicitOffPath).Load();
                Assert.False(explicitOff.ChunkingEnabled);
                Assert.Equal(10, explicitOff.ChunkThresholdMegabytes);

                // 本版文件：显式关闭分块与自定义阈值都原样保留
                string currentPath = temp.Combine("current.json");
                File.WriteAllText(currentPath, "{\"chunkingEnabled\":false,\"chunkThresholdMegabytes\":25,\"chunkPayloadChars\":5242880}", new UTF8Encoding(false));
                AppSettings current = new SettingsStore(currentPath).Load();
                Assert.False(current.ChunkingEnabled);
                Assert.Equal(25, current.ChunkThresholdMegabytes);
                Assert.Equal(5 * 1024 * 1024, current.ChunkPayloadChars, "current-format files keep an explicit 5 MB chunk size");

                // UTF-8 BOM 容忍
                string bomPath = temp.Combine("bom.json");
                File.WriteAllText(bomPath, "{\"mode\":\"sender\"}", new UTF8Encoding(true));
                Assert.Equal(BridgeModes.Sender, new SettingsStore(bomPath).Load().Mode);

                // 显式 null 引用字段回退默认值
                string nullPath = temp.Combine("nulls.json");
                File.WriteAllText(nullPath, "{\"mode\":null,\"imageEncoding\":null,\"receiverHotkey\":null,\"jpegQuality\":null}", new UTF8Encoding(false));
                AssertDefaults(new SettingsStore(nullPath).Load());

                // 文件被独占打开时 Load 不得抛异常
                string lockedPath = temp.Combine("locked.json");
                File.WriteAllText(lockedPath, "{\"mode\":\"sender\"}", new UTF8Encoding(false));
                using (var lockStream = new FileStream(lockedPath, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
                {
                    AppSettings locked = new SettingsStore(lockedPath).Load();
                    Assert.NotNull(locked);
                    Assert.Equal(BridgeModes.Receiver, locked.Mode);
                    Assert.Equal(90, locked.JpegQuality);
                }
            }
        }

        public static void NormalizeClampsAndFillsDefaults()
        {
            var dirty = new AppSettings
            {
                Mode = "SENDER",
                ImageEncoding = "GIF",
                JpegQuality = 5,
                MaxImageDimension = -3,
                MaxAutoPackMegabytes = 0,
                ChunkThresholdMegabytes = 0,
                ChunkPayloadChars = 1,
                ChunkIntervalMs = 999999,
                ReceiveRetentionDays = 14,
                AutoPackFiles = false,
                AutoPackImages = false,
                ChunkingEnabled = true,
                RestoreNativeAfterSend = false,
                AutoStart = true,
                AllowExecutablePaste = true
            };

            AppSettings normalized = SettingsStore.Normalize(dirty);
            Assert.False(ReferenceEquals(dirty, normalized), "Normalize should return a new object");
            Assert.Equal(3, AppSettings.RetentionChoices.Length, "retention offers exactly three choices");
            Assert.Equal(3, AppSettings.RetentionChoices[0], "retention offers 3 days");
            Assert.Equal(7, AppSettings.RetentionChoices[1], "retention offers 1 week");
            Assert.Equal(30, AppSettings.RetentionChoices[2], "retention offers 1 month");
            Assert.Equal(BridgeModes.Receiver, normalized.Mode);
            Assert.Equal("auto", normalized.ImageEncoding);
            Assert.Equal(40, normalized.JpegQuality);
            Assert.Equal(0, normalized.MaxImageDimension);
            Assert.Equal(1, normalized.MaxAutoPackMegabytes);
            Assert.Equal(1, normalized.ChunkThresholdMegabytes);
            Assert.Equal(10000, normalized.ChunkPayloadChars);
            Assert.Equal(5000, normalized.ChunkIntervalMs);
            Assert.Equal(3, normalized.ReceiveRetentionDays, "retention outside the three choices falls back to 3 days");
            Assert.False(normalized.AutoPackFiles);
            Assert.False(normalized.AutoPackImages);
            Assert.True(normalized.ChunkingEnabled);
            Assert.False(normalized.RestoreNativeAfterSend);
            Assert.True(normalized.AutoStart);
            Assert.True(normalized.AllowExecutablePaste);

            // 入参不被修改
            Assert.Equal("SENDER", dirty.Mode);
            Assert.Equal("GIF", dirty.ImageEncoding);
            Assert.Equal(5, dirty.JpegQuality);
            Assert.Equal(-3, dirty.MaxImageDimension);
            Assert.Equal(0, dirty.MaxAutoPackMegabytes);
            Assert.Equal(0, dirty.ChunkThresholdMegabytes);
            Assert.Equal(1, dirty.ChunkPayloadChars);
            Assert.Equal(999999, dirty.ChunkIntervalMs);
            Assert.Equal(14, dirty.ReceiveRetentionDays);

            var high = new AppSettings
            {
                Mode = BridgeModes.Sender,
                ImageEncoding = "jpeg",
                JpegQuality = 1000,
                MaxImageDimension = 999999,
                MaxAutoPackMegabytes = 1000,
                ChunkThresholdMegabytes = 500,
                ChunkPayloadChars = 99999999,
                ChunkIntervalMs = 99999999,
                ReceiveRetentionDays = 7
            };
            AppSettings highNormalized = SettingsStore.Normalize(high);
            Assert.Equal(BridgeModes.Sender, highNormalized.Mode);
            Assert.Equal("jpeg", highNormalized.ImageEncoding);
            Assert.Equal(100, highNormalized.JpegQuality);
            Assert.Equal(16384, highNormalized.MaxImageDimension);
            Assert.Equal(100, highNormalized.MaxAutoPackMegabytes);
            Assert.Equal(100, highNormalized.ChunkThresholdMegabytes);
            Assert.Equal(20 * 1024 * 1024, highNormalized.ChunkPayloadChars);
            Assert.Equal(5000, highNormalized.ChunkIntervalMs);
            Assert.Equal(7, highNormalized.ReceiveRetentionDays, "a listed choice is kept as is");

            var atBounds = new AppSettings
            {
                Mode = BridgeModes.Receiver,
                ImageEncoding = "png",
                JpegQuality = 40,
                MaxImageDimension = 0,
                MaxAutoPackMegabytes = 1,
                ChunkThresholdMegabytes = 1,
                ChunkPayloadChars = 10000,
                ChunkIntervalMs = 200,
                ReceiveRetentionDays = 30
            };
            Assert.Equal(BridgeModes.Receiver, SettingsStore.Normalize(atBounds).Mode);
            Assert.Equal("png", SettingsStore.Normalize(atBounds).ImageEncoding);
            Assert.Equal(40, SettingsStore.Normalize(atBounds).JpegQuality);
            Assert.Equal(0, SettingsStore.Normalize(atBounds).MaxImageDimension);
            Assert.Equal(1, SettingsStore.Normalize(atBounds).MaxAutoPackMegabytes);
            Assert.Equal(1, SettingsStore.Normalize(atBounds).ChunkThresholdMegabytes);
            Assert.Equal(10000, SettingsStore.Normalize(atBounds).ChunkPayloadChars);
            Assert.Equal(200, SettingsStore.Normalize(atBounds).ChunkIntervalMs);
            Assert.Equal(30, SettingsStore.Normalize(atBounds).ReceiveRetentionDays);

            AppSettings fromNull = SettingsStore.Normalize(null);
            Assert.NotNull(fromNull);
            AssertDefaults(fromNull);

            Assert.Equal("sender", SettingsStore.Normalize(new AppSettings { Mode = "sender" }).Mode);
            Assert.Equal("jpeg", SettingsStore.Normalize(new AppSettings { ImageEncoding = "jpeg" }).ImageEncoding);
            Assert.Equal(3, SettingsStore.Normalize(new AppSettings { ReceiveRetentionDays = 0 }).ReceiveRetentionDays);
            Assert.Equal(3, SettingsStore.Normalize(new AppSettings { ReceiveRetentionDays = -5 }).ReceiveRetentionDays);
            Assert.Equal(7, AppSettings.NormalizeRetentionDays(7));
            Assert.Equal(3, AppSettings.NormalizeRetentionDays(365));
        }

        public static void CloneIsDeepCopy()
        {
            var original = new AppSettings
            {
                Mode = BridgeModes.Sender,
                AutoPackFiles = false,
                AutoPackImages = false,
                ImageEncoding = "png",
                JpegQuality = 66,
                MaxImageDimension = 512,
                MaxAutoPackMegabytes = 33,
                ChunkingEnabled = true,
                ChunkThresholdMegabytes = 8,
                ChunkPayloadChars = 22222,
                ChunkIntervalMs = 444,
                RestoreNativeAfterSend = false,
                AutoStart = true,
                AllowExecutablePaste = true,
                ReceiveRetentionDays = 7
            };

            AppSettings clone = original.Clone();
            Assert.NotNull(clone);
            Assert.False(ReferenceEquals(original, clone), "Clone must return a new instance");
            Assert.Equal(original.Mode, clone.Mode);
            Assert.Equal(original.AutoPackFiles, clone.AutoPackFiles);
            Assert.Equal(original.AutoPackImages, clone.AutoPackImages);
            Assert.Equal(original.ImageEncoding, clone.ImageEncoding);
            Assert.Equal(original.JpegQuality, clone.JpegQuality);
            Assert.Equal(original.MaxImageDimension, clone.MaxImageDimension);
            Assert.Equal(original.MaxAutoPackMegabytes, clone.MaxAutoPackMegabytes);
            Assert.Equal(original.ChunkingEnabled, clone.ChunkingEnabled);
            Assert.Equal(original.ChunkThresholdMegabytes, clone.ChunkThresholdMegabytes);
            Assert.Equal(original.ChunkPayloadChars, clone.ChunkPayloadChars);
            Assert.Equal(original.ChunkIntervalMs, clone.ChunkIntervalMs);
            Assert.Equal(original.RestoreNativeAfterSend, clone.RestoreNativeAfterSend);
            Assert.Equal(original.AutoStart, clone.AutoStart);
            Assert.Equal(original.AllowExecutablePaste, clone.AllowExecutablePaste);
            Assert.Equal(original.ReceiveRetentionDays, clone.ReceiveRetentionDays);

            clone.Mode = BridgeModes.Receiver;
            clone.JpegQuality = 50;
            clone.AutoPackFiles = true;
            clone.ChunkingEnabled = false;
            clone.ChunkThresholdMegabytes = 40;
            clone.ReceiveRetentionDays = 30;
            clone.AllowExecutablePaste = false;

            Assert.Equal(BridgeModes.Sender, original.Mode);
            Assert.Equal(66, original.JpegQuality);
            Assert.False(original.AutoPackFiles);
            Assert.True(original.ChunkingEnabled);
            Assert.Equal(8, original.ChunkThresholdMegabytes);
            Assert.Equal(7, original.ReceiveRetentionDays);
            Assert.True(original.AllowExecutablePaste);
        }

        public static void SaveNormalizesCreatesDirectoriesAndRejectsNull()
        {
            using (var temp = new TempDirectory("settings-save"))
            {
                string path = temp.Combine("deep\\nested\\dir\\settings.json");
                var store = new SettingsStore(path);
                Assert.False(File.Exists(path));
                AssertDefaults(store.Load());

                var dirty = new AppSettings
                {
                    Mode = "bad",
                    ImageEncoding = "bad",
                    JpegQuality = -100,
                    MaxImageDimension = -1,
                    MaxAutoPackMegabytes = 1000,
                    ChunkThresholdMegabytes = -7,
                    ChunkPayloadChars = -5,
                    ChunkIntervalMs = 0,
                    ReceiveRetentionDays = 14
                };

                store.Save(dirty);
                Assert.True(File.Exists(path), "Save did not create parent directories/file");
                Assert.False(File.Exists(path + ".tmp"), "temp file left behind");

                // Save 不应修改入参
                Assert.Equal("bad", dirty.Mode);
                Assert.Equal(14, dirty.ReceiveRetentionDays);
                Assert.Equal(-100, dirty.JpegQuality);

                AppSettings loaded = store.Load();
                Assert.Equal(BridgeModes.Receiver, loaded.Mode);
                Assert.Equal("auto", loaded.ImageEncoding);
                Assert.Equal(40, loaded.JpegQuality);
                Assert.Equal(0, loaded.MaxImageDimension);
                Assert.Equal(100, loaded.MaxAutoPackMegabytes);
                Assert.Equal(1, loaded.ChunkThresholdMegabytes);
                Assert.Equal(10000, loaded.ChunkPayloadChars);
                Assert.Equal(200, loaded.ChunkIntervalMs);
                Assert.Equal(3, loaded.ReceiveRetentionDays);

                Assert.Throws<ArgumentNullException>(() => store.Save(null));
                Assert.False(File.Exists(path + ".tmp"), "temp file left behind after failed Save");
            }
        }

        public static void BridgePathsEnvironmentOverride()
        {
            string previous = Environment.GetEnvironmentVariable("CLIPBOARD_BRIDGE_DATA");
            using (var tempA = new TempDirectory("paths-a"))
            using (var tempB = new TempDirectory("paths-b"))
            {
                try
                {
                    string dirA = tempA.FullPath;
                    string dirB = tempB.FullPath;

                    Environment.SetEnvironmentVariable("CLIPBOARD_BRIDGE_DATA", dirA);
                    Assert.Equal(dirA, BridgePaths.DataDirectory);
                    Assert.Equal(Path.Combine(dirA, "settings.json"), BridgePaths.SettingsPath);
                    Assert.Equal(Path.Combine(dirA, "Received"), BridgePaths.ReceivedDirectory);
                    Assert.Equal(Path.Combine(dirA, "logs", "bridge.log"), BridgePaths.LogPath);

                    BridgePaths.EnsureDirectories();
                    Assert.True(Directory.Exists(dirA), "data directory not created");
                    Assert.True(Directory.Exists(Path.Combine(dirA, "Received")), "Received directory not created");
                    Assert.True(Directory.Exists(Path.Combine(dirA, "logs")), "logs directory not created");

                    // 每次调用都读取环境变量
                    Environment.SetEnvironmentVariable("CLIPBOARD_BRIDGE_DATA", dirB);
                    Assert.Equal(dirB, BridgePaths.DataDirectory);
                    Assert.Equal(Path.Combine(dirB, "Received"), BridgePaths.ReceivedDirectory);
                    Assert.Equal(Path.Combine(dirB, "settings.json"), BridgePaths.SettingsPath);
                    Assert.False(Directory.Exists(Path.Combine(dirB, "Received")), "EnsureDirectories should not have used dirB yet");

                    // 空白值回退默认目录
                    string defaultDirectory = Path.Combine(
                        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                        "ClipboardBridge");
                    Environment.SetEnvironmentVariable("CLIPBOARD_BRIDGE_DATA", "   ");
                    Assert.Equal(defaultDirectory, BridgePaths.DataDirectory);
                    Assert.Equal(Path.Combine(defaultDirectory, "settings.json"), BridgePaths.SettingsPath);
                    Assert.Equal(Path.Combine(defaultDirectory, "Received"), BridgePaths.ReceivedDirectory);
                    Assert.Equal(Path.Combine(defaultDirectory, "logs", "bridge.log"), BridgePaths.LogPath);

                    Environment.SetEnvironmentVariable("CLIPBOARD_BRIDGE_DATA", null);
                    Assert.Equal(defaultDirectory, BridgePaths.DataDirectory);
                }
                finally
                {
                    Environment.SetEnvironmentVariable("CLIPBOARD_BRIDGE_DATA", previous);
                }
            }
        }

        private static void AssertDefaults(AppSettings settings)
        {
            Assert.NotNull(settings);
            Assert.Equal(BridgeModes.Receiver, settings.Mode);
            Assert.True(settings.AutoPackFiles);
            Assert.True(settings.AutoPackImages);
            Assert.Equal("auto", settings.ImageEncoding);
            Assert.Equal(90, settings.JpegQuality);
            Assert.Equal(0, settings.MaxImageDimension);
            Assert.Equal(50, settings.MaxAutoPackMegabytes);
            Assert.True(settings.ChunkingEnabled);
            Assert.Equal(10, settings.ChunkThresholdMegabytes);
            Assert.Equal(3 * 1024 * 1024, settings.ChunkPayloadChars);
            Assert.True(settings.TextOnlyClipboardWrite, "text-only envelope write should be the default for channels that only forward text");
            Assert.True(settings.AutoRestoreOnReceive, "receiver should restore native content on completion by default");
            Assert.True(settings.RestoreNativeAfterSend, "sender should put the original screenshot/file back after the channel has read the envelope");
            Assert.Equal(300, settings.ChunkIntervalMs);
            Assert.Equal(3, settings.ReceiveRetentionDays);
            Assert.False(settings.AutoStart);
            Assert.False(settings.AllowExecutablePaste);
        }
    }
}
