using System;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.Runtime.InteropServices;
using System.Windows.Forms;
using ClipboardBridge.Core;
using ClipboardBridge.Native;

namespace ClipboardBridge.App
{
    /// <summary>
    /// 托盘常驻上下文：唯一常驻界面是 NotifyIcon；没有主窗口。
    /// 负责：托盘菜单/图标/气泡、剪贴板通知的去抖与重试、发送端/接收端调度、自有写入抑制、
    /// 接收进度浮窗、设置窗口的打开与应用、开机自启动同步。
    /// 所有成员只在 UI 线程（STA，有消息循环）访问。
    /// </summary>
    internal sealed class BridgeApplicationContext : ApplicationContext
    {
        private const int ClipboardReadRetryDelayMs = 50;

        private readonly SettingsStore _store;
        private AppSettings _settings;

        private readonly IClipboardPlatform _clipboardPlatform;
        private readonly ClipboardAccess _clip;
        private readonly Timer _clipboardTimer = new Timer { Interval = ClipboardReadRetryDelayMs };

        private NotifyIcon _tray;
        private ContextMenuStrip _menu;
        private ToolStripMenuItem _senderItem;
        private ToolStripMenuItem _receiverItem;
        private ToolStripMenuItem _pasteItem;
        private ToolStripMenuItem _resendItem;
        private ToolStripMenuItem _openDirItem;
        private ToolStripMenuItem _settingsItem;
        private ToolStripMenuItem _exitItem;

        private ClipboardWatcher _watcher;
        private SenderEngine _sender;
        private ReceiverEngine _receiver;
        private ReceiveProgressPopup _progressPopup;

        private Icon _senderIcon;
        private Icon _receiverIcon;
        private bool _ownsSenderIcon;
        private bool _ownsReceiverIcon;

        // 剪贴板通知去抖：某个外部序列号已排队/处理中。
        private uint _pendingSequence;
        private bool _pendingValid;
        private int _readAttempts;

        private SettingsForm _settingsForm;
        private bool _disposed;

        /// <summary>
        /// 生产默认构造：剪贴板用 WinFormsClipboardPlatform。
        /// </summary>
        public BridgeApplicationContext(bool startedByAutoStart)
            : this(startedByAutoStart, null)
        {
        }

        /// <summary>
        /// 可注入构造（QA 测试用）：clipboardPlatform 为 null 时回退到生产实现。
        /// 剪贴板读写与序列号判断全部经由注入的平台；生产行为与无参数重载完全一致。
        /// </summary>
        public BridgeApplicationContext(bool startedByAutoStart, IClipboardPlatform clipboardPlatform)
        {
            _clipboardPlatform = clipboardPlatform ?? new WinFormsClipboardPlatform();
            _clip = new ClipboardAccess(_clipboardPlatform);

            // ---------------- 设置 ----------------
            SettingsStore store = null;
            AppSettings settings = null;
            try
            {
                store = new SettingsStore(BridgePaths.SettingsPath);
                settings = store.Load();
            }
            catch (Exception ex)
            {
                Log.Error("加载设置失败，使用默认设置", ex);
            }

            _store = store ?? new SettingsStore(BridgePaths.SettingsPath);
            _settings = settings != null ? SettingsStore.Normalize(settings) : SettingsStore.Normalize(new AppSettings());

            BridgePaths.EnsureDirectories();

            // 首次启动（settings.json 缺失）或损坏回退后，把规范化后的设置落盘，
            // 保证隔离数据目录里始终有可检查的 settings.json；写失败只记日志，不影响启动。
            try
            {
                _store.Save(_settings);
            }
            catch (Exception ex)
            {
                Log.Error("写入初始设置文件失败", ex);
            }

            // ---------------- 托盘与菜单 ----------------
            LoadIcons();
            BuildMenu();

            _tray = new NotifyIcon
            {
                ContextMenuStrip = _menu,
                Icon = _receiverIcon,
                Text = "剪贴桥"
            };
            _tray.DoubleClick += OnTrayDoubleClick;
            _tray.Visible = true;

            _clipboardTimer.Tick += OnClipboardTimerTick;

            // ---------------- 引擎 ----------------
            _progressPopup = new ReceiveProgressPopup();
            _sender = new SenderEngine(_clip, () => _settings, ShowBalloon, SetTrayStatus);
            _receiver = new ReceiverEngine(_clip, () => _settings, ShowBalloon, OnTransferCompleted, OnReceiveProgress);

            // ---------------- 剪贴板监听 ----------------
            _watcher = new ClipboardWatcher();
            _watcher.ClipboardChanged += OnClipboardChanged;

            // 开机自启动：设置开启时，每次启动都把注册表值修正为当前 exe 路径（程序移动后自动修复）；失败只记日志。
            if (_settings.AutoStart)
            {
                try
                {
                    AutoStartManager.SetEnabled(true, Application.ExecutablePath);
                }
                catch (Exception ex)
                {
                    Log.Error("启动时同步开机自启动失败", ex);
                }
            }

            _receiver.CleanupOldReceived(true);

            UpdateTrayState();
            Log.Info("剪贴桥已启动（模式=" + _settings.Mode + "，--startup=" + startedByAutoStart + "）");

            // 启动气泡：当前模式。
            ShowModeBalloon(_settings.AutoPackImages);
        }

