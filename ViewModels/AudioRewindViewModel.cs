using System;
using System.Collections.ObjectModel;
using System.IO;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Caiqelle.Services;
using Caiqelle.Services.Audio;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Microsoft.UI.Dispatching;
using NAudio.Wave;
using Windows.ApplicationModel.DataTransfer;
using Windows.Storage.Pickers;
using WinRT.Interop;

namespace Caiqelle.ViewModels
{
    public partial class AudioRewindViewModel : ObservableObject, IDisposable
    {
        private readonly AudioRewindService _audioRewindService;
        private readonly AudioExportService _audioExportService;
        private readonly IAudioTranscriptionService _transcriptionService;
        private readonly WhisperModelManager _modelManager;
        private readonly SettingsManager _settingsManager;
        private readonly NotificationService _notificationService;

        private DispatcherQueue? _dispatcherQueue;
        private DispatcherQueueTimer? _refreshTimer;
        private WaveOut? _waveOut;
        private LiveRingWaveProvider? _liveProvider;
        private SnapshotWaveProvider? _snapshotProvider;
        private CancellationTokenSource? _transcriptionCts;
        private AudioTranscriptionResult? _lastTranscriptionResult;
        private double _transcriptOffsetSec = 0.0;
        private bool _isPlaying;
        private bool _isUpdatingFromModel;
        private bool _disposed;

        private TimeSpan _bufferedDuration = TimeSpan.Zero;
        private double _headFromEndSec = 0.0;

        // エディターモード用の固定スナップショット（ライブ録音から完全分離）
        private AudioClipSnapshot? _editorSnapshotClip;
        private float[]? _editorSnapshotPeaks;
        private TimeSpan _editorSnapshotDuration = TimeSpan.Zero;

        // エディターモード用の切り出し区間（スナップショット先頭からの秒数）
        private double _editorStartSec = 0.0;
        private double _editorEndSec = 0.0;

        public event Action<float[], TimeSpan, double, double, double, bool, bool, bool>? WaveformStateUpdated;

        [ObservableProperty] public partial int SelectedSourceIndex { get; set; }
        [ObservableProperty] public partial int SelectedExportFormatIndex { get; set; }
        [ObservableProperty] public partial string StatusTitle { get; set; } = "音声リワインド停止中";
        [ObservableProperty] public partial string StatusDetail { get; set; } = "中音質 (44.1kHz 16bit Stereo) • 最大 5分保持";
        [ObservableProperty] public partial string PauseResumeText { get; set; } = "一時停止";
        [ObservableProperty] public partial string PauseResumeGlyph { get; set; } = "\uE769";
        [ObservableProperty] public partial bool IsRecordingActive { get; set; }
        [ObservableProperty] public partial string WarningMessage { get; set; } = string.Empty;
        [ObservableProperty] public partial bool HasWarning { get; set; }

        [ObservableProperty]
        [NotifyPropertyChangedFor(nameof(IsPreviewMode))]
        [NotifyPropertyChangedFor(nameof(EditorToggleText))]
        [NotifyPropertyChangedFor(nameof(EditorToggleGlyph))]
        [NotifyPropertyChangedFor(nameof(SaveButtonText))]
        public partial bool IsEditorMode { get; set; }

        public bool IsPreviewMode => !IsEditorMode;
        public string EditorToggleText => IsEditorMode ? "プレビューへ戻る" : "エディター";
        public string EditorToggleGlyph => IsEditorMode ? "\uE72B" : "\uE70F";
        public string SaveButtonText => IsEditorMode ? "切り出して保存" : "音声を保存";

        [ObservableProperty] public partial string MainTimerText { get; set; } = "00:00";
        [ObservableProperty] public partial string EditorRangeText { get; set; } = "00:00 〜 00:00（0秒）";
        [ObservableProperty] public partial bool IsLiveBadgeVisible { get; set; }

        [ObservableProperty] public partial double SeekBarMaximum { get; set; } = 1.0;
        [ObservableProperty] public partial double SeekBarValue { get; set; } = 0.0;
        [ObservableProperty] public partial string SeekBarCurrentText { get; set; } = "00:00";
        [ObservableProperty] public partial string SeekBarTotalText { get; set; } = "00:00";

        [ObservableProperty] public partial string PlayPauseGlyph { get; set; } = "\uE768";
        [ObservableProperty] public partial bool HasBufferedAudio { get; set; }
        [ObservableProperty] public partial bool IsExporting { get; set; }

        // 文字起こしオーバーレイ UI 状態
        [ObservableProperty] public partial bool IsTranscriptionPanelOpen { get; set; }
        [ObservableProperty] public partial bool IsTranscriptionBusy { get; set; }
        [ObservableProperty] public partial string TranscriptionStatusText { get; set; } = string.Empty;
        [ObservableProperty] public partial double TranscriptionProgress { get; set; }
        [ObservableProperty] public partial bool IncludeTimestamps { get; set; } = true;
        [ObservableProperty] public partial string TranscriptDisplayText { get; set; } = string.Empty;
        [ObservableProperty] public partial bool HasTranscriptResult { get; set; }

        public ObservableCollection<AudioTranscriptSegment> TranscriptSegments { get; } = new();

        public bool IsTranscriptionAvailable => _transcriptionService.IsAvailable;
        public bool IsWhisperModelDownloaded => _modelManager.IsModelDownloaded;

