using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Text;

namespace ClipboardBridge.Core.Tests
{
    internal static class ArchiveTests
    {
        public static void PackAndExtractDirectory()
        {
            using (var source = new TempDirectory("arch-src"))
            using (var destination = new TempDirectory("arch-dst"))
            {
                string root = source.Combine("资料包");
                Directory.CreateDirectory(Path.Combine(root, "sub", "deep"));
                Directory.CreateDirectory(Path.Combine(root, "空目录"));
                TestUtil.WriteText(Path.Combine(root, "a.txt"), "hello 世界");
                byte[] binary = TestUtil.RandomBytes(70000, 3);
                TestUtil.WriteBytes(Path.Combine(root, "sub", "b.bin"), binary);
                TestUtil.WriteText(Path.Combine(root, "sub", "deep", "笔记 2024.md"), "# 标题\n内容");

                TransferPackage package = ArchiveHelper.PackPaths(new List<string> { root });
                Assert.Equal(TransferKind.Files, package.Kind);
                Assert.Equal("资料包", package.Name);
                Assert.NotNull(package.Payload);
                Assert.True(package.Payload.Length > 0, "zip payload is empty");

                IReadOnlyList<string> tops = ArchiveHelper.ExtractToDirectory(package.Payload, destination.FullPath);
                Assert.Equal(1, tops.Count);
                Assert.Equal(Path.Combine(destination.FullPath, "资料包"), tops[0]);
                Assert.True(Directory.Exists(tops[0]), "top-level directory missing");

                string fileA = Path.Combine(tops[0], "a.txt");
                Assert.Equal("hello 世界", File.ReadAllText(fileA, Encoding.UTF8));
                Assert.SequenceEqual(binary, File.ReadAllBytes(Path.Combine(tops[0], "sub", "b.bin")));
                Assert.True(Directory.Exists(Path.Combine(tops[0], "空目录")), "empty directory not preserved");
                Assert.True(File.Exists(Path.Combine(tops[0], "sub", "deep", "笔记 2024.md")), "unicode nested file missing");

                // 覆盖已存在文件
                File.WriteAllText(fileA, "stale", Encoding.UTF8);
                IReadOnlyList<string> topsAgain = ArchiveHelper.ExtractToDirectory(package.Payload, destination.FullPath);
                Assert.Equal(1, topsAgain.Count);
                Assert.Equal(tops[0], topsAgain[0]);
                Assert.Equal("hello 世界", File.ReadAllText(fileA, Encoding.UTF8), "existing file was not overwritten");
            }
        }

        public static void MultiTopLevelPackName()
        {
            using (var source = new TempDirectory("arch-multi"))
            using (var destination = new TempDirectory("arch-multi-dst"))
            {
                string f1 = source.Combine("file-one.txt");
                string f2 = source.Combine("文件 二.txt");
                string folder = source.Combine("folder");
                TestUtil.WriteText(f1, "one");
                TestUtil.WriteText(f2, "two");
                TestUtil.WriteText(Path.Combine(folder, "nested", "inner.txt"), "inner");

                TransferPackage package = ArchiveHelper.PackPaths(new List<string> { f1, f2, folder });
                Assert.Equal("3 项", package.Name);
                Assert.Equal(TransferKind.Files, package.Kind);

                IReadOnlyList<string> tops = ArchiveHelper.ExtractToDirectory(package.Payload, destination.FullPath);
                Assert.Equal(3, tops.Count);
                Assert.Equal(3, tops.Distinct(StringComparer.OrdinalIgnoreCase).Count(), "top-level paths must be deduplicated");
                foreach (string top in tops)
                {
                    Assert.True(File.Exists(top) || Directory.Exists(top), "top-level path does not exist: " + top);
                }

                Assert.Equal("one", File.ReadAllText(Path.Combine(destination.FullPath, "file-one.txt"), Encoding.UTF8));
                Assert.Equal("two", File.ReadAllText(Path.Combine(destination.FullPath, "文件 二.txt"), Encoding.UTF8));
                Assert.Equal("inner", File.ReadAllText(Path.Combine(destination.FullPath, "folder", "nested", "inner.txt"), Encoding.UTF8));
            }
        }

