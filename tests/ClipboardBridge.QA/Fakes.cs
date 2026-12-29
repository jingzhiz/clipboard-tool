using System;
using System.Collections.Generic;
using System.Collections.Specialized;
using System.Drawing;
using System.Drawing.Imaging;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Windows.Forms;
using ClipboardBridge.App;

namespace ClipboardBridge.QA
{
    /// <summary>一次由 App 发起的剪贴板写入记录（写入时快照，模拟 copy=true）。</summary>
    internal sealed class ClipboardWriteRecord
    {
        public string Kind { get; set; }          // "DataObject" | "Text"
        public uint Sequence { get; set; }
        public string Text { get; set; }
        public bool HasFileDrop { get; set; }
        public string[] FilePaths { get; set; }
        public bool HasBitmap { get; set; }
        public int BitmapWidth { get; set; }
        public int BitmapHeight { get; set; }
        public string[] Formats { get; set; }
    }

    /// <summary>
    /// 内存假剪贴板。语义对应真实 System.Windows.Forms.Clipboard：
    /// - 每次外部“复制”或我方写入都递增序列号；
    /// - SetDataObject 调用时快照 FileDrop / Bitmap / 文本（对应 copy=true，调用方之后可释放临时对象）；
    /// - GetImage 返回独立 Bitmap 副本，调用方释放不影响剪贴板内容；
    /// - GetDataObject 返回全新 DataObject，GetFormats(false) 反映当前格式（含测试注入的富格式）。
    /// 所有成员只在 STA 测试线程调用。
    /// </summary>
    internal sealed class FakeClipboardPlatform : IClipboardPlatform, IDisposable
    {
        private static readonly HashSet<string> BasicFormats = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "FileDrop", "Bitmap", "UnicodeText", "Text", "Locale", "OemText", "StringFormat"
        };

        private uint _sequence = 1000;
        private bool _hasFileDrop;
        private string[] _filePaths = new string[0];
        private string _text;
        private Bitmap _image;
        private byte[] _pngBytes;
        private readonly List<string> _extraFormats = new List<string>();

        public readonly List<ClipboardWriteRecord> Writes = new List<ClipboardWriteRecord>();

        // ---- 故障/时序注入 ----
        public int FailFileDropListReads;
        public bool FailContainsImage;
        public int FailTextReads;
        public bool ForceNullImage;
        /// <summary>为 true 时，App 发起的 SetDataObject/SetText 抛 ExternalException（模拟写入失败）。</summary>
        public bool ThrowOnWrite;
        /// <summary>GetFileDropList 成功返回之后调用一次（模拟“读取期间用户又复制了别的内容”）。</summary>
        public Action AfterGetFileDropList;

        // ---- 观测计数 ----
        public int SequenceReads;
        public int ExternalSets;
        public int ImageReads;

        public uint Sequence { get { return _sequence; } }
        public string TextSnapshot { get { return _text; } }
        public bool HasFileDropList { get { return _hasFileDrop; } }
        public string[] FilePathsSnapshot { get { return _filePaths == null ? new string[0] : _filePaths.ToArray(); } }
        public bool HasImage { get { return _image != null; } }
        /// <summary>剪贴板是否带 "PNG" 格式（Snipaste 取消 Bitmap 输出时只剩它）。</summary>
        public bool HasPng { get { return _pngBytes != null; } }
        /// <summary>为 true 时 "PNG" 数据以 byte[] 返回（而不是默认的 MemoryStream），用于覆盖两种载体。</summary>
        public bool PngAsByteArray;
        public int PngDataRequests;
        public string[] ExtraFormatsSnapshot { get { return _extraFormats.ToArray(); } }
        public int WriteCount { get { return Writes.Count; } }
        public ClipboardWriteRecord LastWrite { get { return Writes.Count > 0 ? Writes[Writes.Count - 1] : null; } }

        public Bitmap ImageSnapshot()
        {
            return _image != null ? new Bitmap(_image) : null;
        }

        public string[] FormatsSnapshot()
        {
            var list = new List<string>();
            if (_hasFileDrop)
            {
                list.Add("FileDrop");
            }

            if (_image != null)
            {
                list.Add("Bitmap");
            }

            if (_pngBytes != null)
            {
                list.Add("PNG");
            }

            if (_text != null)
            {
                list.Add("UnicodeText");
            }

            list.AddRange(_extraFormats);
            return list.ToArray();
        }

        // ==================================================================
        // IClipboardPlatform
        // ==================================================================

        public uint GetSequence()
        {
            SequenceReads++;
            return _sequence;
        }

        public bool ContainsFileDropList()
        {
            return _hasFileDrop;
        }

