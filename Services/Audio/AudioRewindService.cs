using System;
using System.Diagnostics;
using System.Threading;
using NAudio.CoreAudioApi;
using NAudio.Wave;
using NAudio.Wave.SampleProviders;

namespace Caiqelle.Services.Audio
{
    /// <summary>
    /// WASAPI Loopback（システム音声）および WASAPI Capture（マイク音声）による
    /// 同時録音・ジッター吸収型 20ms ミキシング・音質プリセット対応リングバッファ記録サービス。
    /// </summary>
    public sealed class AudioRewindService : IDisposable
    {
        private const int MixIntervalMs = 20;
        private const double TrueSilenceThresholdMs = 180.0;

        private readonly SettingsManager _settingsManager;
        private readonly AudioRingBuffer _ringBuffer;
        private readonly object _syncLock = new();

        private AudioCapturePipeline? _systemPipeline;
        private AudioCapturePipeline? _micPipeline;
        private AudioDeviceWatcher? _deviceWatcher;
        private Timer? _mixTimer;
        private Timer? _reconnectTimer;

        private AudioQualitySpec _currentSpec;
        private int _mixFloatSamplesPerTick;
        private int _minCushionSamples;
        private int _highWaterSamples;

        private float[] _sysReadBuf = Array.Empty<float>();
        private float[] _micReadBuf = Array.Empty<float>();
        private float[] _mixBuf = Array.Empty<float>();
        private byte[] _scratchPcm = Array.Empty<byte>();

        private Microsoft.UI.Dispatching.DispatcherQueue? _uiDispatcher;
        private volatile bool _isRunning;
        private volatile bool _isPaused;
        private bool _disposed;
        private AudioCaptureSource _currentSource;
        private string? _lastWarningMessage;

        public event EventHandler? StateChanged;

        /// <summary>
        /// 通常録音モードで音質別 1 パート上限に達し、チャンク列が切り離された際に発火するイベント。
        /// </summary>
        public event Action<AudioChunkedSnapshot>? RecordingPartLimitReached;

        public bool IsRunning => _isRunning;
        public bool IsPaused => _isPaused;
        public AudioCaptureSource CurrentSource => _currentSource;
        public AudioQualitySpec CurrentQualitySpec => _ringBuffer.QualitySpec;
        public string? LastWarningMessage => _lastWarningMessage;
        public int CapacitySeconds => _ringBuffer.CapacitySeconds;
        public bool IsUnlimitedCapacity => _ringBuffer.IsUnlimitedCapacity;
        public TimeSpan BufferedDuration => _ringBuffer.BufferedDuration;
        public long TotalBytesWritten => _ringBuffer.TotalBytesWritten;
        public long OldestAvailableBytePosition => _ringBuffer.OldestAvailableBytePosition;

        public AudioRewindService(SettingsManager settingsManager)
        {
            _settingsManager = settingsManager;
            _currentSource = settingsManager.AudioRewindSource;
            _currentSpec = AudioQualitySpec.FromPreset(settingsManager.AudioRewindQuality);
            _ringBuffer = new AudioRingBuffer(settingsManager.AudioRewindDurationSeconds, settingsManager.AudioRewindQuality);
            _ringBuffer.PartLimitReached += snapshot => RecordingPartLimitReached?.Invoke(snapshot);
            AllocateMixBuffersUnsafe(_currentSpec);
        }

        public void Start(bool clearBuffer = false, bool forceStart = false, bool unlimitedCapacity = false)
        {
            CaptureUiDispatcherIfAvailable();
            lock (_syncLock)
            {
                if (_disposed || _isRunning) return;
                if (!forceStart && !_settingsManager.IsAudioRewindEnabled) return;

                _currentSource = _settingsManager.AudioRewindSource;
                _currentSpec = AudioQualitySpec.FromPreset(_settingsManager.AudioRewindQuality);
                _ringBuffer.Reconfigure(_settingsManager.AudioRewindDurationSeconds, _currentSpec.Preset, unlimitedCapacity);
                AllocateMixBuffersUnsafe(_currentSpec);
                if (clearBuffer)
                {
                    _ringBuffer.Clear();
                }

                _isPaused = false;
                _lastWarningMessage = null;

                EnsureDeviceWatcherStartedUnsafe();
                StartCapturePipelinesUnsafe();

                _isRunning = true;
                _mixTimer = new Timer(OnMixTick, null, MixIntervalMs, MixIntervalMs);
            }

            Debug.WriteLine($"[AudioRewindService] Started. Source={_currentSource}, Quality={_currentSpec.Preset}, Duration={_ringBuffer.CapacitySeconds}s");
            NotifyStateChangedOnUi();
        }

