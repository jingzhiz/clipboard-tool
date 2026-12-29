using System;
using System.Collections.Generic;
using System.Collections.Specialized;
using System.Drawing;
using System.IO;
using System.Runtime.InteropServices;
using System.Windows.Forms;
using ClipboardBridge.Core;

namespace ClipboardBridge.App
{
    /// <summary>
    /// 发送端：剪贴板出现文件/文件夹或图片时自动打包成信封并写回剪贴板，同时保留原始 FileDrop/Bitmap，
    /// 保证本机 Ctrl+V 仍是原生粘贴。纯文本永远不改写。
    /// 所有方法只在 UI 线程（STA）调用；HandleClipboard 的“读取阶段”可能向调用方抛 ExternalException 以触发重试，
    /// 写入阶段及气泡/日志绝不向外抛异常。
    /// </summary>
    internal sealed class SenderEngine : IDisposable
    {
        private static readonly HashSet<string> RichFormatNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "Rich Text Format",
            "Embed Source",
            "Object Descriptor",
            "Link Source",
            "Link Source Descriptor",
            "Ole Private Data",
            "XML Spreadsheet"
        };

        private readonly ClipboardAccess _clip;
        private readonly IClipboardPlatform _platform;
        private readonly Func<AppSettings> _settingsProvider;
        private readonly BalloonCallback _balloon;

        // 分块发送状态（单块发送时不会置 _sending）。
        private readonly Timer _chunkTimer = new Timer { Interval = 800 };
        private List<string> _parts;
        private List<string> _filePaths;
        private Bitmap _originalBitmap;
        private string _displayName = string.Empty;
        private string _kindLabel = string.Empty;
        private int _nextIndex;
        private bool _sending;
        private bool _disposed;

        /// <summary>
        /// clipboard 提供写入与自有序列号状态；读取统一使用 clipboard.Platform。
        /// balloon 为 null 时气泡被静默丢弃（测试可直接省略）。
        /// </summary>
        public SenderEngine(ClipboardAccess clipboard, Func<AppSettings> settingsProvider, BalloonCallback balloon = null)
        {
            _clip = clipboard ?? throw new ArgumentNullException("clipboard");
            _platform = _clip.Platform;
            _settingsProvider = settingsProvider ?? throw new ArgumentNullException("settingsProvider");
            _balloon = balloon ?? NoopBalloon;
            _chunkTimer.Tick += OnChunkTimerTick;
        }

        private static void NoopBalloon(string text, ToolTipIcon icon, int timeoutMs)
        {
        }

        /// <summary>是否正在进行分块发送。</summary>
        public bool IsSending
        {
            get { return _sending; }
        }

