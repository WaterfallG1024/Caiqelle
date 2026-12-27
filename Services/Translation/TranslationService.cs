using System;
using System.Collections.Generic;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Windows.Graphics.Imaging;

namespace Caiqelle.Services.Translation
{
    /// <summary>
    /// 言語自動判定・長文チャンク分割・LRU キャッシュ・座標付き OCR 段落翻訳を統合する
    /// 完全ローカル翻訳サービス
    /// </summary>
    public sealed class TranslationService : ITranslationService
    {
        public const int MaxInputTextLength = 20000;
        public const int MaxCacheEntries = 256;

        private readonly ILocalTranslationEngine _engine;
        private readonly TranslationModelManager _modelManager;
        private readonly OcrService? _ocrService;
        private readonly SemaphoreSlim _inferenceLock = new(1, 1);

        private readonly object _cacheLock = new();
        private readonly Dictionary<CacheKey, LinkedListNode<CacheEntry>> _cacheMap = new();
        private readonly LinkedList<CacheEntry> _cacheOrder = new();
        private int _disposedState;

        private readonly record struct CacheKey(
            TranslationLanguage Source,
            TranslationLanguage Target,
            bool PreserveLineBreaks,
            string Text);

        private sealed record CacheEntry(CacheKey Key, string TranslatedText);

        public bool IsModelDownloaded => _modelManager.IsModelDownloaded;
        public bool IsEngineLoaded => _engine.IsLoaded;

        [Microsoft.Extensions.DependencyInjection.ActivatorUtilitiesConstructor]
        public TranslationService(
            ILocalTranslationEngine engine,
            TranslationModelManager modelManager,
            OcrService? ocrService = null)
        {
            _engine = engine ?? throw new ArgumentNullException(nameof(engine));
            _modelManager = modelManager ?? throw new ArgumentNullException(nameof(modelManager));
            _ocrService = ocrService;
        }

        public long GetDownloadedModelSizeBytes() => _modelManager.GetDownloadedModelSizeBytes();

        public IReadOnlyList<string> GetMissingModelFiles() => _modelManager.GetMissingFiles();

        public Task DownloadModelAsync(IProgress<double>? progress = null, CancellationToken cancellationToken = default)
            => _modelManager.DownloadModelAsync(progress, cancellationToken);

        public bool DeleteModel()
        {
            UnloadEngine();
            ClearCache();
            return _modelManager.DeleteModel();
        }

        public void UnloadEngine()
        {
            _engine.Unload();
        }

        public void ClearCache()
        {
            lock (_cacheLock)
            {
                _cacheMap.Clear();
                _cacheOrder.Clear();
            }
        }

