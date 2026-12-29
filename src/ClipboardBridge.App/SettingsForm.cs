using System;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.Windows.Forms;
using ClipboardBridge.Core;
using ClipboardBridge.Native;

namespace ClipboardBridge.App
{
    /// <summary>
    /// 设置对话框（手写布局，无 Designer 文件）。只在托盘菜单/双击托盘图标时以 ShowDialog 打开。
    /// 表单只编辑一份 AppSettings 的深拷贝；点“确定”后把结果交给 BridgeApplicationContext 应用
    /// （保存、热键注册、自启动同步都在那里完成）。取消/关闭不应用任何更改。
    /// </summary>
    internal sealed class SettingsForm : Form
    {
        private const string NoChunkHint = "默认不分块；单条信封适用于手动粘贴的文本通道。纯文本始终保持原生，不会自动改写。";
        private const string HotkeyHint = "点击热键框后按下组合键（至少包含 Ctrl、Alt 或 Win，可搭配 Shift）。普通 Ctrl+C / Ctrl+V 保持不变；全局热键仅在接收端模式注册。";

        private readonly AppSettings _original;
        private AppSettings _result;

        private RadioButton _senderRadio;
        private RadioButton _receiverRadio;
        private CheckBox _autoPackFilesCheck;
        private CheckBox _autoPackImagesCheck;
        private CheckBox _chunkingCheck;
        private CheckBox _restoreCheck;
        private CheckBox _allowExecutableCheck;
        private CheckBox _autoStartCheck;
        private ComboBox _imageEncodingCombo;
        private NumericUpDown _jpegQuality;
        private NumericUpDown _maxDimension;
        private NumericUpDown _maxMegabytes;
        private NumericUpDown _chunkChars;
        private NumericUpDown _chunkInterval;
        private HotkeyTextBox _hotkeyBox;
        private Label _dataDirLabel;
        private Button _openDirButton;
        private Button _resetButton;
        private Button _okButton;
        private Button _cancelButton;
        private TableLayoutPanel _root;
        private bool _loading;

        public SettingsForm(AppSettings current)
        {
            _original = (current ?? new AppSettings()).Clone();
            InitializeComponent();

            _loading = true;
            try
            {
                PopulateControls(_original);
            }
            finally
            {
                _loading = false;
            }

            UpdateDependentStates();
        }

        /// <summary>点“确定”并通过校验后的新设置；其他情况为 null。</summary>
        public AppSettings ResultSettings
        {
            get { return _result; }
        }

        // ------------------------------------------------------------------
        // 布局
        // ------------------------------------------------------------------

        private void InitializeComponent()
        {
            SuspendLayout();

            Text = "剪贴桥 - 设置";
            AutoScaleMode = AutoScaleMode.Font;
            Font = CreateUiFont();
            FormBorderStyle = FormBorderStyle.FixedDialog;
            MaximizeBox = false;
            MinimizeBox = false;
            ShowInTaskbar = false;
            StartPosition = FormStartPosition.CenterScreen;
            ClientSize = new Size(640, 720);
            AutoScroll = true;
            Icon = LoadWindowIcon();
            KeyPreview = false;

            var root = new TableLayoutPanel
            {
                Dock = DockStyle.Top,
                AutoSize = true,
                AutoSizeMode = AutoSizeMode.GrowAndShrink,
                ColumnCount = 1,
                RowCount = 5,
                Padding = new Padding(12, 10, 12, 8),
                Margin = new Padding(0)
            };
            root.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100F));
            _root = root;

            // ---------------- 模式 ----------------
            TableLayoutPanel modePanel;
            GroupBox modeGroup = CreateGroup("模式", out modePanel);
            var modeFlow = new FlowLayoutPanel
            {
                AutoSize = true,
                AutoSizeMode = AutoSizeMode.GrowAndShrink,
                FlowDirection = FlowDirection.LeftToRight,
                WrapContents = false,
                Margin = new Padding(0),
                Anchor = AnchorStyles.Left | AnchorStyles.Top
            };
            _senderRadio = new RadioButton { Text = "发送端（外网）", AutoSize = true, Margin = new Padding(0, 2, 28, 2) };
            _receiverRadio = new RadioButton { Text = "接收端（内网）", AutoSize = true, Margin = new Padding(0, 2, 0, 2) };
            modeFlow.Controls.Add(_senderRadio);
            modeFlow.Controls.Add(_receiverRadio);
            modePanel.Controls.Add(modeFlow, 0, 0);
            modePanel.SetColumnSpan(modeFlow, 2);

