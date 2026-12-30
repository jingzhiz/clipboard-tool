using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Windows.Forms;
using ClipboardBridge.App;
using ClipboardBridge.Core;

namespace ClipboardBridge.QA
{
    /// <summary>一次气泡回调记录。</summary>
    internal sealed class BalloonRecord
    {
        public string Text;
        public ToolTipIcon Icon;
        public int TimeoutMs;
    }

    internal static class QaEnv
    {
        public const string HotkeyText = "Ctrl+Alt+Shift+F11";
        public static string TempRoot;
        public static string DataDir;
        public static string WorkDir;

        /// <summary>必须在任何 BridgePaths / Log 使用之前调用。</summary>
        public static void Init()
        {
            string workspace = FindWorkspace();
            TempRoot = Path.Combine(
                workspace,
                ".tmp",
                "qa-" + DateTime.Now.ToString("yyyyMMdd-HHmmss") + "-" + Process.GetCurrentProcess().Id);
            DataDir = Path.Combine(TempRoot, "data");
            WorkDir = Path.Combine(TempRoot, "work");
            Directory.CreateDirectory(DataDir);
            Directory.CreateDirectory(WorkDir);
            Environment.SetEnvironmentVariable("CLIPBOARD_BRIDGE_DATA", DataDir);
        }

        public static void Cleanup()
        {
            if (string.IsNullOrEmpty(TempRoot))
            {
                return;
            }

            for (int attempt = 0; attempt < 5; attempt++)
            {
                try
                {
                    if (Directory.Exists(TempRoot))
                    {
                        Directory.Delete(TempRoot, true);
                    }

                    return;
                }
                catch (Exception ex)
                {
                    if (attempt == 4)
                    {
                        Console.WriteLine("[WARN] 清理 QA 临时目录失败（可手动删除）: " + TempRoot + " : " + ex.Message);
                        return;
                    }

                    System.Threading.Thread.Sleep(150);
                }
            }
        }

        private static string FindWorkspace()
        {
            foreach (string start in new[] { AppDomain.CurrentDomain.BaseDirectory, Environment.CurrentDirectory })
            {
                if (string.IsNullOrEmpty(start))
                {
                    continue;
                }

                string dir = start;
                for (int i = 0; i < 12 && !string.IsNullOrEmpty(dir); i++)
                {
                    if (File.Exists(Path.Combine(dir, "ClipboardBridge.sln")))
                    {
                        return dir;
                    }

                    DirectoryInfo parent = Directory.GetParent(dir);
                    dir = parent != null ? parent.FullName : null;
                }
            }

            throw new InvalidOperationException("找不到工作区根（ClipboardBridge.sln）。");
        }
    }

    /// <summary>反射工具：访问 App 内部上下文私有字段/方法（仅 QA 程序集可访问）。</summary>
    internal static class R
    {
        public static object Field(object target, string name)
        {
            if (target == null)
            {
                throw new ArgumentNullException("target");
            }

            for (Type type = target.GetType(); type != null; type = type.BaseType)
            {
                FieldInfo field = type.GetField(name, BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly);
                if (field != null)
                {
                    return field.GetValue(target);
                }
            }

            throw new InvalidOperationException("找不到字段 " + name + "（" + target.GetType().FullName + "）");
        }

        public static T Field<T>(object target, string name)
        {
            object value = Field(target, name);
            if (value == null)
            {
                return default(T);
            }

            return (T)value;
        }

        public static object Call(object target, string name, params object[] args)
        {
            if (target == null)
            {
                throw new ArgumentNullException("target");
            }

