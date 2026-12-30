using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Imaging;
using System.IO;
using System.Linq;
using System.Text;
using System.Windows.Forms;
using ClipboardBridge.App;
using ClipboardBridge.Core;

namespace ClipboardBridge.QA
{
    /// <summary>接收端验收：假剪贴板 + 假输入 + ReceiverEngine，覆盖落盘、注入等待、恢复与安全拦截。</summary>
    internal static class ReceiverTests
    {
        private static CompletedTransfer FeedText(ReceiverHarness h, string message, out string envelope)
        {
            var package = new TransferPackage { Kind = TransferKind.Text, Name = "", Payload = Encoding.UTF8.GetBytes(message) };
            List<string> parts = EnvelopeCodec.EncodeParts(package, 0);
            h.Engine.HandleEnvelopeText(parts[0]);
            envelope = parts[0];
            return h.Engine.Latest;
        }


        // 7. 多块文件

        public static void FilesMultiChunkOutOfOrderDuplicateMissing()
        {
            using (var h = new ReceiverHarness())
            {
                string root = Fixtures.Unique("recv-files");
                string folder = Path.Combine(root, "资料 目录");
                byte[] a = Fixtures.Random(25000, 61);
                byte[] b = Fixtures.Utf8("接收端 Unicode 内容：你好 🌏");
                Fixtures.Write(Path.Combine(folder, "子目录", "数据 一.bin"), a);
                Fixtures.Write(Path.Combine(folder, "说明 文本.txt"), b);

                TransferPackage package = ArchiveHelper.PackPaths(new List<string> { folder });
                Check.Equal("资料 目录", package.Name, "夹具包名应为文件夹名");
                List<string> parts = EnvelopeCodec.EncodeParts(package, 10000);
                Check.True(parts.Count >= 3, "测试夹具应至少 3 块（实际 " + parts.Count + "）");

                EnvelopePart firstPart = EnvelopeTools.ParsePart(parts[0]);
                string id = firstPart.Id;
                string stage = Path.Combine(BridgePaths.ReceivedDirectory, id);
                int last = parts.Count - 1;

                // 乱序 + 重复 + 缺块（缺 P=2，即 parts[1]）。
                h.Engine.HandleEnvelopeText(parts[last]);
                h.Engine.HandleEnvelopeText(parts[0]);
                h.Engine.HandleEnvelopeText(parts[0]);
                for (int i = last - 1; i >= 2; i--)
                {
                    h.Engine.HandleEnvelopeText(parts[i]);
                }

                Check.False(h.Engine.HasCompleted, "缺块时不应产生 CompletedTransfer");
                Check.Equal(0, h.Engine.RecentTransfers.Count, "缺块时不应有接收记录");
                Check.Equal(0, h.Balloons.Count, "未完成时不应弹出完成气泡（进度通过进度小窗展示）");
                Check.Equal(0, h.Clip.WriteCount, "未完成时不应写剪贴板");
                ReceiveProgressInfo lastProgress = h.Progress.LastOrDefault(x => x != null);
                Check.NotNull(lastProgress, "收到块后应推送接收进度");
                Check.Equal(parts.Count - 1, lastProgress.ReceivedParts, "进度应显示已收 N-1 块（重复块忽略）");
                Check.Equal(parts.Count, lastProgress.TotalParts, "进度应显示总块数");
                Check.False(lastProgress.Stalled, "刚收到块不应标记停滞");
                Check.True(lastProgress.MissingText.Contains("2"), "缺块应为第 2 块（实际：" + lastProgress.MissingText + "）");
                Check.False(Directory.Exists(stage), "未完成时不应创建接收目录");

                // 补上缺失块。
                h.Engine.HandleEnvelopeText(parts[1]);

                Check.True(h.Engine.HasCompleted, "补齐所有块后应产生 CompletedTransfer");
                Check.Equal(1, h.Engine.RecentTransfers.Count, "应只有一条接收记录");
                CompletedTransfer t = h.Engine.Latest;
                Check.NotNull(t, "Latest 不应为 null");
                Check.Equal(id, t.Id, "Id 应为信封 Id");
                Check.Equal(TransferKind.Files, t.Kind, "Kind 应为 Files");
                Check.Equal("资料 目录", t.Name, "Name 应为包名");
                Check.Equal(stage, t.StageDirectory, "StageDirectory 应为 Received\\<Id>");
                Check.Equal(parts[1], t.EnvelopeText, "EnvelopeText 应为补齐时当前剪贴板的信封原文");
                Check.Equal(1, t.TopLevelPaths.Count, "顶层路径应只有该文件夹");
                Check.Equal(Path.GetFullPath(Path.Combine(stage, "资料 目录")), Path.GetFullPath(t.TopLevelPaths[0]), "顶层路径应为 <Stage>\\资料 目录");
                Check.Equal((long)(a.Length + b.Length), t.SizeBytes, "SizeBytes 应为还原文件总大小");
                Check.False(t.ContainsExecutable, "普通文件不应标记可执行");
                Check.True((DateTime.UtcNow - t.CompletedAtUtc).TotalMinutes < 1, "CompletedAtUtc 应为刚刚（UTC）");

                Check.Equal(1, CountBalloons(h, "已收到"), "完成应只气泡一次");
                Check.Contains("已收到", h.LastBalloon.Text, "完成气泡应提示已收到");
                Check.Contains("资料 目录", h.LastBalloon.Text, "完成气泡应含名称");
                Check.Contains("剪贴板已还原", h.LastBalloon.Text, "完成气泡应说明剪贴板已还原");
                Check.Contains("直接 Ctrl+V", h.LastBalloon.Text, "完成气泡应提示直接 Ctrl+V");
                Check.Equal(ToolTipIcon.Info, h.LastBalloon.Icon, "完成气泡图标应为 Info");
                Check.True(h.Clip.HasFileDropList, "文件包完成即自动把 FileDrop 写回剪贴板");
                Check.SequenceEqual(t.TopLevelPaths, h.Clip.FilePathsSnapshot, "FileDrop 应指向接收目录中的顶层文件/文件夹");
                Check.Equal(h.Clip.Sequence, h.Access.LastOwnSequence, "自动还原写入应更新 LastOwnSequence");
                Check.Null(h.Progress.Last(), "完成后进度回调应收到 null（收起小窗）");

                Check.SequenceEqual(a, File.ReadAllBytes(Path.Combine(stage, "资料 目录", "子目录", "数据 一.bin")), "嵌套随机文件应正确落盘");
                Check.SequenceEqual(b, File.ReadAllBytes(Path.Combine(stage, "资料 目录", "说明 文本.txt")), "嵌套 Unicode 文本应正确落盘");

                // 重复完整信封 / 重复块：静默忽略，不重复落盘/气泡。
                DateTime mtime = File.GetLastWriteTimeUtc(Path.Combine(stage, "资料 目录", "说明 文本.txt"));
                foreach (string part in parts)
                {
                    h.Engine.HandleEnvelopeText(part);
                }

                h.Engine.HandleEnvelopeText(parts[1]);
                Check.Equal(1, h.Engine.RecentTransfers.Count, "重复完整信封不应新增接收记录");
                int receivedBalloons = CountBalloons(h, "已收到");
                h.Engine.HandleEnvelopeText(parts[0]);
                h.Engine.HandleEnvelopeText(parts[1]);
                Check.Equal(receivedBalloons, CountBalloons(h, "已收到"), "重复块/重复完整信封不应新增完成气泡");
                Check.Equal(id, h.Engine.Latest.Id, "Latest 应保持不变");
                Check.Equal(mtime, File.GetLastWriteTimeUtc(Path.Combine(stage, "资料 目录", "说明 文本.txt")), "重复完整信封不应重写文件");
            }
        }

