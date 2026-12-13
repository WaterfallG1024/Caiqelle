using Caiqelle.Views.Capsule;
using Microsoft.UI.Xaml;
using System;

namespace Caiqelle.Services
{
    /// <summary>
    /// 汎用カプセル型ステータスUI（CaiqelleBar）の表示・非表示・配置を一元管理するマネージャー。
    /// 将来レコーダー以外の機能からもキー指定で共有利用できる。
    /// </summary>
    public sealed class CaiqelleBarManager : IDisposable
    {
        private readonly SettingsManager _settings;
        private CaiqelleBarWindow? _window;
        private string? _activeOwnerKey;
        private Action<bool>? _currentOrientationCallback;
        private Action<string[]>? _currentFilesDroppedCallback;
        private bool _disposed;

        public CaiqelleBarManager(SettingsManager settings)
        {
            _settings = settings;
            _settings.CaiqelleBarSettingsChanged += OnSettingsChanged;
        }

        public bool IsVisible => !_disposed && _window != null && _window.IsBarVisible;

        public IntPtr ActiveWindowHandle => !_disposed && _window != null ? _window.WindowHandle : IntPtr.Zero;

        public void PrepareForFilePicker()
        {
            if (!_disposed)
            {
                _window?.BringToForegroundForPicker();
            }
        }

        public void ActivateForTextInput()
        {
            if (!_disposed)
            {
                _window?.ActivateForTextInput();
            }
        }

        public bool IsShowing(string ownerKey) =>
            !_disposed && _window != null && _window.IsBarVisible && string.Equals(_activeOwnerKey, ownerKey, StringComparison.Ordinal);

        public void Show(
            string ownerKey,
            UIElement barContent,
            UIElement expandedContent,
            Action<bool>? onOrientationChanged = null,
            Action<string[]>? onFilesDropped = null)
        {
            if (_disposed) return;

            EnsureWindow();
            if (_window == null) return;

            _activeOwnerKey = ownerKey;
            _currentOrientationCallback = onOrientationChanged;
            _currentFilesDroppedCallback = onFilesDropped;
            _window.SetContent(barContent, expandedContent);
            _window.ApplyPosition(_settings.CaiqelleBarPosition);
            _currentOrientationCallback?.Invoke(_window.IsVerticalLayout);
            _window.ShowBar();
        }

        public void Hide(string ownerKey)
        {
            if (_disposed || _window == null) return;
            if (!string.Equals(_activeOwnerKey, ownerKey, StringComparison.Ordinal)) return;

            _activeOwnerKey = null;
            _window.HideBar();
        }

        public void ToggleExpand()
        {
            if (_disposed || _window == null || !_window.IsBarVisible) return;
            _window.ToggleExpand();
        }

        public void SetExpanded(bool expanded)
        {
            if (_disposed || _window == null || !_window.IsBarVisible) return;
            _window.SetExpanded(expanded);
        }

        private void EnsureWindow()
        {
            if (_window != null) return;
            _window = new CaiqelleBarWindow();
            _window.OrientationChanged += isVertical => _currentOrientationCallback?.Invoke(isVertical);
            _window.FilesDropped += files => _currentFilesDroppedCallback?.Invoke(files);
            _window.Closed += (_, _) =>
            {
                _window = null;
                _activeOwnerKey = null;
                _currentOrientationCallback = null;
                _currentFilesDroppedCallback = null;
            };
        }

        private void OnSettingsChanged()
        {
            if (_disposed || _window == null) return;
            try
            {
                _window.DispatcherQueue.TryEnqueue(() =>
                {
                    if (_disposed || _window == null) return;
                    _window.ApplyPosition(_settings.CaiqelleBarPosition);
                    if (string.Equals(_activeOwnerKey, "recorder", StringComparison.Ordinal) && !_settings.IsRecorderCaiqelleBarEnabled)
                    {
                        Hide("recorder");
                    }
                });
            }
            catch
            {
            }
        }

        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;
            _settings.CaiqelleBarSettingsChanged -= OnSettingsChanged;
            try
            {
                _window?.Close();
            }
            catch
            {
            }
            _window = null;
            _activeOwnerKey = null;
        }
    }
}