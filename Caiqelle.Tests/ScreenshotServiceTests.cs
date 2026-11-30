using System.Drawing;
using System.Drawing.Imaging;
using System.IO;
using Caiqelle.Services;

namespace Caiqelle.Tests
{
    public class ScreenshotServiceTests
    {
        [Theory]
        [InlineData(1920, 1080)]
        [InlineData(2560, 1080)]
        [InlineData(3440, 1440)]
        [InlineData(1366, 768)]
        [InlineData(1921, 1083)]
        public void GetTileRect_CoversEntireFrameWithoutGapsOrOverlaps(int width, int height)
        {
            long totalArea = 0;

            for (int i = 0; i < ScreenshotService.RewindTileCount; i++)
            {
                var rect = ScreenshotService.GetTileRect(i, width, height);
                Assert.True(rect.Width > 0);
                Assert.True(rect.Height > 0);
                Assert.True(rect.X >= 0 && rect.Right <= width);
                Assert.True(rect.Y >= 0 && rect.Bottom <= height);
                totalArea += (long)rect.Width * rect.Height;
            }

            Assert.Equal((long)width * height, totalArea);
        }

        [Fact]
        public void ComposeTilesToJpegBytes_CreatesValidJpeg()
        {
            var service = new ScreenshotService();
            int w = 160;
            int h = 120;
            var tiles = new byte[]?[ScreenshotService.RewindTileCount];

            for (int i = 0; i < ScreenshotService.RewindTileCount; i++)
            {
                var rect = ScreenshotService.GetTileRect(i, w, h);
                using var tileBmp = new Bitmap(rect.Width, rect.Height, PixelFormat.Format32bppArgb);
                using (var g = Graphics.FromImage(tileBmp))
                {
                    g.Clear(Color.FromArgb(255, (i * 15) % 256, 100, 200));
                }
                using var ms = new MemoryStream();
                tileBmp.Save(ms, ImageFormat.Jpeg);
                tiles[i] = ms.ToArray();
            }

            byte[] composed = service.ComposeTilesToJpegBytes(tiles, w, h);

            Assert.True(composed.Length > 2);
            Assert.Equal(0xFF, composed[0]);
            Assert.Equal(0xD8, composed[1]);

            using var outMs = new MemoryStream(composed);
            using var outBmp = new Bitmap(outMs);
            Assert.Equal(w, outBmp.Width);
            Assert.Equal(h, outBmp.Height);
        }

        [Fact]
        public void ConvertBitmapToDib_ProducesValid24bppDibWith4ByteStrideAndPreservesRgb()
        {
            // 幅 5px (rawRowBytes = 15 -> 4 バイト境界で dibStride = 16) でパディングと色保持を検証
            using var src = new Bitmap(5, 3, PixelFormat.Format32bppRgb);
            src.SetPixel(0, 0, Color.FromArgb(255, 12, 34, 56));
            src.SetPixel(4, 2, Color.FromArgb(255, 200, 150, 100));

            byte[] dib = ClipboardService.ConvertBitmapToDib(src);

            const int headerSize = 40;
            int expectedStride = 16;
            Assert.Equal(headerSize + expectedStride * 3, dib.Length);
            Assert.Equal(40, BitConverter.ToInt32(dib, 0));
            Assert.Equal(5, BitConverter.ToInt32(dib, 4));
            Assert.Equal(3, BitConverter.ToInt32(dib, 8));
            Assert.Equal(24, BitConverter.ToInt16(dib, 14));

            // ボトムアップ DIB のため、先頭行は y=2、最終行は y=0（BGR 順）
            int bottomRowOffset = headerSize;
            Assert.Equal(100, dib[bottomRowOffset + 4 * 3 + 0]); // B
            Assert.Equal(150, dib[bottomRowOffset + 4 * 3 + 1]); // G
            Assert.Equal(200, dib[bottomRowOffset + 4 * 3 + 2]); // R

            int topRowOffset = headerSize + 2 * expectedStride;
            Assert.Equal(56, dib[topRowOffset + 0]); // B
            Assert.Equal(34, dib[topRowOffset + 1]); // G
            Assert.Equal(12, dib[topRowOffset + 2]); // R
        }

        [Fact]
        public void Format32bppRgb_PngSave_ProducesOpaquePixels()
        {
            // BitBlt 相当で上位バイト (Alpha 相当) が 0x00 でも Format32bppRgb から保存した PNG は不透明になること
            using var bmp = new Bitmap(4, 4, PixelFormat.Format32bppRgb);
            var data = bmp.LockBits(new Rectangle(0, 0, 4, 4), ImageLockMode.WriteOnly, PixelFormat.Format32bppRgb);
            try
            {
                // B=10, G=20, R=30, X(上位バイト)=0x00
                int pixel = (0x00 << 24) | (30 << 16) | (20 << 8) | 10;
                for (int y = 0; y < 4; y++)
                {
                    IntPtr row = IntPtr.Add(data.Scan0, y * data.Stride);
                    for (int x = 0; x < 4; x++)
                    {
                        System.Runtime.InteropServices.Marshal.WriteInt32(row, x * 4, pixel);
                    }
                }
            }
            finally
            {
                bmp.UnlockBits(data);
            }

            using var ms = new MemoryStream();
            bmp.Save(ms, ImageFormat.Png);
            ms.Position = 0;

            using var loaded = new Bitmap(ms);
            var c = loaded.GetPixel(1, 1);
            Assert.Equal(255, c.A);
            Assert.Equal(30, c.R);
            Assert.Equal(20, c.G);
            Assert.Equal(10, c.B);
        }
    }
}