        /// <summary>
        /// 处理一次剪贴板变化（当前模式必须为 sender）。
        /// 读取阶段若遇 ExternalException 会直接向上抛出，由 ApplicationContext 按“最多重试 3 次”的策略重新调度；
        /// 进入写入阶段后不再向外抛异常。
        /// </summary>
        public void HandleClipboard(uint sequence)
        {
            AppSettings settings = _settingsProvider();
            if (settings.Mode != BridgeModes.Sender)
            {
                return;
            }

            // ---------------- 读取阶段（ExternalException 由调用方重试）----------------
            string[] filePaths = null;
            if (_platform.ContainsFileDropList())
            {
                StringCollection list = _platform.GetFileDropList();
                if (list != null && list.Count > 0)
                {
                    var existing = new List<string>(list.Count);
                    foreach (string path in list)
                    {
                        if (!string.IsNullOrWhiteSpace(path))
                        {
                            existing.Add(path);
                        }
                    }

                    if (existing.Count > 0)
                    {
                        filePaths = existing.ToArray();
                    }
                }
            }

            if (filePaths != null)
            {
                // 文件列表优先级最高；若用户关闭了自动打包文件，则不回退到图片（避免把文件包当成图片打包）。
                if (settings.AutoPackFiles)
                {
                    TryPackFiles(filePaths, sequence, settings);
                }

                return;
            }

            if (!settings.AutoPackImages)
            {
                return;
            }

            bool hasNativeImage = _platform.ContainsImage();
            IDataObject data = _platform.GetDataObject();
            string[] formats = data != null ? data.GetFormats(false) : new string[0];

            // Snipaste 等在“首选项→输出→剪贴板”取消“以 Windows Bitmap 格式复制图片”后，剪贴板可能只有 PNG
            // （没有 Bitmap/CF_DIB）。此时 Clipboard.ContainsImage()/GetImage() 都取不到图，需要回退读取 PNG。
            // 原有 Bitmap 路径保持优先、行为不变：只有原生图片不可用时才解码 PNG。
            bool hasPng = data != null && data.GetDataPresent(PngFormatName, false);
            if (!hasNativeImage && !hasPng)
            {
                return;
            }

            if (IsRichContent(formats))
            {
                Log.Info("检测到富文本/Office 剪贴板内容，跳过图片自动打包");
                _balloon("检测到富文本/Office 内容，已跳过自动打包", ToolTipIcon.Info, 3000);
                return;
            }

            // net48 的 Clipboard.GetImage() 返回 Image（实际多为 Bitmap）；统一取 Bitmap，必要时转换。
            Image sourceImage = null;
            if (hasNativeImage)
            {
                sourceImage = _platform.GetImage();
            }

            if (sourceImage == null && hasPng)
            {
                sourceImage = TryReadPngImage(data);
            }

            if (sourceImage == null)
            {
                return;
            }

            Bitmap bitmap = sourceImage as Bitmap;
            if (bitmap == null)
            {
                try
                {
                    bitmap = new Bitmap(sourceImage);
                }
                catch (Exception ex)
                {
                    Log.Warn("剪贴板图片无法转换为位图：" + ex.Message);
                    sourceImage.Dispose();
                    return;
                }
            }

            bool ownershipTransferred = false;
            try
            {
                ImageEncodeResult encoded = ImageCodec.Encode(
                    bitmap,
                    ParseImageEncoding(settings.ImageEncoding),
                    settings.JpegQuality,
                    settings.MaxImageDimension);

                if (encoded == null || encoded.Bytes == null || encoded.Bytes.Length == 0)
                {
                    Log.Warn("图片编码结果为空，跳过自动打包");
                    return;
                }

                long limitBytes = (long)settings.MaxAutoPackMegabytes * 1024L * 1024L;
                if (encoded.Bytes.LongLength > limitBytes)
                {
                    Log.Info("图片编码后 " + encoded.Bytes.LongLength + " 字节，超过自动打包上限 " + settings.MaxAutoPackMegabytes + " MB，跳过");
                    _balloon("超过自动打包上限（" + settings.MaxAutoPackMegabytes + " MB），未自动打包", ToolTipIcon.Warning, 4000);
                    return;
                }

                var package = new TransferPackage
                {
                    Kind = TransferKind.Image,
                    Name = ImageCodec.BuildImageName(encoded.Extension),
                    Payload = encoded.Bytes
                };

                // StartSend 接管原始位图（无论成功失败都会负责释放）。
                ownershipTransferred = true;
                StartSend(package, sequence, settings, bitmap, null);
            }
            catch (Exception ex)
            {
                Log.Error("图片打包失败", ex);
                _balloon("打包失败：" + ex.Message, ToolTipIcon.Error, 5000);
            }
            finally
            {
                if (!ownershipTransferred)
                {
                    try
                    {
                        bitmap.Dispose();
                    }
                    catch
                    {
                        // 忽略释放异常。
                    }
                }

                if (!ReferenceEquals(sourceImage, bitmap))
                {
                    try
                    {
                        sourceImage.Dispose();
                    }
                    catch
                    {
                        // 忽略释放异常。
                    }
                }
            }
        }

        /// <summary>取消进行中的分块发送（模式切换/外部复制/退出时调用）。</summary>
        public void Cancel()
        {
            if (_sending || _parts != null)
            {
                Log.Info("分块发送已取消");
            }

            ResetState();
        }

