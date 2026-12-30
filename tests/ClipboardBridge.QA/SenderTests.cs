using System;
using System.Collections.Generic;
using System.Collections.Specialized;
using System.Drawing;
using System.Drawing.Imaging;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;
using System.Windows.Forms;
using ClipboardBridge.App;
using ClipboardBridge.Core;

namespace ClipboardBridge.QA
{
    /// <summary>发送端验收：用假剪贴板 + SenderEngine.HandleClipboard，按契约逐条复验。</summary>
    internal static class SenderTests
    {
        // ------------------------------------------------------------------
        // 1. 文件/文件夹
        // ------------------------------------------------------------------
        public static void FilesRoundTripAndNativePreserved()
        {
            using (var h = new SenderHarness())
            {
                string root = Fixtures.Unique("files");
                string folder = Path.Combine(root, "资料 文件夹");
                string nested = Path.Combine(folder, "子目录");
                byte[] a = Fixtures.Random(5000, 11);
                byte[] b = Fixtures.Utf8("嵌套 Unicode 内容：你好，世界 🌏");
                byte[] c = Fixtures.Random(777, 12);
                string fileA = Path.Combine(nested, "数据 一.bin");
                string fileB = Path.Combine(nested, "说明 文本.txt");
                string fileC = Path.Combine(root, "extra😀.dat");
                Fixtures.Write(fileA, a);
                Fixtures.Write(fileB, b);
                Fixtures.Write(fileC, c);

                uint before = h.Clip.SetExternalFiles(folder, fileC);

                h.Handle();

                Check.False(h.Engine.IsSending, "单块发送不应处于分块状态");
                Check.Equal(1, h.Clip.WriteCount, "应只写入剪贴板一次");
                Check.NotEqual(before, h.Clip.Sequence, "写入后序列号应变化");
                Check.Equal(h.Clip.Sequence, h.Access.LastOwnSequence, "LastOwnSequence 应等于写入后的序列号");

                string envelope = h.Clip.TextSnapshot;
                Check.StartsWith(EnvelopeCodec.Prefix, envelope, "剪贴板文本应为信封");
                EnvelopePart part = EnvelopeTools.ParsePart(envelope);
                Check.Equal(TransferKind.Files, part.Kind, "类型应为 Files");
                Check.Equal(1, part.Index, "单块 P 应为 1");
                Check.Equal(1, part.Total, "单块 N 应为 1");
                Check.Equal("2 项", part.Name, "多个顶层项的名称应为 '2 项'");
                Check.Equal(envelope, part.Raw, "Raw 应为原文");
                Check.Equal(16, part.Id.Length, "ID 应为 16 位 hex");
                Check.Equal(64, part.PayloadHash.Length, "SM 应为 64 位 hex");

                TransferPackage package = EnvelopeTools.Assemble(new[] { envelope }, out AssemblyResult result);
                Check.True(result.Complete, "单块信封应组装完成");
                Check.Equal(TransferKind.Files, package.Kind, "包类型应为 Files");
                Check.Equal("2 项", package.Name, "包名称应为 '2 项'");
                Check.Equal(part.OriginalSize, package.Payload.LongLength, "SZ 应等于载荷字节数");
                Check.Equal(part.PayloadHash, EnvelopeTools.Sha256Hex(package.Payload), "SM 应等于载荷 SHA-256");

                string outDir = Path.Combine(root, "extracted");
                IReadOnlyList<string> top = ArchiveHelper.ExtractToDirectory(package.Payload, outDir);
                Check.Equal(2, top.Count, "解压后顶层项应为 2 个");
                Check.SequenceEqual(a, File.ReadAllBytes(Path.Combine(outDir, "资料 文件夹", "子目录", "数据 一.bin")), "嵌套随机文件内容应一致");
                Check.SequenceEqual(b, File.ReadAllBytes(Path.Combine(outDir, "资料 文件夹", "子目录", "说明 文本.txt")), "嵌套 Unicode 文本内容应一致");
                Check.SequenceEqual(c, File.ReadAllBytes(Path.Combine(outDir, "extra😀.dat")), "顶层 Unicode 文件名内容应一致");

                // 本机原生粘贴保留：FileDrop 原始路径仍在，且没有被图片替换。
                Check.True(h.Clip.HasFileDropList, "写入后剪贴板仍应有 FileDrop");
                Check.SequenceEqual(new[] { folder, fileC }, h.Clip.FilePathsSnapshot, "FileDrop 原始路径应保留");
                Check.False(h.Clip.HasImage, "文件包不应附带图片格式");
                Check.True(h.Clip.LastWrite.HasFileDrop, "写入记录应含 FileDrop");
                Check.True(h.Clip.LastWrite.Formats.Contains("UnicodeText"), "写入记录应含 UnicodeText 信封");

                Check.Equal(1, h.Balloons.Count, "应只弹一个气泡");
                Check.Contains("已打包", h.Balloons[0].Text, "气泡应提示已打包");
                Check.Contains("2 项", h.Balloons[0].Text, "气泡应含名称");
                Check.Contains("KB", h.Balloons[0].Text, "气泡应含信封大小");
                Check.Contains("Ctrl+V", h.Balloons[0].Text, "气泡应提示 Ctrl+V 粘进跨网通道");
                Check.True(h.Balloons[0].TimeoutMs > 0, "气泡应带正超时");
            }
        }

        public static void SingleFolderNameAndEmptyDirectory()
        {
            using (var h = new SenderHarness())
            {
                string root = Fixtures.Unique("single-folder");
                string folder = Path.Combine(root, "空 文件夹");
                Directory.CreateDirectory(folder);
                Directory.CreateDirectory(Path.Combine(folder, "空的子目录"));
                byte[] data = Fixtures.Utf8("文件夹里的唯一文件");
                Fixtures.Write(Path.Combine(folder, "唯一 文件.txt"), data);

                h.Clip.SetExternalFiles(folder);
                h.Handle();

                Check.Equal(1, h.Clip.WriteCount, "应写入一次");
                EnvelopePart part = EnvelopeTools.ParsePart(h.Clip.TextSnapshot);
                Check.Equal(TransferKind.Files, part.Kind, "类型应为 Files");
                Check.Equal("空 文件夹", part.Name, "单个顶层文件夹的名称应为文件夹名");
                TransferPackage package = EnvelopeTools.Assemble(new[] { h.Clip.TextSnapshot }, out _);
                string outDir = Path.Combine(root, "out");
                IReadOnlyList<string> top = ArchiveHelper.ExtractToDirectory(package.Payload, outDir);
                Check.Equal(1, top.Count, "顶层应只有该文件夹");
                Check.SequenceEqual(data, File.ReadAllBytes(Path.Combine(outDir, "空 文件夹", "唯一 文件.txt")), "文件内容应一致");
                Check.True(Directory.Exists(Path.Combine(outDir, "空 文件夹", "空的子目录")), "空子目录应保留");
                Check.SequenceEqual(new[] { folder }, h.Clip.FilePathsSnapshot, "FileDrop 应保留单文件夹路径");
            }
        }