        // ==================================================================
        // 图标 / 菜单 / 托盘状态
        // ==================================================================

        private void LoadIcons()
        {
            Size size = SystemInformation.SmallIconSize;
            _senderIcon = LoadIconResource("ClipboardBridge.App.Assets.sender.ico", size, out _ownsSenderIcon);
            _receiverIcon = LoadIconResource("ClipboardBridge.App.Assets.receiver.ico", size, out _ownsReceiverIcon);

            // 单个图标加载失败时互相补齐；都失败回退系统图标（SystemIcons 不能释放）。
            if (_receiverIcon == null && _senderIcon != null)
            {
                _receiverIcon = _senderIcon;
            }
            else if (_senderIcon == null && _receiverIcon != null)
            {
                _senderIcon = _receiverIcon;
            }

            if (_senderIcon == null || _receiverIcon == null)
            {
                DisposeOwnedIcon(ref _senderIcon, ref _ownsSenderIcon);
                DisposeOwnedIcon(ref _receiverIcon, ref _ownsReceiverIcon);
                _senderIcon = SystemIcons.Application;
                _receiverIcon = SystemIcons.Application;
                _ownsSenderIcon = false;
                _ownsReceiverIcon = false;
                Log.Warn("托盘图标资源加载失败，已回退为系统默认图标");
            }
        }

        private static Icon LoadIconResource(string resourceName, Size size, out bool owned)
        {
            owned = false;
            try
            {
                Stream stream = typeof(BridgeApplicationContext).Assembly.GetManifestResourceStream(resourceName);
                if (stream == null)
                {
                    Log.Warn("找不到嵌入图标资源：" + resourceName);
                    return null;
                }

                using (stream)
                {
                    var icon = new Icon(stream, size);
                    owned = true;
                    return icon;
                }
            }
            catch (Exception ex)
            {
                Log.Warn("加载嵌入图标失败：" + resourceName + "：" + ex.Message);
                return null;
            }
        }

        private void BuildMenu()
        {
            _senderItem = new ToolStripMenuItem("发送端（外网）");
            _receiverItem = new ToolStripMenuItem("接收端（内网）");
            _pasteItem = new ToolStripMenuItem("粘贴最近接收");
            _resendItem = new ToolStripMenuItem("重发上一个文件");
            _openDirItem = new ToolStripMenuItem("打开接收目录");
            _settingsItem = new ToolStripMenuItem("设置...");
            _exitItem = new ToolStripMenuItem("关闭剪贴桥（退出）");

            _senderItem.Click += (s, e) => SwitchMode(BridgeModes.Sender);
            _receiverItem.Click += (s, e) => SwitchMode(BridgeModes.Receiver);
            _pasteItem.Click += (s, e) => OnPasteMenuItemClick();
            _resendItem.Click += (s, e) => OnResendMenuItemClick();
            _openDirItem.Click += (s, e) => OpenReceivedDirectory();
            _settingsItem.Click += (s, e) => OpenSettings();
            _exitItem.Click += (s, e) => ExitApplication();

            _menu = new ContextMenuStrip();
            ModernMenuStyler.Apply(_menu);
            _menu.Opening += OnTrayMenuOpening;
            _menu.Items.AddRange(new ToolStripItem[]
            {
                _senderItem,
                _receiverItem,
                new ToolStripSeparator(),
                _pasteItem,
                _resendItem,
                _openDirItem,
                _settingsItem,
                new ToolStripSeparator(),
                _exitItem
            });
        }

