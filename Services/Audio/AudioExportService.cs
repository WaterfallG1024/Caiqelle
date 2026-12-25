using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using NAudio.MediaFoundation;
using NAudio.Wave;

namespace Caiqelle.Services.Audio
{
    /// <summary>
    /// 音声書き出し結果
    /// </summary>
    public sealed record AudioExportResult(
        bool Success,
        string OutputPath,
        AudioExportFormat ActualFormat,
        bool FellBackToWav,
        string? ErrorMessage = null);

    /// <summary>
    /// AudioClipSnapshot を M4A / MP3 / WAV へ書き出すサービス。
    /// M4A・MP3 は Windows 標準の Media Foundation エンコーダーを使用し、追加バイナリ不要で動作する。
    /// </summary>
    public sealed class AudioExportService : IDisposable
    {
        private readonly object _mfLock = new();
        private bool _mfInitialized;
        private bool _disposed;

        /// <summary>
        /// 指定形式で音声クリップをファイルへ書き出す。
        /// Media Foundation コーデックが利用不可の場合は WAV へ安全にフォールバックする。
        /// </summary>
        public Task<AudioExportResult> ExportAsync(
            AudioClipSnapshot clip,
            string outputPath,
            AudioExportFormat format,
            CancellationToken cancellationToken = default,
            IProgress<double>? progress = null)
        {
            return Task.Run(() => ExportInternal(clip, outputPath, format, cancellationToken, progress), cancellationToken);
        }

        /// <summary>
        /// チャンク列を単一 byte[] に結合せずストリーム経由で直接ファイルへ書き出す（長時間録音・自動分割保存用）。
        /// </summary>
        public Task<AudioExportResult> ExportChunkedAsync(
            AudioChunkedSnapshot snapshot,
            string outputPath,
            AudioExportFormat format,
            CancellationToken cancellationToken = default,
            IProgress<double>? progress = null)
        {
            return Task.Run(() => ExportChunkedInternal(snapshot, outputPath, format, cancellationToken, progress), cancellationToken);
        }

