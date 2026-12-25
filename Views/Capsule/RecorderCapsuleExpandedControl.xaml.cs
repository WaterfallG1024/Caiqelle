using Caiqelle.Services;
using Caiqelle.ViewModels;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using System;
using System.Collections.Specialized;
using System.ComponentModel;

namespace Caiqelle.Views.Capsule
{
    /// <summary>
    /// CaiqelleBar 展開パネル用のレコーダー専用コントロール（設定・プレビュー／詳細設定起動タブ＋ライブ文字起こしタブ）。
    /// </summary>
    public sealed partial class RecorderCapsuleExpandedControl : UserControl
    {
        private readonly AudioRewindViewModel _viewModel;
        private readonly SettingsManager _settings;
        private readonly Action _saveAudioAction;
        private readonly Action _transcribeFileAction;
        private readonly Action _openDetailedSettingsAction;
        private readonly Action _saveTranscriptAction;
        private readonly Action? _closePanelAction;
        private readonly Action? _activateForTextInputAction;
        private readonly Microsoft.UI.Dispatching.DispatcherQueueTimer _timerRefreshTimer;
        private bool _isSyncingUi;

        public RecorderCapsuleExpandedControl(
            AudioRewindViewModel viewModel,
            SettingsManager settings,
            Action saveAudioAction,
            Action transcribeFileAction,
            Action openDetailedSettingsAction,
            Action saveTranscriptAction,
            Action? closePanelAction = null,
            Action? activateForTextInputAction = null)
        {
            _viewModel = viewModel;
            _settings = settings;
            _saveAudioAction = saveAudioAction;
            _transcribeFileAction = transcribeFileAction;
            _openDetailedSettingsAction = openDetailedSettingsAction;
            _saveTranscriptAction = saveTranscriptAction;
            _closePanelAction = closePanelAction;
            _activateForTextInputAction = activateForTextInputAction;

            this.InitializeComponent();

            TranscriptItemsControl.ItemsSource = _viewModel.FilteredTranscriptSegments;
            CapsuleWaveformCanvas.HeadScrubbedFromEnd += _viewModel.OnCanvasHeadScrubbed;
            CapsuleWaveformCanvas.EditorTrimChangedFromStart += _viewModel.OnCanvasEditorTrimChanged;

            _timerRefreshTimer = DispatcherQueue.CreateTimer();
            _timerRefreshTimer.Interval = TimeSpan.FromMilliseconds(500);
            _timerRefreshTimer.Tick += (_, _) =>
            {
                TimerTextBlock.Text = _viewModel.GetCurrentRecorderTimerText();
            };

            this.Loaded += OnLoaded;
            this.Unloaded += OnUnloaded;

            SyncFromViewModel();
        }

        private void OnLoaded(object sender, RoutedEventArgs e)
        {
            _viewModel.PropertyChanged -= OnViewModelPropertyChanged;
            _viewModel.PropertyChanged += OnViewModelPropertyChanged;
            _viewModel.WaveformStateUpdated -= CapsuleWaveformCanvas.UpdateState;
            _viewModel.WaveformStateUpdated += CapsuleWaveformCanvas.UpdateState;
            _viewModel.TranscriptSegments.CollectionChanged -= OnTranscriptSegmentsChanged;
            _viewModel.FilteredTranscriptSegments.CollectionChanged -= OnFilteredTranscriptSegmentsChanged;
            _viewModel.TranscriptSegments.CollectionChanged += OnTranscriptSegmentsChanged;
            _viewModel.FilteredTranscriptSegments.CollectionChanged -= OnFilteredTranscriptSegmentsChanged;
            _viewModel.FilteredTranscriptSegments.CollectionChanged += OnFilteredTranscriptSegmentsChanged;
            _settings.CaiqelleBarSettingsChanged -= OnExternalSettingsChanged;
            _settings.CaiqelleBarSettingsChanged += OnExternalSettingsChanged;
            _settings.AudioSettingsChanged -= OnExternalSettingsChanged;
            _settings.AudioSettingsChanged += OnExternalSettingsChanged;
            _settings.BackgroundTranscriptionSettingChanged -= OnExternalSettingsChanged;
            _settings.BackgroundTranscriptionSettingChanged += OnExternalSettingsChanged;
            _viewModel.SetCapsuleTranscriptActive(true, DispatcherQueue);
            _viewModel.StartUiPolling(DispatcherQueue);
            CapsuleWaveformCanvas.StartAnimation();
            _timerRefreshTimer.Start();
            SyncFromViewModel();
        }

