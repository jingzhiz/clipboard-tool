using System;
using System.Drawing;
using System.Drawing.Imaging;
using System.Globalization;
using System.IO;
using System.Text.RegularExpressions;

namespace ClipboardBridge.Core.Tests
{
    internal static class ImageTests
    {
        public static void AutoOpaqueBitmapBecomesJpeg()
        {
            using (Bitmap source = CreateOpaque(64, 48))
            {
                Assert.False(ImageCodec.HasTransparentPixels(source), "opaque 24bpp bitmap reported as transparent");
                ImageEncodeResult result = ImageCodec.Encode(source, ImageEncoding.Auto, 90, 0);
                Assert.Equal("jpg", result.Extension);
                Assert.Equal("jpeg", result.Format);
                Assert.True(result.Bytes.Length > 100, "jpeg output too small");
                Assert.Equal((byte)0xFF, result.Bytes[0]);
                Assert.Equal((byte)0xD8, result.Bytes[1]);
                Assert.Equal((byte)0xFF, result.Bytes[result.Bytes.Length - 2]);
                Assert.Equal((byte)0xD9, result.Bytes[result.Bytes.Length - 1]);

                using (Bitmap decoded = Decode(result.Bytes))
                {
                    Assert.Equal(64, decoded.Width);
                    Assert.Equal(48, decoded.Height);
                }
            }
        }

        public static void AutoTransparentBitmapBecomesPng()
        {
            using (Bitmap source = CreateTransparent(64, 64))
            {
                Assert.True(ImageCodec.HasTransparentPixels(source), "transparent bitmap not detected");
                ImageEncodeResult result = ImageCodec.Encode(source, ImageEncoding.Auto, 90, 0);
                Assert.Equal("png", result.Extension);
                Assert.Equal("png", result.Format);
                AssertPngSignature(result.Bytes);

                using (Bitmap decoded = Decode(result.Bytes))
                {
                    Assert.Equal(64, decoded.Width);
                    Assert.Equal(64, decoded.Height);
                    Assert.Equal(0, decoded.GetPixel(60, 60).A, "transparent corner lost after PNG roundtrip");
                    Color opaque = decoded.GetPixel(5, 5);
                    Assert.Equal(255, opaque.A);
                    Assert.True(opaque.R > 200 && opaque.G < 60 && opaque.B < 60, "red square lost after PNG roundtrip: " + opaque);
                }
            }
        }

        public static void ExplicitEncodingsAndWhiteBackground()
        {
            using (Bitmap opaque = CreateOpaque(32, 32))
            {
                ImageEncodeResult png = ImageCodec.Encode(opaque, ImageEncoding.Png, 90, 0);
                Assert.Equal("png", png.Extension);
                Assert.Equal("png", png.Format);
                AssertPngSignature(png.Bytes);
            }

            using (Bitmap transparent = CreateSolid(31, 31, Color.FromArgb(0, 0, 0, 0), PixelFormat.Format32bppArgb))
            {
                ImageEncodeResult jpeg = ImageCodec.Encode(transparent, ImageEncoding.Jpeg, 100, 0);
                Assert.Equal("jpg", jpeg.Extension);
                Assert.Equal("jpeg", jpeg.Format);
                Assert.Equal((byte)0xFF, jpeg.Bytes[0]);
                Assert.Equal((byte)0xD8, jpeg.Bytes[1]);

                using (Bitmap decoded = Decode(jpeg.Bytes))
                {
                    Color pixel = decoded.GetPixel(15, 15);
                    Assert.Equal(255, pixel.A, "jpeg must have opaque alpha");
                    Assert.True(pixel.R >= 245 && pixel.G >= 245 && pixel.B >= 245, "transparent pixels should become white in JPEG: " + pixel);
                }
            }

            using (Bitmap semi = CreateSolid(32, 32, Color.FromArgb(128, 255, 0, 0), PixelFormat.Format32bppArgb))
            using (Bitmap source = new Bitmap(semi))
            {
                ImageEncodeResult jpeg = ImageCodec.Encode(source, ImageEncoding.Jpeg, 100, 0);
                using (Bitmap decoded = Decode(jpeg.Bytes))
                {
                    Color pixel = decoded.GetPixel(16, 16);
                    Assert.Equal(255, pixel.A);
                    Assert.True(pixel.R >= 235, "semi-transparent red over white: R too low: " + pixel);
                    Assert.True(pixel.G >= 95 && pixel.G <= 160, "semi-transparent red over white: G unexpected: " + pixel);
                    Assert.True(pixel.B >= 95 && pixel.B <= 160, "semi-transparent red over white: B unexpected: " + pixel);
                }
            }

            using (Bitmap transparent = CreateTransparent(32, 32))
            {
                ImageEncodeResult png = ImageCodec.Encode(transparent, ImageEncoding.Png, 90, 0);
                Assert.Equal("png", png.Extension);
                using (Bitmap decoded = Decode(png.Bytes))
                {
                    Assert.Equal(0, decoded.GetPixel(30, 30).A, "explicit PNG should preserve transparency");
                }
            }
        }

