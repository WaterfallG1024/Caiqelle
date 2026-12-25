using Microsoft.UI;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using System;
using Windows.System;

namespace Caiqelle.Views
{
    /// <summary>
    /// 画面中央に最前面表示する軽量な独立確認モーダルウィンドウ。
    /// 小さなトーストやカプセル領域内で ContentDialog が見切れるのを防ぐために使用する。
    /// </summary>
    public sealed class ConfirmModalWindow : Window
    {
        private readonly Action<bool> _onCompleted;
        private readonly IntPtr _modalHwnd;
        private readonly AppWindow _modalAppWindow;
        private bool _completed;

        public ConfirmModalWindow(
            string title,
            string message,
            string confirmButtonText,
            string cancelButtonText,
            Action<bool> onCompleted)
        {
            _onCompleted = onCompleted;
            Title = title;
            this.SystemBackdrop = new DesktopAcrylicBackdrop();

            var root = new Grid
            {
                Padding = new Thickness(22, 20, 22, 18),
                RowSpacing = 14
            };
            root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            root.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
            root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });

            var titlePanel = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
            titlePanel.Children.Add(new FontIcon
            {
                FontFamily = new FontFamily("Segoe Fluent Icons"),
                Glyph = "\uE7BA",
                FontSize = 18,
                VerticalAlignment = VerticalAlignment.Center
            });
            titlePanel.Children.Add(new TextBlock
            {
                Text = title,
                FontSize = 16,
                FontWeight = Microsoft.UI.Text.FontWeights.SemiBold,
                VerticalAlignment = VerticalAlignment.Center
            });
            Grid.SetRow(titlePanel, 0);
            root.Children.Add(titlePanel);

            var messageText = new TextBlock
            {
                Text = message,
                FontSize = 13,
                TextWrapping = TextWrapping.Wrap,
                Opacity = 0.85,
                VerticalAlignment = VerticalAlignment.Center
            };
            Grid.SetRow(messageText, 1);
            root.Children.Add(messageText);

            var btnGrid = new Grid { ColumnSpacing = 8 };
            btnGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            btnGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

            var yesBtn = new Button
            {
                Content = confirmButtonText,
                HorizontalAlignment = HorizontalAlignment.Stretch,
                CornerRadius = new CornerRadius(6),
                Padding = new Thickness(12, 7, 12, 7),
                UseSystemFocusVisuals = false
            };
            yesBtn.Click += (_, _) => CompleteAndClose(true);

            var noBtn = new Button
            {
                Content = cancelButtonText,
                HorizontalAlignment = HorizontalAlignment.Stretch,
                CornerRadius = new CornerRadius(6),
                Padding = new Thickness(12, 7, 12, 7),
                UseSystemFocusVisuals = false
            };
            if (Application.Current.Resources.TryGetValue("FluentFilledPrimaryButtonStyle", out var primaryStyle) && primaryStyle is Style st)
            {
                noBtn.Style = st;
            }
            noBtn.Click += (_, _) => CompleteAndClose(false);

            Grid.SetColumn(yesBtn, 0);
            Grid.SetColumn(noBtn, 1);
            btnGrid.Children.Add(yesBtn);
            btnGrid.Children.Add(noBtn);
            Grid.SetRow(btnGrid, 2);
            root.Children.Add(btnGrid);

            root.KeyDown += (_, e) =>
            {
                if (e.Key == VirtualKey.Escape)
                {
                    e.Handled = true;
                    CompleteAndClose(false);
                }
            };

            Content = root;
            if (((App)Application.Current).Services.GetService(typeof(Services.ThemeService)) is Services.ThemeService themeService)
            {
                themeService.RegisterWindow(this, root);
            }

            _modalHwnd = WinRT.Interop.WindowNative.GetWindowHandle(this);
            var windowId = Win32Interop.GetWindowIdFromWindow(_modalHwnd);
            _modalAppWindow = AppWindow.GetFromWindowId(windowId);
            _modalAppWindow.IsShownInSwitchers = false;

            if (_modalAppWindow.Presenter is OverlappedPresenter presenter)
            {
                presenter.SetBorderAndTitleBar(false, false);
                presenter.IsMaximizable = false;
                presenter.IsMinimizable = false;
                presenter.IsResizable = false;
                presenter.IsAlwaysOnTop = true;
            }

            int roundPref = 2; // DWMWCP_ROUND
            NotificationNativeMethods.DwmSetWindowAttribute(_modalHwnd, 33, ref roundPref, sizeof(int));
            NotificationNativeMethods.RemoveWindowBorder(_modalHwnd);

            const uint WDA_EXCLUDEFROMCAPTURE = 0x00000011;
            NotificationNativeMethods.SetWindowDisplayAffinity(_modalHwnd, WDA_EXCLUDEFROMCAPTURE);

            this.Closed += (_, _) =>
            {
                if (!_completed)
                {
                    _completed = true;
                    _onCompleted(false);
                }
            };
        }

        public void ShowCentered()
        {
            double dpiScale = NativeMethods.GetDpiForWindow(_modalHwnd) / 96.0;
            if (dpiScale <= 0) dpiScale = 1.0;

            int wPx = (int)Math.Round(390 * dpiScale);
            int hPx = (int)Math.Round(182 * dpiScale);

            var windowId = Win32Interop.GetWindowIdFromWindow(_modalHwnd);
            var displayArea = DisplayArea.GetFromWindowId(windowId, DisplayAreaFallback.Primary) ?? DisplayArea.Primary;
            int x = 100;
            int y = 100;
            if (displayArea != null)
            {
                var workArea = displayArea.WorkArea;
                x = workArea.X + (workArea.Width - wPx) / 2;
                y = workArea.Y + (workArea.Height - hPx) / 2;
            }

            // フレームレス化直後に AppWindow.Resize が無視され巨大化するのを防ぐため MoveAndResize と SetWindowPos の両方でサイズを厳密固定する
            _modalAppWindow.MoveAndResize(new Windows.Graphics.RectInt32(x, y, wPx, hPx));
            const uint SWP_SHOWWINDOW = 0x0040;
            NotificationNativeMethods.SetWindowPos(_modalHwnd, new IntPtr(-1), x, y, wPx, hPx, SWP_SHOWWINDOW);

            this.Activate();
            NotificationNativeMethods.SetWindowPos(_modalHwnd, new IntPtr(-1), x, y, wPx, hPx, SWP_SHOWWINDOW);
            NativeMethods.SetForegroundWindow(_modalHwnd);
        }

        public void CloseSafely()
        {
            _completed = true;
            this.Close();
        }

        private void CompleteAndClose(bool confirmed)
        {
            if (_completed) return;
            _completed = true;
            try { this.Close(); } catch { }
            _onCompleted(confirmed);
        }
    }
}
