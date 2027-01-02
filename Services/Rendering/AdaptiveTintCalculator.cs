using System;
using Windows.UI;

namespace Caiqelle.Services.Rendering
{
    /// <summary>
    /// 壁紙輝度に基づくフロストガラスの適応ティント計算結果
    /// </summary>
    public readonly record struct AdaptiveTintResult(
        double AverageLuminance,
        Color DominantColor,
        bool PreferDarkText,
        Color RecommendedTintColor,
        double RecommendedTintBoost);

    /// <summary>
    /// 壁紙領域の BGRA8 ピクセルから平均輝度・代表色・適応ティントを算出する純粋計算クラス
    /// </summary>
    public static class AdaptiveTintCalculator
    {
        public static AdaptiveTintResult AnalyzeBgraPixels(ReadOnlySpan<byte> bgraBytes, int width, int height)
        {
            if (bgraBytes.Length < 4 || width <= 0 || height <= 0)
            {
                return CreateDefaultDark();
            }

            int totalPixels = Math.Min(width * height, bgraBytes.Length / 4);
            // 最大約 256 サンプルへ間引いて O(1) 近傍で高速解析
            int stridePixels = Math.Max(1, totalPixels / 256);

            double sumR = 0, sumG = 0, sumB = 0;
            int count = 0;

            for (int p = 0; p < totalPixels; p += stridePixels)
            {
                int offset = p * 4;
                byte b = bgraBytes[offset];
                byte g = bgraBytes[offset + 1];
                byte r = bgraBytes[offset + 2];
                sumR += r;
                sumG += g;
                sumB += b;
                count++;
            }

            if (count == 0)
            {
                return CreateDefaultDark();
            }

            byte avgR = (byte)Math.Clamp(sumR / count, 0, 255);
            byte avgG = (byte)Math.Clamp(sumG / count, 0, 255);
            byte avgB = (byte)Math.Clamp(sumB / count, 0, 255);

            // BT.709 相対輝度（0.0〜1.0）
            double lum = (0.2126 * avgR + 0.7152 * avgG + 0.0722 * avgB) / 255.0;
            bool preferDarkText = lum >= 0.64;

            // 明るい壁紙では淡い白ティントで可読性を保ち、暗い壁紙では深みのある暗色ティントを適用
            Color tintColor = preferDarkText
                ? Color.FromArgb(255, (byte)Math.Min(255, avgR * 0.35 + 165), (byte)Math.Min(255, avgG * 0.35 + 165), (byte)Math.Min(255, avgB * 0.35 + 165))
                : Color.FromArgb(255, (byte)(avgR * 0.25 + 10), (byte)(avgG * 0.25 + 12), (byte)(avgB * 0.25 + 18));

            // 輝度が中庸（0.45〜0.65）のときは視認性維持のためティント濃度をわずかに補強
            double midBoost = Math.Max(0.0, 1.0 - Math.Abs(lum - 0.55) / 0.20) * 0.08;

            return new AdaptiveTintResult(
                AverageLuminance: lum,
                DominantColor: Color.FromArgb(255, avgR, avgG, avgB),
                PreferDarkText: preferDarkText,
                RecommendedTintColor: tintColor,
                RecommendedTintBoost: midBoost);
        }

        public static AdaptiveTintResult CreateDefaultDark() => new(
            AverageLuminance: 0.15,
            DominantColor: Color.FromArgb(255, 28, 32, 46),
            PreferDarkText: false,
            RecommendedTintColor: Color.FromArgb(255, 18, 22, 32),
            RecommendedTintBoost: 0.0);
    }
}
