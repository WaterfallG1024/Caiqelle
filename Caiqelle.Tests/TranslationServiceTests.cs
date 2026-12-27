using System;
using System.Collections.Generic;
using System.Drawing;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using Caiqelle.Services;
using Caiqelle.Services.Translation;
using Xunit;

namespace Caiqelle.Tests
{
    public class TranslationServiceTests
    {
        private sealed class FakeTranslationEngine : ILocalTranslationEngine
        {
            public string EngineId => "fake-test-engine";
            public bool IsModelInstalled { get; set; } = true;
            public bool IsLoaded { get; private set; }
            public int TranslateCallCount { get; private set; }
            public TranslationStatus ForcedLoadStatus { get; set; } = TranslationStatus.Succeeded;

            public Task<TranslationStatus> EnsureLoadedAsync(CancellationToken cancellationToken = default)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (!IsModelInstalled) return Task.FromResult(TranslationStatus.ModelNotInstalled);
                if (ForcedLoadStatus != TranslationStatus.Succeeded) return Task.FromResult(ForcedLoadStatus);
                IsLoaded = true;
                return Task.FromResult(TranslationStatus.Succeeded);
            }

            public Task<TranslationChunkResult> TranslateChunkAsync(
                string text,
                TranslationLanguage sourceLanguage,
                TranslationLanguage targetLanguage,
                CancellationToken cancellationToken = default)
            {
                cancellationToken.ThrowIfCancellationRequested();
                TranslateCallCount++;
                string srcCode = TranslationLanguageCatalog.GetModelLanguageCode(sourceLanguage);
                string dstCode = TranslationLanguageCatalog.GetModelLanguageCode(targetLanguage);
                return Task.FromResult(new TranslationChunkResult(
                    TranslationStatus.Succeeded,
                    $"[{srcCode}->{dstCode}]{text}"));
            }

            public void Unload() => IsLoaded = false;
            public void Dispose() => Unload();
        }

        [Fact]
        public void LanguageDetector_DetectsMajorLanguagesAndResolvesTarget()
        {
            Assert.Equal(TranslationLanguage.Japanese, LanguageDetector.Detect("これはローカル翻訳のテストです。"));
            Assert.Equal(TranslationLanguage.English, LanguageDetector.Detect("Hello, this is a local translation test."));
            Assert.Equal(TranslationLanguage.ChineseSimplified, LanguageDetector.Detect("这是一个本地翻译测试，数据安全非常重要。"));
            Assert.Equal(TranslationLanguage.ChineseTraditional, LanguageDetector.Detect("這是一個本地翻譯測試，數據安全非常重要。"));
            Assert.Equal(TranslationLanguage.Korean, LanguageDetector.Detect("안녕하세요, 로컬 번역 테스트입니다."));
            Assert.Equal(TranslationLanguage.Russian, LanguageDetector.Detect("Привет, это тест локального перевода."));
            Assert.Equal(TranslationLanguage.German, LanguageDetector.Detect("Hallo, das ist ein Test für die lokale Übersetzung."));
            Assert.Equal(TranslationLanguage.French, LanguageDetector.Detect("Bonjour, ceci est un test pour vous avec merci."));
            Assert.Equal(TranslationLanguage.Spanish, LanguageDetector.Detect("Hola, ¿cómo está? Gracias por todo mañana."));

            // M2M100 言語コード・トークン変換
            Assert.Equal("ja", TranslationLanguageCatalog.GetModelLanguageCode(TranslationLanguage.Japanese));
            Assert.Equal("en", TranslationLanguageCatalog.GetModelLanguageCode(TranslationLanguage.English));
            Assert.Equal("__ja__", TranslationLanguageCatalog.GetM2M100LangToken(TranslationLanguage.Japanese));
            Assert.True(TranslationLanguageCatalog.TryFromModelLanguageCode("ko", out var ko));
            Assert.Equal(TranslationLanguage.Korean, ko);

            // 同一言語時の自動反転
            Assert.Equal(
                TranslationLanguage.English,
                LanguageDetector.ResolveEffectiveTargetLanguage(TranslationLanguage.Japanese, TranslationLanguage.Japanese, autoFlipSameLanguage: true));
            Assert.Equal(
                TranslationLanguage.Japanese,
                LanguageDetector.ResolveEffectiveTargetLanguage(TranslationLanguage.English, TranslationLanguage.English, autoFlipSameLanguage: true));
            Assert.Equal(
                TranslationLanguage.Japanese,
                LanguageDetector.ResolveEffectiveTargetLanguage(TranslationLanguage.Japanese, TranslationLanguage.Japanese, autoFlipSameLanguage: false));
        }

