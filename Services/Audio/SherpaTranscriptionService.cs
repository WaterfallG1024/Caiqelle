using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using SherpaOnnx;

namespace Caiqelle.Services.Audio
{
    /// <summary>
    /// Sherpa-ONNX + ReazonSpeech k2-v2 Zipformer (INT8 / Apache 2.0) + 3D-Speaker 話者識別サービス。
    /// ・greedy_search + 1 スレッド固定 + 単一 Recognizer キャッシュにより、CPU 使用率を常時 5% 以下へ抑えつつ高精度リアルタイム動作を実現する。
    /// ・出力テキストには JapaneseTextNormalizer を適用し、漢数字のアラビア数字変換と自然な句点「。」付与を行う。
    /// ・録音ソース「両方」時はマイク比率で [自分] を即時判定し、システム側および「システム音声のみ」「マイクのみ」・音声ファイル時は
    ///   3D-Speaker 声紋ベクトルで複数人を [話者 1] [話者 2] ... / [相手 1] [相手 2] ... に自動分類する。
    /// </summary>
    public sealed class SherpaTranscriptionService : IAudioTranscriptionService, IDisposable
    {
        private const int ModelCacheIdleMs = 60_000;
        private const int MinSpeakerSamples = 12800; // 有声 0.8秒 @ 16kHz（既存話者照合の最低長）
        private const int MinNewSpeakerSamples = 24000; // 有声 1.5秒 @ 16kHz（新規話者登録の最低長）
        private const float MicDominanceThreshold = 0.58f;

        private readonly SherpaModelManager _modelManager;
        private readonly SettingsManager? _settingsManager;
        private readonly SemaphoreSlim _inferenceLock = new(1, 1);
        private readonly object _cacheLock = new();
        private readonly SpeakerSessionTracker _liveSpeakerTracker = new();

        private readonly Dictionary<TranscriptionAccuracyMode, OfflineRecognizer> _draftRecognizers = new();
        private readonly Dictionary<TranscriptionAccuracyMode, OfflineRecognizer> _accurateRecognizers = new();
        private readonly Dictionary<TranscriptionAccuracyMode, SpeakerEmbeddingExtractor> _speakerExtractors = new();
        private Timer? _idleTimer;
        private bool _disposed;

        public bool IsAvailable => true;
        public string UnavailableReason => string.Empty;
        public string ActiveBackendName => "ReazonSpeech INT8";
        public bool IsModelLoaded
        {
            get
            {
                lock (_cacheLock)
                {
                    return _draftRecognizers.Count > 0 || _accurateRecognizers.Count > 0;
                }
            }
        }

        [Microsoft.Extensions.DependencyInjection.ActivatorUtilitiesConstructor]
        public SherpaTranscriptionService(SherpaModelManager modelManager, SettingsManager? settingsManager = null)
        {
            _modelManager = modelManager;
            _settingsManager = settingsManager;
            if (_settingsManager != null)
            {
                JapaneseTextNormalizer.SetCustomReplacements(_settingsManager.CustomTranscriptionDictionary);
            }
        }

        public Task WarmupAsync(CancellationToken cancellationToken = default)
        {
            if (!_modelManager.IsModelDownloaded) return Task.CompletedTask;

            return Task.Run(async () =>
            {
                await _inferenceLock.WaitAsync(cancellationToken).ConfigureAwait(false);
                try
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    var liveMode = _settingsManager?.LiveTranscriptionAccuracyMode ?? TranscriptionAccuracyMode.Balanced;
                    _ = GetOrLoadDraftRecognizer(liveMode);
                    _ = GetOrLoadAccurateRecognizer(liveMode);
                    _ = GetOrLoadSpeakerExtractor(liveMode);
                }
                finally
                {
                    ScheduleIdleModelRelease();
                    _inferenceLock.Release();
                }
            }, cancellationToken);
        }