        /// <summary>菜单展开前刷新勾选/禁用状态，避免长时间运行后显示旧状态。</summary>
        private void OnTrayMenuOpening(object sender, System.ComponentModel.CancelEventArgs e)
        {
            UpdateTrayState();
        }

        private void UpdateTrayState()
        {
            if (_tray == null)
            {
                return;
            }

            try
            {
                bool sender = _settings.Mode == BridgeModes.Sender;
                _tray.Icon = sender ? _senderIcon : _receiverIcon;
                _tray.Text = sender ? "剪贴桥 - 发送端（外网）" : "剪贴桥 - 接收端（内网）";

                _senderItem.Checked = sender;
                _receiverItem.Checked = !sender;

                _pasteItem.Enabled = !sender && _receiver != null && _receiver.HasCompleted;

                bool hasLast = sender && _sender != null && _sender.HasLastJob;
                string lastName = hasLast ? _sender.LastJobName : null;
                if (!string.IsNullOrEmpty(lastName) && lastName.Length > 40)
                {
                    lastName = lastName.Substring(0, 40) + "…";
                }

                _resendItem.Text = hasLast ? "重发上一个文件（" + lastName + "）" : "重发上一个文件";
                _resendItem.Enabled = hasLast;

                if (_exitItem != null)
                {
                    _exitItem.Text = "关闭剪贴桥（退出）";
                    _exitItem.Visible = true;
                }
            }
            catch (Exception ex)
            {
                Log.Warn("刷新托盘状态失败：" + ex.Message);
            }
        }

        /// <summary>SenderEngine 分块进度回调：有文字时显示到托盘（NotifyIcon.Text 上限 63 字符），null 恢复默认文案。</summary>
        private void SetTrayStatus(string text)
        {
            if (_tray == null || _disposed)
            {
                return;
            }

            try
            {
                if (string.IsNullOrEmpty(text))
                {
                    UpdateTrayState();
                    return;
                }

                string status = "剪贴桥 - " + text;
                if (status.Length > 63)
                {
                    status = status.Substring(0, 63);
                }

                _tray.Text = status;
            }
            catch (Exception ex)
            {
                Log.Warn("更新托盘状态失败：" + ex.Message);
            }
        }

        private void OnResendMenuItemClick()
        {
            try
            {
                if (_sender != null && _sender.ResendLast())
                {
                    UpdateTrayState();
                }
            }
            catch (Exception ex)
            {
                Log.Error("重发上一个文件失败", ex);
                ShowBalloon("重发失败：" + ex.Message, ToolTipIcon.Error, 5000);
            }
        }

        private void OnTransferCompleted()
        {
            UpdateTrayState();
        }

        /// <summary>ReceiverEngine 进度回调：在屏幕右下角显示 / 更新 / 隐藏接收进度浮窗（不抢焦点）。</summary>
        private void OnReceiveProgress(ReceiveProgressInfo info)
        {
            if (_disposed || _progressPopup == null)
            {
                return;
            }

            try
            {
                if (info == null)
                {
                    _progressPopup.HidePopup();
                }
                else
                {
                    _progressPopup.ShowProgress(info);
                }
            }
            catch (Exception ex)
            {
                Log.Warn("更新接收进度浮窗失败：" + ex.Message);
            }
        }

        private void OnTrayDoubleClick(object sender, EventArgs e)
        {
            OpenSettings();
        }

        private void OnPasteMenuItemClick()
        {
            try
            {
                if (_settings.Mode != BridgeModes.Receiver)
                {
                    return;
                }

                _receiver.PasteLatest();
            }
            catch (Exception ex)
            {
                Log.Error("托盘菜单粘贴异常", ex);
                ShowBalloon("粘贴失败：" + ex.Message, ToolTipIcon.Error, 5000);
            }
            finally
            {
                UpdateTrayState();
            }
        }

        private void OpenReceivedDirectory()
        {
            try
            {
                BridgePaths.EnsureDirectories();
                Process.Start(new ProcessStartInfo
                {
                    FileName = BridgePaths.ReceivedDirectory,
                    UseShellExecute = true
                });
            }
            catch (Exception ex)
            {
                Log.Error("打开接收目录失败", ex);
                ShowBalloon("打开接收目录失败：" + ex.Message, ToolTipIcon.Error, 5000);
            }
        }

