using System;
using System.Diagnostics;
using System.Drawing;
using System.Runtime.InteropServices;
using System.Windows.Forms;
using ClipboardBridge.Core;

namespace ClipboardBridge.App
{
    /// <summary>
    /// 设置对话框（现代浅色视觉，手写布局，无 Designer 文件）。只在托盘菜单/双击托盘图标时以 ShowDialog 打开。
    /// 编辑一份 AppSettings 深拷贝，点“保存设置”后把结果交给 BridgeApplicationContext 应用（保存、自启动同步
    /// 都在那里完成）；取消/关闭不应用任何更改。卡片单列全宽堆叠，且只显示当前模式相关的卡片
    /// （接收端只看接收端，发送端只看发送端与分块），说明文字有足够空间完整显示。
    /// </summary>
    internal sealed class SettingsForm : Form
    {
        private const int DesignWidth = 860;

        private const string NoChunkHint = "已关闭：整份信封一次写入剪贴板；仅适合没有长度限制的通道。";
        private const string ChunkOnHint = "已开启：信封超过分块阈值才按每块大小切块，依次写入一遍；通道自动同步时内网自动拼回，缺块可在托盘右键“重发上一个文件”。";
        private const string ReceiverModeDescription = "普通复制粘贴不变，收到的内容自动写回剪贴板，直接 Ctrl+V。";
        private const string SenderModeDescription = "复制文件或图片自动打包成信封，经跨网通道同步到内网电脑。";

        private readonly AppSettings _original;
        private AppSettings _result;

        // 外壳
        private UiTitleBar _titleBar;
        private Panel _bodyScroll;
        private TableLayoutPanel _body;
        private Panel _footer;

        // Hero
        private UiSegmented _modeSelector;
        private Label _heroSubtitle;
        private UiIconTile _iconTile;
        private TableLayoutPanel _cardsGrid;

        // 卡片与内容
        private UiCard _senderCard;
        private UiCard _receiverCard;
        private UiCard _advancedCard;
        private UiCard _generalCard;
        private TableLayoutPanel _senderContent;
        private TableLayoutPanel _receiverContent;
        private TableLayoutPanel _advancedContent;
        private TableLayoutPanel _generalContent;

        // 字段控件（私有字段名沿用旧版，便于既有脚本/测试按名称定位；类型升级为自绘现代控件）
        private UiToggleSwitch _autoPackFilesCheck;
        private UiToggleSwitch _autoPackImagesCheck;
        private UiToggleSwitch _chunkingCheck;
        private UiToggleSwitch _allowExecutableCheck;
        private UiToggleSwitch _autoRestoreCheck;
        private UiToggleSwitch _textOnlyCheck;
        private UiToggleSwitch _restoreNativeCheck;
        private UiToggleSwitch _autoStartCheck;
        private UiSelect _imageEncodingCombo;
        private UiSelect _retentionCombo;
        private UiNumberBox _jpegQuality;
        private UiNumberBox _maxDimension;
        private UiNumberBox _maxMegabytes;
        private UiNumberBox _chunkThreshold;
        private UiNumberBox _chunkChars;
        private UiPathField _dataDirLabel;
        private UiCallout _chunkHint;
        private UiButton _openDirButton;
        private UiButton _resetButton;
        private UiButton _okButton;
        private UiButton _cancelButton;

        private ToolTip _toolTip;
        private Bitmap _titleIconBitmap;
        private Bitmap _heroIconBitmap;
        private Icon _windowIcon;
        private bool _loading;
        private ITaskbarList _taskbarList;
        private bool _minimizedTaskbarTab;

        [DllImport("dwmapi.dll")]
        private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attribute, ref int value, int size);

        [DllImport("user32.dll")]
        private static extern IntPtr SendMessage(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam);

        private const int WM_SETREDRAW = 0x000B;

        /// <summary>
        /// 批量改布局时挂起重绘：期间多次显隐卡片、改表格尺寸、改窗口大小都不会中途把半成品画出来，
        /// 结束后统一失效并重绘一次。仅当窗体已显示且句柄存在时生效。
        /// </summary>
        private int _redrawSuspendDepth;

        private void RunWithRedrawSuspended(Action action)
        {
            if (action == null)
            {
                return;
            }

            bool canSuspend = IsHandleCreated && Visible;
            bool outermost = canSuspend && _redrawSuspendDepth == 0;
            if (outermost)
            {
                SendMessage(Handle, WM_SETREDRAW, IntPtr.Zero, IntPtr.Zero);
            }

            if (canSuspend)
            {
                _redrawSuspendDepth++;
            }

            try
            {
                action();
            }
            finally
            {
                if (canSuspend)
                {
                    _redrawSuspendDepth--;
                    if (outermost)
                    {
                        SendMessage(Handle, WM_SETREDRAW, new IntPtr(1), IntPtr.Zero);
                        Invalidate(true);
                        Update();
                    }
                }
            }
        }

        [ComImport]
        [Guid("56FDF344-FD6D-11d0-958A-006097C9A090")]
        [ClassInterface(ClassInterfaceType.None)]
        private class TaskbarListComObject
        {
        }

        [ComImport]
        [Guid("56FDF342-FD6D-11d0-958A-006097C9A090")]
        [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        private interface ITaskbarList
        {
            void HrInit();

            void AddTab(IntPtr hwnd);

            void DeleteTab(IntPtr hwnd);

            void ActivateTab(IntPtr hwnd);

            void SetActiveAlt(IntPtr hwnd);
        }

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

            UpdateModeCards();
            UpdateDependentStates();
        }

        /// <summary>点“保存设置”并通过校验后的新设置；其他情况为 null。</summary>
        public AppSettings ResultSettings
        {
            get { return _result; }
        }

        // ------------------------------------------------------------------
        // 窗口外壳：无边框、自绘标题栏、滚动主体、固定底栏
        // ------------------------------------------------------------------

