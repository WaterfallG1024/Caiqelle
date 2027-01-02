using System;

namespace Caiqelle.Services.Rendering
{
    /// <summary>
    /// 壁紙表示モード（IDesktopWallpaper の DESKTOP_WALLPAPER_POSITION に対応）
    /// </summary>
    public enum WallpaperFitMode
    {
        Center = 0,
        Tile = 1,
        Stretch = 2,
        Fit = 3,
        Fill = 4,
        Span = 5
    }

    /// <summary>
    /// 整数矩形（物理ピクセル表現）
    /// </summary>
    public readonly record struct PixelRect(int Left, int Top, int Width, int Height)
    {
        public int Right => Left + Width;
        public int Bottom => Top + Height;
    }

    /// <summary>
    /// 壁紙画像空間上の配置矩形とタイル判定
    /// </summary>
    public readonly record struct WallpaperPlacementRect(
        double ImageDrawX,
        double ImageDrawY,
        double ImageDrawWidth,
        double ImageDrawHeight,
        bool IsTiled);

    /// <summary>
    /// モニター矩形・壁紙サイズ・表示モードから配置および対象領域クロップ座標を算出する純粋ロジック
    /// </summary>
    public static class WallpaperCropCalculator
    {
        /// <summary>
        /// 壁紙画像が基準領域（モニター矩形または仮想スクリーン全体）にどのように描画されるかを計算する
        /// </summary>
        public static WallpaperPlacementRect ComputeImagePlacement(
            PixelRect targetBounds,
            int imageWidth,
            int imageHeight,
            WallpaperFitMode mode)
        {
            if (imageWidth <= 0 || imageHeight <= 0 || targetBounds.Width <= 0 || targetBounds.Height <= 0)
            {
                return new WallpaperPlacementRect(
                    targetBounds.Left,
                    targetBounds.Top,
                    Math.Max(1, targetBounds.Width),
                    Math.Max(1, targetBounds.Height),
                    false);
            }

            double tw = targetBounds.Width;
            double th = targetBounds.Height;
            double iw = imageWidth;
            double ih = imageHeight;

            switch (mode)
            {
                case WallpaperFitMode.Stretch:
                    return new WallpaperPlacementRect(targetBounds.Left, targetBounds.Top, tw, th, false);

                case WallpaperFitMode.Center:
                {
                    double x = targetBounds.Left + (tw - iw) * 0.5;
                    double y = targetBounds.Top + (th - ih) * 0.5;
                    return new WallpaperPlacementRect(x, y, iw, ih, false);
                }

                case WallpaperFitMode.Tile:
                    return new WallpaperPlacementRect(targetBounds.Left, targetBounds.Top, iw, ih, true);

                case WallpaperFitMode.Fit:
                {
                    double scale = Math.Min(tw / iw, th / ih);
                    double drawW = iw * scale;
                    double drawH = ih * scale;
                    double x = targetBounds.Left + (tw - drawW) * 0.5;
                    double y = targetBounds.Top + (th - drawH) * 0.5;
                    return new WallpaperPlacementRect(x, y, drawW, drawH, false);
                }

                case WallpaperFitMode.Span:
                case WallpaperFitMode.Fill:
                default:
                {
                    double scale = Math.Max(tw / iw, th / ih);
                    double drawW = iw * scale;
                    double drawH = ih * scale;
                    double x = targetBounds.Left + (tw - drawW) * 0.5;
                    double y = targetBounds.Top + (th - drawH) * 0.5;
                    return new WallpaperPlacementRect(x, y, drawW, drawH, false);
                }
            }
        }

        /// <summary>
        /// ウィンドウの物理スクリーン矩形に対応する壁紙ソース画像上の切り出し矩形を計算する
        /// </summary>
        public static (double SrcX, double SrcY, double SrcW, double SrcH) ComputeSourceRect(
            PixelRect targetBounds,
            PixelRect windowPhysicalRect,
            int imageWidth,
            int imageHeight,
            WallpaperFitMode mode)
        {
            var placement = ComputeImagePlacement(targetBounds, imageWidth, imageHeight, mode);

            if (placement.IsTiled)
            {
                double relX = ((windowPhysicalRect.Left - targetBounds.Left) % imageWidth + imageWidth) % imageWidth;
                double relY = ((windowPhysicalRect.Top - targetBounds.Top) % imageHeight + imageHeight) % imageHeight;
                double w = Math.Min(imageWidth - relX, Math.Max(1, windowPhysicalRect.Width));
                double h = Math.Min(imageHeight - relY, Math.Max(1, windowPhysicalRect.Height));
                return (relX, relY, Math.Max(1, w), Math.Max(1, h));
            }

            double scaleX = imageWidth / Math.Max(1.0, placement.ImageDrawWidth);
            double scaleY = imageHeight / Math.Max(1.0, placement.ImageDrawHeight);

            double srcLeft = (windowPhysicalRect.Left - placement.ImageDrawX) * scaleX;
            double srcTop = (windowPhysicalRect.Top - placement.ImageDrawY) * scaleY;
            double srcRight = (windowPhysicalRect.Right - placement.ImageDrawX) * scaleX;
            double srcBottom = (windowPhysicalRect.Bottom - placement.ImageDrawY) * scaleY;

            double clampedLeft = Math.Clamp(srcLeft, 0.0, Math.Max(0.0, imageWidth - 1));
            double clampedTop = Math.Clamp(srcTop, 0.0, Math.Max(0.0, imageHeight - 1));
            double clampedRight = Math.Clamp(srcRight, clampedLeft + 1.0, imageWidth);
            double clampedBottom = Math.Clamp(srcBottom, clampedTop + 1.0, imageHeight);

            return (clampedLeft, clampedTop, clampedRight - clampedLeft, clampedBottom - clampedTop);
        }
    }
}