        // ------------------------------------------------------------------
        // 2. 图片
        // ------------------------------------------------------------------
        public static void OpaqueImageAutoJpegRoundTrip()
        {
            using (var h = new SenderHarness())
            using (Bitmap source = Images.Opaque(32, 24))
            {
                string pixelsBefore = Images.PixelHash(source);
                h.Settings.ImageEncoding = "auto";
                uint before = h.Clip.SetExternalImage(source);

                h.Handle();

                Check.Equal(1, h.Clip.WriteCount, "应写入一次");
                Check.NotEqual(before, h.Clip.Sequence, "写入后序列号应变化");
                Check.Equal(h.Clip.Sequence, h.Access.LastOwnSequence, "LastOwnSequence 应更新");
                EnvelopePart part = EnvelopeTools.ParsePart(h.Clip.TextSnapshot);
                Check.Equal(TransferKind.Image, part.Kind, "类型应为 Image");
                Check.EndsWith(".jpg", part.Name, "Auto 不透明图应命名为 .jpg");
                Check.True(Regex.IsMatch(part.Name, "^截图_\\d{8}_\\d{6}\\.jpg$"), "名称应为 截图_yyyyMMdd_HHmmss.jpg，实际: " + part.Name);

                TransferPackage package = EnvelopeTools.Assemble(new[] { h.Clip.TextSnapshot }, out _);
                byte[] payload = package.Payload;
                Check.True(payload.Length >= 3 && payload[0] == 0xFF && payload[1] == 0xD8 && payload[2] == 0xFF, "载荷应为 JPEG 字节（FF D8 FF）");
                using (Bitmap decoded = Images.Decode(payload))
                {
                    Check.Equal(32, decoded.Width, "解码后的 JPEG 宽度应保持");
                    Check.Equal(24, decoded.Height, "解码后的 JPEG 高度应保持");
                    Check.Equal(ImageFormat.Jpeg.Guid, decoded.RawFormat.Guid, "载荷应为 JPEG 格式");
                }

                // 原始位图未被修改，本机剪贴板仍保留位图。
                Check.Equal(pixelsBefore, Images.PixelHash(source), "发送端不应修改原始位图内容");
                Check.True(h.Clip.HasImage, "写入后本机仍应有 Bitmap 格式");
                using (Bitmap native = h.Clip.ImageSnapshot())
                {
                    Check.True(Images.SamePixels(source, native), "本机保留的位图应与原始图完全一致（不是编码后的 JPEG）");
                }

                Check.Equal(1, h.Balloons.Count, "应只弹一个气泡");
                Check.Contains("已打包", h.Balloons[0].Text, "气泡应提示已打包");
                Check.Contains("截图_", h.Balloons[0].Text, "气泡应含图片名称");
            }
        }

        public static void TransparentImageAutoPngAndExplicitEncodings()
        {
            using (var h = new SenderHarness())
            using (Bitmap source = Images.Transparent(20, 12))
            {
                string pixelsBefore = Images.PixelHash(source);
                h.Settings.ImageEncoding = "auto";
                h.Clip.SetExternalImage(source);

                h.Handle();

                Check.Equal(1, h.Clip.WriteCount, "应写入一次");
                EnvelopePart part = EnvelopeTools.ParsePart(h.Clip.TextSnapshot);
                Check.Equal(TransferKind.Image, part.Kind, "类型应为 Image");
                Check.EndsWith(".png", part.Name, "Auto 透明图应命名为 .png");
                Check.True(Regex.IsMatch(part.Name, "^截图_\\d{8}_\\d{6}\\.png$"), "名称应为 截图_yyyyMMdd_HHmmss.png，实际: " + part.Name);

                TransferPackage package = EnvelopeTools.Assemble(new[] { h.Clip.TextSnapshot }, out _);
                byte[] png = package.Payload;
                Check.True(png.Length >= 8 && png[0] == 0x89 && png[1] == 0x50 && png[2] == 0x4E && png[3] == 0x47
                    && png[4] == 0x0D && png[5] == 0x0A && png[6] == 0x1A && png[7] == 0x0A, "载荷应为 PNG 字节");
                using (Bitmap decoded = Images.Decode(png))
                {
                    Check.Equal(ImageFormat.Png.Guid, decoded.RawFormat.Guid, "载荷应为 PNG 格式");
                    Check.Equal(20, decoded.Width, "宽度应保持");
                    Check.Equal(12, decoded.Height, "高度应保持");
                    Check.Equal(0, (int)decoded.GetPixel(19, 0).A, "透明区域 alpha 应为 0");
                    // GDI+ 高质量重采样/预乘 alpha 可能让半透明值有 1~2 级误差，只要求仍是半透明而不是被丢弃。
                    int halfAlpha = decoded.GetPixel(1, 1).A;
                    Check.True(halfAlpha > 0 && halfAlpha < 255, "半透明区域应仍为半透明（实际 alpha=" + halfAlpha + "）");
                }

                Check.Equal(pixelsBefore, Images.PixelHash(source), "发送端不应修改原始透明位图");
                using (Bitmap native = h.Clip.ImageSnapshot())
                {
                    Check.Equal(0, (int)native.GetPixel(19, 0).A, "本机保留的原图透明像素应保持 alpha=0");
                }

                // 显式 JPEG：透明图也应编码为 JPEG，透明区域铺白底。
                h.Settings.ImageEncoding = "jpeg";
                h.Clip.SetExternalImage(source);
                h.Handle();
                Check.Equal(2, h.Clip.WriteCount, "显式 JPEG 应再次写入");
                EnvelopePart jpegPart = EnvelopeTools.ParsePart(h.Clip.TextSnapshot);
                Check.EndsWith(".jpg", jpegPart.Name, "显式 JPEG 名称应为 .jpg");
                TransferPackage jpegPackage = EnvelopeTools.Assemble(new[] { h.Clip.TextSnapshot }, out _);
                Check.True(jpegPackage.Payload[0] == 0xFF && jpegPackage.Payload[1] == 0xD8, "载荷应为 JPEG");
                using (Bitmap decodedJpeg = Images.Decode(jpegPackage.Payload))
                using (Bitmap whiteRef = new Bitmap(20, 12))
                {
                    // 用纯白参考图判断透明角是否接近白色。
                    using (Graphics g = Graphics.FromImage(whiteRef))
                    {
                        g.Clear(Color.White);
                    }

                    Color corner = decodedJpeg.GetPixel(19, 0);
                    Check.True(corner.R >= 246 && corner.G >= 246 && corner.B >= 246, "透明区域在 JPEG 中应为白色，实际: " + corner);
                }

                // 显式 PNG：不透明图也应为 PNG。
                h.Settings.ImageEncoding = "png";
                using (Bitmap opaque = Images.Opaque(10, 10))
                {
                    h.Clip.SetExternalImage(opaque);
                    h.Handle();
                    Check.Equal(3, h.Clip.WriteCount, "显式 PNG 应再次写入");
                    EnvelopePart pngPart = EnvelopeTools.ParsePart(h.Clip.TextSnapshot);
                    Check.EndsWith(".png", pngPart.Name, "显式 PNG 名称应为 .png");
                    TransferPackage pngPackage = EnvelopeTools.Assemble(new[] { h.Clip.TextSnapshot }, out _);
                    Check.Equal((byte)0x89, pngPackage.Payload[0], "载荷应为 PNG");
                }
            }
        }

