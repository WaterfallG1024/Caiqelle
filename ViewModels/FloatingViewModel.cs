using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Microsoft.UI.Dispatching;
using System;
using System.Threading.Tasks;
using Caiqelle.Services;
using Caiqelle.Services.Audio;

namespace Caiqelle.ViewModels
{
    /// <summary>
    /// 統合 MainWindow ランチャー層のキャプチャ起動・稼働ステータス・ショートカット表示を管理する ViewModel
    /// </summary>
    public partial class FloatingViewModel : ObservableObject, IDisposable
    {
        private readonly SettingsManager _settingsManager;
        private readonly RewindService? _rewindService;
        private readonly AudioRewindService? _audioRewindService;
        private readonly DispatcherQueue? _dispatcherQueue;

        [ObservableProperty]
        private bool _isAutoCopyToClipboard;

        [ObservableProperty]
        private bool _isRewindStatusVisible;

        [ObservableProperty]
        private string _rewindStatusText = string.Empty;

        [ObservableProperty]
        private string _rewindPauseButtonText = "一時停止";

        [ObservableProperty]
        private string _rewindPauseButtonGlyph = "\uE769";

        [ObservableProperty]
        private bool _isRewindActive;

        [ObservableProperty]
        private bool _isAudioRewindStatusVisible;

        [ObservableProperty]
        private string _audioRewindStatusText = string.Empty;

        [ObservableProperty]
        private string _audioRewindPauseButtonText = "一時停止";

        [ObservableProperty]
        private string _audioRewindPauseButtonGlyph = "\uE769";

        [ObservableProperty]
        private bool _isAudioRewindActive;

        [ObservableProperty]
        private bool _isAnyStatusStripVisible;

        [ObservableProperty]
        private string _rewindToggleShortcutText = string.Empty;

        [ObservableProperty]
        private string _audioRewindToggleShortcutText = string.Empty;

        [ObservableProperty]
        private string _autoCopyToggleShortcutText = string.Empty;

        private bool _isSyncingAutoCopy;
        private int _lastStatusRowCount = -1;

        /// <summary>
        /// ランチャー下部のステータス行数（0 / 1 / 2）が変化した際に通知するイベント
        /// </summary>
        public event Action<int>? StatusLayoutChanged;

        public int VisibleStatusRowCount => (IsRewindStatusVisible ? 1 : 0) + (IsAudioRewindStatusVisible ? 1 : 0);

        public FloatingViewModel(
            SettingsManager settingsManager,
            RewindService? rewindService = null,
            AudioRewindService? audioRewindService = null)
        {
            _settingsManager = settingsManager;
            _rewindService = rewindService;
            _audioRewindService = audioRewindService;
            _dispatcherQueue = DispatcherQueue.GetForCurrentThread();

            _isAutoCopyToClipboard = _settingsManager.IsAutoCopyToClipboard;
            RefreshShortcutTexts();
            RefreshStatusCards();

            _settingsManager.AutoCopyChanged += OnSettingsAutoCopyChanged;
            _settingsManager.RewindSettingsChanged += OnExternalStatusChanged;
            _settingsManager.AudioSettingsChanged += OnExternalStatusChanged;
            _settingsManager.AudioRewindSourceChanged += OnExternalStatusChanged;
            _settingsManager.ShortcutsChanged += OnShortcutsChanged;
            if (_rewindService != null)
            {
                _rewindService.StateChanged += OnServiceStateChanged;
            }
            if (_audioRewindService != null)
            {
                _audioRewindService.StateChanged += OnServiceStateChanged;
            }
        }

        private void OnSettingsAutoCopyChanged()
        {
            EnqueueOnUi(() =>
            {
                _isSyncingAutoCopy = true;
                try
                {
                    IsAutoCopyToClipboard = _settingsManager.IsAutoCopyToClipboard;
                }
                finally
                {
                    _isSyncingAutoCopy = false;
                }
            });
        }

        private void OnExternalStatusChanged() => EnqueueOnUi(RefreshStatusCards);

        private void OnServiceStateChanged(object? sender, EventArgs e) => EnqueueOnUi(RefreshStatusCards);

