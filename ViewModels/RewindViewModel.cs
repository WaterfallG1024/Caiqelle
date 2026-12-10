using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Microsoft.UI.Xaml.Media.Imaging;
using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Linq;
using System.Runtime.InteropServices.WindowsRuntime;
using System.Threading;
using System.Threading.Tasks;
using Windows.Storage.Streams;
using Caiqelle.Services;
using Caiqelle.Views;

namespace Caiqelle.ViewModels
{
    /// <summary>
    /// RewindWindow のフレーム一覧・ナビゲーション・プレビュー表示を管理する ViewModel
    /// </summary>
    public partial class RewindViewModel : ObservableObject
    {
        private readonly RewindService _rewindService;
        private readonly EditorWindow _editorWindow;
        private RewindFrame[] _frames = Array.Empty<RewindFrame>();
        private int _currentIndex;
        private CancellationTokenSource? _previewCts;
        private readonly Dictionary<(int Index, int MonitorIndex), byte[]> _decodedFrameCache = new();
        private readonly Queue<(int Index, int MonitorIndex)> _cacheOrder = new();
        private const int MaxCachedFrames = 8;

        /// <summary>
        /// ウィンドウを閉じるためのコールバック
        /// </summary>
        public Action? RequestClose { get; set; }

        /// <summary>
        /// エディター遷移時にリワインドウィンドウを一時非表示にするコールバック
        /// </summary>
        public Action? RequestHideForEditor { get; set; }

        /// <summary>
        /// エディターの「戻る」ボタンからリワインドウィンドウを再表示するコールバック
        /// </summary>
        public Action? RequestShowFromEditor { get; set; }

        public ObservableCollection<SelectableOption> MonitorOptions { get; } = new();

        [ObservableProperty]
        public partial bool HasMultipleMonitors { get; set; }

        [ObservableProperty]
        public partial int SelectedMonitorListIndex { get; set; } = -1;

        partial void OnSelectedMonitorListIndexChanged(int value)
        {
            if (_frames.Length > 0 && value >= 0)
            {
                _ = UpdatePreviewAsync();
            }
        }

        private int SelectedMonitorIndex => SelectedMonitorListIndex > 0 ? SelectedMonitorListIndex - 1 : -1;

        [ObservableProperty]
        public partial string IndexText { get; set; } = "0/0";

        [ObservableProperty]
        public partial string TimestampText { get; set; } = "Ctrl+ホイール / ピンチ: 拡大・縮小  •  左ドラッグ: 移動  •  ホイール / ←→: フレーム移動";

        [ObservableProperty]
        [NotifyPropertyChangedFor(nameof(OlderButtonOpacity))]
        public partial bool CanGoOlder { get; set; }

        [ObservableProperty]
        [NotifyPropertyChangedFor(nameof(NewerButtonOpacity))]
        public partial bool CanGoNewer { get; set; }

        public double OlderButtonOpacity => CanGoOlder ? 1.0 : 0.35;
        public double NewerButtonOpacity => CanGoNewer ? 1.0 : 0.35;

        [ObservableProperty]
        public partial bool HasFrames { get; set; }

        [ObservableProperty]
        public partial BitmapImage? PreviewImageSource { get; set; }

        public RewindViewModel(RewindService rewindService, EditorWindow editorWindow)
        {
            _rewindService = rewindService;
            _editorWindow = editorWindow;
        }

        /// <summary>
        /// バッファ内のフレームを読み込み、最新フレームを表示する
        /// </summary>
        public void LoadFrames()
        {
            _frames = _rewindService.GetBufferedFrames();
            MonitorOptions.Clear();
            MonitorOptions.Add(new SelectableOption("全画面", "-1"));
            if (_frames.Length > 0)
            {
                _frames = _frames.OrderByDescending(f => f.Timestamp).ToArray();
                var rects = _frames[0].MonitorRects;
                if (rects != null && rects.Length > 1)
                {
                    for (int i = 0; i < rects.Length; i++)
                    {
                        MonitorOptions.Add(new SelectableOption($"モニター {i + 1} ({rects[i].Width}×{rects[i].Height})", i.ToString()));
                    }
                    HasMultipleMonitors = true;
                }
                else
                {
                    HasMultipleMonitors = false;
                }
                // ComboBox の初回バインディング時（空リスト時）に未選択になるのを防ぐため確実に 0（全画面）へ通知する
                SelectedMonitorListIndex = -1;
                _currentIndex = 0;
                HasFrames = true;
                SelectedMonitorListIndex = 0;
            }
            else
            {
                HasMultipleMonitors = false;
                SelectedMonitorListIndex = 0;
                HasFrames = false;
                IndexText = "0/0";
                TimestampText = "録画されたフレームがありません";
                CanGoOlder = false;
                CanGoNewer = false;
                PreviewImageSource = null;
            }
        }

        /// <summary>
        /// フレーム配列を解放する
        /// </summary>
        public void ClearFrames()
        {
            _previewCts?.Cancel();
            _previewCts?.Dispose();
            _previewCts = null;
            _decodedFrameCache.Clear();
            _cacheOrder.Clear();
            _frames = Array.Empty<RewindFrame>();
            PreviewImageSource = null;
        }

        /// <summary>
        /// 画面リワインドの録画データをすべて削除し、プレビュー表示を初期化する
        /// </summary>
        public void ResetRecordedFrames()
        {
            ClearFrames();
            _rewindService.ClearBuffer();
            LoadFrames();
            if (Microsoft.UI.Xaml.Application.Current is App app
                && app.Services.GetService(typeof(NotificationService)) is NotificationService notificationService)
            {
                notificationService.ShowNotification("録画データをリセットしました", "\uE74D");
            }
        }