        public AudioRewindViewModel(
            AudioRewindService audioRewindService,
            AudioExportService audioExportService,
            IAudioTranscriptionService transcriptionService,
            WhisperModelManager modelManager,
            SettingsManager settingsManager,
            NotificationService notificationService)
        {
            _audioRewindService = audioRewindService;
            _audioExportService = audioExportService;
            _transcriptionService = transcriptionService;
            _modelManager = modelManager;
            _settingsManager = settingsManager;
            _notificationService = notificationService;

            _isUpdatingFromModel = true;
            SelectedSourceIndex = (int)_settingsManager.AudioRewindSource;
            SelectedExportFormatIndex = (int)_settingsManager.AudioRewindExportFormat;
            _isUpdatingFromModel = false;

            _audioRewindService.StateChanged += OnServiceStateChanged;
            RefreshStatusText();
        }

        public void StartUiPolling(DispatcherQueue dispatcherQueue)
        {
            _dispatcherQueue = dispatcherQueue;

            if (_settingsManager.IsAudioRewindEnabled && !_audioRewindService.IsRunning)
            {
                _audioRewindService.Start(clearBuffer: false);
            }

            if (_refreshTimer != null) return;

            _refreshTimer = dispatcherQueue.CreateTimer();
            _refreshTimer.Interval = TimeSpan.FromMilliseconds(50);
            _refreshTimer.Tick += (_, _) => OnRefreshTick();
            _refreshTimer.Start();

            OnRefreshTick();
        }

        public void StopUiPolling()
        {
            if (_refreshTimer != null)
            {
                _refreshTimer.Stop();
                _refreshTimer = null;
            }
            StopPlayback();
        }

        partial void OnSelectedSourceIndexChanged(int value)
        {
            if (_isUpdatingFromModel) return;
            var source = (AudioCaptureSource)Math.Clamp(value, 0, 2);
            _settingsManager.AudioRewindSource = source;
            _settingsManager.SaveSettings();
            _audioRewindService.SetSource(source);
            RefreshStatusText();
        }

        partial void OnSelectedExportFormatIndexChanged(int value)
        {
            if (_isUpdatingFromModel) return;
            var format = (AudioExportFormat)Math.Clamp(value, 0, 2);
            _settingsManager.AudioRewindExportFormat = format;
            _settingsManager.SaveSettings();
        }

        [RelayCommand]
        private void ToggleEditorMode()
        {
            if (_isPlaying) StopPlayback();

            if (!IsEditorMode)
            {
                // その時点までの録音データ・波形をスナップショットとして固定（ライブから切り離す）
                var (waveform, clip) = _audioRewindService.CreateEditorSnapshot();
                double totalSec = waveform.BufferedDuration.TotalSeconds;
                if (totalSec < 0.3 || clip.PcmBytes.Length == 0)
                {
                    _notificationService.ShowNotification("編集できる録音データがまだありません", "\uE7BA");
                    return;
                }

                _editorSnapshotClip = clip;
                _editorSnapshotPeaks = waveform.Peaks;
                _editorSnapshotDuration = waveform.BufferedDuration;
                _bufferedDuration = _editorSnapshotDuration;

                // エディター突入時は直近 30秒（または全範囲）を初期選択として開く
                _editorEndSec = totalSec;
                _editorStartSec = Math.Max(0.0, totalSec - Math.Min(30.0, totalSec));
                _headFromEndSec = Math.Max(0.0, totalSec - _editorStartSec);
                IsEditorMode = true;
            }
            else
            {
                IsEditorMode = false;
                ClearEditorSnapshot();
                _headFromEndSec = 0.0;
            }

            UpdateTimeDisplay();
            PushWaveformState();
        }

        [RelayCommand]
        private void SetEditorStartToHead()
        {
            if (!IsEditorMode || _editorSnapshotClip == null) return;
            SyncHeadFromSnapshotPlaybackIfNeeded();

            double totalSec = _editorSnapshotDuration.TotalSeconds;
            double headFromStart = Math.Clamp(totalSec - _headFromEndSec, 0.0, totalSec);
            _editorStartSec = Math.Clamp(headFromStart, 0.0, Math.Max(0.0, _editorEndSec - 0.5));

            UpdateSnapshotPlaybackRangeIfPlaying();
            UpdateTimeDisplay();
            PushWaveformState();
        }

        [RelayCommand]
        private void SetEditorEndToHead()
        {
            if (!IsEditorMode || _editorSnapshotClip == null) return;
            SyncHeadFromSnapshotPlaybackIfNeeded();

            double totalSec = _editorSnapshotDuration.TotalSeconds;
            double headFromStart = Math.Clamp(totalSec - _headFromEndSec, 0.0, totalSec);
            _editorEndSec = Math.Clamp(headFromStart, Math.Min(totalSec, _editorStartSec + 0.5), totalSec);

            UpdateSnapshotPlaybackRangeIfPlaying();
            UpdateTimeDisplay();
            PushWaveformState();
        }

        [RelayCommand]
        private void SelectEditorFullRange()
        {
            if (!IsEditorMode || _editorSnapshotClip == null) return;
            _editorStartSec = 0.0;
            _editorEndSec = _editorSnapshotDuration.TotalSeconds;
            _headFromEndSec = _editorSnapshotDuration.TotalSeconds;

            UpdateSnapshotPlaybackRangeIfPlaying();
            UpdateTimeDisplay();
            PushWaveformState();
        }

