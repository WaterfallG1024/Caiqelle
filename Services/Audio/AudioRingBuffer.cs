using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Runtime;
using System.Runtime.InteropServices;

namespace Caiqelle.Services.Audio
{
    /// <summary>
    /// 音声リワインドの録音ソース種別
    /// </summary>
    public enum AudioCaptureSource
    {
        /// <summary>PC のシステム音声のみ（WASAPI Loopback）</summary>
        SystemOnly = 0,

        /// <summary>マイク音声のみ（WASAPI Capture）</summary>
        MicOnly = 1,

        /// <summary>システム音声とマイク音声の同時ミキシング</summary>
        Both = 2
    }

    /// <summary>
    /// 音声リワインドの書き出し形式
    /// </summary>
    public enum AudioExportFormat
    {
        M4a = 0,
        Mp3 = 1,
        Wav = 2
    }

    /// <summary>
    /// 音声リワインドの音質プリセット
    /// </summary>
    public enum AudioQualityPreset
    {
        /// <summary>低音質: 24kHz / 16bit / Mono / 96kbps（省メモリ・通話向け）</summary>
        Low = 0,

        /// <summary>中音質 (既定): 44.1kHz / 16bit / Stereo / 192kbps（標準バランス）</summary>
        Medium = 1,

        /// <summary>高音質: 48kHz / 16bit / Stereo / 256kbps（音楽・配信向け）</summary>
        High = 2,

        /// <summary>最高音質: 48kHz / 24bit / Stereo / 320kbps（マスター級ダイナミックレンジ）</summary>
        Ultra = 3
    }

    /// <summary>
    /// 音質プリセットごとの音響仕様（サンプルレート・ビット深度・チャンネル数・書き出しビットレート・1パート上限時間）
    /// </summary>
    public sealed record AudioQualitySpec(
        AudioQualityPreset Preset,
        string DisplayName,
        int SampleRate,
        int Channels,
        int BitsPerSample,
        int ExportBitrateBps,
        int MaxPartDurationSeconds)
    {
        public int BytesPerSample => BitsPerSample / 8;
        public int BytesPerFrame => Channels * BytesPerSample;
        public int BytesPerSecond => SampleRate * BytesPerFrame;
        public long MaxPartBytes => (long)MaxPartDurationSeconds * BytesPerSecond;

        public string SummaryLabel =>
            $"{DisplayName} ({SampleRate / 1000.0:0.#}kHz {BitsPerSample}bit {(Channels == 1 ? "Mono" : "Stereo")})";

        public static AudioQualitySpec FromPreset(AudioQualityPreset preset) => preset switch
        {
            // 低音質: 24kHz / 16bit / Mono | 上限 3 時間 (約 0.48 GB)
            AudioQualityPreset.Low => new(AudioQualityPreset.Low, "低音質", 24000, 1, 16, 96000, 3 * 3600),
            // 高音質: 48kHz / 16bit / Stereo | 上限 2.5 時間 (約 1.61 GB)
            AudioQualityPreset.High => new(AudioQualityPreset.High, "高音質", 48000, 2, 16, 256000, 150 * 60),
            // 最高音質: 48kHz / 24bit / Stereo | 上限 2 時間 (約 1.93 GB)
            AudioQualityPreset.Ultra => new(AudioQualityPreset.Ultra, "最高音質", 48000, 2, 24, 320000, 2 * 3600),
            // 中音質: 44.1kHz / 16bit / Stereo | 上限 3 時間 (約 1.77 GB)
            _ => new(AudioQualityPreset.Medium, "中音質", 44100, 2, 16, 192000, 3 * 3600)
        };
    }

    /// <summary>
    /// ノーラグ自動分割・長時間保存用に、単一 byte[] へ結合せずチャンク列のまま切り離した音声スナップショット。
    /// ストリーム書き出しにより保存時のメモリ倍増を防ぎ、書き出し完了後に ReleaseChunks() で即座に RAM を解放する。
    /// </summary>
    public sealed class AudioChunkedSnapshot
    {
        private List<byte[]>? _chunks;

        public IReadOnlyList<byte[]> Chunks => (IReadOnlyList<byte[]>?)_chunks ?? Array.Empty<byte[]>();
        public int ChunkSizeBytes { get; }
        public long ValidBytes { get; }
        public int SampleRate { get; }
        public int Channels { get; }
        public int BitsPerSample { get; }
        public DateTimeOffset CapturedEndUtc { get; }
        public AudioQualityPreset QualityPreset { get; }

        public int BytesPerSample => BitsPerSample / 8;
        public int BytesPerFrame => Channels * BytesPerSample;
        public int BytesPerSecond => SampleRate * BytesPerFrame;
        public TimeSpan Duration => BytesPerSecond > 0
            ? TimeSpan.FromSeconds((double)ValidBytes / BytesPerSecond)
            : TimeSpan.Zero;

        public AudioChunkedSnapshot(
            List<byte[]> chunks,
            int chunkSizeBytes,
            long validBytes,
            int sampleRate,
            int channels,
            int bitsPerSample,
            DateTimeOffset capturedEndUtc,
            AudioQualityPreset qualityPreset)
        {
            _chunks = chunks ?? new List<byte[]>();
            ChunkSizeBytes = Math.Max(1, chunkSizeBytes);
            ValidBytes = Math.Max(0, validBytes);
            SampleRate = sampleRate;
            Channels = channels;
            BitsPerSample = bitsPerSample;
            CapturedEndUtc = capturedEndUtc;
            QualityPreset = qualityPreset;
        }