        // ------------------------------------------------------------------
        // 3. 开关 / 纯文本 / 富格式
        // ------------------------------------------------------------------
        public static void DisabledTypesAndPlainTextAreNeverRewritten()
        {
            using (var h = new SenderHarness())
            {
                string root = Fixtures.Unique("toggle");
                string file = Path.Combine(root, "a.txt");
                Fixtures.Write(file, Fixtures.Utf8("toggle"));
                using (Bitmap image = Images.Opaque(8, 8))
                {
                    // (a) AutoPackFiles=false：文件不改写，也不回退去打包图片。
                    h.Settings.AutoPackFiles = false;
                    h.Settings.AutoPackImages = true;
                    uint s = h.Clip.SetExternalFiles(file);
                    h.Handle();
                    Check.Equal(0, h.Clip.WriteCount, "AutoPackFiles=false 时不应改写剪贴板");
                    Check.Equal(s, h.Clip.Sequence, "AutoPackFiles=false 时序列号不应变化");
                    Check.Equal(0u, h.Access.LastOwnSequence, "不应记录自有写入");
                    Check.True(h.Clip.HasFileDropList, "FileDrop 应保持");
                    Check.Null(h.Clip.TextSnapshot, "不应写入信封文本");
                    Check.Equal(0, h.Balloons.Count, "关闭自动打包不应气泡");

                    var both = new DataObject();
                    both.SetFileDropList(new StringCollection { file });
                    both.SetImage(image);
                    s = h.Clip.SetExternalData(both);
                    h.Handle();
                    Check.Equal(0, h.Clip.WriteCount, "文件优先：关闭文件打包时不应回退打包图片");
                    Check.Equal(0, h.Balloons.Count, "文件优先跳过时不应气泡");
                    Check.True(h.Clip.HasImage, "剪贴板原内容应保持不变");

                    // (b) AutoPackImages=false：图片不改写。
                    h.Settings.AutoPackFiles = true;
                    h.Settings.AutoPackImages = false;
                    s = h.Clip.SetExternalImage(image);
                    h.Handle();
                    Check.Equal(0, h.Clip.WriteCount, "AutoPackImages=false 时不应改写剪贴板");
                    Check.Equal(s, h.Clip.Sequence, "AutoPackImages=false 时序列号不应变化");
                    Check.Equal(0, h.Balloons.Count, "关闭图片打包不应气泡");
                    Check.False(h.Clip.ContainsText(), "不应写入信封文本");

                    // (c) 纯文本永不改写（包括看起来像信封的文本与长文本）。
                    h.Settings.AutoPackImages = true;
                    string[] texts =
                    {
                        "普通文本",
                        "@@XCB1|ID=looks-like-envelope-but-not",
                        new string('x', 200000),
                        "multi\r\nline\r\n文本"
                    };
                    foreach (string text in texts)
                    {
                        uint seq = h.Clip.SetExternalText(text);
                        h.Handle();
                        Check.Equal(0, h.Clip.WriteCount, "纯文本不应被改写");
                        Check.Equal(text, h.Clip.TextSnapshot, "纯文本应保持原样");
                        Check.Equal(seq, h.Clip.Sequence, "纯文本复制时序列号不应变化");
                    }

                    Check.Equal(0, h.Balloons.Count, "纯文本复制不应产生任何气泡");
                }
            }
        }

        public static void RichContentSkipsImageWithBalloon()
        {
            string[] richFormats =
            {
                "Rich Text Format", "Embed Source", "Object Descriptor", "Link Source",
                "Link Source Descriptor", "Ole Private Data", "XML Spreadsheet",
                "Art::something", "Microsoft Office Word", "rich text format", "embed source"
            };

            using (var h = new SenderHarness())
            using (Bitmap image = Images.Opaque(8, 8))
            {
                foreach (string format in richFormats)
                {
                    int balloonsBefore = h.Balloons.Count;
                    int writesBefore = h.Clip.WriteCount;
                    uint sequence = h.Clip.SetExternalImage(image, format);

                    h.Handle();

                    Check.Equal(writesBefore, h.Clip.WriteCount, "富格式 '" + format + "' 不应触发写入");
                    Check.Equal(sequence, h.Clip.Sequence, "富格式 '" + format + "' 不应改变剪贴板序列号");
                    Check.Equal(balloonsBefore + 1, h.Balloons.Count, "富格式 '" + format + "' 应气泡一次");
                    BalloonRecord balloon = h.Balloons[h.Balloons.Count - 1];
                    Check.Contains("富文本/Office", balloon.Text, "富格式气泡应说明原因");
                    Check.Contains("跳过自动打包", balloon.Text, "富格式气泡应说明已跳过");
                    Check.Equal(ToolTipIcon.Info, balloon.Icon, "富格式气泡图标应为 Info");
                    Check.True(h.Clip.HasImage, "富格式图片内容应保持原样");
                }

                // 仅带 HTML Format/text/html（浏览器复制图片）不应跳过。
                int writes = h.Clip.WriteCount;
                h.Clip.SetExternalImage(image, "HTML Format", "text/html");
                h.Handle();
                Check.Equal(writes + 1, h.Clip.WriteCount, "仅 HTML Format 时仍应打包图片");
                Check.True(EnvelopeCodec.LooksLikeEnvelope(h.Clip.TextSnapshot), "应写入信封文本");
            }
        }

        // ------------------------------------------------------------------
        // 4. 大小上限
        // ------------------------------------------------------------------
        public static void SizeLimitsSkipWithBalloon()
        {
            using (var h = new SenderHarness())
            {
                h.Settings.MaxAutoPackMegabytes = 1;

                string big = Path.Combine(Fixtures.Unique("big"), "超过 1MB.bin");
                Fixtures.Write(big, Fixtures.Random(1200 * 1024 + 7, 21));
                uint sequence = h.Clip.SetExternalFiles(big);

                h.Handle();

                Check.Equal(0, h.Clip.WriteCount, "超过上限的文件不应改写剪贴板");
                Check.Equal(sequence, h.Clip.Sequence, "超过上限时序列号不应变化");
                Check.Equal(0u, h.Access.LastOwnSequence, "超过上限时不应记录自有写入");
                Check.Equal(1, h.Balloons.Count, "超过上限应气泡一次");
                Check.Contains("超过自动打包上限", h.Balloons[0].Text, "文件超限气泡文案");
                Check.Equal(ToolTipIcon.Warning, h.Balloons[0].Icon, "文件超限气泡应为 Warning");
                Check.True(h.Clip.HasFileDropList, "文件超限后原始 FileDrop 应保持");

                // 图片：900x900 纯噪声 PNG 必大于 1MB。
                using (Bitmap noise = Images.Noise(900, 900, 33))
                {
                    h.Settings.ImageEncoding = "png";
                    h.Balloons.Clear();
                    sequence = h.Clip.SetExternalImage(noise);

                    h.Handle();

                    Check.Equal(0, h.Clip.WriteCount, "超过上限的图片不应改写剪贴板");
                    Check.Equal(sequence, h.Clip.Sequence, "图片超限时序列号不应变化");
                    Check.Equal(1, h.Balloons.Count, "图片超限应气泡一次");
                    Check.Contains("超过自动打包上限", h.Balloons[0].Text, "图片超限气泡文案");
                    Check.True(h.Clip.HasImage, "图片超限后原始 Bitmap 应保持");
                }
            }
        }