        private void ShowBalloon(string text, ToolTipIcon icon = ToolTipIcon.Info, int timeoutMs = 3000)
        {
            try
            {
                if (_tray == null || !_tray.Visible)
                {
                    return;
                }

                _tray.ShowBalloonTip(timeoutMs, "剪贴桥", Formatting.Clamp(text, 250), icon);
            }
            catch (Exception ex)
            {
                Log.Warn("显示托盘气泡失败：" + ex.Message);
            }
        }

        private void ShowModeBalloon(bool autoPackImages = true)
        {
            if (_settings.Mode == BridgeModes.Sender)
            {
                // 发送开关全部关闭时不提示“会自动打包”，避免和实际行为矛盾。
                if (autoPackImages || _settings.AutoPackFiles)
                {
                    ShowBalloon("发送端：复制图片/文件会自动打包成信封", ToolTipIcon.Info, 3000);
                }
            }
            else
            {
                ShowBalloon("接收端：收到后自动写回剪贴板，直接 Ctrl+V 粘贴", ToolTipIcon.Info, 3000);
            }
        }

        // ==================================================================
        // 模式切换
        // ==================================================================

        private void SwitchMode(string mode)
        {
            if (mode != BridgeModes.Sender && mode != BridgeModes.Receiver)
            {
                return;
            }

            if (_settings.Mode == mode)
            {
                UpdateTrayState();
                return;
            }

            if (mode != BridgeModes.Receiver)
            {
                // 切到发送端：取消进行中的分块发送，隐藏接收进度浮窗。
                _sender.Cancel();
                OnReceiveProgress(null);
            }

            bool switchingToReceiver = mode == BridgeModes.Receiver;
            AppSettings candidate = _settings.Clone();
            candidate.Mode = mode;
            _settings = candidate;
            try
            {
                _store.Save(candidate);
            }
            catch (Exception ex)
            {
                Log.Error("保存模式失败", ex);
                ShowBalloon("已切换到" + (switchingToReceiver ? "接收端" : "发送端") + "，但保存设置失败：" + ex.Message, ToolTipIcon.Warning, 5000);
            }

            UpdateTrayState();
            ShowModeBalloon(candidate.AutoPackImages);
            Log.Info(switchingToReceiver ? "已切换到接收端模式" : "已切换到发送端模式");
        }

        // ==================================================================
        // 设置窗口与设置应用
        // ==================================================================

        private void OpenSettings()
        {
            if (_settingsForm != null)
            {
                try
                {
                    if (_settingsForm.WindowState == FormWindowState.Minimized)
                    {
                        _settingsForm.WindowState = FormWindowState.Normal;
                    }

                    _settingsForm.Activate();
                }
                catch
                {
                    // 忽略。
                }

                return;
            }

            SettingsForm form = null;
            try
            {
                form = new SettingsForm(_settings.Clone());
                _settingsForm = form;

                DialogResult result = form.ShowDialog();
                if (result == DialogResult.OK)
                {
                    AppSettings candidate = form.ResultSettings;
                    if (candidate != null)
                    {
                        TryApplySettings(candidate);
                    }
                }
            }
            catch (Exception ex)
            {
                Log.Error("设置窗口异常", ex);
                ShowMessage("打开设置失败：" + ex.Message, MessageBoxIcon.Error);
            }
            finally
            {
                _settingsForm = null;
                try
                {
                    form?.Dispose();
                }
                catch
                {
                    // 忽略。
                }

                UpdateTrayState();
            }
        }

