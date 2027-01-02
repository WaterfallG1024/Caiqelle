using Microsoft.UI;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using System;
using System.Runtime.InteropServices;
using WinRT.Interop;
using WinUIEx;

namespace Caiqelle.Views
{
    /// <summary>
    /// 画面右下（タスクバー上）に表示する保存進捗・完了通知トーストウィンドウ。
    /// ActionPillWindow / CaiqelleBarWindow と同じ WindowEx ベースで構築し、キャンセルボタンのクリック応答を確実化する。
    /// </summary>
    public sealed partial class SaveProgressToastWindow : WindowEx
    {
        private const int ToastWidthDip = 416;
        private const int ToastHeightDip = 104;
        private const int EdgeMarginDip = 16;

        private readonly IntPtr _hwnd;
        private readonly AppWindow _appWindow;
        private readonly DispatcherTimer _autoHideTimer;

        private bool _isVisible;
        private bool _isHiding;
        private bool _isClosed;
        private bool _isProgressActive;
        private bool _isCancelRequested;
        private Action? _onCancelConfirmed;
        private ConfirmModalWindow? _cancelConfirmModal;

        public SaveProgressToastWindow()
        {
            this.InitializeComponent();

            this.SystemBackdrop = new WinUIEx.TransparentTintBackdrop(Colors.Transparent);
            if (((App)Application.Current).Services.GetService(typeof(Services.ThemeService)) is Services.ThemeService themeService)
            {
                themeService.RegisterWindow(this, RootGrid);
                if (((App)Application.Current).Services.GetService(typeof(Services.Rendering.FrostBackdropService)) is Services.Rendering.FrostBackdropService frostService)
                {
                    frostService.AttachWindowFrostLayer(this, FrostBackdropLayer, FrostBackdropImage, themeService, darkOpacity: 0.85, lightOpacity: 0.72);
                }
            }

            _hwnd = WindowNative.GetWindowHandle(this);
            var windowId = Win32Interop.GetWindowIdFromWindow(_hwnd);
            _appWindow = AppWindow.GetFromWindowId(windowId);
            _appWindow.IsShownInSwitchers = false;

            if (_appWindow.Presenter is OverlappedPresenter presenter)
            {
                presenter.SetBorderAndTitleBar(false, false);
                presenter.IsMaximizable = false;
                presenter.IsMinimizable = false;
                presenter.IsResizable = false;
                presenter.IsAlwaysOnTop = true;
            }
            this.IsAlwaysOnTop = true;

            int dwnNcrpDisabled = 1;
            NotificationNativeMethods.DwmSetWindowAttribute(_hwnd, 2, ref dwnNcrpDisabled, sizeof(int));
            int doNotRound = 1;
            NotificationNativeMethods.DwmSetWindowAttribute(_hwnd, 33, ref doNotRound, sizeof(int));
            int borderNone = -2;
            NotificationNativeMethods.DwmSetWindowAttribute(_hwnd, 34, ref borderNone, sizeof(int));

            NativeMethods.RemoveWindowBorder(_hwnd);

            const uint WDA_EXCLUDEFROMCAPTURE = 0x00000011;
            NotificationNativeMethods.SetWindowDisplayAffinity(_hwnd, WDA_EXCLUDEFROMCAPTURE);

            // タスクバー非表示かつ表示時にフォーカスを奪わないスタイル（ActionPillWindow と同一構成）
            var exStyle = (long)NotificationNativeMethods.GetWindowLongPtr(_hwnd, NotificationNativeMethods.GWL_EXSTYLE);
            exStyle |= 0x00000080L | 0x08000000L; // WS_EX_TOOLWINDOW | WS_EX_NOACTIVATE
            NotificationNativeMethods.SetWindowLongPtr(_hwnd, NotificationNativeMethods.GWL_EXSTYLE, (IntPtr)exStyle);

            HideToastStoryboard.Completed += (_, _) =>
            {
                if (_isHiding && !_isClosed)
                {
                    _isHiding = false;
                    _isVisible = false;
                    _appWindow.Hide();
                }
            };

            ContentBorder.SizeChanged += (_, _) => UpdateToastRegion();

            this.Closed += (_, _) =>
            {
                _isClosed = true;
                _isVisible = false;
                _autoHideTimer?.Stop();
                CloseCancelConfirmModalIfOpen();
            };

            _autoHideTimer = new DispatcherTimer();
            _autoHideTimer.Tick += AutoHideTimer_Tick;

            PositionBottomRight();
            _appWindow.Hide();
        }

