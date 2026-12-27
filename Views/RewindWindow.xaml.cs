using Caiqelle.Services;
using Caiqelle.ViewModels;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Hosting;
using Microsoft.UI.Xaml.Input;
using System;
using System.Numerics;
using System.Runtime.InteropServices;
using Windows.Graphics;

namespace Caiqelle.Views
{
    public sealed partial class RewindWindow : Window
    {
        private readonly RewindService _rewindService;
        private readonly IntPtr _hwnd;
        private readonly AppWindow _appWindow;
        private readonly DispatcherQueueTimer _cursorMonitorFollowTimer;
        private readonly DispatcherQueueTimer _arrowHoldTimer;
        private ulong _currentDisplayId;
        private DateTime _lastMonitorSwitchUtc = DateTime.MinValue;
        private bool _isHiddenForEditor = false;
        private bool _isDialogOpen = false;
        private bool _isClosing = false;
        private double _zoomScale = 1.0;
        private bool _isPanning = false;
        private Windows.Foundation.Point _panStartPoint;
        private double _panStartTranslateX;
        private double _panStartTranslateY;
        private int _activeHoldDirection = 0; // +1: 過去(左), -1: 新しい(右)
        private bool _isArrowHoldInitialDelay = false;
        private DateTime _lastArrowPointerReleaseUtc = DateTime.MinValue;
        public RewindViewModel ViewModel { get; }