        protected override CreateParams CreateParams
        {
            get
            {
                CreateParams cp = base.CreateParams;
                cp.ClassStyle |= 0x20000; // CS_DROPSHADOW：无边框窗口也带系统投影（Win10 可用）
                cp.ExStyle |= 0x02000000; // WS_EX_COMPOSITED：整个窗口连同所有子控件先离屏合成再一次性呈现，消除布局/显隐/改尺寸时逐个子控件重绘造成的闪烁
                return cp;
            }
        }

        protected override void OnHandleCreated(EventArgs e)
        {
            base.OnHandleCreated(e);
            try
            {
                // Windows 11：请求 DWM 圆角；Win10 上该属性不受支持，忽略返回值即可（方形窗口同样可接受）。
                int preference = 2; // DWMWCP_ROUND
                DwmSetWindowAttribute(Handle, 33 /* DWMWA_WINDOW_CORNER_PREFERENCE */, ref preference, sizeof(int));
            }
            catch
            {
                // 老系统没有 dwmapi 的该属性，或 API 不存在：忽略。
            }
        }

        protected override void OnLoad(EventArgs e)
        {
            base.OnLoad(e);
            ApplyWindowSize(true);
        }

        protected override void OnResize(EventArgs e)
        {
            base.OnResize(e);
            // 从任务栏恢复后，撤掉最小化期间临时添加的任务栏按钮（详见 MinimizeWindow）。
            if (_minimizedTaskbarTab && WindowState != FormWindowState.Minimized)
            {
                _minimizedTaskbarTab = false;
                try
                {
                    if (_taskbarList != null && IsHandleCreated)
                    {
                        _taskbarList.DeleteTab(Handle);
                    }
                }
                catch
                {
                    // 忽略。
                }
            }
        }

        protected override void OnFormClosed(FormClosedEventArgs e)
        {
            if (_minimizedTaskbarTab)
            {
                _minimizedTaskbarTab = false;
                try
                {
                    if (_taskbarList != null && IsHandleCreated)
                    {
                        _taskbarList.DeleteTab(Handle);
                    }
                }
                catch
                {
                    // 忽略。
                }
            }

            base.OnFormClosed(e);
        }

