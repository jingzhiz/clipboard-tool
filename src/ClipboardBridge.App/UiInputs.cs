using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Globalization;
using System.Text;
using System.Windows.Forms;

namespace ClipboardBridge.App
{
    /// <summary>
    /// 现代下拉选择器：自绘圆角字段 + 下拉箭头；弹出层为圆角白色列表（ToolStripDropDown 托管自绘列表），
    /// 支持鼠标选择、Up/Down/Enter/Esc 键盘操作。Items/SelectedIndex 保留与旧 ComboBox 相近的用法。
    /// </summary>
    internal sealed class UiSelect : Control
    {
        private readonly List<string> _items = new List<string>();
        private int _selectedIndex = -1;
        private bool _hover;
        private UiSelectPopup _popup;

        public event EventHandler SelectedIndexChanged;

        public UiSelect()
        {
            SetStyle(
                ControlStyles.UserPaint |
                ControlStyles.AllPaintingInWmPaint |
                ControlStyles.OptimizedDoubleBuffer |
                ControlStyles.ResizeRedraw |
                ControlStyles.SupportsTransparentBackColor |
                ControlStyles.Selectable,
                true);
            TabStop = true;
            Cursor = Cursors.Hand;
            BackColor = Color.White;
            Font = UiTheme.Body;
            Size = new Size(180, 36);
            AccessibleRole = AccessibleRole.ComboBox;
        }

        public IList<string> Items
        {
            get { return _items; }
        }

        public void AddItems(params string[] items)
        {
            if (items == null)
            {
                return;
            }

            _items.AddRange(items);
            if (_selectedIndex < 0 && _items.Count > 0)
            {
                _selectedIndex = 0;
            }

            Invalidate();
        }

        public int SelectedIndex
        {
            get { return _selectedIndex; }
            set
            {
                if (value < -1 || value >= _items.Count)
                {
                    throw new ArgumentOutOfRangeException("value");
                }

                if (value == _selectedIndex)
                {
                    return;
                }

                _selectedIndex = value;
                Invalidate();
                EventHandler handler = SelectedIndexChanged;
                if (handler != null)
                {
                    handler(this, EventArgs.Empty);
                }
            }
        }

        public string SelectedItem
        {
            get { return _selectedIndex >= 0 && _selectedIndex < _items.Count ? _items[_selectedIndex] : null; }
        }

        public bool DroppedDown
        {
            get { return _popup != null && _popup.Visible; }
        }

        public void ShowDropDown()
        {
            OpenPopup();
        }

        public void CloseDropDown()
        {
            UiSelectPopup popup = _popup;
            _popup = null;
            if (popup != null)
            {
                try
                {
                    popup.Close();
                }
                catch
                {
                    // 忽略关闭异常。
                }
            }
        }

        private void OpenPopup()
        {
            if (!Enabled || _items.Count == 0 || IsDisposed)
            {
                return;
            }

            CloseDropDown();
            var popup = new UiSelectPopup(this, _items.ToArray(), _selectedIndex);
            var popupRef = popup;
            popup.ItemSelected += index =>
            {
                try
                {
                    SelectedIndex = index;
                }
                catch
                {
                    // 忽略越界（列表在弹出期间被修改的极端情况）。
                }
            };
            popup.Closed += (s, e) =>
            {
                if (ReferenceEquals(_popup, popupRef))
                {
                    _popup = null;
                }

                Invalidate();
                if (Enabled && !IsDisposed && Visible)
                {
                    try
                    {
                        Focus();
                    }
                    catch
                    {
                        // 忽略焦点恢复异常。
                    }
                }
            };
            _popup = popup;
            try
            {
                popup.Show(this, new Point(0, Height + UiTheme.Scale(this, 4)), ToolStripDropDownDirection.BelowRight);
            }
            catch
            {
                _popup = null;
                try
                {
                    popup.Dispose();
                }
                catch
                {
                    // 忽略。
                }
            }

            Invalidate();
        }

        protected override void OnMouseEnter(EventArgs e)
        {
            _hover = true;
            Invalidate();
            base.OnMouseEnter(e);
        }

        protected override void OnMouseLeave(EventArgs e)
        {
            _hover = false;
            Invalidate();
            base.OnMouseLeave(e);
        }

