using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.IO;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Windows.Forms;

namespace ClipboardBridge.App
{
    /// <summary>
    /// 设置窗口与托盘菜单共用的现代浅色主题：颜色、字体与几何绘制辅助。
    /// 仅包含视觉常量，不承载任何业务逻辑。
    /// </summary>
    internal static class UiTheme
    {
        // ---------------- 色板（现代浅色） ----------------
        public static readonly Color PageBackground = Color.FromArgb(0xF5, 0xF7, 0xFB);
        public static readonly Color CardBackground = Color.White;
        public static readonly Color CardBorder = Color.FromArgb(0xE6, 0xEA, 0xF2);
        public static readonly Color Hairline = Color.FromArgb(0xEA, 0xEF, 0xF5);
        public static readonly Color Border = Color.FromArgb(0xDF, 0xE6, 0xEF);
        public static readonly Color BorderStrong = Color.FromArgb(0xC7, 0xD2, 0xE0);
        public static readonly Color TextPrimary = Color.FromArgb(0x0F, 0x17, 0x2A);
        public static readonly Color TextSecondary = Color.FromArgb(0x64, 0x74, 0x8B);
        public static readonly Color TextMuted = Color.FromArgb(0x94, 0xA3, 0xB8);
        public static readonly Color Primary = Color.FromArgb(0x25, 0x63, 0xEB);
        public static readonly Color PrimaryHover = Color.FromArgb(0x1D, 0x4E, 0xD8);
        public static readonly Color PrimaryPressed = Color.FromArgb(0x1E, 0x40, 0xAF);
        public static readonly Color PrimarySoft = Color.FromArgb(0xEE, 0xF4, 0xFF);
        public static readonly Color PrimarySoftStrong = Color.FromArgb(0xDB, 0xE7, 0xFF);
        public static readonly Color HoverLight = Color.FromArgb(0xEE, 0xF2, 0xF7);
        public static readonly Color PressedLight = Color.FromArgb(0xE2, 0xE8, 0xF0);
        public static readonly Color FieldHover = Color.FromArgb(0xF9, 0xFA, 0xFC);
        public static readonly Color DisabledBackground = Color.FromArgb(0xF6, 0xF8, 0xFB);
        public static readonly Color DisabledBorder = Color.FromArgb(0xE8, 0xED, 0xF3);
        public static readonly Color DisabledText = Color.FromArgb(0xA3, 0xAE, 0xBD);
        public static readonly Color TrackOff = Color.FromArgb(0xCB, 0xD5, 0xE1);
        public static readonly Color SegmentTrack = Color.FromArgb(0xEA, 0xEE, 0xF5);
        public static readonly Color SegmentTrackBorder = Color.FromArgb(0xE0, 0xE7, 0xF0);
        public static readonly Color SenderOrange = Color.FromArgb(0xF9, 0x73, 0x16);
        public static readonly Color SenderSoft = Color.FromArgb(0xFF, 0xF1, 0xE6);
        public static readonly Color ReceiverBlue = Primary;
        public static readonly Color ReceiverSoft = PrimarySoft;
        public static readonly Color Violet = Color.FromArgb(0x7C, 0x3A, 0xED);
        public static readonly Color VioletSoft = Color.FromArgb(0xF1, 0xEA, 0xFE);
        public static readonly Color Emerald = Color.FromArgb(0x05, 0x96, 0x69);
        public static readonly Color EmeraldSoft = Color.FromArgb(0xE6, 0xF7, 0xEF);
        public static readonly Color WarningAmber = Color.FromArgb(0xD9, 0x77, 0x06);
        public static readonly Color WarningSoft = Color.FromArgb(0xFF, 0xF7, 0xED);
        public static readonly Color InfoSoft = Color.FromArgb(0xF3, 0xF7, 0xFD);
        public static readonly Color InfoBorder = Color.FromArgb(0xE4, 0xEC, 0xF8);
        public static readonly Color Danger = Color.FromArgb(0xDC, 0x26, 0x26);
        public static readonly Color DangerSoft = Color.FromArgb(0xFD, 0xE7, 0xE9);
        public static readonly Color TitleButtonHover = Color.FromArgb(0xE8, 0xEE, 0xF6);
        public static readonly Color TitleButtonPressed = Color.FromArgb(0xDB, 0xE4, 0xF0);