        /// <summary>
        /// 保持しているチャンク配列の参照を破棄し、GC による即時回収を可能にする
        /// </summary>
        public void ReleaseChunks()
        {
            if (_chunks != null)
            {
                _chunks.Clear();
                _chunks.TrimExcess();
                _chunks = null;
            }
        }
    }

    /// <summary>
    /// リングバッファから切り出した音声クリップのスナップショット。
    /// 再生・ファイル書き出し・将来の文字起こし（16kHz Mono 変換）で共通利用する。
    /// </summary>
    public sealed class AudioClipSnapshot
    {
        public byte[] PcmBytes { get; }
        public int SampleRate { get; }
        public int Channels { get; }
        public int BitsPerSample { get; }
        public DateTimeOffset CapturedEndUtc { get; }
        public AudioCaptureSource Source { get; }
        public AudioQualityPreset QualityPreset { get; }
        /// <summary>100ms バケット単位のマイク優勢比率（0.0 = システム音声、1.0 = マイク音声）。録音ソース「両方」時の話者識別に利用</summary>
        public float[]? MicRatios { get; }

        public int BytesPerSample => BitsPerSample / 8;
        public int BytesPerFrame => Channels * BytesPerSample;
        public int BytesPerSecond => SampleRate * BytesPerFrame;
        public TimeSpan Duration => BytesPerSecond > 0
            ? TimeSpan.FromSeconds((double)PcmBytes.Length / BytesPerSecond)
            : TimeSpan.Zero;

        public AudioClipSnapshot(
            byte[] pcmBytes,
            int sampleRate,
            int channels,
            int bitsPerSample,
            DateTimeOffset capturedEndUtc,
            AudioCaptureSource source,
            AudioQualityPreset qualityPreset = AudioQualityPreset.Medium,
            float[]? micRatios = null)
        {
            PcmBytes = pcmBytes ?? Array.Empty<byte>();
            SampleRate = sampleRate;
            Channels = channels;
            BitsPerSample = bitsPerSample;
            CapturedEndUtc = capturedEndUtc;
            Source = source;
            QualityPreset = qualityPreset;
            MicRatios = micRatios;
        }

        /// <summary>
        /// 指定区間 [start, end] における平均マイク比率（0.0〜1.0）を返す。データがない場合は -1.0f。
        /// </summary>
        public float GetAverageMicRatio(TimeSpan start, TimeSpan end)
        {
            if (MicRatios == null || MicRatios.Length == 0) return -1.0f;
            int firstIdx = Math.Clamp((int)Math.Floor(start.TotalSeconds * AudioRingBuffer.PeakBucketsPerSecond), 0, MicRatios.Length - 1);
            int lastIdx = Math.Clamp((int)Math.Ceiling(end.TotalSeconds * AudioRingBuffer.PeakBucketsPerSecond), firstIdx, MicRatios.Length - 1);
            double sum = 0.0;
            int count = 0;
            for (int i = firstIdx; i <= lastIdx; i++)
            {
                sum += MicRatios[i];
                count++;
            }
            return count > 0 ? (float)(sum / count) : -1.0f;
        }

        /// <summary>
        /// 将来の Whisper / ONNX 音声認識エンジン向けに 16kHz / Mono / Float32 (-1.0〜1.0) 配列へ変換する。
        /// 16bit・24bit PCM の双方に対応する。
        /// </summary>
        public float[] To16kHzMonoFloat()
        {
            if (PcmBytes.Length < BytesPerFrame || SampleRate <= 0 || Channels <= 0 || (BitsPerSample != 16 && BitsPerSample != 24))
            {
                return Array.Empty<float>();
            }

            int totalFrames = PcmBytes.Length / BytesPerFrame;
            if (totalFrames == 0) return Array.Empty<float>();

            const int targetRate = 16000;

            // 48kHz → 16kHz は厳密な 3:1 整数比のため平均ダウンサンプリングで高速処理
            if (SampleRate == 48000)
            {
                int outSamples = totalFrames / 3;
                var result = new float[outSamples];
                for (int i = 0; i < outSamples; i++)
                {
                    float sum = 0.0f;
                    int baseFrame = i * 3;
                    for (int k = 0; k < 3; k++)
                    {
                        int byteOffset = (baseFrame + k) * BytesPerFrame;
                        sum += ReadMonoSampleFloat(PcmBytes, byteOffset, Channels, BitsPerSample);
                    }
                    result[i] = Math.Clamp(sum / 3.0f, -1.0f, 1.0f);
                }
                return result;
            }

            // 一般サンプルレート（24kHz / 44.1kHz 等）向け線形補間
            double ratio = (double)SampleRate / targetRate;
            int outLen = Math.Max(1, (int)(totalFrames / ratio));
            var output = new float[outLen];
            for (int i = 0; i < outLen; i++)
            {
                double srcPos = i * ratio;
                int idx0 = Math.Min((int)srcPos, totalFrames - 1);
                int idx1 = Math.Min(idx0 + 1, totalFrames - 1);
                float frac = (float)(srcPos - idx0);
                float s0 = ReadMonoSampleFloat(PcmBytes, idx0 * BytesPerFrame, Channels, BitsPerSample);
                float s1 = ReadMonoSampleFloat(PcmBytes, idx1 * BytesPerFrame, Channels, BitsPerSample);
                output[i] = Math.Clamp(s0 + (s1 - s0) * frac, -1.0f, 1.0f);
            }
            return output;
        }