        public void Stop(bool clearBuffer = false)
        {
            CaptureUiDispatcherIfAvailable();
            lock (_syncLock)
            {
                if (!_isRunning && _mixTimer == null) return;

                _isRunning = false;
                _isPaused = false;

                _reconnectTimer?.Dispose();
                _reconnectTimer = null;

                _mixTimer?.Change(Timeout.Infinite, Timeout.Infinite);
                _mixTimer?.Dispose();
                _mixTimer = null;

                StopCapturePipelinesUnsafe();

                if (clearBuffer)
                {
                    _ringBuffer.Clear();
                }
            }

            Debug.WriteLine("[AudioRewindService] Stopped.");
            NotifyStateChangedOnUi();
        }

        public void Pause()
        {
            CaptureUiDispatcherIfAvailable();
            lock (_syncLock)
            {
                if (!_isRunning) return;
                _isPaused = true;
            }
            NotifyStateChangedOnUi();
        }

        public void Resume()
        {
            CaptureUiDispatcherIfAvailable();
            lock (_syncLock)
            {
                if (!_isRunning) return;
                _isPaused = false;
                _systemPipeline?.ClearPending();
                _micPipeline?.ClearPending();
            }
            NotifyStateChangedOnUi();
        }

        public void SetSource(AudioCaptureSource source)
        {
            CaptureUiDispatcherIfAvailable();
            lock (_syncLock)
            {
                if (_currentSource == source) return;
                _currentSource = source;
                _lastWarningMessage = null;

                if (_isRunning)
                {
                    StopCapturePipelinesUnsafe();
                    StartCapturePipelinesUnsafe();
                }
            }
            NotifyStateChangedOnUi();
        }

        public void UpdateDurationSeconds(int seconds)
        {
            CaptureUiDispatcherIfAvailable();
            lock (_syncLock)
            {
                _ringBuffer.Resize(seconds);
            }
            NotifyStateChangedOnUi();
        }

        /// <summary>
        /// 音質プリセットを動的に切り替える（リングバッファおよびリサンプラを再構成）
        /// </summary>
        public void SetQualityPreset(AudioQualityPreset preset)
        {
            CaptureUiDispatcherIfAvailable();
            lock (_syncLock)
            {
                if (_currentSpec.Preset == preset) return;
                _currentSpec = AudioQualitySpec.FromPreset(preset);
                _ringBuffer.Reconfigure(_ringBuffer.CapacitySeconds, preset, _ringBuffer.IsUnlimitedCapacity);
                AllocateMixBuffersUnsafe(_currentSpec);

                if (_isRunning)
                {
                    StopCapturePipelinesUnsafe();
                    StartCapturePipelinesUnsafe();
                }
            }
            NotifyStateChangedOnUi();
        }

        /// <summary>
        /// メモリ上に保持している録音データをすべてクリアする
        /// </summary>
        public void ClearBuffer()
        {
            CaptureUiDispatcherIfAvailable();
            lock (_syncLock)
            {
                _systemPipeline?.ClearPending();
                _micPipeline?.ClearPending();
                _ringBuffer.Clear();
            }
            NotifyStateChangedOnUi();
        }

        public AudioWaveformSnapshot GetWaveformSnapshot() => _ringBuffer.GetWaveformSnapshot();

        public (AudioWaveformSnapshot Waveform, AudioClipSnapshot Clip) CreateEditorSnapshot()
            => _ringBuffer.CreateEditorSnapshot(_currentSource);

        public AudioClipSnapshot ExtractRange(TimeSpan startFromOldest, TimeSpan endFromOldest)
            => _ringBuffer.ExtractRange(startFromOldest, endFromOldest, _currentSource);