        private void OnUnloaded(object sender, RoutedEventArgs e)
        {
            _timerRefreshTimer.Stop();
            CapsuleWaveformCanvas.StopAnimation();
            _viewModel.SetCapsuleTranscriptActive(false);
            _viewModel.PropertyChanged -= OnViewModelPropertyChanged;
            _viewModel.WaveformStateUpdated -= CapsuleWaveformCanvas.UpdateState;
            _viewModel.TranscriptSegments.CollectionChanged -= OnTranscriptSegmentsChanged;
            _viewModel.FilteredTranscriptSegments.CollectionChanged -= OnFilteredTranscriptSegmentsChanged;
            _settings.CaiqelleBarSettingsChanged -= OnExternalSettingsChanged;
            _settings.AudioSettingsChanged -= OnExternalSettingsChanged;
            _settings.BackgroundTranscriptionSettingChanged -= OnExternalSettingsChanged;
        }

        private void OnExternalSettingsChanged()
        {
            DispatcherQueue.TryEnqueue(SyncFromViewModel);
        }

        private void OnViewModelPropertyChanged(object? sender, PropertyChangedEventArgs e)
        {
            DispatcherQueue.TryEnqueue(SyncFromViewModel);
        }

        private void OnFilteredTranscriptSegmentsChanged(object? sender, NotifyCollectionChangedEventArgs e)
        {
            DispatcherQueue.TryEnqueue(Microsoft.UI.Dispatching.DispatcherQueuePriority.Low, () =>
            {
                if (TranscriptTabPanel.Visibility == Visibility.Visible)
                {
                    TranscriptItemsControl.UpdateLayout();
                    RefreshSearchHighlights();
                }
            });
        }

        private void OnTranscriptSegmentsChanged(object? sender, NotifyCollectionChangedEventArgs e)
        {
            DispatcherQueue.TryEnqueue(() =>
            {
                if (TranscriptTabPanel.Visibility == Visibility.Visible)
                {
                    RefreshSearchHighlights();
                    // 検索バー表示中またはテキスト選択中は自動スクロールを一時抑止
                    bool isSearching = CapsuleSearchBar.Visibility == Visibility.Visible && !string.IsNullOrWhiteSpace(CapsuleSearchBox.Text);
                    bool hasSelection = !string.IsNullOrEmpty(FindSelectedTextRecursive(TranscriptItemsControl));
                    if (!isSearching && !hasSelection)
                    {
                        TranscriptScrollViewer.UpdateLayout();
                        TranscriptScrollViewer.ChangeView(null, TranscriptScrollViewer.ScrollableHeight, null, true);
                    }
                }
            });
        }