            for (Type type = target.GetType(); type != null; type = type.BaseType)
            {
                foreach (MethodInfo method in type.GetMethods(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly))
                {
                    if (method.Name != name)
                    {
                        continue;
                    }

                    ParameterInfo[] parameters = method.GetParameters();
                    if (parameters.Length != args.Length)
                    {
                        continue;
                    }

                    bool match = true;
                    for (int i = 0; i < parameters.Length; i++)
                    {
                        if (args[i] != null && !parameters[i].ParameterType.IsInstanceOfType(args[i]))
                        {
                            match = false;
                            break;
                        }
                    }

                    if (!match)
                    {
                        continue;
                    }

                    try
                    {
                        return method.Invoke(target, args);
                    }
                    catch (TargetInvocationException ex)
                    {
                        if (ex.InnerException != null)
                        {
                            System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(ex.InnerException).Throw();
                        }

                        throw;
                    }
                }
            }

            throw new InvalidOperationException("找不到方法 " + name + "（" + target.GetType().FullName + "）");
        }
    }

    /// <summary>发送端测试夹具。</summary>
    internal sealed class SenderHarness : IDisposable
    {
        public readonly FakeClipboardPlatform Clip = new FakeClipboardPlatform();
        public readonly ClipboardAccess Access;
        public readonly AppSettings Settings = new AppSettings { Mode = BridgeModes.Sender };
        public readonly List<BalloonRecord> Balloons = new List<BalloonRecord>();
        public readonly SenderEngine Engine;
        public readonly List<string> Status = new List<string>();

        public SenderHarness(int externalCopyPauseMs = 5000)
        {
            Access = new ClipboardAccess(Clip);
            // 多数发送端用例验证“信封 + 原生格式”的经典行为；纯文本兼容模式由 TextOnlyWriteOmitsFileDrop 单独覆盖。
            Settings.TextOnlyClipboardWrite = false;
            BalloonCallback balloon = (text, icon, timeoutMs) =>
                Balloons.Add(new BalloonRecord { Text = text, Icon = icon, TimeoutMs = timeoutMs });
            Engine = new SenderEngine(Access, () => Settings, balloon, text => Status.Add(text));
        }

        public void Handle()
        {
            Engine.HandleClipboard(Clip.Sequence);
        }

        public void Dispose()
        {
            Engine.Dispose();
            Clip.Dispose();
        }
    }

    /// <summary>接收端测试夹具（短计时参数，便于快速验证注入等待/恢复）。</summary>
    internal sealed class ReceiverHarness : IDisposable
    {
        public readonly FakeClipboardPlatform Clip = new FakeClipboardPlatform();
        public readonly ClipboardAccess Access;
        public readonly AppSettings Settings = new AppSettings { Mode = BridgeModes.Receiver };
        public readonly List<BalloonRecord> Balloons = new List<BalloonRecord>();
        public readonly List<ReceiveProgressInfo> Progress = new List<ReceiveProgressInfo>();
        public readonly ReceiverEngine Engine;

        public ReceiverHarness(int stallWarnMs = 15000)
        {
            Access = new ClipboardAccess(Clip);
            BalloonCallback balloon = (text, icon, timeoutMs2) =>
                Balloons.Add(new BalloonRecord { Text = text, Icon = icon, TimeoutMs = timeoutMs2 });
            Engine = new ReceiverEngine(
                Access,
                () => Settings,
                balloon,
                null,
                info => Progress.Add(info),
                stallWarnMs);
        }

        public BalloonRecord LastBalloon
        {
            get { return Balloons.Count > 0 ? Balloons[Balloons.Count - 1] : null; }
        }

        /// <summary>把包编码并逐块喂给接收引擎（按 P 顺序），返回最后一块信封文本。</summary>
        public string Feed(TransferPackage package, int chunkChars = 0)
        {
            List<string> parts = EnvelopeCodec.EncodeParts(package, chunkChars);
            foreach (string part in parts)
            {
                Engine.HandleEnvelopeText(part);
            }

            return parts[parts.Count - 1];
        }

        public void Dispose()
        {
            Engine.Dispose();
            Clip.Dispose();
        }
    }