        // ------------------------------------------------------------------
        // 5. 分块发送
        // ------------------------------------------------------------------
        private static string MakeChunkFixture(out byte[] f1, out byte[] f2, out byte[] note, int size)
        {
            string root = Fixtures.Unique("chunk-src");
            string folder = Path.Combine(root, "大文件 目录");
            Directory.CreateDirectory(folder);
            // 随机字节经 zip + gzip 后仍接近原始大小；这里把随机字节转成 base64 文本，
            // 使载荷不可压缩且确定性（相同输入 → 相同压缩长度），信封大小可稳定预测。
            f1 = Fixtures.Random(size, 41);
            f2 = Fixtures.Random(size + 1000, 42);
            note = Fixtures.Utf8("分块测试");
            Fixtures.Write(Path.Combine(folder, "甲.bin"), f1);
            Fixtures.Write(Path.Combine(folder, "乙.bin"), f2);
            Fixtures.Write(Path.Combine(folder, "note.txt"), note);
            return folder;
        }

        public static void ChunkedSendWritesAllPartsOnceInOrder()
        {
            using (var h = new SenderHarness())
            {
                byte[] f1, f2, note;
                // 6 MB 随机数据：zip+gzip 后信封约 8 MB，按每块 3 MB 会拆成 3 块（非末块恰好 3 MB）。
                string folder = MakeChunkFixture(out f1, out f2, out note, 3 * 1024 * 1024);
                h.Settings.ChunkingEnabled = true;
                h.Settings.MaxAutoPackMegabytes = 10;
                h.Settings.ChunkThresholdMegabytes = 1;
                h.Settings.ChunkPayloadChars = 3 * 1024 * 1024;
                h.Settings.ChunkIntervalMs = 200;
                h.Settings.TextOnlyClipboardWrite = false; // 兼容模式关闭时每块都保留原始 FileDrop

                uint sequence = h.Clip.SetExternalFiles(folder);
                h.Handle();

                Check.True(h.Engine.IsSending, "HandleClipboard 返回后应处于分块发送状态");
                Check.Equal(1, h.Clip.WriteCount, "HandleClipboard 返回时应只写了第 1 块");
                Check.Equal(1, h.Balloons.Count, "开头应只有一次气泡");
                Check.Contains("分块发送 1/", h.Balloons[0].Text, "开头气泡应提示分块发送 1/N");
                Check.Contains("已打包", h.Balloons[0].Text, "开头气泡应包含已打包信息");
                Check.False(h.Balloons[0].Text.Contains("轮"), "不再标注轮数（实际：" + h.Balloons[0].Text + "）");
                EnvelopePart first = EnvelopeTools.ParsePart(h.Clip.TextSnapshot);
                Check.Equal(1, first.Index, "第 1 次写入应为 P=1");
                Check.True(first.Total > 1, "测试夹具应被分成多块（实际 N=" + first.Total + "）");
                Check.True(first.Data.Length <= 3 * 1024 * 1024, "第 1 块 D 不应超过 3 MB 字符");
                Check.True(h.Clip.HasFileDropList, "第 1 块仍应保留 FileDrop");
                Check.Equal(h.Clip.Sequence, h.Access.LastOwnSequence, "第 1 块写入后应更新 LastOwnSequence");
                Check.True(h.Status.Count > 0 && h.Status[0] != null && h.Status[0].Contains("1/" + first.Total), "托盘状态应显示 1/N（实际：" + (h.Status.Count > 0 ? Convert.ToString(h.Status[0]) : "<空>") + "）");

                Check.True(Pump.Until(() => !h.Engine.IsSending, 30000), "分块发送应在 30 秒内完成");
                Check.Equal(2, h.Balloons.Count, "分块过程只有开头与完成两个气泡，不逐块刷屏");
                Check.Contains("分块发送完成", h.Balloons[1].Text, "完成气泡应说明分块发送完成");
                Check.False(h.Balloons[1].Text.Contains("轮"), "完成气泡不再说明轮数");
                Check.Contains("重发上一个文件", h.Balloons[1].Text, "完成气泡应提示缺块时可重发");

                int total = first.Total;
                Check.Equal(total, h.Clip.WriteCount, "单遍发送：写入次数应等于总块数，不循环重发");
                Check.True(total >= 2, "应至少 2 块");

                var parts = new List<EnvelopePart>();
                for (int i = 0; i < h.Clip.WriteCount; i++)
                {
                    ClipboardWriteRecord record = h.Clip.Writes[i];
                    EnvelopePart part = EnvelopeTools.ParsePart(record.Text);
                    Check.Equal(i + 1, part.Index, "第 " + (i + 1) + " 次写入的 P 应为 " + (i + 1));
                    Check.Equal(total, part.Total, "N 应一致");
                    Check.Equal(first.Id, part.Id, "Id 应一致");
                    Check.Equal(TransferKind.Files, part.Kind, "类型应一致");
                    Check.Equal("大文件 目录", part.Name, "Name 应一致");
                    Check.True(part.Data.Length <= 3 * 1024 * 1024, "每块 D 字符数不应超过 3 MB（实际 " + part.Data.Length + "）");
                    Check.SequenceEqual(new[] { folder }, record.FilePaths, "每块写入都应保留原始 FileDrop");
                    Check.True(record.HasFileDrop, "每块写入都应含 FileDrop 格式");
                    parts.Add(part);
                }

                // 全部发完 1.5 秒内（纯文本还原窗口之前）不应循环重发第 1 块。
                Pump.For(1500);
                Check.Equal(total, h.Clip.WriteCount, "发送完成后不应自动再发一轮");

                Check.Equal(h.Clip.Sequence, h.Access.LastOwnSequence, "全部完成后 LastOwnSequence 应为最后一块的序列号");
                for (int i = 0; i < parts.Count - 1; i++)
                {
                    Check.Equal(3 * 1024 * 1024, parts[i].Data.Length, "非末块的 D 应恰好为 3 MB 字符");
                }

                Check.True(h.Engine.HasLastJob, "完成后应保留可重发的上次发送");
                Check.Equal("大文件 目录", h.Engine.LastJobName, "上次发送名称应一致");
                Check.Null(h.Status[h.Status.Count - 1], "完成后托盘状态应复位");

                TransferPackage package = EnvelopeTools.Assemble(h.Clip.Writes.Select(w => w.Text), out AssemblyResult last);
                Check.True(last.Complete, "拼起来的各块应能组装完成");
                Check.Equal("大文件 目录", package.Name, "组装后的名称应一致");
                string outDir = Path.Combine(Path.GetDirectoryName(Path.GetDirectoryName(folder)), "chunk-extracted");
                ArchiveHelper.ExtractToDirectory(package.Payload, outDir);
                Check.SequenceEqual(f1, File.ReadAllBytes(Path.Combine(outDir, "大文件 目录", "甲.bin")), "分块还原后的 甲.bin 应一致");
                Check.SequenceEqual(f2, File.ReadAllBytes(Path.Combine(outDir, "大文件 目录", "乙.bin")), "分块还原后的 乙.bin 应一致");
                Check.SequenceEqual(note, File.ReadAllBytes(Path.Combine(outDir, "大文件 目录", "note.txt")), "分块还原后的 note.txt 应一致");
            }
        }

