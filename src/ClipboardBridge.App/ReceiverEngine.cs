using System;
using System.Collections.Generic;
using System.Collections.Specialized;
using System.Drawing;
using System.IO;
using System.Text;
using System.Windows.Forms;
using ClipboardBridge.Core;

namespace ClipboardBridge.App
{
    /// <summary>最近一次成功接收并已落盘/缓存的传输。</summary>
    internal sealed class CompletedTransfer
    {
        public string Id { get; set; }
        public TransferKind Kind { get; set; }
        public string Name { get; set; }
        public byte[] Payload { get; set; }
        public string StageDirectory { get; set; }
        public IReadOnlyList<string> TopLevelPaths { get; set; } = Array.Empty<string>();
        public string EnvelopeText { get; set; }
        public long SizeBytes { get; set; }
        public DateTime CompletedAtUtc { get; set; }
        public bool ContainsExecutable { get; set; }

        /// <summary>Text 类型的解码后文本（不落盘，仅保存在内存里）。</summary>
        public string TextContent { get; set; }
    }

    /// <summary>
    /// 分块接收进度快照：接收期间常驻进度小窗据此刷新；<see cref="Stalled"/> 为 true 表示超过停滞阈值没有新块，
    /// 小窗改为警告样式并列出缺的块。
    /// </summary>
    internal sealed class ReceiveProgressInfo
    {
        public string Id { get; set; }
        public string Name { get; set; }
        public int ReceivedParts { get; set; }
        public int TotalParts { get; set; }
        public bool Stalled { get; set; }
        public string MissingText { get; set; }

        public int MissingParts
        {
            get { return Math.Max(0, TotalParts - ReceivedParts); }
        }

        public string DisplayName
        {
            get { return string.IsNullOrEmpty(Name) ? "信封 " + Id : "「" + Name + "」"; }
        }
    }

    /// <summary>接收进度回调：参数为 null 表示当前没有进行中的接收，小窗应隐藏。</summary>
    internal delegate void ReceiveProgressCallback(ReceiveProgressInfo info);

    /// <summary>
    /// 接收端：只关心剪贴板文本是否为信封。累积分块 → 完成时落盘/缓存 → 把内容以原生剪贴板格式写回剪贴板，
    /// 用户直接 Ctrl+V 粘贴；发送端重发期间信封文本会反复覆盖剪贴板，通道安静后再还原一次。
    /// 分块接收过程中通过进度回调驱动常驻进度小窗（不是一闪而过的气泡）。
    /// 所有方法只在 UI 线程调用。
    /// </summary>
    internal sealed class ReceiverEngine : IDisposable
    {
        private const int MaxRecentTransfers = 10;
        private const int MaxCompletedIds = 64;

        /// <summary>不完整信封多久没有新块就提示“接收不完整”（发送端已停或通道丢了块）。</summary>
        private const int DefaultStallWarnMs = 15000;

        /// <summary>停滞检查周期。</summary>
        private const int ProgressTimerIntervalMs = 3000;

        /// <summary>不完整信封多久没有新块就把进度小窗收起（会话仍保留，新块到达时再次显示）。</summary>
        private const int StaleProgressHideMs = 300000;

        /// <summary>重复块停止到达多久后把原生内容重新写回剪贴板（发送端轮播重发期间信封文本会反复覆盖剪贴板）。</summary>
        private const int AutoRestoreQuietMs = 2000;

        private static readonly UTF8Encoding LenientUtf8 = new UTF8Encoding(false, false);

        private readonly ClipboardAccess _clip;
        private readonly IClipboardPlatform _platform;
        private readonly Func<AppSettings> _settingsProvider;
        private readonly BalloonCallback _balloon;
        private readonly Action _onTransferCompleted;
        private readonly ReceiveProgressCallback _progress;
        private readonly int _stallWarnMs;

        private readonly EnvelopeAssembler _assembler = new EnvelopeAssembler();
        private readonly List<CompletedTransfer> _recent = new List<CompletedTransfer>();
        private readonly List<string> _completedOrder = new List<string>();
        private readonly HashSet<string> _completedSet = new HashSet<string>(StringComparer.Ordinal);

        private readonly Timer _progressTimer = new Timer { Interval = ProgressTimerIntervalMs };
        private readonly Timer _autoRestoreTimer = new Timer { Interval = AutoRestoreQuietMs };

        // 已提示过“接收不完整”的信封（每个信封只提示一次，直到收到新块）。
        private readonly HashSet<string> _stallWarned = new HashSet<string>(StringComparer.Ordinal);