            // ---------------- 发送端选项 ----------------
            TableLayoutPanel senderPanel;
            GroupBox senderGroup = CreateGroup("发送端选项", out senderPanel);
            int row = 0;

            var autoPackFlow = new FlowLayoutPanel
            {
                AutoSize = true,
                AutoSizeMode = AutoSizeMode.GrowAndShrink,
                FlowDirection = FlowDirection.LeftToRight,
                WrapContents = false,
                Margin = new Padding(0),
                Anchor = AnchorStyles.Left | AnchorStyles.Top
            };
            _autoPackFilesCheck = new CheckBox { Text = "文件/文件夹", AutoSize = true, Margin = new Padding(0, 2, 20, 2) };
            _autoPackImagesCheck = new CheckBox { Text = "图片/截图", AutoSize = true, Margin = new Padding(0, 2, 0, 2) };
            autoPackFlow.Controls.Add(_autoPackFilesCheck);
            autoPackFlow.Controls.Add(_autoPackImagesCheck);
            AddCaption(senderPanel, row, "自动打包：");
            senderPanel.Controls.Add(autoPackFlow, 1, row);
            row++;

            AddCaption(senderPanel, row, "图片格式：");
            _imageEncodingCombo = new ComboBox
            {
                DropDownStyle = ComboBoxStyle.DropDownList,
                Width = 280,
                Margin = new Padding(0, 3, 0, 3),
                Anchor = AnchorStyles.Left
            };
            _imageEncodingCombo.Items.Add("自动（无透明转 JPEG）");
            _imageEncodingCombo.Items.Add("PNG（无损）");
            _imageEncodingCombo.Items.Add("JPEG");
            _imageEncodingCombo.SelectedIndexChanged += (s, e) => UpdateDependentStates();
            senderPanel.Controls.Add(_imageEncodingCombo, 1, row);
            row++;

            AddCaption(senderPanel, row, "JPEG 质量：");
            _jpegQuality = CreateNumeric(40, 100, 1, 110);
            senderPanel.Controls.Add(_jpegQuality, 1, row);
            row++;

            AddCaption(senderPanel, row, "最大边（像素，0=原始）：");
            _maxDimension = CreateNumeric(0, 16384, 64, 130);
            senderPanel.Controls.Add(_maxDimension, 1, row);
            row++;

            AddCaption(senderPanel, row, "自动打包上限（MB）：");
            _maxMegabytes = CreateNumeric(1, 100, 1, 110);
            senderPanel.Controls.Add(_maxMegabytes, 1, row);
            row++;

            _chunkingCheck = new CheckBox
            {
                Text = "分块发送（仅当跨网通道自动同步剪贴板时启用）",
                AutoSize = true,
                Margin = new Padding(0, 10, 0, 3),
                Anchor = AnchorStyles.Left
            };
            _chunkingCheck.CheckedChanged += (s, e) => UpdateDependentStates();
            senderPanel.Controls.Add(_chunkingCheck, 0, row);
            senderPanel.SetColumnSpan(_chunkingCheck, 2);
            row++;

            AddCaption(senderPanel, row, "每块字符数：");
            _chunkChars = CreateNumeric(10000, 5000000, 10000, 130);
            senderPanel.Controls.Add(_chunkChars, 1, row);
            row++;

            AddCaption(senderPanel, row, "块间隔（毫秒）：");
            _chunkInterval = CreateNumeric(200, 5000, 100, 110);
            senderPanel.Controls.Add(_chunkInterval, 1, row);
            row++;

            AddHint(senderPanel, row, NoChunkHint);
            senderPanel.RowCount = row + 1;

            // ---------------- 接收端选项 ----------------
            TableLayoutPanel receiverPanel;
            GroupBox receiverGroup = CreateGroup("接收端选项", out receiverPanel);
            row = 0;

            AddCaption(receiverPanel, row, "全局热键：");
            _hotkeyBox = new HotkeyTextBox
            {
                Width = 190,
                Margin = new Padding(0, 3, 0, 3),
                Anchor = AnchorStyles.Left
            };
            receiverPanel.Controls.Add(_hotkeyBox, 1, row);
            row++;

            AddHint(receiverPanel, row, HotkeyHint);
            row++;

            _restoreCheck = new CheckBox
            {
                Text = "还原粘贴后恢复原剪贴板内容",
                AutoSize = true,
                Margin = new Padding(0, 8, 0, 3),
                Anchor = AnchorStyles.Left
            };
            receiverPanel.Controls.Add(_restoreCheck, 0, row);
            receiverPanel.SetColumnSpan(_restoreCheck, 2);
            row++;

