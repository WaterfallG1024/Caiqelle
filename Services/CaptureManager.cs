using System;
using System.Drawing;
using System.Threading.Tasks;
using Microsoft.UI.Xaml;
using Caiqelle.Views;
using System.IO;

namespace Caiqelle.Services
{
    public class CaptureManager
    {
        private readonly ScreenshotService _screenshotService;
        private EditorWindow? _editorWindow;
        private OverlayWindow? _overlayWindow;
        private WindowSelectionOverlay? _windowSelectionOverlay;
        private FolderSelectionWindow? _folderSelectionWindow;
        private int _isCapturing = 0;
        private bool _hasPrefrozenBuffer = false;
        private Rectangle _prefrozenBounds = Rectangle.Empty;
        private int _prefrozenGeneration = 0;

        public CaptureManager(ScreenshotService screenshotService, EditorWindow? editorWindow = null)
        {
            _screenshotService = screenshotService;
            _editorWindow = editorWindow;
        }

        [System.Runtime.InteropServices.DllImport("dwmapi.dll")]
        private static extern int DwmFlush();

        private OverlayWindow GetOverlayWindow() => _overlayWindow ??= new OverlayWindow();
        private WindowSelectionOverlay GetWindowSelectionOverlay() => _windowSelectionOverlay ??= new WindowSelectionOverlay();
        private FolderSelectionWindow GetFolderSelectionWindow() => _folderSelectionWindow ??= new FolderSelectionWindow((App)Microsoft.UI.Xaml.Application.Current);
        public EditorWindow GetEditorWindow() => _editorWindow ??= new EditorWindow();

        /// <summary>
        /// キャッシュ済みのフォルダ選択ウィンドウを再利用して表示する
        /// </summary>
        public Task<bool> ShowFolderSelectionAsync(byte[] imageBytes)
        {
            return GetFolderSelectionWindow().ShowAsync(imageBytes);
        }

        /// <summary>
        /// 初回キャプチャ時の遅延をなくすため、オーバーレイ・保存ウィンドウを事前に生成しておく
        /// </summary>
        public void Prewarm()
        {
            _ = GetOverlayWindow();
            _ = GetWindowSelectionOverlay();
            _ = GetFolderSelectionWindow();
        }

        /// <summary>
        /// UI スレッドをブロックしないよう、1 ウィンドウずつ段階的に事前生成する
        /// </summary>
        public void PrewarmStep(int step)
        {
            switch (step)
            {
                case 0: _ = GetOverlayWindow(); break;
                case 1: _ = GetWindowSelectionOverlay(); break;
                case 2: _ = GetFolderSelectionWindow(); break;
            }
        }

        public void CancelCapture()
        {
            ClearPrefrozenSnapshot();
            _overlayWindow?.Cancel();
            _windowSelectionOverlay?.Cancel();
        }

        /// <summary>
        /// フローティングUI表示によるフォーカス移動でタスクトレイやメニューが閉じる前に、
        /// BitBlt によるメモリ取り込みのみ先行実行して待ち時間を最小化する
        /// </summary>
        public async Task PreparePrefrozenSnapshotAsync()
        {
            if (System.Threading.Volatile.Read(ref _isCapturing) != 0)
            {
                return;
            }

            int gen = System.Threading.Interlocked.Increment(ref _prefrozenGeneration);
            var capturedBounds = await _screenshotService.CaptureFullScreenToBufferAsync();
            // 待機中にキャンセル・再要求・キャプチャ開始が起きた場合は古い結果を破棄する
            if (capturedBounds.HasValue &&
                System.Threading.Volatile.Read(ref _prefrozenGeneration) == gen &&
                System.Threading.Volatile.Read(ref _isCapturing) == 0)
            {
                _prefrozenBounds = capturedBounds.Value;
                _hasPrefrozenBuffer = true;
            }
            else if (System.Threading.Volatile.Read(ref _prefrozenGeneration) == gen)
            {
                ClearPrefrozenSnapshot();
            }
        }

        /// <summary>
        /// 保持中の事前スナップショット状態を破棄する
        /// </summary>
        public void ClearPrefrozenSnapshot()
        {
            System.Threading.Interlocked.Increment(ref _prefrozenGeneration);
            _hasPrefrozenBuffer = false;
            _prefrozenBounds = Rectangle.Empty;
        }

