using System;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Windows.Forms;

namespace ClipboardBridge.App
{
    /// <summary>托盘右键菜单的现代浅色配色表（与设置窗口同一套色板）。</summary>
    internal sealed class ModernMenuColorTable : ProfessionalColorTable
    {
        private static readonly Color SelectedFill = UiTheme.PrimarySoft;
        private static readonly Color PressedFill = Color.FromArgb(0xE2, 0xEC, 0xFD);
        private static readonly Color MenuLine = Color.FromArgb(0xE2, 0xE8, 0xF0);
        private static readonly Color SeparatorLine = Color.FromArgb(0xEA, 0xEF, 0xF5);

        public override Color MenuItemSelected { get { return SelectedFill; } }
        public override Color MenuItemSelectedGradientBegin { get { return SelectedFill; } }
        public override Color MenuItemSelectedGradientEnd { get { return SelectedFill; } }
        public override Color MenuItemBorder { get { return Color.Transparent; } }
        public override Color MenuItemPressedGradientBegin { get { return PressedFill; } }
        public override Color MenuItemPressedGradientMiddle { get { return PressedFill; } }
        public override Color MenuItemPressedGradientEnd { get { return PressedFill; } }
        public override Color MenuBorder { get { return MenuLine; } }
        public override Color ToolStripDropDownBackground { get { return Color.White; } }
        public override Color ToolStripBorder { get { return MenuLine; } }
        public override Color ImageMarginGradientBegin { get { return Color.White; } }
        public override Color ImageMarginGradientMiddle { get { return Color.White; } }
        public override Color ImageMarginGradientEnd { get { return Color.White; } }
        public override Color ImageMarginRevealedGradientBegin { get { return Color.White; } }
        public override Color ImageMarginRevealedGradientMiddle { get { return Color.White; } }
        public override Color ImageMarginRevealedGradientEnd { get { return Color.White; } }
        public override Color SeparatorDark { get { return SeparatorLine; } }
        public override Color SeparatorLight { get { return SeparatorLine; } }
        public override Color CheckBackground { get { return UiTheme.Primary; } }
        public override Color CheckSelectedBackground { get { return UiTheme.Primary; } }
        public override Color CheckPressedBackground { get { return UiTheme.PrimaryHover; } }
        public override Color ToolStripGradientBegin { get { return Color.White; } }
        public override Color ToolStripGradientMiddle { get { return Color.White; } }
        public override Color ToolStripGradientEnd { get { return Color.White; } }
        public override Color MenuStripGradientBegin { get { return Color.White; } }
        public override Color MenuStripGradientEnd { get { return Color.White; } }
        public override Color ButtonSelectedHighlight { get { return SelectedFill; } }
        public override Color ButtonSelectedHighlightBorder { get { return Color.Transparent; } }
        public override Color ButtonSelectedGradientBegin { get { return SelectedFill; } }
        public override Color ButtonSelectedGradientEnd { get { return SelectedFill; } }
        public override Color ButtonPressedHighlight { get { return PressedFill; } }
        public override Color ButtonPressedHighlightBorder { get { return Color.Transparent; } }
        public override Color ButtonPressedGradientBegin { get { return PressedFill; } }
        public override Color ButtonPressedGradientEnd { get { return PressedFill; } }
    }

    /// <summary>
    /// 托盘右键菜单渲染器：白底、去除渐变、圆角蓝紫 hover 胶囊、蓝色圆角勾选标记、发丝分隔线。
    /// 接入方式（lead 在 BridgeApplicationContext.BuildMenu 中一行即可）：
    ///     ModernMenuStyler.Apply(_menu);
    /// 或至少：_menu.Renderer = new ModernMenuRenderer();
    /// </summary>
    internal sealed class ModernMenuRenderer : ToolStripProfessionalRenderer
    {
        public ModernMenuRenderer()
            : base(new ModernMenuColorTable())
        {
            RoundedEdges = false;
        }

        protected override void OnRenderToolStripBackground(ToolStripRenderEventArgs e)
        {
            if (e.ToolStrip is ToolStripDropDown)
            {
                using (var brush = new SolidBrush(UiTheme.CardBackground))
                {
                    e.Graphics.FillRectangle(brush, e.AffectedBounds);
                }

                return;
            }

            base.OnRenderToolStripBackground(e);
        }

        protected override void OnRenderToolStripBorder(ToolStripRenderEventArgs e)
        {
            using (var pen = new Pen(UiTheme.CardBorder))
            {
                e.Graphics.DrawRectangle(pen, 0, 0, e.ToolStrip.Width - 1, e.ToolStrip.Height - 1);
            }
        }

        protected override void OnRenderImageMargin(ToolStripRenderEventArgs e)
        {
            // 图标列不再绘制灰色渐变与竖线，只铺白底（配合 ShowImageMargin=false 去掉多余空白）。
            using (var brush = new SolidBrush(UiTheme.CardBackground))
            {
                e.Graphics.FillRectangle(brush, e.AffectedBounds);
            }
        }

