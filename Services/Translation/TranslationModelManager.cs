using System;
using System.Collections.Generic;
using System.IO;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;

namespace Caiqelle.Services.Translation
{
    /// <summary>
    /// 完全ローカル多言語翻訳モデル（facebook/m2m100_418M INT8 ONNX / MIT ライセンス）の
    /// オンデマンドダウンロード（GitHub Releases）・手動配置検証・サイズ取得・削除を管理するサービス。
    /// </summary>
    public sealed class TranslationModelManager
    {
        public const string ModelSubFolder = "m2m100-418m-int8";
        public const string DefaultReleaseBaseUrl = "https://github.com/WaterfallG1024/Caiqelle/releases/download/translation-models-v1/";

        public const string EncoderFileName = "encoder_model_quantized.onnx";
        public const string DecoderFileName = "decoder_model_merged_quantized.onnx";
        public const string SentencePieceFileName = "sentencepiece.bpe.model";
        public const string VocabJsonFileName = "vocab.json";
        public const string ConfigJsonFileName = "config.json";

        private const long MinEncoderBytes = 80L * 1024L * 1024L;        // 約 80MB 以上
        private const long MinDecoderBytes = 120L * 1024L * 1024L;       // 約 120MB 以上
        private const long MinSentencePieceBytes = 1L * 1024L * 1024L;   // 約 1MB 以上
        private const long MinVocabJsonBytes = 512L * 1024L;             // 約 512KB 以上
        private const long MinConfigJsonBytes = 128L;                    // 128B 以上

        private const long MaxEncoderBytes = 500L * 1024L * 1024L;
        private const long MaxDecoderBytes = 700L * 1024L * 1024L;
        private const long MaxMetadataBytes = 64L * 1024L * 1024L;
        private const long ProgressReportIntervalMs = 100;

        public sealed record ModelFileSpec(
            string FileName,
            long MinValidBytes,
            long MaxAllowedBytes,
            double ProgressWeight);

        public static readonly IReadOnlyList<ModelFileSpec> RequiredFiles = new[]
        {
            new ModelFileSpec(EncoderFileName,       MinEncoderBytes,       MaxEncoderBytes,  0.42),
            new ModelFileSpec(DecoderFileName,       MinDecoderBytes,       MaxDecoderBytes,  0.52),
            new ModelFileSpec(SentencePieceFileName, MinSentencePieceBytes, MaxMetadataBytes, 0.03),
            new ModelFileSpec(VocabJsonFileName,     MinVocabJsonBytes,     MaxMetadataBytes, 0.025),
            new ModelFileSpec(ConfigJsonFileName,    MinConfigJsonBytes,    MaxMetadataBytes, 0.005)
        };

        private static readonly HttpClient SharedHttpClient = CreateHttpClient();

        private readonly string _modelsRootDirectory;
        private readonly string _modelDirectory;
        private readonly string _releaseBaseUrl;
        private readonly IReadOnlyList<ModelFileSpec> _fileSpecs;
        private readonly SemaphoreSlim _downloadLock = new(1, 1);

        public string ModelDirectory => _modelDirectory;
        public string EncoderPath => Path.Combine(_modelDirectory, EncoderFileName);
        public string DecoderPath => Path.Combine(_modelDirectory, DecoderFileName);
        public string SentencePiecePath => Path.Combine(_modelDirectory, SentencePieceFileName);
        public string VocabJsonPath => Path.Combine(_modelDirectory, VocabJsonFileName);
        public string ConfigJsonPath => Path.Combine(_modelDirectory, ConfigJsonFileName);

        [Microsoft.Extensions.DependencyInjection.ActivatorUtilitiesConstructor]
        public TranslationModelManager() : this(null, null, null)
        {
        }

        public TranslationModelManager(
            string? customModelsRootDirectory,
            string? customReleaseBaseUrl = null,
            IReadOnlyList<ModelFileSpec>? customFileSpecs = null)
        {
            _modelsRootDirectory = string.IsNullOrWhiteSpace(customModelsRootDirectory)
                ? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Caiqelle", "models")
                : customModelsRootDirectory;
            _modelDirectory = Path.Combine(_modelsRootDirectory, ModelSubFolder);
            string baseUrl = string.IsNullOrWhiteSpace(customReleaseBaseUrl) ? DefaultReleaseBaseUrl : customReleaseBaseUrl.Trim();
            _releaseBaseUrl = baseUrl.EndsWith('/') ? baseUrl : baseUrl + "/";
            _fileSpecs = customFileSpecs != null && customFileSpecs.Count > 0 ? customFileSpecs : RequiredFiles;
        }

