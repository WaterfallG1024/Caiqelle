using System;
using System.IO;
using Caiqelle.Services;
using Caiqelle.Services.Audio;
using Xunit;

namespace Caiqelle.Tests
{
    public class AudioRingBufferTests
    {
        [Fact]
        public void WriteAndExtractTail_ReturnsExactDurationAndBytes()
        {
            var ring = new AudioRingBuffer(capacitySeconds: 10);

            // 2秒分の定数サンプル (値 = 1000) を書き込む
            int twoSecBytes = AudioRingBuffer.BytesPerSecond * 2;
            var data = CreateConstantPcm16(twoSecBytes, 1000);
            ring.WritePcm16(data);

            Assert.Equal(2.0, ring.BufferedDuration.TotalSeconds, precision: 3);

            var tail = ring.ExtractTail(TimeSpan.FromSeconds(1), AudioCaptureSource.SystemOnly);
            Assert.Equal(AudioRingBuffer.BytesPerSecond, tail.PcmBytes.Length);
            Assert.Equal(1.0, tail.Duration.TotalSeconds, precision: 3);
            short firstSample = (short)(tail.PcmBytes[0] | (tail.PcmBytes[1] << 8));
            Assert.Equal((short)1000, firstSample);
        }

        [Fact]
        public void CircularWrapAround_PreservesChronologicalOrderAndPeaks()
        {
            // 最小容量 10秒のリングバッファに 12秒分を書き込みラップアラウンドさせる
            var ring = new AudioRingBuffer(capacitySeconds: 10);

            var quiet4Sec = CreateConstantPcm16(AudioRingBuffer.BytesPerSecond * 4, 500);
            var mid4Sec = CreateConstantPcm16(AudioRingBuffer.BytesPerSecond * 4, 8000);
            var loud4Sec = CreateConstantPcm16(AudioRingBuffer.BytesPerSecond * 4, 24000);

            ring.WritePcm16(quiet4Sec);
            ring.WritePcm16(mid4Sec);
            ring.WritePcm16(loud4Sec);

            // 保持時間は 10秒上限に収まる（残り構成: quiet 2秒 + mid 4秒 + loud 4秒）
            Assert.Equal(10.0, ring.BufferedDuration.TotalSeconds, precision: 3);

            var full = ring.ExtractRange(TimeSpan.Zero, TimeSpan.FromSeconds(10), AudioCaptureSource.Both);
            Assert.Equal(AudioRingBuffer.BytesPerSecond * 10, full.PcmBytes.Length);

            short oldestSample = (short)(full.PcmBytes[0] | (full.PcmBytes[1] << 8));
            int lastOffset = full.PcmBytes.Length - 2;
            short newestSample = (short)(full.PcmBytes[lastOffset] | (full.PcmBytes[lastOffset + 1] << 8));

            Assert.Equal((short)500, oldestSample);
            Assert.Equal((short)24000, newestSample);

            var waveform = ring.GetWaveformSnapshot();
            Assert.Equal(100, waveform.Peaks.Length); // 10秒 × 10バケット/秒
            Assert.True(waveform.Peaks[0] < waveform.Peaks[^1]);
        }

        [Fact]
        public void WriteStereoFloatSoftClipped_PreventsOverflowOnHotMix()
        {
            var ring = new AudioRingBuffer(capacitySeconds: 10);
            var hotMix = new float[4800]; // 50ms 分
            for (int i = 0; i < hotMix.Length; i++)
            {
                hotMix[i] = (i % 2 == 0) ? 2.5f : -2.5f;
            }
            var scratch = new byte[hotMix.Length * 2];

            ring.WriteStereoFloatSoftClipped(hotMix, scratch);
            var clip = ring.ExtractTail(TimeSpan.FromMilliseconds(50), AudioCaptureSource.Both);

            Assert.Equal(hotMix.Length * 2, clip.PcmBytes.Length);
            short posSample = (short)(clip.PcmBytes[0] | (clip.PcmBytes[1] << 8));
            short negSample = (short)(clip.PcmBytes[2] | (clip.PcmBytes[3] << 8));
            Assert.True(posSample > 28000 && posSample <= short.MaxValue);
            Assert.True(negSample < -28000 && negSample >= short.MinValue);
        }