        public async Task StartCaptureAsync(CapturedKey key)
        {
            if (System.Threading.Interlocked.CompareExchange(ref _isCapturing, 1, 0) != 0)
            {
                return;
            }

            // 事前スナップショットは 1 回のキャプチャで使い切る
            bool hasPrefrozen = _hasPrefrozenBuffer && _prefrozenBounds.Width > 0 && _prefrozenBounds.Height > 0;
            var prefrozenBounds = _prefrozenBounds;
            ClearPrefrozenSnapshot();

            var appServices = ((App)Application.Current).Services;
            var hookService = Microsoft.Extensions.DependencyInjection.ServiceProviderServiceExtensions.GetService<HookService>(appServices);
            if (hookService != null)
            {
                hookService.IsCaptureOverlayActive = true;
            }

            var rewindService = Microsoft.Extensions.DependencyInjection.ServiceProviderServiceExtensions.GetService<RewindService>(appServices);
            bool wasRewindActive = rewindService is { IsRunning: true, IsPaused: false };
            if (wasRewindActive)
            {
                rewindService!.Pause();
            }

            try
            {
                // FloatingWindow・NotificationWindow は WDA_EXCLUDEFROMCAPTURE で除外済みのため即時画面取得へ進む
                var bounds = hasPrefrozen ? prefrozenBounds : _screenshotService.GetVirtualScreenBounds();

                if (key == CapturedKey.F)
                {
                    // タスクトレイ等のフォーカス喪失で閉じるUIを保持するため、事前スナップショットがあればそこから全画面を生成（GPU 転送不要）
                    byte[]? imageBytes = hasPrefrozen
                        ? await _screenshotService.CropReusableFullScreenToBytesAsync(new Rectangle(0, 0, bounds.Width, bounds.Height))
                        : null;
                    if (imageBytes == null || imageBytes.Length == 0)
                    {
                        imageBytes = await _screenshotService.CaptureRegionToBytesAsync(bounds);
                    }
                    if (imageBytes == null || imageBytes.Length == 0) return;
                    
                    var settings = Microsoft.Extensions.DependencyInjection.ServiceProviderServiceExtensions.GetRequiredService<SettingsManager>(((App)Microsoft.UI.Xaml.Application.Current).Services);
                    if (settings.IsAutoCopyToClipboard)
                    {
                        // フローティングUI閉鎖・フォーカス復帰直後の OS クリップボード監視競合を避けるためわずかに待機
                        await Task.Delay(20);
                        // 自動クリップボードコピーON時はフォルダ選択画面を出さず直接コピー（設定時は統合通知付きで自動保存）
                        await ExecuteAutoCopyAndOptionalSaveAsync(imageBytes, CapturedKey.F, settings, allowAutoSave: true);
                        return;
                    }

                    SaveAndShowNotification(imageBytes);
                    return;
                }

                // オーバーレイ表示が必要な場合のみ、事前取り込み済みバッファから GPU 転送（SoftwareBitmapSource 生成）を実行
                var frozenImage = hasPrefrozen
                    ? (await _screenshotService.CreateSourceFromReusableFullScreenAsync() ?? await _screenshotService.CaptureFullScreenAsync())
                    : await _screenshotService.CaptureFullScreenAsync();
                if (frozenImage == null) return;

                Rectangle? selectedRegion = null;
                byte[]? overlayCapturedBytes = null;
                OverlayWindow.CaptureAction overlayAction = OverlayWindow.CaptureAction.None;

                if (key == CapturedKey.C || key == CapturedKey.E || key == CapturedKey.P || key == CapturedKey.L)
                {
                    var overlay = GetOverlayWindow();
                    var tcs = new TaskCompletionSource<Rectangle?>();
                    
                    Action? handler = null;
                    handler = () =>
                    {
                        if (handler != null) overlay.CaptureCompleted -= handler;
                        if (overlay.IsSelected)
                        {
                            overlayCapturedBytes = overlay.CapturedBytes;
                            overlayAction = overlay.ActionTaken;
                            tcs.TrySetResult(overlay.SelectedRegion);
                        }
                        else
                        {
                            tcs.TrySetResult(null);
                        }
                    };
                    
                    overlay.CaptureCompleted += handler;
                    try
                    {
                        overlay.UpdateAndShow(frozenImage, bounds, key == CapturedKey.E, key == CapturedKey.P, key == CapturedKey.L);
                        selectedRegion = await tcs.Task;
                    }
                    finally
                    {
                        if (handler != null) overlay.CaptureCompleted -= handler;
                    }
                }
                else if (key == CapturedKey.W)
                {
                    var windowOverlay = GetWindowSelectionOverlay();
                    var tcs = new TaskCompletionSource<Rectangle?>();
                    
                    Action? handler = null;
                    handler = () =>
                    {
                        if (handler != null) windowOverlay.CaptureCompleted -= handler;
                        if (windowOverlay.IsSelected)
                        {
                            overlayAction = windowOverlay.ActionTaken;
                            tcs.TrySetResult(windowOverlay.SelectedRegion);
                        }
                        else
                        {
                            tcs.TrySetResult(null);
                        }
                    };
                    
                    windowOverlay.CaptureCompleted += handler;
                    try
                    {
                        windowOverlay.UpdateAndShow(frozenImage, bounds);
                        selectedRegion = await tcs.Task;
                    }
                    finally
                    {
                        if (handler != null) windowOverlay.CaptureCompleted -= handler;
                    }
                }

                if (selectedRegion.HasValue)
                {
                    if (key == CapturedKey.L)
                    {
                        var liveRect = new Rectangle(
                            selectedRegion.Value.X + bounds.X,
                            selectedRegion.Value.Y + bounds.Y,
                            selectedRegion.Value.Width,
                            selectedRegion.Value.Height
                        );
                        var livePinWindow = new LivePinWindow(liveRect, _screenshotService);
                        livePinWindow.Activate();
                        return;
                    }

                    byte[]? finalBytes = overlayCapturedBytes;

                    if (finalBytes == null || finalBytes.Length == 0)
                    {
                        // オーバーレイ表示に使用したフリーズ済み全画面バッファから直接切り抜くことで、
                        // 動画フレームのズレ・オーバーレイ残像・再 BitBlt 時の描画欠落を防ぐ
                        finalBytes = await _screenshotService.CropReusableFullScreenToBytesAsync(selectedRegion.Value);
                    }

                    if (finalBytes == null || finalBytes.Length == 0)
                    {
                        var absRect = new Rectangle(
                            selectedRegion.Value.X + bounds.X,
                            selectedRegion.Value.Y + bounds.Y,
                            selectedRegion.Value.Width,
                            selectedRegion.Value.Height
                        );
                        
                        await Task.Run(() => DwmFlush());
                        finalBytes = await _screenshotService.CaptureRegionToBytesAsync(absRect);
                    }
                    
                    if (key == CapturedKey.P)
                    {
                        if (finalBytes != null && finalBytes.Length > 0)
                        {
                            var pinWindow = new PinWindow(finalBytes);
                            pinWindow.Activate();
                        }
                        return;
                    }

                    if (finalBytes != null && finalBytes.Length > 0)
                    {
                        var settings = Microsoft.Extensions.DependencyInjection.ServiceProviderServiceExtensions.GetRequiredService<SettingsManager>(((App)Microsoft.UI.Xaml.Application.Current).Services);
                        if (overlayAction == OverlayWindow.CaptureAction.Copy ||
                            (key == CapturedKey.W && settings.IsAutoCopyToClipboard))
                        {
                            // オーバーレイ閉鎖・フォーカス復帰直後の OS クリップボード監視競合を避けるためわずかに待機
                            await Task.Delay(20);
                            await ExecuteAutoCopyAndOptionalSaveAsync(finalBytes, key, settings, allowAutoSave: settings.IsAutoCopyToClipboard);
                        }
                        else if (overlayAction == OverlayWindow.CaptureAction.Save)
                        {
                            SaveAndShowNotification(finalBytes);
                        }
                    }
                }
            }
            finally
            {
                if (hookService != null)
                {
                    hookService.IsCaptureOverlayActive = false;
                }
                if (wasRewindActive)
                {
                    rewindService?.Resume();
                }
                System.Threading.Interlocked.Exchange(ref _isCapturing, 0);
            }
        }