        private void TryPackFiles(string[] filePaths, uint sequence, AppSettings settings)
        {
            try
            {
                long totalBytes = ArchiveHelper.GetTotalSizeBytes(filePaths);
                long limitBytes = (long)settings.MaxAutoPackMegabytes * 1024L * 1024L;
                if (totalBytes > limitBytes)
                {
                    Log.Info("文件总大小 " + totalBytes + " 字节，超过自动打包上限 " + settings.MaxAutoPackMegabytes + " MB，跳过");
                    _balloon(
                        "超过自动打包上限（" + settings.MaxAutoPackMegabytes + " MB，本次 " + Formatting.Bytes(totalBytes) + "），未自动打包",
                        ToolTipIcon.Warning,
                        4000);
                    return;
                }

                TransferPackage package = ArchiveHelper.PackPaths(filePaths);
                StartSend(package, sequence, settings, null, filePaths);
            }
            catch (Exception ex)
            {
                Log.Error("文件打包失败", ex);
                _balloon("打包失败：" + ex.Message, ToolTipIcon.Error, 5000);
            }
        }

        /// <summary>
        /// 编码信封并开始写回。写入阶段不抛异常。
        /// 分块发送：先写第 1 块（保留原格式 + 块文本），之后由 _chunkTimer 每 ChunkIntervalMs 写下一块；
        /// 每次写入都会更新 _clip.LastOwnSequence；若检测到外部复制（当前 sequence != LastOwnSequence）立即终止。
        /// </summary>
        private void StartSend(TransferPackage package, uint readSequence, AppSettings settings, Bitmap originalBitmap, string[] filePaths)
        {
            // 上一次分块发送若仍在进行（正常流程下不会），先清理掉。
            ResetState();

            List<string> parts;
            try
            {
                parts = EnvelopeCodec.EncodeParts(package, settings.ChunkingEnabled ? settings.ChunkPayloadChars : 0);
            }
            catch (Exception ex)
            {
                SafeDispose(originalBitmap);
                Log.Error("信封编码失败", ex);
                _balloon("打包失败：" + ex.Message, ToolTipIcon.Error, 5000);
                return;
            }

            if (parts == null || parts.Count == 0)
            {
                SafeDispose(originalBitmap);
                Log.Warn("信封编码结果为空，未写入剪贴板");
                _balloon("打包失败：信封编码结果为空", ToolTipIcon.Error, 5000);
                return;
            }

            // 打包（zip/图片编码/信封编码）可能耗时，期间用户可能又复制了别的内容：此时必须放弃写入。
            if (_platform.GetSequence() != readSequence)
            {
                SafeDispose(originalBitmap);
                Log.Info("处理期间剪贴板内容已变化，放弃写入信封");
                return;
            }

            _parts = parts;
            _filePaths = filePaths != null ? new List<string>(filePaths) : null;
            _originalBitmap = originalBitmap;
            _displayName = DisplayNameFor(package);
            _kindLabel = KindLabel(package.Kind);
            _nextIndex = 1;
            string display = _displayName;
            string kindLabel = _kindLabel;
            int totalParts = parts.Count;

            try
            {
                Exception firstError;
                if (!WritePart(0, out firstError))
                {
                    ResetState();
                    string reason = firstError != null ? firstError.Message : "未知错误";
                    Log.Warn("写入第 1 块信封失败：" + reason);
                    _balloon("写入剪贴板失败，未生成信封：" + reason, ToolTipIcon.Error, 5000);
                    return;
                }

                long payloadBytes = package.Payload != null ? package.Payload.LongLength : 0L;

                if (totalParts == 1)
                {
                    int envelopeChars = parts[0].Length;
                    ResetState();
                    _balloon(
                        "已打包：" + display + "，信封 " + Formatting.KiloFromChars(envelopeChars) + " KB（按字符）｜Ctrl+V 粘进跨网通道",
                        ToolTipIcon.Info,
                        5000);
                    Log.Info("已打包 " + kindLabel + "「" + display + "」：信封 " + envelopeChars + " 字符，" + payloadBytes + " 字节载荷");
                    return;
                }

                _sending = true;
                _chunkTimer.Interval = Clamp(settings.ChunkIntervalMs, 200, 5000);
                _chunkTimer.Start();
                long totalChars = 0;
                foreach (string part in parts)
                {
                    totalChars += part.Length;
                }

                _balloon(
                    "已打包：" + display + "，分块发送 1/" + totalParts + "｜信封共 " + Formatting.KiloFromChars(totalChars) + " KB（按字符）",
                    ToolTipIcon.Info,
                    5000);
                Log.Info("开始分块发送 " + kindLabel + "「" + display + "」：共 " + totalParts + " 块，" + totalChars + " 字符，间隔 " + _chunkTimer.Interval + " ms，" + payloadBytes + " 字节载荷");
            }
            catch (Exception ex)
            {
                ResetState();
                Log.Error("写入信封异常", ex);
                _balloon("打包失败：" + ex.Message, ToolTipIcon.Error, 5000);
            }
        }

