using System;
using System.Runtime.InteropServices;
using Caiqelle.Services;
using Caiqelle.ViewModels;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Input;
using WinRT.Interop;

namespace Caiqelle.Views
{
    public sealed partial class AudioRewindWindow : Window
    {
        public AudioRewindViewModel ViewModel { get; }

        private readonly IntPtr _hwnd;
        private readonly AppWindow _appWindow;
        private readonly ThemeService? _themeService;
        private bool _isSyncingSeekSlider;

        [DllImport("user32.dll")]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool SetForegroundWindow(IntPtr hWnd);

        [DllImport("user32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool SetWindowPos(IntPtr hWnd, IntPtr hWndInsertAfter, int X, int Y, int cx, int cy, uint uFlags);

        public AudioRewindWindow()
        {
            var app = (App)Application.Current;
            ViewModel = app.Services.GetRequiredService<AudioRewindViewModel>();
            _themeService = app.Services.GetService<ThemeService>();

            InitializeComponent();

            SystemBackdrop = new Microsoft.UI.Xaml.Media.DesktopAcrylicBackdrop();
            _themeService?.RegisterWindow(this, RootGrid);

            _hwnd = WindowNative.GetWindowHandle(this);
            var windowId = Microsoft.UI.Win32Interop.GetWindowIdFromWindow(_hwnd);
            _appWindow = AppWindow.GetFromWindowId(windowId);

            if (_appWindow.Presenter is OverlappedPresenter presenter)
            {
                presenter.SetBorderAndTitleBar(false, false);
                presenter.IsMaximizable = false;
                presenter.IsMinimizable = false;
                presenter.IsResizable = false;
                presenter.IsAlwaysOnTop = true;
            }

            // Windows 11 標準角丸＆フレーム拡張
            int cornerPref = 2; // DWMWCP_ROUND
            NativeMethods.DwmSetWindowAttribute(_hwnd, 33, ref cornerPref, sizeof(int));
            var margins = new NativeMethods.MARGINS { cxLeftWidth = -1, cxRightWidth = -1, cyTopHeight = -1, cyBottomHeight = -1 };
            NativeMethods.DwmExtendFrameIntoClientArea(_hwnd, ref margins);
            NativeMethods.RemoveWindowBorder(_hwnd);

            // 初期サイズ（シークバー込みで余裕のある 792x500）とモニター中央配置
            double dpiScale = NativeMethods.GetDpiForWindow(_hwnd) / 96.0;
            if (dpiScale <= 0) dpiScale = 1.0;
            int width = (int)Math.Round(792 * dpiScale);
            int height = (int)Math.Round(500 * dpiScale);
            _appWindow.Resize(new Windows.Graphics.SizeInt32(width, height));

            var displayArea = DisplayArea.GetFromWindowId(windowId, DisplayAreaFallback.Primary);
            if (displayArea != null)
            {
                var wa = displayArea.WorkArea;
                _appWindow.Move(new Windows.Graphics.PointInt32(
                    wa.X + (wa.Width - width) / 2,
                    wa.Y + (wa.Height - height) / 2));
            }

            // 録音ソース SelectorBar の初期選択を同期
            SourceSelectorBar.SelectedItem = ViewModel.SelectedSourceIndex switch
            {
                1 => SourceItemMic,
                2 => SourceItemBoth,
                _ => SourceItemSystem
            };

            // 波形キャンバスと ViewModel を接続し、One UI 風 60fps 描画を開始
            WaveformCanvas.IsDarkTheme = _themeService?.IsDarkActive ?? true;
            WaveformCanvas.HeadScrubbedFromEnd += ViewModel.OnCanvasHeadScrubbed;
            WaveformCanvas.EditorTrimChangedFromStart += ViewModel.OnCanvasEditorTrimChanged;
            WaveformCanvas.EditorZoomChanged += OnEditorZoomChanged;
            ViewModel.WaveformStateUpdated += WaveformCanvas.UpdateState;
            ViewModel.PropertyChanged += OnViewModelPropertyChanged;

            StartRecordingDotPulseAnimation();
            WaveformCanvas.StartAnimation();

            if (_themeService != null)
            {
                _themeService.AppThemeChanged += OnAppThemeChanged;
            }

            Closed += OnWindowClosed;
            ViewModel.StartUiPolling(DispatcherQueue);
        }

        private void StartRecordingDotPulseAnimation()
        {
            var visual = Microsoft.UI.Xaml.Hosting.ElementCompositionPreview.GetElementVisual(RecordingPulseRing);
            var compositor = visual.Compositor;
            visual.CenterPoint = new System.Numerics.Vector3(12f, 12f, 0f);

            var scaleAnim = compositor.CreateVector3KeyFrameAnimation();
            scaleAnim.InsertKeyFrame(0.0f, new System.Numerics.Vector3(0.85f, 0.85f, 1.0f));
            scaleAnim.InsertKeyFrame(0.5f, new System.Numerics.Vector3(1.22f, 1.22f, 1.0f));
            scaleAnim.InsertKeyFrame(1.0f, new System.Numerics.Vector3(0.85f, 0.85f, 1.0f));
            scaleAnim.Duration = TimeSpan.FromMilliseconds(1400);
            scaleAnim.IterationBehavior = Microsoft.UI.Composition.AnimationIterationBehavior.Forever;

            var opacityAnim = compositor.CreateScalarKeyFrameAnimation();
            opacityAnim.InsertKeyFrame(0.0f, 0.45f);
            opacityAnim.InsertKeyFrame(0.5f, 0.95f);
            opacityAnim.InsertKeyFrame(1.0f, 0.45f);
            opacityAnim.Duration = TimeSpan.FromMilliseconds(1400);
            opacityAnim.IterationBehavior = Microsoft.UI.Composition.AnimationIterationBehavior.Forever;

            visual.StartAnimation("Scale", scaleAnim);
            visual.StartAnimation("Opacity", opacityAnim);
        }

        private void ActionBtn_PointerEntered(object sender, PointerRoutedEventArgs e)
            => AnimationHelper.OnPointerEnteredScale(sender, e);

        private void ActionBtn_PointerExited(object sender, PointerRoutedEventArgs e)
            => AnimationHelper.OnPointerExitedScale(sender, e);

        private void ActionBtn_PointerPressed(object sender, PointerRoutedEventArgs e)
            => AnimationHelper.OnPointerPressedScale(sender, e);

        private void ActionBtn_PointerReleased(object sender, PointerRoutedEventArgs e)
            => AnimationHelper.OnPointerReleasedScale(sender, e);

        public void BringToFront()
        {
            _appWindow.Show();
            SetWindowPos(_hwnd, new IntPtr(-1), 0, 0, 0, 0, 0x0001 | 0x0002 | 0x0040);
            SetForegroundWindow(_hwnd);
            Activate();
        }

        private void OnAppThemeChanged(ElementTheme _)
        {
            DispatcherQueue?.TryEnqueue(() =>
            {
                WaveformCanvas.IsDarkTheme = _themeService?.IsDarkActive ?? true;
            });
        }

        private void SourceSelectorBar_SelectionChanged(Microsoft.UI.Xaml.Controls.SelectorBar sender, Microsoft.UI.Xaml.Controls.SelectorBarSelectionChangedEventArgs args)
        {
            if (sender.SelectedItem == SourceItemMic)
            {
                ViewModel.SelectedSourceIndex = 1;
            }
            else if (sender.SelectedItem == SourceItemBoth)
            {
                ViewModel.SelectedSourceIndex = 2;
            }
            else
            {
                ViewModel.SelectedSourceIndex = 0;
            }
        }

        private async void ResetButton_Click(object sender, RoutedEventArgs e)
        {
            var dialog = new Microsoft.UI.Xaml.Controls.ContentDialog
            {
                Title = "本当に削除しますか？",
                Content = "現在メモリ上に保持されている音声リワインドの録音データをすべて削除します。この操作は取り消せません。",
                PrimaryButtonText = "削除する",
                CloseButtonText = "キャンセル",
                DefaultButton = Microsoft.UI.Xaml.Controls.ContentDialogButton.Close,
                XamlRoot = RootGrid.XamlRoot
            };

            var result = await dialog.ShowAsync();
            if (result == Microsoft.UI.Xaml.Controls.ContentDialogResult.Primary)
            {
                ViewModel.ResetRecordedAudio();
            }
        }

        private async void TranscribeButton_Click(object sender, RoutedEventArgs e)
        {
            if (!ViewModel.IsTranscriptionAvailable)
            {
                var dialog = new Microsoft.UI.Xaml.Controls.ContentDialog
                {
                    Title = "文字起こし",
                    Content = "現在は使用できません",
                    CloseButtonText = "OK",
                    DefaultButton = Microsoft.UI.Xaml.Controls.ContentDialogButton.Close,
                    XamlRoot = RootGrid.XamlRoot
                };
                await dialog.ShowAsync();
                return;
            }

            if (!ViewModel.IsWhisperModelDownloaded)
            {
                var confirm = new Microsoft.UI.Xaml.Controls.ContentDialog
                {
                    Title = "音声認識モデルのダウンロード",
                    Content = "初回のみ高精度音声認識モデル（約 190 MB）を GitHub Releases からダウンロードします。\nダウンロード完了後はオフラインで利用でき、アプリを更新しても再ダウンロードは不要です。\n\nダウンロードして文字起こしを開始しますか？",
                    PrimaryButtonText = "ダウンロードして開始",
                    CloseButtonText = "キャンセル",
                    DefaultButton = Microsoft.UI.Xaml.Controls.ContentDialogButton.Primary,
                    XamlRoot = RootGrid.XamlRoot,
                    RequestedTheme = RootGrid.ActualTheme
                };
                var result = await confirm.ShowAsync();
                if (result != Microsoft.UI.Xaml.Controls.ContentDialogResult.Primary)
                {
                    return;
                }
            }

            await ViewModel.StartTranscriptionAsync();
        }

        private async void SaveTranscriptButton_Click(object sender, RoutedEventArgs e)
        {
            await ViewModel.SaveTranscriptAsync(_hwnd);
        }

        private void TranscriptSegmentList_ItemClick(object sender, Microsoft.UI.Xaml.Controls.ItemClickEventArgs e)
        {
            if (e.ClickedItem is Services.Audio.AudioTranscriptSegment seg)
            {
                ViewModel.SeekToSegment(seg);
            }
        }

        private void EditorZoomIn_Click(object sender, RoutedEventArgs e)
            => WaveformCanvas.AdjustEditorZoom(1.5);

        private void EditorZoomOut_Click(object sender, RoutedEventArgs e)
            => WaveformCanvas.AdjustEditorZoom(1.0 / 1.5);

        private void EditorZoomReset_Click(object sender, RoutedEventArgs e)
            => WaveformCanvas.ResetEditorZoom();

        private void OnEditorZoomChanged(double zoom)
        {
            EditorZoomResetButton.Content = $"{zoom:0.0}x";
        }

        private void OnViewModelPropertyChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
        {
            if (e.PropertyName == nameof(AudioRewindViewModel.SeekBarValue)
                || e.PropertyName == nameof(AudioRewindViewModel.SeekBarMaximum))
            {
                _isSyncingSeekSlider = true;
                try
                {
                    if (Math.Abs(AudioSeekSlider.Value - ViewModel.SeekBarValue) > 0.02)
                    {
                        AudioSeekSlider.Value = Math.Clamp(ViewModel.SeekBarValue, 0.0, Math.Max(0.1, ViewModel.SeekBarMaximum));
                    }
                }
                finally
                {
                    _isSyncingSeekSlider = false;
                }
            }
        }

        private void AudioSeekSlider_ValueChanged(object sender, Microsoft.UI.Xaml.Controls.Primitives.RangeBaseValueChangedEventArgs e)
        {
            if (_isSyncingSeekSlider) return;
            ViewModel.SeekFromStartSeconds(e.NewValue);
        }

        private async void SaveButton_Click(object sender, RoutedEventArgs e)
        {
            await ViewModel.SaveAudioAsync(_hwnd);
        }

        private void CloseButton_Click(object sender, RoutedEventArgs e)
        {
            Close();
        }

        private async void RootGrid_KeyDown(object sender, KeyRoutedEventArgs e)
        {
            if (e.Key == Windows.System.VirtualKey.Escape)
            {
                if (ViewModel.IsTranscriptionPanelOpen)
                {
                    ViewModel.CloseTranscriptionPanelCommand.Execute(null);
                }
                else
                {
                    Close();
                }
                e.Handled = true;
            }
            else if (e.Key == Windows.System.VirtualKey.Space)
            {
                ViewModel.TogglePlayPauseCommand.Execute(null);
                e.Handled = true;
            }
            else if (e.Key == Windows.System.VirtualKey.S)
            {
                var ctrlState = Microsoft.UI.Input.InputKeyboardSource.GetKeyStateForCurrentThread(Windows.System.VirtualKey.Control);
                if ((ctrlState & Windows.UI.Core.CoreVirtualKeyStates.Down) == Windows.UI.Core.CoreVirtualKeyStates.Down)
                {
                    e.Handled = true;
                    await ViewModel.SaveAudioAsync(_hwnd);
                }
            }
        }

        private void OnWindowClosed(object sender, WindowEventArgs args)
        {
            WaveformCanvas.StopAnimation();
            if (_themeService != null)
            {
                _themeService.AppThemeChanged -= OnAppThemeChanged;
            }
            WaveformCanvas.HeadScrubbedFromEnd -= ViewModel.OnCanvasHeadScrubbed;
            WaveformCanvas.EditorTrimChangedFromStart -= ViewModel.OnCanvasEditorTrimChanged;
            WaveformCanvas.EditorZoomChanged -= OnEditorZoomChanged;
            ViewModel.WaveformStateUpdated -= WaveformCanvas.UpdateState;
            ViewModel.PropertyChanged -= OnViewModelPropertyChanged;
            ViewModel.Dispose();
        }
    }
}