        private void InitializeComponent()
        {
            SuspendLayout();

            AutoScaleDimensions = new SizeF(96F, 96F);
            AutoScaleMode = System.Windows.Forms.AutoScaleMode.Dpi;
            Font = UiTheme.Body;
            Text = "剪贴桥 - 设置";
            BackColor = UiTheme.PageBackground;
            ForeColor = UiTheme.TextPrimary;
            FormBorderStyle = FormBorderStyle.None;
            StartPosition = FormStartPosition.Manual;
            ShowInTaskbar = false;
            MaximizeBox = false;
            MinimizeBox = false;
            KeyPreview = false;
            DoubleBuffered = true;
            ClientSize = new Size(DesignWidth, 700);
            Padding = new Padding(0);

            // 图标：AppIcons 直接解析 ico 内的 PNG 帧；失败时窗口回退系统默认图标。
            _windowIcon = AppIcons.LoadIcon(AppIcons.App, 32);
            _titleIconBitmap = AppIcons.LoadBitmap(AppIcons.App, 24);
            _heroIconBitmap = AppIcons.LoadBitmap(AppIcons.App, 96);
            try
            {
                Icon = _windowIcon ?? SystemIcons.Application;
            }
            catch
            {
                // 忽略图标加载失败。
            }

            _titleBar = new UiTitleBar
            {
                Dock = DockStyle.Top,
                IconBitmap = _titleIconBitmap,
                TabIndex = 0
            };
            _titleBar.MinimizeRequested += (s, e) => MinimizeWindow();
            _titleBar.CloseRequested += (s, e) => RequestCancel();

            _bodyScroll = new Panel
            {
                Dock = DockStyle.Fill,
                AutoScroll = true,
                BackColor = UiTheme.PageBackground,
                Margin = new Padding(0),
                Padding = new Padding(0),
                TabIndex = 1
            };

            _body = new TableLayoutPanel
            {
                Dock = DockStyle.Top,
                AutoSize = true,
                AutoSizeMode = System.Windows.Forms.AutoSizeMode.GrowAndShrink,
                ColumnCount = 1,
                RowCount = 2,
                BackColor = UiTheme.PageBackground,
                Margin = new Padding(0),
                Padding = new Padding(26, 2, 26, 2),
                TabIndex = 0
            };
            _body.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100F));

            TableLayoutPanel hero = BuildHero();
            TableLayoutPanel cards = BuildCards();
            _body.Controls.Add(hero, 0, 0);
            _body.Controls.Add(cards, 0, 1);
            _bodyScroll.Controls.Add(_body);

            _footer = new Panel
            {
                Dock = DockStyle.Bottom,
                Height = 56,
                BackColor = UiTheme.PageBackground,
                Margin = new Padding(0),
                Padding = new Padding(0),
                TabIndex = 2
            };
            _footer.Paint += OnFooterPaint;
            _footer.Controls.Add(BuildFooter());

            Controls.Add(_bodyScroll);
            Controls.Add(_footer);
            Controls.Add(_titleBar);

            _toolTip = new ToolTip
            {
                AutoPopDelay = 8000,
                InitialDelay = 350,
                ReshowDelay = 100,
                ShowAlways = true
            };

            ResumeLayout(true);
        }

        private TableLayoutPanel BuildHero()
        {
            var hero = new TableLayoutPanel
            {
                Dock = DockStyle.Fill,
                AutoSize = true,
                AutoSizeMode = System.Windows.Forms.AutoSizeMode.GrowAndShrink,
                ColumnCount = 3,
                RowCount = 1,
                BackColor = UiTheme.PageBackground,
                Margin = new Padding(0, 4, 0, 8),
                Padding = new Padding(0),
                TabIndex = 0
            };
            hero.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
            hero.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100F));
            hero.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));

            _iconTile = new UiIconTile(_heroIconBitmap)
            {
                Anchor = AnchorStyles.Left,
                Margin = new Padding(0, 0, 16, 0)
            };
            hero.Controls.Add(_iconTile, 0, 0);

            var textStack = new TableLayoutPanel
            {
                ColumnCount = 1,
                RowCount = 2,
                AutoSize = true,
                AutoSizeMode = System.Windows.Forms.AutoSizeMode.GrowAndShrink,
                BackColor = UiTheme.PageBackground,
                Margin = new Padding(0),
                Padding = new Padding(0),
                Anchor = AnchorStyles.Left | AnchorStyles.Top
            };
            textStack.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100F));

            var titleRow = new FlowLayoutPanel
            {
                AutoSize = true,
                AutoSizeMode = System.Windows.Forms.AutoSizeMode.GrowAndShrink,
                FlowDirection = FlowDirection.LeftToRight,
                WrapContents = false,
                BackColor = UiTheme.PageBackground,
                Margin = new Padding(0),
                Padding = new Padding(0)
            };
            titleRow.Controls.Add(new Label
            {
                Text = "剪贴桥",
                Font = UiTheme.HeroTitle,
                ForeColor = UiTheme.TextPrimary,
                BackColor = UiTheme.PageBackground,
                AutoSize = true,
                Margin = new Padding(0),
                UseMnemonic = false
            });
            var versionBadge = new UiBadge
            {
                BackColor = UiTheme.PageBackground,
                BadgeBackColor = UiTheme.PrimarySoft,
                BadgeForeColor = UiTheme.Primary,
                Margin = new Padding(8, 7, 0, 0)
            };
            versionBadge.SetText(UiTheme.VersionText());
            titleRow.Controls.Add(versionBadge);
            textStack.Controls.Add(titleRow, 0, 0);

            _heroSubtitle = new Label
            {
                Text = ReceiverModeDescription,
                Font = UiTheme.HeroSubtitle,
                ForeColor = UiTheme.TextSecondary,
                BackColor = UiTheme.PageBackground,
                AutoSize = true,
                Margin = new Padding(1, 3, 0, 0),
                UseMnemonic = false
            };
            textStack.Controls.Add(_heroSubtitle, 0, 1);
            hero.Controls.Add(textStack, 1, 0);

            _modeSelector = new UiSegmented
            {
                Size = new Size(292, 42),
                Anchor = AnchorStyles.Right,
                Margin = new Padding(16, 0, 4, 0),
                BackColor = UiTheme.PageBackground,
                TabIndex = 0,
                Name = "modeSelector",
                AccessibleName = "剪贴桥模式"
            };
            Bitmap receiverIcon = AppIcons.LoadBitmap(AppIcons.Receiver, 32);
            Bitmap senderIcon = AppIcons.LoadBitmap(AppIcons.Sender, 32);
            _modeSelector.SetItems(new[] { "接收端（内网）", "发送端（外网）" }, new[] { receiverIcon, senderIcon });
            _modeSelector.SelectedIndexChanged += (s, e) => UpdateModeCards();
            hero.Controls.Add(_modeSelector, 2, 0);

            return hero;
        }

        /// <summary>卡片单列全宽堆叠：接收端 / 发送端 / 高级 / 通用；按当前模式只显示相关的卡片（见 UpdateModeCards）。</summary>
        private TableLayoutPanel BuildCards()
        {
            _cardsGrid = new TableLayoutPanel
            {
                Dock = DockStyle.Fill,
                AutoSize = true,
                AutoSizeMode = System.Windows.Forms.AutoSizeMode.GrowAndShrink,
                ColumnCount = 1,
                RowCount = 4,
                BackColor = UiTheme.PageBackground,
                Margin = new Padding(0),
                Padding = new Padding(0),
                TabIndex = 1
            };
            _cardsGrid.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100F));
            for (int i = 0; i < 4; i++)
            {
                _cardsGrid.RowStyles.Add(new RowStyle(SizeType.AutoSize));
            }

            _receiverCard = BuildReceiverCard(out _receiverContent);
            _senderCard = BuildSenderCard(out _senderContent);
            _advancedCard = BuildAdvancedCard(out _advancedContent);
            _generalCard = BuildGeneralCard(out _generalContent);
            UiCard[] cards = { _receiverCard, _senderCard, _advancedCard, _generalCard };
            for (int i = 0; i < cards.Length; i++)
            {
                cards[i].Dock = DockStyle.Fill;
                cards[i].Margin = new Padding(0, 0, 0, 8);
                cards[i].TabIndex = i;
                _cardsGrid.Controls.Add(cards[i], 0, i);
            }

            // 联动：分块开关控制两个分块数值框；图片格式为 PNG 时禁用 JPEG 质量。
            _chunkingCheck.CheckedChanged += (s, e) => UpdateDependentStates();
            _imageEncodingCombo.SelectedIndexChanged += (s, e) => UpdateDependentStates();
            return _cardsGrid;
        }

        private static UiCard CreateCard(out TableLayoutPanel content)
        {
            var card = new UiCard
            {
                Margin = new Padding(0),
                AutoSize = false
            };
            content = new TableLayoutPanel
            {
                Dock = DockStyle.Top,
                AutoSize = true,
                AutoSizeMode = System.Windows.Forms.AutoSizeMode.GrowAndShrink,
                ColumnCount = 2,
                BackColor = UiTheme.CardBackground,
                Margin = new Padding(0),
                Padding = new Padding(0)
            };
            content.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100F));
            content.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
            card.Controls.Add(content);
            return card;
        }

        private UiCard BuildSenderCard(out TableLayoutPanel content)
        {
            UiCard card = CreateCard(out content);
            int row = 0;

            AddFullRow(content, new UiCardHeader("发送端", "自动打包文件与图片，纯文本保持原生", UiTheme.SenderSoft, UiTheme.SenderOrange, UiGlyph.ArrowUp)
            {
                Dock = DockStyle.Fill,
                Margin = new Padding(0, 0, 0, 6)
            }, ref row);

            _autoPackFilesCheck = CreateToggle("autoPackFiles", "自动打包文件/文件夹", 0);
            AddToggleRow(content, ref row, "文件 / 文件夹", "复制后自动打包成信封", _autoPackFilesCheck);

            _autoPackImagesCheck = CreateToggle("autoPackImages", "自动打包图片/截图", 1);
            AddToggleRow(content, ref row, "图片 / 截图", "复制后自动编码为信封", _autoPackImagesCheck);

            AddDividerRow(content, ref row);

            _imageEncodingCombo = new UiSelect
            {
                Width = 176,
                TabIndex = 2,
                Name = "imageEncoding",
                AccessibleName = "图片编码格式"
            };
            _imageEncodingCombo.Items.Add("自动（无透明转 JPEG）");
            _imageEncodingCombo.Items.Add("PNG（无损）");
            _imageEncodingCombo.Items.Add("JPEG");
            _imageEncodingCombo.SelectedIndex = 0;
            AddFieldRow(content, ref row, "图片格式", "自动：透明用 PNG", _imageEncodingCombo);

            _jpegQuality = CreateNumber("jpegQuality", 40, 100, 1, 124, 3, "JPEG 质量");
            AddFieldRow(content, ref row, "JPEG 质量", "40–100，越大越清晰", _jpegQuality);

            _maxDimension = CreateNumber("maxDimension", 0, 16384, 64, 124, 4, "最大边（像素）");
            AddFieldRow(content, ref row, "最大边（像素）", "0 表示不缩放", _maxDimension);

            _maxMegabytes = CreateNumber("maxMegabytes", 1, 100, 1, 124, 5, "自动打包上限（MB）");
            AddFieldRow(content, ref row, "自动打包上限（MB）", "超过则不改写剪贴板", _maxMegabytes);

            content.RowCount = row;
            return card;
        }

        private UiCard BuildReceiverCard(out TableLayoutPanel content)
        {
            UiCard card = CreateCard(out content);
            int row = 0;

            AddFullRow(content, new UiCardHeader("接收端", "收到即写回剪贴板，直接 Ctrl+V", UiTheme.ReceiverSoft, UiTheme.ReceiverBlue, UiGlyph.ArrowDown)
            {
                Dock = DockStyle.Fill,
                Margin = new Padding(0, 0, 0, 6)
            }, ref row);

            _autoRestoreCheck = CreateToggle("autoRestoreOnReceive", "收到后自动写回剪贴板", 0);
            AddToggleRow(content, ref row, "收到后自动写回剪贴板", "分块全部到齐后立即还原为文件 / 图片 / 文本，直接 Ctrl+V 粘贴即可；关闭则保存在接收目录", _autoRestoreCheck);

            _allowExecutableCheck = CreateToggle("allowExecutablePaste", "允许自动写回含可执行文件的文件包", 1);
            var notRecommended = new UiBadge
            {
                BackColor = Color.White,
                BadgeBackColor = UiTheme.WarningSoft,
                BadgeForeColor = UiTheme.WarningAmber
            };
            notRecommended.SetText("不推荐");
            AddToggleRow(content, ref row, "允许自动写回含可执行文件的文件包", "默认只保存到接收目录、不写回剪贴板，防止误粘贴运行；仅可信来源开启", _allowExecutableCheck, notRecommended);

            content.RowCount = row;
            return card;
        }

        private UiCard BuildAdvancedCard(out TableLayoutPanel content)
        {
            UiCard card = CreateCard(out content);
            int row = 0;

            AddFullRow(content, new UiCardHeader("分块发送", "大文件自动切块，依次写入剪贴板", UiTheme.VioletSoft, UiTheme.Violet, UiGlyph.Sliders)
            {
                Dock = DockStyle.Fill,
                Margin = new Padding(0, 0, 0, 6)
            }, ref row);

            _chunkingCheck = CreateToggle("chunkingEnabled", "分块发送", 0);
            AddToggleRow(content, ref row, "自动分块发送", "跨网通道会自动同步剪贴板时开启（推荐）；分块期间请勿再复制其他内容，否则发送会中断", _chunkingCheck);

            _chunkThreshold = CreateNumber("chunkThresholdMegabytes", 1, 100, 1, 132, 1, "分块阈值 MB");
            AddFieldRow(content, ref row, "分块阈值（MB）", "信封超过这个大小才开始分块，否则整份一次写完；打包后信封体积约为原文件的 1.37 倍", _chunkThreshold);

            _chunkChars = CreateNumber("chunkPayloadChars", 1, AppSettings.MaxChunkPayloadChars / AppSettings.CharsPerMegabyte, 1, 132, 2, "每块大小 MB");
            AddFieldRow(content, ref row, "每块大小（MB）", "每块依次写入剪贴板，直到发完；通道较慢时可适当减小", _chunkChars);

            AddDividerRow(content, ref row);

            _textOnlyCheck = CreateToggle("textOnlyClipboardWrite", "只写纯文本信封", 3);
            AddToggleRow(content, ref row, "只写纯文本信封", "兼容只转发文本的跨网通道；关闭则信封附带原文件/图片", _textOnlyCheck);

            _restoreNativeCheck = CreateToggle("restoreNativeAfterSend", "发送后还原本地剪贴板内容", 4);
            AddToggleRow(content, ref row, "发送后还原本地剪贴板内容", "信封写完约 1.5 秒后把原截图 / 文件写回，本机 Ctrl+V 仍是原生内容；靠手动粘贴文本框的通道请关闭", _restoreNativeCheck);

            EnsureRow(content, row);
            _chunkHint = new UiCallout
            {
                Text = NoChunkHint,
                BaseColor = UiTheme.CardBackground,
                BackColor = UiTheme.CardBackground,
                Anchor = AnchorStyles.Left | AnchorStyles.Right,
                Margin = new Padding(0, 7, 0, 2)
            };
            content.Controls.Add(_chunkHint, 0, row);
            content.SetColumnSpan(_chunkHint, 2);
            row++;

            content.RowCount = row;
            return card;
        }

        private UiCard BuildGeneralCard(out TableLayoutPanel content)
        {
            UiCard card = CreateCard(out content);
            int row = 0;

            AddFullRow(content, new UiCardHeader("通用", "启动、本地目录与清理", UiTheme.EmeraldSoft, UiTheme.Emerald, UiGlyph.Folder)
            {
                Dock = DockStyle.Fill,
                Margin = new Padding(0, 0, 0, 6)
            }, ref row);

            _autoStartCheck = CreateToggle("autoStart", "开机自动启动", 0);
            AddToggleRow(content, ref row, "开机自动启动", "登录 Windows 后在托盘自动运行", _autoStartCheck);

            AddDividerRow(content, ref row);

            _retentionCombo = new UiSelect
            {
                Width = 176,
                TabIndex = 3,
                Name = "receiveRetentionDays",
                AccessibleName = "接收文件保留期"
            };
            _retentionCombo.Items.Add("3 天");
            _retentionCombo.Items.Add("1 周");
            _retentionCombo.Items.Add("1 个月");
            _retentionCombo.SelectedIndex = 0;
            AddFieldRow(content, ref row, "接收文件保留", "超过保留期的接收目录在启动与每次接收后自动清理", _retentionCombo);

            Control dirLabel = CreateLabelStack("接收目录", "收到的文件保存在这里", null);
            dirLabel.Dock = DockStyle.Fill;
            dirLabel.Margin = new Padding(0, 3, 8, 3);
            EnsureRow(content, row);
            content.Controls.Add(dirLabel, 0, row);
            _openDirButton = CreateButton("打开接收目录", UiButtonStyle.Secondary, 122, 34);
            _openDirButton.CornerRadius = 9;
            _openDirButton.TabIndex = 1;
            _openDirButton.Name = "openReceivedDirButton";
            _openDirButton.AccessibleName = "打开接收目录";
            _openDirButton.Anchor = AnchorStyles.Right;
            _openDirButton.Margin = new Padding(8, 0, 0, 0);
            _openDirButton.Click += OnOpenDirClick;
            content.Controls.Add(_openDirButton, 1, row);
            row++;

            _dataDirLabel = new UiPathField
            {
                Dock = DockStyle.Fill,
                Height = 36,
                Margin = new Padding(0, 3, 0, 0),
                Name = "dataDirLabel",
                TabIndex = 2,
                BackColor = UiTheme.CardBackground,
                Text = BridgePaths.ReceivedDirectory
            };
            EnsureRow(content, row);
            content.Controls.Add(_dataDirLabel, 0, row);
            content.SetColumnSpan(_dataDirLabel, 2);
            row++;

            content.RowCount = row;
            return card;
        }

        private Control BuildFooter()
        {
            var layout = new TableLayoutPanel
            {
                Dock = DockStyle.Fill,
                ColumnCount = 3,
                RowCount = 1,
                BackColor = UiTheme.PageBackground,
                Margin = new Padding(0),
                Padding = new Padding(26, 8, 26, 10),
                TabIndex = 0
            };
            layout.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
            layout.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100F));
            layout.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));

            _resetButton = CreateButton("恢复默认", UiButtonStyle.Ghost, 92, 38);
            _resetButton.TabIndex = 0;
            _resetButton.Name = "resetButton";
            _resetButton.AccessibleName = "恢复默认设置";
            _resetButton.Click += OnResetClick;

            _cancelButton = CreateButton("取消", UiButtonStyle.Secondary, 88, 38);
            _cancelButton.DialogResult = DialogResult.Cancel;
            _cancelButton.TabIndex = 1;
            _cancelButton.Name = "cancelButton";
            _cancelButton.AccessibleName = "取消";
            _cancelButton.Margin = new Padding(0, 0, 10, 0);
            _cancelButton.Click += (s, e) => RequestCancel();

            _okButton = CreateButton("保存设置", UiButtonStyle.Primary, 106, 38);
            _okButton.TabIndex = 2;
            _okButton.Name = "okButton";
            _okButton.AccessibleName = "保存设置";
            _okButton.Margin = new Padding(0);
            _okButton.Click += OnOkClick;

            var rightFlow = new FlowLayoutPanel
            {
                AutoSize = true,
                AutoSizeMode = System.Windows.Forms.AutoSizeMode.GrowAndShrink,
                FlowDirection = FlowDirection.LeftToRight,
                WrapContents = false,
                BackColor = UiTheme.PageBackground,
                Margin = new Padding(0),
                Padding = new Padding(0),
                Anchor = AnchorStyles.Right
            };
            rightFlow.Controls.Add(_cancelButton);
            rightFlow.Controls.Add(_okButton);

            layout.Controls.Add(_resetButton, 0, 0);
            layout.Controls.Add(rightFlow, 2, 0);

            AcceptButton = _okButton;
            CancelButton = _cancelButton;
            return layout;
        }

        // ------------------------------------------------------------------
        // 布局辅助
        // ------------------------------------------------------------------

        private static void EnsureRow(TableLayoutPanel panel, int row)
        {
            if (panel.RowCount < row + 1)
            {
                panel.RowCount = row + 1;
            }
        }

        private static void AddFullRow(TableLayoutPanel panel, Control control, ref int row)
        {
            EnsureRow(panel, row);
            panel.Controls.Add(control, 0, row);
            panel.SetColumnSpan(control, 2);
            row++;
        }

        private static void AddToggleRow(TableLayoutPanel panel, ref int row, string title, string caption, UiToggleSwitch toggle, Control tag = null)
        {
            Control left = CreateLabelStack(title, caption, tag);
            left.Dock = DockStyle.Fill;
            left.Margin = new Padding(0, 2, 8, 2);
            EnsureRow(panel, row);
            panel.Controls.Add(left, 0, row);
            toggle.Anchor = AnchorStyles.Right;
            toggle.Margin = new Padding(8, 0, 0, 0);
            panel.Controls.Add(toggle, 1, row);
            row++;
        }

        private static void AddFieldRow(TableLayoutPanel panel, ref int row, string title, string caption, Control field)
        {
            Control left = CreateLabelStack(title, caption, null);
            left.Dock = DockStyle.Fill;
            left.Margin = new Padding(0, 2, 8, 2);
            EnsureRow(panel, row);
            panel.Controls.Add(left, 0, row);
            field.Anchor = AnchorStyles.Right;
            field.Margin = new Padding(8, 0, 0, 0);
            panel.Controls.Add(field, 1, row);
            row++;
        }

        private static void AddDividerRow(TableLayoutPanel panel, ref int row)
        {
            EnsureRow(panel, row);
            var divider = new UiDivider
            {
                Dock = DockStyle.Fill,
                Margin = new Padding(0, 7, 0, 7)
            };
            panel.Controls.Add(divider, 0, row);
            panel.SetColumnSpan(divider, 2);
            row++;
        }

        /// <summary>左侧标题 + 灰色说明的两行标签组（可选标题行尾标签，例如“不推荐”徽标）。</summary>
        private static Control CreateLabelStack(string title, string caption, Control tag)
        {
            var stack = new TableLayoutPanel
            {
                ColumnCount = 1,
                RowCount = string.IsNullOrEmpty(caption) ? 1 : 2,
                AutoSize = true,
                AutoSizeMode = System.Windows.Forms.AutoSizeMode.GrowAndShrink,
                BackColor = UiTheme.CardBackground,
                Margin = new Padding(0),
                Padding = new Padding(0),
                Anchor = AnchorStyles.Left
            };
            stack.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100F));

            var titleRow = new FlowLayoutPanel
            {
                AutoSize = true,
                AutoSizeMode = System.Windows.Forms.AutoSizeMode.GrowAndShrink,
                FlowDirection = FlowDirection.LeftToRight,
                WrapContents = false,
                BackColor = UiTheme.CardBackground,
                Margin = new Padding(0),
                Padding = new Padding(0)
            };
            titleRow.Controls.Add(new Label
            {
                Text = title,
                Font = UiTheme.Body,
                ForeColor = UiTheme.TextPrimary,
                BackColor = UiTheme.CardBackground,
                AutoSize = true,
                Margin = new Padding(0),
                UseMnemonic = false
            });
            stack.Controls.Add(titleRow, 0, 0);

            if (!string.IsNullOrEmpty(caption))
            {
                var captionRow = new FlowLayoutPanel
                {
                    AutoSize = true,
                    AutoSizeMode = System.Windows.Forms.AutoSizeMode.GrowAndShrink,
                    FlowDirection = FlowDirection.LeftToRight,
                    WrapContents = false,
                    BackColor = UiTheme.CardBackground,
                    Margin = new Padding(0, 1, 0, 0),
                    Padding = new Padding(0)
                };
                var captionLabel = new Label
                {
                    Text = caption,
                    Font = UiTheme.Caption,
                    ForeColor = UiTheme.TextSecondary,
                    BackColor = UiTheme.CardBackground,
                    AutoSize = true,
                    Margin = new Padding(0),
                    UseMnemonic = false
                };
                captionRow.Controls.Add(captionLabel);
                if (tag != null)
                {
                    tag.Margin = new Padding(6, 0, 0, 0);
                    captionRow.Controls.Add(tag);
                }

                stack.Controls.Add(captionRow, 0, 1);

                // 说明文字不得超出标签列：列宽确定后把它限制在该宽度内自动换行（而不是被右侧控件裁掉）。
                EventHandler fitCaption = (s, e) =>
                {
                    int available = stack.ClientSize.Width - (tag != null ? tag.Width + 6 : 0);
                    if (available < 160)
                    {
                        available = 160;
                    }

                    Size limit = new Size(available, 0);
                    if (captionLabel.MaximumSize != limit)
                    {
                        captionLabel.MaximumSize = limit;
                    }
                };
                stack.SizeChanged += fitCaption;
            }
            else if (tag != null)
            {
                tag.Margin = new Padding(6, 2, 0, 0);
                titleRow.Controls.Add(tag);
            }

            return stack;
        }

        private static UiToggleSwitch CreateToggle(string name, string accessibleName, int tabIndex)
        {
            return new UiToggleSwitch
            {
                Name = name,
                AccessibleName = accessibleName,
                TabIndex = tabIndex,
                TabStop = true
            };
        }

        private static UiNumberBox CreateNumber(string name, int minimum, int maximum, int increment, int width, int tabIndex, string accessibleName)
        {
            return new UiNumberBox
            {
                Name = name,
                AccessibleName = accessibleName,
                Minimum = minimum,
                Maximum = maximum,
                Increment = increment,
                Width = width,
                TabIndex = tabIndex
            };
        }

        private static UiButton CreateButton(string text, UiButtonStyle style, int width, int height)
        {
            return new UiButton
            {
                Text = text,
                Style = style,
                Size = new Size(width, height),
                CornerRadius = 10,
                Font = style == UiButtonStyle.Primary ? UiTheme.ButtonStrongFont : UiTheme.ButtonFont
            };
        }

        // ------------------------------------------------------------------
        // 尺寸测量：卡片高度随内容、窗口高度随内容并限制在工作区内（超出时主体滚动）
        // ------------------------------------------------------------------

        private void UpdateCalloutWidths()
        {
            if (_chunkHint == null || _advancedContent == null)
            {
                return;
            }

            int width = _advancedContent.ClientSize.Width;
            if (width < 80)
            {
                width = _advancedContent.PreferredSize.Width;
            }

            if (width < 80)
            {
                width = 320;
            }

            _chunkHint.MaximumSize = new Size(width, 0);
        }

        private static void UpdateCardHeight(UiCard card, TableLayoutPanel content)
        {
            if (card == null || content == null)
            {
                return;
            }

            content.PerformLayout();
            int height = content.Height + card.Padding.Vertical;
            if (height < 40)
            {
                height = 40;
            }

            if (card.Height != height)
            {
                card.Height = height;
            }
        }

        private void UpdateCardHeights()
        {
            UpdateCardHeight(_senderCard, _senderContent);
            UpdateCardHeight(_receiverCard, _receiverContent);
            UpdateCardHeight(_advancedCard, _advancedContent);
            UpdateCardHeight(_generalCard, _generalContent);
        }

        private void ApplyWindowSize(bool center)
        {
            try
            {
                Rectangle area = Screen.PrimaryScreen.WorkingArea;
                int maxWidth = Math.Max(560, area.Width - 24);
                int maxHeight = Math.Max(420, area.Height - 24);
                int width = Width > 0 ? Width : DesignWidth;
                if (width > maxWidth)
                {
                    width = maxWidth;
                }

                if (ClientSize.Width != width)
                {
                    ClientSize = new Size(width, ClientSize.Height);
                }

                UpdateCalloutWidths();
                PerformLayout();
                UpdateCardHeights();
                _body.PerformLayout();

                int chrome = _titleBar.Height + _footer.Height;
                int contentHeight = _body.Height > 0 ? _body.Height : _body.PreferredSize.Height;
                int targetHeight = Math.Min(chrome + contentHeight + 1, maxHeight);
                if (targetHeight < 360)
                {
                    targetHeight = Math.Min(360, maxHeight);
                }

                if (ClientSize.Height != targetHeight)
                {
                    ClientSize = new Size(width, targetHeight);
                }

                // 宽度可能因滚动条出现而变化：再做一次测量，尽量让内容完整时没有多余滚动条。
                UpdateCalloutWidths();
                UpdateCardHeights();
                _body.PerformLayout();

                if (center)
                {
                    int x = area.Left + Math.Max(0, (area.Width - Width) / 2);
                    int y = area.Top + Math.Max(0, (area.Height - Height) / 2);
                    Location = new Point(x, y);
                }
            }
            catch (Exception ex)
            {
                Log.Warn("调整设置窗口大小失败：" + ex.Message);
            }
        }

        // ------------------------------------------------------------------
        // 数据装载 / 收集 / 联动状态
        // ------------------------------------------------------------------

        private void PopulateControls(AppSettings settings)
        {
            _modeSelector.SelectedIndex = settings.Mode == BridgeModes.Sender ? 1 : 0;

            _autoPackFilesCheck.Checked = settings.AutoPackFiles;
            _autoPackImagesCheck.Checked = settings.AutoPackImages;

            _imageEncodingCombo.SelectedIndex = settings.ImageEncoding == "png" ? 1 : (settings.ImageEncoding == "jpeg" ? 2 : 0);
            _jpegQuality.Value = settings.JpegQuality;
            _maxDimension.Value = settings.MaxImageDimension;
            _maxMegabytes.Value = settings.MaxAutoPackMegabytes;

            _chunkingCheck.Checked = settings.ChunkingEnabled;
            // 按 MB 显示：四舍五入到最近的整数 MB（最小 1），旧设置里的零头在保存时归一。
            _chunkChars.Value = Math.Max(1, (int)Math.Round(settings.ChunkPayloadChars / (double)AppSettings.CharsPerMegabyte));
            _chunkThreshold.Value = settings.ChunkThresholdMegabytes;
            _textOnlyCheck.Checked = settings.TextOnlyClipboardWrite;
            _restoreNativeCheck.Checked = settings.RestoreNativeAfterSend;

            _allowExecutableCheck.Checked = settings.AllowExecutablePaste;
            _autoRestoreCheck.Checked = settings.AutoRestoreOnReceive;
            _autoStartCheck.Checked = settings.AutoStart;
            int retentionIndex = Array.IndexOf(AppSettings.RetentionChoices, settings.ReceiveRetentionDays);
            _retentionCombo.SelectedIndex = retentionIndex >= 0 ? retentionIndex : 0;

            _dataDirLabel.Text = BridgePaths.ReceivedDirectory;
            if (_toolTip != null)
            {
                _toolTip.SetToolTip(_dataDirLabel, BridgePaths.ReceivedDirectory);
            }
        }

        private void UpdateDependentStates()
        {
            bool chunking = _chunkingCheck.Checked;
            _chunkThreshold.Enabled = chunking;
            _chunkChars.Enabled = chunking;
            _restoreNativeCheck.Enabled = _textOnlyCheck.Checked;

            // PNG 无损编码与 JPEG 质量无关；自动/JPEG 时可调。
            _jpegQuality.Enabled = _imageEncodingCombo.SelectedIndex != 1;

            // 高级卡片提示随分块开关切换（两种文案都是一行，不改变布局高度）。
            if (_chunkHint != null)
            {
                string hint = chunking ? ChunkOnHint : NoChunkHint;
                if (_chunkHint.Text != hint)
                {
                    _chunkHint.Text = hint;
                }
            }

            // 若提示文字在（高 DPI）情况下换行导致高度变化，则重算卡片高度，必要时由主体滚动条承接。
            if (!_loading && IsHandleCreated && Visible)
            {
                RunWithRedrawSuspended(() =>
                {
                    UpdateCalloutWidths();
                    UpdateCardHeights();
                    _body.PerformLayout();
                });
            }
        }

        /// <summary>切换模式：更新副标题，并只显示当前模式相关的卡片（接收端：接收端 + 通用；发送端：发送端 + 分块 + 通用）。</summary>
        private void UpdateModeCards()
        {
            if (_heroSubtitle == null || _modeSelector == null)
            {
                return;
            }

            bool sender = _modeSelector.SelectedIndex == 1;
            _heroSubtitle.Text = sender ? SenderModeDescription : ReceiverModeDescription;

            if (!_loading && IsHandleCreated && Visible)
            {
                // 卡片数量变化后重新测量：窗口高度随之收缩/展开，内容仍超出时由主体滚动条承接。
                // 整段操作合并到一次重绘里，避免中途各个“半成品”布局被画到屏幕上。
                // 注意：这里不能用 SuspendLayout——ApplyWindowSize 内部依赖 PerformLayout 的即时测量结果，
                // 只挂起重绘（WM_SETREDRAW）即可，布局仍按原顺序同步完成。
                RunWithRedrawSuspended(() =>
                {
                    ShowCard(_receiverCard, !sender);
                    ShowCard(_senderCard, sender);
                    ShowCard(_advancedCard, sender);
                    UpdateCalloutWidths();
                    UpdateCardHeights();
                    _body.PerformLayout();
                    ApplyWindowSize(false);
                    _bodyScroll.AutoScrollPosition = Point.Empty;
                });
            }
            else
            {
                ShowCard(_receiverCard, !sender);
                ShowCard(_senderCard, sender);
                ShowCard(_advancedCard, sender);
            }
        }

        private void ShowCard(UiCard card, bool visible)
        {
            if (card == null)
            {
                return;
            }

            // 注意：Control.Visible 的 getter 会受父链影响（窗体尚未显示时读到的恒为 false），
            // 不能拿它做“状态是否已一致”的短路判断，否则隐藏操作会被跳过。直接赋值即可。
            card.Visible = visible;
            // TableLayoutPanel 对不可见控件仍会计入 Margin，隐藏时清零，保证该行完全收起。
            card.Margin = visible ? new Padding(0, 0, 0, 8) : new Padding(0);
        }

        private AppSettings CollectSettings()
        {
            AppSettings settings = _original.Clone();

            settings.Mode = _modeSelector.SelectedIndex == 1 ? BridgeModes.Sender : BridgeModes.Receiver;
            settings.AutoPackFiles = _autoPackFilesCheck.Checked;
            settings.AutoPackImages = _autoPackImagesCheck.Checked;
            settings.ImageEncoding = _imageEncodingCombo.SelectedIndex == 1 ? "png" : (_imageEncodingCombo.SelectedIndex == 2 ? "jpeg" : "auto");
            settings.JpegQuality = _jpegQuality.Value;
            settings.MaxImageDimension = _maxDimension.Value;
            settings.MaxAutoPackMegabytes = _maxMegabytes.Value;
            settings.ChunkingEnabled = _chunkingCheck.Checked;
            settings.ChunkThresholdMegabytes = _chunkThreshold.Value;
            settings.ChunkPayloadChars = _chunkChars.Value * AppSettings.CharsPerMegabyte;
            settings.TextOnlyClipboardWrite = _textOnlyCheck.Checked;
            settings.RestoreNativeAfterSend = _restoreNativeCheck.Checked;
            settings.AllowExecutablePaste = _allowExecutableCheck.Checked;
            settings.AutoRestoreOnReceive = _autoRestoreCheck.Checked;
            settings.AutoStart = _autoStartCheck.Checked;
            int retentionIndex = _retentionCombo.SelectedIndex;
            settings.ReceiveRetentionDays = retentionIndex >= 0 && retentionIndex < AppSettings.RetentionChoices.Length
                ? AppSettings.RetentionChoices[retentionIndex]
                : AppSettings.DefaultRetentionDays;

            return SettingsStore.Normalize(settings);
        }

        // ------------------------------------------------------------------
        // 按钮与窗口行为
        // ------------------------------------------------------------------

        private void OnOkClick(object sender, EventArgs e)
        {
            if (_loading)
            {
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

            UpdateModeCards();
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

        private void OnFooterPaint(object sender, PaintEventArgs e)
        {
            using (var pen = new Pen(UiTheme.Hairline))
            {
                e.Graphics.DrawLine(pen, 0, 0, _footer.Width, 0);
            }
        }

        private void RequestCancel()
        {
            if (Modal)
            {
                DialogResult = DialogResult.Cancel;
            }
            else
            {
                Close();
            }
        }

        /// <summary>
        /// 最小化。ShowInTaskbar=false 的模态对话框最小化后没有任务栏入口，用户将无法找回它；
        /// 这里用 ITaskbarList 在最小化期间临时给它加一个任务栏按钮（不修改 ShowInTaskbar，也不重建窗口句柄，
        /// 因此不会打断 ShowDialog 的模态循环），从任务栏恢复后立即 DeleteTab（见 OnResize）。
        /// </summary>
        private void MinimizeWindow()
        {
            try
            {
                if (!IsHandleCreated)
                {
                    return;
                }

                if (_taskbarList == null)
                {
                    var list = (ITaskbarList)new TaskbarListComObject();
                    list.HrInit();
                    _taskbarList = list;
                }

                if (!_minimizedTaskbarTab)
                {
                    _taskbarList.AddTab(Handle);
                    _minimizedTaskbarTab = true;
                }

                WindowState = FormWindowState.Minimized;
            }
            catch (Exception ex)
            {
                Log.Warn("最小化设置窗口失败：" + ex.Message);
                try
                {
                    WindowState = FormWindowState.Minimized;
                }
                catch
                {
                    // 忽略。
                }
            }
        }

        // ------------------------------------------------------------------
        // 释放
        // ------------------------------------------------------------------

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                try
                {
                    if (_toolTip != null)
                    {
                        _toolTip.Dispose();
                        _toolTip = null;
                    }
                }
                catch
                {
                    // 忽略。
                }

                try
                {
                    Icon = null;
                }
                catch
                {
                    // 忽略。
                }

                DisposeBitmap(ref _titleIconBitmap);
                DisposeBitmap(ref _heroIconBitmap);

                try
                {
                    if (_windowIcon != null)
                    {
                        _windowIcon.Dispose();
                        _windowIcon = null;
                    }
                }
                catch
                {
                    // 忽略。
                }
            }

            base.Dispose(disposing);
        }

        private static void DisposeBitmap(ref Bitmap bitmap)
        {
            try
            {
                if (bitmap != null)
                {
                    bitmap.Dispose();
                }
            }
            catch
            {
                // 忽略。
            }

            bitmap = null;
        }
    }
}