        private static int CountBalloons(ReceiverHarness h, string needle)
        {
            return h.Balloons.Count(b => b.Text != null && b.Text.Contains(needle));
        }

        public static void SinglePartEnvelopeCompletesImmediately()
        {
            using (var h = new ReceiverHarness())
            {
                byte[] zip = EnvelopeTools.MakeZip(("a.txt", Fixtures.Utf8("alpha")), ("dir/b.txt", Fixtures.Utf8("beta")));
                var package = new TransferPackage { Kind = TransferKind.Files, Name = "2 项", Payload = zip };
                string envelope = h.Feed(package);
                CompletedTransfer t = h.Engine.Latest;
                Check.NotNull(t, "单块文件包应立即完成");
                Check.Equal("2 项", t.Name, "名称应来自信封");
                Check.Equal(1, h.Balloons.Count, "应气泡一次");
                Check.SequenceEqual(zip, package.Payload, "EncodeParts 不应修改 package.Payload");
                Check.True(File.Exists(Path.Combine(t.StageDirectory, "a.txt")), "顶层文件应落盘");
                Check.True(File.Exists(Path.Combine(t.StageDirectory, "dir", "b.txt")), "嵌套文件应落盘");
                Check.Equal(Path.GetFullPath(Path.Combine(t.StageDirectory, "a.txt")) + "|" + Path.GetFullPath(Path.Combine(t.StageDirectory, "dir")),
                    Path.GetFullPath(t.TopLevelPaths[0]) + "|" + Path.GetFullPath(t.TopLevelPaths[1]), "顶层路径顺序应与 zip 条目一致");
            }
        }


        // 8. 图片