        public StringCollection GetFileDropList()
        {
            if (FailFileDropListReads > 0)
            {
                FailFileDropListReads--;
                throw new ExternalException("模拟：剪贴板被源程序占用", unchecked((int)0x800401D0));
            }

            var result = new StringCollection();
            if (_hasFileDrop && _filePaths != null)
            {
                result.AddRange(_filePaths);
            }

            Action hook = AfterGetFileDropList;
            AfterGetFileDropList = null;
            if (hook != null)
            {
                hook();
            }

            return result;
        }

        public bool ContainsImage()
        {
            if (FailContainsImage)
            {
                throw new ExternalException("模拟：ContainsImage 被占用", unchecked((int)0x800401D0));
            }

            return _image != null;
        }

        public Image GetImage()
        {
            ImageReads++;
            if (ForceNullImage)
            {
                return null;
            }

            return _image != null ? new Bitmap(_image) : null;
        }

        public IDataObject GetDataObject()
        {
            var data = new DataObject();
            foreach (string format in _extraFormats)
            {
                data.SetData(format, false, "qa-extra-format-payload");
            }

            if (_hasFileDrop)
            {
                var list = new StringCollection();
                list.AddRange(_filePaths ?? new string[0]);
                data.SetFileDropList(list);
            }

            if (_image != null)
            {
                data.SetImage(_image);
            }

            if (_pngBytes != null)
            {
                PngDataRequests++;
                data.SetData("PNG", false, PngAsByteArray ? (object)_pngBytes : new MemoryStream(_pngBytes, false));
            }

            if (_text != null)
            {
                data.SetText(_text, TextDataFormat.UnicodeText);
            }

            return data;
        }

        public bool ContainsText()
        {
            return _text != null;
        }

        public bool ContainsText(TextDataFormat format)
        {
            if (FailTextReads > 0)
            {
                FailTextReads--;
                throw new ExternalException("模拟：读取文本时剪贴板被占用", unchecked((int)0x800401D0));
            }

            if (_text == null)
            {
                return false;
            }

            return format == TextDataFormat.UnicodeText || format == TextDataFormat.Text;
        }

        public string GetText()
        {
            return _text;
        }

        public string GetText(TextDataFormat format)
        {
            if (format == TextDataFormat.UnicodeText || format == TextDataFormat.Text)
            {
                return _text;
            }

            return null;
        }

        public void SetDataObject(DataObject data, bool copy, int retryTimes, int retryDelay)
        {
            if (data == null)
            {
                throw new ArgumentNullException("data");
            }

            if (ThrowOnWrite)
            {
                throw new ExternalException("模拟：剪贴板写入失败", unchecked((int)0x800401D0));
            }

            bool hasFile;
            string[] files;
            string text;
            Bitmap image;
            SnapshotFrom(data, out hasFile, out files, out text, out image);
            string[] formats = data.GetFormats(false);
            Apply(hasFile, files, text, image, formats, "DataObject");
        }

        public void SetText(string text, TextDataFormat format)
        {
            if (ThrowOnWrite)
            {
                throw new ExternalException("模拟：剪贴板写入失败", unchecked((int)0x800401D0));
            }

            Apply(false, new string[0], text, null, new[] { format.ToString() }, "Text");
        }

        // ==================================================================
        // 测试辅助：模拟外部复制（不进入 Writes 列表）
        // ==================================================================

        public uint SetExternalFiles(params string[] paths)
        {
            return ApplyExternal(true, paths ?? new string[0], null, null, null);
        }

        public uint SetExternalText(string text)
        {
            return ApplyExternal(false, new string[0], text, null, null);
        }

        public uint SetExternalImage(Bitmap image, params string[] extraFormats)
        {
            Bitmap stored = image != null ? new Bitmap(image) : null;
            return ApplyExternal(false, new string[0], null, stored, extraFormats);
        }

        /// <summary>
        /// 模拟 Snipaste 关闭“以 Windows Bitmap 格式复制图片”后的剪贴板：只有 PNG 格式，没有 Bitmap/FileDrop。
        /// 可附加 DIB/DIBV5/HTML Format/Snipaste 等额外格式名（内容为占位）。
        /// </summary>
        public uint SetExternalPng(byte[] pngBytes, params string[] extraFormats)
        {
            string[] extras = (extraFormats ?? new string[0]).Where(f => !string.Equals(f, "PNG", StringComparison.OrdinalIgnoreCase)).ToArray();
            uint sequence = ApplyExternal(false, new string[0], null, null, extras);
            _pngBytes = pngBytes != null ? (byte[])pngBytes.Clone() : null;
            return sequence;
        }

