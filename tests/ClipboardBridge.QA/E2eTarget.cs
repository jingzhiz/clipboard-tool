using System;
using System.Collections.Generic;
using System.Collections.Specialized;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Imaging;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Web.Script.Serialization;
using System.Windows.Forms;
using ClipboardBridge.Native;

namespace ClipboardBridge.QA
{
    /// <summary>
    /// 真实端到端粘贴目标窗口：一个可见 Form + 探针 TextBox。
    /// 收到 WM_PASTE / Ctrl+V 时记录当时剪贴板实际提供的格式（Text/FileDrop/Bitmap）并写结果 JSON；随后自我关闭。
    /// 它只接收被测 App 真实注入的 Ctrl+V，不主动写剪贴板。
    /// 用法：ClipboardBridge.QA.exe --e2e-target &lt;resultJson&gt; [--timeout 秒]
    /// </summary>
    internal static class E2eTarget
    {
        public static int Run(string[] args)
        {
            string resultPath = args.Length > 1 ? args[1] : null;
            if (string.IsNullOrEmpty(resultPath))
            {
                Console.Error.WriteLine("usage: --e2e-target <resultJson> [--timeout seconds]");
                return 2;
            }

            int timeoutSeconds = 25;
            int hotkeyDelayMs = 800;
            string hotkeyText = null;
            for (int i = 2; i < args.Length - 1; i++)
            {
                if (args[i] == "--timeout")
                {
                    int.TryParse(args[i + 1], out timeoutSeconds);
                }
                else if (args[i] == "--send-hotkey")
                {
                    hotkeyText = args[i + 1];
                }
                else if (args[i] == "--hotkey-delay-ms")
                {
                    int.TryParse(args[i + 1], out hotkeyDelayMs);
                }
            }

            HotkeyGesture hotkey = null;
            if (!string.IsNullOrEmpty(hotkeyText))
            {
                hotkey = HotkeyGesture.Parse(hotkeyText);
            }

            Application.EnableVisualStyles();
            Application.SetCompatibleTextRenderingDefault(false);
            using (var form = new E2eForm(resultPath, timeoutSeconds, hotkey, hotkeyDelayMs))
            {
                Application.Run(form);
            }

            return 0;
        }
    }

    internal sealed class E2eForm : Form
    {
        private static readonly JavaScriptSerializer Json = new JavaScriptSerializer();
        private static readonly UTF8Encoding Utf8 = new UTF8Encoding(false);

        private readonly string _resultPath;
        private readonly string _readyPath;
        private readonly int _timeoutSeconds;
        private readonly ProbeTextBox _box;
        private readonly Timer _timer = new Timer();
        private readonly Stopwatch _watch = Stopwatch.StartNew();
        private readonly HotkeyGesture _hotkeyToSend;
        private readonly int _hotkeyDelayMs;
        private bool _hotkeySent;
        private bool _done;

        public E2eForm(string resultPath, int timeoutSeconds, HotkeyGesture hotkeyToSend = null, int hotkeyDelayMs = 800)
        {
            _resultPath = Path.GetFullPath(resultPath);
            _readyPath = _resultPath + ".ready";
            _timeoutSeconds = Math.Max(2, timeoutSeconds);
            _hotkeyToSend = hotkeyToSend;
            _hotkeyDelayMs = Math.Max(200, hotkeyDelayMs);

            Text = "ClipboardBridge QA 粘贴目标";
            StartPosition = FormStartPosition.CenterScreen;
            ClientSize = new Size(520, 280);
            TopMost = true;
            ShowInTaskbar = true;
            KeyPreview = true;

            _box = new ProbeTextBox
            {
                Dock = DockStyle.Fill,
                Multiline = true,
                ScrollBars = ScrollBars.Vertical,
                Font = new Font("Microsoft YaHei UI", 10F),
                Text = "等待剪贴桥真实注入 Ctrl+V …"
            };
            _box.PasteObserved += OnPasteObserved;
            Controls.Add(_box);

            _timer.Interval = 200;
            _timer.Tick += (s, e) => OnTick();
        }

        protected override void OnShown(EventArgs e)
        {
            base.OnShown(e);
            try
            {
                File.WriteAllText(_readyPath + ".boot", "shown " + DateTime.Now.ToString("o"), Utf8);
            }
            catch
            {
                // 仅诊断用。
            }

            ForceForeground();
            WriteReady();
            _timer.Start();
        }