        protected override void OnMouseDown(MouseEventArgs e)
        {
            base.OnMouseDown(e);
            if (e.Button == MouseButtons.Left && Enabled)
            {
                Focus();
                OpenPopup();
            }
        }

        protected override void OnKeyDown(KeyEventArgs e)
        {
            base.OnKeyDown(e);
            if (!Enabled || _items.Count == 0)
            {
                return;
            }

            if (e.KeyCode == Keys.Down && !e.Alt)
            {
                if (_selectedIndex < _items.Count - 1)
                {
                    SelectedIndex = _selectedIndex + 1;
                }

                e.Handled = true;
            }
            else if (e.KeyCode == Keys.Up && !e.Alt)
            {
                if (_selectedIndex > 0)
                {
                    SelectedIndex = _selectedIndex - 1;
                }

                e.Handled = true;
            }
            else if (e.KeyCode == Keys.Space || e.KeyCode == Keys.Enter || e.KeyCode == Keys.F4)
            {
                OpenPopup();
                e.Handled = true;
                e.SuppressKeyPress = true;
            }
        }

        protected override void OnGotFocus(EventArgs e)
        {
            Invalidate();
            base.OnGotFocus(e);
        }

        protected override void OnLostFocus(EventArgs e)
        {
            Invalidate();
            base.OnLostFocus(e);
        }

        protected override void OnEnabledChanged(EventArgs e)
        {
            if (!Enabled)
            {
                CloseDropDown();
            }

            Invalidate();
            base.OnEnabledChanged(e);
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            Graphics g = e.Graphics;
            g.Clear(BackColor);
            UiTheme.Prepare(g);

            float scale = UiTheme.Scale(this, 1f);
            var rect = new RectangleF(0.5f, 0.5f, Width - 1f, Height - 1f);
            bool focused = Focused;
            Color fill = !Enabled ? UiTheme.DisabledBackground : _hover || focused ? UiTheme.FieldHover : Color.White;
            Color border = !Enabled ? UiTheme.DisabledBorder : focused ? UiTheme.Primary : _hover ? UiTheme.BorderStrong : UiTheme.Border;
            UiTheme.FillRound(g, rect, 9f * scale, fill);
            UiTheme.StrokeRound(g, rect, 9f * scale, border, focused ? 1.5f : 1f);

            float arrowArea = 30f * scale;
            string text = SelectedItem ?? string.Empty;
            UiTheme.DrawTextLeft(
                g,
                text,
                Font,
                new RectangleF(9f * scale, 0f, Width - arrowArea - 9f * scale, Height),
                Enabled ? UiTheme.TextPrimary : UiTheme.DisabledText);

            float chevron = 12f * scale;
            var chevronRect = new RectangleF(Width - 12f * scale - chevron, (Height - chevron) / 2f, chevron, chevron);
            UiGlyphPainter.Draw(g, UiGlyph.ChevronDown, chevronRect, Enabled ? UiTheme.TextSecondary : UiTheme.DisabledText, 1.5f * scale);
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                UiSelectPopup popup = _popup;
                _popup = null;
                if (popup != null)
                {
                    try
                    {
                        popup.Close();
                        popup.Dispose();
                    }
                    catch
                    {
                        // 忽略。
                    }
                }
            }