        // ---------------- 字体 ----------------
        private static readonly string ResolvedFamily = ResolveFontFamily();
        public static readonly Font HeroTitle = Create(16f, FontStyle.Bold);
        public static readonly Font HeroSubtitle = Create(9.5f, FontStyle.Regular);
        public static readonly Font CardTitle = Create(10.5f, FontStyle.Bold);
        public static readonly Font CardSubtitle = Create(8.5f, FontStyle.Regular);
        public static readonly Font Body = Create(9f, FontStyle.Regular);
        public static readonly Font BodyStrong = Create(9f, FontStyle.Bold);
        public static readonly Font Caption = Create(8.5f, FontStyle.Regular);
        public static readonly Font ButtonFont = Create(9f, FontStyle.Regular);
        public static readonly Font ButtonStrongFont = Create(9f, FontStyle.Bold);
        public static readonly Font BadgeFont = Create(8f, FontStyle.Bold);
        public static readonly Font TitleBarTitle = Create(10f, FontStyle.Bold);
        public static readonly Font TitleBarSubtitle = Create(9f, FontStyle.Regular);
        public static readonly Font MenuFont = Create(9.5f, FontStyle.Regular);

        private static Font Create(float size, FontStyle style)
        {
            return new Font(ResolvedFamily, size, style, GraphicsUnit.Point);
        }

        private static string ResolveFontFamily()
        {
            foreach (string candidate in new[] { "Microsoft YaHei UI", "Microsoft YaHei", "Segoe UI" })
            {
                try
                {
                    using (var probe = new Font(candidate, 9f))
                    {
                        if (string.Equals(probe.Name, candidate, StringComparison.OrdinalIgnoreCase))
                        {
                            return candidate;
                        }
                    }
                }
                catch
                {
                    // 尝试下一个候选字体。
                }
            }

            try
            {
                return SystemFonts.MessageBoxFont.FontFamily.Name;
            }
            catch
            {
                return "Microsoft Sans Serif";
            }
        }

        // ---------------- 绘制辅助 ----------------

        /// <summary>抗锯齿 + 高质量插值。调用方自行负责 Restore（或每次都设置，代价很小）。</summary>
        public static void Prepare(Graphics g)
        {
            g.SmoothingMode = SmoothingMode.AntiAlias;
            g.PixelOffsetMode = PixelOffsetMode.HighQuality;
            g.InterpolationMode = InterpolationMode.HighQualityBicubic;
            g.CompositingQuality = CompositingQuality.HighQuality;
        }

        public static float Scale(Control control, float pixels)
        {
            try
            {
                int dpi = control != null ? control.DeviceDpi : 96;
                if (dpi <= 0)
                {
                    dpi = 96;
                }

                return pixels * dpi / 96f;
            }
            catch
            {
                return pixels;
            }
        }

        public static int Scale(Control control, int pixels)
        {
            return (int)Math.Round(Scale(control, (float)pixels));
        }

        public static GraphicsPath RoundRect(RectangleF rect, float radius)
        {
            var path = new GraphicsPath();
            float r = Math.Max(0f, Math.Min(radius, Math.Min(rect.Width, rect.Height) / 2f));
            if (r <= 0.01f)
            {
                path.AddRectangle(rect);
                return path;
            }

            float d = r * 2f;
            path.AddArc(rect.X, rect.Y, d, d, 180f, 90f);
            path.AddArc(rect.Right - d, rect.Y, d, d, 270f, 90f);
            path.AddArc(rect.Right - d, rect.Bottom - d, d, d, 0f, 90f);
            path.AddArc(rect.X, rect.Bottom - d, d, d, 90f, 90f);
            path.CloseFigure();
            return path;
        }

        public static void FillRound(Graphics g, RectangleF rect, float radius, Color color)
        {
            if (color.A == 0 || rect.Width <= 0f || rect.Height <= 0f)
            {
                return;
            }

            using (GraphicsPath path = RoundRect(rect, radius))
            using (var brush = new SolidBrush(color))
            {
                g.FillPath(brush, path);
            }
        }

        public static void StrokeRound(Graphics g, RectangleF rect, float radius, Color color, float width = 1f)
        {
            if (color.A == 0 || rect.Width <= 0f || rect.Height <= 0f)
            {
                return;
            }

            RectangleF inset = RectangleF.Inflate(rect, -width / 2f, -width / 2f);
            if (inset.Width <= 0f || inset.Height <= 0f)
            {
                return;
            }

            using (GraphicsPath path = RoundRect(inset, Math.Max(0f, radius - width / 2f)))
            using (var pen = new Pen(color, width))
            {
                g.DrawPath(pen, path);
            }
        }