        /// <summary>
        /// 应用设置：规范化 → 保存 → 按需取消发送/隐藏进度浮窗、同步自启动 → 更新内存设置与托盘。
        /// 保存失败拒绝应用；自启动同步失败只气泡+日志。
        /// </summary>
        private bool TryApplySettings(AppSettings rawSettings)
        {
            if (rawSettings == null)
            {
                return false;
            }

            AppSettings candidate;
            try
            {
                candidate = SettingsStore.Normalize(rawSettings);
            }
            catch (Exception ex)
            {
                Log.Error("规范化设置失败", ex);
                ShowMessage("设置无效：" + ex.Message, MessageBoxIcon.Warning);
                return false;
            }

            try
            {
                _store.Save(candidate);
            }
            catch (Exception ex)
            {
                Log.Error("保存设置失败", ex);
                ShowMessage("保存设置失败：" + ex.Message, MessageBoxIcon.Error);
                return false;
            }

            bool modeChanged = !string.Equals(_settings.Mode, candidate.Mode, StringComparison.Ordinal);

            if (modeChanged)
            {
                try
                {
                    _sender.Cancel();
                }
                catch
                {
                    // 忽略。
                }

                OnReceiveProgress(null);
            }

            // 开机自启动同步：只有在开关状态变化或保持开启时写注册表；失败只提示气泡并记日志。
            bool autoStartFailed = false;
            string autoStartError = null;
            if (candidate.AutoStart != _settings.AutoStart || candidate.AutoStart)
            {
                try
                {
                    AutoStartManager.SetEnabled(candidate.AutoStart, Application.ExecutablePath);
                }
                catch (Exception ex)
                {
                    autoStartFailed = true;
                    autoStartError = ex.Message;
                    Log.Error("同步开机自启动失败", ex);
                }
            }

            _settings = candidate;
            UpdateTrayState();
            Log.Info("设置已应用（模式=" + candidate.Mode + "）");

            if (modeChanged)
            {
                ShowModeBalloon(candidate.AutoPackImages);
            }

            if (autoStartFailed)
            {
                ShowBalloon("设置已保存，但开机自启动设置失败：" + autoStartError, ToolTipIcon.Warning, 5000);
            }

            return true;
        }

        private static void ShowMessage(string text, MessageBoxIcon icon)
        {
            try
            {
                MessageBox.Show(text, "剪贴桥", MessageBoxButtons.OK, icon);
            }
            catch (Exception ex)
            {
                Log.Warn("显示提示框失败：" + ex.Message);
            }
        }

        // ==================================================================
        // 剪贴板事件：去抖、重试、分派
        // ==================================================================

        private void OnClipboardChanged(object sender, EventArgs e)
        {
            try
            {
                if (_disposed)
                {
                    return;
                }

                // 自己写剪贴板期间的通知直接忽略。
                if (_clip.IsWriting)
                {
                    return;
                }

                uint sequence = _clipboardPlatform.GetSequence();

                // 通知来自我们最近一次成功写入：忽略。
                if (sequence == _clip.LastOwnSequence)
                {
                    return;
                }

                // 该序列号已排队/已处理，忽略重复通知。
                if (_pendingValid && sequence == _pendingSequence)
                {
                    return;
                }

                _pendingSequence = sequence;
                _pendingValid = true;
                _readAttempts = 0;

                // 分块发送期间出现外部复制：立即中断当前任务并提示，用户的新内容不会被覆盖。
                _sender.NotifyExternalCopy();

                // 等约 50ms 再读，避开源程序尚未释放剪贴板；读取被占用时由 Timer tick 重试。
                _clipboardTimer.Stop();
                _clipboardTimer.Interval = ClipboardReadRetryDelayMs;
                _clipboardTimer.Start();
            }
            catch (Exception ex)
            {
                Log.Error("剪贴板通知处理异常", ex);
            }
        }

