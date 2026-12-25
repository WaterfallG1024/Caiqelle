using Microsoft.UI.Dispatching;
using System;
using System.Drawing;
using System.Drawing.Imaging;
using System.IO;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;

namespace Caiqelle.Services
{
    /// <summary>
    /// Win32 ネイティブ Clipboard API を用いて画像データを確実にクリップボードへコピーするサービス
    /// （PC起動直後・バックグラウンド状態でもフォアグラウンドウィンドウ不要で初回から確実に動作）
    /// </summary>
    public class ClipboardService
    {
        private readonly NotificationService _notificationService;
        private readonly SemaphoreSlim _clipboardLock = new(1, 1);

        private const uint CF_BITMAP = 2;
        private const uint CF_DIB = 8;
        private const uint CF_UNICODETEXT = 13;
        private const uint GMEM_MOVEABLE = 0x0002;
        private static readonly uint CF_PNG = RegisterClipboardFormat("PNG");

        public ClipboardService(NotificationService notificationService)
        {
            _notificationService = notificationService;
        }

        /// <summary>
        /// 画像バイト列をクリップボードへコピーする（成功時のみ必要に応じて完了通知を表示）
        /// </summary>
        public async Task<bool> CopyImageAsync(byte[] imageBytes, bool showNotification = true, DispatcherQueue? dispatcherQueue = null)
        {
            if (imageBytes == null || imageBytes.Length == 0)
                return false;

            // WinRT 優先パスでは PNG のみ使用するため、巨大な 24bpp DIB 変換は Win32 フォールバック時のみ遅延実行する
            byte[]? pngBytes = await Task.Run(() => PreparePngPayload(imageBytes));
            if (pngBytes == null)
                return false;
            var lazyDib = new Lazy<byte[]?>(() => ConvertImageBytesToDib(pngBytes));

            var app = Microsoft.UI.Xaml.Application.Current as App;
            var dispatcher = dispatcherQueue
                ?? app?.ClipboardOwnerWindow?.DispatcherQueue
                ?? app?.MainWindow?.DispatcherQueue
                ?? DispatcherQueue.GetForCurrentThread();

            bool ok = false;
            // 連続コピー時の OpenClipboard / EmptyClipboard 競合を防ぐため排他制御する
            await _clipboardLock.WaitAsync();
            try
            {
                // PC起動直後の初回競合や OS クリップボード履歴サービスとの競合に備え、
                // WinRT API（圧縮 PNG 経由で Win+V 履歴の 4MB 制限を回避）を優先し、失敗時のみ Win32 API へフォールバックする
                for (int attempt = 0; attempt < 3; attempt++)
                {
                    bool written = await TryWriteClipboardOnDispatcherAsync(dispatcher, lazyDib, pngBytes);

                    if (written)
                    {
                        // 1回目は WinRT Flush 完了直後の確認を高速化（25ms）、リトライ時のみ余裕を持って待機（60ms）
                        await Task.Delay(attempt == 0 ? 25 : 60);
                        if (await VerifyClipboardFormatOnDispatcherAsync(dispatcher))
                        {
                            ok = true;
                            break;
                        }
                    }
                    await Task.Delay(40);
                }
            }
            finally
            {
                _clipboardLock.Release();
            }

            if (ok && showNotification)
            {
                if (dispatcher != null && !dispatcher.HasThreadAccess)
                {
                    dispatcher.TryEnqueue(() =>
                        _notificationService.ShowNotification("クリップボードにコピーしました", "\uE8C8"));
                }
                else
                {
                    _notificationService.ShowNotification("クリップボードにコピーしました", "\uE8C8");
                }
            }

            return ok;
        }

