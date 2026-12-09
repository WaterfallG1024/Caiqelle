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

            // 初期サイズ（スッキリしたプレビュー 860x496）とモニター中央配置
            double dpiScale = NativeMethods.GetDpiForWindow(_hwnd) / 96.0;
            if (dpiScale <= 0) dpiScale = 1.0;
            int width = (int)Math.Round(940 * dpiScale);
            int height = (int)Math.Round(496 * dpiScale);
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
            ViewModel.TranscriptWindowVisibilityRequested += OnTranscriptWindowVisibilityRequested;
            _appWindow.Changed += OnAppWindowChanged;

            // 初回表示時に待機状態フラグを最新化し、AIモデルがダウンロード済みなら自動で読み込みを開始
            ViewModel.RefreshAudioRewindModeFlags();
            _ = ViewModel.EnsureModelWarmedUpOnFirstShowAsync();
            UpdateWindowWidthForTranscriptPane(ViewModel.IsTranscriptWindowOpen);

            StartRecordingDotPulseAnimation();
            WaveformCanvas.StartAnimation();

            if (_themeService != null)
            {
                _themeService.AppThemeChanged += OnAppThemeChanged;
            }

            Closed += OnWindowClosed;
            ViewModel.StartUiPolling(DispatcherQueue);

            // バックグラウンドで既に文字起こしが稼働中、または履歴が残っている場合は自動でテキスト表示ウィンドウを開く
            if (ViewModel.IsLiveTranscriptionRunning || ViewModel.HasTranscriptResult)
            {
                OnTranscriptWindowVisibilityRequested(true);
            }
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

        private async void ToggleLiveTranscription_Click(object sender, RoutedEventArgs e)
        {
            if (!ViewModel.IsTranscriptionAvailable)
            {
                await ShowUnavailableDialogAsync();
                return;
            }

            if (!ViewModel.IsLiveTranscriptionRunning && !ViewModel.IsTranscriptionModelDownloaded)
            {
                if (!await ConfirmModelDownloadAsync()) return;
            }

            await ViewModel.ToggleLiveTranscriptionAsync();
        }

        private async void TranscribeFileButton_Click(object sender, RoutedEventArgs e)
        {
            if (!ViewModel.IsTranscriptionAvailable)
            {
                await ShowUnavailableDialogAsync();
                return;
            }

            if (!ViewModel.IsTranscriptionModelDownloaded)
            {
                if (!await ConfirmModelDownloadAsync()) return;
            }

            await ViewModel.PickAndTranscribeAudioFileAsync(_hwnd);
        }

        private async System.Threading.Tasks.Task ShowUnavailableDialogAsync()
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
        }

        private async System.Threading.Tasks.Task<bool> ConfirmModelDownloadAsync()
        {
            var confirm = new Microsoft.UI.Xaml.Controls.ContentDialog
            {
                Title = "日本語音声認識・話者識別モデルのダウンロード",
                Content = "初回のみ日本語高精度モデル + 話者識別モデル（ReazonSpeech k2-v2 INT8 + 3D-Speaker / 約 198 MB / Apache 2.0）を公式サーバーからダウンロードします。\nダウンロード状況はプレビューウィンドウ上部に表示され、完了後はオフラインで動作します。\n\nダウンロードを開始しますか？",
                PrimaryButtonText = "ダウンロードして開始",
                CloseButtonText = "キャンセル",
                DefaultButton = Microsoft.UI.Xaml.Controls.ContentDialogButton.Primary,
                XamlRoot = RootGrid.XamlRoot,
                RequestedTheme = RootGrid.ActualTheme
            };
            var result = await confirm.ShowAsync();
            return result == Microsoft.UI.Xaml.Controls.ContentDialogResult.Primary;
        }

        private void OnTranscriptWindowVisibilityRequested(bool show)
        {
            DispatcherQueue?.TryEnqueue(() =>
            {
                ViewModel.IsTranscriptWindowOpen = show;
                UpdateWindowWidthForTranscriptPane(show);
            });
        }

        private void UpdateWindowWidthForTranscriptPane(bool isOpen)
        {
            try
            {
                double dpiScale = NativeMethods.GetDpiForWindow(_hwnd) / 96.0;
                if (dpiScale <= 0) dpiScale = 1.0;
                int targetWidth = (int)Math.Round((isOpen ? 1330 : 940) * dpiScale);
                int currentHeight = _appWindow.Size.Height;
                if (Math.Abs(_appWindow.Size.Width - targetWidth) > 4)
                {
                    _appWindow.Resize(new Windows.Graphics.SizeInt32(targetWidth, currentHeight));
                }
            }
            catch
            {
            }
        }

        private void OnAppWindowChanged(AppWindow sender, AppWindowChangedEventArgs args)
        {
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
            if (e.PropertyName == nameof(AudioRewindViewModel.SelectedSourceIndex))
            {
                var targetItem = ViewModel.SelectedSourceIndex switch
                {
                    1 => SourceItemMic,
                    2 => SourceItemBoth,
                    _ => SourceItemSystem
                };
                if (SourceSelectorBar.SelectedItem != targetItem)
                {
                    SourceSelectorBar.SelectedItem = targetItem;
                }
                return;
            }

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

        private async void RecorderToggleButton_Click(object sender, RoutedEventArgs e)
        {
            await ViewModel.ToggleRecorderRecordingAsync(_hwnd);
        }

        private async System.Threading.Tasks.Task<bool> ConfirmRecorderStartAsync(string title, string message)
        {
            if (RootGrid?.XamlRoot == null) return true;
            var dialog = new Microsoft.UI.Xaml.Controls.ContentDialog
            {
                XamlRoot = RootGrid.XamlRoot,
                Title = title,
                Content = message,
                PrimaryButtonText = "録音開始",
                CloseButtonText = "キャンセル",
                DefaultButton = Microsoft.UI.Xaml.Controls.ContentDialogButton.Primary
            };
            var result = await dialog.ShowAsync();
            return result == Microsoft.UI.Xaml.Controls.ContentDialogResult.Primary;
        }

        private async void StartKeepRewindButton_Click(object sender, RoutedEventArgs e)
        {
            bool ok = await ConfirmRecorderStartAsync(
                "自動リセットOFFで録音を開始しますか？",
                "現在保持している過去のリワインドデータと、これからの録音データを統合して1つのファイルとして保存します。停止するまでデータは自動消去されません。");
            if (!ok) return;
            await ViewModel.StartRecorderWithModeAsync(RecorderStartMode.KeepRewindAndMerge, _hwnd);
        }

        private async void StartResetRewindButton_Click(object sender, RoutedEventArgs e)
        {
            bool hasRewind = ViewModel.IsIdleWithAudioRewindOn;
            bool ok = await ConfirmRecorderStartAsync(
                hasRewind ? "自動リセットONで録音を開始しますか？" : "新規録音を開始しますか？",
                hasRewind
                    ? "現在保持している過去のリワインドデータはリセット（消去）され、これからの録音データのみが保存されます。"
                    : "新しい録音を開始します。");
            if (!ok) return;
            await ViewModel.StartRecorderWithModeAsync(RecorderStartMode.ResetRewind, _hwnd);
        }

        private async void StartSplitRewindButton_Click(object sender, RoutedEventArgs e)
        {
            bool ok = await ConfirmRecorderStartAsync(
                "分割録音を開始しますか？",
                "現在保持している過去のリワインドデータを即座にストレージへ保存したあと、バッファを切り替えて新しい録音を開始します。");
            if (!ok) return;
            await ViewModel.StartRecorderWithModeAsync(RecorderStartMode.SplitAndSaveRewind, _hwnd);
        }

        private void IntegratedSearchToggleButton_Click(object sender, RoutedEventArgs e)
        {
            ViewModel.ToggleTranscriptSearchCommand.Execute(null);
            if (ViewModel.IsTranscriptSearchVisible)
            {
                DispatcherQueue?.TryEnqueue(() => IntegratedSearchBox.Focus(FocusState.Programmatic));
            }
            else
            {
                DispatcherQueue?.TryEnqueue(RefreshAllIntegratedHighlights);
            }
        }

        private void IntegratedSearchBox_TextChanged(object sender, Microsoft.UI.Xaml.Controls.TextChangedEventArgs e)
        {
            DispatcherQueue?.TryEnqueue(Microsoft.UI.Dispatching.DispatcherQueuePriority.Low, RefreshAllIntegratedHighlights);
        }

        private async void IntegratedSaveTranscriptButton_Click(object sender, RoutedEventArgs e)
        {
            await ViewModel.SaveTranscriptAsync(_hwnd);
        }

        private void CloseIntegratedTranscriptPane_Click(object sender, RoutedEventArgs e)
        {
            ViewModel.IsTranscriptWindowOpen = false;
            UpdateWindowWidthForTranscriptPane(false);
        }

        private void IntegratedTranscriptList_ItemClick(object sender, Microsoft.UI.Xaml.Controls.ItemClickEventArgs e)
        {
            if (e.ClickedItem is Caiqelle.Services.Audio.AudioTranscriptSegment seg)
            {
                ViewModel.SeekToSegment(seg);
            }
        }

        private void IntegratedTranscriptList_ContainerContentChanging(
            Microsoft.UI.Xaml.Controls.ListViewBase sender,
            Microsoft.UI.Xaml.Controls.ContainerContentChangingEventArgs args)
        {
            if (args.InRecycleQueue || args.ItemContainer == null) return;
            ApplyHighlightRecursive(args.ItemContainer, ViewModel.TranscriptSearchQuery);
        }

        private void RefreshAllIntegratedHighlights()
        {
            string query = ViewModel.TranscriptSearchQuery;
            int count = IntegratedTranscriptList.Items.Count;
            for (int i = 0; i < count; i++)
            {
                if (IntegratedTranscriptList.ContainerFromIndex(i) is DependencyObject container)
                {
                    ApplyHighlightRecursive(container, query);
                }
            }
        }

        private static void ApplyHighlightRecursive(DependencyObject root, string query)
        {
            int childCount = Microsoft.UI.Xaml.Media.VisualTreeHelper.GetChildrenCount(root);
            for (int i = 0; i < childCount; i++)
            {
                var child = Microsoft.UI.Xaml.Media.VisualTreeHelper.GetChild(root, i);
                if (child is Microsoft.UI.Xaml.Controls.TextBlock tb
                    && (tb.Name == "IntegratedSegmentBodyText" || tb.Name == "IntegratedSegmentSpeakerText"))
                {
                    tb.TextHighlighters.Clear();
                    if (string.IsNullOrWhiteSpace(query) || string.IsNullOrEmpty(tb.Text)) continue;

                    string text = tb.Text;
                    string needle = query.Trim();
                    if (needle.Length == 0) continue;

                    var highlighter = new Microsoft.UI.Xaml.Documents.TextHighlighter
                    {
                        Background = new Microsoft.UI.Xaml.Media.SolidColorBrush(Windows.UI.Color.FromArgb(190, 255, 214, 10)),
                        Foreground = new Microsoft.UI.Xaml.Media.SolidColorBrush(Windows.UI.Color.FromArgb(255, 16, 16, 16))
                    };
                    int pos = 0;
                    while (pos < text.Length)
                    {
                        int idx = text.IndexOf(needle, pos, StringComparison.OrdinalIgnoreCase);
                        if (idx < 0) break;
                        highlighter.Ranges.Add(new Microsoft.UI.Xaml.Documents.TextRange { StartIndex = idx, Length = needle.Length });
                        pos = idx + needle.Length;
                    }
                    if (highlighter.Ranges.Count > 0) tb.TextHighlighters.Add(highlighter);
                }
                else
                {
                    ApplyHighlightRecursive(child, query);
                }
            }
        }

        private void IntegratedSpeakerBadgeButton_Click(object sender, RoutedEventArgs e)
        {
            if (sender is not Microsoft.UI.Xaml.Controls.Button btn || btn.Tag is not string oldName || string.IsNullOrWhiteSpace(oldName))
                return;

            var input = new Microsoft.UI.Xaml.Controls.TextBox { Text = oldName, PlaceholderText = "新しい話者名", MinWidth = 170 };
            var flyout = new Microsoft.UI.Xaml.Controls.Flyout();
            var applyBtn = new Microsoft.UI.Xaml.Controls.Button { Content = "一括変更", HorizontalAlignment = HorizontalAlignment.Right };
            void Commit() { ViewModel.RenameSpeaker(oldName, input.Text); flyout.Hide(); }
            applyBtn.Click += (_, _) => Commit();
            input.KeyDown += (_, ke) => { if (ke.Key == Windows.System.VirtualKey.Enter) { ke.Handled = true; Commit(); } };
            var panel = new Microsoft.UI.Xaml.Controls.StackPanel { Spacing = 8 };
            panel.Children.Add(input);
            panel.Children.Add(applyBtn);
            flyout.Content = panel;
            flyout.ShowAt(btn);
            input.SelectAll();
            input.Focus(FocusState.Programmatic);
        }

        private void CloseButton_Click(object sender, RoutedEventArgs e)
        {
            Close();
        }

        private void RootGrid_DragOver(object sender, DragEventArgs e)
        {
            if (e.DataView.Contains(Windows.ApplicationModel.DataTransfer.StandardDataFormats.StorageItems))
            {
                e.AcceptedOperation = Windows.ApplicationModel.DataTransfer.DataPackageOperation.Copy;
            }
        }

        private async void RootGrid_Drop(object sender, DragEventArgs e)
        {
            if (!e.DataView.Contains(Windows.ApplicationModel.DataTransfer.StandardDataFormats.StorageItems)) return;
            var items = await e.DataView.GetStorageItemsAsync();
            foreach (var item in items)
            {
                if (item is Windows.Storage.StorageFile file)
                {
                    string ext = System.IO.Path.GetExtension(file.Path);
                    if (ext.Equals(".wav", StringComparison.OrdinalIgnoreCase)
                        || ext.Equals(".m4a", StringComparison.OrdinalIgnoreCase)
                        || ext.Equals(".mp3", StringComparison.OrdinalIgnoreCase))
                    {
                        await ViewModel.TranscribeAudioFilePathAsync(file.Path);
                        break;
                    }
                }
            }
        }

        private async void RootGrid_KeyDown(object sender, KeyRoutedEventArgs e)
        {
            var ctrlState = Microsoft.UI.Input.InputKeyboardSource.GetKeyStateForCurrentThread(Windows.System.VirtualKey.Control);
            bool isCtrlDown = (ctrlState & Windows.UI.Core.CoreVirtualKeyStates.Down) == Windows.UI.Core.CoreVirtualKeyStates.Down;

            if (isCtrlDown && e.Key == Windows.System.VirtualKey.C)
            {
                if (TryCopySelectedTranscriptText(IntegratedTranscriptPane))
                {
                    e.Handled = true;
                    return;
                }
            }
            else if (e.Key == Windows.System.VirtualKey.Escape)
            {
                Close();
                e.Handled = true;
            }
            else if (e.Key == Windows.System.VirtualKey.Space)
            {
                ViewModel.TogglePlayPauseCommand.Execute(null);
                e.Handled = true;
            }
            else if (isCtrlDown && e.Key == Windows.System.VirtualKey.S)
            {
                e.Handled = true;
                await ViewModel.SaveAudioAsync(_hwnd);
            }
        }

        /// <summary>
        /// 文字起こしペイン内でドラッグ選択されている TextBlock の文字列をクリップボードへコピーする
        /// </summary>
        private static bool TryCopySelectedTranscriptText(DependencyObject root)
        {
            string? selected = FindSelectedTextRecursive(root);
            if (string.IsNullOrEmpty(selected)) return false;

            try
            {
                var pkg = new Windows.ApplicationModel.DataTransfer.DataPackage();
                pkg.SetText(selected);
                Windows.ApplicationModel.DataTransfer.Clipboard.SetContent(pkg);
                return true;
            }
            catch
            {
                return false;
            }
        }

        private static string? FindSelectedTextRecursive(DependencyObject root)
        {
            int count = Microsoft.UI.Xaml.Media.VisualTreeHelper.GetChildrenCount(root);
            for (int i = 0; i < count; i++)
            {
                var child = Microsoft.UI.Xaml.Media.VisualTreeHelper.GetChild(root, i);
                if (child is Microsoft.UI.Xaml.Controls.TextBlock tb && !string.IsNullOrEmpty(tb.SelectedText))
                {
                    return tb.SelectedText;
                }
                string? nested = FindSelectedTextRecursive(child);
                if (!string.IsNullOrEmpty(nested)) return nested;
            }
            return null;
        }

        private void OnWindowClosed(object sender, WindowEventArgs args)
        {
            _appWindow.Changed -= OnAppWindowChanged;
            ViewModel.TranscriptWindowVisibilityRequested -= OnTranscriptWindowVisibilityRequested;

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
            // Singleton の ViewModel はウィンドウを閉じても破棄せず UI ポーリングのみ停止（バックグラウンド文字起こしを維持）
            ViewModel.StopUiPolling();
        }
    }
}
