using System;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Runtime.InteropServices;
using System.Windows.Forms;

namespace ClipboardBridge.App
{
    internal enum UiButtonStyle
    {
        Primary,
        Secondary,
        Ghost
    }

    /// <summary>圆角按钮（主色 / 次要 / 文字），自绘 hover、pressed、disabled 与键盘焦点环。</summary>
    internal sealed class UiButton : Button
    {
        private bool _hover;
        private bool _pressed;

        public UiButtonStyle Style { get; set; } = UiButtonStyle.Secondary;

        public int CornerRadius { get; set; } = 10;

        public UiButton()
        {
            SetStyle(
                ControlStyles.UserPaint |
                ControlStyles.AllPaintingInWmPaint |
                ControlStyles.OptimizedDoubleBuffer |
                ControlStyles.ResizeRedraw |
                ControlStyles.SupportsTransparentBackColor,
                true);
            FlatStyle = FlatStyle.Flat;
            FlatAppearance.BorderSize = 0;
            FlatAppearance.MouseOverBackColor = Color.Transparent;
            FlatAppearance.MouseDownBackColor = Color.Transparent;
            BackColor = Color.Transparent;
            UseVisualStyleBackColor = false;
            Cursor = Cursors.Hand;
            Font = UiTheme.ButtonFont;
            ForeColor = UiTheme.TextPrimary;
            TabStop = true;
            SetStyle(ControlStyles.Selectable, true);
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
            _pressed = false;
            Invalidate();
            base.OnMouseLeave(e);
        }

        protected override void OnMouseDown(MouseEventArgs mevent)
        {
            if (mevent.Button == MouseButtons.Left)
            {
                _pressed = true;
                Invalidate();
            }

            base.OnMouseDown(mevent);
        }

        protected override void OnMouseUp(MouseEventArgs mevent)
        {
            _pressed = false;
            Invalidate();
            base.OnMouseUp(mevent);
        }

        protected override void OnEnabledChanged(EventArgs e)
        {
            if (!Enabled)
            {
                _hover = false;
                _pressed = false;
            }

            Invalidate();
            base.OnEnabledChanged(e);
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

        protected override void OnPaint(PaintEventArgs pevent)
        {
            Graphics g = pevent.Graphics;
            g.Clear(Parent != null ? Parent.BackColor : UiTheme.PageBackground);
            UiTheme.Prepare(g);

            float scale = UiTheme.Scale(this, 1f);
            RectangleF rect = new RectangleF(0.5f, 0.5f, Width - 1f, Height - 1f);
            float radius = CornerRadius * scale;

            Color background;
            Color foreground;
            Color border;
            switch (Style)
            {
                case UiButtonStyle.Primary:
                    background = !Enabled
                        ? Color.FromArgb(0xBF, 0xD3, 0xF7)
                        : _pressed ? UiTheme.PrimaryPressed : _hover ? UiTheme.PrimaryHover : UiTheme.Primary;
                    foreground = Color.White;
                    border = Color.Transparent;
                    Font = UiTheme.ButtonStrongFont;
                    break;

                case UiButtonStyle.Ghost:
                    background = !Enabled ? Color.Transparent : _pressed ? UiTheme.PressedLight : _hover ? UiTheme.HoverLight : Color.Transparent;
                    foreground = !Enabled ? UiTheme.DisabledText : _hover || _pressed ? UiTheme.TextPrimary : UiTheme.TextSecondary;
                    border = Color.Transparent;
                    break;

                default:
                    background = !Enabled ? UiTheme.DisabledBackground : _pressed ? UiTheme.HoverLight : _hover ? UiTheme.FieldHover : Color.White;
                    foreground = Enabled ? UiTheme.TextPrimary : UiTheme.DisabledText;
                    border = !Enabled ? UiTheme.DisabledBorder : _hover || _pressed ? UiTheme.BorderStrong : UiTheme.Border;
                    break;
            }

            UiTheme.FillRound(g, rect, radius, background);
            if (border.A > 0)
            {
                UiTheme.StrokeRound(g, rect, radius, border, 1f);
            }

            UiTheme.DrawTextCentered(g, Text, Font, rect, foreground);

            if (Focused && ShowFocusCues)
            {
                Color ring = Style == UiButtonStyle.Primary ? Color.FromArgb(170, 255, 255, 255) : Color.FromArgb(140, UiTheme.Primary);
                UiTheme.StrokeRound(g, new RectangleF(2.5f, 2.5f, Width - 5f, Height - 5f), Math.Max(2f, radius - 2.5f), ring, 1.5f);
            }
        }
    }

    /// <summary>药丸形开关：带 140ms 缓动动画、Space 切换、键盘焦点环。</summary>
    internal sealed class UiToggleSwitch : Control
    {
        private const int AnimationMs = 140;
        private readonly Timer _animationTimer = new Timer { Interval = 15 };
        private readonly Stopwatch _animationWatch = new Stopwatch();
        private bool _checked;
        private float _progress;
        private float _animationFrom;
        private float _animationTo;

        public event EventHandler CheckedChanged;

        public UiToggleSwitch()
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
            Size = new Size(44, 24);
            BackColor = Color.White;
            AccessibleRole = AccessibleRole.CheckButton;
            _animationTimer.Tick += OnAnimationTick;
        }