        /// <summary>在指定矩形内水平/垂直居中绘制单行文本。</summary>
        public static void DrawTextCentered(Graphics g, string text, Font font, RectangleF bounds, Color color)
        {
            TextRenderer.DrawText(
                g,
                text ?? string.Empty,
                font,
                Rectangle.Round(bounds),
                color,
                TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter | TextFormatFlags.SingleLine | TextFormatFlags.NoPrefix | TextFormatFlags.EndEllipsis);
        }

        public static void DrawTextLeft(Graphics g, string text, Font font, RectangleF bounds, Color color, TextFormatFlags extra = TextFormatFlags.Default)
        {
            TextRenderer.DrawText(
                g,
                text ?? string.Empty,
                font,
                Rectangle.Round(bounds),
                color,
                TextFormatFlags.Left | TextFormatFlags.VerticalCenter | TextFormatFlags.SingleLine | TextFormatFlags.NoPrefix | TextFormatFlags.EndEllipsis | extra);
        }

        public static string VersionText()
        {
            try
            {
                Version version = typeof(UiTheme).Assembly.GetName().Version;
                if (version != null)
                {
                    return "v" + version.Major + "." + version.Minor + "." + (version.Build >= 0 ? version.Build : 0);
                }
            }
            catch
            {
                // 忽略，回退到固定文本。
            }

            return "v1.0";
        }
    }

    /// <summary>自绘矢量小图标（不依赖图标字体，粗细统一、可随 DPI 缩放）。</summary>
    internal enum UiGlyph
    {
        None,
        Folder,
        ChevronDown,
        ChevronRight,
        ArrowUp,
        ArrowDown,
        Sliders,
        Layers,
        Check,
        Close,
        Minimize,
        Plus,
        Minus,
        Keyboard,
        Warning,
        Info,
        Shield
    }

