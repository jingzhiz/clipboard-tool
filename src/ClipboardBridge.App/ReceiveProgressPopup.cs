using System;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Windows.Forms;

namespace ClipboardBridge.App
{
    /// <summary>
    /// 接收中常驻的进度小窗：无边框、置顶、不抢焦点（WS_EX_NOACTIVATE + ShowWithoutActivation），
    /// 贴在主屏右下角任务栏上方。ReceiverEngine 每收到一块就刷新；收完/失败/长期无新块时传 null 收起；
    /// 停滞时切到警告样式并列出缺的块。右上角 × 只是收起小窗，不影响接收。只在 UI 线程使用。
    /// </summary>
    internal sealed class ReceiveProgressPopup : Form
    {
        private const int DesignWidth = 320;
        private const int DesignHeight = 92;
        private const int StalledExtraHeight = 20;
        private const int ScreenMargin = 16;
        private const int CornerRadius = 12;
        private const int CloseHitSize = 18;

        private ReceiveProgressInfo _info;
        private Rectangle _closeBounds;
        private bool _closeHover;

        public ReceiveProgressPopup()
        {
            FormBorderStyle = FormBorderStyle.None;
            ShowInTaskbar = false;
            TopMost = true;
            StartPosition = FormStartPosition.Manual;
            BackColor = UiTheme.CardBackground;
            DoubleBuffered = true;
            AccessibleName = "接收进度";
            ApplySize(false);
        }

        /// <summary>当前是否正在显示。</summary>
        public bool IsShowing
        {
            get { return Visible; }
        }

        /// <summary>当前显示的进度（没显示时为 null）。</summary>
        public ReceiveProgressInfo Current
        {
            get { return Visible ? _info : null; }
        }

        protected override bool ShowWithoutActivation
        {
            get { return true; }
        }

        protected override CreateParams CreateParams
        {
            get
            {
                CreateParams cp = base.CreateParams;
                cp.ExStyle |= 0x08000000; // WS_EX_NOACTIVATE：点击也不抢焦点，不打断用户正在输入的内容
                cp.ExStyle |= 0x00000080; // WS_EX_TOOLWINDOW：不出现在任务栏/Alt+Tab
                cp.ClassStyle |= 0x00020000; // CS_DROPSHADOW：系统投影
                return cp;
            }
        }

        /// <summary>刷新进度并显示；info 为 null 时收起。</summary>
        public void ShowProgress(ReceiveProgressInfo info)
        {
            if (IsDisposed)
            {
                return;
            }

            if (info == null)
            {
                HidePopup();
                return;
            }

            _info = info;
            ApplySize(info.Stalled);
            PositionNearTaskbar();
            if (!Visible)
            {
                Show();
            }

            Invalidate();
        }

        public void HidePopup()
        {
            if (IsDisposed)
            {
                return;
            }

            _info = null;
            _closeHover = false;
            if (Visible)
            {
                Hide();
            }
        }

        private void ApplySize(bool stalled)
        {
            int height = UiTheme.Scale(this, DesignHeight + (stalled ? StalledExtraHeight : 0));
            Size = new Size(UiTheme.Scale(this, DesignWidth), height);
        }

        /// <summary>按圆角裁切窗口区域（配合系统投影）；替换前释放旧 Region，避免 GDI 句柄泄漏。</summary>
        private void SetRoundedRegion()
        {
            if (Width <= 0 || Height <= 0)
            {
                return;
            }

            using (GraphicsPath path = UiTheme.RoundRect(new RectangleF(0f, 0f, Width, Height), UiTheme.Scale(this, CornerRadius)))
            {
                Region previous = Region;
                Region = new Region(path);
                previous?.Dispose();
            }
        }

        /// <summary>主屏右下角、任务栏上方；多显示器时固定跟随主屏（托盘图标所在屏无法可靠取得）。</summary>
        private void PositionNearTaskbar()
        {
            try
            {
                Rectangle work = Screen.PrimaryScreen != null ? Screen.PrimaryScreen.WorkingArea : SystemInformation.WorkingArea;
                int margin = UiTheme.Scale(this, ScreenMargin);
                Left = work.Right - Width - margin;
                Top = work.Bottom - Height - margin;
            }
            catch
            {
                // 取不到屏幕信息时留在原位。
            }
        }

        protected override void OnSizeChanged(EventArgs e)
        {
            base.OnSizeChanged(e);
            SetRoundedRegion();
        }

        protected override void OnMouseLeave(EventArgs e)
        {
            base.OnMouseLeave(e);
            if (_closeHover)
            {
                _closeHover = false;
                Invalidate(_closeBounds);
            }
        }

