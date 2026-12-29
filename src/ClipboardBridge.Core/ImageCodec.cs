using System;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Globalization;
using System.IO;
using System.Runtime.InteropServices;

namespace ClipboardBridge.Core
{
    public enum ImageEncoding
    {
        Auto,
        Png,
        Jpeg
    }

    public sealed class ImageEncodeResult
    {
        public byte[] Bytes { get; set; }
        public string Extension { get; set; }
        public string Format { get; set; }
    }

    public static class ImageCodec
    {
        private static readonly ImageCodecInfo JpegEncoder = FindEncoder("image/jpeg");

        /// <summary>
        /// Auto：无透明像素 → JPEG，有透明像素 → PNG。JPEG 白底。maxDimension &gt; 0 时等比缩小到最长边不超过它。
        /// 不 dispose source，也不修改 source。
        /// </summary>
        public static ImageEncodeResult Encode(Bitmap source, ImageEncoding encoding, int jpegQuality, int maxDimension)
        {
            if (source == null)
            {
                throw new ArgumentNullException("source");
            }

            bool usePng;
            switch (encoding)
            {
                case ImageEncoding.Auto:
                    usePng = HasTransparentPixels(source);
                    break;
                case ImageEncoding.Png:
                    usePng = true;
                    break;
                case ImageEncoding.Jpeg:
                    usePng = false;
                    break;
                default:
                    throw new ArgumentOutOfRangeException("encoding", "不支持的图片编码：" + encoding);
            }

            int quality = Math.Max(40, Math.Min(100, jpegQuality));
            int sourceWidth = source.Width;
            int sourceHeight = source.Height;
            int targetWidth = sourceWidth;
            int targetHeight = sourceHeight;

            if (maxDimension > 0)
            {
                int longest = Math.Max(sourceWidth, sourceHeight);
                if (longest > maxDimension)
                {
                    double scale = (double)maxDimension / longest;
                    targetWidth = Math.Min(maxDimension, Math.Max(1, (int)Math.Round(sourceWidth * scale, MidpointRounding.AwayFromZero)));
                    targetHeight = Math.Min(maxDimension, Math.Max(1, (int)Math.Round(sourceHeight * scale, MidpointRounding.AwayFromZero)));
                }
            }

            PixelFormat pixelFormat = usePng ? PixelFormat.Format32bppArgb : PixelFormat.Format24bppRgb;
            using (var work = new Bitmap(targetWidth, targetHeight, pixelFormat))
            {
                if (usePng)
                {
                    RenderInto(work, source, targetWidth, targetHeight, Color.Transparent, CompositingMode.SourceOver);
                }
                else
                {
                    // 先把源图画到我们自己的 ARGB 中间位图，再平铺到白底 24bpp 位图上。
                    // 某些来源（例如克隆出来的半透明 Bitmap）直接高质量绘制到白底时 GDI+ 的 alpha 混合会失真。
                    using (var content = new Bitmap(targetWidth, targetHeight, PixelFormat.Format32bppArgb))
                    {
                        RenderInto(content, source, targetWidth, targetHeight, Color.Transparent, CompositingMode.SourceCopy);
                        using (Graphics graphics = Graphics.FromImage(work))
                        {
                            graphics.Clear(Color.White);
                            graphics.CompositingMode = CompositingMode.SourceOver;
                            graphics.DrawImage(
                                content,
                                new Rectangle(0, 0, targetWidth, targetHeight),
                                0,
                                0,
                                targetWidth,
                                targetHeight,
                                GraphicsUnit.Pixel);
                        }
                    }
                }

                using (var output = new MemoryStream())
                {
                    if (usePng)
                    {
                        work.Save(output, ImageFormat.Png);
                    }
                    else
                    {
                        if (JpegEncoder == null)
                        {
                            throw new InvalidOperationException("未找到系统 JPEG 编码器");
                        }

                        using (var encoderParameters = new EncoderParameters(1))
                        {
                            encoderParameters.Param[0] = new EncoderParameter(Encoder.Quality, (long)quality);
                            work.Save(output, JpegEncoder, encoderParameters);
                        }
                    }

                    return new ImageEncodeResult
                    {
                        Bytes = output.ToArray(),
                        Extension = usePng ? "png" : "jpg",
                        Format = usePng ? "png" : "jpeg"
                    };
                }
            }
        }

