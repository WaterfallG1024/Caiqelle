using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace Caiqelle.Services.Audio
{
    /// <summary>
    /// タイムスタンプ付きの文字起こしセグメント（将来の Whisper / ONNX / API 連携用）
    /// </summary>
    public sealed record AudioTranscriptSegment(TimeSpan Start, TimeSpan End, string Text);

    /// <summary>
    /// 文字起こし結果モデル
    /// </summary>
    public sealed record AudioTranscriptionResult(
        string FullText,
        IReadOnlyList<AudioTranscriptSegment> Segments,
        string DetectedLanguage);

    /// <summary>
    /// 音声リワインドのクリップを文字起こしするための拡張インターフェース。
    /// 将来的にローカル Whisper (ONNX) やクラウド音声認識プロバイダーを DI 差し替えで接続できる。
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
            CancellationToken cancellationToken = default);
    }

    /// <summary>
    /// 初期リリース（v0.4.0 試験導入）向けのプレースホルダー実装
    /// </summary>
    public sealed class StubAudioTranscriptionService : IAudioTranscriptionService
    {
        public bool IsAvailable => false;

        public string UnavailableReason => "文字起こし機能は今後のアップデートで対応予定です。";

        public Task<AudioTranscriptionResult> TranscribeAsync(
            AudioClipSnapshot clip,
            CancellationToken cancellationToken = default)
        {
            throw new NotSupportedException(UnavailableReason);
        }
    }
}
