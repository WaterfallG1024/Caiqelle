using System;
using System.IO;
using System.Threading.Tasks;
using Caiqelle.Services;
using Caiqelle.Services.Audio;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Microsoft.UI.Dispatching;
using NAudio.Wave;
using Windows.Storage.Pickers;
using WinRT.Interop;

namespace Caiqelle.ViewModels
{
    public partial class AudioRewindViewModel : ObservableObject, IDisposable
    {
        private readonly AudioRewindService _audioRewindService;
        private readonly AudioExportService _audioExportService;
        private readonly IAudioTranscriptionService _transcriptionService;
        private readonly SettingsManager _settingsManager;
        private readonly NotificationService _notificationService;

        private DispatcherQueue? _dispatcherQueue;
        private DispatcherQueueTimer? _refreshTimer;
        private WaveOut? _waveOut;
        private LiveRingWaveProvider? _liveProvider;
        private bool _isPlaying;
        private bool _isUpdatingFromModel;
        private bool _disposed;

        private TimeSpan _bufferedDuration = TimeSpan.Zero;
        private double _headFromEndSec = 0.0;

        // エディターモード用の切り出し区間（録音バッファ先頭からの秒数）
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

        [ObservableProperty] public partial string PlayPauseGlyph { get; set; } = "\uE768";
        [ObservableProperty] public partial bool HasBufferedAudio { get; set; }
        [ObservableProperty] public partial bool IsExporting { get; set; }

        public bool IsTranscriptionAvailable => _transcriptionService.IsAvailable;

        public AudioRewindViewModel(
            AudioRewindService audioRewindService,
            AudioExportService audioExportService,
            IAudioTranscriptionService transcriptionService,
            SettingsManager settingsManager,
            NotificationService notificationService)
        {
            _audioRewindService = audioRewindService;
            _audioExportService = audioExportService;
            _transcriptionService = transcriptionService;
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
                double totalSec = _bufferedDuration.TotalSeconds;
                if (totalSec < 0.3)
                {
                    _notificationService.ShowNotification("編集できる録音データがまだありません", "\uE7BA");
                    return;
                }

                // エディター突入時は直近 30秒（または全範囲）を初期選択として開く
                _editorEndSec = totalSec;
                _editorStartSec = Math.Max(0.0, totalSec - Math.Min(30.0, totalSec));
                _headFromEndSec = Math.Max(0.0, totalSec - _editorStartSec);
                IsEditorMode = true;
            }
            else
            {
                IsEditorMode = false;
                _headFromEndSec = 0.0;
            }

            UpdateTimeDisplay();
            PushWaveformState();
        }

        [RelayCommand]
        private void SetEditorStartToHead()
        {
            if (!IsEditorMode) return;
            double totalSec = _bufferedDuration.TotalSeconds;
            double headFromStart = Math.Clamp(totalSec - _headFromEndSec, 0.0, totalSec);
            _editorStartSec = Math.Clamp(headFromStart, 0.0, Math.Max(0.0, _editorEndSec - 0.5));
            UpdateTimeDisplay();
            PushWaveformState();
        }

        [RelayCommand]
        private void SetEditorEndToHead()
        {
            if (!IsEditorMode) return;
            double totalSec = _bufferedDuration.TotalSeconds;
            double headFromStart = Math.Clamp(totalSec - _headFromEndSec, 0.0, totalSec);
            _editorEndSec = Math.Clamp(headFromStart, Math.Min(totalSec, _editorStartSec + 0.5), totalSec);
            UpdateTimeDisplay();
            PushWaveformState();
        }

        [RelayCommand]
        private void SelectEditorFullRange()
        {
            if (!IsEditorMode) return;
            _editorStartSec = 0.0;
            _editorEndSec = _bufferedDuration.TotalSeconds;
            _headFromEndSec = _bufferedDuration.TotalSeconds;
            UpdateTimeDisplay();
            PushWaveformState();
        }

        public void OnCanvasHeadScrubbed(double headFromEndSec)
        {
            double maxSec = Math.Max(0.0, _bufferedDuration.TotalSeconds);
            _headFromEndSec = Math.Clamp(headFromEndSec, 0.0, maxSec);

            if (_isPlaying && _liveProvider != null)
            {
                var spec = _liveProvider.Spec;
                long newest = _audioRewindService.TotalBytesWritten;
                long oldest = _audioRewindService.OldestAvailableBytePosition;
                long targetAbs = newest - AlignToFrame((long)(_headFromEndSec * spec.BytesPerSecond), spec.BytesPerFrame);
                _liveProvider.SeekToAbsolutePosition(Math.Clamp(targetAbs, oldest, newest));
            }

            UpdateTimeDisplay();
        }

