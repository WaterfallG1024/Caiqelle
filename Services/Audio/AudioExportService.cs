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
                    WriteWav(clip.PcmBytes, waveFormat, fallbackPath, cancellationToken, progress);
                    progress?.Report(1.0);
                    return new AudioExportResult(true, fallbackPath, AudioExportFormat.Wav, true, "指定形式への変換に失敗したため、WAV形式で保存しました。");
                }
            }
            catch (OperationCanceledException)
            {
                TryDeletePartialFile(outputPath);
                return new AudioExportResult(false, outputPath, format, false, "書き出しがキャンセルされました。");
            }
            catch (Exception ex)
            {
                TryDeletePartialFile(outputPath);
                System.Diagnostics.Debug.WriteLine($"[AudioExportService] Export failed: {ex.Message}");
                return new AudioExportResult(false, outputPath, format, false, "音声ファイルの保存に失敗しました。");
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
                if (_mfInitialized) return;
                MediaFoundationApi.Startup();
                _mfInitialized = true;
            }
        }

        public void Dispose()
        {
            lock (_mfLock)
            {
                if (_disposed) return;
                _disposed = true;
                if (_mfInitialized)
                {
                    try
                    {
                        MediaFoundationApi.Shutdown();
                    }
                    catch { }
                    _mfInitialized = false;
                }
            }
        }
    }
}
