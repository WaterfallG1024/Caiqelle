using System;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.IO;
using System.Runtime.InteropServices;
using System.Runtime.InteropServices.WindowsRuntime;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Graphics.Canvas;
using Microsoft.Graphics.Canvas.Effects;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using Microsoft.Win32;
using Windows.Graphics.DirectX;
using Windows.UI.ViewManagement;

namespace Caiqelle.Services.Rendering
{
    /// <summary>
    /// 事前ガウスぼかし済みの壁紙テクスチャと適応ティントのスナップショット（不変・スレッドセーフ）
    /// </summary>
    public readonly record struct FrostBackdropSnapshot(
        long VersionId,
        int Width,
        int Height,
        byte[] BgraPixels,
        AdaptiveTintResult AdaptiveTint);

    /// <summary>
    /// 壁紙の変更有無を判定するための軽量シグネチャ
    /// </summary>
    public readonly record struct WallpaperSignature(
        string WallpaperPath,
        long FileLength,
        DateTime LastWriteUtc,
        int BackgroundColorArgb);

    /// <summary>
    /// フロスト UI 用の壁紙サンプリングおよびガウスぼかし背景をバックグラウンドで一元生成・キャッシュするサービス。
    /// ・「デフォルト」UI 選択時は一切壁紙を読み込まない完全遅延初期化。
    /// ・UI スレッドを一切ブロックせず（ノンブロッキング）、バックグラウンドスレッドで壁紙取得・縮小・ぼかしを実行。
    /// ・レジストリ変更通知（RegNotifyChangeKeyValue）、Themes フォルダ監視（FileSystemWatcher）、
    ///   および UISettings 通知を組み合わせ、WinUI 3 デッドロックを避けつつ壁紙変更へリアルタイム追従する。
    /// ・クロスウィンドウでの WriteableBitmap 競合を防ぐため、共有キャッシュはピクセルバッファのみ保持し、
    ///   各ウィンドウ／コントロールへは軽量な専用 WriteableBitmap を提供する。
    /// ・OS ハイコントラスト有効時は自動的にフロスト描画を無効化し、標準高コントラスト配色へフォールバック。
    /// </summary>
    public sealed class FrostBackdropService : IDisposable
    {
        public const int BackdropWidth = 480;
        public const int BackdropHeight = 270;
        private const float GaussianBlurRadiusOnBackdrop = 8.5f; // 1920px 換算で約 34px 相当の滑らかなすりガラス
        private const float SaturationFactor = 1.22f;
        private const int WallpaperChangeDebounceMs = 350;

        private const uint REG_NOTIFY_CHANGE_LAST_SET = 0x00000004;

        private readonly object _lock = new();
        private readonly AccessibilitySettings _accessibilitySettings = new();
        private readonly UISettings _uiSettings = new();

        private FrostBackdropSnapshot? _cachedSnapshot;
        private WallpaperSignature? _lastSignature;
        private long _versionCounter = 1;
        private int _isGenerating;
        private int _isCheckingChange;
        private bool _isWatchersStarted;
        private bool _disposed;

        private Timer? _debounceTimer;
        private FileSystemWatcher? _themesWatcher;
        private ManualResetEventSlim? _stopRegistryWatchEvent;
        private Thread? _registryWatchThread;

        /// <summary>
        /// バックグラウンドで新しいフロスト背景スナップショットが完成したときに発火するイベント（任意スレッドから発火）
        /// </summary>
        public event Action? BackdropChanged;

        public bool IsHighContrastActive
        {
            get
            {
                try { return _accessibilitySettings.HighContrast; }
                catch { return false; }
            }
        }