        public AudioClipSnapshot ExtractTail(TimeSpan duration)
            => _ringBuffer.ExtractTail(duration, _currentSource);

        public AudioChunkedSnapshot DetachCurrentChunks()
            => _ringBuffer.DetachCurrentChunks();

        public int ReadFromAbsolutePosition(long absBytePos, byte[] dest, int offset, int count)
            => _ringBuffer.ReadFromAbsolutePosition(absBytePos, dest, offset, count);

        public float GetAverageMicRatioForAbsoluteRange(long startAbsByte, long endAbsByte)
            => _ringBuffer.GetAverageMicRatioForAbsoluteRange(startAbsByte, endAbsByte);

        private void AllocateMixBuffersUnsafe(AudioQualitySpec spec)
        {
            int framesPerTick = Math.Max(64, spec.SampleRate * MixIntervalMs / 1000);
            _mixFloatSamplesPerTick = framesPerTick * spec.Channels;
            _minCushionSamples = _mixFloatSamplesPerTick * 2;
            _highWaterSamples = _mixFloatSamplesPerTick * 8;

            _sysReadBuf = new float[_mixFloatSamplesPerTick];
            _micReadBuf = new float[_mixFloatSamplesPerTick];
            _mixBuf = new float[_mixFloatSamplesPerTick];
            _scratchPcm = new byte[_mixFloatSamplesPerTick * spec.BytesPerSample];
        }

        private void OnMixTick(object? state)
        {
            if (!_isRunning || _isPaused || _disposed) return;

            lock (_syncLock)
            {
                if (!_isRunning || _isPaused || _disposed) return;

                try
                {
                    bool useSys = _systemPipeline != null;
                    bool useMic = _micPipeline != null;
                    if (!useSys && !useMic) return;

                    int samplesPerTick = _mixFloatSamplesPerTick;

                    for (int pass = 0; pass < 3; pass++)
                    {
                        bool sysReady = !useSys || _systemPipeline!.CanConsumeOrIsSilent(samplesPerTick, pass == 0 ? 0 : _minCushionSamples, TrueSilenceThresholdMs);
                        bool micReady = !useMic || _micPipeline!.CanConsumeOrIsSilent(samplesPerTick, pass == 0 ? 0 : _minCushionSamples, TrueSilenceThresholdMs);

                        if (!sysReady || !micReady) break;

                        if (pass > 0)
                        {
                            bool sysHigh = useSys && _systemPipeline!.AvailableSamples >= _highWaterSamples;
                            bool micHigh = useMic && _micPipeline!.AvailableSamples >= _highWaterSamples;
                            if (!sysHigh && !micHigh) break;
                        }

                        bool sysHasAudio = useSys && _systemPipeline!.TryConsume(samplesPerTick, _sysReadBuf);
                        bool micHasAudio = useMic && _micPipeline!.TryConsume(samplesPerTick, _micReadBuf);

                        if (useSys && !sysHasAudio) Array.Clear(_sysReadBuf, 0, samplesPerTick);
                        if (useMic && !micHasAudio) Array.Clear(_micReadBuf, 0, samplesPerTick);

                        float micRatio = 0.0f;
                        if (useSys && useMic)
                        {
                            double sysSumSq = 0.0;
                            double micSumSq = 0.0;
                            for (int i = 0; i < samplesPerTick; i++)
                            {
                                float s = _sysReadBuf[i];
                                float m = _micReadBuf[i];
                                sysSumSq += s * s;
                                micSumSq += m * m;
                                _mixBuf[i] = s * 0.84f + m * 0.90f;
                            }
                            double sysRms = Math.Sqrt(sysSumSq / samplesPerTick);
                            double micRms = Math.Sqrt(micSumSq / samplesPerTick);
                            double sumRms = sysRms + micRms;
                            micRatio = sumRms > 1e-5 ? (float)(micRms / sumRms) : 0.0f;
                        }
                        else if (useSys)
                        {
                            Array.Copy(_sysReadBuf, _mixBuf, samplesPerTick);
                            micRatio = 0.0f;
                        }
                        else
                        {
                            Array.Copy(_micReadBuf, _mixBuf, samplesPerTick);
                            micRatio = 1.0f;
                        }

                        _ringBuffer.WriteStereoFloatSoftClipped(_mixBuf.AsSpan(0, samplesPerTick), _scratchPcm, micRatio);
                    }
                }
                catch (Exception ex)
                {
                    Debug.WriteLine($"[AudioRewindService] OnMixTick error: {ex.Message}");
                }
            }
        }

