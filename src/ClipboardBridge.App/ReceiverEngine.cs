using System;
using System.Collections.Generic;
using System.Collections.Specialized;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.Linq;
using System.Text;
using System.Windows.Forms;
using ClipboardBridge.Core;
using ClipboardBridge.Native;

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
    /// 接收端：只关心剪贴板文本是否为信封。累积分块 → 完成时落盘/缓存 → 热键或托盘菜单触发时
    /// 把最近完成的传输以原生剪贴板格式放回剪贴板，等修饰键释放且前台窗口未变后模拟 Ctrl+V，
    /// 并在约 800ms 后（剪贴板未被别的程序改动的前提下）恢复原来的信封文本。
    /// 所有方法只在 UI 线程调用。
    /// </summary>
    internal sealed class ReceiverEngine : IDisposable
    {
        private const int MaxRecentTransfers = 10;
        private const int MaxCompletedIds = 64;
        private const int DefaultInjectPollIntervalMs = 25;
        private const int DefaultInjectTimeoutMs = 1500;
        private const int DefaultRestoreDelayMs = 800;

        private static readonly UTF8Encoding LenientUtf8 = new UTF8Encoding(false, false);

        private readonly ClipboardAccess _clip;
        private readonly IClipboardPlatform _platform;
        private readonly IInputPlatform _input;
        private readonly Func<AppSettings> _settingsProvider;
        private readonly BalloonCallback _balloon;
        private readonly Func<string> _hotkeyTextProvider;
        private readonly Action _onTransferCompleted;
        private readonly int _injectPollIntervalMs;
        private readonly int _injectTimeoutMs;
        private readonly int _restoreDelayMs;

        private readonly EnvelopeAssembler _assembler = new EnvelopeAssembler();
        private readonly List<CompletedTransfer> _recent = new List<CompletedTransfer>();
        private readonly List<string> _completedOrder = new List<string>();
        private readonly HashSet<string> _completedSet = new HashSet<string>(StringComparer.Ordinal);

        private readonly Timer _injectTimer = new Timer { Interval = DefaultInjectPollIntervalMs };
        private readonly Timer _restoreTimer = new Timer { Interval = DefaultRestoreDelayMs };
        private readonly Stopwatch _injectWatch = new Stopwatch();

        // 等待自动粘贴期间的上下文。
        private IntPtr _targetWindow;
        private uint _nativeWriteSequence;
        private string _restoreEnvelopeText;
        private bool _waitingToInject;

        private DateTime _lastCleanupUtc = DateTime.MinValue;
        private bool _disposed;

        /// <summary>
        /// 生产默认构造：输入平台为 NativeInputPlatform（包装 InputSimulator），计时参数为默认值
        /// （轮询 25ms / 等待修饰键释放超时 1500ms / 注入后恢复延迟 800ms）。
        /// </summary>
        public ReceiverEngine(
            ClipboardAccess clipboard,
            Func<AppSettings> settingsProvider,
            BalloonCallback balloon = null,
            Func<string> hotkeyTextProvider = null,
            Action onTransferCompleted = null)
            : this(
                clipboard,
                new NativeInputPlatform(),
                settingsProvider,
                balloon,
                hotkeyTextProvider,
                onTransferCompleted,
                DefaultInjectPollIntervalMs,
                DefaultInjectTimeoutMs,
                DefaultRestoreDelayMs)
        {
        }

        /// <summary>
        /// 可注入构造（QA 测试用）：input 为 null 时回退 NativeInputPlatform；balloon 为 null 时气泡丢弃；
        /// hotkeyTextProvider 为 null 时使用默认热键文本；三个计时参数可在测试中调短，生产请用默认值。
        /// </summary>
        public ReceiverEngine(
            ClipboardAccess clipboard,
            IInputPlatform input,
            Func<AppSettings> settingsProvider,
            BalloonCallback balloon = null,
            Func<string> hotkeyTextProvider = null,
            Action onTransferCompleted = null,
            int injectPollIntervalMs = DefaultInjectPollIntervalMs,
            int injectTimeoutMs = DefaultInjectTimeoutMs,
            int restoreDelayMs = DefaultRestoreDelayMs)
        {
            _clip = clipboard ?? throw new ArgumentNullException("clipboard");
            _platform = _clip.Platform;
            _input = input ?? new NativeInputPlatform();
            _settingsProvider = settingsProvider ?? throw new ArgumentNullException("settingsProvider");
            _balloon = balloon ?? NoopBalloon;
            _hotkeyTextProvider = hotkeyTextProvider ?? (() => HotkeyRules.DefaultText);
            _onTransferCompleted = onTransferCompleted;
            _injectPollIntervalMs = Clamp(injectPollIntervalMs, 1, 1000);
            _injectTimeoutMs = Clamp(injectTimeoutMs, 1, 600000);
            _restoreDelayMs = Clamp(restoreDelayMs, 0, 600000);
            _injectTimer.Interval = _injectPollIntervalMs;
            _restoreTimer.Interval = _restoreDelayMs;
            _injectTimer.Tick += OnInjectTimerTick;
            _restoreTimer.Tick += OnRestoreTimerTick;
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
                _balloon("信封损坏或通道截断：" + reason, ToolTipIcon.Warning, 5000);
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
                _balloon("信封损坏或通道截断：" + ex.Message, ToolTipIcon.Warning, 5000);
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

                        topLevel = extracted.ToArray();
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

                try
                {
                    _onTransferCompleted?.Invoke();
                }
                catch (Exception ex)
                {
                    Log.Warn("刷新托盘菜单失败：" + ex.Message);
                }

                string hotkeyText = SafeHotkeyText();
                string balloonText;
                if (package.Kind == TransferKind.Files)
                {
                    balloonText = "已收到 " + displayName + "（" + Formatting.Bytes(sizeBytes) + "）｜按 " + hotkeyText + " 粘贴";
                }
                else if (package.Kind == TransferKind.Image)
                {
                    balloonText = "已收到图片 " + displayName + "（" + Formatting.Bytes(sizeBytes) + "）｜按 " + hotkeyText + " 粘贴";
                }
                else
                {
                    balloonText = "已收到文本（" + Formatting.Bytes(sizeBytes) + "）｜按 " + hotkeyText + " 粘贴";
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

        private void AddRecent(CompletedTransfer transfer)
        {
            _recent.Add(transfer);
            while (_recent.Count > MaxRecentTransfers)
            {
                _recent.RemoveAt(0);
            }
        }

        private void MarkCompleted(string id)
        {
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

        /// <summary>删除 Received 下早于 7 天且不在“最近 10 个”里的目录；任何失败都只记日志。</summary>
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

                DateTime cutoff = now.AddDays(-7);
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
                        Log.Info("已清理过期的接收目录：" + Path.GetFileName(directory));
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
        // 热键 / 托盘菜单触发：还原为原生剪贴板并（视条件）模拟 Ctrl+V
        // ------------------------------------------------------------------

        /// <summary>把最近完成的传输还原到剪贴板，并按条件自动粘贴。仅接收端有效。</summary>
        public void PasteLatest()
        {
            AppSettings settings = _settingsProvider();
            if (settings.Mode != BridgeModes.Receiver)
            {
                return;
            }

            CompletedTransfer transfer = Latest;
            if (transfer == null)
            {
                _balloon("还没有收到可还原的外网数据", ToolTipIcon.Info, 3000);
                return;
            }

            // 含可执行文件且未被允许：只保留在接收目录，不设置剪贴板、不模拟按键。
            if (transfer.ContainsExecutable && !settings.AllowExecutablePaste)
            {
                Log.Warn("最近接收「" + transfer.Name + "」含可执行文件，未自动粘贴");
                _balloon(
                    "收到含可执行文件的文件包，已还原到接收目录，未自动粘贴。可在托盘「打开接收目录」中处理。",
                    ToolTipIcon.Warning,
                    7000);
                return;
            }

            // 开始新的还原前，先取消尚未执行的旧注入/恢复定时器。
            CancelPendingPaste();

            IntPtr foreground = _input.GetForegroundWindow();

            // 当前剪贴板若仍是信封文本，记下来供粘贴后恢复；否则粘贴后不恢复（不改回非信封内容）。
            string restoreText = null;
            try
            {
                if (_platform.ContainsText(TextDataFormat.UnicodeText) || _platform.ContainsText(TextDataFormat.Text))
                {
                    string currentText = _platform.GetText(TextDataFormat.UnicodeText);
                    if (string.IsNullOrEmpty(currentText))
                    {
                        currentText = _platform.GetText(TextDataFormat.Text);
                    }

                    if (!string.IsNullOrEmpty(currentText) && EnvelopeCodec.LooksLikeEnvelope(currentText))
                    {
                        restoreText = currentText;
                    }
                }
            }
            catch (Exception ex)
            {
                Log.Warn("读取当前剪贴板信封失败：" + ex.Message);
            }

            _restoreEnvelopeText = restoreText;

            DataObject dataObject = null;
            Bitmap tempBitmap = null;
            bool written = false;
            uint sequence = 0;
            Exception writeError = null;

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
                            Log.Warn("最近接收的文件已不存在：" + transfer.Id);
                            _balloon("接收目录中的文件已不存在，无法粘贴：" + transfer.Name, ToolTipIcon.Error, 5000);
                            return;
                        }

                        if (paths.Count != transfer.TopLevelPaths.Count)
                        {
                            Log.Warn("最近接收的部分顶层项已不存在，仅还原仍存在的 " + paths.Count + "/" + transfer.TopLevelPaths.Count + " 项");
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
                            Log.Warn("最近接收的图片已不存在：" + transfer.Id);
                            _balloon("接收的图片文件已不存在，无法粘贴：" + transfer.Name, ToolTipIcon.Error, 5000);
                            return;
                        }

                        tempBitmap = LoadIndependentBitmap(path);
                        if (tempBitmap == null)
                        {
                            _balloon("读取接收的图片失败，无法粘贴", ToolTipIcon.Error, 5000);
                            return;
                        }

                        dataObject = new DataObject();
                        dataObject.SetImage(tempBitmap);
                        break;
                    }

                    case TransferKind.Text:
                    {
                        dataObject = new DataObject();
                        dataObject.SetText(transfer.TextContent ?? string.Empty, TextDataFormat.UnicodeText);
                        break;
                    }

                    default:
                        return;
                }

                written = _clip.TryWriteDataObject(dataObject, out sequence, out writeError);
            }
            catch (Exception ex)
            {
                writeError = ex;
                written = false;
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

            if (!written)
            {
                string reason = writeError != null ? writeError.Message : "未知错误";
                Log.Warn("写入原生剪贴板失败：" + reason);
                _balloon("还原到剪贴板失败：" + reason, ToolTipIcon.Error, 5000);
                return;
            }

            _nativeWriteSequence = sequence;
            _targetWindow = foreground;
            _waitingToInject = true;
            _injectWatch.Reset();
            _injectWatch.Start();
            _injectTimer.Interval = _injectPollIntervalMs;
            _injectTimer.Start();

            Log.Info("已还原到剪贴板（" + KindLabel(transfer.Kind) + "「" + transfer.Name + "」），等待修饰键释放，前台窗口=" + foreground.ToInt64());
        }

        private void OnInjectTimerTick(object sender, EventArgs e)
        {
            if (!_waitingToInject)
            {
                _injectTimer.Stop();
                return;
            }

            try
            {
                AppSettings settings = _settingsProvider();
                if (settings.Mode != BridgeModes.Receiver)
                {
                    CancelPendingPaste();
                    Log.Info("已切换为发送端模式，取消尚未执行的自动粘贴");
                    return;
                }

                bool foregroundUnchanged = _input.GetForegroundWindow() == _targetWindow;
                bool modifiersDown = _input.AreModifiersDown();

                // 安全保护：等待期间若剪贴板被其他程序改动，注入 Ctrl+V 会粘贴别的内容，改为不注入并提示手动粘贴。
                if (foregroundUnchanged && _platform.GetSequence() != _nativeWriteSequence)
                {
                    _waitingToInject = false;
                    _injectTimer.Stop();
                    Log.Info("等待粘贴期间剪贴板被修改，取消自动粘贴");
                    _balloon("剪贴板内容已变化，已取消自动粘贴，请按 Ctrl+V 粘贴", ToolTipIcon.Info, 4000);
                    return;
                }

                // 总超时/前台窗口变化优先于“已松键”判断：即使这次 tick 因 UI 线程繁忙而晚到、
                // 修饰键在等待期间已经松开，只要已超过总超时就不再自动注入，只提示手动 Ctrl+V。
                if (!foregroundUnchanged || _injectWatch.ElapsedMilliseconds >= _injectTimeoutMs)
                {
                    _waitingToInject = false;
                    _injectTimer.Stop();
                    Log.Info("未自动粘贴：" + (!foregroundUnchanged ? "前台窗口已变化" : "等待修饰键释放超时"));
                    _balloon("已还原到剪贴板，请按 Ctrl+V 粘贴", ToolTipIcon.Info, 4000);
                    return;
                }

                if (!modifiersDown)
                {
                    _waitingToInject = false;
                    _injectTimer.Stop();

                    bool sent = false;
                    try
                    {
                        sent = _input.SendCtrlV();
                    }
                    catch (Exception ex)
                    {
                        Log.Error("模拟 Ctrl+V 异常", ex);
                    }

                    if (sent)
                    {
                        Log.Info("已模拟 Ctrl+V，目标窗口句柄=" + _targetWindow.ToInt64());
                        if (settings.RestoreClipboardAfterPaste && _restoreEnvelopeText != null)
                        {
                            _restoreTimer.Interval = _restoreDelayMs;
                            _restoreTimer.Stop();
                            _restoreTimer.Start();
                        }
                        else
                        {
                            _restoreEnvelopeText = null;
                        }
                    }
                    else
                    {
                        Log.Warn("模拟 Ctrl+V 失败，已保留原生剪贴板内容");
                        _balloon("已还原到剪贴板，请按 Ctrl+V 粘贴", ToolTipIcon.Info, 4000);
                    }

                    return;
                }
            }
            catch (Exception ex)
            {
                _waitingToInject = false;
                _injectTimer.Stop();
                Log.Error("等待自动粘贴异常", ex);
                _balloon("已还原到剪贴板，请按 Ctrl+V 粘贴", ToolTipIcon.Info, 4000);
            }
        }

        private void OnRestoreTimerTick(object sender, EventArgs e)
        {
            _restoreTimer.Stop();
            try
            {
                AppSettings settings = _settingsProvider();
                string envelope = _restoreEnvelopeText;
                _restoreEnvelopeText = null;

                if (!settings.RestoreClipboardAfterPaste || settings.Mode != BridgeModes.Receiver)
                {
                    return;
                }

                if (string.IsNullOrEmpty(envelope))
                {
                    return;
                }

                // 仅当剪贴板仍是我们写入的原生内容时恢复；被别的程序改过就不动它。
                if (_platform.GetSequence() != _nativeWriteSequence)
                {
                    Log.Info("剪贴板已被其他程序修改，跳过恢复原信封");
                    return;
                }

                Exception error;
                if (_clip.TryWriteText(envelope, out _, out error))
                {
                    Log.Info("已恢复原剪贴板信封（" + envelope.Length + " 字符）");
                }
                else
                {
                    Log.Warn("恢复原剪贴板信封失败：" + (error != null ? error.Message : "未知错误"));
                }
            }
            catch (Exception ex)
            {
                Log.Error("恢复原剪贴板信封异常", ex);
            }
        }

        /// <summary>取消尚未执行的注入轮询与剪贴板恢复（模式切换、退出、重新触发时调用）。</summary>
        public void CancelPendingPaste()
        {
            try
            {
                _injectTimer.Stop();
                _restoreTimer.Stop();
            }
            catch
            {
                // 忽略。
            }

            _waitingToInject = false;
            _restoreEnvelopeText = null;
            _injectWatch.Reset();
        }

        // ------------------------------------------------------------------
        // 工具方法
        // ------------------------------------------------------------------

        private string SafeHotkeyText()
        {
            try
            {
                string text = _hotkeyTextProvider();
                return string.IsNullOrWhiteSpace(text) ? HotkeyRules.DefaultText : text;
            }
            catch
            {
                return HotkeyRules.DefaultText;
            }
        }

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
            try
            {
                CancelPendingPaste();
            }
            catch
            {
                // 忽略。
            }

            try
            {
                _injectTimer.Tick -= OnInjectTimerTick;
                _restoreTimer.Tick -= OnRestoreTimerTick;
                _injectTimer.Dispose();
                _restoreTimer.Dispose();
            }
            catch
            {
                // 忽略。
            }
        }
    }
}