            _allowExecutableCheck = new CheckBox
            {
                Text = "允许自动粘贴可执行文件（不推荐）",
                AutoSize = true,
                Margin = new Padding(0, 3, 0, 3),
                Anchor = AnchorStyles.Left
            };
            receiverPanel.Controls.Add(_allowExecutableCheck, 0, row);
            receiverPanel.SetColumnSpan(_allowExecutableCheck, 2);
            row++;
            receiverPanel.RowCount = row;

            // ---------------- 通用 ----------------
            TableLayoutPanel generalPanel;
            GroupBox generalGroup = CreateGroup("通用", out generalPanel);
            row = 0;

            _autoStartCheck = new CheckBox
            {
                Text = "开机自动启动",
                AutoSize = true,
                Margin = new Padding(0, 3, 0, 6),
                Anchor = AnchorStyles.Left
            };
            generalPanel.Controls.Add(_autoStartCheck, 0, row);
            generalPanel.SetColumnSpan(_autoStartCheck, 2);
            row++;

            AddCaption(generalPanel, row, "接收目录：");
            var dirFlow = new FlowLayoutPanel
            {
                AutoSize = true,
                AutoSizeMode = AutoSizeMode.GrowAndShrink,
                FlowDirection = FlowDirection.LeftToRight,
                WrapContents = false,
                Margin = new Padding(0),
                Anchor = AnchorStyles.Left | AnchorStyles.Top
            };
            _dataDirLabel = new Label
            {
                AutoSize = false,
                Width = 380,
                Height = 24,
                AutoEllipsis = true,
                TextAlign = ContentAlignment.MiddleLeft,
                Margin = new Padding(0, 2, 8, 2)
            };
            _openDirButton = new Button
            {
                Text = "打开接收目录",
                AutoSize = true,
                MinimumSize = new Size(110, 28),
                Margin = new Padding(0, 0, 0, 0),
                UseVisualStyleBackColor = true
            };
            _openDirButton.Click += OnOpenDirClick;
            dirFlow.Controls.Add(_dataDirLabel);
            dirFlow.Controls.Add(_openDirButton);
            generalPanel.Controls.Add(dirFlow, 1, row);
            row++;
            generalPanel.RowCount = row;