        /// <summary>
        /// テキストをクリップボードへ確実にコピーする（WinRT 優先・失敗時は Win32 CF_UNICODETEXT へフォールバック）
        /// </summary>
        public async Task<bool> CopyTextAsync(string text, bool showNotification = true, DispatcherQueue? dispatcherQueue = null, string notificationMessage = "テキストをクリップボードにコピーしました")
        {
            if (string.IsNullOrEmpty(text))
                return false;

            var app = Microsoft.UI.Xaml.Application.Current as App;
            var dispatcher = dispatcherQueue
                ?? app?.ClipboardOwnerWindow?.DispatcherQueue
                ?? app?.MainWindow?.DispatcherQueue
                ?? DispatcherQueue.GetForCurrentThread();

            bool ok = false;
            await _clipboardLock.WaitAsync();
            try
            {
                for (int attempt = 0; attempt < 3; attempt++)
                {
                    bool written = await TryWriteTextOnDispatcherAsync(dispatcher, text);
                    if (written)
                    {
                        await Task.Delay(attempt == 0 ? 20 : 50);
                        if (await VerifyTextClipboardFormatOnDispatcherAsync(dispatcher))
                        {
                            ok = true;
                            break;
                        }
                    }
                    await Task.Delay(35);
                }
            }
            finally
            {
                _clipboardLock.Release();
            }

            if (ok && showNotification)
            {
                if (dispatcher != null && !dispatcher.HasThreadAccess)
                {
                    dispatcher.TryEnqueue(() =>
                        _notificationService.ShowNotification(notificationMessage, "\uE8C8"));
                }
                else
                {
                    _notificationService.ShowNotification(notificationMessage, "\uE8C8");
                }
            }

            return ok;
        }

        private static async Task<bool> TryWriteTextOnDispatcherAsync(DispatcherQueue? dispatcher, string text)
        {
            if (dispatcher != null && !dispatcher.HasThreadAccess)
            {
                var tcs = new TaskCompletionSource<bool>();
                if (!dispatcher.TryEnqueue(() =>
                {
                    try
                    {
                        tcs.TrySetResult(WriteTextPreferred(text));
                    }
                    catch (Exception ex)
                    {
                        System.Diagnostics.Debug.WriteLine($"[ClipboardService] Text dispatcher write error: {ex.Message}");
                        tcs.TrySetResult(false);
                    }
                }))
                {
                    return WriteTextNative(IntPtr.Zero, text);
                }
                return await tcs.Task;
            }

            return WriteTextPreferred(text);
        }

        private static bool WriteTextPreferred(string text)
        {
            try
            {
                var dataPackage = new Windows.ApplicationModel.DataTransfer.DataPackage
                {
                    RequestedOperation = Windows.ApplicationModel.DataTransfer.DataPackageOperation.Copy
                };
                dataPackage.SetText(text);
                var options = new Windows.ApplicationModel.DataTransfer.ClipboardContentOptions
                {
                    IsAllowedInHistory = true,
                    IsRoamable = false
                };
                if (Windows.ApplicationModel.DataTransfer.Clipboard.SetContentWithOptions(dataPackage, options))
                {
                    try { Windows.ApplicationModel.DataTransfer.Clipboard.Flush(); } catch { }
                    if (IsClipboardFormatAvailable(CF_UNICODETEXT))
                    {
                        return true;
                    }
                }
            }
            catch (Exception ex)
            {
                System.Diagnostics.Debug.WriteLine($"[ClipboardService] WinRT text clipboard fallback to Win32: {ex.Message}");
            }

            return WriteTextNative(GetClipboardOwnerHwnd(), text);
        }

        private static bool WriteTextNative(IntPtr ownerHwnd, string text)
        {
            try
            {
                byte[] utf16Bytes = System.Text.Encoding.Unicode.GetBytes(text + "\0");
                bool opened = false;
                for (int i = 0; i < 15; i++)
                {
                    if (OpenClipboard(ownerHwnd))
                    {
                        opened = true;
                        break;
                    }
                    Thread.Sleep(20);
                }
                if (!opened) return false;

                try
                {
                    if (!EmptyClipboard()) return false;
                    return SetClipboardBytes(CF_UNICODETEXT, utf16Bytes);
                }
                finally
                {
                    CloseClipboard();
                }
            }
            catch (Exception ex)
            {
                System.Diagnostics.Debug.WriteLine($"[ClipboardService] Text copy error: {ex.Message}");
                return false;
            }
        }