        public bool Checked
        {
            get { return _checked; }
            set
            {
                if (_checked == value)
                {
                    return;
                }

                _checked = value;
                StartAnimation();
                Invalidate();
                EventHandler handler = CheckedChanged;
                if (handler != null)
                {
                    handler(this, EventArgs.Empty);
                }
            }
        }

        private void StartAnimation()
        {
            _animationFrom = _progress;
            _animationTo = _checked ? 1f : 0f;
            if (!IsHandleCreated || Math.Abs(_animationFrom - _animationTo) < 0.001f)
            {
                _progress = _animationTo;
                _animationTimer.Stop();
                return;
            }

            _animationWatch.Restart();
            _animationTimer.Start();
        }

        private void OnAnimationTick(object sender, EventArgs e)
        {
            float t = Math.Min(1f, (float)_animationWatch.Elapsed.TotalMilliseconds / AnimationMs);
            float eased = t * t * (3f - 2f * t);
            _progress = _animationFrom + (_animationTo - _animationFrom) * eased;
            if (t >= 1f)
            {
                _animationTimer.Stop();
                _progress = _animationTo;
            }

            Invalidate();
        }

        protected override void OnMouseDown(MouseEventArgs e)
        {
            base.OnMouseDown(e);
            if (e.Button == MouseButtons.Left && Enabled)
            {
                Focus();
            }
        }

        protected override void OnClick(EventArgs e)
        {
            base.OnClick(e);
            if (Enabled)
            {
                Checked = !Checked;
            }
        }

        protected override void OnKeyDown(KeyEventArgs e)
        {
            base.OnKeyDown(e);
            if (e.KeyCode == Keys.Space && Enabled)
            {
                Checked = !Checked;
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
            Invalidate();
            base.OnEnabledChanged(e);
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            Graphics g = e.Graphics;
            g.Clear(BackColor);
            UiTheme.Prepare(g);

            float scale = UiTheme.Scale(this, 1f);
            float progress = Math.Max(0f, Math.Min(1f, _progress));
            if (!IsHandleCreated)
            {
                progress = _checked ? 1f : 0f;
            }

            Color onColor = Enabled ? UiTheme.Primary : Color.FromArgb(0xAE, 0xC6, 0xF3);
            Color offColor = Enabled ? UiTheme.TrackOff : Color.FromArgb(0xE0, 0xE6, 0xEE);
            Color track = Mix(offColor, onColor, progress);

            float inset = 2f * scale;
            float trackWidth = Width - inset * 2f;
            float trackHeight = Height - inset * 2f;
            var trackRect = new RectangleF(inset, inset, trackWidth, trackHeight);
            UiTheme.FillRound(g, trackRect, trackHeight / 2f, track);

            float knobSize = trackHeight - 4f * scale;
            float travel = trackWidth - 4f * scale - knobSize;
            float knobX = inset + 2f * scale + travel * progress;
            float knobY = (Height - knobSize) / 2f;

            UiTheme.FillRound(g, new RectangleF(knobX, knobY + scale, knobSize, knobSize), knobSize / 2f, Color.FromArgb(28, 15, 23, 42));
            UiTheme.FillRound(g, new RectangleF(knobX, knobY, knobSize, knobSize), knobSize / 2f, Color.White);

            if (Focused && ShowFocusCues)
            {
                UiTheme.StrokeRound(g, new RectangleF(0.75f, 0.75f, Width - 1.5f, Height - 1.5f), (Height - 1.5f) / 2f, Color.FromArgb(150, UiTheme.Primary), 1.5f * scale);
            }
        }

        private static Color Mix(Color a, Color b, float t)
        {
            return Color.FromArgb(
                (int)Math.Round(a.A + (b.A - a.A) * t),
                (int)Math.Round(a.R + (b.R - a.R) * t),
                (int)Math.Round(a.G + (b.G - a.G) * t),
                (int)Math.Round(a.B + (b.B - a.B) * t));
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                _animationTimer.Stop();
                _animationTimer.Tick -= OnAnimationTick;
                _animationTimer.Dispose();
            }

            base.Dispose(disposing);
        }
    }

    /// <summary>胶囊形分段选择器（用于接收端 / 发送端模式切换）。</summary>
    internal sealed class UiSegmented : Control
    {
        private string[] _items = new string[0];
        private Bitmap[] _icons = new Bitmap[0];
        private int _selectedIndex;
        private int _hoverIndex = -1;

        public event EventHandler SelectedIndexChanged;

        public UiSegmented()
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
            BackColor = UiTheme.PageBackground;
            Font = UiTheme.BodyStrong;
            Size = new Size(280, 40);
            AccessibleRole = AccessibleRole.RadioButton;
        }

        /// <summary>设置选项与可选的小图标；图标所有权移交本控件（Dispose 时释放）。</summary>
        public void SetItems(string[] items, Bitmap[] icons)
        {
            DisposeIcons();
            _items = items ?? new string[0];
            _icons = icons ?? new Bitmap[0];
            _selectedIndex = _items.Length > 0 ? Math.Max(0, Math.Min(_selectedIndex, _items.Length - 1)) : -1;
            _hoverIndex = -1;
            Invalidate();
        }