        public void OnCanvasHeadScrubbed(double headFromEndSec)
        {
            double maxSec = Math.Max(0.0, GetActiveDurationSeconds());
            _headFromEndSec = Math.Clamp(headFromEndSec, 0.0, maxSec);

            if (IsEditorMode)
            {
                if (_isPlaying && _snapshotProvider != null && _editorSnapshotClip != null)
                {
                    double headFromStart = Math.Clamp(maxSec - _headFromEndSec, 0.0, maxSec);
                    int targetByte = (int)AlignToFrame((long)(headFromStart * _editorSnapshotClip.BytesPerSecond), _editorSnapshotClip.BytesPerFrame);
                    _snapshotProvider.SeekToBytePosition(targetByte);
                }
            }
            else if (_isPlaying && _liveProvider != null)
            {
                var spec = _liveProvider.Spec;
                long newest = _audioRewindService.TotalBytesWritten;
                long oldest = _audioRewindService.OldestAvailableBytePosition;
                long targetAbs = newest - AlignToFrame((long)(_headFromEndSec * spec.BytesPerSecond), spec.BytesPerFrame);
                _liveProvider.SeekToAbsolutePosition(Math.Clamp(targetAbs, oldest, newest));
            }

            UpdateTimeDisplay();
        }

        /// <summary>
        /// シークバー操作（先頭からの秒数）を現在位置・波形・再生位置へリアルタイム反映する
        /// </summary>
        public void SeekFromStartSeconds(double targetFromStartSec)
        {
            double maxSec = Math.Max(0.0, GetActiveDurationSeconds());
            if (maxSec <= 0.05) return;

            double clampedFromStart = Math.Clamp(targetFromStartSec, 0.0, maxSec);
            double headFromEnd = Math.Clamp(maxSec - clampedFromStart, 0.0, maxSec);
            OnCanvasHeadScrubbed(headFromEnd);
            PushWaveformState();
        }

        public void OnCanvasEditorTrimChanged(double startFromStartSec, double endFromStartSec)
        {
            double totalSec = Math.Max(0.0, GetActiveDurationSeconds());
            _editorStartSec = Math.Clamp(startFromStartSec, 0.0, totalSec);
            _editorEndSec = Math.Clamp(endFromStartSec, _editorStartSec, totalSec);

            if (_isPlaying) StopPlayback();
            UpdateTimeDisplay();
        }

        [RelayCommand]
        private void TogglePauseResume()
        {
            if (!_audioRewindService.IsRunning)
            {
                _settingsManager.IsAudioRewindEnabled = true;
                _settingsManager.SaveSettings();
                _audioRewindService.Start(clearBuffer: false);
            }
            else if (_audioRewindService.IsPaused)
            {
                _audioRewindService.Resume();
            }
            else
            {
                _audioRewindService.Pause();
            }
            RefreshStatusText();
        }

        [RelayCommand]
        private void TogglePlayPause()
        {
            if (_isPlaying)
            {
                StopPlayback();
                return;
            }

            try
            {
                StopPlayback();
                IWaveProvider provider;

                if (IsEditorMode && _editorSnapshotClip != null)
                {
                    // エディターモードでは固定スナップショット上の選択区間を正確に再生（ライブ非依存）
                    int totalBytes = _editorSnapshotClip.PcmBytes.Length;
                    int frameBytes = _editorSnapshotClip.BytesPerFrame;
                    if (totalBytes < frameBytes)
                    {
                        _notificationService.ShowNotification("再生できる録音データがまだありません", "\uE7BA");
                        return;
                    }

                    double totalSec = _editorSnapshotDuration.TotalSeconds;
                    double headFromStart = Math.Clamp(totalSec - _headFromEndSec, 0.0, totalSec);
                    double playStartSec = (headFromStart >= _editorStartSec && headFromStart < _editorEndSec - 0.15)
                        ? headFromStart
                        : _editorStartSec;

                    int startByte = Math.Clamp((int)AlignToFrame((long)(playStartSec * _editorSnapshotClip.BytesPerSecond), frameBytes), 0, Math.Max(0, totalBytes - frameBytes));
                    int endByte = Math.Clamp((int)AlignToFrame((long)(_editorEndSec * _editorSnapshotClip.BytesPerSecond), frameBytes), startByte + frameBytes, totalBytes);

                    _snapshotProvider = new SnapshotWaveProvider(_editorSnapshotClip, startByte, endByte);
                    provider = _snapshotProvider;
                }
                else
                {
                    var spec = _audioRewindService.CurrentQualitySpec;
                    long oldest = _audioRewindService.OldestAvailableBytePosition;
                    long newest = _audioRewindService.TotalBytesWritten;
                    long validBytes = newest - oldest;
                    if (validBytes < spec.BytesPerFrame)
                    {
                        _notificationService.ShowNotification("再生できる録音データがまだありません", "\uE7BA");
                        return;
                    }

                    // プレビューモードでは現在シーク位置（ライブ端にいる場合は先頭）からリアルタイム追従再生
                    long startAbs = _headFromEndSec >= 0.5
                        ? newest - AlignToFrame((long)(_headFromEndSec * spec.BytesPerSecond), spec.BytesPerFrame)
                        : oldest;
                    startAbs = Math.Clamp(startAbs, oldest, Math.Max(oldest, newest - spec.BytesPerFrame));

                    _liveProvider = new LiveRingWaveProvider(_audioRewindService, spec, startAbs, long.MaxValue, followLive: true);
                    provider = _liveProvider;
                }

                _waveOut = new WaveOut();
                _waveOut.Init(provider);
                _waveOut.PlaybackStopped += (_, _) =>
                {
                    void ResetUi()
                    {
                        _isPlaying = false;
                        PlayPauseGlyph = "\uE768";
                        UpdateTimeDisplay();
                    }
                    if (_dispatcherQueue != null && !_dispatcherQueue.HasThreadAccess)
                    {
                        _dispatcherQueue.TryEnqueue(ResetUi);
                    }
                    else
                    {
                        ResetUi();
                    }
                };
                _waveOut.Play();
                _isPlaying = true;
                PlayPauseGlyph = "\uE769";
                UpdateTimeDisplay();
            }
            catch (Exception ex)
            {
                System.Diagnostics.Debug.WriteLine($"[AudioRewindViewModel] Playback failed: {ex.Message}");
                StopPlayback();
                _notificationService.ShowNotification("音声プレビューの再生に失敗しました", "\uE7BA");
            }
        }