    internal static class UiGlyphPainter
    {
        public static void Draw(Graphics g, UiGlyph glyph, RectangleF bounds, Color color, float strokeWidth = 0f)
        {
            if (glyph == UiGlyph.None || bounds.Width <= 0f || bounds.Height <= 0f)
            {
                return;
            }

            GraphicsState state = g.Save();
            try
            {
                g.SmoothingMode = SmoothingMode.AntiAlias;
                g.PixelOffsetMode = PixelOffsetMode.HighQuality;

                float size = Math.Min(bounds.Width, bounds.Height);
                float cx = bounds.X + bounds.Width / 2f;
                float cy = bounds.Y + bounds.Height / 2f;
                float half = size / 2f;
                if (strokeWidth <= 0f)
                {
                    strokeWidth = Math.Max(1.15f, size * 0.085f);
                }

                using (var pen = new Pen(color, strokeWidth)
                {
                    StartCap = LineCap.Round,
                    EndCap = LineCap.Round,
                    LineJoin = LineJoin.Round
                })
                using (var brush = new SolidBrush(color))
                {
                    switch (glyph)
                    {
                        case UiGlyph.ChevronDown:
                            g.DrawLines(pen, new[] { Pt(cx, cy, half, -0.42f, -0.2f), Pt(cx, cy, half, 0f, 0.24f), Pt(cx, cy, half, 0.42f, -0.2f) });
                            break;

                        case UiGlyph.ChevronRight:
                            g.DrawLines(pen, new[] { Pt(cx, cy, half, -0.2f, -0.42f), Pt(cx, cy, half, 0.24f, 0f), Pt(cx, cy, half, -0.2f, 0.42f) });
                            break;

                        case UiGlyph.ArrowUp:
                            g.DrawLine(pen, Pt(cx, cy, half, 0f, 0.55f), Pt(cx, cy, half, 0f, -0.5f));
                            g.DrawLines(pen, new[] { Pt(cx, cy, half, -0.4f, -0.1f), Pt(cx, cy, half, 0f, -0.5f), Pt(cx, cy, half, 0.4f, -0.1f) });
                            break;

                        case UiGlyph.ArrowDown:
                            g.DrawLine(pen, Pt(cx, cy, half, 0f, -0.55f), Pt(cx, cy, half, 0f, 0.5f));
                            g.DrawLines(pen, new[] { Pt(cx, cy, half, -0.4f, 0.1f), Pt(cx, cy, half, 0f, 0.5f), Pt(cx, cy, half, 0.4f, 0.1f) });
                            break;

                        case UiGlyph.Sliders:
                            g.DrawLine(pen, Pt(cx, cy, half, -0.72f, -0.5f), Pt(cx, cy, half, 0.72f, -0.5f));
                            g.DrawLine(pen, Pt(cx, cy, half, -0.72f, 0f), Pt(cx, cy, half, 0.72f, 0f));
                            g.DrawLine(pen, Pt(cx, cy, half, -0.72f, 0.5f), Pt(cx, cy, half, 0.72f, 0.5f));
                            g.FillEllipse(brush, Dot(cx, cy, half, -0.3f, -0.5f, 0.17f));
                            g.FillEllipse(brush, Dot(cx, cy, half, 0.3f, 0f, 0.17f));
                            g.FillEllipse(brush, Dot(cx, cy, half, -0.05f, 0.5f, 0.17f));
                            break;

                        case UiGlyph.Layers:
                            using (var thick = new Pen(color, Math.Max(strokeWidth, size * 0.14f)) { StartCap = LineCap.Round, EndCap = LineCap.Round })
                            {
                                g.DrawLine(thick, Pt(cx, cy, half, -0.65f, -0.5f), Pt(cx, cy, half, 0.65f, -0.5f));
                                g.DrawLine(thick, Pt(cx, cy, half, -0.65f, 0f), Pt(cx, cy, half, 0.35f, 0f));
                                g.DrawLine(thick, Pt(cx, cy, half, -0.65f, 0.5f), Pt(cx, cy, half, 0.05f, 0.5f));
                            }

                            break;

                        case UiGlyph.Check:
                            g.DrawLines(pen, new[] { Pt(cx, cy, half, -0.48f, 0.02f), Pt(cx, cy, half, -0.14f, 0.36f), Pt(cx, cy, half, 0.5f, -0.36f) });
                            break;

                        case UiGlyph.Close:
                            g.DrawLine(pen, Pt(cx, cy, half, -0.4f, -0.4f), Pt(cx, cy, half, 0.4f, 0.4f));
                            g.DrawLine(pen, Pt(cx, cy, half, 0.4f, -0.4f), Pt(cx, cy, half, -0.4f, 0.4f));
                            break;

                        case UiGlyph.Minimize:
                            g.DrawLine(pen, Pt(cx, cy, half, -0.42f, 0f), Pt(cx, cy, half, 0.42f, 0f));
                            break;

                        case UiGlyph.Plus:
                            g.DrawLine(pen, Pt(cx, cy, half, -0.42f, 0f), Pt(cx, cy, half, 0.42f, 0f));
                            g.DrawLine(pen, Pt(cx, cy, half, 0f, -0.42f), Pt(cx, cy, half, 0f, 0.42f));
                            break;

                        case UiGlyph.Minus:
                            g.DrawLine(pen, Pt(cx, cy, half, -0.42f, 0f), Pt(cx, cy, half, 0.42f, 0f));
                            break;

                        case UiGlyph.Folder:
                            using (var path = new GraphicsPath())
                            {
                                path.AddLines(new[]
                                {
                                    Pt(cx, cy, half, -0.78f, -0.5f), Pt(cx, cy, half, -0.25f, -0.5f), Pt(cx, cy, half, -0.05f, -0.28f),
                                    Pt(cx, cy, half, 0.78f, -0.28f), Pt(cx, cy, half, 0.78f, 0.55f), Pt(cx, cy, half, -0.78f, 0.55f)
                                });
                                path.CloseFigure();
                                g.DrawPath(pen, path);
                            }

                            break;

                        case UiGlyph.Keyboard:
                            using (GraphicsPath path = UiTheme.RoundRect(new RectangleF(cx - 0.82f * half, cy - 0.5f * half, 1.64f * half, 1.0f * half), 0.22f * half))
                            {
                                g.DrawPath(pen, path);
                            }

                            g.FillEllipse(brush, Dot(cx, cy, half, -0.42f, -0.1f, 0.09f));
                            g.FillEllipse(brush, Dot(cx, cy, half, -0.14f, -0.1f, 0.09f));
                            g.FillEllipse(brush, Dot(cx, cy, half, 0.14f, -0.1f, 0.09f));
                            g.FillEllipse(brush, Dot(cx, cy, half, 0.42f, -0.1f, 0.09f));
                            g.DrawLine(pen, Pt(cx, cy, half, -0.36f, 0.24f), Pt(cx, cy, half, 0.36f, 0.24f));
                            break;

                        case UiGlyph.Warning:
                            g.DrawLines(pen, new[] { Pt(cx, cy, half, 0f, -0.62f), Pt(cx, cy, half, 0.72f, 0.56f), Pt(cx, cy, half, -0.72f, 0.56f), Pt(cx, cy, half, 0f, -0.62f) });
                            g.DrawLine(pen, Pt(cx, cy, half, 0f, -0.2f), Pt(cx, cy, half, 0f, 0.18f));
                            g.FillEllipse(brush, Dot(cx, cy, half, 0f, 0.38f, 0.075f));
                            break;

                        case UiGlyph.Info:
                            g.DrawEllipse(pen, cx - 0.8f * half, cy - 0.8f * half, 1.6f * half, 1.6f * half);
                            g.DrawLine(pen, Pt(cx, cy, half, 0f, -0.02f), Pt(cx, cy, half, 0f, 0.42f));
                            g.FillEllipse(brush, Dot(cx, cy, half, 0f, -0.3f, 0.08f));
                            break;

                        case UiGlyph.Shield:
                            using (var path = new GraphicsPath())
                            {
                                path.AddLines(new[] { Pt(cx, cy, half, 0f, -0.75f), Pt(cx, cy, half, 0.62f, -0.5f), Pt(cx, cy, half, 0.62f, 0.05f) });
                                path.AddBezier(Pt(cx, cy, half, 0.62f, 0.05f), Pt(cx, cy, half, 0.62f, 0.42f), Pt(cx, cy, half, 0.25f, 0.68f), Pt(cx, cy, half, 0f, 0.78f));
                                path.AddBezier(Pt(cx, cy, half, 0f, 0.78f), Pt(cx, cy, half, -0.25f, 0.68f), Pt(cx, cy, half, -0.62f, 0.42f), Pt(cx, cy, half, -0.62f, 0.05f));
                                path.AddLine(Pt(cx, cy, half, -0.62f, 0.05f), Pt(cx, cy, half, -0.62f, -0.5f));
                                path.CloseFigure();
                                g.DrawPath(pen, path);
                            }

                            g.DrawLines(pen, new[] { Pt(cx, cy, half, -0.24f, 0.04f), Pt(cx, cy, half, -0.04f, 0.24f), Pt(cx, cy, half, 0.28f, -0.14f) });
                            break;
                    }
                }
            }
            finally
            {
                g.Restore(state);
            }
        }