        public async Task<TranslationResult> TranslateTextAsync(
            TranslationRequest request,
            CancellationToken cancellationToken = default)
        {
            if (Volatile.Read(ref _disposedState) != 0)
            {
                return new TranslationResult(
                    TranslationStatus.Failed,
                    request?.Text ?? string.Empty,
                    string.Empty,
                    TranslationLanguage.Auto,
                    TranslationLanguage.Japanese,
                    ErrorMessage: "翻訳サービスは既に破棄されています。");
            }

            string rawText = request?.Text ?? string.Empty;
            if (string.IsNullOrWhiteSpace(rawText))
            {
                return new TranslationResult(
                    TranslationStatus.EmptyInput,
                    rawText,
                    string.Empty,
                    TranslationLanguage.Auto,
                    request?.TargetLanguage ?? TranslationLanguage.Japanese);
            }

            if (rawText.Length > MaxInputTextLength)
            {
                rawText = rawText[..MaxInputTextLength];
            }

            TranslationLanguage detectedSource = request!.SourceLanguage == TranslationLanguage.Auto
                ? LanguageDetector.Detect(rawText)
                : request.SourceLanguage;

            TranslationLanguage effectiveTarget = LanguageDetector.ResolveEffectiveTargetLanguage(
                detectedSource,
                request.TargetLanguage,
                request.AutoFlipSameLanguage);

            if (!TextChunker.IsTranslatableText(rawText) || detectedSource == effectiveTarget)
            {
                return new TranslationResult(
                    TranslationStatus.SameLanguageSkipped,
                    rawText,
                    rawText,
                    detectedSource,
                    effectiveTarget);
            }

            var cacheKey = new CacheKey(detectedSource, effectiveTarget, request.PreserveLineBreaks, rawText);
            if (TryGetCache(cacheKey, out string cachedTranslation))
            {
                return new TranslationResult(
                    TranslationStatus.Succeeded,
                    rawText,
                    cachedTranslation,
                    detectedSource,
                    effectiveTarget,
                    FromCache: true);
            }

            try
            {
                cancellationToken.ThrowIfCancellationRequested();

                await _inferenceLock.WaitAsync(cancellationToken).ConfigureAwait(false);
                try
                {
                    var loadStatus = await _engine.EnsureLoadedAsync(cancellationToken).ConfigureAwait(false);
                    if (loadStatus != TranslationStatus.Succeeded)
                    {
                        return new TranslationResult(
                            loadStatus,
                            rawText,
                            string.Empty,
                            detectedSource,
                            effectiveTarget,
                            ErrorMessage: BuildStatusMessage(loadStatus));
                    }

                    var paragraphs = TextChunker.SplitIntoParagraphChunks(rawText, request.PreserveLineBreaks);
                    var outputBuilder = new StringBuilder(rawText.Length);

                    for (int p = 0; p < paragraphs.Count; p++)
                    {
                        cancellationToken.ThrowIfCancellationRequested();
                        if (p > 0)
                        {
                            outputBuilder.Append('\n');
                        }

                        var para = paragraphs[p];
                        if (para.IsBlankLine) continue;

                        var paraBuilder = new StringBuilder();
                        foreach (string chunk in para.Chunks)
                        {
                            cancellationToken.ThrowIfCancellationRequested();

                            string translatedPiece;
                            if (!TextChunker.IsTranslatableText(chunk))
                            {
                                translatedPiece = chunk;
                            }
                            else
                            {
                                var chunkResult = await _engine
                                    .TranslateChunkAsync(chunk, detectedSource, effectiveTarget, cancellationToken)
                                    .ConfigureAwait(false);

                                if (chunkResult.Status != TranslationStatus.Succeeded)
                                {
                                    return new TranslationResult(
                                        chunkResult.Status,
                                        rawText,
                                        string.Empty,
                                        detectedSource,
                                        effectiveTarget,
                                        ErrorMessage: chunkResult.ErrorMessage ?? BuildStatusMessage(chunkResult.Status));
                                }
                                translatedPiece = chunkResult.TranslatedText ?? string.Empty;
                            }

                            if (paraBuilder.Length > 0 && translatedPiece.Length > 0 &&
                                TextChunker.NeedsSpaceBetween(paraBuilder[^1], translatedPiece[0]))
                            {
                                paraBuilder.Append(' ');
                            }
                            paraBuilder.Append(translatedPiece);
                        }

                        outputBuilder.Append(paraBuilder);
                    }

                    string finalTranslated = outputBuilder.ToString();
                    PutCache(cacheKey, finalTranslated);

                    return new TranslationResult(
                        TranslationStatus.Succeeded,
                        rawText,
                        finalTranslated,
                        detectedSource,
                        effectiveTarget,
                        FromCache: false);
                }
                finally
                {
                    _inferenceLock.Release();
                }
            }
            catch (OperationCanceledException)
            {
                return new TranslationResult(
                    TranslationStatus.Cancelled,
                    rawText,
                    string.Empty,
                    detectedSource,
                    effectiveTarget);
            }
            catch (Exception ex)
            {
                return new TranslationResult(
                    TranslationStatus.Failed,
                    rawText,
                    string.Empty,
                    detectedSource,
                    effectiveTarget,
                    ErrorMessage: ex.Message);
            }
        }

        public async Task<ScreenTranslationResult> TranslateOcrLinesAsync(
            IReadOnlyList<OcrLineBox> ocrLines,
            TranslationLanguage sourceLanguage = TranslationLanguage.Auto,
            TranslationLanguage targetLanguage = TranslationLanguage.Japanese,
            bool autoFlipSameLanguage = false,
            CancellationToken cancellationToken = default)
        {
            if (ocrLines == null || ocrLines.Count == 0)
            {
                return new ScreenTranslationResult(
                    TranslationStatus.EmptyInput,
                    Array.Empty<TranslatedBlock>(),
                    string.Empty,
                    string.Empty);
            }

            var groupedBlocks = OcrBlockGrouper.GroupLines(ocrLines);
            if (groupedBlocks.Count == 0)
            {
                return new ScreenTranslationResult(
                    TranslationStatus.EmptyInput,
                    Array.Empty<TranslatedBlock>(),
                    string.Empty,
                    string.Empty);
            }

            var translatedBlocks = new List<TranslatedBlock>(groupedBlocks.Count);
            var origAll = new StringBuilder();
            var transAll = new StringBuilder();
            bool anySucceeded = false;

            foreach (var block in groupedBlocks)
            {
                cancellationToken.ThrowIfCancellationRequested();

                var req = new TranslationRequest(
                    block.Text,
                    sourceLanguage,
                    targetLanguage,
                    PreserveLineBreaks: false,
                    AutoFlipSameLanguage: autoFlipSameLanguage);

                var res = await TranslateTextAsync(req, cancellationToken).ConfigureAwait(false);

                // モデル未導入・エンジン未実装・キャンセル等の致命的／全体ステータスは即座に打ち切る
                if (res.Status is TranslationStatus.ModelNotInstalled
                    or TranslationStatus.EngineNotImplemented
                    or TranslationStatus.Cancelled)
                {
                    return new ScreenTranslationResult(
                        res.Status,
                        translatedBlocks,
                        origAll.ToString(),
                        transAll.ToString(),
                        res.ErrorMessage);
                }

                if (res.Status == TranslationStatus.Succeeded)
                {
                    anySucceeded = true;
                }

                translatedBlocks.Add(new TranslatedBlock(
                    block.Text,
                    res.IsSuccess ? res.TranslatedText : block.Text,
                    block.Bounds,
                    res.DetectedSourceLanguage,
                    res.EffectiveTargetLanguage,
                    res.Status,
                    res.FromCache,
                    res.ErrorMessage));

                if (origAll.Length > 0) origAll.Append('\n');
                origAll.Append(block.Text);

                if (transAll.Length > 0) transAll.Append('\n');
                transAll.Append(res.IsSuccess ? res.TranslatedText : block.Text);
            }

            var overallStatus = anySucceeded ? TranslationStatus.Succeeded : TranslationStatus.SameLanguageSkipped;
            return new ScreenTranslationResult(
                overallStatus,
                translatedBlocks,
                origAll.ToString(),
                transAll.ToString());
        }