        protected override bool ProcessCmdKey(ref Message msg, Keys keyData)
        {
            // 兜底：焦点不在 TextBox 时（例如刚激活窗口），也把 Ctrl+V 当作粘贴事件上报。
            if ((keyData & Keys.KeyCode) == Keys.V && (keyData & Keys.Control) == Keys.Control)
            {
                OnPasteObserved();
                return true;
            }

            return base.ProcessCmdKey(ref msg, keyData);
        }

        private void OnTick()
        {
            if (_done)
            {
                return;
            }

            if (GetForegroundWindow() != Handle)
            {
                ForceForeground();
            }

            WriteReady();

            // 由目标窗口自己在保持前台时按真实全局热键（keybd_event），避免额外进程抢走前台。
            if (_hotkeyToSend != null && !_hotkeySent && IsForeground() && _watch.ElapsedMilliseconds >= _hotkeyDelayMs)
            {
                _hotkeySent = true;
                SendHotkey(_hotkeyToSend);
            }

            if (_watch.Elapsed.TotalSeconds > _timeoutSeconds)
            {
                WriteTimeout();
                Close();
            }
        }

        private static void SendHotkey(HotkeyGesture gesture)
        {
            var vks = new List<byte>();
            if ((gesture.Modifiers & HotkeyModifiers.Control) != 0) vks.Add(0x11);
            if ((gesture.Modifiers & HotkeyModifiers.Alt) != 0) vks.Add(0x12);
            if ((gesture.Modifiers & HotkeyModifiers.Shift) != 0) vks.Add(0x10);
            if ((gesture.Modifiers & HotkeyModifiers.Windows) != 0) vks.Add(0x5B);
            vks.Add((byte)((int)gesture.Key & 0xFF));

            const uint KeyUp = 0x0002;
            foreach (byte vk in vks)
            {
                keybd_event(vk, 0, 0, UIntPtr.Zero);
                System.Threading.Thread.Sleep(15);
            }

            System.Threading.Thread.Sleep(80);
            for (int i = vks.Count - 1; i >= 0; i--)
            {
                keybd_event(vks[i], 0, KeyUp, UIntPtr.Zero);
                System.Threading.Thread.Sleep(15);
            }
        }

        [DllImport("user32.dll")]
        private static extern void keybd_event(byte virtualKey, byte scanCode, uint flags, UIntPtr extraInfo);

        private void ForceForeground()
        {
            try
            {
                IntPtr foreground = GetForegroundWindow();
                uint foregroundThread = GetWindowThreadProcessId(foreground, out _);
                uint thisThread = GetCurrentThreadId();
                bool attached = false;
                if (foregroundThread != 0 && foregroundThread != thisThread)
                {
                    attached = AttachThreadInput(thisThread, foregroundThread, true);
                }

                try
                {
                    ShowWindow(Handle, 5);
                    SetForegroundWindow(Handle);
                    BringWindowToTop(Handle);
                    Activate();
                    _box.Focus();
                }
                finally
                {
                    if (attached)
                    {
                        AttachThreadInput(thisThread, foregroundThread, false);
                    }
                }
            }
            catch
            {
                // 尽力而为。
            }
        }

        private bool IsForeground()
        {
            return GetForegroundWindow() == Handle;
        }

        private void WriteReady()
        {
            try
            {
                var dict = new Dictionary<string, object>
                {
                    { "hwnd", Handle.ToInt64() },
                    { "foreground", IsForeground() },
                    { "foregroundWindow", GetForegroundWindow().ToInt64() },
                    { "pid", Process.GetCurrentProcess().Id },
                    { "hotkeySent", _hotkeySent }
                };
                File.WriteAllText(_readyPath, Json.Serialize(dict), Utf8);
                try
                {
                    File.Delete(_readyPath + ".err");
                }
                catch
                {
                    // 忽略。
                }
            }
            catch (Exception ex)
            {
                try
                {
                    File.WriteAllText(_readyPath + ".err", ex.ToString(), Utf8);
                }
                catch
                {
                    // 忽略。
                }
            }
        }