        /// <summary>
        /// 将来の音声認識 API / エンジン向けに 16kHz / 16bit / Mono PCM バイト列へ変換する。
        /// </summary>
        public byte[] To16kHzMonoPcmBytes()
        {
            float[] floats = To16kHzMonoFloat();
            var bytes = new byte[floats.Length * 2];
            for (int i = 0; i < floats.Length; i++)
            {
                short sample = (short)Math.Clamp((int)MathF.Round(floats[i] * 32767.0f), short.MinValue, short.MaxValue);
                bytes[i * 2] = (byte)(sample & 0xFF);
                bytes[i * 2 + 1] = (byte)((sample >> 8) & 0xFF);
            }
            return bytes;
        }

        private static float ReadMonoSampleFloat(byte[] pcm, int byteOffset, int channels, int bitsPerSample)
        {
            float acc = 0.0f;
            if (bitsPerSample == 24)
            {
                const float inv24 = 1.0f / 8388608.0f;
                for (int ch = 0; ch < channels; ch++)
                {
                    int pos = byteOffset + ch * 3;
                    int val = pcm[pos] | (pcm[pos + 1] << 8) | ((sbyte)pcm[pos + 2] << 16);
                    acc += val * inv24;
                }
            }
            else
            {
                const float inv16 = 1.0f / 32768.0f;
                for (int ch = 0; ch < channels; ch++)
                {
                    int pos = byteOffset + ch * 2;
                    short s = (short)(pcm[pos] | (pcm[pos + 1] << 8));
                    acc += s * inv16;
                }
            }
            return acc / channels;
        }
    }

    /// <summary>
    /// 波形タイムライン表示用の軽量スナップショット
    /// </summary>
    public sealed class AudioWaveformSnapshot
    {
        public float[] Peaks { get; }
        public TimeSpan BufferedDuration { get; }
        public TimeSpan CapacityDuration { get; }
        public DateTimeOffset SnapshotUtc { get; }

        public AudioWaveformSnapshot(float[] peaks, TimeSpan bufferedDuration, TimeSpan capacityDuration, DateTimeOffset snapshotUtc)
        {
            Peaks = peaks;
            BufferedDuration = bufferedDuration;
            CapacityDuration = capacityDuration;
            SnapshotUtc = snapshotUtc;
        }
    }

    /// <summary>
    /// 音質プリセット対応（16bit / 24bit、Mono / Stereo、24kHz〜48kHz）オンデマンド・チャンク型循環 PCM リングバッファ。
    /// ・各チャンクを 0.2秒（最大 57.6KB < LOH 閾値 85KB）に分割して必要な分だけ動的確保するため、録音開始直後やリセット後のメモリ消費を最小化できる。
    /// ・時間変更（Resize）時は既存の録音データと波形ピークを破棄せずそのまま保持（短縮時は古い部分のみ切り捨て）する。
    /// ・ソフトニー・ピークリミッターと 16bit 量子化時の TPDF ディザリングにより高音質録音を実現する。
    /// </summary>
    public sealed class AudioRingBuffer
    {
        // 後方互換用定数（既定の中音質・テスト参照用）
        public const int SampleRate = 48000;
        public const int Channels = 2;
        public const int BitsPerSample = 16;
        public const int BytesPerFrame = Channels * (BitsPerSample / 8); // 4 bytes
        public const int BytesPerSecond = SampleRate * BytesPerFrame;     // 192,000 bytes/sec
        public const int PeakBucketsPerSecond = 10;                       // 100ms ごとに 1 ピーク
        private const int ChunksPerSecond = 5;                            // 200ms チャンク（最高音質でも 57.6KB で LOH 回避）

        private readonly object _lock = new();
        private AudioQualitySpec _spec;
        private int _bytesPerPeakBucket;
        private int _chunkSizeBytes;
        private long _customPartLimitBytes;

        private int _capacitySeconds;
        private long _capacityBytes;
        private int _maxPeakBuckets;
        private bool _isUnlimitedCapacity;

        // 時系列順に並ぶオンデマンド PCM チャンク列と、先頭チャンクの絶対開始バイト位置
        private List<byte[]> _chunks = new();
        private long _firstChunkAbsPos;
        private long _totalBytesWritten;
        private long _validBytes;

        /// <summary>
        /// 通常録音モード（無制限RAMモード）で音質別 1 パート上限に達した際、
        /// ロック内でチャンク列を参照スワップして切り離した直後に発火するイベント。
        /// </summary>
        public event Action<AudioChunkedSnapshot>? PartLimitReached;

        // 波形ピークキューおよび 100ms 単位のマイク比率キュー（最大 18,000 要素 ≒ 各 72KB、オンデマンド増加・即解放）
        private readonly Queue<float> _peakQueue = new();
        private readonly Queue<float> _micRatioQueue = new();
        private float _latestMicRatio;

        // 現在の 100ms バケット集計状態（RMS + Peak ハイブリッドで音量の抑揚を鮮明に表現）
        private int _currentBucketBytes;
        private double _currentBucketSumSq;
        private int _currentBucketSamples;
        private float _currentBucketPeak;

        // 16bit TPDF ディザ用軽量擬似乱数状態（スレッドロック内で高速生成）
        private uint _ditherRngState = 0x2468ACE1u;

