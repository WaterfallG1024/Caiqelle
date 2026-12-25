using System;
using System.Collections.Concurrent;
using System.Threading;
using System.Threading.Tasks;

namespace Caiqelle.Services
{
    public class RewindFrame
    {
        public byte[] JpegBytes { get; set; } = Array.Empty<byte>();
        public byte[]?[]? Tiles { get; set; }
        public int Width { get; set; }
        public int Height { get; set; }
        public System.Drawing.Rectangle VirtualBounds { get; set; }
        public System.Drawing.Rectangle[] MonitorRects { get; set; } = Array.Empty<System.Drawing.Rectangle>();
        public bool IsTiled => Tiles != null;
        public DateTime Timestamp { get; set; }
    }

    public class RewindService : IDisposable
    {
        private readonly ScreenshotService _screenshotService;
        private readonly SettingsManager _settingsManager;
        
        private Timer? _timer;
        private readonly ConcurrentQueue<RewindFrame> _frames = new();
        private readonly object _syncLock = new();
        private volatile bool _isRunning = false;
        private volatile bool _isPaused = false;
        private bool _isCapturing = false;

        // 16分割タイル差分記録用の直前フレーム状態
        private byte[]? _prevRawPixels;
        private int _prevWidth;
        private int _prevHeight;
        private byte[]?[]? _prevTiles;
        private int _diffSessionId = 0;
        private Microsoft.UI.Dispatching.DispatcherQueue? _uiDispatcher;

        public event EventHandler? StateChanged;
        public bool IsRunning => _isRunning;
        public bool IsPaused => _isPaused;
        public int FrameCount => _frames.Count;

        public RewindService(ScreenshotService screenshotService, SettingsManager settingsManager)
        {
            _screenshotService = screenshotService;
            _settingsManager = settingsManager;
        }

        public void Pause()
        {
            CaptureUiDispatcherIfAvailable();
            lock (_syncLock)
            {
                _isPaused = true;
                ClearDiffCache();
            }
            NotifyStateChangedOnUi();
        }

        public void Resume()
        {
            CaptureUiDispatcherIfAvailable();
            lock (_syncLock)
            {
                _isPaused = false;
                // CaptureTick 実行中でなければ次のキャプチャをスケジュール（二重タイマー防止）
                if (_isRunning && !_isCapturing)
                {
                    ScheduleNextCapture(500);
                }
            }
            NotifyStateChangedOnUi();
        }

        public void Start(bool clearBuffer = true)
        {
            CaptureUiDispatcherIfAvailable();
            lock (_syncLock)
            {
                if (_isRunning) return;
                if (!_settingsManager.IsRewindEnabled) return;

                if (clearBuffer)
                {
                    while (_frames.TryDequeue(out _)) { }
                    ClearDiffCache();
                }

                _isPaused = false;
                _isRunning = true;

                // ワンショットタイマーパターン: 1回だけ発火し、完了後に次をスケジュール
                _timer = new Timer(CaptureTick, null, 500, Timeout.Infinite);
            }

            System.Diagnostics.Debug.WriteLine("[RewindService] Started.");
            NotifyStateChangedOnUi();
        }

        public void Stop(bool clearBuffer = true)
        {
            CaptureUiDispatcherIfAvailable();
            lock (_syncLock)
            {
                if (clearBuffer)
                {
                    while (_frames.TryDequeue(out _)) { }
                }
                if (!_isRunning)
                {
                    ClearDiffCache();
                    return;
                }
                _isRunning = false;
                _isPaused = false;

                _timer?.Change(Timeout.Infinite, Timeout.Infinite);
                _timer?.Dispose();
                _timer = null;
                ClearDiffCache();
            }

            System.Diagnostics.Debug.WriteLine($"[RewindService] Stopped. BufferedFrames={_frames.Count}");
            NotifyStateChangedOnUi();
        }

        /// <summary>
        /// メモリ上に保持している画面リワインドの録画フレームをすべて削除し、OS へメモリ返却を要求する
        /// </summary>
        public void ClearBuffer()
        {
            CaptureUiDispatcherIfAvailable();
            lock (_syncLock)
            {
                while (_frames.TryDequeue(out _)) { }
                ClearDiffCache();
            }

            System.Diagnostics.Debug.WriteLine("[RewindService] Buffer cleared.");
            NotifyStateChangedOnUi();
            Audio.AudioRingBuffer.RequestMemoryReclaimAsync();
        }