        public async Task<ScreenTranslationResult> TranslateImageAsync(
            byte[] imageBytes,
            TranslationLanguage sourceLanguage = TranslationLanguage.Auto,
            TranslationLanguage targetLanguage = TranslationLanguage.Japanese,
            bool autoFlipSameLanguage = false,
            CancellationToken cancellationToken = default)
        {
            if (_ocrService == null)
            {
                return new ScreenTranslationResult(
                    TranslationStatus.Failed,
                    Array.Empty<TranslatedBlock>(),
                    string.Empty,
                    string.Empty,
                    "OCR サービスが利用できません。");
            }
            if (imageBytes == null || imageBytes.Length == 0)
            {
                return new ScreenTranslationResult(
                    TranslationStatus.EmptyInput,
                    Array.Empty<TranslatedBlock>(),
                    string.Empty,
                    string.Empty);
            }

            var lines = await _ocrService.ExtractLinesWithBoundsAsync(imageBytes).ConfigureAwait(false);
            return await TranslateOcrLinesAsync(lines, sourceLanguage, targetLanguage, autoFlipSameLanguage, cancellationToken).ConfigureAwait(false);
        }

        public async Task<ScreenTranslationResult> TranslateImageAsync(
            SoftwareBitmap softwareBitmap,
            TranslationLanguage sourceLanguage = TranslationLanguage.Auto,
            TranslationLanguage targetLanguage = TranslationLanguage.Japanese,
            bool autoFlipSameLanguage = false,
            CancellationToken cancellationToken = default)
        {
            if (_ocrService == null)
            {
                return new ScreenTranslationResult(
                    TranslationStatus.Failed,
                    Array.Empty<TranslatedBlock>(),
                    string.Empty,
                    string.Empty,
                    "OCR サービスが利用できません。");
            }
            if (softwareBitmap == null)
            {
                return new ScreenTranslationResult(
                    TranslationStatus.EmptyInput,
                    Array.Empty<TranslatedBlock>(),
                    string.Empty,
                    string.Empty);
            }

            var lines = await _ocrService.ExtractLinesWithBoundsAsync(softwareBitmap).ConfigureAwait(false);
            return await TranslateOcrLinesAsync(lines, sourceLanguage, targetLanguage, autoFlipSameLanguage, cancellationToken).ConfigureAwait(false);
        }

        private bool TryGetCache(CacheKey key, out string translatedText)
        {
            lock (_cacheLock)
            {
                if (_cacheMap.TryGetValue(key, out var node))
                {
                    _cacheOrder.Remove(node);
                    _cacheOrder.AddFirst(node);
                    translatedText = node.Value.TranslatedText;
                    return true;
                }
            }
            translatedText = string.Empty;
            return false;
        }

        private void PutCache(CacheKey key, string translatedText)
        {
            lock (_cacheLock)
            {
                if (_cacheMap.TryGetValue(key, out var existing))
                {
                    _cacheOrder.Remove(existing);
                    _cacheMap.Remove(key);
                }

                var node = new LinkedListNode<CacheEntry>(new CacheEntry(key, translatedText));
                _cacheOrder.AddFirst(node);
                _cacheMap[key] = node;

                while (_cacheMap.Count > MaxCacheEntries && _cacheOrder.Last != null)
                {
                    var oldest = _cacheOrder.Last;
                    _cacheOrder.RemoveLast();
                    _cacheMap.Remove(oldest.Value.Key);
                }
            }
        }

        private static string BuildStatusMessage(TranslationStatus status) => status switch
        {
            TranslationStatus.ModelNotInstalled => "ローカル翻訳モデルがダウンロードされていません。",
            TranslationStatus.EngineNotImplemented => "ローカル翻訳推論エンジン本体は v0.6.0 で有効化される予定です。",
            TranslationStatus.Cancelled => "翻訳処理がキャンセルされました。",
            _ => "翻訳処理に失敗しました。"
        };

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposedState, 1) != 0) return;
            ClearCache();
            _engine.Dispose();
            _inferenceLock.Dispose();
        }
    }
}