        public RewindWindow(RewindService rewindService, EditorWindow editorWindow)
        {
            _rewindService = rewindService;
            ViewModel = new RewindViewModel(rewindService, editorWindow);
            ViewModel.RequestClose = () => this.Close();
            _hwnd = WinRT.Interop.WindowNative.GetWindowHandle(this);
            var windowId = Microsoft.UI.Win32Interop.GetWindowIdFromWindow(_hwnd);
            _appWindow = AppWindow.GetFromWindowId(windowId);

            ViewModel.RequestHideForEditor = () =>
            {
                _isHiddenForEditor = true;
                StopArrowHold();
                _cursorMonitorFollowTimer?.Stop();
                this.Hide();
            };
            ViewModel.RequestShowFromEditor = () =>
            {
                _isHiddenForEditor = false;
                MoveToCursorMonitorAndMaximize(force: true);
                this.Show();
                BringToForeground(_hwnd);
                _cursorMonitorFollowTimer?.Start();
                RootGrid.Focus(FocusState.Programmatic);
            };

            this.InitializeComponent();
            this.SystemBackdrop = new Microsoft.UI.Xaml.Media.MicaBackdrop
            {
                Kind = Microsoft.UI.Composition.SystemBackdrops.MicaKind.BaseAlt
            };
            if (((App)Application.Current).Services.GetService(typeof(Services.ThemeService)) is Services.ThemeService themeService)
            {
                themeService.RegisterWindow(this, RootGrid);
            }
            ExtendsContentIntoTitleBar = true;

            // Button 内部で Handled になる PointerPressed 等を確実に捕捉してボタン長押し連続切替を実現する
            LeftArrowBtn.AddHandler(UIElement.PointerPressedEvent, new PointerEventHandler(LeftArrowBtn_PointerPressed), true);
            LeftArrowBtn.AddHandler(UIElement.PointerReleasedEvent, new PointerEventHandler(ArrowBtn_PointerReleased), true);
            LeftArrowBtn.AddHandler(UIElement.PointerCaptureLostEvent, new PointerEventHandler(ArrowBtn_PointerReleased), true);
            LeftArrowBtn.AddHandler(UIElement.PointerCanceledEvent, new PointerEventHandler(ArrowBtn_PointerReleased), true);
            RightArrowBtn.AddHandler(UIElement.PointerPressedEvent, new PointerEventHandler(RightArrowBtn_PointerPressed), true);
            RightArrowBtn.AddHandler(UIElement.PointerReleasedEvent, new PointerEventHandler(ArrowBtn_PointerReleased), true);
            RightArrowBtn.AddHandler(UIElement.PointerCaptureLostEvent, new PointerEventHandler(ArrowBtn_PointerReleased), true);
            RightArrowBtn.AddHandler(UIElement.PointerCanceledEvent, new PointerEventHandler(ArrowBtn_PointerReleased), true);

            // プレビュー表示前に録画中だった場合のみ一時停止・復帰を制御する（手動一時停止を解除しない）
            bool wasRewindActive = _rewindService is { IsRunning: true, IsPaused: false };
            if (wasRewindActive)
            {
                _rewindService.Pause();
            }

            string iconPath = System.IO.Path.Combine(AppContext.BaseDirectory, "Assets", "Caiqelle.ico");
            if (System.IO.File.Exists(iconPath))
            {
                try { _appWindow.SetIcon(iconPath); } catch { }
            }

            if (_appWindow.Presenter is OverlappedPresenter presenter)
            {
                presenter.IsAlwaysOnTop = true;
            }

            // カーソルがあるアクティブなモニターへ配置して最大化
            MoveToCursorMonitorAndMaximize(force: true);

            // OS レベルで本ウィンドウを画面キャプチャから除外
            const uint WDA_EXCLUDEFROMCAPTURE = 0x00000011;
            SetWindowDisplayAffinity(_hwnd, WDA_EXCLUDEFROMCAPTURE);

            _cursorMonitorFollowTimer = DispatcherQueue.CreateTimer();
            _cursorMonitorFollowTimer.Interval = TimeSpan.FromMilliseconds(350);
            _cursorMonitorFollowTimer.Tick += (_, _) => FollowCursorMonitorIfNeeded();
            _cursorMonitorFollowTimer.Start();

            _arrowHoldTimer = DispatcherQueue.CreateTimer();
            _arrowHoldTimer.Tick += (_, _) => OnArrowHoldTimerTick();

            _appWindow.Changed += (s, args) =>
            {
                if (_isClosing || !wasRewindActive) return;

                if ((args.DidPresenterChange || args.DidSizeChange || args.DidVisibilityChange)
                    && s.Presenter is OverlappedPresenter op)
                {
                    if (op.State == OverlappedPresenterState.Minimized)
                    {
                        _rewindService.Resume();
                    }
                    else
                    {
                        _rewindService.Pause();
                    }
                }
            };

            this.Activated += (_, args) =>
            {
                if (args.WindowActivationState == WindowActivationState.Deactivated)
                {
                    StopArrowHold();
                }
            };

            this.VisibilityChanged += (s, args) =>
            {
                if (_isClosing || _isHiddenForEditor || !wasRewindActive) return;

                if (!args.Visible)
                {
                    StopArrowHold();
                    _rewindService.Resume();
                }
                else
                {
                    _rewindService.Pause();
                }
            };

            this.Closed += (s, e) =>
            {
                _isClosing = true;
                StopArrowHold();
                _cursorMonitorFollowTimer.Stop();
                if (wasRewindActive)
                {
                    _rewindService.Resume();
                }
                ViewModel.ClearFrames();
            };

            ViewModel.LoadFrames();
            BringToForeground(_hwnd);
            RootGrid.Loaded += (s, e) => RootGrid.Focus(FocusState.Programmatic);
            RootGrid.Focus(FocusState.Programmatic);
        }