        private static async Task<bool> VerifyTextClipboardFormatOnDispatcherAsync(DispatcherQueue? dispatcher)
        {
            if (dispatcher != null && !dispatcher.HasThreadAccess)
            {
                var tcs = new TaskCompletionSource<bool>();
                if (dispatcher.TryEnqueue(() =>
                {
                    try { tcs.TrySetResult(IsClipboardFormatAvailable(CF_UNICODETEXT)); }
                    catch { tcs.TrySetResult(false); }
                }))
                {
                    return await tcs.Task;
                }
            }
            return IsClipboardFormatAvailable(CF_UNICODETEXT);
        }

        private static IntPtr GetClipboardOwnerHwnd()
        {
            try
            {
                var app = (App)Microsoft.UI.Xaml.Application.Current;
                var ownerWindow = app.ClipboardOwnerWindow ?? app.MainWindow;
                if (ownerWindow != null)
                {
                    return WinRT.Interop.WindowNative.GetWindowHandle(ownerWindow);
                }
            }
            catch { }
            return IntPtr.Zero;
        }

        private static byte[]? PreparePngPayload(byte[] imageBytes)
        {
            try
            {
                bool isAlreadyPng = imageBytes.Length >= 8 &&
                                    imageBytes[0] == 0x89 && imageBytes[1] == 0x50 &&
                                    imageBytes[2] == 0x4E && imageBytes[3] == 0x47;
                if (isAlreadyPng)
                {
                    return imageBytes;
                }

                using var ms = new MemoryStream(imageBytes);
                using var srcBmp = new Bitmap(ms);
                using var pngMs = new MemoryStream();
                srcBmp.Save(pngMs, ImageFormat.Png);
                return pngMs.ToArray();
            }
            catch (Exception ex)
            {
                System.Diagnostics.Debug.WriteLine($"[ClipboardService] PNG prepare error: {ex.Message}");
                return null;
            }
        }

        private static byte[]? ConvertImageBytesToDib(byte[] imageBytes)
        {
            try
            {
                using var ms = new MemoryStream(imageBytes);
                using var srcBmp = new Bitmap(ms);
                return ConvertBitmapToDib(srcBmp);
            }
            catch (Exception ex)
            {
                System.Diagnostics.Debug.WriteLine($"[ClipboardService] DIB prepare error: {ex.Message}");
                return null;
            }
        }

        private static async Task<bool> TryWriteClipboardOnDispatcherAsync(DispatcherQueue? dispatcher, Lazy<byte[]?> lazyDib, byte[]? pngBytes)
        {
            if (dispatcher != null && !dispatcher.HasThreadAccess)
            {
                var tcs = new TaskCompletionSource<bool>();
                if (!dispatcher.TryEnqueue(async () =>
                {
                    try
                    {
                        tcs.TrySetResult(await WriteClipboardPreferredAsync(lazyDib, pngBytes));
                    }
                    catch (Exception ex)
                    {
                        System.Diagnostics.Debug.WriteLine($"[ClipboardService] Dispatcher write error: {ex.Message}");
                        tcs.TrySetResult(false);
                    }
                }))
                {
                    return WriteClipboardAndCheckImmediate(IntPtr.Zero, lazyDib.Value, pngBytes);
                }
                return await tcs.Task;
            }

            return await WriteClipboardPreferredAsync(lazyDib, pngBytes);
        }