        public static void ImageNamesAreSanitizedAndPasteRestores()
        {
            using (var h = new ReceiverHarness())
            {
                byte[] png;
                using (Bitmap bitmap = Images.Transparent(12, 10))
                {
                    png = Images.ToPng(bitmap);
                }

                var cases = new[]
                {
                    new { Name = @"..\..\evil.png", Expected = "evil.png" },
                    new { Name = "../../evil2.png", Expected = "evil2.png" },
                    new { Name = @"sub\dir\evil3.png", Expected = "evil3.png" },
                    new { Name = "CON.png", Expected = "_CON.png" },
                    new { Name = "nul", Expected = "_nul.png" },
                    // ':' 被 Path.GetFileName 当作卷分隔符（与真实实现一致）→ 取 ':' 之后部分，再清掉 * ?。
                    new { Name = "a:b*c?.png", Expected = "bc.png" },
                    new { Name = "   ", Expected = "image.png" },
                    new { Name = "", Expected = "image.png" },
                    new { Name = "noext", Expected = "noext.png" },
                    new { Name = "截图 名称 (1).png", Expected = "截图 名称 (1).png" },
                    new { Name = "trailing. . .", Expected = "trailing.png" },
                    new { Name = "com1.log", Expected = "_com1.log" }
                };

                string lastEnvelope = null;
                foreach (var c in cases)
                {
                    var package = new TransferPackage { Kind = TransferKind.Image, Name = c.Name, Payload = png };
                    List<string> parts = EnvelopeCodec.EncodeParts(package, 0);
                    string id = EnvelopeTools.ParsePart(parts[0]).Id;
                    h.Engine.HandleEnvelopeText(parts[0]);

                    CompletedTransfer t = h.Engine.Latest;
                    Check.NotNull(t, "图片信封 '" + c.Name + "' 应完成");
                    string expectedStage = Path.Combine(BridgePaths.ReceivedDirectory, id);
                    Check.Equal(expectedStage, t.StageDirectory, "StageDirectory 应为 Received\\<Id>");
                    Check.Equal(TransferKind.Image, t.Kind, "Kind 应为 Image");
                    Check.Equal(c.Expected, t.Name, "名称清理结果（输入 '" + c.Name + "'）");
                    Check.Equal(1, t.TopLevelPaths.Count, "图片应只有一个顶层路径");
                    Check.Equal(c.Expected, Path.GetFileName(t.TopLevelPaths[0]), "顶层文件名应为清理后的名称");
                    string expectedPath = Path.Combine(expectedStage, c.Expected);
                    Check.Equal(Path.GetFullPath(expectedPath), Path.GetFullPath(t.TopLevelPaths[0]), "落盘路径应在 stage 目录内");
                    Check.True(File.Exists(expectedPath), "图片文件应存在: " + expectedPath);
                    Check.SequenceEqual(png, File.ReadAllBytes(expectedPath), "图片文件内容应与信封载荷一致");
                    Check.Equal((long)png.Length, t.SizeBytes, "SizeBytes 应为图片字节数");
                    Check.False(File.Exists(Path.Combine(QaEnv.DataDir, "evil.png")), "不应把文件写到 Received 之外");
                    Check.False(File.Exists(Path.Combine(BridgePaths.ReceivedDirectory, "evil.png")), "不应把文件写到 Received 根目录");
                    Check.False(Directory.Exists(Path.Combine(QaEnv.DataDir, "..", "evil.png")), "不应逃出数据目录");
                    lastEnvelope = parts[0];
                }

                Check.Equal(10, h.Engine.RecentTransfers.Count, "最近接收队列最多保留 10 个");

                // 默认设置：每次完成即把原生图片写回剪贴板（最近一张），不留下信封文本。
                Check.Null(h.Clip.TextSnapshot, "写入图像时不应同时留下信封文本");
                Check.True(h.Clip.HasImage, "接收完成后剪贴板应是图像");
                using (Bitmap pasted = h.Clip.ImageSnapshot())
                {
                    Check.Equal(12, pasted.Width, "写回剪贴板的图像宽度应一致");
                    Check.Equal(10, pasted.Height, "写回剪贴板的图像高度应一致");
                    Check.Equal(0, (int)pasted.GetPixel(11, 0).A, "写回图像应保留透明通道");
                }

                Check.Equal(1, h.Clip.FilePathsSnapshot.Length, "图片应同时附带文件（供资源管理器/Word 等按文件粘贴）");
                Check.Equal(10, h.Engine.RecentTransfers.Count, "最近接收队列最多保留 10 条（12 张图片只留最近 10 条）");
                Check.Equal("_com1.log", h.Engine.Latest.Name, "Latest 应是最后完成的那一张图片");

                // 关闭自动写回后手动“粘贴最近接收”：把图像写入剪贴板。
                h.Settings.AutoRestoreOnReceive = false;
                h.Clip.SetExternalText(lastEnvelope);
                h.Balloons.Clear();
                h.Engine.PasteLatest();
                Check.True(h.Clip.HasImage, "PasteLatest 应把最近接收的图像写回剪贴板");
                Check.Null(h.Clip.TextSnapshot, "重新写回图像时不应留下信封文本");
                using (Bitmap pastedAgain = h.Clip.ImageSnapshot())
                {
                    Check.Equal(12, pastedAgain.Width, "重新写回的图像宽度应一致");
                    Check.Equal(10, pastedAgain.Height, "重新写回的图像高度应一致");
                }

                Check.Equal(h.Clip.Sequence, h.Access.LastOwnSequence, "写回后 LastOwnSequence 应为当前序列号");
                Check.False(h.Balloons.Any(b => b.Text.Contains("失败")), "正常路径不应弹失败气泡");
                Check.False(Directory.Exists(Path.Combine(BridgePaths.ReceivedDirectory, "evil.png")), "不应把文件写到 Received 根目录");
            }
        }

        // 9. 文本
        // ------------------------------------------------------------------
        public static void TextEnvelopeUtf8AndInvalidUtf8()
        {
            using (var h = new ReceiverHarness())
            {
                string message = "你好，世界！🌏 café — emoji: 👩‍👩‍👧‍👦";
                string envelope;
                CompletedTransfer t = FeedText(h, message, out envelope);
                Check.NotNull(t, "文本信封应完成");
                Check.Equal(TransferKind.Text, t.Kind, "Kind 应为 Text");
                Check.Equal(message, t.TextContent, "UTF-8 中文/emoji 应无损还原");
                Check.Null(t.StageDirectory, "文本不落盘（StageDirectory 应为 null）");
                Check.Equal(0, t.TopLevelPaths.Count, "文本不应有顶层路径");
                Check.False(t.ContainsExecutable, "文本不应标记可执行");
                Check.False(Directory.Exists(Path.Combine(BridgePaths.ReceivedDirectory, t.Id)), "文本不应创建接收目录");
                Check.Equal((long)Encoding.UTF8.GetByteCount(message), t.SizeBytes, "SizeBytes 应为 UTF-8 字节数");
                Check.Equal(1, h.Balloons.Count, "文本完成应气泡一次");
                Check.Contains("已收到文本", h.Balloons[0].Text, "文本完成气泡文案");
                Check.Contains("直接 Ctrl+V", h.Balloons[0].Text, "完成气泡应提示直接 Ctrl+V");
                Check.False(h.Balloons[0].Text.Contains("按 "), "完成气泡不应再提示热键");
                Check.True(h.Clip.LastWrite != null, "默认应已把原生内容写回剪贴板");
                Check.Equal("UnicodeText", h.Clip.LastWrite.Kind == "Text" ? "Text" : (h.Clip.LastWrite.Formats.Contains("UnicodeText") ? "UnicodeText" : h.Clip.LastWrite.Kind), "文本应写成 UnicodeText");

                // 再次通过“粘贴最近接收”重写：文本相同、不新增记录。
                Check.Equal(message, h.Clip.TextSnapshot, "默认应已自动写回原文（或剪贴板为同一信封文本时由引擎还原）");
                h.Engine.PasteLatest();
                Check.Equal(message, h.Clip.TextSnapshot, "重新写回应还原同一文本");
                Check.True(h.Clip.LastWrite.Formats.Contains("UnicodeText"), "写入格式应含 UnicodeText");
                Check.Equal(h.Clip.Sequence, h.Access.LastOwnSequence, "写回后 LastOwnSequence 应更新");
                Check.Equal(1, h.Engine.RecentTransfers.Count, "重复写回不应新增接收记录");
                Check.Equal(t.Id, h.Engine.Latest.Id, "Latest 应保持不变");

                // 非法 UTF-8：替换字符，不崩。
                byte[] invalid = { 0x41, 0xFF, 0xFE, 0x42 };
                h.Feed(new TransferPackage { Kind = TransferKind.Text, Name = null, Payload = invalid });
                CompletedTransfer t2 = h.Engine.Latest;
                Check.Equal(TransferKind.Text, t2.Kind, "非法 UTF-8 文本包仍应完成");
                Check.StartsWith("A", t2.TextContent, "非法 UTF-8 应可解码前缀");
                Check.EndsWith("B", t2.TextContent, "非法 UTF-8 应可解码后缀");
                Check.Contains("\uFFFD", t2.TextContent, "非法 UTF-8 应使用替换字符");
                Check.Equal("文本", t2.Name, "空名称文本的展示名应回退为 '文本'");
            }
        }