        public int SelectedIndex
        {
            get { return _selectedIndex; }
            set
            {
                int clamped = _items.Length == 0 ? -1 : Math.Max(0, Math.Min(value, _items.Length - 1));
                if (clamped == _selectedIndex)
                {
                    return;
                }

                _selectedIndex = clamped;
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
            get { return _selectedIndex >= 0 && _selectedIndex < _items.Length ? _items[_selectedIndex] : null; }
        }

        protected override void OnMouseMove(MouseEventArgs e)
        {
            base.OnMouseMove(e);
            int index = IndexAt(e.X);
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
            if (e.Button == MouseButtons.Left && Enabled)
            {
                Focus();
                int index = IndexAt(e.X);
                if (index >= 0)
                {
                    SelectedIndex = index;
                }
            }
        }

        protected override void OnKeyDown(KeyEventArgs e)
        {
            base.OnKeyDown(e);
            if (!Enabled || _items.Length == 0)
            {
                return;
            }

            if (e.KeyCode == Keys.Left)
            {
                SelectedIndex = Math.Max(0, _selectedIndex - 1);
                e.Handled = true;
            }
            else if (e.KeyCode == Keys.Right)
            {
                SelectedIndex = Math.Min(_items.Length - 1, _selectedIndex + 1);
                e.Handled = true;
            }
            else if (e.KeyCode == Keys.Home)
            {
                SelectedIndex = 0;
                e.Handled = true;
            }
            else if (e.KeyCode == Keys.End)
            {
                SelectedIndex = _items.Length - 1;
                e.Handled = true;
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

        private int IndexAt(int x)
        {
            if (_items.Length == 0)
            {
                return -1;
            }

            float inset = UiTheme.Scale(this, 3f);
            float segmentWidth = (Width - inset * 2f) / _items.Length;
            if (x < inset || x > Width - inset)
            {
                return -1;
            }

            int index = (int)((x - inset) / segmentWidth);
            return Math.Max(0, Math.Min(_items.Length - 1, index));
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            Graphics g = e.Graphics;
            g.Clear(BackColor);
            UiTheme.Prepare(g);

            float scale = UiTheme.Scale(this, 1f);
            float radius = Height / 2f;
            var trackRect = new RectangleF(0.5f, 0.5f, Width - 1f, Height - 1f);
            UiTheme.FillRound(g, trackRect, radius, UiTheme.SegmentTrack);
            UiTheme.StrokeRound(g, trackRect, radius, UiTheme.SegmentTrackBorder, 1f);

            if (_items.Length == 0)
            {
                return;
            }

            float inset = 3f * scale;
            float segmentWidth = (Width - inset * 2f) / _items.Length;
            float segmentHeight = Height - inset * 2f;
            float iconSize = 16f * scale;
            float gap = 6f * scale;

            for (int i = 0; i < _items.Length; i++)
            {
                var segment = new RectangleF(inset + i * segmentWidth, inset, segmentWidth, segmentHeight);
                bool selected = i == _selectedIndex;

                if (selected)
                {
                    UiTheme.FillRound(g, new RectangleF(segment.X, segment.Y + 1.5f * scale, segment.Width, segment.Height), segment.Height / 2f, Color.FromArgb(16, 15, 23, 42));
                    UiTheme.FillRound(g, segment, segment.Height / 2f, Color.White);
                    UiTheme.StrokeRound(g, segment, segment.Height / 2f, Color.FromArgb(0xE2, 0xE8, 0xF0), 1f);
                }
                else if (i == _hoverIndex && Enabled)
                {
                    UiTheme.FillRound(g, segment, segment.Height / 2f, Color.FromArgb(130, 255, 255, 255));
                }

                string text = _items[i] ?? string.Empty;
                Bitmap icon = _icons != null && i < _icons.Length ? _icons[i] : null;
                Size textSize = TextRenderer.MeasureText(text, Font, new Size(int.MaxValue, int.MaxValue), TextFormatFlags.NoPadding | TextFormatFlags.SingleLine | TextFormatFlags.NoPrefix);
                float iconWidth = icon != null ? iconSize : 0f;
                float contentWidth = iconWidth + (icon != null ? gap : 0f) + textSize.Width;
                float startX = segment.X + (segment.Width - contentWidth) / 2f;

                if (icon != null)
                {
                    g.InterpolationMode = InterpolationMode.HighQualityBicubic;
                    g.DrawImage(icon, new RectangleF(startX, segment.Y + (segment.Height - iconSize) / 2f, iconSize, iconSize));
                }

                Color textColor = !Enabled ? UiTheme.DisabledText : selected ? UiTheme.TextPrimary : UiTheme.TextSecondary;
                var textRect = new RectangleF(startX + iconWidth + (icon != null ? gap : 0f) - 3f * scale, segment.Y, textSize.Width + 8f * scale, segment.Height);
                UiTheme.DrawTextLeft(g, text, Font, textRect, textColor);
            }

            if (Focused && ShowFocusCues)
            {
                UiTheme.StrokeRound(g, new RectangleF(2f, 2f, Width - 4f, Height - 4f), radius - 2f, Color.FromArgb(130, UiTheme.Primary), 1.5f * scale);
            }
        }

        private void DisposeIcons()
        {
            if (_icons == null)
            {
                return;
            }

            foreach (Bitmap icon in _icons)
            {
                if (icon != null)
                {
                    try
                    {
                        icon.Dispose();
                    }
                    catch
                    {
                        // 忽略释放异常。
                    }
                }
            }

            _icons = new Bitmap[0];
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                DisposeIcons();
            }

            base.Dispose(disposing);
        }
    }

    /// <summary>带柔和阴影的白色圆角卡片。控件边界包含阴影留白，内容放置由 Padding 自动避开。</summary>
    internal sealed class UiCard : Panel
    {
        private const int ShadowH = 6;
        private const int ShadowTop = 3;
        private const int ShadowBottom = 10;
        private Padding _contentPadding = new Padding(18, 12, 18, 14);

        public int CornerRadius { get; set; } = 14;

        public Color CardColor { get; set; } = UiTheme.CardBackground;

        public Color CardBorderColor { get; set; } = UiTheme.CardBorder;

        public bool ShadowEnabled { get; set; } = true;

        public Padding ContentPadding
        {
            get { return _contentPadding; }
            set
            {
                _contentPadding = value;
                UpdatePadding();
            }
        }

        public UiCard()
        {
            SetStyle(
                ControlStyles.UserPaint |
                ControlStyles.AllPaintingInWmPaint |
                ControlStyles.OptimizedDoubleBuffer |
                ControlStyles.ResizeRedraw,
                true);
            BackColor = UiTheme.PageBackground;
            Margin = new Padding(0);
            UpdatePadding();
        }

        private void UpdatePadding()
        {
            Padding = new Padding(
                UiTheme.Scale(this, ShadowH) + _contentPadding.Left,
                UiTheme.Scale(this, ShadowTop) + _contentPadding.Top,
                UiTheme.Scale(this, ShadowH) + _contentPadding.Right,
                UiTheme.Scale(this, ShadowBottom) + _contentPadding.Bottom);
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            Graphics g = e.Graphics;
            g.Clear(BackColor);
            UiTheme.Prepare(g);

            float scale = UiTheme.Scale(this, 1f);
            float left = ShadowH * scale;
            float top = ShadowTop * scale;
            var card = new RectangleF(left, top, Width - left * 2f, Height - top - ShadowBottom * scale);
            if (card.Width <= 2f || card.Height <= 2f)
            {
                return;
            }

            float radius = CornerRadius * scale;
            if (ShadowEnabled)
            {
                UiTheme.FillRound(g, new RectangleF(card.X - 2f * scale, card.Y + 1f * scale, card.Width + 4f * scale, card.Height + 5f * scale), radius + 2f * scale, Color.FromArgb(7, 15, 23, 42));
                UiTheme.FillRound(g, new RectangleF(card.X - 1f * scale, card.Y + 1.5f * scale, card.Width + 2f * scale, card.Height + 4f * scale), radius + 1f * scale, Color.FromArgb(9, 15, 23, 42));
                UiTheme.FillRound(g, new RectangleF(card.X, card.Y + 1.5f * scale, card.Width, card.Height + 2.5f * scale), radius, Color.FromArgb(12, 15, 23, 42));
            }

            UiTheme.FillRound(g, card, radius, CardColor);
            UiTheme.StrokeRound(g, card, radius, CardBorderColor, 1f);
        }
    }

    /// <summary>卡片标题行：彩色柔和小徽标（矢量图标）+ 标题 + 灰色副标题。</summary>
    internal sealed class UiCardHeader : Control
    {
        public UiCardHeader(string title, string subtitle, Color badgeBackColor, Color glyphColor, UiGlyph glyph)
        {
            SetStyle(
                ControlStyles.UserPaint |
                ControlStyles.AllPaintingInWmPaint |
                ControlStyles.OptimizedDoubleBuffer |
                ControlStyles.ResizeRedraw |
                ControlStyles.SupportsTransparentBackColor,
                true);
            Title = title ?? string.Empty;
            Subtitle = subtitle ?? string.Empty;
            BadgeBackColor = badgeBackColor;
            GlyphColor = glyphColor;
            Glyph = glyph;
            BaseColor = UiTheme.CardBackground;
            Height = UiTheme.Scale(this, 26);
            TabStop = false;
        }

        public string Title { get; set; }

        public string Subtitle { get; set; }

        public Color BadgeBackColor { get; set; }

        public Color GlyphColor { get; set; }

        public Color BaseColor { get; set; }

        public UiGlyph Glyph { get; set; }

        protected override void OnPaint(PaintEventArgs e)
        {
            Graphics g = e.Graphics;
            g.Clear(BaseColor);
            UiTheme.Prepare(g);

            float scale = UiTheme.Scale(this, 1f);
            float badge = 24f * scale;
            var badgeRect = new RectangleF(0f, (Height - badge) / 2f, badge, badge);
            UiTheme.FillRound(g, badgeRect, 8f * scale, BadgeBackColor);
            UiGlyphPainter.Draw(g, Glyph, RectangleF.Inflate(badgeRect, -5.5f * scale, -5.5f * scale), GlyphColor, 1.6f * scale);

            float x = badgeRect.Right + 9f * scale;
            Size titleSize = TextRenderer.MeasureText(Title, UiTheme.CardTitle, new Size(int.MaxValue, int.MaxValue), TextFormatFlags.NoPadding | TextFormatFlags.SingleLine | TextFormatFlags.NoPrefix);
            UiTheme.DrawTextLeft(g, Title, UiTheme.CardTitle, new RectangleF(x - 3f * scale, 0f, titleSize.Width + 8f * scale, Height), UiTheme.TextPrimary);

            float subtitleX = x + titleSize.Width + 7f * scale;
            float remaining = Width - subtitleX - 2f * scale;
            if (!string.IsNullOrEmpty(Subtitle) && remaining > 20f * scale)
            {
                UiTheme.DrawTextLeft(g, Subtitle, UiTheme.CardSubtitle, new RectangleF(subtitleX, 0f, remaining, Height), UiTheme.TextSecondary);
            }
        }
    }

    /// <summary>小型胶囊标签（版本号、安全提示等）。</summary>
    internal sealed class UiBadge : Control
    {
        private Color _badgeBackColor = UiTheme.PrimarySoft;
        private Color _badgeForeColor = UiTheme.Primary;

        public UiBadge()
        {
            SetStyle(
                ControlStyles.UserPaint |
                ControlStyles.AllPaintingInWmPaint |
                ControlStyles.OptimizedDoubleBuffer |
                ControlStyles.ResizeRedraw |
                ControlStyles.SupportsTransparentBackColor,
                true);
            Font = UiTheme.BadgeFont;
            BackColor = Color.White;
            TabStop = false;
            Height = UiTheme.Scale(this, 20);
        }

        public Color BadgeBackColor
        {
            get { return _badgeBackColor; }
            set
            {
                _badgeBackColor = value;
                Invalidate();
            }
        }

        public Color BadgeForeColor
        {
            get { return _badgeForeColor; }
            set
            {
                _badgeForeColor = value;
                Invalidate();
            }
        }

        public void SetText(string text)
        {
            Text = text ?? string.Empty;
            Size preferred = GetPreferredSize(Size.Empty);
            Size = new Size(preferred.Width, Height > 0 ? Height : preferred.Height);
            Invalidate();
        }

        public override Size GetPreferredSize(Size proposedSize)
        {
            Size textSize = TextRenderer.MeasureText(Text ?? string.Empty, Font, new Size(int.MaxValue, int.MaxValue), TextFormatFlags.NoPadding | TextFormatFlags.SingleLine);
            int scale = UiTheme.Scale(this, 1);
            return new Size(textSize.Width + 14 * scale + 2, 20 * scale);
        }

        protected override void OnTextChanged(EventArgs e)
        {
            base.OnTextChanged(e);
            Invalidate();
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            Graphics g = e.Graphics;
            g.Clear(BackColor);
            UiTheme.Prepare(g);
            var rect = new RectangleF(0.5f, 0.5f, Width - 1f, Height - 1f);
            UiTheme.FillRound(g, rect, rect.Height / 2f, _badgeBackColor);
            UiTheme.DrawTextCentered(g, Text, Font, rect, _badgeForeColor);
        }
    }

    /// <summary>浅色圆角提示条：左侧矢量图标 + 自动换行的说明文字。AutoSize 时高度随内容变化。</summary>
    internal sealed class UiCallout : Control
    {
        public UiCallout()
        {
            SetStyle(
                ControlStyles.UserPaint |
                ControlStyles.AllPaintingInWmPaint |
                ControlStyles.OptimizedDoubleBuffer |
                ControlStyles.ResizeRedraw |
                ControlStyles.SupportsTransparentBackColor,
                true);
            Font = UiTheme.Caption;
            ForeColor = UiTheme.TextSecondary;
            FillColor = UiTheme.InfoSoft;
            OutlineColor = UiTheme.InfoBorder;
            IconColor = UiTheme.Primary;
            Glyph = UiGlyph.Info;
            BaseColor = UiTheme.CardBackground;
            // 说明：自定义 Control 没有 AutoSizeMode 属性；AutoSize 由 GetPreferredSize + MaximumSize 驱动。
            AutoSize = true;
            TabStop = false;
        }

        public Color FillColor { get; set; }

        public Color OutlineColor { get; set; }

        public Color IconColor { get; set; }

        public Color BaseColor { get; set; }

        public UiGlyph Glyph { get; set; }

        public override Size GetPreferredSize(Size proposedSize)
        {
            float scale = UiTheme.Scale(this, 1f);
            int padLeft = (int)Math.Round(12f * scale);
            int glyphArea = (int)Math.Round(14f * scale + 8f * scale);
            int padRight = (int)Math.Round(12f * scale);
            int padVertical = (int)Math.Round(8f * scale);

            int width = 0;
            if (MaximumSize.Width > 0 && MaximumSize.Width < 100000)
            {
                width = MaximumSize.Width;
            }

            if (proposedSize.Width > 0 && proposedSize.Width < 100000 && (width <= 0 || proposedSize.Width < width))
            {
                width = proposedSize.Width;
            }

            if (width <= 0)
            {
                width = Width > 0 ? Width : 320;
            }

            int textWidth = Math.Max(30, width - padLeft - glyphArea - padRight);
            Size measured = TextRenderer.MeasureText(
                Text ?? string.Empty,
                Font,
                new Size(textWidth, int.MaxValue),
                TextFormatFlags.WordBreak | TextFormatFlags.NoPrefix);
            int height = Math.Max((int)Math.Round(34f * scale), measured.Height + padVertical * 2 + 2);
            return new Size(width, height);
        }

        protected override void OnTextChanged(EventArgs e)
        {
            base.OnTextChanged(e);
            Invalidate();
            if (AutoSize && Parent != null)
            {
                Parent.PerformLayout();
            }
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            Graphics g = e.Graphics;
            g.Clear(BaseColor);
            UiTheme.Prepare(g);

            float scale = UiTheme.Scale(this, 1f);
            var rect = new RectangleF(0.5f, 0.5f, Width - 1f, Height - 1f);
            float radius = 10f * scale;
            UiTheme.FillRound(g, rect, radius, FillColor);
            UiTheme.StrokeRound(g, rect, radius, OutlineColor, 1f);

            float padLeft = 12f * scale;
            float glyphSize = 14f * scale;
            UiGlyphPainter.Draw(g, Glyph, new RectangleF(padLeft, 9f * scale, glyphSize, glyphSize), IconColor, 1.5f * scale);

            var textRect = new Rectangle(
                (int)Math.Round(padLeft + glyphSize + 8f * scale) - 3,
                (int)Math.Round(8f * scale) - 2,
                Math.Max(10, Width - (int)Math.Round(padLeft + glyphSize + 8f * scale) - (int)Math.Round(12f * scale) + 6),
                Math.Max(10, Height - (int)Math.Round(8f * scale) * 2 + 4));
            TextRenderer.DrawText(
                g,
                Text ?? string.Empty,
                Font,
                textRect,
                ForeColor,
                TextFormatFlags.Left | TextFormatFlags.Top | TextFormatFlags.WordBreak | TextFormatFlags.NoPrefix);
        }
    }

    /// <summary>Hero 区的图标底座：白色圆角方块 + 柔和阴影 + 居中绘制的应用图标。</summary>
    internal sealed class UiIconTile : Control
    {
        private Bitmap _image;

        public UiIconTile(Bitmap image)
        {
            SetStyle(
                ControlStyles.UserPaint |
                ControlStyles.AllPaintingInWmPaint |
                ControlStyles.OptimizedDoubleBuffer |
                ControlStyles.ResizeRedraw |
                ControlStyles.SupportsTransparentBackColor,
                true);
            BackColor = UiTheme.PageBackground;
            Size = new Size(64, 62);
            TabStop = false;
            _image = image;
        }

        public Bitmap Image
        {
            get { return _image; }
            set
            {
                _image = value;
                Invalidate();
            }
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            Graphics g = e.Graphics;
            g.Clear(BackColor);
            UiTheme.Prepare(g);

            float scale = UiTheme.Scale(this, 1f);
            float tileSize = Math.Min(Width - 8f * scale, Height - 6f * scale);
            var tile = new RectangleF((Width - tileSize) / 2f, 1f * scale, tileSize, tileSize);
            float radius = 16f * scale;

            UiTheme.FillRound(g, new RectangleF(tile.X, tile.Y + 2f * scale, tile.Width, tile.Height), radius, Color.FromArgb(14, 15, 23, 42));
            UiTheme.FillRound(g, new RectangleF(tile.X, tile.Y + 1f * scale, tile.Width, tile.Height), radius, Color.FromArgb(8, 15, 23, 42));
            UiTheme.FillRound(g, tile, radius, Color.White);
            UiTheme.StrokeRound(g, tile, radius, Color.FromArgb(0xE8, 0xED, 0xF5), 1f);

            if (_image != null)
            {
                float imageSize = tileSize - 18f * scale;
                var imageRect = new RectangleF(tile.X + (tile.Width - imageSize) / 2f, tile.Y + (tile.Height - imageSize) / 2f, imageSize, imageSize);
                g.InterpolationMode = InterpolationMode.HighQualityBicubic;
                g.PixelOffsetMode = PixelOffsetMode.HighQuality;
                using (var attributes = new System.Drawing.Imaging.ImageAttributes())
                {
                    attributes.SetWrapMode(WrapMode.TileFlipXY);
                    g.DrawImage(_image, Rectangle.Round(imageRect), 0, 0, _image.Width, _image.Height, GraphicsUnit.Pixel, attributes);
                }
            }
        }
    }

    /// <summary>无边框窗口的自绘标题栏：应用图标 + 标题 + 副标题，右侧最小化/关闭按钮；空白处可拖动窗口。</summary>
    internal sealed class UiTitleBar : Control
    {
        private const int WmNcLButtonDown = 0x00A1;
        private const int HtCaption = 2;

        private Bitmap _icon;
        private int _hoverButton;
        private int _pressedButton;

        [DllImport("user32.dll")]
        private static extern bool ReleaseCapture();

        [DllImport("user32.dll")]
        private static extern IntPtr SendMessage(IntPtr hWnd, int msg, IntPtr wParam, IntPtr lParam);

        public event EventHandler MinimizeRequested;

        public event EventHandler CloseRequested;

        public UiTitleBar()
        {
            SetStyle(
                ControlStyles.UserPaint |
                ControlStyles.AllPaintingInWmPaint |
                ControlStyles.OptimizedDoubleBuffer |
                ControlStyles.ResizeRedraw |
                ControlStyles.SupportsTransparentBackColor,
                true);
            BackColor = UiTheme.PageBackground;
            Height = 44;
            TabStop = false;
            Title = "剪贴桥";
            Subtitle = "设置";
        }

        public string Title { get; set; }

        public string Subtitle { get; set; }

        public Bitmap IconBitmap
        {
            get { return _icon; }
            set
            {
                _icon = value;
                Invalidate();
            }
        }

        private Rectangle CloseRect
        {
            get
            {
                int scale = UiTheme.Scale(this, 1);
                int buttonWidth = 38 * scale;
                int buttonHeight = 30 * scale;
                return new Rectangle(Width - 10 * scale - buttonWidth, (Height - buttonHeight) / 2, buttonWidth, buttonHeight);
            }
        }

        private Rectangle MinimizeRect
        {
            get
            {
                Rectangle close = CloseRect;
                return new Rectangle(close.X - close.Width - 2 * UiTheme.Scale(this, 1), close.Y, close.Width, close.Height);
            }
        }

        private int HitTest(Point point)
        {
            if (CloseRect.Contains(point))
            {
                return 2;
            }

            if (MinimizeRect.Contains(point))
            {
                return 1;
            }

            return 0;
        }

        protected override void OnMouseMove(MouseEventArgs e)
        {
            base.OnMouseMove(e);
            int hit = HitTest(e.Location);
            if (hit != _hoverButton)
            {
                _hoverButton = hit;
                Cursor = hit != 0 ? Cursors.Hand : Cursors.Default;
                Invalidate();
            }
        }

        protected override void OnMouseLeave(EventArgs e)
        {
            base.OnMouseLeave(e);
            if (_hoverButton != 0)
            {
                _hoverButton = 0;
                Cursor = Cursors.Default;
                Invalidate();
            }
        }

        protected override void OnMouseDown(MouseEventArgs e)
        {
            base.OnMouseDown(e);
            if (e.Button != MouseButtons.Left)
            {
                return;
            }

            int hit = HitTest(e.Location);
            if (hit == 0)
            {
                StartWindowDrag();
                return;
            }

            _pressedButton = hit;
            Capture = true;
            Invalidate();
        }

        protected override void OnMouseUp(MouseEventArgs e)
        {
            base.OnMouseUp(e);
            if (_pressedButton == 0)
            {
                return;
            }

            int pressed = _pressedButton;
            _pressedButton = 0;
            Capture = false;
            Invalidate();

            if (HitTest(e.Location) != pressed)
            {
                return;
            }

            if (pressed == 1)
            {
                EventHandler handler = MinimizeRequested;
                if (handler != null)
                {
                    handler(this, EventArgs.Empty);
                }
            }
            else if (pressed == 2)
            {
                EventHandler handler = CloseRequested;
                if (handler != null)
                {
                    handler(this, EventArgs.Empty);
                }
            }
        }

        protected override void OnMouseCaptureChanged(EventArgs e)
        {
            base.OnMouseCaptureChanged(e);
            if (!Capture && _pressedButton != 0)
            {
                _pressedButton = 0;
                Invalidate();
            }
        }

        private void StartWindowDrag()
        {
            Form form = FindForm();
            if (form == null || form.Handle == IntPtr.Zero)
            {
                return;
            }

            try
            {
                ReleaseCapture();
                SendMessage(form.Handle, WmNcLButtonDown, new IntPtr(HtCaption), IntPtr.Zero);
            }
            catch
            {
                // 拖动失败不影响窗口关闭等其它操作。
            }
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            Graphics g = e.Graphics;
            g.Clear(BackColor);
            UiTheme.Prepare(g);

            float scale = UiTheme.Scale(this, 1f);
            float iconSize = 18f * scale;
            float iconX = 22f * scale;
            if (_icon != null)
            {
                g.InterpolationMode = InterpolationMode.HighQualityBicubic;
                using (var attributes = new System.Drawing.Imaging.ImageAttributes())
                {
                    attributes.SetWrapMode(WrapMode.TileFlipXY);
                    g.DrawImage(_icon, new RectangleF(iconX, (Height - iconSize) / 2f, iconSize, iconSize), new RectangleF(0, 0, _icon.Width, _icon.Height), GraphicsUnit.Pixel);
                }
            }

            float titleX = iconX + iconSize + 10f * scale;
            Size titleSize = TextRenderer.MeasureText(Title, UiTheme.TitleBarTitle, new Size(int.MaxValue, int.MaxValue), TextFormatFlags.NoPadding | TextFormatFlags.SingleLine | TextFormatFlags.NoPrefix);
            UiTheme.DrawTextLeft(g, Title, UiTheme.TitleBarTitle, new RectangleF(titleX - 3f * scale, 0f, titleSize.Width + 8f * scale, Height), UiTheme.TextPrimary);

            float subtitleX = titleX + titleSize.Width + 7f * scale;
            if (!string.IsNullOrEmpty(Subtitle) && subtitleX < MinimizeRect.X - 20f * scale)
            {
                UiTheme.DrawTextLeft(g, Subtitle, UiTheme.TitleBarSubtitle, new RectangleF(subtitleX, 0f, MinimizeRect.X - subtitleX - 6f * scale, Height), UiTheme.TextMuted);
            }

            DrawTitleButton(g, MinimizeRect, UiGlyph.Minimize, _hoverButton == 1, _pressedButton == 1, false, scale);
            DrawTitleButton(g, CloseRect, UiGlyph.Close, _hoverButton == 2, _pressedButton == 2, true, scale);
        }

        private static void DrawTitleButton(Graphics g, Rectangle rect, UiGlyph glyph, bool hover, bool pressed, bool isClose, float scale)
        {
            if (hover || pressed)
            {
                Color fill = isClose
                    ? (pressed ? Color.FromArgb(0xF9, 0xC7, 0xCB) : UiTheme.DangerSoft)
                    : (pressed ? UiTheme.TitleButtonPressed : UiTheme.TitleButtonHover);
                UiTheme.FillRound(g, new RectangleF(rect.X, rect.Y, rect.Width, rect.Height), 8f * scale, fill);
            }

            Color glyphColor = isClose && (hover || pressed) ? UiTheme.Danger : UiTheme.TextSecondary;

            float glyphSize = 22f * scale;
            var glyphRect = new RectangleF(rect.X + (rect.Width - glyphSize) / 2f, rect.Y + (rect.Height - glyphSize) / 2f, glyphSize, glyphSize);
            UiGlyphPainter.Draw(g, glyph, glyphRect, glyphColor, 1.5f * scale);
        }
    }

    /// <summary>只读路径显示框（圆角浅色底 + 文件夹图标 + 省略号），完整路径由 ToolTip 展示。</summary>
    internal sealed class UiPathField : Control
    {
        public UiPathField()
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
            Height = 36;
            TabStop = false;
            Cursor = Cursors.Default;
        }

        public Color FieldColor { get; set; } = Color.FromArgb(0xFA, 0xFB, 0xFD);

        public Color FieldBorderColor { get; set; } = UiTheme.Border;

        public Color FieldTextColor { get; set; } = UiTheme.TextPrimary;

        protected override void OnTextChanged(EventArgs e)
        {
            base.OnTextChanged(e);
            Invalidate();
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            Graphics g = e.Graphics;
            g.Clear(BackColor);
            UiTheme.Prepare(g);

            float scale = UiTheme.Scale(this, 1f);
            var rect = new RectangleF(0.5f, 0.5f, Width - 1f, Height - 1f);
            UiTheme.FillRound(g, rect, 9f * scale, FieldColor);
            UiTheme.StrokeRound(g, rect, 9f * scale, FieldBorderColor, 1f);

            float glyphSize = 16f * scale;
            float glyphX = 12f * scale;
            UiGlyphPainter.Draw(g, UiGlyph.Folder, new RectangleF(glyphX, (Height - glyphSize) / 2f, glyphSize, glyphSize), UiTheme.TextMuted, 1.5f * scale);

            float textX = glyphX + glyphSize + 8f * scale;
            UiTheme.DrawTextLeft(g, Text, Font, new RectangleF(textX - 3f * scale, 0f, Width - textX - 10f * scale + 6f * scale, Height), FieldTextColor);
        }
    }