        /// <summary>
        /// 把第 index 块写成“原格式 + 信封文本”的 DataObject。copy=true 由系统持有副本，DataObject 随后即可释放；
        /// 原始位图由发送状态持有到全部块发完（或取消）后再释放。
        /// </summary>
        private bool WritePart(int index, out Exception error)
        {
            error = null;
            DataObject dataObject = null;
            try
            {
                if (_parts == null || index < 0 || index >= _parts.Count)
                {
                    error = new InvalidOperationException("信封分块索引越界");
                    return false;
                }

                dataObject = new DataObject();
                if (_filePaths != null)
                {
                    var list = new StringCollection();
                    foreach (string path in _filePaths)
                    {
                        list.Add(path);
                    }

                    dataObject.SetFileDropList(list);
                }
                else if (_originalBitmap != null)
                {
                    dataObject.SetImage(_originalBitmap);
                }
                else
                {
                    error = new InvalidOperationException("没有可保留的原始文件或图片");
                    return false;
                }

                dataObject.SetText(_parts[index], TextDataFormat.UnicodeText);
                return _clip.TryWriteDataObject(dataObject, out _, out error);
            }
            catch (Exception ex)
            {
                error = ex;
                return false;
            }
        }

        private void OnChunkTimerTick(object sender, EventArgs e)
        {
            if (!_sending)
            {
                _chunkTimer.Stop();
                return;
            }

            try
            {
                // 防御重入：若恰好在写剪贴板，跳过本 tick，下个 tick 再继续。
                if (_clip.IsWriting)
                {
                    return;
                }

                if (_settingsProvider().Mode != BridgeModes.Sender)
                {
                    Log.Info("模式已切换，终止分块发送");
                    ResetState();
                    return;
                }

                if (_parts == null || _nextIndex >= _parts.Count)
                {
                    ResetState();
                    return;
                }

                // 外部复制发生（当前 sequence 不再等于我们最近一次写入的 sequence）→ 立即终止，不再覆盖用户的新内容。
                uint current = _platform.GetSequence();
                if (current != _clip.LastOwnSequence)
                {
                    int sent = _nextIndex;
                    int total = _parts.Count;
                    ResetState();
                    Log.Info("检测到外部复制，终止分块发送（已发送 " + sent + "/" + total + " 块）");
                    return;
                }

                int index = _nextIndex;
                int totalParts = _parts.Count;
                Exception error;
                if (!WritePart(index, out error))
                {
                    ResetState();
                    string reason = error != null ? error.Message : "未知错误";
                    Log.Warn("分块发送第 " + (index + 1) + "/" + totalParts + " 块写入失败：" + reason);
                    _balloon("分块发送失败，已停止（第 " + (index + 1) + "/" + totalParts + " 块）：" + reason, ToolTipIcon.Error, 5000);
                    return;
                }

                _nextIndex = index + 1;
                Log.Info("分块发送 " + _nextIndex + "/" + totalParts);
                if (_nextIndex >= totalParts)
                {
                    ResetState();
                    Log.Info("分块发送完成");
                }
            }
            catch (Exception ex)
            {
                ResetState();
                Log.Error("分块发送异常", ex);
                _balloon("分块发送失败，已停止", ToolTipIcon.Error, 5000);
            }
        }

        private void ResetState()
        {
            try
            {
                _chunkTimer.Stop();
            }
            catch
            {
                // 忽略计时器停止异常。
            }

            _sending = false;
            _parts = null;
            _filePaths = null;
            _nextIndex = 0;
            _displayName = string.Empty;
            _kindLabel = string.Empty;
            SafeDispose(_originalBitmap);
            _originalBitmap = null;
        }

        private static void SafeDispose(Bitmap bitmap)
        {
            if (bitmap == null)
            {
                return;
            }

            try
            {
                bitmap.Dispose();
            }
            catch
            {
                // 忽略释放异常。
            }
        }