        private void SyncFromViewModel()
        {
            _isSyncingUi = true;
            try
            {
                bool isRecording = _viewModel.IsRecorderRecording;
                bool isAutoRecOn = _settings.IsAudioRewindEnabled;
                bool isAutoRecPaused = _viewModel.IsAutoRecordingPaused;
                TimerTextBlock.Text = _viewModel.GetCurrentRecorderTimerText();
                StatusSubTextBlock.Text = !isRecording
                    ? (isAutoRecOn ? (isAutoRecPaused ? "自動録音一時停止中" : "自動録音中") : "録音待機中")
                    : (_viewModel.IsRecorderPaused ? "一時停止中" : "録音中");

                IdleStartPanel.Visibility = isRecording ? Visibility.Collapsed : Visibility.Visible;
                RecordingActionGrid.Visibility = isRecording ? Visibility.Visible : Visibility.Collapsed;
                if (!isRecording)
                {
                    IdleRewindModesGrid.Visibility = Visibility.Collapsed;
                    IdleSimpleStartButton.Visibility = Visibility.Visible;
                    AutoRecordControlGrid.Visibility = isAutoRecOn ? Visibility.Visible : Visibility.Collapsed;
                    if (isAutoRecOn)
                    {
                        AutoRecordPauseLabel.Text = isAutoRecPaused ? "自動録音 再開" : "自動録音 一時停止";
                        AutoRecordPauseIcon.Glyph = isAutoRecPaused ? "\uE768" : "\uE769";
                    }
                }

                RewindGuideBanner.Visibility = Visibility.Collapsed;
                PlayPauseIcon.Glyph = _viewModel.PlayPauseGlyph;
                bool isPreview = _viewModel.IsEditorMode;
                NormalWaveformActionsGrid.Visibility = isPreview ? Visibility.Collapsed : Visibility.Visible;
                PreviewWaveformActionsPanel.Visibility = isPreview ? Visibility.Visible : Visibility.Collapsed;
                WaveformRowDef.Height = new GridLength(isPreview ? 112 : 86);
                PreviewRangeTextBlock.Text = _viewModel.PreviewRangeText;
                ExportFormatComboBox.SelectedIndex = Math.Clamp(_viewModel.SelectedExportFormatIndex, 0, 2);

                PauseResumeLabel.Text = _viewModel.RecorderPauseButtonText;
                PauseResumeIcon.Glyph = _viewModel.RecorderPauseButtonGlyph;
                PauseResumeButton.IsEnabled = !isPreview;
                AutoRecordPauseButton.IsEnabled = !isPreview;

                bool isLive = _viewModel.IsLiveTranscriptionRunning;
                LiveTranscriptLabel.Text = isLive ? "文字起こし停止" : "文字起こし開始";
                LiveTranscriptIcon.Glyph = isLive ? "\uE71A" : "\uE8D2";
                if (isLive)
                {
                    LiveTranscriptButton.Background = new Microsoft.UI.Xaml.Media.SolidColorBrush(Windows.UI.Color.FromArgb(0xCC, 0xFF, 0x3B, 0x30));
                    var whiteBrush = new Microsoft.UI.Xaml.Media.SolidColorBrush(Microsoft.UI.Colors.White);
                    LiveTranscriptLabel.Foreground = whiteBrush;
                    LiveTranscriptIcon.Foreground = whiteBrush;
                }
                else
                {
                    if (Application.Current?.Resources.TryGetValue("FluentPrimaryBrush", out var pObj) == true && pObj is Microsoft.UI.Xaml.Media.Brush pBrush)
                    {
                        LiveTranscriptButton.Background = pBrush;
                    }
                    if (Application.Current?.Resources.TryGetValue("FluentOnPrimaryBrush", out var opObj) == true && opObj is Microsoft.UI.Xaml.Media.Brush opBrush)
                    {
                        LiveTranscriptLabel.Foreground = opBrush;
                        LiveTranscriptIcon.Foreground = opBrush;
                    }
                }

                bool showEmptyState = !isLive
                    && !_viewModel.IsFileTranscriptionBusy
                    && !_viewModel.IsModelLoading
                    && _viewModel.TranscriptSegments.Count == 0
                    && string.IsNullOrWhiteSpace(_viewModel.LiveDraftText);
                TranscriptEmptyStatePanel.Visibility = showEmptyState ? Visibility.Visible : Visibility.Collapsed;

                // 文字起こしタブは常時表示（待機中・ライブ中・ファイル文字起こし時も即アクセス可能）
                TranscriptTabItem.Visibility = Visibility.Visible;
                CapsuleFileProgressBarGrid.Visibility = _viewModel.IsFileTranscriptionBusy ? Visibility.Visible : Visibility.Collapsed;
                CapsuleFileProgressBar.Value = _viewModel.FileTranscriptionProgress;

                // 録音ソースComboBoxの同期
                int sourceIdx = Math.Clamp(_viewModel.SelectedSourceIndex, 0, 2);
                if (SourceComboBox.SelectedIndex != sourceIdx)
                {
                    SourceComboBox.SelectedIndex = sourceIdx;
                }

                // 表示位置ComboBoxの同期
                int posIdx = Math.Clamp((int)_settings.CaiqelleBarPosition, 0, 3);
                if (PositionComboBox.SelectedIndex != posIdx)
                {
                    PositionComboBox.SelectedIndex = posIdx;
                }

                // バックグラウンド文字起こし・保存内容の同期
                BackgroundTranscriptToggle.IsOn = _settings.IsBackgroundTranscriptionEnabled;
                bool allowTextExport = _settings.IsAutoTranscribeAfterSaveEnabled;
                TextOnlyExportItem.IsEnabled = allowTextExport;
                TextAndAudioExportItem.IsEnabled = allowTextExport;
                int exportModeIdx = allowTextExport
                    ? Math.Clamp((int)_settings.RecorderAutoExportMode, 0, 2)
                    : (int)RecorderAutoExportMode.AudioOnly;
                if (AutoExportModeComboBox.SelectedIndex != exportModeIdx)
                {
                    AutoExportModeComboBox.SelectedIndex = exportModeIdx;
                }

                // 仮テキストの同期
                if (!string.IsNullOrWhiteSpace(_viewModel.LiveDraftText))
                {
                    DraftTextBlock.Text = _viewModel.LiveDraftText;
                    DraftTextBlock.Visibility = Visibility.Visible;
                }
                else
                {
                    DraftTextBlock.Text = string.Empty;
                    DraftTextBlock.Visibility = Visibility.Collapsed;
                }

                bool isModelLoading = _viewModel.IsModelLoading;
                CapsuleModelLoadingPanel.Visibility = isModelLoading ? Visibility.Visible : Visibility.Collapsed;
                CapsuleModelLoadingRing.IsActive = isModelLoading;

                TranscriptStatusFooter.Text = _viewModel.TranscriptStatusText;
            }
            finally
            {
                _isSyncingUi = false;
            }
        }