        private void StartCapturePipelinesUnsafe()
        {
            bool needSystem = _currentSource == AudioCaptureSource.SystemOnly || _currentSource == AudioCaptureSource.Both;
            bool needMic = _currentSource == AudioCaptureSource.MicOnly || _currentSource == AudioCaptureSource.Both;

            if (needSystem)
            {
                try
                {
#pragma warning disable CS0618
                    var loopback = new WasapiLoopbackCapture();
#pragma warning restore CS0618
                    _systemPipeline = new AudioCapturePipeline(loopback, _currentSpec, applyMicDcFilter: false, OnPipelineFault);
                    _systemPipeline.Start();
                }
                catch (Exception ex)
                {
                    Debug.WriteLine($"[AudioRewindService] System loopback start failed: {ex.Message}");
                    _lastWarningMessage = "システム音声デバイスを開始できませんでした。";
                    _systemPipeline?.Dispose();
                    _systemPipeline = null;
                }
            }

            if (needMic)
            {
                try
                {
#pragma warning disable CS0618
                    var mic = new WasapiCapture();
#pragma warning restore CS0618
                    // マイク入力には 15Hz DC オフセット除去ハイパスフィルタを適用しクリアな音質を確保
                    _micPipeline = new AudioCapturePipeline(mic, _currentSpec, applyMicDcFilter: true, OnPipelineFault);
                    _micPipeline.Start();
                }
                catch (Exception ex)
                {
                    Debug.WriteLine($"[AudioRewindService] Mic capture start failed: {ex.Message}");
                    _lastWarningMessage = "マイクデバイスが検出できないか、アクセスが拒否されました。";
                    _micPipeline?.Dispose();
                    _micPipeline = null;
                }
            }
        }

        private void StopCapturePipelinesUnsafe()
        {
            var sys = _systemPipeline;
            _systemPipeline = null;
            var mic = _micPipeline;
            _micPipeline = null;

            // _syncLock を保持したまま captureThread.Join() を待つ AB-BA デッドロックを避けるため非同期破棄する
            if (sys != null || mic != null)
            {
                _ = System.Threading.Tasks.Task.Run(() =>
                {
                    try { sys?.Dispose(); } catch { }
                    try { mic?.Dispose(); } catch { }
                });
            }
        }

        private void EnsureDeviceWatcherStartedUnsafe()
        {
            if (_deviceWatcher != null) return;
            _deviceWatcher = new AudioDeviceWatcher();
            _deviceWatcher.DefaultDeviceChanged += OnDefaultAudioDeviceChanged;
            _deviceWatcher.Start();
        }

        private void OnDefaultAudioDeviceChanged(bool isRender)
        {
            if (_disposed || !_isRunning) return;

            bool affectsCurrent = _currentSource switch
            {
                AudioCaptureSource.SystemOnly => isRender,
                AudioCaptureSource.MicOnly => !isRender,
                AudioCaptureSource.Both => true,
                _ => false
            };

            if (affectsCurrent)
            {
                Debug.WriteLine($"[AudioRewindService] Default audio device changed (isRender={isRender}). Scheduling automatic reconnect.");
                ScheduleReconnect();
            }
        }

        private void OnPipelineFault() => ScheduleReconnect();

        private void ScheduleReconnect()
        {
            lock (_syncLock)
            {
                if (_disposed || !_isRunning) return;
                _reconnectTimer?.Dispose();
                _reconnectTimer = new Timer(_ =>
                {
                    lock (_syncLock)
                    {
                        if (_disposed || !_isRunning) return;
                        try
                        {
                            _lastWarningMessage = null;
                            StopCapturePipelinesUnsafe();
                            StartCapturePipelinesUnsafe();
                        }
                        catch (Exception ex)
                        {
                            Debug.WriteLine($"[AudioRewindService] Reconnect failed: {ex.Message}");
                        }
                    }
                    NotifyStateChangedOnUi();
                }, null, 400, Timeout.Infinite);
            }
        }

