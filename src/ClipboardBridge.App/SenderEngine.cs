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
    /// 保证本机 Ctrl+V 仍是原生粘贴（只写纯文本信封时，发送完成后稍等片刻再把原始内容写回）。纯文本永远不改写。
    /// 信封超过阈值才按每块大小分块，依次写入一次；分块期间用户又复制了别的内容则立即中断并提示，
    /// 丢块由托盘“重发上一个文件”补发。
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

        /// <summary>单块信封超过该字符数（1 MB）时，气泡改为警告并提示通道长度限制/分块发送。</summary>
        private const int LargeEnvelopeChars = 1024 * 1024;

        /// <summary>最后一块写完后等待多久再把原始文件/图片写回剪贴板，给跨网通道留出读取纯文本信封的时间。</summary>
        private const int NativeRestoreDelayMs = 1500;

        /// <summary>同一块连续写入失败多少次后放弃该任务（剪贴板被占用通常是瞬时的，先重试）。</summary>
        private const int MaxConsecutiveWriteFailures = 3;

        /// <summary>一个待发送任务：单块任务直接写一次；多块任务由计时器逐块写入一遍。</summary>
        private sealed class SendJob
        {
            public List<string> Parts;
            public List<string> FilePaths;
            public Bitmap OriginalBitmap;
            public string DisplayName;
            public string KindLabel;
            public long PayloadBytes;
            public int BaseIntervalMs;
        }

        private readonly Action<string> _status;
        private readonly Timer _chunkTimer = new Timer { Interval = 800 };
        private readonly Timer _restoreTimer = new Timer { Interval = NativeRestoreDelayMs };
        private readonly Queue<SendJob> _queue = new Queue<SendJob>();
        private SendJob _current;
        private SendJob _lastJob;
        private int _nextIndex;
        private int _consecutiveFailures;
        private SendJob _restoreJob;
        private bool _sending;
        private bool _disposed;

        /// <summary>
        /// clipboard 提供写入与自有序列号状态；读取统一使用 clipboard.Platform。
        /// balloon 为 null 时气泡被静默丢弃（测试可直接省略）。
        /// status 用于把分块进度写到托盘文字（传 null 表示恢复默认文案）。
        /// </summary>
        public SenderEngine(
            ClipboardAccess clipboard,
            Func<AppSettings> settingsProvider,
            BalloonCallback balloon = null,
            Action<string> status = null)
        {
            _clip = clipboard ?? throw new ArgumentNullException("clipboard");
            _platform = _clip.Platform;
            _settingsProvider = settingsProvider ?? throw new ArgumentNullException("settingsProvider");
            _balloon = balloon ?? NoopBalloon;
            _status = status;
            _chunkTimer.Tick += OnChunkTimerTick;
            _restoreTimer.Tick += OnRestoreTimerTick;
        }

        private static void NoopBalloon(string text, ToolTipIcon icon, int timeoutMs)
        {
        }

        /// <summary>是否有任务正在分块发送或排队（单块任务在空闲时立即写入，不会进入发送状态）。</summary>
        public bool IsSending
        {
            get { return _current != null || _queue.Count > 0; }
        }

        /// <summary>是否有可重发的上一个任务。</summary>
        public bool HasLastJob
        {
            get { return _lastJob != null; }
        }

        /// <summary>上一个任务的显示名（没有则为 null），用于托盘菜单文案。</summary>
        public string LastJobName
        {
            get { return _lastJob != null ? _lastJob.DisplayName : null; }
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

        /// <summary>取消进行中的分块发送并清空队列（模式切换/退出时调用）；上一个任务保留以便重发。</summary>
        public void Cancel()
        {
            if (IsSending)
            {
                Log.Info("分块发送已取消");
            }

            StopTimer();
            _sending = false;
            if (_current != null)
            {
                DropJob(_current);
                _current = null;
            }

            while (_queue.Count > 0)
            {
                DropJob(_queue.Dequeue());
            }

            UpdateStatus(null);
        }

        /// <summary>
        /// 外部复制时由 ApplicationContext 调用：分块发送进行中则立即中断当前任务（保留为“上一个任务”以便重发）并提示；
        /// 没有分块在发送时什么都不做。用户复制的新内容若需要打包，会照常进入发送队列。
        /// </summary>
        public void NotifyExternalCopy()
        {
            if (_sending && _current != null)
            {
                AbortForExternalCopy(_current);
            }
        }

        /// <summary>把上一个任务重新发送一遍（多块任务重新逐块写入）。仅发送端模式且存在上一个任务时有效。</summary>
        public bool ResendLast()
        {
            if (_disposed || _lastJob == null)
            {
                return false;
            }

            if (_settingsProvider().Mode != BridgeModes.Sender)
            {
                return false;
            }

            SendJob job = _lastJob;
            _lastJob = null;
            ApplySendSettings(job);
            _queue.Enqueue(job);
            string desc = job.Parts.Count > 1
                ? job.DisplayName + "（" + job.Parts.Count + " 块）"
                : job.DisplayName;
            _balloon("重新发送：" + desc, ToolTipIcon.Info, 4000);
            Log.Info("手动重发 " + job.KindLabel + "「" + job.DisplayName + "」：" + job.Parts.Count + " 块");
            if (_current == null)
            {
                StartNextJob();
            }

            return true;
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
        /// 编码信封并入队。写入阶段不抛异常。
        /// 空闲时单块信封立即写入一次；其余情况进入发送队列由 StartNextJob 依次处理：
        /// 信封超过阈值才分块；多块任务先写第 1 块，之后由 _chunkTimer 按固定间隔逐块写入一遍。
        /// 每次写入都会更新 _clip.LastOwnSequence；分块期间检测到外部复制时立即中断并提示。
        /// </summary>
        private void StartSend(TransferPackage package, uint readSequence, AppSettings settings, Bitmap originalBitmap, string[] filePaths)
        {
            List<string> parts;
            try
            {
                parts = settings.ChunkingEnabled
                    ? EnvelopeCodec.EncodeParts(package, settings.ChunkThresholdMegabytes * AppSettings.CharsPerMegabyte, settings.ChunkPayloadChars)
                    : EnvelopeCodec.EncodeParts(package, 0);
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

            if (!IsSending)
            {
                // 打包（zip/图片编码/信封编码）可能耗时，期间用户可能又复制了别的内容：此时必须放弃写入。
                if (_platform.GetSequence() != readSequence)
                {
                    SafeDispose(originalBitmap);
                    Log.Info("处理期间剪贴板内容已变化，放弃写入信封");
                    return;
                }
            }

            var job = new SendJob
            {
                Parts = parts,
                FilePaths = filePaths != null ? new List<string>(filePaths) : null,
                OriginalBitmap = originalBitmap,
                DisplayName = DisplayNameFor(package),
                KindLabel = KindLabel(package.Kind),
                PayloadBytes = package.Payload != null ? package.Payload.LongLength : 0L
            };
            ApplySendSettings(job);

            if (IsSending)
            {
                int ahead = _queue.Count + (_current != null ? 1 : 0);
                _queue.Enqueue(job);
                _balloon("已打包：" + job.DisplayName + "｜排队发送（前面还有 " + ahead + " 个）", ToolTipIcon.Info, 4000);
                Log.Info("信封已排队：" + job.KindLabel + "「" + job.DisplayName + "」，" + parts.Count + " 块，前面还有 " + ahead + " 个");
                return;
            }

            _queue.Enqueue(job);
            StartNextJob();
        }

        /// <summary>按当前设置确定任务的块间隔。</summary>
        private void ApplySendSettings(SendJob job)
        {
            AppSettings settings = _settingsProvider();
            job.BaseIntervalMs = Clamp(settings.ChunkIntervalMs, 200, 5000);
        }

        /// <summary>从队列取下一个任务：单块任务直接写完继续取，多块任务启动逐块发送。队列为空时结束发送状态。</summary>
        private void StartNextJob()
        {
            while (!_disposed && _current == null && _queue.Count > 0)
            {
                SendJob job = _queue.Dequeue();
                _current = job;
                if (job.Parts.Count > 1)
                {
                    StartCarousel(job);
                    return;
                }

                Exception error;
                if (WritePart(job, 0, out error))
                {
                    ReportSinglePartSent(job);
                    RetainAsLast(job);
                }
                else
                {
                    string reason = error != null ? error.Message : "未知错误";
                    Log.Warn("写入信封失败：" + reason);
                    _balloon("写入剪贴板失败，未生成信封：" + reason, ToolTipIcon.Error, 5000);
                    DropJob(job);
                }

                _current = null;
            }

            if (_current == null)
            {
                StopTimer();
                _sending = false;
                UpdateStatus(null);
            }
        }

        /// <summary>单块信封写完后的气泡与日志（≥1 MB 改为警告，提示通道长度限制），然后安排还原本地剪贴板。</summary>
        private void ReportSinglePartSent(SendJob job)
        {
            int envelopeChars = job.Parts[0].Length;
            string sizeText = Formatting.EnvelopeSize(envelopeChars) + "（按字符）";
            if (envelopeChars >= LargeEnvelopeChars)
            {
                // 文本通道（网闸/剪贴板同步/网页文本框）通常对单条文本有长度限制，超长会被静默截断，
                // 内网只会看到“信封损坏或通道截断”。这里提前给出明确提示。
                _balloon(
                    "已打包：" + job.DisplayName + "，信封 " + sizeText + "。体积较大：若内网提示“信封损坏或通道截断”，"
                    + "请在设置中确认已开启自动分块发送（需通道自动同步剪贴板）或减小文件",
                    ToolTipIcon.Warning,
                    8000);
            }
            else
            {
                _balloon(
                    "已打包：" + job.DisplayName + "，信封 " + sizeText + "｜Ctrl+V 粘进跨网通道",
                    ToolTipIcon.Info,
                    5000);
            }

            Log.Info("已打包 " + job.KindLabel + "「" + job.DisplayName + "」：信封 " + envelopeChars + " 字符，" + job.PayloadBytes + " 字节载荷");
            ScheduleNativeRestore(job);
        }

        /// <summary>启动多块任务：立即写第 1 块，然后由计时器逐块写入。</summary>
        private void StartCarousel(SendJob job)
        {
            Exception firstError;
            if (!WritePart(job, 0, out firstError))
            {
                string reason = firstError != null ? firstError.Message : "未知错误";
                Log.Warn("写入第 1 块信封失败：" + reason);
                _balloon("写入剪贴板失败，未生成信封：" + reason, ToolTipIcon.Error, 5000);
                DropJob(job);
                _current = null;
                StartNextJob();
                return;
            }

            _nextIndex = 1;
            _consecutiveFailures = 0;
            _sending = true;
            _chunkTimer.Interval = job.BaseIntervalMs;
            _chunkTimer.Start();

            long totalChars = 0;
            foreach (string part in job.Parts)
            {
                totalChars += part.Length;
            }

            _balloon(
                "已打包：" + job.DisplayName + "，分块发送 1/" + job.Parts.Count + "｜信封共 " + Formatting.EnvelopeSize(totalChars) + "（按字符）",
                ToolTipIcon.Info,
                5000);
            Log.Info("开始分块发送 " + job.KindLabel + "「" + job.DisplayName + "」：共 " + job.Parts.Count + " 块，" + totalChars + " 字符，间隔 " + job.BaseIntervalMs + " ms，" + job.PayloadBytes + " 字节载荷");
            UpdateStatus("发送「" + job.DisplayName + "」1/" + job.Parts.Count);
        }

        /// <summary>
        /// 把第 index 块写成“原格式 + 信封文本”的 DataObject。copy=true 由系统持有副本，DataObject 随后即可释放；
        /// 原始位图由任务持有到全部块发完（或取消）后再释放。
        /// </summary>
        private bool WritePart(SendJob job, int index, out Exception error)
        {
            error = null;
            DataObject dataObject = null;
            try
            {
                if (job == null || job.Parts == null || index < 0 || index >= job.Parts.Count)
                {
                    error = new InvalidOperationException("信封分块索引越界");
                    return false;
                }

                dataObject = new DataObject();
                if (!_settingsProvider().TextOnlyClipboardWrite)
                {
                    // 兼容模式关闭：保留原格式，本机粘贴仍为原生文件/图片（部分跨网通道不转发这种剪贴板）。
                    if (job.FilePaths != null)
                    {
                        var list = new StringCollection();
                        foreach (string path in job.FilePaths)
                        {
                            list.Add(path);
                        }

                        dataObject.SetFileDropList(list);
                    }
                    else if (job.OriginalBitmap != null)
                    {
                        dataObject.SetImage(job.OriginalBitmap);
                    }
                    else
                    {
                        error = new InvalidOperationException("没有可保留的原始文件或图片");
                        return false;
                    }
                }

                dataObject.SetText(job.Parts[index], TextDataFormat.UnicodeText);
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
                    Cancel();
                    return;
                }

                SendJob job = _current;
                if (job == null)
                {
                    StopTimer();
                    _sending = false;
                    return;
                }

                // 当前 sequence 不再等于我们最近一次写入的 sequence → 用户又复制了别的：立即中断，不覆盖用户的新内容。
                if (_platform.GetSequence() != _clip.LastOwnSequence)
                {
                    AbortForExternalCopy(job);
                    return;
                }

                int totalParts = job.Parts.Count;
                if (_nextIndex >= totalParts)
                {
                    CompleteChunks(job);
                    return;
                }

                int index = _nextIndex;
                Exception error;
                if (!WritePart(job, index, out error))
                {
                    _consecutiveFailures++;
                    string reason = error != null ? error.Message : "未知错误";
                    Log.Warn("分块发送第 " + (index + 1) + "/" + totalParts + " 块写入失败（连续第 " + _consecutiveFailures + " 次）：" + reason);
                    if (_consecutiveFailures >= MaxConsecutiveWriteFailures)
                    {
                        _balloon("分块发送失败，已停止（第 " + (index + 1) + "/" + totalParts + " 块）：" + reason, ToolTipIcon.Error, 5000);
                        DropJob(job);
                        _current = null;
                        StartNextJob();
                    }

                    return;
                }

                _consecutiveFailures = 0;
                _nextIndex = index + 1;
                Log.Info("分块发送 " + _nextIndex + "/" + totalParts);
                UpdateStatus("发送「" + job.DisplayName + "」" + _nextIndex + "/" + totalParts);
                if (_nextIndex >= totalParts)
                {
                    CompleteChunks(job);
                }
            }
            catch (Exception ex)
            {
                Log.Error("分块发送异常", ex);
                _balloon("分块发送失败，已停止", ToolTipIcon.Error, 5000);
                Cancel();
            }
        }

        /// <summary>多块任务全部发送完成：保留为“上一个任务”，安排还原本地剪贴板，然后处理队列。</summary>
        private void CompleteChunks(SendJob job)
        {
            StopTimer();
            _sending = false;
            _current = null;
            string summary = "「" + job.DisplayName + "」" + job.Parts.Count + " 块";
            _balloon(
                "分块发送完成：" + summary + "｜内网若提示缺块，右键托盘 →“重发上一个文件”",
                ToolTipIcon.Info,
                6000);
            Log.Info("分块发送完成 " + summary);
            RetainAsLast(job);
            ScheduleNativeRestore(job);
            StartNextJob();
        }

        /// <summary>
        /// 分块期间检测到外部复制：立即中断当前任务（保留为“上一个任务”以便重发）并提示，然后继续处理队列。
        /// 用户的新内容不会被覆盖；它若需要打包，会由随后的 HandleClipboard 进入队列。
        /// </summary>
        private void AbortForExternalCopy(SendJob job)
        {
            StopTimer();
            _sending = false;
            _current = null;
            string progress = "已发 " + _nextIndex + "/" + job.Parts.Count + " 块";
            _balloon(
                "发送已中断：检测到新的复制操作（「" + job.DisplayName + "」" + progress + "）｜需要时右键托盘 →“重发上一个文件”",
                ToolTipIcon.Warning,
                6000);
            Log.Warn("检测到外部复制，分块发送已中断：" + progress);
            RetainAsLast(job);
            UpdateStatus(null);
            StartNextJob();
        }

        /// <summary>
        /// 只写纯文本信封时，任务发完后稍等片刻再把原始文件/图片写回剪贴板，让本机 Ctrl+V 仍是原生内容。
        /// 分块发送进行中不安排（剪贴板正被逐块占用）；位图随任务保留到还原完成。
        /// </summary>
        private void ScheduleNativeRestore(SendJob job)
        {
            if (job == null || _disposed)
            {
                return;
            }

            AppSettings settings = _settingsProvider();
            if (!settings.TextOnlyClipboardWrite || !settings.RestoreNativeAfterSend
                || (job.FilePaths == null && job.OriginalBitmap == null))
            {
                return;
            }

            _restoreJob = job;
            _restoreTimer.Stop();
            _restoreTimer.Start();
        }

        private void OnRestoreTimerTick(object sender, EventArgs e)
        {
            _restoreTimer.Stop();
            SendJob job = _restoreJob;
            _restoreJob = null;
            if (job == null || _disposed || IsSending || _clip.IsWriting)
            {
                return;
            }

            // 期间用户又复制了别的内容：不要覆盖。
            if (_platform.GetSequence() != _clip.LastOwnSequence)
            {
                Log.Info("剪贴板已有新内容，跳过还原本地内容");
                return;
            }

            try
            {
                var dataObject = new DataObject();
                if (job.FilePaths != null)
                {
                    var list = new StringCollection();
                    foreach (string path in job.FilePaths)
                    {
                        list.Add(path);
                    }

                    dataObject.SetFileDropList(list);
                }
                else
                {
                    dataObject.SetImage(job.OriginalBitmap);
                }

                Exception error;
                if (_clip.TryWriteDataObject(dataObject, out _, out error))
                {
                    Log.Info("已还原本地剪贴板内容（「" + job.DisplayName + "」）");
                }
                else
                {
                    Log.Warn("还原本地剪贴板内容失败：" + (error != null ? error.Message : "未知错误"));
                }
            }
            catch (Exception ex)
            {
                Log.Warn("还原本地剪贴板内容失败：" + ex.Message);
            }
        }

        /// <summary>任务完成后保留为“上一个任务”（位图随之保留），供托盘菜单重发；之前的上一个任务被释放。</summary>
        private void RetainAsLast(SendJob job)
        {
            if (ReferenceEquals(_lastJob, job))
            {
                return;
            }

            SafeDispose(_lastJob != null ? _lastJob.OriginalBitmap : null);
            _lastJob = job;
        }

        /// <summary>放弃一个任务（不再发送），释放它持有的位图；“上一个任务”不释放。</summary>
        private void DropJob(SendJob job)
        {
            if (job == null || ReferenceEquals(job, _lastJob))
            {
                return;
            }

            SafeDispose(job.OriginalBitmap);
            job.OriginalBitmap = null;
        }

        private void StopTimer()
        {
            try
            {
                _chunkTimer.Stop();
            }
            catch
            {
                // 忽略计时器停止异常。
            }
        }

        private void UpdateStatus(string text)
        {
            if (_status == null)
            {
                return;
            }

            try
            {
                _status(text);
            }
            catch (Exception ex)
            {
                Log.Warn("更新托盘状态失败：" + ex.Message);
            }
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
            _restoreJob = null;
            try
            {
                _chunkTimer.Tick -= OnChunkTimerTick;
                _restoreTimer.Tick -= OnRestoreTimerTick;
                _restoreTimer.Dispose();
            }
            catch
            {
                // 忽略。
            }

            Cancel();
            if (_lastJob != null)
            {
                SafeDispose(_lastJob.OriginalBitmap);
                _lastJob = null;
            }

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