        private AudioExportResult ExportChunkedInternal(
            AudioChunkedSnapshot snapshot,
            string outputPath,
            AudioExportFormat format,
            CancellationToken cancellationToken,
            IProgress<double>? progress)
        {
            if (snapshot == null || snapshot.ValidBytes <= 0 || snapshot.Chunks.Count == 0)
            {
                return new AudioExportResult(false, outputPath, format, false, "書き出す音声データがありません。");
            }

            if (string.IsNullOrWhiteSpace(outputPath))
            {
                return new AudioExportResult(false, outputPath, format, false, "保存先パスが無効です。");
            }

            string activeOutputPath = outputPath;
            EnterExport();
            try
            {
                string? dir = Path.GetDirectoryName(outputPath);
                if (!string.IsNullOrEmpty(dir))
                {
                    Directory.CreateDirectory(dir);
                }

                cancellationToken.ThrowIfCancellationRequested();
                progress?.Report(0.0);

                var waveFormat = new WaveFormat(snapshot.SampleRate, snapshot.BitsPerSample, snapshot.Channels);

                if (format == AudioExportFormat.Wav)
                {
                    WriteChunkedWav(snapshot, waveFormat, outputPath, cancellationToken, progress);
                    progress?.Report(1.0);
                    return new AudioExportResult(true, outputPath, AudioExportFormat.Wav, false);
                }

                try
                {
                    EnsureMediaFoundationStarted();
                    int bitrate = AudioQualitySpec.FromPreset(snapshot.QualityPreset).ExportBitrateBps;

                    IWaveProvider sourceProvider = new ChunkedPcmWaveProvider(snapshot, waveFormat);
                    long encoderTotalBytes = snapshot.ValidBytes;
                    if (snapshot.BitsPerSample == 24)
                    {
                        // 24bit → 16bit をストリーム単位で逐次変換し、全量配列コピーによるメモリ倍増を防ぐ
                        sourceProvider = new Pcm24To16StreamWaveProvider(sourceProvider);
                        encoderTotalBytes = (snapshot.ValidBytes / 3) * 2;
                    }

                    var progressProvider = new ProgressReportingWaveProvider(sourceProvider, encoderTotalBytes, progress, cancellationToken);

                    if (format == AudioExportFormat.M4a)
                    {
                        int aacBitrate = Math.Min(bitrate, 192000);
                        MediaFoundationEncoder.EncodeToAac(progressProvider, outputPath, aacBitrate);
                        cancellationToken.ThrowIfCancellationRequested();
                        progress?.Report(1.0);
                        return new AudioExportResult(true, outputPath, AudioExportFormat.M4a, false);
                    }
                    else
                    {
                        MediaFoundationEncoder.EncodeToMp3(progressProvider, outputPath, bitrate);
                        cancellationToken.ThrowIfCancellationRequested();
                        progress?.Report(1.0);
                        return new AudioExportResult(true, outputPath, AudioExportFormat.Mp3, false);
                    }
                }
                catch (OperationCanceledException)
                {
                    TryDeletePartialFile(outputPath);
                    throw;
                }
                catch (Exception mfEx)
                {
                    if (cancellationToken.IsCancellationRequested)
                    {
                        TryDeletePartialFile(outputPath);
                        throw new OperationCanceledException(cancellationToken);
                    }

                    System.Diagnostics.Debug.WriteLine($"[AudioExportService] MediaFoundation chunked encode failed ({format}), falling back to WAV: {mfEx.Message}");
                    TryDeletePartialFile(outputPath);
                    string fallbackPath = Path.ChangeExtension(outputPath, ".wav");
                    activeOutputPath = fallbackPath;
                    WriteChunkedWav(snapshot, waveFormat, fallbackPath, cancellationToken, progress);
                    progress?.Report(1.0);
                    return new AudioExportResult(true, fallbackPath, AudioExportFormat.Wav, true, "指定形式への変換に失敗したため、WAV形式で保存しました。");
                }
            }
            catch (OperationCanceledException)
            {
                TryDeletePartialFile(outputPath);
                if (!string.Equals(activeOutputPath, outputPath, StringComparison.OrdinalIgnoreCase))
                {
                    TryDeletePartialFile(activeOutputPath);
                }
                return new AudioExportResult(false, activeOutputPath, format, false, "書き出しがキャンセルされました。");
            }
            catch (Exception ex)
            {
                TryDeletePartialFile(outputPath);
                if (!string.Equals(activeOutputPath, outputPath, StringComparison.OrdinalIgnoreCase))
                {
                    TryDeletePartialFile(activeOutputPath);
                }
                System.Diagnostics.Debug.WriteLine($"[AudioExportService] ExportChunked failed: {ex.Message}");
                return new AudioExportResult(false, activeOutputPath, format, false, "音声ファイルの保存に失敗しました。");
            }
            finally
            {
                ExitExport();
            }
        }