        private DateTime _lastCleanupUtc = DateTime.MinValue;
        private bool _disposed;

        /// <summary>
        /// 构造：balloon 为 null 时气泡丢弃；progress 为 null 时没有进度小窗；stallWarnMs 可在测试中调短，生产用默认值。
        /// </summary>
        public ReceiverEngine(
            ClipboardAccess clipboard,
            Func<AppSettings> settingsProvider,
            BalloonCallback balloon = null,
            Action onTransferCompleted = null,
            ReceiveProgressCallback progress = null,
            int stallWarnMs = DefaultStallWarnMs)
        {
            _clip = clipboard ?? throw new ArgumentNullException("clipboard");
            _platform = _clip.Platform;
            _settingsProvider = settingsProvider ?? throw new ArgumentNullException("settingsProvider");
            _balloon = balloon ?? NoopBalloon;
            _onTransferCompleted = onTransferCompleted;
            _progress = progress;
            _stallWarnMs = Clamp(stallWarnMs, ProgressTimerIntervalMs, 3600000);
            _progressTimer.Tick += OnProgressTimerTick;
            _autoRestoreTimer.Tick += OnAutoRestoreTimerTick;
        }

        private static void NoopBalloon(string text, ToolTipIcon icon, int timeoutMs)
        {
        }

        /// <summary>是否已有至少一个完整接收（用于菜单启用状态）。</summary>
        public bool HasCompleted
        {
            get { return _recent.Count > 0; }
        }

        /// <summary>最近完成的传输（没有则为 null）。</summary>
        public CompletedTransfer Latest
        {
            get { return _recent.Count > 0 ? _recent[_recent.Count - 1] : null; }
        }

        /// <summary>最近接收的只读快照（旧→新，最多 10 个），供 QA 断言使用。</summary>
        public IReadOnlyList<CompletedTransfer> RecentTransfers
        {
            get { return _recent.ToArray(); }
        }

        /// <summary>当前是否有进行中的分块接收（已有块但尚未拼完）。</summary>
        public bool HasInProgress
        {
            get
            {
                IList<AssemblyProgress> sessions = _assembler.GetInProgressSessions();
                return sessions != null && sessions.Count > 0;
            }
        }

        // ------------------------------------------------------------------
        // 信封接收
        // ------------------------------------------------------------------

        /// <summary>处理一段剪贴板文本：不是信封则忽略；是信封则解析、累积，完成时落盘。</summary>
        public void HandleEnvelopeText(string text)
        {
            if (string.IsNullOrEmpty(text) || !EnvelopeCodec.LooksLikeEnvelope(text))
            {
                return;
            }

            EnvelopePart part;
            string error;
            if (!EnvelopeCodec.TryParse(text, out part, out error))
            {
                string reason = string.IsNullOrEmpty(error) ? "未知错误" : error;
                Log.Warn("信封解析失败：" + reason);
                _balloon("信封损坏或通道截断：" + reason + ReceivedSizeSuffix(text), ToolTipIcon.Warning, 5000);
                return;
            }

            if (part == null)
            {
                return;
            }

            // 已成功处理过的 Id：重复块/重复完整信封一律静默忽略。
            if (_completedSet.Contains(part.Id))
            {
                Log.Info("忽略已处理过的信封 " + part.Id + " 第 " + part.Index + "/" + part.Total + " 块");
                ScheduleAutoRestore();
                return;
            }

            AssemblyResult result;
            try
            {
                result = _assembler.AddPart(part);
            }
            catch (EnvelopeFormatException ex)
            {
                Log.Warn("信封校验失败：" + ex.Message);
                _balloon("信封损坏或通道截断：" + ex.Message + ReceivedSizeSuffix(text), ToolTipIcon.Warning, 5000);
                return;
            }
            catch (Exception ex)
            {
                Log.Error("信封组装异常", ex);
                _balloon("信封处理失败：" + ex.Message, ToolTipIcon.Error, 5000);
                return;
            }

            if (result == null)
            {
                return;
            }

            if (!result.Complete)
            {
                Log.Info("信封 " + part.Id + " 已收 " + result.ReceivedParts + "/" + result.TotalParts + " 块" + (result.DuplicatePart ? "（重复块已忽略）" : string.Empty));
                if (!result.DuplicatePart)
                {
                    ReportReceiveProgress(result.Id);
                }

                return;
            }

            if (_completedSet.Contains(result.Id))
            {
                return;
            }

            if (result.Package == null)
            {
                Log.Warn("信封 " + result.Id + " 组装完成但内容为空");
                _balloon("信封损坏或通道截断：组装完成但内容为空", ToolTipIcon.Warning, 5000);
                return;
            }

            CompleteTransfer(result, text);
        }

