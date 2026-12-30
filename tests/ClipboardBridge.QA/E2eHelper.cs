using System;
using System.Collections.Generic;
using System.Collections.Specialized;
using System.Drawing;
using System.Drawing.Imaging;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Web.Script.Serialization;
using System.Windows.Forms;
using ClipboardBridge.Core;
using ClipboardBridge.Native;

namespace ClipboardBridge.QA
{
    /// <summary>
    /// 真实剪贴板端到端辅助命令（由 qa\e2e-real.ps1 调用，每条命令独立进程、STA）。
    /// 只做“用户手工操作”对应的剪贴板读写/组合键发送/信封生成/快照恢复，不包含被测产品的任何逻辑。
    /// </summary>
    internal static class E2eHelper
    {
        private static readonly JavaScriptSerializer Json = new JavaScriptSerializer();
        private static readonly UTF8Encoding Utf8 = new UTF8Encoding(false);

        [DllImport("user32.dll")]
        private static extern void keybd_event(byte virtualKey, byte scanCode, uint flags, UIntPtr extraInfo);

        [DllImport("user32.dll")]
        private static extern IntPtr GetForegroundWindow();

        [DllImport("user32.dll")]
        private static extern IntPtr GetOpenClipboardWindow();

        [DllImport("user32.dll")]
        private static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint processId);

        private static string DescribeClipboardOwner()
        {
            try
            {
                IntPtr owner = GetOpenClipboardWindow();
                if (owner == IntPtr.Zero)
                {
                    return " clipboardOwner=<none>";
                }

                uint pid;
                GetWindowThreadProcessId(owner, out pid);
                try
                {
                    return " clipboardOwner=" + System.Diagnostics.Process.GetProcessById((int)pid).ProcessName + "(" + pid + ")";
                }
                catch
                {
                    return " clipboardOwnerPid=" + pid;
                }
            }
            catch
            {
                return " clipboardOwner=<unknown>";
            }
        }

        public static int Run(string[] args)
        {
            try
            {
                if (args.Length < 2)
                {
                    Console.Error.WriteLine("usage: --helper <command> ...");
                    return 2;
                }

                switch (args[1])
                {
                    case "set-files": return SetFiles(args);
                    case "set-image": return SetImage(args);
                    case "set-png-only": return SetPngOnly(args);
                    case "set-text-file": return SetTextFile(args);
                    case "dump": return Dump(args);
                    case "snapshot": return Snapshot(args);
                    case "restore": return Restore(args);
                    case "make-envelope": return MakeEnvelope(args);
                    case "make-png": return MakePng(args);
                    case "send-hotkey": return SendHotkey(args);
                    case "foreground":
                        Console.WriteLine(GetForegroundWindow().ToInt64());
                        return 0;
                    default:
                        Console.Error.WriteLine("unknown helper command: " + args[1]);
                        return 2;
                }
            }
            catch (Exception ex)
            {
                Console.Error.WriteLine("[HELPER-ERROR] " + ex.GetType().Name + ": " + ex.Message + DescribeClipboardOwner());
                return 1;
            }
        }

        // ==================================================================
        // 剪贴板写入（模拟用户复制）
        // ==================================================================
        private static int SetFiles(string[] args)
        {
            var list = new StringCollection();
            foreach (string path in args.Skip(2))
            {
                list.Add(path);
            }

            var data = new DataObject();
            data.SetFileDropList(list);
            Clipboard.SetDataObject(data, true, 10, 50);
            Console.WriteLine("OK");
            return 0;
        }

        private static int SetImage(string[] args)
        {
            if (args.Length < 3)
            {
                throw new ArgumentException("set-image <pngPath>");
            }

            using (var loaded = new Bitmap(args[2]))
            {
                var clone = new Bitmap(loaded);
                try
                {
                    var data = new DataObject();
                    data.SetImage(clone);
                    Clipboard.SetDataObject(data, true, 10, 50);
                }
                finally
                {
                    clone.Dispose();
                }
            }

            Console.WriteLine("OK");
            return 0;
        }