            base.Dispose(disposing);
        }
    }

    /// <summary>下拉弹出层：ToolStripDropDown 只承载一个自绘列表控件，提供圆角、阴影与键盘转发。</summary>
    internal sealed class UiSelectPopup : ToolStripDropDown
    {
        private readonly UiSelectList _list;

        public event Action<int> ItemSelected;

        public UiSelectPopup(UiSelect owner, string[] items, int selectedIndex)
        {
            AutoSize = false;
            AutoClose = true;
            DropShadowEnabled = true;
            Padding = Padding.Empty;
            Margin = Padding.Empty;
            BackColor = UiTheme.CardBackground;

            _list = new UiSelectList(items, selectedIndex, owner.Font, owner.Width, UiTheme.CardBackground);
            _list.CloseRequested = () =>
            {
                try
                {
                    Close();
                }
                catch
                {
                    // 忽略。
                }
            };
            _list.ItemActivated = index =>
            {
                Action<int> handler = ItemSelected;
                if (handler != null)
                {
                    handler(index);
                }

                try
                {
                    Close();
                }
                catch
                {
                    // 忽略。
                }
            };

            var host = new ToolStripControlHost(_list)
            {
                Margin = Padding.Empty,
                Padding = Padding.Empty,
                AutoSize = false,
                Size = _list.Size,
                BackColor = UiTheme.CardBackground
            };
            Items.Add(host);
            Size = _list.Size;

            Opened += (s, e) =>
            {
                try
                {
                    Region = new Region(UiTheme.RoundRect(new RectangleF(0.5f, 0.5f, Width - 1f, Height - 1f), 12f));
                }
                catch
                {
                    // 圆角失败不影响使用。
                }

                try
                {
                    BeginInvoke((Action)(() =>
                    {
                        if (Visible)
                        {
                            _list.Focus();
                        }
                    }));
                }
                catch
                {
                    // 忽略焦点异常。
                }
            };
        }

        public void FocusList()
        {
            try
            {
                _list.Focus();
            }
            catch
            {
                // 忽略。
            }
        }

        protected override bool ProcessCmdKey(ref Message m, Keys keyData)
        {
            Keys code = keyData & Keys.KeyCode;
            if (code == Keys.Up || code == Keys.Down || code == Keys.Enter || code == Keys.Escape)
            {
                if (_list.HandleKey(code))
                {
                    return true;
                }
            }

            return base.ProcessCmdKey(ref m, keyData);
        }

        protected override bool ProcessDialogKey(Keys keyData)
        {
            Keys code = keyData & Keys.KeyCode;
            if (code == Keys.Up || code == Keys.Down || code == Keys.Enter || code == Keys.Escape)
            {
                if (_list.HandleKey(code))
                {
                    return true;
                }
            }

            return base.ProcessDialogKey(keyData);
        }
    }

    /// <summary>下拉列表的自绘项区域：悬停/键盘高亮/当前选中项（蓝色对勾）。</summary>
    internal sealed class UiSelectList : Control
    {
        private const int VerticalPadding = 5;
        private readonly string[] _items;
        private readonly int _rowHeight;
        private readonly Color _baseColor;
        private readonly int _selectedIndex;
        private int _highlight;
        private int _hoverIndex = -1;

        public Action<int> ItemActivated;
        public Action CloseRequested;

        public UiSelectList(string[] items, int selectedIndex, Font font, int width, Color baseColor)
        {
            SetStyle(
                ControlStyles.UserPaint |
                ControlStyles.AllPaintingInWmPaint |
                ControlStyles.OptimizedDoubleBuffer |
                ControlStyles.ResizeRedraw |
                ControlStyles.Selectable,
                true);
            _items = items ?? new string[0];
            _selectedIndex = Math.Max(0, Math.Min(selectedIndex < 0 ? 0 : selectedIndex, Math.Max(0, _items.Length - 1)));
            _highlight = _selectedIndex;
            _baseColor = baseColor;
            Font = font ?? UiTheme.Body;
            BackColor = baseColor;
            TabStop = true;

            Size textMeasure = TextRenderer.MeasureText("国Ag", Font, new Size(int.MaxValue, int.MaxValue), TextFormatFlags.NoPadding | TextFormatFlags.SingleLine);
            _rowHeight = Math.Max(32, textMeasure.Height + 16);
            int widestItem = 0;
            foreach (string item in _items)
            {
                Size itemSize = TextRenderer.MeasureText(item ?? string.Empty, Font, new Size(int.MaxValue, int.MaxValue), TextFormatFlags.NoPadding | TextFormatFlags.SingleLine | TextFormatFlags.NoPrefix);
                if (itemSize.Width > widestItem)
                {
                    widestItem = itemSize.Width;
                }
            }

            // 弹出层至少与字段同宽；文字更长时自动加宽，避免把选项文字截断（右侧给对勾留 30px）。
            int popupWidth = Math.Max(Math.Max(60, width), widestItem + 56);
            Size = new Size(popupWidth, _rowHeight * _items.Length + VerticalPadding * 2);
        }

        public bool HandleKey(Keys keyCode)
        {
            if (_items.Length == 0)
            {
                if (keyCode == Keys.Escape)
                {
                    Action close = CloseRequested;
                    if (close != null)
                    {
                        close();
                    }

                    return true;
                }

                return false;
            }

            switch (keyCode)
            {
                case Keys.Up:
                    _highlight = Math.Max(0, _highlight - 1);
                    Invalidate();
                    return true;

                case Keys.Down:
                    _highlight = Math.Min(_items.Length - 1, _highlight + 1);
                    Invalidate();
                    return true;

                case Keys.Enter:
                    Activate(_highlight);
                    return true;

                case Keys.Escape:
                {
                    Action close = CloseRequested;
                    if (close != null)
                    {
                        close();
                    }

                    return true;
                }

                default:
                    return false;
            }
        }

        private void Activate(int index)
        {
            if (index < 0 || index >= _items.Length)
            {
                return;
            }

            Action<int> handler = ItemActivated;
            if (handler != null)
            {
                handler(index);
            }
        }

        protected override bool IsInputKey(Keys keyData)
        {
            Keys code = keyData & Keys.KeyCode;
            if (code == Keys.Up || code == Keys.Down || code == Keys.Enter || code == Keys.Escape)
            {
                return true;
            }

            return base.IsInputKey(keyData);
        }

        protected override void OnKeyDown(KeyEventArgs e)
        {
            base.OnKeyDown(e);
            if (HandleKey(e.KeyCode))
            {
                e.Handled = true;
                e.SuppressKeyPress = true;
            }
        }

        private int IndexAt(int y)
        {
            int index = (y - VerticalPadding) / _rowHeight;
            if (y < VerticalPadding || index < 0 || index >= _items.Length)
            {
                return -1;
            }

            return index;
        }

        protected override void OnMouseMove(MouseEventArgs e)
        {
            base.OnMouseMove(e);
            int index = IndexAt(e.Y);
            if (index != _hoverIndex)
            {
                _hoverIndex = index;
                Invalidate();
            }
        }

        protected override void OnMouseLeave(EventArgs e)
        {
            base.OnMouseLeave(e);
            if (_hoverIndex != -1)
            {
                _hoverIndex = -1;
                Invalidate();
            }
        }

        protected override void OnMouseDown(MouseEventArgs e)
        {
            base.OnMouseDown(e);
            if (e.Button == MouseButtons.Left)
            {
                int index = IndexAt(e.Y);
                if (index >= 0)
                {
                    Activate(index);
                }
            }
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            Graphics g = e.Graphics;
            g.Clear(_baseColor);
            UiTheme.Prepare(g);

            var rect = new RectangleF(0.5f, 0.5f, Width - 1f, Height - 1f);
            UiTheme.FillRound(g, rect, 11f, Color.White);
            UiTheme.StrokeRound(g, rect, 11f, Color.FromArgb(0xE2, 0xE8, 0xF0), 1f);

            float scale = UiTheme.Scale(this, 1f);
            for (int i = 0; i < _items.Length; i++)
            {
                float y = VerticalPadding + i * _rowHeight;
                var row = new RectangleF(4f, y + 1f, Width - 8f, _rowHeight - 2f);
                bool selected = i == _selectedIndex;
                bool highlighted = i == _highlight;

                if (highlighted)
                {
                    UiTheme.FillRound(g, row, 8f * scale, UiTheme.PrimarySoft);
                }
                else if (i == _hoverIndex)
                {
                    UiTheme.FillRound(g, row, 8f * scale, Color.FromArgb(0xF4, 0xF7, 0xFC));
                }

                string text = _items[i] ?? string.Empty;
                Color textColor = selected ? UiTheme.Primary : UiTheme.TextPrimary;
                UiTheme.DrawTextLeft(g, text, Font, new RectangleF(11f, row.Y, row.Width - 36f, row.Height), textColor);

                if (selected)
                {
                    float check = 15f * scale;
                    UiGlyphPainter.Draw(
                        g,
                        UiGlyph.Check,
                        new RectangleF(row.Right - 10f * scale - check, row.Y + (row.Height - check) / 2f, check, check),
                        UiTheme.Primary,
                        1.9f * scale);
                }
            }
        }
    }

    /// <summary>
    /// 现代数字输入框：自绘圆角容器 + 内部无边框 TextBox + 右侧上下箭头（▲▼）步进按钮。
    /// 支持键入、粘贴（自动剔除非数字字符）、Up/Down 键步进、失焦/回车时按 Min/Max 夹取；Value 为 int。
    /// </summary>
    internal sealed class UiNumberBox : Control
    {
        private readonly TextBox _text;
        private readonly Timer _repeatTimer = new Timer { Interval = 400 };
        private bool _updating;
        private bool _hover;
        private bool _hoverUp;
        private bool _hoverDown;
        private bool _pressedUp;
        private bool _pressedDown;
        private int _repeatDirection;
        private bool _focused;
        private int _value;
        private int _minimum;
        private int _maximum = 100;
        private int _increment = 1;

        public event EventHandler ValueChanged;

        public UiNumberBox()
        {
            SetStyle(
                ControlStyles.UserPaint |
                ControlStyles.AllPaintingInWmPaint |
                ControlStyles.OptimizedDoubleBuffer |
                ControlStyles.ResizeRedraw |
                ControlStyles.SupportsTransparentBackColor,
                true);
            BackColor = Color.White;
            Font = UiTheme.Body;
            Size = new Size(124, 36);
            TabStop = false;

            _text = new TextBox
            {
                BorderStyle = BorderStyle.None,
                BackColor = Color.White,
                ForeColor = UiTheme.TextPrimary,
                Font = UiTheme.Body,
                TextAlign = HorizontalAlignment.Right,
                TabStop = true,
                ShortcutsEnabled = true,
                Text = "0"
            };
            Controls.Add(_text);
            _text.GotFocus += (s, e) =>
            {
                _focused = true;
                Invalidate();
            };
            _text.LostFocus += (s, e) =>
            {
                _focused = false;
                CommitText();
                Invalidate();
            };
            _text.KeyDown += OnTextKeyDown;
            _text.TextChanged += OnTextChanged;
            _repeatTimer.Tick += OnRepeatTick;
            SetTextSilently(_value);
        }

        public int Minimum
        {
            get { return _minimum; }
            set
            {
                _minimum = value;
                if (_maximum < _minimum)
                {
                    _maximum = _minimum;
                }

                ApplyClamp();
            }
        }

        public int Maximum
        {
            get { return _maximum; }
            set
            {
                _maximum = value;
                if (_minimum > _maximum)
                {
                    _minimum = _maximum;
                }

                ApplyClamp();
            }
        }

        public int Increment
        {
            get { return _increment; }
            set { _increment = Math.Max(1, value); }
        }

        /// <summary>当前值（读取时会先提交输入框里的文本并按 Min/Max 夹取）。</summary>
        public int Value
        {
            get
            {
                CommitText();
                return _value;
            }
            set
            {
                int clamped = Clamp(value);
                bool changed = clamped != _value;
                _value = clamped;
                SetTextSilently(clamped);
                if (changed)
                {
                    RaiseValueChanged();
                }

                Invalidate();
            }
        }

        private void ApplyClamp()
        {
            int clamped = Clamp(_value);
            if (clamped != _value)
            {
                _value = clamped;
                SetTextSilently(clamped);
                RaiseValueChanged();
            }

            Invalidate();
        }

        private int Clamp(int value)
        {
            if (value < _minimum)
            {
                return _minimum;
            }

            if (value > _maximum)
            {
                return _maximum;
            }

            return value;
        }

        private void RaiseValueChanged()
        {
            EventHandler handler = ValueChanged;
            if (handler != null)
            {
                handler(this, EventArgs.Empty);
            }
        }

        private void SetTextSilently(int value)
        {
            _updating = true;
            try
            {
                string text = value.ToString(CultureInfo.InvariantCulture);
                if (_text.Text != text)
                {
                    _text.Text = text;
                }
            }
            finally
            {
                _updating = false;
            }
        }

        private void CommitText()
        {
            if (_updating)
            {
                return;
            }

            string raw = (_text.Text ?? string.Empty).Trim();
            int parsed;
            int newValue = raw.Length == 0 || !int.TryParse(raw, NumberStyles.None, CultureInfo.InvariantCulture, out parsed)
                ? _value
                : Clamp(parsed);
            bool changed = newValue != _value;
            _value = newValue;
            SetTextSilently(newValue);
            if (changed)
            {
                RaiseValueChanged();
            }
        }

        private void OnTextChanged(object sender, EventArgs e)
        {
            if (_updating)
            {
                return;
            }

            string text = _text.Text ?? string.Empty;
            var builder = new StringBuilder(text.Length);
            foreach (char c in text)
            {
                if (c >= '0' && c <= '9')
                {
                    builder.Append(c);
                }
            }

            string cleaned = builder.ToString();
            if (cleaned.Length > 9)
            {
                cleaned = cleaned.Substring(0, 9);
            }

            if (cleaned != text)
            {
                int caret = _text.SelectionStart;
                int removedBefore = 0;
                for (int i = 0; i < Math.Min(caret, text.Length); i++)
                {
                    if (text[i] < '0' || text[i] > '9')
                    {
                        removedBefore++;
                    }
                }

                _updating = true;
                try
                {
                    _text.Text = cleaned;
                    _text.SelectionStart = Math.Max(0, Math.Min(cleaned.Length, caret - removedBefore));
                }
                finally
                {
                    _updating = false;
                }
            }
        }

        private void OnTextKeyDown(object sender, KeyEventArgs e)
        {
            if (e.KeyCode == Keys.Up)
            {
                Step(_increment);
                e.Handled = true;
                e.SuppressKeyPress = true;
                _text.SelectAll();
            }
            else if (e.KeyCode == Keys.Down)
            {
                Step(-_increment);
                e.Handled = true;
                e.SuppressKeyPress = true;
                _text.SelectAll();
            }
            else if (e.KeyCode == Keys.Enter)
            {
                CommitText();
                _text.SelectAll();
            }
        }

        private void Step(int delta)
        {
            int current = Value;
            int next = Clamp(current + delta);
            if (next != _value)
            {
                _value = next;
                SetTextSilently(next);
                RaiseValueChanged();
                Invalidate();
            }
        }

        private int ButtonArea
        {
            get { return UiTheme.Scale(this, 52); }
        }

        private Rectangle UpRect
        {
            get
            {
                int area = ButtonArea;
                return new Rectangle(Width - area, 0, area, Height / 2);
            }
        }

        private Rectangle DownRect
        {
            get
            {
                int area = ButtonArea;
                return new Rectangle(Width - area, Height / 2, area, Height - Height / 2);
            }
        }

        protected override void OnLayout(LayoutEventArgs levent)
        {
            base.OnLayout(levent);
            PositionInner();
        }

        private void PositionInner()
        {
            // 构造期间设置 Font/BackColor 会触发一次布局，此时内部 TextBox 尚未创建。
            if (_text == null)
            {
                return;
            }

            int padLeft = UiTheme.Scale(this, 12);
            int padRight = ButtonArea + UiTheme.Scale(this, 6);
            int height = _text.PreferredHeight;
            int width = Math.Max(10, ClientSize.Width - padLeft - padRight);
            _text.SetBounds(padLeft, Math.Max(0, (ClientSize.Height - height) / 2), width, height);
        }

        protected override void OnMouseEnter(EventArgs e)
        {
            _hover = true;
            Invalidate();
            base.OnMouseEnter(e);
        }

        protected override void OnMouseLeave(EventArgs e)
        {
            _hover = false;
            _hoverUp = false;
            _hoverDown = false;
            Invalidate();
            base.OnMouseLeave(e);
        }

        protected override void OnMouseMove(MouseEventArgs e)
        {
            base.OnMouseMove(e);
            bool overUp = Enabled && UpRect.Contains(e.Location);
            bool overDown = Enabled && DownRect.Contains(e.Location);
            if (overUp != _hoverUp || overDown != _hoverDown)
            {
                _hoverUp = overUp;
                _hoverDown = overDown;
                Cursor = overUp || overDown ? Cursors.Hand : Cursors.Default;
                Invalidate();
            }
        }

        protected override void OnMouseDown(MouseEventArgs e)
        {
            base.OnMouseDown(e);
            if (e.Button != MouseButtons.Left || !Enabled)
            {
                return;
            }

            if (UpRect.Contains(e.Location) || DownRect.Contains(e.Location))
            {
                bool up = UpRect.Contains(e.Location);
                _pressedUp = up;
                _pressedDown = !up;
                _repeatDirection = up ? _increment : -_increment;
                if (_text.CanFocus)
                {
                    _text.Focus();
                    _text.SelectAll();
                }

                Step(_repeatDirection);
                _repeatTimer.Interval = 400;
                _repeatTimer.Stop();
                _repeatTimer.Start();
                Invalidate();
            }
            else if (_text.CanFocus)
            {
                _text.Focus();
            }
        }

        protected override void OnMouseUp(MouseEventArgs e)
        {
            base.OnMouseUp(e);
            StopRepeat();
        }

        protected override void OnMouseCaptureChanged(EventArgs e)
        {
            base.OnMouseCaptureChanged(e);
            if (!Capture)
            {
                StopRepeat();
            }
        }

        private void OnRepeatTick(object sender, EventArgs e)
        {
            if (!Enabled || (_pressedUp == false && _pressedDown == false))
            {
                StopRepeat();
                return;
            }

            _repeatTimer.Interval = 60;
            Step(_repeatDirection);
        }

        private void StopRepeat()
        {
            _repeatTimer.Stop();
            if (_pressedUp || _pressedDown)
            {
                _pressedUp = false;
                _pressedDown = false;
                Invalidate();
            }
        }

        protected override void OnEnabledChanged(EventArgs e)
        {
            bool enabled = Enabled;
            _text.BackColor = enabled ? Color.White : UiTheme.DisabledBackground;
            _text.ForeColor = enabled ? UiTheme.TextPrimary : UiTheme.DisabledText;
            _hover = false;
            _hoverUp = false;
            _hoverDown = false;
            StopRepeat();
            Invalidate();
            base.OnEnabledChanged(e);
        }

        protected override void OnGotFocus(EventArgs e)
        {
            Invalidate();
            base.OnGotFocus(e);
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            Graphics g = e.Graphics;
            g.Clear(BackColor);
            UiTheme.Prepare(g);

            float scale = UiTheme.Scale(this, 1f);
            var rect = new RectangleF(0.5f, 0.5f, Width - 1f, Height - 1f);
            bool enabled = Enabled;
            bool focused = _focused;
            Color fill = !enabled ? UiTheme.DisabledBackground : _hover || focused ? UiTheme.FieldHover : Color.White;
            Color border = !enabled ? UiTheme.DisabledBorder : focused ? UiTheme.Primary : _hover ? UiTheme.BorderStrong : UiTheme.Border;
            UiTheme.FillRound(g, rect, 9f * scale, fill);
            UiTheme.StrokeRound(g, rect, 9f * scale, border, focused ? 1.5f : 1f);

            int area = ButtonArea;
            using (var divider = new Pen(UiTheme.Hairline))
            {
                g.DrawLine(divider, Width - area, 8f * scale, Width - area, Height - 8f * scale);
            }

            DrawStepButton(g, UpRect, UiGlyph.ChevronDown, false, _hoverUp, _pressedUp, enabled, scale);
            DrawStepButton(g, DownRect, UiGlyph.ChevronDown, true, _hoverDown, _pressedDown, enabled, scale);
        }

        private static void DrawStepButton(Graphics g, Rectangle area, UiGlyph glyph, bool down, bool hover, bool pressed, bool enabled, float scale)
        {
            if ((hover || pressed) && enabled)
            {
                UiTheme.FillRound(
                    g,
                    new RectangleF(area.X + 4f * scale, area.Y + 2f * scale, area.Width - 8f * scale, area.Height - 4f * scale),
                    6f * scale,
                    pressed ? UiTheme.PressedLight : UiTheme.HoverLight);
            }

            float size = 13f * scale;
            var glyphRect = new RectangleF(area.X + (area.Width - size) / 2f, area.Y + (area.Height - size) / 2f, size, size);
            Color color = !enabled ? UiTheme.DisabledText : hover || pressed ? UiTheme.Primary : UiTheme.TextSecondary;
            GraphicsState state = g.Save();
            try
            {
                if (!down)
                {
                    // 上半区是“增加”按钮：把向下箭头旋转 180° 成为向上箭头。
                    g.TranslateTransform(glyphRect.X + glyphRect.Width / 2f, glyphRect.Y + glyphRect.Height / 2f);
                    g.RotateTransform(180f);
                    g.TranslateTransform(-(glyphRect.X + glyphRect.Width / 2f), -(glyphRect.Y + glyphRect.Height / 2f));
                }

                UiGlyphPainter.Draw(g, UiGlyph.ChevronDown, glyphRect, color, 1.7f * scale);
            }
            finally
            {
                g.Restore(state);
            }
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                _repeatTimer.Stop();
                _repeatTimer.Tick -= OnRepeatTick;
                _repeatTimer.Dispose();
            }

            base.Dispose(disposing);
        }
    }
}