        [RelayCommand]
        private void SkipBack5Sec() => ShiftHeadSeconds(5.0);

        [RelayCommand]
        private void SkipForward5Sec() => ShiftHeadSeconds(-5.0);

        private void ShiftHeadSeconds(double deltaFromEndSec)
        {
            double maxSec = Math.Max(0.0, GetActiveDurationSeconds());
            _headFromEndSec = Math.Clamp(_headFromEndSec + deltaFromEndSec, 0.0, maxSec);

            if (IsEditorMode)
            {
                if (_isPlaying && _snapshotProvider != null && _editorSnapshotClip != null)
                {
                    double headFromStart = Math.Clamp(maxSec - _headFromEndSec, 0.0, maxSec);
                    int targetByte = (int)AlignToFrame((long)(headFromStart * _editorSnapshotClip.BytesPerSecond), _editorSnapshotClip.BytesPerFrame);
                    _snapshotProvider.SeekToBytePosition(targetByte);
                }
            }
            else if (_isPlaying && _liveProvider != null)
            {
                var spec = _liveProvider.Spec;
                long newest = _audioRewindService.TotalBytesWritten;
                long oldest = _audioRewindService.OldestAvailableBytePosition;
                long targetAbs = newest - AlignToFrame((long)(_headFromEndSec * spec.BytesPerSecond), spec.BytesPerFrame);
                _liveProvider.SeekToAbsolutePosition(Math.Clamp(targetAbs, oldest, newest));
            }

            UpdateTimeDisplay();
            PushWaveformState();
        }

        public async Task SaveAudioAsync(IntPtr ownerHwnd)
        {
            if (IsExporting) return;

            var clip = ExtractClipForExport();
            if (clip.PcmBytes.Length == 0)
            {
                _notificationService.ShowNotification("保存できる録音データがまだありません", "\uE7BA");
                return;
            }

            var format = (AudioExportFormat)Math.Clamp(SelectedExportFormatIndex, 0, 2);
            string ext = format switch
            {
                AudioExportFormat.M4a => ".m4a",
                AudioExportFormat.Mp3 => ".mp3",
                _ => ".wav"
            };
            string label = format switch
            {
                AudioExportFormat.M4a => "M4A オーディオ (AAC)",
                AudioExportFormat.Mp3 => "MP3 オーディオ",
                _ => "WAV オーディオ (無圧縮)"
            };

            var picker = new FileSavePicker
            {
                SuggestedStartLocation = PickerLocationId.MusicLibrary,
                SuggestedFileName = $"Caiqelle_Audio_{DateTime.Now:yyyyMMdd_HHmmss}"
            };
            picker.FileTypeChoices.Add(label, new[] { ext });
            InitializeWithWindow.Initialize(picker, ownerHwnd);

            var file = await picker.PickSaveFileAsync();
            if (file == null) return;

            IsExporting = true;
            try
            {
                var result = await _audioExportService.ExportAsync(clip, file.Path, format);
                if (result.Success)
                {
                    _notificationService.ShowNotification("音声を保存しました", "\uE74E");
                }
                else
                {
                    _notificationService.ShowNotification($"音声の保存に失敗しました: {result.ErrorMessage}", "\uE7BA");
                }
            }
            finally
            {
                IsExporting = false;
            }
        }

        partial void OnIncludeTimestampsChanged(bool value)
        {
            RefreshTranscriptDisplayText();
        }