        public AudioRingBuffer(int capacitySeconds = 300, AudioQualityPreset preset = AudioQualityPreset.High)
        {
            _capacitySeconds = Math.Clamp(capacitySeconds, 10, 1800);
            _spec = AudioQualitySpec.FromPreset(preset);
            ApplySpecMetricsUnsafe();
        }

        public AudioQualitySpec QualitySpec
        {
            get { lock (_lock) { return _spec; } }
        }

        public int CapacitySeconds
        {
            get { lock (_lock) { return _capacitySeconds; } }
        }

        public bool IsUnlimitedCapacity
        {
            get { lock (_lock) { return _isUnlimitedCapacity; } }
        }

        public TimeSpan BufferedDuration
        {
            get
            {
                lock (_lock)
                {
                    return TimeSpan.FromSeconds((double)_validBytes / _spec.BytesPerSecond);
                }
            }
        }

        public long ValidByteCount
        {
            get { lock (_lock) { return _validBytes; } }
        }

        public long TotalBytesWritten
        {
            get { lock (_lock) { return _totalBytesWritten; } }
        }

        public long OldestAvailableBytePosition
        {
            get { lock (_lock) { return _totalBytesWritten - _validBytes; } }
        }

        /// <summary>
        /// 保持秒数や音質プリセットを変更する。
        /// 音質が同じ場合は既存の録音データをリセットせずそのまま保持（短縮時は古い部分のみ切り捨て）する。
        /// </summary>
        public void Reconfigure(int capacitySeconds, AudioQualityPreset preset, bool unlimitedCapacity = false)
        {
            int clamped = Math.Clamp(capacitySeconds, 10, 1800);
            bool releasedMemory = false;

            lock (_lock)
            {
                if (_capacitySeconds == clamped && _spec.Preset == preset && _isUnlimitedCapacity == unlimitedCapacity) return;

                if (_spec.Preset == preset)
                {
                    // 同一音質なら録音データを維持したまま保持秒数・無制限モードだけを更新
                    _capacitySeconds = clamped;
                    _isUnlimitedCapacity = unlimitedCapacity;
                    ApplyCapacityLimitsUnsafe();

                    if (_validBytes > _capacityBytes)
                    {
                        _validBytes = _capacityBytes;
                        releasedMemory = TrimOldChunksUnsafe();
                    }

                    while (_peakQueue.Count > _maxPeakBuckets)
                    {
                        _peakQueue.Dequeue();
                    }
                    while (_micRatioQueue.Count > _maxPeakBuckets)
                    {
                        _micRatioQueue.Dequeue();
                    }
                }
                else
                {
                    // 音質プリセットが変わる場合のみフォーマット変更のため全クリア
                    _capacitySeconds = clamped;
                    _isUnlimitedCapacity = unlimitedCapacity;
                    _spec = AudioQualitySpec.FromPreset(preset);
                    ApplySpecMetricsUnsafe();
                    releasedMemory = _chunks.Count > 0;
                    ReleaseAllStorageUnsafe();
                }
            }

            if (releasedMemory)
            {
                RequestMemoryReclaimAsync();
            }
        }

        /// <summary>
        /// 録音データを保持したまま保持秒数を変更する
        /// </summary>
        public void Resize(int capacitySeconds)
        {
            AudioQualityPreset currentPreset;
            bool currentUnlimited;
            lock (_lock)
            {
                currentPreset = _spec.Preset;
                currentUnlimited = _isUnlimitedCapacity;
            }
            Reconfigure(capacitySeconds, currentPreset, currentUnlimited);
        }

        /// <summary>
        /// 保持している録音データとチャンク配列をすべて解放する
        /// </summary>
        public void Clear()
        {
            lock (_lock)
            {
                ReleaseAllStorageUnsafe();
            }

            RequestMemoryReclaimAsync();
        }