        /// <summary>
        /// 必要な翻訳モデルファイル一式がすべて揃っており、最小サイズ要件を満たしているか
        /// （オフラインでのローカル手動配置も同一条件で認識する）
        /// </summary>
        public bool IsModelDownloaded
        {
            get
            {
                try
                {
                    if (!Directory.Exists(_modelDirectory)) return false;
                    if (IsReparsePoint(_modelDirectory)) return false;

                    foreach (var spec in _fileSpecs)
                    {
                        string path = Path.Combine(_modelDirectory, spec.FileName);
                        if (!File.Exists(path) || IsReparsePoint(path))
                        {
                            return false;
                        }
                        long len = new FileInfo(path).Length;
                        if (len < spec.MinValidBytes || len > spec.MaxAllowedBytes)
                        {
                            return false;
                        }
                    }
                    return true;
                }
                catch
                {
                    return false;
                }
            }
        }

        /// <summary>
        /// 欠損またはサイズ不足のモデルファイル名一覧を返す
        /// </summary>
        public IReadOnlyList<string> GetMissingFiles()
        {
            var missing = new List<string>();
            try
            {
                foreach (var spec in _fileSpecs)
                {
                    string path = Path.Combine(_modelDirectory, spec.FileName);
                    if (!File.Exists(path) || IsReparsePoint(path))
                    {
                        missing.Add(spec.FileName);
                        continue;
                    }
                    long len = new FileInfo(path).Length;
                    if (len < spec.MinValidBytes || len > spec.MaxAllowedBytes)
                    {
                        missing.Add(spec.FileName);
                    }
                }
            }
            catch
            {
                foreach (var spec in _fileSpecs)
                {
                    if (!missing.Contains(spec.FileName))
                    {
                        missing.Add(spec.FileName);
                    }
                }
            }
            return missing;
        }

        /// <summary>
        /// ダウンロード済み（または手動配置済み）モデルファイルの合計サイズを返す
        /// </summary>
        public long GetDownloadedModelSizeBytes()
        {
            try
            {
                if (!Directory.Exists(_modelDirectory)) return 0;
                long total = 0;
                foreach (var spec in _fileSpecs)
                {
                    string path = Path.Combine(_modelDirectory, spec.FileName);
                    if (File.Exists(path) && !IsReparsePoint(path))
                    {
                        total += new FileInfo(path).Length;
                    }
                }
                return total;
            }
            catch
            {
                return 0;
            }
        }

        /// <summary>
        /// ダウンロード済みの翻訳モデル一式を削除する
        /// </summary>
        public bool DeleteModel()
        {
            try
            {
                if (!Directory.Exists(_modelDirectory) || IsReparsePoint(_modelDirectory))
                {
                    return false;
                }
                Directory.Delete(_modelDirectory, recursive: true);
                return true;
            }
            catch
            {
                return false;
            }
        }