        /// <summary>模拟外部复制一个任意 DataObject（可含 FileDrop + 图片 + 富格式的任意组合）。</summary>
        public uint SetExternalData(DataObject data)
        {
            bool hasFile;
            string[] files;
            string text;
            Bitmap image;
            SnapshotFrom(data, out hasFile, out files, out text, out image);
            return ApplyExternal(hasFile, files, text, image, data.GetFormats(false));
        }

        public uint Clear()
        {
            return ApplyExternal(false, new string[0], null, null, null);
        }

        public void ResetWrites()
        {
            Writes.Clear();
        }

        // ==================================================================
        // 内部
        // ==================================================================

        private uint ApplyExternal(bool hasFile, string[] files, string text, Bitmap image, string[] extraFormats)
        {
            uint sequence = ReplaceState(hasFile, files, text, image, extraFormats);
            ExternalSets++;
            return sequence;
        }

        /// <summary>替换剪贴板状态并递增序列号（不计入外部复制次数、不进入 Writes）。</summary>
        private uint ReplaceState(bool hasFile, string[] files, string text, Bitmap image, string[] extraFormats)
        {
            if (_image != null)
            {
                _image.Dispose();
                _image = null;
            }

            _extraFormats.Clear();
            if (extraFormats != null)
            {
                foreach (string format in extraFormats)
                {
                    if (!string.IsNullOrEmpty(format) && !BasicFormats.Contains(format))
                    {
                        _extraFormats.Add(format);
                    }
                }
            }

            _pngBytes = null;
            _hasFileDrop = hasFile;
            _filePaths = files ?? new string[0];
            _text = text;
            _image = image;
            _sequence++;
            return _sequence;
        }

        private void Apply(bool hasFile, string[] files, string text, Bitmap image, string[] formats, string kind)
        {
            string[] extras = (formats ?? new string[0]).Where(f => !BasicFormats.Contains(f ?? string.Empty)).ToArray();
            uint sequence = ReplaceState(hasFile, files, text, image, extras);
            Writes.Add(new ClipboardWriteRecord
            {
                Kind = kind,
                Sequence = sequence,
                Text = text,
                HasFileDrop = hasFile,
                FilePaths = files ?? new string[0],
                HasBitmap = image != null,
                BitmapWidth = image != null ? image.Width : 0,
                BitmapHeight = image != null ? image.Height : 0,
                Formats = formats ?? new string[0]
            });
        }

        private static void SnapshotFrom(IDataObject data, out bool hasFile, out string[] files, out string text, out Bitmap image)
        {
            hasFile = false;
            files = new string[0];
            text = null;
            image = null;

            if (data.GetDataPresent(DataFormats.FileDrop))
            {
                hasFile = true;
                object raw = data.GetData(DataFormats.FileDrop);
                var list = raw as StringCollection;
                if (list != null)
                {
                    files = new string[list.Count];
                    list.CopyTo(files, 0);
                }
                else
                {
                    // WinForms 的 DataObject.GetData(FileDrop) 实际返回 string[]；GetFileDropList 才返回 StringCollection。
                    var array = raw as string[];
                    if (array != null)
                    {
                        files = (string[])array.Clone();
                    }
                }
            }

            if (data.GetDataPresent(DataFormats.UnicodeText, false))
            {
                text = data.GetData(DataFormats.UnicodeText, false) as string;
            }
            else if (data.GetDataPresent(DataFormats.UnicodeText))
            {
                text = data.GetData(DataFormats.UnicodeText) as string;
            }

            if (text == null && data.GetDataPresent(DataFormats.Text))
            {
                text = data.GetData(DataFormats.Text) as string;
            }

            object bitmapData = data.GetData(DataFormats.Bitmap);
            Image source = bitmapData as Image;
            if (source != null)
            {
                // 深拷贝：对应真实剪贴板 copy=true 之后的独立副本。
                using (var first = new Bitmap(source))
                {
                    image = new Bitmap(first);
                }
            }
        }

        public void Dispose()
        {
            if (_image != null)
            {
                _image.Dispose();
                _image = null;
            }
        }
    }

    /// <summary>假输入平台：可控制修饰键、前台窗口、SendCtrlV 结果，并记录调用次数。</summary>
    internal sealed class FakeInputPlatform : IInputPlatform, IDisposable
    {
        public void Dispose()
        {
        }

        public bool ModifiersDown;
        public IntPtr Foreground = new IntPtr(0x00010001);
        public bool SendResult = true;

        public int ModifierQueries;
        public int ForegroundQueries;
        public int SendCtrlVCalls;

        public bool AreModifiersDown()
        {
            ModifierQueries++;
            return ModifiersDown;
        }

        public IntPtr GetForegroundWindow()
        {
            ForegroundQueries++;
            return Foreground;
        }

        public bool SendCtrlV()
        {
            SendCtrlVCalls++;
            return SendResult;
        }
    }
}