        /// <summary>
        /// 現在の音質仕様に一致する PCM バイト列をリングバッファへ書き込む
        /// </summary>
        public void WritePcm16(ReadOnlySpan<byte> pcmBytes)
        {
            List<AudioChunkedSnapshot>? completedParts = null;

            lock (_lock)
            {
                int frameBytes = _spec.BytesPerFrame;
                int alignedLength = pcmBytes.Length - (pcmBytes.Length % frameBytes);
                if (alignedLength <= 0) return;

                int offset = 0;
                while (offset < alignedLength)
                {
                    long relEnd = _totalBytesWritten - _firstChunkAbsPos;
                    int chunkIdx = (int)(relEnd / _chunkSizeBytes);
                    int inChunkOffset = (int)(relEnd % _chunkSizeBytes);

                    if (chunkIdx >= _chunks.Count)
                    {
                        // すでに有効範囲外となった先頭チャンクがあれば再利用（定常時ゼロアロケーション）
                        byte[] nextChunk;
                        long oldestNow = _totalBytesWritten - _validBytes;
                        if (!_isUnlimitedCapacity && _chunks.Count > 1 && _firstChunkAbsPos + _chunkSizeBytes <= oldestNow)
                        {
                            nextChunk = _chunks[0];
                            _chunks.RemoveAt(0);
                            _firstChunkAbsPos += _chunkSizeBytes;
                            chunkIdx--;
                        }
                        else
                        {
                            nextChunk = new byte[_chunkSizeBytes];
                        }
                        _chunks.Add(nextChunk);
                    }

                    int spaceInChunk = _chunkSizeBytes - inChunkOffset;
                    int toCopy = Math.Min(alignedLength - offset, spaceInChunk);
                    if (_isUnlimitedCapacity && _capacityBytes > 0)
                    {
                        long remainingInPart = _capacityBytes - _validBytes;
                        if (remainingInPart > 0 && toCopy > remainingInPart)
                        {
                            toCopy = (int)AlignToFrame(remainingInPart, frameBytes);
                            if (toCopy <= 0) toCopy = Math.Min(alignedLength - offset, spaceInChunk);
                        }
                    }

                    pcmBytes.Slice(offset, toCopy).CopyTo(_chunks[chunkIdx].AsSpan(inChunkOffset, toCopy));

                    UpdatePeaksUnsafe(pcmBytes.Slice(offset, toCopy), _spec.BitsPerSample);

                    _totalBytesWritten += toCopy;
                    _validBytes = _isUnlimitedCapacity
                        ? _validBytes + toCopy
                        : Math.Min(_capacityBytes, _validBytes + toCopy);
                    offset += toCopy;

                    // 通常録音モードで 1 パート上限に達したら、ロック内で参照スワップしてノーラグで次パートへ継続
                    if (_isUnlimitedCapacity && _capacityBytes > 0 && _validBytes >= _capacityBytes)
                    {
                        var partSnapshot = DetachCurrentChunksUnsafe();
                        if (partSnapshot.ValidBytes > 0)
                        {
                            completedParts ??= new List<AudioChunkedSnapshot>(1);
                            completedParts.Add(partSnapshot);
                        }
                    }
                }

                if (!_isUnlimitedCapacity)
                {
                    TrimOldChunksUnsafe();
                }
            }

            if (completedParts != null)
            {
                var handler = PartLimitReached;
                if (handler != null)
                {
                    foreach (var part in completedParts)
                    {
                        handler.Invoke(part);
                    }
                }
            }
        }

        /// <summary>
        /// 現在保持しているチャンク列を単一配列へコピーせず参照スワップで切り離す（停止時の最終パート保存用）。
        /// </summary>
        public AudioChunkedSnapshot DetachCurrentChunks()
        {
            lock (_lock)
            {
                return DetachCurrentChunksUnsafe();
            }
        }

        /// <summary>
        /// 単体テスト用: 通常録音モードの 1 パート上限バイト数を任意値へ上書きする（0 以下で既定の音質別上限へ戻す）。
        /// </summary>
        public void SetCustomPartLimitBytesForTesting(long bytes)
        {
            lock (_lock)
            {
                _customPartLimitBytes = bytes > 0 ? bytes : 0;
                ApplyCapacityLimitsUnsafe();
            }
        }

        private AudioChunkedSnapshot DetachCurrentChunksUnsafe()
        {
            var detached = _chunks;
            long validBytes = AlignToFrame(_validBytes, _spec.BytesPerFrame);
            int chunkSize = _chunkSizeBytes;
            var spec = _spec;

            // 新しい空リストへ参照スワップ（配列コピーゼロ・ノーラグ）
            _chunks = new List<byte[]>();
            _firstChunkAbsPos = _totalBytesWritten;
            _validBytes = 0;
            _peakQueue.Clear();
            _micRatioQueue.Clear();
            _currentBucketBytes = 0;
            _currentBucketSumSq = 0.0;
            _currentBucketSamples = 0;
            _currentBucketPeak = 0.0f;

            return new AudioChunkedSnapshot(
                detached,
                chunkSize,
                validBytes,
                spec.SampleRate,
                spec.Channels,
                spec.BitsPerSample,
                DateTimeOffset.UtcNow,
                spec.Preset);
        }

        /// <summary>
        /// Float32 サンプル列をソフトニー・ピークリミッター＋TPDF ディザ（16bit 時）で高精度 PCM 変換し書き込む。
        /// -1.0 dBFS までは 1:1 の無着色パススルーを維持し、ピーク超過時のみ滑らかにリミットする。
        /// </summary>
        public void WriteStereoFloatSoftClipped(ReadOnlySpan<float> interleavedSamples, byte[] scratchPcmBuffer, float micRatio = 0.0f)
        {
            AudioQualitySpec spec;
            lock (_lock)
            {
                spec = _spec;
                _latestMicRatio = Math.Clamp(micRatio, 0.0f, 1.0f);
            }

            int sampleCount = interleavedSamples.Length - (interleavedSamples.Length % spec.Channels);
            if (sampleCount <= 0) return;

            int bytesPerSample = spec.BytesPerSample;
            int byteCount = sampleCount * bytesPerSample;
            if (scratchPcmBuffer.Length < byteCount)
            {
                throw new ArgumentException("スクラッチバッファサイズが不足しています。", nameof(scratchPcmBuffer));
            }

            if (spec.BitsPerSample == 24)
            {
                // 最高音質 24bit PCM（量子化ノイズフロア -144 dB のためディザ不要）
                for (int i = 0; i < sampleCount; i++)
                {
                    float limited = ApplySoftKneeLimiter(interleavedSamples[i]);
                    int s24 = Math.Clamp((int)MathF.Round(limited * 8388607.0f), -8388608, 8388607);
                    int idx = i * 3;
                    scratchPcmBuffer[idx] = (byte)(s24 & 0xFF);
                    scratchPcmBuffer[idx + 1] = (byte)((s24 >> 8) & 0xFF);
                    scratchPcmBuffer[idx + 2] = (byte)((s24 >> 16) & 0xFF);
                }
            }
            else
            {
                // 16bit PCM: TPDF 三角確率密度ディザリングで微小音の量子化歪みを除去
                const float lsbScale = 1.0f / 32768.0f;
                for (int i = 0; i < sampleCount; i++)
                {
                    float limited = ApplySoftKneeLimiter(interleavedSamples[i]);
                    float dither = (NextUniformFloat() - NextUniformFloat()) * lsbScale;
                    short s16 = (short)Math.Clamp((int)MathF.Round((limited + dither) * 32767.0f), short.MinValue, short.MaxValue);
                    int idx = i * 2;
                    scratchPcmBuffer[idx] = (byte)(s16 & 0xFF);
                    scratchPcmBuffer[idx + 1] = (byte)((s16 >> 8) & 0xFF);
                }
            }

            WritePcm16(scratchPcmBuffer.AsSpan(0, byteCount));
        }