        private static PointF Pt(float cx, float cy, float half, float x, float y)
        {
            return new PointF(cx + x * half, cy + y * half);
        }

        private static RectangleF Dot(float cx, float cy, float half, float x, float y, float radius)
        {
            return new RectangleF(cx + (x - radius) * half, cy + (y - radius) * half, radius * 2f * half, radius * 2f * half);
        }
    }

    /// <summary>
    /// 嵌入 ico 资源的加载器：直接解析 ICO 容器，优先取 PNG 帧（assets 为 PNG 压缩的多尺寸 ico），
    /// 以 GDI+ 高质量缩放到目标尺寸；因此与进程 DPI 无关地保持清晰。任何失败返回 null，由调用方回退。
    /// </summary>
    internal static class AppIcons
    {
        public const string App = "ClipboardBridge.App.Assets.app.ico";
        public const string Sender = "ClipboardBridge.App.Assets.sender.ico";
        public const string Receiver = "ClipboardBridge.App.Assets.receiver.ico";

        private static readonly object Sync = new object();
        private static readonly Dictionary<string, byte[]> ResourceCache = new Dictionary<string, byte[]>();

        [DllImport("user32.dll")]
        private static extern bool DestroyIcon(IntPtr hIcon);

        /// <summary>返回一份调用方拥有、需要 Dispose 的 Bitmap；失败返回 null。</summary>
        public static Bitmap LoadBitmap(string resourceName, int pixelSize)
        {
            try
            {
                byte[] bytes = GetResourceBytes(resourceName);
                if (bytes == null)
                {
                    return null;
                }

                int target = Math.Max(8, pixelSize);
                byte[] png = FindPngFrame(bytes, target);
                if (png != null)
                {
                    using (var stream = new MemoryStream(png, false))
                    using (var source = new Bitmap(stream))
                    {
                        return Resize(source, target);
                    }
                }

                using (var stream = new MemoryStream(bytes, false))
                using (var icon = new Icon(stream, new Size(target, target)))
                using (Bitmap bitmap = icon.ToBitmap())
                {
                    return Resize(bitmap, target);
                }
            }
            catch
            {
                return null;
            }
        }