        /// <summary>
        /// WinRT Clipboard.SetContentWithOptions（圧縮 PNG ストリームベース・Win+V 履歴対応）を優先し、
        /// バックグラウンド制限等で失敗した場合のみ Win32 ネイティブ書き込みへフォールバックする
        /// </summary>
        private static async Task<bool> WriteClipboardPreferredAsync(Lazy<byte[]?> lazyDib, byte[]? pngBytes)
        {
            if (pngBytes != null && pngBytes.Length > 0)
            {
                try
                {
                    using var stream = new Windows.Storage.Streams.InMemoryRandomAccessStream();
                    using (var outputStream = stream.GetOutputStreamAt(0))
                    using (var writer = new Windows.Storage.Streams.DataWriter(outputStream))
                    {
                        writer.WriteBytes(pngBytes);
                        await writer.StoreAsync();
                        await writer.FlushAsync();
                        writer.DetachStream();
                    }
                    stream.Seek(0);

                    var dataPackage = new Windows.ApplicationModel.DataTransfer.DataPackage
                    {
                        RequestedOperation = Windows.ApplicationModel.DataTransfer.DataPackageOperation.Copy
                    };
                    dataPackage.SetBitmap(Windows.Storage.Streams.RandomAccessStreamReference.CreateFromStream(stream));

                    var options = new Windows.ApplicationModel.DataTransfer.ClipboardContentOptions
                    {
                        IsAllowedInHistory = true,
                        IsRoamable = false
                    };

                    if (Windows.ApplicationModel.DataTransfer.Clipboard.SetContentWithOptions(dataPackage, options))
                    {
                        Windows.ApplicationModel.DataTransfer.Clipboard.Flush();
                        if (HasAnyImageClipboardFormat())
                        {
                            return true;
                        }
                    }
                }
                catch (Exception ex)
                {
                    System.Diagnostics.Debug.WriteLine($"[ClipboardService] WinRT clipboard fallback to Win32: {ex.Message}");
                }
            }

            return WriteClipboardAndCheckImmediate(GetClipboardOwnerHwnd(), lazyDib.Value, pngBytes);
        }

        private static bool HasAnyImageClipboardFormat()
        {
            return IsClipboardFormatAvailable(CF_DIB)
                || IsClipboardFormatAvailable(CF_BITMAP)
                || (CF_PNG != 0 && IsClipboardFormatAvailable(CF_PNG));
        }

        private static bool WriteClipboardAndCheckImmediate(IntPtr ownerHwnd, byte[]? dibBytes, byte[]? pngBytes)
        {
            if (WriteClipboardNative(ownerHwnd, dibBytes, pngBytes))
            {
                return HasAnyImageClipboardFormat();
            }
            return false;
        }

        private static async Task<bool> VerifyClipboardFormatOnDispatcherAsync(DispatcherQueue? dispatcher)
        {
            if (dispatcher != null && !dispatcher.HasThreadAccess)
            {
                var tcs = new TaskCompletionSource<bool>();
                if (dispatcher.TryEnqueue(() =>
                {
                    try
                    {
                        tcs.TrySetResult(HasAnyImageClipboardFormat());
                    }
                    catch
                    {
                        tcs.TrySetResult(false);
                    }
                }))
                {
                    return await tcs.Task;
                }
            }
            return HasAnyImageClipboardFormat();
        }

        private static bool WriteClipboardNative(IntPtr ownerHwnd, byte[]? dibBytes, byte[]? pngBytes)
        {
            try
            {
                bool opened = false;
                for (int i = 0; i < 15; i++)
                {
                    if (OpenClipboard(ownerHwnd))
                    {
                        opened = true;
                        break;
                    }
                    Thread.Sleep(20);
                }

                if (!opened)
                {
                    System.Diagnostics.Debug.WriteLine("[ClipboardService] OpenClipboard failed after retries.");
                    return false;
                }

                try
                {
                    if (!EmptyClipboard())
                    {
                        return false;
                    }

                    // 圧縮済みの CF_PNG を先頭に登録し、レガシーアプリ互換用に CF_DIB を続けて登録する
                    bool pngSet = pngBytes != null && CF_PNG != 0 && SetClipboardBytes(CF_PNG, pngBytes);
                    bool dibSet = dibBytes != null && SetClipboardBytes(CF_DIB, dibBytes);

                    uint cfCloud = RegisterClipboardFormat("CanUploadToCloudClipboard");
                    uint cfHistory = RegisterClipboardFormat("CanIncludeInClipboardHistory");
                    byte[] zeroDword = BitConverter.GetBytes(0);
                    if (cfCloud != 0) SetClipboardBytes(cfCloud, zeroDword);
                    if (cfHistory != 0) SetClipboardBytes(cfHistory, zeroDword);

                    return pngSet || dibSet;
                }
                finally
                {
                    CloseClipboard();
                }
            }
            catch (Exception ex)
            {
                System.Diagnostics.Debug.WriteLine($"[ClipboardService] Copy error: {ex.Message}");
                return false;
            }
        }