        public void SelectTranscriptTab()
        {
            DispatcherQueue.TryEnqueue(() =>
            {
                TranscriptTabItem.Visibility = Visibility.Visible;
                CapsuleTabBar.SelectedItem = TranscriptTabItem;
            });
        }

        private void CapsuleTabBar_SelectionChanged(SelectorBar sender, SelectorBarSelectionChangedEventArgs args)
        {
            bool showTranscript = sender.SelectedItem == TranscriptTabItem;
            RecorderTabPanel.Visibility = showTranscript ? Visibility.Collapsed : Visibility.Visible;
            TranscriptTabPanel.Visibility = showTranscript ? Visibility.Visible : Visibility.Collapsed;

            if (showTranscript)
            {
                RefreshSearchHighlights();
                TranscriptScrollViewer.UpdateLayout();
                TranscriptScrollViewer.ChangeView(null, TranscriptScrollViewer.ScrollableHeight, null, true);
            }
        }

        private void PauseResumeButton_Click(object sender, RoutedEventArgs e)
        {
            if (_viewModel.ToggleRecorderPauseCommand.CanExecute(null))
            {
                _viewModel.ToggleRecorderPauseCommand.Execute(null);
            }
        }

        private void LiveTranscriptButton_Click(object sender, RoutedEventArgs e)
        {
            _ = _viewModel.ToggleLiveTranscriptionAsync();
        }

        private void SourceComboBox_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            if (_isSyncingUi || SourceComboBox.SelectedIndex < 0) return;

            int idx = Math.Clamp(SourceComboBox.SelectedIndex, 0, 2);
            if (_viewModel.SelectedSourceIndex != idx)
            {
                _viewModel.SelectedSourceIndex = idx;
            }
        }

