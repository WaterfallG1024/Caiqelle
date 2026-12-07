using System;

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
    /// 音質プリセットごとの音響仕様（サンプルレート・ビット深度・チャンネル数・書き出しビットレート）
    /// </summary>
    public sealed record AudioQualitySpec(
        AudioQualityPreset Preset,
        string DisplayName,
        int SampleRate,
        int Channels,
        int BitsPerSample,
        int ExportBitrateBps)
    {
        public int BytesPerSample => BitsPerSample / 8;
        public int BytesPerFrame => Channels * BytesPerSample;
        public int BytesPerSecond => SampleRate * BytesPerFrame;

        public string SummaryLabel =>
            $"{DisplayName} ({SampleRate / 1000.0:0.#}kHz {BitsPerSample}bit {(Channels == 1 ? "Mono" : "Stereo")})";

        public static AudioQualitySpec FromPreset(AudioQualityPreset preset) => preset switch
        {
            AudioQualityPreset.Low => new(AudioQualityPreset.Low, "低音質", 24000, 1, 16, 96000),
            AudioQualityPreset.High => new(AudioQualityPreset.High, "高音質", 48000, 2, 16, 256000),
            AudioQualityPreset.Ultra => new(AudioQualityPreset.Ultra, "最高音質", 48000, 2, 24, 320000),
            _ => new(AudioQualityPreset.Medium, "中音質", 44100, 2, 16, 192000)
        };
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
            AudioQualityPreset qualityPreset = AudioQualityPreset.Medium)
        {
            PcmBytes = pcmBytes ?? Array.Empty<byte>();
            SampleRate = sampleRate;
            Channels = channels;
            BitsPerSample = bitsPerSample;
            CapturedEndUtc = capturedEndUtc;
            Source = source;
            QualityPreset = qualityPreset;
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
    /// 音質プリセット対応（16bit / 24bit、Mono / Stereo、24kHz〜48kHz）固定長循環 PCM リングバッファ。
    /// ソフトニー・ピークリミッターと 16bit 量子化時の TPDF ディザリングにより高音質録音を実現する。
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

        private readonly object _lock = new();
        private AudioQualitySpec _spec;
        private int _bytesPerPeakBucket;
        private byte[] _buffer;
        private float[] _peakBuckets;
        private int _capacitySeconds;

        private int _writePos;
        private long _totalBytesWritten;

        // 現在の 100ms バケット集計状態（RMS + Peak ハイブリッドで音量の抑揚を鮮明に表現）
        private int _currentBucketBytes;
        private double _currentBucketSumSq;
        private int _currentBucketSamples;
        private float _currentBucketPeak;
        private int _peakWritePos;
        private long _totalPeaksWritten;

        // 16bit TPDF ディザ用軽量擬似乱数状態（スレッドロック内で高速生成）
        private uint _ditherRngState = 0x2468ACE1u;

        public AudioRingBuffer(int capacitySeconds = 300, AudioQualityPreset preset = AudioQualityPreset.High)
        {
            _capacitySeconds = Math.Clamp(capacitySeconds, 10, 1800);
            _spec = AudioQualitySpec.FromPreset(preset);
            _bytesPerPeakBucket = Math.Max(_spec.BytesPerFrame, _spec.BytesPerSecond / PeakBucketsPerSecond);
            _buffer = new byte[_capacitySeconds * _spec.BytesPerSecond];
            _peakBuckets = new float[_capacitySeconds * PeakBucketsPerSecond];
        }

        public AudioQualitySpec QualitySpec
        {
            get { lock (_lock) { return _spec; } }
        }

        public int CapacitySeconds
        {
            get { lock (_lock) { return _capacitySeconds; } }
        }

        public TimeSpan BufferedDuration
        {
            get
            {
                lock (_lock)
                {
                    long validBytes = Math.Min(_totalBytesWritten, _buffer.Length);
                    return TimeSpan.FromSeconds((double)validBytes / _spec.BytesPerSecond);
                }
            }
        }

        public long ValidByteCount
        {
            get { lock (_lock) { return Math.Min(_totalBytesWritten, _buffer.Length); } }
        }

        public long TotalBytesWritten
        {
            get { lock (_lock) { return _totalBytesWritten; } }
        }

        public long OldestAvailableBytePosition
        {
            get { lock (_lock) { return Math.Max(0, _totalBytesWritten - _buffer.Length); } }
        }

        /// <summary>
        /// 保持秒数や音質プリセットを変更し、バッファを再確保する
        /// </summary>
        public void Reconfigure(int capacitySeconds, AudioQualityPreset preset)
        {
            int clamped = Math.Clamp(capacitySeconds, 10, 1800);
            lock (_lock)
            {
                if (_capacitySeconds == clamped && _spec.Preset == preset) return;
                _capacitySeconds = clamped;
                _spec = AudioQualitySpec.FromPreset(preset);
                _bytesPerPeakBucket = Math.Max(_spec.BytesPerFrame, _spec.BytesPerSecond / PeakBucketsPerSecond);
                _buffer = new byte[_capacitySeconds * _spec.BytesPerSecond];
                _peakBuckets = new float[_capacitySeconds * PeakBucketsPerSecond];
                ResetStateUnsafe();
            }
        }

        public void Resize(int capacitySeconds)
        {
            AudioQualityPreset currentPreset;
            lock (_lock) { currentPreset = _spec.Preset; }
            Reconfigure(capacitySeconds, currentPreset);
        }

        public void Clear()
        {
            lock (_lock)
            {
                Array.Clear(_buffer, 0, _buffer.Length);
                Array.Clear(_peakBuckets, 0, _peakBuckets.Length);
                ResetStateUnsafe();
            }
        }

        /// <summary>
        /// 現在の音質仕様に一致する PCM バイト列をリングバッファへ書き込む
        /// </summary>
        public void WritePcm16(ReadOnlySpan<byte> pcmBytes)
        {
            lock (_lock)
            {
                int frameBytes = _spec.BytesPerFrame;
                int alignedLength = pcmBytes.Length - (pcmBytes.Length % frameBytes);
                if (alignedLength <= 0) return;

                int offset = 0;
                while (offset < alignedLength)
                {
                    int spaceToEnd = _buffer.Length - _writePos;
                    int toCopy = Math.Min(alignedLength - offset, spaceToEnd);
                    pcmBytes.Slice(offset, toCopy).CopyTo(_buffer.AsSpan(_writePos, toCopy));

                    UpdatePeaksUnsafe(pcmBytes.Slice(offset, toCopy), _spec.BitsPerSample);

                    _writePos += toCopy;
                    if (_writePos >= _buffer.Length)
                    {
                        _writePos = 0;
                    }
                    _totalBytesWritten += toCopy;
                    offset += toCopy;
                }
            }
        }

        /// <summary>
        /// Float32 サンプル列をソフトニー・ピークリミッター＋TPDF ディザ（16bit 時）で高精度 PCM 変換し書き込む。
        /// -1.0 dBFS までは 1:1 の無着色パススルーを維持し、ピーク超過時のみ滑らかにリミットする。
        /// </summary>
        public void WriteStereoFloatSoftClipped(ReadOnlySpan<float> interleavedSamples, byte[] scratchPcmBuffer)
        {
            AudioQualitySpec spec;
            lock (_lock) { spec = _spec; }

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
                int validPeaks = (int)Math.Min(_totalPeaksWritten, _peakBuckets.Length);
                var result = new float[validPeaks];

                if (validPeaks > 0)
                {
                    int startIdx = _totalPeaksWritten >= _peakBuckets.Length ? _peakWritePos : 0;
                    int firstPart = Math.Min(validPeaks, _peakBuckets.Length - startIdx);
                    Array.Copy(_peakBuckets, startIdx, result, 0, firstPart);
                    int remaining = validPeaks - firstPart;
                    if (remaining > 0)
                    {
                        Array.Copy(_peakBuckets, 0, result, firstPart, remaining);
                    }
                }

                long validBytes = Math.Min(_totalBytesWritten, _buffer.Length);
                return new AudioWaveformSnapshot(
                    result,
                    TimeSpan.FromSeconds((double)validBytes / _spec.BytesPerSecond),
                    TimeSpan.FromSeconds(_capacitySeconds),
                    DateTimeOffset.UtcNow);
            }
        }

        public AudioClipSnapshot ExtractRange(TimeSpan startFromOldest, TimeSpan endFromOldest, AudioCaptureSource source)
        {
            lock (_lock)
            {
                int frameBytes = _spec.BytesPerFrame;
                long validBytes = Math.Min(_totalBytesWritten, _buffer.Length);
                if (validBytes < frameBytes)
                {
                    return new AudioClipSnapshot(Array.Empty<byte>(), _spec.SampleRate, _spec.Channels, _spec.BitsPerSample, DateTimeOffset.UtcNow, source, _spec.Preset);
                }

                long startByte = AlignToFrame((long)Math.Round(Math.Max(0.0, startFromOldest.TotalSeconds) * _spec.BytesPerSecond), frameBytes);
                long endByte = AlignToFrame((long)Math.Round(Math.Max(0.0, endFromOldest.TotalSeconds) * _spec.BytesPerSecond), frameBytes);

                startByte = Math.Clamp(startByte, 0, validBytes);
                endByte = Math.Clamp(endByte, startByte, validBytes);

                int length = (int)(endByte - startByte);
                if (length < frameBytes)
                {
                    return new AudioClipSnapshot(Array.Empty<byte>(), _spec.SampleRate, _spec.Channels, _spec.BitsPerSample, DateTimeOffset.UtcNow, source, _spec.Preset);
                }

                var output = new byte[length];
                int oldestPos = _totalBytesWritten >= _buffer.Length ? _writePos : 0;
                int readPos = (int)((oldestPos + startByte) % _buffer.Length);

                int firstPart = Math.Min(length, _buffer.Length - readPos);
                Buffer.BlockCopy(_buffer, readPos, output, 0, firstPart);
                int remaining = length - firstPart;
                if (remaining > 0)
                {
                    Buffer.BlockCopy(_buffer, 0, output, firstPart, remaining);
                }

                return new AudioClipSnapshot(output, _spec.SampleRate, _spec.Channels, _spec.BitsPerSample, DateTimeOffset.UtcNow, source, _spec.Preset);
            }
        }

        public AudioClipSnapshot ExtractTail(TimeSpan duration, AudioCaptureSource source)
        {
            lock (_lock)
            {
                long validBytes = Math.Min(_totalBytesWritten, _buffer.Length);
                double totalSec = (double)validBytes / _spec.BytesPerSecond;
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

                long oldest = Math.Max(0, _totalBytesWritten - _buffer.Length);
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

                int readPos = (int)(absBytePos % _buffer.Length);
                int firstPart = Math.Min(toRead, _buffer.Length - readPos);
                Buffer.BlockCopy(_buffer, readPos, dest, offset, firstPart);
                int remaining = toRead - firstPart;
                if (remaining > 0)
                {
                    Buffer.BlockCopy(_buffer, 0, dest, offset + firstPart, remaining);
                }
                return toRead;
            }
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

            _peakBuckets[_peakWritePos] = visualLevel;
            _peakWritePos++;
            if (_peakWritePos >= _peakBuckets.Length)
            {
                _peakWritePos = 0;
            }
            _totalPeaksWritten++;
            _currentBucketBytes = 0;
            _currentBucketSumSq = 0.0;
            _currentBucketSamples = 0;
            _currentBucketPeak = 0.0f;
        }

        private void ResetStateUnsafe()
        {
            _writePos = 0;
            _totalBytesWritten = 0;
            _currentBucketBytes = 0;
            _currentBucketSumSq = 0.0;
            _currentBucketSamples = 0;
            _currentBucketPeak = 0.0f;
            _peakWritePos = 0;
            _totalPeaksWritten = 0;
        }

        private static long AlignToFrame(long bytes, int frameBytes)
        {
            return bytes - (bytes % frameBytes);
        }
    }
}