        // ------------------------------------------------------------------
        // 10. 可执行文件拦截
        // ------------------------------------------------------------------
        public static void ExecutablePackagesAreNotAutoRestoredByDefault()
        {
            using (var h = new ReceiverHarness())
            {
                byte[] zip = EnvelopeTools.MakeZip(
                    ("EVIL.EXE", Fixtures.Utf8("MZ fake")),
                    ("nested/Sub/Evil.Lnk", Fixtures.Utf8("lnk")),
                    ("docs/readme.txt", Fixtures.Utf8("readme")),
                    ("macros/Report.DOCM", Fixtures.Utf8("docm")));
                Check.True(ArchiveHelper.ContainsExecutableEntries(zip), "夹具 zip 应被识别为含可执行文件");

                // 默认 AllowExecutablePaste=false：照常落盘保存，但不写回剪贴板、气泡提示。
                h.Settings.AllowExecutablePaste = false;
                string envelope = h.Feed(new TransferPackage { Kind = TransferKind.Files, Name = "混合包", Payload = zip });
                CompletedTransfer t = h.Engine.Latest;
                Check.NotNull(t, "含可执行文件的包应照常落盘并保存记录");
                Check.Equal(TransferKind.Files, t.Kind, "Kind 应为 Files");
                Check.True(t.ContainsExecutable, "ContainsExecutable 应为 true");
                Check.True(File.Exists(Path.Combine(t.StageDirectory, "EVIL.EXE")), "EXE 应已解压到接收目录");
                Check.True(File.Exists(Path.Combine(t.StageDirectory, "nested", "Sub", "Evil.Lnk")), "嵌套 lnk 应已解压");
                Check.True(File.Exists(Path.Combine(t.StageDirectory, "macros", "Report.DOCM")), "docm 应已解压");
                Check.Equal(4, t.TopLevelPaths.Count, "顶层路径应为 4 个");

                Check.Equal(0, h.Clip.WriteCount, "默认设置下含可执行文件不应写回剪贴板");
                Check.False(h.Clip.HasFileDropList, "默认设置下不应设置 FileDrop");
                Check.Contains("已收到 混合包", h.LastBalloon.Text, "完成气泡应提示已收到");
                Check.Contains("含可执行文件", h.LastBalloon.Text, "拦截气泡应说明含可执行文件");
                Check.Contains("已保存到接收目录", h.LastBalloon.Text, "拦截气泡应说明已保存到接收目录");
                Check.Contains("未写入剪贴板", h.LastBalloon.Text, "拦截气泡应说明未写入剪贴板");

                // 关闭自动写回时重新写回：给出同样的拦截提示，不写剪贴板。
                h.Settings.AutoRestoreOnReceive = false;
                h.Balloons.Clear();
                h.Engine.PasteLatest();
                Check.Equal(0, h.Clip.WriteCount, "未允许时手动写回也不应写剪贴板");
                Check.Equal(1, h.Balloons.Count, "拦截应气泡一次");
                Check.Contains("含可执行文件", h.Balloons[0].Text, "拦截气泡应说明含可执行文件");
                Check.Equal(ToolTipIcon.Warning, h.Balloons[0].Icon, "拦截气泡图标应为 Warning");

                // AllowExecutablePaste=true：允许写回 FileDrop。
                h.Settings.AllowExecutablePaste = true;
                h.Engine.PasteLatest();
                Check.Equal(1, h.Clip.WriteCount, "允许后应写入剪贴板一次");
                Check.True(h.Clip.HasFileDropList, "允许后剪贴板应含 FileDrop");
                Check.SequenceEqual(t.TopLevelPaths, h.Clip.FilePathsSnapshot, "FileDrop 应为顶层还原路径");
                h.Settings.AllowExecutablePaste = false;

                // 不含风险扩展名的包：默认设置下完成即写回。
                byte[] png;
                using (Bitmap bitmap = Images.Opaque(6, 6))
                {
                    png = Images.ToPng(bitmap);
                }

                byte[] safeZip = EnvelopeTools.MakeZip(
                    ("readme.txt", Fixtures.Utf8("readme")),
                    ("data/info.json", Fixtures.Utf8("{}")),
                    ("pics/photo.png", png),
                    ("report.docx", Fixtures.Utf8("docx")));
                Check.False(ArchiveHelper.ContainsExecutableEntries(safeZip), "安全包不应命中风险扩展名");

                h.Settings.AutoRestoreOnReceive = true;
                h.Settings.AllowExecutablePaste = false;
                h.Balloons.Clear();
                h.Feed(new TransferPackage { Kind = TransferKind.Files, Name = "安全包", Payload = safeZip });
                CompletedTransfer safe = h.Engine.Latest;
                Check.False(safe.ContainsExecutable, "安全包 ContainsExecutable 应为 false");
                Check.True(h.Clip.HasFileDropList, "安全包应在接收完成时直接写入 FileDrop");
                Check.SequenceEqual(safe.TopLevelPaths, h.Clip.FilePathsSnapshot, "安全包 FileDrop 应为顶层还原路径");
                Check.False(h.Balloons.Any(b => b.Text.Contains("含可执行文件")), "安全包不应出现可执行文件拦截提示");
                Check.Contains("剪贴板已还原", h.LastBalloon.Text, "安全包完成气泡应说明剪贴板已还原");
            }
        }
        // ------------------------------------------------------------------
        // 8c. 图片 → 文本输入框：提示 + 不把原始信封放回剪贴板
        // ------------------------------------------------------------------
        // ------------------------------------------------------------------
        // 9. 文本
        // ------------------------------------------------------------------
        // ------------------------------------------------------------------
        // 10. 可执行文件拦截
        // ------------------------------------------------------------------
        public static void RiskyNamesWithTrailingDotOrSpace()
        {
            string[] names = { "evil.exe.", "evil.exe ", "nested/dir/Evil.Lnk.", "sub/run.bat .", "MACRO.DOCM. " };
            foreach (string name in names)
            {
                byte[] zip = EnvelopeTools.MakeZip((name, Fixtures.Utf8("x")));
                Check.True(ArchiveHelper.ContainsExecutableEntries(zip), "ContainsExecutableEntries 应识别风险名 '" + name + "'");

                using (var h = new ReceiverHarness())
                {
                    string envelope = h.Feed(new TransferPackage { Kind = TransferKind.Files, Name = "尾部绕过", Payload = zip });
                    string id = EnvelopeTools.ParsePart(envelope).Id;

                    // 当前实现：ExtractToDirectory 的防绕过规则直接整体拒绝带尾随点/空格的条目，
                    // 比“落盘但禁止粘贴”更严格——因此不会出现 CompletedTransfer，也不会有可粘贴内容。
                    Check.False(h.Engine.HasCompleted, "带尾随点/空格的条目应在解压阶段被整体拒绝（'" + name + "'）");
                    Check.True(h.Balloons.Count >= 1, "应气泡提示（'" + name + "'）");
                    Check.Contains("接收失败", h.LastBalloon.Text, "拒绝气泡应为接收失败（'" + name + "'）");
                    Check.False(Directory.Exists(Path.Combine(BridgePaths.ReceivedDirectory, id)), "不应残留接收目录");
                    Check.False(File.Exists(Path.Combine(BridgePaths.ReceivedDirectory, "evil.exe")), "不应在 Received 根目录留下任何文件");

                    h.Clip.SetExternalText(envelope);
                    int writes = h.Clip.WriteCount;
                    h.Balloons.Clear();
                    h.Engine.PasteLatest();
                    Check.Equal(writes, h.Clip.WriteCount, "无可用接收时不应写剪贴板");
                    Check.Contains("还没有收到可还原的外网数据", h.LastBalloon.Text, "应提示无接收");
                }
            }
        }

