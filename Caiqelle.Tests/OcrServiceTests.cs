using System;
using System.Drawing;
using System.Drawing.Imaging;
using System.Runtime.InteropServices;
using Caiqelle.Services;
using Xunit;

namespace Caiqelle.Tests
{
    public class OcrServiceTests
    {
        [Fact]
        public void NormalizeOcrText_ConvertsFullwidthAtInAsciiContext()
        {
            Assert.Equal("user@example.com", OcrService.NormalizeOcrText("user＠example.com"));
            Assert.Equal("@handle", OcrService.NormalizeOcrText("＠handle"));
            Assert.Equal("test@", OcrService.NormalizeOcrText("test＠"));
            // 日本語文脈の全角＠は保持する
            Assert.Equal("渋谷＠東京", OcrService.NormalizeOcrText("渋谷＠東京"));
        }

        [Fact]
        public void NormalizeOcrText_FixesOneAndLInClearContextsWithoutBreakingMixedIds()
        {
            Assert.Equal("2026/11/27", OcrService.NormalizeOcrText("2026/l1/27"));
            Assert.Equal("101%", OcrService.NormalizeOcrText("10l%"));
            Assert.Equal("12:30", OcrService.NormalizeOcrText("l2:30"));
            Assert.Equal("hello", OcrService.NormalizeOcrText("he1lo"));
            Assert.Equal("apple", OcrService.NormalizeOcrText("app1e"));
            // 英数混在の製品名や識別子は不用意に書き換えない
            Assert.Equal("I2C", OcrService.NormalizeOcrText("I2C"));
            Assert.Equal("v1a2", OcrService.NormalizeOcrText("v1a2"));
        }

        [Fact]
        public void IsLikelyGraphicNoisePixels_DetectsHollowBoxAndSolidBlock()
        {
            const int w = 24;
            const int h = 24;
            const int stride = w * 4;

            // 1. 白背景に黒枠線のみの中抜き矩形（ボタン枠や図形）
            byte[] hollowBox = new byte[h * stride];
            FillSolid(hollowBox, w, h, stride, 255, 255, 255);
            for (int y = 1; y < h - 1; y++)
            {
                for (int x = 1; x < w - 1; x++)
                {
                    if (y <= 2 || y >= h - 3 || x <= 2 || x >= w - 3)
                    {
                        SetPixel(hollowBox, stride, x, y, 0, 0, 0);
                    }
                }
            }
            Assert.True(OcrService.IsLikelyGraphicNoisePixels(hollowBox, w, h, stride));

            // 2. 白背景に大きいベタ塗り矩形
            byte[] solidBox = new byte[h * stride];
            FillSolid(solidBox, w, h, stride, 255, 255, 255);
            for (int y = 2; y < h - 2; y++)
            {
                for (int x = 2; x < w - 2; x++)
                {
                    SetPixel(solidBox, stride, x, y, 20, 20, 20);
                }
            }
            Assert.True(OcrService.IsLikelyGraphicNoisePixels(solidBox, w, h, stride));

            // 3. 通常の「国」のように中央部にもストロークがある文字パターンは除外しない
            byte[] charLike = new byte[h * stride];
            FillSolid(charLike, w, h, stride, 255, 255, 255);
            for (int y = 2; y < h - 2; y++)
            {
                for (int x = 2; x < w - 2; x++)
                {
                    bool outer = y <= 3 || y >= h - 4 || x <= 3 || x >= w - 4;
                    bool innerCross = (y == h / 2 && x >= 6 && x < w - 6) || (x == w / 2 && y >= 6 && y < h - 6);
                    if (outer || innerCross)
                    {
                        SetPixel(charLike, stride, x, y, 0, 0, 0);
                    }
                }
            }
            Assert.False(OcrService.IsLikelyGraphicNoisePixels(charLike, w, h, stride));
            // バッファ長不足でも例外を投げず安全に false を返すこと
            Assert.False(OcrService.IsLikelyGraphicNoisePixels(new byte[16], w, h, stride));
        }

        [Theory]
        [InlineData("circle", false)]
        [InlineData("circle", true)]
        [InlineData("diamond", false)]
        [InlineData("diamond", true)]
        [InlineData("triangle", false)]
        [InlineData("triangle", true)]
        [InlineData("inverted_triangle", false)]
        [InlineData("inverted_triangle", true)]
        [InlineData("pentagon", false)]
        [InlineData("pentagon", true)]
        public void IsLikelyGraphicNoisePixels_DetectsCircleDiamondTrianglePentagon(string shape, bool filled)
        {
            const int w = 32;
            const int h = 32;
            using var bmp = new Bitmap(w, h, PixelFormat.Format32bppArgb);
            using (var g = Graphics.FromImage(bmp))
            {
                g.Clear(Color.White);
                using var brush = new SolidBrush(Color.Black);
                using var pen = new Pen(Color.Black, 2f);

                if (shape == "circle")
                {
                    if (filled) g.FillEllipse(brush, 3, 3, w - 6, h - 6);
                    else g.DrawEllipse(pen, 3, 3, w - 6, h - 6);
                }
                else
                {
                    PointF[] pts = shape switch
                    {
                        "diamond" => new[]
                        {
                            new PointF(w / 2f, 2),
                            new PointF(w - 2, h / 2f),
                            new PointF(w / 2f, h - 2),
                            new PointF(2, h / 2f)
                        },
                        "triangle" => new[]
                        {
                            new PointF(w / 2f, 2),
                            new PointF(w - 2, h - 2),
                            new PointF(2, h - 2)
                        },
                        "inverted_triangle" => new[]
                        {
                            new PointF(2, 2),
                            new PointF(w - 2, 2),
                            new PointF(w / 2f, h - 2)
                        },
                        "pentagon" => CreateRegularPolygon(w / 2f, h / 2f, 13f, 5),
                        _ => throw new ArgumentOutOfRangeException(nameof(shape))
                    };

                    if (filled) g.FillPolygon(brush, pts);
                    else g.DrawPolygon(pen, pts);
                }
            }

            var data = bmp.LockBits(new Rectangle(0, 0, w, h), ImageLockMode.ReadOnly, PixelFormat.Format32bppArgb);
            try
            {
                int totalBytes = data.Stride * h;
                byte[] pixels = new byte[totalBytes];
                Marshal.Copy(data.Scan0, pixels, 0, totalBytes);
                Assert.True(OcrService.IsLikelyGraphicNoisePixels(pixels, w, h, data.Stride));
            }
            finally
            {
                bmp.UnlockBits(data);
            }
        }

        private static PointF[] CreateRegularPolygon(float cx, float cy, float radius, int sides)
        {
            var pts = new PointF[sides];
            for (int i = 0; i < sides; i++)
            {
                double angle = -Math.PI / 2.0 + 2.0 * Math.PI * i / sides;
                pts[i] = new PointF(
                    cx + (float)(radius * Math.Cos(angle)),
                    cy + (float)(radius * Math.Sin(angle)));
            }
            return pts;
        }

        private static void FillSolid(byte[] buf, int w, int h, int stride, byte b, byte g, byte r)
        {
            for (int y = 0; y < h; y++)
            {
                for (int x = 0; x < w; x++)
                {
                    SetPixel(buf, stride, x, y, b, g, r);
                }
            }
        }

        private static void SetPixel(byte[] buf, int stride, int x, int y, byte b, byte g, byte r)
        {
            int off = y * stride + x * 4;
            buf[off] = b;
            buf[off + 1] = g;
            buf[off + 2] = r;
            buf[off + 3] = 255;
        }
    }
}