        /// <summary>返回一份由解码后的位图创建的独立 Icon（调用方 Dispose）；失败返回 null。</summary>
        public static Icon LoadIcon(string resourceName, int pixelSize)
        {
            try
            {
                using (Bitmap bitmap = LoadBitmap(resourceName, pixelSize))
                {
                    if (bitmap == null)
                    {
                        return null;
                    }

                    IntPtr hIcon = bitmap.GetHicon();
                    try
                    {
                        using (Icon temporary = Icon.FromHandle(hIcon))
                        {
                            return (Icon)temporary.Clone();
                        }
                    }
                    finally
                    {
                        DestroyIcon(hIcon);
                    }
                }
            }
            catch
            {
                return null;
            }
        }

        private static Bitmap Resize(Image source, int size)
        {
            if (source.Width == size && source.Height == size)
            {
                return new Bitmap(source);
            }

            var result = new Bitmap(size, size, PixelFormat.Format32bppArgb);
            using (Graphics g = Graphics.FromImage(result))
            {
                g.Clear(Color.Transparent);
                g.SmoothingMode = SmoothingMode.AntiAlias;
                g.InterpolationMode = InterpolationMode.HighQualityBicubic;
                g.PixelOffsetMode = PixelOffsetMode.HighQuality;
                g.CompositingQuality = CompositingQuality.HighQuality;
                using (var attributes = new ImageAttributes())
                {
                    attributes.SetWrapMode(WrapMode.TileFlipXY);
                    g.DrawImage(source, new Rectangle(0, 0, size, size), 0, 0, source.Width, source.Height, GraphicsUnit.Pixel, attributes);
                }
            }

            return result;
        }

        private static byte[] GetResourceBytes(string resourceName)
        {
            lock (Sync)
            {
                byte[] cached;
                if (ResourceCache.TryGetValue(resourceName, out cached))
                {
                    return cached;
                }

                try
                {
                    Assembly assembly = typeof(AppIcons).Assembly;
                    using (Stream stream = assembly.GetManifestResourceStream(resourceName))
                    {
                        if (stream == null)
                        {
                            return null;
                        }

                        using (var memory = new MemoryStream())
                        {
                            stream.CopyTo(memory);
                            byte[] data = memory.ToArray();
                            ResourceCache[resourceName] = data;
                            return data;
                        }
                    }
                }
                catch
                {
                    return null;
                }
            }
        }

        private static byte[] FindPngFrame(byte[] ico, int size)
        {
            if (ico == null || ico.Length < 6)
            {
                return null;
            }

            int count = BitConverter.ToUInt16(ico, 4);
            int bestScore = int.MaxValue;
            int bestOffset = -1;
            int bestLength = 0;
            for (int i = 0; i < count; i++)
            {
                int entry = 6 + 16 * i;
                if (entry + 16 > ico.Length)
                {
                    break;
                }

                int width = ico[entry];
                if (width == 0)
                {
                    width = 256;
                }

                int length = (int)BitConverter.ToUInt32(ico, entry + 8);
                int offset = (int)BitConverter.ToUInt32(ico, entry + 12);
                if (offset < 0 || length <= 0 || offset + length > ico.Length)
                {
                    continue;
                }

                bool isPng = ico[offset] == 0x89 && ico[offset + 1] == 0x50 && ico[offset + 2] == 0x4E && ico[offset + 3] == 0x47;
                if (!isPng)
                {
                    continue;
                }

                // 优先“刚好不小于目标尺寸”的最小型号，其次取最大型号。
                int score = width >= size ? width - size : 1000 + (size - width);
                if (score < bestScore)
                {
                    bestScore = score;
                    bestOffset = offset;
                    bestLength = length;
                }
            }

            if (bestOffset < 0)
            {
                return null;
            }

            var png = new byte[bestLength];
            Array.Copy(ico, bestOffset, png, 0, bestLength);
            return png;
        }
    }
}