        private void OnClipboardTimerTick(object sender, EventArgs e)
        {
            _clipboardTimer.Stop();
            if (_disposed)
            {
                return;
            }

            try
            {
                if (_clip.IsWriting)
                {
                    return;
                }

                uint current = _clipboardPlatform.GetSequence();
                if (!_pendingValid || current != _pendingSequence)
                {
                    // 读取前剪贴板又变了（用户又复制了别的内容）：改为处理最新序列，重新计时。
                    if (current == _clip.LastOwnSequence)
                    {
                        return; // 最新内容是我们自己的写入结果
                    }

                    _pendingSequence = current;
                    _pendingValid = true;
                    _readAttempts = 0;

                    _sender.NotifyExternalCopy();

                    _clipboardTimer.Interval = ClipboardReadRetryDelayMs;
                    _clipboardTimer.Start();
                    return;
                }

                if (_settings.Mode == BridgeModes.Sender)
                {
                    try
                    {
                        _sender.HandleClipboard(current);
                    }
                    catch (ExternalException ex)
                    {
                        if (_readAttempts < 3)
                        {
                            _readAttempts++;
                            Log.Info("读取剪贴板被占用，第 " + _readAttempts + " 次重试");
                            _clipboardTimer.Interval = ClipboardReadRetryDelayMs;
                            _clipboardTimer.Start();
                            return;
                        }

                        Log.Warn("读取剪贴板失败（重试 3 次后放弃）：" + ex.Message);
                    }

                    return;
                }

                // 接收端：只处理文本；只有 LooksLikeEnvelope 才交给接收引擎。
                string text = null;
                bool hasText = false;
                try
                {
                    hasText = _clipboardPlatform.ContainsText(TextDataFormat.UnicodeText) || _clipboardPlatform.ContainsText(TextDataFormat.Text);
                    if (hasText)
                    {
                        text = _clipboardPlatform.GetText(TextDataFormat.UnicodeText);
                        if (string.IsNullOrEmpty(text))
                        {
                            text = _clipboardPlatform.GetText(TextDataFormat.Text);
                        }
                    }
                }
                catch (ExternalException ex)
                {
                    if (_readAttempts < 3)
                    {
                        _readAttempts++;
                        Log.Info("读取剪贴板被占用，第 " + _readAttempts + " 次重试");
                        _clipboardTimer.Interval = ClipboardReadRetryDelayMs;
                        _clipboardTimer.Start();
                        return;
                    }

                    Log.Warn("读取剪贴板失败（重试 3 次后放弃）：" + ex.Message);
                    return;
                }

                if (hasText && !string.IsNullOrEmpty(text) && EnvelopeCodec.LooksLikeEnvelope(text))
                {
                    _receiver.HandleEnvelopeText(text);
                }
            }
            catch (ExternalException ex)
            {
                Log.Warn("处理剪贴板事件时读取被占用：" + ex.Message);
            }
            catch (Exception ex)
            {
                Log.Error("处理剪贴板事件异常", ex);
            }
        }

        // ==================================================================
        // 退出与释放
        // ==================================================================

        private void ExitApplication()
        {
            try
            {
                _tray.Visible = false;
            }
            catch
            {
                // 忽略。
            }

            ExitThread();
            Dispose();
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing && !_disposed)
            {
                _disposed = true;
                Log.Info("剪贴桥正在退出");

                try
                {
                    _clipboardTimer.Stop();
                    _clipboardTimer.Tick -= OnClipboardTimerTick;
                    _clipboardTimer.Dispose();
                }
                catch (Exception ex)
                {
                    Log.Warn("释放计时器失败：" + ex.Message);
                }

                if (_watcher != null)
                {
                    try
                    {
                        _watcher.ClipboardChanged -= OnClipboardChanged;
                        _watcher.Dispose();
                    }
                    catch (Exception ex)
                    {
                        Log.Warn("释放剪贴板监听失败：" + ex.Message);
                    }
                }

                if (_sender != null)
                {
                    try
                    {
                        _sender.Dispose();
                    }
                    catch (Exception ex)
                    {
                        Log.Warn("释放发送端失败：" + ex.Message);
                    }
                }

                if (_receiver != null)
                {
                    try
                    {
                        _receiver.Dispose();
                    }
                    catch (Exception ex)
                    {
                        Log.Warn("释放接收端失败：" + ex.Message);
                    }
                }

                if (_progressPopup != null)
                {
                    try
                    {
                        _progressPopup.Close();
                        _progressPopup.Dispose();
                        _progressPopup = null;
                    }
                    catch (Exception ex)
                    {
                        Log.Warn("释放接收进度浮窗失败：" + ex.Message);
                    }
                }

                if (_tray != null)
                {
                    try
                    {
                        _tray.Visible = false;
                        _tray.DoubleClick -= OnTrayDoubleClick;
                        _tray.Dispose();
                    }
                    catch (Exception ex)
                    {
                        Log.Warn("释放托盘图标失败：" + ex.Message);
                    }
                }

                if (_menu != null)
                {
                    try
                    {
                        _menu.Dispose();
                    }
                    catch
                    {
                        // 忽略。
                    }
                }

                DisposeOwnedIcon(ref _senderIcon, ref _ownsSenderIcon);
                DisposeOwnedIcon(ref _receiverIcon, ref _ownsReceiverIcon);
            }

            base.Dispose(disposing);
        }

        private static void DisposeOwnedIcon(ref Icon icon, ref bool owned)
        {
            try
            {
                if (owned && icon != null)
                {
                    icon.Dispose();
                }
            }
            catch
            {
                // 忽略。
            }

            icon = null;
            owned = false;
        }
    }
}
