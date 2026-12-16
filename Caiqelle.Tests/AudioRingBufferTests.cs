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
                Assert.Equal(AudioExportFormat.M4a, mgr1.AudioRewindExportFormat);
                Assert.Equal(AudioQualityPreset.Medium, mgr1.AudioRewindQuality);

                mgr1.IsAudioRewindEnabled = true;
                mgr1.AudioRewindDurationSeconds = 1800; // 30分
                mgr1.AudioRewindSource = AudioCaptureSource.Both;
                mgr1.AudioRewindExportFormat = AudioExportFormat.Mp3;
                mgr1.AudioRewindQuality = AudioQualityPreset.Ultra;
                mgr1.SaveSettings();

                var mgr2 = new SettingsManager(tempDir);
                Assert.True(mgr2.IsAudioRewindEnabled);
                Assert.Equal(1800, mgr2.AudioRewindDurationSeconds);
                Assert.Equal(AudioCaptureSource.Both, mgr2.AudioRewindSource);
                Assert.Equal(AudioExportFormat.Mp3, mgr2.AudioRewindExportFormat);
                Assert.Equal(AudioQualityPreset.Ultra, mgr2.AudioRewindQuality);
            }
            finally
            {
                try { Directory.Delete(tempDir, true); } catch { }
            }
        }

        [Fact]
        public void SettingsManager_MigratesLegacyMp3ToM4aOnceAndPreservesManualMp3Afterward()
        {
            string tempDir = Path.Combine(Path.GetTempPath(), "Caiqelle_AudioFormatMigrateTest_" + Guid.NewGuid().ToString("N"));
            try
            {
                Directory.CreateDirectory(tempDir);
                // 旧バージョン相当の settings.json（Mp3 かつ HasMigratedDefaultAudioFormatToM4a 未設定）を配置
                File.WriteAllText(
                    Path.Combine(tempDir, "settings.json"),
                    "{\"AudioRewindExportFormat\":1}");

                var migrated = new SettingsManager(tempDir);
                Assert.Equal(AudioExportFormat.M4a, migrated.AudioRewindExportFormat);

                // 移行後にユーザーが手動で MP3 を選択した場合は維持される
                migrated.AudioRewindExportFormat = AudioExportFormat.Mp3;
                migrated.SaveSettings();

                var reloaded = new SettingsManager(tempDir);
                Assert.Equal(AudioExportFormat.Mp3, reloaded.AudioRewindExportFormat);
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
        public void SherpaModelManager_PathAndDeleteBehavior()
        {
            string tempDir = Path.Combine(Path.GetTempPath(), "Caiqelle_SherpaModelTest_" + Guid.NewGuid().ToString("N"));
            try
            {
                var mgr = new SherpaModelManager(tempDir);
                Assert.False(mgr.IsModelDownloaded);
                Assert.False(mgr.IsSpeakerModelDownloaded);
                Assert.Equal(0, mgr.GetDownloadedModelSizeBytes());
                Assert.EndsWith(SherpaModelManager.EncoderFileName, mgr.EncoderPath);
                Assert.EndsWith(SherpaModelManager.TokensFileName, mgr.TokensPath);
                Assert.EndsWith(SherpaModelManager.SpeakerModelFileName, mgr.SpeakerModelPath);

                Directory.CreateDirectory(mgr.ModelDirectory);
                File.WriteAllBytes(mgr.EncoderPath, new byte[1024]); // 不完全ファイルは未ダウンロード扱い
                Assert.False(mgr.IsModelDownloaded);
                Assert.True(mgr.DeleteModel());
                Assert.False(Directory.Exists(mgr.ModelDirectory));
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

        [Fact]
        public void AudioTranscriptionPreprocessor_NormalizesQuietAudioSafely()
        {
            // 小音量 (0.02f) の正弦波が -18 dBFS 付近へ適切に増幅されること
            var quiet = new float[16000];
            for (int i = 0; i < quiet.Length; i++)
            {
                quiet[i] = 0.02f * MathF.Sin(2.0f * MathF.PI * 440.0f * i / 16000.0f);
            }
            AudioTranscriptionPreprocessor.NormalizeQuietAudioInPlace(quiet);
            float maxAbs = 0.0f;
            foreach (float s in quiet) maxAbs = Math.Max(maxAbs, MathF.Abs(s));
            Assert.True(maxAbs > 0.10f && maxAbs <= 0.99f);

            // 完全無音に近いノイズ (0.0002f) は増幅されないこと
            var silence = new float[16000];
            Array.Fill(silence, 0.0002f);
            AudioTranscriptionPreprocessor.NormalizeQuietAudioInPlace(silence);
            Assert.InRange(silence[0], 0.00019f, 0.00021f);
        }

        [Fact]
        public void AudioTranscriptionPreprocessor_VadSkipsLongSilenceAndPreservesOffsets()
        {
            // 構成 (計 12秒 @ 16kHz): 0〜2秒 発話 / 2〜8秒 無音(6秒) / 8〜10秒 発話 / 10〜12秒 無音
            const int sr = AudioTranscriptionPreprocessor.WhisperSampleRate;
            var audio = new float[sr * 12];
            for (int i = 0; i < sr * 2; i++)
            {
                audio[i] = 0.25f * MathF.Sin(2.0f * MathF.PI * 300.0f * i / sr);
            }
            for (int i = sr * 8; i < sr * 10; i++)
            {
                audio[i] = 0.25f * MathF.Sin(2.0f * MathF.PI * 300.0f * i / sr);
            }

            var chunks = AudioTranscriptionPreprocessor.ExtractSpeechChunks(audio);
            Assert.Equal(2, chunks.Count);
            Assert.True(chunks[0].Offset.TotalSeconds <= 0.05);
            Assert.InRange(chunks[1].Offset.TotalSeconds, 7.6, 8.1);
            // 長い無音区間がスキップされ、合計サンプル数が大幅に削減されていること
            Assert.True(chunks[0].Samples.Length + chunks[1].Samples.Length < audio.Length * 0.65);
        }

        [Fact]
        public void AudioTranscriptionPreprocessor_IsTailSilent_DetectsSpeechEndAccurately()
        {
            const int sr = AudioTranscriptionPreprocessor.WhisperSampleRate;

            // 前半 1秒発話 + 末尾 1秒無音 → 末尾 0.65秒は無音と判定されること
            var endsSilent = new float[sr * 2];
            for (int i = 0; i < sr; i++)
            {
                endsSilent[i] = 0.25f * MathF.Sin(2.0f * MathF.PI * 300.0f * i / sr);
            }
            Assert.True(AudioTranscriptionPreprocessor.IsTailSilent(endsSilent, 0.65));

            // 全体 2秒発話継続中 → 末尾は無音ではないと判定されること
            var stillSpeaking = new float[sr * 2];
            for (int i = 0; i < sr * 2; i++)
            {
                stillSpeaking[i] = 0.25f * MathF.Sin(2.0f * MathF.PI * 300.0f * i / sr);
            }
            Assert.False(AudioTranscriptionPreprocessor.IsTailSilent(stillSpeaking, 0.65));
        }

        [Fact]
        public void SpeakerSessionTracker_ClustersSimilarAndDistinctEmbeddings()
        {
            var tracker = new SpeakerSessionTracker(similarityThreshold: 0.54f);

            // 話者 A に近い2つの埋め込みベクトル → 同じラベル「話者 1」になること
            string spkA1 = tracker.Identify(new[] { 1.0f, 0.0f, 0.0f, 0.0f }, "話者");
            string spkA2 = tracker.Identify(new[] { 0.95f, 0.2f, 0.0f, 0.0f }, "話者");
            // 直交する話者 B → 別ラベル「話者 2」になること
            string spkB1 = tracker.Identify(new[] { 0.0f, 0.0f, 1.0f, 0.0f }, "話者");
            // 再び話者 A → 既存の「話者 1」に戻ること
            string spkA3 = tracker.Identify(new[] { 0.98f, 0.1f, 0.0f, 0.0f }, "話者");

            Assert.Equal("話者 1", spkA1);
            Assert.Equal("話者 1", spkA2);
            Assert.Equal("話者 2", spkB1);
            Assert.Equal("話者 1", spkA3);

            // Reset 後は再び 1 から割り当てられること
            tracker.Reset();
            Assert.Equal("相手 1", tracker.Identify(new[] { 0.0f, 1.0f, 0.0f, 0.0f }, "相手"));
        }

        [Fact]
        public void SpeakerSessionTracker_PreventsFalseSplitOnContinuousSpeechAndShortUtterances()
        {
            var tracker = new SpeakerSessionTracker();

            // 最初の話者登録
            Assert.Equal("話者 1", tracker.Identify(new[] { 1.0f, 0.0f, 0.0f, 0.0f }, "話者", allowNewSpeaker: true));

            // 同一話者が少し声調を変えた場合（cos類似度 ~0.38: 従来の 0.54 では分裂していた帯域）でも継続維持されること
            Assert.Equal("話者 1", tracker.Identify(new[] { 0.38f, 0.925f, 0.0f, 0.0f }, "話者", allowNewSpeaker: true));

            // 短い発話（allowNewSpeaker=false）では、類似度が低くても新規話者を作らず既存話者を維持すること
            Assert.Equal("話者 1", tracker.Identify(new[] { 0.0f, 0.0f, 1.0f, 0.0f }, "話者", allowNewSpeaker: false));

            // 十分長い発話（allowNewSpeaker=true）で明確に別人の声紋なら新規「話者 2」になること
            Assert.Equal("話者 2", tracker.Identify(new[] { 0.0f, 0.0f, 1.0f, 0.0f }, "話者", allowNewSpeaker: true));
        }

        [Fact]
        public void AudioTranscriptionPreprocessor_ExtractVoicedSamplesForSpeaker_TrimsSilence()
        {
            const int sr = AudioTranscriptionPreprocessor.WhisperSampleRate;
            // 1秒無音 + 1秒有声 + 1秒無音 = 計3秒
            var mixed = new float[sr * 3];
            for (int i = sr; i < sr * 2; i++)
            {
                mixed[i] = 0.25f * MathF.Sin(2.0f * MathF.PI * 300.0f * i / sr);
            }

            float[] voiced = AudioTranscriptionPreprocessor.ExtractVoicedSamplesForSpeaker(mixed);
            // 無音が取り除かれ、約 1 秒（マージン込みで 1.0〜1.1 秒）の有声部分だけが抽出されること
            Assert.InRange(voiced.Length, (int)(sr * 0.95), (int)(sr * 1.15));
        }

        [Fact]
        public void AudioTranscriptionResult_IncludesSpeakerLabelsInFormats()
        {
            var segments = new[]
            {
                new AudioTranscriptSegment(TimeSpan.FromSeconds(1.0), TimeSpan.FromSeconds(3.0), "おはようございます", "自分"),
                new AudioTranscriptSegment(TimeSpan.FromSeconds(4.0), TimeSpan.FromSeconds(6.0), "よろしくお願いします", "相手 1")
            };
            var result = new AudioTranscriptionResult(string.Empty, segments, "ja");

            Assert.Equal(
                $"[自分] おはようございます{Environment.NewLine}[相手 1] よろしくお願いします",
                result.FormatPlainText());
            Assert.Equal(
                $"[00:01 - 00:03] [自分] おはようございます{Environment.NewLine}[00:04 - 00:06] [相手 1] よろしくお願いします",
                result.FormatTimestampedText());

            string srt = result.FormatSrt();
            Assert.Contains("[自分] おはようございます", srt);
            Assert.Contains("[相手 1] よろしくお願いします", srt);
        }

        [Fact]
        public async System.Threading.Tasks.Task SherpaTranscriptionService_SpeakerRoutingRespectsSourceMode()
        {
            string tempDir = Path.Combine(Path.GetTempPath(), "Caiqelle_MicSelfTest_" + Guid.NewGuid().ToString("N"));
            try
            {
                var mgr = new SherpaModelManager(tempDir);
                using var svc = new SherpaTranscriptionService(mgr);
                var dummy = new float[16000];

                // Both モードでマイク優勢時は話者モデル不要で即時「自分」と判定されること
                string selfInBoth = await svc.IdentifyLiveSpeakerAsync(dummy, AudioCaptureSource.Both, 0.85f);
                Assert.Equal("自分", selfInBoth);

                // MicOnly モードは 3D-Speaker 声紋識別ルートへ進むこと（モデル未配置時は空文字）
                string micWithoutModel = await svc.IdentifyLiveSpeakerAsync(dummy, AudioCaptureSource.MicOnly, 1.0f);
                Assert.Equal(string.Empty, micWithoutModel);
            }
            finally
            {
                try { Directory.Delete(tempDir, true); } catch { }
            }
        }

        [Fact]
        public void AudioTranscriptionPreprocessor_ReadsWavFileTo16kHzMono()
        {
            string tempWav = Path.Combine(Path.GetTempPath(), "Caiqelle_FileTransTest_" + Guid.NewGuid().ToString("N") + ".wav");
            try
            {
                var wf = new NAudio.Wave.WaveFormat(44100, 16, 2);
                using (var writer = new NAudio.Wave.WaveFileWriter(tempWav, wf))
                {
                    var samples = new float[44100 * 2]; // 1秒ステレオ 440Hz サイン波
                    for (int f = 0; f < 44100; f++)
                    {
                        float val = 0.25f * MathF.Sin(2.0f * MathF.PI * 440.0f * f / 44100.0f);
                        samples[f * 2] = val;
                        samples[f * 2 + 1] = val;
                    }
                    writer.WriteSamples(samples, 0, samples.Length);
                }

                var chunks = AudioTranscriptionPreprocessor.PrepareFileForTranscription(tempWav);
                Assert.Single(chunks);
                Assert.InRange(chunks[0].Samples.Length, 15500, 16500);
            }
            finally
            {
                try { if (File.Exists(tempWav)) File.Delete(tempWav); } catch { }
            }
        }

        [Fact]
        public void JapaneseTextNormalizer_ConvertsKanjiNumbersAndPreservesIdioms()
        {
            // 位取り漢数字・〇列・助数詞付き漢数字がアラビア数字へ変換され、金額・人数等へ3桁カンマが付与されること
            Assert.Equal("2026年12月7日に350円を2回払いました",
                JapaneseTextNormalizer.NormalizeTranscript("二〇二六年十二月七日に三百五十円を二回払いました"));
            Assert.Equal("合計は12,500円で25パーセント引きです",
                JapaneseTextNormalizer.NormalizeTranscript("合計は一万二千五百円で二十五パーセント引きです"));
            Assert.Equal("参加者は3,500人で予算は1,000,000円です",
                JapaneseTextNormalizer.NormalizeTranscript("参加者は三千五百人で予算は百万円です"));
            Assert.Equal("AIとCPUでリアルタイム文字起こし",
                JapaneseTextNormalizer.NormalizeTranscript("エーアイとシーピーユーでリアル タイム文字起し"));
            Assert.Equal("10分間ほど3人で話しました",
                JapaneseTextNormalizer.NormalizeTranscript("十分間ほど三人で話しました"));
            Assert.Equal("約300個あります",
                JapaneseTextNormalizer.NormalizeTranscript("約三百個あります"));

            // 一般熟語・慣用句は壊さず保護されること
            Assert.Equal("一番大切なことを一緒に確認して十分です",
                JapaneseTextNormalizer.NormalizeTranscript("一番大切なことを一緒に確認して十分です"));
            Assert.Equal("一人で万全の準備をして百均へ行きました",
                JapaneseTextNormalizer.NormalizeTranscript("一人で万全の準備をして百均へ行きました"));
            Assert.Equal("二人で一度だけ数千の候補を見ました",
                JapaneseTextNormalizer.NormalizeTranscript("二人で一度だけ数千の候補を見ました"));

            // 終止表現には句点「。」、接続・途中切れには句点を付けないこと
            Assert.Equal("今日は会議があります。", JapaneseTextNormalizer.EnsureTerminalPunctuation("今日は会議があります"));
            Assert.Equal("資料を確認しましたが", JapaneseTextNormalizer.EnsureTerminalPunctuation("資料を確認しましたが"));
            Assert.Equal("これで進めてください。", JapaneseTextNormalizer.NormalizeTranscript("これで進めてください", appendTerminalPunctuation: true));
        }

        [Fact]
        public void AudioTranscriptSegment_MergesSameSpeakerContinuously()
        {
            // 終止表現で終わっている場合は句点「。」でつながること
            var seg1 = new AudioTranscriptSegment(TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(4), "今日はいい天気ですね", "話者 1");
            var seg2 = new AudioTranscriptSegment(TimeSpan.FromSeconds(5), TimeSpan.FromSeconds(9), "午後から会議があります。", "話者 1");
            var merged = seg1.AppendContinuation(seg2);

            Assert.Equal(TimeSpan.FromSeconds(1), merged.Start);
            Assert.Equal(TimeSpan.FromSeconds(9), merged.End);
            Assert.Equal("話者 1", merged.Speaker);
            Assert.Equal("今日はいい天気ですね。\n午後から会議があります。", merged.Text);

            // 途中切れ（接続助詞）の場合は読点「、」でつながること
            var segMid1 = new AudioTranscriptSegment(TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(3), "資料を確認して", "話者 1");
            var segMid2 = new AudioTranscriptSegment(TimeSpan.FromSeconds(4), TimeSpan.FromSeconds(6), "すぐに共有します。", "話者 1");
            Assert.Equal("資料を確認して、すぐに共有します。", segMid1.AppendContinuation(segMid2).Text);

            // 末尾に既に句点がある場合は重複させずそのまま連結すること
            var seg3 = new AudioTranscriptSegment(TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(3), "了解しました。", "話者 1");
            var seg4 = new AudioTranscriptSegment(TimeSpan.FromSeconds(4), TimeSpan.FromSeconds(6), "進めます。", "話者 1");
            Assert.Equal("了解しました。\n進めます。", seg3.AppendContinuation(seg4).Text);
        }

        [Fact]
        public void Preprocessor_PadSilence_AddsSymmetricZeroPaddingAndPreservesSignal()
        {
            var src = new float[] { 0.25f, -0.5f, 0.75f };
            float[] padded = AudioTranscriptionPreprocessor.PadSilence(src, padSeconds: 0.20);

            int padSamples = (int)Math.Round(0.20 * AudioTranscriptionPreprocessor.WhisperSampleRate);
            Assert.Equal(src.Length + padSamples * 2, padded.Length);
            Assert.Equal(0.0f, padded[0]);
            Assert.Equal(0.0f, padded[padSamples - 1]);
            Assert.Equal(0.25f, padded[padSamples]);
            Assert.Equal(-0.5f, padded[padSamples + 1]);
            Assert.Equal(0.75f, padded[padSamples + 2]);
            Assert.Equal(0.0f, padded[^1]);
        }

        [Fact]
        public void JapaneseTextNormalizer_CustomDictionary_AppliesReplacementsAndExtractsHotwords()
        {
            const string dict = "# コメント行\nCaiqelle\nカイケル=>Caiqelle\nリワインド機能=>音声リワインド\n";
            try
            {
                JapaneseTextNormalizer.SetCustomReplacements(dict);
                string corrected = JapaneseTextNormalizer.ApplyWordCorrections("カイケルのリワインド機能を使います");
                Assert.Equal("Caiqelleの音声リワインドを使います", corrected);

                var hotwords = JapaneseTextNormalizer.ExtractHotwords(dict);
                Assert.Equal(2, hotwords.Count);
                Assert.Contains("Caiqelle", hotwords);
                Assert.Contains("音声リワインド", hotwords);
            }
            finally
            {
                JapaneseTextNormalizer.SetCustomReplacements(string.Empty);
            }
        }

        [Fact]
        public void AudioRewindViewModel_EvaluateRewindLifecycle_HandlesWarningAndRotation()
        {
            // 書き出し OFF・20分(1200秒)設定: 18分経過では通知もリセットもなし
            var (warn1, rot1) = ViewModels.AudioRewindViewModel.EvaluateRewindLifecycle(
                elapsedSeconds: 1080, rewindDurationSeconds: 1200, isAutoExportEnabled: false, alreadyWarned: false);
            Assert.False(warn1);
            Assert.False(rot1);

            // 書き出し OFF・残り1分以内(1140秒経過)で1回だけ警告
            var (warn2, rot2) = ViewModels.AudioRewindViewModel.EvaluateRewindLifecycle(
                elapsedSeconds: 1140, rewindDurationSeconds: 1200, isAutoExportEnabled: false, alreadyWarned: false);
            Assert.True(warn2);
            Assert.False(rot2);

            // 既に警告済みなら再通知しない
            var (warn3, rot3) = ViewModels.AudioRewindViewModel.EvaluateRewindLifecycle(
                elapsedSeconds: 1160, rewindDurationSeconds: 1200, isAutoExportEnabled: false, alreadyWarned: true);
            Assert.False(warn3);
            Assert.False(rot3);

            // 書き出し ON・残り1分以内では警告せず、20分到達時にローテーション
            var (warn4, rot4) = ViewModels.AudioRewindViewModel.EvaluateRewindLifecycle(
                elapsedSeconds: 1150, rewindDurationSeconds: 1200, isAutoExportEnabled: true, alreadyWarned: false);
            Assert.False(warn4);
            Assert.False(rot4);

            var (warn5, rot5) = ViewModels.AudioRewindViewModel.EvaluateRewindLifecycle(
                elapsedSeconds: 1200, rewindDurationSeconds: 1200, isAutoExportEnabled: true, alreadyWarned: false);
            Assert.False(warn5);
            Assert.True(rot5);
        }

        [Fact]
        public void AudioRewindViewModel_MatchesTranscriptSearch_MatchesTextAndSpeaker()
        {
            var seg = new AudioTranscriptSegment(TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(4), "本日の議題はスケジュール確認です。", "田中");
            Assert.True(ViewModels.AudioRewindViewModel.MatchesTranscriptSearch(seg, string.Empty));
            Assert.True(ViewModels.AudioRewindViewModel.MatchesTranscriptSearch(seg, "スケジュール"));
            Assert.True(ViewModels.AudioRewindViewModel.MatchesTranscriptSearch(seg, "田中"));
            Assert.False(ViewModels.AudioRewindViewModel.MatchesTranscriptSearch(seg, "予算"));
        }

        [Fact]
        public void AudioQualitySpec_MaxPartDuration_MatchesSpecAndStaysUnder2GB()
        {
            const long twoGiB = 2L * 1024 * 1024 * 1024;

            var low = AudioQualitySpec.FromPreset(AudioQualityPreset.Low);
            var medium = AudioQualitySpec.FromPreset(AudioQualityPreset.Medium);
            var high = AudioQualitySpec.FromPreset(AudioQualityPreset.High);
            var ultra = AudioQualitySpec.FromPreset(AudioQualityPreset.Ultra);

            Assert.Equal(3 * 3600, low.MaxPartDurationSeconds);
            Assert.Equal(3 * 3600, medium.MaxPartDurationSeconds);
            Assert.Equal(150 * 60, high.MaxPartDurationSeconds);
            Assert.Equal(2 * 3600, ultra.MaxPartDurationSeconds);

            Assert.True(low.MaxPartBytes < twoGiB);
            Assert.True(medium.MaxPartBytes < twoGiB);
            Assert.True(high.MaxPartBytes < twoGiB);
            Assert.True(ultra.MaxPartBytes < twoGiB);
        }

        [Fact]
        public void AudioRingBuffer_AutoSplitsLosslesslyOnPartLimit()
        {
            var buf = new AudioRingBuffer(capacitySeconds: 300, preset: AudioQualityPreset.Low);
            buf.Reconfigure(300, AudioQualityPreset.Low, unlimitedCapacity: true);
            long partLimitBytes = buf.QualitySpec.BytesPerSecond * 2L; // テスト用に2秒上限へ設定
            buf.SetCustomPartLimitBytesForTesting(partLimitBytes);

            var detachedParts = new System.Collections.Generic.List<AudioChunkedSnapshot>();
            buf.PartLimitReached += part => detachedParts.Add(part);

            // 合計 5 秒分を書き込み（2秒 + 2秒 + 残り1秒）
            byte[] oneSec = CreateConstantPcm16(buf.QualitySpec.BytesPerSecond, 1234);
            for (int i = 0; i < 5; i++)
            {
                buf.WritePcm16(oneSec);
            }

            Assert.Equal(2, detachedParts.Count);
            Assert.Equal(partLimitBytes, detachedParts[0].ValidBytes);
            Assert.Equal(partLimitBytes, detachedParts[1].ValidBytes);
            Assert.Equal(buf.QualitySpec.BytesPerSecond, buf.ValidByteCount);

            foreach (var p in detachedParts)
            {
                p.ReleaseChunks();
                Assert.Empty(p.Chunks);
            }
        }

        [Fact]
        public async System.Threading.Tasks.Task AudioExportService_ExportChunkedAsync_WritesWavAndM4aFrom24Bit()
        {
            var buf = new AudioRingBuffer(capacitySeconds: 60, preset: AudioQualityPreset.Ultra);
            buf.Reconfigure(60, AudioQualityPreset.Ultra, unlimitedCapacity: true);

            // Ultra (48kHz / 24bit / Stereo) 0.5秒分を書き込み
            int halfSecBytes = buf.QualitySpec.BytesPerSecond / 2;
            var pcm24 = new byte[halfSecBytes];
            for (int i = 0; i + 2 < pcm24.Length; i += 3)
            {
                pcm24[i] = 0x00;
                pcm24[i + 1] = 0x10;
                pcm24[i + 2] = 0x08;
            }
            buf.WritePcm16(pcm24);

            var snapshot = buf.DetachCurrentChunks();
            Assert.Equal(halfSecBytes, snapshot.ValidBytes);

            string tempDir = Path.Combine(Path.GetTempPath(), $"CaiqelleChunkedTest_{Guid.NewGuid():N}");
            Directory.CreateDirectory(tempDir);
            try
            {
                using var exporter = new AudioExportService();
                string wavPath = Path.Combine(tempDir, "test_part01.wav");
                var wavRes = await exporter.ExportChunkedAsync(snapshot, wavPath, AudioExportFormat.Wav);
                Assert.True(wavRes.Success);
                Assert.True(File.Exists(wavRes.OutputPath));
                Assert.True(new FileInfo(wavRes.OutputPath).Length > halfSecBytes);

                string m4aPath = Path.Combine(tempDir, "test_part01.m4a");
                var m4aRes = await exporter.ExportChunkedAsync(snapshot, m4aPath, AudioExportFormat.M4a);
                Assert.True(m4aRes.Success);
                Assert.True(File.Exists(m4aRes.OutputPath));
                Assert.True(new FileInfo(m4aRes.OutputPath).Length > 0);
            }
            finally
            {
                snapshot.ReleaseChunks();
                try { Directory.Delete(tempDir, recursive: true); } catch { }
            }
        }

        [Fact]
        public void OfflineSpeakerClusterer_SeparatesAlternatingSpeakersAndAssignsShortUtterance()
        {
            var spkA1 = new float[] { 1.0f, 0.0f, 0.0f, 0.1f };
            var spkB1 = new float[] { 0.0f, 1.0f, 0.0f, 0.1f };
            var spkA2 = new float[] { 0.95f, 0.05f, 0.0f, 0.1f };
            var spkC1 = new float[] { 0.0f, 0.0f, 1.0f, 0.1f };
            var spkB2 = new float[] { 0.05f, 0.96f, 0.0f, 0.1f };

            var utterances = new List<OfflineSpeakerClusterer.UtteranceEmbedding>
            {
                new(0, TimeSpan.FromSeconds(0), TimeSpan.FromSeconds(2), spkA1),
                new(1, TimeSpan.FromSeconds(3), TimeSpan.FromSeconds(5), spkB1),
                new(2, TimeSpan.FromSeconds(5.2), TimeSpan.FromSeconds(5.6), null), // 短い相槌（直前の話者2に近接）
                new(3, TimeSpan.FromSeconds(8), TimeSpan.FromSeconds(10), spkA2),
                new(4, TimeSpan.FromSeconds(11), TimeSpan.FromSeconds(13), spkC1),
                new(5, TimeSpan.FromSeconds(14), TimeSpan.FromSeconds(16), spkB2)
            };

            string[] labels = OfflineSpeakerClusterer.Cluster(utterances, "話者");

            Assert.Equal("話者 1", labels[0]);
            Assert.Equal("話者 2", labels[1]);
            Assert.Equal("話者 2", labels[2]);
            Assert.Equal("話者 1", labels[3]);
            Assert.Equal("話者 3", labels[4]);
            Assert.Equal("話者 2", labels[5]);
        }

        [Fact]
        public void Preprocessor_NormalizeChunkLocally_BoostsQuietChunkAndIgnoresSilence()
        {
            // 小声チャンク（RMS 約 0.03）は増幅される
            var quiet = new float[1600];
            for (int i = 0; i < quiet.Length; i++) quiet[i] = (i % 2 == 0) ? 0.03f : -0.03f;
            float[] boosted = AudioTranscriptionPreprocessor.NormalizeChunkLocally(quiet);
            Assert.True(MathF.Abs(boosted[0]) > 0.09f);

            // 完全無音チャンクは増幅されない
            var silence = new float[1600];
            for (int i = 0; i < silence.Length; i++) silence[i] = 0.0005f;
            float[] unchanged = AudioTranscriptionPreprocessor.NormalizeChunkLocally(silence);
            Assert.Equal(0.0005f, unchanged[0]);
        }

        [Fact]
        public void JapaneseTextNormalizer_RemoveFillers_RemovesOnlyIndependentFillers()
        {
            Assert.Equal("明日の会議について話します。", JapaneseTextNormalizer.RemoveFillers("えーと、明日の会議について話します。"));
            Assert.Equal("あの人の資料を確認します。", JapaneseTextNormalizer.RemoveFillers("あのー、あの人の資料を確認します。"));
            Assert.Equal("その件は了解しました。", JapaneseTextNormalizer.RemoveFillers("その件は了解しました。"));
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