        /// <summary>模拟 Snipaste 关闭“以 Windows Bitmap 格式复制图片”后只剩 PNG 的剪贴板（可选附加格式名）。</summary>
        private static int SetPngOnly(string[] args)
        {
            if (args.Length < 3)
            {
                throw new ArgumentException("set-png-only <pngPath> [extraFormat ...]");
            }

            byte[] bytes = File.ReadAllBytes(args[2]);
            var data = new DataObject();
            foreach (string format in args.Skip(3))
            {
                data.SetData(format, false, "qa-extra-format");
            }

            data.SetData("PNG", false, new MemoryStream(bytes, false));
            Clipboard.SetDataObject(data, true, 10, 50);
            Console.WriteLine("OK");
            return 0;
        }

        private static int SetTextFile(string[] args)
        {
            if (args.Length < 3)
            {
                throw new ArgumentException("set-text-file <textFile>");
            }

            string text = File.ReadAllText(args[2], Utf8);
            var data = new DataObject();
            data.SetText(text, TextDataFormat.UnicodeText);
            Clipboard.SetDataObject(data, true, 10, 50);
            Console.WriteLine("OK");
            return 0;
        }

        // ==================================================================
        // 剪贴板检查（不输出正文）
        // ==================================================================
        private static Dictionary<string, object> ReadClipboard(string requestPrefix, out string text, out Bitmap image, out string[] filePaths)
        {
            var dict = new Dictionary<string, object>();
            IDataObject data = null;
            string[] formats = new string[0];
            try
            {
                data = Clipboard.GetDataObject();
                if (data != null)
                {
                    formats = data.GetFormats(false);
                }
            }
            catch (Exception ex)
            {
                dict["dataObjectError"] = ex.Message;
            }

            dict["formats"] = formats;

            text = null;
            try
            {
                if (Clipboard.ContainsText(TextDataFormat.UnicodeText) || Clipboard.ContainsText())
                {
                    text = Clipboard.GetText(TextDataFormat.UnicodeText);
                    if (string.IsNullOrEmpty(text))
                    {
                        text = Clipboard.GetText();
                    }
                }
            }
            catch (Exception ex)
            {
                dict["textError"] = ex.Message;
            }

            dict["hasText"] = text != null;
            dict["textLength"] = text != null ? text.Length : 0;
            if (text != null && requestPrefix != null)
            {
                File.WriteAllText(requestPrefix + ".txt", text, Utf8);
            }

            filePaths = new string[0];
            bool hasFileDrop = false;
            try
            {
                if (Clipboard.ContainsFileDropList())
                {
                    StringCollection list = Clipboard.GetFileDropList();
                    filePaths = new string[list.Count];
                    list.CopyTo(filePaths, 0);
                    hasFileDrop = true;
                }
            }
            catch (Exception ex)
            {
                dict["fileDropError"] = ex.Message;
            }

            dict["hasFileDrop"] = hasFileDrop;
            dict["filePaths"] = filePaths;

            image = null;
            try
            {
                if (Clipboard.ContainsImage())
                {
                    Image clipboardImage = Clipboard.GetImage();
                    if (clipboardImage != null)
                    {
                        image = new Bitmap(clipboardImage);
                    }
                }
            }
            catch (Exception ex)
            {
                dict["imageError"] = ex.Message;
            }

            dict["hasImage"] = image != null;
            dict["imageWidth"] = image != null ? image.Width : 0;
            dict["imageHeight"] = image != null ? image.Height : 0;
            if (image != null && requestPrefix != null)
            {
                image.Save(requestPrefix + ".png", ImageFormat.Png);
            }

            try
            {
                dict["sequence"] = ClipboardSequence.Get();
            }
            catch (Exception ex)
            {
                dict["sequenceError"] = ex.Message;
            }

            dict["foreground"] = GetForegroundWindow().ToInt64();
            return dict;
        }

        private static int Dump(string[] args)
        {
            if (args.Length < 3)
            {
                throw new ArgumentException("dump <outJson>");
            }

            string outJson = args[2];
            string directory = Path.GetDirectoryName(Path.GetFullPath(outJson));
            if (!string.IsNullOrEmpty(directory))
            {
                Directory.CreateDirectory(directory);
            }

            string text;
            Bitmap image;
            string[] files;
            Dictionary<string, object> dict = ReadClipboard(outJson, out text, out image, out files);
            if (image != null)
            {
                image.Dispose();
            }

            File.WriteAllText(outJson, Json.Serialize(dict), Utf8);
            Console.WriteLine("OK " + dict["formats"].ToString());
            return 0;
        }