        /// <summary>
        /// 生成済みのスナップショットがあれば UI スレッドをブロックせず即座に返す。
        /// 未生成の場合は false を返し、バックグラウンド生成を自動開始する（完了後に BackdropChanged を通知）。
        /// </summary>
        public bool TryGetCachedSnapshot(out FrostBackdropSnapshot snapshot)
        {
            if (IsHighContrastActive)
            {
                snapshot = default;
                return false;
            }

            bool needStartGeneration = false;
            lock (_lock)
            {
                if (_disposed)
                {
                    snapshot = default;
                    return false;
                }

                EnsureWatchersStartedLocked();

                if (_cachedSnapshot.HasValue && _cachedSnapshot.Value.VersionId == _versionCounter)
                {
                    snapshot = _cachedSnapshot.Value;
                    return true;
                }

                needStartGeneration = true;
            }

            if (needStartGeneration)
            {
                RequestBackgroundGeneration();
            }

            snapshot = default;
            return false;
        }

        /// <summary>
        /// 壁紙の変更をバックグラウンドで軽量確認し、変更があれば再生成して BackdropChanged を通知する
        /// </summary>
        public void CheckWallpaperChangedAsync()
        {
            if (_disposed || IsHighContrastActive) return;
            if (Interlocked.CompareExchange(ref _isCheckingChange, 1, 0) != 0) return;

            _ = Task.Run(() =>
            {
                try
                {
                    if (_disposed) return;

                    var currentSig = QueryCurrentWallpaperSignature(out _);

                    bool changed;
                    lock (_lock)
                    {
                        if (_disposed) return;
                        changed = !_cachedSnapshot.HasValue
                            || !_lastSignature.HasValue
                            || _lastSignature.Value != currentSig;
                    }

                    if (changed)
                    {
                        InvalidateCache(notifyListeners: false);
                        RequestBackgroundGeneration();
                    }
                }
                catch (Exception ex)
                {
                    System.Diagnostics.Debug.WriteLine($"[FrostBackdropService] 壁紙変更チェック失敗: {ex.Message}");
                }
                finally
                {
                    Interlocked.Exchange(ref _isCheckingChange, 0);
                }
            });
        }

        /// <summary>
        /// バックグラウンドスレッドで壁紙取得・縮小・ガウスぼかしを実行し、完了後に BackdropChanged を通知する
        /// </summary>
        public void RequestBackgroundGeneration()
        {
            if (_disposed || IsHighContrastActive) return;
            if (Interlocked.CompareExchange(ref _isGenerating, 1, 0) != 0) return;

            long targetVersion;
            lock (_lock)
            {
                if (_disposed)
                {
                    Interlocked.Exchange(ref _isGenerating, 0);
                    return;
                }
                EnsureWatchersStartedLocked();
                targetVersion = _versionCounter;
            }

            _ = Task.Run(() =>
            {
                try
                {
                    if (_disposed) return;

                    var (snapshot, signature) = BuildFrostSnapshot(targetVersion);
                    bool shouldNotify = false;

                    lock (_lock)
                    {
                        if (!_disposed && _versionCounter == targetVersion)
                        {
                            _cachedSnapshot = snapshot;
                            _lastSignature = signature;
                            shouldNotify = true;
                        }
                    }

                    if (shouldNotify)
                    {
                        BackdropChanged?.Invoke();
                    }
                }
                catch (Exception ex)
                {
                    System.Diagnostics.Debug.WriteLine($"[FrostBackdropService] 背景生成失敗: {ex.Message}");
                }
                finally
                {
                    Interlocked.Exchange(ref _isGenerating, 0);

                    // 生成中にバージョンが進んでいた場合は最新バージョンで再実行
                    bool needsRetry = false;
                    lock (_lock)
                    {
                        if (!_disposed && (!_cachedSnapshot.HasValue || _cachedSnapshot.Value.VersionId != _versionCounter))
                        {
                            needsRetry = true;
                        }
                    }
                    if (needsRetry)
                    {
                        RequestBackgroundGeneration();
                    }
                }
            });
        }