        /// <summary>
        /// GitHub Releases から翻訳モデル一式を完全バックグラウンドで差分・アトミックダウンロードする
        /// </summary>
        public Task DownloadModelAsync(IProgress<double>? progress = null, CancellationToken cancellationToken = default)
        {
            if (!Uri.TryCreate(_releaseBaseUrl, UriKind.Absolute, out var baseUri) ||
                !string.Equals(baseUri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase))
            {
                return Task.FromException(new InvalidOperationException("モデルダウンロード元 URL は HTTPS である必要があります。"));
            }

            return Task.Run(async () =>
            {
                await _downloadLock.WaitAsync(cancellationToken).ConfigureAwait(false);
                try
                {
                    Directory.CreateDirectory(_modelDirectory);
                    if (IsReparsePoint(_modelDirectory))
                    {
                        throw new InvalidOperationException("モデル保存先ディレクトリがシンボリックリンク等のため安全に書き込めません。");
                    }

                    if (IsModelDownloaded)
                    {
                        progress?.Report(1.0);
                        return;
                    }

                    double baseProgress = 0.0;
                    long lastReportTick = 0;

                    void ReportThrottled(double value, bool force = false)
                    {
                        if (progress == null) return;
                        long now = Environment.TickCount64;
                        if (force || now - lastReportTick >= ProgressReportIntervalMs)
                        {
                            lastReportTick = now;
                            progress.Report(Math.Clamp(value, 0.0, 1.0));
                        }
                    }

                    foreach (var spec in _fileSpecs)
                    {
                        cancellationToken.ThrowIfCancellationRequested();
                        string targetPath = Path.Combine(_modelDirectory, spec.FileName);

                        if (File.Exists(targetPath) && !IsReparsePoint(targetPath))
                        {
                            long existingLen = new FileInfo(targetPath).Length;
                            if (existingLen >= spec.MinValidBytes && existingLen <= spec.MaxAllowedBytes)
                            {
                                baseProgress += spec.ProgressWeight;
                                ReportThrottled(Math.Min(baseProgress, 0.99), force: true);
                                continue;
                            }
                        }

                        string url = _releaseBaseUrl + spec.FileName;
                        string tempPath = targetPath + ".tmp";
                        const int maxAttempts = 3;

                        for (int attempt = 1; attempt <= maxAttempts; attempt++)
                        {
                            TryDeleteFile(tempPath);
                            try
                            {
                                using var response = await SharedHttpClient
                                    .GetAsync(url, HttpCompletionOption.ResponseHeadersRead, cancellationToken)
                                    .ConfigureAwait(false);

                                if (!response.IsSuccessStatusCode)
                                {
                                    throw new HttpRequestException($"翻訳モデルのダウンロードに失敗しました ({spec.FileName}: HTTP {(int)response.StatusCode})。");
                                }

                                // HTTPS からのダウングレードリダイレクトを拒否
                                var finalUri = response.RequestMessage?.RequestUri;
                                if (finalUri != null && !string.Equals(finalUri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase))
                                {
                                    throw new InvalidDataException($"安全でないプロトコルへのリダイレクトが検出されました ({spec.FileName})。");
                                }

                                long totalBytes = response.Content.Headers.ContentLength ?? -1L;
                                if (totalBytes > spec.MaxAllowedBytes)
                                {
                                    throw new InvalidDataException($"ファイルサイズが上限を超えています ({spec.FileName}: {totalBytes:N0} bytes)。");
                                }

                                await using var remoteStream = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
                                await using (var localStream = new FileStream(tempPath, FileMode.Create, FileAccess.Write, FileShare.None, 131072, useAsync: true))
                                {
                                    byte[] buffer = new byte[131072];
                                    long totalRead = 0;
                                    int bytesRead;
                                    while ((bytesRead = await remoteStream.ReadAsync(buffer.AsMemory(0, buffer.Length), cancellationToken).ConfigureAwait(false)) > 0)
                                    {
                                        totalRead += bytesRead;
                                        if (totalRead > spec.MaxAllowedBytes)
                                        {
                                            throw new InvalidDataException($"ダウンロードサイズが上限を超過しました ({spec.FileName})。");
                                        }
                                        await localStream.WriteAsync(buffer.AsMemory(0, bytesRead), cancellationToken).ConfigureAwait(false);
                                        if (totalBytes > 0)
                                        {
                                            double fileRatio = Math.Clamp((double)totalRead / totalBytes, 0.0, 1.0);
                                            ReportThrottled(Math.Min(baseProgress + fileRatio * spec.ProgressWeight, 0.99));
                                        }
                                    }

                                    bool requireContentLength = spec.MinValidBytes >= 1024L * 1024L;
                                    if (totalRead < spec.MinValidBytes ||
                                        (totalBytes > 0 && totalRead != totalBytes) ||
                                        (totalBytes <= 0 && requireContentLength))
                                    {
                                        throw new InvalidDataException($"ダウンロードされたファイルが不完全です ({spec.FileName}: {totalRead:N0} / {totalBytes:N0} bytes)。");
                                    }
                                }

                                await MoveFileWithRetryAsync(tempPath, targetPath, cancellationToken).ConfigureAwait(false);
                                baseProgress += spec.ProgressWeight;
                                ReportThrottled(Math.Min(baseProgress, 0.99), force: true);
                                break;
                            }
                            catch (Exception) when (attempt < maxAttempts && !cancellationToken.IsCancellationRequested)
                            {
                                TryDeleteFile(tempPath);
                                await Task.Delay(TimeSpan.FromSeconds(attempt * 2), cancellationToken).ConfigureAwait(false);
                            }
                            finally
                            {
                                TryDeleteFile(tempPath);
                            }
                        }
                    }

                    ReportThrottled(1.0, force: true);
                }
                finally
                {
                    _downloadLock.Release();
                }
            }, cancellationToken);
        }

        private static bool IsReparsePoint(string path)
        {
            try
            {
                return (File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0;
            }
            catch
            {
                return false;
            }
        }

        private static async Task MoveFileWithRetryAsync(string sourcePath, string destPath, CancellationToken cancellationToken)
        {
            const int maxAttempts = 5;
            for (int attempt = 1; attempt <= maxAttempts; attempt++)
            {
                try
                {
                    File.Move(sourcePath, destPath, overwrite: true);
                    return;
                }
                catch (IOException) when (attempt < maxAttempts)
                {
                    await Task.Delay(250 * attempt, cancellationToken).ConfigureAwait(false);
                }
            }
            File.Move(sourcePath, destPath, overwrite: true);
        }

        private static HttpClient CreateHttpClient()
        {
            var client = new HttpClient
            {
                Timeout = TimeSpan.FromMinutes(20)
            };
            client.DefaultRequestHeaders.UserAgent.ParseAdd("Caiqelle/0.6.0");
            return client;
        }

        private static void TryDeleteFile(string path)
        {
            try
            {
                if (File.Exists(path)) File.Delete(path);
            }
            catch { }
        }
    }
}