        private AudioExportResult ExportInternal(
            AudioClipSnapshot clip,
            string outputPath,
            AudioExportFormat format,
            CancellationToken cancellationToken,
            IProgress<double>? progress)
        {
            if (clip == null || clip.PcmBytes.Length == 0)
            {
                return new AudioExportResult(false, outputPath, format, false, "書き出す音声データがありません。");
            }

            if (string.IsNullOrWhiteSpace(outputPath))
            {
                return new AudioExportResult(false, outputPath, format, false, "保存先パスが無効です。");
            }

            string activeOutputPath = outputPath;
            EnterExport();
            try
            {
                string? dir = Path.GetDirectoryName(outputPath);
                if (!string.IsNullOrEmpty(dir))
                {
                    Directory.CreateDirectory(dir);
                }

                cancellationToken.ThrowIfCancellationRequested();
                progress?.Report(0.0);

                var waveFormat = new WaveFormat(clip.SampleRate, clip.BitsPerSample, clip.Channels);

                if (format == AudioExportFormat.Wav)
                {
                    WriteWav(clip.PcmBytes, waveFormat, outputPath, cancellationToken, progress);
                    progress?.Report(1.0);
                    return new AudioExportResult(true, outputPath, AudioExportFormat.Wav, false);
                }

                // M4A / MP3 は Windows Media Foundation で音質プリセットに応じたビットレートでエンコード
                try
                {
                    EnsureMediaFoundationStarted();
                    int bitrate = AudioQualitySpec.FromPreset(clip.QualityPreset).ExportBitrateBps;

                    // Media Foundation の MP3/AAC エンコーダーは 16bit PCM 入力を要求するため、24bit 時は高精度に 16bit 化して渡す
                    byte[] encoderPcm = clip.BitsPerSample == 24
                        ? Convert24BitTo16BitPcm(clip.PcmBytes)
                        : clip.PcmBytes;
                    cancellationToken.ThrowIfCancellationRequested();

                    var encoderFormat = new WaveFormat(clip.SampleRate, 16, clip.Channels);

                    using var rawStream = new RawSourceWaveStream(new MemoryStream(encoderPcm, writable: false), encoderFormat);
                    var progressProvider = new ProgressReportingWaveProvider(rawStream, encoderPcm.Length, progress, cancellationToken);

                    if (format == AudioExportFormat.M4a)
                    {
                        // Windows Media Foundation の AAC エンコーダーは上限 192kbps の環境があるため安全にクランプ
                        int aacBitrate = Math.Min(bitrate, 192000);
                        MediaFoundationEncoder.EncodeToAac(progressProvider, outputPath, aacBitrate);
                        cancellationToken.ThrowIfCancellationRequested();
                        progress?.Report(1.0);
                        return new AudioExportResult(true, outputPath, AudioExportFormat.M4a, false);
                    }
                    else
                    {
                        MediaFoundationEncoder.EncodeToMp3(progressProvider, outputPath, bitrate);
                        cancellationToken.ThrowIfCancellationRequested();
                        progress?.Report(1.0);
                        return new AudioExportResult(true, outputPath, AudioExportFormat.Mp3, false);
                    }
                }
                catch (OperationCanceledException)
                {
                    TryDeletePartialFile(outputPath);
                    throw;
                }
                catch (Exception mfEx)
                {
                    if (cancellationToken.IsCancellationRequested)
                    {
                        TryDeletePartialFile(outputPath);
                        throw new OperationCanceledException(cancellationToken);
                    }

                    // Windows N エディション等でコーデック不在の場合は WAV へフォールバック
                    System.Diagnostics.Debug.WriteLine($"[AudioExportService] MediaFoundation encode failed ({format}), falling back to WAV: {mfEx.Message}");
                    TryDeletePartialFile(outputPath);
                    string fallbackPath = Path.ChangeExtension(outputPath, ".wav");
                    activeOutputPath = fallbackPath;
                    WriteWav(clip.PcmBytes, waveFormat, fallbackPath, cancellationToken, progress);
                    progress?.Report(1.0);
                    return new AudioExportResult(true, fallbackPath, AudioExportFormat.Wav, true, "指定形式への変換に失敗したため、WAV形式で保存しました。");
                }
            }
            catch (OperationCanceledException)
            {
                TryDeletePartialFile(outputPath);
                if (!string.Equals(activeOutputPath, outputPath, StringComparison.OrdinalIgnoreCase))
                {
                    TryDeletePartialFile(activeOutputPath);
                }
                return new AudioExportResult(false, activeOutputPath, format, false, "書き出しがキャンセルされました。");
            }
            catch (Exception ex)
            {
                TryDeletePartialFile(outputPath);
                if (!string.Equals(activeOutputPath, outputPath, StringComparison.OrdinalIgnoreCase))
                {
                    TryDeletePartialFile(activeOutputPath);
                }
                System.Diagnostics.Debug.WriteLine($"[AudioExportService] Export failed: {ex.Message}");
                return new AudioExportResult(false, activeOutputPath, format, false, "音声ファイルの保存に失敗しました。");
            }
            finally
            {
                ExitExport();
            }
        }

        private static void TryDeletePartialFile(string path)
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

        private sealed class ChunkedPcmWaveProvider : IWaveProvider
        {
            private readonly System.Collections.Generic.IReadOnlyList<byte[]> _chunks;
            private readonly int _chunkSizeBytes;
            private readonly long _totalValidBytes;
            private long _position;

            public WaveFormat WaveFormat { get; }

            public ChunkedPcmWaveProvider(AudioChunkedSnapshot snapshot, WaveFormat waveFormat)
            {
                _chunks = snapshot.Chunks;
                _chunkSizeBytes = snapshot.ChunkSizeBytes;
                _totalValidBytes = snapshot.ValidBytes;
                WaveFormat = waveFormat;
            }

            public int Read(byte[] buffer, int offset, int count)
            {
                return Read(buffer.AsSpan(offset, count));
            }