        public static void MaxDimensionScalesProportionally()
        {
            using (Bitmap landscape = CreateSolid(200, 100, Color.FromArgb(80, 140, 200), PixelFormat.Format24bppRgb))
            {
                using (Bitmap png = Decode(ImageCodec.Encode(landscape, ImageEncoding.Png, 90, 50).Bytes))
                {
                    Assert.Equal(50, png.Width);
                    Assert.Equal(25, png.Height);
                }

                using (Bitmap jpg = Decode(ImageCodec.Encode(landscape, ImageEncoding.Jpeg, 90, 50).Bytes))
                {
                    Assert.Equal(50, jpg.Width);
                    Assert.Equal(25, jpg.Height);
                }

                using (Bitmap noScaleUp = Decode(ImageCodec.Encode(landscape, ImageEncoding.Png, 90, 1000).Bytes))
                {
                    Assert.Equal(200, noScaleUp.Width);
                    Assert.Equal(100, noScaleUp.Height);
                }

                using (Bitmap noLimit = Decode(ImageCodec.Encode(landscape, ImageEncoding.Png, 90, 0).Bytes))
                {
                    Assert.Equal(200, noLimit.Width);
                    Assert.Equal(100, noLimit.Height);
                }

                using (Bitmap negativeLimit = Decode(ImageCodec.Encode(landscape, ImageEncoding.Png, 90, -10).Bytes))
                {
                    Assert.Equal(200, negativeLimit.Width);
                    Assert.Equal(100, negativeLimit.Height);
                }
            }

            using (Bitmap portrait = CreateSolid(100, 200, Color.FromArgb(10, 30, 50), PixelFormat.Format24bppRgb))
            using (Bitmap scaled = Decode(ImageCodec.Encode(portrait, ImageEncoding.Jpeg, 90, 50).Bytes))
            {
                Assert.Equal(25, scaled.Width);
                Assert.Equal(50, scaled.Height);
            }

            using (Bitmap square = CreateSolid(150, 150, Color.FromArgb(10, 30, 50), PixelFormat.Format24bppRgb))
            using (Bitmap scaled = Decode(ImageCodec.Encode(square, ImageEncoding.Png, 90, 40).Bytes))
            {
                Assert.Equal(40, scaled.Width);
                Assert.Equal(40, scaled.Height);
            }
        }

        public static void ScaledTransparentImageKeepsAlpha()
        {
            using (Bitmap source = CreateTransparent(80, 40))
            {
                ImageEncodeResult result = ImageCodec.Encode(source, ImageEncoding.Auto, 90, 20);
                Assert.Equal("png", result.Extension);
                using (Bitmap decoded = Decode(result.Bytes))
                {
                    Assert.Equal(20, decoded.Width);
                    Assert.Equal(10, decoded.Height);
                    Assert.Equal(0, decoded.GetPixel(19, 1).A, "transparent region lost after scaling");
                    Assert.Equal(255, decoded.GetPixel(2, 2).A, "opaque region lost after scaling");
                }
            }
        }

