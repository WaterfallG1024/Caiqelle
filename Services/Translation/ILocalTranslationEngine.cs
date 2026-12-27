using System;
using System.Threading;
using System.Threading.Tasks;

namespace Caiqelle.Services.Translation
{
    /// <summary>
    /// 完全ローカル機械翻訳エンジンの抽象契約。
    /// v0.6.0 で M2M100-418M (MIT) ONNX Runtime 推論実装を差し替えることで上位ロジックをそのまま稼働できる。
    /// </summary>
    public interface ILocalTranslationEngine : IDisposable
    {
        string EngineId { get; }
        bool IsModelInstalled { get; }
        bool IsLoaded { get; }

        Task<TranslationStatus> EnsureLoadedAsync(CancellationToken cancellationToken = default);

        Task<TranslationChunkResult> TranslateChunkAsync(
            string text,
            TranslationLanguage sourceLanguage,
            TranslationLanguage targetLanguage,
            CancellationToken cancellationToken = default);

        void Unload();
    }

    /// <summary>
    /// v0.5.x 先行基盤用の M2M100-418M (MIT) ONNX エンジンスタブ。
    /// モデルの配置状態検証のみを実施し、実際の ONNX セッション推論は v0.6.0 で実装する。
    /// </summary>
    public sealed class M2M100OnnxTranslationEngineStub : ILocalTranslationEngine
    {
        private readonly TranslationModelManager _modelManager;

        public string EngineId => "m2m100-418m-int8-stub";
        public bool IsModelInstalled => _modelManager.IsModelDownloaded;
        public bool IsLoaded => false;

        public M2M100OnnxTranslationEngineStub(TranslationModelManager modelManager)
        {
            _modelManager = modelManager ?? throw new ArgumentNullException(nameof(modelManager));
        }

        public Task<TranslationStatus> EnsureLoadedAsync(CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!_modelManager.IsModelDownloaded)
            {
                return Task.FromResult(TranslationStatus.ModelNotInstalled);
            }
            return Task.FromResult(TranslationStatus.EngineNotImplemented);
        }

        public Task<TranslationChunkResult> TranslateChunkAsync(
            string text,
            TranslationLanguage sourceLanguage,
            TranslationLanguage targetLanguage,
            CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!_modelManager.IsModelDownloaded)
            {
                return Task.FromResult(new TranslationChunkResult(
                    TranslationStatus.ModelNotInstalled,
                    string.Empty,
                    "ローカル翻訳モデルがダウンロードされていません。"));
            }

            return Task.FromResult(new TranslationChunkResult(
                TranslationStatus.EngineNotImplemented,
                string.Empty,
                "ローカル翻訳推論エンジン本体は v0.6.0 で有効化される予定です。"));
        }

        public void Unload()
        {
            // スタブのため保持セッションなし
        }

        public void Dispose()
        {
            Unload();
        }
    }
}