            public int Read(Span<byte> buffer)
            {
                if (_position >= _totalValidBytes || buffer.Length == 0) return 0;

                int totalRead = 0;
                int maxToRead = (int)Math.Min(buffer.Length, _totalValidBytes - _position);
                while (totalRead < maxToRead)
                {
                    int chunkIdx = (int)(_position / _chunkSizeBytes);
                    int inChunkOffset = (int)(_position % _chunkSizeBytes);
                    if (chunkIdx < 0 || chunkIdx >= _chunks.Count) break;

                    byte[] chunk = _chunks[chunkIdx];
                    int availInChunk = Math.Min(chunk.Length, _chunkSizeBytes) - inChunkOffset;
                    if (availInChunk <= 0) break;

                    int toCopy = Math.Min(maxToRead - totalRead, availInChunk);
                    chunk.AsSpan(inChunkOffset, toCopy).CopyTo(buffer.Slice(totalRead, toCopy));
                    _position += toCopy;
                    totalRead += toCopy;
                }

                return totalRead;
            }
        }

        private sealed class Pcm24To16StreamWaveProvider : IWaveProvider
        {
            private readonly IWaveProvider _source24;
            private byte[] _scratch24 = Array.Empty<byte>();

            public WaveFormat WaveFormat { get; }

            public Pcm24To16StreamWaveProvider(IWaveProvider source24)
            {
                _source24 = source24;
                WaveFormat = new WaveFormat(source24.WaveFormat.SampleRate, 16, source24.WaveFormat.Channels);
            }

            public int Read(byte[] buffer, int offset, int count)
            {
                return Read(buffer.AsSpan(offset, count));
            }

            public int Read(Span<byte> buffer)
            {
                int frameBytes16 = WaveFormat.Channels * 2;
                int alignedOutBytes = buffer.Length - (buffer.Length % frameBytes16);
                if (alignedOutBytes <= 0) return 0;

                int sampleCount = alignedOutBytes / 2;
                int requiredInBytes = sampleCount * 3;
                if (_scratch24.Length < requiredInBytes)
                {
                    _scratch24 = new byte[requiredInBytes];
                }

                int readIn = _source24.Read(_scratch24.AsSpan(0, requiredInBytes));
                int readSamples = readIn / 3;
                for (int i = 0; i < readSamples; i++)
                {
                    int s24 = _scratch24[i * 3] | (_scratch24[i * 3 + 1] << 8) | ((sbyte)_scratch24[i * 3 + 2] << 16);
                    int rounded = Math.Clamp((s24 + 128) >> 8, short.MinValue, short.MaxValue);
                    buffer[i * 2] = (byte)(rounded & 0xFF);
                    buffer[i * 2 + 1] = (byte)((rounded >> 8) & 0xFF);
                }

                return readSamples * 2;
            }
        }

        private static void WriteChunkedWav(
            AudioChunkedSnapshot snapshot,
            WaveFormat waveFormat,
            string outputPath,
            CancellationToken cancellationToken,
            IProgress<double>? progress)
        {
            using var writer = new WaveFileWriter(outputPath, waveFormat);
            long remaining = snapshot.ValidBytes;
            long written = 0;
            long total = Math.Max(1, snapshot.ValidBytes);
            int lastPct = -1;

            for (int i = 0; i < snapshot.Chunks.Count && remaining > 0; i++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                byte[] chunk = snapshot.Chunks[i];
                int toWrite = (int)Math.Min(remaining, Math.Min(chunk.Length, snapshot.ChunkSizeBytes));
                if (toWrite <= 0) break;

                writer.Write(chunk, 0, toWrite);
                remaining -= toWrite;
                written += toWrite;

                if (progress != null)
                {
                    double ratio = Math.Clamp((double)written / total, 0.0, 0.99);
                    int pct = (int)(ratio * 100.0);
                    if (pct != lastPct)
                    {
                        lastPct = pct;
                        progress.Report(ratio);
                    }
                }
            }
            writer.Flush();
        }

        private sealed class ProgressReportingWaveProvider : IWaveProvider
        {
            private readonly IWaveProvider _source;
            private readonly long _totalBytes;
            private readonly IProgress<double>? _progress;
            private readonly CancellationToken _cancellationToken;
            private long _bytesRead;
            private int _lastReportedPercent = -1;