        /// <summary>
        /// スナップショットから呼び出し元ウィンドウ専用の WriteableBitmap を生成する（必ず UI スレッドから呼び出すこと）。
        /// 同一バージョンを既に保持している場合は再生成をスキップして既存インスタンスを返す。
        /// </summary>
        public static WriteableBitmap? CreateOrReuseBitmap(
            FrostBackdropSnapshot snapshot,
            ref WriteableBitmap? cachedBitmap,
            ref long cachedVersion)
        {
            if (cachedBitmap != null && cachedVersion == snapshot.VersionId)
            {
                return cachedBitmap;
            }

            try
            {
                var wb = new WriteableBitmap(snapshot.Width, snapshot.Height);
                using (var stream = wb.PixelBuffer.AsStream())
                {
                    stream.Write(snapshot.BgraPixels, 0, snapshot.BgraPixels.Length);
                }
                wb.Invalidate();
                cachedBitmap = wb;
                cachedVersion = snapshot.VersionId;
                return wb;
            }
            catch
            {
                return null;
            }
        }

        /// <summary>
        /// 任意ウィンドウの背景フロスト層（壁紙画像＋ベール＋シマー）を ThemeService / 壁紙変更に自動同期させる。
        /// UI スレッドを一切ブロックせず、背景生成完了後に非同期反映する。
        /// </summary>
        public void AttachWindowFrostLayer(
            Window window,
            FrameworkElement frostLayer,
            Microsoft.UI.Xaml.Controls.Image frostImage,
            ThemeService themeService,
            double darkOpacity = 0.72,
            double lightOpacity = 0.54)
        {
            bool isClosed = false;
            WriteableBitmap? windowBitmap = null;
            long windowBitmapVersion = -1;

            void Apply()
            {
                if (isClosed) return;
                if (themeService.IsFrostActive && !IsHighContrastActive)
                {
                    frostLayer.Visibility = Visibility.Visible;
                    frostImage.Opacity = themeService.IsDarkActive ? darkOpacity : lightOpacity;

                    if (TryGetCachedSnapshot(out var snapshot))
                    {
                        var wb = CreateOrReuseBitmap(snapshot, ref windowBitmap, ref windowBitmapVersion);
                        if (!ReferenceEquals(frostImage.Source, wb))
                        {
                            frostImage.Source = wb;
                        }
                    }
                    else
                    {
                        frostImage.Source = null;
                    }
                    return;
                }

                frostImage.Source = null;
                frostLayer.Visibility = Visibility.Collapsed;
            }

            void OnThemeOrStyleChanged() => Apply();
            void OnAppThemeChanged(ElementTheme _) => OnThemeOrStyleChanged();
            void OnUiStyleChanged(UiDesignStyle _) => OnThemeOrStyleChanged();
            void OnBackdropChanged()
            {
                if (isClosed || !themeService.IsFrostActive) return;
                try { window.DispatcherQueue?.TryEnqueue(Apply); } catch { }
            }

            themeService.AppThemeChanged += OnAppThemeChanged;
            themeService.UiDesignStyleChanged += OnUiStyleChanged;
            BackdropChanged += OnBackdropChanged;

            window.Closed += (_, _) =>
            {
                isClosed = true;
                themeService.AppThemeChanged -= OnAppThemeChanged;
                themeService.UiDesignStyleChanged -= OnUiStyleChanged;
                BackdropChanged -= OnBackdropChanged;
                frostImage.Source = null;
                windowBitmap = null;
                windowBitmapVersion = -1;
            };

            Apply();
        }

        /// <summary>
        /// キャッシュを破棄して次回参照時に壁紙を再サンプリングする
        /// </summary>
        public void InvalidateCache(bool notifyListeners = true)
        {
            lock (_lock)
            {
                if (_disposed) return;
                _cachedSnapshot = null;
                _versionCounter++;
            }

            if (notifyListeners)
            {
                RequestBackgroundGeneration();
            }
        }