        protected override void OnMouseMove(MouseEventArgs e)
        {
            base.OnMouseMove(e);
            bool hover = _closeBounds.Contains(e.Location);
            if (hover != _closeHover)
            {
                _closeHover = hover;
                Cursor = hover ? Cursors.Hand : Cursors.Default;
                Invalidate(_closeBounds);
            }
        }

        protected override void OnMouseUp(MouseEventArgs e)
        {
            base.OnMouseUp(e);
            if (e.Button == MouseButtons.Left && _closeBounds.Contains(e.Location))
            {
                HidePopup();
            }
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            base.OnPaint(e);
            Graphics g = e.Graphics;
            UiTheme.Prepare(g);

            RectangleF card = new RectangleF(0.5f, 0.5f, Width - 1f, Height - 1f);
            float radius = UiTheme.Scale(this, CornerRadius);
            UiTheme.FillRound(g, card, radius, UiTheme.CardBackground);
            UiTheme.StrokeRound(g, card, radius, _info != null && _info.Stalled ? UiTheme.WarningAmber : UiTheme.CardBorder);

            if (_info == null)
            {
                return;
            }

            int pad = UiTheme.Scale(this, 14);
            RectangleF titleBounds = new RectangleF(pad, UiTheme.Scale(this, 10), Width - pad * 2 - CloseHitSize, UiTheme.Scale(this, 18));
            RectangleF statusBounds = new RectangleF(pad, titleBounds.Bottom + UiTheme.Scale(this, 3), Width - pad * 2, UiTheme.Scale(this, 16));
            float barHeight = UiTheme.Scale(this, 6f);
            RectangleF barBounds = new RectangleF(pad, statusBounds.Bottom + UiTheme.Scale(this, 8), Width - pad * 2, barHeight);
            float fraction = _info.TotalParts > 0 ? Math.Min(1f, _info.ReceivedParts / (float)_info.TotalParts) : 0f;

            Color accent = _info.Stalled ? UiTheme.WarningAmber : UiTheme.ReceiverBlue;
            UiTheme.DrawTextLeft(g, (_info.Stalled ? "接收不完整" : "正在接收") + _info.DisplayName, UiTheme.BodyStrong, titleBounds, UiTheme.TextPrimary);
            string status = "已收 " + _info.ReceivedParts + " / " + _info.TotalParts + " 块";
            if (_info.MissingParts > 0)
            {
                status += "（缺 " + _info.MissingParts + " 块）";
            }

            if (_info.Stalled && !string.IsNullOrEmpty(_info.MissingText) && _info.MissingText != _info.MissingParts.ToString())
            {
                status += "：缺第 " + _info.MissingText + " 块";
            }

            UiTheme.DrawTextLeft(g, status, UiTheme.Caption, statusBounds, _info.Stalled ? UiTheme.WarningAmber : UiTheme.TextSecondary);

            UiTheme.FillRound(g, barBounds, barHeight / 2f, UiTheme.SegmentTrack);
            if (fraction > 0f)
            {
                RectangleF fill = barBounds;
                fill.Width = Math.Max(barHeight, barBounds.Width * fraction);
                UiTheme.FillRound(g, fill, barHeight / 2f, accent);
            }

            if (_info.Stalled)
            {
                RectangleF hintBounds = new RectangleF(pad, barBounds.Bottom + UiTheme.Scale(this, 7), Width - pad * 2, UiTheme.Scale(this, 16));
                UiTheme.DrawTextLeft(g, "请在外网电脑右键托盘 →“重发上一个文件”", UiTheme.Caption, hintBounds, UiTheme.TextSecondary);
            }

            // 右上角 ×
            _closeBounds = new Rectangle(Width - CloseHitSize - UiTheme.Scale(this, 8), UiTheme.Scale(this, 6), CloseHitSize, CloseHitSize);
            if (_closeHover)
            {
                UiTheme.FillRound(g, _closeBounds, UiTheme.Scale(this, 4f), UiTheme.HoverLight);
            }

            DrawCloseGlyph(g, _closeBounds);
        }

        private void DrawCloseGlyph(Graphics g, Rectangle bounds)
        {
            using (var pen = new Pen(UiTheme.TextMuted, Math.Max(1f, UiTheme.Scale(this, 1.4f))))
            {
                int inset = bounds.Width / 2 - Math.Max(3, bounds.Width / 4) + 1;
                Rectangle glyph = Rectangle.Inflate(bounds, -inset, -inset);
                g.SmoothingMode = SmoothingMode.AntiAlias;
                g.DrawLine(pen, glyph.Left, glyph.Top, glyph.Right - 1, glyph.Bottom - 1);
                g.DrawLine(pen, glyph.Right - 1, glyph.Top, glyph.Left, glyph.Bottom - 1);
            }
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                Region?.Dispose();
                Region = null;
            }

            base.Dispose(disposing);
        }
    }
}
