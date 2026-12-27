using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Windows.Graphics.Imaging;

namespace Caiqelle.Services.Translation
{
    /// <summary>
    /// UI・キャプチャ・クリップボード連携から呼び出される完全ローカル翻訳ファサードサービス
    /// </summary>
    public interface ITranslationService : IDisposable
    {
        bool IsModelDownloaded { get; }
        bool IsEngineLoaded { get; }

        long GetDownloadedModelSizeBytes();
        IReadOnlyList<string> GetMissingModelFiles();
        Task DownloadModelAsync(IProgress<double>? progress = null, CancellationToken cancellationToken = default);
        bool DeleteModel();
        void UnloadEngine();
        void ClearCache();

        Task<TranslationResult> TranslateTextAsync(
            TranslationRequest request,
            CancellationToken cancellationToken = default);

        Task<ScreenTranslationResult> TranslateOcrLinesAsync(
            IReadOnlyList<OcrLineBox> ocrLines,
            TranslationLanguage sourceLanguage = TranslationLanguage.Auto,
            TranslationLanguage targetLanguage = TranslationLanguage.Japanese,
            bool autoFlipSameLanguage = false,
            CancellationToken cancellationToken = default);

        Task<ScreenTranslationResult> TranslateImageAsync(
            byte[] imageBytes,
            TranslationLanguage sourceLanguage = TranslationLanguage.Auto,
            TranslationLanguage targetLanguage = TranslationLanguage.Japanese,
            bool autoFlipSameLanguage = false,
            CancellationToken cancellationToken = default);

        Task<ScreenTranslationResult> TranslateImageAsync(
            SoftwareBitmap softwareBitmap,
            TranslationLanguage sourceLanguage = TranslationLanguage.Auto,
            TranslationLanguage targetLanguage = TranslationLanguage.Japanese,
            bool autoFlipSameLanguage = false,
            CancellationToken cancellationToken = default);
    }
}