            public ProgressReportingWaveProvider(IWaveProvider source, long totalBytes, IProgress<double>? progress, CancellationToken cancellationToken)
            {
                _source = source;
                _totalBytes = Math.Max(1, totalBytes);
                _progress = progress;
                _cancellationToken = cancellationToken;
            }

            public WaveFormat WaveFormat => _source.WaveFormat;

            public int Read(byte[] buffer, int offset, int count)
            {
                return Read(buffer.AsSpan(offset, count));
            }

            public int Read(Span<byte> buffer)
            {
                _cancellationToken.ThrowIfCancellationRequested();
                int read = _source.Read(buffer);
                ReportBytesRead(read);
                return read;
            }

            private void ReportBytesRead(int read)
            {
                if (read > 0)
                {
                    _bytesRead += read;
                    if (_progress != null)
                    {
                        double ratio = Math.Clamp((double)_bytesRead / _totalBytes, 0.0, 0.99);
                        int pct = (int)(ratio * 100.0);
                        if (pct != _lastReportedPercent)
                        {
                            _lastReportedPercent = pct;
                            _progress.Report(ratio);
                        }
                    }
                }
            }
        }

        private static byte[] Convert24BitTo16BitPcm(byte[] pcm24)
        {
            int samples = pcm24.Length / 3;
            var pcm16 = new byte[samples * 2];
            for (int i = 0; i < samples; i++)
            {
                // リトルエンディアン 24bit の上位 16bit（丸め付き）を抽出
                int s24 = pcm24[i * 3] | (pcm24[i * 3 + 1] << 8) | ((sbyte)pcm24[i * 3 + 2] << 16);
                int rounded = Math.Clamp((s24 + 128) >> 8, short.MinValue, short.MaxValue);
                pcm16[i * 2] = (byte)(rounded & 0xFF);
                pcm16[i * 2 + 1] = (byte)((rounded >> 8) & 0xFF);
            }
            return pcm16;
        }

        private static void WriteWav(
            byte[] pcmBytes,
            WaveFormat waveFormat,
            string outputPath,
            CancellationToken cancellationToken,
            IProgress<double>? progress)
        {
            using var writer = new WaveFileWriter(outputPath, waveFormat);
            const int chunkSize = 65536;
            int offset = 0;
            int total = Math.Max(1, pcmBytes.Length);
            int lastPct = -1;

            while (offset < pcmBytes.Length)
            {
                cancellationToken.ThrowIfCancellationRequested();
                int count = Math.Min(chunkSize, pcmBytes.Length - offset);
                writer.Write(pcmBytes, offset, count);
                offset += count;
                if (progress != null)
                {
                    double ratio = Math.Clamp((double)offset / total, 0.0, 0.99);
                    int pct = (int)(ratio * 100.0);
                    if (pct != lastPct)
                    {
                        lastPct = pct;
                        progress.Report(ratio);
                    }
                }
            }
            writer.Flush();
        }

        private void EnsureMediaFoundationStarted()
        {
            lock (_mfLock)
            {
                ObjectDisposedException.ThrowIf(_disposed, this);
                if (_mfInitialized) return;
                MediaFoundationApi.Startup();
                _mfInitialized = true;
            }
        }

        private int _activeExportCount;

        private void EnterExport()
        {
            lock (_mfLock)
            {
                ObjectDisposedException.ThrowIf(_disposed, this);
                _activeExportCount++;
            }
        }

        private void ExitExport()
        {
            bool shouldShutdown = false;
            lock (_mfLock)
            {
                if (_activeExportCount > 0) _activeExportCount--;
                if (_disposed && _activeExportCount == 0 && _mfInitialized)
                {
                    shouldShutdown = true;
                    _mfInitialized = false;
                }
            }
            if (shouldShutdown)
            {
                try { MediaFoundationApi.Shutdown(); } catch { }
            }
        }

        public void Dispose()
        {
            bool shouldShutdown = false;
            lock (_mfLock)
            {
                if (_disposed) return;
                _disposed = true;
                if (_activeExportCount == 0 && _mfInitialized)
                {
                    shouldShutdown = true;
                    _mfInitialized = false;
                }
            }
            if (shouldShutdown)
            {
                try
                {
                    MediaFoundationApi.Shutdown();
                }
                catch { }
            }
        }
    }
}