    internal static class EnvelopeTools
    {
        public static EnvelopePart ParsePart(string envelope)
        {
            EnvelopePart part;
            string error;
            bool ok = EnvelopeCodec.TryParse(envelope, out part, out error);
            Check.True(ok, "信封应能被解析：" + (error ?? "未知错误"));
            return part;
        }

        public static TransferPackage Assemble(IEnumerable<string> envelopes, out AssemblyResult last)
        {
            var assembler = new EnvelopeAssembler();
            TransferPackage package = null;
            last = null;
            foreach (string envelope in envelopes)
            {
                last = assembler.AddPart(ParsePart(envelope));
                if (last.Complete)
                {
                    package = last.Package;
                }
            }

            Check.NotNull(package, "信封列表应能组装出完整包");
            return package;
        }

        public static string Sha256Hex(byte[] data)
        {
            using (SHA256 sha = SHA256.Create())
            {
                byte[] hash = sha.ComputeHash(data);
                var builder = new StringBuilder(hash.Length * 2);
                foreach (byte b in hash)
                {
                    builder.Append(b.ToString("x2"));
                }

                return builder.ToString();
            }
        }

        public static byte[] MakeZip(params (string Name, byte[] Data)[] entries)
        {
            using (var output = new MemoryStream())
            {
                using (var zip = new ZipArchive(output, ZipArchiveMode.Create, true))
                {
                    foreach (var entry in entries)
                    {
                        ZipArchiveEntry ze = zip.CreateEntry(entry.Name, CompressionLevel.Optimal);
                        using (Stream stream = ze.Open())
                        {
                            stream.Write(entry.Data, 0, entry.Data.Length);
                        }
                    }
                }

                return output.ToArray();
            }
        }
    }

    internal static class Fixtures
    {
        public static string Unique(string prefix)
        {
            return Path.Combine(QaEnv.WorkDir, prefix + "-" + Guid.NewGuid().ToString("N").Substring(0, 8));
        }

        public static void Write(string path, byte[] data)
        {
            string directory = Path.GetDirectoryName(path);
            if (!string.IsNullOrEmpty(directory))
            {
                Directory.CreateDirectory(directory);
            }

            File.WriteAllBytes(path, data);
        }

        public static byte[] Random(int length, int seed)
        {
            var buffer = new byte[length];
            new Random(seed).NextBytes(buffer);
            return buffer;
        }

        public static byte[] Utf8(string text)
        {
            return Encoding.UTF8.GetBytes(text);
        }
    }

    internal static class Images
    {
        public static Bitmap Opaque(int width, int height)
        {
            var bitmap = new Bitmap(width, height, PixelFormat.Format24bppRgb);
            using (Graphics graphics = Graphics.FromImage(bitmap))
            {
                graphics.Clear(Color.FromArgb(30, 120, 200));
                graphics.FillRectangle(Brushes.OrangeRed, width / 4, height / 4, Math.Max(1, width / 2), Math.Max(1, height / 2));
            }

            return bitmap;
        }

        public static Bitmap Transparent(int width, int height)
        {
            var bitmap = new Bitmap(width, height, PixelFormat.Format32bppArgb);
            using (Graphics graphics = Graphics.FromImage(bitmap))
            {
                graphics.Clear(Color.Transparent);
                graphics.FillRectangle(new SolidBrush(Color.FromArgb(128, 255, 0, 0)), 0, 0, Math.Max(1, width / 2), height);
            }

            return bitmap;
        }

        public static Bitmap Noise(int width, int height, int seed)
        {
            var bitmap = new Bitmap(width, height, PixelFormat.Format24bppRgb);
            BitmapData data = bitmap.LockBits(new Rectangle(0, 0, width, height), ImageLockMode.WriteOnly, PixelFormat.Format24bppRgb);
            try
            {
                var buffer = new byte[data.Stride * height];
                new Random(seed).NextBytes(buffer);
                Marshal.Copy(buffer, 0, data.Scan0, buffer.Length);
            }
            finally
            {
                bitmap.UnlockBits(data);
            }

            return bitmap;
        }