        private void EnsureWatchersStartedLocked()
        {
            if (_isWatchersStarted || _disposed) return;
            _isWatchersStarted = true;

            _debounceTimer = new Timer(_ => CheckWallpaperChangedAsync(), null, Timeout.Infinite, Timeout.Infinite);

            // 1. WinRT UISettings（テーマ・自動アクセント連動時の壁紙変更）
            try
            {
                _uiSettings.ColorValuesChanged += OnUiSettingsColorValuesChanged;
            }
            catch { }

            // 2. Windows Themes フォルダ監視（TranscodedWallpaper / スライドショー / スポットライト更新の即時検知）
            try
            {
                string themesDir = Path.Combine(
                    Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
                    "Microsoft", "Windows", "Themes");
                if (Directory.Exists(themesDir))
                {
                    var watcher = new FileSystemWatcher(themesDir)
                    {
                        IncludeSubdirectories = true,
                        NotifyFilter = NotifyFilters.LastWrite | NotifyFilters.FileName | NotifyFilters.Size | NotifyFilters.CreationTime
                    };
                    watcher.Changed += OnThemesDirectoryChanged;
                    watcher.Created += OnThemesDirectoryChanged;
                    watcher.Renamed += OnThemesDirectoryChanged;
                    watcher.EnableRaisingEvents = true;
                    _themesWatcher = watcher;
                }
            }
            catch { }

            // 3. レジストリ監視（HKCU\Control Panel\Desktop: 壁紙パス・TranscodedImageCache・スタイル変更を即時検知）
            try
            {
                _stopRegistryWatchEvent = new ManualResetEventSlim(false);
                _registryWatchThread = new Thread(RegistryWatchLoop)
                {
                    Name = "FrostWallpaperRegistryWatch",
                    IsBackground = true
                };
                _registryWatchThread.Start();
            }
            catch { }
        }

        private void ScheduleWallpaperCheckDebounced()
        {
            lock (_lock)
            {
                if (_disposed) return;
                try
                {
                    _debounceTimer?.Change(WallpaperChangeDebounceMs, Timeout.Infinite);
                }
                catch { }
            }
        }

        private void OnUiSettingsColorValuesChanged(UISettings sender, object args)
        {
            if (_disposed) return;
            ScheduleWallpaperCheckDebounced();
        }

        private void OnThemesDirectoryChanged(object sender, FileSystemEventArgs e)
        {
            if (_disposed) return;
            ScheduleWallpaperCheckDebounced();
        }

        private void RegistryWatchLoop()
        {
            var stopEvent = _stopRegistryWatchEvent;
            if (stopEvent == null) return;

            try
            {
                using var desktopKey = Registry.CurrentUser.OpenSubKey(@"Control Panel\Desktop", writable: false);
                using var colorsKey = Registry.CurrentUser.OpenSubKey(@"Control Panel\Colors", writable: false);
                if (desktopKey == null) return;

                using var desktopChangedEvent = new AutoResetEvent(false);
                using var colorsChangedEvent = new AutoResetEvent(false);

                while (!_disposed && !stopEvent.IsSet)
                {
                    int hrDesktop = RegNotifyChangeKeyValue(
                        desktopKey.Handle.DangerousGetHandle(),
                        bWatchSubtree: false,
                        dwNotifyFilter: REG_NOTIFY_CHANGE_LAST_SET,
                        hEvent: desktopChangedEvent.SafeWaitHandle.DangerousGetHandle(),
                        fAsynchronous: true);

                    bool watchingColors = false;
                    if (colorsKey != null)
                    {
                        int hrColors = RegNotifyChangeKeyValue(
                            colorsKey.Handle.DangerousGetHandle(),
                            bWatchSubtree: false,
                            dwNotifyFilter: REG_NOTIFY_CHANGE_LAST_SET,
                            hEvent: colorsChangedEvent.SafeWaitHandle.DangerousGetHandle(),
                            fAsynchronous: true);
                        watchingColors = hrColors == 0;
                    }

                    if (hrDesktop != 0 && !watchingColors)
                    {
                        break;
                    }

                    WaitHandle[] waitHandles = watchingColors
                        ? new WaitHandle[] { stopEvent.WaitHandle, desktopChangedEvent, colorsChangedEvent }
                        : new WaitHandle[] { stopEvent.WaitHandle, desktopChangedEvent };

                    int signaled = WaitHandle.WaitAny(waitHandles);
                    if (signaled == 0 || _disposed)
                    {
                        break;
                    }

                    ScheduleWallpaperCheckDebounced();
                }
            }
            catch (Exception ex)
            {
                System.Diagnostics.Debug.WriteLine($"[FrostBackdropService] レジストリ監視終了: {ex.Message}");
            }
        }