        // ------------------------------------------------------------------
        // 11. 注入等待逻辑
        public static void PasteWithoutReceiptAndLatestSelection()
        {
            using (var h = new ReceiverHarness())
            {
                Check.False(h.Engine.HasCompleted, "初始不应有已完成接收");
                Check.Null(h.Engine.Latest, "初始 Latest 应为 null");

                h.Engine.PasteLatest();

                Check.Equal(1, h.Balloons.Count, "无接收时应气泡一次");
                Check.Contains("还没有收到可还原的外网数据", h.Balloons[0].Text, "无接收气泡文案");
                Check.Equal(0, h.Clip.WriteCount, "无接收时不应写剪贴板");

                for (int i = 0; i < 12; i++)
                {
                    h.Feed(new TransferPackage { Kind = TransferKind.Text, Name = "", Payload = Encoding.UTF8.GetBytes("消息-" + i) });
                    Check.Equal("消息-" + i, h.Engine.Latest.TextContent, "Latest 应为最近完成的第 " + i + " 条");
                }

                Check.Equal(10, h.Engine.RecentTransfers.Count, "最近接收最多保留 10 条");
                Check.Equal("消息-2", h.Engine.RecentTransfers[0].TextContent, "应保留最新的 10 条（从 消息-2 开始）");
                Check.Equal("消息-11", h.Engine.Latest.TextContent, "Latest 应为 消息-11");

                h.Balloons.Clear();
                h.Engine.PasteLatest();
                Check.Equal("消息-11", h.Clip.TextSnapshot, "PasteLatest 应使用最近完成的 transfer");
                Check.Equal(h.Clip.Sequence, h.Access.LastOwnSequence, "手动写回应记录为自有写入");
                Check.Equal(1, h.Balloons.Count, "手动写回应气泡一次");
                Check.Contains("已写回剪贴板", h.Balloons[0].Text, "手动写回气泡文案");
            }
        }

        public static void SenderModeIgnoresPasteLatest()
        {
            using (var h = new ReceiverHarness())
            {
                string envelope;
                FeedText(h, "已有接收", out envelope);
                h.Settings.Mode = BridgeModes.Sender;
                h.Balloons.Clear();
                int writes = h.Clip.WriteCount;

                h.Engine.PasteLatest();

                Check.Equal(writes, h.Clip.WriteCount, "发送端模式下 PasteLatest 不应写剪贴板");
                Check.Equal(0, h.Balloons.Count, "发送端模式下 PasteLatest 不应气泡");
                Check.True(h.Engine.HasCompleted, "切到发送端不应清理最近接收记录");

                // 重新切回接收端后可继续使用。
                h.Settings.Mode = BridgeModes.Receiver;
                h.Clip.SetExternalText(envelope);
                h.Engine.PasteLatest();
                Check.Equal("已有接收", h.Clip.TextSnapshot, "切回接收端后应可粘贴");
            }
        }

