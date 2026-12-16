using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace Caiqelle.Services.Audio
{
    /// <summary>
    /// タイムスタンプおよび話者ラベル付きの文字起こしセグメント
    /// </summary>
    public sealed record AudioTranscriptSegment(TimeSpan Start, TimeSpan End, string Text, string Speaker = "")
    {
        public bool HasSpeaker => !string.IsNullOrWhiteSpace(Speaker);
        public bool IsSelfSpeaker => string.Equals(Speaker, "自分", StringComparison.Ordinal);
        public string SpeakerBadge => HasSpeaker ? Speaker : string.Empty;
        public string ShortTimeLabel => FormatMmSs(Start);
        public string TimestampLabel => $"[{FormatMmSs(Start)} - {FormatMmSs(End)}]";

        /// <summary>
        /// 同一話者の連続発話を自然な一続きのテキストとして結合した新しいセグメントを返す。
        /// 直前発話が終止表現なら句点「。」、途中切れなら読点「、」で自然に連結する。
        /// </summary>
        public AudioTranscriptSegment AppendContinuation(AudioTranscriptSegment next)
        {
            string left = Text.TrimEnd();
            string right = JapaneseTextNormalizer.InsertSentenceLineBreaks(next.Text.TrimStart());
            if (string.IsNullOrEmpty(left))
            {
                return this with { End = next.End > End ? next.End : End, Text = right };
            }
            if (string.IsNullOrEmpty(right))
            {
                return this with { End = next.End > End ? next.End : End };
            }

            // 発話間の無音が 1.5 秒以上空いている場合は意味の区切りとして改行する
            bool hasMeaningfulPause = (next.Start - End) >= TimeSpan.FromSeconds(1.5);
            char lastChar = left[^1];
            bool endsWithSentenceMark = lastChar is '。' or '！' or '？' or '!' or '?';

            string mergedText;
            if (endsWithSentenceMark)
            {
                mergedText = $"{left}\n{right}";
            }
            else if (JapaneseTextNormalizer.ShouldEndWithPeriod(left))
            {
                mergedText = $"{left}。\n{right}";
            }
            else if (hasMeaningfulPause)
            {
                mergedText = lastChar is '、' or ',' ? $"{left}\n{right}" : $"{left}。\n{right}";
            }
            else if (JapaneseTextNormalizer.HasTerminalPunctuation(left) || lastChar == ' ')
            {
                mergedText = $"{left}{right}";
            }
            else
            {
                mergedText = $"{left}、{right}";
            }

            return this with
            {
                End = next.End > End ? next.End : End,
                Text = mergedText
            };
        }

        private static string FormatMmSs(TimeSpan ts)
        {
            if (ts < TimeSpan.Zero) ts = TimeSpan.Zero;
            int totalSec = (int)Math.Floor(ts.TotalSeconds);
            return $"{totalSec / 60:00}:{totalSec % 60:00}";
        }
    }

    /// <summary>
    /// 文字起こし結果モデル（プレーンテキスト・タイムスタンプ付き・SRT 形式への変換に対応）
    /// </summary>
    public sealed record AudioTranscriptionResult(
        string FullText,
        IReadOnlyList<AudioTranscriptSegment> Segments,
        string DetectedLanguage)
    {
        public string FormatPlainText()
        {
            if (Segments.Count == 0) return FullText.Trim();
            return string.Join(Environment.NewLine, Segments
                .Where(s => !string.IsNullOrWhiteSpace(s.Text))
                .Select(s => s.HasSpeaker ? $"[{s.Speaker}] {s.Text.Trim()}" : s.Text.Trim()));
        }

        public string FormatTimestampedText()
        {
            if (Segments.Count == 0) return FullText.Trim();
            var sb = new StringBuilder();
            foreach (var seg in Segments)
            {
                string trimmed = seg.Text.Trim();
                if (string.IsNullOrEmpty(trimmed)) continue;
                if (sb.Length > 0) sb.AppendLine();
                sb.Append(seg.TimestampLabel).Append(' ');
                if (seg.HasSpeaker) sb.Append('[').Append(seg.Speaker).Append("] ");
                sb.Append(trimmed);
            }
            return sb.ToString();
        }

        public string FormatSrt()
        {
            var sb = new StringBuilder();
            int index = 1;
            foreach (var seg in Segments)
            {
                string trimmed = seg.Text.Trim();
                if (string.IsNullOrEmpty(trimmed)) continue;
                sb.AppendLine(index.ToString());
                sb.Append(FormatSrtTime(seg.Start)).Append(" --> ").AppendLine(FormatSrtTime(seg.End));
                if (seg.HasSpeaker)
                {
                    sb.Append('[').Append(seg.Speaker).Append("] ").AppendLine(trimmed);
                }
                else
                {
                    sb.AppendLine(trimmed);
                }
                sb.AppendLine();
                index++;
            }
            return sb.ToString();
        }

        private static string FormatSrtTime(TimeSpan ts)
        {
            if (ts < TimeSpan.Zero) ts = TimeSpan.Zero;
            return $"{(int)ts.TotalHours:00}:{ts.Minutes:00}:{ts.Seconds:00},{ts.Milliseconds:000}";
        }
    }

    /// <summary>
    /// 音声リワインドのクリップを文字起こし・話者識別するための拡張インターフェース。
    /// </summary>
    public interface IAudioTranscriptionService
    {
        /// <summary>現在の環境で文字起こし機能が利用可能かどうか</summary>
        bool IsAvailable { get; }

        /// <summary>利用不可時の案内メッセージ</summary>
        string UnavailableReason { get; }

        /// <summary>現在稼働中の推論バックエンド名</summary>
        string ActiveBackendName { get; }

        /// <summary>AIモデルがすでにメモリにロード済みかどうか</summary>
        bool IsModelLoaded { get; }

        /// <summary>モデルをバックグラウンドで事前ロードし、初回推論の待機をなくす</summary>
        Task WarmupAsync(CancellationToken cancellationToken = default);

        /// <summary>切り出した音声クリップを文字起こし＋話者識別する</summary>
        Task<AudioTranscriptionResult> TranscribeAsync(
            AudioClipSnapshot clip,
            AudioTranscriptionLanguage language = AudioTranscriptionLanguage.Japanese,
            Action<AudioTranscriptSegment>? onSegment = null,
            IProgress<double>? progress = null,
            CancellationToken cancellationToken = default,
            TranscriptionAccuracyMode? accuracyMode = null);

        /// <summary>指定された音声ファイル（WAV / M4A / MP3）を読み込んで文字起こし＋話者識別する</summary>
        Task<AudioTranscriptionResult> TranscribeAudioFileAsync(
            string filePath,
            AudioTranscriptionLanguage language = AudioTranscriptionLanguage.Japanese,
            Action<AudioTranscriptSegment>? onSegment = null,
            IProgress<double>? progress = null,
            CancellationToken cancellationToken = default,
            TranscriptionAccuracyMode? accuracyMode = null);

        /// <summary>ライブ文字起こしのスライディングウィンドウ（16kHz Mono 済み）を推論する（highAccuracy=true で高精度デコード）</summary>
        Task<string> TranscribeLiveWindowAsync(
            float[] mono16k,
            AudioTranscriptionLanguage language = AudioTranscriptionLanguage.Japanese,
            bool highAccuracy = false,
            CancellationToken cancellationToken = default,
            TranscriptionAccuracyMode? accuracyMode = null);

        /// <summary>ライブ確定発話の話者ラベルを判定する（両方モード時の自分判定＋3D-Speaker 声紋識別）</summary>
        Task<string> IdentifyLiveSpeakerAsync(
            float[] mono16k,
            AudioCaptureSource source,
            float avgMicRatio,
            CancellationToken cancellationToken = default);

        /// <summary>ライブ話者識別セッションのクラスタ履歴をリセットする</summary>
        void ResetLiveSpeakerSession();

        /// <summary>ユーザー辞書（ホットワード）変更時に高精度 Recognizer を再反映する</summary>
        void ReloadHotwords();

        /// <summary>メモリにキャッシュしている音声認識・話者識別モデルを即座に解放する</summary>
        void ReleaseCachedModel();
    }

    /// <summary>
    /// フォールバック用プレースホルダー実装
    /// </summary>
    public sealed class StubAudioTranscriptionService : IAudioTranscriptionService
    {
        public bool IsAvailable => false;
        public string UnavailableReason => "文字起こし機能は現在利用できません。";
        public string ActiveBackendName => "未稼働";
        public bool IsModelLoaded => false;

        public Task WarmupAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;

        public Task<AudioTranscriptionResult> TranscribeAsync(
            AudioClipSnapshot clip,
            AudioTranscriptionLanguage language = AudioTranscriptionLanguage.Japanese,
            Action<AudioTranscriptSegment>? onSegment = null,
            IProgress<double>? progress = null,
            CancellationToken cancellationToken = default,
            TranscriptionAccuracyMode? accuracyMode = null)
        {
            throw new NotSupportedException(UnavailableReason);
        }

        public Task<AudioTranscriptionResult> TranscribeAudioFileAsync(
            string filePath,
            AudioTranscriptionLanguage language = AudioTranscriptionLanguage.Japanese,
            Action<AudioTranscriptSegment>? onSegment = null,
            IProgress<double>? progress = null,
            CancellationToken cancellationToken = default,
            TranscriptionAccuracyMode? accuracyMode = null)
        {
            throw new NotSupportedException(UnavailableReason);
        }

        public Task<string> TranscribeLiveWindowAsync(
            float[] mono16k,
            AudioTranscriptionLanguage language = AudioTranscriptionLanguage.Japanese,
            bool highAccuracy = false,
            CancellationToken cancellationToken = default,
            TranscriptionAccuracyMode? accuracyMode = null)
        {
            return Task.FromResult(string.Empty);
        }

        public Task<string> IdentifyLiveSpeakerAsync(
            float[] mono16k,
            AudioCaptureSource source,
            float avgMicRatio,
            CancellationToken cancellationToken = default)
        {
            return Task.FromResult(string.Empty);
        }

        public void ResetLiveSpeakerSession() { }
        public void ReloadHotwords() { }
        public void ReleaseCachedModel() { }
    }
}