        private async Task ExecuteAutoCopyAndOptionalSaveAsync(byte[] imageBytes, CapturedKey captureKey, SettingsManager settings, bool allowAutoSave)
        {
            string rawFolderPath = captureKey switch
            {
                CapturedKey.F => settings.AutoSaveFullscreenFolderName,
                CapturedKey.W => settings.AutoSaveWindowFolderName,
                CapturedKey.C or CapturedKey.E => settings.AutoSaveRegionFolderName,
                _ => string.Empty
            };

            string targetDir = string.Empty;
            bool shouldAutoSave = allowAutoSave
                && settings.IsAutoSaveAfterCopyEnabled
                && imageBytes.Length > 0
                && SettingsManager.TryNormalizeAutoSaveFolderPath(rawFolderPath, out targetDir);

            if (!shouldAutoSave)
            {
                await CopyToClipboardAsync(imageBytes, true);
                return;
            }

            // コピー通知と保存通知が重複・上書きされないよう、コピー単体通知を抑止して統合通知を 1 回だけ出す
            bool copied = await CopyToClipboardAsync(imageBytes, false);
            bool saved = await TryAutoSaveToDirectoryAsync(imageBytes, targetDir);

            var app = (App)Microsoft.UI.Xaml.Application.Current;
            var notificationService = Microsoft.Extensions.DependencyInjection.ServiceProviderServiceExtensions.GetService<NotificationService>(app.Services);
            if (notificationService == null) return;

            string folderDisplay = Path.GetFileName(targetDir);
            if (string.IsNullOrEmpty(folderDisplay)) folderDisplay = targetDir;

            if (copied && saved)
            {
                notificationService.ShowNotification($"クリップボードにコピーし、{folderDisplay} に保存しました", "\uE8D5");
            }
            else if (copied)
            {
                notificationService.ShowNotification("クリップボードにコピーしました（自動保存に失敗しました）", "\uE8C8");
            }
            else if (saved)
            {
                notificationService.ShowNotification($"{folderDisplay} に保存しました", "\uE8D5");
            }
        }