        // ------------------------------------------------------------------
        // 损坏信封 / 容错
        // ------------------------------------------------------------------
        public static void CorruptAndNonEnvelopeTextIsHandledSafely()
        {
            using (var h = new ReceiverHarness())
            {
                Check.DoesNotThrow(() => h.Engine.HandleEnvelopeText("普通文本"), "非信封文本不应抛");
                Check.DoesNotThrow(() => h.Engine.HandleEnvelopeText(null), "null 不应抛");
                Check.Equal(0, h.Balloons.Count, "非信封文本不应气泡");
                Check.False(h.Engine.HasCompleted, "非信封文本不应产生接收");

                h.Engine.HandleEnvelopeText("@@XCB1|完全损坏的信封");
                Check.Equal(1, h.Balloons.Count, "损坏信封应气泡一次");
                Check.Contains("信封损坏或通道截断", h.Balloons[0].Text, "损坏信封气泡文案");
                Check.Equal(ToolTipIcon.Warning, h.Balloons[0].Icon, "损坏信封气泡应为 Warning");
                Check.False(h.Engine.HasCompleted, "损坏信封不应产生接收");

                // 合法格式但被截断。
                string valid = EnvelopeCodec.EncodeParts(
                    new TransferPackage { Kind = TransferKind.Text, Name = "", Payload = Encoding.UTF8.GetBytes("完整内容") }, 0)[0];
                h.Engine.HandleEnvelopeText(valid.Substring(0, valid.Length / 2));
                Check.False(h.Engine.HasCompleted, "截断信封不应产生接收");
                Check.True(h.Balloons.Count >= 2, "截断信封应有提示");
                Check.True(h.LastBalloon.Text.Contains("信封损坏") || h.LastBalloon.Text.Contains("信封处理失败"), "截断信封提示文案");

                // 篡改 SM（格式合法、哈希错误）：Finalize 失败、会话移除、气泡提示。
                int smStart = valid.IndexOf("|SM=", StringComparison.Ordinal) + 4;
                char[] chars = valid.ToCharArray();
                for (int i = 0; i < 64; i++)
                {
                    chars[smStart + i] = '0';
                }

                string tampered = new string(chars);
                Check.NotEqual(valid, tampered, "篡改后的信封应与原文不同");
                int balloonsBefore = h.Balloons.Count;
                h.Engine.HandleEnvelopeText(tampered);
                Check.False(h.Engine.HasCompleted, "SHA-256 不匹配的信封不应完成");
                Check.Equal(balloonsBefore + 1, h.Balloons.Count, "哈希失败应气泡一次");
                Check.Contains("信封损坏或通道截断", h.LastBalloon.Text, "哈希失败气泡文案");
                Check.Equal(0, h.Engine.RecentTransfers.Count, "损坏信封不应产生接收记录");

                // 会话已被移除：重新喂入原始合法信封应成功。
                h.Engine.HandleEnvelopeText(valid);
                Check.True(h.Engine.HasCompleted, "重新喂入原始合法信封应完成");
                Check.Equal("完整内容", h.Engine.Latest.TextContent, "文本内容应正确");

                // 同一 Id 的重复完整信封：静默忽略。
                int balloonsAfterComplete = h.Balloons.Count;
                h.Engine.HandleEnvelopeText(valid);
                Check.Equal(1, h.Engine.RecentTransfers.Count, "重复完整信封不应新增记录");
                Check.Equal(balloonsAfterComplete, h.Balloons.Count, "重复完整信封不应气泡");

                // 通道插入换行/空白仍应解析（用新 Id 验证）。
                string valid2 = EnvelopeCodec.EncodeParts(
                    new TransferPackage { Kind = TransferKind.Text, Name = "", Payload = Encoding.UTF8.GetBytes("容忍空白") }, 0)[0];
                string padded = "  " + valid2.Substring(0, 20) + "\r\n\t " + valid2.Substring(20, valid2.Length - 20) + "\r\n";
                h.Engine.HandleEnvelopeText(padded);
                Check.Equal("容忍空白", h.Engine.Latest.TextContent, "插入换行/空格/首尾空白后仍应解析成功");
                Check.Equal(2, h.Engine.RecentTransfers.Count, "应新增一条接收记录");
            }
        }

        // ------------------------------------------------------------------
        // 清理
        // ------------------------------------------------------------------
        // 进度小窗 / 停滞告警 / 自动还原
        // ------------------------------------------------------------------
        public static void ReceiveProgressPopupAndStallWarning()
        {
            using (var h = new ReceiverHarness(stallWarnMs: 3000))
            {
                string root = Fixtures.Unique("recv-progress");
                byte[] a = Fixtures.Random(30000, 71);
                Fixtures.Write(Path.Combine(root, "进度.bin"), a);
                TransferPackage package = ArchiveHelper.PackPaths(new List<string> { Path.Combine(root, "进度.bin") });
                List<string> parts = EnvelopeCodec.EncodeParts(package, 10000);
                Check.True(parts.Count >= 4, "夹具应至少 4 块（实际 " + parts.Count + "）");

                // 每个新块都推一次进度，不弹气泡。
                h.Engine.HandleEnvelopeText(parts[0]);
                ReceiveProgressInfo p1 = h.Progress.Last();
                Check.NotNull(p1, "首块后应推送进度");
                Check.False(p1.Stalled, "刚收到块不应标记停滞");
                Check.Equal(1, p1.ReceivedParts, "进度应显示已收 1 块");
                Check.Equal(parts.Count, p1.TotalParts, "进度应显示总块数");
                Check.Contains("进度.bin", p1.DisplayName, "进度应含名称");
                Check.True(p1.MissingText.Contains("2"), "缺块文本应含第 2 块（实际：" + p1.MissingText + "）");
                Check.False(p1.MissingText.Contains("1,"), "已收到的第 1 块不应列为缺块");
                Check.Equal(0, h.Balloons.Count, "进度只更新小窗，不弹气泡");

                h.Engine.HandleEnvelopeText(parts[1]);
                Check.Equal(2, h.Progress.Last().ReceivedParts, "第二块后进度应为 2/N");
                h.Engine.HandleEnvelopeText(parts[2]);
                Check.Equal(3, h.Progress.Last().ReceivedParts, "第三块后进度应为 3/N");
                Check.Equal(0, h.Clip.WriteCount, "未完成时不应写剪贴板");

                // 缺块停滞后：只警告一次，列出缺的块号，并提示重发。
                Check.True(Pump.Until(() => CountBalloons(h, "接收不完整") >= 1, 15000), "停滞后应警告缺块");
                BalloonRecord warn = h.Balloons.First(b => b.Text.Contains("接收不完整"));
                Check.Equal(ToolTipIcon.Warning, warn.Icon, "停滞警告图标应为 Warning");
                Check.Contains("进度.bin", warn.Text, "停滞警告应含名称");
                Check.Contains("缺 4", warn.Text, "停滞警告应列出缺的块号（实际：" + warn.Text + "）");
                Check.Contains("重发上一个文件", warn.Text, "停滞警告应提示重发");
                Check.False(h.Engine.HasCompleted, "缺块时不应完成");
                Pump.For(3500);
                Check.Equal(1, CountBalloons(h, "接收不完整"), "同一会话停滞只警告一次");
                Check.True(h.Progress.Last().Stalled, "停滞时进度应标记 Stalled");

                // 补齐后完成：进度收起、气泡提示已收到。
                for (int i = 3; i < parts.Count; i++)
                {
                    h.Engine.HandleEnvelopeText(parts[i]);
                }

                Check.True(h.Engine.HasCompleted, "补齐后应完成");
                Check.Contains("已收到", h.LastBalloon.Text, "完成气泡应提示已收到");
                Check.Null(h.Progress.Last(), "完成后进度回调应收到 null");
                int count = h.Balloons.Count;
                Pump.For(6500);
                Check.Equal(1, CountBalloons(h, "接收不完整"), "完成后不应再有停滞警告");
                Check.Equal(count, h.Balloons.Count, "完成后不应再有任何气泡");
            }
        }

