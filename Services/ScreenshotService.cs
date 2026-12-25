using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Imaging;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading.Tasks;
using Microsoft.UI.Xaml.Media.Imaging;
using Windows.Graphics.Imaging;
using System.Runtime.InteropServices.WindowsRuntime;

namespace Caiqelle.Services
{
    public class ScreenshotService : IDisposable
    {
        [DllImport("user32.dll")]
        private static extern int GetSystemMetrics(int nIndex);

        [DllImport("user32.dll")]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool EnumDisplayMonitors(IntPtr hdc, IntPtr lprcClip, MonitorEnumProc lpfnEnum, IntPtr dwData);

        [DllImport("user32.dll", CharSet = CharSet.Auto)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool GetMonitorInfo(IntPtr hMonitor, ref MONITORINFO lpmi);

        private delegate bool MonitorEnumProc(IntPtr hMonitor, IntPtr hdcMonitor, ref RECT lprcMonitor, IntPtr dwData);

        [StructLayout(LayoutKind.Sequential)]
        private struct RECT
        {
            public int Left;
            public int Top;
            public int Right;
            public int Bottom;
        }

        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Auto)]
        private struct MONITORINFO
        {
            public int cbSize;
            public RECT rcMonitor;
            public RECT rcWork;
            public uint dwFlags;
        }

        [DllImport("gdi32.dll")]
        private static extern bool BitBlt(IntPtr hdcDest, int nXDest, int nYDest, int nWidth, int nHeight, IntPtr hdcSrc, int nXSrc, int nYSrc, uint dwRop);

        [DllImport("gdi32.dll")]
        private static extern IntPtr CreateDC(string lpszDriver, string lpszDevice, string lpszOutput, IntPtr lpInitData);

        [DllImport("gdi32.dll")]
        private static extern bool DeleteDC(IntPtr hdc);

        [DllImport("gdi32.dll")]
        private static extern IntPtr CreateCompatibleDC(IntPtr hdc);

        [DllImport("gdi32.dll")]
        private static extern IntPtr SelectObject(IntPtr hdc, IntPtr h);

        [DllImport("gdi32.dll")]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool DeleteObject(IntPtr ho);

        [DllImport("gdi32.dll")]
        private static extern IntPtr CreateDIBSection(IntPtr hdc, ref BITMAPINFO pbmi, uint usage, out IntPtr ppvBits, IntPtr hSection, uint offset);

        [StructLayout(LayoutKind.Sequential)]
        private struct BITMAPINFOHEADER
        {
            public uint biSize;
            public int biWidth;
            public int biHeight;
            public ushort biPlanes;
            public ushort biBitCount;
            public uint biCompression;
            public uint biSizeImage;
            public int biXPelsPerMeter;
            public int biYPelsPerMeter;
            public uint biClrUsed;
            public uint biClrImportant;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct BITMAPINFO
        {
            public BITMAPINFOHEADER bmiHeader;
            public uint bmiColors;
        }