        public static void SourceBitmapIsNotDisposedOrModified()
        {
            using (Bitmap source = CreateOpaque(30, 20))
            {
                ImageEncodeResult result = ImageCodec.Encode(source, ImageEncoding.Auto, 90, 10);
                Assert.Equal("jpg", result.Extension);
                Assert.Equal(30, source.Width, "source bitmap was disposed or modified");
                Assert.Equal(20, source.Height);
                Color pixel = source.GetPixel(2, 2);
                Assert.Equal(255, pixel.A);
            }
        }

        public static void HasTransparentPixelsChecks()
        {
            using (var opaque24 = new Bitmap(8, 8, PixelFormat.Format24bppRgb))
            {
                using (Graphics g = Graphics.FromImage(opaque24))
                {
                    g.Clear(Color.Red);
                }

                Assert.False(ImageCodec.HasTransparentPixels(opaque24));
            }

            using (var argb = new Bitmap(8, 8, PixelFormat.Format32bppArgb))
            {
                using (Graphics g = Graphics.FromImage(argb))
                {
                    g.Clear(Color.FromArgb(255, 10, 20, 30));
                }

                Assert.False(ImageCodec.HasTransparentPixels(argb), "all-opaque ARGB should not be transparent");
                argb.SetPixel(3, 3, Color.FromArgb(254, 10, 20, 30));
                Assert.True(ImageCodec.HasTransparentPixels(argb), "alpha 254 should count as transparent");

                argb.SetPixel(3, 3, Color.FromArgb(255, 10, 20, 30));
                Assert.False(ImageCodec.HasTransparentPixels(argb));
                argb.SetPixel(7, 7, Color.FromArgb(0, 0, 0, 0));
                Assert.True(ImageCodec.HasTransparentPixels(argb), "alpha 0 should count as transparent");
            }

            using (var pargb = new Bitmap(8, 8, PixelFormat.Format32bppPArgb))
            {
                using (Graphics g = Graphics.FromImage(pargb))
                {
                    g.Clear(Color.FromArgb(255, 10, 20, 30));
                }

                Assert.False(ImageCodec.HasTransparentPixels(pargb));
                pargb.SetPixel(1, 1, Color.FromArgb(10, 255, 0, 0));
                Assert.True(ImageCodec.HasTransparentPixels(pargb));
            }

            Assert.Throws<ArgumentNullException>(() => ImageCodec.HasTransparentPixels(null));
        }

        public static void BuildImageNameFormat()
        {
            DateTime before = DateTime.Now.AddSeconds(-2);
            string pngName = ImageCodec.BuildImageName("png");
            string jpgName = ImageCodec.BuildImageName(".JPG");
            string jpegName = ImageCodec.BuildImageName("jpeg");
            DateTime after = DateTime.Now.AddSeconds(2);

            Assert.Matches("^截图_[0-9]{8}_[0-9]{6}\\.png$", pngName);
            Assert.Matches("^截图_[0-9]{8}_[0-9]{6}\\.jpg$", jpgName);
            Assert.Matches("^截图_[0-9]{8}_[0-9]{6}\\.jpeg$", jpegName);
            Assert.Matches("^截图_[0-9]{8}_[0-9]{6}\\.png$", ImageCodec.BuildImageName(""));
            Assert.Matches("^截图_[0-9]{8}_[0-9]{6}\\.png$", ImageCodec.BuildImageName(null));

            string stamp = pngName.Substring("截图_".Length, 15);
            DateTime parsed = DateTime.ParseExact(stamp, "yyyyMMdd_HHmmss", CultureInfo.InvariantCulture);
            Assert.True(parsed >= before.AddSeconds(-2) && parsed <= after.AddSeconds(2), "timestamp is not local now: " + parsed);
        }