        public static byte[] ConvertBitmapToDib(Bitmap source)
        {
            int width = source.Width;
            int height = source.Height;
            // 24bpp RGB DIB は 4 バイト境界にパディングし、Alpha=0 による透明化を防ぎつつ全画面時のサイズも 25% 削減する
            int rawRowBytes = width * 3;
            int dibStride = (rawRowBytes + 3) & ~3;
            int pixelBytesSize = dibStride * height;
            const int headerSize = 40; // BITMAPINFOHEADER

            byte[] dib = new byte[headerSize + pixelBytesSize];

            // BITMAPINFOHEADER を書き込み（正の height ＝ 標準ボトムアップ DIB）
            BitConverter.GetBytes(headerSize).CopyTo(dib, 0);        // biSize
            BitConverter.GetBytes(width).CopyTo(dib, 4);             // biWidth
            BitConverter.GetBytes(height).CopyTo(dib, 8);            // biHeight
            BitConverter.GetBytes((short)1).CopyTo(dib, 12);         // biPlanes
            BitConverter.GetBytes((short)24).CopyTo(dib, 14);        // biBitCount
            BitConverter.GetBytes(0).CopyTo(dib, 16);                // biCompression (BI_RGB)
            BitConverter.GetBytes(pixelBytesSize).CopyTo(dib, 20);   // biSizeImage

            using var rgbBmp = new Bitmap(width, height, PixelFormat.Format24bppRgb);
            using (var g = Graphics.FromImage(rgbBmp))
            {
                // SourceCopy により入力画像の Alpha=0 ピクセルでも RGB 値を失わず不透明コピーする
                g.CompositingMode = System.Drawing.Drawing2D.CompositingMode.SourceCopy;
                g.DrawImage(source, 0, 0, width, height);
            }

            var rect = new Rectangle(0, 0, width, height);
            var bmpData = rgbBmp.LockBits(rect, ImageLockMode.ReadOnly, PixelFormat.Format24bppRgb);
            try
            {
                // ボトムアップ順にコピー（最下行から最上行へ）
                for (int y = 0; y < height; y++)
                {
                    IntPtr srcRow = IntPtr.Add(bmpData.Scan0, (height - 1 - y) * bmpData.Stride);
                    Marshal.Copy(srcRow, dib, headerSize + y * dibStride, rawRowBytes);
                }
            }
            finally
            {
                rgbBmp.UnlockBits(bmpData);
            }

            return dib;
        }

        private static bool SetClipboardBytes(uint format, byte[] data)
        {
            IntPtr hGlobal = GlobalAlloc(GMEM_MOVEABLE, (UIntPtr)data.Length);
            if (hGlobal == IntPtr.Zero) return false;

            IntPtr ptr = GlobalLock(hGlobal);
            if (ptr == IntPtr.Zero)
            {
                GlobalFree(hGlobal);
                return false;
            }

            bool copied = false;
            try
            {
                Marshal.Copy(data, 0, ptr, data.Length);
                copied = true;
            }
            finally
            {
                GlobalUnlock(hGlobal);
                if (!copied) GlobalFree(hGlobal);
            }
            if (!copied) return false;

            if (SetClipboardData(format, hGlobal) == IntPtr.Zero)
            {
                // OS へ所有権が移らなかった場合のみ解放する
                GlobalFree(hGlobal);
                return false;
            }

            return true;
        }

        [DllImport("user32.dll", SetLastError = true)]
        private static extern bool OpenClipboard(IntPtr hWndNewOwner);

        [DllImport("user32.dll", SetLastError = true)]
        private static extern bool CloseClipboard();

        [DllImport("user32.dll", SetLastError = true)]
        private static extern bool EmptyClipboard();

        [DllImport("user32.dll", SetLastError = true)]
        private static extern IntPtr SetClipboardData(uint uFormat, IntPtr hMem);

        [DllImport("user32.dll", SetLastError = true)]
        private static extern bool IsClipboardFormatAvailable(uint format);

        [DllImport("user32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
        private static extern uint RegisterClipboardFormat(string lpszFormat);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern IntPtr GlobalAlloc(uint uFlags, UIntPtr dwBytes);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern IntPtr GlobalLock(IntPtr hMem);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool GlobalUnlock(IntPtr hMem);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern IntPtr GlobalFree(IntPtr hMem);
    }
}
