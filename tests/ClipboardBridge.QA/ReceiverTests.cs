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

        // ------------------------------------------------------------------
        // 7. 多块文件
        // ------------------------------------------------------------------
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
                Check.Equal(0, h.Balloons.Count, "未完成与重复块不应气泡");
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

                Check.Equal(1, h.Balloons.Count, "完成应只气泡一次");
                Check.Contains("已收到", h.Balloons[0].Text, "完成气泡应提示已收到");
                Check.Contains("资料 目录", h.Balloons[0].Text, "完成气泡应含名称");
                Check.Contains("按 " + h.HotkeyText + " 粘贴", h.Balloons[0].Text, "完成气泡应含热键");
                Check.Equal(ToolTipIcon.Info, h.Balloons[0].Icon, "完成气泡图标应为 Info");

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
                Check.Equal(1, h.Balloons.Count, "重复完整信封不应新增气泡");
                Check.Equal(id, h.Engine.Latest.Id, "Latest 应保持不变");
                Check.Equal(mtime, File.GetLastWriteTimeUtc(Path.Combine(stage, "资料 目录", "说明 文本.txt")), "重复完整信封不应重写文件");
            }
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

        // ------------------------------------------------------------------
        // 8. 图片
        // ------------------------------------------------------------------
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

                // 粘贴最近一张（默认恢复信封）：松键、前台稳定、注入成功。
                h.Settings.RestoreClipboardAfterPaste = true;
                h.Input.ModifiersDown = false;
                h.Input.SendResult = true;
                h.Input.Foreground = new IntPtr(0x7777);
                h.Clip.SetExternalText(lastEnvelope);

                h.Engine.PasteLatest();

                Check.True(h.Clip.HasImage, "PasteLatest 应立即把图像放入剪贴板");
                Check.Null(h.Clip.TextSnapshot, "写入图像时不应同时留下信封文本");
                using (Bitmap pasted = h.Clip.ImageSnapshot())
                {
                    Check.Equal(12, pasted.Width, "粘贴到剪贴板的图像宽度应一致");
                    Check.Equal(10, pasted.Height, "粘贴到剪贴板的图像高度应一致");
                    Check.Equal(0, (int)pasted.GetPixel(11, 0).A, "粘贴图像应保留透明通道");
                }

                Check.Equal(0, h.Input.SendCtrlVCalls, "PasteLatest 返回时不应已注入（需等待轮询）");
                Check.True(Pump.Until(() => h.Input.SendCtrlVCalls >= 1, 1500), "松键且前台不变后应注入 Ctrl+V");
                Check.Equal(1, h.Input.SendCtrlVCalls, "应只注入一次");
                Check.True(Pump.Until(() => h.Clip.TextSnapshot == lastEnvelope, 1500), "注入后应在恢复延迟内恢复原信封文本");
                Check.False(h.Clip.HasImage, "恢复后剪贴板应为纯文本信封（不含图像）");
                Check.Equal(h.Clip.Sequence, h.Access.LastOwnSequence, "恢复后 LastOwnSequence 应更新为当前序列号");
                Check.False(h.Balloons.Any(b => b.Text.Contains("请按 Ctrl+V") || b.Text.Contains("失败")), "正常路径不应弹手动粘贴/失败气泡");

                // RestoreClipboardAfterPaste=false：注入后不恢复。
                h.Settings.RestoreClipboardAfterPaste = false;
                h.Clip.SetExternalText(lastEnvelope);
                int sendsBefore = h.Input.SendCtrlVCalls;
                h.Engine.PasteLatest();
                Check.True(h.Clip.HasImage, "第二次粘贴应写入图像");
                Check.True(Pump.Until(() => h.Input.SendCtrlVCalls == sendsBefore + 1, 1500), "第二次也应注入");
                Pump.For(400);
                Check.True(h.Clip.HasImage, "Restore=false 时剪贴板应保持原生图像");
                Check.Null(h.Clip.TextSnapshot, "Restore=false 时不应恢复信封文本");
            }
        }

        // ------------------------------------------------------------------
        // 9. 文本
        // ------------------------------------------------------------------
        public static void TextEnvelopeUtf8PasteAndRestore()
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
                Check.Contains("按 " + h.HotkeyText + " 粘贴", h.Balloons[0].Text, "文本完成气泡应含热键");

                h.Settings.RestoreClipboardAfterPaste = true;
                h.Input.ModifiersDown = false;
                h.Input.SendResult = true;
                h.Input.Foreground = new IntPtr(0x8888);
                h.Clip.SetExternalText(envelope);

                h.Engine.PasteLatest();

                Check.Equal(message, h.Clip.TextSnapshot, "PasteLatest 应把 UnicodeText 写入剪贴板");
                Check.True(h.Clip.LastWrite.Formats.Contains("UnicodeText"), "剪贴板写入格式应为 UnicodeText");
                Check.True(Pump.Until(() => h.Input.SendCtrlVCalls == 1, 1500), "应注入一次 Ctrl+V");
                Check.True(Pump.Until(() => h.Clip.TextSnapshot == envelope, 1500), "注入后应恢复信封文本");
                Check.Equal(h.Clip.Sequence, h.Access.LastOwnSequence, "恢复后 LastOwnSequence 应更新");

                // CompletedTransfer 可重复使用。
                int sends = h.Input.SendCtrlVCalls;
                h.Engine.PasteLatest();
                Check.Equal(message, h.Clip.TextSnapshot, "再次粘贴应还原同一文本");
                Check.True(Pump.Until(() => h.Input.SendCtrlVCalls == sends + 1, 1500), "再次触发应再次注入");
                Check.True(Pump.Until(() => h.Clip.TextSnapshot == envelope, 1500), "再次注入后应恢复信封");
                Check.Equal(1, h.Engine.RecentTransfers.Count, "重复粘贴不应新增接收记录");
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
        public static void ExecutablePackagesAreNotAutoPastedByDefault()
        {
            using (var h = new ReceiverHarness())
            {
                byte[] zip = EnvelopeTools.MakeZip(
                    ("EVIL.EXE", Fixtures.Utf8("MZ fake")),
                    ("nested/Sub/Evil.Lnk", Fixtures.Utf8("lnk")),
                    ("docs/readme.txt", Fixtures.Utf8("readme")),
                    ("macros/Report.DOCM", Fixtures.Utf8("docm")));
                Check.True(ArchiveHelper.ContainsExecutableEntries(zip), "夹具 zip 应被识别为含可执行文件");

                string envelope = h.Feed(new TransferPackage { Kind = TransferKind.Files, Name = "混合包", Payload = zip });
                CompletedTransfer t = h.Engine.Latest;
                Check.NotNull(t, "含可执行文件的包应照常落盘并保存记录");
                Check.Equal(TransferKind.Files, t.Kind, "Kind 应为 Files");
                Check.True(t.ContainsExecutable, "ContainsExecutable 应为 true");
                Check.True(File.Exists(Path.Combine(t.StageDirectory, "EVIL.EXE")), "EXE 应已解压到接收目录");
                Check.True(File.Exists(Path.Combine(t.StageDirectory, "nested", "Sub", "Evil.Lnk")), "嵌套 lnk 应已解压");
                Check.True(File.Exists(Path.Combine(t.StageDirectory, "macros", "Report.DOCM")), "docm 应已解压");
                Check.Equal(4, t.TopLevelPaths.Count, "顶层路径应为 4 个");

                // 默认 AllowExecutablePaste=false：不设置剪贴板、不 SendCtrlV、气泡提示。
                h.Settings.AllowExecutablePaste = false;
                h.Input.ModifiersDown = false;
                h.Input.SendResult = true;
                h.Input.Foreground = new IntPtr(0x9999);
                h.Clip.SetExternalText(envelope);
                uint sequence = h.Clip.Sequence;
                int writesBefore = h.Clip.WriteCount;
                h.Balloons.Clear();

                h.Engine.PasteLatest();
                Pump.For(300);

                Check.Equal(0, h.Input.SendCtrlVCalls, "默认设置下含可执行文件不应注入 Ctrl+V");
                Check.Equal(writesBefore, h.Clip.WriteCount, "默认设置下不应写剪贴板（不设置 FileDrop）");
                Check.Equal(sequence, h.Clip.Sequence, "默认设置下剪贴板内容不应变化");
                Check.Equal(envelope, h.Clip.TextSnapshot, "剪贴板应仍为信封文本");
                Check.Equal(1, h.Balloons.Count, "拦截应气泡一次");
                Check.Contains("含可执行文件", h.Balloons[0].Text, "拦截气泡应说明含可执行文件");
                Check.Contains("未自动粘贴", h.Balloons[0].Text, "拦截气泡应说明未自动粘贴");
                Check.Contains("打开接收目录", h.Balloons[0].Text, "拦截气泡应指引打开接收目录");
                Check.Equal(ToolTipIcon.Warning, h.Balloons[0].Icon, "拦截气泡图标应为 Warning");

                // AllowExecutablePaste=true：允许。
                h.Settings.AllowExecutablePaste = true;
                h.Engine.PasteLatest();
                Check.Equal(writesBefore + 1, h.Clip.WriteCount, "允许后应写入剪贴板一次");
                Check.True(h.Clip.HasFileDropList, "允许后剪贴板应含 FileDrop");
                Check.SequenceEqual(t.TopLevelPaths, h.Clip.FilePathsSnapshot, "FileDrop 应为顶层还原路径");
                Check.True(Pump.Until(() => h.Input.SendCtrlVCalls == 1, 1500), "允许后应注入 Ctrl+V");
                h.Settings.AllowExecutablePaste = false;

                // 不含风险扩展名的包：默认设置下正常粘贴。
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

                h.Balloons.Clear();
                string safeEnvelope = h.Feed(new TransferPackage { Kind = TransferKind.Files, Name = "安全包", Payload = safeZip });
                CompletedTransfer safe = h.Engine.Latest;
                Check.False(safe.ContainsExecutable, "安全包 ContainsExecutable 应为 false");
                h.Clip.SetExternalText(safeEnvelope);
                h.Engine.PasteLatest();
                Check.True(h.Clip.HasFileDropList, "安全包应直接写入 FileDrop");
                Check.SequenceEqual(safe.TopLevelPaths, h.Clip.FilePathsSnapshot, "安全包 FileDrop 应为顶层还原路径");
                Check.True(Pump.Until(() => h.Input.SendCtrlVCalls == 2, 1500), "安全包应注入 Ctrl+V");
                Check.False(h.Balloons.Any(b => b.Text.Contains("含可执行文件")), "安全包不应出现可执行文件拦截提示");
            }
        }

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
                    Check.Equal(0, h.Input.SendCtrlVCalls, "无可用接收时不应注入");
                    Check.Contains("还没有收到可还原的外网数据", h.LastBalloon.Text, "应提示无接收");
                }
            }
        }

        // ------------------------------------------------------------------
        // 11. 注入等待逻辑
        // ------------------------------------------------------------------
        public static void InjectionWaitsWhileModifiersHeldThenTimesOut()
        {
            using (var h = new ReceiverHarness(pollMs: 10, timeoutMs: 300, restoreDelayMs: 100))
            {
                string envelope;
                FeedText(h, "按住修饰键不注入", out envelope);
                h.Balloons.Clear();
                h.Input.ModifiersDown = true;
                h.Input.SendResult = true;
                h.Clip.SetExternalText(envelope);

                h.Engine.PasteLatest();

                Check.Equal("按住修饰键不注入", h.Clip.TextSnapshot, "PasteLatest 应立即写入原生文本");
                Check.True(Pump.Until(() => h.Balloons.Any(b => b.Text.Contains("请按 Ctrl+V")), 2000), "超时后应提示手动 Ctrl+V");
                Check.Equal(0, h.Input.SendCtrlVCalls, "修饰键一直按住时不应注入 Ctrl+V");
                Check.Equal("按住修饰键不注入", h.Clip.TextSnapshot, "超时后剪贴板应保留原生文本（不恢复信封）");
                Check.True(h.Input.ModifierQueries > 0, "应轮询过修饰键状态");
                Pump.For(300);
                Check.Equal(0, h.Input.SendCtrlVCalls, "超时后继续等待也不应注入");
                Check.Equal(1, h.Balloons.Count, "仅应有一个提示气泡");
                Check.Contains("已还原到剪贴板", h.Balloons[0].Text, "超时气泡应说明已还原到剪贴板");
            }
        }

        public static void InjectionTimesOutEvenIfModifiersReleasedDuringUiStall()
        {
            using (var h = new ReceiverHarness(pollMs: 10, timeoutMs: 250, restoreDelayMs: 100))
            {
                string envelope;
                FeedText(h, "超时后不再注入", out envelope);
                h.Balloons.Clear();
                h.Input.ModifiersDown = true;
                h.Input.SendResult = true;
                h.Clip.SetExternalText(envelope);

                h.Engine.PasteLatest();
                Pump.For(60);
                Check.Equal(0, h.Input.SendCtrlVCalls, "按住期间不应注入");

                // 模拟 UI 线程卡顿超过总超时：卡顿期间用户松开修饰键（期间不泵消息，因此没有任何 tick）。
                System.Threading.Thread.Sleep(400);
                h.Input.ModifiersDown = false;

                Check.True(Pump.Until(() => h.Balloons.Any(b => b.Text.Contains("请按 Ctrl+V")), 1500), "卡顿恢复后的首个 tick 已超时，应提示手动 Ctrl+V");
                Pump.For(200);
                Check.Equal(0, h.Input.SendCtrlVCalls, "超过总超时后即使修饰键已松开也不应再注入");
                Check.Equal("超时后不再注入", h.Clip.TextSnapshot, "剪贴板应保留原生文本");
            }
        }

        public static void InjectionHappensAfterModifiersReleased()
        {
            using (var h = new ReceiverHarness(pollMs: 10, timeoutMs: 900, restoreDelayMs: 100))
            {
                string envelope;
                FeedText(h, "松开后注入", out envelope);
                h.Balloons.Clear();
                h.Input.ModifiersDown = true;
                h.Input.SendResult = true;
                h.Clip.SetExternalText(envelope);

                h.Engine.PasteLatest();
                Pump.For(180);
                Check.Equal(0, h.Input.SendCtrlVCalls, "修饰键按住期间不应注入");

                h.Input.ModifiersDown = false;
                Check.True(Pump.Until(() => h.Input.SendCtrlVCalls >= 1, 1500), "松开修饰键后应注入");
                Check.Equal(1, h.Input.SendCtrlVCalls, "应只注入一次");
                Check.False(h.Balloons.Any(b => b.Text.Contains("请按 Ctrl+V")), "正常注入不应提示手动粘贴");
                Check.True(Pump.Until(() => h.Clip.TextSnapshot == envelope, 1500), "注入后应恢复原信封文本");
            }
        }

        public static void InjectionCancelledWhenForegroundChanges()
        {
            using (var h = new ReceiverHarness(pollMs: 10, timeoutMs: 900, restoreDelayMs: 100))
            {
                string envelope;
                FeedText(h, "前台变化不注入", out envelope);
                h.Balloons.Clear();
                IntPtr target = new IntPtr(0x5001);
                h.Input.Foreground = target;
                h.Input.ModifiersDown = true;
                h.Input.SendResult = true;
                h.Clip.SetExternalText(envelope);

                h.Engine.PasteLatest();
                Pump.For(60);
                h.Input.Foreground = new IntPtr(0x5002);
                h.Input.ModifiersDown = false;

                Check.True(Pump.Until(() => h.Balloons.Any(b => b.Text.Contains("请按 Ctrl+V")), 1500), "前台变化后应提示手动 Ctrl+V");
                Check.Equal(0, h.Input.SendCtrlVCalls, "前台窗口变化后不应注入");
                Check.Equal("前台变化不注入", h.Clip.TextSnapshot, "剪贴板应保留原生文本");
                Pump.For(200);
                Check.Equal(0, h.Input.SendCtrlVCalls, "继续等待也不应注入");

                // 变体：松键后、首次轮询前前台已变化。
                h.Balloons.Clear();
                h.Input.Foreground = target;
                h.Input.ModifiersDown = false;
                h.Clip.SetExternalText(envelope);
                h.Engine.PasteLatest();
                h.Input.Foreground = new IntPtr(0x5003);
                Check.True(Pump.Until(() => h.Balloons.Any(b => b.Text.Contains("请按 Ctrl+V")), 1500), "立即变化的前台窗口也不应注入");
                Check.Equal(0, h.Input.SendCtrlVCalls, "前台变化后仍不应注入");
            }
        }

        public static void SendCtrlVFailureKeepsNativeClipboard()
        {
            using (var h = new ReceiverHarness(pollMs: 10, timeoutMs: 900, restoreDelayMs: 100))
            {
                string envelope;
                FeedText(h, "注入失败保留原生", out envelope);
                h.Balloons.Clear();
                h.Input.ModifiersDown = false;
                h.Input.SendResult = false;
                h.Input.Foreground = new IntPtr(0x6001);
                h.Clip.SetExternalText(envelope);

                h.Engine.PasteLatest();

                Check.True(Pump.Until(() => h.Input.SendCtrlVCalls >= 1, 1500), "应尝试注入一次");
                Check.True(Pump.Until(() => h.Balloons.Any(b => b.Text.Contains("请按 Ctrl+V")), 1500), "注入失败应提示手动 Ctrl+V");
                Check.Equal(1, h.Input.SendCtrlVCalls, "只应尝试一次");
                Check.Equal(1, h.Balloons.Count, "仅一个失败提示气泡");
                Pump.For(400);
                Check.Equal("注入失败保留原生", h.Clip.TextSnapshot, "注入失败后剪贴板应保留原生文本，不应恢复信封");
                Check.Equal(h.Clip.Sequence, h.Access.LastOwnSequence, "剪贴板仍为本次自有写入");

                // 故障恢复后再次触发应可注入。
                h.Input.SendResult = true;
                h.Engine.PasteLatest();
                Check.True(Pump.Until(() => h.Input.SendCtrlVCalls == 2, 1500), "恢复后再次触发应可注入");
            }
        }

        // ------------------------------------------------------------------
        // 12. 无接收 / 最近接收 / 上限
        // ------------------------------------------------------------------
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
                Check.Equal(0, h.Input.SendCtrlVCalls, "无接收时不应注入");

                for (int i = 0; i < 12; i++)
                {
                    h.Feed(new TransferPackage { Kind = TransferKind.Text, Name = "", Payload = Encoding.UTF8.GetBytes("消息-" + i) });
                    Check.Equal("消息-" + i, h.Engine.Latest.TextContent, "Latest 应为最近完成的第 " + i + " 条");
                }

                Check.Equal(10, h.Engine.RecentTransfers.Count, "最近接收最多保留 10 条");
                Check.Equal("消息-2", h.Engine.RecentTransfers[0].TextContent, "应保留最新的 10 条（从 消息-2 开始）");
                Check.Equal("消息-11", h.Engine.Latest.TextContent, "Latest 应为 消息-11");

                h.Balloons.Clear();
                h.Input.ModifiersDown = false;
                h.Input.SendResult = true;
                h.Engine.PasteLatest();
                Check.Equal("消息-11", h.Clip.TextSnapshot, "PasteLatest 应使用最近完成的 transfer");
                Check.True(Pump.Until(() => h.Input.SendCtrlVCalls == 1, 1500), "应注入 Ctrl+V");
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
                Check.Equal(0, h.Input.SendCtrlVCalls, "发送端模式下 PasteLatest 不应注入");
                Check.Equal(0, h.Balloons.Count, "发送端模式下 PasteLatest 不应气泡");
                Check.True(h.Engine.HasCompleted, "切到发送端不应清理最近接收记录");

                // 重新切回接收端后可继续使用。
                h.Settings.Mode = BridgeModes.Receiver;
                h.Clip.SetExternalText(envelope);
                h.Input.ModifiersDown = false;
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

                string oldDir = Path.Combine(received, "aaaaaaaaaaaaaaaa");
                string recentDir = Path.Combine(received, "bbbbbbbbbbbbbbbb");
                Directory.CreateDirectory(oldDir);
                File.WriteAllText(Path.Combine(oldDir, "x.txt"), "x");
                Directory.CreateDirectory(recentDir);
                File.WriteAllText(Path.Combine(recentDir, "y.txt"), "y");
                Directory.SetLastWriteTimeUtc(oldDir, DateTime.UtcNow.AddDays(-10));
                Directory.SetLastWriteTimeUtc(recentDir, DateTime.UtcNow.AddDays(-1));

                // 10 分钟内非强制清理被节流。
                h.Engine.CleanupOldReceived(false);
                Check.True(Directory.Exists(oldDir), "10 分钟内非强制清理应被节流跳过");

                h.Engine.CleanupOldReceived(true);
                Check.False(Directory.Exists(oldDir), "超过 7 天且未保留的目录应被 force 清理");
                Check.True(Directory.Exists(recentDir), "7 天内的目录不应被清理");
                Check.True(Directory.Exists(kept.StageDirectory), "最近 10 个接收的目录即使很旧也应保留");
                Check.True(File.Exists(Path.Combine(kept.StageDirectory, "keep.txt")), "保留目录中的文件不应被删除");

                string oldDir2 = Path.Combine(received, "cccccccccccccccc");
                Directory.CreateDirectory(oldDir2);
                Directory.SetLastWriteTimeUtc(oldDir2, DateTime.UtcNow.AddDays(-9));
                h.Engine.CleanupOldReceived(false);
                Check.True(Directory.Exists(oldDir2), "非强制清理应被节流");
                h.Engine.CleanupOldReceived(true);
                Check.False(Directory.Exists(oldDir2), "force=true 时过期目录应被清理");
            }
        }
    }
}