        public async Task StartTranscriptionAsync()
        {
            if (!_transcriptionService.IsAvailable) return;

            var clip = ExtractClipForExport();
            if (clip.PcmBytes.Length == 0)
            {
                _notificationService.ShowNotification("文字起こしできる録音データがまだありません", "\uE7BA");
                return;
            }

            CancelTranscription();
            _transcriptionCts = new CancellationTokenSource();
            var ct = _transcriptionCts.Token;

            _transcriptOffsetSec = IsEditorMode ? _editorStartSec : 0.0;
            _lastTranscriptionResult = null;
            TranscriptSegments.Clear();
            TranscriptDisplayText = string.Empty;
            HasTranscriptResult = false;
            TranscriptionProgress = 0.0;
            IsTranscriptionPanelOpen = true;
            IsTranscriptionBusy = true;

            try
            {
                if (!_modelManager.IsModelDownloaded)
                {
                    TranscriptionStatusText = "高精度モデルをダウンロード中... (0%)";
                    var dlProgress = new Progress<double>(p =>
                    {
                        double pct = Math.Clamp(p * 100.0, 0.0, 100.0);
                        TranscriptionProgress = pct;
                        TranscriptionStatusText = $"高精度モデルをダウンロード中... ({pct:0}%)";
                    });
                    await _modelManager.DownloadModelAsync(dlProgress, ct);
                }

                TranscriptionProgress = 0.0;
                TranscriptionStatusText = "ローカル音声を解析・文字起こし中...";

                var transProgress = new Progress<double>(p =>
                {
                    double pct = Math.Clamp(p * 100.0, 0.0, 100.0);
                    TranscriptionProgress = pct;
                    TranscriptionStatusText = $"文字起こし中... ({pct:0}%)";
                });

                var result = await _transcriptionService.TranscribeAsync(
                    clip,
                    _settingsManager.AudioTranscriptionLanguage,
                    onSegment: seg =>
                    {
                        void AppendOnUi()
                        {
                            TranscriptSegments.Add(seg);
                            HasTranscriptResult = true;
                            RefreshTranscriptDisplayText();
                        }
                        if (_dispatcherQueue != null && !_dispatcherQueue.HasThreadAccess)
                        {
                            _dispatcherQueue.TryEnqueue(AppendOnUi);
                        }
                        else
                        {
                            AppendOnUi();
                        }
                    },
                    progress: transProgress,
                    cancellationToken: ct);

                _lastTranscriptionResult = result;
                HasTranscriptResult = result.Segments.Count > 0 || !string.IsNullOrWhiteSpace(result.FullText);
                RefreshTranscriptDisplayText();
                TranscriptionProgress = 100.0;
                TranscriptionStatusText = HasTranscriptResult
                    ? $"文字起こし完了（{result.Segments.Count} セグメント）"
                    : "音声からテキストを検出できませんでした";
            }
            catch (OperationCanceledException)
            {
                TranscriptionStatusText = "文字起こしをキャンセルしました";
            }
            catch (Exception ex)
            {
                System.Diagnostics.Debug.WriteLine($"[AudioRewindViewModel] Transcription failed: {ex.Message}");
                TranscriptionStatusText = $"エラー: {ex.Message}";
                _notificationService.ShowNotification($"文字起こしに失敗しました: {ex.Message}", "\uE7BA");
            }
            finally
            {
                IsTranscriptionBusy = false;
            }
        }

        [RelayCommand]
        private void CancelTranscription()
        {
            try
            {
                _transcriptionCts?.Cancel();
                _transcriptionCts?.Dispose();
            }
            catch { }
            _transcriptionCts = null;
        }

        [RelayCommand]
        private void CloseTranscriptionPanel()
        {
            CancelTranscription();
            IsTranscriptionPanelOpen = false;
        }

        [RelayCommand]
        private void CopyTranscript()
        {
            string text = GetFormattedTranscriptText();
            if (string.IsNullOrWhiteSpace(text)) return;

            try
            {
                var dp = new DataPackage();
                dp.SetText(text);
                Clipboard.SetContent(dp);
                Clipboard.Flush();
                _notificationService.ShowNotification("文字起こし結果をコピーしました", "\uE8C8");
            }
            catch (Exception ex)
            {
                System.Diagnostics.Debug.WriteLine($"[AudioRewindViewModel] CopyTranscript failed: {ex.Message}");
            }
        }

        public async Task SaveTranscriptAsync(IntPtr ownerHwnd)
        {
            string text = GetFormattedTranscriptText();
            if (string.IsNullOrWhiteSpace(text)) return;

            var picker = new FileSavePicker
            {
                SuggestedStartLocation = PickerLocationId.DocumentsLibrary,
                SuggestedFileName = $"Caiqelle_Transcript_{DateTime.Now:yyyyMMdd_HHmmss}"
            };
            picker.FileTypeChoices.Add("テキストファイル (.txt)", new[] { ".txt" });
            picker.FileTypeChoices.Add("字幕ファイル (.srt)", new[] { ".srt" });
            InitializeWithWindow.Initialize(picker, ownerHwnd);

            var file = await picker.PickSaveFileAsync();
            if (file == null) return;

            try
            {
                string content = file.Path.EndsWith(".srt", StringComparison.OrdinalIgnoreCase)
                    ? BuildCurrentResult().FormatSrt()
                    : text;
                await File.WriteAllTextAsync(file.Path, content, new UTF8Encoding(encoderShouldEmitUTF8Identifier: true));
                _notificationService.ShowNotification("文字起こし結果を保存しました", "\uE74E");
            }
            catch (Exception ex)
            {
                _notificationService.ShowNotification($"保存に失敗しました: {ex.Message}", "\uE7BA");
            }
        }

        public void SeekToSegment(AudioTranscriptSegment segment)
        {
            if (segment == null) return;
            SeekFromStartSeconds(_transcriptOffsetSec + segment.Start.TotalSeconds);
        }

        private AudioTranscriptionResult BuildCurrentResult()
        {
            if (_lastTranscriptionResult != null) return _lastTranscriptionResult;
            return new AudioTranscriptionResult(string.Empty, TranscriptSegments, string.Empty);
        }

        private string GetFormattedTranscriptText()
        {
            var res = BuildCurrentResult();
            return IncludeTimestamps ? res.FormatTimestampedText() : res.FormatPlainText();
        }

        private void RefreshTranscriptDisplayText()
        {
            TranscriptDisplayText = GetFormattedTranscriptText();
        }

        public void ResetRecordedAudio()
        {
            StopPlayback();
            ClearEditorSnapshot();
            _audioRewindService.ClearBuffer();
            IsEditorMode = false;
            _headFromEndSec = 0.0;
            _editorStartSec = 0.0;
            _editorEndSec = 0.0;
            OnRefreshTick();
            _notificationService.ShowNotification("録音データをリセットしました", "\uE74D");
        }