        private const string PngFormatName = "PNG";

        /// <summary>
        /// 读取剪贴板 "PNG" 格式（Snipaste 取消“以 Windows Bitmap 格式复制图片”后只剩 PNG）并解码为独立 Bitmap。
        /// 兼容 MemoryStream / 任意 Stream / byte[]。剪贴板被占用（ExternalException）向上抛给调用方重试；
        /// 数据为空、类型不支持或不是合法 PNG 时只记日志并返回 null（不重试、不崩溃）。
        /// </summary>
        private static Image TryReadPngImage(IDataObject data)
        {
            if (data == null)
            {
                return null;
            }

            object raw;
            try
            {
                if (!data.GetDataPresent(PngFormatName, false))
                {
                    return null;
                }

                raw = data.GetData(PngFormatName, false);
            }
            catch (ExternalException)
            {
                throw;
            }
            catch (Exception ex)
            {
                Log.Warn("读取 PNG 剪贴板格式失败：" + ex.Message);
                return null;
            }

            byte[] bytes = null;
            try
            {
                Stream stream = raw as Stream;
                if (stream != null)
                {
                    if (stream.CanSeek)
                    {
                        stream.Position = 0;
                    }

                    using (var buffer = new MemoryStream())
                    {
                        stream.CopyTo(buffer);
                        bytes = buffer.ToArray();
                    }
                }
                else
                {
                    bytes = raw as byte[];
                }
            }
            catch (ExternalException)
            {
                throw;
            }
            catch (Exception ex)
            {
                Log.Warn("读取 PNG 剪贴板数据失败：" + ex.Message);
                return null;
            }

            if (bytes == null || bytes.Length == 0)
            {
                Log.Warn("PNG 剪贴板数据为空或类型不受支持（仅支持 Stream/byte[]）");
                return null;
            }

            try
            {
                // new Bitmap(Stream) 要求流在 Bitmap 生命周期内保持打开，因此克隆成独立 Bitmap 后释放原对象/流。
                using (var input = new MemoryStream(bytes, false))
                using (var decoded = new Bitmap(input))
                {
                    return new Bitmap(decoded);
                }
            }
            catch (Exception ex)
            {
                Log.Warn("PNG 剪贴板数据无法解码为图片：" + ex.Message);
                return null;
            }
        }

        private static bool IsRichContent(string[] formats)
        {
            if (formats == null)
            {
                return false;
            }

            foreach (string format in formats)
            {
                if (string.IsNullOrEmpty(format))
                {
                    continue;
                }

                if (RichFormatNames.Contains(format) ||
                    format.StartsWith("Art::", StringComparison.OrdinalIgnoreCase) ||
                    format.StartsWith("Microsoft Office", StringComparison.OrdinalIgnoreCase))
                {
                    return true;
                }
            }

            return false;
        }

        private static ImageEncoding ParseImageEncoding(string text)
        {
            if (string.Equals(text, "png", StringComparison.OrdinalIgnoreCase))
            {
                return ImageEncoding.Png;
            }

            if (string.Equals(text, "jpeg", StringComparison.OrdinalIgnoreCase))
            {
                return ImageEncoding.Jpeg;
            }

            return ImageEncoding.Auto;
        }

        private static string DisplayNameFor(TransferPackage package)
        {
            if (!string.IsNullOrWhiteSpace(package.Name))
            {
                return package.Name;
            }

            return KindLabel(package.Kind);
        }

        private static string KindLabel(TransferKind kind)
        {
            switch (kind)
            {
                case TransferKind.Files:
                    return "文件包";
                case TransferKind.Image:
                    return "图片";
                case TransferKind.Text:
                    return "文本";
                default:
                    return "内容";
            }
        }

        private static int Clamp(int value, int min, int max)
        {
            if (value < min)
            {
                return min;
            }

            if (value > max)
            {
                return max;
            }

            return value;
        }

        public void Dispose()
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            try
            {
                _chunkTimer.Tick -= OnChunkTimerTick;
            }
            catch
            {
                // 忽略。
            }

            ResetState();
            try
            {
                _chunkTimer.Dispose();
            }
            catch
            {
                // 忽略。
            }
        }
    }
}