        private void OnShortcutsChanged() => EnqueueOnUi(RefreshShortcutTexts);

        private void EnqueueOnUi(Action action)
        {
            if (_dispatcherQueue != null && !_dispatcherQueue.HasThreadAccess)
            {
                _dispatcherQueue.TryEnqueue(() => action());
            }
            else
            {
                action();
            }
        }

        public void RefreshShortcutTexts()
        {
            RewindToggleShortcutText = _settingsManager.RewindToggleShortcut.DisplayText;
            AudioRewindToggleShortcutText = _settingsManager.AudioRewindToggleShortcut.DisplayText;
            AutoCopyToggleShortcutText = _settingsManager.AutoCopyToggleShortcut.DisplayText;
        }

        public void RefreshStatusCards()
        {
            if (_settingsManager.IsRewindEnabled)
            {
                IsRewindStatusVisible = true;
                string durationLabel = MainViewModel.FormatDuration(_settingsManager.RewindDurationSeconds);
                int intervalSec = _settingsManager.RewindCaptureIntervalSeconds;
                bool isPausedState = _rewindService == null || !_rewindService.IsRunning || _rewindService.IsPaused;
                IsRewindActive = !isPausedState;
                RewindStatusText = isPausedState
                    ? $"画面リワインド一時停止中 ({durationLabel} / {_settingsManager.RewindQuality} / {intervalSec}秒)"
                    : $"画面リワインド録画中 ({durationLabel} / {_settingsManager.RewindQuality} / {intervalSec}秒)";
                RewindPauseButtonText = isPausedState ? "再開" : "一時停止";
                RewindPauseButtonGlyph = isPausedState ? "\uE768" : "\uE769";
            }
            else
            {
                IsRewindStatusVisible = false;
                IsRewindActive = false;
            }

            if (_settingsManager.IsAudioRewindEnabled)
            {
                IsAudioRewindStatusVisible = true;
                int minutes = Math.Max(1, _settingsManager.AudioRewindDurationSeconds / 60);
                string sourceLabel = _settingsManager.AudioRewindSource switch
                {
                    AudioCaptureSource.MicOnly => "マイク",
                    AudioCaptureSource.Both => "システム + マイク",
                    _ => "システム音声"
                };
                bool isPausedState = _audioRewindService == null || !_audioRewindService.IsRunning || _audioRewindService.IsPaused;
                IsAudioRewindActive = !isPausedState;
                AudioRewindStatusText = isPausedState
                    ? $"自動録音一時停止中 ({minutes}分 / {sourceLabel})"
                    : $"自動録音中 ({minutes}分 / {sourceLabel})";
                AudioRewindPauseButtonText = isPausedState ? "再開" : "一時停止";
                AudioRewindPauseButtonGlyph = isPausedState ? "\uE768" : "\uE769";
            }
            else
            {
                IsAudioRewindStatusVisible = false;
                IsAudioRewindActive = false;
            }

            int rowCount = VisibleStatusRowCount;
            IsAnyStatusStripVisible = rowCount > 0;
            if (rowCount != _lastStatusRowCount)
            {
                _lastStatusRowCount = rowCount;
                StatusLayoutChanged?.Invoke(rowCount);
            }
        }

        partial void OnIsAutoCopyToClipboardChanged(bool value)
        {
            if (_isSyncingAutoCopy) return;
            if (_settingsManager.IsAutoCopyToClipboard != value)
            {
                _settingsManager.IsAutoCopyToClipboard = value;
                _settingsManager.SaveSettings();
                _settingsManager.NotifyAutoCopyChanged();
            }
        }

        /// <summary>
        /// キャプチャ開始前にフローティングウィンドウを非表示にするためのコールバック
        /// </summary>
        public Action? RequestHideWindow { get; set; }

        /// <summary>
        /// CaptureManager 取得用デリゲート
        /// </summary>
        public Func<CaptureManager?>? GetCaptureManager { get; set; }