        private static WallpaperSignature QueryCurrentWallpaperSignature(out Color backgroundColor)
        {
            backgroundColor = Color.FromArgb(255, 22, 26, 38);
            string? wallpaperPath = TryQueryPrimaryWallpaperPath(ref backgroundColor);

            long length = 0;
            DateTime writeUtc = DateTime.MinValue;
            if (!string.IsNullOrWhiteSpace(wallpaperPath))
            {
                TryGetFileMetadataSafe(wallpaperPath, out length, out writeUtc);
            }

            return new WallpaperSignature(
                wallpaperPath ?? string.Empty,
                length,
                writeUtc,
                backgroundColor.ToArgb());
        }

        private static (FrostBackdropSnapshot Snapshot, WallpaperSignature Signature) BuildFrostSnapshot(long versionId)
        {
            var signature = QueryCurrentWallpaperSignature(out Color bgColor);

            byte[]? rawPixels = null;
            if (!string.IsNullOrWhiteSpace(signature.WallpaperPath) && File.Exists(signature.WallpaperPath))
            {
                rawPixels = LoadNormalizedBgra(signature.WallpaperPath, BackdropWidth, BackdropHeight);
            }

            rawPixels ??= CreateFallbackGradientBgra(BackdropWidth, BackdropHeight, bgColor);

            // 輝度適応ティントはぼかし前のダウンサンプル画像から算出
            var adaptiveTint = AdaptiveTintCalculator.AnalyzeBgraPixels(rawPixels, BackdropWidth, BackdropHeight);

            // バックグラウンド専用独立 CanvasDevice で Win2D GaussianBlur + Saturation を試行（不可時は 3 パス分離ボックスブラーへ自動フォールバック）
            byte[] blurredPixels = TryApplyWin2DGaussianBlurIsolated(rawPixels, BackdropWidth, BackdropHeight)
                ?? ApplyFallbackGaussianApproxBlur(rawPixels, BackdropWidth, BackdropHeight);

            var snapshot = new FrostBackdropSnapshot(versionId, BackdropWidth, BackdropHeight, blurredPixels, adaptiveTint);
            return (snapshot, signature);
        }

        private static void TryGetFileMetadataSafe(string path, out long length, out DateTime writeUtc)
        {
            length = 0;
            writeUtc = DateTime.MinValue;
            try
            {
                var fi = new FileInfo(path);
                if (fi.Exists)
                {
                    length = fi.Length;
                    writeUtc = fi.LastWriteTimeUtc;
                }
            }
            catch { }
        }