        private void CaptureUiDispatcherIfAvailable()
        {
            if (_uiDispatcher != null) return;
            var dq = Microsoft.UI.Dispatching.DispatcherQueue.GetForCurrentThread();
            if (dq != null)
            {
                _uiDispatcher = dq;
            }
        }

        private void NotifyStateChangedOnUi()
        {
            var dq = _uiDispatcher;
            if (dq == null)
            {
                dq = Microsoft.UI.Dispatching.DispatcherQueue.GetForCurrentThread();
                if (dq != null)
                {
                    _uiDispatcher = dq;
                }
            }

            if (dq != null)
            {
                if (!dq.HasThreadAccess)
                {
                    dq.TryEnqueue(() => StateChanged?.Invoke(this, EventArgs.Empty));
                }
                else
                {
                    StateChanged?.Invoke(this, EventArgs.Empty);
                }
            }
            else
            {
                StateChanged?.Invoke(this, EventArgs.Empty);
            }
        }

        public void Restart(bool clearBuffer = true)
        {
            bool wasPaused;
            lock (_syncLock)
            {
                wasPaused = _isPaused;
            }
            Stop(clearBuffer: clearBuffer);
            if (!clearBuffer)
            {
                int maxFrames = CalculateMaxFrameCount(
                    _settingsManager.RewindDurationSeconds,
                    _settingsManager.RewindCaptureIntervalSeconds);
                lock (_syncLock)
                {
                    while (_frames.Count > maxFrames && _frames.TryDequeue(out _)) { }
                }
            }
            Start(clearBuffer: false);
            if (!clearBuffer && wasPaused)
            {
                Pause();
            }
        }

        private void ClearDiffCache()
        {
            _diffSessionId++;
            _prevRawPixels = null;
            _prevTiles = null;
            _prevWidth = 0;
            _prevHeight = 0;
        }

        /// <summary>
        /// フレームから1枚の画像データ（JPEGバイト列）を取得・合成する（monitorIndex >= 0 の場合は該当モニター領域のみ切り出す）
        /// </summary>
        public byte[] GetFrameImageBytes(RewindFrame frame, int monitorIndex = -1)
        {
            byte[] fullBytes = (frame.IsTiled && frame.Tiles != null)
                ? _screenshotService.ComposeTilesToJpegBytes(frame.Tiles, frame.Width, frame.Height)
                : frame.JpegBytes;

            if (monitorIndex >= 0 &&
                frame.MonitorRects != null &&
                monitorIndex < frame.MonitorRects.Length &&
                frame.MonitorRects.Length > 1 &&
                fullBytes.Length > 0)
            {
                return _screenshotService.CropJpegBytes(fullBytes, frame.VirtualBounds, frame.MonitorRects[monitorIndex]);
            }

            return fullBytes;
        }

        /// <summary>
        /// 次のキャプチャをスケジュールする（ワンショットタイマー）
        /// </summary>
        private void ScheduleNextCapture(int delayMs = 1000)
        {
            if (!_isRunning) return;
            try
            {
                _timer?.Change(delayMs, Timeout.Infinite);
            }
            catch (ObjectDisposedException) { }
        }

        /// <summary>
        /// 指定した保持秒数と記録間隔（1〜5秒）から保持する最大フレーム数を算出する
        /// </summary>
        public static int CalculateMaxFrameCount(int durationSeconds, int intervalSeconds)
        {
            int safeInterval = Math.Clamp(intervalSeconds, 1, 5);
            int safeDuration = Math.Max(1, durationSeconds);
            return Math.Max(1, (int)Math.Ceiling(safeDuration / (double)safeInterval));
        }