        private AudioClipSnapshot ExtractClipForExport()
        {
            if (IsEditorMode && _editorSnapshotClip != null)
            {
                // エディターモードでは固定スナップショットから指定範囲を直接切り出す
                int totalBytes = _editorSnapshotClip.PcmBytes.Length;
                int frameBytes = _editorSnapshotClip.BytesPerFrame;
                double totalSec = _editorSnapshotDuration.TotalSeconds;

                double start = Math.Clamp(_editorStartSec, 0.0, totalSec);
                double end = Math.Clamp(_editorEndSec, start, totalSec);
                int startByte = Math.Clamp((int)AlignToFrame((long)Math.Round(start * _editorSnapshotClip.BytesPerSecond), frameBytes), 0, totalBytes);
                int endByte = Math.Clamp((int)AlignToFrame((long)Math.Round(end * _editorSnapshotClip.BytesPerSecond), frameBytes), startByte, totalBytes);
                int length = endByte - startByte;

                if (length < frameBytes)
                {
                    return new AudioClipSnapshot(Array.Empty<byte>(), _editorSnapshotClip.SampleRate, _editorSnapshotClip.Channels, _editorSnapshotClip.BitsPerSample, _editorSnapshotClip.CapturedEndUtc, _editorSnapshotClip.Source, _editorSnapshotClip.QualityPreset);
                }

                var sliced = new byte[length];
                Buffer.BlockCopy(_editorSnapshotClip.PcmBytes, startByte, sliced, 0, length);
                return new AudioClipSnapshot(sliced, _editorSnapshotClip.SampleRate, _editorSnapshotClip.Channels, _editorSnapshotClip.BitsPerSample, _editorSnapshotClip.CapturedEndUtc, _editorSnapshotClip.Source, _editorSnapshotClip.QualityPreset);
            }

            var spec = _audioRewindService.CurrentQualitySpec;
            double liveSec = _bufferedDuration.TotalSeconds;
            if (liveSec <= 0.05)
            {
                return new AudioClipSnapshot(Array.Empty<byte>(), spec.SampleRate, spec.Channels, spec.BitsPerSample, DateTimeOffset.UtcNow, _audioRewindService.CurrentSource, spec.Preset);
            }

            // プレビューモードでは保持中の全録音データを保存
            return _audioRewindService.ExtractRange(TimeSpan.Zero, TimeSpan.FromSeconds(liveSec));
        }

        private void OnRefreshTick()
        {
            if (IsEditorMode && _editorSnapshotClip != null && _editorSnapshotPeaks != null)
            {
                // エディターモード時はライブ録音から切り離し、固定スナップショットのみを表示・再生
                _bufferedDuration = _editorSnapshotDuration;
                HasBufferedAudio = _editorSnapshotDuration.TotalSeconds >= 0.3;

                SyncHeadFromSnapshotPlaybackIfNeeded();
                UpdateTimeDisplay();
                WaveformStateUpdated?.Invoke(
                    _editorSnapshotPeaks,
                    _editorSnapshotDuration,
                    _editorStartSec,
                    _editorEndSec,
                    _headFromEndSec,
                    false,
                    _isPlaying,
                    true);
                return;
            }

            var snapshot = _audioRewindService.GetWaveformSnapshot();
            _bufferedDuration = snapshot.BufferedDuration;
            HasBufferedAudio = _bufferedDuration.TotalSeconds >= 0.3;

            if (_isPlaying && _liveProvider != null)
            {
                long newest = _audioRewindService.TotalBytesWritten;
                long diffBytes = Math.Max(0, newest - _liveProvider.CurrentAbsolutePosition);
                _headFromEndSec = Math.Clamp((double)diffBytes / _liveProvider.Spec.BytesPerSecond, 0.0, _bufferedDuration.TotalSeconds);
            }

            UpdateTimeDisplay();
            WaveformStateUpdated?.Invoke(
                snapshot.Peaks,
                _bufferedDuration,
                _editorStartSec,
                _editorEndSec,
                _headFromEndSec,
                IsRecordingActive,
                _isPlaying,
                false);
        }

        private void PushWaveformState()
        {
            if (IsEditorMode && _editorSnapshotPeaks != null)
            {
                WaveformStateUpdated?.Invoke(
                    _editorSnapshotPeaks,
                    _editorSnapshotDuration,
                    _editorStartSec,
                    _editorEndSec,
                    _headFromEndSec,
                    false,
                    _isPlaying,
                    true);
                return;
            }

            var snapshot = _audioRewindService.GetWaveformSnapshot();
            WaveformStateUpdated?.Invoke(
                snapshot.Peaks,
                snapshot.BufferedDuration,
                _editorStartSec,
                _editorEndSec,
                _headFromEndSec,
                IsRecordingActive,
                _isPlaying,
                false);
        }

        private double GetActiveDurationSeconds()
            => IsEditorMode && _editorSnapshotClip != null
                ? _editorSnapshotDuration.TotalSeconds
                : _bufferedDuration.TotalSeconds;

        private void SyncHeadFromSnapshotPlaybackIfNeeded()
        {
            if (!_isPlaying || _snapshotProvider == null || _editorSnapshotClip == null) return;
            double totalSec = _editorSnapshotDuration.TotalSeconds;
            double posSec = (double)_snapshotProvider.CurrentBytePosition / _editorSnapshotClip.BytesPerSecond;
            _headFromEndSec = Math.Clamp(totalSec - posSec, 0.0, totalSec);
        }