        private static int Snapshot(string[] args)
        {
            if (args.Length < 3)
            {
                throw new ArgumentException("snapshot <dir>");
            }

            string dir = args[2];
            Directory.CreateDirectory(dir);
            string text;
            Bitmap image;
            string[] files;
            Dictionary<string, object> dict = ReadClipboard(null, out text, out image, out files);
            dict["wasEmpty"] = ((string[])dict["formats"]).Length == 0;
            if (text != null)
            {
                File.WriteAllText(Path.Combine(dir, "text.txt"), text, Utf8);
            }

            if (files.Length > 0)
            {
                File.WriteAllLines(Path.Combine(dir, "files.txt"), files, Utf8);
            }

            if (image != null)
            {
                image.Save(Path.Combine(dir, "image.png"), ImageFormat.Png);
                image.Dispose();
            }

            File.WriteAllText(Path.Combine(dir, "meta.json"), Json.Serialize(dict), Utf8);
            Console.WriteLine("OK formats=" + string.Join(",", (string[])dict["formats"]));
            return 0;
        }

        private static int Restore(string[] args)
        {
            if (args.Length < 3)
            {
                throw new ArgumentException("restore <dir>");
            }

            string dir = args[2];
            string metaPath = Path.Combine(dir, "meta.json");
            if (!File.Exists(metaPath))
            {
                throw new FileNotFoundException("snapshot meta.json 不存在", metaPath);
            }

            var meta = (Dictionary<string, object>)Json.DeserializeObject(File.ReadAllText(metaPath, Utf8));
            bool wasEmpty = meta.ContainsKey("wasEmpty") && (bool)meta["wasEmpty"];

            string textPath = Path.Combine(dir, "text.txt");
            string filesPath = Path.Combine(dir, "files.txt");
            string imagePath = Path.Combine(dir, "image.png");
            bool hasText = File.Exists(textPath);
            bool hasFiles = File.Exists(filesPath);
            bool hasImage = File.Exists(imagePath);

            if (wasEmpty || (!hasText && !hasFiles && !hasImage))
            {
                Clipboard.Clear();
                Console.WriteLine("OK empty");
                return 0;
            }

            var data = new DataObject();
            if (hasFiles)
            {
                var list = new StringCollection();
                list.AddRange(File.ReadAllLines(filesPath, Utf8));
                data.SetFileDropList(list);
            }

            if (hasText)
            {
                data.SetText(File.ReadAllText(textPath, Utf8), TextDataFormat.UnicodeText);
            }

            Bitmap clone = null;
            try
            {
                if (hasImage)
                {
                    using (var loaded = new Bitmap(imagePath))
                    {
                        clone = new Bitmap(loaded);
                    }

                    data.SetImage(clone);
                }

                Clipboard.SetDataObject(data, true, 10, 50);
            }
            finally
            {
                if (clone != null)
                {
                    clone.Dispose();
                }
            }

            Console.WriteLine("OK text=" + hasText + " files=" + hasFiles + " image=" + hasImage);
            return 0;
        }