        private void MoveToCursorMonitorAndMaximize(bool force)
        {
            if (_isClosing) return;
            DisplayArea? targetDisplay = null;
            if (NativeMethods.GetCursorPos(out var cursorPos))
            {
                targetDisplay = DisplayArea.GetFromPoint(
                    new PointInt32(cursorPos.X, cursorPos.Y),
                    DisplayAreaFallback.Primary);
            }
            targetDisplay ??= DisplayArea.Primary;
            if (targetDisplay == null) return;

            if (!force && targetDisplay.DisplayId.Value == _currentDisplayId)
            {
                return;
            }

            var workArea = targetDisplay.WorkArea;
            if (_appWindow.Presenter is OverlappedPresenter op)
            {
                if (op.State == OverlappedPresenterState.Maximized)
                {
                    op.Restore();
                }
                int moveW = Math.Max(320, Math.Min(1000, workArea.Width - 80));
                int moveH = Math.Max(240, Math.Min(700, workArea.Height - 80));
                int moveX = workArea.X + Math.Max(0, (workArea.Width - moveW) / 2);
                int moveY = workArea.Y + Math.Max(0, (workArea.Height - moveH) / 2);
                _appWindow.MoveAndResize(new RectInt32(moveX, moveY, moveW, moveH));
                op.Maximize();
            }
            else
            {
                _appWindow.MoveAndResize(workArea);
            }

            _currentDisplayId = targetDisplay.DisplayId.Value;
            _lastMonitorSwitchUtc = DateTime.UtcNow;
        }

        private void FollowCursorMonitorIfNeeded()
        {
            if (_isClosing || _isHiddenForEditor || _isPanning || _isDialogOpen || _activeHoldDirection != 0)
            {
                return;
            }
            if ((DateTime.UtcNow - _lastMonitorSwitchUtc).TotalMilliseconds < 350)
            {
                return;
            }
            if (_appWindow.Presenter is OverlappedPresenter op && op.State == OverlappedPresenterState.Minimized)
            {
                return;
            }
            MoveToCursorMonitorAndMaximize(force: false);
        }

        private void LeftArrowBtn_PointerPressed(object sender, PointerRoutedEventArgs e)
        {
            if (!ViewModel.CanGoOlder) return;
            if (e.Pointer.PointerDeviceType == Microsoft.UI.Input.PointerDeviceType.Mouse &&
                !e.GetCurrentPoint(LeftArrowBtn).Properties.IsLeftButtonPressed)
            {
                return;
            }
            StartArrowHold(direction: 1);
        }

        private void RightArrowBtn_PointerPressed(object sender, PointerRoutedEventArgs e)
        {
            if (!ViewModel.CanGoNewer) return;
            if (e.Pointer.PointerDeviceType == Microsoft.UI.Input.PointerDeviceType.Mouse &&
                !e.GetCurrentPoint(RightArrowBtn).Properties.IsLeftButtonPressed)
            {
                return;
            }
            StartArrowHold(direction: -1);
        }

        private void ArrowBtn_PointerReleased(object sender, PointerRoutedEventArgs e)
        {
            StopArrowHold();
        }

        private void LeftArrowBtn_Click(object sender, RoutedEventArgs e)
        {
            if ((DateTime.UtcNow - _lastArrowPointerReleaseUtc).TotalMilliseconds < 250)
            {
                return;
            }
            ViewModel.Navigate(1);
        }

        private void RightArrowBtn_Click(object sender, RoutedEventArgs e)
        {
            if ((DateTime.UtcNow - _lastArrowPointerReleaseUtc).TotalMilliseconds < 250)
            {
                return;
            }
            ViewModel.Navigate(-1);
        }

        private void StartArrowHold(int direction)
        {
            _activeHoldDirection = direction;
            _isArrowHoldInitialDelay = true;
            ViewModel.Navigate(direction);

            _arrowHoldTimer.Stop();
            _arrowHoldTimer.Interval = TimeSpan.FromMilliseconds(220);
            _arrowHoldTimer.Start();
        }

        private void OnArrowHoldTimerTick()
        {
            if (_isClosing || _activeHoldDirection == 0)
            {
                StopArrowHold();
                return;
            }

            if ((_activeHoldDirection > 0 && !ViewModel.CanGoOlder) ||
                (_activeHoldDirection < 0 && !ViewModel.CanGoNewer))
            {
                StopArrowHold();
                return;
            }

            if (_isArrowHoldInitialDelay)
            {
                _isArrowHoldInitialDelay = false;
                _arrowHoldTimer.Interval = TimeSpan.FromMilliseconds(65);
            }

            ViewModel.Navigate(_activeHoldDirection);
        }