        /// <summary>分块阈值：信封不超过阈值时整份一次写入，超过才分块。</summary>
        public static void ChunkThresholdDecidesWhetherToSplit()
        {
            using (var h = new SenderHarness())
            {
                byte[] f1, f2, note;
                string folder = MakeChunkFixture(out f1, out f2, out note, 26000);
                h.Settings.ChunkingEnabled = true;
                h.Settings.ChunkIntervalMs = 200;
                // 阈值设为上限：信封约 72 KB 未超过 100 MB → 单块写完（即使每块只有 3 MB）。
                h.Settings.ChunkThresholdMegabytes = 100;
                h.Settings.ChunkPayloadChars = 3 * 1024 * 1024;
                h.Settings.TextOnlyClipboardWrite = false;

                h.Clip.SetExternalFiles(folder);
                h.Handle();
                Check.False(h.Engine.IsSending, "未超过阈值时应单块一次写完");
                Check.Equal(1, h.Clip.WriteCount, "未超过阈值只写一次");
                EnvelopePart single = EnvelopeTools.ParsePart(h.Clip.TextSnapshot);
                Check.Equal(1, single.Total, "未超过阈值应为 N=1");
                Check.True(single.Data.Length > 30000, "单块信封的 D 应保持整份（未分块）");
                Pump.For(600);
                Check.Equal(1, h.Clip.WriteCount, "单块信封写完后不应再被定时器重写");
                Check.Equal(single.Id, EnvelopeTools.ParsePart(h.Clip.TextSnapshot).Id, "单块信封内容不应变化（定时器不应误发）");

                // 阈值 1 MB：4 MB 随机数据（zip+gzip 后约 4 MB base64）→ 超过阈值必须分块。
                h.Balloons.Clear();
                h.Clip.ResetWrites();
                h.Settings.ChunkThresholdMegabytes = 1;
                byte[] big = Fixtures.Random(4 * 1024 * 1024, 29);
                string bigFile = Path.Combine(Path.GetDirectoryName(Path.GetDirectoryName(folder)), "大文件-阈值.bin");
                Fixtures.Write(bigFile, big);
                h.Settings.MaxAutoPackMegabytes = 10;
                h.Settings.TextOnlyClipboardWrite = true;
                h.Clip.SetExternalFiles(bigFile);
                h.Handle();
                EnvelopePart first = EnvelopeTools.ParsePart(h.Clip.TextSnapshot);
                Check.True(first.Total > 1, "超过阈值应分块（实际 N=" + first.Total + "）");
                Check.True(h.Engine.IsSending, "超过阈值应进入分块发送");
                Check.True(Pump.Until(() => !h.Engine.IsSending, 120000), "分块发送应在时限内完成");
                Check.Equal(first.Total, h.Clip.WriteCount, "单遍写完 N 块");
                Check.False(h.Clip.HasFileDropList, "默认纯文本写入模式下分块后还原本地文件");
            }
        }
        /// <summary>分块期间用户又复制了别的内容：立即中断并提示，不覆盖用户内容；保留为上次发送可重发。</summary>
        public static void ChunkedSendAbortsOnExternalCopyThenResumes()
        {
            using (var h = new SenderHarness())
            {
                byte[] f1, f2, note;
                // 6 MB 随机数据 → 信封约 8 MB → 按每块 3 MB 拆成 3 块，间隔 200 ms，足够在中途插入外部复制。
                string folder = MakeChunkFixture(out f1, out f2, out note, 3 * 1024 * 1024);
                h.Settings.ChunkingEnabled = true;
                h.Settings.MaxAutoPackMegabytes = 10;
                h.Settings.ChunkThresholdMegabytes = 1;
                h.Settings.ChunkPayloadChars = 3 * 1024 * 1024;
                h.Settings.ChunkIntervalMs = 200;
                h.Settings.TextOnlyClipboardWrite = false;

                h.Clip.SetExternalFiles(folder);
                h.Handle();
                Check.True(h.Engine.IsSending, "应进入分块发送状态");
                Check.True(Pump.Until(() => h.Clip.WriteCount >= 2, 4000), "至少应发出第 2 块");
                EnvelopePart first = EnvelopeTools.ParsePart(h.Clip.Writes[0].Text);
                Check.True(first.Total >= 3, "夹具应至少分成 3 块（实际 N=" + first.Total + "）");

                int writesBefore = h.Clip.WriteCount;
                uint externalSequence = h.Clip.SetExternalText("外部新内容，中断后不应被覆盖");
                h.Engine.NotifyExternalCopy();

                Check.False(h.Engine.IsSending, "检测到外部复制应立即中断分块发送");
                Pump.For(600);
                Check.Equal(writesBefore, h.Clip.WriteCount, "中断后不应再写入任何分块");
                Check.Equal("外部新内容，中断后不应被覆盖", h.Clip.TextSnapshot, "用户的新内容不应被覆盖");
                Check.Equal(externalSequence, h.Clip.Sequence, "用户的新内容序列号应保持不变");
                Check.Equal(2, h.Balloons.Count, "应有开头气泡 + 中断气泡");
                Check.Contains("发送已中断", h.Balloons[1].Text, "中断气泡应说明发送已中断");
                Check.Contains("检测到新的复制", h.Balloons[1].Text, "中断气泡应说明检测到新的复制");
                Check.Contains("已发 " + writesBefore + "/" + first.Total, h.Balloons[1].Text, "中断气泡应显示已发块数");
                Check.Contains("重发上一个文件", h.Balloons[1].Text, "中断气泡应提示可重发");
                Check.True(h.Engine.HasLastJob && h.Engine.LastJobName == "大文件 目录", "被中断的任务应保留为上次发送以便重发");
                Check.Null(h.Status[h.Status.Count - 1], "中断后托盘状态应复位");

                // 定时器自检路径：不调用 NotifyExternalCopy，只改序列号，下一次 tick 也应中断。
                h.Balloons.Clear();
                h.Clip.ResetWrites();
                h.Clip.SetExternalFiles(folder);
                h.Handle();
                Check.True(Pump.Until(() => h.Clip.WriteCount >= 1, 4000), "重新发送应发出第 1 块");
                int w2 = h.Clip.WriteCount;
                h.Clip.SetExternalText("又一个新的复制");
                Check.True(Pump.Until(() => !h.Engine.IsSending, 4000), "定时器发现序列号变化后应中断");
                Pump.For(400);
                Check.Equal(w2, h.Clip.WriteCount, "中断后不应再写分块");
                Check.Equal("又一个新的复制", h.Clip.TextSnapshot, "用户内容不应被覆盖");
                Check.Contains("发送已中断", h.Balloons[h.Balloons.Count - 1].Text, "应有中断气泡");

                // 手动重发：整组再写一遍并最终完成。
                h.Balloons.Clear();
                Check.True(h.Engine.ResendLast(), "中断后的任务应可重发");
                Check.True(Pump.Until(() => !h.Engine.IsSending, 30000), "重发应能完成");
                EnvelopePart last = EnvelopeTools.ParsePart(h.Clip.TextSnapshot);
                Check.Equal(last.Total, last.Index, "重发最后一块应为 P=N");
                Check.Contains("分块发送完成", h.Balloons[h.Balloons.Count - 1].Text, "重发完成应有完成气泡");
            }
        }

