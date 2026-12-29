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
                    ChunkPayloadChars = 12345,
                    ChunkIntervalMs = 1000,
                    ReceiverHotkey = "Ctrl+Shift+F10",
                    RestoreClipboardAfterPaste = false,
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
                    "\"maxImageDimension\"", "\"maxAutoPackMegabytes\"", "\"chunkingEnabled\"", "\"chunkPayloadChars\"",
                    "\"chunkIntervalMs\"", "\"receiverHotkey\"", "\"restoreClipboardAfterPaste\"", "\"autoStart\"",
                    "\"allowExecutablePaste\""
                };
                foreach (string key in expectedKeys)
                {
                    Assert.Contains(key, json, "missing camelCase key in JSON");
                }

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
                Assert.Equal(original.ChunkPayloadChars, loaded.ChunkPayloadChars);
                Assert.Equal(original.ChunkIntervalMs, loaded.ChunkIntervalMs);
                Assert.Equal(original.ReceiverHotkey, loaded.ReceiverHotkey);
                Assert.Equal(original.RestoreClipboardAfterPaste, loaded.RestoreClipboardAfterPaste);
                Assert.Equal(original.AutoStart, loaded.AutoStart);
                Assert.Equal(original.AllowExecutablePaste, loaded.AllowExecutablePaste);

                // 第二次保存走 File.Replace 路径
                loaded.Mode = BridgeModes.Receiver;
                loaded.JpegQuality = 77;
                store.Save(loaded);
                AppSettings reloaded = store.Load();
                Assert.Equal(BridgeModes.Receiver, reloaded.Mode);
                Assert.Equal(77, reloaded.JpegQuality);
                Assert.Equal(original.ReceiverHotkey, reloaded.ReceiverHotkey);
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
                Assert.True(partial.RestoreClipboardAfterPaste);
                Assert.Equal("auto", partial.ImageEncoding);
                Assert.Equal(0, partial.MaxImageDimension);
                Assert.Equal(10, partial.MaxAutoPackMegabytes);
                Assert.False(partial.ChunkingEnabled);
                Assert.Equal(300000, partial.ChunkPayloadChars);
                Assert.Equal(800, partial.ChunkIntervalMs);
                Assert.Equal("Ctrl+Alt+V", partial.ReceiverHotkey);
                Assert.False(partial.AllowExecutablePaste);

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
                ChunkPayloadChars = 1,
                ChunkIntervalMs = 999999,
                ReceiverHotkey = "   ",
                AutoPackFiles = false,
                AutoPackImages = false,
                ChunkingEnabled = true,
                RestoreClipboardAfterPaste = false,
                AutoStart = true,
                AllowExecutablePaste = true
            };

            AppSettings normalized = SettingsStore.Normalize(dirty);
            Assert.False(ReferenceEquals(dirty, normalized), "Normalize should return a new object");
            Assert.Equal(BridgeModes.Receiver, normalized.Mode);
            Assert.Equal("auto", normalized.ImageEncoding);
            Assert.Equal(40, normalized.JpegQuality);
            Assert.Equal(0, normalized.MaxImageDimension);
            Assert.Equal(1, normalized.MaxAutoPackMegabytes);
            Assert.Equal(10000, normalized.ChunkPayloadChars);
            Assert.Equal(5000, normalized.ChunkIntervalMs);
            Assert.Equal("Ctrl+Alt+V", normalized.ReceiverHotkey);
            Assert.False(normalized.AutoPackFiles);
            Assert.False(normalized.AutoPackImages);
            Assert.True(normalized.ChunkingEnabled);
            Assert.False(normalized.RestoreClipboardAfterPaste);
            Assert.True(normalized.AutoStart);
            Assert.True(normalized.AllowExecutablePaste);

            // 入参不被修改
            Assert.Equal("SENDER", dirty.Mode);
            Assert.Equal("GIF", dirty.ImageEncoding);
            Assert.Equal(5, dirty.JpegQuality);
            Assert.Equal(-3, dirty.MaxImageDimension);
            Assert.Equal(0, dirty.MaxAutoPackMegabytes);
            Assert.Equal(1, dirty.ChunkPayloadChars);
            Assert.Equal(999999, dirty.ChunkIntervalMs);
            Assert.Equal("   ", dirty.ReceiverHotkey);

            var high = new AppSettings
            {
                Mode = BridgeModes.Sender,
                ImageEncoding = "jpeg",
                JpegQuality = 1000,
                MaxImageDimension = 999999,
                MaxAutoPackMegabytes = 1000,
                ChunkPayloadChars = 99999999,
                ChunkIntervalMs = 99999999,
                ReceiverHotkey = " Alt+X "
            };
            AppSettings highNormalized = SettingsStore.Normalize(high);
            Assert.Equal(BridgeModes.Sender, highNormalized.Mode);
            Assert.Equal("jpeg", highNormalized.ImageEncoding);
            Assert.Equal(100, highNormalized.JpegQuality);
            Assert.Equal(16384, highNormalized.MaxImageDimension);
            Assert.Equal(100, highNormalized.MaxAutoPackMegabytes);
            Assert.Equal(5000000, highNormalized.ChunkPayloadChars);
            Assert.Equal(5000, highNormalized.ChunkIntervalMs);
            Assert.Equal("Alt+X", highNormalized.ReceiverHotkey);

            var atBounds = new AppSettings
            {
                Mode = BridgeModes.Receiver,
                ImageEncoding = "png",
                JpegQuality = 40,
                MaxImageDimension = 0,
                MaxAutoPackMegabytes = 1,
                ChunkPayloadChars = 10000,
                ChunkIntervalMs = 200,
                ReceiverHotkey = "Ctrl+Alt+V"
            };
            Assert.Equal(BridgeModes.Receiver, SettingsStore.Normalize(atBounds).Mode);
            Assert.Equal("png", SettingsStore.Normalize(atBounds).ImageEncoding);
            Assert.Equal(40, SettingsStore.Normalize(atBounds).JpegQuality);
            Assert.Equal(0, SettingsStore.Normalize(atBounds).MaxImageDimension);
            Assert.Equal(1, SettingsStore.Normalize(atBounds).MaxAutoPackMegabytes);
            Assert.Equal(10000, SettingsStore.Normalize(atBounds).ChunkPayloadChars);
            Assert.Equal(200, SettingsStore.Normalize(atBounds).ChunkIntervalMs);

            AppSettings fromNull = SettingsStore.Normalize(null);
            Assert.NotNull(fromNull);
            AssertDefaults(fromNull);

            Assert.Equal("sender", SettingsStore.Normalize(new AppSettings { Mode = "sender" }).Mode);
            Assert.Equal("jpeg", SettingsStore.Normalize(new AppSettings { ImageEncoding = "jpeg" }).ImageEncoding);
            Assert.Equal("Ctrl+Alt+V", SettingsStore.Normalize(new AppSettings { ReceiverHotkey = null }).ReceiverHotkey);
            Assert.Equal("Ctrl+Alt+V", SettingsStore.Normalize(new AppSettings { ReceiverHotkey = "" }).ReceiverHotkey);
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
                ChunkPayloadChars = 22222,
                ChunkIntervalMs = 444,
                ReceiverHotkey = "Win+Shift+A",
                RestoreClipboardAfterPaste = false,
                AutoStart = true,
                AllowExecutablePaste = true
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
            Assert.Equal(original.ChunkPayloadChars, clone.ChunkPayloadChars);
            Assert.Equal(original.ChunkIntervalMs, clone.ChunkIntervalMs);
            Assert.Equal(original.ReceiverHotkey, clone.ReceiverHotkey);
            Assert.Equal(original.RestoreClipboardAfterPaste, clone.RestoreClipboardAfterPaste);
            Assert.Equal(original.AutoStart, clone.AutoStart);
            Assert.Equal(original.AllowExecutablePaste, clone.AllowExecutablePaste);

            clone.Mode = BridgeModes.Receiver;
            clone.JpegQuality = 50;
            clone.AutoPackFiles = true;
            clone.ChunkingEnabled = false;
            clone.ReceiverHotkey = "Ctrl+Alt+X";
            clone.AllowExecutablePaste = false;

            Assert.Equal(BridgeModes.Sender, original.Mode);
            Assert.Equal(66, original.JpegQuality);
            Assert.False(original.AutoPackFiles);
            Assert.True(original.ChunkingEnabled);
            Assert.Equal("Win+Shift+A", original.ReceiverHotkey);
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
                    ChunkPayloadChars = -5,
                    ChunkIntervalMs = 0,
                    ReceiverHotkey = null
                };

                store.Save(dirty);
                Assert.True(File.Exists(path), "Save did not create parent directories/file");
                Assert.False(File.Exists(path + ".tmp"), "temp file left behind");

                // Save 不应修改入参
                Assert.Equal("bad", dirty.Mode);
                Assert.Null(dirty.ReceiverHotkey);
                Assert.Equal(-100, dirty.JpegQuality);

                AppSettings loaded = store.Load();
                Assert.Equal(BridgeModes.Receiver, loaded.Mode);
                Assert.Equal("auto", loaded.ImageEncoding);
                Assert.Equal(40, loaded.JpegQuality);
                Assert.Equal(0, loaded.MaxImageDimension);
                Assert.Equal(100, loaded.MaxAutoPackMegabytes);
                Assert.Equal(10000, loaded.ChunkPayloadChars);
                Assert.Equal(200, loaded.ChunkIntervalMs);
                Assert.Equal("Ctrl+Alt+V", loaded.ReceiverHotkey);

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
            Assert.Equal(10, settings.MaxAutoPackMegabytes);
            Assert.False(settings.ChunkingEnabled);
            Assert.Equal(300000, settings.ChunkPayloadChars);
            Assert.Equal(800, settings.ChunkIntervalMs);
            Assert.Equal("Ctrl+Alt+V", settings.ReceiverHotkey);
            Assert.True(settings.RestoreClipboardAfterPaste);
            Assert.False(settings.AutoStart);
            Assert.False(settings.AllowExecutablePaste);
        }
    }
}