        private void StopArrowHold()
        {
            if (_activeHoldDirection != 0)
            {
                _lastArrowPointerReleaseUtc = DateTime.UtcNow;
            }
            _activeHoldDirection = 0;
            _isArrowHoldInitialDelay = false;
            _arrowHoldTimer?.Stop();
        }

        private void Window_PointerWheelChanged(object sender, PointerRoutedEventArgs e)
        {
            var ctrlState = Microsoft.UI.Input.InputKeyboardSource.GetKeyStateForCurrentThread(Windows.System.VirtualKey.Control);
            bool isCtrl = (ctrlState & Windows.UI.Core.CoreVirtualKeyStates.Down) == Windows.UI.Core.CoreVirtualKeyStates.Down
                       || e.KeyModifiers.HasFlag(Windows.System.VirtualKeyModifiers.Control);
            var properties = e.GetCurrentPoint(this.Content).Properties;

            if (isCtrl)
            {
                double delta = properties.MouseWheelDelta > 0 ? 0.25 : -0.25;
                ApplyZoomScale(_zoomScale + delta);
                e.Handled = true;
                return;
            }

            if (_zoomScale > 1.01 && properties.IsHorizontalMouseWheel)
            {
                PreviewTransform.TranslateX -= properties.MouseWheelDelta * 0.5;
                ClampPreviewTranslation();
                e.Handled = true;
                return;
            }

            ViewModel.Navigate(properties.MouseWheelDelta > 0 ? -1 : 1);
            e.Handled = true;
        }

        private void PreviewViewport_ManipulationDelta(object sender, ManipulationDeltaRoutedEventArgs e)
        {
            if (Math.Abs(e.Delta.Scale - 1.0f) > 0.001f)
            {
                ApplyZoomScale(_zoomScale * e.Delta.Scale);
            }
            if (_zoomScale > 1.01 && (Math.Abs(e.Delta.Translation.X) > 0.1 || Math.Abs(e.Delta.Translation.Y) > 0.1))
            {
                PreviewTransform.TranslateX += e.Delta.Translation.X;
                PreviewTransform.TranslateY += e.Delta.Translation.Y;
                ClampPreviewTranslation();
            }
            e.Handled = true;
        }

        private void ApplyZoomScale(double newScale)
        {
            _zoomScale = Math.Clamp(newScale, 1.0, 5.0);
            PreviewTransform.ScaleX = _zoomScale;
            PreviewTransform.ScaleY = _zoomScale;
            if (_zoomScale <= 1.01)
            {
                PreviewTransform.TranslateX = 0;
                PreviewTransform.TranslateY = 0;
            }
            else
            {
                ClampPreviewTranslation();
            }
            ZoomResetBtn.Content = $"{(int)Math.Round(_zoomScale * 100)}%";
        }

        private void Grid_PreviewKeyDown(object sender, KeyRoutedEventArgs e)
        {
            // コンボボックス展開中はリスト選択用の矢印キーを優先する
            if (MonitorComboBox != null && MonitorComboBox.IsDropDownOpen) return;

            if (e.Key == Windows.System.VirtualKey.Left)
            {
                ViewModel.Navigate(1);
                e.Handled = true;
            }
            else if (e.Key == Windows.System.VirtualKey.Right)
            {
                ViewModel.Navigate(-1);
                e.Handled = true;
            }
        }

        private void Grid_KeyDown(object sender, KeyRoutedEventArgs e)
        {
            var ctrlState = Microsoft.UI.Input.InputKeyboardSource.GetKeyStateForCurrentThread(Windows.System.VirtualKey.Control);
            bool isCtrl = (ctrlState & Windows.UI.Core.CoreVirtualKeyStates.Down) == Windows.UI.Core.CoreVirtualKeyStates.Down;

            if (isCtrl && e.Key == Windows.System.VirtualKey.C)
            {
                ViewModel.CopyToClipboardCommand.Execute(null);
                e.Handled = true;
            }
            else if (isCtrl && e.Key == Windows.System.VirtualKey.S)
            {
                ViewModel.SaveCommand.Execute(null);
                e.Handled = true;
            }
            else if (e.Key == Windows.System.VirtualKey.Left) { ViewModel.Navigate(1); e.Handled = true; }
            else if (e.Key == Windows.System.VirtualKey.Right) { ViewModel.Navigate(-1); e.Handled = true; }
            else if (e.Key == Windows.System.VirtualKey.Enter) { ViewModel.OpenInEditorCommand.Execute(null); e.Handled = true; }
            else if (e.Key == Windows.System.VirtualKey.Escape) { ViewModel.CloseCommand.Execute(null); e.Handled = true; }
        }

