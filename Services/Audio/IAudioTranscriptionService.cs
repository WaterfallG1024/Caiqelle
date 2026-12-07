using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace Caiqelle.Services.Audio
{
    /// <summary>
    /// タイムスタンプ付きの文字起こしセグメント
    /// </summary>
    public sealed record AudioTranscriptSegment(TimeSpan Start, TimeSpan End, string Text)
    {
        public string TimestampLabel => $"[{FormatMmSs(Start)} - {FormatMmSs(End)}]";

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
                .Select(s => s.Text.Trim())
                .Where(t => !string.IsNullOrEmpty(t)));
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
                sb.Append(seg.TimestampLabel).Append(' ').Append(trimmed);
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
                sb.AppendLine(trimmed);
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
    /// 音声リワインドのクリップを文字起こしするための拡張インターフェース。
    /// </summary>
    public interface IAudioTranscriptionService
    {
        /// <summary>現在の環境で文字起こし機能が利用可能かどうか</summary>
        bool IsAvailable { get; }

        /// <summary>利用不可時の案内メッセージ</summary>
        string UnavailableReason { get; }

        /// <summary>切り出した音声クリップを文字起こしする</summary>
        Task<AudioTranscriptionResult> TranscribeAsync(
            AudioClipSnapshot clip,
            AudioTranscriptionLanguage language = AudioTranscriptionLanguage.Japanese,
            Action<AudioTranscriptSegment>? onSegment = null,
            IProgress<double>? progress = null,
            CancellationToken cancellationToken = default);
    }

    /// <summary>
    /// フォールバック用プレースホルダー実装
    /// </summary>
    public sealed class StubAudioTranscriptionService : IAudioTranscriptionService
    {
        public bool IsAvailable => false;

        public string UnavailableReason => "文字起こし機能は現在利用できません。";

        public Task<AudioTranscriptionResult> TranscribeAsync(
            AudioClipSnapshot clip,
            AudioTranscriptionLanguage language = AudioTranscriptionLanguage.Japanese,
            Action<AudioTranscriptSegment>? onSegment = null,
            IProgress<double>? progress = null,
            CancellationToken cancellationToken = default)
        {
            throw new NotSupportedException(UnavailableReason);
        }
    }
}