        private void UpdateSnapshotPlaybackRangeIfPlaying()
        {
            if (!_isPlaying || _snapshotProvider == null || _editorSnapshotClip == null) return;
            int totalBytes = _editorSnapshotClip.PcmBytes.Length;
            int frameBytes = _editorSnapshotClip.BytesPerFrame;
            int startByte = Math.Clamp((int)AlignToFrame((long)(_editorStartSec * _editorSnapshotClip.BytesPerSecond), frameBytes), 0, Math.Max(0, totalBytes - frameBytes));
            int endByte = Math.Clamp((int)AlignToFrame((long)(_editorEndSec * _editorSnapshotClip.BytesPerSecond), frameBytes), startByte + frameBytes, totalBytes);
            _snapshotProvider.UpdateEndByte(endByte);
        }

        private void ClearEditorSnapshot()
        {
            bool hadSnapshot = _editorSnapshotClip != null;
            _editorSnapshotClip = null;
            _editorSnapshotPeaks = null;
            _editorSnapshotDuration = TimeSpan.Zero;
            if (hadSnapshot)
            {
                AudioRingBuffer.RequestMemoryReclaimAsync();
            }
        }

        private void UpdateTimeDisplay()
        {
            double totalSec = GetActiveDurationSeconds();
            double headFromStart = Math.Clamp(totalSec - _headFromEndSec, 0.0, totalSec);

            SeekBarMaximum = Math.Max(0.1, totalSec);
            SeekBarValue = headFromStart;
            SeekBarCurrentText = FormatMmSsFloor(TimeSpan.FromSeconds(headFromStart));
            SeekBarTotalText = FormatMmSsFloor(TimeSpan.FromSeconds(totalSec));

            if (IsEditorMode)
            {
                double span = Math.Max(0.0, _editorEndSec - _editorStartSec);
                MainTimerText = FormatMmSsFloor(TimeSpan.FromSeconds(headFromStart));
                IsLiveBadgeVisible = false;
                EditorRangeText = $"{FormatMmSsFloor(TimeSpan.FromSeconds(_editorStartSec))} 〜 {FormatMmSsFloor(TimeSpan.FromSeconds(_editorEndSec))}（長さ {FormatJapaneseDuration(TimeSpan.FromSeconds(span))}）";
            }
            else if (_isPlaying && _liveProvider != null)
            {
                long elapsedBytes = Math.Max(0, _liveProvider.CurrentAbsolutePosition - _liveProvider.StartAbsolutePosition);
                MainTimerText = FormatMmSsFloor(TimeSpan.FromSeconds((double)elapsedBytes / _liveProvider.Spec.BytesPerSecond));
                IsLiveBadgeVisible = _liveProvider.FollowLive && _headFromEndSec < 0.5;
            }
            else if (_headFromEndSec >= 0.5 && totalSec > 0.5)
            {
                MainTimerText = FormatMmSsFloor(TimeSpan.FromSeconds(headFromStart));
                IsLiveBadgeVisible = false;
            }
            else
            {
                MainTimerText = FormatMmSsFloor(_bufferedDuration);
                IsLiveBadgeVisible = IsRecordingActive;
            }
        }

        private void OnServiceStateChanged(object? sender, EventArgs e)
        {
            if (_dispatcherQueue != null && !_dispatcherQueue.HasThreadAccess)
            {
                _dispatcherQueue.TryEnqueue(RefreshStatusText);
            }
            else
            {
                RefreshStatusText();
            }
        }

        private void RefreshStatusText()
        {
            int minutes = Math.Max(1, _audioRewindService.CapacitySeconds / 60);
            var spec = _audioRewindService.CurrentQualitySpec;
            string sourceText = _audioRewindService.CurrentSource switch
            {
                AudioCaptureSource.MicOnly => "マイク",
                AudioCaptureSource.Both => "システム音声 + マイク",
                _ => "システム音声"
            };

            if (_audioRewindService.IsRunning && !_audioRewindService.IsPaused)
            {
                IsRecordingActive = true;
                StatusTitle = "音声リワインド録音中";
                StatusDetail = $"{spec.SummaryLabel} • {sourceText} • 最大 {minutes}分保持";
                PauseResumeText = "一時停止";
                PauseResumeGlyph = "\uE769";
            }
            else if (_audioRewindService.IsRunning && _audioRewindService.IsPaused)
            {
                IsRecordingActive = false;
                StatusTitle = "音声リワインド一時停止中";
                StatusDetail = $"{spec.SummaryLabel} • {sourceText} • バッファ保持中";
                PauseResumeText = "再開";
                PauseResumeGlyph = "\uE768";
            }
            else
            {
                IsRecordingActive = false;
                StatusTitle = "音声リワインド停止中";
                StatusDetail = $"{spec.SummaryLabel} • {sourceText} • 最大 {minutes}分保持";
                PauseResumeText = "録音開始";
                PauseResumeGlyph = "\uE768";
            }

            WarningMessage = _audioRewindService.LastWarningMessage ?? string.Empty;
            HasWarning = !string.IsNullOrWhiteSpace(WarningMessage);
            UpdateTimeDisplay();
        }

        private void StopPlayback()
        {
            _isPlaying = false;
            PlayPauseGlyph = "\uE768";
            try { _waveOut?.Stop(); } catch { }
            try { _waveOut?.Dispose(); } catch { }
            _waveOut = null;
            _liveProvider = null;
            _snapshotProvider = null;
            UpdateTimeDisplay();
        }

        private static long AlignToFrame(long bytes, int frameBytes) => bytes - (bytes % frameBytes);

        private static string FormatMmSsFloor(TimeSpan ts)
        {
            if (ts < TimeSpan.Zero) ts = TimeSpan.Zero;
            int totalSec = (int)Math.Floor(ts.TotalSeconds);
            return $"{totalSec / 60:00}:{totalSec % 60:00}";
        }