    /// <summary>圆角输入框容器：承载 BorderStyle=None 的内部控件（热键捕获框），负责边框、图标与焦点高亮。</summary>
    internal sealed class UiInputFrame : Panel
    {
        private readonly Control _inner;
        private readonly UiGlyph _glyph;
        private bool _hover;

        public UiInputFrame(Control inner, UiGlyph glyph)
        {
            SetStyle(
                ControlStyles.UserPaint |
                ControlStyles.AllPaintingInWmPaint |
                ControlStyles.OptimizedDoubleBuffer |
                ControlStyles.ResizeRedraw |
                ControlStyles.SupportsTransparentBackColor,
                true);
            _inner = inner ?? throw new ArgumentNullException("inner");
            _glyph = glyph;
            BackColor = Color.White;
            Padding = new Padding(UiTheme.Scale(this, 34), 0, UiTheme.Scale(this, 10), 0);
            Margin = new Padding(0);
            Controls.Add(_inner);
            _inner.GotFocus += (s, e) => Invalidate();
            _inner.LostFocus += (s, e) => Invalidate();
            _inner.TextChanged += (s, e) => Invalidate();
        }

        public Control Inner
        {
            get { return _inner; }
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
            if (e.Button == MouseButtons.Left && _inner.CanFocus)
            {
                _inner.Focus();
            }
        }