        [RelayCommand]
        private void GoOlder() => Navigate(1);

        [RelayCommand]
        private void GoNewer() => Navigate(-1);

        /// <summary>
        /// 指定したオフセット分だけフレームを移動する
        /// </summary>
        public void Navigate(int offset)
        {
            if (_frames.Length == 0) return;

            _currentIndex = Math.Clamp(_currentIndex + offset, 0, _frames.Length - 1);
            _ = UpdatePreviewAsync();
        }

        private async Task<byte[]?> GetFrameBytesAsync(int index, CancellationToken ct = default)
        {
            if (index < 0 || index >= _frames.Length) return null;

            int monitorIdx = SelectedMonitorIndex;
            var cacheKey = (index, monitorIdx);
            if (_decodedFrameCache.TryGetValue(cacheKey, out var cached))
            {
                return cached;
            }

            var frame = _frames[index];
            byte[] imageBytes = (frame.IsTiled || monitorIdx >= 0)
                ? await Task.Run(() => _rewindService.GetFrameImageBytes(frame, monitorIdx), ct)
                : frame.JpegBytes;

            if (imageBytes.Length > 0 && !ct.IsCancellationRequested)
            {
                bool alreadyCached = _decodedFrameCache.ContainsKey(cacheKey);
                if (!alreadyCached && _decodedFrameCache.Count >= MaxCachedFrames && _cacheOrder.Count > 0)
                {
                    var oldest = _cacheOrder.Dequeue();
                    _decodedFrameCache.Remove(oldest);
                }
                _decodedFrameCache[cacheKey] = imageBytes;
                if (!alreadyCached)
                {
                    _cacheOrder.Enqueue(cacheKey);
                }
            }

            return imageBytes.Length > 0 ? imageBytes : null;
        }

        private Task<byte[]?> GetCurrentFrameBytesAsync() => GetFrameBytesAsync(_currentIndex);

        [RelayCommand]
        private async Task OpenInEditorAsync()
        {
            byte[]? imageBytes = await GetCurrentFrameBytesAsync();
            if (imageBytes == null || _frames.Length == 0) return;

            RequestHideForEditor?.Invoke();
            await _editorWindow.LoadImageAsync(imageBytes, backToRewind =>
            {
                if (backToRewind)
                {
                    RequestShowFromEditor?.Invoke();
                }
                else
                {
                    RequestClose?.Invoke();
                }
            });
            _editorWindow.Activate();
        }

        [RelayCommand]
        private async Task CopyToClipboardAsync()
        {
            byte[]? imageBytes = await GetCurrentFrameBytesAsync();
            if (imageBytes == null) return;

            var app = (App)Microsoft.UI.Xaml.Application.Current;
            var clipboardService = Microsoft.Extensions.DependencyInjection.ServiceProviderServiceExtensions.GetRequiredService<ClipboardService>(app.Services);
            await clipboardService.CopyImageAsync(imageBytes, showNotification: true);
        }

        [RelayCommand]
        private async Task SaveAsync()
        {
            byte[]? imageBytes = await GetCurrentFrameBytesAsync();
            if (imageBytes == null) return;

            var app = (App)Microsoft.UI.Xaml.Application.Current;
            if (app.CaptureManager != null)
            {
                await app.CaptureManager.ShowFolderSelectionAsync(imageBytes);
            }
            else
            {
                var folderWindow = new Views.FolderSelectionWindow(app);
                await folderWindow.ShowAsync(imageBytes);
            }
        }

        [RelayCommand]
        private void Close()
        {
            RequestClose?.Invoke();
        }

        private async Task UpdatePreviewAsync()
        {
            if (_frames.Length == 0) return;

            _previewCts?.Cancel();
            _previewCts?.Dispose();
            _previewCts = new CancellationTokenSource();
            var ct = _previewCts.Token;

            int targetIndex = _currentIndex;
            var frame = _frames[targetIndex];
            // 1秒1フレームで録画しているため、インデックスがそのまま経過秒数に対応し数字飛びを防ぐ
            int elapsedSeconds = targetIndex;
            IndexText = $"{targetIndex + 1}/{_frames.Length}({MainViewModel.FormatDuration(elapsedSeconds)}前)";
            TimestampText = $"記録時刻: {frame.Timestamp:yyyy/MM/dd HH:mm:ss}  •  Ctrl+ホイール/ピンチ: 拡大・縮小  •  左ドラッグ: 移動  •  ホイール/←→: フレーム移動";

            CanGoOlder = targetIndex < _frames.Length - 1;
            CanGoNewer = targetIndex > 0;

            try
            {
                byte[]? imageBytes = await GetFrameBytesAsync(targetIndex, ct);
                if (ct.IsCancellationRequested || targetIndex != _currentIndex) return;

                if (imageBytes != null && imageBytes.Length > 0)
                {
                    using var stream = new InMemoryRandomAccessStream();
                    await stream.WriteAsync(imageBytes.AsBuffer());
                    if (ct.IsCancellationRequested || targetIndex != _currentIndex) return;
                    stream.Seek(0);

                    var bitmap = new BitmapImage();
                    await bitmap.SetSourceAsync(stream);
                    if (ct.IsCancellationRequested || targetIndex != _currentIndex) return;
                    PreviewImageSource = bitmap;
                }
            }
            catch (OperationCanceledException) { }
            catch (Exception ex)
            {
                System.Diagnostics.Debug.WriteLine($"[RewindViewModel] Image render error: {ex.Message}");
            }
        }
    }
}