            // ---------------- 底部按钮 ----------------
            var buttonPanel = new TableLayoutPanel
            {
                Dock = DockStyle.Fill,
                AutoSize = true,
                AutoSizeMode = AutoSizeMode.GrowAndShrink,
                ColumnCount = 3,
                RowCount = 1,
                Margin = new Padding(0, 2, 0, 0),
                Padding = new Padding(0)
            };
            buttonPanel.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
            buttonPanel.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100F));
            buttonPanel.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));

            _resetButton = new Button
            {
                Text = "恢复默认",
                AutoSize = true,
                MinimumSize = new Size(96, 30),
                Margin = new Padding(0),
                UseVisualStyleBackColor = true
            };
            _resetButton.Click += OnResetClick;

            var okCancelFlow = new FlowLayoutPanel
            {
                AutoSize = true,
                AutoSizeMode = AutoSizeMode.GrowAndShrink,
                FlowDirection = FlowDirection.LeftToRight,
                WrapContents = false,
                Margin = new Padding(0),
                Anchor = AnchorStyles.Right
            };
            _okButton = new Button
            {
                Text = "确定",
                AutoSize = true,
                MinimumSize = new Size(96, 30),
                Margin = new Padding(0, 0, 8, 0),
                UseVisualStyleBackColor = true
            };
            _okButton.Click += OnOkClick;
            _cancelButton = new Button
            {
                Text = "取消",
                AutoSize = true,
                MinimumSize = new Size(96, 30),
                Margin = new Padding(0),
                DialogResult = DialogResult.Cancel,
                UseVisualStyleBackColor = true
            };
            okCancelFlow.Controls.Add(_okButton);
            okCancelFlow.Controls.Add(_cancelButton);

            buttonPanel.Controls.Add(_resetButton, 0, 0);
            buttonPanel.Controls.Add(okCancelFlow, 2, 0);

            AcceptButton = _okButton;
            CancelButton = _cancelButton;

            root.Controls.Add(modeGroup, 0, 0);
            root.Controls.Add(senderGroup, 0, 1);
            root.Controls.Add(receiverGroup, 0, 2);
            root.Controls.Add(generalGroup, 0, 3);
            root.Controls.Add(buttonPanel, 0, 4);

            Controls.Add(root);
            ResumeLayout(true);
        }

        protected override void OnLoad(EventArgs e)
        {
            base.OnLoad(e);
            AdjustInitialSize();
        }

        /// <summary>按内容实际高度决定窗口高度，并限制在当前屏幕工作区内；放不下时由 AutoScroll 滚动。</summary>
        private void AdjustInitialSize()
        {
            try
            {
                if (_root == null)
                {
                    return;
                }

                int contentHeight = _root.PreferredSize.Height + Padding.Vertical + 4;
                Rectangle area = Screen.FromControl(this).WorkingArea;
                int maxHeight = Math.Max(360, area.Height - 80);
                int targetHeight = Math.Min(Math.Max(contentHeight, 320), maxHeight);

                if (ClientSize.Height != targetHeight)
                {
                    ClientSize = new Size(ClientSize.Width, targetHeight);
                }

                int x = area.Left + Math.Max(0, (area.Width - Width) / 2);
                int y = area.Top + Math.Max(0, (area.Height - Height) / 2);
                Location = new Point(x, y);
            }
            catch (Exception ex)
            {
                Log.Warn("调整设置窗口大小失败：" + ex.Message);
            }
        }

        private static Font CreateUiFont()
        {
            try
            {
                return new Font("Microsoft YaHei UI", 9F, FontStyle.Regular, GraphicsUnit.Point);
            }
            catch
            {
                return SystemFonts.MessageBoxFont ?? SystemFonts.DefaultFont;
            }
        }

        private static Icon LoadWindowIcon()
        {
            try
            {
                using (Stream stream = typeof(SettingsForm).Assembly.GetManifestResourceStream("ClipboardBridge.App.Assets.app.ico"))
                {
                    return stream != null ? new Icon(stream) : null;
                }
            }
            catch (Exception ex)
            {
                Log.Warn("加载设置窗口图标失败：" + ex.Message);
                return null;
            }
        }

        private static GroupBox CreateGroup(string title, out TableLayoutPanel panel)
        {
            var group = new GroupBox
            {
                Text = title,
                AutoSize = true,
                AutoSizeMode = AutoSizeMode.GrowAndShrink,
                Dock = DockStyle.Fill,
                Margin = new Padding(0, 0, 0, 8),
                Padding = new Padding(8, 4, 8, 6)
            };

            panel = new TableLayoutPanel
            {
                Dock = DockStyle.Fill,
                AutoSize = true,
                AutoSizeMode = AutoSizeMode.GrowAndShrink,
                ColumnCount = 2,
                Margin = new Padding(0),
                Padding = new Padding(0, 2, 0, 0)
            };
            panel.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
            panel.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100F));
            group.Controls.Add(panel);
            return group;
        }

        private static Label AddCaption(TableLayoutPanel panel, int row, string text)
        {
            var label = new Label
            {
                Text = text,
                AutoSize = true,
                Anchor = AnchorStyles.Left,
                Margin = new Padding(0, 6, 10, 4)
            };
            panel.Controls.Add(label, 0, row);
            return label;
        }

        private static void AddHint(TableLayoutPanel panel, int row, string text)
        {
            var label = new Label
            {
                Text = text,
                AutoSize = true,
                MaximumSize = new Size(560, 0),
                ForeColor = SystemColors.GrayText,
                Margin = new Padding(0, 6, 0, 3),
                Anchor = AnchorStyles.Left
            };
            panel.Controls.Add(label, 0, row);
            panel.SetColumnSpan(label, 2);
        }

        private static NumericUpDown CreateNumeric(int min, int max, int increment, int width)
        {
            var numeric = new NumericUpDown
            {
                Minimum = min,
                Maximum = max,
                Increment = increment,
                Width = width,
                DecimalPlaces = 0,
                ThousandsSeparator = false,
                Margin = new Padding(0, 3, 0, 3),
                Anchor = AnchorStyles.Left,
                TextAlign = HorizontalAlignment.Right
            };
            return numeric;
        }

        // ------------------------------------------------------------------
        // 数据装载 / 收集
        // ------------------------------------------------------------------

        private void PopulateControls(AppSettings settings)
        {
            _senderRadio.Checked = settings.Mode == BridgeModes.Sender;
            _receiverRadio.Checked = settings.Mode != BridgeModes.Sender;

            _autoPackFilesCheck.Checked = settings.AutoPackFiles;
            _autoPackImagesCheck.Checked = settings.AutoPackImages;

            _imageEncodingCombo.SelectedIndex = settings.ImageEncoding == "png" ? 1 : (settings.ImageEncoding == "jpeg" ? 2 : 0);
            SetNumeric(_jpegQuality, settings.JpegQuality);
            SetNumeric(_maxDimension, settings.MaxImageDimension);
            SetNumeric(_maxMegabytes, settings.MaxAutoPackMegabytes);

            _chunkingCheck.Checked = settings.ChunkingEnabled;
            SetNumeric(_chunkChars, settings.ChunkPayloadChars);
            SetNumeric(_chunkInterval, settings.ChunkIntervalMs);

            HotkeyGesture gesture;
            if (HotkeyGesture.TryParse(settings.ReceiverHotkey, out gesture) && HotkeyRules.HasRequiredModifier(gesture))
            {
                _hotkeyBox.SetGesture(gesture);
            }
            else
            {
                _hotkeyBox.SetTextFallback(settings.ReceiverHotkey ?? string.Empty);
            }

            _restoreCheck.Checked = settings.RestoreClipboardAfterPaste;
            _allowExecutableCheck.Checked = settings.AllowExecutablePaste;
            _autoStartCheck.Checked = settings.AutoStart;

            _dataDirLabel.Text = BridgePaths.ReceivedDirectory;
        }

        private static void SetNumeric(NumericUpDown numeric, int value)
        {
            decimal v = value;
            if (v < numeric.Minimum)
            {
                v = numeric.Minimum;
            }

            if (v > numeric.Maximum)
            {
                v = numeric.Maximum;
            }

            numeric.Value = v;
        }

        private void UpdateDependentStates()
        {
            bool chunking = _chunkingCheck.Checked;
            _chunkChars.Enabled = chunking;
            _chunkInterval.Enabled = chunking;

            // PNG 不涉及 JPEG 质量；自动或 JPEG 时可调。
            _jpegQuality.Enabled = _imageEncodingCombo.SelectedIndex != 1;
        }

        private AppSettings CollectSettings()
        {
            AppSettings settings = _original.Clone();

            settings.Mode = _senderRadio.Checked ? BridgeModes.Sender : BridgeModes.Receiver;
            settings.AutoPackFiles = _autoPackFilesCheck.Checked;
            settings.AutoPackImages = _autoPackImagesCheck.Checked;
            settings.ImageEncoding = _imageEncodingCombo.SelectedIndex == 1 ? "png" : (_imageEncodingCombo.SelectedIndex == 2 ? "jpeg" : "auto");
            settings.JpegQuality = (int)_jpegQuality.Value;
            settings.MaxImageDimension = (int)_maxDimension.Value;
            settings.MaxAutoPackMegabytes = (int)_maxMegabytes.Value;
            settings.ChunkingEnabled = _chunkingCheck.Checked;
            settings.ChunkPayloadChars = (int)_chunkChars.Value;
            settings.ChunkIntervalMs = (int)_chunkInterval.Value;
            settings.ReceiverHotkey = (_hotkeyBox.Text ?? string.Empty).Trim();
            settings.RestoreClipboardAfterPaste = _restoreCheck.Checked;
            settings.AllowExecutablePaste = _allowExecutableCheck.Checked;
            settings.AutoStart = _autoStartCheck.Checked;

            return SettingsStore.Normalize(settings);
        }

        // ------------------------------------------------------------------
        // 按钮
        // ------------------------------------------------------------------

        private void OnOkClick(object sender, EventArgs e)
        {
            if (_loading)
            {
                return;
            }

            string hotkeyText = (_hotkeyBox.Text ?? string.Empty).Trim();
            HotkeyGesture gesture;
            if (!HotkeyGesture.TryParse(hotkeyText, out gesture) || !HotkeyRules.HasRequiredModifier(gesture))
            {
                MessageBox.Show(
                    this,
                    "热键无效：请设置包含 Ctrl、Alt 或 Win 的组合键（例如 Ctrl+Alt+V）。\n点击热键框后直接按下组合键即可。",
                    "剪贴桥",
                    MessageBoxButtons.OK,
                    MessageBoxIcon.Warning);
                _hotkeyBox.Focus();
                return;
            }

            _result = CollectSettings();
            DialogResult = DialogResult.OK;
        }

        private void OnResetClick(object sender, EventArgs e)
        {
            AppSettings defaults = SettingsStore.Normalize(new AppSettings());
            bool previousLoading = _loading;
            _loading = true;
            try
            {
                PopulateControls(defaults);
            }
            finally
            {
                _loading = previousLoading;
            }

            UpdateDependentStates();
        }

        private void OnOpenDirClick(object sender, EventArgs e)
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
                MessageBox.Show(this, "打开接收目录失败：" + ex.Message, "剪贴桥", MessageBoxButtons.OK, MessageBoxIcon.Warning);
            }
        }
    }
}