        private static void RenderInto(
            Bitmap target,
            Bitmap source,
            int width,
            int height,
            Color background,
            CompositingMode compositingMode)
        {
            using (Graphics graphics = Graphics.FromImage(target))
            {
                graphics.CompositingMode = compositingMode;
                graphics.InterpolationMode = InterpolationMode.HighQualityBicubic;
                graphics.SmoothingMode = SmoothingMode.HighQuality;
                graphics.PixelOffsetMode = PixelOffsetMode.HighQuality;
                graphics.CompositingQuality = CompositingQuality.HighQuality;
                graphics.Clear(background);

                using (var attributes = new ImageAttributes())
                {
                    attributes.SetWrapMode(WrapMode.TileFlipXY);
                    graphics.DrawImage(
                        source,
                        new Rectangle(0, 0, width, height),
                        0,
                        0,
                        source.Width,
                        source.Height,
                        GraphicsUnit.Pixel,
                        attributes);
                }
            }
        }

        /// <summary>是否含任何 alpha &lt; 255 的像素。</summary>
        public static bool HasTransparentPixels(Bitmap bitmap)
        {
            if (bitmap == null)
            {
                throw new ArgumentNullException("bitmap");
            }

            PixelFormat format = bitmap.PixelFormat;
            if (format == PixelFormat.Format24bppRgb || format == PixelFormat.Format32bppRgb)
            {
                return false; // 无 alpha 通道（Format32bppRgb 的 alpha 会被忽略）
            }

            Bitmap scan = bitmap;
            bool ownsScan = false;
            try
            {
                if (format != PixelFormat.Format32bppArgb && format != PixelFormat.Format32bppPArgb)
                {
                    scan = new Bitmap(bitmap.Width, bitmap.Height, PixelFormat.Format32bppArgb);
                    ownsScan = true;
                    using (Graphics graphics = Graphics.FromImage(scan))
                    {
                        graphics.CompositingMode = CompositingMode.SourceCopy;
                        graphics.DrawImage(
                            bitmap,
                            new Rectangle(0, 0, bitmap.Width, bitmap.Height),
                            0,
                            0,
                            bitmap.Width,
                            bitmap.Height,
                            GraphicsUnit.Pixel);
                    }
                }

                var rectangle = new Rectangle(0, 0, scan.Width, scan.Height);
                BitmapData data = scan.LockBits(rectangle, ImageLockMode.ReadOnly, PixelFormat.Format32bppArgb);
                try
                {
                    int stride = data.Stride;
                    if (stride <= 0)
                    {
                        throw new InvalidOperationException("图片像素格式不支持检查透明像素");
                    }

                    byte[] row = new byte[stride];
                    for (int y = 0; y < rectangle.Height; y++)
                    {
                        Marshal.Copy(IntPtr.Add(data.Scan0, y * stride), row, 0, stride);
                        int offset = 3;
                        for (int x = 0; x < rectangle.Width; x++, offset += 4)
                        {
                            if (row[offset] < 255)
                            {
                                return true;
                            }
                        }
                    }

                    return false;
                }
                finally
                {
                    scan.UnlockBits(data);
                }
            }
            finally
            {
                if (ownsScan)
                {
                    scan.Dispose();
                }
            }
        }

        /// <summary>截图_yyyyMMdd_HHmmss.&lt;ext&gt;（本地时间）。</summary>
        public static string BuildImageName(string extension)
        {
            string ext = (extension ?? string.Empty).Trim().TrimStart('.').ToLowerInvariant();

            char[] invalid = Path.GetInvalidFileNameChars();
            var builder = new System.Text.StringBuilder(ext.Length);
            for (int i = 0; i < ext.Length; i++)
            {
                if (Array.IndexOf(invalid, ext[i]) < 0 && ext[i] != ' ' && ext[i] != '.')
                {
                    builder.Append(ext[i]);
                }
            }

            ext = builder.ToString();
            if (ext.Length == 0)
            {
                ext = "png";
            }

            return "截图_" + DateTime.Now.ToString("yyyyMMdd_HHmmss", CultureInfo.InvariantCulture) + "." + ext;
        }

        private static ImageCodecInfo FindEncoder(string mimeType)
        {
            ImageCodecInfo[] encoders = ImageCodecInfo.GetImageEncoders();
            for (int i = 0; i < encoders.Length; i++)
            {
                if (string.Equals(encoders[i].MimeType, mimeType, StringComparison.OrdinalIgnoreCase))
                {
                    return encoders[i];
                }
            }

            return null;
        }
    }
}