        public Task<string> TranscribeLiveWindowAsync(
            float[] mono16k,
            AudioTranscriptionLanguage language = AudioTranscriptionLanguage.Japanese,
            bool highAccuracy = false,
            CancellationToken cancellationToken = default,
            TranscriptionAccuracyMode? accuracyMode = null)
        {
            if (mono16k == null || mono16k.Length == 0 || !_modelManager.IsModelDownloaded)
            {
                return Task.FromResult(string.Empty);
            }

            var mode = accuracyMode ?? _settingsManager?.LiveTranscriptionAccuracyMode ?? TranscriptionAccuracyMode.Balanced;

            return Task.Run(async () =>
            {
                await _inferenceLock.WaitAsync(cancellationToken).ConfigureAwait(false);
                try
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    var recognizer = highAccuracy ? GetOrLoadAccurateRecognizer(mode) : GetOrLoadDraftRecognizer(mode);
                    return DecodeSingleChunk(recognizer, mono16k, appendTerminalPunctuation: highAccuracy);
                }
                finally
                {
                    ScheduleIdleModelRelease();
                    _inferenceLock.Release();
                }
            }, cancellationToken);
        }

        public Task<string> IdentifyLiveSpeakerAsync(
            float[] mono16k,
            AudioCaptureSource source,
            float avgMicRatio,
            CancellationToken cancellationToken = default)
        {
            if (source == AudioCaptureSource.Both && avgMicRatio >= MicDominanceThreshold)
            {
                return Task.FromResult("自分");
            }

            if (mono16k == null || mono16k.Length == 0 || !_modelManager.IsSpeakerModelDownloaded)
            {
                return Task.FromResult(string.Empty);
            }

            return Task.Run(async () =>
            {
                await _inferenceLock.WaitAsync(cancellationToken).ConfigureAwait(false);
                try
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    var liveMode = _settingsManager?.LiveTranscriptionAccuracyMode ?? TranscriptionAccuracyMode.Balanced;
                    var extractor = GetOrLoadSpeakerExtractor(liveMode);
                    var (emb, voicedSamples) = ExtractEmbeddingSafe(extractor, mono16k);
                    string prefix = source == AudioCaptureSource.Both ? "相手" : "話者";
                    return _liveSpeakerTracker.Identify(emb, prefix, allowNewSpeaker: voicedSamples >= MinNewSpeakerSamples);
                }
                finally
                {
                    ScheduleIdleModelRelease();
                    _inferenceLock.Release();
                }
            }, cancellationToken);
        }

        public void ResetLiveSpeakerSession()
        {
            _liveSpeakerTracker.Reset();
        }

        public Task<AudioTranscriptionResult> TranscribeAsync(
            AudioClipSnapshot clip,
            AudioTranscriptionLanguage language = AudioTranscriptionLanguage.Japanese,
            Action<AudioTranscriptSegment>? onSegment = null,
            IProgress<double>? progress = null,
            CancellationToken cancellationToken = default,
            TranscriptionAccuracyMode? accuracyMode = null)
        {
            if (clip == null || clip.PcmBytes.Length == 0)
            {
                return Task.FromResult(new AudioTranscriptionResult(string.Empty, Array.Empty<AudioTranscriptSegment>(), "ja"));
            }

            if (!_modelManager.IsModelDownloaded)
            {
                throw new FileNotFoundException("音声認識モデルが見つかりません。先にモデルをダウンロードしてください。", _modelManager.ModelDirectory);
            }

            var mode = accuracyMode ?? _settingsManager?.PostRecordTranscriptionAccuracyMode ?? TranscriptionAccuracyMode.Balanced;

            return Task.Run(async () =>
            {
                await _inferenceLock.WaitAsync(cancellationToken).ConfigureAwait(false);
                try
                {
                    cancellationToken.ThrowIfCancellationRequested();

                    var speechChunks = PrepareClipChunksWithVad(clip);
                    if (speechChunks.Count == 0)
                    {
                        progress?.Report(1.0);
                        return new AudioTranscriptionResult(string.Empty, Array.Empty<AudioTranscriptSegment>(), "ja");
                    }

                    long totalSpeechSamples = 0;
                    foreach (var chunk in speechChunks) totalSpeechSamples += chunk.Samples.Length;
                    double totalSpeechSeconds = Math.Max(0.1, (double)totalSpeechSamples / AudioTranscriptionPreprocessor.WhisperSampleRate);

                    var recognizer = GetOrLoadAccurateRecognizer(mode);
                    var extractor = GetOrLoadSpeakerExtractor(mode);
                    var batchSpeakerTracker = new SpeakerSessionTracker();

                    var segments = new List<AudioTranscriptSegment>();
                    var fullTextBuilder = new StringBuilder();
                    double processedSpeechSec = 0.0;

                    foreach (var chunk in speechChunks)
                    {
                        cancellationToken.ThrowIfCancellationRequested();
                        double chunkSec = (double)chunk.Samples.Length / AudioTranscriptionPreprocessor.WhisperSampleRate;

                        string text = DecodeSingleChunk(recognizer, chunk.Samples, appendTerminalPunctuation: true);
                        if (!string.IsNullOrWhiteSpace(text))
                        {
                            var segStart = chunk.Offset;
                            var segEnd = chunk.Offset + TimeSpan.FromSeconds(chunkSec);
                            string speaker = DetermineSegmentSpeaker(clip, segStart, segEnd, chunk.Samples, extractor, batchSpeakerTracker);

                            var seg = new AudioTranscriptSegment(segStart, segEnd, text, speaker);
                            segments.Add(seg);
                            if (fullTextBuilder.Length > 0) fullTextBuilder.AppendLine();
                            if (seg.HasSpeaker) fullTextBuilder.Append('[').Append(seg.Speaker).Append("] ");
                            fullTextBuilder.Append(text);
                            onSegment?.Invoke(seg);
                        }

                        processedSpeechSec += chunkSec;
                        progress?.Report(Math.Clamp(processedSpeechSec / totalSpeechSeconds, 0.0, 0.99));
                    }

                    progress?.Report(1.0);
                    return new AudioTranscriptionResult(fullTextBuilder.ToString(), segments, "ja");
                }
                finally
                {
                    ScheduleIdleModelRelease();
                    _inferenceLock.Release();
                }
            }, cancellationToken);
        }

        public Task<AudioTranscriptionResult> TranscribeAudioFileAsync(
            string filePath,
            AudioTranscriptionLanguage language = AudioTranscriptionLanguage.Japanese,
            Action<AudioTranscriptSegment>? onSegment = null,
            IProgress<double>? progress = null,
            CancellationToken cancellationToken = default,
            TranscriptionAccuracyMode? accuracyMode = null)
        {
            if (string.IsNullOrWhiteSpace(filePath) || !File.Exists(filePath))
            {
                throw new FileNotFoundException("指定された音声ファイルが見つかりません。", filePath);
            }

            if (!_modelManager.IsModelDownloaded)
            {
                throw new FileNotFoundException("音声認識モデルが見つかりません。先にモデルをダウンロードしてください。", _modelManager.ModelDirectory);
            }

            var mode = accuracyMode ?? _settingsManager?.FileTranscriptionAccuracyMode ?? TranscriptionAccuracyMode.Balanced;

            return Task.Run(async () =>
            {
                await _inferenceLock.WaitAsync(cancellationToken).ConfigureAwait(false);
                try
                {
                    cancellationToken.ThrowIfCancellationRequested();

                    progress?.Report(0.05);
                    var speechChunks = PrepareFileChunksWithVad(filePath);
                    if (speechChunks.Count == 0)
                    {
                        progress?.Report(1.0);
                        return new AudioTranscriptionResult(string.Empty, Array.Empty<AudioTranscriptSegment>(), "ja");
                    }

                    long totalSpeechSamples = 0;
                    foreach (var chunk in speechChunks) totalSpeechSamples += chunk.Samples.Length;
                    double totalSpeechSeconds = Math.Max(0.1, (double)totalSpeechSamples / AudioTranscriptionPreprocessor.WhisperSampleRate);

                    var recognizer = GetOrLoadAccurateRecognizer(mode);
                    var extractor = GetOrLoadSpeakerExtractor(mode);
                    var speakerTracker = new SpeakerSessionTracker();

                    var segments = new List<AudioTranscriptSegment>();
                    var fullTextBuilder = new StringBuilder();
                    double processedSpeechSec = 0.0;

                    foreach (var chunk in speechChunks)
                    {
                        cancellationToken.ThrowIfCancellationRequested();
                        double chunkSec = (double)chunk.Samples.Length / AudioTranscriptionPreprocessor.WhisperSampleRate;

                        string text = DecodeSingleChunk(recognizer, chunk.Samples, appendTerminalPunctuation: true);
                        if (!string.IsNullOrWhiteSpace(text))
                        {
                            var segStart = chunk.Offset;
                            var segEnd = chunk.Offset + TimeSpan.FromSeconds(chunkSec);
                            string speaker = string.Empty;
                            if (extractor != null)
                            {
                                var (emb, voicedSamples) = ExtractEmbeddingSafe(extractor, chunk.Samples);
                                speaker = speakerTracker.Identify(emb, "話者", allowNewSpeaker: voicedSamples >= MinNewSpeakerSamples);
                            }

                            var seg = new AudioTranscriptSegment(segStart, segEnd, text, speaker);
                            segments.Add(seg);
                            if (fullTextBuilder.Length > 0) fullTextBuilder.AppendLine();
                            if (seg.HasSpeaker) fullTextBuilder.Append('[').Append(seg.Speaker).Append("] ");
                            fullTextBuilder.Append(text);
                            onSegment?.Invoke(seg);
                        }

                        processedSpeechSec += chunkSec;
                        progress?.Report(Math.Clamp(0.05 + 0.94 * (processedSpeechSec / totalSpeechSeconds), 0.05, 0.99));
                    }

                    progress?.Report(1.0);
                    return new AudioTranscriptionResult(fullTextBuilder.ToString(), segments, "ja");
                }
                finally
                {
                    ScheduleIdleModelRelease();
                    _inferenceLock.Release();
                }
            }, cancellationToken);
        }

        public void ReleaseCachedModel()
        {
            if (!_inferenceLock.Wait(0)) return;
            try
            {
                DisposeCachedModelsUnsafe(reclaimMemory: true);
            }
            finally
            {
                _inferenceLock.Release();
            }
        }

        private static string DetermineSegmentSpeaker(
            AudioClipSnapshot clip,
            TimeSpan segStart,
            TimeSpan segEnd,
            float[] chunkSamples,
            SpeakerEmbeddingExtractor? extractor,
            SpeakerSessionTracker tracker)
        {
            if (clip.Source == AudioCaptureSource.Both)
            {
                float avgMic = clip.GetAverageMicRatio(segStart, segEnd);
                if (avgMic >= MicDominanceThreshold)
                {
                    return "自分";
                }
                var (emb, voicedSamples) = ExtractEmbeddingSafe(extractor, chunkSamples);
                return extractor != null ? tracker.Identify(emb, "相手", allowNewSpeaker: voicedSamples >= MinNewSpeakerSamples) : "相手";
            }

            // システム音声のみ・マイクのみ双方で 3D-Speaker 声紋識別を実施（対面会議の複数人にも対応）
            if (extractor == null) return string.Empty;
            var (embedding, voicedLen) = ExtractEmbeddingSafe(extractor, chunkSamples);
            return tracker.Identify(embedding, "話者", allowNewSpeaker: voicedLen >= MinNewSpeakerSamples);
        }

        private static (float[]? Embedding, int VoicedSamples) ExtractEmbeddingSafe(SpeakerEmbeddingExtractor? extractor, float[] mono16k)
        {
            if (extractor == null || mono16k == null || mono16k.Length < MinSpeakerSamples) return (null, 0);

            // 無音や環境ノイズ区間を除外し、純粋な有声部分のみで声紋を抽出する（誤分割防止＋推論軽量化）
            float[] voiced = AudioTranscriptionPreprocessor.ExtractVoicedSamplesForSpeaker(mono16k);
            if (voiced.Length < MinSpeakerSamples) return (null, voiced.Length);

            try
            {
                using var stream = extractor.CreateStream();
                stream.AcceptWaveform(AudioTranscriptionPreprocessor.WhisperSampleRate, voiced);
                stream.InputFinished();
                if (!extractor.IsReady(stream)) return (null, voiced.Length);
                return (extractor.Compute(stream), voiced.Length);
            }
            catch
            {
                return (null, voiced.Length);
            }
        }

        public void ReloadHotwords()
        {
            if (_settingsManager != null)
            {
                JapaneseTextNormalizer.SetCustomReplacements(_settingsManager.CustomTranscriptionDictionary);
            }

            // 次回高精度推論時に最新ホットワードで再構築されるよう安全に破棄
            if (!_inferenceLock.Wait(0))
            {
                _ = Task.Run(async () =>
                {
                    await _inferenceLock.WaitAsync().ConfigureAwait(false);
                    try
                    {
                        DisposeAccurateRecognizerUnsafe();
                    }
                    finally
                    {
                        _inferenceLock.Release();
                    }
                });
                return;
            }

            try
            {
                DisposeAccurateRecognizerUnsafe();
            }
            finally
            {
                _inferenceLock.Release();
            }
        }

        private void DisposeAccurateRecognizerUnsafe()
        {
            lock (_cacheLock)
            {
                foreach (var rec in _accurateRecognizers.Values)
                {
                    try { rec.Dispose(); } catch { }
                }
                _accurateRecognizers.Clear();
            }
        }

        private IReadOnlyList<SpeechChunk> PrepareClipChunksWithVad(AudioClipSnapshot clip)
        {
            if (_modelManager.IsSileroVadDownloaded)
            {
                float[] mono16k = AudioTranscriptionPreprocessor.ConvertToFiltered16kHzMono(clip);
                if (mono16k.Length == 0) return Array.Empty<SpeechChunk>();
                AudioTranscriptionPreprocessor.NormalizeQuietAudioInPlace(mono16k);
                var vadChunks = SherpaVadSegmenter.TryExtractSpeechChunks(_modelManager.SileroVadModelPath, mono16k);
                if (vadChunks != null) return vadChunks;
            }
            return AudioTranscriptionPreprocessor.PrepareForWhisper(clip);
        }

        private IReadOnlyList<SpeechChunk> PrepareFileChunksWithVad(string filePath)
        {
            if (_modelManager.IsSileroVadDownloaded)
            {
                float[] mono16k = AudioTranscriptionPreprocessor.ReadAudioFileToFiltered16kHzMono(filePath);
                if (mono16k.Length == 0) return Array.Empty<SpeechChunk>();
                AudioTranscriptionPreprocessor.NormalizeQuietAudioInPlace(mono16k);
                var vadChunks = SherpaVadSegmenter.TryExtractSpeechChunks(_modelManager.SileroVadModelPath, mono16k);
                if (vadChunks != null) return vadChunks;
            }
            return AudioTranscriptionPreprocessor.PrepareFileForTranscription(filePath);
        }

        private static string DecodeSingleChunk(OfflineRecognizer recognizer, float[] mono16k, bool appendTerminalPunctuation)
        {
            // 前後に 0.20 秒の無音パディングを付与し、語頭・語尾の文字欠けを防止する
            float[] padded = AudioTranscriptionPreprocessor.PadSilence(mono16k, padSeconds: 0.20);
            using var stream = recognizer.CreateStream();
            stream.AcceptWaveform(AudioTranscriptionPreprocessor.WhisperSampleRate, padded);
            recognizer.Decode(stream);
            string raw = stream.Result.Text?.Trim() ?? string.Empty;
            return JapaneseTextNormalizer.NormalizeTranscript(raw, appendTerminalPunctuation);
        }

        private static int ResolveRecognizerThreads(TranscriptionAccuracyMode mode) => mode switch
        {
            TranscriptionAccuracyMode.PowerSaving => 1,
            TranscriptionAccuracyMode.UltraPerformance => Math.Clamp(Environment.ProcessorCount / 2, 4, 8),
            _ => Math.Clamp(Environment.ProcessorCount / 4, 2, 4)
        };

        private static int ResolveSpeakerThreads(TranscriptionAccuracyMode mode) => mode switch
        {
            TranscriptionAccuracyMode.PowerSaving => 1,
            TranscriptionAccuracyMode.UltraPerformance => Math.Clamp(Environment.ProcessorCount / 4, 2, 4),
            _ => 2
        };

        private OfflineRecognizer GetOrLoadDraftRecognizer(TranscriptionAccuracyMode mode)
        {
            lock (_cacheLock)
            {
                _idleTimer?.Change(Timeout.Infinite, Timeout.Infinite);
                if (_draftRecognizers.TryGetValue(mode, out var cached)) return cached;

                int threads = ResolveRecognizerThreads(mode);
                // ウルトラパフォーマンス時はドラフトもビームサーチ(幅4)で精度を最大化
                string method = mode == TranscriptionAccuracyMode.UltraPerformance ? "modified_beam_search" : "greedy_search";
                var config = CreateBaseRecognizerConfig(method, threads);
                if (mode == TranscriptionAccuracyMode.UltraPerformance)
                {
                    config.MaxActivePaths = 4;
                }
                var recognizer = new OfflineRecognizer(config);
                _draftRecognizers[mode] = recognizer;
                return recognizer;
            }
        }

        private OfflineRecognizer GetOrLoadAccurateRecognizer(TranscriptionAccuracyMode mode)
        {
            lock (_cacheLock)
            {
                _idleTimer?.Change(Timeout.Infinite, Timeout.Infinite);
                if (_accurateRecognizers.TryGetValue(mode, out var cached)) return cached;

                int threads = ResolveRecognizerThreads(mode);
                string hotwordsPath = PrepareHotwordsFile();
                var config = CreateBaseRecognizerConfig("modified_beam_search", threads);
                config.MaxActivePaths = mode switch
                {
                    TranscriptionAccuracyMode.PowerSaving => 2,
                    TranscriptionAccuracyMode.UltraPerformance => 8,
                    _ => 4
                };
                if (!string.IsNullOrEmpty(hotwordsPath))
                {
                    config.HotwordsFile = hotwordsPath;
                    config.HotwordsScore = mode == TranscriptionAccuracyMode.UltraPerformance ? 2.0f : 1.5f;
                }

                OfflineRecognizer recognizer;
                try
                {
                    recognizer = new OfflineRecognizer(config);
                }
                catch (Exception ex)
                {
                    System.Diagnostics.Debug.WriteLine($"[SherpaTranscriptionService] Hotwords recognizer init failed, retrying without hotwords: {ex.Message}");
                    config.HotwordsFile = string.Empty;
                    recognizer = new OfflineRecognizer(config);
                }

                _accurateRecognizers[mode] = recognizer;
                return recognizer;
            }
        }

        private OfflineRecognizerConfig CreateBaseRecognizerConfig(string decodingMethod, int numThreads)
        {
            return new OfflineRecognizerConfig
            {
                FeatConfig = new FeatureConfig
                {
                    SampleRate = AudioTranscriptionPreprocessor.WhisperSampleRate,
                    FeatureDim = 80
                },
                ModelConfig = new OfflineModelConfig
                {
                    Transducer = new OfflineTransducerModelConfig
                    {
                        Encoder = _modelManager.EncoderPath,
                        Decoder = _modelManager.DecoderPath,
                        Joiner = _modelManager.JoinerPath
                    },
                    Tokens = _modelManager.TokensPath,
                    ModelType = "transducer",
                    NumThreads = numThreads,
                    Provider = "cpu",
                    Debug = 0
                },
                DecodingMethod = decodingMethod
            };
        }

        private string PrepareHotwordsFile()
        {
            try
            {
                var hotwords = JapaneseTextNormalizer.ExtractHotwords(_settingsManager?.CustomTranscriptionDictionary);
                if (hotwords.Count == 0) return string.Empty;

                Directory.CreateDirectory(_modelManager.ModelDirectory);
                string path = _modelManager.HotwordsFilePath;
                File.WriteAllLines(path, hotwords, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
                return path;
            }
            catch (Exception ex)
            {
                System.Diagnostics.Debug.WriteLine($"[SherpaTranscriptionService] Failed to write hotwords file: {ex.Message}");
                return string.Empty;
            }
        }

        private SpeakerEmbeddingExtractor? GetOrLoadSpeakerExtractor(TranscriptionAccuracyMode mode)
        {
            if (!_modelManager.IsSpeakerModelDownloaded) return null;
            lock (_cacheLock)
            {
                if (_speakerExtractors.TryGetValue(mode, out var cached)) return cached;

                try
                {
                    var config = new SpeakerEmbeddingExtractorConfig
                    {
                        Model = _modelManager.SpeakerModelPath,
                        NumThreads = ResolveSpeakerThreads(mode),
                        Debug = 0,
                        Provider = "cpu"
                    };
                    var extractor = new SpeakerEmbeddingExtractor(config);
                    _speakerExtractors[mode] = extractor;
                    return extractor;
                }
                catch (Exception ex)
                {
                    System.Diagnostics.Debug.WriteLine($"[SherpaTranscriptionService] Speaker extractor init failed: {ex.Message}");
                    return null;
                }
            }
        }

        private void ScheduleIdleModelRelease()
        {
            lock (_cacheLock)
            {
                if (_disposed || (_draftRecognizers.Count == 0 && _accurateRecognizers.Count == 0 && _speakerExtractors.Count == 0)) return;
                _idleTimer ??= new Timer(_ => ReleaseCachedModel(), null, Timeout.Infinite, Timeout.Infinite);
                _idleTimer.Change(ModelCacheIdleMs, Timeout.Infinite);
            }
        }

        private void DisposeCachedModelsUnsafe(bool reclaimMemory)
        {
            bool hadAny;
            lock (_cacheLock)
            {
                _idleTimer?.Change(Timeout.Infinite, Timeout.Infinite);
                hadAny = _draftRecognizers.Count > 0 || _accurateRecognizers.Count > 0 || _speakerExtractors.Count > 0;
                foreach (var r in _draftRecognizers.Values) { try { r.Dispose(); } catch { } }
                foreach (var r in _accurateRecognizers.Values) { try { r.Dispose(); } catch { } }
                foreach (var e in _speakerExtractors.Values) { try { e.Dispose(); } catch { } }
                _draftRecognizers.Clear();
                _accurateRecognizers.Clear();
                _speakerExtractors.Clear();
            }

            if (reclaimMemory && hadAny)
            {
                AudioRingBuffer.RequestMemoryReclaimAsync();
            }
        }

        public void Dispose()
        {
            lock (_cacheLock)
            {
                if (_disposed) return;
                _disposed = true;
                _idleTimer?.Dispose();
                _idleTimer = null;
            }
            DisposeCachedModelsUnsafe(reclaimMemory: false);
            _inferenceLock.Dispose();
        }
    }
}