        public static void ChunkedSendCancelStopsImmediately()
        {
            using (var h = new SenderHarness())
            {
                byte[] f1, f2, note;
                string folder = MakeChunkFixture(out f1, out f2, out note, 3 * 1024 * 1024);
                h.Settings.ChunkingEnabled = true;
                h.Settings.MaxAutoPackMegabytes = 10;
                h.Settings.ChunkThresholdMegabytes = 1;
                h.Settings.ChunkPayloadChars = 3 * 1024 * 1024;
                h.Settings.ChunkIntervalMs = 200;
                h.Settings.TextOnlyClipboardWrite = false;

                h.Clip.SetExternalFiles(folder);
                h.Handle();
                Check.True(Pump.Until(() => h.Clip.WriteCount >= 2, 4000), "至少应发出第 2 块");

                int writesBefore = h.Clip.WriteCount;
                int balloonsBefore = h.Balloons.Count;
                uint lastOwn = h.Access.LastOwnSequence;
                h.Engine.Cancel();

                Check.False(h.Engine.IsSending, "Cancel 后 IsSending 应为 false");
                Pump.For(700);
                Check.Equal(writesBefore, h.Clip.WriteCount, "Cancel 后不应再写入任何分块");
                Check.Equal(lastOwn, h.Access.LastOwnSequence, "Cancel 不应更新 LastOwnSequence");
                Check.Equal(balloonsBefore, h.Balloons.Count, "Cancel 不应新增气泡");
            }
        }
        public static void ChunkWriteFailureStopsAndReports()
        {
            using (var h = new SenderHarness())
            {
                byte[] f1, f2, note;
                string folder = MakeChunkFixture(out f1, out f2, out note, 420000);
                h.Settings.ChunkingEnabled = true;
                h.Settings.MaxAutoPackMegabytes = 10;
                h.Settings.ChunkThresholdMegabytes = 1;
                h.Settings.ChunkPayloadChars = 3 * 1024 * 1024;
                h.Settings.ChunkIntervalMs = 200;
                h.Settings.TextOnlyClipboardWrite = false;

                h.Clip.SetExternalFiles(folder);
                h.Handle();
                Check.True(h.Engine.IsSending, "应进入分块发送状态");
                int writesAfterFirst = h.Clip.WriteCount;

                h.Clip.ThrowOnWrite = true;
                Check.True(Pump.Until(() => !h.Engine.IsSending, 5000), "分块写入失败后应停止并退出分块状态");
                Check.Equal(writesAfterFirst, h.Clip.WriteCount, "失败后不应再有成功写入");
                Check.Equal(2, h.Balloons.Count, "应有开头气泡 + 写入失败气泡");
                Check.Contains("分块发送失败", h.Balloons[h.Balloons.Count - 1].Text, "失败气泡应说明分块发送失败");
                Check.Contains("已停止", h.Balloons[h.Balloons.Count - 1].Text, "失败气泡应说明已停止");
                Check.Contains("第 2/", h.Balloons[h.Balloons.Count - 1].Text, "失败气泡应指出卡在哪一块");
                Check.False(h.Engine.HasLastJob, "写入失败的任务不保留为可重发");
                h.Clip.ThrowOnWrite = false;
            }
        }
        public static void QueueRunsJobsBackToBack()
        {
            using (var h = new SenderHarness())
            {
                byte[] f1, f2, note;
                string folder = MakeChunkFixture(out f1, out f2, out note, 3 * 1024 * 1024);
                h.Settings.ChunkingEnabled = true;
                h.Settings.MaxAutoPackMegabytes = 10;
                h.Settings.ChunkThresholdMegabytes = 1;
                h.Settings.ChunkPayloadChars = 3 * 1024 * 1024;
                h.Settings.ChunkIntervalMs = 200;
                h.Settings.TextOnlyClipboardWrite = false;

                h.Clip.SetExternalFiles(folder);
                h.Handle();
                Check.True(Pump.Until(() => h.Clip.WriteCount >= 2, 4000), "至少应发出第 2 块");
                EnvelopePart first = EnvelopeTools.ParsePart(h.Clip.Writes[0].Text);
                Check.True(first.Total >= 3, "夹具应至少分成 3 块（实际 N=" + first.Total + "）");
                int writesBeforeSmall = h.Clip.WriteCount;

                // 分块发送期间又复制了一个小文件：按语义当前分块任务中断并提示，小文件随后照常打包发送（不覆盖用户新内容）。
                string smallPath = Path.Combine(Path.GetDirectoryName(Path.GetDirectoryName(folder)), "小文件.txt");
                Fixtures.Write(smallPath, Fixtures.Utf8("排队的小文件"));
                h.Clip.SetExternalFiles(smallPath);
                h.Engine.NotifyExternalCopy();

                Check.False(h.Engine.IsSending, "中断后不应再有分块任务在发送");
                Check.True(h.Balloons.Any(b => b.Text.Contains("发送已中断")), "应提示分块发送已中断（实际：" + string.Join(" | ", h.Balloons.Select(b => b.Text)) + "）");
                Check.True(h.Engine.HasLastJob && h.Engine.LastJobName == "大文件 目录", "被中断的大文件应保留为上次发送");

                // 接收新内容：纯文本的新文件进入并立即单块发送。
                h.Balloons.Clear();
                h.Handle();
                Check.False(h.Engine.IsSending, "小文件应单块发送完成");
                Check.Equal(writesBeforeSmall + 1, h.Clip.WriteCount, "中断后只应多写小文件 1 块");
                EnvelopePart lastPart = EnvelopeTools.ParsePart(h.Clip.Writes[h.Clip.WriteCount - 1].Text);
                Check.Equal(1, lastPart.Index, "小文件应为单块 P=1");
                Check.Equal(1, lastPart.Total, "小文件应为单块 N=1");
                Check.Equal("小文件.txt", lastPart.Name, "小文件名称应一致");
                Check.True(h.Engine.HasLastJob, "小文件完成后应保留为上次发送");
                Check.Equal("小文件.txt", h.Engine.LastJobName, "上次发送应为小文件");
            }
        }
        public static void TextOnlyWriteOmitsFileDrop()
        {
            using (var h = new SenderHarness())
            {
                // TextOnlyClipboardWrite=true（产品默认）：只写纯文本信封，不附带 FileDrop/位图（兼容只转发文本的通道）。
                byte[] f1, f2, note;
                string folder = MakeChunkFixture(out f1, out f2, out note, 420000);
                h.Settings.ChunkingEnabled = true;
                h.Settings.MaxAutoPackMegabytes = 10;
                h.Settings.ChunkThresholdMegabytes = 1;
                h.Settings.ChunkPayloadChars = 3 * 1024 * 1024;
                h.Settings.ChunkIntervalMs = 200;
                h.Settings.TextOnlyClipboardWrite = true;
                Check.True(new AppSettings().TextOnlyClipboardWrite, "产品默认应为纯文本写入模式");

                h.Clip.SetExternalFiles(folder);
                h.Handle();
                Check.True(Pump.Until(() => !h.Engine.IsSending, 30000), "分块发送应完成");
                Check.True(h.Clip.WriteCount >= 2, "夹具应分成多块");
                foreach (ClipboardWriteRecord record in h.Clip.Writes)
                {
                    Check.False(record.HasFileDrop, "纯文本模式不应附带 FileDrop");
                    Check.True(record.FilePaths == null || record.FilePaths.Length == 0, "纯文本模式不应残留文件路径");
                    EnvelopePart part = EnvelopeTools.ParsePart(record.Text);
                    Check.True(part.Data.Length > 0, "每块都应有数据");
                }

                int writesAfterChunks = h.Clip.WriteCount;
                Check.False(h.Clip.HasFileDropList, "分块写入期间剪贴板不应有 FileDrop");
                // 全部发完约 1.5 秒后：把原始文件写回剪贴板（本机 Ctrl+V 仍是原生文件）。
                Check.True(Pump.Until(() => h.Clip.HasFileDropList, 5000), "发送完成后应还原本地剪贴板内容");
                Check.Equal(writesAfterChunks + 1, h.Clip.WriteCount, "还原只应额外写一次");
                Check.True(h.Clip.Writes[h.Clip.WriteCount - 1].HasFileDrop, "还原写入应含 FileDrop");
                Check.SequenceEqual(new[] { folder }, h.Clip.FilePathsSnapshot, "还原的 FileDrop 应为原始路径");
                Check.Equal(h.Clip.Sequence, h.Access.LastOwnSequence, "还原写入应记录为自有序列号");

                // 图片同样只写文本信封。
                using (Bitmap image = Images.Opaque(64, 64))
                {
                    h.Balloons.Clear();
                    Pump.For(2000); // 等上一轮的原文件还原完成，避免干扰计数
                    h.Clip.ResetWrites();
                    h.Clip.SetExternalImage(image);
                    h.Handle();
                    Check.True(Pump.Until(() => !h.Engine.IsSending, 30000), "图片发送应完成");
                    ClipboardWriteRecord last = h.Clip.Writes[h.Clip.WriteCount - 1];
                    Check.False(last.HasFileDrop, "纯文本模式写图片信封也不应附带 FileDrop/位图");
                    Check.Equal(TransferKind.Image, EnvelopeTools.ParsePart(last.Text).Kind, "图片信封类型应为 Image");
                    // 单块信封同样在约 1.5 秒后还原原始位图。
                    Check.True(Pump.Until(() => h.Clip.HasImage, 5000), "单块图片信封发送完成后应还原本地位图");
                }
            }
        }