        private static string? TryQueryPrimaryWallpaperPath(ref Color backgroundColor)
        {
            IDesktopWallpaper? com = null;
            try
            {
                com = DesktopWallpaperInterop.TryCreate();
                if (com == null) return null;

                try
                {
                    uint colorRef = com.GetBackgroundColor();
                    backgroundColor = Color.FromArgb(
                        255,
                        (int)(colorRef & 0xFF),
                        (int)((colorRef >> 8) & 0xFF),
                        (int)((colorRef >> 16) & 0xFF));
                }
                catch { }

                uint count = com.GetMonitorDevicePathCount();
                for (uint i = 0; i < count; i++)
                {
                    try
                    {
                        string monitorId = com.GetMonitorDevicePathAt(i);
                        if (string.IsNullOrWhiteSpace(monitorId)) continue;
                        string path = com.GetWallpaper(monitorId);
                        if (!string.IsNullOrWhiteSpace(path) && File.Exists(path))
                        {
                            return path;
                        }
                    }
                    catch { }
                }
            }
            catch { }
            finally
            {
                if (com != null && Marshal.IsComObject(com))
                {
                    try { Marshal.ReleaseComObject(com); } catch { }
                }
            }
            return null;
        }

        /// <summary>
        /// XAML Compositor の共有デバイスと競合しないよう、独立した使い捨て CanvasDevice 上でガウスぼかしを実行する
        /// </summary>
        private static byte[]? TryApplyWin2DGaussianBlurIsolated(byte[] bgraBytes, int width, int height)
        {
            try
            {
                using var device = new CanvasDevice();
                using var sourceBmp = CanvasBitmap.CreateFromBytes(
                    device,
                    bgraBytes,
                    width,
                    height,
                    DirectXPixelFormat.B8G8R8A8UIntNormalized);

                using var target = new CanvasRenderTarget(device, width, height, 96f);
                using (var ds = target.CreateDrawingSession())
                {
                    ds.Clear(Microsoft.UI.Colors.Transparent);
                    using var blur = new GaussianBlurEffect
                    {
                        Source = sourceBmp,
                        BlurAmount = GaussianBlurRadiusOnBackdrop,
                        BorderMode = EffectBorderMode.Hard,
                        Optimization = EffectOptimization.Balanced
                    };
                    using var saturated = new SaturationEffect
                    {
                        Source = blur,
                        Saturation = SaturationFactor
                    };
                    ds.DrawImage(saturated);
                }

                byte[] result = target.GetPixelBytes();
                return result.Length == width * height * 4 ? result : null;
            }
            catch (Exception ex)
            {
                System.Diagnostics.Debug.WriteLine($"[FrostBackdropService] Win2D GaussianBlur フォールバック: {ex.Message}");
                return null;
            }
        }

        private static byte[] ApplyFallbackGaussianApproxBlur(byte[] rawPixels, int width, int height)
        {
            byte[] copy = new byte[rawPixels.Length];
            Buffer.BlockCopy(rawPixels, 0, copy, 0, rawPixels.Length);
            ApplyFastBoxBlurInPlace(copy, width, height, radius: 10, passes: 3);
            ApplySaturationInPlace(copy, SaturationFactor);
            return copy;
        }

        private static void ApplySaturationInPlace(byte[] bgra, float saturation)
        {
            for (int i = 0; i + 3 < bgra.Length; i += 4)
            {
                float b = bgra[i];
                float g = bgra[i + 1];
                float r = bgra[i + 2];
                float lum = 0.2126f * r + 0.7152f * g + 0.0722f * b;
                bgra[i] = (byte)Math.Clamp(lum + (b - lum) * saturation, 0f, 255f);
                bgra[i + 1] = (byte)Math.Clamp(lum + (g - lum) * saturation, 0f, 255f);
                bgra[i + 2] = (byte)Math.Clamp(lum + (r - lum) * saturation, 0f, 255f);
            }
        }