        [Fact]
        public void TextChunker_SplitsLongParagraphPreservingSentenceBoundariesAndLineBreaks()
        {
            Assert.False(TextChunker.IsTranslatableText("   "));
            Assert.False(TextChunker.IsTranslatableText("12345-67890"));
            Assert.False(TextChunker.IsTranslatableText("https://example.com/path?q=1"));
            Assert.True(TextChunker.IsTranslatableText("Hello world 123"));
            Assert.True(TextChunker.IsTranslatableText("日本語テキスト"));

            string longParagraph =
                "First sentence is clear and concise. " +
                "Second sentence adds more context for splitting. " +
                "Third sentence ensures the chunk limit is exceeded cleanly.";

            var chunks = TextChunker.SplitSingleParagraph(longParagraph, maxChunkChars: 60);
            Assert.True(chunks.Count >= 3);
            Assert.All(chunks, c => Assert.True(c.Length <= 60));
            Assert.EndsWith(".", chunks[0]);

            var paragraphs = TextChunker.SplitIntoParagraphChunks("Line 1.\n\nLine 2.", preserveLineBreaks: true);
            Assert.Equal(3, paragraphs.Count);
            Assert.False(paragraphs[0].IsBlankLine);
            Assert.True(paragraphs[1].IsBlankLine);
            Assert.False(paragraphs[2].IsBlankLine);
        }

        [Fact]
        public void OcrBlockGrouper_GroupsAdjacentLinesAndSeparatesColumns()
        {
            var lines = new List<OcrLineBox>
            {
                // 左カラム段落（2行）
                new("This is the first line", new Rectangle(20, 20, 200, 18)),
                new("of the left paragraph.", new Rectangle(20, 44, 190, 18)),
                // 右カラム段落（同一 Y 帯だが水平に離れている）
                new("Right column text", new Rectangle(360, 20, 180, 18)),
                // 左カラムの下にある別段落（縦に大きく離れている）
                new("日本語の１行目", new Rectangle(20, 140, 140, 18)),
                new("日本語の２行目", new Rectangle(20, 162, 140, 18))
            };

            var blocks = OcrBlockGrouper.GroupLines(lines);
            Assert.Equal(3, blocks.Count);

            Assert.Equal("This is the first line of the left paragraph.", blocks[0].Text);
            Assert.Equal(new Rectangle(20, 20, 200, 42), blocks[0].Bounds);

            Assert.Equal("Right column text", blocks[1].Text);

            // 日本語行同士は不要な半角スペースなしで結合されること
            Assert.Equal("日本語の１行目日本語の２行目", blocks[2].Text);
            Assert.Equal(new Rectangle(20, 140, 140, 40), blocks[2].Bounds);
        }

        [Fact]
        public async Task TranslationService_TranslatesWithMockEngineUsesLruCacheAndSkipsSameLanguage()
        {
            string tempDir = Path.Combine(Path.GetTempPath(), "CaiqelleTransSvc_" + Guid.NewGuid().ToString("N"));
            try
            {
                var modelMgr = new TranslationModelManager(tempDir);
                var fakeEngine = new FakeTranslationEngine();
                using var service = new TranslationService(fakeEngine, modelMgr);

                // 1. テキスト翻訳（複数段落・空行維持）
                var req = new TranslationRequest("Hello world.\n\nSecond line.", TranslationLanguage.Auto, TranslationLanguage.Japanese, PreserveLineBreaks: true);
                var res1 = await service.TranslateTextAsync(req);

                Assert.Equal(TranslationStatus.Succeeded, res1.Status);
                Assert.True(res1.IsSuccess);
                Assert.False(res1.FromCache);
                Assert.Equal(TranslationLanguage.English, res1.DetectedSourceLanguage);
                Assert.Equal("[en->ja]Hello world.\n\n[en->ja]Second line.", res1.TranslatedText);
                int callsAfterFirst = fakeEngine.TranslateCallCount;
                Assert.Equal(2, callsAfterFirst);

                // 2. 同一リクエストは LRU キャッシュヒットしてエンジンを呼ばないこと
                var res2 = await service.TranslateTextAsync(req);
                Assert.Equal(TranslationStatus.Succeeded, res2.Status);
                Assert.True(res2.FromCache);
                Assert.Equal(res1.TranslatedText, res2.TranslatedText);
                Assert.Equal(callsAfterFirst, fakeEngine.TranslateCallCount);

                // 3. 元言語と訳先言語が同一ならスキップされること
                var sameRes = await service.TranslateTextAsync(new TranslationRequest("すでに日本語の文章です。", TranslationLanguage.Auto, TranslationLanguage.Japanese));
                Assert.Equal(TranslationStatus.SameLanguageSkipped, sameRes.Status);
                Assert.Equal("すでに日本語の文章です。", sameRes.TranslatedText);
                Assert.Equal(callsAfterFirst, fakeEngine.TranslateCallCount);

                // 4. 空入力
                var emptyRes = await service.TranslateTextAsync(new TranslationRequest("   "));
                Assert.Equal(TranslationStatus.EmptyInput, emptyRes.Status);
            }
            finally
            {
                try { if (Directory.Exists(tempDir)) Directory.Delete(tempDir, true); } catch { }
            }
        }