        protected override void OnRenderMenuItemBackground(ToolStripItemRenderEventArgs e)
        {
            if (!e.Item.Enabled || (!e.Item.Selected && !e.Item.Pressed))
            {
                return;
            }

            Graphics g = e.Graphics;
            g.SmoothingMode = SmoothingMode.AntiAlias;
            g.PixelOffsetMode = PixelOffsetMode.HighQuality;
            var rect = new RectangleF(3f, 0.5f, e.Item.Width - 6f, e.Item.Height - 1f);
            Color fill = e.Item.Pressed ? Color.FromArgb(0xE2, 0xEC, 0xFD) : UiTheme.PrimarySoft;
            using (GraphicsPath path = UiTheme.RoundRect(rect, 8f))
            using (var brush = new SolidBrush(fill))
            {
                g.FillPath(brush, path);
            }
        }

        protected override void OnRenderItemText(ToolStripItemTextRenderEventArgs e)
        {
            if (!e.Item.Enabled)
            {
                e.TextColor = UiTheme.TextMuted;
            }
            else if (e.Item.Selected || e.Item.Pressed)
            {
                e.TextColor = UiTheme.Primary;
            }
            else
            {
                e.TextColor = UiTheme.TextPrimary;
            }

            base.OnRenderItemText(e);
        }

        protected override void OnRenderSeparator(ToolStripSeparatorRenderEventArgs e)
        {
            int y = e.Item.Height / 2;
            using (var pen = new Pen(Color.FromArgb(0xEA, 0xEF, 0xF5)))
            {
                e.Graphics.DrawLine(pen, 12, y, e.Item.Width - 12, y);
            }
        }

        protected override void OnRenderItemCheck(ToolStripItemImageRenderEventArgs e)
        {
            Graphics g = e.Graphics;
            g.SmoothingMode = SmoothingMode.AntiAlias;
            g.PixelOffsetMode = PixelOffsetMode.HighQuality;

            float box = 16f;
            float x = e.ImageRectangle.X + (e.ImageRectangle.Width - box) / 2f;
            float y = e.ImageRectangle.Y + (e.ImageRectangle.Height - box) / 2f;
            var rect = new RectangleF(x, y, box, box);
            UiTheme.FillRound(g, rect, 5f, UiTheme.Primary);
            UiGlyphPainter.Draw(g, UiGlyph.Check, RectangleF.Inflate(rect, -3.5f, -3.5f), Color.White, 1.7f);
        }

        protected override void OnRenderArrow(ToolStripArrowRenderEventArgs e)
        {
            Color color = e.Item != null && e.Item.Enabled ? UiTheme.TextSecondary : UiTheme.TextMuted;
            var rect = new RectangleF(
                e.ArrowRectangle.X + (e.ArrowRectangle.Width - 10f) / 2f,
                e.ArrowRectangle.Y + (e.ArrowRectangle.Height - 10f) / 2f,
                10f,
                10f);
            UiGlyph glyph = e.Direction == ArrowDirection.Down ? UiGlyph.ChevronDown : UiGlyph.ChevronRight;
            GraphicsState state = e.Graphics.Save();
            try
            {
                e.Graphics.SmoothingMode = SmoothingMode.AntiAlias;
                UiGlyphPainter.Draw(e.Graphics, glyph, rect, color, 1.5f);
            }
            finally
            {
                e.Graphics.Restore(state);
            }
        }
    }

    /// <summary>
    /// 托盘菜单一键套用现代样式（渲染器、字体、边距、勾选列、圆角）。lead 在 BuildMenu 里创建 _menu 后调用：
    ///     ModernMenuStyler.Apply(_menu);
    /// </summary>
    internal static class ModernMenuStyler
    {
        public static void Apply(ContextMenuStrip menu)
        {
            if (menu == null)
            {
                return;
            }

            menu.Renderer = new ModernMenuRenderer();
            menu.BackColor = UiTheme.CardBackground;
            menu.ForeColor = UiTheme.TextPrimary;
            menu.Font = UiTheme.MenuFont;
            menu.ShowImageMargin = false;
            menu.ShowCheckMargin = true;
            menu.ImageScalingSize = new Size(18, 18);
            menu.Padding = new Padding(6, 6, 6, 6);
            menu.DropShadowEnabled = true;
            menu.Opening += (s, e) => StyleItems(menu);
            menu.Opened += (s, e) => ApplyRoundedRegion(menu);
            StyleItems(menu);
        }

        private static void StyleItems(ContextMenuStrip menu)
        {
            try
            {
                foreach (ToolStripItem item in menu.Items)
                {
                    var menuItem = item as ToolStripMenuItem;
                    if (menuItem != null)
                    {
                        menuItem.Padding = new Padding(4, 5, 8, 5);
                        menuItem.Font = UiTheme.MenuFont;
                        menuItem.ForeColor = UiTheme.TextPrimary;
                        menuItem.Margin = new Padding(0, 1, 0, 1);
                    }
                }
            }
            catch
            {
                // 样式失败不影响菜单功能。
            }
        }

        private static void ApplyRoundedRegion(ContextMenuStrip menu)
        {
            try
            {
                if (menu.Width > 16 && menu.Height > 16)
                {
                    menu.Region = new Region(UiTheme.RoundRect(new RectangleF(0f, 0f, menu.Width, menu.Height), 10f));
                }
            }
            catch
            {
                // 圆角失败不影响菜单功能。
            }
        }
    }
}