        private void CaptureUiDispatcherIfAvailable()
        {
            _uiDispatcher ??= Microsoft.UI.Dispatching.DispatcherQueue.GetForCurrentThread();
        }

        private void NotifyStateChangedOnUi()
        {
            var handler = StateChanged;
            if (handler == null) return;

            var dq = _uiDispatcher;
            if (dq != null && !dq.HasThreadAccess)
            {
                dq.TryEnqueue(() => handler(this, EventArgs.Empty));
            }
            else
            {
                handler(this, EventArgs.Empty);
            }
        }

        public void Dispose()
        {
            lock (_syncLock)
            {
                if (_disposed) return;
                _disposed = true;
            }
            Stop(clearBuffer: false);
            lock (_syncLock)
            {
                if (_deviceWatcher != null)
                {
                    _deviceWatcher.DefaultDeviceChanged -= OnDefaultAudioDeviceChanged;
                    _deviceWatcher.Dispose();
                    _deviceWatcher = null;
                }
            }
        }

        /// <summary>
        /// 単一 WASAPI 入力を指定音質仕様（SampleRate / Channels）へ高品質変換し FIFO へ蓄積するパイプライン
        /// </summary>
        private sealed class AudioCapturePipeline : IDisposable
        {
            private readonly IWaveIn _capture;
            private readonly BufferedWaveProvider _staging;
            private readonly ISampleProvider _sampleProvider;
            private readonly Action _onFault;
            private readonly object _lock = new();

            private readonly int _fifoCapacity;
            private readonly int _channels;
            private readonly float[] _convertTemp = new float[8192];
            private readonly float[] _fifo;
            private int _fifoReadPos;
            private int _fifoWritePos;
            private int _fifoCount;
            private long _lastDataTimestamp;
            private bool _disposed;

            public int AvailableSamples
            {
                get { lock (_lock) { return _fifoCount; } }
            }

            public AudioCapturePipeline(IWaveIn capture, AudioQualitySpec targetSpec, bool applyMicDcFilter, Action onFault)
            {
                if (capture.WaveFormat.Channels < 1 || capture.WaveFormat.SampleRate < 8000)
                {
                    throw new InvalidOperationException($"Unsupported audio format: {capture.WaveFormat.SampleRate}Hz / {capture.WaveFormat.Channels}ch");
                }
                _capture = capture;
                _onFault = onFault;
                _channels = targetSpec.Channels;
                _fifoCapacity = targetSpec.SampleRate * targetSpec.Channels; // 1秒分 FIFO
                _fifo = new float[_fifoCapacity];

                _staging = new BufferedWaveProvider(capture.WaveFormat)
                {
                    DiscardOnBufferOverflow = true,
                    ReadFully = false
                };

                ISampleProvider provider = _staging.ToSampleProvider();

                // チャンネル数を目標仕様（Mono または Stereo）へ正規化
                if (targetSpec.Channels == 1)
                {
                    if (provider.WaveFormat.Channels > 1)
                    {
                        provider = new DownmixToMonoSampleProvider(provider);
                    }
                }
                else
                {
                    if (provider.WaveFormat.Channels == 1)
                    {
                        provider = new MonoToStereoSampleProvider(provider);
                    }
                    else if (provider.WaveFormat.Channels > 2)
                    {
                        provider = new MultiChannelToStereoSampleProvider(provider);
                    }
                }

                // 目標サンプルレートへ高品質リサンプリング（WdlResamplingSampleProvider = Sinc 補間）
                if (provider.WaveFormat.SampleRate != targetSpec.SampleRate)
                {
                    provider = new WdlResamplingSampleProvider(provider, targetSpec.SampleRate);
                }

                // マイク入力時は DC オフセット＆超低域ハム（15Hz 以下）を除去
                if (applyMicDcFilter)
                {
                    provider = new DcBlockerSampleProvider(provider);
                }

                _sampleProvider = provider;
                _capture.DataAvailable += OnDataAvailable;
                _capture.RecordingStopped += OnRecordingStopped;
            }

            public void Start() => _capture.StartRecording();

            public void ClearPending()
            {
                lock (_lock)
                {
                    _staging.ClearBuffer();
                    _fifoReadPos = 0;
                    _fifoWritePos = 0;
                    _fifoCount = 0;
                }
            }

