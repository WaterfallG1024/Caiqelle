using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Whisper.net;

namespace Caiqelle.Services.Audio
{
    /// <summary>
    /// Whisper.net による完全ローカル音声文字起こしサービス。
    /// 推論完了後は即座に WhisperFactory を破棄してモデル分のメモリを OS へ返却する。
    /// </summary>
    public sealed class WhisperTranscriptionService : IAudioTranscriptionService
    {
        private readonly WhisperModelManager _modelManager;

        public bool IsAvailable => true;
        public string UnavailableReason => string.Empty;

        public WhisperTranscriptionService(WhisperModelManager modelManager)
        {
            _modelManager = modelManager;
        }

        public Task<AudioTranscriptionResult> TranscribeAsync(
            AudioClipSnapshot clip,
            AudioTranscriptionLanguage language = AudioTranscriptionLanguage.Japanese,
            Action<AudioTranscriptSegment>? onSegment = null,
            IProgress<double>? progress = null,
            CancellationToken cancellationToken = default)
        {
            if (clip == null || clip.PcmBytes.Length == 0)
            {
                return Task.FromResult(new AudioTranscriptionResult(string.Empty, Array.Empty<AudioTranscriptSegment>(), string.Empty));
            }

            if (!_modelManager.IsModelDownloaded)
            {
                throw new FileNotFoundException("音声認識モデルが見つかりません。先にモデルをダウンロードしてください。", _modelManager.ModelFilePath);
            }

            return Task.Run(async () =>
            {
                try
                {
                    cancellationToken.ThrowIfCancellationRequested();

                    float[] mono16k = clip.To16kHzMonoFloat();
                    if (mono16k.Length == 0)
                    {
                        return new AudioTranscriptionResult(string.Empty, Array.Empty<AudioTranscriptSegment>(), string.Empty);
                    }

                    double totalSeconds = Math.Max(0.1, mono16k.Length / 16000.0);
                    string langCode = language switch
                    {
                        AudioTranscriptionLanguage.English => "en",
                        AudioTranscriptionLanguage.Auto => "auto",
                        _ => "ja"
                    };

                    int threads = Math.Clamp(Environment.ProcessorCount / 2, 1, 8);

                    using var factory = WhisperFactory.FromPath(_modelManager.ModelFilePath);
                    using var processor = factory.CreateBuilder()
                        .WithLanguage(langCode)
                        .WithThreads(threads)
                        .Build();

                    var segments = new List<AudioTranscriptSegment>();
                    var fullTextBuilder = new StringBuilder();
                    string detectedLang = langCode;

                    await foreach (var data in processor.ProcessAsync(mono16k, cancellationToken).ConfigureAwait(false))
                    {
                        cancellationToken.ThrowIfCancellationRequested();
                        string text = data.Text?.Trim() ?? string.Empty;
                        if (string.IsNullOrEmpty(text)) continue;

                        if (!string.IsNullOrWhiteSpace(data.Language))
                        {
                            detectedLang = data.Language;
                        }

                        var seg = new AudioTranscriptSegment(data.Start, data.End, text);
                        segments.Add(seg);
                        if (fullTextBuilder.Length > 0) fullTextBuilder.AppendLine();
                        fullTextBuilder.Append(text);

                        onSegment?.Invoke(seg);
                        progress?.Report(Math.Clamp(data.End.TotalSeconds / totalSeconds, 0.0, 0.99));
                    }

                    progress?.Report(1.0);
                    return new AudioTranscriptionResult(fullTextBuilder.ToString(), segments, detectedLang);
                }
                finally
                {
                    // 推論完了・キャンセル後にモデル展開分のメモリを速やかに返却
                    AudioRingBuffer.RequestMemoryReclaimAsync();
                }
            }, cancellationToken);
        }
    }
}