        public static void DuplicateTopLevelNamesAreRenamed()
        {
            using (var source = new TempDirectory("arch-dup"))
            using (var destination = new TempDirectory("arch-dup-dst"))
            {
                string dir1 = source.Combine("d1");
                string dir2 = source.Combine("d2");
                TestUtil.WriteText(Path.Combine(dir1, "same.txt"), "one");
                TestUtil.WriteText(Path.Combine(dir2, "same.txt"), "two");
                TestUtil.WriteText(Path.Combine(dir1, "dir", "inner.txt"), "d1");
                TestUtil.WriteText(Path.Combine(dir2, "dir", "inner.txt"), "d2");

                TransferPackage package = ArchiveHelper.PackPaths(new List<string>
                {
                    Path.Combine(dir1, "same.txt"),
                    Path.Combine(dir2, "same.txt"),
                    Path.Combine(dir1, "dir"),
                    Path.Combine(dir2, "dir")
                });

                Assert.Equal("4 项", package.Name);
                List<string> names = ZipEntryNames(package.Payload);
                Assert.True(names.Contains("same.txt"), "missing same.txt");
                Assert.True(names.Contains("same (2).txt"), "missing same (2).txt; entries: " + string.Join(",", names));
                Assert.True(names.Contains("dir/"), "missing dir/ entry");
                Assert.True(names.Contains("dir (2)/"), "missing dir (2)/ entry; entries: " + string.Join(",", names));
                Assert.True(names.Contains("dir/inner.txt"), "missing dir/inner.txt");
                Assert.True(names.Contains("dir (2)/inner.txt"), "missing dir (2)/inner.txt");

                IReadOnlyList<string> tops = ArchiveHelper.ExtractToDirectory(package.Payload, destination.FullPath);
                Assert.Equal(4, tops.Count);
                Assert.Equal("one", File.ReadAllText(Path.Combine(destination.FullPath, "same.txt"), Encoding.UTF8));
                Assert.Equal("two", File.ReadAllText(Path.Combine(destination.FullPath, "same (2).txt"), Encoding.UTF8));
                Assert.Equal("d1", File.ReadAllText(Path.Combine(destination.FullPath, "dir", "inner.txt"), Encoding.UTF8));
                Assert.Equal("d2", File.ReadAllText(Path.Combine(destination.FullPath, "dir (2)", "inner.txt"), Encoding.UTF8));
            }
        }

        public static void ExtractImpliedTopDirectoryAndEmptyZip()
        {
            using (var destination = new TempDirectory("arch-implied"))
            {
                byte[] zip = TestUtil.BuildZip(
                    ZipSpec.Text("folder/sub/file.txt", "x"),
                    ZipSpec.Text("root.txt", "y"));
                IReadOnlyList<string> tops = ArchiveHelper.ExtractToDirectory(zip, destination.FullPath);
                Assert.Equal(2, tops.Count);
                Assert.True(tops.Contains(Path.Combine(destination.FullPath, "folder")), "implied folder top-level missing");
                Assert.True(tops.Contains(Path.Combine(destination.FullPath, "root.txt")), "file top-level missing");
                Assert.True(Directory.Exists(Path.Combine(destination.FullPath, "folder")), "implied folder not created");
                Assert.Equal("x", File.ReadAllText(Path.Combine(destination.FullPath, "folder", "sub", "file.txt"), Encoding.UTF8));

                byte[] emptyZip = TestUtil.BuildZip();
                IReadOnlyList<string> emptyTops = ArchiveHelper.ExtractToDirectory(emptyZip, destination.Combine("empty-out"));
                Assert.Equal(0, emptyTops.Count);
                Assert.False(ArchiveHelper.ContainsExecutableEntries(emptyZip));
            }
        }

