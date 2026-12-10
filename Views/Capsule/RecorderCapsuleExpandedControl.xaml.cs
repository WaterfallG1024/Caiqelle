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
        private readonly Action _openPreviewAction;
        private readonly Action _openDetailedSettingsAction;
        private readonly Action _saveTranscriptAction;
        private readonly Action? _closePanelAction;
        private readonly Microsoft.UI.Dispatching.DispatcherQueueTimer _timerRefreshTimer;
        private bool _isSyncingUi;

        public RecorderCapsuleExpandedControl(
            AudioRewindViewModel viewModel,
            SettingsManager settings,
            Action openPreviewAction,
            Action openDetailedSettingsAction,
            Action saveTranscriptAction,
            Action? closePanelAction = null)
        {
            _viewModel = viewModel;
            _settings = settings;
            _openPreviewAction = openPreviewAction;
            _openDetailedSettingsAction = openDetailedSettingsAction;
            _saveTranscriptAction = saveTranscriptAction;
            _closePanelAction = closePanelAction;

            this.InitializeComponent();

            TranscriptItemsControl.ItemsSource = _viewModel.FilteredTranscriptSegments;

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
            _viewModel.TranscriptSegments.CollectionChanged -= OnTranscriptSegmentsChanged;
            _viewModel.TranscriptSegments.CollectionChanged += OnTranscriptSegmentsChanged;
            _settings.CaiqelleBarSettingsChanged -= OnExternalSettingsChanged;
            _settings.CaiqelleBarSettingsChanged += OnExternalSettingsChanged;
            _settings.BackgroundTranscriptionSettingChanged -= OnExternalSettingsChanged;
            _settings.BackgroundTranscriptionSettingChanged += OnExternalSettingsChanged;
            _viewModel.SetCapsuleTranscriptActive(true, DispatcherQueue);
            _timerRefreshTimer.Start();
            SyncFromViewModel();
        }

        private void OnUnloaded(object sender, RoutedEventArgs e)
        {
            _timerRefreshTimer.Stop();
            _viewModel.SetCapsuleTranscriptActive(false);
            _viewModel.PropertyChanged -= OnViewModelPropertyChanged;
            _viewModel.TranscriptSegments.CollectionChanged -= OnTranscriptSegmentsChanged;
            _settings.CaiqelleBarSettingsChanged -= OnExternalSettingsChanged;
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

        private void OnTranscriptSegmentsChanged(object? sender, NotifyCollectionChangedEventArgs e)
        {
            DispatcherQueue.TryEnqueue(() =>
            {
                if (TranscriptTabPanel.Visibility == Visibility.Visible)
                {
                    TranscriptScrollViewer.UpdateLayout();
                    TranscriptScrollViewer.ChangeView(null, TranscriptScrollViewer.ScrollableHeight, null, true);
                }
            });
        }

        private void SyncFromViewModel()
        {
            _isSyncingUi = true;
            try
            {
                bool isRecording = _viewModel.IsRecorderRecording;
                TimerTextBlock.Text = _viewModel.GetCurrentRecorderTimerText();
                StatusSubTextBlock.Text = !isRecording
                    ? (_settings.IsAudioRewindEnabled ? "音声リワインド録画中" : "録音待機中")
                    : (_viewModel.IsRecorderPaused ? "一時停止中" : "レコーダー録音中");

                IdleStartPanel.Visibility = isRecording ? Visibility.Collapsed : Visibility.Visible;
                RecordingActionGrid.Visibility = isRecording ? Visibility.Visible : Visibility.Collapsed;
                if (!isRecording)
                {
                    bool rewindOn = _settings.IsAudioRewindEnabled;
                    IdleRewindModesGrid.Visibility = rewindOn ? Visibility.Visible : Visibility.Collapsed;
                    IdleSimpleStartButton.Visibility = rewindOn ? Visibility.Collapsed : Visibility.Visible;
                }

                PauseResumeLabel.Text = _viewModel.RecorderPauseButtonText;
                PauseResumeIcon.Glyph = _viewModel.RecorderPauseButtonGlyph;

                bool isLive = _viewModel.IsLiveTranscriptionRunning;
                LiveTranscriptLabel.Text = isLive ? "文字起こし停止" : "文字起こし開始";
                LiveTranscriptIcon.Glyph = isLive ? "\uE71A" : "\uE8D2";

                // ライブ文字起こしON、またはファイル文字起こし実行中・結果ありのときに「文字起こし」タブを表示
                bool showTranscriptTab = isLive || _viewModel.IsFileTranscriptionBusy || _viewModel.HasTranscriptResult;
                TranscriptTabItem.Visibility = showTranscriptTab ? Visibility.Visible : Visibility.Collapsed;
                if (!showTranscriptTab && CapsuleTabBar.SelectedItem == TranscriptTabItem)
                {
                    CapsuleTabBar.SelectedItem = RecorderTabItem;
                }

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

                // バックグラウンド文字起こし・指定フォルダー自動保存の同期
                BackgroundTranscriptToggle.IsOn = _settings.IsBackgroundTranscriptionEnabled;
                AutoExportToggle.IsOn = _settings.IsAutoExportTranscriptEnabled;
                AutoExportModeComboBox.IsEnabled = _settings.IsAutoExportTranscriptEnabled;
                int exportModeIdx = Math.Clamp((int)_settings.RecorderAutoExportMode, 0, 2);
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
            bool canShowTranscript = _viewModel.IsLiveTranscriptionRunning
                || _viewModel.IsFileTranscriptionBusy
                || _viewModel.HasTranscriptResult;
            bool showTranscript = sender.SelectedItem == TranscriptTabItem && canShowTranscript;
            RecorderTabPanel.Visibility = showTranscript ? Visibility.Collapsed : Visibility.Visible;
            TranscriptTabPanel.Visibility = showTranscript ? Visibility.Visible : Visibility.Collapsed;

            if (showTranscript)
            {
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

        private void AutoExportToggle_Toggled(object sender, RoutedEventArgs e)
        {
            if (_isSyncingUi) return;
            AutoExportModeComboBox.IsEnabled = AutoExportToggle.IsOn;
            if (_settings.IsAutoExportTranscriptEnabled != AutoExportToggle.IsOn)
            {
                _settings.IsAutoExportTranscriptEnabled = AutoExportToggle.IsOn;
                _settings.SaveSettings();
            }
        }

        private void AutoExportModeComboBox_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            if (_isSyncingUi || AutoExportModeComboBox.SelectedIndex < 0) return;
            var mode = (RecorderAutoExportMode)Math.Clamp(AutoExportModeComboBox.SelectedIndex, 0, 2);
            if (_settings.RecorderAutoExportMode != mode)
            {
                _settings.RecorderAutoExportMode = mode;
                _settings.SaveSettings();
            }
        }

        private void OpenPreviewButton_Click(object sender, RoutedEventArgs e)
        {
            _openPreviewAction();
        }

        private void OpenDetailedSettingsButton_Click(object sender, RoutedEventArgs e)
        {
            _openDetailedSettingsAction();
        }

        private void ClosePanelButton_Click(object sender, RoutedEventArgs e)
        {
            _closePanelAction?.Invoke();
        }

        private async void StartKeepRewindButton_Click(object sender, RoutedEventArgs e)
        {
            await _viewModel.StartRecorderWithModeAsync(RecorderStartMode.KeepRewindAndMerge, IntPtr.Zero);
            SyncFromViewModel();
        }

        private async void StartResetRewindButton_Click(object sender, RoutedEventArgs e)
        {
            await _viewModel.StartRecorderWithModeAsync(RecorderStartMode.ResetRewind, IntPtr.Zero);
            SyncFromViewModel();
        }

        private async void StartSplitRewindButton_Click(object sender, RoutedEventArgs e)
        {
            await _viewModel.StartRecorderWithModeAsync(RecorderStartMode.SplitAndSaveRewind, IntPtr.Zero);
            SyncFromViewModel();
        }

        private void SearchToggleButton_Click(object sender, RoutedEventArgs e)
        {
            bool show = CapsuleSearchBar.Visibility != Visibility.Visible;
            CapsuleSearchBar.Visibility = show ? Visibility.Visible : Visibility.Collapsed;
            if (show)
            {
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