        public void OnCanvasEditorTrimChanged(double startFromStartSec, double endFromStartSec)
        {
            double totalSec = Math.Max(0.0, _bufferedDuration.TotalSeconds);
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

            var spec = _audioRewindService.CurrentQualitySpec;
            long oldest = _audioRewindService.OldestAvailableBytePosition;
            long newest = _audioRewindService.TotalBytesWritten;
            long validBytes = newest - oldest;
            if (validBytes < spec.BytesPerFrame)
            {
                _notificationService.ShowNotification("再生できる録音データがまだありません", "\uE7BA");
                return;
            }

            try
            {
                StopPlayback();

                long startAbs;
                long endAbs;
                bool followLive;

                if (IsEditorMode)
                {
                    // エディターモードでは選択区間だけを正確に再生
                    startAbs = oldest + AlignToFrame((long)(_editorStartSec * spec.BytesPerSecond), spec.BytesPerFrame);
                    endAbs = oldest + AlignToFrame((long)(_editorEndSec * spec.BytesPerSecond), spec.BytesPerFrame);
                    startAbs = Math.Clamp(startAbs, oldest, Math.Max(oldest, newest - spec.BytesPerFrame));
                    endAbs = Math.Clamp(endAbs, startAbs + spec.BytesPerFrame, newest);
                    followLive = false;
                }
                else
                {
                    // プレビューモードでは現在シーク位置（ライブ端にいる場合は先頭）からリアルタイム追従再生
                    if (_headFromEndSec >= 0.5)
                    {
                        startAbs = newest - AlignToFrame((long)(_headFromEndSec * spec.BytesPerSecond), spec.BytesPerFrame);
                    }
                    else
                    {
                        startAbs = oldest;
                    }
                    startAbs = Math.Clamp(startAbs, oldest, Math.Max(oldest, newest - spec.BytesPerFrame));
                    endAbs = long.MaxValue;
                    followLive = true;
                }

                _liveProvider = new LiveRingWaveProvider(_audioRewindService, spec, startAbs, endAbs, followLive);
                _waveOut = new WaveOut();
                _waveOut.Init(_liveProvider);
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
            double maxSec = Math.Max(0.0, _bufferedDuration.TotalSeconds);
            _headFromEndSec = Math.Clamp(_headFromEndSec + deltaFromEndSec, 0.0, maxSec);

            if (_isPlaying && _liveProvider != null)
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

        public async Task TranscribeIfAvailableAsync()
        {
            if (!_transcriptionService.IsAvailable) return;

            var clip = ExtractClipForExport();
            if (clip.PcmBytes.Length == 0) return;

            try
            {
                var result = await _transcriptionService.TranscribeAsync(clip);
                if (!string.IsNullOrWhiteSpace(result.FullText))
                {
                    _notificationService.ShowNotification("文字起こしが完了しました", "\uE8C8");
                }
            }
            catch (Exception ex)
            {
                _notificationService.ShowNotification($"文字起こしに失敗しました: {ex.Message}", "\uE7BA");
            }
        }

        public void ResetRecordedAudio()
        {
            StopPlayback();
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
            var spec = _audioRewindService.CurrentQualitySpec;
            double totalSec = _bufferedDuration.TotalSeconds;
            if (totalSec <= 0.05)
            {
                return new AudioClipSnapshot(Array.Empty<byte>(), spec.SampleRate, spec.Channels, spec.BitsPerSample, DateTimeOffset.UtcNow, _audioRewindService.CurrentSource, spec.Preset);
            }

            if (IsEditorMode)
            {
                double start = Math.Clamp(_editorStartSec, 0.0, totalSec);
                double end = Math.Clamp(_editorEndSec, start, totalSec);
                return _audioRewindService.ExtractRange(TimeSpan.FromSeconds(start), TimeSpan.FromSeconds(end));
            }

            // プレビューモードでは保持中の全録音データを保存
            return _audioRewindService.ExtractRange(TimeSpan.Zero, TimeSpan.FromSeconds(totalSec));
        }

        private void OnRefreshTick()
        {
            var snapshot = _audioRewindService.GetWaveformSnapshot();
            _bufferedDuration = snapshot.BufferedDuration;
            HasBufferedAudio = _bufferedDuration.TotalSeconds >= 0.3;

            if (IsEditorMode && _editorEndSec > _bufferedDuration.TotalSeconds)
            {
                _editorEndSec = _bufferedDuration.TotalSeconds;
                if (_editorStartSec > _editorEndSec) _editorStartSec = 0.0;
            }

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
                IsEditorMode);
        }

        private void PushWaveformState()
        {
            var snapshot = _audioRewindService.GetWaveformSnapshot();
            WaveformStateUpdated?.Invoke(
                snapshot.Peaks,
                snapshot.BufferedDuration,
                _editorStartSec,
                _editorEndSec,
                _headFromEndSec,
                IsRecordingActive,
                _isPlaying,
                IsEditorMode);
        }

        private void UpdateTimeDisplay()
        {
            double totalSec = _bufferedDuration.TotalSeconds;
            double headFromStart = Math.Clamp(totalSec - _headFromEndSec, 0.0, totalSec);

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
            StopUiPolling();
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