        private void PositionComboBox_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            if (_isSyncingUi || PositionComboBox.SelectedIndex < 0) return;

            var pos = (CaiqelleBarPosition)Math.Clamp(PositionComboBox.SelectedIndex, 0, 3);
            if (_settings.CaiqelleBarPosition != pos)
            {
                _settings.CaiqelleBarPosition = pos;
                _settings.SaveSettings();
                _settings.NotifyCaiqelleBarSettingsChanged();
            }
        }

        private void BackgroundTranscriptToggle_Toggled(object sender, RoutedEventArgs e)
        {
            if (_isSyncingUi) return;
            if (_settings.IsBackgroundTranscriptionEnabled != BackgroundTranscriptToggle.IsOn)
            {
                _settings.IsBackgroundTranscriptionEnabled = BackgroundTranscriptToggle.IsOn;
                _settings.SaveSettings();
                _settings.NotifyBackgroundTranscriptionSettingChanged();
            }
        }

        private void AutoExportModeComboBox_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            if (_isSyncingUi || AutoExportModeComboBox.SelectedIndex < 0) return;
            var mode = (RecorderAutoExportMode)Math.Clamp(AutoExportModeComboBox.SelectedIndex, 0, 2);
            if (!_settings.IsAutoTranscribeAfterSaveEnabled && mode != RecorderAutoExportMode.AudioOnly)
            {
                _isSyncingUi = true;
                try
                {
                    AutoExportModeComboBox.SelectedIndex = (int)RecorderAutoExportMode.AudioOnly;
                }
                finally
                {
                    _isSyncingUi = false;
                }
                mode = RecorderAutoExportMode.AudioOnly;
            }
            if (_settings.RecorderAutoExportMode != mode)
            {
                _settings.RecorderAutoExportMode = mode;
                _settings.SaveSettings();
                _settings.NotifyAudioSettingsChanged();
            }
        }

        private void PlayPauseButton_Click(object sender, RoutedEventArgs e)
        {
            if (_viewModel.TogglePlayPauseCommand.CanExecute(null))
                _viewModel.TogglePlayPauseCommand.Execute(null);
        }

        private void PreviewModeButton_Click(object sender, RoutedEventArgs e)
        {
            if (_viewModel.ToggleEditorModeCommand.CanExecute(null))
                _viewModel.ToggleEditorModeCommand.Execute(null);
            SyncFromViewModel();
        }

        private void CutStartButton_Click(object sender, RoutedEventArgs e)
        {
            if (_viewModel.SetEditorStartToHeadCommand.CanExecute(null))
                _viewModel.SetEditorStartToHeadCommand.Execute(null);
            SyncFromViewModel();
        }

        private void CutEndButton_Click(object sender, RoutedEventArgs e)
        {
            if (_viewModel.SetEditorEndToHeadCommand.CanExecute(null))
                _viewModel.SetEditorEndToHeadCommand.Execute(null);
            SyncFromViewModel();
        }

        private void SelectFullRangeButton_Click(object sender, RoutedEventArgs e)
        {
            if (_viewModel.SelectEditorFullRangeCommand.CanExecute(null))
                _viewModel.SelectEditorFullRangeCommand.Execute(null);
            SyncFromViewModel();
        }

        private void PreviewSaveButton_Click(object sender, RoutedEventArgs e)
        {
            _saveAudioAction();
        }

        private ConfirmModalWindow? _resetConfirmModal;

        private void ResetRecordingButton_Click(object sender, RoutedEventArgs e)
        {
            if (_resetConfirmModal != null) return;

            var modal = new ConfirmModalWindow(
                title: "本当にリセットしますか",
                message: "現在の録音データと文字起こし結果をすべて消去し、録音時間を 00:00 にリセットします。",
                confirmButtonText: "はい（リセット）",
                cancelButtonText: "いいえ（キャンセル）",
                onCompleted: confirmed =>
                {
                    _resetConfirmModal = null;
                    if (confirmed)
                    {
                        _viewModel.ResetRecordedAudio();
                        SyncFromViewModel();
                    }
                });
            _resetConfirmModal = modal;
            modal.ShowCentered();
        }

        private void ExportFormatComboBox_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            if (_isSyncingUi || ExportFormatComboBox.SelectedIndex < 0) return;
            _viewModel.SelectedExportFormatIndex = Math.Clamp(ExportFormatComboBox.SelectedIndex, 0, 2);
        }

        private void TranscribeFileButton_Click(object sender, RoutedEventArgs e)
        {
            SelectTranscriptTab();
            _transcribeFileAction();
        }

        private void CancelFileTranscriptionButton_Click(object sender, RoutedEventArgs e)
        {
            if (_viewModel.CancelFileTranscriptionCommand.CanExecute(null))
                _viewModel.CancelFileTranscriptionCommand.Execute(null);
        }

        private void SpeakerBadgeButton_Click(object sender, RoutedEventArgs e)
        {
            if (sender is not Button btn || btn.Tag is not string oldName || string.IsNullOrWhiteSpace(oldName))
                return;

            var input = new TextBox { Text = oldName, PlaceholderText = "新しい話者名", MinWidth = 160 };
            var flyout = new Flyout();
            var applyBtn = new Button { Content = "一括変更", HorizontalAlignment = HorizontalAlignment.Right };
            void Commit() { _viewModel.RenameSpeaker(oldName, input.Text); flyout.Hide(); }
            applyBtn.Click += (_, _) => Commit();
            input.KeyDown += (_, ke) => { if (ke.Key == Windows.System.VirtualKey.Enter) { ke.Handled = true; Commit(); } };
            var panel = new StackPanel { Spacing = 8 };
            panel.Children.Add(input);
            panel.Children.Add(applyBtn);
            flyout.Content = panel;
            _activateForTextInputAction?.Invoke();
            flyout.ShowAt(btn);
            input.SelectAll();
            input.Focus(FocusState.Programmatic);
        }

        private void UserControl_PreviewKeyDown(object sender, Microsoft.UI.Xaml.Input.KeyRoutedEventArgs e)
        {
            // Esc キーで CaiqelleBar を閉じる（クイックアクセスウィンドウと同じ仕様）
            if (e.Key == Windows.System.VirtualKey.Escape)
            {
                _closePanelAction?.Invoke();
                e.Handled = true;
                return;
            }

            var ctrlState = Microsoft.UI.Input.InputKeyboardSource.GetKeyStateForCurrentThread(Windows.System.VirtualKey.Control);
            bool isCtrlDown = (ctrlState & Windows.UI.Core.CoreVirtualKeyStates.Down) == Windows.UI.Core.CoreVirtualKeyStates.Down;
            if (!isCtrlDown) return;

            if (e.Key == Windows.System.VirtualKey.C)
            {
                // TextBox にフォーカスがある場合は標準のコピーへ任せる
                if (Microsoft.UI.Xaml.Input.FocusManager.GetFocusedElement(this.XamlRoot) is TextBox) return;

                string? selected = FindSelectedTextRecursive(TranscriptItemsControl);
                if (!string.IsNullOrEmpty(selected))
                {
                    try
                    {
                        var pkg = new Windows.ApplicationModel.DataTransfer.DataPackage();
                        pkg.SetText(selected);
                        Windows.ApplicationModel.DataTransfer.Clipboard.SetContent(pkg);
                        e.Handled = true;
                    }
                    catch { }
                }
            }
            else if (e.Key == Windows.System.VirtualKey.F && TranscriptTabPanel.Visibility == Visibility.Visible)
            {
                _activateForTextInputAction?.Invoke();
                CapsuleSearchBar.Visibility = Visibility.Visible;
                CapsuleSearchBox.Text = _viewModel.TranscriptSearchQuery;
                CapsuleSearchBox.Focus(FocusState.Programmatic);
                e.Handled = true;
            }
        }

        private static string? FindSelectedTextRecursive(DependencyObject root)
        {
            int count = Microsoft.UI.Xaml.Media.VisualTreeHelper.GetChildrenCount(root);
            for (int i = 0; i < count; i++)
            {
                var child = Microsoft.UI.Xaml.Media.VisualTreeHelper.GetChild(root, i);
                if (child is TextBlock tb && !string.IsNullOrEmpty(tb.SelectedText))
                {
                    return tb.SelectedText;
                }
                string? nested = FindSelectedTextRecursive(child);
                if (!string.IsNullOrEmpty(nested)) return nested;
            }
            return null;
        }

        private void RefreshSearchHighlights()
        {
            ApplyHighlightRecursive(TranscriptItemsControl, _viewModel.TranscriptSearchQuery);
        }

        private static void ApplyHighlightRecursive(DependencyObject root, string query)
        {
            int count = Microsoft.UI.Xaml.Media.VisualTreeHelper.GetChildrenCount(root);
            for (int i = 0; i < count; i++)
            {
                var child = Microsoft.UI.Xaml.Media.VisualTreeHelper.GetChild(root, i);
                if (child is TextBlock tb
                    && (tb.Name == "CapsuleSegmentBodyText" || tb.Name == "CapsuleSegmentSpeakerText"))
                {
                    tb.TextHighlighters.Clear();
                    if (string.IsNullOrWhiteSpace(query) || string.IsNullOrEmpty(tb.Text)) continue;
                    string needle = query.Trim();
                    if (needle.Length == 0) continue;

                    var highlighter = new Microsoft.UI.Xaml.Documents.TextHighlighter
                    {
                        Background = new Microsoft.UI.Xaml.Media.SolidColorBrush(Windows.UI.Color.FromArgb(190, 255, 214, 10)),
                        Foreground = new Microsoft.UI.Xaml.Media.SolidColorBrush(Windows.UI.Color.FromArgb(255, 16, 16, 16))
                    };
                    int pos = 0;
                    while (pos < tb.Text.Length)
                    {
                        int idx = tb.Text.IndexOf(needle, pos, StringComparison.OrdinalIgnoreCase);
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

        private void OpenDetailedSettingsButton_Click(object sender, RoutedEventArgs e)
        {
            _openDetailedSettingsAction();
        }

        private void AutoRecordPauseResumeButton_Click(object sender, RoutedEventArgs e)
        {
            if (_viewModel.TogglePauseResumeCommand.CanExecute(null))
                _viewModel.TogglePauseResumeCommand.Execute(null);
            SyncFromViewModel();
        }

        private void AutoRecordStopButton_Click(object sender, RoutedEventArgs e)
        {
            _viewModel.StopAutoRecording();
            SyncFromViewModel();
        }

        private void ClosePanelButton_Click(object sender, RoutedEventArgs e)
        {
            _closePanelAction?.Invoke();
        }

        private bool _isStartingRecorder;

        private async void StartKeepRewindButton_Click(object sender, RoutedEventArgs e)
        {
            if (_isStartingRecorder) return;
            _isStartingRecorder = true;
            try
            {
                await _viewModel.StartRecorderWithModeAsync(RecorderStartMode.KeepRewindAndMerge, IntPtr.Zero);
                SyncFromViewModel();
            }
            catch (Exception ex)
            {
                System.Diagnostics.Debug.WriteLine($"[RecorderCapsuleExpandedControl] StartKeepRewind error: {ex.Message}");
            }
            finally
            {
                _isStartingRecorder = false;
            }
        }

        private async void StartResetRewindButton_Click(object sender, RoutedEventArgs e)
        {
            if (_isStartingRecorder) return;
            _isStartingRecorder = true;
            try
            {
                if (_settings.IsAudioRewindEnabled && _viewModel.HasBufferedAudio && this.XamlRoot != null)
                {
                    var dialog = new ContentDialog
                    {
                        Title = "自動録音データを保存しますか？",
                        Content = "現在バックグラウンドで自動録音中のデータがあります。保存または破棄してから、00:00 から通常録音を開始します。",
                        PrimaryButtonText = "保存して開始",
                        SecondaryButtonText = "破棄して開始",
                        CloseButtonText = "キャンセル",
                        DefaultButton = ContentDialogButton.Primary,
                        XamlRoot = this.XamlRoot
                    };
                    var res = await dialog.ShowAsync();
                    if (res == ContentDialogResult.Primary)
                    {
                        await _viewModel.StartRecorderWithModeAsync(RecorderStartMode.SplitAndSaveRewind, IntPtr.Zero);
                        SyncFromViewModel();
                        return;
                    }
                    if (res != ContentDialogResult.Secondary)
                    {
                        return;
                    }
                }

                await _viewModel.StartRecorderWithModeAsync(RecorderStartMode.ResetRewind, IntPtr.Zero);
                SyncFromViewModel();
            }
            catch (Exception ex)
            {
                System.Diagnostics.Debug.WriteLine($"[RecorderCapsuleExpandedControl] StartResetRewind error: {ex.Message}");
            }
            finally
            {
                _isStartingRecorder = false;
            }
        }

        private async void StartSplitRewindButton_Click(object sender, RoutedEventArgs e)
        {
            if (_isStartingRecorder) return;
            _isStartingRecorder = true;
            try
            {
                await _viewModel.StartRecorderWithModeAsync(RecorderStartMode.SplitAndSaveRewind, IntPtr.Zero);
                SyncFromViewModel();
            }
            catch (Exception ex)
            {
                System.Diagnostics.Debug.WriteLine($"[RecorderCapsuleExpandedControl] StartSplitRewind error: {ex.Message}");
            }
            finally
            {
                _isStartingRecorder = false;
            }
        }

        private void SearchToggleButton_Click(object sender, RoutedEventArgs e)
        {
            bool show = CapsuleSearchBar.Visibility != Visibility.Visible;
            CapsuleSearchBar.Visibility = show ? Visibility.Visible : Visibility.Collapsed;
            if (show)
            {
                _activateForTextInputAction?.Invoke();
                CapsuleSearchBox.Text = _viewModel.TranscriptSearchQuery;
                CapsuleSearchBox.Focus(FocusState.Programmatic);
            }
            else
            {
                CapsuleSearchBox.Text = string.Empty;
                _viewModel.TranscriptSearchQuery = string.Empty;
            }
        }

        private void CloseSearchButton_Click(object sender, RoutedEventArgs e)
        {
            CapsuleSearchBar.Visibility = Visibility.Collapsed;
            CapsuleSearchBox.Text = string.Empty;
            _viewModel.TranscriptSearchQuery = string.Empty;
        }

        private void CapsuleSearchBox_TextChanged(object sender, TextChangedEventArgs e)
        {
            _viewModel.TranscriptSearchQuery = CapsuleSearchBox.Text ?? string.Empty;
            DispatcherQueue.TryEnqueue(Microsoft.UI.Dispatching.DispatcherQueuePriority.Low, () =>
            {
                TranscriptItemsControl.UpdateLayout();
                RefreshSearchHighlights();
            });
        }

        private void CopyTranscriptButton_Click(object sender, RoutedEventArgs e)
        {
            if (_viewModel.CopyTranscriptCommand.CanExecute(null))
            {
                _viewModel.CopyTranscriptCommand.Execute(null);
            }
        }

        private void SaveTranscriptButton_Click(object sender, RoutedEventArgs e)
        {
            _saveTranscriptAction();
        }

        private void ClearTranscriptButton_Click(object sender, RoutedEventArgs e)
        {
            if (_viewModel.ClearTranscriptCommand.CanExecute(null))
            {
                _viewModel.ClearTranscriptCommand.Execute(null);
            }
        }
    }
}