        private static async Task<bool> TryAutoSaveToDirectoryAsync(byte[] imageBytes, string targetDir)
        {
            try
            {
                return await Task.Run(() =>
                {
                    if (!Directory.Exists(targetDir))
                    {
                        Directory.CreateDirectory(targetDir);
                    }

                    bool isJpeg = imageBytes.Length >= 2 && imageBytes[0] == 0xFF && imageBytes[1] == 0xD8;
                    string ext = isJpeg ? ".jpg" : ".png";
                    string timestamp = DateTime.Now.ToString("yyyyMMdd_HHmmss");
                    for (int suffix = 0; suffix < 100; suffix++)
                    {
                        string fileName = suffix == 0
                            ? $"Caiqelle_{timestamp}{ext}"
                            : $"Caiqelle_{timestamp}_{suffix}{ext}";
                        string filePath = Path.Combine(targetDir, fileName);
                        if (!SettingsManager.IsPathWithinDirectory(targetDir, filePath)) return false;

                        try
                        {
                            using var fs = new FileStream(filePath, FileMode.CreateNew, FileAccess.Write, FileShare.None);
                            fs.Write(imageBytes, 0, imageBytes.Length);
                            return true;
                        }
                        catch (IOException) when (File.Exists(filePath))
                        {
                            // 同名ファイルが先に存在する場合はサフィックスを進めて再試行
                        }
                    }
                    return false;
                });
            }
            catch (Exception ex)
            {
                System.Diagnostics.Debug.WriteLine($"[CaptureManager] AutoSave failed: {ex.Message}");
                return false;
            }
        }

        private Task<bool> CopyToClipboardAsync(byte[] imageBytes, bool showNotification)
        {
            var app = (App)Microsoft.UI.Xaml.Application.Current;
            var clipboardService = Microsoft.Extensions.DependencyInjection.ServiceProviderServiceExtensions.GetRequiredService<ClipboardService>(app.Services);
            var dispatcher = app.ClipboardOwnerWindow?.DispatcherQueue
                ?? app.MainWindow?.DispatcherQueue
                ?? _editorWindow?.DispatcherQueue
                ?? Microsoft.UI.Dispatching.DispatcherQueue.GetForCurrentThread();
            return clipboardService.CopyImageAsync(imageBytes, showNotification, dispatcher);
        }

        private void SaveAndShowNotification(byte[] imageBytes)
        {
            if (imageBytes == null || imageBytes.Length == 0) return;

            var app = (App)Microsoft.UI.Xaml.Application.Current;
            var folderWin = GetFolderSelectionWindow();
            var dispatcher = folderWin.DispatcherQueue ?? app.MainWindow?.DispatcherQueue ?? Microsoft.UI.Dispatching.DispatcherQueue.GetForCurrentThread();

            if (dispatcher != null)
            {
                dispatcher.TryEnqueue(async () => 
                {
                    try
                    {
                        await folderWin.ShowAsync(imageBytes);
                    }
                    catch (Exception ex)
                    {
                        System.Diagnostics.Debug.WriteLine($"Failed to show folder selection: {ex.Message}");
                    }
                });
            }
        }
    }
}