        private void PreviewViewport_SizeChanged(object sender, SizeChangedEventArgs e)
        {
            PreviewViewport.Clip = new Microsoft.UI.Xaml.Media.RectangleGeometry
            {
                Rect = new Windows.Foundation.Rect(0, 0, e.NewSize.Width, e.NewSize.Height)
            };
            ClampPreviewTranslation();
        }

        private void ZoomResetBtn_Click(object sender, RoutedEventArgs e)
        {
            _zoomScale = 1.0;
            PreviewTransform.ScaleX = 1.0;
            PreviewTransform.ScaleY = 1.0;
            PreviewTransform.TranslateX = 0;
            PreviewTransform.TranslateY = 0;
            ZoomResetBtn.Content = "100%";
        }

        private async void ResetBufferBtn_Click(object sender, RoutedEventArgs e)
        {
            if (RootGrid.XamlRoot == null || _isDialogOpen) return;
            _isDialogOpen = true;
            StopArrowHold();
            try
            {
                var dialog = new Microsoft.UI.Xaml.Controls.ContentDialog
                {
                    Title = "本当に削除しますか？",
                    Content = "現在メモリ上に保持されている画面リワインドの録画データをすべて削除します。この操作は取り消せません。",
                    PrimaryButtonText = "削除する",
                    CloseButtonText = "キャンセル",
                    DefaultButton = Microsoft.UI.Xaml.Controls.ContentDialogButton.Close,
                    XamlRoot = RootGrid.XamlRoot,
                    RequestedTheme = RootGrid.ActualTheme
                };

                var result = await dialog.ShowAsync();
                if (result == Microsoft.UI.Xaml.Controls.ContentDialogResult.Primary)
                {
                    ZoomResetBtn_Click(sender, e);
                    ViewModel.ResetRecordedFrames();
                }
            }
            finally
            {
                _isDialogOpen = false;
            }
        }

        private void PreviewViewport_PointerPressed(object sender, PointerRoutedEventArgs e)
        {
            // タッチ・タッチパッドのピンチ／パンは ManipulationDelta に委ね、マウスのみ自前ドラッグでパンする
            if (e.Pointer.PointerDeviceType != Microsoft.UI.Input.PointerDeviceType.Mouse) return;
            var ptr = e.GetCurrentPoint(PreviewViewport);
            if (!ptr.Properties.IsLeftButtonPressed) return;

            _isPanning = true;
            _panStartPoint = ptr.Position;
            _panStartTranslateX = PreviewTransform.TranslateX;
            _panStartTranslateY = PreviewTransform.TranslateY;
            PreviewViewport.CapturePointer(e.Pointer);
            e.Handled = true;
        }

        private void PreviewViewport_PointerMoved(object sender, PointerRoutedEventArgs e)
        {
            if (!_isPanning || e.Pointer.PointerDeviceType != Microsoft.UI.Input.PointerDeviceType.Mouse) return;
            var pos = e.GetCurrentPoint(PreviewViewport).Position;
            PreviewTransform.TranslateX = _panStartTranslateX + (pos.X - _panStartPoint.X);
            PreviewTransform.TranslateY = _panStartTranslateY + (pos.Y - _panStartPoint.Y);
            ClampPreviewTranslation();
            e.Handled = true;
        }

        private void PreviewViewport_PointerReleased(object sender, PointerRoutedEventArgs e)
        {
            if (!_isPanning || e.Pointer.PointerDeviceType != Microsoft.UI.Input.PointerDeviceType.Mouse) return;
            _isPanning = false;
            PreviewViewport.ReleasePointerCapture(e.Pointer);
            e.Handled = true;
        }