        public static void ZipSlipAndUnsafeEntriesAreRejected()
        {
            string[] evilNames =
            {
                "../evil.txt",
                "..\\evil.txt",
                "safe/../../evil.txt",
                "a/b/../../../evil.txt",
                "/abs.txt",
                "\\abs.txt",
                "C:/evil.txt",
                "C:\\evil.txt",
                "a/./../../evil.txt",
                ".. /evil.txt",
                "dir\\..\\..\\evil.txt",
                "evil.txt:stream",
                "CON",
                "dir/CON.txt",
                "a/.. /b.txt",
                "trailingdot."
            };

            using (var sandbox = new TempDirectory("arch-slip"))
            {
                string destination = sandbox.Combine("dest");
                foreach (string evilName in evilNames)
                {
                    byte[] zip = TestUtil.BuildZip(ZipSpec.Text(evilName, "bad"));
                    Assert.Throws<InvalidDataException>(
                        () => ArchiveHelper.ExtractToDirectory(zip, destination),
                        "zip-slip entry was not rejected: " + evilName);
                    Assert.False(File.Exists(sandbox.Combine("evil.txt")), "entry escaped the destination directory: " + evilName);
                }

                // 正常压缩包仍可解压
                byte[] goodZip = TestUtil.BuildZip(ZipSpec.Text("ok/file.txt", "ok"));
                IReadOnlyList<string> tops = ArchiveHelper.ExtractToDirectory(goodZip, destination);
                Assert.Equal(1, tops.Count);
                Assert.Equal("ok", File.ReadAllText(Path.Combine(destination, "ok", "file.txt"), Encoding.UTF8));
            }
        }

        public static void ExecutableEntriesDetection()
        {
            string[] riskyNames =
            {
                "tool.exe",
                "dir/NESTED/LINK.LNK",
                "docs/report.DOCM",
                "dir/script.js",
                "nested/page.hta",
                "evil.exe.",
                "run.BAT ",
                "x/msi.msi",
                "a.dll",
                "dir.vbs",
                "spreadsheet.XLSM",
                "slides.pptm"
            };

            foreach (string name in riskyNames)
            {
                byte[] zip = TestUtil.BuildZip(ZipSpec.Empty(name));
                Assert.True(ArchiveHelper.ContainsExecutableEntries(zip), "expected risky entry: " + name);
            }

            byte[] safeZip = TestUtil.BuildZip(
                ZipSpec.Text("notes.txt", "a"),
                ZipSpec.Text("folder/readme.md", "b"),
                ZipSpec.Text("data.json", "c"),
                ZipSpec.Text("archive.zip", "d"),
                ZipSpec.Text("image.jpg", "e"),
                ZipSpec.Text("very.long.name.txt", "f"),
                ZipSpec.Empty("folder/"));
            Assert.False(ArchiveHelper.ContainsExecutableEntries(safeZip), "safe archive flagged as risky");

            Assert.False(ArchiveHelper.ContainsExecutableEntries(TestUtil.BuildZip()));
            Assert.Throws<ArgumentNullException>(() => ArchiveHelper.ContainsExecutableEntries(null));
        }

        public static void ExecutablePathsDetection()
        {
            using (var temp = new TempDirectory("arch-exepaths"))
            {
                string safeDir = temp.Combine("safe");
                TestUtil.WriteText(Path.Combine(safeDir, "a.txt"), "a");
                TestUtil.WriteText(Path.Combine(safeDir, "sub", "b.md"), "b");
                Assert.False(ArchiveHelper.ContainsExecutablePaths(new[] { safeDir }), "safe directory flagged");
                Assert.False(ArchiveHelper.ContainsExecutablePaths(new string[0]));

                string badDir = temp.Combine("bad");
                TestUtil.WriteText(Path.Combine(badDir, "sub", "deep", "RUN.BAT"), "x");
                Assert.True(ArchiveHelper.ContainsExecutablePaths(new[] { badDir }), "nested .BAT not detected");
                Assert.True(ArchiveHelper.ContainsExecutablePaths(new[] { safeDir, badDir }), "bad directory in list not detected");
                Assert.True(ArchiveHelper.ContainsExecutablePaths(new[] { Path.Combine(badDir, "sub", "deep", "RUN.BAT") }));

                string ps1 = temp.Combine("script.PS1");
                TestUtil.WriteText(ps1, "x");
                Assert.True(ArchiveHelper.ContainsExecutablePaths(new[] { ps1 }), "ps1 not detected");
                Assert.True(ArchiveHelper.ContainsExecutablePaths(new[] { temp.Combine("x.Lnk") }), "nonexistent .Lnk path name not detected");

                string pdf = temp.Combine("doc.pdf");
                TestUtil.WriteText(pdf, "x");
                Assert.False(ArchiveHelper.ContainsExecutablePaths(new[] { pdf }), "pdf flagged as risky");

                Assert.Throws<ArgumentNullException>(() => ArchiveHelper.ContainsExecutablePaths(null));
            }
        }

