using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media.Imaging;
using System;
using System.Drawing;
using System.Drawing.Imaging;
using System.IO;
using System.Runtime.InteropServices;
using Windows.Graphics.Imaging;
using Windows.Storage.Streams;
using WinRT.Interop;
using Microsoft.UI;

namespace Caiqelle.Views
{
    public sealed partial class PinWindow : Window
    {
        private AppWindow _appWindow;
        private byte[] _imageBytes;
        private readonly PinToolbarWindow _toolbarWindow;

        public PinWindow(byte[] imageBytes)
        {
            this.InitializeComponent();
            if (((App)Application.Current).Services.GetService(typeof(Services.ThemeService)) is Services.ThemeService themeService)
            {
                themeService.RegisterWindow(this, RootGrid);
            }
            var hWndForIcon = WinRT.Interop.WindowNative.GetWindowHandle(this);
            var windowIdForIcon = Microsoft.UI.Win32Interop.GetWindowIdFromWindow(hWndForIcon);
            var appWindowForIcon = Microsoft.UI.Windowing.AppWindow.GetFromWindowId(windowIdForIcon);
            string iconPath = System.IO.Path.Combine(AppContext.BaseDirectory, "Assets", "Caiqelle.ico");
            if (System.IO.File.Exists(iconPath))
            {
                try { appWindowForIcon.SetIcon(iconPath); } catch { }
            }
            _imageBytes = imageBytes;

            var hWnd = WindowNative.GetWindowHandle(this);
            WindowId wndId = Microsoft.UI.Win32Interop.GetWindowIdFromWindow(hWnd);
            _appWindow = AppWindow.GetFromWindowId(wndId);

            // Hide default title bar
            ExtendsContentIntoTitleBar = true;
            SetTitleBar(RootGrid);

            // Always on Top
            if (_appWindow.Presenter is OverlappedPresenter presenter)
            {
                presenter.IsAlwaysOnTop = true;
                presenter.IsMaximizable = false;
                presenter.IsMinimizable = false;
                presenter.SetBorderAndTitleBar(true, false);
            }

            // Size window to fit image roughly, constrained to max size
            int targetWidth = 800;
            int targetHeight = 600;

            try
            {
                using var ms = new MemoryStream(_imageBytes);
                using var tempBmp = new Bitmap(ms);
                targetWidth = tempBmp.Width;
                targetHeight = tempBmp.Height;
            }
            catch { }

            // Add a little padding or scale if too large
            if (targetWidth > 1200) targetWidth = 1200;
            if (targetHeight > 1000) targetHeight = 1000;

            _appWindow.Resize(new Windows.Graphics.SizeInt32(targetWidth, targetHeight));

            LoadImage();
            _toolbarWindow = new PinToolbarWindow(isLivePin: false);
            _toolbarWindow.CopyRequested += () => CopyBtn_Click(this, new RoutedEventArgs());
            _toolbarWindow.SaveRequested += () => SaveBtn_Click(this, new RoutedEventArgs());
            _toolbarWindow.CloseRequested += () => CloseBtn_Click(this, new RoutedEventArgs());

            _appWindow.Changed += (_, args) =>
            {
                if (args.DidPositionChange || args.DidSizeChange)
                {
                    _toolbarWindow.UpdatePosition(new Windows.Graphics.RectInt32(
                        _appWindow.Position.X, _appWindow.Position.Y,
                        _appWindow.Size.Width, _appWindow.Size.Height));
                }
            };
            this.Closed += (_, _) => _toolbarWindow.SafeClose();
            this.Activated += (s, e) => RootGrid.Focus(FocusState.Programmatic);
        }

        private async void LoadImage()
        {
            try
            {
                using var randomAccessStream = new InMemoryRandomAccessStream();
                using var outputStream = randomAccessStream.GetOutputStreamAt(0);
                using var dataWriter = new DataWriter(outputStream);
                dataWriter.WriteBytes(_imageBytes);
                await dataWriter.StoreAsync();
                await outputStream.FlushAsync();
                randomAccessStream.Seek(0);

                var bitmapImage = new BitmapImage();
                await bitmapImage.SetSourceAsync(randomAccessStream);
                PinnedImage.Source = bitmapImage;
            }
            catch { }
        }

        private void RootGrid_PointerEntered(object sender, PointerRoutedEventArgs e)
        {
            _toolbarWindow.NotifyParentPointerEntered(new Windows.Graphics.RectInt32(
                _appWindow.Position.X, _appWindow.Position.Y,
                _appWindow.Size.Width, _appWindow.Size.Height));
        }

        private void RootGrid_PointerExited(object sender, PointerRoutedEventArgs e)
        {
            _toolbarWindow.NotifyParentPointerExited();
        }

        private void CloseBtn_Click(object sender, RoutedEventArgs e)
        {
            this.Close();
        }

        private async void SaveBtn_Click(object sender, RoutedEventArgs e)
        {
            try
            {
                if (_imageBytes != null && _imageBytes.Length > 0)
                {
                    var app = (App)Application.Current;
                    if (app.CaptureManager != null)
                    {
                        await app.CaptureManager.ShowFolderSelectionAsync(_imageBytes);
                    }
                }
            }
            catch (Exception ex)
            {
                System.Diagnostics.Debug.WriteLine($"[PinWindow] SaveBtn_Click error: {ex.Message}");
            }
        }

        private async void CopyBtn_Click(object sender, RoutedEventArgs e)
        {
            try
            {
                if (_imageBytes != null && _imageBytes.Length > 0)
                {
                    var clipboardService = Microsoft.Extensions.DependencyInjection.ServiceProviderServiceExtensions.GetRequiredService<Services.ClipboardService>(((App)Application.Current).Services);
                    await clipboardService.CopyImageAsync(_imageBytes, showNotification: true, DispatcherQueue);
                }
            }
            catch (Exception ex)
            {
                System.Diagnostics.Debug.WriteLine($"[PinWindow] CopyBtn_Click error: {ex.Message}");
            }
        }

        // To allow dragging even if SetTitleBar is tricky with opacity sliders
        [DllImport("user32.dll")]
        public static extern int SendMessage(IntPtr hWnd, int Msg, int wParam, int lParam);
        [DllImport("user32.dll")]
        public static extern bool ReleaseCapture();
        public const int WM_NCLBUTTONDOWN = 0xA1;
        public const int HT_CAPTION = 0x2;

        private void RootGrid_PointerPressed(object sender, PointerRoutedEventArgs e)
        {
            // Only drag if not clicking on the overlay
            if (e.OriginalSource is Microsoft.UI.Xaml.Shapes.Rectangle || e.OriginalSource is Microsoft.UI.Xaml.Controls.Image)
            {
                var hWnd = WindowNative.GetWindowHandle(this);
                ReleaseCapture();
                SendMessage(hWnd, WM_NCLBUTTONDOWN, HT_CAPTION, 0);
            }
        }
    }
}