        /// <summary>
        /// Win2D 非利用環境向けの安全な分離型高速ボックスブラー（スライディングウィンドウ O(W*H)）
        /// </summary>
        public static void ApplyFastBoxBlurInPlace(byte[] bgra, int width, int height, int radius, int passes)
        {
            if (bgra == null || width <= 1 || height <= 1 || radius <= 0 || passes <= 0 || bgra.Length < width * height * 4)
            {
                return;
            }

            byte[] temp = new byte[width * height * 4];
            int window = radius * 2 + 1;

            for (int p = 0; p < passes; p++)
            {
                // 水平パス
                for (int y = 0; y < height; y++)
                {
                    int row = y * width * 4;
                    int sumB = 0, sumG = 0, sumR = 0;

                    for (int k = -radius; k <= radius; k++)
                    {
                        int cx = Math.Clamp(k, 0, width - 1);
                        int idx = row + cx * 4;
                        sumB += bgra[idx];
                        sumG += bgra[idx + 1];
                        sumR += bgra[idx + 2];
                    }

                    for (int x = 0; x < width; x++)
                    {
                        int outIdx = row + x * 4;
                        temp[outIdx] = (byte)(sumB / window);
                        temp[outIdx + 1] = (byte)(sumG / window);
                        temp[outIdx + 2] = (byte)(sumR / window);
                        temp[outIdx + 3] = 255;

                        int removeX = Math.Clamp(x - radius, 0, width - 1);
                        int addX = Math.Clamp(x + radius + 1, 0, width - 1);
                        int remIdx = row + removeX * 4;
                        int addIdx = row + addX * 4;
                        sumB += bgra[addIdx] - bgra[remIdx];
                        sumG += bgra[addIdx + 1] - bgra[remIdx + 1];
                        sumR += bgra[addIdx + 2] - bgra[remIdx + 2];
                    }
                }

                // 垂直パス
                int stride = width * 4;
                for (int x = 0; x < width; x++)
                {
                    int col = x * 4;
                    int sumB = 0, sumG = 0, sumR = 0;

                    for (int k = -radius; k <= radius; k++)
                    {
                        int cy = Math.Clamp(k, 0, height - 1);
                        int idx = cy * stride + col;
                        sumB += temp[idx];
                        sumG += temp[idx + 1];
                        sumR += temp[idx + 2];
                    }

                    for (int y = 0; y < height; y++)
                    {
                        int outIdx = y * stride + col;
                        bgra[outIdx] = (byte)(sumB / window);
                        bgra[outIdx + 1] = (byte)(sumG / window);
                        bgra[outIdx + 2] = (byte)(sumR / window);
                        bgra[outIdx + 3] = 255;

                        int removeY = Math.Clamp(y - radius, 0, height - 1);
                        int addY = Math.Clamp(y + radius + 1, 0, height - 1);
                        int remIdx = removeY * stride + col;
                        int addIdx = addY * stride + col;
                        sumB += temp[addIdx] - temp[remIdx];
                        sumG += temp[addIdx + 1] - temp[remIdx + 1];
                        sumR += temp[addIdx + 2] - temp[remIdx + 2];
                    }
                }
            }
        }