        /// <summary>
        /// -1.0 dBFS (0.891) まで完全リニア透過、それ以上を -0.1 dBFS (0.989) へ滑らかに抑えるソフトニーリミッター
        /// </summary>
        private static float ApplySoftKneeLimiter(float x)
        {
            const float knee = 0.891f;
            const float headroom = 0.098f; // 上限 0.989
            float abs = MathF.Abs(x);
            if (abs <= knee) return x;

            float excess = abs - knee;
            float compressed = knee + headroom * MathF.Tanh(excess / headroom);
            return x >= 0.0f ? compressed : -compressed;
        }

        private float NextUniformFloat()
        {
            // xorshift32 (ロック不要・ゼロアロケーション)
            uint x = _ditherRngState;
            x ^= x << 13;
            x ^= x >> 17;
            x ^= x << 5;
            _ditherRngState = x;
            return (x & 0x00FFFFFFu) * (1.0f / 16777216.0f);
        }

        public AudioWaveformSnapshot GetWaveformSnapshot()
        {
            lock (_lock)
            {
                float[] result = _peakQueue.Count > 0 ? _peakQueue.ToArray() : Array.Empty<float>();
                double bufferedSec = (double)_validBytes / _spec.BytesPerSecond;
                double capacitySec = _isUnlimitedCapacity ? Math.Max(_capacitySeconds, bufferedSec) : _capacitySeconds;
                return new AudioWaveformSnapshot(
                    result,
                    TimeSpan.FromSeconds(bufferedSec),
                    TimeSpan.FromSeconds(capacitySec),
                    DateTimeOffset.UtcNow);
            }
        }

        /// <summary>
        /// エディターモード用に、同一時点の波形スナップショットと全録音 PCM クリップをアトミックに取得する
        /// </summary>
        public (AudioWaveformSnapshot Waveform, AudioClipSnapshot Clip) CreateEditorSnapshot(AudioCaptureSource source)
        {
            lock (_lock)
            {
                var now = DateTimeOffset.UtcNow;
                float[] peaks = _peakQueue.Count > 0 ? _peakQueue.ToArray() : Array.Empty<float>();
                double bufferedSec = (double)_validBytes / _spec.BytesPerSecond;
                double capacitySec = _isUnlimitedCapacity ? Math.Max(_capacitySeconds, bufferedSec) : _capacitySeconds;
                var duration = TimeSpan.FromSeconds(bufferedSec);
                var waveform = new AudioWaveformSnapshot(peaks, duration, TimeSpan.FromSeconds(capacitySec), now);

                int frameBytes = _spec.BytesPerFrame;
                int copyLen = (int)AlignToFrame(_validBytes, frameBytes);
                if (copyLen < frameBytes)
                {
                    var emptyClip = new AudioClipSnapshot(Array.Empty<byte>(), _spec.SampleRate, _spec.Channels, _spec.BitsPerSample, now, source, _spec.Preset);
                    return (waveform, emptyClip);
                }

                var output = new byte[copyLen];
                long oldestAbs = _totalBytesWritten - _validBytes;
                CopyRangeUnsafe(oldestAbs, output, 0, copyLen);
                float[]? micRatios = _micRatioQueue.Count > 0 ? _micRatioQueue.ToArray() : null;
                var clip = new AudioClipSnapshot(output, _spec.SampleRate, _spec.Channels, _spec.BitsPerSample, now, source, _spec.Preset, micRatios);
                return (waveform, clip);
            }
        }

        public AudioClipSnapshot ExtractRange(TimeSpan startFromOldest, TimeSpan endFromOldest, AudioCaptureSource source)
        {
            lock (_lock)
            {
                int frameBytes = _spec.BytesPerFrame;
                if (_validBytes < frameBytes)
                {
                    return new AudioClipSnapshot(Array.Empty<byte>(), _spec.SampleRate, _spec.Channels, _spec.BitsPerSample, DateTimeOffset.UtcNow, source, _spec.Preset);
                }

                long startByte = AlignToFrame((long)Math.Round(Math.Max(0.0, startFromOldest.TotalSeconds) * _spec.BytesPerSecond), frameBytes);
                long endByte = AlignToFrame((long)Math.Round(Math.Max(0.0, endFromOldest.TotalSeconds) * _spec.BytesPerSecond), frameBytes);

                startByte = Math.Clamp(startByte, 0, _validBytes);
                endByte = Math.Clamp(endByte, startByte, _validBytes);

                int length = (int)(endByte - startByte);
                if (length < frameBytes)
                {
                    return new AudioClipSnapshot(Array.Empty<byte>(), _spec.SampleRate, _spec.Channels, _spec.BitsPerSample, DateTimeOffset.UtcNow, source, _spec.Preset);
                }

                var output = new byte[length];
                long oldestAbs = _totalBytesWritten - _validBytes;
                CopyRangeUnsafe(oldestAbs + startByte, output, 0, length);

                float[]? slicedMicRatios = SliceMicRatiosUnsafe(startFromOldest, endFromOldest);
                return new AudioClipSnapshot(output, _spec.SampleRate, _spec.Channels, _spec.BitsPerSample, DateTimeOffset.UtcNow, source, _spec.Preset, slicedMicRatios);
            }
        }