            public bool CanConsumeOrIsSilent(int neededSamples, int extraCushion, double trueSilenceMs)
            {
                lock (_lock)
                {
                    if (_disposed) return true;
                    if (_fifoCount >= neededSamples + extraCushion) return true;
                    if (_lastDataTimestamp == 0) return true;

                    double elapsedMs = (Stopwatch.GetTimestamp() - _lastDataTimestamp) * 1000.0 / Stopwatch.Frequency;
                    return elapsedMs >= trueSilenceMs;
                }
            }

            public bool TryConsume(int count, float[] dest)
            {
                lock (_lock)
                {
                    if (_disposed || _fifoCount < count) return false;

                    int first = Math.Min(count, _fifoCapacity - _fifoReadPos);
                    Array.Copy(_fifo, _fifoReadPos, dest, 0, first);
                    int rem = count - first;
                    if (rem > 0)
                    {
                        Array.Copy(_fifo, 0, dest, first, rem);
                    }
                    _fifoReadPos = (_fifoReadPos + count) % _fifoCapacity;
                    _fifoCount -= count;
                    return true;
                }
            }

            private void OnDataAvailable(object? sender, WaveInEventArgs e)
            {
                if (e.BytesRecorded <= 0) return;
                lock (_lock)
                {
                    if (_disposed) return;
                    _lastDataTimestamp = Stopwatch.GetTimestamp();
                    _staging.AddSamples(e.Buffer, 0, e.BytesRecorded);

                    while (true)
                    {
                        int read = _sampleProvider.Read(_convertTemp.AsSpan());
                        if (read <= 0) break;
                        EnqueueFifoUnsafe(_convertTemp, read);
                        if (read < _convertTemp.Length) break;
                    }
                }
            }

            private void EnqueueFifoUnsafe(float[] src, int count)
            {
                if (_fifoCount + count > _fifoCapacity)
                {
                    int drop = (_fifoCount + count) - _fifoCapacity;
                    int remMod = drop % _channels;
                    if (remMod != 0) drop += _channels - remMod;
                    drop = Math.Min(drop, _fifoCount);
                    _fifoReadPos = (_fifoReadPos + drop) % _fifoCapacity;
                    _fifoCount -= drop;
                }

                int toWrite = Math.Min(count, _fifoCapacity);
                int first = Math.Min(toWrite, _fifoCapacity - _fifoWritePos);
                Array.Copy(src, 0, _fifo, _fifoWritePos, first);
                int rem = toWrite - first;
                if (rem > 0)
                {
                    Array.Copy(src, first, _fifo, 0, rem);
                }
                _fifoWritePos = (_fifoWritePos + toWrite) % _fifoCapacity;
                _fifoCount += toWrite;
            }

            private void OnRecordingStopped(object? sender, StoppedEventArgs e)
            {
                if (!_disposed && e.Exception != null)
                {
                    Debug.WriteLine($"[AudioCapturePipeline] RecordingStopped with error: {e.Exception.Message}");
                    // WASAPI コールバック上での _syncLock 再入デッドロックを避けるためスレッドプールへ退避
                    ThreadPool.QueueUserWorkItem(_ => _onFault());
                }
            }

            public void Dispose()
            {
                lock (_lock)
                {
                    if (_disposed) return;
                    _disposed = true;
                }

                _capture.DataAvailable -= OnDataAvailable;
                _capture.RecordingStopped -= OnRecordingStopped;
                try { _capture.StopRecording(); } catch { }
                try { _capture.Dispose(); } catch { }
            }
        }

        /// <summary>
        /// マイク入力向けの 1 次 IIR DC オフセット除去ハイパスフィルタ（約 15Hz カットオフ）
        /// </summary>
        private sealed class DcBlockerSampleProvider : ISampleProvider
        {
            private readonly ISampleProvider _source;
            private readonly int _channels;
            private readonly float _r;
            private readonly float[] _prevIn;
            private readonly float[] _prevOut;

            public WaveFormat WaveFormat => _source.WaveFormat;