        public static void ResendLastReplaysCarousel()
        {
            using (var h = new SenderHarness())
            {
                byte[] f1, f2, note;
                string folder = MakeChunkFixture(out f1, out f2, out note, 420000);
                h.Settings.ChunkingEnabled = true;
                h.Settings.MaxAutoPackMegabytes = 10;
                h.Settings.ChunkThresholdMegabytes = 1;
                h.Settings.ChunkPayloadChars = 3 * 1024 * 1024;
                h.Settings.ChunkIntervalMs = 200;
                h.Settings.TextOnlyClipboardWrite = false;

                h.Clip.SetExternalFiles(folder);
                h.Handle();
                Check.True(Pump.Until(() => !h.Engine.IsSending, 30000), "首次分块发送应完成");
                int firstRun = h.Clip.WriteCount;
                int total = EnvelopeTools.ParsePart(h.Clip.Writes[0].Text).Total;
                Check.True(h.Engine.HasLastJob && h.Engine.LastJobName == "大文件 目录", "完成后应保留上次发送");

                Check.True(h.Engine.ResendLast(), "有上次发送时应可重发");
                Check.True(h.Engine.IsSending, "重发应进入发送状态");
                Check.True(h.Balloons.Any(b => b.Text.Contains("重新发送")), "重发应有气泡（实际：" + string.Join(" | ", h.Balloons.Select(b => b.Text)) + "）");
                Check.Equal(firstRun + 1, h.Clip.WriteCount, "重发应立即写入第 1 块");

                Check.True(Pump.Until(() => !h.Engine.IsSending, 30000), "重发应在 30 秒内完成");
                Check.Equal(firstRun * 2, h.Clip.WriteCount, "重发应再写一遍全部分块");
                EnvelopePart lastPart = EnvelopeTools.ParsePart(h.Clip.Writes[h.Clip.WriteCount - 1].Text);
                Check.Equal(total, lastPart.Index, "重发最后一块应为 P=N");

                h.Settings.Mode = BridgeModes.Receiver;
                Check.False(h.Engine.ResendLast(), "接收端模式下不应重发");
            }
        }
        public static void TextOnlyRestoresNativeAfterSend()
        {
            using (var h = new SenderHarness())
            {
                string file = Path.Combine(Fixtures.Unique("restore-send"), "还原.txt");
                Fixtures.Write(file, Fixtures.Utf8("还原内容"));
                h.Settings.TextOnlyClipboardWrite = true;
                h.Settings.RestoreNativeAfterSend = true;
                h.Settings.ChunkingEnabled = false;

                h.Clip.SetExternalFiles(file);
                h.Handle();
                Check.Equal(1, h.Clip.WriteCount, "先写一次纯文本信封");
                Check.False(h.Clip.HasFileDropList, "纯文本信封写入时不附带 FileDrop");
                Check.True(h.Clip.TextSnapshot != null && EnvelopeCodec.LooksLikeEnvelope(h.Clip.TextSnapshot), "剪贴板先是信封文本");

                Check.True(Pump.Until(() => h.Clip.HasFileDropList, 5000), "约 1.5 秒后应把原始文件写回剪贴板");
                Check.Equal(2, h.Clip.WriteCount, "还原只写一次");
                Check.SequenceEqual(new[] { file }, h.Clip.FilePathsSnapshot, "FileDrop 应为原始文件路径");
                Check.Null(h.Clip.TextSnapshot, "还原后剪贴板不应再带信封文本");
                Check.Equal(h.Clip.Sequence, h.Access.LastOwnSequence, "还原写入应记为自有序列号");

                // 还原前用户又复制了别的内容：不能覆盖。
                h.Clip.ResetWrites();
                h.Balloons.Clear();
                h.Clip.SetExternalFiles(file);
                h.Handle();
                Check.Equal(1, h.Clip.WriteCount, "再次写入纯文本信封");
                h.Clip.SetExternalText("用户的新内容");
                Pump.For(2200);
                Check.Equal("用户的新内容", h.Clip.TextSnapshot, "用户的新内容不应被还原覆盖");
                Check.Equal(1, h.Clip.WriteCount, "序列号变化后不应再写剪贴板");

                // 关闭“发送后还原”：不写回。
                h.Clip.ResetWrites();
                h.Settings.RestoreNativeAfterSend = false;
                h.Clip.SetExternalFiles(file);
                h.Handle();
                Check.Equal(1, h.Clip.WriteCount, "关闭还原时只写信封");
                Pump.For(2200);
                Check.Equal(1, h.Clip.WriteCount, "关闭还原后不应再写剪贴板");
                Check.False(h.Clip.HasFileDropList, "关闭还原后剪贴板不应出现 FileDrop");

                // 非纯文本兼容模式：原格式随信封一起写入，不需要额外还原。
                h.Clip.ResetWrites();
                h.Settings.RestoreNativeAfterSend = true;
                h.Settings.TextOnlyClipboardWrite = false;
                h.Clip.SetExternalFiles(file);
                h.Handle();
                Check.Equal(1, h.Clip.WriteCount, "兼容模式写一次即可");
                Check.True(h.Clip.HasFileDropList, "兼容模式信封自带 FileDrop");
                Pump.For(2200);
                Check.Equal(1, h.Clip.WriteCount, "兼容模式不应再次还原");
            }
        }
        // ------------------------------------------------------------------
        // 模式与边界
        // ------------------------------------------------------------------
        public static void ReceiverModeIgnoresClipboardCompletely()
        {
            using (var h = new SenderHarness())
            {
                h.Settings.Mode = BridgeModes.Receiver;
                string file = Path.Combine(Fixtures.Unique("recv-mode"), "a.txt");
                Fixtures.Write(file, Fixtures.Utf8("x"));

                uint s = h.Clip.SetExternalFiles(file);
                Check.DoesNotThrow(() => h.Handle(), "接收端模式下 HandleClipboard 不应抛");
                Check.Equal(0, h.Clip.WriteCount, "接收端模式下不应写入");
                Check.Equal(s, h.Clip.Sequence, "接收端模式下序列号不应变化");

                using (Bitmap image = Images.Opaque(8, 8))
                {
                    s = h.Clip.SetExternalImage(image);
                    Check.DoesNotThrow(() => h.Handle(), "接收端模式下图片也不应处理");
                    Check.Equal(0, h.Clip.WriteCount, "接收端模式下图片不应写入");
                    Check.Equal(s, h.Clip.Sequence, "接收端模式下图片序列号不应变化");
                }

                s = h.Clip.SetExternalText("plain text");
                h.Handle();
                Check.Equal(0, h.Clip.WriteCount, "接收端模式下纯文本不应写入");
                Check.Equal("plain text", h.Clip.TextSnapshot, "纯文本应保持");
                Check.Equal(0, h.Balloons.Count, "接收端模式下不应有气泡");
            }
        }

