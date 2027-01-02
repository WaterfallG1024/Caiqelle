using System;
using Caiqelle.Services.Rendering;
using Xunit;

namespace Caiqelle.Tests
{
    public class FrostDesignTests
    {
        [Fact]
        public void WallpaperCropCalculator_ComputesPlacementAndSourceRectForAllModes()
        {
            var monitor = new PixelRect(0, 0, 1920, 1080);

            // Fill モード: 縦長画像を横長モニターへ隙間なく拡大配置
            var fillPlacement = WallpaperCropCalculator.ComputeImagePlacement(monitor, 1000, 1000, WallpaperFitMode.Fill);
            Assert.Equal(1920.0, fillPlacement.ImageDrawWidth, 1);
            Assert.Equal(1920.0, fillPlacement.ImageDrawHeight, 1);
            Assert.Equal(-420.0, fillPlacement.ImageDrawY, 1);

            // Fit モード: 長辺に収めて中央配置
            var fitPlacement = WallpaperCropCalculator.ComputeImagePlacement(monitor, 1000, 1000, WallpaperFitMode.Fit);
            Assert.Equal(1080.0, fitPlacement.ImageDrawWidth, 1);
            Assert.Equal(1080.0, fitPlacement.ImageDrawHeight, 1);
            Assert.Equal(420.0, fitPlacement.ImageDrawX, 1);

            // Stretch モード: モニター矩形へ完全一致
            var stretchPlacement = WallpaperCropCalculator.ComputeImagePlacement(monitor, 800, 600, WallpaperFitMode.Stretch);
            Assert.Equal(0.0, stretchPlacement.ImageDrawX, 1);
            Assert.Equal(1920.0, stretchPlacement.ImageDrawWidth, 1);
            Assert.Equal(1080.0, stretchPlacement.ImageDrawHeight, 1);

            // ソースクロップ領域が画像範囲内にクランプされること
            var windowRect = new PixelRect(400, 200, 600, 400);
            var (sx, sy, sw, sh) = WallpaperCropCalculator.ComputeSourceRect(monitor, windowRect, 1920, 1080, WallpaperFitMode.Fill);
            Assert.InRange(sx, 0, 1919);
            Assert.InRange(sy, 0, 1079);
            Assert.Equal(600.0, sw, 1);
            Assert.Equal(400.0, sh, 1);

            // Tile モード: 負の相対位置でも折り返し座標が正規化されること
            var (tx, ty, tw, th) = WallpaperCropCalculator.ComputeSourceRect(monitor, new PixelRect(100, 50, 200, 150), 256, 256, WallpaperFitMode.Tile);
            Assert.InRange(tx, 0, 255);
            Assert.InRange(ty, 0, 255);
            Assert.True(tw > 0 && th > 0);
        }

        [Fact]
        public void AdaptiveTintCalculator_DistinguishesDarkLightAndMidLuminanceWallpapers()
        {
            // 暗い壁紙（紺色）
            byte[] darkBgra = CreateSolidBgra(16, 16, b: 36, g: 24, r: 18);
            var darkRes = AdaptiveTintCalculator.AnalyzeBgraPixels(darkBgra, 16, 16);
            Assert.False(darkRes.PreferDarkText);
            Assert.True(darkRes.AverageLuminance < 0.25);

            // 明るい壁紙（淡い白系）
            byte[] lightBgra = CreateSolidBgra(16, 16, b: 235, g: 238, r: 240);
            var lightRes = AdaptiveTintCalculator.AnalyzeBgraPixels(lightBgra, 16, 16);
            Assert.True(lightRes.PreferDarkText);
            Assert.True(lightRes.AverageLuminance > 0.85);

            // 中庸輝度（グレー付近）は視認性補強ブーストが発生すること
            byte[] midBgra = CreateSolidBgra(16, 16, b: 140, g: 140, r: 140);
            var midRes = AdaptiveTintCalculator.AnalyzeBgraPixels(midBgra, 16, 16);
            Assert.True(midRes.RecommendedTintBoost > 0.04);

            // 空配列でも安全にデフォルトを返すこと
            var fallback = AdaptiveTintCalculator.AnalyzeBgraPixels(ReadOnlySpan<byte>.Empty, 0, 0);
            Assert.False(fallback.PreferDarkText);
        }

        [Fact]
        public void FrostBackdropService_FastBoxBlurHandlesNormalAndEdgeBuffersSafely()
        {
            // 境界サイズ・空バッファで例外を投げないこと
            FrostBackdropService.ApplyFastBoxBlurInPlace(Array.Empty<byte>(), 0, 0, 4, 2);
            FrostBackdropService.ApplyFastBoxBlurInPlace(new byte[4], 1, 1, 4, 2);

            // 左右2色の画像がぼかし後に中央で平滑化されること
            const int w = 16;
            const int h = 8;
            byte[] bgra = new byte[w * h * 4];
            for (int y = 0; y < h; y++)
            {
                for (int x = 0; x < w; x++)
                {
                    int idx = (y * w + x) * 4;
                    byte val = x < w / 2 ? (byte)0 : (byte)240;
                    bgra[idx] = val;
                    bgra[idx + 1] = val;
                    bgra[idx + 2] = val;
                    bgra[idx + 3] = 255;
                }
            }

            FrostBackdropService.ApplyFastBoxBlurInPlace(bgra, w, h, radius: 2, passes: 2);
            int midIdx = (4 * w + 8) * 4;
            Assert.InRange(bgra[midIdx], 60, 210);
            Assert.Equal(255, bgra[midIdx + 3]);
        }

        [Fact]
        public void FrostBackdropService_TryGetCachedSnapshot_IsNonBlockingAndCompletesInBackground()
        {
            using var service = new FrostBackdropService();
            using var completed = new System.Threading.ManualResetEventSlim(false);
            service.BackdropChanged += () => completed.Set();

            // 初回呼び出しはバックグラウンド生成を開始し、UI スレッドを止めず即座に false を返すこと
            var sw = System.Diagnostics.Stopwatch.StartNew();
            bool hit = service.TryGetCachedSnapshot(out _);
            sw.Stop();

            Assert.False(hit);
            Assert.True(sw.ElapsedMilliseconds < 200, $"初回取得が同期ブロックしました: {sw.ElapsedMilliseconds}ms");

            // バックグラウンドでスナップショットが完成し、次回はキャッシュヒットすること
            Assert.True(completed.Wait(TimeSpan.FromSeconds(10)), "バックグラウンド生成がタイムアウトしました");
            Assert.True(service.TryGetCachedSnapshot(out var snapshot));
            Assert.Equal(FrostBackdropService.BackdropWidth, snapshot.Width);
            Assert.Equal(FrostBackdropService.BackdropHeight, snapshot.Height);
            Assert.Equal(snapshot.Width * snapshot.Height * 4, snapshot.BgraPixels.Length);
        }

        private static byte[] CreateSolidBgra(int w, int h, byte b, byte g, byte r)
        {
            byte[] data = new byte[w * h * 4];
            for (int i = 0; i < data.Length; i += 4)
            {
                data[i] = b;
                data[i + 1] = g;
                data[i + 2] = r;
                data[i + 3] = 255;
            }
            return data;
        }
    }
}