            public DcBlockerSampleProvider(ISampleProvider source)
            {
                _source = source;
                _channels = source.WaveFormat.Channels;
                _prevIn = new float[_channels];
                _prevOut = new float[_channels];
                // 15Hz ハイパス係数
                _r = MathF.Exp(-2.0f * MathF.PI * 15.0f / Math.Max(8000, source.WaveFormat.SampleRate));
            }

            public int Read(float[] buffer, int offset, int count) => Read(buffer.AsSpan(offset, count));

            public int Read(Span<float> buffer)
            {
                int read = _source.Read(buffer);
                for (int i = 0; i < read; i++)
                {
                    int ch = i % _channels;
                    float x = buffer[i];
                    float y = x - _prevIn[ch] + _r * _prevOut[ch];
                    _prevIn[ch] = x;
                    _prevOut[ch] = y;
                    buffer[i] = y;
                }
                return read;
            }
        }

        /// <summary>
        /// ステレオ・マルチチャンネル入力をモノラルへ高品質ダウンミックスする SampleProvider（低音質モード用）
        /// </summary>
        private sealed class DownmixToMonoSampleProvider : ISampleProvider
        {
            private readonly ISampleProvider _source;
            private readonly int _sourceChannels;
            private float[] _sourceBuffer = Array.Empty<float>();

            public WaveFormat WaveFormat { get; }

            public DownmixToMonoSampleProvider(ISampleProvider source)
            {
                _source = source;
                _sourceChannels = source.WaveFormat.Channels;
                WaveFormat = WaveFormat.CreateIeeeFloatWaveFormat(source.WaveFormat.SampleRate, 1);
            }

            public int Read(float[] buffer, int offset, int count) => Read(buffer.AsSpan(offset, count));

            public int Read(Span<float> buffer)
            {
                int needed = buffer.Length * _sourceChannels;
                if (_sourceBuffer.Length < needed) _sourceBuffer = new float[needed];

                int read = _source.Read(_sourceBuffer.AsSpan(0, needed));
                int frames = read / _sourceChannels;
                float inv = 1.0f / _sourceChannels;

                for (int f = 0; f < frames; f++)
                {
                    float sum = 0.0f;
                    int baseIdx = f * _sourceChannels;
                    for (int ch = 0; ch < _sourceChannels; ch++)
                    {
                        sum += _sourceBuffer[baseIdx + ch];
                    }
                    buffer[f] = sum * inv;
                }
                return frames;
            }
        }

        /// <summary>
        /// 5.1 / 7.1 などのマルチチャンネル出力を安全に 2ch Stereo へダウンミックスする SampleProvider
        /// </summary>
        private sealed class MultiChannelToStereoSampleProvider : ISampleProvider
        {
            private readonly ISampleProvider _source;
            private readonly int _sourceChannels;
            private float[] _sourceBuffer = Array.Empty<float>();

            public WaveFormat WaveFormat { get; }

            public MultiChannelToStereoSampleProvider(ISampleProvider source)
            {
                _source = source;
                _sourceChannels = source.WaveFormat.Channels;
                WaveFormat = WaveFormat.CreateIeeeFloatWaveFormat(source.WaveFormat.SampleRate, 2);
            }

            public int Read(float[] buffer, int offset, int count) => Read(buffer.AsSpan(offset, count));

            public int Read(Span<float> buffer)
            {
                int framesRequested = buffer.Length / 2;
                int sourceSamplesNeeded = framesRequested * _sourceChannels;
                if (_sourceBuffer.Length < sourceSamplesNeeded)
                {
                    _sourceBuffer = new float[sourceSamplesNeeded];
                }

                int read = _source.Read(_sourceBuffer.AsSpan(0, sourceSamplesNeeded));
                int framesRead = read / _sourceChannels;

                for (int f = 0; f < framesRead; f++)
                {
                    int srcBase = f * _sourceChannels;
                    float left = _sourceBuffer[srcBase];
                    float right = _sourceBuffer[srcBase + 1];
                    if (_sourceChannels >= 3)
                    {
                        float center = _sourceBuffer[srcBase + 2] * 0.707f;
                        left += center;
                        right += center;
                    }
                    buffer[f * 2] = left;
                    buffer[f * 2 + 1] = right;
                }

                return framesRead * 2;
            }
        }
    }
}