        public static void EdgeCasesAndReadPhaseExceptions()
        {
            using (var h = new SenderHarness())
            {
                // 空 FileDrop 列表
                h.Clip.SetExternalFiles(new string[0]);
                Check.DoesNotThrow(() => h.Handle(), "空 FileDrop 列表不应抛");
                Check.Equal(0, h.Clip.WriteCount, "空列表不应写入");
                Check.Equal(0, h.Balloons.Count, "空列表不应气泡");

                // 仅空白路径
                h.Clip.SetExternalFiles("   ", "");
                Check.DoesNotThrow(() => h.Handle(), "仅空白路径不应抛");
                Check.Equal(0, h.Clip.WriteCount, "仅空白路径不应写入");

                // 不存在的路径：打包阶段被捕获，不向调用方抛
                string missing = Path.Combine(QaEnv.WorkDir, "不存在的文件-" + Guid.NewGuid().ToString("N") + ".bin");
                uint s = h.Clip.SetExternalFiles(missing);
                Check.DoesNotThrow(() => h.Handle(), "缺失文件路径不应向调用方抛（打包阶段应被捕获）");
                Check.Equal(0, h.Clip.WriteCount, "缺失路径不应写入");
                Check.Equal(s, h.Clip.Sequence, "缺失路径不应改变剪贴板");
                Check.Equal(1, h.Balloons.Count, "缺失路径应气泡一次");
                Check.Contains("打包失败", h.Balloons[0].Text, "缺失路径气泡应为打包失败");

                // 有效 + 缺失混合：当前设计为整体放弃并气泡（记录，不视为契约违背）
                string root = Fixtures.Unique("mixed");
                string good = Path.Combine(root, "good.txt");
                Fixtures.Write(good, Fixtures.Utf8("good"));
                h.Balloons.Clear();
                s = h.Clip.SetExternalFiles(good, missing);
                Check.DoesNotThrow(() => h.Handle(), "有效+缺失混合路径不应抛");
                Check.Equal(0, h.Clip.WriteCount, "混合路径时整包放弃，不应写入");
                Check.Equal(1, h.Balloons.Count, "混合路径应气泡一次");
                Check.Contains("打包失败", h.Balloons[0].Text, "混合路径气泡应为打包失败");

                // 读取阶段 ExternalException 按契约向上抛，由上层重试。
                h.Balloons.Clear();
                s = h.Clip.SetExternalFiles(good);
                h.Clip.FailFileDropListReads = 1;
                Check.Throws<ExternalException>(() => h.Handle(), "读取阶段 ExternalException 应向上抛给调用方重试");
                Check.Equal(0, h.Clip.WriteCount, "读取失败不应写入");
                Check.Equal(0u, h.Access.LastOwnSequence, "读取失败不应记录自有写入");

                h.Handle();
                Check.Equal(1, h.Clip.WriteCount, "上层重试读取成功后应写入信封");
                Check.True(EnvelopeCodec.LooksLikeEnvelope(h.Clip.TextSnapshot), "重试后剪贴板应为信封");

                // ContainsImage 读取阶段 ExternalException 同样向上抛。
                using (Bitmap image = Images.Opaque(8, 8))
                {
                    h.Clip.SetExternalImage(image);
                    h.Clip.FailContainsImage = true;
                    Check.Throws<ExternalException>(() => h.Handle(), "ContainsImage 读取阶段的 ExternalException 应向上抛");
                    h.Clip.FailContainsImage = false;
                    h.Handle();
                    Check.Equal(2, h.Clip.WriteCount, "恢复读取后应写入图片信封");
                }

                // GetImage 返回 null：安全跳过，不抛。
                using (Bitmap image = Images.Opaque(8, 8))
                {
                    h.Clip.SetExternalImage(image);
                    h.Clip.ForceNullImage = true;
                    Check.DoesNotThrow(() => h.Handle(), "GetImage 返回 null 不应抛");
                    Check.Equal(2, h.Clip.WriteCount, "GetImage 为 null 时不应写入");
                    h.Clip.ForceNullImage = false;
                }
            }
        }

        public static void WriteFailureIsReportedNotThrown()
        {
            using (var h = new SenderHarness())
            {
                string file = Path.Combine(Fixtures.Unique("write-fail"), "a.txt");
                Fixtures.Write(file, Fixtures.Utf8("write-fail"));
                h.Clip.SetExternalFiles(file);
                h.Clip.ThrowOnWrite = true;
                uint before = h.Clip.Sequence;

                Check.DoesNotThrow(() => h.Handle(), "写入剪贴板失败不应向调用方抛异常");
                Check.Equal(0, h.Clip.WriteCount, "写入失败不应记录成功写入");
                Check.Equal(before, h.Clip.Sequence, "写入失败不应改变剪贴板");
                Check.Equal(0u, h.Access.LastOwnSequence, "写入失败不应更新 LastOwnSequence");
                Check.Equal(1, h.Balloons.Count, "写入失败应气泡一次");
                Check.Contains("写入剪贴板失败", h.Balloons[0].Text, "写入失败气泡文案");

                h.Clip.ThrowOnWrite = false;
                h.Handle();
                Check.Equal(1, h.Clip.WriteCount, "故障恢复后应能正常写入");
                Check.True(EnvelopeCodec.LooksLikeEnvelope(h.Clip.TextSnapshot), "恢复后应生成信封");
            }
        }

        public static void ReadPhaseThenSequenceChangedAbortsWrite()
        {
            using (var h = new SenderHarness())
            {
                string folder = Path.Combine(Fixtures.Unique("race"), "race-folder");
                byte[] data = Fixtures.Random(200000, 51);
                Fixtures.Write(Path.Combine(folder, "race.bin"), data);
                h.Settings.ChunkingEnabled = false;

                h.Clip.SetExternalFiles(folder);
                // 读取 FileDrop 之后、编码/写入之前，用户又复制了别的内容。
                h.Clip.AfterGetFileDropList = () => h.Clip.SetExternalText("用户又复制的新内容");

                h.Handle();

                Check.Equal(0, h.Clip.WriteCount, "打包期间序列号变化应放弃写入信封");
                Check.Equal("用户又复制的新内容", h.Clip.TextSnapshot, "新的剪贴板内容不应被覆盖");
                Check.Equal(0u, h.Access.LastOwnSequence, "放弃写入不应更新 LastOwnSequence");
                Check.Equal(0, h.Balloons.Count, "放弃写入不应气泡（不是失败）");
            }
        }    }
}