        private static string FormatJapaneseDuration(TimeSpan ts)
        {
            int totalSec = Math.Max(0, (int)Math.Floor(ts.TotalSeconds));
            if (totalSec < 60) return $"{totalSec}秒";
            int mins = totalSec / 60;
            int secs = totalSec % 60;
            return secs == 0 ? $"{mins}分" : $"{mins}分{secs}秒";
        }

        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;
            _audioRewindService.StateChanged -= OnServiceStateChanged;
            CancelTranscription();
            StopUiPolling();
            ClearEditorSnapshot();
        }

        /// <summary>
        /// エディターモード専用：固定スナップショットの PCM バイト列から指定範囲を再生する IWaveProvider
        /// </summary>
        private sealed class SnapshotWaveProvider : IWaveProvider
        {
            private readonly AudioClipSnapshot _clip;
            private readonly object _lock = new();
            private int _currentPos;
            private int _endPos;

            public WaveFormat WaveFormat { get; }
            public int CurrentBytePosition { get { lock (_lock) { return _currentPos; } } }

            public SnapshotWaveProvider(AudioClipSnapshot clip, int startByte, int endByte)
            {
                _clip = clip;
                WaveFormat = new WaveFormat(clip.SampleRate, clip.BitsPerSample, clip.Channels);
                _currentPos = startByte;
                _endPos = endByte;
            }

            public void SeekToBytePosition(int bytePos)
            {
                lock (_lock)
                {
                    int frame = _clip.BytesPerFrame;
                    int aligned = bytePos - (bytePos % frame);
                    _currentPos = Math.Clamp(aligned, 0, _clip.PcmBytes.Length);
                }
            }

            public void UpdateEndByte(int endByte)
            {
                lock (_lock)
                {
                    int frame = _clip.BytesPerFrame;
                    int aligned = endByte - (endByte % frame);
                    _endPos = Math.Clamp(aligned, 0, _clip.PcmBytes.Length);
                }
            }

            public int Read(byte[] buffer, int offset, int count) => Read(buffer.AsSpan(offset, count));

            public int Read(Span<byte> buffer)
            {
                lock (_lock)
                {
                    int frame = _clip.BytesPerFrame;
                    int remaining = _endPos - _currentPos;
                    if (remaining < frame) return 0;

                    int toRead = Math.Min(buffer.Length, remaining);
                    toRead -= toRead % frame;
                    if (toRead <= 0) return 0;

                    _clip.PcmBytes.AsSpan(_currentPos, toRead).CopyTo(buffer);
                    _currentPos += toRead;
                    return toRead;
                }
            }
        }

        private sealed class LiveRingWaveProvider : IWaveProvider
        {
            private readonly AudioRewindService _service;
            private readonly object _lock = new();
            private long _currentAbsPos;
            private long _endAbsPos;
            private bool _followLive;

            public AudioQualitySpec Spec { get; }
            public WaveFormat WaveFormat { get; }
            public long StartAbsolutePosition { get; }
            public long CurrentAbsolutePosition { get { lock (_lock) { return _currentAbsPos; } } }
            public bool FollowLive { get { lock (_lock) { return _followLive; } } }

            public LiveRingWaveProvider(AudioRewindService service, AudioQualitySpec spec, long startAbsPos, long endAbsPos, bool followLive)
            {
                _service = service;
                Spec = spec;
                WaveFormat = new WaveFormat(spec.SampleRate, spec.BitsPerSample, spec.Channels);
                StartAbsolutePosition = startAbsPos;
                _currentAbsPos = startAbsPos;
                _endAbsPos = endAbsPos;
                _followLive = followLive;
            }

            public void SeekToAbsolutePosition(long absPos)
            {
                lock (_lock)
                {
                    _currentAbsPos = absPos - (absPos % Spec.BytesPerFrame);
                }
            }

            public int Read(byte[] buffer, int offset, int count) => Read(buffer.AsSpan(offset, count));

            public int Read(Span<byte> buffer)
            {
                lock (_lock)
                {
                    int frameBytes = Spec.BytesPerFrame;
                    int toRead = buffer.Length - (buffer.Length % frameBytes);
                    if (toRead <= 0) return 0;

                    if (!_followLive)
                    {
                        long remaining = _endAbsPos - _currentAbsPos;
                        if (remaining <= 0) return 0;
                        toRead = (int)Math.Min(toRead, remaining);
                        toRead -= toRead % frameBytes;
                        if (toRead <= 0) return 0;
                    }

                    long oldest = _service.OldestAvailableBytePosition;
                    if (_currentAbsPos < oldest)
                    {
                        _currentAbsPos = oldest;
                    }

                    var temp = System.Buffers.ArrayPool<byte>.Shared.Rent(toRead);
                    try
                    {
                        int read = _service.ReadFromAbsolutePosition(_currentAbsPos, temp, 0, toRead);
                        if (read > 0)
                        {
                            temp.AsSpan(0, read).CopyTo(buffer);
                            _currentAbsPos += read;
                        }

                        if (read < toRead)
                        {
                            if (_followLive && _service.IsRunning && !_service.IsPaused)
                            {
                                buffer.Slice(read, toRead - read).Clear();
                                return toRead;
                            }
                            return read;
                        }

                        return read;
                    }
                    finally
                    {
                        System.Buffers.ArrayPool<byte>.Shared.Return(temp);
                    }
                }
            }
        }
    }
}