        /// <summary>
        /// 絶対バイト範囲 [startAbsByte, endAbsByte] の平均マイク比率（0.0〜1.0）を取得する（ライブ文字起こし話者判定用）
        /// </summary>
        public float GetAverageMicRatioForAbsoluteRange(long startAbsByte, long endAbsByte)
        {
            lock (_lock)
            {
                if (_micRatioQueue.Count == 0 || _validBytes <= 0) return -1.0f;
                long oldestAbs = _totalBytesWritten - _validBytes;
                double startSec = Math.Max(0.0, (double)(startAbsByte - oldestAbs) / _spec.BytesPerSecond);
                double endSec = Math.Max(startSec, (double)(endAbsByte - oldestAbs) / _spec.BytesPerSecond);
                float[]? slice = SliceMicRatiosUnsafe(TimeSpan.FromSeconds(startSec), TimeSpan.FromSeconds(endSec));
                if (slice == null || slice.Length == 0) return -1.0f;
                double sum = 0.0;
                for (int i = 0; i < slice.Length; i++) sum += slice[i];
                return (float)(sum / slice.Length);
            }
        }

        private float[]? SliceMicRatiosUnsafe(TimeSpan startFromOldest, TimeSpan endFromOldest)
        {
            if (_micRatioQueue.Count == 0) return null;
            float[] all = _micRatioQueue.ToArray();
            int firstIdx = Math.Clamp((int)Math.Floor(Math.Max(0.0, startFromOldest.TotalSeconds) * PeakBucketsPerSecond), 0, all.Length - 1);
            int lastIdx = Math.Clamp((int)Math.Ceiling(Math.Max(0.0, endFromOldest.TotalSeconds) * PeakBucketsPerSecond), firstIdx, all.Length - 1);
            int count = lastIdx - firstIdx + 1;
            var result = new float[count];
            Array.Copy(all, firstIdx, result, 0, count);
            return result;
        }

        public AudioClipSnapshot ExtractTail(TimeSpan duration, AudioCaptureSource source)
        {
            lock (_lock)
            {
                double totalSec = (double)_validBytes / _spec.BytesPerSecond;
                double startSec = Math.Max(0.0, totalSec - Math.Max(0.0, duration.TotalSeconds));
                return ExtractRange(TimeSpan.FromSeconds(startSec), TimeSpan.FromSeconds(totalSec), source);
            }
        }

        public int ReadFromAbsolutePosition(long absBytePos, byte[] dest, int offset, int count)
        {
            lock (_lock)
            {
                int frameBytes = _spec.BytesPerFrame;
                int alignedCount = count - (count % frameBytes);
                if (alignedCount <= 0) return 0;

                long oldest = _totalBytesWritten - _validBytes;
                if (absBytePos < oldest)
                {
                    absBytePos = oldest;
                }
                if (absBytePos >= _totalBytesWritten)
                {
                    return 0;
                }

                long available = _totalBytesWritten - absBytePos;
                int toRead = (int)Math.Min(alignedCount, available);
                toRead -= toRead % frameBytes;
                if (toRead <= 0) return 0;

                CopyRangeUnsafe(absBytePos, dest, offset, toRead);
                return toRead;
            }
        }

        private void CopyRangeUnsafe(long absStartPos, byte[] dest, int destOffset, int length)
        {
            int copied = 0;
            while (copied < length)
            {
                long rel = (absStartPos + copied) - _firstChunkAbsPos;
                int chunkIdx = (int)(rel / _chunkSizeBytes);
                int inChunkOffset = (int)(rel % _chunkSizeBytes);
                if (chunkIdx < 0 || chunkIdx >= _chunks.Count) break;

                int toCopy = Math.Min(length - copied, _chunkSizeBytes - inChunkOffset);
                Buffer.BlockCopy(_chunks[chunkIdx], inChunkOffset, dest, destOffset + copied, toCopy);
                copied += toCopy;
            }
        }

        private void ApplySpecMetricsUnsafe()
        {
            _bytesPerPeakBucket = Math.Max(_spec.BytesPerFrame, _spec.BytesPerSecond / PeakBucketsPerSecond);
            int rawChunk = Math.Max(_spec.BytesPerFrame, _spec.BytesPerSecond / ChunksPerSecond);
            _chunkSizeBytes = rawChunk - (rawChunk % _spec.BytesPerFrame);
            ApplyCapacityLimitsUnsafe();
        }

        private void ApplyCapacityLimitsUnsafe()
        {
            if (_isUnlimitedCapacity)
            {
                long partLimit = _customPartLimitBytes > 0 ? _customPartLimitBytes : _spec.MaxPartBytes;
                _capacityBytes = AlignToFrame(partLimit, _spec.BytesPerFrame);
                long maxBuckets = Math.Max(1L, _capacityBytes / Math.Max(1, _bytesPerPeakBucket));
                _maxPeakBuckets = (int)Math.Min(int.MaxValue, maxBuckets + PeakBucketsPerSecond);
            }
            else
            {
                _capacityBytes = (long)_capacitySeconds * _spec.BytesPerSecond;
                _maxPeakBuckets = _capacitySeconds * PeakBucketsPerSecond;
            }
        }