        private void OnPasteObserved()
        {
            if (_done)
            {
                return;
            }

            _done = true;
            try
            {
                _timer.Stop();
                var dict = new Dictionary<string, object>
                {
                    { "pasteCount", 1 },
                    { "time", DateTime.Now.ToString("o") },
                    { "foregroundWindow", GetForegroundWindow().ToInt64() },
                    { "targetHwnd", Handle.ToInt64() }
                };

                string[] formats = new string[0];
                try
                {
                    IDataObject data = Clipboard.GetDataObject();
                    if (data != null)
                    {
                        formats = data.GetFormats(false);
                    }
                }
                catch (Exception ex)
                {
                    dict["formatsError"] = ex.Message;
                }

                dict["formats"] = formats;

                string text = null;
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
                if (text != null)
                {
                    File.WriteAllText(_resultPath + ".txt", text, Utf8);
                    _box.Text = text.Length > 2000 ? text.Substring(0, 2000) : text;
                }
                else
                {
                    _box.Text = "已收到粘贴事件（非文本内容）：" + string.Join(", ", formats);
                }

                string[] files = new string[0];
                try
                {
                    if (Clipboard.ContainsFileDropList())
                    {
                        StringCollection list = Clipboard.GetFileDropList();
                        files = new string[list.Count];
                        list.CopyTo(files, 0);
                    }
                }
                catch (Exception ex)
                {
                    dict["fileDropError"] = ex.Message;
                }

                dict["hasFileDrop"] = files.Length > 0;
                dict["filePaths"] = files;

                bool hasImage = false;
                int imageWidth = 0;
                int imageHeight = 0;
                try
                {
                    if (Clipboard.ContainsImage())
                    {
                        using (Image image = Clipboard.GetImage())
                        {
                            if (image != null)
                            {
                                hasImage = true;
                                imageWidth = image.Width;
                                imageHeight = image.Height;
                                image.Save(_resultPath + ".png", ImageFormat.Png);
                            }
                        }
                    }
                }
                catch (Exception ex)
                {
                    dict["imageError"] = ex.Message;
                }

                dict["hasImage"] = hasImage;
                dict["imageWidth"] = imageWidth;
                dict["imageHeight"] = imageHeight;

                File.WriteAllText(_resultPath, Json.Serialize(dict), Utf8);
            }
            catch (Exception ex)
            {
                try
                {
                    File.WriteAllText(_resultPath + ".error", ex.ToString(), Utf8);
                }
                catch
                {
                    // 忽略。
                }
            }
            finally
            {
                try
                {
                    BeginInvoke(new Action(Close));
                }
                catch
                {
                    // 忽略。
                }
            }
        }

        private void WriteTimeout()
        {
            try
            {
                var dict = new Dictionary<string, object>
                {
                    { "pasteCount", 0 },
                    { "timesOut", true },
                    { "formats", new string[0] },
                    { "foregroundWindow", GetForegroundWindow().ToInt64() },
                    { "targetHwnd", Handle.ToInt64() }
                };
                File.WriteAllText(_resultPath, Json.Serialize(dict), Utf8);
            }
            catch
            {
                // 忽略。
            }
        }

        [DllImport("user32.dll")]
        private static extern IntPtr GetForegroundWindow();

        [DllImport("user32.dll")]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool SetForegroundWindow(IntPtr hWnd);

        [DllImport("user32.dll")]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool BringWindowToTop(IntPtr hWnd);

        [DllImport("user32.dll")]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool ShowWindow(IntPtr hWnd, int nCmdShow);

        [DllImport("user32.dll")]
        private static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint processId);

        [DllImport("kernel32.dll")]
        private static extern uint GetCurrentThreadId();

        [DllImport("user32.dll")]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool AttachThreadInput(uint idAttach, uint idAttachTo, bool attach);
    }

    /// <summary>拦截 WM_PASTE（0x0302）的 TextBox；不调用默认粘贴，只上报事件。</summary>
    internal sealed class ProbeTextBox : TextBox
    {
        public event Action PasteObserved;

        protected override void WndProc(ref Message m)
        {
            if (m.Msg == 0x0302)
            {
                Action handler = PasteObserved;
                if (handler != null)
                {
                    handler();
                }

                m.Result = IntPtr.Zero;
                return;
            }

            base.WndProc(ref m);
        }
    }
}