        protected override void OnLayout(LayoutEventArgs levent)
        {
            base.OnLayout(levent);
            PositionInner();
        }

        private void PositionInner()
        {
            if (_inner == null)
            {
                return;
            }

            int height = _inner.GetPreferredSize(Size.Empty).Height;
            int available = Math.Max(10, ClientSize.Width - Padding.Horizontal);
            _inner.SetBounds(Padding.Left, Math.Max(0, (ClientSize.Height - height) / 2), available, height);
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            Graphics g = e.Graphics;
            g.Clear(BackColor);
            UiTheme.Prepare(g);

            float scale = UiTheme.Scale(this, 1f);
            var rect = new RectangleF(0.5f, 0.5f, Width - 1f, Height - 1f);
            bool focused = _inner != null && _inner.Focused;
            UiTheme.FillRound(g, rect, 9f * scale, Color.White);
            UiTheme.StrokeRound(g, rect, 9f * scale, focused ? UiTheme.Primary : _hover ? UiTheme.BorderStrong : UiTheme.Border, focused ? 1.5f : 1f);

            float glyphSize = 16f * scale;
            float glyphX = 12f * scale;
            UiGlyphPainter.Draw(g, _glyph, new RectangleF(glyphX, (Height - glyphSize) / 2f, glyphSize, glyphSize), focused ? UiTheme.Primary : UiTheme.TextMuted, 1.5f * scale);
        }
    }

    /// <summary>1px 发丝分隔线。</summary>
    internal sealed class UiDivider : Control
    {
        public UiDivider()
        {
            SetStyle(
                ControlStyles.UserPaint |
                ControlStyles.AllPaintingInWmPaint |
                ControlStyles.OptimizedDoubleBuffer |
                ControlStyles.ResizeRedraw |
                ControlStyles.SupportsTransparentBackColor,
                true);
            BackColor = UiTheme.CardBackground;
            Height = 1;
            TabStop = false;
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            using (var pen = new Pen(UiTheme.Hairline))
            {
                e.Graphics.DrawLine(pen, 0, 0, Width, 0);
            }
        }
    }
}