        [Fact]
        public void AudioClipSnapshot_To16kHzMonoFloat_DownsamplesExactlyThreeToOne()
        {
            // 48kHz / 16bit / Stereo の 1秒分 → 16kHz Mono では厳密に 16,000 サンプルになる
            var pcm = CreateConstantPcm16(AudioRingBuffer.BytesPerSecond, 16384);
            var clip = new AudioClipSnapshot(pcm, 48000, 2, 16, DateTimeOffset.UtcNow, AudioCaptureSource.Both);

            float[] mono16k = clip.To16kHzMonoFloat();
            Assert.Equal(16000, mono16k.Length);
            Assert.InRange(mono16k[0], 0.49f, 0.51f);
            Assert.InRange(mono16k[^1], 0.49f, 0.51f);

            byte[] pcm16k = clip.To16kHzMonoPcmBytes();
            Assert.Equal(32000, pcm16k.Length);
        }

        [Fact]
        public void SettingsManager_AudioRewindDefaultsAndPersistence()
        {
            string tempDir = Path.Combine(Path.GetTempPath(), "Caiqelle_AudioSettingsTest_" + Guid.NewGuid().ToString("N"));
            try
            {
                var mgr1 = new SettingsManager(tempDir);
                Assert.False(mgr1.IsAudioRewindEnabled);
                Assert.Equal(300, mgr1.AudioRewindDurationSeconds);
                Assert.Equal(AudioCaptureSource.SystemOnly, mgr1.AudioRewindSource);
                Assert.Equal(AudioExportFormat.Mp3, mgr1.AudioRewindExportFormat);
                Assert.Equal(AudioQualityPreset.Medium, mgr1.AudioRewindQuality);

                mgr1.IsAudioRewindEnabled = true;
                mgr1.AudioRewindDurationSeconds = 1800; // 30分
                mgr1.AudioRewindSource = AudioCaptureSource.Both;
                mgr1.AudioRewindExportFormat = AudioExportFormat.M4a;
                mgr1.AudioRewindQuality = AudioQualityPreset.Ultra;
                mgr1.SaveSettings();

                var mgr2 = new SettingsManager(tempDir);
                Assert.True(mgr2.IsAudioRewindEnabled);
                Assert.Equal(1800, mgr2.AudioRewindDurationSeconds);
                Assert.Equal(AudioCaptureSource.Both, mgr2.AudioRewindSource);
                Assert.Equal(AudioExportFormat.M4a, mgr2.AudioRewindExportFormat);
                Assert.Equal(AudioQualityPreset.Ultra, mgr2.AudioRewindQuality);
            }
            finally
            {
                try { Directory.Delete(tempDir, true); } catch { }
            }
        }

        [Fact]
        public void UltraQuality24Bit_WritesAndConvertsTo16kHzMonoAccurately()
        {
            var ring = new AudioRingBuffer(capacitySeconds: 10, preset: AudioQualityPreset.Ultra);
            Assert.Equal(24, ring.QualitySpec.BitsPerSample);
            Assert.Equal(48000, ring.QualitySpec.SampleRate);

            // 0.1秒分の 48kHz Stereo float (値 0.5f) を 24bit PCM へ書き込み
            int floatCount = 4800 * 2;
            var floats = new float[floatCount];
            Array.Fill(floats, 0.5f);
            var scratch = new byte[floatCount * 3];

            ring.WriteStereoFloatSoftClipped(floats, scratch);
            var clip = ring.ExtractTail(TimeSpan.FromMilliseconds(100), AudioCaptureSource.SystemOnly);
            Assert.Equal(24, clip.BitsPerSample);
            Assert.Equal(floatCount * 3, clip.PcmBytes.Length);

            float[] mono16k = clip.To16kHzMonoFloat();
            Assert.Equal(1600, mono16k.Length);
            Assert.InRange(mono16k[0], 0.49f, 0.51f);
        }