        public static void AutoRestoreOnReceiveWritesNativeContent()
        {
            using (var h = new ReceiverHarness())
            {
                Check.True(h.Settings.AutoRestoreOnReceive, "默认应开启接收后自动写回剪贴板");

                // 文件包：完成后剪贴板直接是 FileDrop，气泡提示直接 Ctrl+V。
                byte[] zip = EnvelopeTools.MakeZip(("自动还原.txt", Fixtures.Utf8("auto restore")));
                h.Feed(new TransferPackage { Kind = TransferKind.Files, Name = "自动还原", Payload = zip });
                CompletedTransfer t = h.Engine.Latest;
                Check.NotNull(t, "文件包应完成");
                Check.True(h.Clip.HasFileDropList, "完成后剪贴板应已是 FileDrop");
                Check.SequenceEqual(t.TopLevelPaths, h.Clip.Writes[h.Clip.WriteCount - 1].FilePaths, "FileDrop 应指向接收目录中的文件");
                Check.Equal(h.Clip.Sequence, h.Access.LastOwnSequence, "自动还原写入应更新 LastOwnSequence");
                Check.Equal(1, h.Clip.WriteCount, "完成时只写一次剪贴板（无额外恢复写入）");
                Check.Contains("剪贴板已还原", h.LastBalloon.Text, "完成气泡应说明剪贴板已还原");
                Check.Contains("直接 Ctrl+V", h.LastBalloon.Text, "气泡应提示直接 Ctrl+V");
                Check.False(h.LastBalloon.Text.Contains("按 "), "气泡不应再提示热键（实际：" + h.LastBalloon.Text + "）");

                // 图片：位图 + 文件同时放入剪贴板（聊天软件按位图、资源管理器按文件都能 Ctrl+V）。
                byte[] png;
                using (Bitmap bitmap = Images.Transparent(20, 12))
                {
                    png = Images.ToPng(bitmap);
                }

                string imageEnvelope = h.Feed(new TransferPackage { Kind = TransferKind.Image, Name = "截图.png", Payload = png });
                Check.True(h.Clip.HasImage, "图片接收后剪贴板应含位图");
                Check.True(h.Clip.HasFileDropList, "图片接收后剪贴板应同时含文件");
                using (Bitmap pasted = h.Clip.ImageSnapshot())
                {
                    Check.Equal(20, pasted.Width, "位图宽度应一致");
                    Check.Equal(12, pasted.Height, "位图高度应一致");
                }
                Check.Contains("已收到图片", h.LastBalloon.Text, "图片完成气泡");
                Check.Contains("直接 Ctrl+V", h.LastBalloon.Text, "图片气泡应提示直接 Ctrl+V");

                // 文本：直接是 UnicodeText。
                h.Feed(new TransferPackage { Kind = TransferKind.Text, Name = "", Payload = Encoding.UTF8.GetBytes("自动还原文本") });
                Check.Equal("自动还原文本", h.Clip.TextSnapshot, "文本接收后剪贴板应直接是文本");
                Check.Contains("已收到文本", h.LastBalloon.Text, "文本完成气泡");

                // 旧信封再次到达（如发送端手动重发）：通道安静约 2 秒后重新还原最近一次完成的原生内容（这里是文本）。
                int writes = h.Clip.WriteCount;
                h.Clip.SetExternalText(imageEnvelope);
                h.Engine.HandleEnvelopeText(imageEnvelope);
                Check.Equal(writes, h.Clip.WriteCount, "重复块到达时不应立即覆盖剪贴板");
                Check.True(Pump.Until(() => h.Clip.WriteCount > writes, 6000), "通道安静后应重新还原");
                Check.Equal("自动还原文本", h.Clip.TextSnapshot, "重新还原后剪贴板应是最近完成的原生内容");
                Check.Equal(1, CountBalloons(h, "已收到图片"), "重新还原不应再气泡");

                // 等待期间用户复制了别的内容：不能覆盖用户的内容。
                int writes2 = h.Clip.WriteCount;
                h.Clip.SetExternalText("用户自己复制的内容");
                h.Engine.HandleEnvelopeText(imageEnvelope);
                Pump.For(3000);
                Check.Equal("用户自己复制的内容", h.Clip.TextSnapshot, "剪贴板为非信封内容时不应被自动还原覆盖");
                Check.Equal(writes2, h.Clip.WriteCount, "跳过自动还原时不应写剪贴板");
            }
        }

