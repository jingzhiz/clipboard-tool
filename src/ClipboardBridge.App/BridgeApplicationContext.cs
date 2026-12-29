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
    /// 全局热键（仅接收端注册）、设置窗口的打开与应用、开机自启动同步。
    /// 所有成员只在 UI 线程（STA，有消息循环）访问。
    /// </summary>
    internal sealed class BridgeApplicationContext : ApplicationContext
    {
        private const int HotkeyId = 1;
        private const int ClipboardReadRetryDelayMs = 50;

        private readonly SettingsStore _store;
        private AppSettings _settings;

        private readonly IClipboardPlatform _clipboardPlatform;
        private readonly ClipboardAccess _clip;
        private readonly Timer _clipboardTimer = new Timer { Interval = ClipboardReadRetryDelayMs };
        private readonly Timer _startupWarningTimer = new Timer { Interval = 3300 };

        private NotifyIcon _tray;
        private ContextMenuStrip _menu;
        private ToolStripMenuItem _senderItem;
        private ToolStripMenuItem _receiverItem;
        private ToolStripMenuItem _pasteItem;
        private ToolStripMenuItem _openDirItem;
        private ToolStripMenuItem _settingsItem;
        private ToolStripMenuItem _exitItem;

        private ClipboardWatcher _watcher;
        private HotkeyManager _hotkeys;
        private SenderEngine _sender;
        private ReceiverEngine _receiver;

        private Icon _senderIcon;
        private Icon _receiverIcon;
        private bool _ownsSenderIcon;
        private bool _ownsReceiverIcon;

        // 当前已注册的全局热键；仅接收端模式下可能非空。
        private HotkeyGesture _activeHotkey;
        private string _startupWarning;

        // 剪贴板通知去抖：某个外部序列号已排队/处理中。
        private uint _pendingSequence;
        private bool _pendingValid;
        private int _readAttempts;

        private SettingsForm _settingsForm;
        private bool _disposed;

        /// <summary>
        /// 生产默认构造：剪贴板用 WinFormsClipboardPlatform，模拟输入用 NativeInputPlatform。
        /// </summary>
        public BridgeApplicationContext(bool startedByAutoStart)
            : this(startedByAutoStart, null, null)
        {
        }

        /// <summary>
        /// 可注入构造（QA 测试用）：clipboardPlatform / inputPlatform 为 null 时回退到生产实现。
        /// 剪贴板读写与序列号判断全部经由注入的平台；生产行为与无参数重载完全一致。
        /// </summary>
        public BridgeApplicationContext(bool startedByAutoStart, IClipboardPlatform clipboardPlatform, IInputPlatform inputPlatform)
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
            _startupWarningTimer.Tick += OnStartupWarningTimerTick;

            // ---------------- 引擎 ----------------
            _sender = new SenderEngine(_clip, () => _settings, ShowBalloon);
            _receiver = new ReceiverEngine(_clip, inputPlatform ?? new NativeInputPlatform(), () => _settings, ShowBalloon, ActiveHotkeyText, OnTransferCompleted);

            // ---------------- 剪贴板监听与热键窗口 ----------------
            _watcher = new ClipboardWatcher();
            _watcher.ClipboardChanged += OnClipboardChanged;

            _hotkeys = new HotkeyManager();
            _hotkeys.HotkeyPressed += OnHotkeyPressed;

            // 仅接收端模式注册热键；启动失败只气泡提示，不退出。
            RegisterHotkeyForCurrentMode();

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

            // 启动气泡：当前模式；热键失败告警稍后再弹，避免立刻覆盖模式说明。
            ShowModeBalloon();
            if (!string.IsNullOrEmpty(_startupWarning))
            {
                _startupWarningTimer.Stop();
                _startupWarningTimer.Start();
            }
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
            _openDirItem = new ToolStripMenuItem("打开接收目录");
            _settingsItem = new ToolStripMenuItem("设置...");
            _exitItem = new ToolStripMenuItem("退出");

            _senderItem.Click += (s, e) => SwitchMode(BridgeModes.Sender);
            _receiverItem.Click += (s, e) => SwitchMode(BridgeModes.Receiver);
            _pasteItem.Click += (s, e) => OnPasteMenuItemClick();
            _openDirItem.Click += (s, e) => OpenReceivedDirectory();
            _settingsItem.Click += (s, e) => OpenSettings();
            _exitItem.Click += (s, e) => ExitApplication();

            _menu = new ContextMenuStrip();
            ModernMenuStyler.Apply(_menu);
            _menu.Items.AddRange(new ToolStripItem[]
            {
                _senderItem,
                _receiverItem,
                new ToolStripSeparator(),
                _pasteItem,
                _openDirItem,
                _settingsItem,
                new ToolStripSeparator(),
                _exitItem
            });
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

                _pasteItem.Text = "粘贴最近接收 (" + ActiveHotkeyText() + ")";
                _pasteItem.Enabled = !sender && _receiver != null && _receiver.HasCompleted;
            }
            catch (Exception ex)
            {
                Log.Warn("刷新托盘状态失败：" + ex.Message);
            }
        }

        private void OnTransferCompleted()
        {
            UpdateTrayState();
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

        private void ShowModeBalloon()
        {
            if (_settings.Mode == BridgeModes.Sender)
            {
                ShowBalloon("发送端：复制图片/文件会自动打包成信封", ToolTipIcon.Info, 3000);
            }
            else
            {
                ShowBalloon("接收端：普通复制粘贴不变，按 " + ActiveHotkeyText() + " 还原并粘贴", ToolTipIcon.Info, 3000);
            }
        }

        private void OnStartupWarningTimerTick(object sender, EventArgs e)
        {
            _startupWarningTimer.Stop();
            if (!string.IsNullOrEmpty(_startupWarning))
            {
                ShowBalloon(_startupWarning, ToolTipIcon.Warning, 6000);
            }
        }

        private string ActiveHotkeyText()
        {
            if (_activeHotkey != null)
            {
                return _activeHotkey.ToString();
            }

            return string.IsNullOrWhiteSpace(_settings.ReceiverHotkey) ? HotkeyRules.DefaultText : _settings.ReceiverHotkey;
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

            if (mode == BridgeModes.Receiver)
            {
                // 切回接收端：先尝试注册热键；失败则保持发送端模式并明确告知。
                HotkeyGesture gesture;
                if (!HotkeyGesture.TryParse(_settings.ReceiverHotkey, out gesture) || !HotkeyRules.HasRequiredModifier(gesture))
                {
                    Log.Warn("无法切换到接收端：设置中的热键无效 " + _settings.ReceiverHotkey);
                    ShowMessage("无法切换到接收端：设置中的热键无效，请在「设置...」中更换热键。", MessageBoxIcon.Warning);
                    return;
                }

                try
                {
                    _hotkeys.Unregister(HotkeyId);
                }
                catch (Exception ex)
                {
                    Log.Warn("注销热键失败：" + ex.Message);
                }

                if (!TryRegisterSafe(gesture))
                {
                    _activeHotkey = null;
                    Log.Warn("无法切换到接收端：热键 " + gesture + " 注册失败");
                    ShowMessage("热键 " + gesture + " 注册失败（可能已被其他程序占用），仍保持发送端模式。请在「设置...」中更换接收热键。", MessageBoxIcon.Warning);
                    UpdateTrayState();
                    return;
                }

                _activeHotkey = gesture;

                AppSettings candidate = _settings.Clone();
                candidate.Mode = BridgeModes.Receiver;
                _settings = candidate;
                try
                {
                    _store.Save(candidate);
                }
                catch (Exception ex)
                {
                    Log.Error("保存模式失败", ex);
                    ShowBalloon("已切换到接收端，但保存设置失败：" + ex.Message, ToolTipIcon.Warning, 5000);
                }

                UpdateTrayState();
                ShowModeBalloon();
                Log.Info("已切换到接收端模式（热键 " + gesture + "）");
            }
            else
            {
                // 切到发送端：发送端不占用任何全局热键，立即注销；取消进行中的分块发送与待执行粘贴。
                try
                {
                    _hotkeys.Unregister(HotkeyId);
                }
                catch (Exception ex)
                {
                    Log.Warn("注销热键失败：" + ex.Message);
                }

                _activeHotkey = null;
                _sender.Cancel();
                _receiver.CancelPendingPaste();

                AppSettings candidate = _settings.Clone();
                candidate.Mode = BridgeModes.Sender;
                _settings = candidate;
                try
                {
                    _store.Save(candidate);
                }
                catch (Exception ex)
                {
                    Log.Error("保存模式失败", ex);
                    ShowBalloon("已切换到发送端，但保存设置失败：" + ex.Message, ToolTipIcon.Warning, 5000);
                }

                UpdateTrayState();
                ShowModeBalloon();
                Log.Info("已切换到发送端模式");
            }
        }

        // ==================================================================
        // 全局热键
        // ==================================================================

        private void RegisterHotkeyForCurrentMode()
        {
            _activeHotkey = null;
            _startupWarning = null;
            if (_settings.Mode != BridgeModes.Receiver)
            {
                // 发送端：不注册、不占用热键。
                return;
            }

            HotkeyGesture gesture;
            if (!HotkeyGesture.TryParse(_settings.ReceiverHotkey, out gesture) || !HotkeyRules.HasRequiredModifier(gesture))
            {
                Log.Warn("启动时热键无效：" + _settings.ReceiverHotkey);
                _startupWarning = "热键注册失败，请在设置中更换";
                return;
            }

            try
            {
                _hotkeys.Unregister(HotkeyId);
            }
            catch (Exception ex)
            {
                Log.Warn("注销热键失败：" + ex.Message);
            }

            if (!TryRegisterSafe(gesture))
            {
                Log.Warn("启动时注册热键失败：" + gesture + "（可能被其他程序占用或为系统保留组合）");
                _startupWarning = "热键注册失败，请在设置中更换";
                return;
            }

            _activeHotkey = gesture;
            Log.Info("已注册全局热键 " + gesture + "（id=" + HotkeyId + "）");
        }

        private bool TryRegisterSafe(HotkeyGesture gesture)
        {
            try
            {
                return _hotkeys.TryRegister(HotkeyId, gesture);
            }
            catch (Exception ex)
            {
                Log.Error("注册全局热键异常：" + gesture, ex);
                return false;
            }
        }

        private void OnHotkeyPressed(object sender, HotkeyPressedEventArgs e)
        {
            try
            {
                if (e == null || e.Id != HotkeyId)
                {
                    return;
                }

                if (_settings.Mode != BridgeModes.Receiver)
                {
                    // 发送端模式下热键已注销，正常不会进入这里。
                    return;
                }

                _receiver.PasteLatest();
            }
            catch (Exception ex)
            {
                Log.Error("热键处理异常", ex);
                ShowBalloon("粘贴失败：" + ex.Message, ToolTipIcon.Error, 5000);
            }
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
        /// 应用设置：校验热键 → （仅接收端）注册热键 → 保存 → 按需注销热键/同步自启动 → 更新内存设置与托盘。
        /// 热键注册失败时恢复旧热键并拒绝应用任何新设置；保存失败时回滚热键注册；自启动同步失败只气泡+日志。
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

            HotkeyGesture newGesture;
            if (!HotkeyGesture.TryParse(candidate.ReceiverHotkey, out newGesture) || !HotkeyRules.HasRequiredModifier(newGesture))
            {
                Log.Warn("拒绝应用设置：热键无效 " + candidate.ReceiverHotkey);
                ShowMessage("热键无效：请设置包含 Ctrl、Alt 或 Win 的组合键（例如 Ctrl+Alt+V）。", MessageBoxIcon.Warning);
                return false;
            }

            HotkeyGesture oldActive = _activeHotkey;
            HotkeyGesture oldConfigured = null;
            HotkeyGesture.TryParse(_settings.ReceiverHotkey, out oldConfigured);

            bool targetReceiver = candidate.Mode == BridgeModes.Receiver;
            bool registerAttempted = false;
            bool hotkeyUnavailable = false;

            if (targetReceiver)
            {
                if (oldActive != null && oldActive.Equals(newGesture))
                {
                    // 同一组合已注册，保持不动。
                }
                else if (_settings.Mode == BridgeModes.Receiver && oldActive == null && oldConfigured != null && oldConfigured.Equals(newGesture))
                {
                    // 之前就没注册成功（例如启动时被占用），本次也没有更换热键：再尝试注册一次；
                    // 成功则恢复可用，仍失败也不因此阻塞其它设置的保存，只再次提示。
                    registerAttempted = true;
                    try
                    {
                        _hotkeys.Unregister(HotkeyId);
                    }
                    catch (Exception ex)
                    {
                        Log.Warn("注销热键失败：" + ex.Message);
                    }

                    if (TryRegisterSafe(newGesture))
                    {
                        _activeHotkey = newGesture;
                        Log.Info("重试注册热键成功：" + newGesture);
                    }
                    else
                    {
                        _activeHotkey = null;
                        hotkeyUnavailable = true;
                    }
                }
                else
                {
                    registerAttempted = true;
                    try
                    {
                        _hotkeys.Unregister(HotkeyId);
                    }
                    catch (Exception ex)
                    {
                        Log.Warn("注销旧热键失败：" + ex.Message);
                    }

                    if (!TryRegisterSafe(newGesture))
                    {
                        bool restored = false;
                        if (oldActive != null)
                        {
                            try
                            {
                                _hotkeys.Unregister(HotkeyId);
                            }
                            catch
                            {
                                // 忽略。
                            }

                            restored = TryRegisterSafe(oldActive);
                        }

                        _activeHotkey = restored ? oldActive : null;
                        Log.Warn("设置未应用：热键 " + newGesture + " 注册失败" + (restored ? "，已恢复原热键 " + oldActive : "，原热键未能恢复"));
                        ShowMessage("热键 " + newGesture + " 注册失败（可能已被其他程序占用），新设置未应用。", MessageBoxIcon.Warning);
                        return false;
                    }

                    _activeHotkey = newGesture;
                }
            }

            // 保存设置（失败则回滚热键注册并拒绝应用）。
            try
            {
                _store.Save(candidate);
            }
            catch (Exception ex)
            {
                Log.Error("保存设置失败", ex);
                if (registerAttempted)
                {
                    try
                    {
                        _hotkeys.Unregister(HotkeyId);
                    }
                    catch
                    {
                        // 忽略。
                    }

                    bool restored = false;
                    if (oldActive != null)
                    {
                        restored = TryRegisterSafe(oldActive);
                    }

                    _activeHotkey = restored ? oldActive : null;
                }

                ShowMessage("保存设置失败：" + ex.Message, MessageBoxIcon.Error);
                return false;
            }

            bool modeChanged = !string.Equals(_settings.Mode, candidate.Mode, StringComparison.Ordinal);

            // 目标为发送端：发送端不持有全局热键，注销。
            if (!targetReceiver && _activeHotkey != null)
            {
                try
                {
                    _hotkeys.Unregister(HotkeyId);
                }
                catch (Exception ex)
                {
                    Log.Warn("注销热键失败：" + ex.Message);
                }

                _activeHotkey = null;
            }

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

                _receiver.CancelPendingPaste();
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
            Log.Info("设置已应用（模式=" + candidate.Mode + "，热键=" + candidate.ReceiverHotkey + "，热键已注册=" + (_activeHotkey != null) + "）");

            if (modeChanged)
            {
                ShowModeBalloon();
            }

            if (hotkeyUnavailable)
            {
                ShowBalloon("热键注册失败，请在设置中更换", ToolTipIcon.Warning, 6000);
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

                // 分块发送期间出现外部复制：立即终止分块循环，不覆盖用户的新内容。
                if (_sender.IsSending)
                {
                    _sender.Cancel();
                    Log.Info("检测到外部复制，已终止进行中的分块发送");
                }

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

                    if (_sender.IsSending)
                    {
                        _sender.Cancel();
                        Log.Info("检测到外部复制，已终止进行中的分块发送");
                    }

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
                    _startupWarningTimer.Stop();
                    _startupWarningTimer.Tick -= OnStartupWarningTimerTick;
                    _startupWarningTimer.Dispose();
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

                if (_hotkeys != null)
                {
                    try
                    {
                        _hotkeys.HotkeyPressed -= OnHotkeyPressed;
                        _hotkeys.UnregisterAll();
                        _hotkeys.Dispose();
                    }
                    catch (Exception ex)
                    {
                        Log.Warn("释放热键管理器失败：" + ex.Message);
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