        // ------------------------------------------------------------------
        // 落盘 / 缓存
        // ------------------------------------------------------------------

        private void CompleteTransfer(AssemblyResult result, string currentEnvelopeText)
        {
            TransferPackage package = result.Package;
            string id = result.Id;
            bool directoryCreated = false;
            string stageDir = null;

            try
            {
                if (!IsSafeId(id))
                {
                    Log.Warn("信封 Id 非法，拒绝落盘");
                    _balloon("接收失败：信封 Id 非法", ToolTipIcon.Error, 5000);
                    return;
                }

                stageDir = Path.Combine(BridgePaths.ReceivedDirectory, id);
                string displayName;
                long sizeBytes;
                bool containsExecutable = false;
                string[] topLevel = Array.Empty<string>();
                string textContent = null;

                switch (package.Kind)
                {
                    case TransferKind.Files:
                    {
                        Directory.CreateDirectory(BridgePaths.ReceivedDirectory);
                        if (Directory.Exists(stageDir))
                        {
                            Directory.Delete(stageDir, true);
                        }

                        directoryCreated = true;
                        IReadOnlyList<string> extracted = ArchiveHelper.ExtractToDirectory(package.Payload, stageDir);
                        if (extracted == null || extracted.Count == 0)
                        {
                            TryDeleteDirectory(stageDir);
                            Log.Warn("文件包解压结果为空，视为损坏，id=" + id);
                            _balloon("接收失败：文件包为空或已损坏", ToolTipIcon.Error, 5000);
                            return;
                        }

                        var topLevelList = new List<string>(extracted.Count);
                        foreach (string path in extracted)
                        {
                            topLevelList.Add(path);
                        }

                        topLevel = topLevelList.ToArray();
                        containsExecutable = ArchiveHelper.ContainsExecutableEntries(package.Payload);
                        displayName = string.IsNullOrWhiteSpace(package.Name) ? "文件包" : package.Name;
                        sizeBytes = 0;
                        foreach (string path in topLevel)
                        {
                            sizeBytes += GetPathSize(path);
                        }

                        if (sizeBytes <= 0)
                        {
                            sizeBytes = package.Payload != null ? package.Payload.LongLength : 0L;
                        }

                        break;
                    }

                    case TransferKind.Image:
                    {
                        if (Directory.Exists(stageDir))
                        {
                            Directory.Delete(stageDir, true);
                        }

                        Directory.CreateDirectory(stageDir);
                        directoryCreated = true;
                        byte[] imageBytes = package.Payload ?? Array.Empty<byte>();
                        string extension = SniffImageExtension(imageBytes);
                        string fileName = SanitizeImageFileName(package.Name, extension);
                        string filePath = Path.Combine(stageDir, fileName);

                        // 二次防线：万一名清理失效，也不允许写出发送目录。
                        string fullStage = Path.GetFullPath(stageDir);
                        string fullFile = Path.GetFullPath(filePath);
                        if (!fullFile.StartsWith(fullStage + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
                        {
                            TryDeleteDirectory(stageDir);
                            Log.Warn("图片文件名非法，拒绝落盘");
                            _balloon("接收失败：图片名称非法", ToolTipIcon.Error, 5000);
                            return;
                        }

                        File.WriteAllBytes(filePath, imageBytes);
                        topLevel = new[] { filePath };
                        displayName = fileName;
                        sizeBytes = imageBytes.LongLength;
                        break;
                    }

                    case TransferKind.Text:
                    {
                        byte[] payload = package.Payload ?? Array.Empty<byte>();
                        textContent = LenientUtf8.GetString(payload);
                        displayName = string.IsNullOrWhiteSpace(package.Name) ? "文本" : package.Name;
                        sizeBytes = payload.LongLength;
                        stageDir = null;
                        break;
                    }

                    default:
                        Log.Warn("未知传输类型：" + package.Kind);
                        _balloon("接收失败：未知传输类型", ToolTipIcon.Error, 5000);
                        return;
                }

                var transfer = new CompletedTransfer
                {
                    Id = id,
                    Kind = package.Kind,
                    Name = displayName,
                    Payload = package.Payload,
                    StageDirectory = stageDir,
                    TopLevelPaths = topLevel,
                    EnvelopeText = currentEnvelopeText,
                    SizeBytes = sizeBytes,
                    CompletedAtUtc = DateTime.UtcNow,
                    ContainsExecutable = containsExecutable,
                    TextContent = textContent
                };

                AddRecent(transfer);
                MarkCompleted(id);

                // 接收完成即把原生内容写回剪贴板：用户直接 Ctrl+V。
                bool restored = false;
                if (_settingsProvider().AutoRestoreOnReceive)
                {
                    restored = TryAutoRestore(transfer);
                }

                // 这个信封收完了：进度小窗切换到其他进行中的信封，没有则收起。
                ReportCurrentProgressOrHide();

                try
                {
                    _onTransferCompleted?.Invoke();
                }
                catch (Exception ex)
                {
                    Log.Warn("刷新托盘菜单失败：" + ex.Message);
                }

                string how = restored ? "｜剪贴板已还原，直接 Ctrl+V 粘贴" : (AutoRestoreSkippedReason(transfer) ?? "｜可右键托盘 →“粘贴最近接收”");
                string balloonText;
                if (package.Kind == TransferKind.Files)
                {
                    balloonText = "已收到 " + displayName + "（" + Formatting.Bytes(sizeBytes) + "）" + how;
                }
                else if (package.Kind == TransferKind.Image)
                {
                    balloonText = "已收到图片 " + displayName + "（" + Formatting.Bytes(sizeBytes) + "）" + how;
                }
                else
                {
                    balloonText = "已收到文本（" + Formatting.Bytes(sizeBytes) + "）" + how;
                }

                _balloon(balloonText, ToolTipIcon.Info, 4000);
                Log.Info("已接收 " + KindLabel(package.Kind) + "「" + displayName + "」id=" + id + "，" + Formatting.Bytes(sizeBytes) + "，顶层项 " + topLevel.Length + " 个" + (containsExecutable ? "，含可执行文件" : string.Empty));
                CleanupOldReceived(false);
            }
            catch (Exception ex)
            {
                Log.Error("接收落盘失败，id=" + id, ex);
                _balloon("接收失败：" + ex.Message, ToolTipIcon.Error, 5000);
                if (directoryCreated && stageDir != null)
                {
                    TryDeleteDirectory(stageDir);
                }
            }
        }

        /// <summary>接收完成但没自动写回剪贴板时，气泡里的原因（含可执行文件/自动还原关闭等）。</summary>
        private string AutoRestoreSkippedReason(CompletedTransfer transfer)
        {
            if (transfer.ContainsExecutable && !_settingsProvider().AllowExecutablePaste)
            {
                return "｜含可执行文件，已保存到接收目录，未写入剪贴板";
            }

            if (!_settingsProvider().AutoRestoreOnReceive)
            {
                return "｜可右键托盘 →“粘贴最近接收”";
            }

            return "｜写入剪贴板失败，可右键托盘 →“粘贴最近接收”";
        }

        private void AddRecent(CompletedTransfer transfer)
        {
            _recent.Add(transfer);
            while (_recent.Count > MaxRecentTransfers)
            {
                _recent.RemoveAt(0);
            }
        }

        /// <summary>
        /// 把一条已完成的传输以原生格式写回剪贴板：文件包 → FileDrop；图片 → 位图 + 文件（聊天/Word 按位图粘贴，
        /// 资源管理器按文件粘贴，Ctrl+V 都能用）；文本 → UnicodeText。含可执行文件且未允许时不还原。
        /// 失败只记日志并返回 false，不抛异常。
        /// </summary>
        private bool TryAutoRestore(CompletedTransfer transfer)
        {
            AppSettings settings = _settingsProvider();
            if (transfer == null || settings.Mode != BridgeModes.Receiver || _disposed)
            {
                return false;
            }

            if (transfer.ContainsExecutable && !settings.AllowExecutablePaste)
            {
                Log.Info("「" + transfer.Name + "」含可执行文件，未自动还原到剪贴板");
                return false;
            }

            DataObject dataObject = null;
            Bitmap tempBitmap = null;
            try
            {
                switch (transfer.Kind)
                {
                    case TransferKind.Files:
                    {
                        var paths = new List<string>();
                        foreach (string path in transfer.TopLevelPaths)
                        {
                            if (!string.IsNullOrEmpty(path) && (File.Exists(path) || Directory.Exists(path)))
                            {
                                paths.Add(path);
                            }
                        }

                        if (paths.Count == 0)
                        {
                            Log.Warn("接收的文件已不存在，无法自动还原：" + transfer.Id);
                            return false;
                        }

                        dataObject = new DataObject();
                        var list = new StringCollection();
                        foreach (string path in paths)
                        {
                            list.Add(path);
                        }

                        dataObject.SetFileDropList(list);
                        break;
                    }

                    case TransferKind.Image:
                    {
                        string path = transfer.TopLevelPaths.Count > 0 ? transfer.TopLevelPaths[0] : null;
                        if (string.IsNullOrEmpty(path) || !File.Exists(path))
                        {
                            Log.Warn("接收的图片已不存在，无法自动还原：" + transfer.Id);
                            return false;
                        }

                        tempBitmap = LoadIndependentBitmap(path);
                        if (tempBitmap == null)
                        {
                            Log.Warn("读取接收的图片失败，无法自动还原：" + transfer.Id);
                            return false;
                        }

                        dataObject = new DataObject();
                        dataObject.SetImage(tempBitmap);
                        var fileList = new StringCollection();
                        fileList.Add(path);
                        dataObject.SetFileDropList(fileList);
                        break;
                    }

                    case TransferKind.Text:
                    {
                        dataObject = new DataObject();
                        dataObject.SetText(transfer.TextContent ?? string.Empty, TextDataFormat.UnicodeText);
                        break;
                    }

                    default:
                        return false;
                }

                uint sequence;
                Exception writeError;
                if (!_clip.TryWriteDataObject(dataObject, out sequence, out writeError))
                {
                    Log.Warn("自动还原到剪贴板失败：" + (writeError != null ? writeError.Message : "未知错误"));
                    return false;
                }

                Log.Info("已自动还原到剪贴板（" + KindLabel(transfer.Kind) + "「" + transfer.Name + "」），直接 Ctrl+V 即可粘贴");
                return true;
            }
            catch (Exception ex)
            {
                Log.Warn("自动还原到剪贴板异常：" + ex.Message);
                return false;
            }
            finally
            {
                try
                {
                    tempBitmap?.Dispose();
                }
                catch
                {
                    // 忽略释放异常。
                }
            }
        }

        /// <summary>发送端重发的重复块会再次把信封文本写到剪贴板：等通道安静 AutoRestoreQuietMs 后再还原一次原生内容。</summary>
        private void ScheduleAutoRestore()
        {
            if (_disposed || Latest == null || !_settingsProvider().AutoRestoreOnReceive)
            {
                return;
            }

            _autoRestoreTimer.Stop();
            _autoRestoreTimer.Start();
        }

        private void OnAutoRestoreTimerTick(object sender, EventArgs e)
        {
            _autoRestoreTimer.Stop();
            if (_disposed)
            {
                return;
            }

            try
            {
                CompletedTransfer transfer = Latest;
                if (transfer == null || !_settingsProvider().AutoRestoreOnReceive)
                {
                    return;
                }

                // 剪贴板若已经是我们写入的原生内容，或用户在等待期间复制了别的内容，都不要再覆盖。
                if (_platform.GetSequence() == _clip.LastOwnSequence)
                {
                    return;
                }

                if (_platform.ContainsText(TextDataFormat.UnicodeText) || _platform.ContainsText(TextDataFormat.Text))
                {
                    string currentText = _platform.GetText(TextDataFormat.UnicodeText);
                    if (string.IsNullOrEmpty(currentText))
                    {
                        currentText = _platform.GetText(TextDataFormat.Text);
                    }

                    if (!string.IsNullOrEmpty(currentText) && !EnvelopeCodec.LooksLikeEnvelope(currentText))
                    {
                        Log.Info("剪贴板已是非信封内容，跳过自动还原");
                        return;
                    }
                }

                TryAutoRestore(transfer);
            }
            catch (Exception ex)
            {
                Log.Warn("自动还原检查失败：" + ex.Message);
            }
        }

        private void MarkCompleted(string id)
        {
            _stallWarned.Remove(id);
            if (_completedSet.Add(id))
            {
                _completedOrder.Add(id);
                while (_completedOrder.Count > MaxCompletedIds)
                {
                    string oldest = _completedOrder[0];
                    _completedOrder.RemoveAt(0);
                    _completedSet.Remove(oldest);
                }
            }
        }

        // ------------------------------------------------------------------
        // 接收进度（常驻进度小窗）
        // ------------------------------------------------------------------

        /// <summary>收到新块：把最新进度推给小窗（每块都推，小窗自己重绘；同时确保停滞检查在跑）。</summary>
        private void ReportReceiveProgress(string id)
        {
            AssemblyProgress progress;
            if (!_assembler.TryGetProgress(id, out progress))
            {
                return;
            }

            _stallWarned.Remove(id);
            EnsureProgressTimer();
            PublishProgress(ToInfo(progress, false));
        }

        /// <summary>某个信封结束（完成/损坏）后：还有其他进行中的信封就切到最近更新的那个，否则收起小窗。</summary>
        private void ReportCurrentProgressOrHide()
        {
            try
            {
                AssemblyProgress latest = null;
                IList<AssemblyProgress> sessions = _assembler.GetInProgressSessions();
                if (sessions != null)
                {
                    foreach (AssemblyProgress session in sessions)
                    {
                        if (latest == null || session.LastUpdateUtc > latest.LastUpdateUtc)
                        {
                            latest = session;
                        }
                    }
                }

                if (latest == null)
                {
                    PublishProgress(null);
                    return;
                }

                EnsureProgressTimer();
                PublishProgress(ToInfo(latest, _stallWarned.Contains(latest.Id)));
            }
            catch (Exception ex)
            {
                Log.Warn("刷新接收进度失败：" + ex.Message);
            }
        }

        private void PublishProgress(ReceiveProgressInfo info)
        {
            if (_progress == null)
            {
                return;
            }

            try
            {
                _progress(info);
            }
            catch (Exception ex)
            {
                Log.Warn("进度小窗更新失败：" + ex.Message);
            }
        }

        private static ReceiveProgressInfo ToInfo(AssemblyProgress progress, bool stalled)
        {
            return new ReceiveProgressInfo
            {
                Id = progress.Id,
                Name = progress.Name,
                ReceivedParts = progress.ReceivedParts,
                TotalParts = progress.TotalParts,
                Stalled = stalled,
                MissingText = progress.MissingText
            };
        }

        private void EnsureProgressTimer()
        {
            if (!_progressTimer.Enabled)
            {
                _progressTimer.Start();
            }
        }

        /// <summary>
        /// 停滞检查：有不完整信封且超过 _stallWarnMs 没有新块 → 警告一次并列出缺的块，小窗切到警告样式，
        /// 提示用户在外网电脑托盘菜单“重发上一个文件”（发送端会整组再循环一遍，接收端按块去重补齐）。
        /// 长期没有新块（StaleProgressHideMs）则先收起小窗；没有不完整信封时停止计时器。
        /// </summary>
        private void OnProgressTimerTick(object sender, EventArgs e)
        {
            try
            {
                IList<AssemblyProgress> sessions = _assembler.GetInProgressSessions();
                if (sessions == null || sessions.Count == 0)
                {
                    _progressTimer.Stop();
                    _stallWarned.Clear();
                    PublishProgress(null);
                    return;
                }

                DateTime now = DateTime.UtcNow;
                AssemblyProgress latest = null;
                foreach (AssemblyProgress progress in sessions)
                {
                    if (latest == null || progress.LastUpdateUtc > latest.LastUpdateUtc)
                    {
                        latest = progress;
                    }

                    double idleMs = (now - progress.LastUpdateUtc).TotalMilliseconds;
                    if (!_stallWarned.Contains(progress.Id) && idleMs >= _stallWarnMs)
                    {
                        _stallWarned.Add(progress.Id);
                        string missing = string.IsNullOrEmpty(progress.MissingText) ? (progress.TotalParts - progress.ReceivedParts).ToString() : progress.MissingText;
                        string displayName = ToInfo(progress, true).DisplayName;
                        Log.Warn("接收不完整：" + displayName + "已收 " + progress.ReceivedParts + "/" + progress.TotalParts + " 块，缺 " + missing + " 块，超过 " + _stallWarnMs + " ms 无新块");
                        _balloon(
                            "接收不完整：" + displayName + "缺 " + missing + " 块｜请在外网电脑右键托盘 →“重发上一个文件”",
                            ToolTipIcon.Warning,
                            8000);
                    }
                }

                if (latest == null)
                {
                    PublishProgress(null);
                    return;
                }

                if ((now - latest.LastUpdateUtc).TotalMilliseconds >= StaleProgressHideMs)
                {
                    // 长期没有任何新块：小窗先收起，会话保留，新块到达时再次弹出。
                    PublishProgress(null);
                    return;
                }

                PublishProgress(ToInfo(latest, _stallWarned.Contains(latest.Id)));
            }
            catch (Exception ex)
            {
                Log.Warn("接收进度检查失败：" + ex.Message);
            }
        }

        /// <summary>删除 Received 下超过保留期（设置：3 天 / 1 周 / 1 个月）且不在“最近 10 个”里的目录；任何失败都只记日志。</summary>
        public void CleanupOldReceived(bool force)
        {
            DateTime now = DateTime.UtcNow;
            if (!force && (now - _lastCleanupUtc) < TimeSpan.FromMinutes(10))
            {
                return;
            }

            _lastCleanupUtc = now;
            try
            {
                string root = BridgePaths.ReceivedDirectory;
                if (!Directory.Exists(root))
                {
                    return;
                }

                var keep = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                foreach (CompletedTransfer transfer in _recent)
                {
                    if (!string.IsNullOrEmpty(transfer.StageDirectory))
                    {
                        try
                        {
                            keep.Add(Path.GetFullPath(transfer.StageDirectory));
                        }
                        catch
                        {
                            // 忽略个别路径异常。
                        }
                    }
                }

                int retentionDays = AppSettings.NormalizeRetentionDays(_settingsProvider().ReceiveRetentionDays);
                DateTime cutoff = now.AddDays(-retentionDays);
                foreach (string directory in Directory.GetDirectories(root))
                {
                    try
                    {
                        string full = Path.GetFullPath(directory);
                        if (keep.Contains(full))
                        {
                            continue;
                        }

                        if (Directory.GetLastWriteTimeUtc(directory) >= cutoff)
                        {
                            continue;
                        }

                        Directory.Delete(directory, true);
                        Log.Info("已清理超过 " + retentionDays + " 天的接收目录：" + Path.GetFileName(directory));
                    }
                    catch (Exception ex)
                    {
                        Log.Warn("清理接收目录失败（已忽略）：" + ex.Message);
                    }
                }
            }
            catch (Exception ex)
            {
                Log.Warn("清理接收目录失败（已忽略）：" + ex.Message);
            }
        }

        // ------------------------------------------------------------------
        // 托盘菜单：把最近完成的传输重新写回剪贴板
        // ------------------------------------------------------------------

        /// <summary>
        /// 把最近完成的传输以原生格式写回剪贴板（不模拟按键，用户自己 Ctrl+V）。仅接收端有效。
        /// 含可执行文件且未允许时只保留在接收目录。
        /// </summary>
        public void PasteLatest()
        {
            AppSettings settings = _settingsProvider();
            if (settings.Mode != BridgeModes.Receiver || _disposed)
            {
                return;
            }

            CompletedTransfer transfer = Latest;
            if (transfer == null)
            {
                _balloon("还没有收到可还原的外网数据", ToolTipIcon.Info, 3000);
                return;
            }

            if (transfer.ContainsExecutable && !settings.AllowExecutablePaste)
            {
                Log.Warn("最近接收「" + transfer.Name + "」含可执行文件，未写回剪贴板");
                _balloon(
                    "收到含可执行文件的文件包，已保存在接收目录，未写入剪贴板。可在托盘「打开接收目录」中处理。",
                    ToolTipIcon.Warning,
                    7000);
                return;
            }

            if (TryAutoRestore(transfer))
            {
                _balloon("已写回剪贴板：" + transfer.Name + "｜直接 Ctrl+V 粘贴", ToolTipIcon.Info, 3000);
            }
            else
            {
                _balloon("写回剪贴板失败：" + transfer.Name, ToolTipIcon.Error, 5000);
            }
        }

        // ------------------------------------------------------------------
        // 工具方法
        // ------------------------------------------------------------------

        private static Bitmap LoadIndependentBitmap(string path)
        {
            byte[] bytes = File.ReadAllBytes(path);
            using (var stream = new MemoryStream(bytes, false))
            using (var source = new Bitmap(stream))
            {
                return new Bitmap(source);
            }
        }

        private static int Clamp(int value, int minimum, int maximum)
        {
            if (value < minimum)
            {
                return minimum;
            }

            if (value > maximum)
            {
                return maximum;
            }

            return value;
        }

        private static bool IsSafeId(string id)
        {
            if (string.IsNullOrEmpty(id) || id.Length > 64)
            {
                return false;
            }

            foreach (char c in id)
            {
                bool ok = (c >= '0' && c <= '9') || (c >= 'a' && c <= 'f');
                if (!ok)
                {
                    return false;
                }
            }

            return true;
        }

        private static string SniffImageExtension(byte[] data)
        {
            if (data != null && data.Length >= 8 &&
                data[0] == 0x89 && data[1] == 0x50 && data[2] == 0x4E && data[3] == 0x47)
            {
                return "png";
            }

            if (data != null && data.Length >= 3 && data[0] == 0xFF && data[1] == 0xD8 && data[2] == 0xFF)
            {
                return "jpg";
            }

            return "png";
        }

        /// <summary>损坏/截断气泡的后缀：标明实际收到的信封长度，便于判断是否被通道按长度截断。</summary>
        private static string ReceivedSizeSuffix(string text)
        {
            int length = text != null ? text.Length : 0;
            return "（收到 " + Formatting.EnvelopeSize(length) + "，按字符）";
        }

        /// <summary>
        /// 图片文件名清理：去掉路径部分与非法字符，拒绝 "."、".."、空名与 Windows 保留设备名；
        /// 空则回退为 image.&lt;ext&gt;；没有扩展名时补上真实扩展名。
        /// </summary>
        private static string SanitizeImageFileName(string name, string extension)
        {
            string fallback = "image." + extension;
            if (string.IsNullOrWhiteSpace(name))
            {
                return fallback;
            }

            string baseName;
            try
            {
                baseName = Path.GetFileName(name.Replace('/', '\\'));
            }
            catch
            {
                return fallback;
            }

            if (string.IsNullOrEmpty(baseName))
            {
                return fallback;
            }

            char[] invalid = Path.GetInvalidFileNameChars();
            var builder = new StringBuilder(baseName.Length);
            foreach (char c in baseName)
            {
                if (c < 32 || c == 127 || Array.IndexOf(invalid, c) >= 0)
                {
                    continue;
                }

                builder.Append(c);
            }

            string cleaned = builder.ToString().Trim().TrimEnd('.', ' ');
            if (cleaned.Length == 0 || cleaned == "." || cleaned == "..")
            {
                return fallback;
            }

            // 保留设备名（CON、PRN、AUX、NUL、COM1..9、LPT1..9）不能用作文件名。
            if (IsReservedDeviceName(cleaned))
            {
                cleaned = "_" + cleaned;
            }

            if (!Path.HasExtension(cleaned))
            {
                cleaned = cleaned + "." + extension;
            }

            // 控制长度，避免超过 MAX_PATH。
            if (cleaned.Length > 180)
            {
                string ext = Path.GetExtension(cleaned);
                if (ext.Length > 16)
                {
                    ext = "." + extension;
                }

                string stem = cleaned.Substring(0, cleaned.Length - Path.GetExtension(cleaned).Length);
                cleaned = stem.Substring(0, 180 - ext.Length) + ext;
            }

            return cleaned;
        }

        private static bool IsReservedDeviceName(string name)
        {
            string stem = Path.GetFileNameWithoutExtension(name);
            if (string.IsNullOrEmpty(stem))
            {
                return false;
            }

            stem = stem.TrimEnd(' ');
            string upper = stem.ToUpperInvariant();
            if (upper == "CON" || upper == "PRN" || upper == "AUX" || upper == "NUL")
            {
                return true;
            }

            if (upper.Length == 4 && (upper.StartsWith("COM", StringComparison.Ordinal) || upper.StartsWith("LPT", StringComparison.Ordinal)))
            {
                char digit = upper[3];
                return digit >= '1' && digit <= '9';
            }

            return false;
        }

        private static long GetPathSize(string path)
        {
            try
            {
                if (File.Exists(path))
                {
                    return new FileInfo(path).Length;
                }

                if (Directory.Exists(path))
                {
                    long total = 0;
                    foreach (string file in Directory.EnumerateFiles(path, "*", SearchOption.AllDirectories))
                    {
                        try
                        {
                            total += new FileInfo(file).Length;
                        }
                        catch
                        {
                            // 忽略单个文件的枚举/长度错误。
                        }
                    }

                    return total;
                }
            }
            catch
            {
                // 忽略大小统计错误。
            }

            return 0;
        }

        private static void TryDeleteDirectory(string directory)
        {
            try
            {
                if (!string.IsNullOrEmpty(directory) && Directory.Exists(directory))
                {
                    Directory.Delete(directory, true);
                }
            }
            catch
            {
                // 容忍失败。
            }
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

        public void Dispose()
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            PublishProgress(null);

            try
            {
                _progressTimer.Tick -= OnProgressTimerTick;
                _autoRestoreTimer.Tick -= OnAutoRestoreTimerTick;
                _progressTimer.Dispose();
                _autoRestoreTimer.Dispose();
            }
            catch
            {
                // 忽略。
            }
        }
    }
}