        /// <summary>原始像素字节的 SHA-256（用于验证位图未被修改）。</summary>
        public static string PixelHash(Bitmap bitmap)
        {
            BitmapData data = bitmap.LockBits(new Rectangle(0, 0, bitmap.Width, bitmap.Height), ImageLockMode.ReadOnly, PixelFormat.Format32bppArgb);
            try
            {
                var buffer = new byte[data.Stride * bitmap.Height];
                Marshal.Copy(data.Scan0, buffer, 0, buffer.Length);
                using (SHA256 sha = SHA256.Create())
                {
                    return BitConverter.ToString(sha.ComputeHash(buffer));
                }
            }
            finally
            {
                bitmap.UnlockBits(data);
            }
        }

        public static bool SamePixels(Bitmap a, Bitmap b)
        {
            if (a == null || b == null || a.Width != b.Width || a.Height != b.Height)
            {
                return false;
            }

            for (int y = 0; y < a.Height; y++)
            {
                for (int x = 0; x < a.Width; x++)
                {
                    if (a.GetPixel(x, y) != b.GetPixel(x, y))
                    {
                        return false;
                    }
                }
            }

            return true;
        }

        public static byte[] ToPng(Bitmap bitmap)
        {
            using (var stream = new MemoryStream())
            {
                bitmap.Save(stream, ImageFormat.Png);
                return stream.ToArray();
            }
        }

        public static Bitmap Decode(byte[] bytes)
        {
            return new Bitmap(new MemoryStream(bytes, false));
        }
    }

    /// <summary>Snipaste 截图复制典型格式组合的夹具（格式逻辑级模拟，不依赖真实剪贴板）。</summary>
    internal static class SnipasteFixtures
    {
        /// <summary>
        /// Bitmap + DeviceIndependentBitmap/DIB/DIBV5/PNG（+ 可选 HTML Format、私有 "Snipaste" 格式）。
        /// 这些都不在 SenderEngine 的富文本/Office 跳过名单内。
        /// </summary>
        public static DataObject MakeDataObject(Bitmap image, bool includeHtml, bool includePrivateFormat)
        {
            var data = new DataObject();
            data.SetImage(image);
            data.SetData("DeviceIndependentBitmap", false, new MemoryStream(new byte[] { 1, 2, 3 }));
            data.SetData("DIB", false, new MemoryStream(new byte[] { 1, 2, 3 }));
            data.SetData("DIBV5", false, new MemoryStream(new byte[] { 1, 2, 3 }));
            data.SetData("PNG", false, new MemoryStream(Images.ToPng(image)));
            if (includeHtml)
            {
                data.SetData("HTML Format", false, "<html><body><img src=\"snipaste\"></body></html>");
            }

            if (includePrivateFormat)
            {
                data.SetData("Snipaste", false, "snipaste-private-format");
            }

            return data;
        }
    }

    /// <summary>枚举当前进程的可见顶层窗口（验证托盘程序没有主窗口）。</summary>
    internal static class WindowProbe
    {
        private delegate bool EnumWindowsProc(IntPtr hWnd, IntPtr lParam);

        [DllImport("user32.dll")]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool EnumWindows(EnumWindowsProc callback, IntPtr lParam);

        [DllImport("user32.dll")]
        private static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint processId);

        [DllImport("user32.dll")]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool IsWindowVisible(IntPtr hWnd);

        public static List<IntPtr> VisibleTopLevelWindows(int processId)
        {
            var result = new List<IntPtr>();
            EnumWindows((hWnd, lParam) =>
            {
                uint pid;
                GetWindowThreadProcessId(hWnd, out pid);
                if (pid == (uint)processId && IsWindowVisible(hWnd))
                {
                    result.Add(hWnd);
                }

                return true;
            }, IntPtr.Zero);
            return result;
        }
    }
}