        private void PreviewViewport_PointerCaptureLost(object sender, PointerRoutedEventArgs e)
        {
            _isPanning = false;
        }

        private void ClampPreviewTranslation()
        {
            if (_zoomScale <= 1.01)
            {
                PreviewTransform.TranslateX = 0;
                PreviewTransform.TranslateY = 0;
                return;
            }
            double maxX = Math.Max(0, PreviewViewport.ActualWidth * (_zoomScale - 1.0) * 0.5);
            double maxY = Math.Max(0, PreviewViewport.ActualHeight * (_zoomScale - 1.0) * 0.5);
            PreviewTransform.TranslateX = Math.Clamp(PreviewTransform.TranslateX, -maxX, maxX);
            PreviewTransform.TranslateY = Math.Clamp(PreviewTransform.TranslateY, -maxY, maxY);
        }

        private void ActionBtn_PointerEntered(object sender, PointerRoutedEventArgs e)
            => AnimationHelper.OnPointerEnteredScale(sender, e);

        private void ActionBtn_PointerExited(object sender, PointerRoutedEventArgs e)
            => AnimationHelper.OnPointerExitedScale(sender, e);

        private void ActionBtn_PointerPressed(object sender, PointerRoutedEventArgs e)
            => AnimationHelper.OnPointerPressedScale(sender, e);

        private void ActionBtn_PointerReleased(object sender, PointerRoutedEventArgs e)
            => AnimationHelper.OnPointerReleasedScale(sender, e);

        private static void BringToForeground(IntPtr hWnd)
        {
            IntPtr fgHwnd = GetForegroundWindow();
            uint curThreadId = GetCurrentThreadId();
            uint fgThreadId = fgHwnd != IntPtr.Zero ? GetWindowThreadProcessId(fgHwnd, IntPtr.Zero) : 0;

            bool attached = false;
            if (fgThreadId != 0 && fgThreadId != curThreadId)
            {
                attached = AttachThreadInput(curThreadId, fgThreadId, true);
            }

            try
            {
                ShowWindow(hWnd, SW_SHOWMAXIMIZED);
                SetWindowPos(hWnd, new IntPtr(-1) /* HWND_TOPMOST */, 0, 0, 0, 0,
                    0x0001 /* SWP_NOMOVE */ | 0x0002 /* SWP_NOSIZE */ | 0x0040 /* SWP_SHOWWINDOW */);
                BringWindowToTop(hWnd);
                SetForegroundWindow(hWnd);
            }
            finally
            {
                if (attached)
                {
                    AttachThreadInput(curThreadId, fgThreadId, false);
                }
            }
        }

        private const int SW_SHOWMAXIMIZED = 3;

        [DllImport("user32.dll")]
        private static extern IntPtr GetForegroundWindow();

        [DllImport("user32.dll")]
        private static extern uint GetWindowThreadProcessId(IntPtr hWnd, IntPtr lpdwProcessId);

        [DllImport("kernel32.dll")]
        private static extern uint GetCurrentThreadId();

        [DllImport("user32.dll")]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool AttachThreadInput(uint idAttach, uint idAttachTo, [MarshalAs(UnmanagedType.Bool)] bool fAttach);

        [DllImport("user32.dll")]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool BringWindowToTop(IntPtr hWnd);

        [DllImport("user32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool SetWindowPos(IntPtr hWnd, IntPtr hWndInsertAfter, int X, int Y, int cx, int cy, uint uFlags);

        [DllImport("user32.dll")]
        private static extern bool SetWindowDisplayAffinity(IntPtr hWnd, uint dwAffinity);

        [DllImport("user32.dll")]
        private static extern bool SetForegroundWindow(IntPtr hWnd);

        [DllImport("user32.dll")]
        private static extern bool ShowWindow(IntPtr hWnd, int nCmdShow);
    }
}