        private void PositionBottomRight()
        {
            if (_isClosed) return;
            double dpiScale = NativeMethods.GetDpiForWindow(_hwnd) / 96.0;
            if (dpiScale <= 0) dpiScale = 1.0;

            int wPx = (int)Math.Round(ToastWidthDip * dpiScale);
            int hPx = (int)Math.Round(ToastHeightDip * dpiScale);
            int marginPx = (int)Math.Round(EdgeMarginDip * dpiScale);

            _appWindow.Resize(new Windows.Graphics.SizeInt32(wPx, hPx));
            var windowId = Win32Interop.GetWindowIdFromWindow(_hwnd);
            var displayArea = DisplayArea.GetFromWindowId(windowId, DisplayAreaFallback.Primary);
            if (displayArea != null)
            {
                var workArea = displayArea.WorkArea;
                int x = workArea.X + workArea.Width - wPx - marginPx;
                int y = workArea.Y + workArea.Height - hPx - marginPx;
                _appWindow.Move(new Windows.Graphics.PointInt32(x, y));
            }
            UpdateToastRegion();
        }

        private void UpdateToastRegion()
        {
            if (_isClosed) return;
            try
            {
                double dpiScale = NativeMethods.GetDpiForWindow(_hwnd) / 96.0;
                if (dpiScale <= 0) dpiScale = 1.0;
                int wPx = (int)Math.Round(ToastWidthDip * dpiScale);
                int hPx = (int)Math.Round(ToastHeightDip * dpiScale);

                IntPtr rgn = CreateRectRgn(0, 0, wPx, hPx);
                if (rgn != IntPtr.Zero)
                {
                    if (SetWindowRgn(_hwnd, rgn, true) == 0)
                    {
                        DeleteObject(rgn);
                    }
                }
            }
            catch { }
        }

        public void ShowProgress(string stageTitle, double progressPercent, Action? onCancelConfirmed)
        {
            if (_isClosed) return;
            if (!_isProgressActive)
            {
                _isCancelRequested = false;
            }
            if (_isCancelRequested) return;

            _autoHideTimer.Stop();
            _onCancelConfirmed = onCancelConfirmed;
            _isProgressActive = true;

            double clamped = Math.Clamp(progressPercent, 0.0, 100.0);
            StageTitleText.Text = stageTitle;
            PercentText.Text = $"{(int)Math.Round(clamped)}%";
            PercentText.Visibility = Visibility.Visible;
            SaveProgressBar.Value = clamped;
            SaveProgressBar.Visibility = Visibility.Visible;

            var targetCancelVis = onCancelConfirmed != null ? Visibility.Visible : Visibility.Collapsed;
            if (CancelButton.Visibility != targetCancelVis)
            {
                CancelButton.Visibility = targetCancelVis;
            }
            if (!CancelButton.IsEnabled)
            {
                CancelButton.IsEnabled = true;
            }

            IconElement.Glyph = "\uE74E";
            SetIconColors("FluentPrimaryContainerGlassBrush", "FluentPrimaryBrush", Colors.CornflowerBlue);

            EnsureShown();
        }

        public void ShowCompletion(string message, bool isSuccess = true, int durationMs = 4000)
        {
            if (_isClosed) return;
            CloseCancelConfirmModalIfOpen();
            _onCancelConfirmed = null;
            _isProgressActive = false;
            _isCancelRequested = false;
            _autoHideTimer.Stop();

            StageTitleText.Text = message;
            PercentText.Visibility = Visibility.Collapsed;
            SaveProgressBar.Visibility = Visibility.Collapsed;
            CancelButton.Visibility = Visibility.Collapsed;

            if (isSuccess)
            {
                IconElement.Glyph = "\uE73E";
                SetIconColors("FuncGreenBgBrush", "FuncGreenBrush", Colors.SpringGreen);
            }
            else
            {
                IconElement.Glyph = "\uE7BA";
                SetIconColors("FluentPrimaryContainerGlassBrush", "FluentPrimaryBrush", Colors.OrangeRed);
            }

            EnsureShown();

            _autoHideTimer.Interval = TimeSpan.FromMilliseconds(Math.Max(1500, durationMs));
            _autoHideTimer.Start();
        }