        [RelayCommand]
        private void ToggleRewindPause()
        {
            if (!_settingsManager.IsRewindEnabled || _rewindService == null) return;
            if (_rewindService.IsRunning && !_rewindService.IsPaused)
            {
                _rewindService.Pause();
            }
            else if (_rewindService.IsRunning)
            {
                _rewindService.Resume();
            }
            else
            {
                _rewindService.Start(clearBuffer: false);
            }
            RefreshStatusCards();
        }

        [RelayCommand]
        private void ToggleAudioRewindPause()
        {
            if (!_settingsManager.IsAudioRewindEnabled || _audioRewindService == null) return;
            if (_audioRewindService.IsRunning && !_audioRewindService.IsPaused)
            {
                _audioRewindService.Pause();
            }
            else if (_audioRewindService.IsRunning)
            {
                _audioRewindService.Resume();
            }
            else
            {
                _audioRewindService.Start(clearBuffer: false);
            }
            RefreshStatusCards();
        }

        [RelayCommand]
        private Task CaptureRegionAsync() => ExecuteCaptureAsync(CapturedKey.C);

        [RelayCommand]
        private Task CaptureWindowAsync() => ExecuteCaptureAsync(CapturedKey.W);

        [RelayCommand]
        private Task CaptureFullscreenAsync() => ExecuteCaptureAsync(CapturedKey.F);

        [RelayCommand]
        private Task CapturePinAsync() => ExecuteCaptureAsync(CapturedKey.P);

        [RelayCommand]
        private Task CaptureLivePinAsync() => ExecuteCaptureAsync(CapturedKey.L);

        [RelayCommand]
        private Task CaptureOcrAsync() => ExecuteCaptureAsync(CapturedKey.E);

        [RelayCommand]
        private void OpenRewind()
        {
            GetCaptureManager?.Invoke()?.ClearPrefrozenSnapshot();
            RequestHideWindow?.Invoke();
            ((App)Microsoft.UI.Xaml.Application.Current).OpenScreenRewindWindow();
        }

        [RelayCommand]
        private void OpenAudioRewind()
        {
            GetCaptureManager?.Invoke()?.ClearPrefrozenSnapshot();
            RequestHideWindow?.Invoke();
            ((App)Microsoft.UI.Xaml.Application.Current).OpenAudioRewindWindow();
        }

        [RelayCommand]
        private void OpenTranslation()
        {
            GetCaptureManager?.Invoke()?.ClearPrefrozenSnapshot();
            RequestHideWindow?.Invoke();
            ((NotificationService)((App)Microsoft.UI.Xaml.Application.Current).Services.GetService(typeof(NotificationService))!)
                .ShowNotification("翻訳機能は現在準備中です", "\uE8C1");
        }

        [RelayCommand]
        private void OpenScreenRecording()
        {
            GetCaptureManager?.Invoke()?.ClearPrefrozenSnapshot();
            RequestHideWindow?.Invoke();
            ((NotificationService)((App)Microsoft.UI.Xaml.Application.Current).Services.GetService(typeof(NotificationService))!)
                .ShowNotification("画面録画機能は現在準備中です", "\uE714");
        }

        [RelayCommand]
        private void Hide()
        {
            GetCaptureManager?.Invoke()?.ClearPrefrozenSnapshot();
            RequestHideWindow?.Invoke();
        }

        private async Task ExecuteCaptureAsync(CapturedKey key)
        {
            RequestHideWindow?.Invoke();
            var captureManager = GetCaptureManager?.Invoke();
            if (captureManager != null)
            {
                await captureManager.StartCaptureAsync(key);
            }
        }

        public void Dispose()
        {
            _settingsManager.AutoCopyChanged -= OnSettingsAutoCopyChanged;
            _settingsManager.RewindSettingsChanged -= OnExternalStatusChanged;
            _settingsManager.AudioSettingsChanged -= OnExternalStatusChanged;
            _settingsManager.AudioRewindSourceChanged -= OnExternalStatusChanged;
            _settingsManager.ShortcutsChanged -= OnShortcutsChanged;
            if (_rewindService != null)
            {
                _rewindService.StateChanged -= OnServiceStateChanged;
            }
            if (_audioRewindService != null)
            {
                _audioRewindService.StateChanged -= OnServiceStateChanged;
            }
        }
    }
}