        private bool TrimOldChunksUnsafe()
        {
            long oldestAbs = _totalBytesWritten - _validBytes;
            int removeCount = 0;
            while (_chunks.Count - removeCount > 1 && _firstChunkAbsPos + (long)(removeCount + 1) * _chunkSizeBytes <= oldestAbs)
            {
                removeCount++;
            }

            if (removeCount > 0)
            {
                _chunks.RemoveRange(0, removeCount);
                _firstChunkAbsPos += (long)removeCount * _chunkSizeBytes;
                return true;
            }
            return false;
        }

        private void ReleaseAllStorageUnsafe()
        {
            _chunks.Clear();
            _chunks.TrimExcess();
            _peakQueue.Clear();
            _peakQueue.TrimExcess();
            _micRatioQueue.Clear();
            _micRatioQueue.TrimExcess();
            _latestMicRatio = 0.0f;
            _firstChunkAbsPos = 0;
            _totalBytesWritten = 0;
            _validBytes = 0;
            _currentBucketBytes = 0;
            _currentBucketSumSq = 0.0;
            _currentBucketSamples = 0;
            _currentBucketPeak = 0.0f;
        }

        [DllImport("psapi.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool EmptyWorkingSet(IntPtr hProcess);

        /// <summary>
        /// 解放済みの録音チャンク・スナップショットをブロッキングコンパクション GC で回収し、
        /// Windows のワーキングセットを OS へ即座に返却する（バックグラウンドスレッドで実行）。
        /// </summary>
        public static void RequestMemoryReclaimAsync()
        {
            System.Threading.ThreadPool.QueueUserWorkItem(_ =>
            {
                try
                {
                    GCSettings.LargeObjectHeapCompactionMode = GCLargeObjectHeapCompactionMode.CompactOnce;
                    GC.Collect(GC.MaxGeneration, GCCollectionMode.Aggressive, blocking: true, compacting: true);
                    GC.WaitForPendingFinalizers();
                    GCSettings.LargeObjectHeapCompactionMode = GCLargeObjectHeapCompactionMode.CompactOnce;
                    GC.Collect(GC.MaxGeneration, GCCollectionMode.Aggressive, blocking: true, compacting: true);

                    using var proc = Process.GetCurrentProcess();
                    EmptyWorkingSet(proc.Handle);
                }
                catch { }
            });
        }

        private void UpdatePeaksUnsafe(ReadOnlySpan<byte> chunk, int bitsPerSample)
        {
            if (bitsPerSample == 24)
            {
                const float inv24 = 1.0f / 8388608.0f;
                for (int i = 0; i + 2 < chunk.Length; i += 3)
                {
                    int val = chunk[i] | (chunk[i + 1] << 8) | ((sbyte)chunk[i + 2] << 16);
                    float norm = val * inv24;
                    float abs = MathF.Abs(norm);
                    if (abs > _currentBucketPeak) _currentBucketPeak = abs;
                    _currentBucketSumSq += norm * norm;
                    _currentBucketSamples++;

                    _currentBucketBytes += 3;
                    if (_currentBucketBytes >= _bytesPerPeakBucket)
                    {
                        CommitPeakBucketUnsafe();
                    }
                }
            }
            else
            {
                const float inv16 = 1.0f / 32768.0f;
                for (int i = 0; i + 1 < chunk.Length; i += 2)
                {
                    short s = (short)(chunk[i] | (chunk[i + 1] << 8));
                    float norm = s == short.MinValue ? -1.0f : s * inv16;
                    float abs = MathF.Abs(norm);
                    if (abs > _currentBucketPeak) _currentBucketPeak = abs;
                    _currentBucketSumSq += norm * norm;
                    _currentBucketSamples++;

                    _currentBucketBytes += 2;
                    if (_currentBucketBytes >= _bytesPerPeakBucket)
                    {
                        CommitPeakBucketUnsafe();
                    }
                }
            }
        }

        private void CommitPeakBucketUnsafe()
        {
            // RMS (実効値) 82% + Peak 18% を合成し、音量が大きい音源でも上限に張り付かずリズム・抑揚が出るようにする
            float rms = _currentBucketSamples > 0
                ? (float)Math.Sqrt(_currentBucketSumSq / _currentBucketSamples)
                : 0.0f;
            float visualLevel = Math.Clamp(rms * 0.82f + _currentBucketPeak * 0.18f, 0.0f, 1.0f);

            _peakQueue.Enqueue(visualLevel);
            while (_peakQueue.Count > _maxPeakBuckets)
            {
                _peakQueue.Dequeue();
            }

            _micRatioQueue.Enqueue(_latestMicRatio);
            while (_micRatioQueue.Count > _maxPeakBuckets)
            {
                _micRatioQueue.Dequeue();
            }

            _currentBucketBytes = 0;
            _currentBucketSumSq = 0.0;
            _currentBucketSamples = 0;
            _currentBucketPeak = 0.0f;
        }

        private static long AlignToFrame(long bytes, int frameBytes)
        {
            return bytes - (bytes % frameBytes);
        }
    }
}