        private void CaptureTick(object? state)
        {
            lock (_syncLock)
            {
                if (!_isRunning || _isCapturing) return;
                if (_isPaused)
                {
                    // 一時停止中でも定期的にチェック（Resume漏れ対策）
                    ScheduleNextCapture(2000);
                    return;
                }
                _isCapturing = true;
            }

            var sw = System.Diagnostics.Stopwatch.StartNew();
            try
            {
                var bounds = _screenshotService.GetVirtualScreenBounds();
                if (bounds.Width <= 0 || bounds.Height <= 0)
                {
                    System.Diagnostics.Debug.WriteLine("[RewindService] Invalid screen bounds, retrying...");
                    return;
                }
                
                int targetHeight = bounds.Height;
                long quality = 75L;
                
                // 画質設定を取得
                switch (_settingsManager.RewindQuality)
                {
                    case "720p": targetHeight = 720; quality = 60L; break;
                    case "FulHD": targetHeight = 1080; quality = 75L; break;
                    case "2K": targetHeight = 1440; quality = 80L; break;
                    case "4K": targetHeight = 2160; quality = 85L; break;
                }
                
                // アップスケールを防止
                if (targetHeight > bounds.Height) targetHeight = bounds.Height;

                RewindFrame? frame = null;
                var monitorRects = _screenshotService.GetMonitorBoundsRelativeToVirtualScreen(bounds);

                if (_settingsManager.IsRewindTileCompressionEnabled)
                {
                    byte[]? prevRawPixels;
                    int prevWidth;
                    int prevHeight;
                    byte[]?[]? prevTiles;
                    int sessionId;
                    lock (_syncLock)
                    {
                        sessionId = _diffSessionId;
                        prevRawPixels = _prevRawPixels;
                        prevWidth = _prevWidth;
                        prevHeight = _prevHeight;
                        prevTiles = _prevTiles;
                    }

                    var tiles = _screenshotService.CaptureTiledDiffJpegBytes(
                        bounds,
                        targetHeight,
                        quality,
                        ref prevRawPixels,
                        ref prevWidth,
                        ref prevHeight,
                        prevTiles,
                        out int outW,
                        out int outH,
                        out int changedCount);

                    bool committed = false;
                    lock (_syncLock)
                    {
                        if (tiles.Length == ScreenshotService.RewindTileCount &&
                            _isRunning &&
                            !_isPaused &&
                            sessionId == _diffSessionId)
                        {
                            _prevRawPixels = prevRawPixels;
                            _prevWidth = prevWidth;
                            _prevHeight = prevHeight;
                            _prevTiles = tiles;
                            committed = true;
                        }
                    }

                    if (committed)
                    {
                        frame = new RewindFrame
                        {
                            Tiles = tiles,
                            Width = outW,
                            Height = outH,
                            VirtualBounds = bounds,
                            MonitorRects = monitorRects,
                            Timestamp = DateTime.Now
                        };
                        System.Diagnostics.Debug.WriteLine($"[RewindService] Tiled frame captured. Changed={changedCount}/16");
                    }
                }
                else
                {
                    int sessionId;
                    lock (_syncLock)
                    {
                        sessionId = _diffSessionId;
                    }
                    byte[] bytes = _screenshotService.CaptureRegionToJpegBytes(bounds, targetHeight, quality);
                    bool stillSameSession;
                    lock (_syncLock)
                    {
                        stillSameSession = sessionId == _diffSessionId;
                    }
                    if (bytes != null && bytes.Length > 0 && _isRunning && !_isPaused && stillSameSession)
                    {
                        frame = new RewindFrame
                        {
                            JpegBytes = bytes,
                            VirtualBounds = bounds,
                            MonitorRects = monitorRects,
                            Timestamp = DateTime.Now
                        };
                    }
                }

                if (frame != null)
                {
                    _frames.Enqueue(frame);

                    // 最大フレーム数を超えたら古いフレームを削除（記録間隔に応じて保持数を削減）
                    int maxFrames = CalculateMaxFrameCount(_settingsManager.RewindDurationSeconds, _settingsManager.RewindCaptureIntervalSeconds);

                    while (_frames.Count > maxFrames)
                    {
                        _frames.TryDequeue(out _);
                    }

                    System.Diagnostics.Debug.WriteLine($"[RewindService] Frame enqueued. Total={_frames.Count}/{maxFrames}");
                }
            }
            catch (Exception ex)
            {
                System.Diagnostics.Debug.WriteLine($"[RewindService] Capture Error: {ex.GetType().Name}: {ex.Message}");
            }
            finally
            {
                lock (_syncLock)
                {
                    _isCapturing = false;
                    // 処理時間分を差し引いて設定された記録間隔（1〜5秒）を維持する
                    int intervalMs = Math.Clamp(_settingsManager.RewindCaptureIntervalSeconds, 1, 5) * 1000;
                    int nextDelay = Math.Max(50, intervalMs - (int)sw.ElapsedMilliseconds);
                    ScheduleNextCapture(nextDelay);
                }
            }
        }

        public RewindFrame[] GetBufferedFrames()
        {
            var result = _frames.ToArray();
            System.Diagnostics.Debug.WriteLine($"[RewindService] GetBufferedFrames() returning {result.Length} frames.");
            return result;
        }

        public void Dispose()
        {
            Stop();
        }
    }
}