        public void Dismiss()
        {
            if (_isClosed) return;
            CloseCancelConfirmModalIfOpen();
            _onCancelConfirmed = null;
            _isProgressActive = false;
            _isCancelRequested = false;
            _autoHideTimer.Stop();
            if (_isVisible && !_isHiding)
            {
                _isHiding = true;
                ShowToastStoryboard.Stop();
                HideToastStoryboard.Stop();
                HideToastStoryboard.Begin();
            }
        }

        private void EnsureShown()
        {
            if (_isVisible && !_isHiding)
            {
                // すでに表示中はレイアウト・ウィンドウ座標を触らず、クリック入力を妨害しない
                return;
            }

            _isHiding = false;
            PositionBottomRight();
            _isVisible = true;
            _appWindow.Show(false);
            NotificationNativeMethods.SetWindowPos(_hwnd, new IntPtr(-1), 0, 0, 0, 0, 0x0001 | 0x0002 | 0x0010 | 0x0040);
            HideToastStoryboard.Stop();
            ShowToastStoryboard.Stop();
            ShowToastStoryboard.Begin();
        }

        private void AutoHideTimer_Tick(object? sender, object e)
        {
            _autoHideTimer.Stop();
            if (_isVisible && !_isHiding)
            {
                _isHiding = true;
                ShowToastStoryboard.Stop();
                HideToastStoryboard.Stop();
                HideToastStoryboard.Begin();
            }
        }

        private void CancelButton_Click(object sender, RoutedEventArgs e)
        {
            if (!_isProgressActive || _onCancelConfirmed == null) return;
            if (_cancelConfirmModal != null) return;

            var modal = new ConfirmModalWindow(
                title: "本当にキャンセルしますか",
                message: "現在実行中の音声・文字起こしの保存処理を中断します。処理途中のデータは保存されません。",
                confirmButtonText: "はい（キャンセル）",
                cancelButtonText: "いいえ（続行）",
                onCompleted: confirmed =>
                {
                    _cancelConfirmModal = null;
                    if (confirmed && _isProgressActive)
                    {
                        _isCancelRequested = true;
                        CancelButton.IsEnabled = false;
                        StageTitleText.Text = "キャンセル中...";
                        _onCancelConfirmed?.Invoke();
                    }
                });
            _cancelConfirmModal = modal;
            modal.ShowCentered();
        }

        private void CloseCancelConfirmModalIfOpen()
        {
            var modal = _cancelConfirmModal;
            _cancelConfirmModal = null;
            if (modal != null)
            {
                try { modal.CloseSafely(); } catch { }
            }
        }

        private void SetIconColors(string bgKey, string fgKey, Windows.UI.Color fallbackFg)
        {
            if (Application.Current.Resources.TryGetValue(bgKey, out var bg) && bg is Brush bgBrush)
            {
                IconContainer.Background = bgBrush;
            }
            if (Application.Current.Resources.TryGetValue(fgKey, out var fg) && fg is Brush fgBrush)
            {
                IconElement.Foreground = fgBrush;
            }
            else
            {
                IconElement.Foreground = new SolidColorBrush(fallbackFg);
            }
        }

        [DllImport("gdi32.dll")]
        private static extern IntPtr CreateRectRgn(int nLeftRect, int nTopRect, int nRightRect, int nBottomRect);

        [DllImport("gdi32.dll")]
        private static extern bool DeleteObject(IntPtr hObject);

        [DllImport("user32.dll")]
        private static extern int SetWindowRgn(IntPtr hWnd, IntPtr hRgn, bool bRedraw);
    }
}