        public static void AutoRestoreRespectsExecutableGuardAndSetting()
        {
            using (var h = new ReceiverHarness())
            {
                // 含可执行文件且未允许：只落盘，不写剪贴板，气泡说明原因。
                byte[] zip = EnvelopeTools.MakeZip(("tool.exe", Fixtures.Utf8("MZ fake")));
                string envelope = EnvelopeCodec.EncodeParts(new TransferPackage { Kind = TransferKind.Files, Name = "带exe", Payload = zip }, 0)[0];
                h.Clip.SetExternalText(envelope);
                h.Engine.HandleEnvelopeText(envelope);
                CompletedTransfer t = h.Engine.Latest;
                Check.NotNull(t, "应完成");
                Check.True(t.ContainsExecutable, "夹具应标记含可执行文件");
                Check.Equal(0, h.Clip.WriteCount, "未允许时可执行包不应自动写入剪贴板");
                Check.Equal(envelope, h.Clip.TextSnapshot, "未允许时可执行包不应自动写入剪贴板");
                Check.Contains("含可执行文件", h.LastBalloon.Text, "未自动还原时气泡应说明含可执行文件");
                Check.Contains("未写入剪贴板", h.LastBalloon.Text, "未自动还原时气泡应说明未写入剪贴板");

                // 关闭自动还原：普通文件也不写剪贴板。
                h.Settings.AutoRestoreOnReceive = false;
                string plain = EnvelopeCodec.EncodeParts(new TransferPackage { Kind = TransferKind.Files, Name = "plain", Payload = EnvelopeTools.MakeZip(("plain.txt", Fixtures.Utf8("x"))) }, 0)[0];
                h.Clip.SetExternalText(plain);
                h.Engine.HandleEnvelopeText(plain);
                Check.Equal(0, h.Clip.WriteCount, "关闭自动还原后不应写剪贴板");
                Check.Equal(plain, h.Clip.TextSnapshot, "关闭自动还原后剪贴板应保持信封文本");
                Check.False(h.Clip.HasFileDropList, "关闭自动还原后不应写 FileDrop");
                Check.Contains("粘贴最近接收", h.LastBalloon.Text, "关闭自动还原时气泡应提示托盘菜单");
                int writes = h.Clip.WriteCount;
                h.Engine.HandleEnvelopeText(plain);
                Pump.For(3000);
                Check.Equal(writes, h.Clip.WriteCount, "关闭自动还原后重复块也不应触发还原");
            }
        }
        public static void CleanupRemovesOnlyExpiredUnusedDirectories()
        {
            using (var h = new ReceiverHarness())
            {
                string received = BridgePaths.ReceivedDirectory;

                // 先完成一次真实文件接收（完成时会触发一次初始清理），其 stage 目录必须始终保留。
                byte[] zip = EnvelopeTools.MakeZip(("keep.txt", Fixtures.Utf8("keep")));
                h.Feed(new TransferPackage { Kind = TransferKind.Files, Name = "keep", Payload = zip });
                CompletedTransfer kept = h.Engine.Latest;
                Check.NotNull(kept, "夹具应完成");
                Directory.SetLastWriteTimeUtc(kept.StageDirectory, DateTime.UtcNow.AddDays(-30));

                string MakeDir(string name, int ageDays)
                {
                    string dir = Path.Combine(received, name);
                    Directory.CreateDirectory(dir);
                    File.WriteAllText(Path.Combine(dir, "x.txt"), "x");
                    Directory.SetLastWriteTimeUtc(dir, DateTime.UtcNow.AddDays(-ageDays));
                    return dir;
                }

                // 默认保留期 3 天：2 天内保留、5 天内保留、超过 3 天清理。
                Check.Equal(3, h.Settings.ReceiveRetentionDays, "默认保留 3 天");
                string recent1 = MakeDir("aaaaaaaaaaaaaaaa", 1);
                string recent2 = MakeDir("bbbbbbbbbbbbbbbb", 2);
                string expired = MakeDir("cccccccccccccccc", 5);

                // 10 分钟内非强制清理被节流。
                h.Engine.CleanupOldReceived(false);
                Check.True(Directory.Exists(expired), "10 分钟内非强制清理应被节流跳过");

                h.Engine.CleanupOldReceived(true);
                Check.False(Directory.Exists(expired), "超过 3 天且未保留的目录应被 force 清理");
                Check.True(Directory.Exists(recent1), "1 天内的目录不应被清理");
                Check.True(Directory.Exists(recent2), "2 天内的目录不应被清理");
                Check.True(Directory.Exists(kept.StageDirectory), "最近 10 个接收的目录即使很旧也应保留");
                Check.True(File.Exists(Path.Combine(kept.StageDirectory, "keep.txt")), "保留目录中的文件不应被删除");

                // 改为 1 周：5 天的保留，超过 7 天的清理。
                h.Settings.ReceiveRetentionDays = 7;
                string age5 = MakeDir("dddddddddddddddd", 5);
                string age8 = MakeDir("eeeeeeeeeeeeeeee", 8);
                h.Engine.CleanupOldReceived(true);
                Check.True(Directory.Exists(age5), "保留期 1 周时 5 天的目录应保留");
                Check.False(Directory.Exists(age8), "保留期 1 周时超过 7 天的目录应清理");

                // 改为 1 个月（30 天）：超过 7 天但不足 30 天的保留，超过 30 天的清理。
                h.Settings.ReceiveRetentionDays = 30;
                string age20 = MakeDir("ffffffffffffffff", 20);
                string age40 = MakeDir("1111111111111111", 40);
                h.Engine.CleanupOldReceived(true);
                Check.True(Directory.Exists(age20), "保留期 1 个月时 20 天的目录应保留");
                Check.False(Directory.Exists(age40), "保留期 1 个月时超过 30 天的目录应清理");
            }
        }
    }
}