        [ComImport]
        [Guid("5B0D3235-4DBA-4D44-865E-8F1D0E4FD04D")]
        [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        private unsafe interface IMemoryBufferByteAccess
        {
            void GetBuffer(out byte* buffer, out uint capacity);
        }

        private const int SM_XVIRTUALSCREEN = 76;
        private const int SM_YVIRTUALSCREEN = 77;
        private const int SM_CXVIRTUALSCREEN = 78;
        private const int SM_CYVIRTUALSCREEN = 79;
        
        private const uint SRCCOPY = 0x00CC0020;
        private const uint CAPTUREBLT = 0x40000000;

        private SoftwareBitmap? _fullScreenReusableBitmap;
        private readonly object _fullScreenLock = new();
        private readonly System.Threading.SemaphoreSlim _fullScreenSemaphore = new(1, 1);
        private int _disposedState = 0;

        public Rectangle GetVirtualScreenBounds()
        {
            return new Rectangle(
                GetSystemMetrics(SM_XVIRTUALSCREEN),
                GetSystemMetrics(SM_YVIRTUALSCREEN),
                GetSystemMetrics(SM_CXVIRTUALSCREEN),
                GetSystemMetrics(SM_CYVIRTUALSCREEN)
            );
        }

        /// <summary>
        /// 各モニターの仮想スクリーン基準での相対矩形一覧を取得する
        /// </summary>
        public Rectangle[] GetMonitorBoundsRelativeToVirtualScreen(Rectangle virtualBounds)
        {
            var list = new List<Rectangle>();
            try
            {
                EnumDisplayMonitors(IntPtr.Zero, IntPtr.Zero, (IntPtr hMon, IntPtr _, ref RECT _, IntPtr _) =>
                {
                    var mi = new MONITORINFO { cbSize = Marshal.SizeOf<MONITORINFO>() };
                    if (GetMonitorInfo(hMon, ref mi))
                    {
                        int x = mi.rcMonitor.Left - virtualBounds.X;
                        int y = mi.rcMonitor.Top - virtualBounds.Y;
                        int w = mi.rcMonitor.Right - mi.rcMonitor.Left;
                        int h = mi.rcMonitor.Bottom - mi.rcMonitor.Top;
                        if (w > 0 && h > 0)
                        {
                            list.Add(new Rectangle(x, y, w, h));
                        }
                    }
                    return true;
                }, IntPtr.Zero);
            }
            catch { }

            return list
                .OrderBy(r => r.X)
                .ThenBy(r => r.Y)
                .ToArray();
        }

        /// <summary>
        /// 仮想スクリーン全体のJPEG画像から、指定したモニター領域を切り出してJPEGバイト列を返す
        /// </summary>
        public byte[] CropJpegBytes(byte[] fullJpegBytes, Rectangle virtualBounds, Rectangle monitorRelativeBounds, long quality = 90L)
        {
            if (fullJpegBytes == null || fullJpegBytes.Length == 0 || virtualBounds.Width <= 0 || virtualBounds.Height <= 0)
                return fullJpegBytes ?? Array.Empty<byte>();

            try
            {
                using var ms = new MemoryStream(fullJpegBytes);
                using var srcBmp = new Bitmap(ms);

                double scaleX = (double)srcBmp.Width / virtualBounds.Width;
                double scaleY = (double)srcBmp.Height / virtualBounds.Height;

                int x = Math.Clamp((int)Math.Round(monitorRelativeBounds.X * scaleX), 0, Math.Max(0, srcBmp.Width - 1));
                int y = Math.Clamp((int)Math.Round(monitorRelativeBounds.Y * scaleY), 0, Math.Max(0, srcBmp.Height - 1));
                int w = Math.Clamp((int)Math.Round(monitorRelativeBounds.Width * scaleX), 1, srcBmp.Width - x);
                int h = Math.Clamp((int)Math.Round(monitorRelativeBounds.Height * scaleY), 1, srcBmp.Height - y);

                using var cropped = srcBmp.Clone(new Rectangle(x, y, w, h), PixelFormat.Format32bppArgb);
                return SaveJpeg(cropped, Math.Clamp(quality, 1L, 100L));
            }
            catch
            {
                return fullJpegBytes;
            }
        }

        /// <summary>
        /// 仮想スクリーン全体を BitBlt で再利用バッファへ取り込む（GPU 転送を行わないためクイックアクセス表示前の待ち時間を最小化できる）
        /// </summary>
        public async Task<Rectangle?> CaptureFullScreenToBufferAsync()
        {
            if (System.Threading.Volatile.Read(ref _disposedState) != 0) return null;
            var bounds = GetVirtualScreenBounds();
            if (bounds.Width <= 0 || bounds.Height <= 0) return null;

            await _fullScreenSemaphore.WaitAsync();
            try
            {
                if (System.Threading.Volatile.Read(ref _disposedState) != 0) return null;
                var softwareBitmap = await Task.Run(() =>
                {
                    lock (_fullScreenLock)
                    {
                        if (_fullScreenReusableBitmap != null &&
                            (_fullScreenReusableBitmap.PixelWidth != bounds.Width || _fullScreenReusableBitmap.PixelHeight != bounds.Height))
                        {
                            _fullScreenReusableBitmap.Dispose();
                            _fullScreenReusableBitmap = null;
                        }
                        _fullScreenReusableBitmap = CaptureBoundsToSoftwareBitmap(bounds, _fullScreenReusableBitmap);
                        return _fullScreenReusableBitmap;
                    }
                });
                return softwareBitmap != null ? bounds : null;
            }
            finally
            {
                _fullScreenSemaphore.Release();
                TryDisposeFullScreenReusableBitmapIfDisposed();
            }
        }

        /// <summary>
        /// 直前に CaptureFullScreenToBufferAsync で取り込んだバッファから SoftwareBitmapSource を生成する
        /// </summary>
        public async Task<SoftwareBitmapSource?> CreateSourceFromReusableFullScreenAsync()
        {
            if (System.Threading.Volatile.Read(ref _disposedState) != 0) return null;

            await _fullScreenSemaphore.WaitAsync();
            try
            {
                if (System.Threading.Volatile.Read(ref _disposedState) != 0) return null;
                SoftwareBitmap? softwareBitmap;
                lock (_fullScreenLock)
                {
                    softwareBitmap = _fullScreenReusableBitmap;
                }
                if (softwareBitmap == null) return null;

                var source = new SoftwareBitmapSource();
                await source.SetBitmapAsync(softwareBitmap);
                return source;
            }
            finally
            {
                _fullScreenSemaphore.Release();
                TryDisposeFullScreenReusableBitmapIfDisposed();
            }
        }

        public async Task<SoftwareBitmapSource?> CaptureFullScreenAsync()
        {
            if (System.Threading.Volatile.Read(ref _disposedState) != 0) return null;
            var bounds = GetVirtualScreenBounds();
            if (bounds.Width <= 0 || bounds.Height <= 0) return null;

            await _fullScreenSemaphore.WaitAsync();
            try
            {
                if (System.Threading.Volatile.Read(ref _disposedState) != 0) return null;
                // BitBlt と SoftwareBitmap への直接転送をバックグラウンドスレッドで実行し、同解像度ならバッファを再利用
                var softwareBitmap = await Task.Run(() =>
                {
                    lock (_fullScreenLock)
                    {
                        if (_fullScreenReusableBitmap != null &&
                            (_fullScreenReusableBitmap.PixelWidth != bounds.Width || _fullScreenReusableBitmap.PixelHeight != bounds.Height))
                        {
                            _fullScreenReusableBitmap.Dispose();
                            _fullScreenReusableBitmap = null;
                        }
                        _fullScreenReusableBitmap = CaptureBoundsToSoftwareBitmap(bounds, _fullScreenReusableBitmap);
                        return _fullScreenReusableBitmap;
                    }
                });
                if (softwareBitmap == null) return null;

                var source = new SoftwareBitmapSource();
                await source.SetBitmapAsync(softwareBitmap);
                return source;
            }
            finally
            {
                _fullScreenSemaphore.Release();
                TryDisposeFullScreenReusableBitmapIfDisposed();
            }
        }

        /// <summary>
        /// 直前に CaptureFullScreenAsync で取得したフリーズ済み全画面バッファから指定領域を切り出し、PNG/JPEG バイト列へエンコードする
        /// （オーバーレイ閉鎖後の再 BitBlt による動画フレームズレ・残像・Alpha 欠落を防止）
        /// </summary>
        public async Task<byte[]> CropReusableFullScreenToBytesAsync(Rectangle relativeRegion)
        {
            if (System.Threading.Volatile.Read(ref _disposedState) != 0) return Array.Empty<byte>();
            if (relativeRegion.Width <= 0 || relativeRegion.Height <= 0) return Array.Empty<byte>();

            var settings = Microsoft.Extensions.DependencyInjection.ServiceProviderServiceExtensions.GetRequiredService<SettingsManager>(((App)Microsoft.UI.Xaml.Application.Current).Services);
            string format = settings.ImageFormat;
            int jpegQuality = settings.JpegQuality;

            await _fullScreenSemaphore.WaitAsync();
            try
            {
                if (System.Threading.Volatile.Read(ref _disposedState) != 0) return Array.Empty<byte>();

                return await Task.Run(() =>
                {
                    lock (_fullScreenLock)
                    {
                        if (_fullScreenReusableBitmap == null) return Array.Empty<byte>();

                        int fullW = _fullScreenReusableBitmap.PixelWidth;
                        int fullH = _fullScreenReusableBitmap.PixelHeight;
                        if (fullW <= 0 || fullH <= 0) return Array.Empty<byte>();

                        int x = Math.Clamp(relativeRegion.X, 0, fullW - 1);
                        int y = Math.Clamp(relativeRegion.Y, 0, fullH - 1);
                        int w = Math.Clamp(relativeRegion.Width, 1, fullW - x);
                        int h = Math.Clamp(relativeRegion.Height, 1, fullH - y);

                        return CropSoftwareBitmapToBytes(_fullScreenReusableBitmap, new Rectangle(x, y, w, h), format, jpegQuality);
                    }
                });
            }
            finally
            {
                _fullScreenSemaphore.Release();
                TryDisposeFullScreenReusableBitmapIfDisposed();
            }
        }

        private unsafe byte[] CropSoftwareBitmapToBytes(SoftwareBitmap source, Rectangle region, string format, int jpegQuality)
        {
            using var bitmap = new Bitmap(region.Width, region.Height, PixelFormat.Format32bppRgb);
            var dstRect = new Rectangle(0, 0, region.Width, region.Height);
            var dstData = bitmap.LockBits(dstRect, ImageLockMode.WriteOnly, PixelFormat.Format32bppRgb);
            try
            {
                using var buffer = source.LockBuffer(BitmapBufferAccessMode.Read);
                using var reference = buffer.CreateReference();
                var byteAccess = WinRT.CastExtensions.As<IMemoryBufferByteAccess>(reference);
                byteAccess.GetBuffer(out byte* srcPtr, out uint capacity);

                var plane = buffer.GetPlaneDescription(0);
                int copyBytes = region.Width * 4;
                long maxReadEnd = (long)plane.StartIndex
                    + (long)(region.Y + region.Height - 1) * plane.Stride
                    + (long)(region.X + region.Width) * 4;
                if (srcPtr == null || plane.StartIndex < 0 || plane.Stride < copyBytes || dstData.Stride < copyBytes || maxReadEnd > capacity)
                {
                    return Array.Empty<byte>();
                }

                byte* srcBase = srcPtr + plane.StartIndex;
                byte* dstBase = (byte*)dstData.Scan0.ToPointer();

                for (int row = 0; row < region.Height; row++)
                {
                    byte* s = srcBase + (long)(region.Y + row) * plane.Stride + (long)region.X * 4;
                    byte* d = dstBase + (long)row * dstData.Stride;
                    Buffer.MemoryCopy(s, d, copyBytes, copyBytes);
                }
            }
            finally
            {
                bitmap.UnlockBits(dstData);
            }

            if (format == "JPEG")
            {
                return SaveJpeg(bitmap, jpegQuality);
            }

            using var ms = new MemoryStream();
            bitmap.Save(ms, ImageFormat.Png);
            return ms.ToArray();
        }

        /// <summary>
        /// 指定領域をゼロエンコードで SoftwareBitmap へ直接キャプチャする（reuseBitmap 指定時は再利用してGC負荷を削減）
        /// </summary>
        public SoftwareBitmap? CaptureRegionToSoftwareBitmap(Rectangle bounds, SoftwareBitmap? reuseBitmap = null)
        {
            if (bounds.Width <= 0 || bounds.Height <= 0) return null;
            return CaptureBoundsToSoftwareBitmap(bounds, reuseBitmap);
        }

        private static unsafe SoftwareBitmap? CaptureBoundsToSoftwareBitmap(Rectangle bounds, SoftwareBitmap? reuseBitmap = null)
        {
            IntPtr hdcScreen = IntPtr.Zero;
            IntPtr hdcMem = IntPtr.Zero;
            IntPtr hBitmap = IntPtr.Zero;
            IntPtr hOldBitmap = IntPtr.Zero;

            try
            {
                hdcScreen = CreateDC("DISPLAY", null!, null!, IntPtr.Zero);
                if (hdcScreen == IntPtr.Zero) return null;

                hdcMem = CreateCompatibleDC(hdcScreen);
                if (hdcMem == IntPtr.Zero) return null;

                var bmi = new BITMAPINFO
                {
                    bmiHeader = new BITMAPINFOHEADER
                    {
                        biSize = (uint)Marshal.SizeOf<BITMAPINFOHEADER>(),
                        biWidth = bounds.Width,
                        biHeight = -bounds.Height, // トップダウン DIB
                        biPlanes = 1,
                        biBitCount = 32,
                        biCompression = 0 // BI_RGB
                    }
                };

                hBitmap = CreateDIBSection(hdcScreen, ref bmi, 0, out IntPtr pBits, IntPtr.Zero, 0);
                if (hBitmap == IntPtr.Zero || pBits == IntPtr.Zero) return null;

                hOldBitmap = SelectObject(hdcMem, hBitmap);
                bool bitBltOk = BitBlt(hdcMem, 0, 0, bounds.Width, bounds.Height, hdcScreen, bounds.X, bounds.Y, SRCCOPY | CAPTUREBLT);
                SelectObject(hdcMem, hOldBitmap);
                hOldBitmap = IntPtr.Zero;
                if (!bitBltOk) return null;

                var softwareBitmap = (reuseBitmap != null && reuseBitmap.PixelWidth == bounds.Width && reuseBitmap.PixelHeight == bounds.Height)
                    ? reuseBitmap
                    : new SoftwareBitmap(BitmapPixelFormat.Bgra8, bounds.Width, bounds.Height, BitmapAlphaMode.Premultiplied);
                using (var buffer = softwareBitmap.LockBuffer(BitmapBufferAccessMode.Write))
                using (var reference = buffer.CreateReference())
                {
                    var byteAccess = WinRT.CastExtensions.As<IMemoryBufferByteAccess>(reference);
                    byteAccess.GetBuffer(out byte* destPtr, out uint capacity);

                    var plane = buffer.GetPlaneDescription(0);
                    int srcStride = bounds.Width * 4;
                    byte* srcPtr = (byte*)pBits.ToPointer();
                    byte* dstBase = destPtr + plane.StartIndex;

                    int width = bounds.Width;
                    int height = bounds.Height;
                    int dstStride = plane.Stride;
                    IntPtr srcBasePtr = pBits;
                    IntPtr dstBasePtr = (IntPtr)dstBase;

                    // BitBlt 出力は Alpha=0 になる場合があるため、SIMD (Vector<uint>) ＋行並列で高速に全ピクセルの Alpha を 0xFF に強制する
                    int vecSize = System.Numerics.Vector<uint>.Count;
                    var alphaMaskVec = new System.Numerics.Vector<uint>(0xFF000000u);
                    var parallelOptions = new ParallelOptions { MaxDegreeOfParallelism = Math.Clamp(Environment.ProcessorCount / 2, 2, 4) };
                    Parallel.For(0, height, parallelOptions, y =>
                    {
                        uint* s = (uint*)((byte*)srcBasePtr + (long)y * srcStride);
                        uint* d = (uint*)((byte*)dstBasePtr + (long)y * dstStride);
                        int x = 0;
                        if (System.Numerics.Vector.IsHardwareAccelerated)
                        {
                            int vecLimit = width - vecSize;
                            for (; x <= vecLimit; x += vecSize)
                            {
                                var v = System.Runtime.CompilerServices.Unsafe.ReadUnaligned<System.Numerics.Vector<uint>>(s + x);
                                System.Runtime.CompilerServices.Unsafe.WriteUnaligned(d + x, v | alphaMaskVec);
                            }
                        }
                        for (; x < width; x++)
                        {
                            d[x] = s[x] | 0xFF000000u;
                        }
                    });
                }

                return softwareBitmap;
            }
            finally
            {
                if (hOldBitmap != IntPtr.Zero && hdcMem != IntPtr.Zero) SelectObject(hdcMem, hOldBitmap);
                if (hBitmap != IntPtr.Zero) DeleteObject(hBitmap);
                if (hdcMem != IntPtr.Zero) DeleteDC(hdcMem);
                if (hdcScreen != IntPtr.Zero) DeleteDC(hdcScreen);
            }
        }

        public Task<byte[]> CaptureRegionToBytesAsync(Rectangle bounds)
        {
            if (bounds.Width <= 0 || bounds.Height <= 0) return Task.FromResult(Array.Empty<byte>());

            var settings = Microsoft.Extensions.DependencyInjection.ServiceProviderServiceExtensions.GetRequiredService<SettingsManager>(((App)Microsoft.UI.Xaml.Application.Current).Services);
            string format = settings.ImageFormat;
            int jpegQuality = settings.JpegQuality;

            // BitBlt と画像エンコードをバックグラウンドスレッドで実行し、UIスレッドのブロックを防ぐ
            // GDI の BitBlt はハードウェアアクセラレーション領域（YouTube 動画等）で Alpha=0 を返す場合があるため、
            // Alpha チャンネルを持たない Format32bppRgb で受け取り、PNG 透明化・クリップボード消失を防止する
            return Task.Run(() =>
            {
                using Bitmap bitmap = new Bitmap(bounds.Width, bounds.Height, PixelFormat.Format32bppRgb);
                using Graphics graphics = Graphics.FromImage(bitmap);

                IntPtr hdcDest = IntPtr.Zero;
                IntPtr hdcSrc = IntPtr.Zero;
                bool bitBltOk = false;
                try
                {
                    hdcDest = graphics.GetHdc();
                    hdcSrc = CreateDC("DISPLAY", null!, null!, IntPtr.Zero);
                    if (hdcSrc != IntPtr.Zero)
                    {
                        bitBltOk = BitBlt(hdcDest, 0, 0, bounds.Width, bounds.Height, hdcSrc, bounds.X, bounds.Y, SRCCOPY | CAPTUREBLT);
                    }
                }
                finally
                {
                    if (hdcSrc != IntPtr.Zero) DeleteDC(hdcSrc);
                    if (hdcDest != IntPtr.Zero) graphics.ReleaseHdc(hdcDest);
                }

                if (!bitBltOk) return Array.Empty<byte>();
                if (format == "JPEG")
                {
                    return SaveJpeg(bitmap, jpegQuality);
                }

                using MemoryStream ms = new MemoryStream();
                bitmap.Save(ms, ImageFormat.Png);
                return ms.ToArray();
            });
        }

        public byte[] CaptureRegionToJpegBytes(Rectangle bounds, int targetHeight, long quality = 75L)
        {
            if (bounds.Width <= 0 || bounds.Height <= 0) return Array.Empty<byte>();

            using Bitmap bitmap = new Bitmap(bounds.Width, bounds.Height, PixelFormat.Format32bppRgb);
            using Graphics graphics = Graphics.FromImage(bitmap);
            
            IntPtr hdcDest = IntPtr.Zero;
            IntPtr hdcSrc = IntPtr.Zero;
            bool bitBltOk = false;
            try
            {
                hdcDest = graphics.GetHdc();
                hdcSrc = CreateDC("DISPLAY", null!, null!, IntPtr.Zero);
                if (hdcSrc != IntPtr.Zero)
                {
                    bitBltOk = BitBlt(hdcDest, 0, 0, bounds.Width, bounds.Height, hdcSrc, bounds.X, bounds.Y, SRCCOPY);
                }
            }
            finally
            {
                if (hdcSrc != IntPtr.Zero) DeleteDC(hdcSrc);
                if (hdcDest != IntPtr.Zero) graphics.ReleaseHdc(hdcDest);
            }
            if (!bitBltOk) return Array.Empty<byte>();

            int currentHeight = bounds.Height;
            long qualityParam = Math.Clamp(quality, 1L, 100L);

            if (targetHeight > 0 && targetHeight < currentHeight)
            {
                int targetWidth = Math.Max(1, (int)((double)bounds.Width / bounds.Height * targetHeight));
                using Bitmap resized = new Bitmap(targetWidth, targetHeight, PixelFormat.Format32bppRgb);
                using Graphics g = Graphics.FromImage(resized);
                g.CompositingMode = System.Drawing.Drawing2D.CompositingMode.SourceCopy;
                g.InterpolationMode = System.Drawing.Drawing2D.InterpolationMode.Bilinear;
                g.DrawImage(bitmap, 0, 0, targetWidth, targetHeight);
                
                return SaveJpeg(resized, qualityParam);
            }
            else
            {
                return SaveJpeg(bitmap, qualityParam);
            }
        }

        public const int RewindTileCols = 4;
        public const int RewindTileRows = 4;
        public const int RewindTileCount = RewindTileCols * RewindTileRows;

        private static readonly ImageCodecInfo? _jpegEncoder =
            ImageCodecInfo.GetImageEncoders().FirstOrDefault(c => c.FormatID == ImageFormat.Jpeg.Guid);

        /// <summary>
        /// フレーム解像度・比率に応じて16分割(4x4)のタイル矩形を動的に算出する（端数隙間なし）
        /// </summary>
        public static Rectangle GetTileRect(int tileIndex, int frameWidth, int frameHeight)
        {
            int col = tileIndex % RewindTileCols;
            int row = tileIndex / RewindTileCols;
            int x0 = (col * frameWidth) / RewindTileCols;
            int x1 = ((col + 1) * frameWidth) / RewindTileCols;
            int y0 = (row * frameHeight) / RewindTileRows;
            int y1 = ((row + 1) * frameHeight) / RewindTileRows;
            return new Rectangle(x0, y0, x1 - x0, y1 - y0);
        }

        /// <summary>
        /// 画面を16分割して直前フレームと比較し、変化したタイルのみ JPEG エンコードして返す
        /// </summary>
        public unsafe byte[]?[] CaptureTiledDiffJpegBytes(
            Rectangle bounds,
            int targetHeight,
            long quality,
            ref byte[]? prevRawPixels,
            ref int prevWidth,
            ref int prevHeight,
            byte[]?[]? prevTiles,
            out int outWidth,
            out int outHeight,
            out int changedTileCount)
        {
            outWidth = 0;
            outHeight = 0;
            changedTileCount = 0;

            if (bounds.Width <= 0 || bounds.Height <= 0) return Array.Empty<byte[]?>();

            using Bitmap bitmap = new Bitmap(bounds.Width, bounds.Height, PixelFormat.Format32bppRgb);
            using (Graphics graphics = Graphics.FromImage(bitmap))
            {
                IntPtr hdcDest = IntPtr.Zero;
                IntPtr hdcSrc = IntPtr.Zero;
                bool bitBltOk = false;
                try
                {
                    hdcDest = graphics.GetHdc();
                    hdcSrc = CreateDC("DISPLAY", null!, null!, IntPtr.Zero);
                    if (hdcSrc != IntPtr.Zero)
                    {
                        bitBltOk = BitBlt(hdcDest, 0, 0, bounds.Width, bounds.Height, hdcSrc, bounds.X, bounds.Y, SRCCOPY);
                    }
                }
                finally
                {
                    if (hdcSrc != IntPtr.Zero) DeleteDC(hdcSrc);
                    if (hdcDest != IntPtr.Zero) graphics.ReleaseHdc(hdcDest);
                }
                if (!bitBltOk) return Array.Empty<byte[]?>();
            }

            long qualityParam = Math.Clamp(quality, 1L, 100L);
            Bitmap? resizedBmp = null;
            Bitmap workingBmp = bitmap;

            try
            {
                if (targetHeight > 0 && targetHeight < bounds.Height)
                {
                    int targetWidth = Math.Max(1, (int)((double)bounds.Width / bounds.Height * targetHeight));
                    resizedBmp = new Bitmap(targetWidth, targetHeight, PixelFormat.Format32bppRgb);
                    using Graphics g = Graphics.FromImage(resizedBmp);
                    g.CompositingMode = System.Drawing.Drawing2D.CompositingMode.SourceCopy;
                    g.InterpolationMode = System.Drawing.Drawing2D.InterpolationMode.Bilinear;
                    g.DrawImage(bitmap, 0, 0, targetWidth, targetHeight);
                    workingBmp = resizedBmp;
                }

                outWidth = workingBmp.Width;
                outHeight = workingBmp.Height;

                var rect = new Rectangle(0, 0, outWidth, outHeight);
                var bmpData = workingBmp.LockBits(rect, ImageLockMode.ReadOnly, PixelFormat.Format32bppRgb);
                int stride = bmpData.Stride;
                int totalBytes = stride * outHeight;

                bool canDiff = prevRawPixels != null
                    && prevTiles != null
                    && prevTiles.Length == RewindTileCount
                    && prevWidth == outWidth
                    && prevHeight == outHeight
                    && prevRawPixels.Length == totalBytes;

                var resultTiles = new byte[]?[RewindTileCount];
                var changedFlags = new bool[RewindTileCount];

                try
                {
                    byte* curBase = (byte*)bmpData.Scan0.ToPointer();

                    if (canDiff)
                    {
                        fixed (byte* prevBase = prevRawPixels)
                        {
                            for (int i = 0; i < RewindTileCount; i++)
                            {
                                var tileRect = GetTileRect(i, outWidth, outHeight);
                                int rowByteOffset = tileRect.X * 4;
                                int rowBytes = tileRect.Width * 4;
                                bool isSame = true;

                                for (int y = tileRect.Y; y < tileRect.Bottom; y++)
                                {
                                    int offset = y * stride + rowByteOffset;
                                    var curSpan = new ReadOnlySpan<byte>(curBase + offset, rowBytes);
                                    var prevSpan = new ReadOnlySpan<byte>(prevBase + offset, rowBytes);
                                    if (!curSpan.SequenceEqual(prevSpan))
                                    {
                                        isSame = false;
                                        break;
                                    }
                                }

                                if (isSame && prevTiles![i] != null)
                                {
                                    resultTiles[i] = prevTiles[i];
                                }
                                else
                                {
                                    changedFlags[i] = true;
                                }
                            }
                        }
                    }
                    else
                    {
                        Array.Fill(changedFlags, true);
                    }

                    // 次回比較用に最新ピクセルを保持（同サイズなら配列を再利用）
                    if (prevRawPixels == null || prevRawPixels.Length != totalBytes)
                    {
                        prevRawPixels = new byte[totalBytes];
                    }
                    fixed (byte* prevDst = prevRawPixels)
                    {
                        Buffer.MemoryCopy(curBase, prevDst, totalBytes, totalBytes);
                    }
                    prevWidth = outWidth;
                    prevHeight = outHeight;
                }
                finally
                {
                    workingBmp.UnlockBits(bmpData);
                }

                // 変化したタイルのみを個別に切り出して JPEG エンコード
                for (int i = 0; i < RewindTileCount; i++)
                {
                    if (!changedFlags[i]) continue;
                    var tileRect = GetTileRect(i, outWidth, outHeight);
                    if (tileRect.Width <= 0 || tileRect.Height <= 0) continue;

                    using var tileBmp = workingBmp.Clone(tileRect, PixelFormat.Format32bppRgb);
                    resultTiles[i] = SaveJpeg(tileBmp, qualityParam);
                    changedTileCount++;
                }

                return resultTiles;
            }
            finally
            {
                resizedBmp?.Dispose();
            }
        }

        /// <summary>
        /// 16分割タイル配列を1枚のJPEG画像データへ合成する
        /// </summary>
        public byte[] ComposeTilesToJpegBytes(byte[]?[] tiles, int width, int height, long quality = 90L)
        {
            if (tiles == null || tiles.Length != RewindTileCount || width <= 0 || height <= 0)
                return Array.Empty<byte>();

            using var canvas = new Bitmap(width, height, PixelFormat.Format32bppRgb);
            using (var g = Graphics.FromImage(canvas))
            {
                g.CompositingMode = System.Drawing.Drawing2D.CompositingMode.SourceCopy;
                g.InterpolationMode = System.Drawing.Drawing2D.InterpolationMode.NearestNeighbor;

                for (int i = 0; i < RewindTileCount; i++)
                {
                    var tileBytes = tiles[i];
                    if (tileBytes == null || tileBytes.Length == 0) continue;

                    var tileRect = GetTileRect(i, width, height);
                    using var ms = new MemoryStream(tileBytes);
                    using var tileImg = Image.FromStream(ms);
                    g.DrawImage(tileImg, tileRect.X, tileRect.Y, tileRect.Width, tileRect.Height);
                }
            }

            return SaveJpeg(canvas, Math.Clamp(quality, 1L, 100L));
        }

        public async Task<byte[]> CaptureRegionToJpegBytesAsync(Rectangle bounds, int targetHeight, long quality = 75L)
        {
            return await Task.Run(() => CaptureRegionToJpegBytes(bounds, targetHeight, quality));
        }

        private byte[] SaveJpeg(Bitmap bmp, long quality)
        {
            if (_jpegEncoder == null)
            {
                using MemoryStream ms = new MemoryStream();
                bmp.Save(ms, ImageFormat.Jpeg);
                return ms.ToArray();
            }

            using var encoderParameters = new EncoderParameters(1);
            using var qualityParameter = new EncoderParameter(System.Drawing.Imaging.Encoder.Quality, quality);
            encoderParameters.Param[0] = qualityParameter;

            using MemoryStream ms2 = new MemoryStream();
            bmp.Save(ms2, _jpegEncoder, encoderParameters);
            return ms2.ToArray();
        }

        private void TryDisposeFullScreenReusableBitmapIfDisposed()
        {
            if (System.Threading.Volatile.Read(ref _disposedState) == 0) return;
            if (_fullScreenSemaphore.Wait(0))
            {
                try
                {
                    lock (_fullScreenLock)
                    {
                        _fullScreenReusableBitmap?.Dispose();
                        _fullScreenReusableBitmap = null;
                    }
                }
                finally
                {
                    _fullScreenSemaphore.Release();
                }
            }
        }

        public void Dispose()
        {
            if (System.Threading.Interlocked.Exchange(ref _disposedState, 1) != 0) return;
            TryDisposeFullScreenReusableBitmapIfDisposed();
        }
    }
}
