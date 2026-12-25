using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.IO;
using System.Linq;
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
    /// <summary>
    /// 音声リワインド軸の録音開始モード
    /// </summary>
    public enum RecorderStartMode
    {
        /// <summary>自動リセットOFFで録音開始（過去のリワインドデータと統合して保存）</summary>
        KeepRewindAndMerge = 0,
        /// <summary>自動リセットONで録音開始（過去のリワインドデータをクリアして新規録音）</summary>
        ResetRewind = 1,
        /// <summary>分割録音（過去のリワインドデータを即座にROMへ保存してから新規録音）</summary>
        SplitAndSaveRewind = 2
    }

    public partial class AudioRewindViewModel : ObservableObject, IDisposable
    {
        private readonly AudioRewindService _audioRewindService;
        private readonly AudioExportService _audioExportService;
        private readonly IAudioTranscriptionService _transcriptionService;
        private readonly SherpaModelManager _modelManager;
        private readonly SettingsManager _settingsManager;
        private readonly NotificationService _notificationService;

        private DispatcherQueue? _dispatcherQueue;
        private DispatcherQueueTimer? _refreshTimer;
        private WaveOut? _waveOut;
        private LiveRingWaveProvider? _liveProvider;
        private SnapshotWaveProvider? _snapshotProvider;
        private CancellationTokenSource? _modelDownloadCts;
        private CancellationTokenSource? _fileTranscriptionCts;
        private CancellationTokenSource? _liveTranscriptionCts;
        private AudioTranscriptionResult? _lastTranscriptionResult;
        private readonly List<AudioTranscriptSegment> _rawTranscriptSegments = new();
        private bool _isFileTranscriptSource;
        private DateTimeOffset _liveSessionStartUtc;
        private long _liveTranscribedAbsPos = -1;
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
        public event Action<bool>? TranscriptWindowVisibilityRequested;
        public event Action? OpenAudioSettingsRequested;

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
        [NotifyPropertyChangedFor(nameof(IsSaveButtonVisible))]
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

        // プレビューウィンドウ上部のモデルダウンロード・読み込み状態
        [ObservableProperty] public partial bool IsModelDownloading { get; set; }
        [ObservableProperty] public partial bool IsModelLoading { get; set; }
        [ObservableProperty] public partial double ModelDownloadProgress { get; set; }
        [ObservableProperty] public partial string ModelDownloadStatusText { get; set; } = string.Empty;

        // リアルタイム文字起こし ON / 停止 状態（通常レコーダー専用）
        [ObservableProperty]
        [NotifyPropertyChangedFor(nameof(LiveToggleButtonText))]
        [NotifyPropertyChangedFor(nameof(LiveToggleButtonGlyph))]
        [NotifyPropertyChangedFor(nameof(CanSwitchMode))]
        [NotifyPropertyChangedFor(nameof(LiveToggleButtonToolTip))]
        public partial bool IsLiveTranscriptionRunning { get; set; }

        public const int MinRewindTranscriptionSeconds = 300;
        private const int RecorderArchiveSegmentThreshold = 400;
        private const long RecorderMemoryLimitBytes = 1200L * 1024L * 1024L; // 1.2 GB

        public bool IsAnyTranscriptionActive => IsLiveTranscriptionRunning || IsFileTranscriptionBusy;
        public event Action<bool>? TranscriptionActiveStateChanged;

        partial void OnIsLiveTranscriptionRunningChanged(bool value)
        {
            OnPropertyChanged(nameof(IsAnyTranscriptionActive));
            _settingsManager.SetTranscriptionActiveState(IsAnyTranscriptionActive);
            TranscriptionActiveStateChanged?.Invoke(IsAnyTranscriptionActive);
        }

        partial void OnIsFileTranscriptionBusyChanged(bool value)
        {
            OnPropertyChanged(nameof(IsAnyTranscriptionActive));
            _settingsManager.SetTranscriptionActiveState(IsAnyTranscriptionActive);
            TranscriptionActiveStateChanged?.Invoke(IsAnyTranscriptionActive);
        }

        public bool CanSwitchMode => !IsRecorderRecording && !IsLiveTranscriptionRunning;
        public string LiveToggleButtonText => IsLiveTranscriptionRunning ? "文字起こし停止" : "文字起こし開始";
        public string LiveToggleButtonGlyph => IsLiveTranscriptionRunning ? "\uE71A" : "\uE8D2";
        public string LiveToggleButtonToolTip => IsLiveTranscriptionRunning
            ? "リアルタイム文字起こしを停止"
            : "リアルタイム文字起こしを開始（通常レコーダー専用）";

        // 右横の独立テキスト表示ウィンドウ状態（LIVE・ファイル文字起こし共通）
        [ObservableProperty] public partial bool IsTranscriptWindowOpen { get; set; }
        [ObservableProperty] public partial string TranscriptModeBadgeText { get; set; } = "LIVE";
        [ObservableProperty] public partial string TranscriptStatusText { get; set; } = "文字起こし待機中";
        [ObservableProperty] public partial bool IsFileTranscriptionBusy { get; set; }
        [ObservableProperty] public partial double FileTranscriptionProgress { get; set; }
        [ObservableProperty] public partial bool IncludeTimestamps { get; set; } = true;
        [ObservableProperty] public partial bool HasTranscriptResult { get; set; }

        [ObservableProperty]
        [NotifyPropertyChangedFor(nameof(HasLiveDraft))]
        public partial string LiveDraftText { get; set; } = string.Empty;

        public bool HasLiveDraft => !string.IsNullOrWhiteSpace(LiveDraftText);

        [ObservableProperty] public partial bool IsTranscriptSearchVisible { get; set; }
        [ObservableProperty] public partial string TranscriptSearchQuery { get; set; } = string.Empty;

        public ObservableCollection<AudioTranscriptSegment> TranscriptSegments { get; } = new();
        public ObservableCollection<AudioTranscriptSegment> FilteredTranscriptSegments { get; } = new();

        partial void OnTranscriptSearchQueryChanged(string value)
        {
            RefreshFilteredTranscriptSegments();
        }

        [RelayCommand]
        private void ToggleTranscriptSearch()
        {
            IsTranscriptSearchVisible = !IsTranscriptSearchVisible;
            if (!IsTranscriptSearchVisible)
            {
                TranscriptSearchQuery = string.Empty;
            }
        }

        /// <summary>
        /// 指定話者名に一致する全セグメントを一括リネームする
        /// </summary>
        public int RenameSpeaker(string oldSpeaker, string newSpeaker)
        {
            string oldName = (oldSpeaker ?? string.Empty).Trim();
            string newName = (newSpeaker ?? string.Empty).Trim();
            if (string.IsNullOrEmpty(oldName) || string.IsNullOrEmpty(newName) || string.Equals(oldName, newName, StringComparison.Ordinal))
            {
                return 0;
            }

            int updated = 0;
            for (int i = 0; i < TranscriptSegments.Count; i++)
            {
                if (string.Equals(TranscriptSegments[i].Speaker, oldName, StringComparison.Ordinal))
                {
                    TranscriptSegments[i] = TranscriptSegments[i] with { Speaker = newName };
                    updated++;
                }
            }

            for (int i = 0; i < _rawTranscriptSegments.Count; i++)
            {
                if (string.Equals(_rawTranscriptSegments[i].Speaker, oldName, StringComparison.Ordinal))
                {
                    _rawTranscriptSegments[i] = _rawTranscriptSegments[i] with { Speaker = newName };
                }
            }

            if (updated > 0)
            {
                RefreshFilteredTranscriptSegments();
                TryAutoExportTranscriptInBackground();
            }

            return updated;
        }

        public static bool MatchesTranscriptSearch(AudioTranscriptSegment seg, string? query)
        {
            if (seg == null) return false;
            if (string.IsNullOrWhiteSpace(query)) return true;
            string q = query.Trim();
            return (seg.Text?.Contains(q, StringComparison.OrdinalIgnoreCase) ?? false)
                || (seg.Speaker?.Contains(q, StringComparison.OrdinalIgnoreCase) ?? false);
        }

        private void RefreshFilteredTranscriptSegments()
        {
            FilteredTranscriptSegments.Clear();
            string q = TranscriptSearchQuery;
            for (int i = 0; i < TranscriptSegments.Count; i++)
            {
                var seg = TranscriptSegments[i];
                if (MatchesTranscriptSearch(seg, q))
                {
                    FilteredTranscriptSegments.Add(seg);
                }
            }
        }

        public bool IsTranscriptionAvailable => _transcriptionService.IsAvailable;
        public bool IsTranscriptionModelDownloaded => _modelManager.IsModelDownloaded;

        public AudioRewindViewModel(
            AudioRewindService audioRewindService,
            AudioExportService audioExportService,
            IAudioTranscriptionService transcriptionService,
            SherpaModelManager modelManager,
            SettingsManager settingsManager,
            NotificationService notificationService)
        {
            _audioRewindService = audioRewindService;
            _audioRewindService.RecordingPartLimitReached += OnRecordingPartLimitReached;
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
            _settingsManager.BackgroundTranscriptionSettingChanged += OnBackgroundTranscriptionSettingChanged;
            _settingsManager.CustomTranscriptionDictionaryChanged += OnCustomTranscriptionDictionaryChanged;
            _settingsManager.AudioRewindSourceChanged += OnAudioRewindSourceChanged;
            RefreshStatusText();
        }

        private string? _autoExportFilePath;
        private readonly object _autoExportLock = new();
        private readonly object _backgroundSegmentsLock = new();
        private readonly List<AudioTranscriptSegment> _pendingBackgroundSegments = new();
        private volatile bool _isUiActive;
        private volatile bool _isCapsuleTranscriptActive;

        /// <summary>
        /// CaiqelleBar 展開パネルの文字起こし表示状態を設定する（プレビューウィンドウ非表示でもリアルタイム反映）
        /// </summary>
        public void SetCapsuleTranscriptActive(bool active, DispatcherQueue? dispatcherQueue = null)
        {
            if (dispatcherQueue != null)
            {
                _dispatcherQueue ??= dispatcherQueue;
            }
            _isCapsuleTranscriptActive = active;
            if (active)
            {
                if (_dispatcherQueue != null && !_dispatcherQueue.HasThreadAccess)
                {
                    _dispatcherQueue.TryEnqueue(FlushPendingBackgroundSegmentsToUi);
                }
                else
                {
                    FlushPendingBackgroundSegmentsToUi();
                }
            }
        }

        /// <summary>
        /// プレビューウィンドウ非表示時でも最新の通常レコーダー経過時間文字列を取得する
        /// </summary>
        public string GetCurrentRecorderTimerText()
        {
            if (!IsRecorderRecording)
            {
                if (_settingsManager.IsAudioRewindEnabled && _audioRewindService.IsRunning)
                {
                    var buffered = _audioRewindService.GetWaveformSnapshot().BufferedDuration;
                    if (buffered < TimeSpan.Zero) buffered = TimeSpan.Zero;
                    return $"{(int)buffered.TotalMinutes:00}:{buffered.Seconds:00}";
                }
                return RecorderTimerText;
            }
            var elapsed = IsRecorderPaused
                ? _recorderAccumulatedElapsed
                : _recorderAccumulatedElapsed + (DateTimeOffset.UtcNow - _recorderStartedUtc);
            if (elapsed < TimeSpan.Zero) elapsed = TimeSpan.Zero;
            return $"{(int)elapsed.TotalMinutes:00}:{elapsed.Seconds:00}";
        }
        private DateTimeOffset _liveCycleStartUtc = DateTimeOffset.UtcNow;
        private bool _resetWarningNotified;

        [ObservableProperty]
        [NotifyPropertyChangedFor(nameof(IsRewindMode))]
        [NotifyPropertyChangedFor(nameof(IsSaveButtonVisible))]
        [NotifyPropertyChangedFor(nameof(RecorderActionButtonText))]
        [NotifyPropertyChangedFor(nameof(RecorderActionButtonGlyph))]
        [NotifyPropertyChangedFor(nameof(LiveToggleButtonToolTip))]
        public partial bool IsRecorderMode { get; set; } = true;

        [ObservableProperty]
        [NotifyPropertyChangedFor(nameof(RecorderActionButtonText))]
        [NotifyPropertyChangedFor(nameof(RecorderActionButtonGlyph))]
        [NotifyPropertyChangedFor(nameof(RecorderPauseButtonText))]
        [NotifyPropertyChangedFor(nameof(RecorderPauseButtonGlyph))]
        [NotifyPropertyChangedFor(nameof(CanSwitchMode))]
        [NotifyPropertyChangedFor(nameof(CanUseAudioRewindOption))]
        [NotifyPropertyChangedFor(nameof(IsIdleWithAudioRewindOn))]
        [NotifyPropertyChangedFor(nameof(IsIdleWithAudioRewindOff))]
        public partial bool IsRecorderRecording { get; set; }

        public bool CanUseAudioRewindOption => _settingsManager.IsAudioRewindEnabled && !IsRecorderRecording;
        public bool IsSaveButtonVisible => IsRewindMode || IsEditorMode;

        public bool IsAutoRecordingPaused => _audioRewindService.IsPaused;

        /// <summary>
        /// 自動録音を停止し、設定をOFFにする
        /// </summary>
        public void StopAutoRecording()
        {
            _settingsManager.IsAudioRewindEnabled = false;
            _settingsManager.SaveSettings();
            _settingsManager.NotifyAudioSettingsChanged();
            if (!IsRecorderRecording)
            {
                _audioRewindService.Stop();
            }
            OnPropertyChanged(nameof(IsIdleWithAudioRewindOn));
            OnPropertyChanged(nameof(IsIdleWithAudioRewindOff));
            OnPropertyChanged(nameof(IsAutoRecordingPaused));
        }

        public Func<Task<(bool Confirmed, string FolderPath, string BaseName)>>? RequestSelectAudioFolder { get; set; }

        public bool IsIdleWithAudioRewindOn => !IsRecorderRecording && _settingsManager.IsAudioRewindEnabled;
        public bool IsIdleWithAudioRewindOff => !IsRecorderRecording && !_settingsManager.IsAudioRewindEnabled;

        /// <summary>
        /// 現在保存可能な録音データ（音声バッファ・自動分割済みパート・テキストのみモード時の文字起こし）が存在するか
        /// </summary>
        public bool HasSavableRecordingData
        {
            get
            {
                if (_audioRewindService.BufferedDuration.TotalSeconds > 0.05) return true;
                lock (_splitPartsLock)
                {
                    if (_tempPartFiles.Count > 0) return true;
                }
                return _settingsManager.RecorderAutoExportMode == RecorderAutoExportMode.TextOnly
                    && !string.IsNullOrWhiteSpace(GetFormattedTranscriptText());
            }
        }

        private AudioClipSnapshot? _preservedRewindPrefixClip;
        private bool _hasAutoWarmedUpOnShow;
        private bool _pausedRecorderByPreview;
        private bool _pausedAutoRecordByPreview;

        // 長時間録音・自動分割保存のセッション管理
        public static string TempRecordingPartsRoot => Path.Combine(Path.GetTempPath(), "Caiqelle", "RecordingParts");
        private readonly object _splitPartsLock = new();
        private readonly List<(int Seq, string Path)> _tempPartFiles = new();
        private readonly List<Task> _pendingPartExportTasks = new();
        private volatile bool _hasAutoSplitOccurred;
        private int _tempPartSequenceNumber;
        private string? _currentRecordingSessionDir;

        /// <summary>
        /// アプリ強制終了等で一時フォルダーに残留した未回収パートファイルをすべて削除する（起動時掃除用）。
        /// </summary>
        public static void CleanupOrphanedTempRecordingParts()
        {
            try
            {
                string root = TempRecordingPartsRoot;
                if (!Directory.Exists(root)) return;
                Directory.Delete(root, recursive: true);
            }
            catch (Exception ex)
            {
                System.Diagnostics.Debug.WriteLine($"[AudioRewindViewModel] CleanupOrphanedTempRecordingParts failed: {ex.Message}");
            }
        }

        public string PreviewRangeText
        {
            get
            {
                if (!IsEditorMode || _editorSnapshotClip == null) return string.Empty;
                double dur = Math.Max(0.0, _editorEndSec - _editorStartSec);
                return $"{FormatMinSecDec(_editorStartSec)} - {FormatMinSecDec(_editorEndSec)}（{dur:0.0}秒）";
            }
        }

        private static string FormatMinSecDec(double sec)
        {
            double s = Math.Max(0.0, sec);
            int min = (int)(s / 60.0);
            double rem = s - min * 60.0;
            return $"{min:00}:{rem:00.0}";
        }

        /// <summary>
        /// プレビューウィンドウ初回表示時に、AIモデルがダウンロード済みなら自動で読み込みを開始する
        /// </summary>
        public async Task EnsureModelWarmedUpOnFirstShowAsync()
        {
            if (_hasAutoWarmedUpOnShow || !_modelManager.IsModelDownloaded) return;
            _hasAutoWarmedUpOnShow = true;
            await WarmupModelWithLoadingAsync();
        }

        /// <summary>
        /// 設定変更後に待機中ボタン表示状態を最新化する
        /// </summary>
        public void RefreshAudioRewindModeFlags()
        {
            OnPropertyChanged(nameof(CanUseAudioRewindOption));
            OnPropertyChanged(nameof(IsIdleWithAudioRewindOn));
            OnPropertyChanged(nameof(IsIdleWithAudioRewindOff));
            OnPropertyChanged(nameof(AudioRewindSaveButtonText));
        }

        public string AudioRewindSaveButtonText
        {
            get
            {
                int sec = Math.Max(10, _settingsManager.AudioRewindDurationSeconds);
                if (sec < 60) return $"直前{sec}秒を保存";
                int min = sec / 60;
                int rem = sec % 60;
                return rem == 0 ? $"直前{min}分を保存" : $"直前{min}分{rem}秒を保存";
            }
        }

        [ObservableProperty]
        [NotifyPropertyChangedFor(nameof(RecorderPauseButtonText))]
        [NotifyPropertyChangedFor(nameof(RecorderPauseButtonGlyph))]
        public partial bool IsRecorderPaused { get; set; }

        [ObservableProperty]
        public partial string RecorderTimerText { get; set; } = "00:00";

        private DateTimeOffset _recorderStartedUtc;
        private TimeSpan _recorderAccumulatedElapsed = TimeSpan.Zero;

        public bool IsRewindMode => !IsRecorderMode;
        public string RecorderActionButtonText => IsRecorderRecording ? "停止して保存" : "録音開始";
        public string RecorderActionButtonGlyph => IsRecorderRecording ? "\uE71A" : "\uE7C8";
        public string RecorderPauseButtonText => IsRecorderPaused ? "再開" : "一時停止";
        public string RecorderPauseButtonGlyph => IsRecorderPaused ? "\uE768" : "\uE769";

        /// <summary>
        /// CaiqelleBar 等のコンパクト波形表示向けに直近ピーク配列を取得する
        /// </summary>
        public float[] GetRecentWaveformPeaks(int count)
        {
            if (count <= 0) return Array.Empty<float>();
            try
            {
                var snap = _audioRewindService.GetWaveformSnapshot();
                var src = snap.Peaks;
                if (src == null || src.Length == 0) return Array.Empty<float>();

                int take = Math.Min(count, src.Length);
                var result = new float[take];
                Array.Copy(src, src.Length - take, result, 0, take);
                return result;
            }
            catch
            {
                return Array.Empty<float>();
            }
        }

        public void SetRecorderMode(bool enableRecorder)
        {
            if (IsRecorderMode == enableRecorder || !CanSwitchMode) return;

            StopPlayback();
            IsRecorderMode = enableRecorder;
            if (IsRecorderMode)
            {
                // タブを切り替えただけでは音声リワインドの履歴を消さず、「録音開始」押下時に排他切替する
                if (IsEditorMode) ToggleEditorMode();
                _recorderAccumulatedElapsed = TimeSpan.Zero;
                RecorderTimerText = "00:00";
                StatusTitle = "通常レコーダー待機中（巻き戻しなし）";
                StatusDetail = "「録音開始」を押すと音声リワインドから切り替えて先頭から録音を開始します";
            }
            else
            {
                // 音声リワインドモードへ復帰
                if (_settingsManager.IsAudioRewindEnabled && !_audioRewindService.IsRunning)
                {
                    _audioRewindService.Start(clearBuffer: false);
                }
                RefreshStatusText();
            }
        }

        [RelayCommand]
        private void ToggleRecorderPause()
        {
            if (IsEditorMode) return;
            if (!IsRecorderMode || !IsRecorderRecording) return;

            if (!IsRecorderPaused)
            {
                _recorderAccumulatedElapsed += DateTimeOffset.UtcNow - _recorderStartedUtc;
                IsRecorderPaused = true;
                _audioRewindService.Pause();
                StatusTitle = "レコーダー一時停止中";
                StatusDetail = "「再開」で続きから録音、「停止して保存」で書き出します";
            }
            else
            {
                _recorderStartedUtc = DateTimeOffset.UtcNow;
                IsRecorderPaused = false;
                _audioRewindService.Resume();
                StatusTitle = "レコーダー録音中";
                StatusDetail = "停止すると録音データをそのまま保存できます";
            }
        }

        private readonly SemaphoreSlim _recorderTransitionLock = new(1, 1);

        /// <summary>
        /// 指定した録音モード（自動リセットOFF統合 / 自動リセットON新規 / 分割録音）で録音を開始する
        /// </summary>
        public async Task StartRecorderWithModeAsync(RecorderStartMode mode, IntPtr ownerHwnd)
        {
            if (!await _recorderTransitionLock.WaitAsync(0)) return;
            try
            {
                await StartRecorderWithModeCoreAsync(mode, ownerHwnd);
            }
            finally
            {
                _recorderTransitionLock.Release();
            }
        }

        private async Task StartRecorderWithModeCoreAsync(RecorderStartMode mode, IntPtr ownerHwnd)
        {
            if (IsRecorderRecording) return;

            // 前回の文字起こしデータが残ったまま新規録音を開始する場合は上書き確認モーダルを表示
            if (HasTranscriptResult || !string.IsNullOrWhiteSpace(GetFormattedTranscriptText()))
            {
                bool overwriteConfirmed = await ConfirmOverwriteTranscriptBeforeRecordingAsync();
                if (!overwriteConfirmed)
                {
                    return;
                }
                ClearTranscript();
            }

            _preservedRewindPrefixClip = null;

            if (mode == RecorderStartMode.KeepRewindAndMerge && _settingsManager.IsAudioRewindEnabled)
            {
                // 過去のリワインドデータを退避保持し、停止時に新規録音と統合して保存する
                var snap = _audioRewindService.GetWaveformSnapshot();
                if (snap.BufferedDuration.TotalSeconds > 0.05)
                {
                    _preservedRewindPrefixClip = _audioRewindService.ExtractRange(TimeSpan.Zero, snap.BufferedDuration);
                }
            }
            else if (mode == RecorderStartMode.SplitAndSaveRewind && _settingsManager.IsAudioRewindEnabled)
            {
                // 過去のリワインドデータを即座にROMへ保存してから新規録音を開始
                var snap = _audioRewindService.GetWaveformSnapshot();
                if (snap.BufferedDuration.TotalSeconds > 0.05)
                {
                    var pastClip = _audioRewindService.ExtractRange(TimeSpan.Zero, snap.BufferedDuration);
                    if (pastClip.PcmBytes.Length > 0)
                    {
                        await SaveSplitPastRewindClipAsync(pastClip);
                    }
                }
            }

            if (IsEditorMode)
            {
                IsEditorMode = false;
            }

            _audioRewindService.Stop();
            ResetSplitRecordingSessionState(deleteTempFiles: true);
            // 通常録音はリワインド保持時間（既定5分）で古いデータが破棄されないよう音質別上限のRAMモードで記録
            _audioRewindService.Start(clearBuffer: true, forceStart: true, unlimitedCapacity: true);
            IsRecorderMode = true;
            _recorderAccumulatedElapsed = TimeSpan.Zero;
            _recorderStartedUtc = DateTimeOffset.UtcNow;
            IsRecorderPaused = false;
            IsRecorderRecording = true;
            RecorderTimerText = "00:00";
            StatusTitle = mode switch
            {
                RecorderStartMode.KeepRewindAndMerge => "統合録音中（自動リセットOFF）",
                RecorderStartMode.SplitAndSaveRewind => "分割録音中（過去データ保存済み）",
                _ => "録音中（新規録音）"
            };
            StatusDetail = "停止すると録音データを保存します";
        }

        private async Task SaveSplitPastRewindClipAsync(AudioClipSnapshot pastClip)
        {
            try
            {
                string folder = ResolveTranscriptExportFolder();
                Directory.CreateDirectory(folder);
                var format = (AudioExportFormat)Math.Clamp(SelectedExportFormatIndex, 0, 2);
                string ext = format switch
                {
                    AudioExportFormat.M4a => ".m4a",
                    AudioExportFormat.Mp3 => ".mp3",
                    _ => ".wav"
                };
                string filePath = Path.Combine(folder, $"Caiqelle_RewindSplit_{DateTime.Now:yyyyMMdd_HHmmss}{ext}");
                var res = await _audioExportService.ExportAsync(pastClip, filePath, format);
                if (res.Success)
                {
                    _notificationService.ShowNotification($"過去のリワインドデータを保存しました: {Path.GetFileName(filePath)}", "\uE74E");
                    if (_settingsManager.IsAutoTranscribeAfterSaveEnabled && _modelManager.IsModelDownloaded)
                    {
                        _ = TranscribeAudioFilePathAsync(filePath, savePairedTxt: false, isPostRecordAuto: true);
                    }
                }
            }
            catch (Exception ex)
            {
                System.Diagnostics.Debug.WriteLine($"[AudioRewindViewModel] SaveSplitPastRewindClipAsync failed: {ex.Message}");
            }
        }

        public async Task ToggleRecorderRecordingAsync(IntPtr ownerHwnd)
        {
            if (!IsRecorderMode) return;
            if (!await _recorderTransitionLock.WaitAsync(0)) return;

            try
            {
                if (!IsRecorderRecording)
                {
                    await StartRecorderWithModeCoreAsync(RecorderStartMode.ResetRewind, ownerHwnd);
                    return;
                }
                else
                {
                IsRecorderRecording = false;
                IsRecorderPaused = false;
                if (_audioRewindService.IsRunning)
                {
                    _audioRewindService.Pause();
                }

                // 裏でバックグラウンド一時保存が走っている場合は完了を待機する
                await WaitForPendingSplitPartExportsAsync();

                bool isSplitMode;
                lock (_splitPartsLock)
                {
                    isSplitMode = _hasAutoSplitOccurred || _tempPartFiles.Count > 0;
                }

                bool saved;
                if (isSplitMode)
                {
                    saved = await SaveSplitRecordingPartsAsync();
                }
                else
                {
                    // フォルダー選択UI経由で保存（テキストのみ / 音声のみ / テキストと音声）
                    saved = await SaveAudioViaFolderSelectorAsync();
                }

                if (!saved)
                {
                    // 保存失敗・キャンセル時は録音データを破棄せず一時停止状態で保持し、再保存できるようにする
                    IsRecorderRecording = true;
                    IsRecorderPaused = true;
                    StatusTitle = "録音を一時停止中（未保存）";
                    StatusDetail = "保存が完了しなかったためデータを保持しています。再度停止して保存できます";
                    return;
                }

                if (IsEditorMode)
                {
                    ExitPreviewModeInternal(resumePausedRecording: false);
                }
                _pausedRecorderByPreview = false;
                _pausedAutoRecordByPreview = false;
                _preservedRewindPrefixClip = null;
                ResetSplitRecordingSessionState(deleteTempFiles: true);
                // 長時間録音で確保した RAM チャンクを保存完了後に即座に解放する
                _audioRewindService.Stop(clearBuffer: true);
                _recorderAccumulatedElapsed = TimeSpan.Zero;
                RecorderTimerText = "00:00";

                // 排他利用の自動復帰: 音声リワインド設定が ON なら自動でバックグラウンド録音を再開
                if (_settingsManager.IsAudioRewindEnabled)
                {
                    _audioRewindService.Start(clearBuffer: true);
                }

                StatusTitle = _settingsManager.IsAudioRewindEnabled ? "音声リワインド録音中" : "録音待機中";
                StatusDetail = _settingsManager.IsAudioRewindEnabled
                    ? "自動リセットOFF/ON・分割録音、または直前の音声を保存できます"
                    : "「録音開始」を押すと新しい録音を開始します";
                }
            }
            finally
            {
                _recorderTransitionLock.Release();
            }
        }

        private void OnRecordingPartLimitReached(AudioChunkedSnapshot partSnapshot)
        {
            if (partSnapshot == null || partSnapshot.ValidBytes <= 0)
            {
                partSnapshot?.ReleaseChunks();
                return;
            }

            bool isFirstSplit;
            int partSeq;
            string sessionDir;
            lock (_splitPartsLock)
            {
                isFirstSplit = !_hasAutoSplitOccurred;
                _hasAutoSplitOccurred = true;
                _tempPartSequenceNumber++;
                partSeq = _tempPartSequenceNumber;
                if (string.IsNullOrWhiteSpace(_currentRecordingSessionDir))
                {
                    _currentRecordingSessionDir = Path.Combine(TempRecordingPartsRoot, $"session_{DateTime.Now:yyyyMMdd_HHmmss}_{Guid.NewGuid():N}");
                }
                sessionDir = _currentRecordingSessionDir;
            }

            if (isFirstSplit)
            {
                // 20ms ミキシングスレッドをブロックしないよう、設定保存・通知・ライブ停止を非同期実行する
                _ = Task.Run(() =>
                {
                    if (_settingsManager.RecorderAutoExportMode != RecorderAutoExportMode.AudioOnly)
                    {
                        _settingsManager.RecorderAutoExportMode = RecorderAutoExportMode.AudioOnly;
                        _settingsManager.SaveSettings();
                        _settingsManager.NotifyAudioSettingsChanged();
                    }

                    if (IsLiveTranscriptionRunning)
                    {
                        if (_dispatcherQueue != null)
                        {
                            _dispatcherQueue.TryEnqueue(StopLiveTranscription);
                        }
                    }

                    _notificationService.ShowNotification(
                        "上限時間に達したためパートを一時保存し、音声のみの分割保存モードで録音を継続します",
                        "\uE74E",
                        durationMs: 6000);
                });
            }

            var format = (AudioExportFormat)Math.Clamp(SelectedExportFormatIndex, 0, 2);
            string ext = format switch
            {
                AudioExportFormat.M4a => ".m4a",
                AudioExportFormat.Mp3 => ".mp3",
                _ => ".wav"
            };
            string tempFilePath = Path.Combine(sessionDir, $"part_{partSeq:D2}{ext}");

            Task exportTask = Task.Run(async () =>
            {
                try
                {
                    Directory.CreateDirectory(sessionDir);
                    var res = await _audioExportService.ExportChunkedAsync(partSnapshot, tempFilePath, format);
                    if (res.Success && !string.IsNullOrWhiteSpace(res.OutputPath))
                    {
                        lock (_splitPartsLock)
                        {
                            _tempPartFiles.Add((partSeq, res.OutputPath));
                        }
                    }
                    else
                    {
                        System.Diagnostics.Debug.WriteLine($"[AudioRewindViewModel] Temp part export failed (part {partSeq}): {res.ErrorMessage}");
                    }
                }
                catch (Exception ex)
                {
                    System.Diagnostics.Debug.WriteLine($"[AudioRewindViewModel] Temp part export exception (part {partSeq}): {ex.Message}");
                }
                finally
                {
                    // エンコード完了後、旧チャンクの参照を破棄して即座に RAM を解放する
                    partSnapshot.ReleaseChunks();
                    AudioRingBuffer.RequestMemoryReclaimAsync();
                }
            });

            lock (_splitPartsLock)
            {
                _pendingPartExportTasks.Add(exportTask);
            }
        }

        private async Task WaitForPendingSplitPartExportsAsync()
        {
            Task[] pending;
            lock (_splitPartsLock)
            {
                pending = _pendingPartExportTasks.Where(t => !t.IsCompleted).ToArray();
            }

            if (pending.Length == 0) return;

            _notificationService.ShowSaveProgress("一時保存の完了を待機中...", 50, null);
            try
            {
                await Task.WhenAll(pending);
            }
            catch (Exception ex)
            {
                System.Diagnostics.Debug.WriteLine($"[AudioRewindViewModel] WaitForPendingSplitPartExportsAsync error: {ex.Message}");
            }
        }

        private async Task<bool> SaveSplitRecordingPartsAsync()
        {
            if (IsExporting) return false;

            List<(int Seq, string Path)> savedTempParts;
            lock (_splitPartsLock)
            {
                savedTempParts = _tempPartFiles
                    .Where(p => File.Exists(p.Path))
                    .OrderBy(p => p.Seq)
                    .ToList();
            }

            var currentWaveSnap = _audioRewindService.GetWaveformSnapshot();
            bool hasPendingFinal = currentWaveSnap.BufferedDuration.TotalSeconds > 0.05;

            if (savedTempParts.Count == 0 && !hasPendingFinal)
            {
                _notificationService.ShowNotification("保存できる録音データがまだありません", "\uE7BA");
                return true;
            }

            string folder;
            string baseName;
            if (RequestSelectAudioFolder != null)
            {
                var (confirmed, selectedFolder, selectedBaseName) = await RequestSelectAudioFolder();
                if (!confirmed)
                {
                    // フォルダー選択キャンセル時はデータを一切破棄せず、再保存できるようそのまま返す
                    _notificationService.DismissSaveProgress();
                    return false;
                }
                folder = string.IsNullOrWhiteSpace(selectedFolder)
                    ? _settingsManager.GetAudioRootFolderPath()
                    : selectedFolder;
                baseName = SanitizeAudioFileBaseName(selectedBaseName, "Caiqelle_Audio");
            }
            else
            {
                folder = _settingsManager.GetAudioRootFolderPath();
                baseName = $"Caiqelle_Audio_{DateTime.Now:yyyyMMdd_HHmmss}";
            }

            // フォルダー選択確定後に最終パートをチャンク列のまま切り離す
            var finalChunkedPart = _audioRewindService.DetachCurrentChunks();
            bool hasFinalAudio = finalChunkedPart.ValidBytes > 0 && finalChunkedPart.Chunks.Count > 0;

            Directory.CreateDirectory(folder);

            var format = (AudioExportFormat)Math.Clamp(SelectedExportFormatIndex, 0, 2);
            string ext = format switch
            {
                AudioExportFormat.M4a => ".m4a",
                AudioExportFormat.Mp3 => ".mp3",
                _ => ".wav"
            };

            IsExporting = true;
            var writtenDestPaths = new List<string>();
            bool succeeded = false;
            using var saveCts = new CancellationTokenSource();
            void CancelSave()
            {
                try { saveCts.Cancel(); } catch { }
            }

            try
            {
                int totalParts = savedTempParts.Count + (hasFinalAudio ? 1 : 0);
                int partIndex = 0;

                // 全パート成功まで元の一時ファイルを保持するため、まずコピーして完了後に元を削除する
                foreach (var tempPart in savedTempParts)
                {
                    saveCts.Token.ThrowIfCancellationRequested();
                    partIndex++;
                    string partExt = Path.GetExtension(tempPart.Path);
                    if (string.IsNullOrWhiteSpace(partExt)) partExt = ext;
                    string destPath = Path.Combine(folder, $"{baseName}_part{partIndex:D2}{partExt}");

                    double pct = (double)(partIndex - 1) / Math.Max(1, totalParts) * 100.0;
                    _notificationService.ShowSaveProgress($"音声を保存中... ({partIndex}/{totalParts})", pct, CancelSave);

                    await Task.Run(() => File.Copy(tempPart.Path, destPath, overwrite: true), saveCts.Token);
                    writtenDestPaths.Add(destPath);
                }

                // RAM 上の最終パートをチャンクストリーム経由で直接書き出し
                if (hasFinalAudio)
                {
                    saveCts.Token.ThrowIfCancellationRequested();
                    partIndex++;
                    string finalPath = Path.Combine(folder, $"{baseName}_part{partIndex:D2}{ext}");
                    double basePct = (double)(partIndex - 1) / Math.Max(1, totalParts) * 100.0;
                    double spanPct = 100.0 / Math.Max(1, totalParts);

                    var partProgress = new Progress<double>(p =>
                    {
                        if (!saveCts.IsCancellationRequested)
                        {
                            _notificationService.ShowSaveProgress(
                                $"音声を保存中... ({partIndex}/{totalParts})",
                                basePct + p * spanPct,
                                CancelSave);
                        }
                    });

                    var res = await _audioExportService.ExportChunkedAsync(finalChunkedPart, finalPath, format, saveCts.Token, partProgress);
                    saveCts.Token.ThrowIfCancellationRequested();

                    if (res.Success)
                    {
                        writtenDestPaths.Add(res.OutputPath);
                    }
                    else
                    {
                        _notificationService.CompleteSaveProgress("音声の保存に失敗しました。保存先の権限や空き容量をご確認ください", isSuccess: false, durationMs: 4500);
                        return false;
                    }
                }

                succeeded = true;
                _notificationService.CompleteSaveProgress($"音声のみ保存しました（全{writtenDestPaths.Count}パート）", isSuccess: true);
                return true;
            }
            catch (OperationCanceledException)
            {
                foreach (string p in writtenDestPaths)
                {
                    TryDeleteFileSafely(p);
                }
                _notificationService.CompleteSaveProgress("保存をキャンセルしました", isSuccess: false, durationMs: 3500);
                return false;
            }
            catch (Exception ex)
            {
                System.Diagnostics.Debug.WriteLine($"[AudioRewindViewModel] SaveSplitRecordingPartsAsync failed: {ex.Message}");
                foreach (string p in writtenDestPaths)
                {
                    TryDeleteFileSafely(p);
                }
                _notificationService.CompleteSaveProgress("保存に失敗しました。保存先の権限や空き容量をご確認ください", isSuccess: false, durationMs: 4500);
                return false;
            }
            finally
            {
                if (succeeded)
                {
                    finalChunkedPart.ReleaseChunks();
                    AudioRingBuffer.RequestMemoryReclaimAsync();
                    ResetSplitRecordingSessionState(deleteTempFiles: true);
                }
                else
                {
                    // 失敗・キャンセル時は切り離した最終チャンクを一時パートとして退避しデータ消失を防ぐ
                    if (hasFinalAudio)
                    {
                        try
                        {
                            Directory.CreateDirectory(TempRecordingPartsRoot);
                            string recoveryPath = Path.Combine(TempRecordingPartsRoot, $"recovery_{Guid.NewGuid():N}{ext}");
                            var recoveryRes = await _audioExportService.ExportChunkedAsync(finalChunkedPart, recoveryPath, AudioExportFormat.Wav, CancellationToken.None, null);
                            if (recoveryRes.Success)
                            {
                                lock (_splitPartsLock)
                                {
                                    int nextSeq = _tempPartFiles.Count > 0 ? _tempPartFiles.Max(p => p.Seq) + 1 : 1;
                                    _tempPartFiles.Add((nextSeq, recoveryRes.OutputPath));
                                    _hasAutoSplitOccurred = true;
                                }
                            }
                        }
                        catch { }
                    }
                    finalChunkedPart.ReleaseChunks();
                }
                IsExporting = false;
            }
        }

        private static void MoveOrCopyFile(string sourcePath, string destPath)
        {
            if (File.Exists(destPath))
            {
                File.Delete(destPath);
            }
            try
            {
                File.Move(sourcePath, destPath);
            }
            catch (IOException)
            {
                // 異なるドライブ間など Move できない場合はコピー後に元ファイルを削除
                File.Copy(sourcePath, destPath, overwrite: true);
                TryDeleteFileSafely(sourcePath);
            }
        }

        private void ResetSplitRecordingSessionState(bool deleteTempFiles)
        {
            List<string> pathsToDelete;
            string? sessionDirToDelete;
            lock (_splitPartsLock)
            {
                pathsToDelete = _tempPartFiles.Select(p => p.Path).ToList();
                sessionDirToDelete = _currentRecordingSessionDir;
                _tempPartFiles.Clear();
                _pendingPartExportTasks.Clear();
                _hasAutoSplitOccurred = false;
                _tempPartSequenceNumber = 0;
                _currentRecordingSessionDir = null;
            }

            if (deleteTempFiles)
            {
                foreach (string path in pathsToDelete)
                {
                    TryDeleteFileSafely(path);
                }
                if (!string.IsNullOrWhiteSpace(sessionDirToDelete))
                {
                    try
                    {
                        if (Directory.Exists(sessionDirToDelete))
                        {
                            Directory.Delete(sessionDirToDelete, recursive: true);
                        }
                    }
                    catch { }
                }
            }
        }

        private static string SanitizeAudioFileBaseName(string? rawName, string fallbackPrefix)
        {
            if (string.IsNullOrWhiteSpace(rawName))
            {
                return $"{fallbackPrefix}_{DateTime.Now:yyyyMMdd_HHmmss}";
            }

            string trimmed = rawName.Trim();
            foreach (char c in Path.GetInvalidFileNameChars())
            {
                trimmed = trimmed.Replace(c, '_');
            }
            trimmed = trimmed.Trim('.', ' ');
            if (string.IsNullOrWhiteSpace(trimmed))
            {
                return $"{fallbackPrefix}_{DateTime.Now:yyyyMMdd_HHmmss}";
            }

            // Windows 予約デバイス名（CON, PRN, AUX, NUL, COM1-9, LPT1-9）を回避
            string upper = trimmed.ToUpperInvariant();
            if (upper is "CON" or "PRN" or "AUX" or "NUL"
                || (upper.Length == 4 && (upper.StartsWith("COM") || upper.StartsWith("LPT")) && upper[3] >= '1' && upper[3] <= '9'))
            {
                trimmed = "_" + trimmed;
            }
            return trimmed;
        }

        private Task<bool> ConfirmOverwriteTranscriptBeforeRecordingAsync()
        {
            var tcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);

            void ShowModal()
            {
                try
                {
                    var modal = new Views.ConfirmModalWindow(
                        "文字起こしデータを上書きしますか？",
                        "前回の文字起こしデータが残っています。このまま新しい録音を開始すると、前回の文字起こしデータは消去されます。",
                        "上書きして開始",
                        "キャンセル",
                        confirmed => tcs.TrySetResult(confirmed));
                    modal.ShowCentered();
                }
                catch
                {
                    tcs.TrySetResult(false);
                }
            }

            if (_dispatcherQueue != null && !_dispatcherQueue.HasThreadAccess)
            {
                if (!_dispatcherQueue.TryEnqueue(ShowModal))
                {
                    tcs.TrySetResult(false);
                }
            }
            else
            {
                ShowModal();
            }

            return tcs.Task;
        }

        private async Task<bool> SaveAudioViaFolderSelectorAsync()
        {
            if (IsExporting) return false;

            // 録音保存後の自動文字起こしがOFFのときは「音声のみ」に強制し、過去の文字起こしデータの誤保存・意図しない自動文字起こしを防ぐ
            var mode = _settingsManager.IsAutoTranscribeAfterSaveEnabled
                ? _settingsManager.RecorderAutoExportMode
                : RecorderAutoExportMode.AudioOnly;
            var clip = ExtractClipForExport();
            string existingText = _settingsManager.IsAutoTranscribeAfterSaveEnabled
                ? GetFormattedTranscriptText()
                : string.Empty;

            bool hasAudio = clip.PcmBytes.Length > 0;
            bool hasText = !string.IsNullOrWhiteSpace(existingText);
            if (!hasAudio && !(mode == RecorderAutoExportMode.TextOnly && hasText))
            {
                _notificationService.ShowNotification("保存できる録音データがまだありません", "\uE7BA");
                return true;
            }

            string folder;
            string baseName;
            if (RequestSelectAudioFolder != null)
            {
                var (confirmed, selectedFolder, selectedBaseName) = await RequestSelectAudioFolder();
                if (!confirmed) return false;
                folder = string.IsNullOrWhiteSpace(selectedFolder)
                    ? _settingsManager.GetAudioRootFolderPath()
                    : selectedFolder;
                baseName = SanitizeAudioFileBaseName(selectedBaseName, "Caiqelle_Audio");
            }
            else
            {
                folder = _settingsManager.GetAudioRootFolderPath();
                baseName = $"Caiqelle_Audio_{DateTime.Now:yyyyMMdd_HHmmss}";
            }

            Directory.CreateDirectory(folder);

            var format = (AudioExportFormat)Math.Clamp(SelectedExportFormatIndex, 0, 2);
            string ext = format switch
            {
                AudioExportFormat.M4a => ".m4a",
                AudioExportFormat.Mp3 => ".mp3",
                _ => ".wav"
            };

            IsExporting = true;
            string? savedAudioPath = null;
            string? savedTxtPath = null;
            bool savedText = false;
            using var saveCts = new CancellationTokenSource();
            void CancelSave()
            {
                try { saveCts.Cancel(); } catch { }
            }

            try
            {
                if ((mode == RecorderAutoExportMode.AudioOnly || mode == RecorderAutoExportMode.TextAndAudio) && hasAudio)
                {
                    _notificationService.ShowSaveProgress("音声を保存中...", 0, CancelSave);
                    string audioPath = Path.Combine(folder, baseName + ext);
                    var audioProgress = new Progress<double>(p =>
                    {
                        if (!saveCts.IsCancellationRequested)
                        {
                            _notificationService.ShowSaveProgress("音声を保存中...", p * 100.0, CancelSave);
                        }
                    });

                    var res = await _audioExportService.ExportAsync(clip, audioPath, format, saveCts.Token, audioProgress);
                    saveCts.Token.ThrowIfCancellationRequested();

                    if (res.Success)
                    {
                        savedAudioPath = res.OutputPath;
                    }
                    else
                    {
                        _notificationService.CompleteSaveProgress("音声の保存に失敗しました。保存先の権限や空き容量をご確認ください", isSuccess: false, durationMs: 4500);
                        return false;
                    }
                }

                if (mode == RecorderAutoExportMode.TextOnly || mode == RecorderAutoExportMode.TextAndAudio)
                {
                    if (hasText)
                    {
                        _notificationService.ShowSaveProgress("テキストを保存中...", 60, CancelSave);
                        string txtPath = Path.Combine(folder, baseName + ".txt");
                        await File.WriteAllTextAsync(txtPath, existingText, new UTF8Encoding(encoderShouldEmitUTF8Identifier: true), saveCts.Token);
                        savedTxtPath = txtPath;
                        savedText = true;
                    }
                    else if (!string.IsNullOrWhiteSpace(savedAudioPath) && _settingsManager.IsAutoTranscribeAfterSaveEnabled && _modelManager.IsModelDownloaded)
                    {
                        _notificationService.ShowSaveProgress("文字起こしテキストを作成中...", 0, CancelSave);
                        await TranscribeAudioFilePathAsync(
                            savedAudioPath,
                            savePairedTxt: false,
                            isPostRecordAuto: true,
                            externalCancellationToken: saveCts.Token,
                            onExternalProgress: pct =>
                            {
                                if (!saveCts.IsCancellationRequested)
                                {
                                    _notificationService.ShowSaveProgress("文字起こしテキストを作成中...", pct, CancelSave);
                                }
                            });
                        saveCts.Token.ThrowIfCancellationRequested();

                        string generatedText = GetFormattedTranscriptText();
                        if (!string.IsNullOrWhiteSpace(generatedText))
                        {
                            string txtPath = Path.Combine(folder, baseName + ".txt");
                            await File.WriteAllTextAsync(txtPath, generatedText, new UTF8Encoding(encoderShouldEmitUTF8Identifier: true), saveCts.Token);
                            savedTxtPath = txtPath;
                            savedText = true;
                        }
                    }
                    else if (mode == RecorderAutoExportMode.TextOnly && hasAudio && _settingsManager.IsAutoTranscribeAfterSaveEnabled && _modelManager.IsModelDownloaded)
                    {
                        // 異常終了時に起動クリーンアップ対象となる TempRecordingPartsRoot 配下へランダム名で一時保存
                        Directory.CreateDirectory(TempRecordingPartsRoot);
                        string tempWav = Path.Combine(TempRecordingPartsRoot, $"tmp_{Guid.NewGuid():N}.wav");
                        try
                        {
                            _notificationService.ShowSaveProgress("一時音声を準備中...", 0, CancelSave);
                            var tempProgress = new Progress<double>(p =>
                            {
                                if (!saveCts.IsCancellationRequested)
                                {
                                    _notificationService.ShowSaveProgress("一時音声を準備中...", p * 100.0, CancelSave);
                                }
                            });
                            var tempRes = await _audioExportService.ExportAsync(clip, tempWav, AudioExportFormat.Wav, saveCts.Token, tempProgress);
                            saveCts.Token.ThrowIfCancellationRequested();

                            if (tempRes.Success)
                            {
                                _notificationService.ShowSaveProgress("文字起こしテキストを作成中...", 0, CancelSave);
                                await TranscribeAudioFilePathAsync(
                                    tempWav,
                                    savePairedTxt: false,
                                    isPostRecordAuto: true,
                                    externalCancellationToken: saveCts.Token,
                                    onExternalProgress: pct =>
                                    {
                                        if (!saveCts.IsCancellationRequested)
                                        {
                                            _notificationService.ShowSaveProgress("文字起こしテキストを作成中...", pct, CancelSave);
                                        }
                                    });
                                saveCts.Token.ThrowIfCancellationRequested();

                                string generatedText = GetFormattedTranscriptText();
                                if (!string.IsNullOrWhiteSpace(generatedText))
                                {
                                    string txtPath = Path.Combine(folder, baseName + ".txt");
                                    await File.WriteAllTextAsync(txtPath, generatedText, new UTF8Encoding(encoderShouldEmitUTF8Identifier: true), saveCts.Token);
                                    savedTxtPath = txtPath;
                                    savedText = true;
                                }
                            }
                        }
                        finally
                        {
                            try { if (File.Exists(tempWav)) File.Delete(tempWav); } catch { }
                        }
                    }
                }
            }
            catch (OperationCanceledException)
            {
                TryDeleteFileSafely(savedAudioPath);
                TryDeleteFileSafely(savedTxtPath);
                _notificationService.CompleteSaveProgress("保存をキャンセルしました", isSuccess: false, durationMs: 3500);
                return false;
            }
            catch (Exception ex)
            {
                System.Diagnostics.Debug.WriteLine($"[AudioRewindViewModel] SaveAudioViaFolderSelectorAsync failed: {ex.Message}");
                _notificationService.CompleteSaveProgress("保存に失敗しました。保存先の権限や空き容量をご確認ください", isSuccess: false, durationMs: 4500);
                return false;
            }
            finally
            {
                IsExporting = false;
            }

            if (mode == RecorderAutoExportMode.TextOnly)
            {
                if (savedText)
                {
                    _notificationService.CompleteSaveProgress("テキストのみ保存しました", isSuccess: true);
                    return true;
                }
                else
                {
                    _notificationService.CompleteSaveProgress("保存できる文字起こしテキストがありません", isSuccess: false, durationMs: 4000);
                    return false;
                }
            }
            else if (mode == RecorderAutoExportMode.AudioOnly)
            {
                if (!string.IsNullOrWhiteSpace(savedAudioPath))
                {
                    _notificationService.CompleteSaveProgress("音声のみ保存しました", isSuccess: true);
                    if (_settingsManager.IsAutoTranscribeAfterSaveEnabled && _modelManager.IsModelDownloaded)
                    {
                        _ = TranscribeAudioFilePathAsync(savedAudioPath, savePairedTxt: false, isPostRecordAuto: true);
                    }
                }
            }
            else
            {
                if (!string.IsNullOrWhiteSpace(savedAudioPath) && savedText)
                {
                    _notificationService.CompleteSaveProgress("テキストと音声を保存しました", isSuccess: true);
                }
                else if (!string.IsNullOrWhiteSpace(savedAudioPath))
                {
                    _notificationService.CompleteSaveProgress("音声のみ保存しました", isSuccess: true);
                }
                else if (savedText)
                {
                    _notificationService.CompleteSaveProgress("テキストのみ保存しました", isSuccess: true);
                }
            }
            return true;
        }

        private static void TryDeleteFileSafely(string? path)
        {
            try
            {
                if (!string.IsNullOrWhiteSpace(path) && File.Exists(path))
                {
                    File.Delete(path);
                }
            }
            catch { }
        }

        private void OnBackgroundTranscriptionSettingChanged()
        {
            if (_disposed) return;
            if (!_settingsManager.IsBackgroundTranscriptionEnabled && !IsTranscriptWindowOpen && IsLiveTranscriptionRunning)
            {
                StopLiveTranscription();
            }
        }

        public void StartUiPolling(DispatcherQueue dispatcherQueue)
        {
            _dispatcherQueue = dispatcherQueue;

            if (_settingsManager.IsAudioRewindEnabled && !_audioRewindService.IsRunning)
            {
                _audioRewindService.Start(clearBuffer: false);
            }

            _isUiActive = true;
            SyncSourceFromSettings();
            OnPropertyChanged(nameof(CanSwitchMode));
            OnPropertyChanged(nameof(LiveToggleButtonToolTip));
            FlushPendingBackgroundSegmentsToUi();

            if (_refreshTimer != null) return;

            _refreshTimer = dispatcherQueue.CreateTimer();
            // 100ms（10Hz）ポーリングへ最適化し、WaveformCanvas 側の補間描画と合わせて CPU 使用率を削減
            _refreshTimer.Interval = TimeSpan.FromMilliseconds(100);
            _refreshTimer.Tick += (_, _) => OnRefreshTick();
            _refreshTimer.Start();

            OnRefreshTick();
        }

        public void StopUiPolling()
        {
            _isUiActive = false;
            if (!_settingsManager.IsBackgroundTranscriptionEnabled)
            {
                StopLiveTranscription();
            }
            if (_refreshTimer != null)
            {
                _refreshTimer.Stop();
                _refreshTimer = null;
            }
            StopPlayback();
        }

        private void OnAudioRewindSourceChanged()
        {
            if (_disposed) return;
            if (_dispatcherQueue != null && !_dispatcherQueue.HasThreadAccess)
            {
                _dispatcherQueue.TryEnqueue(SyncSourceFromSettings);
            }
            else
            {
                SyncSourceFromSettings();
            }
        }

        private void SyncSourceFromSettings()
        {
            int idx = (int)_settingsManager.AudioRewindSource;
            if (SelectedSourceIndex == idx) return;
            _isUpdatingFromModel = true;
            try
            {
                SelectedSourceIndex = idx;
                RefreshStatusText();
            }
            finally
            {
                _isUpdatingFromModel = false;
            }
        }

        partial void OnSelectedSourceIndexChanged(int value)
        {
            if (_isUpdatingFromModel) return;
            var source = (AudioCaptureSource)Math.Clamp(value, 0, 2);
            _settingsManager.AudioRewindSource = source;
            _settingsManager.SaveSettings();
            _audioRewindService.SetSource(source);
            _settingsManager.NotifyAudioRewindSourceChanged();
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
                    _notificationService.ShowNotification("プレビューできる録音データがまだありません", "\uE7BA");
                    return;
                }

                // プレビュー突入時はすべての録音（通常録音・自動録音）を一時停止する
                _pausedRecorderByPreview = false;
                _pausedAutoRecordByPreview = false;
                if (IsRecorderRecording && !IsRecorderPaused)
                {
                    _recorderAccumulatedElapsed += DateTimeOffset.UtcNow - _recorderStartedUtc;
                    IsRecorderPaused = true;
                    _audioRewindService.Pause();
                    _pausedRecorderByPreview = true;
                }
                else if (!IsRecorderRecording && _audioRewindService.IsRunning && !_audioRewindService.IsPaused)
                {
                    _audioRewindService.Pause();
                    _pausedAutoRecordByPreview = true;
                }

                _editorSnapshotClip = clip;
                _editorSnapshotPeaks = waveform.Peaks;
                _editorSnapshotDuration = waveform.BufferedDuration;
                _bufferedDuration = _editorSnapshotDuration;

                // プレビュー突入時は全範囲を初期選択とし、左右ハンドルやカットボタンで自由に範囲調整できる
                _editorStartSec = 0.0;
                _editorEndSec = totalSec;
                _headFromEndSec = totalSec;
                IsEditorMode = true;
                OnPropertyChanged(nameof(IsAutoRecordingPaused));
                OnPropertyChanged(nameof(PreviewRangeText));
            }
            else
            {
                ExitPreviewModeInternal(resumePausedRecording: true);
            }

            UpdateTimeDisplay();
            PushWaveformState();
        }

        private void ExitPreviewModeInternal(bool resumePausedRecording)
        {
            if (_isPlaying) StopPlayback();
            IsEditorMode = false;
            ClearEditorSnapshot();
            _headFromEndSec = 0.0;

            bool resumeRec = _pausedRecorderByPreview;
            bool resumeAuto = _pausedAutoRecordByPreview;
            _pausedRecorderByPreview = false;
            _pausedAutoRecordByPreview = false;

            if (resumePausedRecording)
            {
                if (resumeRec && IsRecorderRecording && IsRecorderPaused)
                {
                    _recorderStartedUtc = DateTimeOffset.UtcNow;
                    IsRecorderPaused = false;
                    _audioRewindService.Resume();
                }
                else if (resumeAuto && !IsRecorderRecording && _settingsManager.IsAudioRewindEnabled && _audioRewindService.IsRunning && _audioRewindService.IsPaused)
                {
                    _audioRewindService.Resume();
                }
            }

            OnPropertyChanged(nameof(IsAutoRecordingPaused));
            OnPropertyChanged(nameof(PreviewRangeText));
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
            OnPropertyChanged(nameof(PreviewRangeText));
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
            OnPropertyChanged(nameof(PreviewRangeText));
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
            OnPropertyChanged(nameof(PreviewRangeText));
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
            OnPropertyChanged(nameof(PreviewRangeText));
        }

        [RelayCommand]
        private void TogglePauseResume()
        {
            if (IsEditorMode) return;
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

        public Task SaveAudioAsync(IntPtr ownerHwnd)
        {
            return SaveAudioViaFolderSelectorAsync();
        }

        /// <summary>
        /// モデル未ダウンロード時に、プレビューウィンドウ上部の進捗バーへ表示しながらダウンロードを実行する。
        /// </summary>
        /// <summary>
        /// AIモデルのメモリ読み込み（ウォームアップ）を行い、完了までローディング状態を表示する
        /// </summary>
        private async Task WarmupModelWithLoadingAsync(CancellationToken ct = default)
        {
            if (_transcriptionService is not SherpaTranscriptionService sherpa) return;
            if (sherpa.IsModelLoaded || IsModelLoading) return;

            IsModelLoading = true;
            TranscriptStatusText = "AIモデルを読み込み中...";
            try
            {
                await sherpa.WarmupAsync(ct);
            }
            catch (OperationCanceledException)
            {
            }
            catch (Exception ex)
            {
                System.Diagnostics.Debug.WriteLine($"[AudioRewindViewModel] WarmupModelWithLoadingAsync failed: {ex.Message}");
            }
            finally
            {
                IsModelLoading = false;
            }
        }

        public async Task<bool> EnsureModelDownloadedAsync()
        {
            if (_modelManager.IsModelDownloaded) return true;
            if (IsModelDownloading) return false;

            CancelModelDownload();
            _modelDownloadCts = new CancellationTokenSource();
            var ct = _modelDownloadCts.Token;

            IsModelDownloading = true;
            ModelDownloadProgress = 0.0;
            ModelDownloadStatusText = "ReazonSpeech 日本語モデル + 話者識別をダウンロード中... (0%)";

            try
            {
                var dlProgress = new Progress<double>(p =>
                {
                    double pct = Math.Clamp(p * 100.0, 0.0, 100.0);
                    ModelDownloadProgress = pct;
                    ModelDownloadStatusText = $"ReazonSpeech 日本語モデル + 話者識別をダウンロード中... ({pct:0}%)";
                });

                await _modelManager.DownloadModelAsync(dlProgress, ct);
                ModelDownloadProgress = 100.0;
                ModelDownloadStatusText = "モデルのダウンロードが完了しました";
                _notificationService.ShowNotification("文字起こしモデルの準備が完了しました", "\uE73E");
                return true;
            }
            catch (OperationCanceledException)
            {
                ModelDownloadStatusText = "ダウンロードをキャンセルしました";
                return false;
            }
            catch (Exception ex)
            {
                System.Diagnostics.Debug.WriteLine($"[AudioRewindViewModel] Model download failed: {ex.Message}");
                _notificationService.ShowNotification("AIモデルのダウンロードに失敗しました。ネットワーク接続を確認して再度お試しください", "\uE7BA");
                return false;
            }
            finally
            {
                IsModelDownloading = false;
            }
        }

        [RelayCommand]
        private void CancelModelDownload()
        {
            try
            {
                _modelDownloadCts?.Cancel();
                _modelDownloadCts?.Dispose();
            }
            catch { }
            _modelDownloadCts = null;
        }

        /// <summary>
        /// 「文字起こしをON / 停止」ボタン押下時のトグル処理。
        /// ON で右横のテキスト表示ウィンドウを開いてリアルタイム文字起こしを開始し、停止ボタンへ切り替える。
        /// </summary>
        public async Task ToggleLiveTranscriptionAsync()
        {
            if (!_transcriptionService.IsAvailable) return;

            if (IsLiveTranscriptionRunning)
            {
                StopLiveTranscription();
                return;
            }

            if (IsModelDownloading) return;

            if (IsFileTranscriptionBusy)
            {
                _notificationService.ShowNotification("ファイル文字起こしが動作中のため、ライブ文字起こしを開始できません", "\uE7BA");
                return;
            }

            // ライブ文字起こしは録音中、または「自動録音でも文字起こし」がONの自動録音中に利用可能
            bool canAutoRecordTranscribe = _settingsManager.IsAudioRewindEnabled && _settingsManager.IsAutoRecordTranscriptionEnabled;
            if (!IsRecorderRecording && !canAutoRecordTranscribe)
            {
                string msg = _settingsManager.IsAudioRewindEnabled
                    ? "自動録音でも文字起こしを実行を有効にしてください"
                    : "録音を開始してから文字起こしを開始してください";
                _notificationService.ShowNotification(msg, "\uE946");
                return;
            }

            if (!_modelManager.IsModelDownloaded)
            {
                _notificationService.ShowNotification(
                    "AIモデルが未ダウンロードです。音声リワインド設定タブからダウンロードしてください",
                    "\uE7BA");
                OpenAudioSettingsRequested?.Invoke();
                return;
            }

            await WarmupModelWithLoadingAsync();

            CancelFileTranscription();
            _isFileTranscriptSource = false;
            _lastTranscriptionResult = null;
            TranscriptModeBadgeText = "LIVE";
            TranscriptWindowVisibilityRequested?.Invoke(true);
            StartLiveTranscriptionLoop();
        }

        /// <summary>
        /// 音声ファイル（WAV / M4A / MP3）を選択して文字起こしを実行し、右横のテキスト表示ウィンドウへ結果を表示する。
        /// </summary>
        public async Task PickAndTranscribeAudioFileAsync(IntPtr ownerHwnd)
        {
            if (!_transcriptionService.IsAvailable || IsModelDownloading) return;

            if (IsLiveTranscriptionRunning || IsFileTranscriptionBusy)
            {
                _notificationService.ShowNotification(
                    "ライブ文字起こしまたは録音後自動文字起こしが動作中のため、ファイル文字起こしは実行できません",
                    "\uE7BA");
                return;
            }

            var picker = new FileOpenPicker
            {
                SuggestedStartLocation = PickerLocationId.MusicLibrary,
                ViewMode = PickerViewMode.List
            };
            picker.FileTypeFilter.Add(".wav");
            picker.FileTypeFilter.Add(".m4a");
            picker.FileTypeFilter.Add(".mp3");
            if (ownerHwnd != IntPtr.Zero) Caiqelle.Views.NativeMethods.SetForegroundWindow(ownerHwnd);
            InitializeWithWindow.Initialize(picker, ownerHwnd);

            var file = await picker.PickSingleFileAsync();
            if (file == null || string.IsNullOrWhiteSpace(file.Path)) return;

            await TranscribeAudioFilePathAsync(file.Path, savePairedTxt: false, isPostRecordAuto: false);
        }

        public async Task TranscribeAudioFilePathAsync(
            string filePath,
            bool savePairedTxt = false,
            bool isPostRecordAuto = false,
            CancellationToken externalCancellationToken = default,
            Action<double>? onExternalProgress = null)
        {
            if (!_transcriptionService.IsAvailable || string.IsNullOrWhiteSpace(filePath)) return;

            if (!isPostRecordAuto && (IsLiveTranscriptionRunning || IsFileTranscriptionBusy))
            {
                _notificationService.ShowNotification(
                    "ライブ文字起こしまたは録音後自動文字起こしが動作中のため、ファイル文字起こしは実行できません",
                    "\uE7BA");
                return;
            }

            if (!_modelManager.IsModelDownloaded)
            {
                _notificationService.ShowNotification(
                    "AIモデルが未ダウンロードです。音声リワインド設定タブからダウンロードしてください",
                    "\uE7BA");
                OpenAudioSettingsRequested?.Invoke();
                return;
            }

            if (isPostRecordAuto)
            {
                StopLiveTranscription();
                CancelFileTranscription();
            }
            _fileTranscriptionCts = externalCancellationToken.CanBeCanceled
                ? CancellationTokenSource.CreateLinkedTokenSource(externalCancellationToken)
                : new CancellationTokenSource();
            var ct = _fileTranscriptionCts.Token;

            await WarmupModelWithLoadingAsync(ct);
            ct.ThrowIfCancellationRequested();

            _isFileTranscriptSource = true;
            _lastTranscriptionResult = null;
            _rawTranscriptSegments.Clear();
            TranscriptSegments.Clear();
            FilteredTranscriptSegments.Clear();
            LiveDraftText = string.Empty;
            HasTranscriptResult = false;
            TranscriptModeBadgeText = isPostRecordAuto ? "録音後" : "ファイル";
            FileTranscriptionProgress = 0.0;
            IsFileTranscriptionBusy = true;
            TranscriptWindowVisibilityRequested?.Invoke(true);

            string fileName = Path.GetFileName(filePath);
            TranscriptStatusText = $"ファイルを読み込み中... ({fileName})";

            var accuracyMode = isPostRecordAuto
                ? _settingsManager.PostRecordTranscriptionAccuracyMode
                : _settingsManager.FileTranscriptionAccuracyMode;

            try
            {
                var transProgress = new Progress<double>(p =>
                {
                    double pct = Math.Clamp(p * 100.0, 0.0, 100.0);
                    FileTranscriptionProgress = pct;
                    TranscriptStatusText = $"文字起こし中... ({pct:0}% / {fileName})";
                    onExternalProgress?.Invoke(pct);
                });

                var result = await _transcriptionService.TranscribeAudioFileAsync(
                    filePath,
                    _settingsManager.AudioTranscriptionLanguage,
                    onSegment: seg =>
                    {
                        void AppendOnUi()
                        {
                            AppendOrMergeSegment(seg);
                            HasTranscriptResult = true;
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
                    cancellationToken: ct,
                    accuracyMode: accuracyMode);

                _lastTranscriptionResult = result;
                HasTranscriptResult = result.Segments.Count > 0 || !string.IsNullOrWhiteSpace(result.FullText);
                FileTranscriptionProgress = 100.0;
                TranscriptStatusText = HasTranscriptResult
                    ? $"完了（{result.Segments.Count} セグメント / {fileName}）"
                    : $"音声からテキストを検出できませんでした ({fileName})";

                if (savePairedTxt && HasTranscriptResult)
                {
                    try
                    {
                        string txtPath = Path.ChangeExtension(filePath, ".txt");
                        string content = GetFormattedTranscriptText();
                        if (!string.IsNullOrWhiteSpace(content))
                        {
                            await File.WriteAllTextAsync(txtPath, content, new UTF8Encoding(encoderShouldEmitUTF8Identifier: true), ct);
                            _notificationService.ShowNotification($"文字起こしテキストを保存しました ({Path.GetFileName(txtPath)})", "\uE74E");
                        }
                    }
                    catch (Exception ex)
                    {
                        System.Diagnostics.Debug.WriteLine($"[AudioRewindViewModel] Paired txt save failed: {ex.Message}");
                    }
                }
            }
            catch (OperationCanceledException)
            {
                TranscriptStatusText = "ファイル文字起こしをキャンセルしました";
                if (externalCancellationToken.IsCancellationRequested)
                {
                    throw;
                }
            }
            catch (Exception ex)
            {
                System.Diagnostics.Debug.WriteLine($"[AudioRewindViewModel] File transcription failed: {ex.Message}");
                TranscriptStatusText = "ファイル文字起こしに失敗しました";
                _notificationService.ShowNotification("ファイル文字起こしに失敗しました。対応形式（WAV / M4A / MP3）かご確認ください", "\uE7BA");
            }
            finally
            {
                if (_dispatcherQueue != null && !_dispatcherQueue.HasThreadAccess)
                {
                    _dispatcherQueue.TryEnqueue(() => IsFileTranscriptionBusy = false);
                }
                else
                {
                    IsFileTranscriptionBusy = false;
                }
            }
        }

        [RelayCommand]
        private void CancelFileTranscription()
        {
            try
            {
                _fileTranscriptionCts?.Cancel();
                _fileTranscriptionCts?.Dispose();
            }
            catch { }
            _fileTranscriptionCts = null;
        }

        public void StopLiveTranscription()
        {
            bool wasRunning = IsLiveTranscriptionRunning || _liveTranscriptionCts != null;
            try
            {
                _liveTranscriptionCts?.Cancel();
                _liveTranscriptionCts?.Dispose();
            }
            catch { }
            _liveTranscriptionCts = null;

            IsLiveTranscriptionRunning = false;
            LiveDraftText = string.Empty;
            if (wasRunning && !_isFileTranscriptSource)
            {
                TranscriptStatusText = "リアルタイム文字起こし停止中";
            }
        }

        public void OnTranscriptWindowClosed()
        {
            IsTranscriptWindowOpen = false;
            if (IsLiveTranscriptionRunning && !_settingsManager.IsBackgroundTranscriptionEnabled)
            {
                StopLiveTranscription();
            }
            CancelFileTranscription();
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

            string folder;
            string baseName;
            if (RequestSelectAudioFolder != null)
            {
                var (confirmed, selectedFolder, selectedBaseName) = await RequestSelectAudioFolder();
                if (!confirmed) return;
                folder = string.IsNullOrWhiteSpace(selectedFolder)
                    ? _settingsManager.GetAudioRootFolderPath()
                    : selectedFolder;
                baseName = SanitizeAudioFileBaseName(selectedBaseName, "Caiqelle_Transcript");
            }
            else
            {
                folder = _settingsManager.GetAudioRootFolderPath();
                baseName = $"Caiqelle_Transcript_{DateTime.Now:yyyyMMdd_HHmmss}";
            }

            try
            {
                _notificationService.ShowSaveProgress("テキストを保存中...", 50, null);
                Directory.CreateDirectory(folder);
                string filePath = Path.Combine(folder, baseName + ".txt");
                await File.WriteAllTextAsync(filePath, text, new UTF8Encoding(encoderShouldEmitUTF8Identifier: true));
                _notificationService.CompleteSaveProgress("テキストのみ保存しました", isSuccess: true);
            }
            catch (Exception ex)
            {
                System.Diagnostics.Debug.WriteLine($"[AudioRewindViewModel] Save transcript failed: {ex.Message}");
                _notificationService.CompleteSaveProgress("ファイルの保存に失敗しました。保存先の権限や空き容量をご確認ください", isSuccess: false, durationMs: 4500);
            }
        }

        public void SeekToSegment(AudioTranscriptSegment segment)
        {
            if (segment == null || _isFileTranscriptSource) return;
            SeekFromStartSeconds(segment.Start.TotalSeconds);
        }

        [RelayCommand]
        private void ClearTranscript()
        {
            _lastTranscriptionResult = null;
            _rawTranscriptSegments.Clear();
            LiveDraftText = string.Empty;
            TranscriptSegments.Clear();
            FilteredTranscriptSegments.Clear();
            HasTranscriptResult = false;
            _liveSessionStartUtc = DateTimeOffset.UtcNow;
            _transcriptionService.ResetLiveSpeakerSession();
        }

        private void StartLiveTranscriptionLoop()
        {
            if (_disposed || _liveTranscriptionCts != null) return;
            if (!IsRecorderMode) return;
            if (!_transcriptionService.IsAvailable || !_modelManager.IsModelDownloaded) return;

            if (!_audioRewindService.IsRunning)
            {
                _settingsManager.IsAudioRewindEnabled = true;
                _settingsManager.SaveSettings();
                _audioRewindService.Start(clearBuffer: false);
            }

            _liveSessionStartUtc = DateTimeOffset.UtcNow;
            _liveCycleStartUtc = _liveSessionStartUtc;
            _resetWarningNotified = false;
            _liveTranscribedAbsPos = -1;
            _autoExportFilePath = null;
            _transcriptionService.ResetLiveSpeakerSession();
            _liveTranscriptionCts = new CancellationTokenSource();
            var ct = _liveTranscriptionCts.Token;

            IsLiveTranscriptionRunning = true;
            TranscriptStatusText = "高精度モデルを読み込み中...";
            _ = Task.Run(() => RunLiveTranscriptionLoopAsync(ct), ct);
        }

        private void AppendOrMergeSegment(AudioTranscriptSegment seg)
        {
            string formattedText = JapaneseTextNormalizer.InsertSentenceLineBreaks(seg.Text);
            if (!string.Equals(formattedText, seg.Text, StringComparison.Ordinal))
            {
                seg = seg with { Text = formattedText };
            }
            _rawTranscriptSegments.Add(seg);
            if (TranscriptSegments.Count > 0)
            {
                var last = TranscriptSegments[^1];
                if (string.Equals(last.Speaker, seg.Speaker, StringComparison.Ordinal))
                {
                    var merged = last.AppendContinuation(seg);
                    TranscriptSegments[^1] = merged;
                    ArchiveOldestRecorderSegmentsIfNeeded();
                    RefreshFilteredTranscriptSegments();
                    return;
                }
            }

            TranscriptSegments.Add(seg);
            ArchiveOldestRecorderSegmentsIfNeeded();
            if (MatchesTranscriptSearch(seg, TranscriptSearchQuery))
            {
                FilteredTranscriptSegments.Add(seg);
            }
        }

        /// <summary>
        /// 音声リワインド時の保存期限（ローテーション / 1分前警告）を判定する純粋ロジック（単体テスト可能）
        /// </summary>
        public static (bool ShouldWarnOneMinuteBefore, bool ShouldRotateNow) EvaluateRewindLifecycle(
            double elapsedSeconds,
            int rewindDurationSeconds,
            bool isAutoExportEnabled,
            bool alreadyWarned)
        {
            int limitSec = Math.Max(MinRewindTranscriptionSeconds, rewindDurationSeconds);
            if (elapsedSeconds >= limitSec)
            {
                return (false, true);
            }

            if (!isAutoExportEnabled && !alreadyWarned && (limitSec - elapsedSeconds) <= 60.0)
            {
                return (true, false);
            }

            return (false, false);
        }

        private string ResolveTranscriptExportFolder()
        {
            string folder = _settingsManager.AutoExportTranscriptFolderPath;
            if (string.IsNullOrWhiteSpace(folder))
            {
                folder = Path.Combine(
                    Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments),
                    "Caiqelle",
                    "Transcripts");
            }
            return folder;
        }

        private void ArchiveOldestRecorderSegmentsIfNeeded()
        {
            if (!IsRecorderMode || _isFileTranscriptSource) return;

            bool nearMemoryLimit = false;
            try
            {
                nearMemoryLimit = Environment.WorkingSet >= RecorderMemoryLimitBytes && TranscriptSegments.Count >= 40;
            }
            catch { }

            if (TranscriptSegments.Count < RecorderArchiveSegmentThreshold && !nearMemoryLimit)
            {
                return;
            }

            int archiveCount = Math.Max(1, TranscriptSegments.Count / 2);
            var toArchive = new List<AudioTranscriptSegment>(archiveCount);
            for (int i = 0; i < archiveCount; i++)
            {
                toArchive.Add(TranscriptSegments[0]);
                TranscriptSegments.RemoveAt(0);
            }

            if (_rawTranscriptSegments.Count > archiveCount)
            {
                _rawTranscriptSegments.RemoveRange(0, archiveCount);
            }

            string folder = ResolveTranscriptExportFolder();
            string archiveText = new AudioTranscriptionResult(string.Empty, toArchive, "ja").FormatTimestampedText();
            _ = Task.Run(() =>
            {
                try
                {
                    Directory.CreateDirectory(folder);
                    string filePath = Path.Combine(folder, $"transcript_archive_{DateTime.Now:yyyyMMdd_HHmmss}.txt");
                    File.WriteAllText(filePath, archiveText, new UTF8Encoding(encoderShouldEmitUTF8Identifier: true));
                }
                catch (Exception ex)
                {
                    System.Diagnostics.Debug.WriteLine($"[AudioRewindViewModel] Recorder archive failed: {ex.Message}");
                }
            });

            _notificationService.ShowNotification("メモリ上限に近づいたため、古い文字起こしを自動保存しました", "\uE7BA", 6000);
        }

        private void CheckRewindTranscriptLifecycle()
        {
            if (IsRecorderMode || _isFileTranscriptSource || !IsLiveTranscriptionRunning) return;

            double elapsed = (DateTimeOffset.UtcNow - _liveCycleStartUtc).TotalSeconds;
            bool autoExport = _settingsManager.IsAutoExportTranscriptEnabled;
            var (shouldWarn, shouldRotate) = EvaluateRewindLifecycle(
                elapsed,
                _settingsManager.AudioRewindDurationSeconds,
                autoExport,
                _resetWarningNotified);

            if (shouldWarn)
            {
                _resetWarningNotified = true;
                _notificationService.ShowNotification("1分後に文字起こしデータがリセットされます", "\uE7BA", 6000);
                return;
            }

            if (shouldRotate)
            {
                void RotateOnUi()
                {
                    if (_disposed) return;
                    if (autoExport)
                    {
                        // 現在のサイクル分を確実にファイルへ書き出してから新ファイルへ切替
                        TryAutoExportTranscriptInBackground();
                        lock (_autoExportLock)
                        {
                            _autoExportFilePath = null;
                        }
                    }

                    _rawTranscriptSegments.Clear();
                    TranscriptSegments.Clear();
                    FilteredTranscriptSegments.Clear();
                    LiveDraftText = string.Empty;
                    HasTranscriptResult = false;
                    _liveSessionStartUtc = DateTimeOffset.UtcNow;
                    _liveCycleStartUtc = _liveSessionStartUtc;
                    _resetWarningNotified = false;
                    _transcriptionService.ResetLiveSpeakerSession();
                }

                if (_dispatcherQueue != null && !_dispatcherQueue.HasThreadAccess)
                {
                    _dispatcherQueue.TryEnqueue(RotateOnUi);
                }
                else
                {
                    RotateOnUi();
                }
            }
        }

        private void FlushPendingBackgroundSegmentsToUi()
        {
            List<AudioTranscriptSegment> pending;
            lock (_backgroundSegmentsLock)
            {
                if (_pendingBackgroundSegments.Count == 0) return;
                pending = new List<AudioTranscriptSegment>(_pendingBackgroundSegments);
                _pendingBackgroundSegments.Clear();
            }

            foreach (var seg in pending)
            {
                AppendOrMergeSegment(seg);
            }
            if (TranscriptSegments.Count > 0)
            {
                HasTranscriptResult = true;
            }
        }

        private void UpdateLiveSegmentOnUi(AudioTranscriptSegment? commitSegment, string draftText)
        {
            // DispatcherQueue 未取得時のみバックグラウンドキューへ退避し、取得済みなら常に UI へ直接反映して反映漏れを防止する
            if (_dispatcherQueue == null)
            {
                if (commitSegment != null && !string.IsNullOrWhiteSpace(commitSegment.Text))
                {
                    lock (_backgroundSegmentsLock)
                    {
                        _pendingBackgroundSegments.Add(commitSegment);
                    }
                    HasTranscriptResult = true;
                    TryAutoExportTranscriptInBackground();
                }
                return;
            }

            void Apply()
            {
                if (_disposed) return;
                FlushPendingBackgroundSegmentsToUi();
                if (commitSegment != null && !string.IsNullOrWhiteSpace(commitSegment.Text))
                {
                    AppendOrMergeSegment(commitSegment);
                    HasTranscriptResult = true;
                    TryAutoExportTranscriptInBackground();
                }

                LiveDraftText = draftText;
                if (!HasTranscriptResult && !string.IsNullOrWhiteSpace(draftText))
                {
                    HasTranscriptResult = true;
                }
            }

            if (_dispatcherQueue != null && !_dispatcherQueue.HasThreadAccess)
            {
                _dispatcherQueue.TryEnqueue(Apply);
            }
            else if (_dispatcherQueue != null)
            {
                Apply();
            }
            else if (commitSegment != null && !string.IsNullOrWhiteSpace(commitSegment.Text))
            {
                lock (_backgroundSegmentsLock)
                {
                    _pendingBackgroundSegments.Add(commitSegment);
                }
                TryAutoExportTranscriptInBackground();
            }
        }

        private void SetTranscriptStatusOnUi(string status)
        {
            if (_dispatcherQueue != null && !_dispatcherQueue.HasThreadAccess)
            {
                _dispatcherQueue.TryEnqueue(() => { if (!_disposed) TranscriptStatusText = status; });
            }
            else if (!_disposed)
            {
                TranscriptStatusText = status;
            }
        }

        private void TryAutoExportTranscriptInBackground()
        {
            // 指定フォルダーへの自動書き出しは通常レコーダー専用（テキストを含むモード時のみ）
            if (!IsRecorderMode
                || !_settingsManager.IsAutoExportTranscriptEnabled
                || _settingsManager.RecorderAutoExportMode == RecorderAutoExportMode.AudioOnly
                || _isFileTranscriptSource)
            {
                return;
            }

            string content = GetFormattedTranscriptText();
            if (string.IsNullOrWhiteSpace(content)) return;

            string folder = _settingsManager.AutoExportTranscriptFolderPath;
            if (string.IsNullOrWhiteSpace(folder))
            {
                folder = Path.Combine(
                    Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments),
                    "Caiqelle",
                    "Transcripts");
            }

            _ = Task.Run(() =>
            {
                lock (_autoExportLock)
                {
                    try
                    {
                        Directory.CreateDirectory(folder);
                        if (string.IsNullOrWhiteSpace(_autoExportFilePath))
                        {
                            string fileName = $"transcript_{DateTime.Now:yyyyMMdd_HHmmss}.txt";
                            _autoExportFilePath = Path.Combine(folder, fileName);
                        }
                        File.WriteAllText(_autoExportFilePath, content, new UTF8Encoding(encoderShouldEmitUTF8Identifier: true));
                    }
                    catch (Exception ex)
                    {
                        System.Diagnostics.Debug.WriteLine($"[AudioRewindViewModel] Auto export transcript failed: {ex.Message}");
                    }
                }
            });
        }

        private async Task RunLiveTranscriptionLoopAsync(CancellationToken ct)
        {
            // 超省 CPU 設定（常時 5% 以下目標）: 1 スレッド推論 + 1.75 秒間隔 + 最大 6.5 秒窓 + 無音スキップ
            const double minWindowSeconds = 0.95;
            const double stepIntervalSeconds = 1.75;
            const double maxWindowSeconds = 6.5;
            const double tailSilenceCommitSeconds = 0.55;

            try
            {
                await _transcriptionService.WarmupAsync(ct).ConfigureAwait(false);
                SetTranscriptStatusOnUi($"リアルタイム稼働中・{_transcriptionService.ActiveBackendName}");
            }
            catch (OperationCanceledException)
            {
                return;
            }
            catch (Exception ex)
            {
                System.Diagnostics.Debug.WriteLine($"[AudioRewindViewModel] Warmup failed: {ex.Message}");
                SetTranscriptStatusOnUi("AIモデルの読み込みに失敗しました");
                _dispatcherQueue?.TryEnqueue(() => { IsLiveTranscriptionRunning = false; });
                return;
            }

            long lastEvaluatedNewest = -1;
            string currentDraft = string.Empty;
            float[]? lastDraftMono16k = null;
            long lastDraftStartAbs = -1;
            long lastDraftEndAbs = -1;
            DateTimeOffset currentUtteranceStartUtc = DateTimeOffset.UtcNow;

            while (!ct.IsCancellationRequested && !_disposed)
            {
                try
                {
                    // バックグラウンド稼働中（UI 非表示中）はポーリング間隔を広げて CPU 使用率を 3% 以下へ抑える
                    bool isBackgroundQuietMode = !_isUiActive && !IsTranscriptWindowOpen && !_isCapsuleTranscriptActive;
                    await Task.Delay(isBackgroundQuietMode ? 900 : 450, ct).ConfigureAwait(false);

                    if (!IsLiveTranscriptionRunning || !_audioRewindService.IsRunning || _audioRewindService.IsPaused)
                    {
                        continue;
                    }

                    CheckRewindTranscriptLifecycle();

                    if (!_modelManager.IsModelDownloaded)
                    {
                        continue;
                    }

                    var spec = _audioRewindService.CurrentQualitySpec;
                    long newest = _audioRewindService.TotalBytesWritten;
                    long oldest = _audioRewindService.OldestAvailableBytePosition;

                    if (_liveTranscribedAbsPos < 0 || _liveTranscribedAbsPos > newest)
                    {
                        long lookback = AlignToFrame((long)(0.8 * spec.BytesPerSecond), spec.BytesPerFrame);
                        _liveTranscribedAbsPos = Math.Max(oldest, newest - lookback);
                        lastEvaluatedNewest = -1;
                        currentDraft = string.Empty;
                        lastDraftMono16k = null;
                        currentUtteranceStartUtc = DateTimeOffset.UtcNow;
                    }
                    else if (_liveTranscribedAbsPos < oldest)
                    {
                        _liveTranscribedAbsPos = oldest;
                    }

                    long stepBytes = AlignToFrame((long)(stepIntervalSeconds * spec.BytesPerSecond), spec.BytesPerFrame);
                    if (lastEvaluatedNewest >= 0 && newest - lastEvaluatedNewest < stepBytes)
                    {
                        continue;
                    }

                    long minWindowBytes = AlignToFrame((long)(minWindowSeconds * spec.BytesPerSecond), spec.BytesPerFrame);
                    long windowBytes = newest - _liveTranscribedAbsPos;
                    if (windowBytes < minWindowBytes)
                    {
                        continue;
                    }

                    long maxWindowBytes = AlignToFrame((long)(maxWindowSeconds * spec.BytesPerSecond), spec.BytesPerFrame);
                    if (windowBytes >= maxWindowBytes)
                    {
                        // バックグラウンド省 CPU モード時はドラフトを省略しているため、最大窓到達時にここで 1 回だけ確定推論する
                        if (isBackgroundQuietMode && string.IsNullOrWhiteSpace(currentDraft))
                        {
                            int bgReadLen = (int)AlignToFrame(Math.Min(windowBytes, maxWindowBytes), spec.BytesPerFrame);
                            if (bgReadLen >= spec.BytesPerFrame)
                            {
                                var bgPcm = new byte[bgReadLen];
                                int bgRead = _audioRewindService.ReadFromAbsolutePosition(_liveTranscribedAbsPos, bgPcm, 0, bgReadLen);
                                if (bgRead >= spec.BytesPerFrame)
                                {
                                    if (bgRead < bgPcm.Length) Array.Resize(ref bgPcm, bgRead);
                                    var bgClip = new AudioClipSnapshot(bgPcm, spec.SampleRate, spec.Channels, spec.BitsPerSample, DateTimeOffset.UtcNow, _audioRewindService.CurrentSource, spec.Preset);
                                    float[] bgMono = AudioTranscriptionPreprocessor.PrepareSingleWindowForWhisper(bgClip);
                                    if (bgMono.Length > 0)
                                    {
                                        var seg = await BuildLiveSegmentAsync(string.Empty, bgMono, _liveTranscribedAbsPos, _liveTranscribedAbsPos + bgRead, currentUtteranceStartUtc, ct).ConfigureAwait(false);
                                        if (!string.IsNullOrWhiteSpace(seg.Text))
                                        {
                                            UpdateLiveSegmentOnUi(seg, string.Empty);
                                        }
                                    }
                                    long bgOverlap = AlignToFrame((long)(0.25 * spec.BytesPerSecond), spec.BytesPerFrame);
                                    _liveTranscribedAbsPos = Math.Max(oldest, _liveTranscribedAbsPos + bgRead - bgOverlap);
                                    lastEvaluatedNewest = _liveTranscribedAbsPos;
                                    currentUtteranceStartUtc = DateTimeOffset.UtcNow;
                                    continue;
                                }
                            }
                        }

                        long committedEndAbs = lastDraftEndAbs;
                        bool committedDraft = false;
                        if (!string.IsNullOrWhiteSpace(currentDraft))
                        {
                            var seg = await BuildLiveSegmentAsync(currentDraft, lastDraftMono16k, lastDraftStartAbs, lastDraftEndAbs, currentUtteranceStartUtc, ct).ConfigureAwait(false);
                            UpdateLiveSegmentOnUi(seg, string.Empty);
                            currentDraft = string.Empty;
                            lastDraftMono16k = null;
                            lastDraftStartAbs = -1;
                            lastDraftEndAbs = -1;
                            committedDraft = true;
                        }
                        // 言葉飛び防止: 確定済みテキストの終端（committedEndAbs）を基準に次の開始位置を決定し、未推論の末尾を捨てない
                        // ただし必ず前進させ、maxWindowBytes 超過による無限ループを防止する
                        long overlapBytes = AlignToFrame((long)(0.25 * spec.BytesPerSecond), spec.BytesPerFrame);
                        if (committedDraft && committedEndAbs > _liveTranscribedAbsPos + overlapBytes && committedEndAbs <= newest)
                        {
                            _liveTranscribedAbsPos = Math.Max(oldest, committedEndAbs - overlapBytes);
                            lastEvaluatedNewest = -1;
                        }
                        else
                        {
                            // ドラフト未確定のまま最大窓を超えた場合は、未処理分を1回だけ高精度確定してから最新位置へ進める
                            int fallbackLen = (int)AlignToFrame(Math.Min(windowBytes, maxWindowBytes), spec.BytesPerFrame);
                            if (fallbackLen >= spec.BytesPerFrame)
                            {
                                var fbPcm = new byte[fallbackLen];
                                int fbRead = _audioRewindService.ReadFromAbsolutePosition(_liveTranscribedAbsPos, fbPcm, 0, fallbackLen);
                                if (fbRead >= spec.BytesPerFrame)
                                {
                                    if (fbRead < fbPcm.Length) Array.Resize(ref fbPcm, fbRead);
                                    var fbClip = new AudioClipSnapshot(fbPcm, spec.SampleRate, spec.Channels, spec.BitsPerSample, DateTimeOffset.UtcNow, _audioRewindService.CurrentSource, spec.Preset);
                                    float[] fbMono = AudioTranscriptionPreprocessor.PrepareSingleWindowForWhisper(fbClip);
                                    if (fbMono.Length > 0)
                                    {
                                        var seg = await BuildLiveSegmentAsync(string.Empty, fbMono, _liveTranscribedAbsPos, _liveTranscribedAbsPos + fbRead, currentUtteranceStartUtc, ct).ConfigureAwait(false);
                                        if (!string.IsNullOrWhiteSpace(seg.Text))
                                        {
                                            UpdateLiveSegmentOnUi(seg, string.Empty);
                                        }
                                    }
                                    _liveTranscribedAbsPos = Math.Max(oldest, _liveTranscribedAbsPos + fbRead - overlapBytes);
                                    lastEvaluatedNewest = -1;
                                }
                                else
                                {
                                    _liveTranscribedAbsPos = Math.Max(oldest, newest - overlapBytes);
                                    lastEvaluatedNewest = newest;
                                }
                            }
                            else
                            {
                                _liveTranscribedAbsPos = Math.Max(oldest, newest - overlapBytes);
                                lastEvaluatedNewest = newest;
                            }
                            lastDraftStartAbs = -1;
                            lastDraftEndAbs = -1;
                        }
                        currentUtteranceStartUtc = DateTimeOffset.UtcNow;
                        continue;
                    }

                    int toRead = (int)AlignToFrame(windowBytes, spec.BytesPerFrame);
                    if (toRead < spec.BytesPerFrame) continue;

                    var pcm = new byte[toRead];
                    int read = _audioRewindService.ReadFromAbsolutePosition(_liveTranscribedAbsPos, pcm, 0, toRead);
                    if (read < spec.BytesPerFrame) continue;

                    long windowStartAbsPos = _liveTranscribedAbsPos;
                    long windowEndAbsPos = _liveTranscribedAbsPos + read;
                    lastEvaluatedNewest = windowEndAbsPos;

                    if (read < pcm.Length)
                    {
                        Array.Resize(ref pcm, read);
                    }

                    var clip = new AudioClipSnapshot(
                        pcm,
                        spec.SampleRate,
                        spec.Channels,
                        spec.BitsPerSample,
                        DateTimeOffset.UtcNow,
                        _audioRewindService.CurrentSource,
                        spec.Preset);

                    float[] mono16k = AudioTranscriptionPreprocessor.PrepareSingleWindowForWhisper(clip);
                    if (mono16k.Length == 0)
                    {
                        if (!string.IsNullOrWhiteSpace(currentDraft))
                        {
                            var seg = await BuildLiveSegmentAsync(currentDraft, lastDraftMono16k, lastDraftStartAbs, lastDraftEndAbs, currentUtteranceStartUtc, ct).ConfigureAwait(false);
                            UpdateLiveSegmentOnUi(seg, string.Empty);
                            currentDraft = string.Empty;
                            lastDraftMono16k = null;
                        }
                        _liveTranscribedAbsPos = windowEndAbsPos;
                        currentUtteranceStartUtc = DateTimeOffset.UtcNow;
                        continue;
                    }

                    double windowSec = (double)mono16k.Length / AudioTranscriptionPreprocessor.WhisperSampleRate;
                    bool tailSilent = windowSec >= 1.1 && AudioTranscriptionPreprocessor.IsTailSilent(mono16k, tailSilenceCommitSeconds);

                    // 省 CPU 最適化: 末尾が無音になり既にドラフトがあり、前回推論後に新たな発話が含まれていない場合のみ再推論をスキップして確定
                    double addedSecSinceDraft = lastDraftEndAbs > 0
                        ? (double)(windowEndAbsPos - lastDraftEndAbs) / Math.Max(1, spec.BytesPerSecond)
                        : double.MaxValue;
                    if (tailSilent && !string.IsNullOrWhiteSpace(currentDraft) && addedSecSinceDraft <= tailSilenceCommitSeconds + 0.20)
                    {
                        var seg = await BuildLiveSegmentAsync(currentDraft, lastDraftMono16k ?? mono16k, lastDraftStartAbs >= 0 ? lastDraftStartAbs : windowStartAbsPos, lastDraftEndAbs > 0 ? lastDraftEndAbs : windowEndAbsPos, currentUtteranceStartUtc, ct).ConfigureAwait(false);
                        UpdateLiveSegmentOnUi(seg, string.Empty);
                        currentDraft = string.Empty;
                        lastDraftMono16k = null;
                        _liveTranscribedAbsPos = windowEndAbsPos;
                        currentUtteranceStartUtc = DateTimeOffset.UtcNow;
                        continue;
                    }

                    // バックグラウンド省 CPU モード（CPU 3% 以下目標）:
                    // UI 非表示中は仮表示（ドラフト）推論を完全にスキップし、末尾無音検出時のみ 1 回だけ高精度推論して確定する
                    if (isBackgroundQuietMode)
                    {
                        if (tailSilent)
                        {
                            var seg = await BuildLiveSegmentAsync(string.Empty, mono16k, windowStartAbsPos, windowEndAbsPos, currentUtteranceStartUtc, ct).ConfigureAwait(false);
                            if (!string.IsNullOrWhiteSpace(seg.Text))
                            {
                                UpdateLiveSegmentOnUi(seg, string.Empty);
                            }
                            currentDraft = string.Empty;
                            lastDraftMono16k = null;
                            _liveTranscribedAbsPos = windowEndAbsPos;
                            currentUtteranceStartUtc = DateTimeOffset.UtcNow;
                        }
                        continue;
                    }

                    string text = await _transcriptionService.TranscribeLiveWindowAsync(
                        mono16k,
                        AudioTranscriptionLanguage.Japanese,
                        highAccuracy: false,
                        cancellationToken: ct).ConfigureAwait(false);

                    if (!string.IsNullOrWhiteSpace(text))
                    {
                        if (string.IsNullOrEmpty(currentDraft))
                        {
                            currentUtteranceStartUtc = DateTimeOffset.UtcNow - TimeSpan.FromSeconds(windowSec);
                        }

                        if (tailSilent)
                        {
                            var seg = await BuildLiveSegmentAsync(text, mono16k, windowStartAbsPos, windowEndAbsPos, currentUtteranceStartUtc, ct).ConfigureAwait(false);
                            UpdateLiveSegmentOnUi(seg, string.Empty);
                            currentDraft = string.Empty;
                            lastDraftMono16k = null;
                            _liveTranscribedAbsPos = windowEndAbsPos;
                            currentUtteranceStartUtc = DateTimeOffset.UtcNow;
                        }
                        else
                        {
                            currentDraft = text;
                            lastDraftMono16k = mono16k;
                            lastDraftStartAbs = windowStartAbsPos;
                            lastDraftEndAbs = windowEndAbsPos;
                            UpdateLiveSegmentOnUi(null, currentDraft);
                        }
                    }
                    else if (tailSilent)
                    {
                        if (!string.IsNullOrWhiteSpace(currentDraft))
                        {
                            var seg = await BuildLiveSegmentAsync(currentDraft, lastDraftMono16k, lastDraftStartAbs, lastDraftEndAbs, currentUtteranceStartUtc, ct).ConfigureAwait(false);
                            UpdateLiveSegmentOnUi(seg, string.Empty);
                            currentDraft = string.Empty;
                            lastDraftMono16k = null;
                        }
                        _liveTranscribedAbsPos = windowEndAbsPos;
                        currentUtteranceStartUtc = DateTimeOffset.UtcNow;
                    }
                }
                catch (OperationCanceledException)
                {
                    break;
                }
                catch (Exception ex)
                {
                    System.Diagnostics.Debug.WriteLine($"[AudioRewindViewModel] Live transcription error: {ex.Message}");
                    try { await Task.Delay(1200, ct).ConfigureAwait(false); } catch { break; }
                }
            }
        }

        private async Task<AudioTranscriptSegment> BuildLiveSegmentAsync(
            string text,
            float[]? mono16k,
            long startAbs,
            long endAbs,
            DateTimeOffset utteranceStartUtc,
            CancellationToken ct)
        {
            var start = utteranceStartUtc - _liveSessionStartUtc;
            if (start < TimeSpan.Zero) start = TimeSpan.Zero;
            var end = DateTimeOffset.UtcNow - _liveSessionStartUtc;
            if (end < start) end = start + TimeSpan.FromSeconds(1);

            string finalText = text;
            string speaker = string.Empty;
            if (mono16k != null && mono16k.Length > 0)
            {
                // 確定時のみ modified_beam_search + ホットワードで 1 回だけ高精度再推論（体感速度は落とさず確定ログ精度を向上）
                try
                {
                    string refined = await _transcriptionService.TranscribeLiveWindowAsync(
                        mono16k,
                        AudioTranscriptionLanguage.Japanese,
                        highAccuracy: true,
                        cancellationToken: ct).ConfigureAwait(false);
                    if (!string.IsNullOrWhiteSpace(refined))
                    {
                        finalText = refined;
                    }
                }
                catch (OperationCanceledException) { throw; }
                catch (Exception ex)
                {
                    System.Diagnostics.Debug.WriteLine($"[AudioRewindViewModel] High-accuracy final decode fallback: {ex.Message}");
                }

                float avgMic = startAbs >= 0 && endAbs > startAbs
                    ? _audioRewindService.GetAverageMicRatioForAbsoluteRange(startAbs, endAbs)
                    : -1.0f;
                speaker = await _transcriptionService.IdentifyLiveSpeakerAsync(
                    mono16k,
                    _audioRewindService.CurrentSource,
                    avgMic,
                    ct).ConfigureAwait(false);
            }

            string normalizedText = JapaneseTextNormalizer.EnsureTerminalPunctuation(finalText);
            return new AudioTranscriptSegment(start, end, normalizedText, speaker);
        }

        private AudioTranscriptionResult BuildCurrentResult()
        {
            // コピー・.txt 保存は同一話者が一続きにまとまった表示セグメント列を優先する
            if (TranscriptSegments.Count > 0)
            {
                return new AudioTranscriptionResult(LiveDraftText, TranscriptSegments, "ja");
            }
            if (_lastTranscriptionResult != null) return _lastTranscriptionResult;
            return new AudioTranscriptionResult(LiveDraftText, TranscriptSegments, "ja");
        }

        private AudioTranscriptionResult BuildSrtResult()
        {
            if (_rawTranscriptSegments.Count > 0)
            {
                return new AudioTranscriptionResult(string.Empty, _rawTranscriptSegments, "ja");
            }
            return BuildCurrentResult();
        }

        private string GetFormattedTranscriptText()
        {
            var res = BuildCurrentResult();
            return IncludeTimestamps ? res.FormatTimestampedText() : res.FormatPlainText();
        }

        public void ResetRecordedAudio()
        {
            if (IsEditorMode)
            {
                ExitPreviewModeInternal(resumePausedRecording: false);
            }
            if (IsLiveTranscriptionRunning)
            {
                StopLiveTranscription();
            }
            _settingsManager.SetTranscriptionActiveState(IsAnyTranscriptionActive);
            StopPlayback();
            ClearEditorSnapshot();
            _pausedRecorderByPreview = false;
            _pausedAutoRecordByPreview = false;
            _preservedRewindPrefixClip = null;
            ResetSplitRecordingSessionState(deleteTempFiles: true);
            _audioRewindService.ClearBuffer();
            IsEditorMode = false;
            _headFromEndSec = 0.0;
            _editorStartSec = 0.0;
            _editorEndSec = 0.0;
            _liveTranscribedAbsPos = 0;
            _recorderAccumulatedElapsed = TimeSpan.Zero;
            _recorderStartedUtc = DateTimeOffset.UtcNow;
            RecorderTimerText = "00:00";
            if (!_isFileTranscriptSource)
            {
                _rawTranscriptSegments.Clear();
                LiveDraftText = string.Empty;
                TranscriptSegments.Clear();
                FilteredTranscriptSegments.Clear();
                HasTranscriptResult = false;
                _liveSessionStartUtc = DateTimeOffset.UtcNow;
                _transcriptionService.ResetLiveSpeakerSession();
            }
            OnRefreshTick();
            _notificationService.ShowNotification("録音データをリセットしました", "\uE72C");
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
            var latestSnap = _audioRewindService.GetWaveformSnapshot();
            _bufferedDuration = latestSnap.BufferedDuration;
            double liveSec = latestSnap.BufferedDuration.TotalSeconds;
            AudioClipSnapshot currentClip = liveSec <= 0.05
                ? new AudioClipSnapshot(Array.Empty<byte>(), spec.SampleRate, spec.Channels, spec.BitsPerSample, DateTimeOffset.UtcNow, _audioRewindService.CurrentSource, spec.Preset)
                : _audioRewindService.ExtractRange(TimeSpan.Zero, TimeSpan.FromSeconds(liveSec));

            // 自動リセットOFF（統合録音）で過去リワインドデータが退避されている場合は先頭に連結して統合保存
            if (_preservedRewindPrefixClip != null
                && _preservedRewindPrefixClip.PcmBytes.Length > 0
                && _preservedRewindPrefixClip.SampleRate == currentClip.SampleRate
                && _preservedRewindPrefixClip.Channels == currentClip.Channels
                && _preservedRewindPrefixClip.BitsPerSample == currentClip.BitsPerSample)
            {
                var merged = new byte[_preservedRewindPrefixClip.PcmBytes.Length + currentClip.PcmBytes.Length];
                Buffer.BlockCopy(_preservedRewindPrefixClip.PcmBytes, 0, merged, 0, _preservedRewindPrefixClip.PcmBytes.Length);
                if (currentClip.PcmBytes.Length > 0)
                {
                    Buffer.BlockCopy(currentClip.PcmBytes, 0, merged, _preservedRewindPrefixClip.PcmBytes.Length, currentClip.PcmBytes.Length);
                }
                return new AudioClipSnapshot(merged, currentClip.SampleRate, currentClip.Channels, currentClip.BitsPerSample, currentClip.CapturedEndUtc, currentClip.Source, currentClip.QualityPreset);
            }

            return currentClip;
        }

        private void OnRefreshTick()
        {
            if (IsRecorderMode && IsRecorderRecording && !IsRecorderPaused)
            {
                var elapsed = _recorderAccumulatedElapsed + (DateTimeOffset.UtcNow - _recorderStartedUtc);
                RecorderTimerText = $"{(int)elapsed.TotalMinutes:00}:{elapsed.Seconds:00}";
            }
            else if (!IsRecorderRecording && _settingsManager.IsAudioRewindEnabled && _audioRewindService.IsRunning)
            {
                var buffered = _audioRewindService.GetWaveformSnapshot().BufferedDuration;
                if (buffered < TimeSpan.Zero) buffered = TimeSpan.Zero;
                // AudioRingBuffer 自身が古いチャンクを循環破棄するため、ここでは全消去せず表示のみ更新する
                RecorderTimerText = $"{(int)buffered.TotalMinutes:00}:{buffered.Seconds:00}";
            }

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

            if (!_settingsManager.IsAudioRewindEnabled && !IsRecorderRecording)
            {
                WaveformStateUpdated?.Invoke(
                    Array.Empty<float>(),
                    TimeSpan.Zero,
                    0.0,
                    0.0,
                    0.0,
                    false,
                    false,
                    false);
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

            if (!_settingsManager.IsAudioRewindEnabled && !IsRecorderRecording)
            {
                // 音声リワインド OFF かつ待機中は波形を描画せず静止状態にする
                _bufferedDuration = TimeSpan.Zero;
                HasBufferedAudio = false;
                UpdateTimeDisplay();
                WaveformStateUpdated?.Invoke(
                    Array.Empty<float>(),
                    TimeSpan.Zero,
                    0.0,
                    0.0,
                    0.0,
                    false,
                    false,
                    false);
                return;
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

            if (!_settingsManager.IsAudioRewindEnabled && !IsRecorderRecording)
            {
                WaveformStateUpdated?.Invoke(
                    Array.Empty<float>(),
                    TimeSpan.Zero,
                    0.0,
                    0.0,
                    0.0,
                    false,
                    false,
                    false);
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

        private void OnCustomTranscriptionDictionaryChanged()
        {
            if (_disposed) return;
            _transcriptionService.ReloadHotwords();
        }

        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;
            _audioRewindService.StateChanged -= OnServiceStateChanged;
            _audioRewindService.RecordingPartLimitReached -= OnRecordingPartLimitReached;
            _settingsManager.BackgroundTranscriptionSettingChanged -= OnBackgroundTranscriptionSettingChanged;
            _settingsManager.CustomTranscriptionDictionaryChanged -= OnCustomTranscriptionDictionaryChanged;
            _settingsManager.AudioRewindSourceChanged -= OnAudioRewindSourceChanged;
            CancelModelDownload();
            CancelFileTranscription();
            StopLiveTranscription();
            _transcriptionService.ReleaseCachedModel();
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