        // ==================================================================
        // 信封生成（Core，与产品同一实现）
        // ==================================================================
        private static int MakeEnvelope(string[] args)
        {
            if (args.Length < 6)
            {
                throw new ArgumentException("make-envelope <files|image|text> <outDir> <chunkChars> <payload...> [name]");
            }

            string kind = args[2];
            string outDir = args[3];
            int chunkChars = int.Parse(args[4]);
            Directory.CreateDirectory(outDir);

            TransferPackage package;
            if (kind == "files")
            {
                package = ArchiveHelper.PackPaths(args.Skip(5).ToList());
            }
            else if (kind == "image")
            {
                string path = args[5];
                string name = args.Length > 6 ? args[6] : Path.GetFileName(path);
                package = new TransferPackage { Kind = TransferKind.Image, Name = name, Payload = File.ReadAllBytes(path) };
            }
            else if (kind == "text")
            {
                string path = args[5];
                string name = args.Length > 6 ? args[6] : string.Empty;
                package = new TransferPackage { Kind = TransferKind.Text, Name = name, Payload = File.ReadAllBytes(path) };
            }
            else
            {
                throw new ArgumentException("未知 kind: " + kind);
            }

            List<string> parts = EnvelopeCodec.EncodeParts(package, chunkChars);
            var partFiles = new List<string>();
            long totalChars = 0;
            for (int i = 0; i < parts.Count; i++)
            {
                string partFile = Path.Combine(outDir, "part-" + (i + 1) + ".txt");
                File.WriteAllText(partFile, parts[i], Utf8);
                partFiles.Add(partFile);
                totalChars += parts[i].Length;
            }

            EnvelopePart first;
            string error;
            if (!EnvelopeCodec.TryParse(parts[0], out first, out error))
            {
                throw new InvalidOperationException("生成的信封无法解析：" + error);
            }

            var summary = new Dictionary<string, object>
            {
                { "id", first.Id },
                { "kind", kind },
                { "name", package.Name ?? string.Empty },
                { "parts", parts.Count },
                { "partFiles", partFiles.ToArray() },
                { "totalChars", totalChars },
                { "payloadBytes", package.Payload.LongLength }
            };
            File.WriteAllText(Path.Combine(outDir, "envelope.json"), Json.Serialize(summary), Utf8);
            Console.WriteLine("OK " + first.Id + " parts=" + parts.Count + " totalChars=" + totalChars);
            return 0;
        }

        private static int MakePng(string[] args)
        {
            if (args.Length < 3)
            {
                throw new ArgumentException("make-png <outPath> [width] [height]");
            }

            int width = args.Length > 3 ? int.Parse(args[3]) : 64;
            int height = args.Length > 4 ? int.Parse(args[4]) : 48;
            using (var bitmap = new Bitmap(width, height, PixelFormat.Format32bppArgb))
            {
                using (Graphics graphics = Graphics.FromImage(bitmap))
                {
                    graphics.Clear(Color.Transparent);
                    using (var brush = new SolidBrush(Color.FromArgb(160, 220, 60, 40)))
                    {
                        graphics.FillRectangle(brush, width / 6, height / 6, width / 2, height * 2 / 3);
                    }

                    graphics.FillEllipse(Brushes.SteelBlue, width / 2, height / 3, width / 3, height / 3);
                }

                string dir = Path.GetDirectoryName(Path.GetFullPath(args[2]));
                if (!string.IsNullOrEmpty(dir))
                {
                    Directory.CreateDirectory(dir);
                }

                bitmap.Save(args[2], ImageFormat.Png);
            }

            Console.WriteLine("OK");
            return 0;
        }

        // ==================================================================
        // 真实按键发送（把 Ctrl+V 发给系统；目标窗口必须在前台）
        // ==================================================================
        private static int SendHotkey(string[] args)
        {
            if (args.Length < 3)
            {
                throw new ArgumentException("send-hotkey <gesture>");
            }

            string text = args[2] ?? string.Empty;
            var vks = new List<byte>();
            string keyPart = text;
            if (text.StartsWith("Ctrl+", StringComparison.OrdinalIgnoreCase))
            {
                vks.Add(0x11);
                keyPart = text.Substring(5);
            }
            else if (text.StartsWith("Alt+", StringComparison.OrdinalIgnoreCase))
            {
                vks.Add(0x12);
                keyPart = text.Substring(4);
            }
            else if (text.StartsWith("Shift+", StringComparison.OrdinalIgnoreCase))
            {
                vks.Add(0x10);
                keyPart = text.Substring(6);
            }

            if (!Keys.TryParse(keyPart, true, out Keys key))
            {
                throw new ArgumentException("无法识别的按键：" + text);
            }

            vks.Add((byte)((int)key & 0xFF));

            const uint Up = 0x0002;
            foreach (byte vk in vks)
            {
                keybd_event(vk, 0, 0, UIntPtr.Zero);
                System.Threading.Thread.Sleep(15);
            }

            System.Threading.Thread.Sleep(80);
            for (int i = vks.Count - 1; i >= 0; i--)
            {
                keybd_event(vks[i], 0, Up, UIntPtr.Zero);
                System.Threading.Thread.Sleep(15);
            }

            Console.WriteLine("OK " + text);
            return 0;
        }    }
}