        public static void TotalSizeBytesCalculation()
        {
            using (var temp = new TempDirectory("arch-size"))
            {
                string root = temp.Combine("sizes");
                string fa = Path.Combine(root, "a.bin");
                string fb = Path.Combine(root, "b.bin");
                string fc = Path.Combine(root, "sub", "c.bin");
                TestUtil.WriteBytes(fa, new byte[100]);
                TestUtil.WriteBytes(fb, new byte[250]);
                TestUtil.WriteBytes(fc, new byte[50]);
                string emptyDir = Path.Combine(root, "empty");
                Directory.CreateDirectory(emptyDir);

                Assert.Equal(100L, ArchiveHelper.GetTotalSizeBytes(new[] { fa }));
                Assert.Equal(400L, ArchiveHelper.GetTotalSizeBytes(new[] { root }));
                Assert.Equal(400L, ArchiveHelper.GetTotalSizeBytes(new[] { fa, fb, fc }));
                Assert.Equal(0L, ArchiveHelper.GetTotalSizeBytes(new[] { emptyDir }));
                Assert.Equal(400L, ArchiveHelper.GetTotalSizeBytes(new[] { root, emptyDir }));

                Assert.ThrowsAny(() => ArchiveHelper.GetTotalSizeBytes(new[] { temp.Combine("missing") }), "nonexistent path must throw");
                Assert.Throws<ArgumentNullException>(() => ArchiveHelper.GetTotalSizeBytes(null));
                Assert.ThrowsAny(() => ArchiveHelper.GetTotalSizeBytes(new[] { fa, "" }), "empty path must throw");
            }
        }

        public static void PackPathsValidationAndSingleFile()
        {
            using (var temp = new TempDirectory("arch-errors"))
            using (var destination = new TempDirectory("arch-errors-dst"))
            {
                Assert.Throws<ArgumentNullException>(() => ArchiveHelper.PackPaths(null));
                Assert.Throws<ArgumentException>(() => ArchiveHelper.PackPaths(new List<string>()));
                Assert.ThrowsAny(() => ArchiveHelper.PackPaths(new List<string> { temp.Combine("nope.txt") }));

                string file = temp.Combine("single.txt");
                TestUtil.WriteText(file, "single content");
                TransferPackage package = ArchiveHelper.PackPaths(new List<string> { file });
                Assert.Equal(TransferKind.Files, package.Kind);
                Assert.Equal("single.txt", package.Name);

                IReadOnlyList<string> tops = ArchiveHelper.ExtractToDirectory(package.Payload, destination.FullPath);
                Assert.Equal(1, tops.Count);
                Assert.Equal(Path.Combine(destination.FullPath, "single.txt"), tops[0]);
                Assert.Equal("single content", File.ReadAllText(tops[0], Encoding.UTF8));
            }
        }

        public static void RiskyExtensionsContract()
        {
            string[] expected =
            {
                ".exe", ".scr", ".com", ".pif", ".bat", ".cmd", ".ps1", ".psm1",
                ".vbs", ".vbe", ".js", ".jse", ".wsf", ".wsh", ".msi", ".msp", ".msu",
                ".lnk", ".hta", ".jar", ".reg", ".dll", ".cpl", ".scf", ".inf", ".url",
                ".docm", ".xlsm", ".pptm"
            };

            Assert.Equal(expected.Length, ArchiveHelper.RiskyExtensions.Count);
            foreach (string extension in expected)
            {
                Assert.True(ArchiveHelper.RiskyExtensions.Contains(extension), "missing risky extension: " + extension);
            }

            Assert.False(ArchiveHelper.RiskyExtensions.Contains(".txt"));
            Assert.False(ArchiveHelper.RiskyExtensions.Contains(".zip"));
        }

        private static List<string> ZipEntryNames(byte[] zipBytes)
        {
            var names = new List<string>();
            using (var input = new MemoryStream(zipBytes, false))
            using (var zip = new ZipArchive(input, ZipArchiveMode.Read))
            {
                foreach (ZipArchiveEntry entry in zip.Entries)
                {
                    names.Add(entry.FullName);
                }
            }

            return names;
        }
    }
}