        [Fact]
        public void Resize_PreservesExistingRecordingWithoutResetting()
        {
            var ring = new AudioRingBuffer(capacitySeconds: 15, preset: AudioQualityPreset.High);

            // 12秒分（前半 6秒 = 1000、後半 6秒 = 9000）を書き込む
            ring.WritePcm16(CreateConstantPcm16(AudioRingBuffer.BytesPerSecond * 6, 1000));
            ring.WritePcm16(CreateConstantPcm16(AudioRingBuffer.BytesPerSecond * 6, 9000));
            Assert.Equal(12.0, ring.BufferedDuration.TotalSeconds, precision: 3);

            // 時間を延長（15秒 → 30秒）しても録音データはそのまま保持される
            ring.Resize(30);
            Assert.Equal(30, ring.CapacitySeconds);
            Assert.Equal(12.0, ring.BufferedDuration.TotalSeconds, precision: 3);

            // 時間を短縮（30秒 → 10秒）すると古い 2秒分だけが切り捨てられ、直近 10秒は保持される
            ring.Resize(10);
            Assert.Equal(10, ring.CapacitySeconds);
            Assert.Equal(10.0, ring.BufferedDuration.TotalSeconds, precision: 3);

            var full = ring.ExtractRange(TimeSpan.Zero, TimeSpan.FromSeconds(10), AudioCaptureSource.SystemOnly);
            Assert.Equal(AudioRingBuffer.BytesPerSecond * 10, full.PcmBytes.Length);
            short oldestSample = (short)(full.PcmBytes[0] | (full.PcmBytes[1] << 8));
            short newestSample = (short)(full.PcmBytes[^2] | (full.PcmBytes[^1] << 8));
            Assert.Equal((short)1000, oldestSample);
            Assert.Equal((short)9000, newestSample);
        }

        [Fact]
        public void AudioTranscriptionResult_FormatsPlainTimestampedAndSrtAccurately()
        {
            var segments = new[]
            {
                new AudioTranscriptSegment(TimeSpan.FromSeconds(1.25), TimeSpan.FromSeconds(4.5), "こんにちは"),
                new AudioTranscriptSegment(TimeSpan.FromSeconds(65.0), TimeSpan.FromSeconds(70.2), "テストです")
            };
            var result = new AudioTranscriptionResult("こんにちは\nテストです", segments, "ja");

            Assert.Equal($"こんにちは{Environment.NewLine}テストです", result.FormatPlainText());
            Assert.Equal($"[00:01 - 00:04] こんにちは{Environment.NewLine}[01:05 - 01:10] テストです", result.FormatTimestampedText());

            string srt = result.FormatSrt();
            Assert.Contains("00:00:01,250 --> 00:00:04,500", srt);
            Assert.Contains("00:01:05,000 --> 00:01:10,200", srt);
            Assert.Contains("テストです", srt);
        }

        [Fact]
        public void WhisperModelManager_PathAndDeleteBehavior()
        {
            string tempDir = Path.Combine(Path.GetTempPath(), "Caiqelle_WhisperModelTest_" + Guid.NewGuid().ToString("N"));
            try
            {
                var mgr = new WhisperModelManager(tempDir);
                Assert.False(mgr.IsModelDownloaded);
                Assert.Equal(0, mgr.GetDownloadedModelSizeBytes());
                Assert.EndsWith(WhisperModelManager.ModelFileName, mgr.ModelFilePath);

                Directory.CreateDirectory(tempDir);
                File.WriteAllBytes(mgr.ModelFilePath, new byte[1024]); // 50MB 未満の破損ファイルは未ダウンロード扱い
                Assert.False(mgr.IsModelDownloaded);
                Assert.True(mgr.DeleteModel());
                Assert.False(File.Exists(mgr.ModelFilePath));
            }
            finally
            {
                try { Directory.Delete(tempDir, true); } catch { }
            }
        }

        [Fact]
        public void SettingsManager_AudioTranscriptionLanguagePersistence()
        {
            string tempDir = Path.Combine(Path.GetTempPath(), "Caiqelle_TransLangTest_" + Guid.NewGuid().ToString("N"));
            try
            {
                var mgr1 = new SettingsManager(tempDir);
                Assert.Equal(AudioTranscriptionLanguage.Japanese, mgr1.AudioTranscriptionLanguage);
                mgr1.AudioTranscriptionLanguage = AudioTranscriptionLanguage.Auto;
                mgr1.SaveSettings();

                var mgr2 = new SettingsManager(tempDir);
                Assert.Equal(AudioTranscriptionLanguage.Auto, mgr2.AudioTranscriptionLanguage);
            }
            finally
            {
                try { Directory.Delete(tempDir, true); } catch { }
            }
        }

        private static byte[] CreateConstantPcm16(int byteLength, short value)
        {
            var buf = new byte[byteLength];
            byte lo = (byte)(value & 0xFF);
            byte hi = (byte)((value >> 8) & 0xFF);
            for (int i = 0; i + 1 < buf.Length; i += 2)
            {
                buf[i] = lo;
                buf[i + 1] = hi;
            }
            return buf;
        }
    }
}