        private static byte[]? LoadNormalizedBgra(string path, int targetW, int targetH)
        {
            try
            {
                var fi = new FileInfo(path);
                if (!fi.Exists || fi.Length == 0 || fi.Length > 80L * 1024L * 1024L) return null;

                // 壁紙切替直後の書き込みと競合しないよう共有モードでメモリへ読み込み、ファイルロックを残さない
                byte[] fileBytes;
                using (var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
                {
                    fileBytes = new byte[fs.Length];
                    int readTotal = 0;
                    while (readTotal < fileBytes.Length)
                    {
                        int n = fs.Read(fileBytes, readTotal, fileBytes.Length - readTotal);
                        if (n <= 0) break;
                        readTotal += n;
                    }
                }

                using var ms = new MemoryStream(fileBytes, writable: false);
                using var src = new Bitmap(ms);
                using var dst = new Bitmap(targetW, targetH, PixelFormat.Format32bppPArgb);
                using (var g = Graphics.FromImage(dst))
                {
                    g.InterpolationMode = InterpolationMode.Bilinear;
                    g.CompositingQuality = CompositingQuality.HighSpeed;
                    g.SmoothingMode = SmoothingMode.HighSpeed;

                    // Fill 比率で中央クロップ描画
                    double scale = Math.Max((double)targetW / Math.Max(1, src.Width), (double)targetH / Math.Max(1, src.Height));
                    float drawW = (float)(src.Width * scale);
                    float drawH = (float)(src.Height * scale);
                    float drawX = (targetW - drawW) * 0.5f;
                    float drawY = (targetH - drawH) * 0.5f;
                    g.DrawImage(src, drawX, drawY, drawW, drawH);
                }

                return ExtractBgraBytes(dst);
            }
            catch
            {
                return null;
            }
        }

        private static byte[] CreateFallbackGradientBgra(int w, int h, Color baseColor)
        {
            using var bmp = new Bitmap(w, h, PixelFormat.Format32bppPArgb);
            using (var g = Graphics.FromImage(bmp))
            {
                using var brush = new System.Drawing.Drawing2D.LinearGradientBrush(
                    new System.Drawing.Point(0, 0),
                    new System.Drawing.Point(w, h),
                    Color.FromArgb(255, Math.Min(255, baseColor.R + 30), Math.Min(255, baseColor.G + 38), Math.Min(255, baseColor.B + 66)),
                    Color.FromArgb(255, Math.Max(0, baseColor.R - 8), Math.Max(0, baseColor.G - 6), Math.Min(255, baseColor.B + 24)));
                g.FillRectangle(brush, 0, 0, w, h);
            }
            return ExtractBgraBytes(bmp);
        }

        private static byte[] ExtractBgraBytes(Bitmap bitmap)
        {
            int w = bitmap.Width;
            int h = bitmap.Height;
            byte[] buffer = new byte[w * h * 4];
            var rect = new Rectangle(0, 0, w, h);
            var data = bitmap.LockBits(rect, ImageLockMode.ReadOnly, PixelFormat.Format32bppPArgb);
            try
            {
                int rowBytes = w * 4;
                for (int y = 0; y < h; y++)
                {
                    IntPtr srcPtr = IntPtr.Add(data.Scan0, y * data.Stride);
                    Marshal.Copy(srcPtr, buffer, y * rowBytes, rowBytes);
                }
            }
            finally
            {
                bitmap.UnlockBits(data);
            }
            return buffer;
        }

        [DllImport("advapi32.dll", SetLastError = true)]
        private static extern int RegNotifyChangeKeyValue(
            IntPtr hKey,
            [MarshalAs(UnmanagedType.Bool)] bool bWatchSubtree,
            uint dwNotifyFilter,
            IntPtr hEvent,
            [MarshalAs(UnmanagedType.Bool)] bool fAsynchronous);

        public void Dispose()
        {
            ManualResetEventSlim? stopEvt;
            FileSystemWatcher? watcher;
            Timer? timer;

            lock (_lock)
            {
                if (_disposed) return;
                _disposed = true;
                if (_isWatchersStarted)
                {
                    try { _uiSettings.ColorValuesChanged -= OnUiSettingsColorValuesChanged; } catch { }
                }
                stopEvt = _stopRegistryWatchEvent;
                _stopRegistryWatchEvent = null;
                watcher = _themesWatcher;
                _themesWatcher = null;
                timer = _debounceTimer;
                _debounceTimer = null;
                _cachedSnapshot = null;
                _lastSignature = null;
            }

            try { stopEvt?.Set(); } catch { }
            try { timer?.Dispose(); } catch { }
            if (watcher != null)
            {
                try
                {
                    watcher.EnableRaisingEvents = false;
                    watcher.Changed -= OnThemesDirectoryChanged;
                    watcher.Created -= OnThemesDirectoryChanged;
                    watcher.Renamed -= OnThemesDirectoryChanged;
                    watcher.Dispose();
                }
                catch { }
            }
            try { _registryWatchThread?.Join(TimeSpan.FromMilliseconds(200)); } catch { }
            try { stopEvt?.Dispose(); } catch { }
        }
    }
}