        [Fact]
        public async Task TranslationService_TranslatesOcrBlocksAndHandlesModelNotInstalled()
        {
            string tempDir = Path.Combine(Path.GetTempPath(), "CaiqelleTransOcr_" + Guid.NewGuid().ToString("N"));
            try
            {
                var modelMgr = new TranslationModelManager(tempDir);
                var fakeEngine = new FakeTranslationEngine();
                using var service = new TranslationService(fakeEngine, modelMgr);

                var lines = new List<OcrLineBox>
                {
                    new("Hello from screen", new Rectangle(10, 10, 150, 20)),
                    new("second line", new Rectangle(10, 34, 120, 20)),
                    new("Another block", new Rectangle(10, 120, 130, 20))
                };

                var screenRes = await service.TranslateOcrLinesAsync(lines, TranslationLanguage.Auto, TranslationLanguage.Japanese);
                Assert.Equal(TranslationStatus.Succeeded, screenRes.Status);
                Assert.Equal(2, screenRes.Blocks.Count);
                Assert.Equal("[en->ja]Hello from screen second line", screenRes.Blocks[0].TranslatedText);
                Assert.Equal("[en->ja]Another block", screenRes.Blocks[1].TranslatedText);

                // モデル未導入時は即座に ModelNotInstalled で中断されること
                var stubEngine = new M2M100OnnxTranslationEngineStub(modelMgr);
                using var stubService = new TranslationService(stubEngine, modelMgr);
                var missingRes = await stubService.TranslateOcrLinesAsync(lines, TranslationLanguage.Auto, TranslationLanguage.Japanese);
                Assert.Equal(TranslationStatus.ModelNotInstalled, missingRes.Status);
                Assert.Empty(missingRes.Blocks);
            }
            finally
            {
                try { if (Directory.Exists(tempDir)) Directory.Delete(tempDir, true); } catch { }
            }
        }

        [Fact]
        public async Task TranslationModelManager_ValidatesManualPlacementMissingFilesAndDeletesCleanly()
        {
            string tempDir = Path.Combine(Path.GetTempPath(), "CaiqelleTransModel_" + Guid.NewGuid().ToString("N"));
            try
            {
                var testSpecs = new[]
                {
                    new TranslationModelManager.ModelFileSpec("encoder.onnx", 16, 1024, 0.5),
                    new TranslationModelManager.ModelFileSpec("config.json", 4, 1024, 0.5)
                };

                var mgr = new TranslationModelManager(tempDir, "https://example.com/models/", testSpecs);
                Assert.False(mgr.IsModelDownloaded);
                Assert.Equal(2, mgr.GetMissingFiles().Count);
                Assert.Equal(0, mgr.GetDownloadedModelSizeBytes());

                // 手動配置（サイズ不足ファイルは未導入扱いになること）
                Directory.CreateDirectory(mgr.ModelDirectory);
                File.WriteAllBytes(Path.Combine(mgr.ModelDirectory, "encoder.onnx"), new byte[8]);
                File.WriteAllBytes(Path.Combine(mgr.ModelDirectory, "config.json"), new byte[10]);
                Assert.False(mgr.IsModelDownloaded);
                Assert.Single(mgr.GetMissingFiles());
                Assert.Equal("encoder.onnx", mgr.GetMissingFiles()[0]);

                // 最小サイズを満たす手動配置で認識されること
                File.WriteAllBytes(Path.Combine(mgr.ModelDirectory, "encoder.onnx"), new byte[32]);
                Assert.True(mgr.IsModelDownloaded);
                Assert.Empty(mgr.GetMissingFiles());
                Assert.Equal(42, mgr.GetDownloadedModelSizeBytes());

                // スタブエンジンはモデル配置済み時に EngineNotImplemented を返すこと
                using var stub = new M2M100OnnxTranslationEngineStub(mgr);
                Assert.True(stub.IsModelInstalled);
                Assert.Equal(TranslationStatus.EngineNotImplemented, await stub.EnsureLoadedAsync());

                // 削除後は未導入へ戻ること
                Assert.True(mgr.DeleteModel());
                Assert.False(mgr.IsModelDownloaded);

                // 非 HTTPS URL は拒否されること
                var insecureMgr = new TranslationModelManager(tempDir, "http://example.com/models/", testSpecs);
                await Assert.ThrowsAsync<InvalidOperationException>(() => insecureMgr.DownloadModelAsync());
            }
            finally
            {
                try { if (Directory.Exists(tempDir)) Directory.Delete(tempDir, true); } catch { }
            }
        }
    }
}
