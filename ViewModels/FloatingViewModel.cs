using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using System;
using System.Threading.Tasks;
using Caiqelle.Services;

namespace Caiqelle.ViewModels
{
    /// <summary>
    /// FloatingWindow のキャプチャ起動コマンドを管理する ViewModel
    /// </summary>
    public partial class FloatingViewModel : ObservableObject
    {
        private readonly SettingsManager _settingsManager;

        [ObservableProperty]
        private bool _isAutoCopyToClipboard;

        private bool _isSyncingAutoCopy;

        public FloatingViewModel(SettingsManager settingsManager)
        {
            _settingsManager = settingsManager;
            _isAutoCopyToClipboard = _settingsManager.IsAutoCopyToClipboard;
            _settingsManager.AutoCopyChanged += OnSettingsAutoCopyChanged;
        }

        private void OnSettingsAutoCopyChanged()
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
    }
}