        public static void JpegQualityAndClamping()
        {
            using (Bitmap noisy = CreateNoise(128, 128, 5))
            {
                ImageEncodeResult low = ImageCodec.Encode(noisy, ImageEncoding.Jpeg, 40, 0);
                ImageEncodeResult high = ImageCodec.Encode(noisy, ImageEncoding.Jpeg, 100, 0);
                Assert.True(high.Bytes.Length > low.Bytes.Length, "higher JPEG quality should produce larger output: " + high.Bytes.Length + " vs " + low.Bytes.Length);

                ImageEncodeResult belowRange = ImageCodec.Encode(noisy, ImageEncoding.Jpeg, 0, 0);
                ImageEncodeResult clampedLow = ImageCodec.Encode(noisy, ImageEncoding.Jpeg, 40, 0);
                Assert.Equal((byte)0xFF, belowRange.Bytes[0]);
                Assert.Equal((byte)0xD8, belowRange.Bytes[1]);
                Assert.Equal(clampedLow.Bytes.Length, belowRange.Bytes.Length, "quality below 40 should clamp to 40");

                ImageEncodeResult aboveRange = ImageCodec.Encode(noisy, ImageEncoding.Jpeg, 500, 0);
                ImageEncodeResult clampedHigh = ImageCodec.Encode(noisy, ImageEncoding.Jpeg, 100, 0);
                Assert.Equal((byte)0xFF, aboveRange.Bytes[0]);
                Assert.Equal((byte)0xD8, aboveRange.Bytes[1]);
                Assert.Equal(clampedHigh.Bytes.Length, aboveRange.Bytes.Length, "quality above 100 should clamp to 100");
            }
        }

        public static void EncodeRejectsNullSource()
        {
            Assert.Throws<ArgumentNullException>(() => ImageCodec.Encode(null, ImageEncoding.Auto, 90, 0));
        }

        // ------------------------------------------------------------------

        private static Bitmap CreateOpaque(int width, int height)
        {
            var bitmap = new Bitmap(width, height, PixelFormat.Format24bppRgb);
            using (Graphics graphics = Graphics.FromImage(bitmap))
            {
                graphics.Clear(Color.FromArgb(30, 120, 200));
                graphics.FillRectangle(Brushes.Orange, 0, 0, width / 2, height / 2);
            }

            return bitmap;
        }

        private static Bitmap CreateTransparent(int width, int height)
        {
            var bitmap = new Bitmap(width, height, PixelFormat.Format32bppArgb);
            using (Graphics graphics = Graphics.FromImage(bitmap))
            {
                graphics.Clear(Color.Transparent);
                graphics.FillRectangle(Brushes.Red, 0, 0, width / 2, height / 2);
            }

            return bitmap;
        }

        private static Bitmap CreateSolid(int width, int height, Color color, PixelFormat format)
        {
            var bitmap = new Bitmap(width, height, format);
            using (Graphics graphics = Graphics.FromImage(bitmap))
            {
                graphics.Clear(color);
            }

            return bitmap;
        }

        private static Bitmap CreateNoise(int width, int height, int seed)
        {
            var random = new Random(seed);
            var bitmap = new Bitmap(width, height, PixelFormat.Format24bppRgb);
            for (int y = 0; y < height; y++)
            {
                for (int x = 0; x < width; x++)
                {
                    bitmap.SetPixel(x, y, Color.FromArgb(random.Next(256), random.Next(256), random.Next(256)));
                }
            }

            return bitmap;
        }

        private static Bitmap Decode(byte[] bytes)
        {
            using (var stream = new MemoryStream(bytes, false))
            using (var loaded = new Bitmap(stream))
            {
                return new Bitmap(loaded);
            }
        }

        private static void AssertPngSignature(byte[] bytes)
        {
            byte[] signature = { 0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A };
            Assert.True(bytes.Length > signature.Length, "png output too small");
            for (int i = 0; i < signature.Length; i++)
            {
                Assert.Equal(signature[i], bytes[i], "PNG signature mismatch at " + i);
            }
        }
    }
}
